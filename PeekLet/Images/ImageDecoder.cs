using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PeekLet.Controls;

namespace PeekLet.Images;

// Chooses the decoder for a file and turns whatever it produces into a DecodedImage. Everything here runs off the UI
// thread, is cancellable between steps, and returns frozen objects.
internal static class ImageDecoder
{
    // The most pixels ever held for one still picture: 64 megapixels is 256 MB as 32-bit pixels. A bigger original is
    // shown reduced to this at full zoom (its true size is still reported).
    public const long FullPixelBudget = 64_000_000;

    // Decodes a made-up picture through the real path (codecs, orientation, palette), so the first real preview finds
    // everything compiled and loaded.
    public static void WarmUp()
    {
        try
        {
            var pixels = new byte[64 * 48 * 4];
            for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = (byte)(i / 8); pixels[i + 1] = 120; pixels[i + 2] = 200; pixels[i + 3] = 255; }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4)));
            using var memory = new MemoryStream();
            encoder.Save(memory);
            var result = WicDecoder.Decode(memory, ".png", 32, 0, collectDetails: true, CancellationToken.None);
            _ = ArtworkPalette.From(result.Image);
            _ = ImageSniffer.IsAnimatedPng(memory);
        }
        catch (Exception exception) { Debug.WriteLine($"Image warm-up skipped: {exception.Message}"); }
    }

    // The picture sized for the screen: fast, small, enough until the user zooms in past it.
    public static DecodedImage Decode(string path, int maxSide, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The file isn't there anymore", path);
        var clock = Stopwatch.StartNew();
        var image = Route(path, file, maxSide, maxPixels: 0, thumbnail: false, token);
        Diag.Log($"  decoded {Path.GetFileName(path)} via {image.Details.Decoder} in {clock.Elapsed.TotalMilliseconds:0} ms");
        return image;
    }

    // Every pixel the budget allows, for zooming in. Same size and orientation as Decode's result.
    public static BitmapSource DecodeFull(string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        var image = Route(path, file, maxSide: 0, FullPixelBudget, thumbnail: false, token);
        return image.Source as BitmapSource ?? throw new ImageDecodeException("No pixels to magnify");
    }

    // A small picture for the thumbnail strip; may be a vector drawing.
    public static ImageSource? DecodeThumbnail(string path, int side, CancellationToken token)
    {
        try { return Route(path, new FileInfo(path), side, 0, thumbnail: true, token).Source; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Debug.WriteLine($"Thumbnail failed for {path}: {exception.Message}");
            return null;
        }
    }

    private static DecodedImage Route(string path, FileInfo file, int maxSide, long maxPixels, bool thumbnail, CancellationToken token)
    {
        try
        {
            return ImageFormats.RouteOf(path) switch
            {
                DecodeRoute.Svg => DecodeSvg(path, file, token),
                DecodeRoute.Magick => DecodeMagick(path, file, maxSide, maxPixels, token, note: null),
                DecodeRoute.Raw => DecodeRaw(path, file, maxSide, maxPixels, thumbnail, token),
                DecodeRoute.WicThenMagick => TryWicThenMagick(path, file, maxSide, maxPixels, thumbnail, token),
                _ => DecodeWic(path, file, maxSide, maxPixels, thumbnail, token)
            };
        }
        catch (ImageDecodeException) { throw; }
        catch (Exception exception) when (exception is NotSupportedException or FileFormatException or COMException or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            throw new ImageDecodeException(exception is OutOfMemoryException ? "This picture is too big to open" : "Can't read this picture", exception);
        }
    }

    // ---- Windows' decoders --------------------------------------------------------------------------------------------

    private static DecodedImage DecodeWic(string path, FileInfo file, int maxSide, long maxPixels, bool thumbnail, CancellationToken token)
    {
        using var stream = WicDecoder.OpenShared(path);
        var extension = Path.GetExtension(path);

        // Animated PNG and WebP look like a still to Windows' codecs (the first frame): only ImageMagick can play them.
        var animated = !thumbnail && (extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || extension.Equals(".apng", StringComparison.OrdinalIgnoreCase)
            ? ImageSniffer.IsAnimatedPng(stream)
            : extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) && ImageSniffer.IsAnimatedWebP(stream));
        if (animated && TryAnimation(path, file, maxSide, token) is { } animation) return animation;

        var result = WicDecoder.Decode(stream, extension, maxSide, maxPixels, collectDetails: !thumbnail, token);
        if (result.NeedsAnimationDecoder && !thumbnail && TryAnimation(path, file, maxSide, token) is { } gif) return gif;
        return Finish(path, file, result, "Windows (WIC)", thumbnail, token);
    }

    private static DecodedImage TryWicThenMagick(string path, FileInfo file, int maxSide, long maxPixels, bool thumbnail, CancellationToken token)
    {
        try { return DecodeWic(path, file, maxSide, maxPixels, thumbnail, token); }
        catch (Exception exception) when (exception is NotSupportedException or FileFormatException or COMException or InvalidOperationException or ArgumentException or IOException)
        {
            Debug.WriteLine($"WIC cannot read {path} ({exception.Message}); trying ImageMagick");
            return DecodeMagick(path, file, maxSide, maxPixels, token, note: null);
        }
    }

    private static DecodedImage Finish(string path, FileInfo file, WicDecoder.Result result, string decoder, bool thumbnail, CancellationToken token, string? note = null)
    {
        token.ThrowIfCancellationRequested();
        var palette = thumbnail ? ArtworkPalette.Default : ArtworkPalette.From(result.Image);
        var details = new ImageDetails(ImageFormats.NameOf(path), decoder, result.Width, result.Height, file.Length, file.LastWriteTime,
            result.ColorInfo, result.Camera, result.Taken, result.Exposure, note);
        return new DecodedImage(result.Image, result.Width, result.Height, result.IsReduced, result.HasAlpha, false, null, palette, details);
    }

    // ---- ImageMagick --------------------------------------------------------------------------------------------------

    private static DecodedImage DecodeMagick(string path, FileInfo file, int maxSide, long maxPixels, CancellationToken token, string? note)
    {
        try
        {
            var result = MagickDecoder.Decode(path, maxSide, maxPixels, token);
            var palette = maxSide is > 0 and < 200 ? ArtworkPalette.Default : ArtworkPalette.From(result.Image);
            var details = new ImageDetails(ImageFormats.NameOf(path), "ImageMagick", result.Width, result.Height, file.Length, file.LastWriteTime,
                result.ColorInfo, Note: note);
            return new DecodedImage(result.Image, result.Width, result.Height, result.IsReduced, result.HasAlpha, false, null, palette, details);
        }
        catch (Exception exception) when (exception is ImageMagick.MagickException)
        {
            throw new ImageDecodeException("Can't read this picture", exception);
        }
    }

    private static DecodedImage? TryAnimation(string path, FileInfo file, int maxSide, CancellationToken token)
    {
        try
        {
            if (MagickDecoder.DecodeAnimation(path, maxSide, token) is not { } animation) return null;
            var first = animation.Frames.Frames[0];
            var details = new ImageDetails(ImageFormats.NameOf(path), "ImageMagick", animation.Width, animation.Height, file.Length, file.LastWriteTime,
                Note: animation.Frames.Count + " frames");
            return new DecodedImage(first, animation.Width, animation.Height, false, animation.HasAlpha, false, animation.Frames, ArtworkPalette.From(first), details);
        }
        catch (Exception exception) when (exception is ImageMagick.MagickException or OutOfMemoryException)
        {
            Debug.WriteLine($"Animation unavailable for {path}: {exception.Message}");
            return null; // the still decoder shows the first frame
        }
    }

    // ---- SVG ----------------------------------------------------------------------------------------------------------

    private static DecodedImage DecodeSvg(string path, FileInfo file, CancellationToken token)
    {
        var result = StaRunner.Run(() => SvgDecoder.Decode(path, token));
        var details = new ImageDetails("SVG", "SharpVectors", (int)Math.Round(result.Width), (int)Math.Round(result.Height), file.Length, file.LastWriteTime, "Vector");
        return new DecodedImage(result.Image, (int)Math.Round(result.Width), (int)Math.Round(result.Height), false, true, true, null, ArtworkPalette.From(result.PaletteSample), details);
    }

    // ---- camera RAW ---------------------------------------------------------------------------------------------------

    private static DecodedImage DecodeRaw(string path, FileInfo file, int maxSide, long maxPixels, bool thumbnail, CancellationToken token)
    {
        var preview = RawPreview.TryExtract(path, token);
        if (preview is not null)
        {
            try
            {
                using var memory = new MemoryStream(preview.Jpeg, writable: false);
                var result = WicDecoder.Decode(memory, ".jpg", maxSide, maxPixels, collectDetails: !thumbnail, token);
                if (result.Image is { } image && preview.Orientation > 1 && ExifOrientationOf(preview) == 1)
                {
                    var oriented = WicDecoder.Orient(image, preview.Orientation);
                    result = result with { Image = oriented };
                    if (preview.Orientation >= 5) result = result with { Width = result.Height, Height = result.Width };
                }
                return Finish(path, file, result, "Embedded JPEG preview", thumbnail, token,
                    note: "Shown from the camera's embedded preview");
            }
            catch (Exception exception) when (exception is NotSupportedException or FileFormatException or COMException or InvalidOperationException or ArgumentException)
            {
                Debug.WriteLine($"Embedded preview of {path} unusable: {exception.Message}");
            }
        }
        // No usable preview in the file: develop the sensor data (slow, but it is all there is).
        return DecodeMagick(path, file, maxSide, maxPixels, token, note: "Developed from RAW data");
    }

    // The orientation the embedded JPEG itself declared (already applied by the decoder).
    private static int ExifOrientationOf(RawPreview.Found preview)
    {
        try
        {
            using var memory = new MemoryStream(preview.Jpeg, writable: false);
            var decoder = BitmapDecoder.Create(memory, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return ExifReader.Orientation(decoder.Frames[0].Metadata as BitmapMetadata);
        }
        catch (Exception exception) when (exception is NotSupportedException or FileFormatException or COMException or InvalidOperationException)
        {
            return 1;
        }
    }
}

// WPF drawing objects belong to a thread with a message pump apartment; a short-lived STA thread builds them.
internal static class StaRunner
{
    public static T Run<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception exception) { failure = exception; }
        }) { IsBackground = true, Name = "PeekLet vector decoder" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }
}
