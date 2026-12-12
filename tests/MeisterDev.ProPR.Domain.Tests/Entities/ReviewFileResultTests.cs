// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Domain.Tests.Entities;

public class ReviewFileResultTests
{
    [Fact]
    public void Constructor_WithEmptyFilePath_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            new ReviewFileResult(Guid.NewGuid(), string.Empty));
    }

    [Fact]
    public void Constructor_WithWhitespaceFilePath_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            new ReviewFileResult(Guid.NewGuid(), "   "));
    }

    [Fact]
    public void Constructor_WithValidArgs_SetsProperties()
    {
        var jobId = Guid.NewGuid();
        var result = new ReviewFileResult(jobId, "src/Foo.cs");

        Assert.Equal(jobId, result.JobId);
        Assert.Equal("src/Foo.cs", result.FilePath);
        Assert.NotEqual(Guid.Empty, result.Id);
        Assert.False(result.IsComplete);
        Assert.False(result.IsFailed);
        Assert.Null(result.ErrorMessage);
        Assert.Null(result.PerFileSummary);
        Assert.Null(result.Comments);
    }

    [Fact]
    public void MarkCompleted_SetsIsCompleteAndSummary()
    {
        var result = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");
        var comments = new List<ReviewComment>().AsReadOnly();

        result.MarkCompleted("summary text", comments);

        Assert.True(result.IsComplete);
        Assert.False(result.IsFailed);
        Assert.Equal("summary text", result.PerFileSummary);
        Assert.Same(comments, result.Comments);
    }

    [Fact]
    public void MarkFailed_SetsIsFailedAndErrorMessage()
    {
        var result = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");

        result.MarkFailed("some error");

        Assert.True(result.IsFailed);
        Assert.False(result.IsComplete);
        Assert.Equal("some error", result.ErrorMessage);
    }

    [Fact]
    public void MarkCompleted_OnAlreadyFailed_Throws()
    {
        var result = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");
        result.MarkFailed("fail");

        Assert.Throws<InvalidOperationException>(() =>
            result.MarkCompleted("summary", new List<ReviewComment>().AsReadOnly()));
    }

    [Fact]
    public void MarkFailed_OnAlreadyCompleted_Throws()
    {
        var result = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");
        result.MarkCompleted("summary", new List<ReviewComment>().AsReadOnly());

        Assert.Throws<InvalidOperationException>(() => result.MarkFailed("error"));
    }

    [Fact]
    public void ReopeningResumedFileClearsProvenanceBeforeFreshCompletion()
    {
        var source = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");
        source.MarkCompleted("Original review", []);
        var resumed = ReviewFileResult.CreateResumed(Guid.NewGuid(), source);

        resumed.ResetForRetry();

        Assert.Null(resumed.ResumedFromJobId);
        Assert.Null(resumed.ResumedFromFileResultId);

        resumed.MarkCompleted("Fresh review", []);
        Assert.Equal("Fresh review", resumed.PerFileSummary);
    }

    [Fact]
    public void ReopeningCompletedFileReplacesCertifiedCandidatesWhenThePassRunsAgain()
    {
        var result = new ReviewFileResult(Guid.NewGuid(), "src/Foo.cs");
        var completedAt = DateTimeOffset.UtcNow;
        var pass = new ModelReviewPassEvidence
        {
            PassKey = "baseline",
            ModelId = "reviewer",
            Disposition = ModelGenerationDisposition.Completed,
            CandidateSetComplete = true,
            StartedAt = completedAt.AddMinutes(-1),
            CompletedAt = completedAt,
            Candidates = [new("prior", result.FilePath, 2, "Prior finding")],
        };
        var proof = new ModelReviewEvidence
        {
            JobId = result.JobId,
            FilePath = result.FilePath,
            Attempt = 1,
            LeaseGeneration = 3,
            Passes = [pass],
        };
        result.RecordModelEvidence(proof);
        Assert.True(Assert.Single(result.ModelEvidence!.Passes).IsCertified);
        result.MarkCompleted("Prior review", [], ["baseline"]);

        result.ResetForRetry();
        result.RecordModelEvidence(
            proof with
            {
                Passes = [pass with { Candidates = [new("fresh", result.FilePath, 3, "Fresh finding")] }],
            });
        result.MarkCompleted("Fresh review", [], ["baseline", "security"]);

        Assert.Equal("fresh", Assert.Single(Assert.Single(result.ModelEvidence!.Passes).Candidates).Id);
    }

    // --- T021: CreateCarriedForward tests ---

    [Fact]
    public void CreateCarriedForward_SetsIsCarriedForwardAndIsComplete()
    {
        var jobId = Guid.NewGuid();
        var newJobId = Guid.NewGuid();
        var prior = new ReviewFileResult(jobId, "src/Foo.cs");
        var comments = new List<ReviewComment>().AsReadOnly();
        prior.MarkCompleted("prior summary", comments);

        var carried = ReviewFileResult.CreateCarriedForward(newJobId, prior);

        Assert.True(carried.IsCarriedForward);
        Assert.True(carried.IsComplete);
    }

    [Fact]
    public void CreateCarriedForward_CopiesFilePathSummaryAndComments()
    {
        var jobId = Guid.NewGuid();
        var newJobId = Guid.NewGuid();
        var prior = new ReviewFileResult(jobId, "src/Bar.cs");
        var comments = new List<ReviewComment> { new(null, null, CommentSeverity.Info, "comment text") }.AsReadOnly();
        prior.MarkCompleted("original summary", comments);

        var carried = ReviewFileResult.CreateCarriedForward(newJobId, prior);

        Assert.Equal("src/Bar.cs", carried.FilePath);
        Assert.Equal("original summary", carried.PerFileSummary);
        Assert.Equal(comments, carried.Comments);
        Assert.Equal(newJobId, carried.JobId);
    }

    [Fact]
    public void CreateCarriedForward_DoesNotCopyIsFailedOrIsExcluded()
    {
        var prior = new ReviewFileResult(Guid.NewGuid(), "src/Baz.cs");
        // Can't make IsExcluded=true directly without MarkExcluded method - just verify defaults
        var carried = ReviewFileResult.CreateCarriedForward(Guid.NewGuid(), prior);

        Assert.False(carried.IsFailed);
        Assert.False(carried.IsExcluded);
    }

    [Fact]
    public void MarkCompleted_OnCarriedForwardResult_ThrowsInvalidOperationException()
    {
        // T021 (c): a carried-forward result is already complete; MarkCompleted should be rejected
        var prior = new ReviewFileResult(Guid.NewGuid(), "src/Qux.cs");
        prior.MarkCompleted("summary", new List<ReviewComment>().AsReadOnly());
        var carried = ReviewFileResult.CreateCarriedForward(Guid.NewGuid(), prior);

        Assert.Throws<InvalidOperationException>(() =>
            carried.MarkCompleted("should throw", new List<ReviewComment>().AsReadOnly()));
    }

    [Fact]
    public void CreateResumed_CopiesCompletedResultWithoutCarryForwardFlag()
    {
        var prior = new ReviewFileResult(Guid.NewGuid(), "src/Resume.cs");
        var comments = new List<ReviewComment> { new("src/Resume.cs", 12, CommentSeverity.Warning, "resume me") }.AsReadOnly();
        prior.MarkCompleted("prior summary", comments);

        var resumed = ReviewFileResult.CreateResumed(Guid.NewGuid(), prior);

        Assert.True(resumed.IsComplete);
        Assert.False(resumed.IsCarriedForward);
        Assert.Equal("prior summary", resumed.PerFileSummary);
        Assert.Equal(comments, resumed.Comments);
        Assert.Equal(prior.JobId, resumed.ResumedFromJobId);
        Assert.Equal(prior.Id, resumed.ResumedFromFileResultId);
    }
}
