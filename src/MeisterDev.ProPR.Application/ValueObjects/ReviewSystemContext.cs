// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.ValueObjects;

/// <summary>
///     Carries all context required by the agentic review loop beyond the pull request itself.
///     Includes the optional client-level system message, relevant repository instructions,
///     and the tool provider the AI reviewer may invoke.
///     After <see cref="MeisterDev.ProPR.Application.Interfaces.IAiReviewCore.ReviewAsync" /> returns,
///     <see cref="LoopMetrics" /> is populated by <c>ToolAwareAiReviewCore</c> when available.
/// </summary>
public sealed class ReviewSystemContext
{
    /// <summary>
    ///     Initializes a new <see cref="ReviewSystemContext" />.
    /// </summary>
    /// <param name="clientSystemMessage">Optional custom AI system message configured for the client.</param>
    /// <param name="repositoryInstructions">Repository-specific instructions filtered for relevance to this pull request.</param>
    /// <param name="reviewTools">
    ///     Tool provider the AI reviewer may call during the review loop. May be <see langword="null" />
    ///     when tool use is not yet available.
    /// </param>
    public ReviewSystemContext(
        string? clientSystemMessage,
        IReadOnlyList<RepositoryInstruction> repositoryInstructions,
        IReviewContextTools? reviewTools)
    {
        this.ClientSystemMessage = clientSystemMessage;
        this.RepositoryInstructions = repositoryInstructions;
        this.ReviewTools = reviewTools;
    }

    /// <summary>Optional custom AI system message configured for the client.</summary>
    public string? ClientSystemMessage { get; }

    /// <summary>Assignable vocabulary captured once before finding-producing passes begin.</summary>
    public FindingTypeVocabulary FindingTypeVocabulary { get; init; } = FindingTypeVocabulary.Core;

    /// <summary>Repository-specific instructions filtered for relevance to this pull request.</summary>
    public IReadOnlyList<RepositoryInstruction> RepositoryInstructions { get; }

    /// <summary>
    ///     Tool provider the AI reviewer may call during the review loop. May be <see langword="null" /> when tool use is
    ///     not yet available for the current execution context.
    /// </summary>
    public IReviewContextTools? ReviewTools { get; }

    /// <summary>
    ///     Populated by <c>ToolAwareAiReviewCore</c> after the agentic review loop completes.
    ///     May be <see langword="null" /> for non-agentic reviews or when no metrics were collected.
    /// </summary>
    public ReviewLoopMetrics? LoopMetrics { get; set; }

    /// <summary>
    ///     The file ranges the review loop read through its file-content tool and that returned source. Populated by
    ///     <c>ToolAwareAiReviewCore</c> after the loop completes, and empty for a pass without repository tools. Local
    ///     verification passes them to the evidence judge.
    /// </summary>
    public IReadOnlyList<ReviewerFileRead> ReviewerFileReads { get; set; } = [];

    /// <summary>
    ///     Populated by <c>ToolAwareAiReviewCore</c> during pre-flight context-window budgeting: whether the
    ///     file was reviewed normally, degraded to diff-only, or skipped because even the minimal payload
    ///     exceeded the model window. Read after <see cref="MeisterDev.ProPR.Application.Interfaces.IAiReviewCore.ReviewAsync" />
    ///     returns to mark the file's outcome in the review summary.
    /// </summary>
    public ReviewContextBudgetOutcome ContextBudgetOutcome { get; set; } = ReviewContextBudgetOutcome.Normal;

    /// <summary>
    ///     The identifier of the active <c>ReviewJobProtocol</c> record created before the review started.
    ///     <see langword="null" /> when protocol recording is unavailable (e.g. DB write failed on begin).
    /// </summary>
    public Guid? ActiveProtocolId { get; set; }

    /// <summary>
    ///     When set, instructs the AI review core to use per-file prompt framing (US4).
    ///     Populated by <c>FileByFileReviewOrchestrator</c> before calling <c>IAiReviewCore.ReviewAsync</c>.
    ///     <see langword="null" /> for whole-PR reviews.
    /// </summary>
    public PerFileReviewHint? PerFileHint { get; set; }

    /// <summary>The trace label of the group whose changed files are under review.</summary>
    public string? ReviewGroupLabel { get; set; }

    /// <summary>Guidance selected for the member files of the current group.</summary>
    public string? ReviewGroupGuidance { get; set; }

    /// <summary>
    ///     The recorder used to persist individual protocol events during the review loop.
    ///     <see langword="null" /> when <see cref="ActiveProtocolId" /> is <see langword="null" />.
    /// </summary>
    public IProtocolRecorder? ProtocolRecorder { get; set; }

    /// <summary>
    ///     File exclusion rules for this repository. Files matching these rules are skipped before
    ///     dispatching to the AI review loop. Defaults to <see cref="ReviewExclusionRules.Empty" />.
    /// </summary>
    public ReviewExclusionRules ExclusionRules { get; init; } = ReviewExclusionRules.Empty;

    /// <summary>
    ///     Normalized pattern texts of findings that have been dismissed by the client admin.
    ///     Injected into the AI system prompt as exclusion rules so the AI does not re-report them.
    ///     Defaults to an empty list when no dismissals are configured or when dismissal loading fails.
    /// </summary>
    public IReadOnlyList<string> DismissedPatterns { get; init; } = [];

    /// <summary>
    ///     Per-prompt-key override texts loaded from the client's (and crawl-config's) persisted overrides.
    ///     Keys are the named prompt segment identifiers (e.g. <c>"AgenticLoopGuidance"</c>,
    ///     <c>"SynthesisSystemPrompt"</c>). Prompt builders consult this dictionary before returning the
    ///     global hardcoded constant, substituting the override text when present.
    ///     Defaults to an empty dictionary when no overrides are configured or when loading fails.
    /// </summary>
    public IReadOnlyDictionary<string, string> PromptOverrides { get; init; } =
        new Dictionary<string, string>();

    /// <summary>
    ///     The chat client that <c>ToolAwareAiReviewCore</c> reviews with. The review core has no client of its own and
    ///     fails when this value is null. <c>FileReviewer</c> sets the client of the AI connection configured for the
    ///     file's <see cref="PerFileReviewHint.ComplexityTier" />, or the active connection of the client when no tier
    ///     connection is configured.
    /// </summary>
    public IChatClient? TierChatClient { get; set; }

    /// <summary>
    ///     The effective model deployment name to pass into <see cref="ChatOptions.ModelId" /> for the
    ///     current review stage. This lets client-scoped and tier-scoped AI connections override the
    ///     global fallback configured in <c>AiReviewOptions</c>.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    ///     The logical-model role backing this stage's default review runtime (the role the default-review purpose
    ///     resolved to), or <see langword="null" /> when the runtime was resolved from a raw model / purpose binding.
    ///     Recorded with usage so token spend from context-driven passes (e.g. the PR-wide review) is attributed to
    ///     the logical model rather than showing as raw usage.
    /// </summary>
    public string? LogicalModelName { get; set; }

    /// <summary>The canonical source and connection captured for this review execution.</summary>
    public string? ProviderScope { get; set; }

    public Guid? SourceConnectionId { get; set; }
    public Guid? RuntimeConnectionId { get; set; }
    public Guid? ConfiguredModelId { get; set; }

    /// <summary>The shared per-file checkpoint receiving independent generation certificates.</summary>
    public MeisterDev.ProPR.Domain.Entities.ReviewFileResult? ModelEvidenceCheckpoint { get; set; }

    public ModelReviewEvidence? ModelEvidenceScope { get; set; }

    /// <summary>All finding-producing file assignments have been retained in one closed inventory.</summary>
    public bool ModelInventoryComplete { get; set; }

    /// <summary>Prepared runtime resolutions keyed by the configured pass ordinal for this file.</summary>
    public IReadOnlyDictionary<int, PreparedReviewPassRuntime> PreparedModelPassRuntimes { get; set; } =
        new Dictionary<int, PreparedReviewPassRuntime>();

    public Func<string, DateTimeOffset, ModelGenerationDisposition,
            IReadOnlyList<MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models.PrWideCandidateFinding>, CancellationToken, Task>?
        ModelGenerationObserver { get; set; }

    public string? CapturedRevisionKey { get; set; }
    public int? CapturedLeaseGeneration { get; set; }

    /// <summary>
    ///     The context-window size (in tokens) of the resolved model for this review stage, used to
    ///     budget and trim the prompt before each provider call. <see langword="null" /> when the model
    ///     has no configured context window; a conservative built-in default is applied in that case.
    /// </summary>
    public int? MaxContextTokens { get; set; }

    /// <summary>
    ///     The tokenizer family name of the resolved model, used for exact pre-flight token estimation
    ///     when it maps to a supported encoding. <see langword="null" /> falls back to a char-based heuristic.
    /// </summary>
    public string? TokenizerName { get; set; }

    /// <summary>
    ///     The client-scoped default review chat client resolved before any tier-specific override is applied.
    ///     Comment relevance evaluation uses this runtime so it consistently follows the client's primary
    ///     review binding rather than the current file's complexity tier.
    /// </summary>
    public IChatClient? DefaultReviewChatClient { get; set; }

    /// <summary>
    ///     The client-scoped default review model deployment resolved before any tier-specific override is applied.
    /// </summary>
    public string? DefaultReviewModelId { get; set; }

    /// <summary>
    ///     Runtime capability flags resolved for the default review binding.
    /// </summary>
    public AgentReviewRuntimeCapabilities RuntimeCapabilities { get; set; } = new(false, false, false, false);

    /// <summary>
    ///     Optional logical review session carried across per-file multi-turn execution.
    /// </summary>
    public AgentReviewSession? ReviewSession { get; set; }

    /// <summary>
    ///     The effective review temperature to pass into chat calls for this job-scoped execution context.
    /// </summary>
    public float? Temperature { get; set; }

    /// <summary>
    ///     Controls whether multi-pass union generation runs for this execution context. When <see langword="false" />
    ///     the per-file dispatch runs once and behavior is identical to a single-pass review. When <see langword="true" />
    ///     eligible files are reviewed across multiple independent passes whose findings are unioned before dedup.
    /// </summary>
    public bool EnableMultiPassUnion { get; set; } = false;

    /// <summary>Whether the file review workflow can review related changed files together.</summary>
    public bool GroupFileReviews { get; init; }

    /// <summary>The configured input token limit for a review group.</summary>
    public int GroupFileReviewMaxInputTokens { get; init; } = FileReviewGroupingSettings.DefaultMaxInputTokens;

    /// <summary>
    ///     Controls whether the work items / issues linked to the pull request are fetched and rendered into
    ///     the review context for this execution context. Defaults to <see langword="true" />.
    /// </summary>
    public bool IncludeLinkedItemsInContext { get; set; } = true;

    /// <summary>
    ///     Whether this job captures the model's reasoning into the protocol and asks the provider for a reasoning
    ///     summary in the first place. <see langword="null" /> means nothing has stated a policy for this job and
    ///     the installation switch decides; <see cref="CapturesReasoning" /> resolves the two. The orchestration
    ///     service fills this in from the tenant that owns the job's client, because the installation options are a
    ///     process singleton and cannot vary per job. Reasoning effort is a separate setting and is unaffected.
    /// </summary>
    public bool? CaptureReasoning { get; set; }

    /// <summary>
    ///     Eval-harness-only override for the number of independent per-file passes to run when
    ///     <see cref="EnableMultiPassUnion" /> is enabled and the file's resolved tier is in scope. When set, the
    ///     resample passes are driven by <see cref="MultiPassDiversity" /> arms over the tier connection. Production
    ///     reviews leave this <see langword="null" /> and instead drive the extra passes from <see cref="ReviewPasses" />.
    ///     Only consulted when <see cref="EnableMultiPassUnion" /> is <see langword="true" />.
    /// </summary>
    public int? MultiPassUnionPassCount { get; set; }

    /// <summary>
    ///     Ordered per-client review-pass list for production multi-pass union: each entry names a configured model
    ///     (its connection implied) that runs one additional pass after the implicit tier baseline, with an optional
    ///     specialist lens. Effective pass count is <c>1 + ReviewPasses.Count</c>. Empty means a single baseline pass.
    ///     Only consulted when <see cref="EnableMultiPassUnion" /> is <see langword="true" /> and
    ///     <see cref="MultiPassUnionPassCount" /> is <see langword="null" /> (the production path).
    /// </summary>
    public IReadOnlyList<ReviewPassSpec> ReviewPasses { get; init; } = [];

    /// <summary>
    ///     Reasoning level configured at the client level for the implicit tier baseline pass, or <see langword="null" />.
    ///     Populated once per job from the client baseline setting. The baseline per-file pass uses it when neither the
    ///     purpose assignment nor the logical model of the file's tier sets a level.
    /// </summary>
    public string? BaselineReasoningLevel { get; set; }


    /// <summary>
    ///     Reasoning level active for the current pass context, or <see langword="null" /> when no place sets one. It is
    ///     applied to the outbound chat request independent of reasoning-summary capture, restricted to the levels the
    ///     model accepts. Set after the per-pass context is created, see <see cref="AI.ReasoningLevelSelection" />. Not
    ///     persisted.
    /// </summary>
    public string? ActiveReasoningLevel { get; set; }

    /// <summary>
    ///     The specialist lens active for the current per-file pass context, or <see langword="null" /> for an
    ///     ordinary pass. Set on a lens pass (e.g. security) so prompt construction selects the specialist template.
    ///     Not persisted — a per-pass runtime marker set after the pass context is created.
    /// </summary>
    public string? ActiveLens { get; set; }

    /// <summary>
    ///     Diversity configuration for multi-pass union generation. <see langword="null" /> defers to
    ///     <see cref="Features.Reviewing.Execution.Models.MultiPassDiversity.Default" />. Only consulted when
    ///     <see cref="EnableMultiPassUnion" /> is <see langword="true" /> on the eval-harness path.
    /// </summary>
    public MultiPassDiversity? MultiPassDiversity { get; set; }

    /// <summary>
    ///     Identifies whether the current execution context is the baseline review pass or a multi-pass-union pass.
    /// </summary>
    public ReviewPassKind PassKind { get; set; } = ReviewPassKind.Baseline;

    /// <summary>
    ///     Offline-only prompt experiment context applied to this workflow execution.
    /// </summary>
    public PromptExperimentContext? PromptExperiment { get; init; }

    /// <summary>
    ///     Offline-only explicit step skips applied to this workflow execution.
    /// </summary>
    public ReviewStepSkips SkippedSteps { get; init; } = new();

    /// <summary>
    ///     Aggressiveness posture resolved from the active review pipeline profile.
    ///     Controls whether the certainty gate discards uncertain findings (Calm/Balanced)
    ///     or emits them with confidence for downstream ranking (Assertive).
    ///     Defaults to <see cref="ReviewAggressiveness.Balanced" />.
    /// </summary>
    public ReviewAggressiveness Aggressiveness { get; set; } = ReviewAggressiveness.Balanced;

    /// <summary>
    ///     Prepared local repository workspace bound to this review execution when available.
    /// </summary>
    public IReviewRepositoryWorkspace? ReviewWorkspace { get; set; }

    /// <summary>
    ///     The client's configured output language as an IETF BCP 47 tag, resolved once for the job and stated by
    ///     every prompt that emits reviewer-facing prose. <see langword="null" /> states no language and leaves the
    ///     prompts as they were, which execution contexts built outside a review job get.
    ///     See <see cref="MeisterDev.ProPR.Domain.ValueObjects.ReviewOutputLanguage" />.
    /// </summary>
    public string? OutputLanguage { get; set; }

    /// <summary>
    ///     The largest file this review's tenant lets the reviewer read, or null when the installation value
    ///     stays in force. Resolved on the control plane so a review reads the same limit wherever it executes.
    /// </summary>
    public int? MaxFileSizeBytes { get; set; }

    /// <summary>
    ///     The largest source this review's tenant lets the structural analyzer accept, or null when the
    ///     installation value stays in force.
    /// </summary>
    public int? MaxStructuralParseBytes { get; set; }

    /// <summary>
    ///     The maximum review duration of this review's tenant, or null when the tenant sets none. The scan starts
    ///     no further files or pull-request-wide passes once it is reached. Every pass of the execution shares the
    ///     one instance, so a copy for a pass records into the same limit.
    /// </summary>
    public ReviewTimeLimit? TimeLimit { get; set; }

    /// <summary>
    ///     Resolves whether this job captures reasoning, falling back to the installation switch when nothing has
    ///     stated a policy for the job.
    /// </summary>
    /// <param name="installationOptions">The installation-wide review options.</param>
    public bool CapturesReasoning(AiReviewOptions installationOptions)
    {
        ArgumentNullException.ThrowIfNull(installationOptions);

        return this.CaptureReasoning ?? installationOptions.CaptureReasoningInProtocol;
    }

    /// <summary>
    ///     Returns a copy of this context for a pass that runs under its own protocol, carrying the review's
    ///     configuration across.
    ///     <para>
    ///         The copy is taken field by field by the runtime rather than written out here, so a setting added to
    ///         this class is carried automatically. A hand-written copy silently drops whatever it forgets, and a
    ///         dropped per-client setting does not fail: the pass simply runs with the default, which is
    ///         indistinguishable from the client not having configured it.
    ///     </para>
    ///     <para>
    ///         Reference-typed members are shared with the original rather than deep-copied, which the
    ///         collections, the tool provider, the workspace and the chat clients are for: one review's state,
    ///         observed by each of its passes.
    ///     </para>
    ///     <para>
    ///         The two members that describe a pass rather than the review are reset, because the copy starts a
    ///         new pass: <see cref="ContextBudgetOutcome" />, which reports how the last file fared against the
    ///         model window, and <see cref="ActiveLens" />, which marks a specialist pass. Inheriting either would
    ///         attribute the previous pass's circumstances to this one. The protocol members stay as they are so
    ///         the caller can bind the copy to its own protocol.
    ///     </para>
    /// </summary>
    public ReviewSystemContext CloneForPass()
    {
        var clone = (ReviewSystemContext)this.MemberwiseClone();
        clone.ContextBudgetOutcome = ReviewContextBudgetOutcome.Normal;
        clone.ActiveLens = null;
        clone.ReviewGroupLabel = null;
        clone.ReviewGroupGuidance = null;
        clone.ReviewerFileReads = [];
        return clone;
    }
}
