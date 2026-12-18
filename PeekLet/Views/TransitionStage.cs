using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using PeekLet.Shell;

namespace PeekLet.Views;

// What the user sees while the picture window changes size. Resizing a real window every frame can never be smooth (the
// window system and WPF each draw at their own moment, so edges and picture shake against each other). So the real window
// jumps to its final size out of sight, and this click-through window — a rounded card holding two snapshots — grows from
// the old rectangle to the new one and dissolves from the old picture into the new, all drawn by WPF in one piece.
internal sealed class TransitionStage : Window
{
    private readonly Canvas _canvas = new();
    private readonly Grid _card = new();
    private readonly Border _surface = new() { Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x13)) };
    private readonly Border _old = new();
    private readonly Border _new = new();
    private Native.Rect _origin;
    private bool _shown;
    private Action? _completed;
    private double _scale = 1;

    public TransitionStage()
    {
        WindowStyle = WindowStyle.None;
        // Not a layered window: those are copied through the processor every frame (a large card then misses frames). The
        // frame is extended over the whole window instead, so the GPU composes its transparency like any other window.
        AllowsTransparency = false;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = 8;
        Height = 8;
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;

        _card.Children.Add(_surface);
        _card.Children.Add(_old);
        _card.Children.Add(_new);
        _card.ClipToBounds = false;
        // Two full pictures scaled every frame: the cheap filter keeps each frame inside the display's budget (the pictures
        // are in motion and dissolving, where the difference can't be seen).
        RenderOptions.SetBitmapScalingMode(_card, BitmapScalingMode.Linear);
        RenderOptions.SetCachingHint(_card, CachingHint.Cache);
        _canvas.Children.Add(_card);
        Content = _canvas;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLong(handle, -20);
            // Click-through, never activated, absent from Alt+Tab.
            SetWindowLong(handle, -20, style | 0x20 /* TRANSPARENT */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */);
            if (HwndSource.FromHwnd(handle) is { CompositionTarget: { } target }) target.BackgroundColor = Colors.Transparent;
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(handle, ref margins);
            int square = 1, noBorder = unchecked((int)0xFFFFFFFE), on = 1;
            DwmSetWindowAttribute(handle, 33 /* CORNER_PREFERENCE */, ref square, 4);
            DwmSetWindowAttribute(handle, 34 /* BORDER_COLOR */, ref noBorder, 4);
            DwmSetWindowAttribute(handle, 3 /* TRANSITIONS_FORCEDISABLED */, ref on, 4);
        };
    }

    public bool IsRunning { get; private set; }

    private static ImageBrush Brush(BitmapSource shot) => new(shot)
    {
        Stretch = Stretch.UniformToFill,
        AlignmentX = AlignmentX.Center,
        AlignmentY = AlignmentY.Center,
    };

    // Puts the card over the old window, showing the old picture, and shows the stage.
    public void Place(Native.Rect from, Native.Rect to, BitmapSource oldShot, double cornerDip)
    {
        Cancel();
        if (!IsVisible) Show();
        var handle = new WindowInteropHelper(this).EnsureHandle();
        _scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _origin = new Native.Rect
        {
            Left = Math.Min(from.Left, to.Left), Top = Math.Min(from.Top, to.Top),
            Right = Math.Max(from.Right, to.Right), Bottom = Math.Max(from.Bottom, to.Bottom),
        };
        _old.Background = Brush(oldShot);
        _surface.CornerRadius = _old.CornerRadius = _new.CornerRadius = new CornerRadius(cornerDip);
        _old.Opacity = 1;
        _old.BeginAnimation(OpacityProperty, null);
        _new.Background = null;
        _new.Opacity = 0;
        Position(from);
        Native.SetWindowPos(handle, new IntPtr(-1) /* TOPMOST */, _origin.Left, _origin.Top, _origin.Width, _origin.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        _shown = true;
    }

    // The motion is computed per display frame, for the moment that frame reaches the screen (DWM's next vertical blank),
    // not for the moment WPF happens to tick: WPF ticks every 7-12 ms whatever the display does, so positions computed at
    // tick time land on screen in long and short strides. Here every shown frame advances by exactly its share.
    private Native.Rect _from, _to;
    private double _milliseconds;
    private long _startVBlank, _lastVBlank;
    private bool _landing;

    public void Run(BitmapSource newShot, Native.Rect from, Native.Rect to, int milliseconds, Action completed)
    {
        _new.Background = Brush(newShot);
        _completed = completed;
        _from = from;
        _to = to;
        // PEEKLET_SLOWMO=8 plays the transition eight times slower, to look at it frame by frame.
        _milliseconds = milliseconds * (double.TryParse(Environment.GetEnvironmentVariable("PEEKLET_SLOWMO"), out var slow) && slow > 0 ? slow : 1);
        _startVBlank = _lastVBlank = 0;
        _landing = false;
        IsRunning = true;
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!IsRunning) { CompositionTarget.Rendering -= OnFrame; return; }
        var vblank = NextVBlank(out var frequency);
        if (vblank == _lastVBlank) return; // this display frame is already drawn
        if (Diag.Enabled && _lastVBlank != 0) Diag.Log($"  stage frame +{(vblank - _lastVBlank) * 1000.0 / frequency:0.0} ms w={_card.Width:0}");
        _lastVBlank = vblank;
        // The clock starts with the first frame that shows the card moving, so the work of starting can't eat the motion.
        if (_startVBlank == 0) _startVBlank = vblank;
        var elapsed = (vblank - _startVBlank) * 1000.0 / frequency;
        var t = Math.Clamp(elapsed / _milliseconds, 0, 1);
        var k = Ease(t);
        Canvas.SetLeft(_card, Lerp(_from.Left, _to.Left, k) - _origin.Left / _scale);
        Canvas.SetTop(_card, Lerp(_from.Top, _to.Top, k) - _origin.Top / _scale);
        _card.Width = Lerp(_from.Width, _to.Width, k);
        _card.Height = Lerp(_from.Height, _to.Height, k);
        // The old picture leaves early and completely; the new one comes in on the window's own dark surface, so nothing of
        // the old picture is left around the new one.
        var gone = Math.Clamp(elapsed / (_milliseconds * 0.32), 0, 1);
        _old.Opacity = 1 - gone * gone * (3 - 2 * gone);
        var f = Math.Clamp((elapsed - _milliseconds * 0.14) / (_milliseconds * 0.42), 0, 1);
        _new.Opacity = f * f * (3 - 2 * f);
        if (t < 1 || _landing) return;
        _landing = true;
        CompositionTarget.Rendering -= OnFrame;
        var done = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(110)) { FillBehavior = FillBehavior.HoldEnd };
        done.Completed += (_, _) => { if (IsRunning) Finish(); };
        // The real window lands under the card now; the card then fades over it.
        _completed?.Invoke();
        _completed = null;
        _card.BeginAnimation(OpacityProperty, done);
    }

    private double Lerp(double from, double to, double k) => (from + (to - from) * k) / _scale;

    // A soft start (no jump on the first frame) and a long, settling finish: cubic-bezier(0.3, 0, 0.1, 1).
    private static double Ease(double t)
    {
        const double x1 = 0.3, y1 = 0, x2 = 0.1, y2 = 1;
        static double Bezier(double a, double b, double u) => 3 * a * u * (1 - u) * (1 - u) + 3 * b * u * u * (1 - u) + u * u * u;
        static double Slope(double a, double b, double u) => 3 * a * (1 - u) * (1 - u) + 6 * (b - a) * u * (1 - u) + 3 * (1 - b) * u * u;
        var u = t;
        for (var i = 0; i < 8; i++)
        {
            var slope = Slope(x1, x2, u);
            if (Math.Abs(slope) < 1e-6) break;
            u -= (Bezier(x1, x2, u) - t) / slope;
            u = Math.Clamp(u, 0, 1);
        }
        return Bezier(y1, y2, u);
    }

    // The performance-counter time of the vertical blank at which the frame being prepared now will be shown.
    private static long NextVBlank(out long frequency)
    {
        frequency = System.Diagnostics.Stopwatch.Frequency;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var info = new DwmTimingInfo { Size = (uint)Marshal.SizeOf<DwmTimingInfo>() };
        if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) != 0 || info.RefreshPeriod == 0 || info.VBlank == 0)
            return now;
        var period = (long)info.RefreshPeriod;
        var ahead = now - (long)info.VBlank;
        var frames = ahead < 0 ? 0 : ahead / period + 1;
        return (long)info.VBlank + frames * period;
    }

    // DWM_TIMING_INFO (packed, 292 bytes); only the refresh period and the last vertical blank are read.
    [StructLayout(LayoutKind.Explicit, Size = 292)]
    private struct DwmTimingInfo
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(12)] public ulong RefreshPeriod;
        [FieldOffset(28)] public ulong VBlank;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetCompositionTimingInfo(IntPtr window, ref DwmTimingInfo info);

    private void Position(Native.Rect rect)
    {
        Canvas.SetLeft(_card, (rect.Left - _origin.Left) / _scale);
        Canvas.SetTop(_card, (rect.Top - _origin.Top) / _scale);
        _card.Width = rect.Width / _scale;
        _card.Height = rect.Height / _scale;
    }

    // The card has landed and faded over the real window, which is already in place beneath it.
    private void Finish() => Cancel();

    // Stops at once and moves out of sight (also the first half of every new run).
    public void Cancel()
    {
        IsRunning = false;
        _completed = null;
        CompositionTarget.Rendering -= OnFrame;
        foreach (var property in new[] { Canvas.LeftProperty, Canvas.TopProperty, WidthProperty, HeightProperty })
            _card.BeginAnimation(property, null);
        _card.BeginAnimation(OpacityProperty, null);
        _new.BeginAnimation(OpacityProperty, null);
        _card.Opacity = 1;
        if (!_shown) return;
        _shown = false;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) Native.SetWindowPos(handle, IntPtr.Zero, -32000, -32000, 8, 8, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int index, int value);
}
