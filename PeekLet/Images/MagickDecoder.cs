using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace PeekLet.Images;

// The fallback decoder: ImageMagick, for formats Windows may not decode (WebP, AVIF, HEIC without the Store extensions),
// never does (JPEG XL, camera RAW) or draws badly (animations with partial frames). It is a 24 MB native library, so it is
// only touched when a file needs it, and everything that uses it lives in this class.
internal static class MagickDecoder
{
    // Animated pictures keep every frame decoded; this bounds what they may cost.
    private const long AnimationBudgetBytes = 192L << 20;
    private static bool _initialized;

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        // OpenCL start-up can take seconds on some drivers and buys nothing for a single preview.
        OpenCL.IsEnabled = false;
        _initialized = true;
    }

    public sealed record Result(
        BitmapSource Image, int Width, int Height, bool IsReduced, bool HasAlpha, string? ColorInfo, string Format);

    public static Result Decode(string path, int maxSide, long maxPixels, CancellationToken token)
    {
        EnsureInitialized();
        using var image = new MagickImage(path);
        token.ThrowIfCancellationRequested();
        return Convert(image, maxSide, maxPixels, token);
    }

    // For RAW files decoded from memory (no usable embedded preview) the same conversion applies.
    private static Result Convert(MagickImage image, int maxSide, long maxPixels, CancellationToken token)
    {
        image.AutoOrient();
        int width = (int)image.Width, height = (int)image.Height;
        var hasAlpha = image.HasAlpha;
        var colorInfo = Describe(image);
        ToSrgb(image);

        double scale = 1;
        if (maxSide > 0 && Math.Max(width, height) > maxSide) scale = (double)maxSide / Math.Max(width, height);
        if (maxPixels > 0 && (double)width * height * scale * scale > maxPixels) scale = Math.Sqrt((double)maxPixels / ((double)width * height));
        var reduced = scale < 0.999;
        if (reduced) image.Resize((uint)Math.Max(1, Math.Round(width * scale)), (uint)Math.Max(1, Math.Round(height * scale)));
        token.ThrowIfCancellationRequested();
        return new Result(ToBitmap(image), width, height, reduced, hasAlpha, colorInfo, image.Format.ToString());
    }

    // Pings the file: size and format without decoding the pixels.
    public static (int Width, int Height, string Format)? Ping(string path)
    {
        try
        {
            EnsureInitialized();
            var info = new MagickImageInfo(path);
            return ((int)info.Width, (int)info.Height, info.Format.ToString());
        }
        catch (MagickException) { return null; }
    }

    // Every frame of an animated picture, composed into whole pictures and shrunk to fit the memory budget.
    public static (AnimationFrames Frames, int Width, int Height, bool HasAlpha)? DecodeAnimation(string path, int maxSide, CancellationToken token)
    {
        EnsureInitialized();
        using var collection = new MagickImageCollection(path);
        if (collection.Count < 2) return null;
        collection.Coalesce();
        token.ThrowIfCancellationRequested();

        int width = (int)collection[0].Width, height = (int)collection[0].Height;
        var scale = maxSide > 0 && Math.Max(width, height) > maxSide ? (double)maxSide / Math.Max(width, height) : 1.0;
        var count = collection.Count;

        // Too many frames for the budget: shrink them (down to a quarter), then drop the tail.
        double frameBytes = (double)width * height * 4 * scale * scale;
        if (frameBytes * count > AnimationBudgetBytes) scale *= Math.Max(0.25, Math.Sqrt(AnimationBudgetBytes / (frameBytes * count)));
        frameBytes = (double)width * height * 4 * scale * scale;
        count = (int)Math.Max(2, Math.Min(count, AnimationBudgetBytes / Math.Max(1, frameBytes)));

        var frames = new BitmapSource[count];
        var delays = new int[count];
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = (MagickImage)collection[i];
            var ticks = frame.AnimationDelay;
            var perSecond = Math.Max(1, frame.AnimationTicksPerSecond);
            // Delays of 0 or 1/100 s mean "as fast as possible" in the file, and every viewer shows them at 10 fps.
            delays[i] = ticks <= 1 ? 100 : (int)Math.Max(20, ticks * 1000L / perSecond);
            if (scale < 0.999) frame.Resize((uint)Math.Max(1, Math.Round(width * scale)), (uint)Math.Max(1, Math.Round(height * scale)));
            frames[i] = ToBitmap(frame);
        }
        var hasAlpha = collection[0].HasAlpha;
        return (new AnimationFrames(frames, delays), width, height, hasAlpha);
    }

    private static string? Describe(MagickImage image)
    {
        var depth = image.Depth + "-bit";
        return image.GetColorProfile() is null ? depth : depth + " · embedded profile";
    }

    private static void ToSrgb(MagickImage image)
    {
        try
        {
            if (image.GetColorProfile() is { } profile && !(profile.Description ?? "").Contains("sRGB", StringComparison.OrdinalIgnoreCase))
                image.TransformColorSpace(profile, ColorProfiles.SRGB);
            else if (image.ColorSpace == ColorSpace.CMYK)
                image.TransformColorSpace(ColorProfiles.SRGB);
        }
        catch (MagickException exception)
        {
            Debug.WriteLine($"Colour conversion skipped: {exception.Message}");
        }
    }

    private static BitmapSource ToBitmap(MagickImage image)
    {
        image.Depth = 8;
        var bytes = image.ToByteArray(MagickFormat.Bgra);
        var width = (int)image.Width;
        var height = (int)image.Height;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
