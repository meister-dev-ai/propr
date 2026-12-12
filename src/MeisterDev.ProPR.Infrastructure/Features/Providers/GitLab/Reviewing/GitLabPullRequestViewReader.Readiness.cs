// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <remarks>
///     <para>
///         The readiness comes from the merge request, its reviewers with their review states, its approvals and the merge
///         settings of the project, all read with the connection. A reviewer votes by approving or by requesting changes;
///         an approver who is not a reviewer counts as a reviewer who approved.
///     </para>
///     <para>
///         GitLab reports the first reason that blocks a merge as <c>detailed_merge_status</c>, so the readiness names one
///         blocker at a time. Whether the author may approve is a setting of the approval rules of the project, which
///         GitLab serves only in the tiers with approval rules; without it the readiness leaves the question open.
///     </para>
/// </remarks>
internal sealed partial class GitLabPullRequestViewReader : IPullRequestReadinessReader
{
    /// <inheritdoc />
    public async Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var mergeRequest = await this.ReadMergeRequestAsync(connection, host, target, ct).ConfigureAwait(false);
            var number = target.Number.ToString(CultureInfo.InvariantCulture);
            var reviewers = await this.ReadJsonAsync<IReadOnlyList<ReviewerResponse>>(
                    connection, host, $"{ProjectPath(target)}/merge_requests/{number}/reviewers", "the reviewers of the merge request", ct)
                .ConfigureAwait(false);
            var approvals = await this.ReadJsonAsync<ApprovalsResponse>(
                    connection, host, $"{ProjectPath(target)}/merge_requests/{number}/approvals", "the approvals of the merge request", ct)
                .ConfigureAwait(false);
            var project = await this.ReadJsonAsync<ProjectSettingsResponse>(connection, host, ProjectPath(target), "the project", ct)
                .ConfigureAwait(false);
            var authorApproval = await this.ReadAuthorApprovalAsync(connection, host, target, ct).ConfigureAwait(false);

            var state = MapState(mergeRequest.State, mergeRequest.Draft || mergeRequest.WorkInProgress);
            var blockers = new List<PullRequestReadinessBlocker>();
            var mergeability = state is CodeReviewState.Open or CodeReviewState.Draft
                ? Mergeability(mergeRequest.DetailedMergeStatus, approvals, blockers)
                : PullRequestMergeability.Unknown;
            var sourceIsFork = mergeRequest.SourceProjectId is > 0 && mergeRequest.TargetProjectId is > 0 &&
                               mergeRequest.SourceProjectId != mergeRequest.TargetProjectId;
            return new PullRequestReadiness(
                state,
                new PullRequestViewRevision(mergeRequest.DiffRefs?.HeadSha ?? mergeRequest.Sha, mergeRequest.DiffRefs?.BaseSha),
                string.IsNullOrWhiteSpace(mergeRequest.Author?.Username) ? null : mergeRequest.Author.Username.Trim(),
                ReadinessReviewers(reviewers, approvals),
                mergeability,
                blockers,
                MergeOptions(project, mergeRequest, sourceIsFork))
            {
                SourceIsFork = sourceIsFork,
                AuthorApprovalCounts = authorApproval,
            };
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    // The reviewers in the order of GitLab, then the approvers who are not reviewers.
    private static List<PullRequestReadinessReviewer> ReadinessReviewers(IReadOnlyList<ReviewerResponse> reviewers, ApprovalsResponse approvals)
    {
        var result = new List<PullRequestReadinessReviewer>();
        var approvers = (approvals.ApprovedBy ?? [])
            .Select(approval => approval.User?.Username?.Trim())
            .OfType<string>()
            .Where(login => login.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reviewer in reviewers)
        {
            var login = reviewer.User?.Username?.Trim();
            if (string.IsNullOrEmpty(login) || result.Exists(known => string.Equals(known.Login, login, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var vote = reviewer.State?.Trim().ToLowerInvariant() switch
            {
                "requested_changes" => PullRequestVotes.RequestChanges,
                _ when approvers.Contains(login) => PullRequestVotes.Approve,
                "approved" => PullRequestVotes.Approve,
                _ => null,
            };
            result.Add(new PullRequestReadinessReviewer(login, Name(reviewer.User?.Name, login), vote));
        }

        foreach (var approval in approvals.ApprovedBy ?? [])
        {
            var login = approval.User?.Username?.Trim();
            if (!string.IsNullOrEmpty(login) && !result.Exists(known => string.Equals(known.Login, login, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new PullRequestReadinessReviewer(login, Name(approval.User?.Name, login), PullRequestVotes.Approve));
            }
        }

        return result;
    }

    private static string? Name(string? name, string login) => string.IsNullOrWhiteSpace(name) ? login : name.Trim();

    private static PullRequestMergeability Mergeability(string? status, ApprovalsResponse approvals, List<PullRequestReadinessBlocker> blockers)
    {
        var normalized = status?.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "mergeable":
                return PullRequestMergeability.Mergeable;
            case null or "" or "checking" or "unchecked" or "preparing" or "approvals_syncing":
                return PullRequestMergeability.Checking;
            case "not_open":
                return PullRequestMergeability.Unknown;
            case "conflict":
                blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Conflicts, "The source branch has conflicts with the target branch."));
                return PullRequestMergeability.Conflicts;
        }

        blockers.Add(
            normalized switch
            {
                "need_rebase" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Behind, "The source branch needs a rebase."),
                "draft_status" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The merge request is a draft."),
                "not_approved" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, ApprovalsText(approvals)),
                "requested_changes" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.ChangesRequested, "A reviewer requested changes"),
                "discussions_not_resolved" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Discussions, "Discussions are not resolved"),
                "ci_must_pass" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "The pipeline must succeed", "failed"),
                "ci_still_running" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "The pipeline is still running", "running"),
                "status_checks_must_pass" => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "External status checks must pass"),
                _ => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Other, "GitLab blocks the merge", normalized),
            });
        return PullRequestMergeability.Blocked;
    }

    private static string ApprovalsText(ApprovalsResponse approvals)
    {
        if (approvals.ApprovalsRequired is > 0 and var required && approvals.ApprovalsLeft is >= 0 and var left)
        {
            var given = Math.Max(0, required - left);
            return $"{given.ToString(CultureInfo.InvariantCulture)} of {required.ToString(CultureInfo.InvariantCulture)} required approvals";
        }

        return "Required approvals are missing";
    }

    // GitLab merges with the one method of the project and squashes as its squash setting allows.
    private static PullRequestMergeOptions MergeOptions(ProjectSettingsResponse project, MergeRequestResponse mergeRequest, bool sourceIsFork)
    {
        var method = project.MergeMethod?.Trim().ToLowerInvariant();
        var strategy = method switch
        {
            "merge" => new PullRequestMergeStrategy("merge", "Merge commit"),
            "rebase_merge" => new PullRequestMergeStrategy("rebase_merge", "Merge commit with semi-linear history"),
            "ff" => new PullRequestMergeStrategy("ff", "Fast-forward merge"),
            _ => null,
        };
        var squash = project.SquashOption?.Trim().ToLowerInvariant() switch
        {
            "never" => new PullRequestSquashOption(PullRequestSquashMode.Never, false),
            "always" => new PullRequestSquashOption(PullRequestSquashMode.Always, true),
            "default_on" => new PullRequestSquashOption(PullRequestSquashMode.Optional, true),
            _ => new PullRequestSquashOption(PullRequestSquashMode.Optional, false),
        };
        // The API reference of GitLab describes force_remove_source_branch as a project setting, but GitLab stores in it the
        // option "Delete source branch" of the merge request, taken from remove_source_branch or from the project default
        // when the merge request was created. should_remove_source_branch holds the choice of a merge or an automatic merge
        // that was requested. GitLab deletes the branch when either is set, and no project setting forces the deletion, so
        // the option stays changeable.
        var deleteDefault = mergeRequest.ShouldRemoveSourceBranch == true ||
                            (mergeRequest.ForceRemoveSourceBranch ?? project.RemoveSourceBranchAfterMerge ?? false);
        return new PullRequestMergeOptions(
            strategy is null ? [] : [strategy],
            strategy?.Name,
            squash,
            new PullRequestBranchDeletion(!sourceIsFork, !sourceIsFork && deleteDefault, false),
            TakesMessage: true,
            TransitionWorkItems: false,
            strategy is null ? "ProPR could not read the merge method of the project." : null);
    }

    // The approval settings of the project exist only in the tiers with approval rules. Without them, or when GitLab
    // refuses the read to the connection, ProPR cannot tell whether the author may approve.
    private async Task<bool?> ReadAuthorApprovalAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{ProjectPath(target)}/approvals"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }

        EnsureSuccess(response, "the approval settings of the project");
        var settings = await response.Content.ReadFromJsonAsync<ApprovalSettingsResponse>(ct).ConfigureAwait(false);
        return settings?.MergeRequestsAuthorApproval;
    }

    private async Task<T> ReadJsonAsync<T>(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        string path,
        string subject,
        CancellationToken ct)
        where T : class
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(GitLabConnectionVerifier.BuildApiUri(host, path), connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, subject);
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false)
               ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, $"GitLab returned an empty answer for {subject}.");
    }

    private sealed record ReviewerResponse(
        [property: JsonPropertyName("user")] AuthorResponse? User,
        [property: JsonPropertyName("state")] string? State);

    private sealed record ApprovalsResponse(
        [property: JsonPropertyName("approved_by")]
        IReadOnlyList<ApproverResponse>? ApprovedBy,
        [property: JsonPropertyName("approvals_required")]
        int? ApprovalsRequired,
        [property: JsonPropertyName("approvals_left")]
        int? ApprovalsLeft);

    private sealed record ApproverResponse([property: JsonPropertyName("user")] AuthorResponse? User);

    private sealed record ProjectSettingsResponse(
        [property: JsonPropertyName("merge_method")]
        string? MergeMethod,
        [property: JsonPropertyName("squash_option")]
        string? SquashOption,
        [property: JsonPropertyName("remove_source_branch_after_merge")]
        bool? RemoveSourceBranchAfterMerge);

    private sealed record ApprovalSettingsResponse(
        [property: JsonPropertyName("merge_requests_author_approval")]
        bool? MergeRequestsAuthorApproval);
}
