// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatConversationLimitsTests
{
    [Theory]
    [InlineData(399, 0, true)]
    [InlineData(400, 0, false)]
    [InlineData(0, 4L * 1024 * 1024 - 1, true)]
    [InlineData(0, 4L * 1024 * 1024, false)]
    public void AConversationAcceptsATurnBelowFourHundredMessagesAndFourMebibytesOfText(int messages, long characters, bool accepts)
    {
        Assert.Equal(accepts, ChatConversationLimits.AcceptsTurn(messages, characters));
    }

    [Fact]
    public void TheTitleTakesTheFirstSixtyCharactersOfTheFirstMessageWithSingleSpaces()
    {
        var title = ChatConversationLimits.TitleFromFirstMessage("  Why does\n\nthe\tbuild " + new string('x', 80));

        Assert.Equal("Why does the build " + new string('x', 41), title);
        Assert.Equal(60, title!.Length);
    }

    // Each emoji is a surrogate pair, so cutting at 60 code units would split the thirtieth emoji.
    [Fact]
    public void TheTitleCountsTextElementsAndNeverSplitsASurrogatePair()
    {
        var title = ChatConversationLimits.TitleFromFirstMessage(string.Concat(Enumerable.Repeat("\U0001F600", 70)));

        Assert.Equal(string.Concat(Enumerable.Repeat("\U0001F600", 60)), title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void AMessageWithoutTextGivesNoTitle(string? text)
    {
        Assert.Null(ChatConversationLimits.TitleFromFirstMessage(text));
    }

    [Fact]
    public void ATitleOfTheUserHoldsOneToTwoHundredCharacters()
    {
        Assert.Equal("Release notes", ChatConversationLimits.NormalizeTitle("  Release\r\n notes "));
        Assert.Equal(new string('t', 200), ChatConversationLimits.NormalizeTitle(new string('t', 200)));
        Assert.Null(ChatConversationLimits.NormalizeTitle(new string('t', 201)));
        Assert.Null(ChatConversationLimits.NormalizeTitle("   "));
        Assert.Null(ChatConversationLimits.NormalizeTitle(null));
    }

    // A title counts text elements, so 200 emoji are a valid title although they take 400 UTF-16 code units, and 201 are
    // not.
    [Fact]
    public void ATitleOfTheUserCountsTextElements()
    {
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 200));

        Assert.Equal(emoji, ChatConversationLimits.NormalizeTitle(emoji));
        Assert.Null(ChatConversationLimits.NormalizeTitle(emoji + "\U0001F600"));
    }

    // Each letter carries three combining marks and each family emoji joins four emoji, so the title from the first
    // message takes more than 200 code units. The user can still give the conversation that title.
    [Theory]
    [InlineData("a\u0300\u0301\u0302")]
    [InlineData("\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466")]
    public void ATitleFromTheFirstMessageIsAValidTitleOfTheUser(string character)
    {
        var title = ChatConversationLimits.TitleFromFirstMessage(string.Concat(Enumerable.Repeat(character, 80)));

        Assert.Equal(string.Concat(Enumerable.Repeat(character, 60)), title);
        Assert.Equal(title, ChatConversationLimits.NormalizeTitle(title));
    }

    // One character can carry any number of combining marks, so a title also holds at most 1,024 UTF-16 code units.
    [Fact]
    public void ATitleOfTheUserHoldsAtMostTheBoundInCodeUnits()
    {
        var withinBound = string.Concat(Enumerable.Repeat("a" + new string('\u0301', 9), 100));
        var beyondBound = string.Concat(Enumerable.Repeat("a" + new string('\u0301', 10), 100));

        Assert.Equal(withinBound, ChatConversationLimits.NormalizeTitle(withinBound));
        Assert.Null(ChatConversationLimits.NormalizeTitle(beyondBound));
        Assert.Null(ChatConversationLimits.NormalizeTitle("a" + new string('\u0301', 1100)));
    }

    // Sixty characters of 31 code units each would take 1,860 code units, so the title takes the 33 whole characters that
    // fit into the bound. A message whose first character alone exceeds the bound gives no title.
    [Fact]
    public void ATitleFromTheFirstMessageKeepsTheBoundInCodeUnits()
    {
        var character = "a" + new string('\u0301', 30);

        var title = ChatConversationLimits.TitleFromFirstMessage(string.Concat(Enumerable.Repeat(character, 60)));

        Assert.Equal(string.Concat(Enumerable.Repeat(character, 33)), title);
        Assert.Equal(title, ChatConversationLimits.NormalizeTitle(title));
        Assert.Null(ChatConversationLimits.TitleFromFirstMessage("a" + new string('\u0301', 1100) + " and more"));
    }

    // The limit of a conversation counts the characters of the content, not the length of its stored JSON, in which the
    // property names and the escape sequences of characters outside ASCII would count as well.
    [Fact]
    public void TheContentCharactersCountEveryTextOfTheContent()
    {
        var user = new ChatMessageContent("Gr\u00FC\u00DFe", new ChatViewContext("changes", "src/a.cs", 1, 2));
        var assistant = new ChatMessageContent("Ok", ToolCalls: [new ChatToolCall("c1", "read_file", "{\"path\":\"a\"}")]);
        var tool = new ChatMessageContent(ToolResult: new ChatToolResult("c1", "read_file", "body", "Read a"));

        Assert.Equal(5 + 7 + 8, ChatConversationLimits.ContentCharacters(user));
        Assert.Equal(2 + 2 + 9 + 12, ChatConversationLimits.ContentCharacters(assistant));
        Assert.Equal(2 + 9 + 4 + 6, ChatConversationLimits.ContentCharacters(tool));
        Assert.Equal(0, ChatConversationLimits.ContentCharacters(new ChatMessageContent()));

        var comment = new ChatPreparedComment(
            new ChatPullRequest(ScmProvider.Forgejo, "https://git.example.test", "17", 1), "acme/shop",
            new PullRequestReviewDraftContent(
                PullRequestCommentAction.PostLine, "Why?", Anchor: new PullRequestLineCommentRequest("r1", "a.cs", PullRequestDiffSide.New, 2, Quote: "a\nb")));
        var prepared = new ChatMessageContent(ToolResult: tool.ToolResult! with { Comment = comment });
        Assert.Equal(2 + 9 + 4 + 6 + 9 + 4 + 4 + 3, ChatConversationLimits.ContentCharacters(prepared));
    }
}
