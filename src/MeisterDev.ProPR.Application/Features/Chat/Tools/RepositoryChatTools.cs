// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Globalization;
using System.Text;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools of a run that read the files of the repositories of the chat scope.</summary>
/// <remarks>
///     The first call for a branch opens its current commit, and every later call of the run reads the same commit, so the
///     results of one answer fit together when somebody pushes meanwhile.
/// </remarks>
public sealed class RepositoryChatTools(
    ChatReadScope scope,
    IChatRepositoryReader repositories,
    IChatPullRequestReader pullRequests,
    ChatToolContext context,
    int maxResultCharacters) : IDisposable
{
    /// <summary>The name of the tool that lists the files of a repository.</summary>
    public const string GetFileTree = "get_file_tree";

    /// <summary>The name of the tool that reads a file.</summary>
    public const string GetFileContent = "get_file_content";

    /// <summary>The name of the tool that searches the content of the files.</summary>
    public const string SearchCode = "search_code";

    /// <summary>The name of the tool that searches the paths of the files.</summary>
    public const string SearchPaths = "search_paths";

    /// <summary>The most paths that one call of <see cref="GetFileTree" /> returns.</summary>
    public const int MaxListedPaths = 2_000;

    private const string RefDescription =
        "The name of a branch. Without it, the tool reads the default branch, and in a conversation about a pull request the head of that pull request. The tool cannot read a single commit. The head commit of the pull request reads the same as no ref.";

    private const string PathPrefixDescription = "The start of the paths to include, such as src/checkout/.";

    private readonly Dictionary<(string Repository, string? Branch), IChatRepositoryFiles> _opened = [];

    /// <summary>Returns the tools.</summary>
    public IReadOnlyList<ChatTool> Create() =>
    [
        new ChatTool(
            AIFunctionFactory.Create(this.GetFileTreeAsync, DescribedAs(GetFileTree, "Lists the paths of the files of a repository.")),
            arguments => $"Listing files in {RepositoryIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.GetFileContentAsync, DescribedAs(GetFileContent, "Reads a file of a repository. Every line starts with its number in the file.")),
            arguments => $"Reading {Shown(arguments, "path")} in {RepositoryIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.SearchCodeAsync,
                DescribedAs(SearchCode, "Searches the content of the files of a repository and returns at most 50 matching lines with path and line number.")),
            arguments => $"Searching code in {RepositoryIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.SearchPathsAsync, DescribedAs(SearchPaths, "Searches the paths of the files of a repository and returns at most 50 of them.")),
            arguments => $"Searching paths in {RepositoryIn(arguments)}"),
    ];

    /// <inheritdoc />
    public void Dispose()
    {
        // Two references to one branch share its files.
        foreach (var files in this._opened.Values.Distinct())
        {
            files.Dispose();
        }

        this._opened.Clear();
    }

    private Task<ChatToolAnswer> GetFileTreeAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(RefDescription)] string? @ref = null,
        [Description(PathPrefixDescription)] string? pathPrefix = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetFileTree,
            repository,
            @ref,
            ct,
            async (resolved, files) =>
            {
                var prefix = pathPrefix?.Trim().TrimStart('/') ?? string.Empty;
                var paths = (await files.ListAsync(ct).ConfigureAwait(false))
                    .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var title = $"{SourceLine(resolved, files)}{(prefix.Length == 0 ? string.Empty : $", paths below {Cut(prefix, MaxEchoedCharacters)}")}";
                return this.Below(
                    count => count == paths.Count
                        ? $"{title}, {Number(count)} files"
                        : $"{title}, the first {Number(count)} of {Number(paths.Count)} files. Use pathPrefix to list fewer files.",
                    [.. paths.Take(MaxListedPaths)],
                    count => $"{Number(count)} of {Number(paths.Count)} paths in {resolved.Path}",
                    resolved);
            });

    private Task<ChatToolAnswer> GetFileContentAsync(
        [Description(RepositoryDescription)] string repository,
        [Description("The path of the file within the repository, such as src/cart.ts.")]
        string path,
        [Description(RefDescription)] string? @ref = null,
        [Description("The first line to read, from 1. The default is 1.")]
        int? startLine = null,
        [Description("The last line to read. Without it, the tool reads as many lines as fit into the result.")]
        int? endLine = null,
        [Description("The part of the line startLine to read, from 1, when an earlier result holds only a part of this line. The default is 1.")]
        int? linePart = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetFileContent,
            repository,
            @ref,
            ct,
            async (resolved, files) =>
            {
                // The name of a file can start or end with a space, so the path stays as the model writes it.
                var wanted = path.TrimStart('/');
                if (string.IsNullOrWhiteSpace(wanted))
                {
                    return ChatToolAnswer.Failed($"The path is empty. Use {SearchPaths} to find the path.");
                }

                var named = Cut(wanted, MaxEchoedCharacters);
                var file = await files.ReadAsync(wanted, ct).ConfigureAwait(false);
                if (file is null)
                {
                    return ChatToolAnswer.Failed($"{resolved.Path} holds no file {named} at {ShortSha(files)}. Use {SearchPaths} to find the path.");
                }

                if (file.TooLarge)
                {
                    return ChatToolAnswer.Failed(
                        $"The file {named} has {Number(file.Size)} bytes. ProPR reads files up to {Number(files.MaxFileSizeBytes)} bytes for this client.");
                }

                if (file.Content is null)
                {
                    return ChatToolAnswer.Failed($"The file {named} has a binary format, so ProPR cannot show it as text.");
                }

                var title =
                    $"{SourceLine(resolved, files)}, {named}{(file.IsSymbolicLink ? ", a symbolic link, whose text is the path of its target" : string.Empty)}";
                var lines = file.Content.Split('\n');
                var total = lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
                if (total == 0)
                {
                    return ChatToolAnswer.Ok($"{title}, an empty file", $"{named} in {resolved.Path}", resolved.Key);
                }

                var first = Math.Max(1, startLine ?? 1);
                var last = Math.Min(total, endLine ?? total);
                if (first > last)
                {
                    return ChatToolAnswer.Failed(
                        $"The file {named} has {Number(total)} lines. Use a startLine up to {Number(total)} and an endLine that does not precede it.");
                }

                var wantedPart = linePart ?? 1;
                var partCount = this.PartsOf(lines[first - 1]).Count;
                if (wantedPart < 1 || wantedPart > partCount)
                {
                    return ChatToolAnswer.Failed($"Line {Number(first)} has {Number(partCount)} parts, and part {Number(wantedPart)} does not exist.");
                }

                return this.Below(
                    count =>
                    {
                        var end = first + count - 1;
                        var range = $"{title}, lines {Number(first)} to {Number(end)} of {Number(total)}";
                        return end < last ? $"{range}. Call {GetFileContent} with startLine {Number(end + 1)} for the next lines." : range;
                    },
                    [.. Enumerable.Range(first, last - first + 1).Select(number => this.Numbered(number, lines[number - 1], number == first ? wantedPart : 1))],
                    count => $"{named} in {resolved.Path}, lines {Number(first)} to {Number(first + count - 1)}",
                    resolved);
            });

    private Task<ChatToolAnswer> SearchCodeAsync(
        [Description(RepositoryDescription)] string repository,
        [Description("The text, the identifier or the regular expression.")]
        string query,
        [Description(RefDescription)] string? @ref = null,
        [Description(
            "How the query matches a line: phrase (the line contains the text, the default), identifier (the line contains it as a whole word) or regex. Every mode distinguishes upper and lower case; (?i) at the start of a regular expression ignores it.")]
        string? mode = null,
        [Description(PathPrefixDescription)] string? pathPrefix = null,
        [Description("A glob for the paths, such as **/*.cs.")]
        string? fileGlob = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            SearchCode,
            repository,
            @ref,
            ct,
            async (resolved, files) =>
            {
                var searchMode = mode?.Trim().ToLowerInvariant() switch
                {
                    null or "" or "phrase" => CodeSearchModes.ExactPhrase,
                    "identifier" => CodeSearchModes.ExactIdentifier,
                    "regex" => CodeSearchModes.Regex,
                    _ => null,
                };
                if (searchMode is null)
                {
                    return ChatToolAnswer.Failed($"The mode {Cut(mode!, MaxEchoedCharacters)} does not exist. Use phrase, identifier or regex.");
                }

                var result = await files.SearchCodeAsync(query, searchMode, new CodeSearchFilterSet(null, fileGlob, pathPrefix), ct).ConfigureAwait(false);
                return result.Status == RepositorySearchStatuses.InvalidRequest
                    ? InvalidSearch(result.Limitations)
                    : this.MatchesOf(
                        resolved,
                        files,
                        [
                            .. result.Matches.Select(match =>
                                $"{match.FilePath}:{Number(match.LineNumber ?? 0)}: {match.MatchText}{(match.Truncated ? " [line cut]" : string.Empty)}"),
                        ],
                        result.Truncated,
                        result.Limitations,
                        "lines");
            });

    private Task<ChatToolAnswer> SearchPathsAsync(
        [Description(RepositoryDescription)] string repository,
        [Description("The text that the path contains, or the name of the file.")]
        string query,
        [Description(RefDescription)] string? @ref = null,
        [Description("How the query matches: contains (the path contains the text, the default) or name (the name of the file equals the text).")]
        string? mode = null,
        [Description(PathPrefixDescription)] string? pathPrefix = null,
        [Description("A glob for the paths, such as **/*.cs.")]
        string? fileGlob = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            SearchPaths,
            repository,
            @ref,
            ct,
            async (resolved, files) =>
            {
                var searchMode = mode?.Trim().ToLowerInvariant() switch
                {
                    null or "" or "contains" => PathSearchModes.Contains,
                    "name" => PathSearchModes.ExactName,
                    _ => null,
                };
                if (searchMode is null)
                {
                    return ChatToolAnswer.Failed($"The mode {Cut(mode!, MaxEchoedCharacters)} does not exist. Use contains or name.");
                }

                var result = await files.SearchPathsAsync(query, searchMode, new CodeSearchFilterSet(null, fileGlob, pathPrefix), ct).ConfigureAwait(false);
                return result.Status == RepositorySearchStatuses.InvalidRequest
                    ? InvalidSearch(result.Limitations)
                    : this.MatchesOf(resolved, files, [.. result.Paths.Select(match => match.FilePath)], result.Truncated, result.Limitations, "paths");
            });

    private Task<ChatToolAnswer> ReadAsync(
        string tool,
        string repository,
        string? reference,
        CancellationToken ct,
        Func<ChatScopeRepository, IChatRepositoryFiles, Task<ChatToolAnswer>> read) =>
        GuardAsync(
            tool,
            async () =>
            {
                if (scope.Resolve(repository, out var refusal) is not { } resolved)
                {
                    return refusal!;
                }

                var wanted = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
                IChatRepositoryFiles? head = null;
                if (wanted is not null && IsCommitId(wanted) && this.IsOfThePullRequest(resolved))
                {
                    // The model can take the head commit of the pull request from another result, such as the list of reviews, and
                    // pass it as ref. The checkout resolves branches and the head of the pull request by name, so this commit is
                    // read as the head of the pull request.
                    var opening = await this.FilesAsync(resolved, null, ct).ConfigureAwait(false);
                    head = opening.Files;
                    if (head is null && opening.Failure != ChatRepositoryFailure.ReferenceNotFound)
                    {
                        return this.Unavailable(opening.Failure, resolved, null, null);
                    }

                    if (head is not null && head.CommitSha.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        this._opened[(resolved.Path, wanted)] = head;
                        return await read(resolved, head).ConfigureAwait(false);
                    }
                }

                var (files, failure) = await this.FilesAsync(resolved, wanted, ct).ConfigureAwait(false);
                return files is null ? this.Unavailable(failure, resolved, wanted, head) : await read(resolved, files).ConfigureAwait(false);
            });

    // The files of the branch, or of the default branch or the pull request without a branch, which the run opens at its first
    // use.
    private async Task<(IChatRepositoryFiles? Files, ChatRepositoryFailure? Failure)> FilesAsync(
        ChatScopeRepository repository,
        string? branch,
        CancellationToken ct)
    {
        var files = this._opened.GetValueOrDefault((repository.Path, branch)) ?? this.OpenedAt(repository, branch);
        if (files is not null)
        {
            return (files, null);
        }

        var opening = await this.OpenAsync(repository, branch, ct).ConfigureAwait(false);
        if (opening.Files is null)
        {
            return (null, opening.Failure);
        }

        // A call without ref learns only now which branch it reads, and an earlier call can have opened this branch.
        files = this.OpenedAt(repository, opening.Files.Branch);
        if (files is not null)
        {
            opening.Files.Dispose();
        }

        return (this._opened[(repository.Path, branch)] = files ?? opening.Files, null);
    }

    // A commit id in full or abbreviated form, for SHA-1 and SHA-256 repositories. A branch can carry such a name, so the
    // tools still try it as a branch.
    private static bool IsCommitId(string reference) =>
        reference.Length is >= 7 and <= 64 && reference.All(char.IsAsciiHexDigit);

    // The files of a branch that an earlier call of the run opened, with or without the name of the branch.
    private IChatRepositoryFiles? OpenedAt(ChatScopeRepository repository, string? branch) =>
        branch is null ? null : this._opened.FirstOrDefault(opened => opened.Key.Repository == repository.Path && opened.Value.Branch == branch).Value;

    private async Task<ChatRepositoryOpening> OpenAsync(ChatScopeRepository repository, string? branch, CancellationToken ct)
    {
        var clientId = context.Client.ClientId;
        if (branch is not null || !this.IsOfThePullRequest(repository) || context.PullRequest is not { } pullRequest)
        {
            return await repositories.OpenAsync(new ChatRepositoryRequest(clientId, repository, branch, TurnEndsAt: context.EndsAt), ct).ConfigureAwait(false);
        }

        var identity = new PullRequestIdentity(pullRequest.Provider, pullRequest.HostBaseUrl, pullRequest.RepositoryId, pullRequest.Number);
        var overview = await pullRequests.GetOverviewAsync(context, identity, ct).ConfigureAwait(false);
        return await repositories.OpenAsync(
                new ChatRepositoryRequest(
                    clientId,
                    repository,
                    null,
                    pullRequest.Number,
                    overview?.Live?.SourceBranch ?? overview?.Overview.SourceBranch,
                    overview?.Live?.Revision.HeadSha ?? overview?.Overview.HeadSha,
                    context.EndsAt),
                ct)
            .ConfigureAwait(false);
    }

    private bool IsOfThePullRequest(ChatScopeRepository repository) =>
        context.PullRequest is { } pullRequest
        && scope.FindRepository(pullRequest.Provider, pullRequest.HostBaseUrl, pullRequest.RepositoryId)?.Path == repository.Path;

    private ChatToolAnswer Unavailable(ChatRepositoryFailure? failure, ChatScopeRepository repository, string? branch, IChatRepositoryFiles? head) =>
        failure switch
        {
            ChatRepositoryFailure.ReferenceNotFound when branch is not null && IsCommitId(branch) =>
                ChatToolAnswer.Failed(
                    $"The repository {repository.Path} has no branch {Cut(branch, MaxEchoedCharacters)}, and the tools cannot read a single commit. Pass the name of a branch, or omit ref to read {this.DefaultReadOf(repository, head)}."),
            ChatRepositoryFailure.ReferenceNotFound when branch is not null =>
                ChatToolAnswer.Failed($"The repository {repository.Path} has no branch {Cut(branch, MaxEchoedCharacters)}."),
            ChatRepositoryFailure.ReferenceNotFound when this.IsOfThePullRequest(repository) =>
                ChatToolAnswer.Failed(
                    $"{repository.Path} does not hold the head of pull request #{Number(context.PullRequest!.Number)}. Its source branch was deleted or belongs to a fork. Use ref to read a branch."),
            ChatRepositoryFailure.ReferenceNotFound => ChatToolAnswer.Failed($"The repository {repository.Path} has no default branch with a commit."),
            ChatRepositoryFailure.TooLarge => ChatToolAnswer.Failed(
                $"The repository {repository.Path} is too large for the chat. It exceeds the repository size limit of {scope.ClientName}."),
            ChatRepositoryFailure.StillCopying => ChatToolAnswer.Failed(
                $"ProPR still copies the repository {repository.Path} for its first read. The copy continues in the background, so the user can ask again in a few minutes."),
            ChatRepositoryFailure.Unsupported => ChatToolAnswer.Failed(
                $"The connection of {scope.ClientName} does not allow ProPR to read the files of {repository.Path} with git."),
            _ => ChatToolAnswer.Failed($"ProPR could not read the files of {repository.Path} from {repository.Provider}."),
        };

    private string DefaultReadOf(ChatScopeRepository repository, IChatRepositoryFiles? head) =>
        !this.IsOfThePullRequest(repository) ? "the default branch"
        : head is null ? $"the head of pull request #{Number(context.PullRequest!.Number)}"
        : $"the head of pull request #{Number(context.PullRequest!.Number)} at commit {ShortSha(head)}";

    private ChatToolAnswer MatchesOf(
        ChatScopeRepository repository,
        IChatRepositoryFiles files,
        IReadOnlyList<string> matches,
        bool truncated,
        IReadOnlyList<RepositorySearchLimitation> limitations,
        string unit)
    {
        // A skipped file can hold a match, so the model learns how many files the search left out. Binary files hold no text.
        var skipped = limitations.Count(limitation =>
            limitation.Reason is RepositorySearchLimitationReasons.ProviderFetchFailed
                or RepositorySearchLimitationReasons.UnreadableFile
                or RepositorySearchLimitationReasons.MissingOnBranch);
        var stopped = limitations.FirstOrDefault(limitation => limitation.Reason == RepositorySearchLimitationReasons.RegexTimedOut);
        var notes = new StringBuilder();
        if (skipped > 0)
        {
            notes.Append(CultureInfo.InvariantCulture, $" The search left out {skipped} files that are too large or not readable.");
        }

        if (stopped is not null)
        {
            notes.Append(CultureInfo.InvariantCulture, $" The search stopped at {stopped.Path}, because the pattern took too long.");
        }

        return this.Below(
            count => $"{SourceLine(repository, files)}, {Number(count)} matching {unit}"
                     + $"{(truncated || count < matches.Count ? ", and there are more. Use a longer query, pathPrefix or fileGlob." : ".")}{notes}",
            matches,
            count => $"{Number(count)} matching {unit} in {repository.Path}",
            repository);
    }

    private static ChatToolAnswer InvalidSearch(IReadOnlyList<RepositorySearchLimitation> limitations) =>
        ChatToolAnswer.Failed($"The search is invalid: {limitations.FirstOrDefault()?.Message ?? "the query is empty."}");

    // Puts the lines below the title that states their number, as many as fit into the result. The call fails when the title
    // and the first line do not fit, because a repetition of the call could not return more.
    private ChatToolAnswer Below(Func<int, string> title, IReadOnlyList<string> lines, Func<int, string> summary, ChatScopeRepository repository)
    {
        var count = lines.Count;
        var length = lines.Sum(line => line.Length + 1);
        while (count > 0 && title(count).Length + length > maxResultCharacters)
        {
            count--;
            length -= lines[count].Length + 1;
        }

        return count == 0 && lines.Count > 0
            ? LimitTooSmall(maxResultCharacters)
            : ChatToolAnswer.Ok(string.Join('\n', lines.Take(count).Prepend(title(count))), summary(count), repository.Key);
    }

    // A line that alone exceeds the result, such as in a minified file, comes in parts.
    private IReadOnlyList<string> PartsOf(string line) => ChatTextParts.Split(line.TrimEnd('\r'), Math.Max(2, maxResultCharacters / 2));

    private string Numbered(int number, string line, int part)
    {
        var parts = this.PartsOf(line);
        var text = $"{Number(number)} | {parts[part - 1]}";
        return parts.Count == 1 ? text
            : part == parts.Count ? $"{text} [part {Number(part)} of {Number(part)} of this line]"
            : $"{text} [part {Number(part)} of {Number(parts.Count)} of this line. Call {GetFileContent} with startLine {Number(number)} and linePart {Number(part + 1)} for the next part.]";
    }

    private string SourceLine(ChatScopeRepository repository, IChatRepositoryFiles files)
    {
        var reference = files.Branch is { } branch ? $"branch {branch}" : $"head of pull request #{Number(context.PullRequest?.Number ?? 0)}";
        return $"{repository.Path} at {ShortSha(files)} ({reference})";
    }

    private static string ShortSha(IChatRepositoryFiles files) => files.CommitSha.Length > 10 ? files.CommitSha[..10] : files.CommitSha;

    private static string RepositoryIn(AIFunctionArguments arguments) => Shown(arguments, "repository");

    private static string Shown(AIFunctionArguments arguments, string name) => Cut(Text(arguments, name) ?? "?", MaxEchoedCharacters);
}
