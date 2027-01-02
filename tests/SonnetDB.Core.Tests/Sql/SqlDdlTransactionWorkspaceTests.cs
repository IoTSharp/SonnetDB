using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Sql;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

/// <summary>验证 DDL 事务完整关系 workspace 的隔离、容量和排它 lease。</summary>
public sealed class SqlDdlTransactionWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "sndb-ddl-workspace-" + Guid.NewGuid().ToString("N"));

    /// <summary>交错的 DML 在后续元数据和列布局 DDL 前应用到私有副本，提交或回滚仍覆盖整笔事务。</summary>
    /// <param name="commit">是否提交。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Execute_DmlBetweenDdl_PreservesAtomicStateAcrossReopen(bool commit)
    {
        using (var database = Open())
        {
            SqlExecutor.Execute(database, "CREATE TABLE items(id INT, value INT, note STRING, PRIMARY KEY(id), CONSTRAINT CK_Value CHECK(value>=0))");
            SqlExecutor.Execute(database, "INSERT INTO items(id,value,note) VALUES(1,5,'old')");
            var transaction = new SqlTransactionContext();
            try
            {
                Execute("ALTER TABLE items ADD COLUMN extra STRING");
                Execute("UPDATE items SET value=9 WHERE id=1");
                Execute("ALTER TABLE items DROP CONSTRAINT CK_Value");
                Execute("CREATE INDEX IX_Value ON items(value)");
                Execute("UPDATE items SET note='new' WHERE id=1");
                Execute("ALTER TABLE items DROP COLUMN extra");
                Assert.Equal(5L, database.Tables.OpenPersistentForDdl("items").EnumerateScan().Single().Values[1]);
                Execute(commit ? "COMMIT" : "ROLLBACK");

                object? Execute(string sql) => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, transaction);
            }
            finally
            {
                if (!transaction.IsCompleted) transaction.MarkCompleted();
            }
        }

        for (int reopen = 0; reopen < 2; reopen++)
        {
            using var reopened = Open();
            var row = Assert.Single(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(reopened, "SELECT value,note FROM items")).Rows);
            Assert.Equal(commit ? 9L : 5L, row[0]);
            Assert.Equal(commit ? "new" : "old", row[1]);
            TableSchema schema = reopened.Tables.Catalog.TryGet("items")!;
            Assert.Null(schema.TryGetColumn("extra"));
            Assert.Equal(commit ? 1 : 0, schema.Indexes.Count);
            Assert.Equal(commit ? 0 : 1, schema.CheckConstraints.Count);
        }
    }

    /// <summary>新增 CHECK 必须校验前一条 DML 的值，拒绝后源目录仍完全未变。</summary>
    [Fact]
    public void Execute_CheckAfterBufferedDml_ValidatesPriorWriteAndRollsBack()
    {
        using var database = Open();
        SqlExecutor.Execute(database, "CREATE TABLE items(id INT,value INT,PRIMARY KEY(id))");
        SqlExecutor.Execute(database, "INSERT INTO items(id,value) VALUES(1,5)");
        var transaction = new SqlTransactionContext();
        try
        {
            Execute("ALTER TABLE items ADD COLUMN note STRING");
            Execute("UPDATE items SET value=20 WHERE id=1");
            Assert.Throws<TableConstraintException>(() => Execute("ALTER TABLE items ADD CONSTRAINT CK_Bound CHECK(value<=10)"));
            Assert.Equal(5L, database.Tables.OpenPersistentForDdl("items").EnumerateScan().Single().Values[1]);
            Execute("ROLLBACK");
            Assert.Null(database.Tables.Catalog.TryGet("items")!.TryGetColumn("note"));

            object? Execute(string sql) => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, transaction);
        }
        finally
        {
            if (!transaction.IsCompleted) transaction.MarkCompleted();
        }
    }

    /// <summary>一万行既有数据和 schema 被克隆，workspace DDL 不对持久目录可见。</summary>
    [Fact]
    public void Create_WithTenThousandRows_ClonesAndKeepsSchemaIsolated()
    {
        using var database = Open();
        TableSchema schema = TableSchema.Create(
            "items",
            [("id", TableColumnType.Int64, false), ("value", TableColumnType.Int64, false)],
            ["id"]);
        database.Tables.Create(schema);
        for (int batch = 0; batch < 10; batch++)
        {
            IReadOnlyList<IReadOnlyList<object?>> rows = Enumerable.Range(1, 1_000)
                .Select(index => (IReadOnlyList<object?>)new object?[] { (long)(batch * 1_000 + index), 5L })
                .ToArray();
            Assert.Equal(1_000, database.Tables.Open("items").InsertMany(rows));
        }
        var transaction = new SqlTransactionContext();
        try
        {
            using var workspace = SqlDdlTransactionWorkspace.Create(database, transaction);
            Assert.Equal(10_000, workspace.RowCount);
            Assert.Equal(10_000, workspace.Tables.Open("items").RowCount);
            workspace.Tables.AlterTableAddColumn(
                "items", "extra", TableColumnType.String, isNullable: true, defaultValue: null);
            Assert.NotNull(workspace.Tables.Catalog.TryGet("items")!.TryGetColumn("extra"));
            Assert.Null(database.Tables.PersistentCatalog.TryGet("items")!.TryGetColumn("extra"));
        }
        finally
        {
            transaction.MarkCompleted();
        }
        Assert.Empty(Directory.EnumerateDirectories(
            Path.Combine(_root, "tables", ".ddl-transactions")));
    }

    /// <summary>持有 database-exclusive lease 时第二事务等待可取消，释放后可继续。</summary>
    [Fact]
    public async Task Create_ConcurrentTransaction_WaitsCancelsAndSucceedsAfterRelease()
    {
        using var database = Open();
        var first = new SqlTransactionContext();
        using var firstWorkspace = SqlDdlTransactionWorkspace.Create(database, first);
        var second = new SqlTransactionContext();
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() =>
                SqlDdlTransactionWorkspace.Create(database, second, cancellationToken: cancel.Token)));
            var timeoutOptions = new SqlDdlTransactionOptions { LockTimeout = TimeSpan.FromMilliseconds(50) };
            var timeout = Assert.Throws<SqlRowLockException>(() =>
                SqlDdlTransactionWorkspace.Create(database, second, timeoutOptions));
            Assert.Equal(SqlRowLockException.WaitTimeout, timeout.Code);

            firstWorkspace.Dispose();
            first.MarkCompleted();
            using var secondWorkspace = SqlDdlTransactionWorkspace.Create(database, second);
            Assert.Empty(secondWorkspace.Tables.Catalog.Snapshot());
        }
        finally
        {
            if (!first.IsCompleted) first.MarkCompleted();
            if (!second.IsCompleted) second.MarkCompleted();
        }
    }

    /// <summary>超过克隆行预算时拒绝并清理由本次创建的 workspace。</summary>
    [Fact]
    public void Create_RowBudgetExceeded_RejectsWithoutOwnedRemainder()
    {
        using var database = Open();
        database.Tables.Create(TableSchema.Create(
            "items", [("id", TableColumnType.Int64, false)], ["id"]));
        database.Tables.Open("items").InsertMany(
            Enumerable.Range(1, 3).Select(index => (IReadOnlyList<object?>)new object?[] { (long)index }).ToArray());
        var transaction = new SqlTransactionContext();
        try
        {
            var options = new SqlDdlTransactionOptions { MaximumRows = 2 };
            Assert.Throws<InvalidOperationException>(() =>
                SqlDdlTransactionWorkspace.Create(database, transaction, options));
        }
        finally
        {
            transaction.MarkCompleted();
        }
        string parent = Path.Combine(_root, "tables", ".ddl-transactions");
        Assert.True(!Directory.Exists(parent) || !Directory.EnumerateFileSystemEntries(parent).Any());
    }

    /// <summary>事务复用同一 workspace、拒绝切库；rollback lifecycle 删除独占目录。</summary>
    [Fact]
    public void TransactionLifecycle_ReusesRejectsOtherDatabaseAndRollsBackOwnedDirectory()
    {
        using var database = Open();
        string otherRoot = Path.Combine(Path.GetTempPath(),
            "sndb-ddl-workspace-other-" + Guid.NewGuid().ToString("N"));
        var other = Tsdb.Open(new TsdbOptions { RootDirectory = otherRoot });
        var transaction = new SqlTransactionContext();
        string directory;
        try
        {
            SqlDdlTransactionWorkspace first = transaction.GetOrCreateDdlWorkspace(database);
            directory = first.DirectoryPath;
            Assert.Same(first, transaction.GetOrCreateDdlWorkspace(database));
            Assert.Same(first.Tables, transaction.DdlWorkspaceTables);
            Assert.Throws<InvalidOperationException>(() =>
                transaction.GetOrCreateDdlWorkspace(other));
            transaction.RollbackDdlWorkspace();
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
            other.Dispose();
            if (Directory.Exists(otherRoot))
                Directory.Delete(otherRoot, recursive: true);
        }
    }

    /// <summary>首条 DDL 前缓冲的 DML 迁入 workspace，持久表保持未提交状态。</summary>
    [Fact]
    public void Create_WithBufferedDml_PromotesRowsOnlyIntoWorkspace()
    {
        using var database = Open();
        database.Tables.Create(TableSchema.Create(
            "items", [("id", TableColumnType.Int64, false), ("value", TableColumnType.Int64, false)], ["id"]));
        var transaction = new SqlTransactionContext();
        try
        {
            _ = SqlExecutor.ExecuteStatement(
                database,
                databaseName: null,
                SqlParser.Parse("INSERT INTO items(id,value) VALUES(1,10)"),
                controlPlane: null,
                transaction);
            Assert.Single(transaction.SnapshotTableMutations());
            using var workspace = transaction.GetOrCreateDdlWorkspace(database);
            Assert.Empty(transaction.SnapshotTableMutations());
            Assert.Equal(1, workspace.Tables.Open("items").RowCount);
            Assert.Equal(0, database.Tables.OpenPersistentForDdl("items").RowCount);
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
        }
        Assert.Equal(0, database.Tables.Open("items").RowCount);
    }

    /// <summary>Serializable 首次读取后发生外部写入时，启动 DDL workspace 前拒绝旧基线。</summary>
    [Fact]
    public void Create_SerializableReadChangedBeforeLease_RejectsWorkspace()
    {
        using var database = Open();
        database.Tables.Create(TableSchema.Create(
            "items", [("id", TableColumnType.Int64, false)], ["id"]));
        database.Tables.Open("items").Insert([1L]);
        var transaction = new SqlTransactionContext(SqlTransactionIsolationLevel.Serializable);
        try
        {
            _ = SqlExecutor.ExecuteStatement(
                database,
                databaseName: null,
                SqlParser.Parse("SELECT id FROM items"),
                controlPlane: null,
                transaction);
            database.Tables.Open("items").Insert([2L]);
            var error = Assert.Throws<TableConstraintException>(() =>
                transaction.GetOrCreateDdlWorkspace(database));
            Assert.Equal(TableConstraintException.SerializationConflict, error.ErrorCode);
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
        }
    }

    /// <summary>多步 DDL 的第二步失败只改变私有 workspace，持久 schema 与数据保持原状。</summary>
    [Fact]
    public void ExecuteDdl_SecondStepFails_PersistentSchemaAndRowsRemainOriginal()
    {
        using var database = Open();
        database.Tables.Create(TableSchema.Create(
            "items", [("id", TableColumnType.Int64, false), ("value", TableColumnType.Int64, false)], ["id"]));
        database.Tables.Open("items").Insert([1L, 10L]);
        var transaction = new SqlTransactionContext();
        try
        {
            using var workspace = transaction.GetOrCreateDdlWorkspace(database);
            _ = workspace.ExecuteDdl(SqlParser.Parse(
                "ALTER TABLE items ADD COLUMN extra STRING NULL DEFAULT 'x'"));
            _ = workspace.ExecuteDdl(SqlParser.Parse(
                "CREATE INDEX ix_items_extra ON items(extra)"));
            Assert.Throws<InvalidOperationException>(() => workspace.ExecuteDdl(SqlParser.Parse(
                "CREATE INDEX ix_items_extra ON items(extra)")));
            TableSchema staged = workspace.Tables.Catalog.TryGet("items")!;
            Assert.NotNull(staged.TryGetColumn("extra"));
            Assert.Single(staged.Indexes);
            Assert.Equal("x", workspace.Tables.Open("items").Scan()[0].Values[2]);

            TableSchema durable = database.Tables.PersistentCatalog.TryGet("items")!;
            Assert.Null(durable.TryGetColumn("extra"));
            Assert.Empty(durable.Indexes);
            Assert.Equal(new object?[] { 1L, 10L }, database.Tables.OpenPersistentForDdl("items").Scan()[0].Values);
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
        }
    }

    /// <summary>视图和物化视图 DDL 与关系表在同一 workspace 提交，并在当前进程及重开后可见。</summary>
    [Fact]
    public void Execute_ViewAndMaterializedViewDdl_CommitPublishesAndReopens()
    {
        using (var database = Open())
        {
            SqlExecutor.Execute(database, "CREATE TABLE items(id INT,name STRING,PRIMARY KEY(id))");
            SqlExecutor.Execute(database, "INSERT INTO items(id,name) VALUES(1,'one')");
            var transaction = new SqlTransactionContext();
            try
            {
                Execute("CREATE VIEW item_view AS SELECT id,name FROM items");
                Assert.NotNull(transaction.DdlWorkspace);
                Assert.NotNull(transaction.DdlWorkspace!.Database.Views.Catalog.TryGet("item_view"));
                Execute("CREATE MATERIALIZED VIEW item_snapshot (item_id,item_name) AS SELECT id,name FROM items WITH DATA");
                Execute("COMMIT");

                Assert.NotNull(database.Views.Catalog.TryGet("item_view"));
                Assert.NotNull(database.MaterializedViews.Catalog.TryGet("item_snapshot"));
                var stagedSnapshot = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(
                    database,
                    "SELECT * FROM item_snapshot"));
                Assert.Equal(["item_id", "item_name"], stagedSnapshot.Columns);
                Assert.Single(stagedSnapshot.Rows);
            }
            finally
            {
                if (!transaction.IsCompleted)
                    transaction.MarkCompleted();
            }

            object? Execute(string sql)
                => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, transaction);
        }

        using var reopened = Open();
        Assert.NotNull(reopened.Views.Catalog.TryGet("item_view"));
        Assert.NotNull(reopened.MaterializedViews.Catalog.TryGet("item_snapshot"));
        var result = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(reopened, "SELECT name FROM item_view"));
        Assert.Equal(new object?[] { "one" }, result.Rows.Single());
        var snapshot = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(reopened, "SELECT * FROM item_snapshot"));
        Assert.Equal(["item_id", "item_name"], snapshot.Columns);
        Assert.Equal(new object?[] { 1L, "one" }, snapshot.Rows.Single());
    }

    /// <summary>视图 workspace 中的后续 DDL 失败时，表、视图和物化视图都不泄漏到持久目录。</summary>
    [Fact]
    public void Execute_ViewDdlSecondStepFails_RollbackRestoresAllCatalogs()
    {
        using (var database = Open())
        {
            var transaction = new SqlTransactionContext();
            try
            {
                Execute("CREATE TABLE items(id INT,name STRING,PRIMARY KEY(id))");
                Execute("CREATE VIEW item_view AS SELECT id,name FROM items");
                Execute("CREATE MATERIALIZED VIEW item_snapshot AS SELECT id,name FROM items");
                Assert.Throws<InvalidOperationException>(() => Execute("CREATE INDEX ix_missing ON items(missing)"));
                Execute("ROLLBACK");
            }
            finally
            {
                if (!transaction.IsCompleted)
                    transaction.MarkCompleted();
            }

            object? Execute(string sql)
                => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, transaction);
        }

        using var reopened = Open();
        Assert.Null(reopened.Tables.Catalog.TryGet("items"));
        Assert.Null(reopened.Views.Catalog.TryGet("item_view"));
        Assert.Null(reopened.MaterializedViews.Catalog.TryGet("item_snapshot"));
    }

    /// <summary>物化视图刷新继续保持事务外边界，并返回稳定的拒绝消息。</summary>
    [Fact]
    public void RefreshMaterializedView_InTransaction_IsRejectedWithStableBoundary()
    {
        using var database = Open();
        SqlExecutor.Execute(database, "CREATE TABLE items(id INT,name STRING,PRIMARY KEY(id))");
        SqlExecutor.Execute(database, "CREATE MATERIALIZED VIEW item_snapshot AS SELECT id,name FROM items");
        var transaction = new SqlTransactionContext();
        try
        {
            var error = Assert.Throws<NotSupportedException>(() =>
                SqlExecutor.ExecuteStatement(
                    database,
                    null,
                    SqlParser.Parse("REFRESH MATERIALIZED VIEW item_snapshot"),
                    null,
                    transaction));
            Assert.Contains("事务外", error.Message, StringComparison.Ordinal);
            SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse("ROLLBACK"), null, transaction);
        }
        finally
        {
            if (!transaction.IsCompleted)
                transaction.MarkCompleted();
        }
    }

    /// <summary>真实长数据库根下 workspace owner、catalog 与目录 fsync 均可完成。</summary>
    [Fact]
    public void Create_LongDatabaseRoot_DoesNotShortenOrBypassDurabilityPath()
    {
        string ownedRoot = Path.Combine(Path.GetTempPath(),
            "sndb-ddl-long-" + Guid.NewGuid().ToString("N"));
        string longRoot = Path.Combine(ownedRoot,
            new string('a', 88), new string('b', 88), new string('c', 88));
        Assert.True(longRoot.Length > 260);
        try
        {
            using var database = Tsdb.Open(new TsdbOptions { RootDirectory = longRoot });
            var transaction = new SqlTransactionContext();
            try
            {
                using var workspace = transaction.GetOrCreateDdlWorkspace(database);
                Assert.StartsWith(Path.GetFullPath(longRoot), Path.GetFullPath(workspace.DirectoryPath),
                    StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(Path.Combine(workspace.DirectoryPath,
                    SqlDdlTransactionWorkspace.OwnerFileName)));
            }
            finally
            {
                transaction.RollbackDdlWorkspace();
                transaction.MarkCompleted();
            }
        }
        finally
        {
            if (Directory.Exists(ownedRoot))
                Directory.Delete(ownedRoot, recursive: true);
        }
    }

    /// <summary>私有 Tsdb 不克隆其它模型，但 staged DDL 仍按原数据库拒绝跨模型同名。</summary>
    [Fact]
    public void ExecuteDdl_CrossModelNameConflict_UsesSourceGovernanceBeforeWorkspaceMutation()
    {
        using var database = Open();
        _ = SqlExecutor.Execute(database,
            "CREATE MEASUREMENT SharedName(host TAG,value FIELD FLOAT)");
        var transaction = new SqlTransactionContext();
        try
        {
            using var workspace = transaction.GetOrCreateDdlWorkspace(database);
            Assert.Empty(workspace.Database.Measurements.Snapshot());
            Assert.Throws<InvalidOperationException>(() => workspace.ExecuteDdl(SqlParser.Parse(
                "CREATE TABLE SharedName(id INT,PRIMARY KEY(id))")));
            Assert.Null(workspace.Tables.Catalog.TryGet("SharedName"));
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
        }
        Assert.NotNull(database.Measurements.TryGet("SharedName"));
    }

    /// <summary>原数据库 view/routine/graph 等依赖守卫在私有 workspace DDL 前执行。</summary>
    [Fact]
    public void ExecuteDdl_SourceViewDependent_RejectsBeforeStagedAlter()
    {
        using var database = Open();
        _ = SqlExecutor.Execute(database,
            "CREATE TABLE items(id INT,value INT,PRIMARY KEY(id))");
        _ = SqlExecutor.Execute(database,
            "CREATE VIEW item_view AS SELECT id,value FROM items");
        var transaction = new SqlTransactionContext();
        try
        {
            using var workspace = transaction.GetOrCreateDdlWorkspace(database);
            var error = Assert.Throws<InvalidOperationException>(() => workspace.ExecuteDdl(SqlParser.Parse(
                "ALTER TABLE items ADD COLUMN extra STRING NULL")));
            Assert.Contains("item_view", error.Message, StringComparison.Ordinal);
            Assert.Null(workspace.Tables.Catalog.TryGet("items")!.TryGetColumn("extra"));
        }
        finally
        {
            transaction.RollbackDdlWorkspace();
            transaction.MarkCompleted();
        }
    }

    /// <summary>视图和物化视图 DDL 与关系表在同一 workspace 内提交或回滚，并在重开后保持一致。</summary>
    [Fact]
    public void ExecuteDdl_ViewAndMaterializedView_CommitAndRollbackAcrossReopen()
    {
        using (var database = Open())
        {
            var transaction = new SqlTransactionContext();
            try
            {
                Execute("CREATE TABLE items(id INT, value STRING, PRIMARY KEY(id))");
                Execute("CREATE VIEW item_view AS SELECT id, value FROM items");
                Execute("CREATE MATERIALIZED VIEW item_snapshot AS SELECT id, value FROM items");
                Execute("COMMIT");
            }
            finally
            {
                if (!transaction.IsCompleted)
                    transaction.MarkCompleted();
            }

            Assert.NotNull(database.Views.Catalog.TryGet("item_view"));
            Assert.NotNull(database.MaterializedViews.Catalog.TryGet("item_snapshot"));
            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW item_snapshot");
            Assert.Empty(Assert.IsType<SelectExecutionResult>(
                SqlExecutor.Execute(database, "SELECT * FROM item_snapshot")).Rows);

            object? Execute(string sql)
                => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, transaction);
        }

        using (var reopened = Open())
        {
            Assert.NotNull(reopened.Views.Catalog.TryGet("item_view"));
            Assert.NotNull(reopened.MaterializedViews.Catalog.TryGet("item_snapshot"));
            Assert.Empty(Assert.IsType<SelectExecutionResult>(
                SqlExecutor.Execute(reopened, "SELECT * FROM item_snapshot")).Rows);
        }

        using (var database = Open())
        {
            var dropTransaction = new SqlTransactionContext();
            try
            {
                ExecuteDrop("DROP VIEW item_view");
                ExecuteDrop("DROP MATERIALIZED VIEW item_snapshot");
                ExecuteDrop("DROP TABLE items");
                ExecuteDrop("COMMIT");
            }
            finally
            {
                if (!dropTransaction.IsCompleted)
                    dropTransaction.MarkCompleted();
            }

            var rollbackTransaction = new SqlTransactionContext();
            try
            {
                ExecuteRollback("CREATE TABLE rollback_items(id INT, PRIMARY KEY(id))");
                ExecuteRollback("CREATE VIEW rollback_view AS SELECT id FROM rollback_items");
                ExecuteRollback("CREATE MATERIALIZED VIEW rollback_snapshot AS SELECT id FROM rollback_items");
                Assert.Throws<InvalidOperationException>(() =>
                    ExecuteRollback("CREATE TABLE rollback_items(id INT, PRIMARY KEY(id))"));
                ExecuteRollback("ROLLBACK");
            }
            finally
            {
                if (!rollbackTransaction.IsCompleted)
                    rollbackTransaction.MarkCompleted();
            }

            Assert.Null(database.Tables.Catalog.TryGet("rollback_items"));
            Assert.Null(database.Views.Catalog.TryGet("rollback_view"));
            Assert.Null(database.MaterializedViews.Catalog.TryGet("rollback_snapshot"));

            object? ExecuteDrop(string sql)
                => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, dropTransaction);
            object? ExecuteRollback(string sql)
                => SqlExecutor.ExecuteStatement(database, null, SqlParser.Parse(sql), null, rollbackTransaction);
        }

        using var final = Open();
        Assert.Null(final.Tables.Catalog.TryGet("rollback_items"));
        Assert.Null(final.Views.Catalog.TryGet("rollback_view"));
        Assert.Null(final.MaterializedViews.Catalog.TryGet("rollback_snapshot"));
    }

    private Tsdb Open() => Tsdb.Open(new TsdbOptions { RootDirectory = _root });

    /// <summary>只回收本测试创建的唯一数据库目录。</summary>
    public void Dispose()
    {
        string full = Path.GetFullPath(_root);
        string temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(temporary, full, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("sndb-ddl-workspace-", Path.GetFileName(full), StringComparison.Ordinal);
        if (Directory.Exists(full))
            Directory.Delete(full, recursive: true);
    }
}
