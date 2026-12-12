// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using FluentValidation;
using IPNetwork = System.Net.IPNetwork;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.DataProtection;
using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Api.Features.Chat.Workers;
using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Api.Features.PullRequestView;
using MeisterDev.ProPR.Api.Features.Clients.Controllers;
using MeisterDev.ProPR.Api.Features.Crawling.Webhooks.Validators;
using MeisterDev.ProPR.Api.Features.IdentityAndAccess;
using MeisterDev.ProPR.Api.Features.IdentityAndAccess.Authentication;
using MeisterDev.ProPR.Api.Features.IdentityAndAccess.Validators;
using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Api.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Api.Features.ProCursor.Broker.Auth;
using MeisterDev.ProPR.Api.Features.ProCursor.Broker.Services;
using MeisterDev.ProPR.Api.Features.ProCursor;
using MeisterDev.ProPR.Api.Features.Reviewing.Runners;
using MeisterDev.ProPR.Api.HealthChecks;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Api.Telemetry;
using MeisterDev.ProPR.Api.Validators;
using MeisterDev.ProPR.Api.Workers;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeInsights.Controllers;
using MeisterDev.ProPR.CodeInsights.Support;
using MeisterDev.ProPR.CodeInsights.Workers;
using MeisterDev.ProPR.CodeInsights;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.Clients;
using MeisterDev.ProPR.Infrastructure.Features.Crawling;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.Licensing;
using MeisterDev.ProPR.Infrastructure.Features.Mentions;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Broker;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using MeisterDev.ProPR.Infrastructure.Features.PromptCustomization;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.ReviewArchive;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.UsageReporting;
using MeisterDev.ProPR.Infrastructure.Features.UsageStatistics;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Services;
using MeisterDev.ProPR.Observability;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Npgsql;
using Serilog.Events;
using Serilog.Formatting.Json;
using Serilog.Sinks.Grafana.Loki;
using Serilog;
using Swashbuckle.AspNetCore.Swagger;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.RateLimiting;

namespace MeisterDev.ProPR.Hosting;

/// <summary>
///     Composes and runs the ProPR API. The options add services, application parts and endpoints after ProPR's own
///     registrations.
/// </summary>
public static class ProPRHost
{
    /// <summary>Composes the API, applies startup maintenance and runs it until the host stops.</summary>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="options">Services, application parts and endpoints to add, or null for none.</param>
    public static async Task RunAsync(string[] args, ProPRHostOptions? options = null)
    {
        options ??= new ProPRHostOptions();

        // The startup logger, in use until the host's own is built. It carries the same credential-scrubbing transforms
        // the host logger does, because startup is where a configuration object is most likely to be written out and a
        // logger that redacts only after the host is built redacts nothing for the part of the run before it.
        Log.Logger = SecretLogRedaction.Apply(
                new LoggerConfiguration()
                    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .WriteTo.Console())
            .CreateLogger();

        try
        {
            AppContext.SetSwitch("System.Net.Security.UseManagedNtlm", true);

            if (await Program.TryRunHealthCheckAsync(args))
            {
                return;
            }

            // Verifies a license document against the trust anchor compiled into this build and exits. Handled here,
            // ahead of the host, because the mode reads no configuration and opens no database or socket, which 
            // lets a release run it inside the built image.
            if (await LicenseVerificationCommand.TryRunAsync(args, Console.Out, Console.Error, Console.In) is { } verifyExitCode)
            {
                Environment.ExitCode = verifyExitCode;

                return;
            }

            // The application name stays the API assembly's whichever host is the entry point, so controller discovery,
            // user secrets and the data protection identity are the same for the public host and a private one.
            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions
                {
                    Args = args,
                    ApplicationName = typeof(ProPRHost).Assembly.GetName().Name,
                });
            builder.Services.AddHttpContextAccessor();

            // Ensure user-secrets are part of the application's IConfiguration in Development
            // so values can come from env vars, user secrets, or appsettings.
            if (builder.Environment.IsDevelopment())
            {
                builder.Configuration.AddUserSecrets<Program>(true);
                builder.Configuration.AddEnvironmentVariables();
            }

            var hasDatabaseConnectionString = builder.Configuration.HasDatabaseConnectionString();
            var isTesting = builder.Environment.IsEnvironment("Testing");
            var disableHostedServices = builder.Configuration.GetValue<bool>("MEISTER_DISABLE_HOSTED_SERVICES");
            var printsLicensingIdentity = args.Contains("--print-licensing-identity", StringComparer.OrdinalIgnoreCase);

            builder.Host.UseSerilog((context, services, configuration) =>
            {
                // The identifier command writes its answer to stdout and reports a failure as one line on stderr. It
                // handles that failure at the command boundary, so application logging is suppressed for this mode to
                // keep both streams machine-readable while startup maintenance runs.
                if (printsLicensingIdentity)
                {
                    configuration.MinimumLevel.Is(LogEventLevel.Fatal);
                    return;
                }

                ConfigureSerilog(context, services, configuration);
            });

            builder.Services.Configure<HostOptions>(opts =>
                opts.ShutdownTimeout = TimeSpan.FromMinutes(3));

            builder.Services.AddInfrastructureSupport(builder.Configuration, builder.Environment);
            builder.Services.AddReviewingModule(
                builder.Configuration,
                builder.Environment,
                Program.GetSelectedCommentRelevanceFilterId());
            builder.Services.AddReviewWorkspaceServices(builder.Configuration);
            if (!isTesting && !disableHostedServices)
            {
                builder.Services.AddReviewWorkspaceCleanupWorker();
            }

            builder.Services.AddCrawlingModule(builder.Configuration, builder.Environment);
            builder.Services.AddPullRequestIndexModule(builder.Configuration);
            builder.Services.AddChatModule(builder.Configuration);
            builder.Services.AddClientsModule(builder.Configuration, builder.Environment);
            builder.Services.AddIdentityAndAccessModule(builder.Configuration, builder.Environment);
            builder.Services.AddMentionsModule(builder.Configuration, builder.Environment);
            builder.Services.AddPromptCustomizationModule(builder.Configuration, builder.Environment);
            builder.Services.AddUsageReportingModule(builder.Configuration, builder.Environment);
            builder.Services.AddLicensingModule(builder.Configuration, builder.Environment);
            builder.Services.AddUsageStatisticsModule(builder.Configuration, builder.Environment);
            builder.Services.AddReviewArchiveModule(builder.Configuration, builder.Environment);
            builder.Services.AddCodeInsightsModule(builder.Configuration, builder.Environment);
            builder.Services.AddPlatformAdminElevation(
                builder.Configuration,
                hasDatabaseConnectionString && !isTesting && !disableHostedServices);
            builder.Services.AddProCursorRemoteMode(builder.Configuration);
            // Decides which clients a code-insight read may aggregate over. Two audiences, two rules, one place: the
            // code-quality views take client access, reviewer performance takes tenant administration.
            builder.Services.AddScoped<CodeInsightScopeResolver>();

            builder.Services.AddScoped<ProCursorRuntimeConfigurationProjectionService>();
            builder.Services.AddScoped<ManagedRemoteProCursorGateway>();
            builder.Services.AddAzureDevOpsProCursorBroker();
            builder.Services.AddScoped<LocalProPrEmbeddingBroker>();
            builder.Services.AddSingleton(
                new TenantMachineAuthenticationThrottle(
                    Math.Clamp(builder.Configuration.GetValue<int?>("MEISTER_MACHINE_AUTH_GLOBAL_PERMITS_PER_SECOND") ?? 256, 1, 4096),
                    16,
                    TimeSpan.FromSeconds(1)));
            if (hasDatabaseConnectionString)
            {
                builder.Services.AddScoped<IProCursorKnowledgeSourceRepository, ProCursorKnowledgeSourceRepository>();
            }

            // The interactive-user scheme is the default: it authenticates bearer JWTs and X-User-Pat
            // credentials into HttpContext.User so the deny-by-default fallback below can see the caller.
            // The internal ProCursor shared-key scheme stays registered and is pinned explicitly on its own
            // endpoints, so making the user scheme the default does not affect it.
            if (hasDatabaseConnectionString)
            {
                builder.Services.AddScoped<TenantMachineCredentialService>();
            }

            builder.Services.AddAuthentication(UserAuthenticationDefaults.Scheme)
                .AddScheme<AuthenticationSchemeOptions, UserAuthenticationHandler>(
                    UserAuthenticationDefaults.Scheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, ProCursorSharedKeyAuthenticationHandler>(
                    ProCursorSharedKeyAuthenticationDefaults.Scheme,
                    _ => { })
                // Runners authenticate with the credential registration issued them. Pinned on their own endpoints
                // rather than made a default, so nothing else in the API can be reached with a runner credential.
                .AddScheme<AuthenticationSchemeOptions, RunnerAuthenticationHandler>(
                    RunnerAuthenticationDefaults.Scheme,
                    _ => { });

            // Deny by default: every endpoint without an explicit [Authorize]/[AllowAnonymous] (or in-code gate)
            // requires an authenticated caller. Intentionally-public endpoints opt out with [AllowAnonymous].
            builder.Services.AddAuthorization(options =>
            {
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
            });

            // Data protection: used to encrypt sensitive configuration values (e.g., AdoClientSecret). Composed by the
            // shared set-up, so this host and ProCursor hold one protection identity and one key-ring protector.
            builder.Services.AddMeisterDataProtection(builder.Configuration);

            // ProPR reads the trusted networks here, ahead of the first request, so that an invalid entry ends the start.
            var trustedProxyNetworks = TrustedProxyNetworks.Parse(builder.Configuration[TrustedProxyNetworks.ConfigurationKey]);
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.ForwardLimit = 1;
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();

                // Trust loopback and private proxy networks by default. A deployment whose proxy connects from another
                // range lists the networks of that proxy in MEISTER_TRUSTED_PROXY_NETWORKS, instead of opening forwarded
                // headers to every remote address.
                options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Loopback, 8));
                options.KnownIPNetworks.Add(new IPNetwork(IPAddress.IPv6Loopback, 128));
                options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("10.0.0.0"), 8));
                options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
                options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("192.168.0.0"), 16));
                foreach (var network in trustedProxyNetworks)
                {
                    options.KnownIPNetworks.Add(network);
                }
            });

            builder.Services.AddSingleton<IValidator<CreateClientRequest>, CreateClientRequestValidator>();
            builder.Services.AddSingleton<IValidator<PatchClientRequest>, PatchClientRequestValidator>();
            builder.Services
                .AddScoped<IValidator<CreateClientProviderConnectionRequest>,
                    CreateClientProviderConnectionRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<PatchClientProviderConnectionRequest>,
                    PatchClientProviderConnectionRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<CreateClientProviderScopeRequest>, CreateClientProviderScopeRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<PatchClientProviderScopeRequest>, PatchClientProviderScopeRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<SetClientReviewerIdentityRequest>, SetClientReviewerIdentityRequestValidator>();
            builder.Services.AddSingleton<IValidator<CreateTenantRequest>, CreateTenantRequestValidator>();
            builder.Services.AddSingleton<IValidator<UpdateTenantRequest>, UpdateTenantRequestValidator>();
            builder.Services.AddSingleton<IValidator<UpdateTenantMembershipRequest>, UpdateTenantMembershipRequestValidator>();
            builder.Services.AddSingleton<IValidator<CreateTenantMembershipRequest>, CreateTenantMembershipRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<CreateTenantSsoProviderRequest>, CreateTenantSsoProviderRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<UpdateTenantSsoProviderRequest>, UpdateTenantSsoProviderRequestValidator>();
            builder.Services.AddScoped<IValidator<CreateAdminCrawlConfigRequest>, CreateAdminCrawlConfigRequestValidator>();
            builder.Services.AddSingleton<IValidator<PatchAdminCrawlConfigRequest>, PatchAdminCrawlConfigRequestValidator>();
            builder.Services.AddSingleton<IValidator<CreateMentionConfigRequest>, CreateMentionConfigRequestValidator>();
            builder.Services.AddSingleton<IValidator<PatchMentionConfigRequest>, PatchMentionConfigRequestValidator>();
            builder.Services
                .AddScoped<IValidator<CreateAdminWebhookConfigRequest>, CreateAdminWebhookConfigRequestValidator>();
            builder.Services
                .AddSingleton<IValidator<PatchAdminWebhookConfigRequest>, PatchAdminWebhookConfigRequestValidator>();

            // Register ReviewJobWorker as singleton so WorkerHealthCheck can inject it by concrete type,
            // then forward the same instance as IHostedService.
            builder.Services.AddSingleton<ReviewJobWorker>();
            if (!disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewJobWorker>());
            }

            // Drains the webhook delivery queue. Started wherever the review worker is: an installation that
            // accepts deliveries and never turns them into reviews is worse than one that rejects them, because
            // the provider was already told the delivery arrived.
            builder.Services.AddOptions<WebhookDeliveryWorkerOptions>()
                .Configure(opts =>
                {
                    var configuration = builder.Configuration;
                    if (int.TryParse(configuration["WEBHOOK_DELIVERY_IDLE_POLL_SECONDS"], out var idle))
                    {
                        opts.IdlePollIntervalSeconds = idle;
                    }

                    if (int.TryParse(configuration["WEBHOOK_DELIVERY_CLAIM_SECONDS"], out var claim))
                    {
                        opts.ClaimDurationSeconds = claim;
                    }

                    if (int.TryParse(configuration["WEBHOOK_DELIVERY_MAX_CONCURRENCY"], out var concurrency))
                    {
                        opts.MaxConcurrency = concurrency;
                    }

                    if (int.TryParse(configuration["WEBHOOK_DELIVERY_MAX_ATTEMPTS"], out var attempts))
                    {
                        opts.MaxAttempts = attempts;
                    }

                    if (int.TryParse(configuration["WEBHOOK_DELIVERY_RETRY_BACKOFF_SECONDS"], out var backoff))
                    {
                        opts.RetryBackoffSeconds = backoff;
                    }
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Gated on persistence because that is where the queue lives: with no database there is nothing to
            // accept a delivery into and nothing to drain, and a worker polling for it would only log its own
            // absence once a second.
            if (hasDatabaseConnectionString && !disableHostedServices)
            {
                builder.Services.AddHostedService<WebhookDeliveryWorker>();
                builder.Services.AddHostedService<DiscussionRefreshWorker>();
                builder.Services.AddHostedService<PullRequestIndexRefreshWorker>();
                builder.Services.AddHostedService<PullRequestIndexPruneWorker>();
                builder.Services.AddHostedService<PullRequestViewCopyPurgeWorker>();
            }

            // AdoPrCrawlerWorker needs persistent crawl-configuration storage.
            // Register it unconditionally for DI/health consumers, but do not start it in test hosts
            // or in hosts that explicitly suppress background workers.
            builder.Services.AddSingleton<AdoPrCrawlerWorker>();
            if (!isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<AdoPrCrawlerWorker>());
            }

            var proCursorGatewayMode = Program.GetEffectiveProCursorMode(builder.Configuration);
            var useRemoteProCursor = Program.IsRemoteProCursorMode(proCursorGatewayMode);

            builder.Services.AddScoped<IProCursorGateway>(sp =>
                useRemoteProCursor
                    ? sp.GetRequiredService<ManagedRemoteProCursorGateway>()
                    : sp.GetRequiredService<DisabledProCursorGateway>());

            // The deletion of a tenant or a client disables its knowledge sources. The ProCursor service reads that
            // change before its cached configuration expires only when it is told.
            if (useRemoteProCursor)
            {
                builder.Services.AddScoped<IProCursorConfigurationNotifier>(sp => sp.GetRequiredService<HttpProCursorGateway>());
            }

            builder.Services.RemoveAll<IProCursorScmBroker>();
            builder.Services.RemoveAll<IProCursorEmbeddingBroker>();
            builder.Services.AddScoped<IProCursorScmBroker>(sp => sp.GetRequiredService<LocalProPrScmBroker>());
            builder.Services.AddScoped<IProCursorEmbeddingBroker>(sp => sp.GetRequiredService<LocalProPrEmbeddingBroker>());

            // MentionScanWorker (producer) and MentionReplyWorker (consumer) share a single bounded
            // Channel<MentionReplyJob>. Channel capacity is 1000; writer blocks when full (Wait mode).
            var mentionChannel = Channel.CreateBounded<MentionReplyJob>(
                new BoundedChannelOptions(1000)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false,
                });
            builder.Services.AddSingleton(mentionChannel);
            builder.Services.AddSingleton(mentionChannel.Reader);
            builder.Services.AddSingleton(mentionChannel.Writer);

            builder.Services.AddSingleton<MentionScanWorker>();
            if (!isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<MentionScanWorker>());
            }

            builder.Services.AddSingleton<MentionReplyWorker>();
            if (!isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<MentionReplyWorker>());
            }

            // ThreadPassScanWorker (producer) and ThreadPassWorker (consumer) share a single bounded
            // Channel<ThreadPassJob>. The passes themselves are created by pull-request synchronization; the producer
            // only moves durable rows into execution, so a restart loses nothing.
            var threadPassChannel = Channel.CreateBounded<ThreadPassJob>(
                new BoundedChannelOptions(1000)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false,
                });
            builder.Services.AddSingleton(threadPassChannel);
            builder.Services.AddSingleton(threadPassChannel.Reader);
            builder.Services.AddSingleton(threadPassChannel.Writer);

            builder.Services.AddSingleton<ThreadPassScanWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ThreadPassScanWorker>());
            }

            builder.Services.AddSingleton<ThreadPassWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ThreadPassWorker>());
            }

            // RetentionPurgeWorker deletes elapsed retained raw PR data. It depends on the review-archive
            // store, which is only registered when a database connection string is configured, so gate it
            // the same way to keep it inert in DB-less test runs.
            builder.Services.AddSingleton<RetentionPurgeWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<RetentionPurgeWorker>());
            }

            // RunnerRegistryPruneWorker removes runners that stopped calling in. Gated on the database for the
            // same reason as the sweep above; without one there is no registry to prune.
            builder.Services.AddSingleton<RunnerRegistryPruneWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<RunnerRegistryPruneWorker>());
            }

            // LicenseStageWorker reports the installation crossing a license lifecycle boundary. Gated on the database
            // because the license state provider is only registered with one; without it there is no license to read.
            builder.Services.AddSingleton<LicenseStageWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<LicenseStageWorker>());
            }

            // UsageStatisticsSendWorker sends the daily anonymous usage snapshot. Gated on the database because the
            // consent state, the opt-out and the installation identity are stored there; without one the loop has
            // nothing to read and cannot determine whether sending is permitted.
            builder.Services.AddSingleton<UsageStatisticsSendWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<UsageStatisticsSendWorker>());
            }

            // CodeInsightClassificationWorker classifies collected findings by type, post-hoc. It depends on the
            // code-insight module, which is only registered when a database connection string is configured, so gate
            // it the same way to keep it inert in DB-less test runs. The collection gate keeps it inert per client.
            builder.Services.AddSingleton<CodeInsightClassificationWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<CodeInsightClassificationWorker>());
            }

            // CodeInsightRetentionPurgeWorker deletes elapsed collected code-insight data. It depends on the
            // code-insight store, which is only registered when a database connection string is configured, so gate
            // it the same way to keep it inert in DB-less test runs.
            builder.Services.AddSingleton<CodeInsightRetentionPurgeWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<CodeInsightRetentionPurgeWorker>());
            }

            // CodeInsightCatchUpWorker projects roll-ups for findings collected before the projection existed and
            // seals pull requests whose closure the synchronization path never observed. Same gating as its siblings;
            // both sweeps are bounded per cycle and resumable, so a missed cycle costs nothing but latency.
            // ThreadMemoryKeywordWorker back-fills keywords onto memories stored before extraction existed. It needs a
            // database like the rest, and does nothing at all until AI_MEMORY_KEYWORD_BACKFILL_MAX is raised above zero.
            builder.Services.AddSingleton<ThreadMemoryKeywordWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ThreadMemoryKeywordWorker>());
            }

            // ProtocolRetentionWorker deletes protocol events older than the retention a tenant sets. Without a
            // retention a tenant keeps its events, so the worker changes nothing until an administrator sets one.
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService<ProtocolRetentionWorker>();
            }

            // ChatConversationPurgeWorker deletes the chat conversations whose last message is older than the retention
            // period of their tenant or of the installation. It runs without the licensed capability ai-chat, because the
            // retention period limits how long ProPR keeps the personal data in the conversations.
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService<ChatConversationPurgeWorker>();
            }

            // ChatTurnWorker runs the chat turns of this instance in the background: the turns that the message endpoint of
            // the instance hands to it, the turns that waited for a slot and the turns that a stopped instance left behind.
            // On a planned stop it hands its running turns back to the queue.
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddSingleton<ChatTurnWorker>();
                builder.Services.AddHostedService(sp => sp.GetRequiredService<ChatTurnWorker>());
            }

            builder.Services.AddSingleton<CodeInsightCatchUpWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<CodeInsightCatchUpWorker>());
            }

            // CodeInsightConditionWorker evaluates the quality conditions and records the transitions worth alerting
            // on. Same gating as its siblings, and the collection gate keeps it inert per client. It writes only to its
            // own event table, so it cannot disturb collection, sealing, or projection.
            builder.Services.AddSingleton<CodeInsightConditionWorker>();
            if (hasDatabaseConnectionString && !isTesting && !disableHostedServices)
            {
                builder.Services.AddHostedService(sp => sp.GetRequiredService<CodeInsightConditionWorker>());
            }

            // The same public address the allowed browser origin comes from, offered to the layers that have to name
            // this installation in text they send elsewhere. Reading the configuration key stays with the resolver,
            // so a review that wants to link to itself does not reach for host configuration of its own.
            builder.Services.AddOptions<PublicApplicationOptions>()
                .Configure(options =>
                    options.UiOrigin = PublicApplicationUrlResolver.GetConfiguredPublicUiOrigin(builder.Configuration))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The sentence appended to every comment ProPR posts, stating that the content was generated by AI. Bound
            // here because comments are posted from this host. A value a host would not render as written stops
            // startup, because the marker discharges a transparency obligation and a mangled one does not.
            builder.Services.AddOptions<PostedCommentMarkerOptions>()
                .Configure(options => options.Marker = builder.Configuration["MEISTER_AI_GENERATED_MARKER"])
                .ValidateDataAnnotations()
                .ValidateOnStart();

            builder.Services.AddBrowserCorsPolicies(builder.Configuration);

            // Extension callers get a policy of their own, without credentials. Their origin cannot be
            // enumerated, because Firefox randomises it per installation, so it is matched by scheme, and a scheme
            // match must not carry the refresh-token cookie.
            builder.Services.AddSingleton<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider,
                BrowserCorsPolicyProvider>();

            // Anti-automation on the credential endpoints: a per-client-IP fixed window. Disabled by default under
            // Testing (the in-memory test server has no per-request client IP, which would collapse every request
            // into one partition). Complemented by the per-account lockout in the login path.
            builder.Services.AddOptions<AuthRateLimitOptions>()
                .Configure(options =>
                {
                    options.Enabled = bool.TryParse(builder.Configuration["MEISTER_AUTH_RATELIMIT_ENABLED"], out var enabled)
                        ? enabled
                        : !isTesting;
                    if (int.TryParse(builder.Configuration["MEISTER_AUTH_RATELIMIT_PERMITS"], out var permits))
                    {
                        options.PermitLimit = permits;
                    }

                    if (int.TryParse(builder.Configuration["MEISTER_AUTH_RATELIMIT_EXTENSION_PERMITS"], out var extensionPermits))
                    {
                        options.ExtensionPermitLimit = extensionPermits;
                    }

                    if (int.TryParse(builder.Configuration["MEISTER_AUTH_RATELIMIT_WINDOW_SECONDS"], out var windowSeconds))
                    {
                        options.WindowSeconds = windowSeconds;
                    }
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The website sign-in and refresh share the "auth" window. ProPR Lens renews its access with two requests per
            // renewal, and its sign-in endpoints count against a window of their own, so that the renewals of a team behind
            // one address do not use up the window of the website.
            builder.Services.AddRateLimiter(limiterOptions =>
            {
                limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                limiterOptions.AddPolicy("auth", httpContext => SignInPartition(httpContext, "auth", limits => limits.PermitLimit));
                limiterOptions.AddPolicy(
                    "extension-sign-in", httpContext => SignInPartition(httpContext, "extension-sign-in", limits => limits.ExtensionPermitLimit));

                static RateLimitPartition<string> SignInPartition(HttpContext httpContext, string policy, Func<AuthRateLimitOptions, int> permitLimit)
                {
                    var authRateLimit = httpContext.RequestServices.GetRequiredService<IOptions<AuthRateLimitOptions>>().Value;
                    if (!authRateLimit.Enabled)
                    {
                        return RateLimitPartition.GetNoLimiter(policy + "-disabled");
                    }

                    var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey,
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = permitLimit(authRateLimit),
                            Window = TimeSpan.FromSeconds(authRateLimit.WindowSeconds),
                            QueueLimit = 0,
                        });
                }
            });

            // JSON list responses are highly repetitive and compress by roughly six times. Without this the
            // admin surfaces send every byte uncompressed, which is free on a local network and the dominant
            // cost of a page load over anything slower.
            builder.Services.AddResponseCompression(options =>
            {
                // Compression over TLS can expose a secret that sits in the same response as attacker-influenced
                // content (the BREACH class of attack). These are authenticated JSON reads of review data, and
                // the API returns no CSRF token or secret in a response body, so the exposure does not apply.
                options.EnableForHttps = true;
                options.Providers.Add<BrotliCompressionProvider>();
                options.Providers.Add<GzipCompressionProvider>();
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json"]);

                // A compressing stream holds back the bytes of a server-sent event until its block is full, so the events
                // of a chat turn would arrive late or only at the end of the turn.
                options.ExcludedMimeTypes = ["text/event-stream"];
            });
            // Brotli is preferred by browsers when both are offered, so its level decides what most callers get.
            // At the fastest setting it compresses this API's list responses to roughly twice the size gzip
            // manages, which would make offering it a regression; Optimal puts it comfortably ahead instead.
            builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
            builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

            var mvc = builder.Services.AddControllers()
                // Feature projects that ship their own endpoints have to be named here: MVC discovers controllers in the
                // entry assembly and in referenced assemblies it can see parts for, not in every reference. The API
                // assembly is named as well, so its controllers are found when another assembly is the entry assembly.
                .AddApplicationPart(typeof(ProPRHost).Assembly)
                .AddApplicationPart(typeof(CodeQualityController).Assembly)
                .AddJsonOptions(opts => Program.ConfigureJsonSerialization(opts.JsonSerializerOptions));
            foreach (var part in options.ApplicationParts)
            {
                mvc.AddApplicationPart(part);
            }

            builder.Services.AddSingleton<ReviewJobMetrics>();
            builder.Services.AddSingleton<RunnerFleetMetrics>();

            builder.Services.AddProPrTelemetry(
                builder.Configuration,
                "MeisterDev.ProPR.Api",
                [
                    ReviewJobTelemetry.Source.Name,
                    "MeisterProPR.Webhooks",
                    "MeisterProPR.Crawling",
                    "MeisterProPR.Infrastructure",
                    ChatTelemetry.ActivitySourceName,
                ],
                ["MeisterDEV.ProPR"]);

            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(options =>
            {
                options.SwaggerDoc("v1", new OpenApiInfo { Title = "Meister DEV ProPR API", Version = "v1" });
                options.SchemaFilter<LicensingNullableReferenceSchemaFilter>();
                options.SchemaFilter<NullableReferenceSchemaFilter>();
                options.SchemaFilter<WithheldReviewFindingSchemaFilter>();
                options.SchemaFilter<ChatRequestSchemaFilter>();
                options.RequestBodyFilter<ChatRequestSchemaFilter>();
                options.OperationFilter<PremiumFeatureUnavailableOperationFilter>();
                options.OperationFilter<EventStreamOperationFilter>();
                // Matches every first-party assembly, not just MeisterDev.ProPR.*, so types contributed by the
                // extracted provider library keep their documentation in the emitted contract. A narrower glob drops
                // those descriptions silently: the schema still generates, it just loses its prose.
                foreach (var xmlFile in Directory.GetFiles(AppContext.BaseDirectory, "MeisterDev.*.xml"))
                {
                    options.IncludeXmlComments(xmlFile);
                }

                options.SchemaFilter<ScmContractDescriptionSchemaFilter>();
            });

            var healthChecksBuilder = builder.Services.AddHealthChecks()
                .AddCheck<WorkerHealthCheck>("worker");

            if (useRemoteProCursor)
            {
                builder.Services.AddHttpClient(nameof(RemoteProCursorHealthCheck));
                healthChecksBuilder.AddCheck<RemoteProCursorHealthCheck>("procursor-remote");
            }

            if (hasDatabaseConnectionString)
            {
                healthChecksBuilder.AddCheck<DatabaseHealthCheck>("database");
            }

            static Task WriteHealthResponse(HttpContext httpContext, HealthReport report)
            {
                var payload = new
                {
                    status = report.Status.ToString(),
                    totalDurationMs = report.TotalDuration.TotalMilliseconds,
                    entries = report.Entries.ToDictionary(
                        entry => entry.Key,
                        entry => new
                        {
                            status = entry.Value.Status.ToString(),
                            description = entry.Value.Description,
                            durationMs = entry.Value.Duration.TotalMilliseconds,
                            data = entry.Value.Data.ToDictionary(item => item.Key, item => item.Value),
                        }),
                };

                return httpContext.Response.WriteAsJsonAsync(payload);
            }

            // Runs after every ProPR registration, so a host can replace a ProPR service or add its own, including the
            // execution authority.
            options.ConfigureServices?.Invoke(new ProPRServiceContext(builder.Services, builder.Configuration, builder.Environment));

            var app = builder.Build();
            TenantMachineOperationPolicy.ValidateRegisteredActions(
                app.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider>()
                    .ActionDescriptors.Items.OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>());
            ExtensionOperationPolicy.ValidateRegisteredActions(
                app.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider>()
                    .ActionDescriptors.Items.OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>());

            if (args.Contains("--generate-openapi", StringComparer.OrdinalIgnoreCase))
            {
                using var scope = app.Services.CreateScope();
                var swaggerProvider = scope.ServiceProvider.GetRequiredService<ISwaggerProvider>();
                var openApi = swaggerProvider.GetSwagger("v1");
                var outputPath = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..", "openapi.json"));

                await using var stream = File.Create(outputPath);
                await using var writer = new StreamWriter(stream);
                var jsonWriter = new OpenApiJsonWriter(writer);
                openApi.SerializeAsV3(jsonWriter);
                await writer.FlushAsync();

                Log.Information("Generated OpenAPI document at {OpenApiPath}", outputPath);
                return;
            }

            // Applies the pending migrations of this image and ends without starting the host, its workers or the rest
            // of the startup maintenance. A deploy runs it against a copy of the live database, so a migration that
            // fails on the data of the installation stops the deploy before the running release or its database change.
            if (args.Contains("--migrate", StringComparer.OrdinalIgnoreCase))
            {
                if (!hasDatabaseConnectionString)
                {
                    Log.Error("--migrate needs the connection string of the database in DB_CONNECTION_STRING.");
                    Environment.ExitCode = 1;
                    return;
                }

                using var scope = app.Services.CreateScope();
                await StartupDatabaseMigrations.ApplyAsync(
                    scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>(),
                    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StartupDatabaseMigrations)));
                return;
            }

            // Prints the identifier this installation reports itself under, so it can be read from a shell without the
            // admin UI. The identifier is created on this read when the installation has none yet.
            //
            // The command applies no migrations and runs no seeding, because a command that reads an identifier must
            // not change the schema of a live installation. Run from a newer image against a database that running
            // replicas serve from, startup maintenance would apply that image's migrations to it, and this mode holds
            // application logging at fatal, so no record of the change would be written. The schema has to be in place
            // already, which it is once the API has started against this database.
            if (printsLicensingIdentity)
            {
                if (!hasDatabaseConnectionString)
                {
                    await Console.Error.WriteLineAsync("No database is configured. Set DB_CONNECTION_STRING and run the command again.");
                    Environment.ExitCode = 1;
                    return;
                }

                try
                {
                    using var scope = app.Services.CreateScope();
                    var licensingIdentityStore = scope.ServiceProvider.GetRequiredService<ILicensingIdentityStore>();
                    Console.WriteLine(await licensingIdentityStore.GetOrCreateAsync());
                }
                catch (Exception exception) when (Program.IsMissingRelation(exception))
                {
                    // The database is reachable but carries no licensing tables. Reported as its own line because the
                    // remedy is not the same as for a connection or permission failure, and the raw message names a
                    // relation without saying what creates it.
                    await Console.Error.WriteLineAsync(
                        "The licensing schema is not present in this database. Start the API once against it so the migrations are applied, then run the command again.");
                    Environment.ExitCode = 1;
                }
                catch (Exception exception)
                {
                    // Everything is caught because this is an entry point. A stack trace is not what a shell caller can
                    // act on, so a failure is reported as one line naming what went wrong plus a non-zero status a
                    // script can read.
                    await Console.Error.WriteLineAsync($"The licensing identity could not be read: {exception.Message}");
                    Environment.ExitCode = 1;
                }

                return;
            }

            // Builds the AI provider driver registry while the host is still starting. The registry rejects a
            // composition that registers two drivers for one provider family, and every other consumer of it resolves
            // per request, so without this resolution the rejection would first surface during a review. It runs ahead
            // of startup maintenance so a composition error is reported before the schema of a live installation is
            // touched. Building it is also what runs the one add-in discovery pass, so the add-in directories are read
            // here and never again for the life of the process.
            _ = app.Services.GetRequiredService<IAiProviderDriverRegistry>();

            // Apply migrations, secret/logical-model backfills, startup recovery, and seeding when a database is configured.
            await app.ApplyStartupMaintenanceAsync(hasDatabaseConnectionString);

            // Written once per replica at startup so the identifier can be found in the log of an installation whose
            // admin UI is not reachable. It is created on this read when the installation has none yet.
            if (hasDatabaseConnectionString)
            {
                using var licensingIdentityScope = app.Services.CreateScope();
                var licensingIdentity = await licensingIdentityScope.ServiceProvider
                    .GetRequiredService<ILicensingIdentityStore>()
                    .GetOrCreateAsync();

                Program.LogLicensingIdentity(
                    licensingIdentityScope.ServiceProvider.GetRequiredService<ILogger<Program>>(),
                    licensingIdentity);

                // Writes whether the identity providers of the installation are in use, and the reason when the license
                // does not cover them. Without the password sign-in and without a licensed provider for platform
                // administrators, it ends the start.
                await InstallationSsoStartupDiagnostics.ReportAsync(
                    licensingIdentityScope.ServiceProvider,
                    licensingIdentityScope.ServiceProvider.GetRequiredService<ILogger<Program>>());
            }

            // The warning runs ahead of the forwarded headers middleware, so that it tests the address of the connection and
            // not the client address that a trusted proxy forwarded.
            app.UseMiddleware<UntrustedProxyWarningMiddleware>();
            app.UseForwardedHeaders();

            // Ahead of the endpoints it compresses, and ahead of CORS so preflight replies are left alone.
            app.UseResponseCompression();

            app.UseSerilogRequestLogging(opts =>
            {
                opts.GetLevel = (httpContext, _, exception) =>
                {
                    // Failures keep their level whatever the request was. A runner being refused is the one poll
                    // worth reading, and demoting it by path would hide what an operator looks for when a fleet
                    // stops taking work.
                    if (exception is not null || httpContext.Response.StatusCode >= 400)
                    {
                        return LogEventLevel.Information;
                    }

                    var path = httpContext.Request.Path;
                    if (path.StartsWithSegments("/healthz") || path.StartsWithSegments("/livez"))
                    {
                        return LogEventLevel.Verbose; // Verbose = Trace in Serilog
                    }

                    // Every runner asks for work every few seconds, so on an installation with a fleet these are
                    // most of the request log and carry almost none of its information: the answer is nearly always
                    // that there is no work. Kept at debug, which is where a lease is investigated anyway.
                    if (path.StartsWithSegments("/runners/lease"))
                    {
                        return LogEventLevel.Debug;
                    }

                    return LogEventLevel.Information;
                };
            });

            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            // Chrome Private Network Access: when a public origin calls localhost the browser
            // sends a preflight with Access-Control-Request-Private-Network: true and requires
            // Access-Control-Allow-Private-Network: true in the response before allowing the request.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
                {
                    ctx.Response.Headers.Append("Access-Control-Allow-Private-Network", "true");
                }

                await next();
            });

            app.UseCors();
            // Authenticates the caller into HttpContext.User (and the AuthHelpers Items contract) before
            // authorization evaluates the deny-by-default fallback policy.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Headers.ContainsKey("X-Tenant-Machine-Token") &&
                    !ctx.RequestServices.GetRequiredService<TenantMachineAuthenticationThrottle>().TryAcquireGlobal())
                {
                    ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }

                await next();
            });
            app.UseAuthentication();
            app.Use(async (ctx, next) =>
            {
                if (ctx.Items[TenantMachineAuthenticationThrottle.ThrottledItemKey] is true)
                {
                    ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }

                if (ctx.Items[TenantMachineOperationPolicy.TenantItemKey] is Guid &&
                    !await TenantMachineOperationPolicy.AuthorizeAsync(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                if (ctx.Items[ExtensionOperationPolicy.ItemKey] is true && !ExtensionOperationPolicy.Authorize(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await next();
            });
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapControllers();
            app.MapHealthChecks(
                    "/livez",
                    new HealthCheckOptions
                    {
                        Predicate = _ => false,
                        ResponseWriter = WriteHealthResponse,
                    })
                .AllowAnonymous();
            app.MapHealthChecks(
                    "/healthz",
                    new HealthCheckOptions
                    {
                        ResponseWriter = WriteHealthResponse,
                    })
                .AllowAnonymous();
            app.MapPrometheusScrapingEndpoint().AllowAnonymous();

            // A host's own endpoints come after ProPR's, behind the same authentication and authorization middleware.
            options.MapEndpoints?.Invoke(app);

            await app.RunAsync();
        }
        catch (Exception ex) when (ex is not HostAbortedException and not InvalidOperationException)
        {
            Log.Fatal(ex, "Application terminated unexpectedly");

            // Reported as a failure to whatever started the process. Falling out of this block sets no exit code, so
            // the process would end at zero and a container runtime, an orchestrator or a release step would read a
            // fatal startup failure as a clean run.
            Environment.ExitCode = 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static void ConfigureSerilog(HostBuilderContext context, IServiceProvider services, LoggerConfiguration configuration)
    {
        configuration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", "Meister DEV ProPR");

        SecretLogRedaction.Apply(configuration);

        if (!context.HostingEnvironment.IsDevelopment())
        {
            configuration.WriteTo.Console(new JsonFormatter());
        }

        var lokiUrl = context.Configuration["LOKI_URL"];
        if (!string.IsNullOrWhiteSpace(lokiUrl))
        {
            configuration.WriteTo.GrafanaLoki(
                lokiUrl,
                [new LokiLabel { Key = "app", Value = "meister-dev-propr" }]);
        }
    }
}

/// <summary>Additions a host makes to ProPR's composition.</summary>
public sealed class ProPRHostOptions
{
    /// <summary>Assemblies whose controllers are added beside ProPR's.</summary>
    public IList<Assembly> ApplicationParts { get; } = new List<Assembly>();

    /// <summary>Registers services after ProPR's own registrations, so a registration here replaces ProPR's.</summary>
    public Action<ProPRServiceContext>? ConfigureServices { get; set; }

    /// <summary>Maps endpoints after ProPR's controllers and health endpoints.</summary>
    public Action<WebApplication>? MapEndpoints { get; set; }
}

/// <summary>The service collection a host adds to, with the configuration and environment ProPR was composed with.</summary>
/// <param name="Services">The service collection.</param>
/// <param name="Configuration">The host configuration.</param>
/// <param name="Environment">The host environment.</param>
public sealed record ProPRServiceContext(IServiceCollection Services, IConfiguration Configuration, IHostEnvironment Environment);
