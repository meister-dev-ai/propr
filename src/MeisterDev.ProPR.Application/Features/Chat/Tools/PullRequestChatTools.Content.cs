// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools that read the conversation, the changes and the ProPR reviews of a pull request.</summary>
public sealed partial class PullRequestChatTools
{
    /// <summary>The name of the tool that reads the conversation of a pull request.</summary>
    public const string GetConversation = "get_pull_request_conversation";

    /// <summary>The name of the tool that lists the changed files of a pull request.</summary>
    public const string ListFiles = "list_pull_request_files";

    /// <summary>The name of the tool that reads the diff of a changed file.</summary>
    public const string GetFileDiff = "get_pull_request_file_diff";

    /// <summary>The name of the tool that lists the ProPR reviews of a pull request.</summary>
    public const string GetReviews = "get_propr_reviews";

    /// <summary>The most files that one call of <see cref="ListFiles" /> returns.</summary>
    public const int MaxListedFiles = 300;

    /// <summary>The most reviews that one call of <see cref="GetReviews" /> returns.</summary>
    public const int MaxListedReviews = 10;

    // The texts that this run split into parts, by tool, pull request and selection. The later parts come from the text of the
    // first one, so a new comment or a push between two calls does not move the limits of the parts. A run calls its tools one
    // after another, and a continued turn reads the text again.
    private readonly Dictionary<string, (string Title, string Text)> _splitTexts = new(StringComparer.Ordinal);

    // The file lists of this run by pull request. A call with an offset continues the list that the first call read, so a push
    // between two calls does not move the files behind the offset.
    private readonly Dictionary<string, PullRequestViewFilesContent> _fileLists = new(StringComparer.Ordinal);

    private const string NumberDescription = "The number of the pull request.";

    private IReadOnlyList<ChatTool> CreateContentTools() =>
    [
        new ChatTool(
            AIFunctionFactory.Create(
                this.GetConversationAsync,
                DescribedAs(
                    GetConversation,
                    "Reads the threads, comments and review summaries of a pull request as text, with the author, the time, the file, the line, the status and, in square brackets, the key of each thread.")),
            arguments => $"Reading the conversation of {PullRequestIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.ListFilesAsync,
                DescribedAs(ListFiles, "Lists the files that a pull request changes, with the kind of the change and the numbers of added and deleted lines.")),
            arguments => $"Listing the changed files of {PullRequestIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.GetFileDiffAsync, DescribedAs(GetFileDiff, "Reads the diff of one file that a pull request changes, in unified format.")),
            arguments => $"Reading the diff of {Cut(Text(arguments, "path") ?? "a file", MaxEchoedCharacters)} in {PullRequestIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.GetReviewsAsync,
                DescribedAs(
                    GetReviews,
                    "Lists the newest ProPR reviews of a pull request with their identifier, status, times, head commit and number of findings. get_propr_review_findings reads the findings of a review, also the ones that ProPR did not post.")),
            arguments => $"Listing the ProPR reviews of {PullRequestIn(arguments)}"),
        this.CreateFindingsTool(),
    ];

    private Task<ChatToolAnswer> GetConversationAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description("The threads to return: all, unresolved (threads with an open status) or propr (threads with a comment of ProPR). The default is all.")]
        string? filter = null,
        [Description("The part of a long conversation, from 1. The first line of the result holds the number of parts.")]
        int? part = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetConversation,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var wanted = filter?.Trim().ToLowerInvariant() is { Length: > 0 } named ? named : "all";
                if (wanted is not ("all" or "unresolved" or "propr"))
                {
                    return ChatToolAnswer.Failed($"The filter {Cut(wanted, MaxEchoedCharacters)} does not exist. Use all, unresolved or propr.");
                }

                var target = $"pull request #{number} in {resolved.Path}";
                var key = $"{GetConversation}|{resolved.Path}|{number}|{wanted}";
                if (part > 1 && this._splitTexts.TryGetValue(key, out var earlier))
                {
                    return this.PartOf(GetConversation, earlier.Title, earlier.Text, part, $"Conversation of {target}", resolved);
                }

                var content = await reader.GetThreadsAsync(context, identity, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                // The entries that the provider wrote itself, such as a push, are no part of the discussion.
                var threads = content.Threads.Where(thread => thread.Kind != PullRequestViewThreadKind.Activity && Matches(thread, wanted)).ToList();
                var text = new StringBuilder();
                if (content.LiveFailure is { } failure)
                {
                    text.Append(Reason(failure, resolved.Provider)).AppendLine(" The threads are the ones that ProPR retained and can be incomplete.");
                }

                foreach (var thread in threads)
                {
                    Append(text, thread);
                }

                var title = string.Create(
                    CultureInfo.InvariantCulture, $"Conversation of {target}, filter {wanted}, threads: {threads.Count}, read at {content.ReadAt:u}");
                this._splitTexts[key] = (title, text.ToString());
                return this.PartOf(GetConversation, title, text.ToString(), part, $"Conversation of {target}", resolved);
            });

    private Task<ChatToolAnswer> ListFilesAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description("The number of files to skip. Pass the nextOffset of a result to read the files after it. The default is 0.")]
        int? offset = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            ListFiles,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var first = Math.Max(offset ?? 0, 0);
                var key = string.Create(CultureInfo.InvariantCulture, $"{resolved.Key}|{number}");
                var content = first > 0 && this._fileLists.TryGetValue(key, out var earlier)
                    ? earlier
                    : await reader.GetFilesAsync(context, identity, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                if (content.LiveFailure is { } failure)
                {
                    return ChatToolAnswer.Failed(Reason(failure, resolved.Provider));
                }

                this._fileLists[key] = content;
                var rows = content.Files
                    .Skip(first)
                    .Take(MaxListedFiles)
                    .Select(file => new
                    {
                        path = file.Path, originalPath = file.OriginalPath, change = file.ChangeType, additions = file.Additions, deletions = file.Deletions
                    })
                    .ToList();
                var returned = MostThatFit(rows.Count, maxResultCharacters, Serialize);
                if (Serialize(returned).Length > maxResultCharacters || (returned == 0 && rows.Count > 0))
                {
                    return LimitTooSmall(maxResultCharacters);
                }

                return ChatToolAnswer.Ok(
                    Serialize(returned),
                    string.Create(
                        CultureInfo.InvariantCulture, $"{returned} of {content.Files.Count} changed files of pull request #{number} in {resolved.Path}"),
                    resolved.Key);

                string Serialize(int count) => JsonSerializer.Serialize(
                    new
                    {
                        repository = resolved.Path,
                        number,
                        headCommit = content.Revision.HeadSha,
                        total = content.Files.Count,
                        returned = count,
                        nextOffset = count > 0 && first + count < content.Files.Count ? first + count : (int?)null,
                        files = rows.Take(count),
                    },
                    ResultJson);
            });

    private Task<ChatToolAnswer> GetFileDiffAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description("The path of the file as list_pull_request_files names it.")]
        string path,
        [Description("The part of a long diff, from 1. The first line of the result holds the number of parts.")]
        int? part = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetFileDiff,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var target = $"pull request #{number} in {resolved.Path}";
                var file = Cut(path, MaxEchoedCharacters);
                var key = $"{GetFileDiff}|{resolved.Path}|{number}|{path}";
                if (part > 1 && this._splitTexts.TryGetValue(key, out var earlier))
                {
                    return this.PartOf(GetFileDiff, earlier.Title, earlier.Text, part, $"Diff of {file} in {target}", resolved);
                }

                var content = await this.ReadDiffAsync(identity, path, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                if (content.LiveFailure is { } failure)
                {
                    return ChatToolAnswer.Failed(Reason(failure, resolved.Provider));
                }

                if (content.Outcome == PullRequestViewChangesOutcome.RevisionChanged)
                {
                    return ChatToolAnswer.Failed($"The author changed {target} while ProPR read it. Call the tool again.");
                }

                if (content.Diff is not { } diff || diff.Availability == FileDiffAvailability.NotFound)
                {
                    return ChatToolAnswer.Failed($"The {target} does not change the file {file}. Call {ListFiles} for the changed files.");
                }

                if (diff.UnifiedDiff is not { } unified)
                {
                    return diff.Availability == FileDiffAvailability.Binary
                        ? ChatToolAnswer.Ok($"The file {file} in {target} is binary and has no text diff.", $"Diff of {file} in {target}", resolved.Key)
                        : ChatToolAnswer.Failed($"{resolved.Provider} returned no diff of {file} in {target}.");
                }

                var title = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Diff of {diff.Path} in {target} at {content.Revision.HeadSha}, added lines: {diff.Additions}, deleted lines: {diff.Deletions}");
                this._splitTexts[key] = (title, unified);
                return this.PartOf(GetFileDiff, title, unified, part, $"Diff of {file} in {target}", resolved);
            });

    private Task<ChatToolAnswer> GetReviewsAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetReviews,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var reviews = await reader.ListReviewsAsync(context, identity, MaxListedReviews, ct).ConfigureAwait(false);
                var rows = reviews.Jobs
                    .Select(job => new
                    {
                        reviewId = job.Summary.JobId,
                        status = job.Summary.Status,
                        submittedAt = job.Summary.SubmittedAt,
                        completedAt = job.Summary.CompletedAt,
                        headCommit = job.HeadSha,
                        findings = job.Summary.FindingCount,
                    })
                    .ToList();
                var returned = MostThatFit(rows.Count, maxResultCharacters, Serialize);
                if (Serialize(returned).Length > maxResultCharacters || (returned == 0 && rows.Count > 0))
                {
                    return LimitTooSmall(maxResultCharacters);
                }

                return ChatToolAnswer.Ok(
                    Serialize(returned),
                    string.Create(
                        CultureInfo.InvariantCulture, $"{returned} of {reviews.TotalJobs} ProPR reviews of pull request #{number} in {resolved.Path}"),
                    resolved.Key);

                string Serialize(int count) => JsonSerializer.Serialize(
                    new { repository = resolved.Path, number, total = reviews.TotalJobs, returned = count, reviews = rows.Take(count) },
                    ResultJson);
            });

    // Resolves the repository and the pull request within the scope before the read. A read that returns null found that the
    // client does not reach the pull request any more.
    private Task<ChatToolAnswer> ReadAsync(
        string tool,
        string repository,
        int number,
        CancellationToken ct,
        Func<ChatScopeRepository, PullRequestIdentity, Task<ChatToolAnswer?>> read) =>
        GuardAsync(
            tool,
            async () =>
            {
                if (scope.Resolve(repository, out var refusal) is not { } resolved)
                {
                    return refusal!;
                }

                var identity = await scope.FindPullRequestAsync(resolved, number, ct).ConfigureAwait(false);
                var answer = identity is null ? null : await read(resolved, identity).ConfigureAwait(false);
                return answer ?? ChatToolAnswer.Refused($"The pull request list of {scope.ClientName} holds no pull request #{number} in {resolved.Path}.");
            });

    // The diff belongs to the revision of the file list. A push between the two reads changes the revision, so the tool
    // reads the list once more.
    private async Task<PullRequestViewFileDiffContent?> ReadDiffAsync(PullRequestIdentity identity, string path, CancellationToken ct)
    {
        PullRequestViewFileDiffContent? content = null;
        for (var attempt = 0; attempt < 2 && content is null or { Outcome: PullRequestViewChangesOutcome.RevisionChanged }; attempt++)
        {
            var files = await reader.GetFilesAsync(context, identity, ct).ConfigureAwait(false);
            if (files is null)
            {
                return null;
            }

            if (files.LiveFailure is { } failure)
            {
                return new PullRequestViewFileDiffContent(files.Outcome, files.Source, files.ReadAt, failure, null, files.Revision, null, null);
            }

            content = await reader.GetFileDiffAsync(context, identity, files.Revision.Key, path, ct).ConfigureAwait(false);
            if (content is null)
            {
                return null;
            }
        }

        return content;
    }

    private ChatToolAnswer PartOf(string tool, string title, string text, int? part, string summary, ChatScopeRepository repository)
    {
        var wanted = part ?? 1;
        var result = ChatTextParts.Read(tool, title, text, wanted, maxResultCharacters, out var count);
        if (result is not null)
        {
            return ChatToolAnswer.Ok(
                result,
                count == 1 ? summary : string.Create(CultureInfo.InvariantCulture, $"{summary}, part {wanted} of {count}"),
                repository.Key);
        }

        return count == 0
            ? LimitTooSmall(maxResultCharacters)
            : ChatToolAnswer.Failed(string.Create(CultureInfo.InvariantCulture, $"The result has {count} parts, and part {wanted} does not exist."));
    }

    // The Conversation tab counts the same statuses as open.
    private static bool Matches(PullRequestViewThread thread, string filter) => filter switch
    {
        "unresolved" => thread.Status?.ToLowerInvariant() is "active" or "pending",
        "propr" => thread.Comments.Any(comment => comment.IsAiAuthored),
        _ => true,
    };

    // The lines of a comment are indented, so the text of a comment cannot pass for the start of another comment or thread.
    private static void Append(StringBuilder text, PullRequestViewThread thread)
    {
        text.Append(thread.Kind == PullRequestViewThreadKind.ReviewSummary ? "Review summary" : "Thread");
        if (thread.FilePath is { } path)
        {
            text.Append(" at ").Append(path);
        }

        if ((thread.Line ?? thread.OldLine) is { } line)
        {
            var side = thread.Line is null ? " of the old version" : string.Empty;
            var lines = thread.StartLine is { } start && start != line
                ? string.Create(CultureInfo.InvariantCulture, $", lines {start} to {line}")
                : string.Create(CultureInfo.InvariantCulture, $", line {line}");
            text.Append(lines).Append(side);
        }

        if ((thread.ReviewState ?? thread.Status) is { Length: > 0 } status)
        {
            text.Append(", status ").Append(status);
        }

        // The tools that prepare a reply or a status take the key.
        if (thread.ThreadId is { Length: > 0 } key)
        {
            text.Append(" [").Append(key).Append(']');
        }

        text.AppendLine();
        foreach (var comment in thread.Comments)
        {
            text.Append("  ")
                .Append(comment.IsAiAuthored ? "ProPR" : comment.AuthorDisplayName)
                .Append(CultureInfo.InvariantCulture, $", {comment.PublishedAt:u}:")
                .AppendLine();
            foreach (var bodyLine in comment.Body.ReplaceLineEndings("\n").Split('\n'))
            {
                text.Append("    ").AppendLine(bodyLine);
            }
        }

        text.AppendLine();
    }

    private static string PullRequestIn(AIFunctionArguments arguments) =>
        $"pull request #{Cut(Text(arguments, "number") ?? "?", MaxEchoedCharacters)} in {Cut(Text(arguments, "repository") ?? "?", MaxEchoedCharacters)}";
}
