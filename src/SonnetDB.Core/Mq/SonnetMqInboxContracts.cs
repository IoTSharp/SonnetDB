namespace SonnetMQ;

/// <summary>消费收件箱中的消息来源。位点按主题解释，身份由消费协议核对。</summary>
public sealed record SonnetMqInboxSource
{
    /// <summary>原消息在主题内的位点。</summary>
    public long Offset { get; init; }

    /// <summary>原消息的稳定身份，批次重组和重投不改变该值。</summary>
    public string Identity { get; init; } = string.Empty;
}

/// <summary>单条消息的业务处理状态，与持久化写入结果分别记录。</summary>
public sealed record SonnetMqInboxDecision
{
    /// <summary>业务处理对应的原消息位点。</summary>
    public long Offset { get; init; }

    /// <summary>用于核验重复投递的业务内容指纹。</summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>该消息在业务处理阶段的状态。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>本次取得执行业务动作权限的凭据。无执行权时为空标识。</summary>
    public Guid ClaimId { get; init; }
}

/// <summary>消费组的活动批次，保留原始写入请求及其与队列位点的映射。</summary>
public sealed record SonnetMqInboxBatch
{
    /// <summary>首次登记时选定的批次标识，结果未知时用于查询原请求。</summary>
    public Guid BatchId { get; init; }

    /// <summary>原始写入请求字节。</summary>
    public byte[] Payload { get; init; } = [];

    /// <summary>按请求内的顺序列出消息身份，不推断位点连续。</summary>
    public SonnetMqInboxSource[] Sources { get; init; } = [];

    /// <summary>按来源顺序保存的逐项写入结果。</summary>
    public byte[] Results { get; init; } = [];

    /// <summary>已记录的业务处理状态，按位点关联来源。</summary>
    public SonnetMqInboxDecision[] Decisions { get; init; } = [];
}

/// <summary>对指定主题和消费组执行一次收件箱操作。</summary>
public sealed record SonnetMqInboxRequest
{
    /// <summary>消费组名称。</summary>
    public string ConsumerGroup { get; init; } = string.Empty;

    /// <summary>操作名称，使用协议定义的小写形式。</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>首次启用时可绑定同实例多表写入回执库，绑定后不能切换或解除。</summary>
    public string ReceiptDatabase { get; init; } = string.Empty;

    /// <summary>本次操作校验或确认的队列位点。</summary>
    public long Offset { get; init; }

    /// <summary>本次操作对应的原始写入批次标识。</summary>
    public Guid BatchId { get; init; }

    /// <summary>首次登记时保存的原始写入请求字节。</summary>
    public byte[] Payload { get; init; } = [];

    /// <summary>与请求内容逐项对应的队列来源。</summary>
    public SonnetMqInboxSource[] Sources { get; init; } = [];

    /// <summary>本次提交的逐项写入结果。</summary>
    public byte[] Results { get; init; } = [];

    /// <summary>本次提交的业务处理决定。</summary>
    public SonnetMqInboxDecision[] Decisions { get; init; } = [];
}

/// <summary>收件箱操作结果。活动批次只随显式读取返回。</summary>
public sealed record SonnetMqInboxResponse
{
    /// <summary>服务端是否支持以 decide_ack 一次持久化跳过决定并确认连续前缀。旧服务端缺省为 false。</summary>
    public bool SupportsDecideAck { get; init; }

    /// <summary>已绑定回执库且当前 REST 服务端允许合并登记、写入和结果记录时为 true。</summary>
    public bool SupportsIngest { get; init; }

    /// <summary>当前组已由管理员切换为不可变批次与增量状态分开保存的格式 3。</summary>
    public bool Incremental { get; init; }

    /// <summary>读取与成功确认后仍有活动批次时为 true。缺失或 null 表示需先执行 read。</summary>
    public bool? HasPendingBatches { get; init; }

    /// <summary>服务端实际绑定的多表写入回执库。空字符串表示通用消费组。</summary>
    public string ReceiptDatabase { get; init; } = string.Empty;

    /// <summary>消费组下一条待确认的消息位点。</summary>
    public long NextOffset { get; init; }

    /// <summary>本次请求是否取得执行权。</summary>
    public bool Acquired { get; init; }

    /// <summary>读取时返回的活动批次。</summary>
    public SonnetMqInboxBatch[] Batches { get; init; } = [];

    /// <summary>最近一次完成确认的处理证明。</summary>
    public string LastProof { get; init; } = string.Empty;
}
