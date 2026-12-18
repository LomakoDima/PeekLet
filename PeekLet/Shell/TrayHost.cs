using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PeekLet.Shell;

// The part of the app that is always there: a message-only window (it receives the tray icon's clicks and the paths that a
// second launch forwards) and the notification-area icon with its menu. No Windows Forms: the icon is the plain
// Shell_NotifyIcon API and the menu is a native popup, dark when Windows is.
internal sealed class TrayHost : IDisposable
{
    private const int WmApp = 0x8000;
    private const int TrayMessage = WmApp + 1;
    private const int WmLButtonUp = 0x0202, WmRButtonUp = 0x0205, WmContextMenu = 0x007B;
    private const uint NimAdd = 0, NimDelete = 2;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4;
    private const uint MfString = 0, MfSeparator = 0x800, MfChecked = 8;
    private const uint TpmReturnCmd = 0x100, TpmRightButton = 2, TpmBottomAlign = 0x20;

    public const int CommandOpen = 1, CommandSettings = 2, CommandAutostart = 3, CommandExit = 4;

    private readonly HwndSource _source;
    private readonly uint _taskbarCreated;
    private readonly string _tip;
    private IntPtr _icon;
    private bool _added;

    public TrayHost(string windowName, string tip)
    {
        _tip = tip;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _source = new HwndSource(new HwndSourceParameters(windowName) { ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */, Width = 0, Height = 0 });
        _source.AddHook(WindowProc);
        EnableDarkMenus();
    }

    public IntPtr Handle => _source.Handle;

    public event Action? OpenFileRequested, SettingsRequested, ExitRequested, AutostartToggled;
    // Raised on the UI thread with the path another launch asked to preview.
    public event Action<string>? PathReceived;
    public Func<bool>? AutostartState { get; set; }
    // When set, the menu is drawn by the app (screen position of the click); otherwise the system's own popup menu is used.
    public Action<int, int>? CustomMenu { get; set; }

    public void Show()
    {
        if (_added) return;
        _icon = LoadIcon();
        _added = Notify(NimAdd);
    }

    private bool Notify(uint message)
    {
        var data = new NotifyIconData
        {
            Size = Marshal.SizeOf<NotifyIconData>(),
            Window = Handle,
            Id = 1,
            Flags = NifMessage | NifIcon | NifTip,
            CallbackMessage = TrayMessage,
            Icon = _icon,
            Tip = _tip
        };
        return Shell_NotifyIcon(message, ref data);
    }

    private static IntPtr LoadIcon()
    {
        var path = Environment.ProcessPath;
        if (path is null) return IntPtr.Zero;
        var small = new IntPtr[1];
        // The size of the notification-area icon, picked by the system for the display's scale.
        return ExtractIconEx(path, 0, null, small, 1) > 0 ? small[0] : IntPtr.Zero;
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == TrayMessage)
        {
            var mouse = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouse == WmLButtonUp) { SettingsRequested?.Invoke(); handled = true; }
            else if (mouse is WmRButtonUp or WmContextMenu) { ShowMenu(); handled = true; }
        }
        else if (message == _taskbarCreated)
        {
            // Explorer restarted: its notification area is empty again.
            _added = false;
            Show();
        }
        else if (message == Native.WM_COPYDATA)
        {
            var data = Marshal.PtrToStructure<Native.CopyData>(lParam);
            if (data.Size > 0 && data.Pointer != IntPtr.Zero)
            {
                var text = Marshal.PtrToStringUni(data.Pointer, data.Size / 2).TrimEnd('\0');
                _ = _source.Dispatcher.BeginInvoke(() => PathReceived?.Invoke(text));
            }
            handled = true;
            return new IntPtr(1);
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        if (CustomMenu is { } custom)
        {
            Native.GetCursorPos(out var point);
            _ = _source.Dispatcher.BeginInvoke(() => custom(point.X, point.Y));
            return;
        }
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MfString, CommandOpen, "Open file…");
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CommandSettings, "Settings");
            AppendMenu(menu, MfString | (AutostartState?.Invoke() == true ? MfChecked : 0), CommandAutostart, "Start with Windows");
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CommandExit, "Exit PeekLet");

            Native.GetCursorPos(out var at);
            SetForegroundWindow(Handle); // required for the menu to close when the user clicks elsewhere
            var command = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton | TpmBottomAlign, at.X, at.Y, 0, Handle, IntPtr.Zero);
            PostMessage(Handle, 0, IntPtr.Zero, IntPtr.Zero);
            switch (command)
            {
                case CommandOpen: OpenFileRequested?.Invoke(); break;
                case CommandSettings: SettingsRequested?.Invoke(); break;
                case CommandAutostart: AutostartToggled?.Invoke(); break;
                case CommandExit: ExitRequested?.Invoke(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    // Lets popup menus follow the Windows dark mode (uxtheme exports these only by number).
    private static void EnableDarkMenus()
    {
        try
        {
            var uxtheme = LoadLibrary("uxtheme.dll");
            if (uxtheme == IntPtr.Zero) return;
            var setMode = GetProcAddress(uxtheme, new IntPtr(135));
            var flush = GetProcAddress(uxtheme, new IntPtr(136));
            if (setMode != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<SetPreferredAppMode>(setMode)(1 /* AllowDark: follow the system */);
            if (flush != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<FlushMenuThemes>(flush)();
        }
        catch (Exception exception) { Debug.WriteLine($"Dark menus unavailable: {exception.Message}"); }
    }

    // Hands a path to the running instance (found by its window name). False when none answers.
    public static bool SendPath(string windowName, string path)
    {
        var window = Native.FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, windowName);
        if (window == IntPtr.Zero) return false;
        var text = Marshal.StringToHGlobalUni(path + "\0");
        try
        {
            var data = new Native.CopyData { Data = IntPtr.Zero, Size = (path.Length + 1) * 2, Pointer = text };
            return Native.SendMessageTimeout(window, Native.WM_COPYDATA, IntPtr.Zero, ref data, 0x2, 3000, out _);
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    public void Dispose()
    {
        if (_added) Notify(NimDelete);
        _added = false;
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _source.RemoveHook(WindowProc);
        _source.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPreferredAppMode(int mode);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void FlushMenuThemes();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public IntPtr Window;
        public uint Id, Flags, CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
}
