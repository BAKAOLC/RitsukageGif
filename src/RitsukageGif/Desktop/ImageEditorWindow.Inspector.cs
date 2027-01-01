using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private readonly Border _inspector = new()
        {
            Width = 252, Background = AppTheme.Surface, BorderBrush = AppTheme.Outline,
            BorderThickness = new(1, 0, 0, 0),
        };

        private readonly TextBlock _objectCount = new()
            { Foreground = AppTheme.Muted, VerticalAlignment = VerticalAlignment.Center };

        private readonly ListBox _objects = new()
        {
            Background = Brushes.Transparent, BorderThickness = default, Padding = default,
        };

        private readonly List<(Color Color, Border Sample)> _swatches = [];
        private Button? _deleteObject, _bringFront, _sendBack, _clearObjects, _showObjects;
        private ScreenshotAnnotation[] _displayedObjects = [];
        private bool _refreshingObjects;
        private bool? _showInspector;

        private void BuildInspector()
        {
            var panel = new Grid { RowDefinitions = new("Auto,Auto,Auto,*,Auto") };
            var size = new StackPanel { Margin = new(14, 10), Spacing = 6 };
            size.Children.Add(Heading("AnimationImageSize"));
            size.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    _resizeWidth,
                    new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center },
                    _resizeHeight,
                    new TextBlock
                        { Text = "px", VerticalAlignment = VerticalAlignment.Center, Foreground = AppTheme.Muted },
                },
            });
            _resizeWidth.ValueChanged += (_, _) => UpdateResizeFields(true);
            _resizeHeight.ValueChanged += (_, _) => UpdateResizeFields(false);
            _lockRatio.IsCheckedChanged += (_, _) => UpdateResizeFields(true);
            _applyResize.Click += (_, _) => _ = RunAsync(ResizeImageAsync);
            var sizing = new Grid { ColumnDefinitions = new("*,Auto") };
            sizing.Children.Add(_lockRatio);
            Grid.SetColumn(_applyResize, 1);
            sizing.Children.Add(_applyResize);
            size.Children.Add(sizing);
            var transforms = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
            AddTransform("PinnedImageRotateClockwise", "AnimationRotate", PinnedImageTransform.RotateClockwise);
            AddTransform("AnimationFlipHorizontal", "AnimationFlipHorizontal", PinnedImageTransform.FlipHorizontal);
            AddTransform("AnimationFlipVertical", "AnimationFlipVertical", PinnedImageTransform.FlipVertical);
            AddTransform("AnimationGrayscale", "AnimationPropertyGrayscale", PinnedImageTransform.Grayscale);
            AddTransform("AnimationInvert", "AnimationPropertyInvert", PinnedImageTransform.Invert);
            size.Children.Add(transforms);
            panel.Children.Add(size);

            var colors = Section(BuildPalette());
            Grid.SetRow(colors, 1);
            panel.Children.Add(colors);
            var heading = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
            heading.Children.Add(Heading("ImageEditorObjects"));
            Grid.SetColumn(_objectCount, 1);
            heading.Children.Add(_objectCount);
            _showObjects = ScreenshotToolbar.SmallButton("AnnotationToggleVisibility",
                () => Session.ToggleAnnotations(),
                ToolbarIcon.GetDefinition("AnimationPreview"));
            Grid.SetColumn(_showObjects, 2);
            heading.Children.Add(_showObjects);
            var objectHeader = Section(heading);
            Grid.SetRow(objectHeader, 2);
            panel.Children.Add(objectHeader);
            _objects.ItemTemplate = ListItemTemplate.Create<ScreenshotAnnotation>(ObjectItem);
            _objects.SelectionChanged += (_, _) =>
            {
                if (_refreshingObjects || _objects.SelectedItem is not ScreenshotAnnotation selected) return;
                if (IsStripEditing) SetStripMode(null);
                Session.SelectImageObject(selected);
            };
            Grid.SetRow(_objects, 3);
            panel.Children.Add(_objects);

            _bringFront = ScreenshotToolbar.SmallButton("AnimationBringFront", () => Session.MoveImageObject(true),
                ToolbarIcon.GetDefinition("AnimationPropertyBringFront"));
            _sendBack = ScreenshotToolbar.SmallButton("AnimationSendBack", () => Session.MoveImageObject(false),
                ToolbarIcon.GetDefinition("AnimationPropertySendBack"));
            _deleteObject =
                ScreenshotToolbar.SmallButton("ScreenshotDeleteAnnotation", () => Session.DeleteSelectedAnnotation());
            _clearObjects = ScreenshotToolbar.SmallButton("AnnotationClearAll", () => Session.ClearAnnotations());
            var background = new Button
            {
                [!ContentProperty] = LiveText.Resource("ImageEditorBackground"), Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Stretch, BorderThickness = default, FontSize = 12,
                Padding = new(2, 3), HorizontalContentAlignment = HorizontalAlignment.Left, Foreground = AppTheme.Muted,
            };
            background.Click += (_, _) =>
            {
                Session.ClearAnnotationSelection();
                Session.Tool = ScreenshotTool.Select;
                if (IsStripEditing) SetStripMode(null);
            };
            var actions = Section(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    background, new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 3,
                        Children = { _bringFront, _sendBack, _deleteObject, _clearObjects },
                    },
                },
            });
            Grid.SetRow(actions, 4);
            panel.Children.Add(actions);
            _inspector.Child = panel;
            Grid.SetColumn(_inspector, 2);
            Grid.SetRow(_inspector, 1);
            _editorRoot.Children.Add(_inspector);
            return;

            void AddTransform(string label, string icon, PinnedImageTransform operation)
            {
                transforms.Children.Add(ScreenshotToolbar.SmallButton(label, () => TransformImage(operation),
                    ToolbarIcon.GetDefinition(icon)));
            }

            static Border Section(Control content)
            {
                return new()
                {
                    BorderBrush = AppTheme.Outline, BorderThickness = new(0, 1, 0, 0), Padding = new(14, 7),
                    Child = content,
                };
            }
        }

        private static TextBlock Heading(string key)
        {
            return new()
            {
                [!TextBlock.TextProperty] = LiveText.Resource(key), FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold,
            };
        }

        private StackPanel BuildPalette()
        {
            var colors = new StackPanel { Spacing = 6 };
            colors.Children.Add(Heading("AnimationColor"));
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            foreach (var color in new[]
                     {
                         Colors.White, Colors.Black, Colors.Crimson, Colors.DarkOrange, Colors.Gold,
                         Colors.MediumSeaGreen, Colors.DodgerBlue, Colors.MediumPurple,
                     })
            {
                var chip = new Border
                {
                    Width = 18, Height = 18, CornerRadius = new(3), Background = new SolidColorBrush(color),
                    BorderBrush = AppTheme.Outline, BorderThickness = new(1),
                };
                var sample = new Border
                {
                    Padding = new(2), BorderThickness = new(1), CornerRadius = new(5), Child = chip,
                };
                _swatches.Add((color, sample));
                var button = new Button
                {
                    Content = sample, Background = Brushes.Transparent, BorderThickness = default, Padding = default,
                    Width = 24, Height = 24, MinWidth = 0, MinHeight = 0, Focusable = false,
                };
                ToolTip.SetTip(button, color.ToString());
                button.Click += (_, _) =>
                {
                    if (IsStripEditing) SetStripMode(null);
                    if (PanSelected) Session.SelectDrawingTool(ScreenshotTool.Brush);
                    _ = RunAsync(() => Session.UpdateSelectedStyleAsync(color));
                };
                chips.Children.Add(button);
            }

            colors.Children.Add(chips);
            return colors;
        }

        private static Grid ObjectItem(ScreenshotAnnotation annotation)
        {
            var definition = ScreenshotToolCatalog.Get(annotation.Tool);
            var panel = new Grid { ColumnDefinitions = new("16,*,14"), ColumnSpacing = 8 };
            var icon = new SvgIcon(ToolbarIcon.FindDefinition(definition.IconKey) ??
                                   ToolbarIcon.GetDefinition("AnimationSelection"));
            panel.Children.Add(icon);
            var name = new TextBlock
            {
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
            };
            if (!string.IsNullOrWhiteSpace(annotation.Text))
                name.Text = annotation.Text.ReplaceLineEndings(" ");
            else name.Bind(TextBlock.TextProperty, LiveText.Resource(definition.NameKey));
            Grid.SetColumn(name, 1);
            panel.Children.Add(name);
            var swatch = new Border
            {
                Width = 12, Height = 12, Background = new SolidColorBrush(annotation.Color), CornerRadius = new(3),
                BorderThickness = new(1), BorderBrush = AppTheme.Outline,
            };
            Grid.SetColumn(swatch, 2);
            panel.Children.Add(swatch);
            return panel;
        }

        private void ToggleInspector()
        {
            _showInspector = !_inspector.IsVisible;
            UpdateInspectorVisibility();
        }

        private void UpdateInspectorVisibility()
        {
            if (_inspectorToggle is not { } toggle) return;
            var visible = _showInspector ?? Bounds.Width >= 960;
            _inspector.IsVisible = visible;
            SetDocumentButtonState(toggle, visible);
            if (visible) RefreshInspector();
        }

        private void RefreshInspector()
        {
            if (!_inspector.IsVisible || _documentChanging || _refreshingObjects) return;
            _inspector.IsEnabled = Session is { IsBusy: false, IsDrawing: false };
            if (!_inspector.IsEnabled) return;
            foreach (var (color, sample) in _swatches)
                sample.BorderBrush = color == Session.Color ? AppTheme.Accent : Brushes.Transparent;
            if (Session.IsCanvasTextEditing) return;
            _refreshingObjects = true;
            try
            {
                var (objects, selected) = Session.ImageObjects;
                if (_displayedObjects.Length != objects.Count || !MatchesObjectList(objects))
                {
                    ScreenshotAnnotation[] next = [.. objects.Reverse()];
                    _objects.ItemsSource = next;
                    _displayedObjects = next;
                    _objectCount.Text = $"{objects.Count}";
                }

                _objects.SelectedItem = selected;
                _objects.Opacity = Session.AnnotationsVisible ? 1 : .5;
                _showObjects?.IsEnabled = objects.Count > 0;
                _clearObjects?.IsEnabled = objects.Count > 0;
                _deleteObject?.IsEnabled = Session.HasSelectedAnnotation;
                _bringFront?.IsEnabled = _objects.SelectedIndex > 0;
                _sendBack?.IsEnabled = _objects.SelectedIndex >= 0 && _objects.SelectedIndex < objects.Count - 1;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _showInspector = false;
                UpdateInspectorVisibility();
                SetEditorError(error);
            }
            finally
            {
                _refreshingObjects = false;
            }
        }

        private bool MatchesObjectList(IReadOnlyList<ScreenshotAnnotation> objects)
        {
            for (var index = 0; index < objects.Count; index++)
                if (!ReferenceEquals(objects[index], _displayedObjects[^(index + 1)]))
                    return false;
            return true;
        }
    }
}
