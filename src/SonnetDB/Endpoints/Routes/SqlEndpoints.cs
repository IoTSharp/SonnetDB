using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
using SonnetDB.Protocol;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetMQ;

namespace SonnetDB.Endpoints;

internal static partial class SonnetDbEndpoints
{
    private static void MapSqlEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetRequiredService<TsdbRegistry>();
        var users = app.Services.GetRequiredService<UserStore>();
        var grants = app.Services.GetRequiredService<GrantsStore>();
        var metrics = app.Services.GetRequiredService<ServerMetrics>();
        var admission = app.Services.GetRequiredService<SqlHttpRequestAdmission>();

        // 单毫秒核验也占用按库读取配额，不能绕过鉴权、准入或关停排空。
        app.MapPost("/v1/db/{db}/measurements/{m}/points-at", async (HttpContext ctx, string db, string m) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var result = await TryAcquireSqlHttpAdmissionAsync(ctx, admission, db).ConfigureAwait(false);
            using var lease = result.Lease;
            if (lease is not null)
                await PointsAtEndpointHandler.HandleAsync(ctx, tsdb, m).ConfigureAwait(false);
        });

        // 最新值查询与 SQL 共享按库读取准入，不能绕过排队预算和关停排空。
        app.MapPost("/v1/db/{db}/measurements/{m}/latest", async (HttpContext ctx, string db, string m) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var result = await TryAcquireSqlHttpAdmissionAsync(ctx, admission, db).ConfigureAwait(false);
            using var lease = result.Lease;
            if (lease is not null)
                await LatestPointsEndpointHandler.HandleAsync(ctx, tsdb, m).ConfigureAwait(false);
        });

        // ---- SQL ----
        var controlPlane = app.Services.GetRequiredService<SonnetDB.Sql.Execution.IControlPlane>();
        app.MapPost("/v1/db/{db}/sql/procedure", (HttpContext ctx, string db) =>
            ProcedureEndpointHandler.HandleRestAsync(ctx, db, registry, grants, metrics));
        app.MapPost("/v1/db/{db}/sql", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var databasePermission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, databasePermission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var admissionResult = await TryAcquireSqlHttpAdmissionAsync(ctx, admission, db).ConfigureAwait(false);
            using var admissionLease = admissionResult.Lease;
            if (admissionLease is null)
                return;
            var connectionSession = await TryAcquireConnectionSessionAsync(ctx, tsdb, db).ConfigureAwait(false);
            if (!connectionSession.Success)
                return;
            using var connectionLease = connectionSession.Lease;
            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.SqlRequest).ConfigureAwait(false);
            if (req is null)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体不可为空。").ConfigureAwait(false);
                return;
            }
            var scopedControlPlane = CreateScopedControlPlane(ctx, controlPlane, users, grants, registry);
            bool canWrite = DatabaseAccessEvaluator.HasPermission(databasePermission, DatabasePermission.Write);
            bool canAdministerDatabase = DatabaseAccessEvaluator.HasPermission(databasePermission, DatabasePermission.Admin);
            bool isServerAdmin = DatabaseAccessEvaluator.IsServerAdmin(ctx);
            await SqlEndpointHandler.HandleSingleAsync(ctx, tsdb, db, req, metrics,
                canWrite,
                canAdministerDatabase,
                isServerAdmin,
                scopedControlPlane,
                admissionResult.QueueWaitMs,
                connectionLease?.Context).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/sql/batch", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var databasePermission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, databasePermission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var admissionResult = await TryAcquireSqlHttpAdmissionAsync(ctx, admission, db).ConfigureAwait(false);
            using var admissionLease = admissionResult.Lease;
            if (admissionLease is null)
                return;
            var connectionSession = await TryAcquireConnectionSessionAsync(ctx, tsdb, db).ConfigureAwait(false);
            if (!connectionSession.Success)
                return;
            using var connectionLease = connectionSession.Lease;
            var req = await ReadJsonAsync(ctx, ServerJsonContext.Default.SqlBatchRequest).ConfigureAwait(false);
            if (req is null || req.Statements.Count == 0)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request", "请求体或 statements 不可为空。").ConfigureAwait(false);
                return;
            }
            var scopedControlPlane = CreateScopedControlPlane(ctx, controlPlane, users, grants, registry);
            bool canWrite = DatabaseAccessEvaluator.HasPermission(databasePermission, DatabasePermission.Write);
            bool canAdministerDatabase = DatabaseAccessEvaluator.HasPermission(databasePermission, DatabasePermission.Admin);
            bool isServerAdmin = DatabaseAccessEvaluator.IsServerAdmin(ctx);
            await SqlEndpointHandler.HandleBatchAsync(ctx, tsdb, db, req, metrics,
                canWrite,
                canAdministerDatabase,
                isServerAdmin,
                scopedControlPlane,
                admissionResult.QueueWaitMs,
                connectionLease?.Context).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/sql/sessions", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var sessions = ctx.RequestServices.GetRequiredService<SqlConnectionSessions>();
            if (!sessions.TryCreate(tsdb, db, ctx.Request.Headers.Authorization.ToString(), out var session))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                    "connection_session_limit", "活动远程 SQL 连接会话数已达上限。").ConfigureAwait(false);
                return;
            }
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await using var writer = new Utf8JsonWriter(ctx.Response.BodyWriter);
            writer.WriteStartObject();
            writer.WriteString("id", session!.Id);
            writer.WriteNumber("leaseSeconds", 300);
            writer.WriteEndObject();
            await writer.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
        });

        app.MapDelete("/v1/db/{db}/sql/sessions/{id}", async (HttpContext ctx, string db, string id) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var sessions = ctx.RequestServices.GetRequiredService<SqlConnectionSessions>();
            SqlConnectionSessions.LeaseHandle? lease;
            try
            {
                lease = await sessions.AcquireAsync(
                    id, tsdb, db, ctx.Request.Headers.Authorization.ToString(), ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                    "connection_session_busy", "等待远程 SQL 连接会话准入超时。").ConfigureAwait(false);
                return;
            }
            using var ownedLease = lease;
            if (lease is null)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status404NotFound,
                    "connection_session_missing", "远程 SQL 连接会话不存在或租约已过期。").ConfigureAwait(false);
                return;
            }
            try
            {
                sessions.Close(lease);
            }
            catch (TimeoutException)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                    "connection_session_busy", "等待连接会话的活动事务结束超时。").ConfigureAwait(false);
                return;
            }
            catch (SqlConnectionSessionCleanupException)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                    "connection_session_cleanup_pending", "连接会话已关闭，但临时目录清理正在有界重试。").ConfigureAwait(false);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        });

        app.MapPost("/v1/db/{db}/sql/transactions", async (HttpContext ctx, string db) =>
        {
            if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
                return;
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
            if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
                return;
            var sessions = ctx.RequestServices.GetRequiredService<SqlTransactionSessions>();
            var connectionSession = await TryAcquireConnectionSessionAsync(ctx, tsdb, db).ConfigureAwait(false);
            if (!connectionSession.Success)
                return;
            using var connectionLease = connectionSession.Lease;
            string requestedIsolation = ctx.Request.Headers["X-SonnetDB-Isolation-Level"].ToString();
            if (requestedIsolation is not "" and not "read_committed" and not "serializable")
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest,
                    "transaction_isolation_unsupported", "事务隔离级别必须为 read_committed 或 serializable。")
                    .ConfigureAwait(false);
                return;
            }
            var isolationLevel = requestedIsolation == "serializable"
                ? SqlTransactionIsolationLevel.Serializable : SqlTransactionIsolationLevel.ReadCommitted;
            if (!sessions.TryCreate(tsdb, db, ctx.Request.Headers.Authorization.ToString(), out var session,
                isolationLevel, connectionLease?.Id, ctx.RequestAborted))
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                    "transaction_limit", "远程轻事务活动数或回执保留容量已达上限。").ConfigureAwait(false);
                return;
            }
            ctx.Response.ContentType = "application/json";
            ctx.Response.Headers[SqlTransactionDmlBatchProtocol.CapabilityHeader] =
                SqlTransactionDmlBatchProtocol.Version;
            await using (var writer = new Utf8JsonWriter(ctx.Response.BodyWriter))
            {
                writer.WriteStartObject();
                writer.WriteString("id", session!.Id);
                writer.WriteString("isolationLevel", isolationLevel == SqlTransactionIsolationLevel.Serializable
                    ? "serializable" : "read_committed");
                writer.WriteEndObject();
            }
            await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
        });

        app.MapPost("/v1/db/{db}/sql/transactions/{id}/sql",
            (HttpContext ctx, string db, string id) => HandleTransactionRequestAsync(ctx, db, id, "sql"));
        app.MapPost("/v1/db/{db}/sql/transactions/{id}/sql/batch",
            (HttpContext ctx, string db, string id) => HandleTransactionRequestAsync(ctx, db, id, "dml_batch"));
        app.MapPost("/v1/db/{db}/sql/transactions/{id}/commit",
            (HttpContext ctx, string db, string id) => HandleTransactionRequestAsync(ctx, db, id, "commit"));
        app.MapPost("/v1/db/{db}/sql/transactions/{id}/rollback",
            (HttpContext ctx, string db, string id) => HandleTransactionRequestAsync(ctx, db, id, "rollback"));
        app.MapGet("/v1/db/{db}/sql/transactions/{id}",
            (HttpContext ctx, string db, string id) => HandleTransactionRequestAsync(ctx, db, id, "status"));
    }

    private static async Task HandleTransactionRequestAsync(HttpContext ctx, string db, string id, string action)
    {
        var services = ctx.RequestServices;
        var registry = services.GetRequiredService<TsdbRegistry>();
        if (!TryResolveDatabase(ctx, registry, db, out var tsdb))
            return;
        var grants = services.GetRequiredService<GrantsStore>();
        var permission = DatabaseAccessEvaluator.GetEffectivePermission(ctx, grants, db);
        if (!await TryRequireDatabasePermissionAsync(ctx, db, permission, DatabasePermission.Read).ConfigureAwait(false))
            return;
        var admission = await TryAcquireSqlHttpAdmissionAsync(
            ctx, services.GetRequiredService<SqlHttpRequestAdmission>(), db).ConfigureAwait(false);
        using var admissionLease = admission.Lease;
        if (admissionLease is null)
            return;

        var connectionSession = await TryAcquireConnectionSessionAsync(ctx, tsdb, db).ConfigureAwait(false);
        if (!connectionSession.Success)
            return;
        using var connectionLease = connectionSession.Lease;

        var sessions = services.GetRequiredService<SqlTransactionSessions>();
        SqlTransactionSessions.Session? session;
        bool isStatementRequest = action is "sql" or "dml_batch";
        try
        {
            session = await sessions.AcquireAsync(
                id, tsdb, db, ctx.Request.Headers.Authorization.ToString(), ctx.RequestAborted,
                connectionLease?.Id).ConfigureAwait(false);
        }
        catch (SqlTransactionSessionBusyException)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable,
                "transaction_busy", "等待远程轻事务会话准入超时。").ConfigureAwait(false);
            return;
        }
        if (session is null)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status404NotFound,
                "transaction_missing", "远程轻事务不存在或租约已过期。").ConfigureAwait(false);
            return;
        }

        try
        {
            if (action == "status")
            {
                ctx.Response.ContentType = "application/json";
                await using (var writer = new Utf8JsonWriter(ctx.Response.BodyWriter))
                {
                    writer.WriteStartObject();
                    writer.WriteString("state", session.Terminal ?? "active");
                    writer.WriteEndObject();
                }
                await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            if (session.Terminal is not null)
            {
                if (action == session.Terminal)
                    ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                else
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status409Conflict,
                        "transaction_completed", "远程轻事务已经结束。").ConfigureAwait(false);
                return;
            }

            var scopedControlPlane = CreateScopedControlPlane(ctx,
                services.GetRequiredService<SonnetDB.Sql.Execution.IControlPlane>(),
                services.GetRequiredService<UserStore>(), grants, registry);
            if (action == "dml_batch")
            {
                var batch = await ReadTransactionDmlBatchAsync(ctx).ConfigureAwait(false);
                if (batch is not null)
                    await SqlEndpointHandler.HandleSessionDmlBatchAsync(
                        ctx, tsdb, db, batch, services.GetRequiredService<ServerMetrics>(),
                        DatabaseAccessEvaluator.HasPermission(permission, DatabasePermission.Write),
                        DatabaseAccessEvaluator.HasPermission(permission, DatabasePermission.Admin),
                        DatabaseAccessEvaluator.IsServerAdmin(ctx), scopedControlPlane, admission.QueueWaitMs,
                        session.Transaction, connectionLease?.Context).ConfigureAwait(false);
                return;
            }

            SqlRequest request;
            if (action == "sql")
            {
                var submitted = await ReadJsonAsync(ctx, ServerJsonContext.Default.SqlRequest).ConfigureAwait(false);
                if (submitted is null)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest,
                        "bad_request", "SQL 请求体不可为空。").ConfigureAwait(false);
                    return;
                }
                SqlStatement parsed;
                try { parsed = SqlParser.Parse(submitted.Sql); }
                catch (Exception ex)
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest,
                        "sql_error", ex.Message).ConfigureAwait(false);
                    return;
                }
                if (parsed is BeginTransactionStatement or CommitTransactionStatement or RollbackTransactionStatement
                    || SqlEndpointHandler.IsControlPlaneStatement(parsed))
                {
                    await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest,
                        "bad_request", "事务会话只接受数据面 SQL，提交和回滚使用专用端点。").ConfigureAwait(false);
                    return;
                }
                request = submitted;
            }
            else
            {
                request = new SqlRequest(action == "commit" ? "COMMIT" : "ROLLBACK");
            }

            await SqlEndpointHandler.HandleSessionStatementAsync(
                ctx, tsdb, db, request, services.GetRequiredService<ServerMetrics>(),
                DatabaseAccessEvaluator.HasPermission(permission, DatabasePermission.Write),
                DatabaseAccessEvaluator.HasPermission(permission, DatabasePermission.Admin),
                DatabaseAccessEvaluator.IsServerAdmin(ctx),
                scopedControlPlane,
                admission.QueueWaitMs, session.Transaction, connectionLease?.Context).ConfigureAwait(false);
        }
        finally
        {
            if (!isStatementRequest && session.Transaction.IsCompleted && session.Terminal is null)
            {
                var transaction = session.Transaction;
                string outcome = transaction.WasCommitted
                    ? "commit"
                    : transaction.CommitOutcomeUnknown ? "unknown" : "rollback";
                sessions.Complete(session, outcome);
            }
            session.Gate.Release();
        }
    }

    private static async Task<IReadOnlyList<SqlTransactionDmlBatchStatement>?> ReadTransactionDmlBatchAsync(HttpContext ctx)
    {
        const int maxBytes = SqlTransactionDmlBatchProtocol.MaxRequestBytes;
        if (ctx.Request.ContentLength > maxBytes)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "transaction_batch_too_large",
                $"事务 DML 批次请求体不可超过 {maxBytes} 字节。").ConfigureAwait(false);
            return null;
        }
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeLimit)
            sizeLimit.MaxRequestBodySize = Math.Min(sizeLimit.MaxRequestBodySize ?? maxBytes, maxBytes);

        SqlTransactionDmlBatchRequest? batch;
        try
        {
            batch = await ReadJsonAsync(ctx, ServerJsonContext.Default.SqlTransactionDmlBatchRequest).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "transaction_batch_too_large",
                $"事务 DML 批次请求体不可超过 {maxBytes} 字节。").ConfigureAwait(false);
            return null;
        }
        if (batch?.Statements is not { Count: > 0 and <= SqlTransactionDmlBatchProtocol.MaxStatements } statements)
        {
            await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                $"事务 DML 批次必须包含 1 到 {SqlTransactionDmlBatchProtocol.MaxStatements} 条语句。").ConfigureAwait(false);
            return null;
        }

        var validated = new SqlTransactionDmlBatchStatement[statements.Count];
        for (int i = 0; i < statements.Count; i++)
        {
            if (statements[i] is not { } statement || string.IsNullOrWhiteSpace(statement.Sql)
                || statement.ExpectedRecordsAffected is < 0)
            {
                await WriteSimpleErrorAsync(ctx, StatusCodes.Status400BadRequest, "bad_request",
                    "事务 DML 批次要求每条语句提供 SQL，预期受影响行数必须为空或非负。").ConfigureAwait(false);
                return null;
            }
            validated[i] = statement;
        }
        return validated;
    }

    private static async Task<ConnectionSessionAcquisition> TryAcquireConnectionSessionAsync(
        HttpContext context, Tsdb database, string databaseName)
    {
        string id = context.Request.Headers[SqlConnectionSessions.HeaderName].ToString();
        if (id.Length == 0)
            return new ConnectionSessionAcquisition(true, null);
        if (!Guid.TryParseExact(id, "N", out _))
        {
            await WriteSimpleErrorAsync(context, StatusCodes.Status400BadRequest,
                "connection_session_invalid", "远程 SQL 连接会话 ID 格式无效。").ConfigureAwait(false);
            return new ConnectionSessionAcquisition(false, null);
        }
        var sessions = context.RequestServices.GetRequiredService<SqlConnectionSessions>();
        SqlConnectionSessions.LeaseHandle? lease;
        try
        {
            lease = await sessions.AcquireAsync(
                id, database, databaseName, context.Request.Headers.Authorization.ToString(), context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await WriteSimpleErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                "connection_session_busy", "等待远程 SQL 连接会话准入超时。").ConfigureAwait(false);
            return new ConnectionSessionAcquisition(false, null);
        }
        if (lease is not null)
            return new ConnectionSessionAcquisition(true, lease);
        await WriteSimpleErrorAsync(context, StatusCodes.Status404NotFound,
            "connection_session_missing", "远程 SQL 连接会话不存在或租约已过期。").ConfigureAwait(false);
        return new ConnectionSessionAcquisition(false, null);
    }

    private static async Task<SqlAdmissionResult> TryAcquireSqlHttpAdmissionAsync(
        HttpContext ctx,
        SqlHttpRequestAdmission admission,
        string database)
    {
        long startedTimestamp = Stopwatch.GetTimestamp();
        RateLimitLease lease;
        try
        {
            lease = await admission.AcquireAsync(
                database,
                ctx.RequestAborted,
                ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
                    ? 0L : ctx.Request.ContentLength).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return new SqlAdmissionResult(null, Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);
        }

        if (lease.IsAcquired)
        {
            return new SqlAdmissionResult(
                lease,
                Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);
        }

        lease.Dispose();
        ctx.Response.Headers["Retry-After"] = SqlHttpRequestAdmission.RetryAfterSeconds
            .ToString(CultureInfo.InvariantCulture);
        await WriteSimpleErrorAsync(
            ctx,
            StatusCodes.Status503ServiceUnavailable,
            "sql_overloaded",
            $"数据库 '{database}' 的 SQL 请求已达到并发或等待期限，请稍后重试。").ConfigureAwait(false);
        return new SqlAdmissionResult(null, Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);
    }

    private readonly record struct SqlAdmissionResult(RateLimitLease? Lease, double QueueWaitMs);
    private readonly record struct ConnectionSessionAcquisition(
        bool Success, SqlConnectionSessions.LeaseHandle? Lease);
}
