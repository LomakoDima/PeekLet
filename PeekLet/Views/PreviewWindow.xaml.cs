using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PeekLet.Audio;
using PeekLet.Controls;
using PeekLet.Shell;

namespace PeekLet.Views;

// The floating player. It knows how to look (the colours of the cover, the motion between files) and reports what the
// user asked for; what to play, and when, is the PreviewController's business.
public partial class PreviewWindow : Window
{
    private const int ArtworkDissolve = 420; // ms; a new cover is slower than a control's motion, like a cut in a film
    private const int AmbientDissolve = 640;
    private const double DipWidth = 440, DipHeight = 230;

    private readonly SolidColorBrush _accent = new(ArtworkPalette.Default.Accent);
    private readonly GradientStop _glowCenter = new(ArtworkPalette.Default.Glow, 0);
    private readonly GradientStop _glowMiddle = new(ArtworkPalette.Default.GlowSecondary, 0.6);
    private readonly GradientStop _glowEdge = new(Colors.Transparent, 1);
    private bool _glass;
    private bool _hiding;
    private int _direction = 1;
    private bool _warm;

    public PreviewWindow()
    {
        InitializeComponent();
        Model = new PlayerViewModel();
        DataContext = Model;
        PlayerAccent.SetBrush(this, _accent);
        Glow.Background = new RadialGradientBrush
        {
            Center = new Point(0.18, 0.3), GradientOrigin = new Point(0.18, 0.3), RadiusX = 0.95, RadiusY = 1.5,
            GradientStops = { _glowCenter, _glowMiddle, _glowEdge }
        };
        Model.PropertyChanged += Model_PropertyChanged;
        Scrubber.SeekRequested += (fraction, final) => SeekRequested?.Invoke(fraction, final);
        IsVisibleChanged += (_, _) => { if (IsVisible && !_warm) PlayEntrance(); };
        SourceInitialized += (_, _) =>
        {
            _glass = WindowBackdrop.TryApply(this);
            // Without Windows' blur the tint must carry the whole surface: nearly opaque, as in FluentFlow.
            Surface.Background = _glass ? new SolidColorBrush(Color.FromArgb(0xB4, 0x13, 0x13, 0x17)) : (Brush)FindResource("PlayerSurfaceBrush");
        };
    }

    public PlayerViewModel Model { get; }

    public event Action? PlayPauseRequested, PreviousRequested, NextRequested, CloseRequested, MuteRequested;
    public event Action<double, bool>? SeekRequested;        // fraction of the song, final (button released)
    public event Action<double>? SeekByRequested;            // seconds, negative for backwards
    public event Action<string>? FileDropped;

    // ---- showing and hiding ------------------------------------------------------------------------------------------

    // Builds everything the first real preview would build (templates, the blur, the glass) while the window is out of
    // sight, so that preview appears at once.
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
        // One frame rendered is all it takes; the window is then hidden again.
        Dispatcher.BeginInvoke(() =>
        {
            if (!_warm) return; // a real preview took the window over in the meantime
            Hide();
            ShowActivated = true;
            Opacity = 1;
            _warm = false;
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    // Brings the preview up on the monitor of the window the user was in (the centre of that screen, a little high).
    public void Present(IntPtr anchor, bool keepOnTop)
    {
        Topmost = keepOnTop;
        _hiding = false;
        var wasWarming = _warm;
        _warm = false;
        if (!IsVisible || wasWarming)
        {
            ShowActivated = true;
            Opacity = 1;
            Place(anchor);
            Root.Opacity = 1;
            Motion.Reset(Root);
            if (IsVisible) PlayEntrance(); // the warm-up had shown it out of sight already
            else Show();
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Native.ForceForeground(new WindowInteropHelper(this).Handle);
        Activate();
    }

    public void Dismiss(Action done)
    {
        if (!IsVisible || _hiding)
        {
            done();
            return;
        }
        _hiding = true;
        Motion.Leave(Root, () =>
        {
            _hiding = false;
            Hide();
            Motion.Reset(Root);
            done();
        }, dy: 6, scale: 0.985, milliseconds: Motion.Quick);
    }

    private void Place(IntPtr anchor)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var monitor = anchor != IntPtr.Zero ? Native.MonitorFromWindow(anchor, 2) : IntPtr.Zero;
        if (monitor == IntPtr.Zero && Native.GetCursorPos(out var cursor)) monitor = Native.MonitorFromPoint(cursor, 2);
        var info = new Native.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfo(monitor, ref info)) return;
        Native.GetDpiForMonitor(monitor, 0, out var dpiX, out _);
        var scale = (dpiX == 0 ? 96 : dpiX) / 96.0;
        int width = (int)Math.Round(DipWidth * scale), height = (int)Math.Round(DipHeight * scale);
        var work = info.Work;
        var x = work.Left + (work.Width - width) / 2;
        var y = work.Top + (int)((work.Height - height) * 0.38);
        Native.SetWindowPos(handle, IntPtr.Zero, x, y, width, height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    // Opening: the cover settles first and the rest follows a beat behind, top to bottom.
    private void PlayEntrance()
    {
        Motion.Enter(Root, dy: 8, scale: 0.985, milliseconds: Motion.Normal);
        Motion.Enter(ArtworkFrame, scale: 0.94, milliseconds: Motion.Slow);
        Motion.Enter(TrackText, dy: 6, milliseconds: Motion.Slow, delay: 40);
        Motion.Enter(TransportControls, dy: 6, milliseconds: Motion.Slow, delay: 80);
        Motion.Enter(Timeline, dy: 4, milliseconds: Motion.Slow, delay: 110);
    }

    // ---- what is on screen -------------------------------------------------------------------------------------------

    // A new file: the title comes in from the side that was skipped to, and the cover and the colours dissolve to the new
    // ones. direction is +1 for a later file, -1 for an earlier one.
    internal void ShowTrack(ImageSource cover, ImageSource? ambient, ArtworkPalette palette, int direction, bool animate)
    {
        _direction = direction == 0 ? 1 : direction;
        ArtworkPrevious.Source = animate ? ArtworkCurrent.Source : null;
        AmbientPrevious.Source = animate ? AmbientCurrent.Source : null;
        ArtworkCurrent.Source = cover;
        AmbientCurrent.Source = ambient ?? cover;

        var clear = Color.FromArgb(0, palette.GlowSecondary.R, palette.GlowSecondary.G, palette.GlowSecondary.B);
        Motion.ColorTo(_accent, palette.Accent, animate, ArtworkDissolve);
        Motion.ColorTo(_glowCenter, palette.Glow, animate, AmbientDissolve);
        Motion.ColorTo(_glowMiddle, palette.GlowSecondary, animate, AmbientDissolve);
        Motion.ColorTo(_glowEdge, clear, animate, AmbientDissolve);

        if (!animate || !Motion.Enabled)
        {
            Motion.Reset(ArtworkCurrent);
            Motion.Reset(AmbientCurrent);
            ArtworkPrevious.Source = AmbientPrevious.Source = null;
            return;
        }
        Motion.Reset(ArtworkPrevious);
        Motion.Reset(AmbientPrevious);
        Motion.Enter(ArtworkCurrent, scale: 1.06, milliseconds: ArtworkDissolve);
        Motion.FadeTo(ArtworkPrevious, 0, ArtworkDissolve);
        Motion.Enter(AmbientCurrent, milliseconds: AmbientDissolve);
        Motion.FadeTo(AmbientPrevious, 0, AmbientDissolve);
    }

    // Gives the images back once the preview is closed: a hidden window should not keep a cover in memory.
    public void ClearImages()
    {
        ArtworkCurrent.Source = ArtworkPrevious.Source = null;
        AmbientCurrent.Source = AmbientPrevious.Source = null;
        Scrubber.SetBars(null);
    }

    public void SetWaveform(float[]? bars) => Scrubber.SetBars(bars);

    // force: the user is moving the position themselves, so show it even while they hold the timeline.
    public void SetPosition(double fraction, bool canSeek, bool force = false)
    {
        Scrubber.CanSeek = canSeek;
        if (force || !Scrubber.IsDragging) Scrubber.Position = fraction;
    }

    public bool IsScrubbing => Scrubber.IsDragging;

    public void SetSpectrumVisible(bool visible)
    {
        Spectrum.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) Spectrum.Show(ReadOnlySpan<float>.Empty);
    }

    public void SetSpectrum(ReadOnlySpan<float> levels) => Spectrum.Show(levels);

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.IsPlaying):
                ShowPlayState(Model.IsPlaying, IsVisible);
                break;
            case nameof(PlayerViewModel.Title):
                if (IsVisible && !_warm) Motion.Enter(TrackText, dx: 16 * _direction, milliseconds: Motion.Slow);
                break;
        }
    }

    private void ShowPlayState(bool playing, bool animate)
    {
        var (shown, hidden) = playing ? (PauseGlyph, PlayGlyph) : (PlayGlyph, PauseGlyph);
        if (animate)
        {
            Motion.Enter(shown, scale: 0.5);
            Motion.FadeTo(hidden, 0, Motion.Quick);
            return;
        }
        Motion.Reset(shown);
        Motion.Reset(hidden);
        hidden.Opacity = 0;
    }

    // ---- input -------------------------------------------------------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (key)
        {
            case Key.Space or Key.Escape:
                CloseRequested?.Invoke();
                break;
            case Key.Enter when e.OriginalSource is not Button:
            case Key.K or Key.MediaPlayPause:
                PlayPauseRequested?.Invoke();
                break;
            case Key.Left:
                SeekByRequested?.Invoke(control ? -30 : -5);
                break;
            case Key.Right:
                SeekByRequested?.Invoke(control ? 30 : 5);
                break;
            case Key.Up when control:
                Model.Volume += 0.05;
                break;
            case Key.Down when control:
                Model.Volume -= 0.05;
                break;
            case Key.Up or Key.PageUp or Key.MediaPreviousTrack:
                PreviousRequested?.Invoke();
                break;
            case Key.Down or Key.PageDown or Key.MediaNextTrack:
                NextRequested?.Invoke();
                break;
            case Key.Home:
                SeekRequested?.Invoke(0, true);
                break;
            case Key.M:
                MuteRequested?.Invoke();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        Model.Volume += Math.Sign(e.Delta) * 0.04;
        e.Handled = true;
    }

    // Buttons, the slider and the timeline handle their own presses, so this only sees the window's background.
    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); }
        catch (InvalidOperationException) { /* the button was released already */ }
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
        => e.Data.GetData(DataFormats.FileDrop) is string[] files ? files.FirstOrDefault(f => PeekLet.Preview.PreviewFormats.IsSupported(f) && File.Exists(f)) : null;

    private void Artwork_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Model.CanPlay) PlayPauseRequested?.Invoke();
        e.Handled = true;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void Previous_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void Mute_Click(object sender, RoutedEventArgs e) => MuteRequested?.Invoke();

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
