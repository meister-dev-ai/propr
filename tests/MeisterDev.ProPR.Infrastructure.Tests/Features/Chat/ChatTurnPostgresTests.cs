// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Data.Common;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Budgeting;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.UsageReporting.Persistence;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Services;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;
using TheoryAttribute = Xunit.SkippableTheoryAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Chat;

/// <summary>
///     The turns of the chat against PostgreSQL: the claim, the renewal, the hand-back and the requeue of the leases, the
///     fenced writes of the worker, the record of model calls, the stop that wins over the end, the checks at the claim and
///     of the role, the partial unique index, the snapshot of the list, the purge of events and the deletion of a
///     conversation during a run. Every test works with its own tenant, client and user.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class ChatTurnPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly SecretProtectionCodec _codec = new(new EphemeralDataProtectionProvider());
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private ContextFactory _contexts = null!;
    private NpgsqlConnection _connection = null!;
    private SchemaRowSeeder _seeder = null!;
    private Guid _tenantId;
    private Guid _clientId;
    private Guid _userId;
    private readonly ChatModelReference _model = new(Guid.NewGuid(), Guid.NewGuid());

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._contexts = new ContextFactory(this._dbOptions);
        this._connection = new NpgsqlConnection(fixture.ConnectionString);
        await this._connection.OpenAsync();
        this._seeder = new SchemaRowSeeder(this._connection);
        this._tenantId = (Guid)(await this._seeder.InsertAsync(
            "tenants",
            new Dictionary<string, object> { ["slug"] = $"turns-{Guid.NewGuid():N}", ["display_name"] = "Turn tenant" }))!;
        this._clientId = (Guid)(await this._seeder.InsertAsync(
            "clients",
            new Dictionary<string, object> { ["tenant_id"] = this._tenantId, ["display_name"] = "Acme" }))!;
        this._userId = (Guid)(await this._seeder.InsertAsync(
            "app_users",
            new Dictionary<string, object> { ["username"] = $"turns-{Guid.NewGuid():N}" }))!;
        await this._seeder.InsertAsync(
            "user_client_roles",
            new Dictionary<string, object> { ["user_id"] = this._userId, ["client_id"] = this._clientId, ["role"] = nameof(ClientRole.ClientUser) });
    }

    public async Task DisposeAsync()
    {
        if (this._connection is not null)
        {
            await this._connection.DisposeAsync();
        }
    }

    // The turn is the only queued turn, so the worker that misses it finds no turn.
    [Fact]
    public async Task TwoWorkersThatClaimTheSameTurnProduceOneOwner()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await this.StopQueuedTurnsAsync();
            var turn = await this.QueueAsync(await this.ConversationAsync());

            var claims = await Task.WhenAll(
                this.Leases().TryClaimNextAsync("host-a:1", Lease, TimeSpan.Zero),
                this.Leases().TryClaimNextAsync("host-b:2", Lease, TimeSpan.Zero));

            var winner = Assert.Single(claims, claim => claim is not null)!;
            Assert.Equal(turn, winner.TurnId);
            Assert.Equal(winner.Lease.Owner, await this.ScalarAsync<string>($"SELECT lease_owner FROM chat_turns WHERE id = '{turn}'"));
            Assert.Equal(1L, winner.Lease.Generation);
            Assert.Equal("running", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        }
    }

    // The sweep of another instance requeues the turn, and the same owner claims it again, after the database applied the
    // first claim and before the first claim returned. The first claim keeps the generation of its own update, so the two
    // runs hold different fencing tokens, and only the newer run keeps the lease.
    [Fact]
    public async Task AClaimKeepsTheGenerationOfItsOwnUpdateWhenTheSameOwnerClaimsTheTurnAgain()
    {
        await this.StopQueuedTurnsAsync();
        var turn = await this.QueueAsync(await this.ConversationAsync());
        ChatTurnClaim? second = null;
        var hook = new OnceAfterQuery(
            sql => sql.Contains("UPDATE chat_turns", StringComparison.Ordinal),
            async () =>
            {
                await this.ExpireAsync(turn);
                var expired = Assert.Single(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == turn);
                Assert.Equal(ChatTurnRequeueOutcome.Requeued, await this.Leases().TryRequeueExpiredAsync(expired, 3));
                second = await this.ClaimAsync(turn, "host-a:1");
            });

        var first = await new ChatTurnLeaseStore(new ContextFactory(this.Intercepted(hook)), this._codec)
            .TryClaimNextAsync("host-a:1", Lease, TimeSpan.Zero);

        Assert.Equal(1, hook.Calls);
        Assert.Equal(turn, first!.TurnId);
        Assert.Equal(1L, first.Lease.Generation);
        Assert.Equal(2L, second!.Lease.Generation);
        Assert.Equal(ChatTurnRenewal.Lost, await this.Leases().TryRenewAsync(first.Lease, Lease));
        Assert.Equal(ChatTurnRenewal.Kept, await this.Leases().TryRenewAsync(second.Lease, Lease));
    }

    // The renewal also reads the stop flag that the stop endpoint sets on a running turn.
    [Fact]
    public async Task ARenewalWithAnOldGenerationOrAnotherOwnerIsRefused()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var claim = (await this.ClaimAsync(turn, "host-a:1"));

        var kept = await this.Leases().TryRenewAsync(claim.Lease, Lease);
        var oldGeneration = await this.Leases().TryRenewAsync(claim.Lease with { Generation = claim.Lease.Generation - 1 }, Lease);
        var otherOwner = await this.Leases().TryRenewAsync(claim.Lease with { Owner = "host-b:2" }, Lease);
        var stop = await this.TurnStore().StopAsync(this._userId, this._clientId, conversation);
        var flagged = await this.Leases().TryRenewAsync(claim.Lease, Lease);

        Assert.Equal(ChatTurnRenewal.Kept, kept);
        Assert.Equal(ChatTurnRenewal.Lost, oldGeneration);
        Assert.Equal(ChatTurnRenewal.Lost, otherOwner);
        Assert.Equal(ChatTurnStopOutcome.StopRequested, stop.Outcome);
        Assert.Equal(ChatTurnRenewal.StopFlagged, flagged);
    }

    [Fact]
    public async Task AnExpiredLeaseIsRequeuedOnceAlsoWhenTwoSweepsRunAtOnce()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        var claim = (await this.ClaimAsync(turn, "host-a:1"));
        await this.ExpireAsync(turn);

        var expired = Assert.Single(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == turn);
        var outcomes = await Task.WhenAll(
            this.Leases().TryRequeueExpiredAsync(expired, 3),
            this.Leases().TryRequeueExpiredAsync(expired, 3));

        Assert.Single(outcomes, outcome => outcome == ChatTurnRequeueOutcome.Requeued);
        Assert.Single(outcomes, outcome => outcome == ChatTurnRequeueOutcome.Unchanged);
        Assert.Equal(1, await this.ScalarAsync<int>($"SELECT resume_count FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal("queued", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(ChatTurnRenewal.Lost, await this.Leases().TryRenewAsync(claim.Lease, Lease));
        Assert.Equal(1, (await this.ClaimAsync(turn, "host-b:2")).ResumeCount);
    }

    // The failure is stored as a failed answer of the turn, and the failure event holds a message, so its data is
    // encrypted under the purpose of the user.
    [Fact]
    public async Task TheThirdLossFailsTheTurnWithInstanceLost()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var outcomes = new List<ChatTurnRequeueOutcome>();

        for (var loss = 1; loss <= 3; loss++)
        {
            Assert.NotNull(await this.ClaimAsync(turn, $"host-{loss}:1"));
            await this.ExpireAsync(turn);
            var expired = Assert.Single(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == turn);
            outcomes.Add(await this.Leases().TryRequeueExpiredAsync(expired, 3));
        }

        Assert.Equal([ChatTurnRequeueOutcome.Requeued, ChatTurnRequeueOutcome.Requeued, ChatTurnRequeueOutcome.Failed], outcomes);
        Assert.Equal("failed", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(ChatCodes.InstanceLost, await this.ScalarAsync<string>($"SELECT error_code FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(3, await this.ScalarAsync<int>($"SELECT resume_count FROM chat_turns WHERE id = '{turn}'"));
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(ChatMessageStatus.Failed, answer.Status);
        Assert.Equal(ChatCodes.InstanceLost, answer.ErrorCode);
        var failed = await this.ScalarAsync<string>(
            $"SELECT payload_protected FROM chat_turn_events WHERE turn_id = '{turn}' AND type = 'turn.failed' AND payload_json IS NULL");
        Assert.StartsWith("mpr-protected:v1:", failed, StringComparison.Ordinal);
        var read = await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 0);
        Assert.Contains(ChatCodes.InstanceLost, read.Events[^1].Data, StringComparison.Ordinal);
    }

    // The user stopped the turn while no worker ran it, and the next expiry is the last allowed loss. The stop ends the
    // turn as stopped, as the next run would have, and not with instance_lost.
    [Fact]
    public async Task TheThirdLossOfATurnThatTheUserStoppedEndsItAsStopped()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var signal = new ChatTurnEventSignal();
        using var reader = signal.Subscribe(turn);
        var outcomes = new List<ChatTurnRequeueOutcome>();

        for (var loss = 1; loss <= 3; loss++)
        {
            Assert.NotNull(await this.ClaimAsync(turn, $"host-{loss}:1"));
            if (loss == 3)
            {
                Assert.Equal(ChatTurnStopOutcome.StopRequested, (await this.TurnStore().StopAsync(this._userId, this._clientId, conversation)).Outcome);
            }

            await this.ExpireAsync(turn);
            var expired = Assert.Single(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == turn);
            var changed = reader.Changed;
            outcomes.Add(await new ChatTurnLeaseStore(this._contexts, this._codec, signal: signal).TryRequeueExpiredAsync(expired, 3));

            // Only the last loss writes an event, so only it wakes the reader of the events on this instance.
            Assert.Equal(loss == 3, changed.IsCompleted);
        }

        Assert.Equal([ChatTurnRequeueOutcome.Requeued, ChatTurnRequeueOutcome.Requeued, ChatTurnRequeueOutcome.Stopped], outcomes);
        Assert.Equal(
            "stopped|user|",
            await this.ScalarAsync<string>(
                $"SELECT status || '|' || stop_reason || '|' || coalesce(error_code, '') FROM chat_turns WHERE id = '{turn}' AND ended_at IS NOT NULL"));
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(ChatMessageStatus.Stopped, answer.Status);
        Assert.Null(answer.ErrorCode);
        Assert.Equal(ChatTurnEventTypes.Stopped, (await this.EventTypesAsync(turn))[^1]);
    }

    // A worker that continues the turn reads the assistant message of the interrupted model call.
    [Fact]
    public async Task AHandBackLeavesTheResumeCountUnchanged()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        var claim = (await this.ClaimAsync(turn, "host-a:1"));
        var interrupted = Guid.NewGuid();
        Assert.True(await this.Writer().StartAsync(claim, interrupted));

        Assert.True(await this.Leases().TryReleaseAsync(claim.Lease));

        Assert.Equal(0, await this.ScalarAsync<int>($"SELECT resume_count FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal("queued", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(ChatTurnRenewal.Lost, await this.Leases().TryRenewAsync(claim.Lease, Lease));
        var continued = (await this.ClaimAsync(turn, "host-b:2"));
        Assert.Equal(0, continued.ResumeCount);
        Assert.Equal(2L, continued.Lease.Generation);
        Assert.True(continued.IsContinuation);
        Assert.Equal(interrupted, continued.CurrentMessageId);
        Assert.True(await this.Writer().StartAsync(continued, Guid.NewGuid()));
        Assert.Equal(
            new[] { ChatTurnEventTypes.Queued, ChatTurnEventTypes.Started, ChatTurnEventTypes.Resumed },
            await this.EventTypesAsync(turn));
    }

    // No worker holds a queued turn, so the stop ends the turn in the request with a stopped answer. The store of the
    // conversations reads the locked conversation again for the answer, and the end of the turn is still saved.
    [Fact]
    public async Task AStopOfAQueuedTurnEndsItWithAStoppedAnswer()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);

        var stopped = await this.TurnStore().StopAsync(this._userId, this._clientId, conversation);

        Assert.Equal(ChatTurnStopOutcome.Stopped, stopped.Outcome);
        Assert.Equal(
            (turn, conversation, this._userId, "stopped"), (stopped.Ended!.TurnId, stopped.Ended.ConversationId, stopped.Ended.UserId, stopped.Ended.Outcome));
        Assert.Equal(
            "stopped|user",
            await this.ScalarAsync<string>($"SELECT status || '|' || stop_reason FROM chat_turns WHERE id = '{turn}' AND ended_at IS NOT NULL"));
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(ChatMessageStatus.Stopped, answer.Status);
        Assert.Equal(turn, answer.TurnId);
        Assert.Equal(new[] { ChatTurnEventTypes.Queued, ChatTurnEventTypes.Stopped }, await this.EventTypesAsync(turn));
        Assert.Equal(ChatTurnCreateOutcome.Created, (await this.TurnStore().CreateAsync(this.Create(conversation, "Next"))).Outcome);
    }

    // The instance that received the message runs with a clock an hour ahead of the database. The turn takes its queue time
    // from the database, so the sweep of another instance compares the queue age with the same clock.
    [Fact]
    public async Task ANewTurnTakesItsQueueTimeFromTheClockOfTheDatabase()
    {
        var conversation = await this.ConversationAsync();
        var store = new ChatTurnStore(new MeisterProPRDbContext(this._dbOptions), this._codec, new FixedClock(DateTimeOffset.UtcNow.AddHours(1)));

        var created = await store.CreateAsync(this.Create(conversation, "Which pull requests are open?"));

        Assert.True(
            await this.ScalarAsync<bool>(
                $"SELECT queued_at <= now() AND queued_at > now() - interval '10 minutes' FROM chat_turns WHERE id = '{created.TurnId}'"));
    }

    // A queued turn has no expiry, so the sweep leaves it alone however long it waits, and the claim of a freed slot takes
    // the oldest. The sweep claims only turns that waited longer than its queue age. The fresh turn comes from an instance
    // whose clock is an hour ahead of the database, so it stays younger than the queue age however long the test takes,
    // and the claim without a queue age still takes it.
    [Fact]
    public async Task ATurnQueuedBehindFullSlotsStaysQueuedAndStartsOldestFirst()
    {
        await this.StopQueuedTurnsAsync();
        var older = await this.QueueAsync(await this.ConversationAsync());
        var newer = await this.QueueAsync(await this.ConversationAsync());
        await this.ExecuteAsync($"UPDATE chat_turns SET queued_at = now() - interval '2 days' WHERE id = '{older}'");
        await this.ExecuteAsync($"UPDATE chat_turns SET queued_at = now() - interval '1 day' WHERE id = '{newer}'");
        var fresh = await this.QueueAsync(await this.ConversationAsync());
        await this.ExecuteAsync($"UPDATE chat_turns SET queued_at = now() + interval '1 hour' WHERE id = '{fresh}'");

        Assert.DoesNotContain(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == older || lease.TurnId == newer);
        var first = await this.Leases().TryClaimNextAsync("host-a:1", Lease, TimeSpan.FromSeconds(5));
        var second = await this.Leases().TryClaimNextAsync("host-a:1", Lease, TimeSpan.FromSeconds(5));
        var none = await this.Leases().TryClaimNextAsync("host-a:1", Lease, TimeSpan.FromSeconds(5));
        var freedSlot = await this.Leases().TryClaimNextAsync("host-a:1", Lease, TimeSpan.Zero);

        Assert.Equal(older, first!.TurnId);
        Assert.Equal(newer, second!.TurnId);
        Assert.Null(none);
        Assert.Equal(fresh, freedSlot!.TurnId);
    }

    // The tenant forbids chat, the user lost the role, or the client spent its monthly budget while the turn waited; the
    // runner ends the turn as failed and never resolves a model.
    [Theory]
    [InlineData("policy", ChatCodes.ChatDisabled)]
    [InlineData("role", ChatCodes.ChatRole)]
    [InlineData("budget", ChatCodes.BudgetExhausted)]
    public async Task AClaimAfterAForbiddenPolicyALostRoleOrAReachedHardCapEndsTheTurnWithoutAModelCall(string change, string code)
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        switch (change)
        {
            case "policy":
                await this.ExecuteAsync($"UPDATE tenants SET chat_policy = 'forbidden' WHERE id = '{this._tenantId}'");
                break;
            case "role":
                await this.ExecuteAsync($"UPDATE user_client_roles SET role = 'ClientViewer' WHERE user_id = '{this._userId}'");
                break;
            default:
                await this.ExecuteAsync($"UPDATE clients SET monthly_budget_hard_cap_usd = 1 WHERE id = '{this._clientId}'");
                await this._seeder.InsertAsync(
                    "client_token_usage_samples",
                    new Dictionary<string, object>
                    {
                        ["client_id"] = this._clientId,
                        ["date"] = DateOnly.FromDateTime(DateTime.UtcNow),
                        ["model_id"] = "gpt-chat",
                        ["estimated_cost_usd"] = 2m,
                    });
                break;
        }

        var runtimes = Substitute.For<IAiRuntimeResolver>();
        var claim = (await this.ClaimAsync(turn, "host-a:1"));

        var outcome = await this.Runner(runtimes).RunAsync(claim, new ChatTurnRunSignals(default, default, default));

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        await runtimes.DidNotReceiveWithAnyArgs().ResolveChatRuntimeForUseAsync(default, default, default, default, default);
        Assert.Equal("failed", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(code, await this.ScalarAsync<string>($"SELECT error_code FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(0, await this.ScalarAsync<int>($"SELECT model_calls FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(new[] { ChatTurnEventTypes.Queued, ChatTurnEventTypes.Failed }, await this.EventTypesAsync(turn));
        Assert.Equal(
            code, await this.ScalarAsync<string>($"SELECT error_code FROM chat_messages WHERE conversation_id = '{conversation}' AND role = 'assistant'"));
    }

    // The answer, its usage and the totals are stored under the lease; the text event is encrypted and the other events
    // are readable JSON.
    [Fact]
    public async Task TheRunnerStoresTheAnswerUnderItsLeaseWithTheTextEncrypted()
    {
        const string Answer = "The coupon SPRING-42 expired yesterday.";
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var runtimes = this.AnsweringRuntimes(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, Answer))
            {
                Usage = new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 80 },
            });
        var claim = (await this.ClaimAsync(turn, "host-a:1"));

        var outcome = await this.Runner(runtimes).RunAsync(claim, new ChatTurnRunSignals(default, default, default));

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        var stored = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!;
        Assert.Null(stored.Conversation.RunningTurn);
        Assert.Equal(1200, stored.Conversation.InputTokens);
        var answer = stored.Messages[^1];
        Assert.Equal(Answer, answer.Content.Text);
        Assert.Equal(turn, answer.TurnId);
        Assert.Equal(80, answer.Usage!.OutputTokens);
        Assert.Equal("completed", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(
            "1|1200|80",
            await this.ScalarAsync<string>($"SELECT model_calls || '|' || input_tokens || '|' || output_tokens FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(
            "1200|80",
            await this.ScalarAsync<string>(
                $"SELECT input_tokens || '|' || output_tokens FROM client_token_usage_samples WHERE client_id = '{this._clientId}' AND model_id = 'gpt-chat'"));
        Assert.Equal(
            new[]
            {
                ChatTurnEventTypes.Queued, ChatTurnEventTypes.Started, ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Usage, ChatTurnEventTypes.Completed
            },
            await this.EventTypesAsync(turn));
        var text = await this.ScalarAsync<string>($"SELECT payload_protected FROM chat_turn_events WHERE turn_id = '{turn}' AND type = 'text.delta'");
        Assert.DoesNotContain("SPRING-42", text, StringComparison.Ordinal);
        Assert.Equal(4, await this.CountAsync($"SELECT count(*) FROM chat_turn_events WHERE turn_id = '{turn}' AND payload_json IS NOT NULL"));
        var read = await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 2);
        Assert.Contains("SPRING-42", read.Events[0].Data, StringComparison.Ordinal);
        Assert.Equal(
            ChatTurnEventReadOutcome.ConversationNotFound,
            (await this.TurnStore().ReadEventsAsync(Guid.NewGuid(), this._clientId, conversation, turn, 0)).Outcome);
    }

    // The streamed answer goes out in events of at most 4,000 characters while the model streams, each write notifies the
    // readers on this instance, and the stored message holds the whole text.
    [Fact]
    public async Task AStreamedAnswerIsWrittenInEventsWhileTheModelStreamsAndNotifiesTheReaders()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var signal = new ChatTurnEventSignal();
        using var reader = signal.Subscribe(turn);
        var wokenByText = false;
        var chat = Substitute.For<IChatClient>();
        chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Stream());
        var runtimes = this.Runtimes(chat, streaming: true);
        var claim = await this.ClaimAsync(turn, "host-a:1");

        var outcome = await this.Runner(runtimes, signal).RunAsync(claim, new ChatTurnRunSignals(default, default, default));

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.True(wokenByText);
        Assert.Equal(
            new[]
            {
                ChatTurnEventTypes.Queued, ChatTurnEventTypes.Started, ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.TextDelta,
                ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Usage, ChatTurnEventTypes.Completed,
            },
            await this.EventTypesAsync(turn));
        var read = await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 2);
        var texts = read.Events.Where(e => e.Type == ChatTurnEventTypes.TextDelta)
            .Select(e => System.Text.Json.JsonDocument.Parse(e.Data).RootElement.GetProperty("text").GetString()!)
            .ToList();
        Assert.Equal([4_000, 4_000, 1_500], texts.Select(text => text.Length));
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(new string('a', 5_000) + new string('b', 4_500), string.Concat(texts));
        Assert.Equal(string.Concat(texts), answer.Content.Text);
        Assert.Equal(2_400, answer.Usage!.OutputTokens);

        // The start of the turn notified the reader before the model call, so the task taken here completes only through
        // the write of the first 4,000 characters, which happens before the runner asks for the next update.
        async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            await Task.Yield();
            var changed = reader.Changed;
            yield return new ChatResponseUpdate(ChatRole.Assistant, new string('a', 5_000));
            wokenByText = changed.IsCompleted;
            yield return new ChatResponseUpdate(ChatRole.Assistant, new string('b', 4_500));
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 300, OutputTokenCount = 2_400 })]);
        }
    }

    // The instance stops during the second model call, after the step with the tool call is stored. The continued run sends
    // the step to the model with its signed reasoning, does not run the tool again, and keeps the counters of the first
    // run. The stored rows hold neither the arguments nor the result in plain text.
    [Fact]
    public async Task AContinuedTurnStartsAfterItsStoredStep()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        using var host = new CancellationTokenSource();
        var lookups = 0;
        var tools = Substitute.For<IChatToolProvider>();
        tools.OpenAsync(Arg.Any<ChatToolContext>(), Arg.Any<CancellationToken>()).Returns(
            new ChatToolSet(
                [
                    new ChatTool(
                        AIFunctionFactory.Create(
                            (string name) =>
                            {
                                lookups++;
                                return ChatToolAnswer.Ok($"secret data of {name}", $"Read {name}", "17");
                            },
                            new AIFunctionFactoryOptions { Name = "lookup", MarshalResult = static (result, _, _) => ValueTask.FromResult(result) }),
                        _ => "Looking up"),
                ],
                1,
                null) { RepositoryKeys = ["17"] });
        var requests = new List<List<ChatMessage>>();
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Do<IEnumerable<ChatMessage>>(messages => requests.Add([.. messages])), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Answer(
                    new TextReasoningContent("thinking") { ProtectedData = "signed" },
                    new FunctionCallContent("c1", "lookup", new Dictionary<string, object?> { ["name"] = "shop" })),
                _ =>
                {
                    host.Cancel();
                    throw new OperationCanceledException(host.Token);
                },
                _ => Answer(new TextContent("One is open.")));
        var runtimes = this.Runtimes(chat, streaming: false);

        var first = await this.ClaimAsync(turn, "host-a:1");
        Assert.Equal(
            ChatTurnRunOutcome.Interrupted, await this.Runner(runtimes, tools: tools).RunAsync(first, new ChatTurnRunSignals(default, default, host.Token)));
        Assert.True(await this.Leases().TryReleaseAsync(first.Lease));
        var second = await this.ClaimAsync(turn, "host-b:2");
        Assert.Equal(ChatTurnRunOutcome.Ended, await this.Runner(runtimes, tools: tools).RunAsync(second, new ChatTurnRunSignals(default, default, default)));

        Assert.Equal(1, lookups);
        Assert.Equal(new ChatTurnTotals(1, 1, 100, 10, null, true, 40, 4), second.Totals);
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool], requests[2].Select(message => message.Role));
        Assert.Equal("signed", Assert.Single(requests[2][2].Contents.OfType<TextReasoningContent>()).ProtectedData);
        Assert.Equal("secret data of shop", Assert.Single(requests[2][3].Contents.OfType<FunctionResultContent>()).Result);

        var stored = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!;
        Assert.Equal(
            [ChatMessageRole.User, ChatMessageRole.Assistant, ChatMessageRole.Tool, ChatMessageRole.Assistant],
            stored.Messages.Select(message => message.Role));
        Assert.All(stored.Messages, message => Assert.Equal(turn, message.TurnId));
        Assert.Equal("""{"name":"shop"}""", Assert.Single(stored.Messages[1].Content.ToolCalls!).Arguments);
        Assert.Equal((ChatToolOutcome.Ok, "Read shop"), (stored.Messages[2].Content.ToolResult!.Outcome, stored.Messages[2].Content.ToolResult!.Summary));
        Assert.Equal("17", Assert.Single(stored.Messages[2].Content.ToolResult!.Repositories!));
        Assert.Equal(100, stored.Messages[1].Usage!.InputTokens);
        Assert.Equal("One is open.", stored.Messages[3].Content.Text);
        Assert.Equal(
            "2|1|200|20|80|8",
            await this.ScalarAsync<string>(
                $"SELECT model_calls || '|' || tool_calls || '|' || input_tokens || '|' || output_tokens || '|' || cached_input_tokens || '|' || reasoning_tokens FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(
            0L,
            await this.CountAsync(
                $"""
                 SELECT (SELECT count(*) FROM chat_messages WHERE conversation_id = '{conversation}' AND content_protected LIKE '%shop%')
                      + (SELECT count(*) FROM chat_turn_events WHERE turn_id = '{turn}' AND chat_turn_events::text LIKE '%shop%')
                 """));
        Assert.Equal(
            new[]
            {
                ChatTurnEventTypes.Queued, ChatTurnEventTypes.Started, ChatTurnEventTypes.Usage, ChatTurnEventTypes.ToolStarted,
                ChatTurnEventTypes.ToolCompleted,
                ChatTurnEventTypes.Resumed, ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Usage, ChatTurnEventTypes.Completed,
            },
            await this.EventTypesAsync(turn));

        static ChatResponse Answer(params AIContent[] contents) => new(new ChatMessage(ChatRole.Assistant, contents))
        {
            Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10, CachedInputTokenCount = 40, ReasoningTokenCount = 4 },
        };
    }

    // One query returns the state of the turn with its events; the id of the answer is read only for a final event that the
    // purge deleted.
    [Fact]
    public async Task TheReadOfTheEventsReturnsTheTurnAndTellsAMissingTurnFromAMissingConversation()
    {
        var conversation = await this.ConversationAsync();
        var other = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);

        var queued = await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 0);
        Assert.Equal(ChatTurnEventReadOutcome.Found, queued.Outcome);
        Assert.Equal(ChatTurnStatus.Queued, queued.Turn!.Status);
        Assert.Equal(1, queued.Turn.LastEventSequence);
        Assert.Equal([ChatTurnEventTypes.Queued], queued.Events.Select(e => e.Type));
        Assert.Null(queued.Turn.AnswerMessageId);

        Assert.Equal(ChatTurnStopOutcome.Stopped, (await this.TurnStore().StopAsync(this._userId, this._clientId, conversation)).Outcome);
        await this.ExecuteAsync($"DELETE FROM chat_turn_events WHERE turn_id = '{turn}'");
        var purged = await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 0);
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(ChatTurnStatus.Stopped, purged.Turn!.Status);
        Assert.Equal(2, purged.Turn.LastEventSequence);
        Assert.Equal(ChatTurnStopReasons.User, purged.Turn.StopReason);
        Assert.Equal(answer.Id, purged.Turn.AnswerMessageId);
        Assert.Empty(purged.Events);

        Assert.Equal(ChatTurnEventReadOutcome.TurnNotFound, (await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, other, turn, 0)).Outcome);
        Assert.Equal(
            ChatTurnEventReadOutcome.TurnNotFound,
            (await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, Guid.NewGuid(), 0)).Outcome);
        await this.ExecuteAsync($"DELETE FROM user_client_roles WHERE user_id = '{this._userId}'");
        Assert.Equal(
            ChatTurnEventReadOutcome.ConversationNotFound,
            (await this.TurnStore().ReadEventsAsync(this._userId, this._clientId, conversation, turn, 0)).Outcome);
    }

    [Fact]
    public async Task AnEventBatchOrAMessageWithAnOldGenerationIsRefused()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var paused = (await this.ClaimAsync(turn, "host-a:1"));
        await this.ExpireAsync(turn);
        var expired = Assert.Single(await this.Leases().ListExpiredAsync(), lease => lease.TurnId == turn);
        Assert.Equal(ChatTurnRequeueOutcome.Requeued, await this.Leases().TryRequeueExpiredAsync(expired, 3));
        var current = (await this.ClaimAsync(turn, "host-a:1"));
        var end = ChatTurnEnd.Completed(Guid.NewGuid(), "Late answer", this._model, null, null);

        var batch = await this.Writer().AppendAsync(paused.Lease, [ChatTurnEvents.Notice("late", "Late notice")]);
        var finish = await this.Writer().FinishAsync(paused.Lease, end);
        var start = await this.Writer().StartAsync(paused, Guid.NewGuid());
        var step = await this.Writer().StoreStepAsync(
            paused.Lease,
            new ChatTurnStep(
                Guid.NewGuid(), new ChatMessageContent(ToolCalls: [new ChatToolCall("c1", "lookup", "{}")]), this._model,
                new ChatTurnUsage(1, 1, 0, 0, null, true),
                [new ChatTurnToolMessage(Guid.NewGuid(), new ChatToolResult("c1", "lookup", "late data", "Late"))], 1, Guid.NewGuid()));

        Assert.False(step);
        Assert.False(batch);
        Assert.Null(finish);
        Assert.False(start);
        Assert.Equal(new[] { ChatTurnEventTypes.Queued }, await this.EventTypesAsync(turn));
        Assert.Single((await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages);
        Assert.NotNull(await this.Writer().FinishAsync(current.Lease, end));
    }

    [Fact]
    public async Task ThePartialUniqueIndexRefusesASecondActiveTurnInAConversation()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var insert = $"""
                      INSERT INTO chat_turns (id, conversation_id, tenant_id, client_id, user_id, user_message_id, status, connection_id,
                          configured_model_id, created_at, queued_at, lease_generation, resume_count, last_event_sequence, model_calls,
                          tool_calls, input_tokens, output_tokens)
                      VALUES (gen_random_uuid(), '{conversation}', '{this._tenantId}', '{this._clientId}', '{this._userId}', gen_random_uuid(),
                          'queued', gen_random_uuid(), gen_random_uuid(), now(), now(), 0, 0, 0, 0, 0, 0, 0)
                      """;

        var refused = await Assert.ThrowsAsync<PostgresException>(() => this.ExecuteAsync(insert));
        var second = await this.TurnStore().CreateAsync(this.Create(conversation, "Second"));
        await this.ExecuteAsync($"UPDATE chat_turns SET status = 'completed', ended_at = now() WHERE id = '{turn}'");
        await this.ExecuteAsync(insert);

        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal("ux_chat_turns_active_conversation", refused.ConstraintName);
        Assert.Equal(ChatTurnCreateOutcome.TurnRunning, second.Outcome);
    }

    // The conversation purge keeps a conversation past its retention period while its turn is queued or running, so the
    // purge never deletes a conversation under a running worker.
    [Fact]
    public async Task ThePurgeDeletesEventsFifteenMinutesAfterTheEndOfATurnAndSkipsConversationsWithAnActiveTurn()
    {
        var endedLongAgo = await this.QueueAsync(await this.ConversationAsync());
        var endedRecently = await this.QueueAsync(await this.ConversationAsync());
        await this.ExecuteAsync($"UPDATE chat_turns SET status = 'completed', ended_at = now() - interval '20 minutes' WHERE id = '{endedLongAgo}'");
        await this.ExecuteAsync($"UPDATE chat_turns SET status = 'completed', ended_at = now() - interval '5 minutes' WHERE id = '{endedRecently}'");
        var active = await this.ConversationAsync();
        await this.QueueAsync(active);
        var idle = await this.ConversationAsync();
        await this.ExecuteAsync($"UPDATE chat_conversations SET last_message_at = now() - interval '40 days' WHERE id IN ('{active}', '{idle}')");

        await this.TurnStore().PurgeEventsAsync(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(15));
        await this.Conversations().PurgeExpiredAsync(DateTimeOffset.UtcNow, 30);

        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_turn_events WHERE turn_id = '{endedLongAgo}'"));
        Assert.Equal(1, await this.CountAsync($"SELECT count(*) FROM chat_turn_events WHERE turn_id = '{endedRecently}'"));
        Assert.Equal(1, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{active}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_conversations WHERE id = '{idle}'"));
    }

    [Fact]
    public async Task DeletingAConversationDuringARunEndsTheWorkerWithoutAWrite()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var claim = (await this.ClaimAsync(turn, "host-a:1"));
        Assert.True(await this.Writer().StartAsync(claim, Guid.NewGuid()));

        Assert.True(await this.Conversations().DeleteAsync(this._userId, this._clientId, conversation));

        Assert.Equal(ChatTurnRenewal.Lost, await this.Leases().TryRenewAsync(claim.Lease, Lease));
        Assert.False(await this.Writer().AppendAsync(claim.Lease, [ChatTurnEvents.Notice("late", "Late notice")]));
        Assert.Null(await this.Writer().FinishAsync(claim.Lease, ChatTurnEnd.Completed(Guid.NewGuid(), "Late answer", this._model, null, null)));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_turn_events WHERE turn_id = '{turn}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_messages WHERE conversation_id = '{conversation}'"));
    }

    // The owner of the conversation lost the role after the check of the request, or the client removed the user. The
    // store creates no turn and leaves the active turn as it is.
    [Theory]
    [InlineData("UPDATE user_client_roles SET role = 'ClientViewer' WHERE user_id = '{0}'")]
    [InlineData("DELETE FROM user_client_roles WHERE user_id = '{0}'")]
    public async Task AUserWhoLostTheRoleCreatesAndStopsNoTurn(string change)
    {
        var withTurn = await this.ConversationAsync();
        var turn = await this.QueueAsync(withTurn);
        var withoutTurn = await this.ConversationAsync();
        await this.ExecuteAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, change, this._userId));

        var created = await this.TurnStore().CreateAsync(this.Create(withoutTurn, "Next"));
        var stopped = await this.TurnStore().StopAsync(this._userId, this._clientId, withTurn);

        Assert.Equal(ChatTurnCreateOutcome.ConversationNotFound, created.Outcome);
        Assert.Equal(ChatTurnStopOutcome.ConversationNotFound, stopped.Outcome);
        Assert.Equal("queued", await this.ScalarAsync<string>($"SELECT status FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(0, await this.CountAsync($"SELECT count(*) FROM chat_turns WHERE conversation_id = '{withoutTurn}'"));
    }

    // The stop arrives after the model answered or failed and before the worker stores the end. The store accepted the
    // stop, so the turn ends as stopped without a failure code, and a completed answer keeps its text.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopAcceptedBeforeTheEndWinsOverTheAnswerOrTheFailure(bool answered)
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var claim = await this.ClaimAsync(turn, "host-a:1");
        var messageId = Guid.NewGuid();
        Assert.True(await this.Writer().StartAsync(claim, messageId));
        Assert.Equal(ChatTurnStopOutcome.StopRequested, (await this.TurnStore().StopAsync(this._userId, this._clientId, conversation)).Outcome);
        var end = answered
            ? ChatTurnEnd.Completed(messageId, "The first one.", this._model, new ChatTurnUsage(10, 5, 0, 0, null, true), null)
            : ChatTurnEnd.Failed(messageId, this._model, ChatCodes.ModelUnavailable, "The provider is not available.");

        Assert.NotNull(await this.Writer().FinishAsync(claim.Lease, end));

        Assert.Equal(
            "stopped|user|",
            await this.ScalarAsync<string>($"SELECT status || '|' || stop_reason || '|' || coalesce(error_code, '') FROM chat_turns WHERE id = '{turn}'"));
        var answer = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!.Messages[^1];
        Assert.Equal(ChatMessageStatus.Stopped, answer.Status);
        Assert.Null(answer.ErrorCode);
        Assert.Equal(answered ? "The first one." : null, answer.Content.Text);
        Assert.Equal(ChatTurnEventTypes.Stopped, (await this.EventTypesAsync(turn))[^1]);
    }

    // The provider charged the call, so the record adds it to the turn and to the daily usage sample that the monthly hard
    // caps read. A repeated record of the same call, after a commit whose answer was lost, changes nothing, and the end of
    // the turn keeps the totals of the records.
    [Fact]
    public async Task TheRecordOfAModelCallCountsTheCallOnceInTheTurnAndInTheUsageSample()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        var claim = await this.ClaimAsync(turn, "host-a:1");
        var call = this.Call(turn, 1000, 200, 0.25m);

        Assert.Equal(new ChatTurnTotals(1, 0, 1000, 200, 0.25m), await this.Writer().RecordModelCallAsync(call));
        Assert.Equal(new ChatTurnTotals(1, 0, 1000, 200, 0.25m), await this.Writer().RecordModelCallAsync(call));
        Assert.Equal(new ChatTurnTotals(2, 0, 1500, 300, 0.75m), await this.Writer().RecordModelCallAsync(this.Call(turn, 500, 100, 0.5m)));
        Assert.NotNull(
            await this.Writer().FinishAsync(
                claim.Lease, ChatTurnEnd.Completed(Guid.NewGuid(), "Done", this._model, new ChatTurnUsage(500, 100, 0, 0, 0.5m, false), null)));

        Assert.Equal(
            "2|1500|300|0.75000000",
            await this.ScalarAsync<string>(
                $"SELECT model_calls || '|' || input_tokens || '|' || output_tokens || '|' || estimated_cost_usd FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal("1500|300|0.750000", await this.SampleAsync());
        var baseline = await new ReviewSpendAccumulator(this._contexts, new ClientTokenUsageRepository(new MeisterProPRDbContext(this._dbOptions)))
            .GetBaselineAsync(ReviewSpendSubject.ForClient(turn, this._clientId), DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.Equal(new ReviewScopeSpend(0.75m, false), baseline.ClientMonthToDate);
    }

    // A stop of the instance ended a streamed answer before the provider reported its usage, so the first call carries an
    // estimate. The continued run answers with a measured call, and the usage of the end still marks the cost of the turn
    // as approximate, because its totals hold the estimate.
    [Fact]
    public async Task AnEstimatedCallMakesTheCostOfTheTurnApproximateUntilItsEnd()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        var interrupted = await this.ClaimAsync(turn, "host-a:1");
        var estimated = this.Call(turn, 400, 7, 0.000414m) with { CostIsApproximate = true };

        await this.Writer().RecordModelCallAsync(estimated);
        await this.Writer().RecordModelCallAsync(estimated);
        Assert.True(await this.Leases().TryReleaseAsync(interrupted.Lease));
        var continued = await this.ClaimAsync(turn, "host-b:2");
        await this.Writer().RecordModelCallAsync(this.Call(turn, 500, 100, 0.5m));
        Assert.NotNull(
            await this.Writer().FinishAsync(
                continued.Lease, ChatTurnEnd.Completed(Guid.NewGuid(), "Done", this._model, new ChatTurnUsage(500, 100, 0, 0, 0.5m, false), null)));

        Assert.Equal(new ChatTurnTotals(1, 0, 400, 7, 0.000414m, CostIsApproximate: true), continued.Totals);

        Assert.Equal(
            "2|900|107|true",
            await this.ScalarAsync<string>(
                $"SELECT model_calls || '|' || input_tokens || '|' || output_tokens || '|' || cost_is_approximate FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(
            "900|107|true",
            await this.ScalarAsync<string>(
                $"""
                 SELECT (payload_json->>'inputTokens') || '|' || (payload_json->>'outputTokens') || '|' || (payload_json->>'costIsApproximate')
                 FROM chat_turn_events WHERE turn_id = '{turn}' AND type = '{ChatTurnEventTypes.Usage}'
                 """));
    }

    // A stopped streamed answer is recorded with an estimate. The Spend view of the client counts the estimated cost and
    // marks the spend of the month as approximate, and so do the monthly scopes that the caps check.
    [Fact]
    public async Task TheBudgetShowsTheSpendOfAnEstimatedCallAsApproximate()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        await this.ClaimAsync(turn, "host-a:1");

        await this.Writer().RecordModelCallAsync(this.Call(turn, 1000, 200, 0.25m));
        await this.Writer().RecordModelCallAsync(this.Call(turn, 400, 7, 0.5m) with { CostIsApproximate = true });

        var db = new MeisterProPRDbContext(this._dbOptions);
        var usage = new ClientTokenUsageRepository(db);
        var resets = new BudgetSpendResetRepository(this._contexts);
        var consumption = await new ClientBudgetConsumptionService(
                new BudgetCapsProvider(this._contexts, resets, TimeProvider.System),
                usage,
                resets,
                new AppUserRepository(db),
                TimeProvider.System)
            .GetConsumptionAsync(this._clientId);
        var baseline = await new ReviewSpendAccumulator(this._contexts, usage)
            .GetBaselineAsync(ReviewSpendSubject.ForClient(turn, this._clientId), DateOnly.FromDateTime(DateTime.UtcNow));

        Assert.Equal((0.75m, true), (consumption.SpentToDateUsd, consumption.SpendIsApproximate));
        Assert.Equal(new ReviewScopeSpend(0.75m, true), baseline.ClientMonthToDate);
        Assert.True(baseline.TenantMonthToDate.IsApproximate);
    }

    // A call without a price or with an approximate cost, such as an estimate, makes the cost of the turn and of its daily
    // usage sample approximate. A measured and priced call leaves both exact.
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task TheCostOfTheTurnAndOfItsSampleIsApproximateAfterACallWithoutAPriceOrWithAnApproximateCost(
        bool priced,
        bool approximateCall,
        bool approximate)
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        await this.ClaimAsync(turn, "host-a:1");

        await this.Writer().RecordModelCallAsync(this.Call(turn, 500, 100, priced ? 0.5m : null) with { CostIsApproximate = approximateCall });

        Assert.Equal(approximate, await this.ScalarAsync<bool>($"SELECT cost_is_approximate FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal(
            approximate,
            await this.ScalarAsync<bool>(
                $"SELECT cost_is_approximate FROM client_token_usage_samples WHERE client_id = '{this._clientId}' AND model_id = 'gpt-chat'"));
    }

    // The record writes the turn and the sample in one transaction, so a failed sample leaves the turn unchanged, and the
    // repeated record counts the call once.
    [Fact]
    public async Task ARecordWhoseSampleFailsChangesNothingAndItsRepetitionCountsTheCallOnce()
    {
        var turn = await this.QueueAsync(await this.ConversationAsync());
        await this.ClaimAsync(turn, "host-a:1");
        var call = this.Call(turn, 1000, 200, 0.25m);
        var failing = new ChatTurnEventWriter(new ContextFactory(this.Intercepted(new FailingSampleUpsert())), this._codec);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.RecordModelCallAsync(call));
        var afterFailure = await this.ScalarAsync<int>($"SELECT model_calls FROM chat_turns WHERE id = '{turn}'");
        await this.Writer().RecordModelCallAsync(call);

        Assert.Equal(0, afterFailure);
        Assert.Equal(1, await this.ScalarAsync<int>($"SELECT model_calls FROM chat_turns WHERE id = '{turn}'"));
        Assert.Equal("1000|200|0.250000", await this.SampleAsync());
    }

    // The user deleted the conversation with its turn while the model answered. The provider charged the call, so the
    // budget still counts it.
    [Fact]
    public async Task TheRecordOfAModelCallOfADeletedConversationStillCountsInTheUsageSample()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        await this.ClaimAsync(turn, "host-a:1");
        Assert.True(await this.Conversations().DeleteAsync(this._userId, this._clientId, conversation));

        await this.Writer().RecordModelCallAsync(this.Call(turn, 1000, 200, 0.25m));

        Assert.Equal("1000|200|0.250000", await this.SampleAsync());
    }

    // The turn of the conversation ends between the read of the page and the read of the active turns. Both reads see the
    // same snapshot, so the conversation that the filter running selected still shows its running turn.
    [Fact]
    public async Task TheListReadsThePageAndItsActiveTurnsInOneSnapshot()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var hook = new OnceAfterQuery(
            sql => sql.Contains("chat_conversations", StringComparison.Ordinal),
            async () => Assert.Equal(
                ChatTurnStopOutcome.Stopped,
                (await this.TurnStore().StopAsync(this._userId, this._clientId, conversation)).Outcome));
        var store = new ChatConversationStore(new MeisterProPRDbContext(this.Intercepted(hook)), this._codec);

        var page = await store.ListAsync(this._userId, this._clientId, new ChatConversationQuery(null, null, 50, null, Running: true));

        Assert.Equal(1, hook.Calls);
        Assert.Equal(turn, Assert.Single(page, summary => summary.Id == conversation).RunningTurn!.Id);
    }

    // The worker that ran the turn is lost, so the sweep that ends the turn records which repositories the model received.
    [Fact]
    public async Task TheLastLossWritesTheAuditEventWithTheStoredToolResults()
    {
        var conversation = await this.ConversationAsync();
        var turn = await this.QueueAsync(conversation);
        var audit = Substitute.For<IUserAccountAuditLog>();
        var audits = new List<ChatTurnAudit>();
        audit.When(log => log.ChatTurnCompleted(Arg.Any<ChatTurnAudit>())).Do(call => audits.Add(call.Arg<ChatTurnAudit>()));
        var sweep = new ChatTurnLeaseStore(this._contexts, this._codec, audit: audit);

        var claim = await this.ClaimAsync(turn, "host-1:1");
        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", claim.TraceParent);
        Assert.True(await this.Writer().StartAsync(claim, Guid.NewGuid()));
        Assert.True(
            await this.Writer().StoreStepAsync(
                claim.Lease,
                new ChatTurnStep(
                    Guid.NewGuid(),
                    new ChatMessageContent(ToolCalls: [new ChatToolCall("c1", "lookup", "{}"), new ChatToolCall("c2", "lookup", "{}")]),
                    this._model,
                    new ChatTurnUsage(1, 1, 0, 0, null, true),
                    [
                        new ChatTurnToolMessage(Guid.NewGuid(), new ChatToolResult("c1", "lookup", "data", "Read", Repositories: ["17"])),
                        new ChatTurnToolMessage(Guid.NewGuid(), new ChatToolResult("c2", "lookup", "no", "No", ChatToolOutcome.Refused)),
                    ],
                    2,
                    Guid.NewGuid())));
        await this.ExpireAsync(turn);
        var expired = Assert.Single(await sweep.ListExpiredAsync(), lease => lease.TurnId == turn);
        Assert.Equal(ChatTurnRequeueOutcome.Requeued, await sweep.TryRequeueExpiredAsync(expired, 2));
        Assert.Empty(audits);
        await this.ClaimAsync(turn, "host-2:1");
        await this.ExpireAsync(turn);
        expired = Assert.Single(await sweep.ListExpiredAsync(), lease => lease.TurnId == turn);

        Assert.Equal(ChatTurnRequeueOutcome.Failed, await sweep.TryRequeueExpiredAsync(expired, 2));

        var written = Assert.Single(audits);
        Assert.Equal((this._userId, this._clientId, conversation, turn), (written.UserId, written.ClientId, written.ConversationId, written.TurnId));
        Assert.Equal((this._model, "failed", 2, 1), (written.Model, written.Outcome, written.Totals.ToolCalls, written.RefusedToolCalls));
        Assert.Equal(["17"], written.Repositories);
    }

    // The execution authority knows the turn by the identifier of the admission, so the store keeps it, and the lookup before
    // the admission sees the active turn and no conversation of another user.
    [Fact]
    public async Task ATurnKeepsItsIdentifierAndTheLookupShowsItToItsUserOnly()
    {
        var conversation = await this.ConversationAsync();
        var create = this.Create(conversation, "Which pull requests are open?");

        var created = await this.TurnStore().CreateAsync(create);

        Assert.Equal(create.TurnId, created.TurnId);
        var found = (await this.Conversations().FindAsync(this._userId, this._clientId, conversation))!;
        Assert.Equal((create.TurnId, 1), (found.RunningTurn!.Id, found.MessageCount));
        Assert.Null(await this.Conversations().FindAsync(Guid.NewGuid(), this._clientId, conversation));
        await this.TurnStore().StopAsync(this._userId, this._clientId, conversation);
        Assert.Null((await this.Conversations().FindAsync(this._userId, this._clientId, conversation))!.RunningTurn);
    }

    // The claim of every worker returns the versions that the message selected, and the message and the conversation show the
    // agent and the skill later.
    [Fact]
    public async Task ATurnKeepsTheVersionsOfItsDefinitions()
    {
        var conversation = await this.ConversationAsync();
        var agent = new AiDefinitionVersionReference(Guid.NewGuid(), 3);
        var skill = new AiDefinitionVersionReference(Guid.NewGuid(), 2);
        var instruction = new AiDefinitionVersionReference(Guid.NewGuid(), 1);
        var definitions = new ChatTurnDefinitions(agent, skill, [instruction], [skill]);
        var created = await this.TurnStore().CreateAsync(
            this.Create(conversation, "Check this.") with { Selection = new ChatDefinitionSelection(definitions, "Reviewer", "Migration", null) });
        var turn = created.TurnId!.Value;

        var first = await this.ClaimAsync(turn, "host-a:1");
        Assert.True(await this.Leases().TryReleaseAsync(first.Lease));
        var second = await this.ClaimAsync(turn, "host-b:2");

        Assert.Equivalent(definitions, first.Definitions, strict: true);
        Assert.Equivalent(definitions, second.Definitions, strict: true);
        var stored = (await this.Conversations().GetAsync(this._userId, this._clientId, conversation))!;
        Assert.Equal(agent.Id, stored.Conversation.LastAgentId);
        Assert.Equal(new ChatMessageDefinition(agent.Id, 3, "Reviewer"), stored.Messages[0].Content.Agent);
        Assert.Equal(new ChatMessageDefinition(skill.Id, 2, "Migration"), stored.Messages[0].Content.Skill);

        // The next message without an agent returns the conversation to "General".
        await this.TurnStore().StopAsync(this._userId, this._clientId, conversation);
        await this.ExecuteAsync($"UPDATE chat_turns SET status = 'stopped', lease_owner = NULL, lease_expires_at = NULL WHERE id = '{turn}'");
        var next = await this.ClaimAsync(await this.QueueAsync(conversation), "host-a:1");
        Assert.Null(next.Definitions);
        Assert.Null((await this.Conversations().FindAsync(this._userId, this._clientId, conversation))!.LastAgentId);
    }

    private ChatTurnRunner Runner(IAiRuntimeResolver runtimes, ChatTurnEventSignal? signal = null, IChatToolProvider? tools = null)
    {
        if (tools is null)
        {
            tools = Substitute.For<IChatToolProvider>();
            tools.OpenAsync(Arg.Any<ChatToolContext>(), Arg.Any<CancellationToken>()).Returns(new ChatToolSet([], 0, null));
        }

        var db = new MeisterProPRDbContext(this._dbOptions);
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new CapabilitySnapshot(
                call.ArgAt<string>(0), call.ArgAt<string>(0), true, PremiumCapabilityOverrideState.Default, true, null, null));
        var definitions = new ChatDefinitionCatalog(new AiDefinitionStore(db), licensing);
        var availability = new ChatAvailabilityService(
            new ChatSettingsStore(db),
            new ChatModelCatalog(Substitute.For<IAiConnectionRepository>(), Substitute.For<IAiConnectionScopeGuard>()),
            new AppUserRepository(db),
            Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions { AllowedByDefault = true }),
            licensing,
            definitions);
        var budget = new ChatBudgetCheck(
            TimeProvider.System,
            new BudgetCapsProvider(this._contexts, new BudgetSpendResetRepository(this._contexts), TimeProvider.System),
            new ReviewSpendAccumulator(this._contexts, new ClientTokenUsageRepository(db)));
        return new ChatTurnRunner(
            availability,
            budget,
            new ChatExecutionScopes(),
            runtimes,
            this.Conversations(),
            new ChatTurnEventWriter(this._contexts, this._codec, signal: signal),
            tools,
            definitions,
            Microsoft.Extensions.Options.Options.Create(new ChatTurnOptions()),
            NullLogger<ChatTurnRunner>.Instance,
            new ChatTokenEstimator());
    }

    private IAiRuntimeResolver AnsweringRuntimes(ChatResponse response)
    {
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>()).Returns(response);
        return this.Runtimes(chat, streaming: false);
    }

    private IAiRuntimeResolver Runtimes(IChatClient chat, bool streaming)
    {
        var runtime = Substitute.For<IResolvedAiChatRuntime>();
        runtime.Capabilities.Returns(
            new Application.Features.Reviewing.Execution.Models.AgentReviewRuntimeCapabilities(false, false, false, false, SupportsStreaming: streaming));
        runtime.ChatClient.Returns(chat);
        var model = new Application.DTOs.AiConfiguredModelDto(this._model.ConfiguredModelId, "gpt-chat", "gpt-chat", [], []);
        runtime.Model.Returns(model);
        runtime.Connection.Returns(
            new Application.DTOs.AiConnectionDto(
                this._model.ConnectionId,
                this._clientId,
                "Chat connection",
                "meisterdev/openAiCompatible",
                "https://ai.example.test/",
                "meisterdev/openAiCompatible:ApiKey",
                AiDiscoveryMode.ManualOnly,
                true,
                [model],
                [],
                new Application.DTOs.AiVerificationResultDto(MeisterDev.Ai.Providers.Enums.AiVerificationStatus.Verified),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow));
        var runtimes = Substitute.For<IAiRuntimeResolver>();
        runtimes.ResolveChatRuntimeForUseAsync(
                this._clientId,
                this._model.ConfiguredModelId,
                ClientAiModelUse.Chat,
                Arg.Any<AiReasoningLevelOverride?>(),
                Arg.Any<CancellationToken>())
            .Returns(runtime);
        return runtimes;
    }

    private ChatTurnCreate Create(Guid conversation, string text) =>
        new(
            Guid.NewGuid(), this._tenantId, this._clientId, this._userId, conversation, text, null, this._model, "gpt-chat", null,
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");

    private async Task<Guid> ConversationAsync() =>
        (await this.Conversations().CreateAsync(new ChatConversationCreate(this._tenantId, this._clientId, this._userId, ChatConversationKind.General, null)))
        .Id;

    private async Task<Guid> QueueAsync(Guid conversation)
    {
        var created = await this.TurnStore().CreateAsync(this.Create(conversation, "Which pull requests are open?"));
        Assert.Equal(ChatTurnCreateOutcome.Created, created.Outcome);
        return created.TurnId!.Value;
    }

    // Claims the turn through the oldest-first claim of the workers: the turn becomes older than every other queued turn
    // of the database, so the claim takes it first.
    private async Task<ChatTurnClaim> ClaimAsync(Guid turn, string owner)
    {
        await this.ExecuteAsync(
            $"UPDATE chat_turns SET queued_at = (SELECT min(queued_at) FROM chat_turns WHERE status = 'queued') - interval '1 second' WHERE id = '{turn}'");
        var claim = await this.Leases().TryClaimNextAsync(owner, Lease, TimeSpan.Zero);
        Assert.Equal(turn, claim?.TurnId);
        return claim!;
    }

    // Ends the queued turns that earlier tests of the collection left, so a claim finds only the turns of the test.
    private Task StopQueuedTurnsAsync() =>
        this.ExecuteAsync("UPDATE chat_turns SET status = 'stopped', ended_at = now() WHERE status = 'queued'");

    private ChatTurnModelCall Call(Guid turn, long input, long output, decimal? cost) =>
        new(turn, Guid.NewGuid(), this._clientId, this._model.ConnectionId, "gpt-chat", string.Empty, input, output, 0, 0, 0, cost);

    private Task<string> SampleAsync() =>
        this.ScalarAsync<string>(
            $"SELECT input_tokens || '|' || output_tokens || '|' || estimated_cost_usd FROM client_token_usage_samples WHERE client_id = '{this._clientId}' AND model_id = 'gpt-chat'");

    private DbContextOptions<MeisterProPRDbContext> Intercepted(IInterceptor interceptor) =>
        new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(interceptor)
            .Options;

    private Task ExpireAsync(Guid turn) =>
        this.ExecuteAsync($"UPDATE chat_turns SET lease_expires_at = now() - interval '1 second' WHERE id = '{turn}'");

    private async Task<string[]> EventTypesAsync(Guid turn)
    {
        var types = new List<string>();
        await using var command = new NpgsqlCommand($"SELECT type FROM chat_turn_events WHERE turn_id = '{turn}' ORDER BY sequence", this._connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            types.Add(reader.GetString(0));
        }

        return [.. types];
    }

    private ChatConversationStore Conversations() => new(new MeisterProPRDbContext(this._dbOptions), this._codec);

    private ChatTurnStore TurnStore() => new(new MeisterProPRDbContext(this._dbOptions), this._codec);

    private ChatTurnLeaseStore Leases() => new(this._contexts, this._codec);

    private ChatTurnEventWriter Writer() => new(this._contexts, this._codec);

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountAsync(string sql) => await this.ScalarAsync<long>(sql);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ContextFactory(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }

    // Runs the action once, after the first query of the store whose text matches, through other connections. The action
    // commits before the store reads the rows of the query or runs its next query.
    private sealed class OnceAfterQuery(Func<string, bool> matches, Func<Task> action) : DbCommandInterceptor
    {
        public int Calls { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (this.Calls == 0 && matches(command.CommandText))
            {
                this.Calls++;
                await action();
            }

            return result;
        }
    }

    // Fails the upsert of the daily usage sample, the last write of the record of a model call.
    private sealed class FailingSampleUpsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("client_token_usage_samples", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The database refused the usage sample.")
                : ValueTask.FromResult(result);
    }
}
