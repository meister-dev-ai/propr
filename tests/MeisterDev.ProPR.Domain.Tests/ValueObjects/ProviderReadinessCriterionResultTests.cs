// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Domain.Tests.ValueObjects;

public sealed class ProviderReadinessCriterionResultTests
{
    [Fact]
    public void Constructor_WithValidArguments_PersistsValues()
    {
        var result = new ProviderReadinessCriterionResult(
            "connection.reviewerIdentity",
            "connection",
            "unsatisfied",
            "Reviewer-trigger identity is optional; leaving it empty keeps baseline automatic PR processing enabled.");

        Assert.Equal("connection.reviewerIdentity", result.CriterionKey);
        Assert.Equal("connection", result.Scope);
        Assert.Equal("unsatisfied", result.Status);
    }

    [Fact]
    public void Constructor_WithMissingSummary_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            new ProviderReadinessCriterionResult("criterion", "scope", "status", string.Empty));
    }
}
