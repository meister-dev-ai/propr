// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Runner.Execution;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MeisterDev.ProPR.Runner.Tests;

/// <summary>
///     What a review costs, on its way back.
///     <para>
///         The trace events this recorder sends are stored as opaque detail, so anything the control plane has
///         to act on, spend in particular, has to be sent as its own record. A remote review that reported no
///         spend read as complete and free, and the budget the relay charges against is metered from these
///         records.
///     </para>
/// </summary>
public sealed class SpoolingProtocolRecorderTests
{
    private static readonly Guid JobId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // The pipeline accrues most of a pass's tokens at completion, not through AddTokensAsync. A recorder
    // that only watched the latter reported nothing for an ordinary review.
    [Fact]
    public async Task APassThatCompletes_ShipsWhatItSpent()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var protocolId = await recorder.BeginAsync(JobId, 1, "file", logicalModelName: "reviewer-medium");
        await recorder.SetCompletedAsync(protocolId, "Completed", 1200, 340, 1, 0, null);
        await spool.FlushAsync(CancellationToken.None);

        var spend = Assert.Single(handler.Batches[^1].GetProperty("spend").EnumerateArray());
        Assert.Equal("reviewer-medium", spend.GetProperty("logicalModelName").GetString());
        Assert.Equal(1200, spend.GetProperty("inputTokens").GetInt64());
        Assert.Equal(340, spend.GetProperty("outputTokens").GetInt64());
    }

    [Fact]
    public async Task AGroupCompletionShipsMembershipAcrossFlushesWithoutDuplicatingSpend()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);
        var protocolId = await recorder.BeginAsync(
            JobId, 3, "Group 2", modelId: "review-model", passKind: ReviewPassKind.Baseline, logicalModelName: "reviewer-medium");
        const string group = """
                             {"label":"Group 2","filePaths":["src/A.cs","src/B.cs"],"estimatedInputTokens":1300,"inputTokenBudget":4000,"leaseGeneration":2}
                             """;
        await recorder.RecordReviewStrategyEventAsync(protocolId, ReviewProtocolEventNames.ReviewGroupStarted, null, group, null);
        await spool.FlushAsync(CancellationToken.None);

        await recorder.SetCompletedAsync(protocolId, "Partial", 1500, 340, 2, 1, 84);
        await recorder.SetCompletedAsync(protocolId, "Partial", 1500, 340, 2, 1, 84);
        await spool.FlushAsync(CancellationToken.None);

        Assert.Contains(
            handler.Batches[0].GetProperty("events").EnumerateArray(),
            entry => entry.GetProperty("name").GetString() == "protocol.review_strategy");
        var completion = handler.Batches[^1];
        var events = completion.GetProperty("events").EnumerateArray().ToArray();
        Assert.Contains(events, entry => entry.GetProperty("name").GetString() == "protocol.completed");
        var marker = Assert.Single(events, entry => entry.GetProperty("name").GetString() == "protocol.review_group_completed");
        using var details = JsonDocument.Parse(marker.GetProperty("details").GetString()!);
        var payload = details.RootElement;
        Assert.Equal(protocolId, payload.GetProperty("protocolId").GetGuid());
        Assert.Equal(3, payload.GetProperty("attemptNumber").GetInt32());
        Assert.Equal("Partial", payload.GetProperty("outcome").GetString());
        Assert.Equal("review-model", payload.GetProperty("modelId").GetString());
        var metadata = payload.GetProperty("group");
        Assert.Equal("Group 2", metadata.GetProperty("label").GetString());
        Assert.Equal(new[] { "src/A.cs", "src/B.cs" }, metadata.GetProperty("filePaths").EnumerateArray().Select(file => file.GetString()));
        Assert.Equal(2, metadata.GetProperty("leaseGeneration").GetInt32());
        var spend = Assert.Single(completion.GetProperty("spend").EnumerateArray());
        Assert.Equal(1500, spend.GetProperty("inputTokens").GetInt64());
        Assert.Equal(340, spend.GetProperty("outputTokens").GetInt64());
    }

    [Theory]
    [InlineData("Skipped", true)]
    [InlineData("Completed", false)]
    public async Task AnOverBudgetGroupShipsItsEstimateOnlyWhenSkipped(string outcome, bool shipsMarker)
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);
        var protocolId = await recorder.BeginAsync(JobId, 3, "Group 2", passKind: ReviewPassKind.Baseline);
        const string group = """
                             {"label":"Group 2","filePaths":["src/A.cs","src/B.cs"],"estimatedInputTokens":4500,"inputTokenBudget":4000,"leaseGeneration":2}
                             """;
        await recorder.RecordReviewStrategyEventAsync(protocolId, ReviewProtocolEventNames.ReviewGroupStarted, null, group, null);
        await recorder.SetCompletedAsync(protocolId, outcome, 0, 0, 0, 0, null);
        await spool.FlushAsync(CancellationToken.None);

        var markers = handler.Batches[^1].GetProperty("events").EnumerateArray()
            .Where(entry => entry.GetProperty("name").GetString() == "protocol.review_group_completed");
        if (shipsMarker)
        {
            var marker = Assert.Single(markers);
            using var details = JsonDocument.Parse(marker.GetProperty("details").GetString()!);
            var metadata = details.RootElement.GetProperty("group");
            Assert.Equal(4500, metadata.GetProperty("estimatedInputTokens").GetInt32());
            Assert.Equal(4000, metadata.GetProperty("inputTokenBudget").GetInt32());
        }
        else
        {
            Assert.Empty(markers);
        }
    }

    // All five counters have to reach the control plane, because all five are priced: it charges the input total
    // less the two cache buckets at the input rate and each bucket at its own. A record carrying only the two
    // headline counts prices a cached prompt at the full rate.
    [Fact]
    public async Task APassThatCompletes_ShipsEveryCounterThePricingReads()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var protocolId = await recorder.BeginAsync(JobId, 1, "file", logicalModelName: "reviewer-medium");
        await recorder.SetCompletedAsync(
            protocolId,
            "Completed",
            4170,
            207,
            1,
            0,
            null,
            CancellationToken.None,
            4000,
            totalCacheWriteTokens: 50,
            totalReasoningTokens: 200);
        await spool.FlushAsync(CancellationToken.None);

        var spend = Assert.Single(handler.Batches[^1].GetProperty("spend").EnumerateArray());
        Assert.Equal(4170, spend.GetProperty("inputTokens").GetInt64());
        Assert.Equal(207, spend.GetProperty("outputTokens").GetInt64());
        Assert.Equal(4000, spend.GetProperty("cachedInputTokens").GetInt64());
        Assert.Equal(50, spend.GetProperty("cacheWriteTokens").GetInt64());
        Assert.Equal(200, spend.GetProperty("reasoningTokens").GetInt64());
    }

    // A pass that spent nothing produces no spend record. Sending zeros would open a priced protocol per
    // stage on the control plane for stages that never called a model.
    [Fact]
    public async Task APassThatSpentNothing_ShipsNoSpend()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var protocolId = await recorder.BeginAsync(JobId, 1, "file", logicalModelName: "reviewer-medium");
        await recorder.SetCompletedAsync(protocolId, "Completed", 0, 0, 0, 0, null);
        await spool.FlushAsync(CancellationToken.None);

        Assert.Equal(0, handler.Batches[^1].GetProperty("spend").GetArrayLength());
    }

    // Spend is attributed to the model the pass ran on, and passes on different models run concurrently.
    [Fact]
    public async Task EachPass_IsBilledToItsOwnModel()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var cheap = await recorder.BeginAsync(JobId, 1, "triage", logicalModelName: "reviewer-fast");
        var deep = await recorder.BeginAsync(JobId, 1, "file", logicalModelName: "reviewer-deep");
        await recorder.SetCompletedAsync(deep, "Completed", 900, 100, 1, 0, null);
        await recorder.SetCompletedAsync(cheap, "Completed", 50, 10, 1, 0, null);
        await spool.FlushAsync(CancellationToken.None);

        var byModel = handler.Batches[^1].GetProperty("spend").EnumerateArray()
            .ToDictionary(s => s.GetProperty("logicalModelName").GetString()!, s => s.GetProperty("inputTokens").GetInt64());

        Assert.Equal(900, byModel["reviewer-deep"]);
        Assert.Equal(50, byModel["reviewer-fast"]);
    }

    // A protocol opened without a named model has nothing to bill. Guessing one would attribute a
    // review's cost to a model that never ran it.
    [Fact]
    public async Task APassWithNoNamedModel_ShipsNoSpend()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var protocolId = await recorder.BeginAsync(JobId, 1, "file");
        await recorder.SetCompletedAsync(protocolId, "Completed", 500, 60, 1, 0, null);
        await spool.FlushAsync(CancellationToken.None);

        Assert.Equal(0, handler.Batches[^1].GetProperty("spend").GetArrayLength());
    }

    // The executor runs proxied memory reconsideration and synthesis-time dedup itself now. When these
    // methods threw, the first review that legitimately recorded such an event died on its own trace.
    [Fact]
    public async Task MemoryDedupAndPublicationEvents_AreSpooledLikeAnyOtherKind()
    {
        var handler = new CapturingHandler();
        var (recorder, spool) = Create(handler);

        var protocolId = await recorder.BeginAsync(JobId, 1, "file");
        await recorder.RecordMemoryEventAsync(protocolId, "memory_reconsideration_completed", "{}", null);
        await recorder.RecordDedupEventAsync(protocolId, "dedup_summary", "{}", null);
        await recorder.RecordPublicationEventAsync(protocolId, "publication_deferred", "{}", null);
        await spool.FlushAsync(CancellationToken.None);

        var names = handler.Batches[^1].GetProperty("events").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString())
            .ToList();

        Assert.Contains("protocol.memory", names);
        Assert.Contains("protocol.dedup", names);
        Assert.Contains("protocol.publication", names);
    }

    // Thread passes stay in the control plane; a runner asked to open one is a bug worth failing on.
    [Fact]
    public async Task AThreadPassProtocol_IsStillRefused()
    {
        var (recorder, _) = Create(new CapturingHandler());

        await Assert.ThrowsAsync<NotSupportedException>(() => recorder.BeginForThreadPassAsync(JobId, 1));
    }

    private static (SpoolingProtocolRecorder Recorder, JobSpool Spool) Create(CapturingHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://control-plane.invalid/") };
        var spool = new JobSpool(http, JobId, 1, NullLogger<JobSpool>.Instance);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 8, 12, 0, 0, TimeSpan.Zero));
        return (new SpoolingProtocolRecorder(spool, time), spool);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<JsonElement> Batches { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            this.Batches.Add(JsonDocument.Parse(body).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
