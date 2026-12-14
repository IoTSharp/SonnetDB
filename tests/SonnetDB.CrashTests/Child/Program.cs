using SonnetDB.Cdc;
using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Graphs;
using SonnetDB.Graphs.Storage;
using SonnetDB.Kv;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Routines;
using SonnetDB.SemanticContent;
using SonnetDB.Sql;
using SonnetDB.Sql.Execution;
using SonnetDB.Storage.Segments;
using SonnetDB.Streaming;

if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: SonnetDB.CrashTests.Child <scenario> <root> <ready-file>");
    return 2;
}

string scenario = args[0];
string root = args[1];
string readyFile = args[2];

Directory.CreateDirectory(root);

switch (scenario)
{
    case "ack_kv" or "ack_object" or "ack_vector" or "ack_fulltext":
        await AcknowledgedModelCrashScenario.RunAsync(scenario, MakeSqlCrashOptions(root),
            () => WriteCrashReady(readyFile, scenario));
        return 0;
    case var atomicTsdb when atomicTsdb.StartsWith("atomic_point_tsdb_", StringComparison.Ordinal):
        AtomicPointTsdbCrashScenario.Run(root, readyFile, scenario["atomic_point_tsdb_".Length..]);
        return 0;
    case var atomicPoint when atomicPoint.StartsWith("atomic_point_wal_", StringComparison.Ordinal):
        AtomicPointWalCrashScenario.Run(root, readyFile, scenario["atomic_point_wal_".Length..]);
        return 0;
    case var followup when followup.StartsWith("kv_lsm_followup_", StringComparison.Ordinal):
        KvLsmFollowupCrashScenario.Run(root, readyFile, scenario["kv_lsm_followup_".Length..]);
        return 0;
    case var kvMigration when kvMigration.StartsWith("kv_lsm_migration_", StringComparison.Ordinal):
        KvLsmMigrationCrashScenario.Run(root, readyFile, scenario["kv_lsm_migration_".Length..]);
        return 0;
    case var efMigration when efMigration.StartsWith("ef_migration_", StringComparison.Ordinal):
        await EfMigrationCrashScenario.RunAsync(root, readyFile, scenario["ef_migration_".Length..]);
        return 0;
    case "hold_mq_instance_lifecycle_lease":
        MqLifecycleLeaseScenario.Run(root, readyFile);
        return 0;
    case "crash_ctas_stage-created":
    case "crash_ctas_stage-durable":
    case "crash_ctas_rowstore-moved":
    case "crash_ctas_catalog-durable":
    case "crash_ctas_temporary-created":
    case "crash_ctas_temporary-durable":
    case "crash_ctas_recovery-after-owner-removed":
        CreateTableAsCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_kill9_maintenance_drop_before-barrier":
    case "crash_kill9_maintenance_drop_after-barrier":
    case "crash_kill9_maintenance_drop_after-journal":
    case "crash_kill9_maintenance_drop_after-table:devices":
    case "crash_kill9_maintenance_drop_after-catalog":
    case "crash_kill9_maintenance_drop_after-complete":
    case "crash_kill9_maintenance_drop_recovery":
    case "crash_kill9_maintenance_identity_empty":
    case "crash_kill9_maintenance_identity_existing":
    case "crash_kill9_maintenance_identity_deleted":
    case "crash_kill9_maintenance_identity_rejected":
    case "crash_kill9_maintenance_identity_maximum":
        MaintenanceCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_offset_before-barrier":
    case "crash_offset_after-barrier":
    case "crash_offset_after-journal":
    case "crash_offset_after-table:offsets":
    case "crash_offset_after-catalog":
    case "crash_offset_after-complete":
    case "crash_offset_recovery":
        DateTimeOffsetMigrationCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_duration_before-barrier":
    case "crash_duration_after-barrier":
    case "crash_duration_after-journal":
    case "crash_duration_after-table:durations":
    case "crash_duration_after-catalog":
    case "crash_duration_after-complete":
    case "crash_duration_recovery":
        DurationMigrationCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_kill9_primary_key_migration_before_barrier":
    case "crash_kill9_primary_key_migration_after_barrier":
    case "crash_kill9_primary_key_migration_after_journal":
    case "crash_kill9_primary_key_migration_after_page":
    case "crash_kill9_primary_key_migration_after_parent":
    case "crash_kill9_primary_key_migration_after_catalog":
    case "crash_kill9_primary_key_migration_after_complete":
    case "crash_kill9_primary_key_migration_type_after_catalog":
    case "crash_kill9_primary_key_migration_type_after_complete":
    case "crash_kill9_primary_key_migration_recovery_after_catalog":
    case "crash_kill9_primary_key_migration_self_after_journal":
    case "crash_kill9_primary_key_migration_self_after_parent":
    case "crash_kill9_primary_key_migration_self_after_catalog":
    case "crash_kill9_primary_key_migration_self_after_complete":
    case var migration when migration.StartsWith("crash_kill9_primary_key_migration_resumable_", StringComparison.Ordinal):
        PrimaryKeyMigrationCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_kill9_keyless_between_tables":
    case "crash_kill9_keyless_before_complete":
    case "crash_kill9_keyless_after_complete":
        KeylessCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "crash_kill9_primary_key_rename_before_catalog":
    case "crash_kill9_primary_key_rename_after_catalog":
        RunKillPrimaryKeyRename(root, readyFile,
            beforeCatalog: scenario == "crash_kill9_primary_key_rename_before_catalog");
        return 0;
    case "crash_kill9_during_fsync":
        RunKillDuringFsync(root, readyFile);
        return 0;
    case "crash_kill9_mid_compaction":
        RunKillMidCompaction(root, readyFile);
        return 0;
    case "crash_kill9_after_delete":
        RunKillAfterDelete(root, readyFile);
        return 0;
    case "crash_kill9_os_flushed_writes":
        RunKillOsFlushedWrites(root, readyFile);
        return 0;
    case "crash_kill9_between_trigger_table_commits":
        RunKillBetweenTriggerTableCommits(root, readyFile);
        return 0;
    case "crash_kill9_advanced_trigger_between_tables":
    case "crash_kill9_advanced_trigger_before_complete":
    case "crash_kill9_advanced_trigger_after_complete":
        RunKillBetweenTriggerTableCommits(root, readyFile,
            beforeComplete: scenario == "crash_kill9_advanced_trigger_before_complete",
            afterComplete: scenario == "crash_kill9_advanced_trigger_after_complete", advanced: true);
        return 0;
    case "crash_kill9_deferred_trigger_between_tables":
    case "crash_kill9_deferred_trigger_before_complete":
    case "crash_kill9_deferred_trigger_after_complete":
        RunKillBetweenTriggerTableCommits(root, readyFile,
            beforeComplete: scenario == "crash_kill9_deferred_trigger_before_complete",
            afterComplete: scenario == "crash_kill9_deferred_trigger_after_complete", deferred: true);
        return 0;
    case "crash_kill9_deferred_trigger_before_commit":
        RunKillDeferredTriggerBeforeCommit(root, readyFile);
        return 0;
    case "crash_kill9_after_commit_ack_default":
    case "crash_kill9_after_commit_ack_strong":
        RunKillAfterCommitAcknowledgement(
            root,
            readyFile,
            strongPersistence: scenario.EndsWith("_strong", StringComparison.Ordinal));
        return 0;
    case "crash_kill9_outbox_delivery_before_ack":
        await RunKillOutboxDeliveryBeforeAcknowledgement(root, readyFile);
        return 0;
    case "crash_kill9_before_trigger_transaction_complete":
    case "crash_kill9_after_trigger_transaction_complete":
        RunKillBetweenTriggerTableCommits(root, readyFile,
            beforeComplete: scenario == "crash_kill9_before_trigger_transaction_complete",
            afterComplete: scenario == "crash_kill9_after_trigger_transaction_complete");
        return 0;
    case "crash_kill9_graph_batch_during_fsync":
        RunKillGraphBatchDuringFsync(root, readyFile);
        return 0;
    case "crash_ddl_journal_prepared":
    case "crash_ddl_journal_committed":
    case "crash_ddl_recovery_after-backend":
    case "crash_ddl_recovery_complete":
        DdlTransactionJournalCrashScenario.Run(root, readyFile, scenario);
        return 0;
    case "hold_graph_manager_lifecycle_lease":
        RunHoldGraphManagerLifecycleLease(root, readyFile);
        return 0;
    case "hold_tsdb_root_directory_lease":
        RunHoldTsdbRootDirectoryLease(root, readyFile);
        return 0;
    case "release_tsdb_root_directory_lease_via_dispose":
        RunReleaseTsdbRootDirectoryLeaseViaDispose(root, readyFile);
        return 0;
    case "release_tsdb_root_directory_lease_via_crash_simulation":
        RunReleaseTsdbRootDirectoryLeaseViaCrashSimulation(root, readyFile);
        return 0;
    case "hold_cdc_spool_writer_lease":
    case "release_cdc_spool_writer_lease_via_dispose":
        await RunCdcSpoolWriterLease(root, readyFile,
            releaseBeforeReady: scenario == "release_cdc_spool_writer_lease_via_dispose");
        return 0;
    case "crash_kill9_cdc_partial_snapshot":
    case "crash_kill9_cdc_materialization_before_spool_ack":
        await RunM43CdcSnapshotCrash(root, readyFile,
            partialSnapshot: scenario == "crash_kill9_cdc_partial_snapshot");
        return 0;
    case "crash_kill9_streaming_inflight":
        await RunM43StreamingInFlightCrash(root, readyFile);
        return 0;
    case "crash_kill9_cdc_single_tail_before_ack":
        await RunM43CdcSingleTailBeforeAck(root, readyFile);
        return 0;
    case "crash_kill9_cdc_document_source_capture":
        await RunM43CdcDocumentSourceCapture(root, readyFile);
        return 0;
    case "crash_kill9_rag_writer_mid_embedding":
        await RunRagWriterMidEmbedding(root, readyFile);
        return 0;
    default:
        Console.Error.WriteLine($"Unknown scenario '{scenario}'.");
        return 3;
}

static void RunKillPrimaryKeyRename(string root, string readyFile, bool beforeCatalog)
{
    using var db = Tsdb.Open(MakeSqlCrashOptions(root));
    SqlExecutor.Execute(db, """
        CREATE TABLE parents (id INT AUTO_INCREMENT, label STRING DEFAULT 'base', version INT ROWVERSION,
            PRIMARY KEY (id), CONSTRAINT ck_positive CHECK (id > 0 AND label <> 'id'))
        """);
    SqlExecutor.Execute(db, "CREATE INDEX ix_key_label ON parents (id, label)");
    SqlExecutor.Execute(db, "CREATE UNIQUE INDEX ux_label ON parents (label)");
    SqlExecutor.Execute(db, "CREATE TABLE children (id INT, parent_id INT, PRIMARY KEY (id), FOREIGN KEY (parent_id) REFERENCES parents (id))");
    SqlExecutor.Execute(db, "INSERT INTO parents (label) VALUES ('one'), ('two')");
    SqlExecutor.Execute(db, "INSERT INTO children (id, parent_id) VALUES (10, 1)");
    db.Tables.CheckpointAll();
    if (beforeCatalog)
        db.Tables.BeforeColumnRenameCatalogPersistTestHook = () => PauseForTriggerCrash(readyFile, "before-rename-catalog");
    else
        db.Tables.AfterCatalogPersistedBeforePublishTestHook = () => PauseForTriggerCrash(readyFile, "after-rename-catalog");
    SqlExecutor.Execute(db, "ALTER TABLE parents RENAME COLUMN id TO Identifier");
}

static async Task RunM43CdcSnapshotCrash(string root, string readyFile, bool partialSnapshot)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var descriptor = new CdcSnapshotDescriptor(
        "crash-fixed-view", "crash-source", "documents", "documents", 1, new CdcCheckpoint(7, 10), 2);
    await using var replica = await CdcSnapshotReplica.CreateAsync(
        Path.Combine(root, "replica.bin"), descriptor, cancellationToken: deadline.Token);
    await replica.WriteSnapshotPageAsync(0, [new CdcSnapshotRow("a", "{\"value\":1}")], deadline.Token);
    if (partialSnapshot)
    {
        WriteCrashReady(readyFile, "cdc-snapshot-page-committed");
        await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
        return;
    }

    await replica.WriteSnapshotPageAsync(1, [new CdcSnapshotRow("b", "{\"value\":1}")], deadline.Token);
    await replica.CompleteSnapshotAsync(deadline.Token);
    await using var spool = new CdcEventSpool(Path.Combine(root, "events.log"));
    await spool.AppendAsync(M43CdcEvent(11, "a", CdcOperation.Update, "{\"value\":2}"), deadline.Token);
    await spool.AppendAsync(M43CdcEvent(12, "b", CdcOperation.Delete), deadline.Token);
    await spool.AppendAsync(M43CdcEvent(13, "c", CdcOperation.Insert, "{\"value\":3}"), deadline.Token);
    CdcEventSpoolBatch batch = await spool.ReplayBatchAsync(descriptor.Checkpoint, maxEvents: 2, cancellationToken: deadline.Token);
    await replica.ApplyIncrementalAsync(batch.Events, deadline.Token);
    WriteCrashReady(readyFile, "cdc-materialized-before-spool-ack");
    await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
}

static CdcEvent M43CdcEvent(long offset, string key, CdcOperation operation, string? after = null)
    => new($"crash-event-{offset}", "crash-source", "documents", key, offset,
        new DateTimeOffset(2026, 9, 30, 0, 0, 0, TimeSpan.Zero),
        new CdcEventMetadata(1, "documents", 1, operation, new CdcCheckpoint(7, offset)), null, after);

static async Task RunM43CdcSingleTailBeforeAck(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var descriptor = new CdcSnapshotDescriptor(
        "crash-fixed-view", "crash-source", "documents", "documents", 1, new CdcCheckpoint(7, 10), 0);
    await using var replica = await CdcSnapshotReplica.CreateAsync(
        Path.Combine(root, "replica.bin"), descriptor, cancellationToken: deadline.Token);
    await replica.CompleteSnapshotAsync(deadline.Token);
    await using var spool = new CdcEventSpool(Path.Combine(root, "events.log"),
        new CdcEventSpoolOptions { MaxEvents = 1, MaxReplayEvents = 1 });
    await spool.AppendAsync(M43CdcEvent(11, "a", CdcOperation.Insert, "{\"value\":1}"), deadline.Token);
    CdcEventSpoolBatch batch = await spool.ReplayBatchAsync(descriptor.Checkpoint, cancellationToken: deadline.Token);
    await replica.ApplyIncrementalAsync(batch.Events, deadline.Token);
    WriteCrashReady(readyFile, "cdc-single-tail-materialized-before-ack");
    await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
}

static async Task RunM43CdcDocumentSourceCapture(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var database = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(root, "source-db") });
    database.Documents.Create(DocumentCollectionSchema.Create("docs"));
    DocumentCollectionStore store = database.Documents.Open("docs");
    store.Insert("a", "{\"value\":1}");
    store.Insert("b", "{\"value\":1}");

    var spoolOptions = new CdcEventSpoolOptions { MaxEvents = 3, MaxReplayEvents = 1 };
    await using var spool = new CdcEventSpool(Path.Combine(root, "source-events.log"), spoolOptions);
    var captureOptions = new CdcDocumentSourceCaptureOptions
    {
        Source = "crash-source",
        Entity = "docs",
        Schema = "documents",
        Partition = 7,
        BatchSize = 2,
    };
    await using var capture = new CdcDocumentSourceCapture(store, spool, captureOptions);
    await capture.CaptureAsync(deadline.Token);
    await using var view = await CdcSourceReadView.CaptureDocumentCollectionAsync(
        Path.Combine(root, "source-view.bin"), store, captureOptions.Source,
        partition: captureOptions.Partition, options: new CdcSnapshotReplicaOptions { MaxBatchRows = 1 },
        cancellationToken: deadline.Token);
    await spool.AcknowledgeAsync(view.Descriptor.Checkpoint, deadline.Token);
    await using var replica = await CdcSnapshotReplica.CreateAsync(
        Path.Combine(root, "source-replica.bin"), view.Descriptor,
        new CdcSnapshotReplicaOptions { MaxBatchRows = 1 }, deadline.Token);
    CdcSnapshotRowBatch first = await view.ReadPageAsync(maxRows: 1, cancellationToken: deadline.Token);
    await replica.WriteSnapshotPageAsync(0, first.Rows, deadline.Token);

    store.Replace("a", "{\"value\":2}");
    store.Delete("b");
    CdcDocumentSourceCaptureResult captured = await capture.CaptureAsync(deadline.Token);
    if (captured.StartSequence != 2 || captured.EndSequence != 4 || captured.CapturedEvents != 2)
        throw new InvalidOperationException("CDC source capture did not persist the expected checkpoint.");
    WriteCrashReady(readyFile, "cdc-document-source-captured-partial-snapshot");
    await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
}

static async Task RunRagWriterMidEmbedding(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    string databaseRoot = Path.Combine(root, "rag-db");
    using var database = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = databaseRoot,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = KvOptions.Default with { AutoCheckpointEnabled = false, ExpirerEnabled = false, CleanupEnabled = false },
    });
    EmbeddingProfile profile = RagCrashProfile();
    var writer = new RagIngestionWriter(database, "manuals", profile,
        new RagIngestionWriterOptions
        {
            MaxEmbeddingAttempts = 1,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            MaxDuration = TimeSpan.FromSeconds(20),
        });
    int calls = 0;
    try
    {
        await writer.WriteAsync(RagCrashSnapshot(), async (chunk, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return chunk.Text == "alpha" ? [1f, 0f, 0f] : [0f, 1f, 0f];

            WriteCrashReady(readyFile, "rag-writer-after-first-chunk");
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [0f, 0f, 1f];
        }, deadline.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        // 父进程通过 Kill(true) 终止；仅在异常测试超时时返回非零信息。
        throw;
    }
}

static EmbeddingProfile RagCrashProfile()
    => new("crash-profile-v1", "crash-fixture", "fixture", "1", 3,
        supportedModalities: [SemanticContentModality.Text, SemanticContentModality.Document]);

static RagIngestionSnapshot RagCrashSnapshot()
    => new([RagCrashManifest("a", "alpha"), RagCrashManifest("b", "bravo")]);

static SemanticContentManifest RagCrashManifest(string id, string text)
{
    RagTextSnapshot chunked = RagTextChunker.Chunk(id, text);
    return new SemanticContentManifest(id,
        new SemanticObjectReference("manuals", id, chunked.ContentHash),
        chunked.ContentHash, "text/plain", SemanticContentModality.Text,
        System.Text.Encoding.UTF8.GetByteCount(text))
    {
        Text = text,
        Chunks = chunked.Chunks,
    };
}

static async Task RunM43StreamingInFlightCrash(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    StreamingSubscriptionDefinition definition = StreamingSubscriptionDefinition.Create(
        "crash-subscription", "crash-events", batchSize: 2, capacity: 4);
    await using var subscription = await FileStreamingSubscription.OpenAsync(
        Path.Combine(root, "subscription"), definition, cancellationToken: deadline.Token);
    DateTimeOffset eventTime = new(2026, 9, 30, 0, 0, 0, TimeSpan.Zero);
    await subscription.PublishAsync(new StreamingEvent("streaming-crash-1", 1, eventTime, "first"u8.ToArray()), deadline.Token);
    await subscription.PublishAsync(new StreamingEvent("streaming-crash-2", 2, eventTime, "second"u8.ToArray()), deadline.Token);
    await subscription.CompleteAsync(deadline.Token);
    StreamingDeliveryBatch batch = await subscription.ReadBatchAsync(deadline.Token)
        ?? throw new InvalidOperationException("Crash subscription did not return its committed events.");
    File.WriteAllText(Path.Combine(root, "streaming-delivery-id.txt"), batch.DeliveryId);
    WriteCrashReady(readyFile, "streaming-inflight-before-ack");
    await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
}

static async Task RunCdcSpoolWriterLease(string root, string readyFile, bool releaseBeforeReady)
{
    using var spool = new CdcEventSpool(Path.Combine(root, "events.log"));
    await spool.AppendAsync(new CdcEvent(
        "cdc-lease-event", "crash-tests", "documents", "owner", 1,
        DateTimeOffset.UtcNow,
        new CdcEventMetadata(CdcEventCodec.CurrentContractVersion, "documents",
            CdcEventCodec.CurrentSchemaVersion, CdcOperation.Update, new CdcCheckpoint(1, 1)),
        "{}", "{\"committed\":true}"));
    if (releaseBeforeReady)
        spool.Dispose();
    File.WriteAllText(readyFile, "ready");
    await Task.Delay(Timeout.InfiniteTimeSpan);
}

static void RunKillDuringFsync(string root, string readyFile)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        SyncWalOnEveryWrite = true,
        FlushPolicy = new MemTableFlushPolicy
        {
            MaxPoints = long.MaxValue,
            MaxBytes = long.MaxValue,
            HardCapBytes = 0,
            MaxAge = TimeSpan.MaxValue,
        },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    });

    // 父进程只能在首条同步写已确认后强杀。后续写保持并发窗口，不依赖首次 JIT 或磁盘耗时。
    db.Write(MakePoint("fsync", 1_000, "kill9", 1_000));
    WriteCrashReady(readyFile, "first-sync-ack");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    for (long timestamp = 1_001; timestamp <= 11_000; timestamp++)
    {
        deadline.Token.ThrowIfCancellationRequested();
        db.Write(MakePoint("fsync", timestamp, "kill9", timestamp));
        if (timestamp % 16 == 0)
            Thread.Sleep(1);
    }
    deadline.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(15));
    throw new TimeoutException("父进程未在期限内终止同步写入子进程。");
}

static void RunKillMidCompaction(string root, string readyFile)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        SyncWalOnEveryWrite = true,
        FlushPolicy = new MemTableFlushPolicy
        {
            MaxPoints = long.MaxValue,
            MaxBytes = long.MaxValue,
            HardCapBytes = 0,
            MaxAge = TimeSpan.MaxValue,
        },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy
        {
            Enabled = true,
            MinTierSize = 2,
            FirstTierMaxBytes = 1024 * 1024,
            PollInterval = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        },
    });

    for (int segment = 0; segment < 4; segment++)
    {
        for (int i = 0; i < 32; i++)
            db.Write(MakePoint("compact", segment * 1_000L + i, $"h{segment}", i));

        db.FlushNow();
    }

    File.WriteAllText(readyFile, "ready");
    Thread.Sleep(Timeout.Infinite);
}

// #194：验证 Delete 强制同步 WAL。写入不同步（SyncWalOnEveryWrite=false），落段后删除一段区间，
// 随后被 kill -9。Delete 已在返回前 fsync 了 WAL Delete 记录，故重开后删除必须存活（数据不复活）。
static void RunKillAfterDelete(string root, string readyFile)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        SyncWalOnEveryWrite = false, // 写入路径不同步：仅 Delete 强制同步，凸显 #194
        FlushPolicy = new MemTableFlushPolicy
        {
            MaxPoints = long.MaxValue,
            MaxBytes = long.MaxValue,
            HardCapBytes = 0,
            MaxAge = TimeSpan.MaxValue,
        },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = true },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        // 单条删除不会触发周期 manifest checkpoint（默认 1024 条 / 30s），逼迫恢复依赖 WAL Delete 记录。
        TombstoneCheckpoint = new TombstoneCheckpointOptions { Enabled = true, MaxDeletesSinceCheckpoint = 1024, MaxInterval = TimeSpan.FromDays(1) },
    });

    // 写 200 个点并 flush 成段（段落盘持久）。
    for (long ts = 0; ts < 200; ts++)
        db.Write(MakePoint("del", ts, "h", ts));
    db.FlushNow();

    ulong seriesId = db.Catalog.Snapshot().First().Id;

    // 删除 [50,100] 区间——Delete 强制 fsync WAL Delete 记录。
    db.Delete(seriesId, "v", 50L, 100L);

    // 就绪后等待被 kill；此时 manifest 尚未 checkpoint，恢复只能靠已同步的 WAL Delete 记录。
    File.WriteAllText(readyFile, "ready");
    Thread.Sleep(Timeout.Infinite);
}

// #196：默认 FlushWalToOsOnWrite=true 时，写入不做 fsync（SyncWalOnEveryWrite=false），也不 flush 成段，
// 但每写把 WAL 交给 OS。随后被 kill -9（进程崩溃，非掉电）。OS page cache 在进程崩溃下存活，
// 故重开 WAL replay 应恢复全部已确认写——证明进程崩溃不丢已确认写。
static void RunKillOsFlushedWrites(string root, string readyFile)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        SyncWalOnEveryWrite = false,      // 不 fsync
        FlushWalToOsOnWrite = true,       // 默认：每写 flush 到 OS（不 fsync）
        FlushPolicy = new MemTableFlushPolicy
        {
            MaxPoints = long.MaxValue,
            MaxBytes = long.MaxValue,
            HardCapBytes = 0,
            MaxAge = TimeSpan.MaxValue,
        },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    });

    // 写 300 个点，全部停留在 MemTable + WAL（不 FlushNow，不落段）。
    for (long ts = 0; ts < 300; ts++)
        db.Write(MakePoint("osflush", ts, "h", ts));

    // 就绪后等待被 kill；已确认写只在 WAL（已 flush 到 OS）与进程内 MemTable 中。
    File.WriteAllText(readyFile, "ready");
    Thread.Sleep(Timeout.Infinite);
}

// #333：固定跨表 WAL、完成标记前后和已确认提交三个进程终止边界。
static void RunKillBetweenTriggerTableCommits(string root, string readyFile,
    bool beforeComplete = false, bool afterComplete = false, bool advanced = false, bool deferred = false)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        Kv = KvOptions.Default with
        {
            SyncWalOnEveryWrite = true,
            ExpirerEnabled = false,
            CleanupEnabled = false,
        },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    });

    SqlExecutor.Execute(db,
        "CREATE TABLE orders (id INT, status STRING, PRIMARY KEY (id))");
    SqlExecutor.Execute(db,
        "CREATE TABLE audit_outbox (event_id INT, order_id INT, PRIMARY KEY (event_id))");
    if (advanced)
        SqlExecutor.Execute(db, """
            CREATE TRIGGER normalize_order BEFORE INSERT ON orders FOR EACH ROW LANGUAGE SQL AS BEGIN
                SET NEW.id = NEW.id + 10;
                SET NEW.status = UPPER(NEW.status);
            END
            """);
    SqlExecutor.Execute(db, deferred ? """
        CREATE CONSTRAINT TRIGGER orders_audit AFTER INSERT ON orders
        DEFERRABLE INITIALLY DEFERRED FOR EACH ROW LANGUAGE SQL AS BEGIN
            INSERT INTO audit_outbox (event_id, order_id) SELECT id, id FROM orders WHERE status = 'ready';
        END
        """ : advanced ? """
        CREATE TRIGGER orders_audit AFTER INSERT ON orders REFERENCING NEW TABLE AS incoming
        FOR EACH STATEMENT LANGUAGE SQL AS BEGIN
            INSERT INTO audit_outbox (event_id, order_id) SELECT id, id FROM incoming;
        END
        """ : """
        CREATE TRIGGER orders_audit AFTER INSERT ON orders FOR EACH ROW
        LANGUAGE SQL AS BEGIN
            INSERT INTO audit_outbox (event_id, order_id) VALUES (NEW.id, NEW.id);
        END
        """);

    db.Tables.ApplyTransactionAfterTableTestHook = tableName =>
    {
        if (beforeComplete || afterComplete || !string.Equals(tableName, "orders", StringComparison.Ordinal))
            return;

        // The parent waits for this marker and then terminates this process.
        // Keep the callback blocked so the next table cannot be applied.
        PauseForTriggerCrash(readyFile, "source-table-applied");
    };
    if (beforeComplete)
        db.Tables.ApplyTransactionBeforeCompleteTestHook = () => PauseForTriggerCrash(readyFile, "before-complete");
    if (deferred)
        SqlExecutor.ExecuteScript(db, """
            BEGIN;
            INSERT INTO orders (id, status) VALUES (1, 'new');
            UPDATE orders SET status = 'ready' WHERE id = 1;
            COMMIT;
            """);
    else
        SqlExecutor.Execute(db, "INSERT INTO orders (id, status) VALUES (1, 'new')");
    if (afterComplete) PauseForTriggerCrash(readyFile, "after-complete");
}

static void PauseForTriggerCrash(string readyFile, string stage)
{
    WriteCrashReady(readyFile, stage);
    Thread.Sleep(TimeSpan.FromSeconds(30));
    throw new TimeoutException("M39 crash parent did not terminate the child within 30 seconds.");
}

static void RunKillDeferredTriggerBeforeCommit(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var db = Tsdb.Open(MakeSqlCrashOptions(root));
    var options = new SqlExecutionOptions { CancellationToken = deadline.Token };
    SqlExecutor.Execute(db, "CREATE TABLE orders (id INT, PRIMARY KEY (id))");
    SqlExecutor.Execute(db, "CREATE TABLE audit_outbox (event_id INT, PRIMARY KEY (event_id))");
    SqlExecutor.Execute(db, """
        CREATE CONSTRAINT TRIGGER orders_audit AFTER INSERT ON orders
        DEFERRABLE INITIALLY DEFERRED FOR EACH ROW LANGUAGE SQL AS BEGIN
            INSERT INTO audit_outbox (event_id) VALUES (NEW.id);
        END
        """);
    var transaction = new SqlTransactionContext();
    SqlExecutor.ExecuteStatement(db, null, SqlParser.Parse("INSERT INTO orders (id) VALUES (1)"),
        null, transaction, options);
    if (transaction.DeferredTriggerCount != 1)
        throw new InvalidOperationException("Deferred source change was not queued before the crash marker.");
    PauseForTriggerCrash(readyFile, "deferred-event-queued-before-commit");
}

// #345：COMMIT 返回成功后由子进程写入业务确认标识，再由父进程立即强杀。
// 该边界与完成标记之前/之后的故障不同：只有 COMMIT 已返回，才能把这次操作
// 记入成功确认集合。default 与显式强持久化配置都复用关系事务自己的 WAL 同步。
static void RunKillAfterCommitAcknowledgement(string root, string readyFile, bool strongPersistence)
{
    TsdbOptions options = new()
    {
        RootDirectory = root,
        SyncWalOnEveryWrite = strongPersistence,
        FlushWalToOsOnWrite = true,
        Kv = KvOptions.Default with
        {
            ExpirerEnabled = false,
            CleanupEnabled = false,
        },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    };

    using var db = Tsdb.Open(options);
    SqlExecutor.Execute(db, "CREATE TABLE accounts (id INT, balance INT, PRIMARY KEY (id))");
    SqlExecutor.Execute(db,
        "CREATE TABLE ledger (id INT, account_id INT, amount INT, PRIMARY KEY (id), "
        + "FOREIGN KEY (account_id) REFERENCES accounts (id))");
    SqlExecutor.Execute(db, "INSERT INTO accounts (id, balance) VALUES (1, 100)");

    var transaction = new SqlTransactionContext();
    SqlExecutor.ExecuteStatement(
        db, null, SqlParser.Parse("UPDATE accounts SET balance = balance - 35 WHERE id = 1"),
        null, transaction);
    SqlExecutor.ExecuteStatement(
        db, null, SqlParser.Parse("INSERT INTO ledger (id, account_id, amount) VALUES (1, 1, 35)"),
        null, transaction);
    _ = SqlExecutor.ExecuteStatement(db, null, SqlParser.Parse("COMMIT"), null, transaction);

    // This marker is written only after the COMMIT API has returned successfully. The
    // independent parent records the operation and then terminates us without Dispose.
    WriteCrashReady(readyFile, "commit-ack-after-response");
    Thread.Sleep(Timeout.Infinite);
}

static async Task RunKillOutboxDeliveryBeforeAcknowledgement(string root, string readyFile)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var db = Tsdb.Open(MakeSqlCrashOptions(root));
    var worker = new SqlOutboxWorker(db);
    SqlExecutor.Execute(db, "CREATE TABLE orders (id INT, PRIMARY KEY (id))");
    SqlExecutor.Execute(db, """
        CREATE TRIGGER orders_outbox AFTER INSERT ON orders FOR EACH ROW LANGUAGE SQL AS BEGIN
            INSERT INTO sql_outbox (event_id, topic, payload)
            VALUES ('crash-stable-event', 'orders', 'local-delivery');
        END
        """);
    SqlExecutor.Execute(db, "INSERT INTO orders (id) VALUES (1)");
    await worker.ProcessBatchAsync(async (message, cancellationToken) =>
    {
        // 本地文件代表已完成的可观察投递；先完成它，再通知父进程在 ACK 前强杀。
        File.WriteAllText(Path.Combine(root, "outbox-delivered.txt"), message.EventId);
        WriteCrashReady(readyFile, "outbox-delivered-before-ack");
        await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        throw new TimeoutException("M39 outbox crash parent did not terminate the child before ACK.");
    }, deadline.Token);
}

static void WriteCrashReady(string readyFile, string stage)
{
    string temporaryPath = readyFile + $".{Environment.ProcessId}.tmp";
    try
    {
        File.WriteAllText(temporaryPath, stage);
        File.Move(temporaryPath, readyFile);
    }
    finally
    {
        if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
    }
}

static TsdbOptions MakeSqlCrashOptions(string root) => new()
{
    RootDirectory = root,
    Kv = KvOptions.Default with
    {
        SyncWalOnEveryWrite = true,
        ExpirerEnabled = false,
        CleanupEnabled = false,
    },
    BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
    Compaction = new CompactionPolicy { Enabled = false },
};

static void RunKillGraphBatchDuringFsync(string root, string readyFile)
{
    using var db = Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        Kv = KvOptions.Default with
        {
            SyncWalOnEveryWrite = true,
            AutoCheckpointEnabled = false,
            ExpirerEnabled = false,
            CleanupEnabled = false,
        },
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    });

    GraphStore store = db.Graphs.Create("crash-graph");
    store.Keyspace.WalSyncTestHook = () =>
    {
        File.WriteAllText(readyFile, "graph-batch-appended-before-fsync");
        Thread.Sleep(Timeout.Infinite);
    };

    GraphProperty[] sourceProperties = BuildGraphProperties("source");
    GraphProperty[] targetProperties = BuildGraphProperties("target");
    GraphProperty[] edgeProperties = BuildGraphProperties("edge");
    GraphTransaction transaction = store.BeginTransaction(Guid.Parse("34600000-0000-0000-0000-000000000001"));
    transaction.UpsertVertex(
        new GraphElementId(1),
        expectedElementVersion: 0,
        [new LabelId(1)],
        sourceProperties);
    transaction.UpsertVertex(
        new GraphElementId(2),
        expectedElementVersion: 0,
        [new LabelId(2)],
        targetProperties);
    transaction.UpsertEdge(
        new GraphElementId(10),
        expectedElementVersion: 0,
        new GraphElementId(1),
        new GraphElementId(2),
        new LabelId(3),
        edgeProperties);
    _ = transaction.Commit();
}

static void RunHoldGraphManagerLifecycleLease(string root, string readyFile)
{
    using var manager = new GraphManager(root, KvOptions.Default);
    string temporaryReadyFile = readyFile + $".{Environment.ProcessId}.tmp";
    File.WriteAllText(temporaryReadyFile, "graph-manager-lease-acquired");
    File.Move(temporaryReadyFile, readyFile);
    Thread.Sleep(Timeout.Infinite);
}

static void RunHoldTsdbRootDirectoryLease(string root, string readyFile)
{
    using var database = OpenTsdbForLifecycleLease(root);
    WriteCrashReady(readyFile, "tsdb-root-directory-lease-acquired");
    Thread.Sleep(Timeout.Infinite);
}

static void RunReleaseTsdbRootDirectoryLeaseViaDispose(string root, string readyFile)
{
    using (Tsdb database = OpenTsdbForLifecycleLease(root))
    {
    }

    WriteCrashReady(readyFile, "tsdb-root-directory-lease-released-by-dispose");
    Thread.Sleep(Timeout.Infinite);
}

static void RunReleaseTsdbRootDirectoryLeaseViaCrashSimulation(string root, string readyFile)
{
    using var database = OpenTsdbForLifecycleLease(root);
    database.CrashSimulationCloseWal();
    WriteCrashReady(readyFile, "tsdb-root-directory-lease-released-by-crash-simulation");
    Thread.Sleep(Timeout.Infinite);
}

static Tsdb OpenTsdbForLifecycleLease(string root) => Tsdb.Open(new TsdbOptions
{
    RootDirectory = root,
    BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
    Compaction = new CompactionPolicy { Enabled = false },
});

static GraphProperty[] BuildGraphProperties(string prefix)
{
    var properties = new GraphProperty[512];
    for (int index = 0; index < properties.Length; index++)
    {
        properties[index] = new GraphProperty(
            index + 1,
            GraphPropertyValue.FromString(prefix + ":" + index + ":" + new string('x', 256)));
    }
    return properties;
}

static Point MakePoint(string measurement, long timestamp, string host, double value)
    => Point.Create(
        measurement,
        timestamp,
        new Dictionary<string, string> { ["host"] = host },
        new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromDouble(value) });
