// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.ThreadMemory.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>
///     Unit tests for <see cref="ThreadMemoryService" />: storing a resolved thread, removing a reopened
///     one, review-time retrieval and reconsideration, and publication-time duplicate suppression.
/// </summary>
public sealed class ThreadMemoryServiceTests
{
    [Theory]
    [InlineData("finding-0", "a.cs")]
    [InlineData(null, "a.cs")]
    [InlineData("unknown-id", "a.cs")]
    [InlineData("finding-0", "/a.cs")]
    [InlineData("finding-0", "\\a.cs")]
    public async Task Reconsideration_RetainedIdentityPreservesFixAndClassificationAcrossRewording(string? findingId, string filePath)
    {
        var (embedder, repository, _, _, service) = CreateService(out var chat, out var prompts);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new[] { 0.5f });
        repository.FindSimilarAsync(Arg.Any<Guid>(), Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto> { new(Guid.NewGuid(), "5", "a.cs", "A previous instance was corrected.", 0.92f) });
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant,
                        System.Text.Json.JsonSerializer.Serialize(
                            new
                            {
                                summary = "Retained.",
                                comments = new[]
                                {
                                    new
                                    {
                                        finding_id = findingId, file_path = filePath, line_number = 1, severity = "suggestion",
                                        message = "The reworded trigger still fails."
                                    }
                                },
                            }))));
        var finding = new ReviewComment("a.cs", 1, CommentSeverity.Error, "This trigger fails.")
        {
            SuggestedFix = new ReviewSuggestedFix(1, 1, "old();", "fixed();"),
            OriginModelId = "source-model",
        };
        var job = new ReviewJob(Guid.NewGuid(), ClientId, Host, Project, "repo", 1, 1);
        var actual = await service.RetrieveAndReconsiderAsync(ClientId, job, "a.cs", "diff", new ReviewResult("Draft.", [finding]), null);
        var kept = Assert.Single(actual.Comments);
        Assert.Equal("The reworded trigger still fails.", kept.Message);
        Assert.Equal(finding.Severity, kept.Severity);
        Assert.Equal(finding.FilePath, kept.FilePath);
        Assert.Equal(finding.LineNumber, kept.LineNumber);
        Assert.Equal(finding.SuggestedFix, kept.SuggestedFix);
        Assert.Equal(finding.OriginModelId, kept.OriginModelId);
        prompts.Received(1).BuildUserMessage(
            Arg.Is<string>(input => input.Contains("\"finding_id\":\"finding-0\"", StringComparison.Ordinal)
                                    && input.Contains("fixed();", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyList<ThreadMemoryMatchDto>>(), Arg.Any<ReviewSystemContext?>());
    }

    [Theory]
    [InlineData("ambiguous-anchor")]
    [InlineData("duplicate-identity")]
    [InlineData("unmatched-anchor")]
    [InlineData("id-anchor-mismatch")]
    [InlineData("id-line-mismatch")]
    public async Task Reconsideration_UnreliableIdentityRetainsTheCompleteDraft(string scenario)
    {
        var (embedder, repository, _, _, service) = CreateService(out var chat, out _);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new[] { 0.5f });
        repository.FindSimilarAsync(Arg.Any<Guid>(), Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto> { new(Guid.NewGuid(), "5", "a.cs", "A previous instance was corrected.", 0.92f) });
        var response = new
        {
            finding_id = scenario is "duplicate-identity" or "id-anchor-mismatch" or "id-line-mismatch" ? "finding-0" : null,
            file_path = scenario is "unmatched-anchor" or "id-anchor-mismatch" ? "other.cs" : "a.cs",
            line_number = scenario == "id-line-mismatch" ? 2 : 1,
            severity = "suggestion",
            message = "Reworded finding.",
        };
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant,
                        System.Text.Json.JsonSerializer.Serialize(
                            new
                            {
                                summary = "Reconsidered.",
                                comments = scenario == "duplicate-identity" ? new[] { response, response } : new[] { response },
                            }))));
        var finding = new ReviewComment("a.cs", 1, CommentSeverity.Error, "First defect.")
        {
            SuggestedFix = new ReviewSuggestedFix(1, 1, "old();", "fixed();"),
        };
        var other = new ReviewComment("a.cs", scenario == "ambiguous-anchor" ? 1 : 2, CommentSeverity.Error, "Second defect.");
        var draft = new ReviewResult("Draft.", [finding, other]);
        var job = new ReviewJob(Guid.NewGuid(), ClientId, Host, Project, "repo", 1, 1);

        var actual = await service.RetrieveAndReconsiderAsync(ClientId, job, "a.cs", "diff", draft, null);

        Assert.Same(draft, actual);
    }

    /// <summary>The host that issued the repository identifiers in this fixture.</summary>
    private const string Host = "https://dev.azure.com/org";

    private const string Project = "proj";

    private static readonly Guid ClientId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid ProtocolId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    [Theory]
    [InlineData(ResolutionClarity.ResolvedByChange)]
    [InlineData(ResolutionClarity.AcceptedWithoutChange)]
    public async Task HandleThreadResolvedAsync_DeterminableResolution_StoresEmbeddingAndAppendsStoredEntry(ResolutionClarity clarity)
    {
        var (embedder, repo, _, activityLog, service) = CreateService();
        var vector = new[] { 0.1f, 0.2f };
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Resolution summary.", clarity));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(vector);

        var evt = ResolvedEvent("comment history");
        await service.HandleThreadResolvedAsync(evt);

        await repo.Received(1)
            .UpsertAsync(
                Arg.Is<ThreadMemoryRecord>(r =>
                    r.ClientId == ClientId && r.ThreadId == "7" && r.RepositoryId == "repo-1" &&
                    r.ResolutionSummary == "Resolution summary."),
                Arg.Any<CancellationToken>());
        await activityLog.Received(1)
            .AppendAsync(
                Arg.Is<MemoryActivityLogEntry>(e =>
                    e.ClientId == ClientId && e.ThreadId == "7" && e.Action == MemoryActivityAction.Stored &&
                    e.Reason == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_EmptyCommentHistory_SkipsWithoutAiCallAndRecordsNoOp()
    {
        var (embedder, repo, _, activityLog, service) = CreateService();

        var evt = ResolvedEvent("   ");
        var ex = await Record.ExceptionAsync(() => service.HandleThreadResolvedAsync(evt));

        Assert.Null(ex);
        await embedder.DidNotReceive().GenerateResolutionSummaryAsync(
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        await embedder.DidNotReceive().GenerateEmbeddingAsync(
            Arg.Any<string>(),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
        await AssertNoOpAsync(activityLog, "empty_comment_history");
    }

    [Theory]
    [InlineData(ResolutionClarity.ClosedWithoutResolution, "closed_without_resolution")]
    [InlineData(ResolutionClarity.Undetermined, "undetermined")]
    public async Task HandleThreadResolvedAsync_NonStorableResolution_SkipsStorageAndRecordsNoOp(
        ResolutionClarity clarity,
        string expectedReason)
    {
        var (embedder, repo, _, activityLog, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("A real but inconclusive summary.", clarity));

        var evt = ResolvedEvent("comment history");
        await service.HandleThreadResolvedAsync(evt);

        await embedder.DidNotReceive().GenerateEmbeddingAsync(
            Arg.Any<string>(),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
        await AssertNoOpAsync(activityLog, expectedReason);
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_SummaryGenerationFailedPlaceholder_SkipsWithSpecificReason()
    {
        var (embedder, repo, _, activityLog, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new ThreadResolutionSummary(
                    ThreadResolutionSummary.GenerationFailedSummary,
                    ResolutionClarity.Undetermined));

        var evt = ResolvedEvent("comment history");
        await service.HandleThreadResolvedAsync(evt);

        await repo.DidNotReceive().UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
        await AssertNoOpAsync(activityLog, "summary_generation_failed");
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_EmbeddingFails_SkipsStorageAndRecordsNoOpWithoutThrowing()
    {
        var (embedder, repo, _, activityLog, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Summary.", ResolutionClarity.ResolvedByChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("no embedding connection"));

        var evt = ResolvedEvent("history");
        var ex = await Record.ExceptionAsync(() => service.HandleThreadResolvedAsync(evt));

        Assert.Null(ex);
        await repo.DidNotReceive().UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
        await AssertNoOpAsync(activityLog, "embedding_failed");
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_BotOnlyThread_PassesHeuristicAndStoresWhenDeterminable()
    {
        var (embedder, repo, _, activityLog, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Fixed by the follow-up commit.", ResolutionClarity.ResolvedByChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.1f });

        // A thread whose only comment is the review bot's own finding is non-empty, so it must pass the
        // whitespace pre-gate and reach the classifier rather than being skipped outright.
        var evt = ResolvedEvent("ProPR bot: Potential null dereference before the guard clause.");
        await service.HandleThreadResolvedAsync(evt);

        await embedder.Received(1).GenerateResolutionSummaryAsync(
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<string>(),
            Arg.Any<Guid>(),
            Arg.Any<CancellationToken>());
        await repo.Received(1).UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ObserveResolvedAsyncTransientFailureIsNotAcknowledged()
    {
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Summary", ResolutionClarity.ResolvedByChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("unavailable"));
        Assert.False(await service.ObserveResolvedAsync(ResolvedEvent("Discussion")));
        await repo.DidNotReceive().UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ObserveResolvedAsyncFailedSummaryIsNotAcknowledgedButIntentionalSkipIs()
    {
        var (embedder, _, _, _, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary(ThreadResolutionSummary.GenerationFailedSummary, ResolutionClarity.Undetermined));
        Assert.False(await service.ObserveResolvedAsync(ResolvedEvent("Discussion")));
        Assert.True(await service.ObserveResolvedAsync(ResolvedEvent("")));
    }

    private static ThreadResolvedDomainEvent ResolvedEvent(string commentHistory) =>
        ResolvedEvent(commentHistory, "src/Foo.cs");

    private static ThreadResolvedDomainEvent ResolvedEvent(string commentHistory, string? filePath) =>
        new(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "7",
            filePath,
            "diff",
            commentHistory,
            DateTimeOffset.UtcNow,
            ThreadResolutionIntent.ClaimsFix,
            ThreadAnchorCodeChange.Changed);

    private static async Task AssertNoOpAsync(IMemoryActivityLog activityLog, string expectedReason)
    {
        await activityLog.Received(1)
            .AppendAsync(
                Arg.Is<MemoryActivityLogEntry>(e =>
                    e.ClientId == ClientId && e.ThreadId == "7" && e.Action == MemoryActivityAction.NoOp &&
                    e.CurrentStatus == "resolved" && e.Reason == expectedReason),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadReopenedAsync_RecordExists_AppendsRemovedEntryWithDeletedReason()
    {
        var (_, repo, _, activityLog, service) = CreateService();
        repo.RemoveByThreadAsync(ClientId, Host, Project, "repo-1", "7", Arg.Any<CancellationToken>())
            .Returns(true);

        var evt = new ThreadReopenedDomainEvent(ClientId, Host, Project, "repo-1", 42, "7", DateTimeOffset.UtcNow);
        await service.HandleThreadReopenedAsync(evt);

        await activityLog.Received(1)
            .AppendAsync(
                Arg.Is<MemoryActivityLogEntry>(e =>
                    e.ClientId == ClientId && e.ThreadId == "7" && e.Action == MemoryActivityAction.Removed &&
                    e.Reason == "deleted"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadReopenedAsync_NoRecord_AppendsRemovedEntryWithNoOpReason()
    {
        var (_, repo, _, activityLog, service) = CreateService();
        repo.RemoveByThreadAsync(ClientId, Host, Project, "repo-1", "7", Arg.Any<CancellationToken>())
            .Returns(false);

        var evt = new ThreadReopenedDomainEvent(ClientId, Host, Project, "repo-1", 42, "7", DateTimeOffset.UtcNow);
        await service.HandleThreadReopenedAsync(evt);

        await activityLog.Received(1)
            .AppendAsync(
                Arg.Is<MemoryActivityLogEntry>(e =>
                    e.Action == MemoryActivityAction.Removed && e.Reason == "no_op"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadReopenedAsync_RepositoryThrows_DoesNotThrow()
    {
        var (_, repo, _, _, service) = CreateService();
        repo.RemoveByThreadAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("db error"));

        var evt = new ThreadReopenedDomainEvent(ClientId, Host, Project, "repo-1", 42, "7", DateTimeOffset.UtcNow);
        var ex = await Record.ExceptionAsync(() => service.HandleThreadReopenedAsync(evt));

        Assert.Null(ex);
    }

    [Fact]
    public async Task RecordNoOpAsync_NormalCase_AppendsNoOpActivityLogEntry()
    {
        var (_, _, _, activityLog, service) = CreateService();

        await service.RecordNoOpAsync(ClientId, Host, Project, "repo-1", 42, "7", "Active", "Active", "still_active");

        await activityLog.Received(1)
            .AppendAsync(
                Arg.Is<MemoryActivityLogEntry>(e =>
                    e.ClientId == ClientId && e.ThreadId == "7" && e.Action == MemoryActivityAction.NoOp &&
                    e.Reason == "still_active"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordNoOpAsync_ActivityLogThrows_DoesNotThrow()
    {
        var (_, _, _, activityLog, service) = CreateService();
        activityLog.AppendAsync(Arg.Any<MemoryActivityLogEntry>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("log unavailable"));

        var ex = await Record.ExceptionAsync(() =>
            service.RecordNoOpAsync(ClientId, Host, Project, "repo-1", 42, "7", null, "Active", "still_active"));

        Assert.Null(ex);
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_MatchFound_ReturnsReconsideredResult()
    {
        var (embedder, repo, recorder, _, service) = CreateService();
        var draftResult = new ReviewResult("draft summary", []);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "5", "src/Foo.cs", "Fixed by adding null check.", 0.92f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);

        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "src/Foo.cs",
            "diff",
            draftResult,
            ProtocolId);

        Assert.NotNull(result);
        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_retrieval_executed"),
                Arg.Is<string?>(d => d != null && d.Contains("1")),
                Arg.Is<string?>(e => e == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_NoMatches_ReturnsDraftResultUnchanged()
    {
        var (embedder, repo, _, _, service) = CreateService();
        var draftResult = new ReviewResult("draft summary", []);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "src/Foo.cs",
            null,
            draftResult,
            ProtocolId);

        Assert.Same(draftResult, result);
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_NoSemanticMatches_UsesExactFileFallback()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var draftResult = new ReviewResult("draft summary", []);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.FindByFilePathAsync(ClientId, Host, Project, "repo", "package.json", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                new List<ThreadMemoryMatchDto>
                {
                    new(
                        Guid.NewGuid(),
                        "6023",
                        "package.json",
                        "Closed without code change.",
                        0f,
                        "exact_file_fallback"),
                });

        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);

        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "/package.json",
            "diff",
            draftResult,
            ProtocolId);

        Assert.Equal("reconsidered", result.Summary);

        // The lookup is made in the canonical stored form, whichever form the caller supplied.
        await repo.Received(1)
            .FindByFilePathAsync(ClientId, Host, Project, "repo", "package.json", Arg.Any<int>(), Arg.Any<CancellationToken>());
        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_retrieval_executed"),
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("\"retrievalMode\":\"exact_file_fallback\"") &&
                    d.Contains("\"resultCount\":1") &&
                    d.Contains("6023")),
                Arg.Is<string?>(e => e == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_HumanAcceptance_StoresTheOutcomeAndItsClarity()
    {
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new ThreadResolutionSummary(
                    "The team accepted the risk without a code change.",
                    ResolutionClarity.AcceptedWithoutChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });

        var evt = ResolvedEvent("comment history") with { Intent = ThreadResolutionIntent.AcceptedByHuman };
        await service.HandleThreadResolvedAsync(evt);

        await repo.Received(1)
            .UpsertAsync(
                Arg.Is<ThreadMemoryRecord>(r =>
                    r.ResolutionIntent == ThreadResolutionIntent.AcceptedByHuman &&
                    r.ResolutionClarity == ResolutionClarity.AcceptedWithoutChange),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleThreadResolvedAsync_ClaimedFix_StoresTheOutcomeAndItsClarity()
    {
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Fixed by adding the guard.", ResolutionClarity.ResolvedByChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });

        var evt = ResolvedEvent("comment history") with { Intent = ThreadResolutionIntent.ClaimsFix };
        await service.HandleThreadResolvedAsync(evt);

        await repo.Received(1)
            .UpsertAsync(
                Arg.Is<ThreadMemoryRecord>(r =>
                    r.ResolutionIntent == ThreadResolutionIntent.ClaimsFix &&
                    r.ResolutionClarity == ResolutionClarity.ResolvedByChange),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DismissFindingAsync_AdminDismissal_LeavesTheReviewerOutcomeAbsent()
    {
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });

        await service.DismissFindingAsync(ClientId, "src/Foo.cs", "Stop using the deprecated helper.", null);

        await repo.Received(1)
            .UpsertAsync(
                Arg.Is<ThreadMemoryRecord>(r => r.ResolutionIntent == null && r.ResolutionClarity == null),
                Arg.Any<CancellationToken>());
    }


    [Fact]
    public async Task RetrieveAndReconsiderAsync_MixedOutcomes_ShowsReviewerRejectionsBeforeClaimedFixes()
    {
        var (embedder, repo, _, _, service) = CreateService(out var chatClient, out var prompts);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new List<ThreadMemoryMatchDto>
                {
                    new(
                        Guid.NewGuid(),
                        "7",
                        "backend/Foo.cs",
                        "CLAIMED FIX SUMMARY",
                        0.95f,
                        "semantic",
                        MemorySource.ThreadResolved,
                        ThreadResolutionIntent.ClaimsFix,
                        ResolutionClarity.ResolvedByChange),
                    new(
                        Guid.NewGuid(),
                        "8",
                        "backend/Foo.cs",
                        "REVIEWER REJECTION SUMMARY",
                        0.81f,
                        "semantic",
                        MemorySource.ThreadResolved,
                        ThreadResolutionIntent.AcceptedByHuman,
                        ResolutionClarity.AcceptedWithoutChange),
                });
        StubReconsiderationResponse(chatClient);

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "backend/Foo.cs",
            "diff",
            new ReviewResult("draft summary", []),
            ProtocolId);

        // Ordering is decided here and rendered elsewhere, so assert on the order handed to the prompt
        // builder rather than on substring positions in the composed message.
        var presented = prompts.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IMemoryReconsiderationPromptBuilder.BuildUserMessage))
            .GetArguments()[1] as IReadOnlyList<ThreadMemoryMatchDto>;
        Assert.NotNull(presented);
        Assert.Equal("REVIEWER REJECTION SUMMARY", presented![0].ResolutionSummary);
        Assert.Equal("CLAIMED FIX SUMMARY", presented[1].ResolutionSummary);
    }


    [Fact]
    public async Task RetrieveAndReconsiderAsync_MemoryWithNoRecordedOutcome_StillOutranksAClaimedFix()
    {
        // Records written before the outcome was kept hold rejections too, so an unrecorded outcome must not
        // be treated as if it were a fix.
        var (embedder, repo, _, _, service) = CreateService(out var chatClient, out var prompts);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new List<ThreadMemoryMatchDto>
                {
                    new(
                        Guid.NewGuid(),
                        "9",
                        "backend/Foo.cs",
                        "CLAIMED FIX SUMMARY",
                        0.97f,
                        "semantic",
                        MemorySource.ThreadResolved,
                        ThreadResolutionIntent.ClaimsFix,
                        ResolutionClarity.ResolvedByChange),
                    new(Guid.NewGuid(), "10", "backend/Foo.cs", "LEGACY SUMMARY", 0.83f),
                });
        StubReconsiderationResponse(chatClient);

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "backend/Foo.cs",
            "diff",
            new ReviewResult("draft summary", []),
            ProtocolId);

        // Ordering is decided here and rendered elsewhere, so assert on the order handed to the prompt
        // builder rather than on substring positions in the composed message.
        var presented = prompts.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IMemoryReconsiderationPromptBuilder.BuildUserMessage))
            .GetArguments()[1] as IReadOnlyList<ThreadMemoryMatchDto>;
        Assert.NotNull(presented);
        Assert.Equal("LEGACY SUMMARY", presented![0].ResolutionSummary);
        Assert.Equal("CLAIMED FIX SUMMARY", presented[1].ResolutionSummary);
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_MemoryWithNoRecordedOutcome_ClaimsNothingAboutIt()
    {
        var (embedder, repo, _, _, service) = CreateService(out var chatClient);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new List<ThreadMemoryMatchDto>
                {
                    new(Guid.NewGuid(), "11", "backend/Foo.cs", "LEGACY SUMMARY", 0.9f),
                });
        StubReconsiderationResponse(chatClient);

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "backend/Foo.cs",
            "diff",
            new ReviewResult("draft summary", []),
            ProtocolId);

        await chatClient.Received(1)
            .GetResponseAsync(
                Arg.Is<IEnumerable<ChatMessage>>(messages =>
                    messages.All(message => !message.Text.Contains("Reviewer outcome", StringComparison.Ordinal))),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>());
    }

    private static void StubReconsiderationResponse(IChatClient chatClient)
    {
        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))));
    }

    [Theory]
    [InlineData("/backend/Controllers/AgentsController.cs")]
    [InlineData("backend\\Controllers\\AgentsController.cs")]
    public async Task HandleThreadResolvedAsync_ProviderThreadPath_StoresCanonicalRepositoryRelativePath(string providerThreadPath)
    {
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Fixed by adding the guard.", ResolutionClarity.ResolvedByChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });

        await service.HandleThreadResolvedAsync(ResolvedEvent("comment history", providerThreadPath));

        await repo.Received(1)
            .UpsertAsync(
                Arg.Is<ThreadMemoryRecord>(r => r.FilePath == "backend/Controllers/AgentsController.cs"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_RecordStoredFromProviderThreadPath_IsFoundByChangedFilePath()
    {
        // The round trip that decides whether same-file recall works at all: the crawl stores the provider's
        // thread path, the reviewer looks the file up by the orchestrator's changed-file path, and the two
        // forms have to land on the same stored value. The fake repository matches whole strings
        // case-insensitively, exactly as the database comparison does.
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        ThreadMemoryRecord? stored = null;

        embedder.GenerateResolutionSummaryAsync(
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(new ThreadResolutionSummary("Accepted without a change.", ResolutionClarity.AcceptedWithoutChange));
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.When(r => r.UpsertAsync(Arg.Any<ThreadMemoryRecord>(), Arg.Any<CancellationToken>()))
            .Do(call => stored = call.Arg<ThreadMemoryRecord>());
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.FindByFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // The host and project now sit ahead of the repository, so the file path is argument four.
                var lookupPath = call.ArgAt<string>(4);
                return stored is not null &&
                       string.Equals(stored.FilePath, lookupPath, StringComparison.OrdinalIgnoreCase)
                    ? new List<ThreadMemoryMatchDto>
                    {
                        new(
                            Guid.NewGuid(),
                            stored.ThreadId,
                            stored.FilePath,
                            stored.ResolutionSummary,
                            0f,
                            "exact_file_fallback"),
                    }
                    : [];
            });

        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))));

        await service.HandleThreadResolvedAsync(ResolvedEvent("comment history", "/backend/Controllers/AgentsController.cs"));
        Assert.NotNull(stored);

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "backend/Controllers/AgentsController.cs",
            "diff",
            new ReviewResult("draft summary", []),
            ProtocolId);

        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                "memory_retrieval_executed",
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("\"retrievalMode\":\"exact_file_fallback\"") &&
                    d.Contains("\"resultCount\":1")),
                Arg.Is<string?>(e => e == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_EmptyRetrieval_RecordsWhatTheLookupConsidered()
    {
        var (embedder, repo, recorder, _, service) = CreateService();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Is<float>(minSimilarity => minSimilarity > 0f),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                0f,
                Arg.Any<CancellationToken>())
            .Returns(
                new List<ThreadMemoryMatchDto>
                {
                    new(Guid.NewGuid(), "91", "backend/Other.cs", "Accepted without a change.", 0.31f),
                });
        repo.FindByFilePathAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.GetPagedAsync(
                ClientId,
                Arg.Any<string?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<MemorySource?>(),
                Arg.Any<string?>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryRecord>([], 19, 1, 1));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "/backend/Controllers/AgentsController.cs",
            "diff",
            new ReviewResult("draft summary", []),
            ProtocolId);

        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                "memory_retrieval_executed",
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("\"retrievalMode\":\"no_match\"") &&
                    d.Contains("\"lookupFilePath\":\"backend/Controllers/AgentsController.cs\"") &&
                    d.Contains("\"recordsForClient\":19") &&
                    d.Contains("\"closestAvailableSimilarity\":0.31")),
                Arg.Is<string?>(e => e == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_EveryRetrievalEmptyWhileRecordsExist_SignalsSustainedEmptyRetrieval()
    {
        var (embedder, repo, recorder, _, service) = CreateService();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.FindByFilePathAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.GetPagedAsync(
                ClientId,
                Arg.Any<string?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<MemorySource?>(),
                Arg.Any<string?>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryRecord>([], 63, 1, 1));

        // A protocol is opened per reviewed file, so each retrieval carries its own protocol id and only the
        // job ties them together. One signal for the job, not one per file, and not none.
        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        for (var index = 0; index < 6; index++)
        {
            await service.RetrieveAndReconsiderAsync(
                ClientId,
                job,
                $"backend/File{index}.cs",
                "diff",
                new ReviewResult("draft summary", []),
                Guid.NewGuid());
        }

        await recorder.Received(1)
            .RecordMemoryEventAsync(
                Arg.Any<Guid>(),
                "memory_retrieval_degraded",
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("\"reason\":\"sustained_empty_retrieval\"") &&
                    d.Contains("\"recordsForClient\":63")),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_NoStoredRecords_DoesNotSignalSustainedEmptyRetrieval()
    {
        // An empty store explains its own empty retrievals. Reporting it as degraded would cry wolf on every
        // client that has not accumulated any memory yet.
        var (embedder, repo, recorder, _, service) = CreateService();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.FindByFilePathAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.GetPagedAsync(
                ClientId,
                Arg.Any<string?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<MemorySource?>(),
                Arg.Any<string?>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryRecord>([], 0, 1, 1));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        for (var index = 0; index < 6; index++)
        {
            await service.RetrieveAndReconsiderAsync(
                ClientId,
                job,
                $"backend/File{index}.cs",
                "diff",
                new ReviewResult("draft summary", []),
                Guid.NewGuid());
        }

        await recorder.DidNotReceive()
            .RecordMemoryEventAsync(
                Arg.Any<Guid>(),
                "memory_retrieval_degraded",
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_SomeRetrievalsMatched_DoesNotSignalSustainedEmptyRetrieval()
    {
        // The signal is about a rate, not a count. One match in the job proves the route can work.
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var matched = false;
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (matched)
                {
                    return [];
                }

                matched = true;
                return new List<ThreadMemoryMatchDto>
                {
                    new(Guid.NewGuid(), "5", "backend/File0.cs", "Fixed by adding the guard.", 0.92f),
                };
            });
        repo.FindByFilePathAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());
        repo.GetPagedAsync(
                ClientId,
                Arg.Any<string?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<MemorySource?>(),
                Arg.Any<string?>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryRecord>([], 63, 1, 1));

        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo-1", 1, 1);
        for (var index = 0; index < 6; index++)
        {
            await service.RetrieveAndReconsiderAsync(
                ClientId,
                job,
                $"backend/File{index}.cs",
                "diff",
                new ReviewResult("draft summary", []),
                Guid.NewGuid());
        }

        await recorder.DidNotReceive()
            .RecordMemoryEventAsync(
                Arg.Any<Guid>(),
                "memory_retrieval_degraded",
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_EmbedderFails_ReturnsDraftResultWithoutThrowing()
    {
        var (embedder, _, _, _, service) = CreateService();
        var draftResult = new ReviewResult("draft", []);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("no embedding"));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var result = await service.RetrieveAndReconsiderAsync(ClientId, job, "src/Foo.cs", null, draftResult, null);

        Assert.Same(draftResult, result);
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_RepositoryFails_RecordsFailedEventAndReturnsDraft()
    {
        var (embedder, repo, recorder, _, service) = CreateService();
        var draftResult = new ReviewResult("draft", []);
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("store unavailable"));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "src/Foo.cs",
            null,
            draftResult,
            ProtocolId);

        Assert.Same(draftResult, result);
        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_operation_failed"),
                Arg.Any<string?>(),
                Arg.Is<string?>(e => e != null && e.Contains("store unavailable")),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_MatchFound_RecordsAiCallForReconsideration()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var draftResult = new ReviewResult("draft summary", []);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "5", "src/Foo.cs", "Fixed by adding null check.", 0.92f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);
        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        var chatResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))
        {
            Usage = new UsageDetails { InputTokenCount = 150, OutputTokenCount = 75 },
        };
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(chatResponse));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        await service.RetrieveAndReconsiderAsync(ClientId, job, "src/Foo.cs", "diff", draftResult, ProtocolId);

        await recorder.Received(1)
            .RecordAiCallAsync(
                ProtocolId,
                0,
                Arg.Any<long?>(),
                Arg.Any<long?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Is<string?>(n => n == "ai_call_memory_reconsideration"),
                cachedInputTokens: Arg.Any<long?>(),
                cacheWriteTokens: Arg.Any<long?>(),
                reasoningTokens: Arg.Any<long?>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_MatchFound_AddsTokensToProtocol()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var draftResult = new ReviewResult("draft summary", []);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "5", "src/Foo.cs", "Fixed by adding null check.", 0.92f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);
        var responseJson =
            """{"summary":"reconsidered","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        var chatResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson))
        {
            Usage = new UsageDetails { InputTokenCount = 200, OutputTokenCount = 100 },
        };
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(chatResponse));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        await service.RetrieveAndReconsiderAsync(ClientId, job, "src/Foo.cs", "diff", draftResult, ProtocolId);

        await recorder.Received(1)
            .AddTokensAsync(
                ProtocolId,
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_CommentsDiscarded_ReconsiderationDetailsContainDiscarded()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var commentA = new ReviewComment("src/Foo.cs", 10, CommentSeverity.Warning, "Missing null check");
        var commentB = new ReviewComment("src/Foo.cs", 20, CommentSeverity.Error, "Unused variable xyz");
        var draftResult = new ReviewResult("draft summary", [commentA, commentB]);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "5", "src/Foo.cs", "Was accepted by design.", 0.88f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);
        // AI reconsideration discards commentB — only commentA is in the response
        var responseJson =
            """{"summary":"reconsidered","comments":[{"file_path":"src/Foo.cs","line_number":10,"severity":"warning","message":"Missing null check"}],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""";
        var chatResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson));
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(chatResponse));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        await service.RetrieveAndReconsiderAsync(ClientId, job, "src/Foo.cs", "diff", draftResult, ProtocolId);

        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_reconsideration_completed"),
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("discarded") &&
                    d.Contains("Unused variable xyz") &&
                    d.Contains("\"discardedCount\":1") &&
                    d.Contains("\"originalCommentCount\":2") &&
                    d.Contains("\"finalCommentCount\":1")),
                Arg.Is<string?>(e => e == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_AiReturnsEmptyResponse_EmitsFailedEventAndReturnsDraft()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var comment = new ReviewComment("src/Foo.cs", 10, CommentSeverity.Warning, "Some warning");
        var draftResult = new ReviewResult("draft summary", [comment]);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "5", "src/Foo.cs", "Fixed by adding null check.", 0.90f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.5f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);
        // AI returns empty response — ReconsiderWithAiAsync returns null
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "src/Foo.cs",
            "diff",
            draftResult,
            ProtocolId);

        // Draft is returned unchanged
        Assert.Same(draftResult, result);

        // memory_reconsideration_failed must be emitted so the protocol is not left dangling
        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_reconsideration_failed"),
                Arg.Is<string?>(d =>
                    d != null &&
                    d.Contains("\"reason\":\"ai_returned_null_or_parse_failed\"") &&
                    d.Contains("\"originalCommentCount\":1")),
                Arg.Is<string?>(e => e != null && e.Contains("retained unchanged")),
                Arg.Any<CancellationToken>());

        // memory_reconsideration_completed must NOT be emitted
        await recorder.DidNotReceive()
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_reconsideration_completed"),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetrieveAndReconsiderAsync_AiReturnsUnparseableJson_EmitsFailedEventAndReturnsDraft()
    {
        var (embedder, repo, recorder, _, service) = CreateService(out var chatClient);
        var comment = new ReviewComment("src/Bar.cs", 5, CommentSeverity.Error, "Null dereference");
        var draftResult = new ReviewResult("draft", [comment]);
        var matches = new List<ThreadMemoryMatchDto>
        {
            new(Guid.NewGuid(), "9", "src/Bar.cs", "Accepted as known pattern.", 0.85f),
        };
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new[] { 0.3f });
        repo.FindSimilarAsync(
                Arg.Any<Guid>(),
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(matches);
        // AI returns invalid JSON — ParseReconsiderationResponse returns null
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "not valid json at all"))));

        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var result = await service.RetrieveAndReconsiderAsync(
            ClientId,
            job,
            "src/Bar.cs",
            "diff",
            draftResult,
            ProtocolId);

        Assert.Same(draftResult, result);
        await recorder.Received(1)
            .RecordMemoryEventAsync(
                ProtocolId,
                Arg.Is<string>(s => s == "memory_reconsideration_failed"),
                Arg.Is<string?>(d => d != null && d.Contains("\"reason\":\"ai_returned_null_or_parse_failed\"")),
                Arg.Is<string?>(e => e != null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FindDuplicateSuppressionMatchAsync_SemanticMatchInSamePullRequest_ReturnsHistoricalDuplicate()
    {
        var (embedder, repo, _, _, service) = CreateService();
        var memoryRecordId = Guid.NewGuid();

        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>())
            .Returns([0.2f, 0.8f]);
        repo.FindSimilarInPullRequestAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ThreadMemoryMatchDto(
                    memoryRecordId,
                    "700",
                    "/src/Foo.cs",
                    "Validate the configuration before using it.",
                    0.91f),
            ]);

        var match = await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "/src/Foo.cs",
            "Validate the configuration before using it.");

        Assert.True(match.IsDuplicate);
        Assert.Equal("historical_similarity_match", match.ReasonCode);
        Assert.Equal("700", match.ThreadId);
        Assert.Equal(memoryRecordId, match.MemoryRecordId);
        Assert.False(match.IsDegraded);
    }

    [Fact]
    public async Task
        FindDuplicateSuppressionMatchAsync_EmbeddingFails_UsesPullRequestFileFallbackAndReportsDegradedMode()
    {
        var (embedder, repo, _, _, service) = CreateService();
        var memoryRecordId = Guid.NewGuid();

        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("embedding unavailable"));
        repo.FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                "src/Foo.cs",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ThreadMemoryMatchDto(
                    memoryRecordId,
                    "701",
                    "/src/Foo.cs",
                    "Validate the config before using it as a connection string.",
                    0f,
                    "exact_file_fallback"),
            ]);

        var match = await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "/src/Foo.cs",
            "Validate the configuration before using it as the connection string.");

        Assert.True(match.IsDuplicate);
        Assert.Equal("historical_similarity_match", match.ReasonCode);
        Assert.True(match.IsDegraded);
        Assert.Contains("thread_memory_embedding", match.DegradedComponents);
        Assert.Contains("pull_request_file_path_memory", match.FallbackChecks);
        Assert.Equal(memoryRecordId, match.MemoryRecordId);
    }

    [Fact]
    public async Task FindDuplicateSuppressionMatchAsync_EmbeddingFailsOnce_SkipsRepeatedEmbeddingCallsForSameClient()
    {
        var (embedder, repo, _, _, service) = CreateService();

        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("embedding unavailable"));
        repo.FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                "src/Foo.cs",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());

        await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "/src/Foo.cs",
            "First finding text.");

        await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "/src/Foo.cs",
            "Second finding text.");

        await embedder.Received(1)
            .GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>());
        await repo.Received(2)
            .FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                "src/Foo.cs",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("/src/Foo.cs")]
    [InlineData("src/Foo.cs")]
    [InlineData("src\\Foo.cs")]
    public async Task FindDuplicateSuppressionMatchAsync_EitherPathForm_QueriesTheCanonicalStoredForm(string candidateFilePath)
    {
        // The suppression lookup and the review-time lookup share one stored form. If they disagree, one of
        // them silently stops matching.
        var (embedder, repo, _, _, service) = CreateService();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("embedding unavailable"));
        repo.FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<ThreadMemoryMatchDto>());

        await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            candidateFilePath,
            "Validate the configuration before using it.");

        await repo.Received(1)
            .FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                "src/Foo.cs",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FindDuplicateSuppressionMatchAsync_RepositoryFails_ReturnsNoMatchWithDegradedReason()
    {
        var (embedder, repo, _, _, service) = CreateService();

        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), ClientId, Arg.Any<CancellationToken>())
            .Returns([0.5f]);
        repo.FindSimilarInPullRequestAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                Arg.Any<float[]>(),
                Arg.Any<int>(),
                Arg.Any<float>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("repository unavailable"));
        repo.FindByPullRequestFilePathAsync(
                ClientId,
                Host,
                Project,
                "repo-1",
                42,
                "src/Foo.cs",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("repository unavailable"));

        var match = await service.FindDuplicateSuppressionMatchAsync(
            ClientId,
            Host,
            Project,
            "repo-1",
            42,
            "/src/Foo.cs",
            "Validate the configuration before using it.");

        Assert.False(match.IsDuplicate);
        Assert.True(match.IsDegraded);
        Assert.Contains("thread_memory_repository", match.DegradedComponents);
        Assert.Contains("repository lookups", match.DegradedCause ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static (
        IThreadMemoryEmbedder embedder,
        IThreadMemoryRepository repo,
        IProtocolRecorder recorder,
        IMemoryActivityLog activityLog,
        ThreadMemoryService service) CreateService()
    {
        return CreateService(out _);
    }

    private static (
        IThreadMemoryEmbedder embedder,
        IThreadMemoryRepository repo,
        IProtocolRecorder recorder,
        IMemoryActivityLog activityLog,
        ThreadMemoryService service) CreateService(out IChatClient chatClient)
    {
        return CreateService(out chatClient, out _);
    }

    private static (
        IThreadMemoryEmbedder embedder,
        IThreadMemoryRepository repo,
        IProtocolRecorder recorder,
        IMemoryActivityLog activityLog,
        ThreadMemoryService service) CreateService(
            out IChatClient chatClient,
            out IMemoryReconsiderationPromptBuilder reconsiderationPromptBuilder)
    {
        var embedder = Substitute.For<IThreadMemoryEmbedder>();
        var repo = Substitute.For<IThreadMemoryRepository>();
        var recorder = Substitute.For<IProtocolRecorder>();
        var activityLog = Substitute.For<IMemoryActivityLog>();
        var opts = Microsoft.Extensions.Options.Options.Create(new AiReviewOptions());
        var logger = Substitute.For<ILogger<ThreadMemoryService>>();
        chatClient = Substitute.For<IChatClient>();

        var reconsiderationPrompts = Substitute.For<IMemoryReconsiderationPromptBuilder>();
        reconsiderationPrompts.BuildSystemPrompt(Arg.Any<ReviewSystemContext?>()).Returns("reconsideration system prompt");
        reconsiderationPrompts.BuildUserMessage(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<ThreadMemoryMatchDto>>(),
                Arg.Any<ReviewSystemContext?>())
            .Returns("reconsideration user message");

        reconsiderationPromptBuilder = reconsiderationPrompts;

        var service = new ThreadMemoryService(embedder, repo, recorder, activityLog, opts, logger, reconsiderationPrompts, chatClient);
        return (embedder, repo, recorder, activityLog, service);
    }
}
