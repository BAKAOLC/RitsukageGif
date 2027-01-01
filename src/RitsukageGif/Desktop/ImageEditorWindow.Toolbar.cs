using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private readonly Border _rail = new()
        {
            Background = AppTheme.Surface, BorderBrush = AppTheme.Outline, BorderThickness = new(0, 0, 1, 0),
        };

        private Button? _inspectorToggle;
        private BindingExpressionBase? _modeBinding;
        private string? _modeKey;
        private TextBlock? _modeName, _panHint, _selectionSize;

        private void BuildDocumentToolbar(Button pan, Button crop, Button rows, Button columns, Button pin)
        {
            var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            commands.Children.Add(BuildMenus());
            commands.Children.Add(ScreenshotToolbar.SmallButton("EditorNew", () => _ = RunAsync(NewImageAsync)));
            commands.Children.Add(ScreenshotToolbar.SmallButton("EditorOpen", OpenImage));
            commands.Children.Add(ScreenshotToolbar.SmallButton("ImageEditorPaste", PasteImage,
                ToolbarIcon.GetDefinition("AnimationAddImage")));
            commands.Children.Add(ScreenshotToolbar.SmallButton("RecognizeText",
                () => Session.RequestRecognition(RecognitionMode.Text)));
            _inspectorToggle = ScreenshotToolbar.SmallButton("ImageEditorInspector", ToggleInspector,
                ToolbarIcon.GetDefinition("AnimationPropertiesToggle"));
            _modeKey = null;
            _modeName = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
            _panHint = new()
            {
                [!TextBlock.TextProperty] = LiveText.Resource("ImageEditorModeHint"),
                VerticalAlignment = VerticalAlignment.Center, Foreground = AppTheme.Muted,
            };
            _selectionSize = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = AppTheme.Muted };
            var context = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Orientation = Orientation.Horizontal, Spacing = 16, Children = { _modeName, _panHint, _selectionSize },
            };
            var tools = _toolbar.DockDocumentTools(commands, context, pin, _inspectorToggle);
            var adjust = ScreenshotToolbar.SmallButton("ToolbarAdjust", _toolbar.AdjustDocumentTools);
            pan.HorizontalAlignment = crop.HorizontalAlignment = rows.HorizontalAlignment =
                columns.HorizontalAlignment = adjust.HorizontalAlignment = HorizontalAlignment.Left;
            var palette = new StackPanel
            {
                Margin = new(7, 8), Spacing = 2,
                Children =
                {
                    pan, crop, rows, columns, Divider(), tools, Divider(), adjust,
                },
            };
            _rail.Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = palette,
            };
            if (_rail.Parent is null)
            {
                Grid.SetRow(_rail, 1);
                _editorRoot.Children.Add(_rail);
            }

            UpdateInspectorVisibility();
            return;

            static Border Divider()
            {
                return new() { Margin = new(2, 5), Background = AppTheme.Outline, Height = 1 };
            }
        }

        private Menu BuildMenus()
        {
            var menu = new Menu { Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
            var file = Group("AnimationFile");
            Add(file, "EditorNew", () => _ = RunAsync(NewImageAsync));
            Add(file, "EditorOpen", OpenImage);
            Add(file, "ImageEditorPaste", PasteImage);
            file.Items.Add(new Separator());
            Add(file, "ScreenshotSave", () => Session.RequestComplete(ScreenshotOutputAction.Save));
            Add(file, "ScreenshotQuickSave", () => Session.RequestComplete(ScreenshotOutputAction.QuickSave));
            Add(file, "CaptureActionCopyAndClose", () => Session.RequestComplete(ScreenshotOutputAction.Copy));
            Add(file, "DocumentExport", () => Session.RequestComplete(ScreenshotOutputAction.ExportPdf));
            if (ScreenshotPrintService.IsSupported)
                Add(file, "Print", () => Session.RequestComplete(ScreenshotOutputAction.Print));
            file.Items.Add(new Separator());
            Add(file, "Close", Close);

            var image = Group("AnimationImage");
            Add(image, "ImageEditorResize", RevealResize);
            Add(image, "ImageEditorStripCrop", () => SetStripMode(ImageStripAxis.Rows, true));
            Add(image, "ImageEditorDeleteRows", () => ToggleStrip(ImageStripAxis.Rows));
            Add(image, "ImageEditorDeleteColumns", () => ToggleStrip(ImageStripAxis.Columns));
            image.Items.Add(new Separator());
            Add(image, "PinnedImageRotateClockwise", () => TransformImage(PinnedImageTransform.RotateClockwise));
            Add(image, "PinnedImageRotateCounterclockwise",
                () => TransformImage(PinnedImageTransform.RotateCounterclockwise));
            Add(image, "AnimationFlipHorizontal", () => TransformImage(PinnedImageTransform.FlipHorizontal));
            Add(image, "AnimationFlipVertical", () => TransformImage(PinnedImageTransform.FlipVertical));
            image.Items.Add(new Separator());
            Add(image, "AnimationGrayscale", () => TransformImage(PinnedImageTransform.Grayscale));
            Add(image, "AnimationInvert", () => TransformImage(PinnedImageTransform.Invert));

            var tools = Group("AnimationTool");
            Add(tools, "RecognizeText", () => Session.RequestRecognition(RecognitionMode.Text));
            Add(tools, "CaptureActionCopyOcrText", () => ExecuteCommand(SelectionCommand.RecognizeTextAndCopy));
            Add(tools, "RecognizeBarcode", () => Session.RequestRecognition(RecognitionMode.Barcode));
            Add(tools, "CaptureActionTableRecognition", () => Session.RequestRecognition(RecognitionMode.Table));
            Add(tools, "CaptureActionFormulaRecognition", () => Session.RequestRecognition(RecognitionMode.Formula));
            Add(tools, "TranslationRun", () => Session.RequestTranslation());
            tools.Items.Add(new Separator());
            Add(tools, "AnnotationRenumber", () => Session.RenumberAnnotations());
            Add(tools, "AnnotationToggleVisibility", () => Session.ToggleAnnotations());
            Add(tools, "AnnotationClearAll", () => Session.ClearAnnotations());
            Add(tools, "ToolbarAdjust", _toolbar.AdjustDocumentTools);
            return menu;

            MenuItem Group(string key)
            {
                var group = new MenuItem { [!HeaderedSelectingItemsControl.HeaderProperty] = LiveText.Resource(key) };
                menu.Items.Add(group);
                return group;
            }

            static void Add(MenuItem group, string key, Action action)
            {
                var item = new MenuItem { [!HeaderedSelectingItemsControl.HeaderProperty] = LiveText.Resource(key) };
                item.Click += (_, _) => action();
                group.Items.Add(item);
            }
        }

        private void OpenImage()
        {
            _ = RunAsync(PickImageAsync);
        }

        private async Task NewImageAsync()
        {
            var dialog = new Window
            {
                [!TitleProperty] = LiveText.Resource("ImageEditorNewImage"),
                Width = 316, CanResize = false, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            var width = DimensionField("AnimationWidth");
            var height = DimensionField("AnimationHeight");
            width.Value = _empty ? 1280 : _sourceBounds.Width;
            height.Value = _empty ? 720 : _sourceBounds.Height;
            var accept = new Button { [!ContentProperty] = LiveText.Resource("EditorNew"), IsDefault = true };
            var cancel = new Button { [!ContentProperty] = LiveText.Resource("EditorCancel"), IsCancel = true };
            accept.Classes.Add("primary");
            accept.Click += (_, _) => dialog.Close(true);
            cancel.Click += (_, _) => dialog.Close(false);
            dialog.Content = new StackPanel
            {
                Margin = new(16), Spacing = 12,
                Children =
                {
                    Heading("AnimationImageSize"),
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 9,
                        Children =
                        {
                            width, new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center },
                            height, new TextBlock { Text = "px", VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                    new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal,
                        Spacing = 8, Children = { accept, cancel },
                    },
                },
            };
            if (!await dialog.ShowDialog<bool>(this)) return;
            var w = (int)(width.Value ?? 1);
            var h = (int)(height.Value ?? 1);
            if ((long)w * h > 128L * 1024 * 1024)
                throw new ArgumentException(UiText.Get("AnimationEditorImageTooLarge"));
            await LoadImageAsync((_, token) => Task.Run(() => BlankImage(w, h, token), token),
                initialStage: "Processing");
        }

        private void PasteImage()
        {
            if (PasteImageRequested is not { } paste) return;
            _ = RunAsync(() => LoadImageAsync(async (progress, token) =>
            {
                var png = await paste(token);
                return await Task.Run(() => progress.Decode(png, token), token);
            }));
        }

        private void RefreshContext()
        {
            var current = Session.SelectedTool ?? Session.Tool;
            var key = IsCropping
                ? "ImageEditorStripCrop"
                : _strip.Axis switch
                {
                    ImageStripAxis.Rows => "ImageEditorDeleteRows",
                    ImageStripAxis.Columns => "ImageEditorDeleteColumns",
                    _ => current == ScreenshotTool.Select ? "AnimationPan" : ScreenshotToolCatalog.Get(current).NameKey,
                };
            if (key != _modeKey)
            {
                _modeKey = key;
                _modeBinding?.Dispose();
                _modeBinding = _modeName?.Bind(TextBlock.TextProperty, LiveText.Resource(key));
                _panHint?.IsVisible = !IsStripEditing && current == ScreenshotTool.Select;
            }

            RefreshSelectionSize();
        }

        private void RefreshSelectionSize()
        {
            _selectionSize?.Text = IsStripEditing && HasStripSelection
                ? $"{EditBounds.Width:0} × {EditBounds.Height:0} px"
                : null;
        }
    }
}
