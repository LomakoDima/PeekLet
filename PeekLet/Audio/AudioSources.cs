using System.IO;
using NAudio.Wave;
using NVorbis;

namespace PeekLet.Audio;

// A decoded stream of 32-bit float samples, interleaved. Positions are in frames (one sample for every channel).
internal interface IAudioSource : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    // May be approximate for VBR files; 0 when unknown.
    long TotalFrames { get; }
    long PositionFrames { get; set; }
    string DecoderName { get; }
    // count is in samples (frames x channels); returns the number of samples written, 0 at the end.
    int Read(float[] buffer, int offset, int count);
}

public sealed class DecoderUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

internal static class AudioSourceFactory
{
    public static IAudioSource Open(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".ogg" or ".oga")
        {
            try { return new VorbisAudioSource(path); }
            catch (Exception) { /* Opus in an .ogg: Windows may have a decoder for it */ }
        }
        if (!DecoderCatalog.IsAvailable(extension))
            throw new DecoderUnavailableException($"Windows has no {extension.TrimStart('.').ToUpperInvariant()} decoder installed");
        try { return new MediaFoundationAudioSource(path); }
        catch (Exception exception) when (exception is not DecoderUnavailableException)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("The file is gone", path);
            throw new DecoderUnavailableException($"Can't decode this {extension.TrimStart('.').ToUpperInvariant()} file", exception);
        }
    }
}

// Media Foundation does MP3, AAC/M4A, WMA, FLAC and WAV with whatever decoders Windows ships.
internal sealed class MediaFoundationAudioSource : IAudioSource
{
    private readonly MediaFoundationReader _reader;
    private readonly bool _isFloat;
    private readonly int _bytesPerSample;
    private byte[] _scratch = new byte[16384];

    public MediaFoundationAudioSource(string path)
    {
        _reader = new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
        try
        {
            var format = _reader.WaveFormat is WaveFormatExtensible extensible ? extensible.ToStandardWaveFormat() : _reader.WaveFormat;
            _isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
            _bytesPerSample = format.BitsPerSample / 8;
            if (!_isFloat && format.BitsPerSample is not (16 or 24 or 32))
                throw new NotSupportedException($"Unsupported decoded format {format}");
            SampleRate = format.SampleRate;
            Channels = format.Channels;
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public string DecoderName => "Media Foundation";
    public long TotalFrames => _reader.Length / _reader.WaveFormat.BlockAlign;

    public long PositionFrames
    {
        get => _reader.Position / _reader.WaveFormat.BlockAlign;
        set => _reader.Position = Math.Max(0, value) * _reader.WaveFormat.BlockAlign;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var bytes = count * _bytesPerSample;
        if (_scratch.Length < bytes) _scratch = new byte[bytes];
        var filled = 0;
        while (filled < bytes)
        {
            var got = _reader.Read(_scratch, filled, bytes - filled);
            if (got <= 0) break;
            filled += got;
        }
        var samples = filled / _bytesPerSample;
        if (_isFloat)
        {
            Buffer.BlockCopy(_scratch, 0, buffer, offset * sizeof(float), samples * sizeof(float));
            return samples;
        }
        switch (_bytesPerSample)
        {
            case 2:
                for (var i = 0; i < samples; i++) buffer[offset + i] = BitConverter.ToInt16(_scratch, i * 2) / 32768f;
                break;
            case 3:
                for (var i = 0; i < samples; i++)
                    buffer[offset + i] = ((_scratch[i * 3] << 8 | _scratch[i * 3 + 1] << 16 | _scratch[i * 3 + 2] << 24) >> 8) / 8388608f;
                break;
            default:
                for (var i = 0; i < samples; i++) buffer[offset + i] = BitConverter.ToInt32(_scratch, i * 4) / 2147483648f;
                break;
        }
        return samples;
    }

    public void Dispose() => _reader.Dispose();
}

// Ogg Vorbis is decoded in managed code, so it works on every Windows whether or not it ships a Vorbis codec.
internal sealed class VorbisAudioSource : IAudioSource
{
    private readonly VorbisReader _reader;

    public VorbisAudioSource(string path)
    {
        // Share mode: playing a file must not stop Explorer from renaming or deleting it.
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        try { _reader = new VorbisReader(stream, closeOnDispose: true); }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public int SampleRate => _reader.SampleRate;
    public int Channels => _reader.Channels;
    public string DecoderName => "NVorbis";
    public long TotalFrames => _reader.TotalSamples;

    public long PositionFrames
    {
        get => _reader.SamplePosition;
        set => _reader.SamplePosition = Math.Max(0, value);
    }

    public int Read(float[] buffer, int offset, int count) => _reader.ReadSamples(buffer, offset, count);

    public void Dispose() => _reader.Dispose();
}
