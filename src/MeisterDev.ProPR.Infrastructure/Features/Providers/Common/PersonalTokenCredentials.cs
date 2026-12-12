// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Helpers that let the provider adapters check a personal token with their connection code.</summary>
internal static class PersonalTokenCredentials
{
    /// <summary>
    ///     Describes a personal token as a connection credential, so a provider's verifier and discovery code read it
    ///     the way they read a client connection. The description belongs to no client and no stored connection.
    /// </summary>
    /// <param name="host">The host the token is used for.</param>
    /// <param name="token">The token.</param>
    public static ClientScmConnectionCredentialDto Describe(ProviderHostRef host, string token) =>
        new(
            Guid.Empty,
            Guid.Empty,
            host.Provider,
            host.HostBaseUrl,
            ScmAuthenticationKind.PersonalAccessToken,
            "personal token",
            token,
            true);

    /// <summary>
    ///     Reads the owner or group path from an organization scope. A client stores an organization as an address
    ///     below its host, for example <c>https://git.example.com/acme</c>; the provider APIs expect <c>acme</c>.
    /// </summary>
    /// <param name="host">The host of the scope.</param>
    /// <param name="scopePath">The organization scope.</param>
    public static string ReadOwner(ProviderHostRef host, string scopePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePath);
        var trimmed = scopePath.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var scopeUri))
        {
            return trimmed.Trim('/');
        }

        var hostPath = new Uri(host.HostBaseUrl).AbsolutePath.TrimEnd('/');
        var path = Uri.UnescapeDataString(scopeUri.AbsolutePath);
        if (hostPath.Length > 0 && path.StartsWith(hostPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            path = path[hostPath.Length..];
        }

        var owner = path.Trim('/');
        return owner.Length > 0
            ? owner
            : throw new InvalidOperationException("The organization scope names no owner.");
    }

    /// <summary>Describes a discovered repository for a personal token.</summary>
    public static PersonalScmRepository ToRepository(RepositoryRef repository) =>
        new(repository.ExternalRepositoryId, repository.ProjectPath, repository.RepositoryName);

    /// <summary>
    ///     Describes the discovered repositories whose path lies below the owner or group of the scope, nested groups
    ///     included. A token is stored for one organization and covers only its repositories, but the listing of the
    ///     authenticated account's own repositories also returns repositories of other owners on which the account
    ///     collaborates.
    /// </summary>
    /// <param name="owner">The owner or group path, as <see cref="ReadOwner" /> returns it.</param>
    /// <param name="repositories">The discovered repositories.</param>
    public static IReadOnlyList<PersonalScmRepository> ToRepositoriesOf(string owner, IEnumerable<RepositoryRef> repositories)
    {
        var prefix = owner.Trim('/') + "/";
        return repositories
            .Where(repository => repository.ProjectPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(ToRepository)
            .ToList();
    }
}
