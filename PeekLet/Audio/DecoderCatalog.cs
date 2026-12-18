using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;

namespace PeekLet.Audio;

// Which codecs this Windows can decode, asked of Media Foundation itself (MFTEnumEx) instead of guessed. WAV and Ogg
// Vorbis never depend on Windows: WAV is plain PCM and Vorbis is decoded by NVorbis.
internal static class DecoderCatalog
{
    private static readonly Guid AudioDecoderCategory = new("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");
    private static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");

    private static Guid Subtype(int format) => new((uint)format, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

    private static readonly Lazy<IReadOnlyDictionary<string, bool>> Availability = new(Probe);

    public static bool IsAvailable(string extension)
        => Availability.Value.TryGetValue(extension.ToLowerInvariant(), out var ok) ? ok : true;

    public static string Describe()
        => string.Join(", ", Availability.Value.Select(pair => $"{pair.Key}:{(pair.Value ? "yes" : "NO")}"));

    private static IReadOnlyDictionary<string, bool> Probe()
    {
        var result = new Dictionary<string, bool>
        {
            [".wav"] = true, [".ogg"] = true, [".oga"] = true
        };
        try
        {
            MediaFoundationApi.Startup();
            var mp3 = HasDecoder(Subtype(0x0055));
            var aac = HasDecoder(Subtype(0x1610)) || HasDecoder(Subtype(0x00FF));
            var flac = HasDecoder(Subtype(0xF1AC));
            var wma = HasDecoder(Subtype(0x0161)) || HasDecoder(Subtype(0x0162)) || HasDecoder(Subtype(0x0163));
            result[".mp3"] = mp3;
            result[".aac"] = result[".m4a"] = aac;
            result[".flac"] = flac;
            result[".wma"] = wma;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Decoder probe failed: {exception.Message}");
            foreach (var extension in new[] { ".mp3", ".aac", ".m4a", ".flac", ".wma" }) result[extension] = true;
        }
        return result;
    }

    private static bool HasDecoder(Guid subtype)
    {
        var input = new RegisterTypeInfo { Major = MediaTypeAudio, Sub = subtype };
        // Synchronous, asynchronous, field-of-use and local MFTs: anything that can sit in a decode topology.
        var hr = MFTEnumEx(AudioDecoderCategory, 0x1 | 0x2 | 0x8 | 0x10, ref input, IntPtr.Zero, out var activates, out var count);
        if (hr < 0) return false;
        try { return count > 0; }
        finally
        {
            if (activates != IntPtr.Zero)
            {
                for (var i = 0; i < count; i++) Marshal.Release(Marshal.ReadIntPtr(activates, i * IntPtr.Size));
                Marshal.FreeCoTaskMem(activates);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisterTypeInfo
    {
        public Guid Major;
        public Guid Sub;
    }

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid category, uint flags, ref RegisterTypeInfo input, IntPtr output,
        out IntPtr activates, out uint count);
}
