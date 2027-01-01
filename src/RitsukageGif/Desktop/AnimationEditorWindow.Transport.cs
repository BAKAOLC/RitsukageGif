using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RitsukageGif.Desktop
{
    internal sealed partial class AnimationEditorWindow
    {
        private readonly ProgressBar _loadProgress = new()
        {
            Name = "AnimationLoadProgress", Width = 168, Height = 6, Maximum = 1, Margin = new(12, 0),
            VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
        };

        private readonly CheckBox _loopPlayback = new()
        {
            [!ContentProperty] = LiveText.Resource("AnimationLoopPlayback"), IsChecked = true,
        };

        private readonly Button _ribbonPlayback = new() { Tag = "AnimationPlay" };

        private readonly CheckBox _skipLateFrames = new()
        {
            [!ContentProperty] = LiveText.Resource("AnimationSmoothing"), IsChecked = true,
        };

        private readonly StackPanel _transportControls = new()
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
        };

        private long _duration;
        private double _previewRate = 1;

        private Border PlaybackGroup()
        {
            _ribbonPlayback.Click += (_, _) => TogglePlayback();
            return Group("AnimationPlayback", Navigation(_ribbonPlayback));
        }

        private Border PlaybackOptions()
        {
            double[] rates = [.25, .5, .75, 1, 1.25, 1.5, 2, 4];
            var speed = new ComboBox
            {
                ItemsSource = rates.Select(rate => $"{rate:0.##}×").ToArray(), SelectedIndex = 3,
                Width = 82, Padding = new(8, 2),
            };
            speed.SelectionChanged += (_, _) =>
            {
                if (speed.SelectedIndex < 0) return;
                _previewRate = rates[speed.SelectedIndex];
                if (!_playback.IsEnabled || _document is null) return;
                _playClock.Restart();
                _nextFrameAt = _document.Frames[CurrentFrame].DelayMs / _previewRate;
            };
            var options = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12, Margin = new(8, 0),
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("AnimationPreviewSpeed") },
                            speed,
                        },
                    },
                    new StackPanel { Children = { _loopPlayback, _skipLateFrames } },
                },
            };
            return RibbonGroup("AnimationPlayOptions", options);
        }

        private Button[] Navigation(Button play)
        {
            return
            [
                Command("AnimationFirstFrame", () => NavigateFrameAsync(0)),
                Command("AnimationPreviousFrame", () => NavigateFrameAsync(CurrentFrame - 1)),
                play,
                Command("AnimationNextFrame", () => NavigateFrameAsync(CurrentFrame + 1)),
                Command("AnimationLastFrame", () => NavigateFrameAsync((_document?.Frames.Count ?? 1) - 1)),
            ];
        }

        private Border BuildTransport()
        {
            var panel = new DockPanel { Name = "AnimationTransport", Margin = new(10, 3, 6, 3) };
            _transportControls[!IsEnabledProperty] = _editing[!IsEnabledProperty];
            var zoom = new StackPanel
            {
                Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    QuickButton("AnimationZoomOut", () => ZoomAsync(_canvas.Zoom / 1.25)), _zoomLabel,
                    QuickButton("AnimationZoomIn", () => ZoomAsync(_canvas.Zoom * 1.25)),
                    QuickButton("AnimationActualSize", () => ZoomAsync(1)), QuickButton("AnimationFit", FitCanvasAsync),
                },
            };
            _transportControls.Children.Add(zoom);
            _transportControls.Children.Add(Divider());
            var jump = GoToButton();
            ConfigureIconButton(jump, double.NaN);
            jump.Content = _frameSummary;
            _transportControls.Children.Add(jump);
            _transportControls.Children.Add(Divider());
            _playbackButton.Click += (_, _) => TogglePlayback();
            foreach (var button in Navigation(_playbackButton))
            {
                ConfigureIconButton(button, 40);
                if (button != _playbackButton)
                {
                    var key = (string)button.Tag!;
                    button.Content = ToolbarIcon.Create(button, key.Replace("Animation", "AnimationTransport"));
                    SetCommandTip(button, key);
                }

                _transportControls.Children.Add(button);
            }

            UpdatePlaybackButton();
            DockPanel.SetDock(_transportControls, Dock.Right);
            panel.Children.Add(_transportControls);
            DockPanel.SetDock(_cancel, Dock.Right);
            _cancel.Padding = new(8, 2);
            panel.Children.Add(_cancel);
            DockPanel.SetDock(_loadProgress, Dock.Right);
            panel.Children.Add(_loadProgress);
            _status.VerticalAlignment = VerticalAlignment.Center;
            _status.TextTrimming = TextTrimming.CharacterEllipsis;
            _status.Foreground = AppTheme.Muted;
            _status[!ToolTip.TipProperty] = _status[!TextBlock.TextProperty];
            panel.Children.Add(_status);
            panel.SizeChanged += (_, args) =>
            {
                zoom.IsVisible = args.NewSize.Width >= 650;
                jump.MaxWidth = args.NewSize.Width < 760 ? 136 : 250;
            };
            return new()
            {
                Background = AppTheme.SurfaceTint, BorderBrush = AppTheme.Outline,
                BorderThickness = new(0, 1, 0, 0), Child = panel,
            };

            static Border Divider()
            {
                return new() { Width = 1, Height = 18, Background = AppTheme.Outline, Margin = new(5, 0) };
            }
        }

        private Button GoToButton()
        {
            var button = new Button { Tag = "AnimationGoTo", HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => ShowGoTo(button);
            SetCommandTip(button, "AnimationGoTo");
            return button;
        }

        private void ShowGoTo(Control target)
        {
            if (_document is null) return;
            StopPlayback();
            var input = Number(CurrentFrame + 1, 1, _document.Frames.Count);
            var flyout = new Flyout { Placement = PlacementMode.Top };
            var go = ActionButton("AnimationGo", JumpAsync);
            go.Classes.Add("primary");
            go.Margin = default;
            flyout.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, Children = { Heading("AnimationGoTo"), input, go },
            };
            input.KeyDown += async (_, args) =>
            {
                if (args.Key != Key.Enter) return;
                args.Handled = true;
                await JumpAsync();
            };
            flyout.Opened += (_, _) =>
            {
                var editor = input.FindDescendantOfType<TextBox>();
                editor?.Focus();
                editor?.SelectAll();
            };
            flyout.ShowAt(target);
            return;

            Task JumpAsync()
            {
                var index = Value(input) - 1;
                flyout.Hide();
                return NavigateFrameAsync(index);
            }
        }

        private void UpdatePlaybackButton()
        {
            var playing = _playback.IsEnabled;
            var key = playing ? "PinnedAnimationPause" : "PinnedAnimationPlay";
            var icon = playing ? "AnimationPause" : "AnimationTransportPlay";
            _playbackButton.Content = ToolbarIcon.Create(_playbackButton, icon);
            _playbackButton.Foreground = AppTheme.Accent;
            SetRibbonAction(_ribbonPlayback, icon, key);
            SetCommandTip(_playbackButton, key);
            SetCommandTip(_ribbonPlayback, key);
        }

        private static string TimeLabel(long milliseconds)
        {
            var minutes = milliseconds / 60000;
            return minutes < 60
                ? $"{minutes:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}"
                : $"{minutes / 60}:{minutes % 60:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}";
        }

        private void UpdateStatistics(long selectedDuration)
        {
            if (_document is null) return;
            var frames = _document.Frames;
            _statistics["AnimationFrameCount"].Text = frames.Count.ToString();
            _statistics["AnimationDuration"].Text = TimeLabel(_duration);
            _statistics["AnimationDimensions"].Text = $"{_document.Width} × {_document.Height}";
            _statistics["AnimationAverage"].Text = $"{_duration / (double)frames.Count:0.##} ms";
            _statistics["AnimationSelectedCount"].Text = (_frames.SelectedItems?.Count ?? 0).ToString();
            _statistics["AnimationSelectionDuration"].Text = TimeLabel(selectedDuration);
            _statistics["AnimationCurrentPosition"].Text = $"{CurrentFrame + 1} / {frames.Count}";
            _statistics["AnimationDelay"].Text = $"{frames[CurrentFrame].DelayMs} ms";
        }
    }
}
