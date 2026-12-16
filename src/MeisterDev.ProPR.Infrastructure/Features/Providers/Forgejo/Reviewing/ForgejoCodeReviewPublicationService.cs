// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

internal sealed class ForgejoCodeReviewPublicationService(
    ForgejoConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory,
    IPostedCommentComposer composer) : ICodeReviewPublicationService
{
    private static readonly ActivitySource ActivitySource = new("MeisterProPR.Infrastructure");

    public ScmProvider Provider => ScmProvider.Forgejo;

    public async Task<ReviewCommentPostingDiagnosticsDto> PublishReviewAsync(
        Guid clientId,
        CodeReviewRef review,
        ReviewRevision revision,
        ReviewResult result,
        ReviewerIdentity reviewer,
        CancellationToken ct = default,
        ReviewPublicationContext? publicationContext = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        using var activity = ActivitySource.StartActivity("ForgejoCodeReviewPublicationService.PublishReview");
        activity?.SetTag("scm.provider", ScmProvider.Forgejo.ToString());
        activity?.SetTag("provider.host", review.Repository.Host.HostBaseUrl);
        activity?.SetTag("review.number", review.Number);
        activity?.SetTag("publication.author.login", reviewer.Login);

        var context = await connectionVerifier.VerifyAsync(clientId, review.Repository.Host, ct);
        await this.DeletePendingReviewsAsync(review, reviewer, context.Connection.Secret, publicationContext, ct);
        var payload = BuildPayload(revision, result, composer, publicationContext?.FindingBadgeStyle ?? FindingBadgeStyle.ShieldsIo);
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                review.Repository.Host,
                $"/repos/{ForgejoCodeReviewQueryService.BuildRepositoryPath(review.Repository)}/pulls/{review.Number}/reviews"),
            context.Connection.Secret,
            HttpMethod.Post);
        request.Content = JsonContent.Create(payload);

        await ReviewPublicationContext.BeforeProviderWriteAsync(publicationContext, ct);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);
        var responseBody = await ReadFailureDetailAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(BuildFailureMessage("Forgejo review publication authentication failed.", responseBody));
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                BuildFailureMessage(
                    $"Forgejo review publication failed with status {(int)response.StatusCode}.",
                    responseBody));
        }

        // Best-effort capture of the created provider comment ids. The crawler keys retained comments on
        // each review comment's id (from the per-review comments endpoint), not the review id, so the
        // ids are fetched with a follow-up read. Any failure leaves PostedComments empty without
        // disrupting publishing.
        var postedComments = await this.TryCapturePostedCommentsAsync(
            review,
            context.Connection.Secret,
            response,
            ct);

        return ReviewCommentPostingDiagnosticsDto.Empty(
                result.Comments.Count + result.CarriedForwardCandidatesSkipped,
                result.CarriedForwardCandidatesSkipped) with
            {
                PostedCount = result.Comments.Count,
                PostedComments = postedComments,
            };
    }

    private async Task<IReadOnlyList<PostedReviewCommentRef>> TryCapturePostedCommentsAsync(
        CodeReviewRef review,
        string secret,
        HttpResponseMessage reviewResponse,
        CancellationToken ct)
    {
        try
        {
            var createdReview = await reviewResponse.Content
                .ReadFromJsonAsync<ForgejoCreatedReviewResponse>(ct);
            if (createdReview?.Id is not { } reviewId)
            {
                return [];
            }

            var reviewIdText = reviewId.ToString(CultureInfo.InvariantCulture);
            using var commentsRequest = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                ForgejoConnectionVerifier.BuildApiUri(
                    review.Repository.Host,
                    $"/repos/{ForgejoCodeReviewQueryService.BuildRepositoryPath(review.Repository)}/pulls/{review.Number}/reviews/{reviewIdText}/comments"),
                secret);
            using var commentsResponse = await httpClientFactory.CreateClient("ForgejoProvider")
                .SendAsync(commentsRequest, ct);
            if (!commentsResponse.IsSuccessStatusCode)
            {
                return [];
            }

            var comments = await commentsResponse.Content
                .ReadFromJsonAsync<IReadOnlyList<ForgejoCreatedReviewCommentResponse>>(ct);
            if (comments is null || comments.Count == 0)
            {
                return [];
            }

            return comments
                .Where(comment => comment.Id is not null)
                .Select(comment => new PostedReviewCommentRef(
                    comment.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    reviewIdText,
                    string.IsNullOrWhiteSpace(comment.Path) ? null : comment.Path,
                    comment.Line ?? comment.OriginalPosition))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task DeletePendingReviewsAsync(
        CodeReviewRef review,
        ReviewerIdentity author,
        string secret,
        ReviewPublicationContext? publicationContext,
        CancellationToken ct)
    {
        var repositoryPath = ForgejoCodeReviewQueryService.BuildRepositoryPath(review.Repository);
        using var listRequest = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                review.Repository.Host,
                $"/repos/{repositoryPath}/pulls/{review.Number}/reviews",
                "limit=100"),
            secret);
        using var listResponse = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(listRequest, ct);
        var listResponseBody = await ReadFailureDetailAsync(listResponse, ct);
        if (!listResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                BuildFailureMessage(
                    $"Forgejo review cleanup failed while listing existing reviews with status {(int)listResponse.StatusCode}.",
                    listResponseBody));
        }

        var reviews = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<ForgejoPullReviewSummary>>(ct)
                      ?? [];
        foreach (var pendingReview in reviews.Where(candidate =>
                     IsPendingReview(candidate) && IsOwnedByReviewer(candidate, author)))
        {
            await ReviewPublicationContext.BeforeProviderWriteAsync(publicationContext, ct);
            using var deleteRequest = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                ForgejoConnectionVerifier.BuildApiUri(
                    review.Repository.Host,
                    $"/repos/{repositoryPath}/pulls/{review.Number}/reviews/{pendingReview.Id}"),
                secret,
                HttpMethod.Delete);
            using var deleteResponse =
                await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(deleteRequest, ct);
            var deleteResponseBody = await ReadFailureDetailAsync(deleteResponse, ct);
            if (deleteResponse.StatusCode != HttpStatusCode.NoContent)
            {
                throw new InvalidOperationException(
                    BuildFailureMessage(
                        $"Forgejo review cleanup failed while deleting pending review {pendingReview.Id} with status {(int)deleteResponse.StatusCode}.",
                        deleteResponseBody));
            }
        }
    }

    private static bool IsPendingReview(ForgejoPullReviewSummary review)
    {
        return string.Equals(review.State, "PENDING", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOwnedByReviewer(ForgejoPullReviewSummary review, ReviewerIdentity author)
    {
        return review.User is not null
               && ((review.User.Id.HasValue && string.Equals(
                       review.User.Id.Value.ToString(),
                       author.ExternalUserId,
                       StringComparison.OrdinalIgnoreCase))
                   || (!string.IsNullOrWhiteSpace(review.User.Login) && string.Equals(
                       review.User.Login,
                       author.Login,
                       StringComparison.OrdinalIgnoreCase)));
    }

    private static ForgejoCreatePullReviewRequest BuildPayload(
        ReviewRevision revision,
        ReviewResult result,
        IPostedCommentComposer composer, FindingBadgeStyle badgeStyle = FindingBadgeStyle.ShieldsIo)
    {
        var summaryBuilder = new StringBuilder();
        summaryBuilder.AppendLine($"## {ReviewSummaryTextFormatter.Heading}");
        summaryBuilder.AppendLine();
        summaryBuilder.Append(ReviewFindingPriority.FormatLead(result, ForgejoFindingCommentRenderer.RenderText));
        summaryBuilder.AppendLine(ReviewFindingTextFormatter.CloseOpenFences(ForgejoFindingCommentRenderer.RenderText(result.Summary)));
        summaryBuilder.AppendLine();
        summaryBuilder.AppendLine(
            ReviewSummaryTextFormatter.Format(
                result, includeFilelessFindingDetails: true, findingRenderer: comment => ForgejoFindingCommentRenderer.Format(comment, badgeStyle: badgeStyle),
                renderText: ForgejoFindingCommentRenderer.RenderText));

        var inlineComments = new List<ForgejoCreatePullReviewComment>();
        foreach (var comment in result.Comments)
        {
            if (!string.IsNullOrWhiteSpace(comment.FilePath) && comment.LineNumber.HasValue &&
                comment.LineNumber.Value > 0)
            {
                inlineComments.Add(
                    new ForgejoCreatePullReviewComment(
                        composer.AppendRendered(
                            ForgejoFindingCommentRenderer.Format(comment, badgeStyle),
                            ForgejoFindingCommentRenderer.RenderText),
                        NormalizePath(comment.FilePath),
                        comment.LineNumber.Value,
                        0));
            }
        }

        ContextBudgetSummarySections.Append(summaryBuilder, result, ForgejoFindingCommentRenderer.RenderText);

        return new ForgejoCreatePullReviewRequest(
            composer.AppendRendered(summaryBuilder.ToString().Trim(), ForgejoFindingCommentRenderer.RenderText),
            LooksLikeCommitSha(revision.HeadSha) ? revision.HeadSha : null,
            "COMMENT",
            inlineComments.Count == 0 ? null : inlineComments);
    }

    private static bool LooksLikeCommitSha(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length is < 7 or > 64)
        {
            return false;
        }

        foreach (var character in trimmed)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizePath(string path)
    {
        return path.Trim().TrimStart('/');
    }


    private static string BuildFailureMessage(string message, string? responseBody)
    {
        return string.IsNullOrWhiteSpace(responseBody)
            ? message
            : $"{message} Response: {responseBody}";
    }

    private static async Task<string?> ReadFailureDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content is null)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var singleLineBody = body.ReplaceLineEndings(" ").Trim();
        return singleLineBody.Length <= 240
            ? singleLineBody
            : singleLineBody[..240] + "...";
    }

    private sealed record ForgejoCreatePullReviewRequest(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("commit_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitId,
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("comments")]
        IReadOnlyList<ForgejoCreatePullReviewComment>? Comments);

    private sealed record ForgejoCreatePullReviewComment(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("new_position")]
        int NewPosition,
        [property: JsonPropertyName("old_position")]
        int OldPosition);

    private sealed record ForgejoCreatedReviewResponse([property: JsonPropertyName("id")] long? Id);

    private sealed record ForgejoCreatedReviewCommentResponse(
        [property: JsonPropertyName("id")] int? Id,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("position")]
        int? Position,
        [property: JsonPropertyName("original_position")]
        int? OriginalPosition)
    {
        [JsonPropertyName("diff_hunk")]
        public string? DiffHunk { get; init; }

        [JsonPropertyName("extra_lines_count")]
        public int? ExtraLines { get; init; }

        /// <summary>The line on the new side in the revision on which the author wrote the comment.</summary>
        [JsonIgnore]
        public int? Line => ForgejoCommentLine.OnNewSide(this.Position, this.DiffHunk, this.ExtraLines);
    }

    private sealed record ForgejoPullReviewSummary(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("user")] ForgejoReviewUserSummary? User);

    private sealed record ForgejoReviewUserSummary(
        [property: JsonPropertyName("id")] long? Id,
        [property: JsonPropertyName("login")] string? Login);
}
