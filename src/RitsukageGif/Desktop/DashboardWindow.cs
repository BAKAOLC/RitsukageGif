using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class DashboardWindow : Window
    {
        private readonly Grid _body = new() { ColumnDefinitions = new("136,*") };
        private readonly Grid _capture = new() { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 10 };
        private readonly TextBlock _delayLabel = new();
        private readonly ApplicationHost _host;
        private readonly Ellipse _indicator = new() { Width = 7, Height = 7, Margin = new(0, 0, 8, 0) };
        private readonly List<(Button Button, TextBlock Label)> _navigation = [];
        private readonly TextBlock _shortcutLabel = new() { Foreground = AppTheme.Muted, FontSize = 12 };

        private readonly TextBlock _status = new()
        {
            Foreground = AppTheme.Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private readonly TextBlock _toolsHeading = Caption("DashboardTools");
        private readonly ContentControl _version = new() { VerticalAlignment = VerticalAlignment.Center };
        private bool _compact;
        private int _delay;
        private UpdateRelease? _displayedUpdate;

        internal DashboardWindow(ApplicationHost host)
        {
            _host = host;
            Bind(TitleProperty, LiveText.Resource("DashboardTitle"));
            Width = 648;
            Height = 430;
            MinWidth = 552;
            MinHeight = 360;
            FontSize = 13;
            Background = AppTheme.Surface;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _body.Children.Add(Sidebar());
            Place(_body, Workspace(), 0, 1);
            Content = _body;
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, HandleDrag);
            AddHandler(DragDrop.DropEvent, HandleDrop);
            _host.Changed += RefreshDashboard;
            UiText.LanguageChanged += RefreshLanguage;
            SizeChanged += (_, args) => UpdateNavigation(args.NewSize.Width < 570);
            Opened += (_, _) => RefreshRecent(true);
            Closed += (_, _) =>
            {
                _host.Changed -= RefreshDashboard;
                UiText.LanguageChanged -= RefreshLanguage;
                DisposeRecent();
            };
            RefreshLanguage();
        }

        private static void Place(Grid grid, Control control, int row, int column = 0)
        {
            Grid.SetColumn(control, column);
            Grid.SetRow(control, row);
            grid.Children.Add(control);
        }

        private static TextBlock Caption(string key, double size = 13)
        {
            return new()
            {
                [!TextBlock.TextProperty] = LiveText.Resource(key), FontSize = size,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            };
        }

        private static Button Flat(Control content, string key)
        {
            var button = new Button
            {
                Content = content, Classes = { "navigation" }, Padding = new(6, 0), MinWidth = 0,
                Height = 30, CornerRadius = new(5), HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            button.Bind(AutomationProperties.NameProperty, LiveText.Resource(key));
            return button;
        }

        private static StackPanel Row(Control icon, Control label)
        {
            return new()
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Children = { icon, label },
            };
        }

        private Button Nav(string name, string key, Func<Task> action)
        {
            var label = Caption(key);
            var button = Flat(Row(Glyph(name, 18, AppTheme.Ink), label), key);
            button.Height = 34;
            button.Padding = new(8, 0);
            button.Click += (_, _) => _ = RunAsync(action);
            _navigation.Add((button, label));
            return button;
        }

        private Border Sidebar()
        {
            var panel = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new(7, 0) };
            _toolsHeading.Foreground = AppTheme.Muted;
            _toolsHeading.Margin = new(10, 16, 0, 13);
            panel.Children.Add(_toolsHeading);
            var animation = Nav("Animation", "DashboardAnimation",
                () => _host.DashboardActionAsync(GlobalActionKind.OpenAnimationEditor));
            animation.ContextRequested += (_, args) =>
            {
                if (_host.SelectedAnimationOutput is not { } path) return;
                args.Handled = true;
                ShowPathMenu(animation, "DashboardEditAnimation", path,
                    () => _host.DashboardActionAsync(GlobalActionKind.OpenAnimationEditor, path: path));
            };
            var tools = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    Nav("Image", "DashboardImage", () => _host.DashboardActionAsync(GlobalActionKind.OpenImageEditor)),
                    animation,
                    Nav("Script", "DashboardScript",
                        () => _host.DashboardActionAsync(GlobalActionKind.OpenScriptEditor)),
                    new Border { Background = AppTheme.Outline, Height = 1, Margin = new(8, 3) },
                    Nav("Pins", "DashboardPins", () =>
                    {
                        _host.ShowDashboardPins();
                        return Task.CompletedTask;
                    }),
                    Nav("Ocr", "DashboardOcr",
                        () => _host.DashboardActionAsync(GlobalActionKind.ScreenshotAndRecognizeText)),
                    Nav("Translation", "DashboardTranslation", _host.ShowDashboardTranslationAsync),
                },
            };
            Place(panel, new ScrollViewer
            {
                Content = tools, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            }, 1);
            Place(panel, new StackPanel
            {
                Margin = new(0, 5, 0, 10), Spacing = 4,
                Children =
                {
                    Nav("Folder", "DashboardFile", PickFileAsync),
                    Nav("Settings", "DashboardSettings", _host.OpenSettingsAsync),
                },
            }, 2);
            return new()
            {
                Background = AppTheme.Workspace, BorderBrush = AppTheme.Outline,
                BorderThickness = new(0, 0, 1, 0), Child = panel,
            };
        }

        private void UpdateNavigation(bool compact)
        {
            _compact = compact;
            _toolsHeading.IsVisible = !compact && Bounds.Height is 0 or >= 376;
            var english = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
            _body.ColumnDefinitions[0].Width = new(compact ? 52 : english ? 156 : 136);
            foreach (var (button, label) in _navigation)
            {
                label.IsVisible = !compact;
                button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                ToolTip.SetTip(button, compact ? label.Text : null);
            }
        }

        private Grid Workspace()
        {
            var main = new Grid { RowDefinitions = new("49,82,44,*,35") };
            var top = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new(18, 0) };
            top.Children.Add(Caption("DashboardCapture", 17));
            var delay = Flat(Row(Glyph("Clock", 19, AppTheme.Ink), _delayLabel), "DashboardDelay");
            ((StackPanel)delay.Content!).Children.Add(Glyph("Down", 15, AppTheme.Ink));
            delay.Click += (_, _) => ShowDelay(delay);
            Place(top, delay, 0, 1);
            main.Children.Add(top);
            _capture.Margin = new(18, 0);
            var shot = CaptureButton("Screenshot", "DashboardScreenshot", Brushes.White);
            shot.CornerRadius = new(8, 0, 0, 8);
            shot.Classes.Add("primary");
            shot.Click += (_, _) => _ = RunAsync(() => _host.DashboardActionAsync(GlobalActionKind.Screenshot, _delay));
            var extra = new Button
            {
                Classes = { "primary" }, CornerRadius = new(0, 8, 8, 0), MinWidth = 0,
                Padding = new(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Content = Glyph("Down", 20, Brushes.White), Height = 82,
            };
            extra.Bind(ToolTip.TipProperty, LiveText.Resource("DashboardMoreCaptures"));
            extra.Bind(AutomationProperties.NameProperty, LiveText.Resource("DashboardMoreCaptures"));
            extra.Click += (_, _) => ShowCaptures(extra);
            var split = new Grid { ColumnDefinitions = new("*,30") };
            split.Children.Add(shot);
            Place(split, extra, 0, 1);
            Place(split, new Border
            {
                Width = 1, Height = 28, Background = Brushes.White, Opacity = 0.38,
                HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false,
            }, 0, 1);
            _capture.Children.Add(split);
            var quick = CaptureButton("Quick", "DashboardQuick", AppTheme.Accent);
            ToolTip.SetTip(quick, "GIF · WebP · APNG");
            quick.Click += (_, _) => _host.ShowQuickRecorder();
            Place(_capture, quick, 0, 1);
            var video = CaptureButton("Video", "DashboardVideo", AppTheme.Accent);
            video.Click += (_, _) => _ = RunAsync(_host.OpenVideoRecorderAsync);
            Place(_capture, video, 0, 2);
            Place(main, _capture, 1);
            var toolbar = new Grid { ColumnDefinitions = new("*,Auto,Auto"), Margin = new(18, 7, 12, 0) };
            toolbar.Children.Add(Caption("DashboardRecent", 15));
            var refresh = Flat(Glyph("Refresh", 18, AppTheme.Ink), "DashboardRefresh");
            refresh.Bind(ToolTip.TipProperty, LiveText.Resource("DashboardRefresh"));
            refresh.Click += (_, _) => RefreshRecent(true);
            Place(toolbar, refresh, 0, 1);
            var folder = Flat(Row(Glyph("Folder", 18, AppTheme.Ink), Caption("DashboardFolder")), "DashboardFolder");
            folder.Click += (_, _) => _ = RunAsync(() => OpenFolderAsync(_host.Settings.OutputDirectory));
            folder.ContextRequested += (_, args) =>
            {
                if (SelectedOutputDirectory() is not { } directory) return;
                args.Handled = true;
                ShowPathMenu(folder, "DashboardContainingFolder", directory, () => OpenFolderAsync(directory));
            };
            Place(toolbar, folder, 0, 2);
            Place(main, toolbar, 2);
            Place(main, new Border { Margin = new(12, 0, 12, 6), Child = RecentList() }, 3);
            var status = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto,Auto"), Margin = new(18, 0, 18, 0) };
            status.Children.Add(_indicator);
            Place(status, _status, 0, 1);
            var shortcuts = Flat(Row(Glyph("Keys", 17, AppTheme.Muted), _shortcutLabel), "DashboardHotkeys");
            shortcuts.Click += (_, _) => _ = _host.DashboardActionAsync(GlobalActionKind.ToggleGlobalShortcuts);
            Place(status, shortcuts, 0, 2);
            Place(status,
                new Border { Width = 1, Height = 14, Background = AppTheme.Outline, Margin = new(5, 0, 10, 0) },
                0, 3);
            Place(status, _version, 0, 4);
            Place(main,
                new Border { BorderThickness = new(0, 1, 0, 0), BorderBrush = AppTheme.Outline, Child = status }, 4);
            return main;
        }

        private static Button CaptureButton(string icon, string key, IBrush brush)
        {
            var label = Caption(key, 14);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            if (icon == "Screenshot") label.Foreground = Brushes.White;
            return new()
            {
                Height = 82, MinWidth = 0, Padding = new(2), CornerRadius = new(8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = icon == "Screenshot" ? AppTheme.Accent : AppTheme.SurfaceTint,
                BorderBrush = icon == "Screenshot" ? AppTheme.Accent : AppTheme.Outline,
                BorderThickness = new(1),
                Content = new StackPanel { Spacing = 6, Children = { Glyph(icon, 27, brush), label } },
            };
        }

        private void RefreshLanguage()
        {
            UpdateNavigation(_compact);
            UpdateDelay();
            foreach (var row in _recentRows) row.RefreshDetails();
            RefreshVersion();
            RefreshDashboard();
        }

        private void RefreshVersion()
        {
            _displayedUpdate = _host.AvailableUpdate;
            var label = new TextBlock
            {
                Text = ApplicationVersion.Display, FontSize = 11.5, Foreground = AppTheme.Muted,
                MaxWidth = 120, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (_displayedUpdate is not { } release)
            {
                ToolTip.SetTip(label, ApplicationVersion.Display);
                _version.Content = label;
                return;
            }

            label.Foreground = AppTheme.Accent;
            var download = Flat(Row(label, Glyph("Download", 16, AppTheme.Accent)), "DownloadUpdate");
            download.Name = "AvailableUpdate";
            download.Padding = new(0);
            ToolTip.SetTip(download, UiText.Format("UpdateAvailable", release.DisplayVersion));
            download.Click += (_, _) =>
            {
                try
                {
                    UpdateChecker.OpenDownload(release.DownloadUrl);
                }
                catch (Exception)
                {
                    _host.SetStatus(UiText.Get("UpdateOpenFailed"));
                }
            };
            _version.Content = download;
        }

        private void RefreshDashboard()
        {
            if (_displayedUpdate != _host.AvailableUpdate) RefreshVersion();
            _status.Text = _host.Status;
            ToolTip.SetTip(_status, _host.Status);
            _indicator.Fill = _host.IsBusy || _host.IsSelecting ? AppTheme.Accent : AppTheme.Success;
            _capture.IsEnabled = _host is { DashboardCanCapture: true, IsConfiguring: false };
            _shortcutLabel.Text = UiText.Get(_host.DashboardShortcutsEnabled ? "DashboardEnabled" : "DashboardPaused");
            RefreshRecent();
        }

        private async Task RunAsync(Func<Task> operation)
        {
            try
            {
                await operation();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                if (!_host.IsClosing) _host.SetStatus(error.Message);
            }
        }
    }
}
