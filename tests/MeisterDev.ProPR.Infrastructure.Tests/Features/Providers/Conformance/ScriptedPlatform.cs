// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>A request that a platform received.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Uri">The address.</param>
/// <param name="Token">The token of the request, whichever header carries it.</param>
/// <param name="Texts">Every text of the body, from the values of a form or of a JSON document.</param>
internal sealed record PlatformRequest(HttpMethod Method, Uri Uri, string? Token, IReadOnlyList<string> Texts);

/// <summary>
///     A source control platform that answers the HTTP requests of a provider implementation from a script and records the
///     requests. The derived classes hold the format of one platform each.
/// </summary>
/// <remarks>
///     Every request with another method than GET counts as a write. The reads that a provider implementation needs before a
///     write succeed on every platform, so a scripted answer concerns the write.
/// </remarks>
internal abstract class ScriptedPlatform : HttpMessageHandler
{
    public const string PersonalToken = "personal-token";
    public const string ConnectionToken = "connection-token";

    /// <summary>The head commit of the pull request, which the user saw.</summary>
    public const string Head = "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public const string Base = "2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>The path of the changed file.</summary>
    public const string ChangedFile = "src/pricing.ts";

    /// <summary>The id that the platform gives to a created comment.</summary>
    public const int CreatedId = 2002;

    /// <summary>The text of the comment in every thread.</summary>
    public const string ExistingText = "Why this rounding?";

    /// <summary>The title of the pull request in the answer to a change of the draft state.</summary>
    public const string AnsweredTitle = "Round the prices of the answer";

    protected const string PersonalAccount = "alice";
    protected const string ConnectionAccount = "meister-dev";
    protected const string ExistingCommentId = "1001";

    // The accepted range of the wait has to exclude one minute, which the product uses when a failure has no wait.
    private static readonly TimeSpan RequestedWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestRunOfACase = TimeSpan.FromMinutes(1);

    private readonly List<PlatformRequest> _requests = [];
    private Func<HttpResponseMessage> _answerToWrite = () => throw new InvalidOperationException("The case has no answer for a write.");

    /// <summary>The pull request that the cases write on.</summary>
    public abstract PullRequestViewTarget Target { get; }

    /// <summary>The write requests that the platform received.</summary>
    public IReadOnlyList<PlatformRequest> Writes => [.. this._requests.Where(request => request.Method != HttpMethod.Get)];

    /// <summary>The scripted answer of the current case.</summary>
    protected PlatformAnswer Answer { get; private set; }

    /// <summary>Returns whether a failure has a time to wait, and fails the case when this is not the time that the platform asked for.</summary>
    /// <remarks>A platform can give the end of the wait, and the remaining time is then shorter by the time that the case has run.</remarks>
    /// <param name="wait">The time of the failure, or null when the failure has none.</param>
    public static bool HasTheRequestedWait(TimeSpan? wait)
    {
        if (wait is not { } reported)
        {
            return false;
        }

        Assert.True(
            reported <= RequestedWait && reported >= RequestedWait - LongestRunOfACase,
            $"The failure has a wait of {reported}, and the platform asked for {RequestedWait}.");
        return true;
    }

    /// <summary>A JSON answer.</summary>
    /// <param name="body">The body.</param>
    /// <param name="status">The HTTP status.</param>
    public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };

    /// <summary>Sets the answer of the platform for a case.</summary>
    /// <param name="answer">The answer.</param>
    /// <param name="answerToWrite">The answer to a write request, for the answers that the platform gives to a write request.</param>
    public void Script(PlatformAnswer answer, Func<HttpResponseMessage> answerToWrite)
    {
        this.Answer = answer;
        this._answerToWrite = answerToWrite;
    }

    /// <summary>The answer of the REST API of the platform to a request that it does not carry out.</summary>
    /// <param name="answer">One of the refusals and failures of <see cref="PlatformAnswer" />.</param>
    public virtual HttpResponseMessage Refuse(PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.RefusedToken => Error(HttpStatusCode.Unauthorized, "Unauthorized"),
        PlatformAnswer.MissingPermission => Error(HttpStatusCode.Forbidden, "Forbidden"),
        PlatformAnswer.MissingObject => Error(HttpStatusCode.NotFound, "Not Found"),
        PlatformAnswer.RefusedRequest => Error(HttpStatusCode.UnprocessableEntity, "Validation Failed"),
        PlatformAnswer.RateLimit => WithRetryAfter(Error(HttpStatusCode.TooManyRequests, "Too many requests")),
        PlatformAnswer.InternalFailure => Error(HttpStatusCode.InternalServerError, "Internal Server Error"),
        PlatformAnswer.GatewayFailure => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("<html><body>Service Unavailable</body></html>", Encoding.UTF8, "text/html"),
        },
        _ => throw new InvalidOperationException($"The platform has no refusal for {answer}."),
    };

    /// <summary>A thread of the conversation, as the live read of the platform returns it.</summary>
    /// <param name="kind">The kind of the thread.</param>
    public PullRequestViewThread Thread(PullRequestViewThreadKind kind)
    {
        var (key, providerId) = this.ThreadIds(kind);
        var onFile = kind == PullRequestViewThreadKind.File;
        var comment = new PullRequestViewComment(ExistingCommentId, "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, ExistingText)
        {
            ReviewId = this.ReviewIdOf(kind),
        };
        return new PullRequestViewThread(key, providerId, kind, onFile ? ChangedFile : null, onFile ? 12 : null, "active", null, [comment]);
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isWrite = request.Method != HttpMethod.Get;
        if (isWrite && this.Answer == PlatformAnswer.Unreachable)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused", new SocketException((int)SocketError.ConnectionRefused));
        }

        var token = TokenOf(request);
        this._requests.Add(new PlatformRequest(request.Method, request.RequestUri!, token, await TextsOfAsync(request.Content, cancellationToken)));
        var response = (isWrite, this.Answer) switch
        {
            (true, PlatformAnswer.LostAnswer) => throw new HttpRequestException(
                "An error occurred while sending the request.",
                new IOException("Connection reset by peer", new SocketException((int)SocketError.ConnectionReset))),
            (true, PlatformAnswer.NoAnswerInTime) => throw new TaskCanceledException("The request was canceled due to the timeout.", new TimeoutException()),
            (true, _) => this._answerToWrite(),
            (false, _) when this.IsAccountCheck(request) => this.AnswerAccountCheck(token),
            _ => this.AnswerRead(request),
        };
        response.RequestMessage = request;
        return response;
    }

    /// <summary>The key and the provider id of a thread, as the live read of the platform gives them.</summary>
    /// <param name="kind">The kind of the thread.</param>
    protected abstract (string Key, string? ProviderId) ThreadIds(PullRequestViewThreadKind kind);

    /// <summary>The id of the review that holds the comment of a thread, on a platform whose live read gives it.</summary>
    /// <param name="kind">The kind of the thread.</param>
    protected virtual string? ReviewIdOf(PullRequestViewThreadKind kind) => null;

    /// <summary>Whether the request reads the account of its token.</summary>
    /// <param name="request">The request.</param>
    protected virtual bool IsAccountCheck(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal);

    /// <summary>The account of a token in the format of the platform.</summary>
    /// <param name="login">The login of the account.</param>
    protected virtual object Account(string login) => new { id = 1, login, username = login };

    /// <summary>The answer to a read that is not an account check.</summary>
    /// <param name="request">The request.</param>
    protected abstract HttpResponseMessage AnswerRead(HttpRequestMessage request);

    /// <summary>An error of the REST API with a message.</summary>
    protected static HttpResponseMessage Error(HttpStatusCode status, string message) => Json(new { message }, status);

    /// <summary>Adds the time to wait to an answer.</summary>
    protected static HttpResponseMessage WithRetryAfter(HttpResponseMessage response)
    {
        response.Headers.RetryAfter = new(RequestedWait);
        return response;
    }

    /// <summary>Adds the exhausted limit and the time of its reset to an answer, as GitHub names them.</summary>
    protected static HttpResponseMessage WithExhaustedLimit(HttpResponseMessage response)
    {
        response.Headers.Add("x-ratelimit-remaining", "0");
        response.Headers.Add("x-ratelimit-reset", $"{(DateTimeOffset.UtcNow + RequestedWait).ToUnixTimeSeconds()}");
        return response;
    }

    /// <summary>The HTTP client factory of the product, with this platform behind the named client.</summary>
    /// <param name="clientName">The name of the client that the implementation uses.</param>
    protected IHttpClientFactory CreateClients(string clientName)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(clientName).Returns(_ => new HttpClient(this, false));
        return factory;
    }

    /// <summary>The connections of the client, with the connection of the target.</summary>
    protected IClientScmConnectionRepository CreateConnections()
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this.Target.ClientId, this.Target.ConnectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this.Target.ConnectionId,
                    this.Target.ClientId,
                    this.Target.Provider,
                    this.Target.HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken,
                    "Connection",
                    ConnectionToken,
                    true));
        return connections;
    }

    private HttpResponseMessage AnswerAccountCheck(string? token) => (token, this.Answer) switch
    {
        (ConnectionToken, PlatformAnswer.ConnectionRefused) => this.Refuse(PlatformAnswer.RefusedToken),
        (ConnectionToken, _) or (PersonalToken, PlatformAnswer.SameAccount) => Json(this.Account(ConnectionAccount)),
        (PersonalToken, PlatformAnswer.TokenRefusedAtCheck) => this.Refuse(PlatformAnswer.RefusedToken),
        (PersonalToken, PlatformAnswer.RateLimitAtCheck) => this.Refuse(PlatformAnswer.RateLimit),
        (PersonalToken, PlatformAnswer.FailureAtCheck) => this.Refuse(PlatformAnswer.GatewayFailure),
        (PersonalToken, _) => Json(this.Account(PersonalAccount)),
        _ => this.Refuse(PlatformAnswer.RefusedToken),
    };

    // GitLab takes a personal access token in a header of its own. A basic credential of Azure DevOps has an empty user name
    // and the token as its password.
    private static string? TokenOf(HttpRequestMessage request)
    {
        if (request.Headers.TryGetValues("PRIVATE-TOKEN", out var values))
        {
            return values.Single();
        }

        return request.Headers.Authorization is { Scheme: "Basic", Parameter: { } basic }
            ? Encoding.UTF8.GetString(Convert.FromBase64String(basic)).TrimStart(':')
            : request.Headers.Authorization?.Parameter;
    }

    private static async Task<IReadOnlyList<string>> TextsOfAsync(HttpContent? content, CancellationToken ct)
    {
        var body = content is null ? string.Empty : await content.ReadAsStringAsync(ct);
        if (body.Length == 0)
        {
            return [];
        }

        if (content!.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded")
        {
            var form = HttpUtility.ParseQueryString(body);
            return [.. form.AllKeys.Select(key => form[key]!)];
        }

        using var document = JsonDocument.Parse(body);
        return [.. TextsOf(document.RootElement)];
    }

    private static IEnumerable<string> TextsOf(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Array => element.EnumerateArray().SelectMany(TextsOf),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => TextsOf(property.Value)),
        _ => [],
    };
}
