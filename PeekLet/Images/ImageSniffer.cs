using System.Buffers.Binary;
using System.IO;

namespace PeekLet.Images;

// Looks at the first bytes of a file for what the extension cannot tell: is this PNG or WebP animated?
internal static class ImageSniffer
{
    public static bool IsAnimatedPng(Stream stream)
    {
        Span<byte> signature = stackalloc byte[8];
        stream.Position = 0;
        if (stream.Read(signature) < 8 || signature[1] != 'P' || signature[2] != 'N' || signature[3] != 'G') return false;
        Span<byte> header = stackalloc byte[8];
        // Chunks: length, type, data, CRC. acTL (animation control) must come before the first IDAT.
        for (var i = 0; i < 64; i++)
        {
            if (stream.Read(header) < 8) return false;
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.ASCII.GetString(header[4..]);
            if (type == "acTL") return true;
            if (type is "IDAT" or "IEND") return false;
            stream.Seek(length + 4L, SeekOrigin.Current);
        }
        return false;
    }

    public static bool IsAnimatedWebP(Stream stream)
    {
        Span<byte> head = stackalloc byte[32];
        stream.Position = 0;
        if (stream.Read(head) < 21) return false;
        if (!head[..4].SequenceEqual("RIFF"u8) || !head[8..12].SequenceEqual("WEBP"u8) || !head[12..16].SequenceEqual("VP8X"u8)) return false;
        return (head[20] & 0x02) != 0; // the animation flag of the extended header
    }
}
