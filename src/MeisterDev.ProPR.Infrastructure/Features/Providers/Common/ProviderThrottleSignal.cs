// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Exceptions;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Recognizes standard HTTP throttling responses and normalized failures.</summary>
internal static class ProviderThrottleSignal
{
    /// <summary>Checks standard HTTP status and retry headers.</summary>
    internal static bool IsThrottled(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return response.Headers.RetryAfter is not null;
        }

        return response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter is not null;
    }

    /// <summary>
    ///     Reads the wait time of the Retry-After header, as a number of seconds or as a date. Returns null when the
    ///     response names no wait time or a time that has passed.
    /// </summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return wait > TimeSpan.Zero ? wait : null;
    }

    /// <summary>Returns the wait time of the first throttling failure in the exception chain that names one.</summary>
    internal static TimeSpan? RetryAfter(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ScmRequestsThrottledException { RetryAfter: { } wait })
            {
                return wait;
            }
        }

        return null;
    }

    /// <summary>Checks normalized throttling failures throughout the exception chain.</summary>
    internal static bool IsThrottled(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ScmRequestsThrottledException
                or HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
            {
                return true;
            }
        }

        return false;
    }
}
