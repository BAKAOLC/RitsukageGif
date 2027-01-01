using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RitsukageGif.Desktop
{
    internal sealed partial class AnimationEditorWindow
    {
        private readonly Grid _body = new() { ColumnDefinitions = new("*,0") };

        private readonly Dictionary<string, List<Button>> _commands = [];

        private readonly TextBlock _frameSummary = new()
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(8, 0),
        };

        private readonly Button _playbackButton = new() { Name = "AnimationPlayback", Tag = "AnimationPlay" };
        private readonly Control? _sidebar;
        private readonly Dictionary<string, Button> _toolButtons = [];

        private readonly TextBlock _zoomLabel = new()
        {
            Text = "100%", Width = 66, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private string _propertyMode = "AnimationFrames";
        private int? _rangeAnchor;

        private Button Command(string key, Func<Task> action)
        {
            var button = ActionButton(key, action);
            if (!_commands.TryGetValue(key, out var buttons)) _commands.Add(key, buttons = []);
            buttons.Add(button);
            return button;
        }

        private Button QuickButton(string key, Func<Task> action)
        {
            var button = Command(key, action);
            ConfigureIconButton(button, 30);
            button.Content = ToolbarIcon.Create(button, key);
            SetCommandTip(button, key);
            return button;
        }

        private Task FitCanvasAsync()
        {
            _canvas.Fit();
            return Task.CompletedTask;
        }

        private Task ZoomAsync(double value)
        {
            _canvas.Zoom = value;
            return Task.CompletedTask;
        }

        private static void SetCommandTip(Button button, string key)
        {
            button.Bind(AutomationProperties.NameProperty, LiveText.Resource(key));
            var tip = new StackPanel { Spacing = 2 };
            tip.Children.Add(new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource(key),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            });
            if (Shortcut(key) is { } shortcut)
                tip.Children.Add(new TextBlock
                {
                    Text = KeyGestureDisplay.Format(shortcut), Classes = { "editor-caption" },
                    HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                });
            ToolTip.SetTip(button, tip);
        }

        private static KeyGesture? Shortcut(string key)
        {
            return key switch
            {
                "EditorNew" => new(Key.N, KeyModifiers.Control), "EditorOpen" => new(Key.O, KeyModifiers.Control),
                "AnimationExport" => new(Key.S, KeyModifiers.Control),
                "AnimationUndo" => new(Key.Z, KeyModifiers.Control),
                "AnimationRedo" => new(Key.Y, KeyModifiers.Control),
                "AnimationImport" => new(Key.I, KeyModifiers.Control),
                "AnimationDuplicate" => new(Key.D, KeyModifiers.Control), "AnimationDelete" => new(Key.Delete),
                "AnimationSelectAllFrames" => new(Key.A, KeyModifiers.Control),
                "AnimationGoTo" => new(Key.G, KeyModifiers.Control),
                "AnimationCollapse" or "AnimationExpand" => new(Key.F1, KeyModifiers.Control),
                "AnimationSelectPrevious" => new(Key.Home, KeyModifiers.Shift),
                "AnimationSelectFollowing" => new(Key.End, KeyModifiers.Shift),
                "AnimationPrevious" => new(Key.Left, KeyModifiers.Alt),
                "AnimationNext" => new(Key.Right, KeyModifiers.Alt),
                "AnimationFirstFrame" => new(Key.Home), "AnimationLastFrame" => new(Key.End),
                "AnimationPreviousFrame" => new(Key.Left), "AnimationNextFrame" => new(Key.Right),
                "AnimationFit" => new(Key.D0, KeyModifiers.Control),
                "AnimationActualSize" => new(Key.D1, KeyModifiers.Control),
                "AnimationZoomIn" => new(Key.OemPlus, KeyModifiers.Control),
                "AnimationZoomOut" => new(Key.OemMinus, KeyModifiers.Control),
                "PinnedAnimationPlay" or "PinnedAnimationPause" => new(Key.Space),
                _ => null,
            };
        }

        private void SetPropertiesVisible(bool visible)
        {
            if (_sidebar is null) return;
            _sidebar.IsVisible = visible;
            _body.ColumnDefinitions[1].Width = new(visible ? 268 : 0);
            UpdateToolHighlight();
        }

        private void UpdateToolHighlight()
        {
            foreach (var (key, button) in _toolButtons)
            {
                var active = _sidebar?.IsVisible == true && key == _propertyMode;
                button.Classes.Set("active-tool", active);
                button.Foreground = active ? AppTheme.Accent : AppTheme.Ink;
            }
        }

        private void UpdateZoomLabel()
        {
            _zoomLabel.Text = $"{_canvas.Zoom * 100:0}%";
        }

        private Button PropertyButton(string key, string mode)
        {
            var button = ActionButton(key, () =>
            {
                ShowProperties(mode);
                return Task.CompletedTask;
            });
            _toolButtons[mode] = button;
            return button;
        }

        private void SetCommandEnabled(string command, bool enabled)
        {
            if (!_commands.TryGetValue(command, out var buttons)) return;
            foreach (var button in buttons)
                if (button.IsEnabled != enabled)
                    button.IsEnabled = enabled;
        }

        private void UpdateHistoryCommands()
        {
            SetCommandEnabled("AnimationUndo",
                _canvas.CanUndoDraft || (!_canvas.HasChanges && _document is { CanUndo: true }));
            SetCommandEnabled("AnimationRedo",
                _canvas.CanRedoDraft || (!_canvas.HasChanges && _document is { CanRedo: true }));
        }

        private static Button WithActionIcon(Button button, string tooltipKey, IconDefinition geometry,
            string? captionKey)
        {
            var content = new StackPanel
                { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(ToolbarIcon.Create(button, geometry));
            if (captionKey is not null)
                content.Children.Add(new TextBlock
                {
                    [!TextBlock.TextProperty] = LiveText.Resource(captionKey),
                    VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
                });
            button.Content = content;
            SetCommandTip(button, tooltipKey);
            return button;
        }

        private ContextMenu BuildFrameMenu()
        {
            var menu = new ContextMenu();
            foreach (var (key, action) in new (string, Func<Task>)[]
                     {
                         ("AnimationSelectAllFrames", SelectAllFramesAsync),
                         ("AnimationSelectPrevious", () => ExtendSelectionAsync(0)),
                         ("AnimationSelectFollowing", () => ExtendSelectionAsync(int.MaxValue)),
                         ("AnimationUndo", UndoAsync), ("AnimationRedo", RedoAsync),
                         ("AnimationAddFrame", AddBlankAsync), ("AnimationImport", ImportAsync),
                         ("AnimationDuplicate", DuplicateFramesAsync), ("AnimationDelete", DeleteFramesAsync),
                         ("AnimationDeleteBefore", () => TrimAsync(true)),
                         ("AnimationDeleteAfter", () => TrimAsync(false)),
                         ("AnimationPrevious", () => MoveFrameAsync(-1)), ("AnimationNext", () => MoveFrameAsync(1)),
                         ("AnimationReverse", ReverseAsync),
                         ("AnimationTiming", () =>
                         {
                             ShowProperties("AnimationFrames");
                             return Task.CompletedTask;
                         }),
                         ("AnimationExport", ExportAsync),
                     })
            {
                if (key is "AnimationUndo" or "AnimationAddFrame" or "AnimationPrevious" or "AnimationExport")
                    menu.Items.Add(new Separator());
                var item = new MenuItem
                {
                    [!HeaderedSelectingItemsControl.HeaderProperty] =
                        LiveText.Resource(key),
                    InputGesture = Shortcut(key),
                };
                item.Icon = ToolbarIcon.Create(item, key == "AnimationSelectAllFrames" ? "AnimationSelection" : key);
                if (_commands.TryGetValue(key, out var commands))
                    item[!IsEnabledProperty] = commands[0][!IsEnabledProperty];
                item.Click += async (_, _) => await action();
                menu.Items.Add(item);
            }

            return menu;
        }

        private Task SelectAllFramesAsync()
        {
            if (_document is null) return Task.CompletedTask;
            StopPlayback();
            _rangeAnchor = null;
            var current = Math.Clamp(CurrentFrame, 0, _document.Frames.Count - 1);
            var selection = new List<int>(_document.Frames.Count) { current };
            for (var index = 0; index < _document.Frames.Count; index++)
                if (index != current)
                    selection.Add(index);
            _refreshing = true;
            try
            {
                _frames.SelectedItems = selection;
            }
            finally
            {
                _refreshing = false;
            }

            UpdateFrameSummary();
            return Task.CompletedTask;
        }

        private Task AddBlankAsync()
        {
            var index = CurrentFrame + 1;
            var delay = Value(_delay);
            return MutateAsync(d => d.AddBlank(index, delay), () => SelectEditedFrames([index]));
        }

        private Task DuplicateFramesAsync()
        {
            var frames = SelectedFrames();
            if (!HasFrameSelection(frames)) return Task.CompletedTask;
            var primary = Math.Max(0, Array.IndexOf(frames, CurrentFrame));
            return MutateAsync(d => d.Duplicate(frames), () =>
            {
                for (var index = 0; index < frames.Length; index++) frames[index] += index + 1;
                SelectEditedFrames(frames, primary);
            });
        }

        private Task DeleteFramesAsync()
        {
            var frames = SelectedFrames();
            if (!HasFrameSelection(frames)) return Task.CompletedTask;
            if (_document is null || frames.Length == _document.Frames.Count)
            {
                SetStatus("EditorKeepFrame");
                return Task.CompletedTask;
            }

            return MutateAsync(d => d.Delete(frames),
                () => SelectEditedFrames([Math.Min(frames[0], _document.Frames.Count - 1)]));
        }

        private Task NavigateFrameAsync(int index)
        {
            StopPlayback();
            _rangeAnchor = null;
            if (_document is not null) _frames.SelectedIndex = Math.Clamp(index, 0, _document.Frames.Count - 1);
            return _frameLoad;
        }

        private Task ExtendSelectionAsync(int index)
        {
            if (_document is null) return Task.CompletedTask;
            StopPlayback();
            var anchor = _rangeAnchor ??= CurrentFrame;
            var end = Math.Clamp(index, 0, _document.Frames.Count - 1);
            var first = Math.Min(anchor, end);
            SelectEditedFrames([.. Enumerable.Range(first, Math.Abs(anchor - end) + 1)], end - first);
            return _frameLoad;
        }

        private Task ReverseAsync()
        {
            if (_document is null || _document.Frames.Count < 2) return Task.CompletedTask;
            var frames = SelectedFrames();
            if (frames.Length < 2)
            {
                var count = _document.Frames.Count;
                var index = count - 1 - CurrentFrame;
                return MutateAsync(d => d.ReverseFrames(Enumerable.Range(0, count)), () => SelectEditedFrames([index]));
            }

            var primary = frames.Length - 1 - Array.IndexOf(frames, CurrentFrame);
            return MutateAsync(d => d.ReverseFrames(frames), () => SelectEditedFrames(frames, primary));
        }

        private Task TrimAsync(bool before)
        {
            var frames = SelectedFrames();
            if (_document is null || !HasFrameSelection(frames)) return Task.CompletedTask;
            var first = before ? 0 : frames[^1] + 1;
            var count = before ? frames[0] : _document.Frames.Count - first;
            if (count == 0) return Task.CompletedTask;
            var primary = Array.IndexOf(frames, CurrentFrame);
            return MutateAsync(d => d.Delete(Enumerable.Range(first, count)), () =>
            {
                if (before)
                    for (var index = 0; index < frames.Length; index++)
                        frames[index] -= count;
                SelectEditedFrames(frames, primary);
            });
        }

        private void UpdateFrameSummary()
        {
            if (_document is null) return;
            var count = _document.Frames.Count;
            var selected = _frames.SelectedItems;
            var length = selected?.Count ?? 0;
            var current = CurrentFrame;
            long duration = 0;
            var first = count;
            var last = -1;
            if (length == 1 && current >= 0 && current < count)
            {
                duration = _document.Frames[current].DelayMs;
                first = last = current;
            }
            else if (selected is not null)
            {
                foreach (var item in selected)
                {
                    if (item is not int index || index < 0 || index >= count) continue;
                    first = Math.Min(first, index);
                    last = Math.Max(last, index);
                    duration += _document.Frames[index].DelayMs;
                }
            }

            _frameSummary.Text = length > 1
                ? UiText.Format("AnimationSelectionSummary", current + 1, count, length, duration)
                : $"{current + 1} / {count}  ·  {duration} ms";
            if (_activeTab == _ribbonTabs.Count - 1 && _ribbonPage.IsVisible) UpdateStatistics(duration);
            _ribbonPlayback.IsEnabled = _playbackButton.IsEnabled = count > 1;
            SetCommandEnabled("AnimationFirstFrame", current > 0);
            SetCommandEnabled("AnimationPreviousFrame", current > 0);
            SetCommandEnabled("AnimationLastFrame", current + 1 < count);
            SetCommandEnabled("AnimationNextFrame", current + 1 < count);
            SetCommandEnabled("AnimationPrevious", length > 0 && first > 0);
            SetCommandEnabled("AnimationNext", length > 0 && last + 1 < count);
            SetCommandEnabled("AnimationDuplicate", length > 0);
            SetCommandEnabled("AnimationDelete", length > 0 && length < count);
            SetCommandEnabled("AnimationDeleteBefore", length > 0 && first > 0);
            SetCommandEnabled("AnimationDeleteAfter", length > 0 && last + 1 < count);
            SetCommandEnabled("AnimationReverse", count > 1);
            UpdateHistoryCommands();
        }

        private void HandleEditorKeyDown(object? sender, KeyEventArgs e)
        {
            _ = HandleEditorKeyDownAsync(e);
        }

        private async Task HandleEditorKeyDownAsync(KeyEventArgs e)
        {
            if (_operation is not null || e.Handled) return;
            if (e is { KeyModifiers: KeyModifiers.Control, Key: Key.F1 })
            {
                ToggleRibbon();
                e.Handled = true;
                return;
            }

            if (e.Source is Visual visual &&
                (visual is TextBox || visual.GetVisualAncestors().Any(x => x is TextBox))) return;
            var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            switch (e.Source)
            {
                case Button when !control && e.Key == Key.Space:
                case Visual source when source is ComboBox or NumericUpDown or CompactNumberInput or Slider || source
                    .GetVisualAncestors().Any(x =>
                        x is ComboBox or NumericUpDown or CompactNumberInput or Slider or ToggleButton):
                    return;
            }

            const KeyModifiers controlShift = KeyModifiers.Control | KeyModifiers.Shift;
            Func<Task>? action = (e.KeyModifiers, e.Key) switch
            {
                (KeyModifiers.Control, Key.N) => NewAsync,
                (KeyModifiers.Control, Key.O) => OpenAsync,
                (KeyModifiers.Control, Key.S) => ExportAsync,
                (KeyModifiers.Control, Key.I) => ImportAsync,
                (KeyModifiers.Control, Key.Z) => UndoAsync,
                (KeyModifiers.Control, Key.Y) or (controlShift, Key.Z) => RedoAsync,
                (KeyModifiers.Control, Key.D) => DuplicateFramesAsync,
                (KeyModifiers.Control, Key.A) => SelectAllFramesAsync,
                (KeyModifiers.Control, Key.G) => () =>
                {
                    ShowGoTo(_frameSummary);
                    return Task.CompletedTask;
                },
                (KeyModifiers.Shift, Key.Left) => () => ExtendSelectionAsync(CurrentFrame - 1),
                (KeyModifiers.Shift, Key.Right) => () => ExtendSelectionAsync(CurrentFrame + 1),
                (KeyModifiers.Shift, Key.Home) => () => ExtendSelectionAsync(0),
                (KeyModifiers.Shift, Key.End) => () => ExtendSelectionAsync(int.MaxValue),
                (KeyModifiers.Control, Key.D0 or Key.NumPad0) => FitCanvasAsync,
                (KeyModifiers.Control, Key.D1 or Key.NumPad1) => () => ZoomAsync(1),
                (KeyModifiers.Control, Key.OemPlus or Key.Add) or
                    (controlShift, Key.OemPlus) => () => ZoomAsync(_canvas.Zoom * 1.25),
                (KeyModifiers.Control, Key.OemMinus or Key.Subtract) => () => ZoomAsync(_canvas.Zoom / 1.25),
                (KeyModifiers.Alt, Key.Left) => () => MoveFrameAsync(-1),
                (KeyModifiers.Alt, Key.Right) => () => MoveFrameAsync(1),
                (KeyModifiers.None, Key.Space) => () =>
                {
                    TogglePlayback();
                    return Task.CompletedTask;
                },
                (KeyModifiers.None, Key.Left) => () => NavigateFrameAsync(CurrentFrame - 1),
                (KeyModifiers.None, Key.Right) => () => NavigateFrameAsync(CurrentFrame + 1),
                (KeyModifiers.None, Key.Home) => () => NavigateFrameAsync(0),
                (KeyModifiers.None, Key.End) => () => NavigateFrameAsync((_document?.Frames.Count ?? 1) - 1),
                (KeyModifiers.None, Key.Delete) => () =>
                {
                    var canvasFocused = e.Source is Visual sourceVisual &&
                                        (ReferenceEquals(sourceVisual, _canvas) ||
                                         sourceVisual.GetVisualAncestors().Contains(_canvas));
                    if (canvasFocused && _canvas.HasSelectedLayer)
                    {
                        _canvas.DeleteSelected();
                        return Task.CompletedTask;
                    }

                    return DeleteFramesAsync();
                },
                _ => null,
            };
            if (action is null) return;
            e.Handled = true;
            try
            {
                await action();
            }
            catch (Exception error)
            {
                _status.Text = error.Message;
            }
        }
    }
}
