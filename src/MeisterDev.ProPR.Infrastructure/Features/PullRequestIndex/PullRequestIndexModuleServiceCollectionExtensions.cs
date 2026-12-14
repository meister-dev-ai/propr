// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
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

    /// <summary>Registers the index services, its store and its refresh queue.</summary>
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
        services.AddScoped<IPullRequestListRepositoryStore, PullRequestListRepositoryStore>();
        services.AddScoped<PullRequestListRepositoryService>();
        services.AddScoped<IPullRequestIndexRepositoryEnumerator, PullRequestIndexRepositoryEnumerator>();
        services.AddScoped<PullRequestIndexRefresher>();
        services.AddScoped<PullRequestHubService>();
        return services;
    }
}
