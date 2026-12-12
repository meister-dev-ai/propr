// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Verification;

public sealed class DeterministicReviewClaimExtractorTests
{
    private static CandidateReviewFinding CreateFinding(
        string findingId,
        string message,
        string category,
        EvidenceReference? evidence = null,
        string? filePath = "src/Foo.cs",
        int? lineNumber = 12)
    {
        return new CandidateReviewFinding(
            findingId,
            new CandidateFindingProvenance(
                category == CandidateReviewFinding.CrossCuttingCategory
                    ? CandidateFindingProvenance.SynthesizedCrossCuttingOrigin
                    : CandidateFindingProvenance.PerFileCommentOrigin,
                category == CandidateReviewFinding.CrossCuttingCategory ? "synthesis" : "per_file_review",
                filePath),
            CommentSeverity.Warning,
            message,
            category,
            filePath,
            lineNumber,
            evidence);
    }

    [Fact]
    public void ExtractClaims_KnownInvariantBackedClaim_AssignsGenericCodeContractFamily()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = CreateFinding(
            "finding-001",
            "ReviewComment.Message may be null when the model omits a message.",
            CandidateReviewFinding.PerFileCommentCategory);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.ReviewCommentMessageNullableClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.CodeContractFamily, claim.ClaimFamily);
        Assert.Equal(ClaimDescriptor.LocalStage, claim.Stage);
    }

    [Fact]
    public void ExtractClaims_SymbolMissingFinding_AssignsApiUsageFamilyAndNeedsEvidence()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = CreateFinding(
            "finding-001a",
            "The helper method isCommentRelevanceEvent is missing and will fail at runtime.",
            CandidateReviewFinding.PerFileCommentCategory);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.GenericReviewAssertionClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.ApiOrSymbolUsageFamily, claim.ClaimFamily);
        Assert.Equal(ClaimDescriptor.NeedsEvidenceMode, claim.VerificationMode);
        Assert.True(claim.RequiresSymbolEvidence);
    }

    [Fact]
    public void ExtractClaims_CrossCuttingFinding_AssignsGenericCrossFileConsistencyFamily()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = CreateFinding(
            "finding-002",
            "Missing DI registration in multiple files.",
            CandidateReviewFinding.CrossCuttingCategory,
            new EvidenceReference(
                ["finding-pf-001", "finding-pf-002"],
                ["src/Foo.cs", "src/Bar.cs"],
                EvidenceReference.MissingState,
                "synthesis_payload"),
            null,
            null);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.CrossFileEvidenceRequiredClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.CrossFileConsistencyFamily, claim.ClaimFamily);
        Assert.Equal(ClaimDescriptor.PrLevelStage, claim.Stage);
        Assert.True(claim.RequiresCrossFileEvidence);
    }

    [Fact]
    public void ExtractClaims_GenericArchitectureFinding_FallsBackToClaimFamilyScaffolding()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = CreateFinding(
            "finding-003",
            "The wiring across the PR is inconsistent and may leave handlers unregistered.",
            "architecture",
            new EvidenceReference([], ["src/Foo.cs", "src/Bar.cs"], EvidenceReference.MissingState, "synthesis_payload"),
            null,
            null);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.GenericReviewAssertionClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.CrossFileConsistencyFamily, claim.ClaimFamily);
        Assert.Equal(ClaimDescriptor.PrLevelStage, claim.Stage);
    }

    [Fact]
    public void ExtractClaims_AgenticDockerRootFinding_AssignsObjectiveClaimKindAndDeterministicMode()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = new CandidateReviewFinding(
            "finding-agentic-001",
            new CandidateFindingProvenance(
                CandidateFindingProvenance.DeeperFollowUpOrigin,
                "agentic_file_investigation",
                "Dockerfile",
                evidenceSetId: "evidence-docker-001",
                requiresExplicitSupport: true,
                sourceOriginId: "task-001"),
            CommentSeverity.Warning,
            "The final Docker stage runs as root because a runtime USER directive is missing.",
            CandidateReviewFinding.PerFileCommentCategory,
            "Dockerfile",
            8);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.DockerFinalStageRootUserClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.OperationalRiskFamily, claim.ClaimFamily);
        Assert.Equal(ClaimDescriptor.DeterministicOnlyMode, claim.VerificationMode);
    }

    [Fact]
    public void ExtractClaims_AgenticGenericFinding_RequiresEvidenceInsteadOfDefaultPublish()
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = new CandidateReviewFinding(
            "finding-agentic-002",
            new CandidateFindingProvenance(
                CandidateFindingProvenance.DeeperFollowUpOrigin,
                "agentic_file_investigation",
                "src/Foo.cs",
                evidenceSetId: "evidence-generic-001",
                requiresExplicitSupport: true,
                sourceOriginId: "task-002"),
            CommentSeverity.Warning,
            "Investigate anchor-file concern: Check behavioral impact around src/Foo.cs.",
            CandidateReviewFinding.PerFileCommentCategory,
            "src/Foo.cs",
            12);

        var claims = sut.ExtractClaims(finding);

        var claim = Assert.Single(claims);
        Assert.Equal(CandidateReviewFinding.GenericReviewAssertionClaimKind, claim.ClaimKind);
        Assert.Equal(ClaimDescriptor.NeedsEvidenceMode, claim.VerificationMode);
    }

    [Theory]
    [InlineData("The loop exits before the last element is processed.", "per_file_comment", "CodeContract")]
    [InlineData("The retry loop never backs off when the call times out.", "robustness", "OperationalRisk")]
    [InlineData("ReviewComment.Message may be null when the model omits a message.", "per_file_comment", "CodeContract")]
    public void ExtractClaims_FindingRequiringEvidenceVerification_NeedsEvidenceInEveryFamily(
        string message,
        string category,
        string expectedFamily)
    {
        var sut = new DeterministicReviewClaimExtractor();
        var finding = CreateFinding("finding-inventory-001", message, category);
        var marked = new CandidateReviewFinding(
            finding.FindingId,
            finding.Provenance with { RequiresEvidenceVerification = true },
            finding.Severity,
            finding.Message,
            finding.Category,
            finding.FilePath,
            finding.LineNumber);

        var unmarkedClaim = Assert.Single(sut.ExtractClaims(finding));
        var markedClaim = Assert.Single(sut.ExtractClaims(marked));

        // Without the marker the family alone decides, and these families publish without evidence.
        Assert.Equal(ClaimDescriptor.DeterministicOnlyMode, unmarkedClaim.VerificationMode);
        Assert.Equal(ClaimDescriptor.NeedsEvidenceMode, markedClaim.VerificationMode);
        Assert.Equal(expectedFamily, markedClaim.ClaimFamily);
        Assert.Equal(unmarkedClaim.ClaimKind, markedClaim.ClaimKind);
        Assert.Equal(unmarkedClaim.RequiresCrossFileEvidence, markedClaim.RequiresCrossFileEvidence);
    }
}
