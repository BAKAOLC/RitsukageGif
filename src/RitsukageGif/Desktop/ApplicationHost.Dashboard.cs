using System.Globalization;
using Avalonia;
using Avalonia.Controls;

namespace RitsukageGif.Desktop
{
    public sealed partial class ApplicationHost
    {
        internal PixelRect? DashboardLastRegion => _lastScreenshotSelection?.Region;
        internal bool DashboardShortcutsEnabled => !_globalShortcutsSuspended;
        internal bool DashboardCanCapture => CanTakeScreenshot && !IsBusy;

        internal Task DashboardActionAsync(GlobalActionKind kind, int delay = 0, string path = "")
        {
            var binding = new GlobalActionBinding { Kind = kind, Parameter = path };
            if (delay > 0) binding.Arguments["delay"] = delay.ToString(CultureInfo.InvariantCulture);
            return ExecuteActionAsync(binding);
        }

        internal void ShowDashboardPins()
        {
            _pinnedImages.OpenGroupManager();
        }

        internal async Task ShowDashboardTranslationAsync()
        {
            var task = TranslationWindow.ShowAsync(_services.Context, "", Settings.Translation with { },
                false, _hostCancellation.Token);
            _translationTasks.Add(task);
            try
            {
                await task;
            }
            finally
            {
                _translationTasks.Remove(task);
            }
        }

        internal async Task DashboardCaptureAsync(int seconds, WindowTarget? target, PixelRect? region)
        {
            if (!DashboardCanCapture) return;
            var delay = TimeSpan.FromSeconds(seconds);
            if (target is not null)
            {
                await ScreenshotAsync(CaptureSourceKind.Window, target.Client, initialTarget: target,
                    wholeInitialTarget: true, delay: delay);
                return;
            }

            await ScreenshotAsync(CaptureSourceKind.Screen, region, ScreenshotOutputAction.QuickSave,
                true, outputHandler: SaveAsync, delay: delay);
            return;

            Task<bool> SaveAsync(Window? owner, ScreenshotResult result, CancellationToken token)
            {
                return QuickSaveActionScreenshotAsync(owner, result, Settings.OutputDirectory, token);
            }
        }

        internal async Task OpenDashboardVideoAsync(Window owner, string path)
        {
            var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
            var area = screen?.WorkingArea ?? new Avalonia.PixelRect(owner.Position, new PixelSize(1024, 768));
            var viewport = new PixelSize(area.Width * 4 / 5, area.Height * 3 / 4);
            await using var source =
                await RecordingReviewSource.OpenAsync(path, true, viewport, _hostCancellation.Token);
            var scale = Math.Min(viewport.Width / (double)source.OriginalWidth,
                viewport.Height / (double)source.OriginalHeight);
            scale = Math.Min(scale, Math.Max(1, 640 * owner.RenderScaling / source.OriginalWidth));
            var width = (int)Math.Round(scale * source.OriginalWidth);
            var height = (int)Math.Round(scale * source.OriginalHeight);
            var region = new PixelRect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2,
                width, height);
            var fps = source.FrameRate is > 0 and <= 240 ? Math.Max(1, (int)Math.Round(source.FrameRate)) : 30;
            var document = new RecordingReviewDocument([path], true, region, CreateRecordingReviewOutputContext())
            {
                RecordedDuration = TimeSpan.FromSeconds(source.Duration),
                FramesPerSecond = fps,
                AcceptedCaptures = Math.Max(1, (long)Math.Round(source.Duration * fps)),
                Colors = source.IsHdr ? OutputColorMode.Hdr : OutputColorMode.Sdr,
                PublishOutput = (files, _) =>
                {
                    if (files.Count == 0) return;
                    LastOutputs = files;
                    LastPath = files[0];
                    Notify();
                },
            };
            if (await RecordingReviewWindow.ShowAsync(owner, document, _hostCancellation.Token, source) ==
                RecordingReviewResult.Rerecord && !IsClosing)
                await OpenVideoRecorderAsync();
        }
    }
}
