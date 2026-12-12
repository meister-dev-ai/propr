// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>
///     The columns shared by a logical-model tenant-catalog entry and a per-client override: the mapping to a concrete
///     connection + configured model plus the execution settings carried on the mapping. Scope keys (tenant id vs
///     client id) are the only difference between the two records and are therefore not part of this contract.
/// </summary>
public interface ILogicalModelMapping
{
    /// <summary>Surrogate identity of the row.</summary>
    Guid Id { get; }

    /// <summary>The role name selected by a pass or purpose. Unique within its scope.</summary>
    string Name { get; }

    /// <summary>Whether this logical model is a chat or an embedding model.</summary>
    AiOperationKind Capability { get; }

    /// <summary>The connection profile the role maps to.</summary>
    Guid ConnectionId { get; }

    /// <summary>The configured model under that connection the role maps to.</summary>
    Guid ConfiguredModelId { get; }

    /// <summary>
    ///     Reasoning level of the logical model for every use that sets no level of its own, or null when the logical
    ///     model leaves it to the default level of its configured model.
    /// </summary>
    string? ReasoningLevel { get; }

    /// <summary>
    ///     Protocol mode carried on the mapping (single source of truth), as the name it is stored under.
    /// </summary>
    /// <remarks>
    ///     The name rather than an enum member, matching the two other locations that store a protocol mode. A
    ///     protocol mode is supplied by the family that speaks it, so a stored value can name a shape this build has
    ///     no member for, and a property typed as the enum would have nowhere to put one.
    /// </remarks>
    string ProtocolMode { get; }
}
