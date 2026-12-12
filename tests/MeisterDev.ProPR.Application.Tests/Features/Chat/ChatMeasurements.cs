// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics.Metrics;
using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The measurements of one <see cref="ChatTelemetry" /> on a meter of its own, as the sums per instrument and tag value.</summary>
internal sealed class ChatMeasurements : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, double> _sums = [];

    public ChatMeasurements()
    {
        var meter = $"chat-test-{Guid.NewGuid():N}";
        this._listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meter)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        this._listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => this.Add(instrument, value, tags));
        this._listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => this.Add(instrument, value, tags));
        this._listener.Start();
        this.Telemetry = new ChatTelemetry(meter);
    }

    public ChatTelemetry Telemetry { get; }

    /// <summary>The sum of an instrument for tag values joined by a comma, such as <c>meisterpropr_chat_turns_total:failed</c>, or null.</summary>
    public double? this[string key]
    {
        get
        {
            lock (this._lock)
            {
                return this._sums.TryGetValue(key, out var sum) ? sum : null;
            }
        }
    }

    public void Dispose()
    {
        this._listener.Dispose();
        this.Telemetry.Dispose();
    }

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var values = new List<string>();
        foreach (var tag in tags)
        {
            values.Add($"{tag.Value}");
        }

        var key = values.Count == 0 ? instrument.Name : $"{instrument.Name}:{string.Join(',', values)}";
        lock (this._lock)
        {
            this._sums[key] = this._sums.GetValueOrDefault(key) + value;
        }
    }
}
