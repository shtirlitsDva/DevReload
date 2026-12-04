using System;
using System.Threading;
using System.Threading.Tasks;

#if BRICSCAD
using Bricscad.ApplicationServices;
#else
using Autodesk.AutoCAD.ApplicationServices;
#endif

using DevReload.Diagnostics;
using DevReload.Rpc;

namespace DevReload
{
    /// <summary>
    /// Session-wide gateway to CAD's main thread and shutdown cancellation for
    /// off-thread build flows.
    /// </summary>
    /// <remarks>
    /// Off-thread builds run MSBuild in the thread pool so CAD stays interactive,
    /// then marshal only the short host-affine steps (closing drawings, unloading,
    /// loading, reopening) onto the main thread in Application Context through
    /// <see cref="AcadMainThreadDispatcher.InvokeWhenIdleAsync{T}"/>.
    /// </remarks>
    internal static class CadMainThread
    {
        private static AcadMainThreadDispatcher? _dispatcher;
        private static CancellationTokenSource _shutdown = new();

        public static CancellationToken ShutdownToken => _shutdown.Token;

        public static void Initialize(AcadMainThreadDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            if (_shutdown.IsCancellationRequested)
                _shutdown = new CancellationTokenSource();
        }

        public static void Shutdown()
        {
            try { _shutdown.Cancel(); }
            catch (Exception ex) { DevReloadDiagnostics.Report("CadMainThread.Shutdown", ex); }
            _dispatcher = null;
        }

        /// <summary>
        /// Run <paramref name="work"/> on CAD's main thread once CAD is in
        /// Application Context and not blocked by a modal dialog.
        /// </summary>
        public static Task<T> RunWhenIdleAsync<T>(Func<T> work, CancellationToken ct = default)
        {
            var disp = _dispatcher;
            if (disp == null)
                return Task.FromResult(work());

            if (ct.CanBeCanceled)
            {
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
                return AwaitAndDispose(disp.InvokeWhenIdleAsync(work, linked.Token), linked);
            }

            return disp.InvokeWhenIdleAsync(work, _shutdown.Token);
        }

        public static Task RunWhenIdleAsync(Action work, CancellationToken ct = default)
            => RunWhenIdleAsync<object?>(() => { work(); return null; }, ct);

        /// <summary>
        /// Create a linked cancellation token that cancels when either the caller
        /// cancels or CAD terminates.
        /// </summary>
        public static CancellationTokenSource LinkShutdown(CancellationToken ct)
            => ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);

        /// <summary>
        /// Best-effort write to the active drawing's command line from any thread.
        /// Never throws and never blocks the caller.
        /// </summary>
        public static void PostEditorMessage(string message)
        {
            var disp = _dispatcher;
            if (disp == null || _shutdown.IsCancellationRequested) return;
            _ = disp.InvokeWhenIdleAsync(() =>
            {
                try
                {
                    Application.DocumentManager.MdiActiveDocument?.Editor?.WriteMessage(message);
                }
                catch
                {
                    // Best-effort status line.
                }
            }, _shutdown.Token);
        }

        private static async Task<T> AwaitAndDispose<T>(Task<T> task, CancellationTokenSource cts)
        {
            try { return await task.ConfigureAwait(false); }
            finally { cts.Dispose(); }
        }
    }
}
