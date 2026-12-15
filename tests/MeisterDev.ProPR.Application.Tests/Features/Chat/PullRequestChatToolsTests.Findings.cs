// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The tool that reads the stored findings of a ProPR review: the selected review, the thread of a published finding, the
///     withheld findings and the role that reads them, the filter, the keys and the parts of a long result.
/// </summary>
public sealed partial class PullRequestChatToolsTests
{
    private static readonly Guid NewestReview = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid OlderReview = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid RunningReview = Guid.Parse("30000000-0000-0000-0000-000000000004");

    private static ReviewResult StoredResult =>
        new(
            "Summary.",
            [
                new ReviewComment("src/cart.ts", 12, CommentSeverity.Error, "The total ignores the discount when the cart is empty.")
                {
                    RiskAssessment = new FindingRiskAssessment(
                        FindingImpact.High, FindingLikelihood.Likely, "The total is wrong.", "Every empty cart.", "review",
                        FindingRiskAssessment.CurrentRubricVersion,
                        FindingConfidence.Medium,
                        "Witness: line 12 adds the price."),
                    FindingClassification = new FindingTypeClassification(["correctness"], [], null, null, null, 1, FindingTypeClassification.ReviewSource),
                    ScopeRelation = ReviewCommentScopeRelation.OnChangedLine,
                    OriginPassKind = "Baseline",
                },
                new ReviewComment("src/cart.ts", 40, CommentSeverity.Suggestion, "Rename the variable sum to total."),
            ])
        {
            WithheldFindings =
            [
                new WithheldReviewFinding(
                    new ReviewComment("src/pay.ts", 7, CommentSeverity.Warning, "The refund can run twice.")
                    {
                        RelatedLocations = [new ReviewCommentLocation("src/refund.ts", 3)],
                    },
                    "missing_verified_claim_support"),
            ],
        };

    // The tool takes the newest completed review, and not the review that still runs.
    [Fact]
    public async Task TheFindingsComeFromTheNewestCompletedReview()
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads([]);

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "Findings of a ProPR review of pull request #1 in acme/shop"), (answer.Outcome, answer.Summary));
        Assert.Contains(
            $"Findings of the ProPR review {NewestReview} of pull request #1 in acme/shop, status Completed, head commit head-3", answer.Result,
            StringComparison.Ordinal);
        await this._reader.Received(1).GetReviewResultAsync(Arg.Any<ChatToolContext>(), NewestReview, Arg.Any<CancellationToken>());
        await this._reader.DidNotReceive().GetReviewResultAsync(Arg.Any<ChatToolContext>(), RunningReview, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARequestedReviewIsRead()
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads([]);

        var answer = await this.CallAsync(
            PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1), ("review", OlderReview.ToString()));

        Assert.Contains($"ProPR review {OlderReview} ", answer.Result, StringComparison.Ordinal);
        await this._reader.Received(1).GetReviewResultAsync(Arg.Any<ChatToolContext>(), OlderReview, Arg.Any<CancellationToken>());
    }

    // The reviews come from the client of the chat. A review of another client, also of the same pull request, is not read.
    [Fact]
    public async Task AReviewOfAnotherClientIsNotRead()
    {
        this.GivenChangedPullRequest();
        var foreign = Guid.NewGuid();
        this.GivenReviews(new PullRequestViewJob(OtherClientId, Summary(foreign, JobStatus.Completed), true, "head-9"));

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1), ("review", foreign.ToString()));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains($"do not contain the review {foreign}", answer.Result, StringComparison.Ordinal);
        await this._reader.DidNotReceiveWithAnyArgs().GetReviewResultAsync(default!, default, default);
    }

    [Fact]
    public async Task APullRequestWithoutACompletedReviewHasNoFindings()
    {
        this.GivenChangedPullRequest();
        this.GivenReviews(new PullRequestViewJob(ClientId, Summary(RunningReview, JobStatus.Processing), true, "head-4"));

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal((ChatToolOutcome.Ok, "ProPR has no completed review of pull request #1 in acme/shop."), (answer.Outcome, answer.Result));
    }

    // The search reads one page of reviews. When the pull request has more reviews, the answer states that older reviews
    // were not searched.
    [Fact]
    public async Task APullRequestWithMoreReviewsThanTheSearchStatesTheLimit()
    {
        this.GivenChangedPullRequest();
        PullRequestViewJob[] listed = [new(ClientId, Summary(RunningReview, JobStatus.Processing), true, "head-4")];
        this._reader.ListReviewsAsync(
                Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), PullRequestChatTools.MaxSearchedReviews, Arg.Any<CancellationToken>())
            .Returns(new PullRequestViewReviews([], 250, 0, 0, [], true, null, false, listed, [], 0, null, false, null));

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal(
            (ChatToolOutcome.Ok,
                $"None of the newest {PullRequestChatTools.MaxSearchedReviews} ProPR reviews of pull request #1 in acme/shop is a completed review of this client. The tool does not search older reviews."),
            (answer.Outcome, answer.Result));
        await this._reader.DidNotReceiveWithAnyArgs().GetReviewResultAsync(default!, default, default);
    }

    [Theory]
    [InlineData("filter", "stale", "The filter stale does not exist. Use all, published, notposted or withheld.")]
    [InlineData("review", "newest", "The review newest is no review identifier. Call get_propr_reviews for the reviews of the pull request.")]
    public async Task AnUnknownArgumentNamesTheKnownValues(string name, string value, string expected)
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1), (name, value));

        Assert.Equal((ChatToolOutcome.Failed, expected), (answer.Outcome, answer.Result));
    }

    // The first finding has a thread of the review at its lines. The second finding has no thread, because the publication
    // settings held it back. The thread of an earlier review at the line of the second finding does not stand for it.
    [Fact]
    public async Task EachFindingCarriesItsKeyStatePlaceAndAssessment()
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads(
        [
            Thread(
                    "41", PullRequestViewThreadKind.File, "Active",
                    ProPRComment("**Error** The total ignores the discount when the cart is empty.", NewestReview))
                with
                {
                    FilePath = "/src/cart.ts", Line = 12
                },
            Thread("42", PullRequestViewThreadKind.File, "Active", ProPRComment("An older finding at the same line.", OlderReview))
                with
                {
                    FilePath = "src/cart.ts", Line = 40
                },
        ]);

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1));

        Assert.EndsWith("findings: 3 (published 1, not posted 1, withheld 1), part 1 of 1.", answer.Result.Split('\n')[0], StringComparison.Ordinal);
        Assert.Contains(
            """
                Finding c1: published in thread [41]
                  Location: src/cart.ts, line 12, on a changed line
                  Classification: error
                  Kinds: correctness
                  Risk: high (impact high, likelihood likely)
                  Confidence: medium. Witness: line 12 adds the price.
                  Found by: pass Baseline
                  Text:
                    The total ignores the discount when the cart is empty.
                """.ReplaceLineEndings("\n"),
            answer.Result.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.Contains("Finding c2: not posted\n  Location: src/cart.ts, line 40\n", answer.Result.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains(
            "Finding w1: withheld, reason missing_verified_claim_support\n  Location: src/pay.ts, line 7\n  Same cause at: src/refund.ts, line 3\n",
            answer.Result.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    // The provider took the finding as a comment on the whole pull request, so the start of its text finds the thread.
    [Fact]
    public async Task AFindingWithoutAThreadAtItsLinesFindsTheThreadWithItsText()
    {
        var comments = new[] { new ReviewComment("src/cart.ts", 12, CommentSeverity.Error, "The total ignores the discount.") };
        var threads = new[]
        {
            Thread("7", PullRequestViewThreadKind.General, null, ProPRComment("src/cart.ts line 12: the total *ignores* the discount.", null)),
        };

        Assert.Equal("7", PullRequestChatTools.ThreadsOf(comments, threads, NewestReview)[0]);
    }

    // Two findings share a line and the review published only the second. The thread with the text of the second finding goes
    // to it, although the first finding comes first and the thread stands at its line as well.
    [Fact]
    public void AThreadAtASharedLineGoesToTheFindingWhoseTextItHolds()
    {
        var comments = new[]
        {
            new ReviewComment("src/cart.ts", 12, CommentSeverity.Warning, "The loop reads one item past the end."),
            new ReviewComment("src/cart.ts", 12, CommentSeverity.Error, "The total ignores the discount."),
        };
        var threads = new[]
        {
            Thread("7", PullRequestViewThreadKind.File, "Active", ProPRComment("The total ignores the discount.", NewestReview)) with
            {
                FilePath = "src/cart.ts", Line = 12
            },
        };

        var assigned = PullRequestChatTools.ThreadsOf(comments, threads, NewestReview);

        Assert.Equal([new KeyValuePair<int, string>(1, "7")], assigned);
    }

    // The filter withheld reads no threads, so the title counts the kept findings without their publication states.
    [Fact]
    public async Task TheWithheldFilterCountsTheKeptFindingsWithoutTheirPublicationStates()
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1), ("filter", "withheld"));

        Assert.EndsWith("findings: 1 (kept 2, withheld 1), part 1 of 1.", answer.Result.Split('\n')[0], StringComparison.Ordinal);
        await this._reader.DidNotReceiveWithAnyArgs().GetThreadsAsync(default!, default!, default);
    }

    // The keys follow the stored result, so a filter does not change them.
    [Theory]
    [InlineData("published", new[] { "c1" })]
    [InlineData("notposted", new[] { "c2" })]
    [InlineData("withheld", new[] { "w1" })]
    public async Task TheFilterKeepsTheKeys(string filter, string[] keys)
    {
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads(
        [
            Thread("41", PullRequestViewThreadKind.File, "Active", ProPRComment("The total ignores the discount when the cart is empty.", NewestReview))
                with
                {
                    FilePath = "src/cart.ts", Line = 12
                },
        ]);

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1), ("filter", filter));

        Assert.Equal(
            keys, answer.Result.Split('\n').Where(line => line.StartsWith("Finding ", StringComparison.Ordinal)).Select(line => line[8..line.IndexOf(':')]));
    }

    // The console shows the result and the trace of a review, with the withheld findings, from the role of a viewer up. A
    // value below that role stands for a user whom the console does not show them.
    [Theory]
    [InlineData(ClientRole.ClientViewer, true)]
    [InlineData(ClientRole.ClientUser, true)]
    [InlineData(ClientRole.ClientAdministrator, true)]
    [InlineData((ClientRole)(-2), false)]
    public async Task TheWithheldFindingsNeedTheRoleThatReadsTheTrace(ClientRole role, bool shown)
    {
        this._role = role;
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads([]);

        var answer = await this.CallAsync(PullRequestChatTools.GetReviewFindings, ("repository", "acme/shop"), ("number", 1));

        Assert.Equal(shown, answer.Result.Contains("The refund can run twice.", StringComparison.Ordinal));
        Assert.Equal(!shown, answer.Result.Contains("The role of the user does not show the findings", StringComparison.Ordinal));
    }

    // A long result comes in parts, and together the parts hold every finding once and in order.
    [Fact]
    public async Task ALongResultComesInParts()
    {
        this._maxResultCharacters = 1_000;
        this.GivenChangedPullRequest();
        this.GivenReviews();
        this.GivenThreads([]);
        var many = new ReviewResult(
            "Summary.",
            [
                .. Enumerable.Range(1, 20).Select(index => new ReviewComment(
                    "src/cart.ts", index, CommentSeverity.Warning, $"Finding number {index} of the cart."))
            ]);
        this._reader.GetReviewResultAsync(Arg.Any<ChatToolContext>(), NewestReview, Arg.Any<CancellationToken>()).Returns(many);

        var (parts, text) = await this.ReadAllPartsAsync(PullRequestChatTools.GetReviewFindings);

        Assert.True(parts.Count > 1);
        Assert.All(parts, part => Assert.True(part.Length <= 1_000));
        Assert.Equal(
            Enumerable.Range(1, 20).Select(index => $"c{index}"),
            text.Split('\n').Where(line => line.StartsWith("Finding ", StringComparison.Ordinal)).Select(line => line[8..line.IndexOf(':')]));
    }

    private void GivenReviews(params PullRequestViewJob[] jobs)
    {
        PullRequestViewJob[] listed = jobs.Length > 0
            ? jobs
            :
            [
                new PullRequestViewJob(ClientId, Summary(RunningReview, JobStatus.Processing), true, "head-4"),
                new PullRequestViewJob(ClientId, Summary(NewestReview, JobStatus.Completed), true, "head-3"),
                new PullRequestViewJob(ClientId, Summary(OlderReview, JobStatus.Completed), true, "head-2"),
            ];
        this._reader.ListReviewsAsync(
                Arg.Any<ChatToolContext>(), Arg.Any<PullRequestIdentity>(), PullRequestChatTools.MaxSearchedReviews, Arg.Any<CancellationToken>())
            .Returns(new PullRequestViewReviews([], listed.Length, 0, 0, [], true, null, false, listed, [], 0, null, false, null));
        this._reader.GetReviewResultAsync(Arg.Any<ChatToolContext>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(StoredResult);
    }

    private static PrJobSummaryDto Summary(Guid jobId, JobStatus status) =>
        new(jobId, status, Now, status == JobStatus.Completed ? Now.AddMinutes(5) : null, 3, 10, 10, []);

    private static PullRequestViewComment ProPRComment(string body, Guid? job) => Comment("ProPR bot", body, true) with { OriginatingJobId = job };
}
