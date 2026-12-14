// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

public sealed class FileByFileReviewOrchestratorLocalVerificationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewAsync_LocalOutputLimit_RetainsScopeAndProvenanceAcrossCheckpointRecovery(bool hasMetadata)
    {
        var comment = new ReviewComment("src/Foo.cs", 10, CommentSeverity.Warning, "The lookup result may be null.");
        if (hasMetadata)
        {
            comment = comment with
            {
                OriginPassKind = nameof(ReviewPassKind.MultiPassUnion),
                OriginPassIndex = 3,
                OriginPassLens = "security",
                OriginPassShadow = true,
                OriginModelId = "existing-model",
                OriginLogicalModelName = "existing-reviewer",
                OriginSymbolName = "Execute",
                OriginSymbolKind = "Method",
                ScopeRelation = ReviewCommentScopeRelation.OutsideChange,
                SourceReadGrounding = ReviewCommentReadGrounding.NotRead,
            };
        }

        var aiCore = Substitute.For<IAiReviewCore>();
        aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewResult("Summary", [comment]));
        var verifier = Substitute.For<IReviewFindingVerifier>();
        verifier.VerifyAsync(
                Arg.Any<IReadOnlyList<VerificationWorkItem>>(), Arg.Any<IReadOnlyList<InvariantFact>>(),
                Arg.Any<ReviewVerificationContext?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<VerificationOutcome>>(
                call.Arg<IReadOnlyList<VerificationWorkItem>>().Select(item => new VerificationOutcome(
                    item.Claim.ClaimId, item.Claim.FindingId, VerificationOutcome.NonVerifiableKind,
                    FinalGateDecision.SummaryOnlyDisposition, [], [], VerificationOutcome.NoEvidence,
                    "Judge output budget exhausted.", VerificationOutcome.AiMicroVerifierEvaluator, true)
                {
                    JudgeDegradation = EvidenceJudgeDegradations.OutputLimit,
                }).ToList()));
        var recorder = CreateProtocolRecorder();
        var job = CreateJob();
        var file = new ChangedFile("src/Foo.cs", ChangeType.Edit, "return lookup(key);", "@@ -10 +10 @@\n-return old;\n+return lookup(key);");
        var pr = CreatePr(file);
        var storedResults = new List<ReviewFileResult>();
        var sut = TestFileByFileReviewOrchestrators.Create(
            aiCore, recorder, CreateJobRepository(job, storedResults), CreateSynthesisClient(),
            Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { MaxFileReviewConcurrency = 1, ModelId = "review-model" }),
            Substitute.For<ILogger<FileByFileReviewOrchestrator>>(),
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewFindingVerifier: verifier);
        var context = new ReviewSystemContext(null, [], CreateVerificationTools()) { ModelId = "review-model" };

        var result = await sut.ReviewAsync(job, pr, context, CancellationToken.None);

        var checkpoint = Assert.Single(storedResults);
        Assert.Empty(checkpoint.Comments!);
        Assert.Empty(result.Comments);
        var withheld = Assert.Single(checkpoint.WithheldFindings!);
        Assert.Equal(EvidenceJudgeDegradations.OutputLimit, withheld.ReasonCode);
        Assert.Equal(hasMetadata ? ReviewCommentScopeRelation.OutsideChange : ReviewCommentScopeRelation.OnChangedLine, withheld.Comment.ScopeRelation);
        Assert.Equal(hasMetadata ? nameof(ReviewPassKind.MultiPassUnion) : nameof(ReviewPassKind.Baseline), withheld.Comment.OriginPassKind);
        Assert.Equal(hasMetadata ? "existing-model" : "review-model", withheld.Comment.OriginModelId);
        Assert.True(withheld.Comment.ProducedWithRepositoryTools);
        if (hasMetadata)
        {
            Assert.Equal(comment with { ProducedWithRepositoryTools = true }, withheld.Comment);
        }

        Assert.Equal(withheld, Assert.Single(result.WithheldFindings));

        using var db = new MeisterProPRDbContext(new DbContextOptionsBuilder<MeisterProPRDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var converter = db.Model.FindEntityType(typeof(ReviewFileResult))!.FindProperty(nameof(ReviewFileResult.WithheldFindings))!.GetValueConverter()!;
        var storedJson = Assert.IsType<string>(converter.ConvertToProvider(checkpoint.WithheldFindings));
        var restoredEvidence = Assert.IsAssignableFrom<IReadOnlyList<WithheldReviewFinding>>(converter.ConvertFromProvider(storedJson));
        var restoredCheckpoint = new ReviewFileResult(job.Id, file.Path);
        restoredCheckpoint.MarkCompleted(checkpoint.PerFileSummary!, checkpoint.Comments!, checkpoint.ReviewedPassKeys, restoredEvidence);
        var resumedCheckpoint = ReviewFileResult.CreateResumed(job.Id, restoredCheckpoint);
        storedResults.Clear();
        storedResults.Add(resumedCheckpoint);

        var recoveredResult = await sut.ReviewAsync(job, pr, context, CancellationToken.None);

        Assert.False(resumedCheckpoint.IsCarriedForward);
        Assert.Equal(withheld, Assert.Single(resumedCheckpoint.WithheldFindings!));
        Assert.Empty(recoveredResult.Comments);
        Assert.Equal(withheld, Assert.Single(recoveredResult.WithheldFindings));
        await aiCore.Received(1).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_LocalContradictedFinding_IsBlockedBeforePersistence()
    {
        var aiCore = Substitute.For<IAiReviewCore>();
        aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewResult(
                    "summary",
                    [
                        new ReviewComment("src/Foo.cs", 10, CommentSeverity.Warning, "ReviewComment.Message may be null when the model omits a message.")
                            { OriginModelId = "producing-model" },
                        new ReviewComment("src/Foo.cs", 18, CommentSeverity.Warning, "Confirmed null dereference in ExecuteAsync."),
                    ]));

        var protocolRecorder = CreateProtocolRecorder();
        var job = CreateJob();
        var file = new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff");
        var pr = CreatePr(file);
        var storedResults = new List<ReviewFileResult>();
        var jobRepo = CreateJobRepository(job, storedResults);
        var chatClient = CreateSynthesisClient();
        var sut = TestFileByFileReviewOrchestrators.Create(
            aiCore,
            protocolRecorder,
            jobRepo,
            chatClient,
            Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { MaxFileReviewConcurrency = 1, ModelId = "test-model" }),
            Substitute.For<ILogger<FileByFileReviewOrchestrator>>(),
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewInvariantFactProviders:
            [
                new DomainReviewInvariantFactProvider(),
                new PersistenceReviewInvariantFactProvider(),
            ],
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewFindingVerifier: new CompositeReviewFindingVerifier(new DeterministicLocalReviewVerifier(), new EvidenceBackedReviewVerifier()));

        var result = await sut.ReviewAsync(job, pr, new ReviewSystemContext(null, [], CreateVerificationTools()), CancellationToken.None);

        Assert.Single(storedResults);
        Assert.Single(storedResults[0].Comments!);
        Assert.DoesNotContain(storedResults[0].Comments!, comment => comment.Message.Contains("ReviewComment.Message may be null", StringComparison.Ordinal));
        Assert.Single(result.Comments);
        Assert.Contains(result.Comments, comment => comment.Message == "Confirmed null dereference in ExecuteAsync.");
        var persistedWithheld = Assert.Single(storedResults[0].WithheldFindings!);
        Assert.Contains("ReviewComment.Message may be null", persistedWithheld.Comment.Message);
        Assert.Equal("producing-model", persistedWithheld.Comment.OriginModelId);
        Assert.Equal(persistedWithheld, Assert.Single(result.WithheldFindings));

        await protocolRecorder.Received()
            .RecordVerificationEventAsync(
                Arg.Any<Guid>(),
                Arg.Is<string>(name => name == ReviewProtocolEventNames.VerificationClaimsExtracted),
                Arg.Any<string?>(),
                Arg.Is<string?>(output => output != null && output.Contains(
                    CandidateReviewFinding.ReviewCommentMessageNullableClaimKind,
                    StringComparison.Ordinal)),
                Arg.Is<string?>(error => error == null),
                Arg.Any<CancellationToken>());

        await protocolRecorder.Received()
            .RecordVerificationEventAsync(
                Arg.Any<Guid>(),
                Arg.Is<string>(name => name == ReviewProtocolEventNames.VerificationLocalDecision),
                Arg.Any<string?>(),
                Arg.Is<string?>(output => output != null && output.Contains("\"recommendedDisposition\":\"Drop\"", StringComparison.Ordinal)),
                Arg.Is<string?>(error => error == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_LocalRefutedGenericFinding_IsRemovedFromCommentsAndSummary()
    {
        var aiCore = Substitute.For<IAiReviewCore>();
        aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewResult(
                    "Summary mentions missing helper isCommentRelevanceEvent and a confirmed null dereference.",
                    [
                        new ReviewComment(
                            "src/Foo.cs", 10, CommentSeverity.Warning, "The helper method isCommentRelevanceEvent is missing and will fail at runtime."),
                        new ReviewComment("src/Foo.cs", 18, CommentSeverity.Warning, "Confirmed null dereference in ExecuteAsync."),
                    ]));

        var protocolRecorder = CreateProtocolRecorder();
        var job = CreateJob();
        var file = new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff");
        var pr = CreatePr(file);
        var storedResults = new List<ReviewFileResult>();
        var jobRepo = CreateJobRepository(job, storedResults);
        var chatClient = CreateSynthesisClient();
        var filterRegistry = new CommentRelevanceFilterRegistry([new PassThroughCommentRelevanceFilter()], new CommentRelevanceFilterSelection("pass-through"));

        var sut = TestFileByFileReviewOrchestrators.Create(
            aiCore,
            protocolRecorder,
            jobRepo,
            chatClient,
            Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { MaxFileReviewConcurrency = 1, ModelId = "test-model" }),
            Substitute.For<ILogger<FileByFileReviewOrchestrator>>(),
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewInvariantFactProviders:
            [
                new DomainReviewInvariantFactProvider(),
                new PersistenceReviewInvariantFactProvider(),
            ],
            commentRelevanceFilterRegistry: filterRegistry,
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewFindingVerifier: new CompositeReviewFindingVerifier(new DeterministicLocalReviewVerifier(), new EvidenceBackedReviewVerifier()));

        var result = await sut.ReviewAsync(job, pr, new ReviewSystemContext(null, [], CreateVerificationTools()), CancellationToken.None);

        Assert.Single(storedResults);
        Assert.Single(storedResults[0].Comments!);
        Assert.DoesNotContain(storedResults[0].Comments!, comment => comment.Message.Contains("isCommentRelevanceEvent", StringComparison.Ordinal));
        Assert.DoesNotContain("isCommentRelevanceEvent", storedResults[0].PerFileSummary ?? string.Empty, StringComparison.Ordinal);
        Assert.Single(result.Comments);
        Assert.DoesNotContain(result.Comments, comment => comment.Message.Contains("isCommentRelevanceEvent", StringComparison.Ordinal));
        Assert.Contains(result.Comments, comment => comment.Message == "Confirmed null dereference in ExecuteAsync.");

        await protocolRecorder.Received()
            .RecordVerificationEventAsync(
                Arg.Any<Guid>(),
                Arg.Is<string>(name => name == ReviewProtocolEventNames.VerificationLocalDecision),
                Arg.Any<string?>(),
                Arg.Is<string?>(output => output != null &&
                                          output.Contains("\"outcomeKind\":\"Contradicted\"", StringComparison.Ordinal) &&
                                          output.Contains("\"recommendedDisposition\":\"Drop\"", StringComparison.Ordinal)),
                Arg.Is<string?>(error => error == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_LineNumberZero_IsNormalizedBeforeLocalVerificationAndPersistence()
    {
        var aiCore = Substitute.For<IAiReviewCore>();
        aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewResult(
                    "summary",
                    [
                        new ReviewComment("src/Foo.cs", 0, CommentSeverity.Warning, "Confirmed null dereference in ExecuteAsync."),
                    ]));

        var protocolRecorder = CreateProtocolRecorder();
        var job = CreateJob();
        var file = new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff");
        var pr = CreatePr(file);
        var storedResults = new List<ReviewFileResult>();
        var jobRepo = CreateJobRepository(job, storedResults);
        var chatClient = CreateSynthesisClient();
        var filterRegistry = new CommentRelevanceFilterRegistry([new PassThroughCommentRelevanceFilter()], new CommentRelevanceFilterSelection("pass-through"));

        var sut = TestFileByFileReviewOrchestrators.Create(
            aiCore,
            protocolRecorder,
            jobRepo,
            chatClient,
            Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { MaxFileReviewConcurrency = 1, ModelId = "test-model" }),
            Substitute.For<ILogger<FileByFileReviewOrchestrator>>(),
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewInvariantFactProviders:
            [
                new DomainReviewInvariantFactProvider(),
                new PersistenceReviewInvariantFactProvider(),
            ],
            commentRelevanceFilterRegistry: filterRegistry,
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewFindingVerifier: new CompositeReviewFindingVerifier(new DeterministicLocalReviewVerifier(), new EvidenceBackedReviewVerifier()));

        var result = await sut.ReviewAsync(job, pr, new ReviewSystemContext(null, [], CreateVerificationTools()), CancellationToken.None);

        var storedResult = Assert.Single(storedResults);
        var storedComment = Assert.Single(storedResult.Comments!);
        Assert.Null(storedComment.LineNumber);

        var finalComment = Assert.Single(result.Comments);
        Assert.Null(finalComment.LineNumber);
        Assert.Equal("Confirmed null dereference in ExecuteAsync.", finalComment.Message);
    }

    [Fact]
    public async Task ReviewAsync_WhenLocalVerificationSkipped_PreservesOtherwiseBlockedComment()
    {
        var aiCore = Substitute.For<IAiReviewCore>();
        aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewResult(
                    "summary",
                    [
                        new ReviewComment("src/Foo.cs", 10, CommentSeverity.Warning, "ReviewComment.Message may be null when the model omits a message."),
                        new ReviewComment("src/Foo.cs", 18, CommentSeverity.Warning, "Confirmed null dereference in ExecuteAsync."),
                    ]));

        var protocolRecorder = CreateProtocolRecorder();
        var job = CreateJob();
        var file = new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff");
        var pr = CreatePr(file);
        var storedResults = new List<ReviewFileResult>();
        var jobRepo = CreateJobRepository(job, storedResults);
        var chatClient = CreateSynthesisClient();

        var sut = TestFileByFileReviewOrchestrators.Create(
            aiCore,
            protocolRecorder,
            jobRepo,
            chatClient,
            Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { MaxFileReviewConcurrency = 1, ModelId = "test-model" }),
            Substitute.For<ILogger<FileByFileReviewOrchestrator>>(),
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewInvariantFactProviders:
            [
                new DomainReviewInvariantFactProvider(),
                new PersistenceReviewInvariantFactProvider(),
            ],
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewFindingVerifier: new CompositeReviewFindingVerifier(new DeterministicLocalReviewVerifier(), new EvidenceBackedReviewVerifier()));

        var context = new ReviewSystemContext(null, [], null)
        {
            SkippedSteps = new ReviewStepSkips([FileByFileReviewStepIds.LocalVerification]),
        };

        var result = await sut.ReviewAsync(job, pr, context, CancellationToken.None);

        Assert.Equal(2, storedResults[0].Comments!.Count);
        Assert.Contains(storedResults[0].Comments!, comment => comment.Message.Contains("ReviewComment.Message may be null", StringComparison.Ordinal));
        Assert.NotNull(result);

        await protocolRecorder.DidNotReceive()
            .RecordVerificationEventAsync(
                Arg.Any<Guid>(),
                ReviewProtocolEventNames.VerificationLocalDecision,
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    private static ReviewJob CreateJob()
    {
        return new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
    }

    private static PullRequest CreatePr(params ChangedFile[] files)
    {
        return new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/x",
            "main",
            files.ToList().AsReadOnly());
    }

    private static IJobRepository CreateJobRepository(ReviewJob job, List<ReviewFileResult> storedResults)
    {
        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<ReviewJob?>(BuildJobWithResults(job, storedResults)));
        repository.AddFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                storedResults.Add(callInfo.Arg<ReviewFileResult>());
                return Task.CompletedTask;
            });
        repository.UpdateFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return repository;
    }

    private static ReviewJob BuildJobWithResults(ReviewJob original, IEnumerable<ReviewFileResult> results)
    {
        var job = new ReviewJob(
            original.Id,
            original.ClientId,
            original.OrganizationUrl,
            original.ProjectId,
            original.RepositoryId,
            original.PullRequestId,
            original.IterationId);

        foreach (var result in results)
        {
            job.FileReviewResults.Add(result);
        }

        return job;
    }

    private static IProtocolRecorder CreateProtocolRecorder()
    {
        var recorder = Substitute.For<IProtocolRecorder>();
        recorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        recorder.SetCompletedAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        recorder.RecordAiCallAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<long?>(),
                Arg.Any<long?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns(Task.CompletedTask);
        recorder.RecordReviewFindingGateEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        recorder.RecordVerificationEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        recorder.RecordReviewStrategyEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return recorder;
    }

    // Answers synthesis calls with a fixed text and evidence judge calls with a verdict: the judge confirms the null
    // dereference and refuses every other claim.
    private static IChatClient CreateSynthesisClient()
    {
        var chatClient = Substitute.For<IChatClient>();
        chatClient.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var messages = callInfo.Arg<IEnumerable<ChatMessage>>().ToList();
                var system = messages.FirstOrDefault(message => message.Role == ChatRole.System)?.Text ?? string.Empty;
                if (!system.Contains("code-review verifier", StringComparison.Ordinal))
                {
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, "synthesis"));
                }

                var user = string.Join("\n", messages.Where(message => message.Role == ChatRole.User).Select(message => message.Text));
                if (user.Contains("The helper method isCommentRelevanceEvent is missing", StringComparison.Ordinal))
                {
                    return new ChatResponse(
                        new ChatMessage(
                            ChatRole.Assistant,
                            """
                            {"verdict":"not_confirmed","reason":"The source defines isCommentRelevanceEvent.","confidence_evidence":{
                              "level":"low","witness":"The source includes a definition of isCommentRelevanceEvent.",
                              "consequence":"The alleged missing-helper failure does not occur.",
                              "counterevidence":"The helper definition contradicts the claim that it is missing.",
                              "assumptions":[],"all_claims_covered":true,
                              "source_quotes":[{"file_path":"src/Foo.cs","quote":"private bool isCommentRelevanceEvent() => true;"}]}}
                            """));
                }

                return user.Contains("Confirmed null dereference", StringComparison.Ordinal)
                    ? new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"verdict\":\"confirmed\",\"reason\":\"line 2 dereferences null\"}"))
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"verdict\":\"not_confirmed\",\"reason\":\"not in the code\"}"));
            });
        return chatClient;
    }

    private static IReviewContextTools CreateVerificationTools()
    {
        var tools = Substitute.For<IReviewContextTools>();
        tools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns("public void ExecuteAsync()\n{\n    string? value = null;\n    _ = value.Length;\n}\nprivate bool isCommentRelevanceEvent() => true;");
        return tools;
    }
}
