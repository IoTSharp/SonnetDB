using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SonnetDB.Contracts;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Ingest;
using SonnetDB.Json;

namespace SonnetDB.Endpoints;

internal static class MeasurementReceiptHandler
{
    internal static async Task HandleAcknowledgeAsync(HttpContext context, Tsdb db, string measurement, string batchId)
    {
        if (context.Request.Query.Count != 0 || !Guid.TryParseExact(batchId, "D", out Guid id) || id == Guid.Empty)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 400, "bad_request", "需要合法的批次 UUID 且不带查询参数。");
            return;
        }
        string digest = context.Request.Headers["X-SonnetDB-Payload-SHA256"].ToString();
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 400, "bad_request", "X-SonnetDB-Payload-SHA256 必须是 64 位十六进制摘要。");
            return;
        }
        try
        {
            var decision = db.AcknowledgeReceipt(id, measurement, digest, context.RequestAborted);
            if (decision == ReceiptDecision.Missing)
            {
                await EndpointIngestUtils.WriteJsonErrorAsync(context, 404, "receipt_not_found", "没有匹配的活动回执。");
                return;
            }
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body,
                new MeasurementReceiptAcknowledgeResponse(id, decision == ReceiptDecision.AlreadyAcknowledged ? "already_acknowledged" : "acknowledged"),
                ServerJsonContext.Default.MeasurementReceiptAcknowledgeResponse, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 504, "receipt_timeout", "回执确认超时。");
        }
    }

    internal static async Task HandleCapacityAsync(HttpContext context, Tsdb db)
    {
        if (context.Request.Query.Count != 0)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 400, "bad_request", "容量查询不接受查询参数。");
            return;
        }
        var snapshot = db.GetReceiptCapacity();
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body,
            new MeasurementReceiptCapacityResponse(snapshot.Bytes, snapshot.LiveBatches, snapshot.ExpiredBatches, snapshot.Complete),
            ServerJsonContext.Default.MeasurementReceiptCapacityResponse, context.RequestAborted).ConfigureAwait(false);
    }

    internal static async Task HandleAsync(HttpContext context, Tsdb db, string measurement, string batchId,
        ServerMetrics metrics, ReceiptAdmission admission)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(measurement) || measurement.Length > 255 || request.Query.Count != 0
            || batchId.Length != 36 || !Guid.TryParseExact(batchId, "D", out Guid id) || id == Guid.Empty)
        {
            await Error(400, "bad_request", "需要合法的 measurement、非空 UUID 和无查询参数的回执路径。");
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        MeasurementReceipt? receipt;
        try
        {
            if (HttpMethods.IsGet(request.Method))
            {
                if (db.IsReceiptExpired(id, measurement))
                {
                    await Error(410, "receipt_expired", "该批次身份已过期，禁止静默重写。保留原批次仅供审计。");
                    return;
                }
                receipt = db.FindReceipt(id, measurement);
                if (receipt is null)
                {
                    await Error(404, "receipt_not_found", "当前目标没有对应回执，不能据此推断未写入。");
                    return;
                }
            }
            else
            {
                string workload = request.Headers["X-SonnetDB-Workload"].ToString();
                if (workload is not ("" or "realtime" or "backfill"))
                {
                    await Error(400, "bad_request", "X-SonnetDB-Workload 只接受 realtime 或 backfill。");
                    return;
                }
                if (!admission.TryEnter(db, workload == "backfill", out var lease))
                {
                    await Error(429, "receipt_busy", "该数据库的当前批写类别已达到并发上限。");
                    return;
                }
                using (lease)
                {
                    if (!db.ReceiptIdentityExists(id))
                        db.EnsureReceiptAdmission();
                    byte[]? body = await ReadBodyAsync(request, deadline.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        await Error(413, "request_too_large", "回执请求体不能超过 1 MiB。");
                        return;
                    }
                    (receipt, int inserted) = await db.WriteReceiptAsync(id, measurement, body, deadline.Token).ConfigureAwait(false);
                    if (receipt is null)
                    {
                        await Error(409, "batch_conflict", "批次标识已绑定其他目标或请求体。");
                        return;
                    }
                    metrics.AddInsertedRows(inserted);
                }
            }
        }
        catch (BulkIngestException ex)
        {
            await Error(400, "bulk_ingest_error", ex.Message);
            return;
        }
        catch (ReceiptExpiredException)
        {
            await Error(410, "receipt_expired", "该批次身份已过期，禁止静默重写。保留原批次仅供审计。");
            return;
        }
        catch (ReceiptCapacityExceededException ex)
        {
            await Error(507, "receipt_capacity_exceeded", ex.Message);
            return;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await Error(504, "receipt_timeout", "请求超时，请按原批次查询回执。");
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SonnetDB.MeasurementReceipts")
                .LogError(ex, "批写回执操作中断，批次 {BatchId}", id);
            await Error(503, "receipt_unavailable", "暂时无法确认批次结果，请保留原始请求并按原批次查询。");
            return;
        }

        var items = receipt.States.Select(static (state, index) => state switch
        {
            MeasurementReceipt.Confirmed => new MeasurementReceiptItem(index, "confirmed"),
            MeasurementReceipt.Invalid => new MeasurementReceiptItem(index, "failed", "invalid_point"),
            MeasurementReceipt.Rejected => new MeasurementReceiptItem(index, "failed", "point_rejected"),
            _ => new MeasurementReceiptItem(index, "unknown", "write_unconfirmed"),
        }).ToArray();
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body,
            new MeasurementReceiptResponse(id, receipt.PayloadSha256, items),
            ServerJsonContext.Default.MeasurementReceiptResponse, context.RequestAborted).ConfigureAwait(false);

        Task Error(int status, string code, string message)
            => EndpointIngestUtils.WriteJsonErrorAsync(context, status, code, message);
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        const int limit = MeasurementReceipt.MaxBytes;
        if (request.ContentLength > limit)
            return null;
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        for (int attempt = 0; attempt <= limit; attempt++)
        {
            int read = await request.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > limit)
                return null;
            output.Write(buffer, 0, read);
        }
        return null;
    }
}
