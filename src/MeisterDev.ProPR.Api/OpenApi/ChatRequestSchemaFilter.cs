// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MeisterDev.ProPR.Api.OpenApi;

/// <summary>
///     Marks the fields that the endpoints of the chat require as required and not nullable, and the bodies of the writes
///     of conversations, messages and definitions as required.
/// </summary>
/// <remarks>
///     The request records declare these fields nullable, and the actions take the body as nullable, so a request without
///     one reaches the endpoint, and ProPR answers with its own message, such as
///     <c>scope.scmScopeMode is required: all or selected.</c> Generated from the records alone, the document would describe
///     the fields and the bodies as optional, and a generated client would accept a request that the endpoint refuses.
/// </remarks>
public sealed class ChatRequestSchemaFilter : ISchemaFilter, IRequestBodyFilter
{
    private static readonly HashSet<Type> RequiredBodies =
    [
        typeof(CreateChatConversationRequest), typeof(RenameChatConversationRequest), typeof(SendChatMessageRequest),
        typeof(CreateAiDefinitionRequest), typeof(ReplaceAiDefinitionRequest), typeof(SetAiDefinitionOrderRequest),
        typeof(SetAiDefinitionAvailabilityRequest),
    ];

    private static readonly IReadOnlyDictionary<Type, string[]> RequiredProperties = new Dictionary<Type, string[]>
    {
        [typeof(ReplaceChatSettingsRequest)] = ["models", "scope"],
        [typeof(ChatScopeRequest)] = ["scmScopeMode", "proCursorSourceMode"],
        [typeof(SetConnectionChatUseRequest)] = ["allowed"],
        [typeof(CreateChatConversationRequest)] = ["kind"],
        [typeof(ChatPullRequestReference)] = ["provider", "host", "repository", "number"],
        [typeof(RenameChatConversationRequest)] = ["title"],
        [typeof(SendChatMessageRequest)] = ["text"],
        [typeof(ChatViewContext)] = ["tab"],
        [typeof(CreateAiDefinitionRequest)] = ["kind", "content"],
        [typeof(ReplaceAiDefinitionRequest)] = ["version", "content"],
        [typeof(SetAiDefinitionOrderRequest)] = ["kind", "definitionIds"],
        [typeof(SetAiDefinitionAvailabilityRequest)] = ["available"],
        [typeof(AiDefinitionContentRequest)] = ["name"],
        [typeof(AiAgentSettingsRequest)] = ["toolGroups", "skillMode"],
        [typeof(AiDefinitionFile)] = ["path", "text"],
    };

    /// <inheritdoc />
    public void Apply(IOpenApiRequestBody requestBody, RequestBodyFilterContext context)
    {
        if (requestBody is OpenApiRequestBody body && context.BodyParameterDescription?.Type is { } type && RequiredBodies.Contains(type))
        {
            body.Required = true;
        }
    }

    /// <inheritdoc />
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (!RequiredProperties.TryGetValue(context.Type, out var propertyNames)
            || schema is not OpenApiSchema { Properties: not null } request)
        {
            return;
        }

        request.Required ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var propertyName in propertyNames)
        {
            request.Required.Add(propertyName);

            // A referenced schema, such as a scope mode, carries no nullability of its own.
            if (request.Properties.TryGetValue(propertyName, out var property) && property is OpenApiSchema { Type: { } type } inline)
            {
                inline.Type = type & ~JsonSchemaType.Null;
            }
        }
    }
}
