// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Tests.Interfaces;

public sealed class PullRequestReviewSuppressionKeyTests
{
    // An Azure DevOps repository GUID names one repository on its host. A number can be a provider identifier or a
    // bare repository name, so it counts as ambiguous like a name or a path.
    [Theory]
    [InlineData("7f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f", true)]
    [InlineData(" 7F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F ", true)]
    [InlineData("12345", false)]
    [InlineData("group/sub/project", false)]
    [InlineData("repo-1", false)]
    public void NamesOneRepositoryOnItsHost_HoldsForAGuidAlone(string repositoryId, bool expected)
    {
        var key = new PullRequestReviewSuppressionKey(Guid.NewGuid(), "https://git.example.com", "acme", repositoryId, 42);

        Assert.Equal(expected, key.NamesOneRepositoryOnItsHost);
    }
}
