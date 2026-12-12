// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Follows redirects and sends a credential header only to addresses within the credential scope of the original
///     request.
/// </summary>
/// <remarks>
///     The redirect support of <see cref="SocketsHttpHandler" /> removes the <c>Authorization</c> header when it
///     follows a redirect, but keeps every other header. A provider that authenticates with its own header, such as
///     GitLab with <c>PRIVATE-TOKEN</c>, would send the token to any host that a redirect names. The client of such a
///     provider follows no redirects in its primary handler, and this handler follows them. The base address of the
///     credential scope is the address in <see cref="ProviderCredentialScope.RequestOption" /> when the request carries
///     one, and otherwise the scheme, host and port of the original request. The handler keeps the credential header
///     while every redirect lies within <see cref="ProviderCredentialScope" /> of that base address. At the first
///     redirect outside it, the handler removes the credential header together with <c>Authorization</c>, and a later
///     redirect back into the scope does not restore them. A redirect from HTTPS to HTTP is not followed. Each hop opens
///     its connection through the primary handler, so the egress check runs on every host.
/// </remarks>
/// <param name="credentialHeader">The header that carries the credential of the provider.</param>
internal sealed class SameOriginCredentialRedirectHandler(string credentialHeader) : DelegatingHandler
{
    /// <summary>The number of redirects followed for one request, the default of <see cref="SocketsHttpHandler" />.</summary>
    internal const int MaxRedirects = 50;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var origin = request.RequestUri ?? throw new InvalidOperationException("The request has no address.");
        var scope = request.Options.TryGetValue(ProviderCredentialScope.RequestOption, out var baseAddress)
            ? baseAddress
            : new Uri(origin.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        for (var redirects = 0; redirects < MaxRedirects; redirects++)
        {
            var target = ReadRedirectTarget(request.RequestUri!, response);
            if (target is null)
            {
                return response;
            }

            if (!ProviderCredentialScope.Contains(scope, target))
            {
                request.Headers.Remove(credentialHeader);
                request.Headers.Authorization = null;
            }

            if (RequiresGet(response.StatusCode, request.Method))
            {
                request.Method = HttpMethod.Get;
                request.Content = null;
            }

            request.RequestUri = target;
            response.Dispose();
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    /// <summary>Reads the address a redirect points to, or null when the response is no redirect that is followed.</summary>
    private static Uri? ReadRedirectTarget(Uri requestUri, HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.MultipleChoices))
        {
            return null;
        }

        if (response.Headers.Location is not { } location)
        {
            return null;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(requestUri, location);
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return requestUri.Scheme == Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttps ? null : target;
    }

    // The same rule as SocketsHttpHandler: 300, 301 and 302 turn a POST into a GET, 303 turns everything but GET and
    // HEAD into a GET, and 307 and 308 keep the method and the body.
    private static bool RequiresGet(HttpStatusCode status, HttpMethod method) =>
        status switch
        {
            HttpStatusCode.MultipleChoices or HttpStatusCode.MovedPermanently or HttpStatusCode.Found => method == HttpMethod.Post,
            HttpStatusCode.SeeOther => method != HttpMethod.Get && method != HttpMethod.Head,
            _ => false,
        };
}
