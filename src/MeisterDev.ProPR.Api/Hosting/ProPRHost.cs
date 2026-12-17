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
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.Clients;
using MeisterDev.ProPR.Infrastructure.Features.Crawling;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.Licensing;
using MeisterDev.ProPR.Infrastructure.Features.Mentions;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Broker;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using MeisterDev.ProPR.Infrastructure.Features.PromptCustomization;
using MeisterDev.ProPR.Infrastructure.Features.Providers;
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

            var builder = CreateBuilder(args);
            var composition = HostComposition.Read(builder.Configuration, builder.Environment, args);
            AddProPRServices(builder, options, composition);

            var app = builder.Build();
            ValidateOperationPolicies(app);
            if (await TryRunCommandAsync(app, args, composition))
            {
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
            await app.ApplyStartupMaintenanceAsync(composition.HasDatabase);

            // Written once per replica at startup so the identifier can be found in the log of an installation whose
            // admin UI is not reachable. It is created on this read when the installation has none yet.
            if (composition.HasDatabase)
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

            UseProPRPipeline(app);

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

    internal static WebApplicationBuilder CreateBuilder(string[] args)
    {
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

        return builder;
    }

    internal static void AddProPRServices(WebApplicationBuilder builder, ProPRHostOptions options, HostComposition composition)
    {
        var services = builder.Services;
        var configuration = builder.Configuration;
        builder.Host.UseSerilog((context, serviceProvider, loggerConfiguration) =>
        {
            // The identifier command writes its answer to stdout and reports a failure as one line on stderr. It
            // handles that failure at the command boundary, so application logging is suppressed for this mode to
            // keep both streams machine-readable while startup maintenance runs.
            if (composition.PrintsLicensingIdentity)
            {
                loggerConfiguration.MinimumLevel.Is(LogEventLevel.Fatal);
                return;
            }

            ConfigureSerilog(context, serviceProvider, loggerConfiguration);
        });

        services.Configure<HostOptions>(opts =>
            opts.ShutdownTimeout = TimeSpan.FromMinutes(3));

        AddFeatureModules(builder, composition);
        AddProCursorServices(services, configuration, composition);
        AddAuthenticationAndAuthorization(services, composition);

        // Data protection: used to encrypt sensitive configuration values (e.g., AdoClientSecret). Composed by the
        // shared set-up, so this host and ProCursor hold one protection identity and one key-ring protector.
        services.AddMeisterDataProtection(configuration);

        AddForwardedHeaders(services, configuration);
        AddRequestValidators(services);
        AddBackgroundWorkers(services, configuration, composition);

        // The same public address the allowed browser origin comes from, offered to the layers that have to name
        // this installation in text they send elsewhere. Reading the configuration key stays with the resolver,
        // so a review that wants to link to itself does not reach for host configuration of its own.
        services.AddOptions<PublicApplicationOptions>()
            .Configure(options =>
                options.UiOrigin = PublicApplicationUrlResolver.GetConfiguredPublicUiOrigin(configuration))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // The sentence appended to every comment ProPR posts, stating that the content was generated by AI. Bound
        // here because comments are posted from this host. A value a host would not render as written stops
        // startup, because the marker discharges a transparency obligation and a mangled one does not.
        services.AddOptions<PostedCommentMarkerOptions>()
            .Configure(options => options.Marker = configuration["MEISTER_AI_GENERATED_MARKER"])
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddBrowserCorsPolicies(configuration);

        // Extension callers get a policy of their own, without credentials. Their origin cannot be
        // enumerated, because Firefox randomises it per installation, so it is matched by scheme, and a scheme
        // match must not carry the refresh-token cookie.
        services.AddSingleton<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider,
            BrowserCorsPolicyProvider>();

        AddSignInRateLimits(services, configuration, composition);
        AddResponseCompression(services);
        AddControllersAndOpenApi(services, configuration, options);
        AddHealthChecks(services, composition);

        // Runs after every ProPR registration, so a host can replace a ProPR service or add its own, including the
        // execution authority.
        options.ConfigureServices?.Invoke(new ProPRServiceContext(builder.Services, configuration, builder.Environment));
    }

    private static void AddFeatureModules(WebApplicationBuilder builder, HostComposition composition)
    {
        var services = builder.Services;
        var configuration = builder.Configuration;
        var environment = builder.Environment;
        services.AddInfrastructureSupport(configuration, environment);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(
            configuration,
            environment,
            Program.GetSelectedCommentRelevanceFilterId());
        services.AddReviewWorkspaceServices(configuration);
        if (composition.StartsWorkers)
        {
            services.AddReviewWorkspaceCleanupWorker();
        }

        services.AddCrawlingModule(configuration, environment);
        services.AddPullRequestIndexModule(configuration);
        services.AddPullRequestViewModule(configuration);
        services.AddChatModule(configuration);
        services.AddClientsModule(configuration, environment);
        services.AddIdentityAndAccessModule(configuration, environment);
        services.AddMentionsModule(configuration, environment);
        services.AddPromptCustomizationModule(configuration, environment);
        services.AddUsageReportingModule(configuration, environment);
        services.AddLicensingModule(configuration, environment);
        services.AddUsageStatisticsModule(configuration, environment);
        services.AddReviewArchiveModule(configuration, environment);
        services.AddCodeInsightsModule(configuration, environment);
        services.AddPlatformAdminElevation(
            configuration,
            composition.StartsDatabaseWorkers);
        services.AddProCursorRemoteMode(configuration);
        // Decides which clients a code-insight read may aggregate over. Two audiences, two rules, one place: the
        // code-quality views take client access, reviewer performance takes tenant administration.
        services.AddScoped<CodeInsightScopeResolver>();
    }

    private static void AddProCursorServices(IServiceCollection services, IConfiguration configuration, HostComposition composition)
    {
        services.AddScoped<ProCursorRuntimeConfigurationProjectionService>();
        services.AddScoped<ManagedRemoteProCursorGateway>();
        services.AddAzureDevOpsProCursorBroker();
        services.AddScoped<LocalProPrEmbeddingBroker>();
        services.AddSingleton(
            new TenantMachineAuthenticationThrottle(
                Math.Clamp(configuration.GetValue<int?>("MEISTER_MACHINE_AUTH_GLOBAL_PERMITS_PER_SECOND") ?? 256, 1, 4096),
                16,
                TimeSpan.FromSeconds(1)));
        if (composition.HasDatabase)
        {
            services.AddScoped<IProCursorKnowledgeSourceRepository, ProCursorKnowledgeSourceRepository>();
        }

        services.AddScoped<IProCursorGateway>(sp =>
            composition.UseRemoteProCursor
                ? sp.GetRequiredService<ManagedRemoteProCursorGateway>()
                : sp.GetRequiredService<DisabledProCursorGateway>());

        // The deletion of a tenant or a client disables its knowledge sources. The ProCursor service reads that
        // change before its cached configuration expires only when it is told.
        if (composition.UseRemoteProCursor)
        {
            services.AddScoped<IProCursorConfigurationNotifier>(sp => sp.GetRequiredService<HttpProCursorGateway>());
        }

        services.RemoveAll<IProCursorScmBroker>();
        services.RemoveAll<IProCursorEmbeddingBroker>();
        services.AddScoped<IProCursorScmBroker>(sp => sp.GetRequiredService<LocalProPrScmBroker>());
        services.AddScoped<IProCursorEmbeddingBroker>(sp => sp.GetRequiredService<LocalProPrEmbeddingBroker>());
    }

    private static void AddAuthenticationAndAuthorization(IServiceCollection services, HostComposition composition)
    {
        // The interactive-user scheme is the default: it authenticates bearer JWTs and X-User-Pat
        // credentials into HttpContext.User so the deny-by-default fallback below can see the caller.
        // The internal ProCursor shared-key scheme stays registered and is pinned explicitly on its own
        // endpoints, so making the user scheme the default does not affect it.
        if (composition.HasDatabase)
        {
            services.AddScoped<TenantMachineCredentialService>();
        }

        services.AddAuthentication(UserAuthenticationDefaults.Scheme)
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
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });
    }

    private static void AddForwardedHeaders(IServiceCollection services, IConfiguration configuration)
    {
        // ProPR reads the trusted networks here, ahead of the first request, so that an invalid entry ends the start.
        var trustedProxyNetworks = TrustedProxyNetworks.Parse(configuration[TrustedProxyNetworks.ConfigurationKey]);
        services.Configure<ForwardedHeadersOptions>(options =>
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
    }

    private static void AddRequestValidators(IServiceCollection services)
    {
        services.AddSingleton<IValidator<CreateClientRequest>, CreateClientRequestValidator>();
        services.AddSingleton<IValidator<PatchClientRequest>, PatchClientRequestValidator>();
        services
            .AddScoped<IValidator<CreateClientProviderConnectionRequest>,
                CreateClientProviderConnectionRequestValidator>();
        services
            .AddSingleton<IValidator<PatchClientProviderConnectionRequest>,
                PatchClientProviderConnectionRequestValidator>();
        services
            .AddSingleton<IValidator<CreateClientProviderScopeRequest>, CreateClientProviderScopeRequestValidator>();
        services
            .AddSingleton<IValidator<PatchClientProviderScopeRequest>, PatchClientProviderScopeRequestValidator>();
        services
            .AddSingleton<IValidator<SetClientReviewerIdentityRequest>, SetClientReviewerIdentityRequestValidator>();
        services.AddSingleton<IValidator<CreateTenantRequest>, CreateTenantRequestValidator>();
        services.AddSingleton<IValidator<UpdateTenantRequest>, UpdateTenantRequestValidator>();
        services.AddSingleton<IValidator<UpdateTenantMembershipRequest>, UpdateTenantMembershipRequestValidator>();
        services.AddSingleton<IValidator<CreateTenantMembershipRequest>, CreateTenantMembershipRequestValidator>();
        services
            .AddSingleton<IValidator<CreateTenantSsoProviderRequest>, CreateTenantSsoProviderRequestValidator>();
        services
            .AddSingleton<IValidator<UpdateTenantSsoProviderRequest>, UpdateTenantSsoProviderRequestValidator>();
        services.AddScoped<IValidator<CreateAdminCrawlConfigRequest>, CreateAdminCrawlConfigRequestValidator>();
        services.AddSingleton<IValidator<PatchAdminCrawlConfigRequest>, PatchAdminCrawlConfigRequestValidator>();
        services.AddSingleton<IValidator<CreateMentionConfigRequest>, CreateMentionConfigRequestValidator>();
        services.AddSingleton<IValidator<PatchMentionConfigRequest>, PatchMentionConfigRequestValidator>();
        services
            .AddScoped<IValidator<CreateAdminWebhookConfigRequest>, CreateAdminWebhookConfigRequestValidator>();
        services
            .AddSingleton<IValidator<PatchAdminWebhookConfigRequest>, PatchAdminWebhookConfigRequestValidator>();
    }

    private static void AddBackgroundWorkers(IServiceCollection services, IConfiguration configuration, HostComposition composition)
    {
        // Register ReviewJobWorker as singleton so WorkerHealthCheck can inject it by concrete type,
        // then forward the same instance as IHostedService.
        AddWorker<ReviewJobWorker>(services, composition.HostedServicesEnabled);

        // Drains the webhook delivery queue. Started wherever the review worker is: an installation that
        // accepts deliveries and never turns them into reviews is worse than one that rejects them, because
        // the provider was already told the delivery arrived.
        services.AddOptions<WebhookDeliveryWorkerOptions>()
            .Configure(opts =>
            {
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
        if (composition.HasDatabase && composition.HostedServicesEnabled)
        {
            services.AddHostedService<WebhookDeliveryWorker>();
            services.AddHostedService<DiscussionRefreshWorker>();
            services.AddHostedService<PullRequestIndexRefreshWorker>();
            services.AddHostedService<PullRequestIndexPruneWorker>();
            services.AddHostedService<PullRequestViewCopyPurgeWorker>();
        }

        // AdoPrCrawlerWorker needs persistent crawl-configuration storage.
        // Register it unconditionally for DI/health consumers, but do not start it in test hosts
        // or in hosts that explicitly suppress background workers.
        AddWorker<AdoPrCrawlerWorker>(services, composition.StartsWorkers);


        // MentionScanWorker (producer) and MentionReplyWorker (consumer) share a single bounded
        // Channel<MentionReplyJob>. Channel capacity is 1000; writer blocks when full (Wait mode).
        var mentionChannel = Channel.CreateBounded<MentionReplyJob>(
            new BoundedChannelOptions(1000)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            });
        services.AddSingleton(mentionChannel);
        services.AddSingleton(mentionChannel.Reader);
        services.AddSingleton(mentionChannel.Writer);

        AddWorker<MentionScanWorker>(services, composition.StartsWorkers);

        AddWorker<MentionReplyWorker>(services, composition.StartsWorkers);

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
        services.AddSingleton(threadPassChannel);
        services.AddSingleton(threadPassChannel.Reader);
        services.AddSingleton(threadPassChannel.Writer);

        AddWorker<ThreadPassScanWorker>(services, composition.StartsDatabaseWorkers);

        AddWorker<ThreadPassWorker>(services, composition.StartsDatabaseWorkers);

        // RetentionPurgeWorker deletes elapsed retained raw PR data. It depends on the review-archive
        // store, which is only registered when a database connection string is configured, so gate it
        // the same way to keep it inert in DB-less test runs.
        AddWorker<RetentionPurgeWorker>(services, composition.StartsDatabaseWorkers);

        // RunnerRegistryPruneWorker removes runners that stopped calling in. Gated on the database for the
        // same reason as the sweep above; without one there is no registry to prune.
        AddWorker<RunnerRegistryPruneWorker>(services, composition.StartsDatabaseWorkers);

        // LicenseStageWorker reports the installation crossing a license lifecycle boundary. Gated on the database
        // because the license state provider is only registered with one; without it there is no license to read.
        AddWorker<LicenseStageWorker>(services, composition.StartsDatabaseWorkers);

        // UsageStatisticsSendWorker sends the daily anonymous usage snapshot. Gated on the database because the
        // consent state, the opt-out and the installation identity are stored there; without one the loop has
        // nothing to read and cannot determine whether sending is permitted.
        AddWorker<UsageStatisticsSendWorker>(services, composition.StartsDatabaseWorkers);

        // CodeInsightClassificationWorker classifies collected findings by type, post-hoc. It depends on the
        // code-insight module, which is only registered when a database connection string is configured, so gate
        // it the same way to keep it inert in DB-less test runs. The collection gate keeps it inert per client.
        AddWorker<CodeInsightClassificationWorker>(services, composition.StartsDatabaseWorkers);

        // CodeInsightRetentionPurgeWorker deletes elapsed collected code-insight data. It depends on the
        // code-insight store, which is only registered when a database connection string is configured, so gate
        // it the same way to keep it inert in DB-less test runs.
        AddWorker<CodeInsightRetentionPurgeWorker>(services, composition.StartsDatabaseWorkers);

        // CodeInsightCatchUpWorker projects roll-ups for findings collected before the projection existed and
        // seals pull requests whose closure the synchronization path never observed. Same gating as its siblings;
        // both sweeps are bounded per cycle and resumable, so a missed cycle costs nothing but latency.
        // ThreadMemoryKeywordWorker back-fills keywords onto memories stored before extraction existed. It needs a
        // database like the rest, and does nothing at all until AI_MEMORY_KEYWORD_BACKFILL_MAX is raised above zero.
        AddWorker<ThreadMemoryKeywordWorker>(services, composition.StartsDatabaseWorkers);

        // ProtocolRetentionWorker deletes protocol events older than the retention a tenant sets. Without a
        // retention a tenant keeps its events, so the worker changes nothing until an administrator sets one.
        if (composition.StartsDatabaseWorkers)
        {
            services.AddHostedService<ProtocolRetentionWorker>();
        }

        // ChatConversationPurgeWorker deletes the chat conversations whose last message is older than the retention
        // period of their tenant or of the installation. It runs without the licensed capability ai-chat, because the
        // retention period limits how long ProPR keeps the personal data in the conversations.
        if (composition.StartsDatabaseWorkers)
        {
            services.AddHostedService<ChatConversationPurgeWorker>();
        }

        // ChatTurnWorker runs the chat turns of this instance in the background: the turns that the message endpoint of
        // the instance hands to it, the turns that waited for a slot and the turns that a stopped instance left behind.
        // On a planned stop it hands its running turns back to the queue.
        if (composition.StartsDatabaseWorkers)
        {
            services.AddSingleton<ChatTurnWorker>();
            services.AddHostedService(sp => sp.GetRequiredService<ChatTurnWorker>());
        }

        AddWorker<CodeInsightCatchUpWorker>(services, composition.StartsDatabaseWorkers);

        // CodeInsightConditionWorker evaluates the quality conditions and records the transitions worth alerting
        // on. Same gating as its siblings, and the collection gate keeps it inert per client. It writes only to its
        // own event table, so it cannot disturb collection, sealing, or projection.
        AddWorker<CodeInsightConditionWorker>(services, composition.StartsDatabaseWorkers);
    }

    // Registers a worker as a singleton, so that health checks and other services can resolve it by its type, and starts
    // the same instance as a hosted service when the host starts the worker.
    private static void AddWorker<TWorker>(IServiceCollection services, bool start)
        where TWorker : class, IHostedService
    {
        services.AddSingleton<TWorker>();
        if (start)
        {
            services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<TWorker>());
        }
    }

    private static void AddSignInRateLimits(IServiceCollection services, IConfiguration configuration, HostComposition composition)
    {
        // Anti-automation on the credential endpoints: a per-client-IP fixed window. Disabled by default under
        // Testing (the in-memory test server has no per-request client IP, which would collapse every request
        // into one partition). Complemented by the per-account lockout in the login path.
        services.AddOptions<AuthRateLimitOptions>()
            .Configure(options =>
            {
                options.Enabled = bool.TryParse(configuration["MEISTER_AUTH_RATELIMIT_ENABLED"], out var enabled)
                    ? enabled
                    : composition.IsTesting is false;
                if (int.TryParse(configuration["MEISTER_AUTH_RATELIMIT_PERMITS"], out var permits))
                {
                    options.PermitLimit = permits;
                }

                if (int.TryParse(configuration["MEISTER_AUTH_RATELIMIT_EXTENSION_PERMITS"], out var extensionPermits))
                {
                    options.ExtensionPermitLimit = extensionPermits;
                }

                if (int.TryParse(configuration["MEISTER_AUTH_RATELIMIT_WINDOW_SECONDS"], out var windowSeconds))
                {
                    options.WindowSeconds = windowSeconds;
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // The website sign-in and refresh share the "auth" window. ProPR Lens renews its access with two requests per
        // renewal, and its sign-in endpoints count against a window of their own, so that the renewals of a team behind
        // one address do not use up the window of the website.
        services.AddRateLimiter(limiterOptions =>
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
    }

    private static void AddResponseCompression(IServiceCollection services)
    {
        // JSON list responses are highly repetitive and compress by roughly six times. Without this the
        // admin surfaces send every byte uncompressed, which is free on a local network and the dominant
        // cost of a page load over anything slower.
        services.AddResponseCompression(options =>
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
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
    }

    private static void AddControllersAndOpenApi(IServiceCollection services, IConfiguration configuration, ProPRHostOptions options)
    {
        var mvc = services.AddControllers()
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

        services.AddSingleton<ReviewJobMetrics>();
        services.AddSingleton<RunnerFleetMetrics>();

        services.AddProPrTelemetry(
            configuration,
            "MeisterDev.ProPR.Api",
            [
                ReviewJobTelemetry.Source.Name,
                "MeisterProPR.Webhooks",
                "MeisterProPR.Crawling",
                "MeisterProPR.Infrastructure",
                ChatTelemetry.ActivitySourceName,
            ],
            ["MeisterDEV.ProPR"]);

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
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
    }

    private static void AddHealthChecks(IServiceCollection services, HostComposition composition)
    {
        var healthChecksBuilder = services.AddHealthChecks()
            .AddCheck<WorkerHealthCheck>("worker");

        if (composition.UseRemoteProCursor)
        {
            services.AddHttpClient(nameof(RemoteProCursorHealthCheck));
            healthChecksBuilder.AddCheck<RemoteProCursorHealthCheck>("procursor-remote");
        }

        if (composition.HasDatabase)
        {
            healthChecksBuilder.AddCheck<DatabaseHealthCheck>("database");
        }
    }

    private static Task WriteHealthResponse(HttpContext httpContext, HealthReport report)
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

    private static void ValidateOperationPolicies(WebApplication app)
    {
        TenantMachineOperationPolicy.ValidateRegisteredActions(
            app.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider>()
                .ActionDescriptors.Items.OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>());
        ExtensionOperationPolicy.ValidateRegisteredActions(
            app.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider>()
                .ActionDescriptors.Items.OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>());
    }

    // Runs a command-line mode that ends after its work, without starting the host. Returns true when a mode ran.
    private static async Task<bool> TryRunCommandAsync(WebApplication app, string[] args, HostComposition composition)
    {
        if (args.Contains("--generate-openapi", StringComparer.OrdinalIgnoreCase))
        {
            await GenerateOpenApiAsync(app);
            return true;
        }

        // Applies the pending migrations of this image and ends without starting the host, its workers or the rest
        // of the startup maintenance. A deploy runs it against a copy of the live database, so a migration that
        // fails on the data of the installation stops the deploy before the running release or its database change.
        if (args.Contains("--migrate", StringComparer.OrdinalIgnoreCase))
        {
            await MigrateAsync(app, composition);
            return true;
        }

        // Prints the identifier this installation reports itself under, so it can be read from a shell without the
        // admin UI. The identifier is created on this read when the installation has none yet.
        //
        // The command applies no migrations and runs no seeding, because a command that reads an identifier must
        // not change the schema of a live installation. Run from a newer image against a database that running
        // replicas serve from, startup maintenance would apply that image's migrations to it, and this mode holds
        // application logging at fatal, so no record of the change would be written. The schema has to be in place
        // already, which it is once the API has started against this database.
        if (composition.PrintsLicensingIdentity)
        {
            await PrintLicensingIdentityAsync(app, composition);
            return true;
        }

        return false;
    }

    private static async Task GenerateOpenApiAsync(WebApplication app)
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
    }

    private static async Task MigrateAsync(WebApplication app, HostComposition composition)
    {
        if (!composition.HasDatabase)
        {
            Log.Error("--migrate needs the connection string of the database in DB_CONNECTION_STRING.");
            Environment.ExitCode = 1;
            return;
        }

        using var scope = app.Services.CreateScope();
        await StartupDatabaseMigrations.ApplyAsync(
            scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>(),
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StartupDatabaseMigrations)));
    }

    private static async Task PrintLicensingIdentityAsync(WebApplication app, HostComposition composition)
    {
        if (!composition.HasDatabase)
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
    }

    private static void UseProPRPipeline(WebApplication app)
    {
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
    }

    // The facts about the start that decide which services and workers the host composes.
    internal sealed record HostComposition(
        bool HasDatabase,
        bool IsTesting,
        bool HostedServicesEnabled,
        bool PrintsLicensingIdentity,
        bool UseRemoteProCursor)
    {
        // Workers that a test host does not start.
        public bool StartsWorkers => !this.IsTesting && this.HostedServicesEnabled;

        // Workers that also need the database.
        public bool StartsDatabaseWorkers => this.HasDatabase && this.StartsWorkers;

        public static HostComposition Read(IConfiguration configuration, IHostEnvironment environment, string[] args)
        {
            return new HostComposition(
                configuration.HasDatabaseConnectionString(),
                environment.IsEnvironment("Testing"),
                !configuration.GetValue<bool>("MEISTER_DISABLE_HOSTED_SERVICES"),
                args.Contains("--print-licensing-identity", StringComparer.OrdinalIgnoreCase),
                Program.IsRemoteProCursorMode(Program.GetEffectiveProCursorMode(configuration)));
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
