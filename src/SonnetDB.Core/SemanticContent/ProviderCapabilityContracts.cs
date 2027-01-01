namespace SonnetDB.SemanticContent;

/// <summary>
/// 将一个 embedding profile 绑定到已经观察到的 provider 能力/配置快照。
/// 绑定只保存 provider 身份、快照摘要和模型合同，不保存凭据或请求正文。
/// </summary>
public sealed record ProviderCapabilityBinding
{
    /// <summary>创建空绑定，供 source-generated JSON 反序列化使用。</summary>
    public ProviderCapabilityBinding()
    {
    }

    /// <summary>创建 provider 能力绑定。</summary>
    public ProviderCapabilityBinding(
        string providerIdentity,
        string snapshotHash,
        string model,
        string revision,
        int dimensions)
    {
        ProviderIdentity = providerIdentity;
        SnapshotHash = snapshotHash;
        Model = model;
        Revision = revision;
        Dimensions = dimensions;
    }

    /// <summary>不包含凭据的 provider 稳定身份。</summary>
    public string ProviderIdentity { get; init; } = string.Empty;

    /// <summary>能力或配置快照的 SHA-256 摘要。</summary>
    public string SnapshotHash { get; init; } = string.Empty;

    /// <summary>绑定的模型标识。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>绑定的模型或预处理版本。</summary>
    public string Revision { get; init; } = string.Empty;

    /// <summary>绑定的输出维度。</summary>
    public int Dimensions { get; init; }

    /// <summary>检查两个绑定是否描述同一个 provider/model 合同。</summary>
    public bool IsCompatibleWith(ProviderCapabilityBinding? other)
        => other is not null
            && string.Equals(ProviderIdentity, other.ProviderIdentity, StringComparison.Ordinal)
            && string.Equals(SnapshotHash, other.SnapshotHash, StringComparison.Ordinal)
            && string.Equals(Model, other.Model, StringComparison.Ordinal)
            && string.Equals(Revision, other.Revision, StringComparison.Ordinal)
            && Dimensions == other.Dimensions;
}
