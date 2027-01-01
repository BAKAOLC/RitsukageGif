using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow : Window
    {
        private static readonly ILogger Logger = LogHub.GetLogger("Desktop.ImageEditor");

        private readonly Grid _editorRoot = new()
            { RowDefinitions = new("Auto,*,Auto"), ColumnDefinitions = new("Auto,*,Auto") };

        private readonly TextBlock _imageDimensions = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Grid _imageLayer;
        private readonly AnnotationPreferences _initialPreferences;
        private readonly CancellationTokenSource _lifetime = new();

        private readonly Func<Window, ScreenshotResult, CancellationToken, Task<bool>> _output;

        private readonly TextBlock _pointerLocation = new()
            { VerticalAlignment = VerticalAlignment.Center, Foreground = AppTheme.Muted, MinWidth = 96 };

        private readonly SemaphoreSlim _previewGate = new(1, 1);
        private readonly SimulatedWheelInput _simulatedWheel;

        private readonly TextBlock _status = new()
        {
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };

        private readonly ImageViewport _viewport;

        private readonly TextBlock _zoom = new()
        {
            Width = 66, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
        };

        private ImageEditorCanvas _canvas;
        private bool _closed;
        private CapturedFrame? _hdrSource;
        private ScreenshotTool _lastDrawingTool = ScreenshotTool.Brush;
        private bool _outputBusy;
        private long _previewVersion;
        private CancellationTokenSource? _previewWork;
        private PixelRect _sourceBounds;
        private byte[] _sourcePixels;
        private byte[] _sourcePng;
        private ScreenshotAnnotationSurface _surface;
        private ScreenshotToolbar _toolbar;

        internal ImageEditorWindow(PinnedImageContent? image,
            AnnotationPreferences preferences, IReadOnlyList<SelectionCommandDefinition> bindings,
            Func<Window, ScreenshotResult, CancellationToken, Task<bool>> output)
        {
            _simulatedWheel = new(this);
            _empty = image is null;
            image ??= BlankImage(1, 1, CancellationToken.None);
            _sourceBounds = new(0, 0, image.Width, image.Height);
            _sourcePng = image.Hdr is null ? image.Png : image.SdrPng ?? image.Png;
            _sourcePixels = image.Pixels;
            _hdrSource = image.Hdr;
            _output = output;
            EditorWindowLayout.Initialize(this);
            Topmost = true;
            Background = AppTheme.Workspace;
            Foreground = AppTheme.Ink;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Bind(TitleProperty, LiveText.Resource("ImageEditorTitle"));
            Session.ApplyPreferences(preferences);
            Session.Tool = ScreenshotTool.Select;
            _initialPreferences = Session.CapturePreferences(preferences) with { LastTool = preferences.LastTool };
            Session.RegisterFrame(_sourceBounds, _sourcePixels);
            Session.NotifySelection(_sourceBounds);
            Session.CanOutputHdr = _hdrSource is not null;
            Session.OutputColorMode = OutputColorMode.Sdr;
            _canvas = new(image.Width, image.Height, _sourcePixels);
            _imageLayer = new() { Width = image.Width, Height = image.Height, ClipToBounds = true };
            _imageLayer.Children.Add(_canvas);
            _surface = new(Session, _sourceBounds, 1, args =>
            {
                var point = args.GetPosition(_imageLayer);
                return new((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
            });
            _imageLayer.Children.Add(_surface);
            _viewport = new() { ImageContent = _imageLayer, PixelSize = new(image.Width, image.Height) };
            _toolbar = new(Session, _sourceBounds, 1, bindings, ExecuteCommand, true) { IsDocked = true };
            var body = _editorRoot;
            Grid.SetColumnSpan(_toolbar, 3);
            body.Children.Add(_toolbar);
            Grid.SetRow(_viewport, 1);
            Grid.SetColumn(_viewport, 1);
            body.Children.Add(_viewport);
            BuildInspector();
            var footer = BuildFooter();
            Grid.SetRow(footer, 2);
            Grid.SetColumnSpan(footer, 3);
            body.Children.Add(footer);
            _workspace.Children.Add(_empty ? BuildStartPage() : body);
            Content = _workspace;
            InitializeImageDrop();
            AttachDocumentSession();
            _viewport.ViewChanged += (_, _) => ViewChanged();
            InitializeStripEditing();
            AddHandler(KeyDownEvent, EditorKeyDown, RoutingStrategies.Tunnel);
            AddHandler(KeyUpEvent, (_, args) =>
            {
                Session.ReleasePolylineArrowKey(args.Key);
                if (Session.HandleNumberCaptionKey(args.Key, args.KeyModifiers, false)) args.Handled = true;
            }, RoutingStrategies.Tunnel);
            Deactivated += (_, _) =>
            {
                Session.ReleaseNumberCaptionKey();
                Session.ReleasePolylineArrowKey();
            };
            Opened += (_, _) =>
            {
                UpdateInspectorVisibility();
                InitializeHdrPreview();
                ViewChanged();
            };
            SizeChanged += (_, _) => UpdateInspectorVisibility();
            Closing += EditorClosing;
            Closed += (_, _) => CloseEditor();
            SessionChanged();
            Logger.ZLogInformation(
                $"Static image editor created. Width={image.Width} Height={image.Height} Hdr={_hdrSource is not null}");
        }

        internal Task CleanupCompletion { get; private set; } = Task.CompletedTask;

        internal ScreenshotAnnotationSession Session { get; private set; } = new() { CanScroll = false };

        internal CapturedFrame SourceFrame => new(_sourceBounds.Width, _sourceBounds.Height,
            checked(_sourceBounds.Width * 4), CapturePixelFormat.Bgra8Srgb, _sourcePixels,
            new(false), CaptureAlphaMode.Straight, 0, []);

        internal Func<AnnotationPreferences>? PreferencesProvider { get; init; }
        internal Action<AnnotationPreferences>? PreferencesChanged { get; init; }
        internal Action<bool>? TopmostChanged { get; init; }
        internal string? SourceName { get; set; }
        internal Action<PinnedImageContent, string?>? NewImageRequested { get; init; }
        internal Func<CancellationToken, Task<byte[]>>? PasteImageRequested { get; init; }

        internal Func<Window, byte[], RecognitionMode, bool, CancellationToken, Task>? RecognitionRequested
        {
            get;
            init;
        }

        internal Func<Window, byte[], CancellationToken, Task>? TranslationRequested { get; init; }
        internal Func<long, CancellationToken, Task>? PrivacyRequested { get; set; }

        private bool PanSelected => Session is { Tool: ScreenshotTool.Select, HasSelectedAnnotation: false };

        internal void ConnectServices()
        {
            _servicesConnected = true;
            if (!_serviceSessions.Add(Session)) return;
            Session.ToolbarPreferencesProvider = () => (PreferencesProvider?.Invoke() ?? _initialPreferences).Toolbar;
            Session.ToolbarPreferencesChanged += (toolbar, tools) =>
            {
                if (PreferencesProvider?.Invoke() is not { } current) return;
                PreferencesChanged?.Invoke(current with { Toolbar = current.Toolbar.Merge(toolbar, tools) });
            };
            Session.RecognitionRequested += mode => _ = RunAsync(async () =>
            {
                if (RecognitionRequested is not null)
                    await RecognitionRequested(this, await ComposeSdrAsync(), mode, false, _lifetime.Token);
            });
            Session.TranslationRequested += () => _ = RunAsync(async () =>
            {
                if (TranslationRequested is not null)
                    await TranslationRequested(this, await ComposeSdrAsync(), _lifetime.Token);
            });
            Session.PrivacyDetectionRequested += request => _ = RunAsync(async () =>
            {
                if (PrivacyRequested is { } detect) await detect(request, Session.PrivacyDetectionToken);
            });
        }

        private Border BuildFooter()
        {
            var footer = new Grid
                { ColumnDefinitions = new("Auto,Auto,*,Auto,Auto,Auto,Auto,Auto"), Margin = new(10, 3) };
            Opened += (_, _) => UpdateSourceName();
            _pointerLocation.Margin = new(18, 0);
            Grid.SetColumn(_pointerLocation, 1);
            footer.Children.Add(_pointerLocation);
            var message = new Grid { Children = { _documentName, _status } };
            Grid.SetColumn(message, 2);
            footer.Children.Add(_imageDimensions);
            footer.Children.Add(message);
            UpdateImageDimensions();
            AddZoomButton(footer, 3, "AnimationZoomOut", () => _viewport.SetZoom(_viewport.Zoom / 1.25));
            Grid.SetColumn(_zoom, 4);
            footer.Children.Add(_zoom);
            AddZoomButton(footer, 5, "AnimationZoomIn", () => _viewport.SetZoom(_viewport.Zoom * 1.25));
            AddZoomButton(footer, 6, "AnimationActualSize", _viewport.ActualSize);
            AddZoomButton(footer, 7, "AnimationFit", _viewport.FitToViewport);
            _imageLayer.AddHandler(PointerMovedEvent, (_, args) =>
            {
                var point = args.GetPosition(_imageLayer);
                _pointerLocation.Text = point is { X: >= 0, Y: >= 0 } &&
                                        point.X < _sourceBounds.Width && point.Y < _sourceBounds.Height
                    ? $"{(int)point.X}, {(int)point.Y} px"
                    : null;
            }, RoutingStrategies.Tunnel, true);
            _imageLayer.PointerExited += (_, _) => _pointerLocation.Text = null;
            return new()
            {
                Background = AppTheme.Surface, BorderBrush = AppTheme.Outline, BorderThickness = new(0, 1, 0, 0),
                Child = footer,
            };
        }

        private void UpdateImageDimensions()
        {
            _imageDimensions.Text = $"{_sourceBounds.Width} × {_sourceBounds.Height} px";
            ResetResizeFields();
        }

        private static void AddZoomButton(Grid grid, int column, string key, Action action)
        {
            var button = ScreenshotToolbar.SmallButton(key, action);
            Grid.SetColumn(button, column);
            grid.Children.Add(button);
        }

        private void SessionChanged()
        {
            if (_closed || _documentChanging) return;
            if (IsStripEditing && Session.Tool != ScreenshotTool.Select) SetStripMode(null);
            var pan = PanSelected;
            if (Session.Tool != ScreenshotTool.Select) _lastDrawingTool = Session.Tool;
            _viewport.PanEnabled = pan && !IsStripEditing;
            _surface.IsHitTestVisible = !pan && !IsStripEditing && Session.CanAnnotate;
            _toolbar.RefreshDocument();
            RefreshInspector();
            RefreshDocumentButtons();
            QueuePreview();
        }

        private void ViewChanged()
        {
            _surface.ControlScale = RenderScaling / _viewport.Zoom;
            _zoom.Text = $"{_viewport.Zoom * 100:0.#}%";
            _canvas.SetVisibleRegion(_viewport.ExactVisibleContentRect);
            _stripSurface?.InvalidateVisual();
            PositionStripButton();
            QueuePreview();
        }

        private void SetEditorStatus(string? text)
        {
            _documentName.IsVisible = string.IsNullOrEmpty(text);
            _status.Text = text;
            ToolTip.SetTip(_status, text);
        }

        private void SetEditorError(Exception error)
        {
            Logger.ZLogError(error, $"Static image editor operation failed.");
            if (!_closed) SetEditorStatus(error.Message);
        }

        private void SetNativePreviewVisible(bool visible)
        {
            _canvas.NativePreviewVisible = visible;
            RefreshSurfaceRendering();
        }

        private void RefreshSurfaceRendering()
        {
            _surface.RenderContent = _canvas is { NativePreviewVisible: false, HasPreview: false };
            _surface.InvalidateVisual();
        }

        private async Task RunAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                SetEditorError(error);
            }
        }

        private void CloseEditor()
        {
            if (_closed) return;
            _closed = true;
            _stripPointer?.Capture(null);
            _stripPointer = null;
            _lifetime.Cancel();
            _previewWork?.Cancel();
            StopHdrPreview();
            if (PreferencesProvider?.Invoke() is { } preferences)
            {
                var edited = Session.CapturePreferences(_initialPreferences) with
                {
                    LastTool = _initialPreferences.LastTool,
                };
                var merged = AppSettings.MergeAnnotationChanges(preferences, _initialPreferences, edited);
                if (!ReferenceEquals(merged, preferences)) PreferencesChanged?.Invoke(merged);
            }

            Session.Changed -= SessionChanged;
            Session.TextEditStateChanged -= QueuePreview;
            _modeBinding?.Dispose();
            _toolbar.Dispose();
            _surface.Dispose();
            CleanupCompletion = DisposeDocumentAsync();
            Logger.ZLogInformation($"Static image editor closed.");
        }

        private async Task DisposeDocumentAsync()
        {
            await _previewGate.WaitAsync();
            try
            {
                Session.ClearImagePreviewCache();
                Session.Dispose();
                DisposeDocumentHistory();
                _canvas.Dispose();
                _lifetime.Dispose();
            }
            catch (Exception error)
            {
                Logger.ZLogError(error, $"Static image editor cleanup failed.");
            }
            finally
            {
                _previewGate.Release();
            }
        }

        partial void InitializeHdrPreview();
        partial void QueueHdrPreview();
        partial void StopHdrPreview();
    }
}
