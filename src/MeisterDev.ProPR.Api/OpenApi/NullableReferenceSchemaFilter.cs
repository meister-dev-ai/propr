// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Controllers;
using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Api.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MeisterDev.ProPR.Api.OpenApi;

/// <summary>
///     Preserves nullability on properties whose schemas are emitted as references.
/// </summary>
/// <remarks>
///     OpenAPI 3.0 ignores metadata beside a direct reference. Wrapping the reference in <c>allOf</c> gives the
///     property its own schema, where the OpenAPI 3.0 writer can emit <c>nullable: true</c> and generated clients
///     can represent null values.
/// </remarks>
public sealed class NullableReferenceSchemaFilter : ISchemaFilter
{
    // The budget scope is null on a review stopped by a refusal that named no cap. A hard-cap refusal relayed
    // from another replica is one such refusal. Emitted as a bare reference, the document promises a scope on
    // every budget status and the generated client types it as always present.
    private static readonly IReadOnlyDictionary<Type, string[]> NullableReferenceProperties =
        new Dictionary<Type, string[]>
        {
            [typeof(JobsController.BudgetStatusDto)] = ["scope"],
            [typeof(CreateAdminCrawlConfigRequest)] = ["provider"],
            [typeof(CreateAdminWebhookConfigRequest)] = ["provider"],
            [typeof(CreateMentionConfigRequest)] = ["provider"],
            [typeof(PullRequestHubItemResponse)] = ["author", "latestReview"],
            [typeof(PullRequestClientResponse)] = ["role", "latestReview"],

            // The reason why ProPR could not read live is null after a live read or a current copy.
            [typeof(PullRequestViewResponse)] = ["liveFailure"],
            [typeof(PullRequestViewStateResponse)] = ["liveFailure"],
            [typeof(PullRequestViewThreadsResponse)] = ["liveFailure"],

            // The action access has no token without a covering one, no readiness and no failure when ProPR did not read
            // the readiness, and no bypass outside Azure DevOps. The merge options have a squash setting on GitLab only.
            [typeof(PullRequestActionAccessResponse)] = ["token", "readiness", "readinessFailure", "bypass"],
            [typeof(PullRequestMergeOptionsResponse)] = ["squash"],

            // The answer to a vote or an action has no state and no access when ProPR could not read the pull request
            // again after the write.
            [typeof(PullRequestActionResultResponse)] = ["state", "access"],

            // A refusal carries a revision only for revision_changed and a state only for state_changed.
            [typeof(PullRequestActionRefusedResponse)] = ["revision", "state"],

            // The chat availability has no scope when the caller cannot chat, and the chat settings have none while the
            // tenant forbids chat.
            [typeof(ChatAvailability)] = ["scope"],
            [typeof(ChatSettings)] = ["scope"],

            // A general chat has no pull request, and a conversation has no last model before the first answer and no
            // running turn while no turn is queued or running. A message has a view context only when the user wrote it and
            // a usage only when the model wrote it, and the usage has no model when the model of the call is not known. The
            // agent and the skill are null when the user selected none. Only the step of a tool that prepared a comment
            // has one.
            [typeof(ChatConversationSummary)] = ["pullRequest", "lastModel", "runningTurn"],
            [typeof(ChatMessageView)] = ["viewContext", "toolOutcome", "usage", "agent", "skill", "comment"],

            // Only a comment on lines has an anchor.
            [typeof(ChatPreparedCommentView)] = ["anchor"],
            [typeof(SendChatMessageRequest)] = ["viewContext"],
            [typeof(ChatMessageUsage)] = ["model"],

            // Only an agent has agent settings.
            [typeof(AiDefinitionContent)] = ["agent"],
            [typeof(AiDefinitionContentRequest)] = ["agent"],
        };

    /// <inheritdoc />
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema objectSchema
            || objectSchema.Properties is null
            || !NullableReferenceProperties.TryGetValue(context.Type, out var propertyNames))
        {
            return;
        }

        foreach (var propertyName in propertyNames)
        {
            if (!objectSchema.Properties.TryGetValue(propertyName, out var propertySchema))
            {
                continue;
            }

            objectSchema.Properties[propertyName] = new OpenApiSchema
            {
                Type = JsonSchemaType.Null,
                AllOf = [propertySchema],
            };
        }
    }
}
