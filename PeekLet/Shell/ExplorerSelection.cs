using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PeekLet.Shell;

// Asks Explorer what is selected, the way Explorer itself answers scripts: through the Shell's window list
// (IShellWindows), one entry per Explorer window or tab, each with a view that knows its selection. Works for the
// desktop as well. Everything here must run on an STA thread (see ShellWatcher).
internal static class ExplorerSelection
{
    private static readonly Guid SidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IidShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static IShellWindows? _windows;

    // Classes of the control that has the keyboard focus in an Explorer window when it is the file list. Anything else
    // (a rename box, the address bar, the search box) means keys are for typing.
    private static readonly HashSet<string> FileListClasses = new(StringComparer.Ordinal)
    {
        "DirectUIHWND", "SysListView32", "SHELLDLL_DefView", "UIItemsView"
    };

    public static string FocusClass(IntPtr foreground)
    {
        var info = new Native.GuiThreadInfo { Size = Marshal.SizeOf<Native.GuiThreadInfo>() };
        var thread = Native.GetWindowThreadProcessId(foreground, out _);
        return thread != 0 && Native.GetGUIThreadInfo(thread, ref info) && info.Focus != IntPtr.Zero
            ? Native.ClassNameOf(info.Focus)
            : "";
    }

    public static bool IsFileListFocused(IntPtr foreground, out string focusClass)
    {
        focusClass = FocusClass(foreground);
        // No focus control reported: Explorer is between two controls; treat as the list rather than miss the key.
        return focusClass.Length == 0 || FileListClasses.Contains(focusClass);
    }

    // The file to preview in the window (or desktop) that has the foreground: the focused item if it is selected and
    // wanted, else the first selected wanted file. Null when nothing previewable is selected.
    public static string? GetSelectedFile(IntPtr foreground, Func<string, bool> isWanted)
    {
        try
        {
            var paths = GetSelectedPaths(foreground);
            return paths.FirstOrDefault(isWanted);
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Debug.WriteLine($"Explorer selection unavailable: {exception.Message}");
            _windows = null; // Explorer may have restarted; ask for a fresh window list next time
            return null;
        }
    }

    private static List<string> GetSelectedPaths(IntPtr foreground)
    {
        var result = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        dynamic? view = FindView(foreground);
        Diag.Log($"  view found {clock.Elapsed.TotalMilliseconds:0.0} ms");
        if (view is null) return result;

        return ReadSelection(view, clock);
    }

    // Binding dynamic COM calls is the slow part of the first lookup; the desktop's view answers the very same calls, so
    // running them once at startup leaves the first real lookup (the user's first Space) with nothing to bind.
    public static void WarmUp()
    {
        try
        {
            _windows ??= (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"))!)!;
            dynamic? view = FindDesktopView();
            if (view is null) return;
            ReadSelection(view, System.Diagnostics.Stopwatch.StartNew());
            dynamic items = view.Document.Folder.Items();
            if ((int)items.Count > 0) _ = (string?)items.Item(0).Path;
            IsActiveTab(view);
        }
        catch (Exception exception) { Debug.WriteLine($"Explorer warm-up: {exception.Message}"); }
    }

    private static List<string> ReadSelection(dynamic view, System.Diagnostics.Stopwatch clock)
    {
        var result = new List<string>();
        dynamic document = view.Document;
        string? focused = null;
        try { focused = (string?)document.FocusedItem?.Path; } catch (COMException) { /* no focused item */ }
        Diag.Log($"  focused item {clock.Elapsed.TotalMilliseconds:0.0} ms");
        dynamic items = document.SelectedItems();
        int count = items.Count;
        Diag.Log($"  selected items ({count}) {clock.Elapsed.TotalMilliseconds:0.0} ms");
        for (var i = 0; i < count; i++)
        {
            string? path = items.Item(i).Path;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            // The focused selected item first: with several selected, that is the one the user means.
            if (path.Equals(focused, StringComparison.OrdinalIgnoreCase)) result.Insert(0, path);
            else result.Add(path);
        }
        return result;
    }

    private static object? FindView(IntPtr foreground)
    {
        _windows ??= (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"))!)!;
        if (Native.ClassNameOf(foreground) is "Progman" or "WorkerW") return FindDesktopView();

        object? firstMatch = null;
        var count = _windows.Count;
        for (var i = 0; i < count; i++)
        {
            object? window;
            try { window = _windows.Item(i); }
            catch (COMException) { continue; }
            if (window is null) continue;
            dynamic dynamicWindow = window;
            long handle;
            try { handle = dynamicWindow.HWND; }
            catch (COMException) { continue; }
            if (handle != foreground.ToInt64()) continue;

            // Tabs share one top-level window: the one on screen is the tab whose own window is visible.
            if (IsActiveTab(window)) return window;
            firstMatch ??= window;
        }
        return firstMatch;
    }

    private static object? FindDesktopView()
    {
        object location = 0; // CSIDL_DESKTOP
        object empty = Type.Missing;
        return _windows!.FindWindowSW(ref location, ref empty, 8 /* SWC_DESKTOP */, out _, 1 /* SWFO_NEEDDISPATCH */);
    }

    private static bool IsActiveTab(object window)
    {
        try
        {
            var provider = (IServiceProvider)window;
            var service = SidTopLevelBrowser;
            var iid = IidShellBrowser;
            provider.QueryService(ref service, ref iid, out var browser);
            try
            {
                var oleWindow = (IOleWindow)Marshal.GetObjectForIUnknown(browser);
                oleWindow.GetWindow(out var tab);
                return Native.IsWindowVisible(tab);
            }
            finally { Marshal.Release(browser); }
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException)
        {
            return true; // not a tabbed window: the only view
        }
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid riid, out IntPtr result);
    }

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleWindow
    {
        void GetWindow(out IntPtr window);
        void ContextSensitiveHelp(bool enterMode);
    }

    // The Shell's list of open Explorer windows. The members must stay in this order: it is the COM vtable.
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? Item([In, MarshalAs(UnmanagedType.Struct)] object index);
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object _NewEnum();
        void Register([In, MarshalAs(UnmanagedType.IDispatch)] object window, int hwnd, int shellWindowClass, out int cookie);
        void RegisterPending(int threadId, [In, MarshalAs(UnmanagedType.Struct)] ref object location,
            [In, MarshalAs(UnmanagedType.Struct)] ref object locationRoot, int shellWindowClass, out int cookie);
        void Revoke(int cookie);
        void OnNavigate(int cookie, [In, MarshalAs(UnmanagedType.Struct)] ref object location);
        void OnActivated(int cookie, [MarshalAs(UnmanagedType.VariantBool)] bool active);
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object location,
            [In, MarshalAs(UnmanagedType.Struct)] ref object locationRoot, int shellWindowClass, out int hwnd, int options);
    }
}
