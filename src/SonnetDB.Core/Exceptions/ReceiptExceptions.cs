namespace SonnetDB.Exceptions;

/// <summary>逐项回执容量扫描未完成或已达到准入上限。</summary>
public sealed class ReceiptCapacityExceededException : Exception
{
    /// <summary>创建不含请求内容的容量错误。</summary>
    public ReceiptCapacityExceededException(string message) : base(message) { }
}

/// <summary>批次身份已经过期，禁止静默重写。</summary>
public sealed class ReceiptExpiredException : InvalidOperationException
{
    /// <summary>创建过期批次异常。</summary>
    public ReceiptExpiredException(Guid id) : base($"批次 {id:D} 已过期，禁止静默重写。") => BatchId = id;

    /// <summary>被拒绝重写的批次标识。</summary>
    public Guid BatchId { get; }
}
