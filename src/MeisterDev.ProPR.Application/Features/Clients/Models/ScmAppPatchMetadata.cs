// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.


namespace MeisterDev.ProPR.Application.Features.Clients.Models;

/// <summary>Contains effective and persisted application identifier fields for patch validation.</summary>
public sealed record ScmAppPatchMetadata(
    ScmApplicationId? EffectiveAppId,
    ScmInstallationId? EffectiveInstallationId,
    ScmApplicationId? PersistedAppId,
    ScmInstallationId? PersistedInstallationId);
