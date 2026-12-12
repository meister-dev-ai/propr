// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;

/// <summary>
///     Reviewing-owned protocol event names used by strategy selection, PR-wide orchestration,
///     comment relevance, verification, and final-gate workflows.
/// </summary>
public static class ReviewProtocolEventNames
{
    public const string LateSteeringBaselinePassCompleted = "late_steering_baseline_pass_completed";
    public const string LateSteeringAugmentationPassCompleted = "late_steering_augmentation_pass_completed";
    public const string LateSteeringMergeCompleted = "late_steering_merge_completed";
    public const string MultiPassUnionCompleted = "multi_pass_union_completed";
    public const string MultiPassUnionSkipped = "multi_pass_union_skipped";
    public const string MultiPassUnionPassSkipped = "multi_pass_union_pass_skipped";
    public const string PassShadowCompleted = "pass_shadow_completed";
    public const string CommentInfoStripped = "comment_info_stripped";
    public const string CommentSeverityDowngraded = "comment_severity_downgraded";
    public const string MemoryReconsiderationCompleted = "memory_reconsideration_completed";
    public const string ReviewPipelineProfileApplied = "review_pipeline_profile_applied";
    public const string ReviewStrategySelected = "review_strategy_selected";
    public const string ReviewGroupStarted = "review_group_started";
    public const string TriageDecision = "triage_decision";
    public const string AgenticFilePlanCreated = "agentic_file_plan_created";
    public const string AgenticFileInvestigationLaunched = "agentic_file_investigation_launched";
    public const string AgenticFileInvestigationResult = "agentic_file_investigation_result";
    public const string AgenticFileEvidenceCollected = "agentic_file_evidence_collected";
    public const string AgenticFileDegraded = "agentic_file_degraded";
    public const string AgenticFileFollowUpDependencyRecorded = "agentic_file_follow_up_dependency_recorded";
    public const string AgenticFileFollowUpDiagnosticsOnly = "agentic_file_follow_up_diagnostics_only";
    public const string PrWidePlanCreated = "pr_wide_plan_created";
    public const string PrWideInvestigationLaunched = "pr_wide_investigation_launched";
    public const string PrWideInvestigationResult = "pr_wide_investigation_result";
    public const string PrWideEvidenceCollected = "pr_wide_evidence_collected";
    public const string PrWideSynthesisCompleted = "pr_wide_synthesis_completed";
    public const string PrWideCandidateMerged = "pr_wide_candidate_merged";
    public const string PrWideVerificationCompleted = "pr_wide_verification_completed";
    public const string PrWideFinalGateDecision = "pr_wide_final_gate_decision";
    public const string PrWideSummaryReconciled = "pr_wide_summary_reconciled";
    public const string PrWidePublicationPrepared = "pr_wide_publication_prepared";
    public const string CommentRelevanceFilterOutput = "comment_relevance_filter_output";
    public const string CommentRelevanceFilterDegraded = "comment_relevance_filter_degraded";
    public const string CommentRelevanceEvaluatorDegraded = "comment_relevance_evaluator_degraded";
    public const string CommentRelevanceFilterSelectionFallback = "comment_relevance_filter_selection_fallback";
    public const string CommentRelevanceEvaluatorAiCall = "ai_call_comment_relevance_evaluator";
    public const string ProRVPrefilterAiCall = "ai_call_prorv_prefilter";
    public const string ProRVPrefilterStarted = "prorv_prefilter_started";
    public const string ProRVPrefilterSkipped = "prorv_prefilter_skipped";
    public const string ProRVPrefilterCompleted = "prorv_prefilter_completed";
    public const string ProRVPrefilterFailed = "prorv_prefilter_failed";
    public const string ProRVFocusedGuidanceApplied = "prorv_focused_guidance_applied";
    public const string ContextPrefetchApplied = "context_prefetch_applied";
    public const string ReviewProfileSelected = "review_profile_selected";
    public const string SecuritySpecialistPassRan = "security_specialist_pass_ran";
    public const string ReviewFindingGateSummary = "review_finding_gate_summary";
    public const string ReviewFindingGateDecision = "review_finding_gate_decision";
    public const string FindingFinalizationCheck = "finding_finalization_check";
    public const string ReviewAgentSessionBinding = "review_agent_session_binding";
    public const string ReviewAgentSessionTurn = "review_agent_session_turn";
    public const string ReviewAgentSessionFallback = "review_agent_session_fallback";
    public const string VerificationClaimsExtracted = "verification_claims_extracted";
    public const string VerificationLocalDecision = "verification_local_decision";
    public const string AcceptanceForecast = "acceptance_forecast";
    public const string VerificationEvidenceCollected = "verification_evidence_collected";
    public const string VerificationPrDecision = "verification_pr_decision";
    public const string SummaryReconciliation = "summary_reconciliation";
    public const string VerificationDegraded = "verification_degraded";
    public const string RepeatedJudgmentDecision = "repeated_judgment_decision";
    public const string PromptStageEvidenceRecorded = "prompt_stage_evidence_recorded";
    public const string ReviewStepSkipped = "review_step_skipped";
    public const string FindingDeduplication = "finding_deduplication";
    public const string EvidenceJudgeToolCall = "evidence_judge_tool_call";

    /// <summary>An evidence-judge model turn exhausted its output budget, with its recovery decision.</summary>
    public const string EvidenceJudgeOutputLimit = "evidence_judge_output_limit";

    public const string QualityFilterApplied = "quality_filter_applied";
    public const string LocalWorkspacePrepared = "local_workspace_prepared";
    public const string LocalWorkspaceFailed = "local_workspace_failed";
    public const string LocalWorkspaceFallbackApplied = "local_workspace_fallback_applied";
    public const string ContextBudgetTrimmed = "context_budget_trimmed";
    public const string ContextBudgetFileDegraded = "context_budget_file_degraded";
    public const string ContextBudgetFileSkipped = "context_budget_file_skipped";

    /// <summary>
    ///     Whether a review pass with the reasoning effort None sent the effort none to its model or left the
    ///     reasoning parameter out.
    /// </summary>
    public const string ReasoningEffortSent = "reasoning_effort_sent";
}
