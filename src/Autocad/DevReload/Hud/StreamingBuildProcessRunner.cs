using System;
using System.Diagnostics;
using System.Threading;

using DevReload.Core;

namespace DevReload.Hud
{
    /// <summary>
    /// Runs an MSBuild / dotnet child process completely off the CAD main thread,
    /// streaming lines to the build log and feeding live progress into an
    /// <see cref="OperationTracker.OperationHandle"/> without touching CAD's
    /// message loop or viewports.
    /// </summary>
    internal sealed class StreamingBuildProcessRunner : IBuildProcessRunner
    {
        private readonly Action<string>? _onDisplayLine;
        private readonly CancellationToken _ct;

        public StreamingBuildProcessRunner(
            Action<string>? onDisplayLine = null,
            CancellationToken ct = default)
        {
            _onDisplayLine = onDisplayLine;
            _ct = ct;
        }

        public int Run(ProcessStartInfo startInfo, Action<string> onLine)
        {
            _ct.ThrowIfCancellationRequested();

            // Once MSBuild begins printing its -clp:PerformanceSummary tables at
            // the very end, keep recording them verbatim into the build log file
            // (onLine) while omitting them from the compact hover tooltip.
            bool inPerfSummary = false;

            using var proc = new Process { StartInfo = startInfo };

            void HandleLine(string? data)
            {
                if (data == null) return;
                onLine(data);
                if (_onDisplayLine == null) return;

                string trimmed = data.Trim();
                if (trimmed.StartsWith("Project Performance Summary:", StringComparison.Ordinal) ||
                    trimmed.StartsWith("Target Performance Summary:", StringComparison.Ordinal) ||
                    trimmed.StartsWith("Task Performance Summary:", StringComparison.Ordinal))
                {
                    inPerfSummary = true;
                    return;
                }
                if (inPerfSummary) return;

                if (trimmed.Length > 0)
                    _onDisplayLine(data);
            }

            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var reg = _ct.CanBeCanceled
                ? _ct.Register(() =>
                {
                    try
                    {
                        if (!proc.HasExited)
                            proc.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Process already exited.
                    }
                })
                : default;

            proc.WaitForExit();
            _ct.ThrowIfCancellationRequested();
            return proc.ExitCode;
        }
    }
}
