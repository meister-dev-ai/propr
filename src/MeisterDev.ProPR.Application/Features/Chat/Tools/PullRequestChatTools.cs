// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools of a run that read the pull requests of the chat scope and that prepare comments on them.</summary>
/// <remarks>
///     The results are JSON objects, and for the conversation and a diff a text in parts. A JSON result that would exceed the
///     limit of a tool result holds fewer rows or a shorter description.
/// </remarks>
public sealed partial class PullRequestChatTools(ChatReadScope scope, IChatPullRequestReader reader, ChatToolContext context, int maxResultCharacters)
{
    /// <summary>The name of the tool that lists pull requests.</summary>
    public const string ListPullRequests = "list_pull_requests";

    /// <summary>The name of the tool that reads one pull request.</summary>
    public const string GetPullRequest = "get_pull_request";

    /// <summary>The most pull requests that one call of <see cref="ListPullRequests" /> returns.</summary>
    public const int MaxListedPullRequests = 50;

    /// <summary>The most characters of the description of a pull request.</summary>
    public const int MaxDescriptionCharacters = 8_000;

    private const int DefaultListedPullRequests = 25;

    // The most reviewers and the most linked items of a pull request.
    private const int MaxListedDetails = 50;

    /// <summary>Returns the tools.</summary>
    public IReadOnlyList<ChatTool> Create() =>
    [
        new ChatTool(
            AIFunctionFactory.Create(
                this.ListAsync,
                DescribedAs(
                    ListPullRequests,
                    "Lists pull requests of the client from the pull request list of ProPR, newest change first. The result names the number of matches, the returned rows and the time of the last refresh of the list.")),
            arguments => Text(arguments, "repository") is { } repository ? $"Listing pull requests in {repository}" : "Listing pull requests"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.GetAsync,
                DescribedAs(
                    GetPullRequest,
                    "Reads one pull request: title, description, state, author, branches, head commit, build status, reviewers with votes, linked work items or issues, and the latest ProPR review.")),
            arguments => $"Reading {PullRequestIn(arguments)}"),
        .. this.CreateContentTools(),
    ];

    private Task<ChatToolAnswer> ListAsync(
        [Description("The state: open (open and draft pull requests), draft, merged, closed or all. The default is open.")] string? state = null,
        [Description("The path of a repository as the results name it, such as acme/shop. Without it, the tool lists every repository of the chat scope.")]
        string? repository = null,
        [Description("The login of the author.")]
        string? author = null,
        [Description("Text that the title, the repository path, the author or the source branch contains, or the number of a pull request.")]
        string? search = null,
        [Description("The most pull requests to return, from 1 to 50. The default is 25.")]
        int? limit = null,
        [Description("The number of pull requests to skip. Pass the nextOffset of a result to read the pull requests after it. The default is 0.")]
        int? offset = null,
        CancellationToken ct = default) =>
        GuardAsync(
            ListPullRequests,
            async () =>
            {
                if (!TryParseState(state, out var states))
                {
                    return ChatToolAnswer.Failed($"The state {state} does not exist. Use open, draft, merged, closed or all.");
                }

                var sources = scope.SourceIds;
                var target = "the chat scope";
                if (!string.IsNullOrWhiteSpace(repository))
                {
                    if (scope.Resolve(repository, out var refusal) is not { } resolved)
                    {
                        return refusal!;
                    }

                    sources = resolved.SourceIds;
                    target = resolved.Path;
                }

                var first = Math.Max(offset ?? 0, 0);
                var list = await reader.ListAsync(
                        context,
                        new PullRequestHubQuery(
                            context.Client.ClientId,
                            states,
                            null,
                            null,
                            null,
                            author is null ? null : [author],
                            null,
                            search,
                            Math.Clamp(limit ?? DefaultListedPullRequests, 1, MaxListedPullRequests),
                            SourceIds: sources,
                            Offset: first),
                        ct)
                    .ConfigureAwait(false);
                var rows = list.Items.Select(this.ToRow).ToList();
                var refreshedAt = list.Clients.FirstOrDefault(status => status.ClientId == context.Client.ClientId)?.RefreshedAt;
                if (rows.Count == 0 && first > 0)
                {
                    return ChatToolAnswer.Ok(
                        string.Create(CultureInfo.InvariantCulture, $"The list holds no pull request after the first {first}."),
                        $"No further pull requests in {target}");
                }

                var returned = MostThatFit(rows.Count, maxResultCharacters, Serialize);
                if (Serialize(returned).Length > maxResultCharacters || (returned == 0 && rows.Count > 0))
                {
                    return LimitTooSmall(maxResultCharacters);
                }

                return ChatToolAnswer.Ok(
                    Serialize(returned),
                    string.Create(CultureInfo.InvariantCulture, $"{returned} of {list.Total} pull requests in {target}"),
                    [.. list.Items.Take(returned).Select(item => ChatScopeRepository.KeyOf(item.HostBaseUrl, item.RepositoryId())).Distinct()]);

                string Serialize(int count) => JsonSerializer.Serialize(
                    new
                    {
                        client = scope.ClientName,
                        total = list.Total,
                        returned = count,
                        nextOffset = first + count < list.Total ? first + count : (int?)null,
                        listRefreshedAt = refreshedAt,
                        items = rows.Take(count),
                    },
                    ResultJson);
            });

    private Task<ChatToolAnswer> GetAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetPullRequest,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var content = await reader.GetOverviewAsync(context, identity, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                var description = content.Live?.Description ?? string.Empty;
                var listed = MostThatFit(MaxListedDetails, maxResultCharacters, count => Serialize(count, 0));
                if (Serialize(listed, 0).Length > maxResultCharacters)
                {
                    return LimitTooSmall(maxResultCharacters);
                }

                var length = MostThatFit(Math.Min(description.Length, MaxDescriptionCharacters), maxResultCharacters, kept => Serialize(listed, kept));
                return ChatToolAnswer.Ok(Serialize(listed, length), $"Pull request #{number} in {resolved.Path}", resolved.Key);

                string Serialize(int details, int kept) => JsonSerializer.Serialize(
                    ToDetail(content, resolved, details, Cut(description, kept), kept < description.Length), ResultJson);
            });

    // The number of entries that a list of the result leaves out, or null when it holds all of them.
    private static int? Omitted(int total, int listed) => total > listed ? total - listed : null;

    private object ToRow(PullRequestHubItem item)
    {
        var review = item.Clients.FirstOrDefault(client => client.ClientId == context.Client.ClientId)?.LatestReview;
        return new
        {
            repository = scope.FindRepository(item.Provider, item.HostBaseUrl, item.RepositoryId())?.Path ?? item.RepositoryPath,
            number = item.Item.Number,
            title = item.Item.Title,
            state = item.Item.State,
            author = Name(item.Item.Author),
            updatedAt = item.Item.UpdatedAt,
            buildStatus = item.BuildStatus,
            votes = item.Votes,
            proprReview = review?.Status,
        };
    }

    private static object ToDetail(PullRequestViewOverviewContent content, ChatScopeRepository repository, int listed, string description, bool cut)
    {
        var stored = content.Overview;
        var live = content.Live;
        return new
        {
            repository = repository.Path,
            number = stored.Identity.Number,
            title = live?.Title ?? stored.Title,
            state = live?.State ?? stored.State,
            author = Name(live?.Author ?? stored.Author),
            createdAt = stored.CreatedAt,
            updatedAt = stored.UpdatedAt,
            closedAt = live?.State is CodeReviewState.Open or CodeReviewState.Draft ? null : stored.ClosedAt,
            sourceBranch = live?.SourceBranch ?? stored.SourceBranch,
            targetBranch = live?.TargetBranch ?? stored.TargetBranch,
            headCommit = live?.Revision.HeadSha ?? stored.HeadSha,
            url = live?.WebUrl ?? stored.WebUrl,
            buildStatus = stored.BuildStatus,
            votes = stored.Votes,
            reviewers = stored.Reviewers.Take(listed)
                .Select(reviewer => new { name = reviewer.Person.DisplayName, vote = reviewer.Vote, required = reviewer.IsRequired }),
            omittedReviewers = Omitted(stored.Reviewers.Count, listed),
            linkedItems = live?.LinkedItems.Take(listed)
                .Select(item => new { key = item.Key, type = item.Type, title = item.Title, state = item.State }),
            omittedLinkedItems = Omitted(live?.LinkedItems.Count ?? 0, listed),
            proprReview = stored.LatestReview is { } review
                ? new { status = review.Status, submittedAt = review.SubmittedAt, headCommit = review.HeadSha }
                : null,
            readAt = content.ReadAt,
            liveReadFailure = content.LiveFailure is { } failure ? $"{Reason(failure, repository.Provider)} The values come from the pull request list." : null,
            description = live is null ? null : description,
            descriptionCut = cut ? true : (bool?)null,
        };
    }

    // The reason why ProPR could not read the provider. It holds no text of the provider.
    private static string Reason(PullRequestViewLiveFailure failure, ScmProvider provider) => failure switch
    {
        PullRequestViewLiveFailure.NotCovered => "No scope or configuration of the client covers the repository any more.",
        PullRequestViewLiveFailure.NoConnection => "The client has no active connection to the host.",
        PullRequestViewLiveFailure.NotFound => $"{provider} does not know the pull request any more.",
        PullRequestViewLiveFailure.Refused => $"{provider} refused the read with the connection of the client.",
        PullRequestViewLiveFailure.Throttled => $"{provider} limits the number of requests at the moment.",
        _ => $"The read from {provider} failed.",
    };

    private static bool TryParseState(string? state, out IReadOnlyCollection<CodeReviewState>? states)
    {
        (var known, states) = state?.Trim().ToLowerInvariant() switch
        {
            null or "" or "open" => (true, (IReadOnlyCollection<CodeReviewState>?)[CodeReviewState.Open, CodeReviewState.Draft]),
            "draft" => (true, [CodeReviewState.Draft]),
            "merged" => (true, [CodeReviewState.Merged]),
            "closed" => (true, [CodeReviewState.Closed]),
            "all" => (true, null),
            _ => (false, null),
        };
        return known;
    }

    private static string? Name(PullRequestIndexPerson? person) =>
        person is null ? null :
        string.Equals(person.DisplayName, person.Login, StringComparison.Ordinal) ? person.Login : $"{person.DisplayName} ({person.Login})";
}

internal static class ChatPullRequestItems
{
    /// <summary>The provider identifier of the repository of a listed pull request, which every copy of it shares.</summary>
    public static string RepositoryId(this PullRequestHubItem item) => item.Clients[0].RepositoryId;
}
