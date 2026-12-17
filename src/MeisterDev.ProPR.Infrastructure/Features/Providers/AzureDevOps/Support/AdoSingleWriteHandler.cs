// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.VisualStudio.Services.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;

/// <summary>Keeps the client library from sending a write again after a failure.</summary>
/// <remarks>
///     The client library sends a request up to three more times after HTTP 502, 503 or 504 and after a broken connection. The
///     service can have carried out the first request in these cases, and a repeated comment would then appear twice. The
///     library reads the number of repetitions from the options of each request, so a read is still repeated.
/// </remarks>
internal sealed class AdoSingleWriteHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<VssHttpRetryOptions> RetryOptions = new(VssHttpRetryMessageHandler.HttpRetryOptionsKey);
    private static readonly VssHttpRetryOptions NoRepetition = new VssHttpRetryOptions { MaxRetries = 0 }.MakeReadonly();

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The client library asks for the addresses of the operations with OPTIONS.
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Options)
        {
            request.Options.Set(RetryOptions, NoRepetition);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
