using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PeekLet.Controls;

// The video timeline: a hairline rail that thickens under the pointer, played part in the accent, a dot at the playhead and
// a faint marker where the pointer is. Drawn directly (no template), so updating it every frame costs nothing.
internal sealed class SeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SeekBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(SeekBar), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty GrowthProperty = DependencyProperty.Register(
        "Growth", typeof(double), typeof(SeekBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Rail = Freeze(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush Hover = Freeze(new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush Dot = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7)));

    private double? _hover;
    private bool _dragging;

    public SeekBar()
    {
        Height = 20;
        Cursor = Cursors.Hand;
        Focusable = false;
    }

    // 0..1 of the length.
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public bool IsDragging => _dragging;

    // The pointer moved over the bar (fraction, x in the bar), or left it (null).
    public event Action<double?, double>? HoverChanged;

    // The user picked a place: while dragging (final false, may be throttled by the listener) and on release (final true).
    public event Action<double, bool>? SeekRequested;

    private static Brush Freeze(Brush brush) { brush.Freeze(); return brush; }

    private double Fraction(Point point) => ActualWidth <= 0 ? 0 : Math.Clamp(point.X / ActualWidth, 0, 1);

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        BeginAnimation(GrowthProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(Motion.Enabled ? 140 : 1)) { EasingFunction = Motion.Decelerate });
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragging) return;
        _hover = null;
        HoverChanged?.Invoke(null, 0);
        BeginAnimation(GrowthProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(Motion.Enabled ? 220 : 1)) { EasingFunction = Motion.Smooth });
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        _hover = Fraction(point);
        HoverChanged?.Invoke(_hover, Math.Clamp(point.X, 0, ActualWidth));
        if (_dragging)
        {
            Value = _hover.Value;
            SeekRequested?.Invoke(_hover.Value, false);
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = CaptureMouse();
        var fraction = Fraction(e.GetPosition(this));
        Value = fraction;
        SeekRequested?.Invoke(fraction, false);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        var fraction = Fraction(e.GetPosition(this));
        Value = fraction;
        SeekRequested?.Invoke(fraction, true);
        if (!IsMouseOver) OnMouseLeave(new MouseEventArgs(Mouse.PrimaryDevice, 0));
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0) return;
        var growth = (double)GetValue(GrowthProperty);
        var thickness = 3 + 2 * growth;
        var y = (height - thickness) / 2;
        var radius = thickness / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height)); // the whole height takes the pointer
        dc.DrawRoundedRectangle(Rail, null, new Rect(0, y, width, thickness), radius, radius);
        if (_hover is { } hover && hover > Value)
            dc.DrawRoundedRectangle(Hover, null, new Rect(0, y, width * hover, thickness), radius, radius);
        var played = width * Math.Clamp(Value, 0, 1);
        if (played > 0.5) dc.DrawRoundedRectangle(Accent, null, new Rect(0, y, played, thickness), radius, radius);
        var dot = 4 + 3 * growth;
        dc.DrawEllipse(Dot, null, new Point(Math.Clamp(played, dot, width - dot), height / 2), dot, dot);
    }
}
