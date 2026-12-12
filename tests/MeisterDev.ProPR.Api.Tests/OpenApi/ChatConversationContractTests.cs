// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace MeisterDev.ProPR.Api.Tests.OpenApi;

/// <summary>
///     The conversation endpoints answer a refusal with an error and a code, such as 403 with <c>chat_unlicensed</c>. A
///     client generated from the document reads the code only when the document declares the error response for each
///     refusal, and it builds a valid body only when the document marks the fields that the endpoints require.
/// </summary>
public sealed class ChatConversationContractTests
{
    private const string ChatError = "ChatErrorResponse";
    private const string Conversations = "/clients/{clientId}/chat/conversations";
    private const string Conversation = "/clients/{clientId}/chat/conversations/{conversationId}";
    private const string Messages = "/clients/{clientId}/chat/conversations/{conversationId}/messages";
    private const string Stop = "/clients/{clientId}/chat/conversations/{conversationId}/stop";

    [Theory]
    [InlineData(Conversations, "GET", "403,404,400")]
    [InlineData(Conversations, "POST", "403,404,400,409")]
    [InlineData(Conversation, "GET", "403,404")]
    [InlineData(Conversation, "PATCH", "403,404,400")]
    [InlineData(Conversation, "DELETE", "403,404")]
    [InlineData(Messages, "POST", "400,403,404,409,503")]
    [InlineData(Stop, "POST", "403,404")]
    public void EmittedDocument_DeclaresTheChatErrorForEachRefusalOfAConversationEndpoint(string path, string method, string statuses)
    {
        var document = Document();
        var operation = document.Paths![path].Operations![new HttpMethod(method)];

        foreach (var status in statuses.Split(','))
        {
            var content = operation.Responses![status].Content!;
            Assert.NotEmpty(content);
            Assert.All(content.Values, mediaType => Assert.Equal(ChatError, Assert.IsType<OpenApiSchemaReference>(mediaType.Schema).Reference.Id));
        }
    }

    [Theory]
    [InlineData("CreateChatConversationRequest", "kind")]
    [InlineData("ChatPullRequestReference", "provider,host,repository,number")]
    [InlineData("RenameChatConversationRequest", "title")]
    [InlineData("SendChatMessageRequest", "text")]
    [InlineData("ChatViewContext", "tab")]
    public void EmittedDocument_MarksTheFieldsThatAConversationRequestRequires(string schemaName, string fields)
    {
        var schema = Document().Components!.Schemas![schemaName];

        Assert.Equal(fields.Split(',').Order(StringComparer.Ordinal), schema.Required!.Order(StringComparer.Ordinal));
    }

    // The actions take the body as nullable, so that ProPR answers a missing body with its own message. The document still
    // requires the body, so a generated client does not send the creation, the rename or a message without one.
    [Theory]
    [InlineData(Conversations, "POST")]
    [InlineData(Conversation, "PATCH")]
    [InlineData(Messages, "POST")]
    public void EmittedDocument_RequiresTheBodyOfTheCreationTheRenameAndAMessage(string path, string method)
    {
        var operation = Document().Paths![path].Operations![new HttpMethod(method)];

        Assert.True(operation.RequestBody!.Required);
    }

    private static OpenApiDocument Document()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true"));
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
    }
}
