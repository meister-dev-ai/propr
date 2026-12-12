// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Provider-neutral publication context carried from orchestration into provider adapters.
/// </summary>
/// <param name="Review">The pull request the result belongs to.</param>
/// <param name="Revision">The revision the result was produced against.</param>
/// <param name="AuthorizedPublicationIdentity">The identity the comments are attributed to.</param>
/// <param name="ExistingThreads">The threads already on the pull request.</param>
/// <param name="ProviderSpecificContext">Facts only one provider needs, read back by type.</param>
/// <param name="ReplyInExistingSummaryThread">
///     Whether a summary belongs inside a bot summary thread that already exists, as a reply. A review result
///     leaves that thread alone, because its summary was already written there. An admission refusal sets this:
///     its whole message is the summary, and skipping it would leave the author with no notice at all.
///     The provider publisher determines whether to reuse a summary thread or post a new comment.
/// </param>
public sealed record ReviewPublicationContext(
    CodeReviewRef Review,
    ReviewRevision Revision,
    ReviewerIdentity AuthorizedPublicationIdentity,
    IReadOnlyList<PrCommentThread> ExistingThreads,
    object? ProviderSpecificContext = null,
    bool ReplyInExistingSummaryThread = false)
{
    /// <summary>The current provider head read before publication. Null disables applicable replacements.</summary>
    public string? CurrentHeadSha { get; init; }

    /// <summary>The client badge style captured once for this publication.</summary>
    public FindingBadgeStyle FindingBadgeStyle { get; init; } = FindingBadgeStyle.ShieldsIo;

    /// <summary>
    ///     The check a provider adapter runs before each write to the provider, or null when no stop applies to the
    ///     publication. When the stored status of the job records a stop, a supersede, a cancellation, a budget cut, a
    ///     hold or a refused admission, the check cancels the token the publication runs under and throws an
    ///     <see cref="OperationCanceledException" />. An adapter that records a failed comment and posts the next one
    ///     filters on that token, so the exception ends the publication.
    /// </summary>
    public Func<CancellationToken, Task>? BeforeProviderWrite { get; init; }

    /// <summary>Runs <see cref="BeforeProviderWrite" /> of <paramref name="context" /> when there is one.</summary>
    /// <param name="context">The publication context, or null when the caller passed none.</param>
    /// <param name="ct">The token the publication runs under.</param>
    public static Task BeforeProviderWriteAsync(ReviewPublicationContext? context, CancellationToken ct)
    {
        return context?.BeforeProviderWrite?.Invoke(ct) ?? Task.CompletedTask;
    }

    /// <summary>
    ///     Returns the provider-specific context when it matches the requested type.
    /// </summary>
    public TContext? GetProviderSpecificContext<TContext>()
        where TContext : class
    {
        return this.ProviderSpecificContext as TContext;
    }
}
