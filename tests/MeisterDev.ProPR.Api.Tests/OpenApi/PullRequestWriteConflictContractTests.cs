// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace MeisterDev.ProPR.Api.Tests.OpenApi;

public sealed class PullRequestWriteConflictContractTests
{
    private const string Premium = "PremiumFeatureUnavailablePayload";
    private const string ActionRefused = "PullRequestActionRefusedResponse";
    private const string CommentRefused = "PullRequestCommentRefusedResponse";

    // A write of the PR view answers 409 with its own refusal, and with the payload of an unavailable capability when the
    // license does not include pull request actions. A client generated from the document reads both payloads only when
    // the document declares both for the 409 answer.
    [Theory]
    [InlineData("/clients/{clientId}/pull-requests/view/vote", "PUT", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/merge", "POST", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/close", "POST", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/reopen", "POST", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/ready", "POST", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/draft", "POST", ActionRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/comments", "POST", CommentRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/comments/replies", "POST", CommentRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/comments/status", "PUT", CommentRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/comments/own", "PUT", CommentRefused)]
    [InlineData("/clients/{clientId}/pull-requests/view/comments/own", "DELETE", CommentRefused)]
    public void EmittedDocument_DeclaresTheRefusalOfTheWriteAndThePremiumPayloadForTheConflict(string path, string method, string refusal)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true"));
        using var scope = factory.Services.CreateScope();
        var document = scope.ServiceProvider.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths![path].Operations![new HttpMethod(method)];

        var content = operation.Responses!["409"].Content!;
        Assert.NotEmpty(content);
        Assert.All(
            content.Values, mediaType =>
                Assert.Equal(
                    [refusal, Premium],
                    mediaType.Schema!.OneOf!.Select(schema => Assert.IsType<OpenApiSchemaReference>(schema).Reference.Id)));
        Assert.Equal(refusal, Assert.IsType<OpenApiSchemaReference>(operation.Responses["403"].Content!["application/json"].Schema).Reference.Id);
    }

    // The endpoints that read the access answer with 200 and never refuse with the payload of an unavailable capability.
    [Theory]
    [InlineData("/clients/{clientId}/pull-requests/view/action-access")]
    [InlineData("/clients/{clientId}/pull-requests/view/comment-access")]
    public void EmittedDocument_DeclaresNoConflictForTheAccessReads(string path)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true"));
        using var scope = factory.Services.CreateScope();
        var document = scope.ServiceProvider.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");

        Assert.False(document.Paths![path].Operations![HttpMethod.Get].Responses!.ContainsKey("409"));
    }
}
