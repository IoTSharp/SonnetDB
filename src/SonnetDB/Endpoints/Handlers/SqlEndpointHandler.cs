using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Modbus;
using SonnetDB.Model;
using SonnetDB.Protocol;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;

namespace SonnetDB.Endpoints;

/// <summary>
/// 提供 <c>POST /v1/db/{db}/sql</c> 与 <c>POST /v1/db/{db}/sql/batch</c> 两个端点的处理逻辑。
/// 结果集以 <c>application/x-ndjson</c> 流式输出。
/// </summary>
internal static class SqlEndpointHandler
{
    /// <summary>控制面 SQL 作为事件数据库名的占位符。</summary>
    private const string _controlPlaneDatabaseLabel = "__control";

    private static readonly byte[] _newline = "\n"u8.ToArray();

    /// <summary>
    /// 处理单条 SQL 请求。
    /// </summary>
    public static async Task HandleSingleAsync(
        HttpContext context,
        Tsdb tsdb,
        string databaseName,
        SqlRequest request,
        ServerMetrics metrics,
        bool canWrite,
        bool canAdministerDatabase,
        bool isServerAdmin,
        IControlPlane? controlPlane,
        double queueWaitMs,
        SqlSessionContext? sessionContext = null)
    {
        await ExecuteAsync(
            context,
            tsdb,
            databaseName,
            [request],
            metrics,
            canWrite,
            canAdministerDatabase,
            isServerAdmin,
            controlPlane,
            queueWaitMs,
            sessionContext: sessionContext,
            observeUpdateStages: true).ConfigureAwait(false);
    }

    /// <summary>
    /// 处理批量 SQL 请求。所有语句串行执行。
    /// </summary>
    public static async Task HandleBatchAsync(
        HttpContext context,
        Tsdb tsdb,
        string databaseName,
        SqlBatchRequest request,
        ServerMetrics metrics,
        bool canWrite,
        bool canAdministerDatabase,
        bool isServerAdmin,
        IControlPlane? controlPlane,
        double queueWaitMs,
        SqlSessionContext? sessionContext = null)
    {
        if (request.Statements.Count is <= 0 or > SqlScriptLimits.MaximumStatements)
        {
            await WriteErrorAsync(
                context,
                "bad_request",
                $"SQL batch 最多包含 {SqlScriptLimits.MaximumStatements} 条语句。").ConfigureAwait(false);
            return;
        }

        long scriptBytes = request.Statements.Sum(static statement =>
            (long)Encoding.UTF8.GetByteCount(statement.Sql));
        if (scriptBytes > SqlScriptLimits.MaximumSqlBytes)
        {
            await WriteErrorAsync(
                context,
                "bad_request",
                $"SQL batch 不能超过 {SqlScriptLimits.MaximumSqlBytes} 个 UTF-8 字节。").ConfigureAwait(false);
            return;
        }

        context.Response.Headers["X-SonnetDB-Sql-Result-Count"] =
            request.Statements.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await ExecuteAsync(
            context,
            tsdb,
            databaseName,
            request.Statements,
            metrics,
            canWrite,
            canAdministerDatabase,
            isServerAdmin,
            controlPlane,
            queueWaitMs,
            sessionContext: sessionContext).ConfigureAwait(false);
    }

    internal static Task HandleSessionStatementAsync(
        HttpContext context, Tsdb tsdb, string databaseName, SqlRequest request,
        ServerMetrics metrics, bool canWrite, bool canAdministerDatabase,
        bool isServerAdmin, IControlPlane? controlPlane, double queueWaitMs,
        SqlTransactionContext transaction, SqlSessionContext? sessionContext = null)
        => ExecuteAsync(context, tsdb, databaseName, [request], metrics, canWrite,
            canAdministerDatabase, isServerAdmin, controlPlane, queueWaitMs,
            transaction, retainTransaction: true, sessionContext: sessionContext);

    internal static Task HandleSessionDmlBatchAsync(
        HttpContext context, Tsdb tsdb, string databaseName,
        IReadOnlyList<SqlTransactionDmlBatchStatement> batch,
        ServerMetrics metrics, bool canWrite, bool canAdministerDatabase,
        bool isServerAdmin, IControlPlane? controlPlane, double queueWaitMs,
        SqlTransactionContext transaction, SqlSessionContext? sessionContext)
        => ExecuteAsync(context, tsdb, databaseName,
            batch.Select(static statement => new SqlRequest(statement.Sql, statement.Parameters)
            {
                TypedParameters = statement.TypedParameters,
            }).ToArray(),
            metrics, canWrite, canAdministerDatabase, isServerAdmin, controlPlane, queueWaitMs,
            transaction, retainTransaction: true, sessionContext: sessionContext, dmlBatch: batch);

    /// <summary>
    /// 处理 <c>POST /v1/sql</c> 单条控制面 SQL 请求（无 db 路径）。
    /// 仅支持控制面语句（CREATE USER / GRANT / CREATE DATABASE / SHOW USERS 等）以及 <c>SHOW DATABASES</c>。
    /// 调用方需先确认请求者属于 admin 或动态用户 token，具体语句级权限由本方法继续细分。
    /// </summary>
    public static async Task HandleControlPlaneAsync(
        HttpContext context,
        SqlRequest request,
        ServerMetrics metrics,
        bool isAdmin,
        IControlPlane controlPlane)
    {
        ArgumentNullException.ThrowIfNull(controlPlane);
        if (!await NegotiateDateTimeResultAsync(context).ConfigureAwait(false))
            return;
        var diagnostics = context.RequestServices.GetService<SlowQueryDiagnostics>();
        var resultBounds = context.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value.SqlExecution;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        var writerOptions = new JsonWriterOptions { Indented = false, SkipValidation = false };

        metrics.RecordSqlRequest();
        var sw = Stopwatch.StartNew();

        int? previewMaxRows;
        try
        {
            previewMaxRows = ResolvePreviewMaxRows(request, resultBounds);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            await WriteErrorAsync(context, "bad_request", ex.Message).ConfigureAwait(false);
            return;
        }

        SqlStatement parsed;
        try
        {
            parsed = SqlParser.Parse(request.Sql);
        }
        catch (Exception ex)
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteSqlErrorAsync(context, "sql_error", ex, "parse").ConfigureAwait(false);
            return;
        }

        if (!IsControlPlaneStatement(parsed) && parsed is not ShowDatabasesStatement)
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteErrorAsync(context, "bad_request",
                "/v1/sql 仅支持控制面 SQL（CREATE USER / GRANT / CREATE DATABASE / SHOW USERS / SHOW DATABASES 等），数据面 SQL 请走 /v1/db/{db}/sql。").ConfigureAwait(false);
            return;
        }

        if (!TryAuthorizeStatement(
            context,
            parsed,
            canAdministerDatabase: false,
            isServerAdmin: isAdmin,
            out var authorizationError))
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteErrorAsync(context, "forbidden", authorizationError).ConfigureAwait(false);
            return;
        }

        SqlStatement executable;
        try
        {
            executable = BindParameters(parsed, request);
        }
        catch (Exception ex)
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteSqlErrorAsync(context, "sql_error", ex, "bind").ConfigureAwait(false);
            return;
        }

        object? result;
        try
        {
            result = SqlExecutor.ExecuteControlPlaneStatement(executable, controlPlane);
        }
        catch (ControlPlaneAccessDeniedException ex)
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteErrorAsync(context, "forbidden", ex.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            metrics.RecordSqlError();
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true);
            await WriteSqlErrorAsync(context, "sql_error", ex, "execute").ConfigureAwait(false);
            return;
        }

        result = SqlResultBounds.Apply(result, previewMaxRows);
        if (result is SelectExecutionResult sel)
        {
            long rowCount = await WriteSelectAsync(context, sel, writerOptions).ConfigureAwait(false);
            metrics.AddReturnedRows(rowCount);
            var elapsed = sw.Elapsed.TotalMilliseconds;
            await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: -1, elapsed, sel.Truncated).ConfigureAwait(false);
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, elapsed, rowCount, -1, failed: false);
        }
        else
        {
            var elapsed = sw.Elapsed.TotalMilliseconds;
            await WriteEndAsync(context, writerOptions, rowCount: 0, recordsAffected: 0, elapsed).ConfigureAwait(false);
            RecordSlow(diagnostics, _controlPlaneDatabaseLabel, request.Sql, elapsed, 0, 0, failed: false);
        }
    }

    private static async Task ExecuteAsync(
        HttpContext context,
        Tsdb tsdb,
        string databaseName,
        IReadOnlyList<SqlRequest> statements,
        ServerMetrics metrics,
        bool canWrite,
        bool canAdministerDatabase,
        bool isServerAdmin,
        IControlPlane? controlPlane,
        double queueWaitMs,
        SqlTransactionContext? existingTransaction = null,
        bool retainTransaction = false,
        SqlSessionContext? sessionContext = null,
        IReadOnlyList<SqlTransactionDmlBatchStatement>? dmlBatch = null,
        bool observeUpdateStages = false)
    {
        if (!await NegotiateDateTimeResultAsync(context).ConfigureAwait(false))
            return;
        if (dmlBatch is null)
        {
            try
            {
                // 普通批次整批预检精确载荷，保留既有无写入失败行为。
                foreach (var statement in statements)
                    if (statement.TypedParameters is not null)
                        _ = BindPreciseParameters(context, SqlParser.Parse(statement.Sql), statement);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FrameFormatException)
            {
                await WriteErrorAsync(context, "unsupported_parameter_contract", exception.Message).ConfigureAwait(false);
                return;
            }
        }
        var diagnostics = context.RequestServices.GetService<SlowQueryDiagnostics>();
        ModbusWriteService? modbusWriteService = null;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        var writerOptions = new JsonWriterOptions { Indented = false, SkipValidation = false };
        SqlTransactionContext? transaction = existingTransaction;
        var serverOptions = context.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value;
        var routineOptions = serverOptions.SqlExecution;
        bool insertStageDiagnostics = serverOptions.Observability.Prometheus.Enabled && SqlQueryDiagnostics.MeasurementInsertStageEnabled;
        bool workbenchPreview = WorkbenchPreviewSql.IsRequested(context);
        using var previewCancellation = workbenchPreview
            ? CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted) : null;
        previewCancellation?.CancelAfter(TimeSpan.FromSeconds(30));
        var executionCancellation = previewCancellation?.Token ?? context.RequestAborted;

        bool precedingWrite = false;
        try
        {
            for (int s = 0; s < statements.Count; s++)
            {
                if (dmlBatch is not null)
                    executionCancellation.ThrowIfCancellationRequested();
                var stmt = statements[s];
                string diagnosticsSql = RedactSqlForDiagnostics(stmt.Sql);
                metrics.RecordSqlRequest();
                var sw = Stopwatch.StartNew();

                SqlStatement parsed;
                bool executionDiagnostics = diagnostics is not null
                    && diagnostics.Options.Enabled
                    && diagnostics.Options.ThresholdMs >= 0;
                bool updateStageDiagnostics = observeUpdateStages && executionDiagnostics;
                long parseStarted = insertStageDiagnostics || updateStageDiagnostics ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    parsed = SqlParser.Parse(stmt.Sql);
                }
                catch (Exception ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, databaseName, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        queueWaitMs: queueWaitMs);
                    await WriteSqlErrorAsync(context, "sql_error", ex, "parse").ConfigureAwait(false);
                    return;
                }

                SqlMeasurementInsertTiming? insertTiming = insertStageDiagnostics && parsed is InsertStatement
                    ? new SqlMeasurementInsertTiming { ParseTicks = Stopwatch.GetTimestamp() - parseStarted }
                    : null;
                double? updateParseMs = updateStageDiagnostics && parsed is UpdateStatement
                    ? Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds : null;

                if (!WorkbenchPreviewSql.Allows(context, tsdb, parsed, statements.Count, executionCancellation))
                {
                    await WriteErrorAsync(context, "preview_action_denied",
                        "本预览仅允许单条只读 SQL 或一次批准的关系表单行参数化插入。").ConfigureAwait(false);
                    return;
                }

                if (dmlBatch is not null && parsed is not (InsertStatement or UpdateStatement or DeleteStatement))
                {
                    metrics.RecordSqlError();
                    await WriteErrorAsync(context, "bad_request",
                        "事务 DML 批次只接受 INSERT、UPDATE 和 DELETE。").ConfigureAwait(false);
                    return;
                }

                if ((parsed is CreateTableStatement { IsTemporary: true }
                    or CreateTableAsStatement { IsTemporary: true })
                    && sessionContext is null)
                {
                    metrics.RecordSqlError();
                    await WriteErrorAsync(context, "connection_session_required",
                        "临时关系表需要远程逻辑连接会话；请升级客户端和服务端后重试。").ConfigureAwait(false);
                    return;
                }

                var diagnosticsDatabase = IsControlPlaneStatement(parsed) || parsed is ShowDatabasesStatement
                    ? _controlPlaneDatabaseLabel
                    : databaseName;

                if (!TryAuthorizeStatement(
                    context,
                    parsed,
                    canAdministerDatabase,
                    isServerAdmin,
                    out var authorizationError))
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        queueWaitMs: queueWaitMs);
                    await WriteErrorAsync(context, "forbidden", authorizationError).ConfigureAwait(false);
                    return;
                }

                if (!IsControlPlaneStatement(parsed) && RequiresWritePermission(parsed) && !canWrite)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        queueWaitMs: queueWaitMs);
                    await WriteErrorAsync(context, "forbidden", "当前凭据对该数据库没有写权限。").ConfigureAwait(false);
                    return;
                }

                SqlStatement executable;
                bool bindPreciseInOrder = dmlBatch is not null && stmt.TypedParameters is not null;
                SqlStatement? boundPrecise = null;
                if (bindPreciseInOrder)
                {
                    try
                    {
                        boundPrecise = BindPreciseParameters(context, parsed, stmt);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FrameFormatException)
                    {
                        metrics.RecordSqlError();
                        await WriteErrorAsync(context, "unsupported_parameter_contract", exception.Message).ConfigureAwait(false);
                        return;
                    }
                }

                int recordsAffected = -1;
                var executionMetrics = executionDiagnostics ? new SqlExecutionMetrics() : null;
                SqlExecutionMetricsSnapshot? executionSnapshot = null;
                DateTimeOffset? streamingDeadline = null;
                CancellationToken streamingCancellation = default;
                try
                {
                    int? previewMaxRows = ResolvePreviewMaxRows(stmt, routineOptions);
                    if (workbenchPreview)
                        previewMaxRows = Math.Min(previewMaxRows ?? 1000, 1000);
                    long bindStarted = SqlMeasurementInsertTiming.Start(insertTiming);
                    bool measureUpdate = updateParseMs.HasValue;
                    long updateBindStarted = measureUpdate ? Stopwatch.GetTimestamp() : 0;
                    executable = boundPrecise ?? BindParameters(parsed, stmt);
                    if (insertTiming is not null)
                        SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.ParameterBindTicks, bindStarted);
                    double updateBindMs = measureUpdate
                        ? Stopwatch.GetElapsedTime(updateBindStarted).TotalMilliseconds : 0;

                    if (executable is BeginTransactionStatement && transaction is not null && !transaction.IsCompleted)
                        throw new InvalidOperationException("当前已有活动轻事务，不能嵌套 BEGIN。");
                    if (executable is WriteModbusStatement && transaction is not null && !transaction.IsCompleted)
                    {
                        throw new InvalidOperationException(
                            "WRITE MODBUS 不能在活动轻事务内执行；远端设备写入不属于本地关系表事务。");
                    }

                    string caller = ResolveRoutineCaller(context, isServerAdmin);
                    bool standaloneUpdate = statements.Count == 1 && transaction is null && executable is UpdateStatement;
                    bool streamResults = previewMaxRows is null && transaction is null
                        && executable is SelectStatement { OrderByList.Count: > 0 } && !RequiresWritePermission(executable);
                    streamingDeadline = streamResults ? routineOptions.GetStreamingQueryDeadline() : null;
                    long executionStarted = SqlMeasurementInsertTiming.Start(insertTiming);
                    long updateExecutionStarted = measureUpdate ? Stopwatch.GetTimestamp() : 0;
                    object? result = executable switch
                    {
                        WriteModbusStatement writeModbus => await GetModbusWriteService(
                            context,
                            ref modbusWriteService).ExecuteAsync(
                            tsdb,
                            databaseName,
                            writeModbus,
                            ResolveModbusWritePrincipal(context, caller),
                            canWrite,
                            canAdministerDatabase,
                            context.RequestAborted).ConfigureAwait(false),
                        ShowModbusWriteAuditStatement => GetModbusWriteService(
                            context,
                            ref modbusWriteService).ShowAudit(databaseName),
                        _ => SqlExecutor.ExecuteStatement(
                            tsdb,
                            databaseName,
                            executable,
                            controlPlane,
                            transaction,
                            new SqlExecutionOptions
                            {
                                CancellationToken = executionCancellation,
                                StreamResults = streamResults,
                                SessionContext = sessionContext,
                                CaptureProcedureResults = true,
                                DeadlineUtc = workbenchPreview ? DateTimeOffset.UtcNow.AddSeconds(30) : streamingDeadline,
                                MaxMaterializedRows = workbenchPreview && executable is SelectStatement or ExplainStatement or InsertStatement
                                    ? WorkbenchPreviewSql.MaximumMaterializedRows : null,
                                MaxMaterializedBytes = workbenchPreview && executable is SelectStatement or ExplainStatement or InsertStatement ? WorkbenchPreviewSql.MaximumResultBytes : null,
                                Caller = caller,
                                AllowDurationResults = context.Response.Headers[SqlFrameCodec.ResultVersionHeader].ToString()
                                    is SqlFrameCodec.NativeDurationResultVersion or SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion,
                                AllowDateTimeOffsetResults = context.Response.Headers[SqlFrameCodec.ResultVersionHeader]
                                    .ToString() is SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion,
                                AllowDateTime2Results = context.Response.Headers[SqlFrameCodec.ResultVersionHeader]
                                    == SqlFrameCodec.NativeDateTime2ResultVersion,
                                CanWrite = canWrite,
                                CanAdminister = canAdministerDatabase,
                                MaxRoutineStatements = routineOptions.MaxRoutineStatements,
                                MaxRoutineDepth = routineOptions.MaxRoutineDepth,
                                MaxRoutineResultRows = routineOptions.MaxRoutineResultRows,
                                MaxTriggerTransitionRows = routineOptions.MaxTriggerTransitionRows,
                                MaxTriggerTransitionBytes = routineOptions.MaxTriggerTransitionBytes,
                                MaxDeferredTriggerInvocations = routineOptions.MaxDeferredTriggerInvocations,
                                MaxDeferredTriggerBytes = routineOptions.MaxDeferredTriggerBytes,
                                TransactionCommitTimeoutMilliseconds = routineOptions.TransactionCommitTimeoutMilliseconds,
                                MaxWaitersPerRow = standaloneUpdate ? routineOptions.MaxWaitersPerRow : 0,
                                MaxUpdateLockWaitersPerDatabase = standaloneUpdate
                                    ? context.RequestServices.GetRequiredService<SqlHttpRequestAdmission>().MaxUpdateLockWaitersPerDatabase : null,
                                PreviewMaxRows = previewMaxRows,
                                PreviewMaxBytes = previewMaxRows is null ? null : workbenchPreview
                                    ? Math.Min(routineOptions.MaxPreviewBytes, WorkbenchPreviewSql.MaximumResultBytes) : routineOptions.MaxPreviewBytes,
                                Metrics = executionMetrics,
                                MeasurementInsertTiming = insertTiming,
                            }),
                    };
                    double updateExecuteMs = measureUpdate
                        ? Stopwatch.GetElapsedTime(updateExecutionStarted).TotalMilliseconds : 0;
                    if (insertTiming is not null)
                        SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.ExecutionTicks, executionStarted);
                    result = SqlResultBounds.Apply(result, previewMaxRows);
                    if (result is not SqlStreamingSelectResult)
                        executionSnapshot = executionMetrics?.Complete();
                    if (result is SqlTransactionContext started)
                        transaction = started;
                    else if (executable is CommitTransactionStatement or RollbackTransactionStatement)
                        transaction = null;

                    switch (result)
                    {
                        case ProcedureExecutionResult procedure:
                            {
                                recordsAffected = procedure.RecordsAffected;
                                int count = Math.Max(1, procedure.Results.Count);
                                if (!context.Response.HasStarted)
                                    context.Response.Headers["X-SonnetDB-Sql-Result-Count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                for (int index = 0; index < count; index++)
                                {
                                    executionCancellation.ThrowIfCancellationRequested();
                                    var selected = procedure.Results.Count == 0
                                        ? new SelectExecutionResult([], []) : procedure.Results[index];
                                    long returned = await WriteSelectAsync(context, selected, writerOptions).ConfigureAwait(false);
                                    metrics.AddReturnedRows(returned);
                                    await WriteEndAsync(context, writerOptions, returned, procedure.RecordsAffected,
                                        sw.Elapsed.TotalMilliseconds, selected.Truncated).ConfigureAwait(false);
                                }
                                break;
                            }
                        case SqlStreamingSelectResult stream:
                            {
                                using (stream)
                                {
                                    if (statements.Count == 1 && !context.Response.HasStarted)
                                        context.Response.Headers[SqlFrameCodec.StreamingResultHeader] = "1";
                                    streamingCancellation = stream.CancellationToken;
                                    long rowCount = await WriteStreamingSelectAsync(context, stream, writerOptions).ConfigureAwait(false);
                                    var elapsed = sw.Elapsed.TotalMilliseconds;
                                    await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: -1, elapsed,
                                        cancellationToken: stream.CancellationToken).ConfigureAwait(false);
                                    metrics.AddReturnedRows(rowCount);
                                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, rowCount, -1, failed: false,
                                        executionMetrics?.Complete(), queueWaitMs);
                                }
                                break;
                            }
                        case SelectExecutionResult sel:
                            {
                                long rowCount = await WriteSelectAsync(context, sel, writerOptions).ConfigureAwait(false);
                                metrics.AddReturnedRows(rowCount);
                                var elapsed = sw.Elapsed.TotalMilliseconds;
                                await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: -1, elapsed, sel.Truncated).ConfigureAwait(false);
                                RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, rowCount, -1, failed: false,
                                    executionSnapshot, queueWaitMs);
                                break;
                            }
                        case InsertExecutionResult ins:
                            {
                                if (!canWrite)
                                {
                                    metrics.RecordSqlError();
                                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                                        executionSnapshot, queueWaitMs);
                                    await WriteErrorAsync(context, "forbidden", "INSERT 需要 readwrite 或 admin 角色。").ConfigureAwait(false);
                                    return;
                                }
                                metrics.AddInsertedRows(ins.RowsInserted);
                                recordsAffected = ins.RowsInserted;
                                long rowCount = 0;
                                if (ins.Returning is { } returning)
                                {
                                    rowCount = await WriteSelectAsync(context, returning, writerOptions).ConfigureAwait(false);
                                    metrics.AddReturnedRows(rowCount);
                                }
                                var elapsed = sw.Elapsed.TotalMilliseconds;
                                long receiptStarted = SqlMeasurementInsertTiming.Start(insertTiming);
                                await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: ins.RowsInserted, elapsed,
                                    ins.Returning?.Truncated ?? false).ConfigureAwait(false);
                                if (insertTiming is not null)
                                    SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.ReceiptTicks, receiptStarted);
                                long diagnosticsStarted = SqlMeasurementInsertTiming.Start(insertTiming);
                                RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, rowCount, ins.RowsInserted, failed: false,
                                    executionSnapshot, queueWaitMs);
                                if (insertTiming is { IsMeasurement: true })
                                {
                                    SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.QueryDiagnosticsTicks, diagnosticsStarted);
                                    SqlQueryDiagnostics.RecordMeasurementInsert(insertTiming);
                                }
                                break;
                            }
                        case DeleteExecutionResult del:
                            {
                                if (!canWrite)
                                {
                                    metrics.RecordSqlError();
                                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                                        executionSnapshot, queueWaitMs);
                                    await WriteErrorAsync(context, "forbidden", "DELETE 需要 readwrite 或 admin 角色。").ConfigureAwait(false);
                                    return;
                                }
                                recordsAffected = del.TombstonesAdded;
                                long rowCount = 0;
                                if (del.Returning is { } returning)
                                {
                                    rowCount = await WriteSelectAsync(context, returning, writerOptions).ConfigureAwait(false);
                                    metrics.AddReturnedRows(rowCount);
                                }
                                var elapsed = sw.Elapsed.TotalMilliseconds;
                                await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: del.TombstonesAdded, elapsed,
                                    del.Returning?.Truncated ?? false).ConfigureAwait(false);
                                RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, rowCount, del.TombstonesAdded, failed: false,
                                    executionSnapshot, queueWaitMs);
                                break;
                            }
                        case RowsAffectedExecutionResult affected:
                            {
                                if (!canWrite)
                                {
                                    metrics.RecordSqlError();
                                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                                        executionSnapshot, queueWaitMs);
                                    await WriteErrorAsync(context, "forbidden", "该语句需要 readwrite 或 admin 角色。").ConfigureAwait(false);
                                    return;
                                }
                                recordsAffected = affected.RowsAffected;
                                long updateResponseStarted = measureUpdate ? Stopwatch.GetTimestamp() : 0;
                                long rowCount = 0;
                                if (affected.Returning is { } returning)
                                {
                                    rowCount = await WriteSelectAsync(context, returning, writerOptions).ConfigureAwait(false);
                                    metrics.AddReturnedRows(rowCount);
                                }
                                var elapsed = sw.Elapsed.TotalMilliseconds;
                                await WriteEndAsync(context, writerOptions, rowCount, recordsAffected: affected.RowsAffected, elapsed,
                                    affected.Returning?.Truncated ?? false).ConfigureAwait(false);
                                SqlStageTimings? stages = updateParseMs is double parseMs
                                    ? new SqlStageTimings(parseMs, updateBindMs, updateExecuteMs,
                                        Stopwatch.GetElapsedTime(updateResponseStarted).TotalMilliseconds, DiagnosticsMs: null)
                                    : null;
                                RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, rowCount, affected.RowsAffected, failed: false,
                                    executionSnapshot, queueWaitMs, stages);
                                break;
                            }
                        default:
                            {
                                // CREATE MEASUREMENT、CREATE USER 等 DDL：返回受影响行数 0。
                                // 控制面语句已在上面按 admin-only / self-service 细分鉴权，这里仅校验需 canWrite 的普通 DDL。
                                if (!IsControlPlaneStatement(executable) && !canWrite)
                                {
                                    metrics.RecordSqlError();
                                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                                        executionSnapshot, queueWaitMs);
                                    await WriteErrorAsync(context, "forbidden", "DDL 需要 readwrite 或 admin 角色。").ConfigureAwait(false);
                                    return;
                                }
                                var elapsed = sw.Elapsed.TotalMilliseconds;
                                await WriteEndAsync(context, writerOptions, rowCount: 0, recordsAffected: 0, elapsed).ConfigureAwait(false);
                                RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, elapsed, 0, 0, failed: false,
                                    executionSnapshot, queueWaitMs);
                                break;
                            }
                    }
                }
                catch (OperationCanceledException ex) when (context.RequestAborted.IsCancellationRequested
                    || ex.CancellationToken == context.RequestAborted && ex.CancellationToken.CanBeCanceled)
                {
                    return;
                }
                catch (OperationCanceledException) when (streamingDeadline is { } deadline
                    && (streamingCancellation.IsCancellationRequested || deadline <= DateTimeOffset.UtcNow))
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionMetrics?.Complete(), queueWaitMs);
                    if (context.Response.HasStarted)
                        context.Abort();
                    else
                        await WriteErrorAsync(context, "sql_timeout", "SQL 查询超过语句总时限。").ConfigureAwait(false);
                    return;
                }
                catch (ControlPlaneAccessDeniedException ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    await WriteErrorAsync(context, "forbidden", ex.Message).ConfigureAwait(false);
                    return;
                }
                catch (TableConstraintException ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    await WriteSqlErrorAsync(context, ex.ErrorCode, ex, "execute").ConfigureAwait(false);
                    return;
                }
                catch (RoutineExecutionException ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    await WriteSqlErrorAsync(context, ex.Code, ex, "execute").ConfigureAwait(false);
                    return;
                }
                catch (ModbusWriteException ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    await WriteErrorAsync(context, ex.Code, ex.Message).ConfigureAwait(false);
                    return;
                }
                catch (TimeSeriesWriteRecoveryRequiredException ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    var recovery = precedingWrite && !ex.MayHaveWritten
                        ? new TimeSeriesWriteRecoveryRequiredException(ex, mayHaveWritten: true)
                        : ex;
                    await WriteSqlErrorAsync(context, "sql_error", recovery, "execute").ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    metrics.RecordSqlError();
                    RecordSlow(diagnostics, diagnosticsDatabase, diagnosticsSql, sw.Elapsed.TotalMilliseconds, 0, 0, failed: true,
                        executionSnapshot ?? executionMetrics?.Complete(), queueWaitMs);
                    await WriteSqlErrorAsync(context, "sql_error", ex, "execute").ConfigureAwait(false);
                    return;
                }

                precedingWrite |= recordsAffected > 0 || (recordsAffected == -1 && RequiresWritePermission(parsed));
                if (dmlBatch?[s].ExpectedRecordsAffected is { } expected && recordsAffected != expected)
                {
                    await WriteDmlBatchEndAsync(context, writerOptions, s + 1,
                        SqlTransactionDmlBatchProtocol.RecordsAffectedMismatch).ConfigureAwait(false);
                    return;
                }
            }

            if (dmlBatch is not null)
                await WriteDmlBatchEndAsync(context, writerOptions, statements.Count,
                    SqlTransactionDmlBatchProtocol.Completed).ConfigureAwait(false);

            if (!retainTransaction && transaction is not null && !transaction.IsCompleted)
            {
                metrics.RecordSqlError();
                await WriteErrorAsync(context, "sql_error", "SQL batch 结束时仍有未提交的轻事务。").ConfigureAwait(false);
            }
        }
        finally
        {
            if (!retainTransaction && transaction is { IsCompleted: false })
                SqlExecutor.ExecuteStatement(tsdb, databaseName, new RollbackTransactionStatement(), null, transaction);
        }
    }

    private static SqlStatement BindPreciseParameters(HttpContext context, SqlStatement parsed, SqlRequest request)
    {
        if (context.Response.Headers[SqlFrameCodec.ResultVersionHeader] != SqlFrameCodec.NativeDateTime2ResultVersion)
            throw new InvalidOperationException("精确 SQL 参数需要 v7 能力。");
        return BindParameters(parsed, request);
    }

    private static int? ResolvePreviewMaxRows(SqlRequest request, SqlExecutionResourceOptions options)
    {
        if (request.PreviewMaxRows is not { } requested)
            return null;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requested);
        return Math.Min(requested, options.MaxResultRows);
    }

    private static SqlStatement BindParameters(SqlStatement statement, SqlRequest request)
    {
        if (request.TypedParameters is { } payload)
        {
            if (request.Parameters is { Count: > 0 })
                throw new InvalidOperationException("基础参数与精确参数不能混用。");
            var typed = SqlExecuteFrameCodec.DecodeRequest(payload);
            if (typed.Db.Length != 0 || typed.Sql != request.Sql)
                throw new FrameFormatException("精确参数载荷与 SQL 请求身份不一致。");
            return SqlParameterBinder.Bind(statement, SqlTypedParameterCodec.ToSqlParameters(typed.Parameters));
        }
        if (request.Parameters is null || request.Parameters.Count == 0)
            return statement;

        var parameters = new SqlParameters();
        foreach (var pair in request.Parameters)
        {
            parameters.AddNamed(pair.Key, ToSqlParameterValue(pair.Key, pair.Value));
        }

        return SqlParameterBinder.Bind(statement, parameters);
    }

    private static object? ToSqlParameterValue(string name, JsonElementValue value)
        => value.Kind switch
        {
            ScalarKind.Null => null,
            ScalarKind.String => value.StringValue
                ?? throw new InvalidOperationException($"参数 '{name}' 缺少 stringValue。"),
            ScalarKind.Integer => value.IntegerValue
                ?? throw new InvalidOperationException($"参数 '{name}' 缺少 integerValue。"),
            ScalarKind.Double => value.DoubleValue
                ?? throw new InvalidOperationException($"参数 '{name}' 缺少 doubleValue。"),
            ScalarKind.Boolean => value.BooleanValue
                ?? throw new InvalidOperationException($"参数 '{name}' 缺少 booleanValue。"),
            _ => throw new InvalidOperationException($"参数 '{name}' 的类型 {value.Kind} 不受支持。"),
        };

    private static async Task<long> WriteSelectAsync(HttpContext context, SelectExecutionResult result, JsonWriterOptions options)
    {
        await WriteSelectMetaAsync(context, options, result.Columns, result.ColumnSchema, result.ColumnInfo,
            result.Rows, context.RequestAborted).ConfigureAwait(false);
        for (int row = 0; row < result.Rows.Count; row++)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            _ = WriteSelectRow(context, options, result.Rows[row]);
            await context.Response.BodyWriter.WriteAsync(_newline, context.RequestAborted).ConfigureAwait(false);
        }
        return result.Rows.Count;
    }

    private static async Task<long> WriteStreamingSelectAsync(HttpContext context, SqlStreamingSelectResult result, JsonWriterOptions options)
    {
        var cancellationToken = result.CancellationToken;
        await WriteSelectMetaAsync(context, options, result.Columns, result.ColumnSchema, result.ColumnInfo,
            rows: null, cancellationToken).ConfigureAwait(false);
        var body = context.Response.BodyWriter;
        long count = 0;
        long bufferedBytes = 0;
        while (result.MoveNext())
        {
            bufferedBytes += WriteSelectRow(context, options, result.Current) + 1;
            body.Write(_newline);
            count++;
            if (count % 64 == 0 || bufferedBytes >= 64 * 1024)
            {
                var flush = await body.FlushAsync(cancellationToken).ConfigureAwait(false);
                EnsureStreamingFlush(context, flush, cancellationToken);
                bufferedBytes = 0;
            }
        }
        return count;
    }

    private static async Task WriteSelectMetaAsync(
        HttpContext context, JsonWriterOptions options, IReadOnlyList<string> columns,
        IReadOnlyList<TableColumn>? columnSchema, IReadOnlyList<SelectColumnInfo>? columnInfo,
        IReadOnlyList<IReadOnlyList<object?>>? rows, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = context.Response.BodyWriter;

        var columnTypes = new string[columns.Count];
        ResultColumnSchema[]? columnSchemas = columnSchema is not null || columnInfo is not null
            ? new ResultColumnSchema[columns.Count]
            : null;
        for (int column = 0; column < columnTypes.Length; column++)
        {
            if (columnSchema is { } declaredColumns)
            {
                var declared = declaredColumns[column];
                columnTypes[column] = ToColumnTypeCode(declared.DataType);
                columnSchemas![column] = new ResultColumnSchema(
                    columnTypes[column],
                    declared.IsNullable,
                    declared.IsPrimaryKey,
                    declared.IsAutoIncrement,
                    declared.IsRowVersion)
                {
                    NumericPrecision = declared.DataType == TableColumnType.Decimal ? declared.DecimalPrecision : null,
                    NumericScale = declared.DataType == TableColumnType.Decimal ? declared.DecimalScale : null,
                    DeclaredNullable = declared.IsNullable,
                };
                continue;
            }

            var info = columnInfo?[column];
            if (info is not null)
            {
                columnTypes[column] = info.DataType is { } declaredType ? ToColumnTypeCode(declaredType) : "object";
                columnSchemas![column] = new ResultColumnSchema(
                    columnTypes[column],
                    info.IsNullable ?? true,
                    info.IsKey,
                    info.IsAutoIncrement,
                    info.IsRowVersion)
                {
                    NumericPrecision = info.NumericPrecision,
                    NumericScale = info.NumericScale,
                    ColumnSize = info.ColumnSize,
                    DeclaredNullable = info.IsNullable,
                    RequiresRefresh = info.RequiresRefresh,
                };
                continue;
            }

            string? sampledType = null;
            for (int row = 0; rows is not null && row < rows.Count; row++)
            {
                var value = rows[row][column];
                if (value is null)
                    continue;
                string currentType = ToRuntimeColumnTypeCode(value);
                if (sampledType is not null && sampledType != currentType)
                {
                    sampledType = "object";
                    break;
                }
                sampledType = currentType;
            }
            columnTypes[column] = sampledType ?? "object";
            if (columnSchemas is not null)
                columnSchemas[column] = new ResultColumnSchema(
                    columnTypes[column], true, false, false, false);
        }

        var meta = new ResultMeta("meta", columns)
        {
            ColumnTypes = columnTypes,
            ColumnSchemas = columnSchemas,
        };
        await using (var metaWriter = new Utf8JsonWriter(body, options))
        {
            JsonSerializer.Serialize(metaWriter, meta, ServerJsonContext.Default.ResultMeta);
        }
        var flush = await body.WriteAsync(_newline, cancellationToken).ConfigureAwait(false);
        if (rows is null)
            EnsureStreamingFlush(context, flush, cancellationToken);
    }

    private static long WriteSelectRow(HttpContext context, JsonWriterOptions options, IReadOnlyList<object?> row)
    {
        var body = context.Response.BodyWriter;
        string resultVersion = context.Response.Headers[SqlFrameCodec.ResultVersionHeader].ToString();
        using var rowWriter = new Utf8JsonWriter(body, options);
        NdjsonRowWriter.WriteRow(rowWriter, row,
            resultVersion is SqlFrameCodec.NativeDateTimeResultVersion or SqlFrameCodec.NativeDurationResultVersion
                or SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion,
            resultVersion is SqlFrameCodec.NativeDurationResultVersion or SqlFrameCodec.NativeDateTimeOffsetResultVersion
                or SqlFrameCodec.NativeDateTime2ResultVersion,
            resultVersion is SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion);
        return rowWriter.BytesCommitted + rowWriter.BytesPending;
    }

    internal static void EnsureStreamingFlush(
        HttpContext context, FlushResult flush, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (flush.IsCanceled || flush.IsCompleted)
        {
            context.Abort();
            throw new OperationCanceledException(context.RequestAborted);
        }
    }

    private static string ToColumnTypeCode(TableColumnType type) => type switch
    {
        TableColumnType.Int64 => "int64",
        TableColumnType.Float64 => "float64",
        TableColumnType.Decimal => "decimal",
        TableColumnType.Boolean => "boolean",
        TableColumnType.DateTime => "datetime",
        TableColumnType.DateTime2 => "datetime2",
        TableColumnType.Time => "time",
        TableColumnType.Duration => "duration",
        TableColumnType.DateTimeOffset => "datetimeoffset",
        TableColumnType.Blob => "blob",
        _ => "string",
    };

    private static string ToRuntimeColumnTypeCode(object value) => value switch
    {
        long or int or short or byte or sbyte or ushort or uint => "int64",
        float or double => "float64",
        decimal => "decimal",
        bool => "boolean",
        DateTime => "datetime",
        TimeSpan => "duration",
        DateTimeOffset => "datetimeoffset",
        string or TimeOnly or Guid or byte[] => "string",
        GeoPoint => "geopoint",
        float[] or Memory<float> or ReadOnlyMemory<float> => "vector",
        _ => "object",
    };

    private static async Task<bool> NegotiateDateTimeResultAsync(HttpContext context)
    {
        string version = context.Request.Headers[SqlFrameCodec.ResultVersionHeader].ToString();
        if (version.Length == 0 || version is "1" or "2" or "3")
            return true;
        if (version is SqlFrameCodec.NativeDateTimeResultVersion or SqlFrameCodec.NativeDurationResultVersion or SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion)
        {
            context.Response.Headers[SqlFrameCodec.ResultVersionHeader] = version;
            return true;
        }
        // 在执行 SQL 前拒绝未知版本，尤其不能在批次写入后才发现合同不兼容。
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body,
            new ErrorResponse("unsupported_result_version", "不支持请求的 SQL 结果格式版本。"),
            ServerJsonContext.Default.ErrorResponse, context.RequestAborted).ConfigureAwait(false);
        return false;
    }

    private static async Task WriteEndAsync(
        HttpContext context,
        JsonWriterOptions options,
        long rowCount,
        int recordsAffected,
        double elapsedMs,
        bool truncated = false,
        CancellationToken? cancellationToken = null)
    {
        var writeCancellation = cancellationToken ?? context.RequestAborted;
        writeCancellation.ThrowIfCancellationRequested();
        var body = context.Response.BodyWriter;
        var end = new ResultEnd("end", rowCount, recordsAffected, elapsedMs) { Truncated = truncated };
        await using (var w = new Utf8JsonWriter(body, options))
        {
            JsonSerializer.Serialize(w, end, ServerJsonContext.Default.ResultEnd);
        }
        // WriteAsync 已刷新完整的 NDJSON 行。若管道取消了该次刷新，保留原有的补刷。
        var flush = await body.WriteAsync(_newline, writeCancellation).ConfigureAwait(false);
        if (cancellationToken.HasValue)
            EnsureStreamingFlush(context, flush, writeCancellation);
        else if (flush.IsCanceled)
            await body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteDmlBatchEndAsync(
        HttpContext context, JsonWriterOptions options, int statementsExecuted, string stopReason)
    {
        var body = context.Response.BodyWriter;
        var end = new SqlTransactionDmlBatchEnd(
            SqlTransactionDmlBatchProtocol.EndRecordType, statementsExecuted, stopReason);
        await using (var writer = new Utf8JsonWriter(body, options))
        {
            JsonSerializer.Serialize(writer, end, ServerJsonContext.Default.SqlTransactionDmlBatchEnd);
        }
        var flush = await body.WriteAsync(_newline, context.RequestAborted).ConfigureAwait(false);
        if (flush.IsCanceled)
            await body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    private static Task WriteSqlErrorAsync(
        HttpContext context,
        string transportCode,
        Exception exception,
        string operation)
    {
        SqlErrorInfo detail = SqlErrorMapper.Map(exception, operation);
        // Keep the historical sql_error transport envelope for ordinary parser/execution
        // failures, but expose product-boundary errors directly so ORM providers can make
        // a deterministic mapping decision without parsing localized text.  The same code
        // is still emitted in ErrorResponse.Code for clients that consume the envelope.
        if (detail.Code == SqlErrorCodes.RelationalTypeUnsupported
            || detail.Code == KvReadOverloadedException.Code
            || detail.Code == TimeSeriesWriteRecoveryRequiredException.ErrorCode
            || detail.Code == TimeSeriesWriteRecoveryRequiredException.PartialErrorCode
            || detail.Code == RoutineErrorCodes.CommitUnknown
            || exception is SequenceException or SqlRowLockException)
            transportCode = detail.Code;
        return WriteErrorAsync(context, transportCode, detail.Message, detail);
    }

    private static async Task WriteErrorAsync(
        HttpContext context,
        string code,
        string message,
        SqlErrorInfo? sqlError = null)
    {
        // 若响应尚未开始：用 4xx 状态码
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = code switch
            {
                "forbidden" or RoutineErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
                "db_not_found" => StatusCodes.Status404NotFound,
                "unauthorized" => StatusCodes.Status401Unauthorized,
                SqlRowLockException.NotAvailable or SqlRowLockException.Deadlock => StatusCodes.Status409Conflict,
                KvReadOverloadedException.Code => StatusCodes.Status503ServiceUnavailable,
                TimeSeriesWriteRecoveryRequiredException.ErrorCode => StatusCodes.Status503ServiceUnavailable,
                TimeSeriesWriteRecoveryRequiredException.PartialErrorCode => StatusCodes.Status503ServiceUnavailable,
                RoutineErrorCodes.CommitUnknown => StatusCodes.Status503ServiceUnavailable,
                "modbus_write_audit_unavailable" => StatusCodes.Status503ServiceUnavailable,
                "modbus_write_timeout" => StatusCodes.Status504GatewayTimeout,
                "sql_timeout" => StatusCodes.Status504GatewayTimeout,
                "modbus_write_connection_error" => StatusCodes.Status502BadGateway,
                _ => StatusCodes.Status400BadRequest,
            };
            context.Response.ContentType = "application/json; charset=utf-8";
            if (code == KvReadOverloadedException.Code)
                context.Response.Headers.RetryAfter = "1";
            var err = new ErrorResponse(
                code,
                message,
                sqlError?.Code,
                sqlError?.Position,
                sqlError?.Hint);
            await JsonSerializer.SerializeAsync(context.Response.Body, err, ServerJsonContext.Default.ErrorResponse, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // 已经在 ndjson 流中：附加一条错误行（type=error）
        var body = context.Response.BodyWriter;
        await using (var w = new Utf8JsonWriter(body, new JsonWriterOptions { Indented = false }))
        {
            JsonSerializer.Serialize(
                w,
                new ErrorResponse(code, message, sqlError?.Code, sqlError?.Position, sqlError?.Hint),
                ServerJsonContext.Default.ErrorResponse);
        }
        var flush = await body.WriteAsync(_newline, context.RequestAborted).ConfigureAwait(false);
        if (flush.IsCanceled)
            await body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// 按当前数据库的 Admin 权限与服务端管理权限分别校验 Modbus DDL 和控制面 SQL。
    /// </summary>
    private static bool TryAuthorizeStatement(
        HttpContext context,
        SqlStatement statement,
        bool canAdministerDatabase,
        bool isServerAdmin,
        out string errorMessage)
    {
        if (IsAdminOnlyModbusStatement(statement) && !canAdministerDatabase)
        {
            errorMessage = "Modbus 基础设施定义、远端控制写和写审计需要当前数据库的 Admin 权限。";
            return false;
        }

        if (IsAdminOnlyControlPlaneStatement(statement) && !isServerAdmin)
        {
            errorMessage = "控制面 SQL（CREATE USER / GRANT / CREATE DATABASE / SHOW USERS 等）仅 admin 可执行。";
            return false;
        }

        if (IsSelfServiceControlPlaneStatement(statement) && !(isServerAdmin || HasSelfServiceControlPlaneAccess(context)))
        {
            errorMessage = "SHOW GRANTS / SHOW TOKENS / ISSUE TOKEN / REVOKE TOKEN 仅动态用户本人可执行，admin 除外。";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private static bool HasSelfServiceControlPlaneAccess(HttpContext context)
        => BearerAuthMiddleware.GetUser(context) is AuthenticatedUser { IsSuperuser: false };

    /// <summary>判别是否为需要通过服务端控制面执行的 SQL。</summary>
    internal static bool IsControlPlaneStatement(SqlStatement statement)
        => IsAdminOnlyControlPlaneStatement(statement) || IsSelfServiceControlPlaneStatement(statement);

    /// <summary>判别是否为仅 admin 可执行的控制面语句。</summary>
    private static bool IsAdminOnlyControlPlaneStatement(SqlStatement statement) => statement is
        CreateUserStatement or
        AlterUserPasswordStatement or
        DropUserStatement or
        GrantStatement or
        RevokeStatement or
        CreateDatabaseStatement or
        DropDatabaseStatement or
        ShowUsersStatement;

    /// <summary>判别是否为普通动态用户可按“仅自己”执行的控制面语句。</summary>
    private static bool IsSelfServiceControlPlaneStatement(SqlStatement statement) => statement is
        ShowGrantsStatement or
        ShowTokensStatement or
        IssueTokenStatement or
        RevokeTokenStatement;

    /// <summary>判别是否为仅 admin 可执行的 Modbus 数据面 DDL。</summary>
    private static bool IsAdminOnlyModbusStatement(SqlStatement statement) => statement is
        CreateModbusSourceStatement or
        CreateModbusEndpointStatement or
        CreateTableStatement { ModbusBinding: not null } or
        WriteModbusStatement or
        ShowModbusWriteAuditStatement;

    /// <summary>
    /// 判别是否为需要数据库写权限的数据面语句。
    /// </summary>
    internal static bool RequiresWritePermission(SqlStatement statement) => SqlSequenceRuntime.Contains(statement) || statement is not
        (SelectStatement or
        CallProcedureStatement or
        ShowMeasurementsStatement or
        ShowTablesStatement or
        ShowViewsStatement or
        ShowMaterializedViewsStatement or
        ShowProceduresStatement or
        ShowTriggersStatement or
        ShowTableIndexesStatement or
        ShowDocumentCollectionsStatement or
        ShowDocumentIndexesStatement or
        ShowFullTextIndexesStatement or
        ShowGraphsStatement or
        ShowPropertyGraphsStatement or
        ShowModbusSourcesStatement or
        ShowModbusEndpointsStatement or
        ShowModbusWriteAuditStatement or
        DescribeMeasurementStatement or
        DescribeTableStatement or
        DescribeViewStatement or
        DescribeMaterializedViewStatement or
        DescribeProcedureStatement or
        DescribeTriggerStatement or
        ExplainRoutineStatement or
        ShowRoutineDiagnosticsStatement or
        DescribeDocumentCollectionStatement or
        DescribeGraphStatement or
        DescribePropertyGraphStatement or
        DescribeModbusSourceStatement or
        DescribeModbusEndpointStatement or
        DescribeModbusTableStatement or
        ExplainStatement or
        ShowDatabasesStatement);

    private static string ResolveRoutineCaller(HttpContext context, bool isAdmin)
    {
        if (BearerAuthMiddleware.GetUser(context) is { } user)
            return user.UserName;
        return isAdmin ? "admin" : "remote";
    }

    private static string ResolveModbusWritePrincipal(HttpContext context, string caller)
    {
        if (BearerAuthMiddleware.GetUser(context) is not null)
            return caller;

        string authorization = context.Request.Headers.Authorization.ToString();
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(authorization));
        return "credential:" + Convert.ToHexString(digest.AsSpan(0, 16));
    }

    internal static string RedactSqlForDiagnostics(string sql)
    {
        int writeIndex = sql.IndexOf("WRITE", StringComparison.OrdinalIgnoreCase);
        if (writeIndex >= 0
            && sql.AsSpan(writeIndex + "WRITE".Length)
                .IndexOf("MODBUS", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return "WRITE MODBUS <redacted>";
        }

        return sql;
    }

    private static ModbusWriteService GetModbusWriteService(
        HttpContext context,
        ref ModbusWriteService? service)
    {
        if (service is not null)
            return service;

        try
        {
            service = context.RequestServices.GetRequiredService<ModbusWriteService>();
            return service;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ModbusWriteException(
                "modbus_write_audit_unavailable",
                "Modbus 写审计无法加载；操作已失败关闭。",
                exception);
        }
    }

    internal static void RecordSlow(
        SlowQueryDiagnostics? diagnostics,
        string database,
        string sql,
        double elapsedMs,
        long rowCount,
        int recordsAffected,
        bool failed,
        SqlExecutionMetricsSnapshot? executionMetrics = null,
        double queueWaitMs = 0,
        SqlStageTimings? stageTimings = null)
    {
        diagnostics?.Record(
            database,
            sql,
            elapsedMs,
            rowCount,
            recordsAffected,
            failed,
            executionMetrics,
            queueWaitMs,
            stageTimings);
    }
}
