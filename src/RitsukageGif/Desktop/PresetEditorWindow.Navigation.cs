using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private void ShowNavigator(bool goToLine)
        {
            _completion?.Close();
            _completionOffset = null;
            var input = new TextBox
            {
                PlaceholderText = UiText.Get(goToLine ? "EditorGoToLine" : "EditorQuickOpen"),
                Text = goToLine ? _editor.TextArea.Caret.Line.ToString() : "",
            };
            var results = new ListBox { MaxHeight = Math.Min(280, Bounds.Height * 0.5), IsVisible = false };
            var form = new StackPanel { Width = Math.Min(460, Bounds.Width - 80), Children = { input, results } };
            var popup = new Flyout { Placement = PlacementMode.Bottom, Content = form };
            var choices = new List<NavigationItem>();
            if (!goToLine)
            {
                choices.AddRange(_documents.Select(document =>
                    new NavigationItem(DocumentTitle(document), document.Path, document)));
                input.TextChanged += (_, _) => Search();
                results.Tapped += (_, _) => _ = Guard(OpenSelectedAsync);
                Search();
            }

            form.AddHandler(KeyDownEvent, (sender, e) =>
            {
                switch (e.Key)
                {
                    case Key.Enter:
                        e.Handled = true;
                        _ = Guard(OpenSelectedAsync);
                        return;
                    case Key.Escape:
                        popup.Hide();
                        break;
                    case Key.Up or Key.Down when results.ItemCount > 0:
                        results.SelectedIndex = Math.Clamp(results.SelectedIndex + (e.Key == Key.Up ? -1 : 1),
                            0, results.ItemCount - 1);
                        results.ScrollIntoView(results.SelectedIndex);
                        break;
                    default:
                        return;
                }

                e.Handled = true;
            }, RoutingStrategies.Tunnel);
            popup.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                input.Focus();
                input.SelectAll();
            }, DispatcherPriority.Input);
            popup.Closed += (_, _) => _editor.Focus();
            popup.ShowAt(_tabScroll);
            if (!goToLine && _workspacePath is { } folder) _ = Guard(() => FindWorkspaceFilesAsync(folder));
            return;

            async Task FindWorkspaceFilesAsync(string directory)
            {
                var closed = false;
                popup.Closed += (_, _) => Volatile.Write(ref closed, true);
                var paths = await Task.Run(() => Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
                    })
                    .TakeWhile(_ => !Volatile.Read(ref closed))
                    .Where(IsScriptFile).ToArray());
                if (closed || _allowClose) return;
                foreach (var path in paths)
                    if (!_openSources.ContainsKey(path))
                        choices.Add(new(Path.GetFileName(path), path, null));
                Search();
            }

            void Search()
            {
                var query = input.Text?.Trim() ?? "";
                var selected = (results.SelectedItem as ListBoxItem)?.Tag;
                var matches = choices.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                                    item.Path?.Contains(query, StringComparison.OrdinalIgnoreCase) ==
                                                    true)
                    .OrderByDescending(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                    .Take(60)
                    .Select(item => new ListBoxItem
                    {
                        Tag = item, Padding = new(8, 4), MinHeight = 28,
                        Content = new TextBlock
                        {
                            Text = item.Path is { } path && _workspacePath is { } root
                                ? Path.GetRelativePath(root, path)
                                : item.Name,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                        [ToolTip.TipProperty] = item.Path,
                    }).ToArray();
                results.ItemsSource = matches;
                results.IsVisible = matches.Length > 0;
                results.SelectedItem = matches.FirstOrDefault(item => item.Tag == selected) ?? matches.FirstOrDefault();
            }

            async Task OpenSelectedAsync()
            {
                if (goToLine)
                {
                    var location = input.Text?.Trim().TrimStart(':').Split(':', 2);
                    if (location is null || !int.TryParse(location[0], out var line)) return;
                    var column = 1;
                    if (location.Length > 1 && !int.TryParse(location[1], out column)) return;
                    popup.Hide();
                    Jump(line, column);
                }
                else if (results.SelectedItem is ListBoxItem { Tag: NavigationItem item })
                {
                    popup.Hide();
                    if (item.Document is { } document) ActivateDocument(document);
                    else if (item.Path is { } path) await OpenDocumentAsync(path);
                }
            }
        }

        private sealed record NavigationItem(string Name, string? Path, EditorDocument? Document);
    }
}
