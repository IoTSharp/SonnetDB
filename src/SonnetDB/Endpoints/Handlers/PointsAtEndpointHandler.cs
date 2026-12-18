using System.Buffers;
using System.Text.Json;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Json;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Format;

namespace SonnetDB.Endpoints;

/// <summary>在一个读视图中按原始点流顺序核对单个毫秒，任何字段缺失或超出预算时均不发布部分值。</summary>
internal static class PointsAtEndpointHandler
{
    private const int MaxRequestBytes = 64 * 1024;
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxPoints = 8192;

    /// <summary>读取已通过数据库权限和查询准入检查的请求，完整响应在内存中验证后一次发送。</summary>
    internal static async Task HandleAsync(HttpContext context, Tsdb database, string measurement)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            var request = context.Request;
            byte[] bytes = new byte[MaxRequestBytes + 1];
            int length = request.ContentLength > MaxRequestBytes ? bytes.Length
                : await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
            if (length > MaxRequestBytes)
            {
                await Error(413, "request_too_large", "单毫秒核验请求不能超过 64 KiB。");
                return;
            }

            SeriesKey key;
            string[] fields;
            long timestamp;
            int limit;
            var names = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                key = new SeriesKey(measurement);
                using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
                var root = json.RootElement;
                if (request.Query.Count != 0 || root.ValueKind != JsonValueKind.Object
                    || root.EnumerateObject().Take(4).Count() != 3
                    || !root.TryGetProperty("fields", out var array) || array.GetArrayLength() is < 1 or > 512)
                    throw new JsonException();
                var body = root.Deserialize(ServerJsonContext.Default.PointsAtRequest);
                if (body?.Timestamp is not long time || time < 0 || body.Limit is not int max || max is < 1 or > 128
                    || body.Fields is null || body.Fields.Length > database.RuntimeOptions.MeasurementSchemaPolicy.MaxColumnsPerMeasurement)
                    throw new JsonException();
                fields = body.Fields;
                timestamp = time;
                limit = max;
                foreach (string name in fields)
                {
                    token.ThrowIfCancellationRequested();
                    PointValidation.ValidateName(name, "field");
                    if (!names.Add(name))
                        throw new JsonException();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
            {
                await Error(400, "bad_request", "需要非负毫秒 timestamp、1 至 512 个不重复的 fields 和 1 至 128 的 limit。");
                return;
            }

            var range = new TimeRange(timestamp, timestamp);
            // 全请求共用 32 个默认满块的点数和 64 MiB 的源数据上限，不改变普通预检预算。
            var budget = new TimeSeriesReadBudget(2_097_152, 64 * 1024 * 1024, 4096, token);
            ulong seriesId = 0;
            using var view = database.CaptureMeasurementReadView(() =>
            {
                // 通过倒排索引计数，不把高基数 measurement 的全部序列复制到内存。
                if (database.Catalog.ReadCardinality(measurement, 1, token).SeriesCount != 1
                    || database.Catalog.TryGet(key) is not { Tags.Count: 0 } series)
                    return null;
                seriesId = series.Id;
                return database.Query.CaptureMeasurementReadView(new HashSet<ulong> { seriesId }, names, range,
                    token, token.ThrowIfCancellationRequested, budget);
            }, token);
            if (view is null)
            {
                await Error(422, "points_at_series", "需要唯一且不带标签的精确序列。");
                return;
            }

            var output = Encode(view, seriesId, fields, range, limit, token);
            if (output is null)
            {
                await Error(422, "points_at_incomplete", "缺失字段、类型不支持、点数或响应大小超限，无法返回完整的单毫秒数据。");
                return;
            }
            token.ThrowIfCancellationRequested();
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength = output.WrittenCount;
            await context.Response.Body.WriteAsync(output.WrittenMemory, token).ConfigureAwait(false);
        }
        catch (TimeSeriesPreflightBudgetException)
        {
            await Error(422, "points_at_budget", "单毫秒读取涉及的数据源超过核验预算。");
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            await Error(504, "points_at_timeout", "单毫秒核验超时。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            await Error(503, "points_at_unavailable", "暂时无法核验单毫秒数据。");
        }

        Task Error(int status, string code, string message)
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
                return Task.CompletedTask;
            }
            context.Response.ContentLength = null;
            return EndpointIngestUtils.WriteJsonErrorAsync(context, status, code, message);
        }
    }

    /// <summary>每个字段额外读取一个点以检测截断。保留可见点升序流的并列顺序，不将独立字段拼接为行。</summary>
    private static ArrayBufferWriter<byte>? Encode(QueryEngine.MeasurementReadView view, ulong seriesId,
        string[] fields, TimeRange range, int limit, CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("timestamp", range.FromInclusive);
        writer.WriteStartArray("fields");
        int total = 0;
        foreach (string field in fields)
        {
            token.ThrowIfCancellationRequested();
            int count = 0;
            FieldType? type = null;
            writer.WriteStartObject();
            writer.WriteString("name", field);
            foreach (var point in view.Execute(new PointQuery(seriesId, field, range, limit + 1)))
            {
                token.ThrowIfCancellationRequested();
                if (++count > limit || ++total > MaxPoints || point.Timestamp != range.FromInclusive)
                    return null;
                var value = point.Value;
                if (type is null)
                {
                    type = value.Type;
                    string? label = type switch
                    {
                        FieldType.Float64 => "float64",
                        FieldType.Int64 => "int64",
                        FieldType.Boolean => "boolean",
                        FieldType.String => "string",
                        _ => null
                    };
                    if (label is null)
                        return null;
                    writer.WriteString("type", label);
                    writer.WriteStartArray("values");
                }
                if (type != value.Type)
                    return null;
                switch (value.Type)
                {
                    case FieldType.Float64 when double.IsFinite(value.AsDouble()):
                        writer.WriteNumberValue(value.AsDouble());
                        break;
                    case FieldType.Int64:
                        writer.WriteNumberValue(value.AsLong());
                        break;
                    case FieldType.Boolean:
                        writer.WriteBooleanValue(value.AsBool());
                        break;
                    case FieldType.String:
                        var text = value.AsString();
                        if (text.Length > MaxResponseBytes - writer.BytesCommitted - writer.BytesPending)
                            return null;
                        writer.WriteStringValue(text);
                        break;
                    default:
                        return null;
                }
                if (writer.BytesCommitted + writer.BytesPending > MaxResponseBytes)
                    return null;
            }
            if (count == 0)
                return null;
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenCount <= MaxResponseBytes ? buffer : null;
    }
}
