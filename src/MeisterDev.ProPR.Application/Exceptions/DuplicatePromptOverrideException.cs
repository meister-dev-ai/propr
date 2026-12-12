// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Exceptions;

/// <summary>
///     Thrown when a prompt override with the same client/scope/prompt-key combination already exists.
/// </summary>
public sealed class DuplicatePromptOverrideException : Exception
{
    /// <inheritdoc />
    public DuplicatePromptOverrideException()
        : base("A prompt override with this scope and key already exists.")
    {
    }
}
