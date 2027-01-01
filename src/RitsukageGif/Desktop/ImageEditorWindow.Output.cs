using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private bool _allowClose, _confirming;
        private bool HasEdits => Session.HasAnnotations || _documentUndo.Count != 0 || _originalHistoryTrimmed;

        private void EditorClosing(object? sender, WindowClosingEventArgs args)
        {
            if (_allowClose) return;
            _loading?.Cancel();
            Session.CommitTextEdit();
            if (!_outputBusy && !_confirming && !HasEdits) return;
            args.Cancel = true;
            _ = RunAsync(RequestCloseAsync);
        }

        internal async Task<bool> RequestCloseAsync()
        {
            if (_closed || _allowClose) return true;
            if (_outputBusy || _confirming) return false;
            _confirming = true;
            try
            {
                if (_loading is { } loading) await loading.CancelAsync();
                Session.CommitTextEdit();
                if (HasEdits)
                {
                    var dialog = new Window
                    {
                        [!TitleProperty] = LiveText.Resource("ImageEditorTitle"),
                        Width = 390, CanResize = false, SizeToContent = SizeToContent.Height,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    };
                    var buttons = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                    };
                    foreach (var (key, result) in new[]
                                 { ("EditorSave", 1), ("EditorDiscard", 2), ("EditorCancel", 0) })
                    {
                        var button = new Button { [!ContentProperty] = LiveText.Resource(key), IsCancel = result == 0 };
                        if (result == 1) button.Classes.Add("primary");
                        button.Click += (_, _) => dialog.Close(result);
                        buttons.Children.Add(button);
                    }

                    dialog.Content = new StackPanel
                    {
                        Margin = new(16), Spacing = 16,
                        Children =
                        {
                            new TextBlock
                            {
                                [!TextBlock.TextProperty] = LiveText.Resource("EditorUnsaved"),
                                TextWrapping = TextWrapping.Wrap,
                            },
                            buttons,
                        },
                    };
                    var answer = await dialog.ShowDialog<int>(this);
                    if (answer == 1)
                    {
                        await CompleteAsync(ScreenshotOutputAction.Save);
                        return _closed;
                    }

                    if (answer != 2) return false;
                }

                _allowClose = true;
                Close();
                return true;
            }
            finally
            {
                _confirming = false;
            }
        }

        private async Task<byte[]> ComposeSdrAsync()
        {
            await _previewGate.WaitAsync(_lifetime.Token);
            try
            {
                return await Session.ComposeAsync(_sourceBounds, _sourcePng, _lifetime.Token);
            }
            finally
            {
                _previewGate.Release();
            }
        }

        private async Task<ScreenshotResult> ComposeResultAsync(ScreenshotOutputAction action,
            CancellationToken token)
        {
            await _previewGate.WaitAsync(token);
            try
            {
                var png = await Session.ComposeAsync(_sourceBounds, _sourcePng, token);
                var hdr = _hdrSource;
                if (hdr is not null && Session.HasAnnotations)
                    hdr = await Session.ComposeHdrAsync(_sourceBounds, hdr, token: token);
                return new(png, action, hdr)
                {
                    ColorMode = Session.OutputColorMode, CaptureScaling = 1,
                };
            }
            finally
            {
                _previewGate.Release();
            }
        }

        private async Task CompleteAsync(ScreenshotOutputAction action)
        {
            if (_closed || _outputBusy) return;
            _outputBusy = true;
            Session.SetExportState(true);
            try
            {
                var result = await ComposeResultAsync(action, _lifetime.Token);
                if (await _output(this, result, _lifetime.Token) && !_closed)
                {
                    _allowClose = true;
                    Close();
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                SetEditorError(error);
            }
            finally
            {
                _outputBusy = false;
                if (!_closed) Session.SetExportState(false);
            }
        }
    }
}
