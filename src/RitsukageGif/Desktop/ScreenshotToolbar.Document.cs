using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ScreenshotToolbar
    {
        internal Control DockDocumentTools(Control commands, Control context, Control pin, Control inspector)
        {
            _toolStrip.Children.Remove(_annotationTools);
            _annotationTools.Orientation = Orientation.Vertical;
            _commandRow.Children.Remove(_toolStrip);
            _commandRow.Children.Remove(_more);
            _commandRow.Children.Insert(_commandRow.Children.Count - 1, _redo);
            _commandRow.Children.Add(_outputButton);
            _commandScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            var commandBar = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 4 };
            var end = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 2, Children = { _more, pin, inspector },
            };
            var strip = (Border)_body.Children[0];
            strip.BorderThickness = default;
            strip.CornerRadius = default;
            strip.Padding = default;
            strip.HorizontalAlignment = HorizontalAlignment.Stretch;
            _body.Children.Clear();
            Grid.SetColumn(strip, 1);
            Grid.SetColumn(end, 2);
            commandBar.Children.Add(commands);
            commandBar.Children.Add(strip);
            commandBar.Children.Add(end);

            var options = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
            _contextFrame.BorderThickness = default;
            _contextFrame.CornerRadius = default;
            _contextFrame.Padding = default;
            _contextFrame.VerticalAlignment = VerticalAlignment.Center;
            var propertyScroll = new ScrollViewer
            {
                Content = _contextFrame, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            Grid.SetColumn(propertyScroll, 1);
            options.Children.Add(context);
            options.Children.Add(propertyScroll);
            _body.Spacing = 0;
            _body.Children.Add(Band(commandBar, 6, 4));
            _body.Children.Add(Band(options, 12, 2));
            _body.Children.Add(_error);
            HorizontalAlignment = HorizontalAlignment.Stretch;
            return _annotationTools;

            static Border Band(Control content, double x, double y)
            {
                return new()
                {
                    Child = content, Background = AppTheme.Surface, BorderBrush = AppTheme.Outline,
                    BorderThickness = new(0, 0, 0, 1), Padding = new(x, y), MinHeight = 40,
                };
            }
        }

        internal void RefreshDocument()
        {
            Opacity = 1;
            _outputButton.IsVisible = _session.CanOutputHdr;
            if (_propertyPresenter.Content is AnnotationPropertyView properties)
                properties.MaxWidth = double.PositiveInfinity;
        }

        internal void AdjustDocumentTools()
        {
            _ = EditToolbarAsync(true);
        }
    }
}
