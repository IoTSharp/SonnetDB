using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SonnetDB.SemanticContent;

/// <summary>
/// 已从同一 RAG generation 中核对过的原文字符范围。
/// 偏移使用源文本的 UTF-16 字符偏移，结束位置为 exclusive。
/// </summary>
/// <param name="EvidenceId">由 generation、来源身份、范围和 quote hash 稳定计算的证据标识。</param>
/// <param name="SourceNodeId">当前内容图中可回读的来源节点标识。</param>
/// <param name="ChunkId">内容内的稳定分块标识。</param>
/// <param name="SourceHash">原始内容或解析快照的 hash。</param>
/// <param name="GenerationId">发布该证据的 generation 标识。</param>
/// <param name="StartOffset">原文起始 UTF-16 偏移，包含该位置。</param>
/// <param name="EndOffset">原文结束 UTF-16 偏移，不包含该位置。</param>
/// <param name="SourceLocation">可选的页、段落、表格或部件位置。</param>
/// <param name="QuotedTextHash">引用正文 UTF-8 字节的 SHA-256。</param>
/// <param name="AccessScope">可选的授权范围声明。为空表示当前调用没有独立权限快照。</param>
public sealed record RagEvidenceSpan(
    string EvidenceId,
    string SourceNodeId,
    string ChunkId,
    string SourceHash,
    string GenerationId,
    long StartOffset,
    long EndOffset,
    SemanticContentSourceLocation? SourceLocation,
    string QuotedTextHash,
    string? AccessScope);

/// <summary>
/// 一个可追溯的声明及其原文证据集合。
/// 只有包含至少一个已核对范围的声明才能作为有出处结果发布。
/// </summary>
/// <param name="ClaimId">声明的稳定标识。</param>
/// <param name="ClaimText">声明正文。</param>
/// <param name="EvidenceSpans">支撑声明的有界证据范围。</param>
/// <param name="ExtractorVersion">产生该声明的提取器或合同版本。</param>
/// <param name="ModelProfile">可选的模型 profile 标识。</param>
/// <param name="Confidence">可选的零到一置信度。它不能替代证据范围。</param>
/// <param name="Status">声明状态，例如 supported、conflicted 或 unverified。</param>
/// <param name="Diagnostics">有界诊断键值。</param>
public sealed record RagClaimEvidence(
    string ClaimId,
    string ClaimText,
    IReadOnlyList<RagEvidenceSpan> EvidenceSpans,
    string ExtractorVersion,
    string? ModelProfile,
    double? Confidence,
    string Status,
    IReadOnlyDictionary<string, string> Diagnostics);

/// <summary>
/// 创建和校验证据范围及声明的确定性帮助类。
/// </summary>
public static class RagEvidenceFactory
{
    private const int MaxIdentityCharacters = 4096;
    private const int MaxQuotedTextCharacters = 1_048_576;
    private const int MaxClaimTextCharacters = 1_048_576;
    private const int MaxClaimEvidenceSpans = 64;
    private const int MaxDiagnostics = 32;
    private const int MaxDiagnosticKeyCharacters = 256;
    private const int MaxDiagnosticValueCharacters = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// 从已经核对的正文范围创建证据。
    /// </summary>
    public static RagEvidenceSpan Create(
        string generationId,
        string sourceNodeId,
        string chunkId,
        string sourceHash,
        long startOffset,
        long endOffset,
        string quotedText,
        SemanticContentSourceLocation? sourceLocation = null,
        string? accessScope = null)
    {
        ValidateIdentity(generationId, nameof(generationId));
        ValidateIdentity(sourceNodeId, nameof(sourceNodeId));
        ValidateIdentity(chunkId, nameof(chunkId));
        ValidateIdentity(sourceHash, nameof(sourceHash));
        ValidateRange(startOffset, endOffset, nameof(startOffset));
        ArgumentNullException.ThrowIfNull(quotedText);
        if (quotedText.Length is < 1 or > MaxQuotedTextCharacters)
            throw new ArgumentOutOfRangeException(nameof(quotedText));
        if (quotedText.Length != checked((int)(endOffset - startOffset)))
            throw new ArgumentException("quotedText 长度必须等于证据范围的 UTF-16 字符数。", nameof(quotedText));
        if (accessScope is not null && accessScope.Length > MaxIdentityCharacters)
            throw new ArgumentOutOfRangeException(nameof(accessScope));

        string quotedTextHash = ComputeTextHash(quotedText);
        string evidenceId = ComputeEvidenceId(
            generationId,
            sourceNodeId,
            chunkId,
            sourceHash,
            startOffset,
            endOffset,
            quotedTextHash);
        return new(
            evidenceId,
            sourceNodeId,
            chunkId,
            sourceHash,
            generationId,
            startOffset,
            endOffset,
            sourceLocation,
            quotedTextHash,
            accessScope);
    }

    /// <summary>
    /// 在 chunk 的已知源文本范围内切出并创建证据。
    /// </summary>
    public static RagEvidenceSpan CreateForChunk(
        string generationId,
        string sourceNodeId,
        string chunkId,
        string sourceHash,
        string chunkText,
        long? chunkStartOffset,
        long? chunkEndOffset,
        long startOffset,
        long endOffset,
        SemanticContentSourceLocation? sourceLocation = null,
        string? accessScope = null)
    {
        ArgumentNullException.ThrowIfNull(chunkText);
        if (chunkText.Length is < 1 or > MaxQuotedTextCharacters)
            throw new ArgumentOutOfRangeException(nameof(chunkText));
        if (chunkStartOffset is not { } chunkStart || chunkEndOffset is not { } chunkEnd)
            throw new InvalidOperationException("chunk 没有完整的源文本偏移，无法生成 EvidenceSpan。");
        ValidateRange(chunkStart, chunkEnd, nameof(chunkStartOffset));
        ValidateRange(startOffset, endOffset, nameof(startOffset));
        if (startOffset < chunkStart || endOffset > chunkEnd)
            throw new ArgumentOutOfRangeException(nameof(startOffset), "证据范围必须位于 chunk 的源文本范围内。");
        if (checked(chunkEnd - chunkStart) != chunkText.Length)
            throw new InvalidDataException("chunk 偏移范围与持久化正文长度不一致，拒绝生成 EvidenceSpan。");

        long relativeStart = checked(startOffset - chunkStart);
        long relativeLength = checked(endOffset - startOffset);
        if (relativeStart > chunkText.Length || relativeLength > chunkText.Length - relativeStart)
            throw new ArgumentOutOfRangeException(nameof(startOffset), "证据范围无法映射到 chunk 正文。");
        string quotedText = chunkText.Substring(
            checked((int)relativeStart),
            checked((int)relativeLength));
        return Create(
            generationId,
            sourceNodeId,
            chunkId,
            sourceHash,
            startOffset,
            endOffset,
            quotedText,
            sourceLocation,
            accessScope);
    }

    /// <summary>
    /// 以相同的 UTF-8 规则计算引用正文 hash。
    /// </summary>
    public static string ComputeTextHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(text)));
    }

    /// <summary>
    /// 校验给定正文是否与证据范围的长度和 hash 完全一致。
    /// </summary>
    public static bool MatchesQuotedText(RagEvidenceSpan evidence, string quotedText)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(quotedText);
        if (evidence.EndOffset <= evidence.StartOffset
            || quotedText.Length != evidence.EndOffset - evidence.StartOffset)
            return false;
        return string.Equals(evidence.QuotedTextHash, ComputeTextHash(quotedText), StringComparison.Ordinal);
    }

    /// <summary>
    /// 创建有界的声明证据集合。
    /// </summary>
    public static RagClaimEvidence CreateClaim(
        string claimId,
        string claimText,
        IReadOnlyList<RagEvidenceSpan> evidenceSpans,
        string extractorVersion,
        string? modelProfile = null,
        double? confidence = null,
        string status = "supported",
        IReadOnlyDictionary<string, string>? diagnostics = null)
    {
        ValidateIdentity(claimId, nameof(claimId));
        ArgumentNullException.ThrowIfNull(claimText);
        if (claimText.Length is < 1 or > MaxClaimTextCharacters)
            throw new ArgumentOutOfRangeException(nameof(claimText));
        ArgumentNullException.ThrowIfNull(evidenceSpans);
        if (evidenceSpans.Count is < 1 or > MaxClaimEvidenceSpans || evidenceSpans.Any(static span => span is null))
            throw new ArgumentException("声明必须包含 1 至 64 个非空 EvidenceSpan。", nameof(evidenceSpans));
        ValidateIdentity(extractorVersion, nameof(extractorVersion));
        if (modelProfile is not null && modelProfile.Length > MaxIdentityCharacters)
            throw new ArgumentOutOfRangeException(nameof(modelProfile));
        if (confidence is { } value && (!double.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentOutOfRangeException(nameof(confidence));
        ValidateIdentity(status, nameof(status));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (RagEvidenceSpan span in evidenceSpans)
        {
            if (!ids.Add(span.EvidenceId))
                throw new ArgumentException("声明不能重复引用同一个 EvidenceSpan。", nameof(evidenceSpans));
        }

        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        if (diagnostics is not null)
        {
            if (diagnostics.Count > MaxDiagnostics)
                throw new ArgumentOutOfRangeException(nameof(diagnostics));
            foreach (var pair in diagnostics)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Key.Length > MaxDiagnosticKeyCharacters
                    || pair.Value is null
                    || pair.Value.Length > MaxDiagnosticValueCharacters
                    || !snapshot.TryAdd(pair.Key, pair.Value))
                {
                    throw new ArgumentException("diagnostics 的键和值超出预算或存在重复键。", nameof(diagnostics));
                }
            }
        }

        return new(
            claimId,
            claimText,
            evidenceSpans.ToArray(),
            extractorVersion,
            modelProfile,
            confidence,
            status,
            snapshot);
    }

    private static string ComputeEvidenceId(
        string generationId,
        string sourceNodeId,
        string chunkId,
        string sourceHash,
        long startOffset,
        long endOffset,
        string quotedTextHash)
    {
        string canonical = string.Concat(
            Encode(generationId),
            Encode(sourceNodeId),
            Encode(chunkId),
            Encode(sourceHash),
            Encode(startOffset.ToString(CultureInfo.InvariantCulture)),
            Encode(endOffset.ToString(CultureInfo.InvariantCulture)),
            Encode(quotedTextHash));
        return "ev_" + Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(canonical)));
    }

    private static string Encode(string value)
        => value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;

    private static void ValidateIdentity(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > MaxIdentityCharacters)
            throw new ArgumentOutOfRangeException(parameterName);
    }

    private static void ValidateRange(long startOffset, long endOffset, string parameterName)
    {
        if (startOffset < 0 || endOffset <= startOffset)
            throw new ArgumentOutOfRangeException(parameterName, "证据范围必须是非空的正向 UTF-16 区间。");
    }
}
