// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The messages that the model reads: the earlier turns, and what stays when the conversation exceeds the context.</summary>
public sealed class ChatPromptTests
{
    private static readonly Guid TurnId = Guid.NewGuid();
    private static readonly Guid UserMessageId = Guid.NewGuid();

    // The user can select another model for each message, so earlier turns go out without the data that only their own
    // provider accepts, and with identifiers that every provider accepts. Two turns whose calls share an identifier get
    // different ones.
    [Fact]
    public void EarlierTurnsKeepTheirToolResultsWithoutTheDataOfTheirProvider()
    {
        var prompt = Prompt(
            User("First?"),
            Step(("toolu_1", "a"), ("toolu_1", "b")),
            Result("toolu_1", "data of a"),
            Result("toolu_1", "data of b"),
            Answer("One."),
            User("Second?"),
            Step(("toolu_1", "c")),
            Result("toolu_1", "data of c"),
            Answer("Two."));

        var messages = prompt.Fit(1_000_000).Messages;

        Assert.Equal(
            ["system", "user", "assistant", "tool", "tool", "assistant", "user", "assistant", "tool", "assistant", "user"],
            messages.Select(message => message.Role.Value));
        Assert.Equal(
            ["call00001", "call00002", "call00003"],
            messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Select(call => call.CallId));
        Assert.Equal(
            [("call00001", "data of a"), ("call00002", "data of b"), ("call00003", "data of c")],
            messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => (result.CallId, (string)result.Result!)));
        Assert.Empty(messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>());
        Assert.All(messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>(), call => Assert.Null(call.AdditionalProperties));
    }

    // The result of the call is the same in every turn, and the addition states what the user did since then.
    [Theory]
    [InlineData(ChatPreparedCommentState.Open, "The user has not posted this comment so far.")]
    [InlineData(ChatPreparedCommentState.InReview, "The comment is in the review of the user and not posted so far.")]
    [InlineData(ChatPreparedCommentState.Posted, "The user posted this comment, possibly with another text.")]
    [InlineData(ChatPreparedCommentState.Discarded, "The user discarded this comment.")]
    public void AnEarlierPreparedCommentStatesWhatTheUserDid(ChatPreparedCommentState state, string expected)
    {
        var comment = new ChatPreparedComment(
            new ChatPullRequest(ScmProvider.Forgejo, "https://git.example.test", "17", 1), "acme/shop",
            new PullRequestReviewDraftContent(PullRequestCommentAction.Post, "Hi"));
        var prepared = Result("1", "Prepared a comment.");
        prepared = prepared with
        {
            CommentState = state, Content = new ChatMessageContent(ToolResult: prepared.Content.ToolResult! with { Comment = comment })
        };

        var prompt = Prompt(User("First?"), Step(("1", "a")), prepared, Answer("One."));

        var result = Assert.Single(prompt.Fit(10_000).Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.Equal($"Prepared a comment.\n[{expected}]", result.Result);

        // The state stays when the result is replaced for lack of space, and for an agent without the tool.
        var longer = prepared with { Content = new ChatMessageContent(ToolResult: prepared.Content.ToolResult! with { Result = new string('r', 2_000) }) };
        var replaced = Prompt(User("First?"), Step(("1", "a")), longer, Answer("One.")).Fit(1_000);
        var shortened = Assert.Single(replaced.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.EndsWith($"Read 1. {expected}]", (string)shortened.Result!, StringComparison.Ordinal);
        var undeclared = PromptWith([], User("First?"), Step(("1", "a")), prepared, Answer("One.")).Fit(10_000);
        Assert.Contains(undeclared.Messages, message => message.Text.Contains($"not available for this message. {expected}]", StringComparison.Ordinal));
    }

    [Fact]
    public void AFailedAnswerStaysOut()
    {
        var prompt = Prompt(User("First?"), Answer("Half an answ") with { Status = ChatMessageStatus.Failed }, User("Second?"));

        Assert.Equal(["user", "user", "user"], prompt.Fit(1_000).Messages.Skip(1).Select(message => message.Role.Value));
    }

    // Each text costs one token per character. The oldest result goes first, and the newer one stays when that is enough.
    [Fact]
    public void TheOldestToolResultsAreReplacedFirst()
    {
        var prompt = Prompt(
            User("First?"),
            Step(("1", "a")),
            Result("1", new string('a', 1_000)),
            Answer("One."),
            User("Second?"),
            Step(("2", "b")),
            Result("2", new string('b', 1_000)),
            Answer("Two."));

        var request = prompt.Fit(1_500);

        Assert.True(request.Cut);
        Assert.InRange(request.Tokens, 1_000, 1_500);
        var results = request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => (string)result.Result!)
            .ToList();
        Assert.Contains("ProPR left out this result of lookup", results[0], StringComparison.Ordinal);
        Assert.Contains("Read 1", results[0], StringComparison.Ordinal);
        Assert.Equal(new string('b', 1_000), results[1]);
        Assert.Equal(10, request.Messages.Count);
    }

    // A dropped turn leaves with its tool calls and results, so no result stands without its call.
    [Fact]
    public void TheOldestTurnsLeaveAsAWholeWhenTheReplacedResultsAreNotEnough()
    {
        var prompt = Prompt(
            User(new string('x', 2_000)),
            Step(("1", "a")),
            Result("1", "data"),
            Answer("One."),
            User("Second?"),
            Answer("Two."));

        var request = prompt.Fit(200);

        Assert.True(request.Cut);
        Assert.Equal(["system", "user", "assistant", "user"], request.Messages.Select(message => message.Role.Value));
        Assert.Equal("Second?", request.Messages[1].Text);
    }

    // The message of the turn stays complete, and the results of its newest step lose their end when nothing else is left.
    [Fact]
    public void TheMessageOfTheTurnStaysCompleteAndItsNewestStepIsCutLast()
    {
        var prompt = Prompt(User("First?"), Answer("One."));
        prompt.AddStep(NewStep("1", new string('a', 1_000)));
        prompt.AddStep(NewStep("2", new string('b', 1_000)));

        var request = prompt.Fit(400);

        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "tool"], request.Messages.Select(message => message.Role.Value));
        Assert.Equal("The question", request.Messages[1].Text);
        var results = request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => (string)result.Result!)
            .ToList();
        Assert.Contains("ProPR left out this result", results[0], StringComparison.Ordinal);
        Assert.StartsWith("b", results[1], StringComparison.Ordinal);
        Assert.Contains("ProPR cut this result", results[1], StringComparison.Ordinal);
        Assert.InRange(results[1].Length, 1, 999);
        Assert.Equal(2, prompt.StepCount);
    }

    [Fact]
    public void AConversationWithinTheBudgetStaysComplete()
    {
        var request = PromptWith([], User("First?"), Answer("One.")).Fit(1_000);

        Assert.False(request.Cut);
        Assert.Equal("system".Length + "First?".Length + "One.".Length + "The question".Length, request.Tokens);
    }

    // Each text costs one token per character. The short result needs less than its half, so the long one keeps more.
    [Fact]
    public void ResultsOfTheNewestStepShareTheRestOfTheBudget()
    {
        var prompt = Prompt();
        var step = NewStep("1", new string('a', 5_000));
        prompt.AddStep(step with { Tools = [step.Tools[0], new ChatTurnToolMessage(Guid.NewGuid(), new ChatToolResult("2", "lookup", "short", "Read 2"))] });

        var request = prompt.Fit(2_000);

        var results = request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => (string)result.Result!)
            .ToList();
        Assert.True(request.Cut);
        Assert.InRange(request.Tokens, 1_500, 2_200);
        Assert.Equal("short", results[1]);
        Assert.StartsWith(new string('a', 1_500), results[0], StringComparison.Ordinal);
    }

    // A client administrator removed the repository from the chat scope after an earlier turn had read it.
    [Fact]
    public void AStoredResultOfARepositoryOutsideTheScopeDoesNotReachTheModel()
    {
        var first = Result("1", "data of both");
        var prompt = Prompt(
            User("First?"),
            Step(("1", "a"), ("2", "b")),
            first with
            {
                Content = first.Content with
                {
                    ToolResult = first.Content.ToolResult! with { Repositories = ["git.example.test/17", "git.example.test/19"] }
                }
            },
            Result("2", "data of the scope"),
            Answer("One."));

        var results = prompt.Fit(1_000_000).Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
            .Select(result => (string)result.Result!).ToList();

        Assert.DoesNotContain("data of both", results[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Read 1", results[0], StringComparison.Ordinal);
        Assert.Contains("chat scope does not contain", results[0], StringComparison.Ordinal);
        Assert.Equal("data of the scope", results[1]);
    }

    // The context holds the question and the answer, and an input limit holds the question alone. A model without either
    // gets the default, and a small context keeps at least half of it for the question.
    [Theory]
    [InlineData(100_000, 200_000, 90_000)]
    [InlineData(100_000, 16_000, 7_200)]
    [InlineData(4_000, 100_000, 3_600)]
    [InlineData(100_000, null, 90_000)]
    [InlineData(null, 200_000, 172_627)]
    [InlineData(null, null, 107_827)]
    [InlineData(0, 0, 107_827)]
    [InlineData(null, 4_000, 1_800)]
    public void TheInputBudgetLeavesRoomForTheAnswerAndTheErrorOfTheEstimate(int? maxInput, int? maxContext, long expected) =>
        Assert.Equal(expected, ChatPrompt.InputBudget(maxInput, maxContext));

    // The sentence names the place and carries no content, in the message of the turn and in the earlier messages.
    [Theory]
    [InlineData("conversation", null, null, null, "The user has the Conversation tab of the pull request open.")]
    [InlineData("changes", "src/cart.ts", null, null, "The user has the Changes tab of the pull request open at src/cart.ts.")]
    [InlineData("changes", "src/cart.ts", 10, 10, "The user has the Changes tab of the pull request open at src/cart.ts, line 10.")]
    [InlineData("changes", "src/cart.ts", null, 20, "The user has the Changes tab of the pull request open at src/cart.ts, line 20.")]
    [InlineData("changes", "src/cart.ts", 10, 20, "The user has the Changes tab of the pull request open at src/cart.ts, lines 10 to 20.")]
    public void TheViewContextFollowsTheMessageAsOneSentence(string tab, string? path, int? start, int? end, string sentence)
    {
        var view = new ChatViewContext(tab, path, start, end);
        var question = Stored(ChatMessageRole.User, new ChatMessageContent("What changes here?", view)) with { Id = UserMessageId, TurnId = TurnId };
        var earlier = Stored(ChatMessageRole.User, new ChatMessageContent("And before?", view));

        var messages = new ChatPrompt("system", [earlier, question], TurnId, UserMessageId, [], [], _ => 1).Fit(1_000).Messages;

        Assert.Equal([$"And before?\n\n[{sentence}]", $"What changes here?\n\n[{sentence}]"], messages.Skip(1).Select(message => message.Text));
    }

    // The user selected an agent without tools after an answer that used them. A provider can refuse calls of tools that the
    // request does not declare, and some providers accept only alternating roles.
    [Fact]
    public void CallsOfToolsThatTheTurnDoesNotDeclareBecomeText()
    {
        var messages = PromptWith(
                [],
                User("First?"),
                Step(("c1", "a"), ("c2", "b")),
                Result("c1", "data of a"),
                Result("c2", "data of b"),
                Step(("c3", "c")),
                Result("c3", "data of c"),
                Answer("One."))
            .Fit(1_000_000).Messages;

        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(message => message.Role.Value));
        Assert.All(messages.SelectMany(message => message.Contents), content => Assert.IsType<TextContent>(content));
        Assert.Equal(
            [
                "[For an earlier message, the tool lookup ran: Read c1. The tool and its result are not available for this message.]",
                "[For an earlier message, the tool lookup ran: Read c2. The tool and its result are not available for this message.]",
                "[For an earlier message, the tool lookup ran: Read c3. The tool and its result are not available for this message.]",
                "One.",
            ],
            messages[2].Contents.Cast<TextContent>().Select(content => content.Text));
    }

    // The description of a result can hold the path of a repository or the title of a pull request.
    [Fact]
    public void ACallThatTheTurnDoesNotDeclareKeepsTheDescriptionOfARepositoryOutsideTheScopeBack()
    {
        var result = Result("c1", "data");
        var messages = PromptWith(
                [],
                User("First?"),
                Step(("c1", "a")),
                result with { Content = result.Content with { ToolResult = result.Content.ToolResult! with { Repositories = ["git.example.test/19"] } } },
                Answer("One."))
            .Fit(1_000_000).Messages;

        Assert.Equal(
            "[For an earlier message, the tool lookup ran. Its result holds data of a repository that the chat scope does not contain any more.]",
            Assert.IsType<TextContent>(messages[2].Contents[0]).Text);
    }

    // The result of a call has to follow the call directly, so the text stands in front of the remaining calls.
    [Fact]
    public void TheCallsOfDeclaredToolsKeepTheirResults()
    {
        var mixed = Stored(
            ChatMessageRole.Assistant,
            new ChatMessageContent(ToolCalls: [new ChatToolCall("c1", "gone", "{}"), new ChatToolCall("c2", "lookup", "{}")]));

        var messages = PromptWith([Lookup], User("First?"), mixed, Result("c1", "data of a", "gone"), Result("c2", "data of b"), Answer("One."))
            .Fit(1_000_000).Messages;

        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], messages.Select(message => message.Role.Value));
        Assert.Collection(
            messages[2].Contents,
            content => Assert.Contains("the tool gone ran", Assert.IsType<TextContent>(content).Text, StringComparison.Ordinal),
            content => Assert.Equal(("call00001", "lookup"), (Assert.IsType<FunctionCallContent>(content).CallId, ((FunctionCallContent)content).Name)));
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(messages[3].Contents));
        Assert.Equal(("call00001", "data of b"), (result.CallId, result.Result));
    }

    [Fact]
    public void TheSelectedSkillFollowsItsMessageAndLeavesItsNameInLaterTurns()
    {
        var earlier = Stored(ChatMessageRole.User, new ChatMessageContent("Check it.", Skill: new ChatMessageDefinition(Guid.NewGuid(), 3, "Migration")));
        var question = User("And this?") with { Id = UserMessageId, TurnId = TurnId };

        var messages = new ChatPrompt(
                "system", [earlier, question], TurnId, UserMessageId, [], [], _ => 1, new ChatSetupSelectedSkill("Release", "SKILL-TEXT", ["steps.md"]))
            .Fit(1_000)
            .Messages;

        Assert.Equal("Check it.\n\n[The user selected the skill Migration for this message.]", messages[1].Text);
        Assert.Equal(
            "And this?\n\n[The user selected the skill Release for this message. Follow its procedure:]\n\nSKILL-TEXT\n\nFiles of the skill, which read_skill_file returns: steps.md.",
            messages[2].Text);
    }

    // The earlier turns can be cut, so only the system prompt, the tools and the message of the turn count.
    [Fact]
    public void TheRequiredTokensCountTheSystemPromptTheToolsAndTheMessage()
    {
        var without = PromptWith([], User("First?"), Answer("One."));
        var with = PromptWith([Lookup], User("First?"), Answer("One."));

        Assert.Equal("system".Length + "The question".Length, without.RequiredTokens);
        Assert.True(with.RequiredTokens > without.RequiredTokens);
    }

    private static AIFunction Lookup { get; } = AIFunctionFactory.Create(() => string.Empty, "lookup");

    private static ChatPrompt Prompt(params ChatStoredMessage[] earlier) => PromptWith([Lookup], earlier);

    // The estimate counts one token per character.
    private static ChatPrompt PromptWith(IReadOnlyList<AIFunction> tools, params ChatStoredMessage[] earlier) =>
        new(
            "system",
            [.. earlier, User("The question") with { Id = UserMessageId, TurnId = TurnId }],
            TurnId,
            UserMessageId,
            tools,
            ["git.example.test/17"],
            text => text?.Length ?? 0);

    private static ChatStoredMessage Stored(ChatMessageRole role, ChatMessageContent content) =>
        new(Guid.NewGuid(), 1, null, role, ChatMessageStatus.Completed, content, null, null, DateTimeOffset.UnixEpoch);

    private static ChatStoredMessage User(string text) => Stored(ChatMessageRole.User, new ChatMessageContent(text));

    private static ChatStoredMessage Answer(string? text) => Stored(ChatMessageRole.Assistant, new ChatMessageContent(text));

    private static ChatStoredMessage Result(string callId, string text, string tool = "lookup") =>
        Stored(
            ChatMessageRole.Tool,
            new ChatMessageContent(ToolResult: new ChatToolResult(callId, tool, text, string.Create(CultureInfo.InvariantCulture, $"Read {callId}"))));

    private static ChatStoredMessage Step(params (string Id, string Name)[] calls) =>
        Stored(
            ChatMessageRole.Assistant,
            new ChatMessageContent(
                ToolCalls:
                [
                    .. calls.Select(call => new ChatToolCall(
                        call.Id, "lookup", $$"""{"name":"{{call.Name}}"}""", new Dictionary<string, string> { ["signature"] = "signed" })),
                ],
                Reasoning: [new ChatReasoning("thinking", "signed")]));

    private static ChatTurnStep NewStep(string id, string result) =>
        new(
            Guid.NewGuid(),
            new ChatMessageContent(ToolCalls: [new ChatToolCall(id, "lookup", "{}")]),
            new ChatModelReference(Guid.NewGuid(), Guid.NewGuid()),
            new ChatTurnUsage(0, 0, 0, 0, null, true),
            [new ChatTurnToolMessage(Guid.NewGuid(), new ChatToolResult(id, "lookup", result, $"Read {id}"))],
            1,
            Guid.NewGuid());
}
