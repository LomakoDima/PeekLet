using System.IO;
using System.Runtime.InteropServices;

namespace PeekLet.Services;

// The files of the same kind that sit next to the one being previewed, in the order Explorer lists by name (digits compared as
// numbers: "track 2" before "track 10").
internal sealed class Playlist
{
    public static readonly Playlist Empty = new([], -1);

    private Playlist(IReadOnlyList<string> files, int index)
    {
        Files = files;
        Index = index;
    }

    public IReadOnlyList<string> Files { get; }
    public int Index { get; }
    public bool CanPrevious => Index > 0;
    public bool CanNext => Index >= 0 && Index < Files.Count - 1;

    public Playlist WithIndex(int index) => new(Files, index);

    public static Playlist ForFile(string path, Func<string, bool> isSupported)
    {
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (folder is null) return new Playlist([path], 0);
            var files = Directory.EnumerateFiles(folder).Where(isSupported).ToList();
            files.Sort(NaturalComparer.Instance);
            var index = files.FindIndex(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                files.Add(path);
                files.Sort(NaturalComparer.Instance);
                index = files.IndexOf(path);
            }
            return new Playlist(files, index);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new Playlist([path], 0);
        }
    }

    internal sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();
        public int Compare(string? x, string? y) => StrCmpLogicalW(Path.GetFileName(x) ?? "", Path.GetFileName(y) ?? "");

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string x, string y);
    }
}
