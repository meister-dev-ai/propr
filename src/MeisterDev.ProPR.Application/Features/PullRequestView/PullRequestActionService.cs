// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.RegularExpressions;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Tells the PR view which votes a user can cast and which actions the user can take on a pull request with a personal
///     token, reads the readiness of the pull request that the header shows, casts the votes, merges the pull request,
///     closes and reopens it, publishes it and converts it to a draft.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="PullRequestWriteAccess" /> decides first, in the order of the comments: the role of the user in the
///         client, the live read, the tenant switch and the covering token. The token is the one that the comment service
///         chooses, so the vote menu and the comment composer name the same account. The role refusal is
///         <see cref="PullRequestActionRefusals.ActionRole" />.
///     </para>
///     <para>
///         The readiness is read with the connection of the client through the temporary copy, also for a caller who can
///         only read, because it holds no content. The rules of <see cref="PullRequestVoteCatalog" /> then decide each
///         vote: the votes of the provider, the state of the pull request, the current vote of the caller and the rule of
///         the provider for votes of the author.
///     </para>
///     <para>
///         Before a vote, ProPR applies the same rules to a readiness that is at most ten seconds old, so the vote menu and
///         the write refuse the same votes. A vote other than a reset carries the head commit that the user saw, and ProPR
///         compares it with the head that the provider reports now, so an approval never covers commits that arrived after
///         the user looked at the changes. After the vote, ProPR reads the state and the readiness again and writes the
///         reviewers into the pull request list of the client.
///     </para>
///     <para>
///         A merge passes the same checks of the write access. It needs an open pull request without a queued completion,
///         options that the repository allows according to <see cref="PullRequestMergeCatalog" />, and the head commit that
///         the user saw. A bypass of Azure DevOps branch policies also needs a membership of the user in the client with the
///         role Client administrator, which the caller decides, and ProPR records it in the audit history of the tenant
///         before it sends the merge. After the merge, ProPR writes the state into the pull request list of the client.
///     </para>
///     <para>
///         A close, a reopening, the publishing of a draft and the conversion to a draft pass the same checks of the write
///         access, read the overview from the provider and need the state that <see cref="PullRequestActionCatalog" /> names
///         for the action. They carry no head commit, because they do not depend on the code. The publishing and the
///         conversion also pass the title of the overview and the GitHub node id of the readiness to the writer. After the
///         change, ProPR writes the new state into the pull request list of the client, and after the publishing and the
///         conversion also the title that the provider answered, because Forgejo and GitLab change the title with the
///         draft state.
///     </para>
/// </remarks>
public sealed partial class PullRequestActionService(
    PullRequestWriteAccess access,
    PullRequestViewContentService content,
    IEnumerable<IPullRequestActionWriter> writers,
    IPullRequestIndexStore index,
    IUserAccountAuditLog auditLog,
    IPullRequestPolicyBypassAudit bypassAudit,
    TimeProvider clock,
    ILogger<PullRequestActionService> logger)
{
    /// <summary>The longest text of a vote and of a merge message, the limit of comments.</summary>
    public const int MaxTextLength = PullRequestCommentService.MaxTextLength;

    /// <summary>The longest reason of a bypass of branch policies.</summary>
    public const int MaxBypassReasonLength = 500;

    private static readonly Wording VoteWording = new(
        "vote",
        "vote",
        "voting",
        "Review the new changes before you vote.",
        "Check the vote in the pull request before you vote again.");

    private static readonly Wording MergeWording = new(
        "merge",
        "merge",
        "merging",
        "Review the new changes before you merge.",
        "Check the state of the pull request before you merge again.");

    // The state changes, by the action of PullRequestActions.
    private static readonly IReadOnlyDictionary<string, StateChange> StateChanges = new Dictionary<string, StateChange>(StringComparer.Ordinal)
    {
        [PullRequestActions.Close] = new(
            new Wording(
                PullRequestActions.Close,
                "closing of the pull request",
                "closing it",
                "Check the changes of the pull request before you close it.",
                "Check the state of the pull request before you close it again."),
            PullRequestActionOutcome.Closed,
            CodeReviewState.Closed,
            async (writer, change, ct) =>
            {
                await writer.CloseAsync(change.Target, change.Credential, ct).ConfigureAwait(false);
                return null;
            }),
        [PullRequestActions.Reopen] = new(
            new Wording(
                PullRequestActions.Reopen,
                "reopening of the pull request",
                "reopening it",
                "Check the changes of the pull request before you reopen it.",
                "Check the state of the pull request before you reopen it again."),
            PullRequestActionOutcome.Reopened,
            CodeReviewState.Open,
            async (writer, change, ct) =>
            {
                await writer.ReopenAsync(change.Target, change.Credential, ct).ConfigureAwait(false);
                return null;
            }),
        [PullRequestActions.Ready] = new(
            new Wording(
                PullRequestActions.Ready,
                "publishing of the pull request",
                "publishing it",
                "Check the changes of the pull request before you publish it.",
                "Check the state of the pull request before you publish it again."),
            PullRequestActionOutcome.Ready,
            CodeReviewState.Open,
            (writer, change, ct) => writer.SetDraftAsync(
                change.Target, change.Credential, new PullRequestDraftWrite(false, change.Overview.Title, change.Readiness?.NodeId), ct),
            ReadsReadiness: true),
        [PullRequestActions.Draft] = new(
            new Wording(
                PullRequestActions.Draft,
                "conversion of the pull request to a draft",
                "converting it to a draft",
                "Check the changes of the pull request before you convert it to a draft.",
                "Check the state of the pull request before you convert it to a draft again."),
            PullRequestActionOutcome.Drafted,
            CodeReviewState.Draft,
            (writer, change, ct) => writer.SetDraftAsync(
                change.Target, change.Credential, new PullRequestDraftWrite(true, change.Overview.Title, change.Readiness?.NodeId), ct),
            ReadsReadiness: true),
    };

    /// <summary>Tells which votes the user can cast on the pull request in the client, and reads its readiness.</summary>
    /// <remarks>The caller holds no membership that admits a bypass of branch policies.</remarks>
    /// <param name="userId">The user, or null for a caller without a user account, which holds no personal tokens.</param>
    /// <param name="mayWrite">Whether the caller holds Client user or Client administrator in the client.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="fresh">Whether the readiness has to be at most ten seconds old, as for the vote menu and the merge dialog.</param>
    /// <param name="readProvider">
    ///     Whether ProPR may read the provider. False for a platform administrator who may not read the content of the
    ///     client: the answer then holds no readiness.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The access, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestActionAccess?> GetAccessAsync(
        Guid? userId,
        bool mayWrite,
        Guid clientId,
        PullRequestIdentity identity,
        bool fresh,
        bool readProvider,
        CancellationToken ct) =>
        this.GetAccessAsync(new PullRequestCommentCaller(userId, mayWrite), clientId, identity, fresh, readProvider, ct);

    /// <summary>
    ///     Tells which votes the user can cast and which actions the user can take on the pull request in the client, whether
    ///     ProPR offers the user a bypass of branch policies, and reads the readiness of the pull request.
    /// </summary>
    /// <param name="caller">The user, whether the user may write in the client, and whether the user may bypass branch policies.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="fresh">Whether the readiness has to be at most ten seconds old, as for the vote menu and the merge dialog.</param>
    /// <param name="readProvider">
    ///     Whether ProPR may read the provider. False for a platform administrator who may not read the content of the
    ///     client: the answer then holds no readiness.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The access, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestActionAccess?> GetAccessAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        bool fresh,
        bool readProvider,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var writer = this.WriterFor(identity.Provider);
        var check = await access.CheckAsync(caller.UserId, caller.MayWrite, scope, this.Supports(identity.Provider, writer), PullRequestWritePurpose.Action, ct)
            .ConfigureAwait(false);
        return await this.BuildAccessAsync(scope, check, writer, fresh, readProvider, caller.MayBypass, ct).ConfigureAwait(false);
    }

    /// <summary>Whether ProPR merges pull requests of the provider despite blocking branch policies.</summary>
    /// <param name="provider">The provider family.</param>
    public bool OffersBypass(ScmProvider provider) => this.WriterFor(provider)?.Capabilities.BypassesPolicies == true;

    /// <summary>
    ///     Checks the parts of a vote request that do not depend on the pull request, before ProPR looks for a token: the
    ///     vote name, the head commit of a vote that carries one, and the text.
    /// </summary>
    /// <param name="provider">The provider of the pull request.</param>
    /// <param name="vote">The vote name that the caller sent.</param>
    /// <param name="headSha">The head commit that the caller sent.</param>
    /// <param name="text">The text that the caller sent.</param>
    /// <returns>The request with the canonical vote name, or the message of the error.</returns>
    public static (PullRequestVoteRequest? Request, string? Error) ValidateVote(ScmProvider provider, string? vote, string? headSha, string? text)
    {
        var name = PullRequestVotes.Canonical(vote);
        if (name is null)
        {
            return (null, $"Unknown vote. Send one of {string.Join(", ", PullRequestVotes.All)}.");
        }

        var head = string.IsNullOrWhiteSpace(headSha) ? null : headSha.Trim();
        if (PullRequestVotes.CarriesHead(name) && (head is null || !FullCommitHash().IsMatch(head)))
        {
            return (null, "Send the full head commit of the revision that you voted on in headSha.");
        }

        var body = string.IsNullOrWhiteSpace(text) ? null : text;
        if (body is { Length: > MaxTextLength })
        {
            return (null, $"The text of a vote can have at most {MaxTextLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        // A vote that the provider does not have is refused later with action_unsupported, after the checks of the role
        // and the token, so the caller learns first whether it may vote at all.
        if (PullRequestVoteCatalog.Find(provider, name) is { } offer)
        {
            if (offer.RequiresText && body is null)
            {
                return (null, $"{PullRequestWriteAccess.ProviderName(provider)} requires a text with this vote.");
            }

            if (!offer.RequiresText && body is not null)
            {
                return (null, $"{PullRequestWriteAccess.ProviderName(provider)} takes no text with this vote. Post the text as a comment.");
            }
        }

        return (new PullRequestVoteRequest(name, PullRequestVotes.CarriesHead(name) ? head : null, body), null);
    }

    /// <summary>Casts or withdraws the vote of the user on the pull request with the covering token.</summary>
    /// <param name="caller">The user and whether the user may write in the client.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="request">The vote, checked with <see cref="ValidateVote" />.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestActionOutcome?> VoteAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestVoteRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(request);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var provider = identity.Provider;
        var writer = this.WriterFor(provider);
        var check = await access.CheckAsync(caller.UserId, caller.MayWrite, scope, this.Supports(provider, writer), PullRequestWritePurpose.Action, ct)
            .ConfigureAwait(false);
        var audit = Audit(caller, scope, check.Token?.Id);
        if (check.Refusal is { } refused)
        {
            return this.Refuse(audit, VoteWording, new Refusal(refused.Code, refused.Message));
        }

        if (PullRequestVoteCatalog.Find(provider, request.Vote) is null || !writer!.Capabilities.Votes.Contains(request.Vote))
        {
            return this.Refuse(
                audit,
                VoteWording,
                new Refusal(PullRequestActionRefusals.ActionUnsupported, $"{ProviderName(provider)} has no such vote, so ProPR cannot cast it."));
        }

        var read = await content.ReadReadinessAsync(scope, true, ct).ConfigureAwait(false);
        if (read.Readiness is not { } readiness)
        {
            return this.Refuse(
                audit, VoteWording, new Refusal(PullRequestActionRefusals.NotLive, "ProPR cannot read this pull request live now, so voting is not possible."));
        }

        var account = check.Token!.AccountLogin;
        var isAuthor = readiness.IsAuthor(account);
        var currentVote = readiness.VoteOf(account);
        if (PullRequestVoteCatalog.Refusal(provider, readiness, request.Vote, currentVote, isAuthor) is { } rule)
        {
            return this.Refuse(
                audit,
                VoteWording,
                new Refusal(rule.Code, rule.Message, PullRequestState: rule.Code == PullRequestActionRefusals.StateChanged ? readiness.State : null));
        }

        if (PullRequestVotes.CarriesHead(request.Vote))
        {
            var revision = await content.ReadRevisionForWriteAsync(scope, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(revision.HeadSha))
            {
                return this.Refuse(
                    audit,
                    VoteWording,
                    new Refusal(
                        PullRequestActionRefusals.NotLive,
                        "ProPR cannot read the head commit of this pull request now, so it cannot check that your vote covers the changes you saw. Try again."));
            }

            if (!string.Equals(revision.HeadSha, request.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                return this.Refuse(
                    audit,
                    VoteWording,
                    new Refusal(
                        PullRequestActionRefusals.RevisionChanged,
                        "New commits arrived after you loaded the pull request. Review the new changes before you vote.",
                        Revision: revision));
            }
        }

        var opened = await access.OpenAsync(caller.UserId!.Value, check.Token.Id, ct).ConfigureAwait(false);
        if (opened is null)
        {
            // The user deleted the token between the check and the write.
            var noToken = PullRequestWriteAccess.NoTokenRefusal(scope, PullRequestWritePurpose.Action);
            return this.Refuse(audit, VoteWording, new Refusal(noToken.Code, noToken.Message));
        }

        try
        {
            await writer.VoteAsync(
                    scope.Target!,
                    opened.Credential,
                    new PullRequestVoteWrite(request.Vote, request.HeadSha, request.Text, currentVote, isAuthor),
                    ct)
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception)
        {
            return await this.FailedAsync(audit, VoteWording, scope, opened.Stored, exception, ct).ConfigureAwait(false);
        }

        // The provider recorded the vote. When a read afterwards fails, the answer stays a success without a state, so
        // the caller does not vote a second time.
        PullRequestViewState? state = null;
        PullRequestActionAccess? after = null;
        try
        {
            state = await content.AfterActionAsync(scope, ct).ConfigureAwait(false);
            after = await this.BuildAccessAsync(scope, check, writer, false, true, caller.MayBypass, ct).ConfigureAwait(false);
            if (after.Readiness is { } current)
            {
                await this.UpdateIndexAsync(scope, current, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, exception);
        }
        finally
        {
            if (audit is not null)
            {
                auditLog.PullRequestVoted(audit, request.Vote, request.HeadSha);
            }
        }

        return new PullRequestActionOutcome(null, null, PullRequestActionOutcome.Voted, state, after);
    }

    /// <summary>
    ///     Checks the parts of a merge request that do not depend on the pull request, before ProPR looks for a token: the
    ///     head commit, the strategy and the options that the provider has, the length of the message, and the reason of a
    ///     bypass.
    /// </summary>
    /// <param name="provider">The provider of the pull request.</param>
    /// <param name="headSha">The head commit that the caller sent.</param>
    /// <param name="strategy">The strategy that the caller sent, or null.</param>
    /// <param name="squash">The squash setting that the caller sent, or null.</param>
    /// <param name="deleteSourceBranch">The deletion of the source branch that the caller sent, or null.</param>
    /// <param name="message">The message of the merge commit that the caller sent, or null.</param>
    /// <param name="transitionWorkItems">The transition of linked work items that the caller sent, or null.</param>
    /// <param name="bypassPolicies">Whether the caller asks for a bypass of branch policies.</param>
    /// <param name="bypassReason">The reason of the bypass that the caller sent, or null.</param>
    /// <returns>The request with the canonical strategy name, or the message of the error.</returns>
    public static (PullRequestMergeRequest? Request, string? Error) ValidateMerge(
        ScmProvider provider,
        string? headSha,
        string? strategy,
        bool? squash,
        bool? deleteSourceBranch,
        string? message,
        bool? transitionWorkItems,
        bool bypassPolicies,
        string? bypassReason)
    {
        var providerName = ProviderName(provider);
        var head = string.IsNullOrWhiteSpace(headSha) ? null : headSha.Trim();
        if (head is null || !FullCommitHash().IsMatch(head))
        {
            return (null, "Send the full head commit of the revision that you merge in headSha.");
        }

        string? name = null;
        if (!string.IsNullOrWhiteSpace(strategy))
        {
            name = PullRequestMergeCatalog.Canonical(provider, strategy);
            if (name is null)
            {
                var known = PullRequestMergeCatalog.Strategies(provider);
                return (null, known.Count == 0
                    ? $"ProPR does not merge pull requests on {providerName}."
                    : $"Unknown merge strategy. Send one of {string.Join(", ", known)}.");
            }
        }

        if (squash is not null && provider != ScmProvider.GitLab)
        {
            return (null, $"{providerName} squashes through the merge strategy squash, so send it as strategy and leave squash out.");
        }

        var text = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (text is { Length: > MaxTextLength })
        {
            return (null, $"The message of a merge can have at most {MaxTextLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (transitionWorkItems == true && provider != ScmProvider.AzureDevOps)
        {
            return (null, $"{providerName} does not complete linked work items with a merge, so leave transitionWorkItems out.");
        }

        var reason = string.IsNullOrWhiteSpace(bypassReason) ? null : bypassReason.Trim();
        if (!bypassPolicies)
        {
            return reason is null
                ? (new PullRequestMergeRequest(head, name, squash, deleteSourceBranch, text, transitionWorkItems, null), null)
                : (null, "Send bypassPolicies set to true with a bypassReason.");
        }

        // A bypass on a provider without one is refused later with action_unsupported, after the checks of the role and the
        // token, as a vote that the provider does not have.
        if (reason is null or { Length: > MaxBypassReasonLength })
        {
            return (null,
                $"A bypass of branch policies needs a reason of 1 to {MaxBypassReasonLength.ToString(CultureInfo.InvariantCulture)} characters in bypassReason.");
        }

        return (new PullRequestMergeRequest(head, name, squash, deleteSourceBranch, text, transitionWorkItems, reason), null);
    }

    /// <summary>Merges or completes the pull request with the covering token of the user.</summary>
    /// <param name="caller">The user and whether the user may write in the client.</param>
    /// <param name="mayBypass">
    ///     Whether the user holds a membership in the client with the role Client administrator, which a bypass of branch
    ///     policies needs. False for a tenant administrator without such a membership and for a platform administrator.
    /// </param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="request">The merge, checked with <see cref="ValidateMerge" />.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestActionOutcome?> MergeAsync(
        PullRequestCommentCaller caller,
        bool mayBypass,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestMergeRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(request);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var provider = identity.Provider;
        var writer = this.WriterFor(provider);
        var check = await access.CheckAsync(caller.UserId, caller.MayWrite, scope, this.Supports(provider, writer), PullRequestWritePurpose.Action, ct)
            .ConfigureAwait(false);
        var audit = Audit(caller, scope, check.Token?.Id);

        // A caller who may not write at all learns that first; the bypass needs more than the role of a merge.
        if (check.Refusal is { Code: PullRequestActionRefusals.ActionRole } roleRefused)
        {
            return this.Refuse(audit, MergeWording, new Refusal(roleRefused.Code, roleRefused.Message));
        }

        if (request.BypassPolicies && !mayBypass)
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(
                    PullRequestActionRefusals.BypassRole,
                    $"Bypassing branch policies needs your membership in {scope.Location.ClientName} with the role Client administrator."));
        }

        if (check.Refusal is { } refused)
        {
            return this.Refuse(audit, MergeWording, new Refusal(refused.Code, refused.Message));
        }

        if (request.BypassPolicies && !writer!.Capabilities.BypassesPolicies)
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(
                    PullRequestActionRefusals.ActionUnsupported,
                    $"ProPR offers no bypass of branch policies on {ProviderName(provider)}. Merge the pull request without a bypass."));
        }

        if (!writer!.Capabilities.Actions.Contains(PullRequestActions.Merge) || PullRequestMergeCatalog.Strategies(provider).Count == 0)
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(PullRequestActionRefusals.ActionUnsupported, $"ProPR does not merge pull requests on {ProviderName(provider)}."));
        }

        var read = await content.ReadReadinessAsync(scope, true, ct).ConfigureAwait(false);
        if (read.Readiness is not { } readiness)
        {
            return this.Refuse(
                audit, MergeWording,
                new Refusal(PullRequestActionRefusals.NotLive, "ProPR cannot read this pull request live now, so merging is not possible."));
        }

        if (PullRequestActionCatalog.MergeStateRefusal(readiness) is { } stateRefusal)
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(
                    stateRefusal.Code,
                    stateRefusal.Message,
                    PullRequestState: stateRefusal.Code == PullRequestActionRefusals.StateChanged ? readiness.State : null));
        }

        var (merge, notAllowed) = PullRequestMergeCatalog.Resolve(provider, readiness, request);
        if (notAllowed is not null)
        {
            return this.Refuse(audit, MergeWording, new Refusal(PullRequestActionRefusals.StrategyNotAllowed, notAllowed));
        }

        var revision = await content.ReadRevisionForWriteAsync(scope, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(revision.HeadSha))
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(
                    PullRequestActionRefusals.NotLive,
                    "ProPR cannot read the head commit of this pull request now, so it cannot check that the merge covers the changes you saw. Try again."));
        }

        if (!string.Equals(revision.HeadSha, request.HeadSha, StringComparison.OrdinalIgnoreCase))
        {
            return this.Refuse(
                audit,
                MergeWording,
                new Refusal(
                    PullRequestActionRefusals.RevisionChanged,
                    "New commits arrived after you loaded the pull request. Review the new changes before you merge.",
                    Revision: revision));
        }

        var opened = await access.OpenAsync(caller.UserId!.Value, check.Token!.Id, ct).ConfigureAwait(false);
        if (opened is null)
        {
            var noToken = PullRequestWriteAccess.NoTokenRefusal(scope, PullRequestWritePurpose.Action);
            return this.Refuse(audit, MergeWording, new Refusal(noToken.Code, noToken.Message));
        }

        // The entry in the audit history of the tenant stands for the request, so ProPR writes it before the merge and
        // sends nothing when it cannot write it.
        if (merge!.BypassReason is { } reason)
        {
            try
            {
                await bypassAudit.RecordAsync(
                        new PullRequestPolicyBypass(
                            caller.UserId.Value,
                            scope.Location.ClientId,
                            scope.Location.ClientName,
                            provider,
                            identity.HostBaseUrl,
                            scope.Location.RepositoryPath,
                            identity.Number,
                            merge.HeadSha,
                            reason),
                        ct)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                LogBypassNotRecorded(logger, exception);
                return this.Refuse(
                    audit,
                    MergeWording,
                    new Refusal(
                        PullRequestActionRefusals.AuditUnavailable,
                        $"ProPR could not record the bypass of the branch policies in the audit history of the tenant, so it sent nothing to {ProviderName(provider)}. Try again."));
            }
        }

        PullRequestMergeResult result;
        try
        {
            result = await writer!.MergeAsync(scope.Target!, opened.Credential, merge, ct).ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception)
        {
            return await this.FailedAsync(audit, MergeWording, scope, opened.Stored, exception, ct).ConfigureAwait(false);
        }

        var outcome = result.Queued ? PullRequestActionOutcome.Queued : PullRequestActionOutcome.Merged;
        var mergedAt = clock.GetUtcNow();

        // The provider merged the pull request or queued its completion, so ProPR records the outcome before any further
        // work. The update of the index runs without the cancellation of the request: a caller who leaves after the merge
        // does not keep the list showing the pull request as open.
        if (audit is not null)
        {
            auditLog.PullRequestMerged(
                audit,
                new PullRequestMergeAudit(
                    merge.HeadSha, merge.Strategy, merge.Squash, merge.DeleteSourceBranch, merge.TransitionWorkItems, merge.BypassReason is not null),
                outcome);
        }

        if (!result.Queued)
        {
            try
            {
                await this.UpdateIndexStateAsync(scope, CodeReviewState.Merged, null, mergedAt, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogIndexUpdateFailed(logger, exception);
            }
        }

        // When a read afterwards fails, the answer stays a success without a state, so the caller does not merge a second
        // time.
        PullRequestViewState? state = null;
        PullRequestActionAccess? after = null;
        try
        {
            state = await content.AfterActionAsync(scope, ct).ConfigureAwait(false);
            after = await this.BuildAccessAsync(scope, check, writer, false, true, mayBypass, ct).ConfigureAwait(false);
            if (after.Readiness is { } current)
            {
                await this.UpdateIndexAsync(scope, current, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, exception);
        }

        return new PullRequestActionOutcome(null, null, outcome, state, after) { Note = result.Note };
    }

    /// <summary>Closes, reopens or publishes the pull request, or converts it to a draft, with the covering token of the user.</summary>
    /// <param name="caller">The user, whether the user may write in the client, and whether the user may bypass branch policies.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="action">
    ///     <see cref="PullRequestActions.Close" />, <see cref="PullRequestActions.Reopen" />, <see cref="PullRequestActions.Ready" />
    ///     or <see cref="PullRequestActions.Draft" />.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestActionOutcome?> ChangeStateAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string action,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        if (!StateChanges.TryGetValue(action, out var change))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "The action does not change the state of a pull request.");
        }

        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var provider = identity.Provider;
        var wording = change.Wording;
        var writer = this.WriterFor(provider);
        var check = await access.CheckAsync(caller.UserId, caller.MayWrite, scope, this.Supports(provider, writer), PullRequestWritePurpose.Action, ct)
            .ConfigureAwait(false);
        var audit = Audit(caller, scope, check.Token?.Id);
        if (check.Refusal is { } refused)
        {
            return this.Refuse(audit, wording, new Refusal(refused.Code, refused.Message));
        }

        if (!writer!.Capabilities.Actions.Contains(action))
        {
            return this.Refuse(
                audit,
                wording,
                new Refusal(
                    PullRequestActionRefusals.ActionUnsupported,
                    $"ProPR cannot take this action on {ProviderName(provider)}. Take it in {ProviderName(provider)}."));
        }

        // The state comes from the provider as it is now, so a pull request that someone else closed or merged since the
        // header read it is refused without a write.
        var overview = await content.ReadOverviewForWriteAsync(scope, ct).ConfigureAwait(false);
        if (overview is null)
        {
            return this.Refuse(
                audit,
                wording,
                new Refusal(PullRequestActionRefusals.NotLive, $"ProPR cannot read this pull request live now, so {wording.Gerund} is not possible."));
        }

        if (PullRequestActionCatalog.StateRefusal(action, overview.State) is { } stateRefusal)
        {
            // The stored readiness can still hold the earlier state, so the next read of the action access reads it again.
            // A failure to mark it leaves the refusal unchanged.
            try
            {
                await content.MarkReadinessStaleAsync(scope, ct).ConfigureAwait(false);
            }
            catch (Exception markFailure) when (!ct.IsCancellationRequested)
            {
                LogReadAgainFailed(logger, markFailure);
            }

            return this.Refuse(audit, wording, new Refusal(stateRefusal.Code, stateRefusal.Message, PullRequestState: overview.State));
        }

        // The GitHub node id of the pull request does not change, so the readiness in the temporary copy serves.
        PullRequestReadiness? readiness = null;
        if (change.ReadsReadiness)
        {
            readiness = (await content.ReadReadinessAsync(scope, false, ct).ConfigureAwait(false)).Readiness;
            if (readiness is null)
            {
                return this.Refuse(
                    audit,
                    wording,
                    new Refusal(PullRequestActionRefusals.NotLive, $"ProPR cannot read this pull request live now, so {wording.Gerund} is not possible."));
            }
        }

        var opened = await access.OpenAsync(caller.UserId!.Value, check.Token!.Id, ct).ConfigureAwait(false);
        if (opened is null)
        {
            var noToken = PullRequestWriteAccess.NoTokenRefusal(scope, PullRequestWritePurpose.Action);
            return this.Refuse(audit, wording, new Refusal(noToken.Code, noToken.Message));
        }

        string? title;
        try
        {
            title = await change.Write(writer, new StateChangeWrite(scope.Target!, opened.Credential, overview, readiness), ct).ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception)
        {
            return await this.FailedAsync(audit, wording, scope, opened.Stored, exception, ct).ConfigureAwait(false);
        }

        // The provider changed the state, so ProPR records it and writes it into the list without the cancellation of the
        // request, as after a merge.
        if (audit is not null)
        {
            auditLog.PullRequestStateChanged(audit, action);
        }

        var changedAt = clock.GetUtcNow();
        await this.TryUpdateIndexStateAsync(scope, change.State, title, changedAt).ConfigureAwait(false);

        PullRequestViewState? state = null;
        PullRequestActionAccess? after = null;
        try
        {
            state = await content.AfterActionAsync(scope, ct).ConfigureAwait(false);
            after = await this.BuildAccessAsync(scope, check, writer, false, true, caller.MayBypass, ct).ConfigureAwait(false);
            if (after.Readiness is { } current)
            {
                // A reopened draft stays a draft on every provider, which the readiness after the change shows.
                if (action == PullRequestActions.Reopen && current.State == CodeReviewState.Draft)
                {
                    await this.TryUpdateIndexStateAsync(scope, CodeReviewState.Draft, null, changedAt).ConfigureAwait(false);
                }

                await this.UpdateIndexAsync(scope, current, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, exception);
        }

        return new PullRequestActionOutcome(null, null, change.Outcome, state, after);
    }

    private async Task TryUpdateIndexStateAsync(PullRequestViewWriteScope scope, CodeReviewState state, string? title, DateTimeOffset at)
    {
        try
        {
            await this.UpdateIndexStateAsync(scope, state, title, at, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogIndexUpdateFailed(logger, exception);
        }
    }

    private async Task<PullRequestActionAccess> BuildAccessAsync(
        PullRequestViewWriteScope scope,
        PullRequestWriteCheck check,
        IPullRequestActionWriter? writer,
        bool fresh,
        bool readProvider,
        bool mayBypass,
        CancellationToken ct)
    {
        var provider = scope.Identity.Provider;
        var token = check.Token is { } chosen ? new PullRequestCommentToken(chosen.Id, chosen.DisplayName, chosen.AccountLogin) : null;
        PullRequestReadinessRead? read = null;
        if (readProvider && this.Supports(provider, writer) && scope.Target is not null)
        {
            read = await content.ReadReadinessAsync(scope, fresh, ct).ConfigureAwait(false);
        }

        // Without a readiness, ProPR cannot apply the rules of the provider, so the caller can take no action.
        var refusal = check.Refusal;
        if (refusal is null && read is { Readiness: null })
        {
            refusal = new PullRequestWriteRefusal(
                PullRequestActionRefusals.NotLive, "ProPR cannot read this pull request live now, so voting and changing it are not possible.");
        }

        var readiness = read?.Readiness;
        var account = check.Token?.AccountLogin;
        var isAuthor = readiness?.IsAuthor(account) ?? false;
        var currentVote = readiness?.VoteOf(account);
        var votes = refusal is not null || readiness is null
            ? PullRequestVoteCatalog.Unavailable(
                provider,
                refusal?.Code ?? PullRequestActionRefusals.NotLive,
                refusal?.Message ?? "ProPR did not read this pull request, so voting is not possible.")
            : PullRequestVoteCatalog.Entries(provider, readiness, currentVote, isAuthor)
                .Select(vote => vote.Available && !writer!.Capabilities.Votes.Contains(vote.Name)
                    ? vote with
                    {
                        Available = false,
                        Code = PullRequestActionRefusals.ActionUnsupported,
                        Message = $"ProPR cannot cast this vote on {ProviderName(provider)}.",
                    }
                    : vote)
                .ToList();
        var bypass = PullRequestActionCatalog.Bypass(writer?.Capabilities.BypassesPolicies == true, readiness, refusal, mayBypass, scope.Location.ClientName);
        var actions = refusal is not null || readiness is null
            ? PullRequestActionCatalog.Unavailable(
                provider,
                refusal?.Code ?? PullRequestActionRefusals.NotLive,
                refusal?.Message ?? "ProPR did not read this pull request, so changing it is not possible.")
            : PullRequestActionCatalog.Entries(provider, readiness, writer!.Capabilities.Actions, bypass);
        return new PullRequestActionAccess(provider, token, refusal, readiness, read?.ReadAt, read?.Failure, isAuthor, currentVote, votes, actions, bypass);
    }

    // Writes the reviewers of the readiness read after a vote into every stored copy of the pull request in the client,
    // so the list shows the vote before the next refresh. The copies of other clients change at their next refresh.
    private async Task UpdateIndexAsync(PullRequestViewWriteScope scope, PullRequestReadiness readiness, CancellationToken ct)
    {
        var identity = scope.Identity;
        var matches = await index.FindPullRequestAsync(
                [scope.Location.ClientId], identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number, ct)
            .ConfigureAwait(false);
        var reviewers = readiness.Reviewers
            .Select(reviewer => new PullRequestIndexReviewer(
                new PullRequestIndexPerson(reviewer.Login, reviewer.DisplayName ?? reviewer.Login), IndexVote(reviewer.Vote), reviewer.IsRequired))
            .ToList();
        foreach (var match in matches.Where(match => match.Entry is not null && match.Source.ClientId == scope.Location.ClientId))
        {
            await index.UpdateVotesAfterActionAsync(match.Source.Id, identity.Number, reviewers, ct).ConfigureAwait(false);
        }
    }

    // Writes the state after a merge or a change of state into every stored copy of the pull request in the client, so the
    // list shows the new state before the next refresh. A title, which the provider answered to a change of the draft
    // state, replaces the stored title, because Forgejo and GitLab mark a draft by a prefix of the title. The copies of
    // other clients change at their next refresh.
    private async Task UpdateIndexStateAsync(PullRequestViewWriteScope scope, CodeReviewState state, string? title, DateTimeOffset at, CancellationToken ct)
    {
        var identity = scope.Identity;
        var matches = await index.FindPullRequestAsync(
                [scope.Location.ClientId], identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number, ct)
            .ConfigureAwait(false);
        foreach (var match in matches.Where(match => match.Entry is not null && match.Source.ClientId == scope.Location.ClientId))
        {
            await index.UpdateStateAfterActionAsync(match.Source.Id, identity.Number, state, title, at, ct).ConfigureAwait(false);
        }
    }

    private async Task<PullRequestActionOutcome> FailedAsync(
        PullRequestActionAudit? audit,
        Wording wording,
        PullRequestViewWriteScope scope,
        StoredPersonalScmCredential stored,
        PullRequestWriteException exception,
        CancellationToken ct)
    {
        var provider = ProviderName(scope.Identity.Provider);
        var token = stored.Credential;
        LogActionFailed(logger, wording.Action, scope.Identity.Provider, exception.Failure, exception.ProviderStatus);
        Refusal refusal;
        switch (exception.Failure)
        {
            case PullRequestWriteFailure.TokenRefused:
                refusal = new Refusal(
                    PullRequestActionRefusals.TokenRefused,
                    await access.RecordRefusedAsync(stored, scope.Identity.Provider, ct).ConfigureAwait(false));
                break;
            case PullRequestWriteFailure.TokenPermission:
                refusal = new Refusal(PullRequestActionRefusals.TokenPermission, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.Throttled:
                var wait = exception.RetryAfter is { } after && after > TimeSpan.Zero ? after : TimeSpan.FromMinutes(1);
                refusal = new Refusal(
                    PullRequestActionRefusals.Throttled,
                    $"{provider} limits the requests of your account. Try again in {Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.",
                    exception.ProviderStatus,
                    wait);
                break;
            case PullRequestWriteFailure.NotFound:
                refusal = new Refusal(
                    PullRequestActionRefusals.TokenPermission,
                    $"{provider} did not find the pull request with your token {token.DisplayName}. Check that the token reaches the repository.",
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.SameAccountAsConnection:
                var sameAccount = PullRequestWriteAccess.SameAccountRefusal(token, scope, PullRequestWritePurpose.Action);
                refusal = new Refusal(sameAccount.Code, sameAccount.Message);
                break;
            case PullRequestWriteFailure.RevisionChanged:
                refusal = new Refusal(
                    PullRequestActionRefusals.RevisionChanged,
                    $"{provider} reports new commits on the pull request. {wording.ReviewNewChanges}",
                    exception.ProviderStatus,
                    Revision: await this.CurrentRevisionAsync(scope, ct).ConfigureAwait(false));
                break;
            case PullRequestWriteFailure.StateChanged:
                refusal = new Refusal(PullRequestActionRefusals.StateChanged, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.OwnPullRequest:
                refusal = new Refusal(PullRequestActionRefusals.OwnPullRequest, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.ActionUnsupported:
                refusal = new Refusal(PullRequestActionRefusals.ActionUnsupported, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.MergeBlocked or PullRequestWriteFailure.MergeConflict:
                refusal = await this.MergeRefusalAsync(scope, exception, ct).ConfigureAwait(false);
                break;
            case PullRequestWriteFailure.StrategyNotAllowed:
                refusal = new Refusal(PullRequestActionRefusals.StrategyNotAllowed, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.Rejected:
                refusal = new Refusal(PullRequestActionRefusals.WriteRefused, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.Unconfirmed:
                refusal = new Refusal(
                    PullRequestActionRefusals.WriteUnconfirmed,
                    $"{provider} did not confirm the {wording.Noun}. {wording.CheckBeforeRetry}",
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.ConnectionUnavailable:
                refusal = new Refusal(PullRequestActionRefusals.NotLive, $"ProPR cannot read this pull request live now, so {wording.Gerund} is not possible.");
                break;
            default:
                refusal = new Refusal(
                    PullRequestActionRefusals.ProviderUnavailable,
                    $"ProPR could not reach {provider}, and nothing was changed. Try again later.",
                    exception.ProviderStatus);
                break;
        }

        // The provider saw the pull request in another way than the readiness that ProPR checked, so the next read of the
        // vote menu reads the provider again.
        try
        {
            await content.MarkReadinessStaleAsync(scope, ct).ConfigureAwait(false);
        }
        catch (Exception markFailure) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, markFailure);
        }

        return this.Refuse(audit, wording, refusal);
    }

    // A merge that the provider refused for a reason of the pull request: ProPR reads the readiness again, so the answer
    // carries the reasons that block the merge now. A provider that answers a conflict in the same way as a blocked merge,
    // such as GitHub, shows the conflict in the readiness, so the answer then becomes merge_conflict.
    private async Task<Refusal> MergeRefusalAsync(PullRequestViewWriteScope scope, PullRequestWriteException exception, CancellationToken ct)
    {
        PullRequestReadiness? readiness = null;
        try
        {
            await content.MarkReadinessStaleAsync(scope, ct).ConfigureAwait(false);
            readiness = (await content.ReadReadinessAsync(scope, true, ct).ConfigureAwait(false)).Readiness;
        }
        catch (Exception readFailure) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, readFailure);
        }

        var provider = ProviderName(scope.Identity.Provider);
        if (exception.Failure == PullRequestWriteFailure.MergeConflict || readiness?.Mergeability == PullRequestMergeability.Conflicts)
        {
            return new Refusal(
                PullRequestActionRefusals.MergeConflict,
                exception.Failure == PullRequestWriteFailure.MergeConflict
                    ? exception.Message
                    : $"{provider} reports conflicts between the source and the target branch. Resolve them before you merge.",
                exception.ProviderStatus,
                Blockers: readiness?.Blockers);
        }

        return new Refusal(PullRequestActionRefusals.MergeBlocked, exception.Message, exception.ProviderStatus, Blockers: readiness?.Blockers);
    }

    // The current revision after a provider refused a vote because its head moved. A failed read answers without a
    // revision, and the caller loads the pull request again.
    private async Task<PullRequestViewRevision> CurrentRevisionAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        try
        {
            return await content.ReadRevisionForWriteAsync(scope, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogReadAgainFailed(logger, exception);
            return PullRequestViewRevision.None;
        }
    }

    private PullRequestActionOutcome Refuse(PullRequestActionAudit? audit, Wording wording, Refusal refusal)
    {
        if (audit is not null)
        {
            auditLog.PullRequestActionRefused(audit, wording.Action, refusal.Code);
        }

        return new PullRequestActionOutcome(
            refusal.Code,
            refusal.Message,
            null,
            null,
            null,
            refusal.RetryAfter,
            refusal.ProviderStatus,
            refusal.Revision,
            refusal.PullRequestState)
        {
            Blockers = refusal.Blockers,
        };
    }

    // ProPR offers votes on a provider when it reads the readiness there, the catalog names votes for it and a writer
    // casts them.
    private bool Supports(ScmProvider provider, IPullRequestActionWriter? writer) =>
        writer is not null && content.ReadsReadiness(provider) && PullRequestVoteCatalog.Offers(provider).Count > 0;

    private IPullRequestActionWriter? WriterFor(ScmProvider provider) => writers.FirstOrDefault(writer => writer.Provider == provider);

    private static PullRequestActionAudit? Audit(PullRequestCommentCaller caller, PullRequestViewWriteScope scope, Guid? credentialId) =>
        caller.UserId is { } userId
            ? new PullRequestActionAudit(
                userId,
                scope.Location.ClientId,
                credentialId,
                scope.Identity.Provider.ToString(),
                scope.Identity.HostBaseUrl,
                scope.Identity.RepositoryId,
                scope.Identity.Number)
            : null;

    // The vote of the list: a rejection counts as a change request, as the index readers store it.
    private static PullRequestVote IndexVote(string? vote) => vote switch
    {
        PullRequestVotes.Approve => PullRequestVote.Approved,
        PullRequestVotes.ApproveWithSuggestions => PullRequestVote.ApprovedWithSuggestions,
        PullRequestVotes.WaitForAuthor => PullRequestVote.WaitingForAuthor,
        PullRequestVotes.RequestChanges or PullRequestVotes.Reject => PullRequestVote.ChangesRequested,
        _ => PullRequestVote.None,
    };

    private static string ProviderName(ScmProvider provider) => PullRequestWriteAccess.ProviderName(provider);

    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FullCommitHash();

    [LoggerMessage(
        Level = LogLevel.Warning, Message = "A {Action} of a user on a {Provider} pull request failed: {Failure} (provider status {ProviderStatus}).")]
    private static partial void LogActionFailed(ILogger logger, string action, ScmProvider provider, PullRequestWriteFailure failure, int? providerStatus);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PR view could not read the pull request again after a vote or an action.")]
    private static partial void LogReadAgainFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ProPR could not write the state after a merge or a change of state into the pull request list; the next refresh writes it.")]
    private static partial void LogIndexUpdateFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error, Message = "ProPR could not record a bypass of branch policies in the audit history of the tenant, so it sent no merge.")]
    private static partial void LogBypassNotRecorded(ILogger logger, Exception exception);

    private sealed record Refusal(
        string Code,
        string Message,
        int? ProviderStatus = null,
        TimeSpan? RetryAfter = null,
        PullRequestViewRevision? Revision = null,
        CodeReviewState? PullRequestState = null,
        IReadOnlyList<PullRequestReadinessBlocker>? Blockers = null);

    // The words of the messages that the votes and the actions share.
    private sealed record Wording(string Action, string Noun, string Gerund, string ReviewNewChanges, string CheckBeforeRetry);

    // A change of the state of the pull request: the words of its messages, its outcome, the state that it leads to in
    // the pull request list, the request of the writer, which returns the title that the provider answered or null, and
    // whether the request needs the readiness of the pull request.
    private sealed record StateChange(
        Wording Wording,
        string Outcome,
        CodeReviewState State,
        Func<IPullRequestActionWriter, StateChangeWrite, CancellationToken, Task<string?>> Write,
        bool ReadsReadiness = false);

    // What the request of a state change gets: the pull request, the personal token, the overview that ProPR read from the
    // provider before the change, and the readiness when the change reads it.
    private sealed record StateChangeWrite(
        PullRequestViewTarget Target,
        ProviderWriteCredential Credential,
        PullRequestViewLiveOverview Overview,
        PullRequestReadiness? Readiness);
}
