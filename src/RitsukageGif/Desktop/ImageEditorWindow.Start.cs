using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private readonly TextBlock _documentName = new()
        {
            VerticalAlignment = VerticalAlignment.Center, Foreground = AppTheme.Muted,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        private bool _empty;

        private static PinnedImageContent BlankImage(int width, int height, CancellationToken token)
        {
            var pixels = new byte[checked(width * height * 4)];
            var png = PngImageCodec.Encode(new(width, height, 8, 6, pixels, []), token);
            return new(png, width, height, pixels, []);
        }

        private void UpdateSourceName()
        {
            if (_empty) return;
            if (SourceName is { } path)
            {
                _documentName.Text = Path.GetFileName(path);
                ToolTip.SetTip(_documentName, path);
            }
            else
            {
                _documentName.Bind(TextBlock.TextProperty, LiveText.Resource("EditorUntitled"));
            }
        }

        private Border BuildStartPage()
        {
            var open = Entry("EditorOpen", "EditorOpen", OpenImage);
            open.Classes.Add("primary");
            var create = Entry("EditorNew", "EditorNew", () => _ = RunAsync(NewImageAsync));
            var paste = Entry("BuiltinShortcutPinnedPaste", "AnimationAddImage", PasteImage);
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8,
                Children = { open, create, paste },
            };
            return new()
            {
                Padding = new(34, 25), CornerRadius = new(8), BorderBrush = AppTheme.Outline,
                BorderThickness = new(1), Background = AppTheme.Surface,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel
                {
                    Spacing = 16,
                    Children =
                    {
                        new TextBlock
                        {
                            [!TextBlock.TextProperty] = LiveText.Resource("ImageEditorDrop"),
                            FontSize = 17, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center,
                        },
                        actions,
                        new TextBlock
                        {
                            [!TextBlock.TextProperty] = _status[!TextBlock.TextProperty],
                            MaxWidth = 360, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                            Foreground = AppTheme.Muted,
                        },
                    },
                },
            };

            static Button Entry(string key, string icon, Action action)
            {
                var button = new Button { MinWidth = 98, HorizontalContentAlignment = HorizontalAlignment.Center };
                button.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 7,
                    Children =
                    {
                        ToolbarIcon.Create(button, icon),
                        new TextBlock
                        {
                            [!TextBlock.TextProperty] = LiveText.Resource(key),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    },
                };
                button.Click += (_, _) => action();
                return button;
            }
        }

        private void InitializeImageDrop()
        {
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, (_, args) =>
            {
                args.DragEffects = _loading is null && !_outputBusy && args.DataTransfer.Contains(DataFormat.File)
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
                args.Handled = true;
            });
            AddHandler(DragDrop.DropEvent, (sender, args) =>
            {
                args.Handled = true;
                if (args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault()?.TryGetLocalPath() is
                    { } path)
                    _ = OpenPathAsync(path);
            });
        }

        private async Task PickImageAsync()
        {
            var files = await StoragePickerAwaiter.WaitAsync(StorageProvider.OpenFilePickerAsync(new()
            {
                Title = UiText.Get("ImageEditorTitle"), FileTypeFilter = [FilePickerFileTypes.ImageAll],
            }), _lifetime.Token);
            try
            {
                if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await OpenPathAsync(path);
            }
            finally
            {
                StoragePickerAwaiter.DisposeFiles(files);
            }
        }

        internal Task OpenPathAsync(string path, CancellationToken callerToken = default)
        {
            return RunAsync(() => LoadImageAsync((progress, token) =>
                Task.Run(() => progress.ReadFileAsync(path, token), token), path, callerToken: callerToken));
        }

        internal Task OpenScreenshotAsync(ScreenshotResult screenshot, CancellationToken callerToken)
        {
            return RunAsync(() => LoadImageAsync((progress, token) =>
                    Task.Run(() => progress.Decode(screenshot.Png, token), token),
                screenshot: screenshot, initialStage: "ImageEditorDecoding", callerToken: callerToken));
        }

        private async Task InstallInitialImageAsync(PinnedImageContent image, string? path,
            ScreenshotResult? screenshot,
            CancellationToken token)
        {
            var previous = Session;
            var session = previous.CreateImageDocumentSession();
            try
            {
                var view = await PrepareDocumentViewAsync(image, screenshot?.Hdr ?? image.Hdr, session, token);
                if (screenshot is not null) session.OutputColorMode = screenshot.ColorMode;
                DetachDocumentView();
                _serviceSessions.Remove(previous);
                _outputSessions.Remove(previous);
                InstallDocumentView(view);
                previous.Dispose();
            }
            catch
            {
                if (!ReferenceEquals(Session, session)) session.Dispose();
                throw;
            }

            _empty = false;
            SourceName = path;
            UpdateSourceName();
            _workspace.Children[0] = _editorRoot;
            SessionChanged();
        }
    }
}
