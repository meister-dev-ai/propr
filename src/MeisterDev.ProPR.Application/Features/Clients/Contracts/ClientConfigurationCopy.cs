// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json.Serialization;

namespace MeisterDev.ProPR.Application.Features.Clients.Contracts;

public sealed record ClientConfigurationCopyRequest(
    [property: JsonRequired] Guid SourceClientId,
    bool ClientSettings = false,
    bool ScmConnections = false,
    bool AiConnections = false,
    bool BudgetSettings = false,
    bool ProCursorSettings = false,
    bool CodeInsightsSettings = false,
    IReadOnlyList<Guid>? ScmConnectionIds = null,
    IReadOnlyList<Guid>? AiConnectionIds = null,
    bool AiDefinitions = false);

public sealed record ClientConfigurationSource(Guid Id, string DisplayName, string? TenantDisplayName);

public sealed record ClientConfigurationConnection(Guid Id, string DisplayName, string Provider);

public sealed record ClientConfigurationSourceConnections(
    IReadOnlyList<ClientConfigurationConnection> ScmConnections,
    IReadOnlyList<ClientConfigurationConnection> AiConnections);

public sealed record ClientConfigurationCopyAccess(bool IsPlatformAdmin, Guid[] TenantIds, Guid[] ClientIds, Guid? ActorUserId);

public enum ClientConfigurationCopyError
{
    None,
    NotFound,
    InvalidSelection,
    Conflict,
}

public sealed record ClientConfigurationCopyResult(
    ClientConfigurationCopyError Error = ClientConfigurationCopyError.None,
    string? Message = null);

public interface IClientConfigurationCopyService
{
    Task<IReadOnlyList<ClientConfigurationSource>?> ListSourcesAsync(Guid clientId, ClientConfigurationCopyAccess access, CancellationToken ct);

    Task<ClientConfigurationSourceConnections?> GetSourceConnectionsAsync(
        Guid clientId, Guid sourceClientId, ClientConfigurationCopyAccess access, CancellationToken ct);

    Task<ClientConfigurationCopyResult> CopyAsync(
        Guid clientId, ClientConfigurationCopyRequest request, ClientConfigurationCopyAccess access, CancellationToken ct);
}
