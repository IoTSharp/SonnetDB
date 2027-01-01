using System.Data;
using System.Data.Common;
using SonnetDB.Data.Internal;
using SonnetDB.Engine;
using SonnetDB.Ingest;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;

namespace SonnetDB.Data.Embedded;

/// <summary>
/// 嵌入式连接实现：直接打开本地目录上的 <see cref="Tsdb"/>，并在进程内共享。
/// </summary>
internal sealed class EmbeddedConnectionImpl : IConnectionImpl
{
    private readonly SndbConnectionStringBuilder _builder;
    private readonly object _streamSync = new();
    private readonly HashSet<StreamingExecutionResult> _streams = [];
    private Tsdb? _tsdb;
    private SqlSessionContext? _session;
    private ConnectionState _state = ConnectionState.Closed;
    private bool _closing;

    public EmbeddedConnectionImpl(SndbConnectionStringBuilder builder)
    {
        _builder = builder;
    }

    public string DataSource => _builder.ResolveEmbeddedDataSource();

    public string Database => DataSource;

    public string ServerVersion => typeof(Tsdb).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    public ConnectionState State => _state;

    internal Tsdb? Tsdb => _tsdb;
    internal Guid? SessionId => _session?.Id;

    public void Open()
    {
        if (_state == ConnectionState.Open) return;
        var path = _builder.ResolveEmbeddedDataSource();
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("ConnectionString 缺少 'Data Source'。");

        Tsdb database = SharedSndbRegistry.Acquire(_builder.CreateEmbeddedOptions(path));
        try
        {
            _session = new SqlSessionContext(database);
            _tsdb = database;
            _state = ConnectionState.Open;
        }
        catch
        {
            SharedSndbRegistry.Release(database);
            throw;
        }
    }

    public ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Open();
        return ValueTask.CompletedTask;
    }

    public void Close()
    {
        Tsdb? database;
        SqlSessionContext? session;
        StreamingExecutionResult[] streams;
        lock (_streamSync)
        {
            if (_state == ConnectionState.Closed)
                return;
            if (_closing)
                throw new InvalidOperationException("连接正在关闭。");
            database = _tsdb;
            session = _session;
            streams = _streams.ToArray();
            _closing = true;
        }

        try
        {
            foreach (var stream in streams)
                stream.Dispose();

            // 会话清理失败时保留引用，使调用方可以重试 Close。
            session?.Dispose();
            lock (_streamSync)
            {
                _tsdb = null;
                _session = null;
                _state = ConnectionState.Closed;
            }
            if (database is not null)
                SharedSndbRegistry.Release(database);
        }
        finally
        {
            lock (_streamSync)
                _closing = false;
        }
    }

    public void Dispose() => Close();

    public IExecutionResult Execute(string sql, SndbParameterCollection parameters, CommandBehavior behavior, object? transactionState)
        => ExecuteCore(sql, parameters, behavior, transactionState, CancellationToken.None);

    /// <summary>
    /// 在嵌入式引擎中解析、绑定并执行 SQL，确保异步调用的取消令牌能进入 Core 执行循环。
    /// </summary>
    private IExecutionResult ExecuteCore(
        string sql,
        SndbParameterCollection parameters,
        CommandBehavior behavior,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        var transaction = GetTransactionContext(transactionState);

        // 客户端拦截 SQL Console 风格元命令：USE / SELECT current_database() / SHOW CURRENT_DATABASE。
        // 嵌入式模式下 "database" 等价于 Data Source 路径，无法切换；USE 视为不支持。
        var meta = SqlMetaCommand.TryParse(sql, out var requestedDb);
        if (meta == MetaKind.CurrentDatabase)
        {
            return MaterializedExecutionResult.FromSelect(SqlMetaCommand.BuildCurrentDatabaseResult(Database));
        }
        if (meta == MetaKind.UseDatabase)
        {
            throw new NotSupportedException(
                $"嵌入式模式下不支持 USE：当前连接已绑定到 Data Source = '{DataSource}'，" +
                $"切换到 '{requestedDb}' 请关闭连接后用新的 ConnectionString 重新打开。");
        }

        var statement = SqlParser.Parse(sql);
        if (statement is BeginTransactionStatement or CommitTransactionStatement or RollbackTransactionStatement)
            throw new InvalidOperationException("请通过 SndbConnection.BeginTransaction()/SndbTransaction 控制事务。");

        // #213：把 ADO 参数值绑定进已解析 AST（值绑定而非字符串拼接，防注入 + 复用解析缓存）。
        statement = SqlParameterBinder.Bind(statement, ToSqlParameters(parameters));

        var session = _session;
        var result = SqlExecutor.ExecuteStatement(
            _tsdb,
            databaseName: null,
            statement,
            controlPlane: null,
            transaction,
            new SqlExecutionOptions
            {
                CancellationToken = cancellationToken,
                SessionContext = session,
                CaptureProcedureResults = true,
                StreamResults = transaction is null && (behavior & CommandBehavior.SequentialAccess) != 0,
            });
        return result switch
        {
            ProcedureExecutionResult procedure => new ProcedureExecutionResultAdapter(procedure.Results,
                procedure.OutputParameters, procedure.ReturnValue, procedure.RecordsAffected, ProcedureCallSnapshot.ForLegacyCall()),
            SqlStreamingSelectResult stream => TrackStreamingResult(stream, session),
            SelectExecutionResult select => MaterializedExecutionResult.FromSelect(select),
            InsertExecutionResult { Returning: { } returning } insert =>
                MaterializedExecutionResult.FromSelect(returning, insert.RowsInserted),
            InsertExecutionResult insert => MaterializedExecutionResult.NonQuery(insert.RowsInserted),
            DeleteExecutionResult { Returning: { } returning } delete =>
                MaterializedExecutionResult.FromSelect(returning, delete.TombstonesAdded),
            DeleteExecutionResult delete => MaterializedExecutionResult.NonQuery(delete.TombstonesAdded),
            RowsAffectedExecutionResult { Returning: { } returning } affected =>
                MaterializedExecutionResult.FromSelect(returning, affected.RowsAffected),
            RowsAffectedExecutionResult affected => MaterializedExecutionResult.NonQuery(affected.RowsAffected),
            null => MaterializedExecutionResult.NonQuery(0),
            _ => MaterializedExecutionResult.NonQuery(0),
        };
    }

    private StreamingExecutionResult TrackStreamingResult(SqlStreamingSelectResult stream, SqlSessionContext? session)
    {
        try
        {
            lock (_streamSync)
            {
                if (_closing || _state != ConnectionState.Open || session is null || !ReferenceEquals(_session, session))
                    throw new InvalidOperationException("连接已经关闭。");
                var result = new StreamingExecutionResult(stream, ReleaseStreamingResult);
                _streams.Add(result);
                return result;
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void ReleaseStreamingResult(StreamingExecutionResult stream)
    {
        lock (_streamSync)
            _streams.Remove(stream);
    }

    public Task<IExecutionResult> ExecuteAsync(
        string sql,
        SndbParameterCollection parameters,
        CommandBehavior behavior,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(ExecuteCore(sql, parameters, behavior, transactionState, cancellationToken));
    }

    /// <summary>执行已经完整预检的嵌入式多语句命令，并保留每条语句的结果集。</summary>
    internal Task<IExecutionResult> ExecuteScriptAsync(
        IReadOnlyList<string> statements,
        SndbParameterCollection parameters,
        CommandBehavior behavior,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentNullException.ThrowIfNull(parameters);
        cancellationToken.ThrowIfCancellationRequested();
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        SqlParameters sqlParameters = ToSqlParameters(parameters);
        var boundStatements = new SqlStatement[statements.Count];
        for (int index = 0; index < statements.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            boundStatements[index] = SqlParameterBinder.Bind(
                SqlParser.Parse(statements[index]),
                sqlParameters);
        }

        SqlTransactionContext? initialTransaction = GetTransactionContext(transactionState);
        if (!boundStatements.Any(IsTransactionControl))
        {
            IExecutionResult first = ConvertScriptResult(ExecuteBoundStatement(
                boundStatements[0], initialTransaction, behavior, cancellationToken));
            return Task.FromResult<IExecutionResult>(new BatchExecutionResult(
                first,
                boundStatements.Length,
                (index, token) => Task.FromResult(ConvertScriptResult(ExecuteBoundStatement(
                    boundStatements[index], initialTransaction, behavior, token)))));
        }

        var results = new List<IExecutionResult>(boundStatements.Length);
        SqlTransactionContext? transaction = initialTransaction;
        try
        {
            foreach (SqlStatement statement in boundStatements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object? raw = ExecuteBoundStatement(
                    statement, transaction, behavior, cancellationToken, returnRawResult: true);
                if (raw is SqlTransactionContext started)
                    transaction = started;
                else if (statement is CommitTransactionStatement or RollbackTransactionStatement)
                    transaction = null;
                results.Add(ConvertScriptResult(raw));
            }

            if (transaction is not null && !transaction.IsCompleted)
                throw new InvalidOperationException("SQL 脚本结束时仍有未提交的轻事务。");

            return Task.FromResult<IExecutionResult>(new MaterializedBatchExecutionResult(results));
        }
        catch
        {
            foreach (IExecutionResult result in results)
                result.Dispose();
            if (transaction is { IsCompleted: false })
            {
                SqlExecutor.ExecuteStatement(
                    _tsdb,
                    databaseName: null,
                    new RollbackTransactionStatement(),
                    controlPlane: null,
                    transaction,
                    new SqlExecutionOptions { SessionContext = _session });
            }
            throw;
        }
    }

    private object? ExecuteBoundStatement(
        SqlStatement statement,
        SqlTransactionContext? transaction,
        CommandBehavior behavior,
        CancellationToken cancellationToken,
        bool returnRawResult = false)
    {
        object? result = SqlExecutor.ExecuteStatement(
            _tsdb!,
            databaseName: null,
            statement,
            controlPlane: null,
            transaction,
            new SqlExecutionOptions
            {
                CancellationToken = cancellationToken,
                SessionContext = _session,
                CaptureProcedureResults = true,
                StreamResults = transaction is null
                    && (behavior & CommandBehavior.SequentialAccess) != 0,
            });
        return result;
    }

    private static bool IsTransactionControl(SqlStatement statement)
        => statement is BeginTransactionStatement
            or CommitTransactionStatement
            or RollbackTransactionStatement
            or SavepointStatement
            or RollbackToSavepointStatement
            or ReleaseSavepointStatement;

    private IExecutionResult ConvertScriptResult(object? result)
        => result switch
        {
            ProcedureExecutionResult procedure => new ProcedureExecutionResultAdapter(
                procedure.Results,
                procedure.OutputParameters,
                procedure.ReturnValue,
                procedure.RecordsAffected,
                ProcedureCallSnapshot.ForLegacyCall()),
            SqlStreamingSelectResult stream => TrackStreamingResult(stream, _session),
            SelectExecutionResult select => MaterializedExecutionResult.FromSelect(select),
            InsertExecutionResult { Returning: { } returning } insert =>
                MaterializedExecutionResult.FromSelect(returning, insert.RowsInserted),
            InsertExecutionResult insert => MaterializedExecutionResult.NonQuery(insert.RowsInserted),
            DeleteExecutionResult { Returning: { } returning } delete =>
                MaterializedExecutionResult.FromSelect(returning, delete.TombstonesAdded),
            DeleteExecutionResult delete => MaterializedExecutionResult.NonQuery(delete.TombstonesAdded),
            RowsAffectedExecutionResult { Returning: { } returning } affected =>
                MaterializedExecutionResult.FromSelect(returning, affected.RowsAffected),
            RowsAffectedExecutionResult affected => MaterializedExecutionResult.NonQuery(affected.RowsAffected),
            _ => MaterializedExecutionResult.NonQuery(0),
        };

    public Task<IExecutionResult> ExecuteProcedureAsync(ProcedureCallSnapshot call, object? transactionState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_tsdb is null || _state != ConnectionState.Open) throw new InvalidOperationException("连接未打开。");
        var arguments = call.Arguments.Where(static parameter => parameter.Direction != SonnetDB.Protocol.SqlProcedureFrameDirection.ReturnValue)
            .Select(static parameter => new SonnetDB.Routines.ProcedureCallArgument(
            parameter.Value.Name, parameter.Value.Value, (SqlProcedureParameterDirection)parameter.Direction)).ToArray();
        var result = SqlExecutor.ExecuteProcedure(_tsdb, call.Name, arguments,
            GetTransactionContext(transactionState), new SqlExecutionOptions
            {
                CancellationToken = cancellationToken,
                SessionContext = _session,
            },
            validateCompletion: completion => call.ValidateCompletion(completion.OutputParameters, completion.ReturnValue));
        IExecutionResult adapted = new ProcedureExecutionResultAdapter(result.Results, result.OutputParameters,
            result.ReturnValue, result.RecordsAffected, call);
        return Task.FromResult(adapted);
    }

    /// <summary>
    /// 把 ADO <see cref="SndbParameterCollection"/> 转成 Core <see cref="SqlParameters"/>（#213）。
    /// 每个参数同时按出现顺序登记为位置参数、按名称（去前缀）登记为命名参数，
    /// 使 <c>?</c> 与 <c>@name</c> / <c>:name</c> 两种占位符都能解析到值。始终返回非 null 实例，
    /// 使即便未提供任何参数也会走绑定：SQL 中残留的未绑定占位符会被明确报错，而非静默漏过。
    /// </summary>
    private static SqlParameters ToSqlParameters(SndbParameterCollection parameters)
    {
        var result = new SqlParameters();
        foreach (var p in parameters.Items)
        {
            object? value = ParameterBinder.GetBindingValue(p);
            var declaredType = ParameterBinder.GetDeclaredType(p);
            if (declaredType is { } positionalType)
                result.AddPositional(value is DBNull ? null : value, positionalType);
            else
                result.AddPositional(value);
            var name = SndbParameterCollection.NormalizeName(p.ParameterName);
            if (!string.IsNullOrEmpty(name))
            {
                if (declaredType is { } namedType)
                    result.AddNamed(name, value is DBNull ? null : value, namedType);
                else
                    result.AddNamed(name, value);
            }
        }
        return result;
    }

    public IExecutionResult ExecuteBulk(string commandText, SndbParameterCollection parameters, object? transactionState)
        => ExecuteBulkCore(commandText, parameters, transactionState, CancellationToken.None);

    /// <summary>在嵌入式批量摄取中传递命令取消令牌。</summary>
    private IExecutionResult ExecuteBulkCore(
        string commandText,
        SndbParameterCollection parameters,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        if (transactionState is not null)
            throw new NotSupportedException("轻事务当前不支持批量入库快路径。");
        ArgumentNullException.ThrowIfNull(commandText);

        // 参数：measurement / onerror / flush
        string? measurementOverride = TryGetParam(parameters, "measurement");
        BulkFlushMode flushMode = ParseFlushMode(TryGetParam(parameters, "flush"));
        var errorPolicy = string.Equals(TryGetParam(parameters, "onerror"), "skip", StringComparison.OrdinalIgnoreCase)
            ? BulkErrorPolicy.Skip
            : BulkErrorPolicy.FailFast;

        // 1) 嗅探格式 + 切首行 measurement 前缀
        var format = BulkPayloadDetector.DetectWithPrefix(commandText, out var measurementFromPrefix, out var payload);
        var measurement = measurementOverride ?? measurementFromPrefix;

        // 2) 构造 reader
        IPointReader reader = format switch
        {
            BulkPayloadFormat.LineProtocol => new LineProtocolReader(payload, measurementOverride: measurement),
            BulkPayloadFormat.Json => new JsonPointsReader(payload, measurementOverride: measurement),
            BulkPayloadFormat.BulkValues => SchemaBoundBulkValuesReader.Create(_tsdb, payload.ToString(), measurement),
            _ => throw new BulkIngestException($"未知协议格式 {format}。"),
        };

        try
        {
            var result = BulkIngestor.Ingest(_tsdb, reader, errorPolicy, flushMode, cancellationToken);
            return MaterializedExecutionResult.NonQuery(result.Written);
        }
        finally
        {
            (reader as IDisposable)?.Dispose();
        }
    }

    public Task<IExecutionResult> ExecuteBulkAsync(
        string commandText,
        SndbParameterCollection parameters,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(ExecuteBulkCore(commandText, parameters, transactionState, cancellationToken));
    }

    public object BeginTransaction(IsolationLevel isolationLevel)
    {
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        if (isolationLevel is not IsolationLevel.Unspecified
            and not IsolationLevel.ReadCommitted
            and not IsolationLevel.Serializable)
        {
            throw new NotSupportedException(
                "SonnetDB 轻事务当前仅支持 ReadCommitted 和 Serializable 隔离级别。");
        }

        return new SqlTransactionContext(isolationLevel == IsolationLevel.Serializable
            ? SqlTransactionIsolationLevel.Serializable : SqlTransactionIsolationLevel.ReadCommitted);
    }

    public void CommitTransaction(object transactionState)
    {
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        var transaction = GetRequiredTransactionContext(transactionState);
        if (transaction.IsCompleted)
            throw new InvalidOperationException("轻事务已结束。");

        SqlExecutor.ExecuteStatement(
            _tsdb,
            databaseName: null,
            new CommitTransactionStatement(),
            controlPlane: null,
            transaction,
            new SqlExecutionOptions { SessionContext = _session });
    }

    public Task CommitTransactionAsync(object transactionState, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CommitTransaction(transactionState);
        return Task.CompletedTask;
    }

    public IReadOnlyList<TableSchema> SnapshotTables()
    {
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        using IDisposable? scope = _session?.EnterScope();
        return _tsdb.Tables.Catalog.Snapshot();
    }

    internal ConnectionSchemaSnapshot SnapshotSchema()
    {
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        using IDisposable? scope = _session?.EnterScope();
        var views = _tsdb.Views.Catalog.Snapshot()
            .Select(static definition => new ConnectionViewSchema(
                definition.Name,
                definition.DefinitionSql,
                new DateTimeOffset(definition.CreatedAtUtcTicks, TimeSpan.Zero),
                IsMaterialized: false))
            .Concat(_tsdb.MaterializedViews.Catalog.Snapshot().Select(static definition => new ConnectionViewSchema(
                definition.Name,
                definition.DefinitionSql,
                new DateTimeOffset(definition.CreatedAtUtcTicks, TimeSpan.Zero),
                IsMaterialized: true)))
            .OrderBy(static view => view.Name, StringComparer.Ordinal)
            .ToArray();
        var documents = _tsdb.Documents.Catalog.Snapshot()
            .Select(static schema => new ConnectionDocumentCollectionSchema(
                schema.Name,
                new DateTimeOffset(schema.CreatedAtUtcTicks, TimeSpan.Zero),
                schema.Indexes.Count,
                schema.FullTextIndexes.Count,
                schema.Validator is not null))
            .ToArray();

        return new ConnectionSchemaSnapshot(_tsdb.Tables.Catalog.Snapshot(), views, documents);
    }

    public void RollbackTransaction(object transactionState)
    {
        if (_tsdb is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        var transaction = GetRequiredTransactionContext(transactionState);
        if (transaction.IsCompleted)
            throw new InvalidOperationException("轻事务已结束。");

        SqlExecutor.ExecuteStatement(
            _tsdb,
            databaseName: null,
            new RollbackTransactionStatement(),
            controlPlane: null,
            transaction,
            new SqlExecutionOptions { SessionContext = _session });
    }

    public Task RollbackTransactionAsync(object transactionState, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RollbackTransaction(transactionState);
        return Task.CompletedTask;
    }

    private static string? TryGetParam(SndbParameterCollection parameters, string name)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            if (string.Equals(p.ParameterName?.TrimStart('@', ':'), name, StringComparison.OrdinalIgnoreCase))
                return p.Value?.ToString();
        }
        return null;
    }

    private static SqlTransactionContext? GetTransactionContext(object? transactionState)
        => transactionState switch
        {
            null => null,
            SqlTransactionContext transaction => transaction,
            _ => throw new InvalidOperationException("事务状态不是嵌入式 SonnetDB 轻事务。"),
        };

    private static SqlTransactionContext GetRequiredTransactionContext(object transactionState)
        => GetTransactionContext(transactionState)
            ?? throw new InvalidOperationException("事务状态为空。");

    /// <summary>
    /// 解析 <c>flush</c> 参数为 <see cref="BulkFlushMode"/>（PR #48）。
    /// 接受 <c>"async"</c>（异步信号）/ <c>"true"|"sync"|"yes"|"1"</c>（同步 FlushNow）/
    /// 其它值（含 null、空、<c>"false"</c>）一律为 <see cref="BulkFlushMode.None"/>。
    /// </summary>
    internal static BulkFlushMode ParseFlushMode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return BulkFlushMode.None;
        if (string.Equals(value, "async", StringComparison.OrdinalIgnoreCase))
            return BulkFlushMode.Async;
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "sync", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || value == "1")
            return BulkFlushMode.Sync;
        return BulkFlushMode.None;
    }

}
