// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.Ai.Providers.Transport;
using MeisterDev.ProPR.Application.Features.Clients.Contracts;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.TenantData;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Api.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;

namespace MeisterDev.ProPR.Api.Tests.Controllers;

/// <summary>
///     Integration tests for <see cref="MeisterDev.ProPR.Api.Controllers.ClientsController" />
///     admin and crawl-configuration endpoints.
/// </summary>
public sealed class ClientsControllerTests(ClientsControllerTests.ClientsApiFactory factory)
    : IClassFixture<ClientsControllerTests.ClientsApiFactory>
{
    private const string ValidAdminKey = "admin-key-min-16-chars-ok";

    [Fact]
    public async Task CopyConfiguration_CopiesSelectedConnectionsWithoutCredentialsOrChangingClientIdentity()
    {
        var source = await this.AddClientAsync("Configuration source");
        var target = await this.AddClientAsync("Configuration destination");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var sourceRow = await db.Clients.SingleAsync(row => row.Id == source.Id);
        sourceRow.CustomSystemMessage = "Review for operational reliability.";
        sourceRow.GroupFileReviews = true;
        sourceRow.GroupFileReviewMaxInputTokens = 25_000;
        sourceRow.MonthlyBudgetHardCapUsd = 30;
        var scm = new ClientScmConnectionRecord
        {
            Id = Guid.NewGuid(), ClientId = source.Id, DisplayName = "Engineering SCM",
            HostBaseUrl = "https://git.example.test", EncryptedSecretMaterial = "protected-scm-key", IsActive = true,
            StoreThreads = true,
        };
        var ai = new AiConnectionProfileRecord
        {
            Id = Guid.NewGuid(), ClientId = source.Id, DisplayName = "Engineering AI", ProviderKind = "openAi",
            BaseUrl = "https://api.openai.com/v1", AuthMode = "apiKey", DiscoveryMode = "manual",
            ProtectedSecret = "protected-ai-key", IsActive = true,
            DefaultHeaders = new() { ["x-custom-token"] = "custom-key" },
            DefaultQueryParams = new() { ["token"] = "query-key" },
        };
        var model = new AiConfiguredModelRecord
        {
            Id = Guid.NewGuid(), ConnectionProfileId = ai.Id, DisplayName = "Review model", RemoteModelId = "review-model",
            OperationKinds = ["Chat"], SupportedProtocolModes = ["chatCompletions"], InputCostPer1MUsd = 3,
        };
        db.ClientScmConnections.Add(scm);
        db.AiConnectionProfiles.Add(ai);
        db.AiConfiguredModels.Add(model);
        db.ClientReviewPasses.Add(
            new ClientReviewPassRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, Ordinal = 1, ConfiguredModelId = model.Id, Lens = "Reliability",
            });
        var logicalModel = new LogicalModelOverrideRecord
        {
            Id = Guid.NewGuid(), ClientId = source.Id, Name = "deep-review", ConnectionId = ai.Id,
            ConfiguredModelId = model.Id, Capability = AiOperationKind.Chat, ProtocolMode = "Auto",
        };
        db.LogicalModelOverrides.Add(logicalModel);
        db.ClientPurposeLogicalModels.Add(
            new ClientPurposeLogicalModelRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, LogicalModelName = logicalModel.Name, Purpose = AiPurpose.ReviewDefault,
            });
        db.ClientReviewPasses.Add(
            new ClientReviewPassRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, Ordinal = 2, LogicalModelName = logicalModel.Name,
            });
        db.AiConnectionProfiles.Add(
            new AiConnectionProfileRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, DisplayName = "Unselected AI", BaseUrl = ai.BaseUrl,
            });
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var response = await client.PostAsJsonAsync(
            $"/clients/{target.Id}/configuration-copy", new
            {
                sourceClientId = source.Id,
                clientSettings = true,
                scmConnections = true,
                scmConnectionIds = new[] { scm.Id },
                aiConnections = true,
                aiConnectionIds = new[] { ai.Id },
            });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(row => row.Id == target.Id);
        Assert.Equal(target.DisplayName, updated.DisplayName);
        Assert.Equal(target.IsActive, updated.IsActive);
        Assert.Equal(sourceRow.CustomSystemMessage, updated.CustomSystemMessage);
        Assert.True(updated.GroupFileReviews);
        Assert.Equal(25_000, updated.GroupFileReviewMaxInputTokens);
        Assert.Null(updated.MonthlyBudgetHardCapUsd);
        var copiedScm = await db.ClientScmConnections.SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal(scm.DisplayName, copiedScm.DisplayName);
        Assert.True(copiedScm.StoreThreads);
        Assert.False(copiedScm.IsActive);
        Assert.Empty(copiedScm.EncryptedSecretMaterial);
        var copiedAi = await db.AiConnectionProfiles.Include(row => row.ConfiguredModels).SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal(ai.BaseUrl, copiedAi.BaseUrl);
        Assert.False(copiedAi.IsActive);
        Assert.Null(copiedAi.ProtectedSecret);
        Assert.Empty(copiedAi.DefaultHeaders);
        Assert.Empty(copiedAi.DefaultQueryParams);
        var copiedModel = Assert.Single(copiedAi.ConfiguredModels);
        Assert.Equal(model.RemoteModelId, copiedModel.RemoteModelId);
        Assert.Equal(model.InputCostPer1MUsd, copiedModel.InputCostPer1MUsd);
        Assert.NotEqual(model.Id, copiedModel.Id);
        var passes = await db.ClientReviewPasses.Where(row => row.ClientId == target.Id).OrderBy(row => row.Ordinal).ToListAsync();
        Assert.Equal(2, passes.Count);
        Assert.Equal(copiedModel.Id, passes[0].ConfiguredModelId);
        Assert.Equal(logicalModel.Name, passes[1].LogicalModelName);
        var copiedLogicalModel = await db.LogicalModelOverrides.SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal(copiedAi.Id, copiedLogicalModel.ConnectionId);
        Assert.Equal(copiedModel.Id, copiedLogicalModel.ConfiguredModelId);
        Assert.Equal(
            logicalModel.Name,
            (await db.ClientPurposeLogicalModels.SingleAsync(row => row.ClientId == target.Id)).LogicalModelName);
        Assert.True(
            await db.TenantAuditEntries.AnyAsync(entry => entry.TenantId == target.TenantId &&
                                                          entry.EventType == "client.configuration.copied" && entry.Detail!.Contains(target.Id.ToString())));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyConfiguration_PreservesEffectiveDestinationAiRouting(bool clientOverride)
    {
        var source = await this.AddClientAsync("Source with named model");
        var target = await this.AddClientAsync("Destination with existing model");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var sourceProfile = AddCopyProfile(db, source.Id, "Source AI");
        var destinationProfile = AddCopyProfile(db, target.Id, "Destination AI");
        var now = DateTimeOffset.UtcNow;
        db.LogicalModelOverrides.Add(
            new LogicalModelOverrideRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, Name = "review", ConnectionId = sourceProfile.Id,
                ConfiguredModelId = sourceProfile.ConfiguredModels.Single().Id, Capability = AiOperationKind.Chat,
                ProtocolMode = "Auto", CreatedAt = now, UpdatedAt = now,
            });
        db.LogicalModelOverrides.Add(
            new LogicalModelOverrideRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, Name = "triage", ConnectionId = sourceProfile.Id,
                ConfiguredModelId = sourceProfile.ConfiguredModels.Single().Id, Capability = AiOperationKind.Chat,
                ProtocolMode = "Auto", CreatedAt = now, UpdatedAt = now,
            });
        var destinationModelId = destinationProfile.ConfiguredModels.Single().Id;
        if (clientOverride)
        {
            db.LogicalModelOverrides.Add(
                new LogicalModelOverrideRecord
                {
                    Id = Guid.NewGuid(), ClientId = target.Id, Name = "review", ConnectionId = destinationProfile.Id,
                    ConfiguredModelId = destinationModelId, Capability = AiOperationKind.Chat, ProtocolMode = "Auto",
                    CreatedAt = now, UpdatedAt = now,
                });
        }
        else
        {
            db.LogicalModels.Add(
                new LogicalModelRecord
                {
                    Id = Guid.NewGuid(), TenantId = target.TenantId, Name = "review", ConnectionId = destinationProfile.Id,
                    ConfiguredModelId = destinationModelId, Capability = AiOperationKind.Chat, ProtocolMode = "Auto",
                    CreatedAt = now, UpdatedAt = now,
                });
        }

        db.ClientPurposeLogicalModels.AddRange(
            new ClientPurposeLogicalModelRecord
            {
                Id = Guid.NewGuid(), ClientId = target.Id, LogicalModelName = "review", Purpose = AiPurpose.ReviewDefault,
            },
            new ClientPurposeLogicalModelRecord
            {
                Id = Guid.NewGuid(), ClientId = source.Id, LogicalModelName = "triage", Purpose = AiPurpose.ReviewTriage,
            });
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var response = await client.PostAsJsonAsync(
            $"/clients/{target.Id}/configuration-copy", new
            {
                sourceClientId = source.Id, aiConnections = true, aiConnectionIds = new[] { sourceProfile.Id },
            });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        db.ChangeTracker.Clear();
        var reviewOverride = await db.LogicalModelOverrides.SingleOrDefaultAsync(row => row.ClientId == target.Id && row.Name == "review");
        Assert.Equal(clientOverride ? destinationProfile.Id : (Guid?)null, reviewOverride?.ConnectionId);
        Assert.True(await db.LogicalModelOverrides.AnyAsync(row => row.ClientId == target.Id && row.Name == "triage"));
        var route = await db.ClientPurposeLogicalModels.SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal("review", route.LogicalModelName);
        Assert.Equal(AiPurpose.ReviewDefault, route.Purpose);
        Assert.Equal(2, await db.AiConnectionProfiles.CountAsync(row => row.ClientId == target.Id));
    }

    [Fact]
    public async Task CopyConfiguration_ReviewPassMatchesAnEarlierCopyAfterEndpointCredentialsAreRemoved()
    {
        var source = await this.AddClientAsync("Source with endpoint query");
        var target = await this.AddClientAsync("Destination for endpoint query");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var profile = AddCopyProfile(db, source.Id, "AI with endpoint query");
        profile.BaseUrl += "?token=private#fragment";
        db.ClientReviewPasses.Add(
            new ClientReviewPassRecord
            {
                Id = Guid.NewGuid(), Ordinal = 1, ClientId = source.Id, ConfiguredModelId = profile.ConfiguredModels.Single().Id,
            });
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        var route = $"/clients/{target.Id}/configuration-copy";
        using var connection = await client.PostAsJsonAsync(
            route, new
            {
                sourceClientId = source.Id, aiConnections = true, aiConnectionIds = new[] { profile.Id },
            });
        Assert.Equal(HttpStatusCode.NoContent, connection.StatusCode);
        using var settings = await client.PostAsJsonAsync(route, new { sourceClientId = source.Id, clientSettings = true });
        Assert.Equal(HttpStatusCode.NoContent, settings.StatusCode);

        var copied = await db.AiConnectionProfiles.Include(row => row.ConfiguredModels).SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal("https://api.openai.com/v1", copied.BaseUrl);
        Assert.Equal(copied.ConfiguredModels.Single().Id, (await db.ClientReviewPasses.SingleAsync(row => row.ClientId == target.Id)).ConfiguredModelId);
    }

    private static AiConnectionProfileRecord AddCopyProfile(MeisterProPRDbContext db, Guid clientId, string name)
    {
        var id = Guid.NewGuid();
        var connection = new AiConnectionProfileRecord
        {
            Id = id, ClientId = clientId, DisplayName = name, ProviderKind = "openAi",
            BaseUrl = "https://api.openai.com/v1", AuthMode = "apiKey", DiscoveryMode = "manual",
            IsActive = true, ProtectedSecret = "protected-ai-key",
            ConfiguredModels =
            [
                new AiConfiguredModelRecord
                {
                    Id = Guid.NewGuid(), ConnectionProfileId = id, DisplayName = "Review model", RemoteModelId = "review-model",
                    OperationKinds = ["Chat"], SupportedProtocolModes = ["chatCompletions"],
                },
            ],
        };
        db.AiConnectionProfiles.Add(connection);
        return connection;
    }

    [Fact]
    public async Task CopyConfiguration_InvalidSelectionDoesNotWriteClientSettings()
    {
        var source = await this.AddClientAsync("Invalid selection source");
        var target = await this.AddClientAsync("Invalid selection destination");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var update = await client.PatchAsJsonAsync($"/clients/{source.Id}", new { customSystemMessage = "Source settings" });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        using var response = await client.PostAsJsonAsync(
            $"/clients/{target.Id}/configuration-copy", new
            {
                sourceClientId = source.Id,
                clientSettings = true,
                scmConnections = true,
                scmConnectionIds = new[] { Guid.NewGuid() },
            });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        Assert.Null((await db.Clients.SingleAsync(row => row.Id == target.Id)).CustomSystemMessage);
    }

    [Fact]
    public async Task CopyConfiguration_MissingSourceIdReturnsValidationError()
    {
        var target = await this.AddClientAsync("Destination with missing source");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var response = await client.PostAsJsonAsync($"/clients/{target.Id}/configuration-copy", new { clientSettings = true });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("sourceClientId", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CopyConfiguration_MapsProCursorScopesAndCopiesOnlyBudgetAndCodeInsightsConfiguration()
    {
        var source = await this.AddClientAsync("Knowledge source client");
        var target = await this.AddClientAsync("Knowledge destination client");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var sourceRow = await db.Clients.SingleAsync(row => row.Id == source.Id);
        sourceRow.MonthlyBudgetHardCapUsd = 50;
        sourceRow.IncrementBudgetSoftCapUsd = 2;
        sourceRow.CodeInsightsCollectionEnabled = true;
        sourceRow.CustomSystemMessage = "Do not copy this setting.";

        var connectionId = Guid.NewGuid();
        var scopeId = Guid.NewGuid();
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId, ClientId = source.Id, DisplayName = "SCM with knowledge source",
                HostBaseUrl = "https://dev.azure.com", EncryptedSecretMaterial = "protected-scm-key",
                Scopes =
                [
                    new ClientScmScopeRecord
                    {
                        Id = scopeId, ClientId = source.Id, ConnectionId = connectionId,
                        ScopePath = "https://dev.azure.com/engineering", ExternalScopeId = "engineering", ScopeType = "organization",
                    },
                ],
            });
        var knowledge = new ProCursorKnowledgeSource(
            Guid.NewGuid(), source.Id, "Reference repo", ProCursorSourceKind.Repository, "https://dev.azure.com/engineering",
            "engineering", "reference", "main", "/docs", true, "Full", scopeId);
        var branch = knowledge.AddTrackedBranch(Guid.NewGuid(), "main", ProCursorRefreshTriggerMode.BranchUpdate, true);
        branch.RecordIndexedCommit("abcd1234");
        branch.SetEnabled(false);
        db.ProCursorKnowledgeSources.Add(knowledge);
        var tag = new CodeInsightCustomTag
        {
            Id = Guid.NewGuid(), ClientId = source.Id, Slug = "dependency-review",
            DisplayName = "Dependency review", Definition = "Check direct dependencies.",
        };
        db.CodeInsightCustomTags.Add(tag);
        await db.SaveChangesAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var response = await client.PostAsJsonAsync(
            $"/clients/{target.Id}/configuration-copy", new
            {
                sourceClientId = source.Id,
                budgetSettings = true,
                proCursorSettings = true,
                codeInsightsSettings = true,
                scmConnections = true,
                scmConnectionIds = new[] { connectionId },
            });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(row => row.Id == target.Id);
        Assert.Equal(50, updated.MonthlyBudgetHardCapUsd);
        Assert.Equal(2, updated.IncrementBudgetSoftCapUsd);
        Assert.True(updated.CodeInsightsCollectionEnabled);
        Assert.Null(updated.CustomSystemMessage);
        var copiedScope = await db.ClientScmScopes.SingleAsync(row => row.ClientId == target.Id);
        Assert.NotEqual(scopeId, copiedScope.Id);
        var copiedKnowledge = await db.ProCursorKnowledgeSources.Include(row => row.TrackedBranches)
            .SingleAsync(row => row.ClientId == target.Id);
        Assert.Equal(copiedScope.Id, copiedKnowledge.OrganizationScopeId);
        Assert.Equal("/docs", copiedKnowledge.RootPath);
        var copiedBranch = Assert.Single(copiedKnowledge.TrackedBranches);
        Assert.Equal(ProCursorRefreshTriggerMode.BranchUpdate, copiedBranch.RefreshTriggerMode);
        Assert.True(copiedBranch.MiniIndexEnabled);
        Assert.False(copiedBranch.IsEnabled);
        Assert.Null(copiedBranch.LastIndexedCommitSha);
        var copiedTag = await db.CodeInsightCustomTags.SingleAsync(row => row.ClientId == target.Id);
        Assert.NotEqual(tag.Id, copiedTag.Id);
        Assert.Equal(tag.Definition, copiedTag.Definition);
        await scope.ServiceProvider.GetRequiredService<IProCursorConfigurationNotifier>().Received(1)
            .SourceChangedAsync(copiedKnowledge.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CopyConfiguration_TenantAdministratorCanUseOnlyClientsTheyAdminister()
    {
        var allowedSource = await this.AddClientAsync("Tenant configuration source");
        var target = await this.AddClientAsync("Tenant configuration destination");
        var otherTenantClient = await this.SeedBudgetTestClientAsync("external-config-source");
        using var scope = factory.Services.CreateScope();
        var user = new AppUser { Id = Guid.NewGuid() };
        user.TenantMemberships.Add(
            new TenantMembership
            {
                TenantId = target.TenantId, UserId = user.Id, Role = TenantRole.TenantAdministrator,
            });
        scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdWithAssignmentsAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(user);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateUserToken(user.Id));
        var route = $"/clients/{target.Id}/configuration-copy";
        using var sources = JsonDocument.Parse(await client.GetStringAsync($"{route}/sources"));
        var ids = sources.RootElement.EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(allowedSource.Id, ids);
        Assert.DoesNotContain(target.Id, ids);
        Assert.DoesNotContain(otherTenantClient, ids);

        using var deniedOptions = await client.GetAsync($"{route}/sources/{otherTenantClient}");
        Assert.Equal(HttpStatusCode.NotFound, deniedOptions.StatusCode);
        using var deniedCopy = await client.PostAsJsonAsync(route, new { sourceClientId = otherTenantClient, clientSettings = true });
        Assert.Equal(HttpStatusCode.NotFound, deniedCopy.StatusCode);
        using var deniedDestination = await client.PostAsJsonAsync(
            $"/clients/{otherTenantClient}/configuration-copy", new { sourceClientId = allowedSource.Id, clientSettings = true });
        Assert.Equal(HttpStatusCode.Forbidden, deniedDestination.StatusCode);
        using var allowedCopy = await client.PostAsJsonAsync(route, new { sourceClientId = allowedSource.Id, clientSettings = true });
        Assert.Equal(HttpStatusCode.NoContent, allowedCopy.StatusCode);
    }

    [Fact]
    public async Task CopyConfiguration_RequiresTenantOrPlatformAdministration()
    {
        var source = await this.AddClientAsync("Source for client administrator");
        var target = await this.AddClientAsync("Destination for client administrator");
        using var scope = factory.Services.CreateScope();
        var user = new AppUser { Id = Guid.NewGuid() };
        user.TenantMemberships.Add(new TenantMembership { TenantId = target.TenantId, UserId = user.Id });
        user.ClientAssignments.Add(new UserClientRole { ClientId = source.Id, UserId = user.Id, Role = ClientRole.ClientAdministrator });
        user.ClientAssignments.Add(new UserClientRole { ClientId = target.Id, UserId = user.Id, Role = ClientRole.ClientAdministrator });
        scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdWithAssignmentsAsync(user.Id, Arg.Any<CancellationToken>())
            .Returns(user);

        using var client = factory.CreateClient();
        var route = $"/clients/{target.Id}/configuration-copy";
        var selection = new { sourceClientId = source.Id, clientSettings = true };
        using var anonymous = await client.PostAsJsonAsync(route, selection);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateUserToken(user.Id));
        using var clientAdmin = await client.PostAsJsonAsync(route, selection);
        Assert.Equal(HttpStatusCode.Forbidden, clientAdmin.StatusCode);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("shieldsIo")]
    public async Task FindingBadgeStyleRoundTripsThroughPatchAndGet(string selected)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var owner = await db.Clients.AsNoTracking().SingleAsync(record => record.Id == factory.ClientId);
        var first = new ClientRecord
            { Id = Guid.NewGuid(), TenantId = owner.TenantId, DisplayName = "Badge style", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var second = new ClientRecord
            { Id = Guid.NewGuid(), TenantId = owner.TenantId, DisplayName = "Other badge style", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        db.Clients.AddRange(first, second);
        await db.SaveChangesAsync();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var response = await client.PatchAsJsonAsync($"/clients/{first.Id}", new { findingBadgeStyle = selected });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var patched = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(selected, patched.RootElement.GetProperty("findingBadgeStyle").GetString());
        using var omitted = await client.PatchAsJsonAsync($"/clients/{first.Id}", new { displayName = "Renamed badge style" });
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        using var loaded = JsonDocument.Parse(await client.GetStringAsync($"/clients/{first.Id}"));
        Assert.Equal(selected, loaded.RootElement.GetProperty("findingBadgeStyle").GetString());
        using var isolated = JsonDocument.Parse(await client.GetStringAsync($"/clients/{second.Id}"));
        Assert.Equal("shieldsIo", isolated.RootElement.GetProperty("findingBadgeStyle").GetString());
        db.ChangeTracker.Clear();
        Assert.Equal(
            selected == "plain" ? FindingBadgeStyle.Plain : FindingBadgeStyle.ShieldsIo,
            (await db.Clients.SingleAsync(record => record.Id == first.Id)).FindingBadgeStyle);
    }

    [Fact]
    public async Task FindingTypeDestinations_OfANewClientListMissingTestsAndDocumentationInTheSummary()
    {
        var created = await this.AddClientAsync("Default destinations");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var loaded = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));

        Assert.Equal(
            new Dictionary<string, string> { ["documentation-tests:missing"] = "summary" },
            ReadDestinations(loaded.RootElement));
        Assert.Empty(ReadWithheldTypes(loaded.RootElement));
    }

    // API consumers that write the list of finding types that are not posted keep working: the list is read back
    // through the same field and as reviewOnly entries of the destination map.
    [Fact]
    public async Task WithheldFindingTypes_WrittenThroughTheEarlierField_ReadBackThroughBothFields()
    {
        var created = await this.AddClientAsync("Earlier type field");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var withheld = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { withheldFindingTypes = new[] { "naming-clarity" } });
        Assert.Equal(HttpStatusCode.OK, withheld.StatusCode);
        using var afterWithheld = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));
        Assert.Equal(["naming-clarity"], ReadWithheldTypes(afterWithheld.RootElement));
        Assert.Equal(
            new Dictionary<string, string> { ["documentation-tests:missing"] = "summary", ["naming-clarity"] = "reviewOnly" },
            ReadDestinations(afterWithheld.RootElement));

        using var replaced = await client.PatchAsJsonAsync(
            $"/clients/{created.Id}",
            new { findingTypeDestinations = new Dictionary<string, string> { ["security"] = "summary", ["design-structure"] = "reviewOnly" } });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        using var afterReplace = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync());
        Assert.Equal(["design-structure"], ReadWithheldTypes(afterReplace.RootElement));
        Assert.Equal(
            new Dictionary<string, string> { ["design-structure"] = "reviewOnly", ["security"] = "summary" },
            ReadDestinations(afterReplace.RootElement));

        // Clearing the list through the earlier field posts the reviewOnly types as comments again and leaves the
        // other destinations as they are.
        using var cleared = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { withheldFindingTypes = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var afterClear = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync());
        Assert.Empty(ReadWithheldTypes(afterClear.RootElement));
        Assert.Equal(new Dictionary<string, string> { ["security"] = "summary" }, ReadDestinations(afterClear.RootElement));
    }

    // A consumer that reads the list of finding types that are not posted and writes it back unchanged keeps the
    // destinations with a qualifier that the list cannot express.
    [Fact]
    public async Task WithheldFindingTypes_WrittenBackUnchanged_KeepTheDestinationsWithAQualifier()
    {
        var created = await this.AddClientAsync("Earlier type field written back");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        var destinations = new Dictionary<string, string> { ["documentation-tests"] = "reviewOnly", ["documentation-tests:missing"] = "summary" };

        using var set = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { findingTypeDestinations = destinations });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        using var afterSet = JsonDocument.Parse(await set.Content.ReadAsStringAsync());
        var withheld = ReadWithheldTypes(afterSet.RootElement);
        Assert.Equal(["documentation-tests"], withheld);

        using var written = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { withheldFindingTypes = withheld });
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
        using var afterWrite = JsonDocument.Parse(await written.Content.ReadAsStringAsync());
        Assert.Equal(destinations, ReadDestinations(afterWrite.RootElement));
    }

    [Fact]
    public async Task FindingTypeDestinations_TogetherWithTheEarlierField_AreRefused()
    {
        var created = await this.AddClientAsync("Both type fields");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var response = await client.PatchAsJsonAsync(
            $"/clients/{created.Id}",
            new
            {
                withheldFindingTypes = new[] { "naming-clarity" },
                findingTypeDestinations = new Dictionary<string, string> { ["security"] = "summary" },
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // A request that omits the limit leaves it unchanged, and an explicit null removes it.
    [Fact]
    public async Task MaximumFindingsToPost_StartsAtTwentyAndIsSetLeftAndClearedThroughPatch()
    {
        var created = await this.AddClientAsync("Findings limit");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var initial = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));
        Assert.Equal(20, initial.RootElement.GetProperty("maximumFindingsToPost").GetInt32());

        using var set = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { maximumFindingsToPost = 10 });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        using var afterSet = JsonDocument.Parse(await set.Content.ReadAsStringAsync());
        Assert.Equal(10, afterSet.RootElement.GetProperty("maximumFindingsToPost").GetInt32());

        using var omitted = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { displayName = "Findings limit renamed" });
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        using var afterOmitted = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));
        Assert.Equal(10, afterOmitted.RootElement.GetProperty("maximumFindingsToPost").GetInt32());

        using var clearContent = new StringContent("{\"maximumFindingsToPost\":null}", Encoding.UTF8, "application/json");
        using var cleared = await client.PatchAsync($"/clients/{created.Id}", clearContent);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var afterClear = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));
        Assert.Equal(JsonValueKind.Null, afterClear.RootElement.GetProperty("maximumFindingsToPost").ValueKind);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        Assert.Null((await db.Clients.AsNoTracking().SingleAsync(record => record.Id == created.Id)).MaximumFindingsToPost);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task MaximumFindingsToPost_BelowOne_IsRefused(int limit)
    {
        var created = await this.AddClientAsync($"Findings limit {limit}");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var response = await client.PatchAsJsonAsync($"/clients/{created.Id}", new { maximumFindingsToPost = limit });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var loaded = JsonDocument.Parse(await client.GetStringAsync($"/clients/{created.Id}"));
        Assert.Equal(20, loaded.RootElement.GetProperty("maximumFindingsToPost").GetInt32());
    }

    [Fact]
    public async Task FileReviewGroupingSettings_RoundTripIndependentlyForEachClient()
    {
        var first = await this.AddClientAsync("Grouped reviews");
        var second = await this.AddClientAsync("Individual reviews");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var initial = JsonDocument.Parse(await client.GetStringAsync($"/clients/{first.Id}"));
        Assert.False(initial.RootElement.GetProperty("groupFileReviews").GetBoolean());
        Assert.Equal(80_000, initial.RootElement.GetProperty("groupFileReviewMaxInputTokens").GetInt32());

        using var set = await client.PatchAsJsonAsync($"/clients/{first.Id}", new { groupFileReviews = true, groupFileReviewMaxInputTokens = 12_000 });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        using var updated = JsonDocument.Parse(await set.Content.ReadAsStringAsync());
        Assert.True(updated.RootElement.GetProperty("groupFileReviews").GetBoolean());
        Assert.Equal(12_000, updated.RootElement.GetProperty("groupFileReviewMaxInputTokens").GetInt32());
        using var persisted = JsonDocument.Parse(await client.GetStringAsync($"/clients/{first.Id}"));
        Assert.True(persisted.RootElement.GetProperty("groupFileReviews").GetBoolean());
        Assert.Equal(12_000, persisted.RootElement.GetProperty("groupFileReviewMaxInputTokens").GetInt32());

        using var disable = await client.PatchAsJsonAsync($"/clients/{first.Id}", new { groupFileReviews = false });
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        using var loaded = JsonDocument.Parse(await client.GetStringAsync($"/clients/{first.Id}"));
        Assert.False(loaded.RootElement.GetProperty("groupFileReviews").GetBoolean());
        Assert.Equal(12_000, loaded.RootElement.GetProperty("groupFileReviewMaxInputTokens").GetInt32());

        using var isolated = JsonDocument.Parse(await client.GetStringAsync($"/clients/{second.Id}"));
        Assert.False(isolated.RootElement.GetProperty("groupFileReviews").GetBoolean());
        Assert.Equal(80_000, isolated.RootElement.GetProperty("groupFileReviewMaxInputTokens").GetInt32());
    }

    [Theory]
    [InlineData(999, HttpStatusCode.BadRequest)]
    [InlineData(1_000, HttpStatusCode.OK)]
    [InlineData(100_000, HttpStatusCode.OK)]
    [InlineData(100_001, HttpStatusCode.BadRequest)]
    public async Task FileReviewGroupingTokenLimit_ValidatesInclusiveBounds(int tokenLimit, HttpStatusCode expectedStatus)
    {
        var created = await this.AddClientAsync("Grouped review limit");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        using var response = await client.PatchAsJsonAsync(
            $"/clients/{created.Id}",
            new { groupFileReviewMaxInputTokens = tokenLimit });

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    private async Task<ClientRecord> AddClientAsync(string displayName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var owner = await db.Clients.AsNoTracking().SingleAsync(record => record.Id == factory.ClientId);
        var record = new ClientRecord
            { Id = Guid.NewGuid(), TenantId = owner.TenantId, DisplayName = displayName, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        db.Clients.Add(record);
        await db.SaveChangesAsync();
        return record;
    }

    private static Dictionary<string, string> ReadDestinations(JsonElement client)
    {
        return client.GetProperty("findingTypeDestinations")
            .EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!);
    }

    private static List<string> ReadWithheldTypes(JsonElement client)
    {
        return client.GetProperty("withheldFindingTypes").EnumerateArray().Select(type => type.GetString()!).ToList();
    }

    [Theory]
    [InlineData("{\"findingBadgeStyle\":99}")]
    [InlineData("{\"findingBadgeStyle\":\"unsupported\"}")]
    public async Task UndefinedFindingBadgeStyleIsRejected(string json)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PatchAsync($"/clients/{factory.ClientId}", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }


    [Fact]
    public async Task DeleteAdoCredentials_LegacyEndpoint_Returns404()
    {
        var clientId = factory.ClientId;
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/clients/{clientId}/ado-credentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // While the work of the client may still run, the deletion answers 409 with the seconds to wait, in the body and in
    // the Retry-After header.
    [Fact]
    public async Task DeleteClient_WhileItsWorkMayStillRun_Returns409WithTheWait()
    {
        var clientId = await this.SeedBudgetTestClientAsync("delete-waits");
        factory.DataLifecycle.DeleteClientAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(new ClientDeletionAnswer(null, new DeletionPending(TimeSpan.FromSeconds(42.2), new Dictionary<string, int> { ["reviews"] = 1 })));
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(43), response.Headers.RetryAfter?.Delta);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("client_work_running", body.GetProperty("error").GetString());
        Assert.Equal(43, body.GetProperty("retryAfterSeconds").GetInt32());
        Assert.Equal(1, body.GetProperty("running").GetProperty("reviews").GetInt32());
    }

    [Fact]
    public async Task DeleteClient_OnceItsWorkHasEnded_Returns204()
    {
        var clientId = await this.SeedBudgetTestClientAsync("delete-done");
        factory.DataLifecycle.DeleteClientAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(new ClientDeletionAnswer(new ClientDeletionResult(clientId, new Dictionary<string, int>()), null));
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task DeleteClient_ForAnUnknownClient_Returns404AndStopsNothing()
    {
        var clientId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await factory.DataLifecycle.DidNotReceive().DeleteClientAsync(clientId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PutAdoCredentials_LegacyEndpoint_Returns404()
    {
        var clientId = factory.ClientId;
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/clients/{clientId}/ado-credentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { tenantId = "t", clientId = "c", secret = "s" });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }


    [Fact]
    public async Task GetClient_ResponseDoesNotContainSecretOrLegacyAdoSignal()
    {
        var clientId = factory.ClientId;
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
        Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("hasAdoCredentials", out _));
    }


    [Fact]
    public async Task GetClients_ListResponseDoesNotContainSecret()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetClients_ListResponseIncludesTenantOwnershipMetadata()
    {
        var tenantId = Guid.NewGuid();
        var clientId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Add(
                new TenantRecord
                {
                    Id = tenantId,
                    Slug = "acme",
                    DisplayName = "Acme Corp",
                    IsActive = true,
                    LocalLoginEnabled = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = tenantId,
                    DisplayName = "Acme Review Team",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var matchingClient = body.RootElement.EnumerateArray()
            .Single(element => element.GetProperty("id").GetGuid() == clientId);

        Assert.Equal(tenantId, matchingClient.GetProperty("tenantId").GetGuid());
        Assert.Equal("acme", matchingClient.GetProperty("tenantSlug").GetString());
        Assert.Equal("Acme Corp", matchingClient.GetProperty("tenantDisplayName").GetString());
    }

    [Fact]
    public async Task GetClient_ResponseIncludesTenantOwnershipMetadata()
    {
        var tenantId = Guid.NewGuid();
        var clientId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Add(
                new TenantRecord
                {
                    Id = tenantId,
                    Slug = "globex",
                    DisplayName = "Globex Corp",
                    IsActive = true,
                    LocalLoginEnabled = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = tenantId,
                    DisplayName = "Globex Platform",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(tenantId, body.GetProperty("tenantId").GetGuid());
        Assert.Equal("globex", body.GetProperty("tenantSlug").GetString());
        Assert.Equal("Globex Corp", body.GetProperty("tenantDisplayName").GetString());
    }


    [Fact]
    public async Task GetClients_WithValidAdminKey_Returns200WithNoKeys()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"key\"", body, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task PatchClient_ToggleIsActive_Returns200()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "patch-me", "Patch Me Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Patch Me",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { isActive = false });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task GetReviewProfiles_ReturnsSelectableFileByFileProfiles()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/review-profiles");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var profiles = body.GetProperty("profiles").EnumerateArray().ToList();

        Assert.Equal(3, profiles.Count);
        Assert.Contains(profiles, profile => profile.GetProperty("profileId").GetString() == ReviewPipelineProfileCatalog.FileByFileCalmProfileId);
        Assert.Contains(
            profiles,
            profile => profile.GetProperty("profileId").GetString() == ReviewPipelineProfileCatalog.FileByFileBalancedProfileId &&
                       profile.GetProperty("isDefault").GetBoolean());
        Assert.Contains(profiles, profile => profile.GetProperty("profileId").GetString() == ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId);
    }

    [Fact]
    public async Task GetClientReviewProfile_WhenUnset_ReturnsSystemDefaultBalanced()
    {
        var clientId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = factory.TenantId,
                    DisplayName = "Review Profile Default Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/clients/{clientId}/review-profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ReviewPipelineProfileCatalog.FileByFileBalancedProfileId, body.GetProperty("defaultReviewPipelineProfileId").GetString());
        Assert.Equal("systemDefault", body.GetProperty("source").GetString());
    }

    [Fact]
    public async Task PutClientReviewProfile_WithValidProfile_PersistsAndSubsequentGetReflectsValue()
    {
        var clientId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = factory.TenantId,
                    DisplayName = "Review Profile Persist Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var putRequest = new HttpRequestMessage(HttpMethod.Put, $"/admin/clients/{clientId}/review-profile");
        putRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        putRequest.Content = JsonContent.Create(new { defaultReviewPipelineProfileId = ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId });

        var putResponse = await client.SendAsync(putRequest);

        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var putBody = JsonDocument.Parse(await putResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId, putBody.GetProperty("defaultReviewPipelineProfileId").GetString());
        Assert.Equal("clientDefault", putBody.GetProperty("source").GetString());

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/clients/{clientId}/review-profile");
        getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        var getResponse = await client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var getBody = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId, getBody.GetProperty("defaultReviewPipelineProfileId").GetString());
        Assert.Equal("clientDefault", getBody.GetProperty("source").GetString());
    }

    [Fact]
    public async Task PutClientReviewProfile_WithUnknownProfile_ReturnsBadRequest()
    {
        var clientId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = factory.TenantId,
                    DisplayName = "Review Profile Invalid Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/admin/clients/{clientId}/review-profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { defaultReviewPipelineProfileId = "not-a-profile" });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PutClientReviewProfile_WithNull_ClearsToSystemDefault()
    {
        var clientId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = factory.TenantId,
                    DisplayName = "Review Profile Clear Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    DefaultReviewPipelineProfileId = ReviewPipelineProfileCatalog.FileByFileCalmProfileId,
                    DefaultReviewPipelineProfileUpdatedAtUtc = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/admin/clients/{clientId}/review-profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { defaultReviewPipelineProfileId = (string?)null });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ReviewPipelineProfileCatalog.FileByFileBalancedProfileId, body.GetProperty("defaultReviewPipelineProfileId").GetString());
        Assert.Equal("systemDefault", body.GetProperty("source").GetString());
    }

    [Fact]
    public async Task PostClients_DuplicateDisplayName_Returns201()
    {
        // Seed the DB with a client first
        var existingClientId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.Tenants.Add(
            new TenantRecord
            {
                Id = tenantId,
                Slug = $"tenant-{tenantId:N}",
                DisplayName = "Existing Tenant",
                IsActive = true,
                LocalLoginEnabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        db.Clients.Add(
            new ClientRecord
            {
                Id = existingClientId,
                TenantId = tenantId,
                DisplayName = "Existing",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { displayName = "Existing", tenantId });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.NotEqual(existingClientId.ToString(), body.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task PostClients_WithoutAdminKey_Returns401()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
        request.Content = JsonContent.Create(new { displayName = "Unauthorized", tenantId = Guid.NewGuid() });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostClients_WithoutTenantId_Returns400()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { displayName = "Tenantless Client" });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }


    [Fact]
    public async Task PostClients_WithValidAdminKey_Returns201()
    {
        var tenantId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Add(
                new TenantRecord
                {
                    Id = tenantId,
                    Slug = $"tenant-{tenantId:N}",
                    DisplayName = "Test Tenant",
                    IsActive = true,
                    LocalLoginEnabled = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { displayName = "Test Client", tenantId });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var createdClientId = body.RootElement.GetProperty("id").GetGuid();
        Assert.True(body.RootElement.TryGetProperty("id", out _));
        Assert.False(body.RootElement.TryGetProperty("key", out _), "Raw key must never be returned.");
        Assert.Equal("Test Client", body.RootElement.GetProperty("displayName").GetString());
        Assert.True(body.RootElement.GetProperty("isActive").GetBoolean());

        using var verificationScope = factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var createdClient = await verificationDb.Clients.SingleAsync(record => record.Id == createdClientId);
        Assert.Equal(tenantId, createdClient.TenantId);
    }

    // A creation refused against the licensed client ceiling reaches the caller as a conflict carrying the
    // refusal, so an operator reads the licensed number and the number the installation holds.
    [Fact]
    public async Task PostClients_AtTheLicensedClientCeiling_Returns409WithTheRefusal()
    {
        var tenantId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Add(CreateTenantRecord(tenantId, $"ceiling-{tenantId:N}", "Ceiling Tenant"));
            await db.SaveChangesAsync();
        }

        factory.RefusedClientQuota = (Ceiling: 5, Held: 5);
        try
        {
            var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
            request.Content = JsonContent.Create(new { displayName = "Over The Ceiling", tenantId });

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(
                "The license in force allows 5 clients and 5 exist. "
                + "Creating another requires removing a client, or a license that allows more.",
                body.GetProperty("error").GetString());

            using var verificationScope = factory.Services.CreateScope();
            var verificationDb = verificationScope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            Assert.False(await verificationDb.Clients.AnyAsync(record => record.TenantId == tenantId));
        }
        finally
        {
            factory.RefusedClientQuota = null;
        }
    }

    // T036 — PATCH /clients/{id} customSystemMessage (admin)

    [Fact]
    public async Task PatchClient_CustomSystemMessage_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "csm-test", "CSM Test Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "CSM Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { customSystemMessage = "Focus on security." });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Focus on security.", body.RootElement.GetProperty("customSystemMessage").GetString());
    }

    [Fact]
    public async Task PatchClient_CustomSystemMessageTooLong_Returns400()
    {
        var clientId = factory.ClientId;
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { customSystemMessage = new string('x', 20_001) });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchClient_NullCustomSystemMessage_LeavesExistingValueUnchanged()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "csm-null-test", "CSM Null Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "CSM Null Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            CustomSystemMessage = "Original message.",
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { isActive = true }); // no customSystemMessage field

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Original message.", body.RootElement.GetProperty("customSystemMessage").GetString());
    }

    [Fact]
    public async Task PatchClient_EmptyCustomSystemMessage_ClearsValue()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "csm-clear-test", "CSM Clear Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "CSM Clear Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            CustomSystemMessage = "Will be cleared.",
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { customSystemMessage = "" });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            body.RootElement.GetProperty("customSystemMessage").ValueKind == JsonValueKind.Null,
            "customSystemMessage should be null after clearing with empty string");
    }

    [Fact]
    public async Task PatchClient_ScmCommentPostingEnabled_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "scm-comments-test", "SCM Comments Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "SCM Comments Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            ScmCommentPostingEnabled = true,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { scmCommentPostingEnabled = false });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("scmCommentPostingEnabled").GetBoolean());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.False(updated.ScmCommentPostingEnabled);
    }

    [Fact]
    public async Task PatchClient_OmittedScmCommentPostingEnabled_LeavesExistingValueUnchanged()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "scm-comments-omit", "SCM Comments Omit Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "SCM Comments Omit",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            ScmCommentPostingEnabled = false,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { displayName = "Renamed Client" });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("scmCommentPostingEnabled").GetBoolean());
    }

    // An administrator tool or script written against an earlier version may still send a removed setting. The request
    // is refused with 400, the response states why the setting was removed, and nothing in the request is applied.
    [Theory]
    [InlineData("enableEvidenceBackedVerification", "evidence verification now runs for every finding")]
    [InlineData("enableLanguageRobustScreening", "language-robust comment screening no longer exists")]
    public async Task PatchClient_WithARemovedSetting_IsRefusedWithAnExplanation(string removedSetting, string explanation)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, $"removed-{removedSetting}".ToLowerInvariant(), "Removed Setting Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Removed Setting Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            EnableMultiPassUnion = false,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = new StringContent(
            $"{{\"{removedSetting}\":true,\"enableMultiPassUnion\":true}}",
            System.Text.Encoding.UTF8,
            "application/json");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(explanation, body, StringComparison.Ordinal);
        db.ChangeTracker.Clear();
        var unchanged = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.False(unchanged.EnableMultiPassUnion);
    }

    [Fact]
    public async Task PatchClient_EnableMultiPassUnion_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "multipass-test", "MultiPass Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "MultiPass Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            EnableMultiPassUnion = false,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { enableMultiPassUnion = true });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("enableMultiPassUnion").GetBoolean());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.True(updated.EnableMultiPassUnion);
    }

    [Fact]
    public async Task PatchClient_ReviewEveryIncrementEnabled_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "every-increment-test", "Every Increment Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Every Increment Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            ReviewEveryIncrementEnabled = false,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { reviewEveryIncrementEnabled = true });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("reviewEveryIncrementEnabled").GetBoolean());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.True(updated.ReviewEveryIncrementEnabled);
    }

    [Fact]
    public async Task PatchClient_WithholdOutOfScopeFindings_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "withhold-scope-test", "Withhold Scope Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Withhold Scope Test",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            WithholdOutOfScopeFindings = false,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { withholdOutOfScopeFindings = true });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("withholdOutOfScopeFindings").GetBoolean());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.True(updated.WithholdOutOfScopeFindings);
    }

    [Fact]
    public async Task PatchClient_BudgetConfig_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "budget-set", "Budget Set Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Budget Set",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                budgetConfig = new
                {
                    monthlySoftCapUsd = 80m,
                    monthlyHardCapUsd = 100m,
                    pullRequestSoftCapUsd = 8m,
                    pullRequestHardCapUsd = 10m,
                    incrementHardCapUsd = 5m,
                },
            });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var budget = body.RootElement.GetProperty("budgetConfig");
        Assert.Equal(80m, budget.GetProperty("monthlySoftCapUsd").GetDecimal());
        Assert.Equal(100m, budget.GetProperty("monthlyHardCapUsd").GetDecimal());
        Assert.Equal(10m, budget.GetProperty("pullRequestHardCapUsd").GetDecimal());
        Assert.Equal(5m, budget.GetProperty("incrementHardCapUsd").GetDecimal());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Equal(80m, updated.MonthlyBudgetSoftCapUsd);
        Assert.Equal(100m, updated.MonthlyBudgetHardCapUsd);
        Assert.Equal(5m, updated.IncrementBudgetHardCapUsd);
    }

    public static IEnumerable<object[]> AdmissionIntegerBoundaries()
    {
        foreach (var field in new[] { "maxChangedFiles", "maxChangedLines", "maxDiffBytes", "maxReviewsPerPullRequestPerHour", "maxRepositoryMegabytes" })
        {
            foreach (var value in new[] { "0", "-1", "1.5", "2147483648", "null", "2147483647" })
            {
                yield return [field, value, value is "null" or "2147483647"];
            }
        }
    }

    [Theory]
    [MemberData(nameof(AdmissionIntegerBoundaries))]
    public async Task PatchClient_AdmissionBounds_EnforceHttpIntegerContract(string field, string value, bool accepted)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(), TenantId = factory.TenantId, DisplayName = "Integer boundary",
            IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = new StringContent("{\"admissionPolicy\":{\"" + field + "\":" + value + "}}", System.Text.Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        if (accepted)
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var bound = body.RootElement.GetProperty("admissionPolicy").GetProperty(field);
            if (value == "null")
            {
                Assert.Equal(JsonValueKind.Null, bound.ValueKind);
            }
            else
            {
                Assert.Equal(int.MaxValue, bound.GetInt32());
            }
        }
    }

    [Fact]
    public async Task PatchClient_AdmissionPolicy_PersistedAndReturned()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "admission-set", "Admission Set Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Admission Set",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                admissionPolicy = new
                {
                    maxChangedFiles = 150,
                    maxChangedLines = 20_000,
                    maxDiffBytes = 4_000_000,
                    maxReviewsPerPullRequestPerHour = 4,
                    maxRepositoryMegabytes = 2_048,
                },
            });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var policy = body.RootElement.GetProperty("admissionPolicy");
        // Every bound the request set is asserted on the response as well as in the database, so a mapping or
        // serializer that drops one is caught where the caller would see it.
        Assert.Equal(150, policy.GetProperty("maxChangedFiles").GetInt32());
        Assert.Equal(20_000, policy.GetProperty("maxChangedLines").GetInt32());
        Assert.Equal(4_000_000, policy.GetProperty("maxDiffBytes").GetInt32());
        Assert.Equal(4, policy.GetProperty("maxReviewsPerPullRequestPerHour").GetInt32());
        Assert.Equal(2_048, policy.GetProperty("maxRepositoryMegabytes").GetInt32());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Equal(150, updated.AdmissionMaxChangedFiles);
        Assert.Equal(20_000, updated.AdmissionMaxChangedLines);
        Assert.Equal(4_000_000, updated.AdmissionMaxDiffBytes);
        Assert.Equal(4, updated.AdmissionMaxReviewsPerPullRequestPerHour);
        Assert.Equal(2_048, updated.AdmissionMaxRepositoryMegabytes);
    }

    [Fact]
    public async Task PatchClient_AdmissionPolicyWithOmittedBound_ClearsThatBound()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "admission-clear", "Admission Clear Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Admission Clear",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            AdmissionMaxChangedFiles = 150,
            AdmissionMaxRepositoryMegabytes = 2_048,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { admissionPolicy = new { maxChangedFiles = 200 } });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Equal(200, updated.AdmissionMaxChangedFiles);
        Assert.Null(updated.AdmissionMaxRepositoryMegabytes);
    }

    [Fact]
    public async Task PatchClient_AdmissionPolicy_FromAUserWithoutClientAccess_Returns403()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "admission-403", "Admission Forbidden Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Admission Forbidden",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateUserToken());
        request.Content = JsonContent.Create(new { admissionPolicy = new { maxChangedFiles = 150 } });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        // The refusal has to come before the patch, so nothing of the request reached the record.
        db.ChangeTracker.Clear();
        var untouched = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Null(untouched.AdmissionMaxChangedFiles);
    }

    [Fact]
    public async Task PatchClient_BudgetConfigWithOmittedCap_ClearsThatCap()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "budget-clear", "Budget Clear Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Budget Clear",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            MonthlyBudgetSoftCapUsd = 80m,
            MonthlyBudgetHardCapUsd = 100m,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        // The budget config is applied as a group: omitting the soft cap clears it while keeping the hard cap set.
        request.Content = JsonContent.Create(new { budgetConfig = new { monthlyHardCapUsd = 100m } });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Null(updated.MonthlyBudgetSoftCapUsd);
        Assert.Equal(100m, updated.MonthlyBudgetHardCapUsd);
    }

    [Fact]
    public async Task PatchClient_BudgetConfig_WhenBudgetingIsNotAvailable_IsRefusedAndPersistsNothing()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "budget-unlicensed", "Budget Unlicensed Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Budget Unlicensed",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        factory.BudgetingAvailable = false;
        try
        {
            var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
            request.Content = JsonContent.Create(new { budgetConfig = new { monthlyHardCapUsd = 100m } });

            var response = await client.SendAsync(request);

            // Setting caps stays licensed even though enforcing the caps already configured does not.
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("premium_feature_unavailable", body.GetProperty("error").GetString());
            Assert.Equal(PremiumCapabilityKey.Budgeting, body.GetProperty("feature").GetString());

            db.ChangeTracker.Clear();
            var unchanged = await db.Clients.SingleAsync(c => c.Id == record.Id);
            Assert.Null(unchanged.MonthlyBudgetHardCapUsd);
        }
        finally
        {
            factory.BudgetingAvailable = true;
        }
    }

    [Fact]
    public async Task PatchClient_OmittedBudgetConfig_LeavesExistingCapsUnchanged()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, "budget-omit", "Budget Omit Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = "Budget Omit",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            MonthlyBudgetHardCapUsd = 100m,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{record.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { displayName = "Renamed Client" });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(100m, body.RootElement.GetProperty("budgetConfig").GetProperty("monthlyHardCapUsd").GetDecimal());

        db.ChangeTracker.Clear();
        var updated = await db.Clients.SingleAsync(c => c.Id == record.Id);
        Assert.Equal(100m, updated.MonthlyBudgetHardCapUsd);
    }

    [Fact]
    public async Task PatchClient_BudgetSoftCapExceedsHardCap_Returns400()
    {
        var clientId = await this.SeedBudgetTestClientAsync("budget-soft-gt-hard");

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { budgetConfig = new { monthlySoftCapUsd = 120m, monthlyHardCapUsd = 100m } });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchClient_NegativeBudgetCap_Returns400()
    {
        var clientId = await this.SeedBudgetTestClientAsync("budget-negative");

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(new { budgetConfig = new { incrementHardCapUsd = -1m } });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<Guid> SeedBudgetTestClientAsync(string slug)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(CreateTenantRecord(tenantId, slug, $"{slug} Tenant"));
        var record = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = slug,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Clients.Add(record);
        await db.SaveChangesAsync();
        return record.Id;
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithChatModelOnClientConnection_Returns200()
    {
        var seeded = await this.SeedClientWithConnectionAsync("review-pass-valid");

        var response = await this.PatchReviewPassesAsync(seeded.ClientId, seeded.ChatModelId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var passes = body.RootElement.GetProperty("reviewPasses").EnumerateArray().ToList();
        Assert.Single(passes);
        Assert.Equal(seeded.ChatModelId, passes[0].GetProperty("configuredModelId").GetGuid());
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithUnknownModel_Returns400()
    {
        var seeded = await this.SeedClientWithConnectionAsync("review-pass-unknown");

        var response = await this.PatchReviewPassesAsync(seeded.ClientId, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithEmbeddingOnlyModel_Returns400()
    {
        var seeded = await this.SeedClientWithConnectionAsync("review-pass-embedding");

        var response = await this.PatchReviewPassesAsync(seeded.ClientId, seeded.EmbeddingModelId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithOtherClientsModel_Returns400()
    {
        var target = await this.SeedClientWithConnectionAsync("review-pass-owner");
        var other = await this.SeedClientWithConnectionAsync("review-pass-foreign");

        // The other client's chat model is chat-capable but does not belong to the target client's connections.
        var response = await this.PatchReviewPassesAsync(target.ClientId, other.ChatModelId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithConfiguredLogicalModel_Returns200()
    {
        var seeded = await this.SeedClientWithConnectionAsync("review-pass-logical-ok");
        await this.SeedClientLogicalModelAsync(seeded.ClientId, "deep-review", seeded.ChatModelId);

        var response = await this.PatchReviewPassesWithLogicalModelAsync(seeded.ClientId, "deep-review");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var passes = body.RootElement.GetProperty("reviewPasses").EnumerateArray().ToList();
        Assert.Single(passes);
        Assert.Equal("deep-review", passes[0].GetProperty("logicalModelName").GetString());
    }

    [Fact]
    public async Task PatchClient_ReviewPassWithUnknownLogicalModel_Returns400()
    {
        var seeded = await this.SeedClientWithConnectionAsync("review-pass-logical-unknown");

        // No logical model of this name is configured for the client, so ValidateReviewPassModelsAsync must reject it.
        var response = await this.PatchReviewPassesWithLogicalModelAsync(seeded.ClientId, "does-not-exist");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // A level is checked where it is saved: a review pass, like a logical model and a purpose assignment, takes only a
    // level that its model lists.
    [Theory]
    [InlineData("high", HttpStatusCode.OK)]
    [InlineData("max", HttpStatusCode.BadRequest)]
    public async Task PatchClient_ReviewPassLevel_IsCheckedAgainstTheLevelsOfItsModel(string level, HttpStatusCode expected)
    {
        var seeded = await this.SeedClientWithConnectionAsync($"review-pass-level-{level}");
        var connectionId = await this.SetChatModelLevelsAsync(seeded.ChatModelId, ["low", "high"]);
        await this.SeedClientLogicalModelAsync(seeded.ClientId, "deep-review", seeded.ChatModelId, connectionId);

        var namedPass = await this.PatchReviewPassesWithLogicalModelAsync(seeded.ClientId, "deep-review", level);
        var legacyPass = await this.PatchReviewPassesAsync(seeded.ClientId, seeded.ChatModelId, level);

        Assert.Equal(expected, namedPass.StatusCode);
        Assert.Equal(expected, legacyPass.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
        {
            Assert.Contains("does not accept the reasoning level 'max'", await namedPass.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    private async Task<HttpResponseMessage> PatchReviewPassesAsync(Guid clientId, Guid configuredModelId, string? reasoningLevel = null)
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                reviewPasses = new[] { new { ordinal = 0, configuredModelId, reasoningLevel } },
            });
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PatchReviewPassesWithLogicalModelAsync(Guid clientId, string logicalModelName, string? reasoningLevel = null)
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/clients/{clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                reviewPasses = new[] { new { ordinal = 0, logicalModelName, reasoningLevel } },
            });
        return await client.SendAsync(request);
    }

    // Gives the seeded chat model a list of levels and returns its connection, which a logical model points at.
    private async Task<Guid> SetChatModelLevelsAsync(Guid chatModelId, string[] levels)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var model = await db.AiConfiguredModels.SingleAsync(candidate => candidate.Id == chatModelId);
        model.ReasoningLevels = levels;
        model.ReasoningLevelsSource = "Operator";
        await db.SaveChangesAsync();
        return model.ConnectionProfileId;
    }

    private async Task SeedClientLogicalModelAsync(Guid clientId, string name, Guid configuredModelId, Guid? connectionId = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.LogicalModelOverrides.Add(
            new LogicalModelOverrideRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Name = name,
                Capability = AiOperationKind.Chat,
                ConnectionId = connectionId ?? Guid.NewGuid(),
                ConfiguredModelId = configuredModelId,
                ReasoningLevel = null,
                ProtocolMode = ProviderDeclaredProtocolModes.Auto,
                CreatedAt = now,
                UpdatedAt = now,
            });
        await db.SaveChangesAsync();
    }

    private async Task<(Guid ClientId, Guid ChatModelId, Guid EmbeddingModelId)> SeedClientWithConnectionAsync(string slug)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var tenantId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var chatModelId = Guid.NewGuid();
        var embeddingModelId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Tenants.Add(CreateTenantRecord(tenantId, slug, $"{slug} Tenant"));
        db.Clients.Add(
            new ClientRecord
            {
                Id = clientId,
                TenantId = tenantId,
                DisplayName = $"{slug} Client",
                IsActive = true,
                EnableMultiPassUnion = true,
                CreatedAt = now,
            });
        db.AiConnectionProfiles.Add(
            new AiConnectionProfileRecord
            {
                Id = profileId,
                ClientId = clientId,
                DisplayName = "Connection",
                ProviderKind = "AzureOpenAi",
                BaseUrl = "https://x.openai.azure.com/",
                AuthMode = "AzureIdentity",
                DiscoveryMode = AiDiscoveryMode.ManualOnly.ToString(),
                DefaultHeaders = [],
                DefaultQueryParams = [],
                IsActive = false,
                CreatedAt = now,
                UpdatedAt = now,
                PurposeBindings = [],
                ConfiguredModels =
                [
                    new AiConfiguredModelRecord
                    {
                        Id = chatModelId,
                        ConnectionProfileId = profileId,
                        RemoteModelId = "gpt-4o",
                        DisplayName = "gpt-4o",
                        OperationKinds = [AiOperationKind.Chat.ToString()],
                        SupportedProtocolModes = [ProviderDeclaredProtocolModes.Auto.ToString()],
                        SupportsStructuredOutput = true,
                        SupportsToolUse = true,
                        Source = AiConfiguredModelSource.Manual.ToString(),
                    },
                    new AiConfiguredModelRecord
                    {
                        Id = embeddingModelId,
                        ConnectionProfileId = profileId,
                        RemoteModelId = "text-embedding-3-large",
                        DisplayName = "text-embedding-3-large",
                        OperationKinds = [AiOperationKind.Embedding.ToString()],
                        SupportedProtocolModes = [ProviderDeclaredProtocolModes.Auto.ToString(), ProviderDeclaredProtocolModes.Embeddings.ToString()],
                        TokenizerName = "cl100k_base",
                        MaxInputTokens = 8192,
                        EmbeddingDimensions = 3072,
                        Source = AiConfiguredModelSource.Manual.ToString(),
                    },
                ],
            });
        await db.SaveChangesAsync();

        return (clientId, chatModelId, embeddingModelId);
    }

    private static TenantRecord CreateTenantRecord(Guid tenantId, string slug, string displayName)
    {
        return new TenantRecord
        {
            Id = tenantId,
            Slug = slug,
            DisplayName = displayName,
            IsActive = true,
            LocalLoginEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }


    public sealed class ClientsApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-clients-jwt-secret-32chars!";
        private readonly string _dbName = $"TestDb_Clients_{Guid.NewGuid()}";

        // Explicit root ensures all DbContext instances within this factory share the same in-memory store.
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        /// <summary>The UUID of the seeded client.</summary>
        public Guid ClientId { get; } = Guid.NewGuid();

        public Guid TenantId { get; } = Guid.NewGuid();

        /// <summary>Toggles whether the substituted licensing service reports the Budgeting capability as available.</summary>
        public bool BudgetingAvailable { get; set; } = true;

        /// <summary>
        ///     The ceiling and the held count the substituted stock-quota gate refuses a client creation against.
        ///     Null admits, as an installation with no client ceiling does.
        /// </summary>
        public (long Ceiling, long Held)? RefusedClientQuota { get; set; }

        /// <summary>
        ///     The tenant provider policy every read in this host answers with. Unrestricted unless a test states
        ///     one, because these tests are about the client surface rather than about the allow-list.
        /// </summary>
        internal TenantProviderPolicy ProviderPolicy { get; set; } = TenantProviderPolicy.Unrestricted;

        /// <summary>
        ///     Answers every outbound provider call this host makes and records what was sent, so no test reaches
        ///     a provider's real address and a test can assert the request a driver built.
        /// </summary>
        internal FakeProviderEndpoint ProviderWire { get; } = new();

        /// <summary>
        ///     The effective model catalog every client and tenant of this host reads. Empty unless a test states
        ///     entries; the factory is shared by the tests of a class, so a test that states entries clears them.
        /// </summary>
        internal List<MeisterDev.ProPR.Application.DTOs.AiModelCatalogEntryDto> CatalogEntries { get; } = [];

        /// <summary>
        ///     Answers the client deletion. The deletion itself runs against PostgreSQL and is tested there, and these tests
        ///     cover what the endpoint answers.
        /// </summary>
        public ITenantDataLifecycle DataLifecycle { get; } = Substitute.For<ITenantDataLifecycle>();

        public string GenerateAdminToken()
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", Guid.NewGuid().ToString()),
                    new Claim("global_role", "Admin"),
                ]),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                Issuer = "meisterpropr",
                Audience = "meisterpropr",
            };
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        /// <summary>A token for an authenticated user with no client assignment, for the authorization checks.</summary>
        public string GenerateUserToken(Guid? userId = null)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", (userId ?? Guid.NewGuid()).ToString()),
                    new Claim("global_role", "User"),
                ]),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                Issuer = "meisterpropr",
                Audience = "meisterpropr",
            };
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_ADMIN_KEY", ValidAdminKey);
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);
            // No DB_CONNECTION_STRING → InMemory mode for IJobRepository/IClientRegistry

            var dbName = this._dbName; // capture before lambda
            var dbRoot = this._dbRoot; // capture before lambda
            builder.ConfigureServices(services =>
            {
                // Register IJwtTokenService for JWT Bearer token validation
                services.AddSingleton<IJwtTokenService, JwtTokenService>();

                // The credential rules the host owns — an undeclared field refused, a required field left empty
                // refused, a credential of several fields kept across an update — need a family that declares
                // more than one field, and every shipped family reads a single key.
                services.AddSingleton<IAiProviderDriver, MultiFieldCredentialFamily>();

                // Replace external stubs
                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());

                // Provide an in-memory EF Core DB backing IClientAdminService.
                // The explicit InMemoryDatabaseRoot guarantees all context instances share the same store.
                services.AddDbContext<MeisterProPRDbContext>(opts =>
                    opts.UseInMemoryDatabase(dbName, dbRoot)
                        // ActivateAsync wraps writes in a transaction; the InMemory provider
                        // ignores transactions and otherwise throws TransactionIgnoredWarning.
                        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                services.AddScoped<IClientAdminService, ClientAdminService>();
                services.AddScoped<IClientConfigurationCopyService, ClientConfigurationCopyService>();
                var proCursorGateway = Substitute.For<IProCursorGateway>();
                proCursorGateway.IsConfigured.Returns(true);
                services.AddSingleton(proCursorGateway);
                services.AddSingleton(Substitute.For<IProCursorConfigurationNotifier>());

                // The licensing module is not composed here, so the stock-quota gate is substituted. It decides
                // from RefusedClientQuota, so a test can put a client ceiling in place for the duration.
                var quotaGate = Substitute.For<IStockQuotaGate>();
                quotaGate.AdmitOneAsync(Arg.Any<LicenseLimitKey>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(this.DecideStockQuota(call.Arg<LicenseLimitKey>())));
                services.AddScoped(_ => quotaGate);
                services
                    .AddScoped<MeisterDev.ProPR.Application.Interfaces.IClientTokenUsageRepository,
                        MeisterDev.ProPR.Infrastructure.Repositories.ClientTokenUsageRepository>();
                services.AddScoped<IClientAdoOrganizationScopeRepository, ClientAdoOrganizationScopeRepository>();
                // Both the repository and the scope guard enforce the tenant's provider policy and require it.
                // The real provider reads the tenant row through a context factory this host does not compose, so
                // the policy is stated here: these tests are about the client surface, not about the allow-list.
                var providerPolicies = Substitute.For<ITenantProviderPolicyProvider>();
                providerPolicies.GetForClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(_ => this.ProviderPolicy);
                providerPolicies.GetForTenantAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(_ => this.ProviderPolicy);
                services.AddSingleton(providerPolicies);

                // The catalog repository reads the catalog tables through a composition this host does not build,
                // so the catalog is stated here and read when a request reads it.
                var modelCatalog = Substitute.For<IModelCatalogRepository>();
                modelCatalog.GetEffectiveForClientAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(call => this.CatalogFor(call.ArgAt<string?>(1)));
                modelCatalog.GetEffectiveForTenantAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(call => this.CatalogFor(call.ArgAt<string?>(1)));
                services.AddSingleton(modelCatalog);
                services.AddScoped<IAiConnectionRepository, AiConnectionRepository>();
                services.AddScoped<IAiConnectionScopeGuard, AiConnectionScopeGuard>();
                services.AddScoped<ILogicalModelCapabilityValidator, LogicalModelCapabilityValidator>();
                services.AddScoped<ILogicalModelCatalogRepository, LogicalModelCatalogRepository>();

                // IUserRepository stub (GetClients now injects it for non-admin JWT users)
                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                userRepo.GetUserClientRolesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                services.AddSingleton(userRepo);

                services.AddSingleton(Substitute.For<IClientRegistry>());

                services.AddSingleton(Substitute.For<IJobRepository>());
                services.AddSingleton(this.DataLifecycle);

                // Substitute licensing so the Budgeting gate on the budget-config patch is controllable per
                // test. Every capability reports available by default, which these endpoints saw when
                // no licensing service was registered at all.
                var licensing = Substitute.For<ILicensingCapabilityService>();
                licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(new ValueTask<bool>(true));
                licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(CreateCapabilitySnapshot(call.Arg<string>(), true)));
                licensing.GetCapabilityAsync(PremiumCapabilityKey.Budgeting, Arg.Any<CancellationToken>())
                    .Returns(_ => Task.FromResult(CreateCapabilitySnapshot(PremiumCapabilityKey.Budgeting, this.BudgetingAvailable)));
                services.AddScoped(_ => licensing);

                // Every provider family builds its requests from one of these named clients, whether it is
                // compiled in or loaded from the add-in directory, so answering them here keeps the suite off
                // the internet and makes what a family sent assertable. A Vertex profile is the one that reaches
                // none of them while verifying: it mints a token through the auth library's own client, and
                // what a test can observe there is the refusal a credential the library will not read produces.
                services.AddHttpClient("AiProbe").ConfigurePrimaryHttpMessageHandler(this.ProviderWire.AsSharedPrimaryHandler);
                services.AddHttpClient("AiProviderAdmin").ConfigurePrimaryHttpMessageHandler(this.ProviderWire.AsSharedPrimaryHandler);
                services.AddHttpClient("AiProviderRuntime").ConfigurePrimaryHttpMessageHandler(this.ProviderWire.AsSharedPrimaryHandler);
            });
        }

        private IReadOnlyList<MeisterDev.ProPR.Application.DTOs.AiModelCatalogEntryDto> CatalogFor(string? providerId)
        {
            return this.CatalogEntries
                .Where(entry => providerId is null || entry.ProviderId == providerId)
                .ToList();
        }

        private StockQuotaAdmission DecideStockQuota(LicenseLimitKey key)
        {
            if (this.RefusedClientQuota is not { } quota)
            {
                return StockQuotaAdmission.Admitted(LicenseLimitResolution.Unlimited(key, LicenseLimitSource.Community, LicenseStage.None));
            }

            return StockQuotaAdmission.Refused(
                LicenseLimitResolution.Of(key, quota.Ceiling, LicenseLimitSource.License, LicenseStage.Active),
                quota.Held);
        }

        private static CapabilitySnapshot CreateCapabilitySnapshot(string key, bool isAvailable) =>
            new(
                key,
                key,
                RequiresCommercial: true,
                OverrideState: PremiumCapabilityOverrideState.Default,
                IsAvailable: isAvailable,
                Message: isAvailable ? null : "A commercial license is required.",
                Reason: isAvailable ? null : PremiumCapabilityUnavailableReason.NoLicense);

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);

            // Seed the client record so crawl-config endpoints work
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Add(CreateTenantRecord(this.TenantId, "factory-tenant", "Factory Tenant"));
            db.Clients.Add(
                new ClientRecord
                {
                    Id = this.ClientId,
                    TenantId = this.TenantId,
                    DisplayName = "Test Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            db.SaveChanges();

            return host;
        }
    }
}

public sealed class ClientsControllerLegacyAdoOrganizationScopeEndpointsTests(ClientsControllerTests.ClientsApiFactory factory)
    : IClassFixture<ClientsControllerTests.ClientsApiFactory>
{
    [Fact]
    public async Task GetAdoOrganizationScopes_LegacyEndpoint_Returns404()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/clients/{factory.ClientId}/ado-organization-scopes");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateAdminToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PostAdoOrganizationScope_LegacyEndpoint_Returns404()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/clients/{factory.ClientId}/ado-organization-scopes");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                organizationUrl = "https://dev.azure.com/new-org/",
                displayName = "New Org",
            });

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PatchAdoOrganizationScope_LegacyEndpoint_Returns404()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/clients/{factory.ClientId}/ado-organization-scopes/{Guid.NewGuid()}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateAdminToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Renamed Scope",
                isEnabled = false,
            });

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DeleteAdoOrganizationScope_LegacyEndpoint_Returns404()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/clients/{factory.ClientId}/ado-organization-scopes/{Guid.NewGuid()}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateAdminToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

public sealed class ClientsControllerJwtTests(ClientsControllerJwtTests.ClientsJwtApiFactory factory)
    : IClassFixture<ClientsControllerJwtTests.ClientsJwtApiFactory>
{
    // (c) User JWT with zero assignments — FAILING until T038
    [Fact]
    public async Task GetClients_UserJwtWithNoAssignments_Returns200WithEmptyList()
    {
        var http = factory.CreateClient();
        var token = factory.GenerateToken(factory.UnassignedUserId, AppUserRole.User);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Array, items.ValueKind);
        Assert.Equal(0, items.GetArrayLength());
    }

    // (d) No credentials → 401
    [Fact]
    public async Task GetClients_NoCredentials_Returns401()
    {
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/clients");

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>
    ///     T020 [US2]: A JWT-authenticated ClientUser (non-admin) must not be able to create clients.
    ///     Fails until T024 changes CreateClient from 401 → 403 for authenticated non-admin users.
    /// </summary>
    [Fact]
    public async Task ClientUser_CannotAccess_ClientManagement_Returns403()
    {
        var http = factory.CreateClient();
        var token = factory.GenerateToken(factory.TestUserId, AppUserRole.User);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/clients");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new { displayName = "Should Fail", tenantId = Guid.NewGuid() });

        var response = await http.SendAsync(request);

        // Authenticated users without admin role should get 403, not 401
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    public sealed class ClientsJwtApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test_jwt_secret_that_is_32_chars!";
        private const string ValidAdminKey = "admin-key-min-16-chars-ok";

        private readonly string _dbName = $"TestDb_ClientsJwt_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        /// <summary>ID of the admin user.</summary>
        public Guid AdminUserId { get; } = Guid.NewGuid();

        /// <summary>ID of the normal user who has 2 client assignments.</summary>
        public Guid TestUserId { get; } = Guid.NewGuid();

        /// <summary>ID of a normal user with no client assignments.</summary>
        public Guid UnassignedUserId { get; } = Guid.NewGuid();

        /// <summary>IDs of the 3 seeded clients.</summary>
        public Guid ClientAId { get; } = Guid.NewGuid();

        public Guid ClientBId { get; } = Guid.NewGuid();
        public Guid ClientCId { get; } = Guid.NewGuid();

        public string GenerateToken(Guid userId, AppUserRole role)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var token = new JwtSecurityToken(
                "meisterpropr",
                "meisterpropr",
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("global_role", role.ToString()),
                ],
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: creds);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_ADMIN_KEY", ValidAdminKey);
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var dbName = this._dbName;
            var dbRoot = this._dbRoot;

            builder.ConfigureServices(services =>
            {
                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());

                services.AddDbContext<MeisterProPRDbContext>(opts =>
                    opts.UseInMemoryDatabase(dbName, dbRoot)
                        // ActivateAsync wraps writes in a transaction; the InMemory provider
                        // ignores transactions and otherwise throws TransactionIgnoredWarning.
                        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                services.AddScoped<IClientAdminService, ClientAdminService>();
                // The licensing module is not composed here, so client creation admits through a gate with no ceiling.
                services.AddScoped<IStockQuotaGate, UnlimitedStockQuotaGate>();
                services
                    .AddScoped<MeisterDev.ProPR.Application.Interfaces.IClientTokenUsageRepository,
                        MeisterDev.ProPR.Infrastructure.Repositories.ClientTokenUsageRepository>();
                services.AddScoped<IClientAdoOrganizationScopeRepository, ClientAdoOrganizationScopeRepository>();

                // IJwtTokenService must be explicit for in-memory (non-DB) mode
                services.AddSingleton<IJwtTokenService, JwtTokenService>();

                // IUserRepository stub: two users with known assignments
                var testUserId = this.TestUserId;
                var unassignedUserId = this.UnassignedUserId;
                var clientAId = this.ClientAId;
                var clientBId = this.ClientBId;

                var testUser = new AppUser
                {
                    Id = testUserId,
                    Username = "testuser",
                    GlobalRole = AppUserRole.User,
                    IsActive = true,
                };
                testUser.ClientAssignments.Add(new UserClientRole { UserId = testUserId, ClientId = clientAId });
                testUser.ClientAssignments.Add(new UserClientRole { UserId = testUserId, ClientId = clientBId });

                var unassignedUser = new AppUser
                {
                    Id = unassignedUserId,
                    Username = "unassigned",
                    GlobalRole = AppUserRole.User,
                    IsActive = true,
                };

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(testUserId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(testUser));
                userRepo.GetByIdWithAssignmentsAsync(unassignedUserId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(unassignedUser));
                userRepo.GetByIdWithAssignmentsAsync(
                        Arg.Is<Guid>(id => id != testUserId && id != unassignedUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                userRepo.GetUserClientRolesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                services.AddSingleton(userRepo);

                services.AddSingleton(Substitute.For<IClientRegistry>());

                services.AddSingleton(Substitute.For<IJobRepository>());
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);

            // Seed 3 clients
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.AddRange(
                new ClientRecord
                {
                    Id = this.ClientAId, DisplayName = "Client A", IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
                },
                new ClientRecord
                {
                    Id = this.ClientBId, DisplayName = "Client B", IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
                },
                new ClientRecord
                {
                    Id = this.ClientCId, DisplayName = "Client C", IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
                });
            db.SaveChanges();

            return host;
        }
    }
}
