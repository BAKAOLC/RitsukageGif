using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;

namespace RitsukageGif.Desktop
{
    public sealed partial class MainWindow
    {
        private readonly Image _backgroundView = new()
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        };

        private readonly TextBlock _captureRate = new() { Text = "—", HorizontalAlignment = HorizontalAlignment.Right };
        private readonly TextBlock _frames = new() { Text = "—", HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Button _presetsButton = new() { [!ContentProperty] = LiveText.Resource("PresetsTitle") };

        private void BuildOriginalLayout()
        {
            ApplyBackground();
            using var iconStream = AssetLoader.Open(new("avares://RitsukageGif/!__AvaloniaDefaultWindowIcon"));
            Icon = new(iconStream);
            var root = new Grid();
            root.Children.Add(_backgroundView);
            var content = new Grid { RowDefinitions = new("*,Auto,Auto"), Margin = new(5) };
            var area = new Grid { ColumnDefinitions = new("110,*") };
            var left = new StackPanel
                { Spacing = 5, Margin = new(5, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            StyleButton(_record, 100);
            StyleButton(_select, 80);
            StyleButton(_presetsButton, 60);
            _presetsButton.Click += (_, _) => _presetsButton.ContextMenu?.Open(_presetsButton);
            left.Children.Add(_record);
            var selectionActions = new Grid { ColumnDefinitions = new("80,20"), Width = 100 };
            selectionActions.Children.Add(_select);
            StyleButton(_selectMenu, 20);
            _selectMenu.Padding = new(0);
            _selectMenu.Content = DropDownChevron.Create(_selectMenu);
            _selectMenu.Bind(ToolTip.TipProperty, LiveText.Resource("MainSourceMenu"));
            _selectMenu.Bind(AutomationProperties.NameProperty, LiveText.Resource("MainSourceMenu"));
            Grid.SetColumn(_selectMenu, 1);
            selectionActions.Children.Add(_selectMenu);
            left.Children.Add(selectionActions);
            left.Children.Add(_presetsButton);
            left.Children.Add(new TextBlock
                { [!TextBlock.TextProperty] = LiveText.Resource("ScaleDivisor"), Margin = new(0, 3, 0, 0) });
            left.Children.Add(_scale);
            left.Children.Add(new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("FrameRate") });
            left.Children.Add(_fps);
            left.Children.Add(new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("OutputFormat") });
            left.Children.Add(_format);
            foreach (var control in left.Children) control.HorizontalAlignment = HorizontalAlignment.Left;
            area.Children.Add(left);
            var stats = new Grid
            {
                RowDefinitions = new("25,25,25,Auto"),
                ColumnDefinitions = new("Auto,*"),
                Margin = new(5, 5, 0, 0),
            };
            Grid.SetColumn(stats, 1);
            stats.Children.Add(new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("EncodingProgress") });
            Grid.SetColumn(_frames, 1);
            stats.Children.Add(_frames);
            var rateLabel = new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("CaptureRate") };
            Grid.SetRow(rateLabel, 1);
            stats.Children.Add(rateLabel);
            Grid.SetRow(_captureRate, 1);
            Grid.SetColumn(_captureRate, 1);
            stats.Children.Add(_captureRate);
            var sizeLabel = new TextBlock { [!TextBlock.TextProperty] = LiveText.Resource("FileSize") };
            Grid.SetRow(sizeLabel, 2);
            stats.Children.Add(sizeLabel);
            Grid.SetColumn(_size, 1);
            Grid.SetRow(_size, 2);
            _size.Text = "—";
            _size.HorizontalAlignment = HorizontalAlignment.Right;
            stats.Children.Add(_size);
            StyleButton(_cancel, 90);
            _cancel.Height = 28;
            _cancel.HorizontalAlignment = HorizontalAlignment.Right;
            _cancel.Margin = new(0, 5, 0, 0);
            Grid.SetRow(_cancel, 3);
            Grid.SetColumnSpan(_cancel, 2);
            stats.Children.Add(_cancel);
            stats.VerticalAlignment = VerticalAlignment.Top;
            area.Children.Add(stats);
            _previewSurface.Width = 180;
            _previewSurface.Height = double.NaN;
            _previewSurface.MaxHeight = 130;
            _previewSurface.HorizontalAlignment = HorizontalAlignment.Right;
            _previewSurface.VerticalAlignment = VerticalAlignment.Bottom;
            // Separate rows reserve space for the controls even at large font scales.
            var upper = new Grid { RowDefinitions = new("Auto,Auto,*") };
            upper.Children.Add(area);
            ConfigureOutputSelector();
            Grid.SetRow(_outputSelector, 1);
            upper.Children.Add(_outputSelector);
            Grid.SetRow(_previewSurface, 2);
            _previewSurface.Margin = new(0, 5, 0, 0);
            upper.Children.Add(_previewSurface);
            content.Children.Add(upper);
            _regionText.FontSize = 11;
            _regionText.TextWrapping = TextWrapping.NoWrap;
            _regionText.TextTrimming = TextTrimming.CharacterEllipsis;
            _regionText.Margin = new(0, 3, 0, 2);
            Grid.SetRow(_regionText, 1);
            content.Children.Add(_regionText);
            Grid.SetRow(_status, 2);
            _status.FontSize = 11;
            _status.MaxHeight = 48;
            _status.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(_status);
            root.Children.Add(content);
            Content = root;
            _scale.Bind(ToolTip.TipProperty, LiveText.Resource("ScaleHint"));
            _fps.Bind(ToolTip.TipProperty, LiveText.Resource("FrameRateHint"));
            ToolTip.SetTip(_select, _regionText.Text);
            Closed += (_, _) => DisposeBackground();
        }

        private static void StyleButton(Button button, double width)
        {
            button.Width = width;
            button.Height = 35;
            button.FontSize = 12;
            button.MinHeight = 0;
            button.MinWidth = 0;
            button.Padding = new(3, 0);
            button.BorderThickness = new(1);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
        }
    }
}
