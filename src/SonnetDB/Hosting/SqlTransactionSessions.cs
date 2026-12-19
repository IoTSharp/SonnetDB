using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using SonnetDB.Configuration;
using SonnetDB.Engine;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Hosting;

/// <summary>为远程 ADO 轻事务保留有界、短期的服务端上下文。</summary>
internal sealed class SqlTransactionSessions : IDisposable
{
    private const int MaxSessions = 128;
    private const int MaxAdmissionInspections = 8_192;
    private const int MaxSweepRollbacks = 8;
    private const int MaxAdmissionReclaims = 128;
    private const int EmptySweepBackoffMs = 250;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TerminalRetention = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AcquireWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AdmissionSweepBudget = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    // 仅在创建、首次绑定和移除时更新。关闭逻辑连接无需扫描整个实例的回执。
    private readonly object _lifecycleSync = new();
    private readonly Dictionary<string, LinkedList<Session>> _byConnection = new(StringComparer.Ordinal);
    private bool _disposed;
    private readonly Timer _sweeper;
    private readonly ILogger<SqlTransactionSessions> _logger;
    private int _activeCount;
    private int _retainedCount;
    private int _sweepRunning;
    private int _admissionSweepRunning;
    private long _nextAdmissionSweep;
    private long _lastLimitDiagnostic;

    /// <summary>当前活动事务数，终态回执不占用该配额。</summary>
    internal int ActiveCount => Volatile.Read(ref _activeCount);

    /// <summary>当前保留的活动及终态会话总数。</summary>
    internal int RetainedCount => Volatile.Read(ref _retainedCount);

    /// <summary>本次启动所使用的活动事务和终态回执的合计容量。</summary>
    internal int MaxRetainedSessions { get; }

    /// <summary>实例容量必须能容纳全部活动事务，且不可无限扩张。</summary>
    internal static void ValidateRetainedLimit(int limit)
    {
        if (limit is < MaxSessions or > 32_768)
            throw new ArgumentOutOfRangeException(nameof(ServerOptions.SqlTransactionMaxRetainedSessions),
                "SonnetDBServer:SqlTransactionMaxRetainedSessions 必须在 128 至 32768 之间。");
    }

    /// <summary>在启动时固定容量，既有调用方未指定时沿用 8192 个名额。</summary>
    public SqlTransactionSessions(ILogger<SqlTransactionSessions> logger,
        int maxRetainedSessions = ServerOptions.DefaultSqlTransactionMaxRetainedSessions)
    {
        ValidateRetainedLimit(maxRetainedSessions);
        MaxRetainedSessions = maxRetainedSessions;
        _logger = logger;
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>保留活动和回执名额后才创建事务。满额时仅尝试回收已过期的终态，取消不占用名额。</summary>
    public bool TryCreate(Tsdb database, string databaseName, string authorization, out Session? session,
        SqlTransactionIsolationLevel isolationLevel = SqlTransactionIsolationLevel.ReadCommitted,
        string? connectionSessionId = null, CancellationToken cancellationToken = default)
    {
        session = null;
        if (RetainedCount >= MaxRetainedSessions && ActiveCount < MaxSessions)
            ReclaimExpiredReceipts(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Increment(ref _activeCount) > MaxSessions)
        {
            Interlocked.Decrement(ref _activeCount);
            ReportLimit("active");
            return false;
        }
        if (Interlocked.Increment(ref _retainedCount) > MaxRetainedSessions)
        {
            Interlocked.Decrement(ref _activeCount);
            Interlocked.Decrement(ref _retainedCount);
            ReportLimit("retained");
            return false;
        }

        var created = new Session(
            Guid.NewGuid().ToString("N"), database, databaseName, PrincipalKey(authorization),
            new SqlTransactionContext(isolationLevel), DateTimeOffset.UtcNow + Lease, connectionSessionId);
        lock (_lifecycleSync)
        {
            if (_disposed || !_sessions.TryAdd(created.Id, created))
            {
                Interlocked.Decrement(ref _activeCount);
                Interlocked.Decrement(ref _retainedCount);
                return false;
            }
            if (connectionSessionId is not null)
                BindConnection(created, connectionSessionId);
        }
        session = created;
        return true;
    }

    /// <summary>在两次定时清理之间释放到期回执。请求线程不等待会话、不执行回滚，也不占用定时清理预算。</summary>
    internal void ReclaimExpiredReceipts(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _admissionSweepRunning, 1) != 0)
            return;
        try
        {
            if (Environment.TickCount64 < _nextAdmissionSweep)
                return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            int inspected = 0;
            int reclaimed = 0;
            // 直接枚举，避免在满额时复制整个 Values 快照。未命中时限频，避免反复扫描有效回执。
            foreach (var entry in _sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (inspected++ >= Math.Min(MaxRetainedSessions, MaxAdmissionInspections) || reclaimed >= MaxAdmissionReclaims
                    || System.Diagnostics.Stopwatch.GetElapsedTime(started) >= AdmissionSweepBudget)
                    break;
                var session = entry.Value;
                if (session.Terminal is null || !session.Gate.Wait(0))
                    continue;
                try
                {
                    if (session.Terminal is not null && session.ExpiresAt <= now && session.Transaction.IsCompleted
                        && Remove(session))
                        reclaimed++;
                }
                finally
                {
                    session.Gate.Release();
                }
            }
            if (reclaimed == 0)
                _nextAdmissionSweep = Environment.TickCount64 + EmptySweepBackoffMs;
        }
        finally
        {
            Volatile.Write(ref _admissionSweepRunning, 0);
        }
    }

    public async Task<Session?> AcquireAsync(
        string id, Tsdb database, string databaseName, string authorization, CancellationToken cancellationToken,
        string? connectionSessionId = null)
    {
        if (!_sessions.TryGetValue(id, out var session)
            || !ReferenceEquals(session.Database, database)
            || !string.Equals(session.DatabaseName, databaseName, StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(
                session.PrincipalKey, PrincipalKey(authorization)))
            return null;

        if (!await session.Gate.WaitAsync(AcquireWait, cancellationToken).ConfigureAwait(false))
            throw new SqlTransactionSessionBusyException();
        if (!_sessions.TryGetValue(id, out var current) || !ReferenceEquals(current, session))
        {
            session.Gate.Release();
            return null;
        }
        if (session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            TryExpire(session);
            session.Gate.Release();
            return null;
        }
        if (session.ConnectionSessionId is null && connectionSessionId is not null)
        {
            lock (_lifecycleSync)
                BindConnection(session, connectionSessionId);
        }
        else if (!string.Equals(session.ConnectionSessionId, connectionSessionId, StringComparison.Ordinal))
        {
            session.Gate.Release();
            return null;
        }
        if (session.Terminal is null)
            session.ExpiresAt = DateTimeOffset.UtcNow + Lease;
        return session;
    }

    public void Complete(Session session, string state)
    {
        if (session.Terminal is null)
            Interlocked.Decrement(ref _activeCount);
        session.Terminal = state;
        session.ExpiresAt = DateTimeOffset.UtcNow + TerminalRetention;
    }

    /// <summary>有界扫描全部保留槽位；仅对需要回滚的活动事务限流，已完成终态不能积压到容量耗尽。</summary>
    internal void Sweep()
    {
        if (Interlocked.Exchange(ref _sweepRunning, 1) != 0)
            return;
        try
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int inspected = 0;
            int rollbacks = 0;
            int expired = 0;
            foreach (var entry in _sessions)
            {
                if (inspected++ >= MaxRetainedSessions
                    || System.Diagnostics.Stopwatch.GetElapsedTime(started) >= SweepBudget)
                    break;
                var session = entry.Value;
                if (session.ExpiresAt > DateTimeOffset.UtcNow || !session.Gate.Wait(0))
                    continue;
                try
                {
                    if (session.ExpiresAt > DateTimeOffset.UtcNow)
                        continue;
                    // 完成事务的回执移除无需存储 I/O；昂贵的回滚仍保持原八项及两秒预算。
                    if (!session.Transaction.IsCompleted)
                    {
                        if (rollbacks >= MaxSweepRollbacks)
                            continue;
                        rollbacks++;
                    }
                    TryExpire(session);
                    expired++;
                }
                finally
                {
                    session.Gate.Release();
                }
            }
            if (expired > 0)
                _logger.LogInformation("远程事务到期清理：检查 {Inspected}，处理 {Expired}，回滚候选 {Rollbacks}，当前活动 {Active}，当前保留 {Retained}。",
                    inspected, expired, rollbacks, ActiveCount, RetainedCount);
        }
        finally
        {
            Volatile.Write(ref _sweepRunning, 0);
        }
    }

    /// <summary>达到配额时每十五秒最多记录一次明确原因，避免把终态回执积压误诊为活动事务泄漏。</summary>
    private void ReportLimit(string kind)
    {
        long now = Environment.TickCount64;
        long previous = Volatile.Read(ref _lastLimitDiagnostic);
        if (now - previous < 15_000 || Interlocked.CompareExchange(ref _lastLimitDiagnostic, now, previous) != previous)
            return;
        _logger.LogWarning("远程事务准入拒绝：配额 {Kind}，当前活动 {Active}/{ActiveLimit}，当前保留 {Retained}/{RetainedLimit}。",
            kind, ActiveCount, MaxSessions, RetainedCount, MaxRetainedSessions);
    }

    /// <summary>由生命周期锁保护连接索引。每个会话最多一个节点，随会话过期同步摘除。</summary>
    private void BindConnection(Session session, string connectionSessionId)
    {
        if (!_byConnection.TryGetValue(connectionSessionId, out var bound))
            _byConnection.Add(connectionSessionId, bound = new LinkedList<Session>());
        session.ConnectionSessionId = connectionSessionId;
        session.ConnectionNode = bound.AddLast(session);
    }

    /// <summary>持有会话门闩时移除其精确实例，释放一次计数与索引，不执行存储操作。</summary>
    private bool Remove(Session session)
    {
        if (!_sessions.TryRemove(new KeyValuePair<string, Session>(session.Id, session)))
            return false;
        if (session.ConnectionNode is { } node)
        {
            lock (_lifecycleSync)
            {
                var bound = node.List!;
                bound.Remove(node);
                if (bound.Count == 0)
                    _byConnection.Remove(session.ConnectionSessionId!);
                session.ConnectionNode = null;
            }
        }
        Interlocked.Decrement(ref _retainedCount);
        if (session.Terminal is null)
            Interlocked.Decrement(ref _activeCount);
        return true;
    }

    private void Expire(Session session)
    {
        if (Remove(session) && !session.Transaction.IsCompleted)
            SqlExecutor.ExecuteStatement(session.Database, session.DatabaseName,
                new RollbackTransactionStatement(), null, session.Transaction);
    }

    private void TryExpire(Session session)
    {
        try { Expire(session); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "远程轻事务 {SessionId} 过期回滚失败。", session.Id);
        }
    }

    /// <summary>在连接租约内排空全部绑定项。零等待用于定时回收，预算不足时保留连接供下次重试。</summary>
    internal bool TryTerminateConnectionSession(string connectionSessionId, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionSessionId);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var budget = timeout == TimeSpan.Zero ? SweepBudget : timeout;
        for (int inspected = 0; inspected < MaxRetainedSessions; inspected++)
        {
            Session session;
            lock (_lifecycleSync)
            {
                if (!_byConnection.TryGetValue(connectionSessionId, out var bound))
                    return true;
                session = bound.First!.Value;
            }
            // 不持有索引锁等待门闩，避免与过期回收的门闩→索引锁顺序冲突。
            TimeSpan remaining = budget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return false;
            bool acquired = timeout == TimeSpan.Zero
                ? session.Gate.Wait(0)
                : session.Gate.Wait(remaining);
            if (!acquired)
                return false;
            try
            {
                Expire(session);
            }
            finally
            {
                session.Gate.Release();
            }
        }
        lock (_lifecycleSync)
            return !_byConnection.ContainsKey(connectionSessionId);
    }

    private static byte[] PrincipalKey(string authorization)
        => SHA256.HashData(Encoding.UTF8.GetBytes(authorization));

    public void Dispose()
    {
        lock (_lifecycleSync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _sweeper.Dispose();
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int inspected = 0;
        foreach (var entry in _sessions)
        {
            TimeSpan remaining = ShutdownBudget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (inspected++ >= MaxRetainedSessions || remaining <= TimeSpan.Zero)
                break;
            var session = entry.Value;
            // 终态无需回滚，不应因它占用关停等待预算而漏掉后面的活动事务。
            TimeSpan wait = session.Terminal is not null ? TimeSpan.Zero
                : remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5);
            if (!session.Gate.Wait(wait))
            {
                _logger.LogWarning("关闭服务时等待远程轻事务 {SessionId} 超时。", session.Id);
                continue;
            }
            try { TryExpire(session); }
            finally { session.Gate.Release(); }
        }
    }

    internal sealed class Session(
        string id, Tsdb database, string databaseName, byte[] principalKey,
        SqlTransactionContext transaction, DateTimeOffset expiresAt, string? connectionSessionId)
    {
        public string Id { get; } = id;
        public Tsdb Database { get; } = database;
        public string DatabaseName { get; } = databaseName;
        public byte[] PrincipalKey { get; } = principalKey;
        public SqlTransactionContext Transaction { get; } = transaction;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        public string? Terminal { get; set; }
        public string? ConnectionSessionId { get; set; } = connectionSessionId;
        internal LinkedListNode<Session>? ConnectionNode { get; set; }
    }
}

internal sealed class SqlTransactionSessionBusyException()
    : TimeoutException("等待远程轻事务会话准入超时。");
