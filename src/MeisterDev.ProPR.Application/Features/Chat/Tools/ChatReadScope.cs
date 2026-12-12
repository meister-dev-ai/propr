// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>A repository that the chat reaches, with the path under which the tools name it.</summary>
/// <param name="Path">
///     The path that the model and the user see, such as <c>acme/shop</c>. When two repositories of the scope share this
///     path, the path starts with the address of the host or of the scope, such as <c>git.example.com/acme/shop</c>.
/// </param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="DisplayPath">The path of the repository in the pull request list.</param>
/// <param name="SourceIds">The sources of the pull request list that list the repository within the scope.</param>
/// <param name="Source">The first of these sources, with the coordinates for a read of the repository.</param>
/// <param name="Coordinates">The repository as each of these sources names it.</param>
public sealed record ChatScopeRepository(
    string Path,
    ScmProvider Provider,
    string HostBaseUrl,
    string RepositoryId,
    string DisplayPath,
    IReadOnlyList<Guid> SourceIds,
    PullRequestIndexSource Source,
    IReadOnlyList<ChatRepository> Coordinates)
{
    /// <summary>The identity of the repository under which a tool result names it, see <see cref="KeyOf" />.</summary>
    public string Key => KeyOf(this.HostBaseUrl, this.RepositoryId);

    /// <summary>
    ///     Returns the host and the provider identifier of a repository, such as <c>git.example.com/17</c>. Two hosts can use
    ///     the same identifier for different repositories.
    /// </summary>
    /// <param name="hostBaseUrl">The base address of the host.</param>
    /// <param name="repositoryId">The provider identifier of the repository.</param>
    public static string KeyOf(string hostBaseUrl, string repositoryId)
    {
        ArgumentNullException.ThrowIfNull(hostBaseUrl);
        ArgumentNullException.ThrowIfNull(repositoryId);
        return $"{ChatReadScope.WithoutScheme(hostBaseUrl)}/{repositoryId}".ToLowerInvariant();
    }
}

/// <summary>
///     The repositories and pull requests that the read tools of one run reach. Every tool asks the scope before it reads
///     anything, so a name that the model invents or takes from a text never leads to a read outside the scope.
/// </summary>
/// <remarks>
///     A repository belongs to the scope when a source of the pull request list lists it under an SCM scope that is enabled
///     and that the chat scope of the client contains. The provider and the host of a read come from the source and never
///     from the model. A repository outside the scope gets the same answer as a repository that does not exist, so the
///     model cannot learn which repositories exist outside the scope.
/// </remarks>
public sealed class ChatReadScope
{
    private readonly Guid _clientId;
    private readonly IChatConversationStore _conversations;
    private readonly IReadOnlyList<ChatResolvedScope> _scopes;

    /// <summary>Creates the scope of a run.</summary>
    /// <param name="client">The client.</param>
    /// <param name="scopes">The enabled SCM scopes in the chat scope of the client.</param>
    /// <param name="sources">The sources of the pull request list of the client.</param>
    /// <param name="conversations">The lookup of pull requests in the pull request list.</param>
    /// <param name="proCursorSources">The enabled ProCursor sources in the chat scope of the client.</param>
    public ChatReadScope(
        ChatClientContext client,
        IReadOnlyList<ChatResolvedScope> scopes,
        IReadOnlyList<PullRequestIndexSource> sources,
        IChatConversationStore conversations,
        IReadOnlyList<ChatProCursorSourceCandidate>? proCursorSources = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(conversations);
        this._clientId = client.ClientId;
        this._scopes = scopes;
        this._conversations = conversations;
        this.ProCursorSources = proCursorSources ?? [];
        this.ClientName = client.ClientDisplayName;
        this.Repositories = Name(
        [
            .. sources
                .Where(source => ChatScopeResolution.Reaches(scopes, source.ConnectionId, RepositoryOf(source)))
                .GroupBy(IdentityOf)
                .Select(group => group.ToList()),
        ]);
        this.SourceIds = [.. this.Repositories.SelectMany(repository => repository.SourceIds)];
    }

    /// <summary>The name of the client.</summary>
    public string ClientName { get; }

    /// <summary>The repositories of the scope, ordered by path.</summary>
    public IReadOnlyList<ChatScopeRepository> Repositories { get; }

    /// <summary>The enabled ProCursor sources in the scope.</summary>
    public IReadOnlyList<ChatProCursorSourceCandidate> ProCursorSources { get; }

    /// <summary>The sources of the pull request list within the scope.</summary>
    public IReadOnlyCollection<Guid> SourceIds { get; }

    /// <summary>
    ///     Returns the repositories of the scope with the path, compared without case: none when the scope does not contain
    ///     the repository, and several when repositories on different hosts share the path of the pull request list.
    /// </summary>
    /// <param name="path">The path that the model names.</param>
    public IReadOnlyList<ChatScopeRepository> FindRepositories(string? path)
    {
        var wanted = path?.Trim().Trim('/');
        if (string.IsNullOrEmpty(wanted))
        {
            return [];
        }

        var exact = this.Repositories.Where(repository => Same(repository.Path, wanted)).ToList();
        return exact.Count > 0 ? exact : [.. this.Repositories.Where(repository => Same(repository.DisplayPath, wanted))];
    }

    /// <summary>Returns the paths of those of the repositories that the scope contains, in the order of the scope.</summary>
    /// <param name="repositories">The repositories, as the pull request list names them.</param>
    public IReadOnlyList<string> PathsOf(IReadOnlyList<ChatRepository> repositories)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        return repositories.Count == 0
            ? []
            :
            [
                .. this.Repositories
                    .Where(repository => repository.Coordinates.Any(listed =>
                        repositories.Any(wanted => ChatScopeResolution.SameRepository(wanted, listed))))
                    .Select(repository => repository.Path),
            ];
    }

    /// <summary>Returns the repository of the scope that a pull request belongs to, or null.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="hostBaseUrl">The base address of the host.</param>
    /// <param name="repositoryId">The provider identifier of the repository.</param>
    public ChatScopeRepository? FindRepository(ScmProvider provider, string hostBaseUrl, string repositoryId) =>
        this.Repositories.FirstOrDefault(repository =>
            repository.Provider == provider && Same(HostKey(repository.HostBaseUrl), HostKey(hostBaseUrl)) && Same(repository.RepositoryId, repositoryId));

    /// <summary>
    ///     Returns the identity of a pull request when the pull request list of the client lists it in the repository within
    ///     the scope, or null.
    /// </summary>
    /// <param name="repository">A repository of the scope.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestIdentity?> FindPullRequestAsync(ChatScopeRepository repository, int number, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (number <= 0)
        {
            return null;
        }

        var identity = new PullRequestIdentity(repository.Provider, repository.HostBaseUrl, repository.RepositoryId, number);
        var listed = await this._conversations.FindIndexedPullRequestsAsync(this._clientId, identity, ct).ConfigureAwait(false);
        var match = listed.FirstOrDefault(candidate => ChatScopeResolution.Reaches(this._scopes, candidate.ConnectionId, candidate.Repository))?.PullRequest;
        return match is null ? null : new PullRequestIdentity(match.Provider, match.HostBaseUrl, match.RepositoryId, match.Number);
    }

    // A repository whose name another repository of the scope also has gets the next longer form of its path: with the host
    // in front, with the scope in front, or with the identifier at the end. The longer name can in turn be the path of a
    // third repository, so the comparison starts again until every name is different.
    private static IReadOnlyList<ChatScopeRepository> Name(IReadOnlyList<List<PullRequestIndexSource>> repositories)
    {
        Func<PullRequestIndexSource, string>[] forms =
        [
            source => source.DisplayPath,
            source => $"{WithoutScheme(source.HostBaseUrl)}/{source.DisplayPath}",
            source => $"{WithoutScheme(source.ProviderScopePath)}/{source.DisplayPath}",
            source => $"{WithoutScheme(source.HostBaseUrl)}/{source.DisplayPath} ({source.RepositoryId})",
        ];
        var form = new int[repositories.Count];
        while (true)
        {
            var shared = Enumerable.Range(0, repositories.Count)
                .GroupBy(index => forms[form[index]](repositories[index][0]), StringComparer.OrdinalIgnoreCase)
                .Where(sameName => sameName.Count() > 1)
                .SelectMany(sameName => sameName)
                .Where(index => form[index] < forms.Length - 1)
                .ToList();
            if (shared.Count == 0)
            {
                break;
            }

            shared.ForEach(index => form[index]++);
        }

        var named = repositories.Select((sources, index) => new ChatScopeRepository(
            forms[form[index]](sources[0]),
            sources[0].Provider,
            sources[0].HostBaseUrl,
            sources[0].RepositoryId,
            sources[0].DisplayPath,
            [.. sources.Select(source => source.Id)],
            sources[0],
            [.. sources.Select(RepositoryOf)]));
        return [.. named.OrderBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)];
    }

    private static (ScmProvider Provider, string Host, string RepositoryId) IdentityOf(PullRequestIndexSource source) =>
        (source.Provider, HostKey(source.HostBaseUrl), source.RepositoryId.ToLowerInvariant());

    private static ChatRepository RepositoryOf(PullRequestIndexSource source) =>
        new(source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId, source.DisplayPath);

    private static string HostKey(string hostBaseUrl) => hostBaseUrl.Trim().TrimEnd('/').ToLowerInvariant();

    internal static string WithoutScheme(string address)
    {
        var start = address.IndexOf("://", StringComparison.Ordinal);
        return (start < 0 ? address : address[(start + 3)..]).Trim('/');
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads the scope of a run from the chat settings and the pull request list of the client.</summary>
/// <remarks>A run reads the scope once at its start, so a change of the chat settings applies from the next run.</remarks>
public sealed class ChatReadScopeReader(IChatSettingsStore settings, IPullRequestIndexStore index, IChatConversationStore conversations)
{
    /// <summary>Returns the scope of the client.</summary>
    /// <param name="client">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatReadScope> ReadAsync(ChatClientContext client, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var stored = await settings.GetSettingsAsync(client.ClientId, ct).ConfigureAwait(false);
        var scopes = ChatScopeResolution.ResolveScopes(
            stored.Scope,
            await settings.ListScopeCandidatesAsync(client.ClientId, ct).ConfigureAwait(false));
        var sources = scopes.Count == 0 ? [] : await index.ListSourcesAsync([client.ClientId], ct).ConfigureAwait(false);
        var proCursorSources = ChatScopeResolution.ResolveSources(
            stored.Scope,
            await settings.ListProCursorSourcesAsync(client.ClientId, ct).ConfigureAwait(false));
        return new ChatReadScope(client, scopes, sources, conversations, proCursorSources);
    }
}
