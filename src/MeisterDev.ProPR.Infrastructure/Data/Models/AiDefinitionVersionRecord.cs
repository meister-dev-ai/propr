// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>A saved version of a definition. A save adds a row and changes no earlier one.</summary>
public sealed class AiDefinitionVersionRecord
{
    public Guid DefinitionId { get; set; }
    public int Version { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    /// <summary>The repositories of an instruction or the settings of an agent as JSON.</summary>
    public string SettingsJson { get; set; } = "{}";

    public int EstimatedTokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }

    public AiDefinitionRecord? Definition { get; set; }
    public List<AiDefinitionFileRecord> Files { get; set; } = [];
}

/// <summary>A text file of a version of a skill.</summary>
public sealed class AiDefinitionFileRecord
{
    public Guid DefinitionId { get; set; }
    public int Version { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

/// <summary>A built-in skill, or a skill or an agent of the tenant, that a client administrator switched off for the client.</summary>
public sealed class ClientAiDefinitionExclusionRecord
{
    public Guid ClientId { get; set; }
    public Guid DefinitionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }

    public ClientRecord? Client { get; set; }
}
