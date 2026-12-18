using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using PeekLet.Controls;

namespace PeekLet.Shell;

// The tray icon's menu, drawn by the app instead of the system: a one-pixel invisible window at the pointer gives the menu a
// foreground owner (so it closes when the user clicks elsewhere) and an anchor to open above.
internal sealed class TrayMenu
{
    private Window? _anchor;

    public Func<bool>? AutostartState { get; set; }
    public event Action? OpenFile, Settings, Autostart, Exit;

    public void Show(int x, int y)
    {
        if (_anchor is not null) return;
        var anchor = _anchor = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false,
            Topmost = true, ResizeMode = ResizeMode.NoResize, Width = 1, Height = 1, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000, Top = -30000
        };
        anchor.Show();
        var handle = new WindowInteropHelper(anchor).Handle;
        Native.SetWindowPos(handle, IntPtr.Zero, x, y, 1, 1, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        Native.ForceForeground(handle);
        anchor.Activate();

        var menu = PeekMenu.Create();
        menu.Items.Add(PeekMenu.Item("Open file…", "\uE8E5", () => OpenFile?.Invoke()));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Settings", "\uE713", () => Settings?.Invoke()));
        menu.Items.Add(PeekMenu.Item("Start with Windows", null, () => Autostart?.Invoke(), isChecked: AutostartState?.Invoke() == true));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Exit PeekLet", "\uE7E8", () => Exit?.Invoke()));
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Top;
        menu.Closed += (_, _) =>
        {
            _anchor = null;
            // After the click has been handled, so the command that was chosen still runs with the window alive.
            anchor.Dispatcher.BeginInvoke(anchor.Close);
        };
        menu.IsOpen = true;
    }
}
