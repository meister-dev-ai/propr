// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Reflection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MeisterDev.ProPR.Api.OpenApi;

/// <summary>Marks an action whose 200 answer is an event stream unless the caller asks for JSON.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ProducesEventStreamAttribute : Attribute;

/// <summary>
///     Adds the media type <c>text/event-stream</c> to the 200 answer of an action with
///     <see cref="ProducesEventStreamAttribute" />, beside the JSON form that the action declares.
/// </summary>
/// <remarks>
///     The stream is text in the format of server-sent events, so the document describes it as a string. A client reads the
///     stream with its own reader and uses the generated client for the JSON form.
/// </remarks>
public sealed class EventStreamOperationFilter : IOperationFilter
{
    private const string Ok = "200";
    private const string EventStream = "text/event-stream";

    /// <inheritdoc />
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo?.GetCustomAttribute<ProducesEventStreamAttribute>() is null
            || operation.Responses is null
            || !operation.Responses.TryGetValue(Ok, out var response)
            || response is not OpenApiResponse ok)
        {
            return;
        }

        ok.Content ??= new Dictionary<string, OpenApiMediaType>();
        ok.Content[EventStream] = new OpenApiMediaType { Schema = new OpenApiSchema { Type = JsonSchemaType.String } };
    }
}
