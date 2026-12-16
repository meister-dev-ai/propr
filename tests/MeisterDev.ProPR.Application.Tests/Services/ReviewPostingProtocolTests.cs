// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewPostingProtocolTests
{
    private readonly IProtocolRecorder recorder = Substitute.For<IProtocolRecorder>();
    private readonly Guid protocolId = Guid.NewGuid();
    private readonly List<(string Name, string? Details, string? Error)> events = [];
    private readonly List<Guid> protocolIds = [];

    public ReviewPostingProtocolTests()
    {
        this.recorder.RecordDedupEventAsync(default, default!, default, default, default)
            .ReturnsForAnyArgs(call => this.Capture(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<string?>(2), call.ArgAt<string?>(3)));
        this.recorder.RecordPublicationEventAsync(default, default!, default, default, default)
            .ReturnsForAnyArgs(call => this.Capture(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<string?>(2), call.ArgAt<string?>(3)));
    }

    [Fact]
    public async Task PostingDiagnostics_RecordTheSummaryAndOneEventPerFailedThread()
    {
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty(3) with
        {
            FailedCount = 2,
            PostingFailures =
            [
                new ReviewCommentPostingFailure("inline", "src/a.cs", 4, "403 Forbidden"),
                new ReviewCommentPostingFailure("summary", null, null, "500"),
            ],
        };

        await new ReviewPostingProtocol(this.recorder).RecordPostingDiagnosticsAsync(this.protocolId, diagnostics, CancellationToken.None);

        Assert.Equal(["dedup_summary", "publication_thread_post_failed", "publication_thread_post_failed"], this.events.Select(e => e.Name));
        this.AssertRecordedUnderTheProtocol();
        var summary = Parse(this.events[0].Details);
        Assert.Equal(3, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(3, summary.GetProperty("postedCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("failedCount").GetInt32());
        Assert.False(summary.GetProperty("usedFallbackChecks").GetBoolean());
        var failure = Parse(this.events[1].Details);
        Assert.Equal("inline", failure.GetProperty("threadKind").GetString());
        Assert.Equal("src/a.cs", failure.GetProperty("filePath").GetString());
        Assert.Equal(4, failure.GetProperty("line").GetInt32());
        Assert.Equal("403 Forbidden", this.events[1].Error);
        Assert.Equal("500", this.events[2].Error);
    }

    [Fact]
    public async Task PostingDiagnostics_RecordTheDegradedModeOfTheDuplicateProtection()
    {
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty(1) with
        {
            DegradedComponents = ["thread_memory"],
            FallbackChecks = ["open_threads"],
            AffectedCandidateCount = 1,
        };

        await new ReviewPostingProtocol(this.recorder).RecordPostingDiagnosticsAsync(this.protocolId, diagnostics, CancellationToken.None);

        Assert.Equal(["dedup_summary", "dedup_degraded_mode"], this.events.Select(e => e.Name));
        this.AssertRecordedUnderTheProtocol();
        var degraded = Parse(this.events[1].Details);
        Assert.Equal("Duplicate protection ran in degraded mode.", degraded.GetProperty("cause").GetString());
        Assert.Equal("thread_memory", degraded.GetProperty("degradedComponents")[0].GetString());
        Assert.Equal(1, degraded.GetProperty("affectedCandidateCount").GetInt32());
        Assert.True(degraded.GetProperty("reviewContinued").GetBoolean());
        Assert.True(Parse(this.events[0].Details).GetProperty("usedFallbackChecks").GetBoolean());
    }

    [Fact]
    public async Task SuppressedFindings_TranslateThePublishedOrdinalsToThePersistedOnes()
    {
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            SuppressedFindings =
            [
                new ReviewCommentSuppressionRecord(1, "src/a.cs", 4, "duplicate_open_thread", "t7", 0.92f),
                new ReviewCommentSuppressionRecord(5, "src/b.cs", 6, "duplicate_open_thread"),
                new ReviewCommentSuppressionRecord(-1, null, null, "duplicate_open_thread"),
            ],
            PostedFindingNearMisses = [new ReviewCommentSuppressionRecord(0, "src/c.cs", 2, "near_miss", "t8", 0.5f)],
        };

        await new ReviewPostingProtocol(this.recorder).RecordSuppressedFindingsAsync(this.protocolId, diagnostics, [2, 3], CancellationToken.None);

        var (name, details, _) = Assert.Single(this.events);
        Assert.Equal("dedup_suppressed_findings", name);
        this.AssertRecordedUnderTheProtocol();
        var root = Parse(details);
        Assert.Equal(3, root.GetProperty("suppressedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("nearMissCount").GetInt32());
        var findings = root.GetProperty("findings");
        Assert.Equal(3, findings[0].GetProperty("ordinal").GetInt32());
        Assert.Equal("t7", findings[0].GetProperty("matchedProviderThreadId").GetString());
        Assert.Equal("duplicate_open_thread", findings[0].GetProperty("reasonCode").GetString());
        Assert.Equal(5, findings[1].GetProperty("ordinal").GetInt32());
        Assert.Equal(-1, findings[2].GetProperty("ordinal").GetInt32());
        var nearMiss = root.GetProperty("nearMisses")[0];
        Assert.Equal(2, nearMiss.GetProperty("ordinal").GetInt32());
        Assert.Equal("src/c.cs", nearMiss.GetProperty("filePath").GetString());
        Assert.Equal(2, nearMiss.GetProperty("lineNumber").GetInt32());
    }

    [Fact]
    public async Task SuppressedFindings_RecordNothingWithoutASuppressionOrANearMiss()
    {
        await new ReviewPostingProtocol(this.recorder).RecordSuppressedFindingsAsync(
            this.protocolId, ReviewCommentPostingDiagnosticsDto.Empty(), [], CancellationToken.None);

        Assert.Empty(this.events);
    }

    [Fact]
    public async Task WithheldFindings_RecordTheCountsByReason()
    {
        var policy = new AppliedReviewPublicationPolicy(new ReviewResult("Summary.", []), 2, 1, ListedInSummary: 4, WithheldAboveLimit: 3)
        {
            RecordResult = new ReviewResult("Summary.", []),
        };

        await new ReviewPostingProtocol(this.recorder).RecordWithheldFindingsAsync(this.protocolId, policy, CancellationToken.None);

        var (name, details, error) = Assert.Single(this.events);
        Assert.Equal("publication_withheld_findings", name);
        this.AssertRecordedUnderTheProtocol();
        Assert.Null(error);
        var root = Parse(details);
        Assert.Equal(6, root.GetProperty("withheldCount").GetInt32());
        Assert.Equal(2, root.GetProperty("belowMinimumSeverity").GetInt32());
        Assert.Equal(1, root.GetProperty("outsideChangedLines").GetInt32());
        Assert.Equal(3, root.GetProperty("aboveLimit").GetInt32());
        Assert.Equal(4, root.GetProperty("listedInSummary").GetInt32());
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public async Task WithheldFindings_RecordAnUnclassifiedOrRestatedFindingEvenWhenNothingWasWithheld(int listedInSummary, int unclassified, int restatements)
    {
        var policy = new AppliedReviewPublicationPolicy(
            new ReviewResult("Summary.", []), 0, 0, unclassified, ListedInSummary: listedInSummary, RestatementsNotPosted: restatements)
        {
            RecordResult = new ReviewResult("Summary.", []),
        };

        await new ReviewPostingProtocol(this.recorder).RecordWithheldFindingsAsync(this.protocolId, policy, CancellationToken.None);

        if (listedInSummary + unclassified + restatements == 0)
        {
            Assert.Empty(this.events);
            return;
        }

        var (name, details, error) = Assert.Single(this.events);
        Assert.Equal("publication_withheld_findings", name);
        this.AssertRecordedUnderTheProtocol();
        Assert.Null(error);
        var root = Parse(details);
        Assert.Equal(0, root.GetProperty("withheldCount").GetInt32());
        Assert.Equal(listedInSummary, root.GetProperty("listedInSummary").GetInt32());
        Assert.Equal(unclassified, root.GetProperty("publishedWithoutScopeClassification").GetInt32());
        Assert.Equal(restatements, root.GetProperty("restatementsNotPosted").GetInt32());
    }

    private void AssertRecordedUnderTheProtocol()
    {
        Assert.NotEmpty(this.protocolIds);
        Assert.All(this.protocolIds, id => Assert.Equal(this.protocolId, id));
    }

    private static JsonElement Parse(string? details)
    {
        Assert.NotNull(details);
        return JsonDocument.Parse(details).RootElement;
    }

    private Task Capture(Guid protocolId, string name, string? details, string? error)
    {
        this.protocolIds.Add(protocolId);
        this.events.Add((name, details, error));
        return Task.CompletedTask;
    }
}
