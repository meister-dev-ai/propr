// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>
///     ProPR refuses a chat runtime because the licensed capability <c>ai-chat</c> is unavailable. A caller answers it with
///     <see cref="ChatCodes.ChatUnlicensed" /> and the message of the exception.
/// </summary>
public sealed class ChatUnlicensedException : InvalidOperationException
{
    /// <summary>Creates the exception with the message of the capability.</summary>
    /// <param name="message">Why the capability is unavailable, as the licensing service reports it.</param>
    public ChatUnlicensedException(string message)
        : base(message)
    {
    }

    /// <summary>Always <see cref="ChatCodes.ChatUnlicensed" />.</summary>
    public string Code => ChatCodes.ChatUnlicensed;
}
