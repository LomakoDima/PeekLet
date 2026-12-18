using System.Windows.Media;
using System.Windows.Media.Imaging;
using PeekLet.Controls;

namespace PeekLet.Images;

// Frames of an animated image (GIF, APNG, animated WebP...), already composed into complete pictures.
internal sealed record AnimationFrames(BitmapSource[] Frames, int[] DelaysMs)
{
    public int Count => Frames.Length;
}

// What the info panel shows, collected while decoding so it costs nothing extra.
internal sealed record ImageDetails(
    string Format, string Decoder, int Width, int Height, long FileBytes, DateTime Modified,
    string? ColorInfo = null, string? Camera = null, string? Taken = null, string? Exposure = null, string? Note = null);

// A picture ready to show. Source is frozen (usable on any thread). Width and Height are the picture's real size in
// pixels; Source may hold fewer pixels (IsReduced) when the original is far bigger than any screen, in which case the full
// resolution is decoded on demand.
internal sealed record DecodedImage(
    ImageSource Source, int Width, int Height, bool IsReduced, bool HasAlpha, bool IsVector,
    AnimationFrames? Animation, ArtworkPalette Palette, ImageDetails Details)
{
    // How many source pixels there are along the width, for deciding whether zooming needs the full resolution.
    public double SourceWidth => Source is BitmapSource bitmap ? bitmap.PixelWidth : Width;
}

internal sealed class ImageDecodeException(string message, Exception? inner = null) : Exception(message, inner);
