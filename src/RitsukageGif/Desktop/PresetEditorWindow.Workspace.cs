using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private readonly Button _chooseWorkspace = new()
        {
            [!ContentProperty] = LiveText.Resource("EditorOpenWorkspace"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, Margin = new(10, 4),
            VerticalAlignment = VerticalAlignment.Top, Height = 30,
        };

        private readonly StackPanel _openFiles = new() { Spacing = 1 };
        private readonly Button _refreshWorkspace = IconButton("EditorRefreshWorkspace", 26, AppTheme.Muted);

        private readonly Grid _workspaceLayout = new()
            { Name = "ScriptWorkspaceLayout", ColumnDefinitions = new("210,4,*") };

        private readonly HashSet<TreeViewItem> _workspaceLoaded = [];

        private readonly Border _workspacePane = new()
            { Name = "ScriptWorkspacePane", Background = AppTheme.SurfaceTint };

        private readonly DispatcherTimer _workspaceRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

        private readonly GridSplitter _workspaceSplitter = new()
        {
            Name = "ScriptWorkspaceSplitter", Focusable = true,
            ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            Background = AppTheme.Outline, Cursor = new(StandardCursorType.SizeWestEast),
        };

        private readonly TextBlock _workspaceTitle = new()
        {
            FontSize = 12, Foreground = AppTheme.Muted, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(8, 6),
        };

        private readonly TreeView _workspaceTree = new();
        private double _sidebarWidth = 210;
        private bool _workspaceDisposed;

        private HashSet<string> _workspaceExpanded = new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        private string? _workspacePath;
        private int _workspaceRevision;
        private FileSystemWatcher? _workspaceWatcher;

        private Grid CreateWorkspacePane()
        {
            var panel = new Grid { RowDefinitions = new("34,Auto,34,*") };
            var editors = new DockPanel { Margin = new(4, 0) };
            var add = IconButton("EditorNew", 26, AppTheme.Muted);
            add.Bind(ToolTip.TipProperty, LiveText.Resource("EditorNew"));
            add.Click += (_, _) => NewDocument();
            _fileButtons.Add(add);
            DockPanel.SetDock(add, Dock.Right);
            editors.Children.Add(add);
            editors.Children.Add(new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource("EditorOpenEditors"), Margin = new(8, 0),
                FontWeight = FontWeight.SemiBold, FontSize = 12, Foreground = AppTheme.Muted,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(editors);
            var open = new ScrollViewer
            {
                Content = _openFiles, Margin = new(6, 0, 6, 6), MaxHeight = 142,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            Grid.SetRow(open, 1);
            panel.Children.Add(open);

            var heading = new DockPanel { Margin = new(4, 0) };
            _refreshWorkspace.IsVisible = false;
            _refreshWorkspace.Bind(ToolTip.TipProperty, LiveText.Resource("EditorRefreshWorkspace"));
            _refreshWorkspace.Click += (_, _) => RefreshWorkspace();
            DockPanel.SetDock(_refreshWorkspace, Dock.Right);
            heading.Children.Add(_refreshWorkspace);
            _workspaceTitle.Text = UiText.Get("EditorWorkspace");
            heading.Children.Add(_workspaceTitle);
            var header = new Border
            {
                BorderThickness = new(0, 1, 0, 0), BorderBrush = AppTheme.Outline, Child = heading,
            };
            Grid.SetRow(header, 2);
            panel.Children.Add(header);
            _chooseWorkspace.Click += async (_, _) => await Guard(OpenWorkspaceAsync);
            _fileButtons.Add(_chooseWorkspace);
            Grid.SetRow(_chooseWorkspace, 3);
            panel.Children.Add(_chooseWorkspace);
            _workspaceTree.IsVisible = false;
            Grid.SetRow(_workspaceTree, 3);
            panel.Children.Add(_workspaceTree);
            _workspaceRefreshTimer.Tick += (_, _) =>
            {
                _workspaceRefreshTimer.Stop();
                RefreshWorkspace();
            };
            return panel;
        }

        private Grid CreateWorkspaceLayout(Control editorPane)
        {
            _workspaceLayout.ColumnDefinitions[0].MinWidth = 160;
            _workspaceLayout.ColumnDefinitions[2].MinWidth = 360;
            _workspacePane.Child = CreateWorkspacePane();
            _workspaceLayout.Children.Add(_workspacePane);
            _sidebarButton.Content = ToolbarIcon("EditorToggleSidebar", AppTheme.Accent);
            Grid.SetColumn(_workspaceSplitter, 1);
            _workspaceLayout.Children.Add(_workspaceSplitter);
            Grid.SetColumn(editorPane, 2);
            _workspaceLayout.Children.Add(editorPane);
            _workspaceLayout.SizeChanged += (_, _) => ConstrainWorkspaceWidth();
            return _workspaceLayout;
        }

        private void ToggleSidebar()
        {
            var column = _workspaceLayout.ColumnDefinitions[0];
            var show = !_workspacePane.IsVisible;
            if (!show) _sidebarWidth = column.ActualWidth;
            _workspacePane.IsVisible = _workspaceSplitter.IsVisible = show;
            column.MinWidth = show ? 160 : 0;
            column.Width = new(show ? _sidebarWidth : 0);
            _workspaceLayout.ColumnDefinitions[1].Width = new(show ? 4 : 0);
            _sidebarButton.Content = ToolbarIcon("EditorToggleSidebar", show ? AppTheme.Accent : AppTheme.Ink);
            ConstrainWorkspaceWidth();
            _editor.Focus();
        }

        private void ConstrainWorkspaceWidth()
        {
            if (_workspaceLayout.Bounds.Width <= 0 || !_workspacePane.IsVisible) return;
            var column = _workspaceLayout.ColumnDefinitions[0];
            var maximum = Math.Clamp(_workspaceLayout.Bounds.Width - 364, 160, 480);
            column.MaxWidth = maximum;
            if (column.Width.IsAbsolute && column.Width.Value > maximum)
                column.Width = new(maximum);
        }

        private async Task OpenWorkspaceAsync()
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = UiText.Get("EditorOpenWorkspace"), AllowMultiple = false,
            });
            if (_allowClose) return;
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) OpenWorkspace(path);
        }

        private void OpenWorkspace(string path)
        {
            if (_workspaceDisposed || _allowClose) return;
            try
            {
                var directory = new DirectoryInfo(Path.GetFullPath(path));
                StopWorkspaceWatcher();
                _workspacePath = directory.FullName;
                _workspaceExpanded.Clear();
                _workspaceTree.Items.Clear();
                if (!_workspacePane.IsVisible) ToggleSidebar();
                _chooseWorkspace.IsVisible = false;
                _workspaceTree.IsVisible = _refreshWorkspace.IsVisible = true;
                UpdateBreadcrumb();
                _workspaceTitle.Text = directory.Name.Length == 0 ? directory.FullName : directory.Name;
                ToolTip.SetTip(_workspaceTitle, UiText.Get("EditorWorkspace") + ": " + directory.FullName);
                RefreshWorkspace();
                _ = Guard(() => StartWorkspaceWatcherAsync(directory.FullName));
                Logger.ZLogInformation($"Script workspace opened.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or ArgumentException)
            {
                Logger.ZLogWarning(exception, $"Script workspace open failed.");
                _status.Text = exception.Message;
            }
        }

        private void RefreshWorkspace()
        {
            if (_workspacePath is not { } path || _allowClose || _workspaceDisposed) return;
            var expanded = new HashSet<string>(_workspaceExpanded, _workspaceExpanded.Comparer);
            RememberExpanded(_workspaceTree.Items.OfType<TreeViewItem>(), expanded);
            _workspaceExpanded = expanded;
            _workspaceLoaded.Clear();
            _workspaceTree.Items.Clear();
            var revision = ++_workspaceRevision;
            _ = Guard(() => PopulateWorkspaceAsync(path, null, revision));
        }

        private async Task StartWorkspaceWatcherAsync(string path)
        {
            var watcher = await Task.Run(() =>
            {
                var monitor = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                try
                {
                    monitor.Created += WorkspaceChanged;
                    monitor.Deleted += WorkspaceChanged;
                    monitor.Renamed += WorkspaceChanged;
                    monitor.Error += WorkspaceWatcherError;
                    monitor.EnableRaisingEvents = true;
                    return monitor;
                }
                catch
                {
                    monitor.Dispose();
                    throw;
                }
            });
            if (_workspaceDisposed || _workspacePath != path || _workspaceWatcher is not null)
            {
                watcher.Dispose();
                return;
            }

            _workspaceWatcher = watcher;
        }

        private void WorkspaceChanged(object sender, FileSystemEventArgs args)
        {
            QueueWorkspaceRefresh(sender);
        }

        private void WorkspaceWatcherError(object sender, ErrorEventArgs args)
        {
            var error = args.GetException();
            Logger.ZLogError(error, $"Script workspace watcher reported an error.");
            QueueWorkspaceRefresh(sender);
        }

        private void QueueWorkspaceRefresh(object sender)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_allowClose || _workspaceDisposed || !ReferenceEquals(sender, _workspaceWatcher)) return;
                _workspaceRefreshTimer.Stop();
                _workspaceRefreshTimer.Start();
            });
        }

        private void StopWorkspaceWatcher()
        {
            _workspaceRefreshTimer.Stop();
            var watcher = _workspaceWatcher;
            _workspaceWatcher = null;
            if (watcher is null) return;
            watcher.Created -= WorkspaceChanged;
            watcher.Deleted -= WorkspaceChanged;
            watcher.Renamed -= WorkspaceChanged;
            watcher.Error -= WorkspaceWatcherError;
            watcher.Dispose();
        }

        private void DisposeWorkspace()
        {
            if (_workspaceDisposed) return;
            _workspaceDisposed = true;
            ++_workspaceRevision;
            StopWorkspaceWatcher();
            _workspaceLoaded.Clear();
        }

        private static void RememberExpanded(IEnumerable<TreeViewItem> nodes, HashSet<string> expanded)
        {
            foreach (var node in nodes)
            {
                if (node.Tag is not string path) continue;
                if (node.IsExpanded) expanded.Add(path);
                else expanded.Remove(path);
                RememberExpanded(node.Items.OfType<TreeViewItem>(), expanded);
            }
        }

        private static bool IsScriptFile(string path)
        {
            return path.EndsWith(".rgs", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".rgpreset", StringComparison.OrdinalIgnoreCase);
        }

        private async Task PopulateWorkspaceAsync(string path, TreeViewItem? parent, int revision)
        {
            try
            {
                var entries = await WithLoadingProgressAsync(Task.Run(() => new DirectoryInfo(path)
                    .EnumerateFileSystemInfos()
                    .Where(entry => (entry.Attributes & FileAttributes.Directory) != 0
                        ? (entry.Attributes & FileAttributes.ReparsePoint) == 0
                        : IsScriptFile(entry.Name))
                    .OrderByDescending(entry => (entry.Attributes & FileAttributes.Directory) != 0)
                    .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => (entry.FullName, entry.Name,
                        Directory: (entry.Attributes & FileAttributes.Directory) != 0)).ToArray()), path);
                if (_allowClose || _workspaceDisposed || revision != _workspaceRevision) return;
                var items = parent?.Items ?? _workspaceTree.Items;
                items.Clear();
                foreach (var entry in entries)
                {
                    var node = new TreeViewItem { Header = entry.Name, Tag = entry.FullName, FontSize = 13 };
                    ToolTip.SetTip(node, entry.FullName);
                    if (entry.Directory)
                    {
                        node.Items.Add(new TreeViewItem { Header = "…", IsEnabled = false });
                        node.Expanded += async (_, args) =>
                        {
                            if (!ReferenceEquals(args.Source, node) || !_workspaceLoaded.Add(node)) return;
                            await PopulateWorkspaceAsync(entry.FullName, node, revision);
                        };
                    }
                    else
                    {
                        node.Tapped += async (_, args) =>
                        {
                            args.Handled = true;
                            await Guard(() => OpenDocumentAsync(entry.FullName));
                        };
                        node.KeyDown += async (_, args) =>
                        {
                            if (args.Key != Key.Enter) return;
                            args.Handled = true;
                            await Guard(() => OpenDocumentAsync(entry.FullName));
                        };
                    }

                    items.Add(node);
                    if (entry.Directory && _workspaceExpanded.Contains(entry.FullName)) node.IsExpanded = true;
                    if (items.Count % 64 != 0) continue;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    if (_workspaceDisposed || revision != _workspaceRevision) return;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or ArgumentException)
            {
                if (_allowClose || _workspaceDisposed || revision != _workspaceRevision) return;
                if (parent is not null) _workspaceLoaded.Remove(parent);
                Logger.ZLogWarning(exception, $"Script workspace enumeration failed.");
                _status.Text = exception.Message;
            }
        }
    }
}
