// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Execution.Services;

/// <summary>
///     Who the admission notice is published as: the reviewer identity configured on the client's connection, or the
///     fallback identity when the client configured none.
/// </summary>
public sealed class ReviewAdmissionNoticeTests
{
    [Fact]
    public async Task PostAsync_PublishesUnderTheConfiguredReviewerIdentity()
    {
        var job = CreateJob();
        var publication = Substitute.For<ICodeReviewPublicationService>();
        var clients = CreateClientRegistry(job, new ReviewerIdentity(job.ProviderHost, "42", "local_admin", "local_admin", isBot: false));

        await CreateNotice(job, publication, clients).PostAsync(job, "The repository is larger than this client allows.");

        var identity = CapturePublishedIdentity(publication);
        Assert.Equal("local_admin", identity.DisplayName);
    }

    // The fallback identity is named by the key of the connection, which matches no account, so a comment of a
    // person's account is never taken for the notice. The heading of the comment is fixed and does not show the key.
    [Fact]
    public async Task PostAsync_WithoutAConfiguredReviewerIdentity_PublishesUnderTheConnectionKey()
    {
        var job = CreateJob();
        var publication = Substitute.For<ICodeReviewPublicationService>();
        var clients = CreateClientRegistry(job, identity: null);
        var connectionKey = $"connection:{job.ClientId:D}:Forgejo:74:1";

        await CreateNotice(job, publication, clients).PostAsync(job, "The repository is larger than this client allows.");

        var identity = CapturePublishedIdentity(publication);
        Assert.Equal(connectionKey, identity.Login);
        Assert.Equal(connectionKey, identity.DisplayName);
        Assert.False(identity.IsBot);
    }

    // A client that switched posting off receives no comment from ProPR, and the refusal notice is such a comment.
    [Fact]
    public async Task PostAsync_WhenTheClientSwitchedPostingOff_PostsNothing()
    {
        var job = CreateJob();
        var publication = Substitute.For<ICodeReviewPublicationService>();
        var clients = CreateClientRegistry(job, identity: null);
        clients.ReviewSettings().WithPublication(settings => settings with { ScmCommentPostingEnabled = false });

        await CreateNotice(job, publication, clients).PostAsync(job, "The repository is larger than this client allows.");

        await publication.DidNotReceiveWithAnyArgs().PublishReviewAsync(default, default!, default!, default!, default!, default, default);
        await clients.Received(1).GetReviewSettingsAsync(job.ClientId, Arg.Any<CancellationToken>());
    }

    private static ReviewerIdentity CapturePublishedIdentity(ICodeReviewPublicationService publication)
    {
        var call = publication.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(ICodeReviewPublicationService.PublishReviewAsync));
        return call.GetArguments().OfType<ReviewerIdentity>().First();
    }

    private static ReviewAdmissionNotice CreateNotice(
        ReviewJob job,
        ICodeReviewPublicationService publication,
        IClientRegistry clients)
    {
        var providers = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        providers.GetCodeReviewPublicationService(job.Provider).Returns(publication);

        return new ReviewAdmissionNotice(providers, clients, NullLogger<ReviewAdmissionNotice>.Instance);
    }

    private static IClientRegistry CreateClientRegistry(ReviewJob job, ReviewerIdentity? identity)
    {
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithPublication(publication => publication with { ScmCommentPostingEnabled = true });
        clients.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(identity);
        return clients;
    }

    private static ReviewJob CreateJob()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://forgejo.example", "acme", "74", 1, 1);
        var host = new ProviderHostRef(ScmProvider.Forgejo, "https://forgejo.example");
        var repository = new RepositoryRef(host, "74", "acme", "acme/propr");
        job.SetProviderReviewContext(new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "1", 1));
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        return job;
    }
}
