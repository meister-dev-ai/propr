// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.AI;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Verification;

public sealed class CompositeReviewFindingVerifierTests
{
    [Fact]
    public async Task WhenNoEvidenceChannel_PreservesDeterministicWithhold()
    {
        var sut = CreateSut();

        // Without review tools no evidence can be gathered, so the composite keeps the conservative deterministic
        // outcome.
        var outcomes = await sut.VerifyAsync(
            [CreateWithheldWorkItem()],
            [],
            new ReviewVerificationContext(null, "source", null, null),
            CancellationToken.None);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(FinalGateDecision.SummaryOnlyDisposition, outcome.RecommendedDisposition);
        Assert.Equal(VerificationOutcome.DeterministicRulesEvaluator, outcome.EvaluatedBy);
        Assert.Equal(EvidenceJudgeDegradations.Unavailable, outcome.JudgeDegradation);
    }

    [Fact]
    public async Task WhenEvidenceConfirms_PromotesWithheldClaimToPublish()
    {
        const string anchorPath = "src/Service.cs";

        // Anchor source the evidence verifier reads; the judge then confirms the claim against it.
        var tools = Substitute.For<IReviewContextTools>();
        tools.GetFileContentAsync(anchorPath, "source", 1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns("public string Lookup(string? key)\n{\n    return _map[key].ToString();\n}");

        var judge = Substitute.For<IChatClient>();
        judge.GetResponseAsync(Arg.Any<IList<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant,
                        "{\"verdict\":\"confirmed\",\"reason\":\"line 3 dereferences a possibly-null map lookup\"}")));

        var sut = CreateSut();

        var outcomes = await sut.VerifyAsync(
            [CreateWithheldWorkItem(anchorPath)],
            [],
            new ReviewVerificationContext(tools, "source", judge, "judge-model"),
            CancellationToken.None);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(VerificationOutcome.SupportedKind, outcome.OutcomeKind);
        Assert.Equal(FinalGateDecision.PublishDisposition, outcome.RecommendedDisposition);
        Assert.Equal(VerificationOutcome.AiMicroVerifierEvaluator, outcome.EvaluatedBy);
    }

    [Fact]
    public async Task WhenJudgeRefutesClaim_DropsItWithTheSourceReason()
    {
        const string anchorPath = "src/Service.cs";

        var tools = Substitute.For<IReviewContextTools>();
        tools.GetFileContentAsync(anchorPath, "source", 1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns("public string Lookup(string key)\n{\n    return _map[key]?.ToString() ?? string.Empty;\n}");

        var judge = Substitute.For<IChatClient>();
        judge.GetResponseAsync(Arg.Any<IList<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant,
                        """
                        {"verdict":"not_confirmed","reason":"Conditional access skips ToString for a null mapped value.","confidence_evidence":{
                          "level":"low","witness":"The mapped value is null when Lookup is called.",
                          "consequence":"The method returns string.Empty without dereferencing the null value.",
                          "counterevidence":"The return statement uses conditional access and null coalescing.",
                          "assumptions":[],"all_claims_covered":true,
                          "source_quotes":[{"file_path":"src/Service.cs","quote":"return _map[key]?.ToString() ?? string.Empty;"}]}}
                        """)));

        var sut = CreateSut();

        var outcomes = await sut.VerifyAsync(
            [CreateWithheldWorkItem(anchorPath)],
            [],
            new ReviewVerificationContext(tools, "source", judge, "judge-model"),
            CancellationToken.None);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(VerificationOutcome.ContradictedKind, outcome.OutcomeKind);
        Assert.Equal(FinalGateDecision.DropDisposition, outcome.RecommendedDisposition);
        Assert.Equal(VerificationOutcome.AiMicroVerifierEvaluator, outcome.EvaluatedBy);
        Assert.True(outcome.BlocksPublication);
        Assert.Contains("Conditional access", outcome.EvidenceSummary, StringComparison.Ordinal);
    }

    private static CompositeReviewFindingVerifier CreateSut()
    {
        return new CompositeReviewFindingVerifier(
            new DeterministicLocalReviewVerifier(),
            new EvidenceBackedReviewVerifier());
    }

    private static VerificationWorkItem CreateWithheldWorkItem(string? anchorFilePath = null)
    {
        // A symbol-evidence-requiring claim is the class the deterministic verifier can only withhold
        // (NonVerifiable / SummaryOnly) because it cannot read code to substantiate it.
        var claim = new ClaimDescriptor(
            "claim-1",
            "finding-1",
            ClaimDescriptor.LocalStage,
            CandidateReviewFinding.ReviewCommentMessageNullableClaimKind,
            "The method `lookup` dereferences a value that may be null.",
            CommentSeverity.Warning,
            ClaimDescriptor.DeterministicOnlyMode,
            ClaimDescriptor.ApiOrSymbolUsageFamily,
            subjectIdentifier: "lookup",
            anchorFilePath: anchorFilePath,
            anchorLineNumber: anchorFilePath is null ? null : 3,
            requiresSymbolEvidence: true);

        return new VerificationWorkItem(
            claim,
            new CandidateFindingProvenance(CandidateFindingProvenance.PerFileCommentOrigin, "per_file_review"),
            ClaimDescriptor.LocalStage,
            VerificationWorkItem.AnchorOnlyScope,
            false);
    }
}
