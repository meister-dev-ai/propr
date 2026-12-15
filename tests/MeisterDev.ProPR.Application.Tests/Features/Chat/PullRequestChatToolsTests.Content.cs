// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The tools that read the conversation, the changed files, the diffs and the ProPR reviews of a pull request.</summary>
public sealed partial class PullRequestChatToolsTests
{
    private static readonly PullRequestViewRevision Revision = new("head-1", "base-1");

    private static PullRequestViewThread[] Threads =>
    [
        Thread("1", PullRequestViewThreadKind.General, null, Comment("Bob", "Is this ready?\nThread at src/fake.ts")),
        Thread("2", PullRequestViewThreadKind.File, "Active", Comment("ProPR bot", "The total ignores the discount.", true)) with
        {
            FilePath = "src/cart.ts", Line = 12, StartLine = 10
        },
        Thread("3", PullRequestViewThreadKind.File, "Fixed", Comment("Bob", "Typo.")) with { FilePath = "src/cart.ts", OldLine = 4 },
        Thread("4", PullRequestViewThreadKind.ReviewSummary, null, Comment("Bob", "Good work.")) with { ReviewState = "APPROVED" },
        Thread("5", PullRequestViewThreadKind.Activity, null, Comment("Forgejo", "Alice pushed a commit.")),
    ];

    // The second line of the first comment reads like the header of a thread. It stays indented, so it belongs to the comment.
    [Fact]
    public async Task TheConversationHoldsAuthorPlaceAndStatusOfEachThread()
    {
        this.GivenChangedPullRequest();
        this.GivenThreads(Threads);

        var answer = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "Conversation of pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        Assert.Equal(["git.example.test/17"], answer.Repositories);
        Assert.Equal(
            """
                Conversation of pull request #1 in acme/shop, filter all, threads: 4, read at 2026-12-10 08:00:00Z, part 1 of 1.
                Thread [1]
                  Bob, 2026-12-10 08:00:00Z:
                    Is this ready?
                    Thread at src/fake.ts

                Thread at src/cart.ts, lines 10 to 12, status Active [2]
                  ProPR, 2026-12-10 08:00:00Z:
                    The total ignores the discount.

                Thread at src/cart.ts, line 4 of the old version, status Fixed [3]
                  Bob, 2026-12-10 08:00:00Z:
                    Typo.

                Review summary, status APPROVED [4]
                  Bob, 2026-12-10 08:00:00Z:
                    Good work.
                """.ReplaceLineEndings("\n"),
            answer.Result.ReplaceLineEndings("\n").TrimEnd());
    }

    // One thread is open without a comment of ProPR, and one thread with a comment of ProPR is closed.
    [Theory]
    [InlineData("unresolved", "Please rename this.")]
    [InlineData("ProPR", "The old finding.")]
    public async Task TheFilterSelectsTheThreads(string filter, string selected)
    {
        this.GivenChangedPullRequest();
        this.GivenThreads(
        [
            Thread("1", PullRequestViewThreadKind.File, "Active", Comment("Bob", "Please rename this.")),
            Thread("2", PullRequestViewThreadKind.File, "Fixed", Comment("ProPR bot", "The old finding.", true)),
            Thread("3", PullRequestViewThreadKind.General, null, Comment("Bob", "Good work.")),
        ]);

        var answer = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1), ("filter", filter));

        Assert.Contains("threads: 1,", answer.Result, StringComparison.Ordinal);
        Assert.Contains(selected, answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownFilterNamesTheKnownOnes()
    {
        this.GivenChangedPullRequest();

        var answer = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1), ("filter", "mine"));

        Assert.Equal((ChatToolOutcome.Failed, "The filter mine does not exist. Use all, unresolved or propr."), (answer.Outcome, answer.Result));
    }

    // The parts together hold every comment once, and none exceeds the limit of a tool result.
    [Fact]
    public async Task ALongConversationComesInParts()
    {
        this._maxResultCharacters = 2_000;
        this.GivenChangedPullRequest();
        this.GivenThreads(
        [
            .. Enumerable.Range(1, 100).Select(number => Thread($"{number}", PullRequestViewThreadKind.General, null, Comment("Bob", $"Comment <{number}>")))
        ]);

        var read = await this.ReadAllPartsAsync(PullRequestChatTools.GetConversation);

        Assert.InRange(read.Parts.Count, 3, 10);
        Assert.All(read.Parts, part => Assert.InRange(part.Length, 1, 2_000));
        Assert.All(Enumerable.Range(1, 100), number => Assert.Equal(2, read.Text.Split($"<{number}>").Length));
        Assert.Contains(
            $"part 1 of {read.Parts.Count}. Call get_pull_request_conversation with part 2 for the next part.", read.Parts[0], StringComparison.Ordinal);
        var beyond = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1), ("part", read.Parts.Count + 1));
        Assert.Equal(
            (ChatToolOutcome.Failed, $"The result has {read.Parts.Count} parts, and part {read.Parts.Count + 1} does not exist."),
            (beyond.Outcome, beyond.Result));
    }

    // A comment and a push between two calls of a run change neither the number of the parts nor their limits.
    [Fact]
    public async Task TheLaterPartsComeFromTheTextOfTheFirstPart()
    {
        this._maxResultCharacters = 2_000;
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision);
        this.GivenThreads([Thread("1", PullRequestViewThreadKind.General, null, Comment("Bob", string.Concat(Enumerable.Repeat("An old line\n", 400))))]);
        this.GivenDiff(Revision, string.Concat(Enumerable.Repeat("+an old line\n", 400)));
        (string, object?)[] pullRequest = [("repository", "acme/shop"), ("number", 1)];
        (string, object?)[] file = [.. pullRequest, ("path", "src/cart.ts")];
        var run = await this.StartRunAsync();
        var conversation = await CallAsync(run, PullRequestChatTools.GetConversation, pullRequest);
        var diff = await CallAsync(run, PullRequestChatTools.GetFileDiff, file);
        this.GivenThreads([Thread("2", PullRequestViewThreadKind.General, null, Comment("Bob", "A new comment"))]);
        this.GivenDiff(Revision, "+a new line\n");

        var nextConversation = await CallAsync(run, PullRequestChatTools.GetConversation, [.. pullRequest, ("part", 2)]);
        var nextDiff = await CallAsync(run, PullRequestChatTools.GetFileDiff, [.. file, ("part", 2)]);

        Assert.Equal(FirstLine(conversation).Replace("part 1 of", "part 2 of").Replace("part 2 for", "part 3 for"), FirstLine(nextConversation));
        Assert.Contains("An old line", nextConversation.Result, StringComparison.Ordinal);
        Assert.Equal(FirstLine(diff).Replace("part 1 of", "part 2 of").Replace("part 2 for", "part 3 for"), FirstLine(nextDiff));
        Assert.Contains("+an old line", nextDiff.Result, StringComparison.Ordinal);

        // The first part reads the pull request again.
        var again = await CallAsync(run, PullRequestChatTools.GetConversation, pullRequest);
        Assert.Contains("A new comment", again.Result, StringComparison.Ordinal);

        static string FirstLine(ChatToolAnswer answer) => answer.Result.Split('\n')[0];
    }

    [Fact]
    public async Task ALimitWithoutSpaceForAPartIsReportedAndNotCutSilently()
    {
        this._maxResultCharacters = 250;
        this.GivenChangedPullRequest();
        this.GivenThreads(Threads);

        var answer = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains("CHAT_MAX_TOOL_RESULT_CHARACTERS", answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetainedThreadsCarryTheReasonOfTheFailedRead()
    {
        this.GivenChangedPullRequest();
        this.GivenThreads(Threads, PullRequestViewLiveFailure.Throttled);

        var answer = await this.CallAsync(PullRequestChatTools.GetConversation, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        Assert.Contains("limits the number of requests", answer.Result, StringComparison.Ordinal);
        Assert.Contains("The threads are the ones that ProPR retained and can be incomplete.", answer.Result, StringComparison.Ordinal);
        Assert.Contains("Is this ready?", answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFileListHoldsChangeTypeAndLineCounts()
    {
        this.GivenChangedPullRequest();
        this.GivenFiles(
            Revision, new PullRequestViewChangedFile("src/cart.ts", "src/basket.ts", ChangeType.Rename, 3, 1),
            new PullRequestViewChangedFile("logo.png", null, ChangeType.Add));

        var answer = await this.CallAsync(PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "2 of 2 changed files of pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        var result = JsonDocument.Parse(answer.Result).RootElement;
        var first = result.GetProperty("files")[0];
        Assert.Equal(
            ("head-1", "src/cart.ts", "src/basket.ts", "rename", 3, 1), (
                result.GetProperty("headCommit").GetString(),
                first.GetProperty("path").GetString(),
                first.GetProperty("originalPath").GetString(),
                first.GetProperty("change").GetString(),
                first.GetProperty("additions").GetInt32(),
                first.GetProperty("deletions").GetInt32()));
        Assert.False(result.GetProperty("files")[1].TryGetProperty("additions", out _));
    }

    [Theory]
    [InlineData(1_000_000, PullRequestChatTools.MaxListedFiles, PullRequestChatTools.MaxListedFiles)]
    [InlineData(2_000, 1, PullRequestChatTools.MaxListedFiles - 1)]
    public async Task ALongFileListHoldsTheFirstFilesAndTheTotal(int maxResultCharacters, int least, int most)
    {
        this._maxResultCharacters = maxResultCharacters;
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision, [.. Enumerable.Range(1, 400).Select(number => new PullRequestViewChangedFile($"src/{number}.ts", null, ChangeType.Edit))]);

        var answer = await this.CallAsync(PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1));

        Assert.True(answer.Result.Length <= maxResultCharacters);
        var result = JsonDocument.Parse(answer.Result).RootElement;
        var returned = result.GetProperty("returned").GetInt32();
        Assert.InRange(returned, least, most);
        Assert.Equal((400, returned), (result.GetProperty("total").GetInt32(), result.GetProperty("files").GetArrayLength()));
    }

    [Theory]
    [InlineData(1_000_000, 2)]
    [InlineData(4_000, 20)]
    public async Task TheNextOffsetLeadsToEveryFile(int maxResultCharacters, int mostCalls)
    {
        this._maxResultCharacters = maxResultCharacters;
        this.GivenChangedPullRequest();
        var files = Enumerable.Range(1, 400).Select(number => $"src/{number}.ts").ToList();
        this.GivenFiles(Revision, [.. files.Select(path => new PullRequestViewChangedFile(path, null, ChangeType.Edit))]);
        var read = new List<string?>();
        int? offset = 0;
        var calls = 0;

        for (; offset is not null && calls < mostCalls; calls++)
        {
            var answer = await this.CallAsync(PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1), ("offset", offset));
            var result = JsonDocument.Parse(answer.Result).RootElement;
            read.AddRange(result.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("path").GetString()));
            offset = result.TryGetProperty("nextOffset", out var next) ? next.GetInt32() : null;
        }

        Assert.Null(offset);
        Assert.Equal(files, read);
    }

    // A push removes a file before the offset. The second call continues the list of the first one, so it skips no file.
    [Fact]
    public async Task APushBetweenTwoCallsDoesNotMoveTheFilesBehindTheOffset()
    {
        this.GivenChangedPullRequest();
        var files = Enumerable.Range(1, 400).Select(number => new PullRequestViewChangedFile($"src/{number}.ts", null, ChangeType.Edit)).ToArray();
        this.GivenFiles(Revision, files);
        var run = await this.StartRunAsync();
        await CallAsync(run, PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1));
        this.GivenFiles(Revision, files[1..]);

        var answer = await CallAsync(
            run, PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1), ("offset", PullRequestChatTools.MaxListedFiles));

        var result = JsonDocument.Parse(answer.Result).RootElement;
        Assert.Equal((400, "src/301.ts"), (result.GetProperty("total").GetInt32(), result.GetProperty("files")[0].GetProperty("path").GetString()));
    }

    // An empty page without a next offset would look like the end of the list.
    [Fact]
    public async Task AFileThatDoesNotFitIntoAResultFailsTheCallWithTheSetting()
    {
        this._maxResultCharacters = 250;
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision, new PullRequestViewChangedFile(new string('a', 250), null, ChangeType.Edit));

        var answer = await this.CallAsync(PullRequestChatTools.ListFiles, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains(ChatTurnOptions.MaxToolResultCharactersSetting, answer.Result, StringComparison.Ordinal);
    }

    // Neither tool has retained data to fall back to, so the answer is the reason alone.
    [Theory]
    [InlineData(PullRequestChatTools.ListFiles)]
    [InlineData(PullRequestChatTools.GetFileDiff)]
    public async Task AFailedReadOfTheChangesNamesItsReason(string tool)
    {
        this.GivenChangedPullRequest();
        this._reader.GetFilesAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns(Files(PullRequestViewRevision.None) with { LiveFailure = PullRequestViewLiveFailure.Throttled, LiveFailureMessage = "token=secret" });

        var answer = await this.CallAsync(
            tool,
            tool == PullRequestChatTools.GetFileDiff
                ? [("repository", "acme/shop"), ("number", 1), ("path", "src/cart.ts")]
                : [("repository", "acme/shop"), ("number", 1)]);

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains("limits the number of requests", answer.Result, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongDiffComesInPartsThatTogetherAreTheDiff()
    {
        this._maxResultCharacters = 2_000;
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision);
        var unified = string.Concat(Enumerable.Range(1, 500).Select(number => $"+const value{number} = {number};\n"));
        this.GivenDiff(Revision, unified);

        var read = await this.ReadAllPartsAsync(PullRequestChatTools.GetFileDiff, ("path", "src/cart.ts"));

        Assert.StartsWith(
            "Diff of src/cart.ts in pull request #1 in acme/shop at head-1, added lines: 500, deleted lines: 0, part 1 of ", read.Parts[0],
            StringComparison.Ordinal);
        Assert.All(read.Parts, part => Assert.InRange(part.Length, 1, 2_000));
        Assert.Equal(unified, read.Text);
    }

    // A push between the list and the diff makes the revision of the list outdated. The tool reads the list once more.
    [Fact]
    public async Task APushBetweenTheReadsLeadsToOneNewFileList()
    {
        var pushed = new PullRequestViewRevision("head-2", "base-1");
        this.GivenChangedPullRequest();
        this._reader.GetFilesAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns(Files(Revision), Files(pushed));
        this.GivenDiffAnswer(Revision, Diff(pushed, null) with { Outcome = PullRequestViewChangesOutcome.RevisionChanged });
        this.GivenDiff(pushed, "+new line\n");

        var answer = await this.CallAsync(PullRequestChatTools.GetFileDiff, ("repository", "acme/shop"), ("number", 1), ("path", "src/cart.ts"));

        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        Assert.Contains("at head-2", answer.Result, StringComparison.Ordinal);
        Assert.EndsWith("+new line\n", answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APullRequestThatKeepsChangingFailsAfterTheSecondList()
    {
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision);
        this.GivenDiffAnswer(Revision, Diff(Revision, null) with { Outcome = PullRequestViewChangesOutcome.RevisionChanged });

        var answer = await this.CallAsync(PullRequestChatTools.GetFileDiff, ("repository", "acme/shop"), ("number", 1), ("path", "src/cart.ts"));

        Assert.Equal(
            (ChatToolOutcome.Failed, "The author changed pull request #1 in acme/shop while ProPR read it. Call the tool again."),
            (answer.Outcome, answer.Result));
        await this._reader.Received(2).GetFilesAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(
        null, ChatToolOutcome.Failed,
        "The pull request #1 in acme/shop does not change the file src/cart.ts. Call list_pull_request_files for the changed files.")]
    [InlineData(FileDiffAvailability.Binary, ChatToolOutcome.Ok, "The file src/cart.ts in pull request #1 in acme/shop is binary and has no text diff.")]
    [InlineData(FileDiffAvailability.ProviderUnavailable, ChatToolOutcome.Failed, "Forgejo returned no diff of src/cart.ts in pull request #1 in acme/shop.")]
    public async Task AFileWithoutADiffNamesTheReason(string? availability, ChatToolOutcome outcome, string text)
    {
        this.GivenChangedPullRequest();
        this.GivenFiles(Revision);
        this.GivenDiffAnswer(
            Revision,
            availability is null
                ? Diff(Revision, null) with { Outcome = PullRequestViewChangesOutcome.FileNotChanged }
                : Diff(Revision, new PullRequestViewFileDiff("src/cart.ts", null, ChangeType.Edit, availability, null, "from the provider", null, null)));

        var answer = await this.CallAsync(PullRequestChatTools.GetFileDiff, ("repository", "acme/shop"), ("number", 1), ("path", "src/cart.ts"));

        Assert.Equal((outcome, text), (answer.Outcome, answer.Result));
    }

    // The result holds what the list shows of a review and nothing of its protocol.
    [Fact]
    public async Task TheReviewsHoldStatusTimesCommitAndFindings()
    {
        this.GivenChangedPullRequest();
        this._reader.ListReviewsAsync(
                Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), PullRequestChatTools.MaxListedReviews, Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestViewReviews(
                    [],
                    12,
                    0,
                    0,
                    [],
                    true,
                    null,
                    false,
                    [
                        new PullRequestViewJob(
                            Guid.NewGuid(), new PrJobSummaryDto(Guid.NewGuid(), JobStatus.Completed, Now, Now.AddMinutes(5), 3, 10, 10, []), true, "head-1")
                    ],
                    [],
                    0,
                    null,
                    false,
                    null));

        var answer = await this.CallAsync(PullRequestChatTools.GetReviews, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "1 of 12 ProPR reviews of pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        var review = JsonDocument.Parse(answer.Result).RootElement.GetProperty("reviews")[0];
        Assert.Equal(
            ["reviewId", "status", "submittedAt", "completedAt", "headCommit", "findings"], review.EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            ("completed", "head-1", 3), (
                review.GetProperty("status").GetString(), review.GetProperty("headCommit").GetString(), review.GetProperty("findings").GetInt32()));
        Assert.Equal((Now, Now.AddMinutes(5)), (review.GetProperty("submittedAt").GetDateTimeOffset(), review.GetProperty("completedAt").GetDateTimeOffset()));
    }

    // The repository is in the chat scope, and the pull request list of the client does not hold the pull request.
    [Theory]
    [InlineData(PullRequestChatTools.GetConversation)]
    [InlineData(PullRequestChatTools.ListFiles)]
    [InlineData(PullRequestChatTools.GetFileDiff)]
    [InlineData(PullRequestChatTools.GetReviews)]
    [InlineData(PullRequestChatTools.GetReviewFindings)]
    public async Task APullRequestOutsideTheListIsRefusedBeforeARead(string tool)
    {
        this.GivenRepository("17", "acme/shop");

        var answer = await this.CallAsync(
            tool,
            tool == PullRequestChatTools.GetFileDiff
                ? [("repository", "acme/shop"), ("number", 99), ("path", "src/cart.ts")]
                : [("repository", "acme/shop"), ("number", 99)]);

        Assert.Equal((ChatToolOutcome.Refused, "The pull request list of Acme holds no pull request #99 in acme/shop."), (answer.Outcome, answer.Result));
        Assert.Empty(this._reader.ReceivedCalls());
    }

    // The client lost the pull request between the lookup in the list and the read.
    [Theory]
    [InlineData(PullRequestChatTools.GetConversation)]
    [InlineData(PullRequestChatTools.ListFiles)]
    [InlineData(PullRequestChatTools.GetFileDiff)]
    public async Task AReadWithoutAResultIsRefusedLikeAMissingPullRequest(string tool)
    {
        this.GivenChangedPullRequest();
        this._reader.GetThreadsAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns((PullRequestViewThreadsContent?)null);
        this._reader.GetFilesAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns((PullRequestViewFilesContent?)null);

        var answer = await this.CallAsync(
            tool,
            tool == PullRequestChatTools.GetFileDiff
                ? [("repository", "acme/shop"), ("number", 1), ("path", "src/cart.ts")]
                : [("repository", "acme/shop"), ("number", 1)]);

        Assert.Equal((ChatToolOutcome.Refused, "The pull request list of Acme holds no pull request #1 in acme/shop."), (answer.Outcome, answer.Result));
    }

    [Theory]
    [InlineData("a\nbb\nccc\n", 5, new[] { "a\nbb\n", "ccc\n" })]
    [InlineData("abcdefgh", 3, new[] { "abc", "def", "gh" })]
    [InlineData("ab\U0001F600c", 3, new[] { "ab", "\U0001F600c" })]
    [InlineData("", 3, new[] { "" })]
    public void ATextSplitsAfterLinesAndNeverInsideACharacter(string text, int size, string[] parts) =>
        Assert.Equal(parts, ChatTextParts.Split(text, size));

    private async Task<(IReadOnlyList<string> Parts, string Text)> ReadAllPartsAsync(string tool, params (string Name, object? Value)[] more)
    {
        var parts = new List<string>();
        var text = new StringBuilder();
        do
        {
            var answer = await this.CallAsync(tool, [("repository", "acme/shop"), ("number", 1), ("part", parts.Count + 1), .. more]);
            Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
            parts.Add(answer.Result);
            text.Append(answer.Result[(answer.Result.IndexOf('\n') + 1)..]);
        } while (parts[^1].Split('\n')[0].Contains(" for the next part.", StringComparison.Ordinal));

        return (parts, text.ToString());
    }

    private void GivenChangedPullRequest()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 1);
    }

    private void GivenThreads(IReadOnlyList<PullRequestViewThread> threads, PullRequestViewLiveFailure? failure = null) =>
        this._reader.GetThreadsAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestViewThreadsContent(
                    failure is null ? PullRequestViewContentSource.Live : PullRequestViewContentSource.Retained, Now, failure, threads));

    private void GivenFiles(PullRequestViewRevision revision, params PullRequestViewChangedFile[] files) =>
        this._reader.GetFilesAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>()).Returns(Files(revision, files));

    private void GivenDiff(PullRequestViewRevision revision, string unified) =>
        this.GivenDiffAnswer(
            revision,
            Diff(
                revision,
                new PullRequestViewFileDiff(
                    "src/cart.ts", null, ChangeType.Edit, FileDiffAvailability.Available, unified, null, unified.Count(letter => letter == '\n'), 0)));

    private void GivenDiffAnswer(PullRequestViewRevision requested, PullRequestViewFileDiffContent answer) =>
        this._reader.GetFileDiffAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), requested.Key, "src/cart.ts", Arg.Any<CancellationToken>())
            .Returns(answer);

    private static PullRequestViewFilesContent Files(PullRequestViewRevision revision, params PullRequestViewChangedFile[] files) =>
        new(PullRequestViewChangesOutcome.Answered, PullRequestViewContentSource.Live, Now, null, null, revision, null, null, files);

    private static PullRequestViewFileDiffContent Diff(PullRequestViewRevision revision, PullRequestViewFileDiff? diff) =>
        new(PullRequestViewChangesOutcome.Answered, PullRequestViewContentSource.Live, Now, null, null, revision, null, diff);

    private static PullRequestViewThread Thread(string id, PullRequestViewThreadKind kind, string? status, PullRequestViewComment comment) =>
        new(id, id, kind, null, null, status, Now, [comment]);

    private static PullRequestViewComment Comment(string author, string body, bool byProPR = false) =>
        new("c", author, author, null, false, Now, null, body) { IsAiAuthored = byProPR };
}
