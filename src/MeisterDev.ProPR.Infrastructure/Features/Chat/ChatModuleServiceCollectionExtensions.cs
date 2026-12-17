// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Registers the chat settings, the conversation store and the execution of turns.</summary>
public static class ChatModuleServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the installation settings of the chat and, with a database, the stores and the services of the chat
    ///     settings, of the conversations and of the turns.
    /// </summary>
    public static IServiceCollection AddChatModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ChatInstallationOptions>()
            .Configure(options => options.Apply(
                configuration[ChatInstallationOptions.AllowedByDefaultSetting],
                configuration[ChatInstallationOptions.RetentionDaysSetting]));
        services.AddOptions<ChatTurnOptions>()
            .Configure(options => options.Apply(setting => configuration[setting]));
        return configuration.HasDatabaseConnectionString()
            ? services.AddChatSettingsServices().AddAiDefinitionServices().AddChatConversationServices().AddChatTurnServices()
            : services;
    }

    /// <summary>Registers the stores and the services of the chat settings and of the definitions that apply to the chat.</summary>
    public static IServiceCollection AddChatSettingsServices(this IServiceCollection services)
    {
        services.AddScoped<IChatSettingsStore, ChatSettingsStore>();
        services.AddScoped<ChatModelCatalog>();
        services.AddScoped<IAiDefinitionStore, AiDefinitionStore>();
        services.AddScoped<ChatDefinitionCatalog>();
        services.AddScoped<ChatAvailabilityService>();
        services.AddScoped<ChatSettingsService>();
        return services;
    }

    /// <summary>
    ///     Registers the service that manages the instructions, skills and agents. It needs the services of the chat settings.
    /// </summary>
    public static IServiceCollection AddAiDefinitionServices(this IServiceCollection services)
    {
        services.TryAddSingleton<IChatTokenEstimator, ChatTokenEstimator>();
        services.AddScoped<AiDefinitionService>();
        return services;
    }

    /// <summary>Registers the store and the service of the conversations. They need the services of the chat settings.</summary>
    public static IServiceCollection AddChatConversationServices(this IServiceCollection services)
    {
        services.AddScoped<IChatConversationStore, ChatConversationStore>();
        services.AddScoped<IReviewDraftChatComments, ReviewDraftChatComments>();
        services.AddScoped<ChatConversationService>();
        return services;
    }

    /// <summary>
    ///     Registers the stores, the service, the tools and the runner of the turns, the channel to the worker of the instance, the stop
    ///     signals of the running turns, and the signal and the feed of the event stream. They need the services of the
    ///     conversations.
    /// </summary>
    public static IServiceCollection AddChatTurnServices(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ChatTurnEventSignal>();
        services.AddSingleton<ChatTelemetry>();
        services.AddScoped<IChatTurnStore, ChatTurnStore>();
        services.AddSingleton<IChatTurnLeaseStore, ChatTurnLeaseStore>();
        services.AddSingleton<IChatTurnEventWriter, ChatTurnEventWriter>();
        services.AddSingleton<ChatTurnQueue>();
        services.AddSingleton<ChatTurnCancellationRegistry>();
        services.AddScoped<ChatBudgetCheck>();
        services.AddScoped<ChatExecutionScopes>();
        services.AddScoped<ChatTurnService>();
        services.AddScoped<ChatTurnEventFeed>();
        services.TryAddSingleton<IChatTokenEstimator, ChatTokenEstimator>();
        services.AddScoped<ChatReadScopeReader>();
        services.AddScoped<IChatPullRequestReader, ChatPullRequestReader>();
        services.AddSingleton<ChatRepositoryPreparations>();
        services.AddScoped<IChatRepositoryReader, ChatRepositoryReader>();
        services.AddScoped<IChatToolProvider, ChatToolProvider>();
        services.AddScoped<IChatTurnRunner, ChatTurnRunner>();
        return services;
    }
}
