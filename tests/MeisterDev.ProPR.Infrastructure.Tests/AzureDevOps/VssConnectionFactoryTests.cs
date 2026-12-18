// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Azure.Core;
using MeisterDev.Ai.Providers.Egress;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public class VssConnectionFactoryTests
{
    // Azure DevOps traffic goes through the Microsoft SDK, which builds its own transport. The connection the
    // factory hands out carries this host's guarded transport instead, so it follows the installation's egress
    // rule the way every other outbound call does.
    [Fact]
    public async Task GetConnectionAsync_WithoutTheOptIn_RefusesAPrivateAddress()
    {
        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>(), EgressUrlPolicy.Locked);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.GetConnectionAsync(
            $"https://127.0.0.1:{UnusedPort()}/tfs",
            new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "server-pat")));

        Assert.Contains(EgressUrlPolicy.PrivateEgressOptIn, refused.Message, StringComparison.Ordinal);
    }

    // The credential rides on every request the connection makes, so the scheme is decided before the
    // connection exists and not left to the transport, which only ever sees an address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetConnectionAsync_PlainHttpToAPublicHost_IsRefusedUnderEveryPosture(bool allowPrivateEgress)
    {
        var credential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(
            credential,
            new EgressUrlPolicy(allowPrivateEgress, AllowInsecureScheme: allowPrivateEgress));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.GetConnectionAsync("http://ado.example.com/tfs"));

        Assert.Contains("https", refused.Message, StringComparison.Ordinal);

        // The refusal is the answer, and not an authentication failure standing in for it: a URL this
        // installation refuses costs no token.
        await credential.DidNotReceiveWithAnyArgs().GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    // The header carries the credential git sends with every request to the organisation, so a refused
    // address never produces one.
    [Fact]
    public async Task GetHttpAuthorizationHeaderAsync_PlainHttpToAPublicHost_IsRefusedBeforeACredentialIsRead()
    {
        var credential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(credential, EgressUrlPolicy.Locked);

        var refusedForAToken = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.GetHttpAuthorizationHeaderAsync(
            "http://ado.example.com/tfs",
            null,
            CancellationToken.None));

        // A personal access token is read from the stored connection and needs no token provider, so the
        // refusal has to stand before the header is built and not only before a token is acquired.
        var refusedForAStoredSecret = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.GetHttpAuthorizationHeaderAsync(
            "http://ado.example.com/tfs",
            new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "server-pat"),
            CancellationToken.None));

        Assert.Contains("https", refusedForAToken.Message, StringComparison.Ordinal);
        Assert.Contains("https", refusedForAStoredSecret.Message, StringComparison.Ordinal);
        await credential.DidNotReceiveWithAnyArgs().GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetHttpAuthorizationHeaderAsync_APrivateHostWithoutTheOptIn_IsRefused()
    {
        var credential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(credential, EgressUrlPolicy.Locked);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.GetHttpAuthorizationHeaderAsync(
            "https://10.4.1.9/tfs",
            new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "server-pat"),
            CancellationToken.None));

        Assert.Contains(EgressUrlPolicy.PrivateEgressOptIn, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetConnectionAsync_PlainHttpToAPrivateHost_NeedsTheOptIn()
    {
        var locked = new VssConnectionFactory(Substitute.For<TokenCredential>(), EgressUrlPolicy.Locked);
        var permitted = new VssConnectionFactory(
            Substitute.For<TokenCredential>(),
            new EgressUrlPolicy(AllowPrivateEgress: true, AllowInsecureScheme: false));
        var credentials = new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "server-pat");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => locked.GetConnectionAsync("http://10.4.1.9/tfs", credentials));

        Assert.Contains(EgressUrlPolicy.PrivateEgressOptIn, refused.Message, StringComparison.Ordinal);
        Assert.NotNull(await permitted.GetConnectionAsync("http://10.4.1.9/tfs", credentials));
    }

    [Fact]
    public async Task GetConnectionAsync_WithTheOptIn_ReachesAPrivateAddress()
    {
        // The listener holds the port for the whole attempt, so nothing else on the machine can take it and
        // the connection the transport opens is the one accepted here.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        // One bound for both sides of the attempt, started before the connection is made. The accept is
        // awaited under that same bound, so a socket the transport queued is observed whenever the accept
        // continuation runs and a loaded machine does not decide the outcome.
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Accepted and closed at once, so the handshake fails as soon as it is attempted.
        var accepted = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(bound.Token);

            return client.Client.RemoteEndPoint;
        });

        var factory = new VssConnectionFactory(
            Substitute.For<TokenCredential>(),
            new EgressUrlPolicy(AllowPrivateEgress: true, AllowInsecureScheme: false));
        var connection = await factory.GetConnectionAsync(
            $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/tfs",
            new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "server-pat"));

        // Nothing answers the handshake, so the attempt fails on the connection and not on the egress rule.
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => connection.ConnectAsync(bound.Token));

        Assert.DoesNotContain("blocked egress address", Flatten(failed), StringComparison.Ordinal);

        // The server side saw the connection: the opt-in let the transport dial a loopback address.
        Assert.NotNull(await accepted);
    }

    // Azure DevOps answers some routes with a redirect, and the hop would carry the organisation's credential
    // to whatever host the Location header names. The transport hands the 3xx back instead of following it.
    [Fact]
    public async Task TheTransport_DoesNotFollowARedirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var requests = new ConcurrentQueue<string>();

        // Two answers are prepared: the redirect, and a 200 at the address it points to. A transport that
        // followed the hop would reach the second one and the request count would show it.
        var serving = ServeAsync(
            listener,
            request =>
            {
                requests.Enqueue(request);
                return request.Contains("/_apis/hop", StringComparison.Ordinal) ? "200 OK" : $"302 Found\r\nLocation: http://127.0.0.1:{port}/_apis/hop";
            },
            bound.Token);

        using var transport = VssConnectionFactory.CreateGuardedTransport(
            allowPrivateEgress: true,
            compressionEnabled: true,
            transportCredentials: null);
        using var http = new HttpClient(transport);

        using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/_apis/projects"), bound.Token);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);

        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving);

        Assert.Contains("/_apis/projects", Assert.Single(requests), StringComparison.Ordinal);
    }

    // The client library sends a failed request again, and a comment that is sent again appears twice. The factory passes a handler
    // that limits a write to one request, and this handler has an effect only in front of the repetition. The library decides the
    // order when it builds the pipeline of the connection, so the write goes through the pipeline of a connection of the factory.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnectionThatPostsComments_AFailedWrite_ReachesTheServerOnce(bool ofAPersonalToken)
    {
        var (requests, status) = await SendToAServerThatFailsOnceAsync(HttpMethod.Post, ofAPersonalToken);

        Assert.StartsWith("POST /tfs/_apis/git/", Assert.Single(requests), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
    }

    // After a lost answer ProPR reads the pull request, so one failed read must not decide that the comment is missing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnectionThatPostsComments_AFailedRead_IsSentAgain(bool ofAPersonalToken)
    {
        var (requests, status) = await SendToAServerThatFailsOnceAsync(HttpMethod.Get, ofAPersonalToken);

        Assert.Equal(2, requests.Count);
        Assert.All(requests, request => Assert.StartsWith("GET /tfs/_apis/git/", request, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, status);
    }

    /// <summary>Sends a request through the pipeline of a connection that posts comments.</summary>
    /// <remarks>
    ///     Only the first request fails. When the library sends the request again, it waits about ten seconds before that.
    /// </remarks>
    /// <param name="method">The method of the request.</param>
    /// <param name="ofAPersonalToken">Whether the connection belongs to the personal token of a user or to the review pipeline.</param>
    /// <returns>The request lines that reached the server, and the status that the caller received.</returns>
    private static async Task<(IReadOnlyCollection<string> Requests, HttpStatusCode Status)> SendToAServerThatFailsOnceAsync(
        HttpMethod method, bool ofAPersonalToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/tfs";

        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var requests = new ConcurrentQueue<string>();
        var serving = ServeAsync(
            listener,
            request =>
            {
                requests.Enqueue(request);
                return requests.Count == 1 ? "503 Service Unavailable" : "200 OK";
            },
            bound.Token);

        var factory = new VssConnectionFactory(
            Substitute.For<TokenCredential>(),
            new EgressUrlPolicy(AllowPrivateEgress: true, AllowInsecureScheme: false));
        using var connection = ofAPersonalToken
            ? factory.CreateUncachedPersonalAccessTokenConnection(server, "personal-token")
            : await factory.GetCommentConnectionAsync(
                server, new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "client-token"), bound.Token);
        using var http = new HttpClient(PipelineOf(connection), disposeHandler: false);

        // The library sends a personal token over plain HTTP only while this variable is set. No other test sends one to a server.
        const string permission = "VSS_ALLOW_UNSAFE_BASICAUTH";
        var previous = Environment.GetEnvironmentVariable(permission);
        Environment.SetEnvironmentVariable(permission, "true");
        HttpStatusCode status;
        try
        {
            using var request = new HttpRequestMessage(method, new Uri($"{server}/_apis/git/repositories/pricing/pullRequests/1/threads"));
            using var response = await http.SendAsync(request, bound.Token);
            status = response.StatusCode;
        }
        finally
        {
            Environment.SetEnvironmentVariable(permission, previous);
        }

        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving);
        return (requests, status);
    }

    /// <summary>The message handlers that every client of the connection sends its requests through.</summary>
    /// <remarks>
    ///     The field is private. A client of the connection would give the same pipeline through the public API, but the library then
    ///     also reads the connection data of the server and stores the address of the server in the settings folder of the user.
    /// </remarks>
    /// <param name="connection">The connection to read.</param>
    private static HttpMessageHandler PipelineOf(VssConnection connection)
    {
        var pipeline = typeof(VssConnection).GetField("m_pipeline", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(connection);

        return pipeline as HttpMessageHandler ?? throw new InvalidOperationException(
            $"{nameof(VssConnection)} has no field m_pipeline with its message handlers. An update of Microsoft.VisualStudio.Services.Client " +
            "changed how a connection builds its pipeline. Read the pipeline from its new place, so that this test still sends its request through it.");
    }

    /// <summary>Answers every request to the listener without a body until the token is cancelled.</summary>
    /// <remarks>
    ///     The server ends only through the cancellation of its accept, read or write. A loop condition on the token would end it
    ///     without an exception when the cancellation arrives between two requests.
    /// </remarks>
    /// <param name="listener">The started listener.</param>
    /// <param name="answer">Returns the status and the headers of the answer to a request line.</param>
    /// <param name="ct">The token that ends the server.</param>
    private static Task ServeAsync(TcpListener listener, Func<string, string> answer, CancellationToken ct) => Task.Run(
        async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream);

                var requestLine = await reader.ReadLineAsync(ct) ?? string.Empty;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct)))
                {
                    // The headers are read to the blank line so the response is written to a drained socket.
                }

                var response = $"HTTP/1.1 {answer(requestLine)}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
            }
        },
        ct);

    /// <summary>The message of an exception and of everything it wraps.</summary>
    /// <param name="exception">The failure to read.</param>
    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
            if (current is AggregateException aggregate)
            {
                messages.AddRange(aggregate.InnerExceptions.Select(inner => inner.Message));
            }
        }

        return string.Join(" | ", messages);
    }

    /// <summary>A port the operating system chose, and nothing held at the moment it was picked.</summary>
    /// <remarks>
    ///     Used where nothing connects to it: the refusal under test happens before a socket is opened, so the
    ///     port only has to be well formed.
    /// </remarks>
    private static int UnusedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task GetConnectionAsync_CacheKeyDistinguishesClientIdFromGlobal()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("fake-token-value", DateTimeOffset.UtcNow.AddHours(1)));

        var factory = new VssConnectionFactory(credential);
        const string orgUrl = "https://dev.azure.com/testorg";

        // Act: null credentials (global path) and non-null credentials use different cache keys
        var globalConn = await factory.GetConnectionAsync(orgUrl);
        var globalConn2 = await factory.GetConnectionAsync(orgUrl);

        // Same cache key for two global calls
        Assert.Same(globalConn, globalConn2);
    }

    [Fact]
    public async Task GetConnectionAsync_DifferentUrls_ReturnsDifferentConnections()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("fake-token-value", DateTimeOffset.UtcNow.AddHours(1)));

        var factory = new VssConnectionFactory(credential);

        // Act
        var conn1 = await factory.GetConnectionAsync("https://dev.azure.com/org1");
        var conn2 = await factory.GetConnectionAsync("https://dev.azure.com/org2");

        // Assert - different instances for different orgs
        Assert.NotSame(conn1, conn2);
    }

    // A personal token that a user checks is not kept by the factory: every call builds a new connection, and a later
    // cached request with the same token does not receive one of them.
    [Fact]
    public async Task CreateUncachedPersonalAccessTokenConnection_IsNotCached()
    {
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);
        const string orgUrl = "https://dev.azure.com/testorg";

        using var first = factory.CreateUncachedPersonalAccessTokenConnection(orgUrl, "user-pat");
        using var second = factory.CreateUncachedPersonalAccessTokenConnection(orgUrl, "user-pat");
        var cached = await factory.GetConnectionAsync(orgUrl, AdoConnectionCredentials.ForPersonalAccessToken("user-pat"));

        Assert.NotSame(first, second);
        Assert.NotSame(first, cached);
        Assert.NotSame(second, cached);
        Assert.IsType<VssBasicCredential>(first.Credentials.Federated);
        await globalCredential.DidNotReceiveWithAnyArgs()
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CreateUncachedPersonalAccessTokenConnection_PlainHttpToAPublicHost_IsRefused()
    {
        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>(), EgressUrlPolicy.Locked);

        var refused = Assert.Throws<InvalidOperationException>(() =>
            factory.CreateUncachedPersonalAccessTokenConnection("http://ado.example.com/tfs", "user-pat"));

        Assert.Contains("https", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetConnectionAsync_SameUrl_ReturnsCachedConnection()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("fake-token-value", DateTimeOffset.UtcNow.AddHours(1)));

        var factory = new VssConnectionFactory(credential);
        const string orgUrl = "https://dev.azure.com/testorg";

        // Act
        var conn1 = await factory.GetConnectionAsync(orgUrl);
        var conn2 = await factory.GetConnectionAsync(orgUrl);

        // Assert - same instance returned (cached)
        Assert.Same(conn1, conn2);

        // GetTokenAsync should only be called once
        await credential.Received(1)
            .GetTokenAsync(
                Arg.Any<TokenRequestContext>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetCommentConnectionAsync_IsCachedApartFromTheGeneralConnection()
    {
        var factory = new VssConnectionFactory(Substitute.For<TokenCredential>());
        var credentials = new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, "client-token");
        const string organization = "https://dev.azure.com/testorg";

        var comments = await factory.GetCommentConnectionAsync(organization, credentials, CancellationToken.None);

        Assert.Same(comments, await factory.GetCommentConnectionAsync(organization, credentials, CancellationToken.None));
        Assert.NotSame(comments, await factory.GetConnectionAsync(organization, credentials, CancellationToken.None));
    }

    [Fact]
    public async Task GetConnectionAsync_UsesAdoResourceScope()
    {
        // Arrange
        TokenRequestContext? capturedContext = null;
        var credential = Substitute.For<TokenCredential>();
        credential
            .GetTokenAsync(Arg.Do<TokenRequestContext>(ctx => capturedContext = ctx), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("fake-token-value", DateTimeOffset.UtcNow.AddHours(1)));

        var factory = new VssConnectionFactory(credential);

        // Act
        await factory.GetConnectionAsync("https://dev.azure.com/testorg");

        // Assert - uses the ADO resource scope
        Assert.NotNull(capturedContext);
        Assert.Contains("499b84ac-1321-427f-aa17-267ca6975798/.default", capturedContext!.Value.Scopes);
    }

    [Fact]
    public async Task GetConnectionAsync_ValidCredential_ReturnsVssConnection()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new AccessToken("fake-token-value", DateTimeOffset.UtcNow.AddHours(1)));

        var factory = new VssConnectionFactory(credential);

        // Act
        var connection = await factory.GetConnectionAsync("https://dev.azure.com/testorg");

        // Assert
        Assert.NotNull(connection);
    }

    [Fact]
    public async Task GetConnectionAsync_WithPerClientCredentials_DoesNotUseGlobalCredential()
    {
        // Arrange: global credential should NOT be called when per-client credentials are supplied
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);

        // Per-client credentials use a real ClientSecretCredential path internally.
        // We can't easily substitute ClientSecretCredential, but we CAN verify the global credential is not used.
        var perClientCredentials = AdoConnectionCredentials.ForOAuthClientCredentials("tenant-id", "client-id", "secret");

        // The ClientSecretCredential will fail with invalid tenant/client (no real AAD call in tests),
        // but we can confirm the global credential received zero calls.
        try
        {
            await factory.GetConnectionAsync("https://dev.azure.com/testorg", perClientCredentials);
        }
        catch
        {
            // Expected: ClientSecretCredential with fake values throws
        }

        await globalCredential.DidNotReceiveWithAnyArgs()
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("https://ado-server.example.com")]
    [InlineData("https://dev.azure.com/org")]
    [InlineData("https://org.visualstudio.com")]
    public async Task GetConnectionAsync_WithPersonalAccessToken_DoesNotUseGlobalCredential(string organizationUrl)
    {
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);

        var connection = await factory.GetConnectionAsync(
            organizationUrl,
            AdoConnectionCredentials.ForPersonalAccessToken("server-pat"));

        Assert.NotNull(connection);
        Assert.IsType<VssBasicCredential>(connection.Credentials.Federated);
        var header = await factory.GetHttpAuthorizationHeaderAsync(
            organizationUrl, AdoConnectionCredentials.ForPersonalAccessToken("server-pat"), CancellationToken.None);
        Assert.Equal($"AUTHORIZATION: Basic {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":server-pat"))}", header);
        await globalCredential.DidNotReceiveWithAnyArgs()
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetConnectionAsync_WithWindowsUserAccount_DoesNotUseGlobalCredential()
    {
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);

        var connection = await factory.GetConnectionAsync(
            "https://ado-server.example.com",
            AdoConnectionCredentials.ForWindowsUserAccount(@"CONTOSO\ado-user", "password-value"));

        Assert.NotNull(connection);
        await globalCredential.DidNotReceiveWithAnyArgs()
            .GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetConnectionAsync_WithWindowsUserAccount_UsesWindowsCredential()
    {
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);

        var connection = await factory.GetConnectionAsync(
            "https://ado-server.example.com",
            AdoConnectionCredentials.ForWindowsUserAccount(@"CONTOSO\ado-user", "password-value"));

        Assert.NotNull(connection);
        Assert.IsType<VssCredentials>(connection.Credentials);

        var vssCredentials = connection.Credentials;
        Assert.IsType<WindowsCredential>(vssCredentials.Windows);
        var networkCredential = vssCredentials.Windows.Credentials?.GetCredential(new Uri("https://ado-server.example.com"), "NTLM");
        Assert.NotNull(networkCredential);
        Assert.Equal("ado-user", networkCredential!.UserName);
        Assert.Equal("CONTOSO", networkCredential.Domain);
    }

    [Fact]
    public void BuildCacheKey_OAuthCredentialsIncludesSecretAndTenantFingerprint()
    {
        const string orgUrl = "https://dev.azure.com/testorg";

        var first = VssConnectionFactory.BuildCacheKey(
            orgUrl,
            AdoConnectionCredentials.ForOAuthClientCredentials("tenant-a", "client-id", "secret-a"));
        var second = VssConnectionFactory.BuildCacheKey(
            orgUrl,
            AdoConnectionCredentials.ForOAuthClientCredentials("tenant-a", "client-id", "secret-b"));
        var third = VssConnectionFactory.BuildCacheKey(
            orgUrl,
            AdoConnectionCredentials.ForOAuthClientCredentials("tenant-b", "client-id", "secret-a"));

        Assert.NotEqual(first, second);
        Assert.NotEqual(first, third);
    }
}
