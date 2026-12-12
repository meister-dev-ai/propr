// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;

/// <summary>
///     Indirect reference from portable configuration to a protected runtime value.
/// </summary>
public sealed record ProtectedValueReference(
    string ReferenceName,
    string ConfigurationKey,
    string? Purpose = null);
