using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PeekLet.Controls;

namespace PeekLet.Audio;

// The cover for a file that has none: FluentFlow's flat record-on-colour composition, in a hue taken from the file's
// name, so different songs get different (but always the same) covers, and the window's colours follow it like any other.
internal static class FallbackArtwork
{
    public static (ImageSource Image, ArtworkPalette Palette) Create(string seed)
    {
        var hue = Hash(seed) % 360;
        // Terracotta (FluentFlow's own) when there is nothing to go by.
        if (string.IsNullOrEmpty(seed)) hue = 10;

        var drawing = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, 112, 112)) };
        void Fill(Color color, string geometry) => drawing.Children.Add(new GeometryDrawing(Frozen(color), null, Geometry.Parse(geometry)));
        void Disc(Color color, double radius) => drawing.Children.Add(new GeometryDrawing(Frozen(color), null,
            new EllipseGeometry(new Point(78, 54), radius, radius)));

        Fill(Hsl(hue, 0.50, 0.55), "M0,0 H112 V112 H0 Z");
        Fill(Hsl(hue + 6, 0.62, 0.70), "M0,0 H45 L0,76 Z");
        Fill(Hsl(hue - 6, 0.48, 0.42), "M0,112 L112,36 V112 Z");
        Disc(Color.FromRgb(0x27, 0x24, 0x29), 47);
        var grooves = new GeometryGroup();
        foreach (var radius in new[] { 39.0, 32, 25 }) grooves.Children.Add(new EllipseGeometry(new Point(78, 54), radius, radius));
        drawing.Children.Add(new GeometryDrawing(null, new Pen(Frozen(Color.FromRgb(0x49, 0x40, 0x47)), 1), grooves));
        Disc(Hsl(hue + 8, 0.58, 0.72), 14);
        Disc(Color.FromRgb(0x27, 0x24, 0x29), 3);
        Fill(Hsl(hue + 10, 0.60, 0.84), "M10,92 H29 V96 H10 Z M10,100 H44 V102 H10 Z");
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) context.DrawDrawing(drawing);
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        var scale = new DrawingVisual();
        using (var context = scale.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(32 / 112.0, 32 / 112.0));
            context.DrawDrawing(drawing);
        }
        bitmap.Render(scale);
        bitmap.Freeze();
        return (image, ArtworkPalette.From(bitmap));
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static int Hash(string text)
    {
        var hash = 2166136261u;
        foreach (var character in text.ToLowerInvariant()) hash = (hash ^ character) * 16777619u;
        return (int)(hash % 100000);
    }

    private static Color Hsl(double hue, double saturation, double lightness)
    {
        hue = (hue % 360 + 360) % 360;
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = lightness - chroma / 2;
        var (r, g, b) = (int)(hue / 60) switch
        {
            0 => (chroma, x, 0.0),
            1 => (x, chroma, 0.0),
            2 => (0.0, chroma, x),
            3 => (0.0, x, chroma),
            4 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x)
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}
