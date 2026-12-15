using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Copilot;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Kv;
using SonnetDB.Mcp;
using SonnetMQ;

namespace SonnetDB.Endpoints;

internal static partial class SonnetDbEndpoints
{
    private static void MapMqEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetRequiredService<TsdbRegistry>();
        var grants = app.Services.GetRequiredService<GrantsStore>();

        app.MapPost("/v1/db/{db}/mq/{topic}/publish-receipt", async (HttpContext ctx, string db, string topic) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                byte[] buffer = new byte[2049];
                int count = ctx.Request.ContentLength > 2048 ? buffer.Length
                    : await ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token).ConfigureAwait(false);
                if (count == buffer.Length)
                {
                    await WriteSimpleErrorAsync(ctx, 413, "request_too_large", "消息对账请求最多 2048 字节。");
                    return;
                }
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 1 });
                var root = doc.RootElement;
                if (ctx.Request.Query.Count != 0 || root.ValueKind != JsonValueKind.Object
                    || root.EnumerateObject().Take(2).Count() != 1 || !root.TryGetProperty("messageId", out var id)
                    || id.ValueKind != JsonValueKind.String)
                    throw new JsonException();
                var store = app.Services.GetRequiredService<SonnetMqStore>();
                var receipt = store.GetPublishReceipt(QualifyMqTopic(db, topic), id.GetString()!, deadline.Token);
                await Results.Json(receipt with { Topic = topic }, ServerJsonContext.Default.SonnetMqPublishReceipt)
                    .ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                await WriteSimpleErrorAsync(ctx, 400, "bad_request", "需要有效的 messageId，最多 256 个 UTF-8 字节。");
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                await WriteSimpleErrorAsync(ctx, 504, "mq_timeout", "发布对账超时，结果未知。");
            }
            catch (Exception ex) when (!ctx.Response.HasStarted && ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                await WriteSimpleErrorAsync(ctx, 503, "mq_unavailable", "暂时无法核对发布身份。");
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/publish", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqPublishRequest).ConfigureAwait(false);
            if (req is null || req.Payload is null)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 payload。").ConfigureAwait(false);
                return;
            }

            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                long offset = mq.Publish(QualifyMqTopic(db, topic), req.Payload, new SonnetMqPublishOptions(req.Headers));
                var response = new MqPublishResponse(topic, offset);
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(ctx.Response.Body, response, ServerJsonContext.Default.MqPublishResponse, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_io_error", ex.Message).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_error", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/publish-batch", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqPublishBatchRequest).ConfigureAwait(false);
            if (req is null || req.Messages is null || req.Messages.Count == 0)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含非空 messages。").ConfigureAwait(false);
                return;
            }

            var entries = new SonnetMqPublishEntry[req.Messages.Count];
            for (int i = 0; i < req.Messages.Count; i++)
            {
                var message = req.Messages[i];
                if (message?.Payload is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "批量消息每条都需包含 payload。").ConfigureAwait(false);
                    return;
                }

                entries[i] = new SonnetMqPublishEntry(message.Payload, message.Headers);
            }

            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                var offsets = mq.PublishMany(QualifyMqTopic(db, topic), entries);
                var response = new MqPublishBatchResponse(topic, offsets);
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(ctx.Response.Body, response, ServerJsonContext.Default.MqPublishBatchResponse, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_io_error", ex.Message).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_error", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/pull", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Read).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqPullRequest).ConfigureAwait(false);
            if (req is null || string.IsNullOrWhiteSpace(req.ConsumerGroup))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 consumerGroup。").ConfigureAwait(false);
                return;
            }

            int maxCount = req.MaxCount is null or <= 0 ? 100 : Math.Min(req.MaxCount.Value, 1000);
            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                var messages = mq.Pull(QualifyMqTopic(db, topic), req.ConsumerGroup, maxCount)
                    .Select(message => new MqMessageResponse(
                        topic,
                        message.Offset,
                        message.TimestampUtc,
                        message.Headers,
                        message.Payload))
                    .ToArray();
                await Results.Json(new MqPullResponse(messages), ServerJsonContext.Default.MqPullResponse).ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/ensure-group", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;
            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqConsumerGroupEnsureRequest).ConfigureAwait(false);
            if (req is null || string.IsNullOrWhiteSpace(req.ConsumerGroup))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 consumerGroup。").ConfigureAwait(false);
                return;
            }
            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                long nextOffset = mq.EnsureConsumerGroup(QualifyMqTopic(db, topic), req.ConsumerGroup);
                await Results.Json(new MqAckResponse(topic, req.ConsumerGroup, nextOffset),
                    ServerJsonContext.Default.MqAckResponse).ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/ack", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqAckRequest).ConfigureAwait(false);
            if (req is null || string.IsNullOrWhiteSpace(req.ConsumerGroup))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 consumerGroup。").ConfigureAwait(false);
                return;
            }

            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                long nextOffset = mq.Ack(QualifyMqTopic(db, topic), req.ConsumerGroup, req.Offset);
                var response = new MqAckResponse(topic, req.ConsumerGroup, nextOffset);
                await Results.Json(response, ServerJsonContext.Default.MqAckResponse).ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/nack", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqNackRequest).ConfigureAwait(false);
            if (req is null || string.IsNullOrWhiteSpace(req.ConsumerGroup))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 consumerGroup。").ConfigureAwait(false);
                return;
            }

            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                SonnetMqNackResult result = mq.Nack(QualifyMqTopic(db, topic), req.ConsumerGroup, req.Offset, req.Reason);
                var response = new MqNackResponse(topic, req.ConsumerGroup, result.NextOffset, result.DeliveryAttempt, result.DeadLettered, result.DeadLetterOffset);
                await Results.Json(response, ServerJsonContext.Default.MqNackResponse).ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_io_error", ex.Message).ConfigureAwait(false);
            }
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/stats", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Read).ConfigureAwait(false))
                return;

            var mq = app.Services.GetRequiredService<SonnetMqStore>();
            var stats = mq.GetStats(QualifyMqTopic(db, topic));
            var response = new MqStatsResponse(topic, stats.MessageCount, stats.NextOffset, stats.ConsumerOffsets);
            await Results.Json(response, ServerJsonContext.Default.MqStatsResponse).ExecuteAsync(ctx).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/diagnostics", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Read).ConfigureAwait(false))
                return;

            var mq = app.Services.GetRequiredService<SonnetMqStore>();
            var diagnostics = mq.GetDiagnostics(QualifyMqTopic(db, topic));
            var response = new MqDiagnosticsResponse(
                topic,
                diagnostics.NextOffset,
                diagnostics.EarliestOffset,
                diagnostics.ConsumerLag,
                diagnostics.PendingRedeliveryCount,
                diagnostics.DeadLetterCount,
                diagnostics.LastDiscardReason);
            await Results.Json(response, ServerJsonContext.Default.MqDiagnosticsResponse).ExecuteAsync(ctx).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/mq/{topic}/offset-reset", async (HttpContext ctx, string db, string topic) =>
        {
            if (!await TryResolveMqAsync(ctx, registry, grants, db, topic, DatabasePermission.Write).ConfigureAwait(false))
                return;

            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.MqOffsetResetRequest).ConfigureAwait(false);
            if (req is null || string.IsNullOrWhiteSpace(req.ConsumerGroup))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体需包含 consumerGroup。").ConfigureAwait(false);
                return;
            }

            try
            {
                var mq = app.Services.GetRequiredService<SonnetMqStore>();
                if (!Enum.IsDefined((SonnetMqOffsetResetMode)req.Mode))
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "offset reset mode 非法。").ConfigureAwait(false);
                    return;
                }

                long nextOffset = mq.ResetConsumerOffset(
                    QualifyMqTopic(db, topic),
                    req.ConsumerGroup,
                    (SonnetMqOffsetResetMode)req.Mode,
                    req.Value);
                var response = new MqOffsetResetResponse(topic, req.ConsumerGroup, nextOffset);
                await Results.Json(response, ServerJsonContext.Default.MqOffsetResetResponse).ExecuteAsync(ctx).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "mq_io_error", ex.Message).ConfigureAwait(false);
            }
        });

    }
}
