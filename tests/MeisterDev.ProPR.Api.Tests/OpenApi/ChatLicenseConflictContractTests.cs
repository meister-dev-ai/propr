// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace MeisterDev.ProPR.Api.Tests.OpenApi;

/// <summary>
///     The writes of the chat settings answer 409 with the payload of an unavailable capability when the license does not
///     include <c>ai-chat</c>. A client generated from the document reads that answer only when the document declares the
///     payload for the 409 answer of each write.
/// </summary>
public sealed class ChatLicenseConflictContractTests
{
    private const string Premium = "PremiumFeatureUnavailablePayload";
    private const string TenantRefused = "TenantErrorResponse";

    [Theory]
    [InlineData("/clients/{clientId}/chat/settings", "PUT")]
    [InlineData("/tenants/{tenantId}/ai-connections/{connectionId}/chat-use", "PUT")]
    [InlineData("/clients/{clientId}/ai-definitions", "POST")]
    [InlineData("/tenants/{tenantId}/ai-definitions/{definitionId}", "DELETE")]
    public void EmittedDocument_DeclaresThePremiumPayloadForTheConflictOfAChatWrite(string path, string method)
    {
        var operation = Operation(path, new HttpMethod(method));

        var content = operation.Responses!["409"].Content!;
        Assert.NotEmpty(content);
        Assert.All(content.Values, mediaType => Assert.Equal(Premium, Assert.IsType<OpenApiSchemaReference>(mediaType.Schema).Reference.Id));
    }

    // The patch of a tenant answers 409 with its own refusal for the System tenant, and with the payload of an unavailable
    // capability for the chat fields and the budget fields. The order of the alternatives carries no meaning in oneOf, so
    // the test compares them sorted.
    [Fact]
    public void EmittedDocument_DeclaresTheRefusalOfTheTenantAndThePremiumPayloadForTheConflictOfATenantPatch()
    {
        var operation = Operation("/admin/tenants/{tenantId}", HttpMethod.Patch);

        var content = operation.Responses!["409"].Content!;
        Assert.NotEmpty(content);
        Assert.All(
            content.Values, mediaType =>
                Assert.Equal(
                    new[] { TenantRefused, Premium }.Order(StringComparer.Ordinal),
                    mediaType.Schema!.OneOf!
                        .Select(schema => Assert.IsType<OpenApiSchemaReference>(schema).Reference.Id)
                        .Order(StringComparer.Ordinal)));
    }

    private static OpenApiOperation Operation(string path, HttpMethod method)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true"));
        using var scope = factory.Services.CreateScope();
        var document = scope.ServiceProvider.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        return document.Paths![path].Operations![method];
    }
}
