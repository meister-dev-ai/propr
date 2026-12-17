// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Diagnostics;

public sealed class EfReviewDiagnosticsReaderTests
{
    [Theory]
    [InlineData("Completed", true)]
    [InlineData("Partial", true)]
    [InlineData("Skipped", false)]
    public async Task ReviewGroupProjectsMembershipAndFindingsOnOverviewAndPassDetail(string outcome, bool showsFindings)
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://forgejo.example", "project", "repo", 91, 1);
        var group = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "Group 1",
            PassKind = "Baseline",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = outcome,
            TotalInputTokens = 130,
            TotalOutputTokens = 42,
        };
        group.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = group.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewGroupStarted,
                OccurredAt = group.StartedAt,
                OutputSummary = """{"label":"Group 1","filePaths":["src/Caller.cs","src/Callee.cs"],"estimatedInputTokens":100,"inputTokenBudget":500}""",
            });
        job.Protocols.Add(group);
        foreach (var path in new[] { "src/Caller.cs", "src/Callee.cs", "src/Outside.cs" })
        {
            var file = new ReviewFileResult(job.Id, path);
            file.MarkCompleted(
                path.EndsWith("Caller.cs", StringComparison.Ordinal) ? "Group finding summary" : string.Empty,
                [
                    new ReviewComment(path, 10, CommentSeverity.Warning, "Baseline finding"),
                    new ReviewComment(path, 20, CommentSeverity.Warning, "Augmentation finding") { OriginPassKind = "MultiPassUnion" },
                ]);
            job.FileReviewResults.Add(file);
        }

        await using (var seed = new MeisterProPRDbContext(options))
        {
            seed.ReviewJobs.Add(job);
            await seed.SaveChangesAsync();
        }

        await using var read = new MeisterProPRDbContext(options);
        var factory = new TestDbContextFactory(options);
        var reader = new EfReviewDiagnosticsReader(new JobRepository(read, factory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies), factory);

        var overview = await reader.GetJobProtocolAsync(job.Id, includeEvents: false);
        Assert.NotNull(overview);
        var detailed = await reader.GetJobProtocolPassAsync(job.Id, group.Id);

        Assert.All(
            new[] { Assert.Single(overview.Protocols), detailed }, pass =>
            {
                Assert.NotNull(pass);
                Assert.Null(pass.FileResultId);
                Assert.Equal(130, pass.TotalInputTokens);
                var membership = Assert.IsType<ProtocolReviewGroupDto>(pass.ReviewGroup);
                Assert.Equal("Group 1", membership.Label);
                Assert.Equal(new[] { "src/Caller.cs", "src/Callee.cs" }, membership.FilePaths);
                Assert.Equal(100, membership.EstimatedInputTokens);
                Assert.Equal(500, membership.InputTokenBudget);
                if (showsFindings)
                {
                    Assert.Equal("Group finding summary", pass.FinalSummary);
                    var findings = pass.FinalComments;
                    Assert.NotNull(findings);
                    Assert.Equal(membership.FilePaths, findings.Select(comment => comment.FilePath));
                    Assert.All(findings, finding => Assert.Equal("Baseline", finding.OriginPassKind));
                }
                else
                {
                    Assert.Null(pass.FinalSummary);
                    Assert.Null(pass.FinalComments);
                }
            });
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Partial")]
    public async Task EarlierGroupProjectsOnlyCompletedCheckpointsProvenToBelongToItsAttempt(string outcome)
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://forgejo.example", "project", "repo", 91, 1)
        {
            RetryCount = 1,
        };
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(), JobId = job.Id, AttemptNumber = 1, Label = "Group 1",
            PassKind = "Baseline", StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Outcome = outcome,
        };
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(), ProtocolId = protocol.Id, Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewGroupStarted, OccurredAt = protocol.StartedAt,
                OutputSummary = """
                                {"label":"Group 1","filePaths":["src/A.cs","src/B.cs","src/C.cs","src/D.cs","src/E.cs"],"estimatedInputTokens":100,"inputTokenBudget":500,"leaseGeneration":1}
                                """,
            });
        job.Protocols.Add(protocol);
        foreach (var (path, attempt, lease) in new (string, int?, int)[]
                     { ("src/A.cs", 1, 1), ("src/B.cs", 2, 1), ("src/C.cs", null, 1), ("src/D.cs", 1, 1), ("src/E.cs", 1, 2) })
        {
            var file = new ReviewFileResult(job.Id, path);
            if (attempt.HasValue)
            {
                file.RecordModelEvidence(new ModelReviewEvidence { JobId = job.Id, FilePath = path, Attempt = attempt.Value, LeaseGeneration = lease });
            }

            if (path == "src/D.cs")
            {
                file.MarkFailed("Could not verify the file");
            }
            else
            {
                file.MarkCompleted(path, [new ReviewComment(path, 10, CommentSeverity.Warning, "Review finding")]);
            }

            job.FileReviewResults.Add(file);
        }

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<ReviewJob?>(job));
        var reader = new EfReviewDiagnosticsReader(repository);

        var overview = await reader.GetJobProtocolAsync(job.Id);

        Assert.NotNull(overview);
        var pass = Assert.Single(overview.Protocols);
        Assert.Equal(5, pass.ReviewGroup?.FilePaths.Count);
        Assert.Equal("src/A.cs", pass.FinalSummary);
        Assert.Equal("src/A.cs", Assert.Single(pass.FinalComments!).FilePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumedGroupAppearsOnceWithOnlyInheritedFindingsAndSanitizedEvents(bool readFromStore)
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;
        var clientId = Guid.NewGuid();
        var sourceJob = new ReviewJob(Guid.NewGuid(), clientId, "https://forgejo.example", "project", "repo", 91, 1);
        var currentJob = new ReviewJob(Guid.NewGuid(), clientId, "https://forgejo.example", "project", "repo", 91, 1);
        var sourceGroup = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(), JobId = sourceJob.Id, AttemptNumber = 1, Label = "Group 1",
            PassKind = "Baseline", StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Outcome = "Partial",
            TotalInputTokens = 130, TotalOutputTokens = 42, TotalCachedInputTokens = 12,
        };
        var ambiguousGroup = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(), JobId = sourceJob.Id, AttemptNumber = 2, Label = "Group 2",
            PassKind = "Baseline", StartedAt = sourceGroup.StartedAt,
            CompletedAt = sourceGroup.CompletedAt!.Value.AddSeconds(1), Outcome = "Completed",
        };
        sourceGroup.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(), ProtocolId = sourceGroup.Id, Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewGroupStarted, OccurredAt = sourceGroup.StartedAt,
                OutputSummary = """
                                {"label":"Group 1","filePaths":["src/A.cs","src/B.cs","src/Fresh.cs","src/NoProof.cs","src/Unique.cs","src/Individual.cs"],"estimatedInputTokens":100,"inputTokenBudget":500}
                                """,
            });
        sourceGroup.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(), ProtocolId = sourceGroup.Id, Kind = ProtocolEventKind.AiCall,
                Name = "ai_call_iter_1", OccurredAt = sourceGroup.StartedAt, InputTextSample = "Original prompt",
                SystemPrompt = "Original instructions", OutputSummary = "Original answer",
            });
        ambiguousGroup.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(), ProtocolId = ambiguousGroup.Id, Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewGroupStarted, OccurredAt = ambiguousGroup.StartedAt,
                OutputSummary = """{"label":"Group 2","filePaths":["src/NoProof.cs","src/Unrelated.cs"],"estimatedInputTokens":100,"inputTokenBudget":500}""",
            });
        sourceJob.Protocols.Add(sourceGroup);
        sourceJob.Protocols.Add(ambiguousGroup);
        foreach (var memberPath in new[] { "src/A.cs", "src/B.cs", "src/NoProof.cs", "src/Unique.cs", "src/Individual.cs" })
        {
            var sourceResult = new ReviewFileResult(sourceJob.Id, memberPath);
            if (memberPath is "src/A.cs" or "src/B.cs")
            {
                sourceResult.RecordModelEvidence(new ModelReviewEvidence { JobId = sourceJob.Id, FilePath = memberPath, Attempt = sourceGroup.AttemptNumber });
            }

            sourceResult.MarkCompleted("Source summary", [new ReviewComment(memberPath, 10, CommentSeverity.Warning, "Source finding")]);
            sourceJob.FileReviewResults.Add(sourceResult);
            currentJob.FileReviewResults.Add(ReviewFileResult.CreateResumed(currentJob.Id, sourceResult));
        }

        var failedSourcePass = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(), JobId = sourceJob.Id,
            FileResultId = sourceJob.FileReviewResults.Single(file => file.FilePath == "src/A.cs").Id,
            AttemptNumber = 1, Label = "src/A.cs", StartedAt = sourceGroup.StartedAt.AddSeconds(-1),
            CompletedAt = sourceGroup.StartedAt, Outcome = "Failed",
        };
        sourceJob.Protocols.Add(failedSourcePass);

        var completedIndividualPass = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(), JobId = sourceJob.Id,
            FileResultId = sourceJob.FileReviewResults.Single(file => file.FilePath == "src/Individual.cs").Id,
            AttemptNumber = 2, Label = "src/Individual.cs", StartedAt = sourceGroup.StartedAt.AddSeconds(1),
            CompletedAt = sourceGroup.CompletedAt!.Value.AddSeconds(-1), Outcome = "Completed",
        };
        sourceJob.Protocols.Add(completedIndividualPass);

        var freshResult = new ReviewFileResult(currentJob.Id, "src/Fresh.cs");
        freshResult.MarkCompleted("Fresh summary", [new ReviewComment("src/Fresh.cs", 15, CommentSeverity.Warning, "Fresh finding")]);
        currentJob.FileReviewResults.Add(freshResult);

        await using (var seed = new MeisterProPRDbContext(options))
        {
            seed.ReviewJobs.AddRange(sourceJob, currentJob);
            await seed.SaveChangesAsync();
        }

        await using var read = new MeisterProPRDbContext(options);
        var factory = new TestDbContextFactory(options);
        var reader = new EfReviewDiagnosticsReader(
            new JobRepository(read, factory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies),
            readFromStore ? factory : null);

        var overview = await reader.GetJobProtocolAsync(currentJob.Id, includeEvents: false);
        Assert.NotNull(overview);
        var detail = await reader.GetJobProtocolPassAsync(currentJob.Id, sourceGroup.Id);
        Assert.Null(await reader.GetJobProtocolPassAsync(currentJob.Id, ambiguousGroup.Id));
        Assert.Null(await reader.GetJobProtocolPassAsync(currentJob.Id, failedSourcePass.Id));
        var individual = Assert.Single(overview.Protocols, pass => pass.Id == completedIndividualPass.Id);
        Assert.Equal("src/Individual.cs", individual.Label);
        Assert.NotNull(await reader.GetJobProtocolPassAsync(currentJob.Id, completedIndividualPass.Id));

        Assert.All(
            new[] { Assert.Single(overview.Protocols, pass => pass.Id == sourceGroup.Id), detail }, pass =>
            {
                Assert.NotNull(pass);
                Assert.Equal(sourceGroup.Id, pass.Id);
                Assert.True(pass.IsInherited);
                Assert.Equal(sourceJob.Id, pass.Inheritance?.SourceJobId);
                Assert.Null(pass.Inheritance?.SourceFileResultId);
                Assert.Null(pass.FileResultId);
                Assert.Null(pass.TotalInputTokens);
                Assert.Null(pass.TotalOutputTokens);
                Assert.Null(pass.TotalCachedInputTokens);
                Assert.Equal(
                    new[] { "src/A.cs", "src/B.cs", "src/Fresh.cs", "src/NoProof.cs", "src/Unique.cs", "src/Individual.cs" }, pass.ReviewGroup?.FilePaths);
                Assert.Equal(new[] { "src/A.cs", "src/B.cs", "src/Unique.cs" }, pass.FinalComments!.Select(comment => comment.FilePath));
                var aiEvent = Assert.Single(pass.Events, evt => evt.Name == "ai_call_iter_1");
                Assert.Null(aiEvent.InputTextSample);
                Assert.Null(aiEvent.SystemPrompt);
                Assert.DoesNotContain("Original answer", aiEvent.OutputSummary ?? string.Empty);
            });
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenJobUsesAgenticFileByFile_ProjectsStrategyContextAndFileOutcome()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 11, 2);

        var fileResult = new ReviewFileResult(job.Id, "src/Foo.cs");
        fileResult.MarkCompleted("Per-file summary", []);
        job.FileReviewResults.Add(fileResult);

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            FileResultId = fileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewStrategySelected,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-3),
                InputTextSample = "{\"strategy\":\"agentic_file_by_file\"}",
                OutputSummary = "{\"strategy\":\"AgenticFileByFile\"}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.AgenticFilePlanCreated,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample = "{\"stage\":\"planning\"}",
                OutputSummary = "{\"anchorFilePath\":\"src/Foo.cs\"}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.Equal(ScmProvider.AzureDevOps, returnedProtocol.Provider);
        Assert.Equal("https://dev.azure.com/org", returnedProtocol.ProviderScopePath);
        Assert.Equal("proj", returnedProtocol.ProviderProjectKey);
        Assert.Equal("repo", returnedProtocol.RepositoryId);
        Assert.Equal(11, returnedProtocol.PullRequestId);

        Assert.NotNull(returnedProtocol.FileOutcome);
        Assert.Equal("src/Foo.cs", returnedProtocol.FileOutcome!.FilePath);
        Assert.True(returnedProtocol.FileOutcome.IsComplete);
        Assert.False(returnedProtocol.FileOutcome.IsFailed);
        Assert.False(returnedProtocol.FileOutcome.IsExcluded);
        Assert.False(returnedProtocol.FileOutcome.IsCarriedForward);
        Assert.False(returnedProtocol.FileOutcome.IsDegraded);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenJobContainsCommentRelevanceEvents_ReturnsNamesAndPayloadsUnchanged()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.CommentRelevanceFilterDegraded,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample = "{\"degradedComponents\":[\"comment_relevance_evaluator\"],\"fallbackChecks\":[\"pre_filter_comments_retained\"]}",
                OutputSummary = "{\"discarded\":[{\"message\":\"Overall cleanup suggestion.\",\"reasonCodes\":[\"summary_level_only\"]}]}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.CommentRelevanceFilterSelectionFallback,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample = "{\"degradedCause\":\"Selected filter missing.\"}",
                OutputSummary = "{\"decisionSources\":{\"fallback_mode\":1}}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(job.ClientId, result!.ClientId);
        var returnedProtocol = Assert.Single(result.Protocols);
        Assert.Equal("src/Foo.cs", returnedProtocol.Label);

        var degradedEvent = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.CommentRelevanceFilterDegraded);
        Assert.Contains("comment_relevance_evaluator", degradedEvent.InputTextSample ?? string.Empty);
        Assert.Contains("summary_level_only", degradedEvent.OutputSummary ?? string.Empty);

        var fallbackEvent = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.CommentRelevanceFilterSelectionFallback);
        Assert.Contains("Selected filter missing.", fallbackEvent.InputTextSample ?? string.Empty);
        Assert.Contains("fallback_mode", fallbackEvent.OutputSummary ?? string.Empty);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenJobContainsFinalGateEvents_ReturnsNamesAndPayloadsUnchanged()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "synthesis",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewFindingGateSummary,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample = "{\"candidateCount\":3,\"publishCount\":1,\"summaryOnlyCount\":1,\"dropCount\":1}",
                OutputSummary =
                    "{\"candidateCount\":3,\"publishCount\":1,\"summaryOnlyCount\":1,\"dropCount\":1,\"categoryCounts\":{\"cross_cutting\":1},\"invariantBlockedCount\":1}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewFindingGateDecision,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample = "{\"candidateCount\":3,\"publishCount\":1,\"summaryOnlyCount\":1,\"dropCount\":1}",
                OutputSummary =
                    "{\"findingId\":\"finding-001\",\"disposition\":\"Drop\",\"category\":\"per_file_comment\",\"provenance\":{\"originKind\":\"per_file_comment\",\"generatedByStage\":\"per_file_review\",\"sourceFilePath\":\"src/Foo.cs\"},\"evidence\":null,\"reasonCodes\":[\"invariant_contradiction\"],\"blockedInvariantIds\":[\"review_comment_message_required\"],\"ruleSource\":\"invariant_contradiction_rules\",\"summaryText\":null}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var returnedProtocol = Assert.Single(result!.Protocols);

        var summaryEvent = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.ReviewFindingGateSummary);
        Assert.Contains("summaryOnlyCount", summaryEvent.InputTextSample ?? string.Empty);
        Assert.Contains("invariantBlockedCount", summaryEvent.OutputSummary ?? string.Empty);

        var decisionEvent = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.ReviewFindingGateDecision);
        Assert.Contains("finding-001", decisionEvent.OutputSummary ?? string.Empty);
        Assert.Contains("review_comment_message_required", decisionEvent.OutputSummary ?? string.Empty);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenProtocolContainsSessionEvents_PreservesSessionTurnAndFallbackPayloads()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 8, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewAgentSessionBinding,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-3),
                InputTextSample =
                    "{" +
                    "\"sessionOwnerId\":\"session-1\",\"conversationOwnerId\":\"session-1\",\"bindingMethod\":\"created_remote_thread\",\"bindingOutcome\":\"succeeded\",\"promptMode\":\"InitialBind\",\"remoteConversationId\":\"conv-1\",\"sessionMode\":\"ProviderManagedSession\"" +
                    "}",
                OutputSummary =
                    "{" +
                    "\"providerResponseId\":\"resp-1\"" +
                    "}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewAgentSessionTurn,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample =
                    "{" +
                    "\"turnNumber\":2,\"sessionMode\":\"ProviderManagedSession\",\"contextStrategy\":\"DeltaContext\",\"promptMode\":\"CurrentPromptOnly\",\"usedRemoteConversation\":true,\"usedLocalReplay\":false,\"remoteConversationId\":\"conv-1\",\"providerSessionId\":\"conv-1\",\"providerResponseId\":\"resp-2\"" +
                    "}",
                OutputSummary =
                    "{" +
                    "\"outputSample\":\"Working set refined.\",\"continuationHandle\":{\"handleType\":\"ProviderSession\",\"handleId\":\"conv-1\"}" +
                    "}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewAgentSessionFallback,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample =
                    "{" +
                    "\"fromMode\":\"ProviderManagedSession\",\"toMode\":\"LocalManagedSession\",\"reason\":\"provider_session_continue_failed\",\"turnNumber\":2" +
                    "}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.NotNull(returnedProtocol.AgentSession);
        Assert.True(returnedProtocol.AgentSession!.UsedManagedRemoteConversation);
        Assert.Equal("conv-1", returnedProtocol.AgentSession.RemoteConversationId);
        Assert.Equal("created_remote_thread", returnedProtocol.AgentSession.BindingMethod);
        Assert.Equal("succeeded", returnedProtocol.AgentSession.BindingOutcome);
        Assert.Equal("InitialBind", returnedProtocol.AgentSession.PromptMode);
        Assert.True(returnedProtocol.AgentSession.UsedLocalReplay);
        Assert.Equal("provider_session_continue_failed", returnedProtocol.AgentSession.FallbackReason);

        var binding = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.ReviewAgentSessionBinding);
        Assert.Contains("created_remote_thread", binding.InputTextSample ?? string.Empty);
        Assert.Contains("resp-1", binding.OutputSummary ?? string.Empty);

        var sessionTurn = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.ReviewAgentSessionTurn);
        Assert.Contains("ProviderManagedSession", sessionTurn.InputTextSample ?? string.Empty);
        Assert.Contains("DeltaContext", sessionTurn.InputTextSample ?? string.Empty);
        Assert.Contains("CurrentPromptOnly", sessionTurn.InputTextSample ?? string.Empty);
        Assert.Contains("ProviderSession", sessionTurn.OutputSummary ?? string.Empty);

        var fallback = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.ReviewAgentSessionFallback);
        Assert.Contains("provider_session_continue_failed", fallback.InputTextSample ?? string.Empty);
        Assert.Contains("LocalManagedSession", fallback.InputTextSample ?? string.Empty);
        Assert.Null(fallback.OutputSummary);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenProtocolContainsOnlyBindingEvent_ProjectsManagedConversationWithoutFallback()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 9, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewAgentSessionBinding,
                OccurredAt = DateTimeOffset.UtcNow,
                InputTextSample =
                    "{" +
                    "\"sessionOwnerId\":\"session-1\",\"conversationOwnerId\":\"session-1\",\"bindingMethod\":\"created_remote_thread\",\"bindingOutcome\":\"succeeded\",\"promptMode\":\"InitialBind\",\"remoteConversationId\":\"conv-9\",\"sessionMode\":\"ProviderManagedSession\"" +
                    "}",
                OutputSummary = "{\"providerResponseId\":\"resp-9\"}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.NotNull(returnedProtocol.AgentSession);
        Assert.True(returnedProtocol.AgentSession!.UsedManagedRemoteConversation);
        Assert.Equal("conv-9", returnedProtocol.AgentSession.RemoteConversationId);
        Assert.Equal("created_remote_thread", returnedProtocol.AgentSession.BindingMethod);
        Assert.Equal("succeeded", returnedProtocol.AgentSession.BindingOutcome);
        Assert.Equal("InitialBind", returnedProtocol.AgentSession.PromptMode);
        Assert.False(returnedProtocol.AgentSession.UsedLocalReplay);
        Assert.Null(returnedProtocol.AgentSession.FallbackReason);
    }

    [Theory]
    [InlineData("blocked_scope_violation")]
    [InlineData("blocked_budget_exhausted")]
    [InlineData("failed")]
    public async Task GetJobProtocolAsync_WhenAgenticStageBTraceIncludesRuntimeStatuses_PreservesStatusPayload(string runtimeStatus)
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 12, 1);

        var fileResult = new ReviewFileResult(job.Id, "src/Foo.cs");
        fileResult.MarkCompleted("Per-file summary", []);
        job.FileReviewResults.Add(fileResult);

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            FileResultId = fileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.AgenticFileDegraded,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample = "{\"stage\":\"investigation\",\"taskId\":\"task-001\"}",
                OutputSummary =
                    $"{{\"Status\":\"degraded\",\"ToolUsage\":[{{\"ToolName\":\"get_file_content\",\"Status\":\"{runtimeStatus}\",\"Target\":\"src/Foo.cs\"}}],\"Degraded\":true,\"candidateCount\":0}}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedProtocol = Assert.Single(result!.Protocols);
        var degradedEvent = Assert.Single(returnedProtocol.Events, e => e.Name == ReviewProtocolEventNames.AgenticFileDegraded);
        Assert.Contains(runtimeStatus, degradedEvent.OutputSummary ?? string.Empty);
        Assert.True(returnedProtocol.FileOutcome!.IsDegraded);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenFileProtocolContainsFollowUpEvents_ProjectsFollowUpUsageTriggerCompletionAndDependency()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 15, 1);

        var fileResult = new ReviewFileResult(job.Id, "src/Foo.cs");
        fileResult.MarkCompleted("Per-file summary", []);
        job.FileReviewResults.Add(fileResult);

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            FileResultId = fileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.AgenticFilePlanCreated,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-3),
                InputTextSample = "{\"strategy\":\"agentic_file_by_file\",\"stage\":\"planning\",\"file\":\"src/Foo.cs\"}",
                OutputSummary =
                    "{\"anchorFilePath\":\"src/Foo.cs\",\"investigationTasks\":[{\"taskId\":\"task-001\",\"triggerFamily\":\"dispatch_or_registration\"}]}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.AgenticFileInvestigationResult,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample =
                    "{\"strategy\":\"agentic_file_by_file\",\"stage\":\"investigation\",\"taskId\":\"task-001\",\"anchorFile\":\"src/Foo.cs\"}",
                OutputSummary =
                    "{\"status\":\"completed\",\"degraded\":false,\"diagnosticsOnly\":false,\"evidenceSetId\":\"evidence-task-001\",\"candidateCount\":1}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.AgenticFileFollowUpDependencyRecorded,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample =
                    "{\"anchorFile\":\"src/Foo.cs\",\"taskId\":\"task-001\",\"triggerFamily\":\"dispatch_or_registration\"}",
                OutputSummary =
                    "{\"dependencyRecorded\":true,\"evidenceSetId\":\"evidence-task-001\",\"findingId\":\"finding-001\",\"relatedFindingIds\":[\"finding-001\"]}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.NotNull(returnedProtocol.FollowUp);
        Assert.True(returnedProtocol.FollowUp!.Used);
        Assert.Equal("dispatch_or_registration", returnedProtocol.FollowUp.TriggerFamily);
        Assert.True(returnedProtocol.FollowUp.CompletedSuccessfully);
        Assert.True(returnedProtocol.FollowUp.DependencyRecorded);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenProtocolContainsRepeatedJudgmentDecision_ProjectsDecisionDetails()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 16, 1);

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "synthesis",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.RepeatedJudgmentDecision,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample =
                    "{\"findingId\":\"candidate-001\",\"evidenceSetId\":\"evidence-task-001\",\"sourceOriginId\":\"task-001\"}",
                OutputSummary =
                    "{\"agreementState\":\"Agreed\",\"recommendedDisposition\":\"Publish\",\"usedSameEvidenceSet\":true,\"reasonCodes\":[\"verified_bounded_claim_support\"]}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.NotNull(returnedProtocol.RepeatedJudgment);
        Assert.Equal("candidate-001", returnedProtocol.RepeatedJudgment!.FindingId);
        Assert.Equal("evidence-task-001", returnedProtocol.RepeatedJudgment.EvidenceSetId);
        Assert.Equal("Agreed", returnedProtocol.RepeatedJudgment.AgreementState);
        Assert.Equal("Publish", returnedProtocol.RepeatedJudgment.RecommendedDisposition);
        Assert.True(returnedProtocol.RepeatedJudgment.UsedSameEvidenceSet);
        Assert.Contains(ReviewFindingGateReasonCodes.VerifiedBoundedClaimSupport, returnedProtocol.RepeatedJudgment.ReasonCodes);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenProtocolContainsProRvEvents_ProjectsProRvVisibility()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 17, 1);

        var fileResult = new ReviewFileResult(job.Id, "src/Foo.cs");
        fileResult.MarkCompleted("Per-file summary", []);
        job.FileReviewResults.Add(fileResult);

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            FileResultId = fileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ReviewPipelineProfileApplied,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-4),
                InputTextSample = "{\"filePath\":\"src/Foo.cs\",\"profileId\":\"agentic-baseline\",\"strategy\":\"AgenticFileByFile\"}",
                OutputSummary =
                    $"{{\"profileId\":\"agentic-baseline\",\"dispatchStageIds\":[\"{"agentic.prorv-prefilter"}\"],\"perFileStageIds\":[\"agentic.confidence-floor\"],\"finalizationStageIds\":[\"{ReviewPipelineProfileProvider.FinalizeStageFamilyId}\"]}}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ProRVPrefilterStarted,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-3),
                InputTextSample =
                    $"{{\"purpose\":\"ProRVPrefilter\",\"filePath\":\"src/Foo.cs\",\"stageId\":\"{"agentic.prorv-prefilter"}\",\"details\":null}}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.AiCall,
                Name = ReviewProtocolEventNames.ProRVPrefilterAiCall,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTextSample =
                    $"{{\"purpose\":\"ProRVPrefilter\",\"filePath\":\"src/Foo.cs\",\"stageId\":\"{"agentic.prorv-prefilter"}\",\"status\":\"Success\",\"language\":\"csharp\",\"runtimeSource\":\"dedicated_runtime\"}}",
                SystemPrompt =
                    $"{{\"purpose\":\"ProRVPrefilter\",\"stageId\":\"{"agentic.prorv-prefilter"}\",\"modelId\":\"gpt-5.4-mini\",\"runtimeSource\":\"dedicated_runtime\"}}",
                OutputSummary = "{\"ranked_checks\":[]}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ProRVPrefilterCompleted,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample =
                    $"{{\"purpose\":\"ProRVPrefilter\",\"filePath\":\"src/Foo.cs\",\"stageId\":\"{"agentic.prorv-prefilter"}\",\"details\":null}}",
                OutputSummary =
                    "{\"runtimeSource\":\"dedicated_runtime\",\"modelId\":\"gpt-5.4-mini\",\"proRvStatus\":\"Success\",\"guidanceCount\":1,\"language\":\"csharp\"}",
            });
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.ProRVFocusedGuidanceApplied,
                OccurredAt = DateTimeOffset.UtcNow,
                InputTextSample = "{\"filePath\":\"src/Foo.cs\",\"promptKind\":\"agentic_file_planning\",\"applied\":true,\"guidanceCount\":1}",
                OutputSummary = "{\"guidanceIds\":[\"js/incomplete-sanitization\"]}",
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedProtocol = Assert.Single(result!.Protocols);
        Assert.NotNull(returnedProtocol.ProRvPrefilter);
        Assert.True(returnedProtocol.ProRvPrefilter!.Selected);
        Assert.True(returnedProtocol.ProRvPrefilter.AiCallRecorded);
        Assert.Equal("completed", returnedProtocol.ProRvPrefilter.ExecutionState);
        Assert.Equal("agentic.prorv-prefilter", returnedProtocol.ProRvPrefilter.StageId);
        Assert.Equal("dedicated_runtime", returnedProtocol.ProRvPrefilter.RuntimeSource);
        Assert.Equal("gpt-5.4-mini", returnedProtocol.ProRvPrefilter.ModelId);
        Assert.Equal("csharp", returnedProtocol.ProRvPrefilter.Language);
        Assert.Equal("Success", returnedProtocol.ProRvPrefilter.PrefilterStatus);
        Assert.Equal(1, returnedProtocol.ProRvPrefilter.GuidanceCount);
        Assert.True(returnedProtocol.ProRvPrefilter.GuidanceApplied);
        Assert.Equal("agentic_file_planning", returnedProtocol.ProRvPrefilter.AppliedPromptKind);
        Assert.Contains("js/incomplete-sanitization", returnedProtocol.ProRvPrefilter.AppliedGuidanceIds);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenCurrentJobContainsResumedFileResult_IncludesInheritedSourceProtocol()
    {
        var sourceJob = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 27, 3);

        var sourceFileResult = new ReviewFileResult(sourceJob.Id, "src/Inherited.cs");
        sourceFileResult.MarkCompleted(
            "Inherited summary",
            [new ReviewComment("src/Inherited.cs", 42, CommentSeverity.Warning, "Inherited comment")]);
        sourceJob.FileReviewResults.Add(sourceFileResult);

        var olderFailedProtocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = sourceJob.Id,
            AttemptNumber = 1,
            Label = "src/Inherited.cs",
            FileResultId = sourceFileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-9),
            Outcome = "Failed",
        };
        olderFailedProtocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = olderFailedProtocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = "failed_event",
                OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-9),
                Error = "boom",
            });

        var sourceProtocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = sourceJob.Id,
            AttemptNumber = 2,
            Label = "src/Inherited.cs",
            FileResultId = sourceFileResult.Id,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-8),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-7),
            Outcome = "Completed",
            TotalInputTokens = 120,
            TotalOutputTokens = 45,
            IterationCount = 3,
            ToolCallCount = 2,
        };
        sourceProtocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = sourceProtocol.Id,
                Kind = ProtocolEventKind.AiCall,
                Name = "ai_call_iter_1",
                OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-7),
                InputTokens = 120,
                OutputTokens = 45,
                InputTextSample = "user prompt",
                SystemPrompt = "system prompt",
                OutputSummary = "source output",
            });

        sourceJob.Protocols.Add(olderFailedProtocol);
        sourceJob.Protocols.Add(sourceProtocol);

        var currentJob = new ReviewJob(Guid.NewGuid(), sourceJob.ClientId, "https://dev.azure.com/org", "proj", "repo", 27, 3);

        var freshProtocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = currentJob.Id,
            AttemptNumber = 3,
            Label = "synthesis",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            Outcome = "Completed",
        };
        currentJob.Protocols.Add(freshProtocol);

        var resumedFileResult = ReviewFileResult.CreateResumed(currentJob.Id, sourceFileResult);
        currentJob.FileReviewResults.Add(resumedFileResult);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(currentJob.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(currentJob));
        repository.GetByIdWithProtocolsAsync(sourceJob.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(sourceJob));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(currentJob.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(2, result!.Protocols.Count);

        var inherited = Assert.Single(result.Protocols, protocol => protocol.IsInherited);
        Assert.Equal(currentJob.Id, inherited.JobId);
        Assert.Equal(resumedFileResult.Id, inherited.FileResultId);
        Assert.Equal("src/Inherited.cs", inherited.Label);
        Assert.Equal("Inherited summary", inherited.FinalSummary);
        Assert.Single(inherited.FinalComments!);
        Assert.Equal("Inherited comment", inherited.FinalComments![0].Message);
        Assert.NotNull(inherited.FileOutcome);
        Assert.True(inherited.FileOutcome!.IsComplete);
        Assert.False(inherited.FileOutcome.IsCarriedForward);
        Assert.Equal("src/Inherited.cs", inherited.FileOutcome.FilePath);
        Assert.NotNull(inherited.Inheritance);
        Assert.Equal(sourceJob.Id, inherited.Inheritance!.SourceJobId);
        Assert.Equal(sourceFileResult.Id, inherited.Inheritance.SourceFileResultId);
        Assert.Equal(sourceProtocol.Id, inherited.Inheritance.SourceProtocolId);
        Assert.Equal(sourceProtocol.CompletedAt, inherited.Inheritance.SourceCompletedAt);
        Assert.Single(inherited.Events);
        Assert.Equal("ai_call_iter_1", inherited.Events[0].Name);
        Assert.Null(inherited.Events[0].InputTextSample);
        Assert.Null(inherited.Events[0].SystemPrompt);
        Assert.Equal("ai-call", inherited.Events[0].EventCategory);
        Assert.Equal(
            "Inherited event payload omitted from this view to keep large same-revision retry traces responsive. Open the source job protocol to inspect the original captured body.",
            inherited.Events[0].OutputSummary);

        var current = Assert.Single(result.Protocols, protocol => !protocol.IsInherited);
        Assert.Equal(currentJob.Id, current.JobId);
        Assert.Equal("synthesis", current.Label);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenDbContextFactoryIsAvailable_LoadsOnlyLinkedInheritedSourceProtocols()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;

        var sourceJobId = Guid.NewGuid();
        var sourceFileResultId = Guid.NewGuid();
        var sourceProtocolId = Guid.NewGuid();
        var currentJobId = Guid.NewGuid();
        var currentClientId = Guid.NewGuid();
        var priorFileResult = new ReviewFileResult(sourceJobId, "src/Inherited.cs");
        priorFileResult.MarkCompleted(
            "Inherited summary",
            [new ReviewComment("src/Inherited.cs", 7, CommentSeverity.Warning, "Inherited comment")]);

        await using (var seedDb = new MeisterProPRDbContext(options))
        {
            seedDb.ReviewJobProtocols.Add(
                new ReviewJobProtocol
                {
                    Id = sourceProtocolId,
                    JobId = sourceJobId,
                    AttemptNumber = 2,
                    Label = "src/Inherited.cs",
                    FileResultId = priorFileResult.Id,
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                    CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    Outcome = "Completed",
                    TotalInputTokens = 33,
                    TotalOutputTokens = 11,
                    IterationCount = 2,
                    ToolCallCount = 1,
                });
            seedDb.ProtocolEvents.Add(
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(),
                    ProtocolId = sourceProtocolId,
                    Kind = ProtocolEventKind.AiCall,
                    Name = "ai_call_iter_1",
                    OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    InputTokens = 33,
                    OutputTokens = 11,
                    InputTextSample = "very large input",
                    SystemPrompt = "very large system",
                    OutputSummary = "very large output",
                });

            await seedDb.SaveChangesAsync();
        }

        var currentJob = new ReviewJob(currentJobId, currentClientId, "https://dev.azure.com/org", "proj", "repo", 55, 1);

        var freshProtocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = currentJob.Id,
            AttemptNumber = 1,
            Label = "synthesis",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };
        currentJob.Protocols.Add(freshProtocol);

        var resumedFileResult = ReviewFileResult.CreateResumed(currentJob.Id, priorFileResult);
        currentJob.FileReviewResults.Add(resumedFileResult);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(currentJob.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(currentJob));

        var sut = new EfReviewDiagnosticsReader(repository, new TestDbContextFactory(options));

        var result = await sut.GetJobProtocolAsync(currentJob.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        var inherited = Assert.Single(result!.Protocols, protocol => protocol.IsInherited);
        Assert.Equal(sourceProtocolId, inherited.Inheritance!.SourceProtocolId);
        Assert.Single(inherited.Events);
        Assert.Equal("ai_call_iter_1", inherited.Events[0].Name);
        Assert.Null(inherited.Events[0].InputTextSample);
        Assert.Null(inherited.Events[0].SystemPrompt);
        Assert.Equal(
            "Inherited event payload omitted from this view to keep large same-revision retry traces responsive. Open the source job protocol to inspect the original captured body.",
            inherited.Events[0].OutputSummary);

        await repository.DidNotReceive().GetByIdWithProtocolsAsync(sourceJobId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenEventBodyExceedsCap_TruncatesShippedTextButLeavesSmallFields()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 71, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        var hugeOutput = new string('A', 250_000);
        const string smallInput = "short user prompt";
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.AiCall,
                Name = "ai_call_iter_1",
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample = smallInput,
                OutputSummary = hugeOutput,
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedProtocol = Assert.Single(result!.Protocols);
        var returnedEvent = Assert.Single(returnedProtocol.Events);

        Assert.NotNull(returnedEvent.OutputSummary);
        Assert.True(returnedEvent.OutputSummary!.Length < hugeOutput.Length);
        Assert.True(returnedEvent.OutputSummary.Length < 8_000);
        Assert.Contains("truncated", returnedEvent.OutputSummary);
        Assert.StartsWith(new string('A', 1_000), returnedEvent.OutputSummary);
        Assert.Equal(smallInput, returnedEvent.InputTextSample);
        // A null field passes through as null (no marker).
        Assert.Null(returnedEvent.SystemPrompt);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenStructuredJsonBodyExceedsCap_LeavesItWholeForTheUiPanels()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 73, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        // A structured JSON body (the frontend JSON.parses these for its panels) that is
        // larger than the cap must NOT be truncated, or the panel would silently blank.
        var jsonBody = "{\"tier\":\"high\",\"why\":\"" + new string('w', 6_000) + "\"}";
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = "triage_decision",
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                OutputSummary = jsonBody,
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedEvent = Assert.Single(Assert.Single(result!.Protocols).Events);
        Assert.Equal(jsonBody, returnedEvent.OutputSummary);
        Assert.DoesNotContain("truncated", returnedEvent.OutputSummary ?? string.Empty);
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenTruncationBoundaryHitsSurrogatePair_DoesNotEmitLoneSurrogate()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 74, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        // "😀" (U+1F600) is a surrogate pair straddling indices 3999/4000 — the cut must not
        // keep its lone high surrogate.
        var body = new string('A', 3_999) + "😀" + new string('B', 5_000);
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.AiCall,
                Name = "ai_call_iter_1",
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                OutputSummary = body,
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedEvent = Assert.Single(Assert.Single(result!.Protocols).Events);
        Assert.Contains("truncated", returnedEvent.OutputSummary ?? string.Empty);
        Assert.False(returnedEvent.OutputSummary!.Contains('\uD83D'));
    }

    [Fact]
    public async Task GetJobProtocolAsync_WhenParsedEventJsonExceedsCap_ResolverStillReadsFullEntity()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 72, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };

        // Valid JSON whose length exceeds the truncation cap; the resolver must read the
        // full entity body, not the truncated DTO.
        var decisionJson = "{\"filler\":\"" + new string('a', 6_000) + "\",\"agreementState\":\"Agreed\",\"recommendedDisposition\":\"Publish\"}";
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.Operational,
                Name = ReviewProtocolEventNames.RepeatedJudgmentDecision,
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                InputTextSample = "{\"findingId\":\"candidate-001\"}",
                OutputSummary = decisionJson,
            });

        job.Protocols.Add(protocol);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(job));

        var sut = new EfReviewDiagnosticsReader(repository);

        var result = await sut.GetJobProtocolAsync(job.Id, ct: CancellationToken.None);

        var returnedProtocol = Assert.Single(result!.Protocols);

        // The resolver reads the full entity JSON; the structured body is JSON, so the DTO
        // copy is left whole (never truncated).
        Assert.NotNull(returnedProtocol.RepeatedJudgment);
        Assert.Equal("Agreed", returnedProtocol.RepeatedJudgment!.AgreementState);

        var returnedEvent = Assert.Single(returnedProtocol.Events);
        Assert.Equal(decisionJson, returnedEvent.OutputSummary);
        Assert.DoesNotContain("truncated", returnedEvent.OutputSummary ?? string.Empty);
    }

    [Fact]
    public async Task GetJobProtocolAsync_OmitsPhaseTimingsOnOverviewButKeepsThemOnDetail()
    {
        // The detail (includeEvents=true) path loads the full job with phase timings via
        // GetByIdWithProtocolsAsync; the overview (includeEvents=false) path loads via the projected
        // GetByIdWithProtocolsForOverviewAsync, which omits phase_timings. Mirror that routing here.
        var detailJob = BuildPhaseTimingJob(out var jobId, true);
        var overviewJob = BuildPhaseTimingJob(jobId, false);

        var repository = Substitute.For<IJobRepository>();
        repository.GetByIdWithProtocolsAsync(jobId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(detailJob));
        repository.GetByIdWithProtocolsForOverviewAsync(jobId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(overviewJob));

        var sut = new EfReviewDiagnosticsReader(repository);

        var overview = await sut.GetJobProtocolAsync(jobId, false, CancellationToken.None);
        var overviewEvent = Assert.Single(Assert.Single(overview!.Protocols).Events);
        Assert.Null(overviewEvent.PhaseTimings);

        var detail = await sut.GetJobProtocolAsync(jobId, true, CancellationToken.None);
        var detailEvent = Assert.Single(Assert.Single(detail!.Protocols).Events);
        Assert.NotNull(detailEvent.PhaseTimings);
        Assert.Equal(2, detailEvent.PhaseTimings!.Count);
    }

    /// <summary>
    ///     The overview (<c>includeEvents=false</c>) load is served by
    ///     <see cref="IJobRepository.GetByIdWithProtocolsForOverviewAsync" />, which projects every event column
    ///     except <c>phase_timings</c> while keeping the text columns. This drives that path through a real
    ///     <see cref="JobRepository" /> over an in-memory <see cref="MeisterProPRDbContext" /> and asserts the
    ///     repeated-judgment decision of the pass still resolves from the loaded text while every returned event's
    ///     <see cref="ProtocolEvent.PhaseTimings" /> is null.
    /// </summary>
    [Fact]
    public async Task GetJobProtocolAsync_OnOverview_KeepsRepeatedJudgmentButDropsPhaseTimings()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;

        var jobId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var protocolId = Guid.NewGuid();

        await using (var seedDb = new MeisterProPRDbContext(options))
        {
            var job = new ReviewJob(jobId, clientId, "https://dev.azure.com/org", "proj", "repo", 91, 1);
            seedDb.ReviewJobs.Add(job);

            seedDb.ReviewJobProtocols.Add(
                new ReviewJobProtocol
                {
                    Id = protocolId,
                    JobId = jobId,
                    AttemptNumber = 1,
                    Label = "src/Foo.cs",
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                    CompletedAt = DateTimeOffset.UtcNow,
                    Outcome = "Completed",
                });

            // The overview parses the finding id from the input text and the agreement state from the output text
            // of this event, so both in the result prove that the text columns are loaded.
            seedDb.ProtocolEvents.Add(
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(),
                    ProtocolId = protocolId,
                    Kind = ProtocolEventKind.Operational,
                    Name = ReviewProtocolEventNames.RepeatedJudgmentDecision,
                    OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                    InputTextSample = "{\"findingId\":\"candidate-abc-123\"}",
                    OutputSummary = "{\"agreementState\":\"Agreed\",\"recommendedDisposition\":\"Publish\"}",
                    PhaseTimings = new List<ProtocolEventPhaseTiming>
                    {
                        new("repository_search", "Repository search", 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 4, "captured", "succeeded"),
                    },
                });
            seedDb.ProtocolEvents.Add(
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(),
                    ProtocolId = protocolId,
                    Kind = ProtocolEventKind.AiCall,
                    Name = "ai_call_iter_1",
                    OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                    InputTextSample = "user prompt",
                    SystemPrompt = "system prompt",
                    OutputSummary = "ok",
                    PhaseTimings = new List<ProtocolEventPhaseTiming>
                    {
                        new("result_shaping", "Result shaping", 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 2, "captured", "succeeded"),
                    },
                });

            await seedDb.SaveChangesAsync();
        }

        await using var readDb = new MeisterProPRDbContext(options);
        var repository = new JobRepository(readDb, new TestDbContextFactory(options), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);
        var sut = new EfReviewDiagnosticsReader(repository, new TestDbContextFactory(options));

        var overview = await sut.GetJobProtocolAsync(jobId, false, CancellationToken.None);

        Assert.NotNull(overview);
        var pass = Assert.Single(overview!.Protocols);

        // (a) The decision resolved from the event text → text columns loaded and Resolve* ran.
        Assert.NotNull(pass.RepeatedJudgment);
        Assert.Equal("candidate-abc-123", pass.RepeatedJudgment!.FindingId);
        Assert.Equal("Agreed", pass.RepeatedJudgment.AgreementState);

        // (b) Every returned event dropped phase_timings on the overview path.
        Assert.Equal(2, pass.Events.Count);
        Assert.All(pass.Events, evt => Assert.Null(evt.PhaseTimings));
    }

    // A large review records about a gigabyte of prompts and outputs. The overview sends a placeholder for those
    // bodies, so the load leaves them in the database and records only whether an output exists.
    [Fact]
    public async Task GetByIdWithProtocolsForOverviewAsync_LoadsTheBodiesOfParsedEventsOnly()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;

        var jobId = Guid.NewGuid();
        var protocolId = Guid.NewGuid();
        await using (var seedDb = new MeisterProPRDbContext(options))
        {
            seedDb.ReviewJobs.Add(new ReviewJob(jobId, Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 92, 1));
            seedDb.ReviewJobProtocols.Add(
                new ReviewJobProtocol { Id = protocolId, JobId = jobId, AttemptNumber = 1, Label = "src/Foo.cs", StartedAt = DateTimeOffset.UtcNow });
            seedDb.ProtocolEvents.AddRange(
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(), ProtocolId = protocolId, Kind = ProtocolEventKind.Operational,
                    Name = ReviewProtocolEventNames.RepeatedJudgmentDecision, OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-3),
                    InputTextSample = "{\"findingId\":\"candidate-1\"}",
                    OutputSummary = "{\"agreementState\":\"Agreed\",\"recommendedDisposition\":\"Publish\"}",
                },
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(), ProtocolId = protocolId, Kind = ProtocolEventKind.AiCall, Name = "ai_call_iter_1",
                    OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2), InputTextSample = "user prompt", SystemPrompt = "system prompt",
                    OutputSummary = "model output",
                },
                new ProtocolEvent
                {
                    Id = Guid.NewGuid(), ProtocolId = protocolId, Kind = ProtocolEventKind.AiCall, Name = "ai_call_iter_2",
                    OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1), InputTextSample = "user prompt", OutputSummary = "partial output",
                    Error = "provider timeout",
                });
            await seedDb.SaveChangesAsync();
        }

        await using var readDb = new MeisterProPRDbContext(options);
        var repository = new JobRepository(readDb, new TestDbContextFactory(options), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

        var job = await repository.GetByIdWithProtocolsForOverviewAsync(jobId, CancellationToken.None);
        var events = Assert.Single(job!.Protocols).Events.ToDictionary(evt => evt.Name);

        Assert.Equal("{\"findingId\":\"candidate-1\"}", events[ReviewProtocolEventNames.RepeatedJudgmentDecision].InputTextSample);
        Assert.Equal(
            "{\"agreementState\":\"Agreed\",\"recommendedDisposition\":\"Publish\"}",
            events[ReviewProtocolEventNames.RepeatedJudgmentDecision].OutputSummary);
        Assert.Null(events["ai_call_iter_1"].InputTextSample);
        Assert.Null(events["ai_call_iter_1"].SystemPrompt);
        Assert.Equal(string.Empty, events["ai_call_iter_1"].OutputSummary);
        Assert.Equal("partial output", events["ai_call_iter_2"].OutputSummary);

        var overview = await new EfReviewDiagnosticsReader(repository, new TestDbContextFactory(options))
            .GetJobProtocolAsync(jobId, false, CancellationToken.None);
        var pass = Assert.Single(overview!.Protocols);
        Assert.Equal("candidate-1", pass.RepeatedJudgment!.FindingId);
        var dtos = pass.Events.ToDictionary(evt => evt.Name);
        Assert.Contains("omitted from the overview", dtos["ai_call_iter_1"].OutputSummary, StringComparison.Ordinal);
        Assert.Equal("partial output", dtos["ai_call_iter_2"].OutputSummary);
    }

    private static ReviewJob BuildPhaseTimingJob(out Guid jobId, bool withPhaseTimings)
    {
        jobId = Guid.NewGuid();
        return BuildPhaseTimingJob(jobId, withPhaseTimings);
    }

    private static ReviewJob BuildPhaseTimingJob(Guid jobId, bool withPhaseTimings)
    {
        var job = new ReviewJob(jobId, Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 75, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            Label = "src/Foo.cs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
        };
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.ToolCall,
                Name = "find_references",
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-1),
                PhaseTimings = withPhaseTimings
                    ? new List<ProtocolEventPhaseTiming>
                    {
                        new(
                            "scm_file_content_fetch", "SCM file content fetch", 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 5, "captured",
                            "succeeded",
                            "file=x"),
                        new("repository_search", "Repository search", 2, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3, "captured", "succeeded"),
                    }
                    : null,
            });
        job.Protocols.Add(protocol);
        return job;
    }

    [Fact]
    public async Task GetThreadPassProtocolAsync_ReturnsThePassesPerThreadWorkWithItsModelCalls()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;

        var pass = new ThreadPassJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "https://dev.azure.com/org",
            "proj",
            "repo",
            11,
            2,
            "2",
            "2|abc");

        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            ThreadPassJobId = pass.Id,
            AttemptNumber = 1,
            Label = "thread-17-code-change",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Resolved",
            ModelId = "gpt-4o",
            TotalInputTokens = 900,
            TotalOutputTokens = 120,
        };
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(),
                ProtocolId = protocol.Id,
                Kind = ProtocolEventKind.AiCall,
                Name = "ai_call_iter_1",
                OccurredAt = DateTimeOffset.UtcNow.AddSeconds(-2),
                InputTokens = 900,
                OutputTokens = 120,
            });

        await using (var seed = new MeisterProPRDbContext(options))
        {
            seed.ThreadPassJobs.Add(pass);
            seed.ReviewJobProtocols.Add(protocol);
            await seed.SaveChangesAsync();
        }

        var sut = new EfReviewDiagnosticsReader(Substitute.For<IJobRepository>(), new TestDbContextFactory(options));

        var result = await sut.GetThreadPassProtocolAsync(pass.Id, ct: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(pass.ClientId, result!.ClientId);
        var returned = Assert.Single(result.Protocols);
        Assert.Equal(pass.Id, returned.JobId);
        Assert.Equal("thread-17-code-change", returned.Label);
        Assert.Equal("gpt-4o", returned.ModelId);
        Assert.Equal(11, returned.PullRequestId);
        var aiCall = Assert.Single(returned.Events);
        Assert.Equal(900, aiCall.InputTokens);
        Assert.Equal(120, aiCall.OutputTokens);
    }

    [Fact]
    public async Task GetThreadPassProtocolAsync_UnknownPass_ReturnsNothing()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"EfReviewDiagnosticsReaderTests-{Guid.NewGuid():N}")
            .Options;

        var sut = new EfReviewDiagnosticsReader(Substitute.For<IJobRepository>(), new TestDbContextFactory(options));

        Assert.Null(await sut.GetThreadPassProtocolAsync(Guid.NewGuid(), ct: CancellationToken.None));
    }
}
