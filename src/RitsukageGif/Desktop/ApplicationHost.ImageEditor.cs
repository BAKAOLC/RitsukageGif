using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace RitsukageGif.Desktop
{
    public sealed partial class ApplicationHost
    {
        private readonly HashSet<ImageEditorWindow> _imageEditors = [];
        private Task _imageEditorCleanup = Task.CompletedTask;
        private ScreenshotResult? _pendingImageEdit;

        private async Task ShowImageEditorAsync(string? path = null, CancellationToken token = default)
        {
            if (IsClosing || token.IsCancellationRequested) return;
            var window = ShowImageEditor(null);
            if (string.IsNullOrWhiteSpace(path)) return;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _hostCancellation.Token);
            await window.OpenPathAsync(path, lifetime.Token);
        }

        private Task<bool> EditScreenshotAsync(ScreenshotResult result, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _pendingImageEdit = result;
            return Task.FromResult(true);
        }

        private void ShowPendingImageEditor()
        {
            var pending = _pendingImageEdit;
            _pendingImageEdit = null;
            if (!IsClosing && pending is not null)
                _ = ShowImageEditor(null).OpenScreenshotAsync(pending, _hostCancellation.Token);
        }

        private async Task<byte[]> PasteImageEditorAsync(CancellationToken token)
        {
            return await ((IClipboardAutomationService)this).ReadImageAsync(token)
                   ?? throw new InvalidOperationException(UiText.Get("GlobalActionClipboardEmpty"));
        }

        private ImageEditorWindow ShowImageEditor(PinnedImageContent? image, string? path = null)
        {
            var window = new ImageEditorWindow(image, Settings.Annotation,
                SelectionCommands.SnapshotBindings(), OutputScreenshotAsync)
            {
                SourceName = path,
                NewImageRequested = (newImage, newPath) =>
                {
                    if (!IsClosing) ShowImageEditor(newImage, newPath);
                },
                PasteImageRequested = PasteImageEditorAsync,
                PreferencesProvider = () => Settings.Annotation,
                PreferencesChanged = PersistAnnotationPreferences,
                TopmostChanged = PersistImageEditorTopmost,
                RecognitionRequested = RecognizeEditorImageAsync,
                TranslationRequested = (owner, png, token) => ShowImageTranslationAsync(owner, png, token),
            };
            window.PrivacyRequested = (request, token) =>
                DetectEditorPrivacyAsync(window, window.SourceFrame, request, token);
            window.ConnectServices();
            window.ApplyTopmostPreference(Settings.ImageEditorTopmost);
            if ((Dashboard?.Icon ?? View?.Icon) is { } icon) window.Icon = icon;
            _imageEditors.Add(window);
            window.Closed += (_, _) =>
            {
                _imageEditors.Remove(window);
                var cleanup = window.CleanupCompletion;
                _imageEditorCleanup = _imageEditorCleanup.IsCompletedSuccessfully
                    ? cleanup
                    : Task.WhenAll(_imageEditorCleanup, cleanup);
            };
            WindowActivation.Show(window);
            return window;
        }

        private void PersistImageEditorTopmost(bool topmost)
        {
            var updated = Settings with { ImageEditorTopmost = topmost };
            QueueSettingsSave(updated);
            Settings = updated;
            Notify();
        }

        private async Task RecognizeEditorImageAsync(Window owner, byte[] png, RecognitionMode mode, bool copy,
            CancellationToken token)
        {
            var preferences = Settings.Recognition.Normalize();
            if (mode == RecognitionMode.Text && (copy || !preferences.ShowDialogOnRecognition))
            {
                var recognition = await RecognitionOutput.RecognizeAsync(png, preferences,
                    _pinnedImages.TextRecognitionService, token);
                var text = RecognitionTextFormatter.Format(recognition, preferences);
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException(UiText.Get("RecognitionEmpty"));
                var clipboard = owner.Clipboard ?? throw new InvalidOperationException(UiText.Get("ClipboardFailed"));
                await clipboard.SetTextAsync(text);
                await clipboard.FlushAsync();
                return;
            }

            await RecognitionWindow.ShowAsync(owner, png, mode, preferences: preferences,
                translationPreferences: Settings.Translation, token: token,
                copyFormatChanged: PersistFormulaCopyFormat,
                originalImageVisibilityChanged: PersistRecognitionOriginalImage,
                latexFormatChanged: PersistFormulaLatexFormat,
                imageSaveQuality: () => Settings.ScreenshotSave.Quality,
                copyDirectlyNextTime: () => DisableRecognitionConfirmation(RecognitionConfirmationKind.Screenshot),
                dialogPreferencesChanged: PersistRecognitionDialog);
        }

        private async Task DetectEditorPrivacyAsync(ImageEditorWindow window, CapturedFrame frame,
            long request, CancellationToken token)
        {
            try
            {
                var service = PrivacyDetectionService.ForAnnotations(_pinnedImages.TextRecognitionService,
                    new BarcodeRecognitionService(), Settings.Recognition.LanguageTag);
                var detected = await service.DetectAsync(frame, token);
                token.ThrowIfCancellationRequested();
                if (window.Session.SetPrivacyCandidates(request, detected.Candidates,
                        Settings.Annotation.AutoSelectPrivacyMosaic) && detected.Failures.Count > 0)
                    window.Session.SetPrivacyNotice(string.Join(Environment.NewLine,
                        detected.Failures.Select(failure => failure.Message)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                HostLogger.ZLogWarning(error, $"Static image editor privacy detection failed.");
                window.Session.FailPrivacyDetection(request, error.Message);
            }
        }
    }
}
