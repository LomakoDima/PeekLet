using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

namespace PeekLet.Images;

// Vector pictures stay vectors: SharpVectors turns the SVG into a WPF drawing, and WPF re-renders it crisply at any zoom.
// A preview tool must not phone home or read other files because a picture asked it to, so references to anything outside
// the file are cut out before parsing.
internal static partial class SvgDecoder
{
    private const long MaxBytes = 32L << 20;

    [GeneratedRegex("""(?<=href\s*=\s*)(["'])\s*(?:https?|ftp|file|\\\\)[^"']*\1""", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalHref();

    [GeneratedRegex("""url\(\s*["']?\s*(?:https?|ftp|file)[^)]*\)""", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalUrl();

    [GeneratedRegex("""@import[^;]*;""", RegexOptions.IgnoreCase)]
    private static partial Regex CssImport();

    public sealed record Result(DrawingImage Image, double Width, double Height, BitmapSource PaletteSample);

    // Must run on an STA thread (WPF drawing objects are built here).
    public static Result Decode(string path, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxBytes) throw new ImageDecodeException("The SVG file is too large to preview");
        var text = File.ReadAllText(path);
        if (text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase)) throw new ImageDecodeException("This SVG uses entity declarations, which PeekLet does not open");
        text = ExternalHref().Replace(text, "\"\"");
        text = ExternalUrl().Replace(text, "none");
        text = CssImport().Replace(text, "");
        token.ThrowIfCancellationRequested();

        var settings = new WpfDrawingSettings { IncludeRuntime = false, TextAsGeometry = false, OptimizePath = true };
        DrawingGroup drawing;
        try
        {
            using var reader = new FileSvgReader(settings);
            drawing = reader.Read(new StringReader(text)) ?? throw new ImageDecodeException("The SVG could not be read");
        }
        catch (Exception exception) when (exception is not ImageDecodeException and not OperationCanceledException)
        {
            throw new ImageDecodeException("The SVG could not be read", exception);
        }

        var bounds = drawing.Bounds;
        var width = bounds.Width >= 1 ? bounds.Width : 512;
        var height = bounds.Height >= 1 ? bounds.Height : 512;
        try { drawing.Freeze(); } catch (InvalidOperationException) { Debug.WriteLine("SVG drawing could not be frozen"); }
        var image = new DrawingImage(drawing);
        try { image.Freeze(); } catch (InvalidOperationException) { }
        return new Result(image, width, height, Sample(image, width, height));
    }

    // A small raster of the drawing, for the palette (and for thumbnails when a raster is needed).
    private static BitmapSource Sample(DrawingImage image, double width, double height)
    {
        const int side = 48;
        var scale = side / Math.Max(width, height);
        int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2E)), null, new Rect(0, 0, w, h));
            context.DrawImage(image, new Rect(0, 0, w, h));
        }
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }
}
