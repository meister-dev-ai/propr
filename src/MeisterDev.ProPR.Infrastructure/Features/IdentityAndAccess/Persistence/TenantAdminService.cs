// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence;

/// <summary>EF-backed tenant administration persistence service.</summary>
public sealed class TenantAdminService(
    MeisterProPRDbContext dbContext,
    IHttpContextAccessor? httpContextAccessor = null,
    ILicensingCapabilityService? licensingCapabilityService = null,
    IAiProviderDriverRegistry? providerDrivers = null,
    IOptions<AiReviewOptions>? aiReviewOptions = null,
    IOptions<ChatInstallationOptions>? chatOptions = null) : ITenantAdminService
{
    // The length of the detail column of the tenant audit history.
    private const int MaxAuditDetailLength = 2048;

    // A composition always supplies the registry. The fallback is for a caller that constructs this without one:
    // no family is loaded, so every stored allow-list entry reads as one nothing claims and the tenant permits
    // nothing, which is the fail-closed side of the same rule.
    private static readonly IAiProviderDriverRegistry NoFamilies = new AiProviderRegistry([]);

    private static readonly bool DefaultCapturesReasoning = new AiReviewOptions().CaptureReasoningInProtocol;

    private static readonly ChatInstallationOptions DefaultChatOptions = new();

    public async Task<IReadOnlyList<TenantDto>> GetAllAsync(CancellationToken ct = default)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);

        var tenants = await ApplyTenancyFilter(dbContext.Tenants.AsNoTracking(), multiTenancyAvailable)
            .OrderByDescending(tenant => tenant.CreatedAt)
            .ToListAsync(ct);

        return tenants.Select(this.ToDto).ToList().AsReadOnly();
    }

    public async Task<TenantDto?> GetByIdAsync(Guid tenantId, CancellationToken ct = default)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);
        if (!TenantCatalog.IsTenantVisible(tenantId, multiTenancyAvailable))
        {
            return null;
        }

        var tenant = await dbContext.Tenants
            .AsNoTracking()
            .SingleOrDefaultAsync(record => record.Id == tenantId, ct);
        return tenant is null ? null : this.ToDto(tenant);
    }

    // Filtered on the same terms as the lookup by id: a slug and an id name the same tenant, so one must not
    // reach a tenant the other refuses.
    public async Task<TenantDto?> GetBySlugAsync(string tenantSlug, CancellationToken ct = default)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);
        var tenant = await ApplyTenancyFilter(dbContext.Tenants, multiTenancyAvailable)
            .FirstOrDefaultAsync(record => record.Slug == tenantSlug, ct);

        return tenant is null ? null : this.ToDto(tenant);
    }

    public async Task<TenantDto> CreateAsync(
        string slug,
        string displayName,
        bool isActive = true,
        bool localLoginEnabled = true,
        CancellationToken ct = default)
    {
        // The refusal names why the capability is unavailable rather than assuming a missing license: it can also
        // be a license that does not cover multi-tenancy, or an override that turned it off.
        if (await this.UnavailableMultiTenancyMessageAsync(ct) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var now = DateTimeOffset.UtcNow;
        var tenant = new TenantRecord
        {
            Id = Guid.NewGuid(),
            Slug = slug,
            DisplayName = displayName,
            IsActive = isActive,
            LocalLoginEnabled = localLoginEnabled,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.Tenants.Add(tenant);
        await dbContext.SaveChangesAsync(ct);
        await this.AddAuditEntryAsync(
            tenant.Id,
            "tenant.created",
            $"Created tenant '{tenant.DisplayName}' ({tenant.Slug}).",
            null,
            ct);

        return this.ToDto(tenant);
    }

    public async Task<TenantDto?> PatchAsync(
        Guid tenantId,
        string? displayName = null,
        bool? isActive = null,
        bool? localLoginEnabled = null,
        IReadOnlyList<string>? allowedAiProviderKinds = null,
        IReadOnlyList<string>? allowedAiEndpointHosts = null,
        IReadOnlyList<string>? removedUnresolvedAiProviderKinds = null,
        ReasoningCapturePolicy? reasoningCapturePolicy = null,
        TenantBudgetConfigDto? budget = null,
        TenantReviewLimitsDto? reviewLimits = null,
        bool? personalScmTokensEnabled = null,
        ChatPolicy? chatPolicy = null,
        int? chatRetentionDays = null,
        CancellationToken ct = default)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);
        if (!TenantCatalog.IsTenantVisible(tenantId, multiTenancyAvailable))
        {
            return null;
        }

        var tenant = await dbContext.Tenants.FindAsync([tenantId], ct);
        if (tenant is null)
        {
            return null;
        }

        if (!TenantCatalog.IsEditable(tenant.Id))
        {
            throw new InvalidOperationException("The internal System tenant cannot be modified.");
        }

        if (displayName is not null)
        {
            tenant.DisplayName = displayName;
        }

        if (isActive.HasValue)
        {
            tenant.IsActive = isActive.Value;
        }

        if (localLoginEnabled.HasValue)
        {
            tenant.LocalLoginEnabled = localLoginEnabled.Value;
        }

        if (personalScmTokensEnabled.HasValue)
        {
            tenant.PersonalScmTokensEnabled = personalScmTokensEnabled.Value;
        }

        if (allowedAiProviderKinds is not null || removedUnresolvedAiProviderKinds is { Count: > 0 })
        {
            // Stored as canonical provider identities, de-duplicated. An empty family list is a meaningful value
            // here: it clears the policy back to unrestricted, which is how a tenant lifts a restriction it no
            // longer wants.
            //
            // An entry no loaded family claims is kept across the write unless it is named for removal. The
            // family list carries only entries a loaded family claims, so replacing the stored list with what a
            // caller stated would drop those entries and lift the restriction they carry — which saving
            // the policy unchanged would otherwise do. Removal is its own input and names the entry, so it is a
            // deliberate act, not a side effect of saving something else.
            var stored = TenantProviderPolicy.FromStored(tenant.AllowedAiProviderKinds, [], providerDrivers ?? NoFamilies);

            // Matched against the stored entry as it is reported, so an operator removes the value shown to them.
            // An entry the tenant does not hold is ignored: the write states the policy that remains, and the
            // returned tenant reports it.
            var removed = (removedUnresolvedAiProviderKinds ?? [])
                .Select(entry => entry.Trim())
                .ToHashSet(StringComparer.Ordinal);

            // A family list the caller left out means the families stay as they are, so they are carried from the
            // stored policy. Removing an entry therefore does not require restating them.
            tenant.AllowedAiProviderKinds =
            [
                .. (allowedAiProviderKinds ?? stored.AllowedKinds)
                .Select(entry => entry.Trim())
                .Where(entry => entry.Length > 0)
                .Distinct(ProviderVocabulary.KeyComparer),
                .. stored.UnresolvedProviderEntries.Where(entry => !removed.Contains(entry)),
            ];
        }

        if (allowedAiEndpointHosts is not null)
        {
            // Stored lower-cased and de-duplicated: a host comparison is case-insensitive, and storing the
            // operator's casing would make the audit trail read as a change when nothing changed.
            tenant.AllowedAiEndpointHosts = allowedAiEndpointHosts
                .Select(host => host.Trim().Trim('/').ToLowerInvariant())
                .Where(host => host.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        if (reasoningCapturePolicy.HasValue)
        {
            tenant.ReasoningCapturePolicy = reasoningCapturePolicy.Value;
        }

        if (budget is not null)
        {
            // Both caps are written from the supplied value, so a cap left null there clears it. Leaving the caps
            // alone is stated by omitting the value entirely, which matches how the client caps are patched.
            tenant.MonthlyBudgetSoftCapUsd = budget.MonthlySoftCapUsd;
            tenant.MonthlyBudgetHardCapUsd = budget.MonthlyHardCapUsd;
        }

        if (reviewLimits is not null)
        {
            // Written as a group like the caps, so a value left null there puts the installation value back.
            tenant.AiMaxFileSizeBytes = reviewLimits.MaxFileSizeBytes;
            tenant.AiMaxStructuralParseBytes = reviewLimits.MaxStructuralParseBytes;
        }

        // The chat settings get their own audit entries, so the audit history shows when chat was switched on or off and
        // when the retention period changed. An entry is written only for a value that changed.
        var chatPolicyChanged = chatPolicy.HasValue && chatPolicy.Value != tenant.ChatPolicy;
        if (chatPolicyChanged)
        {
            tenant.ChatPolicy = chatPolicy!.Value;
        }

        // Zero returns the tenant to the installation value, so a tenant can drop its own period without knowing the
        // installation value.
        var requestedRetention = chatRetentionDays is 0 ? null : chatRetentionDays;
        var chatRetentionChanged = chatRetentionDays.HasValue && requestedRetention != tenant.ChatRetentionDays;
        if (chatRetentionChanged)
        {
            tenant.ChatRetentionDays = requestedRetention;
        }

        // The update of the tenant and its audit entries are saved together, so the audit history never misses a change
        // of the chat policy or the retention period, and a failed audit write leaves the tenant unchanged.
        tenant.UpdatedAt = DateTimeOffset.UtcNow;
        if (chatPolicyChanged)
        {
            this.AddAuditEntry(
                tenant.Id,
                "tenant.chat_policy.updated",
                $"Set the chat policy of tenant '{tenant.DisplayName}' to {tenant.ChatPolicy}.",
                $"chatPolicy={tenant.ChatPolicy}; installationDefaultAllowsChat={this.ChatDefaults.AllowedByDefault}");
        }

        if (chatRetentionChanged)
        {
            this.AddAuditEntry(
                tenant.Id,
                "tenant.chat_retention.updated",
                tenant.ChatRetentionDays is { } days
                    ? $"Set the chat retention of tenant '{tenant.DisplayName}' to {days.ToString(System.Globalization.CultureInfo.InvariantCulture)} days."
                    : "Returned the chat retention to the installation value.",
                $"chatRetentionDays={tenant.ChatRetentionDays?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(installation value)"}; "
                + $"installationChatRetentionDays={this.ChatDefaults.RetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        this.AddAuditEntry(tenant.Id, "tenant.policy.updated", $"Updated tenant '{tenant.DisplayName}' policy.", PolicyAuditDetail(tenant));
        await dbContext.SaveChangesAsync(ct);

        return this.ToDto(tenant);
    }

    // The detail column of the audit history holds 2048 characters, and the validator limits neither the number nor the
    // length of the allowed provider families and endpoint hosts. A detail that would be longer states the count of each
    // list and as many entries as fit, followed by the number of entries left out, so the audit entry never fails the save
    // of the patch.
    private static string PolicyAuditDetail(TenantRecord tenant)
    {
        var kinds = AuditList(tenant.AllowedAiProviderKinds);
        var hosts = AuditList(tenant.AllowedAiEndpointHosts);
        var detail = PolicyAuditDetail(tenant, kinds, hosts);
        if (detail.Length <= MaxAuditDetailLength)
        {
            return detail;
        }

        // The two lists share the space that the other fields leave. A list that needs less than its half leaves the rest
        // to the other list.
        var available = Math.Max(0, MaxAuditDetailLength - (detail.Length - kinds.Length - hosts.Length));
        var half = available / 2;
        var kindsBudget = kinds.Length <= half ? kinds.Length
            : hosts.Length <= available - half ? available - hosts.Length
            : half;
        kinds = BoundedAuditList(tenant.AllowedAiProviderKinds, kindsBudget);
        hosts = BoundedAuditList(tenant.AllowedAiEndpointHosts, available - kinds.Length);
        detail = PolicyAuditDetail(tenant, kinds, hosts);
        return detail.Length <= MaxAuditDetailLength ? detail : detail[..(MaxAuditDetailLength - 1)] + "…";
    }

    private static string AuditList(string[] values) => values.Length == 0 ? "(unrestricted)" : string.Join(",", values);

    // Lists the count and as many entries as fit into the budget, followed by the number of entries left out.
    private static string BoundedAuditList(string[] values, int budget)
    {
        var full = AuditList(values);
        if (full.Length <= budget)
        {
            return full;
        }

        static string Marker(int omitted) => $"… (+{omitted.ToString(System.Globalization.CultureInfo.InvariantCulture)} more)";
        var prefix = $"{values.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}: ";
        var shown = 0;
        var listedLength = 0;
        while (shown < values.Length)
        {
            var nextLength = listedLength + (shown > 0 ? 1 : 0) + values[shown].Length;
            if (prefix.Length + nextLength + 1 + Marker(values.Length - shown - 1).Length > budget)
            {
                break;
            }

            listedLength = nextLength;
            shown++;
        }

        return prefix + string.Join(",", values.Take(shown)) + (shown > 0 ? "," : string.Empty) + Marker(values.Length - shown);
    }

    private static string PolicyAuditDetail(TenantRecord tenant, string kinds, string hosts) =>
        $"displayName={tenant.DisplayName}; isActive={tenant.IsActive}; localLoginEnabled={tenant.LocalLoginEnabled}; "
        + $"allowedAiProviderKinds={kinds}; "
        + $"allowedAiEndpointHosts={hosts}; "
        + $"reasoningCapturePolicy={tenant.ReasoningCapturePolicy}; "
        + $"monthlyBudgetSoftCapUsd={FormatCap(tenant.MonthlyBudgetSoftCapUsd)}; "
        + $"monthlyBudgetHardCapUsd={FormatCap(tenant.MonthlyBudgetHardCapUsd)}; "
        + $"aiMaxFileSizeBytes={tenant.AiMaxFileSizeBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(installation value)"}; "
        + $"aiMaxStructuralParseBytes={tenant.AiMaxStructuralParseBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(installation value)"}; "
        + $"personalScmTokensEnabled={tenant.PersonalScmTokensEnabled}; "
        + $"chatPolicy={tenant.ChatPolicy}; "
        + $"chatRetentionDays={tenant.ChatRetentionDays?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(installation value)"}";

    public Task<bool> ExistsAsync(Guid tenantId, CancellationToken ct = default)
    {
        return this.ExistsVisibleAsync(tenantId, ct);
    }

    private async Task<bool> ExistsVisibleAsync(Guid tenantId, CancellationToken ct)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);
        return await ApplyTenancyFilter(dbContext.Tenants.AsNoTracking(), multiTenancyAvailable)
            .AnyAsync(tenant => tenant.Id == tenantId, ct);
    }

    private async Task AddAuditEntryAsync(
        Guid tenantId,
        string eventType,
        string summary,
        string? detail,
        CancellationToken ct)
    {
        this.AddAuditEntry(tenantId, eventType, summary, detail);
        await dbContext.SaveChangesAsync(ct);
    }

    // Adds the entry to the pending changes; the caller saves it together with the change it records.
    private void AddAuditEntry(Guid tenantId, string eventType, string summary, string? detail)
    {
        dbContext.TenantAuditEntries.Add(
            new TenantAuditEntryRecord
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ActorUserId = ResolveActorUserId(httpContextAccessor),
                EventType = eventType,
                Summary = summary,
                Detail = detail,
                OccurredAt = DateTimeOffset.UtcNow,
            });
    }

    private static Guid? ResolveActorUserId(IHttpContextAccessor? httpContextAccessor)
    {
        var rawUserId = httpContextAccessor?.HttpContext?.Items["UserId"] as string;
        return Guid.TryParse(rawUserId, out var actorUserId) ? actorUserId : null;
    }

    private TenantDto ToDto(TenantRecord tenant)
    {
        // The stored allow-list is read through the same translation the enforcement path uses, so the operator's
        // view cannot disagree with what is enforced. The entries no loaded family claims are reported alongside
        // the ones that resolved: a tenant whose entries all stopped resolving refuses every provider, and the
        // entry that caused it is the one thing an operator needs to see.
        var policy = TenantProviderPolicy.FromStored(tenant.AllowedAiProviderKinds, tenant.AllowedAiEndpointHosts, providerDrivers ?? NoFamilies);

        return new TenantDto(
            tenant.Id,
            tenant.Slug,
            tenant.DisplayName,
            tenant.IsActive,
            tenant.LocalLoginEnabled,
            TenantCatalog.IsEditable(tenant.Id),
            tenant.CreatedAt,
            tenant.UpdatedAt,
            // Reported alongside the policy so a console can name what "installation default" does here. A
            // caller that composes this without the review options sees the shipped default: the value an
            // installation that has not set the switch runs with.
            aiReviewOptions?.Value.CaptureReasoningInProtocol ?? DefaultCapturesReasoning,
            policy.AllowedKinds,
            tenant.AllowedAiEndpointHosts,
            policy.UnresolvedProviderEntries,
            tenant.ReasoningCapturePolicy,
            new TenantBudgetConfigDto(tenant.MonthlyBudgetSoftCapUsd, tenant.MonthlyBudgetHardCapUsd),
            new TenantReviewLimitsDto(tenant.AiMaxFileSizeBytes, tenant.AiMaxStructuralParseBytes),
            new TenantReviewExecutionLimits(tenant.MaxConcurrentReviews, tenant.MaxReviewDurationSeconds),
            tenant.PersonalScmTokensEnabled,
            tenant.ChatPolicy,
            tenant.ChatRetentionDays,
            this.ChatDefaults.AllowedByDefault,
            this.ChatDefaults.RetentionDays);
    }

    // A caller that composes this without the chat options sees the shipped defaults: chat off and 30 days.
    private ChatInstallationOptions ChatDefaults => chatOptions?.Value ?? DefaultChatOptions;

    private static string FormatCap(decimal? capUsd) =>
        capUsd?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(no limit)";

    // Without the licensing module there is no installation state to read, which a deployment with no
    // database configured looks like. Tenancy is left unrestricted there.
    private async ValueTask<bool> IsMultiTenancyAvailableAsync(CancellationToken ct)
    {
        if (licensingCapabilityService is null)
        {
            return true;
        }

        return await licensingCapabilityService.IsEnabledAsync(PremiumCapabilityKey.MultiTenancy, ct);
    }

    /// <summary>
    ///     The message for a refusal, or <see langword="null" /> when multi-tenancy is available. Read from the
    ///     capability so the three ways it can be unavailable are told apart.
    /// </summary>
    private async ValueTask<string?> UnavailableMultiTenancyMessageAsync(CancellationToken ct)
    {
        if (licensingCapabilityService is null)
        {
            return null;
        }

        var capability = await licensingCapabilityService.GetCapabilityAsync(PremiumCapabilityKey.MultiTenancy, ct);

        return capability.IsAvailable
            ? null
            : capability.Message ?? "Multi-tenancy is not available for this installation.";
    }

    private static IQueryable<TenantRecord> ApplyTenancyFilter(IQueryable<TenantRecord> query, bool multiTenancyAvailable)
    {
        return multiTenancyAvailable
            ? query
            : query.Where(tenant => tenant.Id == TenantCatalog.SystemTenantId);
    }
}
