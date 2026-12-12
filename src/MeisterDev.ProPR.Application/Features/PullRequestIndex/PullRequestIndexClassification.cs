// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>An Azure DevOps team.</summary>
/// <param name="Id">The identifier of the team.</param>
/// <param name="Name">The name of the team.</param>
/// <param name="Project">The name of the project of the team.</param>
public sealed record PullRequestIndexTeam(string Id, string Name, string Project);

/// <summary>The area paths of the work items linked to a pull request and the teams that own these area paths.</summary>
/// <param name="AreaPaths">The area paths of the linked work items.</param>
/// <param name="Teams">The teams whose team field values cover one of the area paths.</param>
/// <param name="ReadAt">When ProPR read the linked work items.</param>
/// <param name="HeadSha">The head commit of the pull request when ProPR read the linked work items.</param>
/// <param name="UpdatedAt">The update time of the pull request when ProPR read the linked work items.</param>
public sealed record PullRequestIndexClassification(
    IReadOnlyList<string> AreaPaths,
    IReadOnlyList<PullRequestIndexTeam> Teams,
    DateTimeOffset ReadAt,
    string? HeadSha,
    DateTimeOffset UpdatedAt);

/// <summary>The area path of one work item.</summary>
/// <param name="Id">The identifier of the work item.</param>
/// <param name="AreaPath">The area path of the work item, such as <c>Platform\Payments</c>.</param>
/// <param name="Project">The name of the project of the work item.</param>
public sealed record PullRequestWorkItemArea(int Id, string AreaPath, string Project);

/// <summary>One team field value of a team: an area path that the team owns.</summary>
/// <param name="Team">The team.</param>
/// <param name="Path">The area path.</param>
/// <param name="IncludesChildren">Whether the team also owns the area paths below this one.</param>
public sealed record PullRequestTeamArea(PullRequestIndexTeam Team, string Path, bool IncludesChildren)
{
    /// <summary>Returns whether the team owns the area path. The comparison ignores case, as Azure DevOps does.</summary>
    public bool Covers(string areaPath) =>
        string.Equals(areaPath, this.Path, StringComparison.OrdinalIgnoreCase) ||
        (this.IncludesChildren && areaPath.StartsWith(this.Path + PullRequestIndexAreaPaths.Separator, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The team field values of one team.</summary>
/// <param name="IsAreaPathField">
///     Whether the team field of the project is the area path. A project can use another field as its team field; its
///     values then name no area path, and no team is derived from area paths.
/// </param>
/// <param name="Areas">The area paths that the team owns; empty when the team field is not the area path.</param>
public sealed record PullRequestTeamFieldValues(bool IsAreaPathField, IReadOnlyList<PullRequestTeamArea> Areas);

/// <summary>
///     Reads the work items linked to the pull requests of a repository, their area paths and the team field values of the
///     teams of a project, with the client connection named in the discovery context. Azure DevOps implements it; the
///     other providers have no area paths.
/// </summary>
public interface IPullRequestClassificationProvider
{
    /// <summary>The provider family this implementation serves.</summary>
    ScmProvider Provider { get; }

    /// <summary>Reads the identifiers of the work items linked to one pull request.</summary>
    /// <exception cref="InvalidOperationException">The provider refused the request or answered with an error.</exception>
    Task<IReadOnlyList<int>> ReadLinkedWorkItemsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        int number,
        CancellationToken ct);

    /// <summary>
    ///     Reads the area paths of at most <see cref="PullRequestIndexAreaPaths.MaxWorkItemsPerRead" /> work items. A work
    ///     item that the connection cannot read or that no longer exists is left out.
    /// </summary>
    /// <exception cref="InvalidOperationException">The provider refused the request or answered with an error.</exception>
    Task<IReadOnlyList<PullRequestWorkItemArea>> ReadWorkItemAreasAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        IReadOnlyList<int> workItemIds,
        CancellationToken ct);

    /// <summary>Lists the teams of a project.</summary>
    /// <exception cref="InvalidOperationException">The provider refused a request or answered with an error.</exception>
    Task<IReadOnlyList<PullRequestIndexTeam>> ReadTeamsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        string project,
        CancellationToken ct);

    /// <summary>Reads the team field values of one team.</summary>
    /// <exception cref="InvalidOperationException">The provider refused the request or answered with an error.</exception>
    Task<PullRequestTeamFieldValues> ReadTeamFieldValuesAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexTeam team,
        CancellationToken ct);
}

/// <summary>The rules of area paths and teams.</summary>
public static class PullRequestIndexAreaPaths
{
    /// <summary>The separator of the levels of an area path.</summary>
    public const char Separator = '\\';

    /// <summary>The most work items whose area paths one read asks Azure DevOps for.</summary>
    public const int MaxWorkItemsPerRead = 200;

    /// <summary>
    ///     Builds the classification of a pull request from the area paths of its linked work items. A team belongs to the
    ///     pull request when one of its team field values covers one of the area paths. A project whose team field is not
    ///     the area path yields no team.
    /// </summary>
    public static PullRequestIndexClassification Classify(
        IEnumerable<PullRequestWorkItemArea> areas,
        IReadOnlyDictionary<string, IReadOnlyList<PullRequestTeamArea>> teamAreas,
        PullRequestIndexItem item,
        DateTimeOffset readAt)
    {
        ArgumentNullException.ThrowIfNull(areas);
        ArgumentNullException.ThrowIfNull(teamAreas);
        ArgumentNullException.ThrowIfNull(item);
        var distinct = areas.DistinctBy(area => (area.AreaPath.ToUpperInvariant(), area.Project.ToUpperInvariant())).ToList();
        var teams = distinct
            .SelectMany(area => teamAreas.GetValueOrDefault(area.Project, []).Where(rule => rule.Covers(area.AreaPath)))
            .Select(rule => rule.Team)
            .DistinctBy(team => team.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(team => team.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var paths = distinct
            .Select(area => area.AreaPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PullRequestIndexClassification(paths, teams, readAt, item.HeadSha, item.UpdatedAt);
    }

    /// <summary>
    ///     Returns the area paths and every path above them, such as <c>Platform</c> and <c>Platform\Payments</c> for
    ///     <c>Platform\Payments</c>, without duplicates and in order. The filter of a path also matches the paths below it.
    /// </summary>
    public static IReadOnlyList<string> WithParents(IEnumerable<string> areaPaths)
    {
        ArgumentNullException.ThrowIfNull(areaPaths);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in areaPaths)
        {
            var levels = path.Split(Separator, StringSplitOptions.RemoveEmptyEntries);
            for (var depth = 1; depth <= levels.Length; depth++)
            {
                result.Add(string.Join(Separator, levels.Take(depth)));
            }
        }

        return result.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
///     Decides which pull requests of a refresh get their linked work items read, and in which order, within
///     <see cref="PullRequestIndexOptions.MaxClassificationsPerRefresh" />.
/// </summary>
/// <remarks>
///     A pull request that was never classified comes first, then an open pull request whose head or update time changed
///     since the last read, then an open pull request whose last read is older than
///     <see cref="PullRequestIndexOptions.ClassificationInterval" />. A merged or closed pull request is read once. After
///     a failed read, the pull request waits for the interval before the next attempt.
/// </remarks>
public static class PullRequestIndexClassificationSchedule
{
    /// <summary>Selects the entries whose linked work items the refresh reads, in the order of the reads.</summary>
    public static IReadOnlyList<PullRequestIndexEntry> SelectDue(
        IEnumerable<PullRequestIndexEntry> entries,
        DateTimeOffset now,
        PullRequestIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(options);
        return entries
            .Select(entry => (Entry: entry, Rank: Rank(entry, now, options)))
            .Where(candidate => candidate.Rank is not null)
            .OrderBy(candidate => candidate.Rank)
            .ThenBy(candidate => candidate.Entry.ClassificationAttemptedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(candidate => candidate.Entry.Item.UpdatedAt)
            .ThenByDescending(candidate => candidate.Entry.Item.Number)
            .Take(Math.Max(0, options.MaxClassificationsPerRefresh))
            .Select(candidate => candidate.Entry)
            .ToList();
    }

    /// <summary>
    ///     Returns the rank of an entry whose classification is due, lower first: 0 when it was never classified, 1 when the
    ///     open pull request changed since, 2 when the last read of the open pull request is older than the interval. Null
    ///     when it is not due.
    /// </summary>
    public static int? Rank(PullRequestIndexEntry entry, DateTimeOffset now, PullRequestIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(options);
        var classification = entry.Classification;
        if (entry.ClassificationAttemptedAt is { } attempted &&
            (classification is null || attempted > classification.ReadAt) &&
            attempted + options.ClassificationInterval > now)
        {
            return null;
        }

        if (classification is null)
        {
            return 0;
        }

        if (entry.Item.State is not (CodeReviewState.Open or CodeReviewState.Draft))
        {
            return null;
        }

        if (!string.Equals(classification.HeadSha, entry.Item.HeadSha, StringComparison.Ordinal) || classification.UpdatedAt != entry.Item.UpdatedAt)
        {
            return 1;
        }

        return classification.ReadAt + options.ClassificationInterval <= now ? 2 : null;
    }
}

/// <summary>
///     Keeps the team field values of the teams of a project for <see cref="PullRequestIndexOptions.TeamAreaCacheDuration" />,
///     per connection and organization, so a refresh of each repository does not read every team again. A failed read is
///     not kept.
/// </summary>
/// <remarks>
///     A connection to the root of a host can reach several organizations, and two of them can each have a project of the
///     same name. The organization is therefore part of the key.
/// </remarks>
public sealed class PullRequestTeamAreaCache(TimeProvider clock)
{
    private readonly Dictionary<(Guid ConnectionId, string Organization, string Project), (IReadOnlyList<PullRequestTeamArea> Areas, DateTimeOffset ReadAt)>
        _entries = new();

    private readonly Lock _gate = new();

    /// <summary>Returns the kept team field values of the project, or reads and keeps them.</summary>
    /// <param name="connectionId">The connection that reads the teams.</param>
    /// <param name="organization">The scope path of the organization of the project, such as <c>https://dev.azure.com/acme</c>.</param>
    /// <param name="project">The name of the project.</param>
    /// <param name="duration">How long a successful read is kept.</param>
    /// <param name="read">Reads the team field values when none are kept.</param>
    public async Task<IReadOnlyList<PullRequestTeamArea>> GetAsync(
        Guid connectionId,
        string organization,
        string project,
        TimeSpan duration,
        Func<Task<IReadOnlyList<PullRequestTeamArea>>> read)
    {
        ArgumentNullException.ThrowIfNull(organization);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(read);
        var key = (connectionId, organization.TrimEnd('/').ToUpperInvariant(), project.ToUpperInvariant());
        var now = clock.GetUtcNow();
        lock (this._gate)
        {
            if (this._entries.TryGetValue(key, out var kept) && kept.ReadAt + duration > now)
            {
                return kept.Areas;
            }
        }

        var areas = await read().ConfigureAwait(false);
        lock (this._gate)
        {
            this._entries[key] = (areas, now);
        }

        return areas;
    }
}
