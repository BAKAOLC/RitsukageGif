using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class AnimationEditorWindow
    {
        internal Task ActiveOperation { get; private set; } = Task.CompletedTask;

        private void ReleaseDocument(AnimationEditDocument? document)
        {
            if (document is not null) _documentCleanup = Task.WhenAll(_documentCleanup, Task.Run(document.Dispose));
        }

        private async Task CancelOperationAsync()
        {
            if (_operation is not { IsCancellationRequested: false } operation) return;
            _cancel.IsEnabled = false;
            SetStatus("Cancelling");
            await operation.CancelAsync();
        }

        private Action<int, int> BeginLoadProgress(string key)
        {
            var operation = _operation!;
            _transportControls.IsVisible = false;
            _loadProgress.Value = 0;
            _loadProgress.IsIndeterminate = true;
            _loadProgress.IsVisible = true;
            SetStatus(key, 0);
            var nextUpdate = 0L;
            return (done, total) =>
            {
                var now = Environment.TickCount64;
                if (now < nextUpdate && done != total) return;
                nextUpdate = now + 80;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_operation != operation || operation.IsCancellationRequested) return;
                    _loadProgress.IsIndeterminate = total == 0;
                    if (total > 0) _loadProgress.Value = done / (double)total;
                    SetStatus(key, done);
                });
            };
        }

        private async Task RunAsync(Func<CancellationToken, Task> action, [CallerMemberName] string operation = "",
            CancellationToken callerToken = default)
        {
            if (_languageClosed || _operation is not null) return;
            CrashRecoverySession.Current?.MarkOperation($"Animation editor: {operation}");
            var started = Stopwatch.GetTimestamp();
            Logger.ZLogInformation($"Animation editor operation started. Operation={operation}");
            StopPlayback();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _lifetime.Token);
            _operation = cancellation;
            _editing.IsEnabled = false;
            _cancel.IsEnabled = true;
            _cancel.IsVisible = true;
            SetStatus("AnimationWorking");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ActiveOperation = completion.Task;
            try
            {
                await _frameLoad.WaitAsync(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                await action(cancellation.Token);
                var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Logger.ZLogInformation(
                    $"Animation editor operation completed. Operation={operation} ElapsedMs={elapsed} FrameCount={_document?.Frames.Count ?? 0}");
            }
            catch (OperationCanceledException)
            {
                Logger.ZLogInformation($"Animation editor operation canceled. Operation={operation}");
                SetStatus("Cancelled");
            }
            catch (Exception exception)
            {
                Logger.ZLogError(exception, $"Animation editor operation failed. Operation={operation}");
                SetStatusError(exception.Message);
            }
            finally
            {
                CrashRecoverySession.Current?.MarkOperation("Animation editor idle");
                _operation = null;
                _editing.IsEnabled = true;
                _cancel.IsVisible = false;
                _loadProgress.IsVisible = false;
                _loadProgress.IsIndeterminate = false;
                _transportControls.IsVisible = true;
                completion.SetResult();
            }
        }

        private Task MutateAsync(Action<AnimationEditDocument> action, Action? afterRefresh = null,
            [CallerMemberName] string operation = "")
        {
            return RunAsync(async token =>
            {
                if (_document is null) return;
                if (_canvas.HasChanges)
                {
                    SetStatus("AnimationApplyFirst");
                    return;
                }

                var before = _document.Frames;
                var iterations = _document.Iterations;
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    action(_document);
                }, token);
                if (ReferenceEquals(before, _document.Frames) && iterations == _document.Iterations)
                {
                    UpdateFrameSummary();
                    SetOverview();
                    return;
                }

                _dirty = true;
                Refresh();
                afterRefresh?.Invoke();
            }, operation);
        }

        private Task EditAsync(Action<AnimationEditDocument, CancellationToken> action,
            [CallerMemberName] string operation = "")
        {
            return RunAsync(async token =>
            {
                if (_document is null) return;
                if (_canvas.HasChanges)
                {
                    SetStatus("AnimationApplyFirst");
                    return;
                }

                var before = _document.Frames;
                try
                {
                    await Task.Run(() => action(_document, token), token);
                }
                finally
                {
                    if (!ReferenceEquals(before, _document.Frames))
                    {
                        _dirty = true;
                        Refresh();
                    }
                }
            }, operation);
        }

        private Task UndoAsync()
        {
            if (_canvas.CanUndoDraft)
            {
                _canvas.UndoDraft();
                return Task.CompletedTask;
            }

            return MutateAsync(d => d.Undo());
        }

        private Task RedoAsync()
        {
            if (_canvas.CanRedoDraft)
            {
                _canvas.RedoDraft();
                return Task.CompletedTask;
            }

            return MutateAsync(d => d.Redo());
        }

        private Task MoveFrameAsync(int offset)
        {
            var frames = SelectedFrames();
            if (!HasFrameSelection(frames)) return Task.CompletedTask;
            var primary = Math.Max(0, Array.IndexOf(frames, CurrentFrame));
            return MutateAsync(d => frames = d.MoveSelected(frames, offset), () => SelectEditedFrames(frames, primary));
        }

        private void SelectEditedFrames(int[] indices, int primary = 0)
        {
            var current = indices[primary];
            var selection = new List<int>(indices.Length) { current };
            selection.AddRange(indices.Where(index => index != current));
            _refreshing = true;
            try
            {
                _frames.SelectedItems = selection;
            }
            finally
            {
                _refreshing = false;
            }

            ShowFrame();
            _frames.ScrollIntoView(current);
        }

        private static FilePickerFileType AnimationFiles()
        {
            return new(UiText.Get("AnimationFiles"))
                { Patterns = ["*.gif", "*.webp", "*.apng", "*.png", "*.jpg", "*.jpeg", "*.bmp"] };
        }

        internal async Task OpenPathAsync(string path, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_languageClosed || _operation is not null) return;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            token = lifetime.Token;
            if (await ConfirmDiscardAsync(token)) await LoadAsync(path, callerToken: token);
            token.ThrowIfCancellationRequested();
        }

        private async Task OpenAsync()
        {
            if (!await ConfirmDiscardAsync()) return;
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = UiText.Get("EditorOpen"), FileTypeFilter = [AnimationFiles()],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) await LoadAsync(path);
        }

        private Task LoadAsync(string path, string[]? additional = null, CancellationToken callerToken = default)
        {
            return RunAsync(async token =>
            {
                var report =
                    BeginLoadProgress(additional is null ? "AnimationOpenProgress" : "AnimationImportProgress");
                var loaded = await Task.Run(() => AnimationImportProcess.OpenAsync(path,
                    progress: (done, total) => report(done, additional is null ? total : 0), token: token), token);
                try
                {
                    if (additional is not null)
                    {
                        var offset = loaded.Frames.Count;
                        await Task.Run(() => loaded.Import(additional, offset,
                            (done, total) => report(offset + done, offset + total), token), token);
                    }

                    await _canvas.LoadFrameAsync(loaded.Frames[0].Path, token);
                }
                catch
                {
                    ReleaseDocument(loaded);
                    throw;
                }

                _displayedPath = loaded.Frames[0].Path;
                _thumbnailCache.Clear();
                ReleaseDocument(_document);
                _document = loaded;
                _path = additional is null ? path : null;
                _dirty = additional is not null;
                _displayedFrame = 0;
                _canvas.Fit();
                Refresh(0);
            }, callerToken: callerToken);
        }

        private async Task NewAsync()
        {
            if (!await ConfirmDiscardAsync()) return;
            var width = Value(_width);
            var height = Value(_height);
            var delay = Value(_delay);
            await RunAsync(async token =>
            {
                var document = await Task.Run(() => AnimationEditDocument.Create(width, height, delay), token);
                try
                {
                    await _canvas.LoadFrameAsync(document.Frames[0].Path, token);
                }
                catch
                {
                    ReleaseDocument(document);
                    throw;
                }

                _displayedPath = document.Frames[0].Path;
                _thumbnailCache.Clear();
                ReleaseDocument(_document);
                _document = document;
                _path = null;
                _dirty = true;
                Refresh(0);
            });
        }

        private async Task ImportAsync()
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
                { Title = UiText.Get("AnimationImport"), AllowMultiple = true, FileTypeFilter = [AnimationFiles()] });
            var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
            if (paths.Length == 0) return;
            await ImportPathsAsync(paths);
        }

        private void HandleDrag(object? sender, DragEventArgs args)
        {
            args.DragEffects = _operation is null && args.DataTransfer.Contains(DataFormat.File)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            args.Handled = true;
        }

        private void HandleDrop(object? sender, DragEventArgs args)
        {
            _ = HandleDropAsync(args);
        }

        private async Task HandleDropAsync(DragEventArgs args)
        {
            args.Handled = true;
            if (_operation is not null || args.DataTransfer.TryGetFiles() is not { } files) return;
            var paths = files.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
            if (paths.Length == 0) return;
            args.DragEffects = DragDropEffects.Copy;
            StopPlayback();
            try
            {
                var onTimeline = _frames.Bounds.Contains(args.GetPosition(_editing));
                var emptyCanvas = !onTimeline && _path is null && !_dirty && !_canvas.HasChanges;
                if (paths.Length > 1 && (_document is null || emptyCanvas))
                    await LoadAsync(paths[0], paths[1..]);
                else if (_document is null || (paths.Length == 1 && !onTimeline))
                    await OpenPathAsync(paths[0]);
                else
                    await ImportPathsAsync(paths);
            }
            catch (OperationCanceledException)
            {
                SetStatus("Cancelled");
            }
            catch (Exception error)
            {
                SetStatusError(error.Message);
            }
        }

        private Task ImportPathsAsync(string[] paths)
        {
            if (_document is not { } document) return LoadAsync(paths[0], paths.Length > 1 ? paths[1..] : null);
            return RunAsync(async token =>
            {
                if (_canvas.HasChanges)
                {
                    SetStatus("AnimationApplyFirst");
                    return;
                }

                var first = CurrentFrame + 1;
                var report = BeginLoadProgress("AnimationImportProgress");
                var count = await Task.Run(() => document.Import(paths, first, report, token), token);
                _dirty = true;
                Refresh(first, count);
            });
        }

        private async Task ExportAsync()
        {
            if (_languageClosed || _document is null) return;
            var lifetime = _lifetime.Token;
            try
            {
                if (_canvas.HasChanges)
                {
                    SetStatus("AnimationApplyFirst");
                    return;
                }

                var formats = new[] { "gif", "webp", "apng", "png" };
                var format = formats[Math.Max(0, _format.SelectedIndex)];
                using var file = await StoragePickerAwaiter.WaitAsync(StorageProvider.SaveFilePickerAsync(new()
                {
                    Title = UiText.Get("AnimationExport"),
                    SuggestedFileName =
                        $"{(_path is null ? "animation" : Path.GetFileNameWithoutExtension(_path))}-edited.{format}",
                    DefaultExtension = format, ShowOverwritePrompt = true,
                    FileTypeChoices = [new(format.ToUpperInvariant()) { Patterns = [$"*.{format}"] }],
                }), lifetime);
                if (file?.TryGetLocalPath() is not { } path) return;
                var selectedFrame = CurrentFrame;
                var options = new MediaProcessOptions
                {
                    Format = format, Quality = Value(_exportQuality), Colors = Value(_colors),
                    Lossless = _lossless.IsChecked == true, Dither = _dither.IsChecked == true, Overwrite = true,
                };
                await RunAsync(async token =>
                {
                    if (format == "png") await Task.Run(() => _document.ExportFrame(selectedFrame, path, token), token);
                    else await _document.ExportAsync(path, options, token: token);
                    if (format != "png" || _document.Frames.Count == 1)
                    {
                        _dirty = false;
                        _path = path;
                    }

                    Refresh();
                    SetStatus("AnimationExported", path);
                }, callerToken: lifetime);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }

        private async Task<bool> ConfirmDiscardAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!_dirty && !_canvas.HasChanges) return true;
            var dialog = new Window
            {
                [!TitleProperty] = LiveText.Resource("AnimationEditorTitle"),
                Width = 390,
                SizeToContent = SizeToContent.Height,
                CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            var panel = new StackPanel { Margin = new(16), Spacing = 12 };
            panel.Children.Add(new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource("AnimationUnsaved"),
                TextWrapping = TextWrapping.Wrap,
            });
            var buttons = new StackPanel
                { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            var discard = new Button { [!ContentProperty] = LiveText.Resource("EditorDiscard") };
            var cancel = new Button { [!ContentProperty] = LiveText.Resource("EditorCancel") };
            discard.Click += (_, _) => dialog.Close(true);
            cancel.Click += (_, _) => dialog.Close(false);
            buttons.Children.Add(discard);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            await using var cancellation = token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(false)));
            var discardChanges = await dialog.ShowDialog<bool>(this);
            token.ThrowIfCancellationRequested();
            return discardChanges;
        }

        internal async Task<bool> RequestCloseAsync()
        {
            if (_allowClose) return true;
            if (_confirming) return false;
            Logger.ZLogInformation(
                $"Animation editor close requested. ActiveOperation={_operation is not null} UnsavedChanges={_dirty || _canvas.HasChanges}");
            _confirming = true;
            try
            {
                await CancelOperationAsync();
                await ActiveOperation;
                await _frameLoad;
                if (!await ConfirmDiscardAsync())
                {
                    Logger.ZLogInformation($"Animation editor close canceled by user.");
                    return false;
                }

                _allowClose = true;
                Close();
                await _documentCleanup;
                return true;
            }
            catch (Exception error)
            {
                Logger.ZLogError(error, $"Animation editor close failed.");
                throw;
            }
            finally
            {
                _confirming = false;
            }
        }

        private void OnClosing(object? sender, WindowClosingEventArgs args)
        {
            if (_allowClose) return;
            args.Cancel = true;
            _ = CloseFromEventAsync();
        }

        private async Task CloseFromEventAsync()
        {
            try
            {
                await RequestCloseAsync();
            }
            catch (Exception error)
            {
                _status.Text = error.Message;
            }
        }
    }
}
