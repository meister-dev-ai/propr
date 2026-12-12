// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.Ai.Providers.Enums;

/// <summary>
///     Supported AI operation categories.
/// </summary>
public enum AiOperationKind
{
    /// <summary>Chat or response generation.</summary>
    Chat = 0,

    /// <summary>Embedding generation.</summary>
    Embedding = 1,
}
