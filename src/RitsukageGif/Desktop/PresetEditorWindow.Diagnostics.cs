using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private IReadOnlyList<ScriptDiagnostic> _analysisDiagnostics = [];
        private ScriptDiagnostic[] _problemItems = [];
        private ScriptDiagnostic? _runtimeDiagnostic;

        private void ConfigureDiagnostics()
        {
            _diagnostics.ItemTemplate = ListItemTemplate.Create<ScriptDiagnostic>(diagnostic =>
            {
                var panel = new Grid
                    { ColumnDefinitions = new("Auto,Auto,*"), Margin = new(4, 2) };
                var file = new TextBlock
                {
                    Text = diagnostic.Source is null
                        ? UiText.Get("EditorUntitled")
                        : Path.GetFileName(diagnostic.Source),
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180,
                    Margin = new(0, 0, 10, 0),
                };
                ToolTip.SetTip(file, diagnostic.Source);
                panel.Children.Add(file);
                var position = new TextBlock
                {
                    Text = UiText.Format("EditorPosition", diagnostic.Line, diagnostic.Column),
                    Margin = new(0, 0, 10, 0),
                };
                Grid.SetColumn(position, 1);
                panel.Children.Add(position);
                var message = new TextBlock { Text = diagnostic.Message, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(message, 2);
                panel.Children.Add(message);
                return panel;
            });
            _diagnostics.Tapped += async (_, _) => await Guard(NavigateSelectedDiagnosticAsync);
            _diagnostics.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                await Guard(NavigateSelectedDiagnosticAsync);
            };
        }

        private Task NavigateSelectedDiagnosticAsync()
        {
            return _diagnostics.SelectedItem is ScriptDiagnostic diagnostic
                ? NavigateDiagnosticAsync(diagnostic)
                : Task.CompletedTask;
        }

        private async Task NavigateDiagnosticAsync(ScriptDiagnostic diagnostic)
        {
            var source = DiagnosticSource(diagnostic.Source);
            if (source is not null && !SameDiagnosticSource(source, _path))
            {
                if (_allowClose) return;
                await OpenDocumentAsync(source);
                RefreshDiagnostics();
            }

            if (!_allowClose) Jump(diagnostic.Line, diagnostic.Column);
        }

        private void SetDiagnostics(IReadOnlyList<ScriptDiagnostic> diagnostics)
        {
            _analysisDiagnostics =
            [
                .. diagnostics.Select(diagnostic =>
                    diagnostic with { Source = DiagnosticSource(diagnostic.Source) ?? _path }).DistinctBy(diagnostic =>
                    (diagnostic.Source, diagnostic.Line, diagnostic.Column, diagnostic.Message)),
            ];
            RefreshDiagnostics();
        }

        private void ShowExceptionDiagnostic(Exception exception)
        {
            var diagnostic = exception switch
            {
                PresetSyntaxException syntax => syntax.Diagnostic,
                ScriptExecutionException execution => execution.Diagnostic,
                _ => null,
            };
            if (diagnostic is null) return;
            _runtimeDiagnostic = diagnostic with { Source = DiagnosticSource(diagnostic.Source) ?? _path };
            RefreshDiagnostics();
            SelectPanel(PanelPage.Problems);
        }

        private void ShowRuntimeDiagnostic(PresetDebugSnapshot snapshot)
        {
            if (snapshot.Error is null) return;
            var diagnostic = snapshot.ErrorDiagnostic ?? new ScriptDiagnostic(Math.Max(1, snapshot.Line),
                Math.Max(1, snapshot.Column),
                snapshot.Error, snapshot.Source ?? _path);
            if (_runtimeDiagnostic == diagnostic) return;
            _runtimeDiagnostic = diagnostic;
            RefreshDiagnostics();
            SelectPanel(PanelPage.Problems);
        }

        private void RefreshDiagnostics()
        {
            _problemItems =
            [
                .. ExpandDiagnostics(_runtimeDiagnostic is null
                    ? _analysisDiagnostics
                    : _analysisDiagnostics.Append(_runtimeDiagnostic)),
            ];
            _diagnostics.ItemsSource = _problemItems;
            _problemCount.Text = _problemItems.Length.ToString();
            _problemCount.Foreground = _problemItems.Length > 0 ? AppTheme.Error : AppTheme.Muted;
            _noProblems.IsVisible = _problemItems.Length == 0;
            _colors.Diagnostics =
                [.. _problemItems.Where(diagnostic => SameDiagnosticSource(diagnostic.Source, _path))];
        }

        private IEnumerable<ScriptDiagnostic> ExpandDiagnostics(IEnumerable<ScriptDiagnostic> diagnostics)
        {
            var pending = new Queue<(ScriptDiagnostic Diagnostic, string? Source)>(
                diagnostics.Select(diagnostic => (diagnostic, _path)));
            var visited = new HashSet<ScriptDiagnostic>(ReferenceEqualityComparer.Instance);
            while (pending.TryDequeue(out var entry))
            {
                if (!visited.Add(entry.Diagnostic)) continue;
                var source = entry.Diagnostic.Source is { } path
                    ? Path.GetFullPath(path,
                        entry.Source is null
                            ? Environment.CurrentDirectory
                            : Path.GetDirectoryName(Path.GetFullPath(entry.Source))!)
                    : entry.Source;
                yield return entry.Diagnostic with { Source = source };
                foreach (var related in entry.Diagnostic.Related) pending.Enqueue((related, source));
            }
        }

        private string? DiagnosticSource(string? source)
        {
            return source is null
                ? null
                : Path.GetFullPath(source,
                    _path is null ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(_path))!);
        }

        private static bool SameDiagnosticSource(string? left, string? right)
        {
            return string.Equals(left, right,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
    }
}
