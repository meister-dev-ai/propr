// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

public sealed class ReviewGroupPromptTests
{
    [Fact]
    public async Task GroupReviewSendsEveryAnnotatedDiffAndOnlyScopedMetadata()
    {
        var pullRequest = CreatePullRequest();
        var client = CreateChatClient(out var sent);
        var context = CreateContext();
        context.ReviewGroupGuidance = "Guidance for src/Service.cs\nReview the new default.";

        var result = await CreateCore(client).ReviewAsync(pullRequest, context);

        Assert.Equal(ModelGenerationDisposition.Completed, result.GenerationDisposition);
        var messages = Assert.Single(sent);
        var systemText = string.Join("\n", messages.Where(message => message.Role == ChatRole.System).Select(message => message.Text));
        var userText = Assert.Single(messages.Where(message => message.Role == ChatRole.User)).Text;
        Assert.Contains("file_path", systemText);
        Assert.Contains("line_number", systemText);
        Assert.DoesNotContain("Review the new default.", systemText);
        Assert.Contains("Guidance for src/Service.cs\nReview the new default.", userText);
        Assert.Contains("src/Caller.cs", userText);
        Assert.Contains("42 | +CallChangedService();", userText);
        Assert.Contains("src/Service.cs", userText);
        Assert.Contains("17 | +UseNewDefault();", userText);
        Assert.Contains("existing member discussion", userText);
        Assert.Contains("linked requirement", userText);
        Assert.DoesNotContain("outside-group discussion", userText);
        Assert.DoesNotContain("whole-file source marker", userText);
        Assert.DoesNotContain("unrelated hint path", systemText);
        Assert.DoesNotContain("unrelated hint path", userText);
        Assert.Equal(ReviewContextBudgetOutcome.Normal, context.ContextBudgetOutcome);
    }

    [Fact]
    public async Task GroupReviewSendsBaselinePolicyMemberEvidenceAndOutsideFileManifest()
    {
        var pullRequest = CreatePullRequest() with
        {
            AllChangedFileSummaries =
            [
                new("src/Caller.cs", ChangeType.Edit),
                new("src/Service.cs", ChangeType.Edit),
                new("other/Consumer.cs", ChangeType.Edit),
            ],
        };
        var context = CreateContext();
        context.ReviewGroupGuidance = ReviewPrompts.BuildGroupGuidance(
        [
            new PerFileReviewHint("src/Caller.cs", 1, 3, pullRequest.AllPrFileSummaries)
            {
                PrefetchedContextEvidence =
                    [new("surrounding_definition", "Changed definition context", "src/Caller.cs", "caller context marker")],
            },
            new PerFileReviewHint("src/Service.cs", 2, 3, pullRequest.AllPrFileSummaries)
            {
                PrefetchedContextEvidence =
                    [new("confirmed_caller", "Related caller", "other/Consumer.cs", "callee context marker")],
            },
        ]);
        var client = CreateChatClient(out var sent);

        await CreateCore(client).ReviewAsync(pullRequest, context);

        var messages = Assert.Single(sent);
        Assert.Equal(ReviewPrompts.BuildGlobalSystemPrompt(context), messages[0].Text);
        var policy = messages[1].Text!;
        Assert.Contains("Concurrency & resource lifecycle", policy);
        Assert.Contains("Repository-wide contract-change check", policy);
        Assert.Contains("Mandatory investigation requirement", policy);
        var memberContent = Assert.Single(messages.Where(message => message.Role == ChatRole.User)).Text;
        var systemText = string.Join("\n", messages.Where(message => message.Role == ChatRole.System).Select(message => message.Text));
        Assert.DoesNotContain("caller context marker", systemText);
        Assert.DoesNotContain("callee context marker", systemText);
        Assert.Contains("caller context marker", memberContent);
        Assert.Contains("callee context marker", memberContent);
        Assert.Contains("Other changed files in this pull request:\n- other/Consumer.cs [Edit]", memberContent);
    }

    [Fact]
    public async Task GroupReviewPreservesAClientBaselineOverrideBeforeMemberContent()
    {
        const string customPolicy = "Client-specific baseline policy marker";
        var context = CreateContext(overrides: new Dictionary<string, string> { ["PerFileContextPrompt"] = customPolicy });
        var client = CreateChatClient(out var sent);

        await CreateCore(client).ReviewAsync(CreatePullRequest(), context);

        var messages = Assert.Single(sent);
        Assert.Equal(ChatRole.System, messages[1].Role);
        Assert.Contains(customPolicy, messages[1].Text);
        Assert.Contains("file_path", messages[1].Text);
        Assert.DoesNotContain("Concurrency & resource lifecycle", messages[1].Text);
    }

    [Fact]
    public async Task GroupReviewRecordsItsEffectiveExperimentPolicy()
    {
        const string policy = "Experimental review policy marker";
        const string variant = "group-policy";
        var client = CreateChatClient(out var sent);
        var recorder = Substitute.For<IProtocolRecorder>();
        var experiment = new PromptExperimentContext(
            variant,
            [new StagePromptVariant(PromptStageKeys.PerFileContextSystem, PromptStageRole.System, PromptCompositionMode.Replace, policy)]);
        var context = CreateContext(experiment: experiment);
        var protocolId = Guid.NewGuid();
        context.ActiveProtocolId = protocolId;
        context.ProtocolRecorder = recorder;

        await CreateCore(client).ReviewAsync(CreatePullRequest(), context);

        var message = Assert.Single(sent)[1];
        Assert.Contains(policy, message.Text);
        await recorder.Received(1).RecordPromptStageEvidenceAsync(
            protocolId,
            PromptStageKeys.PerFileContextSystem,
            variant,
            PromptCompositionMode.Replace,
            false,
            message.Text,
            null,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PromptCompositionMode.Append)]
    [InlineData(PromptCompositionMode.Replace)]
    public async Task GroupReviewAppliesAndRecordsTheUserPromptVariant(PromptCompositionMode mode)
    {
        const string variant = "group-user";
        const string addition = "Look for an incompatible default across the changed files.";
        var client = CreateChatClient(out var sent);
        var recorder = Substitute.For<IProtocolRecorder>();
        var experiment = new PromptExperimentContext(
            variant,
            [new StagePromptVariant(PromptStageKeys.PerFileUser, PromptStageRole.User, mode, addition)]);
        var context = CreateContext(experiment: experiment);
        var protocolId = Guid.NewGuid();
        context.ActiveProtocolId = protocolId;
        context.ProtocolRecorder = recorder;

        await CreateCore(client).ReviewAsync(CreatePullRequest(), context);

        var user = Assert.Single(Assert.Single(sent), message => message.Role == ChatRole.User).Text;
        Assert.Contains(addition, user);
        Assert.Contains("42 | +CallChangedService();", user);
        Assert.Contains("17 | +UseNewDefault();", user);
        await recorder.Received(1).RecordPromptStageEvidenceAsync(
            protocolId,
            PromptStageKeys.PerFileUser,
            variant,
            mode,
            false,
            null,
            user,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GroupReviewIncludesThePreparedCandidatesAnchorAndSupportingEvidence()
    {
        var pullRequest = CreatePullRequest();
        var client = CreateChatClient(out var sent);
        var context = CreateContext();
        var hint = new PerFileReviewHint("src/Service.cs", 2, 2, pullRequest.AllPrFileSummaries)
        {
            AgenticInvestigations =
            [
                new AgenticFileInvestigationResult(
                    "task-001",
                    "completed",
                    [new EvidenceItem("file_content", "The caller relies on the existing default.", "src/Caller.cs")],
                    [
                        new AgenticFileCandidateFinding(
                            "candidate-001",
                            "Changing the default can break the caller.",
                            CandidateReviewFinding.PerFileCommentCategory,
                            new ConfidenceScore("correctness", 84),
                            new EvidenceReference([], ["src/Caller.cs"], EvidenceReference.ResolvedState, "agentic_file_investigation"),
                            ["src/Caller.cs"],
                            CommentSeverity.Warning,
                            "src/Service.cs",
                            17),
                    ],
                    [],
                    false),
            ],
        };
        context.ReviewGroupGuidance = ReviewPrompts.BuildGroupGuidance([hint]);

        await CreateCore(client).ReviewAsync(pullRequest, context);

        var user = Assert.Single(Assert.Single(sent), message => message.Role == ChatRole.User).Text;
        Assert.Contains("The caller relies on the existing default.", user);
        Assert.Contains("Anchor: src/Service.cs:17", user);
        Assert.Contains("Supporting files: src/Caller.cs", user);
        Assert.Contains("Confidence: correctness=84", user);
    }

    [Fact]
    public async Task GroupDesignReviewsUseValidCallerLookupArgumentsAndAllowTestConcerns()
    {
        var client = CreateChatClient(out var sent);
        var context = CreateContext();
        context.Aggressiveness = ReviewAggressiveness.Balanced;

        await CreateCore(client).ReviewAsync(CreatePullRequest(), context);

        var policy = Assert.Single(sent)[1].Text;
        Assert.Contains("branchSide=\"source\"", policy);
        Assert.Contains("searchMode=\"related_symbol\"", policy);
        Assert.Contains("For defects, describe the inputs or conditions under which the code misbehaves", policy);
    }

    [Fact]
    public async Task GroupReviewPropagatesProviderJsonFailures()
    {
        var client = Substitute.For<IChatClient>();
        client.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ChatResponse>(new JsonException("Invalid provider response")));

        await Assert.ThrowsAsync<JsonException>(() => CreateCore(client).ReviewAsync(CreatePullRequest(), CreateContext()));
    }

    [Fact]
    public async Task ExactClientInputLimitAcceptsTheRenderedGroupAndRejectsOneTokenLess()
    {
        var pullRequest = CreatePullRequest();
        var estimateContext = CreateContext(tokenizer: "o200k_base");
        var exact = ReviewGroupPrompt.EstimateInputTokens(pullRequest, estimateContext);
        var fitting = CreateContext(exact, tokenizer: "o200k_base");
        var overflowing = CreateContext(exact - 1, tokenizer: "o200k_base");
        var options = new AiReviewOptions();
        var client = CreateChatClient(out var sent);
        var core = CreateCore(client, options);

        Assert.True(ReviewGroupPrompt.CanFit(pullRequest, fitting, options));
        Assert.False(ReviewGroupPrompt.CanFit(pullRequest, overflowing, options));
        Assert.Equal(ModelGenerationDisposition.Completed, (await core.ReviewAsync(pullRequest, fitting)).GenerationDisposition);
        Assert.Equal(ModelGenerationDisposition.Skipped, (await core.ReviewAsync(pullRequest, overflowing)).GenerationDisposition);
        Assert.Equal(ReviewContextBudgetOutcome.Skipped, overflowing.ContextBudgetOutcome);
        var actual = Assert.Single(sent);
        Assert.Equal(exact, ReviewContextBudget.EstimateMessagesTokens("o200k_base", actual));
    }

    [Fact]
    public async Task ResolvedModelWindowAndTierOutputAllowanceLimitTheGroup()
    {
        var pullRequest = CreatePullRequest();
        var options = new AiReviewOptions { MaxOutputTokensLow = 512, MaxOutputTokensHigh = 8_192 };
        var inputTokens = ReviewGroupPrompt.EstimateInputTokens(pullRequest, CreateContext());
        var modelWindow = inputTokens + options.MaxOutputTokensLow + ReviewContextBudget.SafetyMarginTokens;
        var low = CreateContext(modelWindow: modelWindow, tier: FileComplexityTier.Low);
        var high = CreateContext(modelWindow: modelWindow, tier: FileComplexityTier.High);
        var client = CreateChatClient(out var sent);
        var core = CreateCore(client, options);

        Assert.True(ReviewGroupPrompt.CanFit(pullRequest, low, options));
        Assert.False(ReviewGroupPrompt.CanFit(pullRequest, high, options));
        Assert.Equal(ModelGenerationDisposition.Completed, (await core.ReviewAsync(pullRequest, low)).GenerationDisposition);
        Assert.Equal(ModelGenerationDisposition.Skipped, (await core.ReviewAsync(pullRequest, high)).GenerationDisposition);
        Assert.Single(sent);
    }

    [Fact]
    public async Task GroupToolTurnsKeepTheCompletePromptAndFitTheClientLimit()
    {
        var pullRequest = CreatePullRequest();
        var cap = ReviewGroupPrompt.EstimateInputTokens(pullRequest, CreateContext()) + 500;
        var tools = Substitute.For<IReviewContextTools>();
        tools.GetChangedFilesAsync(Arg.Any<CancellationToken>()).Returns(
            Enumerable.Range(1, 150)
                .Select(index => new ChangedFileSummary($"{index}/{new string('x', 160)}.cs", ChangeType.Edit))
                .ToArray());
        var context = CreateContext(cap + ReviewContextBudget.SafetyMarginTokens, tools: tools);
        context.RuntimeCapabilities = new AgentReviewRuntimeCapabilities(true, true, false, true);
        context.ReviewGroupGuidance = "Guidance for src/Service.cs\nInspect the prefetched implementation before proposing a defect.";
        var toolCall = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-1", "get_changed_files", new Dictionary<string, object?>())]));
        var client = CreateChatClient(out var sent, toolCall);

        var result = await CreateCore(client).ReviewAsync(pullRequest, context);

        Assert.Equal(ModelGenerationDisposition.Completed, result.GenerationDisposition);
        Assert.Equal(AgentReviewSessionMode.LocalManagedSession, context.ReviewSession?.Mode);
        Assert.Equal(2, sent.Count);
        var groupPrompt = sent[0].Select(message => (message.Role, message.Text)).ToArray();
        Assert.All(
            sent, messages =>
            {
                Assert.Equal(groupPrompt, messages.Take(groupPrompt.Length).Select(message => (message.Role, message.Text)));
                Assert.InRange(ReviewContextBudget.EstimateMessagesTokens(null, messages), 1, cap);
            });
        Assert.Contains(sent[1], message => message.Role == ChatRole.Tool);
    }

    [Fact]
    public async Task GroupSchemaRepairDoesNotSendAnOversizedTranscript()
    {
        var pullRequest = CreatePullRequest();
        var exact = ReviewGroupPrompt.EstimateInputTokens(pullRequest, CreateContext());
        var context = CreateContext(exact);
        var missingComments = new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"summary":"Reviewed","loop_complete":true}"""));
        var client = CreateChatClient(out var sent, missingComments);

        var result = await CreateCore(client).ReviewAsync(pullRequest, context);

        Assert.Single(sent);
        Assert.Equal(ModelGenerationDisposition.Skipped, result.GenerationDisposition);
        Assert.Equal(ReviewContextBudgetOutcome.Skipped, context.ContextBudgetOutcome);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("""{"summary":"Reviewed","comments":[null],"loop_complete":true}""")]
    [InlineData("""{"summary":"Reviewed","comments":[{"message":""}],"loop_complete":true}""")]
    [InlineData("""{"summary":"Reviewed","comments":[{"message":"Missing path","line_number":17}],"loop_complete":true}""")]
    [InlineData("""{"summary":"Reviewed","comments":[{"message":"Outside group","file_path":"src/Other.cs","line_number":17}],"loop_complete":true}""")]
    public async Task MalformedGroupReplyRequestsFallback(string response)
    {
        var invalid = new ChatResponse(new ChatMessage(ChatRole.Assistant, response));
        var client = CreateChatClient(out _, Enumerable.Repeat(invalid, 20).ToArray());

        var result = await CreateCore(client).ReviewAsync(CreatePullRequest(), CreateContext());

        Assert.Equal(ModelGenerationDisposition.InvalidOutput, result.GenerationDisposition);
    }

    [Theory]
    [InlineData("./src/Service.cs")]
    [InlineData("src\\Service.cs")]
    [InlineData("Service.cs")]
    public async Task GroupReplyResolvesAnUnambiguousMemberPath(string path)
    {
        var response = System.Text.Json.JsonSerializer.Serialize(
            new
            {
                summary = "Reviewed",
                comments = new[] { new { file_path = path, line_number = 17, severity = "Warning", message = "A defect" } },
                loop_complete = true,
            });
        var client = CreateChatClient(out _, new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));

        var result = await CreateCore(client).ReviewAsync(CreatePullRequest(), CreateContext());

        Assert.Equal(ModelGenerationDisposition.Completed, result.GenerationDisposition);
        var finding = Assert.Single(result.Comments);
        Assert.Equal("src/Service.cs", finding.FilePath);
        Assert.Equal(17, finding.LineNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GroupReplyRejectsBasenameAlsoUsedByAnotherChangedFile(bool otherFileInGroup)
    {
        var pullRequest = CreatePullRequest();
        var other = pullRequest.ChangedFiles[1] with { Path = "other/Service.cs" };
        var all = pullRequest.ChangedFiles.Append(other).ToArray();
        pullRequest = pullRequest with
        {
            ChangedFiles = otherFileInGroup ? all : pullRequest.ChangedFiles,
            AllChangedFileSummaries = all.Select(file => new ChangedFileSummary(file.Path, file.ChangeType)).ToArray(),
        };
        var response = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant,
                """{"summary":"Reviewed","comments":[{"file_path":"Service.cs","line_number":17,"severity":"Warning","message":"A defect"}],"loop_complete":true}"""));
        var client = CreateChatClient(out _, response);

        var result = await CreateCore(client).ReviewAsync(pullRequest, CreateContext());

        Assert.Equal(ModelGenerationDisposition.InvalidOutput, result.GenerationDisposition);
    }

    [Theory]
    [InlineData(" src/Service.cs", " src/Service.cs")]
    [InlineData("src\\Service.cs", "./src/Service.cs")]
    public async Task GroupReplyRejectsPathsThatMayNameAFileOutsideTheGroup(string outsidePath, string findingPath)
    {
        var pullRequest = CreatePullRequest();
        pullRequest = pullRequest with
        {
            AllChangedFileSummaries = pullRequest.AllPrFileSummaries.Append(new ChangedFileSummary(outsidePath, ChangeType.Edit)).ToArray(),
        };
        var response = System.Text.Json.JsonSerializer.Serialize(
            new
            {
                summary = "Reviewed",
                comments = new[] { new { file_path = findingPath, line_number = 17, severity = "Warning", message = "A defect" } },
                loop_complete = true,
            });
        var client = CreateChatClient(out _, new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));

        var result = await CreateCore(client).ReviewAsync(pullRequest, CreateContext());

        Assert.Equal(ModelGenerationDisposition.InvalidOutput, result.GenerationDisposition);
    }

    [Fact]
    public void CoarseBudgetDoesNotCountMembersAsOutsideFiles()
    {
        var pullRequest = CreatePullRequest();
        var context = CreateContext(tokenizer: "o200k_base");
        var options = new AiReviewOptions();

        Assert.Equal(
            ReviewGroupPrompt.ComputeDiffBudget(pullRequest, context, options),
            ReviewGroupPrompt.ComputeDiffBudget(pullRequest with { AllChangedFileSummaries = pullRequest.AllPrFileSummaries }, context, options));
    }

    [Fact]
    public async Task GroupToolArgumentsCountTowardsTheReplayBudget()
    {
        var pr = CreatePullRequest();
        var tools = Substitute.For<IReviewContextTools>();
        var cap = ReviewGroupPrompt.EstimateInputTokens(pr, CreateContext()) + 500;
        var context = CreateContext(cap + ReviewContextBudget.SafetyMarginTokens, tools: tools);
        var toolCall = new ChatResponse(
            new ChatMessage(
                ChatRole.Assistant,
                [
                    new TextContent("Checking a file."),
                    new FunctionCallContent(
                        "call-1", "get_file_content", new Dictionary<string, object?>
                        {
                            ["path"] = new string('x', 10_000), ["branch"] = "topic", ["startLine"] = 1, ["endLine"] = 1,
                        }),
                ]));
        var client = CreateChatClient(out var sent, toolCall);

        var result = await CreateCore(client).ReviewAsync(pr, context);

        Assert.Single(sent);
        Assert.Equal(ModelGenerationDisposition.Skipped, result.GenerationDisposition);
    }

    [Fact]
    public async Task GroupCompactsAResultWhenToolArgumentsPutReplayOverBudget()
    {
        var pr = CreatePullRequest();
        var tools = Substitute.For<IReviewContextTools>();
        var path = new string('p', 1_200);
        var fileContent = new string('c', 1_200);
        tools.GetFileContentAsync(path, "topic", 1, 1, Arg.Any<CancellationToken>()).Returns(fileContent);
        var cap = ReviewGroupPrompt.EstimateInputTokens(pr, CreateContext()) + 500;
        var context = CreateContext(cap + ReviewContextBudget.SafetyMarginTokens, tools: tools);
        var tool = new ChatMessage(
            ChatRole.Assistant,
            [
                new FunctionCallContent(
                    "call-1", "get_file_content", new Dictionary<string, object?>
                    {
                        ["path"] = path, ["branch"] = "topic", ["startLine"] = 1, ["endLine"] = 1,
                    }),
            ]);
        var client = CreateChatClient(out var sent, new ChatResponse(tool));

        var result = await CreateCore(client).ReviewAsync(pr, context);

        Assert.Equal(ModelGenerationDisposition.Completed, result.GenerationDisposition);
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0].Select(message => message.Text), sent[1].Take(sent[0].Count).Select(message => message.Text));
        var output = Assert.Single(sent[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.Equal("call-1", output.CallId);
        Assert.NotEqual(fileContent, output.Result);
        Assert.InRange(ReviewContextBudget.EstimateGroupMessagesTokens(null, sent[1]), 1, cap);
    }

    [Fact]
    public async Task DisablingLinkedItemsKeepsTheirContentsOutOfTheGroupPrompt()
    {
        var client = CreateChatClient(out var sent);
        var context = CreateContext();
        context.IncludeLinkedItemsInContext = false;

        await CreateCore(client).ReviewAsync(CreatePullRequest(), context);

        var messages = Assert.Single(sent);
        Assert.DoesNotContain(messages, message => message.Text?.Contains("linked requirement", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void FileWeightCountsTheAnnotatedDiffAndPathWithoutFullContent()
    {
        var pullRequest = CreatePullRequest();
        var file = pullRequest.ChangedFiles[0];
        var original = ReviewGroupPrompt.EstimateFileTokens(file, "cl100k_base");

        Assert.Equal(original, ReviewGroupPrompt.EstimateFileTokens(file with { FullContent = new string('x', 100_000) }, "cl100k_base"));
        Assert.True(
            ReviewGroupPrompt.EstimateFileTokens(file with { UnifiedDiff = file.UnifiedDiff + "\n+More details to weigh in the group" }, "cl100k_base") >
            original);
        Assert.True(ReviewGroupPrompt.EstimateFileTokens(file with { Path = file.Path + "/additional/segments/longer-name.cs" }, "cl100k_base") > original);
        Assert.Equal(
            ReviewGroupPrompt.EstimateFileTokens(file with { IsBinary = true }, "cl100k_base"),
            ReviewGroupPrompt.EstimateFileTokens(file with { IsBinary = true, UnifiedDiff = file.UnifiedDiff + " ignored" }, "cl100k_base"));
    }

    [Fact]
    public void PlanningBudgetAccountsForTheGlobalPromptAndPrMetadata()
    {
        const int cap = 80_000;
        var options = new AiReviewOptions();
        var context = CreateContext(cap);
        var pullRequest = CreatePullRequest();

        var beforeFiles = ReviewGroupPrompt.ComputeDiffBudget(pullRequest, context, options);

        Assert.InRange(beforeFiles, 1, cap - 1);
        Assert.Equal(beforeFiles, ReviewGroupPrompt.ComputeDiffBudget(pullRequest with { ChangedFiles = [] }, context, options));
        Assert.True(ReviewGroupPrompt.ComputeDiffBudget(pullRequest with { Description = new string('x', 1_000) }, context, options) < beforeFiles);
        Assert.Equal(0, ReviewGroupPrompt.ComputeDiffBudget(pullRequest, CreateContext(1), options));
    }

    private static ReviewSystemContext CreateContext(
        int cap = 80_000,
        int? modelWindow = null,
        FileComplexityTier tier = FileComplexityTier.Medium,
        string? tokenizer = null,
        IReviewContextTools? tools = null,
        IReadOnlyDictionary<string, string>? overrides = null,
        PromptExperimentContext? experiment = null)
    {
        return new ReviewSystemContext("Review this change for functional regressions.", [], tools)
        {
            ReviewGroupLabel = "Group 1",
            GroupFileReviewMaxInputTokens = cap,
            MaxContextTokens = modelWindow,
            TokenizerName = tokenizer,
            PromptOverrides = overrides ?? new Dictionary<string, string>(),
            PromptExperiment = experiment,
            PerFileHint = new PerFileReviewHint("unrelated hint path", 1, 2, []) { ComplexityTier = tier },
        };
    }

    private static PullRequest CreatePullRequest()
    {
        const string fullSource = "whole-file source marker";
        return new PullRequest(
            "https://forgejo.example",
            "Project",
            "repo",
            "Repo",
            1,
            1,
            "Update call path",
            null,
            "topic",
            "main",
            [
                new ChangedFile("src/Caller.cs", ChangeType.Edit, fullSource, "@@ -41,2 +41,2 @@\n unchanged\n-CallOldService();\n+CallChangedService();"),
                new ChangedFile("src/Service.cs", ChangeType.Edit, fullSource, "@@ -17 +17 @@\n-UseOldDefault();\n+UseNewDefault();"),
            ],
            ExistingThreads:
            [
                new PrCommentThread("one", "src/Caller.cs", 42, [new PrThreadComment("Reviewer", "existing member discussion")]),
                new PrCommentThread("two", "src/Other.cs", 42, [new PrThreadComment("Reviewer", "outside-group discussion")]),
            ],
            LinkedItems: [new LinkedItem("123", "Issue", "linked requirement", null, null, [])]);
    }

    private static IChatClient CreateChatClient(out List<IReadOnlyList<ChatMessage>> sent, params ChatResponse[] responses)
    {
        var calls = new List<IReadOnlyList<ChatMessage>>();
        var client = Substitute.For<IChatClient>();
        client.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add(call.ArgAt<IEnumerable<ChatMessage>>(0).ToArray());
                return calls.Count <= responses.Length
                    ? responses[calls.Count - 1]
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"summary":"Reviewed","comments":[],"loop_complete":true}"""));
            });
        sent = calls;
        return client;
    }

    private static ToolAwareAiReviewCore CreateCore(IChatClient client, AiReviewOptions? options = null)
    {
        return new ToolAwareAiReviewCore(
            client, Microsoft.Extensions.Options.Options.Create(options ?? new AiReviewOptions()), NullLogger<ToolAwareAiReviewCore>.Instance);
    }
}
