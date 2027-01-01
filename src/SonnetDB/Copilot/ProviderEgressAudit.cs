using SonnetDB.SemanticContent;

namespace SonnetDB.Copilot;

/// <summary>
/// provider 外发调用的脱敏审计记录。
/// 记录摘要 hash、usage、失败分类和提交状态，不记录 API key、完整 prompt、完整 response 或向量。
/// </summary>
public sealed record ProviderEgressAuditEntry(
    Guid CallId,
    DateTimeOffset StartedUtc,
    string ProviderId,
    string ProviderIdentity,
    string Operation,
    string? Model,
    int RequestBytes,
    string RequestSummaryHash,
    int? ResponseBytes,
    ProviderUsage? Usage,
    SemanticDataEgressMode EgressMode,
    string Status,
    ProviderErrorCode ErrorCode,
    ProviderSubmissionState SubmissionState,
    long DurationMilliseconds);

/// <summary>provider 外发审计写入与有界读取接口。</summary>
public interface IProviderEgressAuditSink
{
    /// <summary>写入或更新一条审计记录。</summary>
    void Record(ProviderEgressAuditEntry entry);

    /// <summary>读取最近的有界审计记录，按开始时间倒序。</summary>
    IReadOnlyList<ProviderEgressAuditEntry> Read(int limit);
}

/// <summary>进程内有界 provider 外发审计。默认容量足以支持诊断，不持久化敏感调用正文。</summary>
public sealed class InMemoryProviderEgressAuditSink : IProviderEgressAuditSink
{
    private readonly object _gate = new();
    private readonly LinkedList<ProviderEgressAuditEntry> _entries = new();
    private readonly int _capacity;

    /// <summary>创建有界审计缓存。</summary>
    public InMemoryProviderEgressAuditSink(int capacity = 2_048)
    {
        if (capacity is < 1 or > 100_000)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    /// <inheritdoc />
    public void Record(ProviderEgressAuditEntry entry)
    {
        lock (_gate)
        {
            var existing = _entries.FirstOrDefault(item => item.CallId == entry.CallId);
            if (existing is not null)
                _entries.Remove(existing);
            _entries.AddFirst(entry);
            while (_entries.Count > _capacity)
                _entries.RemoveLast();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ProviderEgressAuditEntry> Read(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        lock (_gate)
            return _entries.Take(limit).ToArray();
    }
}
