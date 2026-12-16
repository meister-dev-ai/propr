// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>
///     A logger of the category <typeparamref name="T" /> that writes every entry to another logger. A test that composes
///     a service from several collaborators passes one logger to all of them and reads the entries of all of them there.
/// </summary>
/// <typeparam name="T">The category of the logger.</typeparam>
public sealed class ForwardingLogger<T>(ILogger target) : ILogger<T>
{
    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        return target.BeginScope(state);
    }

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel)
    {
        return target.IsEnabled(logLevel);
    }

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        target.Log(logLevel, eventId, state, exception, formatter);
    }
}
