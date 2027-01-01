using Avalonia.Controls;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class DashboardWindow
    {
        private bool _closing;
        private WindowState _trayRestoreState = WindowState.Normal;
        private bool _trayTransitionQueued;
        internal bool IsHiddenInTray { get; private set; }

        internal void InitializeTrayBehavior()
        {
            Closing += async (_, args) =>
            {
                if (_host.IsClosing || TryCloseToTray(args)) return;
                args.Cancel = true;
                if (_closing) return;
                _closing = true;
                IsEnabled = false;
                try
                {
                    await _host.ShutdownAsync();
                }
                finally
                {
                    if (!_host.IsClosing)
                    {
                        _closing = false;
                        IsEnabled = true;
                    }
                }
            };
            PropertyChanged += (_, change) =>
            {
                if (change.Property != WindowStateProperty) return;
                if (WindowState != WindowState.Minimized)
                {
                    if (!IsHiddenInTray) _trayRestoreState = WindowState;
                    return;
                }

                if (_host.Settings.MinimizeToTray && !_host.IsClosing && !_closing && !IsHiddenInTray)
                    QueueHideToTray(true);
            };
        }

        private bool TryCloseToTray(WindowClosingEventArgs args)
        {
            if (args.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown ||
                !_host.Settings.CloseToTray || !_host.CanHideMainWindowToTray) return false;
            args.Cancel = true;
            QueueHideToTray(false);
            return true;
        }

        private void QueueHideToTray(bool minimizedOnly)
        {
            if (_trayTransitionQueued) return;
            _trayTransitionQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _trayTransitionQueued = false;
                if (_host.IsClosing || _closing || !IsVisible ||
                    (minimizedOnly && WindowState != WindowState.Minimized)) return;
                _host.HideToTray();
            });
        }

        internal void HideForTray()
        {
            if (IsHiddenInTray) return;
            if (WindowState != WindowState.Minimized) _trayRestoreState = WindowState;
            IsHiddenInTray = true;
            try
            {
                ShowInTaskbar = false;
                Hide();
            }
            catch
            {
                IsHiddenInTray = false;
                ShowInTaskbar = true;
                throw;
            }
        }

        internal void RestoreFromTray()
        {
            if (!IsHiddenInTray) return;
            IsHiddenInTray = false;
            ShowInTaskbar = true;
            WindowState = _trayRestoreState;
        }
    }
}
