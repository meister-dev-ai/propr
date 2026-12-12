// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.Reviewing.Contracts;
using MeisterDev.ProPR.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MeisterDev.ProPR.Api.Features.Reviewing.Intake.Controllers;

/// <summary>The validation that the requests to start and to stop reviews by coordinates share.</summary>
internal static class ReviewCoordinatesRequestValidation
{
    /// <summary>The error of a request that lacks a coordinate.</summary>
    public const string RequiredMessage = "providerScopePath, providerProjectKey, repositoryId and pullRequestId are required.";

    /// <summary>The error of a request body that cannot be read as the four coordinates.</summary>
    public const string UnreadableMessage =
        "The request body must be a JSON object with the strings providerScopePath, providerProjectKey and repositoryId and the number pullRequestId.";

    /// <summary>
    ///     Returns the error of a request that lacks a coordinate or has a coordinate longer than the column that stores
    ///     it, or null for a valid request, whose coordinates <paramref name="coordinates" /> then holds. The lengths are
    ///     compared without surrounding whitespace, which the stores remove.
    /// </summary>
    public static string? Validate(SubmitReviewByCoordinatesRequest? request, out ReviewCoordinates coordinates)
    {
        coordinates = default;
        if (request is null ||
            string.IsNullOrWhiteSpace(request.ProviderScopePath) ||
            string.IsNullOrWhiteSpace(request.ProviderProjectKey) ||
            string.IsNullOrWhiteSpace(request.RepositoryId) ||
            request.PullRequestId is not { } pullRequestId ||
            pullRequestId < 1)
        {
            return RequiredMessage;
        }

        if (request.ProviderScopePath.Trim().Length > PullRequestReviewSuppressionKey.MaxProviderScopePathLength ||
            request.ProviderProjectKey.Trim().Length > PullRequestReviewSuppressionKey.MaxProviderProjectKeyLength ||
            request.RepositoryId.Trim().Length > PullRequestReviewSuppressionKey.MaxRepositoryIdLength)
        {
            return $"providerScopePath and providerProjectKey can have at most {PullRequestReviewSuppressionKey.MaxProviderScopePathLength} " +
                   $"characters, and repositoryId at most {PullRequestReviewSuppressionKey.MaxRepositoryIdLength}.";
        }

        coordinates = new ReviewCoordinates(request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, pullRequestId);
        return null;
    }
}

/// <summary>The coordinates of a valid request to start or stop reviews, as the request supplied them.</summary>
internal readonly record struct ReviewCoordinates(string ProviderScopePath, string ProviderProjectKey, string RepositoryId, int PullRequestId);

/// <summary>
///     Answers a request to start or stop reviews by coordinates whose body cannot be read, such as a missing body or a
///     <c>pullRequestId</c> that is not a number, with the <see cref="ReviewCoordinatesErrorResponse" /> that the actions
///     return for an incomplete request.
/// </summary>
/// <remarks>
///     For a failed model binding, <c>[ApiController]</c> returns a validation problem response from a filter with the
///     order -2000, before the action runs. This filter has a lower order, so it runs first and both actions answer
///     every invalid request with one 400 shape.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ReviewCoordinatesBindingErrorAttribute : ActionFilterAttribute
{
    public ReviewCoordinatesBindingErrorAttribute()
    {
        this.Order = -2001;
    }

    /// <inheritdoc />
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.ModelState.IsValid)
        {
            context.Result = new BadRequestObjectResult(new ReviewCoordinatesErrorResponse(ReviewCoordinatesRequestValidation.UnreadableMessage));
        }
    }
}
