using System;
using System.Diagnostics;
using System.Threading;

using DevReload.Hud;

using Xunit;

namespace DevReload.Oarx.Tests
{
    public class OperationActivityTests
    {
        [Fact]
        public void TryBegin_prevents_overlapping_operations_on_same_group_and_releases_on_complete()
        {
            var tracker = new OperationTracker();

            Assert.True(tracker.TryBegin("NdhPipeline", "Reload", "Building...", out var first));
            Assert.True(tracker.IsBusy("ndhpipeline")); // case-insensitive
            Assert.False(tracker.TryBegin("NDHPIPELINE", "Reload", "Building...", out _));
            Assert.True(tracker.TryBegin("OtherGroup", "Build", "Building...", out var other));

            first.Complete(true, "reloaded in 5.2s", @"C:\logs\build.log");
            Assert.False(tracker.IsBusy("NdhPipeline"));

            var snap = tracker.Get("NdhPipeline");
            Assert.NotNull(snap);
            Assert.False(snap!.IsBusy);
            Assert.True(snap.LastSuccess);
            Assert.Equal("reloaded in 5.2s", snap.LastSummary);
            Assert.Equal(@"C:\logs\build.log", snap.LastLogPath);

            // Can start again after completion.
            Assert.True(tracker.TryBegin("NdhPipeline", "Build", "Resolving...", out var second));
            second.Dispose();
            Assert.False(tracker.IsBusy("NdhPipeline"));
            Assert.False(tracker.Get("NdhPipeline")!.LastSuccess);

            other.Complete(true, "done");
        }

        [Fact]
        public void Recent_lines_strip_msbuild_project_tags_and_cap_buffer_size()
        {
            var tracker = new OperationTracker();
            Assert.True(tracker.TryBegin("G", "Reload", "Building...", out var op));

            for (int i = 1; i <= 12; i++)
                op.AddLine($"  File{i}.cpp [H:\\repo\\src\\Dbx\\Dbx.vcxproj]");

            var snap = tracker.Get("G")!;
            Assert.Equal(8, snap.RecentLines.Count);
            Assert.Equal("File5.cpp", snap.RecentLines[0]);
            Assert.Equal("File12.cpp", snap.RecentLines[7]);

            op.Complete(true, "ok");
        }

        [Fact]
        public void FormatToolTip_renders_live_phase_and_recent_lines_while_busy()
        {
            var started = new DateTimeOffset(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);
            var snap = new OperationSnapshot(
                Name: "NdhPipeline",
                IsBusy: true,
                Operation: "Reload",
                Phase: "Building...",
                StartedUtc: started,
                RecentLines: new[] { "Pipe.cpp", "Generating code..." },
                LastSuccess: null,
                LastSummary: null,
                LastLogPath: null);

            string tip = snap.FormatToolTip(started.AddSeconds(74), "Unloaded");
            Assert.Contains("Reload: Building... (1m 14s)", tip);
            Assert.Contains("  Pipe.cpp", tip);
            Assert.Contains("  Generating code...", tip);
        }

        [Fact]
        public void FormatToolTip_renders_last_summary_and_log_path_when_idle()
        {
            var started = new DateTimeOffset(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);
            var snap = new OperationSnapshot(
                Name: "NdhPipeline",
                IsBusy: false,
                Operation: "Reload",
                Phase: "",
                StartedUtc: started,
                RecentLines: Array.Empty<string>(),
                LastSuccess: true,
                LastSummary: "reloaded in 18.4s (build 14.1s)",
                LastLogPath: @"C:\Users\u\AppData\Local\DevReload\logs\build.log");

            string tip = snap.FormatToolTip(started.AddSeconds(100), "Loaded");
            Assert.StartsWith("Loaded", tip);
            Assert.Contains("reloaded in 18.4s (build 14.1s)", tip);
            Assert.Contains(@"Log: C:\Users\u\AppData\Local\DevReload\logs\build.log", tip);
        }

        [Fact]
        public void FormatDuration_formats_sub_ten_seconds_and_minutes()
        {
            Assert.Equal("3.5s", OperationSnapshot.FormatDuration(TimeSpan.FromSeconds(3.5)));
            Assert.Equal("42s", OperationSnapshot.FormatDuration(TimeSpan.FromSeconds(42.7)));
            Assert.Equal("2m 05s", OperationSnapshot.FormatDuration(TimeSpan.FromSeconds(125)));
        }

        [Fact]
        public void PhaseTimer_formats_headline_with_notable_phases()
        {
            var timer = new PhaseTimer();
            var sw = timer.StartPhase();
            Thread.Sleep(120);
            timer.Record("build", sw);

            string formatted = timer.Format("reloaded");
            Assert.StartsWith("reloaded in ", formatted);
            Assert.Contains("build ", formatted);
        }
    }
}
