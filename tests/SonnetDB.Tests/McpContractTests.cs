using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SonnetDB.Auth;
using SonnetDB.Copilot;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Mcp;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>
/// MCP wire contract 的兼容性测试。
/// </summary>
public sealed class McpContractTests
{
    [Fact]
    public void RegisterTools_WithSourceGeneratedMetadata_AdvertisesReadAndWriteSchemas()
    {
        // Use only the production source-generated resolver, even when the test host enables reflection.
        var options = SonnetDbMcpJson.ToolOptions;
        Assert.Null(options.TypeInfoResolver!.GetTypeInfo(typeof(UnregisteredPayload), options));
        var services = new ServiceCollection();
        services.AddSingleton<SonnetDbMcpContextAccessor>();
        services.AddSingleton<TsdbRegistry>();
        services.AddSingleton<GrantsStore>();
        services.AddSingleton<SonnetDbMcpSchemaCache>();
        services.AddSingleton<SonnetDbMcpExplainSqlService>();
        services.AddSingleton<DocsSearchService>();
        services.AddSingleton<CopilotRagKnowledgeStore>();
        services.AddSingleton<SkillSearchService>();
        services.AddSingleton<SkillRegistry>();
        services.AddSingleton<AnalysisJobService>();
        services.AddSingleton<SonnetMqStore>(_ => throw new InvalidOperationException("Schema-only fixture."));
        services.AddMcpServer().WithTools<SonnetDbMcpTools>(options);
        using var provider = services.BuildServiceProvider();

        var tools = provider.GetServices<McpServerTool>().ToArray();
        Assert.True(tools.Length >= 43);
        string[] legacyWriteTools = ["put_kv", "delete_kv", "create_bucket", "delete_bucket", "put_object", "delete_object",
            "put_document", "delete_document", "publish_mq", "ack_mq", "upsert_graph_vertex", "delete_graph_vertex",
            "upsert_graph_edge", "delete_graph_edge", "execute_sql"];
        string[] analysisControlWriteTools = ["publish_analysis_job", "cancel_analysis_job", "retry_analysis_job",
            "reconcile_analysis_job", "feedback_analysis_job"];
        string[] writeTools = [.. legacyWriteTools, .. analysisControlWriteTools];
        Assert.All(legacyWriteTools, name => Assert.Contains(tools, tool => tool.ProtocolTool.Name == name));
        Assert.Contains(tools, tool => tool.ProtocolTool.Name == "publish_analysis_job");
        Assert.Contains(tools, tool => tool.ProtocolTool.Name == "cancel_analysis_job");
        var nonDestructiveWriteTools = new HashSet<string>(analysisControlWriteTools, StringComparer.Ordinal)
        {
            "create_bucket",
            "publish_mq",
        };
        Assert.All(tools, tool =>
        {
            var contract = tool.ProtocolTool;
            var write = writeTools.Contains(contract.Name, StringComparer.Ordinal);
            Assert.Equal(!write, contract.Annotations?.ReadOnlyHint);
            Assert.Equal(write && !nonDestructiveWriteTools.Contains(contract.Name), contract.Annotations?.DestructiveHint);
            Assert.Equal(!write || analysisControlWriteTools.Contains(contract.Name, StringComparer.Ordinal), contract.Annotations?.IdempotentHint);
            Assert.False(contract.Annotations?.OpenWorldHint);
            Assert.False(contract.InputSchema.GetProperty("properties").TryGetProperty("cancellationToken", out _));
            Assert.True(contract.OutputSchema.HasValue);
            var output = contract.OutputSchema.GetValueOrDefault();
            Assert.Equal(JsonValueKind.Object, output.ValueKind);
            Assert.True(output.GetProperty("properties").TryGetProperty("contractVersion", out _));
        });
    }

    [Fact]
    public void ToolOptions_SdkProtocolAndServerPayload_RoundTripWithGeneratedMetadata()
    {
        var options = SonnetDbMcpJson.ToolOptions;
        var typeInfo = Assert.IsAssignableFrom<JsonTypeInfo<CallToolResult>>(
            options.GetTypeInfo(typeof(CallToolResult)));
        var result = SonnetDbMcpResults.Success(
            new McpDatabaseListResult("current", ["current"]),
            ServerJsonContext.Default.McpDatabaseListResult);

        string json = JsonSerializer.Serialize(result, typeInfo);
        var restored = JsonSerializer.Deserialize(json, typeInfo);

        Assert.NotNull(restored);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(restored.Content));
        using var payload = JsonDocument.Parse(text.Text);
        Assert.Equal("1.0", payload.RootElement.GetProperty("contractVersion").GetString());
        Assert.Equal("current", payload.RootElement.GetProperty("currentDatabase").GetString());
        Assert.NotNull(restored.StructuredContent);
        Assert.IsAssignableFrom<JsonTypeInfo<McpDatabaseListResult>>(
            options.GetTypeInfo(typeof(McpDatabaseListResult)));
    }

    [Fact]
    public void ToolOptions_UnregisteredPayload_RejectsMetadataInsteadOfUsingReflection()
    {
        var options = SonnetDbMcpJson.ToolOptions;

        Assert.True(options.IsReadOnly);
        Assert.Null(options.TypeInfoResolver!.GetTypeInfo(typeof(UnregisteredPayload), options));
        Assert.Throws<NotSupportedException>(() => options.GetTypeInfo(typeof(UnregisteredPayload)));
    }

    [Fact]
    public void FacadeTools_AdvertiseTypedKnowledgeAndAnalysisSchemas()
    {
        var options = SonnetDbMcpJson.ToolOptions;
        var services = new ServiceCollection();
        services.AddSingleton<SonnetDbMcpContextAccessor>();
        services.AddSingleton<TsdbRegistry>();
        services.AddSingleton<GrantsStore>();
        services.AddSingleton<SonnetDbMcpSchemaCache>();
        services.AddSingleton<SonnetDbMcpExplainSqlService>();
        services.AddSingleton<DocsSearchService>();
        services.AddSingleton<CopilotRagKnowledgeStore>();
        services.AddSingleton<SkillSearchService>();
        services.AddSingleton<SkillRegistry>();
        services.AddSingleton<AnalysisJobService>();
        services.AddSingleton<SonnetMqStore>(_ => throw new InvalidOperationException("Schema-only fixture."));
        services.AddMcpServer().WithTools<SonnetDbMcpTools>(options);
        using var provider = services.BuildServiceProvider();

        var tools = provider.GetServices<McpServerTool>().ToDictionary(
            static tool => tool.ProtocolTool.Name,
            StringComparer.Ordinal);
        Assert.Contains("search_knowledge_hybrid", tools.Keys);
        Assert.Contains("search_knowledge_keyword", tools.Keys);
        Assert.Contains("search_knowledge_vector", tools.Keys);
        Assert.Contains("publish_analysis_job", tools.Keys);
        Assert.Contains("get_analysis_job", tools.Keys);
        Assert.Contains("cancel_analysis_job", tools.Keys);
        Assert.Contains("get_analysis_result", tools.Keys);
        Assert.Contains("get_analysis_evidence", tools.Keys);
        Assert.Contains("list_analysis_runs", tools.Keys);
        Assert.Contains("list_analysis_jobs", tools.Keys);

        foreach (string name in new[] { "search_knowledge_keyword", "search_knowledge_vector" })
        {
            var output = tools[name].ProtocolTool.OutputSchema!.Value;
            Assert.Equal(JsonValueKind.Object, output.ValueKind);
            Assert.True(output.GetProperty("properties").TryGetProperty("code", out _));
            Assert.True(output.GetProperty("properties").TryGetProperty("traceId", out _));
        }

        var publish = tools["publish_analysis_job"].ProtocolTool;
        Assert.False(publish.Annotations?.ReadOnlyHint);
        Assert.True(publish.Annotations?.IdempotentHint);
        Assert.Contains(
            publish.InputSchema.GetProperty("required").EnumerateArray()
                .Select(static item => item.GetString()),
            item => string.Equals(item, "idempotencyKey", StringComparison.Ordinal));
        Assert.True(publish.OutputSchema!.Value.GetProperty("properties").TryGetProperty("authorizationSnapshotId", out _));
        Assert.True(publish.OutputSchema!.Value.GetProperty("properties").TryGetProperty("traceId", out _));
    }

    [Fact]
    public void StructuredErrors_PreserveTypedCancellationAndUnknownWriteCodes()
    {
        var cancellation = SonnetDbMcpResults.StructuredError(
            SonnetDbMcpErrorCodes.RequestCancelled,
            "已取消。",
            new McpToolErrorResult(SonnetDbMcpErrorCodes.RequestCancelled, "已取消。", true),
            ServerJsonContext.Default.McpToolErrorResult,
            retryable: true);
        Assert.True(cancellation.IsError.GetValueOrDefault());
        Assert.Equal(SonnetDbMcpErrorCodes.RequestCancelled,
            cancellation.StructuredContent!.Value.GetProperty("code").GetString());

        var unknown = SonnetDbMcpResults.StructuredError(
            "write_outcome_unknown",
            "结果未知。",
            new McpToolErrorResult("write_outcome_unknown", "结果未知。", true),
            ServerJsonContext.Default.McpToolErrorResult,
            retryable: true);
        Assert.Equal("write_outcome_unknown", unknown.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.True(unknown.StructuredContent!.Value.GetProperty("retryable").GetBoolean());
    }

    private sealed record UnregisteredPayload(string Value);

    [Theory]
    [InlineData(null, 5)]
    [InlineData(-1, 5)]
    [InlineData(0, 5)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    [InlineData(51, 50)]
    public void NormalizeSearchLimit_LegacyValues_PreservesFallbackAndCap(int? requested, int expected)
    {
        Assert.Equal(expected, SonnetDbMcpTools.NormalizeSearchLimit(requested));
    }
}
