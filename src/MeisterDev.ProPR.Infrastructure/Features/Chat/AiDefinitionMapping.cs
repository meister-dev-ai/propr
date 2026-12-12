// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Infrastructure.Data.Models;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Converts definitions between the rows of the database and the models of the application.</summary>
internal static class AiDefinitionMapping
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string ToStored(AiDefinitionKind kind) => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString());

    public static AiDefinitionKind ToKind(string stored) => Enum.Parse<AiDefinitionKind>(stored, ignoreCase: true);

    public static string Normalize(string name) => name.ToLowerInvariant();

    public static AiDefinitionContent ToContent(AiDefinitionVersionRecord version)
    {
        var settings = JsonSerializer.Deserialize<Settings>(version.SettingsJson, Json);
        return new AiDefinitionContent(
            version.Name,
            version.Description,
            version.Text,
            settings?.Repositories ?? [],
            settings?.Agent,
            [.. version.Files.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => new AiDefinitionFile(file.Path, file.Text))]);
    }

    public static AiDefinitionVersionRecord ToVersion(
        Guid definitionId,
        int version,
        AiDefinitionContent content,
        int estimatedTokens,
        Guid? actorUserId,
        DateTimeOffset now) =>
        new()
        {
            DefinitionId = definitionId,
            Version = version,
            Name = content.Name,
            Description = content.Description,
            Text = content.Text,
            SettingsJson = JsonSerializer.Serialize(new Settings(content.Repositories.Count == 0 ? null : content.Repositories, content.Agent), Json),
            EstimatedTokens = estimatedTokens,
            CreatedAt = now,
            CreatedByUserId = actorUserId,
            Files =
            [
                .. content.Files.Select(file => new AiDefinitionFileRecord
                {
                    DefinitionId = definitionId,
                    Version = version,
                    Path = file.Path,
                    Text = file.Text,
                }),
            ],
        };

    /// <summary>The versions that a turn uses as the column <c>chat_turns.definitions_json</c> stores them.</summary>
    public static string? ToStored(ChatTurnDefinitions? definitions) => definitions is null ? null : JsonSerializer.Serialize(definitions, Json);

    public static ChatTurnDefinitions? ToTurnDefinitions(string? stored) =>
        stored is null ? null : JsonSerializer.Deserialize<ChatTurnDefinitions>(stored, Json);

    /// <summary>Whether both contents are equal. The records hold lists, which compare by reference, so the texts are compared as JSON.</summary>
    public static bool SameContent(AiDefinitionContent left, AiDefinitionContent right) =>
        JsonSerializer.Serialize(left, Json) == JsonSerializer.Serialize(right, Json);

    private sealed record Settings(IReadOnlyList<ChatRepository>? Repositories, AiAgentSettings? Agent);
}
