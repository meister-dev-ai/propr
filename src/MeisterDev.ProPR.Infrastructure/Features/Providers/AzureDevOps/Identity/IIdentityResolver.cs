// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;

/// <summary>Resolves Azure DevOps VSS identity IDs by display name.</summary>
public interface IIdentityResolver
{
    /// <summary>
    ///     Searches for identities in the given ADO organisation whose display name matches
    ///     <paramref name="displayName" />.  Returns all matches so the caller can disambiguate.
    /// </summary>
    Task<IReadOnlyList<ResolvedIdentity>> ResolveAsync(
        string organizationUrl,
        string displayName,
        Guid clientId,
        Guid? connectionId = null,
        CancellationToken ct = default);
}

/// <summary>A resolved ADO identity.</summary>
/// <param name="Id">VSS identity GUID — use this as <c>reviewerId</c> in crawl configurations.</param>
/// <param name="DisplayName">Human-readable display name.</param>
public sealed record ResolvedIdentity(Guid Id, string DisplayName);
