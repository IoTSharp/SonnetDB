using System.Diagnostics;
using System.Runtime.ExceptionServices;
using SonnetDB.Diagnostics;
using SonnetDB.Exceptions;
using SonnetDB.Kv;
using SonnetDB.Routines;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Tables;

/// <summary>
/// 管理同一数据库目录下的关系表 schema 与 rowstore。
/// </summary>
public sealed partial class TableManager : IDisposable
{
    private static readonly IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> _emptyFinalRows =
        new System.Collections.ObjectModel.ReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>>(
            new Dictionary<TableObjectName, IReadOnlyList<TableRow>>(TableObjectName.ExactComparer));

    private readonly object _sync = new();
    private readonly TableCatalog _catalog;
    private readonly object _schemaSync;
    private readonly string _rootDirectory;
    private readonly KvOptions _kvOptions;
    private readonly KvDiskReadBudget _diskReadBudget;
    private readonly Action<string, string>? _nameAvailabilityGuard;
    private readonly Action<string, string>? _schemaMutationGuard;
    private readonly Dictionary<TableObjectName, TableStore> _stores = new(TableObjectName.ExactComparer);
    private readonly Dictionary<TableObjectName, object> _tableLockTokens = new(TableObjectName.ExactComparer);
    internal TableRowLockManager RowLocks { get; } = new();
    internal Action? LockCandidatesSelectedTestHook { get; set; }
    private readonly TableStatisticsRefreshBudget _statisticsRefreshBudget = new();
    private bool _disposed;
    private Exception? _transactionFailure;

    /// <summary>关系事务已进入需重开恢复的保护状态；读取该状态不访问磁盘或取得业务表锁。</summary>
    public bool RequiresTransactionRecovery => Volatile.Read(ref _transactionFailure) is not null;

    // M39 #333 crash/commit evidence hook.  It is intentionally internal and
    // unset in production; tests use it to stop between independent keyspace
    // commits without changing the public transaction contract.
    internal Action<string>? ApplyTransactionAfterTableTestHook { get; set; }
    internal Action? ApplyTransactionBeforeCompleteTestHook { get; set; }
    internal Action? ApplyTransactionAfterCompleteTestHook { get; set; }

    /// <summary>仅供并发测试确认 schema 变更已取得数据库级 schema 锁。</summary>
    internal Action<string>? SchemaMutationLockAcquiredTestHook { get; set; }

    /// <summary>仅供测试在候选表目录落盘后、内存快照发布前建立确定性同步点。</summary>
    internal Action? AfterCatalogPersistedBeforePublishTestHook { get; set; }

    /// <summary>仅供测试确认多张关系表的冷开阶段能够并行进入。</summary>
    internal Action<string>? WarmUpBeforeOpenTestHook { get; set; }

    /// <summary>供跨表读取回归观测管理器共享的请求与维护预算。</summary>
    internal KvDiskReadBudget DiskReadBudget => _diskReadBudget;

    /// <summary>
    /// 初始化表管理器。
    /// </summary>
    /// <param name="rootDirectory">tables 根目录。</param>
    /// <param name="kvOptions">底层 KV 选项。</param>
    public TableManager(string rootDirectory, KvOptions kvOptions)
        : this(
            rootDirectory,
            kvOptions,
            nameAvailabilityGuard: null,
            schemaMutationGuard: null,
            synchronizationRoot: new object())
    {
    }

    /// <summary>
    /// 使用数据库级同步根初始化表管理器，使关系表 DDL 可与其它 schema catalog 和备份串行化。
    /// </summary>
    /// <param name="rootDirectory">tables 根目录。</param>
    /// <param name="kvOptions">底层 KV 选项。</param>
    /// <param name="nameAvailabilityGuard">跨模型名称占用检查。</param>
    /// <param name="schemaMutationGuard">关系表依赖检查。</param>
    /// <param name="synchronizationRoot">数据库级 schema 与备份同步根。</param>
    internal TableManager(
        string rootDirectory,
        KvOptions kvOptions,
        Action<string, string>? nameAvailabilityGuard,
        Action<string, string>? schemaMutationGuard,
        object synchronizationRoot)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(kvOptions);
        ArgumentNullException.ThrowIfNull(synchronizationRoot);

        _schemaSync = synchronizationRoot;
        _rootDirectory = rootDirectory;
        _kvOptions = kvOptions;
        _nameAvailabilityGuard = nameAvailabilityGuard;
        _schemaMutationGuard = schemaMutationGuard;
        Directory.CreateDirectory(_rootDirectory);

        // 每个管理器只创建一个预算，避免各关系表独立限流后放大总读取并发。
        // 在任何恢复之前创建：主键迁移恢复可能需要打开共享 LSM 实例（K7）。
        _diskReadBudget = new KvDiskReadBudget(_kvOptions);
        RecoverSchemaMigrationBeforeOpeningStores();
        _catalog = new TableCatalog();
        RecoverDdlTransactionBeforeOpeningCatalog();
        RecoverResumableSchemaMigrationBeforeOpeningStores();
        foreach (var schema in TableSchemaCodec.Load(SchemaPath))
            _catalog.LoadExisting(schema);
        _catalog.MutationGuard = EnsureManagedCatalogMutation;
        RecoverCreateAsBeforeOpeningStores();
        // 旧目录中的默认主键名先迁移落盘，再允许任何目录读取或 rowstore 操作。
        if (_catalog.Snapshot().Any(static schema => schema.PrimaryKeyConstraintName is not null)
            && TableSchemaCodec.ReadFormatVersion(SchemaPath) < 16)
            TableSchemaCodec.SaveWithRecoveryBarrier(SchemaPath, _catalog.Snapshot());
        // 已发布的旧无主键表只能为空；在开放 rowstore 前升级兼容屏障，避免首次写入锁序反转。
        if (_catalog.Snapshot().Any(static schema => schema.PrimaryKey.Count == 0)
            || TableSchemaCodec.RequiredNativeVersion(_catalog.Snapshot()) >= 14
            || TableSchemaCodec.ReadFormatVersion(SchemaPath) >= 14)
        {
            if (TableSchemaCodec.ReadFormatVersion(SchemaPath) < 13)
                TableSchemaCodec.SaveWithRecoveryBarrier(SchemaPath, _catalog.Snapshot());
            else
                SonnetDB.Wal.DirectoryFsync.FlushRequired(_rootDirectory);
        }
        // 每个管理器只创建一个预算（已在构造开始时创建）。
        try
        {
            CollectOrphanedSharedStorage();
            IReadOnlyList<TableTransactionUndo> pending = TableTransactionJournal.ReadPending(TransactionJournalPath);
            _recoveringTransactionJournal = true;
            try
            {
                foreach (var undo in pending)
                {
                    var schema = _catalog.TryGet(undo.TableObjectName)
                        ?? throw new InvalidDataException($"事务恢复引用了不存在的 table {undo.TableObjectName}。");
                    OpenStoreLocked(schema).RestoreTransactionUndo(undo);
                }
                if (File.Exists(TransactionJournalPath))
                    TableTransactionJournal.Complete(TransactionJournalPath);
            }
            finally { _recoveringTransactionJournal = false; }
            if (pending.Count != 0)
            {
                // Reopen lazily after the undo decision is durable. Only then may legacy
                // stores migrate; no business access can observe the recovery handles.
                foreach (TableStore store in _stores.Values) store.Dispose();
                _stores.Clear();
                CloseSharedStore();
            }
        }
        catch
        {
            try
            {
                DisposeStoresAndBudgetLocked();
            }
            catch
            {
                // 恢复失败是原始原因；逐表关闭已全部尝试，预算所有权也已经释放。
            }
            throw;
        }
    }

    /// <summary>关系表 catalog。</summary>
    public TableCatalog Catalog => SqlSessionContext.CatalogFor(this, _catalog);

    internal TableCatalog PersistentCatalog => _catalog;

    /// <summary>表 schema 文件路径。</summary>
    public string SchemaPath => Path.Combine(_rootDirectory, TableSchemaCodec.FileName);
    private string TransactionJournalPath => Path.Combine(_rootDirectory, TableTransactionJournal.FileName);

    /// <summary>
    /// 创建关系表并持久化 schema。
    /// </summary>
    /// <param name="schema">表 schema。</param>
    public void Create(TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        schema = _catalog.CanonicalizeSchema(schema);
        if (TryCreateSessionTable(schema))
            return;
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentNullException.ThrowIfNull(schema);
            lock (_schemaSync)
                lock (_sync)
                {
                    if (schema.ObjectName.IsDefaultSchema)
                        _nameAvailabilityGuard?.Invoke(schema.Name, "table");
                    ThrowIfDisposed();
                    if (_catalog.Resolve(schema.ObjectName, schemaIsQuoted: false, nameIsQuoted: false) is not null)
                        throw new InvalidOperationException($"table {schema.ObjectName} 已存在。");

                    IReadOnlyList<TableSchema> previousSchemas = _catalog.Snapshot();
                    TableStore? openedStore = null;
                    var catalogPersisted = false;
                    try
                    {
                        // 先打开 rowstore，再把包含新表的候选 schema 文件落盘；两步都成功后才发布无锁读快照。
                        // 失败期间 SHOW、查询和 Modbus 绑定均不会观察到尚未提交的关系表。
                        openedStore = OpenStoreLocked(schema);
                        var candidateSchemas = previousSchemas.ToList();
                        candidateSchemas.Add(schema);
                        // 屏障保存的目录 flush 可能在 rename 后抛出；预先登记，失败必须恢复旧 schema。
                        catalogPersisted = true;
                        if (schema.PrimaryKey.Count == 0)
                            TableSchemaCodec.SaveWithRecoveryBarrier(SchemaPath, candidateSchemas);
                        else
                            TableSchemaCodec.Save(SchemaPath, candidateSchemas);
                        AfterCatalogPersistedBeforePublishTestHook?.Invoke();
                        _catalog.Add(schema);
                    }
                    catch (Exception createException)
                    {
                        var rollbackErrors = new List<Exception>();

                        // 发布失败时同时恢复内存目录和已替换的 schema 文件，避免 API 报错后重启却出现新表。
                        try
                        {
                            _ = _catalog.Remove(schema.ObjectName);
                        }
                        catch (Exception rollbackException)
                        {
                            rollbackErrors.Add(rollbackException);
                        }

                        if (catalogPersisted)
                        {
                            try
                            {
                                if (schema.PrimaryKey.Count == 0)
                                    TableSchemaCodec.SaveWithRecoveryBarrier(SchemaPath, previousSchemas, ".rollback.tmp");
                                else
                                    TableSchemaCodec.Save(SchemaPath, previousSchemas, ".rollback.tmp");
                            }
                            catch (Exception rollbackException)
                            {
                                rollbackErrors.Add(rollbackException);
                            }
                        }

                        // 创建失败时，本次打开的 store 必须移出管理器并释放文件租约，
                        // 使同一进程和重启后的同名 CREATE 都可以立即重试。
                        if (openedStore is not null
                            && _stores.Remove(schema.ObjectName, out TableStore? store))
                        {
                            try
                            {
                                store.Dispose();
                            }
                            catch (Exception rollbackException)
                            {
                                rollbackErrors.Add(rollbackException);
                            }
                        }

                        if (rollbackErrors.Count != 0)
                        {
                            rollbackErrors.Insert(0, createException);
                            throw new InvalidOperationException(
                                $"table '{schema.Name}' 创建失败，且目录或 rowstore 回滚失败。",
                                new AggregateException(rollbackErrors));
                        }

                        throw;
                    }
                }
        });
    }

    /// <summary>
    /// 为已有关系表创建二级索引并持久化 schema。
    /// </summary>
    /// <param name="tableName">表名。</param>
    /// <param name="definition">索引声明。</param>
    /// <returns>新建的索引声明。</returns>
    public TableIndex CreateIndex(string tableName, TableIndexDefinition definition)
        => CreateIndex(new TableObjectName(tableName), definition);

    /// <summary>按完整关系表身份创建二级索引。</summary>
    public TableIndex CreateIndex(TableObjectName tableName, TableIndexDefinition definition)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentNullException.ThrowIfNull(definition);
            lock (_schemaSync)
                lock (_sync)
                {
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    OpenStoreLocked(current).EnsureNoOnlineIndexBuild();
                    var updated = current.WithIndex(definition);
                    if (definition.Descending.Any(static value => value) || definition.IncludedColumns.Count != 0)
                        TableSchemaCodec.SaveWithMaintenanceBarrier(SchemaPath, _catalog.Snapshot());
                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return updated.TryGetIndex(definition.Name)
                        ?? throw new InvalidOperationException("内部错误：索引创建后未能读取 schema。");
                }
        });
    }

    /// <summary>
    /// 删除关系表二级索引声明。
    /// </summary>
    /// <param name="tableName">表名。</param>
    /// <param name="indexName">索引名。</param>
    /// <returns>索引存在并删除时返回 true。</returns>
    public bool DropIndex(string tableName, string indexName)
        => DropIndex(new TableObjectName(tableName), indexName);

    /// <summary>按完整关系表身份删除二级索引。</summary>
    public bool DropIndex(TableObjectName tableName, string indexName)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
            lock (_schemaSync)
                lock (_sync)
                {
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    OpenStoreLocked(current).EnsureNoOnlineIndexBuild();
                    if (current.TryGetIndex(indexName) is null)
                        return false;

                    var updated = current.WithoutIndex(indexName);
                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return true;
                }
        });
    }

    /// <summary>
    /// 删除关系表外键约束声明。
    /// </summary>
    /// <param name="tableName">表名。</param>
    /// <param name="constraintName">外键约束名。</param>
    /// <returns>外键存在并删除时返回 true。</returns>
    public bool DropForeignKey(string tableName, string constraintName)
        => DropForeignKey(new TableObjectName(tableName), constraintName);

    /// <summary>按完整关系表身份删除关系表外键约束。</summary>
    /// <param name="tableName">schema 与表名组成的关系表身份。</param>
    /// <param name="constraintName">外键约束名。</param>
    /// <returns>外键存在并删除时返回 true。</returns>
    public bool DropForeignKey(TableObjectName tableName, string constraintName)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName.SchemaName);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableName.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);
            lock (_schemaSync)
                lock (_sync)
                {
                    if (tableName.IsDefaultSchema)
                        _schemaMutationGuard?.Invoke(tableName.Name, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithoutForeignKey(constraintName);
                    if (ReferenceEquals(updated, current))
                        return false;

                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return true;
                }
        });
    }

    /// <summary>
    /// 为已有关系表添加外键约束声明，并验证当前存量数据。
    /// </summary>
    /// <param name="tableName">目标关系表名称。</param>
    /// <param name="definition">外键声明。</param>
    /// <returns>添加后的外键声明。</returns>
    public TableForeignKey AddForeignKey(string tableName, TableForeignKeyDefinition definition)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentNullException.ThrowIfNull(definition);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithForeignKey(definition);
                    var foreignKey = string.IsNullOrWhiteSpace(definition.Name)
                        ? updated.ForeignKeys[^1]
                        : updated.TryGetForeignKey(definition.Name)
                            ?? throw new InvalidOperationException("内部错误：外键创建后未能读取 schema。");

                    ValidateAddedForeignKeyLocked(updated, foreignKey);

                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return foreignKey;
                }
        });
    }

    /// <summary>
    /// 删除关系表检查约束声明。
    /// </summary>
    /// <param name="tableName">表名。</param>
    /// <param name="constraintName">检查约束名。</param>
    /// <returns>约束存在并删除时返回 <c>true</c>。</returns>
    public bool DropCheckConstraint(string tableName, string constraintName)
        => DropCheckConstraint(new TableObjectName(tableName), constraintName);

    /// <summary>按完整关系表身份删除关系表检查约束。</summary>
    /// <param name="tableName">schema 与表名组成的关系表身份。</param>
    /// <param name="constraintName">检查约束名。</param>
    /// <returns>检查约束存在并删除时返回 true。</returns>
    public bool DropCheckConstraint(TableObjectName tableName, string constraintName)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName.SchemaName);
            ArgumentException.ThrowIfNullOrWhiteSpace(tableName.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);
            lock (_schemaSync)
                lock (_sync)
                {
                    if (tableName.IsDefaultSchema)
                        _schemaMutationGuard?.Invoke(tableName.Name, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithoutCheckConstraint(constraintName);
                    if (ReferenceEquals(updated, current))
                        return false;

                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return true;
                }
        });
    }

    /// <summary>
    /// 为已有关系表添加检查约束，并验证当前存量数据。
    /// </summary>
    /// <param name="tableName">目标关系表名称。</param>
    /// <param name="definition">检查约束声明。</param>
    /// <returns>添加后的检查约束。</returns>
    public TableCheckConstraint AddCheckConstraint(
        string tableName,
        TableCheckConstraintDefinition definition)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentNullException.ThrowIfNull(definition);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithCheckConstraint(definition);
                    var checkConstraint = string.IsNullOrWhiteSpace(definition.Name)
                        ? updated.CheckConstraints[^1]
                        : updated.TryGetCheckConstraint(definition.Name)
                            ?? throw new InvalidOperationException("内部错误：检查约束创建后未能读取 schema。");

                    ValidateAddedCheckConstraintLocked(updated, checkConstraint);

                    var store = OpenStoreLocked(current);
                    store.ApplySchema(updated);
                    _catalog.LoadOrReplace(updated);
                    try
                    {
                        PersistCatalogLocked();
                    }
                    catch
                    {
                        store.ApplySchema(current);
                        _catalog.LoadOrReplace(current);
                        throw;
                    }

                    return checkConstraint;
                }
        });
    }

    /// <summary>向关系表追加一列，并用指定默认值回填已有行。</summary>
    /// <param name="tableName">目标表名。</param>
    /// <param name="columnName">新增列名。</param>
    /// <param name="dataType">新增列类型。</param>
    /// <param name="isNullable">新增列是否允许空值。</param>
    /// <param name="defaultValue">已有行的回填值。</param>
    public void AlterTableAddColumn(string tableName, string columnName, TableColumnType dataType, bool isNullable, object? defaultValue)
        => AlterTableAddColumn(
            tableName,
            columnName,
            dataType,
            isNullable,
            defaultValue,
            defaultExpressionSql: null,
            isRowVersion: false,
            isAutoIncrement: false);

    /// <summary>向关系表追加一列，并保留可持久化的默认表达式文本。</summary>
    internal void AlterTableAddColumn(
        string tableName,
        string columnName,
        TableColumnType dataType,
        bool isNullable,
        object? defaultValue,
        string? defaultExpressionSql,
        bool isRowVersion,
        bool isAutoIncrement,
        byte? decimalPrecision = null,
        byte? decimalScale = null,
        int? stringLength = null)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithAddedColumn(
                        columnName, dataType, isNullable, defaultExpressionSql, isRowVersion, isAutoIncrement,
                        decimalPrecision, decimalScale).WithColumnLength(columnName, stringLength);
                    var store = OpenStoreLocked(current);
                    long nextAutoIncrement = 0;
                    IReadOnlyList<object?> Backfill(TableRow row, long rowNumber)
                    {
                        var values = new object?[updated.Columns.Count];
                        for (var i = 0; i < row.Values.Count; i++)
                            values[i] = row.Values[i];
                        values[^1] = isAutoIncrement
                            ? rowNumber
                            : isRowVersion ? 1L : defaultValue;
                        return values;
                    }

                    ApplySchemaTransformLocked(current, updated, store,
                        (_, row) => Backfill(row, isAutoIncrement ? checked(++nextAutoIncrement) : 0),
                        resumableBackfill: Backfill, backfillValue: defaultValue);
                }
        });
    }

    /// <summary>设置或清除表或列注释，在目录持久化失败时回滚内存元数据。</summary>
    internal void SetComment(string tableName, string? columnName, string? comment)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "COMMENT");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = columnName is null ? current.WithComment(comment)
                        : current.WithColumnComment(columnName, comment);
                    ApplyMetadataSchemaLocked(current, updated, OpenStoreLocked(current));
                }
        });
    }

    /// <summary>有界迁移主键定义，并原子更新存量行、索引和受支持的外键引用。</summary>
    internal void AlterTablePrimaryKey(
        string tableName,
        IReadOnlyList<string> columns,
        string? constraintName)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentNullException.ThrowIfNull(columns);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var updated = current.WithPrimaryKey(columns);
                    if (constraintName is not null) updated = updated.WithPrimaryKeyConstraintName(constraintName);
                    if (HasUnchangedSchemaMigrationPrimaryKeyDefinition(current, updated)) return;
                    ApplyPrimaryKeySchemaMigrationLocked(current, updated, static (_, row) => row.Values);
                }
        });
    }

    /// <summary>修改关系表列定义，并在需要时转换已有行的列值。</summary>
    internal void AlterTableAlterColumn(
        string tableName,
        string columnName,
        TableColumnType dataType,
        bool isNullable,
        string? defaultExpressionSql,
        Func<object?, object?>? convertValue,
        byte? decimalPrecision = null,
        byte? decimalScale = null,
        Action<TableSchema, IReadOnlyList<object?>>? validateDecimalValues = null,
        bool? hasExplicitDecimalDeclaration = null,
        int? stringLength = null,
        bool changeStringLength = false)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var currentColumn = current.TryGetColumn(columnName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 中不存在列 '{columnName}'。");
                    var changesType = currentColumn.DataType != dataType;
                    if (changesType)
                    {
                        ArgumentNullException.ThrowIfNull(convertValue);
                        if (!currentColumn.IsPrimaryKey)
                            EnsureColumnTypeIsNotReferencedByForeignKeyLocked(current, currentColumn);
                    }

                    var updated = current.WithAlteredColumn(
                        columnName,
                        dataType,
                        isNullable,
                        defaultExpressionSql,
                        decimalPrecision,
                        decimalScale,
                        hasExplicitDecimalDeclaration);
                    if (changeStringLength)
                        updated = updated.WithColumnLength(columnName, stringLength);
                    var store = OpenStoreLocked(current);
                    TableColumn updatedColumn = updated.TryGetColumn(columnName)!;
                    if (currentColumn.IsPrimaryKey && (changesType
                        || currentColumn.DecimalPrecision != updatedColumn.DecimalPrecision
                        || currentColumn.DecimalScale != updatedColumn.DecimalScale
                        || currentColumn.HasExplicitDecimalDeclaration != updatedColumn.HasExplicitDecimalDeclaration))
                    {
                        ApplyPrimaryKeySchemaMigrationLocked(current, updated,
                            (_, row) =>
                            {
                                var values = row.Values.ToArray();
                                if (changesType && values[currentColumn.Ordinal] is not null)
                                    values[currentColumn.Ordinal] = convertValue!(values[currentColumn.Ordinal]);
                                return values;
                            }, validateDecimalValues);
                        return;
                    }
                    if (!changesType)
                    {
                        if (currentColumn.IsNullable && !isNullable || validateDecimalValues is not null
                            || currentColumn.StringLength != updated.TryGetColumn(columnName)!.StringLength)
                            store.ValidateExistingRows(updated, validateDecimalValues);
                        ApplyMetadataSchemaLocked(current, updated, store);
                        return;
                    }

                    ApplySchemaTransformLocked(
                        current,
                        updated,
                        store,
                        (_, row) =>
                        {
                            var values = row.Values.ToArray();
                            if (changesType && values[currentColumn.Ordinal] is not null)
                                values[currentColumn.Ordinal] = convertValue!(values[currentColumn.Ordinal]);
                            return values;
                        },
                        (targetSchema, values) =>
                        {
                            ValidateAlteredRowCheckConstraints(targetSchema, values);
                            validateDecimalValues?.Invoke(targetSchema, values);
                        });
                }
        });
    }

    /// <summary>删除关系表列，并重写已有行以移除对应值。</summary>
    /// <param name="tableName">目标表名。</param>
    /// <param name="columnName">待删除列名。</param>
    public void AlterTableDropColumn(string tableName, string columnName)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var dropped = current.TryGetColumn(columnName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 中不存在列 '{columnName}'。");
                    var updated = current.WithoutColumn(columnName);
                    var store = OpenStoreLocked(current);
                    ApplySchemaTransformLocked(current, updated, store, (oldSchema, row) =>
                    {
                        var values = new object?[updated.Columns.Count];
                        var target = 0;
                        foreach (var column in oldSchema.Columns)
                        {
                            if (column.Ordinal == dropped.Ordinal)
                                continue;
                            values[target++] = row.Values[column.Ordinal];
                        }

                        return values;
                    });
                }
        });
    }

    /// <summary>重命名关系表列并同步更新持久化 schema。</summary>
    /// <param name="tableName">目标表名。</param>
    /// <param name="oldColumnName">原列名。</param>
    /// <param name="newColumnName">新列名。</param>
    public void AlterTableRenameColumn(string tableName, string oldColumnName, string newColumnName)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentException.ThrowIfNullOrWhiteSpace(oldColumnName);
            ArgumentException.ThrowIfNullOrWhiteSpace(newColumnName);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(tableName, "ALTER TABLE");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    ApplyColumnRenameLocked(current, oldColumnName, newColumnName);
                }
        });
    }

    /// <summary>重命名关系表及其 rowstore 目录。</summary>
    /// <param name="oldName">原表名。</param>
    /// <param name="newName">新表名。</param>
    public void RenameTable(string oldName, string newName)
    {
        TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(oldName);
            ArgumentException.ThrowIfNullOrWhiteSpace(newName);
            lock (_schemaSync)
                lock (_sync)
                {
                    _schemaMutationGuard?.Invoke(oldName, "ALTER TABLE RENAME");
                    _nameAvailabilityGuard?.Invoke(newName, "table");
                    ThrowIfDisposed();
                    var current = _catalog.TryGet(oldName)
                        ?? throw new InvalidOperationException($"table '{oldName}' 不存在。");
                    if (string.Equals(oldName, newName, StringComparison.Ordinal))
                        throw new InvalidOperationException($"table '{newName}' 已存在。");
                    if (_catalog.Snapshot().Any(existing =>
                        !string.Equals(existing.Name, oldName, StringComparison.Ordinal)
                        && string.Equals(existing.Name, newName, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"table '{newName}' 已存在。");
                    EnsureTableIsNotReferencedByForeignKeyLocked(current.ObjectName, "重命名");
                    OpenStoreLocked(current).EnsureNoOnlineIndexBuild();

                    var updated = current.WithName(newName);
                    var oldDirectory = TableDirectory(oldName);
                    var newDirectory = TableDirectory(newName);
                    if (Directory.Exists(newDirectory))
                        throw new InvalidOperationException($"table '{newName}' 的 rowstore 目录已存在。");

                    var oldObjectName = current.ObjectName;
                    var newObjectName = updated.ObjectName;
                    _stores.TryGetValue(oldObjectName, out TableStore? existingStore);
                    using IDisposable? statisticsPause = existingStore?.PauseAutomaticStatisticsRefreshForRename();
                    existingStore?.Dispose();
                    _stores.Remove(oldObjectName);

                    _catalog.Remove(oldName);
                    _catalog.Add(updated);
                    object stableLockToken = _tableLockTokens.GetValueOrDefault(oldObjectName) ?? new object();
                    _tableLockTokens.Remove(oldObjectName);
                    _tableLockTokens[newObjectName] = stableLockToken;
                    try
                    {
                        if (Directory.Exists(oldDirectory))
                            Directory.Move(oldDirectory, newDirectory);
                        PersistCatalogLocked();
                        _ = OpenStoreLocked(updated);
                    }
                    catch
                    {
                        if (Directory.Exists(newDirectory) && !Directory.Exists(oldDirectory))
                            Directory.Move(newDirectory, oldDirectory);
                        _catalog.Remove(newName);
                        _catalog.LoadExisting(current);
                        _tableLockTokens.Remove(newObjectName);
                        _tableLockTokens[oldObjectName] = stableLockToken;
                        PersistCatalogLocked();
                        _ = OpenStoreLocked(current);
                        throw;
                    }
                }
        });
    }

    /// <summary>
    /// 从关系表主数据重建指定二级索引。
    /// </summary>
    /// <param name="tableName">表名。</param>
    /// <param name="indexName">索引名。</param>
    /// <returns>重建后的索引声明。</returns>
    public TableIndex RebuildIndex(string tableName, string indexName)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
            ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
            lock (_schemaSync)
                lock (_sync)
                {
                    ThrowIfDisposed();
                    var schema = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var index = schema.TryGetIndex(indexName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 中索引 '{indexName}' 不存在。");
                    OpenStoreLocked(schema).ApplySchema(schema);
                    return index;
                }
        });
    }

    /// <summary>
    /// 删除关系表 schema 与 rowstore 目录。
    /// </summary>
    /// <param name="name">表名。</param>
    /// <returns>存在并删除时返回 true。</returns>
    public bool Drop(string name)
        => Drop(new TableObjectName(name));

    /// <summary>按完整关系表身份删除 schema 与 rowstore。</summary>
    public bool Drop(TableObjectName name)
    {
        if (TemporaryManager(name) is { } temporary)
            return temporary.Drop(name);
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            lock (_schemaSync)
            {
                SchemaMutationLockAcquiredTestHook?.Invoke("DROP TABLE");
                lock (_sync)
                {
                    if (name.IsDefaultSchema)
                        _schemaMutationGuard?.Invoke(name.Name, "DROP TABLE");
                    ThrowIfDisposed();
                    TableSchema? existingSchema = _catalog.TryGet(name);
                    if (existingSchema is null)
                        return false;
                    TableObjectName objectName = existingSchema.ObjectName;
                    EnsureTableIsNotReferencedByForeignKeyLocked(objectName, "删除", ignoreSelfReferences: true);
                    _ = _catalog.Remove(name);
                    _tableLockTokens.Remove(objectName);

                    if (_stores.Remove(objectName, out var store))
                        store.Dispose();

                    PersistCatalogLocked();
                    string tableDirectory = TableDirectory(objectName);
                    long? sharedStorageId = TryGetSharedStorageId(tableDirectory);
                    if (Directory.Exists(tableDirectory))
                        Directory.Delete(tableDirectory, recursive: true);
                    ReleaseSharedStorage(sharedStorageId);

                    return true;
                }
            }
        });
    }

    /// <summary>
    /// 在同一数据库内提交多表 DML 轻事务；通过同步恢复日志撤销未完成的跨表提交。
    /// </summary>
    /// <remarks>
    /// 多表事务先同步 before-images，再写入并同步各表 WAL，最后同步完成标记。
    /// 重启时，在开放关系表访问前撤销没有完整完成标记的事务；单表仍复用原子 KV batch。
    /// </remarks>
    /// <param name="mutationsByTable">按表名分组的行变更。</param>
    /// <returns>实际影响的行数。</returns>
    public int ApplyTransaction(IReadOnlyDictionary<string, IReadOnlyList<TableRowMutation>> mutationsByTable)
        => ApplyTransaction(
            mutationsByTable.ToDictionary(
                static pair => new TableObjectName(pair.Key),
                static pair => pair.Value,
                TableObjectName.ExactComparer),
            metrics: null);

    /// <summary>按完整关系表身份提交多表 DML。</summary>
    public int ApplyTransaction(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable)
        => ApplyTransaction(mutationsByTable, metrics: null);

    /// <summary>
    /// 在表管理器互斥锁内执行读改写操作，供需要把候选扫描与提交组成单个原子步骤的 SQL DML 使用。
    /// </summary>
    /// <typeparam name="TResult">操作结果类型。</typeparam>
    /// <param name="action">需要在锁内执行的操作。</param>
    /// <param name="maxWaitersPerRow">普通单行更新的同一行排队上限，0 表示关闭。</param>
    /// <param name="maxUpdateLockWaitersPerDatabase">普通更新按库等待行锁的总上限，空值表示关闭。</param>
    /// <returns>操作返回值。</returns>
    internal TResult ExecuteLocked<TResult>(Func<TResult> action, int maxWaitersPerRow = 0,
        int? maxUpdateLockWaitersPerDatabase = null)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            ArgumentNullException.ThrowIfNull(action);
            long lockWait = SonnetDbMeter.StartLockWaitTiming();
            lock (_sync)
            {
                SonnetDbMeter.RecordTableManagerLockWait(lockWait);
                ThrowIfDisposed();
                return action();
            }
        }, maxWaitersPerRow, maxUpdateLockWaitersPerDatabase);
    }

    /// <summary>有界等待提交锁，允许调用方在等待及取得锁后检查取消和提交期限。</summary>
    internal TResult ExecuteCommitLocked<TResult>(Func<TResult> action, Action checkCancellationAndDeadline)
    {
        return TableLockOperation.Run(RowLocks, () =>
        {
            if (SqlTransactionContext.Current is { DeferredTriggerCount: > 0 })
                TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentNullException.ThrowIfNull(action);
            ArgumentNullException.ThrowIfNull(checkCancellationAndDeadline);
            const int maximumWaitMilliseconds = 120_000;
            long lockWait = SonnetDbMeter.StartLockWaitTiming();
            long started = Stopwatch.GetTimestamp();
            bool lockTaken = false;
            try
            {
                for (int attempt = 0; attempt < 2_401; attempt++)
                {
                    checkCancellationAndDeadline();
                    int remainingMilliseconds = maximumWaitMilliseconds
                        - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (remainingMilliseconds <= 0)
                        break;
                    Monitor.TryEnter(_sync, Math.Min(50, remainingMilliseconds), ref lockTaken);
                    if (!lockTaken)
                        continue;
                    SonnetDbMeter.RecordTableManagerLockWait(lockWait);
                    checkCancellationAndDeadline();
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= maximumWaitMilliseconds)
                        break;
                    ThrowIfDisposed();
                    return action();
                }

                throw new RoutineExecutionException(RoutineErrorCodes.CommitTimeout,
                    "事务提交锁等待超时，尚未开始持久化。");
            }
            finally
            {
                if (lockTaken) Monitor.Exit(_sync);
            }
        });
    }

    /// <summary>把级联删除和 SET NULL 的新增行变更加入延迟触发器可读取的事务 overlay。</summary>
    internal void ExpandDeferredCascades(SqlTransactionContext transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        lock (_sync)
        {
            ThrowIfDisposed();
            transaction.ThrowIfCompleted();
            transaction.ValidateMutationSchemas(Catalog);
            CheckCascadeExecution(transaction);
            var original = transaction.SnapshotTableMutations();
            var expanded = ExpandCascadeDeletesLocked(original, metrics: null, transaction);
            foreach (var (tableName, mutations) in expanded)
            {
                CheckCascadeExecution(transaction);
                int originalCount = original.TryGetValue(tableName, out var previous) ? previous.Count : 0;
                bool hasRewrittenMutation = false;
                if (previous is not null)
                {
                    int compareCount = Math.Min(previous.Count, mutations.Count);
                    for (int index = 0; index < compareCount; index++)
                    {
                        if (!ReferenceEquals(previous[index], mutations[index]))
                        {
                            hasRewrittenMutation = true;
                            break;
                        }
                    }
                }
                if (mutations.Count == originalCount
                    && !mutations.Any(static mutation => mutation.IsGeneratedCascadeSetNull)
                    && !hasRewrittenMutation)
                    continue;
                var schema = _catalog.TryGet(tableName)
                    ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                for (int index = 0; index < mutations.Count; index++)
                {
                    CheckCascadeExecution(transaction);
                    // A child row can have more than one SET NULL foreign key pointing at
                    // the same deleted parent. Cascade expansion merges those actions into
                    // the existing generated mutation, so replay the merged mutation too;
                    // appending only rows beyond the old count would leave the first action
                    // in the transaction overlay and fail the final FK check on COMMIT.
                    bool wasRewritten = previous is not null
                        && index < previous.Count
                        && !ReferenceEquals(previous[index], mutations[index]);
                    if (index >= originalCount || mutations[index].IsGeneratedCascadeSetNull || wasRewritten)
                        transaction.AddOrMergeTableMutation(schema, mutations[index]);
                }
            }
        }
    }

    /// <summary>
    /// 在同一个 TableManager 临界区内取得多张表的稳定读快照。
    /// SQL 多表提交无法穿过捕获窗口，返回后读取仅持有各 rowstore 的不可变 KV lease。
    /// </summary>
    internal IReadOnlyDictionary<TableObjectName, TableReadBinding> AcquireReadSnapshots(
        IEnumerable<TableObjectName> tableNames)
    {
        ArgumentNullException.ThrowIfNull(tableNames);
        TableObjectName[] names = tableNames
            .Distinct(TableObjectName.ExactComparer)
            .OrderBy(static name => name.SchemaName, StringComparer.Ordinal)
            .ThenBy(static name => name.Name, StringComparer.Ordinal)
            .ToArray();

        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        lock (_sync)
        {
            SonnetDbMeter.RecordTableManagerLockWait(lockWait);
            ThrowIfDisposed();
            var stores = new List<(TableObjectName Name, TableStore Store)>(names.Length);
            foreach (TableObjectName name in names)
            {
                SqlTransactionContext.Current?.CheckCommitDeadline();
                stores.Add((name, OpenReadSourceLocked(name)));
            }

            var bindings = new Dictionary<TableObjectName, TableReadBinding>(names.Length, TableObjectName.ExactComparer);
            int locksHeld = 0;
            try
            {
                foreach ((TableObjectName _, TableStore store) in stores)
                {
                    store.EnterReadLock();
                    locksHeld++;
                }
                foreach ((TableObjectName name, TableStore store) in stores)
                {
                    SqlTransactionContext.Current?.CheckCommitDeadline();
                    bindings.Add(name, new TableReadBinding(store, store.AcquireTableReadSnapshot()));
                }
                return bindings;
            }
            catch
            {
                foreach (TableReadBinding binding in bindings.Values)
                    binding.Snapshot.Dispose();
                throw;
            }
            finally
            {
                for (int index = locksHeld - 1; index >= 0; index--)
                    Monitor.Exit(stores[index].Store.SynchronizationRoot);
            }
        }
    }

    internal IReadOnlyDictionary<string, TableReadBinding> AcquireReadSnapshots(IEnumerable<string> tableNames)
    {
        ArgumentNullException.ThrowIfNull(tableNames);
        var pairs = tableNames.Select(static name => new TableObjectName(name)).ToArray();
        return AcquireReadSnapshots(pairs).ToDictionary(
            static pair => pair.Key.Name,
            static pair => pair.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// 通过 table/keyspace generation 快速清空整表。存在入站外键时拒绝，避免绕过引用约束或级联语义。
    /// </summary>
    /// <param name="name">关系表名称。</param>
    /// <returns>切换前的关系行数。</returns>
    public int Truncate(string name)
    {
        if (TemporaryManager(name) is { } temporary)
            return temporary.Truncate(name);
        return TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);

            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            lock (_sync)
            {
                ThrowIfDisposed();
                var schema = _catalog.TryGet(name)
                    ?? throw new InvalidOperationException($"table '{name}' 不存在。");
                if (HasInboundForeignKeyLocked(name))
                {
                    throw new InvalidOperationException(
                        $"table '{name}' 被外键引用，TRUNCATE 不允许绕过引用约束；请使用 DELETE 触发既有级联/限制语义。");
                }

                return OpenStoreLocked(schema).Truncate().Rows;
            }
        });
    }

    /// <summary>无入站外键时尝试 generation 快速清表，供 DELETE WHERE TRUE 使用。</summary>
    internal bool TryTruncateFast(string name, out int rows)
    {
        if (TemporaryManager(name) is { } temporary)
            return temporary.TryTruncateFast(name, out rows);
        int affected = 0;
        bool truncated = TableLockOperation.Run(RowLocks, () =>
        {
            TableLockOperation.Require(RowLocks, [TableRowLockManager.Resource.DatabaseExclusive], retain: false);
            return TryTruncateFastLocked(name, out affected);
        });
        rows = affected;
        return truncated;
    }

    private bool TryTruncateFastLocked(string name, out int rows)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var schema = _catalog.TryGet(name)
                ?? throw new InvalidOperationException($"table '{name}' 不存在。");
            if (HasInboundForeignKeyLocked(name))
            {
                rows = 0;
                return false;
            }

            rows = OpenStoreLocked(schema).Truncate().Rows;
            return true;
        }
    }

    internal int CleanupPendingFiles(int maxFilesPerTable)
        => CleanupPendingFilesWithResult(maxFilesPerTable).ProcessedEntries;

    internal KvCleanupRoundResult CleanupPendingFilesWithResult(int maxFilesPerTable)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            DiscoverCleanupTablesLocked();

            KvCleanupRoundResult result = KvCleanupRoundResult.Empty;
            foreach (var (name, store) in _stores)
            {
                if (File.Exists(Path.Combine(TableDirectory(name), KvCleanupManifest.FileName)))
                    result += store.CleanupPendingFilesWithResult(maxFilesPerTable);
            }
            return result;
        }
    }

    internal KvCleanupRoundResult GetCleanupStatusOpened()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            DiscoverCleanupTablesLocked();
            KvCleanupRoundResult result = KvCleanupRoundResult.Empty;
            foreach (var (name, store) in _stores)
            {
                if (!File.Exists(Path.Combine(TableDirectory(name), KvCleanupManifest.FileName)))
                    continue;
                KvCleanupStatus status = store.GetCleanupStatus();
                result += new KvCleanupRoundResult(0, 0, 0, status.PendingFiles, status.PendingBytes);
            }
            return result;
        }
    }

    /// <summary>
    /// 在同一数据库内提交多表 DML，并记录级联删除查找路径的内部性能计数。
    /// </summary>
    /// <param name="mutationsByTable">按表名分组的行变更。</param>
    /// <param name="metrics">级联删除展开阶段的执行计数。</param>
    /// <returns>实际影响的行数。</returns>
    internal int ApplyTransaction(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable,
        CascadeDeleteExecutionMetrics? metrics)
        => ApplyTransactionCore(mutationsByTable, metrics, includeFinalRows: false, out _);

    internal int ApplyTransaction(
        IReadOnlyDictionary<string, IReadOnlyList<TableRowMutation>> mutationsByTable,
        CascadeDeleteExecutionMetrics? metrics)
        => ApplyTransaction(
            mutationsByTable.ToDictionary(
                static pair => new TableObjectName(pair.Key),
                static pair => pair.Value,
                TableObjectName.ExactComparer),
            metrics);

    /// <summary>提交多表 DML，并返回准备阶段生成且实际提交的最终行快照。</summary>
    internal int ApplyTransaction(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable,
        out IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> finalRows)
        => ApplyTransactionCore(mutationsByTable, metrics: null, includeFinalRows: true, out finalRows);

    internal int ApplyTransaction(
        IReadOnlyDictionary<string, IReadOnlyList<TableRowMutation>> mutationsByTable,
        out IReadOnlyDictionary<string, IReadOnlyList<TableRow>> finalRows)
    {
        var pairs = mutationsByTable.ToDictionary(
            static pair => new TableObjectName(pair.Key),
            static pair => pair.Value,
            TableObjectName.ExactComparer);
        int affected = ApplyTransaction(pairs, out var pairRows);
        finalRows = pairRows.ToDictionary(
            static pair => pair.Key.Name,
            static pair => pair.Value,
            StringComparer.Ordinal);
        return affected;
    }

    /// <summary>普通 SQL INSERT 尝试在管理锁外准备独立表批次，提交仍进入原有原子发布流程。</summary>
    internal int ApplySqlInsert(TableSchema schema, IReadOnlyList<TableRowMutation> mutations,
        RoutineManager routines, bool includeFinalRows,
        out IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> finalRows)
    {
        var byTable = new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer)
        {
            [schema.ObjectName] = mutations,
        };
        TableStore.InsertPreparation? insert = null;
        if (SqlTransactionContext.Current is null && mutations.Count != 0
            && schema.PrimaryKey.Count != 0 && schema.AutoIncrementColumn is null
            && !schema.Indexes.Any(static index => index.IsUnique)
            && schema.ForeignKeys.Count == 0 && schema.CheckConstraints.Count == 0
            && !_catalog.IsForeignKeyPrincipal(schema.ObjectName) && TemporaryManager(schema.ObjectName) is null)
        {
            var store = Open(schema.ObjectName);
            if (schema.Indexes.Count == 0 || store.SharedStore is not null)
                insert = store.PrepareInsertBeforePublication(schema, mutations, routines);
        }
        return ApplyTransactionCore(byTable, null, includeFinalRows, out finalRows, insert);
    }

    private int ApplyTransactionCore(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable,
        CascadeDeleteExecutionMetrics? metrics,
        bool includeFinalRows,
        out IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> finalRows,
        TableStore.InsertPreparation? insert = null)
    {
        ArgumentNullException.ThrowIfNull(mutationsByTable);
        if (TemporaryMutationManager(mutationsByTable) is { } temporary)
            return temporary.ApplyTransactionCore(mutationsByTable, metrics, includeFinalRows, out finalRows);
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> rows = _emptyFinalRows;
        int affected = TableLockOperation.Run(RowLocks, () =>
            ApplyTransactionCoreLocked(mutationsByTable, metrics, includeFinalRows, out rows, insert));
        finalRows = rows;
        return affected;
    }

    private int ApplyTransactionCoreLocked(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable,
        CascadeDeleteExecutionMetrics? metrics,
        bool includeFinalRows,
        out IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRow>> finalRows,
        TableStore.InsertPreparation? insert)
    {
        ArgumentNullException.ThrowIfNull(mutationsByTable);
        if (mutationsByTable.Count == 0)
        {
            finalRows = _emptyFinalRows;
            return 0;
        }

        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        lock (_sync)
        {
            SonnetDbMeter.RecordTableManagerLockWait(lockWait);
            ThrowIfDisposed();
            if (insert is not null)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                TableObjectName name = insert.Schema.ObjectName;
                if (!ReferenceEquals(_catalog.TryGet(name), insert.Schema)
                    || !ReferenceEquals(_stores.GetValueOrDefault(name), insert.Store)
                    || insert.Routines.FindTriggers(name.Name, SqlTriggerEvent.Insert).Count != 0)
                    throw TableStore.MutationTargetChanged(insert.Schema, SqlTriggerEvent.Insert);
            }
            // 在准备 batch 之前展开 ON DELETE CASCADE：递归把所有引用了被删父行的级联子行加入待删队列，
            // 这样后续 ValidatePrincipalDeletesLocked 看到子行已被该事务删除，不会误报外键违反。
            var expandedMutations = ExpandCascadeDeletesLocked(mutationsByTable, metrics);
            foreach (var (tableName, mutations) in expandedMutations)
            {
                var schema = _catalog.TryGet(tableName)
                    ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                foreach (var mutation in mutations)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    if (mutation.NewValues is not null)
                    {
                        DecimalDeclarationValidator.ValidateForWrite(schema, mutation.NewValues);
                        if (schema.PrimaryKey.Count != 0 && mutation.PrimaryKeyValues is not null
                            && !TableKeyCodec.EncodePrimaryKeyValues(schema, mutation.PrimaryKeyValues).AsSpan()
                                .SequenceEqual(TableKeyCodec.EncodePrimaryKey(schema, mutation.NewValues)))
                            ValidatePrimaryKeyUpdate(tableName.Name);
                    }
                }
            }
            var prepared = new Dictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)>(TableObjectName.ExactComparer);
            var lockedStores = new List<TableStore>(expandedMutations.Count);
            try
            {
                foreach (TableObjectName tableName in expandedMutations.Keys
                    .OrderBy(static name => name.SchemaName, StringComparer.Ordinal)
                    .ThenBy(static name => name.Name, StringComparer.Ordinal))
                {
                    var schema = _catalog.TryGet(tableName)
                        ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
                    var store = OpenStoreLocked(schema);
                    Monitor.Enter(store.SynchronizationRoot);
                    lockedStores.Add(store);
                }
                var batch = insert?.Store.RecheckInsertLocked(insert);
                if (insert is not null && batch is not null && expandedMutations.Count == 1
                    && !_catalog.IsForeignKeyPrincipal(insert.Schema.ObjectName))
                {
                    prepared.Add(insert.Schema.ObjectName, (insert.Store, batch));
                }
                else
                {
                    var lockedMutations = new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer);
                    foreach (var (tableName, mutations) in expandedMutations)
                        lockedMutations.Add(tableName, _stores[tableName].PrepareLockingMutations(mutations));
                    foreach (var (tableName, mutations) in lockedMutations)
                    {
                        var store = _stores[tableName];
                        prepared.Add(tableName, (store, store.PrepareBatch(mutations)));
                    }
                }
                ValidateCheckConstraintsLocked(prepared);
                ValidateForeignKeysLocked(prepared);

                KvLsmStore? sharedStore = prepared.Values.First().Store.SharedStore;
                if (sharedStore is not null && prepared.Values.All(entry => ReferenceEquals(entry.Store.SharedStore, sharedStore)))
                {
                    var batches = insert is not null && prepared.Count == 1
                        ? new[] { insert.Store.PrepareSharedInsertLocked(prepared[insert.Schema.ObjectName].Batch, insert) }
                        : prepared.Values.Select(static entry => entry.Store.PrepareSharedBatch(entry.Batch)).ToArray();
                    bool multiple = prepared.Values.Count(static entry => entry.Batch.AffectedRows > 0) > 1;
                    // Shared commits have no intermediate per-table durable state. These pre-commit
                    // boundaries remain useful for cancellation/failure tests before the single WAL append.
                    foreach (TableObjectName tableName in prepared.Keys)
                        ApplyTransactionAfterTableTestHook?.Invoke(DisplayName(tableName));
                    if (multiple)
                        ApplyTransactionBeforeCompleteTestHook?.Invoke();
                    SqlExecutor.ThrowIfCancellationRequested();
                    SqlTransactionContext.Current?.CheckCommitDeadline();
                    bool committed = false;
                    try
                    {
                        KvKeyspace.ApplySharedTransaction(batches, SqlQueryResources.Current?.CancellationToken ?? default);
                        committed = true;
                        foreach (var entry in prepared.Values)
                            entry.Store.PublishSharedBatch(entry.Batch);
                        if (multiple)
                            ApplyTransactionAfterCompleteTestHook?.Invoke();
                    }
                    catch (Exception failure) when (committed || sharedStore.Engine.Fault is not null)
                    {
                        _transactionFailure = failure;
                        foreach (var store in _stores.Values)
                            store.InvalidateTransaction(failure);
                        throw new TableTransactionRecoveryException("共享关系事务提交结果未知，必须关闭并重新打开数据库完成恢复。", failure);
                    }
                    finalRows = includeFinalRows
                        ? prepared.ToDictionary(static pair => pair.Key, static pair => pair.Value.Batch.FinalRows, TableObjectName.ExactComparer)
                        : _emptyFinalRows;
                    return prepared.Values.Sum(static entry => entry.Batch.AffectedRows);
                }

                bool journaled = prepared.Values.Count(static entry => entry.Batch.AffectedRows > 0) > 1;
                var undoTables = journaled
                    ? prepared.Values.Select(static entry => entry.Store.CaptureTransactionUndo(entry.Batch)).ToArray()
                    : [];
                if (journaled)
                    TableTransactionJournal.Prepare(TransactionJournalPath, undoTables);
                var applied = new List<(TableStore Store, TableStore.PreparedTableBatch Batch)>(prepared.Count);
                var affected = 0;
                bool completing = false;
                try
                {
                    foreach (var (tableName, entry) in prepared)
                    {
                        affected += entry.Store.ApplyPreparedBatch(entry.Batch);
                        applied.Add(entry);
                        ApplyTransactionAfterTableTestHook?.Invoke(DisplayName(tableName));
                    }
                    if (journaled)
                    {
                        foreach (var entry in prepared.Values) entry.Store.SyncTransactionWal();
                        ApplyTransactionBeforeCompleteTestHook?.Invoke();
                        completing = true;
                        TableTransactionJournal.Complete(TransactionJournalPath);
                        ApplyTransactionAfterCompleteTestHook?.Invoke();
                    }
                }
                catch (Exception commitFailure)
                {
                    if (completing)
                    {
                        // 完成标记的 fsync 失败可能已持久化提交决定，不能再写相反的补偿。
                        _transactionFailure = commitFailure;
                        foreach (var store in _stores.Values) store.InvalidateTransaction(commitFailure);
                        throw new TableTransactionRecoveryException("关系事务提交结果未知，必须关闭并重新打开数据库完成恢复。", commitFailure);
                    }
                    try
                    {
                        if (journaled)
                        {
                            foreach (var undo in undoTables)
                                prepared[undo.TableObjectName].Store.RestoreTransactionUndo(undo);
                            TableTransactionJournal.Complete(TransactionJournalPath);
                        }
                        else
                        {
                            for (int i = applied.Count - 1; i >= 0; i--)
                                applied[i].Store.RollbackPreparedBatch(applied[i].Batch);
                        }
                    }
                    catch (Exception rollbackFailure)
                    {
                        _transactionFailure = rollbackFailure;
                        foreach (var store in _stores.Values) store.InvalidateTransaction(rollbackFailure);
                        throw new TableTransactionRecoveryException("关系事务回滚失败，必须关闭并重新打开数据库完成恢复。",
                            new AggregateException(commitFailure, rollbackFailure));
                    }
                    throw;
                }

                finalRows = includeFinalRows
                    ? prepared.ToDictionary(
                        static pair => pair.Key,
                        static pair => pair.Value.Batch.FinalRows,
                        TableObjectName.ExactComparer)
                    : _emptyFinalRows;
                return affected;
            }
            finally
            {
                for (int index = lockedStores.Count - 1; index >= 0; index--)
                    Monitor.Exit(lockedStores[index].SynchronizationRoot);
            }
        }
    }

    /// <summary>
    /// 打开已存在的关系表。
    /// </summary>
    /// <param name="name">表名。</param>
    public TableStore Open(string name)
        => Open(new TableObjectName(name));

    /// <summary>按完整身份打开已存在的关系表。</summary>
    /// <param name="objectName">schema 与表名组成的身份。</param>
    public TableStore Open(TableObjectName objectName)
    {
        if (TemporaryManager(objectName) is { } temporary)
            return temporary.Open(objectName);
        lock (_sync)
        {
            ThrowIfDisposed();
            var schema = _catalog.TryGet(objectName)
                ?? throw new InvalidOperationException($"table {objectName} 不存在。");
            return OpenStoreLocked(schema);
        }
    }

    /// <summary>
    /// 尝试打开关系表。
    /// </summary>
    /// <param name="name">表名。</param>
    public TableStore? TryOpen(string name)
        => TryOpen(new TableObjectName(name));

    internal TableStore? TryGetOpened(TableObjectName name)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _stores.GetValueOrDefault(name);
        }
    }

    /// <summary>按完整身份尝试打开关系表。</summary>
    /// <param name="objectName">schema 与表名组成的身份。</param>
    public TableStore? TryOpen(TableObjectName objectName)
    {
        if (TemporaryManager(objectName) is { } temporary)
            return temporary.TryOpen(objectName);
        lock (_sync)
        {
            ThrowIfDisposed();
            var schema = _catalog.TryGet(objectName);
            return schema is null ? null : OpenStoreLocked(schema);
        }
    }

    /// <summary>
    /// 打开 catalog 中已有的关系表，使索引恢复、行数统计和状态加载在业务流量进入前完成。
    /// </summary>
    /// <param name="cancellationToken">在两张表之间停止后续预热的取消令牌。</param>
    /// <param name="maxDegreeOfParallelism">不同关系表允许同时执行冷开的最大数量。</param>
    /// <returns>本轮确认已打开的关系表名称。</returns>
    public IReadOnlyList<string> WarmUpAll(
        CancellationToken cancellationToken = default,
        int maxDegreeOfParallelism = 1)
        => WarmUpAll(cancellationToken, maxDegreeOfParallelism, onTableWarmed: null);

    /// <summary>按指定并发冷开全部关系表，并向调用方报告已经完成的单表。</summary>
    /// <param name="cancellationToken">在两张表之间停止后续预热的取消令牌。</param>
    /// <param name="maxDegreeOfParallelism">不同关系表允许同时执行冷开的最大数量。</param>
    /// <param name="onTableWarmed">完成回调；管理器锁仍被持有，不得重入表操作，且并行模式下须线程安全。</param>
    /// <returns>本轮确认已打开的关系表名称。</returns>
    public IReadOnlyList<string> WarmUpAll(
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism,
        Action<string>? onTableWarmed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDegreeOfParallelism);
        lock (_schemaSync)
            lock (_sync)
            {
                ThrowIfDisposed();
                IReadOnlyList<TableSchema> schemas = _catalog.Snapshot();
                var warmedTables = new List<string>(schemas.Count);
                var unopenedSchemas = new List<TableSchema>(schemas.Count);
                foreach (TableSchema catalogSchema in schemas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TableSchema? current = _catalog.TryGet(catalogSchema.ObjectName);
                    if (current is null)
                        continue;
                    warmedTables.Add(DisplayName(current.ObjectName));
                    if (_stores.ContainsKey(current.ObjectName))
                        continue;
                    unopenedSchemas.Add(current);
                }

                if (maxDegreeOfParallelism == 1 || unopenedSchemas.Count <= 1)
                {
                    foreach (TableSchema schema in unopenedSchemas)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        WarmUpBeforeOpenTestHook?.Invoke(schema.Name);
                        _ = OpenStoreLocked(schema);
                        // 逐表报告进度，调用方可以在长冷开期间更新 readiness；回调不应重入表管理器。
                        onTableWarmed?.Invoke(schema.Name);
                    }
                    return warmedTables;
                }

                // 管理器锁在整个阶段阻止查询和 DDL 观察半完成状态；各表目录相互独立，可安全并行恢复。
                var openedStores = new System.Collections.Concurrent.ConcurrentDictionary<TableObjectName, TableStore>(
                    TableObjectName.ExactComparer);
                try
                {
                    Parallel.ForEach(
                        unopenedSchemas,
                        new ParallelOptions
                        {
                            CancellationToken = cancellationToken,
                            MaxDegreeOfParallelism = maxDegreeOfParallelism,
                        },
                        schema =>
                        {
                            WarmUpBeforeOpenTestHook?.Invoke(schema.Name);
                            TableStore store = CreateStore(schema);
                            if (!openedStores.TryAdd(schema.ObjectName, store))
                            {
                                store.Dispose();
                                throw new InvalidOperationException($"table '{schema.Name}' 被重复安排启动预热。");
                            }

                            // 并行模式下回调可能并发执行，调用方必须自行保证回调状态线程安全。
                            onTableWarmed?.Invoke(schema.Name);
                        });

                    foreach (TableSchema schema in unopenedSchemas)
                        _stores.Add(schema.ObjectName, openedStores[schema.ObjectName]);
                    return warmedTables;
                }
                catch
                {
                    foreach (TableStore store in openedStores.Values)
                    {
                        try { store.Dispose(); } catch { }
                    }
                    throw;
                }
            }
    }

    /// <summary>
    /// 为所有关系表 rowstore 创建 KV 快照，确保备份可独立恢复最近写入。
    /// </summary>
    public IReadOnlyList<string> CheckpointAll()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var names = _catalog.Snapshot().Select(static s => s.Name).ToArray();
            foreach (string name in names)
                OpenStoreLocked(_catalog.TryGet(name)!).CreateSnapshot();
            return names;
        }
    }

    internal TResult ExecuteConsistentBackup<TResult>(Func<TResult> action)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var locked = new List<TableStore>();
            try
            {
                foreach (var schema in _catalog.Snapshot().OrderBy(static schema => schema.Name, StringComparer.Ordinal))
                {
                    var store = OpenStoreLocked(schema);
                    Monitor.Enter(store.SynchronizationRoot);
                    locked.Add(store);
                }
                return action();
            }
            finally
            {
                for (int index = locked.Count - 1; index >= 0; index--)
                    Monitor.Exit(locked[index].SynchronizationRoot);
            }
        }
    }

    /// <summary>
    /// 返回已打开关系表 active WAL 的逻辑长度总和，供 M39 基准读取未刷出的 WAL。
    /// </summary>
    internal long ActiveWalBytesForEvidence
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                long total = 0;
                // 共享 LSM 实例中的表共用一个 WAL，按文件路径去重，只计一次。
                var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (TableStore store in _stores.Values)
                {
                    if (counted.Add(store.ActiveWalPathForEvidence))
                        total = checked(total + store.ActiveWalLengthForEvidence);
                }
                return total;
            }
        }
    }

    /// <summary>返回当前已完成冷开的关系表数量，供恢复与启动回归测试观测。</summary>
    internal int OpenedStoreCountForEvidence
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                return _stores.Count;
            }
        }
    }

    /// <summary>
    /// 关闭所有已打开的关系表 rowstore。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            RowLocks.Dispose();
            DisposeStoresAndBudgetLocked();
        }
    }

    /// <summary>逐表尝试关闭并释放共享预算所有权，现有快照持有的 state 租约继续有效。</summary>
    private void DisposeStoresAndBudgetLocked()
    {
        List<Exception>? failures = null;
        try
        {
            foreach (var store in _stores.Values)
            {
                try
                {
                    store.Dispose();
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
        finally
        {
            _stores.Clear();
            try
            {
                CloseSharedStore();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
            // 只释放管理器所有权；预算在全部 state 与在途读取结束后才关闭信号量。
            _diskReadBudget.Dispose();
        }

        if (failures?.Count == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException("关闭关系表存储失败，所有表的关闭均已尝试。", failures);
    }

    private TableStore OpenStoreLocked(TableSchema schema)
    {
        if (_stores.TryGetValue(schema.ObjectName, out var existing))
            return existing;

        TableStore store = CreateStore(schema);
        _stores[schema.ObjectName] = store;
        return store;
    }

    /// <summary>打开单张关系表的独立 KV 存储；失败时释放已经取得的目录租约。</summary>
    private TableStore CreateStore(TableSchema schema)
    {
        string tableDirectory = TableDirectory(schema.ObjectName);
        var kv = OpenTableKeyspace(KeyspaceName(schema.ObjectName), tableDirectory);
        try
        {
            object token;
            // 并行预热线程共享身份目录；不能重取由等待这些线程的调用方持有的 _sync。
            lock (_tableLockTokens)
            {
                if (!_tableLockTokens.TryGetValue(schema.ObjectName, out object? existingToken))
                    _tableLockTokens.Add(schema.ObjectName, existingToken = new object());
                token = existingToken;
            }
            return new TableStore(schema, kv, _statisticsRefreshBudget)
            {
                RowLocks = RowLocks,
                RowLockIdentity = token,
            };
        }
        catch
        {
            try
            {
                kv.Dispose();
            }
            catch
            {
                // Preserve the table-open failure; a later open will retry WAL recovery.
            }
            throw;
        }
    }

    private string TableDirectory(string name) => TableDirectory(new TableObjectName(name));

    private string TableDirectory(TableObjectName objectName)
    {
        string path = Path.Combine(_rootDirectory, "rowstore");
        foreach (string segment in TableObjectNameCodec.EncodeStoragePath(objectName))
            path = Path.Combine(path, segment);
        return path;
    }

    private static string KeyspaceName(TableObjectName objectName)
        => objectName.IsDefaultSchema
            ? "table." + objectName.Name
            : "table.schema-v1." + Convert.ToHexString(TableObjectNameCodec.EncodeIdentity(objectName));

    private static string DisplayName(TableObjectName objectName)
        => objectName.IsDefaultSchema ? objectName.Name : objectName.ToString();

    private void PersistCatalogLocked()
        => TableSchemaCodec.Save(SchemaPath, _catalog.Snapshot());

    /// <summary>
    /// 在准备 batch 之前展开父行删除对子行的引用动作：从用户提交的纯 DELETE 出发，
    /// 沿 FK 链把引用了被删父行 PK 的子行按 ON DELETE 动作处理——CASCADE 追加删除（并继续沿链传播），
    /// SET NULL 追加"把子行外键列置空"的更新（不再传播）。
    /// 已经在事务里被用户显式修改或已计划删除的子行不会被重复加入；其它修改类型的 mutation 原样保留。
    /// </summary>
    private IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> ExpandCascadeDeletesLocked(
        IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutationsByTable,
        CascadeDeleteExecutionMetrics? metrics,
        SqlTransactionContext? transaction = null)
    {
        transaction ??= SqlTransactionContext.Current;
        CheckCascadeExecution(transaction);
        int generatedRows = 0;
        // 单批只读取一次 catalog，并预先建立 principal table -> referencing FK 的反向关系。
        // 后续 BFS 不再为每个父键重复复制 catalog 或遍历无关 schema。
        IReadOnlyList<TableSchema> schemas = _catalog.Snapshot();
        if (metrics is not null)
            metrics.CatalogSnapshotCount++;

        var schemasByName = new Dictionary<TableObjectName, TableSchema>(schemas.Count, TableObjectName.ExactComparer);
        foreach (var schema in schemas)
        {
            CheckCascadeExecution(transaction);
            schemasByName.Add(schema.ObjectName, schema);
        }

        var lookupsByPrincipal = new Dictionary<TableObjectName, List<CascadeForeignKeyLookup>>(TableObjectName.ExactComparer);
        foreach (var childSchema in schemas)
        {
            foreach (var fk in childSchema.ForeignKeys)
            {
                CheckCascadeExecution(transaction);
                if (fk.OnDelete is not (ForeignKeyAction.Cascade or ForeignKeyAction.SetNull))
                    continue;
                if (!schemasByName.TryGetValue(fk.PrincipalObjectName, out var principalSchema))
                    continue;
                if (!fk.PrincipalColumns.SequenceEqual(principalSchema.PrimaryKey, StringComparer.Ordinal))
                {
                    throw new NotSupportedException(
                        $"外键 '{fk.Name}' ON DELETE {(fk.OnDelete == ForeignKeyAction.Cascade ? "CASCADE" : "SET NULL")} 要求引用列顺序与父表 PRIMARY KEY 完全一致。");
                }

                TableIndex? index = childSchema.Indexes.FirstOrDefault(candidate =>
                    candidate.JsonPath is null
                    && candidate.Columns.SequenceEqual(fk.Columns, StringComparer.Ordinal));
                if (!lookupsByPrincipal.TryGetValue(fk.PrincipalObjectName, out var lookups))
                {
                    lookups = new List<CascadeForeignKeyLookup>();
                    lookupsByPrincipal.Add(fk.PrincipalObjectName, lookups);
                }
                lookups.Add(new CascadeForeignKeyLookup(principalSchema, childSchema, fk, index));
            }
        }
        if (lookupsByPrincipal.Count == 0)
            return mutationsByTable;

        // 构造可变工作集（保留 mutation 顺序），以及每表"已触及行"的 PK 集合（HEX 编码）：
        // pendingDeletePks 驱动删除去重与 CASCADE 的 BFS；touchedPks 额外覆盖用户显式修改与
        // SET NULL 置空，用来避免同一行在一个 batch 内被多次修改（PrepareBatch 会拒绝）。
        var working = new Dictionary<TableObjectName, List<TableRowMutation>>(TableObjectName.ExactComparer);
        var pendingDeletePks = new Dictionary<TableObjectName, HashSet<string>>(TableObjectName.ExactComparer);
        var touchedPks = new Dictionary<TableObjectName, HashSet<string>>(TableObjectName.ExactComparer);
        var generatedSetNullMutationIndices = new Dictionary<(TableObjectName Table, string Key), int>();
        var queue = new Queue<(TableObjectName Table, IReadOnlyList<object?> Pk)>();

        foreach (var (tableName, mutations) in mutationsByTable)
        {
            CheckCascadeExecution(transaction);
            if (!schemasByName.TryGetValue(tableName, out var schema))
                throw new InvalidOperationException($"table '{tableName}' 不存在。");
            var list = new List<TableRowMutation>(mutations);
            working[tableName] = list;
            var deletedSet = new HashSet<string>(StringComparer.Ordinal);
            pendingDeletePks[tableName] = deletedSet;
            var touchedSet = new HashSet<string>(StringComparer.Ordinal);
            touchedPks[tableName] = touchedSet;
            for (int mutationIndex = 0; mutationIndex < mutations.Count; mutationIndex++)
            {
                CheckCascadeExecution(transaction);
                var mutation = mutations[mutationIndex];
                if (mutation.PrimaryKeyValues is not null)
                {
                    byte[] pkBytes = TableRowIdentity.TargetKey(schema, mutation);
                    string pkText = Convert.ToHexString(pkBytes);
                    touchedSet.Add(pkText);
                    if (mutation.IsGeneratedCascadeSetNull && mutation.NewValues is not null)
                        generatedSetNullMutationIndices[(tableName, pkText)] = mutationIndex;
                    if (mutation.NewValues is null && deletedSet.Add(pkText) && schema.PrimaryKey.Count != 0)
                        queue.Enqueue((tableName, mutation.PrimaryKeyValues));
                }
            }
        }

        while (queue.Count > 0)
        {
            CheckCascadeExecution(transaction);
            var (parentTable, parentPk) = queue.Dequeue();
            if (!lookupsByPrincipal.TryGetValue(parentTable, out var lookups))
                continue;

            foreach (var lookup in lookups)
            {
                CheckCascadeExecution(transaction);
                var childSchema = lookup.ChildSchema;
                var fk = lookup.ForeignKey;
                var childStore = OpenStoreLocked(childSchema);
                var childDeleteSet = pendingDeletePks.TryGetValue(childSchema.ObjectName, out var existingDeleteSet)
                    ? existingDeleteSet
                    : pendingDeletePks[childSchema.ObjectName] = new HashSet<string>(StringComparer.Ordinal);
                var childTouchedSet = touchedPks.TryGetValue(childSchema.ObjectName, out var existingTouchedSet)
                    ? existingTouchedSet
                    : touchedPks[childSchema.ObjectName] = new HashSet<string>(StringComparer.Ordinal);
                var childList = working.TryGetValue(childSchema.ObjectName, out var existingList)
                    ? existingList
                    : working[childSchema.ObjectName] = new List<TableRowMutation>();

                foreach (var childRow in lookup.FindRows(childStore, parentPk, metrics, transaction))
                {
                    CheckCascadeExecution(transaction);
                    var childPk = ExtractPrimaryKeyValues(childSchema, childRow);
                    byte[] childPkBytes = childRow.PrimaryKey.ToArray();
                    string childPkText = Convert.ToHexString(childPkBytes);

                    if (fk.OnDelete == ForeignKeyAction.Cascade)
                    {
                        // 用户显式修改或删除的行由原 mutation 负责；若修改后仍引用父行，
                        // 后续 FK 校验会拒绝整批，不在展开阶段制造同一行的重复 mutation。
                        if (childTouchedSet.Contains(childPkText))
                        {
                            // 如果同一子行先因另一条 FK 生成了 SET NULL，而本条 FK
                            // 要求 CASCADE，则删除动作优先，不能留下部分置空的孤儿行。
                            if (generatedSetNullMutationIndices.TryGetValue(
                                (childSchema.ObjectName, childPkText), out int setNullIndex))
                            {
                                childList[setNullIndex] = new TableRowMutation(
                                    PrimaryKeyValues: childPk,
                                    NewValues: null)
                                {
                                    EncodedRowIdentity = childSchema.PrimaryKey.Count == 0
                                        ? childPkBytes : null,
                                };
                                generatedSetNullMutationIndices.Remove(
                                    (childSchema.ObjectName, childPkText));
                                if (childDeleteSet.Add(childPkText))
                                {
                                    CountGeneratedCascadeRow();
                                    if (childSchema.PrimaryKey.Count != 0)
                                        queue.Enqueue((childSchema.ObjectName, childPk));
                                }
                            }
                            continue;
                        }
                        if (!childDeleteSet.Add(childPkText))
                            continue;
                        CountGeneratedCascadeRow();
                        childTouchedSet.Add(childPkText);
                        childList.Add(new TableRowMutation(PrimaryKeyValues: childPk, NewValues: null)
                        { EncodedRowIdentity = childSchema.PrimaryKey.Count == 0 ? childPkBytes : null });
                        if (childSchema.PrimaryKey.Count != 0)
                            queue.Enqueue((childSchema.ObjectName, childPk));
                    }
                    else
                    {
                        // SET NULL：删除优先；同一子行上的多个 SET NULL 外键动作要
                        // 合并到同一个 mutation，而不能因 touched 集合去重而漏掉后续列。
                        if (childDeleteSet.Contains(childPkText)) continue;
                        bool hasGeneratedMutation = generatedSetNullMutationIndices.TryGetValue(
                            (childSchema.ObjectName, childPkText), out int existingIndex);
                        var nulledValues = hasGeneratedMutation
                            ? childList[existingIndex].NewValues!.ToArray()
                            : childRow.Values.ToArray();
                        foreach (var fkColumn in fk.Columns)
                        {
                            var column = childSchema.TryGetColumn(fkColumn)
                                ?? throw new InvalidOperationException($"外键 '{fk.Name}' 引用了未知列 '{fkColumn}'。");
                            nulledValues[column.Ordinal] = null;
                        }

                        if (hasGeneratedMutation)
                        {
                            childList[existingIndex] = childList[existingIndex] with
                            {
                                NewValues = nulledValues,
                                IsGeneratedCascadeSetNull = true,
                            };
                        }
                        else
                        {
                            if (!childTouchedSet.Add(childPkText)) continue;
                            CountGeneratedCascadeRow();
                            generatedSetNullMutationIndices[(childSchema.ObjectName, childPkText)] = childList.Count;
                            childList.Add(new TableRowMutation(PrimaryKeyValues: childPk, NewValues: nulledValues)
                            {
                                EncodedRowIdentity = childSchema.PrimaryKey.Count == 0 ? childPkBytes : null,
                                IsGeneratedCascadeSetNull = true,
                            });
                        }
                    }
                }
            }
        }

        var result = new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer);
        foreach (var (k, v) in working)
            result[k] = v;
        return result;

        void CountGeneratedCascadeRow()
        {
            if ((transaction?.IsExecutingDeferredTriggers == true || transaction?.IsSerializableCommitInProgress == true)
                && generatedRows >= 100_000)
                throw new RoutineExecutionException(RoutineErrorCodes.DeferredLimit,
                    "延迟触发器提交阶段的级联行数超过 100000 行预算。");
            generatedRows++;
        }
    }

    private static void CheckCascadeExecution(SqlTransactionContext? transaction)
    {
        SqlExecutor.ThrowIfCancellationRequested();
        transaction?.CheckCommitDeadline();
    }

    /// <summary>
    /// 表示单条反向外键关系在一次级联展开中的行查找器。
    /// </summary>
    private sealed class CascadeForeignKeyLookup
    {
        private Dictionary<byte[], List<TableRow>>? _fallbackRows;

        public CascadeForeignKeyLookup(
            TableSchema principalSchema,
            TableSchema childSchema,
            TableForeignKey foreignKey,
            TableIndex? index)
        {
            PrincipalSchema = principalSchema;
            ChildSchema = childSchema;
            ForeignKey = foreignKey;
            Index = index;
        }

        private TableSchema PrincipalSchema { get; }

        private TableIndex? Index { get; }

        public TableSchema ChildSchema { get; }

        public TableForeignKey ForeignKey { get; }

        /// <summary>
        /// 优先按完整 FK 列索引查找；未建索引时惰性扫描一次子表并按父主键编码分桶。
        /// </summary>
        public IReadOnlyList<TableRow> FindRows(
            TableStore childStore,
            IReadOnlyList<object?> parentPrimaryKey,
            CascadeDeleteExecutionMetrics? metrics,
            SqlTransactionContext? transaction)
        {
            CheckCascadeExecution(transaction);
            if (Index is not null)
            {
                if (metrics is not null)
                    metrics.PersistentIndexLookupCount++;
                return childStore.GetByIndex(Index, parentPrimaryKey);
            }

            if (_fallbackRows is null)
            {
                IReadOnlyList<TableRow> rows = childStore.Scan();
                if (metrics is not null)
                {
                    metrics.FallbackScanCount++;
                    metrics.FallbackDecodedRowCount += rows.Count;
                }

                _fallbackRows = new Dictionary<byte[], List<TableRow>>(KvKeyComparer.Instance);
                foreach (var row in rows)
                {
                    CheckCascadeExecution(transaction);
                    IReadOnlyList<object?>? values = ExtractForeignKeyValues(ChildSchema, row, ForeignKey);
                    if (values is null)
                        continue;

                    byte[] key = TableKeyCodec.EncodePrimaryKeyValues(PrincipalSchema, values);
                    if (!_fallbackRows.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<TableRow>();
                        _fallbackRows.Add(key, bucket);
                    }
                    bucket.Add(row);
                }
            }

            byte[] parentKey = TableKeyCodec.EncodePrimaryKeyValues(PrincipalSchema, parentPrimaryKey);
            return _fallbackRows.TryGetValue(parentKey, out var matches) ? matches : [];
        }
    }

    private void ValidateAddedForeignKeyLocked(TableSchema childSchema, TableForeignKey foreignKey)
    {
        var principalSchema = _catalog.TryGet(foreignKey.PrincipalObjectName)
            ?? throw new InvalidOperationException($"外键 '{foreignKey.Name}' 引用的表 '{foreignKey.PrincipalTable}' 不存在。");
        if (!foreignKey.PrincipalColumns.SequenceEqual(principalSchema.PrimaryKey, StringComparer.Ordinal))
            throw new NotSupportedException($"外键 '{foreignKey.Name}' 第一版仅支持引用被引用表 PRIMARY KEY。");

        var childStore = OpenStoreLocked(childSchema);
        var emptyPrepared = new Dictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)>(TableObjectName.ExactComparer);
        foreach (var row in childStore.Scan())
        {
            var keyValues = ExtractForeignKeyValues(childSchema, row, foreignKey);
            if (keyValues is null)
                continue;

            if (!PrincipalExistsAfterTransactionLocked(principalSchema, keyValues, emptyPrepared))
            {
                throw new TableConstraintException(
                    TableConstraintException.ForeignKeyViolation,
                    childSchema.Name,
                    foreignKey.Name,
                    $"外键 '{foreignKey.Name}' 冲突：table '{childSchema.Name}' 已有数据引用了不存在的 '{foreignKey.PrincipalTable}' 主键。");
            }
        }
    }

    private void ValidateAddedCheckConstraintLocked(
        TableSchema schema,
        TableCheckConstraint checkConstraint)
    {
        var store = OpenStoreLocked(schema);
        foreach (var row in store.Scan())
            ValidateCheckConstraintRow(schema, row, checkConstraint);
    }

    private static void ValidateCheckConstraintsLocked(
        IReadOnlyDictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)> prepared)
    {
        foreach (var entry in prepared.Values)
        {
            var schema = entry.Batch.Schema;
            foreach (var row in entry.Batch.FinalRows)
            {
                foreach (var checkConstraint in schema.CheckConstraints)
                    ValidateCheckConstraintRow(schema, row, checkConstraint);
            }
        }
    }

    private static void ValidateCheckConstraintRow(
        TableSchema schema,
        TableRow row,
        TableCheckConstraint checkConstraint)
    {
        if (TableSqlExecutor.EvaluateCheckConstraint(checkConstraint.Expression, schema, row.Values))
            return;

        throw new TableConstraintException(
            TableConstraintException.CheckViolation,
            schema.Name,
            checkConstraint.Name,
            $"检查约束 '{checkConstraint.Name}' 冲突：table '{schema.Name}' 的行不满足 CHECK ({checkConstraint.ExpressionSql})。");
    }

    private void ValidateForeignKeysLocked(
        IReadOnlyDictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)> prepared)
    {
        foreach (var (tableName, entry) in prepared)
        {
            var schema = entry.Batch.Schema;
            foreach (var row in entry.Batch.FinalRows)
            {
                foreach (var foreignKey in schema.ForeignKeys)
                    ValidateForeignKeyRowLocked(tableName, row, foreignKey, prepared);
            }
        }

        foreach (var principalSchema in _catalog.Snapshot())
        {
            if (!prepared.TryGetValue(principalSchema.ObjectName, out var principalEntry))
                continue;
            if (principalEntry.Batch.DeletedRows.Count == 0)
                continue;

            foreach (var childSchema in _catalog.Snapshot())
            {
                foreach (var foreignKey in childSchema.ForeignKeys.Where(fk =>
                    fk.PrincipalObjectName == principalSchema.ObjectName))
                {
                    ValidatePrincipalDeletesLocked(principalEntry.Batch, childSchema, foreignKey, prepared);
                }
            }
        }
    }

    private void ValidateForeignKeyRowLocked(
        TableObjectName tableName,
        TableRow row,
        TableForeignKey foreignKey,
        IReadOnlyDictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)> prepared)
    {
        var childSchema = _catalog.TryGet(tableName)
            ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
        var principalSchema = _catalog.TryGet(foreignKey.PrincipalObjectName)
            ?? throw new InvalidOperationException($"外键 '{foreignKey.Name}' 引用的表 '{foreignKey.PrincipalTable}' 不存在。");
        if (!foreignKey.PrincipalColumns.SequenceEqual(principalSchema.PrimaryKey, StringComparer.Ordinal))
            throw new NotSupportedException($"外键 '{foreignKey.Name}' 第一版仅支持引用被引用表 PRIMARY KEY。");

        var keyValues = ExtractForeignKeyValues(childSchema, row, foreignKey);
        if (keyValues is null)
            return;

        if (!PrincipalExistsAfterTransactionLocked(principalSchema, keyValues, prepared))
        {
            throw new TableConstraintException(
                TableConstraintException.ForeignKeyViolation,
                tableName.Name,
                foreignKey.Name,
                $"外键 '{foreignKey.Name}' 冲突：table '{tableName}' 引用了不存在的 '{foreignKey.PrincipalTable}' 主键。");
        }
    }

    private void ValidatePrincipalDeletesLocked(
        TableStore.PreparedTableBatch principalBatch,
        TableSchema childSchema,
        TableForeignKey foreignKey,
        IReadOnlyDictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)> prepared)
    {
        var childStore = OpenStoreLocked(childSchema);
        foreach (var deleted in principalBatch.DeletedRows)
        {
            var deletedKeyValues = ExtractPrimaryKeyValues(principalBatch.Schema, deleted);
            foreach (var childRow in childStore.Scan())
            {
                if (prepared.TryGetValue(childSchema.ObjectName, out var childPrepared)
                    && RowIsDeletedOrReplaced(childPrepared.Batch, childRow))
                {
                    continue;
                }

                var childKeyValues = ExtractForeignKeyValues(childSchema, childRow, foreignKey);
                if (childKeyValues is not null && ValuesEqual(childKeyValues, deletedKeyValues))
                    throw ForeignKeyDeleteViolation(childSchema, foreignKey);
            }

            if (prepared.TryGetValue(childSchema.ObjectName, out var preparedChild))
            {
                foreach (var childRow in preparedChild.Batch.FinalRows)
                {
                    var childKeyValues = ExtractForeignKeyValues(childSchema, childRow, foreignKey);
                    if (childKeyValues is not null && ValuesEqual(childKeyValues, deletedKeyValues))
                        throw ForeignKeyDeleteViolation(childSchema, foreignKey);
                }
            }
        }
    }

    private bool PrincipalExistsAfterTransactionLocked(
        TableSchema principalSchema,
        IReadOnlyList<object?> keyValues,
        IReadOnlyDictionary<TableObjectName, (TableStore Store, TableStore.PreparedTableBatch Batch)> prepared)
    {
        if (prepared.TryGetValue(principalSchema.ObjectName, out var principalPrepared))
        {
            if (principalPrepared.Batch.FinalRows.Any(row => ValuesEqual(ExtractPrimaryKeyValues(principalSchema, row), keyValues)))
                return true;
            if (principalPrepared.Batch.DeletedRows.Any(row => ValuesEqual(ExtractPrimaryKeyValues(principalSchema, row), keyValues)))
                return false;
        }

        return OpenStoreLocked(principalSchema).GetByPrimaryKey(keyValues) is not null;
    }

    private static bool RowIsDeletedOrReplaced(TableStore.PreparedTableBatch batch, TableRow row)
        => batch.DeletedRows.Any(deleted => deleted.PrimaryKey.Span.SequenceEqual(row.PrimaryKey.Span))
           || batch.FinalRows.Any(updated => updated.PrimaryKey.Span.SequenceEqual(row.PrimaryKey.Span));

    private static IReadOnlyList<object?>? ExtractForeignKeyValues(
        TableSchema childSchema,
        TableRow row,
        TableForeignKey foreignKey)
    {
        var values = new object?[foreignKey.Columns.Count];
        for (var i = 0; i < foreignKey.Columns.Count; i++)
        {
            var column = childSchema.TryGetColumn(foreignKey.Columns[i])
                ?? throw new InvalidOperationException($"外键 '{foreignKey.Name}' 引用了未知列 '{foreignKey.Columns[i]}'。");
            values[i] = row.Values[column.Ordinal];
            if (values[i] is null)
                return null;
        }

        return values;
    }

    private static IReadOnlyList<object?> ExtractPrimaryKeyValues(TableSchema schema, TableRow row)
    {
        var values = new object?[schema.PrimaryKey.Count];
        for (var i = 0; i < schema.PrimaryKey.Count; i++)
        {
            var column = schema.TryGetColumn(schema.PrimaryKey[i])
                ?? throw new InvalidOperationException($"PRIMARY KEY 引用了未知列 '{schema.PrimaryKey[i]}'。");
            values[i] = row.Values[column.Ordinal];
        }

        return values;
    }

    private static bool ValuesEqual(IReadOnlyList<object?> left, IReadOnlyList<object?> right)
    {
        if (left.Count != right.Count)
            return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!Equals(left[i], right[i]))
                return false;
        }

        return true;
    }

    private static TableConstraintException ForeignKeyDeleteViolation(TableSchema childSchema, TableForeignKey foreignKey)
        => new(
            TableConstraintException.ForeignKeyViolation,
            childSchema.Name,
            foreignKey.Name,
            $"外键 '{foreignKey.Name}' 冲突：不能删除仍被 table '{childSchema.Name}' 引用的 '{foreignKey.PrincipalTable}' 主键。");

    private void ApplySchemaTransformLocked(
        TableSchema current,
        TableSchema updated,
        TableStore store,
        Func<TableSchema, TableRow, IReadOnlyList<object?>> transform,
        Action<TableSchema, IReadOnlyList<object?>>? validate = null,
        Func<TableRow, long, IReadOnlyList<object?>>? resumableBackfill = null,
        object? backfillValue = null)
    {
        if (current.Columns.Any(static column => column.DataType is TableColumnType.Duration or TableColumnType.DateTimeOffset or TableColumnType.DateTime2)
            || updated.Columns.Any(static column => column.DataType is TableColumnType.Duration or TableColumnType.DateTimeOffset or TableColumnType.DateTime2))
        {
            ApplyPrimaryKeySchemaMigrationLocked(current, updated, transform, validate, resumableBackfill, backfillValue);
            return;
        }
        var rollback = store.ApplySchemaTransform(updated, transform, validate);
        _catalog.LoadOrReplace(updated);
        try
        {
            PersistCatalogLocked();
        }
        catch
        {
            rollback();
            _catalog.LoadOrReplace(current);
            throw;
        }
    }

    private void ApplyMetadataSchemaLocked(
        TableSchema current,
        TableSchema updated,
        TableStore store)
    {
        SqlExecutor.ThrowIfCancellationRequested();
        store.ApplyMetadataSchema(updated);
        _catalog.LoadOrReplace(updated);
        try
        {
            PersistCatalogLocked();
        }
        catch
        {
            store.ApplyMetadataSchema(current);
            _catalog.LoadOrReplace(current);
            throw;
        }
    }

    private void EnsureColumnTypeIsNotReferencedByForeignKeyLocked(
        TableSchema schema,
        TableColumn column)
    {
        foreach (var foreignKey in schema.ForeignKeys)
        {
            if (foreignKey.Columns.Any(name => string.Equals(name, column.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"列 '{column.Name}' 被外键 '{foreignKey.Name}' 引用，修改类型前必须先删除该约束。");
            }
        }

        foreach (var candidate in _catalog.Snapshot())
        {
            foreach (var foreignKey in candidate.ForeignKeys)
            {
                if (string.Equals(foreignKey.PrincipalTable, schema.Name, StringComparison.Ordinal)
                    && foreignKey.PrincipalColumns.Any(name =>
                        string.Equals(name, column.Name, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"列 '{column.Name}' 被 table '{candidate.Name}' 的外键 '{foreignKey.Name}' 引用，修改类型前必须先删除该约束。");
                }
            }
        }
    }

    private static void ValidateAlteredRowCheckConstraints(
        TableSchema schema,
        IReadOnlyList<object?> values)
    {
        var row = new TableRow(values);
        foreach (var checkConstraint in schema.CheckConstraints)
            ValidateCheckConstraintRow(schema, row, checkConstraint);
    }

    private static string EncodeName(string name)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(name);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal void ValidatePrimaryKeyUpdate(string tableName)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var schema = _catalog.TryGet(tableName)
                ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
            if (schema.ForeignKeys.Count != 0 || HasInboundForeignKeyLocked(tableName))
                throw new NotSupportedException("UPDATE PRIMARY KEY 暂不支持含入站或出站外键的关系表。");
        }
    }

    private bool HasInboundForeignKeyLocked(string tableName)
        => HasInboundForeignKeyLocked(new TableObjectName(tableName));

    private bool HasInboundForeignKeyLocked(TableObjectName tableName)
        => _catalog.Snapshot().Any(schema => schema.ForeignKeys.Any(foreignKey =>
            foreignKey.PrincipalObjectName == tableName));

    private void EnsureTableIsNotReferencedByForeignKeyLocked(
        TableObjectName tableName, string operation, bool ignoreSelfReferences = false)
    {
        foreach (var schema in _catalog.Snapshot())
        {
            if (ignoreSelfReferences && schema.ObjectName == tableName)
                continue;

            foreach (var foreignKey in schema.ForeignKeys)
            {
                if (foreignKey.PrincipalObjectName != tableName)
                    continue;

                throw new InvalidOperationException(
                    $"table '{tableName}' 被 table '{schema.Name}' 的外键 '{foreignKey.Name}' 引用，不能{operation}；请先删除该外键约束。");
            }
        }
    }

    private void DiscoverCleanupTablesLocked()
    {
        foreach (var schema in _catalog.Snapshot())
        {
            string manifestPath = Path.Combine(TableDirectory(schema.Name), KvCleanupManifest.FileName);
            if (File.Exists(manifestPath))
                _ = OpenStoreLocked(schema);
        }
    }

    /// <summary>阻止调用方绕过 TableManager 的 schema 锁、依赖检查和持久化路径直接修改目录。</summary>
    private void EnsureManagedCatalogMutation(string tableName, string operation)
    {
        if (!Monitor.IsEntered(_schemaSync))
        {
            throw new InvalidOperationException(
                $"不能直接对受管理的 TableCatalog 执行 {operation} '{tableName}'；请使用 TableManager 的 schema API。");
        }
    }

    /// <summary>管理器释放后拒绝继续访问已打开的关系表资源。</summary>
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_transactionFailure is not null)
            throw new IOException("关系事务需要重启恢复，当前表管理器已停止接受访问。", _transactionFailure);
    }
}

/// <summary>
/// 记录单次事务中级联删除展开所使用的 catalog、索引与回退扫描次数。
/// </summary>
internal sealed class CascadeDeleteExecutionMetrics
{
    /// <summary>级联展开读取 catalog 快照的次数。</summary>
    public int CatalogSnapshotCount { get; internal set; }

    /// <summary>按持久二级索引执行等值查找的次数。</summary>
    public int PersistentIndexLookupCount { get; internal set; }

    /// <summary>缺少匹配索引时执行子表全量扫描的次数。</summary>
    public int FallbackScanCount { get; internal set; }

    /// <summary>回退扫描实际解码的子表行数。</summary>
    public long FallbackDecodedRowCount { get; internal set; }
}
