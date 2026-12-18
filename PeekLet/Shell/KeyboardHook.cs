using System.Diagnostics;
using System.Threading.Channels;
using PeekLet.Services;

namespace PeekLet.Shell;

public enum PreviewTrigger { Space, Hotkey, Navigation }

// A keystroke that may mean "preview the selected file", stamped at the moment the hook saw it so the whole path to the
// first frame can be timed.
internal readonly record struct TriggerEvent(PreviewTrigger Trigger, IntPtr Foreground, long Timestamp);

// A low-level keyboard hook on a thread of its own, so a busy UI can never delay the keyboard of the whole system. The
// hook only ever looks: it never swallows a key. For every key it first answers "is the foreground window Explorer or the
// desktop, and is this one of my keys?" with a few integer comparisons; only then does it hand the event on to be examined
// properly (what is selected, what has focus) elsewhere.
internal sealed class KeyboardHook : IDisposable
{
    private readonly Native.LowLevelKeyboardProc _callback;
    private readonly Channel<TriggerEvent> _events = Channel.CreateBounded<TriggerEvent>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private int _armedKey;

    // Both are replaced as a whole, so the hook thread reads a consistent value without locking.
    private volatile bool _spaceEnabled = true;
    private volatile bool _navigationEnabled;
    private Hotkey? _alternative;

    public KeyboardHook() => _callback = Callback;

    public ChannelReader<TriggerEvent> Events => _events.Reader;

    public bool SpaceEnabled { get => _spaceEnabled; set => _spaceEnabled = value; }
    // While the preview is open, the arrow keys pressed in Explorer move the selection: re-read it.
    public bool NavigationEnabled { get => _navigationEnabled; set => _navigationEnabled = value; }
    public Hotkey? Alternative { get => _alternative; set => _alternative = value; }

    public void Start()
    {
        if (_thread is not null) return;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = Native.GetCurrentThreadId();
            _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _callback, Native.GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) Debug.WriteLine($"Keyboard hook failed: {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            ready.Set();
            while (Native.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        })
        { IsBackground = true, Name = "PeekLet keyboard hook" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(2000);
    }

    private unsafe IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var message = (int)wParam;
            var info = (int*)lParam; // vkCode, scanCode, flags, time
            var key = info[0];
            // Injected keys (remote desktop, on-screen keyboard, accessibility tools) count like physical ones.
            if (message is Native.WM_KEYUP or Native.WM_SYSKEYUP)
            {
                if (key == _armedKey) _armedKey = 0;
            }
            else if (message is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN && key != _armedKey)
            {
                // Auto-repeat of a held key sends the same keydown again; it must not start another preview.
                Examine(key);
            }
        }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void Examine(int key)
    {
        var alternative = _alternative;
        var isSpace = key == Native.VK_SPACE && _spaceEnabled;
        var isAlternative = alternative is { } hotkey && key == hotkey.VirtualKey;
        var isNavigation = _navigationEnabled && key is >= 0x21 and <= 0x28; // page, end, home, arrows
        if (!isSpace && !isAlternative && !isNavigation) return;

        var foreground = Native.GetForegroundWindow();
        if (!IsShellWindow(foreground))
        {
            Diag.Log($"key {key:X} ignored: foreground '{Native.ClassNameOf(foreground)}' is not Explorer");
            return;
        }

        var modifiers = CurrentModifiers();
        PreviewTrigger? trigger = null;
        if (isAlternative && modifiers == alternative!.Value.Modifiers) trigger = PreviewTrigger.Hotkey;
        else if (isSpace && modifiers == HotkeyModifiers.None) trigger = PreviewTrigger.Space;
        else if (isNavigation && modifiers == HotkeyModifiers.None) trigger = PreviewTrigger.Navigation;
        if (trigger is null) return;

        if (trigger != PreviewTrigger.Navigation) _armedKey = key;
        _events.Writer.TryWrite(new TriggerEvent(trigger.Value, foreground, Stopwatch.GetTimestamp()));
    }

    // Explorer's own windows and the desktop: the only places where a selected file means something to us.
    internal static bool IsShellWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        return Native.ClassNameOf(window) is "CabinetWClass" or "Progman" or "WorkerW";
    }

    private static HotkeyModifiers CurrentModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if ((Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0) modifiers |= HotkeyModifiers.Ctrl;
        if ((Native.GetAsyncKeyState(Native.VK_MENU) & 0x8000) != 0) modifiers |= HotkeyModifiers.Alt;
        if ((Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0) modifiers |= HotkeyModifiers.Shift;
        if ((Native.GetAsyncKeyState(Native.VK_LWIN) & 0x8000) != 0 || (Native.GetAsyncKeyState(Native.VK_RWIN) & 0x8000) != 0)
            modifiers |= HotkeyModifiers.Win;
        return modifiers;
    }

    public void Dispose()
    {
        _events.Writer.TryComplete();
        if (_thread is null) return;
        Native.PostThreadMessage(_threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
    }
}
