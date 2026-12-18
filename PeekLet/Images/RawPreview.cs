using System.Buffers.Binary;
using System.IO;

namespace PeekLet.Images;

// Camera RAW files carry a JPEG made by the camera (often full size). Showing that is what every quick-look tool does:
// it appears in a few milliseconds, while developing the sensor data takes seconds. The JPEG is found by scanning for
// JPEG streams and keeping the biggest valid one, which works for TIFF-based RAW (DNG, CR2, NEF, ARW) and for the ISO
// container of CR3 alike, without parsing each maker's private layout.
internal static class RawPreview
{
    private const int MaxCandidates = 96;
    private const long MaxJpegBytes = 64L << 20;

    public sealed record Found(byte[] Jpeg, int Width, int Height, int Orientation);

    public static Found? TryExtract(string path, CancellationToken token)
    {
        using var stream = WicDecoder.OpenShared(path);
        var offsets = FindStarts(stream, token);
        (long Offset, long End, int Width, int Height) best = default;
        long skipUntil = 0;
        foreach (var offset in offsets)
        {
            token.ThrowIfCancellationRequested();
            if (offset < skipUntil) continue; // a thumbnail inside the JPEG just measured
            if (!TryMeasure(stream, offset, out var end, out var width, out var height)) continue;
            skipUntil = end;
            if ((long)width * height > (long)best.Width * best.Height) best = (offset, end, width, height);
        }
        if (best.Width == 0 || best.End - best.Offset > MaxJpegBytes) return null;

        var jpeg = new byte[best.End - best.Offset];
        stream.Position = best.Offset;
        stream.ReadExactly(jpeg);
        stream.Position = 0;
        return new Found(jpeg, best.Width, best.Height, TiffOrientation(stream));
    }

    // Offsets of FF D8 FF followed by a marker that can open a JPEG.
    private static List<long> FindStarts(FileStream stream, CancellationToken token)
    {
        var result = new List<long>();
        var buffer = new byte[1 << 20];
        long position = 0;
        stream.Position = 0;
        while (result.Count < MaxCandidates)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            var span = buffer.AsSpan(0, read);
            var from = 0;
            while (from < read - 3)
            {
                var found = span[from..].IndexOf((byte)0xFF);
                if (found < 0) break;
                var i = from + found;
                if (i + 3 >= read) break;
                if (span[i + 1] == 0xD8 && span[i + 2] == 0xFF && IsOpeningMarker(span[i + 3])) result.Add(position + i);
                from = i + 1;
            }
            if (read < buffer.Length) break;
            position += read - 3; // overlap, so a signature across two reads is not missed
            stream.Position = position;
        }
        return result;
    }

    private static bool IsOpeningMarker(byte marker)
        => marker is >= 0xE0 and <= 0xEF or 0xDB or 0xC4 or 0xFE or 0xC0 or 0xC1 or 0xC2 or 0xDD;

    // Walks the JPEG's segments to find its size and where it ends. Lossless JPEG (SOF3, used for the sensor data inside
    // DNG) and anything malformed is rejected: Windows cannot show it.
    private static bool TryMeasure(Stream stream, long offset, out long end, out int width, out int height)
    {
        end = 0; width = height = 0;
        var reader = new JpegReader(stream, offset + 2);
        var sawFrame = false;
        while (true)
        {
            var marker = reader.NextMarker();
            if (marker < 0) return false;
            if (marker == 0xD9) { end = reader.Position; return sawFrame && width >= 16 && height >= 16; }
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) continue;
            var length = reader.ReadUInt16();
            if (length < 2) return false;
            if (marker is 0xC0 or 0xC1 or 0xC2 && !sawFrame)
            {
                var header = reader.ReadBytes(5);
                if (header is null) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(3, 2));
                sawFrame = true;
                if (!reader.Skip(length - 2 - 5)) return false;
            }
            else if (marker is >= 0xC3 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                return false; // lossless, arithmetic or hierarchical: not for Windows' decoder
            }
            else if (!reader.Skip(length - 2))
            {
                return false;
            }
            if (marker == 0xDA && !reader.SkipEntropy()) return false;
        }
    }

    // EXIF orientation of a TIFF-based RAW file (IFD0), or 1.
    private static int TiffOrientation(Stream stream)
    {
        try
        {
            var head = new byte[8];
            stream.Position = 0;
            if (stream.Read(head, 0, 8) < 8) return 1;
            var little = head[0] == 'I' && head[1] == 'I';
            if (!little && !(head[0] == 'M' && head[1] == 'M')) return 1;
            ushort U16(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
            uint U32(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt32BigEndian(b);
            if (U16(head.AsSpan(2)) != 42) return 1;
            stream.Position = U32(head.AsSpan(4));
            var countBytes = new byte[2];
            if (stream.Read(countBytes, 0, 2) < 2) return 1;
            var count = Math.Min((int)U16(countBytes), 256);
            var entries = new byte[count * 12];
            var read = stream.Read(entries, 0, entries.Length);
            for (var i = 0; i + 12 <= read; i += 12)
                if (U16(entries.AsSpan(i)) == 0x0112)
                {
                    var value = U16(entries.AsSpan(i + 8));
                    return value is >= 1 and <= 8 ? value : 1;
                }
        }
        catch (IOException) { }
        return 1;
    }

    private sealed class JpegReader(Stream stream, long start)
    {
        private readonly byte[] _buffer = new byte[1 << 16];
        private int _count, _index;
        private long _bufferStart = start;

        public long Position => _bufferStart + _index;

        private bool Fill()
        {
            _bufferStart += _count;
            stream.Position = _bufferStart;
            _count = stream.Read(_buffer, 0, _buffer.Length);
            _index = 0;
            return _count > 0;
        }

        private int ReadByte()
        {
            if (_index >= _count && !Fill()) return -1;
            return _buffer[_index++];
        }

        public int NextMarker()
        {
            int b;
            do { b = ReadByte(); } while (b >= 0 && b != 0xFF);
            if (b < 0) return -1;
            int marker;
            do { marker = ReadByte(); } while (marker == 0xFF);
            return marker;
        }

        public int ReadUInt16()
        {
            var high = ReadByte();
            var low = ReadByte();
            return high < 0 || low < 0 ? -1 : high << 8 | low;
        }

        public byte[]? ReadBytes(int length)
        {
            var result = new byte[length];
            for (var i = 0; i < length; i++)
            {
                var b = ReadByte();
                if (b < 0) return null;
                result[i] = (byte)b;
            }
            return result;
        }

        public bool Skip(int length)
        {
            while (length > 0)
            {
                if (_index >= _count && !Fill()) return false;
                var step = Math.Min(length, _count - _index);
                _index += step;
                length -= step;
            }
            return true;
        }

        // After a scan header: entropy-coded data runs until the next marker (FF followed by anything but 00 or a restart).
        public bool SkipEntropy()
        {
            while (true)
            {
                if (_index >= _count && !Fill()) return false;
                var span = _buffer.AsSpan(_index, _count - _index);
                var found = span.IndexOf((byte)0xFF);
                if (found < 0) { _index = _count; continue; }
                _index += found;
                // Look at the byte after FF without consuming the FF.
                if (_index + 1 >= _count)
                {
                    var keep = _bufferStart + _index;
                    _bufferStart = keep;
                    stream.Position = keep;
                    _count = stream.Read(_buffer, 0, _buffer.Length);
                    _index = 0;
                    if (_count < 2) return false;
                }
                var next = _buffer[_index + 1];
                if (next == 0x00 || next is >= 0xD0 and <= 0xD7) { _index += 2; continue; }
                return true; // positioned at the FF of the next marker
            }
        }
    }
}
