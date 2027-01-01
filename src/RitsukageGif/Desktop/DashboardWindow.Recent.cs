using System.Buffers.Binary;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace RitsukageGif.Desktop
{
    internal sealed partial class DashboardWindow
    {
        private const int RecentLimit = 20;
        private const int RecentRowHeight = 54;

        private static readonly StringComparer RecentPathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        private static readonly HashSet<string> RecentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".apng", ".mp4", ".webm", ".avif", ".pdf",
        };

        private readonly StackPanel _recentEmpty = new()
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6, IsVisible = false,
        };

        private readonly StackPanel _recentItems = new();

        private readonly CancellationTokenSource _recentLifetime = new();
        private readonly List<string> _recentPending = [];

        private readonly ProgressBar _recentProgress = new()
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Width = 72, Height = 3, IsIndeterminate = true, IsVisible = false,
        };

        private readonly List<RecentRow> _recentRows = [];

        private readonly ScrollViewer _recentScroll = new()
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        private string? _recentDirectory;
        private ContextMenu? _recentMenu;
        private IReadOnlyList<string>? _recentPublished;
        private bool _recentRescan, _readingRecent, _readingThumbnail;

        private bool CanReadRecent => !_recentLifetime.IsCancellationRequested && IsVisible &&
                                      WindowState != WindowState.Minimized &&
                                      _host is { IsSelecting: false, IsBusy: false, IsClosing: false };

        private Grid RecentList()
        {
            _recentScroll.Content = _recentItems;
            _recentScroll.ScrollChanged += (_, _) => StartRecentThumbnails();
            _recentEmpty.Children.Add(Glyph("Folder", 22, AppTheme.Muted));
            _recentEmpty.Children.Add(new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource("DashboardNoRecent"),
                FontSize = 13, Foreground = AppTheme.Muted,
            });
            PropertyChanged += (_, change) =>
            {
                if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty) RefreshRecent();
            };
            return new() { Children = { _recentScroll, _recentEmpty, _recentProgress } };
        }

        private void RefreshRecent(bool force = false)
        {
            if (_recentLifetime.IsCancellationRequested) return;
            var directory = _host.Settings.OutputDirectory;
            if (!RecentPathComparer.Equals(_recentDirectory, directory))
            {
                _recentDirectory = directory;
                _recentPending.Clear();
                UpdateRecentRows([]);
                _recentScroll.Offset = default;
                _recentRescan = true;
            }

            var paths = _host.LastScreenshotOutput?.Paths ?? _host.LastOutputs;
            if (!ReferenceEquals(_recentPublished, paths))
            {
                _recentPublished = paths;
                for (var i = Math.Min(paths.Count, RecentLimit) - 1; i >= 0; i--)
                {
                    var path = paths[i];
                    _recentPending.RemoveAll(previous => RecentPathComparer.Equals(path, previous));
                    _recentPending.Insert(0, path);
                    if (_recentPending.Count > RecentLimit) _recentPending.RemoveAt(RecentLimit);
                }
            }

            if (force && !_readingRecent) _recentRescan = true;
            if (_readingRecent || !CanReadRecent) return;
            if (_recentRescan || _recentPending.Count > 0) _ = ReadRecentAsync(_recentLifetime.Token);
            else StartRecentThumbnails();
        }

        private async Task ReadRecentAsync(CancellationToken token)
        {
            _readingRecent = true;
            _recentProgress.IsVisible = _recentRows.Count == 0;
            _recentEmpty.IsVisible = false;
            try
            {
                while (CanReadRecent && (_recentRescan || _recentPending.Count > 0))
                {
                    var directory = _recentDirectory!;
                    var additions = _recentPending.ToArray();
                    _recentPending.Clear();
                    RecentFile[]? previous = _recentRescan ? null : [.. _recentRows.Select(row => row.File)];
                    _recentRescan = false;
                    var files = await Task.Run(() => ReadRecentFiles(directory, additions, previous, token), token);
                    if (token.IsCancellationRequested || !RecentPathComparer.Equals(directory, _recentDirectory))
                        continue;
                    UpdateRecentRows(files);
                    if (additions.Length != 0) _recentScroll.Offset = default;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) _host.SetStatus(error.Message);
            }
            finally
            {
                _readingRecent = false;
                _recentProgress.IsVisible = false;
                _recentEmpty.IsVisible = _recentRows.Count == 0;
                StartRecentThumbnails();
            }
        }

        private static RecentFile[] ReadRecentFiles(string directory, string[] additions, RecentFile[]? previous,
            CancellationToken token)
        {
            var files = new List<RecentFile>(RecentLimit);
            var seen = new HashSet<string>(RecentPathComparer);
            foreach (var path in additions)
            {
                token.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if (RecentExtensions.Contains(file.Extension) && file.Exists && seen.Add(file.FullName))
                    files.Add(RecentFile.From(file));
            }

            if (previous is not null)
            {
                foreach (var file in previous)
                {
                    if (files.Count == RecentLimit) break;
                    if (seen.Add(file.Path)) files.Add(file);
                }

                return [.. files];
            }

            if (files.Count == RecentLimit) return [.. files];
            var latest = new PriorityQueue<FileInfo, DateTime>(RecentLimit);
            try
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    token.ThrowIfCancellationRequested();
                    if (!RecentExtensions.Contains(file.Extension) || seen.Contains(file.FullName)) continue;
                    if (latest.Count < RecentLimit - files.Count) latest.Enqueue(file, file.LastWriteTimeUtc);
                    else latest.EnqueueDequeue(file, file.LastWriteTimeUtc);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // The output folder is created when the first capture is saved.
            }

            files.AddRange(latest.UnorderedItems.OrderByDescending(item => item.Priority)
                .ThenByDescending(item => item.Element.Name, RecentPathComparer)
                .Select(item => RecentFile.From(item.Element)));
            return [.. files];
        }

        private void UpdateRecentRows(RecentFile[] files)
        {
            if (files.SequenceEqual(_recentRows.Select(row => row.File))) return;
            _recentMenu?.Close();
            var previous = _recentRows.ToDictionary(row => row.File);
            _recentItems.Children.Clear();
            _recentRows.Clear();
            foreach (var file in files)
            {
                if (!previous.Remove(file, out var row)) row = CreateRecentRow(file);
                _recentRows.Add(row);
                _recentItems.Children.Add(row.Control);
            }

            foreach (var row in previous.Values) row.Dispose();
        }

        private RecentRow CreateRecentRow(RecentFile file)
        {
            var capture = CaptureTime(file.Path);
            var name = capture?.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? Path.GetFileName(file.Path);
            var date = capture?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ??
                       file.Modified.ToLocalTime().ToString("MM-dd  HH:mm:ss", CultureInfo.InvariantCulture);
            var size = file.Bytes switch
            {
                >= 1024 * 1024 * 1024 => $"{file.Bytes / 1073741824d:F2} GB",
                >= 1024 * 1024 => $"{file.Bytes / 1048576d:F1} MB",
                _ => $"{(file.Bytes + 1023) / 1024} KB",
            };
            var preview = new Border
            {
                Width = 60, Height = 38, CornerRadius = new(4), ClipToBounds = true,
                BorderThickness = new(0.5), BorderBrush = AppTheme.Outline, Background = AppTheme.SurfaceTint,
                Child = Glyph(file.Icon, 20, AppTheme.Muted), VerticalAlignment = VerticalAlignment.Center,
            };
            var text = new Grid
            {
                ColumnDefinitions = new("60,*,Auto"), RowDefinitions = new("Auto,Auto"),
                ColumnSpacing = 10, RowSpacing = 3, VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRowSpan(preview, 2);
            text.Children.Add(preview);
            Place(text, new TextBlock
            {
                Text = name, FontSize = 13, Foreground = AppTheme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            }, 0, 1);
            var details = Secondary("");
            Place(text, details, 1, 1);
            Place(text, Secondary(date, HorizontalAlignment.Right), 0, 2);
            Place(text, Secondary(size, HorizontalAlignment.Right), 1, 2);
            var open = new Button
            {
                Classes = { "tool" }, Height = RecentRowHeight - 2, Margin = new(0, 1), Padding = new(7, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                CornerRadius = new(6), Content = text,
            };
            AutomationProperties.SetName(open, Path.GetFileName(file.Path));
            open.Click += (_, _) => _ = RunAsync(() => OpenRecentAsync(file));
            var more = new Button
            {
                Classes = { "icon-button" }, Padding = new(0), Width = 28, Height = 28, MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Content = Glyph("More", 18, AppTheme.Muted),
            };
            more.Bind(AutomationProperties.NameProperty, LiveText.Resource("DashboardMoreActions"));
            more.Bind(ToolTip.TipProperty, LiveText.Resource("DashboardMoreActions"));
            more.Click += (_, _) => OpenRecentMenu(more, file, PlacementMode.BottomEdgeAlignedRight);
            Grid.SetColumn(more, 1);
            var row = new Grid
            {
                Height = RecentRowHeight, ColumnDefinitions = new("*,32"), Children = { open, more },
            };
            row.ContextRequested += (sender, args) =>
            {
                args.Handled = true;
                OpenRecentMenu(row, file,
                    args.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedRight);
            };
            var entry = new RecentRow(file, row, open, preview, details);
            details.SizeChanged += (_, args) =>
            {
                if (args.WidthChanged) entry.RefreshDetails();
            };
            entry.RefreshDetails();
            return entry;

            static TextBlock Secondary(string value, HorizontalAlignment alignment = HorizontalAlignment.Stretch)
            {
                return new()
                {
                    Text = value, FontSize = 11.5, Foreground = AppTheme.Muted, HorizontalAlignment = alignment,
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                };
            }
        }

        private static DateTime? CaptureTime(string path)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (stem.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
            if (stem.Length == 52 && stem[19] == '-' && Guid.TryParseExact(stem.AsSpan(20), "N", out _))
                stem = stem[..19];
            return DateTime.TryParseExact(stem,
            [
                "yyyyMMdd-HHmmss-fff", "'Video-'yyyyMMdd-HHmmss-fff", "'Recording-'yyyyMMdd-HHmmss",
                "'RitsukageGif_'yyyy-MM-dd_HH-mm-ss", "'RitsukageCapture_'yyyy-MM-dd_HH-mm-ss",
            ], CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)
                ? stamp
                : null;
        }

        private static bool IsAnimated(string path)
        {
            var extension = Path.GetExtension(path).ToUpperInvariant();
            if (extension is ".GIF" or ".APNG") return true;
            if (extension is not (".WEBP" or ".PNG")) return false;

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (extension == ".WEBP")
                {
                    Span<byte> header = stackalloc byte[21];
                    stream.ReadExactly(header);
                    return header[..4].SequenceEqual("RIFF"u8) && header.Slice(8, 8).SequenceEqual("WEBPVP8X"u8) &&
                           (header[20] & 2) != 0;
                }

                Span<byte> chunk = stackalloc byte[8];
                stream.ReadExactly(chunk);
                ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
                if (!chunk.SequenceEqual(signature)) return false;
                while (stream.ReadAtLeast(chunk, 8, false) == 8)
                {
                    var type = chunk[4..];
                    if (type.SequenceEqual("acTL"u8)) return true;
                    if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8)) break;
                    stream.Position += BinaryPrimitives.ReadUInt32BigEndian(chunk) + 4L;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            return false;
        }

        private Task OpenRecentAsync(RecentFile file)
        {
            return file.Icon switch
            {
                "Video" => _host.OpenDashboardVideoAsync(this, file.Path),
                "Document" => new SystemDocumentLauncher().OpenAsync(file.Path, _recentLifetime.Token),
                "Animation" => _host.DashboardActionAsync(GlobalActionKind.OpenAnimationEditor, path: file.Path),
                _ => _host.DashboardActionAsync(GlobalActionKind.OpenImageEditor, path: file.Path),
            };
        }

        private async Task CopyImageAsync(RecentFile file)
        {
            if (file.Bytes > PinnedImageContent.MaximumEncodedBytes)
                throw new InvalidDataException(UiText.Get("RecordingTooLarge"));
            var token = _recentLifetime.Token;
            var data = await File.ReadAllBytesAsync(file.Path, token);
            var png = file.Extension == "PNG"
                ? data
                : await Task.Run(() => PinnedImageContent.Decode(data, token).Png, token);
            var clipboard = Clipboard ?? throw new InvalidOperationException(UiText.Get("ClipboardFailed"));
            await ClipboardImage.CopyAsync(clipboard, png, token);
        }

        private void OpenRecentMenu(Control target, RecentFile file, PlacementMode placement)
        {
            _recentMenu?.Close();
            var menu = new ContextMenu { Placement = placement, MinWidth = 156 };
            _recentMenu = menu;
            var path = file.Path;
            if (file.Icon != "Document")
                Add("DashboardAction" + file.Icon, () => OpenRecentAsync(file));
            Add("DashboardOpenDefault", () => new SystemDocumentLauncher().OpenAsync(path, _recentLifetime.Token));
            Add("ScreenshotAfterOpenFolder", () => PlatformShell.RevealFileAsync(path));
            menu.Items.Add(new Separator());
            if (file.Icon == "Image") Add("ScreenshotAfterCopyImage", () => CopyImageAsync(file));
            Add("ScreenshotAfterCopyFile", () => _host.CopyFilesAsync([path]));
            Add("ScreenshotAfterCopyPath", async () =>
            {
                var clipboard = Clipboard ?? throw new InvalidOperationException(UiText.Get("ClipboardFailed"));
                await clipboard.SetTextAsync(path);
                await clipboard.FlushAsync();
            });
            menu.Open(target);
            return;

            void Add(string key, Func<Task> action)
            {
                var item = new MenuItem { Header = UiText.Get(key) };
                item.Click += (_, _) => _ = RunAsync(action);
                menu.Items.Add(item);
            }
        }

        private void StartRecentThumbnails()
        {
            if (!_readingThumbnail && !_readingRecent && CanReadRecent) _ = LoadRecentThumbnailsAsync();
        }

        private async Task LoadRecentThumbnailsAsync()
        {
            _readingThumbnail = true;
            try
            {
                while (CanReadRecent && !_readingRecent)
                {
                    var top = _recentScroll.Offset.Y;
                    var index = (int)(top / RecentRowHeight);
                    var end = Math.Min(_recentRows.Count,
                        (int)Math.Ceiling((top + _recentScroll.Viewport.Height) / RecentRowHeight));
                    while (index < end && _recentRows[index].Requested) index++;
                    if (index >= end) return;
                    var row = _recentRows[index];
                    row.Requested = true;
                    var (bitmap, dimensions) = await Task.Run(() => RecentThumbnail(row.File));
                    if (_recentRows.Contains(row))
                        row.Present(bitmap, dimensions);
                    else
                        bitmap?.Dispose();
                }
            }
            finally
            {
                _readingThumbnail = false;
            }
        }

        private static (Bitmap? Preview, (int Width, int Height)? Dimensions) RecentThumbnail(RecentFile file)
        {
            (int Width, int Height)? dimensions = null;
            try
            {
                if (file.Icon == "Video") return (null, NativeVideoReader.TryGetDimensions(file.Path));
                using var codec = SKCodec.Create(file.Path);
                if (codec is null) return default;
                var width = codec.Info.Width;
                var height = codec.Info.Height;
                dimensions = (width, height);
                if (file.Bytes > 12 * 1024 * 1024 || width is <= 0 or > 8192 || height is <= 0 or > 8192)
                    return (null, dimensions);
                var scale = Math.Min(1, Math.Min(120f / width, 76f / height));
                var decoded = codec.GetScaledDimensions(scale);
                if ((long)decoded.Width * decoded.Height > 8 * 1024 * 1024) return (null, dimensions);
                var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var source = new SKBitmap(info);
                if (codec.GetPixels(info, source.GetPixels()) != SKCodecResult.Success) return (null, dimensions);
                var w = Math.Max(1, (int)Math.Round(width * scale));
                var h = Math.Max(1, (int)Math.Round(height * scale));
                using var thumb = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
                if (!source.ScalePixels(thumb, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
                    return (null, dimensions);
                return (new(PixelFormat.Bgra8888, AlphaFormat.Premul, thumb.GetPixels(), new(w, h),
                    new(96, 96), thumb.RowBytes), dimensions);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return (null, dimensions);
            }
        }

        private void DisposeRecent()
        {
            _recentLifetime.Cancel();
            _recentLifetime.Dispose();
            _recentMenu?.Close();
            _recentMenu = null;
            foreach (var row in _recentRows) row.Dispose();
            _recentRows.Clear();
            _recentItems.Children.Clear();
        }

        private sealed record RecentFile(string Path, long Bytes, DateTime Modified, string Extension, string Icon)
        {
            internal static RecentFile From(FileInfo file)
            {
                var extension = file.Extension[1..].ToUpperInvariant();
                var icon = extension switch
                {
                    "MP4" or "WEBM" => "Video",
                    "PDF" => "Document",
                    _ when IsAnimated(file.FullName) => "Animation",
                    _ => "Image",
                };
                return new(file.FullName, file.Length, file.LastWriteTimeUtc, extension, icon);
            }
        }

        private sealed class RecentRow(RecentFile file, Grid control, Button open, Border preview, TextBlock details)
            : IDisposable
        {
            private string? _dimensions;
            public RecentFile File => file;
            public Grid Control => control;
            public bool Requested { get; set; } = file.Icon == "Document";

            public void Dispose()
            {
                if (preview.Child is not Image { Source: Bitmap bitmap } image) return;
                image.Source = null;
                bitmap.Dispose();
            }

            public void Present(Bitmap? bitmap, (int Width, int Height)? dimensions)
            {
                if (bitmap is not null) preview.Child = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                if (dimensions is not { } resolution) return;
                _dimensions = $"{resolution.Width} × {resolution.Height}";
                RefreshDetails();
            }

            public void RefreshDetails()
            {
                var kind = UiText.Get("DashboardKind" + file.Icon);
                var format = $"{kind}  ·  {file.Extension}";
                var full = _dimensions is null ? format : $"{format}  ·  {_dimensions}";
                details.Text = _dimensions is null || details.Bounds.Width >= 206
                    ? full
                    : $"{kind}  ·  {_dimensions}";
                var modified = file.Modified.ToLocalTime()
                    .ToString("yyyy-MM-dd  HH:mm:ss.fff", CultureInfo.InvariantCulture);
                ToolTip.SetTip(open, $"{file.Path}{Environment.NewLine}{full}  ·  {modified}");
            }
        }
    }
}
