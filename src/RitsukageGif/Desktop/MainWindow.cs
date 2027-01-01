using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    public sealed partial class MainWindow : Window
    {
        private readonly Button _cancel = new()
            { [!ContentProperty] = LiveText.Resource("CancelProcessing"), IsVisible = false };

        private readonly Control[] _commonControls;

        private readonly ComboBox _format = new()
        {
            ItemsSource = new[] { "GIF", "WebP", "APNG" }, Width = 80, MinHeight = 0, Height = 24,
            Padding = new(4, 0), FontSize = 12,
        };

        private readonly CompactNumberInput _fps = new();

        private readonly HdrPreviewHost _hdrPreview = new()
            { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

        private readonly ApplicationHost _host;
        private readonly Image _image = new() { Stretch = Stretch.Uniform, MaxHeight = 130 };
        private readonly AnimationPreview _preview;
        private readonly Grid _previewSurface = new();

        private readonly Button _record = new()
            { [!ContentProperty] = LiveText.Resource("StartRecording"), IsEnabled = false };

        private readonly TextBlock _regionText = new()
            { [!TextBlock.TextProperty] = LiveText.Resource("SelectAreaHint"), TextWrapping = TextWrapping.Wrap };

        private readonly CompactNumberInput _scale = new();

        private readonly Button _select = new() { [!ContentProperty] = LiveText.Resource("SelectArea") };
        private readonly Button _selectMenu = new() { Name = "SelectRecordingSource" };
        private readonly TextBlock _size = new() { TextWrapping = TextWrapping.Wrap };

        private readonly TextBlock _status = new()
            { [!TextBlock.TextProperty] = LiveText.Resource("Ready"), TextWrapping = TextWrapping.Wrap };

        private OutputFormat? _displayFormat;
        private int _displayFps, _displayScale;
        private string? _displayPath;
        private string? _previewPath;

        internal MainWindow(ApplicationHost host)
        {
            _host = host;
            Classes.Add("main-window");
            _commonControls = [_select, _fps, _scale, _format];
            Bind(TitleProperty, LiveText.Resource("DashboardQuickRecorder"));
            Width = 287;
            Height = 420;
            CanResize = false;
            MinWidth = 271;
            MinHeight = 390;
            FontSize = 12;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _preview = new(_image, _hdrPreview, _host.SetStatus);
            _previewSurface.Children.Add(_image);
            _previewSurface.Children.Add(_hdrPreview);
            BuildOriginalLayout();
            InitializeActionPresentation();
            RefreshPresets();
            RefreshFromHost();
            _host.Changed += RefreshFromHost;
            UiText.LanguageChanged += RefreshFromHost;
            _select.Click += async (_, _) => await _host.SelectSourceAsync(_host.SelectedCaptureSource);
            _record.Click += async (_, _) => await RunMainActionAsync(_host.ToggleRecordingAsync);
            _cancel.Click += (_, _) => _host.CancelRecording();
            ConfigurePreviewActions();
            Closing += (_, _) =>
            {
                if (!_host.IsClosing) SaveBeforeClose();
            };
            PropertyChanged += async (_, change) =>
            {
                if (change.Property != WindowStateProperty || _host.IsClosing) return;
                if (WindowState == WindowState.Minimized) PausePreview();
                else if (!_host.IsBusy) await ResumePreviewAsync();
            };
            Closed += (_, _) =>
            {
                _host.Changed -= RefreshFromHost;
                UiText.LanguageChanged -= RefreshFromHost;
                _preview.Dispose();
            };
        }

        private AppSettings Settings => _host.Settings;
        private string? SelectedOutput => _host.SelectedAnimationOutput;

        internal void SaveBeforeClose()
        {
            try
            {
                SaveCommon();
            }
            catch (Exception ex)
            {
                Trace.TraceError("Saving quick recorder settings failed: {0}", ex);
            }
        }

        private void RefreshFromHost()
        {
            var settings = _host.EffectiveSettings;
            if (_displayFps != settings.Fps) _fps.Value = _displayFps = settings.Fps;
            if (_displayScale != settings.Divisor) _scale.Value = _displayScale = settings.Divisor;
            if (_displayFormat != settings.Format)
            {
                _displayFormat = settings.Format;
                _format.SelectedIndex = (int)settings.Format;
            }

            _status.Text = _host.Status;
            RefreshOutputs();
            RefreshStreamStatus();
            RefreshActionPresentation();
            _record.Classes.Set("recording", _host.IsQuickRecording);
            _record.IsEnabled = _host.CanToggleRecording;
            _cancel.IsVisible = _host is { IsQuickRecordingOperation: true, IsQuickRecording: false };
            foreach (var control in _commonControls)
                control.IsEnabled = _host is
                    { CanEditRecordingSettings: true, IsSelecting: false, IsConfiguring: false };
            _regionText.Text = _host.Region is { } region
                ? UiText.Format("RegionInfo", region.X, region.Y, region.Width, region.Height)
                : UiText.Get("SelectAreaHint");
            var regionDescription = _regionText.Text;
            if (_host.Region is { } selectedRegion)
                _regionText.Text =
                    $"{selectedRegion.X}, {selectedRegion.Y} · {selectedRegion.Width} × {selectedRegion.Height}";
            ToolTip.SetTip(_regionText, regionDescription);
            SetActionTip(_select, regionDescription, Settings.GetActionShortcut(GlobalActionKind.SelectRegion));
            _frames.Text = _host.LatestProgress is { } progress ? $"{progress.Encoded} / {progress.Captured}" : "—";
            _captureRate.Text = _host.LatestProgress is { } captureProgress
                ? UiText.Format("CaptureRateValue", captureProgress.CapturedFps)
                : "—";
            ToolTip.SetTip(_frames, _host.LatestProgress is { } details ? RecordingProgressText.Format(details) : null);
            if (_displayPath == SelectedOutput) return;
            _displayPath = SelectedOutput;
            if (SelectedOutput is null)
            {
                _size.Text = "—";
                _size.Foreground = Brushes.Black;
                _size.FontWeight = FontWeight.Normal;
                return;
            }

            try
            {
                var bytes = new FileInfo(SelectedOutput).Length;
                _size.Text = bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):F2} MB" : $"{bytes / 1024.0:F1} KB";
                _size.Foreground = bytes > 6 * 1024 * 1024 ? Brushes.DarkRed :
                    bytes > 3 * 1024 * 1024 ? Brushes.Red : Brushes.Black;
                _size.FontWeight = bytes > 6 * 1024 * 1024 ? FontWeight.Bold : FontWeight.Normal;
            }
            catch (IOException)
            {
                _size.Text = "—";
                _size.Foreground = Brushes.Black;
                _size.FontWeight = FontWeight.Normal;
            }
            catch (UnauthorizedAccessException)
            {
                _size.Text = "—";
                _size.Foreground = Brushes.Black;
                _size.FontWeight = FontWeight.Normal;
            }
        }

        public async Task LoadPreviewAsync(string path)
        {
            SelectOutput(path);
            if (WindowState == WindowState.Minimized) return;
            _previewPath = path;
            try
            {
                await _preview.LoadAsync(path);
                if (SelectedOutput == path && _image.Source is { } image)
                    ToolTip.SetTip(_image,
                        UiText.Format("PreviewHint", (int)image.Size.Width, (int)image.Size.Height, path));
            }
            catch (Exception ex)
            {
                _host.SetStatus(UiText.Get("PreviewFailed") + ex.Message);
            }
        }

        public async Task ResumePreviewAsync()
        {
            if (WindowState == WindowState.Minimized) return;
            if (SelectedOutput is { } path && _previewPath != path)
            {
                await LoadPreviewAsync(path);
                return;
            }

            try
            {
                await _preview.ResumeAsync();
            }
            catch (Exception ex)
            {
                _host.SetStatus(UiText.Get("PreviewFailed") + ex.Message);
            }
        }

        public void PausePreview()
        {
            _preview.Pause();
        }
    }
}
