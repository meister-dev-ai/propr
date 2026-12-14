// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.PrWideAgentic;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.PrWideAgentic;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

public sealed class PrWideAgenticReviewOrchestratorTests
{
    [Fact]
    public async Task NativePrWideReview_RetainsJudgeWithheldCandidateWithoutPublishingIt()
    {
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>()).Returns(
            new ChatResponse(
                new ChatMessage(
                    ChatRole.Assistant, """
                                        {"summary":"Review summary.","candidate_findings":[{"id":"candidate","message":"ExecuteAsync dereferences configuration when it is null.",
                                        "severity":"warning","category":"per_file_comment","file_path":"src/Web/Program.cs","line_number":1,
                                        "supporting_files":["src/Web/Program.cs"]}]}
                                        """)));
        var verifier = Substitute.For<IReviewFindingVerifier>();
        verifier.VerifyAsync(
            Arg.Any<IReadOnlyList<VerificationWorkItem>>(), Arg.Any<IReadOnlyList<InvariantFact>>(),
            Arg.Any<ReviewVerificationContext?>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult<IReadOnlyList<VerificationOutcome>>(
            call.Arg<IReadOnlyList<VerificationWorkItem>>().Select(item => new VerificationOutcome(
                    item.Claim.ClaimId, item.Claim.FindingId,
                    VerificationOutcome.NonVerifiableKind, FinalGateDecision.SummaryOnlyDisposition, [ReviewFindingGateReasonCodes.MissingVerifiedClaimSupport],
                    [],
                    VerificationOutcome.NoEvidence,
                    "Judge output budget exhausted.", VerificationOutcome.AiMicroVerifierEvaluator, true)
                { JudgeDegradation = EvidenceJudgeDegradations.OutputLimit }).ToList()));
        var tools = Substitute.For<IReviewContextTools>();
        tools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns("configuration.Execute();");
        var sut = TestPrWideAgenticReviewOrchestrators.Create(
            deterministicReviewFindingGate: new DeterministicReviewFindingGate(),
            reviewClaimExtractor: new DeterministicReviewClaimExtractor(),
            reviewEvidenceCollector: Substitute.For<IReviewEvidenceCollector>(),
            summaryReconciliationService: new SummaryReconciliationService(),
            reviewFindingVerifier: verifier);

        var result = await sut.ReviewAsync(CreateJob(), CreatePr(), new ReviewSystemContext(null, [], tools), CancellationToken.None, chat);

        Assert.Empty(result.Comments);
        Assert.Equal(EvidenceJudgeDegradations.OutputLimit, Assert.Single(result.WithheldFindings).ReasonCode);
    }

    [Fact]
    public async Task ReviewAsync_CreatesPlanRunsBoundedInvestigationsAndRecordsStageEvents()
    {
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.RecordPrWideStageEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var reviewTools = Substitute.For<IReviewContextTools>();
        reviewTools.GetChangedFilesAsync(Arg.Any<CancellationToken>())
            .Returns(
            [
                new ChangedFileSummary("src/Web/Program.cs", ChangeType.Edit),
                new ChangedFileSummary("src/Application/Registration.cs", ChangeType.Edit),
                new ChangedFileSummary("tests/RegistrationTests.cs", ChangeType.Edit),
            ]);
        reviewTools.GetFileTreeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(["src/Web/Program.cs", "src/Application/Registration.cs", "tests/RegistrationTests.cs"]);
        reviewTools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => $"content:{call.ArgAt<string>(0)}");
        reviewTools.AskProCursorKnowledgeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorKnowledgeAnswerDto("no_result", [], "No indexed knowledge."));
        reviewTools.GetProCursorSymbolInfoAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorSymbolInsightDto("unavailable", null, false, false, null, []));

        var context = new ReviewSystemContext(null, [], reviewTools)
        {
            ActiveProtocolId = Guid.NewGuid(),
            ProtocolRecorder = protocolRecorder,
        };

        var sut = TestPrWideAgenticReviewOrchestrators.Create();

        var result = await sut.ReviewAsync(
            CreateJob(),
            CreatePr(),
            context,
            CancellationToken.None,
            Substitute.For<IChatClient>());


        await protocolRecorder.Received(1).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_plan_created"),
            Arg.Is<string?>(details => details != null && details.Contains("planning", StringComparison.Ordinal)),
            Arg.Is<string?>(output => output != null && output.Contains("investigationTasks", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());

        await protocolRecorder.Received(2).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_investigation_launched"),
            Arg.Any<string>(),
            Arg.Is<string?>(output => output != null && output.Contains("allowedTools", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());

        await protocolRecorder.Received(2).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_investigation_result"),
            Arg.Any<string>(),
            Arg.Is<string?>(output => output != null && output.Contains("toolUsage", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());

        await protocolRecorder.Received(1).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_synthesis_completed"),
            Arg.Any<string>(),
            Arg.Is<string?>(output => output != null && output.Contains("candidateCount", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());

        // The investigations read each planned file in one batch; the verification afterwards reads files with its own window.
        await reviewTools.Received(2)
            .GetFileContentAsync(Arg.Any<string>(), "feature/registration", 1, new AiReviewOptions().FileBatchLines, Arg.Any<CancellationToken>());
        // The investigations do not ask the knowledge base. The evidence collection of the verification asks it once, for the
        // cross-file finding of the investigations.
        await reviewTools.Received(1)
            .AskProCursorKnowledgeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await reviewTools.Received(1)
            .AskProCursorKnowledgeAsync(
                Arg.Is<string>(question => question.StartsWith("Investigate cross-file concern:", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_WithTooManyChangedFiles_PlansFocusedInvestigationsInsteadOfAllFiles()
    {
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.RecordPrWideStageEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var reviewTools = Substitute.For<IReviewContextTools>();
        reviewTools.GetChangedFilesAsync(Arg.Any<CancellationToken>())
            .Returns(
                Enumerable.Range(1, 10)
                    .Select(index => new ChangedFileSummary($"src/File{index}.cs", ChangeType.Edit))
                    .ToArray());
        reviewTools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(string.Empty);
        reviewTools.GetFileTreeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([]);
        reviewTools.AskProCursorKnowledgeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorKnowledgeAnswerDto("no_result", [], "No indexed knowledge."));
        reviewTools.GetProCursorSymbolInfoAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorSymbolInsightDto("unavailable", null, false, false, null, []));

        var context = new ReviewSystemContext(null, [], reviewTools)
        {
            ActiveProtocolId = Guid.NewGuid(),
            ProtocolRecorder = protocolRecorder,
        };

        var sut = TestPrWideAgenticReviewOrchestrators.Create();

        await sut.ReviewAsync(
            CreateJob(),
            CreateLargePr(),
            context,
            CancellationToken.None,
            Substitute.For<IChatClient>());

        await protocolRecorder.Received(1).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_plan_created"),
            Arg.Any<string>(),
            Arg.Is<string?>(output =>
                output != null &&
                output.Contains("task-001", StringComparison.Ordinal) &&
                output.Contains("task-002", StringComparison.Ordinal) &&
                !output.Contains("task-003", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());

        await protocolRecorder.Received(2).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == "pr_wide_investigation_launched"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_WithoutActiveProtocolContext_CreatesAndCompletesPrWideProtocolPass()
    {
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        var prWideProtocolId = Guid.NewGuid();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(prWideProtocolId);
        protocolRecorder.RecordPrWideStageEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var reviewTools = Substitute.For<IReviewContextTools>();
        reviewTools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => $"content:{call.ArgAt<string>(0)}");

        var context = new ReviewSystemContext(null, [], reviewTools)
        {
            ProtocolRecorder = protocolRecorder,
        };

        var sut = TestPrWideAgenticReviewOrchestrators.Create();
        var job = CreateJob();

        await sut.ReviewAsync(
            job,
            CreatePr(),
            context,
            CancellationToken.None,
            Substitute.For<IChatClient>());

        // The protocol pass counts attempts from one, so the first attempt of a job without retries is attempt 1.
        await protocolRecorder.Received(1).BeginAsync(
            job.Id,
            1,
            Arg.Is<string?>(label => label == "pr-wide-review"),
            Arg.Is<Guid?>(fileResultId => fileResultId == null),
            Arg.Is<AiConnectionModelCategory?>(category => category == AiConnectionModelCategory.HighEffort),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        await protocolRecorder.Received(1).SetCompletedAsync(
            prWideProtocolId,
            Arg.Is<string>(outcome => outcome == "Completed"),
            0,
            0,
            0,
            2,
            null,
            Arg.Any<CancellationToken>(),
            Arg.Any<long?>(),
            CacheObservabilityStatus.Unobservable,
            Arg.Any<long?>(),
            Arg.Any<long?>());

        await protocolRecorder.Received().RecordPrWideStageEventAsync(
            prWideProtocolId,
            Arg.Is<string>(eventName => eventName == ReviewProtocolEventNames.PrWidePlanCreated),
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_WithChatClient_ParsesPlannerArtifactsIntoStageEvents()
    {
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.RecordPrWideStageEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var reviewTools = Substitute.For<IReviewContextTools>();
        reviewTools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(string.Empty);

        var chatClient = Substitute.For<IChatClient>();
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant, """
                                            {
                                              "plan_id": "plan-ai-001",
                                              "concerns": ["Check dependency registration changes."],
                                              "changed_areas": ["src/Web", "tests"],
                                              "investigation_tasks": [
                                                {
                                                  "id": "task-ai-001",
                                                  "task_type": "concern",
                                                  "concern": "Check dependency registration changes.",
                                                  "seed_file_paths": ["src/Web/Program.cs"],
                                                  "allowed_tools": ["get_file_content", "get_file_tree"],
                                                  "max_tool_calls": 1
                                                }
                                              ]
                                            }
                                            """)));

        var context = new ReviewSystemContext(null, [], reviewTools)
        {
            ActiveProtocolId = Guid.NewGuid(),
            ProtocolRecorder = protocolRecorder,
            ModelId = "test-model",
        };

        var sut = TestPrWideAgenticReviewOrchestrators.Create();

        await sut.ReviewAsync(
            CreateJob(),
            CreatePr(),
            context,
            CancellationToken.None,
            chatClient);

        await protocolRecorder.Received(1).RecordPrWideStageEventAsync(
            context.ActiveProtocolId.Value,
            Arg.Is<string>(eventName => eventName == ReviewProtocolEventNames.PrWidePlanCreated),
            Arg.Any<string?>(),
            Arg.Is<string?>(output =>
                output != null &&
                output.Contains("plan-ai-001", StringComparison.Ordinal) &&
                output.Contains("task-ai-001", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReviewAsync_WithOwnedProtocolPass_RecordsAiUsageAndCompletesWithAggregatedTotals()
    {
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        var prWideProtocolId = Guid.NewGuid();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(prWideProtocolId);
        protocolRecorder.RecordPrWideStageEventAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var reviewTools = Substitute.For<IReviewContextTools>();
        reviewTools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => $"content:{call.ArgAt<string>(0)}");

        var chatClient = Substitute.For<IChatClient>();
        var planningResponse = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant, """
                                    {
                                      "plan_id": "plan-ai-001",
                                      "concerns": ["Check dependency registration changes."],
                                      "changed_areas": ["src/Web"],
                                      "investigation_tasks": [
                                        {
                                          "id": "task-ai-001",
                                          "task_type": "concern",
                                          "concern": "Check dependency registration changes.",
                                          "seed_file_paths": ["src/Web/Program.cs"],
                                          "allowed_tools": ["get_file_content"],
                                          "max_tool_calls": 1
                                        }
                                      ]
                                    }
                                    """))
        {
            Usage = new UsageDetails { InputTokenCount = 11, OutputTokenCount = 3 },
        };
        var investigationResponse = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant, """
                                    {
                                      "task_id": "task-ai-001",
                                      "status": "completed",
                                      "evidence": [{ "kind": "file_content", "summary": "Captured content", "source_id": "src/Web/Program.cs" }],
                                      "candidate_findings": [
                                        {
                                          "id": "candidate-task-ai-001",
                                          "message": "Dependency registration might be incomplete.",
                                          "category": "cross_cutting",
                                          "confidence": { "concern": "registration", "score": 82 },
                                          "evidence_reference": { "excerpts": [], "supporting_files": ["src/Web/Program.cs"], "resolution_state": "resolved", "retrieval_mode": "pr_wide_investigation" },
                                          "related_file_paths": ["src/Web/Program.cs"]
                                        }
                                      ],
                                      "tool_usage": [{ "tool_name": "get_file_content", "status": "success", "target": "src/Web/Program.cs" }],
                                      "degraded": false
                                    }
                                    """))
        {
            Usage = new UsageDetails { InputTokenCount = 13, OutputTokenCount = 5 },
        };
        var synthesisResponse = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant, """
                                    {
                                      "summary": "PR-wide synthesis produced one candidate finding.",
                                      "candidate_findings": [
                                        {
                                          "id": "candidate-task-ai-001",
                                          "message": "Dependency registration might be incomplete.",
                                          "category": "cross_cutting",
                                          "confidence": { "concern": "registration", "score": 88 },
                                          "evidence_reference": { "excerpts": [], "supporting_files": ["src/Web/Program.cs"], "resolution_state": "resolved", "retrieval_mode": "pr_wide_synthesis" },
                                          "related_file_paths": ["src/Web/Program.cs"]
                                        }
                                      ]
                                    }
                                    """))
        {
            Usage = new UsageDetails { InputTokenCount = 17, OutputTokenCount = 7 },
        };
        var callCount = 0;
        chatClient.GetResponseAsync(
                Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;

                var response = callCount switch
                {
                    1 => planningResponse,
                    2 => investigationResponse,
                    _ => synthesisResponse,
                };

                return Task.FromResult(response);
            });

        var context = new ReviewSystemContext(null, [], reviewTools)
        {
            ProtocolRecorder = protocolRecorder,
            ModelId = "test-model",
            DefaultReviewModelId = "default-model",
        };

        var sut = TestPrWideAgenticReviewOrchestrators.Create();

        await sut.ReviewAsync(
            CreateJob(),
            CreatePr(),
            context,
            CancellationToken.None,
            chatClient);

        // The pass runs on the chat client handed to the review, so the protocol names the model of that client
        // and not the default review model of the context.
        await protocolRecorder.Received(1).BeginAsync(
            Arg.Any<Guid>(),
            Arg.Any<int>(),
            Arg.Any<string?>(),
            Arg.Any<Guid?>(),
            Arg.Any<AiConnectionModelCategory?>(),
            "test-model",
            Arg.Any<CancellationToken>(),
            Arg.Any<ReviewPassKind?>(),
            Arg.Any<string?>());

        await protocolRecorder.Received(3).RecordAiCallAsync(
            prWideProtocolId,
            1,
            Arg.Any<long?>(),
            Arg.Any<long?>(),
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            cachedInputTokens: Arg.Any<long?>(),
            cacheWriteTokens: Arg.Any<long?>(),
            reasoningTokens: Arg.Any<long?>());

        await protocolRecorder.Received(1).SetCompletedAsync(
            prWideProtocolId,
            "Completed",
            41,
            15,
            3,
            1,
            null,
            Arg.Any<CancellationToken>(),
            Arg.Any<long?>(),
            CacheObservabilityStatus.Observable,
            Arg.Any<long?>(),
            Arg.Any<long?>());
    }

    private static ReviewJob CreateJob()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 42, 7);
        return job;
    }

    private static PullRequest CreatePr()
    {
        return new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            42,
            7,
            "Refactor service registration",
            "Touches startup, composition root, and tests.",
            "feature/registration",
            "main",
            [
                new ChangedFile("src/Web/Program.cs", ChangeType.Edit, "program content", "+builder.Services.AddFoo();"),
                new ChangedFile("src/Application/Registration.cs", ChangeType.Edit, "registration content", "+services.AddFoo();"),
                new ChangedFile("tests/RegistrationTests.cs", ChangeType.Edit, "test content", "+Assert.NotNull(foo);"),
            ]);
    }

    private static PullRequest CreateLargePr()
    {
        var files = Enumerable.Range(1, 10)
            .Select(index => new ChangedFile(
                $"src/File{index}.cs",
                ChangeType.Edit,
                $"content {index}",
                index <= 2 ? $"+critical change {index}" : "+minor cleanup"))
            .ToArray();

        return new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            42,
            7,
            "Wide refactor",
            null,
            "feature/wide-refactor",
            "main",
            files);
    }
}
