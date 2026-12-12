// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.DependencyInjection;

internal static class CommentRelevanceServiceCollectionExtensions
{
    public static IServiceCollection AddCommentRelevanceFiltering(
        this IServiceCollection services,
        string? selectedImplementationId = null)
    {
        services.AddSingleton(new CommentRelevanceFilterSelection(selectedImplementationId));
        services.AddSingleton<ICommentRelevanceAmbiguityEvaluator, AiCommentRelevanceAmbiguityEvaluator>();

        services.AddSingleton<PassThroughCommentRelevanceFilter>();
        services.AddSingleton<HeuristicCommentRelevanceFilter>();
        services.AddSingleton<HybridCommentRelevanceFilter>();
        services.AddSingleton<ICommentRelevanceFilter>(sp => sp.GetRequiredService<PassThroughCommentRelevanceFilter>());
        services.AddSingleton<ICommentRelevanceFilter>(sp => sp.GetRequiredService<HeuristicCommentRelevanceFilter>());
        services.AddSingleton<ICommentRelevanceFilter>(sp => sp.GetRequiredService<HybridCommentRelevanceFilter>());
        services.AddSingleton<CommentRelevanceFilterRegistry>();
        services.AddSingleton<CommentRelevanceFilterExecutor>();

        return services;
    }
}
