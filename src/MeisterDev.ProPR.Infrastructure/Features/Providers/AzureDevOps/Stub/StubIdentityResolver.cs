// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;

/// <summary>No-op identity resolver used when <c>ADO_STUB_PR=true</c>.</summary>
public sealed class StubIdentityResolver : IIdentityResolver
{
    /// <inheritdoc />
    public Task<IReadOnlyList<ResolvedIdentity>> ResolveAsync(
        string organizationUrl,
        string displayName,
        Guid clientId,
        Guid? connectionId = null,
        CancellationToken ct = default)
    {
        _ = connectionId;
        return Task.FromResult<IReadOnlyList<ResolvedIdentity>>([]);
    }
}
