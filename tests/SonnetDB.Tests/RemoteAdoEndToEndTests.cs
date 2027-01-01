using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Data;
using SonnetDB.Data.Remote;
using SonnetDB.Hosting;
using SonnetDB.Model;
using SonnetDB.Tables;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>
/// 端到端测试：启动真实 Kestrel + 用 <see cref="SndbConnection"/> 远程模式作为客户端调用。
/// 验证 PR #33：远程客户端 + 嵌入式客户端共享同一套 ADO.NET API，仅 ConnectionString scheme 不同。
/// </summary>
public sealed class RemoteAdoEndToEndTests : IAsyncLifetime
{
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private string? _dataRoot;
    private const string _adminToken = "remote-admin";
    private const string _readOnlyToken = "remote-ro";
    private const string _dbName = "remote_e2e";

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sndb-remote-ado-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);

        var options = new ServerOptions
        {
            DataRoot = _dataRoot,
            AutoLoadExistingDatabases = true,
            AllowAnonymousProbes = true,
            Tokens = new Dictionary<string, string>
            {
                [_adminToken] = ServerRoles.Admin,
                [_readOnlyToken] = ServerRoles.ReadOnly,
            },
        };
        _app = TestServerHost.Build(options);
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
        _baseUrl = addresses.Addresses.First();

        // 创建数据库
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _adminToken);
        var resp = await http.PostAsync("/v1/db", new StringContent(
            $"{{\"name\":\"{_dbName}\"}}", System.Text.Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (_dataRoot is not null && Directory.Exists(_dataRoot))
        {
            try { Directory.Delete(_dataRoot, recursive: true); } catch { /* best-effort */ }
        }
    }

    private string RemoteConnString(string token = _adminToken)
        => $"Data Source=sonnetdb+http://{new Uri(_baseUrl).Authority}/{_dbName};Token={token};Timeout=30";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteScript_SharesLexingWithTempDetection_AndPreservesBoundaries(bool asynchronous)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = OpenRemote();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TEMP TABLE t_probe(Id INT,Label STRING,PRIMARY KEY(Id));"
            + " /* ; */ INSERT INTO t_probe(Id,Label) VALUES(1,'lane;''1');"
            + (asynchronous ? " -- trailing ;" : " /* trailing ; */");
        Assert.Equal(1, asynchronous ? await command.ExecuteNonQueryAsync(deadline.Token) : command.ExecuteNonQuery());
        command.CommandText = "SELECT Label FROM t_probe WHERE Id=1";
        Assert.Equal("lane;'1", await command.ExecuteScalarAsync(deadline.Token));

        command.CommandText = string.Join(';', Enumerable.Range(2, 129)
            .Select(i => $"INSERT INTO t_probe(Id,Label) VALUES({i},'blocked')"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteNonQueryAsync(deadline.Token));
        command.CommandText = "SELECT count(*) FROM t_probe";
        Assert.Equal(1L, await command.ExecuteScalarAsync(deadline.Token));
    }

    [Fact]
    public async Task RemoteScript_TriggerBodySemicolonStaysInsideItsStatement()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = OpenRemote();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE script_probe (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync(deadline.Token);
        command.CommandText = """
            CREATE TRIGGER script_normalize BEFORE INSERT ON script_probe FOR EACH ROW
            LANGUAGE SQL AS BEGIN
                SET NEW.value = NEW.value + 1;
            END;
            INSERT INTO script_probe (id, value) VALUES (1, 40)
            """;
        Assert.Equal(1, await command.ExecuteNonQueryAsync(deadline.Token));
        command.CommandText = "SELECT value FROM script_probe WHERE id = 1";
        Assert.Equal(41L, await command.ExecuteScalarAsync(deadline.Token));
    }

    [Fact]
    public async Task RemoteScript_MissingPreciseParameterRejectsBeforeWritingPrefix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = OpenRemote();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE script_missing(id INT, stamp DATETIME2 NULL, PRIMARY KEY(id))";
        await command.ExecuteNonQueryAsync(deadline.Token);
        command.CommandText = "INSERT INTO script_missing(id) VALUES(1); INSERT INTO script_missing(id, stamp) VALUES(2, @missing)";
        command.Parameters.AddWithValue("@known", DateTime.UnixEpoch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteNonQueryAsync(deadline.Token));
        command.CommandText = "INSERT INTO script_missing(id, stamp) VALUES(1, ?); INSERT INTO script_missing(id, stamp) VALUES(2, ?)";
        Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());
        command.Parameters.Clear();
        command.CommandText = "SELECT count(*) FROM script_missing";
        Assert.Equal(0L, await command.ExecuteScalarAsync(deadline.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteScript_PreciseParametersBindPerStatementAndPreserveTicks(bool positional)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = OpenRemote();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE script_dates(id INT, stamp DATETIME2 NULL, PRIMARY KEY(id))";
        await command.ExecuteNonQueryAsync(deadline.Token);
        var first = DateTime.UnixEpoch.AddTicks(1);
        var second = first.AddTicks(4);
        command.CommandText = positional
            ? "INSERT INTO script_dates(id, stamp) VALUES(1, ?); /* ? */ INSERT INTO script_dates(id, stamp) VALUES(2, ?); INSERT INTO script_dates(id, stamp) VALUES(3, ?)"
            : "INSERT INTO script_dates(id, stamp) VALUES(1, @first); /* @skip */ INSERT INTO script_dates(id, stamp) VALUES(2, :second); INSERT INTO script_dates(id, stamp) VALUES(3, @FIRST)";
        command.Parameters.AddWithValue("@first", first);
        command.Parameters.AddWithValue("@second", second);
        if (positional)
        {
            command.Parameters.AddWithValue("@third", first);
            command.ExecuteNonQuery();
        }
        else
            await command.ExecuteNonQueryAsync(deadline.Token);
        command.Parameters.Clear();
        command.CommandText = "SELECT stamp FROM script_dates ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(deadline.Token);
        Assert.True(await reader.ReadAsync(deadline.Token));
        Assert.Equal(first, reader.GetValue(0));
        Assert.True(await reader.ReadAsync(deadline.Token));
        Assert.Equal(second, reader.GetValue(0));
        Assert.True(await reader.ReadAsync(deadline.Token));
        Assert.Equal(first, reader.GetValue(0));
        Assert.False(await reader.ReadAsync(deadline.Token));
    }

    [Fact]
    public async Task RemoteScript_ReaderStatusConflict_PreservesOnlyWrittenPrefix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = OpenRemote();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE MEASUREMENT lane (readerStatus FIELD INT)";
        await command.ExecuteNonQueryAsync(deadline.Token);
        command.CommandText = "INSERT INTO lane (time,readerStatus) VALUES (101,1);"
            + "INSERT INTO lane (time,readerStatus) VALUES (102,'bad');"
            + "INSERT INTO lane (time,readerStatus) VALUES (103,3)";
        var error = await Assert.ThrowsAsync<SndbServerException>(() => command.ExecuteNonQueryAsync(deadline.Token));
        Assert.Equal("sql_error", error.Error);
        Assert.Contains("readerStatus", error.ServerMessage, StringComparison.OrdinalIgnoreCase);
        command.CommandText = "SELECT time,readerStatus FROM lane";
        await using var reader = await command.ExecuteReaderAsync(deadline.Token);
        Assert.True(await reader.ReadAsync(deadline.Token));
        Assert.Equal(101, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
        Assert.False(await reader.ReadAsync(deadline.Token));
    }

    private SndbConnection OpenRemote(string token = _adminToken)
    {
        var c = new SndbConnection(RemoteConnString(token));
        c.Open();
        return c;
    }

    private SndbConnection OpenAdoSchemaMatrixConnection(string mode)
    {
        if (string.Equals(mode, "remote", StringComparison.Ordinal))
            return OpenRemote();

        var path = Path.Combine(
            _dataRoot ?? Path.GetTempPath(),
            "embedded-ado-schema-matrix-" + Guid.NewGuid().ToString("N"));
        var connection = new SndbConnection($"Data Source={path}");
        connection.Open();
        return connection;
    }

    [Fact]
    public void ConnectionString_Scheme_DispatchesToRemote()
    {
        using var c = OpenRemote();
        Assert.Equal(SndbProviderMode.Remote, c.ProviderMode);
        Assert.Equal(ConnectionState.Open, c.State);
        Assert.Null(c.UnderlyingTsdb); // 远程模式没有本地 Tsdb
        Assert.Equal(_dbName, c.Database);
    }

    [Fact]
    public void EmbeddedConnectionString_StaysEmbedded()
    {
        // 与远程同一连接字符串体系，仅 scheme 不同 → 自动走嵌入式实现
        var path = Path.Combine(Path.GetTempPath(), "sndb-emb-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var c = new SndbConnection($"Data Source={path}");
            c.Open();
            Assert.Equal(SndbProviderMode.Embedded, c.ProviderMode);
            Assert.NotNull(c.UnderlyingTsdb);
        }
        finally
        {
            try { Directory.Delete(path, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Remote_CreateInsertSelect_RoundTrip()
    {
        using var c = OpenRemote();
        using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT cpu (host TAG, value FIELD FLOAT)";
            ddl.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.CommandText = "INSERT INTO cpu (time, host, value) VALUES (1000, 'a', 1.5), (2000, 'a', 2.5)";
            Assert.Equal(2, ins.ExecuteNonQuery());
        }
        using var sel = c.CreateCommand();
        sel.CommandText = "SELECT time, host, value FROM cpu";
        using var r = sel.ExecuteReader();

        Assert.Equal(3, r.FieldCount);
        Assert.Equal("time", r.GetName(0));
        Assert.True(r.HasRows);
        Assert.True(r.Read());
        Assert.Equal(1000L, r.GetInt64(0));
        Assert.Equal("a", r.GetString(1));
        Assert.Equal(1.5, r.GetDouble(2));
        Assert.True(r.Read());
        Assert.Equal(2000L, r.GetInt64(0));
        Assert.False(r.Read());
        Assert.Equal(-1, r.RecordsAffected);
    }

    [Theory]
    [InlineData("rest")]
    [InlineData("auto")]
    public void Remote_Int64Boundary_RoundTripsAndReportsAdoMetadata(string protocol)
    {
        using var connection = new SndbConnection(RemoteConnString() + ";Protocol=" + protocol);
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE int64_boundary (id INT, exact_text STRING, PRIMARY KEY (id))";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO int64_boundary (id, exact_text) VALUES "
                + "(-9223372036854775808, '9223372036854775808'), "
                + "(9007199254740993, '9007199254740993'), "
                + "(9223372036854775807, '9223372036854775807')";
            Assert.Equal(3, command.ExecuteNonQuery());
        }

        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id, exact_text FROM int64_boundary ORDER BY id";
        using var reader = query.ExecuteReader();
        Assert.Equal(typeof(long), reader.GetFieldType(0));
        Assert.Equal(nameof(Int64), reader.GetDataTypeName(0));
        var schema = Assert.IsType<DataTable>(reader.GetSchemaTable());
        Assert.Equal((short)19, schema.Rows[0][SchemaTableColumn.NumericPrecision]);
        Assert.Equal((int)DbType.Int64, schema.Rows[0][SchemaTableColumn.ProviderType]);
        Assert.Equal(typeof(string), reader.GetFieldType(1));
        Assert.True(reader.Read());
        Assert.Equal(long.MinValue, reader.GetInt64(0));
        Assert.True(reader.Read());
        Assert.Equal(9007199254740993L, reader.GetInt64(0));
        Assert.Equal("9007199254740993", reader.GetString(1));
        Assert.True(reader.Read());
        Assert.Equal(long.MaxValue, reader.GetInt64(0));
        Assert.False(reader.Read());

        using var decimalQuery = connection.CreateCommand();
        decimalQuery.CommandText = "SELECT CAST('18446744073709551616' AS DECIMAL)";
        using var decimalReader = decimalQuery.ExecuteReader();
        Assert.Equal(typeof(decimal), decimalReader.GetFieldType(0));
        Assert.True(decimalReader.Read());
        Assert.Equal(18446744073709551616m, decimalReader.GetDecimal(0));
    }

    [Fact]
    public async Task Remote_CreateMeasurementIfNotExists_ConcurrentRequestsAreIdempotent()
    {
        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var connection = new SndbConnection(RemoteConnString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE MEASUREMENT IF NOT EXISTS remote_device_status (device TAG, online FIELD BOOL)";
            return await command.ExecuteNonQueryAsync();
        });

        var affected = await Task.WhenAll(tasks);

        Assert.All(affected, count => Assert.Equal(0, count));
        await using var verifyConnection = new SndbConnection(RemoteConnString());
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = "DESCRIBE MEASUREMENT remote_device_status";
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void AdoGetSchema_EmbeddedAndRemote_ReturnsTablesColumnsAndIndexes(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE schema_sites (id INT, PRIMARY KEY (id))";
            Assert.Equal(0, ddl.ExecuteNonQuery());
            ddl.CommandText = "CREATE TABLE schema_devices (id INT AUTO_INCREMENT, site_id INT, name STRING NULL, enabled BOOL DEFAULT TRUE, version INT ROWVERSION, PRIMARY KEY (id), CONSTRAINT fk_schema_devices_sites FOREIGN KEY (site_id) REFERENCES schema_sites (id) ON DELETE SET NULL)";
            Assert.Equal(0, ddl.ExecuteNonQuery());
            ddl.CommandText = "CREATE UNIQUE INDEX ux_schema_devices_name ON schema_devices (name)";
            Assert.Equal(0, ddl.ExecuteNonQuery());
            ddl.CommandText = "CREATE VIEW schema_devices_view AS SELECT id, name FROM schema_devices";
            Assert.Equal(0, ddl.ExecuteNonQuery());
            ddl.CommandText = "CREATE DOCUMENT COLLECTION schema_docs";
            Assert.Equal(0, ddl.ExecuteNonQuery());
        }

        var collections = connection.GetSchema();
        Assert.Contains(
            collections.Rows.Cast<DataRow>(),
            row => string.Equals((string)row["CollectionName"], "Tables", StringComparison.Ordinal));

        var tables = connection.GetSchema("Tables", [null, null, "schema_devices", null]);
        var table = Assert.Single(tables.Rows.Cast<DataRow>());
        Assert.Equal(connection.Database, table["TABLE_CATALOG"]);
        Assert.Equal("main", table["TABLE_SCHEMA"]);
        Assert.Equal("schema_devices", table["TABLE_NAME"]);
        Assert.Equal("BASE TABLE", table["TABLE_TYPE"]);

        var columns = connection.GetSchema("Columns", [null, null, "schema_devices", null]);
        Assert.Equal(
            ["id", "site_id", "name", "enabled", "version"],
            columns.Rows.Cast<DataRow>().Select(static row => (string)row["COLUMN_NAME"]).ToArray());
        Assert.Contains(
            columns.Rows.Cast<DataRow>(),
            row => string.Equals((string)row["COLUMN_NAME"], "id", StringComparison.Ordinal)
                && (bool)row["IS_PRIMARY_KEY"]
                && (bool)row["IS_AUTO_INCREMENT"]
                && !(bool)row["IS_NULLABLE"]
                && string.Equals((string)row["DATA_TYPE"], "INT", StringComparison.Ordinal));
        Assert.Contains(
            columns.Rows.Cast<DataRow>(),
            row => string.Equals((string)row["COLUMN_NAME"], "name", StringComparison.Ordinal)
                && !(bool)row["IS_AUTO_INCREMENT"]);
        Assert.Contains(
            columns.Rows.Cast<DataRow>(),
            row => string.Equals((string)row["COLUMN_NAME"], "enabled", StringComparison.Ordinal)
                && string.Equals((string)row["COLUMN_DEFAULT"], "TRUE", StringComparison.Ordinal));
        Assert.Contains(
            columns.Rows.Cast<DataRow>(),
            row => string.Equals((string)row["COLUMN_NAME"], "version", StringComparison.Ordinal)
                && (bool)row["IS_ROW_VERSION"]);

        var indexes = connection.GetSchema("Indexes", [null, null, "schema_devices", "ux_schema_devices_name"]);
        var index = Assert.Single(indexes.Rows.Cast<DataRow>());
        Assert.Equal("ux_schema_devices_name", index["INDEX_NAME"]);
        Assert.True((bool)index["IS_UNIQUE"]);
        Assert.Equal("name", index["COLUMN_NAME"]);

        var views = connection.GetSchema("Views", [null, null, "schema_devices_view", null]);
        var view = Assert.Single(views.Rows.Cast<DataRow>());
        Assert.Equal("main", view["TABLE_SCHEMA"]);
        Assert.Equal("schema_devices_view", view["TABLE_NAME"]);
        Assert.Equal("VIEW", view["TABLE_TYPE"]);

        var foreignKeys = connection.GetSchema("ForeignKeys", [null, null, "schema_devices", "fk_schema_devices_sites"]);
        var foreignKey = Assert.Single(foreignKeys.Rows.Cast<DataRow>());
        Assert.Equal("main", foreignKey["TABLE_SCHEMA"]);
        Assert.Equal("main", foreignKey["PRINCIPAL_TABLE_SCHEMA"]);
        Assert.Equal("site_id", foreignKey["COLUMN_NAME"]);
        Assert.Equal("schema_sites", foreignKey["PRINCIPAL_TABLE_NAME"]);

        var documents = connection.GetSchema("DocumentCollections", [null, null, "schema_docs", null]);
        var document = Assert.Single(documents.Rows.Cast<DataRow>());
        Assert.Equal("schema_docs", document["TABLE_NAME"]);
        Assert.Equal("DOCUMENT COLLECTION", document["TABLE_TYPE"]);
    }

    [Fact]
    public void Remote_GetSchema_PreservesQualifiedIdentityAcrossReopen()
    {
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string tableName = "schema_orders_" + suffix;
        string sitesName = "schema_sites_" + suffix;
        string indexName = "ux_orders_name_" + suffix;
        string foreignKeyName = "fk_orders_sites_" + suffix;

        using (var connection = OpenRemote())
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE sales.{sitesName} (id INT, PRIMARY KEY (id))";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE \"Archive\".\"{tableName}\" (id INT, name STRING, site_id INT, PRIMARY KEY (id), "
                + $"CONSTRAINT {foreignKeyName} FOREIGN KEY (site_id) REFERENCES sales.{sitesName} (id))";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE TABLE sales.{tableName} (id INT, PRIMARY KEY (id))";
            command.ExecuteNonQuery();
            command.CommandText = $"CREATE UNIQUE INDEX {indexName} ON \"Archive\".\"{tableName}\" (name)";
            command.ExecuteNonQuery();

            var tables = connection.GetSchema("Tables").Rows.Cast<DataRow>()
                .Where(row => string.Equals((string)row["TABLE_NAME"], tableName, StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(2, tables.Length);
            Assert.Contains(tables, row => string.Equals((string)row["TABLE_SCHEMA"], "Archive", StringComparison.Ordinal));
            Assert.Contains(tables, row => string.Equals((string)row["TABLE_SCHEMA"], "sales", StringComparison.Ordinal));

            var archiveTable = Assert.Single(connection.GetSchema(
                "Tables", [null, "Archive", tableName, null]).Rows.Cast<DataRow>());
            Assert.Equal("Archive", archiveTable["TABLE_SCHEMA"]);
            Assert.Empty(connection.GetSchema("Tables", [null, "archive", tableName, null]).Rows.Cast<DataRow>());

            var columns = connection.GetSchema("Columns", [null, "Archive", tableName, null]).Rows.Cast<DataRow>().ToArray();
            Assert.Equal(["id", "name", "site_id"], columns.Select(row => (string)row["COLUMN_NAME"]).ToArray());
            Assert.All(columns, row => Assert.Equal("Archive", row["TABLE_SCHEMA"]));

            var index = Assert.Single(connection.GetSchema(
                "Indexes", [null, "Archive", tableName, indexName]).Rows.Cast<DataRow>());
            Assert.Equal("Archive", index["TABLE_SCHEMA"]);
            Assert.Equal("name", index["COLUMN_NAME"]);

            var foreignKey = Assert.Single(connection.GetSchema(
                "ForeignKeys", [null, "Archive", tableName, foreignKeyName]).Rows.Cast<DataRow>());
            Assert.Equal("Archive", foreignKey["TABLE_SCHEMA"]);
            Assert.Equal("sales", foreignKey["PRINCIPAL_TABLE_SCHEMA"]);
        }

        using var reopened = OpenRemote();
        var reopenedTable = Assert.Single(reopened.GetSchema(
            "Tables", [null, "Archive", tableName, null]).Rows.Cast<DataRow>());
        Assert.Equal("Archive", reopenedTable["TABLE_SCHEMA"]);
        Assert.Single(reopened.GetSchema("Indexes", [null, "Archive", tableName, indexName]).Rows.Cast<DataRow>());
        var reopenedForeignKey = Assert.Single(reopened.GetSchema(
            "ForeignKeys", [null, "Archive", tableName, foreignKeyName]).Rows.Cast<DataRow>());
        Assert.Equal("sales", reopenedForeignKey["PRINCIPAL_TABLE_SCHEMA"]);
    }

    [Fact]
    public void Remote_Parameters_AreInlinedAndEscaped()
    {
        using var c = OpenRemote();
        using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT m1 (host TAG, v FIELD FLOAT)";
            ddl.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.CommandText = "INSERT INTO m1 (time, host, v) VALUES (@t, @h, @v)";
            ins.Parameters.AddWithValue("@t", 5000L);
            // 含单引号的字符串：应被安全转义，不会引发服务端 SQL 错误
            ins.Parameters.AddWithValue("@h", "o'reilly");
            ins.Parameters.AddWithValue("@v", 7.25);
            Assert.Equal(1, ins.ExecuteNonQuery());
        }
        using var sel = c.CreateCommand();
        sel.CommandText = "SELECT host, v FROM m1 WHERE host = @h";
        sel.Parameters.AddWithValue("@h", "o'reilly");
        using var r = sel.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("o'reilly", r.GetString(0));
        Assert.Equal(7.25, r.GetDouble(1));
        Assert.False(r.Read());
    }

    /// <summary>验证远程 ADO 可执行清理任务使用的参数化同表 IN 子查询，并严格遵守排序和批量上限。</summary>
    [Fact]
    public async Task Remote_DeleteInSubqueryWithDateTimeParameter_DeletesBoundedBatch()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE remote_cleanup_acquisitions (
                    guid STRING,
                    uploadTime DATETIME,
                    captureTime DATETIME,
                    PRIMARY KEY (guid)
                )
                """;
            Assert.Equal(0, await setup.ExecuteNonQueryAsync());
        }

        var start = new DateTimeOffset(2026, 7, 10, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 5; i++)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO remote_cleanup_acquisitions (guid, uploadTime, captureTime)
                VALUES (@guid, @uploadTime, @captureTime)
                """;
            insert.Parameters.AddWithValue("@guid", $"g{i:D2}");
            insert.Parameters.AddWithValue("@uploadTime", i < 4 ? start : start.AddDays(2));
            insert.Parameters.AddWithValue("@captureTime", start.AddMinutes(i));
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }

        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = """
                DELETE FROM remote_cleanup_acquisitions
                WHERE guid IN (
                    SELECT guid
                    FROM remote_cleanup_acquisitions
                    WHERE uploadTime < @cutoff
                    ORDER BY captureTime
                    LIMIT 2
                )
                """;
            var cutoff = delete.Parameters.AddWithValue("@cutoff", start.AddDays(1));
            var error = await Assert.ThrowsAsync<SndbServerException>(() => delete.ExecuteNonQueryAsync());
            Assert.Contains("DATETIMEOFFSET", error.Message, StringComparison.Ordinal);
            // 旧 DATETIME 列采用显式旧类型参数；默认 DTO 不能静默跨类型比较或删除。
            cutoff.DbType = System.Data.DbType.DateTime2;
            Assert.Equal(2, await delete.ExecuteNonQueryAsync());
        }

        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT guid FROM remote_cleanup_acquisitions ORDER BY guid";
        await using var reader = await verify.ExecuteReaderAsync();
        var remaining = new List<string>();
        while (await reader.ReadAsync())
            remaining.Add(reader.GetString(0));
        Assert.Equal(["g02", "g03", "g04"], remaining);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void DateTimeParameters_EmbeddedAndRemote_CompareAgainstDateTimeColumns(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE temporal_events (id INT, occurred_at DATETIME, PRIMARY KEY (id))";
            ddl.ExecuteNonQuery();
        }

        var first = new DateTime(2026, 7, 10, 15, 48, 56, DateTimeKind.Utc);
        var second = first.AddSeconds(5);
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO temporal_events (id, occurred_at) VALUES (1, @first), (2, @second)";
            insert.Parameters.AddWithValue("@first", first);
            insert.Parameters.AddWithValue("@second", second);
            Assert.Equal(2, insert.ExecuteNonQuery());
        }

        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id FROM temporal_events WHERE occurred_at >= @from AND occurred_at < @to ORDER BY id";
        select.Parameters.AddWithValue("@from", first);
        select.Parameters.AddWithValue("@to", second);
        using var reader = select.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.False(reader.Read());
    }

    [Fact]
    public void Remote_GeoPointColumn_ReturnsGeoPointStruct()
    {
        using var c = OpenRemote();
        using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT vehicle (device TAG, position FIELD GEOPOINT)";
            ddl.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.CommandText = "INSERT INTO vehicle (time, device, position) VALUES (1000, 'car-1', POINT(39.9042, 116.4074))";
            Assert.Equal(1, ins.ExecuteNonQuery());
        }

        using var sel = c.CreateCommand();
        sel.CommandText = "SELECT position FROM vehicle";
        using var r = sel.ExecuteReader();

        Assert.True(r.Read());
        Assert.Equal(typeof(GeoPoint), r.GetFieldType(0));
        var point = Assert.IsType<GeoPoint>(r.GetValue(0));
        Assert.Equal(39.9042, point.Lat, 6);
        Assert.Equal(116.4074, point.Lon, 6);
        Assert.False(r.Read());
    }

    [Fact]
    public void Remote_ExecuteScalar_ReturnsCount()
    {
        using var c = OpenRemote();
        using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT m2 (host TAG, v FIELD INT)";
            ddl.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.CommandText = "INSERT INTO m2 (time, host, v) VALUES (1, 'a', 1), (2, 'a', 2), (3, 'a', 3)";
            ins.ExecuteNonQuery();
        }
        using var cnt = c.CreateCommand();
        cnt.CommandText = "SELECT count(*) FROM m2";
        var v = cnt.ExecuteScalar();
        Assert.Equal(3L, v);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void ExecuteScalar_InsertReturning_EmbeddedAndRemote_ReturnsGeneratedId(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE returning_scalar (id INT AUTO_INCREMENT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, ddl.ExecuteNonQuery());
        }

        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO returning_scalar (name) VALUES ('pump') RETURNING id";
            Assert.Equal(1L, Assert.IsType<long>(insert.ExecuteScalar()));

            insert.CommandText = "INSERT INTO returning_scalar (name) VALUES ('fan') RETURNING id";
            Assert.Equal(1, insert.ExecuteNonQuery());
        }

        using var select = connection.CreateCommand();
        select.CommandText = "SELECT count(*) FROM returning_scalar";
        Assert.Equal(2L, Assert.IsType<long>(select.ExecuteScalar()));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void ExecuteReader_InsertReturning_EmbeddedAndRemote_ReturnsRowsAndRecordsAffected(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE returning_reader (id INT AUTO_INCREMENT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, ddl.ExecuteNonQuery());
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO returning_reader (name) VALUES ('pump'), ('fan') RETURNING id, name";
        using var reader = insert.ExecuteReader();

        Assert.Equal(2, reader.FieldCount);
        Assert.Equal("id", reader.GetName(0));
        Assert.Equal("name", reader.GetName(1));
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("pump", reader.GetString(1));
        Assert.True(reader.Read());
        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal("fan", reader.GetString(1));
        Assert.False(reader.Read());
        Assert.Equal(2, reader.RecordsAffected);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void UpdateDeleteReturning_ParameterizedCompositeKey_UsesConsistentAdoResults(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE returning_composite (tenant INT, id INT, value INT, rv INT ROWVERSION, PRIMARY KEY (tenant, id))";
        Assert.Equal(0, command.ExecuteNonQuery());
        command.CommandText = "INSERT INTO returning_composite (tenant, id, value) VALUES (1, 1, 10), (1, 2, 20), (2, 1, 30)";
        Assert.Equal(3, command.ExecuteNonQuery());

        command.CommandText = "UPDATE returning_composite SET value = value + 1 WHERE tenant = @tenant RETURNING tenant, id, value, rv";
        command.Parameters.AddWithValue("@tenant", 1L);
        using (var reader = command.ExecuteReader())
        {
            Assert.Equal(["tenant", "id", "value", "rv"], Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.Equal([typeof(long), typeof(long), typeof(long), typeof(long)],
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType));
            var schema = Assert.IsType<DataTable>(reader.GetSchemaTable());
            Assert.True((bool)schema.Rows[0][SchemaTableColumn.IsKey]);
            Assert.True((bool)schema.Rows[1][SchemaTableColumn.IsKey]);
            Assert.True((bool)schema.Rows[3]["IsRowVersion"]);
            Assert.True(reader.Read());
            Assert.Equal([1L, 1L, 11L, 2L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.True(reader.Read());
            Assert.Equal([1L, 2L, 21L, 2L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.False(reader.Read());
            Assert.Equal(2, reader.RecordsAffected);
        }

        command.Parameters.Clear();
        command.CommandText = "UPDATE returning_composite SET value = value + 1 WHERE tenant = @tenant AND id = @id RETURNING value";
        command.Parameters.AddWithValue("@tenant", 2L);
        command.Parameters.AddWithValue("@id", 1L);
        Assert.Equal(31L, Assert.IsType<long>(command.ExecuteScalar()));

        command.CommandText = "DELETE FROM returning_composite WHERE tenant = @tenant AND id = @id RETURNING value";
        Assert.Equal(31L, Assert.IsType<long>(command.ExecuteScalar()));
        Assert.Equal(0, command.ExecuteNonQuery());

        command.CommandText = "DELETE FROM returning_composite WHERE tenant = @tenant AND id = @id RETURNING tenant, id, value";
        using var empty = command.ExecuteReader();
        Assert.Equal(["tenant", "id", "value"], Enumerable.Range(0, empty.FieldCount).Select(empty.GetName));
        Assert.Equal([typeof(long), typeof(long), typeof(long)],
            Enumerable.Range(0, empty.FieldCount).Select(empty.GetFieldType));
        var emptySchema = Assert.IsType<DataTable>(empty.GetSchemaTable());
        Assert.Equal([false, false, true],
            emptySchema.Rows.Cast<DataRow>().Select(row => (bool)row[SchemaTableColumn.AllowDBNull]));
        Assert.False(empty.Read());
        Assert.Equal(0, empty.RecordsAffected);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task UpdateDeleteReturning_AsyncTransactionRollback_PreservesStoredRows(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE returning_rollback (id INT, value INT, rv INT ROWVERSION, PRIMARY KEY (id))";
        Assert.Equal(0, await command.ExecuteNonQueryAsync());
        command.CommandText = "INSERT INTO returning_rollback (id, value) VALUES (1, 10), (2, 20)";
        Assert.Equal(2, await command.ExecuteNonQueryAsync());

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE returning_rollback SET value = value + 1 WHERE id = 1 RETURNING id, value, rv";
            await using (var updated = await command.ExecuteReaderAsync())
            {
                Assert.True(await updated.ReadAsync());
                Assert.Equal(1L, updated.GetInt64(0));
                Assert.Equal(11L, updated.GetInt64(1));
                Assert.Equal(2L, updated.GetInt64(2));
                Assert.False(await updated.ReadAsync());
                Assert.Equal(1, updated.RecordsAffected);
            }

            command.CommandText = "DELETE FROM returning_rollback WHERE id = 2 RETURNING id, value, rv";
            Assert.Equal(2L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
            await transaction.RollbackAsync();
            command.Transaction = null;
        }

        command.CommandText = "SELECT id, value, rv FROM returning_rollback ORDER BY id";
        await using var persisted = await command.ExecuteReaderAsync();
        Assert.True(await persisted.ReadAsync());
        Assert.Equal([1L, 10L, 1L], Enumerable.Range(0, persisted.FieldCount).Select(persisted.GetInt64));
        Assert.True(await persisted.ReadAsync());
        Assert.Equal([2L, 20L, 1L], Enumerable.Range(0, persisted.FieldCount).Select(persisted.GetInt64));
        Assert.False(await persisted.ReadAsync());
    }

    [Fact]
    public async Task RemoteNdjson_UpdateDeleteReturning_ReportsColumnsRowsCountsAndConstraintCode()
    {
        using var connection = OpenRemote();
        using var setup = connection.CreateCommand();
        setup.CommandText = "CREATE TABLE returning_wire (id INT, value INT, rv INT ROWVERSION, PRIMARY KEY (id), CHECK (value >= 0))";
        Assert.Equal(0, setup.ExecuteNonQuery());
        setup.CommandText = "INSERT INTO returning_wire (id, value) VALUES (1, 10)";
        Assert.Equal(1, setup.ExecuteNonQuery());

        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _adminToken);

        async Task<JsonDocument[]> ExecuteRawAsync(string sql)
        {
            using var request = new StringContent(JsonSerializer.Serialize(new { sql }),
                System.Text.Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"/v1/db/{_dbName}/sql", request);
            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync();
            return body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => JsonDocument.Parse(line))
                .ToArray();
        }

        var update = await ExecuteRawAsync("UPDATE returning_wire SET value = 11 WHERE id = 1 RETURNING id, value, rv");
        try
        {
            Assert.Equal("meta", update[0].RootElement.GetProperty("type").GetString());
            Assert.Equal(["id", "value", "rv"], update[0].RootElement.GetProperty("columns")
                .EnumerateArray().Select(static column => column.GetString()));
            Assert.Equal(["int64", "int64", "int64"], update[0].RootElement.GetProperty("columnTypes")
                .EnumerateArray().Select(static column => column.GetString()));
            Assert.True(update[0].RootElement.GetProperty("columnSchemas")[2]
                .GetProperty("isRowVersion").GetBoolean());
            Assert.Equal(11L, update[1].RootElement[1].GetInt64());
            Assert.Equal(2L, update[1].RootElement[2].GetInt64());
            Assert.Equal(1, update[2].RootElement.GetProperty("recordsAffected").GetInt32());
            Assert.Equal(1, update[2].RootElement.GetProperty("rowCount").GetInt32());
        }
        finally
        {
            foreach (var document in update) document.Dispose();
        }

        var empty = await ExecuteRawAsync("DELETE FROM returning_wire WHERE id = 404 RETURNING id, value");
        try
        {
            Assert.Equal(2, empty.Length);
            Assert.Equal(["id", "value"], empty[0].RootElement.GetProperty("columns")
                .EnumerateArray().Select(static column => column.GetString()));
            Assert.Equal(["int64", "int64"], empty[0].RootElement.GetProperty("columnTypes")
                .EnumerateArray().Select(static column => column.GetString()));
            Assert.True(empty[0].RootElement.GetProperty("columnSchemas")[1]
                .GetProperty("isNullable").GetBoolean());
            Assert.Equal(0, empty[1].RootElement.GetProperty("recordsAffected").GetInt32());
            Assert.Equal(0, empty[1].RootElement.GetProperty("rowCount").GetInt32());
        }
        finally
        {
            foreach (var document in empty) document.Dispose();
        }

        using var invalid = connection.CreateCommand();
        invalid.CommandText = "UPDATE returning_wire SET value = -1 WHERE id = 1 RETURNING id, value";
        var error = Assert.Throws<SndbServerException>(() => invalid.ExecuteNonQuery());
        Assert.Equal(TableConstraintException.CheckViolation, error.Error);
        using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT value FROM returning_wire WHERE id = 1";
        Assert.Equal(11L, Assert.IsType<long>(verify.ExecuteScalar()));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("rest")]
    [InlineData("auto")]
    public void InsertReturning_DeclaredSchemaAndEmptyBatch_AgreeAcrossAdoModes(string mode)
    {
        using var connection = mode == "embedded"
            ? OpenAdoSchemaMatrixConnection("embedded")
            : new SndbConnection(RemoteConnString() + ";Protocol=" + mode);
        if (mode != "embedded") connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE returning_contract (id INT AUTO_INCREMENT, name STRING NOT NULL DEFAULT 'generated', version INT ROWVERSION, note STRING NULL, PRIMARY KEY (id))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE returning_empty_source (name STRING, PRIMARY KEY (name))";
        command.ExecuteNonQuery();

        command.CommandText = "INSERT INTO returning_contract (name) VALUES ('pump'), ('fan') RETURNING id, name, version, note";
        using (var reader = command.ExecuteReader())
        {
            Assert.Equal(["id", "name", "version", "note"],
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray());
            Assert.Equal([typeof(long), typeof(string), typeof(long), typeof(string)],
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType).ToArray());
            var schema = Assert.IsType<DataTable>(reader.GetSchemaTable());
            Assert.Equal([false, false, false, true],
                schema.Rows.Cast<DataRow>().Select(row => (bool)row[SchemaTableColumn.AllowDBNull]).ToArray());
            Assert.True((bool)schema.Rows[0][SchemaTableColumn.IsKey]);
            Assert.True((bool)schema.Rows[0][SchemaTableOptionalColumn.IsAutoIncrement]);
            Assert.True((bool)schema.Rows[2]["IsRowVersion"]);
            Assert.True(reader.Read());
            Assert.Equal([1L, "pump", 1L, DBNull.Value],
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray());
            Assert.True(reader.Read());
            Assert.Equal([2L, "fan", 1L, DBNull.Value],
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray());
            Assert.False(reader.Read());
            Assert.Equal(2, reader.RecordsAffected);
        }

        command.CommandText = "INSERT INTO returning_contract (name) SELECT name FROM returning_empty_source RETURNING id, name, version, note";
        using (var empty = command.ExecuteReader())
        {
            Assert.Equal(typeof(long), empty.GetFieldType(0));
            Assert.Equal(typeof(string), empty.GetFieldType(3));
            Assert.Equal([false, false, false, true],
                Assert.IsType<DataTable>(empty.GetSchemaTable()).Rows.Cast<DataRow>()
                    .Select(row => (bool)row[SchemaTableColumn.AllowDBNull]).ToArray());
            Assert.False(empty.Read());
            Assert.Equal(0, empty.RecordsAffected);
        }
        Assert.Null(command.ExecuteScalar());
        Assert.Equal(0, command.ExecuteNonQuery());

        command.CommandText = "INSERT INTO returning_contract (name) VALUES (@name) RETURNING id";
        command.Parameters.AddWithValue("@name", "valve");
        Assert.Equal(3L, Assert.IsType<long>(command.ExecuteScalar()));
        command.Parameters["@name"].Value = "meter";
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task InsertReturning_AsyncScalarNonQueryAndRollback_PreserveAffectedRows(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE returning_async_contract (id INT AUTO_INCREMENT, name STRING, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "INSERT INTO returning_async_contract (name) VALUES (@name) RETURNING id";
        command.Parameters.AddWithValue("@name", "first");
        Assert.Equal(1L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
        command.Parameters["@name"].Value = "second";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            command.Transaction = transaction;
            command.Parameters["@name"].Value = "rolled-back";
            await using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(3L, reader.GetInt64(0));
                Assert.False(await reader.ReadAsync());
                Assert.Equal(1, reader.RecordsAffected);
            }
            await transaction.RollbackAsync();
        }

        command.Transaction = null;
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*) FROM returning_async_contract";
        Assert.Equal(2L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task InsertReturning_DuplicateCompositeKey_ReportsStableCodeWithoutPartialWrite(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE returning_composite_contract (tenant INT, id INT, name STRING, PRIMARY KEY (tenant, id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO returning_composite_contract (tenant, id, name) VALUES (1, 1, 'original') RETURNING tenant, id";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());

        command.CommandText = "INSERT INTO returning_composite_contract (tenant, id, name) VALUES (2, 1, 'partial'), (1, 1, 'duplicate') RETURNING tenant, id";
        var error = await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
        Assert.NotNull(error);
        if (mode == "embedded")
            Assert.Equal(TableConstraintException.UniqueViolation, Assert.IsType<TableConstraintException>(error).ErrorCode);
        else
            Assert.Equal(TableConstraintException.UniqueViolation, Assert.IsType<SndbServerException>(error).Error);

        command.CommandText = "SELECT COUNT(*) FROM returning_composite_contract";
        Assert.Equal(1L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void ExecuteReader_InsertSelectReturning_EmbeddedAndRemote_PreservesDecimalAndGeneratedId(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE source_rows (id INT, amount DECIMAL(22,6), PRIMARY KEY (id))";
            ddl.ExecuteNonQuery();
            ddl.CommandText = "CREATE TABLE target_rows (id INT AUTO_INCREMENT, amount DECIMAL(22,6), PRIMARY KEY (id))";
            ddl.ExecuteNonQuery();
        }

        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = "INSERT INTO source_rows (id, amount) VALUES (1, '9007199254740993.125000')";
            Assert.Equal(1, seed.ExecuteNonQuery());
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO target_rows (amount) SELECT amount FROM source_rows RETURNING id, amount";
        using var reader = insert.ExecuteReader();
        Assert.Equal(typeof(long), reader.GetFieldType(0));
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(9007199254740993.125000m, reader.GetDecimal(1));
        Assert.False(reader.Read());
        Assert.Equal(1, reader.RecordsAffected);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task InsertSelect_AsyncEmptyAndDuplicateCompositeKey_PreservesRowsAndErrorCode(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE copy_contract_source (site INT, id INT, value INT, PRIMARY KEY (site, id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "CREATE TABLE copy_contract_target (site INT, id INT, value INT, PRIMARY KEY (site, id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO copy_contract_target (site, id, value) "
            + "SELECT site, id, value FROM copy_contract_source RETURNING site, id, value";
        await using (var empty = await command.ExecuteReaderAsync())
        {
            Assert.Equal(3, empty.FieldCount);
            Assert.Equal(typeof(long), empty.GetFieldType(0));
            Assert.False(await empty.ReadAsync());
            Assert.Equal(0, empty.RecordsAffected);
        }
        Assert.Null(await command.ExecuteScalarAsync());
        Assert.Equal(0, await command.ExecuteNonQueryAsync());

        command.CommandText = "INSERT INTO copy_contract_source (site, id, value) VALUES (1, 1, 11), (1, 2, 12)";
        Assert.Equal(2, await command.ExecuteNonQueryAsync());
        command.CommandText = "INSERT INTO copy_contract_target (site, id, value) VALUES (1, 2, 99)";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        command.CommandText = "INSERT INTO copy_contract_target (site, id, value) "
            + "SELECT site, id, value FROM copy_contract_source ORDER BY id RETURNING site, id, value";

        var error = await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
        Assert.NotNull(error);
        if (mode == "embedded")
            Assert.Equal(TableConstraintException.UniqueViolation, Assert.IsType<TableConstraintException>(error).ErrorCode);
        else
            Assert.Equal(TableConstraintException.UniqueViolation, Assert.IsType<SndbServerException>(error).Error);

        command.CommandText = "SELECT id, value FROM copy_contract_target ORDER BY id";
        await using var remaining = await command.ExecuteReaderAsync();
        Assert.True(await remaining.ReadAsync());
        Assert.Equal(2L, remaining.GetInt64(0));
        Assert.Equal(99L, remaining.GetInt64(1));
        Assert.False(await remaining.ReadAsync());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void InsertSelect_FromView_EmbeddedAndRemote_KeepDatabaseSideSemantics(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE lane_sites (id INT, enabled BOOL, PRIMARY KEY (id))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE lane_directory (lane INT, site_id INT, PRIMARY KEY (lane))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE lane_overlay_state (lane INT, due_at INT, PRIMARY KEY (lane))";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO lane_sites (id, enabled) VALUES (10, TRUE), (20, FALSE)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO lane_directory (lane, site_id) VALUES (1, 10), (2, 20), (3, 10)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO lane_overlay_state (lane, due_at) VALUES (1, 90)";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE VIEW lane_overlay_directory AS SELECT d.lane FROM lane_directory d "
            + "INNER JOIN lane_sites s ON d.site_id = s.id WHERE s.enabled = TRUE";
        command.ExecuteNonQuery();

        command.Parameters.AddWithValue("@due_at", 100L);
        command.CommandText = "INSERT INTO lane_overlay_state (lane, due_at) "
            + "SELECT d.lane, @due_at FROM lane_overlay_directory d "
            + "WHERE NOT EXISTS (SELECT 1 FROM lane_overlay_state s WHERE s.lane = d.lane) "
            + "ORDER BY d.lane ON CONFLICT DO NOTHING";
        Assert.Equal(1, command.ExecuteNonQuery());

        command.Parameters.Clear();
        command.CommandText = "SELECT lane, due_at FROM lane_overlay_state ORDER BY lane";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(90L, reader.GetInt64(1));
        Assert.True(reader.Read());
        Assert.Equal(3L, reader.GetInt64(0));
        Assert.Equal(100L, reader.GetInt64(1));
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task InsertSelect_SameTableAsync_UsesPreInsertSourceSnapshot(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE copy_contract_same_table (id INT, value STRING, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO copy_contract_same_table (id, value) VALUES (1, 'first'), (2, 'second')";
        Assert.Equal(2, await command.ExecuteNonQueryAsync());

        command.CommandText = "INSERT INTO copy_contract_same_table (id, value) "
            + "SELECT id + @shift, value FROM copy_contract_same_table ORDER BY id RETURNING id, value";
        command.Parameters.AddWithValue("@shift", 10L);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(11L, reader.GetInt64(0));
            Assert.Equal("first", reader.GetString(1));
            Assert.True(await reader.ReadAsync());
            Assert.Equal(12L, reader.GetInt64(0));
            Assert.Equal("second", reader.GetString(1));
            Assert.False(await reader.ReadAsync());
            Assert.Equal(2, reader.RecordsAffected);
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*) FROM copy_contract_same_table";
        Assert.Equal(4L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task Select_EmptyAndAllNullRows_KeepDeclaredTypesAndAggregateSchema(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE typed_select_rows (id INT, value INT NULL, amount DECIMAL(20,6) NULL, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO typed_select_rows (id, value, amount) VALUES (1, NULL, NULL)";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "SELECT id AS key_alias, value AS nullable_alias FROM typed_select_rows WHERE id = 404";
        await using (var empty = await command.ExecuteReaderAsync())
        {
            Assert.Equal(typeof(long), empty.GetFieldType(0));
            Assert.Equal(typeof(long), empty.GetFieldType(1));
            var schema = Assert.IsType<DataTable>(empty.GetSchemaTable());
            Assert.False((bool)schema.Rows[0][SchemaTableColumn.AllowDBNull]);
            Assert.True((bool)schema.Rows[0][SchemaTableColumn.IsKey]);
            Assert.True((bool)schema.Rows[1][SchemaTableColumn.AllowDBNull]);
            Assert.False(await empty.ReadAsync());
        }

        command.CommandText = "SELECT value AS nullable_alias FROM typed_select_rows";
        await using (var allNull = await command.ExecuteReaderAsync())
        {
            Assert.Equal(typeof(long), allNull.GetFieldType(0));
            Assert.True(await allNull.ReadAsync());
            Assert.Equal(DBNull.Value, allNull.GetValue(0));
            Assert.False(await allNull.ReadAsync());
        }

        command.CommandText = "SELECT COUNT(*) AS total, MIN(value) AS minimum, "
            + "AVG(amount) AS average, SUM(value) AS summed FROM typed_select_rows WHERE id = 404";
        await using var aggregate = await command.ExecuteReaderAsync();
        Assert.Equal([typeof(long), typeof(long), typeof(decimal), typeof(long)],
            Enumerable.Range(0, aggregate.FieldCount).Select(aggregate.GetFieldType).ToArray());
        Assert.True(await aggregate.ReadAsync());
        Assert.Equal(0L, aggregate.GetInt64(0));
        Assert.Equal(DBNull.Value, aggregate.GetValue(1));
        Assert.Equal(DBNull.Value, aggregate.GetValue(2));
        Assert.Equal(DBNull.Value, aggregate.GetValue(3));
        Assert.False(await aggregate.ReadAsync());
    }

    [Fact]
    public async Task Rest_DateTimeTimeAndBlob_SelectValuesMatchDeclaredTypes()
    {
        await using var connection = new SndbConnection(RemoteConnString() + ";Protocol=rest");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE rest_typed_values (id INT, occurred_at DATETIME NULL, starts TIME NULL, payload BLOB NULL, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO rest_typed_values (id, occurred_at, starts, payload) VALUES "
            + "(1, '2026-09-25T12:34:56Z', '23:59:59.1234567', 'AP9h'), (2, NULL, NULL, NULL)";
        Assert.Equal(2, await command.ExecuteNonQueryAsync());

        command.CommandText = "SELECT occurred_at, starts, payload FROM rest_typed_values ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.Equal([typeof(DateTime), typeof(TimeOnly), typeof(byte[])],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType).ToArray());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(new DateTime(2026, 9, 25, 12, 34, 56, DateTimeKind.Utc),
            Assert.IsType<DateTime>(reader.GetValue(0)));
        Assert.Equal(new TimeOnly(23, 59, 59, 123).Add(TimeSpan.FromTicks(4567)),
            Assert.IsType<TimeOnly>(reader.GetValue(1)));
        Assert.Equal(new byte[] { 0, 255, 97 }, Assert.IsType<byte[]>(reader.GetValue(2)));
        Assert.Equal(3, reader.GetBytes(2, 0, null, 0, 0));
        Assert.True(await reader.ReadAsync());
        Assert.Equal([typeof(DateTime), typeof(TimeOnly), typeof(byte[])],
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType).ToArray());
        Assert.All(Enumerable.Range(0, reader.FieldCount), ordinal => Assert.Equal(DBNull.Value, reader.GetValue(ordinal)));
        Assert.False(await reader.ReadAsync());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void ExecuteReader_UpdateDeleteReturning_EmbeddedAndRemote_ReturnsRowsAndRecordsAffected(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE dml_returning (id INT, value INT, PRIMARY KEY (id))";
            Assert.Equal(0, ddl.ExecuteNonQuery());
        }

        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = "INSERT INTO dml_returning (id, value) VALUES (1, 10), (2, 20)";
            Assert.Equal(2, seed.ExecuteNonQuery());
        }

        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE dml_returning SET value = value + 1 WHERE id >= 1 RETURNING id, value";
            using var reader = update.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(11L, reader.GetInt64(1));
            Assert.True(reader.Read());
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.Equal(21L, reader.GetInt64(1));
            Assert.False(reader.Read());
            Assert.Equal(2, reader.RecordsAffected);
        }

        using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM dml_returning WHERE id = 1 RETURNING id, value";
        using var deleted = delete.ExecuteReader();
        Assert.True(deleted.Read());
        Assert.Equal(1L, deleted.GetInt64(0));
        Assert.Equal(11L, deleted.GetInt64(1));
        Assert.False(deleted.Read());
        Assert.Equal(1, deleted.RecordsAffected);
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void ExecuteReader_InsertOnConflictReturning_EmbeddedAndRemote_SkipsConflicts(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE conflict_returning (id INT, value INT, PRIMARY KEY (id))";
            Assert.Equal(0, ddl.ExecuteNonQuery());
        }

        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = "INSERT INTO conflict_returning (id, value) VALUES (1, 10)";
            Assert.Equal(1, seed.ExecuteNonQuery());
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO conflict_returning (id, value) VALUES (1, 99), (2, 20) ON CONFLICT (id) DO NOTHING RETURNING id, value";
        using var reader = insert.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal(20L, reader.GetInt64(1));
        Assert.False(reader.Read());
        Assert.Equal(1, reader.RecordsAffected);
    }

    [Fact]
    public async Task Remote_Transaction_CommitsViaSqlBatch()
    {
        await using var c = new SndbConnection(RemoteConnString());
        await c.OpenAsync();

        await using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_devices (id INT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await ddl.ExecuteNonQueryAsync());
        }

        await using (var tx = Assert.IsType<SndbTransaction>(await c.BeginTransactionAsync()))
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO tx_devices (id, name) VALUES (1, 'pump')";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = "INSERT INTO tx_devices (id, name) VALUES (2, 'fan')";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            await tx.CommitAsync();
        }

        Assert.Equal(new long[] { 1L, 2L }, await ReadIdsAsync(c, "tx_devices"));
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public void UpdateJoin_MultiTableWithTrigger_EmbeddedAndRemoteReturnSameFinalImage(string mode)
    {
        using var connection = OpenAdoSchemaMatrixConnection(mode);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE join_jobs (tenant INT, id INT, source_id INT, value INT, rv INT ROWVERSION, PRIMARY KEY (tenant, id))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE join_sources (tenant INT, id INT, value INT, PRIMARY KEY (tenant, id))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE join_factors (tenant INT, id INT, delta INT, PRIMARY KEY (tenant, id))";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE join_audit (tenant INT, id INT, value INT, rv INT, PRIMARY KEY (tenant, id))";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO join_jobs (tenant, id, source_id, value) VALUES (1, 1, 10, 0), (2, 1, 10, 0)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO join_sources (tenant, id, value) VALUES (1, 10, 20), (2, 10, 50)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO join_factors (tenant, id, delta) VALUES (1, 10, 3), (2, 10, 7)";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TRIGGER join_normalize BEFORE UPDATE ON join_jobs FOR EACH ROW LANGUAGE SQL AS BEGIN SET NEW.value = NEW.value + 1; END";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TRIGGER join_track AFTER UPDATE ON join_jobs FOR EACH ROW LANGUAGE SQL AS BEGIN INSERT INTO join_audit (tenant, id, value, rv) VALUES (NEW.tenant, NEW.id, NEW.value, NEW.rv); END";
        command.ExecuteNonQuery();

        command.CommandText = """
            UPDATE join_jobs AS j
            JOIN join_sources AS s ON j.tenant = s.tenant AND j.source_id = s.id
            JOIN join_factors AS f ON s.tenant = f.tenant AND s.id = f.id
            SET value = s.value + f.delta
            WHERE j.tenant = @tenant
            RETURNING tenant, id, value, rv
            """;
        command.Parameters.AddWithValue("@tenant", 1L);
        using (var reader = command.ExecuteReader())
        {
            Assert.Equal(["tenant", "id", "value", "rv"], Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.True(reader.Read());
            Assert.Equal([1L, 1L, 24L, 2L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.False(reader.Read());
            Assert.Equal(1, reader.RecordsAffected);
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT value, rv FROM join_audit WHERE tenant = 1 AND id = 1";
        using (var audit = command.ExecuteReader())
        {
            Assert.True(audit.Read());
            Assert.Equal(24L, audit.GetInt64(0));
            Assert.Equal(2L, audit.GetInt64(1));
            Assert.False(audit.Read());
        }
        command.CommandText = "SELECT value, rv FROM join_jobs WHERE tenant = 2 AND id = 1";
        using var untouched = command.ExecuteReader();
        Assert.True(untouched.Read());
        Assert.Equal(0L, untouched.GetInt64(0));
        Assert.Equal(1L, untouched.GetInt64(1));
        Assert.False(untouched.Read());
    }

    [Theory]
    [InlineData("embedded")]
    [InlineData("remote")]
    public async Task UpdateJoin_AsyncTransactions_RollBackThenCommitAcrossModes(string mode)
    {
        await using var connection = OpenAdoSchemaMatrixConnection(mode);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE join_tx_targets (id INT, source_id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "CREATE TABLE join_tx_sources (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO join_tx_targets (id, source_id, value) VALUES (1, 10, 0), (2, 20, 0)";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO join_tx_sources (id, value) VALUES (10, 31), (20, 42)";
        await command.ExecuteNonQueryAsync();

        const string updateSql = "UPDATE join_tx_targets AS t SET value = s.value FROM join_tx_sources AS s WHERE t.source_id = s.id AND t.id = @id RETURNING id, value";
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            command.Transaction = transaction;
            command.CommandText = updateSql;
            command.Parameters.AddWithValue("@id", 1L);
            await using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(31L, reader.GetInt64(1));
                Assert.False(await reader.ReadAsync());
                Assert.Equal(1, reader.RecordsAffected);
            }
            await transaction.RollbackAsync();
            command.Transaction = null;
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT value FROM join_tx_targets WHERE id = 1";
        Assert.Equal(0L, Assert.IsType<long>(await command.ExecuteScalarAsync()));

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            command.Transaction = transaction;
            command.CommandText = updateSql;
            command.Parameters.AddWithValue("@id", 2L);
            await using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(42L, reader.GetInt64(1));
                Assert.False(await reader.ReadAsync());
                Assert.Equal(1, reader.RecordsAffected);
            }
            await transaction.CommitAsync();
            command.Transaction = null;
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT id, value FROM join_tx_targets ORDER BY id";
        await using var persisted = await command.ExecuteReaderAsync();
        Assert.True(await persisted.ReadAsync());
        Assert.Equal(0L, persisted.GetInt64(1));
        Assert.True(await persisted.ReadAsync());
        Assert.Equal(42L, persisted.GetInt64(1));
        Assert.False(await persisted.ReadAsync());
    }

    [Fact]
    public async Task UpdateJoin_RemoteUniqueAndForeignKeyFailures_LeaveAllTargetsUnchanged()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE join_parents (id INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "CREATE TABLE join_checked (id INT, code INT, parent_id INT, PRIMARY KEY (id), FOREIGN KEY (parent_id) REFERENCES join_parents (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "CREATE UNIQUE INDEX ux_join_checked_code ON join_checked (code)";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "CREATE TABLE join_changes (id INT, code INT, parent_id INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO join_parents (id) VALUES (1)";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO join_checked (id, code, parent_id) VALUES (1, 10, 1), (2, 20, 1)";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO join_changes (id, code, parent_id) VALUES (1, 30, 1), (2, 30, 1)";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "UPDATE join_checked AS t JOIN join_changes AS s ON t.id = s.id SET code = s.code WHERE t.id >= 1 RETURNING id, code";
        var unique = await Assert.ThrowsAsync<SndbServerException>(() => command.ExecuteReaderAsync());
        Assert.Equal(TableConstraintException.UniqueViolation, unique.Error);
        await AssertOriginalRowsAsync();

        command.CommandText = "UPDATE join_changes SET code = 40, parent_id = 999 WHERE id = 2";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "UPDATE join_checked AS t JOIN join_changes AS s ON t.id = s.id SET code = s.code, parent_id = s.parent_id WHERE t.id >= 1 RETURNING id, code";
        var foreignKey = await Assert.ThrowsAsync<SndbServerException>(() => command.ExecuteReaderAsync());
        Assert.Equal(TableConstraintException.ForeignKeyViolation, foreignKey.Error);
        await AssertOriginalRowsAsync();

        async Task AssertOriginalRowsAsync()
        {
            command.CommandText = "SELECT id, code, parent_id FROM join_checked ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal([1L, 10L, 1L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.True(await reader.ReadAsync());
            Assert.Equal([2L, 20L, 1L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public async Task RemoteTransaction_InsertOnConflictDoUpdateReturning_CommitsReturnedRow()
    {
        await using var c = new SndbConnection(RemoteConnString());
        await c.OpenAsync();

        await using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_conflict_update (id INT, value INT, PRIMARY KEY (id))";
            await ddl.ExecuteNonQueryAsync();
            ddl.CommandText = "INSERT INTO tx_conflict_update (id, value) VALUES (1, 10)";
            await ddl.ExecuteNonQueryAsync();
        }

        await using var transaction = Assert.IsType<SndbTransaction>(await c.BeginTransactionAsync());
        await using var command = c.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO tx_conflict_update (id, value) VALUES (1, @incoming) "
            + "ON CONFLICT (id) DO UPDATE SET value = excluded.value "
            + "WHERE excluded.value > value RETURNING id, value";
        command.Parameters.AddWithValue("@incoming", 20L);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(20L, reader.GetInt64(1));
            Assert.False(await reader.ReadAsync());
            Assert.Equal(1, reader.RecordsAffected);
        }
        command.Parameters.Clear();
        command.Parameters.AddWithValue("@incoming", 15L);
        await using (var skipped = await command.ExecuteReaderAsync())
        {
            Assert.False(await skipped.ReadAsync());
            Assert.Equal(0, skipped.RecordsAffected);
        }

        await using (var outside = new SndbConnection(RemoteConnString()))
        {
            await outside.OpenAsync();
            await using var before = outside.CreateCommand();
            before.CommandText = "SELECT value FROM tx_conflict_update WHERE id = 1";
            Assert.Equal(10L, Assert.IsType<long>(await before.ExecuteScalarAsync()));
        }
        await transaction.CommitAsync();

        await using var select = c.CreateCommand();
        select.CommandText = "SELECT value FROM tx_conflict_update WHERE id = 1";
        Assert.Equal(20L, Assert.IsType<long>(await select.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task RemoteTransaction_UpsertReturning_ConcurrentUpdateRejectsCommitWithoutReplay()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var concurrent = new SndbConnection(RemoteConnString());
        await concurrent.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tx_upsert_race (id INT, value INT, rv INT ROWVERSION, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO tx_upsert_race (id, value) VALUES (1, 10)";
        await command.ExecuteNonQueryAsync();

        await using var transaction = await connection.BeginTransactionAsync();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO tx_upsert_race (id, value) VALUES (1, 20) "
            + "ON CONFLICT (id) DO UPDATE SET value = value + excluded.value RETURNING value, rv";
        await using (var result = await command.ExecuteReaderAsync())
        {
            Assert.True(await result.ReadAsync());
            Assert.Equal(30L, result.GetInt64(0));
            Assert.Equal(2L, result.GetInt64(1));
            Assert.False(await result.ReadAsync());
        }

        await using (var other = concurrent.CreateCommand())
        {
            other.CommandText = "UPDATE tx_upsert_race SET value = 100 WHERE id = 1";
            Assert.Equal(1, await other.ExecuteNonQueryAsync());
        }
        await Assert.ThrowsAsync<SndbServerException>(() => transaction.CommitAsync());
        command.Transaction = null;
        command.CommandText = "SELECT value, rv FROM tx_upsert_race WHERE id = 1";
        await using var final = await command.ExecuteReaderAsync();
        Assert.True(await final.ReadAsync());
        Assert.Equal(100L, final.GetInt64(0));
        Assert.Equal(2L, final.GetInt64(1));
    }

    [Fact]
    public async Task RemoteTransaction_UpsertReturning_RollbackDiscardsUpdate()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tx_upsert_rollback (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO tx_upsert_rollback (id, value) VALUES (1, 10)";
        await command.ExecuteNonQueryAsync();

        await using var transaction = await connection.BeginTransactionAsync();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO tx_upsert_rollback (id, value) VALUES (1, 20) "
            + "ON CONFLICT (id) DO UPDATE SET value = excluded.value RETURNING value";
        await using (var result = await command.ExecuteReaderAsync())
        {
            Assert.True(await result.ReadAsync());
            Assert.Equal(20L, result.GetInt64(0));
            Assert.False(await result.ReadAsync());
        }
        await transaction.RollbackAsync();
        command.Transaction = null;
        command.CommandText = "SELECT value FROM tx_upsert_rollback WHERE id = 1";
        Assert.Equal(10L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task RemoteTransaction_SessionId_BindsCredentialAndCommitIsIdempotent()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tx_session_guard (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();

        using var admin = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        admin.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _adminToken);
        using var reader = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        reader.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _readOnlyToken);
        var route = $"/v1/db/{_dbName}/sql/transactions";
        using var begin = await admin.PostAsync(route, null);
        begin.EnsureSuccessStatusCode();
        await using var body = await begin.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(body);
        var id = document.RootElement.GetProperty("id").GetString();
        Assert.NotNull(id);
        var sessionRoute = route + "/" + id;

        using (var active = await admin.GetAsync(sessionRoute))
        {
            active.EnsureSuccessStatusCode();
            Assert.Contains("\"state\":\"active\"", await active.Content.ReadAsStringAsync());
        }

        using (var denied = await reader.PostAsync(sessionRoute + "/sql", new StringContent(
            "{\"sql\":\"SELECT * FROM tx_session_guard\"}",
            System.Text.Encoding.UTF8, "application/json")))
            Assert.Equal(System.Net.HttpStatusCode.NotFound, denied.StatusCode);

        using (var insert = await admin.PostAsync(sessionRoute + "/sql", new StringContent(
            "{\"sql\":\"INSERT INTO tx_session_guard (id, value) VALUES (1, 10)\"}",
            System.Text.Encoding.UTF8, "application/json")))
        {
            insert.EnsureSuccessStatusCode();
            Assert.Contains("\"recordsAffected\":1", await insert.Content.ReadAsStringAsync());
        }

        using (var commit = await admin.PostAsync(sessionRoute + "/commit", null))
        {
            commit.EnsureSuccessStatusCode();
            Assert.Contains("\"type\":\"end\"", await commit.Content.ReadAsStringAsync());
        }
        using (var retry = await admin.PostAsync(sessionRoute + "/commit", null))
            Assert.Equal(System.Net.HttpStatusCode.NoContent, retry.StatusCode);
        using (var status = await admin.GetAsync(sessionRoute))
        {
            status.EnsureSuccessStatusCode();
            Assert.Contains("\"state\":\"commit\"", await status.Content.ReadAsStringAsync());
        }
        using (var rollback = await admin.PostAsync(sessionRoute + "/rollback", null))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, rollback.StatusCode);

        command.CommandText = "SELECT value FROM tx_session_guard WHERE id = 1";
        Assert.Equal(10L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task RemoteTransaction_ExpiredSession_RollsBackBufferedUpsert()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tx_session_expiry (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO tx_session_expiry (id, value) VALUES (1, 10)";
        await command.ExecuteNonQueryAsync();

        Assert.True(_app!.Services.GetRequiredService<TsdbRegistry>().TryGet(_dbName, out var database));
        var sessions = _app.Services.GetRequiredService<SqlTransactionSessions>();
        Assert.True(sessions.TryCreate(database, _dbName, "Bearer " + _adminToken, out var session));
        Assert.NotNull(session);

        using var admin = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        admin.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _adminToken);
        var route = $"/v1/db/{_dbName}/sql/transactions/{session.Id}";
        using (var upsert = await admin.PostAsync(route + "/sql", new StringContent(
            "{\"sql\":\"INSERT INTO tx_session_expiry (id, value) VALUES (1, 20) "
            + "ON CONFLICT (id) DO UPDATE SET value = excluded.value RETURNING value\"}",
            System.Text.Encoding.UTF8, "application/json")))
        {
            upsert.EnsureSuccessStatusCode();
            Assert.Contains("[20]", await upsert.Content.ReadAsStringAsync());
        }

        session.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        using (var expired = await admin.GetAsync(route))
            Assert.Equal(System.Net.HttpStatusCode.NotFound, expired.StatusCode);

        command.CommandText = "SELECT value FROM tx_session_expiry WHERE id = 1";
        Assert.Equal(10L, Assert.IsType<long>(await command.ExecuteScalarAsync()));
    }

    [Theory]
    [InlineData("INSERT INTO tx_upsert_guard (id, value) VALUES (1, 20) ON CONFLICT (id) DO UPDATE SET value = excluded.value RETURNING id, value, rv")]
    [InlineData("INSERT INTO tx_upsert_guard (id, value) VALUES (2, 20) ON CONFLICT (id) DO UPDATE SET value = excluded.value RETURNING id, value, rv")]
    [InlineData("INSERT INTO tx_upsert_guard (value) VALUES (20) ON CONFLICT (id) DO UPDATE SET value = excluded.value RETURNING id, value, rv")]
    public async Task RemoteTransaction_UpsertReturning_AppliesWithEarlierWrite(string upsertSql)
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE tx_upsert_guard (id INT AUTO_INCREMENT, value INT, rv INT ROWVERSION, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO tx_upsert_guard (id, value) VALUES (1, 10)";
        await command.ExecuteNonQueryAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO tx_upsert_guard (id, value) VALUES (3, 30)";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            command.CommandText = upsertSql;
            await using (var returningReader = await command.ExecuteReaderAsync())
            {
                Assert.True(await returningReader.ReadAsync());
                Assert.Equal(20L, returningReader.GetInt64(1));
                Assert.False(await returningReader.ReadAsync());
                Assert.Equal(1, returningReader.RecordsAffected);
            }
            await transaction.CommitAsync();
            command.Transaction = null;
        }

        command.CommandText = "SELECT id, value, rv FROM tx_upsert_guard ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(new long[] { 1L, upsertSql.Contains("VALUES (1,", StringComparison.Ordinal) ? 20L : 10L,
            upsertSql.Contains("VALUES (1,", StringComparison.Ordinal) ? 2L : 1L },
            Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
        bool updatesExisting = upsertSql.Contains("VALUES (1,", StringComparison.Ordinal);
        bool generatedIdentity = upsertSql.Contains("(value) VALUES", StringComparison.Ordinal);
        if (!updatesExisting && !generatedIdentity)
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(new long[] { 2L, 20L, 1L }, Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
        }
        Assert.True(await reader.ReadAsync());
        Assert.Equal(new long[] { 3L, 30L, 1L }, Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
        if (generatedIdentity)
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(new long[] { 4L, 20L, 1L }, Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
        }
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    public async Task Remote_InsertOnConflictDoUpdateWhere_ReportsAffectedRowsAndReturning()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE conditional_upsert (id INT, value INT, PRIMARY KEY (id))";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO conditional_upsert (id, value) VALUES (1, 10)";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "INSERT INTO conditional_upsert (id, value) VALUES (1, 9), (2, 20) "
            + "ON CONFLICT (id) DO UPDATE SET value = excluded.value "
            + "WHERE excluded.value > value RETURNING id, value";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.Equal(20L, reader.GetInt64(1));
            Assert.False(await reader.ReadAsync());
            Assert.Equal(1, reader.RecordsAffected);
        }

        command.CommandText = "INSERT INTO conditional_upsert (id, value) VALUES (1, 12) "
            + "ON CONFLICT (id) DO UPDATE SET value = excluded.value "
            + "WHERE excluded.value > value RETURNING id, value";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(12L, reader.GetInt64(1));
            Assert.False(await reader.ReadAsync());
            Assert.Equal(1, reader.RecordsAffected);
        }
    }

    [Fact]
    public async Task Remote_Transaction_CrossTableCommit_CommitsBothTables()
    {
        await using var c = new SndbConnection(RemoteConnString());
        await c.OpenAsync();

        await using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_a (id INT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await ddl.ExecuteNonQueryAsync());
            ddl.CommandText = "CREATE TABLE tx_b (id INT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await ddl.ExecuteNonQueryAsync());
        }

        await using var tx = Assert.IsType<SndbTransaction>(await c.BeginTransactionAsync());
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO tx_a (id, name) VALUES (1, 'a')";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = "INSERT INTO tx_b (id, name) VALUES (1, 'b')";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        await tx.CommitAsync();

        Assert.Equal(new long[] { 1L }, await ReadIdsAsync(c, "tx_a"));
        Assert.Equal(new long[] { 1L }, await ReadIdsAsync(c, "tx_b"));
    }

    /// <summary>远程事务会话复用 SQL 保存点，并在提交后只保留回滚目标之前和之后的行。</summary>
    [Fact]
    public async Task RemoteTransaction_SavepointRollbackRelease_CommitsExpectedRows()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();

        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE tx_savepoint (id INT, value STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await setup.ExecuteNonQueryAsync());
        }

        await using var transaction = Assert.IsType<SndbTransaction>(
            await connection.BeginTransactionAsync());
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = "INSERT INTO tx_savepoint (id, value) VALUES (1, 'before')";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());

        command.CommandText = "SAVEPOINT before_second";
        Assert.Equal(0, await command.ExecuteNonQueryAsync());
        command.CommandText = "INSERT INTO tx_savepoint (id, value) VALUES (2, 'removed')";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());

        command.CommandText = "ROLLBACK TO SAVEPOINT before_second";
        Assert.Equal(0, await command.ExecuteNonQueryAsync());
        command.CommandText = "RELEASE SAVEPOINT before_second";
        Assert.Equal(0, await command.ExecuteNonQueryAsync());

        command.CommandText = "INSERT INTO tx_savepoint (id, value) VALUES (3, 'after')";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await transaction.CommitAsync();

        command.Transaction = null;
        Assert.Equal(new long[] { 1L, 3L }, await ReadIdsAsync(connection, "tx_savepoint"));
    }

    /// <summary>REST 远程多语句 SQL batch 执行保存点脚本并在提交后读回最终行。</summary>
    [Fact]
    public async Task RemoteBatch_Rest_SavepointScript_CommitsAndReadsBack()
    {
        await using var connection = new SndbConnection(RemoteConnString() + ";Protocol=rest");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE rest_savepoint_script (id INT, value STRING, PRIMARY KEY (id))";
        Assert.Equal(0, await command.ExecuteNonQueryAsync());

        command.CommandText = "BEGIN; "
            + "INSERT INTO rest_savepoint_script (id, value) VALUES (1, 'before'); "
            + "SAVEPOINT first; "
            + "INSERT INTO rest_savepoint_script (id, value) VALUES (2, 'rolled-back'); "
            + "ROLLBACK TO SAVEPOINT first; "
            + "RELEASE SAVEPOINT first; "
            + "INSERT INTO rest_savepoint_script (id, value) VALUES (3, 'after'); "
            + "COMMIT";
        await command.ExecuteNonQueryAsync();

        Assert.Equal(new long[] { 1L, 3L }, await ReadIdsAsync(connection, "rest_savepoint_script"));
    }

    /// <summary>REST 远程连接通过 DataAdapter 完成填充、架构读取和显式更新。</summary>
    [Fact]
    public async Task RemoteDataAdapter_Rest_FillFillSchemaAndUpdate()
    {
        await using var connection = new SndbConnection(RemoteConnString() + ";Protocol=rest");
        await connection.OpenAsync();

        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE remote_adapter (id INT, code INT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await setup.ExecuteNonQueryAsync());
            setup.CommandText = "CREATE UNIQUE INDEX ux_remote_adapter_code ON remote_adapter (code)";
            Assert.Equal(0, await setup.ExecuteNonQueryAsync());
            setup.CommandText = "INSERT INTO remote_adapter (id, code, name) VALUES (1, 10, 'first'), (2, 20, 'second')";
            Assert.Equal(2, await setup.ExecuteNonQueryAsync());
        }

        using var adapter = new SndbDataAdapter(
            "SELECT id, code, name FROM remote_adapter ORDER BY id",
            connection);
        using var table = new DataTable("remote_adapter");
        Assert.Equal(2, adapter.Fill(table));
        Assert.Equal([1L, 2L], table.Rows.Cast<DataRow>().Select(static row => (long)row["id"]).ToArray());

        using var schema = new DataTable("remote_adapter_schema");
        adapter.FillSchema(schema, SchemaType.Source);
        Assert.Equal(typeof(long), schema.Columns["id"]!.DataType);
        Assert.Equal(typeof(long), schema.Columns["code"]!.DataType);
        Assert.Equal(typeof(string), schema.Columns["name"]!.DataType);

        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE remote_adapter SET name = @name WHERE id = @id";
        update.Parameters.Add(new SndbParameter("name", null)
        {
            DbType = DbType.String,
            SourceColumn = "name",
        });
        update.Parameters.Add(new SndbParameter("id", null)
        {
            DbType = DbType.Int64,
            SourceColumn = "id",
            SourceVersion = DataRowVersion.Original,
        });
        adapter.UpdateCommand = update;

        table.Rows[0]["name"] = "updated";
        Assert.Equal(1, adapter.Update(table));

        await using (var verify = connection.CreateCommand())
        {
            verify.CommandText = "SELECT name FROM remote_adapter WHERE id = 1";
            Assert.Equal("updated", Assert.IsType<string>(await verify.ExecuteScalarAsync()));
        }

        update.CommandText = "UPDATE remote_adapter SET code = @code WHERE id = @id";
        update.Parameters.Clear();
        update.Parameters.Add(new SndbParameter("code", null)
        {
            DbType = DbType.Int64,
            SourceColumn = "code",
        });
        update.Parameters.Add(new SndbParameter("id", null)
        {
            DbType = DbType.Int64,
            SourceColumn = "id",
            SourceVersion = DataRowVersion.Original,
        });
        table.Rows[0]["code"] = 30L;
        table.Rows[1]["code"] = 30L;

        Assert.Throws<SndbServerException>(() => adapter.Update(table));

        await using (var verify = connection.CreateCommand())
        {
            verify.CommandText = "SELECT id, code FROM remote_adapter ORDER BY id";
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal([1L, 30L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.True(await reader.ReadAsync());
            Assert.Equal([2L, 20L], Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64));
            Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public async Task Remote_Transaction_WithSerializableReads_ReturnsTransactionViewAndCommits()
    {
        await using var connection = new SndbConnection(RemoteConnString());
        await connection.OpenAsync();

        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE tx_serializable (id INT, name STRING, PRIMARY KEY (id))";
            await setup.ExecuteNonQueryAsync();
            setup.CommandText = "INSERT INTO tx_serializable (id, name) VALUES (1, 'pump')";
            await setup.ExecuteNonQueryAsync();
        }

        await using var transaction = Assert.IsType<SndbTransaction>(
            await connection.BeginTransactionAsync(IsolationLevel.Serializable));
        Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);

        Assert.Equal(new long[] { 1L }, await ReadIdsAsync(connection, "tx_serializable", transaction));

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO tx_serializable (id, name) VALUES (2, 'fan')";
            await insert.ExecuteNonQueryAsync();
        }

        Assert.Equal(new long[] { 1L, 2L }, await ReadIdsAsync(connection, "tx_serializable", transaction));
        await transaction.CommitAsync();

        Assert.Equal(new long[] { 1L, 2L }, await ReadIdsAsync(connection, "tx_serializable"));
    }

    [Fact]
    public async Task RemoteTransaction_InsertReturningWithConcurrentInsert_CommitsReservedId()
    {
        await using var transactionConnection = new SndbConnection(RemoteConnString());
        await transactionConnection.OpenAsync();
        await using var concurrentConnection = new SndbConnection(RemoteConnString());
        await concurrentConnection.OpenAsync();

        await using (var ddl = transactionConnection.CreateCommand())
        {
            ddl.CommandText = "CREATE TABLE tx_returning (id INT AUTO_INCREMENT, name STRING, PRIMARY KEY (id))";
            Assert.Equal(0, await ddl.ExecuteNonQueryAsync());
        }

        await using var transaction = Assert.IsType<SndbTransaction>(
            await transactionConnection.BeginTransactionAsync());
        long reservedId;
        await using (var insert = transactionConnection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO tx_returning (name) VALUES ('reserved') RETURNING id";
            reservedId = Assert.IsType<long>(await insert.ExecuteScalarAsync());
        }

        long concurrentId;
        await using (var insert = concurrentConnection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO tx_returning (name) VALUES ('concurrent') RETURNING id";
            concurrentId = Assert.IsType<long>(await insert.ExecuteScalarAsync());
        }

        Assert.NotEqual(reservedId, concurrentId);
        await transaction.CommitAsync();

        await using var select = transactionConnection.CreateCommand();
        select.CommandText = "SELECT id, name FROM tx_returning ORDER BY id";
        await using var reader = await select.ExecuteReaderAsync();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(1), reader.GetInt64(0));

        Assert.Equal(2, rows.Count);
        Assert.Equal(reservedId, rows["reserved"]);
        Assert.Equal(concurrentId, rows["concurrent"]);
    }

    [Fact]
    public void Remote_ReadOnlyToken_InsertForbidden()
    {
        // 先用 admin 建表
        using (var admin = OpenRemote(_adminToken))
        using (var ddl = admin.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT m3 (host TAG, v FIELD FLOAT)";
            ddl.ExecuteNonQuery();
        }

        using var c = OpenRemote(_readOnlyToken);
        using var ins = c.CreateCommand();
        ins.CommandText = "INSERT INTO m3 (time, host, v) VALUES (1, 'a', 1)";
        var ex = Assert.Throws<SndbServerException>(() => ins.ExecuteNonQuery());
        Assert.Equal("forbidden", ex.Error);
    }

    [Fact]
    public void Remote_BadSql_ThrowsTsdbServerException()
    {
        using var c = OpenRemote();
        using var bad = c.CreateCommand();
        bad.CommandText = "SELECT FROM nope_table";
        var ex = Assert.Throws<SndbServerException>(() => bad.ExecuteNonQuery());
        Assert.Equal("sql_error", ex.Error);
    }

    [Fact]
    public void Remote_MissingToken_Unauthorized()
    {
        var cs = $"Data Source=sonnetdb+http://{new Uri(_baseUrl).Authority}/{_dbName}";
        using var c = new SndbConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM whatever";
        var ex = Assert.Throws<SndbServerException>(() => cmd.ExecuteNonQuery());
        Assert.Equal("unauthorized", ex.Error);
    }

    [Fact]
    public void Remote_UnknownDatabase_NotFound()
    {
        var cs = $"Data Source=sonnetdb+http://{new Uri(_baseUrl).Authority}/no_such_db;Token={_adminToken}";
        using var c = new SndbConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM x";
        var ex = Assert.Throws<SndbServerException>(() => cmd.ExecuteNonQuery());
        Assert.Equal("db_not_found", ex.Error);
    }

    private static async Task<long[]> ReadIdsAsync(
        SndbConnection connection,
        string tableName,
        SndbTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT id FROM {tableName} ORDER BY id";
        await using var reader = await cmd.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt64(0));
        return [.. ids];
    }
}
