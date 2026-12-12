// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>Why the chat cannot read the files of a repository.</summary>
public enum ChatRepositoryFailure
{
    /// <summary>The repository has no such branch, no default branch, or the head of the pull request does not exist any more.</summary>
    ReferenceNotFound,

    /// <summary>The repository exceeds the size limit of the client.</summary>
    TooLarge,

    /// <summary>ProPR still copies the repository. The copy continues after the call.</summary>
    StillCopying,

    /// <summary>The connection of the client does not allow ProPR to read the repository with git.</summary>
    Unsupported,

    /// <summary>The host refused the read, or the read failed.</summary>
    Failed,
}

/// <summary>The branch or the pull request whose files a tool reads.</summary>
/// <param name="ClientId">The client whose connection reads the repository.</param>
/// <param name="Repository">A repository of the chat scope.</param>
/// <param name="Branch">The branch, or null for the default branch or the pull request.</param>
/// <param name="PullRequest">The number of the pull request whose head the tool reads, or null.</param>
/// <param name="PullRequestSourceBranch">The source branch of the pull request, or null.</param>
/// <param name="PullRequestHead">The head commit of the pull request that the provider reported, or null.</param>
/// <param name="TurnEndsAt">When ProPR stops the turn that reads the files, or null for a read without a time limit.</param>
public sealed record ChatRepositoryRequest(
    Guid ClientId,
    ChatScopeRepository Repository,
    string? Branch,
    int? PullRequest = null,
    string? PullRequestSourceBranch = null,
    string? PullRequestHead = null,
    DateTimeOffset? TurnEndsAt = null);

/// <summary>The answer to the request for the files of a repository.</summary>
/// <param name="Files">The files, or null when the chat cannot read them.</param>
/// <param name="Failure">Why the chat cannot read them, or null.</param>
public sealed record ChatRepositoryOpening(IChatRepositoryFiles? Files, ChatRepositoryFailure? Failure);

/// <summary>A file of a repository.</summary>
/// <param name="Size">The size in bytes.</param>
/// <param name="Content">
///     The text, or null when the file exceeds the size limit or has a binary format. For a symbolic link, the text of its
///     target.
/// </param>
/// <param name="TooLarge">Whether the file exceeds the size limit.</param>
/// <param name="IsSymbolicLink">Whether the commit holds a symbolic link at the path. ProPR does not follow it.</param>
public sealed record ChatRepositoryFile(long Size, string? Content, bool TooLarge, bool IsSymbolicLink = false);

/// <summary>The files of a repository at one commit. Disposing it ends the use of the files.</summary>
public interface IChatRepositoryFiles : IDisposable
{
    /// <summary>The commit.</summary>
    string CommitSha { get; }

    /// <summary>The branch that the commit was the head of, or null for the head of a pull request.</summary>
    string? Branch { get; }

    /// <summary>The largest file in bytes that ProPR reads for the client.</summary>
    int MaxFileSizeBytes { get; }

    /// <summary>Lists the paths of the files.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default);

    /// <summary>Reads a file, or returns null when the commit holds no file at the path.</summary>
    /// <param name="path">The path within the repository.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatRepositoryFile?> ReadAsync(string path, CancellationToken ct = default);

    /// <summary>Searches the content of the files.</summary>
    /// <param name="query">The text or pattern.</param>
    /// <param name="mode">One of <see cref="CodeSearchModes" />.</param>
    /// <param name="filters">The files to search.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<CodeSearchResult> SearchCodeAsync(string query, string mode, CodeSearchFilterSet filters, CancellationToken ct = default);

    /// <summary>Searches the paths of the files.</summary>
    /// <param name="query">The text.</param>
    /// <param name="mode">One of <see cref="PathSearchModes" />.</param>
    /// <param name="filters">The files to search.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PathSearchResult> SearchPathsAsync(string query, string mode, CodeSearchFilterSet filters, CancellationToken ct = default);
}

/// <summary>Opens the files of the repositories of the chat scope.</summary>
public interface IChatRepositoryReader
{
    /// <summary>Opens the files at the current commit of the branch or the pull request.</summary>
    /// <param name="request">The branch or pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatRepositoryOpening> OpenAsync(ChatRepositoryRequest request, CancellationToken ct = default);
}
