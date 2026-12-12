// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>The addresses to which a request may carry the credentials of a source control connection.</summary>
/// <remarks>
///     <see cref="SameOriginCredentialRedirectHandler" /> checks every redirect of a provider request against the scope
///     of a base address: the address in <see cref="RequestOption" /> when the request carries one, and otherwise the
///     scheme, host and port of the first request. An address lies within the scope when it has the scheme, host and port
///     of the base address and its path lies at or below the path of the base address. The paths are compared after
///     percent-decoding. A path with a dot segment or a backslash lies outside every scope, because a server that decodes
///     and normalizes the path can resolve it to a path outside the base path. A base address with a path limits the
///     credentials of a provider installed under a path, such as <c>https://example.com/gitlab</c>, which shares its
///     origin with other applications. ProPR stores the address of a connection without a path, and no provider client
///     sets the option, so the scope of a provider request covers the origin of its first request.
/// </remarks>
internal static class ProviderCredentialScope
{
    /// <summary>
    ///     The option of a request that carries its base address, so that the redirect handler keeps the credentials only
    ///     while a redirect stays within the scope of that address.
    /// </summary>
    public static readonly HttpRequestOptionsKey<Uri> RequestOption = new("MeisterDev.ProPR.ProviderCredentialScope");

    /// <summary>Returns whether the address lies at or below the base address.</summary>
    /// <param name="baseAddress">The base address of the connection.</param>
    /// <param name="address">The address of the request.</param>
    public static bool Contains(Uri baseAddress, Uri address)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentNullException.ThrowIfNull(address);
        if (!baseAddress.IsAbsoluteUri ||
            !address.IsAbsoluteUri ||
            !string.Equals(baseAddress.Scheme, address.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(baseAddress.IdnHost, address.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            baseAddress.Port != address.Port)
        {
            return false;
        }

        var basePath = Uri.UnescapeDataString(baseAddress.AbsolutePath).TrimEnd('/');
        var path = Uri.UnescapeDataString(address.AbsolutePath);
        if (path.Contains('\\', StringComparison.Ordinal) || path.Split('/').Any(IsDotSegment))
        {
            return false;
        }

        return path == basePath || path.StartsWith(basePath + "/", StringComparison.Ordinal);
    }

    // Some servers ignore a parameter after a semicolon in a path segment, so "..;" counts as a dot segment as well.
    private static bool IsDotSegment(string segment)
    {
        var name = segment.Split(';')[0];
        return name is "." or "..";
    }
}
