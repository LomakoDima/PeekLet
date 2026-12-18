using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PeekLet.Images;

// Decoding through Windows' own codecs. JPEG is scaled while decoding (WIC reads fewer DCT coefficients), so a 96-megapixel
// photo is ready for the screen in a few tens of milliseconds and a few megabytes.
internal static class WicDecoder
{
    internal sealed record Result(
        BitmapSource Image, int Width, int Height, bool IsReduced, bool HasAlpha, bool NeedsAnimationDecoder,
        string? ColorInfo, string? Camera, string? Taken, string? Exposure);

    public static FileStream OpenShared(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    // maxSide: the longest side the result needs (0: all pixels, up to maxPixels). The original size is always reported.
    public static Result Decode(Stream stream, string extension, int maxSide, long maxPixels, bool collectDetails, CancellationToken token)
    {
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        token.ThrowIfCancellationRequested();

        // An icon holds several sizes: the biggest is the one worth looking at.
        var frames = decoder.Frames;
        var index = 0;
        var isIcon = extension.Equals(".ico", StringComparison.OrdinalIgnoreCase);
        if (isIcon)
        {
            long best = -1;
            for (var i = 0; i < frames.Count; i++)
            {
                long area = (long)frames[i].PixelWidth * frames[i].PixelHeight;
                if (area > best) (best, index) = (area, i);
            }
        }
        var frame = frames[index];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        var needsAnimation = extension.Equals(".gif", StringComparison.OrdinalIgnoreCase) && frames.Count > 1;

        var metadata = frame.Metadata as BitmapMetadata;
        var orientation = ExifReader.Orientation(metadata);
        var profile = SelectProfile(frame);

        // The size to decode at: never more than the caller needs, never more than the pixel budget.
        double scale = 1;
        if (maxSide > 0 && Math.Max(width, height) > maxSide) scale = (double)maxSide / Math.Max(width, height);
        if (maxPixels > 0 && (double)width * height * scale * scale > maxPixels) scale = Math.Sqrt((double)maxPixels / ((double)width * height));
        var reduced = scale < 0.999;

        BitmapSource source;
        if (isIcon || frames.Count > 1 && !reduced)
        {
            source = Detach(frame);
        }
        else
        {
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.StreamSource = stream;
            if (reduced)
            {
                if (width >= height) image.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
                else image.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
            }
            image.EndInit();
            image.Freeze();
            source = image;
        }
        token.ThrowIfCancellationRequested();

        var hasAlpha = HasAlpha(source.Format);
        if (profile is not null) source = ConvertToSrgb(source, profile);
        if (orientation > 1)
        {
            source = Orient(source, orientation);
            if (orientation >= 5) (width, height) = (height, width);
        }

        var colorText = DescribeColor(source.Format, profile);
        // WPF composites premultiplied pixels; converting here, off the UI thread, spares the first frame that work.
        if (source.Format == PixelFormats.Bgra32 && (long)source.PixelWidth * source.PixelHeight <= 40_000_000)
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            source = Materialize(converted);
        }

        string? camera = null, taken = null, exposure = null;
        if (collectDetails)
        {
            camera = ExifReader.Camera(metadata);
            taken = ExifReader.Taken(metadata);
            exposure = ExifReader.Exposure(metadata);
        }
        return new Result(source, width, height, reduced, hasAlpha, needsAnimation, colorText, camera, taken, exposure);
    }

    public static bool HasAlpha(PixelFormat format)
        => format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 || format == PixelFormats.Rgba64 || format == PixelFormats.Prgba64
           || format == PixelFormats.Rgba128Float || format == PixelFormats.Prgba128Float || format == PixelFormats.Bgra32;

    private static string? DescribeColor(PixelFormat format, ColorContext? profile)
    {
        var bits = format.BitsPerPixel;
        var depth = format == PixelFormats.Gray8 || format == PixelFormats.Indexed8 ? "8-bit" : bits >= 96 ? "float" : bits >= 48 ? "16-bit per channel" : bits >= 24 ? "8-bit per channel" : bits + "-bit";
        return profile is null ? depth : depth + " · embedded profile";
    }

    // A copy that no longer needs the stream.
    public static BitmapSource Detach(BitmapSource source)
    {
        var converted = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Bgr32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96, converted.Format, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    // Embedded profiles other than sRGB are converted: a photo shot in Adobe RGB or Display P3 would otherwise look flat.
    private static ColorContext? SelectProfile(BitmapFrame frame)
    {
        try
        {
            var contexts = frame.ColorContexts;
            if (contexts is not { Count: > 0 }) return null;
            var context = contexts[0];
            using var profile = context.OpenProfileStream();
            var header = new byte[Math.Min(profile.Length, 1024)];
            var read = profile.Read(header, 0, header.Length);
            return ContainsAscii(header.AsSpan(0, read), "sRGB") ? null : context;
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> data, string text)
    {
        var needle = System.Text.Encoding.ASCII.GetBytes(text);
        return data.IndexOf(needle) >= 0;
    }

    private static BitmapSource ConvertToSrgb(BitmapSource source, ColorContext profile)
    {
        try
        {
            var format = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32 ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
            var converted = new ColorConvertedBitmap(source, profile, new ColorContext(PixelFormats.Bgra32), format);
            return Materialize(converted);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine($"Colour conversion skipped: {exception.Message}");
            return source;
        }
    }

    // EXIF orientation 1-8 as the rotation and mirroring to apply.
    public static BitmapSource Orient(BitmapSource source, int orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(270) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(90) } },
            8 => new RotateTransform(270),
            _ => null
        };
        if (transform is null) return source;
        return Materialize(new TransformedBitmap(source, transform));
    }

    // Computes a lazy bitmap now, on this (background) thread, so the UI thread never pays for it.
    public static BitmapSource Materialize(BitmapSource source)
    {
        var bits = source.Format.BitsPerPixel;
        var stride = (source.PixelWidth * bits + 7) / 8;
        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, source.Format, source.Palette, pixels, stride);
        copy.Freeze();
        return copy;
    }
}
