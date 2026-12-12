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

    private static readonly IReadOnlyList<(Guid Id, AiDefinitionContent Content)> Skills =
    [
        (ExplainFindingsId, Skill(
            "Explain the findings of ProPR",
            "Explains what the last ProPR review of a pull request reported, why each finding matters and whether it still applies.",
            """
            1. Find the pull request. In a conversation about a pull request, use that one. Otherwise use the repository and the
               number that the user names, or ask for them.
            2. Call get_propr_reviews and take the newest completed review. When ProPR has not reviewed the pull request, tell the
               user so and stop.
            3. Call get_pull_request_conversation and find the threads that ProPR opened. They hold the findings
               of every ProPR review of the pull request. Compare the time of each thread with the time of the newest review, and
               say so when a finding comes from an earlier one.
            4. For each finding, read the code at the named lines with get_pull_request_file_diff or get_file_content. Read more
               of the file when the lines alone do not show the cause.
            5. Explain each finding in this order: what happens in the code, under which condition it causes a problem, and what
               the result of the problem is. Name the path and the lines.
            6. State for each finding whether the newest commit still contains the problem, and say so when the code does not
               support the finding.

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
