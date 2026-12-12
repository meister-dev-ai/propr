// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.Reviewing.Contracts;
using MeisterDev.ProPR.Api.Features.Reviewing.Intake.Controllers;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.RestartReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.GetReviewJobStatus;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Reviewing.Intake;

/// <summary>The stop of the reviews of a pull request by its coordinates, which also pauses its automatic reviews.</summary>
public sealed class ReviewJobsControllerStopByCoordinatesTests
{
    private static readonly Guid ClientId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid UserId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private readonly IJobRepository _jobs = Substitute.For<IJobRepository>();
    private readonly IReviewJobCancellationRegistry _cancellation = Substitute.For<IReviewJobCancellationRegistry>();
    private readonly IPullRequestReviewSuppressionStore _suppressions = Substitute.For<IPullRequestReviewSuppressionStore>();

    [Theory]
    [InlineData(ClientRole.ClientUser)]
    [InlineData(ClientRole.ClientAdministrator)]
    public async Task StopReviewsByCoordinates_AsClientUserOrAbove_StopsTheRunningJobAndPausesAutomaticReviews(ClientRole role)
    {
        var job = this.RunningJob();

        var result = await this.Controller(role).StopReviewsByCoordinates(ClientId, Request(), this.Handler(), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ReviewsStoppedByCoordinatesResponse>(ok.Value);
        Assert.Equal([job.Id], response.StoppedJobIds);
        Assert.Equal("head-sha", response.HeadSha);
        await this._jobs.Received(1).SetStoppedAsync(job.Id, Arg.Any<CancellationToken>());
        this._cancellation.Received(1).Cancel(job.Id);
        await this._suppressions.Received(1).SuppressAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression =>
                suppression.Key == new PullRequestReviewSuppressionKey(ClientId, "https://git.example.com", "acme", "7", 42) &&
                suppression.HeadSha == "head-sha" &&
                suppression.SuppressedByUserId == UserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StopReviewsByCoordinates_AsClientViewer_ReturnsForbiddenWithoutStoppingOrPausing()
    {
        var job = this.RunningJob();

        var result = await this.Controller(ClientRole.ClientViewer).StopReviewsByCoordinates(ClientId, Request(), this.Handler(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(result).StatusCode);
        await this._jobs.DidNotReceive().SetStoppedAsync(job.Id, Arg.Any<CancellationToken>());
        await this._suppressions.DidNotReceiveWithAnyArgs().SuppressAsync(default!, default);
    }

    [Fact]
    public async Task StopReviewsByCoordinates_WithoutAuthenticatedCaller_ReturnsUnauthorized()
    {
        var result = await this.Controller(null, authenticated: false)
            .StopReviewsByCoordinates(ClientId, Request(), this.Handler(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsType<ObjectResult>(result).StatusCode);
        await this._suppressions.DidNotReceiveWithAnyArgs().SuppressAsync(default!, default);
    }

    [Theory]
    [InlineData(null, "acme", "7", 42)]
    [InlineData("https://git.example.com", " ", "7", 42)]
    [InlineData("https://git.example.com", "acme", "", 42)]
    [InlineData("https://git.example.com", "acme", "7", 0)]
    public async Task StopReviewsByCoordinates_WithIncompleteCoordinates_ReturnsBadRequest(
        string? scopePath,
        string? projectKey,
        string? repositoryId,
        int? pullRequestId)
    {
        var result = await this.Controller(ClientRole.ClientUser).StopReviewsByCoordinates(
            ClientId, new SubmitReviewByCoordinatesRequest(scopePath, projectKey, repositoryId, pullRequestId), this.Handler(), CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.IsType<ReviewCoordinatesErrorResponse>(badRequest.Value);
        await this._suppressions.DidNotReceiveWithAnyArgs().SuppressAsync(default!, default);
    }

    private static SubmitReviewByCoordinatesRequest Request() => new("https://git.example.com", "acme", "7", 42);

    private ReviewJob RunningJob()
    {
        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://git.example.com", "acme", "7", 42, 1) { Status = JobStatus.Processing };
        job.SetReviewRevision(new MeisterDev.ProPR.Domain.ValueObjects.ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"));
        this._jobs.GetActiveJobsForConfigAsync(ClientId, "https://git.example.com", "acme", Arg.Any<CancellationToken>()).Returns([job]);
        this._jobs.GetById(job.Id).Returns(job);
        this._jobs.SetStoppedAsync(job.Id, Arg.Any<CancellationToken>()).Returns(true);
        return job;
    }

    private StopReviewsByCoordinatesHandler Handler() => new(
        this._jobs,
        new StopReviewJobHandler(this._jobs, this._cancellation, NullLogger<StopReviewJobHandler>.Instance),
        this._suppressions,
        NullLogger<StopReviewsByCoordinatesHandler>.Instance);

    private ReviewJobsController Controller(ClientRole? role, bool authenticated = true)
    {
        var store = Substitute.For<IReviewJobIntakeStore>();
        var queue = Substitute.For<IReviewExecutionQueue>();
        var controller = new ReviewJobsController(
            new SubmitReviewJobHandler(store, queue, NullLogger<SubmitReviewJobHandler>.Instance),
            new RestartReviewJobHandler(this._jobs, queue, NullLogger<RestartReviewJobHandler>.Instance),
            new StopReviewJobHandler(this._jobs, this._cancellation, NullLogger<StopReviewJobHandler>.Instance),
            new GetReviewJobStatusHandler(store),
            new SubmitReviewByCoordinatesHandler(
                Substitute.For<ICrawlConfigurationRepository>(),
                Substitute.For<IWebhookConfigurationRepository>(),
                Substitute.For<IScmProviderRegistry>(),
                Substitute.For<IPullRequestSynchronizationService>(),
                NullLogger<SubmitReviewByCoordinatesHandler>.Instance),
            NullLogger<ReviewJobsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        controller.HttpContext.Request.Method = HttpMethods.Post;
        if (authenticated)
        {
            controller.HttpContext.Items["UserId"] = UserId.ToString();
        }

        if (role.HasValue)
        {
            controller.HttpContext.Items["ClientRoles"] = new Dictionary<Guid, ClientRole> { [ClientId] = role.Value };
        }

        return controller;
    }
}
