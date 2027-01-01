using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private readonly Grid _workspace = new();
        private CancellationTokenSource? _loading;

        private async Task LoadImageAsync(Func<ImageLoadProgress, CancellationToken, Task<PinnedImageContent>> load,
            string? path = null, ScreenshotResult? screenshot = null, string initialStage = "ImageEditorReading",
            CancellationToken callerToken = default)
        {
            if (_closed || _loading is not null || _outputBusy || callerToken.IsCancellationRequested) return;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, callerToken);
            var token = cancellation.Token;
            var progress = new ImageLoadProgress(initialStage);
            var panel = new LoadingPanel(path, progress, token);
            panel.Cancel.Click += (_, _) => _loading?.Cancel();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
            timer.Tick += (_, _) => panel.Refresh();
            _loading = cancellation;
            try
            {
                SetEditorStatus(null);
                if (_empty) _workspace.Children[0].IsVisible = false;
                _workspace.Children.Add(panel);
                QueueHdrPreview();
                timer.Start();
                var image = await load(progress, token);
                token.ThrowIfCancellationRequested();
                if (_empty) await InstallInitialImageAsync(image, path, screenshot, token);
                else NewImageRequested?.Invoke(image, path);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                timer.Stop();
                _loading = null;
                _workspace.Children.Remove(panel);
                if (_empty) _workspace.Children[0].IsVisible = true;
                QueueHdrPreview();
            }
        }

        private sealed class ImageLoadProgress(string initialStage)
        {
            private readonly Lock _gate = new();
            private (string Stage, int? Percent) _current = (initialStage, null);

            internal (string Stage, int? Percent) Current
            {
                get
                {
                    lock (_gate) return _current;
                }
            }

            private void Report(string stage, int? percentage = null)
            {
                lock (_gate) _current = (stage, percentage);
            }

            internal async Task<PinnedImageContent> ReadFileAsync(string path, CancellationToken token)
            {
                using var resource = await MediaResource.OpenAsync(path, token);
                byte[] bytes;
                await using (var file = new FileStream(resource.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var length = file.Length;
                    if (length > PinnedImageContent.MaximumEncodedBytes)
                        throw new InvalidDataException(UiText.Get("AnimationEditorImageTooLarge"));
                    bytes = GC.AllocateUninitializedArray<byte>((int)length);
                    var offset = 0;
                    while (offset < bytes.Length)
                    {
                        var chunk = Math.Min(512 * 1024, bytes.Length - offset);
                        await file.ReadExactlyAsync(bytes.AsMemory(offset, chunk), token);
                        offset += chunk;
                        Report("ImageEditorReading", (int)(offset * 100L / length));
                    }
                }

                return Decode(bytes, token);
            }

            internal PinnedImageContent Decode(byte[] bytes, CancellationToken token)
            {
                Report("ImageEditorDecoding");
                return PinnedImageContent.DecodeForEditor(bytes, token, percent =>
                {
                    if (percent is >= 0 and <= 100) Report("ImageEditorDecoding", percent);
                    else Report("Processing");
                });
            }
        }

        private sealed class LoadingPanel : Grid
        {
            private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, Height = 5 };
            private readonly TextBlock _label = new() { FontWeight = FontWeight.SemiBold };
            private readonly TextBlock _percentage = new() { Foreground = AppTheme.Muted };
            private readonly ImageLoadProgress _progress;
            private readonly CancellationToken _token;

            internal LoadingPanel(string? path, ImageLoadProgress progress, CancellationToken token)
            {
                _progress = progress;
                _token = token;
                Background = Brushes.Transparent;
                var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
                header.Children.Add(_label);
                SetColumn(_percentage, 1);
                header.Children.Add(_percentage);
                var content = new StackPanel { Spacing = 10, Children = { header } };
                if (path is not null)
                    content.Children.Add(new TextBlock
                    {
                        Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = AppTheme.Muted, FontSize = 12,
                    });
                content.Children.Add(_bar);
                content.Children.Add(Cancel);
                Children.Add(new Border
                {
                    Width = 342, Padding = new(16), Background = AppTheme.Surface, BorderBrush = AppTheme.Outline,
                    BorderThickness = new(1), CornerRadius = new(8), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Child = content,
                });
                Refresh();
            }

            internal Button Cancel { get; } = new()
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                [!ContentProperty] = LiveText.Resource("Cancel"),
            };

            internal void Refresh()
            {
                var (stage, percent) = _progress.Current;
                if (_token.IsCancellationRequested)
                {
                    stage = "Cancelling";
                    percent = null;
                    Cancel.IsEnabled = false;
                }

                _label.Text = UiText.Get(stage);
                _bar.IsIndeterminate = percent is null;
                _percentage.Text = percent is null ? null : $"{percent}%";
                if (percent is { } value) _bar.Value = value;
            }
        }
    }
}
