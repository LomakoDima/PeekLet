using System.IO;
using PeekLet.Audio;
using PeekLet.Images;
using PeekLet.Video;

namespace PeekLet.Preview;

// Which extensions belong to PeekLet at all, across all modules. Cheap and static: used by the keyboard path and the
// command line before any module exists.
internal static class PreviewFormats
{
    public static bool IsSupported(string? path) => AudioFormats.IsSupported(path) || ImageFormats.IsSupported(path) || VideoFormats.IsSupported(path);

    public static string DialogFilter
    {
        get
        {
            var audio = string.Join(';', AudioFormats.Extensions.Select(e => "*" + e));
            var images = string.Join(';', ImageFormats.Extensions.Select(e => "*" + e));
            var videos = string.Join(';', VideoFormats.Extensions.Select(e => "*" + e));
            return $"Audio, images and video|{audio};{images};{videos}|Audio files|{audio}|Images|{images}|Videos|{videos}|All files|*.*";
        }
    }
}
