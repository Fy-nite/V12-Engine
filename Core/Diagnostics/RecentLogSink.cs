using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Serilog.Core;
using Serilog.Events;

namespace V12.Core.Diagnostics
{
    /// <summary>One retained log event, stamped with the simulation tick at the
    /// time it was written so it can be merged into an input/command timeline.</summary>
    public sealed record RecentLogEntry(
        DateTimeOffset Time,
        LogEventLevel Level,
        string Message,
        string? Exception,
        long Tick,
        string? Source);

    /// <summary>
    /// Bounded in-memory Serilog sink. The probe uses it for the logs panel and
    /// the bug-report bundle; it is deliberately small and allocation-light so
    /// a normal game pays only the queue write.
    /// </summary>
    public sealed class RecentLogSink : ILogEventSink
    {
        public const int Capacity = 2000;

        public static RecentLogSink Instance { get; } = new();

        private readonly ConcurrentQueue<RecentLogEntry> _entries = new();

        private RecentLogSink() { }

        public void Emit(LogEvent logEvent)
        {
            if (logEvent is null) return;

            string? source = null;
            if (logEvent.Properties.TryGetValue("SourceContext", out var sourceValue)
                && sourceValue is ScalarValue { Value: string text })
            {
                source = text;
            }

            _entries.Enqueue(new RecentLogEntry(
                logEvent.Timestamp,
                logEvent.Level,
                logEvent.RenderMessage(),
                logEvent.Exception?.ToString(),
                GameRoot.Instance?.SimulationTick ?? 0,
                source));

            while (_entries.Count > Capacity && _entries.TryDequeue(out _)) { }
        }

        public IReadOnlyList<RecentLogEntry> Recent(int take = 200, LogEventLevel minimum = LogEventLevel.Debug)
        {
            int limit = Math.Clamp(take, 1, Capacity);
            return _entries
                .Where(entry => entry.Level >= minimum)
                .TakeLast(limit)
                .ToArray();
        }

        public IReadOnlyList<RecentLogEntry> Since(long tick, int take = 500, LogEventLevel minimum = LogEventLevel.Debug)
        {
            int limit = Math.Clamp(take, 1, Capacity);
            return _entries
                .Where(entry => entry.Tick >= tick && entry.Level >= minimum)
                .TakeLast(limit)
                .ToArray();
        }

        public void Clear()
        {
            while (_entries.TryDequeue(out _)) { }
        }
    }
}
