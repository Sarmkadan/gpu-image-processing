#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace GpuImageProcessing.Tests.Services;

/// <summary>
/// One message recorded by <see cref="CapturingLogger{T}"/>.
/// </summary>
/// <param name="Level">Severity the message was logged at.</param>
/// <param name="EventId">Event id supplied by the caller.</param>
/// <param name="Message">Formatted message text.</param>
/// <param name="Exception">Exception attached to the message, if any.</param>
public sealed record CapturedLogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

/// <summary>
/// Test logger that records every message it receives so tests can assert on level, event id and text.
/// </summary>
/// <typeparam name="T">Category type.</typeparam>
public sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly object _gate = new();
    private readonly List<CapturedLogEntry> _entries = [];

    /// <summary>
    /// Snapshot of all messages recorded so far, in order.
    /// </summary>
    public IReadOnlyList<CapturedLogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        if (!IsEnabled(logLevel))
            return;

        var entry = new CapturedLogEntry(logLevel, eventId, formatter(state, exception), exception);
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}
