namespace SonnetMQ;

/// <summary>当前去重窗口内的发布查询结果。位点及摘要为空表示未知，不授权自动重发。</summary>
/// <param name="Topic">调用方查询的主题。</param>
/// <param name="MessageId">原始消息标识。</param>
/// <param name="Offset">保留消息的位点。</param>
/// <param name="PayloadSha256">原消息正文的 SHA-256 小写十六进制，不含消息头。</param>
public sealed record SonnetMqPublishReceipt(string Topic, string MessageId, long? Offset, string? PayloadSha256);

/// <summary>
/// 发布消息时的附加选项。
/// </summary>
/// <param name="Headers">可选消息头。</param>
public sealed record SonnetMqPublishOptions(IReadOnlyDictionary<string, string>? Headers = null);
