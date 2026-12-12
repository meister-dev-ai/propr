// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using MeisterDev.Ai.Providers.Egress;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Common;

public sealed class SameOriginCredentialRedirectHandlerTests
{
    private const string Header = "PRIVATE-TOKEN";

    // Without a base address option, the scope is the scheme, host and port of the first request, so a redirect to
    // another path on that origin keeps the credential.
    [Theory]
    [InlineData("/api/v4/projects/2")]
    [InlineData("/-/sign_in")]
    public async Task TheCredentialIsKeptOnARedirectWithinTheOrigin(string target)
    {
        var wire = new RecordingWire(
            Redirect(HttpStatusCode.Found, target),
            Ok());

        using var response = await Send(wire, HttpMethod.Get, "https://gitlab.example.com/api/v4/projects/1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["https://gitlab.example.com/api/v4/projects/1", "https://gitlab.example.com" + target], wire.Addresses);
        Assert.Equal(["secret", "secret"], wire.Credentials);
    }

    // Without a base address option, a redirect on the origin of the first request whose path holds a dot segment that the
    // address does not resolve, or a backslash, lies outside the scope, because a server that normalizes the path can
    // resolve it to another application. It goes without the credential, and a later redirect back into the scope does
    // not restore it.
    [Theory]
    [InlineData("/api/v4/..;/admin")]
    [InlineData("/api/v4/%5C..%5Cadmin")]
    public async Task TheCredentialIsRemovedOnARedirectWithADotSegmentOrABackslashWithoutABaseAddress(string target)
    {
        var wire = new RecordingWire(
            Redirect(HttpStatusCode.Found, target),
            Redirect(HttpStatusCode.Found, "/api/v4/projects/3"),
            Ok());

        using var response = await Send(wire, HttpMethod.Get, "https://gitlab.example.com/api/v4/projects/1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, wire.Addresses.Count);
        Assert.Equal("https://gitlab.example.com/api/v4/projects/3", wire.Addresses[2]);
        Assert.Equal(["secret", null, null], wire.Credentials);
        Assert.Equal([true, false, false], wire.Authorized);
    }

    // Without a base address option, a redirect to another origin goes without the credential, and a later redirect back
    // to the first origin does not restore it.
    [Theory]
    [InlineData("https://other.example.com/api/v4/projects/2")]
    [InlineData("https://gitlab.example.com:8443/api/v4/projects/2")]
    public async Task TheCredentialAndTheAuthorizationAreRemovedOnARedirectToAnotherOrigin(string target)
    {
        var wire = new RecordingWire(
            Redirect(HttpStatusCode.Found, target),
            Redirect(HttpStatusCode.Found, "https://gitlab.example.com/api/v4/projects/3"),
            Ok());

        using var response = await Send(wire, HttpMethod.Get, "https://gitlab.example.com/api/v4/projects/1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["secret", null, null], wire.Credentials);
        Assert.Equal([true, false, false], wire.Authorized);
    }

    // A request that carries the base address of an installation under a path keeps the credential while a redirect stays
    // below that path. A redirect to another application on the same origin goes without it, and a later redirect back
    // does not restore it.
    [Fact]
    public async Task TheCredentialIsRemovedOnARedirectOutsideTheBaseAddressOfTheRequest()
    {
        var wire = new RecordingWire(
            Redirect(HttpStatusCode.Found, "/gitlab/api/v4/projects/2"),
            Redirect(HttpStatusCode.Found, "/other-app/projects/2"),
            Redirect(HttpStatusCode.Found, "/gitlab/api/v4/projects/3"),
            Ok());

        using var response = await Send(
            wire, HttpMethod.Get, "https://gitlab.example.com/gitlab/api/v4/projects/1", scope: "https://gitlab.example.com/gitlab");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "https://gitlab.example.com/gitlab/api/v4/projects/1",
                "https://gitlab.example.com/gitlab/api/v4/projects/2",
                "https://gitlab.example.com/other-app/projects/2",
                "https://gitlab.example.com/gitlab/api/v4/projects/3",
            ],
            wire.Addresses);
        Assert.Equal(["secret", "secret", null, null], wire.Credentials);
        Assert.Equal([true, true, false, false], wire.Authorized);
    }

    [Fact]
    public async Task ARedirectFromHttpsToHttpIsNotFollowed()
    {
        var wire = new RecordingWire(Redirect(HttpStatusCode.Found, "http://gitlab.example.com/api/v4/projects/2"));

        using var response = await Send(wire, HttpMethod.Get, "https://gitlab.example.com/api/v4/projects/1");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Single(wire.Addresses);
    }

    [Fact]
    public async Task ASeeOtherTurnsAPostIntoAGetWithoutBody()
    {
        var wire = new RecordingWire(Redirect(HttpStatusCode.SeeOther, "/api/v4/result"), Ok());

        using var response = await Send(wire, HttpMethod.Post, "https://gitlab.example.com/api/v4/projects", "{}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([HttpMethod.Post, HttpMethod.Get], wire.Methods);
        Assert.Equal([true, false], wire.HadContent);
    }

    [Fact]
    public async Task APermanentRedirectKeepsTheMethodAndTheBody()
    {
        var wire = new RecordingWire(Redirect(HttpStatusCode.PermanentRedirect, "/api/v4/moved"), Ok());

        using var response = await Send(wire, HttpMethod.Put, "https://gitlab.example.com/api/v4/projects/1", "{}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([HttpMethod.Put, HttpMethod.Put], wire.Methods);
        Assert.Equal([true, true], wire.HadContent);
    }

    [Fact]
    public async Task TheLastRedirectIsReturnedWhenTheLimitIsReached()
    {
        var redirects = Enumerable.Range(0, SameOriginCredentialRedirectHandler.MaxRedirects + 1)
            .Select(index => Redirect(HttpStatusCode.Found, $"/hop/{index}"))
            .ToArray();
        var wire = new RecordingWire(redirects);

        using var response = await Send(wire, HttpMethod.Get, "https://gitlab.example.com/start");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(SameOriginCredentialRedirectHandler.MaxRedirects + 1, wire.Addresses.Count);
    }

    // Several modules register the same provider client, and each registration runs the extension again.
    [Fact]
    public void TheHandlerIsAddedOnceWhenTheClientIsRegisteredRepeatedly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(EgressUrlPolicy.Locked);
        services.AddHttpClient("provider").GuardEgress(Header);
        services.AddHttpClient("provider").GuardEgress(Header);
        using var provider = services.BuildServiceProvider();

        using var chain = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("provider");

        var handlers = new List<HttpMessageHandler>();
        for (HttpMessageHandler? handler = chain; handler is not null; handler = (handler as DelegatingHandler)?.InnerHandler)
        {
            handlers.Add(handler);
        }

        Assert.Single(handlers.OfType<SameOriginCredentialRedirectHandler>());
        Assert.False(Assert.IsType<SocketsHttpHandler>(handlers[^1]).AllowAutoRedirect);
    }

    private static async Task<HttpResponseMessage> Send(
        RecordingWire wire,
        HttpMethod method,
        string address,
        string? body = null,
        string? scope = null)
    {
        using var client = new HttpClient(new SameOriginCredentialRedirectHandler(Header) { InnerHandler = wire });
        using var request = new HttpRequestMessage(method, address);
        if (scope is not null)
        {
            request.Options.Set(ProviderCredentialScope.RequestOption, new Uri(scope));
        }

        request.Headers.Add(Header, "secret");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request);
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("{}") };

    /// <summary>Answers each request with the next prepared response and records what arrived.</summary>
    private sealed class RecordingWire(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<string> Addresses { get; } = [];

        public List<string?> Credentials { get; } = [];

        public List<bool> Authorized { get; } = [];

        public List<HttpMethod> Methods { get; } = [];

        public List<bool> HadContent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Addresses.Add(request.RequestUri!.AbsoluteUri);
            this.Credentials.Add(request.Headers.TryGetValues(Header, out var values) ? values.Single() : null);
            this.Authorized.Add(request.Headers.Authorization is not null);
            this.Methods.Add(request.Method);
            this.HadContent.Add(request.Content is not null);
            return Task.FromResult(responses[this._next++]);
        }
    }
}
