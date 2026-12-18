// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;

/// <summary>Reads from the exception of a failed write whether Azure DevOps can have carried the write out.</summary>
internal static class AdoWriteAnswers
{
    /// <summary>The HTTP status of the answer that raised the exception, or null when the request got no answer.</summary>
    /// <remarks>
    ///     The client library raises an error in the JSON format of the service as an exception without the status, and the
    ///     client keeps the status of its last answer together with the exception that this answer raised. When a request gets no
    ///     answer, the last answer belongs to an earlier request, so its status counts only for the same exception.
    /// </remarks>
    /// <param name="client">The client that sent the write.</param>
    /// <param name="exception">The exception of the write.</param>
    internal static HttpStatusCode? Status(GitHttpClient client, Exception exception) => exception switch
    {
        VssUnauthorizedException => HttpStatusCode.Unauthorized,
        VssServiceResponseException answer => answer.HttpStatusCode,
        HttpRequestException { StatusCode: { } status } => status,
        _ when client.LastResponseContext is { } last && ReferenceEquals(last.Exception, exception) => last.HttpStatusCode,
        _ => null,
    };

    /// <summary>Whether the exception reports a request that got no complete answer.</summary>
    /// <remarks>The client library reports its expired time limit as a <see cref="TimeoutException" />.</remarks>
    /// <param name="exception">The exception of the write.</param>
    internal static bool IsWithoutAnswer(Exception exception) =>
        exception is HttpRequestException or IOException or OperationCanceledException or TimeoutException;

    /// <summary>
    ///     Whether the write can exist on Azure DevOps although it failed: the request got no answer, or a server error that a
    ///     gateway can also send after the service carried the write out.
    /// </summary>
    /// <param name="client">The client that sent the write.</param>
    /// <param name="exception">The exception of the write.</param>
    internal static bool IsLost(GitHttpClient client, Exception exception) =>
        !AdoReadFailures.IsThrottled(exception) &&
        (Status(client, exception) is { } status ? status >= HttpStatusCode.InternalServerError : IsWithoutAnswer(exception));
}
