using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SonnetDB.Contracts;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Hosting;
using SonnetDB.Ingest;
using SonnetDB.Json;

namespace SonnetDB.Endpoints;

internal static class MeasurementReceiptHandler
{
    internal static async Task HandleAcknowledgeAsync(HttpContext context, Tsdb db, string? measurement, string batchId)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        if (InvalidMeasurement(measurement) || batchId.Length != 36
            || context.Request.Query.Count != 0 || !Guid.TryParseExact(batchId, "D", out Guid id) || id == Guid.Empty)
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
            var decision = db.AcknowledgeReceiptCore(id, measurement, digest, deadline.Token);
            if (decision is ReceiptDecision.NotEligible or ReceiptDecision.Conflict or ReceiptDecision.Expired)
            {
                bool expired = decision == ReceiptDecision.Expired;
                await EndpointIngestUtils.WriteJsonErrorAsync(context, expired ? 410 : 409,
                    expired ? "receipt_expired" : "receipt_protected", "批次已过期、存在冲突或尚有未知结果。");
                return;
            }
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
        catch (ReceiptCapacityExceededException ex)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 507, "receipt_capacity_exceeded", ex.Message);
        }
        catch (Exception ex) when (IsStorageFailure(ex) && !context.Response.HasStarted)
        {
            await Unavailable(context);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 504, "receipt_timeout", "回执确认超时。");
        }
    }

    private static bool IsStorageFailure(Exception ex)
        => ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or TimeoutException;

    private static Task Unavailable(HttpContext context)
        => EndpointIngestUtils.WriteJsonErrorAsync(context, 503, "receipt_unavailable", "回执维护中断，请按原批次重新核对。");

    internal static async Task HandleCapacityAsync(HttpContext context, Tsdb db, ReceiptAdmission admission, int retention)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Query.Count != 0)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 400, "bad_request", "容量查询不接受查询参数。");
            return;
        }
        static ReceiptLaneResponse Lane(ReceiptLaneSnapshot s)
            => new(s.ActiveRequests, s.ActiveBytes, s.Rejected, s.RequestLimit, s.ByteLimit);
        try
        {
            var snapshot = db.GetReceiptCapacity(db.ReceiptLimits.MaxScanEntries, context.RequestAborted);
            var response = new MeasurementReceiptCapacityResponse(snapshot.Bytes, snapshot.LiveBatches, snapshot.ExpiredBatches, snapshot.Complete)
            {
                Realtime = Lane(admission.Snapshot(db, false)),
                Backfill = Lane(admission.Snapshot(db, true)),
                BackfillPointsPerSecond = admission.BackfillRate,
                BackfillRateRejected = admission.BackfillRateRejections(db),
                MaxLiveBatches = db.ReceiptLimits.MaxLiveBatches,
                MaxBytes = db.ReceiptLimits.MaxBytes,
                RetentionHours = retention,
            };
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body, response,
                ServerJsonContext.Default.MeasurementReceiptCapacityResponse, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStorageFailure(ex) && !context.Response.HasStarted)
        {
            await Unavailable(context);
        }
    }

    private static ReceiptReviewItem Review(Tsdb db, Guid id, CancellationToken token)
    {
        var receipt = db.InspectReceipt(id, token);
        if (receipt is null)
            return new(id, "missing", null, false, []);
        int[] unknown = Enumerable.Range(0, receipt.States.Length)
            .Where(i => receipt.States[i] == MeasurementReceipt.Unknown).ToArray();
        string status = receipt.Expired ? "expired"
            : receipt.Conflict ? "conflict"
            : unknown.Length > 0 ? "unknown"
            : receipt.AcknowledgedAt > 0 ? "acknowledged" : "unacknowledged";
        return new(id, status, receipt.PayloadSha256, receipt.Conflict, unknown);
    }

    internal static async Task HandleMaintenanceAsync(HttpContext context, Tsdb db, int retention, bool review)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            if (!review && retention == 0)
            {
                await EndpointIngestUtils.WriteJsonErrorAsync(context, 409, "cleanup_disabled", "尚未启用回执清理。");
                return;
            }
            var query = context.Request.Query;
            bool apply = query["apply"] == "true";
            if (query.Count != 0 && (review || query.Count != 1 || !apply && query["apply"] != "false"))
                throw new JsonException();
            byte[] buffer = new byte[8193];
            int length = context.Request.ContentLength > 8192 ? buffer.Length
                : await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
            if (length > 8192)
            {
                await EndpointIngestUtils.WriteJsonErrorAsync(context, 413, "request_too_large", "回执维护请求最多 8192 字节。");
                return;
            }
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 1 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is < 1 or > 128)
                throw new JsonException();
            var ids = new Guid[root.GetArrayLength()];
            var seen = new HashSet<Guid>();
            for (int i = 0; i < ids.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (root[i].ValueKind != JsonValueKind.String || !root[i].TryGetGuid(out ids[i])
                    || ids[i] == Guid.Empty || !seen.Add(ids[i]))
                    throw new JsonException();
            }
            if (review)
            {
                var report = new ReceiptReviewResponse(ids.Select(id => Review(db, id, token)).ToArray());
                context.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(context.Response.Body, report,
                    ServerJsonContext.Default.ReceiptReviewResponse, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            var items = new MeasurementReceiptAcknowledgeResponse[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var decision = db.ExpireReceipt(ids[i], TimeSpan.FromHours(retention), apply, token);
                items[i] = new(ids[i], decision switch
                {
                    ReceiptDecision.Missing => "missing",
                    ReceiptDecision.Expired => "expired",
                    ReceiptDecision.Eligible => "eligible",
                    _ => "not_eligible",
                });
            }
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body, new ReceiptCleanupResponse(items),
                ServerJsonContext.Default.ReceiptCleanupResponse, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 400, "bad_request", "需要 1 至 128 个不同的非空 UUID，只有清理支持 apply。");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await EndpointIngestUtils.WriteJsonErrorAsync(context, 504, "receipt_timeout", "回执维护超时，请重新核对各批次。");
        }
        catch (Exception ex) when (IsStorageFailure(ex) && !context.Response.HasStarted)
        {
            await Unavailable(context);
        }
    }

    private static bool InvalidMeasurement(string? measurement)
        => measurement is not null && (string.IsNullOrWhiteSpace(measurement) || measurement.Length > 255);

    /// <summary>以同一份请求正文在写入前持久登记，在返回回执前持久报告，禁止复用已有批次重发。</summary>
    internal sealed record InboxSubmission(byte[] Payload, int SourceCount, Action Register, Action<MeasurementReceipt> Report, CancellationToken Token);

    internal static async Task HandleAsync(HttpContext context, Tsdb db, string? measurement, string batchId,
        ServerMetrics metrics, ReceiptAdmission admission, InboxSubmission? inbox = null)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        if (InvalidMeasurement(measurement) || request.Query.Count != 0
            || batchId.Length != 36 || !Guid.TryParseExact(batchId, "D", out Guid id) || id == Guid.Empty)
        {
            await Error(400, "bad_request", "需要合法的回执路径和非空 UUID，不能带查询参数。");
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, inbox?.Token ?? default);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        bool registering = false;
        MeasurementReceipt? receipt;
        try
        {
            if (HttpMethods.IsGet(request.Method))
            {
                receipt = db.FindReceipt(id, measurement);
                if (receipt is { Expired: true })
                {
                    await Error(410, "receipt_expired", "该批次身份已过期，禁止静默重写。保留原批次仅供审计。");
                    return;
                }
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
                long? contentLength = inbox == null ? request.ContentLength : inbox.Payload.Length;
                if (contentLength > MeasurementReceipt.MaxBytes)
                {
                    await Error(413, "request_too_large", "回执请求体不能超过 1 MiB。");
                    return;
                }
                if (!admission.TryEnter(db, workload == "backfill", contentLength, out var lease))
                {
                    await Error(429, "receipt_busy", "该数据库的当前批写类别已达到并发或字节上限。");
                    return;
                }
                using (lease)
                {
                    byte[]? body = inbox?.Payload ?? await ReadBodyAsync(request, deadline.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        await Error(413, "request_too_large", "回执请求体不能超过 1 MiB。");
                        return;
                    }
                    void AdmitBackfill(int points)
                    {
                        if (!admission.TryChargeBackfill(db, points))
                            throw new BackfillRateException(points > admission.BackfillRate);
                    }
                    Action<int>? charge = workload == "backfill" && admission.BackfillRate > 0 ? AdmitBackfill : null;
                    void Register(int points)
                    {
                        if (inbox == null || inbox.SourceCount != points)
                            throw new JsonException();
                        // 登记冲突交由 MQ 入口处理，登记成功后的异常一律按原 UUID 对账。
                        registering = true;
                        if (db.InspectReceipt(id, deadline.Token) != null)
                            throw new InvalidOperationException("原 UUID 已有回执，须先按原批次对账。");
                        charge?.Invoke(points);
                        inbox.Register();
                        registering = false;
                    }
                    (receipt, int inserted) = await db.WriteReceiptAsync(id, measurement, body, deadline.Token,
                        inbox == null ? charge : null, inbox == null ? null : Register).ConfigureAwait(false);
                    if (receipt is null)
                    {
                        await Error(409, "batch_conflict", "批次标识已绑定其他目标或请求体。");
                        return;
                    }
                    metrics.AddInsertedRows(inserted);
                }
            }
        }
        catch (BackfillRateException ex)
        {
            if (ex.Oversized)
                await Error(413, "backfill_batch_too_large", "新补算批次超过每秒点数上限，请拆分未准入的批次。");
            else
            {
                context.Response.Headers.RetryAfter = "1";
                await Error(429, "backfill_rate_limited", "补算点数额度暂时不足，稍后请保留原批次重试。");
            }
            return;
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
        catch (Exception ex) when (!registering && IsStorageFailure(ex))
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SonnetDB.MeasurementReceipts")
                .LogError(ex, "批写回执操作中断，批次 {BatchId}", id);
            await Error(503, "receipt_unavailable", "暂时无法确认批次结果，请保留原始请求并按原批次查询。");
            return;
        }

        if (measurement is null && receipt.Conflict)
        {
            await Error(409, "batch_conflict", "该多表批次已标记冲突，请人工核对。");
            return;
        }
        inbox?.Report(receipt);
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
