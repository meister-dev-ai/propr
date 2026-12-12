// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The tools that prepare comments on a pull request.</summary>
public sealed partial class PullRequestChatToolsTests
{
    private const string CartDiff =
        "@@ -10,3 +10,4 @@\n const subtotal = sum(items)\n+  const discount = apply(cart)\n-  return subtotal\n+  return subtotal - discount\n }\n@@ -30,1 +31,2 @@\n }\n+  const discount = apply(cart)\n";

    [Fact]
    public async Task AGeneralCommentIsPreparedForThePullRequestAndNothingElse()
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(PullRequestChatTools.DraftComment, ("text", "Ready to merge."));

        Assert.Equal((ChatToolOutcome.Ok, "Prepared a general comment on pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        Assert.Contains("has not posted it", answer.Result, StringComparison.Ordinal);
        Assert.Equal((1, "17", "acme/shop"), (answer.Comment!.PullRequest.Number, answer.Comment.PullRequest.RepositoryId, answer.Comment.RepositoryPath));
        Assert.Equal((PullRequestCommentAction.Post, "Ready to merge."), (answer.Comment.Content.Action, answer.Comment.Content.Text));
        Assert.Equal(["git.example.test/17"], answer.Repositories);
    }

    // The place comes from the code, because models count the lines of a diff wrongly. An added line has no line on the old
    // side, and a context line has one. Removed code is found on the old side.
    [Theory]
    [InlineData("return subtotal - discount", PullRequestDiffSide.New, 12, null, null)]
    [InlineData("  return subtotal", PullRequestDiffSide.Old, 11, null, null)]
    [InlineData("const subtotal = sum(items)", PullRequestDiffSide.New, 10, null, 10)]
    [InlineData("  const discount = apply(cart)\n  return subtotal - discount\n", PullRequestDiffSide.New, 12, 11, null)]
    public async Task ACommentOnLinesFindsItsPlaceByTheCode(string code, PullRequestDiffSide side, int line, int? startLine, int? oldLine)
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(PullRequestChatTools.DraftComment, ("text", "Why?"), ("path", "src/cart.ts"), ("code", code));

        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        var anchor = answer.Comment!.Content.Anchor!;
        Assert.Equal(new PullRequestLineCommentRequest(Revision.Key, "src/cart.ts", side, line, startLine, oldLine), anchor with { Quote = null });

        // Forgejo has no comments on several lines, so such a comment quotes them.
        Assert.Equal(startLine is null ? null : "  const discount = apply(cart)\n  return subtotal - discount", anchor.Quote);
    }

    [Fact]
    public async Task CodeThatTheDiffContainsTwiceNeedsTheLine()
    {
        this.GivenCommentablePullRequest();
        (string, object?)[] arguments = [("text", "Why?"), ("path", "src/cart.ts"), ("code", "const discount = apply(cart)")];

        var ambiguous = await this.DraftAsync(PullRequestChatTools.DraftComment, arguments);
        var placed = await this.DraftAsync(PullRequestChatTools.DraftComment, [.. arguments, ("line", 32)]);

        Assert.Equal(ChatToolOutcome.Failed, ambiguous.Outcome);
        Assert.Contains("from the lines 11, 32", ambiguous.Result, StringComparison.Ordinal);
        Assert.Null(ambiguous.Comment);
        Assert.Equal(32, placed.Comment!.Content.Anchor!.Line);
    }

    // Line 11 of the old version was removed, and the same code stands unchanged in line 20 of the new one.
    [Fact]
    public async Task CodeOnBothSidesOfTheDiffIsFoundByTheLineOrTheVersion()
    {
        this.GivenCommentablePullRequest();
        this.GivenDiff(Revision, "@@ -10,2 +10,1 @@\n if (empty)\n-  return false;\n@@ -21,1 +20,1 @@\n   return false;\n");
        (string, object?)[] arguments = [("text", "Why?"), ("path", "src/cart.ts"), ("code", "return false;")];

        var ambiguous = await this.DraftAsync(PullRequestChatTools.DraftComment, arguments);
        var byLine = await this.DraftAsync(PullRequestChatTools.DraftComment, [.. arguments, ("line", 11)]);
        var byVersion = await this.DraftAsync(PullRequestChatTools.DraftComment, [.. arguments, ("removed", true)]);
        var unchanged = await this.DraftAsync(PullRequestChatTools.DraftComment, [.. arguments, ("removed", false)]);

        Assert.Equal(ChatToolOutcome.Failed, ambiguous.Outcome);
        Assert.Contains("from the lines 20, 11 (removed)", ambiguous.Result, StringComparison.Ordinal);
        Assert.All(
            new[] { byLine, byVersion },
            answer => Assert.Equal((PullRequestDiffSide.Old, 11), (answer.Comment!.Content.Anchor!.Side, answer.Comment.Content.Anchor.Line)));
        Assert.Equal((PullRequestDiffSide.New, 20), (unchanged.Comment!.Content.Anchor!.Side, unchanged.Comment.Content.Anchor.Line));
    }

    // Forgejo shows such a comment at the last line only, so without the quote nobody would see the other lines.
    [Fact]
    public async Task LinesThatAreTooLongForAQuoteAreRefused()
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(
            PullRequestChatTools.DraftComment,
            ("text", new string('a', PullRequestChatTools.MaxCommentCharacters - 20)),
            ("path", "src/cart.ts"),
            ("code", "const discount = apply(cart)\nreturn subtotal - discount"));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains("too long for a quote", answer.Result, StringComparison.Ordinal);
        Assert.Null(answer.Comment);
    }

    [Theory]
    [InlineData("other code", "does not contain this code")]
    [InlineData(null, "needs code")]
    public async Task ACommentOnLinesFailsWithoutCodeOfTheDiff(string? code, string reason)
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(PullRequestChatTools.DraftComment, ("text", "Why?"), ("path", "src/cart.ts"), ("code", code));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains(reason, answer.Result, StringComparison.Ordinal);
        Assert.Null(answer.Comment);
    }

    [Fact]
    public async Task AReplyAndAStatusNameTheirThread()
    {
        this.GivenCommentablePullRequest(ScmProvider.GitLab);

        var reply = await this.DraftAsync(PullRequestChatTools.DraftReply, ("thread", " 2 "), ("text", "Fixed."));
        var status = await this.DraftAsync(PullRequestChatTools.DraftStatus, ("thread", "2"), ("status", "wontfix"));
        var unknown = await this.DraftAsync(PullRequestChatTools.DraftStatus, ("thread", "2"), ("status", "done"));
        var without = await this.DraftAsync(PullRequestChatTools.DraftStatus, ("thread", "1"), ("status", "fixed"));

        Assert.Equal(new PullRequestReviewDraftContent(PullRequestCommentAction.Reply, "Fixed.", "2"), reply.Comment!.Content);
        Assert.Equal(new PullRequestReviewDraftContent(PullRequestCommentAction.Status, null, "2", "wontFix"), status.Comment!.Content);
        Assert.All(new[] { reply, status }, answer => Assert.Equal("ProPR bot: The total ignores the discount.", answer.Comment!.ThreadText));
        Assert.Contains("The status done does not exist.", unknown.Result, StringComparison.Ordinal);
        Assert.Equal("This thread has no status.", without.Result);
    }

    // The fifth thread is an entry that the provider wrote itself.
    [Theory]
    [InlineData("5")]
    [InlineData("9")]
    public async Task AThreadThatTakesNoReplyFails(string thread)
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(PullRequestChatTools.DraftReply, ("thread", thread), ("text", "Fixed."));

        Assert.Equal(
            (ChatToolOutcome.Failed, $"Pull request #1 has no thread {thread}. Call get_pull_request_conversation for the threads."),
            (answer.Outcome, answer.Result));
        Assert.Null(answer.Comment);
    }

    [Fact]
    public async Task ForgejoHasNoThreadStatus()
    {
        this.GivenCommentablePullRequest();

        var answer = await this.DraftAsync(PullRequestChatTools.DraftStatus, ("thread", "2"), ("status", "fixed"));

        Assert.Equal(
            (ChatToolOutcome.Failed, "Forgejo has no API to resolve a conversation. The user resolves it in Forgejo."), (answer.Outcome, answer.Result));
    }

    [Fact]
    public async Task ACommentHasATextOfTheAllowedLength()
    {
        this.GivenCommentablePullRequest();

        Assert.Equal("The comment has no text.", (await this.DraftAsync(PullRequestChatTools.DraftComment, ("text", " "))).Result);
        Assert.Contains(
            "can have 8000", (await this.DraftAsync(PullRequestChatTools.DraftComment, ("text", new string('x', 8_001)))).Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APullRequestOutsideTheScopeTakesNoComment()
    {
        this.GivenCommentablePullRequest();
        this.GivenSourceOutsideTheScope("19", "acme/secret");

        var answer = await this.CallAsync(PullRequestChatTools.DraftComment, ("repository", "acme/secret"), ("number", 1), ("text", "Hello"));

        Assert.Equal(ChatToolOutcome.Refused, answer.Outcome);
        Assert.Null(answer.Comment);
    }

    // The license for tasks and the tool group of the agent each remove the tools.
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task TheToolsNeedTheLicenseAndTheToolGroup(bool licensed, bool allowed, bool expected)
    {
        this.GivenRepository("17", "acme/shop");
        var setup = ChatSetup.None with
        {
            Agent = new ChatSetupAgent("Helper", string.Empty, allowed ? [ChatToolGroup.Comments] : [ChatToolGroup.PullRequests]),
        };

        var tools = await this.OpenAsync(null, licensed, setup);

        Assert.Equal(expected, PullRequestChatTools.CommentTools.All(name => tools.Tools.Any(tool => tool.Name == name)));
        Assert.Equal(expected, PullRequestChatTools.CommentTools.Any(name => tools.Tools.Any(tool => tool.Name == name)));
    }

    private void GivenCommentablePullRequest(ScmProvider provider = ScmProvider.Forgejo)
    {
        this.GivenRepository("17", "acme/shop", provider: provider);
        this.GivenPullRequest("17", "acme/shop", 1);
        this.GivenFiles(Revision);
        this.GivenDiff(Revision, CartDiff);
        this.GivenThreads(Threads);
    }

    private Task<ChatToolAnswer> DraftAsync(string tool, params (string Name, object? Value)[] arguments) =>
        this.CallAsync(tool, [("repository", "acme/shop"), ("number", 1), .. arguments]);
}
