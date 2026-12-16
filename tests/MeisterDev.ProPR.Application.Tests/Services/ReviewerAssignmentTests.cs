// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewerAssignmentTests
{
    private readonly IClientRegistry clients = Substitute.For<IClientRegistry>();
    private readonly IScmProviderRegistry providers = Substitute.For<IScmProviderRegistry>();
    private readonly IReviewAssignmentService assignments = Substitute.For<IReviewAssignmentService>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);
    private readonly ReviewerIdentity reviewer;

    public ReviewerAssignmentTests()
    {
        this.reviewer = new ReviewerIdentity(this.job.ProviderHost, "id-1", "propr", "ProPR", true);
        this.providers.GetReviewAssignmentService(Arg.Any<ScmProvider>()).Returns(this.assignments);
    }

    [Fact]
    public async Task ResolvesTheConfiguredReviewerOfTheClient()
    {
        this.clients.GetReviewerIdentityAsync(this.job.ClientId, this.job.ProviderHost, Arg.Any<CancellationToken>()).Returns(this.reviewer);

        var resolved = await new ReviewerAssignment(this.clients, this.providers).ResolveConfiguredReviewerAsync(this.job, CancellationToken.None);

        Assert.Same(this.reviewer, resolved);
    }

    [Fact]
    public async Task AddsTheReviewerWhenTheProviderSupportsReviewAssignment()
    {
        this.providers.GetRegisteredCapabilities(this.job.Provider).Returns(["threadStatus", "reviewAssignment"]);

        await new ReviewerAssignment(this.clients, this.providers).AddOptionalReviewerAsync(this.job, this.reviewer, CancellationToken.None);

        await this.assignments.Received(1).AddOptionalReviewerAsync(
            this.job.ClientId, this.job.CodeReviewReference, this.reviewer, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, "reviewAssignment")]
    [InlineData(true, "ReviewAssignment")]
    [InlineData(true, null)]
    public async Task AddsNoReviewerWithoutAReviewerOrWithoutSupport(bool withReviewer, string? capability)
    {
        this.providers.GetRegisteredCapabilities(this.job.Provider).Returns(capability is null ? null! : new[] { capability });

        await new ReviewerAssignment(this.clients, this.providers)
            .AddOptionalReviewerAsync(this.job, withReviewer ? this.reviewer : null, CancellationToken.None);

        await this.assignments.DidNotReceiveWithAnyArgs().AddOptionalReviewerAsync(default, default!, default!, default);
    }
}
