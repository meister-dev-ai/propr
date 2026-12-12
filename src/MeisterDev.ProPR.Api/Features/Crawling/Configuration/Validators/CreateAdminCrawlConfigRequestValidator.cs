// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using FluentValidation;
using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Validators;

/// <summary>Validates <see cref="CreateAdminCrawlConfigRequest" /> before a new admin crawl configuration is created.</summary>
public sealed class CreateAdminCrawlConfigRequestValidator : AbstractValidator<CreateAdminCrawlConfigRequest>
{
    /// <summary>Initializes a new instance of <see cref="CreateAdminCrawlConfigRequestValidator" />.</summary>
    public CreateAdminCrawlConfigRequestValidator(IReviewConfigurationSelectionService selections)
    {
        this.RuleFor(r => r.ClientId)
            .NotEmpty()
            .WithMessage("ClientId is required.");

        this.RuleFor(r => r.ProviderScopePath)
            .Must(static url => Uri.TryCreate(url, UriKind.Absolute, out _))
            .WithMessage("ProviderScopePath must be a valid absolute URL.")
            .When(r => !string.IsNullOrWhiteSpace(r.ProviderScopePath));

        this.RuleFor(r => r)
            .Must(r => r.ConnectionId.HasValue && !string.IsNullOrWhiteSpace(r.ScopeKey) ||
                       r.Provider.HasValue && selections.HasScopeSelection(r.Provider.Value, r.OrganizationScopeId, r.ProviderScopePath))
            .WithMessage("Select a connection and scope, or supply an explicit provider and its manual scope coordinates.");

        this.RuleFor(r => r.ProviderProjectKey)
            .NotEmpty()
            .WithMessage("ProviderProjectKey is required.");

        this.RuleFor(r => r.CrawlIntervalSeconds)
            .GreaterThanOrEqualTo(10)
            .WithMessage("CrawlIntervalSeconds must be >= 10.");

        this.RuleFor(r => r.ReviewTemperature)
            .InclusiveBetween(0.0f, 2.0f)
            .WithMessage("ReviewTemperature must be between 0.0 and 2.0 when provided.")
            .When(r => r.ReviewTemperature.HasValue);

        this.RuleForEach(r => r.RepoFilters)
            .ChildRules(filter =>
            {
                filter.RuleFor(f => f.TargetBranchPatterns)
                    .NotNull()
                    .WithMessage("TargetBranchPatterns is required.");

                filter.RuleFor(f => f)
                    .Must(f =>
                        !string.IsNullOrWhiteSpace(f.RepositoryName) ||
                        !string.IsNullOrWhiteSpace(f.DisplayName) ||
                        (!string.IsNullOrWhiteSpace(f.CanonicalSourceRef?.Provider) &&
                         !string.IsNullOrWhiteSpace(f.CanonicalSourceRef?.Value)))
                    .WithMessage("Each repo filter requires a repository name, display name, or canonical source reference.");
            });

        this.RuleFor(r => r.ProCursorSourceIds)
            .Must(ids => ids is not null && ids.Any())
            .WithMessage("At least one ProCursor source is required when ProCursorSourceScopeMode is SelectedSources.")
            .When(r => r.ProCursorSourceScopeMode == ProCursorSourceScopeMode.SelectedSources);
    }
}
