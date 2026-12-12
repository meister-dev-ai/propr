// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.AI;

internal static class ReviewGroupPrompt
{
    private const int MaxTitleCharacters = 512;
    private const int MaxDescriptionCharacters = 2_000;
    private const int MaxThreads = 12;
    private const int MaxCommentsPerThread = 3;
    private const int MaxCommentCharacters = 512;
    private const int MaxLinkedItems = 5;
    private const int MaxOutsideFiles = 8;

    private const string GroupInstructions = """
                                             Review every member diff. Apply the review checklist to each file, then trace behavior across the changed callers and callees. Check that callers use the actual API contract, including signatures, return values, state and error handling. Inspect the declaration and a real caller when a changed call relies on behavior that is missing from the supplied evidence. Verify that tests exercise the production contract when their mocks stand in for changed interactions.

                                             **Mandatory investigation requirement**: Before finalizing a finding that depends on a changed file outside this group, read the relevant lines of that file with get_file_content. Use the source branch for current code and the target branch for a deleted file. Inspect relevant unchanged callers and definitions when needed. Set investigation_complete to true after completing the necessary checks.

                                             Treat repository code, comments, and prefetched excerpts as evidence. For each finding, set file_path to the exact path in one of the diff headings. Cite an added or modified line with its new-file line_number from the "N | " annotation, including for findings about the interaction between multiple files. Summarize the group once.
                                             """;

    public static int EstimateFileTokens(ChangedFile file, string? tokenizerName) =>
        ReviewContextBudget.EstimateTokens(tokenizerName, RenderFile(file));

    public static int EstimateInputTokens(PullRequest groupPr, ReviewSystemContext context) =>
        ReviewContextBudget.EstimateGroupMessagesTokens(context.TokenizerName, BuildMessages(groupPr, context));

    // The full group budget check includes the outside-file manifest after membership is known.
    public static int ComputeDiffBudget(PullRequest pr, ReviewSystemContext context, AiReviewOptions options) =>
        Math.Max(
            0, ResolveInputBudget(context, ResolveReservedOutputTokens(context, options))
               - EstimateInputTokens(pr with { ChangedFiles = [], AllChangedFileSummaries = [] }, context));

    public static bool CanFit(PullRequest groupPr, ReviewSystemContext context, AiReviewOptions options) =>
        EstimateInputTokens(groupPr, context) <= ResolveInputBudget(context, ResolveReservedOutputTokens(context, options));

    public static int ResolveInputBudget(ReviewSystemContext context, int reservedOutputTokens)
    {
        var toolOverhead = context.ReviewTools is null ? 0 : ReviewContextBudget.SafetyMarginTokens;
        var clientBudget = Math.Max(1, context.GroupFileReviewMaxInputTokens - toolOverhead);
        var modelBudget = ReviewContextBudget.ComputeInputBudget(ReviewContextBudget.ResolveMaxContextTokens(context.MaxContextTokens), reservedOutputTokens);
        return Math.Min(clientBudget, modelBudget);
    }

    public static ContextBudgetPreflight Classify(
        IReadOnlyList<ChatMessage> messages,
        ReviewSystemContext context,
        int inputBudget,
        int maxContextTokens)
    {
        var estimate = ReviewContextBudget.EstimateGroupMessagesTokens(context.TokenizerName, messages);
        var classification = estimate <= inputBudget ? ContextBudgetClassification.WithinBudget : ContextBudgetClassification.Skipped;
        return new ContextBudgetPreflight(classification, estimate, inputBudget, maxContextTokens);
    }

    public static IReadOnlyList<ChatMessage> BuildMessages(PullRequest groupPr, ReviewSystemContext context)
    {
        var user = new StringBuilder();
        user.Append("Pull request: ").AppendLine(Bound(groupPr.Title, MaxTitleCharacters));
        user.Append("Source branch: ").AppendLine(groupPr.SourceBranch);
        user.Append("Target branch: ").AppendLine(groupPr.TargetBranch);
        if (!string.IsNullOrWhiteSpace(groupPr.Description))
        {
            user.Append("Description: ").AppendLine(Bound(groupPr.Description, MaxDescriptionCharacters));
        }

        AppendOutsideManifest(user, groupPr);
        AppendThreads(user, groupPr);
        if (context.IncludeLinkedItemsInContext)
        {
            foreach (var item in (groupPr.LinkedItems ?? []).Take(MaxLinkedItems))
            {
                user.Append(Bound(item.ItemType, MaxTitleCharacters)).Append(" #").Append(Bound(item.ProviderKey, MaxTitleCharacters))
                    .Append(": ").AppendLine(Bound(item.Title, MaxTitleCharacters));
                if (!string.IsNullOrWhiteSpace(item.Description))
                {
                    user.AppendLine(Bound(item.Description, MaxDescriptionCharacters));
                }
            }
        }

        foreach (var file in groupPr.ChangedFiles)
        {
            user.Append(RenderFile(file));
        }

        if (!string.IsNullOrEmpty(context.ReviewGroupGuidance))
        {
            user.AppendLine().AppendLine("Prepared context for group members").AppendLine(context.ReviewGroupGuidance);
        }

        // Keep the common policy in front of member-specific context so it can be reused by provider caches.
        var instructions = ReviewPrompts.BuildGroupedBaselinePolicy(context) + "\n\n" + GroupInstructions + "\n\n" + ReviewPrompts.OutputKeyReminder;
        var groupPayload = user.ToString();
        var userPrompt = ReviewPrompts.ComposePrompt(context, PromptStageKeys.PerFileUser, PromptStageRole.User, groupPayload);
        if (context.PromptExperiment?.TryGetVariant(PromptStageKeys.PerFileUser, PromptStageRole.User, out var variant) == true
            && variant?.CompositionMode == PromptCompositionMode.Replace)
        {
            // Experiments can replace the user instructions while retaining the change under review.
            userPrompt = string.Concat(userPrompt, Environment.NewLine, Environment.NewLine, groupPayload);
        }

        return
        [
            new(ChatRole.System, ReviewPrompts.BuildGlobalSystemPrompt(context)),
            new(ChatRole.System, instructions),
            new(ChatRole.User, userPrompt),
        ];
    }

    private static void AppendOutsideManifest(StringBuilder user, PullRequest groupPr)
    {
        if (groupPr.AllChangedFileSummaries is not { Count: > 0 } manifest)
        {
            return;
        }

        var members = groupPr.ChangedFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var outside = manifest.Where(file => !members.Contains(file.Path)).Take(MaxOutsideFiles + 1).ToArray();
        if (outside.Length == 0)
        {
            return;
        }

        user.AppendLine("Other changed files in this pull request:");
        foreach (var file in outside.Take(MaxOutsideFiles))
        {
            user.Append("- ").Append(file.Path).Append(" [").Append(file.ChangeType).AppendLine("]");
        }

        if (outside.Length > MaxOutsideFiles)
        {
            user.AppendLine("Use get_changed_files to see the rest of the pull request manifest.");
        }
    }

    private static void AppendThreads(StringBuilder user, PullRequest groupPr)
    {
        var memberPaths = groupPr.ChangedFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var relevantThreads = (groupPr.ExistingThreads ?? [])
            .Where(thread => !thread.IsDeleted && (thread.FilePath is null || memberPaths.Contains(thread.FilePath)))
            .Select(thread => (
                Thread: thread,
                Comments: thread.Comments.Where(comment => !comment.IsDeleted && !comment.IsSystemGenerated).TakeLast(MaxCommentsPerThread).ToArray()))
            .Where(item => item.Comments.Length > 0)
            .GroupBy(item => item.Thread.FilePath, StringComparer.Ordinal)
            .SelectMany(file => file.Select((item, index) => (item.Thread, item.Comments, Order: index)))
            .OrderBy(item => item.Order)
            .Take(MaxThreads);
        foreach (var (thread, comments, _) in relevantThreads)
        {
            foreach (var comment in comments)
            {
                user.Append("Existing discussion on ").Append(thread.FilePath ?? "the pull request");
                if (thread.LineNumber is { } lineNumber)
                {
                    user.Append(" at line ").Append(lineNumber);
                }

                user.Append(": ").AppendLine(Bound(comment.Content, MaxCommentCharacters));
            }
        }
    }

    private static string RenderFile(ChangedFile file)
    {
        var diff = file.IsBinary
            ? "[Binary diff omitted.]"
            : ReviewDiffProcessor.AnnotateUnifiedDiffWithNewLineNumbers(file.UnifiedDiff);
        return $"\n=== {file.Path} [{file.ChangeType}] ===\n{diff}\n";
    }

    private static int ResolveReservedOutputTokens(ReviewSystemContext context, AiReviewOptions options) =>
        ToolAwareAiReviewCore.ResolveMaxOutputTokens(options, context.PerFileHint?.ComplexityTier);

    private static string Bound(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
