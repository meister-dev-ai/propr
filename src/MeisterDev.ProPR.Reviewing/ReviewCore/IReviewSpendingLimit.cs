// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.ReviewCore;

/// <summary>The spending limit of a review. Once the review has reached it, the review starts no further file.</summary>
public interface IReviewSpendingLimit
{
    /// <summary>Whether the review has reached its limit. The review asks before it starts a file.</summary>
    bool IsReached { get; }

    /// <summary>
    ///     The limit as the result of the review reports it. The review reads it once, after the last file. It is
    ///     <see langword="null" /> when the host does not report the review as stopped at the limit.
    /// </summary>
    ReviewSpending? Spending { get; }
}

/// <summary>A spending limit that stopped a review.</summary>
/// <param name="LimitUsd">The limit in US dollars, or <see langword="null" /> when the host does not know it.</param>
/// <param name="SpentUsd">The amount spent in US dollars, or <see langword="null" /> when the host does not know it.</param>
public sealed record ReviewSpending(decimal? LimitUsd, decimal? SpentUsd);
