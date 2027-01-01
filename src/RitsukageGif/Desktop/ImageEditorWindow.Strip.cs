using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private static readonly IBrush StripFill = new SolidColorBrush(Color.FromArgb(70, 255, 95, 95));
        private static readonly IBrush StripOutline = new SolidColorBrush(Color.FromRgb(255, 95, 95));
        private static readonly Cursor StripArrow = new(StandardCursorType.Arrow);
        private static readonly Cursor StripVertical = new(StandardCursorType.SizeNorthSouth);
        private static readonly Cursor StripHorizontal = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor CropCursor = new(StandardCursorType.Cross);
        private static readonly Cursor CropMove = new(StandardCursorType.SizeAll);
        private static readonly Cursor CropCorner = new(StandardCursorType.TopLeftCorner);
        private static readonly Cursor CropOtherCorner = new(StandardCursorType.TopRightCorner);
        private static readonly IBrush CropShade = new SolidColorBrush(Color.FromArgb(112, 0, 0, 0));
        private readonly ImageEditorStripSelection _cropColumns = new();
        private readonly Button _cropStrip = new() { Padding = new(8, 4), IsVisible = false, Focusable = false };
        private readonly ImageEditorStripSelection _strip = new();
        private readonly Canvas _stripHud = new();
        private Button? _rowsButton, _columnsButton, _topmostButton, _cropButton, _panButton;
        private Pen? _stripPen;
        private double _stripPenScale;
        private IPointer? _stripPointer;
        private ImageEditorStripSurface? _stripSurface;
        private bool IsStripEditing => _strip.Axis is not null;
        private bool IsCropping => _cropColumns.Axis is not null;
        private bool HasStripSelection => _strip.HasSelection && (!IsCropping || _cropColumns.HasSelection);

        private Rect EditBounds => IsCropping
            ? _strip.Bounds(_sourceBounds).Intersect(_cropColumns.Bounds(_sourceBounds))
            : _strip.Bounds(_sourceBounds);

        private bool RequiresSdrEditorPreview => Session.IsEditingText || IsStripEditing || _loading is not null;

        private void InitializeStripEditing()
        {
            _cropStrip.Bind(ContentProperty, LiveText.Resource("ImageEditorStripCrop"));
            _cropStrip.Click += (_, _) => _ = RunAsync(ApplyStripAsync);
            _stripHud.Children.Add(_cropStrip);
            Grid.SetRow(_stripHud, 1);
            Grid.SetColumn(_stripHud, 1);
            _editorRoot.Children.Add(_stripHud);
            AddHandler(PointerPressedEvent, StripPressed, RoutingStrategies.Tunnel);
            AddHandler(PointerMovedEvent, StripMoved, RoutingStrategies.Tunnel);
            AddHandler(PointerReleasedEvent, StripReleased, RoutingStrategies.Tunnel);
            AttachStripSurface();
            AddDocumentButtons();
        }

        private void AttachStripSurface()
        {
            _stripSurface = new(RenderStrip)
            {
                Width = _sourceBounds.Width, Height = _sourceBounds.Height, IsHitTestVisible = IsStripEditing,
            };
            _stripSurface.PointerCaptureLost += (_, _) =>
            {
                _stripPointer = null;
                _strip.FinishDrag();
                if (IsCropping) _cropColumns.FinishDrag();
                if (!_closed) PositionStripButton();
            };
            _imageLayer.Children.Add(_stripSurface);
        }

        private void AddDocumentButtons()
        {
            _panButton = ScreenshotToolbar.SmallButton("AnimationPan", () =>
            {
                SetStripMode(null);
                if (Session.HasSelectedAnnotation) Session.ClearAnnotationSelection();
                Session.Tool = ScreenshotTool.Select;
            });
            _cropButton = ScreenshotToolbar.SmallButton("AnimationCrop", () =>
                SetStripMode(IsCropping ? null : ImageStripAxis.Rows, !IsCropping));
            _rowsButton =
                ScreenshotToolbar.SmallButton("ImageEditorDeleteRows", () => ToggleStrip(ImageStripAxis.Rows));
            _columnsButton =
                ScreenshotToolbar.SmallButton("ImageEditorDeleteColumns", () => ToggleStrip(ImageStripAxis.Columns));
            _topmostButton = ScreenshotToolbar.SmallButton("PinnedImageTopmost", () =>
            {
                ApplyTopmostPreference(!Topmost);
                TopmostChanged?.Invoke(Topmost);
            }, ToolbarIcon.GetDefinition("ScreenshotPin"));
            BuildDocumentToolbar(_panButton, _cropButton, _rowsButton, _columnsButton, _topmostButton);
            RefreshDocumentButtons();
        }

        internal void ApplyTopmostPreference(bool topmost)
        {
            Topmost = topmost;
            RefreshDocumentButtons();
        }

        private void RefreshDocumentButtons()
        {
            if (_rowsButton is not { } rows || _columnsButton is not { } columns ||
                _topmostButton is not { } topmost || _cropButton is not { } crop || _panButton is not { } pan) return;
            pan.IsEnabled = crop.IsEnabled = rows.IsEnabled = columns.IsEnabled =
                !_outputBusy && !Session.IsBusy && !_documentChanging;
            SetDocumentButtonState(pan, !IsStripEditing && PanSelected);
            SetDocumentButtonState(crop, IsCropping);
            SetDocumentButtonState(rows, !IsCropping && _strip.Axis == ImageStripAxis.Rows);
            SetDocumentButtonState(columns, _strip.Axis == ImageStripAxis.Columns);
            SetDocumentButtonState(topmost, Topmost);
            RefreshContext();
        }

        private static void SetDocumentButtonState(Button button, bool active)
        {
            button.Background = active ? AppTheme.Accent : Brushes.Transparent;
            button.Foreground = active ? Brushes.White : AppTheme.Ink;
            button.Classes.Set("active-tool", active);
            button.Classes.Set("primary", active);
        }

        private void ToggleStrip(ImageStripAxis axis)
        {
            if (_outputBusy || Session.IsBusy || _documentChanging) return;
            SetStripMode(!IsCropping && _strip.Axis == axis ? null : axis);
        }

        private void SetStripMode(ImageStripAxis? axis, bool crop = false)
        {
            _stripPointer?.Capture(null);
            _stripPointer = null;
            if (axis is not null)
            {
                if (Session.HasSelectedAnnotation) Session.ClearAnnotationSelection();
                Session.Tool = ScreenshotTool.Select;
            }

            _strip.Activate(axis);
            _cropColumns.Activate(crop ? ImageStripAxis.Columns : null);
            _stripPen = null;
            if (_stripSurface is { } surface)
            {
                surface.IsHitTestVisible = axis is not null;
                surface.Cursor = crop ? CropCursor : StripArrow;
                surface.InvalidateVisual();
            }

            _cropStrip.IsVisible = false;
            _viewport.PanEnabled = axis is null && Session.Tool == ScreenshotTool.Select;
            _surface.IsHitTestVisible = axis is null && Session.Tool != ScreenshotTool.Select && Session.CanAnnotate;
            RefreshDocumentButtons();
            QueueHdrPreview();
        }

        private bool IsViewportEvent(PointerEventArgs args)
        {
            return args.Source is Visual source &&
                   !source.GetVisualAncestors().Any(ancestor => ancestor is ScrollBar) &&
                   (ReferenceEquals(source, _viewport) || source.GetVisualAncestors().Contains(_viewport));
        }

        private void StripPressed(object? sender, PointerPressedEventArgs args)
        {
            if (!IsStripEditing || _documentChanging || _outputBusy || !IsViewportEvent(args)) return;
            var properties = args.GetCurrentPoint(this).Properties;
            if (properties.IsRightButtonPressed)
            {
                args.Handled = true;
                SetStripMode(null);
                return;
            }

            if (!properties.IsLeftButtonPressed) return;
            if (args.ClickCount == 2)
            {
                if (IsCropping && HasStripSelection && EditBounds.Contains(args.GetPosition(_imageLayer)))
                    _ = RunAsync(ApplyStripAsync);
                args.Handled = true;
                return;
            }

            var point = args.GetPosition(_imageLayer);
            if (!new Rect(new(_sourceBounds.Width, _sourceBounds.Height)).Contains(point)) return;
            args.Handled = true;
            var scale = RenderScaling / _viewport.Zoom;
            if (IsCropping)
            {
                if (!HasStripSelection || !EditBounds.Inflate(6 * scale).Contains(point))
                {
                    _strip.Activate(ImageStripAxis.Rows);
                    _cropColumns.Activate(ImageStripAxis.Columns);
                }

                var resizeX = _cropColumns.CursorAt(point, scale) == StandardCursorType.SizeWestEast;
                var resizeY = _strip.CursorAt(point, scale) == StandardCursorType.SizeNorthSouth;
                if (resizeX || !resizeY) _cropColumns.Begin(point, _sourceBounds, scale);
                if (resizeY || !resizeX) _strip.Begin(point, _sourceBounds, scale);
            }
            else
            {
                _strip.Begin(point, _sourceBounds, scale);
            }

            _stripPointer = args.Pointer;
            args.Pointer.Capture(_stripSurface);
            _cropStrip.IsVisible = false;
            _stripSurface?.InvalidateVisual();
        }

        private void StripMoved(object? sender, PointerEventArgs args)
        {
            if (!IsStripEditing || _documentChanging || !IsViewportEvent(args)) return;
            var point = args.GetPosition(_imageLayer);
            if (_stripPointer is not null)
            {
                args.Handled = true;
                _strip.Move(point, _sourceBounds);
                if (IsCropping) _cropColumns.Move(point, _sourceBounds);
                _stripSurface?.InvalidateVisual();
                RefreshSelectionSize();
            }

            if (_stripSurface is not { } surface) return;
            if (IsCropping)
            {
                var scale = RenderScaling / _viewport.Zoom;
                var bounds = EditBounds;
                if (!HasStripSelection || !bounds.Inflate(6 * scale).Contains(point))
                {
                    surface.Cursor = CropCursor;
                    return;
                }

                var x = _cropColumns.CursorAt(point, scale) == StandardCursorType.SizeWestEast;
                var y = _strip.CursorAt(point, scale) == StandardCursorType.SizeNorthSouth;
                surface.Cursor = (x, y) switch
                {
                    (true, true) => point.X < bounds.Center.X == point.Y < bounds.Center.Y
                        ? CropCorner
                        : CropOtherCorner,
                    (true, false) => StripHorizontal,
                    (false, true) => StripVertical,
                    _ => CropMove,
                };
            }
            else
            {
                surface.Cursor = _strip.CursorAt(point, RenderScaling / _viewport.Zoom) switch
                {
                    StandardCursorType.SizeNorthSouth => StripVertical,
                    StandardCursorType.SizeWestEast => StripHorizontal,
                    _ => StripArrow,
                };
            }
        }

        private void StripReleased(object? sender, PointerReleasedEventArgs args)
        {
            if (_stripPointer is null || args.InitialPressMouseButton != MouseButton.Left) return;
            args.Handled = true;
            var point = args.GetPosition(_imageLayer);
            _strip.EndDrag(point, _sourceBounds);
            if (IsCropping) _cropColumns.EndDrag(point, _sourceBounds);
            var pointer = _stripPointer;
            _stripPointer = null;
            pointer.Capture(null);
            _stripSurface?.InvalidateVisual();
            PositionStripButton();
        }

        private void RenderStrip(DrawingContext context)
        {
            if (!IsStripEditing || !HasStripSelection) return;
            var scale = RenderScaling / _viewport.Zoom;
            if (_stripPen is null || !_stripPenScale.Equals(scale))
            {
                _stripPenScale = scale;
                _stripPen = IsCropping ? new(AppTheme.Accent, scale) : new(StripOutline, scale, DashStyle.Dash);
            }

            var bounds = EditBounds;
            if (!IsCropping)
            {
                context.DrawRectangle(StripFill, _stripPen, bounds);
                return;
            }

            context.FillRectangle(CropShade, new(0, 0, _sourceBounds.Width, bounds.Top));
            context.FillRectangle(CropShade,
                new(0, bounds.Bottom, _sourceBounds.Width, _sourceBounds.Height - bounds.Bottom));
            context.FillRectangle(CropShade, new(0, bounds.Top, bounds.Left, bounds.Height));
            context.FillRectangle(CropShade,
                new(bounds.Right, bounds.Top, _sourceBounds.Width - bounds.Right, bounds.Height));
            context.DrawRectangle(null, _stripPen, bounds);
            foreach (var corner in new[] { bounds.TopLeft, bounds.TopRight, bounds.BottomLeft, bounds.BottomRight })
                context.DrawEllipse(Brushes.White, _stripPen, corner, 3 * scale, 3 * scale);
        }

        private void PositionStripButton()
        {
            RefreshSelectionSize();
            if (_strip.Axis is not { } axis || !HasStripSelection || _strip.IsDragging || _cropColumns.IsDragging ||
                _documentChanging)
            {
                _cropStrip.IsVisible = false;
                return;
            }

            var band = EditBounds;
            var a = _imageLayer.TranslatePoint(band.TopLeft, _stripHud);
            var b = _imageLayer.TranslatePoint(band.BottomRight, _stripHud);
            var viewport = new Rect(_stripHud.Bounds.Size);
            if (a is null || b is null || viewport.Width <= 0 || viewport.Height <= 0) return;
            var visualBand = new Rect(a.Value, b.Value);
            _cropStrip.IsVisible = visualBand.Intersects(viewport);
            if (!_cropStrip.IsVisible) return;
            _cropStrip.Measure(Size.Infinity);
            var placed = ImageEditorStripPlacement.Place(visualBand, viewport, _cropStrip.DesiredSize, axis);
            Canvas.SetLeft(_cropStrip, placed.X);
            Canvas.SetTop(_cropStrip, placed.Y);
            var extent = axis == ImageStripAxis.Rows ? _sourceBounds.Height : _sourceBounds.Width;
            _cropStrip.IsEnabled = !_outputBusy && (IsCropping
                ? _cropColumns.PixelCount < _sourceBounds.Width || _strip.PixelCount < _sourceBounds.Height
                : _strip.PixelCount > 0 && _strip.PixelCount < extent);
        }
    }
}
