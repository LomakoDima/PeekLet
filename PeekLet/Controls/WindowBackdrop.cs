using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PeekLet.Controls;

// The glass behind the player: the Windows 11 acrylic material (blurred, tinted wallpaper and windows behind the card),
// rounded corners and the system shadow, all drawn by the window manager, so the window itself stays an ordinary,
// cheap, opaque-free WPF window. Windows 10 and early 11 builds have no such backdrop; the caller keeps its more opaque
// surface there.
internal static class WindowBackdrop
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmSystemBackdropType = 38;
    private const int BackdropMica = 2, BackdropAcrylic = 3; // acrylic: the transient-window material
    private const int CornerRound = 2;

    // The documented backdrop attribute arrived in Windows 11 22H2.
    public static bool IsSupported => Environment.OSVersion.Version.Build >= 22621;

    // Returns true when the glass is on, so the window can lay a translucent surface over it instead of an opaque one.
    public static bool TryApply(Window window, bool dark = true, bool mica = false)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        Set(handle, DwmUseImmersiveDarkMode, dark ? 1 : 0);
        Set(handle, DwmWindowCornerPreference, CornerRound);
        if (!IsSupported) return false;
        try
        {
            if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target }) target.BackgroundColor = Colors.Transparent;
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(handle, ref margins);
            return Set(handle, DwmSystemBackdropType, mica ? BackdropMica : BackdropAcrylic);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // Dark title area, rounded corners and the system shadow, without any transparent material: for windows that draw
    // their own opaque surface (the picture viewer).
    public static void ApplyRounded(Window window, bool rounded = true)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        Set(handle, DwmUseImmersiveDarkMode, 1);
        Set(handle, DwmWindowCornerPreference, rounded ? CornerRound : 1 /* do not round */);
    }

    private static bool Set(IntPtr handle, int attribute, int value)
    {
        try { return DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)) == 0; }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
}
