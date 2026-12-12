// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.ProCursor.Contracts.Sources;

namespace MeisterDev.ProPR.ProCursor.Contracts.Sources;

/// <summary>
///     Transport shape for a provider-aware canonical source reference.
/// </summary>
public sealed record CanonicalSourceReferenceDto(string Provider, string Value);
