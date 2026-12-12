// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Reads the commits of a pull request page by page up to the size of the revision list of the PR view.</summary>
internal static class PullRequestViewRevisionPager
{
    /// <summary>
    ///     Reads pages until the provider reports no further page or the list holds
    ///     <see cref="PullRequestViewRevisions.MaxRevisions" /> items.
    /// </summary>
    /// <param name="loadPageAsync">Reads a one-based page with the requested page size.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     At most <see cref="PullRequestViewRevisions.MaxRevisions" /> items in the order of the provider, and whether the
    ///     provider has more.
    /// </returns>
    /// <remarks>
    ///     A page ends the read when it is empty, when the items reach the total that the provider reports, when the provider
    ///     reports no next page, or, without such information, when the page is shorter than the requested size. A
    ///     provider that clamps the page size to a smaller maximum reports a total or a next page.
    /// </remarks>
    internal static async Task<(IReadOnlyList<T> Items, bool Truncated)> ReadAsync<T>(
        Func<int, int, CancellationToken, Task<ProviderRestPager.RestPage<T>>> loadPageAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loadPageAsync);
        var items = new List<T>();
        for (var page = 1;; page++)
        {
            var current = await loadPageAsync(page, ProviderRestPager.PageSize, ct).ConfigureAwait(false);
            items.AddRange(current.Items);
            var more = current.Items.Count > 0 &&
                       (current.TotalCount is { } total ? items.Count < total : current.HasMore ?? current.Items.Count >= ProviderRestPager.PageSize);
            if (!more || items.Count >= PullRequestViewRevisions.MaxRevisions)
            {
                return (items.Take(PullRequestViewRevisions.MaxRevisions).ToList(), more || items.Count > PullRequestViewRevisions.MaxRevisions);
            }
        }
    }

    /// <summary>The first line of a commit message without surrounding white space, or null for an empty message.</summary>
    /// <param name="message">The commit message.</param>
    internal static string? Title(string? message)
    {
        var title = message?.Split('\n', 2)[0].Trim();
        return string.IsNullOrEmpty(title) ? null : title;
    }
}
