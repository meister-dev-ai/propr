// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.VisualStudio.Services.Common;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>In front of the retry handler of the client library, the handler limits a write to one request and leaves a read unchanged.</summary>
public sealed class AdoSingleWriteHandlerTests
{
    [Theory]
    [InlineData("GET", 3)]
    [InlineData("OPTIONS", 3)]
    [InlineData("POST", 1)]
    [InlineData("PUT", 1)]
    [InlineData("PATCH", 1)]
    [InlineData("DELETE", 1)]
    public async Task AFailedRequest_IsRepeatedOnlyWhenItReads(string method, int expectedRequests)
    {
        var service = new UnavailableService();
        var repetition = new VssHttpRetryMessageHandler(
            new VssHttpRetryOptions { MaxRetries = 2, MinBackoff = TimeSpan.Zero, BackoffCoefficient = TimeSpan.Zero }, service);
        using var client = new HttpClient(new AdoSingleWriteHandler { InnerHandler = repetition });
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://dev.azure.com/testorg/_apis/git/repositories");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedRequests, service.Requests);
    }

    private sealed class UnavailableService : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
        }
    }
}
