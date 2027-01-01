using Avalonia;
using Avalonia.Controls;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private readonly Button _applyResize = new()
        {
            [!ContentProperty] = LiveText.Resource("AnimationApplyDraft"), Padding = new(9, 4),
            MinHeight = 26, FontSize = 12,
        };

        private readonly CheckBox _lockRatio = new()
        {
            IsChecked = true, [!ContentProperty] = LiveText.Resource("AnimationKeepRatio"), FontSize = 12,
        };

        private readonly CompactNumberInput _resizeHeight = DimensionField("AnimationHeight");
        private readonly CompactNumberInput _resizeWidth = DimensionField("AnimationWidth");
        private bool _syncingSize;

        private static CompactNumberInput DimensionField(string key)
        {
            return new()
            {
                Width = 86, Height = 28, Minimum = 1, Maximum = 131072,
                [!ToolTip.TipProperty] = LiveText.Resource(key),
            };
        }

        private void RevealResize()
        {
            _showInspector = true;
            UpdateInspectorVisibility();
            _resizeWidth.Focus();
        }

        private void ResetResizeFields()
        {
            _syncingSize = true;
            _resizeWidth.Value = _sourceBounds.Width;
            _resizeHeight.Value = _sourceBounds.Height;
            _applyResize.IsEnabled = false;
            _syncingSize = false;
        }

        private void UpdateResizeFields(bool widthChanged)
        {
            if (_syncingSize) return;
            if (_lockRatio.IsChecked == true)
            {
                _syncingSize = true;
                switch (widthChanged)
                {
                    case true when _resizeWidth.TryGetInputValue(out var width):
                        _resizeHeight.Value =
                            Math.Max(1, Math.Round(width * _sourceBounds.Height / _sourceBounds.Width));
                        break;
                    case false when _resizeHeight.TryGetInputValue(out var height):
                        _resizeWidth.Value = Math.Max(1,
                            Math.Round(height * _sourceBounds.Width / _sourceBounds.Height));
                        break;
                }

                _syncingSize = false;
            }

            _applyResize.IsEnabled =
                _resizeWidth.TryGetInputValue(out var w) && _resizeHeight.TryGetInputValue(out var h)
                                                         && (w != _sourceBounds.Width || h != _sourceBounds.Height);
        }

        private Task ResizeImageAsync()
        {
            if (!_resizeWidth.TryGetInputValue(out var w) || !_resizeHeight.TryGetInputValue(out var h))
                return Task.CompletedTask;
            var width = (int)w;
            var height = (int)h;
            if ((long)width * height > (_hdrSource is null ? 128L : 64L) * 1024 * 1024)
                throw new ArgumentException(UiText.Get("AnimationEditorImageTooLarge"));
            return TransformDocumentAsync((png, hdr, token) => new(
                PngImageResampler.Resize(png, width, height, token),
                hdr is null ? null : ScreenshotOutputTransform.ResizeHdr(hdr, width, height, token)));
        }

        private void TransformImage(PinnedImageTransform operation)
        {
            _ = RunAsync(() => TransformDocumentAsync((png, hdr, token) =>
            {
                if (operation is PinnedImageTransform.Grayscale or PinnedImageTransform.Invert)
                {
                    var state = operation == PinnedImageTransform.Grayscale
                        ? default(PinnedColorMatrixState).ToggleGrayscale()
                        : default(PinnedColorMatrixState).Invert();
                    var result = PinnedImageWindow.ProcessOutputSource(png, hdr, state, token);
                    return new(result.Png, result.Hdr);
                }

                var view = default(PinnedViewTransform).Apply(operation);
                return new(PinnedImageWindow.TransformPngCore(png, operation, view, token),
                    hdr is null ? null : OrientHdr(hdr, view, token));
            }));
        }

        private static CapturedFrame OrientHdr(CapturedFrame frame, PinnedViewTransform view, CancellationToken token)
        {
            var width = view.SwapsAxes ? frame.Height : frame.Width;
            var height = view.SwapsAxes ? frame.Width : frame.Height;
            var size = frame.PixelFormat == CapturePixelFormat.Rgba16FloatScRgb ? 8 : 4;
            var stride = checked(width * size);
            var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
            for (var y = 0; y < frame.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = frame.Pixels.Span.Slice(y * frame.Stride, frame.Width * size);
                for (var x = 0; x < frame.Width; x++)
                {
                    var point = view.PixelPosition(x, y, frame.Width, frame.Height);
                    row.Slice(x * size, size).CopyTo(pixels.AsSpan(point.Y * stride + point.X * size));
                }
            }

            var matrix = view.MatrixFor(new(frame.Width, frame.Height));
            var regions = new List<FrameColorRegion>(frame.ColorRegions.Count);
            foreach (var color in frame.ColorRegions)
            {
                var source = color.Region;
                var region = new Rect(source.X, source.Y, source.Width, source.Height).TransformToAABB(matrix);
                regions.Add(color with
                {
                    Region = new((int)region.X, (int)region.Y, (int)region.Width, (int)region.Height),
                });
            }

            return frame with
            {
                Width = width, Height = height, Pixels = pixels, Stride = stride, ColorRegions = regions,
            };
        }
    }
}
