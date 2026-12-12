// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Resolves protected runtime values referenced by an evaluation configuration.
/// </summary>
public interface IProtectedValueResolver
{
    /// <summary>
    ///     Resolves the supplied protected-value references.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        IReadOnlyList<ProtectedValueReference> references,
        CancellationToken cancellationToken = default);
}
