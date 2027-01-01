using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    internal static class ListItemTemplate
    {
        private static readonly ILogger Logger = LogHub.GetLogger("Desktop.ListItem");

        public static FuncDataTemplate Create<T>(Func<T, Control> render)
        {
            // Avalonia clears Content before ContentTemplate when recycling a container.
            return new(typeof(T), (item, _) =>
            {
                if (item is not T value) return null;
                try
                {
                    return render(value);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Logger.ZLogError(error, $"Failed to render list item. Type={typeof(T).Name}");
                    return new TextBlock
                    {
                        [!TextBlock.TextProperty] = LiveText.Resource("ListItemUnavailable"),
                        Foreground = AppTheme.Error, TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                }
            });
        }
    }
}
