using SonnetDB.SemanticContent;
using Xunit;

namespace SonnetDB.Core.Tests.SemanticContent;

public sealed class RagEvidenceContractsTests
{
    [Fact]
    public void CreateForChunk_CreatesStableRangeAndVerifiableQuoteHash()
    {
        const string text = "abcdef";

        RagEvidenceSpan first = RagEvidenceFactory.CreateForChunk(
            "generation-1",
            "node-1",
            "chunk-1",
            "source-hash",
            text,
            chunkStartOffset: 100,
            chunkEndOffset: 106,
            startOffset: 101,
            endOffset: 104,
            new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, "manual.md", paragraphNumber: 2));
        RagEvidenceSpan second = RagEvidenceFactory.CreateForChunk(
            "generation-1",
            "node-1",
            "chunk-1",
            "source-hash",
            text,
            chunkStartOffset: 100,
            chunkEndOffset: 106,
            startOffset: 101,
            endOffset: 104,
            new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, "manual.md", paragraphNumber: 2));

        Assert.Equal("bcd", Assert.IsType<string>(text.Substring(1, 3)));
        Assert.Equal(first, second);
        Assert.StartsWith("ev_", first.EvidenceId, StringComparison.Ordinal);
        Assert.Equal(101, first.StartOffset);
        Assert.Equal(104, first.EndOffset);
        Assert.True(RagEvidenceFactory.MatchesQuotedText(first, "bcd"));
        Assert.False(RagEvidenceFactory.MatchesQuotedText(first, "bcx"));
        Assert.Equal(RagEvidenceFactory.ComputeTextHash("bcd"), first.QuotedTextHash);
    }

    [Fact]
    public void CreateForChunk_RejectsMissingOrInconsistentSourceOffsets()
    {
        Assert.Throws<InvalidOperationException>(() => RagEvidenceFactory.CreateForChunk(
            "generation-1", "node-1", "chunk-1", "source-hash", "abc", null, 3, 0, 1));
        Assert.Throws<InvalidDataException>(() => RagEvidenceFactory.CreateForChunk(
            "generation-1", "node-1", "chunk-1", "source-hash", "abc", 0, 4, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RagEvidenceFactory.CreateForChunk(
            "generation-1", "node-1", "chunk-1", "source-hash", "abc", 0, 3, 2, 4));
    }

    [Fact]
    public void CreateClaim_RequiresDistinctEvidenceAndBoundedConfidence()
    {
        RagEvidenceSpan evidence = RagEvidenceFactory.Create(
            "generation-1", "node-1", "chunk-1", "source-hash", 0, 3, "abc");

        RagClaimEvidence claim = RagEvidenceFactory.CreateClaim(
            "claim-1",
            "The source contains abc.",
            [evidence],
            "extractor-v1",
            confidence: 0.9,
            diagnostics: new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = "deterministic" });

        Assert.Equal("claim-1", claim.ClaimId);
        Assert.Equal("supported", claim.Status);
        Assert.Equal(0.9, claim.Confidence);
        Assert.Single(claim.EvidenceSpans);
        Assert.Equal("deterministic", claim.Diagnostics["mode"]);

        Assert.Throws<ArgumentException>(() => RagEvidenceFactory.CreateClaim(
            "claim-2", "duplicate", [evidence, evidence], "extractor-v1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => RagEvidenceFactory.CreateClaim(
            "claim-3", "invalid confidence", [evidence], "extractor-v1", confidence: 1.1));
    }
}
