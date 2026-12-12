// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;

/// <summary>The branch or the pull request whose commit a checkout holds.</summary>
/// <param name="ClientId">The client whose connection reaches the repository.</param>
/// <param name="ProviderScopePath">The scope coordinate of the repository.</param>
/// <param name="Repository">The repository.</param>
/// <param name="Branch">The branch, or null for the default branch or the pull request.</param>
/// <param name="PullRequestNumber">The pull request whose head the checkout holds, or null.</param>
/// <param name="PullRequestSourceBranch">
///     The source branch of the pull request. It stands for the head of the pull request on a provider that publishes no git
///     reference for pull requests.
/// </param>
/// <param name="PullRequestHead">
///     The head commit of the pull request that the provider reported, or null. A source branch at another commit does not
///     stand for the head, because the target repository of a pull request from a fork can hold a branch of the same name.
/// </param>
/// <param name="MaxRepositoryMegabytes">The client's repository-size bound, or null where the client set none.</param>
internal sealed record RepositoryCheckoutRequest(
    Guid ClientId,
    string ProviderScopePath,
    RepositoryRef Repository,
    string? Branch,
    int? PullRequestNumber,
    string? PullRequestSourceBranch,
    string? PullRequestHead,
    int? MaxRepositoryMegabytes);

/// <summary>Why a checkout is not available.</summary>
internal enum RepositoryCheckoutFailure
{
    /// <summary>The connection of the client does not allow git to read the repository.</summary>
    Unsupported,

    /// <summary>The egress rules of the installation refuse the address of the repository.</summary>
    Blocked,

    /// <summary>The text is no valid name of a branch, or the repository has no such branch or pull request head.</summary>
    ReferenceNotFound,

    /// <summary>The repository exceeds the size limit of the client.</summary>
    TooLarge,

    /// <summary>
    ///     The remote does not offer the resolved commit any more, because somebody replaced the history of the reference after
    ///     the request. The reference resolves to another commit now.
    /// </summary>
    CommitReplaced,

    /// <summary>The host refused the read, or git failed.</summary>
    Failed,
}

/// <summary>The commit that a request resolved to, with what git needs to read it.</summary>
/// <param name="Request">The request.</param>
/// <param name="Remote">The remote, with the reference of the request as its only refspec.</param>
/// <param name="TransportArguments">The git configuration that every command that can reach the remote runs with.</param>
/// <param name="CommitSha">The commit of the reference at the time of the request.</param>
/// <param name="Branch">The branch, or null when the reference is the head of a pull request.</param>
/// <param name="Path">The directory of the checkout, one per repository and commit.</param>
internal sealed record RepositoryCheckoutTarget(
    RepositoryCheckoutRequest Request,
    ReviewWorkspaceRemoteRef Remote,
    IReadOnlyList<string> TransportArguments,
    string CommitSha,
    string? Branch,
    string Path);

/// <summary>
///     Provides checkouts of single commits that several readers share. A checkout stays on the disk after its last reader
///     closed it, and the cleanup sweep removes it after the retention period of an idle checkout.
/// </summary>
internal interface IRepositoryCheckouts
{
    /// <summary>Asks the host of the repository for the commit of the branch or pull request.</summary>
    /// <param name="request">The branch or pull request.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<(RepositoryCheckoutTarget? Target, RepositoryCheckoutFailure? Failure)> ResolveAsync(RepositoryCheckoutRequest request, CancellationToken ct);

    /// <summary>Opens the checkout of the commit, or returns null when no complete checkout exists.</summary>
    /// <param name="target">The commit.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<RepositoryCheckout?> TryOpenAsync(RepositoryCheckoutTarget target, CancellationToken ct);

    /// <summary>Fetches the commit into the mirror of the repository and writes its checkout, unless a complete one exists.</summary>
    /// <param name="target">The commit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The failure, or null when the checkout exists.</returns>
    Task<RepositoryCheckoutFailure?> PrepareAsync(RepositoryCheckoutTarget target, CancellationToken ct);
}

/// <summary>An open checkout. Closing it leaves its files on the disk for the next reader.</summary>
/// <param name="workspace">Reads the files and the file list of the commit.</param>
/// <param name="cleanupService">Holds the lease that keeps the checkout and its mirror during the reads.</param>
/// <param name="path">The directory of the checkout.</param>
internal sealed class RepositoryCheckout(GitReviewRepositoryWorkspace workspace, ReviewWorkspaceCleanupService cleanupService, string path) : IDisposable
{
    private IReadOnlySet<string>? _paths;
    private int _disposed;

    /// <summary>The commit of the checkout.</summary>
    public string CommitSha => workspace.Lease.HeadSha;

    /// <summary>Lists the files of the commit.</summary>
    /// <param name="ct">The cancellation token.</param>
    public Task<IReadOnlyList<string>> ListFilesAsync(CancellationToken ct) => workspace.GetFileTreeAsync(RepositorySearchBranchSides.Source, ct);

    /// <summary>
    ///     Returns the size of a file, and for a symbolic link its target, or null when the commit does not contain the path.
    ///     The directory of the checkout also holds the file <c>.git</c>, which belongs to git.
    /// </summary>
    /// <param name="filePath">The path as the file list of the commit holds it.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<GitReviewRepositoryWorkspace.HeadFile?> FindFileAsync(string filePath, CancellationToken ct)
    {
        this._paths ??= (await this.ListFilesAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return this._paths.Contains(filePath) ? workspace.FindHeadFile(filePath) : null;
    }

    /// <summary>Reads a file as text, or returns null for a path without a file and for a file with a binary format.</summary>
    /// <param name="filePath">The path within the repository.</param>
    /// <param name="ct">The cancellation token.</param>
    public Task<string?> ReadFileAsync(string filePath, CancellationToken ct) => workspace.ReadFileAsync(filePath, RepositorySearchBranchSides.Source, ct);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 0)
        {
            // The retention period runs from the last use, which the sweep reads from the write time of the directory.
            cleanupService.MarkUsed(path);
            cleanupService.ReleaseLease(workspace.Lease);
        }
    }
}
