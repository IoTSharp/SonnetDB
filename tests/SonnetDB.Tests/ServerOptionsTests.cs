using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using Xunit;

namespace SonnetDB.Tests;

public sealed class ServerOptionsTests
{
    /// <summary>默认回执上限与原有部署一致，不接受低于活动数或无限扩张的配置。</summary>
    [Fact]
    public void Bind_SqlTransactionMaxRetainedSessionsValidatesRange()
    {
        const string key = "SonnetDBServer:SqlTransactionMaxRetainedSessions";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Equal(8_192, ServerOptionsBinder.Bind(config).SqlTransactionMaxRetainedSessions);
        config[key] = "128";
        Assert.Equal(128, ServerOptionsBinder.Bind(config).SqlTransactionMaxRetainedSessions);
        config[key] = "32768";
        Assert.Equal(32_768, ServerOptionsBinder.Bind(config).SqlTransactionMaxRetainedSessions);
        config[key] = "127";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "0";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "32769";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>实际宿主将显式容量传入单例，增加回执容量不改变活动上限。</summary>
    [Fact]
    public async Task BuildApp_SqlTransactionMaxRetainedSessionsReachesSingleton()
    {
        var root = Directory.CreateTempSubdirectory("sndb-receipt-capacity-");
        try
        {
            await using var host = Program.BuildApp([
                "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
                "--SonnetDBServer:DataRoot", root.FullName,
                "--SonnetDBServer:SqlTransactionMaxRetainedSessions=16384"
            ]);
            var sessions = host.Services.GetRequiredService<SqlTransactionSessions>();
            Assert.Equal(16_384, sessions.MaxRetainedSessions);
            Assert.Same(sessions, host.Services.GetRequiredService<SqlTransactionSessions>());
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget is null && root.Name.StartsWith("sndb-receipt-capacity-", StringComparison.Ordinal)
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(recursive: true);
        }
    }

    /// <summary>未配置时保留原预算，显式秒数必须落在有限范围内。</summary>
    [Fact]
    public void Bind_DatabaseOpenTimeoutValidatesSeconds()
    {
        const string key = "SonnetDBServer:DatabaseOpenTimeoutSeconds";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Null(ServerOptionsBinder.Bind(config).DatabaseOpenTimeoutSeconds);
        config[key] = "1";
        Assert.Equal(1, ServerOptionsBinder.Bind(config).DatabaseOpenTimeoutSeconds);
        config[key] = "14400";
        Assert.Equal(14_400, ServerOptionsBinder.Bind(config).DatabaseOpenTimeoutSeconds);
        config[key] = "0";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "14401";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>通过实际宿主绑定两小时单库期限，自动打开已有库并新建第二个库。</summary>
    [Fact]
    public async Task BuildApp_DatabaseOpenTimeoutReachesRegistry()
    {
        var root = Directory.CreateTempSubdirectory("sndb-open-budget-");
        try
        {
            using (var seed = new TsdbRegistry(root.FullName))
                Assert.True(seed.TryCreate("existing", out _));

            await using var host = Program.BuildApp([
                "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
                "--SonnetDBServer:DataRoot", root.FullName,
                "--SonnetDBServer:DatabaseOpenTimeoutSeconds=7200"
            ]);
            var registry = host.Services.GetRequiredService<TsdbRegistry>();
            Assert.Equal(TimeSpan.FromHours(2), registry.DatabaseOpenTimeout);
            Assert.True(registry.TryGet("existing", out _));
            Assert.True(registry.TryCreate("created", out _));
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget is null && root.Name.StartsWith("sndb-open-budget-", StringComparison.Ordinal)
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(recursive: true);
        }
    }

    /// <summary>保留空间、单作业与共享池三个额度独立，零值保持旧行为，负数在启动时拒绝。</summary>
    [Fact]
    public void Bind_BackgroundCompactionFreeSpace_PreservesIndependentLimits()
    {
        const string prefix = "SonnetDBServer:Kv:";
        const string minimum = prefix + "MinBackgroundCompactionFreeBytes";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Equal(0L, ServerOptionsBinder.Bind(config).Kv.MinBackgroundCompactionFreeBytes);
        config[minimum] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[minimum] = "4294967296";
        config[prefix + "MaxBackgroundCompactionOutputBytes"] = "33554432";
        config[prefix + "MaxSharedBackgroundCompactionOutputBytes"] = "268435456";
        var core = SonnetDbServiceRegistration.CreateKvOptions(ServerOptionsBinder.Bind(config).Kv);
        Assert.Equal(4_294_967_296L, core.MinBackgroundCompactionFreeBytes);
        Assert.Equal(33_554_432L, core.MaxBackgroundCompactionOutputBytes);
        Assert.Equal(268_435_456L, core.MaxSharedBackgroundCompactionOutputBytes);
    }

    /// <summary>时间窗口和跨引擎合并预算默认关闭，拒绝负数，独立保留长整型配置。</summary>
    [Fact]
    public void Bind_BlockWindowsAndSharedOutput_ValidateIndependentLimits()
    {
        const string width = "SonnetDBServer:TimeSeriesBlockWindowWidth";
        const string pool = "SonnetDBServer:Kv:MaxSharedBackgroundCompactionOutputBytes";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var defaults = ServerOptionsBinder.Bind(config);
        Assert.Equal(0, defaults.TimeSeriesBlockWindowWidth);
        Assert.Equal(0, defaults.Kv.MaxSharedBackgroundCompactionOutputBytes);
        config[width] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[width] = "3600000";
        config[pool] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[pool] = "4294967296";
        config["SonnetDBServer:Kv:MaxBackgroundCompactionOutputBytes"] = "536870912";
        var options = ServerOptionsBinder.Bind(config);
        Assert.Equal(3_600_000L, options.TimeSeriesBlockWindowWidth);
        var core = SonnetDbServiceRegistration.CreateKvOptions(options.Kv);
        Assert.Equal(4_294_967_296L, core.MaxSharedBackgroundCompactionOutputBytes);
        Assert.Equal(536_870_912L, core.MaxBackgroundCompactionOutputBytes);
    }

    [Fact]
    public void Bind_MeasurementSchemaPolicy_PreservesLimitsAndNameOverrides()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:MeasurementSchema:Mode"] = "CreateOnly",
            ["SonnetDBServer:MeasurementSchema:MeasurementModes:hot"] = "CreateAndEvolve",
            ["SonnetDBServer:MeasurementSchema:MeasurementModes:cold"] = "Disabled",
            ["SonnetDBServer:MeasurementSchema:MaxMeasurements"] = "24",
            ["SonnetDBServer:MeasurementSchema:MaxColumnsPerMeasurement"] = "12",
            ["SonnetDBServer:MeasurementSchema:MaxNewColumnsPerWrite"] = "4",
        }).Build();

        var policy = ServerOptionsBinder.Bind(configuration).MeasurementSchema.ToPolicy();

        Assert.Equal(MeasurementSchemaMode.CreateOnly, policy.Mode);
        Assert.Equal(MeasurementSchemaMode.CreateAndEvolve, policy.GetMode("hot"));
        Assert.Equal(MeasurementSchemaMode.Disabled, policy.GetMode("cold"));
        Assert.Equal(MeasurementSchemaMode.CreateOnly, policy.GetMode("HOT"));
        Assert.Equal(24, policy.MaxMeasurements);
        Assert.Equal(12, policy.MaxColumnsPerMeasurement);
        Assert.Equal(4, policy.MaxNewColumnsPerWrite);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Bind_EmptyRelayJournalPath_PreservesDefault(string? path)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Copilot:ServerRelayJournalPath"] = path,
        }).Build();
        Assert.Null(ServerOptionsBinder.Bind(configuration).Copilot.ServerRelayJournalPath);
    }

    [Fact]
    public void Bind_AbsoluteRelayJournalPath_PreservesSharedJournalConfiguration()
    {
        string path = Path.Combine(Path.GetTempPath(), "relay-shared", "journal.json");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Copilot:ServerRelayJournalPath"] = path,
        }).Build();
        Assert.Equal(Path.GetFullPath(path), ServerOptionsBinder.Bind(configuration).Copilot.ServerRelayJournalPath);
    }

    /// <summary>验证对象卷根目录绑定后固定为绝对路径，并保留空值的默认语义。</summary>
    [Fact]
    public void Bind_ObjectStorageRootDirectory_NormalizesConfiguredVolumeRoot()
    {
        string configuredPath = Path.Combine("relative-object-volume", Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:ObjectStorage:RootDirectory"] = configuredPath,
        }).Build();

        ServerOptions options = ServerOptionsBinder.Bind(configuration);

        Assert.Equal(Path.GetFullPath(configuredPath), options.ObjectStorage.RootDirectory);
        Assert.Null(ServerOptionsBinder.Bind(
            new ConfigurationBuilder().Build()).ObjectStorage.RootDirectory);
    }

    [Fact]
    public void Bind_RelativeRelayJournalPath_RejectsAmbiguousInstancePaths()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Copilot:ServerRelayJournalPath"] = "shared/journal.json",
        }).Build();
        Assert.Contains("绝对文件路径", Assert.Throws<InvalidOperationException>(() =>
            ServerOptionsBinder.Bind(configuration)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", 1, 1, 1)]
    [InlineData("999999999", 100000, 134217728, 120000)]
    [InlineData("256", 256, 256, 256)]
    public void Bind_DeferredTriggerBudgets_AreBounded(string requested, int count, long bytes, int timeout)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:SqlExecution:MaxDeferredTriggerInvocations"] = requested,
            ["SonnetDBServer:SqlExecution:MaxDeferredTriggerBytes"] = requested,
            ["SonnetDBServer:SqlExecution:TransactionCommitTimeoutMilliseconds"] = requested,
        }).Build();
        var options = ServerOptionsBinder.Bind(configuration).SqlExecution;
        Assert.Equal(count, options.MaxDeferredTriggerInvocations);
        Assert.Equal(bytes, options.MaxDeferredTriggerBytes);
        Assert.Equal(timeout, options.TransactionCommitTimeoutMilliseconds);
    }

    [Theory]
    [InlineData("0", 1L)]
    [InlineData("1024", 1024L)]
    [InlineData("9223372036854775807", 1024L * 1024 * 1024)]
    public void Bind_WithPreviewByteBudget_ClampsToSupportedRange(string requested, long expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:SqlExecution:MaxPreviewBytes"] = requested,
        }).Build();

        Assert.Equal(expected, ServerOptionsBinder.Bind(configuration).SqlExecution.MaxPreviewBytes);
    }

    [Fact]
    public void Defaults_UseProductionObservabilitySettings()
    {
        var options = new ServerOptions();

        var slowQuery = options.Observability.SlowQueryLog;
        Assert.True(slowQuery.Enabled);
        Assert.Equal(10_000, slowQuery.ThresholdMs);
        Assert.Equal(30_000, slowQuery.WarningThresholdMs);
        Assert.Equal(60_000, slowQuery.CriticalThresholdMs);
        Assert.Equal(256, slowQuery.Capacity);
        Assert.Equal(1024, slowQuery.AggregateCapacity);
        Assert.False(options.Observability.DiagnosticDump.Enabled);
        Assert.Equal(4, options.SqlHttpAdmission.PermitLimit);
        Assert.Equal(8, options.SqlHttpAdmission.QueueLimit);
        Assert.Equal(30_000, options.SqlHttpAdmission.QueueTimeoutMilliseconds);
        Assert.Equal(SqlMemoryOptions.Default.QueryLimitBytes, options.SqlExecution.QueryLimitBytes);
        Assert.Equal(16L * 1024 * 1024, options.SqlExecution.MaxPreviewBytes);
        Assert.Equal(SqlMemoryOptions.Default.GlobalLimitBytes, options.SqlExecution.GlobalLimitBytes);
        Assert.Equal(SqlMemoryOptions.Default.MaxParallelWorkers, options.SqlExecution.MaxParallelWorkers);
        Assert.Equal(SqlMemoryOptions.Default.ParallelismMinRows, options.SqlExecution.ParallelismMinRows);
        Assert.Equal(
            SqlMemoryOptions.Default.ParallelWorkerMemoryBytes,
            options.SqlExecution.ParallelWorkerMemoryBytes);
        Assert.Equal(1, options.RelationalTableWarmupConcurrency);
        Assert.Equal(256L * 1024 * 1024, options.Kv.MaxWalBytes);
        Assert.Equal(100_000, options.Kv.MaxOverlayEntries);
        Assert.Equal(100_000, options.Kv.MaxSnapshotOverlayEntries);
        Assert.Equal(256L * 1024 * 1024, options.Kv.IndexRebuildMaxWalBytes);
        Assert.Equal(100_000, options.Kv.IndexRebuildMaxOverlayEntries);
        Assert.Equal(1024, options.Mqtt.Sparkplug.RebirthQueueCapacity);
        Assert.Equal(5_000, options.Mqtt.Sparkplug.RebirthPublishTimeoutMilliseconds);
        Assert.False(options.SemanticSearch.Enabled);
        Assert.Equal("auto", options.SemanticSearch.Backend);
        Assert.Equal(768, options.SemanticSearch.Dimensions);
        Assert.Equal("input_ids", options.SemanticSearch.TextInputName);
        Assert.Equal("pooler_output", options.SemanticSearch.TextOutputName);
        Assert.Equal("pixel_values", options.SemanticSearch.VisionInputName);
        Assert.Equal("pooler_output", options.SemanticSearch.VisionOutputName);
        Assert.False(options.Modbus.Enabled);
        Assert.Equal(250, options.Modbus.DiscoveryIntervalMilliseconds);
        Assert.Equal(1_000, options.Modbus.ReconnectBaseDelayMilliseconds);
        Assert.Equal(30_000, options.Modbus.MaxReconnectDelayMilliseconds);
    }

    /// <summary>验证 Sparkplug Rebirth 容量和单请求 deadline 可配置，并始终收敛到明确边界。</summary>
    [Fact]
    public void Bind_WithSparkplugRebirthLimits_AppliesAndBoundsConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthQueueCapacity"] = "64",
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthPublishTimeoutMilliseconds"] = "250",
            })
            .Build();
        Assert.Equal(64, ServerOptionsBinder.Bind(configured).Mqtt.Sparkplug.RebirthQueueCapacity);
        Assert.Equal(250, ServerOptionsBinder.Bind(configured).Mqtt.Sparkplug.RebirthPublishTimeoutMilliseconds);

        var tooLow = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthQueueCapacity"] = "0",
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthPublishTimeoutMilliseconds"] = "0",
            })
            .Build();
        var tooHigh = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthQueueCapacity"] = int.MaxValue.ToString(),
                ["SonnetDBServer:Mqtt:Sparkplug:RebirthPublishTimeoutMilliseconds"] = int.MaxValue.ToString(),
            })
            .Build();

        Assert.Equal(1, ServerOptionsBinder.Bind(tooLow).Mqtt.Sparkplug.RebirthQueueCapacity);
        Assert.Equal(65_536, ServerOptionsBinder.Bind(tooHigh).Mqtt.Sparkplug.RebirthQueueCapacity);
        Assert.Equal(100, ServerOptionsBinder.Bind(tooLow).Mqtt.Sparkplug.RebirthPublishTimeoutMilliseconds);
        Assert.Equal(60_000, ServerOptionsBinder.Bind(tooHigh).Mqtt.Sparkplug.RebirthPublishTimeoutMilliseconds);
    }

    [Fact]
    public void Bind_WithModbusRuntimeValues_AppliesAndBoundsConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Modbus:Enabled"] = "true",
                ["SonnetDBServer:Modbus:DiscoveryIntervalMilliseconds"] = "1",
                ["SonnetDBServer:Modbus:RetryBaseDelayMilliseconds"] = "50",
                ["SonnetDBServer:Modbus:MaxRetryDelayMilliseconds"] = "10",
                ["SonnetDBServer:Modbus:ReconnectBaseDelayMilliseconds"] = "100",
                ["SonnetDBServer:Modbus:MaxReconnectDelayMilliseconds"] = "10",
            })
            .Build();

        ModbusRuntimeOptions options = ServerOptionsBinder.Bind(configuration).Modbus;

        Assert.True(options.Enabled);
        Assert.Equal(10, options.DiscoveryIntervalMilliseconds);
        Assert.Equal(50, options.RetryBaseDelayMilliseconds);
        Assert.Equal(50, options.MaxRetryDelayMilliseconds);
        Assert.Equal(100, options.ReconnectBaseDelayMilliseconds);
        Assert.Equal(100, options.MaxReconnectDelayMilliseconds);
    }

    [Fact]
    public void Bind_WithSemanticSearchValues_AppliesAndBoundsConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SemanticSearch:Enabled"] = "true",
                ["SonnetDBServer:SemanticSearch:Backend"] = "usearch",
                ["SonnetDBServer:SemanticSearch:Dimensions"] = "768",
                ["SonnetDBServer:SemanticSearch:DefaultTopK"] = "5000",
                ["SonnetDBServer:SemanticSearch:MaxTopK"] = "12",
            })
            .Build();

        var options = ServerOptionsBinder.Bind(configuration).SemanticSearch;

        Assert.True(options.Enabled);
        Assert.Equal("usearch", options.Backend);
        Assert.Equal(768, options.Dimensions);
        Assert.Equal(12, options.MaxTopK);
        Assert.Equal(12, options.DefaultTopK);
    }

    [Fact]
    public void Bind_WithDiagnosticDumpEnabled_AppliesExplicitOptIn()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Observability:DiagnosticDump:Enabled"] = "true",
            })
            .Build();

        var options = ServerOptionsBinder.Bind(configuration);

        Assert.True(options.Observability.DiagnosticDump.Enabled);
    }

    [Fact]
    public void Bind_WithLegacySlowQueryKeys_AppliesCompatibilityValues()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SlowQueryEnabled"] = "false",
                ["SonnetDBServer:SlowQueryThresholdMs"] = "25",
                ["SonnetDBServer:SlowQueryWarningThresholdMs"] = "50",
                ["SonnetDBServer:SlowQueryCriticalThresholdMs"] = "75",
            })
            .Build();

        var options = ServerOptionsBinder.Bind(configuration).Observability.SlowQueryLog;

        Assert.False(options.Enabled);
        Assert.Equal(25, options.ThresholdMs);
        Assert.Equal(50, options.WarningThresholdMs);
        Assert.Equal(75, options.CriticalThresholdMs);
    }

    [Fact]
    public void Bind_WithNestedAndLegacySlowQueryKeys_PrefersNestedValues()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SlowQueryThresholdMs"] = "25",
                ["SonnetDBServer:Observability:SlowQueryLog:ThresholdMs"] = "125",
            })
            .Build();

        var options = ServerOptionsBinder.Bind(configuration).Observability.SlowQueryLog;

        Assert.Equal(125, options.ThresholdMs);
    }

    [Fact]
    public void Bind_WithSlowQueryCapacities_AppliesAndBoundsConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Observability:SlowQueryLog:Capacity"] = "1",
                ["SonnetDBServer:Observability:SlowQueryLog:AggregateCapacity"] = "20000",
            })
            .Build();

        var options = ServerOptionsBinder.Bind(configuration).Observability.SlowQueryLog;

        Assert.Equal(16, options.Capacity);
        Assert.Equal(16_384, options.AggregateCapacity);
    }

    [Fact]
    public void Bind_WithSqlHttpAdmissionValues_AppliesAndBoundsConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlHttpAdmission:PermitLimit"] = "2",
                ["SonnetDBServer:SqlHttpAdmission:QueueLimit"] = "12",
                ["SonnetDBServer:SqlHttpAdmission:QueueTimeoutMilliseconds"] = "1234",
            })
            .Build();

        var configuredOptions = ServerOptionsBinder.Bind(configured).SqlHttpAdmission;

        Assert.Equal(2, configuredOptions.PermitLimit);
        Assert.Equal(12, configuredOptions.QueueLimit);
        Assert.Equal(1234, configuredOptions.QueueTimeoutMilliseconds);

        var outOfRange = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlHttpAdmission:PermitLimit"] = "0",
                ["SonnetDBServer:SqlHttpAdmission:QueueLimit"] = "5000",
                ["SonnetDBServer:SqlHttpAdmission:QueueTimeoutMilliseconds"] = "500000",
            })
            .Build();

        var boundedOptions = ServerOptionsBinder.Bind(outOfRange).SqlHttpAdmission;

        Assert.Equal(1, boundedOptions.PermitLimit);
        Assert.Equal(4096, boundedOptions.QueueLimit);
        Assert.Equal(300_000, boundedOptions.QueueTimeoutMilliseconds);
    }

    /// <summary>验证每数据库 SQL 内部资源配置可绑定，并按处理器数量限制内部 worker。</summary>
    [Fact]
    public void Bind_WithSqlExecutionValues_AppliesConfiguration()
    {
        int configuredWorkers = Math.Min(2, Math.Clamp(Environment.ProcessorCount, 1, 64));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlExecution:QueryLimitBytes"] = "8388608",
                ["SonnetDBServer:SqlExecution:GlobalLimitBytes"] = "67108864",
                ["SonnetDBServer:SqlExecution:MaxParallelWorkers"] = "2",
                ["SonnetDBServer:SqlExecution:ParallelismMinRows"] = "512",
                ["SonnetDBServer:SqlExecution:ParallelWorkerMemoryBytes"] = "131072",
            })
            .Build();

        SqlExecutionResourceOptions options = ServerOptionsBinder.Bind(configuration).SqlExecution;

        Assert.Equal(8L * 1024 * 1024, options.QueryLimitBytes);
        Assert.Equal(64L * 1024 * 1024, options.GlobalLimitBytes);
        Assert.Equal(configuredWorkers, options.MaxParallelWorkers);
        Assert.Equal(512, options.ParallelismMinRows);
        Assert.Equal(128L * 1024, options.ParallelWorkerMemoryBytes);
    }

    /// <summary>验证查询、全局和 worker 预算的交叉约束不会允许总预留超过全局预算。</summary>
    [Fact]
    public void Bind_WithSqlExecutionExtremes_EnforcesCoupledBounds()
    {
        int workerLimit = Math.Clamp(Environment.ProcessorCount, 1, 64);
        var coupled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlExecution:QueryLimitBytes"] = "8388608",
                ["SonnetDBServer:SqlExecution:GlobalLimitBytes"] = "1",
                ["SonnetDBServer:SqlExecution:MaxParallelWorkers"] = int.MaxValue.ToString(),
                ["SonnetDBServer:SqlExecution:ParallelismMinRows"] = "0",
                ["SonnetDBServer:SqlExecution:ParallelWorkerMemoryBytes"] = long.MaxValue.ToString(),
            })
            .Build();

        SqlExecutionResourceOptions coupledOptions = ServerOptionsBinder.Bind(coupled).SqlExecution;

        Assert.Equal(8L * 1024 * 1024, coupledOptions.QueryLimitBytes);
        Assert.Equal(coupledOptions.QueryLimitBytes, coupledOptions.GlobalLimitBytes);
        Assert.Equal(workerLimit, coupledOptions.MaxParallelWorkers);
        Assert.Equal(1, coupledOptions.ParallelismMinRows);
        Assert.Equal(
            Math.Min(64L * 1024 * 1024, coupledOptions.GlobalLimitBytes / workerLimit),
            coupledOptions.ParallelWorkerMemoryBytes);
        Assert.True(
            coupledOptions.ParallelWorkerMemoryBytes * coupledOptions.MaxParallelWorkers
            <= coupledOptions.GlobalLimitBytes);

        var maximums = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlExecution:QueryLimitBytes"] = long.MaxValue.ToString(),
                ["SonnetDBServer:SqlExecution:GlobalLimitBytes"] = long.MaxValue.ToString(),
                ["SonnetDBServer:SqlExecution:ParallelismMinRows"] = long.MaxValue.ToString(),
            })
            .Build();
        SqlExecutionResourceOptions maximumOptions = ServerOptionsBinder.Bind(maximums).SqlExecution;

        Assert.Equal(16L * 1024 * 1024 * 1024, maximumOptions.QueryLimitBytes);
        Assert.Equal(64L * 1024 * 1024 * 1024, maximumOptions.GlobalLimitBytes);
        Assert.Equal(1_000_000_000, maximumOptions.ParallelismMinRows);
    }

    /// <summary>验证 worker 总预留同时受单查询预算约束，避免配置有效但运行时始终回退串行。</summary>
    [Fact]
    public void Bind_WithWorkerMemoryAbovePerQueryShare_ClampsToQueryBudget()
    {
        int workerLimit = Math.Clamp(Environment.ProcessorCount, 1, 64);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:SqlExecution:QueryLimitBytes"] = (1024L * 1024).ToString(),
                ["SonnetDBServer:SqlExecution:GlobalLimitBytes"] = (4L * 1024 * 1024 * 1024).ToString(),
                ["SonnetDBServer:SqlExecution:MaxParallelWorkers"] = int.MaxValue.ToString(),
                ["SonnetDBServer:SqlExecution:ParallelWorkerMemoryBytes"] = long.MaxValue.ToString(),
            })
            .Build();

        SqlExecutionResourceOptions options = ServerOptionsBinder.Bind(configuration).SqlExecution;
        long expectedWorkerBytes = Math.Min(
            64L * 1024 * 1024,
            Math.Min(
                options.QueryLimitBytes / options.MaxParallelWorkers,
                options.GlobalLimitBytes / options.MaxParallelWorkers));

        Assert.Equal(workerLimit, options.MaxParallelWorkers);
        Assert.Equal(expectedWorkerBytes, options.ParallelWorkerMemoryBytes);
        Assert.True(
            options.ParallelWorkerMemoryBytes * options.MaxParallelWorkers
            <= options.QueryLimitBytes);
        Assert.True(
            options.ParallelWorkerMemoryBytes * options.MaxParallelWorkers
            <= options.GlobalLimitBytes);
    }

    /// <summary>验证服务注册层把五个可绑定字段完整复制到 Core 的不可变资源选项。</summary>
    [Fact]
    public void ServiceRegistration_MapsSqlExecutionOptionsToCore()
    {
        var server = new SqlExecutionResourceOptions
        {
            QueryLimitBytes = 11,
            GlobalLimitBytes = 22,
            MaxParallelWorkers = 3,
            ParallelismMinRows = 44,
            ParallelWorkerMemoryBytes = 55,
        };

        SqlMemoryOptions core = SonnetDbServiceRegistration.CreateSqlMemoryOptions(server);

        Assert.Equal(server.QueryLimitBytes, core.QueryLimitBytes);
        Assert.Equal(server.GlobalLimitBytes, core.GlobalLimitBytes);
        Assert.Equal(server.MaxParallelWorkers, core.MaxParallelWorkers);
        Assert.Equal(server.ParallelismMinRows, core.ParallelismMinRows);
        Assert.Equal(server.ParallelWorkerMemoryBytes, core.ParallelWorkerMemoryBytes);
    }

    /// <summary>验证索引重建预算可由部署配置覆盖，并始终限制在明确的安全范围内。</summary>
    [Fact]
    public void Bind_WithKvIndexRebuildBudget_AppliesAndBoundsConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Kv:IndexRebuildMaxWalBytes"] = "3221225472",
                ["SonnetDBServer:Kv:IndexRebuildMaxOverlayEntries"] = "4000000",
            })
            .Build();

        var configuredOptions = ServerOptionsBinder.Bind(configured).Kv;

        Assert.Equal(3L * 1024 * 1024 * 1024, configuredOptions.IndexRebuildMaxWalBytes);
        Assert.Equal(4_000_000, configuredOptions.IndexRebuildMaxOverlayEntries);

        var outOfRange = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Kv:IndexRebuildMaxWalBytes"] = long.MaxValue.ToString(),
                ["SonnetDBServer:Kv:IndexRebuildMaxOverlayEntries"] = "0",
            })
            .Build();

        var boundedOptions = ServerOptionsBinder.Bind(outOfRange).Kv;

        Assert.Equal(64L * 1024 * 1024 * 1024, boundedOptions.IndexRebuildMaxWalBytes);
        Assert.Equal(1, boundedOptions.IndexRebuildMaxOverlayEntries);
    }

    /// <summary>验证普通 KV 检查点预算可由部署配置覆盖，并保持有界。</summary>
    [Fact]
    public void Bind_WithKvBudget_AppliesAndBoundsConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Kv:MaxWalBytes"] = "3221225472",
                ["SonnetDBServer:Kv:MaxOverlayEntries"] = "4000000",
            })
            .Build();

        var configuredOptions = ServerOptionsBinder.Bind(configured).Kv;

        Assert.Equal(3L * 1024 * 1024 * 1024, configuredOptions.MaxWalBytes);
        Assert.Equal(4_000_000, configuredOptions.MaxOverlayEntries);

        var outOfRange = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Kv:MaxWalBytes"] = long.MaxValue.ToString(),
                ["SonnetDBServer:Kv:MaxOverlayEntries"] = "0",
            })
            .Build();

        var boundedOptions = ServerOptionsBinder.Bind(outOfRange).Kv;

        Assert.Equal(64L * 1024 * 1024 * 1024, boundedOptions.MaxWalBytes);
        Assert.Equal(1, boundedOptions.MaxOverlayEntries);
    }

    /// <summary>验证读快照预算独立于写入预算，并拒绝配置取消读侧上限。</summary>
    [Fact]
    public void Bind_WithKvSnapshotBudget_AppliesIndependentBoundedConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:Kv:MaxOverlayEntries"] = "50000000",
                ["SonnetDBServer:Kv:MaxSnapshotOverlayEntries"] = "1000000",
            })
            .Build();
        var configuredOptions = ServerOptionsBinder.Bind(configured).Kv;
        Assert.Equal(50_000_000, configuredOptions.MaxOverlayEntries);
        Assert.Equal(1_000_000, configuredOptions.MaxSnapshotOverlayEntries);

        var minimum = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Kv:MaxSnapshotOverlayEntries"] = "0",
        }).Build();
        var maximum = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Kv:MaxSnapshotOverlayEntries"] = int.MaxValue.ToString(),
        }).Build();
        Assert.Equal(1, ServerOptionsBinder.Bind(minimum).Kv.MaxSnapshotOverlayEntries);
        Assert.Equal(50_000_000, ServerOptionsBinder.Bind(maximum).Kv.MaxSnapshotOverlayEntries);
    }

    /// <summary>前台 SST 在途字节预算默认关闭，保留长整型精度，拒绝负数。</summary>
    [Fact]
    public void Bind_InFlightSstReadBytes_ValidatesBeforeOpeningDatabase()
    {
        const string key = "SonnetDBServer:Kv:MaxInFlightSstReadBytes";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Equal(0, ServerOptionsBinder.Bind(config).Kv.MaxInFlightSstReadBytes);
        config[key] = "4294967296";
        var bound = ServerOptionsBinder.Bind(config).Kv;
        Assert.Equal(4_294_967_296L, SonnetDbServiceRegistration.CreateKvOptions(bound).MaxInFlightSstReadBytes);
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>后台合并预算与前台冷读额度独立，使用长整型，拒绝负值。</summary>
    [Fact]
    public void Bind_BackgroundCompactionOutputBytes_ValidatesAndKeepsReadBudgetSeparate()
    {
        const string key = "SonnetDBServer:Kv:MaxBackgroundCompactionOutputBytes";
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Equal(0, ServerOptionsBinder.Bind(config).Kv.MaxBackgroundCompactionOutputBytes);
        config[key] = "1";
        Assert.Equal(1, SonnetDbServiceRegistration.CreateKvOptions(ServerOptionsBinder.Bind(config).Kv).MaxBackgroundCompactionOutputBytes);
        config[key] = "9223372036854775807";
        config["SonnetDBServer:Kv:MaxInFlightSstReadBytes"] = "4194304";
        var core = SonnetDbServiceRegistration.CreateKvOptions(ServerOptionsBinder.Bind(config).Kv);
        Assert.Equal(long.MaxValue, core.MaxBackgroundCompactionOutputBytes);
        Assert.Equal(4_194_304, core.MaxInFlightSstReadBytes);
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>验证配置注册保持 Core 的读写预算独立，避免新增配置只绑定而未生效。</summary>
    [Fact]
    public void ServiceRegistration_MapsIndependentKvBudgetsToCore()
    {
        var server = new KvStorageOptions
        {
            MaxWalBytes = 1_048_576,
            MaxOverlayEntries = 50_000_000,
            MaxSnapshotOverlayEntries = 1_000_000,
            MaxConcurrentStateReads = 32,
            MaxInFlightSstReadBytes = 64L * 1024 * 1024,
            MaxQueuedStateReads = 128,
            StateReadWaitTimeoutMilliseconds = 2000,
            IndexRebuildMaxWalBytes = 3_221_225_472,
            IndexRebuildMaxOverlayEntries = 4_000_000,
        };
        var core = SonnetDbServiceRegistration.CreateKvOptions(server);
        Assert.Equal(server.MaxWalBytes, core.MaxWalBytes);
        Assert.Equal(server.MaxOverlayEntries, core.MaxOverlayEntries);
        Assert.Equal(server.MaxSnapshotOverlayEntries, core.MaxSnapshotOverlayEntries);
        Assert.Equal(server.MaxConcurrentStateReads, core.MaxConcurrentStateReads);
        Assert.Equal(server.MaxInFlightSstReadBytes, core.MaxInFlightSstReadBytes);
        Assert.Equal(server.MaxQueuedStateReads, core.MaxQueuedStateReads);
        Assert.Equal(server.StateReadWaitTimeoutMilliseconds, core.StateReadWaitTimeoutMilliseconds);
        Assert.Equal(server.IndexRebuildMaxWalBytes, core.IndexRebuildMaxWalBytes);
        Assert.Equal(server.IndexRebuildMaxOverlayEntries, core.IndexRebuildMaxOverlayEntries);
    }

    /// <summary>验证物理读取配置接线，并收敛非法配置到有限容量和等待期限。</summary>
    [Theory]
    [InlineData(32, 128, 2000, 32, 128, 2000)]
    [InlineData(0, -1, -1, 1, 0, 1)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue, 256, 4096, 120000)]
    public void Bind_WithPhysicalReadBudget_AppliesFiniteBounds(
        int concurrency, int queue, int timeout, int expectedConcurrency, int expectedQueue, int expectedTimeout)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SonnetDBServer:Kv:MaxConcurrentStateReads"] = concurrency.ToString(),
            ["SonnetDBServer:Kv:MaxQueuedStateReads"] = queue.ToString(),
            ["SonnetDBServer:Kv:StateReadWaitTimeoutMilliseconds"] = timeout.ToString(),
        }).Build();
        var options = ServerOptionsBinder.Bind(configuration).Kv;
        Assert.Equal(expectedConcurrency, options.MaxConcurrentStateReads);
        Assert.Equal(expectedQueue, options.MaxQueuedStateReads);
        Assert.Equal(expectedTimeout, options.StateReadWaitTimeoutMilliseconds);
    }

    /// <summary>验证关系表启动预热并发可配置，并限制在明确的资源边界内。</summary>
    [Fact]
    public void Bind_WithRelationalTableWarmupConcurrency_AppliesAndBoundsConfiguration()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:RelationalTableWarmupConcurrency"] = "8",
            })
            .Build();
        Assert.Equal(8, ServerOptionsBinder.Bind(configured).RelationalTableWarmupConcurrency);

        var tooLow = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:RelationalTableWarmupConcurrency"] = "0",
            })
            .Build();
        var tooHigh = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SonnetDBServer:RelationalTableWarmupConcurrency"] = "64",
            })
            .Build();

        Assert.Equal(1, ServerOptionsBinder.Bind(tooLow).RelationalTableWarmupConcurrency);
        Assert.Equal(16, ServerOptionsBinder.Bind(tooHigh).RelationalTableWarmupConcurrency);
    }
}
