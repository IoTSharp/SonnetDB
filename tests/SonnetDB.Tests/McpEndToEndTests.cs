using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SonnetDB.Analysis;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Mcp;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>
/// 端到端测试：启动真实 SonnetDB Server，并通过官方 MCP client 调用 `/mcp/{db}`。
/// </summary>
public sealed partial class McpEndToEndTests : IAsyncLifetime
{
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private string? _dataRoot;
    private const string _adminToken = "mcp-admin-token";
    private const string _readOnlyToken = "mcp-readonly-token";
    private const string _dbName = "mcp_e2e";
    private const string _hiddenDbName = "mcp_hidden";

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sonnetdb-mcp-" + Guid.NewGuid().ToString("N"));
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

        var addresses = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
        _baseUrl = addresses.Addresses.First();

        using var admin = CreateHttpClient(_adminToken);
        await CreateDatabaseAsync(admin, _dbName);
        await CreateDatabaseAsync(admin, _hiddenDbName);
        await ExecuteSqlAsync(admin, "CREATE MEASUREMENT cpu (host TAG, usage FIELD FLOAT, temp FIELD INT)");
        await ExecuteSqlAsync(admin,
            "INSERT INTO cpu (time, host, usage, temp) VALUES " +
            "(1000, 'h1', 0.5, 11), " +
            "(2000, 'h1', 0.7, 12), " +
            "(3000, 'h1', 0.9, 13)");
        await ExecuteSqlAsync(admin, "CREATE MEASUREMENT mem (host TAG, used FIELD INT)");

        var registry = _app!.Services.GetRequiredService<TsdbRegistry>();
        Assert.True(registry.TryGet(_dbName, out var tsdb));
        _ = tsdb.FlushNow();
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
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ListTools_ReturnsReadOnlyMcpTools()
    {
        await using var client = await CreateMcpClientAsync();

        var tools = await client.ListToolsAsync();
        var names = tools.Select(t => t.Name).OrderBy(static name => name, StringComparer.Ordinal).ToArray();

        string[] establishedToolNames =
        [
            "describe_measurement",
            "docs_search",
            "get_knowledge_chunk",
            "get_knowledge_document",
            "get_knowledge_evidence",
            "explain_sql",
            "list_databases",
            "list_measurements",
            "query_sql",
            "sample_rows",
            "search_knowledge",
            "skill_load",
            "skill_search",
        ];
        foreach (var toolName in establishedToolNames)
            Assert.Contains(toolName, names);

        var establishedTools = tools.Where(tool => establishedToolNames.Contains(tool.Name, StringComparer.Ordinal));
        foreach (var tool in establishedTools)
        {
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.False(tool.ProtocolTool.Annotations?.DestructiveHint);
            Assert.True(tool.ProtocolTool.Annotations?.IdempotentHint);
            Assert.False(tool.ProtocolTool.Annotations?.OpenWorldHint);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        }
    }

    [Fact]
    public async Task ListTools_AdvertisesVersionedInputAndOutputSchemas()
    {
        await using var client = await CreateMcpClientAsync();

        var tools = (await client.ListToolsAsync()).ToDictionary(static tool => tool.Name, StringComparer.Ordinal);

        AssertToolSchema(tools["list_databases"], [], [], ["contractVersion", "currentDatabase", "databases"]);
        AssertToolSchema(tools["list_measurements"], ["maxRows"], [],
            ["contractVersion", "database", "measurements", "truncated", "schemaRevision"]);
        AssertToolSchema(tools["describe_measurement"], ["name"], ["name"],
            ["contractVersion", "database", "measurement", "columns", "schemaRevision"]);
        AssertToolSchema(tools["sample_rows"], ["measurement", "n"], ["measurement"],
            ["contractVersion", "database", "measurement", "requestedRows", "columns", "rows", "returnedRows", "truncated"]);
        AssertToolSchema(tools["query_sql"], ["sql", "maxRows"], ["sql"],
            ["contractVersion", "database", "statementType", "columns", "rows", "returnedRows", "truncated"]);
        AssertToolSchema(tools["explain_sql"], ["sql"], ["sql"],
            [
                "contractVersion", "database", "statementType", "measurement", "matchedSeriesCount",
                "estimatedSegmentCount", "estimatedBlockCount", "estimatedScannedRows",
                "estimatedMemTableRows", "estimatedSegmentRows", "hasTimeFilter", "tagFilterCount",
            ]);
        AssertToolSchema(tools["docs_search"], ["query", "k"], ["query"],
            ["contractVersion", "query", "requested", "hits"]);
        AssertToolSchema(tools["search_knowledge"],
            ["query", "k", "database", "stream", "generationRevision", "allowedDocumentIds", "metadata"],
            ["query"],
            ["contractVersion", "scope", "database", "stream", "query", "requested", "generationId", "generationRevision", "profileId", "hits"]);
        AssertToolSchema(tools["get_knowledge_chunk"],
            ["contentId", "chunkId", "database", "stream", "generationRevision", "allowedDocumentIds"],
            ["contentId", "chunkId"],
            ["contractVersion", "database", "stream", "generationId", "generationRevision", "profileId",
                "contentId", "chunkId", "contentHash", "metadata", "text", "source", "section", "ordinal"]);
        AssertToolSchema(tools["get_knowledge_document"],
            ["contentId", "database", "stream", "generationRevision", "maxChunks", "allowedDocumentIds"],
            ["contentId"],
            ["contractVersion", "database", "stream", "generationId", "generationRevision", "profileId",
                "contentId", "contentHash", "source", "mimeType", "sizeBytes", "metadata", "chunks"]);
        AssertToolSchema(tools["get_knowledge_evidence"],
            ["contentId", "chunkId", "startOffset", "endOffset", "database", "stream", "generationRevision", "allowedDocumentIds"],
            ["contentId", "chunkId", "startOffset", "endOffset"],
            ["contractVersion", "database", "stream", "generationId", "generationRevision", "profileId",
                "contentId", "documentId", "chunkId", "contentHash", "metadata", "evidence", "quotedText",
                "source", "section"]);
        AssertToolSchema(tools["skill_search"], ["query", "k"], ["query"],
            ["contractVersion", "query", "requested", "hits"]);
        AssertToolSchema(tools["skill_load"], ["name"], ["name"],
            ["contractVersion", "name", "description", "triggers", "requiresTools", "body", "source"]);
    }

    [Fact]
    public async Task QuerySql_WithWriteStatement_ReturnsCompatibleTextAndTypedError()
    {
        await using var client = await CreateMcpClientAsync();

        var result = await client.CallToolAsync(
            "query_sql",
            new Dictionary<string, object?>
            {
                ["sql"] = "DELETE FROM cpu WHERE time = 1000",
            });

        Assert.True(result.IsError.GetValueOrDefault());
        Assert.Equal(2, result.Content.Count);
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        Assert.Contains("query_sql 仅支持", text, StringComparison.Ordinal);

        Assert.False(result.StructuredContent.HasValue);
        var typedText = Assert.IsType<TextContentBlock>(result.Content[1]).Text;
        using var errorDocument = JsonDocument.Parse(typedText);
        var error = errorDocument.RootElement;
        Assert.Equal(SonnetDbMcpContract.Version, error.GetProperty("contractVersion").GetString());
        Assert.Equal(SonnetDbMcpErrorCodes.ReadOnlyViolation, error.GetProperty("code").GetString());
        Assert.Equal(text, error.GetProperty("message").GetString());
        Assert.False(error.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task QuerySql_WithInvalidRowLimit_ReturnsStableInvalidArgumentCode()
    {
        await using var client = await CreateMcpClientAsync();

        var result = await client.CallToolAsync(
            "query_sql",
            new Dictionary<string, object?>
            {
                ["sql"] = "SELECT * FROM cpu",
                ["maxRows"] = 0,
            });

        Assert.True(result.IsError.GetValueOrDefault());
        Assert.Equal(2, result.Content.Count);
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        Assert.Contains("maxRows", text, StringComparison.Ordinal);

        var typedText = Assert.IsType<TextContentBlock>(result.Content[1]).Text;
        using var errorDocument = JsonDocument.Parse(typedText);
        Assert.Equal(
            SonnetDbMcpErrorCodes.InvalidArgument,
            errorDocument.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task QuerySql_WithoutLimit_AppliesRowCapAndMarksTruncated()
    {
        await using var client = await CreateMcpClientAsync();

        var result = await client.CallToolAsync(
            "query_sql",
            new Dictionary<string, object?>
            {
                ["sql"] = "SELECT time, usage FROM cpu WHERE host = 'h1'",
                ["maxRows"] = 2,
            });

        Assert.False(result.IsError.GetValueOrDefault());
        Assert.True(result.StructuredContent.HasValue);

        var structured = result.StructuredContent.Value;
        Assert.Equal(_dbName, structured.GetProperty("database").GetString());
        Assert.Equal(SonnetDbMcpContract.Version, structured.GetProperty("contractVersion").GetString());
        Assert.Equal("select", structured.GetProperty("statementType").GetString());
        Assert.Equal(2, structured.GetProperty("returnedRows").GetInt32());
        Assert.True(structured.GetProperty("truncated").GetBoolean());

        var rows = structured.GetProperty("rows");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(1000L, rows[0][0].GetProperty("integerValue").GetInt64());
        Assert.Equal(0.5, rows[0][1].GetProperty("doubleValue").GetDouble());
    }

    [Fact]
    public async Task ListMeasurements_AndDescribeMeasurement_ReturnStructuredResults()
    {
        await using var client = await CreateMcpClientAsync();

        var measurements = await client.CallToolAsync(
            "list_measurements",
            new Dictionary<string, object?> { ["maxRows"] = 10 });
        Assert.False(measurements.IsError.GetValueOrDefault());
        var measurementNames = measurements.StructuredContent!.Value.GetProperty("measurements")
            .EnumerateArray()
            .Select(static element => element.GetString())
            .ToArray();
        Assert.Equal(new[] { "cpu", "mem" }, measurementNames);
        string listRevision = measurements.StructuredContent!.Value.GetProperty("schemaRevision").GetString()!;
        Assert.Equal(64, listRevision.Length);

        var describe = await client.CallToolAsync(
            "describe_measurement",
            new Dictionary<string, object?> { ["name"] = "cpu" });
        Assert.False(describe.IsError.GetValueOrDefault());
        Assert.Equal(listRevision, describe.StructuredContent!.Value.GetProperty("schemaRevision").GetString());

        var columns = describe.StructuredContent!.Value.GetProperty("columns");
        Assert.Equal(3, columns.GetArrayLength());
        Assert.Equal("host", columns[0].GetProperty("name").GetString());
        Assert.Equal("tag", columns[0].GetProperty("columnType").GetString());
        Assert.Equal("usage", columns[1].GetProperty("name").GetString());
        Assert.Equal("float64", columns[1].GetProperty("dataType").GetString());
    }

    [Fact]
    public async Task ListDatabases_WithDynamicUserGrant_ReturnsOnlyVisibleDatabases()
    {
        using var admin = CreateHttpClient(_adminToken);
        await ExecuteSqlAsync(admin, "CREATE USER dbreader WITH PASSWORD 'p'");
        await ExecuteSqlAsync(admin, $"GRANT READ ON DATABASE {_dbName} TO dbreader");

        var token = await LoginAsync("dbreader", "p");

        await using var client = await CreateMcpClientAsync(token);
        var result = await client.CallToolAsync("list_databases", new Dictionary<string, object?>());

        Assert.False(result.IsError.GetValueOrDefault());
        var databases = result.StructuredContent!.Value.GetProperty("databases")
            .EnumerateArray()
            .Select(static element => element.GetString())
            .ToArray();
        Assert.Equal(new[] { _dbName }, databases);
        Assert.Equal(_dbName, result.StructuredContent!.Value.GetProperty("currentDatabase").GetString());
    }

    [Fact]
    public async Task SampleRows_WithLimit_ReturnsStructuredRows()
    {
        await using var client = await CreateMcpClientAsync();

        var result = await client.CallToolAsync(
            "sample_rows",
            new Dictionary<string, object?>
            {
                ["measurement"] = "cpu",
                ["n"] = 2,
            });

        Assert.False(result.IsError.GetValueOrDefault());
        var structured = result.StructuredContent!.Value;
        Assert.Equal(_dbName, structured.GetProperty("database").GetString());
        Assert.Equal("cpu", structured.GetProperty("measurement").GetString());
        Assert.Equal(2, structured.GetProperty("requestedRows").GetInt32());
        Assert.Equal(2, structured.GetProperty("returnedRows").GetInt32());
        Assert.True(structured.GetProperty("truncated").GetBoolean());

        var columns = structured.GetProperty("columns").EnumerateArray().Select(static x => x.GetString()).ToArray();
        Assert.Equal(new[] { "time", "host", "usage", "temp" }, columns);
        Assert.Equal(2, structured.GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public async Task ExplainSql_WithTimeAndTagFilter_ReturnsEstimatedScanStats()
    {
        await using var client = await CreateMcpClientAsync();

        var result = await client.CallToolAsync(
            "explain_sql",
            new Dictionary<string, object?>
            {
                ["sql"] = "SELECT usage FROM cpu WHERE host = 'h1' AND time >= 1000 AND time <= 2000",
            });

        Assert.False(result.IsError.GetValueOrDefault());
        var structured = result.StructuredContent!.Value;
        Assert.Equal(_dbName, structured.GetProperty("database").GetString());
        Assert.Equal("select", structured.GetProperty("statementType").GetString());
        Assert.Equal("cpu", structured.GetProperty("measurement").GetString());
        Assert.Equal(1, structured.GetProperty("matchedSeriesCount").GetInt32());
        Assert.Equal(1, structured.GetProperty("estimatedSegmentCount").GetInt32());
        Assert.Equal(1, structured.GetProperty("estimatedBlockCount").GetInt32());
        Assert.Equal(2, structured.GetProperty("estimatedScannedRows").GetInt64());
        Assert.Equal(0, structured.GetProperty("estimatedMemTableRows").GetInt64());
        Assert.Equal(2, structured.GetProperty("estimatedSegmentRows").GetInt64());
        Assert.True(structured.GetProperty("hasTimeFilter").GetBoolean());
        Assert.Equal(1, structured.GetProperty("tagFilterCount").GetInt32());
    }

    [Fact]
    public async Task ListMeasurements_AfterSchemaChange_WithinCacheWindow_RefreshesSnapshot()
    {
        await using var client = await CreateMcpClientAsync();

        var first = await client.CallToolAsync(
            "list_measurements",
            new Dictionary<string, object?> { ["maxRows"] = 10 });
        Assert.False(first.IsError.GetValueOrDefault());
        string firstRevision = first.StructuredContent!.Value.GetProperty("schemaRevision").GetString()!;

        using var admin = CreateHttpClient(_adminToken);
        await ExecuteSqlAsync(admin, "CREATE MEASUREMENT disk (host TAG, used FIELD INT)");

        var second = await client.CallToolAsync(
            "list_measurements",
            new Dictionary<string, object?> { ["maxRows"] = 10 });
        Assert.False(second.IsError.GetValueOrDefault());

        var measurements = second.StructuredContent!.Value.GetProperty("measurements")
            .EnumerateArray()
            .Select(static element => element.GetString())
            .ToArray();
        Assert.Equal(new[] { "cpu", "disk", "mem" }, measurements);
        Assert.NotEqual(firstRevision, second.StructuredContent!.Value.GetProperty("schemaRevision").GetString());
    }

    [Fact]
    public async Task DescribeMeasurement_AfterColumnEvolution_WithinCacheWindow_RefreshesColumns()
    {
        await using var client = await CreateMcpClientAsync();
        var args = new Dictionary<string, object?> { ["name"] = "cpu" };
        var first = await client.CallToolAsync("describe_measurement", args);
        Assert.False(first.IsError.GetValueOrDefault());
        string firstRevision = first.StructuredContent!.Value.GetProperty("schemaRevision").GetString()!;
        Assert.Equal(3, first.StructuredContent!.Value.GetProperty("columns").GetArrayLength());

        using var admin = CreateHttpClient(_adminToken);
        await ExecuteSqlAsync(admin,
            "INSERT INTO cpu (time, host, usage, pressure) VALUES (4000, 'h1', 1.5, 2.5)");

        var second = await client.CallToolAsync("describe_measurement", args);
        Assert.False(second.IsError.GetValueOrDefault());
        Assert.Equal(4, second.StructuredContent!.Value.GetProperty("columns").GetArrayLength());
        Assert.NotEqual(firstRevision, second.StructuredContent!.Value.GetProperty("schemaRevision").GetString());
    }

    [Fact]
    public async Task Resources_ReturnMeasurementSchemaAndDatabaseStats()
    {
        await using var client = await CreateMcpClientAsync();

        var resources = await client.ListResourcesAsync();
        Assert.Contains(resources, static resource => resource.Uri == "sonnetdb://schema/measurements");
        Assert.Contains(resources, static resource => resource.Uri == "sonnetdb://stats/database");

        var templates = await client.ListResourceTemplatesAsync();
        Assert.Contains(templates, static template => template.UriTemplate == "sonnetdb://schema/measurement/{name}");

        var measurements = await client.ReadResourceAsync("sonnetdb://schema/measurements");
        var measurementsText = Assert.IsType<TextResourceContents>(measurements.Contents[0]).Text;
        using (var doc = JsonDocument.Parse(measurementsText))
        {
            Assert.Equal(SonnetDbMcpContract.Version, doc.RootElement.GetProperty("contractVersion").GetString());
            Assert.Equal(64, doc.RootElement.GetProperty("schemaRevision").GetString()!.Length);
            var names = doc.RootElement.GetProperty("measurements")
                .EnumerateArray()
                .Select(static element => element.GetString())
                .ToArray();
            Assert.Equal(new[] { "cpu", "mem" }, names);
        }

        var schema = await client.ReadResourceAsync("sonnetdb://schema/measurement/cpu");
        var schemaText = Assert.IsType<TextResourceContents>(schema.Contents[0]).Text;
        using (var doc = JsonDocument.Parse(schemaText))
        {
            Assert.Equal("cpu", doc.RootElement.GetProperty("measurement").GetString());
            Assert.Equal(64, doc.RootElement.GetProperty("schemaRevision").GetString()!.Length);
            Assert.Equal(3, doc.RootElement.GetProperty("columns").GetArrayLength());
        }

        var stats = await client.ReadResourceAsync("sonnetdb://stats/database");
        var statsText = Assert.IsType<TextResourceContents>(stats.Contents[0]).Text;
        using var statsDoc = JsonDocument.Parse(statsText);
        Assert.Equal(_dbName, statsDoc.RootElement.GetProperty("database").GetString());
        Assert.Equal(2, statsDoc.RootElement.GetProperty("measurementCount").GetInt32());
        Assert.True(statsDoc.RootElement.GetProperty("segmentCount").GetInt32() >= 0);
    }

    [Fact]
    public async Task DynamicUser_WithoutGrant_CannotAccessMcpEndpoint()
    {
        using var admin = CreateHttpClient(_adminToken);
        await ExecuteSqlAsync(admin, "CREATE USER nogrant WITH PASSWORD 'p'");

        var token = await LoginAsync("nogrant", "p");

        using var client = CreateHttpClient(token);
        var response = await client.GetAsync($"/mcp/{_dbName}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DynamicUser_WithReadGrant_CanUseMcpTools()
    {
        using var admin = CreateHttpClient(_adminToken);
        await ExecuteSqlAsync(admin, "CREATE USER reader WITH PASSWORD 'p'");
        await ExecuteSqlAsync(admin, $"GRANT READ ON DATABASE {_dbName} TO reader");

        var token = await LoginAsync("reader", "p");

        await using var client = await CreateMcpClientAsync(token);
        var result = await client.CallToolAsync(
            "list_measurements",
            new Dictionary<string, object?>
            {
                ["maxRows"] = 10,
            });

        Assert.False(result.IsError.GetValueOrDefault());
        var measurements = result.StructuredContent!.Value.GetProperty("measurements")
            .EnumerateArray()
            .Select(static element => element.GetString())
            .ToArray();
        Assert.Equal(new[] { "cpu", "mem" }, measurements);
    }

    [Fact]
    public async Task FacadeTools_ReturnTypedNotSupportedAuthorizationAndFilterErrors()
    {
        await using var client = await CreateMcpClientAsync();

        var notSupported = await client.CallToolAsync(
            "search_knowledge_keyword",
            new Dictionary<string, object?> { ["query"] = "pump" });
        Assert.True(notSupported.IsError.GetValueOrDefault());
        Assert.Equal("not_supported", notSupported.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Equal(_dbName, notSupported.StructuredContent!.Value.GetProperty("database").GetString());
        Assert.False(string.IsNullOrWhiteSpace(notSupported.StructuredContent!.Value.GetProperty("traceId").GetString()));

        var emptyAuthorization = await client.CallToolAsync(
            "get_knowledge_chunk",
            new Dictionary<string, object?>
            {
                ["contentId"] = "content",
                ["chunkId"] = "chunk",
                ["allowedDocumentIds"] = Array.Empty<string>(),
            });
        Assert.True(emptyAuthorization.IsError.GetValueOrDefault());
        Assert.Equal(SonnetDbMcpErrorCodes.AuthorizationEmpty,
            emptyAuthorization.StructuredContent!.Value.GetProperty("code").GetString());

        var crossDatabase = await client.CallToolAsync(
            "search_knowledge",
            new Dictionary<string, object?>
            {
                ["query"] = "pump",
                ["database"] = "another_database",
            });
        Assert.True(crossDatabase.IsError.GetValueOrDefault());
        Assert.Equal(SonnetDbMcpErrorCodes.AuthorizationDenied,
            crossDatabase.StructuredContent!.Value.GetProperty("code").GetString());

        var badFilter = await client.CallToolAsync(
            "search_knowledge",
            new Dictionary<string, object?>
            {
                ["query"] = "pump",
                ["metadata"] = new Dictionary<string, object?> { [new string('x', 257)] = "value" },
            });
        Assert.True(badFilter.IsError.GetValueOrDefault());
        var badFilterError = JsonDocument.Parse(Assert.IsType<TextContentBlock>(badFilter.Content[1]).Text);
        Assert.Equal(SonnetDbMcpErrorCodes.InvalidArgument,
            badFilterError.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnalysisFacade_PublishesReadsListsAndCancelsWithPermissionBoundary()
    {
        await using var admin = await CreateMcpClientAsync(_adminToken);
        await using var reader = await CreateMcpClientAsync();
        var arguments = new Dictionary<string, object?>
        {
            ["idempotencyKey"] = "mcp-analysis-492-1",
            ["analysisType"] = AnalysisJobTypes.WorkOrder,
            ["businessObjectType"] = "ticket",
            ["businessObjectId"] = "ticket-1",
            ["inputSnapshotHash"] = "hash-1",
            ["provider"] = "mock",
            ["model"] = "mock-model",
            ["promptVersion"] = "prompt-v1",
        };

        var forbidden = await reader.CallToolAsync("publish_analysis_job", arguments);
        Assert.True(forbidden.IsError.GetValueOrDefault());
        Assert.Equal(SonnetDbMcpErrorCodes.Forbidden,
            forbidden.StructuredContent!.Value.GetProperty("code").GetString());

        var published = await admin.CallToolAsync("publish_analysis_job", arguments);
        Assert.False(published.IsError.GetValueOrDefault());
        var job = published.StructuredContent!.Value;
        Guid jobId = Guid.Parse(job.GetProperty("jobId").GetString()!);
        Assert.Equal(AnalysisJobStatuses.Queued, job.GetProperty("status").GetString());
        Assert.Equal(0, job.GetProperty("allowedDocumentCount").GetInt32());
        Assert.False(job.TryGetProperty("inputJson", out _));
        Assert.False(string.IsNullOrWhiteSpace(job.GetProperty("traceId").GetString()));

        var details = await admin.CallToolAsync(
            "get_analysis_job",
            new Dictionary<string, object?> { ["jobId"] = jobId });
        Assert.False(details.IsError.GetValueOrDefault());
        Assert.Equal(0, details.StructuredContent!.Value.GetProperty("modelRunCount").GetInt32());

        var runs = await admin.CallToolAsync(
            "list_analysis_runs",
            new Dictionary<string, object?> { ["jobId"] = jobId });
        Assert.False(runs.IsError.GetValueOrDefault());
        Assert.Empty(runs.StructuredContent!.Value.GetProperty("runs").EnumerateArray());

        var listed = await admin.CallToolAsync(
            "list_analysis_jobs",
            new Dictionary<string, object?> { ["limit"] = 10 });
        Assert.False(listed.IsError.GetValueOrDefault());
        Assert.Contains(
            listed.StructuredContent!.Value.GetProperty("jobs").EnumerateArray(),
            item => item.GetProperty("jobId").GetString() == jobId.ToString("D"));

        var cancelled = await admin.CallToolAsync(
            "cancel_analysis_job",
            new Dictionary<string, object?> { ["jobId"] = jobId });
        Assert.False(cancelled.IsError.GetValueOrDefault());
        Assert.Equal(AnalysisJobStatuses.Cancelled, cancelled.StructuredContent!.Value.GetProperty("status").GetString());

        var missingResult = await admin.CallToolAsync(
            "get_analysis_result",
            new Dictionary<string, object?> { ["jobId"] = jobId });
        Assert.True(missingResult.IsError.GetValueOrDefault());
        Assert.Equal("analysis_job_not_found", missingResult.StructuredContent!.Value.GetProperty("code").GetString());
    }

    private HttpClient CreateHttpClient(string? token = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        if (!string.IsNullOrEmpty(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<McpClient> CreateMcpClientAsync(string? token = null)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(new Uri(_baseUrl), $"/mcp/{_dbName}"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer {token ?? _readOnlyToken}",
                },
            },
            LoggerFactory.Create(static _ => { }));

        return await McpClient.CreateAsync(transport);
    }

    private async Task<string> LoginAsync(string username, string password)
    {
        using var client = CreateHttpClient();
        var response = await client.PostAsync(
            "/v1/auth/login",
            JsonContent.Create(new LoginRequest(username, password), ServerJsonContext.Default.LoginRequest));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"登录失败：{(int)response.StatusCode} {body}");

        var login = JsonSerializer.Deserialize(body, ServerJsonContext.Default.LoginResponse);
        Assert.NotNull(login);
        return login!.Token;
    }

    private static async Task CreateDatabaseAsync(HttpClient client, string databaseName)
    {
        var response = await client.PostAsync(
            "/v1/db",
            JsonContent.Create(new CreateDatabaseRequest(databaseName), ServerJsonContext.Default.CreateDatabaseRequest));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"创建数据库失败：{(int)response.StatusCode} {body}");
    }

    private async Task ExecuteSqlAsync(HttpClient client, string sql)
    {
        var response = await client.PostAsync(
            $"/v1/db/{_dbName}/sql",
            JsonContent.Create(new SqlRequest(sql), ServerJsonContext.Default.SqlRequest));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"执行 SQL 失败：{(int)response.StatusCode} {body}");
    }

    private static void AssertToolSchema(
        McpClientTool tool,
        IReadOnlyList<string> inputProperties,
        IReadOnlyList<string> requiredInputProperties,
        IReadOnlyList<string> outputProperties)
    {
        Assert.Equal("object", tool.JsonSchema.GetProperty("type").GetString());
        var actualInputProperties = tool.JsonSchema.GetProperty("properties");
        foreach (var property in inputProperties)
        {
            Assert.True(actualInputProperties.TryGetProperty(property, out var propertySchema));
            AssertSchemaIncludesType(propertySchema, GetEstablishedPropertyType(property));
        }

        IEnumerable<string> actualRequired = tool.JsonSchema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(static item => item.GetString()!).Order(StringComparer.Ordinal)
            : Enumerable.Empty<string>();
        Assert.Equal(requiredInputProperties.Order(StringComparer.Ordinal), actualRequired);

        Assert.True(tool.ReturnJsonSchema.HasValue);
        var outputSchema = tool.ReturnJsonSchema.Value;
        Assert.Equal("object", outputSchema.GetProperty("type").GetString());
        var actualOutputProperties = outputSchema.GetProperty("properties");
        foreach (var property in outputProperties)
        {
            Assert.True(actualOutputProperties.TryGetProperty(property, out var propertySchema));
            AssertSchemaIncludesType(propertySchema, GetEstablishedPropertyType(property));
        }

        Assert.False(actualOutputProperties.TryGetProperty("content", out _));
        Assert.False(actualOutputProperties.TryGetProperty("isError", out _));
    }

    private static string GetEstablishedPropertyType(string propertyName) => propertyName switch
    {
        "maxRows" or "n" or "k" or "requestedRows" or "returnedRows" or "requested"
            or "matchedSeriesCount" or "estimatedSegmentCount" or "estimatedBlockCount"
            or "estimatedScannedRows" or "estimatedMemTableRows" or "estimatedSegmentRows"
            or "tagFilterCount" or "generationRevision" or "ordinal" or "maxChunks" or "sizeBytes"
            or "startOffset" or "endOffset" => "integer",
        "truncated" or "hasTimeFilter" => "boolean",
        "metadata" or "evidence" => "object",
        "databases" or "measurements" or "columns" or "rows" or "hits" or "triggers"
            or "requiresTools" or "allowedDocumentIds" or "chunks" => "array",
        _ => "string",
    };

    private static void AssertSchemaIncludesType(JsonElement schema, string expectedType)
    {
        if (schema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
            {
                Assert.Equal(expectedType, type.GetString());
                return;
            }

            if (type.ValueKind == JsonValueKind.Array)
            {
                Assert.Contains(type.EnumerateArray(), item => item.GetString() == expectedType);
                return;
            }
        }

        Assert.True(schema.TryGetProperty("anyOf", out var anyOf));
        Assert.Contains(
            anyOf.EnumerateArray(),
            option => option.TryGetProperty("type", out var optionType) && optionType.GetString() == expectedType);
    }
}
