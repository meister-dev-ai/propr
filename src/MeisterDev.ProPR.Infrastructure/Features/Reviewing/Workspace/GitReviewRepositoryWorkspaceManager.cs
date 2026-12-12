// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Infrastructure.Egress;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;

internal sealed partial class GitReviewRepositoryWorkspaceManager(
    IOptions<ReviewWorkspaceOptions> options,
    IReviewWorkspaceRemoteResolver remoteResolver,
    GitCommandRunner gitCommandRunner,
    ReviewWorkspaceCleanupService cleanupService,
    ReviewWorkspacePreparationThrottle preparationThrottle,
    OutboundHostGuard outboundHostGuard,
    ILogger<GitReviewRepositoryWorkspaceManager> logger) : IReviewRepositoryWorkspaceManager
{
    /// <summary>
    ///     Packfile count at which a mirror is repacked. Matches git's own <c>gc.autoPackLimit</c> default, so
    ///     this only ever fires where git's automatic maintenance was expected to and did not.
    /// </summary>
    private const int MaxPackFilesBeforeRepack = 50;

    /// <summary>The preparation step that transfers the repository into the mirror.</summary>
    private const string FetchStage = "fetch";

    /// <summary>The preparation step that writes the reviewed revision into this job's own checkout.</summary>
    private const string CheckoutStage = "checkout";

    /// <summary>The failure code a caller turns into the client's repository-size admission refusal.</summary>
    private const string RepositoryOverSizeLimitCode = "repository_over_size_limit";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MirrorLocks = new(StringComparer.Ordinal);

    /// <summary>
    ///     How long the repository-size watch waits between two measurements of the directory git is writing
    ///     into. One second in the composition: it bounds how far past the bound a transfer can get without
    ///     measuring a large directory often enough to compete with git for the disk. A test shortens it so
    ///     several samples fall inside a command that runs for a fraction of a second.
    /// </summary>
    internal TimeSpan SizeSamplingInterval { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<ReviewRepositoryWorkspacePreparationResult> PrepareAsync(
        ReviewRepositoryWorkspaceRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            Directory.CreateDirectory(options.Value.RootPath);
            await cleanupService.RunCleanupAsync(ct);

            var remote = await remoteResolver.ResolveAsync(request, ct);
            if (!remote.SupportsLocalFetch)
            {
                return Fail("remote_resolution", "unsupported_auth_mode", "The configured SCM authentication mode does not support local git fetch.", false);
            }

            // git opens its own sockets, so the address behind the remote is classified here before it starts.
            // Reported as a failure on the job, because an operator has to change the connection or the
            // installation setting for the job to run at all, and a retry changes neither.
            var egress = await outboundHostGuard.CheckAsync(remote.RemoteUrl, ct);
            if (egress.RefusalReason is not null)
            {
                return Fail("remote_resolution", "blocked_egress_address", egress.RefusalReason, false);
            }

            var transportArguments = BuildTransportArguments(remote.RemoteUrl, egress.ApprovedAddresses);

            // The throttle bounds simultaneous checkouts across all repositories; the mirror lock keeps two
            // preparations out of one mirror. Always in this order, so the per-repository lock is never held
            // while waiting for a slot.
            using var preparationSlot = await preparationThrottle.EnterAsync(ct);
            var mirrorLock = MirrorLocks.GetOrAdd(remote.RepositoryKey, _ => new SemaphoreSlim(1, 1));
            await mirrorLock.WaitAsync(ct);
            try
            {
                // The mirror and the workspace count as held from here until the lease holds them, so a cleanup sweep
                // that runs while the workspace is prepared, also the periodic one, leaves both in place.
                using var mirrorHold = cleanupService.HoldForPreparation(this.GetMirrorPath(remote));
                using var workspaceHold = cleanupService.HoldForPreparation(this.GetWorkspaceRoot(request, remote));
                var lease = await this.PrepareWorkspaceAsync(request, remote, transportArguments, ct);
                cleanupService.RegisterLease(lease);
                var workspace = new GitReviewRepositoryWorkspace(
                    lease,
                    gitCommandRunner,
                    logger,
                    cleanupService,
                    BuildAuthEnvironment(remote.AuthorizationHeader));
                return new ReviewRepositoryWorkspacePreparationResult(workspace, null);
            }
            finally
            {
                mirrorLock.Release();
            }
        }
        catch (ReviewRepositorySizeExceededException ex)
        {
            // Not retryable: the repository is that large, and another attempt transfers the same bytes to the
            // same bound. The caller refuses the review and names both numbers on the pull request.
            logger.LogInformation(
                "Stopped preparing the local review workspace for job {JobId}: the repository reached {MeasuredMegabytes} MB during {Stage} and the client's limit is {LimitMegabytes} MB.",
                request.JobId,
                ex.MeasuredMegabytes,
                ex.Stage,
                ex.LimitMegabytes);

            return new ReviewRepositoryWorkspacePreparationResult(
                null,
                new ReviewWorkspaceFailure(
                    ex.Stage,
                    RepositoryOverSizeLimitCode,
                    ex.Message,
                    Retryable: false,
                    FallbackApplied: false,
                    new ReviewRepositorySizeBreach(ex.MeasuredMegabytes, ex.LimitMegabytes)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to prepare local review workspace for job {JobId}.", request.JobId);
            return Fail("preparation", "workspace_prepare_failed", ex.Message, true);
        }
    }

    /// <param name="request">The review the workspace is prepared for.</param>
    /// <param name="remote">The resolved remote of the repository under review.</param>
    /// <param name="transportArguments">
    ///     The git configuration refusing a redirect and, where the egress check approved addresses, holding
    ///     the command to them. Prepended to every command that can reach the remote, and empty where the
    ///     remote is neither an http nor an https address.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    private async Task<ReviewRepositoryWorkspaceLease> PrepareWorkspaceAsync(
        ReviewRepositoryWorkspaceRequest request,
        ReviewWorkspaceRemoteRef remote,
        IReadOnlyList<string> transportArguments,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(options.Value.RootPath, "workspaces"));
        var authEnvironment = BuildAuthEnvironment(remote.AuthorizationHeader);
        var mirrorPath = await this.PrepareMirrorAsync(remote, transportArguments, request.MaxRepositoryMegabytes, ct);

        await this.EnsureCommitPresentAsync(mirrorPath, request.ReviewRevision.HeadSha, ct);
        await this.EnsureCommitPresentAsync(mirrorPath, request.ReviewRevision.BaseSha, ct);

        var mergeBaseSha = !string.IsNullOrWhiteSpace(request.ReviewRevision.StartSha)
            ? request.ReviewRevision.StartSha!
            : await this.ResolveMergeBaseAsync(mirrorPath, request.ReviewRevision.BaseSha, request.ReviewRevision.HeadSha, ct);

        var workspaceRoot = this.GetWorkspaceRoot(request, remote);
        var workspaceKey = Path.GetFileName(workspaceRoot);
        if (Directory.Exists(workspaceRoot))
        {
            Directory.Delete(workspaceRoot, true);
        }

        Directory.CreateDirectory(workspaceRoot);
        var headWorkspacePath = Path.Combine(workspaceRoot, "source");

        // The workspace key is deterministic, so the same path can have been registered by an earlier
        // attempt of this job whose worktree directory has since vanished — a partial cleanup or
        // ephemeral container storage dropping the dir while the persistent mirror keeps the
        // registration. Git then rejects 'worktree add' with "missing but already registered".
        // Prune the mirror's stale registrations before (re)creating the worktree here.
        await this.PruneWorktreesAsync(mirrorPath, ct);

        // Only the head revision is checked out. The target side of the review is read from the object store
        // at the base commit, so a second checkout would write a second full copy of the repository to the
        // workspace disk for reads that never used it.
        try
        {
            await this.CreateWorktreeAsync(
                mirrorPath,
                headWorkspacePath,
                request.ReviewRevision.HeadSha,
                authEnvironment,
                transportArguments,
                request.MaxRepositoryMegabytes,
                ct);
        }
        catch (ReviewRepositorySizeExceededException)
        {
            // The checkout belongs to this job alone, so removing it takes nothing from another review. Git
            // has it registered on the mirror, and the registration is dropped with it, so the next
            // preparation of this job is not refused the path by a registration pointing at a directory that
            // is gone.
            DeleteDirectory(workspaceRoot, logger);
            await this.PruneWorktreesAsync(mirrorPath, ct);
            throw;
        }

        var preparedAt = DateTimeOffset.UtcNow;
        return new ReviewRepositoryWorkspaceLease(
            request.JobId,
            workspaceKey,
            mirrorPath,
            headWorkspacePath,
            request.ReviewRevision.HeadSha,
            request.ReviewRevision.BaseSha,
            mergeBaseSha,
            preparedAt,
            preparedAt,
            "Active");
    }

    /// <summary>
    ///     Fetches the refspecs of the remote into the mirror of its repository, which it creates when there is none, and
    ///     returns the path of the mirror. The caller holds the lock of the mirror.
    /// </summary>
    /// <param name="remote">The resolved remote of the repository.</param>
    /// <param name="transportArguments">The git configuration that every command that can reach the remote runs with.</param>
    /// <param name="maxMegabytes">The client's repository-size bound, or null where the client set none.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task<string> PrepareMirrorAsync(
        ReviewWorkspaceRemoteRef remote,
        IReadOnlyList<string> transportArguments,
        int? maxMegabytes,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(options.Value.RootPath, "mirrors"));
        var mirrorPath = this.GetMirrorPath(remote);
        if (!Directory.Exists(mirrorPath))
        {
            Directory.CreateDirectory(mirrorPath);
            var initResult = await gitCommandRunner.RunAsync(
                mirrorPath,
                ["init", "--bare"],
                null,
                ct);
            initResult.EnsureSuccess("init bare mirror", "git init --bare");
        }

        var authEnvironment = BuildAuthEnvironment(remote.AuthorizationHeader);
        var pruneResult = await gitCommandRunner.RunAsync(mirrorPath, ["worktree", "prune"], null, ct);
        pruneResult.EnsureSuccess("prune worktrees", "git worktree prune");

        // The URL is updated in place rather than the remote being removed and added again. Git records a
        // mirror's partial-clone state on the remote — the filter it was fetched with, and whether it may
        // fetch missing objects on demand — so removing the remote discards it. The policy alignment below
        // reads that state to decide whether this mirror has to be told to bring down the contents an
        // earlier filtered fetch omitted, and would see a mirror that had never been filtered. The mirror
        // would then keep its missing objects with nothing left to fetch them from.
        var setUrlResult = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["remote", "set-url", "origin", remote.RemoteUrl],
            authEnvironment,
            ct);
        if (setUrlResult.ExitCode != 0)
        {
            // No such remote yet, which is the case for a mirror this preparation just created.
            var addRemoteResult = await gitCommandRunner.RunAsync(
                mirrorPath,
                ["remote", "add", "origin", remote.RemoteUrl],
                authEnvironment,
                ct);
            addRemoteResult.EnsureSuccess("add remote", "git remote add origin <remote>");
        }

        var leftPartialClone = await this.FetchMirrorAsync(
            mirrorPath,
            remote,
            authEnvironment,
            transportArguments,
            maxMegabytes,
            ct);

        if (leftPartialClone)
        {
            // Every object is present now, so the mirror no longer needs a promisor remote. Leaving it set
            // would keep reads able to reach the server for objects, which the policy just stopped.
            var unsetPromisorResult = await gitCommandRunner.RunAsync(
                mirrorPath,
                ["config", "--local", "--unset-all", "remote.origin.promisor"],
                authEnvironment,
                ct);

            // Exit code 5 is "no such key", which is the normal answer for a filtered mirror whose promisor
            // setting was already gone. Anything else left the mirror marked as a promisor repository, so it
            // is reported: the objects are all present, and reads will not need the server, but the mirror
            // does not match the policy and the next preparation will not try this again.
            if (unsetPromisorResult.ExitCode is not (0 or 5))
            {
                logger.LogWarning(
                    "Mirror {MirrorPath} left the blobless policy but remote.origin.promisor could not be cleared (exit code {ExitCode}): {Error}",
                    mirrorPath,
                    unsetPromisorResult.ExitCode,
                    unsetPromisorResult.StandardError.Trim());
            }
        }

        await this.RepackMirrorIfNeededAsync(mirrorPath, authEnvironment, ct);
        return mirrorPath;
    }

    /// <summary>
    ///     Brings the mirror up to date with the remote, under the client's repository-size bound. Returns
    ///     whether the mirror has just stopped being a partial clone.
    /// </summary>
    /// <param name="mirrorPath">The mirror the repository is fetched into.</param>
    /// <param name="remote">The resolved remote of the repository under review.</param>
    /// <param name="authEnvironment">Credentials for the mirror's remote.</param>
    /// <param name="transportArguments">
    ///     The git configuration refusing a redirect and, where the egress check approved addresses, holding
    ///     the command to them.
    /// </param>
    /// <param name="maxMegabytes">The client's repository-size bound, or null where the client set none.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task<bool> FetchMirrorAsync(
        string mirrorPath,
        ReviewWorkspaceRemoteRef remote,
        IReadOnlyDictionary<string, string?>? authEnvironment,
        IReadOnlyList<string> transportArguments,
        int? maxMegabytes,
        CancellationToken ct)
    {
        // A mirror can already hold more than this client's bound although no transfer of this client's was
        // ever stopped: an administrator can have lowered the bound since the mirror was fetched, the
        // repository can have grown while a client with a higher bound fetched into the same mirror, or a
        // transfer can have finished between two samples of an earlier watch. Measuring the mirror here
        // refuses the review before this preparation transfers anything. The mirror is left where it is: it
        // is the cache every client of this repository shares, a client with a higher bound still reviews
        // from it, and the eviction sweep removes it once nobody does.
        if (maxMegabytes is { } mirrorLimit)
        {
            ReviewRepositorySizeWatchdog.ThrowIfDirectoryPassesBound(mirrorPath, mirrorLimit, FetchStage);
        }

        try
        {
            var leftPartialClone = await this.AlignMirrorWithPolicyAsync(
                mirrorPath,
                remote,
                authEnvironment,
                transportArguments,
                maxMegabytes,
                ct);
            var fetchArguments = this.BuildFetchArguments(remote, leftPartialClone, transportArguments);
            var fetchResult = await this.RunTransferAsync(
                mirrorPath,
                fetchArguments,
                authEnvironment,
                mirrorPath,
                FetchStage,
                maxMegabytes,
                ct);

            // The policy is named in the failure because it decides what the fetch asked the server for, and a
            // server that will not serve a filtered fetch fails here. Its value is one of a fixed set, unlike the
            // refspecs, which come from the provider and are left out of the message for that reason.
            fetchResult.EnsureSuccess(
                "fetch mirror",
                $"git fetch --prune [{options.Value.FetchDepthPolicy}] origin <refspecs>");

            return leftPartialClone;
        }
        catch (ReviewRepositorySizeExceededException)
        {
            // A fetch that was stopped partway leaves a mirror holding part of a repository no review of this
            // client may use. The eviction sweep works towards a total size and keeps the most recently used
            // mirrors, so it would hold this one until the cache filled up. The caller holds this
            // repository's mirror lock, so no other preparation is fetching into it. A review that is still
            // reading it keeps it: that review fetched under a bound it passed, and deleting the directory
            // under it would fail it with a git error naming a missing repository.
            if (cleanupService.IsMirrorReferenced(mirrorPath))
            {
                logger.LogInformation(
                    "Mirror {MirrorPath} passed the repository-size limit but is in use by a running review, so it was left to the eviction sweep.",
                    mirrorPath);
            }
            else
            {
                DeleteDirectory(mirrorPath, logger);
            }

            throw;
        }
    }

    /// <summary>
    ///     Runs a git command that transfers repository data, stopping it once
    ///     <paramref name="watchedDirectory" /> passes the client's repository-size bound.
    /// </summary>
    /// <param name="workingDirectory">Directory the command runs in.</param>
    /// <param name="arguments">Arguments passed to git, one per element.</param>
    /// <param name="environment">Credentials for the mirror's remote.</param>
    /// <param name="watchedDirectory">The directory the command writes the transferred data into.</param>
    /// <param name="stage">The preparation step the command belongs to.</param>
    /// <param name="maxMegabytes">The client's repository-size bound, or null where the client set none.</param>
    /// <param name="ct">The cancellation token.</param>
    private Task<GitCommandResult> RunTransferAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment,
        string watchedDirectory,
        string stage,
        int? maxMegabytes,
        CancellationToken ct)
    {
        if (maxMegabytes is not { } limit)
        {
            return gitCommandRunner.RunAsync(workingDirectory, arguments, environment, ct);
        }

        var watchdog = new ReviewRepositorySizeWatchdog(watchedDirectory, limit, this.SizeSamplingInterval, stage);
        return watchdog.RunAsync(
            token => gitCommandRunner.RunAsync(workingDirectory, arguments, environment, token),
            ct);
    }

    /// <summary>Removes a directory a stopped transfer left behind.</summary>
    /// <param name="path">The directory to remove.</param>
    /// <param name="logger">Where a directory that could not be removed is reported.</param>
    /// <remarks>
    ///     A failed removal is logged and the caller carries on. The transfer was stopped for a reason the
    ///     caller already reports, and throwing here would replace that reason with a delete failure and hide
    ///     why the review was refused. The eviction sweep can still remove what was left behind.
    /// </remarks>
    private static void DeleteDirectory(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to remove {Path} after the repository passed the size limit.", path);
        }
    }

    /// <param name="mirrorPath">The mirror the worktree is added to.</param>
    /// <param name="worktreePath">Where the checkout is written.</param>
    /// <param name="commitSha">The commit to check out.</param>
    /// <param name="authEnvironment">
    ///     Credentials for the mirror's remote. A checkout from a partial clone downloads the file contents it
    ///     needs as it writes them, and that download is authenticated like any other fetch.
    /// </param>
    /// <param name="transportArguments">
    ///     The git configuration refusing a redirect and, where the egress check approved addresses, holding
    ///     the command to them.
    /// </param>
    /// <param name="maxMegabytes">
    ///     The client's repository-size bound, or null where the client set none. The checkout is watched
    ///     like the fetch, because it is the second point at which a repository's size reaches this host: it
    ///     writes the working-tree copy of the reviewed revision, and from a partial clone it downloads the
    ///     file contents it writes.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    private async Task CreateWorktreeAsync(
        string mirrorPath,
        string worktreePath,
        string commitSha,
        IReadOnlyDictionary<string, string?>? authEnvironment,
        IReadOnlyList<string> transportArguments,
        int? maxMegabytes,
        CancellationToken ct)
    {
        var result = await this.RunTransferAsync(
            mirrorPath,
            [.. transportArguments, "worktree", "add", "--detach", "--force", worktreePath, commitSha],
            authEnvironment,
            worktreePath,
            CheckoutStage,
            maxMegabytes,
            ct);
        result.EnsureSuccess("create worktree", "git worktree add --detach --force <path> <sha>");
    }

    /// <summary>
    ///     Undoes a narrower policy a mirror was fetched under previously, so the configured one applies to
    ///     it. Returns whether the mirror has just stopped being a partial clone.
    /// </summary>
    /// <remarks>
    ///     A mirror outlives the setting. One fetched as shallow or as a partial clone stays that way,
    ///     because git records the shallow boundary and the filter in the repository, and neither is undone
    ///     by simply asking for more on the next fetch: a boundary keeps limiting merge-base resolution, and
    ///     a filter keeps being applied to every later fetch.
    ///     <para>
    ///         The boundary is removed by its own fetch. Passing <c>--unshallow</c> and <c>--refetch</c> in
    ///         one command deepens the history and transfers no file contents, which would leave a mirror
    ///         that reports the right history and is still missing every blob.
    ///     </para>
    /// </remarks>
    /// <param name="mirrorPath">The mirror the policy is applied to.</param>
    /// <param name="remote">The resolved remote, for its refspecs.</param>
    /// <param name="authEnvironment">Credentials for the mirror's remote.</param>
    /// <param name="transportArguments">
    ///     The git configuration refusing a redirect and, where the egress check approved addresses, holding
    ///     the command to them.
    /// </param>
    /// <param name="maxMegabytes">The client's repository-size bound, or null where the client set none.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task<bool> AlignMirrorWithPolicyAsync(
        string mirrorPath,
        ReviewWorkspaceRemoteRef remote,
        IReadOnlyDictionary<string, string?>? authEnvironment,
        IReadOnlyList<string> transportArguments,
        int? maxMegabytes,
        CancellationToken ct)
    {
        var policy = options.Value.FetchDepthPolicy;
        var isShallowPolicy = string.Equals(policy, ReviewWorkspaceFetchDepthPolicies.Shallow, StringComparison.OrdinalIgnoreCase);
        var isBloblessPolicy = string.Equals(policy, ReviewWorkspaceFetchDepthPolicies.Blobless, StringComparison.OrdinalIgnoreCase);

        if (!isShallowPolicy && File.Exists(Path.Combine(mirrorPath, "shallow")))
        {
            var unshallowArguments = new List<string>(transportArguments) { "fetch", "--prune", "--unshallow" };

            // Under the blobless policy this fetch carries the filter as well. Without it the deepening
            // transfers the file contents of the whole history, and the filter on the fetch that follows
            // cannot give that space back.
            if (isBloblessPolicy)
            {
                unshallowArguments.Add("--filter=blob:none");
            }

            unshallowArguments.Add("origin");
            unshallowArguments.AddRange(remote.FetchRefSpecs);

            // Deepening transfers the history the boundary was keeping out, so it is bounded like the fetch
            // that follows it.
            var unshallowResult = await this.RunTransferAsync(
                mirrorPath,
                unshallowArguments,
                authEnvironment,
                mirrorPath,
                FetchStage,
                maxMegabytes,
                ct);
            unshallowResult.EnsureSuccess("remove the mirror's shallow boundary", "git fetch --prune --unshallow origin <refspecs>");
        }

        if (isBloblessPolicy)
        {
            return false;
        }

        // A filter recorded on the remote is applied to every later fetch, so it is removed before the fetch
        // this preparation runs. Removing it does not bring down what an earlier filtered fetch omitted: the
        // commits are already present, so an ordinary fetch transfers nothing and the mirror keeps reaching
        // the server for file contents. The caller passes --refetch for that, and drops the promisor setting
        // once it has succeeded.
        var filter = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["config", "--local", "--get", "remote.origin.partialclonefilter"],
            authEnvironment,
            ct);
        if (filter.ExitCode != 0 || string.IsNullOrWhiteSpace(filter.StandardOutput))
        {
            // Exit code 1 is "no such key", which is the normal case for a mirror that was never fetched
            // under the blobless policy.
            return false;
        }

        var unsetFilterResult = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["config", "--local", "--unset-all", "remote.origin.partialclonefilter"],
            authEnvironment,
            ct);
        unsetFilterResult.EnsureSuccess("clear the mirror's partial clone filter", "git config --unset-all remote.origin.partialclonefilter");
        return true;
    }

    /// <summary>Builds the fetch for the configured depth policy.</summary>
    /// <param name="remote">The resolved remote, for its refspecs.</param>
    /// <param name="refetch">
    ///     Whether to ask for the objects an earlier filtered fetch omitted. Set when the mirror has just
    ///     stopped being a partial clone, where an ordinary fetch would transfer nothing.
    /// </param>
    /// <param name="transportArguments">
    ///     The git configuration refusing a redirect and, where the egress check approved addresses, holding
    ///     the command to them.
    /// </param>
    private List<string> BuildFetchArguments(ReviewWorkspaceRemoteRef remote, bool refetch, IReadOnlyList<string> transportArguments)
    {
        var arguments = new List<string>(transportArguments) { "fetch", "--prune" };
        var policy = options.Value.FetchDepthPolicy;

        if (refetch)
        {
            arguments.Add("--refetch");
        }

        if (string.Equals(policy, ReviewWorkspaceFetchDepthPolicies.Blobless, StringComparison.OrdinalIgnoreCase))
        {
            // Commits and trees only; file contents are downloaded when something reads them. A review
            // reads a small fraction of a large repository, so most of the fetched bytes were never used.
            arguments.Add("--filter=blob:none");
        }
        else if (string.Equals(policy, ReviewWorkspaceFetchDepthPolicies.Shallow, StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add($"--depth={options.Value.FetchDepth}");
        }

        arguments.Add("origin");
        arguments.AddRange(remote.FetchRefSpecs);
        return arguments;
    }

    /// <summary>
    ///     Consolidates a mirror's packfiles once there are enough of them to matter.
    /// </summary>
    /// <remarks>
    ///     Every job preparation fetches into the mirror and every fetch writes another packfile. Git
    ///     resolves an object by consulting one index per pack, so the cost of the object reads behind the
    ///     per-file review path (the changed-file listing and one unified diff per file) grows with the pack
    ///     count. Git's own automatic maintenance would normally cap it, but it cannot finish on a full disk
    ///     and records the failure in <c>gc.log</c>, which then suppresses further attempts for a day, so a
    ///     mirror on a disk that has run out of space keeps accumulating packs indefinitely.
    ///     <para>
    ///         Two things must be true before repacking. The caller holds this repository's mirror lock, so
    ///         no other preparation is fetching into it, and the mirror must hold no lease, so no review is
    ///         reading it. Repacking writes the new pack before removing the old ones, so the only exposure
    ///         for a concurrent reader is a pack list that has gone stale mid-read. Waiting for the mirror to
    ///         be unreferenced removes that exposure, and costs only a deferral to the next preparation.
    ///     </para>
    /// </remarks>
    private async Task RepackMirrorIfNeededAsync(
        string mirrorPath,
        IReadOnlyDictionary<string, string?>? authEnvironment,
        CancellationToken ct)
    {
        var packDirectory = Path.Combine(mirrorPath, "objects", "pack");
        if (!Directory.Exists(packDirectory))
        {
            return;
        }

        var packCount = Directory.EnumerateFiles(packDirectory, "*.pack").Count();
        if (packCount <= MaxPackFilesBeforeRepack)
        {
            return;
        }

        if (cleanupService.IsMirrorReferenced(mirrorPath))
        {
            logger.LogDebug(
                "Mirror {MirrorPath} has {PackCount} packfiles but is in use by a running review; leaving the repack to a later preparation.",
                mirrorPath,
                packCount);
            return;
        }

        var result = await gitCommandRunner.RunAsync(mirrorPath, ["repack", "-adq"], authEnvironment, ct);
        if (result.ExitCode != 0)
        {
            // Logged and not thrown: a mirror that was not repacked resolves objects more slowly and still
            // resolves them correctly, so the review it was preparing for continues.
            logger.LogWarning(
                "Repacking mirror {MirrorPath} failed with exit code {ExitCode}: {Error}",
                mirrorPath,
                result.ExitCode,
                result.StandardError.Trim());
            return;
        }

        RemoveStaleMaintenanceLog(mirrorPath, logger);

        logger.LogInformation(
            "Repacked mirror {MirrorPath}: {PackCountBefore} packfiles before, {PackCountAfter} after.",
            mirrorPath,
            packCount,
            Directory.Exists(packDirectory) ? Directory.EnumerateFiles(packDirectory, "*.pack").Count() : 0);
    }

    /// <summary>
    ///     Removes the record git writes when its own automatic maintenance fails. While the file is present
    ///     git skips automatic maintenance for a day, and the repack that just succeeded has done the work
    ///     the failed attempt was trying to do.
    /// </summary>
    private static void RemoveStaleMaintenanceLog(string mirrorPath, ILogger logger)
    {
        var maintenanceLogPath = Path.Combine(mirrorPath, "gc.log");
        try
        {
            File.Delete(maintenanceLogPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Failed to delete {MaintenanceLogPath} after repacking the mirror.", maintenanceLogPath);
        }
    }

    private async Task PruneWorktreesAsync(string mirrorPath, CancellationToken ct)
    {
        var result = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["worktree", "prune"],
            null,
            ct);
        result.EnsureSuccess("prune worktrees", "git worktree prune");
    }

    private async Task EnsureCommitPresentAsync(string mirrorPath, string commitSha, CancellationToken ct)
    {
        var result = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["rev-parse", "--verify", $"{commitSha}^{{commit}}"],
            null,
            ct);
        result.EnsureSuccess("verify commit", "git rev-parse --verify <sha>^{commit}");
    }

    private async Task<string> ResolveMergeBaseAsync(string mirrorPath, string baseSha, string headSha, CancellationToken ct)
    {
        var result = await gitCommandRunner.RunAsync(
            mirrorPath,
            ["merge-base", baseSha, headSha],
            null,
            ct);
        result.EnsureSuccess("resolve merge-base", "git merge-base <base> <head>");
        return result.StandardOutput.Trim();
    }

    /// <summary>
    ///     The git configuration every command that can reach the remote runs with: a refusal to follow a
    ///     redirect, and the addresses the egress check approved where there are any to pin.
    /// </summary>
    /// <param name="remoteUrl">The remote the command reaches.</param>
    /// <param name="approvedAddresses">The addresses the egress check resolved the remote's host to.</param>
    /// <remarks>
    ///     A server answering a fetch with a 3xx to another host sends git to a destination the egress check
    ///     never classified. <c>http.followRedirects=false</c> makes git fail the command with its own error
    ///     instead, which the caller records as the failure of that command. It is set whether or not an
    ///     address is pinned: a remote on a literal address and an installation that permits private egress
    ///     both leave nothing to pin, and the redirect off them still reaches a host nothing here saw.
    ///     <para>
    ///         Git resolves the host itself when it connects, and a name server can answer differently the
    ///         second time. <c>http.curloptResolve</c> puts the approved addresses in front of that
    ///         resolution for one host and port, so the connection reaches an address this host classified.
    ///         Several addresses belong in one entry: <c>git help config</c> documents the value as
    ///         <c>HOST:PORT:ADDRESS[,ADDRESS]</c>, which is one mapping for one host and port carrying every
    ///         address it may be reached at.
    ///     </para>
    ///     <para>
    ///         Both settings are http and https settings. A remote that is neither, such as a local path,
    ///         leaves the command line unchanged.
    ///     </para>
    /// </remarks>
    private static IReadOnlyList<string> BuildTransportArguments(string remoteUrl, IReadOnlyList<IPAddress> approvedAddresses)
    {
        if (!Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri))
        {
            return [];
        }

        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttp)
        {
            return [];
        }

        string[] refuseRedirects = ["-c", "http.followRedirects=false"];
        if (approvedAddresses.Count == 0)
        {
            return refuseRedirects;
        }

        // Uri.Port carries the scheme's default where the URL names none, which is the port curl matches the
        // entry against: 443 for https, 80 for http.
        var addresses = string.Join(',', approvedAddresses.Select(FormatPinnedAddress));

        return [.. refuseRedirects, "-c", $"http.curloptResolve={uri.Host}:{uri.Port}:{addresses}"];
    }

    /// <summary>The address as a curl resolver entry lists it, where an IPv6 address is bracketed.</summary>
    /// <param name="address">One approved address.</param>
    private static string FormatPinnedAddress(IPAddress address)
    {
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{address}]"
            : address.ToString();
    }

    private static ReviewRepositoryWorkspacePreparationResult Fail(string stage, string code, string message, bool retryable)
    {
        return new ReviewRepositoryWorkspacePreparationResult(null, new ReviewWorkspaceFailure(stage, code, message, retryable, false));
    }

    /// <summary>The mirror of the repository of a remote, one per repository under the workspace root.</summary>
    private string GetMirrorPath(ReviewWorkspaceRemoteRef remote) =>
        Path.GetFullPath(Path.Combine(options.Value.RootPath, "mirrors", ComputeStableKey(remote.RepositoryKey)));

    /// <summary>The workspace directory of a review job.</summary>
    /// <remarks>
    ///     The job id is part of the key so two jobs reviewing the same revision pair cannot resolve to
    ///     the same checkout. Preparation deletes the directory unconditionally, and supersede/retry
    ///     churn regularly puts several jobs on one revision: without the job id that delete removes the
    ///     worktrees of a review that is still running, which surfaces mid-review as
    ///     "fatal: not a git repository" and "Could not write new index file". With it, the delete can only
    ///     ever remove a previous attempt of this same job.
    /// </remarks>
    private string GetWorkspaceRoot(ReviewRepositoryWorkspaceRequest request, ReviewWorkspaceRemoteRef remote) =>
        Path.GetFullPath(
            Path.Combine(
                options.Value.RootPath,
                "workspaces",
                ComputeStableKey($"{remote.RepositoryKey}:{request.ReviewRevision.BaseSha}:{request.ReviewRevision.HeadSha}:{request.JobId}")));

    private static string ComputeStableKey(string value)
    {
        // Use a short, fixed-length prefix of the hash. The key only needs to be collision-free
        // across the (small, ephemeral) set of active workspaces/mirrors, so 64 bits is ample.
        // A short component also keeps the full checkout path well within the lower path-length
        // limits of constrained container storage (e.g. Azure Container Instances), where a full
        // 64-char SHA-256 component pushes deep repo paths past the effective limit and surfaces
        // as ENAMETOOLONG/PathTooLongException on open.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static IReadOnlyDictionary<string, string?>? BuildAuthEnvironment(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return null;
        }

        return new Dictionary<string, string?>
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
            ["GIT_CONFIG_VALUE_0"] = authorizationHeader,
        };
    }
}
