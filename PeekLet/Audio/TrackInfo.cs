using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using PeekLet.Controls;

namespace PeekLet.Audio;

// What a file says about itself: the tags, the technical details, and its cover (already decoded to the size it is shown
// at, so the full-size picture is never kept). All of it is read off the UI thread.
internal sealed record TrackInfo(
    string Path,
    string Title,
    string Artist,
    string Album,
    string Format,
    TimeSpan Duration,
    BitmapSource? Cover,
    BitmapSource? Ambient,
    ArtworkPalette? Palette)
{
    public static TrackInfo Basic(string path) => new(path, System.IO.Path.GetFileNameWithoutExtension(path), "", "",
        System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant(), TimeSpan.Zero, null, null, null);
}

internal static class TrackInfoLoader
{
    // 148 DIPs on screen; 400 pixels covers a 250 % display.
    private const int CoverPixels = 400;
    private const int AmbientPixels = 72;
    private static readonly string[] FolderCoverNames = ["cover", "folder", "front", "albumart", "album", "artwork"];
    private static readonly string[] FolderCoverTypes = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    public static TrackInfo Load(string path, CancellationToken cancellation)
        => Load(new SharedFileAbstraction(path), path, cancellation);

    // Runs the whole path once on a made-up file (an MP3 with a title and a cover), so TagLib, the image decoders and the
    // palette are compiled before the first real preview needs them. Nothing is read from or written to disk.
    public static void WarmUp()
    {
        try
        {
            var pixels = new byte[2 * 2 * 4];
            var source = BitmapSource.Create(2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 8);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var png = new MemoryStream();
            encoder.Save(png);

            using var body = new MemoryStream();
            void Frame(string id, byte[] data)
            {
                body.Write(System.Text.Encoding.ASCII.GetBytes(id));
                body.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, 0, 0]);
                body.Write(data);
            }
            Frame("TIT2", [0, .. System.Text.Encoding.ASCII.GetBytes("Warm-up")]);
            Frame("APIC", [0, .. System.Text.Encoding.ASCII.GetBytes("image/png"), 0, 3, 0, .. png.ToArray()]);

            using var file = new MemoryStream();
            var size = (int)body.Length;
            file.Write([(byte)'I', (byte)'D', (byte)'3', 3, 0, 0, (byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F)]);
            file.Write(body.ToArray());
            for (var frame = 0; frame < 4; frame++)
            {
                file.Write([0xFF, 0xFB, 0x90, 0x00]); // MPEG-1 Layer III, 128 kbps, 44.1 kHz
                file.Write(new byte[413]);
            }
            Load(new MemoryFileAbstraction(file.ToArray()), "warm-up.mp3", CancellationToken.None);
        }
        catch (Exception exception) { Debug.WriteLine($"Tag warm-up skipped: {exception.Message}"); }
    }

    private static TrackInfo Load(TagLib.File.IFileAbstraction abstraction, string path, CancellationToken cancellation)
    {
        var fallback = TrackInfo.Basic(path);
        try
        {
            string title = fallback.Title, artist = "", album = "";
            var duration = TimeSpan.Zero;
            byte[]? picture = null;
            var format = fallback.Format;

            using (var file = TagLib.File.Create(abstraction))
            {
                cancellation.ThrowIfCancellationRequested();
                var tag = file.Tag;
                if (!string.IsNullOrWhiteSpace(tag.Title)) title = tag.Title.Trim();
                artist = (tag.FirstPerformer ?? tag.FirstAlbumArtist ?? "").Trim();
                album = (tag.Album ?? "").Trim();
                duration = file.Properties.Duration;
                format = DescribeFormat(path, file.Properties);
                if (tag.Pictures is { Length: > 0 } pictures)
                {
                    var front = pictures.FirstOrDefault(p => p.Type == TagLib.PictureType.FrontCover) ?? pictures[0];
                    picture = front.Data?.Data;
                }
            }

            picture ??= FindFolderCover(path);
            cancellation.ThrowIfCancellationRequested();

            BitmapSource? cover = null, ambient = null;
            ArtworkPalette? palette = null;
            if (picture is { Length: > 0 })
            {
                cover = Decode(picture, CoverPixels);
                if (cover is not null)
                {
                    ambient = Decode(picture, AmbientPixels);
                    palette = ArtworkPalette.From(ambient ?? cover);
                }
            }
            return new TrackInfo(path, title, artist, album, format, duration, cover, ambient, palette);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Debug.WriteLine($"Tags unreadable for {path}: {exception.Message}");
            return fallback;
        }
    }

    // "FLAC · 44.1 kHz · 24-bit" for lossless files, "MP3 · 320 kbps" for the rest.
    private static string DescribeFormat(string path, TagLib.Properties properties)
    {
        var extension = System.IO.Path.GetExtension(path);
        var name = extension.TrimStart('.').ToUpperInvariant();
        if (name == "M4A" && properties.Codecs.FirstOrDefault()?.Description?.Contains("ALAC", StringComparison.OrdinalIgnoreCase) == true)
            name = "ALAC";
        var parts = new List<string> { name };
        if (AudioFormats.IsLossless(extension))
        {
            if (properties.AudioSampleRate > 0)
                parts.Add((properties.AudioSampleRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kHz");
            if (properties.BitsPerSample > 0) parts.Add(properties.BitsPerSample + "-bit");
        }
        else if (properties.AudioBitrate > 0)
        {
            parts.Add(properties.AudioBitrate + " kbps");
        }
        return string.Join(" · ", parts);
    }

    private static byte[]? FindFolderCover(string path)
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(path);
            if (folder is null) return null;
            foreach (var name in FolderCoverNames)
                foreach (var type in FolderCoverTypes)
                {
                    var candidate = System.IO.Path.Combine(folder, name + type);
                    if (File.Exists(candidate) && new FileInfo(candidate).Length < 12_000_000) return File.ReadAllBytes(candidate);
                }
        }
        catch (Exception exception) { Debug.WriteLine($"Folder cover unreadable: {exception.Message}"); }
        return null;
    }

    private static BitmapSource? Decode(byte[] data, int pixels)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // decode now, so the stream can go
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = pixels;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Cover not decodable: {exception.Message}");
            return null;
        }
    }

    private sealed class MemoryFileAbstraction(byte[] data) : TagLib.File.IFileAbstraction
    {
        public string Name => "warm-up.mp3";
        public Stream ReadStream => new MemoryStream(data, writable: false);
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) => stream.Dispose();
    }

    // TagLib opens files for reading only; this lets Explorer rename or delete them while they are being read.
    private sealed class SharedFileAbstraction(string path) : TagLib.File.IFileAbstraction
    {
        public string Name => path;
        public Stream ReadStream => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) => stream.Dispose();
    }
}
