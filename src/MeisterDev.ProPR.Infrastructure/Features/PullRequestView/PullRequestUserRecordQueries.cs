// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>The rows that users stored for pull requests, by pull request and by the state of the pull request in the index.</summary>
internal static class PullRequestUserRecordQueries
{
    /// <summary>The rows of one user on one pull request in one client.</summary>
    public static IQueryable<T> Of<T>(this IQueryable<T> rows, Guid userId, Guid clientId, PullRequestIdentity identity)
        where T : class, IPullRequestUserRecord
    {
        var host = identity.HostKey;
        var repository = identity.RepositoryKey;
        return rows.Where(row =>
            row.UserId == userId && row.ClientId == clientId && row.Provider == identity.Provider && row.HostBaseUrl == host &&
            row.RepositoryId == repository && row.Number == identity.Number);
    }

    /// <summary>
    ///     The rows of the pull requests that the index of the client lists as merged or closed since before the cutoff, and
    ///     nowhere as open, as draft or as closed later. The connections of a client can list the same pull request with
    ///     another state, for example when one of them was not refreshed since the pull request was reopened.
    /// </summary>
    public static IQueryable<T> OfPullRequestsClosedBefore<T>(this IQueryable<T> rows, MeisterProPRDbContext db, DateTimeOffset before)
        where T : class, IPullRequestUserRecord =>
        rows.Where(row =>
            db.PullRequestIndexEntries.Any(entry =>
                entry.Number == row.Number &&
                (entry.State == CodeReviewState.Merged || entry.State == CodeReviewState.Closed) &&
                (entry.ClosedAt ?? entry.UpdatedAt) < before &&
                db.PullRequestIndexSources.Any(source =>
                    source.Id == entry.SourceId && source.ClientId == row.ClientId && source.Provider == row.Provider &&
                    source.RepositoryId.ToLower() == row.RepositoryId &&
                    (source.HostBaseUrl.ToLower() == row.HostBaseUrl || source.HostBaseUrl.ToLower() == row.HostBaseUrl + "/"))) &&
            !db.PullRequestIndexEntries.Any(entry =>
                entry.Number == row.Number &&
                (entry.State == CodeReviewState.Open || entry.State == CodeReviewState.Draft || (entry.ClosedAt ?? entry.UpdatedAt) >= before) &&
                db.PullRequestIndexSources.Any(source =>
                    source.Id == entry.SourceId && source.ClientId == row.ClientId && source.Provider == row.Provider &&
                    source.RepositoryId.ToLower() == row.RepositoryId &&
                    (source.HostBaseUrl.ToLower() == row.HostBaseUrl || source.HostBaseUrl.ToLower() == row.HostBaseUrl + "/"))));

    /// <summary>The rows of the pull requests that the index of the client does not list.</summary>
    /// <remarks>
    ///     The index lists every open pull request of a covered repository and keeps a closed one for its history period, so a
    ///     pull request that it does not list was closed long ago, is no longer covered by the client, or belongs to a
    ///     repository that no refresh read without a failure for the history period, for example because nobody opened the
    ///     list.
    /// </remarks>
    public static IQueryable<T> OfUnlistedPullRequests<T>(this IQueryable<T> rows, MeisterProPRDbContext db)
        where T : class, IPullRequestUserRecord =>
        rows.Where(row =>
            !db.PullRequestIndexEntries.Any(entry =>
                entry.Number == row.Number &&
                db.PullRequestIndexSources.Any(source =>
                    source.Id == entry.SourceId && source.ClientId == row.ClientId && source.Provider == row.Provider &&
                    source.RepositoryId.ToLower() == row.RepositoryId &&
                    (source.HostBaseUrl.ToLower() == row.HostBaseUrl || source.HostBaseUrl.ToLower() == row.HostBaseUrl + "/"))));
}
