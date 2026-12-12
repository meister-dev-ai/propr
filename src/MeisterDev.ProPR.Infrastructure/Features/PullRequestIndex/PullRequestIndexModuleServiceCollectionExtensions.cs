// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>Registers the pull request index.</summary>
public static class PullRequestIndexModuleServiceCollectionExtensions
{
    /// <summary>The setting that sets how many days back the first refresh of a repository reads merged and closed pull requests.</summary>
    public const string HistoryDaysSetting = "PULL_REQUEST_INDEX_HISTORY_DAYS";

    /// <summary>
    ///     The setting that sets how many minutes ProPR keeps the area paths and teams of an open Azure DevOps pull request
    ///     before it reads the linked work items again.
    /// </summary>
    public const string ClassificationMinutesSetting = "PULL_REQUEST_INDEX_WORK_ITEM_MINUTES";

    private const int MaxHistoryDays = 3650;
    private const int MaxClassificationMinutes = 1440;

    /// <summary>
    ///     Registers the index services, its store, its refresh queue and the services of the PR view with the store of its
    ///     temporary copies.
    /// </summary>
    public static IServiceCollection AddPullRequestIndexModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PullRequestIndexOptions>()
            .Configure(options =>
            {
                if (configuration.GetValue<int?>(HistoryDaysSetting) is > 0 and var days)
                {
                    options.History = TimeSpan.FromDays(Math.Min(days, MaxHistoryDays));
                }

                // A value that is no whole number or lies outside 0 to 1440 counts as absent, so a typing error leaves the
                // default of ten minutes in place.
                if (int.TryParse(configuration[ClassificationMinutesSetting], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) &&
                    minutes is >= 0 and <= MaxClassificationMinutes)
                {
                    options.ClassificationInterval = TimeSpan.FromMinutes(minutes);
                }
            });

        // A value that is no whole number counts as absent, so a typing error leaves the default in place and does not
        // fail every request of the PR view.
        services.AddOptions<PullRequestViewCopyOptions>()
            .Configure(options => options.IdleTime = PullRequestViewCopyOptions.IdleTimeFor(
                int.TryParse(configuration[PullRequestViewCopyOptions.IdleMinutesSetting], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                    ? minutes
                    : null));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PullRequestIndexRefreshQueue>();
        services.TryAddSingleton<PullRequestTeamAreaCache>();
        if (!configuration.HasDatabaseConnectionString())
        {
            return services;
        }

        services.AddScoped<IPullRequestIndexStore, PullRequestIndexStore>();
        services.AddScoped<IPullRequestFilterSetStore, PullRequestFilterSetStore>();
        services.AddScoped<IPullRequestReviewLookup, PullRequestReviewLookup>();
        services.AddScoped<IPullRequestIndexRepositoryEnumerator, PullRequestIndexRepositoryEnumerator>();
        services.AddScoped<PullRequestIndexRefresher>();
        services.AddScoped<PullRequestHubService>();
        services.AddScoped<IPullRequestViewReviewReader, EfPullRequestViewReviewReader>();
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
