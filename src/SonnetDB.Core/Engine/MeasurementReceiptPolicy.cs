namespace SonnetDB.Engine;

/// <summary>数据库级逐项回执的容量和清理预算。所有限制默认关闭。</summary>
public sealed record MeasurementReceiptPolicy
{
    /// <summary>活动及过期身份文件允许占用的最大字节数。零表示不限制。</summary>
    public long MaxBytes { get; init; }

    /// <summary>活动回执批次数上限。零表示不限制。</summary>
    public int MaxLiveBatches { get; init; }

    /// <summary>容量检查和清理每次最多扫描的文件数。超过时拒绝不确定的准入。</summary>
    public int MaxScanEntries { get; init; } = 100_000;

    /// <summary>默认关闭容量限制并使用有界扫描预算。</summary>
    public static MeasurementReceiptPolicy Default { get; } = new();

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxLiveBatches);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxScanEntries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxScanEntries, 10_000_000);
    }
}

/// <summary>逐项回执容量快照。Complete=false 表示达到扫描预算，不能据此宣称完整容量。</summary>
public sealed record ReceiptCapacitySnapshot(long Bytes, int LiveBatches, int ExpiredBatches, bool Complete);

/// <summary>回执确认、过期和清理操作的结果。</summary>
public enum ReceiptDecision
{
    /// <summary>未找到匹配的活动批次。</summary>
    Missing,
    /// <summary>已写入明确确认标记。</summary>
    Acknowledged,
    /// <summary>确认标记已经存在。</summary>
    AlreadyAcknowledged,
    /// <summary>批次身份已经过期。</summary>
    Expired,
    /// <summary>尚未满足确认或保留期条件。</summary>
    NotEligible,
}

/// <summary>逐项回执容量扫描未完成或已达到准入上限。</summary>
public sealed class ReceiptCapacityExceededException : IOException
{
    /// <summary>创建容量拒绝异常。</summary>
    /// <param name="message">不包含请求正文的错误摘要。</param>
    public ReceiptCapacityExceededException(string message) : base(message) { }
}
