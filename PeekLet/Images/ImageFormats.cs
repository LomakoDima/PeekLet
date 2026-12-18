using System.IO;

namespace PeekLet.Images;

// Which route decodes a file. Windows' own codecs (WIC) come first wherever they exist: they are native, fast, scale
// JPEGs while decoding and use the machine's colour management. Magick.NET is the fallback for what Windows may not
// have (WebP, AVIF and HEIC need Store extensions) or never has (JPEG XL, camera RAW).
internal enum DecodeRoute { Wic, WicThenMagick, Magick, Svg, Raw }

internal static class ImageFormats
{
    private static readonly Dictionary<string, DecodeRoute> Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = DecodeRoute.Wic, [".jpeg"] = DecodeRoute.Wic, [".jpe"] = DecodeRoute.Wic, [".jfif"] = DecodeRoute.Wic,
        [".png"] = DecodeRoute.Wic, [".apng"] = DecodeRoute.Wic,
        [".bmp"] = DecodeRoute.Wic, [".dib"] = DecodeRoute.Wic,
        [".gif"] = DecodeRoute.Wic,
        [".tif"] = DecodeRoute.Wic, [".tiff"] = DecodeRoute.Wic,
        [".ico"] = DecodeRoute.Wic,
        [".webp"] = DecodeRoute.WicThenMagick,
        [".avif"] = DecodeRoute.WicThenMagick, [".heic"] = DecodeRoute.WicThenMagick, [".heif"] = DecodeRoute.WicThenMagick,
        [".jxl"] = DecodeRoute.Magick,
        [".svg"] = DecodeRoute.Svg,
        [".dng"] = DecodeRoute.Raw, [".cr2"] = DecodeRoute.Raw, [".cr3"] = DecodeRoute.Raw,
        [".nef"] = DecodeRoute.Raw, [".arw"] = DecodeRoute.Raw
    };

    public static IReadOnlyCollection<string> Extensions => Routes.Keys;

    public static bool IsSupported(string? path)
        => !string.IsNullOrEmpty(path) && Routes.ContainsKey(Path.GetExtension(path));

    public static DecodeRoute RouteOf(string path)
        => Routes.TryGetValue(Path.GetExtension(path), out var route) ? route : DecodeRoute.Wic;

    // The name shown in the info panel.
    public static string NameOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "JPEG",
        ".png" => "PNG",
        ".apng" => "APNG",
        ".bmp" or ".dib" => "BMP",
        ".gif" => "GIF",
        ".tif" or ".tiff" => "TIFF",
        ".ico" => "ICO",
        ".webp" => "WebP",
        ".avif" => "AVIF",
        ".heic" or ".heif" => "HEIC",
        ".jxl" => "JPEG XL",
        ".svg" => "SVG",
        ".dng" => "DNG (RAW)",
        ".cr2" => "CR2 (RAW)",
        ".cr3" => "CR3 (RAW)",
        ".nef" => "NEF (RAW)",
        ".arw" => "ARW (RAW)",
        var other => other.TrimStart('.').ToUpperInvariant()
    };
}
