using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SonnetDB;
using SonnetDB.Auth;
using SonnetDB.Coap;
using SonnetDB.Configuration;
using SonnetDB.Copilot;
using SonnetDB.Diagnostics;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Json;
using SonnetDB.Kv;
using SonnetDB.LineProtocolUdp;
using SonnetDB.Mcp;
using SonnetDB.Modbus;
using SonnetDB.Mqtt;
using SonnetDB.SemanticSearch;
using SonnetDB.Server.Graphs;
using SonnetMQ;

namespace SonnetDB.Hosting;

/// <summary>
/// 注册 SonnetDB Server 的应用服务、后台任务与协议接入组件。
/// </summary>
internal static class SonnetDbServiceRegistration
{
    private static readonly Action<ILogger, Exception?> _mqOpening =
        LoggerMessage.Define(LogLevel.Information, new EventId(5910, "SonnetMqOpenStarted"), "SonnetMQ 实例恢复开始。");

    private static readonly Action<ILogger, long, long, long, long, long, long, Exception?> _mqOpened =
        LoggerMessage.Define<long, long, long, long, long, long>(LogLevel.Information, new EventId(5911, "SonnetMqOpenCompleted"),
            "SonnetMQ 实例恢复完成，重放 {SegmentCount} 个目录段，段文件合计 {SegmentBytes} 字节，耗时 {ElapsedMilliseconds} ms。" +
            "封口段摘要命中 {RecoveryCacheHits}，未命中 {RecoveryCacheMisses}，新建 {RecoveryCacheWrites}。");

    /// <summary>
    /// 按服务器配置注册运行期所需的服务集合。
    /// </summary>
    /// <param name="builder">Web 应用构建器。</param>
    /// <param name="serverOptions">启动期已绑定的服务器配置。</param>
    public static void Configure(WebApplicationBuilder builder, ServerOptions serverOptions)
    {
        OpenTelemetryBootstrap.Configure(builder, serverOptions);
        builder.Services.Configure<FormOptions>(form =>
            form.MultipartBodyLengthLimit = serverOptions.Backup.MaxTransferBytes);

        builder.Services.Configure<JsonOptions>(o =>
        {
            o.SerializerOptions.Converters.Add(new GeoJsonConverter());
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonContext.Default);
        });

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ServerMetrics>();
        builder.Services.AddSingleton<ServerRuntimeMetrics>();
        builder.Services.AddSingleton<ModelProbeService>();
        builder.Services.AddHostedService(static services => services.GetRequiredService<ModelProbeService>());
        builder.Services.AddSingleton<EventBroadcaster>();
        builder.Services.AddSingleton<SqlHttpRequestAdmission>();
        builder.Services.AddHostedService<SqlHttpAdmissionShutdownHook>();
        builder.Services.AddSingleton<SqlConnectionSessions>();
        int retainedSessions = serverOptions.SqlTransactionMaxRetainedSessions;
        builder.Services.AddSingleton(sp => new SqlTransactionSessions(
            sp.GetRequiredService<ILogger<SqlTransactionSessions>>(), retainedSessions));
        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Observability.SlowQueryLog;
            return new SlowQueryRing(
                Math.Clamp(options.Capacity, 16, 4096),
                Math.Clamp(options.AggregateCapacity, 16, 16_384));
        });
        builder.Services.AddSingleton<SlowQueryDiagnostics>();
        builder.Services.AddSingleton<DiagnosticDumpService>();
        builder.Services.AddSingleton<SystemAboutService>();
        builder.Services.AddSingleton<AnalysisJobService>();
        builder.Services.AddSingleton<IAnalysisJobRunner, NotSupportedAnalysisJobRunner>();
        builder.Services.AddSingleton<AnalysisJobDispatcher>();
        builder.Services.AddHostedService<AnalysisJobWorker>();
        builder.Services.AddSingleton<SonnetDbMcpContextAccessor>();
        builder.Services.AddSingleton<SonnetDbMcpSchemaCache>();
        builder.Services.AddSingleton<SonnetDbMcpExplainSqlService>();
        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            var kvOptions = CreateKvOptions(options.Kv);
            SqlMemoryOptions sqlMemoryOptions = CreateSqlMemoryOptions(options.SqlExecution);
            var openLogger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TsdbRegistry>>();
            var registry = new TsdbRegistry(
                options.DataRoot,
                sp.GetRequiredService<EventBroadcaster>(),
                kvOptions,
                sqlMemoryOptions,
                options.MeasurementSchema.ToPolicy(),
                options.ObjectStorage.RootDirectory)
            {
                RuntimeMetrics = sp.GetRequiredService<ServerRuntimeMetrics>(),
                OpenStage = (stage, elapsedMs, segments, reused) =>
                    Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(openLogger,
                        "Database open stage={Stage} elapsedMs={ElapsedMs} segments={Segments} reused={Reused}",
                        stage, elapsedMs, segments, reused),
                ReceiptClock = sp.GetRequiredService<TimeProvider>(),
                DatabaseOpenTimeout = options.DatabaseOpenTimeoutSeconds is int seconds
                    ? TimeSpan.FromSeconds(seconds)
                    : null,
                SegmentOptions = new() { BlockWindowWidth = options.TimeSeriesBlockWindowWidth },
                ReceiptPolicy = new MeasurementReceiptPolicy
                {
                    MaxBytes = options.MaxMeasurementReceiptBytes,
                    MaxLiveBatches = options.MaxMeasurementReceiptBatches,
                    MaxScanEntries = options.MeasurementReceiptMaxScanEntries,
                },
            };
            if (!string.IsNullOrWhiteSpace(options.MountedDatabasePath))
                registry.MountExisting(options.MountedDatabaseName ?? "embedded", options.MountedDatabasePath);
            else if (options.AutoLoadExistingDatabases)
                registry.LoadExisting();
            return registry;
        });

        // 备份任务定义与调度器必须在 Registry 创建后注册，确保任务只访问已完成恢复的数据库实例。
        builder.Services.AddSingleton(sp => new BackupTaskStore(
            sp.GetRequiredService<IOptions<ServerOptions>>().Value.DataRoot));
        builder.Services.AddSingleton<BackupSchedulerService>();
        builder.Services.AddSingleton<BackupRestoreService>();

        // 在 Kestrel 和 Frame 服务接入流量前完成关系表冷开，避免首个业务查询触发全局锁排队。
        builder.Services.AddSingleton<RelationalTableWarmupState>();
        builder.Services.AddHostedService<RelationalTableWarmupService>();

        // PR #34c：周期性指标快照后台服务。
        builder.Services.AddHostedService<MetricsTickService>();

        // PR #34a：用户 / 权限 / 控制面存储全局只实例。文件位于 <DataRoot>/.system/。
        builder.Services.AddSingleton(sp =>
        {
            var systemDirectory = GetSystemDirectory(sp);
            var mqOptions = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            ArgumentOutOfRangeException.ThrowIfNegative(mqOptions.MqMaxDeliveryAttempts);
            ArgumentOutOfRangeException.ThrowIfNegative(mqOptions.MqMessageIdDeduplicationWindow);
            var logger = sp.GetRequiredService<ILogger<SonnetMqStore>>();
            var stopping = sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            _mqOpening(logger, null);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var store = SonnetMqStore.Open(new SonnetMqOptions
            {
                Path = Path.Combine(systemDirectory, "mq"),
                RecoveryCacheRoot = Environment.GetEnvironmentVariable("SONNETDB_RECOVERY_CACHE_ROOT"),
                FlushOnPublish = true,
                SyncOnPublish = mqOptions.MqSyncOnPublish,
                MessageIdDeduplicationWindow = mqOptions.MqMessageIdDeduplicationWindow,
                MaxDeliveryAttempts = mqOptions.MqMaxDeliveryAttempts,
            }, stopping);
            try
            {
                _mqOpened(logger, store.ReplayedSegments, store.ReplaySegmentBytes, elapsed.ElapsedMilliseconds,
                    store.RecoveryCacheHits, store.RecoveryCacheMisses, store.RecoveryCacheWrites, null);
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        });
        builder.Services.AddSingleton(sp => new UserStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton(sp => new GrantsStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton(sp => new InstallationStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton<IModbusWriteAuditStore>(sp =>
            new FileModbusWriteAuditStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton<IModbusEndpointWriteStore>(sp =>
            new FileModbusEndpointWriteStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton<IGraphMaintenanceAuditStore>(sp =>
            new FileGraphMaintenanceAuditStore(GetSystemDirectory(sp)));
        builder.Services.AddSingleton(sp => new GraphMaintenanceApprovalService(
            sp.GetRequiredService<IGraphMaintenanceAuditStore>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp =>
        {
            var systemDirectory = GetSystemDirectory(sp);
            var store = new AiConfigStore(systemDirectory);
            // 仅 Cloud 模式允许持久化 Token 同步到 Copilot；内部模式只使用 appsettings 中的 Tomur 配置。
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            AiCopilotBridge.Apply(store.Get(), options.Copilot);
            return store;
        });
        builder.Services.AddSingleton<CopilotReadiness>();
        builder.Services.AddSingleton<CopilotInFlightTracker>();
        builder.Services.AddSingleton<IProviderEgressAuditSink, InMemoryProviderEgressAuditSink>();
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient("copilot-rag-embedding")
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHealthChecks()
            .AddCheck<RelationalTableWarmupHealthCheck>(
                "relational_table_warmup",
                failureStatus: HealthStatus.Unhealthy,
                tags: ["ready", "storage"])
            .AddCheck<SegmentStoreWritableHealthCheck>(
                "segment_store_writable",
                failureStatus: HealthStatus.Unhealthy,
                tags: ["ready", "storage"])
            .AddCheck<WalWritableHealthCheck>(
                "wal_writable",
                failureStatus: HealthStatus.Unhealthy,
                tags: ["ready", "storage"])
            .AddCheck<CopilotChatProviderHealthCheck>(
                "copilot_provider_reachable",
                failureStatus: HealthStatus.Degraded,
                tags: ["ready", "provider"])
            .AddCheck<CopilotEmbeddingProviderHealthCheck>(
                "copilot_embedding_provider_reachable",
                failureStatus: HealthStatus.Degraded,
                tags: ["ready", "provider"]);
        builder.Services.AddSingleton<OpenAICompatibleEmbeddingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Copilot.Embedding;
            return new OpenAICompatibleEmbeddingProvider(
                options,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<IProviderEgressAuditSink>());
        });
        builder.Services.AddSingleton<OpenAICompatibleChatProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Copilot.Chat;
            return new OpenAICompatibleChatProvider(
                options,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<IProviderEgressAuditSink>());
        });
        builder.Services.AddSingleton<IEmbeddingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Copilot.Embedding;
            if (string.Equals(options.Provider, "openai", StringComparison.OrdinalIgnoreCase))
                return sp.GetRequiredService<OpenAICompatibleEmbeddingProvider>();
            if (string.Equals(options.Provider, "local", StringComparison.OrdinalIgnoreCase))
                // LocalOnnxEmbeddingProvider 自己保留 profile/path/runtime fallback 状态，
                // 因此即使资源缺失也必须实例化它，才能在 readiness/status 中如实暴露原因。
                return new LocalOnnxEmbeddingProvider(options);
            if (string.Equals(options.Provider, "builtin", StringComparison.OrdinalIgnoreCase))
                return new BuiltinHashEmbeddingProvider(options);

            throw new InvalidOperationException($"Unsupported copilot embedding provider '{options.Provider}'.");
        });
        builder.Services.AddSingleton<IChatProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Copilot.Chat;
            if (string.Equals(options.Provider, "openai", StringComparison.OrdinalIgnoreCase))
                return sp.GetRequiredService<OpenAICompatibleChatProvider>();

            throw new InvalidOperationException($"Unsupported copilot chat provider '{options.Provider}'.");
        });

        // M35：多模态 provider 仅位于 Server 层；Core 继续只负责确定性对象/文档/向量存储。
        builder.Services.AddSingleton<IMultimodalEmbeddingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<ServerOptions>>().Value.SemanticSearch;
            if (!options.Enabled)
                return new DisabledMultimodalEmbeddingProvider(options);
            if (string.Equals(options.Provider, "siglip2-onnx", StringComparison.OrdinalIgnoreCase))
                return new SigLip2OnnxEmbeddingProvider(options);

            throw new InvalidOperationException($"Unsupported multimodal embedding provider '{options.Provider}'.");
        });
        builder.Services.AddSingleton<USearchSemanticIndexRegistry>();
        builder.Services.AddSingleton<IObjectEmbeddingProvider, MultimodalObjectEmbeddingProvider>();
        builder.Services.AddSingleton<SemanticEmbeddingService>();
        builder.Services.AddSingleton<SemanticImageSearchService>();
        builder.Services.AddSingleton<ObjectSemanticProcessingService>();

        // Copilot 云端运行时：本地仅提供上下文摘要与受权限保护的工具执行。
        builder.Services.AddSingleton<ICopilotCloudGatewayClient, CopilotCloudGatewayClient>();
        builder.Services.AddSingleton<CopilotLocalToolExecutor>();
        builder.Services.AddSingleton<CopilotStateStore>();
        builder.Services.AddSingleton<CopilotServerRelayRunStore>(sp =>
        {
            var systemDirectory = GetSystemDirectory(sp);
            var copilot = sp.GetRequiredService<IOptions<ServerOptions>>().Value.Copilot;
            return new CopilotServerRelayRunStore(
                journalPath: copilot.ServerRelayJournalPath
                    ?? Path.Combine(systemDirectory, "copilot-relay-journal.json"));
        });

        // PR #64：文档摄入与检索（Knowledge 库 __copilot__）。
        // 当前在线 Copilot 流程已切到 ai.sonnetdb.com，下面的本地索引服务仅保留为兼容/手动诊断能力。
        builder.Services.AddSingleton<DocsSourceScanner>();
        builder.Services.AddSingleton<DocsChunker>();
        builder.Services.AddSingleton<CopilotRagKnowledgeStore>();
        builder.Services.AddSingleton<RagManagementService>();
        builder.Services.AddSingleton<DocsIngestor>();
        builder.Services.AddSingleton<DocsSearchService>();
        builder.Services.AddHostedService<CopilotDocsIngestionService>();

        // PR #65：技能库 __copilot__.skills + 技能路由。
        builder.Services.AddSingleton<SkillSourceScanner>();
        builder.Services.AddSingleton<SkillRegistry>();
        builder.Services.AddSingleton<SkillSearchService>();
        builder.Services.AddSingleton<CopilotAgent>();
        builder.Services.AddHostedService<CopilotSkillsIngestionService>();

        builder.Services.AddSingleton<SonnetDB.Sql.Execution.IControlPlane>(sp =>
            new ControlPlane(
                sp.GetRequiredService<UserStore>(),
                sp.GetRequiredService<GrantsStore>(),
                sp.GetRequiredService<TsdbRegistry>()));

        builder.Services.AddMcpServer()
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
                options.ConfigureSessionOptions = static (context, mcpServerOptions, _) =>
                {
                    if (context.Items.TryGetValue(SonnetDbMcpContextAccessor.DatabaseNameItemKey, out var value)
                        && value is string databaseName)
                    {
                        mcpServerOptions.ServerInstructions =
                            $"SonnetDB MCP endpoint for database '{databaseName}'. " +
                            $"Typed contract version {SonnetDbMcpContract.Version}; 1.x changes are extend-only. " +
                            "Only read-only tools and resources are exposed. " +
                            "Prefer bounded queries via SQL LIMIT / FETCH or the maxRows tool parameter.";
                    }

                    return Task.CompletedTask;
                };
            })
            .WithTools<SonnetDbMcpTools>(SonnetDbMcpJson.ToolOptions)
            .WithResources<SonnetDbMcpResources>();

        // 在应用关闭时优雅释放所有 Tsdb 实例。
        builder.Services.AddSingleton<IHostedService>(sp => new RegistryShutdownHook(sp.GetRequiredService<TsdbRegistry>()));
        // 关闭时先等待备份调度停止，再释放数据库注册表。
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupSchedulerService>());
        builder.Services.AddSingleton<ModbusSourceOperationCoordinator>();
        builder.Services.AddSingleton(sp => new ModbusEndpointWriteService(
            sp.GetRequiredService<IModbusEndpointWriteStore>(),
            sp.GetRequiredService<IOptions<ServerOptions>>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new ModbusWriteService(
            sp.GetRequiredService<IModbusWriteAuditStore>(),
            sp.GetRequiredService<IModbusEndpointWriteStore>(),
            sp.GetRequiredService<ModbusSourceOperationCoordinator>(),
            sp.GetRequiredService<IOptions<ServerOptions>>(),
            sp.GetRequiredService<TimeProvider>()));
        // 注册在 RegistryShutdownHook 之后，使停止时先取消所有 TCP 轮询，再释放 Tsdb。
        builder.Services.AddHostedService<ModbusMasterService>();
        // 注册在 RegistryShutdownHook 之后，使停止时先关闭全部 TCP listener 和客户端连接，再释放 Tsdb。
        builder.Services.AddHostedService<ModbusSlaveService>();
        // 注册在 RegistryShutdownHook 之后，使停止时先取消派生任务，再释放 Tsdb。
        builder.Services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<ObjectSemanticProcessingService>());

        MqttServerBootstrap.ConfigureServices(builder, serverOptions.Mqtt);
        CoapServerBootstrap.ConfigureServices(builder, serverOptions.Coap);
        LineProtocolUdpBootstrap.ConfigureServices(builder, serverOptions.LineProtocolUdp);
    }

    /// <summary>把服务端有界 KV 配置复制到 Core，保持读快照、普通写入和索引恢复预算独立。</summary>
    /// <param name="options">已通过配置绑定边界校验的服务端 KV 预算。</param>
    /// <returns>用于数据库和所有 keyspace 的不可变 KV 配置。</returns>
    internal static KvOptions CreateKvOptions(KvStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return KvOptions.Default with
        {
            StorageEngine = options.StorageEngine,
            LegacyMigration = options.LegacyMigration,
            MaxWalBytes = options.MaxWalBytes,
            MaxOverlayEntries = options.MaxOverlayEntries,
            MaxSnapshotOverlayEntries = options.MaxSnapshotOverlayEntries,
            MaxConcurrentStateReads = options.MaxConcurrentStateReads,
            MaxInFlightSstReadBytes = options.MaxInFlightSstReadBytes,
            MaxBackgroundCompactionOutputBytes = options.MaxBackgroundCompactionOutputBytes,
            MaxSharedBackgroundCompactionOutputBytes = options.MaxSharedBackgroundCompactionOutputBytes,
            MinBackgroundCompactionFreeBytes = options.MinBackgroundCompactionFreeBytes,
            MaxQueuedStateReads = options.MaxQueuedStateReads,
            StateReadWaitTimeoutMilliseconds = options.StateReadWaitTimeoutMilliseconds,
            IndexRebuildMaxWalBytes = options.IndexRebuildMaxWalBytes,
            IndexRebuildMaxOverlayEntries = options.IndexRebuildMaxOverlayEntries,
        };
    }

    /// <summary>
    /// 把已完成边界规范化的 Server 配置复制为不可变 Core SQL 资源快照。
    /// </summary>
    /// <param name="options">Server 的每数据库 SQL 内部资源配置。</param>
    /// <returns>供所有数据库实例共用的 Core SQL 内存与并行配置。</returns>
    internal static SqlMemoryOptions CreateSqlMemoryOptions(SqlExecutionResourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new SqlMemoryOptions
        {
            QueryLimitBytes = options.QueryLimitBytes,
            GlobalLimitBytes = options.GlobalLimitBytes,
            MaxParallelWorkers = options.MaxParallelWorkers,
            ParallelismMinRows = options.ParallelismMinRows,
            ParallelWorkerMemoryBytes = options.ParallelWorkerMemoryBytes,
        };
    }

    /// <summary>取得承载控制面持久数据的系统目录，并确保目录已经创建。</summary>
    /// <param name="services">应用服务容器。</param>
    /// <returns>系统目录绝对或规范化路径。</returns>
    private static string GetSystemDirectory(IServiceProvider services)
    {
        var serverOptions = services.GetRequiredService<IOptions<ServerOptions>>().Value;
        var systemDirectory = Path.Combine(serverOptions.DataRoot, ".system");
        Directory.CreateDirectory(systemDirectory);
        return systemDirectory;
    }
}
