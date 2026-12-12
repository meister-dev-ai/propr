// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

internal sealed class AdoCodeReviewPublicationService(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    VssConnectionFactory connectionFactory,
    IAdoCommentPoster commentPoster) : ICodeReviewPublicationService
{
    private static readonly ActivitySource ActivitySource = new("MeisterProPR.Infrastructure");

    internal Func<string, CancellationToken, Task<GitHttpClient>>? GitClientResolver { get; set; }

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public async Task<ReviewCommentPostingDiagnosticsDto> PublishReviewAsync(
        Guid clientId,
        CodeReviewRef review,
        ReviewRevision revision,
        ReviewResult result,
        ReviewerIdentity reviewer,
        CancellationToken ct = default,
        ReviewPublicationContext? publicationContext = null)
    {
        EnsureAzureDevOps(review.Repository.Host);

        using var activity = ActivitySource.StartActivity("AdoCodeReviewPublicationService.PublishReview");
        activity?.SetTag("scm.provider", ScmProvider.AzureDevOps.ToString());
        activity?.SetTag("provider.host", review.Repository.Host.HostBaseUrl);
        activity?.SetTag("review.number", review.Number);
        activity?.SetTag("publication.author.login", reviewer.Login);

        var projectId = ResolveProjectId(review.Repository);
        Exception? lastException = null;

        foreach (var organizationUrl in await ResolveOrganizationUrlsAsync(
                     connectionRepository,
                     scopeRepository,
                     clientId,
                     review.Repository.Host,
                     ct))
        {
            try
            {
                var iterationId = await this.ResolveIterationIdAsync(
                    clientId,
                    organizationUrl,
                    projectId,
                    review,
                    revision,
                    ct);

                var adoContext = publicationContext?.GetProviderSpecificContext<AzureDevOpsPublicationContext>();
                if (publicationContext?.CurrentHeadSha == revision.HeadSha)
                {
                    adoContext = (adoContext ?? new AzureDevOpsPublicationContext(null)) with { SourceHeadSha = revision.HeadSha };
                }

                if (publicationContext?.BeforeProviderWrite is { } beforeWrite)
                {
                    adoContext = (adoContext ?? new AzureDevOpsPublicationContext(null)) with { BeforeWrite = beforeWrite };
                }

                return await commentPoster.PostAsync(
                    organizationUrl,
                    projectId,
                    review.Repository.ExternalRepositoryId,
                    review.Number,
                    iterationId,
                    result,
                    clientId,
                    publicationContext?.ExistingThreads,
                    adoContext,
                    publicationContext?.AuthorizedPublicationIdentity,
                    publicationContext?.ReplyInExistingSummaryThread ?? false,
                    ct,
                    publicationContext?.FindingBadgeStyle ?? FindingBadgeStyle.ShieldsIo);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastException = ex;
            }
        }

        throw lastException ?? new InvalidOperationException(
            "Azure DevOps review publication could not resolve an enabled organization scope for the repository host.");
    }

    private async Task<int> ResolveIterationIdAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        CodeReviewRef review,
        ReviewRevision revision,
        CancellationToken ct)
    {
        if (int.TryParse(
                revision.ProviderRevisionId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var iterationId) && iterationId > 0)
        {
            return iterationId;
        }

        var gitClient = await ResolveGitClientAsync(
            connectionFactory,
            connectionRepository,
            this.GitClientResolver,
            clientId,
            organizationUrl,
            ct);
        var iterations = await gitClient.GetPullRequestIterationsAsync(
            projectId,
            review.Repository.ExternalRepositoryId,
            review.Number,
            false,
            null,
            ct);

        var latestIterationId = iterations
            .Select(iteration => iteration.Id ?? 0)
            .DefaultIfEmpty(0)
            .Max();

        if (latestIterationId > 0)
        {
            return latestIterationId;
        }

        throw new InvalidOperationException("Azure DevOps review publication could not resolve a pull request iteration.");
    }
}
