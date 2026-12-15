// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Globalization;
using System.Text;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tool that reads the findings that ProPR stored for a review of a pull request.</summary>
/// <remarks>
///     <para>
///         The findings come from the stored result of the review job, which the console shows with the trace of the review:
///         the findings that the review kept, with their risk assessment and classification, and the findings that verification
///         or the final gate withheld, with the reason code. A user with at least the role <see cref="ClientRole.ClientViewer" />
///         reads the result and the trace of a review in the console, so the tool returns withheld findings to the same roles.
///     </para>
///     <para>
///         The stored result does not record the thread of a finding. The tool finds it among the threads of the pull request:
///         a thread whose first comment of ProPR the same review job posted, at the file and the line of the finding, or with
///         the start of the text of the finding.
///     </para>
/// </remarks>
public sealed partial class PullRequestChatTools
{
    /// <summary>The name of the tool that reads the stored findings of a ProPR review.</summary>
    public const string GetReviewFindings = "get_propr_review_findings";

    /// <summary>The lowest role that reads the withheld findings of a review, as in the trace of the review in the console.</summary>
    public const ClientRole WithheldFindingsRole = ClientRole.ClientViewer;

    /// <summary>The most reviews of a pull request among which the tool looks for the requested review.</summary>
    public const int MaxSearchedReviews = PullRequestViewService.MaxPageSize;

    // The number of letters and digits at the start of a finding that the comment of a thread has to contain.
    private const int MatchedCharacters = 60;

    private ChatTool CreateFindingsTool() =>
        new(
            AIFunctionFactory.Create(
                this.GetReviewFindingsAsync,
                DescribedAs(
                    GetReviewFindings,
                    "Reads the findings that ProPR stored for one of its reviews of a pull request, by default the newest completed review. Each finding has a key that stays the same for the review, the file and the line, the text, the classification, the kinds, the risk with impact and likelihood, the confidence with its reason and the pass that found it. A finding is published (with the key of its thread in square brackets), not posted (the publication settings of the client held it back or listed it in the summary, or the thread no longer exists) or withheld by verification or the final gate (with the reason).")),
            arguments => $"Reading the findings of a ProPR review of {PullRequestIn(arguments)}");

    private Task<ChatToolAnswer> GetReviewFindingsAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(NumberDescription)] int number,
        [Description("The review as get_propr_reviews names it in reviewId. Without it, the tool reads the newest completed review.")]
        string? review = null,
        [Description("The findings to return: all, published, notposted or withheld. The default is all.")]
        string? filter = null,
        [Description("The part of a long result, from 1. The first line of the result holds the number of parts.")]
        int? part = null,
        CancellationToken ct = default) =>
        this.ReadAsync(
            GetReviewFindings,
            repository,
            number,
            ct,
            async (resolved, identity) =>
            {
                var wanted = filter?.Trim().ToLowerInvariant() is { Length: > 0 } named ? named : "all";
                if (wanted is not ("all" or "published" or "notposted" or "withheld"))
                {
                    return ChatToolAnswer.Failed($"The filter {Cut(wanted, MaxEchoedCharacters)} does not exist. Use all, published, notposted or withheld.");
                }

                Guid? requested = null;
                if (!string.IsNullOrWhiteSpace(review))
                {
                    if (!Guid.TryParse(review.Trim(), out var id))
                    {
                        return ChatToolAnswer.Failed(
                            $"The review {Cut(review.Trim(), MaxEchoedCharacters)} is no review identifier. Call {GetReviews} for the reviews of the pull request.");
                    }

                    requested = id;
                }

                var target = $"pull request #{number} in {resolved.Path}";
                var reviews = await reader.ListReviewsAsync(context, identity, MaxSearchedReviews, ct).ConfigureAwait(false);
                var jobs = reviews.Jobs.Where(job => job.ClientId == context.Client.ClientId).ToList();
                var job = requested is { } jobId
                    ? jobs.FirstOrDefault(candidate => candidate.Summary.JobId == jobId)
                    : jobs.FirstOrDefault(candidate => candidate.Summary.Status == JobStatus.Completed);
                if (job is null)
                {
                    // The search reads one page of reviews. When the pull request has more reviews than that page, an older
                    // completed review can exist, so the answer states the limit of the search.
                    if (requested is null && reviews.TotalJobs > reviews.Jobs.Count)
                    {
                        return ChatToolAnswer.Ok(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"None of the newest {MaxSearchedReviews} ProPR reviews of {target} is a completed review of this client. The tool does not search older reviews."),
                            $"No completed ProPR review among the newest reviews of {target}",
                            resolved.Key);
                    }

                    return requested is null
                        ? ChatToolAnswer.Ok($"ProPR has no completed review of {target}.", $"No completed ProPR review of {target}", resolved.Key)
                        : ChatToolAnswer.Failed(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"The newest {MaxSearchedReviews} ProPR reviews of {target} do not contain the review {requested}. Call {GetReviews} for the reviews of the pull request."));
                }

                var reviewId = job.Summary.JobId;
                var key = string.Create(CultureInfo.InvariantCulture, $"{GetReviewFindings}|{resolved.Path}|{number}|{reviewId}|{wanted}");
                var summary = $"Findings of a ProPR review of {target}";
                if (part > 1 && this._splitTexts.TryGetValue(key, out var earlier))
                {
                    return this.PartOf(GetReviewFindings, earlier.Title, earlier.Text, part, summary, resolved);
                }

                var result = await reader.GetReviewResultAsync(context, reviewId, ct).ConfigureAwait(false);
                if (result is null)
                {
                    return ChatToolAnswer.Ok(
                        $"The review {reviewId} of {target} has the status {job.Summary.Status} and no stored findings.",
                        $"No stored findings of a ProPR review of {target}",
                        resolved.Key);
                }

                // The withheld findings have no thread, so the filter withheld reads no threads and the title leaves out the
                // publication states of the kept findings.
                var readsThreads = wanted != "withheld";
                PullRequestViewThreadsContent? threads = null;
                if (readsThreads && result.Comments.Count > 0)
                {
                    threads = await reader.GetThreadsAsync(context, identity, ct).ConfigureAwait(false);
                    if (threads is null)
                    {
                        return null;
                    }
                }

                var threadKeys = threads is null ? new Dictionary<int, string>() : ThreadsOf(result.Comments, threads.Threads, reviewId);
                var seesWithheld = context.Role >= WithheldFindingsRole;
                var stored = Findings(result, threadKeys, seesWithheld).ToList();
                var findings = stored.Where(finding => wanted == "all" || finding.State == wanted).ToList();

                var text = new StringBuilder();
                if (threads?.LiveFailure is { } failure)
                {
                    text.Append(Reason(failure, resolved.Provider))
                        .AppendLine(" The threads are the ones that ProPR retained, so a published finding can show as not posted.");
                }

                if (!seesWithheld && result.WithheldFindings.Count > 0)
                {
                    text.AppendLine("The role of the user does not show the findings that verification withheld, so the result leaves them out.");
                }

                foreach (var finding in findings)
                {
                    Append(text, finding);
                }

                var counts = stored.GroupBy(finding => finding.State).ToDictionary(group => group.Key, group => group.Count());
                var completed = job.Summary.CompletedAt is { } at ? string.Create(CultureInfo.InvariantCulture, $", completed at {at:u}") : string.Empty;
                var states = readsThreads
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"published {counts.GetValueOrDefault("published")}, not posted {counts.GetValueOrDefault("notposted")}, withheld {counts.GetValueOrDefault("withheld")}")
                    : string.Create(CultureInfo.InvariantCulture, $"kept {result.Comments.Count}, withheld {counts.GetValueOrDefault("withheld")}");
                var title = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Findings of the ProPR review {reviewId} of {target}, status {job.Summary.Status}, head commit {job.HeadSha ?? "unknown"}{completed}, filter {wanted}, findings: {findings.Count} ({states})");
                this._splitTexts[key] = (title, text.ToString());
                return this.PartOf(GetReviewFindings, title, text.ToString(), part, summary, resolved);
            });

    // The key of a finding is its place in the stored result, so it stays the same for every filter and every call: c for
    // the findings that the review kept, w for the withheld ones.
    private static IEnumerable<StoredFinding> Findings(ReviewResult result, IReadOnlyDictionary<int, string> threadKeys, bool seesWithheld)
    {
        for (var index = 0; index < result.Comments.Count; index++)
        {
            var thread = threadKeys.GetValueOrDefault(index);
            yield return new StoredFinding(
                string.Create(CultureInfo.InvariantCulture, $"c{index + 1}"), result.Comments[index], thread is null ? "notposted" : "published", thread, null);
        }

        if (!seesWithheld)
        {
            yield break;
        }

        for (var index = 0; index < result.WithheldFindings.Count; index++)
        {
            var withheld = result.WithheldFindings[index];
            yield return new StoredFinding(
                string.Create(CultureInfo.InvariantCulture, $"w{index + 1}"), withheld.Comment, "withheld", null, withheld.ReasonCode);
        }
    }

    // Assigns each kept finding at most one thread of ProPR, and each thread at most one finding. The assignment runs in three
    // rounds over all findings: first a thread at the place of the finding with the start of its text, then a thread of the
    // review at the place, then a thread with the start of the text. The last round covers a finding that the provider took
    // only as a comment on the whole pull request. A finding takes a weaker match only after every finding has taken its
    // stronger matches, so a thread at a shared line goes to the finding whose text it holds.
    internal static IReadOnlyDictionary<int, string> ThreadsOf(IReadOnlyList<ReviewComment> comments, IReadOnlyList<PullRequestViewThread> threads, Guid jobId)
    {
        var candidates = new List<ThreadCandidate>();
        foreach (var thread in threads)
        {
            if (thread.Kind is PullRequestViewThreadKind.File or PullRequestViewThreadKind.General
                && thread.ThreadId is { Length: > 0 }
                && thread.Comments.FirstOrDefault(comment => comment.IsAiAuthored) is { } first
                && (first.OriginatingJobId is null || first.OriginatingJobId == jobId))
            {
                candidates.Add(new ThreadCandidate(thread, Letters(first.Body), first.OriginatingJobId == jobId));
            }
        }

        var starts = comments.Select(comment => Letters(comment.Message)).Select(start => start[..Math.Min(start.Length, MatchedCharacters)]).ToList();

        // A thread without a recorded job counts only with the start of the text, so a thread of an earlier review at the same
        // line does not stand for the finding.
        Func<ThreadCandidate, int, bool>[] rounds =
        [
            (candidate, index) => AtPlace(candidate.Thread, comments[index]) && HasText(candidate.Body, starts[index]),
            (candidate, index) => candidate.OfJob && AtPlace(candidate.Thread, comments[index]),
            (candidate, index) => HasText(candidate.Body, starts[index]),
        ];

        var assigned = new Dictionary<int, string>();
        foreach (var matches in rounds)
        {
            for (var index = 0; index < comments.Count; index++)
            {
                if (assigned.ContainsKey(index))
                {
                    continue;
                }

                var match = candidates.FirstOrDefault(candidate => matches(candidate, index));
                if (match is not null)
                {
                    candidates.Remove(match);
                    assigned[index] = match.Thread.ThreadId;
                }
            }
        }

        return assigned;

        static bool HasText(string body, string start) => start.Length > 0 && body.Contains(start, StringComparison.Ordinal);
    }

    private static bool AtPlace(PullRequestViewThread thread, ReviewComment comment)
    {
        if (comment.FilePath is null || thread.FilePath is null)
        {
            return false;
        }

        if (!string.Equals(thread.FilePath.TrimStart('/'), comment.FilePath.TrimStart('/'), StringComparison.Ordinal))
        {
            return false;
        }

        return comment.LineNumber is not { } line || (thread.Line is { } last && line >= (thread.StartLine ?? last) && line <= last);
    }

    // The letters and digits of a text in lower case. The provider and the renderer of ProPR change the markup, the spaces and
    // the line ends of a finding, and keep its words.
    private static string Letters(string text)
    {
        var letters = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
            {
                letters.Append(char.ToLowerInvariant(character));
            }
        }

        return letters.ToString();
    }

    // The lines of the text are indented, so the text of a finding cannot pass for the start of another finding.
    private static void Append(StringBuilder text, StoredFinding finding)
    {
        var comment = finding.Comment;
        text.Append("Finding ").Append(finding.Key).Append(": ");
        if (finding.Thread is { } thread)
        {
            text.Append("published in thread [").Append(thread).AppendLine("]");
        }
        else if (finding.Reason is { } reason)
        {
            text.Append("withheld, reason ").AppendLine(reason);
        }
        else
        {
            text.AppendLine("not posted");
        }

        text.Append("  Location: ");
        if (comment.FilePath is { } path)
        {
            text.Append(path);
            if (comment.LineNumber is { } line)
            {
                text.Append(CultureInfo.InvariantCulture, $", line {line}");
            }

            if (comment.ScopeRelation is { } relation)
            {
                text.Append(
                    relation switch
                    {
                        ReviewCommentScopeRelation.OnChangedLine => ", on a changed line",
                        ReviewCommentScopeRelation.AdjacentToChange => ", next to a changed line",
                        _ => ", in code that the pull request does not change",
                    });
            }
        }
        else
        {
            text.Append("the whole pull request");
        }

        text.AppendLine();
        if (comment.RelatedLocations is { Count: > 0 } related)
        {
            text.Append("  Same cause at: ")
                .AppendJoin(
                    "; ", related.Select(place => place.LineNumber is { } line ? $"{place.FilePath}, line {line}" : place.FilePath ?? "the whole pull request"))
                .AppendLine();
        }

        text.Append("  Classification: ").AppendLine(comment.Severity.ToString().ToLowerInvariant());
        if (comment.FindingClassification is { } classification)
        {
            var kinds = classification.CoreSlugs.Concat(classification.CustomTags.Select(tag => tag.DisplayName)).ToList();
            if (kinds.Count > 0)
            {
                text.Append("  Kinds: ").AppendJoin(", ", kinds).AppendLine();
            }
        }

        if (comment.RiskAssessment is { } risk)
        {
            text.Append("  Risk: ").Append(Lower(risk.Severity)).Append(" (impact ").Append(Lower(risk.Impact)).Append(", likelihood ")
                .Append(Lower(risk.Likelihood)).AppendLine(")");
            text.Append("  Confidence: ").Append(Lower(risk.Confidence));
            if (risk.ConfidenceReason is { Length: > 0 } confidenceReason)
            {
                text.Append(". ").Append(confidenceReason.ReplaceLineEndings(" "));
            }

            text.AppendLine();
        }

        if (comment.OriginPassKind is { } pass)
        {
            text.Append("  Found by: pass ").Append(pass);
            if (comment.OriginPassIndex is { } passIndex)
            {
                text.Append(CultureInfo.InvariantCulture, $" {passIndex}");
            }

            if (comment.OriginPassLens is { } lens)
            {
                text.Append(", lens ").Append(lens);
            }

            text.AppendLine();
        }

        text.AppendLine("  Text:");
        foreach (var line in comment.Message.ReplaceLineEndings("\n").Split('\n'))
        {
            text.Append("    ").AppendLine(line);
        }

        text.AppendLine();
    }

    private static string Lower<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    // A finding of the stored result with its key, its publication state and the thread or the reason.
    private sealed record StoredFinding(string Key, ReviewComment Comment, string State, string? Thread, string? Reason);

    // A thread of ProPR that can stand for a kept finding, with the letters of its first comment of ProPR.
    private sealed record ThreadCandidate(PullRequestViewThread Thread, string Body, bool OfJob);
}
