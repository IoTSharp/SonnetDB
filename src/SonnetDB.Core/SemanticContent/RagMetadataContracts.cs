using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SonnetDB.SemanticContent;

/// <summary>来源内容的业务有效性状态。缺少旧字段时保持 Unknown。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RagContentValidity>))]
public enum RagContentValidity : byte
{
    /// <summary>来源没有声明有效性，或旧 generation 不包含该字段。</summary>
    Unknown = 0,
    /// <summary>来源内容通过业务校验并可参与检索。</summary>
    Valid = 1,
    /// <summary>来源内容已被业务校验标记为无效。</summary>
    Invalid = 2,
    /// <summary>来源内容超过业务有效期。</summary>
    Expired = 3,
}

/// <summary>来源内容在知识库生命周期中的删除状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RagDeletionState>))]
public enum RagDeletionState : byte
{
    /// <summary>没有声明删除状态，或旧 generation 不包含该字段。</summary>
    Unknown = 0,
    /// <summary>来源内容仍处于活动状态。</summary>
    Active = 1,
    /// <summary>来源内容已删除，不能通过当前快照返回。</summary>
    Deleted = 2,
    /// <summary>来源内容已退休，只能在显式固定的旧 generation 中回读。</summary>
    Retired = 3,
}

/// <summary>一次 RAG 查询使用的授权声明模式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RagAuthorizationSnapshotMode>))]
public enum RagAuthorizationSnapshotMode : byte
{
    /// <summary>调用方没有提供授权声明。新合同必须拒绝该模式。</summary>
    Missing = 0,
    /// <summary>调用方明确声明整个 database/stream 范围已授权。</summary>
    UnrestrictedStream = 1,
    /// <summary>调用方明确提供了允许的 chunk Document ID 集合。</summary>
    ExplicitAllowList = 2,
}

/// <summary>RAG 过滤后的执行路径。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RagSearchExecutionMode>))]
public enum RagSearchExecutionMode : byte
{
    /// <summary>没有业务过滤的精确扫描和混合融合。</summary>
    Exact = 0,
    /// <summary>在候选生成前完成授权和元数据过滤的精确路径。</summary>
    ExactFiltered = 1,
}

/// <summary>ANN 不能证明业务过滤时的可观察处理原因。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RagSearchFallbackReason>))]
public enum RagSearchFallbackReason : byte
{
    /// <summary>没有发生回退。</summary>
    None = 0,
    /// <summary>业务过滤无法由 ANN 索引证明，使用了有界精确过滤路径。</summary>
    AnnFilterUnsupportedExactFallback = 1,
}

/// <summary>
/// 知识来源的业务元数据快照。
/// 可选字段缺失时保留 null 或 Unknown，不能从来源名称猜测业务范围。
/// </summary>
public sealed record RagSourceMetadata
{
    /// <summary>创建空来源元数据，供 source-generated JSON 反序列化使用。</summary>
    public RagSourceMetadata()
    {
    }

    /// <summary>来源系统，例如 CMMS、MES 或人工知识库。</summary>
    public string? SourceSystem { get; init; }

    /// <summary>来源类型，例如 manual、ticket、alarm 或 inspection。</summary>
    public string? SourceType { get; init; }

    /// <summary>业务源对象 ID。</summary>
    public string? SourceObjectId { get; init; }

    /// <summary>业务源对象版本。</summary>
    public string? SourceVersion { get; init; }

    /// <summary>组织标识。</summary>
    public string? Organization { get; init; }

    /// <summary>站点标识。</summary>
    public string? Station { get; init; }

    /// <summary>车道标识。</summary>
    public string? Lane { get; init; }

    /// <summary>区域标识。</summary>
    public string? Region { get; init; }

    /// <summary>业务域。</summary>
    public string? BusinessDomain { get; init; }

    /// <summary>业务系统类型。</summary>
    public string? SystemType { get; init; }

    /// <summary>设备类型。</summary>
    public string? DeviceType { get; init; }

    /// <summary>业务严重度。</summary>
    public string? Severity { get; init; }

    /// <summary>业务标签集合，按 Ordinal 语义比较。</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    /// <summary>业务观察时间（UTC）。</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }

    /// <summary>业务有效区间起点（UTC，inclusive）。</summary>
    public DateTimeOffset? ValidFromUtc { get; init; }

    /// <summary>业务有效区间终点（UTC，exclusive）。</summary>
    public DateTimeOffset? ValidToUtc { get; init; }

    /// <summary>来源对象创建时间（UTC）。</summary>
    public DateTimeOffset? CreatedAtUtc { get; init; }

    /// <summary>原始对象或解析快照的内容 hash。</summary>
    public string? ContentHash { get; init; }

    /// <summary>解析器身份。</summary>
    public string? ParserId { get; init; }

    /// <summary>解析器合同版本。</summary>
    public string? ParserVersion { get; init; }

    /// <summary>版面或 layout 合同版本。</summary>
    public string? LayoutVersion { get; init; }

    /// <summary>来源内容模态。</summary>
    public SemanticContentModality Modality { get; init; }

    /// <summary>业务有效性。</summary>
    public RagContentValidity Validity { get; init; }

    /// <summary>删除生命周期状态。</summary>
    public RagDeletionState DeletionState { get; init; }

    /// <summary>原始对象引用。与清单的 ObjectRef 不一致时拒绝冻结。</summary>
    public SemanticObjectReference? OriginalObjectRef { get; init; }
}

/// <summary>
/// RAG 查询的结构化业务元数据过滤器。
/// 时间范围采用起点 inclusive、终点 exclusive 语义。
/// </summary>
public sealed record RagMetadataFilter
{
    /// <summary>来源系统精确匹配。</summary>
    public string? SourceSystem { get; init; }

    /// <summary>来源类型精确匹配。</summary>
    public string? SourceType { get; init; }

    /// <summary>业务源对象 ID 精确匹配。</summary>
    public string? SourceObjectId { get; init; }

    /// <summary>业务源对象版本精确匹配。</summary>
    public string? SourceVersion { get; init; }

    /// <summary>组织精确匹配。</summary>
    public string? Organization { get; init; }

    /// <summary>站点精确匹配。</summary>
    public string? Station { get; init; }

    /// <summary>车道精确匹配。</summary>
    public string? Lane { get; init; }

    /// <summary>区域精确匹配。</summary>
    public string? Region { get; init; }

    /// <summary>业务域精确匹配。</summary>
    public string? BusinessDomain { get; init; }

    /// <summary>业务系统类型精确匹配。</summary>
    public string? SystemType { get; init; }

    /// <summary>设备类型精确匹配。</summary>
    public string? DeviceType { get; init; }

    /// <summary>严重度精确匹配。</summary>
    public string? Severity { get; init; }

    /// <summary>标签必须全部包含。</summary>
    public IReadOnlyList<string>? TagsAll { get; init; }

    /// <summary>标签至少包含一个。</summary>
    public IReadOnlyList<string>? TagsAny { get; init; }

    /// <summary>观察时间下限（inclusive）。</summary>
    public DateTimeOffset? ObservedFromUtc { get; init; }

    /// <summary>观察时间上限（exclusive）。</summary>
    public DateTimeOffset? ObservedToUtc { get; init; }

    /// <summary>有效区间起点下限（inclusive）。</summary>
    public DateTimeOffset? ValidFromUtc { get; init; }

    /// <summary>有效区间终点上限（exclusive）。</summary>
    public DateTimeOffset? ValidToUtc { get; init; }

    /// <summary>要求来源在指定 UTC 时刻有效。</summary>
    public DateTimeOffset? ValidAtUtc { get; init; }

    /// <summary>模态精确匹配。</summary>
    public SemanticContentModality? Modality { get; init; }

    /// <summary>有效性精确匹配。</summary>
    public RagContentValidity? Validity { get; init; }

    /// <summary>删除状态精确匹配。</summary>
    public RagDeletionState? DeletionState { get; init; }

    /// <summary>兼容已有 metadata map 的全部精确匹配条件。</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// 同一 generation lease 内共享的授权快照。
/// </summary>
public sealed record RagAuthorizationSnapshot
{
    /// <summary>创建空快照，供 source-generated JSON 反序列化使用。</summary>
    public RagAuthorizationSnapshot()
    {
    }

    /// <summary>稳定授权快照 ID。</summary>
    public string SnapshotId { get; init; } = string.Empty;

    /// <summary>数据库范围。Core 只读保存该声明，不自行判定数据库权限。</summary>
    public string Database { get; init; } = string.Empty;

    /// <summary>generation stream 范围。</summary>
    public string Stream { get; init; } = string.Empty;

    /// <summary>调用方业务权限范围描述。</summary>
    public string Scope { get; init; } = string.Empty;

    /// <summary>授权声明模式。</summary>
    public RagAuthorizationSnapshotMode Mode { get; init; }

    /// <summary>显式允许的 chunk Document ID。非 allow-list 模式为空。</summary>
    public IReadOnlyList<string> AllowedDocumentIds { get; init; } = Array.Empty<string>();

    /// <summary>绑定后的 generation revision。</summary>
    public long? GenerationRevision { get; init; }

    /// <summary>授权快照捕获时间（UTC）。</summary>
    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>可选的调用方主体标识。</summary>
    public string? PrincipalId { get; init; }

    /// <summary>创建明确的整个 stream 授权快照。</summary>
    public static RagAuthorizationSnapshot ForUnrestrictedStream(
        string database,
        string stream,
        string? scope = null,
        long? generationRevision = null,
        string? snapshotId = null,
        string? principalId = null,
        DateTimeOffset? capturedAtUtc = null)
        => Create(
            database,
            stream,
            scope ?? "stream",
            RagAuthorizationSnapshotMode.UnrestrictedStream,
            Array.Empty<string>(),
            generationRevision,
            snapshotId,
            principalId,
            capturedAtUtc);

    /// <summary>创建明确的 chunk Document ID allow-list 快照，空列表表示拒绝所有内容。</summary>
    public static RagAuthorizationSnapshot ForDocumentIds(
        string database,
        string stream,
        IEnumerable<string> documentIds,
        string? scope = null,
        long? generationRevision = null,
        string? snapshotId = null,
        string? principalId = null,
        DateTimeOffset? capturedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        return Create(
            database,
            stream,
            scope ?? "document-allow-list",
            RagAuthorizationSnapshotMode.ExplicitAllowList,
            documentIds,
            generationRevision,
            snapshotId,
            principalId,
            capturedAtUtc);
    }

    /// <summary>创建缺失授权声明，用于明确拒绝新查询合同。</summary>
    public static RagAuthorizationSnapshot Missing(
        string database,
        string stream,
        string? scope = null)
        => new()
        {
            Database = database,
            Stream = stream,
            Scope = scope ?? string.Empty,
            Mode = RagAuthorizationSnapshotMode.Missing,
            CapturedAtUtc = DateTimeOffset.UtcNow,
        };

    /// <summary>把授权快照绑定到一个 generation revision。</summary>
    public RagAuthorizationSnapshot BindToGeneration(long generationRevision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationRevision);
        if (Mode == RagAuthorizationSnapshotMode.Missing)
            throw new RagAuthorizationException(
                RagAuthorizationExceptionCodes.Missing,
                "RAG 查询缺少授权快照声明。");
        if (GenerationRevision is { } existing && existing != generationRevision)
        {
            throw new RagAuthorizationException(
                RagAuthorizationExceptionCodes.GenerationConflict,
                "授权快照与请求的 generation revision 不一致。");
        }

        return this with
        {
            GenerationRevision = generationRevision,
            SnapshotId = string.IsNullOrWhiteSpace(SnapshotId)
                ? ComputeSnapshotId(this with { GenerationRevision = generationRevision })
                : SnapshotId,
        };
    }

    /// <summary>返回经过校验的 allow-list 集合。</summary>
    [JsonIgnore]
    public IReadOnlySet<string> AllowedDocumentIdSet
        => AllowedDocumentIds.ToHashSet(StringComparer.Ordinal);

    private static RagAuthorizationSnapshot Create(
        string database,
        string stream,
        string scope,
        RagAuthorizationSnapshotMode mode,
        IEnumerable<string> documentIds,
        long? generationRevision,
        string? snapshotId,
        string? principalId,
        DateTimeOffset? capturedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (!Enum.IsDefined(mode) || mode == RagAuthorizationSnapshotMode.Missing)
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (generationRevision is <= 0)
            throw new ArgumentOutOfRangeException(nameof(generationRevision));
        if (database.Length > 256 || stream.Length > 256 || scope.Length > 1024
            || snapshotId?.Length > 4096 || principalId?.Length > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(scope));
        }

        string[] ids = documentIds
            .Select(static id => id ?? throw new ArgumentException("授权 Document ID 不能为 null。"))
            .ToArray();
        if (ids.Length > 10_000)
            throw new ArgumentOutOfRangeException(nameof(documentIds));
        Array.Sort(ids, StringComparer.Ordinal);
        for (int index = 0; index < ids.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(ids[index]) || ids[index].Length > 4096
                || (index > 0 && string.Equals(ids[index - 1], ids[index], StringComparison.Ordinal)))
            {
                throw new ArgumentException("授权 Document ID 必须非空、唯一且不超过 4096 个字符。", nameof(documentIds));
            }
        }

        var result = new RagAuthorizationSnapshot
        {
            Database = database,
            Stream = stream,
            Scope = scope,
            Mode = mode,
            AllowedDocumentIds = ids,
            GenerationRevision = generationRevision,
            CapturedAtUtc = capturedAtUtc ?? DateTimeOffset.UtcNow,
            PrincipalId = principalId,
            SnapshotId = snapshotId ?? string.Empty,
        };
        return string.IsNullOrWhiteSpace(result.SnapshotId)
            ? result with { SnapshotId = ComputeSnapshotId(result) }
            : result;
    }

    private static string ComputeSnapshotId(RagAuthorizationSnapshot snapshot)
    {
        string canonical = string.Join(
            "|",
            snapshot.Database,
            snapshot.Stream,
            snapshot.Scope,
            snapshot.Mode.ToString(),
            snapshot.GenerationRevision?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            string.Join("\n", snapshot.AllowedDocumentIds));
        return "auth_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

/// <summary>绑定在同一 generation lease 上的检索快照。</summary>
public sealed record RagSearchSnapshot(
    string GenerationId,
    long GenerationRevision,
    RagAuthorizationSnapshot Authorization,
    RagMetadataFilter? MetadataFilter,
    RagSearchExecutionMode ExecutionMode,
    RagSearchFallbackReason FallbackReason);

/// <summary>RAG 授权合同的稳定错误码。</summary>
public static class RagAuthorizationExceptionCodes
{
    /// <summary>缺少授权快照声明。</summary>
    public const string Missing = "rag_authorization_missing";

    /// <summary>授权快照与 generation 不一致。</summary>
    public const string GenerationConflict = "rag_authorization_generation_conflict";

    /// <summary>多个授权输入声明不一致。</summary>
    public const string InputConflict = "rag_authorization_input_conflict";
}

/// <summary>RAG 授权边界错误。</summary>
public sealed class RagAuthorizationException : InvalidOperationException
{
    /// <summary>创建带稳定错误码的授权异常。</summary>
    public RagAuthorizationException(string code, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>稳定错误码。</summary>
    public string Code { get; }
}

/// <summary>来源元数据和查询过滤器的冻结、校验和匹配帮助类。</summary>
public static class RagMetadataContract
{
    private const int MaxStringCharacters = 4096;
    private const int MaxTags = 128;
    private const int MaxFilterItems = 64;
    private const int MaxCustomKeyCharacters = 256;
    private const int MaxCustomValueCharacters = 4096;

    /// <summary>从清单已有字段补齐可确定的来源元数据，并复制集合。</summary>
    public static RagSourceMetadata? Freeze(
        RagSourceMetadata? source,
        SemanticContentManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (source is null)
            return null;
        RagSourceMetadata value = source;
        string? contentHash = value.ContentHash ?? manifest.ContentHash;
        SemanticObjectReference? objectRef = value.OriginalObjectRef ?? manifest.ObjectRef;
        SemanticContentModality modality = value.Modality == SemanticContentModality.Unknown
            ? manifest.Modality
            : value.Modality;
        var tags = value.Tags?.ToArray() ?? Array.Empty<string>();
        return value with
        {
            ContentHash = contentHash,
            OriginalObjectRef = objectRef,
            ParserId = value.ParserId ?? manifest.ParserId,
            ParserVersion = value.ParserVersion ?? manifest.ParserVersion,
            Modality = modality,
            Tags = tags,
        };
    }

    /// <summary>校验来源元数据与清单的可验证一致性。</summary>
    public static IReadOnlyList<SemanticContentValidationFailure> Validate(
        RagSourceMetadata? metadata,
        SemanticContentManifest manifest,
        string path = "sourceMetadata")
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (metadata is null)
            return Array.Empty<SemanticContentValidationFailure>();

        var failures = new List<SemanticContentValidationFailure>();
        ValidateText(metadata.SourceSystem, path + ".sourceSystem", failures);
        ValidateText(metadata.SourceType, path + ".sourceType", failures);
        ValidateText(metadata.SourceObjectId, path + ".sourceObjectId", failures);
        ValidateText(metadata.SourceVersion, path + ".sourceVersion", failures);
        ValidateText(metadata.Organization, path + ".organization", failures);
        ValidateText(metadata.Station, path + ".station", failures);
        ValidateText(metadata.Lane, path + ".lane", failures);
        ValidateText(metadata.Region, path + ".region", failures);
        ValidateText(metadata.BusinessDomain, path + ".businessDomain", failures);
        ValidateText(metadata.SystemType, path + ".systemType", failures);
        ValidateText(metadata.DeviceType, path + ".deviceType", failures);
        ValidateText(metadata.Severity, path + ".severity", failures);
        ValidateText(metadata.ContentHash, path + ".contentHash", failures);
        ValidateText(metadata.ParserId, path + ".parserId", failures);
        ValidateText(metadata.ParserVersion, path + ".parserVersion", failures);
        ValidateText(metadata.LayoutVersion, path + ".layoutVersion", failures);
        if (metadata.ContentHash is not null
            && !string.Equals(metadata.ContentHash, manifest.ContentHash, StringComparison.Ordinal))
        {
            failures.Add(new(path + ".contentHash", "consistent", "sourceMetadata.contentHash 必须与清单 contentHash 一致。"));
        }

        if (metadata.OriginalObjectRef is not null && !Equals(metadata.OriginalObjectRef, manifest.ObjectRef))
            failures.Add(new(path + ".originalObjectRef", "consistent", "sourceMetadata.originalObjectRef 必须与清单 objectRef 一致。"));
        if (metadata.Modality != SemanticContentModality.Unknown && metadata.Modality != manifest.Modality)
            failures.Add(new(path + ".modality", "consistent", "sourceMetadata.modality 必须与清单 modality 一致。"));
        if (!Enum.IsDefined(metadata.Modality))
            failures.Add(new(path + ".modality", "enum", "sourceMetadata.modality 非法。"));
        if (!Enum.IsDefined(metadata.Validity))
            failures.Add(new(path + ".validity", "enum", "sourceMetadata.validity 非法。"));
        if (!Enum.IsDefined(metadata.DeletionState))
            failures.Add(new(path + ".deletionState", "enum", "sourceMetadata.deletionState 非法。"));
        ValidateTags(metadata.Tags, path + ".tags", failures);
        if (metadata.ValidFromUtc is { } validFrom && metadata.ValidToUtc is { } validTo && validTo <= validFrom)
            failures.Add(new(path, "ordering", "validToUtc 必须晚于 validFromUtc。"));
        return failures.AsReadOnly();
    }

    /// <summary>规范化并复制查询过滤器，空过滤器返回 null。</summary>
    public static RagMetadataFilter? Normalize(
        RagMetadataFilter? filter,
        IReadOnlyDictionary<string, string>? legacyMetadata = null)
    {
        if (filter is null && (legacyMetadata is null || legacyMetadata.Count == 0))
            return null;

        IReadOnlyDictionary<string, string>? custom = filter?.Metadata;
        if (legacyMetadata is not null && legacyMetadata.Count != 0)
        {
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            if (custom is not null)
            {
                foreach (var pair in custom)
                    merged.Add(pair.Key, pair.Value);
            }
            foreach (var pair in legacyMetadata)
            {
                if (merged.TryGetValue(pair.Key, out string? existing)
                    && !string.Equals(existing, pair.Value, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"metadata filter 的键 '{pair.Key}' 存在冲突值。", nameof(legacyMetadata));
                }
                merged[pair.Key] = pair.Value;
            }
            custom = merged;
        }

        var normalized = filter is null ? new RagMetadataFilter() : filter with { };
        normalized = normalized with
        {
            TagsAll = normalized.TagsAll?.ToArray(),
            TagsAny = normalized.TagsAny?.ToArray(),
            Metadata = custom is null ? null : new Dictionary<string, string>(custom, StringComparer.Ordinal),
        };
        ValidateFilter(normalized);
        return IsEmpty(normalized) ? null : normalized;
    }

    /// <summary>判断来源元数据和兼容 metadata map 是否满足过滤器。</summary>
    public static bool Matches(
        RagSourceMetadata? metadata,
        IReadOnlyDictionary<string, string>? legacyMetadata,
        RagMetadataFilter? filter)
    {
        if (filter is null || IsEmpty(filter))
            return true;
        if (filter.Metadata is not null)
        {
            foreach (var pair in filter.Metadata)
            {
                if (legacyMetadata is null
                    || !legacyMetadata.TryGetValue(pair.Key, out string? actual)
                    || !string.Equals(actual, pair.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        if (metadata is null)
            return !HasTypedConditions(filter);
        if (!MatchesString(filter.SourceSystem, metadata.SourceSystem)
            || !MatchesString(filter.SourceType, metadata.SourceType)
            || !MatchesString(filter.SourceObjectId, metadata.SourceObjectId)
            || !MatchesString(filter.SourceVersion, metadata.SourceVersion)
            || !MatchesString(filter.Organization, metadata.Organization)
            || !MatchesString(filter.Station, metadata.Station)
            || !MatchesString(filter.Lane, metadata.Lane)
            || !MatchesString(filter.Region, metadata.Region)
            || !MatchesString(filter.BusinessDomain, metadata.BusinessDomain)
            || !MatchesString(filter.SystemType, metadata.SystemType)
            || !MatchesString(filter.DeviceType, metadata.DeviceType)
            || !MatchesString(filter.Severity, metadata.Severity))
        {
            return false;
        }

        var tags = metadata.Tags ?? Array.Empty<string>();
        if (filter.TagsAll is not null && filter.TagsAll.Any(tag => !tags.Contains(tag, StringComparer.Ordinal)))
            return false;
        if (filter.TagsAny is not null && !filter.TagsAny.Any(tag => tags.Contains(tag, StringComparer.Ordinal)))
            return false;
        if (filter.ObservedFromUtc is { } observedFrom
            && (metadata.ObservedAtUtc is not { } observed || observed < observedFrom))
        {
            return false;
        }
        if (filter.ObservedToUtc is { } observedTo
            && (metadata.ObservedAtUtc is not { } observedUpper || observedUpper >= observedTo))
        {
            return false;
        }
        if (filter.ValidFromUtc is { } validFrom
            && (metadata.ValidFromUtc is not { } candidateFromLower || candidateFromLower < validFrom))
        {
            return false;
        }
        if (filter.ValidToUtc is { } validTo
            && (metadata.ValidToUtc is not { } candidateToUpper || candidateToUpper > validTo))
        {
            return false;
        }
        if (filter.ValidAtUtc is { } validAt
            && (metadata.ValidFromUtc is not { } candidateFromAt
                || metadata.ValidToUtc is not { } candidateToAt
                || validAt < candidateFromAt
                || validAt >= candidateToAt))
        {
            return false;
        }
        if (filter.Modality is { } modality && metadata.Modality != modality)
            return false;
        if (filter.Validity is { } validity && metadata.Validity != validity)
            return false;
        if (filter.DeletionState is { } deletionState && metadata.DeletionState != deletionState)
            return false;
        return true;
    }

    /// <summary>比较两个冻结来源元数据快照的业务字段。</summary>
    public static bool AreEquivalent(RagSourceMetadata? left, RagSourceMetadata? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        return string.Equals(left.SourceSystem, right.SourceSystem, StringComparison.Ordinal)
            && string.Equals(left.SourceType, right.SourceType, StringComparison.Ordinal)
            && string.Equals(left.SourceObjectId, right.SourceObjectId, StringComparison.Ordinal)
            && string.Equals(left.SourceVersion, right.SourceVersion, StringComparison.Ordinal)
            && string.Equals(left.Organization, right.Organization, StringComparison.Ordinal)
            && string.Equals(left.Station, right.Station, StringComparison.Ordinal)
            && string.Equals(left.Lane, right.Lane, StringComparison.Ordinal)
            && string.Equals(left.Region, right.Region, StringComparison.Ordinal)
            && string.Equals(left.BusinessDomain, right.BusinessDomain, StringComparison.Ordinal)
            && string.Equals(left.SystemType, right.SystemType, StringComparison.Ordinal)
            && string.Equals(left.DeviceType, right.DeviceType, StringComparison.Ordinal)
            && string.Equals(left.Severity, right.Severity, StringComparison.Ordinal)
            && left.Tags.SequenceEqual(right.Tags, StringComparer.Ordinal)
            && left.ObservedAtUtc == right.ObservedAtUtc
            && left.ValidFromUtc == right.ValidFromUtc
            && left.ValidToUtc == right.ValidToUtc
            && left.CreatedAtUtc == right.CreatedAtUtc
            && string.Equals(left.ContentHash, right.ContentHash, StringComparison.Ordinal)
            && string.Equals(left.ParserId, right.ParserId, StringComparison.Ordinal)
            && string.Equals(left.ParserVersion, right.ParserVersion, StringComparison.Ordinal)
            && string.Equals(left.LayoutVersion, right.LayoutVersion, StringComparison.Ordinal)
            && left.Modality == right.Modality
            && left.Validity == right.Validity
            && left.DeletionState == right.DeletionState
            && Equals(left.OriginalObjectRef, right.OriginalObjectRef);
    }

    private static bool HasTypedConditions(RagMetadataFilter filter)
        => filter.SourceSystem is not null
            || filter.SourceType is not null
            || filter.SourceObjectId is not null
            || filter.SourceVersion is not null
            || filter.Organization is not null
            || filter.Station is not null
            || filter.Lane is not null
            || filter.Region is not null
            || filter.BusinessDomain is not null
            || filter.SystemType is not null
            || filter.DeviceType is not null
            || filter.Severity is not null
            || (filter.TagsAll is not null && filter.TagsAll.Count != 0)
            || (filter.TagsAny is not null && filter.TagsAny.Count != 0)
            || filter.ObservedFromUtc is not null
            || filter.ObservedToUtc is not null
            || filter.ValidFromUtc is not null
            || filter.ValidToUtc is not null
            || filter.ValidAtUtc is not null
            || filter.Modality is not null
            || filter.Validity is not null
            || filter.DeletionState is not null;

    /// <summary>判断过滤器是否没有任何条件。</summary>
    public static bool IsEmpty(RagMetadataFilter filter)
        => filter.SourceSystem is null
            && filter.SourceType is null
            && filter.SourceObjectId is null
            && filter.SourceVersion is null
            && filter.Organization is null
            && filter.Station is null
            && filter.Lane is null
            && filter.Region is null
            && filter.BusinessDomain is null
            && filter.SystemType is null
            && filter.DeviceType is null
            && filter.Severity is null
            && (filter.TagsAll is null || filter.TagsAll.Count == 0)
            && (filter.TagsAny is null || filter.TagsAny.Count == 0)
            && filter.ObservedFromUtc is null
            && filter.ObservedToUtc is null
            && filter.ValidFromUtc is null
            && filter.ValidToUtc is null
            && filter.ValidAtUtc is null
            && filter.Modality is null
            && filter.Validity is null
            && filter.DeletionState is null
            && (filter.Metadata is null || filter.Metadata.Count == 0);

    private static void ValidateFilter(RagMetadataFilter filter)
    {
        ValidateFilterText(filter.SourceSystem, nameof(filter.SourceSystem));
        ValidateFilterText(filter.SourceType, nameof(filter.SourceType));
        ValidateFilterText(filter.SourceObjectId, nameof(filter.SourceObjectId));
        ValidateFilterText(filter.SourceVersion, nameof(filter.SourceVersion));
        ValidateFilterText(filter.Organization, nameof(filter.Organization));
        ValidateFilterText(filter.Station, nameof(filter.Station));
        ValidateFilterText(filter.Lane, nameof(filter.Lane));
        ValidateFilterText(filter.Region, nameof(filter.Region));
        ValidateFilterText(filter.BusinessDomain, nameof(filter.BusinessDomain));
        ValidateFilterText(filter.SystemType, nameof(filter.SystemType));
        ValidateFilterText(filter.DeviceType, nameof(filter.DeviceType));
        ValidateFilterText(filter.Severity, nameof(filter.Severity));
        ValidateFilterTags(filter.TagsAll, nameof(filter.TagsAll));
        ValidateFilterTags(filter.TagsAny, nameof(filter.TagsAny));
        if (filter.Metadata is not null)
        {
            if (filter.Metadata.Count > MaxFilterItems)
                throw new ArgumentOutOfRangeException(nameof(filter.Metadata));
            foreach (var pair in filter.Metadata)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > MaxCustomKeyCharacters
                    || pair.Value is null || pair.Value.Length > MaxCustomValueCharacters)
                {
                    throw new ArgumentException("metadata filter 的键和值超出预算。", nameof(filter.Metadata));
                }
            }
        }
        if (filter.ObservedFromUtc is { } observedFrom && filter.ObservedToUtc is { } observedTo && observedTo <= observedFrom)
            throw new ArgumentException("observedToUtc 必须晚于 observedFromUtc。", nameof(filter));
        if (filter.ValidFromUtc is { } validFrom && filter.ValidToUtc is { } validTo && validTo <= validFrom)
            throw new ArgumentException("validToUtc 必须晚于 validFromUtc。", nameof(filter));
        if (filter.Modality is { } modality && !Enum.IsDefined(modality))
            throw new ArgumentOutOfRangeException(nameof(filter.Modality));
        if (filter.Validity is { } validity && !Enum.IsDefined(validity))
            throw new ArgumentOutOfRangeException(nameof(filter.Validity));
        if (filter.DeletionState is { } deletionState && !Enum.IsDefined(deletionState))
            throw new ArgumentOutOfRangeException(nameof(filter.DeletionState));
    }

    private static bool MatchesString(string? expected, string? actual)
        => expected is null || string.Equals(expected, actual, StringComparison.Ordinal);

    private static void ValidateText(string? value, string path, ICollection<SemanticContentValidationFailure> failures)
    {
        if (value is not null && (value.Length == 0 || value.Length > MaxStringCharacters))
            failures.Add(new(path, "length", $"{path} 必须为空或不超过 {MaxStringCharacters} 个字符。"));
    }

    private static void ValidateTags(IReadOnlyList<string>? tags, string path, ICollection<SemanticContentValidationFailure> failures)
    {
        if (tags is null)
            return;
        if (tags.Count > MaxTags)
            failures.Add(new(path, "budget", $"{path} 不能超过 {MaxTags} 项。"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < tags.Count; index++)
        {
            string? tag = tags[index];
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 256 || !seen.Add(tag))
                failures.Add(new($"{path}[{index}]", "format", "tag 必须非空、不重复且不超过 256 个字符。"));
        }
    }

    private static void ValidateFilterText(string? value, string parameterName)
    {
        if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > MaxStringCharacters))
            throw new ArgumentException($"{parameterName} 不能为空且不能超过 {MaxStringCharacters} 个字符。", parameterName);
    }

    private static void ValidateFilterTags(IReadOnlyList<string>? values, string parameterName)
    {
        if (values is null)
            return;
        if (values.Count > MaxFilterItems)
            throw new ArgumentOutOfRangeException(parameterName);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in values)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || !seen.Add(value))
                throw new ArgumentException($"{parameterName} 的值必须非空、唯一且不超过 256 个字符。", parameterName);
        }
    }
}
