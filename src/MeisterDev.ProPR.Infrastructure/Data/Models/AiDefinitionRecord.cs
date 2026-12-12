// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>An instruction, a skill or an agent for the chat, owned by a tenant or by a client.</summary>
public sealed class AiDefinitionRecord
{
    public Guid Id { get; set; }

    /// <summary>The tenant that owns the definition, or the tenant of the client that owns it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The client that owns the definition, or null for a definition of the tenant.</summary>
    public Guid? ClientId { get; set; }

    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>The name in lower case, by which the name is unique per owner and kind.</summary>
    public string NormalizedName { get; set; } = string.Empty;

    public bool Enabled { get; set; }
    public int SortOrder { get; set; }
    public int CurrentVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedByUserId { get; set; }

    public TenantRecord? Tenant { get; set; }
    public ClientRecord? Client { get; set; }
}
