using System.Windows;
using System.Windows.Controls;

namespace PeekLet.Controls;

// Builds context menus in the app's flyout style (Resources/MenuStyles.xaml): rows with a Segoe Fluent glyph, an optional
// shortcut hint on the right, and check marks for toggles.
internal static class PeekMenu
{
    public static ContextMenu Create()
        => new() { Style = (Style)Application.Current.FindResource("PeekMenuStyle") };

    public static MenuItem Item(string header, string? glyph, Action click, string? gesture = null, bool? isChecked = null, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            Style = (Style)Application.Current.FindResource("PeekMenuItemStyle"),
            InputGestureText = gesture ?? "",
            IsEnabled = enabled,
            IsCheckable = isChecked is not null,
            IsChecked = isChecked ?? false
        };
        if (glyph is not null)
            item.Icon = new TextBlock { Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons"), FontSize = 14 };
        item.Click += (_, _) => click();
        return item;
    }

    public static Separator Divider()
        => new() { Style = (Style)Application.Current.FindResource("PeekMenuSeparatorStyle") };
}
