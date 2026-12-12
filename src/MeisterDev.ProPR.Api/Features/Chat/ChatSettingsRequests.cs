// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>The new chat models and chat scope of a client. Both replace the stored values, so both are required.</summary>
/// <param name="Models">The chat models. Exactly one is the default when the list is not empty; an empty list removes every chat model.</param>
/// <param name="Scope">The chat scope, with both modes stated.</param>
public sealed record ReplaceChatSettingsRequest(IReadOnlyList<ChatModelSelection>? Models, ChatScopeRequest? Scope);

/// <summary>Whether the clients of the tenant can use a tenant AI connection for chat.</summary>
/// <param name="Allowed">True allows chat on the connection, false forbids it.</param>
public sealed record SetConnectionChatUseRequest(bool? Allowed);

/// <summary>The answer when ProPR refuses a chat request.</summary>
/// <param name="Error">What the caller needs to know or correct.</param>
/// <param name="Code">The code of the refusal, such as <c>chat_disabled</c>, or null for a refusal without a code, such as an invalid request.</param>
public sealed record ChatErrorResponse(string Error, string? Code = null);

/// <summary>
///     Records a chat request whose body or query cannot be read, such as an unknown scope mode or a value of the wrong
///     type, so that the action answers it with the <see cref="ChatErrorResponse" /> that it returns for every other invalid
///     request.
/// </summary>
/// <remarks>
///     <para>
///         For a failed model binding, <c>[ApiController]</c> returns a validation problem response from a filter with the
///         order -2000, before the action runs. This filter has a lower order and runs first. It stores the 400 answer, which
///         lists the fields that could not be read, in the items of the request and clears the model state, so the
///         validation problem filter lets the action run.
///     </para>
///     <para>
///         The action checks the role of the caller and the licensed capability <c>ai-chat</c> first and then returns the
///         stored answer from <see cref="UnreadableBody" /> where it would check the body. A caller without the role
///         therefore gets 403 and an installation without the capability gets 409 for an unreadable body as well.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ChatRequestBindingErrorAttribute : ActionFilterAttribute
{
    private static readonly object UnreadableBodyKey = new();

    public ChatRequestBindingErrorAttribute()
    {
        this.Order = -2001;
    }

    /// <summary>The part of the request that the message of the answer names: the request body unless stated otherwise.</summary>
    public string Subject { get; init; } = "The request body";

    /// <summary>The code of the 400 answer, such as <c>message_invalid</c>, or null for an answer without a code.</summary>
    public string? Code { get; init; }

    /// <summary>The 400 answer for a body that the model binding could not read, or null when the body was read.</summary>
    /// <param name="httpContext">The context of the request.</param>
    public static BadRequestObjectResult? UnreadableBody(HttpContext httpContext)
    {
        return httpContext.Items.TryGetValue(UnreadableBodyKey, out var answer) ? answer as BadRequestObjectResult : null;
    }

    /// <inheritdoc />
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid)
        {
            return;
        }

        var fields = context.ModelState
            .Where(entry => entry.Value is { Errors.Count: > 0 })
            .Select(entry => entry.Key.StartsWith("$.", StringComparison.Ordinal) ? entry.Key[2..] : entry.Key)
            .Where(field => field.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var message = fields.Count == 0
            ? $"{this.Subject} cannot be read."
            : $"{this.Subject} cannot be read. Check the fields: {string.Join(", ", fields)}.";
        context.HttpContext.Items[UnreadableBodyKey] = new BadRequestObjectResult(new ChatErrorResponse(message, this.Code));
        context.ModelState.Clear();
    }
}
