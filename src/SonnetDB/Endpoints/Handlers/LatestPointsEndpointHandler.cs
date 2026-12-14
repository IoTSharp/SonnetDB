using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Engine;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Format;

namespace SonnetDB.Endpoints;

/// <summary>按 measurement 原名与完整 TAG 定位单个序列，共用一次多字段读视图。</summary>
internal static class LatestPointsEndpointHandler
{
    private const int MaxRequestBytes = 64 * 1024;
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxFields = 32;
    private const int MaxTags = 32;

    internal static async Task HandleAsync(HttpContext context, Tsdb database, string measurement)
    {
        var request = context.Request;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (request.Query.Count != 0)
            {
                await Error(400, "bad_request", "最新值查询不接受查询参数。");
                return;
            }
            byte[] buffer = new byte[MaxRequestBytes + 1];
            int count = request.ContentLength > MaxRequestBytes ? buffer.Length
                : await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
            if (count > MaxRequestBytes)
            {
                await Error(413, "request_too_large", "最新值请求体不能超过 64 KiB。");
                return;
            }

            (SeriesKey key, string[] fields, TimeRange range) query;
            try
            {
                query = Parse(measurement, buffer.AsMemory(0, count), token);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                await Error(400, "bad_request", "需要完整 tags、1 至 32 个 fields 和满足 0 <= from <= to 的毫秒闭区间。");
                return;
            }

            // TryGet 仅查原名索引。部分 TAG 既不扫描其它序列，也不创建新目录项。
            var series = database.Catalog.TryGet(query.key);
            IReadOnlyDictionary<string, DataPoint>? latest;
            try
            {
                latest = series is null ? null : database.GetLatestPoints(series.Id, query.fields, query.range, token);
            }
            catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "fieldNames")
            {
                await Error(400, "bad_request", "字段数超过数据库列数上限。");
                return;
            }

            // 完整编码并校验上限后才发布，避免超限时返回可误读为成功的结果前缀。
            var result = Encode(query.fields, latest, token);
            if (result is null)
            {
                await Error(422, "latest_result_too_large", "最新值响应超过 1 MiB，请缩减字段列表。");
                return;
            }
            token.ThrowIfCancellationRequested();
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength = result.WrittenCount;
            await context.Response.Body.WriteAsync(result.WrittenMemory, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            if (context.Response.HasStarted)
                context.Abort();
            else
                await Error(504, "latest_timeout", "最新值查询超时。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SonnetDB.LatestPoints")
                .LogError(ex, "最新值查询中断。");
            if (context.Response.HasStarted)
                context.Abort();
            else
                await Error(503, "latest_unavailable", "暂时无法读取最新值。");
        }

        Task Error(int status, string code, string message)
        {
            context.Response.ContentLength = null;
            return EndpointIngestUtils.WriteJsonErrorAsync(context, status, code, message);
        }
    }

    private static (SeriesKey, string[], TimeRange) Parse(string measurement, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Take(5).Count() != 4
            || !root.TryGetProperty("from", out var start) || !start.TryGetInt64(out long from)
            || !root.TryGetProperty("to", out var end) || !end.TryGetInt64(out long to)
            || from < 0 || from > to
            || !root.TryGetProperty("tags", out var tagMap) || tagMap.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("fields", out var names) || names.ValueKind != JsonValueKind.Array
            || names.GetArrayLength() is < 1 or > MaxFields)
            throw new JsonException();

        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tagMap.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (tags.Count >= MaxTags)
                throw new JsonException();
            string name = tag.Name;
            string value = tag.Value.GetString() ?? throw new JsonException();
            PointValidation.ValidateName(name, "tag key");
            PointValidation.ValidateName(value, "tag value");
            if (!tags.TryAdd(name, value))
                throw new JsonException();
        }

        var fields = new string[names.GetArrayLength()];
        for (int i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            fields[i] = names[i].GetString() ?? throw new JsonException();
            PointValidation.ValidateName(fields[i], "field");
        }
        return (new SeriesKey(measurement, tags), fields, new TimeRange(from, to));
    }

    private static ArrayBufferWriter<byte>? Encode(string[] fields, IReadOnlyDictionary<string, DataPoint>? points, CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteStartArray("items");
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (string field in fields)
        {
            token.ThrowIfCancellationRequested();
            if (points is null || !emitted.Add(field) || !points.TryGetValue(field, out var point))
                continue;
            writer.WriteStartObject();
            writer.WriteString("field", field);
            writer.WriteNumber("t", point.Timestamp);
            writer.WriteString("type", point.Value.Type.ToString());
            writer.WritePropertyName("value");
            if (!WriteValue(writer, point.Value, token))
                return null;
            writer.WriteEndObject();
            if (writer.BytesCommitted + writer.BytesPending > MaxResponseBytes)
                return null;
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenCount <= MaxResponseBytes ? buffer : null;
    }

    private static bool WriteValue(Utf8JsonWriter writer, FieldValue value, CancellationToken token)
    {
        switch (value.Type)
        {
            case FieldType.Boolean:
                writer.WriteBooleanValue(value.AsBool());
                break;
            case FieldType.Int64:
                writer.WriteNumberValue(value.AsLong());
                break;
            case FieldType.Float64:
                WriteFloating(writer, value.AsDouble());
                break;
            case FieldType.String:
                string text = value.AsString();
                if (text.Length > MaxResponseBytes - writer.BytesCommitted - writer.BytesPending)
                    return false;
                writer.WriteStringValue(text);
                break;
            case FieldType.Vector:
                var vector = value.AsVector().Span;
                if (vector.Length > MaxResponseBytes / 2)
                    return false;
                writer.WriteStartArray();
                foreach (float item in vector)
                {
                    token.ThrowIfCancellationRequested();
                    if (writer.BytesCommitted + writer.BytesPending >= MaxResponseBytes)
                        return false;
                    WriteFloating(writer, item);
                }
                writer.WriteEndArray();
                break;
            case FieldType.GeoPoint:
                var point = value.AsGeoPoint();
                writer.WriteStartObject();
                writer.WriteNumber("lat", point.Lat);
                writer.WriteNumber("lon", point.Lon);
                writer.WriteEndObject();
                break;
            default:
                throw new InvalidDataException("最新值字段类型未知。");
        }
        return true;
    }

    private static void WriteFloating(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
            writer.WriteNumberValue(value);
        else
            writer.WriteStringValue(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
    }
}
