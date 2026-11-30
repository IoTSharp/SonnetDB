using SonnetDB.Engine;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

public sealed class SqlSafeDdlEvolutionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "sndb-safe-ddl-" + Guid.NewGuid().ToString("N"));

    public SqlSafeDdlEvolutionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 测试清理不覆盖断言。 */ }
    }

    [Theory]
    [InlineData("ALTER TABLE items ADD COLUMN version STRING ROWVERSION")]
    [InlineData("ALTER TABLE items ADD COLUMN version INT ROWVERSION NULL")]
    [InlineData("ALTER TABLE items ADD COLUMN version INT ROWVERSION DEFAULT 1")]
    [InlineData("ALTER TABLE items ADD COLUMN sequence STRING AUTO_INCREMENT")]
    [InlineData("ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT NULL")]
    [InlineData("ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT DEFAULT 1")]
    [InlineData("ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT ROWVERSION")]
    public void ParseAddGeneratedColumn_InvalidDefinition_IsRejected(string sql)
        => Assert.Throws<SqlParseException>(() => SqlParser.Parse(sql));

    [Fact]
    public void AddRowVersion_WithExistingRows_BackfillsAndPersistsOptimisticVersion()
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, "CREATE TABLE items (id INT, name STRING, PRIMARY KEY (id))");
            SqlExecutor.Execute(db, "INSERT INTO items (id, name) VALUES (1, 'first'), (2, 'second')");

            var statement = Assert.IsType<AlterTableAddColumnStatement>(
                SqlParser.Parse("ALTER TABLE items ADD COLUMN version INT ROWVERSION"));
            Assert.True(statement.IsRowVersion);
            SqlExecutor.Execute(db, "ALTER TABLE items ADD COLUMN version INT ROWVERSION");

            Assert.Equal([1L, 1L], Select(db, "SELECT version FROM items ORDER BY id")
                .Rows.Select(static row => (long)row[0]!).ToArray());
            SqlExecutor.Execute(db, "UPDATE items SET name = 'updated' WHERE id = 1 AND version = 1");
            Assert.Equal([2L, 1L], Select(db, "SELECT version FROM items ORDER BY id")
                .Rows.Select(static row => (long)row[0]!).ToArray());
        }

        using var reopened = Open();
        Assert.True(reopened.Tables.Catalog.TryGet("items")!.TryGetColumn("version")!.IsRowVersion);
        Assert.Equal([2L, 1L], Select(reopened, "SELECT version FROM items ORDER BY id")
            .Rows.Select(static row => (long)row[0]!).ToArray());
    }

    [Fact]
    public void AddAutoIncrement_WithExistingRows_BackfillsAndContinuesAfterRestart()
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, "CREATE TABLE items (id INT, name STRING, PRIMARY KEY (id))");
            SqlExecutor.Execute(db, "INSERT INTO items (id, name) VALUES (20, 'later'), (10, 'first')");

            var statement = Assert.IsType<AlterTableAddColumnStatement>(
                SqlParser.Parse("ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT"));
            Assert.True(statement.IsAutoIncrement);
            SqlExecutor.Execute(db, "ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT");

            Assert.Equal([1L, 2L], Select(db, "SELECT sequence FROM items ORDER BY id")
                .Rows.Select(static row => (long)row[0]!).ToArray());
            Assert.False(db.Tables.Catalog.TryGet("items")!.TryGetColumn("sequence")!.IsNullable);
        }

        using var reopened = Open();
        SqlExecutor.Execute(reopened, "INSERT INTO items (id, name) VALUES (30, 'next')");
        Assert.Equal([1L, 2L, 3L], Select(reopened, "SELECT sequence FROM items ORDER BY id")
            .Rows.Select(static row => (long)row[0]!).ToArray());
    }

    [Fact]
    public void AddGeneratedColumn_WhenTableAlreadyHasOne_LeavesRowsAndSchemaUntouched()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "CREATE TABLE items (id INT, version INT ROWVERSION, PRIMARY KEY (id))");
        SqlExecutor.Execute(db, "INSERT INTO items (id) VALUES (1)");

        Assert.Throws<ArgumentException>(() => SqlExecutor.Execute(
            db, "ALTER TABLE items ADD COLUMN second_version INT ROWVERSION"));

        Assert.Null(db.Tables.Catalog.TryGet("items")!.TryGetColumn("second_version"));
        Assert.Equal(1L, Assert.Single(Select(db, "SELECT version FROM items").Rows)[0]);
    }

    [Fact]
    public void AddGeneratedColumns_PreservesDefaultsChecksIndexesAndDecimalMetadata()
    {
        using var db = Open();
        SqlExecutor.Execute(db, """
            CREATE TABLE items (
                id INT,
                name STRING DEFAULT 'base',
                amount DECIMAL(8,2),
                PRIMARY KEY (id),
                CONSTRAINT ck_amount CHECK (amount >= 0))
            """);
        SqlExecutor.Execute(db, "CREATE UNIQUE INDEX ix_items_name ON items (name)");
        SqlExecutor.Execute(db, "INSERT INTO items (id, name, amount) VALUES (1, 'first', 1.25)");

        SqlExecutor.Execute(db, "ALTER TABLE items ADD COLUMN sequence INT AUTO_INCREMENT");
        SqlExecutor.Execute(db, "ALTER TABLE items ADD COLUMN version INT ROWVERSION");

        var schema = db.Tables.Catalog.TryGet("items")!;
        Assert.Equal((byte)8, schema.TryGetColumn("amount")!.DecimalPrecision);
        Assert.Equal((byte)2, schema.TryGetColumn("amount")!.DecimalScale);
        Assert.Equal("'base'", schema.TryGetColumn("name")!.DefaultExpressionSql);
        Assert.Single(schema.CheckConstraints);
        Assert.Single(schema.Indexes);
        Assert.Equal(new object?[] { 1L, 1L },
            Assert.Single(Select(db, "SELECT sequence, version FROM items").Rows));
    }

    [Fact]
    public void AlterPrimaryKey_OnEmptyTable_ReplacesKeyAndPersists()
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, "CREATE TABLE items (id INT, code STRING, PRIMARY KEY (id))");
            var statement = Assert.IsType<AlterTableAlterPrimaryKeyStatement>(
                SqlParser.Parse("ALTER TABLE items ALTER PRIMARY KEY (code)"));
            Assert.Equal(["code"], statement.Columns);
            SqlExecutor.Execute(db, "ALTER TABLE items ADD CONSTRAINT pk_items PRIMARY KEY (code)");
            SqlExecutor.Execute(db, "INSERT INTO items (id, code) VALUES (1, 'one'), (2, 'two')");
            var duplicate = Assert.Throws<TableConstraintException>(() => SqlExecutor.Execute(
                db, "INSERT INTO items (id, code) VALUES (3, 'one')"));
            Assert.Equal(TableConstraintException.UniqueViolation, duplicate.ErrorCode);
        }

        using var reopened = Open();
        Assert.Equal(["code"], reopened.Tables.Catalog.TryGet("items")!.PrimaryKey);
        Assert.Equal(2, Select(reopened, "SELECT id FROM items").Rows.Count);
    }

    [Fact]
    public void AlterPrimaryKey_WithRowsOrForeignKey_MigratesSchemaAndRows()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "CREATE TABLE parent (id INT, code STRING, PRIMARY KEY (id))");
        SqlExecutor.Execute(db, "CREATE TABLE child (id INT, parent_id INT, PRIMARY KEY (id), FOREIGN KEY (parent_id) REFERENCES parent (id))");
        SqlExecutor.Execute(db, "ALTER TABLE parent ALTER PRIMARY KEY (code)");
        Assert.Equal(["code"], db.Tables.Catalog.TryGet("parent")!.PrimaryKey);
        Assert.Equal(["code"], Assert.Single(db.Tables.Catalog.TryGet("child")!.ForeignKeys).PrincipalColumns);
        Assert.Equal(TableColumnType.String, db.Tables.Catalog.TryGet("child")!.TryGetColumn("parent_id")!.DataType);

        SqlExecutor.Execute(db, "CREATE TABLE isolated (id INT, code STRING, PRIMARY KEY (id))");
        SqlExecutor.Execute(db, "INSERT INTO isolated (id, code) VALUES (1, 'one')");
        SqlExecutor.Execute(db, "ALTER TABLE isolated ALTER PRIMARY KEY (code)");
        Assert.Equal(["code"], db.Tables.Catalog.TryGet("isolated")!.PrimaryKey);
        Assert.Equal(1L, Assert.Single(Select(db, "SELECT id FROM isolated WHERE code='one'").Rows)[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DropTable_WithSelfReferentialForeignKey_RemovesTableAndRows(bool insertRows)
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, """
                CREATE TABLE "Nodes" (
                    id INT,
                    parent_id INT,
                    PRIMARY KEY (id),
                    CONSTRAINT fk_nodes_parent FOREIGN KEY (parent_id) REFERENCES "Nodes" (id)
                )
                """);
            if (insertRows)
            {
                SqlExecutor.Execute(db, "INSERT INTO nodes (id) VALUES (1)");
                SqlExecutor.Execute(db, "INSERT INTO nodes (id, parent_id) VALUES (2, 1)");
            }

            var renameError = Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
                db, "ALTER TABLE nodes RENAME TO renamed_nodes"));
            Assert.Contains("fk_nodes_parent", renameError.Message, StringComparison.Ordinal);
            SqlExecutor.Execute(db, "DROP TABLE nodes");
        }

        using var reopened = Open();
        Assert.Null(reopened.Tables.Catalog.TryGet("Nodes"));
        var missing = Assert.IsType<RowsAffectedExecutionResult>(SqlExecutor.Execute(
            reopened, "DROP TABLE IF EXISTS nodes"));
        Assert.Equal(0, missing.RowsAffected);
        SqlExecutor.Execute(reopened, "CREATE TABLE \"Nodes\" (id INT, PRIMARY KEY (id))");
        Assert.Empty(Select(reopened, "SELECT id FROM nodes").Rows);
    }

    [Fact]
    public void DropTable_WithSameNamedReferencingTableInAnotherSchema_RejectsUntilItIsDropped()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "CREATE TABLE inventory.nodes (id INT, parent_id INT, PRIMARY KEY (id), "
            + "CONSTRAINT fk_nodes_parent FOREIGN KEY (parent_id) REFERENCES inventory.nodes (id))");
        SqlExecutor.Execute(db, "CREATE TABLE audit.nodes (id INT, node_id INT, PRIMARY KEY (id), "
            + "CONSTRAINT fk_audit_inventory FOREIGN KEY (node_id) REFERENCES inventory.nodes (id))");
        SqlExecutor.Execute(db, "INSERT INTO inventory.nodes (id) VALUES (1)");
        SqlExecutor.Execute(db, "INSERT INTO audit.nodes (id, node_id) VALUES (2, 1)");

        var dropError = Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
            db, "DROP TABLE IF EXISTS inventory.nodes"));
        Assert.Contains("fk_audit_inventory", dropError.Message, StringComparison.Ordinal);
        Assert.Equal(1L, Assert.Single(Select(db, "SELECT id FROM inventory.nodes").Rows)[0]);
        Assert.Equal(1L, Assert.Single(Select(db, "SELECT node_id FROM audit.nodes").Rows)[0]);

        SqlExecutor.Execute(db, "DROP TABLE audit.nodes");
        SqlExecutor.Execute(db, "DROP TABLE inventory.nodes");
        Assert.Null(db.Tables.Catalog.TryGet(new TableObjectName("inventory", "nodes")));
    }

    [Fact]
    public void AlterPrimaryKey_WithCompositeKey_PersistsCustomNameAndSupportsNativeDrop()
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, "CREATE TABLE items (tenant INT, code STRING, id INT, PRIMARY KEY (id))");
            SqlExecutor.Execute(db, "ALTER TABLE items ADD CONSTRAINT custom_pk PRIMARY KEY (tenant, code)");
            Assert.Equal(["tenant", "code"], db.Tables.Catalog.TryGet("items")!.PrimaryKey);
            Assert.Equal("custom_pk", db.Tables.Catalog.TryGet("items")!.PrimaryKeyConstraintName);
            SqlExecutor.Execute(db, "INSERT INTO items (tenant, code, id) VALUES (1, 'x', 1)");
            var duplicate = Assert.Throws<TableConstraintException>(() => SqlExecutor.Execute(
                db, "INSERT INTO items (tenant, code, id) VALUES (1, 'x', 2)"));
            Assert.Equal(TableConstraintException.UniqueViolation, duplicate.ErrorCode);
        }

        using var reopened = Open();
        Assert.Equal("custom_pk", reopened.Tables.Catalog.TryGet("items")!.PrimaryKeyConstraintName);
        Assert.Equal("custom_pk", Assert.Single(Select(reopened,
            "SELECT constraint_name FROM information_schema.table_constraints WHERE table_name='items'").Rows)[0]);
        SqlExecutor.Execute(reopened, "ALTER TABLE items DROP CONSTRAINT custom_pk");
        SqlExecutor.Execute(reopened, "INSERT INTO items (tenant, code, id) VALUES (1, 'x', 2)");
        Assert.Empty(reopened.Tables.Catalog.TryGet("items")!.PrimaryKey);
        Assert.Null(reopened.Tables.Catalog.TryGet("items")!.PrimaryKeyConstraintName);
        Assert.Equal(2, Select(reopened, "SELECT id FROM items").Rows.Count);
    }

    [Fact]
    public void CreateTable_WithoutPrimaryKey_EvolvesThroughGeneratedColumnsAndPrimaryKey()
    {
        using (var db = Open())
        {
            SqlExecutor.Execute(db, "CREATE TABLE devices (code STRING NOT NULL)");
            Assert.Empty(db.Tables.Catalog.TryGet("devices")!.PrimaryKey);
            SqlExecutor.Execute(db, "INSERT INTO devices (code) VALUES ('keyless'), ('keyless')");
            Assert.Equal(2, Select(db, "SELECT code FROM devices").Rows.Count);
            SqlExecutor.Execute(db, "DELETE FROM devices WHERE code='keyless'");
            Assert.Empty(Select(db, "SELECT code FROM devices").Rows);
        }

        using (var db = Open())
        {
            SqlExecutor.Execute(db, "ALTER TABLE devices ADD COLUMN id INT AUTO_INCREMENT");
            SqlExecutor.Execute(db, "INSERT INTO devices (code) VALUES ('generated')");
            Assert.Equal(1L, Assert.Single(Select(db, "SELECT id FROM devices").Rows)[0]);
            SqlExecutor.Execute(db, "TRUNCATE TABLE devices");
            SqlExecutor.Execute(db, "ALTER TABLE devices ADD CONSTRAINT pk_devices PRIMARY KEY (id)");
            SqlExecutor.Execute(db, "ALTER TABLE devices ADD COLUMN version INT ROWVERSION");
            SqlExecutor.Execute(db, "INSERT INTO devices (code) VALUES ('first'), ('second')");
            Assert.Equal([1L, 2L], Select(db, "SELECT id FROM devices ORDER BY id")
                .Rows.Select(static row => (long)row[0]!).ToArray());
            SqlExecutor.Execute(db, "UPDATE devices SET code = 'updated' WHERE id = 1 AND version = 1");
        }

        using var reopened = Open();
        var schema = reopened.Tables.Catalog.TryGet("devices")!;
        Assert.Equal(["id"], schema.PrimaryKey);
        Assert.True(schema.TryGetColumn("id")!.IsAutoIncrement);
        Assert.True(schema.TryGetColumn("version")!.IsRowVersion);
        Assert.Equal([2L, 1L], Select(reopened, "SELECT version FROM devices ORDER BY id")
            .Rows.Select(static row => (long)row[0]!).ToArray());
        SqlExecutor.Execute(reopened, "INSERT INTO devices (code) VALUES ('third')");
        Assert.Equal(3L, Assert.Single(Select(reopened, "SELECT id FROM devices WHERE code = 'third'").Rows)[0]);
    }

    [Fact]
    public void AlterPrimaryKey_OnKeylessTable_RollsBackFailedChangeAndPreservesConstraints()
    {
        using var db = Open();
        SqlExecutor.Execute(db, """
            CREATE TABLE draft (
                code STRING NOT NULL,
                name STRING DEFAULT 'base',
                CONSTRAINT ck_name CHECK (name <> 'bad'))
            """);
        SqlExecutor.Execute(db, "CREATE UNIQUE INDEX ix_draft_name ON draft (name)");

        Assert.Throws<ArgumentException>(() => SqlExecutor.Execute(
            db, "ALTER TABLE draft ALTER PRIMARY KEY (missing)"));
        Assert.Empty(db.Tables.Catalog.TryGet("draft")!.PrimaryKey);
        Assert.Single(db.Tables.Catalog.TryGet("draft")!.Indexes);
        Assert.Single(db.Tables.Catalog.TryGet("draft")!.CheckConstraints);

        SqlExecutor.Execute(db, "ALTER TABLE draft ALTER PRIMARY KEY (code)");
        SqlExecutor.Execute(db, "INSERT INTO draft (code) VALUES ('one')");
        Assert.Equal("base", Assert.Single(Select(db, "SELECT name FROM draft").Rows)[0]);
        var check = Assert.Throws<TableConstraintException>(() => SqlExecutor.Execute(
            db, "INSERT INTO draft (code, name) VALUES ('two', 'bad')"));
        Assert.Equal(TableConstraintException.CheckViolation, check.ErrorCode);
    }

    private Tsdb Open() => Tsdb.Open(new TsdbOptions { RootDirectory = _root });

    private static SelectExecutionResult Select(Tsdb db, string sql)
        => Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, sql));
}
