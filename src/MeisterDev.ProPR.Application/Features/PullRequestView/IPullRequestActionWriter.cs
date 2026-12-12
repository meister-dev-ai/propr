// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Casts the votes of a user on a pull request of one provider family, merges it, closes and reopens it, publishes it and
///     converts it to a draft, with the user's personal token.
/// </summary>
/// <remarks>
///     <para>
///         The writer opens the write as the comment writer of the provider does: it verifies the connection of the client
///         and the personal token, and it refuses a token of the connection's account, because the provider would show the
///         vote as a vote of ProPR's account.
///     </para>
///     <para>
///         The action service checks the state of the pull request, the rules of the provider for authors and the head
///         commit before it calls the writer. The writer passes the head commit to providers that take it, so a push
///         between the check and the write fails at the provider where it can. A close and a reopening carry no head
///         commit, and neither do the publishing and the conversion to a draft. The writer checks the state of the pull request
///         in the answer of the provider, because some providers answer a change that does not apply without an error.
///     </para>
///     <para>
///         Every failure is reported as <see cref="PullRequestWriteException" />.
///     </para>
/// </remarks>
public interface IPullRequestActionWriter
{
    /// <summary>The provider family this writer writes to.</summary>
    ScmProvider Provider { get; }

    /// <summary>The votes that the writer can cast and the actions that it can carry out on the provider.</summary>
    PullRequestActionCapabilities Capabilities { get; }

    /// <summary>Casts or withdraws the vote of the token's account.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="vote">The checked vote.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not record the vote.</exception>
    Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct);

    /// <summary>Merges or completes the pull request with the token's account.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="merge">The merge, checked against the merge options of the repository.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the provider merged the pull request or queued the completion, with a note when there is one.</returns>
    /// <exception cref="PullRequestWriteException">The provider did not merge the pull request.</exception>
    Task<PullRequestMergeResult> MergeAsync(
        PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestMergeWrite merge, CancellationToken ct);

    /// <summary>Closes the pull request without a merge, or abandons it on Azure DevOps, with the token's account.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not close the pull request.</exception>
    Task CloseAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct);

    /// <summary>Reopens a closed pull request, or reactivates it on Azure DevOps, with the token's account.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not reopen the pull request.</exception>
    Task ReopenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct);

    /// <summary>Publishes a draft, or converts an open pull request to a draft, with the token's account.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="draft">The draft state that the pull request gets, with the title and the node id that ProPR read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The title of the pull request in the answer of the provider, or null when the answer holds no title. Forgejo and
    ///     GitLab mark a draft by a prefix of the title, so the title changes with the draft state there.
    /// </returns>
    /// <exception cref="PullRequestWriteException">The provider did not change the draft state.</exception>
    Task<string?> SetDraftAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestDraftWrite draft, CancellationToken ct);
}
