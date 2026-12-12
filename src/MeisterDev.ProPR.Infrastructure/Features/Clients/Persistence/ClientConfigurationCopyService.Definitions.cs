// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

public sealed partial class ClientConfigurationCopyService
{
    /// <summary>
    ///     Copies the newest version of each instruction, skill and agent that the source client owns, and takes over which
    ///     built-in skills are switched off. Between clients of one tenant, the copy also takes over which skills and agents of
    ///     the tenant are switched off.
    /// </summary>
    /// <remarks>
    ///     An instruction keeps its repositories, also when the destination does not list them. Without them, the instruction
    ///     would apply to every repository of the destination. An agent lists the copied skills. It keeps its preferred model
    ///     when the copy includes the connection of the model or when the connection belongs to the tenant of both clients.
    /// </remarks>
    private async Task CopyAiDefinitionsAsync(
        ClientRecord source,
        ClientRecord target,
        IReadOnlyDictionary<Guid, AiConfiguredModelRecord> copiedModels,
        Guid? actorUserId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var owner = new AiDefinitionOwner(target.TenantId, target.Id, target.DisplayName);
        await AiDefinitionStore.LockOwnerAsync(db, owner, ct);
        var sameTenant = source.TenantId == target.TenantId;
        var rows = await (
                from definition in db.AiDefinitions.AsNoTracking()
                join version in db.AiDefinitionVersions.AsNoTracking().Include(version => version.Files)
                    on new { definition.Id, Version = definition.CurrentVersion } equals new { Id = version.DefinitionId, version.Version }
                where definition.ClientId == source.Id
                orderby definition.SortOrder
                select new { Definition = definition, Version = version, version.Files })
            .ToListAsync(ct);
        var existing = await db.AiDefinitions.AsNoTracking().Where(definition => definition.ClientId == target.Id)
            .Select(definition => new { definition.Kind, definition.NormalizedName, definition.SortOrder })
            .ToListAsync(ct);
        if (rows.FirstOrDefault(row => existing.Any(known =>
                known.Kind == row.Definition.Kind && known.NormalizedName == row.Definition.NormalizedName)) is { } repeated)
        {
            throw Conflict($"The destination already has the {repeated.Definition.Kind} '{repeated.Definition.Name}'.");
        }

        if (rows.Any(row => row.Definition.Kind == AiDefinitionMapping.ToStored(AiDefinitionKind.Agent))
            && !await licensing.IsEnabledAsync(PremiumCapabilityKey.AiTasks, ct))
        {
            throw Conflict("The source has agents for the chat, and the license of this installation does not include the capability ai-tasks.");
        }

        var ids = rows.ToDictionary(row => row.Definition.Id, _ => Guid.NewGuid());
        var tenantSkills = sameTenant
            ? await db.AiDefinitions.Where(definition => definition.TenantId == target.TenantId && definition.ClientId == null)
                .Select(definition => definition.Id).ToListAsync(ct)
            : [];
        var tenantModels = sameTenant
            ? await db.AiConfiguredModels.Where(model => model.ConnectionProfile!.TenantId == target.TenantId)
                .Select(model => model.Id).ToListAsync(ct)
            : [];
        var last = existing.GroupBy(known => known.Kind).ToDictionary(group => group.Key, group => group.Max(known => known.SortOrder));
        foreach (var row in rows)
        {
            row.Version.Files = row.Files;
            var content = AiDefinitionMapping.ToContent(row.Version);
            if (content.Agent is { } agent)
            {
                content = content with { Agent = ForTarget(agent) };
            }

            var kind = row.Definition.Kind;
            last[kind] = last.TryGetValue(kind, out var position) ? position + 1 : 0;
            var id = ids[row.Definition.Id];
            var definition = new AiDefinitionRecord
            {
                Id = id,
                TenantId = target.TenantId,
                ClientId = target.Id,
                Kind = kind,
                Name = row.Definition.Name,
                NormalizedName = row.Definition.NormalizedName,
                Enabled = row.Definition.Enabled,
                SortOrder = last[kind],
                CurrentVersion = 1,
                CreatedAt = now,
                CreatedByUserId = actorUserId,
                UpdatedAt = now,
                UpdatedByUserId = actorUserId,
            };
            db.AiDefinitions.Add(definition);
            db.TenantAuditEntries.Add(AiDefinitionStore.CreationAudit(owner, definition, actorUserId, now));
            db.AiDefinitionVersions.Add(AiDefinitionMapping.ToVersion(id, 1, content, row.Version.EstimatedTokens, actorUserId, now));
        }

        await this.CopyAiDefinitionExclusionsAsync(source.Id, owner, sameTenant, actorUserId, now, ct);

        AiAgentSettings ForTarget(AiAgentSettings agent)
        {
            var model = agent.ConfiguredModelId is not { } modelId ? null
                : copiedModels.TryGetValue(modelId, out var copied) ? copied.Id
                : tenantModels.Contains(modelId) ? modelId
                : (Guid?)null;
            return agent with
            {
                SkillIds =
                [
                    .. agent.SkillIds.Where(skill => ids.ContainsKey(skill) || tenantSkills.Contains(skill) || BuiltInSkills.Find(skill) is not null)
                        .Select(skill => ids.GetValueOrDefault(skill, skill)),
                ],
                ConfiguredModelId = model,
                ReasoningLevel = model is null ? null : agent.ReasoningLevel,
            };
        }
    }

    private async Task CopyAiDefinitionExclusionsAsync(
        Guid sourceId,
        AiDefinitionOwner target,
        bool sameTenant,
        Guid? actorUserId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var targetId = target.ClientId!.Value;
        var excluded = await db.ClientAiDefinitionExclusions.Where(row => row.ClientId == sourceId).Select(row => row.DefinitionId).ToListAsync(ct);
        var known = await db.ClientAiDefinitionExclusions.Where(row => row.ClientId == targetId).ToListAsync(ct);
        if (!sameTenant)
        {
            // The definitions of another tenant do not exist for the destination, which keeps its own choice for its tenant.
            excluded.RemoveAll(definitionId => BuiltInSkills.Find(definitionId) is null);
            known.RemoveAll(row => BuiltInSkills.Find(row.DefinitionId) is null);
        }

        var switchedOn = known.Where(row => !excluded.Contains(row.DefinitionId)).ToList();
        var switchedOff = excluded.Except(known.Select(row => row.DefinitionId)).ToList();
        List<Guid> changedIds = [.. switchedOff, .. switchedOn.Select(row => row.DefinitionId)];
        var changed = await db.AiDefinitions.AsNoTracking()
            .Where(row => changedIds.Contains(row.Id))
            .OrderBy(row => row.Kind).ThenBy(row => row.SortOrder)
            .Select(row => new { row.Id, row.Kind, row.Name })
            .ToListAsync(ct);
        db.TenantAuditEntries.AddRange(
            changed.Select(row => AiDefinitionStore.AvailabilityAudit(
                target, row.Id, row.Kind, row.Name, false, !switchedOff.Contains(row.Id), actorUserId, now)));
        db.TenantAuditEntries.AddRange(
            from definitionId in changedIds
            let skill = BuiltInSkills.Find(definitionId)
            where skill is not null
            select AiDefinitionStore.AvailabilityAudit(
                target,
                definitionId,
                AiDefinitionMapping.ToStored(AiDefinitionKind.Skill),
                skill.Name,
                true,
                !switchedOff.Contains(definitionId),
                actorUserId,
                now));
        db.ClientAiDefinitionExclusions.RemoveRange(switchedOn);
        db.ClientAiDefinitionExclusions.AddRange(
            switchedOff.Select(definitionId => new ClientAiDefinitionExclusionRecord
            {
                ClientId = targetId,
                DefinitionId = definitionId,
                CreatedAt = now,
                CreatedByUserId = actorUserId,
            }));
    }
}
