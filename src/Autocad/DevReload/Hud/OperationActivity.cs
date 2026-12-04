using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DevReload.Hud
{
    /// <summary>
    /// Immutable point-in-time snapshot of a plugin or OARX group's background
    /// activity, projected onto the palette card's non-blocking spinner and hover
    /// tooltip.
    /// </summary>
    internal sealed record OperationSnapshot(
        string Name,
        bool IsBusy,
        string Operation,
        string Phase,
        DateTimeOffset StartedUtc,
        IReadOnlyList<string> RecentLines,
        bool? LastSuccess,
        string? LastSummary,
        string? LastLogPath)
    {
        public string FormatPhaseDisplay(DateTimeOffset now)
        {
            if (!IsBusy) return "";
            var elapsed = now - StartedUtc;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return $"{Phase} ({FormatDuration(elapsed)})";
        }

        public string FormatToolTip(DateTimeOffset now, string idleLabel)
        {
            var sb = new StringBuilder();
            if (IsBusy)
            {
                var elapsed = now - StartedUtc;
                if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
                sb.Append($"{Operation}: {Phase} ({FormatDuration(elapsed)})");
                if (RecentLines.Count > 0)
                {
                    sb.AppendLine();
                    foreach (var line in RecentLines)
                        sb.AppendLine("  " + line);
                }
                return sb.ToString().TrimEnd();
            }

            sb.Append(idleLabel);
            if (!string.IsNullOrWhiteSpace(LastSummary))
            {
                sb.AppendLine();
                sb.Append(LastSummary);
            }
            if (!string.IsNullOrWhiteSpace(LastLogPath))
            {
                sb.AppendLine();
                sb.Append($"Log: {LastLogPath}");
            }
            return sb.ToString().TrimEnd();
        }

        public static string FormatDuration(TimeSpan elapsed)
        {
            double secs = Math.Max(0, elapsed.TotalSeconds);
            if (secs < 60)
                return secs < 10
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", secs)
                    : string.Format(CultureInfo.InvariantCulture, "{0:0}s", Math.Floor(secs));

            int totalSec = (int)Math.Floor(secs);
            int mins = totalSec / 60;
            int remSec = totalSec % 60;
            return $"{mins}m {remSec:00}s";
        }
    }

    /// <summary>
    /// Thread-safe registry of live/recent background operations, one slot per
    /// plugin or OARX group name. Prevents overlapping builds on the same card
    /// and throttles line-stream notifications so WPF stays smooth even during
    /// noisy parallel C++ compiles.
    /// </summary>
    internal sealed class OperationTracker
    {
        private const int MaxRecentLines = 8;
        private const long LineNotifyIntervalMs = 150;

        internal sealed class Entry
        {
            public readonly object Gate = new();
            public bool IsBusy;
            public string Operation = "";
            public string Phase = "";
            public DateTimeOffset StartedUtc;
            public readonly Queue<string> Lines = new();
            public bool? LastSuccess;
            public string? LastSummary;
            public string? LastLogPath;
            public long LastLineNotifyTick;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries =
            new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? Changed;

        public bool IsBusy(string name)
        {
            if (!_entries.TryGetValue(name, out var entry)) return false;
            lock (entry.Gate) return entry.IsBusy;
        }

        public bool TryBegin(
            string name, string operation, string initialPhase, out OperationHandle handle)
        {
            var entry = _entries.GetOrAdd(name, _ => new Entry());
            lock (entry.Gate)
            {
                if (entry.IsBusy)
                {
                    handle = default!;
                    return false;
                }
                entry.IsBusy = true;
                entry.Operation = operation;
                entry.Phase = initialPhase;
                entry.StartedUtc = DateTimeOffset.UtcNow;
                entry.Lines.Clear();
                entry.LastLineNotifyTick = 0;
            }
            handle = new OperationHandle(this, name, entry);
            Changed?.Invoke(name);
            return true;
        }

        public OperationSnapshot? Get(string name)
        {
            if (!_entries.TryGetValue(name, out var entry)) return null;
            lock (entry.Gate)
            {
                return new OperationSnapshot(
                    Name: name,
                    IsBusy: entry.IsBusy,
                    Operation: entry.Operation,
                    Phase: entry.Phase,
                    StartedUtc: entry.StartedUtc,
                    RecentLines: entry.Lines.ToArray(),
                    LastSuccess: entry.LastSuccess,
                    LastSummary: entry.LastSummary,
                    LastLogPath: entry.LastLogPath);
            }
        }

        public void Notify(string name) => Changed?.Invoke(name);

        internal sealed class OperationHandle : IDisposable
        {
            private readonly OperationTracker _owner;
            private readonly string _name;
            private readonly Entry _entry;
            private bool _completed;

            internal OperationHandle(OperationTracker owner, string name, Entry entry)
            {
                _owner = owner;
                _name = name;
                _entry = entry;
            }

            public void SetPhase(string phase)
            {
                lock (_entry.Gate)
                {
                    if (_completed) return;
                    _entry.Phase = phase;
                }
                _owner.Notify(_name);
            }

            public void AddLine(string text)
            {
                string trimmed = TidyBuildLine(text);
                if (trimmed.Length == 0) return;

                bool notify = false;
                long now = Environment.TickCount64;
                lock (_entry.Gate)
                {
                    if (_completed) return;
                    while (_entry.Lines.Count >= MaxRecentLines)
                        _entry.Lines.Dequeue();
                    _entry.Lines.Enqueue(trimmed);
                    if (now - _entry.LastLineNotifyTick >= LineNotifyIntervalMs)
                    {
                        _entry.LastLineNotifyTick = now;
                        notify = true;
                    }
                }
                if (notify) _owner.Notify(_name);
            }

            public void Complete(bool success, string summary, string? logPath = null)
            {
                lock (_entry.Gate)
                {
                    if (_completed) return;
                    _completed = true;
                    _entry.IsBusy = false;
                    _entry.Phase = "";
                    _entry.LastSuccess = success;
                    _entry.LastSummary = summary;
                    if (logPath != null) _entry.LastLogPath = logPath;
                }
                _owner.Notify(_name);
            }

            public void Dispose()
            {
                if (!_completed)
                    Complete(false, "interrupted");
            }
        }

        /// <summary>Strip MSBuild's trailing "[&lt;full path&gt;]" tag so compiler lines
        /// stay legible inside compact tooltips and HUD overlays.</summary>
        public static string TidyBuildLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return "";
            string s = line.TrimEnd();
            if (s.EndsWith("]", StringComparison.Ordinal))
            {
                int tag = s.LastIndexOf(" [", StringComparison.Ordinal);
                if (tag > 0) s = s.Substring(0, tag);
            }
            return s.Trim();
        }
    }

    /// <summary>
    /// Collects wall times for reload phases (<c>preflight</c>, <c>unload</c>,
    /// <c>build</c>, <c>load</c>, <c>reopen</c>) and formats a concise summary
    /// like <c>reloaded in 18.4s (build 14.1s, load 2.1s)</c>.
    /// </summary>
    internal sealed class PhaseTimer
    {
        private readonly Stopwatch _total = Stopwatch.StartNew();
        private readonly List<(string Name, double Seconds)> _phases = new();

        public Stopwatch StartPhase() => Stopwatch.StartNew();

        public void Record(string name, Stopwatch sw)
        {
            sw.Stop();
            _phases.Add((name, sw.Elapsed.TotalSeconds));
        }

        public double TotalSeconds => _total.Elapsed.TotalSeconds;

        public string Format(string headline)
        {
            double total = _total.Elapsed.TotalSeconds;
            var notable = _phases
                .Where(p => p.Seconds >= 0.1)
                .Select(p => string.Format(
                    CultureInfo.InvariantCulture, "{0} {1:0.0}s", p.Name, p.Seconds))
                .ToList();

            string totalStr = string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", total);
            return notable.Count > 0
                ? $"{headline} in {totalStr} ({string.Join(", ", notable)})"
                : $"{headline} in {totalStr}";
        }
    }
}
