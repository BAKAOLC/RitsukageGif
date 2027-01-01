using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private readonly List<TextBlock> _optionalLabels = [];
        private readonly Button _panelButton = IconButton("EditorTogglePanel");
        private readonly Button _sidebarButton = IconButton("EditorToggleSidebar");

        private Border CreateToolbar()
        {
            var bar = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
            var files = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            bar.Children.Add(files);
            files.Children.Add(_sidebarButton);
            _sidebarButton.Click += (_, _) => ToggleSidebar();
            RegisterTip(_sidebarButton, "EditorToggleSidebar", "Ctrl+B");
            files.Children.Add(Divider());
            Add(files, "EditorNew", () =>
            {
                NewDocument();
                return Task.CompletedTask;
            }, _fileButtons, "Ctrl+N");
            Add(files, "EditorOpen", OpenAsync, _fileButtons, "Ctrl+O");
            Add(files, "EditorOpenWorkspace", OpenWorkspaceAsync, _fileButtons, "Ctrl+Shift+O");
            Add(files, "EditorSave", async () => { await SaveAsync(); }, _fileButtons, "Ctrl+S");
            Add(files, "EditorSaveAs", async () => { await SaveAsync(true); }, _fileButtons, "Ctrl+Shift+S");

            var search = IconButton("EditorQuickOpen");
            RegisterTip(search, "EditorQuickOpen", "Ctrl+P");
            search.Click += (_, _) => ShowNavigator(false);
            files.Children.Add(search);

            _presets.Bind(ComboBox.PlaceholderTextProperty, LiveText.Resource("EditorSelectPreset"));
            _presets.Bind(AutomationProperties.NameProperty, LiveText.Resource("PresetName"));
            Grid.SetColumn(_presets, 2);
            bar.Children.Add(_presets);
            Grid.SetColumn(commands, 3);
            bar.Children.Add(commands);
            Add(commands, "EditorRun", () => RunAsync(false), _runButtons, "Ctrl+F5", true);
            Add(commands, "EditorDebug", () => RunAsync(true), _runButtons, "F5");
            Add(commands, "EditorPause", () =>
            {
                _debugger?.Pause();
                return Task.CompletedTask;
            }, _debugButtons);
            Add(commands, "EditorContinue", () =>
            {
                _debugger?.Continue();
                return Task.CompletedTask;
            }, _debugButtons, "F5", true);
            Add(commands, "EditorStep", () =>
            {
                _debugger?.Continue(true);
                return Task.CompletedTask;
            }, _debugButtons, "F10");
            Add(commands, "EditorStop", StopAsync, _debugButtons, "Shift+F5");
            Add(commands, "EditorBreakpoint", () =>
            {
                ToggleBreakpoint(_editor.TextArea.Caret.Line);
                _editor.Focus();
                return Task.CompletedTask;
            }, shortcut: "F9");
            Add(commands, "EditorCheckSyntax", async () =>
            {
                _runtimeDiagnostic = null;
                SelectPanel(PanelPage.Problems);
                await AnalyzeAsync();
            }, _fileButtons);
            commands.Children.Add(Divider());
            commands.Children.Add(_panelButton);
            _panelButton.Click += (_, _) => TogglePanel();
            RegisterTip(_panelButton, "EditorTogglePanel", "Ctrl+J");
            bar.SizeChanged += (_, args) =>
            {
                var narrow = args.NewSize.Width < 800;
                foreach (var label in _optionalLabels) label.IsVisible = !narrow;
                _presets.Width = narrow ? 140 : Math.Clamp(args.NewSize.Width - 650, 150, 220);
            };
            return new()
            {
                Child = bar, Height = 40, Padding = new(8, 4), Background = AppTheme.Surface,
                BorderBrush = AppTheme.Outline, BorderThickness = new(0, 0, 0, 1),
            };

            void Add(Panel panel, string key, Func<Task> action, List<Button>? group = null,
                string? shortcut = null, bool primary = false)
            {
                IBrush brush = key switch
                {
                    "EditorStop" or "EditorBreakpoint" => AppTheme.Error,
                    _ => primary ? Brushes.White : AppTheme.Ink,
                };
                TextBlock? label = null;
                if (primary || key is "EditorSave" or "EditorOpen" or "EditorDebug")
                {
                    label = new()
                    {
                        [!TextBlock.TextProperty] = LiveText.Resource(key),
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = brush, Margin = new(6, 0, 0, 0),
                    };
                    _optionalLabels.Add(label);
                }

                var button = IconButton(key, brush: brush, label: label);
                if (primary)
                {
                    button.Classes.Remove("icon-button");
                    button.Classes.Add("primary");
                }

                RegisterTip(button, key, shortcut);
                button.Click += async (_, _) => await Guard(action);
                panel.Children.Add(button);
                group?.Add(button);
            }
        }

        private static Border Divider()
        {
            return new() { Width = 1, Height = 16, Margin = new(4, 0), Background = AppTheme.Outline };
        }

        private void RegisterTip(Button button, string key, string? shortcut)
        {
            _toolbarTips.Add((button, key, shortcut));
            RefreshToolbarTip(button, key, shortcut);
        }

        private static Button IconButton(string key, double size = 30, IBrush? brush = null, TextBlock? label = null)
        {
            var icon = ToolbarIcon(key, brush);
            var button = new Button
            {
                Content = label is null
                    ? icon
                    : new StackPanel
                        { Orientation = Orientation.Horizontal, Children = { icon, label } },
                Classes = { "icon-button" },
                Width = label is null ? size : double.NaN, Height = size, MinWidth = 0, MinHeight = 0,
                Padding = new(label is null ? 0 : 8, 0), HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            button.Bind(AutomationProperties.NameProperty, LiveText.Resource(key == "EditorHidePanel"
                ? "EditorTogglePanel"
                : key));
            return button;
        }

        private static Canvas ToolbarIcon(string key, IBrush? brush = null)
        {
            var geometry = key switch
            {
                "EditorToggleSidebar" => Geometry.Parse("M1,2 H15 V14 H1 Z M6,2 V14"),
                "EditorTogglePanel" => Geometry.Parse("M1,2 H15 V14 H1 Z M1,10 H15"),
                "EditorQuickOpen" => Geometry.Parse("M11.5,6.5 A5,5 0 1 1 1.5,6.5 A5,5 0 1 1 11.5,6.5 M10,10 L15,15"),
                "EditorScriptFile" => Geometry.Parse("M5,4 L1,8 5,12 M11,4 L15,8 11,12 M9,2 L7,14"),
                "EditorCheckSyntax" => Geometry.Parse("M2,8 L6,12 14,3"),
                "EditorProblems" => Geometry.Parse(
                    "M15,8 A7,7 0 1 1 1,8 A7,7 0 1 1 15,8 M5.5,5.5 L10.5,10.5 M5.5,10.5 L10.5,5.5"),
                _ => IconCatalog.GetGeometry(key switch
                {
                    "EditorNew" => "PresetEditorNew",
                    "EditorOpen" => "PresetEditorOpen",
                    "EditorOpenWorkspace" => "PresetEditorOpenWorkspace",
                    "EditorSave" => "PresetEditorSave",
                    "EditorSaveAs" => "PresetEditorSaveAs",
                    "EditorRun" or "EditorContinue" => "PresetEditorRun",
                    "EditorDebug" => "PresetEditorDebug",
                    "EditorPause" => "PresetEditorPause",
                    "EditorStep" => "PresetEditorStep",
                    "EditorStop" => "PresetEditorStop",
                    "EditorBreakpoint" => "PresetEditorBreakpoint",
                    "EditorCloseFile" or "EditorHidePanel" => "PresetEditorCloseFile",
                    "EditorRefreshWorkspace" => "PresetEditorRefreshWorkspace",
                    _ => "PresetEditorFallbackStop",
                }),
            };
            return new()
            {
                Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Path
                    {
                        Data = geometry, Stroke = brush ?? AppTheme.Ink, StrokeThickness = 1.45,
                        StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                    },
                },
            };
        }
    }
}
