// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>
///     ProPR refuses a configured model for a use of a client: the client does not allow the model for the use any more,
///     or the model or its connection no longer meets the rules of <see cref="ChatModelRules" />. A caller answers it
///     with <see cref="ChatCodes.ModelNotAllowed" />.
/// </summary>
public sealed class ChatModelNotAllowedException : InvalidOperationException
{
    /// <summary>Creates the exception with the reason of the refusal.</summary>
    /// <param name="configuredModelId">The refused model.</param>
    /// <param name="reason">Why ProPR refuses the model.</param>
    public ChatModelNotAllowedException(Guid configuredModelId, string reason)
        : base(reason)
    {
        this.ConfiguredModelId = configuredModelId;
    }

    /// <summary>The refused model.</summary>
    public Guid ConfiguredModelId { get; }

    /// <summary>Always <see cref="ChatCodes.ModelNotAllowed" />.</summary>
    public string Code => ChatCodes.ModelNotAllowed;
}
