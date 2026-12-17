// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The outcomes of every write on Azure DevOps that follow from the client library of Microsoft.</summary>
internal static class AzureDevOpsClientLibrary
{
    /// <summary>The differences that are intended.</summary>
    /// <param name="casesOf">Returns the names of the cases of every write with an answer.</param>
    public static IReadOnlyList<OutcomeDifference> DesignDifferences(Func<PlatformAnswer, IReadOnlyList<string>> casesOf) =>
    [
        new(
            casesOf(PlatformAnswer.RefusedToken),
            new WriteOutcome(PullRequestWriteFailure.TokenRefused, 4),
            "The client library offers the credential three more times after a refusal. The service refuses each request before the write."),
    ];

    /// <summary>The deviations from the documentation.</summary>
    /// <param name="casesOf">Returns the names of the cases of every write with an answer.</param>
    public static IReadOnlyList<OutcomeDifference> KnownDeviations(Func<PlatformAnswer, IReadOnlyList<string>> casesOf) =>
    [
        new(
            casesOf(PlatformAnswer.RateLimit),
            WriteOutcome.Failed(PullRequestWriteFailure.Throttled),
            "The exception of the client library does not hold the Retry-After header. The user reads the default of one minute."),
    ];
}
