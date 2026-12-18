using System.Globalization;
using System.IO;
using LibVLCSharp.Shared;

namespace PeekLet.Video;

// What a video file is, as LibVLC's parser reports it. Only what the file actually states is kept: a value LibVLC leaves at
// zero (many containers carry no per-stream bitrate, for one) is left out rather than shown as "0".
internal sealed record VideoInfo
{
    public required string Path { get; init; }
    public required string Container { get; init; }
    public long FileBytes { get; init; }
    public TimeSpan Duration { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double DisplayAspect { get; init; }
    public double FrameRate { get; init; }
    public string? VideoCodec { get; init; }
    public long OverallBitrate { get; init; }
    public long VideoBitrate { get; init; }
    public string? AudioCodec { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public IReadOnlyList<string> AudioTracks { get; init; } = [];
    public IReadOnlyList<string> SubtitleTracks { get; init; } = [];
    public bool HasVideo => Width > 0 && Height > 0;
    // Streams the parser found; a video stream's size may still be unknown before decoding (some MPEG-TS files).
    public bool HasVideoStream { get; init; }
    public bool HasAudioStream { get; init; }

    // Display size: the frame with its pixel aspect applied (anamorphic DVDs, some broadcast captures).
    public (double Width, double Height) DisplaySize
        => DisplayAspect > 0 ? (Height * DisplayAspect, Height) : (Width, Height);

    public static VideoInfo From(string path, Media media)
    {
        var tracks = media.Tracks;
        var video = tracks.FirstOrDefault(t => t.TrackType == TrackType.Video);
        var audio = tracks.FirstOrDefault(t => t.TrackType == TrackType.Audio);
        long bytes = 0;
        try { bytes = new FileInfo(path).Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var duration = media.Duration > 0 ? TimeSpan.FromMilliseconds(media.Duration) : TimeSpan.Zero;

        int width = 0, height = 0;
        double aspect = 0, fps = 0;
        if (video.TrackType == TrackType.Video)
        {
            var v = video.Data.Video;
            width = (int)v.Width;
            height = (int)v.Height;
            if (width > 0 && height > 0)
            {
                var sar = v.SarNum > 0 && v.SarDen > 0 ? v.SarNum / (double)v.SarDen : 1;
                aspect = width * sar / height;
            }
            if (v.FrameRateNum > 0 && v.FrameRateDen > 0) fps = v.FrameRateNum / (double)v.FrameRateDen;
        }

        return new VideoInfo
        {
            Path = path,
            Container = VideoFormats.ContainerName(path),
            FileBytes = bytes,
            Duration = duration,
            HasVideoStream = video.TrackType == TrackType.Video,
            HasAudioStream = audio.TrackType == TrackType.Audio,
            Width = width,
            Height = height,
            DisplayAspect = aspect,
            FrameRate = fps is > 0 and < 1000 ? fps : 0,
            VideoCodec = video.TrackType == TrackType.Video ? Codec(media, TrackType.Video, video) : null,
            VideoBitrate = video.TrackType == TrackType.Video ? video.Bitrate : 0,
            OverallBitrate = bytes > 0 && duration.TotalSeconds > 1 ? (long)(bytes * 8 / duration.TotalSeconds) : 0,
            AudioCodec = audio.TrackType == TrackType.Audio ? Codec(media, TrackType.Audio, audio) : null,
            SampleRate = audio.TrackType == TrackType.Audio ? (int)audio.Data.Audio.Rate : 0,
            Channels = audio.TrackType == TrackType.Audio ? (int)audio.Data.Audio.Channels : 0,
            AudioTracks = tracks.Where(t => t.TrackType == TrackType.Audio).Select(t => Describe(media, TrackType.Audio, t)).ToList(),
            SubtitleTracks = tracks.Where(t => t.TrackType == TrackType.Text).Select(t => Describe(media, TrackType.Text, t)).ToList()
        };
    }

    private static string? Codec(Media media, TrackType type, MediaTrack track)
    {
        string? text = null;
        try { text = media.CodecDescription(type, track.Codec); } catch (Exception) { }
        var fourcc = FourCC(track.OriginalFourcc != 0 ? track.OriginalFourcc : track.Codec);
        if (string.IsNullOrWhiteSpace(text)) return fourcc;
        // "H264 - MPEG-4 AVC (part 10)": keep LibVLC's readable name; the profile (High, Main 10...) goes after it.
        return text.Trim();
    }

    private static string Describe(Media media, TrackType type, MediaTrack track)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(track.Description)) parts.Add(track.Description.Trim());
        if (!string.IsNullOrWhiteSpace(track.Language)) parts.Add(Language(track.Language));
        if (Codec(media, type, track) is { } codec) parts.Add(ShortCodec(codec));
        return parts.Count == 0 ? $"Track {track.Id}" : string.Join(" · ", parts.Distinct());
    }

    private static string ShortCodec(string codec)
    {
        var dash = codec.IndexOf(" - ", StringComparison.Ordinal);
        return dash > 0 ? codec[..dash] : codec;
    }

    public static string Language(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
                .FirstOrDefault(c => c.ThreeLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase)
                                     || c.TwoLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (culture is not null && culture.Name.Length > 0) return culture.EnglishName;
        }
        catch (CultureNotFoundException) { }
        return code;
    }

    private static string? FourCC(uint value)
    {
        if (value == 0) return null;
        var chars = new[] { (char)(value & 0xFF), (char)((value >> 8) & 0xFF), (char)((value >> 16) & 0xFF), (char)((value >> 24) & 0xFF) };
        var text = new string(chars).Trim('\0', ' ');
        return text.All(c => c is >= ' ' and < (char)127) && text.Length > 0 ? text.ToUpperInvariant() : null;
    }
}
