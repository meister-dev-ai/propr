// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Api.Features.Crawling.Configuration.Controllers;
using MeisterDev.ProPR.Api.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Chat;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MeisterDev.ProPR.Api.Tests.OpenApi;

public sealed class NullableReferenceOpenApiTests
{
    [Fact]
    public void PolicyPatchSchema_RequiresNonNullableArraysAndAllowsEmptyAll()
    {
        var repository = new SchemaRepository();
        var generator = new SchemaGenerator(
            new SchemaGeneratorOptions(),
            new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        generator.GenerateSchema(typeof(UpdateClientReviewTargetPolicyRequest), repository);
        var schema = repository.Schemas[nameof(UpdateClientReviewTargetPolicyRequest)];
        Assert.Contains("connectionId", schema.Required!);
        foreach (var propertyName in new[] { "expectedTargetBranchPatterns", "targetBranchPatterns" })
        {
            Assert.Contains(propertyName, schema.Required!);
            using var document = JsonDocument.Parse(SerializeAsV3(schema.Properties![propertyName]));
            Assert.False(document.RootElement.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean());
            Assert.False(document.RootElement.TryGetProperty("minItems", out var minimum) && minimum.GetInt32() > 0);
        }

        var request = new UpdateClientReviewTargetPolicyRequest(Guid.NewGuid(), [], []);
        Assert.True(
            System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                request,
                new System.ComponentModel.DataAnnotations.ValidationContext(request), null, true));
    }

    // The scope is null on a review stopped by a refusal that named no cap. Emitted as a bare reference, the
    // document promises a scope on every budget status and the generated client types it as always present.
    [Theory]
    [InlineData(typeof(JobsController.BudgetStatusDto), "scope", "BudgetScopeKind")]
    [InlineData(typeof(CreateAdminCrawlConfigRequest), "provider", "ScmProvider")]
    [InlineData(typeof(CreateAdminWebhookConfigRequest), "provider", "WebhookProviderType")]
    [InlineData(typeof(CreateMentionConfigRequest), "provider", "ScmProvider")]
    [InlineData(typeof(PullRequestViewResponse), "liveFailure", "PullRequestViewLiveFailure")]
    [InlineData(typeof(PullRequestViewStateResponse), "liveFailure", "PullRequestViewLiveFailure")]
    [InlineData(typeof(PullRequestViewThreadsResponse), "liveFailure", "PullRequestViewLiveFailure")]
    [InlineData(typeof(PullRequestActionAccessResponse), "bypass", "PullRequestBypassResponse")]
    [InlineData(typeof(PullRequestActionResultResponse), "state", "PullRequestViewStateResponse")]
    [InlineData(typeof(PullRequestActionResultResponse), "access", "PullRequestActionAccessResponse")]
    [InlineData(typeof(PullRequestActionRefusedResponse), "revision", "PullRequestViewRevisionResponse")]
    [InlineData(typeof(PullRequestActionRefusedResponse), "state", "CodeReviewState")]
    [InlineData(typeof(ChatAvailability), "scope", "ChatScopeSummary")]
    [InlineData(typeof(ChatSettings), "scope", "ChatScopeSelection")]
    [InlineData(typeof(ChatConversationSummary), "pullRequest", "ChatPullRequest")]
    [InlineData(typeof(ChatConversationSummary), "lastModel", "ChatModelReference")]
    [InlineData(typeof(ChatConversationSummary), "runningTurn", "ChatActiveTurn")]
    [InlineData(typeof(ChatMessageView), "viewContext", "ChatViewContext")]
    [InlineData(typeof(ChatMessageView), "toolOutcome", "ChatToolOutcome")]
    [InlineData(typeof(SendChatMessageRequest), "viewContext", "ChatViewContext")]
    [InlineData(typeof(ChatMessageView), "usage", "ChatMessageUsage")]
    [InlineData(typeof(ChatMessageUsage), "model", "ChatModelReference")]
    public void Filter_WrapsTheNullableReferencedPropertyInANullableAllOf(
        Type dtoType,
        string propertyName,
        string referencedSchemaName)
    {
        var repository = new SchemaRepository();
        var generator = new SchemaGenerator(
            new SchemaGeneratorOptions { SchemaFilters = { new NullableReferenceSchemaFilter() } },
            new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        generator.GenerateSchema(dtoType, repository);

        var dtoSchema = Assert.IsType<OpenApiSchema>(repository.Schemas[dtoType.Name]);
        var property = Assert.IsType<OpenApiSchema>(dtoSchema.Properties?[propertyName]);

        using var document = JsonDocument.Parse(SerializeAsV3(property));
        Assert.True(document.RootElement.GetProperty("nullable").GetBoolean());

        var allOf = Assert.Single(document.RootElement.GetProperty("allOf").EnumerateArray());
        Assert.Equal($"#/components/schemas/{referencedSchemaName}", allOf.GetProperty("$ref").GetString());
    }

    // The filter wraps the properties that it names, so a nullable property added to a view of a conversation without an
    // entry would reach the generated client as an object that is always present. Every nullable property of these views
    // that the generator emits as a reference is therefore named.
    [Fact]
    public void Filter_NamesEveryNullableReferenceOfTheConversationViews()
    {
        var repository = new SchemaRepository();
        var generator = new SchemaGenerator(
            new SchemaGeneratorOptions { SchemaFilters = { new NullableReferenceSchemaFilter() } },
            new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var nullability = new NullabilityInfoContext();
        var bareReferences = new List<string>();

        foreach (var type in new[]
                 {
                     typeof(ChatConversationDetail), typeof(ChatConversationSummary), typeof(ChatMessageView), typeof(ChatPreparedCommentView),
                     typeof(ChatMessageUsage)
                 })
        {
            generator.GenerateSchema(type, repository);
            var schema = Assert.IsType<OpenApiSchema>(repository.Schemas[type.Name]);
            foreach (var property in type.GetProperties())
            {
                if (nullability.Create(property).ReadState != NullabilityState.Nullable)
                {
                    continue;
                }

                var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                using var document = JsonDocument.Parse(SerializeAsV3(schema.Properties![name]));
                if (document.RootElement.TryGetProperty("$ref", out _))
                {
                    bareReferences.Add($"{type.Name}.{name}");
                }
            }
        }

        Assert.Empty(bareReferences);
    }

    // The properties the filter leaves alone keep the schema the generator produced, so a cap kind the API
    // always sends is not documented as optional.
    [Fact]
    public void Filter_LeavesAPropertyItDoesNotNameUntouched()
    {
        var repository = new SchemaRepository();
        var generator = new SchemaGenerator(
            new SchemaGeneratorOptions { SchemaFilters = { new NullableReferenceSchemaFilter() } },
            new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        generator.GenerateSchema(typeof(JobsController.BudgetStatusDto), repository);

        var dtoSchema = Assert.IsType<OpenApiSchema>(repository.Schemas[nameof(JobsController.BudgetStatusDto)]);
        var property = dtoSchema.Properties?["capKind"];

        using var document = JsonDocument.Parse(SerializeAsV3(property!));
        Assert.False(document.RootElement.TryGetProperty("nullable", out _));
        Assert.Equal("#/components/schemas/BudgetCapKind", document.RootElement.GetProperty("$ref").GetString());
    }

    // The endpoints refuse a body without these fields. The document marks them as required and not nullable, so the
    // generated client refuses such a body as well; the lists of the scope stay optional, because a missing list counts
    // as empty.
    [Fact]
    public void ChatRequestFilter_MarksTheFieldsThatTheChatEndpointsRequire()
    {
        var repository = new SchemaRepository();
        var generator = new SchemaGenerator(
            new SchemaGeneratorOptions { SchemaFilters = { new ChatRequestSchemaFilter() } },
            new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        generator.GenerateSchema(typeof(ReplaceChatSettingsRequest), repository);
        generator.GenerateSchema(typeof(SetConnectionChatUseRequest), repository);

        foreach (var (schemaName, required) in new[]
                 {
                     (nameof(ReplaceChatSettingsRequest), new[] { "models", "scope" }),
                     (nameof(ChatScopeRequest), new[] { "scmScopeMode", "proCursorSourceMode" }),
                     (nameof(SetConnectionChatUseRequest), new[] { "allowed" }),
                 })
        {
            var schema = Assert.IsType<OpenApiSchema>(repository.Schemas[schemaName]);
            Assert.Equal(required.Order(StringComparer.Ordinal), schema.Required!.Order(StringComparer.Ordinal));
            foreach (var propertyName in required)
            {
                using var document = JsonDocument.Parse(SerializeAsV3(schema.Properties![propertyName]));
                Assert.False(document.RootElement.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean(), $"{schemaName}.{propertyName}");
            }
        }
    }

    private static string SerializeAsV3(IOpenApiSchema schema)
    {
        using var buffer = new StringWriter(CultureInfo.InvariantCulture);
        schema.SerializeAsV3(new OpenApiJsonWriter(buffer));
        return buffer.ToString();
    }
}
