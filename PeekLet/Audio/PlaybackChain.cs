using NAudio.Wave;

namespace PeekLet.Audio;

// What the audio device pulls from: decoded float samples, the live-visualisation tap, then the volume. Reads happen on
// the audio thread, seeks on the UI thread; the lock keeps the decoder from being asked for two things at once.
internal sealed class PlaybackChain : IWaveProvider
{
    private readonly IAudioSource _source;
    private readonly object _gate = new();
    private float[] _scratch = new float[4096];
    private long _frames;          // frames handed to the device since position 0 of the stream
    private float _appliedGain = 1;
    private volatile float _gain = 1;
    private volatile bool _ended;

    public PlaybackChain(IAudioSource source)
    {
        _source = source;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.SampleRate, source.Channels);
        Tap = new SpectrumTap();
        _appliedGain = 1;
    }

    public WaveFormat WaveFormat { get; }
    public SpectrumTap Tap { get; }
    public bool Ended => _ended;
    public int SampleRate => _source.SampleRate;
    public long FramesDelivered => Interlocked.Read(ref _frames);

    public bool TapEnabled { get; set; }

    // Raised on the audio thread, once, when the decoder runs dry.
    public event Action? ReachedEnd;

    public float Gain
    {
        get => _gain;
        set => _gain = value;
    }

    public void SeekFrames(long frame)
    {
        lock (_gate)
        {
            _source.PositionFrames = frame;
            Interlocked.Exchange(ref _frames, frame);
            _ended = false;
            Tap.Reset();
        }
    }

    public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public int Read(Span<byte> buffer)
    {
        var channels = WaveFormat.Channels;
        var samples = buffer.Length / sizeof(float) / channels * channels;
        if (_scratch.Length < samples) _scratch = new float[samples];

        int got;
        lock (_gate)
        {
            if (_ended) return 0;
            got = _source.Read(_scratch, 0, samples);
            if (got <= 0)
            {
                _ended = true;
                got = 0;
            }
            else
            {
                Interlocked.Add(ref _frames, got / channels);
            }
        }

        if (got == 0)
        {
            ReachedEnd?.Invoke();
            return 0;
        }

        if (TapEnabled) Tap.Write(_scratch, 0, got, channels);

        // The volume moves to a new value over this block, not in one step, so dragging it can't click.
        var target = _gain;
        var from = _appliedGain;
        if (from == target)
        {
            if (target != 1) for (var i = 0; i < got; i++) _scratch[i] *= target;
        }
        else
        {
            var frames = got / channels;
            for (var f = 0; f < frames; f++)
            {
                var g = from + (target - from) * (f + 1) / frames;
                for (var c = 0; c < channels; c++) _scratch[f * channels + c] *= g;
            }
            _appliedGain = target;
        }
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(_scratch.AsSpan(0, got)).CopyTo(buffer);
        return got * sizeof(float);
    }
}
