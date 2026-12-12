// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Contracts;
using FluentValidation;
using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Api.Validators;

/// <summary>Validates <see cref="PatchClientRequest" /> before a client is patched.</summary>
public sealed class PatchClientRequestValidator : AbstractValidator<PatchClientRequest>
{
    /// <summary>Initializes a new instance of <see cref="PatchClientRequestValidator" />.</summary>
    public PatchClientRequestValidator()
    {
        this.RuleFor(r => r.CustomSystemMessage)
            .MaximumLength(20_000)
            .WithMessage("CustomSystemMessage must not exceed 20,000 characters.")
            .When(r => r.CustomSystemMessage is not null);

        // Two settings that earlier versions accepted are removed. A request that still sets one is refused, so a script
        // written against an earlier version learns that the setting no longer has an effect.
        this.RuleFor(r => r.EnableEvidenceBackedVerification)
            .Null()
            .WithMessage(
                "enableEvidenceBackedVerification has been removed: evidence verification now runs for every finding. Remove the setting from the request.");

        this.RuleFor(r => r.EnableLanguageRobustScreening)
            .Null()
            .WithMessage(
                "enableLanguageRobustScreening has been removed: language-robust comment screening no longer exists. Remove the setting from the request.");

        this.RuleFor(r => r.ScmCommentPostingEnabled)
            .Must(_ => true)
            .When(r => r.ScmCommentPostingEnabled.HasValue);

        this.RuleFor(r => r.EnableMultiPassUnion)
            .Must(_ => true)
            .When(r => r.EnableMultiPassUnion.HasValue);

        this.RuleFor(r => r.GroupFileReviewMaxInputTokens)
            .InclusiveBetween(FileReviewGroupingSettings.MinimumMaxInputTokens, FileReviewGroupingSettings.MaximumMaxInputTokens);

        this.RuleFor(r => r.IncludeLinkedItemsInContext)
            .Must(_ => true)
            .When(r => r.IncludeLinkedItemsInContext.HasValue);

        this.RuleFor(r => r.ReviewEveryIncrementEnabled)
            .Must(_ => true)
            .When(r => r.ReviewEveryIncrementEnabled.HasValue);

        this.RuleFor(r => r.WithholdOutOfScopeFindings)
            .Must(_ => true)
            .When(r => r.WithholdOutOfScopeFindings.HasValue);

        // An empty value clears the baseline level; any other value is a level name.
        this.RuleFor(r => r.BaselineReasoningLevel)
            .Must(level => string.IsNullOrWhiteSpace(level) || ProviderReasoningLevels.IsValidName(level.Trim().ToLowerInvariant()))
            .WithMessage(
                "baselineReasoningLevel must be a reasoning level name: 1 to 32 characters, lowercase letters, digits, "
                + "hyphens and underscores, starting with a letter. An empty value clears it.")
            .When(r => r.BaselineReasoningLevel is not null);

        this.RuleFor(r => r.FindingBadgeStyle)
            .Must(style => Enum.IsDefined(style!.Value))
            .WithMessage("FindingBadgeStyle must be shieldsIo or plain.")
            .When(r => r.FindingBadgeStyle.HasValue);

        this.RuleFor(r => r.MinimumSeverityToPost)
            .Must(severity => Enum.IsDefined(severity!.Value))
            .WithMessage("MinimumSeverityToPost must be one of info, warning, error, suggestion.")
            .When(r => r.MinimumSeverityToPost.HasValue);

        // Unknown is what an unscored finding carries, and a threshold of Unknown would read as "post nothing".
        this.RuleFor(r => r.MinimumRiskSeverityToPost)
            .Must(severity => Enum.IsDefined(severity!.Value) && severity.Value != FindingRiskSeverity.Unknown)
            .WithMessage("MinimumRiskSeverityToPost must be one of low, medium, high, critical.")
            .When(r => r.MinimumRiskSeverityToPost.HasValue);

        this.RuleFor(r => r.WithheldFindingTypes)
            .Must(types => types!.All(FindingTypeTaxonomy.IsCoreSlug))
            .WithMessage("WithheldFindingTypes must contain only core finding types: " + string.Join(", ", FindingTypeTaxonomy.AllSlugs) + ".")
            .When(r => r.WithheldFindingTypes is not null);

        this.RuleFor(r => r.FindingTypeDestinations)
            .Must(destinations => destinations!.Keys.All(key => FindingPostDestinationMap.TryNormalizeKey(key, out _)))
            .WithMessage(
                "FindingTypeDestinations keys must be core finding types, optionally followed by a colon and one of the qualifiers missing, incorrect, extraneous: "
                + string.Join(", ", FindingTypeTaxonomy.AllSlugs) + ".")
            .Must(destinations => destinations!.Values.All(destination => Enum.IsDefined(destination)))
            .WithMessage("FindingTypeDestinations values must be one of comment, summary, reviewOnly.")
            .Must(HaveDistinctKeys)
            .WithMessage("FindingTypeDestinations must name each finding type key once.")
            .When(r => r.FindingTypeDestinations is not null);

        // Both fields write the same setting, and a request that sets both would leave the result to the order in
        // which the server applies them.
        this.RuleFor(r => r.WithheldFindingTypes)
            .Null()
            .WithMessage("Set either FindingTypeDestinations or WithheldFindingTypes, not both.")
            .When(r => r.FindingTypeDestinations is not null);

        this.RuleFor(r => r.MaximumFindingsToPost)
            .GreaterThanOrEqualTo(FindingPostLimit.Minimum)
            .WithMessage("MaximumFindingsToPost must be at least 1, or null for no limit.")
            .When(r => r.MaximumFindingsToPost is not null);

        this.RuleFor(r => r.AutoResolveSeverities)
            .Must(severities => severities!.All(severity => Enum.IsDefined(severity)))
            .WithMessage("AutoResolveSeverities must contain only info, warning, error, or suggestion values.")
            .When(r => r.AutoResolveSeverities is not null);

        // A blank value is accepted and resets the language to the default; anything else must be a language tag.
        this.RuleFor(r => r.OutputLanguage)
            .Must(tag => string.IsNullOrWhiteSpace(tag) || ReviewOutputLanguage.IsValidTag(tag))
            .WithMessage(
                "OutputLanguage must be an IETF BCP 47 language tag, for example en, de, or pt-BR. "
                + "Send an empty value to reset it to the default.")
            .When(r => r.OutputLanguage is not null);

        this.RuleFor(r => r.ReviewPasses)
            .Must(BeAValidReviewPassList)
            .WithMessage(
                "ReviewPasses must contain at most 4 entries, each selecting exactly one of a non-empty "
                + "configuredModelId or a non-empty logicalModelName, an optional recognized lens, an optional "
                + "recognized scope, a recognized reasoning effort, a distinct (model, logicalModelName, lens, scope, "
                + "shadow) tuple, and unique, contiguous ordinals starting at 0.")
            .When(r => r.ReviewPasses is not null);

        this.RuleFor(r => r.BudgetConfig)
            .Must(BeAValidBudgetConfig)
            .WithMessage(
                "Budget caps must be non-negative, at most 999999999999.999999 with at most six fractional digits, "
                + "and a soft cap must not exceed its hard cap (for the monthly, per-PR, and per-increment scopes).")
            .When(r => r.BudgetConfig is not null);

        this.RuleFor(r => r.AdmissionPolicy)
            .Must(BeAValidAdmissionPolicy)
            .WithMessage("Every review admission bound must be greater than zero; leave one out for no bound.")
            .When(r => r.AdmissionPolicy is not null);
    }

    // Each bound must be positive (null means "no bound"). Zero would refuse every review, which clearing the
    // bound already expresses more directly.
    private static bool BeAValidAdmissionPolicy(ReviewAdmissionPolicyDto? policy)
    {
        if (policy is null)
        {
            return true;
        }

        int?[] bounds =
        [
            policy.MaxChangedFiles,
            policy.MaxChangedLines,
            policy.MaxDiffBytes,
            policy.MaxReviewsPerPullRequestPerHour,
            policy.MaxRepositoryMegabytes,
        ];

        return bounds.All(bound => bound is null or > 0);
    }

    // Each cap must be non-negative (null means "no limit") and must fit the persisted numeric(18,6) columns, and
    // where both a soft and a hard cap are set for the same scope the soft cap must not exceed the hard one.
    private static bool BeAValidBudgetConfig(BudgetConfigDto? config)
    {
        if (config is null)
        {
            return true;
        }

        decimal?[] caps =
        [
            config.MonthlySoftCapUsd,
            config.MonthlyHardCapUsd,
            config.PullRequestSoftCapUsd,
            config.PullRequestHardCapUsd,
            config.IncrementSoftCapUsd,
            config.IncrementHardCapUsd,
        ];

        if (caps.Any(cap => cap is < 0m))
        {
            return false;
        }

        if (!caps.All(MonetaryCapRange.IsStorable))
        {
            return false;
        }

        if (config is { MonthlySoftCapUsd: { } monthlySoft, MonthlyHardCapUsd: { } monthlyHard } && monthlySoft > monthlyHard)
        {
            return false;
        }

        if (config is { PullRequestSoftCapUsd: { } prSoft, PullRequestHardCapUsd: { } prHard } && prSoft > prHard)
        {
            return false;
        }

        if (config is { IncrementSoftCapUsd: { } incrementSoft, IncrementHardCapUsd: { } incrementHard } && incrementSoft > incrementHard)
        {
            return false;
        }

        return true;
    }

    // At most 4 additional passes (5 total with the implicit tier baseline), each bound to a non-empty configured
    // model, carrying at most a recognized lens and a recognized scope, forming a distinct (model, lens, scope, shadow)
    // tuple across entries, with ordinals that form a unique, contiguous 0..n-1 sequence. The model's existence and
    // chat-capability are checked separately (they need the client id and the database).
    private static bool BeAValidReviewPassList(IReadOnlyList<ReviewPassEntry>? passes)
    {
        if (passes is null)
        {
            return true;
        }

        if (passes.Count > 4)
        {
            return false;
        }

        // Each pass selects exactly one model source: a non-empty configuredModelId (legacy) OR a non-empty
        // logicalModelName (the named role) — never both, never neither.
        if (passes.Any(pass =>
            {
                var hasModelId = pass.ConfiguredModelId != Guid.Empty;
                var hasLogicalModel = !string.IsNullOrWhiteSpace(pass.LogicalModelName);
                return hasModelId == hasLogicalModel;
            }))
        {
            return false;
        }

        // Only null (an ordinary resample pass) or a recognized lens value is permitted.
        if (passes.Any(pass => !ReviewPassLens.IsValid(pass.Lens)))
        {
            return false;
        }

        // Only null (the per-file default) or a recognized scope value is permitted.
        if (passes.Any(pass => !ReviewPassScope.IsValid(pass.Scope)))
        {
            return false;
        }

        // A pass level is a level name when it is set.
        if (passes.Any(pass => !string.IsNullOrWhiteSpace(pass.ReasoningLevel)
                               && !ProviderReasoningLevels.IsValidName(pass.ReasoningLevel.Trim().ToLowerInvariant())))
        {
            return false;
        }

        // Each pass must be a distinct (model, lens, scope, shadow) tuple — the same model under the same lens, scope,
        // and shadow flag twice is redundant resampling, which the ordered pass list exists to avoid. The same model
        // under a different lens/scope/shadow (e.g. a plain resample pass plus a security-lens pass on that model) is
        // allowed.
        if (passes.Select(pass => (pass.ConfiguredModelId, pass.LogicalModelName, pass.Lens, pass.Scope, pass.Shadow)).Distinct().Count() != passes.Count)
        {
            return false;
        }

        var ordinals = passes.Select(pass => pass.Ordinal).OrderBy(ordinal => ordinal).ToList();
        for (var index = 0; index < ordinals.Count; index++)
        {
            if (ordinals[index] != index)
            {
                return false;
            }
        }

        return true;
    }

    // Keys that differ only in case or whitespace name the same entry, and the request would leave it open which
    // destination applies.
    private static bool HaveDistinctKeys(IReadOnlyDictionary<string, FindingPostDestination>? destinations)
    {
        var canonical = destinations!.Keys
            .Select(key => FindingPostDestinationMap.TryNormalizeKey(key, out var normalized) ? normalized : key)
            .ToList();
        return canonical.Distinct(StringComparer.Ordinal).Count() == canonical.Count;
    }
}
