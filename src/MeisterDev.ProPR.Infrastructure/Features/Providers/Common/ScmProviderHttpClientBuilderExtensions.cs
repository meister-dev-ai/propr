// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Egress;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Gives a source-control client the transport this installation permits it to reach the network with.</summary>
internal static class ScmProviderHttpClientBuilderExtensions
{
    /// <summary>
    ///     Puts the connect-time egress guard nearest the wire on <paramref name="builder" />.
    /// </summary>
    /// <param name="builder">The named client being registered.</param>
    /// <param name="credentialHeader">
    ///     The header that carries the credential, when the provider authenticates with a header other than
    ///     <c>Authorization</c>. The primary handler keeps such a header on a redirect to another host, so for such a
    ///     client the primary handler follows no redirects, and a <see cref="SameOriginCredentialRedirectHandler" />
    ///     follows them and sends the header only to addresses within the <see cref="ProviderCredentialScope" /> of the
    ///     request.
    /// </param>
    /// <remarks>
    ///     A host name that resolved publicly when the connection was saved can be rebound to an internal address
    ///     afterwards, so the address is checked on every connection and not only when the URL is stored. The
    ///     posture is read from the container at the moment the client is built, so one installation setting
    ///     governs source-control traffic and AI traffic alike.
    ///     <para>
    ///         This sets the client's primary handler and must therefore be the only registration on the client
    ///         that does: a later one replaces the guard, and an earlier one is replaced by it together with the
    ///         proxy, certificate, cookie and decompression settings it carried. The three source-control client
    ///         registrations configure no other primary handler, so what each of them sends goes through the
    ///         guard. A client that needs transport settings of its own takes them here, inside the handler this
    ///         extension builds.
    ///     </para>
    /// </remarks>
    public static IHttpClientBuilder GuardEgress(this IHttpClientBuilder builder, string? credentialHeader = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigurePrimaryHttpMessageHandler(serviceProvider =>
            GuardedEgressHttpHandler.Create(
                serviceProvider.GetRequiredService<EgressUrlPolicy>().AllowPrivateEgress,
                allowAutoRedirect: credentialHeader is null));
        if (credentialHeader is null)
        {
            return builder;
        }

        // Several modules register the same provider client, so the handler is added once however often this runs.
        return builder.ConfigureAdditionalHttpMessageHandlers((handlers, _) =>
        {
            if (!handlers.OfType<SameOriginCredentialRedirectHandler>().Any())
            {
                handlers.Add(new SameOriginCredentialRedirectHandler(credentialHeader));
            }
        });
    }
}
