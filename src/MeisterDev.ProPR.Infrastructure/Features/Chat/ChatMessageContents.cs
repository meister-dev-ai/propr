// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Reads and writes the encrypted content of a chat message, which is JSON under the purpose of the owner.</summary>
internal static class ChatMessageContents
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Encrypts the content of a message.</summary>
    public static string Protect(ISecretProtectionCodec codec, ChatMessageContent content, Guid userId) =>
        codec.Protect(JsonSerializer.Serialize(content, Json), ChatConversationProtection.Purpose(userId));

    /// <summary>Decrypts the content of a message. Content that the key ring cannot decrypt any more reads as empty.</summary>
    public static ChatMessageContent Read(ISecretProtectionCodec codec, string contentProtected, Guid userId)
    {
        try
        {
            return JsonSerializer.Deserialize<ChatMessageContent>(codec.Unprotect(contentProtected, ChatConversationProtection.Purpose(userId)), Json) ??
                   new ChatMessageContent();
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return new ChatMessageContent();
        }
    }
}
