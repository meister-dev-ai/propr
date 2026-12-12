// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Reports that a provider answered 404 to a repository listing that has to be complete.
/// </summary>
/// <remarks>
///     The organization and group endpoints answer 404 for the name of a user account. The check of a personal token
///     catches this exception to list the repositories of the user instead. Every other caller treats it as the
///     <see cref="InvalidOperationException" /> it derives from.
/// </remarks>
internal sealed class ProviderScopeNotFoundException : InvalidOperationException
{
    public ProviderScopeNotFoundException()
    {
    }

    public ProviderScopeNotFoundException(string message)
        : base(message)
    {
    }

    public ProviderScopeNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
