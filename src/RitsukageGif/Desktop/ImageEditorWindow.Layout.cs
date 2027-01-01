using Avalonia.Controls;

namespace RitsukageGif.Desktop
{
    internal static class EditorWindowLayout
    {
        internal static void Initialize(Window editor)
        {
            editor.Width = 1280;
            editor.Height = 800;
            editor.MinWidth = 840;
            editor.MinHeight = 560;
            Fit(editor);
            editor.Opened += (_, _) => Fit(editor);
        }

        private static void Fit(Window editor)
        {
            if ((editor.Screens.ScreenFromWindow(editor) ?? editor.Screens.Primary) is not { } screen) return;
            var width = Math.Max(1, screen.WorkingArea.Width / screen.Scaling - 24);
            var height = Math.Max(1, screen.WorkingArea.Height / screen.Scaling - 48);
            editor.MinWidth = Math.Min(840, width);
            editor.MinHeight = Math.Min(560, height);
            editor.Width = Math.Min(editor.Width, width);
            editor.Height = Math.Min(editor.Height, height);
        }
    }
}
