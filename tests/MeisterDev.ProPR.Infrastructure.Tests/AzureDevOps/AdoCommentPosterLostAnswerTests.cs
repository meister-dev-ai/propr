// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     The poster writes a review on a pull request whose answer to one comment is lost. The result of the review holds the ids of
///     all comments that exist, and it reports a comment that does not exist.
/// </summary>
public sealed class AdoCommentPosterLostAnswerTests
{
    private const string Organization = "https://dev.azure.com/testorg";
    private const string LostFinding = "The total ignores the discount.";

    private static readonly Guid Reviewer = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");

    private readonly GitHttpClient _client = Substitute.For<GitHttpClient>(new Uri(Organization), new VssCredentials());
    private readonly List<GitPullRequestCommentThread> _pullRequest = [];
    private int _writesOfTheLostFinding;

    public AdoCommentPosterLostAnswerTests()
    {
        this._client.GetPullRequestIterationChangesAsync(
                "project", "repository", 7, 3, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
                new GitPullRequestIterationChanges
                {
                    ChangeEntries = [new GitPullRequestChange { ChangeTrackingId = 4, Item = new GitItem { Path = "/src/pricing.ts" } }],
                });
        this._client.GetThreadsAsync("repository", 7, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(_ => [.. this._pullRequest]);
    }

    [Fact]
    public async Task PostAsync_CommentStoredWithoutAnAnswer_IsRecordedOnceWithItsId()
    {
        this.AnswerWrites(LostWrite.StoredWithoutAnAnswer);

        var diagnostics = await this.PostReviewAsync();

        Assert.Equal(["1", "2", "3"], diagnostics.PostedComments.Select(comment => comment.ProviderThreadId));
        Assert.Equal(2, diagnostics.PostedCount);
        Assert.Equal(0, diagnostics.FailedCount);
        Assert.Equal(3, this._pullRequest.Count);
        Assert.Equal(1, this._writesOfTheLostFinding);
    }

    [Fact]
    public async Task PostAsync_CommentNotStoredOnTheFirstAttempt_IsPostedAgainAndRecordedOnce()
    {
        this.AnswerWrites(LostWrite.StoredOnTheSecondAttempt);

        var diagnostics = await this.PostReviewAsync();

        Assert.Equal(["1", "2", "3"], diagnostics.PostedComments.Select(comment => comment.ProviderThreadId));
        Assert.Equal(2, diagnostics.PostedCount);
        Assert.Equal(0, diagnostics.FailedCount);
        Assert.Equal(3, this._pullRequest.Count);
        Assert.Equal(2, this._writesOfTheLostFinding);
    }

    [Fact]
    public async Task PostAsync_CommentNeverStored_IsReportedAsAFailureAndTheOthersArePosted()
    {
        this.AnswerWrites(LostWrite.NeverStored);

        var diagnostics = await this.PostReviewAsync();

        Assert.Equal(["1", "2"], diagnostics.PostedComments.Select(comment => comment.ProviderThreadId));
        var failure = Assert.Single(diagnostics.PostingFailures);
        Assert.Equal(("/src/pricing.ts", 12), (failure.FilePath, failure.Line));
        Assert.Contains("did not confirm", failure.Error, StringComparison.Ordinal);
        Assert.Equal(2, this._writesOfTheLostFinding);
    }

    private void AnswerWrites(LostWrite lostWrite) =>
        this._client.CreateThreadAsync(Arg.Any<GitPullRequestCommentThread>(), "repository", 7, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var thread = call.Arg<GitPullRequestCommentThread>();
                var opening = Assert.Single(thread.Comments);
                var lost = opening.Content.Contains(LostFinding, StringComparison.Ordinal);
                var attempt = lost ? ++this._writesOfTheLostFinding : 0;
                var answered = !lost || (lostWrite == LostWrite.StoredOnTheSecondAttempt && attempt == 2);
                if (answered || lostWrite == LostWrite.StoredWithoutAnAnswer)
                {
                    thread.Id = this._pullRequest.Count + 1;
                    opening.Id = 1;
                    opening.Author = new IdentityRef { Id = Reviewer.ToString("D") };
                    opening.PublishedDate = DateTime.UtcNow;
                    this._pullRequest.Add(thread);
                }

                if (answered)
                {
                    return thread;
                }

                throw new VssServiceResponseException(HttpStatusCode.GatewayTimeout, "Gateway Timeout", null);
            });

    private Task<ReviewCommentPostingDiagnosticsDto> PostReviewAsync()
    {
        var poster = new AdoCommentPoster(
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            Substitute.For<IClientScmConnectionRepository>(),
            TestPostedCommentComposer.Default)
        {
            OpenSession = (_, _, _) => Task.FromResult(new AdoCommentSession(this._client, Reviewer)),
            SettlingTime = TimeSpan.Zero,
        };
        var review = new ReviewResult(
            "Two findings.",
            [
                new ReviewComment("/src/pricing.ts", 12, CommentSeverity.Error, LostFinding),
                new ReviewComment("/src/pricing.ts", 12, CommentSeverity.Warning, "The method is never called."),
            ]);

        return poster.PostAsync(Organization, "project", "repository", 7, 3, review);
    }

    /// <summary>What happens to the writes of the finding whose answer is lost.</summary>
    private enum LostWrite
    {
        /// <summary>Azure DevOps stores the first write, and its answer is lost.</summary>
        StoredWithoutAnAnswer,

        /// <summary>The first write is lost without a comment, and the second write succeeds.</summary>
        StoredOnTheSecondAttempt,

        /// <summary>Both writes are lost without a comment.</summary>
        NeverStored,
    }
}
