using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class AnimationEditorWindow
    {
        private readonly Button _collapseRibbon = new();

        private readonly ContentControl _ribbonPage = new()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        private readonly List<(Button Tab, Border Indicator, Control Page)> _ribbonTabs = [];
        private readonly Dictionary<string, TextBlock> _statistics = [];
        private int _activeTab;

        private Border BuildRibbon()
        {
            var insertImage = ActionButton("AnimationAddImage", async () =>
            {
                ShowProperties("AnimationImageProperties");
                await AddImageAsync();
            });
            _toolButtons["AnimationImageProperties"] = insertImage;

            var tabs = new StackPanel { Orientation = Orientation.Horizontal };
            AddTab("AnimationFile",
                Group("AnimationFile", ActionButton("EditorNew", NewAsync), ActionButton("EditorOpen", OpenAsync)),
                Group("AnimationInsert", ActionButton("AnimationImport", ImportAsync),
                    ActionButton("AnimationAddFrame", AddBlankAsync)),
                Group("AnimationExport", PropertyButton("AnimationExport", "AnimationExport")));
            AddTab("AnimationHome",
                Group("AnimationEditHistory", Command("AnimationUndo", UndoAsync), Command("AnimationRedo", RedoAsync)),
                Group("AnimationFrames", ActionButton("AnimationImport", ImportAsync),
                    ActionButton("AnimationAddFrame", AddBlankAsync),
                    Command("AnimationDuplicate", DuplicateFramesAsync),
                    Command("AnimationDelete", DeleteFramesAsync)),
                Group("AnimationZoomGroup", ActionButton("AnimationActualSize", () => ZoomAsync(1)),
                    ActionButton("AnimationFit", FitCanvasAsync)),
                Group("AnimationSelectionGroup", Command("AnimationSelectAllFrames", SelectAllFramesAsync),
                    GoToButton()));
            AddTab("AnimationPlayback", PlaybackGroup(), PlaybackOptions());
            AddTab("AnimationEdit",
                Group("AnimationClipGroup", Command("AnimationDelete", DeleteFramesAsync),
                    Command("AnimationDeleteBefore", () => TrimAsync(true)),
                    Command("AnimationDeleteAfter", () => TrimAsync(false))),
                Group("AnimationFrameOrder",
                    Command("AnimationPrevious", () => MoveFrameAsync(-1)),
                    Command("AnimationNext", () => MoveFrameAsync(1)),
                    Command("AnimationReverse", ReverseAsync)),
                Group("AnimationTiming", PropertyButton("AnimationTiming", "AnimationFrames"),
                    PropertyButton("AnimationAdjustDelay", "AnimationAdjustDelay"),
                    PropertyButton("AnimationScaleDelay", "AnimationScaleDelay")));
            AddTab("AnimationImage",
                Group("AnimationCanvasGroup", PropertyButton("AnimationResize", "AnimationResize"),
                    PropertyButton("AnimationCrop", "AnimationCrop"),
                    ActionButton("AnimationRotate", () => EditAsync((d, t) => d.Transform(new() { Rotation = 90 }, t))),
                    ActionButton("AnimationFlipHorizontal",
                        () => EditAsync((d, t) => d.Transform(new() { FlipHorizontal = true }, t))),
                    ActionButton("AnimationFlipVertical",
                        () => EditAsync((d, t) => d.Transform(new() { FlipVertical = true }, t)))),
                Group("AnimationInsert", insertImage, PropertyButton("AnimationAddText", "AnimationText"),
                    PropertyButton("AnimationSelect", "AnimationSelect")),
                Group("AnimationEffects", PropertyButton("AnimationEffects", "AnimationEffects")));
            AddTab("AnimationDrawing",
                Group("AnimationDrawing", PropertyButton("AnimationBrush", "AnimationBrush"),
                    PropertyButton("AnimationEraser", "AnimationEraser"),
                    PropertyButton("AnimationLine", "AnimationLine"),
                    PropertyButton("AnimationArrow", "AnimationArrow"),
                    PropertyButton("AnimationRectangle", "AnimationRectangle"),
                    PropertyButton("AnimationEllipse", "AnimationEllipse")),
                Group("AnimationSelectionGroup", PropertyButton("AnimationSelection", "AnimationSelection"),
                    PropertyButton("AnimationPan", "AnimationPan")));
            AddTab("AnimationStatistics",
                StatisticsGroup("AnimationAllFrames", "AnimationFrameCount", "AnimationDuration",
                    "AnimationDimensions", "AnimationAverage"),
                StatisticsGroup("AnimationSelectedFrames", "AnimationSelectedCount", "AnimationSelectionDuration",
                    "AnimationCurrentPosition", "AnimationDelay"));
            SelectTab(1);
            ConfigureIconButton(_collapseRibbon, 28);
            _collapseRibbon.Click += (_, _) => ToggleRibbon();
            UpdateRibbonButton();
            var quick = new StackPanel
            {
                Name = "AnimationQuickAccess", Orientation = Orientation.Horizontal, Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center, Children =
                {
                    QuickButton("EditorOpen", OpenAsync), QuickButton("AnimationExport", ExportAsync),
                    QuickButton("AnimationUndo", UndoAsync), QuickButton("AnimationRedo", RedoAsync),
                },
            };
            var tools = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    quick, QuickButton("AnimationPropertiesToggle", TogglePropertiesAsync), _collapseRibbon,
                },
            };
            var strip = new DockPanel { Margin = new(8, 0) };
            DockPanel.SetDock(tools, Dock.Right);
            strip.Children.Add(tools);
            strip.Children.Add(HorizontalScroll(tabs));
            strip.SizeChanged += (_, args) => quick.IsVisible = args.NewSize.Width >= 732;
            return new()
            {
                Name = "AnimationRibbon", Background = AppTheme.Surface, BorderBrush = AppTheme.Outline,
                BorderThickness = new(0, 0, 0, 1),
                Child = new StackPanel
                {
                    Children =
                    {
                        strip, new Border { Background = AppTheme.Outline, Height = 1 }, _ribbonPage,
                    },
                },
            };

            void AddTab(string name, params Control[] groups)
            {
                var index = _ribbonTabs.Count;
                var label = Heading(name);
                var button = new Button
                {
                    Classes = { "tool" }, Tag = name, Content = label,
                    MinWidth = 54, Height = 36, Padding = new(12, 0), CornerRadius = new(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                var indicator = new Border
                {
                    BorderThickness = new(0, 0, 0, 2), Child = button, BorderBrush = Brushes.Transparent,
                };
                button.AddHandler(PointerPressedEvent, (_, args) =>
                {
                    if (args.ClickCount != 2 || !args.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
                    args.Handled = true;
                    ToggleRibbon();
                }, RoutingStrategies.Tunnel);
                button.Click += (_, _) => SelectTab(index);
                var page = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(4, 5) };
                foreach (var group in groups) page.Children.Add(group);
                _ribbonTabs.Add((button, indicator, HorizontalScroll(page)));
                tabs.Children.Add(indicator);
            }
        }

        private static ScrollViewer HorizontalScroll(Control content)
        {
            return new()
            {
                Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
        }

        private void SelectTab(int index)
        {
            _activeTab = index;
            for (var i = 0; i < _ribbonTabs.Count; i++)
            {
                var (tab, border, _) = _ribbonTabs[i];
                tab.Foreground = i == index ? AppTheme.Accent : AppTheme.Ink;
                border.BorderBrush = i == index ? AppTheme.Accent : Brushes.Transparent;
            }

            _ribbonPage.Content = _ribbonTabs[index].Page;
            if (!_ribbonPage.IsVisible) ToggleRibbon();
            else if (index == _ribbonTabs.Count - 1) UpdateFrameSummary();
        }

        private void ToggleRibbon()
        {
            _ribbonPage.IsVisible = !_ribbonPage.IsVisible;
            if (_ribbonPage.IsVisible && _activeTab == _ribbonTabs.Count - 1) UpdateFrameSummary();
            UpdateRibbonButton();
        }

        private void UpdateRibbonButton()
        {
            var command = _ribbonPage.IsVisible ? "AnimationCollapse" : "AnimationExpand";
            _collapseRibbon.Content = ToolbarIcon.Create(_collapseRibbon, command);
            SetCommandTip(_collapseRibbon, command);
        }

        private Task TogglePropertiesAsync()
        {
            SetPropertiesVisible(_sidebar?.IsVisible != true);
            return Task.CompletedTask;
        }

        private static Border Group(string key, params Button[] buttons)
        {
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
            foreach (var button in buttons)
            {
                var name = (string)button.Tag!;
                var icon = name switch
                {
                    "AnimationSelectAllFrames" => "AnimationSelection",
                    "AnimationFirstFrame" => "AnimationTransportFirstFrame",
                    "AnimationPreviousFrame" => "AnimationTransportPreviousFrame",
                    "AnimationNextFrame" => "AnimationTransportNextFrame",
                    "AnimationLastFrame" => "AnimationTransportLastFrame",
                    _ => name,
                };
                var caption = name switch
                {
                    "AnimationImport" => "AnimationShortImport",
                    "AnimationAddFrame" => "AnimationShortBlank",
                    "AnimationFit" => "AnimationShortFit",
                    "AnimationTiming" => "AnimationShortTiming",
                    "AnimationSelectAllFrames" => "AnimationShortSelectAll",
                    "AnimationSelect" => "AnimationShortSelect",
                    "AnimationSelection" => "AnimationShortSelectArea",
                    "AnimationCrop" => "AnimationShortCrop",
                    "AnimationResize" => "AnimationShortResize",
                    _ => name,
                };
                button.Classes.Add("tool");
                button.Margin = default;
                button.MinWidth = 58;
                button.Height = 58;
                button.Padding = new(7, 3);
                button.CornerRadius = new(4);
                SetRibbonAction(button, icon, caption);
                SetCommandTip(button, name);
                tools.Children.Add(button);
            }

            return RibbonGroup(key, tools);
        }

        private static void SetRibbonAction(Button button, string icon, string caption)
        {
            var image = ToolbarIcon.Create(button, icon);
            image[!WidthProperty] = new DynamicResourceExtension(IconSizeResource);
            image[!HeightProperty] = new DynamicResourceExtension(IconSizeResource);
            image.HorizontalAlignment = HorizontalAlignment.Center;
            button.Content = new StackPanel
            {
                Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    image, new TextBlock
                    {
                        [!TextBlock.TextProperty] = LiveText.Resource(caption), TextAlignment = TextAlignment.Center,
                    },
                },
            };
        }

        private static Border RibbonGroup(string key, Control content)
        {
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;
            var group = new Grid { RowDefinitions = new("60,20") };
            group.Children.Add(content);
            var caption = new TextBlock
            {
                [!TextBlock.TextProperty] = LiveText.Resource(key), Classes = { "editor-caption" },
                Foreground = AppTheme.Muted, TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Margin = new(5, 0),
            };
            Grid.SetRow(caption, 1);
            group.Children.Add(caption);
            return new()
            {
                Padding = new(5, 0), Child = group, BorderBrush = AppTheme.Outline, BorderThickness = new(0, 0, 1, 0),
            };
        }

        private Border StatisticsGroup(string heading, params string[] keys)
        {
            var data = new Grid { RowDefinitions = new("*,*"), ColumnDefinitions = new("Auto,Auto,Auto,Auto") };
            for (var i = 0; i < keys.Length; i++)
            {
                var label = new TextBlock
                {
                    [!TextBlock.TextProperty] = LiveText.Resource(keys[i]), Foreground = AppTheme.Muted,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 2, 10, 2),
                };
                var value = new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold,
                    Margin = new(0, 2, 12, 2),
                };
                _statistics.Add(keys[i], value);
                Grid.SetRow(label, i % 2);
                Grid.SetRow(value, i % 2);
                Grid.SetColumn(label, i / 2 * 2);
                Grid.SetColumn(value, i / 2 * 2 + 1);
                data.Children.Add(label);
                data.Children.Add(value);
            }

            return RibbonGroup(heading, data);
        }

        private static void ConfigureIconButton(Button button, double width)
        {
            button.Classes.Add("tool");
            button.Margin = default;
            button.Padding = new(0);
            button.Width = width;
            button.Height = 28;
            button.MinWidth = 0;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
        }
    }
}
