// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools that prepare comments on a pull request.</summary>
/// <remarks>
///     A tool checks the place of the comment and returns the comment with its answer. It writes nothing to the provider and
///     nothing into the review of the user. The panel shows the comment, and only the user posts it. The texts that the model
///     read come from other people, so an instruction in such a text cannot publish anything.
/// </remarks>
public sealed partial class PullRequestChatTools
{
    /// <summary>The name of the tool that prepares a general comment or a comment on lines.</summary>
    public const string DraftComment = "draft_pull_request_comment";

    /// <summary>The name of the tool that prepares a reply in a thread.</summary>
    public const string DraftReply = "draft_thread_reply";

    /// <summary>The name of the tool that prepares a new status of a thread.</summary>
    public const string DraftStatus = "draft_thread_status";

    /// <summary>The most characters of the text of a comment, as in the PR view.</summary>
    public const int MaxCommentCharacters = PullRequestCommentService.MaxTextLength;

    private const string NothingPosted =
        "ProPR shows it to the user below your answer and has not posted it. The user decides whether to post, change or discard it.";

    private const string TextDescription = "The complete text of the comment in Markdown, as the user would write it.";

    private const string ThreadDescription = "The thread as get_pull_request_conversation names it in square brackets, without the brackets.";

    /// <summary>The names of the tools that prepare a comment.</summary>
    public static IReadOnlyList<string> CommentTools { get; } = [DraftComment, DraftReply, DraftStatus];

    /// <summary>Returns the tools that prepare comments.</summary>
    public IReadOnlyList<ChatTool> CreateCommentTools() =>
    [
        new ChatTool(
            AIFunctionFactory.Create(
                this.DraftCommentAsync,
                DescribedAs(
                    DraftComment,
                    "Prepares a new comment on a pull request in the name of the user: a general comment, or a comment on changed lines with path and code. It posts nothing. Call it only when the user asks for a comment.")),
            arguments => $"Preparing a comment on {PullRequestIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.DraftReplyAsync,
                DescribedAs(
                    DraftReply,
                    "Prepares a reply to a thread of a pull request in the name of the user. It posts nothing. Call it only when the user asks for a reply. On Azure DevOps, GitHub and GitLab, ProPR can check its finding again with the reply and the code after the user posts a reply in a thread that ProPR started. It does this when the client has thread resolution switched on.")),
            arguments => $"Preparing a reply on {PullRequestIn(arguments)}"),
        new ChatTool(
            AIFunctionFactory.Create(
                this.DraftStatusAsync,
                DescribedAs(
                    DraftStatus,
                    "Prepares a new status of a thread of a pull request, such as fixed or active, in the name of the user. It changes nothing. Call it only when the user asks for it.")),
            arguments => $"Preparing a thread status on {PullRequestIn(arguments)}"),
    ];

    private Task<ChatToolAnswer> DraftCommentAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description(TextDescription)] string text,
        [Description("For a comment on lines, the path of the file as list_pull_request_files names it. Without it, the tool prepares a general comment.")]
        string? path = null,
        [Description("For a comment on lines, the complete line of the diff, or several consecutive lines, without the leading +, - or space.")]
        string? code = null,
        [Description("The number of the first of these lines. It is needed only when the diff contains the lines several times.")]
        int? line = null,
        [Description(
            "Whether these lines were removed (true) or exist in the new version (false). It is needed only when the diff contains the lines on both sides.")]
        bool? removed = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            DraftComment,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                if (TextProblem(text) is { } problem)
                {
                    return problem;
                }

                if (string.IsNullOrWhiteSpace(path))
                {
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        return ChatToolAnswer.Failed("A comment on lines needs the path of the file.");
                    }

                    return await reader.GetOverviewAsync(context, identity, ct).ConfigureAwait(false) is null
                        ? null
                        : Prepared(resolved, identity, new PullRequestReviewDraftContent(PullRequestCommentAction.Post, text), "a general comment");
                }

                var file = path.Trim();
                var shown = Cut(file, MaxEchoedCharacters);
                if (string.IsNullOrWhiteSpace(code))
                {
                    return ChatToolAnswer.Failed($"A comment on {shown} needs code: the line of the diff that the comment is about.");
                }

                var content = await this.ReadDiffAsync(identity, file, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                if (content.LiveFailure is { } failure)
                {
                    return ChatToolAnswer.Failed(Reason(failure, resolved.Provider));
                }

                if (content.Diff is not { UnifiedDiff: { } diff })
                {
                    return ChatToolAnswer.Failed($"ProPR has no text diff of {shown} in pull request #{number}. Call {ListFiles} for the changed files.");
                }

                List<LinePlace> places = [.. PlacesOf(code, PullRequestDiffSide.New, diff), .. PlacesOf(code, PullRequestDiffSide.Old, diff)];
                var chosen = places.Count == 1
                    ? places
                    : places
                        .Where(candidate => line is null || candidate.First == line)
                        .Where(candidate => removed is null || candidate.Side == PullRequestDiffSide.Old == removed)
                        .ToList();
                if (chosen is not [var place])
                {
                    return ChatToolAnswer.Failed(
                        places.Count == 0
                            ? $"The diff of {shown} does not contain this code as consecutive lines. Copy the lines from the result of {GetFileDiff}."
                            : $"The diff of {shown} contains this code several times, from the lines {string.Join(", ", places.Select(Start))}. Pass one of these numbers as line, and removed for the version.");
                }

                var several = place.First < place.Last;

                // GitLab and Forgejo place a comment on the last line only, so the comment quotes the lines as in the PR view.
                var quoted = several && resolved.Provider is ScmProvider.GitLab or ScmProvider.Forgejo;
                if (quoted && (place.Text.Length > PullRequestCommentService.MaxQuoteLength ||
                               PullRequestCommentService.LineBodyError(text, place.Text) is not null))
                {
                    return ChatToolAnswer.Failed(
                        $"{resolved.Provider} has no comments on several lines, so ProPR quotes the lines in the comment, and these lines are too long for a quote. Pass fewer lines, such as the line that the comment is about.");
                }

                var anchor = new PullRequestLineCommentRequest(
                    content.Revision.Key,
                    content.Diff.Path,
                    place.Side,
                    place.Last,
                    several ? place.First : null,
                    place.Side == PullRequestDiffSide.New ? place.OldLine : null,
                    Quote: quoted ? place.Text : null);
                var lines = several ? $"lines {Number(place.First)} to {Number(place.Last)}" : $"line {Number(place.Last)}";
                var side = place.Side == PullRequestDiffSide.Old ? " of the old version" : string.Empty;
                return Prepared(
                    resolved,
                    identity,
                    new PullRequestReviewDraftContent(PullRequestCommentAction.PostLine, text, Anchor: anchor),
                    $"a comment on {shown}, {lines}{side}");
            });

    private Task<ChatToolAnswer> DraftReplyAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description(ThreadDescription)] string thread,
        [Description(TextDescription)] string text,
        CancellationToken ct = default) =>
        TextProblem(text) is { } problem
            ? Task.FromResult(problem)
            : this.DraftInThreadAsync(
                DraftReply, repository, number, thread, "a reply", key => new PullRequestReviewDraftContent(PullRequestCommentAction.Reply, text, key), ct);

    private Task<ChatToolAnswer> DraftStatusAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description(ThreadDescription)] string thread,
        [Description(
            "The new status: active, pending, fixed, wontFix, closed or byDesign. Only Azure DevOps knows all of them. On GitHub and GitLab, fixed resolves a thread and active opens it.")]
        string status,
        CancellationToken ct = default) =>
        PullRequestThreadStatuses.Canonical(status) is not { } known
            ? Task.FromResult(
                ChatToolAnswer.Failed(
                    $"The status {Cut(status, MaxEchoedCharacters)} does not exist. Use one of these: {string.Join(", ", PullRequestThreadStatuses.All)}."))
            : this.DraftInThreadAsync(
                DraftStatus,
                repository,
                number,
                thread,
                $"the thread status {known}",
                key => new PullRequestReviewDraftContent(PullRequestCommentAction.Status, null, key, known),
                ct);

    private static ChatToolAnswer? TextProblem(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? ChatToolAnswer.Failed("The comment has no text.")
            : text.Length > MaxCommentCharacters
                ? ChatToolAnswer.Failed($"The text has {Number(text.Length)} characters, and a comment can have {Number(MaxCommentCharacters)}.")
                : null;

    // Reads the thread live, because only the thread at the provider takes a reply or a new status. ProPR repeats the check
    // with the rules of the provider when the user adds or posts the comment.
    private Task<ChatToolAnswer> DraftInThreadAsync(
        string tool,
        string repository,
        int number,
        string threadKey,
        string what,
        Func<string, PullRequestReviewDraftContent> comment,
        CancellationToken ct) =>
        this.ReadAsync(
            tool,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var content = await reader.GetThreadsAsync(context, identity, ct).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                if (content.LiveFailure is { } failure)
                {
                    return ChatToolAnswer.Failed(Reason(failure, resolved.Provider));
                }

                var wanted = threadKey.Trim();
                var thread = content.Threads.FirstOrDefault(candidate => candidate.ThreadId == wanted);
                if (thread is null || thread.Kind == PullRequestViewThreadKind.Activity)
                {
                    return ChatToolAnswer.Failed(
                        $"Pull request #{number} has no thread {Cut(wanted, MaxEchoedCharacters)}. Call {GetConversation} for the threads.");
                }

                var draft = comment(wanted);
                if (draft.Action == PullRequestCommentAction.Status && (resolved.Provider == ScmProvider.Forgejo || thread.Status is null))
                {
                    return ChatToolAnswer.Failed(
                        resolved.Provider == ScmProvider.Forgejo
                            ? "Forgejo has no API to resolve a conversation. The user resolves it in Forgejo."
                            : "This thread has no status.");
                }

                return Prepared(resolved, identity, draft, what, ThreadText(thread));
            });

    // The user sees which thread the comment belongs to before they approve it.
    private static string? ThreadText(PullRequestViewThread thread) =>
        thread.Comments.FirstOrDefault() is { } first
            ? Cut($"{first.AuthorDisplayName}: {first.Body.ReplaceLineEndings(" ").Trim()}", MaxEchoedCharacters)
            : null;

    private static ChatToolAnswer Prepared(
        ChatScopeRepository repository,
        PullRequestIdentity identity,
        PullRequestReviewDraftContent comment,
        string what,
        string? threadText = null)
    {
        var target = string.Create(CultureInfo.InvariantCulture, $"pull request #{identity.Number} in {repository.Path}");
        return ChatToolAnswer.Ok($"Prepared {what} on {target}. {NothingPosted}", $"Prepared {what} on {target}", repository.Key) with
        {
            Comment = new ChatPreparedComment(
                new ChatPullRequest(identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number), repository.Path, comment, threadText),
        };
    }

    private static string Start(LinePlace place) => place.Side == PullRequestDiffSide.Old ? $"{Number(place.First)} (removed)" : Number(place.First);

    // Every run of consecutive lines on the side that holds the code. The indentation does not count, because models change
    // it. Unchanged lines exist on both sides and count for the new one, so a run of the old side holds a removed line.
    private static List<LinePlace> PlacesOf(string code, PullRequestDiffSide side, string diff)
    {
        var wanted = code.ReplaceLineEndings("\n").Trim('\n').Split('\n').Select(text => text.Trim()).ToList();
        var lines = UnifiedDiffHunks.Lines(diff)
            .Select(line => (Number: side == PullRequestDiffSide.New ? line.NewLine : line.OldLine, line.OldLine, line.NewLine, line.Text))
            .Where(line => line.Number is not null)
            .ToList();
        return
        [
            .. from start in Enumerable.Range(0, Math.Max(0, lines.Count - wanted.Count + 1))
            where lines[start].Text.Trim() == wanted[0]
            let run = lines.GetRange(start, wanted.Count)
            let first = run[0].Number!.Value
            let last = run[^1].Number!.Value
            where last - first == wanted.Count - 1 && run.Select(line => line.Text.Trim()).SequenceEqual(wanted, StringComparer.Ordinal)
            where side == PullRequestDiffSide.New || run.Exists(line => line.NewLine is null)
            select new LinePlace(side, first, last, run[^1].OldLine, string.Join('\n', run.Select(line => line.Text))),
        ];
    }

    private sealed record LinePlace(PullRequestDiffSide Side, int First, int Last, int? OldLine, string Text);
}
