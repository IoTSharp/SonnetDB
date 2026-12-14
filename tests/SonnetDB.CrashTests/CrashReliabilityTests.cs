using System.Diagnostics;
using SonnetDB.Cdc;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Graphs;
using SonnetDB.Graphs.Storage;
using SonnetDB.Kv;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Routines;
using SonnetDB.Sql;
using SonnetDB.Sql.Execution;
using SonnetDB.Storage.Segments;
using SonnetDB.Wal;
using Xunit;

namespace SonnetDB.CrashTests;

/// <summary>
/// 可靠性套件：使用真子进程与 <see cref="Process.Kill(bool)"/> 注入崩溃。
/// </summary>
public sealed partial class CrashReliabilityTests : IDisposable
{
    private readonly string _tempDir;

    public CrashReliabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "sndb-crash-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void crash_kill9_during_fsync_ReopenReplaysOnlyValidWalRecords()
    {
        string root = RunKillScenario("crash_kill9_during_fsync", TimeSpan.FromMilliseconds(500));

        using var db = Tsdb.Open(MakeOptions(root));

        Assert.True(db.Catalog.Count >= 1);
        Assert.True(db.MemTable.PointCount > 0);
        Assert.True(QueryPointCount(db, "fsync", "kill9") > 0);
        var series = Assert.Single(db.Catalog.Find("fsync", new Dictionary<string, string> { ["host"] = "kill9" }));
        var first = Assert.Single(db.Query.Execute(new PointQuery(series.Id, "v", new TimeRange(1_000, 1_000))));
        Assert.Equal(1_000d, first.Value.AsDouble());
    }

    [Fact]
    public void crash_kill9_mid_compaction_ReopenDoesNotDuplicateCommittedSegments()
    {
        string root = RunKillScenario("crash_kill9_mid_compaction", TimeSpan.FromMilliseconds(300));

        using var db = Tsdb.Open(MakeOptions(root, compactionEnabled: false));

        long totalPoints = CountAllSegmentPoints(db) + db.MemTable.PointCount;
        Assert.Equal(128L, totalPoints);
    }

    [Fact]
    public void crash_kill9_after_delete_DeletedRangeStaysDeleted()
    {
        // #194：写入不同步，落段后删除 [50,100]，随即 kill -9。Delete 已强制 fsync WAL Delete 记录，
        // 且单条删除未触发 manifest checkpoint，故恢复只能靠 WAL Delete 记录——删除必须存活，数据不复活。
        string root = RunKillScenario("crash_kill9_after_delete", TimeSpan.FromMilliseconds(300));

        using var db = Tsdb.Open(MakeOptions(root, compactionEnabled: false));

        var entry = Assert.Single(db.Catalog.Find("del", new Dictionary<string, string> { ["host"] = "h" }));

        // 被删区间 [50,100] 恢复后仍为空（未复活）。
        int deletedRange = db.Query.Execute(
            new PointQuery(entry.Id, "v", new TimeRange(50L, 100L))).Count();
        Assert.Equal(0, deletedRange);

        // 未删数据仍在：总数 = 200 - 51 = 149。
        int total = db.Query.Execute(new PointQuery(entry.Id, "v", TimeRange.All)).Count();
        Assert.Equal(149, total);
    }

    [Fact]
    public void crash_kill9_os_flushed_writes_AckedWritesSurviveProcessCrash()
    {
        // #196：默认 FlushWalToOsOnWrite=true，写入不 fsync 也不落段，但每写 flush 到 OS。
        // 进程被 kill -9（非掉电）→ OS page cache 存活 → 重开 WAL replay 应恢复全部 300 个已确认写。
        string root = RunKillScenario("crash_kill9_os_flushed_writes", TimeSpan.FromMilliseconds(300));

        using var db = Tsdb.Open(MakeOptions(root, compactionEnabled: false));

        int total = QueryPointCount(db, "osflush", "h");
        Assert.Equal(300, total);
    }

    [Fact]
    public void crash_kill9_betweenTriggerTableCommits_ReopenRollsBackBothTables()
    {
        // source WAL 已写入但没有完成标记，重启必须撤销两张表的整个事务。
        string root = RunKillScenario(
            "crash_kill9_between_trigger_table_commits",
            TimeSpan.Zero);

        using var database = Tsdb.Open(MakeOptions(root));
        var orders = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(
            database,
            "SELECT * FROM orders"));
        var audit = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(
            database,
            "SELECT * FROM audit_outbox"));

        Assert.Empty(orders.Rows);
        Assert.Empty(audit.Rows);
    }

    [Theory]
    [InlineData("crash_kill9_after_commit_ack_default")]
    [InlineData("crash_kill9_after_commit_ack_strong")]
    public void crash_kill9_afterCommitAcknowledgement_ReopenRetainsConfirmedTransfer(string scenario)
    {
        (string root, string confirmationPath) = RunKillAfterCommitAcknowledgementScenario(scenario);

        try
        {
            // The parent writes this confirmation only after observing the child's
            // post-COMMIT marker, keeping the confirmation log outside the killed root.
            Assert.Equal(
                "transfer-001|accounts.balance=65|ledger.rows=1|ledger.amount=35",
                File.ReadAllText(confirmationPath));
            Assert.Equal("commit-ack-after-response", File.ReadAllText(
                Path.Combine(root, scenario + ".ready")));

            for (int reopen = 0; reopen < 2; reopen++)
            {
                using var database = Tsdb.Open(MakeOptions(root));
                var account = Assert.Single(Assert.IsType<SelectExecutionResult>(
                    SqlExecutor.Execute(database, "SELECT id, balance FROM accounts")).Rows);
                Assert.Equal(new object?[] { 1L, 65L }, account);
                var ledger = Assert.Single(Assert.IsType<SelectExecutionResult>(
                    SqlExecutor.Execute(database, "SELECT id, account_id, amount FROM ledger")).Rows);
                Assert.Equal(new object?[] { 1L, 1L, 35L }, ledger);
            }
        }
        finally
        {
            try { File.Delete(confirmationPath); } catch { }
        }
    }

    [Theory]
    [InlineData("crash_kill9_before_trigger_transaction_complete", 0)]
    [InlineData("crash_kill9_after_trigger_transaction_complete", 1)]
    [InlineData("crash_kill9_advanced_trigger_between_tables", 0)]
    [InlineData("crash_kill9_advanced_trigger_before_complete", 0)]
    [InlineData("crash_kill9_advanced_trigger_after_complete", 1)]
    public void crash_kill9_triggerCompletionBoundary_ReopenSeesConsistentPair(string scenario, int expectedRows)
    {
        string root = RunKillScenario(scenario, TimeSpan.Zero);
        for (int reopen = 0; reopen < 2; reopen++)
        {
            using var database = Tsdb.Open(MakeOptions(root));
            foreach (string table in new[] { "orders", "audit_outbox" })
                Assert.Equal(expectedRows, Assert.IsType<SelectExecutionResult>(
                    SqlExecutor.Execute(database, $"SELECT * FROM {table}")).Rows.Count);
            if (expectedRows != 0 && scenario.Contains("advanced", StringComparison.Ordinal))
            {
                Assert.Equal(new object?[] { 11L, "NEW" }, Assert.IsType<SelectExecutionResult>(
                    SqlExecutor.Execute(database, "SELECT id, status FROM orders")).Rows[0]);
                Assert.Equal(new object?[] { 11L, 11L }, Assert.IsType<SelectExecutionResult>(
                    SqlExecutor.Execute(database, "SELECT event_id, order_id FROM audit_outbox")).Rows[0]);
            }
        }
    }

    [Theory]
    [InlineData("crash_kill9_deferred_trigger_between_tables", 0)]
    [InlineData("crash_kill9_deferred_trigger_before_complete", 0)]
    [InlineData("crash_kill9_deferred_trigger_after_complete", 1)]
    public void crash_kill9_deferredTriggerCommit_ReopenSeesConsistentFinalState(string scenario, int expectedRows)
    {
        string root = RunKillScenario(scenario, TimeSpan.Zero);
        VerifyRecoveredState();
        VerifyRecoveredState();

        void VerifyRecoveredState()
        {
            using var database = Tsdb.Open(MakeOptions(root));
            var orders = Assert.IsType<SelectExecutionResult>(
                SqlExecutor.Execute(database, "SELECT id, status FROM orders"));
            var audit = Assert.IsType<SelectExecutionResult>(
                SqlExecutor.Execute(database, "SELECT event_id, order_id FROM audit_outbox"));
            Assert.Equal(expectedRows, orders.Rows.Count);
            Assert.Equal(expectedRows, audit.Rows.Count);
            var trigger = database.Routines.TryGetTrigger("orders_audit");
            Assert.NotNull(trigger);
            Assert.True(trigger.IsConstraint);
            Assert.True(trigger.InitiallyDeferred);
            if (expectedRows == 1)
            {
                Assert.Equal(new object?[] { 1L, "ready" }, orders.Rows[0]);
                Assert.Equal(new object?[] { 1L, 1L }, audit.Rows[0]);
            }
        }
    }

    [Fact]
    public void crash_kill9_deferredTriggerBeforeCommit_ReopenDiscardsQueuedSourceAndAction()
    {
        string root = RunKillScenario("crash_kill9_deferred_trigger_before_commit", TimeSpan.Zero);
        Assert.Equal("deferred-event-queued-before-commit", File.ReadAllText(
            Path.Combine(root, "crash_kill9_deferred_trigger_before_commit.ready")));
        VerifyRecoveredState();
        VerifyRecoveredState();

        void VerifyRecoveredState()
        {
            using var database = Tsdb.Open(MakeOptions(root));
            Assert.Empty(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(database, "SELECT * FROM orders")).Rows);
            Assert.Empty(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(database, "SELECT * FROM audit_outbox")).Rows);
            Assert.True(database.Routines.TryGetTrigger("orders_audit")!.InitiallyDeferred);
        }
    }

    [Fact]
    public async Task crash_kill9_outboxDeliveryBeforeAck_ReopenRedeliversSameEventAndPersistsAcknowledgement()
    {
        string root = RunKillScenario("crash_kill9_outbox_delivery_before_ack", TimeSpan.Zero);
        Assert.Equal("outbox-delivered-before-ack", File.ReadAllText(
            Path.Combine(root, "crash_kill9_outbox_delivery_before_ack.ready")));
        string deliveredId = File.ReadAllText(Path.Combine(root, "outbox-delivered.txt"));
        Assert.Equal("crash-stable-event", deliveredId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var database = Tsdb.Open(MakeOptions(root)))
        {
            Assert.Single(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(database, "SELECT * FROM orders")).Rows);
            var pending = Assert.Single(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(database,
                "SELECT event_id, state, attempts, lease_token, lease_until, completed_at FROM sql_outbox")).Rows);
            Assert.Equal(deliveredId, pending[0]);
            Assert.Equal("leased", pending[1]);
            Assert.Equal(1L, pending[2]);
            Assert.NotEmpty(Assert.IsType<string>(pending[3]));
            long leaseUntil = Assert.IsType<long>(pending[4]);
            Assert.True(leaseUntil > 0);
            Assert.Equal(0L, pending[5]);

            var clock = new CrashOutboxClock(DateTimeOffset.FromUnixTimeMilliseconds(checked(leaseUntil + 1)));
            var worker = new SqlOutboxWorker(database,
                new SqlOutboxWorkerOptions { BatchTimeout = TimeSpan.FromSeconds(5) }, clock);
            int deliveryCount = 0;
            SqlOutboxBatchResult result = await worker.ProcessBatchAsync((message, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Assert.Equal(deliveredId, message.EventId);
                Assert.Equal("orders", message.Topic);
                Assert.Equal("local-delivery", message.Payload);
                Assert.Equal(2, message.Attempt);
                deliveryCount++;
                return ValueTask.CompletedTask;
            }, deadline.Token).WaitAsync(deadline.Token);
            Assert.Equal(1, deliveryCount);
            Assert.Equal(1, result.Claimed);
            Assert.Equal(1, result.Delivered);
            Assert.Equal(0, result.LeaseLost);
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        var confirmed = Assert.Single(Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(reopened,
            "SELECT event_id, state, attempts, lease_token, lease_until, completed_at FROM sql_outbox")).Rows);
        Assert.Equal(deliveredId, confirmed[0]);
        Assert.Equal("done", confirmed[1]);
        Assert.Equal(2L, confirmed[2]);
        Assert.Equal(string.Empty, confirmed[3]);
        Assert.Equal(0L, confirmed[4]);
        Assert.True(Assert.IsType<long>(confirmed[5]) > 0);
    }

    [Fact]
    public void crash_kill9_graph_batch_during_fsync_ReopenSeesOnlyCompletePreOrPostState()
    {
        string root = RunKillScenario(
            "crash_kill9_graph_batch_during_fsync",
            TimeSpan.Zero);

        using var database = Tsdb.Open(MakeOptions(root));
        GraphStore store = database.Graphs.Open("crash-graph");
        GraphInvariantReport report = GraphInvariantChecker.Check(store);

        Assert.True(report.IsComplete);
        Assert.True(
            report.IsValid,
            string.Join(Environment.NewLine, report.Issues.Select(static issue => issue.Message)));
        KvEntry? requestMarker = store.Keyspace.GetEntry(GraphKeyCodec.EncodeTransactionRequest(
            Guid.Parse("34600000-0000-0000-0000-000000000001")));
        if (requestMarker is null)
        {
            Assert.Equal(0, report.VertexCount);
            Assert.Equal(0, report.EdgeCount);
            Assert.Equal(0, report.OutgoingAdjacencyCount);
            Assert.Equal(0, report.IncomingAdjacencyCount);
            Assert.Equal(0, report.LabelIndexCount);
            Assert.Equal(0, report.PropertyIndexCount);
            Assert.Null(report.HighWater.VertexId);
            Assert.Null(report.HighWater.EdgeId);
            Assert.Null(report.HighWater.LabelId);
            Assert.Null(report.HighWater.PropertyId);
        }
        else
        {
            Assert.Equal(2, report.VertexCount);
            Assert.Equal(1, report.EdgeCount);
            Assert.Equal(1, report.OutgoingAdjacencyCount);
            Assert.Equal(1, report.IncomingAdjacencyCount);
            Assert.Equal(3, report.LabelIndexCount);
            Assert.Equal(1_536, report.PropertyIndexCount);
            Assert.Equal(2, report.HighWater.VertexId);
            Assert.Equal(10, report.HighWater.EdgeId);
            Assert.Equal(3, report.HighWater.LabelId);
            Assert.Equal(512, report.HighWater.PropertyId);

            using GraphReadSession read = store.BeginRead();
            GraphVertex vertex = Assert.Single(read.SeekVertices(
                new LabelId(1),
                1,
                GraphPropertyValue.FromString("source:0:" + new string('x', 256))).ReadNextPage());
            Assert.Equal(new GraphElementId(1), vertex.Id);
            Assert.Single(read.Expand(new GraphElementId(1), GraphDirection.Outgoing).ReadNextPage());
            GraphPath path = Assert.IsType<GraphPath>(read.ShortestPath(
                new GraphElementId(1),
                new GraphElementId(2),
                options: new GraphTraversalOptions { MaxDepth = 1 }));
            Assert.Equal(1, path.Depth);
            GraphIndexRebuildResult rebuild = store.RebuildIndexes();
            Assert.Equal(0, rebuild.RemovedEntries);
            Assert.Equal(0, rebuild.RepairedEntries);
        }
    }

    [Fact]
    public void GraphManager_CrossProcessLifecycleLease_RejectsConcurrentOwnerAndReopensAfterTermination()
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, "graph-manager-lifecycle-lease.ready");

        using Process process = StartChild("hold_graph_manager_lifecycle_lease", root, readyFile);
        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.Equal("graph-manager-lease-acquired", File.ReadAllText(readyFile));

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var contender = new GraphManager(root, KvOptions.Default);
            });
            Assert.Contains("另一个进程", error.Message, StringComparison.Ordinal);
            Assert.False(process.HasExited);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }

        using var reopened = new GraphManager(root, KvOptions.Default);
        Assert.Empty(reopened.Catalog.Snapshot());
    }

    /// <summary>
    /// 数据库根目录租约必须跨进程阻止第二个 <see cref="Tsdb"/> 实例进入恢复路径；
    /// 持有者被终止后，操作系统释放文件租约，下一实例可以重新打开同一根目录。
    /// </summary>
    [Fact]
    public void Tsdb_CrossProcessRootDirectoryLease_RejectsConcurrentOwnerAndReopensAfterTermination()
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, "tsdb-root-directory-lease.ready");

        using Process process = StartChild("hold_tsdb_root_directory_lease", root, readyFile);
        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.Equal("tsdb-root-directory-lease-acquired", File.ReadAllText(readyFile));

            IOException error = Assert.Throws<IOException>(() =>
            {
                using var contender = Tsdb.Open(MakeOptions(root));
            });
            Assert.Contains("另一个进程", error.Message, StringComparison.Ordinal);
            Assert.False(process.HasExited);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        Assert.Equal(root, reopened.RootDirectory);
    }

    /// <summary>
    /// 正常 <see cref="Tsdb.Dispose"/> 完成后必须立即释放跨进程根目录租约，
    /// 而不是等持有者进程退出才释放。
    /// </summary>
    [Fact]
    public void Tsdb_CrossProcessRootDirectoryLease_DisposeReleasesBeforeHolderTerminates()
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, "tsdb-root-directory-dispose-release.ready");

        using Process process = StartChild("release_tsdb_root_directory_lease_via_dispose", root, readyFile);
        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.Equal("tsdb-root-directory-lease-released-by-dispose", File.ReadAllText(readyFile));

            using var reopened = Tsdb.Open(MakeOptions(root));
            Assert.Equal(root, reopened.RootDirectory);
            Assert.False(process.HasExited);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// <see cref="Tsdb.CrashSimulationCloseWal"/> 是测试用关闭路径，也必须在返回时释放
    /// 跨进程根目录租约，确保恢复实例不会被已无资源的测试进程阻塞。
    /// </summary>
    [Fact]
    public void Tsdb_CrossProcessRootDirectoryLease_CrashSimulationCloseWalReleasesBeforeHolderTerminates()
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, "tsdb-root-directory-crash-simulation-release.ready");

        using Process process = StartChild(
            "release_tsdb_root_directory_lease_via_crash_simulation",
            root,
            readyFile);
        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.Equal("tsdb-root-directory-lease-released-by-crash-simulation", File.ReadAllText(readyFile));

            using var reopened = Tsdb.Open(MakeOptions(root));
            Assert.Equal(root, reopened.RootDirectory);
            Assert.False(process.HasExited);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CdcSpool_CrossProcessWriterLease_RejectsConcurrentOwnerAndRecoversAfterRelease(bool disposeBeforeReady)
    {
        string root = NewScenarioRoot();
        string path = Path.Combine(root, "events.log");
        string readyFile = Path.Combine(root, "cdc-lease.ready");
        using Process process = StartChild(
            disposeBeforeReady ? "release_cdc_spool_writer_lease_via_dispose" : "hold_cdc_spool_writer_lease",
            root, readyFile);
        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.False(process.HasExited);
            if (!disposeBeforeReady)
            {
                byte[] committed = File.ReadAllBytes(path);
                byte[] checkpoint = File.ReadAllBytes(path + ".checkpoint");
                Assert.ThrowsAny<IOException>(() =>
                {
                    using var rejected = new CdcEventSpool(path);
                });
                Assert.Equal(committed, File.ReadAllBytes(path));
                Assert.Equal(checkpoint, File.ReadAllBytes(path + ".checkpoint"));
                TerminateAndWait(process, TimeSpan.FromSeconds(10));
            }

            using (var recovered = new CdcEventSpool(path))
            {
                CdcEvent value = Assert.Single(await recovered.ReplayAsync());
                Assert.Equal("cdc-lease-event", value.EventId);
                Assert.Equal("owner", value.Key);
                await recovered.AcknowledgeAsync(new CdcCheckpoint(1, 1));
            }
            using var reopened = new CdcEventSpool(path);
            Assert.Empty(await reopened.ReplayAsync());
            Assert.Equal(new CdcCheckpoint(1, 1), reopened.AcknowledgedCheckpoint);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void disk_full_during_wal_append_PreservesPreviouslySyncedRecords()
    {
        string root = NewScenarioRoot();
        using (var db = Tsdb.Open(MakeOptions(root)))
        {
            db.Write(MakePoint("disk_full", 1_000L, "h", 1.0));
            Assert.Throws<IOException>(() =>
            {
                // 关闭/直接 flush 可能保留 checkpoint carrier；当前 active 始终是
                // 按 start LSN 排序后的最后一个 segment。
                var walSegments = WalSegmentLayout.Enumerate(TsdbPaths.WalDir(root));
                Assert.NotEmpty(walSegments);
                string walPath = walSegments[^1].Path;
                using var blocker = new FileStream(walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                db.Write(MakePoint("disk_full", 1_001L, "h", 2.0));
            });
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        Assert.Equal(1, QueryPointCount(reopened, "disk_full", "h"));
    }

    [Fact]
    public void oom_protection_memtable_backpressure_HardCapFlushesBeforeUnboundedGrowth()
    {
        string root = NewScenarioRoot();
        using var db = Tsdb.Open(MakeOptions(root) with
        {
            FlushPolicy = new MemTableFlushPolicy
            {
                MaxBytes = long.MaxValue,
                HardCapBytes = 1,
                MaxPoints = long.MaxValue,
                MaxAge = TimeSpan.MaxValue,
            },
        });

        for (int i = 0; i < 20; i++)
            db.Write(MakePoint("oom", 1_000L + i, "h", i));

        Assert.Equal(0L, db.MemTable.PointCount);
        Assert.True(db.Segments.SegmentCount > 0);
    }

    [Fact]
    public void power_loss_torn_record_ReopenIgnoresTornWalTail()
    {
        string root = NewScenarioRoot();
        var db = Tsdb.Open(MakeOptions(root));
        db.Write(MakePoint("torn", 1_000L, "h", 1.0));
        db.CrashSimulationCloseWal();

        // 保留未 checkpoint 的真实默认 v2 整点，再在其后追加撕裂尾；不把正常 Dispose
        // 已回收的 WAL 当作仍含数据的载体，也不把该文件夹具称作物理掉电证据。
        WalSegmentInfo? writeSegment = null;
        foreach (WalSegmentInfo segment in WalSegmentLayout.Enumerate(TsdbPaths.WalDir(root)))
        {
            using var reader = WalReader.OpenAtomicPoints(segment.Path);
            if (reader.Replay().OfType<AtomicPointRecord>().Any())
            {
                writeSegment = segment;
                break;
            }
        }

        Assert.True(writeSegment.HasValue);
        string walPath = writeSegment.Value.Path;
        using (var stream = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            stream.Write([0x42, 0x13, 0x37, 0x00, 0x7F]);

        using var reopened = Tsdb.Open(MakeOptions(root));
        Assert.Equal(1, QueryPointCount(reopened, "torn", "h"));
    }

    [Fact]
    public void power_loss_half_renamed_segment_PendingReplacementIsIgnoredOnReopen()
    {
        string root = NewScenarioRoot();
        using (var db = Tsdb.Open(MakeOptions(root)))
        {
            for (int i = 0; i < 10; i++)
                db.Write(MakePoint("half_rename", 1_000L + i, "old", i));

            db.FlushNow();
        }

        SegmentReplacementManifest.RecordPendingReplacement(root, 100, [1L]);
        File.Copy(TsdbPaths.SegmentPath(root, 1), TsdbPaths.SegmentPath(root, 100), overwrite: true);

        using var reopened = Tsdb.Open(MakeOptions(root));
        var segmentIds = reopened.Segments.Readers.Select(static reader => reader.Header.SegmentId).Order().ToArray();

        Assert.Equal([1L], segmentIds);
        Assert.Equal(10L, CountAllSegmentPoints(reopened));
    }

    private string RunKillScenario(string scenario, TimeSpan liveAfterReady)
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, $"{scenario}.ready");
        using Process process = StartChild(scenario, root, readyFile);

        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            if (scenario == "crash_kill9_during_fsync")
                Assert.Equal("first-sync-ack", File.ReadAllText(readyFile));
            Thread.Sleep(liveAfterReady);
            Assert.False(process.HasExited);
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }

        return root;
    }

    private (string Root, string ConfirmationPath) RunKillAfterCommitAcknowledgementScenario(string scenario)
    {
        string root = NewScenarioRoot();
        string readyFile = Path.Combine(root, $"{scenario}.ready");
        string confirmationPath = Path.Combine(_tempDir, $"{scenario}-{Path.GetRandomFileName()}.confirmation");
        using Process process = StartChild(scenario, root, readyFile);

        try
        {
            WaitForReady(process, readyFile, TimeSpan.FromSeconds(10));
            Assert.Equal("commit-ack-after-response", File.ReadAllText(readyFile));
            // The controlling test process owns this confirmation log; the child never writes it.
            File.WriteAllText(
                confirmationPath,
                "transfer-001|accounts.balance=65|ledger.rows=1|ledger.amount=35");
        }
        finally
        {
            TerminateAndWait(process, TimeSpan.FromSeconds(10));
        }

        return (root, confirmationPath);
    }

    private static Process StartChild(string scenario, string root, string readyFile)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(ResolveChildDll());
        startInfo.ArgumentList.Add(scenario);
        startInfo.ArgumentList.Add(root);
        startInfo.ArgumentList.Add(readyFile);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 CrashTests 子进程。");
        File.WriteAllText(Path.Combine(root, "child-process.txt"),
            $"PID={process.Id}\nStartedUtc={process.StartTime.ToUniversalTime():O}\nParent={Environment.ProcessId}\n"
            + $"Command={startInfo.FileName} {string.Join(' ', startInfo.ArgumentList)}");
        return process;
    }

    private static void TerminateAndWait(Process process, TimeSpan timeout)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
        }

        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            throw new TimeoutException($"等待 CrashTests 子进程退出超时：PID={process.Id}");
    }

    private string NewScenarioRoot()
    {
        string root = Path.Combine(_tempDir, Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        return root;
    }

    private static TsdbOptions MakeOptions(string? root = null, bool compactionEnabled = false)
        => new()
        {
            RootDirectory = root ?? Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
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
            Compaction = new CompactionPolicy { Enabled = compactionEnabled },
        };

    private static Point MakePoint(string measurement, long timestamp, string host, double value)
        => Point.Create(
            measurement,
            timestamp,
            new Dictionary<string, string> { ["host"] = host },
            new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromDouble(value) });

    private static int QueryPointCount(Tsdb db, string measurement, string host)
    {
        var entry = Assert.Single(db.Catalog.Find(measurement, new Dictionary<string, string> { ["host"] = host }));
        return db.Query.Execute(new PointQuery(entry.Id, "v", TimeRange.All)).Count();
    }

    private static long CountAllSegmentPoints(Tsdb db)
    {
        long total = 0;
        foreach (var reader in db.Segments.Readers)
        {
            foreach (var block in reader.Blocks)
                total += block.Count;
        }

        return total;
    }

    private static void WaitForReady(Process process, string readyFile, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        int maxPolls = checked((int)Math.Ceiling(timeout.TotalMilliseconds / 25) + 1);
        for (int poll = 0; poll < maxPolls && sw.Elapsed < timeout; poll++)
        {
            if (File.Exists(readyFile) && new FileInfo(readyFile).Length > 0)
                return;

            if (process.HasExited)
            {
                string stderr = process.StandardError.ReadToEnd();
                throw new InvalidOperationException($"子进程过早退出，ExitCode={process.ExitCode}，stderr={stderr}");
            }

            Thread.Sleep(25);
        }

        throw new TimeoutException($"等待子进程 ready 超时：{readyFile}");
    }

    private static string ResolveChildDll()
    {
        string baseDirectory = AppContext.BaseDirectory;
        string path = Path.Combine(baseDirectory, "SonnetDB.CrashTests.Child.dll");
        if (File.Exists(path))
            return path;

        throw new FileNotFoundException("未找到 CrashTests 子进程程序集。", path);
    }

    private sealed class CrashOutboxClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
