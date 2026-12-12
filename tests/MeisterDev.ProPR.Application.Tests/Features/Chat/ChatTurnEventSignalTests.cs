// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The in-process signal that wakes the readers of the events of a turn after a write on this instance.</summary>
public sealed class ChatTurnEventSignalTests
{
    private readonly ChatTurnEventSignal _signal = new();

    // A reader takes the task before its read, so a write between the read and the wait still wakes it.
    [Fact]
    public void ANotificationAfterTheTaskWasTakenCompletesIt()
    {
        var turn = Guid.NewGuid();
        using var subscription = this._signal.Subscribe(turn);
        var changed = subscription.Changed;

        this._signal.Notify(turn);

        Assert.True(changed.IsCompletedSuccessfully);
        Assert.False(subscription.Changed.IsCompleted);
    }

    [Fact]
    public void ANotificationOfAnotherTurnLeavesTheReaderWaiting()
    {
        using var subscription = this._signal.Subscribe(Guid.NewGuid());
        var changed = subscription.Changed;

        this._signal.Notify(Guid.NewGuid());

        Assert.False(changed.IsCompleted);
    }

    [Fact]
    public void TheLastReaderOfATurnRemovesItsWatch()
    {
        var turn = Guid.NewGuid();
        var first = this._signal.Subscribe(turn);
        var second = this._signal.Subscribe(turn);

        first.Dispose();
        first.Dispose();
        Assert.Equal(1, this._signal.WatchedTurns);
        second.Dispose();

        Assert.Equal(0, this._signal.WatchedTurns);
        this._signal.Notify(turn);
    }
}
