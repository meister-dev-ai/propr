// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Licensing.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.IdentityAndAccess;

public sealed class TenantPersistenceServiceTests
{
    private const string LoadedFamilyKey = "meisterdev/azureOpenAi";

    [Fact]
    public async Task TenantAdminService_CreateAndPatchAsync_PersistsTenantState()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db);

        var created = await sut.CreateAsync("acme", "Acme Corp");
        var patched = await sut.PatchAsync(created.Id, "Acme Updated", localLoginEnabled: false);
        var bySlug = await sut.GetBySlugAsync("acme");

        Assert.NotNull(patched);
        Assert.Equal("Acme Updated", patched!.DisplayName);
        Assert.False(patched.LocalLoginEnabled);
        Assert.Equal(created.Id, bySlug!.Id);
        Assert.Contains(db.TenantAuditEntries, entry => entry.EventType == "tenant.created");
        Assert.Contains(db.TenantAuditEntries, entry => entry.EventType == "tenant.policy.updated");
    }

    // The admin read is what an operator consults after a tenant starts refusing every provider, so it has to
    // report the entry that caused it and not quietly leave it out.
    [Fact]
    public async Task TenantAdminService_GetByIdAsync_ReportsAnAllowListEntryNoFamilyClaims()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, providerDrivers: Families());
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var tenant = await db.Tenants.FindAsync(created.Id);
        tenant!.AllowedAiProviderKinds = [LoadedFamilyKey, "Acme.Llm"];
        await db.SaveChangesAsync();

        var read = await sut.GetByIdAsync(created.Id);

        Assert.NotNull(read);
        Assert.Equal([LoadedFamilyKey], read!.AllowedAiProviderKinds);
        Assert.Equal(["Acme.Llm"], read.UnresolvedAiProviderKinds);
    }

    [Fact]
    public async Task TenantMembershipService_UpsertAndListAsync_ReturnsTenantMembershipDtoWithUserContext()
    {
        await using var db = CreateContext();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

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
        db.AppUsers.Add(
            new AppUserRecord
            {
                Id = userId,
                Username = "tenant.admin",
                Email = "tenant.admin@acme.test",
                NormalizedEmail = "TENANT.ADMIN@ACME.TEST",
                PasswordHash = null,
                GlobalRole = AppUserRole.User,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();

        var sut = new TenantMembershipService(db);

        var membership = await sut.UpsertAsync(tenantId, userId, TenantRole.TenantAdministrator);
        var memberships = await sut.ListAsync(tenantId);

        Assert.Equal(TenantRole.TenantAdministrator, membership.Role);
        Assert.Single(memberships);
        Assert.Equal("tenant.admin", memberships[0].Username);
        Assert.Equal("tenant.admin@acme.test", memberships[0].Email);
        Assert.Contains(db.TenantAuditEntries, entry => entry.EventType == "tenant.membership.assigned");
    }

    [Fact]
    public async Task TenantSsoProviderService_CreateAndListEnabledForTenantSlugAsync_ReturnsProvider()
    {
        await using var db = CreateContext();
        var tenantId = Guid.NewGuid();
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
        await db.SaveChangesAsync();

        var secretProtectionCodec = Substitute.For<ISecretProtectionCodec>();
        secretProtectionCodec.Protect(Arg.Any<string>(), Arg.Any<string>())
            .Returns(callInfo => $"protected::{callInfo.ArgAt<string>(0)}");
        var sut = new TenantSsoProviderService(db, secretProtectionCodec);

        var created = await sut.CreateAsync(
            tenantId,
            "Acme Entra",
            "entraId",
            "oidc",
            "https://login.microsoftonline.com/common/v2.0",
            "client-id",
            "client-secret",
            ["openid", "profile", "email"],
            ["acme.test"],
            true,
            true);
        var enabled = await sut.ListEnabledForTenantSlugAsync("acme");

        Assert.True(created.SecretConfigured);
        Assert.Single(enabled);
        Assert.Equal("Acme Entra", enabled[0].DisplayName);
    }

    [Fact]
    public async Task TenantAdminService_GetAllAsync_WithoutMultiTenancy_ReturnsOnlySystemTenant()
    {
        await using var db = CreateContext();
        await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: false));

        var tenants = await sut.GetAllAsync();

        Assert.Single(tenants);
        Assert.Equal(TenantCatalog.SystemTenantId, tenants[0].Id);
        Assert.False(tenants[0].IsEditable);
        Assert.False(tenants[0].LocalLoginEnabled);
    }

    [Fact]
    public async Task TenantAdminService_GetAllAsync_WithMultiTenancy_ReturnsEveryTenant()
    {
        await using var db = CreateContext();
        await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: true));

        var tenants = await sut.GetAllAsync();

        Assert.Equal(2, tenants.Count);
    }

    [Fact]
    public async Task TenantAdminService_GetByIdAsync_WithoutMultiTenancy_HidesANonSystemTenant()
    {
        await using var db = CreateContext();
        var tenantId = await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: false));

        Assert.Null(await sut.GetByIdAsync(tenantId));
        Assert.NotNull(await sut.GetByIdAsync(TenantCatalog.SystemTenantId));
    }

    // The slug lookup filters on the same terms as the lookup by id. It did not, so a tenant out of scope for the
    // installation was still reachable by name.
    [Fact]
    public async Task TenantAdminService_GetBySlugAsync_WithoutMultiTenancy_HidesANonSystemTenant()
    {
        await using var db = CreateContext();
        await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: false));

        Assert.Null(await sut.GetBySlugAsync("acme"));
        Assert.NotNull(await sut.GetBySlugAsync(TenantCatalog.SystemTenantSlug));
    }

    [Fact]
    public async Task TenantAdminService_GetBySlugAsync_WithMultiTenancy_ReturnsTheTenant()
    {
        await using var db = CreateContext();
        var tenantId = await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: true));

        var tenant = await sut.GetBySlugAsync("acme");

        Assert.Equal(tenantId, tenant?.Id);
    }

    [Fact]
    public async Task TenantAdminService_ExistsAsync_WithoutMultiTenancy_ReportsOnlyTheSystemTenant()
    {
        await using var db = CreateContext();
        var tenantId = await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: false));

        Assert.False(await sut.ExistsAsync(tenantId));
        Assert.True(await sut.ExistsAsync(TenantCatalog.SystemTenantId));
    }

    [Fact]
    public async Task TenantAdminService_CreateAsync_WithoutMultiTenancy_IsRefused()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, licensingCapabilityService: Licensing(multiTenancyAvailable: false));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.CreateAsync("acme", "Acme Corp"));

        Assert.Equal(
            "A commercial license is required to use more than the built-in System tenant, including in self-hosted deployments.",
            ex.Message);
        Assert.Empty(db.Tenants);
    }

    // No licensing service means no installation state to read, which a deployment without a database
    // configured looks like. Tenancy stays unrestricted there rather than collapsing to the System tenant.
    [Fact]
    public async Task TenantAdminService_WithoutTheLicensingModule_LeavesTenancyUnrestricted()
    {
        await using var db = CreateContext();
        var tenantId = await SeedSystemAndOneTenantAsync(db);
        var sut = new TenantAdminService(db);

        Assert.Equal(2, (await sut.GetAllAsync()).Count);
        Assert.NotNull(await sut.GetByIdAsync(tenantId));
        Assert.NotNull(await sut.GetBySlugAsync("acme"));
        Assert.True(await sut.ExistsAsync(tenantId));
    }

    // Creation follows the same posture as the reads: without the licensing module there is nothing to refuse on.
    [Fact]
    public async Task TenantAdminService_CreateAsync_WithoutTheLicensingModule_IsPermitted()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db);

        var created = await sut.CreateAsync("acme", "Acme Corp");

        Assert.Equal("acme", created.Slug);
        Assert.Single(db.Tenants);
    }

    [Fact]
    public async Task TenantAdminService_PatchAsync_SystemTenant_ThrowsInvalidOperationException()
    {
        await using var db = CreateContext();
        db.Tenants.Add(
            new TenantRecord
            {
                Id = TenantCatalog.SystemTenantId,
                Slug = TenantCatalog.SystemTenantSlug,
                DisplayName = TenantCatalog.SystemTenantDisplayName,
                IsActive = true,
                LocalLoginEnabled = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();

        var sut = new TenantAdminService(db);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PatchAsync(TenantCatalog.SystemTenantId, "Renamed System"));

        Assert.Equal("The internal System tenant cannot be modified.", ex.Message);
    }

    [Fact]
    public async Task TenantMembershipService_UpsertAsync_SystemTenant_ThrowsInvalidOperationException()
    {
        await using var db = CreateContext();
        var userId = Guid.NewGuid();

        db.Tenants.Add(
            new TenantRecord
            {
                Id = TenantCatalog.SystemTenantId,
                Slug = TenantCatalog.SystemTenantSlug,
                DisplayName = TenantCatalog.SystemTenantDisplayName,
                IsActive = true,
                LocalLoginEnabled = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        db.AppUsers.Add(
            new AppUserRecord
            {
                Id = userId,
                Username = "system.admin",
                Email = "system.admin@meister.test",
                NormalizedEmail = "SYSTEM.ADMIN@MEISTER.TEST",
                PasswordHash = null,
                GlobalRole = AppUserRole.User,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();

        var sut = new TenantMembershipService(db);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.UpsertAsync(TenantCatalog.SystemTenantId, userId, TenantRole.TenantAdministrator));

        Assert.Equal("The internal System tenant cannot be modified.", ex.Message);
    }

    /// <summary>
    ///     A licensing service that answers only for the multi-tenancy capability, which is the gate here. The
    ///     snapshot comes from the real catalog, so the refusal message is the one an installation would show.
    /// </summary>
    private static ILicensingCapabilityService Licensing(bool multiTenancyAvailable)
    {
        var definition = new StaticPremiumCapabilityCatalog().Get(PremiumCapabilityKey.MultiTenancy)
                         ?? throw new InvalidOperationException("The catalog has no multi-tenancy capability.");
        var snapshot = new CapabilitySnapshot(
            definition.Key,
            definition.DisplayName,
            definition.RequiresCommercial,
            PremiumCapabilityOverrideState.Default,
            multiTenancyAvailable,
            multiTenancyAvailable ? null : definition.CommercialRequiredMessage,
            multiTenancyAvailable ? null : PremiumCapabilityUnavailableReason.NoLicense);

        var licensingCapabilityService = Substitute.For<ILicensingCapabilityService>();
        licensingCapabilityService
            .IsEnabledAsync(PremiumCapabilityKey.MultiTenancy, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(multiTenancyAvailable));
        licensingCapabilityService
            .GetCapabilityAsync(PremiumCapabilityKey.MultiTenancy, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(snapshot));

        return licensingCapabilityService;
    }

    /// <summary>Seeds the System tenant plus one ordinary tenant, and returns the ordinary tenant's id.</summary>
    private static async Task<Guid> SeedSystemAndOneTenantAsync(MeisterProPRDbContext db)
    {
        var tenantId = Guid.NewGuid();
        db.Tenants.AddRange(
            new TenantRecord
            {
                Id = TenantCatalog.SystemTenantId,
                Slug = TenantCatalog.SystemTenantSlug,
                DisplayName = TenantCatalog.SystemTenantDisplayName,
                IsActive = true,
                LocalLoginEnabled = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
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
        await db.SaveChangesAsync();

        return tenantId;
    }

    // The update of the tenant and its audit entries are one save. When the audit entries cannot be written, the change
    // of the chat policy is not stored either, so the audit history never misses a stored change.
    [Fact]
    public async Task TenantAdminService_PatchAsync_DoesNotStoreAChatChangeWhoseAuditEntryFails()
    {
        var databaseName = $"TenantPersistenceServiceTests_{Guid.NewGuid()}";
        var failure = new FailingChatAuditSave();
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase(databaseName)
            .AddInterceptors(failure)
            .Options;
        await using var db = new MeisterProPRDbContext(options);
        var sut = new TenantAdminService(db);
        var created = await sut.CreateAsync("acme", "Acme Corp");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PatchAsync(created.Id, chatPolicy: ChatPolicy.Forbidden, chatRetentionDays: 7));

        await using var reader = CreateContext(databaseName);
        var stored = await reader.Tenants.AsNoTracking().SingleAsync(tenant => tenant.Id == created.Id);
        Assert.Equal(ChatPolicy.InstallationDefault, stored.ChatPolicy);
        Assert.Null(stored.ChatRetentionDays);
        Assert.DoesNotContain(
            await reader.TenantAuditEntries.AsNoTracking().Select(entry => entry.EventType).ToListAsync(),
            eventType => eventType is "tenant.chat_policy.updated" or "tenant.chat_retention.updated" or "tenant.policy.updated");
    }

    // A tenant name can hold 200 characters. The summary of the return to the installation value names no tenant, so it
    // stays within the 256 characters of the summary column; the entry belongs to the tenant already.
    [Fact]
    public async Task TenantAdminService_PatchAsync_TheRetentionResetSummaryOfALongTenantNameFitsTheColumn()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db);
        var created = await sut.CreateAsync("acme", new string('A', 200));
        await sut.PatchAsync(created.Id, chatRetentionDays: 14);

        await sut.PatchAsync(created.Id, chatRetentionDays: 0);

        var reset = db.TenantAuditEntries.Single(entry =>
            entry.EventType == "tenant.chat_retention.updated" && entry.Detail!.StartsWith("chatRetentionDays=(installation value)"));
        Assert.True(reset.Summary.Length <= 256, reset.Summary.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Returned the chat retention to the installation value.", reset.Summary);
    }

    // The validator limits neither the number nor the length of the allowed endpoint hosts. With a long list, the detail
    // of the policy entry states the count and the hosts that fit, within the 2048 characters of the detail column, so
    // the single save of the patch does not fail on the audit entry.
    [Fact]
    public async Task TenantAdminService_PatchAsync_ThePolicyDetailOfALongHostListFitsTheColumn()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db);
        var created = await sut.CreateAsync("acme", "Acme Corp");
        var hosts = Enumerable.Range(0, 300).Select(index => $"ai-endpoint-{index:D3}.example.test").ToList();

        await sut.PatchAsync(created.Id, allowedAiEndpointHosts: hosts);

        var detail = db.TenantAuditEntries.Single(entry => entry.EventType == "tenant.policy.updated").Detail!;
        Assert.True(detail.Length <= 2048, detail.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("allowedAiEndpointHosts=300: ai-endpoint-000.example.test,ai-endpoint-001.example.test,", detail, StringComparison.Ordinal);
        Assert.Matches(@"… \(\+\d+ more\); reasoningCapturePolicy=", detail);
        Assert.EndsWith("chatRetentionDays=(installation value)", detail, StringComparison.Ordinal);
    }

    // Saves as usual, but fails every save that writes the audit entry of a change of the chat policy.
    private sealed class FailingChatAuditSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var writesChatAudit = eventData.Context!.ChangeTracker.Entries<TenantAuditEntryRecord>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.EventType == "tenant.chat_policy.updated");
            return writesChatAudit
                ? throw new InvalidOperationException("The audit history cannot be written.")
                : ValueTask.FromResult(result);
        }
    }

    private static MeisterProPRDbContext CreateContext()
    {
        return CreateContext($"TenantPersistenceServiceTests_{Guid.NewGuid()}");
    }

    // A second context over the same store. A persistence assertion made through the context the service wrote
    // with can be answered from the change tracker, so it passes whether or not anything was saved.
    private static MeisterProPRDbContext CreateContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;

        return new MeisterProPRDbContext(options);
    }

    // Saving a provider policy keeps an entry this build cannot name. The field is typed as the closed family
    // enum, so a caller cannot send one back, and dropping what it could not express would lift the restriction
    // that entry carries — turning a save of something else into a silent removal.
    [Fact]
    public async Task TenantAdminService_PatchAsync_KeepsAnAllowListEntryNoFamilyClaims()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, providerDrivers: Families());
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var tenant = await db.Tenants.FindAsync(created.Id);
        tenant!.AllowedAiProviderKinds = [LoadedFamilyKey, "Acme.Llm"];
        await db.SaveChangesAsync();

        await sut.PatchAsync(created.Id, allowedAiProviderKinds: [LoadedFamilyKey]);

        var read = await sut.GetByIdAsync(created.Id);

        Assert.NotNull(read);
        Assert.Equal([LoadedFamilyKey], read!.AllowedAiProviderKinds);
        Assert.Equal(["Acme.Llm"], read.UnresolvedAiProviderKinds);
    }

    // Keeping such an entry across every save would leave a tenant whose only entry stopped resolving refusing
    // every provider with no way back, so removing one is its own input. It names the entry, and that keeps
    // the removal deliberate.
    [Fact]
    public async Task TenantAdminService_PatchAsync_RemovesTheAllowListEntryItIsGiven()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, providerDrivers: Families());
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var tenant = await db.Tenants.FindAsync(created.Id);
        tenant!.AllowedAiProviderKinds = ["Acme.Llm", "Acme.Other"];
        await db.SaveChangesAsync();

        await sut.PatchAsync(created.Id, removedUnresolvedAiProviderKinds: ["Acme.Llm"]);

        var read = await sut.GetByIdAsync(created.Id);

        Assert.NotNull(read);
        Assert.Equal(["Acme.Other"], read!.UnresolvedAiProviderKinds);
        Assert.Empty(read.AllowedAiProviderKinds!);
    }

    // Removing the last one lifts the restriction, which is how a tenant whose policy this build can no longer
    // read gets back to a usable state without being able to name the entry as a family.
    [Fact]
    public async Task TenantAdminService_PatchAsync_RemovingTheLastUnclaimedEntryLiftsTheRestriction()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, providerDrivers: Families());
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var tenant = await db.Tenants.FindAsync(created.Id);
        tenant!.AllowedAiProviderKinds = ["Acme.Llm"];
        await db.SaveChangesAsync();

        await sut.PatchAsync(created.Id, removedUnresolvedAiProviderKinds: ["Acme.Llm"]);

        // Read through the translation the enforcement path uses, because "no longer restricted" is the property
        // that matters and the stored columns are what it is decided from.
        var policy = TenantProviderPolicy.FromStored(
            tenant.AllowedAiProviderKinds,
            tenant.AllowedAiEndpointHosts,
            Families());

        Assert.False(policy.IsRestricted);
        Assert.True(policy.IsAllowed(LoadedFamilyKey));
    }

    // The families are not restated when an entry is removed, so they are carried rather than cleared: a removal
    // that also lifted the family restriction would be the silent side effect this input exists to avoid.
    [Fact]
    public async Task TenantAdminService_PatchAsync_RemovingAnEntryLeavesThePermittedFamiliesAlone()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db, providerDrivers: Families());
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var tenant = await db.Tenants.FindAsync(created.Id);
        tenant!.AllowedAiProviderKinds = [LoadedFamilyKey, "Acme.Llm"];
        await db.SaveChangesAsync();

        await sut.PatchAsync(created.Id, removedUnresolvedAiProviderKinds: ["Acme.Llm"]);

        var read = await sut.GetByIdAsync(created.Id);

        Assert.NotNull(read);
        Assert.Equal([LoadedFamilyKey], read!.AllowedAiProviderKinds);
        Assert.Empty(read.UnresolvedAiProviderKinds!);
    }

    // One loaded family, so an allow-list entry has something to resolve against and everything else is an
    // entry no family claims.
    private static IAiProviderDriverRegistry Families()
    {
        var declaration = new ProviderDeclaration
        {
            Key = LoadedFamilyKey,
            Label = "Loaded family",
            Version = "1.0",
            ContractVersion = ProviderContract.Version,
            AuthModes = [new ProviderDeclaredAuthMode(LoadedFamilyKey + ":ApiKey", [AiCredentialFieldSupport.ApiKey])],
            ProtocolModes = new ProviderDeclaredProtocolModes([ProviderDeclaredProtocolModes.Auto]),
            ConformanceInputs = new ProviderConformanceInputs(LoadedFamilyKey + ":ApiKey"),
        };

        var driver = Substitute.For<IAiProviderDriver>();
        driver.Declaration.Returns(declaration);
        driver.SupportedAuthModes.Returns(declaration.SupportedAuthModes);
        driver.SupportedProtocolModes.Returns(declaration.ProtocolModes.Supported);
        driver.CredentialFields.Returns(declaration.CredentialFields);

        return new AiProviderRegistry([driver]);
    }

    // The policy has three values and the middle one is the CLR default, so a patch that carries only it has to
    // still be written and audited: it is how a tenant hands the decision back to the installation switch.
    [Theory]
    [InlineData(ReasoningCapturePolicy.Enabled)]
    [InlineData(ReasoningCapturePolicy.Disabled)]
    [InlineData(ReasoningCapturePolicy.InstallationDefault)]
    public async Task TenantAdminService_PatchAsync_StoresTheReasoningCapturePolicyAndAuditsIt(ReasoningCapturePolicy requested)
    {
        var databaseName = $"TenantPersistenceServiceTests_{Guid.NewGuid()}";
        Guid tenantId;
        await using (var db = CreateContext(databaseName))
        {
            var sut = new TenantAdminService(db);
            var created = await sut.CreateAsync("acme", "Acme Corp");
            tenantId = created.Id;

            var patched = await sut.PatchAsync(created.Id, reasoningCapturePolicy: requested);

            Assert.NotNull(patched);
            Assert.Equal(requested, patched!.ReasoningCapturePolicy);
        }

        await using var reader = CreateContext(databaseName);
        Assert.Equal(requested, (await reader.Tenants.FindAsync(tenantId))!.ReasoningCapturePolicy);

        // The tenant the entry belongs to is part of the claim: an audit row written for another tenant would
        // otherwise satisfy it.
        Assert.Contains(
            reader.TenantAuditEntries,
            entry => entry.TenantId == tenantId
                     && entry.EventType == "tenant.policy.updated"
                     && entry.Detail!.Contains(requested.ToString(), StringComparison.Ordinal));
    }

    // Turning personal tokens off and on again writes two policy entries, and each has to state the value the tenant
    // holds afterwards, so the history of the setting can be read from the audit log.
    [Fact]
    public async Task TenantAdminService_PatchAsync_AuditsThePersonalTokenSetting()
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(db);
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var disabled = await sut.PatchAsync(created.Id, personalScmTokensEnabled: false);
        var disabledEntry = Assert.Single(db.TenantAuditEntries.Where(entry => entry.TenantId == created.Id && entry.EventType == "tenant.policy.updated"));
        var enabled = await sut.PatchAsync(created.Id, personalScmTokensEnabled: true);
        var enabledEntry = Assert.Single(
            db.TenantAuditEntries.Where(entry => entry.TenantId == created.Id && entry.EventType == "tenant.policy.updated" && entry.Id != disabledEntry.Id));

        Assert.False(disabled!.PersonalScmTokensEnabled);
        Assert.True(enabled!.PersonalScmTokensEnabled);
        Assert.Contains("personalScmTokensEnabled=False", disabledEntry.Detail, StringComparison.Ordinal);
        Assert.Contains("personalScmTokensEnabled=True", enabledEntry.Detail, StringComparison.Ordinal);
    }

    // A tenant that has never stated a policy leaves the decision to the installation switch, and a patch that
    // does not mention the policy must not change it.
    [Fact]
    public async Task TenantAdminService_PatchAsync_WithoutTheReasoningPolicy_LeavesItUnchanged()
    {
        var databaseName = $"TenantPersistenceServiceTests_{Guid.NewGuid()}";
        Guid tenantId;
        await using (var db = CreateContext(databaseName))
        {
            var sut = new TenantAdminService(db);
            var created = await sut.CreateAsync("acme", "Acme Corp");
            tenantId = created.Id;
            Assert.Equal(ReasoningCapturePolicy.InstallationDefault, created.ReasoningCapturePolicy);

            await sut.PatchAsync(created.Id, reasoningCapturePolicy: ReasoningCapturePolicy.Disabled);
            var patched = await sut.PatchAsync(created.Id, "Acme Updated");

            Assert.NotNull(patched);
            Assert.Equal(ReasoningCapturePolicy.Disabled, patched!.ReasoningCapturePolicy);
        }

        await using var reader = CreateContext(databaseName);
        Assert.Equal(
            ReasoningCapturePolicy.Disabled,
            (await reader.Tenants.FindAsync(tenantId))!.ReasoningCapturePolicy);
    }

    // The reported installation switch is the one the host is actually running with. A DTO that defaulted it
    // would tell an operator the installation captures reasoning when the switch says it does not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TenantAdminService_GetByIdAsync_ReportsTheInstallationSwitchAsConfigured(bool installationSwitch)
    {
        await using var db = CreateContext();
        var sut = new TenantAdminService(
            db,
            aiReviewOptions: Microsoft.Extensions.Options.Options.Create(new AiReviewOptions { CaptureReasoningInProtocol = installationSwitch }));
        var created = await sut.CreateAsync("acme", "Acme Corp");

        var read = await sut.GetByIdAsync(created.Id);

        Assert.NotNull(read);
        Assert.Equal(installationSwitch, read!.InstallationDefaultCapturesReasoning);
    }
}
