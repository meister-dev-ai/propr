// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.Ai.Providers.Resilience;

/// <summary>
///     A cancellation that arrived while a call waited for the throttle of its connection or for its next attempt, so no
///     request was open at the provider. An earlier attempt of the call, if any, ended with an error answer of the provider.
/// </summary>
/// <remarks>
///     A caller that records an estimate of an interrupted call uses this type to leave out a call that the provider did
///     not charge. Every other caller handles it as the cancellation that it is.
/// </remarks>
/// <param name="cancellation">The cancellation of the wait.</param>
public sealed class ProviderCallNotSentException(OperationCanceledException cancellation)
    : OperationCanceledException(cancellation.Message, cancellation, cancellation.CancellationToken)
{
    /// <summary>
    ///     Returns the cancellation without the statement that the provider received no request, for a call whose earlier attempt
    ///     can have reached the provider.
    /// </summary>
    internal OperationCanceledException WithoutStatement() => new(this.Message, this, this.CancellationToken);

    /// <summary>Awaits the wait before a request and reports its cancellation as <see cref="ProviderCallNotSentException" />.</summary>
    /// <param name="wait">The wait.</param>
    internal static async Task DuringAsync(ValueTask wait)
    {
        try
        {
            await wait.ConfigureAwait(false);
        }
        catch (OperationCanceledException cancellation)
        {
            throw new ProviderCallNotSentException(cancellation);
        }
    }
}
