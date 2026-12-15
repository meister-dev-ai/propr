// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>The skills that ProPR ships. They need no setup, and nobody can change them.</summary>
/// <remarks>
///     Tenants and clients see them as skills of ProPR. A client administrator can switch them off for the client, and an agent
///     with a list of skills offers them only when the list contains them. The identifiers and the names stay the same over
///     the releases, because the settings of agents and clients refer to them.
/// </remarks>
public static class BuiltInSkills
{
    /// <summary>The version of every built-in skill. Their texts change with a release and have no history.</summary>
    public const int Version = 1;

    /// <summary>The skill that explains the findings of the last review of a pull request.</summary>
    public static readonly Guid ExplainFindingsId = new("b0a50001-0000-4000-8000-000000000001");

    /// <summary>The skill that prepares a person for the review of a pull request.</summary>
    public static readonly Guid PrepareReviewId = new("b0a50001-0000-4000-8000-000000000002");

    /// <summary>The skill that checks the findings of a ProPR review against the code and helps the user decide on each one.</summary>
    public static readonly Guid TriageFindingsId = new("b0a50001-0000-4000-8000-000000000003");

    private static readonly IReadOnlyList<(Guid Id, AiDefinitionContent Content)> Skills =
    [
        (ExplainFindingsId, Skill(
            "Explain the findings of ProPR",
            "Explains what the last ProPR review of a pull request reported, why each finding matters and whether it still applies.",
            """
            1. Find the pull request. In a conversation about a pull request, use that one. Otherwise use the repository and the
               number that the user names, or ask for them.
            2. Call get_propr_review_findings with the filter published. Without a review, it reads the newest completed review.
               When the user asks about the findings that ProPR did not post, use the filter all. When ProPR has not reviewed the
               pull request, tell the user so and stop. When the head commit of the review differs from the head commit that
               get_pull_request names, say that the pull request changed after the review.
            3. For each finding, read the code at the named lines with get_pull_request_file_diff or get_file_content. Read more
               of the file when the lines alone do not show the cause.
            4. Explain each finding in this order: what happens in the code, under which condition it causes a problem, and what
               the result of the problem is. Name the key of the finding, the path and the lines.
            5. State for each finding whether the newest commit still contains the problem, and say so when the code does not
               support the finding. For a published finding, get_pull_request_conversation shows the replies in its thread.

            Start with the finding that has the most serious result. When the user asks about a single finding, explain only that
            one. Suggest a change only when the user asks for one.
            """)),
        (PrepareReviewId, Skill(
            "Prepare a review",
            "Summarizes a pull request for a person who is about to review it: the purpose, the risky changes and the open threads.",
            """
            1. Find the pull request. In a conversation about a pull request, use that one. Otherwise use the repository and the
               number that the user names, or ask for them.
            2. Call get_pull_request, list_pull_request_files and get_pull_request_conversation.
            3. Read the diffs of the files that change behavior. Leave out generated files, lock files and pure renames, and say
               which files you left out.
            4. Answer with these parts:
               - Purpose: what the pull request changes, in two or three sentences. Say when the description and the code differ.
               - Reading order: the files in the order in which a reviewer understands the change best.
               - Risks: changes of public contracts, data, permissions, concurrency or error handling, each with path and lines
                 and with the condition under which it causes a problem.
               - Open threads: the questions that nobody has answered, each with its author.
               - Missing checks: changed behavior without a changed or new test.

            Leave a part out when it has no content. Describe what you read and do not decide whether the pull request should be
            approved, because the reviewer makes that decision.
            """)),
        (TriageFindingsId, Skill(
            "Triage the findings of ProPR",
            "Checks each finding of the last ProPR review, also the withheld ones, against the current code of the pull request and helps the user decide on it.",
            """
            1. Find the pull request. In a conversation about a pull request, use that one. Otherwise use the repository and the
               number that the user names, or ask for them.
            2. Call get_propr_review_findings with the filter all. Without a review, it reads the newest completed review. When
               ProPR has not reviewed the pull request, tell the user so and stop. Read every part of a long result. Call
               get_pull_request for the current head commit. When it differs from the head commit of the review, tell the user
               that the code changed after the review, because a finding can be fixed already.
            3. Tell the user how many findings the review has in each state: published, not posted and withheld. Ask whether the
               user wants to go through all of them, only some states, or a single finding. Without an answer, take the published
               findings first, then the withheld ones, each group with the highest risk first. Findings with the same cause in
               the same file form one group.
            4. Check each finding against the code at the head commit of the pull request. Read the diff of the file and the
               lines of the finding with get_file_content. When the finding says that a case is not handled, read the callers
               and the called code with search_code and get_file_content before you agree, because a caller or a called method
               can handle the case. When the finding names other places with the same cause, check them as well.
            5. Give a verdict for each finding, with its key, the path and the line that you checked:
               - real: the code at the head commit has the problem. State the condition and the result.
               - already fixed: a later commit changed the code, and the problem is gone. Name the change.
               - not real: the code does not have the problem. Name the line or the code that shows it.
               - style: the finding is about form or naming and does not change the behavior.
               - unclear: the code that you can read does not decide it. Name what is missing.
               Keep the verdict apart from the risk and the confidence of ProPR. They are the assessment of the review, and the
               verdict is the result of your check.
            6. After each finding or group, offer what the user can do next. Prepare a comment only when the user asks for it.
               - For a published finding, the thread key stands in square brackets. draft_thread_reply prepares a reply with your
                 verdict and the reason, and draft_thread_status prepares a new status, such as fixed for a fixed finding.
               - For a withheld or not posted finding that the user judges real, draft_pull_request_comment prepares a new comment
                 on the lines of the finding. Take the path from the finding and the code of the lines from the diff, and give the
                 line number when the diff contains the code several times. When the lines are not part of the diff, prepare a
                 general comment that names the path and the line.
               These tools post nothing. The user posts, changes or discards each prepared comment.

            When the user names a key, work on that finding only. At the end, list the verdicts with their keys, so the user
            sees which findings remain open.
            """)),
    ];

    /// <summary>The built-in skills in their order, as a list shows them.</summary>
    /// <param name="excluded">The definitions that are switched off for the client; empty for a tenant.</param>
    /// <param name="estimate">Estimates the tokens of a text.</param>
    public static IEnumerable<AiDefinitionSummary> Summaries(IReadOnlySet<Guid> excluded, Func<string, int> estimate)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        ArgumentNullException.ThrowIfNull(estimate);
        return Skills.Select(skill => new AiDefinitionSummary(
            skill.Id,
            AiDefinitionOwnerKind.BuiltIn,
            AiDefinitionKind.Skill,
            skill.Content.Name,
            skill.Content.Description,
            true,
            !excluded.Contains(skill.Id),
            Version,
            estimate(skill.Content.Text),
            0,
            null,
            null));
    }

    /// <summary>Returns the content of a built-in skill, or null for another identifier.</summary>
    /// <param name="id">The skill.</param>
    public static AiDefinitionContent? Find(Guid id) => Skills.FirstOrDefault(skill => skill.Id == id).Content;

    private static AiDefinitionContent Skill(string name, string description, string text) => new(name, description, text, [], null, []);
}
