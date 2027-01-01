using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB;
using SonnetDB.Analysis;
using SonnetDB.Auth;
using SonnetDB.Hosting;
using SonnetDB.Json;

namespace SonnetDB.Endpoints;

internal static partial class SonnetDbEndpoints
{
    private static void MapAnalysisJobEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetRequiredService<TsdbRegistry>();
        var grants = app.Services.GetRequiredService<GrantsStore>();

        app.MapPost("/v1/db/{db}/analysis/jobs", async (HttpContext ctx, string db) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                var request = await ReadJsonAsync(ctx, ServerJsonContext.Default.AnalysisJobCreateRequest).ConfigureAwait(false);
                if (request is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                        "分析任务请求 JSON 无效或为空。").ConfigureAwait(false);
                    return;
                }

                var response = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .Create(database, request, ctx.RequestAborted);
                await Results.Json(
                    response,
                    ServerJsonContext.Default.AnalysisJobCreateResponse,
                    statusCode: response.ExistingIdempotentJob
                        ? StatusCodes.Status200OK
                        : StatusCodes.Status201Created)
                    .ExecuteAsync(ctx).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapGet("/v1/db/{db}/analysis/jobs", async (HttpContext ctx, string db) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                int limit = 100;
                string? limitText = ctx.Request.Query["limit"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(limitText)
                    && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                        || limit is < 1 or > 200))
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                        "limit 必须是 1 到 200 之间的整数。").ConfigureAwait(false);
                    return;
                }

                string? continuationToken = ctx.Request.Query["continuationToken"].FirstOrDefault();
                var page = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .List(database, limit, continuationToken);
                await Results.Json(page, ServerJsonContext.Default.AnalysisJobPage)
                    .ExecuteAsync(ctx).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapGet("/v1/db/{db}/analysis/jobs/{jobId:guid}", async (HttpContext ctx, string db, Guid jobId) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                var details = ctx.RequestServices.GetRequiredService<AnalysisJobService>().GetDetails(database, jobId);
                if (details is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status404NotFound, "analysis_job_not_found",
                        "分析任务不存在。").ConfigureAwait(false);
                    return;
                }

                await Results.Json(details, ServerJsonContext.Default.AnalysisJobDetails)
                    .ExecuteAsync(ctx).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/analysis/jobs/{jobId:guid}/cancel", async (HttpContext ctx, string db, Guid jobId) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                bool changed = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .Cancel(database, jobId, ctx.RequestAborted);
                await WriteAnalysisMutationResultAsync(ctx, changed, jobId, "cancelled").ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/analysis/jobs/{jobId:guid}/retry", async (HttpContext ctx, string db, Guid jobId) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                var job = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .Retry(database, jobId, "通过管理端显式 retry。", ctx.RequestAborted);
                await Results.Json(job, ServerJsonContext.Default.AnalysisJobRecord).ExecuteAsync(ctx).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/analysis/jobs/{jobId:guid}/reconcile", async (HttpContext ctx, string db, Guid jobId) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                var request = await ReadJsonAsync(ctx, ServerJsonContext.Default.AnalysisReconciliationRequest).ConfigureAwait(false);
                if (request is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                        "对账请求 JSON 无效或为空。").ConfigureAwait(false);
                    return;
                }

                var job = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .Reconcile(database, jobId, request, ctx.RequestAborted);
                await Results.Json(job, ServerJsonContext.Default.AnalysisJobRecord).ExecuteAsync(ctx).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/analysis/jobs/{jobId:guid}/feedback", async (HttpContext ctx, string db, Guid jobId) =>
        {
            if (!await TryResolveObjectStorageAsync(ctx, registry, grants, db, DatabasePermission.Admin).ConfigureAwait(false))
                return;
            if (!registry.TryGet(db, out var database))
                return;

            await RunAnalysisJobAsync(ctx, async () =>
            {
                var request = await ReadJsonAsync(ctx, ServerJsonContext.Default.AnalysisFeedbackRequest).ConfigureAwait(false);
                if (request is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                        "反馈请求 JSON 无效或为空。").ConfigureAwait(false);
                    return;
                }

                bool changed = ctx.RequestServices.GetRequiredService<AnalysisJobService>()
                    .AddFeedback(database, jobId, request, ctx.RequestAborted);
                await WriteAnalysisMutationResultAsync(ctx, changed, jobId, "feedback_recorded").ConfigureAwait(false);
            }).ConfigureAwait(false);
        });
    }

    private static async Task RunAnalysisJobAsync(HttpContext ctx, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status404NotFound, "analysis_job_not_found",
                "分析任务不存在。").ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
            when (exception.Message.StartsWith("analysis_idempotency_conflict:", StringComparison.Ordinal))
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status409Conflict, "analysis_idempotency_conflict",
                "幂等键已经绑定到不同的分析输入。").ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
            when (exception.Message.StartsWith("analysis_claim_", StringComparison.Ordinal))
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "analysis_evidence_invalid",
                "分析声明的证据引用无效。").ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status409Conflict, "analysis_state_conflict",
                "分析任务当前状态不允许执行该操作。").ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                "分析任务参数无效。").ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status500InternalServerError, "analysis_state_corrupt",
                "分析任务持久状态无法读取。").ConfigureAwait(false);
        }
        catch (IOException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "analysis_unavailable",
                "分析任务存储暂时不可用，请重新读取状态后处理。").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status504GatewayTimeout, "analysis_timeout",
                "分析任务操作超时，请重新读取状态。").ConfigureAwait(false);
        }
    }

    private static async Task WriteAnalysisMutationResultAsync(HttpContext ctx, bool changed, Guid jobId, string action)
    {
        if (changed)
        {
            await Results.Json(
                new AnalysisJobMutationResponse(jobId, action),
                ServerJsonContext.Default.AnalysisJobMutationResponse)
                .ExecuteAsync(ctx).ConfigureAwait(false);
            return;
        }

        await WriteSimpleErrorAsync(ctx, StatusCodes.Status409Conflict, "analysis_state_conflict",
            "分析任务当前状态不允许执行该操作。").ConfigureAwait(false);
    }

}
