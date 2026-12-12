// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The capacity of an instance for turns, the limits of a turn and the timing of the leases of turns.</summary>
public sealed class ChatTurnOptions
{
    /// <summary>The installation variable that sets how many turns one instance runs at the same time.</summary>
    public const string MaxRunningTurnsPerInstanceSetting = "CHAT_MAX_RUNNING_TURNS_PER_INSTANCE";

    /// <summary>The installation variable that sets <see cref="MaxToolCallsPerTurn" />.</summary>
    public const string MaxToolCallsPerTurnSetting = "CHAT_MAX_TOOL_CALLS_PER_TURN";

    /// <summary>The installation variable that sets <see cref="MaxModelCallsPerTurn" />.</summary>
    public const string MaxModelCallsPerTurnSetting = "CHAT_MAX_MODEL_CALLS_PER_TURN";

    /// <summary>The installation variable that sets <see cref="MaxTurnDuration" /> in seconds.</summary>
    public const string MaxTurnSecondsSetting = "CHAT_MAX_TURN_SECONDS";

    /// <summary>The installation variable that sets <see cref="MaxInputTokensPerTurn" />.</summary>
    public const string MaxInputTokensPerTurnSetting = "CHAT_MAX_INPUT_TOKENS_PER_TURN";

    /// <summary>The installation variable that sets <see cref="MaxToolResultCharacters" />.</summary>
    public const string MaxToolResultCharactersSetting = "CHAT_MAX_TOOL_RESULT_CHARACTERS";

    /// <summary>The number of turns that one instance runs at the same time when the installation sets none.</summary>
    public const int DefaultMaxRunningTurnsPerInstance = 50;

    /// <summary>
    ///     How many turns one instance runs at the same time. The messages of a running turn stay in the memory of the
    ///     instance, so the value bounds the capacity of an instance. Further turns stay queued until a slot frees.
    /// </summary>
    public int MaxRunningTurnsPerInstance { get; set; } = DefaultMaxRunningTurnsPerInstance;

    /// <summary>How many tool calls a turn runs. ProPR then asks the model for an answer from the results that it has.</summary>
    public int MaxToolCallsPerTurn { get; set; } = 24;

    /// <summary>How many model calls a turn makes, with the last one for the answer without further tool calls.</summary>
    public int MaxModelCallsPerTurn { get; set; } = 12;

    /// <summary>How long a turn runs from its first start. ProPR then stops the turn and keeps the text that the model wrote.</summary>
    public TimeSpan MaxTurnDuration { get; set; } = TimeSpan.FromSeconds(300);

    /// <summary>
    ///     The sum of the input tokens of the model calls from which ProPR runs no further tool calls and asks the model for
    ///     an answer from the results that it has.
    /// </summary>
    public int MaxInputTokensPerTurn { get; set; } = 400_000;

    /// <summary>The most characters of a tool result that the model receives and ProPR stores.</summary>
    public int MaxToolResultCharacters { get; set; } = 16_000;

    /// <summary>How long a claim or a renewal keeps a turn with its worker.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the heartbeat renews the lease of a running turn and reads its stop flag.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>After how many failed renewals in a row the worker treats the lease as lost.</summary>
    public int MaxFailedRenewals { get; set; } = 3;

    /// <summary>How often the worker claims waiting turns and requeues turns whose lease expired.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     How long a turn waits in the queue before the sweep of any instance claims it. The instance that received the
    ///     message claims it first through its channel.
    /// </summary>
    public TimeSpan SweepQueueAge { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>At which loss of its instance a turn fails with <c>instance_lost</c>.</summary>
    public int MaxInstanceLosses { get; set; } = 3;

    /// <summary>
    ///     The time after the end of a turn from which the events of the turn are eligible for deletion. The purge of the chat
    ///     deletes them in its next run.
    /// </summary>
    public TimeSpan EventRetention { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    ///     Reads the installation variables. A value that is no whole number above zero counts as absent, so a typing error
    ///     leaves the default in place.
    /// </summary>
    /// <param name="read">Returns the raw value of an installation variable, or null.</param>
    public void Apply(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        this.MaxRunningTurnsPerInstance = Number(MaxRunningTurnsPerInstanceSetting, this.MaxRunningTurnsPerInstance);
        this.MaxToolCallsPerTurn = Number(MaxToolCallsPerTurnSetting, this.MaxToolCallsPerTurn);
        this.MaxModelCallsPerTurn = Number(MaxModelCallsPerTurnSetting, this.MaxModelCallsPerTurn);
        this.MaxTurnDuration = Number(MaxTurnSecondsSetting, 0) is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : this.MaxTurnDuration;
        this.MaxInputTokensPerTurn = Number(MaxInputTokensPerTurnSetting, this.MaxInputTokensPerTurn);
        this.MaxToolResultCharacters = Number(MaxToolResultCharactersSetting, this.MaxToolResultCharacters);

        int Number(string setting, int fallback) =>
            int.TryParse(read(setting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;
    }
}
