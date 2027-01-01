using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private readonly Grid _loading = new()
        {
            ColumnDefinitions = new("72,*"), ColumnSpacing = 8, IsVisible = false,
        };

        private readonly ProgressBar _loadingProgress = new()
        {
            Height = 3, VerticalAlignment = VerticalAlignment.Center,
        };

        private readonly List<(string? Path, int Position, int Total)> _loadingSources = [];

        private readonly TextBlock _loadingText = new()
        {
            FontSize = 12, Foreground = AppTheme.Muted, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        private readonly TextBlock _position = new() { FontSize = 12, Foreground = AppTheme.Muted };

        private readonly TextBlock _problemCount = new()
            { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

        private readonly TextBlock _recordingProgress = new()
        {
            FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = AppTheme.Muted,
        };

        private StackPanel CreateProgressFooter()
        {
            var panel = new StackPanel();
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto,Auto"), Height = 25, ColumnSpacing = 8 };
            var problems = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center,
                    Children = { ToolbarIcon("EditorProblems", AppTheme.Muted), _problemCount },
                },
                MinHeight = 0, Height = 23, Padding = new(4, 0), Classes = { "tool" },
            };
            RegisterTip(problems, "EditorProblems", "Ctrl+Shift+M");
            problems.Click += (_, _) => SelectPanel(PanelPage.Problems);
            row.Children.Add(problems);
            _status.FontSize = 12;
            _status.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_status, 1);
            row.Children.Add(_status);
            _loading.Children.Add(_loadingProgress);
            Grid.SetColumn(_loadingText, 1);
            _loading.Children.Add(_loadingText);
            Grid.SetColumn(_loading, 1);
            row.Children.Add(_loading);
            var goToLine = new Button
            {
                Content = _position, MinHeight = 0, Height = 23, Padding = new(5, 0), Classes = { "tool" },
            };
            RegisterTip(goToLine, "EditorGoToLine", "Ctrl+G");
            goToLine.Click += (_, _) => ShowNavigator(true);
            Grid.SetColumn(goToLine, 2);
            row.Children.Add(goToLine);
            var divider = Divider();
            Grid.SetColumn(divider, 3);
            row.Children.Add(divider);
            var encoding = new TextBlock
            {
                Text = "UTF-8", Foreground = AppTheme.Muted, FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0),
            };
            Grid.SetColumn(encoding, 4);
            row.Children.Add(encoding);
            panel.Children.Add(row);
            panel.Children.Add(_recordingProgress);
            _owner.Changed += RefreshRecordingProgress;
            RefreshRecordingProgress();
            return panel;
        }

        private async Task<T> WithLoadingProgressAsync<T>(Task<T> task, string? path = null, int position = 1,
            int total = 1)
        {
            if (total == 1 && (task.IsCompleted || await Task.WhenAny(task, Task.Delay(120)) == task || _allowClose))
                return await task;
            _loadingSources.Add((path, position, total));
            RefreshLoadingProgress();
            try
            {
                return await task;
            }
            finally
            {
                _loadingSources.Remove((path, position, total));
                RefreshLoadingProgress();
            }
        }

        private void RefreshLoadingProgress()
        {
            _loading.IsVisible = _loadingSources.Count > 0;
            _status.IsVisible = !_loading.IsVisible;
            if (!_loading.IsVisible) return;
            var (path, position, total) = _loadingSources[^1];
            _loadingProgress.IsIndeterminate = total == 1;
            _loadingProgress.Maximum = total;
            _loadingProgress.Value = position - 1;
            var name = Path.GetFileName(path);
            var label = path is null
                ? UiText.Get("EditorAnalyzing")
                : UiText.Format("EditorOpening", string.IsNullOrEmpty(name) ? path : name);
            _loadingText.Text = total > 1 ? $"{position} / {total}   {label}" : label;
        }

        private void UpdatePosition()
        {
            var caret = _editor.TextArea.Caret;
            _position.Text = UiText.Format("EditorPosition", caret.Line, caret.Column);
        }

        private void RefreshRecordingProgress()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(RefreshRecordingProgress);
                return;
            }

            if (_allowClose) return;
            _recordingProgress.IsVisible = _owner.LatestProgress is not null;
            _recordingProgress.Text =
                _owner.LatestProgress is { } progress ? RecordingProgressText.Format(progress) : "";
        }
    }
}
