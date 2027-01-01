using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private readonly Grid _body = new()
        {
            RowDefinitions = new("*,4,150"), Background = AppTheme.Surface,
        };

        private readonly TextBlock _noProblems = new()
        {
            [!TextBlock.TextProperty] = LiveText.Resource("EditorNoProblems"), Foreground = AppTheme.Muted,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        private readonly Grid _panel = new() { RowDefinitions = new("32,*") };

        private readonly GridSplitter _panelSplitter = new()
        {
            ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            Background = AppTheme.Outline, Cursor = new(StandardCursorType.SizeNorthSouth),
        };

        private readonly Dictionary<PanelPage, (Border Tab, Control Page)> _panelTabs = [];
        private double _panelHeight = 150;
        private PanelPage _selectedPanel;

        private Grid CreateLayout()
        {
            var root = new Grid { RowDefinitions = new("40,*,Auto"), Background = AppTheme.Workspace };
            root.Children.Add(CreateToolbar());
            var editorPane = new Grid { RowDefinitions = new("Auto,*") };
            editorPane.Children.Add(CreateDocumentHeader());
            _body.RowDefinitions[0].MinHeight = 100;
            _body.RowDefinitions[2].MinHeight = 70;
            _editor.Padding = new(0, 6);
            _body.Children.Add(_editor);
            Grid.SetRow(_panelSplitter, 1);
            _body.Children.Add(_panelSplitter);
            ConfigurePanel();
            Grid.SetRow(_panel, 2);
            _body.Children.Add(_panel);
            _body.SizeChanged += (_, _) => ConstrainPanelHeight();
            Grid.SetRow(_body, 1);
            editorPane.Children.Add(_body);
            var workspace = CreateWorkspaceLayout(editorPane);
            Grid.SetRow(workspace, 1);
            root.Children.Add(workspace);
            var footer = new Border
            {
                Padding = new(8, 0), Background = AppTheme.SurfaceTint, BorderBrush = AppTheme.Outline,
                BorderThickness = new(0, 1, 0, 0), Child = CreateProgressFooter(),
            };
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            return root;
        }

        private void ConfigurePanel()
        {
            var bar = new DockPanel { Margin = new(8, 0) };
            var close = IconButton("EditorHidePanel", 24);
            close.Bind(ToolTip.TipProperty, LiveText.Resource("EditorTogglePanel"));
            close.Click += (_, _) => TogglePanel();
            DockPanel.SetDock(close, Dock.Right);
            bar.Children.Add(close);
            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            bar.Children.Add(tabs);
            _panel.Children.Add(bar);
            AddTab(PanelPage.Problems, "EditorProblems", new Grid { Children = { _diagnostics, _noProblems } });
            AddTab(PanelPage.Output, "EditorOutput", new ScrollViewer { Content = _output });
            AddTab(PanelPage.Variables, "EditorVariables", new ScrollViewer { Content = _variables });
            SelectPanel(PanelPage.Problems);
            return;

            void AddTab(PanelPage key, string caption, Control page)
            {
                var button = new Button
                {
                    [!ContentProperty] = LiveText.Resource(caption), FontSize = 12, Padding = new(8, 0),
                    MinHeight = 0, Height = 28, Classes = { "tool" },
                };
                button.Click += (_, _) => SelectPanel(key);
                var tab = new Border { Child = button, BorderThickness = new(0, 0, 0, 2) };
                tabs.Children.Add(tab);
                Grid.SetRow(page, 1);
                _panel.Children.Add(page);
                _panelTabs[key] = (tab, page);
            }
        }

        private void TogglePanel()
        {
            if (!_panel.IsVisible)
            {
                SelectPanel(_selectedPanel);
                return;
            }

            _panelHeight = _body.RowDefinitions[2].ActualHeight;
            _panel.IsVisible = _panelSplitter.IsVisible = false;
            _body.RowDefinitions[2].MinHeight = 0;
            _body.RowDefinitions[2].Height = _body.RowDefinitions[1].Height = new(0);
            _panelButton.Content = ToolbarIcon("EditorTogglePanel");
            _editor.Focus();
        }

        private void SelectPanel(PanelPage key)
        {
            _selectedPanel = key;
            if (!_panel.IsVisible)
            {
                _panel.IsVisible = _panelSplitter.IsVisible = true;
                _body.RowDefinitions[1].Height = new(4);
                _body.RowDefinitions[2].MinHeight = 70;
                _body.RowDefinitions[2].Height = new(_panelHeight);
                ConstrainPanelHeight();
            }

            _panelButton.Content = ToolbarIcon("EditorTogglePanel", AppTheme.Accent);
            foreach (var (page, (tab, content)) in _panelTabs)
            {
                content.IsVisible = page == key;
                tab.BorderBrush = page == key ? AppTheme.Accent : Brushes.Transparent;
            }
        }

        private void ConstrainPanelHeight()
        {
            if (!_panel.IsVisible || _body.Bounds.Height <= 0) return;
            var row = _body.RowDefinitions[2];
            row.MaxHeight = Math.Max(row.MinHeight, _body.Bounds.Height - 104);
            if (row.Height.Value > row.MaxHeight) row.Height = new(row.MaxHeight);
        }

        private enum PanelPage
        {
            Problems,
            Output,
            Variables,
        }
    }
}
