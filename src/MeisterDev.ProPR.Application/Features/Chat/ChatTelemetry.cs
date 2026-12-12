// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The traces and the metrics of the turns of the chat.</summary>
/// <remarks>
///     <para>
///         The spans <c>chat.turn</c> and <c>chat.tool</c> belong to the source <see cref="ActivitySourceName" />. A run of a
///         turn starts after the request that queued the turn has ended, so its span starts a trace of its own and links to
///         the request.
///     </para>
///     <para>
///         The instruments share the meter of the other ProPR metrics, so an installation exports them without further
///         configuration. The tags hold outcomes, the names of the tools and the place of a stream. The tags of the spans
///         also hold identifiers and counts. Neither holds texts, paths, results or names of users, clients or repositories.
///     </para>
/// </remarks>
public sealed class ChatTelemetry : IDisposable
{
    /// <summary>The trace source of the chat.</summary>
    public const string ActivitySourceName = "MeisterProPR.Chat";

    /// <summary>The meter that the ProPR metrics share.</summary>
    internal const string DefaultMeterName = "MeisterDEV.ProPR";

    /// <summary>The tag value for a tool that the model named and the turn does not offer.</summary>
    internal const string UnknownTool = "unknown";

    private static readonly ActivitySource Source = new(ActivitySourceName, "1.0.0");

    private readonly Meter _meter;
    private readonly UpDownCounter<long> _openStreams;
    private readonly Counter<long> _resumes;
    private readonly UpDownCounter<long> _runningTurns;
    private readonly Counter<long> _toolCalls;
    private readonly Histogram<double> _turnDuration;
    private readonly Histogram<double> _turnQueueTime;
    private readonly Counter<long> _turns;

    /// <summary>Creates the instruments on the meter that the ProPR metrics share.</summary>
    public ChatTelemetry()
        : this(DefaultMeterName)
    {
    }

    /// <summary>Creates the instruments on a meter of the given name, so that a test reads only its own measurements.</summary>
    /// <param name="meterName">The name of the meter.</param>
    internal ChatTelemetry(string meterName)
    {
        this._meter = new Meter(meterName, "1.0.0");
        this._turns = this._meter.CreateCounter<long>("meisterpropr_chat_turns_total", "turns", "Chat turns that ended, by outcome");
        this._toolCalls = this._meter.CreateCounter<long>("meisterpropr_chat_tool_calls_total", "calls", "Tool calls of chat turns, by tool and outcome");
        this._turnDuration = this._meter.CreateHistogram<double>(
            "meisterpropr_chat_turn_duration_seconds",
            "s",
            "Time from the first start of a chat turn to its end, by outcome");
        this._turnQueueTime = this._meter.CreateHistogram<double>(
            "meisterpropr_chat_turn_queue_seconds",
            "s",
            "Time from the message of the user to the first start of its chat turn");
        this._runningTurns = this._meter.CreateUpDownCounter<long>("meisterpropr_chat_turns_running", "turns", "Chat turns that this instance runs");
        this._resumes = this._meter.CreateCounter<long>(
            "meisterpropr_chat_turn_resumes_total",
            "resumes",
            "Chat turns that went back to the queue, after a planned stop of their instance (released) or after the loss of their instance (expired)");
        this._openStreams = this._meter.CreateUpDownCounter<long>(
            "meisterpropr_chat_event_streams_open",
            "streams",
            "Open event streams of chat turns on this instance, for a turn that this instance (local) or another one (remote) ran when the stream opened");
    }

    /// <inheritdoc />
    public void Dispose() => this._meter.Dispose();

    /// <summary>Starts the span of a run of a turn. It links to the request that queued the turn.</summary>
    /// <param name="claim">The claim of the worker.</param>
    /// <returns>The span, or null when nothing records the traces of the chat.</returns>
    internal static Activity? StartTurn(ChatTurnClaim claim)
    {
        List<ActivityLink> links = ActivityContext.TryParse(claim.TraceParent, null, out var request) ? [new ActivityLink(request)] : [];
        var activity = Source.StartActivity(ActivityKind.Internal, default(ActivityContext), links: links, name: "chat.turn");
        activity?
            .SetTag("chat.turn.id", claim.TurnId)
            .SetTag("chat.client.id", claim.ClientId)
            .SetTag("chat.model.id", claim.Model.ConfiguredModelId)
            .SetTag("chat.agent.id", claim.Definitions?.Agent?.Id)
            .SetTag("chat.turn.resumes", claim.ResumeCount);
        return activity;
    }

    /// <summary>Starts the span of a tool call.</summary>
    /// <param name="tool">The name of the tool, or <see cref="UnknownTool" />.</param>
    internal static Activity? StartToolCall(string tool) => Source.StartActivity("chat.tool")?.SetTag("chat.tool.name", tool);

    /// <summary>Counts a running turn until the caller disposes the result, and records the queue time at the first claim.</summary>
    /// <param name="claim">The claim of the worker.</param>
    internal IDisposable TurnRunning(ChatTurnClaim claim)
    {
        if (claim.Lease.Generation == 1)
        {
            this._turnQueueTime.Record(Seconds(claim.StartedAt - claim.CreatedAt));
        }

        return new Open(this._runningTurns, default);
    }

    /// <summary>Counts a tool call.</summary>
    internal void ToolCalled(string tool, ChatToolOutcome outcome) =>
        this._toolCalls.Add(1, new KeyValuePair<string, object?>("tool", tool), Outcome(Name(outcome)));

    /// <summary>Counts a turn that ended.</summary>
    /// <param name="status">Completed, stopped or failed.</param>
    /// <param name="duration">The time since the first start of the turn, or null for a turn that no worker ended.</param>
    public void TurnEnded(ChatTurnStatus status, TimeSpan? duration = null)
    {
        this._turns.Add(1, Outcome(Name(status)));
        if (duration is { } elapsed)
        {
            this._turnDuration.Record(Seconds(elapsed), Outcome(Name(status)));
        }
    }

    /// <summary>Counts a turn that went back to the queue.</summary>
    /// <param name="released">True after a planned stop of the instance, false after the expiry of the lease.</param>
    public void TurnRequeued(bool released) =>
        this._resumes.Add(1, new KeyValuePair<string, object?>("cause", released ? "released" : "expired"));

    /// <summary>Counts an open event stream until the caller disposes the result.</summary>
    /// <param name="local">Whether this instance runs the turn.</param>
    internal IDisposable StreamOpened(bool local) =>
        new Open(this._openStreams, new KeyValuePair<string, object?>("turn", local ? "local" : "remote"));

    /// <summary>The name of an outcome of a tool call in a tag.</summary>
    internal static string Name(ChatToolOutcome outcome) => outcome switch
    {
        ChatToolOutcome.Ok => "ok",
        ChatToolOutcome.Refused => "refused",
        _ => "failed",
    };

    /// <summary>The name of the end of a turn in a tag and in the audit log.</summary>
    public static string Name(ChatTurnStatus status) => status switch
    {
        ChatTurnStatus.Completed => "completed",
        ChatTurnStatus.Stopped => "stopped",
        _ => "failed",
    };

    // The clocks of the database and of the instance can differ, so a short time can compute as negative.
    private static double Seconds(TimeSpan time) => Math.Max(0, time.TotalSeconds);

    private static KeyValuePair<string, object?> Outcome(string outcome) => new("outcome", outcome);

    private sealed class Open : IDisposable
    {
        private readonly UpDownCounter<long> _counter;
        private readonly KeyValuePair<string, object?>? _tag;
        private int _closed;

        public Open(UpDownCounter<long> counter, KeyValuePair<string, object?> tag)
        {
            this._counter = counter;
            this._tag = tag.Key is null ? null : tag;
            this.Add(1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._closed, 1) == 0)
            {
                this.Add(-1);
            }
        }

        private void Add(long change)
        {
            if (this._tag is { } tag)
            {
                this._counter.Add(change, tag);
            }
            else
            {
                this._counter.Add(change);
            }
        }
    }
}
