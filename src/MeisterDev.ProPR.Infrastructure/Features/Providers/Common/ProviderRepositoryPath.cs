// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Tells an <c>owner/name</c> pair apart from a provider-native repository identifier.
/// </summary>
/// <remarks>
///     Guided selection stores a repository by its numeric id, which survives a rename, so a caller holding
///     that id has to look the pair up before addressing an API that is written in terms of it. A caller that
///     assembles a pair out of parts it happens to have instead can produce something shaped like a path and
///     addressed at nothing.
/// </remarks>
internal static class ProviderRepositoryPath
{
    /// <summary>Reports whether a value is already an <c>owner/name</c> pair.</summary>
    internal static bool LooksLikeOwnerAndName(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
               && value.Contains('/', StringComparison.Ordinal)
               && value.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2;
    }

    /// <summary>Reports whether a repository holds its numeric id where the name belongs.</summary>
    /// <remarks>
    ///     A discussion target stores only the id of the repository, so a repository rebuilt from it has no name. An API
    ///     that addresses pull requests by owner and name needs the name, which the provider returns for the id.
    /// </remarks>
    internal static bool HoldsTheIdAsItsName(RepositoryRef repository)
    {
        var id = repository.ExternalRepositoryId;
        return id.All(char.IsAsciiDigit) && string.Equals(
            repository.ProjectPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(), id, StringComparison.Ordinal);
    }
}
