using System.IO;

namespace PeekLet.Audio;

// The formats PeekLet previews. Whether the machine can really decode one is a separate question (DecoderCatalog).
internal static class AudioFormats
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".ogg", ".oga", ".m4a", ".aac", ".wma"
    };

    public static IReadOnlyCollection<string> Extensions => Supported;

    public static bool IsSupported(string? path)
        => !string.IsNullOrEmpty(path) && Supported.Contains(Path.GetExtension(path));

    public static bool IsLossless(string extension)
        => extension.Equals(".flac", StringComparison.OrdinalIgnoreCase) || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase);

    // "Audio files" filter for the open dialog.
    public static string DialogFilter
        => "Audio files|" + string.Join(';', Supported.Select(e => "*" + e)) + "|All files|*.*";
}
