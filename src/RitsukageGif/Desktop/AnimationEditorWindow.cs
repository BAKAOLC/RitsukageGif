using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class AnimationEditorWindow : Window
    {
        private static readonly ILogger Logger = LogHub.GetLogger("Desktop.AnimationEditor");

        private readonly Button _cancel = new()
            { [!ContentProperty] = LiveText.Resource("CancelProcessing"), IsCancel = true, IsVisible = false };

        private readonly AnimationEditorCanvas _canvas = new();
        private readonly CompactNumberInput _delay = Number(100, 1, 86400000);
        private readonly Grid _editing = new() { RowDefinitions = new("Auto,*,Auto") };
        private readonly ListBox _frames = new() { SelectionMode = SelectionMode.Multiple, Height = 100 };
        private readonly CompactNumberInput _height = Number(480, 1, 16384);
        private readonly CancellationTokenSource _lifetime = new();

        private readonly CompactNumberInput _loops = Number(0, 0, 65535);
        private readonly Stopwatch _playClock = new();
        private readonly DispatcherTimer _playback = new();
        private readonly TextBlock _status = new();
        private readonly CompactNumberInput _width = Number(640, 1, 16384);
        private bool _dirty, _allowClose, _confirming, _refreshing;
        private int _displayedFrame;
        private string? _displayedPath;

        private AnimationEditDocument? _document;
        private Task _documentCleanup = Task.CompletedTask;
        private Task _frameLoad = Task.CompletedTask;
        private int _frameLoadVersion;
        private double _nextFrameAt;
        private CancellationTokenSource? _operation;
        private string? _path;

        public AnimationEditorWindow(string? initialPath = null, CancellationToken initialToken = default)
        {
            ConfigureTypography();
            Foreground = AppTheme.Ink;
            Title = UiText.Get("AnimationEditorTitle");
            EditorWindowLayout.Initialize(this);
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = AppTheme.Workspace;
            _editing.Children.Add(BuildRibbon());
            var body = _body;
            body.Children.Add(_canvas);
            var properties = BuildProperties();
            _sidebar = properties;
            SetPropertiesVisible(false);
            Grid.SetColumn(properties, 1);
            body.Children.Add(properties);
            Grid.SetRow(body, 1);
            _editing.Children.Add(body);
            _frames.ItemTemplate = ListItemTemplate.Create<int>(index =>
            {
                var panel = new StackPanel { Width = 86, Margin = new(3), Spacing = 4 };
                if (_document is { } document && index < document.Frames.Count)
                {
                    var frame = document.Frames[index];
                    panel.Children.Add(new AnimationEditorThumbnail(frame.Path, _thumbnailCache));
                    var caption = new Grid { ColumnDefinitions = new("*,Auto") };
                    var number = new TextBlock
                    {
                        Text = (index + 1).ToString(), Classes = { "editor-caption" },
                        TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold,
                    };
                    var delay = new TextBlock
                    {
                        Text = $"{frame.DelayMs} ms", Classes = { "editor-caption" },
                        Foreground = AppTheme.Muted, TextAlignment = TextAlignment.Right,
                    };
                    Grid.SetColumn(delay, 1);
                    caption.Children.Add(number);
                    caption.Children.Add(delay);
                    panel.Children.Add(caption);
                    ToolTip.SetTip(panel, $"{index + 1}  ·  {frame.DelayMs} ms");
                }

                return panel;
            });
            _frames.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel
                { Orientation = Orientation.Horizontal });
            ScrollViewer.SetHorizontalScrollBarVisibility(_frames, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(_frames, ScrollBarVisibility.Disabled);
            _frames.SelectionChanged += (_, _) =>
            {
                if (_refreshing) return;
                _rangeAnchor = null;
                ShowFrame();
            };
            _frames.Classes.Add("animation-timeline");
            _frames.Padding = new(5, 4);
            _frames.Background = AppTheme.Surface;
            _frames.BorderBrush = AppTheme.Outline;
            _frames.BorderThickness = new(0, 1, 0, 0);
            _frames.CornerRadius = new(0);
            Grid.SetRow(_frames, 2);
            _editing.Children.Add(_frames);
            _frames.ContextMenu = BuildFrameMenu();
            var root = new Grid { RowDefinitions = new("*,Auto") };
            root.Children.Add(_editing);
            var bottom = BuildTransport();
            Grid.SetRow(bottom, 1);
            root.Children.Add(bottom);
            Content = root;
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, HandleDrag);
            AddHandler(DragDrop.DropEvent, HandleDrop);
            _cancel.Click += async (_, _) => await CancelOperationAsync();
            _format.SelectionChanged += (_, _) => UpdateExportOptions();
            _playback.Tick += (_, _) => AdvancePlayback();
            Closing += OnClosing;
            Closed += (_, _) =>
            {
                Logger.ZLogInformation($"Animation editor window closed.");
                _languageClosed = true;
                _lifetime.Cancel();
                _lifetime.Dispose();
                UiText.LanguageChanged -= RefreshLanguage;
                _playback.Stop();
                _canvas.Dispose();
                _thumbnailCache.Dispose();
                ReleaseDocument(_document);
                _document = null;
            };
            Opened += Initialize;
            UiText.LanguageChanged += RefreshLanguage;
            AddHandler(KeyDownEvent, HandleEditorKeyDown,
                RoutingStrategies.Tunnel);
            _frames.AddHandler(PointerPressedEvent, (_, _) => StopPlayback(), RoutingStrategies.Tunnel);
            _canvas.ViewChanged += (_, _) => UpdateZoomLabel();
            _canvas.DraftChanged += (_, _) =>
            {
                if (_canvas.HasChanges) StopPlayback();
                UpdateDraftActions();
            };
            _canvas.SelectionChanged += (_, _) => SyncLayerProperties();
            return;

            void Initialize(object? sender, EventArgs args)
            {
                Opened -= Initialize;
                _ = InitializeAsync();
            }

            async Task InitializeAsync()
            {
                try
                {
                    Logger.ZLogInformation(
                        $"Animation editor window opened. HasInitialPath={initialPath is not null}");
                    if (initialPath is not null) await LoadAsync(initialPath, callerToken: initialToken);
                    else
                        await RunAsync(async token =>
                            {
                                var document = await Task.Run(() => AnimationEditDocument.Create(640, 480), token);
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                }
                                catch
                                {
                                    ReleaseDocument(document);
                                    throw;
                                }

                                _document = document;
                                Refresh();
                            },
                            // ReSharper disable once ExplicitCallerInfoArgument
                            "InitializeDocument", initialToken);
                }
                catch (Exception error)
                {
                    Logger.ZLogError(error, $"Animation editor initialization failed.");
                    if (_languageClosed) return;
                    _operation = null;
                    _editing.IsEnabled = true;
                    _cancel.IsVisible = false;
                    SetStatusError(error.Message);
                }
            }
        }

        private int CurrentFrame => _frames.SelectedIndex >= 0 ? _frames.SelectedIndex : _displayedFrame;

        private int[] SelectedFrames()
        {
            return _frames.SelectedItems?.Cast<int>().Order().ToArray() ?? [];
        }

        private bool HasFrameSelection(int[] frames)
        {
            if (frames.Length > 0) return true;
            SetStatus("AnimationSelectFrames");
            return false;
        }

        private static CompactNumberInput Number(int value, int minimum, int maximum)
        {
            return new()
            {
                Minimum = minimum, Maximum = maximum, Value = value, Width = 86,
                [!FontSizeProperty] = new DynamicResourceExtension(EditorFontResource),
                [!HeightProperty] = new DynamicResourceExtension(ButtonHeightResource),
            };
        }

        private static int Value(CompactNumberInput input)
        {
            return (int)(input.Value ?? 0);
        }

        private static Button ActionButton(string key, Func<Task> action)
        {
            var button = new Button
            {
                Content = new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource(key) }, Tag = key,
                Margin = new(0, 0, 4, 3), Padding = new(8, 4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            button.Click += async (_, _) =>
            {
                try
                {
                    await action();
                }
                catch (Exception error)
                {
                    Logger.ZLogError(error, $"Animation editor action failed. Action={key}");
                    throw;
                }
            };
            return button;
        }

        private static Grid Row(string key, Control control)
        {
            Detach(control);
            control.Margin = default;
            control.Width = control switch
            {
                CompactNumberInput => 86,
                TextBox => 110,
                _ => control.Width,
            };
            var row = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new(0, 0, 0, 7) };
            row.Children.Add(new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource(key), VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new(0, 0, 8, 0),
            });
            Grid.SetColumn(control, 1);
            row.Children.Add(control);
            return row;
        }

        private void Refresh(int? selectionStart = null, int selectionCount = 1)
        {
            if (_document is null) return;
            _rangeAnchor = null;
            _duration = _document.Frames.Sum(frame => (long)frame.DelayMs);
            var selected = selectionStart ?? Math.Clamp(CurrentFrame, 0, _document.Frames.Count - 1);
            var preserved = selectionStart is null && _frames.SelectedItems is { Count: > 1 } items
                ? items.Cast<int>().Where(i => i >= 0 && i < _document.Frames.Count).ToArray()
                : [];
            _refreshing = true;
            if (selectionStart is not null) _frames.SelectedIndex = -1;
            _frames.ItemsSource = Enumerable.Range(0, _document.Frames.Count).ToArray();
            _frames.SelectedIndex = selected;
            if (selectionCount > 1)
            {
                _frames.Selection.SelectRange(selected, selected + selectionCount - 1);
            }
            else if (preserved.Length > 0)
            {
                _frames.Selection.BeginBatchUpdate();
                try
                {
                    foreach (var index in preserved) _frames.Selection.Select(index);
                }
                finally
                {
                    _frames.Selection.EndBatchUpdate();
                }
            }

            _refreshing = false;
            if (selectionStart is not null) _frames.ScrollIntoView(selected);
            _width.Value = _document.Width;
            _height.Value = _document.Height;
            _loops.Value = _document.Iterations;
            UpdateWindowTitle();
            RequestThumbnailPrefetch();
            ShowFrame();
        }

        private void ShowFrame()
        {
            if (_frames.SelectedIndex < 0)
            {
                UpdateFrameSummary();
                return;
            }

            _frameLoad = ShowFrameAsync(++_frameLoadVersion);
        }

        private async Task ShowFrameAsync(int version)
        {
            if (_document is null || _document.Frames.Count == 0) return;
            if (_canvas.HasChanges && CurrentFrame != _displayedFrame)
            {
                _refreshing = true;
                _frames.SelectedIndex = _displayedFrame;
                _refreshing = false;
                SetStatus("AnimationApplyFirst");
                return;
            }

            var document = _document;
            var index = CurrentFrame;
            var frame = document.Frames[index];
            var loaded = false;
            _canvas.IsEnabled = false;
            try
            {
                if (!_canvas.HasChanges && !string.Equals(_displayedPath, frame.Path, StringComparison.Ordinal))
                    await _canvas.LoadFrameAsync(frame.Path);
                loaded = true;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                if (version == _frameLoadVersion)
                {
                    Logger.ZLogError(exception, $"Animation editor frame load failed. FrameIndex={index}");
                    StopPlayback();
                    _refreshing = true;
                    _frames.SelectedIndex = Math.Clamp(_displayedFrame, 0, document.Frames.Count - 1);
                    _refreshing = false;
                    UpdateFrameSummary();
                    SetStatusError(exception.Message);
                }

                return;
            }
            finally
            {
                if (version == _frameLoadVersion)
                    _canvas.IsEnabled = loaded || _displayedPath == document.Frames[CurrentFrame].Path;
            }

            if (version != _frameLoadVersion || !ReferenceEquals(document, _document) || index != CurrentFrame) return;
            _displayedFrame = index;
            _displayedPath = frame.Path;
            _delay.Value = frame.DelayMs;
            RequestThumbnailPrefetch();
            UpdateFrameSummary();
            SetOverview();
        }

        private void TogglePlayback()
        {
            if (_playback.IsEnabled)
            {
                StopPlayback();
                return;
            }

            if (_canvas.HasChanges)
            {
                SetStatus("AnimationApplyFirst");
                return;
            }

            if (_document is null || _document.Frames.Count < 2) return;
            if (_loopPlayback.IsChecked != true && CurrentFrame == _document.Frames.Count - 1)
                _frames.SelectedIndex = 0;
            _playClock.Restart();
            _nextFrameAt = _document.Frames[CurrentFrame].DelayMs / _previewRate;
            _playback.Interval = TimeSpan.FromMilliseconds(10);
            _playback.Start();
            UpdatePlaybackButton();
        }

        private void StopPlayback()
        {
            if (!_playback.IsEnabled) return;
            _playback.Stop();
            UpdatePlaybackButton();
        }

        private void AdvancePlayback()
        {
            if (_document is null) return;
            var index = CurrentFrame;
            var elapsed = _playClock.Elapsed.TotalMilliseconds;
            while (elapsed >= _nextFrameAt)
            {
                if (index == _document.Frames.Count - 1 && _loopPlayback.IsChecked != true)
                {
                    StopPlayback();
                    break;
                }

                if (_skipLateFrames.IsChecked != true && !_frameLoad.IsCompleted) return;
                index = (index + 1) % _document.Frames.Count;
                var delay = _document.Frames[index].DelayMs / _previewRate;
                if (_skipLateFrames.IsChecked != true)
                {
                    _nextFrameAt = elapsed + delay;
                    break;
                }

                _nextFrameAt += delay;
            }

            if (index != CurrentFrame) _frames.SelectedIndex = index;
        }
    }
}
