// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Exceptions;

/// <summary>
///     Thrown when a source control provider refuses a request because the account of the connection sent too many
///     requests, for example with HTTP 429 or the Azure DevOps error TF400733.
/// </summary>
/// <remarks>
///     Derives from <see cref="InvalidOperationException" />, as the other refusals of a provider read do, so callers that
///     only care that the read failed keep working. A caller that repeats requests on its own, such as the refresh of the
///     pull request index, waits for <see cref="RetryAfter" /> before it addresses the provider again.
/// </remarks>
public class ScmRequestsThrottledException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ScmRequestsThrottledException" /> class.</summary>
    public ScmRequestsThrottledException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ScmRequestsThrottledException" /> class.</summary>
    /// <param name="message">The description of the refusal.</param>
    public ScmRequestsThrottledException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ScmRequestsThrottledException" /> class.</summary>
    /// <param name="message">The description of the refusal.</param>
    /// <param name="innerException">The failure of the provider call.</param>
    public ScmRequestsThrottledException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ScmRequestsThrottledException" /> class.</summary>
    /// <param name="retryAfter">How long the provider asks the caller to wait, or null when it named no time.</param>
    /// <param name="innerException">The failure of the provider call, if any.</param>
    public ScmRequestsThrottledException(TimeSpan? retryAfter, Exception? innerException = null)
        : base("The provider limited the rate of requests.", innerException)
    {
        this.RetryAfter = retryAfter;
    }

    /// <summary>How long the provider asks the caller to wait, or null when it named no time.</summary>
    public TimeSpan? RetryAfter { get; }
}
