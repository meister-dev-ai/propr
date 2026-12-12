// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Stable keys for prompt-driven workflow stages supported by the offline prompt experiment harness.
/// </summary>
public static class PromptStageKeys
{
    /// <summary>Global system prompt stage key.</summary>
    public const string GlobalSystem = "global_system";

    /// <summary>Per-file context system prompt stage key.</summary>
    public const string PerFileContextSystem = "per_file_context_system";

    /// <summary>
    ///     Per-file context system prompt stage key for the security-specialist lens pass. Selected in place of
    ///     <see cref="PerFileContextSystem" /> when a review pass runs under the security lens.
    /// </summary>
    public const string PerFileSecurityLensContextSystem = "per_file_security_lens_context_system";

    public const string PerFileInventoryLensContextSystem = "per_file_inventory_lens_context_system";
    public const string AcceptanceForecastSystem = "acceptance_forecast_system";

    /// <summary>Per-file user prompt stage key.</summary>
    public const string PerFileUser = "per_file_user";

    /// <summary>Agentic file planning system prompt stage key.</summary>
    public const string AgenticFilePlanningSystem = "agentic_file_planning_system";

    /// <summary>Agentic file planning user prompt stage key.</summary>
    public const string AgenticFilePlanningUser = "agentic_file_planning_user";

    /// <summary>Agentic file investigation system prompt stage key.</summary>
    public const string AgenticFileInvestigationSystem = "agentic_file_investigation_system";

    /// <summary>Agentic file investigation user prompt stage key.</summary>
    public const string AgenticFileInvestigationUser = "agentic_file_investigation_user";

    /// <summary>Synthesis system prompt stage key.</summary>
    public const string SynthesisSystem = "synthesis_system";

    /// <summary>Synthesis user prompt stage key.</summary>
    public const string SynthesisUser = "synthesis_user";

    /// <summary>Memory-augmented reconsideration system prompt stage key.</summary>
    public const string MemoryReconsiderationSystem = "memory_reconsideration_system";

    /// <summary>Memory-augmented reconsideration user prompt stage key.</summary>
    public const string MemoryReconsiderationUser = "memory_reconsideration_user";

    /// <summary>System prompt stage key of the call that groups the findings of a pull request by root cause.</summary>
    public const string FindingRootCauseGroupingSystem = "finding_root_cause_grouping_system";
}
