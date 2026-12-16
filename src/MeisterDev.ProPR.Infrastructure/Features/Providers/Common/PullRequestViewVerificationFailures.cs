// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Classifies a failed verification of the connection that a reader of the PR view uses.</summary>
internal static class PullRequestViewVerificationFailures
{
    /// <summary>Returns the failure of the PR view for an exception of a connection verifier.</summary>
    /// <param name="exception">The exception the verifier raised.</param>
    /// <remarks>
    ///     Throttling of the verification request is <see cref="PullRequestViewReadFailure.Throttled" />, and an error
    ///     answer of the provider or a failed request is <see cref="PullRequestViewReadFailure.Failed" />. Rejected
    ///     credentials and a connection that is inactive, deleted or bound to another host leave the connection unusable for
    ///     the pull request, so both are <see cref="PullRequestViewReadFailure.Refused" />.
    /// </remarks>
    internal static PullRequestViewReadFailure Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (ProviderThrottleSignal.IsThrottled(exception))
        {
            return PullRequestViewReadFailure.Throttled;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ProviderVerificationFailedException failed)
            {
                return failed.Throttled ? PullRequestViewReadFailure.Throttled : PullRequestViewReadFailure.Failed;
            }
        }

        return ProviderReadFailures.DeniedStatus(exception) is not null || exception is InvalidOperationException
            ? PullRequestViewReadFailure.Refused
            : PullRequestViewReadFailure.Failed;
    }
}
