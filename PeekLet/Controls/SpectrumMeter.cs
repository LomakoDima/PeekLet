using System.Windows;
using System.Windows.Media;

namespace PeekLet.Controls;

// The live visualisation: a few slim bars, one per slice of the spectrum, rising and falling with what is playing at this
// moment. The levels come from the player (computed from the samples that are really being played); this only draws.
public sealed class SpectrumMeter : FrameworkElement
{
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
        nameof(Brush), typeof(Brush), typeof(SpectrumMeter),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    private float[] _levels = [];

    public Brush Brush
    {
        get => (Brush)GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    // Draws the given levels (0..1 each) at the next render; the array is copied.
    public void Show(ReadOnlySpan<float> levels)
    {
        if (_levels.Length != levels.Length) _levels = new float[levels.Length];
        levels.CopyTo(_levels);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (_levels.Length == 0 || ActualWidth <= 0) return;
        var slot = ActualWidth / _levels.Length;
        var width = Math.Max(1.5, slot * 0.58);
        var minimum = Math.Min(2, ActualHeight);
        var radius = width / 2;
        for (var i = 0; i < _levels.Length; i++)
        {
            var height = minimum + _levels[i] * (ActualHeight - minimum);
            drawing.DrawRoundedRectangle(Brush, null,
                new Rect(i * slot + (slot - width) / 2, ActualHeight - height, width, height), radius, radius);
        }
    }
}
