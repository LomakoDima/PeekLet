using System.IO;

namespace PeekLet.Video;

// The containers the video module claims. Whether a file really plays is decided by LibVLC when it opens it (codec, damage,
// a stream it can't demux), and the window says so then; the extension only routes the file here.
internal static class VideoFormats
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".mov", ".qt", ".webm", ".avi", ".wmv", ".asf",
        ".mpeg", ".mpg", ".mpe", ".m2v", ".vob", ".ts", ".mts", ".m2ts", ".flv", ".3gp", ".3g2", ".ogv", ".divx"
    };

    public static IReadOnlyCollection<string> Extensions => Known;

    public static bool IsSupported(string? path) => !string.IsNullOrEmpty(path) && Known.Contains(Path.GetExtension(path));

    // External subtitle files the player can load next to a video.
    public static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".vtt", ".sub", ".smi"];

    public static string ContainerName(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "MPEG-4",
        ".mkv" => "Matroska",
        ".webm" => "WebM",
        ".mov" or ".qt" => "QuickTime",
        ".avi" or ".divx" => "AVI",
        ".wmv" or ".asf" => "Windows Media (ASF)",
        ".mpeg" or ".mpg" or ".mpe" or ".m2v" or ".vob" => "MPEG program stream",
        ".ts" or ".mts" or ".m2ts" => "MPEG transport stream",
        ".flv" => "Flash Video",
        ".3gp" or ".3g2" => "3GPP",
        ".ogv" => "Ogg",
        var other => other.TrimStart('.').ToUpperInvariant()
    };
}
