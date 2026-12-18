using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PeekLet.Controls;

// The timeline, drawn from the file's real waveform: a row of slim bars in the language of FluentFlow's progress line,
// mirrored around the middle, each as tall as the audio is loud at that moment of the song. Played bars take the cover's
// accent (the bar being played fills as the song moves); the rest stay quiet. Click or drag to seek; hovering shows where
// a click would land. While the waveform is still being measured, the bars not reached yet rest as a thin line.
public sealed class WaveformScrubber : FrameworkElement
{
    public static readonly DependencyProperty PositionProperty = DependencyProperty.Register(
        nameof(Position), typeof(double), typeof(WaveformScrubber),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(WaveformScrubber),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(WaveformScrubber),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CanSeekProperty = DependencyProperty.Register(
        nameof(CanSeek), typeof(bool), typeof(WaveformScrubber), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double BarWidth = 3, BarGap = 2, RestHeight = 2, Swell = 3;
    private float[] _bars = [];
    private double _hover = -1;      // 0..1 while the pointer is over the line
    private bool _dragging;

    public WaveformScrubber()
    {
        Focusable = true;
        Cursor = Cursors.Hand;
        FocusVisualStyle = null;
        SnapsToDevicePixels = false;
    }

    // 0..1 of the song.
    public double Position
    {
        get => (double)GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    // The accent is inherited from the window (PlayerAccent), like every coloured part of the player.
    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    // False until there is something to seek in (a file is open and its length is known).
    public bool CanSeek
    {
        get => (bool)GetValue(CanSeekProperty);
        set => SetValue(CanSeekProperty, value);
    }

    public bool IsDragging => _dragging;

    // Raised while the user drags or clicks; the value is a fraction of the song. final is true on release.
    public event Action<double, bool>? SeekRequested;

    // The bars (0..1 each). The array is read, not kept in step with later changes: set a new one.
    public void SetBars(float[]? bars)
    {
        _bars = bars ?? [];
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, Math.Min(availableSize.Height, 32));

    protected override void OnRender(DrawingContext drawing)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < BarWidth || height <= 0) return;

        var count = Math.Max(1, (int)((width + BarGap) / (BarWidth + BarGap)));
        var step = count > 1 ? (width - BarWidth) / (count - 1) : 0;
        var pixel = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var position = Math.Clamp(Position, 0, 1) * count;
        var hover = _hover >= 0 ? _hover * count : -1;
        var radius = BarWidth / 2;
        var accent = Accent;
        var track = TrackBrush;

        for (var i = 0; i < count; i++)
        {
            // Each bar shows the loudest of the waveform's bars it covers.
            var tall = RestHeight;
            if (_bars.Length > 0)
            {
                var from = (int)((long)i * _bars.Length / count);
                var to = Math.Max(from + 1, (int)((long)(i + 1) * _bars.Length / count));
                var level = 0f;
                for (var j = from; j < Math.Min(to, _bars.Length); j++) level = Math.Max(level, _bars[j]);
                tall = RestHeight + (height - RestHeight) * level;
                // The playing position lifts its neighbours a little, so it reads at a glance without a thumb.
                if (CanSeek) tall = Math.Min(height, tall + Lift(i + 0.5 - position) * 3);
            }

            var x = Math.Round(i * step * pixel) / pixel;
            var barHeight = Math.Max(RestHeight, Math.Round(tall * pixel) / pixel);
            var y = Math.Round((height - barHeight) / 2 * pixel) / pixel;
            var bar = new Rect(x, y, BarWidth, barHeight);

            var played = Math.Clamp(position - i, 0, 1);
            if (played < 1) drawing.DrawRoundedRectangle(track, null, bar, radius, radius);
            if (played > 0)
            {
                drawing.PushOpacity(played);
                drawing.DrawRoundedRectangle(accent, null, bar, radius, radius);
                drawing.Pop();
            }
            // Where a click would land: the bars up to the pointer brighten a touch.
            if (hover >= 0 && i + 0.5 <= hover && played < 1)
            {
                drawing.PushOpacity(0.35);
                drawing.DrawRoundedRectangle(accent, null, bar, radius, radius);
                drawing.Pop();
            }
        }
    }

    private static double Lift(double distance)
    {
        var t = Math.Clamp(1 - Math.Abs(distance) / Swell, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private double FractionAt(MouseEventArgs e) => Math.Clamp(e.GetPosition(this).X / Math.Max(1, ActualWidth), 0, 1);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!CanSeek) return;
        Focus();
        _dragging = true;
        CaptureMouse();
        SeekRequested?.Invoke(FractionAt(e), false);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!CanSeek) return;
        _hover = FractionAt(e);
        if (_dragging) SeekRequested?.Invoke(_hover, false);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        SeekRequested?.Invoke(FractionAt(e), true);
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragging)
        {
            _dragging = false;
            SeekRequested?.Invoke(Math.Clamp(Position, 0, 1), true);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ScrubberPeer(this);

    // Narrators and UI Automation see a range: the position in the song, 0 to 100 %.
    private sealed class ScrubberPeer(WaveformScrubber owner) : FrameworkElementAutomationPeer(owner), System.Windows.Automation.Provider.IRangeValueProvider
    {
        protected override string GetClassNameCore() => nameof(WaveformScrubber);
        protected override string GetNameCore() => "Playback position";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        public override object? GetPattern(PatternInterface pattern)
            => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);

        public bool IsReadOnly => !owner.CanSeek;
        public double LargeChange => 10;
        public double Maximum => 100;
        public double Minimum => 0;
        public double SmallChange => 1;
        public double Value => owner.Position * 100;
        public void SetValue(double value) => owner.SeekRequested?.Invoke(Math.Clamp(value / 100, 0, 1), true);
    }
}
