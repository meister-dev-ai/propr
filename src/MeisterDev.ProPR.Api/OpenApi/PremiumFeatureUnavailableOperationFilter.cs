// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using MeisterDev.ProPR.Api.Features.Licensing;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MeisterDev.ProPR.Api.OpenApi;

/// <summary>
///     Describes the 409 answer of an action with <see cref="ProducesPremiumFeatureUnavailableAttribute" /> as one of two
///     payloads: the payload that the action declares for 409, and <see cref="PremiumFeatureUnavailablePayload" />.
/// </summary>
/// <remarks>
///     A client generated from the document then reads a refusal of the action and a refusal of the license from the same
///     409 answer. An action with the attribute and without a declared 409 keeps its responses unchanged.
/// </remarks>
public sealed class PremiumFeatureUnavailableOperationFilter : IOperationFilter
{
    private const string Conflict = "409";

    /// <inheritdoc />
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo?.GetCustomAttribute<ProducesPremiumFeatureUnavailableAttribute>() is null || operation.Responses is null)
        {
            return;
        }

        if (!operation.Responses.TryGetValue(Conflict, out var response) || response.Content is not { Count: > 0 } content)
        {
            return;
        }

        var premium = context.SchemaGenerator.GenerateSchema(typeof(PremiumFeatureUnavailablePayload), context.SchemaRepository);
        foreach (var mediaType in content.Values)
        {
            mediaType.Schema = mediaType.Schema is null ? premium : new OpenApiSchema { OneOf = [mediaType.Schema, premium] };
        }
    }
}
