// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

/// <summary>
///     Renders the plain-markdown sections of a review summary that list the files a review did not cover in full:
///     failed file reviews, the budgeting decisions on the context window and on USD spend, and the maximum review
///     duration. The plain-markdown providers share these sections. The note that a review reached the maximum
///     review duration is part of the summary text itself, so this section contains only the list of files.
/// </summary>
public static class ContextBudgetSummarySections
{
    /// <summary>
    ///     Appends a note and a list for files whose review failed, a note when the review was stopped early by the
    ///     per-increment budget soft cap, a list of the files not reviewed because the maximum review duration of the
    ///     tenant was reached, a section for files reviewed diff-only, and a section for files skipped because they
    ///     exceeded the model context window, when the result contains any. No output when none apply.
    /// </summary>
    /// <param name="builder">The summary builder to append to.</param>
    /// <param name="result">The review result carrying the failed file reviews and the budget, time-limit and context-window outcomes.</param>
    /// <param name="renderText">The provider's safe rendering of file paths.</param>
    public static void Append(StringBuilder builder, ReviewResult result, Func<string, string>? renderText = null)
    {
        renderText ??= ReviewFindingTextFormatter.RenderPlainText;
        if (result.FailedReviewFilePaths.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(FormatFailedReviewsNote(result));
            builder.AppendLine();
            foreach (var path in result.FailedReviewFilePaths)
            {
                builder.AppendLine($"- {renderText(path.ReplaceLineEndings(" "))}");
            }
        }

        if (result.BudgetSoftCapped)
        {
            builder.AppendLine();
            builder.AppendLine(FormatBudgetSoftCapNote(result));
            if (result.BudgetSoftCapSkippedFilePaths.Count > 0)
            {
                builder.AppendLine();
                foreach (var path in result.BudgetSoftCapSkippedFilePaths)
                {
                    builder.AppendLine($"- {renderText(path.ReplaceLineEndings(" "))}");
                }
            }
        }

        if (result.TimeLimitReached && result.TimeLimitSkippedFilePaths.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(FormatTimeLimitSkippedFilesHeading(result));
            builder.AppendLine();
            foreach (var path in result.TimeLimitSkippedFilePaths)
            {
                builder.AppendLine($"- {renderText(path.ReplaceLineEndings(" "))}");
            }
        }

        if (result.ContextDegradedFilePaths.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine(
                $"**Reviewed diff-only** ({result.ContextDegradedFilePaths.Count} files — too large for full context, reviewed from the diff alone)");
            builder.AppendLine();
            foreach (var path in result.ContextDegradedFilePaths)
            {
                builder.AppendLine($"- {renderText(path.ReplaceLineEndings(" "))}");
            }
        }

        if (result.ContextSkippedFilePaths.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine($"**Skipped — exceeds model context window** ({result.ContextSkippedFilePaths.Count} files — not reviewed)");
            builder.AppendLine();
            foreach (var path in result.ContextSkippedFilePaths)
            {
                builder.AppendLine($"- {renderText(path.ReplaceLineEndings(" "))}");
            }
        }
    }

    /// <summary>
    ///     Formats the note for a review in which the review of one or more files failed, with the number of those
    ///     files. The paths of the files follow the note as a list.
    /// </summary>
    public static string FormatFailedReviewsNote(ReviewResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var failed = result.FailedReviewFilePaths.Count;
        return failed == 1
            ? "**Review failed for 1 file.** ProPR could not review the following file and reports no findings for it."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"**Review failed for {failed} files.** ProPR could not review the following files and reports no findings for them.");
    }

    /// <summary>
    ///     Formats the one-line note stating that the review stopped early after reaching its per-increment budget
    ///     soft cap, including the threshold, the metered spend, and how many files were consequently not scanned.
    /// </summary>
    public static string FormatBudgetSoftCapNote(ReviewResult result)
    {
        var threshold = result.BudgetSoftCapThresholdUsd?.ToString("0.00", CultureInfo.InvariantCulture);
        var spent = result.BudgetSoftCapSpentUsd?.ToString("0.00", CultureInfo.InvariantCulture);
        var skipped = result.BudgetSoftCapSkippedFilePaths.Count;
        var fileWord = skipped == 1 ? "file" : "files";
        return $"**Budget soft cap reached** — this review stopped scanning further files after reaching its "
               + $"per-review budget soft cap (${threshold} cap; ${spent} spent). {skipped} {fileWord} not reviewed.";
    }

    /// <summary>
    ///     Formats the note for a review that ended at the maximum review duration of its tenant, with the duration,
    ///     how many files were not reviewed, and whether the pull-request-wide passes did not run. The review appends
    ///     the note to its summary text.
    /// </summary>
    public static string FormatTimeLimitNote(ReviewResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var limit = result.TimeLimitSeconds is { } seconds
            ? $"the tenant's maximum review duration of {FormatDuration(seconds)}"
            : "the tenant's maximum review duration";
        var skipped = result.TimeLimitSkippedFilePaths.Count;
        var files = skipped switch
        {
            0 => ". No file was left out because of this limit.",
            1 => ", so 1 file was not reviewed.",
            _ => string.Create(CultureInfo.InvariantCulture, $", so {skipped} files were not reviewed."),
        };
        var passes = result.TimeLimitSkippedPrWidePasses ? " The pull-request-wide passes did not run." : string.Empty;
        return $"**Maximum review duration reached.** The review ended when it reached {limit}{files}{passes}";
    }

    /// <summary>
    ///     Formats the heading of the list of files that were not reviewed because the review reached the maximum
    ///     review duration of its tenant, with the number of those files.
    /// </summary>
    public static string FormatTimeLimitSkippedFilesHeading(ReviewResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var skipped = result.TimeLimitSkippedFilePaths.Count;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"**Not reviewed because the maximum review duration was reached** ({skipped} {(skipped == 1 ? "file" : "files")})");
    }

    /// <summary>
    ///     Formats the note for a review in which the pull request only moves or renames files without changing
    ///     their content, with the number of those files. The review appends the note to its summary text.
    /// </summary>
    /// <param name="unchangedMoveFileCount">How many files were only moved or renamed; at least one.</param>
    public static string FormatUnchangedMovesNote(int unchangedMoveFileCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(unchangedMoveFileCount, 1);

        return unchangedMoveFileCount == 1
            ? "**Moved file not reviewed.** 1 file was only moved or renamed, without changes to its content, so ProPR did not review it."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"**Moved files not reviewed.** {unchangedMoveFileCount} files were only moved or renamed, without changes to their content, so ProPR did not review them.");
    }

    /// <summary>Writes a duration in whole hours or minutes where it divides evenly, and in seconds otherwise.</summary>
    private static string FormatDuration(int seconds)
    {
        static string Count(int value, string unit) =>
            string.Create(CultureInfo.InvariantCulture, $"{value} {unit}{(value == 1 ? string.Empty : "s")}");

        if (seconds % 3600 == 0)
        {
            return Count(seconds / 3600, "hour");
        }

        return seconds % 60 == 0 ? Count(seconds / 60, "minute") : Count(seconds, "second");
    }
}
