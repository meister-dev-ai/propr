// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The actions of the PR view on a pull request, named after the state that they lead to.</summary>
public static class PullRequestActions
{
    /// <summary>The pull request is merged, or completed on Azure DevOps.</summary>
    public const string Merge = "merge";

    /// <summary>The pull request is closed without a merge, or abandoned on Azure DevOps.</summary>
    public const string Close = "close";

    /// <summary>A closed pull request is open again, or reactivated on Azure DevOps.</summary>
    public const string Reopen = "reopen";

    /// <summary>A draft is published and ready for review.</summary>
    public const string Ready = "ready";

    /// <summary>An open pull request becomes a draft.</summary>
    public const string Draft = "draft";

    /// <summary>Every action, in the order of the header of the PR view.</summary>
    public static IReadOnlyList<string> All { get; } = [Merge, Close, Reopen, Ready, Draft];
}

/// <summary>
///     The labels of the actions on each provider, the states in which a user can take them, and whether ProPR offers a
///     merge despite blocking branch policies.
/// </summary>
/// <remarks>
///     <para>
///         A merge needs an open pull request without a queued completion, without conflicts and without blockers. A
///         completion that only blocking Azure DevOps branch policies keep back stays available to a caller whom ProPR
///         offers the bypass. A close needs an open pull request or a draft, a reopening a closed pull request,
///         publishing a draft, and the conversion to a draft an open pull request that is not a draft. No provider
///         reopens a merged pull request.
///     </para>
///     <para>
///         ProPR offers the bypass of branch policies where the writer of the provider bypasses them, when a blocking
///         policy evaluation keeps the completion back and the caller holds a membership in the client with the role
///         Client administrator. The blockers of kind policy, approvals, checks, discussions and change request come
///         from such evaluations on Azure DevOps. Conflicts and a failed merge are no policy, so a bypass does not help
///         there.
///     </para>
/// </remarks>
public static class PullRequestActionCatalog
{
    // The labels are keyed by the provider enum, so the Application assembly holds no member named after a provider.
    private static readonly IReadOnlyDictionary<ScmProvider, IReadOnlyDictionary<string, string>> LabelsByProvider =
        new Dictionary<ScmProvider, IReadOnlyDictionary<string, string>>
        {
            [ScmProvider.AzureDevOps] = Labels("Complete", "Abandon", "Reactivate", "Publish", "Mark as draft"),
            [ScmProvider.GitHub] = Labels("Merge", "Close", "Reopen", "Ready for review", "Convert to draft"),
            [ScmProvider.GitLab] = Labels("Merge", "Close", "Reopen", "Mark as ready", "Mark as draft"),
            [ScmProvider.Forgejo] = Labels("Merge", "Close", "Reopen", "Mark as ready", "Mark as draft"),
        };

    private static readonly IReadOnlySet<string> PolicyKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        PullRequestBlockerKinds.Policy,
        PullRequestBlockerKinds.Approvals,
        PullRequestBlockerKinds.Checks,
        PullRequestBlockerKinds.Discussions,
        PullRequestBlockerKinds.ChangesRequested,
    };

    /// <summary>The label that the provider uses for the action, or null when ProPR offers no actions on the provider.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="action">A name of <see cref="PullRequestActions" />.</param>
    public static string? Label(ScmProvider provider, string action) =>
        LabelsByProvider.TryGetValue(provider, out var labels) && labels.TryGetValue(action, out var label) ? label : null;

    /// <summary>The actions of the provider, each unavailable for the same reason.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="code">The code of the refusal.</param>
    /// <param name="message">The message of the refusal.</param>
    public static IReadOnlyList<PullRequestActionEntry> Unavailable(ScmProvider provider, string code, string message) =>
        LabelsOf(provider).Select(entry => new PullRequestActionEntry(entry.Action, entry.Label, false, code, message)).ToList();

    /// <summary>The actions of the provider with their availability for a caller who passed the write access.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="readiness">The readiness of the pull request.</param>
    /// <param name="actions">The actions that the writer of the provider carries out, names of <see cref="PullRequestActions" />.</param>
    /// <param name="bypass">Whether ProPR offers the caller the bypass of branch policies, or null without such a bypass.</param>
    public static IReadOnlyList<PullRequestActionEntry> Entries(
        ScmProvider provider,
        PullRequestReadiness readiness,
        IReadOnlyCollection<string> actions,
        PullRequestBypassOffer? bypass)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        ArgumentNullException.ThrowIfNull(actions);
        return LabelsOf(provider)
            .Select(entry =>
            {
                var refusal = !actions.Contains(entry.Action)
                    ? new PullRequestWriteRefusal(
                        PullRequestActionRefusals.ActionUnsupported,
                        $"ProPR cannot take this action on {ProviderName(provider)}. Take it in {ProviderName(provider)}.")
                    : entry.Action == PullRequestActions.Merge
                        ? MergeRefusal(provider, readiness, bypass)
                        : StateRefusal(entry.Action, readiness.State);
                return refusal is null
                    ? new PullRequestActionEntry(entry.Action, entry.Label, true, null, Note(provider, entry.Action, readiness, bypass))
                    : new PullRequestActionEntry(entry.Action, entry.Label, false, refusal.Code, refusal.Message);
            })
            .ToList();
    }

    /// <summary>
    ///     Why the state of the pull request does not allow the action, or null when it does. The code is
    ///     <see cref="PullRequestActionRefusals.StateChanged" />.
    /// </summary>
    /// <param name="action">A name of <see cref="PullRequestActions" /> other than <see cref="PullRequestActions.Merge" />.</param>
    /// <param name="state">The state of the pull request.</param>
    public static PullRequestWriteRefusal? StateRefusal(string action, CodeReviewState state)
    {
        var message = (action, state) switch
        {
            (PullRequestActions.Close, CodeReviewState.Merged) => "This pull request is merged, so it cannot be closed.",
            (PullRequestActions.Close, CodeReviewState.Closed) => "This pull request is already closed.",
            (PullRequestActions.Reopen, CodeReviewState.Merged) => "This pull request is merged, and a merged pull request cannot be reopened.",
            (PullRequestActions.Reopen, CodeReviewState.Open or CodeReviewState.Draft) => "This pull request is open.",
            (PullRequestActions.Ready, CodeReviewState.Open) => "This pull request is not a draft.",
            (PullRequestActions.Ready, CodeReviewState.Closed) => "This pull request is closed. Reopen it before you publish it.",
            (PullRequestActions.Draft, CodeReviewState.Draft) => "This pull request is already a draft.",
            (PullRequestActions.Draft, CodeReviewState.Closed) => "This pull request is closed. Reopen it before you convert it to a draft.",
            (PullRequestActions.Ready or PullRequestActions.Draft, CodeReviewState.Merged) => "This pull request is merged.",
            _ => null,
        };
        return message is null ? null : new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, message);
    }

    /// <summary>
    ///     Why the state of the pull request does not allow a merge, or null when it does: a merged, closed or draft pull
    ///     request answers <see cref="PullRequestActionRefusals.StateChanged" />, because every provider refuses the merge of
    ///     a draft, and a queued completion <see cref="PullRequestActionRefusals.CompletionQueued" />.
    /// </summary>
    /// <param name="readiness">The readiness of the pull request.</param>
    public static PullRequestWriteRefusal? MergeStateRefusal(PullRequestReadiness readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        return readiness.State switch
        {
            CodeReviewState.Merged => new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, "This pull request is already merged."),
            CodeReviewState.Closed => new PullRequestWriteRefusal(
                PullRequestActionRefusals.StateChanged, "This pull request is closed. Reopen it before you merge it."),
            CodeReviewState.Draft => new PullRequestWriteRefusal(
                PullRequestActionRefusals.StateChanged, "This pull request is a draft. Publish it before you merge it."),
            _ when readiness.CompletionQueued => new PullRequestWriteRefusal(
                PullRequestActionRefusals.CompletionQueued,
                "The completion of this pull request is already queued. Wait until the provider completes it, or cancel the completion at the provider."),
            _ => null,
        };
    }

    /// <summary>Whether ProPR offers the caller a merge despite blocking branch policies, with the reason when not.</summary>
    /// <param name="bypassesPolicies">Whether the writer of the provider bypasses branch policies; null is returned when not.</param>
    /// <param name="readiness">The readiness of the pull request, or null when ProPR has none.</param>
    /// <param name="refusal">The refusal of the write access, or null when the caller passed it.</param>
    /// <param name="mayBypass">Whether the caller holds a membership in the client with the role Client administrator.</param>
    /// <param name="clientName">The name of the client, for the message of a missing membership.</param>
    public static PullRequestBypassOffer? Bypass(
        bool bypassesPolicies,
        PullRequestReadiness? readiness,
        PullRequestWriteRefusal? refusal,
        bool mayBypass,
        string clientName)
    {
        if (!bypassesPolicies)
        {
            return null;
        }

        if (refusal is not null)
        {
            return new PullRequestBypassOffer(false, refusal.Code, refusal.Message);
        }

        if (readiness is null)
        {
            return new PullRequestBypassOffer(
                false, PullRequestActionRefusals.NotLive, "ProPR did not read this pull request, so it cannot tell whether a branch policy blocks it.");
        }

        if (MergeStateRefusal(readiness) is { } state)
        {
            return new PullRequestBypassOffer(false, state.Code, state.Message);
        }

        if (readiness.Mergeability == PullRequestMergeability.Conflicts)
        {
            return new PullRequestBypassOffer(
                false,
                PullRequestActionRefusals.MergeConflict,
                "The source and the target branch have conflicts, which a bypass of branch policies does not resolve.");
        }

        if (!readiness.Blockers.Any(IsPolicyBlocker))
        {
            return new PullRequestBypassOffer(
                false, PullRequestActionRefusals.NoBlockingPolicy, "No branch policy blocks the completion, so it needs no bypass.");
        }

        // A blocker outside the branch policies, such as a failed merge, keeps the completion back also with a bypass.
        var others = readiness.Blockers.Where(blocker => !IsPolicyBlocker(blocker)).Select(blocker => blocker.Name).ToList();
        if (others.Count > 0)
        {
            return new PullRequestBypassOffer(
                false,
                PullRequestActionRefusals.MergeBlocked,
                $"A bypass of branch policies does not complete the pull request, because a reason outside the branch policies keeps it back: {string.Join("; ", others)}.");
        }

        return mayBypass
            ? new PullRequestBypassOffer(true, null, null)
            : new PullRequestBypassOffer(
                false,
                PullRequestActionRefusals.BypassRole,
                $"Bypassing branch policies needs your membership in {clientName} with the role Client administrator.");
    }

    // A merge needs the state of a merge, no conflicts and no blockers. A caller with the bypass can complete a pull
    // request that only blocking branch policies keep back.
    private static PullRequestWriteRefusal? MergeRefusal(ScmProvider provider, PullRequestReadiness readiness, PullRequestBypassOffer? bypass)
    {
        if (PullRequestMergeCatalog.Strategies(provider).Count == 0)
        {
            return new PullRequestWriteRefusal(PullRequestActionRefusals.ActionUnsupported, $"ProPR does not merge pull requests on {ProviderName(provider)}.");
        }

        if (MergeStateRefusal(readiness) is { } state)
        {
            return state;
        }

        return readiness.Mergeability switch
        {
            PullRequestMergeability.Conflicts => new PullRequestWriteRefusal(
                PullRequestActionRefusals.MergeConflict,
                $"{ProviderName(provider)} reports conflicts between the source and the target branch. Resolve them before you merge."),
            PullRequestMergeability.Blocked when !BypassClears(readiness, bypass) => new PullRequestWriteRefusal(
                PullRequestActionRefusals.MergeBlocked,
                readiness.Blockers.Count == 0
                    ? $"{ProviderName(provider)} does not merge the pull request now."
                    : $"{ProviderName(provider)} does not merge the pull request now: {string.Join("; ", readiness.Blockers.Select(blocker => blocker.Name))}."),
            _ => null,
        };
    }

    // The note of an available action: the bypass that clears a blocked completion, the votes that Azure DevOps removes
    // from a new draft, and the title that ProPR changes on Forgejo, which marks a draft by a prefix of the title.
    private static string? Note(ScmProvider provider, string action, PullRequestReadiness readiness, PullRequestBypassOffer? bypass) =>
        (provider, action) switch
        {
            (_, PullRequestActions.Merge) when readiness.Mergeability == PullRequestMergeability.Blocked && BypassClears(readiness, bypass) =>
                "Blocking branch policies keep the completion back. You can complete the pull request with a bypass of the branch policies and a reason.",
            (ScmProvider.AzureDevOps, PullRequestActions.Draft) => "Azure DevOps removes all votes of the pull request when it becomes a draft.",
            (ScmProvider.Forgejo, PullRequestActions.Ready or PullRequestActions.Draft) =>
                "Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.",
            _ => null,
        };

    // The bypass clears a blocked completion when ProPR offers it and every blocker comes from a branch policy.
    private static bool BypassClears(PullRequestReadiness readiness, PullRequestBypassOffer? bypass) =>
        bypass is { Available: true } && readiness.Blockers.Count > 0 && readiness.Blockers.All(IsPolicyBlocker);

    private static bool IsPolicyBlocker(PullRequestReadinessBlocker blocker) => PolicyKinds.Contains(blocker.Kind);

    private static IEnumerable<(string Action, string Label)> LabelsOf(ScmProvider provider) =>
        LabelsByProvider.TryGetValue(provider, out var labels)
            ? PullRequestActions.All.Where(labels.ContainsKey).Select(action => (action, labels[action]))
            : [];

    private static IReadOnlyDictionary<string, string> Labels(string merge, string close, string reopen, string ready, string draft) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PullRequestActions.Merge] = merge,
            [PullRequestActions.Close] = close,
            [PullRequestActions.Reopen] = reopen,
            [PullRequestActions.Ready] = ready,
            [PullRequestActions.Draft] = draft,
        };

    private static string ProviderName(ScmProvider provider) => PullRequestWriteAccess.ProviderName(provider);
}
