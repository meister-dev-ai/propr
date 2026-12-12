// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>An SCM scope in the chat scope of a client, with the repositories that the chat reaches in it.</summary>
/// <param name="Scope">The enabled SCM scope.</param>
/// <param name="Repositories">The repositories that the chat reaches in the scope.</param>
public sealed record ChatResolvedScope(ChatScopeCandidate Scope, IReadOnlyList<ChatRepository> Repositories);

/// <summary>
///     Applies a stored chat scope to the enabled SCM scopes and ProCursor sources of a client. A scope or source that an
///     administrator disabled or deleted leaves the chat scope, because the candidates hold the enabled ones only.
/// </summary>
public static class ChatScopeResolution
{
    /// <summary>Returns the enabled SCM scopes in the chat scope, each with the repositories that the chat reaches in it.</summary>
    /// <param name="selection">The chat scope.</param>
    /// <param name="candidates">The enabled SCM scopes of the client's active connections.</param>
    public static IReadOnlyList<ChatResolvedScope> ResolveScopes(ChatScopeSelection selection, IReadOnlyList<ChatScopeCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(candidates);
        if (selection.ScmScopeMode == ChatScmScopeMode.All)
        {
            return [.. candidates.Select(candidate => new ChatResolvedScope(candidate, candidate.Repositories))];
        }

        var byId = candidates.ToDictionary(candidate => candidate.ScopeId);
        var resolved = new List<ChatResolvedScope>();
        foreach (var entry in selection.ScmScopes)
        {
            if (!byId.TryGetValue(entry.ScopeId, out var candidate))
            {
                continue;
            }

            // A listed repository that the index no longer lists under the scope is not reached.
            var repositories = entry.Repositories.Count == 0
                ? candidate.Repositories
                : [.. candidate.Repositories.Where(repository => entry.Repositories.Any(listed => SameRepository(listed, repository)))];
            resolved.Add(new ChatResolvedScope(candidate, repositories));
        }

        return resolved;
    }

    /// <summary>Returns the enabled ProCursor sources in the chat scope.</summary>
    /// <param name="selection">The chat scope.</param>
    /// <param name="sources">The enabled ProCursor sources of the client.</param>
    public static IReadOnlyList<ChatProCursorSourceCandidate> ResolveSources(
        ChatScopeSelection selection,
        IReadOnlyList<ChatProCursorSourceCandidate> sources)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(sources);
        return selection.ProCursorSourceMode switch
        {
            ChatProCursorSourceMode.All => sources,
            ChatProCursorSourceMode.Selected => [.. sources.Where(source => selection.ProCursorSourceIds.Contains(source.SourceId))],
            _ => [],
        };
    }

    /// <summary>Returns the numbers of SCM scopes, distinct repositories and ProCursor sources in the chat scope.</summary>
    /// <param name="scopes">The resolved SCM scopes.</param>
    /// <param name="sources">The resolved ProCursor sources.</param>
    public static ChatScopeSummary Summarize(IReadOnlyList<ChatResolvedScope> scopes, IReadOnlyList<ChatProCursorSourceCandidate> sources)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(sources);

        // An organization scope and a repository scope can cover the same repository, which counts once.
        var repositories = scopes
            .SelectMany(scope => scope.Repositories.Select(repository => (
                scope.Scope.ConnectionId,
                repository.ProviderScopePath,
                repository.ProviderProjectKey,
                repository.RepositoryId)))
            .Distinct()
            .Count();
        return new ChatScopeSummary(scopes.Count, repositories, sources.Count);
    }

    /// <summary>Whether a resolved SCM scope on the connection reaches the repository.</summary>
    /// <param name="scopes">The resolved SCM scopes.</param>
    /// <param name="connectionId">The SCM connection of the repository.</param>
    /// <param name="repository">The repository, with the coordinates that the pull request index records.</param>
    public static bool Reaches(IReadOnlyList<ChatResolvedScope> scopes, Guid connectionId, ChatRepository repository)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(repository);
        return scopes.Any(scope =>
            scope.Scope.ConnectionId == connectionId && scope.Repositories.Any(reached => SameRepository(reached, repository)));
    }

    /// <summary>Whether two entries name the same repository of a scope.</summary>
    /// <param name="left">The first repository.</param>
    /// <param name="right">The second repository.</param>
    public static bool SameRepository(ChatRepository left, ChatRepository right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return string.Equals(left.ProviderScopePath, right.ProviderScopePath, StringComparison.Ordinal)
               && string.Equals(left.ProviderProjectKey, right.ProviderProjectKey, StringComparison.Ordinal)
               && string.Equals(left.RepositoryId, right.RepositoryId, StringComparison.Ordinal);
    }
}
