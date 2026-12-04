using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

#if BRICSCAD
using Bricscad.ApplicationServices;
#else
using Autodesk.AutoCAD.ApplicationServices;
#endif

using DevReload.Diagnostics;
using DevReload.Oarx;

namespace DevReload.Views
{
    /// <summary>
    /// Non-blocking, non-focus-stealing notification toast owned by CAD's main
    /// window. Alerts the user when an off-thread OARX build finishes so they
    /// can save their drawing and click "Apply &amp; Load" (even if the DevReload
    /// panel is auto-hidden or collapsed).
    /// </summary>
    public partial class BuildToastWindow : Window
    {
        private static readonly Dictionary<string, BuildToastWindow> _open =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly string _groupName;
        private DispatcherTimer? _autoClose;

        private BuildToastWindow(string groupName, bool success, string message)
        {
            InitializeComponent();
            _groupName = groupName;

            if (success)
            {
                AccentStripe.Background = (Brush)FindResource("SuccessBrush");
                TitleText.Text = $"{groupName} — Ready to load";
                BodyText.Text = $"{message}\nSave your drawing, then click Apply & Load.";
                ActionRow.Visibility = Visibility.Visible;
            }
            else
            {
                AccentStripe.Background = (Brush)FindResource("DangerBrush");
                TitleText.Text = $"{groupName} — Build failed";
                BodyText.Text = $"{message}\nCurrent modules remain loaded.";
                ActionRow.Visibility = Visibility.Collapsed;

                _autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
                _autoClose.Tick += (_, _) => CloseSafe();
                _autoClose.Start();
            }

            Loaded += (_, _) => PositionInHostCorner();
            Closed += (_, _) =>
            {
                _autoClose?.Stop();
                _autoClose = null;
                if (_open.TryGetValue(_groupName, out var cur) && ReferenceEquals(cur, this))
                    _open.Remove(_groupName);
            };
        }

        /// <summary>Show (or replace) a toast for <paramref name="groupName"/> on the UI thread.</summary>
        public static void ShowForOarx(string groupName, bool success, string message)
        {
            try
            {
                IntPtr hostHwnd = GetHostMainWindowHandle();
                if (hostHwnd == IntPtr.Zero) return; // headless / no main window

                if (_open.TryGetValue(groupName, out var existing))
                    existing.CloseSafe();

                var toast = new BuildToastWindow(groupName, success, message);
                new WindowInteropHelper(toast).Owner = hostHwnd;
                _open[groupName] = toast;
                toast.Show();
            }
            catch (Exception ex)
            {
                DevReloadDiagnostics.Report($"BuildToastWindow.ShowForOarx({groupName})", ex);
            }
        }

        public static void DismissFor(string groupName)
        {
            if (_open.TryGetValue(groupName, out var existing))
                existing.CloseSafe();
        }

        private async void Apply_Click(object sender, RoutedEventArgs e)
        {
            ApplyBtn.IsEnabled = false;
            ApplyBtn.Content = "Loading...";
            try
            {
                var res = await OarxManager.ApplyReadyBuildAsync(_groupName);
                if (res.Success)
                {
                    CloseSafe();
                }
                else
                {
                    // E.g. unsaved drawing refusal — keep toast open so the user
                    // can save (Ctrl+S) and click Apply & Load again without rebuilding.
                    AccentStripe.Background = (Brush)FindResource("DangerBrush");
                    BodyText.Text = res.Message;
                    ApplyBtn.Content = "Retry Apply & Load";
                    ApplyBtn.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                DevReloadDiagnostics.Report($"BuildToastWindow.Apply({ _groupName })", ex);
                BodyText.Text = ex.Message;
                ApplyBtn.Content = "Retry Apply & Load";
                ApplyBtn.IsEnabled = true;
            }
        }

        private void Dismiss_Click(object sender, RoutedEventArgs e) => CloseSafe();

        private void CloseSafe()
        {
            try { Close(); } catch { /* already closed */ }
        }

        private void PositionInHostCorner()
        {
            try
            {
                IntPtr hostHwnd = GetHostMainWindowHandle();
                if (hostHwnd == IntPtr.Zero || !GetWindowRect(hostHwnd, out RECT r))
                    return;

                var src = PresentationSource.FromVisual(this);
                double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

                double rightDip = r.Right / dpiX;
                double bottomDip = r.Bottom / dpiY;

                // Stack multiple toasts upward cleanly if more than one group finishes.
                int index = 0;
                foreach (var kv in _open)
                {
                    if (ReferenceEquals(kv.Value, this)) break;
                    index++;
                }

                Left = Math.Max(0, rightDip - ActualWidth - 24);
                Top = Math.Max(0, bottomDip - ActualHeight - 44 - (index * (ActualHeight + 8)));
            }
            catch
            {
                // Fall back to default window position.
            }
        }

        private static IntPtr GetHostMainWindowHandle()
        {
            try
            {
#if BRICSCAD
                return Bricscad.ApplicationServices.Application.MainWindow?.Handle ?? IntPtr.Zero;
#else
                return Autodesk.AutoCAD.ApplicationServices.Application.MainWindow?.Handle ?? IntPtr.Zero;
#endif
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    }
}
