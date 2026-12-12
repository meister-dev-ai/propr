// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>EF Implementation of <see cref="IClientAdminService" />.</summary>
public sealed class ClientAdminService(
    MeisterProPRDbContext dbContext,
    IStockQuotaGate stockQuotaGate,
    IReviewPipelineProfileProvider? reviewPipelineProfileProvider = null,
    IProviderActivationService? providerActivationService = null,
    ILicensingCapabilityService? licensingCapabilityService = null) : IClientAdminService
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ClientDto>> GetAllAsync(CancellationToken ct = default)
    {
        var clients = await this.ClientsWithTenantQuery(await this.IsMultiTenancyAvailableAsync(ct))
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);
        return clients.Select(ToDto).ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<ClientDto?> GetByIdAsync(Guid clientId, CancellationToken ct = default)
    {
        var client = await this.ClientsWithTenantQuery(await this.IsMultiTenancyAvailableAsync(ct))
            .SingleOrDefaultAsync(record => record.Id == clientId, ct);
        return client is null ? null : ToDto(client);
    }

    /// <inheritdoc />
    public async Task<ClientDto> CreateAsync(Guid tenantId, string displayName, CancellationToken ct = default)
    {
        // The admission is asked for before anything is written, so the count it was decided against and the
        // insert are serialized together. It holds the transaction the insert and the read below run in.
        await using var admission = await stockQuotaGate.AdmitOneAsync(LicenseLimitKey.Clients, ct)
            .ConfigureAwait(false);
        if (!admission.IsAdmitted)
        {
            throw new InvalidOperationException(DescribeClientCeilingRefusal(admission));
        }

        var client = new ClientRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DisplayName = displayName,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        dbContext.Clients.Add(client);
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);

        // The read runs inside the admission's transaction, where the inserted row is visible. The commit
        // comes after it, because committing ends the transaction the read needs.
        var created = await this.GetByIdAsync(client.Id, ct).ConfigureAwait(false)
                      ?? throw new InvalidOperationException($"Client {client.Id} could not be read back after it was inserted; the creation was rolled back.");

        await admission.CommitAsync(ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    ///     The refusal an operator reads, naming the licensed ceiling and the number of clients the installation
    ///     holds. Both nouns agree with the number in front of them, because either can be one.
    /// </summary>
    /// <param name="admission">The refused admission, which carries both numbers.</param>
    /// <returns>The refusal.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The refusal carries no counted ceiling, which is a fault in the decision rather than a number to
    ///     report: a creation is only refused against a ceiling a count was compared with.
    /// </exception>
    private static string DescribeClientCeilingRefusal(StockQuotaAdmission admission)
    {
        if (admission.Limit.Count is not { } ceiling)
        {
            throw new InvalidOperationException(
                $"A client creation was refused against a {admission.Limit.Ceiling} ceiling, which carries no number to report.");
        }

        var held = admission.CurrentCount;

        return $"The license in force allows {ceiling} {(ceiling == 1 ? "client" : "clients")} "
               + $"and {held} {(held == 1 ? "exists" : "exist")}. "
               + "Creating another requires removing a client, or a license that allows more.";
    }

    /// <inheritdoc />
    public async Task<ClientDto?> PatchAsync(
        Guid clientId,
        bool? isActive,
        string? displayName,
        CommentResolutionBehavior? commentResolutionBehavior = null,
        string? customSystemMessage = null,
        string? defaultReviewPipelineProfileId = null,
        bool? scmCommentPostingEnabled = null,
        bool? enableMultiPassUnion = null,
        bool? includeLinkedItemsInContext = null,
        IReadOnlyList<ReviewPassDto>? reviewPasses = null,
        string? baselineReasoningLevel = null,
        BudgetConfigDto? budgetConfig = null,
        CommentSeverity? minimumSeverityToPost = null,
        IReadOnlyList<CommentSeverity>? autoResolveSeverities = null,
        bool? codeInsightsCollectionEnabled = null,
        string? outputLanguage = null,
        bool? reviewEveryIncrementEnabled = null,
        bool? withholdOutOfScopeFindings = null,
        ReviewAdmissionPolicyDto? admissionPolicy = null,
        CancellationToken ct = default,
        FindingBadgeStyle? findingBadgeStyle = null,
        FindingRiskSeverity? minimumRiskSeverityToPost = null,
        IReadOnlyList<string>? withheldFindingTypes = null,
        IReadOnlyDictionary<string, FindingPostDestination>? findingTypeDestinations = null,
        int? maximumFindingsToPost = null,
        bool updateMaximumFindingsToPost = false,
        bool? groupFileReviews = null,
        int? groupFileReviewMaxInputTokens = null)
    {
        var multiTenancyAvailable = await this.IsMultiTenancyAvailableAsync(ct);
        var client = await dbContext.Clients
            .Include(record => record.ReviewPasses)
            .FirstOrDefaultAsync(record => record.Id == clientId, ct);
        if (client is null)
        {
            return null;
        }

        if (!TenantCatalog.IsClientVisible(client.TenantId, multiTenancyAvailable))
        {
            return null;
        }

        var collectionChanged = codeInsightsCollectionEnabled.HasValue && codeInsightsCollectionEnabled.Value != client.CodeInsightsCollectionEnabled;
        ApplyScalarPatches(
            client,
            isActive,
            displayName,
            commentResolutionBehavior,
            customSystemMessage,
            defaultReviewPipelineProfileId,
            scmCommentPostingEnabled,
            enableMultiPassUnion,
            includeLinkedItemsInContext,
            baselineReasoningLevel,
            minimumSeverityToPost,
            codeInsightsCollectionEnabled,
            outputLanguage,
            reviewEveryIncrementEnabled,
            withholdOutOfScopeFindings);
        ApplyIfHasValue(findingBadgeStyle, value => client.FindingBadgeStyle = value);
        ApplyIfHasValue(minimumRiskSeverityToPost, value => client.MinimumRiskSeverityToPost = value);
        ApplyIfHasValue(groupFileReviews, value => client.GroupFileReviews = value);
        ApplyIfHasValue(groupFileReviewMaxInputTokens, value => client.GroupFileReviewMaxInputTokens = value);
        ApplyIfNotNull(
            findingTypeDestinations,
            value => client.FindingTypeDestinations = FindingPostDestinationMap.Normalize(value));

        // The list of finding types that are not posted is the form of the setting that API consumers wrote before a
        // destination could be chosen per type. It changes only the entries that list stands for.
        ApplyIfNotNull(
            withheldFindingTypes,
            value => client.FindingTypeDestinations = FindingPostDestinationMap.WithReviewOnlyTypes(client.FindingTypeDestinations, value));
        if (updateMaximumFindingsToPost)
        {
            client.MaximumFindingsToPost = maximumFindingsToPost;
        }

        ReplaceReviewPassesIfProvided(client, reviewPasses);
        ReplaceBudgetCapsIfProvided(client, budgetConfig);
        ReplaceAutoResolveSeveritiesIfProvided(client, autoResolveSeverities);
        ReplaceAdmissionPolicyIfProvided(client, admissionPolicy);

        if (collectionChanged)
        {
            foreach (var state in await dbContext.DiscussionSynchronizationStates.Where(state => state.ClientId == clientId).ToListAsync(ct))
            {
                state.CollectionGeneration++;
                state.FullRefreshRequested = true;
                state.IsClosed = false;
                state.NextAttemptAt = DateTimeOffset.UtcNow;
            }
        }

        await dbContext.SaveChangesAsync(ct);
        return await this.GetByIdAsync(clientId, ct);
    }

    private static void ApplyScalarPatches(
        ClientRecord client,
        bool? isActive,
        string? displayName,
        CommentResolutionBehavior? commentResolutionBehavior,
        string? customSystemMessage,
        string? defaultReviewPipelineProfileId,
        bool? scmCommentPostingEnabled,
        bool? enableMultiPassUnion,
        bool? includeLinkedItemsInContext,
        string? baselineReasoningLevel,
        CommentSeverity? minimumSeverityToPost,
        bool? codeInsightsCollectionEnabled,
        string? outputLanguage,
        bool? reviewEveryIncrementEnabled,
        bool? withholdOutOfScopeFindings)
    {
        ApplyIfHasValue(isActive, value => client.IsActive = value);
        ApplyIfNotNull(displayName, value => client.DisplayName = value);
        ApplyIfHasValue(commentResolutionBehavior, value => client.CommentResolutionBehavior = value);
        ApplyIfHasValue(minimumSeverityToPost, value => client.MinimumSeverityToPost = value);

        if (customSystemMessage is not null)
        {
            // Empty string clears the stored value; any other non-null value sets it.
            client.CustomSystemMessage = NormalizeToNullIfEmpty(customSystemMessage);
        }

        if (defaultReviewPipelineProfileId is not null)
        {
            ApplyDefaultReviewPipelineProfile(client, defaultReviewPipelineProfileId);
        }

        ApplyIfHasValue(scmCommentPostingEnabled, value => client.ScmCommentPostingEnabled = value);
        ApplyIfHasValue(enableMultiPassUnion, value => client.EnableMultiPassUnion = value);
        ApplyIfHasValue(codeInsightsCollectionEnabled, value => client.CodeInsightsCollectionEnabled = value);
        ApplyIfHasValue(includeLinkedItemsInContext, value => client.IncludeLinkedItemsInContext = value);
        ApplyIfHasValue(reviewEveryIncrementEnabled, value => client.ReviewEveryIncrementEnabled = value);
        ApplyIfHasValue(withholdOutOfScopeFindings, value => client.WithholdOutOfScopeFindings = value);
        // An empty level clears the baseline level; an absent one leaves it as it was.
        ApplyIfNotNull(baselineReasoningLevel, value => client.BaselineReasoningLevel = ReasoningLevelSelection.Normalize(value));

        // A blank tag reads as the default rather than as "clear it": the column is never empty, because every
        // prose prompt has to be able to name a language.
        ApplyIfNotNull(outputLanguage, value => client.OutputLanguage = ReviewOutputLanguage.Normalize(value));
    }

    private static void ReplaceReviewPassesIfProvided(ClientRecord client, IReadOnlyList<ReviewPassDto>? reviewPasses)
    {
        if (reviewPasses is null)
        {
            return;
        }

        // Wholesale replace the ordered pass list: clear the existing rows (cascade-deleted) and re-add the
        // requested entries with normalized sequential ordinals in the caller's declared order.
        client.ReviewPasses.Clear();
        var ordinal = 0;
        foreach (var pass in reviewPasses.OrderBy(entry => entry.Ordinal))
        {
            var isNameBased = !string.IsNullOrWhiteSpace(pass.LogicalModelName);
            client.ReviewPasses.Add(
                new ClientReviewPassRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = client.Id,
                    Ordinal = ordinal++,
                    // A pass binds exactly one of the two: a named logical model or a concrete model id.
                    ConfiguredModelId = isNameBased ? null : pass.ConfiguredModelId,
                    LogicalModelName = isNameBased ? pass.LogicalModelName : null,
                    Lens = pass.Lens,
                    Scope = pass.Scope,
                    Shadow = pass.Shadow,
                    // The level of the pass; without one, the pass takes the level of its logical model and then the
                    // default level of its configured model.
                    ReasoningLevel = ReasoningLevelSelection.Normalize(pass.ReasoningLevel),
                });
        }
    }

    private static void ReplaceBudgetCapsIfProvided(ClientRecord client, BudgetConfigDto? budgetConfig)
    {
        if (budgetConfig is null)
        {
            return;
        }

        // Replace the budget caps as a group so an explicit null clears an individual cap; the per-field
        // "omit means unchanged" convention used above cannot express clearing a single nullable cap.
        client.MonthlyBudgetSoftCapUsd = budgetConfig.MonthlySoftCapUsd;
        client.MonthlyBudgetHardCapUsd = budgetConfig.MonthlyHardCapUsd;
        client.PullRequestBudgetSoftCapUsd = budgetConfig.PullRequestSoftCapUsd;
        client.PullRequestBudgetHardCapUsd = budgetConfig.PullRequestHardCapUsd;
        client.IncrementBudgetSoftCapUsd = budgetConfig.IncrementSoftCapUsd;
        client.IncrementBudgetHardCapUsd = budgetConfig.IncrementHardCapUsd;
    }

    private static void ReplaceAdmissionPolicyIfProvided(ClientRecord client, ReviewAdmissionPolicyDto? admissionPolicy)
    {
        if (admissionPolicy is null)
        {
            return;
        }

        // Replaced as a group for the same reason the budget caps are: an explicit null clears one bound, which
        // the per-field "omit means unchanged" convention cannot express.
        client.AdmissionMaxChangedFiles = admissionPolicy.MaxChangedFiles;
        client.AdmissionMaxChangedLines = admissionPolicy.MaxChangedLines;
        client.AdmissionMaxDiffBytes = admissionPolicy.MaxDiffBytes;
        client.AdmissionMaxReviewsPerPullRequestPerHour = admissionPolicy.MaxReviewsPerPullRequestPerHour;
        client.AdmissionMaxRepositoryMegabytes = admissionPolicy.MaxRepositoryMegabytes;
    }

    private static void ReplaceAutoResolveSeveritiesIfProvided(
        ClientRecord client,
        IReadOnlyList<CommentSeverity>? autoResolveSeverities)
    {
        if (autoResolveSeverities is null)
        {
            return;
        }

        // Wholesale replace: an empty list clears the set. Persistence normalizes (distinct, ranked) on write.
        client.AutoResolveSeverities = autoResolveSeverities;
    }

    private static void ApplyIfHasValue<T>(T? value, Action<T> apply) where T : struct
    {
        if (value.HasValue)
        {
            apply(value.Value);
        }
    }

    private static void ApplyIfNotNull<T>(T? value, Action<T> apply) where T : class
    {
        if (value is not null)
        {
            apply(value);
        }
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(Guid clientId, CancellationToken ct = default)
    {
        return this.ExistsVisibleAsync(clientId, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClientDto>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default)
    {
        var idList = ids.ToList();
        if (idList.Count == 0)
        {
            return [];
        }

        var clients = await this.ClientsWithTenantQuery(await this.IsMultiTenancyAvailableAsync(ct))
            .Where(c => idList.Contains(c.Id))
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);
        return clients.Select(ToDto).ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProviderConnectionAuditEntryDto>> GetProviderConnectionAuditTrailAsync(
        Guid clientId,
        int take = 20,
        CancellationToken ct = default)
    {
        if (take <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(take), take, "The take parameter must be greater than zero.");
        }

        await this.PurgeExpiredProviderAuditEntriesAsync(ct);

        var records = await dbContext.ProviderConnectionAuditEntries
            .AsNoTracking()
            .Where(entry => entry.ClientId == clientId)
            .OrderByDescending(entry => entry.OccurredAt)
            .Take(take)
            .ToListAsync(ct);

        if (providerActivationService is not null)
        {
            var enabledProviders = await providerActivationService.GetEnabledProvidersAsync(ct);
            records = records
                .Where(record => enabledProviders.Contains(record.Provider))
                .ToList();
        }

        return records
            .Select(record => new ProviderConnectionAuditEntryDto(
                record.Id,
                record.ClientId,
                record.ConnectionId,
                record.Provider,
                record.DisplayName,
                record.HostBaseUrl,
                record.EventType,
                record.Summary,
                record.OccurredAt,
                record.Status,
                record.FailureCategory,
                record.Detail))
            .ToList()
            .AsReadOnly();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReviewPipelineProfile>> GetSelectableReviewPipelineProfilesAsync(CancellationToken ct = default)
    {
        var profiles = (reviewPipelineProfileProvider?.GetProfiles() ?? [])
            .Where(profile =>
                string.Equals(profile.ProfileId, ReviewPipelineProfileCatalog.FileByFileCalmProfileId, StringComparison.Ordinal)
                || string.Equals(profile.ProfileId, ReviewPipelineProfileCatalog.FileByFileBalancedProfileId, StringComparison.Ordinal)
                || string.Equals(profile.ProfileId, ReviewPipelineProfileCatalog.FileByFileAssertiveProfileId, StringComparison.Ordinal))
            .OrderBy(profile => profile.ProfileId, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly();

        return Task.FromResult<IReadOnlyList<ReviewPipelineProfile>>(profiles);
    }

    private static string? NormalizeToNullIfEmpty(string value)
    {
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static void ApplyDefaultReviewPipelineProfile(ClientRecord client, string defaultReviewPipelineProfileId)
    {
        client.DefaultReviewPipelineProfileId = string.IsNullOrWhiteSpace(defaultReviewPipelineProfileId)
            ? null
            : defaultReviewPipelineProfileId;
        client.DefaultReviewPipelineProfileUpdatedAtUtc = client.DefaultReviewPipelineProfileId is null
            ? null
            : DateTimeOffset.UtcNow;
    }

    private IQueryable<ClientRecord> ClientsWithTenantQuery(bool multiTenancyAvailable)
    {
        IQueryable<ClientRecord> query = dbContext.Clients
            .AsNoTracking()
            .Include(client => client.Tenant)
            .Include(client => client.ReviewPasses);

        return TenantCatalog.VisibleClients(query, multiTenancyAvailable);
    }

    private async Task<bool> ExistsVisibleAsync(Guid clientId, CancellationToken ct)
    {
        return await this.ClientsWithTenantQuery(await this.IsMultiTenancyAvailableAsync(ct))
            .AnyAsync(c => c.Id == clientId, ct);
    }

    private async Task PurgeExpiredProviderAuditEntriesAsync(CancellationToken ct)
    {
        var cutoff = ProviderRetentionPolicy.GetProviderConnectionAuditCutoff(DateTimeOffset.UtcNow);
        var expiredEntries = await dbContext.ProviderConnectionAuditEntries
            .Where(entry => entry.OccurredAt < cutoff)
            .ToListAsync(ct);

        if (expiredEntries.Count == 0)
        {
            return;
        }

        dbContext.ProviderConnectionAuditEntries.RemoveRange(expiredEntries);
        await dbContext.SaveChangesAsync(ct);
    }

    private static ClientDto ToDto(ClientRecord client)
    {
        var tenantId = client.TenantId == Guid.Empty
            ? TenantCatalog.SystemTenantId
            : client.TenantId;
        var tenantSlug = client.Tenant?.Slug;
        var tenantDisplayName = client.Tenant?.DisplayName;

        if (TenantCatalog.IsSystemTenant(tenantId))
        {
            tenantSlug ??= TenantCatalog.SystemTenantSlug;
            tenantDisplayName ??= TenantCatalog.SystemTenantDisplayName;
        }

        var reviewPasses = client.ReviewPasses
            .OrderBy(pass => pass.Ordinal)
            .Select(pass => new ReviewPassDto(
                pass.Ordinal,
                pass.ConfiguredModelId ?? Guid.Empty,
                pass.Lens,
                pass.Scope,
                pass.Shadow,
                pass.ReasoningLevel,
                pass.LogicalModelName))
            .ToList()
            .AsReadOnly();

        return new ClientDto(
            client.Id,
            client.DisplayName,
            client.IsActive,
            client.CreatedAt,
            client.CommentResolutionBehavior,
            client.CustomSystemMessage,
            client.DefaultReviewPipelineProfileId,
            client.DefaultReviewPipelineProfileUpdatedAtUtc,
            client.ScmCommentPostingEnabled,
            client.EnableMultiPassUnion,
            client.IncludeLinkedItemsInContext,
            reviewPasses,
            client.BaselineReasoningLevel,
            tenantId,
            tenantSlug,
            tenantDisplayName,
            new BudgetConfigDto(
                client.MonthlyBudgetSoftCapUsd,
                client.MonthlyBudgetHardCapUsd,
                client.PullRequestBudgetSoftCapUsd,
                client.PullRequestBudgetHardCapUsd,
                client.IncrementBudgetSoftCapUsd,
                client.IncrementBudgetHardCapUsd),
            client.MinimumSeverityToPost,
            client.AutoResolveSeverities,
            client.CodeInsightsCollectionEnabled,
            ReviewOutputLanguage.Normalize(client.OutputLanguage),
            client.ReviewEveryIncrementEnabled,
            client.WithholdOutOfScopeFindings,
            new ReviewAdmissionPolicyDto(
                client.AdmissionMaxChangedFiles,
                client.AdmissionMaxChangedLines,
                client.AdmissionMaxDiffBytes,
                client.AdmissionMaxReviewsPerPullRequestPerHour,
                client.AdmissionMaxRepositoryMegabytes),
            client.FindingBadgeStyle,
            client.MinimumRiskSeverityToPost,
            client.FindingTypeDestinations,
            client.MaximumFindingsToPost,
            client.GroupFileReviews,
            client.GroupFileReviewMaxInputTokens);
    }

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
}
