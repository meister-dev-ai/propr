// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Provides the aggregated, pull-request-scoped review view (jobs, token breakdowns, and memory records).</summary>
[ApiController]
[Route("clients/{clientId:guid}")]
public sealed class PrReviewViewController(
    IPrReviewViewReader viewReader,
    IThreadMemoryRepository memoryRepository) : ControllerBase
{
    /// <summary>
    ///     Returns an aggregated view of all review jobs, token breakdowns, and memory records for a specific pull request.
    ///     Requires valid user authentication and access to the specified client.
    /// </summary>
    /// <param name="clientId">Owning client identifier.</param>
    /// <param name="query">Query-string parameters identifying the PR and pagination window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">PR view returned (empty DTO with zero jobs when the PR has no review jobs).</response>
    /// <response code="400">Missing or invalid parameters.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = "the pull request view")]
    [HttpGet("reviewing/pr-view")]
    [HttpGet("pr-view")]
    [ProducesResponseType(typeof(PrReviewViewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPrView(
        Guid clientId,
        [FromQuery] GetPrViewQuery query,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (string.IsNullOrWhiteSpace(query.ProviderScopePath) ||
            string.IsNullOrWhiteSpace(query.ProviderProjectKey) ||
            string.IsNullOrWhiteSpace(query.RepositoryId) ||
            query.PullRequestId is null or < 1)
        {
            return this.BadRequest(new { error = "providerScopePath, providerProjectKey, repositoryId and pullRequestId are required." });
        }

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var viewData = await viewReader.ReadAsync(
            clientId,
            query.ProviderScopePath,
            query.ProviderProjectKey,
            query.RepositoryId,
            query.PullRequestId.Value,
            page,
            pageSize,
            cancellationToken);
        var jobs = viewData.Jobs;

        var tokens = PrReviewRollup.AggregateTokens(jobs);
        var cost = PrReviewRollup.AggregateCost(tokens.Breakdown, tokens.UsageMissingFromBreakdown);
        var memories = await PrReviewRollup.ReadMemoriesAsync(
            memoryRepository,
            clientId,
            query.ProviderScopePath,
            query.ProviderProjectKey,
            query.RepositoryId,
            query.PullRequestId.Value,
            viewData.ContributingMemoryPayloads,
            cancellationToken);
        var threadPassCost = PrReviewRollup.AggregateThreadPassCost(viewData.ThreadPasses);
        var pendingReview = PrReviewRollup.ResolvePendingReview(viewData.Watermark);

        var dto = new PrReviewViewDto(
            query.ProviderScopePath,
            query.ProviderProjectKey,
            query.RepositoryId,
            query.PullRequestId.Value,
            jobs.Count,
            tokens.TotalInput,
            tokens.TotalOutput,
            tokens.Breakdown,
            tokens.BreakdownConsistent,
            jobs,
            memories.OriginatedMemoryCount,
            memories.OriginatedMemories,
            memories.ContributedMemoryCount,
            memories.ContributedMemories,
            cost.TotalEstimatedCostUsd,
            cost.CostIsApproximate,
            viewData.ThreadPasses,
            threadPassCost.TotalEstimatedCostUsd,
            threadPassCost.CostIsApproximate,
            pendingReview);

        return this.Ok(dto);
    }
}

/// <summary>Query string for <see cref="PrReviewViewController.GetPrView" />.</summary>
public sealed record GetPrViewQuery(
    [property: FromQuery(Name = "providerScopePath")]
    string? ProviderScopePath,
    [property: FromQuery(Name = "providerProjectKey")]
    string? ProviderProjectKey,
    [property: FromQuery(Name = "repositoryId")]
    string? RepositoryId,
    [property: FromQuery(Name = "pullRequestId")]
    int? PullRequestId,
    [property: FromQuery(Name = "page")] int Page = 1,
    [property: FromQuery(Name = "pageSize")]
    int PageSize = 20);
