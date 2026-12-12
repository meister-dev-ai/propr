// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;

namespace MeisterDev.ProPR.Application.Exceptions;

/// <summary>
///     Thrown by a provider adapter when the token of a publication is cancelled after the adapter posted some of the
///     comments. The cancellation comes from the check that ends a publication of a stopped job, from the lease heartbeat
///     or from a shutdown. The exception carries the diagnostics of the comments that the provider created before the
///     cancellation, so the orchestration records their origins and the index of posted findings, and a later review of
///     the pull request does not post them again.
/// </summary>
/// <remarks>
///     A provider request that was in flight when the token was cancelled can end with an error that is not a
///     cancellation, for example a failed HTTP request. The adapter then throws this exception with that error as the inner
///     exception, because the publication ended through the cancellation.
/// </remarks>
public sealed class ReviewPublicationInterruptedException : OperationCanceledException
{
    /// <summary>
    ///     Initializes a new <see cref="ReviewPublicationInterruptedException" />.
    /// </summary>
    /// <param name="diagnostics">The diagnostics of the comments that the provider created before the cancellation.</param>
    /// <param name="end">The exception that ended the publication after the cancellation.</param>
    /// <param name="cancellationToken">The cancelled token of the publication.</param>
    public ReviewPublicationInterruptedException(
        ReviewCommentPostingDiagnosticsDto diagnostics,
        Exception end,
        CancellationToken cancellationToken)
        : base(
            $"The publication was cancelled after {diagnostics.PostedComments.Count} comment(s) were posted.",
            end,
            cancellationToken)
    {
        this.Diagnostics = diagnostics;
    }

    /// <summary>The diagnostics of the comments that the provider created before the cancellation.</summary>
    public ReviewCommentPostingDiagnosticsDto Diagnostics { get; }
}
