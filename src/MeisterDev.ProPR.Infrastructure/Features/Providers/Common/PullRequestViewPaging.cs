// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>The page bound of the conversation and file list reads of the PR view.</summary>
/// <remarks>
///     The PR view shows the complete conversation and every changed file of a pull request, and a long-running pull
///     request can hold more than the 30 pages of 100 entries that <see cref="ProviderRestPager.MaxPages" /> and
///     <see cref="ProviderCursorPager.MaxPages" /> allow, for example GitLab discussions that include every system note.
///     The view reads therefore allow 500 pages. The pagers still fail a read whose pages do not advance, and the bound
///     ends a read from a provider that reports a next page forever.
/// </remarks>
internal static class PullRequestViewPaging
{
    /// <summary>The number of pages that one collection of a read of the PR view may span.</summary>
    internal const int MaxPages = 500;
}
