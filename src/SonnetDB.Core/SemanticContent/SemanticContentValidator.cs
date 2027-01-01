namespace SonnetDB.SemanticContent;

/// <summary>
/// Semantic Content 合同校验器。
/// 该校验器只验证确定性的元数据和引用，不读取对象内容，也不调用 embedding provider。
/// </summary>
public static class SemanticContentValidator
{
    /// <summary>
    /// 校验内容清单及其结构不变量。
    /// </summary>
    /// <param name="manifest">待校验的内容清单。</param>
    /// <param name="profiles">可选的 profile 注册表；提供时会校验 profile 引用和模态兼容性。</param>
    /// <returns>结构化校验结果。</returns>
    public static SemanticContentValidationResult Validate(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles = null)
        => Validate(manifest, profiles, CancellationToken.None);

    internal static SemanticContentValidationResult Validate(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        var failures = new List<SemanticContentValidationFailure>();

        if (manifest.SchemaVersion <= 0)
            Add(failures, "schemaVersion", "positive", "schemaVersion 必须大于 0。");
        if (string.IsNullOrWhiteSpace(manifest.Id))
            Add(failures, "id", "required", "内容清单 id 不能为空。");
        if (manifest.ObjectRef is null)
        {
            Add(failures, "objectRef", "required", "内容清单必须引用原始对象。");
        }
        else
        {
            ValidateObjectReference(manifest.ObjectRef, failures, "objectRef");
        }

        if (string.IsNullOrWhiteSpace(manifest.ContentHash))
            Add(failures, "contentHash", "required", "contentHash 不能为空。");
        if (!IsMimeType(manifest.MimeType))
            Add(failures, "mimeType", "format", "mimeType 必须包含非空的 type/subtype。");
        if (!Enum.IsDefined(manifest.Modality) || manifest.Modality == SemanticContentModality.Unknown)
            Add(failures, "modality", "enum", "modality 必须是受支持的模态。");
        if (manifest.SizeBytes < 0)
            Add(failures, "sizeBytes", "minimum", "sizeBytes 不能为负数。");

        ValidateState(manifest.IndexState, failures, "indexState");
        foreach (SemanticContentValidationFailure failure in RagMetadataContract.Validate(
            manifest.SourceMetadata,
            manifest))
        {
            Add(failures, failure.Path, failure.Rule, failure.Message);
        }
        ValidateChunks(manifest.Chunks, failures, cancellationToken);
        ValidateSegments(manifest.Segments, failures, cancellationToken);
        ValidateBindings(manifest, profiles, failures, cancellationToken);

        if (manifest.CreatedUtc != default
            && manifest.UpdatedUtc != default
            && manifest.UpdatedUtc < manifest.CreatedUtc)
        {
            Add(failures, "updatedUtc", "ordering", "updatedUtc 不能早于 createdUtc。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return failures.Count == 0
            ? SemanticContentValidationResult.Valid
            : new SemanticContentValidationResult(false, failures.AsReadOnly());
    }

    /// <summary>
    /// 校验清单，失败时抛出带有结构化路径信息的 <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="manifest">待校验的内容清单。</param>
    /// <param name="profiles">可选的 profile 注册表。</param>
    public static void ValidateOrThrow(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles = null)
        => ValidateOrThrow(manifest, profiles, CancellationToken.None);

    internal static void ValidateOrThrow(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles,
        CancellationToken cancellationToken)
    {
        var result = Validate(manifest, profiles, cancellationToken);
        if (result.IsValid)
            return;

        var messages = new string[result.Failures.Count];
        for (int index = 0; index < messages.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SemanticContentValidationFailure failure = result.Failures[index];
            messages[index] = $"[{failure.Path}] {failure.Rule}: {failure.Message}";
        }

        string message = string.Join(" ", messages);
        cancellationToken.ThrowIfCancellationRequested();
        throw new ArgumentException(message, nameof(manifest));
    }

    /// <summary>
    /// 校验单个 embedding profile。
    /// </summary>
    /// <param name="profile">待校验的 profile。</param>
    /// <param name="path">错误路径前缀。</param>
    /// <returns>profile 校验失败列表。</returns>
    public static IReadOnlyList<SemanticContentValidationFailure> ValidateProfile(
        EmbeddingProfile profile,
        string path = "profile")
        => ValidateProfile(profile, path, CancellationToken.None);

    private static IReadOnlyList<SemanticContentValidationFailure> ValidateProfile(
        EmbeddingProfile profile,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        var failures = new List<SemanticContentValidationFailure>();
        if (string.IsNullOrWhiteSpace(profile.Id))
            Add(failures, path + ".id", "required", "profile id 不能为空。");
        if (string.IsNullOrWhiteSpace(profile.Provider))
            Add(failures, path + ".provider", "required", "provider 不能为空。");
        if (string.IsNullOrWhiteSpace(profile.Model))
            Add(failures, path + ".model", "required", "model 不能为空。");
        if (string.IsNullOrWhiteSpace(profile.Revision))
            Add(failures, path + ".revision", "required", "revision 不能为空。");
        if (profile.Dimensions <= 0)
            Add(failures, path + ".dimensions", "positive", "dimensions 必须大于 0。");
        if (!Enum.IsDefined(profile.Metric))
            Add(failures, path + ".metric", "enum", "metric 不是受支持的距离度量。");
        if (!Enum.IsDefined(profile.Normalization))
            Add(failures, path + ".normalization", "enum", "normalization 不是受支持的归一化方式。");
        int supportedModalityCount = profile.SupportedModalities.Count;
        if (supportedModalityCount == 0)
            Add(failures, path + ".supportedModalities", "required", "至少声明一个支持的模态。");
        else
        {
            var seen = new HashSet<SemanticContentModality>();
            for (var i = 0; i < supportedModalityCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var modality = profile.SupportedModalities[i];
                if (!Enum.IsDefined(modality) || modality == SemanticContentModality.Unknown)
                    Add(failures, $"{path}.supportedModalities[{i}]", "enum", "模态值非法。");
                else if (!seen.Add(modality))
                    Add(failures, $"{path}.supportedModalities[{i}]", "unique", "模态不能重复。");
            }
        }

        if (!Enum.IsDefined(profile.DataEgressPolicy.Mode))
            Add(failures, path + ".dataEgressPolicy.mode", "enum", "外发模式非法。");
        if (profile.DataEgressPolicy.Mode != SemanticDataEgressMode.LocalOnly
            && string.IsNullOrWhiteSpace(profile.DataEgressPolicy.Target))
        {
            Add(failures, path + ".dataEgressPolicy.target", "required", "非本地外发模式必须指定 target。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return failures.AsReadOnly();
    }

    private static void ValidateObjectReference(
        SemanticObjectReference reference,
        ICollection<SemanticContentValidationFailure> failures,
        string path)
    {
        if (string.IsNullOrWhiteSpace(reference.Bucket))
            Add(failures, path + ".bucket", "required", "bucket 不能为空。");
        if (string.IsNullOrWhiteSpace(reference.Key))
            Add(failures, path + ".key", "required", "key 不能为空。");
        if (string.IsNullOrWhiteSpace(reference.VersionId)
            && string.IsNullOrWhiteSpace(reference.ETag))
        {
            Add(failures, path, "identity", "objectRef 至少需要 versionId 或 eTag。");
        }
    }

    private static void ValidateState(
        SemanticIndexStateInfo? state,
        ICollection<SemanticContentValidationFailure> failures,
        string path)
    {
        if (state is null)
        {
            Add(failures, path, "required", "indexState 不能为空。");
            return;
        }

        if (!Enum.IsDefined(state.State))
            Add(failures, path + ".state", "enum", "indexState.state 非法。");
        if (state.Attempt < 0)
            Add(failures, path + ".attempt", "minimum", "attempt 不能为负数。");
        if (state.State == SemanticIndexState.Failed && string.IsNullOrWhiteSpace(state.LastError))
            Add(failures, path + ".lastError", "required", "failed 状态必须保留 lastError。");
        if (state.State != SemanticIndexState.Failed && !string.IsNullOrWhiteSpace(state.LastError))
            Add(failures, path + ".lastError", "state", "非 failed 状态不能携带 lastError。");
    }

    private static void ValidateChunks(
        IReadOnlyList<SemanticContentChunk>? chunks,
        ICollection<SemanticContentValidationFailure> failures,
        CancellationToken cancellationToken)
    {
        if (chunks is null)
        {
            Add(failures, "chunks", "required", "chunks 不能为 null；没有分块时使用空数组。");
            return;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        int chunkCount = chunks.Count;
        for (var i = 0; i < chunkCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            string path = $"chunks[{i}]";
            if (chunk is null)
            {
                Add(failures, path, "required", "分块不能为 null。");
                continue;
            }
            if (string.IsNullOrWhiteSpace(chunk.Id))
                Add(failures, path + ".id", "required", "分块 id 不能为空。");
            else if (!ids.Add(chunk.Id))
                Add(failures, path + ".id", "unique", "同一内容中的分块 id 不能重复。");
            if (chunk.Ordinal < 0)
                Add(failures, path + ".ordinal", "minimum", "分块 ordinal 不能为负数。");
            if (chunk.ParentSectionNumber is <= 0)
                Add(failures, path + ".parentSectionNumber", "positive", "父章节编号必须大于 0。");
            if (string.IsNullOrWhiteSpace(chunk.Text))
                Add(failures, path + ".text", "required", "分块 text 不能为空。");
            if (chunk.StartOffset is null != (chunk.EndOffset is null))
                Add(failures, path, "range", "startOffset 和 endOffset 必须同时提供或同时省略。");
            else if (chunk.StartOffset is { } start
                && chunk.EndOffset is { } end
                && (start < 0 || end <= start))
            {
                Add(failures, path, "range", "分块偏移必须满足 0 <= startOffset < endOffset。");
            }
            if (chunk.SourceLocation is not null)
                ValidateSourceLocation(chunk.SourceLocation, failures, path + ".sourceLocation");
        }
    }

    private static void ValidateSourceLocation(
        SemanticContentSourceLocation location,
        ICollection<SemanticContentValidationFailure> failures,
        string path)
    {
        if (!Enum.IsDefined(location.Kind) || location.Kind == SemanticContentSourceKind.Unknown)
            Add(failures, path + ".kind", "enum", "sourceLocation.kind 非法。");
        bool complete = location.Kind switch
        {
            SemanticContentSourceKind.Page => location.PageNumber.HasValue,
            SemanticContentSourceKind.Paragraph => location.ParagraphNumber.HasValue,
            SemanticContentSourceKind.TableCell => location.TableNumber.HasValue && location.RowNumber.HasValue
                && location.ColumnNumber.HasValue && location.ParagraphNumber.HasValue,
            SemanticContentSourceKind.SheetRow => location.PartNumber.HasValue && location.RowNumber.HasValue,
            SemanticContentSourceKind.Slide or SemanticContentSourceKind.Chapter
                or SemanticContentSourceKind.HelpTopic => location.PartNumber.HasValue,
            _ => true,
        };
        if (!complete || location.PartNumber is <= 0 || location.PageNumber is <= 0 || location.ParagraphNumber is <= 0
            || location.TableNumber is <= 0 || location.RowNumber is <= 0 || location.ColumnNumber is <= 0)
            Add(failures, path, "positive", "sourceLocation 的序号必须大于 0。");
    }

    private static void ValidateSegments(
        IReadOnlyList<SemanticContentSegment>? segments,
        ICollection<SemanticContentValidationFailure> failures,
        CancellationToken cancellationToken)
    {
        if (segments is null)
        {
            Add(failures, "segments", "required", "segments 不能为 null；没有分段时使用空数组。");
            return;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        int segmentCount = segments.Count;
        for (var i = 0; i < segmentCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = segments[i];
            string path = $"segments[{i}]";
            if (segment is null)
            {
                Add(failures, path, "required", "分段不能为 null。");
                continue;
            }
            if (string.IsNullOrWhiteSpace(segment.Id))
                Add(failures, path + ".id", "required", "分段 id 不能为空。");
            else if (!ids.Add(segment.Id))
                Add(failures, path + ".id", "unique", "同一内容中的分段 id 不能重复。");
            if (segment.Ordinal < 0)
                Add(failures, path + ".ordinal", "minimum", "分段 ordinal 不能为负数。");
            if (segment.StartMs < 0 || segment.EndMs <= segment.StartMs)
                Add(failures, path, "range", "分段时间必须满足 0 <= startMs < endMs。");
            if (segment.KeyFrameRef is not null)
                ValidateObjectReference(segment.KeyFrameRef, failures, path + ".keyFrameRef");
        }
    }

    private static void ValidateBindings(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles,
        ICollection<SemanticContentValidationFailure> failures,
        CancellationToken cancellationToken)
    {
        if (manifest.Embeddings is null)
        {
            Add(failures, "embeddings", "required", "embeddings 不能为 null；没有绑定时使用空数组。");
            return;
        }

        IReadOnlyList<SemanticEmbeddingBinding> embeddings = manifest.Embeddings;
        int embeddingCount = embeddings.Count;
        if (!string.IsNullOrWhiteSpace(manifest.EmbeddingProfileId)
            && embeddingCount == 0
            && profiles is not null
            && !profiles.ContainsKey(manifest.EmbeddingProfileId))
        {
            Add(failures, "embeddingProfileId", "reference", "embeddingProfileId 未在 profile 注册表中找到。");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < embeddingCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var binding = embeddings[i];
            string path = $"embeddings[{i}]";
            if (binding is null)
            {
                Add(failures, path, "required", "命名向量绑定不能为 null。");
                continue;
            }
            if (string.IsNullOrWhiteSpace(binding.Name))
                Add(failures, path + ".name", "required", "命名向量名称不能为空。");
            else if (!names.Add(binding.Name))
                Add(failures, path + ".name", "unique", "命名向量名称不能重复。");
            if (string.IsNullOrWhiteSpace(binding.ProfileId))
                Add(failures, path + ".profileId", "required", "命名向量必须引用 profile。");
            EmbeddingProfile? profile = null;
            if (profiles is not null
                && !string.IsNullOrWhiteSpace(binding.ProfileId)
                && !profiles.TryGetValue(binding.ProfileId, out profile))
            {
                Add(failures, path + ".profileId", "reference", "命名向量引用的 profile 不存在。");
            }
            else if (profiles is not null && profile is not null)
            {
                IReadOnlyList<SemanticContentValidationFailure> profileFailures = ValidateProfile(
                    profile,
                    path + ".profile",
                    cancellationToken);
                for (int failureIndex = 0; failureIndex < profileFailures.Count; failureIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    failures.Add(profileFailures[failureIndex]);
                }

                if (!Supports(profile, manifest.Modality, cancellationToken))
                {
                    Add(
                        failures,
                        path + ".profileId",
                        "modality",
                        $"profile '{profile.Id}' 不支持内容模态 '{manifest.Modality}'。");
                }
            }

            ValidateState(binding.IndexState, failures, path + ".indexState");
        }
    }

    private static bool Supports(
        EmbeddingProfile profile,
        SemanticContentModality modality,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SemanticContentModality> supportedModalities = profile.SupportedModalities;
        int count = supportedModalities.Count;
        for (int index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (supportedModalities[index] == modality)
                return true;
        }

        return false;
    }

    private static bool IsMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
            return false;
        int separator = mimeType.IndexOf('/');
        return separator > 0 && separator < mimeType.Length - 1
            && !mimeType.Any(char.IsWhiteSpace);
    }

    private static void Add(
        ICollection<SemanticContentValidationFailure> failures,
        string path,
        string rule,
        string message)
        => failures.Add(new SemanticContentValidationFailure(path, rule, message));
}

/// <summary>
/// Semantic Content 合同校验器的兼容名称。
/// </summary>
public static class SemanticContentContractValidator
{
    /// <summary>转发到 <see cref="SemanticContentValidator.Validate"/>。</summary>
    public static SemanticContentValidationResult Validate(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles = null)
        => SemanticContentValidator.Validate(manifest, profiles);

    /// <summary>转发到 <see cref="SemanticContentValidator.ValidateOrThrow"/>。</summary>
    public static void ValidateOrThrow(
        SemanticContentManifest manifest,
        IReadOnlyDictionary<string, EmbeddingProfile>? profiles = null)
        => SemanticContentValidator.ValidateOrThrow(manifest, profiles);
}
