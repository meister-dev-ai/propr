// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

public sealed partial class ClientConfigurationCopyService
{
    private async Task<Dictionary<Guid, AiConfiguredModelRecord>> CopyAiConnectionsAsync(
        ClientRecord source, ClientRecord target, HashSet<Guid> selected, DateTimeOffset now, CancellationToken ct)
    {
        var profiles = await db.AiConnectionProfiles.AsNoTracking()
            .Include(profile => profile.ConfiguredModels).Include(profile => profile.PurposeBindings)
            .AsSplitQuery()
            .Where(profile => profile.ClientId == source.Id && selected.Contains(profile.Id))
            .ToListAsync(ct);
        if (profiles.Count != selected.Count)
        {
            throw InvalidSelection("Select only AI connections that belong to the source client.");
        }

        var existingNames = await db.AiConnectionProfiles.Where(profile => profile.ClientId == target.Id)
            .Select(profile => profile.DisplayName).ToListAsync(ct);
        var names = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var policy = await providerPolicies.GetForTenantAsync(target.TenantId, ct);
        var copiedConnections = new Dictionary<Guid, Guid>();
        var copiedModels = new Dictionary<Guid, AiConfiguredModelRecord>();
        foreach (var profile in profiles)
        {
            if (!names.Add(profile.DisplayName))
            {
                throw Conflict($"The destination already has an AI connection named '{profile.DisplayName}'.");
            }

            var baseUrl = WithoutUrlCredentials(profile.BaseUrl);
            var refusal = policy.GetRefusalReason(profile.ProviderKind)
                          ?? policy.DescribeReachRefusal(baseUrl, providerDrivers.ReachedHostPatterns(profile.ProviderKind));
            if (refusal is not null)
            {
                throw Conflict($"The destination cannot use AI connection '{profile.DisplayName}' because {refusal}.");
            }

            var copy = new AiConnectionProfileRecord
            {
                Id = Guid.NewGuid(),
                ClientId = target.Id,
                DisplayName = profile.DisplayName,
                ProviderKind = profile.ProviderKind,
                BaseUrl = baseUrl,
                AuthMode = profile.AuthMode,
                ProviderSettings = this.CopyDeclaredSettings(profile),
                DiscoveryMode = profile.DiscoveryMode,
                IsActive = false,
                CreatedAt = now,
                UpdatedAt = now,
            };
            // Custom HTTP defaults can carry credentials under arbitrary names.
            foreach (var model in profile.ConfiguredModels)
            {
                var copiedModel = CopyConfiguredModel(model, copy.Id);
                copy.ConfiguredModels.Add(copiedModel);
                copiedModels.Add(model.Id, copiedModel);
            }

            foreach (var binding in profile.PurposeBindings)
            {
                if (!copiedModels.TryGetValue(binding.ConfiguredModelId, out var model) || model.ConnectionProfileId != copy.Id)
                {
                    throw Conflict($"AI connection '{profile.DisplayName}' has a purpose binding outside its configured models.");
                }

                copy.PurposeBindings.Add(
                    new AiPurposeBindingRecord
                    {
                        Id = Guid.NewGuid(),
                        ConnectionProfileId = copy.Id,
                        ConfiguredModelId = model.Id,
                        Purpose = binding.Purpose,
                        ProtocolMode = binding.ProtocolMode,
                        IsEnabled = binding.IsEnabled,
                        ReasoningLevel = binding.ReasoningLevel,
                        CreatedAt = now,
                        UpdatedAt = now,
                    });
            }

            db.AiConnectionProfiles.Add(copy);
            copiedConnections.Add(profile.Id, copy.Id);
        }

        await this.CopyClientAiRoutingAsync(source, target, copiedConnections, copiedModels, now, ct);
        return copiedModels;
    }

    private Dictionary<string, string>? CopyDeclaredSettings(AiConnectionProfileRecord profile)
    {
        if (profile.ProviderSettings is null || !providerDrivers.IsRegistered(profile.ProviderKind))
        {
            return null;
        }

        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in providerDrivers.GetRequired(profile.ProviderKind).Declaration.ConnectionFields)
        {
            if (!field.IsSecret && !field.IsComputed && profile.ProviderSettings.TryGetValue(field.Name, out var value))
            {
                copy[field.Name] = field.Kind == ProviderFieldKind.Url ? WithoutUrlCredentials(value) : value;
            }
        }

        return copy;
    }

    private static string WithoutUrlCredentials(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                                                               || (uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0))
        {
            return url;
        }

        return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
    }

    private static AiConfiguredModelRecord CopyConfiguredModel(AiConfiguredModelRecord model, Guid connectionId) => new()
    {
        Id = Guid.NewGuid(),
        ConnectionProfileId = connectionId,
        RemoteModelId = model.RemoteModelId,
        DisplayName = model.DisplayName,
        OperationKinds = model.OperationKinds.ToArray(),
        SupportedProtocolModes = model.SupportedProtocolModes.ToArray(),
        TokenizerName = model.TokenizerName,
        MaxInputTokens = model.MaxInputTokens,
        MaxContextTokens = model.MaxContextTokens,
        EmbeddingDimensions = model.EmbeddingDimensions,
        SupportsStructuredOutput = model.SupportsStructuredOutput,
        SupportsToolUse = model.SupportsToolUse,
        Source = model.Source,
        InputCostPer1MUsd = model.InputCostPer1MUsd,
        OutputCostPer1MUsd = model.OutputCostPer1MUsd,
        CachedInputCostPer1MUsd = model.CachedInputCostPer1MUsd,
        CacheWriteCostPer1MUsd = model.CacheWriteCostPer1MUsd,
        SupportsReasoning = model.SupportsReasoning,
        SupportsPromptCaching = model.SupportsPromptCaching,
        ReasoningContentField = model.ReasoningContentField,
        DefaultReasoningLevel = model.DefaultReasoningLevel,
        ReasoningLevels = model.ReasoningLevels?.ToArray(),
        ReasoningLevelsSource = model.ReasoningLevelsSource,
    };

    private async Task CopyClientAiRoutingAsync(
        ClientRecord source, ClientRecord target, IReadOnlyDictionary<Guid, Guid> connections,
        IReadOnlyDictionary<Guid, AiConfiguredModelRecord> models, DateTimeOffset now, CancellationToken ct)
    {
        var sourceOverrides = await db.LogicalModelOverrides.AsNoTracking()
            .Where(model => model.ClientId == source.Id).ToDictionaryAsync(model => model.Name, ct);
        var existingNames = await db.LogicalModelOverrides.AsNoTracking().Where(model => model.ClientId == target.Id)
            .Select(model => model.Name).ToListAsync(ct);
        var occupiedNames = existingNames.ToHashSet(StringComparer.Ordinal);
        if (target.TenantId != Guid.Empty && !TenantCatalog.IsSystemTenant(target.TenantId))
        {
            occupiedNames.UnionWith(
                await db.LogicalModels.AsNoTracking().Where(model => model.TenantId == target.TenantId)
                    .Select(model => model.Name).ToListAsync(ct));
        }

        var copiedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in sourceOverrides.Values)
        {
            if (occupiedNames.Contains(model.Name) ||
                !connections.TryGetValue(model.ConnectionId, out var connectionId) ||
                !models.TryGetValue(model.ConfiguredModelId, out var configuredModel) ||
                configuredModel.ConnectionProfileId != connectionId)
            {
                continue;
            }

            db.LogicalModelOverrides.Add(
                new LogicalModelOverrideRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = target.Id,
                    Name = model.Name,
                    CreatedAt = now,
                    ConnectionId = connectionId,
                    ConfiguredModelId = configuredModel.Id,
                    Capability = model.Capability,
                    ReasoningLevel = model.ReasoningLevel,
                    ProtocolMode = model.ProtocolMode,
                    UpdatedAt = now,
                });
            copiedNames.Add(model.Name);
        }

        if (copiedNames.Count == 0)
        {
            return;
        }

        // A new explicit assignment takes precedence over existing direct and fallback routing.
        var existingPurposes = (await db.ClientPurposeLogicalModels.AsNoTracking().Where(role => role.ClientId == target.Id)
            .Select(role => role.Purpose).ToListAsync(ct)).ToHashSet();
        var legacyPurposes = (await db.AiConnectionProfiles.AsNoTracking()
            .Where(profile => profile.ClientId == target.Id && profile.IsActive)
            .SelectMany(profile => profile.PurposeBindings.Where(binding => binding.IsEnabled))
            .Select(binding => binding.Purpose).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        bool HasDestinationRoute(AiPurpose purpose) => existingPurposes.Contains(purpose) || legacyPurposes.Contains(purpose.ToString());

        var sourceAssignments = await db.ClientPurposeLogicalModels.AsNoTracking()
            .Where(role => role.ClientId == source.Id).ToListAsync(ct);
        foreach (var role in sourceAssignments)
        {
            if (!copiedNames.Contains(role.LogicalModelName) || HasDestinationRoute(role.Purpose)
                                                             || AiPurposeFallbacks.Chain(role.Purpose).Any(HasDestinationRoute))
            {
                continue;
            }

            db.ClientPurposeLogicalModels.Add(
                new ClientPurposeLogicalModelRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = target.Id,
                    Purpose = role.Purpose,
                    LogicalModelName = role.LogicalModelName,
                    ReasoningLevel = role.ReasoningLevel,
                });
        }
    }

    private async Task CopyReviewPassesAsync(
        Guid sourceId, ClientRecord target, IReadOnlyDictionary<Guid, AiConfiguredModelRecord> copiedModels, CancellationToken ct)
    {
        var sourcePasses = await db.ClientReviewPasses.AsNoTracking().Where(pass => pass.ClientId == sourceId).ToListAsync(ct);
        var targetPasses = await db.ClientReviewPasses.Where(pass => pass.ClientId == target.Id).ToDictionaryAsync(pass => pass.Ordinal, ct);
        foreach (var pass in sourcePasses)
        {
            if (!targetPasses.Remove(pass.Ordinal, out var copy))
            {
                copy = new ClientReviewPassRecord { Id = Guid.NewGuid(), ClientId = target.Id, Ordinal = pass.Ordinal };
                db.ClientReviewPasses.Add(copy);
            }

            copy.LogicalModelName = pass.LogicalModelName;
            copy.ConfiguredModelId = await this.ResolveReviewPassModelAsync(pass, target, copiedModels, ct);
            copy.Lens = pass.Lens;
            copy.Scope = pass.Scope;
            copy.Shadow = pass.Shadow;
            copy.ReasoningLevel = pass.ReasoningLevel;
        }

        db.ClientReviewPasses.RemoveRange(targetPasses.Values);
    }

    private async Task<Guid?> ResolveReviewPassModelAsync(
        ClientReviewPassRecord pass, ClientRecord target, IReadOnlyDictionary<Guid, AiConfiguredModelRecord> copiedModels, CancellationToken ct)
    {
        if (pass.LogicalModelName is { Length: > 0 } name)
        {
            var logical = db.LogicalModelOverrides.Local.FirstOrDefault(model => model.ClientId == target.Id && model.Name == name)
                          ?? await db.LogicalModelOverrides.AsNoTracking().SingleOrDefaultAsync(model => model.ClientId == target.Id && model.Name == name, ct);
            var modelId = logical?.ConfiguredModelId;
            if (modelId is null && target.TenantId != Guid.Empty && !TenantCatalog.IsSystemTenant(target.TenantId))
            {
                modelId = await db.LogicalModels.AsNoTracking()
                    .Where(model => model.TenantId == target.TenantId && model.Name == name && model.Capability == AiOperationKind.Chat)
                    .Select(model => (Guid?)model.ConfiguredModelId).SingleOrDefaultAsync(ct);
            }

            if (logical is { Capability: not AiOperationKind.Chat } || modelId is null)
            {
                throw Conflict(
                    $"Review pass {pass.Ordinal} needs logical model '{name}'. Select its AI connection or set up the logical model on the destination.");
            }

            await this.ValidateReviewPassReasoningAsync(pass, modelId.Value, ct);
            return null;
        }

        if (pass.ConfiguredModelId is { } sourceModelId)
        {
            if (copiedModels.TryGetValue(sourceModelId, out var copiedModel) &&
                copiedModel.OperationKinds.Contains(AiOperationKind.Chat.ToString(), StringComparer.Ordinal))
            {
                return copiedModel.Id;
            }

            var sourceModel = await db.AiConfiguredModels.AsNoTracking()
                .Where(model => model.Id == sourceModelId && model.ConnectionProfile!.ClientId == pass.ClientId)
                .Select(model => new
                {
                    model.RemoteModelId,
                    model.ConnectionProfile!.ProviderKind,
                    model.ConnectionProfile.DisplayName,
                    model.ConnectionProfile.BaseUrl,
                }).SingleOrDefaultAsync(ct);
            if (sourceModel is not null)
            {
                var comparableUrl = WithoutUrlCredentials(sourceModel.BaseUrl);
                var chat = AiOperationKind.Chat.ToString();
                var matches = await db.AiConfiguredModels.AsNoTracking().Where(candidate =>
                        candidate.ConnectionProfile!.ClientId == target.Id &&
                        candidate.RemoteModelId == sourceModel.RemoteModelId &&
                        candidate.ConnectionProfile.ProviderKind == sourceModel.ProviderKind &&
                        candidate.ConnectionProfile.DisplayName == sourceModel.DisplayName &&
                        (candidate.ConnectionProfile.BaseUrl == sourceModel.BaseUrl || candidate.ConnectionProfile.BaseUrl == comparableUrl) &&
                        candidate.OperationKinds.Contains(chat))
                    .Select(model => model.Id).Take(2).ToListAsync(ct);
                if (matches.Count == 1)
                {
                    await this.ValidateReviewPassReasoningAsync(pass, matches[0], ct);
                    return matches[0];
                }
            }
        }

        throw Conflict($"Review pass {pass.Ordinal} needs an AI model on the destination. Select its AI connection or configure a matching model.");
    }

    private async Task ValidateReviewPassReasoningAsync(ClientReviewPassRecord pass, Guid modelId, CancellationToken ct)
    {
        if (ReasoningLevelSelection.Normalize(pass.ReasoningLevel) is not { } level)
        {
            return;
        }

        var model = db.AiConfiguredModels.Local.FirstOrDefault(model => model.Id == modelId)
                    ?? await db.AiConfiguredModels.AsNoTracking().SingleOrDefaultAsync(model => model.Id == modelId, ct);
        if (model is not null && ReasoningLevelSelection.Refusal(level, model.ReasoningLevels, model.RemoteModelId) is { } refusal)
        {
            throw Conflict($"Review pass {pass.Ordinal}: {refusal}");
        }
    }
}
