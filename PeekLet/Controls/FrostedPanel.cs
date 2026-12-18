using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PeekLet.Controls;

// A floating panel of frosted glass: what lies behind it (the picture, drawn by BackdropSource) is blurred, tinted dark
// and held in a hairline rim. The blur is live (a visual brush of the source), so the glass follows zooming, panning
// and animated pictures; it costs nothing while the panel is hidden.
internal sealed class FrostedPanel : ContentControl
{
    private const double Bleed = 40; // the blur samples beyond the panel's edge, so the edge itself is not washed out

    public static readonly DependencyProperty BackdropSourceProperty = DependencyProperty.Register(
        nameof(BackdropSource), typeof(UIElement), typeof(FrostedPanel), new PropertyMetadata(null, (d, _) => ((FrostedPanel)d).Rebind()));
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(CornerRadius), typeof(FrostedPanel), new PropertyMetadata(new CornerRadius(16), (d, _) => ((FrostedPanel)d).UpdateClip()));
    public static readonly DependencyProperty WashProperty = DependencyProperty.Register(
        nameof(Wash), typeof(Brush), typeof(FrostedPanel), new PropertyMetadata(Brushes.Transparent));

    private Grid? _clipHost;
    private Border? _backdrop;
    private VisualBrush? _brush;
    private Rect _lastView;

    static FrostedPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(FrostedPanel), new FrameworkPropertyMetadata(typeof(FrostedPanel)));

    public FrostedPanel()
    {
        SizeChanged += (_, _) => { UpdateClip(); UpdateView(); };
        LayoutUpdated += (_, _) => UpdateView();
        IsVisibleChanged += (_, _) => { if (IsVisible) UpdateView(); };
    }

    public UIElement? BackdropSource { get => (UIElement?)GetValue(BackdropSourceProperty); set => SetValue(BackdropSourceProperty, value); }
    public CornerRadius CornerRadius { get => (CornerRadius)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    // A colour wash over the glass (the picture's palette), kept dim so text on the panel stays readable.
    public Brush Wash { get => (Brush)GetValue(WashProperty); set => SetValue(WashProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _clipHost = GetTemplateChild("PART_Clip") as Grid;
        _backdrop = GetTemplateChild("PART_Backdrop") as Border;
        Rebind();
        UpdateClip();
    }

    private void Rebind()
    {
        if (_backdrop is null) return;
        if (BackdropSource is null)
        {
            _brush = null;
            _backdrop.Background = null;
            return;
        }
        _brush = new VisualBrush(BackdropSource)
        {
            ViewboxUnits = BrushMappingMode.Absolute, ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top
        };
        _backdrop.Background = _brush;
        _lastView = default;
        UpdateView();
    }

    // Points the brush at the part of the source that lies behind the panel.
    private void UpdateView()
    {
        if (_backdrop is null || _brush is null || BackdropSource is null || !IsVisible) return;
        if (_backdrop.ActualWidth <= 0 || _backdrop.ActualHeight <= 0) return;
        Rect view;
        try { view = _backdrop.TransformToVisual(BackdropSource).TransformBounds(new Rect(0, 0, _backdrop.ActualWidth, _backdrop.ActualHeight)); }
        catch (InvalidOperationException) { return; } // not in the same visual tree yet
        if (view == _lastView) return;
        _lastView = view;
        _brush.Viewbox = view;
        _brush.Viewport = new Rect(0, 0, _backdrop.ActualWidth, _backdrop.ActualHeight);
    }

    private void UpdateClip()
    {
        if (_clipHost is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var radius = CornerRadius.TopLeft;
        _clipHost.Clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), radius, radius);
    }

    public static double BleedSize => Bleed;
}
