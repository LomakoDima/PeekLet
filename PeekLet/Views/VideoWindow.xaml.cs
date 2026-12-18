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
using PeekLet.Preview;
using PeekLet.Shell;
using PeekLet.Video;

namespace PeekLet.Views;

// The video viewer window: how it looks and moves, and the controls. Which file plays, and when, is the
// VideoPreviewController's business; playback itself is the VideoSession's.
//
// Keys: Space and Esc close, as in every PeekLet preview (Space is what opened it from Explorer, so it also closes it, and
// never fights with play/pause); K, Enter or a click on the video play and pause.
public partial class VideoWindow : Window
{
    private const double MinWidthDip = 480, MinHeightDip = 270;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(2400);
    private static readonly float[] Speeds = [0.25f, 0.5f, 0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f];

    private readonly SolidColorBrush _accent = new(ArtworkPalette.Default.Accent);
    private readonly GradientStop _washCenter = new(ArtworkPalette.Default.Glow, 0);
    private readonly GradientStop _washEdge = new(Colors.Transparent, 1);
    private readonly DispatcherTimer _idle;
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _busyTimer;
    private VideoSession? _session;
    private FrameThumbnailer? _thumbnailer;
    private Point _lastPointer;
    private bool _chromeShown = true;
    private bool _hiding, _warm, _fullscreen, _pip, _pinned, _infoOpen, _volumeOpen;
    private Native.Rect _restoreBounds;
    private int _hoverBucket = -1;
    private long _lastDragSeek;
    private bool _syncingVolume;

    public VideoWindow()
    {
        InitializeComponent();
        PlayerAccent.SetBrush(this, _accent);
        Timeline.Accent = _accent;
        var wash = new RadialGradientBrush { Center = new Point(0.2, 0.2), GradientOrigin = new Point(0.2, 0.2), RadiusX = 1.2, RadiusY = 2.5, GradientStops = { _washCenter, _washEdge } };
        foreach (var panel in new[] { TopPanel, Dock, InfoPanel, ProblemPanel, Toast, HoverCard })
        {
            panel.BackdropSource = Stage;
            panel.Wash = wash;
        }
        _idle = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = IdleDelay };
        _idle.Tick += (_, _) => { _idle.Stop(); if (!IsPointerOverChrome() && _session is { IsPlaying: true }) HideChrome(); };
        _clock = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(33) };
        _clock.Tick += (_, _) => UpdateClock();
        _toastTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(1100) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Motion.Leave(Toast, () => Toast.Visibility = Visibility.Collapsed, scale: 0.97, milliseconds: Motion.Quick); };
        _busyTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(300) };
        _busyTimer.Tick += (_, _) => { _busyTimer.Stop(); SetBusyVisible(true); };
        Timeline.HoverChanged += OnTimelineHover;
        Timeline.SeekRequested += OnTimelineSeek;

        SourceInitialized += (_, _) => WindowBackdrop.ApplyRounded(this);
        IsVisibleChanged += (_, _) => { if (IsVisible && !_warm) Poke(); };
        PreviewMouseRightButtonUp += (_, e) => { ShowContextMenu(MoreButton, fromPointer: true); e.Handled = true; };
        // The first click of a double-click already played or paused; the second undoes that and toggles full screen.
        Stage.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { TogglePlay(); ToggleFullscreen(); } };
        ScheduleTestSteps();
    }

    // For checking the window without touching the keyboard or mouse: PEEKLET_VIDEOSTEPS="3000:chrome,5000:hover=0.4,8000:next"
    // (milliseconds after the window is created).
    private void ScheduleTestSteps()
    {
        var plan = Environment.GetEnvironmentVariable("PEEKLET_VIDEOSTEPS");
        if (string.IsNullOrWhiteSpace(plan)) return;
        foreach (var step in plan.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = step.Split(':', 2);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var at)) continue;
            var action = parts[1].Trim().Split('=');
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(at) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var arg = action.Length > 1 ? double.Parse(action[1], CultureInfo.InvariantCulture) : 0;
                switch (action[0])
                {
                    case "chrome": _idle.Interval = TimeSpan.FromHours(1); Poke(); break;
                    case "next": NextRequested?.Invoke(); break;
                    case "prev": PreviousRequested?.Invoke(); break;
                    case "play": TogglePlay(); break;
                    case "seek": _session?.Seek(TimeSpan.FromSeconds(arg)); break;
                    case "hover": OnTimelineHover(arg, Timeline.ActualWidth * arg); break;
                    case "unhover": OnTimelineHover(null, 0); break;
                    case "info": SetInfoOpen(!_infoOpen); break;
                    case "speed": SetSpeed((float)arg); break;
                    case "loop": ToggleLoop(); break;
                    case "full": ToggleFullscreen(); break;
                    case "pip": SetPip(!_pip); break;
                    case "step": _session?.StepFrame((int)arg); break;
                    case "close": CloseRequested?.Invoke(); break;
                    case "menu": ShowContextMenu(MoreButton, fromPointer: false); break;
                    case "subs": ShowSubtitleMenu(); break;
                }
                Diag.Log($"video step {parts[1]}");
            };
            timer.Start();
        }
    }

    public event Action? PreviousRequested, NextRequested, CloseRequested;
    public event Action<string>? FileDropped;
    public event Action<bool>? PinChanged;
    public event Action<double>? VolumeChanged;
    public event Action? MuteToggled;

    public string? FilePath { get; set; }

    // ---- showing and hiding ------------------------------------------------------------------------------------------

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

    public void Present(IntPtr anchor, bool pinned, Size? displaySize)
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
            var size = displaySize is { } video ? SizeFor(video, work, dpi) : new Size(800 * dpi, 450 * dpi);
            var x = work.Left + (work.Width - size.Width) / 2;
            var y = work.Top + (work.Height - size.Height) * 0.42;
            Native.SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(size.Width), (int)Math.Round(size.Height), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            Motion.Reset(Root);
            if (IsVisible) Motion.Enter(Root, dy: 8, scale: 0.985, milliseconds: Motion.Normal); else Show();
        }
        else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Native.ForceForeground(new WindowInteropHelper(this).Handle);
        Activate();
        Poke();
        _clock.Start();
    }

    public void Dismiss(Action done)
    {
        _idle.Stop();
        _clock.Stop();
        _busyTimer.Stop();
        SetBusyVisible(false);
        EndStage();
        if (_pip) { _pip = false; ApplyCompact(false); Topmost = _pinned; }
        if (_fullscreen) { _fullscreen = false; WindowBackdrop.ApplyRounded(this); Topmost = _pinned; }
        if (!IsVisible || _hiding) { done(); return; }
        _hiding = true;
        Motion.Leave(Root, () =>
        {
            _hiding = false;
            Hide();
            Motion.Reset(Root);
            done();
        }, dy: 6, scale: 0.985, milliseconds: Motion.Quick);
    }

    // ---- the video ---------------------------------------------------------------------------------------------------

    // A new file is opening in this window: its first frame replaces the previous file's last one.
    internal void Attach(VideoSession session, bool animate)
    {
        Detach();
        _session = session;
        HideProblem();
        _hoverBucket = -1;
        // The previous frame stays as a poster under the new video until it starts.
        Poster.Source = Picture.Source;
        Poster.Opacity = 1;
        Picture.Source = null;
        Picture.BeginAnimation(OpacityProperty, null);
        Picture.Opacity = 0;
        session.Surface.BitmapChanged += OnBitmapChanged;
        session.FirstFrame += OnFirstFrame;
        session.StateChanged += OnStateChanged;
        session.Failed += OnFailed;
        session.DecodingKnown += OnDecodingKnown;
        session.TracksChanged += OnTracksChanged;
        session.Loop = LoopButton.Tag is "on";
        PositionText.Text = "0:00";
        LengthText.Text = "0:00";
        Timeline.Value = 0;
        SpeedButton.Content = "1×";
        SpeedButton.Tag = null;
        AudioButton.IsEnabled = false;
        SubtitlesButton.Tag = null;
        if (_infoOpen) FillInfo();
        SetBusy(true);
        UpdatePlayGlyph();
        if (animate && IsVisible) Motion.Enter(TopPanel, dy: -4, milliseconds: Motion.Slow);
    }

    private void Detach()
    {
        _thumbnailer?.Dispose();
        _thumbnailer = null;
        HoverCard.Visibility = Visibility.Collapsed;
        if (_session is not { } old) return;
        old.Surface.BitmapChanged -= OnBitmapChanged;
        old.FirstFrame -= OnFirstFrame;
        old.StateChanged -= OnStateChanged;
        old.Failed -= OnFailed;
        old.DecodingKnown -= OnDecodingKnown;
        old.TracksChanged -= OnTracksChanged;
        _session = null;
    }

    // The window is gone: let go of the last frames too.
    public void Clear()
    {
        Detach();
        Picture.Source = null;
        Poster.Source = null;
        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
    }

    // The parser knows the picture size: the window takes the video's shape (and its frames' resolution follows the screen).
    internal void ShowInfo(VideoInfo info, bool animate)
    {
        if (_session is null) return;
        var handle = new WindowInteropHelper(this).Handle;
        var work = WorkAreaOf(handle, out _);
        var monitor = MonitorPixels(handle);
        _session.Surface.SetMaximum(monitor.Width, monitor.Height);
        if (info.Duration > TimeSpan.Zero) LengthText.Text = Format(info.Duration);
        if (_infoOpen) FillInfo();
        if (!info.HasVideoStream)
        {
            SetBusy(false);
            ShowProblem("There's no picture in this file", "It holds sound only");
            return;
        }
        if (!info.HasVideo) return; // the size comes with the first frame
        if (_fullscreen || _pip || !IsVisible) return;
        if (!Native.GetWindowRect(handle, out var current)) return;
        var target = TargetFor(handle, current, info.DisplaySize);
        if (animate) GlideTo(target);
        else Native.SetWindowPos(handle, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    private void OnBitmapChanged(WriteableBitmap bitmap) => Picture.Source = bitmap;

    private void OnFirstFrame()
    {
        SetBusy(false);
        Motion.FadeTo(Picture, 1, Motion.Normal);
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(Motion.Enabled ? 320 : 1)) { BeginTime = TimeSpan.FromMilliseconds(80) };
        fade.Completed += (_, _) => { if (Picture.Opacity > 0.99) Poster.Source = null; };
        Poster.BeginAnimation(OpacityProperty, fade);
        // The controls take their colour from the picture; the picture itself is never tinted.
        if (_session?.Surface.Still() is { } still)
        {
            var palette = ArtworkPalette.From(still);
            Motion.ColorTo(_accent, palette.Accent, true, 420);
            Motion.ColorTo(_washCenter, palette.Glow, true, 640);
            Motion.ColorTo(_washEdge, Color.FromArgb(0, palette.GlowSecondary.R, palette.GlowSecondary.G, palette.GlowSecondary.B), true, 640);
        }
        UpdateTrackButtons();
    }

    private void OnStateChanged(VideoState state)
    {
        UpdatePlayGlyph();
        if (state is VideoState.Paused or VideoState.Ended) Poke();
        if (state == VideoState.Ended) Timeline.Value = 1;
    }

    private void OnFailed(string title, string detail)
    {
        SetBusy(false);
        ShowProblem(title, detail);
        UpdatePlayGlyph();
    }

    private void OnDecodingKnown() { if (_infoOpen) FillInfo(); }

    private void OnTracksChanged() => UpdateTrackButtons();

    private void UpdateTrackButtons()
    {
        if (_session is not { } session) return;
        AudioButton.IsEnabled = session.AudioTracks.Count > 1;
        SubtitlesButton.Tag = session.SubtitleTrack >= 0 ? "on" : null;
    }

    private void UpdatePlayGlyph()
    {
        var state = _session?.State ?? VideoState.Opening;
        PlayButton.Content = state switch
        {
            VideoState.Playing => "\uE769",
            VideoState.Ended => "\uE72C",
            _ => "\uE768"
        };
        PlayButton.IsEnabled = state != VideoState.Failed;
    }

    // The clock and the timeline, while the controls can be seen.
    private void UpdateClock()
    {
        if (_session is not { } session || !IsVisible) return;
        if (!_chromeShown && !_pip) return;
        var length = session.Length;
        if (length > TimeSpan.Zero && LengthText.Text.Length > 0) LengthText.Text = Format(length);
        if (Timeline.IsDragging) return;
        var position = session.State == VideoState.Ended ? length : session.Position;
        PositionText.Text = Format(position);
        Timeline.Value = length > TimeSpan.Zero ? position.TotalMilliseconds / length.TotalMilliseconds : 0;
    }

    private static string Format(TimeSpan time)
        => time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);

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

    public void SetVolume(double volume, bool muted)
    {
        _syncingVolume = true;
        VolumeSlider.Value = volume;
        _syncingVolume = false;
        VolumeButton.Content = muted || volume <= 0.001 ? "\uE74F" : volume < 0.34 ? "\uE993" : volume < 0.67 ? "\uE994" : "\uE995";
        VolumeButton.ToolTip = muted ? "Unmute (M)" : "Mute (M; volume: Up / Down)";
    }

    // ---- problems, busy, notes ---------------------------------------------------------------------------------------

    public void ShowProblem(string title, string text)
    {
        ProblemTitle.Text = title;
        ProblemText.Text = text;
        ProblemText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProblemPanel.Visibility = Visibility.Visible;
        Motion.Enter(ProblemPanel, dy: 6, milliseconds: Motion.Slow);
        Poke();
    }

    private void HideProblem() => ProblemPanel.Visibility = Visibility.Collapsed;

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

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        if (Toast.Visibility != Visibility.Visible)
        {
            Toast.Visibility = Visibility.Visible;
            Motion.Enter(Toast, scale: 0.96, milliseconds: Motion.Quick);
        }
        _toastTimer.Stop();
        _toastTimer.Start();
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

    private static Native.Rect MonitorPixels(IntPtr window)
    {
        var monitor = Native.MonitorFromWindow(window, 2);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        return monitor != IntPtr.Zero && Native.GetMonitorInfo(monitor, ref info) ? info.Monitor : new Native.Rect { Right = 1920, Bottom = 1080 };
    }

    // The window for a video (device pixels): its own size when that fits, else as large as 80% of the work area allows;
    // small videos are shown at least 640 wide, never more than doubled; never smaller than the controls need.
    private static Size SizeFor((double Width, double Height) video, Native.Rect work, double dpi)
    {
        double w = Math.Max(16, video.Width), h = Math.Max(16, video.Height);
        if (w < 640 * dpi) { var s = Math.Min(2, 640 * dpi / w); w *= s; h *= s; }
        var fit = Math.Min(1, Math.Min(work.Width * 0.8 / w, work.Height * 0.8 / h));
        w *= fit;
        h *= fit;
        return new Size(Math.Max(MinWidthDip * dpi, w), Math.Max(MinHeightDip * dpi, h));
    }

    private static Size SizeFor(Size video, Native.Rect work, double dpi) => SizeFor((video.Width, video.Height), work, dpi);

    private Native.Rect TargetFor(IntPtr handle, Native.Rect current, (double Width, double Height) video)
    {
        var work = WorkAreaOf(handle, out var dpi);
        var size = SizeFor(video, work, dpi);
        var centerX = current.Left + current.Width / 2.0;
        var centerY = current.Top + current.Height / 2.0;
        var x = Math.Clamp(centerX - size.Width / 2, work.Left, Math.Max(work.Left, work.Right - size.Width));
        var y = Math.Clamp(centerY - size.Height / 2, work.Top, Math.Max(work.Top, work.Bottom - size.Height));
        return RectOf(x, y, size.Width, size.Height);
    }

    private static Native.Rect RectOf(double x, double y, double width, double height)
    {
        int left = (int)Math.Round(x), top = (int)Math.Round(y);
        return new Native.Rect { Left = left, Top = top, Right = left + (int)Math.Round(width), Bottom = top + (int)Math.Round(height) };
    }

    // ---- size changes behind a stage (see TransitionStage) -----------------------------------------------------------

    private TransitionStage? _stage;
    private bool _staging;
    private int _stageToken;
    private Native.Rect _stageTarget;

    // Moves the window to a rectangle: a card glides there while the window jumps out of sight, so nothing shakes.
    private void GlideTo(Native.Rect target)
    {
        var handle = new WindowInteropHelper(this).Handle;
        EndStage();
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var from)) return;
        if (from.Left == target.Left && from.Top == target.Top && from.Width == target.Width && from.Height == target.Height) return;
        if (!Motion.Enabled || !IsVisible || Snapshot() is not { } oldShot)
        {
            Native.SetWindowPos(handle, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            return;
        }
        _stageTarget = target;
        _stage ??= new TransitionStage();
        _staging = true;
        var token = ++_stageToken;
        var chromeWasShown = _chromeShown && Chrome.Visibility == Visibility.Visible;
        if (chromeWasShown)
        {
            Chrome.BeginAnimation(OpacityProperty, null);
            Chrome.Opacity = 0;
            Chrome.Visibility = Visibility.Hidden;
        }
        _stage.Place(from, target, oldShot, _fullscreen ? 0 : 8);
        var frames = 0;
        void Tick(object? s, EventArgs e)
        {
            if (token != _stageToken) { CompositionTarget.Rendering -= Tick; return; }
            if (++frames < 3) return;
            CompositionTarget.Rendering -= Tick;
            Native.SetWindowPos(handle, IntPtr.Zero, -32000, target.Top, target.Width, target.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x100);
            UpdateLayout();
            var newShot = Snapshot();
            if (newShot is null) { EndStage(); return; }
            _stage!.Run(newShot, from, target, 380, () => { if (token == _stageToken) Land(handle, target); });
        }
        CompositionTarget.Rendering += Tick;
    }

    private void Land(IntPtr handle, Native.Rect rect)
    {
        Native.SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | 0x100);
        _staging = false;
        if (_chromeShown)
        {
            Chrome.Visibility = Visibility.Visible;
            Motion.FadeTo(Chrome, 1, 260);
        }
    }

    private void EndStage()
    {
        if (!_staging) return;
        _stageToken++;
        _stage?.Cancel();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) Land(handle, _stageTarget);
    }

    private BitmapSource? Snapshot()
    {
        var width = Root.ActualWidth;
        var height = Root.ActualHeight;
        if (width < 1 || height < 1) return null;
        var scale = VisualTreeHelper.GetDpi(this);
        var chrome = Chrome.Visibility;
        Chrome.Visibility = Visibility.Hidden;
        try
        {
            var target = new RenderTargetBitmap(Math.Max(1, (int)Math.Round(width * scale.DpiScaleX)), Math.Max(1, (int)Math.Round(height * scale.DpiScaleY)),
                96 * scale.DpiScaleX, 96 * scale.DpiScaleY, PixelFormats.Pbgra32);
            target.Render(Root);
            target.Freeze();
            return target;
        }
        catch (Exception) { return null; }
        finally { Chrome.Visibility = chrome; }
    }

    // ---- full screen and picture-in-picture --------------------------------------------------------------------------

    private void ToggleFullscreen()
    {
        if (_pip) SetPip(false);
        var handle = new WindowInteropHelper(this).Handle;
        if (!_fullscreen)
        {
            if (!Native.GetWindowRect(handle, out _restoreBounds)) return;
            _fullscreen = true;
            WindowBackdrop.ApplyRounded(this, rounded: false);
            Topmost = true;
            GlideTo(MonitorPixels(handle));
            FullscreenButton.Content = "\uE73F";
            FullscreenButton.ToolTip = "Leave full screen (F or Esc)";
        }
        else
        {
            _fullscreen = false;
            WindowBackdrop.ApplyRounded(this);
            Topmost = _pinned;
            GlideTo(_restoreBounds);
            FullscreenButton.Content = "\uE740";
            FullscreenButton.ToolTip = "Full screen (F)";
        }
        Poke();
    }

    // A small window in the corner of the screen, above everything, with only the essential controls.
    private void SetPip(bool on)
    {
        if (on == _pip) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (on)
        {
            if (_fullscreen) ToggleFullscreen();
            EndStage();
            if (!Native.GetWindowRect(handle, out _restoreBounds)) return;
            var work = WorkAreaOf(handle, out var dpi);
            var aspect = _session?.Info is { HasVideo: true } info ? info.DisplaySize.Width / info.DisplaySize.Height : 16 / 9.0;
            var width = 400 * dpi;
            var height = Math.Max(225 * dpi, width / aspect);
            if (height > 400 * dpi) { height = 400 * dpi; width = height * aspect; }
            var margin = 24 * dpi;
            _pip = true;
            ApplyCompact(true);
            Topmost = true;
            GlideTo(RectOf(work.Right - width - margin, work.Bottom - height - margin, width, height));
        }
        else
        {
            _pip = false;
            ApplyCompact(false);
            Topmost = _pinned;
            GlideTo(_restoreBounds);
        }
        PipButton.Tag = _pip ? "on" : null;
        Poke();
    }

    // In picture-in-picture the dock keeps play, the timeline and the way back; the rest waits for the full window.
    private void ApplyCompact(bool compact)
    {
        var hidden = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement element in new UIElement[] { PreviousButton, NextButton, SeekSeparator, BackButton, ForwardButton, SpeedButton, AudioButton, SubtitlesButton, ExtraSeparator, LoopButton, FullscreenButton, PinButton, InfoButton, MoreButton, VolumeGroup, VolumeSeparator })
            element.Visibility = hidden;
        SubtitleText.Visibility = compact || SubtitleText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Dock.Margin = compact ? new Thickness(6, 0, 6, 6) : new Thickness(12, 0, 12, 12);
        TopPanel.Margin = compact ? new Thickness(6, 6, 6, 0) : new Thickness(12, 12, 12, 0);
        if (compact && _infoOpen) SetInfoOpen(false);
    }

    // ---- the floating controls ---------------------------------------------------------------------------------------

    private bool IsPointerOverChrome() => TopPanel.IsMouseOver || Dock.IsMouseOver || InfoPanel.IsMouseOver;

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
        Stage.ClearValue(CursorProperty);
        if (_staging) return;
        Chrome.Visibility = Visibility.Visible;
        Chrome.IsHitTestVisible = true;
        Motion.FadeTo(Chrome, 1, Motion.Normal);
        UpdateClock();
    }

    private void HideChrome()
    {
        if (!_chromeShown) return;
        _chromeShown = false;
        Chrome.IsHitTestVisible = false;
        Stage.Cursor = Cursors.None;
        CollapseVolume();
        var fade = new DoubleAnimation(Chrome.Opacity, 0, TimeSpan.FromMilliseconds(Motion.Enabled ? 320 : 1)) { EasingFunction = Motion.Smooth };
        fade.Completed += (_, _) => { if (!_chromeShown) Chrome.Visibility = Visibility.Collapsed; };
        Chrome.BeginAnimation(OpacityProperty, fade);
    }

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if ((position - _lastPointer).Length < 2) return;
        _lastPointer = position;
        Poke();
    }

    private void Stage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        // A click plays or pauses; a press that moves drags the window (as in the picture viewer).
        var start = e.GetPosition(this);
        void Up(object s, MouseButtonEventArgs args)
        {
            Stage.MouseLeftButtonUp -= Up;
            if ((args.GetPosition(this) - start).Length < 4) TogglePlay();
        }
        Stage.MouseLeftButtonUp += Up;
        if (!_fullscreen)
        {
            Stage.MouseMove += DragWhenMoved;
            void DragWhenMoved(object s, MouseEventArgs args)
            {
                Stage.MouseMove -= DragWhenMoved;
                if (args.LeftButton != MouseButtonState.Pressed || (args.GetPosition(this) - start).Length < 4) return;
                Stage.MouseLeftButtonUp -= Up;
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        }
    }

    // ---- timeline ----------------------------------------------------------------------------------------------------

    private void OnTimelineSeek(double fraction, bool final)
    {
        if (_session is not { } session || session.Length <= TimeSpan.Zero) return;
        var time = TimeSpan.FromMilliseconds(session.Length.TotalMilliseconds * fraction);
        PositionText.Text = Format(time);
        // While dragging, the player is asked a dozen times a second at most; the release always seeks exactly.
        var now = Stopwatch.GetTimestamp();
        if (!final && Stopwatch.GetElapsedTime(_lastDragSeek, now).TotalMilliseconds < 80) return;
        _lastDragSeek = now;
        session.Seek(time);
    }

    private void OnTimelineHover(double? fraction, double x)
    {
        if (fraction is not { } f || _session is not { Length.TotalMilliseconds: > 0 } session || session.Info is not { HasVideo: true } info)
        {
            if (HoverCard.Visibility == Visibility.Visible) HoverCard.Visibility = Visibility.Collapsed;
            _hoverBucket = -1;
            return;
        }
        var time = TimeSpan.FromMilliseconds(session.Length.TotalMilliseconds * f);
        HoverTime.Text = Format(time);
        if (_thumbnailer is null && VideoEngine.GetAsync() is { IsCompletedSuccessfully: true } engine)
        {
            _thumbnailer = new FrameThumbnailer(engine.Result, session.Path, info.DisplayAspect, session.Length, Dispatcher);
            _thumbnailer.FrameReady += OnHoverFrame;
            var aspect = info.DisplayAspect > 0.05 ? info.DisplayAspect : 16 / 9.0;
            HoverFrameHost.Height = Math.Round(Math.Clamp(192 / aspect, 60, 192));
            HoverFrameHost.Width = 192;
        }
        if (_thumbnailer is { } thumbnailer)
        {
            var bucket = thumbnailer.BucketOf(time);
            if (bucket != _hoverBucket)
            {
                _hoverBucket = bucket;
                if (thumbnailer.Request(time) is { } frame) HoverFrame.Source = frame;
            }
        }
        if (HoverCard.Visibility != Visibility.Visible)
        {
            HoverCard.Visibility = Visibility.Visible;
            Motion.Enter(HoverCard, dy: 4, scale: 0.97, milliseconds: Motion.Quick);
        }
        HoverCard.UpdateLayout();
        var origin = Timeline.TranslatePoint(new Point(x, 0), HoverLayer);
        var cardWidth = HoverCard.ActualWidth;
        Canvas.SetLeft(HoverCard, Math.Clamp(origin.X - cardWidth / 2, 8, Math.Max(8, HoverLayer.ActualWidth - cardWidth - 8)));
        Canvas.SetTop(HoverCard, Dock.TranslatePoint(new Point(0, 0), HoverLayer).Y - HoverCard.ActualHeight - 8);
    }

    private void OnHoverFrame(int bucket, BitmapSource frame)
    {
        if (bucket == _hoverBucket) HoverFrame.Source = frame;
    }

    // ---- buttons -----------------------------------------------------------------------------------------------------

    private void TogglePlay()
    {
        if (_session is not { } session || session.State == VideoState.Failed) return;
        session.TogglePlay();
        Poke();
    }

    private void SetPinned(bool pinned, bool raise = true)
    {
        _pinned = pinned;
        PinButton.Content = pinned ? "\uE840" : "\uE718";
        PinButton.Tag = pinned ? "on" : null;
        Topmost = pinned || _fullscreen || _pip;
        if (raise) PinChanged?.Invoke(pinned);
    }

    private void Seek(double seconds)
    {
        if (_session is not { } session) return;
        session.SeekBy(seconds);
        UpdateClock();
        Poke();
    }

    private void StepSpeed(int direction)
    {
        if (_session is not { } session) return;
        var index = Array.FindIndex(Speeds, s => Math.Abs(s - session.Rate) < 0.01);
        if (index < 0) index = 3;
        SetSpeed(Speeds[Math.Clamp(index + direction, 0, Speeds.Length - 1)]);
    }

    private void SetSpeed(float speed)
    {
        if (_session is not { } session) return;
        session.SetRate(speed);
        var label = speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";
        SpeedButton.Content = label;
        SpeedButton.Tag = Math.Abs(speed - 1) > 0.01 ? "on" : null;
        ShowToast("Speed " + label);
    }

    private void ToggleLoop()
    {
        var on = LoopButton.Tag is not "on";
        LoopButton.Tag = on ? "on" : null;
        if (_session is { } session) session.Loop = on;
        ShowToast(on ? "Loop on" : "Loop off");
    }

    private void ChangeVolume(double delta)
    {
        var volume = Math.Clamp(Math.Round((VolumeSlider.Value + delta) * 20) / 20, 0, 1);
        VolumeChanged?.Invoke(volume);
        ShowToast($"Volume {volume * 100:0}%");
    }

    private void ToggleMute() => MuteToggled?.Invoke();

    private void ShiftSubtitles(int milliseconds)
    {
        if (_session is not { } session) return;
        session.SubtitleDelay += TimeSpan.FromMilliseconds(milliseconds);
        var ms = session.SubtitleDelay.TotalMilliseconds;
        ShowToast(Math.Abs(ms) < 1 ? "Subtitle delay 0 ms" : $"Subtitle delay {(ms > 0 ? "+" : "−")}{Math.Abs(ms):0} ms");
    }

    private void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!_pinned);
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void Previous_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void Back_Click(object sender, RoutedEventArgs e) => Seek(-10);
    private void Forward_Click(object sender, RoutedEventArgs e) => Seek(10);
    private void Info_Click(object sender, RoutedEventArgs e) => SetInfoOpen(!_infoOpen);
    private void More_Click(object sender, RoutedEventArgs e) => ShowContextMenu(MoreButton, fromPointer: false);
    private void Loop_Click(object sender, RoutedEventArgs e) => ToggleLoop();
    private void Pip_Click(object sender, RoutedEventArgs e) => SetPip(!_pip);
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void Volume_Click(object sender, RoutedEventArgs e) => ToggleMute();
    private void Speed_Click(object sender, RoutedEventArgs e) => ShowSpeedMenu();
    private void Audio_Click(object sender, RoutedEventArgs e) => ShowAudioMenu();
    private void Subtitles_Click(object sender, RoutedEventArgs e) => ShowSubtitleMenu();

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        VolumeChanged?.Invoke(e.NewValue);
    }

    private void VolumeGroup_MouseEnter(object sender, MouseEventArgs e)
    {
        _volumeOpen = true;
        VolumeSlider.BeginAnimation(WidthProperty, new DoubleAnimation(84, TimeSpan.FromMilliseconds(Motion.Enabled ? 200 : 1)) { EasingFunction = Motion.Decelerate });
    }

    private void VolumeGroup_MouseLeave(object sender, MouseEventArgs e) => CollapseVolume();

    private void CollapseVolume()
    {
        if (!_volumeOpen) return;
        _volumeOpen = false;
        VolumeSlider.BeginAnimation(WidthProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(Motion.Enabled ? 240 : 1)) { EasingFunction = Motion.Smooth, BeginTime = TimeSpan.FromMilliseconds(250) });
    }

    private void VolumeGroup_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ChangeVolume(e.Delta > 0 ? 0.05 : -0.05);
        e.Handled = true;
    }

    // ---- menus -------------------------------------------------------------------------------------------------------

    private void OpenMenuAbove(ContextMenu menu, FrameworkElement anchor)
    {
        Poke();
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.VerticalOffset = -6;
        menu.Closed += (_, _) => Poke();
        menu.IsOpen = true;
    }

    private void ShowSpeedMenu()
    {
        if (_session is not { } session) return;
        var menu = PeekMenu.Create();
        foreach (var speed in Speeds.Reverse())
        {
            var value = speed;
            menu.Items.Add(PeekMenu.Item(speed == 1 ? "Normal" : speed.ToString("0.##", CultureInfo.InvariantCulture) + "×", null, () => SetSpeed(value), isChecked: Math.Abs(session.Rate - speed) < 0.01));
        }
        OpenMenuAbove(menu, SpeedButton);
    }

    private void ShowAudioMenu()
    {
        if (_session is not { } session) return;
        var menu = PeekMenu.Create();
        var tracks = session.AudioTracks;
        if (tracks.Count == 0) menu.Items.Add(PeekMenu.Item("No audio", null, () => { }, enabled: false));
        foreach (var track in tracks)
        {
            var id = track.Id;
            menu.Items.Add(PeekMenu.Item(track.Name ?? $"Track {id}", null, () => session.SetAudioTrack(id), isChecked: session.AudioTrack == id));
        }
        OpenMenuAbove(menu, AudioButton);
    }

    private void ShowSubtitleMenu()
    {
        if (_session is not { } session) return;
        var menu = PeekMenu.Create();
        var tracks = session.SubtitleTracks;
        menu.Items.Add(PeekMenu.Item("Off", null, () => { session.SetSubtitleTrack(-1); UpdateTrackButtons(); }, isChecked: session.SubtitleTrack < 0));
        foreach (var track in tracks)
        {
            var id = track.Id;
            menu.Items.Add(PeekMenu.Item(track.Name ?? $"Track {id}", null, () => { session.SetSubtitleTrack(id); UpdateTrackButtons(); }, isChecked: session.SubtitleTrack == id));
        }
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Load subtitle file…", "\uE8E5", LoadSubtitles));
        menu.Items.Add(PeekMenu.Item("Show earlier", null, () => ShiftSubtitles(-100), "G", enabled: session.SubtitleTrack >= 0));
        menu.Items.Add(PeekMenu.Item("Show later", null, () => ShiftSubtitles(100), "H", enabled: session.SubtitleTrack >= 0));
        if (Math.Abs(session.SubtitleDelay.TotalMilliseconds) >= 1)
            menu.Items.Add(PeekMenu.Item($"Reset delay ({session.SubtitleDelay.TotalMilliseconds:+0;−0} ms)", null, () => { session.SubtitleDelay = TimeSpan.Zero; ShowToast("Subtitle delay 0 ms"); }));
        OpenMenuAbove(menu, SubtitlesButton);
    }

    private void LoadSubtitles()
    {
        if (_session is not { } session) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load subtitles",
            Filter = "Subtitles|" + string.Join(';', VideoFormats.SubtitleExtensions.Select(e => "*" + e)) + "|All files|*.*",
            InitialDirectory = Path.GetDirectoryName(session.Path)
        };
        if (dialog.ShowDialog(this) != true) return;
        session.AddSubtitleFile(dialog.FileName);
        SubtitlesButton.Tag = "on";
        ShowToast("Subtitles: " + Path.GetFileName(dialog.FileName));
    }

    private void ShowContextMenu(FrameworkElement anchor, bool fromPointer)
    {
        Poke();
        var session = _session;
        var hasFile = FilePath is { Length: > 0 } && File.Exists(FilePath);
        var canPlay = session is { State: not VideoState.Failed };
        var menu = PeekMenu.Create();
        menu.Items.Add(PeekMenu.Item(session?.IsPlaying == true ? "Pause" : "Play", session?.IsPlaying == true ? "\uE769" : "\uE768", TogglePlay, "K", enabled: canPlay));
        menu.Items.Add(PeekMenu.Item("Next frame", null, () => session?.StepFrame(1), ".", enabled: canPlay && session!.HasFrame));
        menu.Items.Add(PeekMenu.Item("Previous frame", null, () => session?.StepFrame(-1), ",", enabled: canPlay && session!.HasFrame));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Save frame as PNG…", "\uE722", SaveFrame, "Ctrl+S", enabled: canPlay && session!.HasFrame));
        menu.Items.Add(PeekMenu.Item("Copy path", "\uE71B", () => SetClipboardText(FilePath!), "Ctrl+C", enabled: hasFile));
        menu.Items.Add(PeekMenu.Item("Open in default player", "\uE8A7", OpenExternally, "O", enabled: hasFile));
        menu.Items.Add(PeekMenu.Item("Show in Explorer", "\uE838", ShowInExplorer, enabled: hasFile));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Loop", null, ToggleLoop, "R", isChecked: LoopButton.Tag is "on"));
        menu.Items.Add(PeekMenu.Item("Picture in picture", null, () => SetPip(!_pip), "Ctrl+P", isChecked: _pip));
        menu.Items.Add(PeekMenu.Item(_fullscreen ? "Leave full screen" : "Full screen", _fullscreen ? "\uE73F" : "\uE740", ToggleFullscreen, "F"));
        menu.Items.Add(PeekMenu.Item("Details", null, () => SetInfoOpen(!_infoOpen), "I", isChecked: _infoOpen));
        menu.Items.Add(PeekMenu.Item("Keep on top", null, () => SetPinned(!_pinned), "P", isChecked: _pinned));
        menu.Items.Add(PeekMenu.Divider());
        menu.Items.Add(PeekMenu.Item("Close", "\uE8BB", () => CloseRequested?.Invoke(), "Esc"));
        if (fromPointer)
        {
            menu.PlacementTarget = this;
            menu.IsOpen = true;
        }
        else
        {
            menu.PlacementTarget = anchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.VerticalOffset = 6;
            menu.IsOpen = true;
        }
    }

    private void SaveFrame()
    {
        if (_session is not { HasFrame: true } session) return;
        var position = session.Position;
        var name = $"{Path.GetFileNameWithoutExtension(session.Path)} {(int)position.TotalHours:00}-{position.Minutes:00}-{position.Seconds:00}.png";
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save frame",
            Filter = "PNG image|*.png",
            FileName = name,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        var wasPlaying = session.IsPlaying;
        if (wasPlaying) session.Pause();
        if (dialog.ShowDialog(this) == true)
            ShowToast(session.SaveFrame(dialog.FileName) ? "Frame saved" : "Couldn't save the frame");
        if (wasPlaying) session.Play();
    }

    private void OpenExternally()
    {
        if (FilePath is not { Length: > 0 } path) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            _session?.Pause();
        }
        catch (Exception exception) { ShowToast("No player is set up for this file"); Debug.WriteLine(exception.Message); }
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
        if (_session is not { } session) return;
        var rows = new List<(string, string)>();
        if (session.Info is { } d)
        {
            rows.Add(("Container", d.Container));
            if (d.FileBytes > 0) rows.Add(("File", FormatBytes(d.FileBytes)));
            if (d.Duration > TimeSpan.Zero) rows.Add(("Duration", Format(d.Duration)));
            if (d.HasVideo)
            {
                rows.Add(("Resolution", $"{d.Width:N0} × {d.Height:N0}"));
                rows.Add(("Aspect ratio", AspectText(d.DisplayAspect > 0 ? d.DisplayAspect : d.Width / (double)d.Height)));
                if (d.FrameRate > 0) rows.Add(("Frame rate", $"{d.FrameRate.ToString(d.FrameRate % 1 < 0.005 ? "0" : "0.###", CultureInfo.InvariantCulture)} fps"));
                if (d.VideoCodec is { } codec) rows.Add(("Video", codec));
                if (d.VideoBitrate > 0) rows.Add(("Video bitrate", FormatBitrate(d.VideoBitrate)));
            }
            if (d.OverallBitrate > 0) rows.Add(("Bitrate", FormatBitrate(d.OverallBitrate) + " overall"));
            if (d.AudioCodec is { } audio) rows.Add(("Audio", audio));
            if (d.SampleRate > 0) rows.Add(("Sample rate", $"{d.SampleRate / 1000.0:0.#} kHz"));
            if (d.Channels > 0) rows.Add(("Channels", d.Channels switch { 1 => "Mono", 2 => "Stereo", 6 => "5.1", 8 => "7.1", var n => n.ToString(CultureInfo.InvariantCulture) }));
            if (d.AudioTracks.Count > 1) rows.Add(("Audio tracks", string.Join("\n", d.AudioTracks)));
            if (d.SubtitleTracks.Count > 0) rows.Add(("Subtitles", string.Join("\n", d.SubtitleTracks)));
        }
        if (session.HardwareDecoding is { } hardware)
            rows.Add(("Decoding", hardware ? "Hardware" + (session.HardwareApi is { Length: > 0 } api ? $" ({api})" : "") : "Software"));
        if (session.Surface.Bitmap is { } frame && session.Info is { HasVideo: true } shown && (frame.PixelWidth < shown.Width - 2 || frame.PixelHeight < shown.Height - 2))
            rows.Add(("Shown at", $"{frame.PixelWidth:N0} × {frame.PixelHeight:N0} (screen size)"));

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

    private static string AspectText(double aspect)
    {
        (double Value, string Name)[] known = [(16 / 9.0, "16:9"), (4 / 3.0, "4:3"), (21 / 9.0, "21:9"), (64 / 27.0, "21:9"), (2.39, "2.39:1"), (1.85, "1.85:1"), (1, "1:1"), (9 / 16.0, "9:16"), (3 / 2.0, "3:2"), (5 / 4.0, "5:4"), (2.0, "2:1")];
        foreach (var (value, name) in known)
            if (Math.Abs(aspect - value) / value < 0.012) return name;
        return aspect.ToString("0.00", CultureInfo.InvariantCulture) + ":1";
    }

    private static string FormatBitrate(long bitsPerSecond)
        => bitsPerSecond >= 1_000_000 ? $"{bitsPerSecond / 1_000_000.0:0.#} Mbit/s" : $"{bitsPerSecond / 1000.0:0} kbit/s";

    private static string FormatBytes(long bytes)
        => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
            _ => $"{bytes / 1073741824.0:0.##} GB"
        };

    // ---- keyboard, drops ---------------------------------------------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (e.OriginalSource is Slider && key is Key.Left or Key.Right) return;
        Poke();
        switch (key)
        {
            case Key.Escape:
                if (_fullscreen) ToggleFullscreen();
                else if (_pip) SetPip(false);
                else CloseRequested?.Invoke();
                break;
            case Key.Space:
                CloseRequested?.Invoke();
                break;
            case Key.K or Key.Enter or Key.MediaPlayPause or Key.Play or Key.Pause:
                TogglePlay();
                break;
            case Key.Left:
                Seek(control ? -30 : shift ? -1 : -5);
                break;
            case Key.Right:
                Seek(control ? 30 : shift ? 1 : 5);
                break;
            case Key.J:
                Seek(-10);
                break;
            case Key.L:
                Seek(10);
                break;
            case Key.Home:
                _session?.Seek(TimeSpan.Zero);
                break;
            case Key.PageUp or Key.MediaPreviousTrack:
                PreviousRequested?.Invoke();
                break;
            case Key.PageDown or Key.MediaNextTrack:
                NextRequested?.Invoke();
                break;
            case Key.Up:
                ChangeVolume(0.05);
                break;
            case Key.Down:
                ChangeVolume(-0.05);
                break;
            case Key.M or Key.VolumeMute:
                ToggleMute();
                break;
            case Key.OemComma:
                _session?.StepFrame(-1);
                break;
            case Key.OemPeriod:
                _session?.StepFrame(1);
                break;
            case Key.OemOpenBrackets:
                StepSpeed(-1);
                break;
            case Key.OemCloseBrackets:
                StepSpeed(1);
                break;
            case Key.Back:
                SetSpeed(1);
                break;
            case Key.G:
                ShiftSubtitles(-100);
                break;
            case Key.H:
                ShiftSubtitles(100);
                break;
            case Key.A:
                CycleAudio();
                break;
            case Key.S when control:
                SaveFrame();
                break;
            case Key.S:
                CycleSubtitles();
                break;
            case Key.C when control:
                if (FilePath is { Length: > 0 } path) { SetClipboardText(path); ShowToast("Path copied"); }
                break;
            case Key.O:
                OpenExternally();
                break;
            case Key.R:
                ToggleLoop();
                break;
            case Key.P when control:
                SetPip(!_pip);
                break;
            case Key.P:
                SetPinned(!_pinned);
                break;
            case Key.F or Key.F11:
                ToggleFullscreen();
                break;
            case Key.I:
                SetInfoOpen(!_infoOpen);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void CycleAudio()
    {
        if (_session is not { } session || session.AudioTracks is not { Count: > 1 } tracks) return;
        var index = tracks.ToList().FindIndex(t => t.Id == session.AudioTrack);
        var next = tracks[(index + 1) % tracks.Count];
        session.SetAudioTrack(next.Id);
        ShowToast("Audio: " + next.Name);
    }

    private void CycleSubtitles()
    {
        if (_session is not { } session) return;
        var tracks = session.SubtitleTracks;
        if (tracks.Count == 0) { ShowToast("No subtitles"); return; }
        var index = tracks.ToList().FindIndex(t => t.Id == session.SubtitleTrack);
        if (index == tracks.Count - 1) { session.SetSubtitleTrack(-1); ShowToast("Subtitles off"); }
        else { var next = tracks[index + 1]; session.SetSubtitleTrack(next.Id); ShowToast("Subtitles: " + next.Name); }
        UpdateTrackButtons();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedFile(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            // A subtitle file dropped on a playing video is loaded into it; anything else goes to the preview it belongs to.
            var subtitle = files.FirstOrDefault(f => VideoFormats.SubtitleExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
            if (subtitle is not null && _session is { } session)
            {
                session.AddSubtitleFile(subtitle);
                SubtitlesButton.Tag = "on";
                ShowToast("Subtitles: " + Path.GetFileName(subtitle));
            }
            else if (DroppedFile(e) is { } path) FileDropped?.Invoke(path);
        }
        e.Handled = true;
    }

    private static string? DroppedFile(DragEventArgs e)
        => e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.FirstOrDefault(f => (PreviewFormats.IsSupported(f) || VideoFormats.SubtitleExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) && File.Exists(f))
            : null;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!((App)Application.Current).IsExiting)
        {
            e.Cancel = true;
            CloseRequested?.Invoke();
            return;
        }
        base.OnClosing(e);
    }
}
