using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using SonnetDB.Data.Embedded;
using SonnetDB.Data.Internal;
using SonnetDB.Exceptions;
using SonnetDB.Ingest;
using SonnetDB.Model;
using SonnetDB.Protocol;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;

namespace SonnetDB.Data.Remote;

/// <summary>
/// 远程连接实现：通过 HTTP 调用 <c>SonnetDB</c>。
/// </summary>
internal sealed partial class RemoteConnectionImpl : IConnectionImpl
{
    private readonly SndbConnectionStringBuilder _builder;
    private HttpClient? _http;
    private FrameChannel? _frames;
    private string _baseUrl = string.Empty;
    private string _database = string.Empty;
    private ConnectionState _state = ConnectionState.Closed;

    public RemoteConnectionImpl(SndbConnectionStringBuilder builder)
    {
        _builder = builder;
    }

    public string DataSource => _baseUrl;

    public string Database => _database;

    public string ServerVersion => _http is null ? "unknown" : "SonnetDB";

    public ConnectionState State => _state;

    public void Open()
    {
        if (_state == ConnectionState.Open) return;

        _baseUrl = _builder.ResolveBaseUrl();
        _database = _builder.ResolveDatabase();

        if (string.IsNullOrWhiteSpace(_database))
            throw new InvalidOperationException(
                "远程连接缺少数据库名：请设置 'Database='，或在旧格式 Data Source URL 路径中提供（如 sonnetdb+http://host/db）。");

        var protocol = _builder.ResolveProtocol();
        _http = RemoteHttpClientFactory.Create(
            new Uri(_baseUrl, UriKind.Absolute),
            _builder.Username,
            _builder.Password,
            _builder.Token,
            TimeSpan.FromSeconds(_builder.Timeout));
        if (protocol == SndbTransportProtocol.FrameHttp2)
        {
            _http.DefaultRequestVersion = HttpVersion.Version20;
            _http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        _frames = new FrameChannel(_http, protocol)
        {
            ConnectionSessionIdProvider = () => _connectionSessionId,
        };

        _state = ConnectionState.Open;
    }

    public ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Open();
        return ValueTask.CompletedTask;
    }

    public void Close()
    {
        if (_state == ConnectionState.Closed) return;
        CloseConnectionSessionBestEffort();
        _state = ConnectionState.Closed;
        _http?.Dispose();
        _http = null;
        _frames = null;
    }

    public void Dispose() => Close();

    public IExecutionResult Execute(string sql, SndbParameterCollection parameters, CommandBehavior behavior, object? transactionState)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        var transaction = GetTransactionState(transactionState);

        byte[]? typedParameters = ParameterBinder.PrepareRemoteRequest(ref sql, parameters);
        SqlScriptAnalysis analysis = AnalyzeSqlScript(sql, typedParameters, CancellationToken.None);
        SqlBatchRequestBody? script = analysis.Batch;

        // 客户端拦截 SQL Console 风格元命令：USE <db> 切换当前库；SELECT current_database() / SHOW CURRENT_DATABASE 返回当前库。
        // 这两类命令不会发往服务端，避免命中 SqlParser 的"未知关键字"错误。
        var meta = SqlMetaCommand.TryParse(sql, out var requestedDb);
        if (meta == MetaKind.CurrentDatabase)
        {
            return MaterializedExecutionResult.FromSelect(SqlMetaCommand.BuildCurrentDatabaseResult(_database));
        }
        if (meta == MetaKind.UseDatabase)
        {
            // 远程模式下 USE 直接修改当前 Database；后续 Execute 会走 /v1/db/<新库>/sql。
            // 不做服务端校验：若库不存在或当前用户无权限，下一条业务 SQL 会自然返回 404 / 403。
            if (transaction is not null)
                throw new InvalidOperationException("远程轻事务中不支持 USE 切换数据库。");
            ResetConnectionSessionForDatabaseSwitch();
            _database = requestedDb;
            return MaterializedExecutionResult.FromSelect(SqlMetaCommand.BuildUseDatabaseResult(requestedDb));
        }

        if (analysis.RequiresConnectionSession)
            EnsureConnectionSessionAsync(CancellationToken.None).GetAwaiter().GetResult();

        if (script is not null)
        {
            if (transaction is not null)
            {
                if (analysis.ContainsTransactionControl)
                {
                    throw new InvalidOperationException(
                        "包含 BEGIN、COMMIT、ROLLBACK 或保存点的多语句 CommandText 不能与 SndbTransaction 同时使用。");
                }

                var first = Execute(
                    script.Statements[0].Sql,
                    parameters,
                    behavior,
                    transactionState);
                if ((behavior & CommandBehavior.SingleResult) != 0)
                    return first;
                return new BatchExecutionResult(
                    first,
                    script.Statements.Count,
                    (index, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return Task.FromResult(Execute(
                            script.Statements[index].Sql,
                            parameters,
                            behavior,
                            transactionState));
                    });
            }

            if ((behavior & CommandBehavior.SingleResult) != 0)
            {
                return Execute(
                    script.Statements[0].Sql,
                    parameters,
                    behavior,
                    transactionState);
            }

            return ExecuteBatchSqlRequestAsync(script, CancellationToken.None).GetAwaiter().GetResult();
        }

        if (transaction is not null)
        {
            if (transaction.SessionId is { } sessionId)
                return ExecuteSqlRequest(sql, CancellationToken.None, SessionUrl(sessionId) + "/sql", typedParameters)
                    .GetAwaiter().GetResult();

            if (typedParameters is not null)
                throw new NotSupportedException("精确日期参数需要真实远程事务会话，不能通过 SQL 重放降精度。");
            if (IsFrameEligibleReadOnly(sql))
            {
                return ExecuteTransactionalReadRequestAsync(transaction, sql, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            if (TryParseReturningInsert(sql, out var insert))
            {
                return ExecuteTransactionalInsertReturningRequestAsync(
                        transaction,
                        insert,
                        CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            if (IsReturningDml(sql))
            {
                return ExecuteTransactionalReturningDmlRequestAsync(
                        transaction,
                        sql,
                        CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            if (IsTransactionalRowCountDml(sql))
            {
                return ExecuteTransactionalNonQueryRequestAsync(transaction, sql, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            transaction.Add(sql);
            return MaterializedExecutionResult.NonQuery(0);
        }

        return ExecuteSqlRequest(sql, CancellationToken.None, typedParameters: typedParameters,
            sequentialAccess: (behavior & CommandBehavior.SequentialAccess) != 0).GetAwaiter().GetResult();
    }

    public async Task<IExecutionResult> ExecuteAsync(
        string sql,
        SndbParameterCollection parameters,
        CommandBehavior behavior,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = GetTransactionState(transactionState);

        byte[]? typedParameters = ParameterBinder.PrepareRemoteRequest(ref sql, parameters);
        SqlScriptAnalysis analysis = AnalyzeSqlScript(sql, typedParameters, cancellationToken);
        SqlBatchRequestBody? script = analysis.Batch;

        var meta = SqlMetaCommand.TryParse(sql, out var requestedDb);
        if (meta == MetaKind.CurrentDatabase)
        {
            return MaterializedExecutionResult.FromSelect(SqlMetaCommand.BuildCurrentDatabaseResult(_database));
        }
        if (meta == MetaKind.UseDatabase)
        {
            if (transaction is not null)
                throw new InvalidOperationException("远程轻事务中不支持 USE 切换数据库。");
            ResetConnectionSessionForDatabaseSwitch();
            _database = requestedDb;
            return MaterializedExecutionResult.FromSelect(SqlMetaCommand.BuildUseDatabaseResult(requestedDb));
        }

        if (analysis.RequiresConnectionSession)
            await EnsureConnectionSessionAsync(cancellationToken).ConfigureAwait(false);

        if (script is not null)
        {
            if (transaction is not null)
            {
                if (analysis.ContainsTransactionControl)
                {
                    throw new InvalidOperationException(
                        "包含 BEGIN、COMMIT、ROLLBACK 或保存点的多语句 CommandText 不能与 SndbTransaction 同时使用。");
                }

                var first = await ExecuteAsync(
                        script.Statements[0].Sql,
                        parameters,
                        behavior,
                        transactionState,
                        cancellationToken)
                    .ConfigureAwait(false);
                if ((behavior & CommandBehavior.SingleResult) != 0)
                    return first;
                return new BatchExecutionResult(
                    first,
                    script.Statements.Count,
                    (index, token) => ExecuteAsync(
                        script.Statements[index].Sql,
                        parameters,
                        behavior,
                        transactionState,
                        token));
            }

            if ((behavior & CommandBehavior.SingleResult) != 0)
            {
                return await ExecuteAsync(
                        script.Statements[0].Sql,
                        parameters,
                        behavior,
                        transactionState: null,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            return await ExecuteBatchSqlRequestAsync(script, cancellationToken).ConfigureAwait(false);
        }

        if (transaction is not null)
        {
            if (transaction.SessionId is { } sessionId)
                return await ExecuteSqlRequest(sql, cancellationToken, SessionUrl(sessionId) + "/sql", typedParameters).ConfigureAwait(false);

            if (typedParameters is not null)
                throw new NotSupportedException("精确日期参数需要真实远程事务会话，不能通过 SQL 重放降精度。");
            if (IsFrameEligibleReadOnly(sql))
                return await ExecuteTransactionalReadRequestAsync(transaction, sql, cancellationToken).ConfigureAwait(false);

            if (TryParseReturningInsert(sql, out var insert))
                return await ExecuteTransactionalInsertReturningRequestAsync(transaction, insert, cancellationToken).ConfigureAwait(false);

            if (IsReturningDml(sql))
                return await ExecuteTransactionalReturningDmlRequestAsync(transaction, sql, cancellationToken).ConfigureAwait(false);

            if (IsTransactionalRowCountDml(sql))
                return await ExecuteTransactionalNonQueryRequestAsync(transaction, sql, cancellationToken).ConfigureAwait(false);

            transaction.Add(sql);
            return MaterializedExecutionResult.NonQuery(0);
        }

        return await ExecuteSqlRequest(sql, cancellationToken, typedParameters: typedParameters,
            sequentialAccess: (behavior & CommandBehavior.SequentialAccess) != 0).ConfigureAwait(false);
    }

    private async Task<IExecutionResult> ExecuteSqlRequest(
        string sql, CancellationToken cancellationToken, string? sessionUrl = null, byte[]? typedParameters = null,
        bool sequentialAccess = false)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        if (typedParameters is not null)
            await EnsureDateTime2CapabilityAsync(cancellationToken).ConfigureAwait(false);

        // #241：只读语句优先走二进制帧（sql service）；写/控制面/解析失败回落 REST NDJSON。
        // 命名参数已由 ParameterBinder.Bind 内联进 sql 字面量，故帧编码 parameters:null。
        if (sessionUrl is null && _frames is { } fx && fx.ShouldTryFrames() && IsFrameEligibleReadOnly(sql))
        {
            var w = new ArrayBufferWriter<byte>();
            if (typedParameters is null)
                SqlFrameCodec.EncodeQueryRequest(w, 1, _database, sql, null);
            else
                SqlFrameCodec.EncodeTypedQueryRequest(w, 1, _database, sql,
                    SqlExecuteFrameCodec.DecodeRequest(typedParameters).Parameters);
            string[] versions = typedParameters is not null ? new[] { SqlFrameCodec.NativeDateTime2ResultVersion }
                : new[] { SqlFrameCodec.NativeDateTime2ResultVersion, SqlFrameCodec.NativeDateTimeOffsetResultVersion,
                    SqlFrameCodec.NativeDurationResultVersion, SqlFrameCodec.NativeDateTimeResultVersion,
                    SqlFrameCodec.DeclaredResultVersion, SqlFrameCodec.TypedResultVersion };
            if (sequentialAccess)
            {
                for (int i = 0; i < versions.Length; i++)
                {
                    string version = versions[i];
                    var query = await FrameSqlExecutionResult.TryCreateAsync(fx, w.WrittenMemory, version,
                        retryUnsupportedVersion: i + 1 < versions.Length, cancellationToken).ConfigureAwait(false);
                    if (query is not null)
                        return query;
                }
                throw new InvalidOperationException("未获得 SQL Frame 查询响应。");
            }

            IReadOnlyList<FrameMessage>? frames = null;
            string requestedVersion = SqlFrameCodec.NativeDateTime2ResultVersion;
            // 只有服务端明确在执行前拒绝版本时，才继续旧版协商；旧版不承诺原生日期合同。
            foreach (string version in versions)
            {
                requestedVersion = version;
                frames = await fx.TrySendAsync(w.WrittenMemory, cancellationToken,
                    allowFallback: false, sqlResultVersion: version).ConfigureAwait(false);
                if (!IsUnsupportedSqlResultVersion(frames))
                    break;
            }
            if (frames is not null)
            {
                if (frames[0].Header.IsError)
                    return BuildSqlResult(frames);
                var meta = SqlFrameCodec.DecodeQueryMetaFrameWithInfo(frames[0].Payload,
                    out bool nativeDateTime, out bool nativeDuration, out bool nativeDateTimeOffset, out bool nativeDateTime2);
                if (meta.ColumnInfo is not null
                    && nativeDateTime == (requestedVersion is SqlFrameCodec.NativeDateTimeResultVersion or SqlFrameCodec.NativeDurationResultVersion or SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion)
                    && nativeDuration == (requestedVersion is SqlFrameCodec.NativeDurationResultVersion or SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion)
                    && nativeDateTimeOffset == (requestedVersion is SqlFrameCodec.NativeDateTimeOffsetResultVersion or SqlFrameCodec.NativeDateTime2ResultVersion)
                    && nativeDateTime2 == (requestedVersion == SqlFrameCodec.NativeDateTime2ResultVersion))
                    return BuildSqlResult(frames);
                throw new SndbServerException("frame_sql_result_version_unsupported",
                    "服务端未协商 SQL Frame 声明结果格式；SQL 已执行，不能自动重发。请升级服务端或在新请求中显式选择 Protocol=rest。",
                    HttpStatusCode.OK);
            }
        }

        var url = sessionUrl ?? $"v1/db/{Uri.EscapeDataString(_database)}/sql";
        var body = new SqlRequestBody { Sql = sql, TypedParameters = typedParameters };
        var json = JsonSerializer.Serialize(body, RemoteJsonContext.Default.SqlRequestBody);

        HttpResponseMessage? response = null;
        try
        {
            response = await SendSqlRequestAsync(url, json, HttpCompletionOption.ResponseHeadersRead, cancellationToken, typedParameters is not null)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await RemoteExecutionResult.CreateAsync(response, stream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (typedParameters is not null && !IsFrameEligibleReadOnly(sql))
        {
            response?.Dispose();
            throw new OperationCanceledException("精确 SQL 请求发送后被取消；提交状态可能未知，未自动重发或降级。", exception, cancellationToken);
        }
        catch (Exception exception) when (typedParameters is not null && !IsFrameEligibleReadOnly(sql)
            && exception is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            response?.Dispose();
            throw new SndbServerException("sql_outcome_unknown", "精确 SQL 请求已发送但响应未完整验证；提交状态未知，未自动重发或降级。", HttpStatusCode.OK, exception);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private async Task<IExecutionResult> ExecuteBatchSqlRequestAsync(
        SqlBatchRequestBody body,
        CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        bool precise = body.Statements.Any(static item => item.TypedParameters is not null);
        if (precise)
            await EnsureDateTime2CapabilityAsync(cancellationToken).ConfigureAwait(false);
        string json = JsonSerializer.Serialize(body, RemoteJsonContext.Default.SqlBatchRequestBody);
        HttpResponseMessage? response = null;
        try
        {
            response = await SendSqlRequestAsync(
                    $"v1/db/{Uri.EscapeDataString(_database)}/sql/batch",
                    json,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken,
                    requireDateTime2: precise)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await RemoteExecutionResult.CreateAsync(response, stream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            response?.Dispose();
            throw new OperationCanceledException(
                "远程多语句 SQL 请求被取消；事务提交状态可能未知，客户端不会自动重发。",
                exception,
                cancellationToken);
        }
        catch (Exception exception) when ((response is not null || precise)
            && exception is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            response?.Dispose();
            throw new SndbServerException(
                "sql_outcome_unknown",
                "远程多语句 SQL 请求已经发送但响应未完整验证；事务状态未知，客户端不会自动重发。",
                HttpStatusCode.OK,
                exception);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private static SqlScriptAnalysis AnalyzeSqlScript(string sql, byte[]? typedParameters, CancellationToken cancellationToken)
    {
        IReadOnlyList<SqlStatement> parsed;
        IReadOnlyList<Range> ranges;
        IReadOnlyList<Token> tokens;
        try
        {
            parsed = SqlParser.ParseScriptWithRanges(sql, out ranges, out tokens);
        }
        catch (SqlParseException)
        {
            return new(null, false, false);
        }

        bool requiresConnectionSession = parsed.Any(static statement => statement is
            CreateTableStatement { IsTemporary: true }
            or CreateTableAsStatement { IsTemporary: true });
        bool containsTransactionControl = parsed.Any(IsTransactionControl);
        if (parsed.Count <= 1)
            return new(null, requiresConnectionSession, containsTransactionControl);
        if (parsed.Count > SqlScriptLimits.MaximumStatements)
        {
            throw new InvalidOperationException(
                $"远程多语句 SQL 脚本最多包含 {SqlScriptLimits.MaximumStatements} 条语句。");
        }
        if (Encoding.UTF8.GetByteCount(sql) > SqlScriptLimits.MaximumSqlBytes)
        {
            throw new InvalidOperationException(
                $"远程多语句 SQL 脚本不能超过 {SqlScriptLimits.MaximumSqlBytes} 个 UTF-8 字节。");
        }

        var body = new SqlBatchRequestBody { Statements = new(parsed.Count) };
        for (int i = 0; i < ranges.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Range range = ranges[i];
            if (i + 1 < ranges.Count && sql[range.End.Value] != ';')
                throw new InvalidDataException("远程 SQL 脚本的顶层语句之间必须使用分号分隔。");
            body.Statements.Add(new SqlRequestBody { Sql = sql.AsSpan(range).TrimEnd().ToString() });
        }
        if (typedParameters is not null)
            BindScriptParameters(body, ranges, tokens, typedParameters, cancellationToken);
        return new(body, requiresConnectionSession, containsTransactionControl);
    }

    private static bool IsTransactionControl(SqlStatement statement)
        => statement is BeginTransactionStatement
            or CommitTransactionStatement
            or RollbackTransactionStatement
            or SavepointStatement
            or RollbackToSavepointStatement
            or ReleaseSavepointStatement;

    // v7 载荷绑定的是单条 SQL 原文。位置参数跨语句依次消费，命名参数在每条语句内只编码一次。
    private static void BindScriptParameters(SqlBatchRequestBody body, IReadOnlyList<Range> ranges,
        IReadOnlyList<Token> tokens, byte[] payload, CancellationToken cancellationToken)
    {
        var parameters = SqlExecuteFrameCodec.DecodeRequest(payload).Parameters;
        bool positional = parameters.Count > 0 && parameters[0].Name.Length == 0;
        var named = positional ? null : parameters.ToDictionary(static p => p.Name, StringComparer.OrdinalIgnoreCase);
        int position = 0, tokenIndex = 0, remainingBytes = SqlExecuteFrameCodec.MaxRequestPayloadBytes;
        var writer = new ArrayBufferWriter<byte>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<SqlExecuteFrameParameter>();
        for (int i = 0; i < ranges.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            used.Clear();
            values.Clear();
            for (; tokenIndex < tokens.Count && tokens[tokenIndex].Position < ranges[i].End.Value; tokenIndex++)
            {
                Token token = tokens[tokenIndex];
                if (token.Kind != TokenKind.Parameter)
                    continue;
                if (positional)
                {
                    if (position >= parameters.Count)
                        throw new InvalidOperationException("远程 SQL 脚本缺少位置参数，请求尚未发送。");
                    values.Add(parameters[position++]);
                }
                else if (used.Add(token.Text))
                {
                    if (!named!.TryGetValue(token.Text, out var parameter))
                        throw new InvalidOperationException($"远程 SQL 脚本缺少参数 '{token.Text}'，请求尚未发送。");
                    values.Add(parameter);
                }
            }
            if (values.Count == 0)
                continue;
            var statement = body.Statements[i];
            writer.Clear();
            SqlExecuteFrameCodec.EncodeRequest(writer, 1, string.Empty, statement.Sql, values);
            var encoded = writer.WrittenSpan[FrameHeader.Size..];
            if (encoded.Length > remainingBytes)
                throw new InvalidOperationException("远程 SQL 脚本拆分后的精确参数载荷超过 4 MiB，请求尚未发送。");
            remainingBytes -= encoded.Length;
            statement.TypedParameters = encoded.ToArray();
        }
        if (positional && position != parameters.Count)
            throw new InvalidOperationException("远程 SQL 脚本的位置参数数量不匹配，请求尚未发送。");
    }

    private readonly record struct SqlScriptAnalysis(
        SqlBatchRequestBody? Batch,
        bool RequiresConnectionSession,
        bool ContainsTransactionControl);

    private static bool IsUnsupportedSqlResultVersion(IReadOnlyList<FrameMessage>? frames)
        => frames is { Count: 1 } && frames[0].Header.IsError
            && frames[0].Header.Version == FrameHeader.CurrentVersion
            && frames[0].Header.Flags == (byte)(FrameFlags.Response | FrameFlags.Error)
            && frames[0].Header.Service == (byte)FrameService.Sql
            && frames[0].Header.Op == (byte)SqlFrameOp.Query && frames[0].Header.StreamId == 1
            && FrameCodec.ReadErrorPayload(frames[0].Payload).Code == "unsupported_result_version";

    /// <summary>仅在服务端明确于执行前拒绝版本时重建请求按 v6、v5、v4 降级；普通错误和未知结果绝不重发。</summary>
    private async Task<HttpResponseMessage> SendSqlRequestAsync(string url, string json,
        HttpCompletionOption completion, CancellationToken cancellationToken, bool requireDateTime2 = false)
    {
        foreach (string version in requireDateTime2 ? new[] { SqlFrameCodec.NativeDateTime2ResultVersion }
            : new[] { SqlFrameCodec.NativeDateTime2ResultVersion, SqlFrameCodec.NativeDateTimeOffsetResultVersion, SqlFrameCodec.NativeDurationResultVersion, SqlFrameCodec.NativeDateTimeResultVersion })
        {
            using var request = CreateRequest(HttpMethod.Post, url,
                new StringContent(json, Encoding.UTF8, "application/json"));
            request.Headers.Remove(SqlFrameCodec.ResultVersionHeader);
            request.Headers.Add(SqlFrameCodec.ResultVersionHeader, version);
            HttpResponseMessage response = await _http!.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            if (requireDateTime2 && response.IsSuccessStatusCode && !RemoteExecutionResult.HasNativeDateTime2Result(response))
            {
                response.Dispose();
                throw new InvalidDataException("服务端未确认 SQL v7；发送后的结果未知，未重发或降级。");
            }
            if (version == SqlFrameCodec.NativeDateTimeResultVersion || response.StatusCode != HttpStatusCode.BadRequest)
                return response;
            SndbServerException failure;
            try { failure = await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false); }
            catch { response.Dispose(); throw; }
            if (failure.Error != "unsupported_result_version" || requireDateTime2)
            {
                response.Dispose();
                throw failure;
            }
            response.Dispose();
        }
        throw new InvalidOperationException("SQL 结果格式协商未产生响应。");
    }

    private async Task EnsureDateTime2CapabilityAsync(CancellationToken cancellationToken)
    {
        string url = $"v1/db/{Uri.EscapeDataString(_database)}/sql";
        string json = JsonSerializer.Serialize(new SqlRequestBody { Sql = "SELECT 1" }, RemoteJsonContext.Default.SqlRequestBody);
        using var response = await SendSqlRequestAsync(url, json, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken, requireDateTime2: true).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);
        using var result = await RemoteExecutionResult.CreateAsync(response,
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        int rows = 0;
        for (; rows < 2 && await result.ReadNextRowAsync(cancellationToken).ConfigureAwait(false); rows++) { }
        if (rows != 1)
            throw new InvalidDataException("SQL v7 能力探测结果不完整；业务请求尚未发送。");
    }

    /// <summary>
    /// 判别 SQL 是否为可走帧的只读数据面语句（SELECT / SHOW-数据面 / DESCRIBE / EXPLAIN）。
    /// 解析失败或写/控制面/ShowDatabases → false（回落 REST）。与服务端 sql 帧门禁一致。
    /// </summary>
    private static bool IsFrameEligibleReadOnly(string sql)
    {
        try
        {
            SqlStatement statement = SqlParser.Parse(sql);
            return statement is
                SelectStatement or
                ShowMeasurementsStatement or
                ShowTablesStatement or
                ShowViewsStatement or
                ShowMaterializedViewsStatement or
                ShowTableIndexesStatement or
                ShowDocumentCollectionsStatement or
                ShowDocumentIndexesStatement or
                ShowFullTextIndexesStatement or
                DescribeMeasurementStatement or
                DescribeTableStatement or
                DescribeViewStatement or
                DescribeMaterializedViewStatement or
                DescribeDocumentCollectionStatement or
                ExplainStatement;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseReturningInsert(string sql, out InsertStatement statement)
    {
        try
        {
            if (SqlParser.Parse(sql) is InsertStatement { ReturningColumns.Count: > 0 } insert)
            {
                statement = insert;
                return true;
            }
        }
        catch (SqlParseException)
        {
            // 保留既有事务行为：无法在客户端解析的写语句仍由提交批次交给服务端报告错误。
        }

        statement = null!;
        return false;
    }

    private static bool IsReturningDml(string sql)
    {
        try
        {
            return SqlParser.Parse(sql) is
                UpdateStatement { ReturningColumns.Count: > 0 } or
                DeleteStatement { ReturningColumns.Count: > 0 };
        }
        catch (SqlParseException)
        {
            return false;
        }
    }

    /// <summary>
    /// 判断远程轻事务中的普通 DML 是否需要通过回滚预览取得真实影响行数。
    /// </summary>
    private static bool IsTransactionalRowCountDml(string sql)
    {
        try
        {
            return SqlParser.Parse(sql) is InsertStatement or UpdateStatement or DeleteStatement;
        }
        catch (SqlParseException)
        {
            // 无法解析的语句仍保留到提交批次，由服务端返回权威 SQL 错误。
            return false;
        }
    }

    /// <summary>
    /// 把 sql service 的响应帧序列（meta → rows × N → end）物化为 <see cref="IExecutionResult"/>。
    /// end 前收到错误帧则中止查询并上抛。
    /// </summary>
    internal static IExecutionResult BuildSqlResult(IReadOnlyList<FrameMessage> frames)
    {
        string[] columns = [];
        SelectColumnInfo[]? columnInfo = null;
        bool nativeDateTime = false;
        bool nativeDuration = false;
        bool nativeDateTimeOffset = false;
        bool hasMeta = false;
        bool ended = false;
        var rows = new List<IReadOnlyList<object?>>();

        foreach (FrameMessage frame in frames)
        {
            if (!frame.Header.IsResponse || frame.Header.Version != FrameHeader.CurrentVersion
                || frame.Header.Service != (byte)FrameService.Sql || frame.Header.Op != (byte)SqlFrameOp.Query
                || frame.Header.StreamId != 1 || frame.Header.PayloadLength != frame.Payload.Length
                || (frame.Header.Flags & ~(byte)(FrameFlags.Response | FrameFlags.Error)) != 0 || ended)
                throw new InvalidDataException("SQL Frame 响应身份或终态顺序无效；结果状态未知，未重试。");
            FrameChannel.ThrowIfError(frame.Header, frame.Payload);
            switch (SqlFrameCodec.PeekChunkKind(frame.Payload))
            {
                case SqlQueryChunkKind.Meta when !hasMeta:
                    (columns, columnInfo) = SqlFrameCodec.DecodeQueryMetaFrameWithInfo(frame.Payload, out nativeDateTime, out nativeDuration, out nativeDateTimeOffset, out _);
                    hasMeta = true;
                    break;
                case SqlQueryChunkKind.Rows when hasMeta:
                    foreach (object?[] row in SqlFrameCodec.DecodeQueryRowsFrame(frame.Payload, nativeDateTime, nativeDuration, nativeDateTimeOffset))
                    {
                        if (row.Length != columns.Length)
                            throw new InvalidDataException("SQL Frame 行列数与声明不一致；结果状态未知。");
                        FrameSqlExecutionResult.NormalizeDeclaredValues(row, columnInfo);
                        rows.Add(row);
                    }
                    break;
                case SqlQueryChunkKind.End when hasMeta:
                    if (SqlFrameCodec.DecodeQueryEndFrame(frame.Payload).RowCount != rows.Count)
                        throw new InvalidDataException("SQL Frame 终态行数与实际结果不一致；结果状态未知。");
                    ended = true;
                    break;
                default:
                    throw new InvalidDataException("SQL Frame 缺少或重复列声明；结果状态未知，未重试。");
            }
        }
        if (!hasMeta || !ended)
            throw new InvalidDataException("SQL Frame 缺少 meta 或 end；不能确认结果完整，未重试。");

        return MaterializedExecutionResult.FromSelect(new SelectExecutionResult(columns, rows)
        {
            ColumnInfo = columnInfo,
        });
    }

    private static async Task<SndbServerException> BuildHttpErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string body = string.Empty;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch { /* ignore */ }

        string error = "http_error";
        string message = response.ReasonPhrase ?? response.StatusCode.ToString();
        if (!string.IsNullOrEmpty(body))
        {
            try
            {
                var err = JsonSerializer.Deserialize(body, RemoteJsonContext.Default.ServerErrorBody);
                if (err is not null && !string.IsNullOrEmpty(err.Error))
                {
                    error = err.Error;
                    message = err.Message;
                }
            }
            catch { /* 非 JSON 响应保留 raw body */ message = body; }
        }
        return new SndbServerException(error, message, response.StatusCode);
    }

    public IExecutionResult ExecuteBulk(string commandText, SndbParameterCollection parameters, object? transactionState)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        if (transactionState is not null)
            throw new NotSupportedException("远程轻事务当前不支持批量入库快路径。");
        return ExecuteBulkRequestAsync(commandText, parameters, CancellationToken.None).GetAwaiter().GetResult();
    }

    public Task<IExecutionResult> ExecuteBulkAsync(
        string commandText,
        SndbParameterCollection parameters,
        object? transactionState,
        CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        if (transactionState is not null)
            throw new NotSupportedException("远程轻事务当前不支持批量入库快路径。");
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteBulkRequestAsync(commandText, parameters, cancellationToken);
    }

    private async Task<IExecutionResult> ExecuteBulkRequestAsync(
        string commandText,
        SndbParameterCollection parameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandText);

        // 1) 嗅探协议格式 + 切首行 measurement 前缀
        var format = BulkPayloadDetector.DetectWithPrefix(commandText, out var measurementFromPrefix, out var payload);

        // 2) measurement 优先级：参数 > 首行前缀 > 从 payload 内提取（JSON `m` / BulkValues `INSERT INTO <name>`）
        var measurement = TryGetParam(parameters, "measurement") ?? measurementFromPrefix;
        if (string.IsNullOrWhiteSpace(measurement))
        {
            measurement = format switch
            {
                BulkPayloadFormat.Json => TryPeekJsonMeasurement(payload.Span),
                BulkPayloadFormat.BulkValues => SafePeekBulkMeasurement(payload),
                _ => null,
            };
        }
        if (string.IsNullOrWhiteSpace(measurement))
            throw new InvalidOperationException(
                "远程批量入库必须指定 measurement：可在 payload 首行作为前缀（如 `cpu\\n...`）、" +
                "通过 cmd.Parameters[\"measurement\"] 提供，或在 JSON 中给出 `m` 字段、在 INSERT 中给出 `INTO <name>`。");

        var onerror = TryGetParam(parameters, "onerror");
        var flush = TryGetParam(parameters, "flush");

        // #261：Line Protocol / JSON 优先走 tsdb 列式写帧（服务端 #237）；解析出的点集列式编码后发送，
        // 传输级失败回落 REST（frame-http2 强制不回落）。BulkValues 恒走 REST——其 tag/field 列角色
        // 需服务端按 measurement schema 解析，客户端无 schema 无法列式编码。
        if (_frames is { } fx
            && fx.ShouldTryFrames()
            && !IsSkipOnError(onerror)
            && TryBuildColumnarFrame(format, measurement!, payload, MapFlushMode(flush), out byte[] frameBytes))
        {
            var frames = await fx.TrySendAsync(frameBytes, cancellationToken).ConfigureAwait(false);
            if (frames is not null)
            {
                FrameMessage responseFrame = frames[0];
                FrameChannel.ThrowIfError(responseFrame.Header, responseFrame.Payload);
                int written = TsdbFrameCodec.DecodeWriteColumnarResponse(responseFrame.Payload);
                return MaterializedExecutionResult.NonQuery(written);
            }
        }

        // REST 回落路径
        string suffix = format switch
        {
            BulkPayloadFormat.LineProtocol => "lp",
            BulkPayloadFormat.Json => "json",
            BulkPayloadFormat.BulkValues => "bulk",
            _ => throw new InvalidOperationException($"未知协议格式 {format}。"),
        };

        var url = new StringBuilder();
        url.Append("v1/db/").Append(Uri.EscapeDataString(_database))
           .Append("/measurements/").Append(Uri.EscapeDataString(measurement))
           .Append('/').Append(suffix);
        var qs = new List<string>();
        if (!string.IsNullOrEmpty(onerror))
            qs.Add("onerror=" + Uri.EscapeDataString(onerror));
        if (!string.IsNullOrEmpty(flush))
            qs.Add("flush=" + Uri.EscapeDataString(flush));
        if (qs.Count > 0)
            url.Append('?').Append(string.Join('&', qs));

        string contentType = format == BulkPayloadFormat.Json
            ? "application/json"
            : "text/plain";
        using var request = CreateRequest(
            HttpMethod.Post,
            url.ToString(),
            new StringContent(payload.ToString(), Encoding.UTF8, contentType));

        using var response = await _http!.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await JsonSerializer.DeserializeAsync(
                stream,
                RemoteJsonContext.Default.BulkIngestResponseBody,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new SndbServerException("bulk_ingest_error", "服务端响应体为空。", response.StatusCode);
        return MaterializedExecutionResult.NonQuery((int)body.WrittenRows);
    }

    /// <summary>
    /// 尝试把 Line Protocol / JSON payload 解析为点集并列式编码为 tsdb write-columnar 帧字节。
    /// 不可编码（BulkValues 格式、空点集、解析失败、类型冲突、名字超限、超帧上限）时返回 <c>false</c>，
    /// 调用方回落 REST 让服务端按 schema 权威处理并给出规范错误。
    /// </summary>
    private bool TryBuildColumnarFrame(
        BulkPayloadFormat format,
        string measurement,
        ReadOnlyMemory<char> payload,
        BulkFlushMode flushMode,
        out byte[] frameBytes)
    {
        frameBytes = [];
        if (format is not (BulkPayloadFormat.LineProtocol or BulkPayloadFormat.Json))
            return false;

        try
        {
            IPointReader reader = format == BulkPayloadFormat.Json
                ? new JsonPointsReader(payload, measurementOverride: measurement)
                : new LineProtocolReader(payload, measurementOverride: measurement);

            var points = new List<Point>();
            try
            {
                while (reader.TryRead(out Point point))
                    points.Add(point);
            }
            finally
            {
                (reader as IDisposable)?.Dispose();
            }

            if (points.Count == 0)
                return false;

            IReadOnlyList<TsdbColumnarBlock> blocks = TsdbColumnarBlockBuilder.Build(points);
            if (blocks.Count == 0)
                return false;

            var writer = new ArrayBufferWriter<byte>();
            TsdbFrameCodec.EncodeWriteColumnarRequest(writer, 1, _database, measurement, flushMode, blocks);
            frameBytes = writer.WrittenMemory.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is BulkIngestException or ArgumentException)
        {
            // 解析/编码任一失败 → 回落 REST（服务端 reader/schema 权威）。
            frameBytes = [];
            return false;
        }
    }

    /// <summary>REST <c>?onerror=skip</c> 判定。帧列式写服务端为 FailFast，skip 语义只能走 REST。</summary>
    private static bool IsSkipOnError(string? onerror)
        => string.Equals(onerror, "skip", StringComparison.OrdinalIgnoreCase);

    /// <summary>把 REST <c>?flush</c> 参数映射为 <see cref="BulkFlushMode"/>（与服务端 ParseFlush 同规则）。</summary>
    private static BulkFlushMode MapFlushMode(string? flush)
    {
        if (string.IsNullOrEmpty(flush))
            return BulkFlushMode.None;
        if (string.Equals(flush, "async", StringComparison.OrdinalIgnoreCase))
            return BulkFlushMode.Async;
        if (string.Equals(flush, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(flush, "sync", StringComparison.OrdinalIgnoreCase)
            || flush == "1"
            || string.Equals(flush, "yes", StringComparison.OrdinalIgnoreCase))
            return BulkFlushMode.Sync;
        return BulkFlushMode.None;
    }

    public object BeginTransaction(IsolationLevel isolationLevel)
        => BeginTransactionAsync(isolationLevel, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<object> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");
        if (isolationLevel is not IsolationLevel.Unspecified
            and not IsolationLevel.ReadCommitted
            and not IsolationLevel.Serializable)
        {
            throw new NotSupportedException(
                "SonnetDB 轻事务当前仅支持 ReadCommitted 和 Serializable 隔离级别。");
        }

        return await CreateSessionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
    }

    public void CommitTransaction(object transactionState)
        => CommitTransactionAsync(transactionState, CancellationToken.None).GetAwaiter().GetResult();

    public async Task CommitTransactionAsync(object transactionState, CancellationToken cancellationToken)
    {
        var transaction = GetRequiredTransactionState(transactionState);
        transaction.ThrowIfCompleted();

        if (transaction.SessionId is { } sessionId)
        {
            try
            {
                await CommitSessionWithRecoveryAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (SndbServerException exception) when (exception.Error == TableConstraintException.SerializationConflict)
            {
                transaction.MarkCompleted();
                throw;
            }
            transaction.MarkCompleted();
            return;
        }

        var statements = new List<SqlRequestBody>(transaction.Statements.Count + 2)
        {
            new() { Sql = "BEGIN" },
        };
        statements.AddRange(transaction.Statements.Select(static sql => new SqlRequestBody { Sql = sql }));
        statements.Add(new SqlRequestBody { Sql = "COMMIT" });

        await ExecuteBatchRequestAsync(statements, cancellationToken).ConfigureAwait(false);
        transaction.MarkCompleted();
    }

    public IReadOnlyList<TableSchema> SnapshotTables()
        => SnapshotTablesAsync(CancellationToken.None).GetAwaiter().GetResult();

    internal ConnectionSchemaSnapshot SnapshotSchema()
        => SnapshotSchemaAsync(CancellationToken.None).GetAwaiter().GetResult();

    private async Task<IReadOnlyList<TableSchema>> SnapshotTablesAsync(CancellationToken cancellationToken)
    {
        var body = await SnapshotSchemaResponseAsync(cancellationToken).ConfigureAwait(false);
        return (body.Tables ?? [])
            .Select(ToTableSchema)
            .ToArray();
    }

    private async Task<ConnectionSchemaSnapshot> SnapshotSchemaAsync(CancellationToken cancellationToken)
    {
        var body = await SnapshotSchemaResponseAsync(cancellationToken).ConfigureAwait(false);
        var views = (body.Views ?? [])
            .Select(static view => new ConnectionViewSchema(
                view.Name,
                view.DefinitionSql,
                view.CreatedUtc,
                IsMaterialized: false))
            .Concat((body.MaterializedViews ?? []).Select(static view => new ConnectionViewSchema(
                view.Name,
                view.DefinitionSql,
                view.CreatedUtc,
                IsMaterialized: true)))
            .OrderBy(static view => view.Name, StringComparer.Ordinal)
            .ToArray();
        var documents = (body.DocumentCollections ?? [])
            .Select(static collection => new ConnectionDocumentCollectionSchema(
                collection.Name,
                collection.CreatedUtc,
                collection.JsonIndexes.Count,
                collection.FullTextIndexes.Count,
                collection.Validator is not null))
            .ToArray();

        return new ConnectionSchemaSnapshot(
            (body.Tables ?? []).Select(ToTableSchema).ToArray(),
            views,
            documents);
    }

    private async Task<RemoteSchemaResponse> SnapshotSchemaResponseAsync(CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        var url = $"v1/db/{Uri.EscapeDataString(_database)}/schema";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var body = await JsonSerializer.DeserializeAsync(
                stream,
                RemoteJsonContext.Default.RemoteSchemaResponse,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("SonnetDB schema response body is empty.");

        return body;
    }

    public void RollbackTransaction(object transactionState)
    {
        var transaction = GetRequiredTransactionState(transactionState);
        transaction.ThrowIfCompleted();
        if (transaction.SessionId is { } sessionId)
            EndSessionAsync(sessionId, "rollback", CancellationToken.None).GetAwaiter().GetResult();
        transaction.MarkCompleted();
    }

    public async Task RollbackTransactionAsync(object transactionState, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = GetRequiredTransactionState(transactionState);
        transaction.ThrowIfCompleted();
        if (transaction.SessionId is { } sessionId)
            await EndSessionAsync(sessionId, "rollback", cancellationToken).ConfigureAwait(false);
        transaction.MarkCompleted();
    }

    private string SessionUrl(string id)
        => $"v1/db/{Uri.EscapeDataString(_database)}/sql/transactions/{id}";

    private async Task<RemoteTransactionState> CreateSessionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        if (_http is null)
            throw new InvalidOperationException("连接未打开。");
        using var request = CreateRequest(HttpMethod.Post,
            $"v1/db/{Uri.EscapeDataString(_database)}/sql/transactions");
        bool serializable = isolationLevel == IsolationLevel.Serializable;
        request.Headers.Add("X-SonnetDB-Isolation-Level", serializable ? "serializable" : "read_committed");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (serializable)
                throw new NotSupportedException("服务端不支持可串行化事务会话；请升级服务端后重试整个事务。");
            return new RemoteTransactionState(null);
        }
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(id.GetString(), "N", out _))
            throw new InvalidDataException("远程事务创建响应缺少有效的会话 ID。");
        string sessionId = id.GetString()!;
        if (serializable && (!document.RootElement.TryGetProperty("isolationLevel", out var acknowledged)
            || acknowledged.ValueKind != JsonValueKind.String
            || acknowledged.GetString() != "serializable"))
        {
            Exception? cleanupFailure = null;
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await EndSessionAsync(sessionId, "rollback", cleanupDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException
                or OperationCanceledException or SndbServerException)
            {
                cleanupFailure = exception;
            }
            throw new NotSupportedException(
                $"服务端未确认 serializable 隔离级别，事务会话 {sessionId} 已拒绝使用。"
                + (cleanupFailure is null ? "已回滚未确认的会话。" : "会话回滚未确认；服务端租约会过期。"),
                cleanupFailure);
        }
        bool supportsDmlBatch = response.Headers.TryGetValues(SqlTransactionDmlBatchProtocol.CapabilityHeader, out var capabilities)
            && capabilities.SequenceEqual([SqlTransactionDmlBatchProtocol.Version], StringComparer.Ordinal);
        return new RemoteTransactionState(sessionId, supportsDmlBatch);
    }

    /// <summary>
    /// 提交远程会话，并在响应丢失、读取取消或终态冲突时先回读服务端终态。
    /// 只有确认会话仍为 active 时才允许一次幂等重试；终态不可读时绝不把 UPSERT 当作新事务重放。
    /// </summary>
    private async Task CommitSessionWithRecoveryAsync(string id, CancellationToken cancellationToken)
    {
        Exception initialError;
        try
        {
            await EndSessionAsync(id, "commit", cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (IsAmbiguousSessionOutcome(ex))
        {
            initialError = ex;
        }

        var errors = new List<Exception> { initialError };
        string? state = await TryReadSessionStateAsync(id, errors).ConfigureAwait(false);
        if (string.Equals(state, "commit", StringComparison.Ordinal))
            return;
        if (string.Equals(state, "rollback", StringComparison.Ordinal))
            throw BuildCommitRolledBackException(id, errors);

        if (string.Equals(state, "active", StringComparison.Ordinal)
            && !cancellationToken.IsCancellationRequested
            && initialError is not SndbServerException { Error: RoutineErrorCodes.CommitUnknown })
        {
            using var retryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, retryDeadline.Token);
            try
            {
                await EndSessionAsync(id, "commit", retryCancellation.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsAmbiguousSessionOutcome(ex))
            {
                errors.Add(ex);
            }

            state = await TryReadSessionStateAsync(id, errors).ConfigureAwait(false);
            if (string.Equals(state, "commit", StringComparison.Ordinal))
                return;
            if (string.Equals(state, "rollback", StringComparison.Ordinal))
                throw BuildCommitRolledBackException(id, errors);
        }

        throw new IOException(
            $"远程轻事务 {id} 的提交结果未知；客户端不会自动重放该事务。"
            + $"请调用 GET {SessionUrl(id)} 核查服务端终态。",
            new AggregateException(errors));
    }

    private async Task<string?> TryReadSessionStateAsync(string id, List<Exception> errors)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await ReadSessionStateAsync(id, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
            return null;
        }
    }

    private async Task<string> ReadSessionStateAsync(string id, CancellationToken cancellationToken)
    {
        if (_http is null)
            throw new InvalidOperationException("连接未打开。");

        using var request = CreateRequest(HttpMethod.Get, SessionUrl(id));
        using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseContentRead,
                cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("state", out var stateProperty)
            || stateProperty.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("远程事务状态响应缺少 state 字段。");
        }

        string? state = stateProperty.GetString();
        return state switch
        {
            "active" or "commit" or "rollback" or "unknown" => state,
            _ => throw new InvalidDataException($"远程事务状态响应包含未知终态 '{state}'。"),
        };
    }

    private static bool IsAmbiguousSessionOutcome(Exception exception)
    {
        if (exception is HttpRequestException or IOException or OperationCanceledException
            or InvalidDataException or JsonException)
            return true;

        return exception is SndbServerException serverError
            && (string.Equals(serverError.Error, "transaction_missing", StringComparison.Ordinal)
                || string.Equals(serverError.Error, "transaction_completed", StringComparison.Ordinal)
                || string.Equals(serverError.Error, RoutineErrorCodes.CommitUnknown, StringComparison.Ordinal));
    }

    private static IOException BuildCommitRolledBackException(string id, IReadOnlyCollection<Exception> errors)
        => new(
            $"远程轻事务 {id} 的服务端终态为 rollback，提交未生效。",
            new AggregateException(errors));

    private async Task EndSessionAsync(string id, string action, CancellationToken cancellationToken)
    {
        if (_http is null)
            throw new InvalidOperationException("连接未打开。");
        using var request = CreateRequest(HttpMethod.Post, SessionUrl(id) + "/" + action);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        bool completed = false;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
                continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("远程事务结束响应必须是 JSON 对象。");
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("远程事务结束响应缺少有效的 error 字段。");
                string message = root.TryGetProperty("message", out var detail) && detail.ValueKind == JsonValueKind.String
                    ? detail.GetString() ?? string.Empty : string.Empty;
                throw new SndbServerException(error.GetString() ?? "sql_error", message, HttpStatusCode.OK);
            }
            completed |= root.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "end";
        }
        if (!completed)
            throw new InvalidDataException("远程事务结束响应缺少 end 标记，提交结果未知。");
    }

    private async Task ExecuteBatchRequestAsync(
        IReadOnlyList<SqlRequestBody> statements,
        CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        var url = $"v1/db/{Uri.EscapeDataString(_database)}/sql/batch";
        var json = JsonSerializer.Serialize(
            new SqlBatchRequestBody { Statements = [.. statements] },
            RemoteJsonContext.Default.SqlBatchRequestBody);

        using var response = await SendSqlRequestAsync(url, json, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
                continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var errProp)
                && errProp.ValueKind == JsonValueKind.String)
            {
                var error = errProp.GetString() ?? "sql_error";
                var message = root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                    ? msgProp.GetString() ?? string.Empty
                    : string.Empty;
                throw new SndbServerException(error, message, System.Net.HttpStatusCode.OK);
            }
        }
    }

    private async Task<IExecutionResult> ExecuteTransactionalReadRequestAsync(
        RemoteTransactionState transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        var preview = await ExecuteTransactionPreviewAsync(transaction, sql, cancellationToken)
            .ConfigureAwait(false);
        return MaterializedExecutionResult.FromSelect(
            new SelectExecutionResult(preview.Columns, preview.Rows)
            { Truncated = preview.Truncated, ColumnInfo = preview.ColumnInfo },
            preview.RecordsAffected);
    }

    private async Task<IExecutionResult> ExecuteTransactionalInsertReturningRequestAsync(
        RemoteTransactionState transaction,
        InsertStatement statement,
        CancellationToken cancellationToken)
    {
        if (statement.OnConflict is { Action: SqlOnConflictAction.DoUpdate or SqlOnConflictAction.DoSelect })
        {
            throw new NotSupportedException(
                "远程轻事务中的 INSERT ... ON CONFLICT DO UPDATE/DO SELECT ... RETURNING 尚未支持；"
                + "请在事务外执行，或使用 DO NOTHING。");
        }

        IReadOnlyList<TableSchema> tables = await SnapshotTablesAsync(cancellationToken).ConfigureAwait(false);
        var schema = tables.FirstOrDefault(table => string.Equals(
                table.Name,
                statement.Measurement,
                StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"table '{statement.Measurement}' 不存在。");
        var returningColumns = ResolveReturningColumns(statement, schema);

        string previewSql = BuildInsertSql(statement, returningAllColumns: true);
        var preview = await ExecuteTransactionPreviewAsync(transaction, previewSql, cancellationToken)
            .ConfigureAwait(false);
        if (preview.Truncated)
            throw new InvalidDataException("远程事务 INSERT RETURNING 预览不完整，不能据此构造提交语句。");
        if (preview.Columns.Count != schema.Columns.Count
            || !preview.Columns.SequenceEqual(schema.Columns.Select(static column => column.Name), StringComparer.Ordinal))
        {
            throw new InvalidDataException(
                $"远程事务 INSERT RETURNING * 的列元信息与 table '{schema.Name}' schema 不一致。");
        }

        var projectedRows = new IReadOnlyList<object?>[preview.Rows.Count];
        for (int rowIndex = 0; rowIndex < preview.Rows.Count; rowIndex++)
        {
            var row = new object?[returningColumns.Length];
            for (int columnIndex = 0; columnIndex < returningColumns.Length; columnIndex++)
                row[columnIndex] = preview.Rows[rowIndex][returningColumns[columnIndex].Ordinal];
            projectedRows[rowIndex] = row;
        }

        transaction.Add(BuildReservedInsertSql(schema, preview.Rows));
        return MaterializedExecutionResult.FromSelect(
            new SelectExecutionResult(
                returningColumns.Select(static column => column.Name).ToArray(),
                projectedRows)
            {
                Truncated = preview.Truncated,
                ColumnSchema = returningColumns,
            },
            preview.RecordsAffected);
    }

    private async Task<IExecutionResult> ExecuteTransactionalReturningDmlRequestAsync(
        RemoteTransactionState transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        var preview = await ExecuteTransactionPreviewAsync(transaction, sql, cancellationToken)
            .ConfigureAwait(false);
        transaction.Add(sql);
        return MaterializedExecutionResult.FromSelect(
            new SelectExecutionResult(preview.Columns, preview.Rows)
            { Truncated = preview.Truncated, ColumnInfo = preview.ColumnInfo },
            preview.RecordsAffected);
    }

    /// <summary>
    /// 在回滚事务中重放已排队语句并执行当前 DML，读取目标语句的真实影响行数后再加入提交队列。
    /// </summary>
    private async Task<IExecutionResult> ExecuteTransactionalNonQueryRequestAsync(
        RemoteTransactionState transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        int recordsAffected = await ExecuteTransactionNonQueryPreviewAsync(transaction, sql, cancellationToken)
            .ConfigureAwait(false);
        transaction.Add(sql);
        return MaterializedExecutionResult.NonQuery(recordsAffected);
    }

    /// <summary>
    /// 执行 BEGIN、已有队列、目标 DML、ROLLBACK，并按语句位置提取目标 DML 的 end 影响行数。
    /// </summary>
    private async Task<int> ExecuteTransactionNonQueryPreviewAsync(
        RemoteTransactionState transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        var statements = new List<SqlRequestBody>(transaction.Statements.Count + 3)
        {
            new() { Sql = "BEGIN" },
        };
        statements.AddRange(transaction.Statements.Select(static statement => new SqlRequestBody { Sql = statement }));
        statements.Add(new SqlRequestBody { Sql = sql });
        statements.Add(new SqlRequestBody { Sql = "ROLLBACK" });

        int targetResultIndex = transaction.Statements.Count + 1;
        IReadOnlyList<int> recordsAffected = await ExecuteBatchForRecordsAffectedAsync(statements, cancellationToken)
            .ConfigureAwait(false);
        if (recordsAffected.Count != statements.Count)
        {
            throw new InvalidDataException(
                $"远程事务 DML 预览返回 {recordsAffected.Count} 个结果，预期 {statements.Count} 个。");
        }

        return recordsAffected[targetResultIndex];
    }

    /// <summary>
    /// 执行 SQL 批次并按响应顺序读取每条语句 end 中的真实影响行数。
    /// </summary>
    private async Task<IReadOnlyList<int>> ExecuteBatchForRecordsAffectedAsync(
        IReadOnlyList<SqlRequestBody> statements,
        CancellationToken cancellationToken)
    {
        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        var url = $"v1/db/{Uri.EscapeDataString(_database)}/sql/batch";
        var json = JsonSerializer.Serialize(
            new SqlBatchRequestBody { Statements = [.. statements] },
            RemoteJsonContext.Default.SqlBatchRequestBody);
        using var response = await SendSqlRequestAsync(url, json, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        var result = new List<int>(statements.Count);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
                continue;

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                continue;
            if (root.TryGetProperty("error", out var errorProperty)
                && errorProperty.ValueKind == JsonValueKind.String)
            {
                var error = errorProperty.GetString() ?? "sql_error";
                var message = root.TryGetProperty("message", out var messageProperty)
                    && messageProperty.ValueKind == JsonValueKind.String
                        ? messageProperty.GetString() ?? string.Empty
                        : string.Empty;
                throw new SndbServerException(error, message, HttpStatusCode.OK);
            }

            if (root.TryGetProperty("type", out var typeProperty)
                && typeProperty.ValueKind == JsonValueKind.String
                && string.Equals(typeProperty.GetString(), "end", StringComparison.Ordinal)
                && root.TryGetProperty("recordsAffected", out var recordsAffectedProperty)
                && recordsAffectedProperty.ValueKind == JsonValueKind.Number)
            {
                result.Add(recordsAffectedProperty.GetInt32());
            }
        }

        return result;
    }

    private async Task<TransactionPreviewResult> ExecuteTransactionPreviewAsync(
        RemoteTransactionState transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        var statements = new List<SqlRequestBody>(transaction.Statements.Count + 3)
        {
            new() { Sql = "BEGIN" },
        };
        statements.AddRange(transaction.Statements.Select(static statement => new SqlRequestBody { Sql = statement }));
        statements.Add(new SqlRequestBody { Sql = sql });
        statements.Add(new SqlRequestBody { Sql = "ROLLBACK" });

        if (_http is null || _state != ConnectionState.Open)
            throw new InvalidOperationException("连接未打开。");

        var url = $"v1/db/{Uri.EscapeDataString(_database)}/sql/batch";
        var json = JsonSerializer.Serialize(
            new SqlBatchRequestBody { Statements = statements },
            RemoteJsonContext.Default.SqlBatchRequestBody);
        using var response = await SendSqlRequestAsync(url, json, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);

        string[] columns = [];
        string[]? columnTypes = null;
        SelectColumnInfo[]? columnInfo = null;
        var rows = new List<IReadOnlyList<object?>>();
        var readingRows = false;
        var sawResult = false;
        var recordsAffected = -1;
        var truncated = false;
        int resultIndex = 0;
        int targetResultIndex = transaction.Statements.Count + 1;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
                continue;

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && readingRows)
            {
                if (root.GetArrayLength() != columns.Length)
                    throw new InvalidDataException("远程事务预览行列数与 meta 不一致。");
                var values = new object?[columns.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = RemoteExecutionResult.ReadScalar(root[i], columnTypes?[i],
                        RemoteExecutionResult.HasNativeDateTimeResult(response), RemoteExecutionResult.HasNativeDurationResult(response),
                        RemoteExecutionResult.HasNativeDateTimeOffsetResult(response), RemoteExecutionResult.HasNativeDateTime2Result(response));
                rows.Add(values);
                continue;
            }

            if (root.ValueKind != JsonValueKind.Object)
                continue;
            if (root.TryGetProperty("error", out var errorProperty)
                && errorProperty.ValueKind == JsonValueKind.String)
            {
                var error = errorProperty.GetString() ?? "sql_error";
                var message = root.TryGetProperty("message", out var messageProperty)
                    && messageProperty.ValueKind == JsonValueKind.String
                        ? messageProperty.GetString() ?? string.Empty
                        : string.Empty;
                throw new SndbServerException(error, message, HttpStatusCode.OK);
            }

            if (!root.TryGetProperty("type", out var typeProperty)
                || typeProperty.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            switch (typeProperty.GetString())
            {
                case "meta":
                    if (resultIndex == targetResultIndex)
                    {
                        if (sawResult || readingRows)
                            throw new InvalidDataException("远程事务目标语句返回了多个结果集。");
                        columns = root.TryGetProperty("columns", out var columnsProperty)
                            && columnsProperty.ValueKind == JsonValueKind.Array
                                ? columnsProperty.EnumerateArray()
                                    .Select(static column => column.GetString() ?? string.Empty)
                                    .ToArray()
                                : [];
                        if (root.TryGetProperty("columnTypes", out var typesProperty))
                        {
                            if (typesProperty.ValueKind != JsonValueKind.Array
                                || typesProperty.GetArrayLength() != columns.Length)
                                throw new InvalidDataException("远程事务预览列类型与列名数量不一致。");
                            columnTypes = typesProperty.EnumerateArray()
                                .Select(static type => type.GetString() ?? string.Empty)
                                .ToArray();
                        }
                        columnInfo = RemoteExecutionResult.ReadColumnDeclarations(root, columns.Length);
                        if (!RemoteExecutionResult.HasNativeDateTime2Result(response)
                            && (columnTypes?.Contains("datetime2") == true
                                || columnInfo?.Any(static column => column.DataType == TableColumnType.DateTime2) == true))
                            throw new InvalidDataException("远程事务 DATETIME2 声明缺少 SQL v7 协商确认。");
                        if (!RemoteExecutionResult.HasNativeDateTimeOffsetResult(response)
                            && (columnTypes?.Contains("datetimeoffset") == true
                                || columnInfo?.Any(static column => column.DataType == TableColumnType.DateTimeOffset) == true))
                            throw new InvalidDataException("远程事务 DATETIMEOFFSET 声明缺少 SQL v6 协商确认。");
                        if (!RemoteExecutionResult.HasNativeDurationResult(response)
                            && (columnTypes?.Contains("duration") == true
                                || columnInfo?.Any(static column => column.DataType == TableColumnType.Duration) == true))
                            throw new InvalidDataException("远程事务 DURATION 声明缺少 SQL v5 协商确认。");
                        readingRows = true;
                    }
                    break;
                case "end":
                    if (resultIndex == targetResultIndex)
                    {
                        if (!readingRows)
                            throw new InvalidDataException("远程事务目标语句缺少结果列元信息。");
                        if (root.TryGetProperty("recordsAffected", out var recordsAffectedProperty)
                            && recordsAffectedProperty.ValueKind == JsonValueKind.Number)
                        {
                            recordsAffected = recordsAffectedProperty.GetInt32();
                        }
                        truncated = RemoteExecutionResult.ReadTruncated(root);
                        readingRows = false;
                        sawResult = true;
                    }
                    resultIndex++;
                    break;
            }
        }

        if (resultIndex != statements.Count)
            throw new InvalidDataException("远程事务预览响应结果数与请求语句数不一致。");
        if (!sawResult || columns.Length == 0)
            throw new InvalidDataException("远程事务查询响应缺少列元信息。");

        return new TransactionPreviewResult(columns, rows, recordsAffected, truncated, columnInfo);
    }

    private static TableColumn[] ResolveReturningColumns(InsertStatement statement, TableSchema schema)
    {
        if (statement.ReturningColumns.Count == 1 && statement.ReturningColumns[0] == "*")
            return [.. schema.Columns];

        var columns = new TableColumn[statement.ReturningColumns.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            string name = statement.ReturningColumns[i];
            columns[i] = schema.TryGetColumn(name)
                ?? throw new InvalidOperationException(
                    $"table '{schema.Name}' 的 RETURNING 中不存在列 '{name}'。");
        }

        return columns;
    }

    private static string BuildInsertSql(InsertStatement statement, bool returningAllColumns)
    {
        var sql = new StringBuilder();
        sql.Append("INSERT INTO ");
        AppendIdentifier(sql, statement.Measurement);
        if (statement.IsDefaultValues)
        {
            sql.Append(" DEFAULT VALUES");
        }
        else
        {
            sql.Append(" (");
            for (int i = 0; i < statement.Columns.Count; i++)
            {
                if (i > 0)
                    sql.Append(", ");
                AppendIdentifier(sql, statement.Columns[i]);
            }

            sql.Append(") VALUES ");
            for (int rowIndex = 0; rowIndex < statement.Rows.Count; rowIndex++)
            {
                if (rowIndex > 0)
                    sql.Append(", ");
                sql.Append('(');
                IReadOnlyList<SqlExpression> row = statement.Rows[rowIndex];
                for (int columnIndex = 0; columnIndex < row.Count; columnIndex++)
                {
                    if (columnIndex > 0)
                        sql.Append(", ");
                    AppendInsertExpression(sql, row[columnIndex]);
                }
                sql.Append(')');
            }
        }

        if (statement.OnConflict is { } conflict)
        {
            sql.Append(" ON CONFLICT");
            if (conflict.TargetColumns.Count != 0)
            {
                sql.Append(" (");
                for (int i = 0; i < conflict.TargetColumns.Count; i++)
                {
                    if (i > 0)
                        sql.Append(", ");
                    AppendIdentifier(sql, conflict.TargetColumns[i]);
                }

                sql.Append(')');
            }

            sql.Append(" DO NOTHING");
        }

        if (returningAllColumns)
            sql.Append(" RETURNING *");
        return sql.ToString();
    }

    private static string BuildReservedInsertSql(
        TableSchema schema,
        IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var columns = schema.Columns.Where(static column => !column.IsRowVersion).ToArray();
        var sql = new StringBuilder();
        sql.Append("INSERT INTO ");
        AppendIdentifier(sql, schema.Name);
        if (columns.Length == 0)
        {
            if (rows.Count != 1)
            {
                throw new NotSupportedException(
                    "远程事务不能回放仅含 ROWVERSION 列的多行 INSERT RETURNING。");
            }

            return sql.Append(" DEFAULT VALUES").ToString();
        }

        sql.Append(" (");
        for (int i = 0; i < columns.Length; i++)
        {
            if (i > 0)
                sql.Append(", ");
            AppendIdentifier(sql, columns[i].Name);
        }
        sql.Append(") VALUES ");

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            if (rowIndex > 0)
                sql.Append(", ");
            sql.Append('(');
            for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
            {
                if (columnIndex > 0)
                    sql.Append(", ");
                sql.Append(ParameterBinder.FormatLiteral(rows[rowIndex][columns[columnIndex].Ordinal]));
            }
            sql.Append(')');
        }

        return sql.ToString();
    }

    private static void AppendInsertExpression(StringBuilder sql, SqlExpression expression)
    {
        switch (expression)
        {
            case DefaultValueExpression:
                sql.Append("DEFAULT");
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Null }:
                sql.Append("NULL");
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Boolean } literal:
                sql.Append(literal.BooleanValue ? "TRUE" : "FALSE");
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Integer } literal:
                sql.Append(literal.IntegerValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Float } literal:
                sql.Append(literal.NumericText ?? ParameterBinder.FormatLiteral(literal.FloatValue));
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Decimal } literal:
                sql.Append(ParameterBinder.FormatLiteral(literal.DecimalValue));
                return;
            case LiteralExpression { Kind: SqlLiteralKind.String } literal:
                sql.Append(ParameterBinder.FormatLiteral(literal.StringValue ?? string.Empty));
                return;
            case LiteralExpression { Kind: SqlLiteralKind.Blob } literal:
                sql.Append(ParameterBinder.FormatLiteral(literal.BlobValue.ToArray()));
                return;
            case DurationLiteralExpression duration:
                sql.Append(duration.Milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return;
            case UnaryExpression { Operator: SqlUnaryOperator.Negate } unary:
                sql.Append('-');
                AppendInsertExpression(sql, unary.Operand);
                return;
            default:
                throw new NotSupportedException(
                    $"远程事务 INSERT RETURNING 暂不支持值表达式 '{expression.GetType().Name}'。");
        }
    }

    private static void AppendIdentifier(StringBuilder sql, string identifier)
        => sql.Append('"').Append(identifier.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');

    private sealed record TransactionPreviewResult(
        IReadOnlyList<string> Columns,
        IReadOnlyList<IReadOnlyList<object?>> Rows,
        int RecordsAffected,
        bool Truncated,
        IReadOnlyList<SelectColumnInfo>? ColumnInfo);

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

    /// <summary>
    /// 极简扫描 JSON 文本，提取顶层 <c>"m"</c> 字段。仅在远程客户端用于决定 endpoint 路径段，
    /// 真正的 JSON 解析仍由服务端 <see cref="JsonPointsReader"/> 完成。
    /// </summary>
    private static string? TryPeekJsonMeasurement(ReadOnlySpan<char> json)
    {
        // 寻找 "m" : "<value>" — 仅匹配第一处。容错有限，主要服务于按规范构造的 payload。
        int i = 0;
        while (i < json.Length)
        {
            // 找下一个 "
            int q1 = IndexOf(json, '"', i);
            if (q1 < 0) return null;
            int q2 = IndexOf(json, '"', q1 + 1);
            if (q2 < 0) return null;
            var key = json.Slice(q1 + 1, q2 - q1 - 1);
            i = q2 + 1;
            if (!key.Equals("m", StringComparison.Ordinal)) continue;
            // 跳过空白与冒号
            while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
            if (i >= json.Length || json[i] != ':') continue;
            i++;
            while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
            if (i >= json.Length || json[i] != '"') return null;
            int v1 = i + 1;
            int v2 = IndexOf(json, '"', v1);
            if (v2 < 0) return null;
            return new string(json.Slice(v1, v2 - v1));
        }
        return null;
    }

    private static int IndexOf(ReadOnlySpan<char> s, char c, int start)
    {
        for (int i = start; i < s.Length; i++)
            if (s[i] == c) return i;
        return -1;
    }

    private static string? SafePeekBulkMeasurement(ReadOnlyMemory<char> payload)
    {
        try { return SchemaBoundBulkValuesReader.PeekMeasurementName(payload.ToString()); }
        catch (BulkIngestException) { return null; }
    }

    private static RemoteTransactionState? GetTransactionState(object? transactionState)
        => transactionState switch
        {
            null => null,
            RemoteTransactionState transaction => transaction,
            _ => throw new InvalidOperationException("事务状态不是远程 SonnetDB 轻事务。"),
        };

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, HttpContent? content = null)
    {
        var http = _http ?? throw new InvalidOperationException("连接未打开。");
        var request = new HttpRequestMessage(method, url)
        {
            Version = http.DefaultRequestVersion,
            VersionPolicy = http.DefaultVersionPolicy,
            Content = content,
        };
        if (url.EndsWith("/sql", StringComparison.Ordinal) || url.EndsWith("/sql/batch", StringComparison.Ordinal))
            request.Headers.Add(SqlFrameCodec.ResultVersionHeader, SqlFrameCodec.NativeDateTimeResultVersion);
        ApplyConnectionSession(request);
        return request;
    }

    private static RemoteTransactionState GetRequiredTransactionState(object transactionState)
        => GetTransactionState(transactionState)
            ?? throw new InvalidOperationException("事务状态为空。");

    private static TableSchema ToTableSchema(RemoteTableInfo table)
    {
        var columns = table.Columns
            .OrderBy(static column => column.Ordinal)
            .Select(static column => (
                column.Name,
                ParseTableColumnType(column.DataType),
                column.IsNullable))
            .ToArray();
        var defaults = table.Columns
            .Where(static column => column.DefaultExpressionSql is not null)
            .ToDictionary(
                static column => column.Name,
                static column => column.DefaultExpressionSql,
                StringComparer.Ordinal);
        var rowVersionColumns = table.Columns
            .Where(static column => column.IsRowVersion)
            .Select(static column => column.Name)
            .ToHashSet(StringComparer.Ordinal);
        var autoIncrementColumns = table.Columns
            .Where(static column => column.IsAutoIncrement)
            .Select(static column => column.Name)
            .ToHashSet(StringComparer.Ordinal);
        var decimalDefinitions = table.Columns
            .Where(static column => string.Equals(column.DataType, "DECIMAL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(column.DataType, "NUMERIC", StringComparison.OrdinalIgnoreCase)
                || string.Equals(column.DataType, "Decimal", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                static column => column.Name,
                static column => (column.DecimalPrecision ?? (byte)38, column.DecimalScale ?? (byte)28),
                StringComparer.Ordinal);
        var indexes = table.Indexes
            .Select(static index => new TableIndexDefinition(
                index.Name,
                index.Columns,
                index.IsUnique,
                index.CreatedUtc.UtcDateTime.Ticks,
                index.JsonPath)
            { Descending = index.Descending ?? [], IncludedColumns = index.IncludedColumns ?? [] })
            .ToArray();
        var foreignKeys = (table.ForeignKeys ?? [])
            .Select(static foreignKey => new TableForeignKeyDefinition(
                foreignKey.Name,
                foreignKey.Columns,
                foreignKey.PrincipalTable,
                foreignKey.PrincipalColumns,
                ParseForeignKeyAction(foreignKey.OnDelete))
            {
                PrincipalSchemaName = foreignKey.PrincipalSchemaName ?? TableObjectName.DefaultSchemaName,
            })
            .ToArray();

        var schema = TableSchema.CreateWithDefaults(
            table.Name,
            columns,
            table.PrimaryKey,
            indexes,
            foreignKeys: foreignKeys,
            rowVersionColumns: rowVersionColumns,
            createdAtUtcTicks: table.CreatedUtc.UtcDateTime.Ticks,
            checkConstraints: null,
            columnDefaults: defaults,
            autoIncrementColumns: autoIncrementColumns,
            decimalDefinitions: decimalDefinitions);
        if (!string.IsNullOrWhiteSpace(table.SchemaName))
            schema = schema.WithSchemaName(table.SchemaName);
        schema = schema.WithComment(table.Comment);
        if (table.PrimaryKeyConstraintName is not null) schema = schema.WithPrimaryKeyConstraintName(table.PrimaryKeyConstraintName);
        foreach (var column in table.Columns)
        {
            schema = schema.WithColumnLength(column.Name, column.StringLength);
            if (column.Comment is not null)
                schema = schema.WithColumnComment(column.Name, column.Comment);
        }
        return schema;
    }

    private static ForeignKeyAction ParseForeignKeyAction(string value)
        => Enum.TryParse<ForeignKeyAction>(value, ignoreCase: true, out var action)
            ? action
            : ForeignKeyAction.NoAction;

    private static TableColumnType ParseTableColumnType(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Trim().ToUpperInvariant() switch
        {
            "INT" or "INT64" or "INTEGER" or "BIGINT" => TableColumnType.Int64,
            "FLOAT" or "FLOAT64" or "DOUBLE" or "REAL" => TableColumnType.Float64,
            "DECIMAL" or "NUMERIC" => TableColumnType.Decimal,
            "BOOL" or "BOOLEAN" => TableColumnType.Boolean,
            "STRING" or "TEXT" => TableColumnType.String,
            "DATETIME" or "TIMESTAMP" => TableColumnType.DateTime,
            "DATETIME2" => TableColumnType.DateTime2,
            "TIME" or "TIMEONLY" => TableColumnType.Time,
            "DURATION" => TableColumnType.Duration,
            "DATETIMEOFFSET" => TableColumnType.DateTimeOffset,
            "BLOB" or "BINARY" => TableColumnType.Blob,
            "JSON" => TableColumnType.Json,
            _ => Enum.TryParse<TableColumnType>(value, ignoreCase: true, out var parsed)
                ? parsed
                : throw new InvalidDataException($"远程 schema 返回未知表列类型 '{value}'。"),
        };
    }
}

internal sealed class RemoteTransactionState
{
    private readonly List<string> _statements = [];
    private bool _completed;

    public RemoteTransactionState(string? sessionId, bool supportsDmlBatch = false)
    {
        SessionId = sessionId;
        SupportsDmlBatch = supportsDmlBatch;
    }

    public string? SessionId { get; }

    public bool SupportsDmlBatch { get; }

    public IReadOnlyList<string> Statements => _statements;

    public void Add(string sql)
    {
        ThrowIfCompleted();
        _statements.Add(sql);
    }

    public void MarkCompleted()
        => _completed = true;

    public void ThrowIfCompleted()
    {
        if (_completed)
            throw new InvalidOperationException("轻事务已结束。");
    }
}
