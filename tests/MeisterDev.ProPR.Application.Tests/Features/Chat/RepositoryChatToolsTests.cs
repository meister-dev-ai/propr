// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The tools that read the files of repositories and ask ProCursor: which repository and commit they read, how they cut a
///     result, and which sources reach ProCursor.
/// </summary>
public sealed class RepositoryChatToolsTests
{
    private const string Host = "https://git.example.test";
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T08:00:00Z");

    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IPullRequestIndexStore _index = Substitute.For<IPullRequestIndexStore>();
    private readonly IChatPullRequestReader _pullRequests = Substitute.For<IChatPullRequestReader>();
    private readonly IChatRepositoryReader _repositories = Substitute.For<IChatRepositoryReader>();
    private readonly IProCursorGateway _proCursor = Substitute.For<IProCursorGateway>();
    private readonly IChatRepositoryFiles _files = Substitute.For<IChatRepositoryFiles>();
    private readonly List<ChatRepositoryRequest> _requests = [];
    private ChatScopeSelection _scope = ChatScopeSelection.Default;
    private int _maxResultCharacters = 16_000;

    public RepositoryChatToolsTests()
    {
        var candidate = Scope("organization", new ChatRepository("acme", "acme", "17", "acme/shop"), new ChatRepository("acme", "acme", "18", "acme/web"));
        this._settings.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => new ChatStoredSettings([], this._scope, null, null));
        this._settings.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([candidate]);
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._index.ListSourcesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(
        [
            Source(candidate.ConnectionId, "17", "acme/shop"), Source(candidate.ConnectionId, "18", "acme/web"), Source(Guid.NewGuid(), "19", "acme/secret"),
        ]);
        this._files.CommitSha.Returns(Commit);
        this._files.Branch.Returns("main");
        this._files.MaxFileSizeBytes.Returns(1_048_576);
        this._files.ListAsync(Arg.Any<CancellationToken>()).Returns(["README.md", "src/cart.ts", "src/checkout/total.ts"]);
        this.GivenFile("src/cart.ts", "one\ntwo\r\nthree\n");
        this._repositories.OpenAsync(Arg.Do<ChatRepositoryRequest>(this._requests.Add), Arg.Any<CancellationToken>())
            .Returns(new ChatRepositoryOpening(this._files, null));
    }

    [Theory]
    [InlineData(RepositoryChatTools.GetFileTree)]
    [InlineData(RepositoryChatTools.GetFileContent)]
    [InlineData(RepositoryChatTools.SearchCode)]
    [InlineData(RepositoryChatTools.SearchPaths)]
    public async Task ARepositoryOutsideTheScopeIsRefusedWithoutARead(string tool)
    {
        var answer = await this.CallAsync(tool, ("repository", "acme/secret"), ("path", "README.md"), ("query", "x"));

        Assert.Equal(
            (ChatToolOutcome.Refused, "The repository acme/secret is not in the chat scope of Acme, or it does not exist."), (answer.Outcome, answer.Result));
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task TheFileTreeListsThePathsBelowThePrefix()
    {
        var answer = await this.CallAsync(RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("pathPrefix", "/SRC/"));

        Assert.Equal("acme/shop at 0123456789 (branch main), paths below SRC/, 2 files\nsrc/cart.ts\nsrc/checkout/total.ts", answer.Result);
        Assert.Equal("2 of 2 paths in acme/shop", answer.Summary);
        Assert.Equal(["git.example.test/17"], answer.Repositories);
    }

    [Fact]
    public async Task ALongFileTreeStatesHowManyPathsItLeavesOut()
    {
        this._files.ListAsync(Arg.Any<CancellationToken>()).Returns([.. Enumerable.Range(1, 2_500).Select(number => $"file-{number:0000}.txt")]);
        this._maxResultCharacters = 100_000;

        var answer = await this.CallAsync(RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));
        this._maxResultCharacters = 300;
        var shorter = await this.CallAsync(RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));

        Assert.StartsWith(
            "acme/shop at 0123456789 (branch main), the first 2000 of 2500 files. Use pathPrefix to list fewer files.\nfile-0001.txt\n", answer.Result);
        Assert.Equal(2_001, answer.Result.Split('\n').Length);
        Assert.InRange(shorter.Result.Length, 200, 300);
        Assert.Contains($"the first {shorter.Result.Split('\n').Length - 1} of 2500 files", shorter.Result);
    }

    [Theory]
    [InlineData(null, null, "lines 1 to 3 of 3\n1 | one\n2 | two\n3 | three")]
    [InlineData(2, 2, "lines 2 to 2 of 3\n2 | two")]
    [InlineData(3, 90, "lines 3 to 3 of 3\n3 | three")]
    public async Task AFileIsReadWithItsLineNumbers(int? start, int? end, string expected)
    {
        var answer = await this.CallAsync(
            RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "/src/cart.ts"), ("startLine", start), ("endLine", end));

        Assert.Equal($"acme/shop at 0123456789 (branch main), src/cart.ts, {expected}", answer.Result);
    }

    // The parts of a long file join to the complete file.
    [Fact]
    public async Task ALongFileNamesTheCallForItsNextLines()
    {
        this.GivenFile("long.txt", string.Join('\n', Enumerable.Range(1, 400).Select(number => $"line {number}")));
        this._maxResultCharacters = 2_000;
        var lines = new List<string>();
        var start = 1;

        // A result that returns no line would repeat the same call, so the number of calls is bounded.
        for (var call = 0; call < 400 && start <= 400; call++)
        {
            var answer = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "long.txt"), ("startLine", start));
            Assert.InRange(answer.Result.Length, 1, 2_000);
            var read = answer.Result.Split('\n');
            lines.AddRange(read.Skip(1));
            start += read.Length - 1;
            Assert.Equal(start <= 400, read[0].EndsWith($"Call get_file_content with startLine {start} for the next lines.", StringComparison.Ordinal));
        }

        Assert.Equal(Enumerable.Range(1, 400).Select(number => $"{number} | line {number}"), lines);
    }

    // The parts of a long line join to the complete line.
    [Fact]
    public async Task ALineThatExceedsTheResultComesInParts()
    {
        var content = string.Concat(Enumerable.Range(1, 600).Select(number => $"{number};"));
        this.GivenFile("app.min.js", content);
        this._maxResultCharacters = 2_000;
        var first = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "app.min.js"));
        var second = await this.CallAsync(
            RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "app.min.js"), ("startLine", 1), ("linePart", 2));
        var third = await this.CallAsync(
            RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "app.min.js"), ("startLine", 1), ("linePart", 3));
        var missing = await this.CallAsync(
            RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "app.min.js"), ("startLine", 1), ("linePart", 4));

        Assert.EndsWith(" [part 1 of 3 of this line. Call get_file_content with startLine 1 and linePart 2 for the next part.]", first.Result);
        Assert.EndsWith(" [part 3 of 3 of this line]", third.Result);
        Assert.Equal(content, TextOf(first) + TextOf(second) + TextOf(third));
        Assert.Equal((ChatToolOutcome.Failed, "Line 1 has 3 parts, and part 4 does not exist."), (missing.Outcome, missing.Result));

        static string TextOf(ChatToolAnswer answer) => answer.Result.Split('\n')[1].Split(" | ")[1].Split(" [part")[0];
    }

    [Theory]
    [InlineData(RepositoryChatTools.GetFileTree)]
    [InlineData(RepositoryChatTools.GetFileContent)]
    public async Task ALimitThatLeavesNoSpaceForALineNamesTheSetting(string tool)
    {
        this._maxResultCharacters = 45;

        var answer = await this.CallAsync(tool, ("repository", "acme/shop"), ("path", "src/cart.ts"));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.StartsWith("CHAT_MAX_TOOL_RESULT_CHARACTERS is 45", answer.Result);
    }

    [Fact]
    public async Task ThePathOfAFileKeepsItsSpaces()
    {
        this.GivenFile(" leading.txt", "with a space");
        this.GivenFile("leading.txt", "without a space");

        var answer = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", " leading.txt"));
        var empty = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "  "));

        Assert.EndsWith("1 | with a space", answer.Result);
        Assert.Equal((ChatToolOutcome.Failed, "The path is empty. Use search_paths to find the path."), (empty.Outcome, empty.Result));
    }

    [Fact]
    public async Task ASymbolicLinkIsReadAsThePathOfItsTarget()
    {
        this._files.ReadAsync("current", Arg.Any<CancellationToken>()).Returns(new ChatRepositoryFile(8, "releases", false, true));

        var answer = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "current"));

        Assert.Equal(
            "acme/shop at 0123456789 (branch main), current, a symbolic link, whose text is the path of its target, lines 1 to 1 of 1\n1 | releases",
            answer.Result);
    }

    [Theory]
    [InlineData("missing.ts", "acme/shop holds no file missing.ts at 0123456789. Use search_paths to find the path.")]
    [InlineData("large.sql", "The file large.sql has 2000000 bytes. ProPR reads files up to 1048576 bytes for this client.")]
    [InlineData("logo.dat", "The file logo.dat has a binary format, so ProPR cannot show it as text.")]
    public async Task AFileWithoutTextNamesTheReason(string path, string expected)
    {
        this._files.ReadAsync("large.sql", Arg.Any<CancellationToken>()).Returns(new ChatRepositoryFile(2_000_000, null, true));
        this._files.ReadAsync("logo.dat", Arg.Any<CancellationToken>()).Returns(new ChatRepositoryFile(3, null, false));

        var answer = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", path));

        Assert.Equal((ChatToolOutcome.Failed, expected), (answer.Outcome, answer.Result));
    }

    [Fact]
    public async Task ALineRangeBehindTheEndNamesTheLength()
    {
        var answer = await this.CallAsync(RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "src/cart.ts"), ("startLine", 4));

        Assert.Equal(
            (ChatToolOutcome.Failed, "The file src/cart.ts has 3 lines. Use a startLine up to 3 and an endLine that does not precede it."),
            (answer.Outcome, answer.Result));
    }

    [Theory]
    [InlineData(null, CodeSearchModes.ExactPhrase)]
    [InlineData("Identifier", CodeSearchModes.ExactIdentifier)]
    [InlineData("regex", CodeSearchModes.Regex)]
    public async Task TheCodeSearchReturnsItsMatchesAndWhatItLeftOut(string? mode, string expected)
    {
        this._files.SearchCodeAsync("total", expected, new CodeSearchFilterSet(null, "**/*.ts", "src/"), Arg.Any<CancellationToken>()).Returns(
            new CodeSearchResult(
                RepositorySearchStatuses.Partial, "source", "repository", expected, null,
                [
                    new CodeSearchMatch("src/cart.ts", 12, "const total = 1", "typescript", 1, false),
                    new CodeSearchMatch("src/app.min.ts", 1, "const a = 1;", "typescript", 2, true),
                ],
                [
                    new RepositorySearchLimitation("logo.png", RepositorySearchLimitationReasons.BinaryFile, "binary"),
                    new RepositorySearchLimitation("large.sql", RepositorySearchLimitationReasons.ProviderFetchFailed, "too large"),
                ],
                true));

        var answer = await this.CallAsync(
            RepositoryChatTools.SearchCode, ("repository", "acme/shop"), ("query", "total"), ("mode", mode), ("pathPrefix", "src/"), ("fileGlob", "**/*.ts"));

        Assert.Equal(
            "acme/shop at 0123456789 (branch main), 2 matching lines, and there are more. Use a longer query, pathPrefix or fileGlob."
            + " The search left out 1 files that are too large or not readable.\nsrc/cart.ts:12: const total = 1\nsrc/app.min.ts:1: const a = 1; [line cut]",
            answer.Result);
        Assert.Equal("2 matching lines in acme/shop", answer.Summary);
    }

    [Fact]
    public async Task AnInvalidSearchNamesTheReason()
    {
        this._files.SearchCodeAsync("(", CodeSearchModes.Regex, Arg.Any<CodeSearchFilterSet>(), Arg.Any<CancellationToken>()).Returns(
            new CodeSearchResult(
                RepositorySearchStatuses.InvalidRequest, "source", "repository", CodeSearchModes.Regex, null, [],
                [new RepositorySearchLimitation(null, RepositorySearchLimitationReasons.InvalidRegex, "Not enough )'s.")], false));

        var pattern = await this.CallAsync(RepositoryChatTools.SearchCode, ("repository", "acme/shop"), ("query", "("), ("mode", "regex"));
        var mode = await this.CallAsync(RepositoryChatTools.SearchCode, ("repository", "acme/shop"), ("query", "x"), ("mode", "fuzzy"));

        Assert.Equal((ChatToolOutcome.Failed, "The search is invalid: Not enough )'s."), (pattern.Outcome, pattern.Result));
        Assert.Equal((ChatToolOutcome.Failed, "The mode fuzzy does not exist. Use phrase, identifier or regex."), (mode.Outcome, mode.Result));
    }

    [Fact]
    public async Task ThePathSearchReturnsPaths()
    {
        this._files.SearchPathsAsync("cart.ts", PathSearchModes.ExactName, Arg.Any<CodeSearchFilterSet>(), Arg.Any<CancellationToken>()).Returns(
            new PathSearchResult(
                RepositorySearchStatuses.Success, "source", "repository", PathSearchModes.ExactName, null,
                [new PathSearchMatch("src/cart.ts", "typescript", 1)], [], false));

        var answer = await this.CallAsync(RepositoryChatTools.SearchPaths, ("repository", "acme/shop"), ("query", "cart.ts"), ("mode", "name"));

        Assert.Equal("acme/shop at 0123456789 (branch main), 1 matching paths.\nsrc/cart.ts", answer.Result);
    }

    // All calls of a run read the commit of the first call, and the end of the run closes the files.
    [Fact]
    public async Task ARunOpensABranchOnceAndClosesItAtItsEnd()
    {
        var release = Substitute.For<IChatRepositoryFiles>();
        release.CommitSha.Returns(Commit);
        release.Branch.Returns("release");
        release.ListAsync(Arg.Any<CancellationToken>()).Returns(["README.md"]);
        this._repositories.OpenAsync(Arg.Is<ChatRepositoryRequest>(request => request.Branch == "release"), Arg.Any<CancellationToken>())
            .Returns(new ChatRepositoryOpening(release, null));
        this._requests.Clear();
        var tools = await this.OpenAsync(null);
        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));
        await this.CallAsync(tools, RepositoryChatTools.GetFileContent, ("repository", "ACME/shop"), ("path", "src/cart.ts"));
        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", "release"));

        Assert.Equal([null, "release"], this._requests.Select(request => request.Branch));
        Assert.All(this._requests, request => Assert.Equal((ClientId, "17"), (request.ClientId, request.Repository.Source.RepositoryId)));
        this._files.DidNotReceive().Dispose();

        tools.Dispose();

        this._files.Received(1).Dispose();
        release.Received(1).Dispose();
    }

    // Somebody pushes to main between the calls, so the second opening of main would return another commit.
    [Theory]
    [InlineData(null, "main", 1)]
    [InlineData("main", null, 2)]
    public async Task ACallWithTheNameOfTheDefaultBranchReadsTheSameCommitAsACallWithout(string? first, string? second, int openings)
    {
        var pushed = Substitute.For<IChatRepositoryFiles>();
        pushed.CommitSha.Returns("fedcba9876543210fedcba9876543210fedcba98");
        pushed.Branch.Returns("main");
        pushed.ListAsync(Arg.Any<CancellationToken>()).Returns(["pushed.md"]);
        var opened = 0;
        this._repositories.OpenAsync(Arg.Any<ChatRepositoryRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ChatRepositoryOpening(++opened == 1 ? this._files : pushed, null));
        var tools = await this.OpenAsync(null);

        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", first));
        var answers = new[]
        {
            await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", second)),
            await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", second)),
        };
        tools.Dispose();

        Assert.All(answers, answer => Assert.StartsWith("acme/shop at 0123456789 (branch main), 3 files", answer.Result));
        Assert.Equal(openings, opened);
        this._files.Received(1).Dispose();
        pushed.Received(openings - 1).Dispose();
    }

    // The reader ends its wait for a copy before the turn ends, so every request names the end of the turn.
    [Fact]
    public async Task ARequestForFilesNamesTheEndOfTheTurn()
    {
        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, "17", 5), Now.AddMinutes(5));

        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));
        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/web"));

        Assert.Equal([Now.AddMinutes(5), Now.AddMinutes(5)], this._requests.Select(request => request.TurnEndsAt));
    }

    // In a conversation about a pull request, its repository is read at the head of the pull request. Another repository and
    // a named branch are not.
    [Fact]
    public async Task APullRequestChatReadsTheHeadOfThePullRequest()
    {
        this._files.Branch.Returns((string?)null);
        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, "17", 5));

        var answer = await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));
        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", "main"));
        await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/web"));

        Assert.StartsWith("acme/shop at 0123456789 (head of pull request #5), 3 files", answer.Result);
        Assert.Equal(
            [("17", null, 5), ("17", "main", null), ("18", null, null)],
            this._requests.Select(request => (request.Repository.RepositoryId, request.Branch, request.PullRequest)));
        await this._pullRequests.Received(1).GetOverviewAsync(
            Arg.Any<ChatToolContext>(), new PullRequestIdentity(ScmProvider.Forgejo, Host, "17", 5), Arg.Any<CancellationToken>());
    }

    // The model can pass the head commit of the pull request, which it saw in another result, as ref.
    [Theory]
    [InlineData(Commit)]
    [InlineData("0123456789")]
    [InlineData("0123456789ABCDEF")]
    public async Task TheHeadCommitOfThePullRequestAsRefReadsTheHeadOfThePullRequest(string reference)
    {
        this._files.Branch.Returns((string?)null);
        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, "17", 5));

        var first = await this.CallAsync(tools, RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "src/cart.ts"), ("ref", reference));
        var second = await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", reference));
        var withoutRef = await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"));
        tools.Dispose();

        Assert.Equal(ChatToolOutcome.Ok, first.Outcome);
        Assert.StartsWith("acme/shop at 0123456789 (head of pull request #5), src/cart.ts", first.Result);
        Assert.All([second, withoutRef], answer => Assert.StartsWith("acme/shop at 0123456789 (head of pull request #5), 3 files", answer.Result));
        Assert.Equal([("17", null, 5)], this._requests.Select(request => (request.Repository.RepositoryId, request.Branch, request.PullRequest)));
        this._files.Received(1).Dispose();
    }

    // The checkout resolves references by name, so another commit is tried as a branch and then refused with what to pass.
    [Fact]
    public async Task AnotherCommitAsRefIsRefusedWithTheHeadOfThePullRequest()
    {
        this._files.Branch.Returns((string?)null);
        this._repositories.OpenAsync(Arg.Is<ChatRepositoryRequest>(request => request.Branch != null), Arg.Any<CancellationToken>())
            .Returns(new ChatRepositoryOpening(null, ChatRepositoryFailure.ReferenceNotFound));
        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, "17", 5));

        var answer = await this.CallAsync(
            tools, RepositoryChatTools.GetFileContent, ("repository", "acme/shop"), ("path", "src/cart.ts"), ("ref", "755b2291ab"));

        Assert.Equal(
            (ChatToolOutcome.Failed,
                "The repository acme/shop has no branch 755b2291ab, and the tools cannot read a single commit. Pass the name of a branch, or omit ref to read the head of pull request #5 at commit 0123456789."),
            (answer.Outcome, answer.Result));
        Assert.Equal(
            [("17", null, 5), ("17", "755b2291ab", null)],
            this._requests.Select(request => (request.Repository.RepositoryId, request.Branch, request.PullRequest)));
    }

    [Theory]
    [InlineData(null, "the default branch")]
    [InlineData(5, "the head of pull request #5")]
    public async Task ACommitAsRefIsRefusedWithWhatToPassInstead(int? pullRequest, string read)
    {
        this._repositories.OpenAsync(Arg.Any<ChatRepositoryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ChatRepositoryOpening(null, ChatRepositoryFailure.ReferenceNotFound));
        var tools = await this.OpenAsync(pullRequest is { } number ? new ChatPullRequest(ScmProvider.Forgejo, Host, "17", number) : null);

        var answer = await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", "755b2291"));

        Assert.Equal(
            $"The repository acme/shop has no branch 755b2291, and the tools cannot read a single commit. Pass the name of a branch, or omit ref to read {read}.",
            answer.Result);
    }

    // A branch can carry a name that looks like a commit.
    [Fact]
    public async Task ABranchWhoseNameLooksLikeACommitIsRead()
    {
        this._files.Branch.Returns("cafe1234");

        var answer = await this.CallAsync(RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", "cafe1234"));

        Assert.StartsWith("acme/shop at 0123456789 (branch cafe1234), 3 files", answer.Result);
        Assert.Equal(["cafe1234"], this._requests.Select(request => request.Branch));
    }

    // The head of the pull request stands for the commit, so a failure of the whole repository is reported as such.
    [Fact]
    public async Task ACommitAsRefNamesWhyTheHeadOfThePullRequestCannotBeRead()
    {
        this._repositories.OpenAsync(Arg.Any<ChatRepositoryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ChatRepositoryOpening(null, ChatRepositoryFailure.StillCopying));
        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, "17", 5));

        var answer = await this.CallAsync(tools, RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", Commit));

        Assert.StartsWith("ProPR still copies the repository acme/shop", answer.Result);
        Assert.Single(this._requests);
    }

    [Theory]
    [InlineData(ChatRepositoryFailure.ReferenceNotFound, "gone", "The repository acme/shop has no branch gone.")]
    [InlineData(ChatRepositoryFailure.ReferenceNotFound, null, "The repository acme/shop has no default branch with a commit.")]
    [InlineData(ChatRepositoryFailure.TooLarge, null, "The repository acme/shop is too large for the chat. It exceeds the repository size limit of Acme.")]
    [InlineData(
        ChatRepositoryFailure.StillCopying, null,
        "ProPR still copies the repository acme/shop for its first read. The copy continues in the background, so the user can ask again in a few minutes.")]
    [InlineData(ChatRepositoryFailure.Unsupported, null, "The connection of Acme does not allow ProPR to read the files of acme/shop with git.")]
    [InlineData(ChatRepositoryFailure.Failed, null, "ProPR could not read the files of acme/shop from Forgejo.")]
    public async Task ARepositoryThatCannotBeReadNamesTheReason(ChatRepositoryFailure failure, string? branch, string expected)
    {
        this._repositories.OpenAsync(Arg.Any<ChatRepositoryRequest>(), Arg.Any<CancellationToken>()).Returns(new ChatRepositoryOpening(null, failure));

        var answer = await this.CallAsync(RepositoryChatTools.GetFileTree, ("repository", "acme/shop"), ("ref", branch));

        Assert.Equal((ChatToolOutcome.Failed, expected), (answer.Outcome, answer.Result));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task TheProCursorToolsNeedTheServiceAndASource(bool configured, bool source, bool offered)
    {
        this._proCursor.IsConfigured.Returns(configured);
        this.GivenProCursorSources(source ? [new ChatProCursorSourceCandidate(Guid.NewGuid(), "Handbook", ProCursorSourceKind.AdoWiki)] : []);

        var tools = await this.OpenAsync(null);

        Assert.Equal(offered, tools.Tools.Any(tool => tool.Name == ProCursorChatTools.AskKnowledge));
        Assert.Equal(offered, tools.Tools.Any(tool => tool.Name == ProCursorChatTools.GetSymbolInfo));
    }

    // ProCursor reads a query without sources as a query of every source of the client, so each query names the sources.
    [Fact]
    public async Task ProCursorSearchesOnlyTheSourcesOfTheScope()
    {
        var handbook = new ChatProCursorSourceCandidate(Guid.NewGuid(), "Handbook", ProCursorSourceKind.AdoWiki);
        var shop = new ChatProCursorSourceCandidate(Guid.NewGuid(), "shop", ProCursorSourceKind.Repository);
        var secret = new ChatProCursorSourceCandidate(Guid.NewGuid(), "secret", ProCursorSourceKind.Repository);
        this._scope = ChatScopeSelection.Default with
        {
            ProCursorSourceMode = ChatProCursorSourceMode.Selected, ProCursorSourceIds = [handbook.SourceId, shop.SourceId]
        };
        this._proCursor.IsConfigured.Returns(true);
        this.GivenProCursorSources([handbook, shop, secret]);
        var queries = new List<ProCursorKnowledgeQueryRequest>();
        this._proCursor.AskKnowledgeAsync(Arg.Do<ProCursorKnowledgeQueryRequest>(queries.Add), Arg.Any<CancellationToken>())
            .Returns(new ProCursorKnowledgeAnswerDto("ok", [Match(handbook.SourceId, "Refunds take 14 days."), Match(secret.SourceId, "hidden")]));
        var symbols = new List<ProCursorSymbolQueryRequest>();
        this._proCursor.GetSymbolInsightAsync(Arg.Do<ProCursorSymbolQueryRequest>(symbols.Add), Arg.Any<CancellationToken>())
            .Returns(new ProCursorSymbolInsightDto("not_found", null, false, true, null, []));

        var all = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "How long do refunds take?"));
        await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Cart"), ("source", "SHOP"));
        var refused = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Cart"), ("source", "secret"));
        await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));

        Assert.Equal([handbook.SourceId, shop.SourceId], queries[0].KnowledgeSourceIds!);
        Assert.Equal([shop.SourceId], queries[1].KnowledgeSourceIds!);
        Assert.Equal(2, queries.Count);
        Assert.Contains("Refunds take 14 days.", all.Result);
        Assert.DoesNotContain("hidden", all.Result);
        Assert.Equal([$"procursor:{handbook.SourceId}"], all.Repositories);

        // A later turn sends the stored results of exactly these sources to the model again.
        using var tools = await this.OpenAsync(null);
        Assert.Equal(
            [$"procursor:{handbook.SourceId}", $"procursor:{shop.SourceId}"],
            tools.RepositoryKeys.Where(key => key.StartsWith("procursor:", StringComparison.Ordinal)));
        Assert.Equal(ChatToolOutcome.Refused, refused.Outcome);
        Assert.Equal([handbook.SourceId, shop.SourceId], symbols.Select(symbol => symbol.SourceId));
    }

    // A source without a ready index or without symbols cannot tell whether it holds the symbol.
    [Fact]
    public async Task ASymbolLookupNamesTheSourcesThatProCursorCouldNotSearch()
    {
        var handbook = new ChatProCursorSourceCandidate(Guid.NewGuid(), "Handbook", ProCursorSourceKind.AdoWiki);
        var shop = new ChatProCursorSourceCandidate(Guid.NewGuid(), "shop", ProCursorSourceKind.Repository);
        var web = new ChatProCursorSourceCandidate(Guid.NewGuid(), "web", ProCursorSourceKind.Repository);
        this._proCursor.IsConfigured.Returns(true);
        this.GivenProCursorSources([handbook, shop, web]);
        this.GivenSymbol(handbook, new ProCursorSymbolInsightDto("unsupportedLanguage", null, false, false, null, []));
        this.GivenSymbol(shop, new ProCursorSymbolInsightDto("unavailable", null, false, false, null, []));
        this.GivenSymbol(web, new ProCursorSymbolInsightDto("notFound", null, false, true, null, []));

        var missing = await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));
        this.GivenSymbol(web, Insight("class Cart", 1));
        var found = await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));
        this.GivenProCursorSources([handbook, shop]);
        var none = await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));

        const string NotSearched =
            " ProCursor could not search Handbook (the index does not support symbols), shop (the index is not ready).";
        Assert.Equal((ChatToolOutcome.Ok, $"No source that ProCursor searched holds the symbol Cart.{NotSearched}"), (missing.Outcome, missing.Result));
        Assert.Equal((ChatToolOutcome.Failed, $"ProCursor searched no source for the symbol Cart.{NotSearched}"), (none.Outcome, none.Result));
        using var json = JsonDocument.Parse(found.Result);
        string[] named = [$"procursor:{handbook.SourceId}", $"procursor:{shop.SourceId}"];
        Assert.Equal(named, missing.Repositories);
        Assert.Equal([$"procursor:{web.SourceId}", .. named], found.Repositories);
        Assert.Equal("web", Assert.Single(json.RootElement.GetProperty("symbols").EnumerateArray()).GetProperty("source").GetString());
        Assert.Equal(
            [("Handbook", "the index does not support symbols"), ("shop", "the index is not ready")],
            json.RootElement.GetProperty("notSearched").EnumerateArray()
                .Select(entry => (entry.GetProperty("source").GetString(), entry.GetProperty("reason").GetString())));
    }

    // The display name of a source is not unique, and ProCursor can leave a source out of a query.
    [Fact]
    public async Task AKnowledgeAnswerSeparatesSourcesOfTheSameNameAndNamesTheOnesThatWereLeftOut()
    {
        var first = new ChatProCursorSourceCandidate(Guid.Parse("11111111-0000-0000-0000-000000000000"), "Handbook", ProCursorSourceKind.AdoWiki);
        var second = new ChatProCursorSourceCandidate(Guid.Parse("22222222-0000-0000-0000-000000000000"), "Handbook", ProCursorSourceKind.AdoWiki);
        this._proCursor.IsConfigured.Returns(true);
        this.GivenProCursorSources([first, second]);
        this._proCursor.AskKnowledgeAsync(Arg.Any<ProCursorKnowledgeQueryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorKnowledgeAnswerDto("complete", [Match(first.SourceId, "Refunds take 14 days.")], SkippedSourceIds: [second.SourceId]));

        var answer = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Refunds"));
        var ambiguous = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Refunds"), ("source", "handbook"));
        await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Refunds"), ("source", "Handbook (22222222)"));

        using var json = JsonDocument.Parse(answer.Result);
        Assert.Equal("Handbook (11111111)", json.RootElement.GetProperty("matches")[0].GetProperty("source").GetString());
        Assert.Equal("Handbook (22222222)", Assert.Single(json.RootElement.GetProperty("notSearched").EnumerateArray()).GetString());
        Assert.Equal([$"procursor:{first.SourceId}", $"procursor:{second.SourceId}"], answer.Repositories);
        Assert.Equal(ChatToolOutcome.Failed, ambiguous.Outcome);
        Assert.Contains("Handbook (11111111), Handbook (22222222)", ambiguous.Result);
        await this._proCursor.Received(1).AskKnowledgeAsync(
            Arg.Is<ProCursorKnowledgeQueryRequest>(query => query.KnowledgeSourceIds!.Count == 1 && query.KnowledgeSourceIds[0] == second.SourceId),
            Arg.Any<CancellationToken>());
    }

    // ProCursor returns at most the requested number of relations, so a full list does not show whether more exist.
    [Theory]
    [InlineData(ProCursorChatTools.MaxRelations - 1, false)]
    [InlineData(ProCursorChatTools.MaxRelations, true)]
    public async Task AFullListOfRelationsIsMarkedAsCut(int relations, bool cut)
    {
        var shop = new ChatProCursorSourceCandidate(Guid.NewGuid(), "shop", ProCursorSourceKind.Repository);
        this._proCursor.IsConfigured.Returns(true);
        this.GivenProCursorSources([shop]);
        this.GivenSymbol(shop, Insight("class Cart", relations));

        var answer = await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));

        using var json = JsonDocument.Parse(answer.Result);
        Assert.Equal(cut, json.RootElement.GetProperty("symbols")[0].TryGetProperty("relationsCut", out _));
    }

    [Fact]
    public async Task ALongProCursorResultStaysJsonAndMarksWhatIsCut()
    {
        var shop = new ChatProCursorSourceCandidate(Guid.NewGuid(), "shop", ProCursorSourceKind.Repository);
        this._proCursor.IsConfigured.Returns(true);
        this.GivenProCursorSources([shop]);
        this._proCursor.AskKnowledgeAsync(Arg.Any<ProCursorKnowledgeQueryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ProCursorKnowledgeAnswerDto("complete", [Match(shop.SourceId, new string('"', 5_000)), Match(shop.SourceId, "short")]));
        this.GivenSymbol(shop, Insight(new string('s', 5_000), ProCursorChatTools.MaxRelations));
        this._maxResultCharacters = 2_000;

        var knowledge = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Cart"));
        var symbols = await this.CallAsync(ProCursorChatTools.GetSymbolInfo, ("symbol", "Cart"));
        this._maxResultCharacters = 100;
        var tooSmall = await this.CallAsync(ProCursorChatTools.AskKnowledge, ("question", "Cart"));

        Assert.InRange(knowledge.Result.Length, 1_900, 2_000);
        using var matches = JsonDocument.Parse(knowledge.Result);
        Assert.Equal([true, false], matches.RootElement.GetProperty("matches").EnumerateArray().Select(match => match.TryGetProperty("excerptCut", out _)));
        Assert.InRange(symbols.Result.Length, 1_800, 2_000);
        using var symbol = JsonDocument.Parse(symbols.Result);
        var entry = symbol.RootElement.GetProperty("symbols")[0];
        Assert.True(entry.GetProperty("signatureCut").GetBoolean());
        Assert.True(entry.GetProperty("relationsCut").GetBoolean());
        Assert.InRange(entry.GetProperty("relations").GetArrayLength(), 1, ProCursorChatTools.MaxRelations - 1);
        Assert.Equal(ChatToolOutcome.Failed, tooSmall.Outcome);
        Assert.StartsWith("CHAT_MAX_TOOL_RESULT_CHARACTERS is 100", tooSmall.Result);
    }

    private void GivenSymbol(ChatProCursorSourceCandidate source, ProCursorSymbolInsightDto insight) =>
        this._proCursor.GetSymbolInsightAsync(Arg.Is<ProCursorSymbolQueryRequest>(request => request.SourceId == source.SourceId), Arg.Any<CancellationToken>())
            .Returns(insight);

    private static ProCursorSymbolInsightDto Insight(string signature, int relations) =>
        new(
            "complete",
            Guid.NewGuid(),
            false,
            true,
            new ProCursorSymbolMatchDto("Shop.Cart", "Cart", "class", "csharp", signature, new ProCursorSourceLocationDto("src/Cart.cs", 1, 9)),
            [.. Enumerable.Range(1, relations).Select(line => new ProCursorSymbolRelationDto("call", $"Caller{line}", "Cart", "src/Checkout.cs", line, line))],
            "fresh");

    private static ProCursorKnowledgeAnswerMatchDto Match(Guid source, string excerpt) =>
        new(source, ProCursorSourceKind.AdoWiki, Guid.NewGuid(), "main", Commit, "refunds.md", "Refunds", excerpt, "semantic", 0.9, "fresh");

    private void GivenProCursorSources(IReadOnlyList<ChatProCursorSourceCandidate> sources) =>
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns(sources);

    private void GivenFile(string path, string content) =>
        this._files.ReadAsync(path, Arg.Any<CancellationToken>()).Returns(new ChatRepositoryFile(content.Length, content, false));

    private async Task<ChatToolAnswer> CallAsync(string tool, params (string Name, object? Value)[] arguments) =>
        await this.CallAsync(await this.OpenAsync(null), tool, arguments);

    private async Task<ChatToolAnswer> CallAsync(ChatToolSet tools, string tool, params (string Name, object? Value)[] arguments)
    {
        var json = arguments.Where(entry => entry.Value is not null)
            .ToDictionary(entry => entry.Name, entry => (object?)JsonSerializer.SerializeToElement(entry.Value));
        return await new ChatToolExecutor(tools.Tools, this._maxResultCharacters, Guid.NewGuid(), NullLogger.Instance)
            .RunAsync(new FunctionCallContent("c1", tool, json), CancellationToken.None);
    }

    private Task<ChatToolSet> OpenAsync(ChatPullRequest? pullRequest, DateTimeOffset? endsAt = null) =>
        new ChatToolProvider(
                new ChatReadScopeReader(this._settings, this._index, Substitute.For<IChatConversationStore>()),
                this._pullRequests,
                this._repositories,
                this._proCursor,
                new DefinitionsFake().Catalog(),
                Microsoft.Extensions.Options.Options.Create(new ChatTurnOptions { MaxToolResultCharacters = this._maxResultCharacters }))
            .OpenAsync(new ChatToolContext(Client(ChatPolicy.Allowed), Guid.NewGuid(), ClientRole.ClientUser, pullRequest, endsAt));

    private static PullRequestIndexSource Source(Guid connectionId, string id, string path) =>
        new(Guid.NewGuid(), ClientId, connectionId, ScmProvider.Forgejo, Host, "acme", "acme", id, "acme", path, path, "acme", path, null, Now, Now, null);
}
