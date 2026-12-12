// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;

/// <summary>The checkouts of single commits, which share the mirrors with the review workspaces.</summary>
internal sealed partial class GitReviewRepositoryWorkspaceManager : IRepositoryCheckouts
{
    private const string HeadReference = "HEAD";
    private const string BranchPrefix = "refs/heads/";

    /// <summary>The file that marks a checkout as complete. A preparation that stopped early leaves a checkout without it.</summary>
    private const string CompleteFileName = "complete";

    /// <inheritdoc />
    public async Task<(RepositoryCheckoutTarget? Target, RepositoryCheckoutFailure? Failure)> ResolveAsync(
        RepositoryCheckoutRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            Directory.CreateDirectory(options.Value.RootPath);
            var remote = await remoteResolver.ResolveAsync(ToRemoteRequest(request, string.Empty), ct);
            var readsSourceBranch = request.PullRequestNumber is not null && remote.FetchRefSpecs.Count == 0
                                                                          && !string.IsNullOrWhiteSpace(request.PullRequestSourceBranch);
            if (readsSourceBranch)
            {
                remote = await remoteResolver.ResolveAsync(ToRemoteRequest(request, request.PullRequestSourceBranch), ct);
            }

            if (!remote.SupportsLocalFetch)
            {
                return (null, RepositoryCheckoutFailure.Unsupported);
            }

            var egress = await outboundHostGuard.CheckAsync(remote.RemoteUrl, ct);
            if (egress.RefusalReason is not null)
            {
                return (null, RepositoryCheckoutFailure.Blocked);
            }

            var reference = request.PullRequestNumber is not null ? SourceOf(remote.FetchRefSpecs.FirstOrDefault())
                : string.IsNullOrWhiteSpace(request.Branch) ? HeadReference
                : BranchPrefix + WithoutBranchPrefix(request.Branch.Trim());
            if (reference is null)
            {
                return (null, RepositoryCheckoutFailure.ReferenceNotFound);
            }

            var transportArguments = BuildTransportArguments(remote.RemoteUrl, egress.ApprovedAddresses);
            var listed = await gitCommandRunner.RunAsync(
                options.Value.RootPath,
                [.. transportArguments, "ls-remote", "--symref", remote.RemoteUrl, reference],
                BuildAuthEnvironment(remote.AuthorizationHeader),
                ct);
            listed.EnsureSuccess("read the references of the remote", "git ls-remote --symref <remote> <reference>");

            var (commit, resolved) = ParseReferences(listed.StandardOutput, reference);
            if (commit is null || resolved is null
                               || (readsSourceBranch && request.PullRequestHead is { } head &&
                                   !string.Equals(commit, head, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, RepositoryCheckoutFailure.ReferenceNotFound);
            }

            var branch = resolved.StartsWith(BranchPrefix, StringComparison.Ordinal) ? WithoutBranchPrefix(resolved) : null;
            var refSpec = branch is null
                ? remote.FetchRefSpecs[0]
                : $"+{resolved}:refs/remotes/origin/{branch}";
            return (
                new RepositoryCheckoutTarget(
                    request,
                    remote with { FetchRefSpecs = [refSpec] },
                    transportArguments,
                    commit,
                    branch,
                    Path.GetFullPath(
                        Path.Combine(
                            options.Value.RootPath,
                            ReviewWorkspaceCleanupService.CheckoutsDirectoryName,
                            ComputeStableKey($"{remote.RepositoryKey}:{commit}")))),
                null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not resolve a reference of repository {RepositoryId} for a checkout.", request.Repository.ExternalRepositoryId);
            return (null, RepositoryCheckoutFailure.Failed);
        }
    }

    /// <inheritdoc />
    public async Task<RepositoryCheckout?> TryOpenAsync(RepositoryCheckoutTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var mirrorPath = this.GetMirrorPath(target.Remote);
        using var mirrorHold = cleanupService.HoldForPreparation(mirrorPath);
        using var checkoutHold = cleanupService.HoldForPreparation(target.Path);
        try
        {
            if (!await this.IsCompleteAsync(target, mirrorPath, ct))
            {
                return null;
            }
        }
        catch (ReviewRepositorySizeExceededException)
        {
            // The preparation reports the limit.
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.Empty,
            Path.GetFileName(target.Path),
            mirrorPath,
            SourcePathOf(target),
            target.CommitSha,
            target.CommitSha,
            target.CommitSha,
            now,
            now,
            "Active");
        cleanupService.RegisterLease(lease);
        return new RepositoryCheckout(
            new GitReviewRepositoryWorkspace(lease, gitCommandRunner, logger, cleanupService, BuildAuthEnvironment(target.Remote.AuthorizationHeader)),
            cleanupService,
            target.Path);
    }

    /// <inheritdoc />
    public async Task<RepositoryCheckoutFailure?> PrepareAsync(RepositoryCheckoutTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            await cleanupService.RunCleanupAsync(ct);

            // The same order as for a review workspace: first a slot, then the lock of the mirror.
            using var preparationSlot = await preparationThrottle.EnterAsync(ct);
            var mirrorLock = MirrorLocks.GetOrAdd(target.Remote.RepositoryKey, _ => new SemaphoreSlim(1, 1));
            await mirrorLock.WaitAsync(ct);
            try
            {
                using var mirrorHold = cleanupService.HoldForPreparation(this.GetMirrorPath(target.Remote));
                using var checkoutHold = cleanupService.HoldForPreparation(target.Path);
                return await this.IsCompleteAsync(target, this.GetMirrorPath(target.Remote), ct) ? null : await this.WriteCheckoutAsync(target, ct);
            }
            finally
            {
                mirrorLock.Release();
            }
        }
        catch (ReviewRepositorySizeExceededException ex)
        {
            logger.LogInformation(
                "Stopped a checkout of repository {RepositoryId}: the repository reached {MeasuredMegabytes} MB and the client's limit is {LimitMegabytes} MB.",
                target.Request.Repository.ExternalRepositoryId,
                ex.MeasuredMegabytes,
                ex.LimitMegabytes);
            return RepositoryCheckoutFailure.TooLarge;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to write a checkout of repository {RepositoryId}.", target.Request.Repository.ExternalRepositoryId);
            return RepositoryCheckoutFailure.Failed;
        }
    }

    private async Task<RepositoryCheckoutFailure?> WriteCheckoutAsync(RepositoryCheckoutTarget target, CancellationToken ct)
    {
        var mirrorPath = await this.PrepareMirrorAsync(target.Remote, target.TransportArguments, target.Request.MaxRepositoryMegabytes, ct);
        var commit = await gitCommandRunner.RunAsync(mirrorPath, ["rev-parse", "--verify", "--quiet", $"{target.CommitSha}^{{commit}}"], null, ct);
        if (commit.ExitCode != 0)
        {
            return RepositoryCheckoutFailure.CommitReplaced;
        }

        if (Directory.Exists(target.Path))
        {
            Directory.Delete(target.Path, true);
        }

        Directory.CreateDirectory(target.Path);
        await this.PruneWorktreesAsync(mirrorPath, ct);
        try
        {
            await this.CreateWorktreeAsync(
                mirrorPath,
                SourcePathOf(target),
                target.CommitSha,
                BuildAuthEnvironment(target.Remote.AuthorizationHeader),
                target.TransportArguments,
                target.Request.MaxRepositoryMegabytes,
                ct);
            await File.WriteAllTextAsync(Path.Combine(target.Path, CompleteFileName), string.Empty, ct);
            return null;
        }
        catch
        {
            DeleteDirectory(target.Path, logger);
            throw;
        }
    }

    // A cleanup sweep can remove the mirror of an idle checkout, and a review can create the mirror again. The file list comes
    // from the mirror, and git keeps the commit in the mirror during a repack only while the mirror lists the checkout as a
    // worktree. Git reads the head of the checkout through this entry, so a checkout without the entry counts as incomplete.
    private async Task<bool> IsCompleteAsync(RepositoryCheckoutTarget target, string mirrorPath, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(target.Path, CompleteFileName)) || !Directory.Exists(SourcePathOf(target)) || !Directory.Exists(mirrorPath))
        {
            return false;
        }

        // A client with a lower limit must not read a repository that a client with a higher limit fetched.
        if (target.Request.MaxRepositoryMegabytes is { } limit)
        {
            ReviewRepositorySizeWatchdog.ThrowIfDirectoryPassesBound(mirrorPath, limit, FetchStage);
            ReviewRepositorySizeWatchdog.ThrowIfDirectoryPassesBound(SourcePathOf(target), limit, CheckoutStage);
        }

        var head = await gitCommandRunner.RunAsync(SourcePathOf(target), ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], null, ct);
        return head.ExitCode == 0 && head.StandardOutput.Trim() == target.CommitSha;
    }

    // The answer of ls-remote holds "ref: <target>\tHEAD" for a symbolic reference and "<commit>\t<reference>" for each
    // reference that matches the requested one as a pattern. Only the line with the exact name counts, because the model
    // chooses the name and can write a wildcard or the end of another name.
    private static (string? Commit, string? Reference) ParseReferences(string output, string reference)
    {
        string? commit = null;
        var resolved = reference == HeadReference ? null : reference;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('\t', 2);
            if (fields.Length != 2 || fields[1] != reference)
            {
                continue;
            }

            if (fields[0].StartsWith("ref: ", StringComparison.Ordinal))
            {
                resolved = fields[0]["ref: ".Length..].Trim();
            }
            else
            {
                commit = fields[0];
            }
        }

        return (commit, resolved);
    }

    // The providers build the address, the credentials and the reference of a pull request from the request of a review. The
    // revision of that request is not part of any of them.
    private static ReviewRepositoryWorkspaceRequest ToRemoteRequest(RepositoryCheckoutRequest request, string sourceBranch) =>
        new(
            Guid.Empty,
            request.ClientId,
            request.Repository.Host.Provider,
            request.ProviderScopePath,
            request.Repository,
            request.PullRequestNumber ?? 0,
            new ReviewRevision(HeadReference, HeadReference, null, null, null),
            sourceBranch,
            string.Empty);

    private static string SourcePathOf(RepositoryCheckoutTarget target) => Path.Combine(target.Path, "source");

    private static string? SourceOf(string? refSpec) => refSpec?.TrimStart('+').Split(':')[0];

    private static string WithoutBranchPrefix(string branch) =>
        branch.StartsWith(BranchPrefix, StringComparison.Ordinal) ? branch[BranchPrefix.Length..] : branch;
}
