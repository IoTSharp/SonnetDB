using System.Buffers.Binary;
using System.Data.Common;
using System.IO.Hashing;
using System.Text;
using SonnetDB.Data;
using SonnetDB.Engine;
using SonnetDB.Model;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;
using SonnetDB.Views;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

public sealed class SqlExecutorMaterializedViewTests : IDisposable
{
    // 固定的旧 v1 文件：一列 value、一行 Int64 42；字节不由当前编码器产生。
    private const string LegacySnapshotHex =
        "5344424D56533031010000002000000001000000010000000000000000000000"
        + "0500000076616C7565012A00000000000000532F07A85344424D5653303100000000";

    [Fact]
    public void MaterializedView_EmptyNullRefreshAndReopen_PersistsGenerationDeclarations()
    {
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database, "CREATE TABLE declaration_items (id INT, amount DECIMAL(20,6), PRIMARY KEY(id))");
            SqlExecutor.Execute(database, "CREATE MATERIALIZED VIEW DeclaredSnapshot AS SELECT id AS ItemID, amount FROM declaration_items");
            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW DeclaredSnapshot");
            var empty = Select(database, "SELECT * FROM DeclaredSnapshot LIMIT 0");
            Assert.Empty(empty.Rows);
            Assert.Equal((byte)20, empty.ColumnInfo![1].NumericPrecision);
            Assert.Equal((byte)6, empty.ColumnInfo![1].NumericScale);
        }
        using (var reopened = Tsdb.Open(Options()))
        {
            var empty = Select(reopened, "SELECT * FROM DeclaredSnapshot");
            Assert.Empty(empty.Rows);
            Assert.Equal(TableColumnType.Decimal, empty.ColumnInfo![1].DataType);
            Assert.Equal((byte)20, empty.ColumnInfo[1].NumericPrecision);
            SqlExecutor.Execute(reopened, "INSERT INTO declaration_items (id, amount) VALUES (1, NULL)");
            SqlExecutor.Execute(reopened, "REFRESH MATERIALIZED VIEW DeclaredSnapshot");
        }
        using var connection = new SndbConnection($"Data Source={_root}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM DeclaredSnapshot";
        using var reader = command.ExecuteReader();
        Assert.Equal(typeof(decimal), reader.GetFieldType(1));
        Assert.Equal(20, reader.GetColumnSchema()[1].NumericPrecision);
        Assert.Equal(6, reader.GetColumnSchema()[1].NumericScale);
        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(1));
        Assert.False(reader.Read());
        Assert.Equal(typeof(decimal), reader.GetFieldType(1));
    }

    [Fact]
    public void LegacyMaterializedGeneration_ReadsRowsRequiresRefreshAndExplicitlyMigrates()
    {
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database, "CREATE TABLE legacy_items (value INT, PRIMARY KEY(value))");
            SqlExecutor.Execute(database, "INSERT INTO legacy_items (value) VALUES (42)");
            SqlExecutor.Execute(database, "CREATE MATERIALIZED VIEW LegacyView AS SELECT value FROM legacy_items");
            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW LegacyView");
            string path = Assert.Single(Directory.GetFiles(database.MaterializedViews.RootDirectory,
                "*.sdbmvsnap", SearchOption.AllDirectories));
            File.WriteAllBytes(path, Convert.FromHexString(LegacySnapshotHex));
        }
        using var connection = new SndbConnection($"Data Source={_root}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM LegacyView";
        using (var reader = command.ExecuteReader())
        {
            Assert.Equal("value", reader.GetName(0));
            AssertRefreshRequired(reader);
            Assert.True(reader.Read());
            Assert.Equal(42L, reader.GetInt64(0));
            Assert.False(reader.Read());
            AssertRefreshRequired(reader);
        }
        command.CommandText = "REFRESH MATERIALIZED VIEW LegacyView";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT * FROM LegacyView LIMIT 0";
        using var refreshed = command.ExecuteReader();
        Assert.Equal(typeof(long), refreshed.GetFieldType(0));
        Assert.Equal("Int64", refreshed.GetDataTypeName(0));
        Assert.False(refreshed.Read());
    }

    private static void AssertRefreshRequired(DbDataReader reader)
    {
        Assert.Contains("REFRESH", Assert.Throws<InvalidOperationException>(() => reader.GetFieldType(0)).Message);
        Assert.Contains("REFRESH", Assert.Throws<InvalidOperationException>(() => reader.GetDataTypeName(0)).Message);
        Assert.Contains("REFRESH", Assert.Throws<InvalidOperationException>(() => reader.GetSchemaTable()).Message);
        Assert.Contains("REFRESH", Assert.Throws<InvalidOperationException>(() => reader.GetColumnSchema()).Message);
    }

    [Fact]
    public void SnapshotCodec_V1LiteralAndV2Declarations_KeepFormatsAndRejectInvalidMetadata()
    {
        string path = Path.Combine(_root, "codec", "declarations.sdbmvsnap");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Convert.FromHexString(LegacySnapshotHex));
        var legacy = MaterializedViewSnapshotCodec.Load(path);
        Assert.Equal(42L, Assert.Single(legacy.Rows)[0]);
        Assert.True(Assert.Single(legacy.ColumnInfo!).RequiresRefresh);

        var result = new SelectExecutionResult(["amount"], [new object?[] { null }])
        {
            ColumnInfo = [new SelectColumnInfo(TableColumnType.Decimal, true)
                { NumericPrecision = 20, NumericScale = 6 }],
        };
        MaterializedViewSnapshotCodec.Save(path, result);
        byte[] baseline = File.ReadAllBytes(path);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(baseline.AsSpan(8, 4)));
        Assert.Equal(result.ColumnInfo, MaterializedViewSnapshotCodec.Load(path).ColumnInfo);
        const int metadata = 32 + 4 + 6;
        foreach ((int offset, byte invalid) in new[]
        {
            (metadata, (byte)11), (metadata + 1, (byte)0x40),
            (metadata + 2, (byte)39), (metadata + 3, (byte)21),
            (metadata, (byte)TableColumnType.String),
        })
        {
            byte[] malformed = (byte[])baseline.Clone();
            malformed[offset] = invalid;
            RewriteSnapshotCrc(malformed);
            File.WriteAllBytes(path, malformed);
            Assert.Throws<InvalidDataException>(() => MaterializedViewSnapshotCodec.Load(path));
        }
        byte[] damagedDeclaration = (byte[])baseline.Clone();
        damagedDeclaration[metadata + 3] = 5;
        File.WriteAllBytes(path, damagedDeclaration);
        Assert.Contains("CRC", Assert.Throws<InvalidDataException>(() => MaterializedViewSnapshotCodec.Load(path)).Message);
        byte[] unknownVersion = (byte[])baseline.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(unknownVersion.AsSpan(8, 4), 6);
        File.WriteAllBytes(path, unknownVersion);
        Assert.Throws<InvalidDataException>(() => MaterializedViewSnapshotCodec.Load(path));
        File.WriteAllBytes(path, baseline[..(metadata + 2)]);
        Assert.Throws<InvalidDataException>(() => MaterializedViewSnapshotCodec.Load(path));
    }

    private static void RewriteSnapshotCrc(byte[] bytes)
        => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 16, 4),
            Crc32.HashToUInt32(bytes.AsSpan(32, bytes.Length - 48)));

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "sndb-materialized-view-" + Guid.NewGuid().ToString("N"));

    public SqlExecutorMaterializedViewTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 测试临时目录由系统后续清理。 */ }
    }

    private TsdbOptions Options() => new() { RootDirectory = _root };

    [Fact]
    public void ParseMaterializedViewStatements_WithSupportedSyntax_ReturnsTypedAst()
    {
        var create = Assert.IsType<CreateMaterializedViewStatement>(SqlParser.Parse(
            "CREATE MATERIALIZED VIEW IF NOT EXISTS active_devices AS SELECT id, name FROM devices"));

        Assert.Equal("active_devices", create.Name);
        Assert.True(create.IfNotExists);
        Assert.Equal("devices", create.Query.Measurement);
        Assert.Equal("SELECT id, name FROM devices", create.DefinitionSql);
        Assert.Equal(
            "active_devices",
            Assert.IsType<RefreshMaterializedViewStatement>(
                SqlParser.Parse("REFRESH MATERIALIZED VIEW active_devices")).Name);
        Assert.True(Assert.IsType<DropMaterializedViewStatement>(
            SqlParser.Parse("DROP MATERIALIZED VIEW IF EXISTS active_devices")).IfExists);
        Assert.IsType<ShowMaterializedViewsStatement>(SqlParser.Parse("SHOW MATERIALIZED VIEWS"));
        Assert.IsType<DescribeMaterializedViewStatement>(
            SqlParser.Parse("DESCRIBE MATERIALIZED VIEW active_devices"));
        Assert.IsType<ExplainStatement>(
            SqlParser.Parse("EXPLAIN SHOW MATERIALIZED VIEWS"));

        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "CREATE OR REPLACE MATERIALIZED VIEW active_devices AS SELECT * FROM devices"));
        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "DROP MATERIALIZED VIEW active_devices CASCADE"));
    }

    [Fact]
    public void ParseMaterializedViewStatements_WithCreateDataModesAndColumnNames_ReturnsTypedAst()
    {
        var withData = Assert.IsType<CreateMaterializedViewStatement>(SqlParser.Parse("""
            CREATE MATERIALIZED VIEW device_snapshot (device_id, device_name)
            AS SELECT id, name FROM devices WITH DATA
            """));
        Assert.Equal(["device_id", "device_name"], withData.ColumnNames);
        Assert.Equal(MaterializedViewCreateDataMode.WithData, withData.CreateDataMode);
        Assert.Equal("SELECT id, name FROM devices", withData.DefinitionSql);

        var withNoData = Assert.IsType<CreateMaterializedViewStatement>(SqlParser.Parse("""
            CREATE MATERIALIZED VIEW empty_snapshot
            AS SELECT id FROM devices WITH NO DATA
            """));
        Assert.Empty(withNoData.ColumnNames);
        Assert.Equal(MaterializedViewCreateDataMode.WithNoData, withNoData.CreateDataMode);

        var withCte = Assert.IsType<CreateMaterializedViewStatement>(SqlParser.Parse("""
            CREATE MATERIALIZED VIEW cte_snapshot (value)
            AS WITH source AS (SELECT 1 AS value)
            SELECT value FROM source WITH NO DATA
            """));
        Assert.Equal(MaterializedViewCreateDataMode.WithNoData, withCte.CreateDataMode);
        Assert.Contains("WITH source AS", withCte.DefinitionSql, StringComparison.Ordinal);

        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "CREATE MATERIALIZED VIEW invalid () AS SELECT 1"));
        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "CREATE MATERIALIZED VIEW invalid (value, VALUE) AS SELECT 1, 2"));
    }

    [Fact]
    public void MaterializedView_WithData_PopulatesImmediatelyAndPreservesColumnNamesAcrossRefreshAndReopen()
    {
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database,
                "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");
            SqlExecutor.Execute(database,
                "INSERT INTO devices (id, name) VALUES (1, 'pump'), (2, 'fan')");

            var definition = Assert.IsType<MaterializedViewDefinition>(SqlExecutor.Execute(database, """
                CREATE MATERIALIZED VIEW device_snapshot (device_id, device_name)
                AS SELECT id, name FROM devices WITH DATA
                """));

            Assert.Equal(MaterializedViewCreateDataMode.WithData, definition.CreateDataMode);
            Assert.Equal(MaterializedViewRefreshStatus.Ready, definition.Status);
            Assert.Equal(["device_id", "device_name"], definition.ColumnNames);
            Assert.Equal(["device_id", "device_name"], Select(database, "SELECT * FROM device_snapshot").Columns);
            Assert.Equal(2, Select(database, "SELECT * FROM device_snapshot").Rows.Count);

            SqlExecutor.Execute(database,
                "INSERT INTO devices (id, name) VALUES (3, 'boiler')");
            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW device_snapshot");
            var refreshed = Select(database, "SELECT * FROM device_snapshot");
            Assert.Equal(["device_id", "device_name"], refreshed.Columns);
            Assert.Equal(3, refreshed.Rows.Count);
        }

        using (var reopened = Tsdb.Open(Options()))
        {
            var definition = reopened.MaterializedViews.Catalog.TryGet("device_snapshot");
            Assert.NotNull(definition);
            Assert.Equal(MaterializedViewCreateDataMode.WithData, definition!.CreateDataMode);
            Assert.Equal(["device_id", "device_name"], definition.ColumnNames);
            Assert.Equal(["device_id", "device_name"], Select(reopened, "SELECT * FROM device_snapshot").Columns);
        }
    }

    [Fact]
    public void MaterializedView_WithNoData_RemainsUnscannableUntilRefreshAndPersistsMode()
    {
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database,
                "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");
            SqlExecutor.Execute(database,
                "INSERT INTO devices (id, name) VALUES (1, 'pump')");

            var definition = Assert.IsType<MaterializedViewDefinition>(SqlExecutor.Execute(database, """
                CREATE MATERIALIZED VIEW empty_snapshot (device_id, device_name)
                AS SELECT id, name FROM devices WITH NO DATA
                """));

            Assert.Equal(MaterializedViewCreateDataMode.WithNoData, definition.CreateDataMode);
            Assert.Equal(MaterializedViewRefreshStatus.Uninitialized, definition.Status);
            Assert.Equal(0, definition.ActiveGeneration);
            Assert.Throws<InvalidOperationException>(() =>
                SqlExecutor.Execute(database, "SELECT * FROM empty_snapshot"));

            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW empty_snapshot");
            var refreshed = Select(database, "SELECT * FROM empty_snapshot");
            Assert.Equal(["device_id", "device_name"], refreshed.Columns);
            Assert.Single(refreshed.Rows);
        }

        using (var reopened = Tsdb.Open(Options()))
        {
            var definition = reopened.MaterializedViews.Catalog.TryGet("empty_snapshot");
            Assert.NotNull(definition);
            Assert.Equal(MaterializedViewCreateDataMode.WithNoData, definition!.CreateDataMode);
            Assert.Equal(["device_id", "device_name"], definition.ColumnNames);
        }
    }

    [Fact]
    public void MaterializedView_ColumnDefinitionList_RejectsStaticallyKnownColumnCountMismatch()
    {
        using var database = Tsdb.Open(Options());
        SqlExecutor.Execute(database,
            "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");
        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(database, """
            CREATE MATERIALIZED VIEW invalid_snapshot (device_id)
            AS SELECT id, name FROM devices WITH NO DATA
            """));
    }

    [Fact]
    public void MaterializedView_ExplicitRefreshAndReopen_PreservesSnapshotIsolation()
    {
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database,
                "CREATE TABLE devices (id INT, name STRING, enabled BOOL, PRIMARY KEY (id))");
            SqlExecutor.Execute(database,
                "INSERT INTO devices (id, name, enabled) VALUES (1, 'pump', TRUE), (2, 'fan', FALSE)");
            var definition = Assert.IsType<MaterializedViewDefinition>(SqlExecutor.Execute(database, """
                CREATE MATERIALIZED VIEW active_devices AS
                SELECT id, name FROM devices WHERE enabled = TRUE
                """));

            Assert.Equal(MaterializedViewRefreshStatus.Uninitialized, definition.Status);
            Assert.Throws<InvalidOperationException>(() =>
                SqlExecutor.Execute(database, "SELECT * FROM active_devices"));

            var firstRefresh = Assert.IsType<RowsAffectedExecutionResult>(SqlExecutor.Execute(
                database,
                "REFRESH MATERIALIZED VIEW active_devices"));
            Assert.Equal(1, firstRefresh.RowsAffected);
            Assert.Equal(
                new object?[] { 1L, "pump" },
                Select(database, "SELECT id, name FROM active_devices").Rows.Single());

            SqlExecutor.Execute(database,
                "INSERT INTO devices (id, name, enabled) VALUES (3, 'boiler', TRUE)");
            Assert.Single(Select(database, "SELECT id FROM active_devices").Rows);

            var secondRefresh = Assert.IsType<RowsAffectedExecutionResult>(SqlExecutor.Execute(
                database,
                "REFRESH MATERIALIZED VIEW active_devices"));
            Assert.Equal(2, secondRefresh.RowsAffected);
            Assert.Equal(
                [1L, 3L],
                Select(database, "SELECT id FROM active_devices ORDER BY id")
                    .Rows.Select(static row => (long)row[0]!).ToArray());

            var show = Select(database, "SHOW MATERIALIZED VIEWS");
            Assert.Equal(
                ["name", "status", "definition_version", "active_generation", "row_count", "refreshed_utc", "error"],
                show.Columns);
            Assert.Equal("ready", show.Rows.Single()[1]);
            Assert.Equal(2L, show.Rows.Single()[4]);

            var informationSchema = Select(database, """
                SELECT table_name, status, row_count
                FROM information_schema.materialized_views
                WHERE table_name = 'active_devices'
                """);
            Assert.Equal(new object?[] { "active_devices", "ready", 2L }, informationSchema.Rows.Single());

            var tableMetadata = Select(database, """
                SELECT table_name, table_type
                FROM information_schema.tables
                WHERE table_name = 'active_devices'
                """);
            Assert.Equal(new object?[] { "active_devices", "MATERIALIZED VIEW" }, tableMetadata.Rows.Single());
        }

        using var reopened = Tsdb.Open(Options());
        Assert.Equal(
            ["pump", "boiler"],
            Select(reopened, "SELECT name FROM active_devices ORDER BY id")
                .Rows.Select(static row => (string)row[0]!).ToArray());
        var describe = Select(reopened, "DESCRIBE MATERIALIZED VIEW active_devices");
        Assert.Equal("devices", describe.Rows.Single()[2]);
        Assert.Equal("ready", describe.Rows.Single()[4]);

        var explain = Select(reopened, "EXPLAIN SELECT * FROM active_devices");
        Assert.Contains(
            explain.Rows,
            static row => Equals(row[0], "access_path") && Equals(row[1], "materialized_view_snapshot"));
    }

    [Fact]
    public void RefreshMaterializedView_WhenNewGenerationFails_KeepsPreviousGenerationReadable()
    {
        SelectColumnInfo[] previousDeclarations;
        using (var database = Tsdb.Open(Options()))
        {
            SqlExecutor.Execute(database,
                "CREATE TABLE divisors (id INT, divisor INT, PRIMARY KEY (id))");
            SqlExecutor.Execute(database,
                "INSERT INTO divisors (id, divisor) VALUES (1, 4)");
            SqlExecutor.Execute(database, """
                CREATE MATERIALIZED VIEW quotients AS
                SELECT id, 100 / divisor AS quotient FROM divisors
                """);
            SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW quotients");
            long previousGeneration = database.MaterializedViews.Catalog.TryGet("quotients")!.ActiveGeneration;
            previousDeclarations = Select(database, "SELECT id, quotient FROM quotients LIMIT 0").ColumnInfo!.ToArray();
            Assert.Equal(new TableColumnType?[] { TableColumnType.Int64, TableColumnType.Float64 },
                previousDeclarations.Select(column => column.DataType).ToArray());

            SqlExecutor.Execute(database,
                "INSERT INTO divisors (id, divisor) VALUES (2, 0)");
            Assert.Throws<InvalidOperationException>(() =>
                SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW quotients"));

            var failed = database.MaterializedViews.Catalog.TryGet("quotients")!;
            Assert.Equal(MaterializedViewRefreshStatus.Failed, failed.Status);
            Assert.Equal(previousGeneration, failed.ActiveGeneration);
            Assert.Contains("除数不能为 0", failed.LastError, StringComparison.Ordinal);
            Assert.Equal(previousDeclarations,
                Select(database, "SELECT id, quotient FROM quotients LIMIT 0").ColumnInfo);
            Assert.Equal(
                new object?[] { 1L, 25.0 },
                Select(database, "SELECT id, quotient FROM quotients").Rows.Single());
        }

        using var reopened = Tsdb.Open(Options());
        Assert.Equal(previousDeclarations,
            Select(reopened, "SELECT id, quotient FROM quotients LIMIT 0").ColumnInfo);
        Assert.Equal(
            new object?[] { 1L, 25.0 },
            Select(reopened, "SELECT id, quotient FROM quotients").Rows.Single());
        Assert.Equal(
            MaterializedViewRefreshStatus.Failed,
            reopened.MaterializedViews.Catalog.TryGet("quotients")!.Status);
    }

    [Fact]
    public async Task RefreshMaterializedView_WhileBuildingNewGeneration_ReadsPreviousGeneration()
    {
        string managerRoot = Path.Combine(_root, "manager");
        var manager = new MaterializedViewManager(managerRoot);
        manager.Create(MaterializedViewDefinition.Create("snapshot", "SELECT 1 AS value"));
        manager.Refresh("snapshot", static () => Result(1L));

        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task refresh = Task.Run(() => manager.Refresh("snapshot", () =>
        {
            started.Set();
            release.Wait();
            return Result(2L);
        }));

        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(MaterializedViewRefreshStatus.Refreshing, manager.Catalog.TryGet("snapshot")!.Status);
        Assert.Equal(1L, manager.ReadSnapshot("snapshot").Rows.Single()[0]);
        Assert.Throws<InvalidOperationException>(() =>
            manager.Refresh("snapshot", static () => Result(3L)));

        release.Set();
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2L, manager.ReadSnapshot("snapshot").Rows.Single()[0]);
    }

    [Fact]
    public void RefreshMaterializedView_InsideLightTransaction_IsRejectedWithoutPublishingGeneration()
    {
        using var database = Tsdb.Open(Options());
        SqlExecutor.Execute(database,
            "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");
        SqlExecutor.Execute(database,
            "INSERT INTO devices (id, name) VALUES (1, 'pump')");
        SqlExecutor.Execute(database,
            "CREATE MATERIALIZED VIEW device_cache AS SELECT id, name FROM devices");
        SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW device_cache");
        var before = database.MaterializedViews.Catalog.TryGet("device_cache")!;

        SqlExecutor.Execute(database,
            "INSERT INTO devices (id, name) VALUES (2, 'fan')");
        var exception = Assert.Throws<NotSupportedException>(() =>
            SqlExecutor.ExecuteScript(database, """
                BEGIN;
                REFRESH MATERIALIZED VIEW device_cache;
                COMMIT;
                """));

        Assert.Contains("不能在活动轻事务内执行", exception.Message, StringComparison.Ordinal);
        var after = database.MaterializedViews.Catalog.TryGet("device_cache")!;
        Assert.Equal(before.ActiveGeneration, after.ActiveGeneration);
        Assert.Equal(MaterializedViewRefreshStatus.Ready, after.Status);
        Assert.Equal([1L], Select(database, "SELECT id FROM device_cache")
            .Rows.Select(static row => (long)row[0]!).ToArray());
    }

    [Fact]
    public void MaterializedViewManager_OnRestart_RecoversInterruptedRefreshAndRemovesUnpublishedArtifacts()
    {
        string managerRoot = Path.Combine(_root, "recovery-manager");
        var original = new MaterializedViewManager(managerRoot);
        original.Create(MaterializedViewDefinition.Create("snapshot", "SELECT 1 AS value"));
        original.Refresh("snapshot", static () => Result(1L));
        var ready = original.Catalog.TryGet("snapshot")!;
        var interrupted = ready.WithRefreshStarted();
        MaterializedViewDefinitionCodec.Save(original.CatalogPath, [interrupted]);

        string unpublishedGeneration = original.GetGenerationPath(ready.StorageId, 2);
        MaterializedViewSnapshotCodec.Save(unpublishedGeneration, Result(2L));
        string temporaryArtifact = unpublishedGeneration + ".tmp-crash";
        File.WriteAllText(temporaryArtifact, "partial");

        var recovered = new MaterializedViewManager(managerRoot);
        var definition = recovered.Catalog.TryGet("snapshot")!;

        Assert.Equal(MaterializedViewRefreshStatus.Failed, definition.Status);
        Assert.Equal(ready.ActiveGeneration, definition.ActiveGeneration);
        Assert.Contains("被进程终止", definition.LastError, StringComparison.Ordinal);
        Assert.Equal(1L, recovered.ReadSnapshot("snapshot").Rows.Single()[0]);
        Assert.False(File.Exists(unpublishedGeneration));
        Assert.False(File.Exists(temporaryArtifact));
    }

    [Fact]
    public void Select_MaterializedViewWithJoinAggregationAndLogicalView_ReturnsRows()
    {
        using var database = Tsdb.Open(Options());
        SqlExecutor.Execute(database,
            "CREATE TABLE sites (id INT, name STRING, PRIMARY KEY (id))");
        SqlExecutor.Execute(database,
            "CREATE TABLE devices (id INT, site_id INT, enabled BOOL, PRIMARY KEY (id))");
        SqlExecutor.Execute(database,
            "INSERT INTO sites (id, name) VALUES (10, 'north'), (20, 'south')");
        SqlExecutor.Execute(database, """
            INSERT INTO devices (id, site_id, enabled)
            VALUES (1, 10, TRUE), (2, 10, FALSE), (3, 20, TRUE)
            """);
        SqlExecutor.Execute(database, """
            CREATE MATERIALIZED VIEW device_cache AS
            SELECT id, site_id, enabled FROM devices
            """);
        SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW device_cache");
        SqlExecutor.Execute(database, """
            CREATE VIEW active_device_cache AS
            SELECT id, site_id FROM device_cache WHERE enabled = TRUE
            """);

        var selected = Select(database, """
            SELECT s.name AS site, COUNT(*) AS device_count
            FROM active_device_cache d
            JOIN sites s ON d.site_id = s.id
            GROUP BY s.name
            ORDER BY site
            """);

        Assert.Equal(
            [new object?[] { "north", 1L }, new object?[] { "south", 1L }],
            selected.Rows);
    }

    [Fact]
    public void MaterializedViewDependencies_BlockMutationAndDropUntilDependentsAreRemoved()
    {
        using var database = Tsdb.Open(Options());
        SqlExecutor.Execute(database,
            "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");
        SqlExecutor.Execute(database,
            "CREATE VIEW device_names AS SELECT id, name FROM devices");
        SqlExecutor.Execute(database,
            "CREATE MATERIALIZED VIEW cached_names AS SELECT id, name FROM device_names");
        SqlExecutor.Execute(database, "REFRESH MATERIALIZED VIEW cached_names");
        SqlExecutor.Execute(database,
            "CREATE VIEW public_names AS SELECT name FROM cached_names");

        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(database, "DROP TABLE devices"));
        Assert.Throws<InvalidOperationException>(() =>
            SqlExecutor.Execute(database, "ALTER TABLE devices ADD COLUMN enabled BOOL"));
        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(database, "DROP VIEW device_names"));
        Assert.Throws<InvalidOperationException>(() =>
            SqlExecutor.Execute(database, "DROP MATERIALIZED VIEW cached_names"));

        SqlExecutor.Execute(database, "DROP VIEW public_names");
        SqlExecutor.Execute(database, "DROP MATERIALIZED VIEW cached_names");
        SqlExecutor.Execute(database, "DROP VIEW device_names");
        Assert.Equal(
            1,
            Assert.IsType<RowsAffectedExecutionResult>(
                SqlExecutor.Execute(database, "DROP TABLE devices")).RowsAffected);
    }

    [Fact]
    public void CreateMaterializedView_WithUnknownSelfParameterOrConflictingName_Throws()
    {
        using var database = Tsdb.Open(Options());
        SqlExecutor.Execute(database,
            "CREATE TABLE devices (id INT, name STRING, PRIMARY KEY (id))");

        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW missing_cache AS SELECT * FROM missing"));
        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW recursive_cache AS SELECT * FROM recursive_cache"));
        Assert.Throws<ArgumentException>(() => SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW parameterized_cache AS SELECT * FROM devices WHERE id = @id"));
        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW devices AS SELECT * FROM devices"));

        var first = Assert.IsType<MaterializedViewDefinition>(SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW device_names AS SELECT name FROM devices"));
        var second = Assert.IsType<MaterializedViewDefinition>(SqlExecutor.Execute(
            database,
            "CREATE MATERIALIZED VIEW IF NOT EXISTS device_names AS SELECT id FROM devices"));
        Assert.Same(first, second);
        Assert.Throws<InvalidOperationException>(() => SqlExecutor.Execute(
            database,
            "CREATE VIEW device_names AS SELECT name FROM devices"));
    }

    [Fact]
    public void MaterializedViewSnapshotCodec_AllSupportedTypes_RoundTripsAndDetectsCorruption()
    {
        string path = Path.Combine(_root, "codec", "snapshot.sdbmvsnap");
        var dateTime = new DateTime(638900000000000000, DateTimeKind.Utc);
        var dateTimeOffset = new DateTimeOffset(638900000000000000, TimeSpan.FromHours(8));
        var result = new SelectExecutionResult(
            [
                "null", "int64", "uint64", "float64", "decimal", "bool", "string",
                "datetime", "datetimeoffset", "blob", "vector", "geopoint"
            ],
            [
                new object?[]
                {
                    null,
                    -42L,
                    ulong.MaxValue,
                    1.25d,
                    123.456m,
                    true,
                    "设备-A",
                    dateTime,
                    dateTimeOffset,
                    new byte[] { 0, 1, 255 },
                    new float[] { 1.5f, -2.25f },
                    GeoPoint.Create(39.9, 116.4),
                },
            ]);

        MaterializedViewSnapshotCodec.Save(path, result);
        var loaded = MaterializedViewSnapshotCodec.Load(path);

        Assert.Equal(result.Columns, loaded.Columns);
        var row = loaded.Rows.Single();
        Assert.Null(row[0]);
        Assert.Equal(-42L, row[1]);
        Assert.Equal(ulong.MaxValue, row[2]);
        Assert.Equal(1.25d, row[3]);
        Assert.Equal(123.456m, row[4]);
        Assert.Equal(true, row[5]);
        Assert.Equal("设备-A", row[6]);
        Assert.Equal(dateTime, row[7]);
        Assert.Equal(dateTimeOffset, row[8]);
        Assert.Equal(new byte[] { 0, 1, 255 }, Assert.IsType<byte[]>(row[9]));
        Assert.Equal(new float[] { 1.5f, -2.25f }, Assert.IsType<float[]>(row[10]));
        Assert.Equal(GeoPoint.Create(39.9, 116.4), row[11]);

        byte[] bytes = File.ReadAllBytes(path);
        bytes[HeaderOffset(bytes)] ^= 0x01;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => MaterializedViewSnapshotCodec.Load(path));
    }

    [Fact]
    public void MaterializedViewDefinitionCodec_V2RoundTripsAndReadsLegacyV1()
    {
        string path = Path.Combine(_root, "catalog", MaterializedViewDefinitionCodec.FileName);
        var query = Assert.IsType<SelectStatement>(SqlParser.Parse("SELECT 1 AS value"));
        var definition = MaterializedViewDefinition.Create(
            "v2_snapshot",
            "SELECT 1 AS value",
            query,
            ["renamed_value"],
            MaterializedViewCreateDataMode.WithNoData,
            DateTime.UtcNow.Ticks);
        MaterializedViewDefinitionCodec.Save(path, [definition]);

        byte[] v2 = File.ReadAllBytes(path);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(v2.AsSpan(8, 4)));
        var loaded = MaterializedViewDefinitionCodec.Load(path).Single();
        Assert.Equal(["renamed_value"], loaded.ColumnNames);
        Assert.Equal(MaterializedViewCreateDataMode.WithNoData, loaded.CreateDataMode);

        File.WriteAllBytes(path, BuildLegacyMaterializedViewCatalog());
        var legacy = MaterializedViewDefinitionCodec.Load(path).Single();
        Assert.Empty(legacy.ColumnNames);
        Assert.Equal(MaterializedViewCreateDataMode.LegacyDeferred, legacy.CreateDataMode);
    }

    [Fact]
    public void MaterializedViewDefinitionCodec_CorruptedPayload_ThrowsInvalidDataException()
    {
        string path = Path.Combine(_root, "catalog", MaterializedViewDefinitionCodec.FileName);
        var definition = MaterializedViewDefinition.Create("device_names", "SELECT name FROM devices");
        MaterializedViewDefinitionCodec.Save(path, [definition]);

        var loaded = MaterializedViewDefinitionCodec.Load(path).Single();
        Assert.Equal("device_names", loaded.Name);
        Assert.Equal(["devices"], loaded.Dependencies);
        Assert.Equal(1, loaded.DefinitionVersion);

        byte[] bytes = File.ReadAllBytes(path);
        bytes[48] ^= 0x01;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => MaterializedViewDefinitionCodec.Load(path));
    }

    private static SelectExecutionResult Select(Tsdb database, string sql)
        => Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(database, sql));

    private static SelectExecutionResult Result(long value)
        => new(["value"], [new object?[] { value }]);

    private static byte[] BuildLegacyMaterializedViewCatalog()
    {
        byte[] payload;
        using (var stream = new MemoryStream())
        {
            WriteGuid(stream, Guid.NewGuid());
            WriteString(stream, "legacy_snapshot");
            WriteString(stream, "SELECT 1 AS value");
            WriteInt32(stream, 0);
            WriteInt64(stream, 1);
            WriteInt64(stream, DateTime.UtcNow.Ticks);
            stream.WriteByte((byte)MaterializedViewRefreshStatus.Uninitialized);
            WriteInt64(stream, 0);
            WriteInt64(stream, 0);
            WriteInt64(stream, 0);
            WriteInt64(stream, 0);
            WriteInt32(stream, -1);
            payload = stream.ToArray();
        }

        byte[] header = new byte[32];
        "SDBMVC01"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), 32);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16, 4), 1);

        byte[] footer = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(0, 4), Crc32.HashToUInt32(payload));
        "SDBMVC01"u8.CopyTo(footer.AsSpan(4));

        using var result = new MemoryStream();
        result.Write(header);
        result.Write(payload);
        result.Write(footer);
        return result.ToArray();
    }

    private static void WriteGuid(Stream stream, Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        stream.Write(bytes);
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static int HeaderOffset(byte[] bytes)
    {
        Assert.True(bytes.Length > 48);
        return 40;
    }
}
