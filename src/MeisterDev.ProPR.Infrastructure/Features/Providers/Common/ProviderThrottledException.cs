// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Exceptions;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Identifies a provider throttle refusal.
/// </summary>
/// <remarks>
///     The typed refusal preserves rich-read classification and the legacy controlled failure response. It carries the
///     wait time that the provider named in its Retry-After header, so a caller outside the infrastructure can wait for it.
/// </remarks>
internal sealed class ProviderThrottledException : ScmRequestsThrottledException
{
    public ProviderThrottledException()
    {
    }

    public ProviderThrottledException(string message)
        : base(message)
    {
    }

    public ProviderThrottledException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ProviderThrottledException(TimeSpan? retryAfter)
        : base(retryAfter)
    {
    }
}
