namespace SonnetDB.Contracts;

/// <summary>精确核验一个无标签序列在指定毫秒的全部可见原始点。</summary>
internal sealed record PointsAtRequest(long? Timestamp, string[]? Fields, int? Limit);
