using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace RitsukageGif.Desktop
{
    internal sealed partial class DashboardWindow
    {
        private string? SelectedOutputDirectory()
        {
            if (_host.LatestOutputPath is not { } latest) return null;
            var path = _host.LastAnimationOutputs.Contains(latest, RecentPathComparer)
                ? _host.SelectedAnimationOutput
                : latest;
            var configured = Path.TrimEndingDirectorySeparator(_host.Settings.OutputDirectory);
            return Path.GetDirectoryName(path) is { Length: > 0 } directory &&
                   !RecentPathComparer.Equals(directory, configured)
                ? directory
                : null;
        }

        private static Task OpenFolderAsync(string directory)
        {
            return Task.Run(() => PlatformShell.OpenDirectory(directory));
        }

        private void ShowPathMenu(Button target, string key, string path, Func<Task> action)
        {
            var name = Path.GetFileName(path);
            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = UiText.Format(key, name.Length == 0 ? path : name),
                    MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis,
                },
                [ToolTip.TipProperty] = path,
            };
            item.Click += (_, _) => _ = RunAsync(action);
            var menu = new ContextMenu { Placement = PlacementMode.Bottom, Items = { item } };
            menu.Open(target);
        }

        private static void HandleDrag(object? sender, DragEventArgs args)
        {
            args.DragEffects = args.DataTransfer.Contains(DataFormat.File)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            args.Handled = true;
        }

        private void HandleDrop(object? sender, DragEventArgs args)
        {
            args.Handled = true;
            if (args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault()?.TryGetLocalPath() is { } path)
                _ = RunAsync(() => OpenPathAsync(path));
        }

        private async Task PickFileAsync()
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = UiText.Get("DashboardFile"),
                FileTypeFilter =
                [
                    new(UiText.Get("DashboardMedia"))
                    {
                        Patterns =
                        [
                            .. RecentExtensions.Select(extension => "*" + extension), "*.rgpreset", "*.rgs", "*.json",
                        ],
                    },
                    FilePickerFileTypes.All,
                ],
            });
            try
            {
                if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await OpenPathAsync(path);
            }
            finally
            {
                StoragePickerAwaiter.DisposeFiles(files);
            }
        }

        private async Task OpenPathAsync(string path)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".mp4" or ".webm":
                    await _host.OpenDashboardVideoAsync(this, path);
                    return;
                case ".pdf":
                    await new SystemDocumentLauncher().OpenAsync(path, _recentLifetime.Token);
                    return;
            }

            var kind = extension is ".rgs" or ".rgpreset" or ".json"
                ? GlobalActionKind.OpenScriptEditor
                : await Task.Run(() => IsAnimated(path), _recentLifetime.Token)
                    ? GlobalActionKind.OpenAnimationEditor
                    : GlobalActionKind.OpenImageEditor;
            await _host.DashboardActionAsync(kind, path: path);
        }

        private void UpdateDelay()
        {
            _delayLabel.Text =
                _delay == 0 ? UiText.Get("DashboardImmediate") : UiText.Format("DashboardSeconds", _delay);
            _delayLabel.Foreground = _delay == 0 ? AppTheme.Ink : AppTheme.Accent;
        }

        private void ShowDelay(Button button)
        {
            var menu = new StackPanel { Spacing = 3, MinWidth = 148 };
            var flyout = new Flyout { Content = menu, Placement = PlacementMode.BottomEdgeAlignedRight };
            foreach (var seconds in new[] { 0, 3, 5, 10 })
            {
                var item = MenuButton(seconds == 0
                    ? UiText.Get("DashboardImmediate")
                    : UiText.Format("DashboardSeconds", seconds));
                item.Classes.Set("selected", seconds == _delay);
                item.Click += (_, _) =>
                {
                    _delay = seconds;
                    UpdateDelay();
                    flyout.Hide();
                };
                menu.Children.Add(item);
            }

            var input = new CompactNumberInput { Minimum = 0, Maximum = 60, Width = 68, Value = _delay };
            input.ValueChanged += (_, _) =>
            {
                _delay = (int)(input.Value ?? 0);
                UpdateDelay();
            };
            menu.Children.Add(Row(Caption("DashboardCustom"), input));
            flyout.ShowAt(button);
        }

        private static Button MenuButton(string text)
        {
            return new()
            {
                Classes = { "navigation" }, Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Content = new TextBlock
                {
                    Text = text, TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
        }

        private void ShowCaptures(Button button)
        {
            var panel = new StackPanel { Spacing = 3, Width = 258 };
            var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
            if (!DesktopCapture.UsesSourceSelection)
            {
                var screens = Screens.All;
                if (screens.Count != 0)
                {
                    var left = screens.Min(s => s.Bounds.X);
                    var top = screens.Min(s => s.Bounds.Y);
                    var area = new PixelRect(left, top, screens.Max(s => s.Bounds.Right) - left,
                        screens.Max(s => s.Bounds.Bottom) - top);
                    AddCapture(panel, UiText.Get("DashboardFullScreen"), null, area);
                }

                if (_host.DashboardLastRegion is { IsEmpty: false } last)
                    AddCapture(panel, UiText.Format("DashboardLast", last.Width, last.Height), null, last);
            }

            var search = new TextBox { PlaceholderText = UiText.Get("DashboardSearch") };
            var results = new StackPanel();
            panel.Children.Add(new Separator());
            panel.Children.Add(Caption("DashboardWindowContent"));
            panel.Children.Add(search);
            panel.Children.Add(new ScrollViewer
            {
                Content = results, MaxHeight = 190, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
            flyout.ShowAt(button);
            _ = RunAsync(ReadWindowsAsync);
            return;

            void AddCapture(StackPanel list, string label, WindowTarget? window, PixelRect? region)
            {
                var item = MenuButton(label);
                item.Click += (_, _) =>
                {
                    flyout.Hide();
                    _ = RunAsync(() => _host.DashboardCaptureAsync(_delay, window, region));
                };
                list.Children.Add(item);
            }

            async Task ReadWindowsAsync()
            {
                var windows = await Task.Run(WindowLocator.List, _recentLifetime.Token);
                if (!flyout.IsOpen) return;
                search.TextChanged += (_, _) => Filter();
                Filter();
                return;

                void Filter()
                {
                    results.Children.Clear();
                    var query = search.Text?.Trim() ?? "";
                    foreach (var window in windows)
                    {
                        if (window.ProcessId == Environment.ProcessId || string.IsNullOrWhiteSpace(window.Title) ||
                            !window.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
                        AddCapture(results, window.Title, window, null);
                    }

                    if (results.Children.Count == 0)
                        results.Children.Add(Caption("DashboardNoWindows"));
                }
            }
        }

        private static Viewbox Glyph(string name, double size, IBrush brush)
        {
            var data = name switch
            {
                "Image" => "M2,4 H22 V20 H2 Z M2,16 L8,10 12,15 17,9 22,14 M7,7 A1,1 0 1 1 6.99,7",
                "Document" => "M5,2 H14 L19,7 V22 H5 Z M14,2 V7 H19 M8,12 H16 M8,16 H14",
                "Animation" => "M2,4 H22 V20 H2 Z M6,4 V20 M18,4 V20 M2,12 H22",
                "Script" => "M6,7 L1,12 6,17 M18,7 L23,12 18,17 M14,3 L10,21",
                "Pins" => "M6,3 H18 L16,5 V12 L20,16 H4 L8,12 V5 Z M12,16 V22",
                "Ocr" => "M2,7 V2 H7 M17,2 H22 V7 M22,17 V22 H17 M7,22 H2 V17 M7,9 V7 H17 V9 M12,7 V17 M9,17 H15",
                "Folder" => "M2,19 V4 H9 L12,7 H21 V11 M2,19 L5,11 H23 L20,19 Z",
                "Settings" =>
                    "M3,6 H13 M17,6 H21 M3,12 H6 M10,12 H21 M3,18 H12 M16,18 H21 M13,6 A2,2 0 1 1 13,6.01 M6,12 A2,2 0 1 1 6,12.01 M12,18 A2,2 0 1 1 12,18.01",
                "Clock" => "M3,12 A9,9 0 1 1 3,12.01 M12,7 V12 L16,14",
                "Down" => "M7,10 L12,15 17,10",
                "Screenshot" => "M2,8 V2 H8 M16,2 H22 V8 M22,16 V22 H16 M8,22 H2 V16 M7.5,12 A4.5,4.5 0 1 1 7.5,12.01",
                "Quick" => "M4,4 H20 Q22,4 22,6 V18 Q22,20 20,20 H4 Q2,20 2,18 V6 Q2,4 4,4 Z M10,9 L15,12 10,15 Z",
                "Video" => "M3,5 H14 Q16,5 16,7 V17 Q16,19 14,19 H3 Q1,19 1,17 V7 Q1,5 3,5 Z M16,10 L22,6 V18 L16,14",
                "Refresh" => "M20,8 A9,9 0 1 0 20,16 M14,8 H20 V2",
                "Download" => "M12,3 V15 M7,10 L12,15 17,10 M3,15 V20 H21 V15",
                "More" => "M5,12 h1 M11.5,12 h1 M18,12 h1",
                "Keys" =>
                    "M1,5 H23 V19 H1 Z M5,9 h1 M9,9 h1 M14,9 h1 M18,9 h1 M5,12 h1 M9,12 h1 M14,12 h1 M18,12 h1 M7,15 H17",
                "Translation" => "M1,6 H15 M8,3 V6 M12,6 Q10,14 2,18 M4,9 Q7,14 11,16 M12,21 L17,9 22,21 M14,17 H20",
                _ => throw new ArgumentOutOfRangeException(nameof(name)),
            };
            var stroke = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(data), Stroke = brush, StrokeThickness = name == "More" ? 2.5 : 1.65,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            };
            return new()
            {
                Width = size, Height = size, Stretch = Stretch.Uniform,
                Child = new Canvas { Width = 24, Height = 24, Children = { stroke } },
            };
        }
    }
}
