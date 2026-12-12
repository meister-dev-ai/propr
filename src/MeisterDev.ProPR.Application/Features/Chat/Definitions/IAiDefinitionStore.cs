// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>Stores the instructions, skills and agents of the tenants and clients with their versions.</summary>
public interface IAiDefinitionStore
{
    /// <summary>Returns the tenant as an owner of definitions, or null when it does not exist.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AiDefinitionOwner?> FindTenantAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Returns the client as an owner of definitions, or null when it does not exist.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AiDefinitionOwner?> FindClientAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns the definitions of a tenant, or those of a client together with those of its tenant.</summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<AiDefinitionSummary>> ListAsync(AiDefinitionOwner owner, CancellationToken ct = default);

    /// <summary>
    ///     Returns a definition of the owner, for a client also one of its tenant, or null when neither owns a definition with
    ///     this identifier.
    /// </summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AiDefinition?> FindAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct = default);

    /// <summary>Returns the saved versions of a definition, the newest first.</summary>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<AiDefinitionVersionSummary>> ListVersionsAsync(Guid definitionId, CancellationToken ct = default);

    /// <summary>Returns the content of a saved version, or null when the version does not exist.</summary>
    /// <param name="definitionId">The definition.</param>
    /// <param name="version">The number of the version.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AiDefinitionContent?> FindVersionAsync(Guid definitionId, int version, CancellationToken ct = default);

    /// <summary>Returns the definitions that a client administrator switched off for the client.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlySet<Guid>> ListExcludedAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns the saved versions that exist, without their files and in any order.</summary>
    /// <param name="references">The versions.</param>
    /// <param name="withText">Whether the answer holds the texts. Without them, the text of every version is empty.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<AiDefinitionVersion>> ReadVersionsAsync(
        IReadOnlyList<AiDefinitionVersionReference> references,
        bool withText,
        CancellationToken ct = default);

    /// <summary>Returns the paths of the files of a saved version, ordered by path.</summary>
    /// <param name="reference">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<string>> ListFilePathsAsync(AiDefinitionVersionReference reference, CancellationToken ct = default);

    /// <summary>Returns the text of a file of a saved version, or null when the version has no such file.</summary>
    /// <param name="reference">The version.</param>
    /// <param name="path">The path of the file.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<string?> ReadFileAsync(AiDefinitionVersionReference reference, string path, CancellationToken ct = default);

    /// <summary>Stores a new definition as the last of its kind and writes the audit entry.</summary>
    /// <param name="write">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The identifier, or the outcome <see cref="AiDefinitionWriteOutcome.NameTaken" /> without one.</returns>
    Task<(AiDefinitionWriteOutcome Outcome, Guid? DefinitionId)> CreateAsync(AiDefinitionWrite write, CancellationToken ct = default);

    /// <summary>
    ///     Replaces a definition of the owner and writes the audit entry. A changed content becomes a new version. A change
    ///     of <see cref="AiDefinitionWrite.Enabled" /> alone adds no version.
    /// </summary>
    /// <param name="definitionId">The definition.</param>
    /// <param name="baseVersion">The version that the caller read. ProPR refuses the replacement when a newer one exists.</param>
    /// <param name="write">The new content.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AiDefinitionWriteOutcome> ReplaceAsync(Guid definitionId, int baseVersion, AiDefinitionWrite write, CancellationToken ct = default);

    /// <summary>Deletes a definition of the owner with its versions and writes the audit entry. Returns false when it does not exist.</summary>
    /// <param name="owner">The tenant or the client that owns the definition.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="actorUserId">The user who deletes it, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> DeleteAsync(AiDefinitionOwner owner, Guid definitionId, Guid? actorUserId, CancellationToken ct = default);

    /// <summary>
    ///     Sets the order of the definitions of one kind that the owner holds. Returns false without a change when the list is
    ///     not exactly the stored definitions of the kind.
    /// </summary>
    /// <param name="owner">The tenant or the client that owns the definitions.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="definitionIds">The definitions in their new order.</param>
    /// <param name="actorUserId">The user who changes the order, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> SetOrderAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        IReadOnlyList<Guid> definitionIds,
        Guid? actorUserId,
        CancellationToken ct = default);

    /// <summary>
    ///     Switches a built-in skill, or a skill or an agent of the tenant, on or off for a client and writes an audit entry when
    ///     the value changes. Returns <see langword="false" /> when the tenant no longer has the definition.
    /// </summary>
    /// <param name="client">The client.</param>
    /// <param name="definition">The definition.</param>
    /// <param name="available">Whether the client can use the definition.</param>
    /// <param name="actorUserId">The user who changes the availability, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> SetAvailabilityAsync(
        AiDefinitionOwner client,
        AiDefinitionSummary definition,
        bool available,
        Guid? actorUserId,
        CancellationToken ct = default);
}

/// <summary>A definition that ProPR stores.</summary>
/// <param name="Owner">The tenant or the client that owns it.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Enabled">
///     Whether the definition is in use. Null keeps the stored value, and a new definition is then in use.
/// </param>
/// <param name="Content">The checked content.</param>
/// <param name="EstimatedTokens">The estimated tokens of the text.</param>
/// <param name="ActorUserId">The user who saves it, or null.</param>
public sealed record AiDefinitionWrite(
    AiDefinitionOwner Owner,
    AiDefinitionKind Kind,
    bool? Enabled,
    AiDefinitionContent Content,
    int EstimatedTokens,
    Guid? ActorUserId);
