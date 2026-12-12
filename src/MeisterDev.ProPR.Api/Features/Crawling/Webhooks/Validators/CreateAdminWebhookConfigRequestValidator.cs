// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using FluentValidation;
using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Features.Crawling.Webhooks.Validators;

/// <summary>Validates <see cref="CreateAdminWebhookConfigRequest" /> before a new webhook configuration is created.</summary>
public sealed class CreateAdminWebhookConfigRequestValidator : AbstractValidator<CreateAdminWebhookConfigRequest>
{
    /// <summary>Initializes a new instance of <see cref="CreateAdminWebhookConfigRequestValidator" />.</summary>
    public CreateAdminWebhookConfigRequestValidator(IReviewConfigurationSelectionService selections)
    {
        this.RuleFor(request => request.ClientId)
            .NotEmpty()
            .WithMessage("ClientId is required.");

        this.RuleFor(request => request.ProviderScopePath)
            .Must(static url => Uri.TryCreate(url, UriKind.Absolute, out _))
            .WithMessage("ProviderScopePath must be a valid absolute URL.")
            .When(request => !string.IsNullOrWhiteSpace(request.ProviderScopePath));

        this.RuleFor(request => request)
            .Must(request => request.ConnectionId.HasValue && !string.IsNullOrWhiteSpace(request.ScopeKey) ||
                             request.Provider.HasValue && selections.HasScopeSelection(
                                 request.Provider.Value, request.OrganizationScopeId, request.ProviderScopePath))
            .WithMessage("Select a connection and scope, or supply an explicit provider and its manual scope coordinates.");

        this.RuleFor(request => request.ProviderProjectKey)
            .NotEmpty()
            .WithMessage("ProviderProjectKey is required.");

        this.RuleFor(request => request.EnabledEvents)
            .NotNull()
            .Must(events => events is not null && events.Count > 0)
            .WithMessage("At least one enabled event is required.");

        this.RuleFor(request => request.ReviewTemperature)
            .InclusiveBetween(0.0f, 2.0f)
            .WithMessage("ReviewTemperature must be between 0.0 and 2.0 when provided.")
            .When(request => request.ReviewTemperature.HasValue);

        this.RuleForEach(request => request.RepoFilters)
            .ChildRules(filter =>
            {
                filter.RuleFor(item => item.TargetBranchPatterns)
                    .NotNull()
                    .WithMessage("TargetBranchPatterns is required.");

                filter.RuleFor(item => item)
                    .Must(item =>
                        !string.IsNullOrWhiteSpace(item.RepositoryName) ||
                        !string.IsNullOrWhiteSpace(item.DisplayName) ||
                        (!string.IsNullOrWhiteSpace(item.CanonicalSourceRef?.Provider) &&
                         !string.IsNullOrWhiteSpace(item.CanonicalSourceRef?.Value)))
                    .WithMessage("Each repo filter requires a repository name, display name, or canonical source reference.");
            });
    }
}
