using Microsoft.Extensions.Logging.Abstractions;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Kv;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>验证高频短事务的终态回执不会耗尽准入配额，同时保留回滚预算和未过期终态。</summary>
public sealed class SqlTransactionRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-txn-retention-" + Guid.NewGuid().ToString("N"));

    /// <summary>8192 个已完成过期会话必须在一次有界清理后释放，不受八项回滚预算限制。</summary>
    [Fact]
    public void CompletedExpiredReceiptsDoNotExhaustTheRetainedCapacity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        AddReceipts(db, sessions, 8192, expired: true, deadline.Token);
        Assert.Equal(0, sessions.ActiveCount);
        Assert.Equal(8192, sessions.RetainedCount);
        sessions.Sweep();
        Assert.Equal(0, sessions.RetainedCount);
        Assert.True(sessions.TryCreate(db, "test", "owner", out _));
    }

    /// <summary>过期回执占满配额时，新事务可先释放一批名额，无需等待十五秒定时器。</summary>
    [Fact]
    public void FullAdmissionReclaimsOnlyABoundedBatchOfExpiredReceipts()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        AddReceipts(db, sessions, 8192, expired: true, deadline.Token);
        Assert.True(sessions.TryCreate(db, "test", "quartz", out _, cancellationToken: deadline.Token));
        Assert.Equal(1, sessions.ActiveCount);
        Assert.InRange(sessions.RetainedCount, 8192 - 128 + 1, 8192);
        sessions.Sweep();
        Assert.Equal(1, sessions.RetainedCount);
    }

    /// <summary>满额时不能挤掉仍有效的其他用户回执，取消和拒绝均不占用活动名额。</summary>
    [Fact]
    public void FullAdmissionPreservesLiveReceiptsAndRejectsWithoutLeakingSlots()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        AddReceipts(db, sessions, 8192, expired: false, deadline.Token);
        Assert.Throws<OperationCanceledException>(() =>
            sessions.TryCreate(db, "test", "quartz", out _, cancellationToken: new CancellationToken(true)));
        Assert.False(sessions.TryCreate(db, "test", "quartz", out _, cancellationToken: deadline.Token));
        Assert.Equal(0, sessions.ActiveCount);
        Assert.Equal(8192, sessions.RetainedCount);
    }

    /// <summary>请求侧只释放过期且空闲的终态，过期活动事务由定时器按回滚预算处理。</summary>
    [Fact]
    public async Task AdmissionSkipsExpiredActiveAndHeldReceipts()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        Assert.True(sessions.TryCreate(db, "test", "owner", out var active));
        active!.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var held = CreateReceipt(db, sessions);
        AddReceipts(db, sessions, 1, expired: true, deadline.Token);
        Assert.Same(held, await sessions.AcquireAsync(held.Id, db, "test", "owner", deadline.Token));
        try
        {
            held.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            sessions.ReclaimExpiredReceipts(deadline.Token);
            Assert.Equal(2, sessions.RetainedCount);
            Assert.Equal(1, sessions.ActiveCount);
            Assert.False(active.Transaction.IsCompleted);
        }
        finally { held.Gate.Release(); }
        sessions.ReclaimExpiredReceipts(deadline.Token);
        Assert.Equal(1, sessions.RetainedCount);
        sessions.Sweep();
        Assert.True(active.Transaction.IsCompleted);
        Assert.Equal(0, sessions.RetainedCount);
    }

    private static void AddReceipts(Tsdb db, SqlTransactionSessions sessions, int count, bool expired, CancellationToken token)
    {
        Assert.InRange(count, 1, 8192);
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var receipt = CreateReceipt(db, sessions);
            if (expired)
                receipt.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        }
    }

    private static SqlTransactionSessions.Session CreateReceipt(Tsdb db, SqlTransactionSessions sessions)
    {
        Assert.True(sessions.TryCreate(db, "test", "owner", out var session));
        SqlExecutor.ExecuteStatement(db, "test", new RollbackTransactionStatement(), null, session!.Transaction);
        sessions.Complete(session, "rollback");
        return session;
    }

    /// <summary>活动事务到期回滚仍每轮最多八项，终态清理不会提高活动并发上限。</summary>
    [Fact]
    public void ExpiredActiveTransactionsRetainTheRollbackBudget()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        for (int index = 0; index < 128; index++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            Assert.True(sessions.TryCreate(db, "test", "owner", out var session));
            session!.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        }
        Assert.False(sessions.TryCreate(db, "test", "owner", out _));
        sessions.Sweep();
        Assert.Equal(120, sessions.ActiveCount);
        Assert.Equal(120, sessions.RetainedCount);
    }

    /// <summary>仍在保留期内或被请求持有的终态不能提前移除，提交结果查询合同保持。</summary>
    [Fact]
    public async Task UnexpiredAndInUseTerminalReceiptsRemainAvailable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var db = OpenDatabase();
        using var sessions = new SqlTransactionSessions(NullLogger<SqlTransactionSessions>.Instance);
        Assert.True(sessions.TryCreate(db, "test", "owner", out var terminal));
        SqlExecutor.ExecuteStatement(db, "test", new RollbackTransactionStatement(), null, terminal!.Transaction);
        sessions.Complete(terminal, "rolled_back");
        sessions.Sweep();
        Assert.Equal(1, sessions.RetainedCount);
        var acquired = await sessions.AcquireAsync(terminal.Id, db, "test", "owner", deadline.Token);
        Assert.Same(terminal, acquired);
        try
        {
            terminal.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            sessions.Sweep();
            Assert.Equal(1, sessions.RetainedCount);
        }
        finally { terminal.Gate.Release(); }
        sessions.Sweep();
        Assert.Equal(0, sessions.RetainedCount);
    }

    /// <summary>建立关闭后台维护的独占测试数据库，不启动网络服务或业务任务。</summary>
    private Tsdb OpenDatabase() => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        Kv = KvOptions.Default with { ExpirerEnabled = false, CleanupEnabled = false, SyncWalOnEveryWrite = false }
    });

    /// <summary>只回收本测试创建且已关闭的固定前缀目录。</summary>
    public void Dispose()
    {
        var path = Path.GetFullPath(_root);
        if (Path.GetDirectoryName(path) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && Path.GetFileName(path).StartsWith("sonnetdb-txn-retention-", StringComparison.Ordinal)
            && Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
