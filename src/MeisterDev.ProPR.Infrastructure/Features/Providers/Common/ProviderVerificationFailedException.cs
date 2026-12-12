// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Identifies a connection verification that failed because the provider limited the rate of requests or answered
///     with an error, and not because it rejected the credentials.
/// </summary>
/// <remarks>
///     The exception derives from <see cref="InvalidOperationException" /> and carries the message of the plain exception
///     that the verifiers raised for these answers before, so every caller that handles a failed verification handles it
///     as before. The PR view readers read <see cref="Throttled" /> to report throttling and provider failures apart from
///     rejected credentials.
/// </remarks>
internal sealed class ProviderVerificationFailedException(string message, HttpStatusCode statusCode, bool throttled)
    : InvalidOperationException(message)
{
    /// <summary>The status of the answer to the verification request.</summary>
    internal HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>Whether the provider limited the rate of requests.</summary>
    internal bool Throttled { get; } = throttled;
}
