using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private readonly TextBlock _breadcrumb = new()
        {
            Foreground = AppTheme.Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            Padding = new(12, 5), Background = AppTheme.Surface, Height = 26,
        };

        private readonly StackPanel _documentTabs = new() { Orientation = Orientation.Horizontal };

        private readonly List<EditorDocument> _documents = [];

        private readonly Grid _fileChangeBar = new()
            { ColumnDefinitions = new("*,Auto,Auto"), Margin = new(8, 3), IsVisible = false };

        private readonly TextBlock _fileChangeText = new()
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 3,
        };

        private readonly DispatcherTimer _fileChanges = new() { Interval = TimeSpan.FromMilliseconds(200) };

        private readonly EditorFileMonitor _fileMonitor = new();
        private readonly Dictionary<EditorDocument, DocumentHeader> _headers = [];

        private readonly ConcurrentDictionary<string, string> _openSources =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly ScrollViewer _tabScroll = new()
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        private bool _checkingFiles, _checkAgain;

        private EditorDocument? _currentDocument;
        private bool _displayedDirty;
        private Task _watchUpdate = Task.CompletedTask;
        private int _watchVersion;

        private StackPanel CreateDocumentHeader()
        {
            var panel = new StackPanel();
            _tabScroll.Content = _documentTabs;
            _tabScroll.PointerWheelChanged += (_, e) =>
            {
                if (e.Delta.Y == 0 || _tabScroll.Extent.Width <= _tabScroll.Viewport.Width) return;
                _tabScroll.Offset = new(_tabScroll.Offset.X - e.Delta.Y * 80, 0);
                e.Handled = true;
            };
            panel.Children.Add(new Border
            {
                Height = 34, Background = AppTheme.Workspace, Child = _tabScroll,
                BorderThickness = new(0, 0, 0, 1), BorderBrush = AppTheme.Outline,
            });
            panel.Children.Add(_breadcrumb);
            _fileChangeBar.Children.Add(_fileChangeText);
            var reload = new Button
                { [!ContentProperty] = LiveText.Resource("EditorReload"), Margin = new(6, 0) };
            reload.Click += async (_, _) => await Guard(async () =>
            {
                if (_currentDocument?.Path is not { } path) return;
                var document = _currentDocument;
                var text = await WithLoadingProgressAsync(Task.Run(() => ReadEditorFile(path)), path);
                if (!Active && !_preparingRun && !_allowClose && _documents.Contains(document))
                    ReloadDocument(document, text);
            });
            var keep = new Button { [!ContentProperty] = LiveText.Resource("EditorKeepLocal") };
            keep.Click += (_, _) =>
            {
                if (_currentDocument is not { } document || Active || _preparingRun) return;
                document.SavedText = document.ObservedText ?? "";
                document.Conflict = false;
                _savedText = document.SavedText;
                UpdateTitle();
            };
            Grid.SetColumn(reload, 1);
            Grid.SetColumn(keep, 2);
            _fileChangeBar.Children.Add(reload);
            _fileChangeBar.Children.Add(keep);
            panel.Children.Add(_fileChangeBar);
            _fileChanges.Tick += async (_, _) =>
            {
                _fileChanges.Stop();
                await Guard(CheckExternalChangesAsync);
            };
            _fileMonitor.Changed += QueueFileCheck;
            Activated += (_, _) =>
            {
                if (!_openSources.IsEmpty) QueueFileCheck();
            };
            return panel;
        }

        private static string ReadEditorFile(string path)
        {
            if (new FileInfo(path).Length > 1024 * 1024) throw new FormatException(UiText.Get("DslTooComplex"));
            var text = File.ReadAllText(path);
            if (text.Length > 1024 * 1024) throw new FormatException(UiText.Get("DslTooComplex"));
            return text;
        }

        internal Task OpenSettingsDocumentAsync(string path)
        {
            return Guard(() => OpenDocumentAsync(path));
        }

        internal Task OpenLocationAsync(string path, CancellationToken token)
        {
            return OpenDocumentAsync(path, true, token: token);
        }

        private async Task OpenDocumentAsync(string path, bool allowFolder = false, int position = 1, int total = 1,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_preparingRun || _allowClose) return;
            path = Path.GetFullPath(path);
            var existing = _documents.FirstOrDefault(d => SameDiagnosticSource(d.Path, path));
            if (existing is not null)
            {
                ActivateDocument(existing);
                return;
            }

            try
            {
                var uiThread = Thread.CurrentThread;
                var document = await WithLoadingProgressAsync(Task.Run(() =>
                {
                    if (allowFolder && Directory.Exists(path)) return null;
                    var loaded = new EditorDocument(path, ReadEditorFile(path));
                    loaded.Buffer.SetOwnerThread(uiThread);
                    return loaded;
                }, token), path, position, total);
                token.ThrowIfCancellationRequested();
                if (_allowClose || _preparingRun) return;
                if (document is null) OpenWorkspace(path);
                else AddDocument(document);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                _status.Text = error.Message;
                Logger.ZLogError(error, $"Script document open failed.");
                throw;
            }
        }

        private void NewDocument()
        {
            AddDocument(new(null, ""));
        }

        private void AddDocument(EditorDocument document)
        {
            var path = document.Path;
            var existing = path is null ? null : _documents.FirstOrDefault(d => SameDiagnosticSource(d.Path, path));
            if (existing is not null)
            {
                ActivateDocument(existing);
                return;
            }

            if (path is not null)
            {
                if (!_savingDocument && _documents is
                    [
                        { Path: null, Buffer: { TextLength: 0, UndoStack: { CanUndo: false, CanRedo: false } } } blank,
                    ])
                    RemoveDocument(blank);
                _openSources[path] = document.SavedText;
            }

            document.Buffer.TextChanged += (_, _) =>
            {
                if (document.Path is { } source) _openSources[source] = document.Buffer.Text;
            };
            _documents.Add(document);
            var header = CreateDocumentTab(document);
            _headers.Add(document, header);
            _documentTabs.Children.Add(header.Tab);
            _openFiles.Children.Add(header.Sidebar);
            SelectDocument(document);
            if (IsVisible) _editor.Focus();
            WatchDocuments();
            Logger.ZLogInformation($"Script document opened. HasFile={path is not null}, Documents={_documents.Count}");
        }

        private void SelectDocument(EditorDocument document)
        {
            if (_currentDocument == document) return;
            StoreDocumentPosition();
            _completion?.Close();
            _currentDocument = document;
            _path = document.Path;
            _savedText = document.SavedText;
            _semantic = null;
            _completionOffset = null;
            _colors.Tokens = [];
            var snapshot = _debugger?.Snapshot;
            _colors.CurrentLine = snapshot is { Paused: true } && SameDiagnosticSource(snapshot.Source, document.Path)
                ? snapshot.Line
                : 0;
            _revision++;
            _analysisDiagnostics = [];
            _breakpoints.Clear();
            _breakpoints.AddRange(document.Breakpoints);
            _editor.Document = document.Buffer;
            _editor.CaretOffset = Math.Min(document.Caret, document.Buffer.TextLength);
            TextEditorScrolling.Restore(_editor, new(document.HorizontalOffset, document.VerticalOffset));
            Dispatcher.UIThread.Post(() =>
            {
                if (_currentDocument != document || _allowClose) return;
                var header = _headers[document];
                header.Tab.BringIntoView();
                header.Sidebar.BringIntoView();
            }, DispatcherPriority.Loaded);
            UpdatePosition();
            UpdateTitle();
            RefreshDiagnostics();
            UpdateBreakpoints();
            _analysis.Stop();
            _analysis.Start();
        }

        private void StoreDocumentPosition()
        {
            if (_currentDocument is not { } document) return;
            document.Caret = _editor.CaretOffset;
            document.HorizontalOffset = _editor.HorizontalOffset;
            document.VerticalOffset = _editor.VerticalOffset;
            document.Breakpoints.Clear();
            document.Breakpoints.AddRange(_breakpoints);
        }

        private void ActivateDocument(EditorDocument document)
        {
            if (_preparingRun) return;
            SelectDocument(document);
            _editor.Focus();
        }

        private string DocumentTitle(EditorDocument document)
        {
            var name = document.Path is null ? UiText.Get("EditorUntitled") : Path.GetFileName(document.Path);
            if (document.Path is null && _documents.Count > 1) name += " " + (_documents.IndexOf(document) + 1);
            return name + (document.Dirty ? " ●" : "") + (document.Conflict ? " !" : "");
        }

        private void UpdateBreadcrumb()
        {
            _breadcrumb.IsVisible = _path is not null;
            if (_path is null) return;
            var relative = _workspacePath is not null ? Path.GetRelativePath(_workspacePath, _path) : _path;
            _breadcrumb.Text = relative.Replace(Path.DirectorySeparatorChar.ToString(), "  ›  ");
            ToolTip.SetTip(_breadcrumb, _path);
        }

        private DocumentHeader CreateDocumentTab(EditorDocument document)
        {
            var title = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, MaxWidth = 180,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var select = DocumentButton(title);
            var close = IconButton("EditorCloseFile", 22, AppTheme.Muted);
            close.Bind(ToolTip.TipProperty, LiveText.Resource("EditorCloseFile"));
            close.Click += async (_, _) => await Guard(() => CloseDocumentAsync(document));
            Grid.SetColumn(close, 1);
            var tab = new Border
            {
                BorderThickness = new(0, 2, 0, 0),
                Child = new Grid
                {
                    ColumnDefinitions = new("Auto,Auto"), Margin = new(0, 0, 5, 0),
                    Children = { select, close },
                },
            };
            tab.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(tab).Properties.IsMiddleButtonPressed) return;
                e.Handled = true;
                await Guard(() => CloseDocumentAsync(document));
            };
            var sidebarTitle = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            var sidebar = DocumentButton(sidebarTitle);
            sidebar.Height = 27;
            sidebar.CornerRadius = new(4);
            return new(tab, title, close, sidebar, sidebarTitle);

            Button DocumentButton(TextBlock text)
            {
                Grid.SetColumn(text, 1);
                var content = new Grid
                {
                    ColumnDefinitions = new("16,*"), ColumnSpacing = 7, VerticalAlignment = VerticalAlignment.Center,
                    Children = { ToolbarIcon("EditorScriptFile", AppTheme.Accent), text },
                };
                var button = new Button
                {
                    Content = content, Classes = { "tool" }, Padding = new(8, 0), MinHeight = 0, CornerRadius = new(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                };
                button.Click += (_, _) => ActivateDocument(document);
                button.ContextRequested += (_, e) =>
                {
                    e.Handled = true;
                    ShowDocumentMenu(button, document);
                };
                return button;
            }
        }

        private void ShowDocumentMenu(Button target, EditorDocument document)
        {
            var menu = new ContextMenu();
            Add("EditorCloseFile", () => CloseDocumentAsync(document), !Active && !_preparingRun);
            Add("EditorCloseOthers", () => CloseDocumentsAsync(document),
                !Active && !_preparingRun && _documents.Count > 1);
            Add("EditorCloseAll", () => CloseDocumentsAsync(null), !Active && !_preparingRun);
            if (document.Path is { } path)
            {
                menu.Items.Add(new Separator());
                Add("ScreenshotAfterCopyPath", async () =>
                {
                    var clipboard = Clipboard ?? throw new InvalidOperationException(UiText.Get("ClipboardFailed"));
                    await clipboard.SetTextAsync(path);
                    await clipboard.FlushAsync();
                });
                Add("ScreenshotAfterOpenFolder", () => PlatformShell.RevealFileAsync(path));
            }

            menu.Open(target);
            return;

            void Add(string key, Func<Task> action, bool enabled = true)
            {
                var item = new MenuItem { Header = UiText.Get(key), IsEnabled = enabled };
                item.Click += async (_, _) => await Guard(action);
                menu.Items.Add(item);
            }
        }

        private void UpdateDocumentHeaders()
        {
            foreach (var (document, header) in _headers)
            {
                var current = document == _currentDocument;
                var name = DocumentTitle(document);
                header.Title.Text = header.SidebarTitle.Text = name;
                header.Title.Foreground = current ? AppTheme.Ink : AppTheme.Muted;
                header.SidebarTitle.Foreground = current ? AppTheme.Accent : AppTheme.Ink;
                header.Tab.Background = current ? AppTheme.Surface : Brushes.Transparent;
                header.Tab.BorderBrush = current ? AppTheme.Accent : Brushes.Transparent;
                header.Sidebar.Background = current ? AppTheme.Surface : Brushes.Transparent;
                ToolTip.SetTip(header.Tab, document.Path);
                ToolTip.SetTip(header.Sidebar, document.Path);
                header.Close.IsEnabled = !Active && !_preparingRun;
            }

            UpdateBreadcrumb();
            _displayedDirty = _currentDocument?.Dirty == true;
            _fileChangeBar.IsVisible = _currentDocument?.Conflict == true;
            _fileChangeBar.IsEnabled = !Active && !_preparingRun;
            _fileChangeText.Text =
                UiText.Get(_currentDocument?.ObservedText is null ? "EditorFileMissing" : "EditorExternalChangeNotice");
        }

        private async Task CloseDocumentsAsync(EditorDocument? keep)
        {
            foreach (var document in _documents.ToArray())
            {
                if (document == keep) continue;
                await CloseDocumentAsync(document);
                if (_documents.Contains(document)) return;
            }
        }

        private async Task CloseDocumentAsync(EditorDocument document)
        {
            if (Active || _preparingRun || _savingDocument) return;
            var selected = _currentDocument;
            if (document.Dirty)
            {
                SelectDocument(document);
                if (!await ConfirmDiscard()) return;
            }

            var index = _documents.IndexOf(document);
            RemoveDocument(document);
            if (_documents.Count == 0)
            {
                NewDocument();
            }
            else
            {
                ActivateDocument(selected is not null && selected != document
                    ? selected
                    : _documents[Math.Min(index, _documents.Count - 1)]);
                UpdateTitle();
            }

            WatchDocuments();
            Logger.ZLogInformation($"Script document closed. Documents={_documents.Count}");
        }

        private void RemoveDocument(EditorDocument document)
        {
            var header = _headers[document];
            _documentTabs.Children.Remove(header.Tab);
            _openFiles.Children.Remove(header.Sidebar);
            _headers.Remove(document);
            _documents.Remove(document);
            if (document.Path is { } path) _openSources.TryRemove(path, out _);
            if (_currentDocument == document) _currentDocument = null;
        }

        private async Task<bool> ConfirmAllDocumentsAsync()
        {
            var selected = _currentDocument;
            foreach (var document in _documents.ToArray())
            {
                if (!document.Dirty) continue;
                SelectDocument(document);
                if (!await ConfirmDiscard()) return false;
            }

            if (selected is not null) SelectDocument(selected);
            return true;
        }

        private void WatchDocuments()
        {
            var previous = _watchUpdate;
            var version = ++_watchVersion;
            _watchUpdate = Guard(async () =>
            {
                await previous;
                if (_allowClose || version != _watchVersion) return;
                var paths = _documents.Select(d => d.Path).OfType<string>().ToArray();
                await Task.Run(() => _fileMonitor.SetPaths(paths));
            });
        }

        private void QueueFileCheck()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_allowClose) return;
                _fileChanges.Stop();
                _fileChanges.Start();
            });
        }

        private async Task CheckExternalChangesAsync()
        {
            if (_allowClose || Active || _preparingRun) return;
            if (_checkingFiles)
            {
                _checkAgain = true;
                return;
            }

            _checkingFiles = true;
            try
            {
                foreach (var document in _documents.ToArray())
                {
                    if (document.Path is not { } path) continue;
                    string? text;
                    try
                    {
                        text = await Task.Run(() => ReadEditorFile(path));
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        text = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                    {
                        _status.Text = ex.Message;
                        continue;
                    }

                    if (_allowClose || Active || _preparingRun) return;
                    if (!_documents.Contains(document) || document.Path != path) continue;
                    document.ObservedText = text;
                    if (text == document.SavedText)
                    {
                        document.Conflict = false;
                        continue;
                    }

                    if (text is not null && (!document.Dirty || document.Buffer.Text == text))
                    {
                        ReloadDocument(document, text);
                    }
                    else
                    {
                        if (!document.Conflict)
                            Logger.ZLogWarning(
                                $"Script document has an external file conflict. FileMissing={text is null}");
                        document.Conflict = true;
                    }
                }

                UpdateDocumentHeaders();
                _revision++;
                _semantic = null;
                _analysis.Start();
                WatchDocuments();
            }
            finally
            {
                _checkingFiles = false;
                if (_checkAgain)
                {
                    _checkAgain = false;
                    QueueFileCheck();
                }
            }
        }

        private void ReloadDocument(EditorDocument document, string text)
        {
            Logger.ZLogDebug($"Script document reloaded from disk. ActiveDocument={_currentDocument == document}");
            if (_currentDocument == document) StoreDocumentPosition();
            document.SavedText = text;
            document.ObservedText = text;
            document.Conflict = false;
            document.Buffer.Text = text;
            document.Buffer.UndoStack.ClearAll();
            document.Breakpoints.RemoveAll(anchor => anchor.IsDeleted);
            if (_currentDocument == document)
            {
                _savedText = text;
                _editor.CaretOffset = Math.Min(document.Caret, document.Buffer.TextLength);
                TextEditorScrolling.Restore(_editor, new(document.HorizontalOffset, document.VerticalOffset));
                _revision++;
                _semantic = null;
                _analysis.Start();
            }

            UpdateTitle();
        }

        private sealed record DocumentHeader(
            Border Tab,
            TextBlock Title,
            Button Close,
            Button Sidebar,
            TextBlock SidebarTitle);
    }
}
