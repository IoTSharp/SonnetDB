using System.Globalization;
using SonnetDB.Catalog;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Modbus;
using SonnetDB.Model;
using SonnetDB.Routines;
using SonnetDB.Sql.Ast;
using SonnetDB.Storage.Format;
using SonnetDB.Tables;
using SonnetDB.Views;

namespace SonnetDB.Sql.Execution;

/// <summary>
/// 把 <see cref="SqlStatement"/> AST 应用到 <see cref="Tsdb"/> 实例的执行器。
/// 当前 Milestone 支持 <see cref="CreateMeasurementStatement"/>、<see cref="InsertStatement"/>、
/// <see cref="SelectStatement"/> 与 <see cref="DeleteStatement"/>。
/// </summary>
public static partial class SqlExecutor
{
    private static readonly IReadOnlyList<string> _nameColumns =
        new List<string>(1) { "name" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeMeasurementColumns =
        new List<string>(3) { "column_name", "column_type", "data_type" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _showViewColumns =
        new List<string>(2) { "name", "created_utc" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeViewColumns =
        new List<string>(4) { "name", "definition", "dependencies", "created_utc" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _showMaterializedViewColumns =
        new List<string>(7)
        {
            "name", "status", "definition_version", "active_generation", "row_count", "refreshed_utc", "error"
        }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeMaterializedViewColumns =
        new List<string>(11)
        {
            "name", "definition", "dependencies", "definition_version", "status", "active_generation",
            "row_count", "created_utc", "last_refresh_utc", "last_successful_refresh_utc", "error"
        }.AsReadOnly();
    private static readonly IReadOnlyList<string> _showProcedureColumns =
        new List<string>(5) { "name", "parameters", "language", "requires_write", "created_utc" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeProcedureColumns =
        new List<string>(8)
        {
            "name", "parameters", "language", "body", "object_dependencies",
            "procedure_dependencies", "requires_write", "created_utc"
        }.AsReadOnly();
    private static readonly IReadOnlyList<string> _showTriggerColumns =
        new List<string>(13) { "name", "table_name", "event", "when", "created_utc", "enabled", "execution_order",
            "timing", "level", "old_table", "new_table", "is_constraint", "initially_deferred" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeTriggerColumns =
        new List<string>(16)
        {
            "name", "table_name", "event", "when", "language", "body", "dependencies", "created_utc",
            "enabled", "execution_order", "timing", "level", "old_table", "new_table",
            "is_constraint", "initially_deferred"
        }.AsReadOnly();
    private static readonly IReadOnlyList<string> _userColumns =
        new List<string>(4) { "name", "is_superuser", "created_utc", "token_count" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _grantColumns =
        new List<string>(3) { "user_name", "database", "permission" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _tokenColumns =
        new List<string>(4) { "token_id", "user_name", "created_utc", "last_used_utc" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _issuedTokenColumns =
        new List<string>(2) { "token_id", "token" }.AsReadOnly();

    /// <summary>
    /// 解析并执行单条 SQL 语句。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="sql">单条 SQL 文本。</param>
    /// <returns>语句执行结果对象（具体类型取决于语句种类）。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="NotSupportedException">语句类型尚未实现。</exception>
    public static object? Execute(Tsdb tsdb, string sql)
        => Execute(tsdb, databaseName: null, sql: sql, controlPlane: null);

    /// <summary>
    /// 解析并执行单条 SQL 语句，可选传入控制面以支持 CREATE USER / GRANT 等 DDL。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="sql">单条 SQL 文本。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    /// <returns>语句执行结果对象。</returns>
    public static object? Execute(Tsdb tsdb, string sql, IControlPlane? controlPlane)
        => Execute(tsdb, databaseName: null, sql: sql, controlPlane: controlPlane);

    /// <summary>
    /// 解析并执行单条 SQL 语句，可选传入当前数据库名以便 <c>EXPLAIN</c> 结果展示。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；嵌入式场景未知时可为 <c>null</c>。</param>
    /// <param name="sql">单条 SQL 文本。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    /// <returns>语句执行结果对象。</returns>
    public static object? Execute(Tsdb tsdb, string? databaseName, string sql, IControlPlane? controlPlane = null)
        => Execute(tsdb, databaseName, sql, parameters: null, controlPlane);

    /// <summary>
    /// 解析并执行单条参数化 SQL 语句（#213）。占位符 <c>?</c> / <c>@name</c> / <c>:name</c> 由
    /// <paramref name="parameters"/> 值绑定后执行；解析结果可命中解析缓存并对不同参数值复用。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；未知可为 <c>null</c>。</param>
    /// <param name="sql">单条 SQL 文本，可含参数占位符。</param>
    /// <param name="parameters">参数值集合；为 <c>null</c> 时不做参数绑定。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    /// <returns>语句执行结果对象。</returns>
    public static object? Execute(
        Tsdb tsdb,
        string? databaseName,
        string sql,
        SqlParameters? parameters,
        IControlPlane? controlPlane = null)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(sql);

        var statement = SqlParser.Parse(sql);
        statement = SqlParameterBinder.Bind(statement, parameters);
        SqlExecutionOptions options = SqlExecutionOptions.Default with
        {
            ParameterSensitiveQueryFingerprint = parameters is null
                ? null
                : SqlStatementFingerprint.CreateParameterSensitive(statement),
        };
        return ExecuteStatement(tsdb, databaseName, statement, controlPlane, transaction: null, options);
    }

    /// <summary>
    /// 使用显式治理选项执行单条参数化 SQL 语句。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；未知可为 <c>null</c>。</param>
    /// <param name="sql">单条 SQL 文本。</param>
    /// <param name="parameters">参数值集合；为 <c>null</c> 时不做参数绑定。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    /// <param name="options">取消、调用方、权限和例程上限。</param>
    /// <returns>语句执行结果对象。</returns>
    public static object? Execute(
        Tsdb tsdb,
        string? databaseName,
        string sql,
        SqlParameters? parameters,
        IControlPlane? controlPlane,
        SqlExecutionOptions options)
    {
        using var ragResourceScope = SqlRagResourceScope.Enter();
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(options);

        var statement = SqlParser.Parse(sql);
        statement = SqlParameterBinder.Bind(statement, parameters);
        return ExecuteStatement(
            tsdb,
            databaseName,
            statement,
            controlPlane,
            transaction: null,
            options with
            {
                QueryFingerprint = options.QueryFingerprint ?? SqlStatementFingerprint.Create(statement),
                ParameterSensitiveQueryFingerprint = parameters is null
                    ? options.ParameterSensitiveQueryFingerprint
                    : SqlStatementFingerprint.CreateParameterSensitive(statement),
            });
    }

    /// <summary>
    /// 执行一条 M40 #364 受限 GQL 风格只读查询，并复用现有 SQL/PGQ Graph AST、规划器和执行器。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="gql">以 <c>USE GRAPH</c> 开始的查询文本。</param>
    /// <returns>查询或 EXPLAIN 结果。</returns>
    public static SelectExecutionResult ExecuteGql(Tsdb tsdb, string gql)
        => ExecuteGql(tsdb, databaseName: null, gql, parameters: null, SqlExecutionOptions.Default);

    /// <summary>
    /// 执行一条参数化的 M40 #364 受限 GQL 风格只读查询。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="gql">以 <c>USE GRAPH</c> 开始的查询文本。</param>
    /// <param name="parameters">参数值集合；为 <c>null</c> 时不做参数绑定。</param>
    /// <returns>查询或 EXPLAIN 结果。</returns>
    public static SelectExecutionResult ExecuteGql(
        Tsdb tsdb,
        string gql,
        SqlParameters? parameters)
        => ExecuteGql(tsdb, databaseName: null, gql, parameters, SqlExecutionOptions.Default);

    /// <summary>
    /// 使用显式数据库名和治理选项执行一条参数化的受限 GQL 风格只读查询。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；未知可为 <c>null</c>。</param>
    /// <param name="gql">以 <c>USE GRAPH</c> 开始的查询文本。</param>
    /// <param name="parameters">参数值集合；为 <c>null</c> 时不做参数绑定。</param>
    /// <param name="options">取消、调用方、权限和例程上限。</param>
    /// <returns>查询或 EXPLAIN 结果。</returns>
    public static SelectExecutionResult ExecuteGql(
        Tsdb tsdb,
        string? databaseName,
        string gql,
        SqlParameters? parameters,
        SqlExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(gql);
        ArgumentNullException.ThrowIfNull(options);

        SqlStatement statement = GqlParser.Parse(gql);
        statement = SqlParameterBinder.Bind(statement, parameters);
        object? result = ExecuteStatement(
            tsdb,
            databaseName,
            statement,
            controlPlane: null,
            transaction: null,
            options with
            {
                StreamResults = false,
                ParameterSensitiveQueryFingerprint = parameters is null
                    ? options.ParameterSensitiveQueryFingerprint
                    : SqlStatementFingerprint.CreateParameterSensitive(statement),
            });
        return result as SelectExecutionResult
            ?? throw new InvalidOperationException("GQL 只读入口返回了非查询结果。");
    }

    /// <summary>
    /// 解析并执行一段 SQL 脚本，支持 <c>BEGIN</c> / <c>COMMIT</c> / <c>ROLLBACK</c> 轻事务。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="sql">SQL 脚本文本。</param>
    /// <returns>每条语句的执行结果。</returns>
    public static IReadOnlyList<object?> ExecuteScript(Tsdb tsdb, string sql)
        => ExecuteScript(tsdb, databaseName: null, sql: sql, controlPlane: null);

    /// <summary>
    /// 使用显式治理选项执行一段 SQL 脚本，支持 <c>BEGIN</c> / <c>COMMIT</c> /
    /// <c>ROLLBACK</c> 轻事务。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="sql">SQL 脚本文本。</param>
    /// <param name="options">取消、调用方、权限和例程上限。</param>
    /// <returns>每条语句的执行结果。</returns>
    public static IReadOnlyList<object?> ExecuteScript(
        Tsdb tsdb,
        string sql,
        SqlExecutionOptions options)
        => ExecuteScript(
            tsdb,
            databaseName: null,
            sql: sql,
            controlPlane: null,
            options: options);

    /// <summary>
    /// 解析并执行一段 SQL 脚本，支持可选控制面与轻事务。
    /// </summary>
    public static IReadOnlyList<object?> ExecuteScript(Tsdb tsdb, string? databaseName, string sql, IControlPlane? controlPlane = null)
        => ExecuteScript(tsdb, databaseName, sql, controlPlane, SqlExecutionOptions.Default);

    /// <summary>
    /// 使用显式治理选项执行一段 SQL 脚本，可选传入控制面。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；未知可为 <c>null</c>。</param>
    /// <param name="sql">SQL 脚本文本。</param>
    /// <param name="controlPlane">控制面实现。</param>
    /// <param name="options">取消、调用方、权限和例程上限。</param>
    /// <returns>每条语句的执行结果。</returns>
    public static IReadOnlyList<object?> ExecuteScript(
        Tsdb tsdb,
        string? databaseName,
        string sql,
        IControlPlane? controlPlane,
        SqlExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(options);

        var statements = SqlParser.ParseScript(sql);
        options = options with { StreamResults = false };
        var results = new List<object?>(statements.Count);
        SqlTransactionContext? transaction = null;
        try
        {
            foreach (var statement in statements)
            {
                if (statement is BeginTransactionStatement && transaction is not null && !transaction.IsCompleted)
                    throw new InvalidOperationException("当前已有活动轻事务，不能嵌套 BEGIN。");

                var result = ExecuteStatement(tsdb, databaseName, statement, controlPlane, transaction, options);
                if (result is SqlTransactionContext started)
                {
                    transaction = started;
                }
                else if (statement is CommitTransactionStatement or RollbackTransactionStatement)
                {
                    transaction = null;
                }

                results.Add(result);
            }

            if (transaction is not null && !transaction.IsCompleted)
                throw new InvalidOperationException("SQL 脚本结束时仍有未提交的轻事务。");

            return results.AsReadOnly();
        }
        finally
        {
            if (transaction is { IsCompleted: false })
                RollbackTransaction(tsdb, transaction);
        }
    }

    /// <summary>
    /// 执行一条已解析的 SQL 语句。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="statement">已解析的语句 AST。</param>
    /// <returns>执行结果。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="NotSupportedException">语句类型尚未实现。</exception>
    public static object? ExecuteStatement(Tsdb tsdb, SqlStatement statement)
        => ExecuteStatement(tsdb, databaseName: null, statement: statement, controlPlane: null);

    /// <summary>按名称和方向执行已有 SQL 过程，并返回完整成功后的结果及输出快照。</summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="name">过程名称，直接查找目录，不作为 SQL 文本执行。</param>
    /// <param name="arguments">命名参数；集合顺序不影响绑定。</param>
    /// <param name="transaction">调用方已有事务。</param>
    /// <param name="options">取消、权限及预算；省略时采用嵌入式默认值。</param>
    /// <param name="databaseName">可选数据库名称。</param>
    /// <param name="controlPlane">可选控制面。</param>
    /// <param name="validateCompletion">提交前的结果检查或编码回调；抛出异常会撤销本次调用，不得发布输出或执行外部副作用。</param>
    /// <returns>成功完成的多结果与输出快照；失败时抛出原有例程诊断。</returns>
    public static ProcedureExecutionResult ExecuteProcedure(
        Tsdb tsdb,
        string name,
        IReadOnlyList<ProcedureCallArgument> arguments,
        SqlTransactionContext? transaction = null,
        SqlExecutionOptions? options = null,
        string? databaseName = null,
        IControlPlane? controlPlane = null,
        Action<ProcedureExecutionResult>? validateCompletion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(arguments.Count, 1024);
        var statement = new CallProcedureStatement(name, [])
        {
            NamedArguments = Array.AsReadOnly(arguments.ToArray()),
            CompletionValidator = validateCompletion,
        };
        return (ProcedureExecutionResult)ExecuteStatement(
            tsdb, databaseName, statement, controlPlane, transaction, options ?? SqlExecutionOptions.Default)!;
    }

    /// <summary>
    /// 执行一条已解析的 SQL 语句，可选传入控制面以支持控制面 DDL。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="statement">已解析的语句 AST。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    public static object? ExecuteStatement(Tsdb tsdb, SqlStatement statement, IControlPlane? controlPlane)
        => ExecuteStatement(tsdb, databaseName: null, statement: statement, controlPlane: controlPlane);

    /// <summary>
    /// 执行一条已解析的 SQL 语句，可选传入当前数据库名以便 <c>EXPLAIN</c> 结果展示。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="databaseName">当前数据库名；嵌入式场景未知时可为 <c>null</c>。</param>
    /// <param name="statement">已解析的语句 AST。</param>
    /// <param name="controlPlane">控制面实现；为 <c>null</c> 时控制面 DDL 抛 <see cref="NotSupportedException"/>。</param>
    public static object? ExecuteStatement(Tsdb tsdb, string? databaseName, SqlStatement statement, IControlPlane? controlPlane = null)
        => ExecuteStatement(tsdb, databaseName, statement, controlPlane, transaction: null);

    /// <summary>
    /// 执行一条已解析的 SQL 语句，可选传入轻事务上下文。
    /// </summary>
    public static object? ExecuteStatement(
        Tsdb tsdb,
        string? databaseName,
        SqlStatement statement,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
        => ExecuteStatement(
            tsdb,
            databaseName,
            statement,
            controlPlane,
            transaction,
            SqlExecutionOptions.Default);

    /// <summary>
    /// 使用显式治理选项执行一条已解析语句；现有重载保持默认嵌入式行为。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="databaseName">可选数据库名。</param>
    /// <param name="statement">已解析 AST。</param>
    /// <param name="controlPlane">可选控制面。</param>
    /// <param name="transaction">可选轻事务。</param>
    /// <param name="options">取消、调用方、权限和例程上限。</param>
    /// <returns>语句执行结果。</returns>
    public static object? ExecuteStatement(
        Tsdb tsdb,
        string? databaseName,
        SqlStatement statement,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction,
        SqlExecutionOptions options)
    {
        using var ragResourceScope = SqlRagResourceScope.Enter();
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(options);
        SqlDdlTransactionWorkspace? ddlWorkspace = transaction?.DdlWorkspace;
        Tsdb executionDatabase = ddlWorkspace?.Database ?? tsdb;
        SqlSessionContext? session = options.SessionContext ?? SqlSessionContext.Current ?? transaction?.SessionContext;
        using IDisposable? sessionScope = session?.EnterScope(options.CancellationToken);
        session?.ValidateDatabase(tsdb);
        if (session is not null)
        {
            options = options with { SessionContext = session };
            transaction?.AttachSession(session);
        }
        SqlMeasurementInsertTiming? insertTiming = options.MeasurementInsertTiming;
        long nameBindStarted = SqlMeasurementInsertTiming.Start(insertTiming);
        statement = BindNames(executionDatabase, statement);
        if (insertTiming is not null)
            SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.NameBindTicks, nameBindStarted);
        SqlLockingReadContract.Validate(statement);
        CancellationToken callerCancellation = options.CancellationToken;
        using var deadlineSource = options.CreateDeadlineSource();
        if (deadlineSource is not null)
        {
            // 将绝对截止时间折叠为当前调用的取消令牌；清除属性避免嵌套 SELECT
            // 重新创建计时器并延长原始请求的有效期。
            options = options with
            {
                CancellationToken = deadlineSource.Token,
            };
        }
        options.Validate();
        SqlSequenceRuntime.Validate(tsdb, statement, options);
        if (options.HasMaterializationLimits || SqlRowRetentionBudget.HasExecutionBudget)
            SqlMaterializationContract.Validate(tsdb, statement);
        if (options.QueryFingerprint is null)
            options = options with { QueryFingerprint = SqlStatementFingerprint.Create(statement) };
        RejectUnsupportedStatementInActiveTransaction(statement, transaction);
        SqlSerializableSourceValidator.Validate(executionDatabase, statement, transaction, options.CancellationToken);
        EnsureModbusAdministrationAllowed(statement, options);

        bool isRootStatement = RoutineExecutionContext.Current is null;
        using var queryResourcesScope = SqlQueryResources.EnterRoot(tsdb, options);
        using var materializationScope = SqlRowRetentionBudget.EnterExecution(options);
        using var routineExecutionScope = RoutineExecutionContext.EnterRoot(options);
        using var sequenceScope = SqlSequenceRuntime.Enter(tsdb, options);
        // COMMIT owns cancellation failure cleanup, including a pre-cancelled request.
        if (statement is not CommitTransactionStatement)
            ThrowIfCancellationRequested();
        // read-your-writes：把活动轻事务设为 ambient，供 SELECT 读路径叠加本事务缓冲写（#218）。
        using var transactionScope = SqlTransactionContext.EnterScope(transaction);
        transaction?.ExpandDeferredCascades(tsdb.Tables);
        // UDF 解析必须覆盖 DML 的绑定与求值阶段，不能只在 SELECT 分发器内建立作用域。
        using var functionScope = SonnetDB.Query.Functions.UserFunctionRegistry.EnterScope(tsdb.Functions);
        SqlDateTimeOffsetContract.Validate(executionDatabase, statement);
        RejectDirectModbusSourceWrites(executionDatabase, statement);
        if (statement is SelectStatement sequenceQuery)
            SqlDurationResultContract.ValidateBeforeSequence(tsdb, sequenceQuery);

        if (isRootStatement && transaction is null && options.StreamResults
            && statement is SelectStatement ordered
            && TryExecuteOrderedSelectStream(executionDatabase, ordered, options, callerCancellation) is { } stream)
        {
            return stream;
        }

        if (IsTemporaryMutation(tsdb, statement))
            return ExecuteTemporaryMutation(tsdb, statement, transaction, options);

        if (transaction is { IsCompleted: false }
            && SqlDdlTransactionStatement.IsSupported(statement))
        {
            if (ddlWorkspace is not null)
            {
                // 后续 DDL 必须看到先前成功的 DML；同时在更换 schema 对象或行布局前
                // 消费其旧 schema 绑定。仅写入私有副本，源目录仍由同一 journal 原子提交。
                transaction.ValidateMutationSchemas(ddlWorkspace.Tables.Catalog);
                transaction.PromoteBufferedDmlToDdlWorkspace(ddlWorkspace);
            }
            ddlWorkspace ??= transaction.GetOrCreateDdlWorkspace(
                tsdb,
                cancellationToken: options.CancellationToken);
            object? ddlResult = ddlWorkspace.ExecuteDdl(statement, options);
            transaction.RecordDdlWorkspaceMutation();
            return ddlResult;
        }

        object? executionResult = statement switch
        {
            CreateSequenceStatement sequence => executionDatabase.ExecuteSchemaMutation(() =>
            {
                executionDatabase.Sequences.Create(sequence.Name, sequence.NameIsQuoted, sequence.Start, sequence.Increment, sequence.IfNotExists);
                return new RowsAffectedExecutionResult(sequence.Name, 0, "create_sequence");
            }),
            DropSequenceStatement sequence => executionDatabase.ExecuteSchemaMutation(() =>
                new RowsAffectedExecutionResult(sequence.Name,
                    executionDatabase.Sequences.Drop(sequence.Name, sequence.NameIsQuoted, sequence.IfExists) ? 1 : 0, "drop_sequence")),
            BeginTransactionStatement => new SqlTransactionContext(),
            SavepointStatement savepoint => transaction is null
                ? throw new InvalidOperationException("SAVEPOINT 前没有活动轻事务。")
                : ExecuteSavepoint(transaction, savepoint),
            RollbackToSavepointStatement rollbackTo => transaction is null
                ? throw new InvalidOperationException("ROLLBACK TO SAVEPOINT 前没有活动轻事务。")
                : ExecuteRollbackToSavepoint(executionDatabase, transaction, rollbackTo),
            ReleaseSavepointStatement release => transaction is null
                ? throw new InvalidOperationException("RELEASE SAVEPOINT 前没有活动轻事务。")
                : ExecuteReleaseSavepoint(transaction, release),
            CommitTransactionStatement => transaction is null
                ? throw new InvalidOperationException("COMMIT 前没有活动轻事务。")
                : TableSqlExecutor.CommitTransaction(tsdb, transaction),
            RollbackTransactionStatement => RollbackTransaction(tsdb, transaction),
            CreateModbusSourceStatement createModbusSource =>
                ModbusSqlExecutor.ExecuteCreateSource(executionDatabase, createModbusSource),
            CreateModbusEndpointStatement createModbusEndpoint =>
                ModbusSqlExecutor.ExecuteCreateEndpoint(executionDatabase, createModbusEndpoint),
            WriteModbusStatement => throw new NotSupportedException(
                "WRITE MODBUS 只能通过具备确认令牌、持久审计和网络运行时的 Server REST SQL 端点执行。"),
            CreateMeasurementStatement create => ExecuteCreateMeasurement(executionDatabase, create),
            CreateGraphStatement createGraph => GraphSqlExecutor.CreateGraph(executionDatabase, createGraph),
            CreatePropertyGraphStatement createPropertyGraph =>
                GraphSqlExecutor.CreatePropertyGraph(executionDatabase, createPropertyGraph),
            CreateTableStatement createTable => TableSqlExecutor.ExecuteCreateTable(executionDatabase, createTable),
            CreateTableAsStatement createAs => ExecuteCreateTableAs(executionDatabase, createAs, transaction, options),
            CreateDocumentCollectionStatement createDocumentCollection => DocumentSqlExecutor.ExecuteCreateCollection(executionDatabase, createDocumentCollection),
            CreateViewStatement createView => executionDatabase.ExecuteSchemaMutation(
                () => ExecuteCreateView(executionDatabase, createView)),
            CreateMaterializedViewStatement createMaterializedView => executionDatabase.ExecuteSchemaMutation(
                () => ExecuteCreateMaterializedView(executionDatabase, createMaterializedView)),
            CreateProcedureStatement createProcedure => executionDatabase.ExecuteSchemaMutation(() => SqlRoutineRuntime.CreateProcedure(executionDatabase, createProcedure)),
            CreateTriggerStatement createTrigger => executionDatabase.ExecuteSchemaMutation(() => SqlRoutineRuntime.CreateTrigger(executionDatabase, createTrigger)),
            AlterTriggerStatement alterTrigger => executionDatabase.ExecuteSchemaMutation(() => SqlRoutineRuntime.AlterTrigger(executionDatabase, alterTrigger)),
            CreateTableIndexStatement createIndex => ExecuteCreateIndex(executionDatabase, createIndex),
            CreateDocumentIndexStatement createDocumentIndex => DocumentSqlExecutor.ExecuteCreateIndex(executionDatabase, createDocumentIndex),
            CreateDocumentPathIndexStatement createDocumentIndex => DocumentSqlExecutor.ExecuteCreateIndex(
                executionDatabase,
                new CreateDocumentIndexStatement(
                    createDocumentIndex.IndexName,
                    createDocumentIndex.CollectionName,
                    [createDocumentIndex.Path],
                    IfNotExists: createDocumentIndex.IfNotExists)),
            CreateTableJsonPathIndexStatement createTableJsonIndex => TableSqlExecutor.ExecuteCreateJsonPathIndex(executionDatabase, createTableJsonIndex),
            CreateFullTextIndexStatement createFullTextIndex => DocumentSqlExecutor.ExecuteCreateFullTextIndex(executionDatabase, createFullTextIndex),
            CreateDocumentVectorIndexStatement createVectorIndex => DocumentSqlExecutor.ExecuteCreateVectorIndex(executionDatabase, createVectorIndex),
            ImportJsonStatement importJson => JsonFileSqlExecutor.ExecuteImport(
                executionDatabase,
                databaseName,
                importJson,
                controlPlane),
            InsertStatement insert => ExecuteBoundInsert(executionDatabase, databaseName, insert, controlPlane, transaction, insertTiming),
            InsertGraphStatement insertGraph => GraphSqlExecutor.InsertGraph(executionDatabase, insertGraph),
            UpdateGraphStatement updateGraph => GraphSqlExecutor.UpdateGraph(executionDatabase, updateGraph),
            DeleteGraphStatement deleteGraph => GraphSqlExecutor.DeleteGraph(executionDatabase, deleteGraph),
            SelectStatement select => ExecuteSelect(executionDatabase, select,
                isRootStatement ? options.PreviewMaxRows : null,
                isRootStatement ? options.PreviewMaxBytes : null),
            CallProcedureStatement call => SqlRoutineRuntime.ExecuteCall(executionDatabase, databaseName, call, controlPlane, transaction),
            ExplainRoutineStatement explainRoutine => SqlRoutineRuntime.ExplainRoutine(executionDatabase, explainRoutine),
            ShowRoutineDiagnosticsStatement showRoutine => ShowRoutineDiagnostics(executionDatabase, showRoutine),
            RefreshMaterializedViewStatement refreshMaterializedView => ExecuteRefreshMaterializedView(executionDatabase, refreshMaterializedView),
            DeleteStatement delete => ExecuteDelete(executionDatabase, databaseName, delete, controlPlane, transaction),
            TruncateTableStatement truncate => ExecuteTruncate(executionDatabase, truncate),
            UpdateStatement update => ExecuteUpdate(executionDatabase, databaseName, update, controlPlane, transaction),
            DropMeasurementStatement dropMeasurement => ExecuteDropMeasurement(executionDatabase, dropMeasurement),
            DropGraphStatement dropGraph => GraphSqlExecutor.DropGraph(executionDatabase, dropGraph),
            DropPropertyGraphStatement dropPropertyGraph =>
                GraphSqlExecutor.DropPropertyGraph(executionDatabase, dropPropertyGraph),
            DropTableStatement dropTable => TableSqlExecutor.ExecuteDropTable(executionDatabase, dropTable),
            DropDocumentCollectionStatement dropDocumentCollection => DocumentSqlExecutor.ExecuteDropCollection(executionDatabase, dropDocumentCollection),
            DropViewStatement dropView => executionDatabase.ExecuteSchemaMutation(
                () => ExecuteDropView(executionDatabase, dropView)),
            DropMaterializedViewStatement dropMaterializedView => executionDatabase.ExecuteSchemaMutation(
                () => ExecuteDropMaterializedView(executionDatabase, dropMaterializedView)),
            DropProcedureStatement dropProcedure => executionDatabase.ExecuteSchemaMutation(() => SqlRoutineRuntime.DropProcedure(executionDatabase, dropProcedure)),
            DropTriggerStatement dropTrigger => executionDatabase.ExecuteSchemaMutation(() => SqlRoutineRuntime.DropTrigger(executionDatabase, dropTrigger)),
            DropTableIndexStatement dropIndex => TableSqlExecutor.ExecuteDropIndex(executionDatabase, dropIndex),
            DropDocumentPathIndexStatement dropDocumentIndex => DocumentSqlExecutor.ExecuteDropIndex(executionDatabase, dropDocumentIndex),
            DropFullTextIndexStatement dropFullTextIndex => DocumentSqlExecutor.ExecuteDropFullTextIndex(executionDatabase, dropFullTextIndex),
            DropDocumentVectorIndexStatement dropVectorIndex => DocumentSqlExecutor.ExecuteDropVectorIndex(executionDatabase, dropVectorIndex),
            CommentOnTableStatement comment => TableSqlExecutor.ExecuteComment(executionDatabase, comment),
            AlterTableAddColumnStatement alterAddColumn => TableSqlExecutor.ExecuteAlterTableAddColumn(executionDatabase, alterAddColumn),
            AlterTableAlterPrimaryKeyStatement alterPrimaryKey => TableSqlExecutor.ExecuteAlterTablePrimaryKey(executionDatabase, alterPrimaryKey),
            AlterTableAutoIncrementStatement identity => ExecuteIdentityMaintenance(executionDatabase, identity),
            AlterTableAlterColumnStatement alterColumn => TableSqlExecutor.ExecuteAlterTableAlterColumn(executionDatabase, alterColumn),
            AlterTableAddForeignKeyStatement alterAddForeignKey => TableSqlExecutor.ExecuteAlterTableAddForeignKey(executionDatabase, alterAddForeignKey),
            AlterTableAddCheckConstraintStatement alterAddCheckConstraint => TableSqlExecutor.ExecuteAlterTableAddCheckConstraint(executionDatabase, alterAddCheckConstraint),
            AlterTableDropColumnStatement alterDropColumn => TableSqlExecutor.ExecuteAlterTableDropColumn(executionDatabase, alterDropColumn),
            AlterTableDropConstraintStatement alterDropConstraint => TableSqlExecutor.ExecuteAlterTableDropConstraint(executionDatabase, alterDropConstraint),
            AlterTableRenameColumnStatement alterRenameColumn => TableSqlExecutor.ExecuteAlterTableRenameColumn(executionDatabase, alterRenameColumn),
            AlterTableRenameTableStatement alterRenameTable => TableSqlExecutor.ExecuteAlterTableRenameTable(executionDatabase, alterRenameTable),
            AlterDocumentCollectionSetValidatorStatement setValidator => DocumentSqlExecutor.ExecuteSetValidator(executionDatabase, setValidator),
            AlterDocumentCollectionDropValidatorStatement dropValidator => DocumentSqlExecutor.ExecuteDropValidator(executionDatabase, dropValidator),
            ShowMeasurementsStatement => ShowMeasurements(executionDatabase),
            ShowGraphsStatement => GraphSqlExecutor.ShowGraphs(executionDatabase),
            ShowPropertyGraphsStatement => GraphSqlExecutor.ShowPropertyGraphs(executionDatabase),
            ShowTablesStatement => TableSqlExecutor.ShowTables(executionDatabase),
            ShowViewsStatement => ShowViews(executionDatabase),
            ShowMaterializedViewsStatement => ShowMaterializedViews(executionDatabase),
            ShowProceduresStatement => ShowProcedures(executionDatabase),
            ShowTriggersStatement showTriggers => ShowTriggers(executionDatabase, showTriggers.TableName),
            ShowDocumentCollectionsStatement => DocumentSqlExecutor.ShowCollections(executionDatabase),
            ShowTableIndexesStatement showIndexes => TableSqlExecutor.ShowIndexes(executionDatabase, showIndexes.TableName),
            ShowDocumentIndexesStatement showDocumentIndexes => DocumentSqlExecutor.ShowIndexes(executionDatabase, showDocumentIndexes.CollectionName),
            ShowFullTextIndexesStatement showFullTextIndexes => DocumentSqlExecutor.ShowFullTextIndexes(executionDatabase, showFullTextIndexes.CollectionName),
            ShowModbusSourcesStatement => ModbusSqlExecutor.ShowSources(executionDatabase.Modbus),
            ShowModbusEndpointsStatement => ModbusSqlExecutor.ShowEndpoints(executionDatabase.Modbus),
            ShowModbusWriteAuditStatement => throw new NotSupportedException(
                "SHOW MODBUS WRITE AUDIT 只能通过持有服务端审计存储的 Server REST SQL 端点执行。"),
            DescribeMeasurementStatement describe => DescribeMeasurement(executionDatabase, describe.Name),
            DescribeGraphStatement describeGraph => GraphSqlExecutor.DescribeGraph(executionDatabase, describeGraph.Name),
            DescribePropertyGraphStatement describePropertyGraph =>
                GraphSqlExecutor.DescribePropertyGraph(executionDatabase, describePropertyGraph.Name),
            AnalyzeGraphStatement analyzeGraph => GraphSqlExecutor.AnalyzeGraph(executionDatabase, analyzeGraph),
            DescribeTableStatement describeTable => TableSqlExecutor.DescribeTable(executionDatabase, describeTable.Name),
            AnalyzeTableStatement analyzeTable => TableSqlExecutor.ExecuteAnalyze(executionDatabase, analyzeTable),
            DescribeViewStatement describeView => DescribeView(executionDatabase,
                executionDatabase.Views.Catalog.Resolve(describeView.Name, describeView.NameIsQuoted)?.Name ?? describeView.Name),
            DescribeMaterializedViewStatement describeMaterializedView => DescribeMaterializedView(executionDatabase,
                executionDatabase.MaterializedViews.Catalog.Resolve(describeMaterializedView.Name, describeMaterializedView.NameIsQuoted)?.Name
                    ?? describeMaterializedView.Name),
            DescribeProcedureStatement describeProcedure => DescribeProcedure(executionDatabase, describeProcedure.Name),
            DescribeTriggerStatement describeTrigger => DescribeTrigger(executionDatabase, describeTrigger.Name),
            DescribeDocumentCollectionStatement describeDocumentCollection => DocumentSqlExecutor.DescribeCollection(executionDatabase, describeDocumentCollection.Name),
            DescribeModbusSourceStatement describeModbusSource =>
                ModbusSqlExecutor.DescribeSource(executionDatabase.Modbus, describeModbusSource.Name),
            DescribeModbusEndpointStatement describeModbusEndpoint =>
                ModbusSqlExecutor.DescribeEndpoint(executionDatabase.Modbus, describeModbusEndpoint.Name),
            DescribeModbusTableStatement describeModbusTable =>
                ModbusSqlExecutor.DescribeTable(executionDatabase.Modbus.Catalog, describeModbusTable.Name),
            ExplainStatement explain => ExecuteExplain(executionDatabase, databaseName, explain),
            CreateUserStatement createUser => ExecuteControlPlane(controlPlane,
                cp => { cp.CreateUser(createUser.UserName, createUser.Password, createUser.IsSuperuser); return (object)1; }),
            AlterUserPasswordStatement alterUser => ExecuteControlPlane(controlPlane,
                cp => { cp.AlterUserPassword(alterUser.UserName, alterUser.NewPassword); return (object)1; }),
            DropUserStatement dropUser => ExecuteControlPlane(controlPlane,
                cp => { cp.DropUser(dropUser.UserName); return (object)1; }),
            GrantStatement grant => ExecuteControlPlane(controlPlane,
                cp => { cp.Grant(grant.UserName, grant.Database, grant.Permission); return (object)1; }),
            RevokeStatement revoke => ExecuteControlPlane(controlPlane,
                cp => { cp.Revoke(revoke.UserName, revoke.Database); return (object)1; }),
            CreateDatabaseStatement createDb => ExecuteControlPlane(controlPlane,
                cp => { cp.CreateDatabase(createDb.DatabaseName); return (object)1; }),
            DropDatabaseStatement dropDb => ExecuteControlPlane(controlPlane,
                cp => { cp.DropDatabase(dropDb.DatabaseName); return (object)1; }),
            ShowUsersStatement => ExecuteControlPlane(controlPlane, ShowUsers),
            ShowGrantsStatement showGrants => ExecuteControlPlane(controlPlane, cp => ShowGrants(cp, showGrants.UserName)),
            ShowDatabasesStatement => ExecuteControlPlane(controlPlane, ShowDatabases),
            ShowTokensStatement showTokens => ExecuteControlPlane(controlPlane, cp => ShowTokens(cp, showTokens.UserName)),
            IssueTokenStatement issueToken => ExecuteControlPlane(controlPlane, cp => IssueToken(cp, issueToken.UserName)),
            RevokeTokenStatement revokeToken => ExecuteControlPlane(controlPlane,
                cp => { cp.RevokeToken(revokeToken.TokenId); return (object)1; }),
            _ => throw new NotSupportedException(
                $"SQL 语句类型 '{statement.GetType().Name}' 尚未实现。"),
        };
        // 过程内 SELECT 必须在其拥有的事务提交前验证，动态表达式也不能逃过旧协议拒绝。
        SqlDurationResultContract.Validate(executionResult);
        if (executionResult is SqlTransactionContext started && session is not null)
            started.AttachSession(session);
        return executionResult;
    }

    /// <summary>
    /// 轮询当前 SQL 执行的取消令牌，保留例程取消的标准错误合同。
    /// </summary>
    internal static void ThrowIfCancellationRequested()
    {
        if (RoutineExecutionContext.Current is { } routine)
        {
            routine.CheckCancellation();
            return;
        }

        // 直接调用 ExecuteSelect 时没有例程根作用域；仍须让查询资源中的
        // 调用方令牌生效，尤其是 EXPLAIN ANALYZE 的嵌入式辅助入口。
        SqlQueryResources.Current?.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 拒绝普通关系表 DML 直接改写 source 映射列；这些列只能由轮询或受治理的 WRITE MODBUS 更新。
    /// </summary>
    private static void RejectDirectModbusSourceWrites(Tsdb tsdb, SqlStatement statement)
    {
        string? tableName = statement switch
        {
            InsertStatement insert => insert.Measurement,
            UpdateStatement update => update.TableName,
            ImportJsonStatement importJson => importJson.TargetName,
            _ => null,
        };
        if (tableName is null)
            return;

        ModbusTableBinding? binding = tsdb.Modbus.Catalog.TryGetBinding(tableName);
        if (binding is not { Direction: ModbusMappingDirection.SourceToTable })
            return;

        HashSet<string> mappedColumns = binding.Columns
            .Select(static mapping => mapping.ColumnName)
            .ToHashSet(StringComparer.Ordinal);
        bool writesMappedColumn = statement switch
        {
            // Source 表的逻辑行由采集 runtime 创建。即使 INSERT 省略映射列，
            // DEFAULT/NULL 也会形成一个伪造的本地设备影子，因此整条 INSERT 都拒绝。
            InsertStatement => true,
            UpdateStatement update => update.Assignments.Any(assignment => mappedColumns.Contains(assignment.ColumnName)),
            ImportJsonStatement => true,
            _ => false,
        };
        if (writesMappedColumn)
        {
            throw new InvalidOperationException(
                $"table '{tableName}' 的 FROM MODBUS 当前行或映射列不能通过普通 INSERT/UPDATE/IMPORT JSON 改写；"
                + "控制写必须使用 WRITE MODBUS ... PREVIEW/CONFIRM，采集写入由后台 runtime 完成。");
        }
    }

    /// <summary>
    /// 创建可能在后续版本连接外部设备或监听端口的 Modbus 定义时，强制要求当前数据库的 Admin 权限。
    /// </summary>
    private static void EnsureModbusAdministrationAllowed(
        SqlStatement statement,
        SqlExecutionOptions options)
    {
        if (options.CanAdminister)
            return;
        if (statement is not CreateModbusSourceStatement
            and not CreateModbusEndpointStatement
            and not CreateTableStatement { ModbusBinding: not null }
            and not WriteModbusStatement
            and not ShowModbusWriteAuditStatement)
        {
            return;
        }

        throw new InvalidOperationException("Modbus 基础设施定义、远端控制写和写审计需要当前数据库的 Admin 权限。");
    }

    // 轻事务缓冲关系表 DML，并把受限关系 DDL 转入私有 workspace；其它 schema、控制面
    // 和文件导入仍必须在进入执行分支前拒绝。
    private static void RejectUnsupportedStatementInActiveTransaction(
        SqlStatement statement,
        SqlTransactionContext? transaction)
    {
        if (transaction is null || transaction.IsCompleted)
            return;

        if (statement is CreateTableStatement { IsTemporary: true }
            or CreateTableAsStatement { IsTemporary: true }
            || IsTemporaryDropOrTruncate(statement))
            return;

        if (statement is ImportJsonStatement)
        {
            throw new NotSupportedException(
                "IMPORT JSON 不能在活动轻事务内执行；文件导入不会进入事务缓冲。请在事务外执行。");
        }

        if (statement is WriteModbusStatement)
        {
            throw new NotSupportedException(
                "WRITE MODBUS 不能在活动轻事务内执行；远端设备写入不属于本地关系表事务。请在事务外执行。");
        }

        if (statement is InsertGraphStatement or UpdateGraphStatement or DeleteGraphStatement)
        {
            throw new NotSupportedException(
                "Graph mutation 不能在活动轻事务内执行；Graph transaction 不会进入关系表事务缓冲。请在事务外执行。");
        }

        if (statement is RefreshMaterializedViewStatement)
        {
            throw new NotSupportedException(
                "REFRESH MATERIALIZED VIEW 不能在活动轻事务内执行；请在事务外执行。");
        }

        if (!IsDdlStatement(statement))
            return;

        if (SqlDdlTransactionStatement.IsSupported(statement))
            return;

        throw new NotSupportedException(
            "当前 DDL 不属于关系表 DDL 事务范围；请在 BEGIN 前或 COMMIT/ROLLBACK 后执行。");
    }

    private static bool IsDdlStatement(SqlStatement statement)
        => statement is
            CreateMeasurementStatement
            or CreateSequenceStatement
            or DropSequenceStatement
            or CreateGraphStatement
            or CreatePropertyGraphStatement
            or CreateModbusSourceStatement
            or CreateModbusEndpointStatement
            or CreateTableStatement
            or CreateTableAsStatement
            or CreateDocumentCollectionStatement
            or CreateViewStatement
            or CreateMaterializedViewStatement
            or CreateProcedureStatement
            or CreateTriggerStatement
            or AlterTriggerStatement
            or CreateTableIndexStatement
            or CreateDocumentIndexStatement
            or CreateDocumentPathIndexStatement
            or CreateTableJsonPathIndexStatement
            or CreateFullTextIndexStatement
            or CreateDocumentVectorIndexStatement
            or CommentOnTableStatement
            or AlterTableAddColumnStatement
            or AlterTableAlterPrimaryKeyStatement
            or AlterTableAutoIncrementStatement
            or AlterTableAlterColumnStatement
            or AlterTableAddForeignKeyStatement
            or AlterTableAddCheckConstraintStatement
            or AlterTableDropColumnStatement
            or AlterTableDropConstraintStatement
            or AlterTableRenameColumnStatement
            or AlterTableRenameTableStatement
            or AlterDocumentCollectionSetValidatorStatement
            or AlterDocumentCollectionDropValidatorStatement
            or DropMeasurementStatement
            or DropGraphStatement
            or DropPropertyGraphStatement
            or DropTableStatement
            or DropDocumentCollectionStatement
            or DropViewStatement
            or DropMaterializedViewStatement
            or RefreshMaterializedViewStatement
            or DropProcedureStatement
            or DropTriggerStatement
            or DropTableIndexStatement
            or DropDocumentPathIndexStatement
            or DropFullTextIndexStatement
            or DropDocumentVectorIndexStatement
            or TruncateTableStatement
            or CreateUserStatement
            or AlterUserPasswordStatement
            or DropUserStatement
            or GrantStatement
            or RevokeStatement
            or CreateDatabaseStatement
            or DropDatabaseStatement
            or IssueTokenStatement
            or RevokeTokenStatement;

    private static RowsAffectedExecutionResult RollbackTransaction(Tsdb tsdb, SqlTransactionContext? transaction)
    {
        if (transaction is null)
            throw new InvalidOperationException("ROLLBACK 前没有活动轻事务。");
        transaction.ThrowIfCompleted();
        transaction.RollbackDdlWorkspace();
        transaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: false,
            SonnetDB.Exceptions.RoutineErrorCodes.RolledBack);
        transaction.MarkCompleted();
        return new RowsAffectedExecutionResult("*", 0, "rollback");
    }

    private static RowsAffectedExecutionResult ExecuteSavepoint(
        SqlTransactionContext transaction,
        SavepointStatement statement)
    {
        transaction.CreateNamedSavepoint(statement.Name, statement.NameIsQuoted);
        return new RowsAffectedExecutionResult(statement.Name, 0, "savepoint");
    }

    private static RowsAffectedExecutionResult ExecuteRollbackToSavepoint(
        Tsdb tsdb,
        SqlTransactionContext transaction,
        RollbackToSavepointStatement statement)
    {
        transaction.RollbackToNamedSavepoint(
            statement.Name,
            statement.NameIsQuoted,
            tsdb.Routines.Diagnostics);
        return new RowsAffectedExecutionResult(statement.Name, 0, "rollback_to_savepoint");
    }

    private static RowsAffectedExecutionResult ExecuteReleaseSavepoint(
        SqlTransactionContext transaction,
        ReleaseSavepointStatement statement)
    {
        transaction.ReleaseNamedSavepoint(statement.Name, statement.NameIsQuoted);
        return new RowsAffectedExecutionResult(statement.Name, 0, "release_savepoint");
    }

    private static object ExecuteCreateIndex(Tsdb tsdb, CreateTableIndexStatement statement)
    {
        if (statement.Online)
        {
            // 在线构建不允许落入文档索引路径，避免把不可增量维护的索引误标成已完成。
            if (statement.IsUnique || statement.DocumentOptions is not null
                || statement.Columns.Any(static column => column.StartsWith('$'))
                || tsdb.Documents.Catalog.TryGet(statement.TableName) is not null)
            {
                throw new NotSupportedException(
                    "ONLINE 目前仅支持普通非唯一关系表索引，不支持 document、UNIQUE、JSON path、SPARSE、TTL 或 partial 选项。");
            }

            return TableSqlExecutor.ExecuteCreateIndexOnline(tsdb, statement);
        }

        if (tsdb.Documents.Catalog.TryGet(statement.TableName) is not null
            || statement.Columns.Any(static c => c.StartsWith('$')))
        {
            if (statement.Descending.Any(static direction => direction) || statement.IncludedColumns.Count != 0)
                throw new NotSupportedException("文档索引不支持 DESC 或 INCLUDE 选项。");
            return DocumentSqlExecutor.ExecuteCreateIndex(
                tsdb,
                new CreateDocumentIndexStatement(
                    statement.IndexName,
                    statement.TableName,
                    statement.Columns,
                    statement.IsUnique,
                    statement.DocumentOptions?.IsSparse ?? false,
                    statement.DocumentOptions?.TtlSeconds,
                    statement.DocumentOptions?.PartialFilter,
                    statement.IfNotExists));
        }

        return TableSqlExecutor.ExecuteCreateIndex(tsdb, statement);
    }

    private static ViewDefinition ExecuteCreateView(Tsdb tsdb, CreateViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        if (tsdb.Views.Catalog.Resolve(statement.Name, statement.NameIsQuoted) is { } matchingView)
        {
            if (statement.IfNotExists)
                return matchingView;
            throw new InvalidOperationException($"view '{statement.Name}' 已存在。");
        }
        SqlSourceNameResolver.EnsureAvailable(tsdb, statement.Name);

        if (tsdb.Tables.Catalog.TryGet(statement.Name) is not null
            || tsdb.Measurements.Contains(statement.Name)
            || tsdb.Documents.Catalog.TryGet(statement.Name) is not null
            || tsdb.Graphs.Catalog.TryGet(statement.Name) is not null
            || tsdb.Graphs.PropertyGraphs.TryGet(statement.Name) is not null
            || tsdb.MaterializedViews.Catalog.TryGet(statement.Name) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 view '{statement.Name}'：同名基础对象已存在。");
        }

        if (tsdb.Views.Catalog.TryGet(statement.Name) is { } existing)
        {
            if (statement.IfNotExists)
                return existing;
            throw new InvalidOperationException($"view '{statement.Name}' 已存在。");
        }

        var definition = ViewDefinition.Create(
            statement.Name,
            statement.DefinitionSql,
            statement.Query);
        var analysis = ViewDependencyCollector.Analyze(BindSelectNames(tsdb, statement.Query));
        ValidateViewDependencies(
            tsdb,
            definition.Name,
            analysis.Dependencies,
            analysis.GraphDependencies,
            "view");

        tsdb.Views.Create(definition);
        return definition;
    }

    private static MaterializedViewDefinition ExecuteCreateMaterializedView(
        Tsdb tsdb,
        CreateMaterializedViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        if (tsdb.MaterializedViews.Catalog.Resolve(statement.Name, statement.NameIsQuoted) is { } matchingView)
        {
            if (statement.IfNotExists)
                return matchingView;
            throw new InvalidOperationException($"materialized view '{statement.Name}' 已存在。");
        }
        SqlSourceNameResolver.EnsureAvailable(tsdb, statement.Name);

        if (tsdb.Tables.Catalog.TryGet(statement.Name) is not null
            || tsdb.Measurements.Contains(statement.Name)
            || tsdb.Documents.Catalog.TryGet(statement.Name) is not null
            || tsdb.Graphs.Catalog.TryGet(statement.Name) is not null
            || tsdb.Graphs.PropertyGraphs.TryGet(statement.Name) is not null
            || tsdb.Views.Catalog.TryGet(statement.Name) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 materialized view '{statement.Name}'：同名基础对象或 view 已存在。");
        }

        if (tsdb.MaterializedViews.Catalog.TryGet(statement.Name) is { } existing)
        {
            if (statement.IfNotExists)
                return existing;
            throw new InvalidOperationException($"materialized view '{statement.Name}' 已存在。");
        }

        ValidateMaterializedViewColumnList(statement);
        var definition = MaterializedViewDefinition.Create(
            statement.Name,
            statement.DefinitionSql,
            statement.Query,
            statement.ColumnNames,
            statement.CreateDataMode);
        var analysis = ViewDependencyCollector.Analyze(BindSelectNames(tsdb, statement.Query));
        ValidateViewDependencies(
            tsdb,
            definition.Name,
            analysis.Dependencies,
            analysis.GraphDependencies,
            "materialized view");

        bool created = false;
        try
        {
            tsdb.MaterializedViews.Create(definition);
            created = true;
            if (statement.CreateDataMode == MaterializedViewCreateDataMode.WithData)
            {
                tsdb.MaterializedViews.Refresh(
                    definition.Name,
                    () => ExecuteSelect(tsdb, definition.Query));
                return tsdb.MaterializedViews.Catalog.TryGet(definition.Name) ?? definition;
            }
            return definition;
        }
        catch (Exception createException)
        {
            if (!created)
                throw;
            try
            {
                tsdb.MaterializedViews.Drop(definition.Name);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(
                    $"materialized view '{definition.Name}' 创建失败，且失败定义无法清理。",
                    createException,
                    cleanupException);
            }
            throw;
        }
    }

    private static void ValidateMaterializedViewColumnList(CreateMaterializedViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.ColumnNames.Count == 0)
            return;

        SelectStatement query = statement.Query;
        if (query.SetOperations.Count != 0
            || query.Unions is { Count: > 0 }
            || query.Projections.Any(static projection => projection.Expression is StarExpression))
        {
            return;
        }

        if (query.Projections.Count != statement.ColumnNames.Count)
        {
            throw new InvalidOperationException(
                $"materialized view '{statement.Name}' 的列定义列表包含 {statement.ColumnNames.Count} 列，但 SELECT 输出 {query.Projections.Count} 列。");
        }
    }

    private static RowsAffectedExecutionResult ExecuteRefreshMaterializedView(
        Tsdb tsdb,
        RefreshMaterializedViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        if (SqlTransactionContext.Current is not null)
            throw new NotSupportedException("REFRESH MATERIALIZED VIEW 不能在活动轻事务内执行。");
        var definition = tsdb.MaterializedViews.Catalog.Resolve(statement.Name, statement.NameIsQuoted)
            ?? throw new InvalidOperationException($"materialized view '{statement.Name}' 不存在。");
        var result = tsdb.MaterializedViews.Refresh(
            definition.Name,
            () => ExecuteSelect(tsdb, definition.Query));
        return new RowsAffectedExecutionResult(definition.Name, result.Rows.Count, "refresh_materialized_view");
    }

    private static RowsAffectedExecutionResult ExecuteDropView(Tsdb tsdb, DropViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        statement = statement with
        {
            Name = tsdb.Views.Catalog.Resolve(statement.Name, statement.NameIsQuoted)?.Name ?? statement.Name,
        };

        var viewDependents = FindViewDependents(tsdb, statement.Name, excludeSelf: true);
        var materializedDependents = FindMaterializedViewDependents(tsdb, statement.Name);
        if (viewDependents.Count != 0 || materializedDependents.Count != 0)
        {
            string dependents = FormatDependentNames(viewDependents, materializedDependents);
            throw new InvalidOperationException(
                $"无法删除 view '{statement.Name}'：view/materialized view '{dependents}' 仍依赖它。");
        }

        bool removed = tsdb.Views.Drop(statement.Name);
        if (!removed && !statement.IfExists)
            throw new InvalidOperationException($"view '{statement.Name}' 不存在。");
        return new RowsAffectedExecutionResult(statement.Name, removed ? 1 : 0, "drop_view");
    }

    private static RowsAffectedExecutionResult ExecuteDropMaterializedView(
        Tsdb tsdb,
        DropMaterializedViewStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        statement = statement with
        {
            Name = tsdb.MaterializedViews.Catalog.Resolve(statement.Name, statement.NameIsQuoted)?.Name ?? statement.Name,
        };

        var viewDependents = FindViewDependents(tsdb, statement.Name);
        var materializedDependents = FindMaterializedViewDependents(tsdb, statement.Name, excludeSelf: true);
        if (viewDependents.Count != 0 || materializedDependents.Count != 0)
        {
            string dependents = FormatDependentNames(viewDependents, materializedDependents);
            throw new InvalidOperationException(
                $"无法删除 materialized view '{statement.Name}'：view/materialized view '{dependents}' 仍依赖它。");
        }

        bool removed = tsdb.MaterializedViews.Drop(statement.Name);
        if (!removed && !statement.IfExists)
            throw new InvalidOperationException($"materialized view '{statement.Name}' 不存在。");
        return new RowsAffectedExecutionResult(
            statement.Name,
            removed ? 1 : 0,
            "drop_materialized_view");
    }

    internal static IReadOnlyList<ViewDefinition> FindViewDependents(
        Tsdb tsdb, string objectName, bool excludeSelf = false)
        => tsdb.Views.Catalog.Snapshot()
            .Where(definition => (!excludeSelf || !string.Equals(definition.Name, objectName, StringComparison.Ordinal))
                && HasViewDependency(definition.Query, objectName))
            .ToArray();

    internal static IReadOnlyList<MaterializedViewDefinition> FindMaterializedViewDependents(
        Tsdb tsdb, string objectName, bool excludeSelf = false)
        => tsdb.MaterializedViews.Catalog.Snapshot()
            .Where(definition => (!excludeSelf || !string.Equals(definition.Name, objectName, StringComparison.Ordinal))
                && HasViewDependency(definition.Query, objectName))
            .ToArray();

    private static bool HasViewDependency(SelectStatement query, string objectName)
        => ViewDependencyCollector.Analyze(query, (name, quoted) => string.Equals(
                name, objectName, quoted ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
            ? objectName
            : name)
            .Dependencies.Contains(objectName, StringComparer.Ordinal);

    private static void ValidateViewDependencies(
        Tsdb tsdb,
        string name,
        IReadOnlyList<string> dependencies,
        IReadOnlyList<string> graphDependencies,
        string objectType)
    {
        var graphNames = new HashSet<string>(graphDependencies, StringComparer.Ordinal);
        foreach (string dependency in dependencies)
        {
            if (tsdb.Tables.Catalog.TryGet(dependency) is { } table && SqlTemporaryTableIdentity.TryGet(table, out _))
                throw new NotSupportedException("持久视图与物化视图不能依赖连接临时表。");
            if (string.Equals(dependency, name, StringComparison.Ordinal))
                throw new InvalidOperationException($"{objectType} '{name}' 不能直接或间接引用自身。");
            bool exists = graphNames.Contains(dependency)
                ? IsKnownGraphSource(tsdb, dependency)
                : IsKnownViewSource(tsdb, dependency);
            if (!exists)
            {
                throw new InvalidOperationException(
                    $"{objectType} '{name}' 引用了不存在的数据源 '{dependency}'。");
            }
        }
    }

    internal static bool IsKnownViewSource(Tsdb tsdb, string name)
    {
        if (name.StartsWith("information_schema.", StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals("information_schema.tables", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.columns", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.table_constraints", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.indexes", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.foreign_keys", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.views", StringComparison.OrdinalIgnoreCase)
                || name.Equals("information_schema.materialized_views", StringComparison.OrdinalIgnoreCase);
        }

        return tsdb.Tables.Catalog.TryGet(name) is not null
            || tsdb.Measurements.Contains(name)
            || tsdb.Documents.Catalog.TryGet(name) is not null
            || tsdb.Views.Catalog.TryGet(name) is not null
            || tsdb.MaterializedViews.Catalog.TryGet(name) is not null;
    }

    internal static bool IsKnownGraphSource(Tsdb tsdb, string name)
        => tsdb.Graphs.Catalog.TryGet(name) is not null
            || tsdb.Graphs.PropertyGraphs.TryGet(name) is not null;

    internal static void EnsureNameDoesNotBelongToView(
        Tsdb tsdb,
        string objectName,
        string objectType)
    {
        SqlSourceNameResolver.EnsureAvailable(tsdb, objectName, objectType switch
        {
            "table" => SqlSourceKind.Table,
            "measurement" => SqlSourceKind.Measurement,
            _ => null,
        });
        if (tsdb.Views.Catalog.TryGet(objectName) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 {objectType} '{objectName}'：同名 view 已存在。");
        }
        if (tsdb.MaterializedViews.Catalog.TryGet(objectName) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 {objectType} '{objectName}'：同名 materialized view 已存在。");
        }
        if (tsdb.Graphs.Catalog.TryGet(objectName) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 {objectType} '{objectName}'：同名 graph 已存在。");
        }
        if (tsdb.Graphs.PropertyGraphs.TryGet(objectName) is not null)
        {
            throw new InvalidOperationException(
                $"无法创建 {objectType} '{objectName}'：同名 property graph 已存在。");
        }
    }

    internal static void EnsureNoViewDependents(
        Tsdb tsdb,
        string objectName,
        string operation)
    {
        SqlRoutineRuntime.EnsureNoDependents(tsdb, objectName, operation);
        var viewDependents = FindViewDependents(tsdb, objectName);
        var materializedDependents = FindMaterializedViewDependents(tsdb, objectName);
        if (viewDependents.Count == 0 && materializedDependents.Count == 0)
            return;

        string dependents = FormatDependentNames(viewDependents, materializedDependents);
        throw new InvalidOperationException(
            $"无法执行 {operation}：view/materialized view "
            + $"'{dependents}' 依赖对象 '{objectName}'。");
    }

    private static string FormatDependentNames(
        IReadOnlyList<ViewDefinition> viewDependents,
        IReadOnlyList<MaterializedViewDefinition> materializedDependents)
        => string.Join(
            "', '",
            viewDependents.Select(static view => view.Name)
                .Concat(materializedDependents.Select(static view => view.Name))
                .OrderBy(static name => name, StringComparer.Ordinal));

    private static SelectExecutionResult ExecuteExplain(Tsdb tsdb, string? databaseName, ExplainStatement statement)
    {
        statement = statement with { Statement = BindNames(tsdb, statement.Statement) };
        if (statement.Statement is SelectStatement select && GraphSqlExecutor.IsGraphSelect(select))
            return select.GraphTable is null
                ? statement.Analyze
                    ? throw new NotSupportedException("EXPLAIN ANALYZE 当前仅支持 GRAPH_TABLE 查询。")
                    : GraphSqlExecutor.ExplainSelect(select)
                : statement.Analyze
                    ? GraphTableSqlExecutor.ExplainAnalyze(tsdb, select)
                    : GraphTableSqlExecutor.Explain(tsdb, select);
        if (statement.Analyze)
        {
            if (statement.Statement is not SelectStatement analyzedSelect)
                throw new NotSupportedException("EXPLAIN ANALYZE 当前仅支持 SELECT 与 GRAPH_TABLE 查询。");

            SqlExplainExecutionResult estimated = SqlExplainPlanner.Explain(
                databaseName,
                tsdb,
                analyzedSelect);
            // Server REST/Frame 调用可能已在根选项中提供诊断收集器；复用它，
            // 使 EXPLAIN ANALYZE 的真实行数、耗时和回退原因进入同一慢查询快照。
            SqlExecutionMetrics metrics = RoutineExecutionContext.Current?.Options.Metrics
                ?? new SqlExecutionMetrics();
            SelectExecutionResult actual;
            SqlExecutionMetricsSnapshot snapshot;
            using (SqlExecutionTelemetry.Enter(metrics))
            {
                actual = ExecuteSelect(tsdb, analyzedSelect);
                snapshot = metrics.Complete();
            }

            estimated = estimated with
            {
                AccessPath = estimated.AccessPath,
                ActualAccessPath = snapshot.AccessPath,
                ActualIndexName = snapshot.IndexName,
                ActualFallbackReason = snapshot.FallbackReason,
                ActualRows = actual.Rows.Count,
                ActualCandidateRows = snapshot.CandidateRows,
                ActualExaminedRows = snapshot.ExaminedRows,
                ActualRowsRemoved = Math.Max(0, snapshot.ExaminedRows - actual.Rows.Count),
                ActualLoops = 1,
                ActualExecutionMilliseconds = snapshot.ExecutionElapsedMs,
                ActualAllocatedBytes = snapshot.AllocatedBytes,
                ActualLockWaitMilliseconds = snapshot.TableLockWaitMs + snapshot.KvLockWaitMs,
                ActualWalFsyncCount = snapshot.WalFsyncCount,
                ActualSpillCount = snapshot.SpillCount,
                ActualPeakMemoryBytes = snapshot.PeakMemoryBytes,
                ActualSpillBytes = snapshot.SpillBytes,
            };
            return RetainExplainResult(estimated);
        }
        if (statement.Statement is DescribePropertyGraphStatement describePropertyGraph)
            return GraphSqlExecutor.ExplainPropertyGraph(tsdb, describePropertyGraph.Name);
        if (statement.Statement is ShowPropertyGraphsStatement)
            return GraphSqlExecutor.ExplainShowPropertyGraphs(tsdb);
        var explain = SqlExplainPlanner.Explain(databaseName, tsdb, statement.Statement);
        return RetainExplainResult(explain);
    }

    private static SelectExecutionResult RetainExplainResult(SqlExplainExecutionResult explain)
    {
        SelectExecutionResult result = SqlExplainPlanner.ToSelectExecutionResult(explain);
        foreach (IReadOnlyList<object?> row in result.Rows)
            SqlRowRetentionBudget.RetainForExecution(row);
        return result;
    }

    private static SelectExecutionResult ShowMeasurements(Tsdb tsdb)
    {
        var snapshot = tsdb.Measurements.Snapshot();
        var rows = new List<IReadOnlyList<object?>>(snapshot.Count);
        foreach (var schema in snapshot)
            rows.Add(new object?[] { schema.Name });
        return new SelectExecutionResult(_nameColumns, rows);
    }

    private static SelectExecutionResult ShowViews(Tsdb tsdb)
    {
        var snapshot = tsdb.Views.Catalog.Snapshot();
        var rows = new List<IReadOnlyList<object?>>(snapshot.Count);
        foreach (var definition in snapshot)
        {
            rows.Add(new object?[]
            {
                definition.Name,
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
            });
        }
        return new SelectExecutionResult(_showViewColumns, rows);
    }

    private static SelectExecutionResult DescribeView(Tsdb tsdb, string name)
    {
        var definition = tsdb.Views.Catalog.TryGet(name)
            ?? throw new InvalidOperationException($"view '{name}' 不存在。");
        var rows = new List<IReadOnlyList<object?>>(1)
        {
            new object?[]
            {
                definition.Name,
                definition.DefinitionSql,
                string.Join(",", definition.Dependencies),
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
            },
        };
        return new SelectExecutionResult(_describeViewColumns, rows);
    }

    private static SelectExecutionResult ShowMaterializedViews(Tsdb tsdb)
    {
        var rows = tsdb.MaterializedViews.Catalog.Snapshot()
            .Select(static definition => (IReadOnlyList<object?>)new object?[]
            {
                definition.Name,
                FormatMaterializedViewStatus(definition.Status),
                definition.DefinitionVersion,
                definition.ActiveGeneration,
                definition.RowCount,
                OptionalUtcDateTime(definition.LastSuccessfulRefreshAtUtcTicks),
                definition.LastError,
            })
            .ToArray();
        return new SelectExecutionResult(_showMaterializedViewColumns, rows);
    }

    private static SelectExecutionResult ShowProcedures(Tsdb tsdb)
    {
        var rows = tsdb.Routines.ListProcedures()
            .Select(definition => (IReadOnlyList<object?>)new object?[]
            {
                definition.Name,
                FormatProcedureParameters(definition.Parameters),
                definition.Language,
                SqlRoutineRuntime.RequiresWrite(tsdb, definition),
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
            })
            .ToArray();
        return new SelectExecutionResult(_showProcedureColumns, rows);
    }

    private static SelectExecutionResult DescribeProcedure(Tsdb tsdb, string name)
    {
        var definition = tsdb.Routines.TryGetProcedure(name)
            ?? throw new SonnetDB.Exceptions.RoutineExecutionException(
                SonnetDB.Exceptions.RoutineErrorCodes.ProcedureNotFound,
                $"procedure '{name}' 不存在。");
        IReadOnlyList<IReadOnlyList<object?>> rows =
        [
            new object?[]
            {
                definition.Name,
                FormatProcedureParameters(definition.Parameters),
                definition.Language,
                definition.BodySql,
                string.Join(",", definition.ObjectDependencies),
                string.Join(",", definition.ProcedureDependencies),
                SqlRoutineRuntime.RequiresWrite(tsdb, definition),
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
            },
        ];
        return new SelectExecutionResult(_describeProcedureColumns, rows);
    }

    private static SelectExecutionResult ShowTriggers(Tsdb tsdb, string? tableName)
    {
        var rows = tsdb.Routines.ListTriggers(tableName)
            .Select(static definition => (IReadOnlyList<object?>)new object?[]
            {
                definition.Name,
                definition.TableName,
                definition.Event.ToString().ToLowerInvariant(),
                definition.WhenSql,
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
                definition.Enabled,
                definition.ExecutionOrder,
                definition.Timing.ToString().ToLowerInvariant(), definition.Level.ToString().ToLowerInvariant(),
                definition.OldTableName, definition.NewTableName, definition.IsConstraint, definition.InitiallyDeferred,
            })
            .ToArray();
        return new SelectExecutionResult(_showTriggerColumns, rows);
    }

    private static SelectExecutionResult ShowRoutineDiagnostics(Tsdb tsdb, ShowRoutineDiagnosticsStatement statement)
    {
        var records = tsdb.Routines.Diagnostics.SnapshotAudit(statement.Kind, statement.Name);
        if (statement.Statistics)
        {
            double[] elapsed = records.Select(static record => record.ElapsedMilliseconds).Order().ToArray();
            return new SelectExecutionResult(
                ["retained_samples", "pending", "succeeded", "failed", "rolled_back", "p50_ms", "p95_ms", "p99_ms"],
                [new object?[] { records.Count, records.Count(static record => record.Outcome == "pending"),
                    records.Count(static record => record.Succeeded),
                    records.Count(static record => record.Outcome is "failed" or "unknown"),
                    records.Count(static record => record.Outcome == "rolled_back"), Percentile(0.5), Percentile(0.95), Percentile(0.99) }]);

            double? Percentile(double quantile) => elapsed.Length == 0 ? null
                : elapsed[Math.Clamp((int)Math.Ceiling(quantile * elapsed.Length) - 1, 0, elapsed.Length - 1)];
        }
        return new SelectExecutionResult(
            ["sequence", "kind", "name", "caller", "call_chain", "started_utc", "elapsed_ms", "succeeded",
             "outcome", "error_code", "statements", "result_rows"],
            records.Select(static record => (IReadOnlyList<object?>)new object?[]
                { record.Sequence, record.Kind, record.Name, record.Caller, record.CallChain, record.StartedUtc.UtcDateTime,
                    record.ElapsedMilliseconds, record.Succeeded, record.Outcome, record.ErrorCode,
                    record.StatementsExecuted, record.ResultRows }).ToArray());
    }

    private static SelectExecutionResult DescribeTrigger(Tsdb tsdb, string name)
    {
        var definition = tsdb.Routines.TryGetTrigger(name)
            ?? throw new SonnetDB.Exceptions.RoutineExecutionException(
                SonnetDB.Exceptions.RoutineErrorCodes.TriggerNotFound,
                $"trigger '{name}' 不存在。");
        IReadOnlyList<IReadOnlyList<object?>> rows =
        [
            new object?[]
            {
                definition.Name,
                definition.TableName,
                definition.Event.ToString().ToLowerInvariant(),
                definition.WhenSql,
                definition.Language,
                definition.BodySql,
                string.Join(",", definition.ObjectDependencies),
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
                definition.Enabled,
                definition.ExecutionOrder,
                definition.Timing.ToString().ToLowerInvariant(), definition.Level.ToString().ToLowerInvariant(),
                definition.OldTableName, definition.NewTableName, definition.IsConstraint, definition.InitiallyDeferred,
            },
        ];
        return new SelectExecutionResult(_describeTriggerColumns, rows);
    }

    private static string FormatProcedureParameters(IReadOnlyList<SqlProcedureParameter> parameters)
        => string.Join(", ", parameters.Select(static parameter =>
            $"{parameter.Direction switch
            {
                SqlProcedureParameterDirection.Input => "IN",
                SqlProcedureParameterDirection.Output => "OUT",
                SqlProcedureParameterDirection.InputOutput => "INOUT",
                _ => throw new ArgumentOutOfRangeException(nameof(parameter.Direction)),
            }} {parameter.Name} {parameter.DataType switch
            {
                SqlProcedureParameterType.Int64 => "INT",
                SqlProcedureParameterType.Float64 => "FLOAT",
                SqlProcedureParameterType.Boolean => "BOOL",
                SqlProcedureParameterType.String => "STRING",
                _ => throw new ArgumentOutOfRangeException(nameof(parameter.DataType)),
            }}"));

    private static SelectExecutionResult DescribeMaterializedView(Tsdb tsdb, string name)
    {
        var definition = tsdb.MaterializedViews.Catalog.TryGet(name)
            ?? throw new InvalidOperationException($"materialized view '{name}' 不存在。");
        IReadOnlyList<IReadOnlyList<object?>> rows =
        [
            new object?[]
            {
                definition.Name,
                definition.DefinitionSql,
                string.Join(",", definition.Dependencies),
                definition.DefinitionVersion,
                FormatMaterializedViewStatus(definition.Status),
                definition.ActiveGeneration,
                definition.RowCount,
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
                OptionalUtcDateTime(definition.LastRefreshAtUtcTicks),
                OptionalUtcDateTime(definition.LastSuccessfulRefreshAtUtcTicks),
                definition.LastError,
            },
        ];
        return new SelectExecutionResult(_describeMaterializedViewColumns, rows);
    }

    private static string FormatMaterializedViewStatus(MaterializedViewRefreshStatus status)
        => status.ToString().ToLowerInvariant();

    private static DateTime? OptionalUtcDateTime(long ticks)
        => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);

    private static SelectExecutionResult DescribeMeasurement(Tsdb tsdb, string name)
    {
        var schema = tsdb.Measurements.TryGet(name)
            ?? throw new InvalidOperationException($"measurement '{name}' 不存在。");
        var rows = new List<IReadOnlyList<object?>>(schema.Columns.Count);
        foreach (var col in schema.Columns)
        {
            rows.Add(new object?[]
            {
                col.Name,
                col.Role == MeasurementColumnRole.Tag ? "tag" : "field",
                FormatColumnDataType(col),
            });
        }
        return new SelectExecutionResult(
            _describeMeasurementColumns,
            rows);
    }

    private static string FormatFieldType(FieldType type) => type switch
    {
        FieldType.Float64 => "float64",
        FieldType.Int64 => "int64",
        FieldType.Boolean => "boolean",
        FieldType.String => "string",
        FieldType.Vector => "vector",
        FieldType.GeoPoint => "geopoint",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static string FormatColumnDataType(MeasurementColumn col)
    {
        if (col.DataType == FieldType.Vector && col.VectorDimension is int dim)
            return $"vector({dim})";
        return FormatFieldType(col.DataType);
    }

    private static object ShowUsers(IControlPlane cp)
    {
        var users = cp.ListUsers();
        var rows = new List<IReadOnlyList<object?>>(users.Count);
        foreach (var u in users)
        {
            rows.Add(new object?[] { u.Name, u.IsSuperuser, u.CreatedUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture), (long)u.TokenCount });
        }
        return new SelectExecutionResult(
            _userColumns,
            rows);
    }

    private static object ShowGrants(IControlPlane cp, string? userName)
    {
        var grants = cp.ListGrants(userName);
        var rows = new List<IReadOnlyList<object?>>(grants.Count);
        foreach (var g in grants)
        {
            rows.Add(new object?[] { g.UserName, g.Database, g.Permission.ToString() });
        }
        return new SelectExecutionResult(
            _grantColumns,
            rows);
    }

    private static object ShowDatabases(IControlPlane cp)
    {
        var dbs = cp.ListDatabases();
        var rows = new List<IReadOnlyList<object?>>(dbs.Count);
        foreach (var d in dbs)
        {
            rows.Add(new object?[] { d });
        }
        return new SelectExecutionResult(_nameColumns, rows);
    }

    private static object ShowTokens(IControlPlane cp, string? userName)
    {
        var tokens = cp.ListTokens(userName);
        var rows = new List<IReadOnlyList<object?>>(tokens.Count);
        foreach (var t in tokens)
        {
            rows.Add(new object?[]
            {
                t.TokenId,
                t.UserName,
                t.CreatedUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                t.LastUsedUtc?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            });
        }
        return new SelectExecutionResult(
            _tokenColumns,
            rows);
    }

    private static object IssueToken(IControlPlane cp, string userName)
    {
        var (tokenId, plain) = cp.IssueToken(userName);
        var rows = new List<IReadOnlyList<object?>>(1)
        {
            new object?[] { tokenId, plain },
        };
        return new SelectExecutionResult(_issuedTokenColumns, rows);
    }

    private static object ExecuteControlPlane(IControlPlane? controlPlane, Func<IControlPlane, object> action)
    {
        if (controlPlane is null)
            throw new NotSupportedException("控制面 DDL（CREATE USER / GRANT / CREATE DATABASE 等）仅在服务端模式可用。");
        return action(controlPlane);
    }

    /// <summary>
    /// 仅执行控制面 SQL（不依赖任何具体 <see cref="Tsdb"/> 实例）。
    /// 适用于服务端 <c>POST /v1/sql</c> 端点：admin 通过该端点跑 CREATE USER / GRANT /
    /// CREATE DATABASE / SHOW USERS 等管理类语句。
    /// </summary>
    /// <param name="statement">已解析的 SQL 语句 AST，必须为控制面语句。</param>
    /// <param name="controlPlane">控制面实现。</param>
    /// <returns>对 SHOW 语句返回 <see cref="SelectExecutionResult"/>，对其他语句返回受影响行数 1。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="NotSupportedException">语句不是控制面语句。</exception>
    public static object ExecuteControlPlaneStatement(SqlStatement statement, IControlPlane controlPlane)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(controlPlane);

        return statement switch
        {
            CreateUserStatement createUser => Run(() => { controlPlane.CreateUser(createUser.UserName, createUser.Password, createUser.IsSuperuser); return (object)1; }),
            AlterUserPasswordStatement alterUser => Run(() => { controlPlane.AlterUserPassword(alterUser.UserName, alterUser.NewPassword); return (object)1; }),
            DropUserStatement dropUser => Run(() => { controlPlane.DropUser(dropUser.UserName); return (object)1; }),
            GrantStatement grant => Run(() => { controlPlane.Grant(grant.UserName, grant.Database, grant.Permission); return (object)1; }),
            RevokeStatement revoke => Run(() => { controlPlane.Revoke(revoke.UserName, revoke.Database); return (object)1; }),
            CreateDatabaseStatement createDb => Run(() => { controlPlane.CreateDatabase(createDb.DatabaseName); return (object)1; }),
            DropDatabaseStatement dropDb => Run(() => { controlPlane.DropDatabase(dropDb.DatabaseName); return (object)1; }),
            ShowUsersStatement => ShowUsers(controlPlane),
            ShowGrantsStatement showGrants => ShowGrants(controlPlane, showGrants.UserName),
            ShowDatabasesStatement => ShowDatabases(controlPlane),
            ShowTokensStatement showTokens => ShowTokens(controlPlane, showTokens.UserName),
            IssueTokenStatement issueToken => IssueToken(controlPlane, issueToken.UserName),
            RevokeTokenStatement revokeToken => Run(() => { controlPlane.RevokeToken(revokeToken.TokenId); return (object)1; }),
            _ => throw new NotSupportedException(
                $"语句 '{statement.GetType().Name}' 不是控制面语句，请改走 /v1/db/{{db}}/sql。"),
        };

        static object Run(Func<object> action) => action();
    }

    /// <summary>
    /// 执行 <c>CREATE MEASUREMENT</c> 语句：把 AST 列定义映射到 catalog schema 并注册。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="statement">已解析的 CREATE MEASUREMENT 语句。</param>
    /// <returns>注册到 catalog 的 <see cref="MeasurementSchema"/>。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="InvalidOperationException">同名 measurement 已存在。</exception>
    public static MeasurementSchema ExecuteCreateMeasurement(
        Tsdb tsdb,
        CreateMeasurementStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = (CreateMeasurementStatement)MeasurementSqlNameBinder.Bind(tsdb, statement);

        if (statement.IfNotExists)
        {
            // 存在检查和首次发布必须处于同一 schema 锁内，避免并发启动时其中一个幂等 DDL 误报重复。
            return tsdb.GetOrCreateMeasurement(
                statement.Name,
                () => BuildMeasurementSchema(statement),
                quoted: statement.NameIsQuoted);
        }

        EnsureNameDoesNotBelongToView(tsdb, statement.Name, "measurement");
        return tsdb.CreateMeasurement(BuildMeasurementSchema(statement));
    }

    /// <summary>
    /// 执行 <c>DROP MEASUREMENT</c> 语句：删除 schema、series catalog 与对应时序数据。
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="statement">已解析的 DROP MEASUREMENT 语句。</param>
    /// <returns>受影响行数结果。</returns>
    public static RowsAffectedExecutionResult ExecuteDropMeasurement(
        Tsdb tsdb,
        DropMeasurementStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = (DropMeasurementStatement)MeasurementSqlNameBinder.Bind(tsdb, statement);

        EnsureNoViewDependents(tsdb, statement.Name, "DROP MEASUREMENT");

        bool removed = tsdb.DropMeasurement(statement.Name);
        if (!removed && !statement.IfExists)
            throw new InvalidOperationException($"measurement '{statement.Name}' 不存在。");

        return new RowsAffectedExecutionResult(statement.Name, removed ? 1 : 0, "drop_measurement");
    }

    private static void RejectUnsupportedDefaults(CreateMeasurementStatement statement)
    {
        foreach (var col in statement.Columns)
        {
            if (col.DefaultExpression is not null)
            {
                throw new NotSupportedException(
                    $"CREATE MEASUREMENT 列 '{col.Name}' 的 DEFAULT 子句暂不支持；" +
                    "SonnetDB 使用稀疏字段语义，请在 INSERT 时显式写入该 FIELD，或省略该字段让查询结果返回 NULL。");
            }
        }
    }

    /// <summary>
    /// 校验 CREATE MEASUREMENT 列定义并构造 catalog schema。
    /// </summary>
    /// <param name="statement">已解析的 measurement 定义。</param>
    /// <returns>尚未发布到数据库目录的 schema。</returns>
    private static MeasurementSchema BuildMeasurementSchema(CreateMeasurementStatement statement)
    {
        RejectUnsupportedDefaults(statement);

        var columns = new List<MeasurementColumn>(statement.Columns.Count);
        foreach (var col in statement.Columns)
        {
            columns.Add(new MeasurementColumn(
                col.Name,
                MapRole(col.Kind),
                MapType(col.DataType),
                col.VectorDimension,
                MapVectorIndex(col.VectorIndex)));
        }

        return MeasurementSchema.Create(statement.Name, columns);
    }

    private static MeasurementColumnRole MapRole(ColumnKind kind) => kind switch
    {
        ColumnKind.Tag => MeasurementColumnRole.Tag,
        ColumnKind.Field => MeasurementColumnRole.Field,
        _ => throw new NotSupportedException($"未知列角色 {kind}。"),
    };

    private static FieldType MapType(SqlDataType type) => type switch
    {
        SqlDataType.Float64 => FieldType.Float64,
        SqlDataType.Int64 => FieldType.Int64,
        SqlDataType.Boolean => FieldType.Boolean,
        SqlDataType.String => FieldType.String,
        SqlDataType.Vector => FieldType.Vector,
        SqlDataType.GeoPoint => FieldType.GeoPoint,
        SqlDataType.DateTime or SqlDataType.DateTime2 or SqlDataType.Blob or SqlDataType.Json => throw new NotSupportedException(
            $"CREATE MEASUREMENT 不支持数据类型 {type}；该类型仅用于关系表 CREATE TABLE。"),
        _ => throw new NotSupportedException($"未知数据类型 {type}。"),
    };

    private static VectorIndexDefinition? MapVectorIndex(VectorIndexSpec? vectorIndex)
        => vectorIndex switch
        {
            null => null,
            HnswVectorIndexSpec hnsw => VectorIndexDefinition.CreateHnsw(hnsw.M, hnsw.Ef, hnsw.Metric, hnsw.EfConstruction),
            IvfVectorIndexSpec ivf => VectorIndexDefinition.CreateIvfFlat(ivf.NList, ivf.NProbe, ivf.MaxIterations, ivf.Metric),
            IvfPqVectorIndexSpec ivfPq => VectorIndexDefinition.CreateIvfPq(ivfPq.NList, ivfPq.NProbe, ivfPq.MaxIterations, ivfPq.M, ivfPq.NBits, ivfPq.Metric),
            VamanaVectorIndexSpec vamana => VectorIndexDefinition.CreateVamana(vamana.MaxDegree, vamana.SearchListSize, vamana.Alpha, vamana.BeamWidth, vamana.Metric),
            _ => throw new NotSupportedException($"未知向量索引声明 {vectorIndex.GetType().Name}。"),
        };

    /// <summary>
    /// 执行 <c>INSERT INTO measurement (col, ...) VALUES (...) [, (...)]*</c> 语句。
    /// 校验规则：
    /// <list type="bullet">
    ///   <item>目标 measurement 可不存在；写入时会按数据自动创建或扩展 schema。</item>
    ///   <item>列列表中的每个名字可以是 schema 中已声明的列、新列，或保留伪列 <c>time</c>（时间戳，不区分大小写）。</item>
    ///   <item>同一 INSERT 列列表中不允许重复列名。</item>
    ///   <item>Tag 列必须传入字符串字面量；不允许 NULL；不允许保留字符。</item>
    ///   <item>Field 列值必须与列声明类型兼容；INT 字面量可隐式转换为 FLOAT，INT 列遇到 FLOAT 会提升为 FLOAT。</item>
    ///   <item>未知列默认按 FIELD 解释；需要 TAG 时在列名后显式写 TAG。</item>
    ///   <item>每行至少需要包含一个 Field 列值（与 <see cref="Point"/> 的约束一致）。</item>
    ///   <item><c>time</c> 列必须为非负整数字面量；缺省时使用当前 UTC 毫秒。</item>
    ///   <item>VALUES 字面量当前仅支持 NULL / Boolean / Integer / Float / String，不支持运算表达式。</item>
    /// </list>
    /// </summary>
    /// <param name="tsdb">目标数据库实例。</param>
    /// <param name="statement">已解析的 INSERT 语句。</param>
    /// <returns>包含写入行数的 <see cref="InsertExecutionResult"/>。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="InvalidOperationException">未提供任何 Field / 类型不兼容等校验失败时抛出。</exception>
    public static InsertExecutionResult ExecuteInsert(Tsdb tsdb, InsertStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        SqlExecutionOptions options = RoutineExecutionContext.Current?.Options ?? SqlExecutionOptions.Default;
        SqlSequenceRuntime.Validate(tsdb, statement, options);
        using var sequenceScope = SqlSequenceRuntime.Enter(tsdb, options);
        using var ragResourceScope = SqlRagResourceScope.Enter();
        return ExecuteBoundInsert(
            tsdb,
            databaseName: null,
            (InsertStatement)BindNames(tsdb, statement),
            controlPlane: null,
            transaction: null);
    }

    private static InsertExecutionResult ExecuteBoundInsert(
        Tsdb tsdb,
        string? databaseName,
        InsertStatement statement,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction,
        SqlMeasurementInsertTiming? insertTiming = null)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.ColumnRoleHints.Count != 0
            && statement.ColumnRoleHints.Count != statement.Columns.Count)
            throw new InvalidOperationException("INSERT 列角色提示数与列数不一致。");

        bool hasRoleHints = statement.ColumnRoleHints.Any(static role => role is not null);

        TableObjectName targetObjectName = statement.TargetQualifiedName?.ObjectName
            ?? new TableObjectName(statement.Measurement);
        if (statement.IsReplace && tsdb.Tables.Catalog.TryGet(targetObjectName) is null)
            throw new NotSupportedException("REPLACE 仅支持已有关系表。");

        var documentSchema = tsdb.Documents.Catalog.TryGet(statement.Measurement);
        if (documentSchema is not null)
        {
            if (hasRoleHints)
                throw new InvalidOperationException("INSERT 的 TAG / FIELD 列角色提示仅适用于 measurement。");
            if (statement.Query is not null)
                throw new NotSupportedException("INSERT SELECT 当前仅支持关系表。");
            if (statement.ReturningColumns.Count != 0)
                throw new NotSupportedException("INSERT ... RETURNING 当前仅支持关系表。");
            if (transaction is not null)
                throw new NotSupportedException("轻事务当前不支持文档集合写入。");
            return DocumentSqlExecutor.ExecuteInsert(tsdb, statement, documentSchema);
        }

        var tableSchema = tsdb.Tables.Catalog.TryGet(targetObjectName);
        if (tableSchema is not null)
        {
            if (hasRoleHints)
                throw new InvalidOperationException("INSERT 的 TAG / FIELD 列角色提示仅适用于 measurement。");
            if (statement.IsReplace)
                return SqlReplaceExecutor.Execute(tsdb, databaseName, statement, tableSchema, controlPlane, transaction);
            return ExecuteTableInsertWithTriggers(
                tsdb,
                databaseName,
                statement,
                tableSchema,
                controlPlane,
                transaction);
        }

        if (insertTiming is not null)
            insertTiming.IsMeasurement = true;

        if (statement.ReturningColumns.Count != 0)
            throw new NotSupportedException("INSERT ... RETURNING 当前仅支持关系表。");

        if (statement.Query is not null)
            throw new NotSupportedException("INSERT SELECT 当前仅支持关系表。");

        if (statement.IsDefaultValues
            || statement.Rows.Any(static row => row.Any(static value => value is DefaultValueExpression)))
        {
            throw new InvalidOperationException(
                "DEFAULT VALUES 和 VALUES(DEFAULT) 仅支持关系表；measurement 没有关系表列 DEFAULT。");
        }

        // measurement 写入直接落 WAL/MemTable，不进事务缓冲；轻事务 ROLLBACK 无法撤销它，
        // 因此在事务上下文内显式拒绝，避免"ROLLBACK 后数据仍在"的假回滚（与文档写入一致）。
        if (transaction is not null)
            throw new NotSupportedException("轻事务当前不支持 measurement（时序）写入，请在事务外执行 INSERT。");

        var schema = tsdb.Measurements.TryGet(statement.Measurement);

        // 解析列绑定：(timeColumnIndex, columnBindings[])
        int timeColumnIndex = -1;
        int fieldCount = 0;
        var bindings = new ColumnBinding[statement.Columns.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < statement.Columns.Count; i++)
        {
            var name = statement.Columns[i];
            bool quoted = i < statement.ColumnIsQuoted.Count && statement.ColumnIsQuoted[i];
            ColumnKind? roleHint = statement.ColumnRoleHints.Count == 0
                ? null
                : statement.ColumnRoleHints[i];
            if (!quoted && string.Equals(name, "time", StringComparison.Ordinal))
            {
                if (roleHint is not null)
                    throw new InvalidOperationException("INSERT 的 time 伪列不能指定 TAG / FIELD 提示。");
                if (timeColumnIndex >= 0)
                    throw new InvalidOperationException("INSERT 列列表中 'time' 出现多次。");
                timeColumnIndex = i;
                bindings[i] = ColumnBinding.Time;
                continue;
            }

            if (!seen.Add(name))
                throw new InvalidOperationException($"INSERT 列列表中列 '{name}' 重复。");

            var col = schema?.TryGetColumn(name);
            var inferredRole = roleHint switch
            {
                ColumnKind.Tag => MeasurementColumnRole.Tag,
                ColumnKind.Field or null => MeasurementColumnRole.Field,
                _ => throw new InvalidOperationException($"列 '{name}' 的角色提示无效。"),
            };
            if (col is not null && roleHint is not null && col.Role != inferredRole)
                throw new InvalidOperationException(
                    $"列 '{name}' 的 {roleHint} 提示与 measurement '{schema!.Name}' 的 {col.Role} schema 不一致。");
            bindings[i] = col is null
                ? ColumnBinding.Inferred(name, inferredRole)
                : ColumnBinding.Schema(col);
            if (bindings[i].Role == MeasurementColumnRole.Field)
                fieldCount++;
        }

        // 各行共享列绑定，按实际 FIELD 数预留，避免同一批内每行重复扩容。
        int fieldCapacity = Math.Min(fieldCount, Wal.AtomicPointWalCodec.MaxFields);
        int written = 0;
        foreach (var row in statement.Rows)
        {
            // row 长度由 parser 保证与 columns 等长
            long timestamp = timeColumnIndex < 0
                ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                : ExtractTimestamp(row[timeColumnIndex]);

            Dictionary<string, string>? tags = null;
            Dictionary<string, FieldValue>? fields = null;

            for (int i = 0; i < bindings.Length; i++)
            {
                if (i == timeColumnIndex)
                    continue;

                var binding = bindings[i];

                if (binding.Role == MeasurementColumnRole.Tag)
                {
                    var literal = AsLiteral(row[i], binding.Name);
                    if (literal.Kind == SqlLiteralKind.Null)
                        throw new InvalidOperationException(
                            $"Tag 列 '{binding.Name}' 不允许为 NULL。");
                    if (literal.Kind != SqlLiteralKind.String)
                        throw new InvalidOperationException(
                            $"Tag 列 '{binding.Name}' 必须是字符串字面量，实际为 {literal.Kind}。");
                    tags ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    tags[binding.Name] = literal.StringValue!;
                }
                else
                {
                    if (binding.Column?.DataType == FieldType.Vector)
                    {
                        if (row[i] is not VectorLiteralExpression vecExpr)
                            throw new InvalidOperationException(
                                $"Field 列 '{binding.Name}' 期望 VECTOR 字面量 [..]，实际为 {row[i].GetType().Name}。");
                        var value = ConvertVectorField(vecExpr, binding.Column);
                        fields ??= new Dictionary<string, FieldValue>(fieldCapacity, StringComparer.Ordinal);
                        fields[binding.Name] = value;
                        continue;
                    }

                    if (binding.Column?.DataType == FieldType.GeoPoint)
                    {
                        if (row[i] is not GeoPointLiteralExpression geoExpr)
                            throw new InvalidOperationException(
                                $"Field 列 '{binding.Name}' 期望 POINT(lat, lon) 字面量，实际为 {row[i].GetType().Name}。");
                        fields ??= new Dictionary<string, FieldValue>(fieldCapacity, StringComparer.Ordinal);
                        fields[binding.Name] = FieldValue.FromGeoPoint(geoExpr.Lat, geoExpr.Lon);
                        continue;
                    }

                    var fv = binding.Column is null
                        ? ConvertInferredField(row[i], binding.Name)
                        : ConvertDeclaredField(row[i], binding.Column);
                    fields ??= new Dictionary<string, FieldValue>(fieldCapacity, StringComparer.Ordinal);
                    fields[binding.Name] = fv;
                }
            }

            if (fields is null || fields.Count == 0)
                throw new InvalidOperationException(
                    $"INSERT 行至少需要包含一个 FIELD 列值（measurement '{statement.Measurement}'）。");

            var point = Point.Create(statement.Measurement, timestamp, tags, fields);
            long writeStarted = SqlMeasurementInsertTiming.Start(insertTiming);
            try
            {
                tsdb.WriteSqlPoint(point, insertTiming);
            }
            catch (TimeSeriesWriteRecoveryRequiredException exception) when (written > 0 && !exception.MayHaveWritten)
            {
                // 已写入本语句的一部分，调用方必须保留消费位点并核对已写入的数据。
                throw new TimeSeriesWriteRecoveryRequiredException(exception, mayHaveWritten: true);
            }
            if (insertTiming is not null)
                SqlMeasurementInsertTiming.AddElapsed(ref insertTiming.EngineTicks, writeStarted);
            written++;
        }

        return new InsertExecutionResult(statement.Measurement, written);
    }

    internal static InsertExecutionResult ExecuteImportedTableInsert(
        Tsdb tsdb,
        string? databaseName,
        InsertStatement statement,
        TableSchema schema,
        IControlPlane? controlPlane)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        return ExecuteTableInsertWithTriggers(
            tsdb,
            databaseName,
            statement,
            schema,
            controlPlane,
            transaction: null);
    }

    /// <summary>
    /// 执行 SELECT 语句，返回投影列名与行数据。
    /// </summary>
    /// <param name="tsdb">目标 Tsdb 实例。</param>
    /// <param name="statement">已解析的 SELECT 语句。</param>
    /// <returns>包含列名与行数据的 <see cref="SelectExecutionResult"/>。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="InvalidOperationException">measurement 不存在 / WHERE 包含不支持的表达式 / 投影违规等。</exception>
    public static SelectExecutionResult ExecuteSelect(Tsdb tsdb, SelectStatement statement)
        => ExecuteSelect(tsdb, statement, previewMaxRows: null, previewMaxBytes: null);

    private static SelectExecutionResult ExecuteSelect(
        Tsdb tsdb,
        SelectStatement statement,
        int? previewMaxRows,
        long? previewMaxBytes)
    {
        using var ragResourceScope = SqlRagResourceScope.Enter();
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = BindSelectNames(tsdb, statement);
        SqlLockingReadContract.Validate(statement);
        SqlSerializableSourceValidator.Validate(tsdb, statement, SqlTransactionContext.Current,
            RoutineExecutionContext.Current?.Options.CancellationToken ?? default);
        // EXPLAIN ANALYZE 和例程内嵌 SELECT 复用当前根调用的治理选项，
        // 不能因为进入这个公开辅助入口而退回默认取消令牌或丢失执行指标。
        SqlExecutionOptions executionOptions = RoutineExecutionContext.Current?.Options
            ?? SqlExecutionOptions.Default;
        SqlSequenceRuntime.Validate(tsdb, statement, executionOptions);
        using var sequenceScope = SqlSequenceRuntime.Enter(tsdb, executionOptions);
        using var queryResourcesScope = SqlQueryResources.EnterRoot(
            tsdb,
            executionOptions with
            {
                QueryFingerprint = SqlStatementFingerprint.Create(statement),
            });
        using var queryLoad = QueryActivityTracker.Enter();
        // ExecuteSelect 也是公开入口，直接调用时仍需建立当前数据库的 UDF 作用域。
        using var functionScope = SonnetDB.Query.Functions.UserFunctionRegistry.EnterScope(tsdb.Functions);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);

        if (statement.ForUpdate)
            return TableSqlExecutor.ExecuteLockingSelect(tsdb, statement);

        if (statement.IsRecursive)
            return RecursiveCteExecutor.Execute(tsdb, statement);

        statement = CommonTableExpressionExpander.Expand(statement);

        if (tsdb.Views.Catalog.Count != 0)
            statement = ViewExpander.Expand(tsdb.Views.Catalog, statement);

        statement = BindSelectNames(tsdb, statement);

        if (statement.SetOperationList.Count != 0)
            return ApplyCteOutputColumnNames(ExecuteUnion(tsdb, statement), statement.CteOutputColumnNames);

        if (!statement.Distinct)
            return ApplyCteOutputColumnNames(
                ExecuteSelectDispatch(tsdb, statement, previewMaxRows, previewMaxBytes),
                statement.CteOutputColumnNames);

        // 单表且排序键已在投影中的 DISTINCT 可安全下推到表执行器，按过滤→去重→Top-N 流式执行。
        // 隐藏排序列、JOIN、子查询等路径仍保留统一收敛点，避免改变 SQL 语义。
        if (statement.SetOperationList.Count == 0
            && !SqlRowRetentionBudget.HasExecutionBudget
            && statement.FromSubquery is null
            && statement.JoinClauses.Count == 0
            && !RelationalSelectExecutor.NeedsRelationalPath(statement)
            && ResolveBoundTable(tsdb, statement) is { } distinctSchema
            && TableSqlExecutor.CanStreamDistinct(statement, distinctSchema))
        {
            return ApplyCteOutputColumnNames(
                TableSqlExecutor.ExecuteSelect(tsdb, statement, distinctSchema), statement.CteOutputColumnNames);
        }

        // DISTINCT 在单一收敛点去重，覆盖 measurement / 关系 / 文档等所有 SELECT 路径。
        // 标准 SQL 求值顺序为 SELECT → DISTINCT → LIMIT，故先剥离分页交由子执行器算出全量投影行，
        // 去重后再施加 LIMIT/OFFSET；否则"先分页再去重"会少返回不足 k 行的去重结果。
        // ORDER BY 仍由子执行器施加于去重前全集，稳定去重保序 —— 对 ORDER BY 键 ⊆ 投影列的
        // 常见场景与标准结果一致。
        var pagination = statement.Pagination;
        var dispatched = pagination is null ? statement : statement with { Pagination = null };
        var result = ApplyDistinct(ExecuteSelectDispatch(tsdb, dispatched));
        return ApplyCteOutputColumnNames(
            pagination is null ? result : ApplyResultPagination(result, pagination), statement.CteOutputColumnNames);
    }

    private static SelectExecutionResult ApplyCteOutputColumnNames(
        SelectExecutionResult result,
        IReadOnlyList<string>? names)
    {
        if (names is null)
            return result;
        if (names.Count != result.Columns.Count)
            throw new InvalidOperationException(
                $"CTE 输出列数不一致：声明 {names.Count} 列，查询返回 {result.Columns.Count} 列。");
        return result with { Columns = names.ToArray() };
    }

    private static SqlStatement BindNames(Tsdb tsdb, SqlStatement statement)
        => MeasurementSqlNameBinder.Bind(tsdb, SqlNameBinder.Bind(tsdb, statement));

    private static SelectStatement BindSelectNames(Tsdb tsdb, SelectStatement statement)
        => MeasurementSqlNameBinder.BindSelect(tsdb, SqlNameBinder.BindSelect(tsdb, statement));

    private static SelectExecutionResult ApplyDistinct(SelectExecutionResult result)
    {
        var deduped = SqlBlockingOperators
            .DistinctRows(result.Rows, DistinctRowComparer.Instance)
            .ToList();
        return deduped.Count == result.Rows.Count
            ? result
            : result with { Rows = deduped };
    }

    private static SelectExecutionResult ApplyResultPagination(SelectExecutionResult result, PaginationSpec pagination)
    {
        long offset = pagination.Offset;
        if (offset >= result.Rows.Count)
            return result with { Rows = [] };
        var skipped = result.Rows.Skip(offset);
        var taken = pagination.Fetch is { } fetch ? skipped.Take(fetch) : skipped;
        return result with { Rows = taken.ToArray() };
    }

    /// <summary>
    /// SELECT DISTINCT 行去重比较器：逐列结构相等。数值按"整型 vs 浮点"两个规范化命名空间比较
    /// （整型统一装箱为 <see cref="long"/>，浮点为 <see cref="double"/>），避免把大 long 折成 double
    /// 时的精度误合并；<see cref="byte"/>[] 按内容序列比较。
    /// </summary>
    internal sealed class DistinctRowComparer : IEqualityComparer<IReadOnlyList<object?>>
    {
        public static readonly DistinctRowComparer Instance = new();

        public bool Equals(IReadOnlyList<object?>? x, IReadOnlyList<object?>? y)
        {
            if (x is null || y is null)
                return ReferenceEquals(x, y);
            if (x.Count != y.Count)
                return false;
            for (int i = 0; i < x.Count; i++)
            {
                var a = Normalize(x[i]);
                var b = Normalize(y[i]);
                if (a is byte[] ab && b is byte[] bb)
                {
                    if (!ab.AsSpan().SequenceEqual(bb))
                        return false;
                }
                else if (!Equals(a, b))
                {
                    return false;
                }
            }
            return true;
        }

        public int GetHashCode(IReadOnlyList<object?> row)
        {
            var hash = new HashCode();
            foreach (var value in row)
            {
                var n = Normalize(value);
                if (n is byte[] bytes)
                {
                    hash.AddBytes(bytes);
                }
                else
                {
                    hash.Add(n);
                }
            }
            return hash.ToHashCode();
        }

        private static object? Normalize(object? value) => value switch
        {
            null => null,
            byte or sbyte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            ulong u => u <= long.MaxValue ? (long)u : (double)u,
            float or double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            _ => value,
        };
    }

    private static SelectExecutionResult ExecuteUnion(Tsdb tsdb, SelectStatement statement)
        => ExecuteUnion(statement, branch => ExecuteSelect(tsdb, branch));

    internal static SelectExecutionResult ExecuteUnion(
        SelectStatement statement,
        Func<SelectStatement, SelectExecutionResult> executeBranch)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(executeBranch);
        var left = statement with
        {
            Unions = null,
            SetOperations = Array.Empty<SqlSetOperation>(),
            CteOutputColumnNames = null,
            OrderBy = null,
            OrderByItems = null,
            Pagination = null
        };
        var first = executeBranch(left);
        using var setMemory = SqlQueryResources.Current?.CreateReservation();
        var columnTypes = new TableColumnType?[first.Columns.Count];
        ValidateBranchTypes(first, columnTypes);
        ReserveRows(first.Rows);
        var rows = new List<IReadOnlyList<object?>>();
        AddRows(first.Rows);
        List<IReadOnlyList<object?>> intersectGroup = rows;
        SqlSetOperationKind? pendingOperation = null;

        foreach (SqlSetOperation operation in statement.SetOperationList)
        {
            var branch = executeBranch(operation.Query);
            if (branch.Columns.Count != first.Columns.Count)
            {
                throw new InvalidOperationException(
                    $"集合运算分支列数不一致：期望 {first.Columns.Count} 列，实际 {branch.Columns.Count} 列。");
            }
            ValidateBranchTypes(branch, columnTypes);
            ReserveRows(branch.Rows);

            if (operation.Kind == SqlSetOperationKind.Intersect)
            {
                ReserveSet((long)intersectGroup.Count + branch.Rows.Count);
                var right = new HashSet<IReadOnlyList<object?>>(branch.Rows, DistinctRowComparer.Instance);
                intersectGroup = SqlBlockingOperators
                    .DistinctRows(intersectGroup.Where(right.Contains), DistinctRowComparer.Instance)
                    .ToList();
                continue;
            }

            if (pendingOperation is { } previous)
                ApplyLowerPrecedence(previous, intersectGroup);
            else
                rows = intersectGroup;
            pendingOperation = operation.Kind;
            intersectGroup = SqlRowRetentionBudget.RetainExecutionRows(branch.Rows).ToList();
        }

        if (pendingOperation is { } finalOperation)
            ApplyLowerPrecedence(finalOperation, intersectGroup);
        else
            rows = intersectGroup;

        var combined = new SelectExecutionResult(first.Columns, rows)
        {
            ColumnInfo = columnTypes.Select(static type => new SelectColumnInfo(type)).ToArray(),
        };
        return ApplyResultOrderByAndPagination(combined, statement.OrderByList, statement.Pagination);

        void ApplyLowerPrecedence(SqlSetOperationKind kind, IReadOnlyList<IReadOnlyList<object?>> rightRows)
        {
            switch (kind)
            {
                case SqlSetOperationKind.Union:
                    ReserveSet((long)rows.Count + rightRows.Count);
                    AddRows(rightRows);
                    rows = ApplyDistinct(new SelectExecutionResult(first.Columns, rows)).Rows.ToList();
                    break;
                case SqlSetOperationKind.UnionAll:
                    AddRows(rightRows);
                    break;
                case SqlSetOperationKind.Except:
                    {
                        ReserveSet((long)rows.Count + rightRows.Count);
                        var right = new HashSet<IReadOnlyList<object?>>(rightRows, DistinctRowComparer.Instance);
                        rows = SqlBlockingOperators
                            .DistinctRows(rows.Where(row => !right.Contains(row)), DistinctRowComparer.Instance)
                            .ToList();
                        break;
                    }
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知集合运算。");
            }
        }

        void AddRows(IEnumerable<IReadOnlyList<object?>> source)
        {
            foreach (IReadOnlyList<object?> row in source)
            {
                SqlRowRetentionBudget.Current?.Retain(row);
                rows.Add(row);
            }
        }

        void ReserveRows(IEnumerable<IReadOnlyList<object?>> source)
        {
            foreach (IReadOnlyList<object?> row in source)
            {
                ThrowIfCancellationRequested();
                if (setMemory is not null && !setMemory.TryReserve(SqlSpillRowCodec.EstimateRowBytes(row)))
                    throw new InvalidOperationException("集合运算保留行超出当前查询或数据库的内存预算。");
            }
        }

        void ReserveSet(long count)
        {
            if (setMemory is not null && count > 0 && !setMemory.TryReserve(checked(count * 32)))
                throw new InvalidOperationException("集合运算哈希集合超出当前查询或数据库的内存预算。");
        }
    }

    private static void ValidateBranchTypes(
        SelectExecutionResult branch,
        TableColumnType?[] columnTypes)
    {
        for (int index = 0; index < columnTypes.Length; index++)
        {
            TableColumnType? branchType = branch.ColumnInfo is { } info && index < info.Count
                ? info[index].DataType : null;
            if (branchType is null)
            {
                foreach (IReadOnlyList<object?> row in branch.Rows)
                {
                    if (row[index] is not { } value)
                        continue;
                    TableColumnType? actual = value switch
                    {
                        byte or sbyte or short or ushort or int or uint or long => TableColumnType.Int64,
                        float or double => TableColumnType.Float64,
                        decimal => TableColumnType.Decimal,
                        bool => TableColumnType.Boolean,
                        string => TableColumnType.String,
                        DateTime => TableColumnType.DateTime,
                        DateTimeOffset => TableColumnType.DateTimeOffset,
                        TimeOnly => TableColumnType.Time,
                        TimeSpan => TableColumnType.Duration,
                        byte[] => TableColumnType.Blob,
                        _ => null,
                    };
                    if (actual is null)
                        throw new InvalidOperationException($"集合运算第 {index + 1} 列不支持值类型 {value.GetType().Name}。");
                    if (branchType is not null && branchType != actual)
                        throw new InvalidOperationException($"集合运算第 {index + 1} 列的分支类型不一致：{branchType} 与 {actual}。");
                    branchType = actual;
                }
            }
            if (columnTypes[index] is { } expected && branchType is { } actualType && expected != actualType)
                throw new InvalidOperationException($"集合运算第 {index + 1} 列的分支类型不一致：{expected} 与 {actualType}。请显式 CAST 为同一类型。");
            columnTypes[index] ??= branchType;
        }
    }

    private static SelectExecutionResult ApplyResultOrderByAndPagination(
        SelectExecutionResult result,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination)
    {
        if (orderBy.Count == 0)
            return pagination is null ? result : ApplyResultPagination(result, pagination);

        var sortItems = orderBy.Select(order =>
        {
            if (order.Expression is not IdentifierExpression identifier)
                throw new InvalidOperationException("UNION ORDER BY 当前仅支持结果列名。");

            int columnIndex = -1;
            for (int i = 0; i < result.Columns.Count; i++)
            {
                if (string.Equals(result.Columns[i], identifier.Name,
                    identifier.IsQuoted || identifier.IsNameBound
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                {
                    if (columnIndex >= 0)
                        throw new InvalidOperationException($"UNION ORDER BY 列 '{identifier.Name}' 存在歧义。");
                    columnIndex = i;
                }
            }

            if (columnIndex < 0)
                throw new InvalidOperationException($"UNION ORDER BY 引用了结果集中不存在的列 '{identifier.Name}'。");
            return (ColumnIndex: columnIndex, order.Direction);
        }).ToArray();

        var comparer = new UnionResultRowComparer(sortItems);
        var rows = TopN.OrderByThenPaginate(
            result.Rows,
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            SqlSpillCodecs.ReadOnlyRows);
        return result with { Rows = rows };
    }

    private sealed class UnionResultRowComparer(
        IReadOnlyList<(int ColumnIndex, SortDirection Direction)> sortItems)
        : IComparer<IReadOnlyList<object?>>
    {
        public int Compare(IReadOnlyList<object?>? x, IReadOnlyList<object?>? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            foreach (var item in sortItems)
            {
                int comparison;
                if (x[item.ColumnIndex] is null)
                    comparison = y[item.ColumnIndex] is null ? 0 : -1;
                else if (y[item.ColumnIndex] is null)
                    comparison = 1;
                else
                    comparison = SqlScalarComparer.Compare(x[item.ColumnIndex], y[item.ColumnIndex]) ?? 0;

                if (comparison != 0)
                    return item.Direction == SortDirection.Descending ? -comparison : comparison;
            }

            return 0;
        }
    }

    private static SelectExecutionResult ExecuteSelectDispatch(
        Tsdb tsdb,
        SelectStatement statement,
        int? previewMaxRows = null,
        long? previewMaxBytes = null)
    {
        EnsureMaterializationSourceSupported(tsdb, statement);
        if (RecursiveCteScope.Find(statement.Measurement) is not null)
            return RelationalSelectExecutor.Execute(tsdb, statement);
        if (TriggerTransitionTables.FindSchema(statement.Measurement) is not null)
            return RelationalSelectExecutor.Execute(tsdb, statement);
        if (GraphSqlExecutor.IsGraphSelect(statement))
            return GraphSqlExecutor.ExecuteSelect(tsdb, statement);

        if (TryExecuteInformationSchemaSelect(tsdb, statement, out var informationSchemaResult))
            return informationSchemaResult;

        var tableSchema = statement.FromSubquery is null
            ? ResolveBoundTable(tsdb, statement)
            : null;
        if (SqlRowRetentionBudget.HasExecutionBudget && tableSchema is not null)
            return RelationalSelectExecutor.Execute(tsdb, statement);
        var materializedView = statement.FromSubquery is null
            ? tsdb.MaterializedViews.Catalog.TryGet(statement.Measurement)
            : null;
        if (materializedView is not null)
            return RelationalSelectExecutor.Execute(tsdb, statement);
        if (DocumentVectorSearchExecutor.IsVectorSearch(statement))
            return DocumentVectorSearchExecutor.Execute(tsdb, statement);
        if (HybridSearchExecutor.IsHybridSearch(statement))
            return HybridSearchExecutor.Execute(tsdb, statement);
        if (string.IsNullOrEmpty(statement.Measurement) && statement.FromSubquery is null)
            return RelationalSelectExecutor.Execute(tsdb, statement);
        if ((RelationalSelectExecutor.NeedsRelationalPath(statement) || statement.JoinClauses.Count != 0)
            && (statement.FromSubquery is not null || tableSchema is not null))
        {
            return RelationalSelectExecutor.Execute(tsdb, statement);
        }
        if (statement.JoinClauses.Count != 0)
        {
            if (statement.JoinClauses.Count != 1)
                throw new InvalidOperationException("measurement JOIN 当前仅支持一个关系维表。");
            return JoinSqlExecutor.Execute(tsdb, statement);
        }
        if (statement.TableValuedFunction is FunctionCallExpression { Name: var tvfName }
            && (string.Equals(tvfName, "json_each", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tvfName, "json_table", StringComparison.OrdinalIgnoreCase)))
        {
            return TableValuedFunctionExecutor.Execute(tsdb, statement);
        }
        var documentSchema = tsdb.Documents.Catalog.TryGet(statement.Measurement);
        if (documentSchema is not null)
            return DocumentSqlExecutor.ExecuteSelect(tsdb, statement, documentSchema);

        if (tableSchema is not null)
            return TableSqlExecutor.ExecuteSelect(tsdb, statement, tableSchema, previewMaxRows, previewMaxBytes);

        return SelectExecutor.Execute(tsdb, statement);
    }

    internal static void EnsureMaterializationSourceSupported(Tsdb tsdb, SelectStatement statement)
    {
        if (!SqlRowRetentionBudget.HasExecutionBudget)
            return;
        if (GraphSqlExecutor.IsGraphSelect(statement))
        {
            GraphSqlExecutor.ValidateMaterializationSupported(tsdb, statement);
            return;
        }
        if (statement.TableValuedFunction is not null)
        {
            SqlTableFunctionMaterialization.Validate(tsdb, statement);
            return;
        }
        if (statement.FromSubquery is null && !string.IsNullOrEmpty(statement.Measurement))
        {
            if (tsdb.Tables.Catalog.TryGet(statement.Measurement) is null
                && tsdb.Measurements.TryGet(statement.Measurement) is { } measurementSchema)
                SelectExecutor.ValidateMaterializationSupported(measurementSchema, statement);
            else if (tsdb.Tables.Catalog.TryGet(statement.Measurement) is null
                && tsdb.Documents.Catalog.TryGet(statement.Measurement) is { } documentSchema)
                DocumentSqlExecutor.ValidateMaterializationSupported(documentSchema, statement);
            else
                EnsureMaterializationTableSupported(tsdb, statement.Measurement);
        }
        foreach (JoinClause join in statement.JoinClauses)
        {
            if (join.Subquery is null)
                EnsureMaterializationTableSupported(tsdb, join.TableName);
        }
    }

    private static TableSchema? ResolveBoundTable(Tsdb tsdb, SelectStatement statement)
        => statement.SourceQualifiedName is { } qualified
            ? tsdb.Tables.Catalog.Resolve(qualified.SchemaName, qualified.SchemaIsQuoted, qualified.Name, qualified.NameIsQuoted)
            : tsdb.Tables.Catalog.TryGet(statement.Measurement);

    private static void EnsureMaterializationTableSupported(Tsdb tsdb, string name)
    {
        if (tsdb.Tables.Catalog.TryGet(name) is null && RecursiveCteScope.Find(name) is null)
            throw new NotSupportedException("SQL 物化预算仅支持关系表、关系表视图、CTE 和常量查询源。");
    }

    private static bool TryExecuteInformationSchemaSelect(
        Tsdb tsdb,
        SelectStatement statement,
        out SelectExecutionResult result)
    {
        result = default!;
        if (!TryResolveInformationSchemaName(statement, out string sourceName))
            return false;
        if (statement.JoinClauses.Count != 0 || statement.TableValuedFunction is not null || statement.GroupBy.Count != 0)
            throw new InvalidOperationException("INFORMATION_SCHEMA 查询不支持 JOIN、表值函数或 GROUP BY。");

        var (columns, rows) = sourceName switch
        {
            "information_schema.tables" => BuildInformationSchemaTables(tsdb),
            "information_schema.columns" => BuildInformationSchemaColumns(tsdb),
            "information_schema.table_constraints" => BuildInformationSchemaConstraints(tsdb),
            "information_schema.indexes" => BuildInformationSchemaIndexes(tsdb),
            "information_schema.foreign_keys" => BuildInformationSchemaForeignKeys(tsdb),
            "information_schema.views" => BuildInformationSchemaViews(tsdb),
            "information_schema.materialized_views" => BuildInformationSchemaMaterializedViews(tsdb),
            _ => throw new InvalidOperationException($"未知 INFORMATION_SCHEMA 视图 '{statement.Measurement}'。"),
        };

        rows = ApplyInformationSchemaWhere(columns, rows, statement.Where);
        if (statement.Projections is [var countProjection]
            && countProjection.Expression is FunctionCallExpression { IsStar: true, IsDistinct: false, Over: null } count
            && string.Equals(count.Name, "COUNT", StringComparison.OrdinalIgnoreCase))
        {
            if (statement.Having is not null)
                throw new InvalidOperationException("INFORMATION_SCHEMA COUNT(*) 当前不支持 HAVING。");
            columns = [countProjection.Alias ?? "count"];
            rows = [new object?[] { (long)rows.Count }];
            rows = ApplyInformationSchemaOrderBy(columns, rows, statement.OrderBy);
            rows = ApplyInformationSchemaPagination(rows, statement.Pagination);
            result = new SelectExecutionResult(columns, rows)
            {
                ColumnInfo = [new SelectColumnInfo(TableColumnType.Int64)],
            };
            return true;
        }
        rows = ApplyInformationSchemaOrderBy(columns, rows, statement.OrderBy);
        (columns, rows) = ApplyInformationSchemaProjection(columns, rows, statement.Projections);
        rows = ApplyInformationSchemaPagination(rows, statement.Pagination);
        result = new SelectExecutionResult(columns, rows);
        return true;
    }

    private static bool TryResolveInformationSchemaName(SelectStatement statement, out string name)
    {
        name = string.Empty;
        if (statement.MeasurementNamePartIsQuoted.Count == 1)
            return false;
        int dot = statement.Measurement.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
            return false;
        bool schemaQuoted = statement.MeasurementNamePartIsQuoted.Count > 0
            ? statement.MeasurementNamePartIsQuoted[0] : statement.MeasurementIsQuoted;
        string schema = statement.Measurement[..dot];
        if (!string.Equals(schema, "information_schema",
            schemaQuoted ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            return false;
        bool tableQuoted = statement.MeasurementNamePartIsQuoted.Count > 1
            && statement.MeasurementNamePartIsQuoted[1];
        string table = statement.Measurement[(dot + 1)..];
        name = "information_schema." + (tableQuoted ? table : table.ToLowerInvariant());
        return true;
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaTables(Tsdb tsdb)
    {
        var columns = new[] { "table_schema", "table_name", "table_type", "table_comment" };
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var table in tsdb.Tables.Catalog.Snapshot())
            rows.Add(new object?[] { table.SchemaName, table.Name, "BASE TABLE", table.Comment });
        foreach (var measurement in tsdb.Measurements.Snapshot())
            rows.Add(new object?[] { "main", measurement.Name, "MEASUREMENT", null });
        foreach (var collection in tsdb.Documents.Catalog.Snapshot())
            rows.Add(new object?[] { "main", collection.Name, "DOCUMENT COLLECTION", null });
        foreach (var view in tsdb.Views.Catalog.Snapshot())
            rows.Add(new object?[] { "main", view.Name, "VIEW", null });
        foreach (var view in tsdb.MaterializedViews.Catalog.Snapshot())
            rows.Add(new object?[] { "main", view.Name, "MATERIALIZED VIEW", null });
        return (columns, rows.OrderBy(static r => (string)r[1]!, StringComparer.Ordinal).ToArray());
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaViews(Tsdb tsdb)
    {
        var columns = new[] { "table_schema", "table_name", "view_definition", "created_utc" };
        var rows = tsdb.Views.Catalog.Snapshot()
            .Select(static definition => (IReadOnlyList<object?>)new object?[]
            {
                "main",
                definition.Name,
                definition.DefinitionSql,
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
            })
            .ToArray();
        return (columns, rows);
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaMaterializedViews(Tsdb tsdb)
    {
        var columns = new[]
        {
            "table_schema", "table_name", "view_definition", "definition_version", "status",
            "active_generation", "row_count", "created_utc", "last_refresh_utc",
            "last_successful_refresh_utc", "error"
        };
        var rows = tsdb.MaterializedViews.Catalog.Snapshot()
            .Select(static definition => (IReadOnlyList<object?>)new object?[]
            {
                "main",
                definition.Name,
                definition.DefinitionSql,
                definition.DefinitionVersion,
                FormatMaterializedViewStatus(definition.Status),
                definition.ActiveGeneration,
                definition.RowCount,
                new DateTime(definition.CreatedAtUtcTicks, DateTimeKind.Utc),
                OptionalUtcDateTime(definition.LastRefreshAtUtcTicks),
                OptionalUtcDateTime(definition.LastSuccessfulRefreshAtUtcTicks),
                definition.LastError,
            })
            .ToArray();
        return (columns, rows);
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaColumns(Tsdb tsdb)
    {
        var columns = new[]
        {
            "table_schema", "table_name", "column_name", "ordinal_position", "data_type",
            "is_nullable", "is_primary_key", "column_default", "is_auto_increment",
            "character_maximum_length", "column_comment"
        };
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var table in tsdb.Tables.Catalog.Snapshot())
        {
            foreach (var column in table.Columns)
            {
                rows.Add(new object?[]
                {
                    table.SchemaName,
                    table.Name,
                    column.Name,
                    (long)column.Ordinal + 1,
                    FormatInformationSchemaTableType(column.DataType),
                    column.IsNullable ? "YES" : "NO",
                    column.IsPrimaryKey,
                    column.DefaultExpressionSql,
                    column.IsAutoIncrement,
                    column.StringLength is { } length ? (long)length : null,
                    column.Comment,
                });
            }
        }

        foreach (var measurement in tsdb.Measurements.Snapshot())
        {
            var ordinal = 1L;
            foreach (var column in measurement.Columns)
            {
                rows.Add(new object?[]
                {
                    "main",
                    measurement.Name,
                    column.Name,
                    ordinal++,
                    column.DataType.ToString().ToLowerInvariant(),
                    "YES",
                    false,
                    null,
                    false,
                    null,
                    null,
                });
            }
        }

        return (columns, rows);
    }

    private static object ExecuteIdentityMaintenance(Tsdb tsdb, AlterTableAutoIncrementStatement statement)
    {
        tsdb.Tables.SetAutoIncrementNextValue(statement.TableName, statement.NextValue);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_auto_increment");
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaConstraints(Tsdb tsdb)
    {
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var table in tsdb.Tables.Catalog.Snapshot())
        {
            if (table.PrimaryKeyConstraintName is { } primaryName)
                rows.Add(new object?[] { table.SchemaName, table.Name, primaryName, "PRIMARY KEY" });
            foreach (var key in table.ForeignKeys) rows.Add(new object?[] { table.SchemaName, table.Name, key.Name, "FOREIGN KEY" });
            foreach (var check in table.CheckConstraints) rows.Add(new object?[] { table.SchemaName, table.Name, check.Name, "CHECK" });
        }
        return (["table_schema", "table_name", "constraint_name", "constraint_type"], rows);
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaIndexes(Tsdb tsdb)
    {
        var columns = new[] { "table_schema", "table_name", "index_name", "column_name", "ordinal_position", "is_unique", "sort_direction", "is_included" };
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var table in tsdb.Tables.Catalog.Snapshot())
        {
            foreach (var index in table.Indexes)
            {
                var allColumns = index.Columns.Concat(index.IncludedColumns).ToArray();
                for (var i = 0; i < allColumns.Length; i++)
                {
                    rows.Add(new object?[]
                    {
                        table.SchemaName,
                        table.Name,
                        index.Name,
                        allColumns[i],
                        (long)i + 1,
                        index.IsUnique,
                        i < index.Columns.Count ? (index.IsDescending(i) ? "DESC" : "ASC") : null,
                        i >= index.Columns.Count,
                    });
                }
            }
        }

        return (columns, rows);
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) BuildInformationSchemaForeignKeys(Tsdb tsdb)
    {
        var columns = new[]
        {
            "table_schema",
            "constraint_name",
            "table_name",
            "column_name",
            "ordinal_position",
            "principal_table_name",
            "principal_column_name",
            "on_delete",
            "principal_table_schema",
        };
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var table in tsdb.Tables.Catalog.Snapshot())
        {
            foreach (var foreignKey in table.ForeignKeys)
            {
                for (var i = 0; i < foreignKey.Columns.Count; i++)
                {
                    rows.Add(new object?[]
                    {
                        table.SchemaName,
                        foreignKey.Name,
                        table.Name,
                        foreignKey.Columns[i],
                        (long)i + 1,
                        foreignKey.PrincipalTable,
                        foreignKey.PrincipalColumns[i],
                        FormatInformationSchemaForeignKeyAction(foreignKey.OnDelete),
                        foreignKey.PrincipalSchemaName,
                    });
                }
            }
        }

        return (columns, rows);
    }

    private static IReadOnlyList<IReadOnlyList<object?>> ApplyInformationSchemaWhere(
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        SqlExpression? where)
    {
        if (where is null)
            return rows;

        return rows.Where(row => EvaluateInformationSchemaPredicate(columns, row, where)).ToArray();
    }

    private static bool EvaluateInformationSchemaPredicate(
        IReadOnlyList<string> columns,
        IReadOnlyList<object?> row,
        SqlExpression expression)
    {
        if (expression is BinaryExpression { Operator: SqlBinaryOperator.And } and)
            return EvaluateInformationSchemaPredicate(columns, row, and.Left)
                   && EvaluateInformationSchemaPredicate(columns, row, and.Right);
        if (expression is not BinaryExpression { Operator: SqlBinaryOperator.Equal } equals)
            throw new InvalidOperationException("INFORMATION_SCHEMA WHERE 当前仅支持 AND 连接的等值过滤。");

        var (identifier, literal) = equals.Left is IdentifierExpression left && equals.Right is LiteralExpression right
            ? (left, right)
            : equals.Right is IdentifierExpression rightId && equals.Left is LiteralExpression leftLiteral
                ? (rightId, leftLiteral)
                : throw new InvalidOperationException("INFORMATION_SCHEMA WHERE 当前仅支持列名 = 字面量。");

        var ordinal = FindInformationSchemaColumn(columns, identifier);
        var expected = EvaluateInformationSchemaLiteral(literal);
        return Equals(row[ordinal], expected);
    }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows) ApplyInformationSchemaProjection(
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        IReadOnlyList<SelectItem> projections)
    {
        if (projections.Count == 1 && projections[0].Expression is StarExpression)
            return (columns, rows);

        var expressions = new List<SqlExpression>(projections.Count);
        var outputColumns = new List<string>(projections.Count);
        foreach (var projection in projections)
        {
            SqlProjectionExpressionEvaluator.Validate(
                projection.Expression,
                identifier => columns.Any(column => string.Equals(
                    column, identifier.Name,
                    identifier.IsQuoted || identifier.IsNameBound
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)),
                "INFORMATION_SCHEMA");
            expressions.Add(projection.Expression);
            outputColumns.Add(projection.Alias
                ?? (projection.Expression as IdentifierExpression)?.Name
                ?? "expression");
        }

        var projectedRows = rows
            .Select(row => (IReadOnlyList<object?>)expressions.Select(expression =>
                SqlProjectionExpressionEvaluator.Evaluate(
                    expression,
                    identifier => row[FindInformationSchemaColumn(columns, identifier)],
                    "INFORMATION_SCHEMA")).ToArray())
            .ToArray();
        return (outputColumns, projectedRows);
    }

    private static IReadOnlyList<IReadOnlyList<object?>> ApplyInformationSchemaOrderBy(
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        OrderBySpec? orderBy)
    {
        if (orderBy is null)
            return rows;
        if (orderBy.Expression is not IdentifierExpression id)
            throw new InvalidOperationException("INFORMATION_SCHEMA ORDER BY 当前仅支持列名。");

        var ordinal = FindInformationSchemaColumn(columns, id);
        return orderBy.Direction == SortDirection.Descending
            ? rows.OrderByDescending(row => row[ordinal]).ToArray()
            : rows.OrderBy(row => row[ordinal]).ToArray();
    }

    private static IReadOnlyList<IReadOnlyList<object?>> ApplyInformationSchemaPagination(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        PaginationSpec? pagination)
    {
        if (pagination is null)
            return rows;

        var skipped = rows.Skip(pagination.Offset);
        return pagination.Fetch is { } fetch
            ? skipped.Take(fetch).ToArray()
            : skipped.ToArray();
    }

    private static int FindInformationSchemaColumn(IReadOnlyList<string> columns, IdentifierExpression identifier)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i], identifier.Name,
                identifier.IsQuoted || identifier.IsNameBound
                    ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                return i;
        }

        throw new InvalidOperationException($"INFORMATION_SCHEMA 中不存在列 '{identifier.Name}'。");
    }

    private static string FormatInformationSchemaTableType(TableColumnType type)
        => type switch
        {
            TableColumnType.Int64 => "int64",
            TableColumnType.Float64 => "float64",
            TableColumnType.Decimal => "decimal",
            TableColumnType.Boolean => "boolean",
            TableColumnType.String => "string",
            TableColumnType.DateTime => "datetime",
            TableColumnType.DateTime2 => "datetime2",
            TableColumnType.Time => "time",
            TableColumnType.Duration => "duration",
            TableColumnType.Blob => "blob",
            TableColumnType.Json => "json",
            _ => type.ToString().ToLowerInvariant(),
        };

    private static string FormatInformationSchemaForeignKeyAction(ForeignKeyAction action)
        => action switch
        {
            ForeignKeyAction.Cascade => "CASCADE",
            ForeignKeyAction.SetNull => "SET NULL",
            _ => "NO ACTION",
        };

    private static object? EvaluateInformationSchemaLiteral(LiteralExpression literal)
        => literal.Kind switch
        {
            SqlLiteralKind.Null => null,
            SqlLiteralKind.Boolean => literal.BooleanValue,
            SqlLiteralKind.Integer => literal.IntegerValue,
            SqlLiteralKind.Float => literal.FloatValue,
            SqlLiteralKind.Decimal => (double)literal.DecimalValue,
            SqlLiteralKind.String => literal.StringValue,
            _ => throw new InvalidOperationException($"不支持的字面量类型 {literal.Kind}。"),
        };

    /// <summary>
    /// 执行 DELETE 语句：把 WHERE 中 tag 等值过滤 + 时间窗 落到 PR #20 的 Tombstone 体系。
    /// 对命中 tag 过滤的所有 series × schema 中所有 Field 列追加墓碑。
    /// </summary>
    /// <param name="tsdb">目标 Tsdb 实例。</param>
    /// <param name="statement">已解析的 DELETE 语句。</param>
    /// <returns>包含 measurement 名、命中 series 数、追加墓碑数的 <see cref="DeleteExecutionResult"/>。</returns>
    /// <exception cref="ArgumentNullException">任何参数为 null。</exception>
    /// <exception cref="InvalidOperationException">measurement 不存在 / WHERE 包含不支持的表达式。</exception>
    public static DeleteExecutionResult ExecuteDelete(Tsdb tsdb, DeleteStatement statement)
        => ExecuteDelete(
            tsdb,
            databaseName: null,
            statement,
            controlPlane: null,
            transaction: null);

    private static RowsAffectedExecutionResult ExecuteTruncate(
        Tsdb tsdb,
        TruncateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        int rows = tsdb.Tables.Truncate(statement.TableName);
        return new RowsAffectedExecutionResult(statement.TableName, rows, "truncate_generation");
    }

    private static DeleteExecutionResult ExecuteDelete(
        Tsdb tsdb,
        string? databaseName,
        DeleteStatement statement,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
    {
        using var ragResourceScope = SqlRagResourceScope.Enter();
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = (DeleteStatement)BindNames(tsdb, statement);
        if (statement.RowLimit is not null && tsdb.Tables.Catalog.TryGet(statement.Measurement) is null)
            throw new NotSupportedException("DELETE LIMIT 当前仅支持关系表；其它模型不能降级为无界删除。");
        var documentSchema = tsdb.Documents.Catalog.TryGet(statement.Measurement);
        if (documentSchema is not null)
        {
            if (statement.ReturningColumns.Count != 0)
                throw new NotSupportedException("DELETE ... RETURNING 当前仅支持关系表。");
            if (transaction is not null)
                throw new NotSupportedException("轻事务当前不支持文档集合删除。");
            return DocumentSqlExecutor.ExecuteDelete(tsdb, statement, documentSchema);
        }

        var tableSchema = tsdb.Tables.Catalog.TryGet(statement.Measurement);
        if (tableSchema is not null)
        {
            var deleteResult = ExecuteTableDeleteWithTriggers(
                tsdb,
                databaseName,
                statement,
                tableSchema,
                controlPlane,
                transaction);
            return new DeleteExecutionResult(
                statement.Measurement,
                SeriesAffected: deleteResult.RowsAffected,
                TombstonesAdded: deleteResult.RowsAffected)
            { Returning = deleteResult.Returning };
        }

        // measurement 删除直接落 tombstone/WAL，不进事务缓冲；轻事务 ROLLBACK 无法撤销，
        // 因此在事务上下文内显式拒绝（与 measurement INSERT / 文档删除一致）。
        if (transaction is not null)
            throw new NotSupportedException("轻事务当前不支持 measurement（时序）删除，请在事务外执行 DELETE。");

        if (statement.ReturningColumns.Count != 0)
            throw new NotSupportedException("DELETE ... RETURNING 当前仅支持关系表。");

        return DeleteExecutor.Execute(tsdb, statement);
    }

    private static RowsAffectedExecutionResult ExecuteUpdate(
        Tsdb tsdb,
        string? databaseName,
        UpdateStatement update,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
    {
        update = (UpdateStatement)BindNames(tsdb, update);
        if (update.WhereClauseIsOmitted && tsdb.Tables.Catalog.TryGet(update.TableName) is null)
            throw new NotSupportedException("省略 WHERE 的 UPDATE 当前仅支持关系表；其它模型仍须显式声明 WHERE。");
        var documentSchema = tsdb.Documents.Catalog.TryGet(update.TableName);
        if (documentSchema is not null)
        {
            if (update.FromClauses.Count != 0)
                throw new NotSupportedException("UPDATE ... JOIN/FROM 当前仅支持关系表，document collection 不能作为联接更新目标。");
            if (update.ReturningColumns.Count != 0)
                throw new NotSupportedException("UPDATE ... RETURNING 当前仅支持关系表。");
            if (transaction is not null)
                throw new NotSupportedException("轻事务当前不支持文档集合更新。");
            return DocumentSqlExecutor.ExecuteUpdate(tsdb, update, documentSchema);
        }

        if (tsdb.Tables.Catalog.TryGet(update.TableName) is null
            && tsdb.Measurements.TryGet(update.TableName) is not null
            && update.FromClauses.Count != 0)
        {
            throw new NotSupportedException("UPDATE ... JOIN/FROM 当前仅支持关系表，measurement 不能作为联接更新目标。");
        }

        if (tsdb.Tables.Catalog.TryGet(update.TableName) is null
            && tsdb.Measurements.TryGet(update.TableName) is not null
            && update.Assignments.Any(static assignment => assignment.Value is DefaultValueExpression))
        {
            throw new InvalidOperationException(
                "UPDATE SET column = DEFAULT 仅支持关系表；measurement 不支持 UPDATE 或关系表列 DEFAULT。");
        }

        if (tsdb.Tables.Catalog.TryGet(update.TableName) is null
            && update.ReturningColumns.Count != 0)
        {
            throw new NotSupportedException("UPDATE ... RETURNING 当前仅支持关系表。");
        }

        if (tsdb.Tables.Catalog.TryGet(update.TableName) is null
            && tsdb.Measurements.TryGet(update.TableName) is { } measurementSchema)
        {
            if (transaction is not null)
                throw new NotSupportedException("轻事务当前不支持 measurement FIELD UPDATE。");
            return MeasurementVectorUpdateExecutor.Execute(tsdb, update, measurementSchema);
        }

        return ExecuteTableUpdateWithTriggers(
            tsdb,
            databaseName,
            update,
            controlPlane,
            transaction);
    }

    private static InsertExecutionResult ExecuteTableInsertWithTriggers(
        Tsdb tsdb,
        string? databaseName,
        InsertStatement statement,
        TableSchema schema,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
    {
        var triggers = tsdb.Routines.FindTriggers(schema.Name, SqlTriggerEvent.Insert);
        using var transitionBudget = new TriggerTransitionBudget(triggers.Any(static trigger => trigger.Level == SqlTriggerLevel.Statement));
        statement = MaterializeInsertQuery(tsdb, statement);
        bool hasTriggers = triggers.Count != 0;
        if (transaction is null && !hasTriggers)
            return TableSqlExecutor.ExecuteInsert(tsdb, statement, schema);

        bool ownsTransaction = transaction is null;
        var effectiveTransaction = transaction ?? new SqlTransactionContext();
        var savepoint = effectiveTransaction.CreateSavepoint();
        try
        {
            var result = TableSqlExecutor.QueueInsert(
                tsdb,
                effectiveTransaction,
                statement,
                schema,
                out var changes, triggers, transitionBudget);
            SqlRoutineRuntime.FireTriggers(
                tsdb,
                databaseName,
                triggers,
                changes,
                controlPlane,
                effectiveTransaction);
            RoutineExecutionContext.Current?.CheckCancellation();
            if (ownsTransaction)
                TableSqlExecutor.CommitTransaction(tsdb, effectiveTransaction);
            return result;
        }
        catch (Exception exception)
        {
            effectiveTransaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: false,
                SqlRoutineRuntime.GetErrorCode(exception), savepoint);
            if (!ownsTransaction && !effectiveTransaction.IsCompleted)
                effectiveTransaction.RollbackTo(savepoint);
            if (hasTriggers && exception is not SonnetDB.Exceptions.RoutineExecutionException)
            {
                throw new SonnetDB.Exceptions.RoutineExecutionException(
                    SqlRoutineRuntime.GetErrorCode(exception),
                    $"AFTER INSERT 触发器事务提交失败：{exception.Message}",
                    exception);
            }
            throw;
        }
    }

    private static RowsAffectedExecutionResult ExecuteTableUpdateWithTriggers(
        Tsdb tsdb,
        string? databaseName,
        UpdateStatement statement,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
    {
        var triggers = tsdb.Routines.FindTriggers(statement.TableName, SqlTriggerEvent.Update);
        using var transitionBudget = new TriggerTransitionBudget(triggers.Any(static trigger => trigger.Level == SqlTriggerLevel.Statement));
        bool hasTriggers = triggers.Count != 0;
        if (transaction is null && !hasTriggers)
            return TableSqlExecutor.ExecuteUpdate(tsdb, statement);

        bool ownsTransaction = transaction is null;
        var effectiveTransaction = transaction ?? new SqlTransactionContext();
        var savepoint = effectiveTransaction.CreateSavepoint();
        try
        {
            var result = TableSqlExecutor.QueueUpdate(
                effectiveTransaction,
                tsdb,
                statement,
                out var changes, triggers, transitionBudget);
            SqlRoutineRuntime.FireTriggers(
                tsdb,
                databaseName,
                triggers,
                changes,
                controlPlane,
                effectiveTransaction);
            RoutineExecutionContext.Current?.CheckCancellation();
            if (ownsTransaction)
                TableSqlExecutor.CommitTransaction(tsdb, effectiveTransaction);
            return result;
        }
        catch (Exception exception)
        {
            effectiveTransaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: false,
                SqlRoutineRuntime.GetErrorCode(exception), savepoint);
            if (!ownsTransaction && !effectiveTransaction.IsCompleted)
                effectiveTransaction.RollbackTo(savepoint);
            if (hasTriggers && exception is not SonnetDB.Exceptions.RoutineExecutionException)
            {
                throw new SonnetDB.Exceptions.RoutineExecutionException(
                    SqlRoutineRuntime.GetErrorCode(exception),
                    $"AFTER UPDATE 触发器事务提交失败：{exception.Message}",
                    exception);
            }
            throw;
        }
    }

    private static RowsAffectedExecutionResult ExecuteTableDeleteWithTriggers(
        Tsdb tsdb,
        string? databaseName,
        DeleteStatement statement,
        TableSchema schema,
        IControlPlane? controlPlane,
        SqlTransactionContext? transaction)
    {
        var triggers = tsdb.Routines.FindTriggers(schema.Name, SqlTriggerEvent.Delete);
        using var transitionBudget = new TriggerTransitionBudget(triggers.Any(static trigger => trigger.Level == SqlTriggerLevel.Statement));
        bool hasTriggers = triggers.Count != 0;
        if (transaction is null && !hasTriggers)
            return TableSqlExecutor.ExecuteDelete(tsdb, statement, schema);

        bool ownsTransaction = transaction is null;
        var effectiveTransaction = transaction ?? new SqlTransactionContext();
        var savepoint = effectiveTransaction.CreateSavepoint();
        try
        {
            var result = TableSqlExecutor.QueueDelete(
                effectiveTransaction,
                tsdb,
                statement,
                schema,
                out var changes, transitionBudget);
            SqlRoutineRuntime.FireTriggers(
                tsdb,
                databaseName,
                triggers,
                changes,
                controlPlane,
                effectiveTransaction);
            RoutineExecutionContext.Current?.CheckCancellation();
            if (ownsTransaction)
                TableSqlExecutor.CommitTransaction(tsdb, effectiveTransaction);
            return result;
        }
        catch (Exception exception)
        {
            effectiveTransaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: false,
                SqlRoutineRuntime.GetErrorCode(exception), savepoint);
            if (!ownsTransaction && !effectiveTransaction.IsCompleted)
                effectiveTransaction.RollbackTo(savepoint);
            if (hasTriggers && exception is not SonnetDB.Exceptions.RoutineExecutionException)
            {
                throw new SonnetDB.Exceptions.RoutineExecutionException(
                    SqlRoutineRuntime.GetErrorCode(exception),
                    $"AFTER DELETE 触发器事务提交失败：{exception.Message}",
                    exception);
            }
            throw;
        }
    }

    private static InsertStatement MaterializeInsertQuery(Tsdb tsdb, InsertStatement statement)
    {
        if (statement.Query is not { } query) return statement;
        if (tsdb.Views.Catalog.Count != 0)
            query = ViewExpander.Expand(tsdb.Views.Catalog, query);
        if (statement.Rows.Count != 0 || statement.IsDefaultValues)
            throw new InvalidOperationException("INSERT SELECT 不能同时指定 VALUES。");
        var options = RoutineExecutionContext.Current?.Options ?? SqlExecutionOptions.Default;
        using var sourceBudget = SqlRowRetentionBudget.EnterInsertSource(options);
        int probe = (int)Math.Min(int.MaxValue, (long)options.MaxTriggerTransitionRows + 1);
        var bounded = query with
        {
            Pagination = new PaginationSpec(query.Pagination?.Offset ?? 0,
            Math.Min(query.Pagination?.Fetch ?? int.MaxValue, probe))
        };
        var result = ExecuteSelect(tsdb, bounded);
        if (result.Columns.Count != statement.Columns.Count)
            throw new InvalidOperationException("INSERT SELECT 输出列数与目标列数不一致。");
        using var budget = new TriggerTransitionBudget(enabled: true);
        var rows = new List<IReadOnlyList<SqlExpression>>();
        foreach (var row in result.Rows)
        {
            budget.Add(null, row);
            rows.Add(row.Select(static value => value is decimal exact
                ? LiteralExpression.String(exact.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : SqlParameterBinder.ToLiteral(value)).ToArray());
        }
        return statement with { Query = null, Rows = rows };
    }

    private static LiteralExpression AsLiteral(SqlExpression expr, string columnName)
    {
        return expr switch
        {
            LiteralExpression lit => lit,
            UnaryExpression { Operator: SqlUnaryOperator.Negate, Operand: LiteralExpression lit } => NegateLiteral(lit, columnName),
            _ => throw new InvalidOperationException(
                $"列 '{columnName}' 的 VALUES 必须是字面量，不支持表达式 ({expr.GetType().Name})。"),
        };
    }

    private static LiteralExpression NegateLiteral(LiteralExpression literal, string columnName)
    {
        return literal.Kind switch
        {
            SqlLiteralKind.Integer => LiteralExpression.Integer(-literal.IntegerValue),
            SqlLiteralKind.Float => LiteralExpression.Float(-literal.FloatValue),
            SqlLiteralKind.Decimal => LiteralExpression.Decimal(-literal.DecimalValue),
            _ => throw new InvalidOperationException(
                $"列 '{columnName}' 的 VALUES 只支持对数值字面量使用一元负号，实际为 {literal.Kind}。"),
        };
    }

    private static long ExtractTimestamp(SqlExpression expr)
    {
        var lit = AsLiteral(expr, "time");
        if (lit.Kind != SqlLiteralKind.Integer)
            throw new InvalidOperationException(
                $"'time' 列必须是非负整数字面量（Unix 毫秒），实际为 {lit.Kind}。");
        if (lit.IntegerValue < 0)
            throw new InvalidOperationException(
                $"'time' 列时间戳不能为负数，实际为 {lit.IntegerValue}。");
        return lit.IntegerValue;
    }

    private static FieldValue ConvertDeclaredField(SqlExpression expression, MeasurementColumn column)
    {
        if (expression is VectorLiteralExpression vecExpr)
        {
            if (column.DataType != FieldType.Vector)
                throw new InvalidOperationException(
                    $"Field 列 '{column.Name}' 不是 VECTOR 列，不允许传入向量字面量。");
            return ConvertVectorField(vecExpr, column);
        }

        if (expression is GeoPointLiteralExpression geoExpr)
        {
            if (column.DataType != FieldType.GeoPoint)
                throw new InvalidOperationException(
                    $"Field 列 '{column.Name}' 不是 GEOPOINT 列，不允许传入 POINT(lat, lon) 字面量。");
            return FieldValue.FromGeoPoint(geoExpr.Lat, geoExpr.Lon);
        }

        var literal = AsLiteral(expression, column.Name);
        if (literal.Kind == SqlLiteralKind.Null)
            throw new InvalidOperationException(
                $"Field 列 '{column.Name}' 不允许为 NULL。");
        return ConvertField(literal, column);
    }

    private static FieldValue ConvertInferredField(SqlExpression expression, string columnName)
    {
        if (expression is VectorLiteralExpression vecExpr)
            return ConvertVectorLiteral(vecExpr);
        if (expression is GeoPointLiteralExpression geoExpr)
            return FieldValue.FromGeoPoint(geoExpr.Lat, geoExpr.Lon);

        var literal = AsLiteral(expression, columnName);
        if (literal.Kind == SqlLiteralKind.Null)
            throw new InvalidOperationException(
                $"Field 列 '{columnName}' 不允许为 NULL。");

        return literal.Kind switch
        {
            SqlLiteralKind.Float => FieldValue.FromDouble(literal.FloatValue),
            SqlLiteralKind.Decimal => FieldValue.FromDouble((double)literal.DecimalValue),
            SqlLiteralKind.Integer => FieldValue.FromLong(literal.IntegerValue),
            SqlLiteralKind.Boolean => FieldValue.FromBool(literal.BooleanValue),
            SqlLiteralKind.String => FieldValue.FromString(literal.StringValue!),
            _ => throw new InvalidOperationException($"不支持的 FIELD 字面量类型 {literal.Kind}。"),
        };
    }

    private static FieldValue ConvertField(LiteralExpression literal, MeasurementColumn column)
    {
        switch (column.DataType)
        {
            case FieldType.Float64:
                return literal.Kind switch
                {
                    SqlLiteralKind.Float => FieldValue.FromDouble(literal.FloatValue),
                    SqlLiteralKind.Decimal => FieldValue.FromDouble((double)literal.DecimalValue),
                    SqlLiteralKind.Integer => FieldValue.FromDouble(literal.IntegerValue),
                    _ => throw TypeMismatch(column, literal.Kind),
                };
            case FieldType.Int64:
                return literal.Kind switch
                {
                    SqlLiteralKind.Integer => FieldValue.FromLong(literal.IntegerValue),
                    SqlLiteralKind.Float => FieldValue.FromDouble(literal.FloatValue),
                    SqlLiteralKind.Decimal => FieldValue.FromDouble((double)literal.DecimalValue),
                    _ => throw TypeMismatch(column, literal.Kind),
                };
            case FieldType.Boolean:
                if (literal.Kind != SqlLiteralKind.Boolean)
                    throw TypeMismatch(column, literal.Kind);
                return FieldValue.FromBool(literal.BooleanValue);
            case FieldType.String:
                if (literal.Kind != SqlLiteralKind.String)
                    throw TypeMismatch(column, literal.Kind);
                return FieldValue.FromString(literal.StringValue!);
            case FieldType.Vector:
                throw new InvalidOperationException(
                    $"Field 列 '{column.Name}' 是 VECTOR 列，必须传入 [..] 向量字面量，不允许标量字面量。");
            case FieldType.GeoPoint:
                throw new InvalidOperationException(
                    $"Field 列 '{column.Name}' 是 GEOPOINT 列，必须传入 POINT(lat, lon) 字面量，不允许标量字面量。");
            default:
                throw new NotSupportedException($"不支持的列类型 {column.DataType}。");
        }
    }

    /// <summary>
    /// 把 <see cref="VectorLiteralExpression"/> 校验维度并转换为 <see cref="FieldValue"/>（PR #58 b）。
    /// </summary>
    private static FieldValue ConvertVectorField(VectorLiteralExpression literal, MeasurementColumn column)
    {
        int expectedDim = column.VectorDimension
            ?? throw new InvalidOperationException(
                $"VECTOR 列 '{column.Name}' 缺少维度声明（schema 损坏）。");
        if (literal.Components.Count != expectedDim)
            throw new InvalidOperationException(
                $"VECTOR 列 '{column.Name}' 维度不匹配：声明 {expectedDim}，字面量 {literal.Components.Count}。");

        var arr = new float[expectedDim];
        for (int i = 0; i < expectedDim; i++)
            arr[i] = (float)literal.Components[i];
        return FieldValue.FromVector(arr);
    }

    private static FieldValue ConvertVectorLiteral(VectorLiteralExpression literal)
    {
        var arr = new float[literal.Components.Count];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = (float)literal.Components[i];
        return FieldValue.FromVector(arr);
    }

    private static InvalidOperationException TypeMismatch(MeasurementColumn column, SqlLiteralKind actual)
        => new($"Field 列 '{column.Name}' 期望 {column.DataType}，实际字面量类别为 {actual}。");

    /// <summary>INSERT 列绑定：要么是时间戳伪列，要么是 schema 中的某一列。</summary>
    private readonly struct ColumnBinding
    {
        public MeasurementColumn? Column { get; }
        public string Name { get; }
        public MeasurementColumnRole Role { get; }
        public bool IsTime { get; }

        private ColumnBinding(MeasurementColumn? column, string name, MeasurementColumnRole role, bool isTime = false)
        {
            Column = column;
            Name = name;
            Role = role;
            IsTime = isTime;
        }

        public static ColumnBinding Time { get; } = new(null, "time", MeasurementColumnRole.Field, isTime: true);
        public static ColumnBinding Schema(MeasurementColumn column) => new(column, column.Name, column.Role);
        public static ColumnBinding Inferred(string name, MeasurementColumnRole role) => new(null, name, role);
    }
}
