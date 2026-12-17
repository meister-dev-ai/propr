// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>Registers the PR view.</summary>
public static class PullRequestViewModuleServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the services of the PR view, its stores of marks, drafts and temporary copies, and the actions on a pull
    ///     request.
    /// </summary>
    /// <remarks>
    ///     The store of the review drafts requires <see cref="IReviewDraftChatComments" />, which the chat module registers. The host
    ///     calls <c>AddChatModule</c> or <c>AddChatConversationServices</c> as well.
    /// </remarks>
    public static IServiceCollection AddPullRequestViewModule(this IServiceCollection services, IConfiguration configuration)
    {
        // A value that is no whole number counts as absent, so a typing error leaves the default in place and does not
        // fail every request of the PR view.
        services.AddOptions<PullRequestViewCopyOptions>()
            .Configure(options => options.IdleTime = PullRequestViewCopyOptions.IdleTimeFor(
                int.TryParse(configuration[PullRequestViewCopyOptions.IdleMinutesSetting], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                    ? minutes
                    : null));

        if (!configuration.HasDatabaseConnectionString())
        {
            return services;
        }

        services.AddScoped<EfPullRequestViewReviewReader>();
        services.AddScoped<IPullRequestViewReviewReader>(provider => provider.GetRequiredService<EfPullRequestViewReviewReader>());
        services.AddScoped<IReviewJobCoordinateReader>(provider => provider.GetRequiredService<EfPullRequestViewReviewReader>());
        services.AddScoped<PullRequestCoverageResolver>();
        services.AddScoped<PullRequestViewService>();
        services.AddScoped<IPullRequestViewCopyStore, PullRequestViewCopyStore>();
        services.AddScoped<IPullRequestReviewMarkStore, PullRequestReviewMarkStore>();
        services.AddScoped<IPullRequestReviewDraftStore, PullRequestReviewDraftStore>();
        services.AddScoped<PullRequestViewContentService>();
        services.AddScoped<PullRequestCommentService>();
        services.AddScoped<PullRequestWriteAccess>();
        services.AddScoped<PullRequestReviewDraftService>();
        services.AddScoped<IPullRequestPolicyBypassAudit, TenantAuditPolicyBypassWriter>();
        services.AddScoped<PullRequestActionService>();
        return services;
    }
}
