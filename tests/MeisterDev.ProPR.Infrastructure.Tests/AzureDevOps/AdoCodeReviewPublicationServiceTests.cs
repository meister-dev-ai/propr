// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Azure.Core;
using MeisterDev.Ai.Providers.Egress;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public sealed class AdoCodeReviewPublicationServiceTests
{
    [Fact]
    public void ProviderAdapters_RegisterAzureDevOpsPublicationUnderNeutralInterface()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();

        services.AddSingleton(Substitute.For<IClientScmConnectionRepository>());
        services.AddSingleton(Substitute.For<IClientScmScopeRepository>());
        services.AddSingleton(Substitute.For<IAdoCommentPoster>());

        // The posture the composed host registers, which the Azure DevOps connection takes its transport from.
        services.AddSingleton(EgressUrlPolicy.Locked);

        services.AddAzureDevOpsProviderAdapters();
        services.AddAzureDevOpsInfrastructureServices(configuration, Substitute.For<TokenCredential>());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var publicationService = scope.ServiceProvider
            .GetServices<ICodeReviewPublicationService>()
            .Single(service => service.Provider == ScmProvider.AzureDevOps);

        Assert.IsType<AdoCodeReviewPublicationService>(publicationService);
    }

    [Theory]
    [InlineData(FindingBadgeStyle.ShieldsIo)]
    [InlineData(FindingBadgeStyle.Plain)]
    public async Task PublishReviewAsync_PassesCompareIterationContextToCommentPoster(FindingBadgeStyle style)
    {
        var clientId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid().ToString("D");
        var connectionId = Guid.NewGuid();
        var scopeId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/org-one");
        var repository = new RepositoryRef(host, repositoryId, "project-1", "project-1");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "base-sha", "7", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "reviewer-guid", "meister-bot", "Meister Bot", true);
        var result = new ReviewResult("Looks solid.", []);
        IReadOnlyList<PrCommentThread> existingThreads =
        [
            new("12", "/src/Foo.cs", 14, [new PrThreadComment("Bot", "Existing thread")]),
        ];

        var publicationContext = new ReviewPublicationContext(
            review,
            revision,
            reviewer,
            existingThreads,
            new AzureDevOpsPublicationContext(3)) { FindingBadgeStyle = style };

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmConnectionDto(
                    connectionId,
                    clientId,
                    ScmProvider.AzureDevOps,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.OAuthClientCredentials,
                    "Azure DevOps",
                    true,
                    "verified",
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var scopeRepository = Substitute.For<IClientScmScopeRepository>();
        scopeRepository.GetByConnectionIdAsync(clientId, connectionId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmScopeDto(
                    scopeId,
                    clientId,
                    connectionId,
                    "organization",
                    "org-one",
                    host.HostBaseUrl,
                    "Org One",
                    "verified",
                    true,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var commentPoster = Substitute.For<IAdoCommentPoster>();
        commentPoster.PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                Arg.Is<AzureDevOpsPublicationContext?>(ctx => ctx!.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity == reviewer),
                false,
                Arg.Any<CancellationToken>(), style)
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty()));

        var sut = new AdoCodeReviewPublicationService(
            connectionRepository,
            scopeRepository,
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            commentPoster);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer, CancellationToken.None, publicationContext);

        await commentPoster.Received(1)
            .PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                Arg.Is<AzureDevOpsPublicationContext?>(ctx => ctx!.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity == reviewer),
                false,
                Arg.Any<CancellationToken>(), style);
    }

    [Fact]
    public async Task PublishReviewAsync_PassesPublicationIdentityToCommentPosterForSummarySuppressionFallback()
    {
        var clientId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid().ToString("D");
        var connectionId = Guid.NewGuid();
        var scopeId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/org-one");
        var repository = new RepositoryRef(host, repositoryId, "project-1", "project-1");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "base-sha", "7", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "configured-reviewer", "configured-reviewer", "Configured Reviewer", false);
        var publicationIdentity = new ReviewerIdentity(host, "meister-bot", "meister-bot", "Meister Bot", false);
        var result = new ReviewResult("Looks solid.", []);
        IReadOnlyList<PrCommentThread> existingThreads =
        [
            new("12", null, null, [new PrThreadComment("Meister Bot", "**AI Review Summary**")]),
        ];

        var publicationContext = new ReviewPublicationContext(
            review,
            revision,
            publicationIdentity,
            existingThreads,
            new AzureDevOpsPublicationContext(3));

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmConnectionDto(
                    connectionId,
                    clientId,
                    ScmProvider.AzureDevOps,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.OAuthClientCredentials,
                    "Azure DevOps",
                    true,
                    "verified",
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var scopeRepository = Substitute.For<IClientScmScopeRepository>();
        scopeRepository.GetByConnectionIdAsync(clientId, connectionId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmScopeDto(
                    scopeId,
                    clientId,
                    connectionId,
                    "organization",
                    "org-one",
                    host.HostBaseUrl,
                    "Org One",
                    "verified",
                    true,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var commentPoster = Substitute.For<IAdoCommentPoster>();
        commentPoster.PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                Arg.Is<AzureDevOpsPublicationContext?>(ctx => ctx!.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity != null && identity.DisplayName == "Meister Bot"),
                false,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty()));

        var sut = new AdoCodeReviewPublicationService(
            connectionRepository,
            scopeRepository,
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            commentPoster);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer, CancellationToken.None, publicationContext);

        await commentPoster.Received(1)
            .PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                Arg.Is<AzureDevOpsPublicationContext?>(ctx => ctx!.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity != null && identity.DisplayName == "Meister Bot"),
                false,
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishReviewAsync_AsksThePosterToReplyInTheSummaryThread_ForAnAdmissionRefusal()
    {
        var clientId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid().ToString("D");
        var connectionId = Guid.NewGuid();
        var scopeId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/org-one");
        var repository = new RepositoryRef(host, repositoryId, "project-1", "project-1");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var revision = new ReviewRevision("head-sha", "base-sha", "base-sha", "7", "base-sha...head-sha");
        var reviewer = new ReviewerIdentity(host, "meister-bot", "meister-bot", "Meister Bot", true);
        var result = new ReviewResult("Review not started: 312 changed files exceed the limit of 150.", []);
        IReadOnlyList<PrCommentThread> existingThreads =
        [
            new("12", null, null, [new PrThreadComment("Meister Bot", "**AI Review Summary**")]),
        ];

        // The refusal's whole message is the summary. Without the reply request the poster would leave the
        // existing bot summary thread alone and the author would see no notice at all.
        var publicationContext = new ReviewPublicationContext(
            review,
            revision,
            reviewer,
            existingThreads,
            new AzureDevOpsPublicationContext(CompareToIterationId: 3),
            ReplyInExistingSummaryThread: true);

        var connectionRepository = Substitute.For<IClientScmConnectionRepository>();
        connectionRepository.GetByClientIdAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmConnectionDto(
                    connectionId,
                    clientId,
                    ScmProvider.AzureDevOps,
                    host.HostBaseUrl,
                    ScmAuthenticationKind.OAuthClientCredentials,
                    "Azure DevOps",
                    true,
                    "verified",
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var scopeRepository = Substitute.For<IClientScmScopeRepository>();
        scopeRepository.GetByConnectionIdAsync(clientId, connectionId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new ClientScmScopeDto(
                    scopeId,
                    clientId,
                    connectionId,
                    "organization",
                    "org-one",
                    host.HostBaseUrl,
                    "Org One",
                    "verified",
                    true,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow),
            ]);

        var commentPoster = Substitute.For<IAdoCommentPoster>();
        commentPoster.PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                Arg.Is<AzureDevOpsPublicationContext?>(context => context != null && context.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity == reviewer),
                true,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty()));

        var sut = new AdoCodeReviewPublicationService(
            connectionRepository,
            scopeRepository,
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            commentPoster);

        await sut.PublishReviewAsync(clientId, review, revision, result, reviewer, CancellationToken.None, publicationContext);

        await commentPoster.Received(1)
            .PostAsync(
                host.HostBaseUrl,
                "project-1",
                repositoryId,
                review.Number,
                7,
                result,
                clientId,
                Arg.Is<IReadOnlyList<PrCommentThread>?>(threads => threads == existingThreads),
                // The context this review carries reaches the poster, so the notice is posted against the
                // iteration the refusal was measured on.
                Arg.Is<AzureDevOpsPublicationContext?>(context => context != null && context.CompareToIterationId == 3),
                Arg.Is<ReviewerIdentity?>(identity => identity == reviewer),
                true,
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public void PublishReviewAsync_RenderingUsesSafeReadableFormattingContract()
    {
        var rendered = HtmlSanitizer.RenderForDisplay(
            "Run dotnet \"$ProCursorDll\" and remove <script>alert('xss')</script>.",
            ReviewBodyRenderingMode.ThreadReply);

        Assert.Contains("\"$ProCursorDll\"", rendered.RenderedText);
        Assert.DoesNotContain("&quot;", rendered.RenderedText);
        Assert.Equal(-1, rendered.RenderedText.IndexOf("<script>", StringComparison.Ordinal));
        Assert.True(rendered.ContainsUnsafeMarkup);
    }
}
