// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Runner.Contracts;

namespace MeisterDev.ProPR.Runner.Tests;

public sealed class ManifestFileReviewGroupingTests
{
    [Theory]
    [InlineData(true, 12_000, 12_000)]
    [InlineData(false, null, 80_000)]
    public async Task RunnerContextUsesManifestGroupingSettings(bool enabled, int? limit, int expectedLimit)
    {
        var manifest = RunnerManifests.Sample() with
        {
            Behaviour = new RunnerReviewBehaviour(
                false, true, null, null,
                GroupFileReviews: enabled, GroupFileReviewMaxInputTokens: limit),
        };

        var context = await ManifestReasoningCaptureTests.BuildContextFromManifestAsync(manifest);

        Assert.Equal(enabled, context.GroupFileReviews);
        Assert.Equal(expectedLimit, context.GroupFileReviewMaxInputTokens);
    }
}
