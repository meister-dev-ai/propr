// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>
///     The work for which a client allows a configured AI model, apart from the review purposes. A client allows a
///     model for each use separately, and each use has at most one default model per client.
/// </summary>
public enum ClientAiModelUse
{
    /// <summary>The chat of the pull request hub.</summary>
    Chat = 0,

    /// <summary>
    ///     Change jobs that fix a finding. ProPR stores this use already, and no endpoint accepts it until change jobs
    ///     exist.
    /// </summary>
    Fix = 1,
}
