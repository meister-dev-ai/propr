// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The filters of the Pull Requests tab that a filter set holds. Null members do not filter.</summary>
/// <param name="ClientId">The client whose pull requests the list shows.</param>
/// <param name="Search">The search text.</param>
/// <param name="States">The states to list; null lists the open and draft pull requests.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="Owner">The owner, namespace or project of the repository.</param>
/// <param name="Repositories">The paths of the repositories.</param>
/// <param name="Authors">The logins of the authors.</param>
/// <param name="Vote">The combined vote.</param>
/// <param name="AreaPath">The Azure DevOps area path.</param>
/// <param name="Team">The identifier of the Azure DevOps team.</param>
public sealed record PullRequestFilterSetFilters(
    Guid? ClientId,
    string? Search,
    IReadOnlyList<CodeReviewState>? States,
    ScmProvider? Provider,
    string? Owner,
    IReadOnlyList<string>? Repositories,
    IReadOnlyList<string>? Authors,
    PullRequestVoteSummary? Vote,
    string? AreaPath,
    string? Team);

/// <summary>A named filter set of one user.</summary>
/// <param name="Id">The identifier of the set.</param>
/// <param name="Name">The name the user gave the set.</param>
/// <param name="Filters">The filters.</param>
/// <param name="CreatedAt">When the user saved the set.</param>
/// <param name="UpdatedAt">When the user last changed the set.</param>
public sealed record PullRequestFilterSet(Guid Id, string Name, PullRequestFilterSetFilters Filters, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>What a change of a filter set stored.</summary>
public enum PullRequestFilterSetChange
{
    /// <summary>The set was stored.</summary>
    Stored,

    /// <summary>The user has no set with this identifier.</summary>
    NotFound,

    /// <summary>Another set of the user has the same name.</summary>
    NameTaken,

    /// <summary>The user already holds <see cref="PullRequestFilterSets.MaxSetsPerUser" /> sets.</summary>
    TooMany,
}

/// <summary>
///     Stores the filter sets of the users. A set goes with its user, and a set that names a client goes with the client
///     and so with its tenant.
/// </summary>
public interface IPullRequestFilterSetStore
{
    /// <summary>Lists the sets of the user, ordered by name.</summary>
    Task<IReadOnlyList<PullRequestFilterSet>> ListAsync(Guid userId, CancellationToken ct);

    /// <summary>Stores a new set of the user.</summary>
    Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> CreateAsync(
        Guid userId,
        string name,
        PullRequestFilterSetFilters filters,
        DateTimeOffset now,
        CancellationToken ct);

    /// <summary>Changes the name and the filters of a set of the user.</summary>
    Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> UpdateAsync(
        Guid userId,
        Guid id,
        string name,
        PullRequestFilterSetFilters filters,
        DateTimeOffset now,
        CancellationToken ct);

    /// <summary>Deletes a set of the user.</summary>
    /// <returns>False when the user has no set with this identifier.</returns>
    Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct);
}

/// <summary>The limits of the filter sets and the check of a set before it is stored.</summary>
public static class PullRequestFilterSets
{
    /// <summary>The most filter sets one user holds.</summary>
    public const int MaxSetsPerUser = 50;

    /// <summary>The most characters of the name of a set.</summary>
    public const int MaxNameLength = 100;

    /// <summary>The most characters of each text filter of a set.</summary>
    public const int MaxFilterLength = 256;

    /// <summary>
    ///     Returns the trimmed name and the filters with blank texts removed and the texts trimmed, or the reason why the
    ///     set cannot be stored.
    /// </summary>
    public static (string? Name, PullRequestFilterSetFilters? Filters, string? Error) Normalize(string? name, PullRequestFilterSetFilters? filters)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            return (null, null, $"A filter set needs a name of 1 to {MaxNameLength} characters.");
        }

        if (filters is null)
        {
            return (null, null, "A filter set needs filters.");
        }

        string?[] texts = [filters.Search, filters.Owner, .. filters.Repositories ?? [], .. filters.Authors ?? [], filters.AreaPath, filters.Team];
        if (texts.Any(text => text is not null && text.Trim().Length > MaxFilterLength))
        {
            return (null, null, $"Each filter of a filter set holds at most {MaxFilterLength} characters.");
        }

        if (filters.States is { } states &&
            (states.Count == 0 || states.Distinct().Count() != states.Count || states.Any(state => !Enum.IsDefined(state))))
        {
            return (null, null, "The states of a filter set list each known state at most once.");
        }

        if ((filters.Provider is { } provider && !Enum.IsDefined(provider)) || (filters.Vote is { } vote && !Enum.IsDefined(vote)))
        {
            return (null, null, "The provider and the vote of a filter set must be known values.");
        }

        return (trimmed, filters with
        {
            Search = Blank(filters.Search),
            Owner = Blank(filters.Owner),
            Repositories = Values(filters.Repositories),
            Authors = Values(filters.Authors),
            AreaPath = Blank(filters.AreaPath),
            Team = Blank(filters.Team),
        }, null);
    }

    /// <summary>
    ///     Returns the trimmed values without blank ones and without values that differ only in case, or null when none is
    ///     left, which does not filter.
    /// </summary>
    internal static IReadOnlyList<string>? Values(IReadOnlyCollection<string>? values)
    {
        var kept = (values ?? []).Select(Blank).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return kept.Count == 0 ? null : kept;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
