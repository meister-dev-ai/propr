// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

/// <summary>
///     Every stage id that a review profile names belongs to a stage that the <see cref="ReviewEngine" /> builds. A review
///     with a profile that names an unknown stage fails at run time.
/// </summary>
public sealed class ReviewPipelineStageRegistrationTests
{
    [Fact]
    public void EveryProfileStageId_BelongsToAStageOfTheEngine()
    {
        var known = FileStageIds();
        var provider = new ReviewPipelineProfileProvider();

        // The ids of the two families name no concrete stage.
        var familyIds = new HashSet<string>(
            [
                ReviewPipelineProfileProvider.DispatchStageFamilyId,
                ReviewPipelineProfileProvider.FinalizeStageFamilyId,
            ],
            StringComparer.Ordinal);

        var missing = new List<string>();
        foreach (var profile in provider.GetProfiles())
        {
            foreach (var stageId in profile.DispatchStageIds.Concat(profile.PerFileStageIds))
            {
                if (!familyIds.Contains(stageId) && !known.Contains(stageId))
                {
                    missing.Add($"{profile.ProfileId} -> '{stageId}'");
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "Profile stage ids without a stage in the review engine: "
            + string.Join("; ", missing));
    }

    [Fact]
    public void TheContextStages_BelongToTheEngine()
    {
        var known = FileStageIds();

        Assert.Contains(FileByFileContextPrefetchStage.StageIdConstant, known);
        Assert.Contains(FileByFileRiskMarkerStage.StageIdConstant, known);
    }

    private static HashSet<string> FileStageIds() => ReviewEngine
        .FileStages(new AiReviewOptions(), Substitute.For<IProtocolRecorder>(), Substitute.For<IStructuralCodeAnalyzer>())
        .Select(stage => stage.StageId)
        .ToHashSet(StringComparer.Ordinal);
}
