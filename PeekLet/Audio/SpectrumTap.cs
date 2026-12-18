using NAudio.Dsp;

namespace PeekLet.Audio;

// The signal behind the live visualisation: the audio thread drops a mono mix of what it plays into a ring, and the
// UI reads the most recent window, aligned to what is actually coming out of the speakers. Nothing but real samples.
internal sealed class SpectrumTap
{
    private const int RingSize = 1 << 15;
    private readonly float[] _ring = new float[RingSize];
    private readonly object _lock = new();
    private long _written; // mono frames ever written

    public void Write(float[] samples, int offset, int count, int channels)
    {
        lock (_lock)
        {
            for (var i = 0; i + channels <= count; i += channels)
            {
                var sum = 0f;
                for (var c = 0; c < channels; c++) sum += samples[offset + i + c];
                _ring[_written++ & (RingSize - 1)] = sum / channels;
            }
        }
    }

    // Copies the window of frames ending at endFrame (frames since the stream was opened or last repositioned).
    public bool Read(float[] destination, long endFrame)
    {
        lock (_lock)
        {
            var start = endFrame - destination.Length;
            if (start < 0 || endFrame > _written || _written - start > RingSize) return false;
            for (var i = 0; i < destination.Length; i++) destination[i] = _ring[(start + i) & (RingSize - 1)];
            return true;
        }
    }

    public void Reset()
    {
        lock (_lock) _written = 0;
    }
}

// Turns a window of samples into a few log-spaced bands, 0..1, with a fast attack and a slow fall.
internal sealed class SpectrumAnalyzer
{
    public const int FftExponent = 11;
    public const int FftSize = 1 << FftExponent;

    private readonly int _sampleRate;
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _frame = new float[FftSize];
    private readonly Complex[] _fft = new Complex[FftSize];
    private readonly int[] _starts, _ends;
    private readonly float[] _tilt;

    public SpectrumAnalyzer(int sampleRate, int bands)
    {
        _sampleRate = sampleRate;
        Levels = new float[bands];
        _starts = new int[bands];
        _ends = new int[bands];
        _tilt = new float[bands];
        for (var i = 0; i < FftSize; i++) _window[i] = (float)FastFourierTransform.HannWindow(i, FftSize);

        var binWidth = sampleRate / (double)FftSize;
        const double low = 50;
        var high = Math.Min(16000, sampleRate / 2.0 * 0.95);
        for (var band = 0; band < bands; band++)
        {
            var from = low * Math.Pow(high / low, band / (double)bands);
            var to = low * Math.Pow(high / low, (band + 1.0) / bands);
            _starts[band] = Math.Clamp((int)Math.Floor(from / binWidth), 1, FftSize / 2 - 1);
            _ends[band] = Math.Clamp((int)Math.Ceiling(to / binWidth), _starts[band] + 1, FftSize / 2);
            // Music falls about 3 dB per octave; lifting the highs by the same keeps the bars even-handed.
            _tilt[band] = (float)(3 * Math.Log2(Math.Sqrt(from * to) / low));
        }
    }

    public float[] Levels { get; }
    public int SampleRate => _sampleRate;
    public SpectrumTap? Tap { get; set; }

    // Feeds the analyzer the window ending at endFrame; seconds is the time since the last call (for the fall).
    public void Update(SpectrumTap tap, long endFrame, double seconds, bool silent)
    {
        var have = !silent && tap.Read(_frame, endFrame);
        var fall = (float)Math.Exp(-seconds / 0.16);
        if (!have)
        {
            for (var i = 0; i < Levels.Length; i++) Levels[i] *= fall;
            return;
        }

        for (var i = 0; i < FftSize; i++)
        {
            _fft[i].X = _frame[i] * _window[i];
            _fft[i].Y = 0;
        }
        FastFourierTransform.FFT(true, FftExponent, _fft);

        for (var band = 0; band < Levels.Length; band++)
        {
            var peak = 0f;
            for (var bin = _starts[band]; bin < _ends[band]; bin++)
            {
                var power = _fft[bin].X * _fft[bin].X + _fft[bin].Y * _fft[bin].Y;
                if (power > peak) peak = power;
            }
            // Full-scale sine through a Hann window reads about 0.25 per bin after the normalised forward FFT.
            var db = 10 * Math.Log10(peak / (0.25 * 0.25) + 1e-12) + _tilt[band];
            var target = (float)Math.Clamp((db + 62) / 62, 0, 1);
            Levels[band] = target > Levels[band] ? Levels[band] + (target - Levels[band]) * 0.65f : Math.Max(target, Levels[band] * fall);
        }
    }

    public void Clear() => Array.Clear(Levels);
}
