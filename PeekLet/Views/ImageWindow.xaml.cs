using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PeekLet.Controls;
using PeekLet.Images;
using PeekLet.Preview;
using PeekLet.Shell;

namespace PeekLet.Views;

// The picture viewer window. It knows how to look and move (size to the picture, glass panels that step aside, the
// colours of the picture in the controls) and reports what the user asked for; which file is shown, and when, is the
// ImagePreviewController's business.
public partial class ImageWindow : Window
{
    private const double MinWidthDip = 480, MinHeightDip = 300;
    private const double MoveMilliseconds = 420;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(2600);

    private readonly SolidColorBrush _accent = new(ArtworkPalette.Default.Accent);
    private readonly GradientStop _washCenter = new(ArtworkPalette.Default.Glow, 0);
    private readonly GradientStop _washEdge = new(Colors.Transparent, 1);
    private readonly DispatcherTimer _idle;
    private readonly DispatcherTimer _busyTimer;
    private readonly Dictionary<string, Border> _thumbs = new();
    private Point _lastPointer;
    private bool _chromeShown = true;
    private bool _hiding;
    private bool _warm;
    private bool _fullscreen;
    private Rect _restoreBounds;
    private bool _pinned, _infoOpen, _stripOpen, _animationPlaying = true;
    private int _currentIndex = -1;
    private IReadOnlyList<string> _stripFiles = [];
    private ImageDetails? _details;
    private ImageSource? _currentSource;

    // The file being shown (for the menu's copy and show-in-Explorer commands).
    public string? FilePath { get; set; }

    // Window geometry motion (device pixels).
    private bool _moving;
    private Rect _fromRect, _toRect;
    private long _moveStart, _lastMoveFrame;
    private TimeSpan _lastRenderingTime;
    private long _lastStepTicks;
    private double _moveClock;
    private static double _framePeriod;

    // Milliseconds per display frame (of the primary display).
    private static double FramePeriod
    {
        get
        {
            if (_framePeriod > 0) return _framePeriod;
            var hdc = GetDC(IntPtr.Zero);
            var hz = hdc == IntPtr.Zero ? 0 : GetDeviceCaps(hdc, 116 /* VREFRESH */);
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
            return _framePeriod = 1000.0 / (hz is > 30 and < 1000 ? hz : 60);
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int index);
    private bool _moveFirstFrame;

    public ImageWindow()
    {
        InitializeComponent();
        PlayerAccent.SetBrush(this, _accent);
        var wash = new RadialGradientBrush { Center = new Point(0.2, 0.2), GradientOrigin = new Point(0.2, 0.2), RadiusX = 1.2, RadiusY = 2.5, GradientStops = { _washCenter, _washEdge } };
        foreach (var panel in new[] { TopPanel, Dock, StripPanel, InfoPanel, ProblemPanel })
        {
            panel.BackdropSource = Viewport;
            panel.Wash = wash;
        }
        Viewport.ZoomChanged += OnZoomChanged;
        Viewport.FullResolutionNeeded += () => FullResolutionRequested?.Invoke();
        Viewport.DragWindowRequested += DragWindow;

        _idle = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = IdleDelay };
        _idle.Tick += (_, _) => { _idle.Stop(); if (!IsPointerOverChrome()) HideChrome(); };
        _busyTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(280) };
        _busyTimer.Tick += (_, _) => { _busyTimer.Stop(); SetBusyVisible(true); };

        SourceInitialized += (_, _) => WindowBackdrop.ApplyRounded(this);
        IsVisibleChanged += (_, _) => { if (IsVisible && !_warm) Poke(); };
        PreviewMouseRightButtonUp += (_, e) => { ShowContextMenu(); e.Handled = true; };
        ScheduleTestSteps();
    }

    // For testing transitions without touching the keyboard: PEEKLET_AUTOSTEP="4000:next,12000:prev" (milliseconds after
    // the window is created).
    private void ScheduleTestSteps()
    {
        var plan = Environment.GetEnvironmentVariable("PEEKLET_AUTOSTEP");
        if (string.IsNullOrWhiteSpace(plan)) return;
        foreach (var step in plan.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = step.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var at)) continue;
            var next = parts[1].Trim() == "next";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(at) };
            timer.Tick += (_, _) => { timer.Stop(); if (next) NextRequested?.Invoke(); else PreviousRequested?.Invoke(); };
            timer.Start();
        }
    }

    public event Action? PreviousRequested, NextRequested, CloseRequested, FullResolutionRequested;
    public event Action<string>? FileDropped, FileChosen;
    public event Action<bool>? PinChanged, StripChanged;

    public bool IsPinned => _pinned;
    public bool IsStripOpen => _stripOpen;

    // ---- showing and hiding ------------------------------------------------------------------------------------------

    // Builds everything the first real preview would build while the window is out of sight.
    public void WarmUp()
    {
        if (IsVisible) return;
        _warm = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -30000;
        Top = -30000;
        ShowActivated = false;
        Opacity = 0;
        Show();
        Dispatcher.BeginInvoke(() =>
        {
            if (!_warm) return;
            Hide();
            ShowActivated = true;
            Opacity = 1;
            _warm = false;
        }, DispatcherPriority.ContextIdle);
    }

    // Brings the window up (sized for the picture when known) on the monitor of the window the user was in.
    public void Present(IntPtr anchor, bool pinned, Size? pictureSize, bool isVector)
    {
        SetPinned(pinned, raise: false);
        _hiding = false;
        var wasWarming = _warm;
        _warm = false;
        if (!IsVisible || wasWarming)
        {
            ShowActivated = true;
            Opacity = 1;
            var handle = new WindowInteropHelper(this).EnsureHandle();
            var work = WorkAreaOf(anchor, out var dpi);
            var size = pictureSize is { } picture ? SizeFor(picture, isVector, work, dpi) : new Size(640 * dpi, 420 * dpi);
            var x = work.Left + (work.Width - size.Width) / 2;
            var y = work.Top + (work.Height - size.Height) * 0.42;
            Native.SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(size.Width), (int)Math.Round(size.Height), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            Motion.Reset(Root);
            if (IsVisible) PlayEntrance(); else Show();
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Native.ForceForeground(new WindowInteropHelper(this).Handle);
        Activate();
        Poke();
    }

    public void Dismiss(Action done)
    {
        _idle.Stop();
        _busyTimer.Stop();
        SetBusyVisible(false);
        if (_fullscreen) ExitFullscreen(animate: false);
        if (!IsVisible || _hiding)
        {
            done();
            return;
        }
        _hiding = true;
        _moving = false;
        EndStage();
        Motion.Leave(Root, () =>
        {
            _hiding = false;
            Hide();
            Motion.Reset(Root);
            done();
        }, dy: 6, scale: 0.985, milliseconds: Motion.Quick);
    }

    private void PlayEntrance() => Motion.Enter(Root, dy: 8, scale: 0.985, milliseconds: Motion.Normal);

    // ---- what is on screen -------------------------------------------------------------------------------------------

    // A new picture: the window glides to the picture's proportions and the picture dissolves over the previous one.
    internal void ShowImage(DecodedImage image, int direction, bool animate)
    {
        _details = image.Details;
        _currentSource = image.Source;
        SetBusy(false);
        HideProblem();
        var animateWindow = animate && IsVisible && !_fullscreen;
        EndStage();
        // The window changes size behind a stage (see TransitionStage), so the picture itself doesn't need to move.
        BitmapSource? oldShot = null;
        Native.Rect oldRect = default;
        var staged = animateWindow && Motion.Enabled && TryTakeSnapshot(out oldShot, out oldRect);
        Viewport.Show(image.Source, image.Width, image.Height, image.IsReduced, image.HasAlpha, image.IsVector, direction, animate && IsVisible && !staged);
        ApplyPalette(image.Palette, animate && IsVisible);
        if (staged) BeginStage(oldShot!, oldRect, image.IsVector);
        else if (!_fullscreen) ResizeFor(isVector: image.IsVector, animateWindow);

        if (image.Animation is { } frames)
        {
            Viewport.Play(frames);
            _animationPlaying = true;
        }
        AnimationSeparator.Visibility = PlayButton.Visibility = image.Animation is null ? Visibility.Collapsed : Visibility.Visible;
        PlayButton.Content = "";
        if (_infoOpen) FillInfo();
        if (IsVisible && animate) Motion.Enter(TopPanel, dy: -4, milliseconds: Motion.Slow);
    }

    public void SetFullResolution(ImageSource source) => Viewport.SetFullResolution(source);

    public void SetTitle(string title, string subtitle)
    {
        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        SubtitleText.Visibility = subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        TitleText.ToolTip = title;
    }

    public void SetNeighbours(bool canPrevious, bool canNext)
    {
        PreviousButton.IsEnabled = canPrevious;
        NextButton.IsEnabled = canNext;
    }

    // A problem in place of the picture ("Can't read this picture"): the window stays and says why.
    public void ShowProblem(string title, string text)
    {
        SetBusy(false);
        Viewport.Clear();
        _details = null;
        ProblemTitle.Text = title;
        ProblemText.Text = text;
        ProblemText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProblemPanel.Visibility = Visibility.Visible;
        Motion.Enter(ProblemPanel, dy: 6, milliseconds: Motion.Slow);
        ApplyPalette(ArtworkPalette.Default, false);
        AnimationSeparator.Visibility = PlayButton.Visibility = Visibility.Collapsed;
    }

    private void HideProblem() => ProblemPanel.Visibility = Visibility.Collapsed;

    // A picture that takes a moment: a ring appears only if it does.
    public void SetBusy(bool busy)
    {
        _busyTimer.Stop();
        if (busy) _busyTimer.Start();
        else SetBusyVisible(false);
    }

    private void SetBusyVisible(bool visible)
    {
        BusyHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
            SpinnerRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
        else
            SpinnerRotation.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    public void ClearImages()
    {
        Viewport.Clear();
        _details = null;
        StripItems.Children.Clear();
        _thumbs.Clear();
        _stripFiles = [];
        _currentIndex = -1;
        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
    }

    private void ApplyPalette(ArtworkPalette palette, bool animate)
    {
        Motion.ColorTo(_accent, palette.Accent, animate, 420);
        Motion.ColorTo(_washCenter, palette.Glow, animate, 640);
        Motion.ColorTo(_washEdge, Color.FromArgb(0, palette.GlowSecondary.R, palette.GlowSecondary.G, palette.GlowSecondary.B), animate, 640);
    }

    // ---- window geometry ---------------------------------------------------------------------------------------------

    private Native.Rect WorkAreaOf(IntPtr anchor, out double dpiScale)
    {
        var monitor = anchor != IntPtr.Zero ? Native.MonitorFromWindow(anchor, 2) : IntPtr.Zero;
        if (monitor == IntPtr.Zero && IsVisible) monitor = Native.MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
        if (monitor == IntPtr.Zero && Native.GetCursorPos(out var cursor)) monitor = Native.MonitorFromPoint(cursor, 2);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        dpiScale = 1;
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfo(monitor, ref info)) return new Native.Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        Native.GetDpiForMonitor(monitor, 0, out var dpiX, out _);
        dpiScale = (dpiX == 0 ? 96 : dpiX) / 96.0;
        return info.Work;
    }

    // The window (in device pixels) that shows a picture whole at a comfortable size: its own pixel size when that fits the
    // screen, else as large as 84% x 86% of the work area allows; never smaller than the controls need.
    private static Size SizeFor(Size picture, bool isVector, Native.Rect work, double dpi)
    {
        double w = picture.Width, h = picture.Height; // device pixels at 100%
        var longSide = Math.Max(w, h) / dpi;
        if (isVector) { var s = 720.0 * dpi / Math.Max(w, h); w *= s; h *= s; }
        else if (longSide < 256) { var s = Math.Min(4, 256 / Math.Max(1, longSide)); w *= s; h *= s; }
        var fit = Math.Min(1, Math.Min(work.Width * 0.84 / w, work.Height * 0.86 / h));
        return new Size(Math.Max(MinWidthDip * dpi, w * fit), Math.Max(MinHeightDip * dpi, h * fit));
    }

    // The rectangle (device pixels) for the picture now in the viewport (rotation included), around the window's centre.
    private Rect TargetFor(IntPtr handle, Native.Rect current, bool isVector)
    {
        var work = WorkAreaOf(handle, out var dpi);
        var size = SizeFor(Viewport.RotatedSize, isVector, work, dpi);
        var centerX = current.Left + current.Width / 2.0;
        var centerY = current.Top + current.Height / 2.0;
        var x = Math.Clamp(centerX - size.Width / 2, work.Left, Math.Max(work.Left, work.Right - size.Width));
        var y = Math.Clamp(centerY - size.Height / 2, work.Top, Math.Max(work.Top, work.Bottom - size.Height));
        return new Rect(Math.Round(x), Math.Round(y), Math.Round(size.Width), Math.Round(size.Height));
    }

    private void ResizeFor(bool isVector, bool animate)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        if (!IsVisible || !Native.GetWindowRect(handle, out var current)) return;
        MoveTo(TargetFor(handle, current, isVector), animate, new Rect(current.Left, current.Top, current.Width, current.Height));
    }

    // ---- the stage: a window's size change that cannot shake --------------------------------------------------------

    private TransitionStage? _stage;
    private bool _staging;
    private int _stageToken;
    private Native.Rect _stageTarget;

    // A picture of what the window shows now (no floating controls), taken before the picture changes.
    private bool TryTakeSnapshot(out BitmapSource? shot, out Native.Rect rect)
    {
        shot = null;
        rect = default;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out rect)) return false;
        shot = Snapshot();
        return shot is not null;
    }

    private BitmapSource? Snapshot()
    {
        var width = Root.ActualWidth;
        var height = Root.ActualHeight;
        if (width < 1 || height < 1) return null;
        var scale = VisualTreeHelper.GetDpi(this);
        var chromeVisibility = Chrome.Visibility;
        Chrome.Visibility = Visibility.Hidden;
        try
        {
            var target = new System.Windows.Media.Imaging.RenderTargetBitmap(
                Math.Max(1, (int)Math.Round(width * scale.DpiScaleX)), Math.Max(1, (int)Math.Round(height * scale.DpiScaleY)),
                96 * scale.DpiScaleX, 96 * scale.DpiScaleY, PixelFormats.Pbgra32);
            target.Render(Root);
            target.Freeze();
            return target;
        }
        catch { return null; }
        finally { Chrome.Visibility = chromeVisibility; }
    }

    private void BeginStage(System.Windows.Media.Imaging.BitmapSource oldShot, Native.Rect currentRect, bool isVector)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var from = new Rect(currentRect.Left, currentRect.Top, currentRect.Width, currentRect.Height);
        var to = TargetFor(handle, currentRect, isVector);
        var fromPx = currentRect;
        var toPx = new Native.Rect { Left = (int)to.Left, Top = (int)to.Top, Right = (int)to.Right, Bottom = (int)to.Bottom };
        _stageTarget = toPx;
        _stage ??= new TransitionStage();
        _staging = true;
        var token = ++_stageToken;
        // The floating controls rest while the card travels; they come back with the window.
        if (_chromeShown && Chrome.Visibility == Visibility.Visible)
        {
            Chrome.BeginAnimation(OpacityProperty, null);
            Chrome.Opacity = 0;
            Chrome.Visibility = Visibility.Hidden;
        }
        _stage.Place(fromPx, toPx, oldShot, 8);
        // Let the card get on screen over the old window before the old window goes away.
        var frames = 0;
        void Tick(object? s, EventArgs e)
        {
            if (token != _stageToken) { CompositionTarget.Rendering -= Tick; return; }
            if (++frames < 3) return;
            CompositionTarget.Rendering -= Tick;
            var started = Stopwatch.GetTimestamp();
            // Out of sight at the final size, laid out, and photographed in its final state.
            Native.SetWindowPos(handle, IntPtr.Zero, -32000, toPx.Top, toPx.Width, toPx.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x100);
            UpdateLayout();
            var newShot = Snapshot();
            if (newShot is null) { EndStage(); return; }
            if (Diag.Enabled) Diag.Log($"  stage prepared in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
            _stage!.Run(newShot, fromPx, toPx, 380, () =>
            {
                if (token != _stageToken) return;
                LandWindow(handle, toPx);
            });
        }
        CompositionTarget.Rendering += Tick;
    }

    // The real window takes its place under the card.
    private void LandWindow(IntPtr handle, Native.Rect rect)
    {
        Native.SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x100);
        _staging = false;
        _lastBounds = (rect.Left, rect.Top, rect.Right, rect.Bottom);
        RestoreChrome();
    }

    // A new picture or a close while the card is travelling: the window lands at once.
    private void EndStage()
    {
        if (!_staging) return;
        _stageToken++;
        _stage?.Cancel();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) LandWindow(handle, _stageTarget);
        _staging = false;
    }

    private void MoveTo(Rect target, bool animate, Rect from)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!animate || !Motion.Enabled)
        {
            _moving = false;
            SetBounds(handle, target);
            return;
        }
        _fromRect = from;
        _toRect = target;
        _moveStart = Stopwatch.GetTimestamp();
        _lastMoveFrame = 0;
        _moveFirstFrame = true;
        _lastStepTicks = 0;
        _moveClock = 0;
        QuietChrome();
        Viewport.SetMotion(true);
        if (_moving) return;
        _moving = true;
        CompositionTarget.Rendering += OnMoveFrame;
    }

    private void OnMoveFrame(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!_moving || handle == IntPtr.Zero)
        {
            CompositionTarget.Rendering -= OnMoveFrame;
            _moving = false;
            return;
        }
        // WPF may raise Rendering several times for one frame (resizing the window triggers more rendering): one step per frame.
        var stamp = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (stamp != TimeSpan.Zero && stamp == _lastRenderingTime) return;
        // Changing the window's size makes WPF render again at once, off the display's rhythm. Steps are spaced like display
        // frames, so the motion arrives evenly instead of in short and long strides.
        var nowTicks = Stopwatch.GetTimestamp();
        var period = FramePeriod;
        var sinceLast = _lastStepTicks == 0 ? 0 : Stopwatch.GetElapsedTime(_lastStepTicks, nowTicks).TotalMilliseconds;
        if (_lastStepTicks != 0 && sinceLast < period * 0.6) return;
        // The motion is counted in display frames, not read from the clock: callbacks arrive a few milliseconds early or late
        // but the screen shows a frame every 'period', so a time-based position is wrong by up to a stride at the fast start.
        if (_lastStepTicks != 0) _moveClock += Math.Max(1, Math.Round(sinceLast / period)) * period;
        _lastStepTicks = nowTicks;
        _lastRenderingTime = stamp;
        // The clock starts at the first frame actually shown, so work done before it (decoding, layout) doesn't eat the motion.
        if (_moveFirstFrame) { _moveFirstFrame = false; _moveStart = Stopwatch.GetTimestamp(); }
        var t = Math.Clamp(_moveClock / MoveMilliseconds, 0, 1);
        // Starts and ends gently: the first frames, where other animations begin and the thread is busiest, move the window
        // by almost nothing, so a late frame there cannot show as a jump.
        var eased = t * t * (3 - 2 * t);
        if (Diag.Enabled) { var now = Stopwatch.GetTimestamp(); if (_lastMoveFrame != 0) Diag.Log($"  move frame {Stopwatch.GetElapsedTime(_lastMoveFrame, now).TotalMilliseconds:0.0} ms"); _lastMoveFrame = now; }
        SetBounds(handle, new Rect(
            _fromRect.X + (_toRect.X - _fromRect.X) * eased, _fromRect.Y + (_toRect.Y - _fromRect.Y) * eased,
            _fromRect.Width + (_toRect.Width - _fromRect.Width) * eased, _fromRect.Height + (_toRect.Height - _fromRect.Height) * eased));
        if (t >= 1)
        {
            _moving = false;
            CompositionTarget.Rendering -= OnMoveFrame;
            Viewport.SetMotion(false);
            RestoreChrome();
        }
    }

    // While the window changes size the glass panels (which blur what is behind them) would be re-rendered every frame: they
    // step aside for the motion and return when it ends.
    private void QuietChrome()
    {
        if (!_chromeShown || Chrome.Visibility != Visibility.Visible) return;
        var fade = new DoubleAnimation(Chrome.Opacity, 0, TimeSpan.FromMilliseconds(110));
        fade.Completed += (_, _) => { if (_moving) Chrome.Visibility = Visibility.Hidden; };
        Chrome.BeginAnimation(OpacityProperty, fade);
    }

    private void RestoreChrome()
    {
        if (!_chromeShown) return;
        Chrome.Visibility = Visibility.Visible;
        Motion.FadeTo(Chrome, 1, 260);
    }

    // Edges are rounded, not the sizes: rounding position and size separately makes the far edge flicker by a pixel.
    private static (int, int, int, int) _lastBounds;

    private static void SetBounds(IntPtr handle, Rect rect)
    {
        int left = (int)Math.Round(rect.Left), top = (int)Math.Round(rect.Top);
        int right = (int)Math.Round(rect.Right), bottom = (int)Math.Round(rect.Bottom);
        var key = (left, top, right, bottom);
        if (key == _lastBounds) return; // nothing moved by a whole pixel: no need to ask the window system
        _lastBounds = key;
        if (Diag.Enabled) Diag.Log($"  window {left},{top} {right - left}x{bottom - top}");
        var started = Stopwatch.GetTimestamp();
        Native.SetWindowPos(handle, IntPtr.Zero, left, top, right - left, bottom - top, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x100 /* NOCOPYBITS */ | 0x2000 /* DEFERERASE */ | 0x400 /* NOSENDCHANGING */);
        if (Diag.Enabled) Diag.Log($"  setwindowpos took {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.0} ms");
    }

    // The longest side worth decoding for the screen the window is on: enough for a full-screen view, plus a margin for
    // zooming a little.
    public int RecommendedDecodeSide(IntPtr anchor)
    {
        var work = WorkAreaOf(anchor, out _);
        return Math.Clamp((int)(Math.Max(work.Width, work.Height) * 1.25), 1600, 4096);
    }

    // ---- full screen -------------------------------------------------------------------------------------------------

    private void ToggleFullscreen()
    {
        if (_fullscreen) ExitFullscreen(animate: true);
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!Native.GetWindowRect(handle, out var current)) return;
        _restoreBounds = new Rect(current.Left, current.Top, current.Width, current.Height);
        var monitor = Native.MonitorFromWindow(handle, 2);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return;
        _fullscreen = true;
        _moving = false;
        WindowBackdrop.ApplyRounded(this, rounded: false);
        Topmost = true;
        MoveTo(new Rect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Width, info.Monitor.Height), animate: true, _restoreBounds);
        FullscreenButton.Content = "";
        FullscreenButton.ToolTip = "Leave full screen (F or Esc)";
        Poke();
    }

    private void ExitFullscreen(bool animate)
    {
        if (!_fullscreen) return;
        var handle = new WindowInteropHelper(this).Handle;
        Native.GetWindowRect(handle, out var current);
        _fullscreen = false;
        WindowBackdrop.ApplyRounded(this);
        Topmost = _pinned;
        MoveTo(_restoreBounds, animate, new Rect(current.Left, current.Top, current.Width, current.Height));
        FullscreenButton.Content = "";
        FullscreenButton.ToolTip = "Full screen (F)";
    }

    // ---- the floating controls ---------------------------------------------------------------------------------------

    private bool IsPointerOverChrome()
        => TopPanel.IsMouseOver || Dock.IsMouseOver || StripPanel.IsMouseOver;

    // Any sign of life brings the controls back and restarts the countdown to hide them.
    private void Poke()
    {
        ShowChrome();
        _idle.Stop();
        _idle.Start();
    }

    private void ShowChrome()
    {
        if (_chromeShown && Chrome.Visibility == Visibility.Visible && Chrome.Opacity > 0.99) return;
        _chromeShown = true;
        if (_moving || _staging) return; // comes back when the window has settled
        Chrome.Visibility = Visibility.Visible;
        Chrome.IsHitTestVisible = true;
        Viewport.ClearValue(CursorProperty);
        Viewport.RestoreCursor();
        Motion.FadeTo(Chrome, 1, Motion.Normal);
    }

    private void HideChrome()
    {
        if (!_chromeShown) return;
        _chromeShown = false;
        Chrome.IsHitTestVisible = false;
        // The cursor goes with the controls, so a picture can be looked at with nothing on it at all.
        Viewport.Cursor = Cursors.None;
        var fade = new DoubleAnimation(Chrome.Opacity, 0, TimeSpan.FromMilliseconds(Motion.Enabled ? 320 : 1)) { EasingFunction = Motion.Smooth };
        fade.Completed += (_, _) => { if (!_chromeShown) Chrome.Visibility = Visibility.Collapsed; };
        Chrome.BeginAnimation(OpacityProperty, fade);
    }

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if ((position - _lastPointer).Length < 2) return; // a twitch of the sensor is not a gesture
        _lastPointer = position;
        Poke();
    }

    private void DragWindow()
    {
        if (_fullscreen) return;
        try { DragMove(); }
        catch (InvalidOperationException) { /* the button was released already */ }
    }

    // ---- buttons -----------------------------------------------------------------------------------------------------

    private void OnZoomChanged(double zoom)
    {
        ZoomButton.Content = (zoom * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
        FitButton.Tag = Viewport.IsFit ? "on" : null;
    }

    private void SetPinned(bool pinned, bool raise = true)
    {
        _pinned = pinned;
        PinButton.Content = pinned ? "" : "";
        PinButton.Tag = pinned ? "on" : null;
        Topmost = pinned || _fullscreen;
        if (raise) PinChanged?.Invoke(pinned);
    }

    public void SetStripOpen(bool open, bool raise = true)
    {
        _stripOpen = open;
        StripButton.Tag = open ? "on" : null;
        if (open)
        {
            StripPanel.Visibility = Visibility.Visible;
            Motion.Enter(StripPanel, dy: 8, milliseconds: Motion.Slow);
            Dispatcher.BeginInvoke(ScrollCurrentIntoView, DispatcherPriority.Loaded);
        }
        else Motion.Leave(StripPanel, () => { if (!_stripOpen) StripPanel.Visibility = Visibility.Collapsed; Motion.Reset(StripPanel); }, dy: 8, milliseconds: Motion.Quick);
        if (raise) StripChanged?.Invoke(open);
    }

    private void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!_pinned);
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void Previous_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Viewport.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Viewport.ZoomOut();
    private void ZoomLabel_Click(object sender, RoutedEventArgs e) => Viewport.ToggleActualSize();
    private void Fit_Click(object sender, RoutedEventArgs e) => Viewport.Fit();
    private void Actual_Click(object sender, RoutedEventArgs e) => Viewport.ActualSize();
    private void Rotate_Click(object sender, RoutedEventArgs e) => Rotate();
    private void Strip_Click(object sender, RoutedEventArgs e) => SetStripOpen(!_stripOpen);
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void Info_Click(object sender, RoutedEventArgs e) => SetInfoOpen(!_infoOpen);
    private void PlayAnimation_Click(object sender, RoutedEventArgs e) => ToggleAnimation();

    // ---- context menu ------------------------------------------------------------------------------------------------

    private void ShowContextMenu()
    {
        Poke();
        var hasPicture = _details is not null;
        var hasFile = FilePath is { Length: > 0 } && File.Exists(FilePath);
        var menu = PeekMenu.Create();
        menu.Items.Add(PeekMenu.Item("Copy image", "\uE8C8", CopyImage, "Ctrl+C", enabled: hasPicture && _currentSource is System.Windows.Media.Imaging.BitmapSource));
        menu.Items.Add(PeekMenu.Item("Copy path", "\uE71B", () => SetClipboardText(FilePath!), enabled: hasFile));
        menu.Items.Add(PeekMenu.Item("Show in Explorer", "\uE838", ShowInExplorer, enabled: hasFile));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Rotate", "\uE7AD", Rotate, "R", enabled: hasPicture));
        menu.Items.Add(PeekMenu.Item("Fit to window", null, () => Viewport.Fit(), "0", enabled: hasPicture));
        menu.Items.Add(PeekMenu.Item("Actual size", null, () => Viewport.ActualSize(), "1", enabled: hasPicture));
        menu.Items.Add(PeekMenu.Item(_fullscreen ? "Leave full screen" : "Full screen", _fullscreen ? "\uE73F" : "\uE740", ToggleFullscreen, "F"));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Details", null, () => SetInfoOpen(!_infoOpen), "I", isChecked: _infoOpen));
        menu.Items.Add(PeekMenu.Item("Thumbnails", null, () => SetStripOpen(!_stripOpen), "T", isChecked: _stripOpen));
        menu.Items.Add(PeekMenu.Item("Keep on top", null, () => SetPinned(!_pinned), "P", isChecked: _pinned));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Close", "\uE8BB", () => CloseRequested?.Invoke(), "Esc"));
        menu.PlacementTarget = this;
        menu.IsOpen = true;
    }

    private void CopyImage()
    {
        if (_currentSource is not System.Windows.Media.Imaging.BitmapSource bitmap) return;
        try { Clipboard.SetImage(bitmap); }
        catch (COMException) { /* another program holds the clipboard right now */ }
    }

    private static void SetClipboardText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (COMException) { }
    }

    private void ShowInExplorer()
    {
        if (FilePath is not { Length: > 0 } path) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception exception) { Debug.WriteLine($"Explorer did not start: {exception.Message}"); }
    }

    private void Rotate()
    {
        Viewport.RotateRight();
        if (!_fullscreen && _details is not null) ResizeFor(Viewport.ViewportIsVector, animate: true);
    }

    private void ToggleAnimation()
    {
        if (!Viewport.IsAnimated) return;
        _animationPlaying = !_animationPlaying;
        Viewport.SetAnimationPlaying(_animationPlaying);
        PlayButton.Content = _animationPlaying ? "" : "";
    }

    // ---- details -----------------------------------------------------------------------------------------------------

    private void SetInfoOpen(bool open)
    {
        _infoOpen = open;
        InfoButton.Tag = open ? "on" : null;
        if (open)
        {
            FillInfo();
            InfoPanel.Visibility = Visibility.Visible;
            Motion.Enter(InfoPanel, dy: -6, milliseconds: Motion.Slow);
        }
        else Motion.Leave(InfoPanel, () => { if (!_infoOpen) InfoPanel.Visibility = Visibility.Collapsed; Motion.Reset(InfoPanel); }, dy: -6, milliseconds: Motion.Quick);
    }

    private void FillInfo()
    {
        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
        if (_details is not { } d) return;
        var rows = new List<(string, string)>
        {
            ("Format", d.Format),
            ("Size", $"{d.Width:N0} × {d.Height:N0} px" + (d.Width * (long)d.Height >= 100_000 ? $"  ·  {d.Width * (double)d.Height / 1_000_000:0.0} MP" : "")),
            ("File", FormatBytes(d.FileBytes)),
            ("Modified", d.Modified.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture))
        };
        if (d.Taken is { Length: > 0 }) rows.Add(("Taken", d.Taken));
        if (d.Camera is { Length: > 0 }) rows.Add(("Camera", d.Camera));
        if (d.Exposure is { Length: > 0 }) rows.Add(("Exposure", d.Exposure));
        if (d.ColorInfo is { Length: > 0 }) rows.Add(("Colour", d.ColorInfo));
        rows.Add(("Decoder", d.Decoder));
        if (d.Note is { Length: > 0 }) rows.Add(("Note", d.Note));

        var labelStyle = (Style)FindResource("GlassSubtitleStyle");
        for (var i = 0; i < rows.Count; i++)
        {
            InfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Item1, Style = labelStyle, Foreground = (Brush)FindResource("PlayerTertiaryTextBrush"), Margin = new Thickness(0, 3, 14, 3), VerticalAlignment = VerticalAlignment.Top };
            var value = new TextBlock { Text = rows[i].Item2, Style = labelStyle, Foreground = (Brush)FindResource("PlayerTextBrush"), Margin = new Thickness(0, 3, 0, 3), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            InfoGrid.Children.Add(label);
            InfoGrid.Children.Add(value);
        }
    }

    private static string FormatBytes(long bytes)
        => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
            _ => $"{bytes / 1073741824.0:0.##} GB"
        };

    // ---- the strip of neighbouring pictures --------------------------------------------------------------------------

    // The files around the current one: one tile each, filled in as thumbnails arrive (SetThumbnail).
    public void SetStrip(IReadOnlyList<string> files, int index)
    {
        _currentIndex = index;
        if (ReferenceEquals(files, _stripFiles) && StripItems.Children.Count == files.Count)
        {
            MarkCurrent();
            if (_stripOpen) ScrollCurrentIntoView();
            return;
        }
        _stripFiles = files;
        StripItems.Children.Clear();
        _thumbs.Clear();
        foreach (var path in files)
        {
            var tile = BuildTile(path);
            _thumbs[path] = tile;
            StripItems.Children.Add(tile);
        }
        MarkCurrent();
        if (_stripOpen) Dispatcher.BeginInvoke(ScrollCurrentIntoView, DispatcherPriority.Loaded);
    }

    private Border BuildTile(string path)
    {
        var picture = new Image { Stretch = Stretch.UniformToFill, Opacity = 0 };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var label = new TextBlock
        {
            Text = Path.GetExtension(path).TrimStart('.').ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("PlayerTertiaryTextBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var content = new Grid { Width = 52, Height = 52, Clip = new RectangleGeometry(new Rect(0, 0, 52, 52), 8, 8) };
        content.Children.Add(label);
        content.Children.Add(picture);
        var ring = new Border
        {
            BorderThickness = new Thickness(2), Padding = new Thickness(2), CornerRadius = new CornerRadius(12), Margin = new Thickness(2, 0, 2, 0),
            Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = Path.GetFileName(path), BorderBrush = Brushes.Transparent, Child = content, Tag = path
        };
        content.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        ring.MouseLeftButtonUp += (_, e) => { FileChosen?.Invoke(path); e.Handled = true; };
        ring.MouseEnter += (_, _) => { if ((string?)ring.Tag != CurrentStripPath) Motion.FadeTo(ring, 1, Motion.Quick); };
        ring.MouseLeave += (_, _) => { if ((string?)ring.Tag != CurrentStripPath) Motion.FadeTo(ring, 0.72, Motion.Normal); };
        return ring;
    }

    private string? CurrentStripPath => _currentIndex >= 0 && _currentIndex < _stripFiles.Count ? _stripFiles[_currentIndex] : null;

    private void MarkCurrent()
    {
        var current = CurrentStripPath;
        foreach (var (path, tile) in _thumbs)
        {
            var isCurrent = path == current;
            tile.BorderBrush = isCurrent ? _accent : Brushes.Transparent;
            tile.BeginAnimation(OpacityProperty, null);
            tile.Opacity = isCurrent ? 1 : 0.72;
        }
    }

    private void ScrollCurrentIntoView()
    {
        if (CurrentStripPath is not { } path || !_thumbs.TryGetValue(path, out var tile)) return;
        StripPanel.UpdateLayout();
        var point = tile.TranslatePoint(new Point(tile.ActualWidth / 2, 0), StripItems);
        StripScroll.ScrollToHorizontalOffset(Math.Max(0, point.X - StripScroll.ViewportWidth / 2));
    }

    public void SetThumbnail(string path, ImageSource? thumbnail)
    {
        if (thumbnail is null || !_thumbs.TryGetValue(path, out var tile)) return;
        var picture = ((Grid)tile.Child).Children.OfType<Image>().First();
        picture.Source = thumbnail;
        Motion.FadeTo(picture, 1, Motion.Normal);
    }

    // ---- keyboard, drops ---------------------------------------------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        Poke();
        switch (key)
        {
            case Key.Escape:
                if (_fullscreen) ExitFullscreen(animate: true);
                else CloseRequested?.Invoke();
                break;
            case Key.Space:
                CloseRequested?.Invoke();
                break;
            case Key.Left or Key.PageUp or Key.Up or Key.MediaPreviousTrack:
                PreviousRequested?.Invoke();
                break;
            case Key.Right or Key.PageDown or Key.Down or Key.MediaNextTrack:
                NextRequested?.Invoke();
                break;
            case Key.Add or Key.OemPlus:
                Viewport.ZoomIn();
                break;
            case Key.Subtract or Key.OemMinus:
                Viewport.ZoomOut();
                break;
            case Key.D0 or Key.NumPad0:
                Viewport.Fit();
                break;
            case Key.D1 or Key.NumPad1:
                Viewport.ActualSize();
                break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.Control:
                CopyImage();
                break;
            case Key.R:
                Rotate();
                break;
            case Key.F or Key.F11:
                ToggleFullscreen();
                break;
            case Key.I:
                SetInfoOpen(!_infoOpen);
                break;
            case Key.T:
                SetStripOpen(!_stripOpen);
                break;
            case Key.P:
                SetPinned(!_pinned);
                break;
            case Key.K or Key.MediaPlayPause:
                ToggleAnimation();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedFile(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (DroppedFile(e) is { } path) FileDropped?.Invoke(path);
        e.Handled = true;
    }

    private static string? DroppedFile(DragEventArgs e)
        => e.Data.GetData(DataFormats.FileDrop) is string[] files ? files.FirstOrDefault(f => PreviewFormats.IsSupported(f) && File.Exists(f)) : null;

    protected override void OnClosing(CancelEventArgs e)
    {
        // The window lives as long as the app: closing it only hides it (the controller does that, with its motion).
        if (!((App)Application.Current).IsExiting)
        {
            e.Cancel = true;
            CloseRequested?.Invoke();
            return;
        }
        base.OnClosing(e);
    }
}
