// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The tools that read pull requests: what the chat scope lets through, the filter of the list, the fields of a pull
///     request, the bound of a result and the answers to names that the scope does not contain.
/// </summary>
public sealed partial class PullRequestChatToolsTests
{
    private const string Host = "https://git.example.test";
    private const string OtherHost = "https://git2.example.test";

    // A property, because the fields of the other file of this class use it and the order of the two files is not defined.
    private static DateTimeOffset Now => DateTimeOffset.Parse("2026-12-10T08:00:00Z");

    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IPullRequestIndexStore _index = Substitute.For<IPullRequestIndexStore>();
    private readonly IChatConversationStore _conversations = Substitute.For<IChatConversationStore>();
    private readonly IChatPullRequestReader _reader = Substitute.For<IChatPullRequestReader>();
    private readonly List<PullRequestHubQuery> _queries = [];
    private readonly List<ChatScopeCandidate> _candidates = [];
    private readonly List<PullRequestIndexSource> _sources = [];
    private int _maxResultCharacters = 16_000;
    private ClientRole _role = ClientRole.ClientUser;
    private int _rows;
    private string _repositoryOfTheLastRow = "17";

    public PullRequestChatToolsTests()
    {
        this._settings.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new ChatStoredSettings([], ChatScopeSelection.Default, null, null));
        this._settings.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => this._candidates);
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._index.ListSourcesAsync(Arg.Is<IReadOnlyCollection<Guid>>(clients => clients.Single() == ClientId), Arg.Any<CancellationToken>())
            .Returns(_ => this._sources);
        this._reader.ListAsync(Arg.Any<ChatToolContext>(), Arg.Do<PullRequestHubQuery>(this._queries.Add), Arg.Any<CancellationToken>())
            .Returns(_ => ListOf(this._rows));
    }

    // The list runs with the sources of the scope only. A source of a repository that left the scope, and a source on a
    // connection whose scope is disabled, stay out.
    [Fact]
    public async Task TheListReadsOnlyTheSourcesOfTheChatScope()
    {
        var shop = this.GivenRepository("17", "acme/shop");
        var web = this.GivenRepository("18", "acme/web");
        this.GivenSourceOutsideTheScope("19", "acme/secret");
        this._rows = 2;

        var answer = await this.CallAsync(PullRequestChatTools.ListPullRequests);

        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        var query = Assert.Single(this._queries);
        Assert.Equal(new[] { shop.Id, web.Id }.Order(), query.SourceIds!.Order());
        Assert.Equal([CodeReviewState.Open, CodeReviewState.Draft], query.States!);
        Assert.Equal((ClientId, 25), (query.ClientId, query.Limit));
        Assert.Equal("2 of 2 pull requests in the chat scope", answer.Summary);
        Assert.Equal(["git.example.test/17"], answer.Repositories);
        var first = JsonDocument.Parse(answer.Result).RootElement.GetProperty("items")[0];
        Assert.Equal(
            ("acme/shop", 1, "Change 1", "open", "Alice (alice)"), (
                first.GetProperty("repository").GetString(),
                first.GetProperty("number").GetInt32(),
                first.GetProperty("title").GetString(),
                first.GetProperty("state").GetString(),
                first.GetProperty("author").GetString()));
    }

    [Fact]
    public async Task TheListPassesItsFilterOn()
    {
        var shop = this.GivenRepository("17", "acme/shop");
        this.GivenRepository("18", "acme/web");

        var answer = await this.CallAsync(
            PullRequestChatTools.ListPullRequests,
            ("state", "merged"), ("repository", " ACME/Shop "), ("author", "bob"), ("search", "checkout"), ("limit", 500));

        var query = Assert.Single(this._queries);
        Assert.Equal([shop.Id], query.SourceIds!);
        Assert.Equal([CodeReviewState.Merged], query.States!);
        Assert.Equal(("bob", "checkout", PullRequestChatTools.MaxListedPullRequests), (Assert.Single(query.Authors!), query.Search, query.Limit));
        Assert.Equal("0 of 0 pull requests in acme/shop", answer.Summary);
    }

    [Theory]
    [InlineData("all", null)]
    [InlineData("draft", CodeReviewState.Draft)]
    [InlineData("closed", CodeReviewState.Closed)]
    public async Task TheListKnowsEachState(string state, CodeReviewState? expected)
    {
        this.GivenRepository("17", "acme/shop");

        await this.CallAsync(PullRequestChatTools.ListPullRequests, ("state", state));

        Assert.Equal(expected is null ? null : [expected.Value], Assert.Single(this._queries).States);
    }

    [Fact]
    public async Task AnUnknownStateNamesTheKnownOnes()
    {
        this.GivenRepository("17", "acme/shop");

        var answer = await this.CallAsync(PullRequestChatTools.ListPullRequests, ("state", "stale"));

        Assert.Equal((ChatToolOutcome.Failed, "The state stale does not exist. Use open, draft, merged, closed or all."), (answer.Outcome, answer.Result));
        Assert.Empty(this._queries);
    }

    // The result stays valid JSON, states how many rows it holds, and the repositories of dropped rows do not count as read.
    [Fact]
    public async Task AListThatExceedsTheLimitHoldsFewerRows()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenRepository("18", "acme/web");
        this._rows = 50;
        this._repositoryOfTheLastRow = "18";
        this._maxResultCharacters = 2_000;

        var answer = await this.CallAsync(PullRequestChatTools.ListPullRequests, ("limit", 50));

        Assert.InRange(answer.Result.Length, 1_000, 2_000);
        var result = JsonDocument.Parse(answer.Result).RootElement;
        var returned = result.GetProperty("returned").GetInt32();
        Assert.InRange(returned, 1, 49);
        Assert.Equal((returned, 50), (result.GetProperty("items").GetArrayLength(), result.GetProperty("total").GetInt32()));
        Assert.Equal($"{returned} of 50 pull requests in the chat scope", answer.Summary);
        Assert.Equal(["git.example.test/17"], answer.Repositories);
        Assert.Equal(returned, result.GetProperty("nextOffset").GetInt32());
    }

    [Fact]
    public async Task AFurtherCallReadsThePullRequestsAfterTheFormerOnes()
    {
        this.GivenRepository("17", "acme/shop");
        this._rows = 2;

        var last = await this.CallAsync(PullRequestChatTools.ListPullRequests, ("offset", 2));
        this._rows = 0;
        var beyond = await this.CallAsync(PullRequestChatTools.ListPullRequests, ("offset", 50));

        Assert.Equal([2, 50], this._queries.Select(query => query.Offset));
        Assert.False(JsonDocument.Parse(last.Result).RootElement.TryGetProperty("nextOffset", out _));
        Assert.Equal((ChatToolOutcome.Ok, "The list holds no pull request after the first 50."), (beyond.Outcome, beyond.Result));
    }

    // A document that is cut in the middle is no JSON, so the model gets the reason in its place.
    [Theory]
    [InlineData(PullRequestChatTools.ListPullRequests)]
    [InlineData(PullRequestChatTools.GetPullRequest)]
    public async Task ALimitBelowTheShortestResultFailsWithTheNameOfTheSetting(string tool)
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 1, live: Live("Title", "Description"));
        this._rows = 3;
        this._maxResultCharacters = 190;

        var answer = tool == PullRequestChatTools.GetPullRequest
            ? await this.CallAsync(tool, ("repository", "acme/shop"), ("number", 1))
            : await this.CallAsync(tool);

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains(ChatTurnOptions.MaxToolResultCharactersSetting, answer.Result, StringComparison.Ordinal);
    }

    // A pull request lists at most 50 linked items, and a small limit of the result leaves out more of them.
    [Theory]
    [InlineData(16_000, 10)]
    [InlineData(3_000, 11)]
    public async Task APullRequestWithManyLinkedItemsStatesHowManyItLeavesOut(int maxResultCharacters, int leastOmitted)
    {
        this._maxResultCharacters = maxResultCharacters;
        this.GivenRepository("17", "acme/shop");
        var items = Enumerable.Range(1, 60).Select(number => new PullRequestViewLinkedItem($"SHOP-{number}", "issue", "Checkout", "open", null));
        this.GivenPullRequest("17", "acme/shop", 1, live: Live("Title", "Description") with { LinkedItems = [.. items] });

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 1));

        Assert.True(answer.Result.Length <= maxResultCharacters);
        var result = JsonDocument.Parse(answer.Result).RootElement;
        var omitted = result.GetProperty("omittedLinkedItems").GetInt32();
        Assert.Equal(60, omitted + result.GetProperty("linkedItems").GetArrayLength());
        Assert.True(omitted >= leastOmitted);
    }

    // The path of a repository can be the name that another one gets for its host.
    [Fact]
    public async Task EachRepositoryHasAPathOfItsOwnWhenThePathsOverlap()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenRepository("90", "acme/shop", OtherHost);
        this.GivenRepository("33", "git.example.test/acme/shop", OtherHost);

        var ambiguous = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 4));
        var paths = ambiguous.Result.Split("paths: ")[1].TrimEnd('.').Split(", ");
        this.GivenPullRequest("17", "acme/shop", 4);
        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", paths[0]), ("number", 4));

        Assert.Equal(2, paths.Distinct().Count());
        Assert.Equal((ChatToolOutcome.Ok, "git.example.test/17"), (answer.Outcome, Assert.Single(answer.Repositories)));
    }

    // A repository outside the scope and one that does not exist get the same answer, and neither leads to a read.
    [Theory]
    [InlineData(PullRequestChatTools.ListPullRequests, "acme/secret")]
    [InlineData(PullRequestChatTools.ListPullRequests, "acme/nothing")]
    [InlineData(PullRequestChatTools.GetPullRequest, "acme/secret")]
    [InlineData(PullRequestChatTools.GetPullRequest, "acme/nothing")]
    [InlineData(PullRequestChatTools.GetConversation, "acme/secret")]
    [InlineData(PullRequestChatTools.ListFiles, "acme/secret")]
    [InlineData(PullRequestChatTools.GetFileDiff, "acme/secret")]
    [InlineData(PullRequestChatTools.GetReviews, "acme/secret")]
    [InlineData(PullRequestChatTools.GetReviewFindings, "acme/secret")]
    public async Task ARepositoryOutsideTheScopeIsRefusedLikeAMissingOne(string tool, string repository)
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenSourceOutsideTheScope("19", "acme/secret");
        this.GivenPullRequest("19", "acme/secret", 1);

        (string, object?)[] arguments = tool switch
        {
            PullRequestChatTools.ListPullRequests => [("repository", repository)],
            PullRequestChatTools.GetFileDiff => [("repository", repository), ("number", 1), ("path", "src/cart.ts")],
            _ => [("repository", repository), ("number", 1)],
        };
        var answer = await this.CallAsync(tool, arguments);

        Assert.Equal(
            (ChatToolOutcome.Refused, $"The repository {repository} is not in the chat scope of Acme, or it does not exist."), (answer.Outcome, answer.Result));
        Assert.Empty(this._reader.ReceivedCalls());
    }

    // Two hosts hold a repository with the same path. The list names them apart, the plain path asks the model to choose,
    // and the longer path reads from the host that it names.
    [Fact]
    public async Task RepositoriesWithTheSamePathCarryTheirHost()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenRepository("90", "acme/shop", OtherHost);
        this.GivenPullRequest("90", "acme/shop", 4, OtherHost);
        this._rows = 1;

        var list = await this.CallAsync(PullRequestChatTools.ListPullRequests);
        var ambiguous = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 4));
        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "git2.example.test/acme/shop"), ("number", 4));

        Assert.Equal(
            (ChatToolOutcome.Failed,
                "The path acme/shop names 2 repositories. Use one of these paths: git.example.test/acme/shop, git2.example.test/acme/shop."),
            (ambiguous.Outcome, ambiguous.Result));
        Assert.Equal("git.example.test/acme/shop", JsonDocument.Parse(list.Result).RootElement.GetProperty("items")[0].GetProperty("repository").GetString());
        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        Assert.Equal("git2.example.test/acme/shop", JsonDocument.Parse(answer.Result).RootElement.GetProperty("repository").GetString());
        await this._reader.Received(1)
            .GetOverviewAsync(
                Arg.Any<ChatToolContext>(), Arg.Is<PullRequestIdentity>(identity => identity.HostBaseUrl == OtherHost), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APullRequestCarriesTheLiveDescriptionAndTheStoredBuildStatusAndVotes()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 1, live: Live("The new title", "Adds the checkout."));

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "Pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        Assert.Equal(["git.example.test/17"], answer.Repositories);
        var result = JsonDocument.Parse(answer.Result).RootElement;
        Assert.Equal(
            ("The new title", "Adds the checkout.", "succeeded", "approved", "head-live", "SHOP-1"), (
                result.GetProperty("title").GetString(),
                result.GetProperty("description").GetString(),
                result.GetProperty("buildStatus").GetString(),
                result.GetProperty("votes").GetString(),
                result.GetProperty("headCommit").GetString(),
                result.GetProperty("linkedItems")[0].GetProperty("key").GetString()));
        Assert.False(result.TryGetProperty("liveReadFailure", out _));
        Assert.False(result.TryGetProperty("descriptionCut", out _));
    }

    // The list still holds the time at which the pull request was closed before someone opened it again.
    [Fact]
    public async Task AnOpenPullRequestHasNoClosingTime()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 2, live: Live("Title", "Description") with { State = CodeReviewState.Closed }, closedAt: Now);

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 2));
        Assert.Equal(Now, JsonDocument.Parse(answer.Result).RootElement.GetProperty("closedAt").GetDateTimeOffset());

        this.GivenPullRequest("17", "acme/shop", 1, live: Live("Title", "Description"), closedAt: Now);
        answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 1));
        Assert.False(JsonDocument.Parse(answer.Result).RootElement.TryGetProperty("closedAt", out _));
    }

    [Fact]
    public async Task AFailedLiveReadNamesItsReasonAndKeepsTheValuesOfTheList()
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 1, failure: PullRequestViewLiveFailure.Throttled);

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 1));

        var result = JsonDocument.Parse(answer.Result).RootElement;
        Assert.Equal(ChatToolOutcome.Ok, answer.Outcome);
        Assert.Equal("The stored title", result.GetProperty("title").GetString());
        Assert.Contains("limits the number of requests", result.GetProperty("liveReadFailure").GetString(), StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("description", out _));
    }

    [Theory]
    [InlineData(16_000, PullRequestChatTools.MaxDescriptionCharacters)]
    [InlineData(2_000, 1_999)]
    public async Task ALongDescriptionIsCut(int maxResultCharacters, int mostCharacters)
    {
        this._maxResultCharacters = maxResultCharacters;
        this.GivenRepository("17", "acme/shop");
        this.GivenPullRequest("17", "acme/shop", 1, live: Live("Title", string.Concat(Enumerable.Repeat("line \"quoted\"\n", 1_000))));

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", 1));

        Assert.True(answer.Result.Length <= maxResultCharacters);
        var result = JsonDocument.Parse(answer.Result).RootElement;
        Assert.InRange(result.GetProperty("description").GetString()!.Length, 500, mostCharacters);
        Assert.True(result.GetProperty("descriptionCut").GetBoolean());
    }

    [Theory]
    [InlineData(99)]
    [InlineData(0)]
    public async Task APullRequestThatTheListDoesNotHoldIsRefused(int number)
    {
        this.GivenRepository("17", "acme/shop");

        var answer = await this.CallAsync(PullRequestChatTools.GetPullRequest, ("repository", "acme/shop"), ("number", number));

        Assert.Equal(
            (ChatToolOutcome.Refused, $"The pull request list of Acme holds no pull request #{number} in acme/shop."), (answer.Outcome, answer.Result));
        await this._reader.DidNotReceiveWithAnyArgs().GetOverviewAsync(default!, default!, default);
    }

    [Fact]
    public async Task AFailureOfTheListReadsAsAFailedCall()
    {
        this.GivenRepository("17", "acme/shop");
        this._reader.ListAsync(Arg.Any<ChatToolContext>(), Arg.Any<PullRequestHubQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PullRequestHubList>(new ArgumentException("host=db.internal.example")));

        var answer = await this.CallAsync(PullRequestChatTools.ListPullRequests);

        Assert.Equal((ChatToolOutcome.Failed, "The tool list_pull_requests could not read the data."), (answer.Outcome, answer.Result));
    }

    [Theory]
    [InlineData("17", "acme/shop")]
    [InlineData("19", null)]
    public async Task TheToolSetNamesTheRepositoryOfAPullRequestChatWithinTheScope(string repositoryId, string? expected)
    {
        this.GivenRepository("17", "acme/shop");
        this.GivenSourceOutsideTheScope("19", "acme/secret");

        var tools = await this.OpenAsync(new ChatPullRequest(ScmProvider.Forgejo, Host, repositoryId, 1));

        Assert.Equal((1, expected), (tools.RepositoryCount, tools.PullRequestRepository));
        Assert.Equal(
            [
                PullRequestChatTools.ListPullRequests, PullRequestChatTools.GetPullRequest, PullRequestChatTools.GetConversation,
                PullRequestChatTools.ListFiles, PullRequestChatTools.GetFileDiff, PullRequestChatTools.GetReviews, PullRequestChatTools.GetReviewFindings,
                RepositoryChatTools.GetFileTree,
                RepositoryChatTools.GetFileContent, RepositoryChatTools.SearchCode, RepositoryChatTools.SearchPaths,
                PullRequestChatTools.DraftComment, PullRequestChatTools.DraftReply, PullRequestChatTools.DraftStatus,
            ],
            tools.Tools.Select(tool => tool.Name));
    }

    private async Task<ChatToolAnswer> CallAsync(string tool, params (string Name, object? Value)[] arguments) =>
        await CallAsync(await this.StartRunAsync(), tool, arguments);

    private static Task<ChatToolAnswer> CallAsync(ChatToolExecutor run, string tool, params (string Name, object? Value)[] arguments) =>
        run.RunAsync(
            new FunctionCallContent("c1", tool, arguments.ToDictionary(entry => entry.Name, entry => (object?)JsonSerializer.SerializeToElement(entry.Value))),
            CancellationToken.None);

    // The tools of one run of a turn.
    private async Task<ChatToolExecutor> StartRunAsync() =>
        new((await this.OpenAsync(null)).Tools, this._maxResultCharacters, Guid.NewGuid(), NullLogger.Instance);

    private Task<ChatToolSet> OpenAsync(ChatPullRequest? pullRequest, bool aiTasks = true, ChatSetup? setup = null) =>
        new ChatToolProvider(
                new ChatReadScopeReader(this._settings, this._index, this._conversations),
                this._reader,
                Substitute.For<IChatRepositoryReader>(),
                Substitute.For<IProCursorGateway>(),
                new DefinitionsFake().Catalog(aiTasks),
                Microsoft.Extensions.Options.Options.Create(new ChatTurnOptions { MaxToolResultCharacters = this._maxResultCharacters }))
            .OpenAsync(new ChatToolContext(Client(ChatPolicy.Allowed), Guid.NewGuid(), this._role, pullRequest, Setup: setup));

    private PullRequestIndexSource GivenRepository(string id, string path, string host = Host, ScmProvider provider = ScmProvider.Forgejo)
    {
        var candidate = Scope("organization", new ChatRepository("acme", "acme", id, path)) with { Provider = provider };
        this._candidates.Add(candidate);
        var source = Source(candidate.ConnectionId, id, path, host) with { Provider = provider };
        this._sources.Add(source);
        return source;
    }

    private void GivenSourceOutsideTheScope(string id, string path) => this._sources.Add(Source(Guid.NewGuid(), id, path, Host));

    private static PullRequestIndexSource Source(Guid connectionId, string id, string path, string host) =>
        new(Guid.NewGuid(), ClientId, connectionId, ScmProvider.Forgejo, host, "acme", "acme", id, "acme", path, path, "acme", path, null, Now, Now, null);

    private PullRequestHubList ListOf(int count) =>
        new(
            [
                .. Enumerable.Range(1, count).Select(number => new PullRequestHubItem(
                    $"key-{number}",
                    ScmProvider.Forgejo,
                    Host,
                    "acme",
                    "acme/shop",
                    "shop",
                    new PullRequestIndexItem(
                        number, $"{number}", $"Change {number}", CodeReviewState.Open, new PullRequestIndexPerson("alice", "Alice"), Now, Now, null, "feature",
                        "main",
                        "head", null, null, null),
                    PullRequestBuildStatus.Succeeded,
                    [],
                    PullRequestVoteSummary.Approved,
                    [new PullRequestHubClient(ClientId, "Acme", ClientRole.ClientUser, "acme", "acme", number == count ? this._repositoryOfTheLastRow : "17")],
                    null)),
            ],
            count,
            [new PullRequestHubClientStatus(ClientId, "Acme", 1, Now, false, [], 0)],
            new PullRequestHubFacets([], [], []));

    private void GivenPullRequest(
        string repositoryId,
        string path,
        int number,
        string host = Host,
        PullRequestViewLiveOverview? live = null,
        PullRequestViewLiveFailure? failure = null,
        DateTimeOffset? closedAt = null)
    {
        var source = this._sources.Single(candidate => candidate.RepositoryId == repositoryId);
        var identity = new PullRequestIdentity(source.Provider, host, repositoryId, number);
        var connection = source.ConnectionId;
        this._conversations.FindIndexedPullRequestsAsync(
                ClientId,
                Arg.Is<PullRequestIdentity>(wanted => wanted.RepositoryId == repositoryId && wanted.HostBaseUrl == host && wanted.Number == number),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new ChatIndexedPullRequest(
                    connection, new ChatRepository("acme", "acme", repositoryId, path), new ChatPullRequest(identity.Provider, host, repositoryId, number)),
            ]);
        var stored = new PullRequestViewOverview(
            identity,
            new PullRequestViewCoordinates(ClientId, "Acme", "acme", "acme", repositoryId),
            PullRequestViewSource.Index,
            "acme",
            path,
            path,
            "The stored title",
            CodeReviewState.Open,
            new PullRequestIndexPerson("alice", "Alice"),
            Now,
            Now,
            closedAt,
            "feature",
            "main",
            "head",
            null,
            PullRequestBuildStatus.Succeeded,
            [new PullRequestIndexReviewer(new PullRequestIndexPerson("bob", "Bob"), PullRequestVote.Approved, false)],
            PullRequestVoteSummary.Approved,
            null,
            [],
            false,
            null,
            null,
            new PullRequestReviewActivity(false, false));
        this._reader.GetOverviewAsync(
                Arg.Any<ChatToolContext>(), Arg.Is<PullRequestIdentity>(wanted => wanted.RepositoryId == repositoryId), Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestViewOverviewContent(
                    stored, live, live is null ? PullRequestViewContentSource.Retained : PullRequestViewContentSource.Live, Now, failure));
    }

    private static PullRequestViewLiveOverview Live(string title, string description) =>
        new(
            title,
            description,
            CodeReviewState.Open,
            new PullRequestIndexPerson("alice", "Alice"),
            "feature",
            "main",
            null,
            new PullRequestViewRevision("head-live", "base"),
            [new PullRequestViewLinkedItem("SHOP-1", "issue", "Checkout", "open", null)]);
}
