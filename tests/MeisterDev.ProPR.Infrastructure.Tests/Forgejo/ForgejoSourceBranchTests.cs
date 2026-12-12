// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

public sealed class ForgejoSourceBranchTests
{
    // Forgejo answers refs/pull/{number}/head in ref when the source branch no longer exists. Only then does the label
    // replace the reference; an existing branch keeps the reference also when the label differs, and a missing label
    // keeps the reference that Forgejo answered.
    [Theory]
    [InlineData("feature/login", "feature/login", "feature/login")]
    [InlineData("feature/login", "other", "feature/login")]
    [InlineData("refs/pull/7/head", "feature/login", "feature/login")]
    [InlineData("refs/pull/7/head", null, "refs/pull/7/head")]
    [InlineData("refs/pull/7/head", " ", "refs/pull/7/head")]
    [InlineData(null, "feature/login", null)]
    public void NameOf_ReferenceAndLabel_ReturnsTheNameOfTheBranch(string? reference, string? label, string? expected)
    {
        Assert.Equal(expected, ForgejoSourceBranch.NameOf(reference, label));
    }
}
