using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Editing;

namespace RitsukageGif.Desktop
{
    internal sealed partial class PresetEditorWindow
    {
        private sealed class BreakpointMargin : AbstractMargin
        {
            private readonly PresetEditorWindow _owner;
            private int _hovered;

            internal BreakpointMargin(PresetEditorWindow owner)
            {
                _owner = owner;
                Width = 22;
                Cursor = new(StandardCursorType.Hand);
            }

            public override void Render(DrawingContext context)
            {
                context.FillRectangle(Brushes.Transparent, new(Bounds.Size));
                if (TextView is not { VisualLinesValid: true } view) return;
                foreach (var line in view.VisualLines)
                {
                    var number = line.FirstDocumentLine.LineNumber;
                    var y = line.VisualTop - view.ScrollOffset.Y + line.Height / 2;
                    if (_owner._colors.Breakpoints.Contains(number))
                        context.DrawEllipse(AppTheme.Error, null, new(11, y), 5, 5);
                    else if (number == _hovered)
                        context.DrawEllipse(AppTheme.Muted, null, new(11, y), 4, 4);
                }
            }

            protected override void OnTextViewVisualLinesChanged()
            {
                InvalidateVisual();
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                var line = LineAt(e.GetPosition(this).Y);
                if (_hovered == line) return;
                _hovered = line;
                InvalidateVisual();
            }

            protected override void OnPointerExited(PointerEventArgs e)
            {
                _hovered = 0;
                InvalidateVisual();
            }

            protected override void OnPointerPressed(PointerPressedEventArgs e)
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                var line = LineAt(e.GetPosition(this).Y);
                if (line == 0) return;
                e.Handled = true;
                _owner.ToggleBreakpoint(line);
                _owner._editor.Focus();
                InvalidateVisual();
            }

            private int LineAt(double y)
            {
                if (TextView is not { VisualLinesValid: true } view) return 0;
                y += view.ScrollOffset.Y;
                foreach (var line in view.VisualLines)
                    if (y >= line.VisualTop && y < line.VisualTop + line.Height)
                        return line.FirstDocumentLine.LineNumber;

                return 0;
            }
        }
    }
}
