using System.Diagnostics;
using System.IO;
using NAudio.Wave;

namespace PeekLet.Audio;

public readonly record struct OpenedAudio(int SampleRate, int Channels, TimeSpan Duration, string Decoder);

// Plays one file at a time through WASAPI. Everything that touches the disk or the audio device (opening the decoder,
// creating the stream, tearing it down) runs off the UI thread; the members the UI calls just flip state and return.
// Dispose / CloseAsync release the file handle and the audio stream together, so a closed preview holds nothing.
internal sealed class AudioPlayer : IDisposable
{
    private const int LatencyMilliseconds = 80;

    private readonly SynchronizationContext _ui;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IAudioSource? _source;
    private PlaybackChain? _chain;
    private WasapiPlayer? _player;
    private double _latencySeconds = LatencyMilliseconds / 1000.0;
    private double _volume = 0.8;
    private int _generation;
    private volatile bool _wantsPlay;
    private bool _disposed;

    public AudioPlayer() => _ui = SynchronizationContext.Current ?? new SynchronizationContext();

    // UI thread: the file played to its end and the speakers have drained.
    public event Action? Ended;
    // UI thread: the device or the decoder failed while playing.
    public event Action<string>? Failed;

    public bool IsOpen => _chain is not null;
    public bool IsPlaying => _wantsPlay && _player is not null;
    public TimeSpan Duration { get; private set; }
    public int SampleRate => _chain?.SampleRate ?? 0;
    public SpectrumTap? Tap => _chain?.Tap;

    public bool TapEnabled
    {
        get => _chain?.TapEnabled ?? false;
        set { if (_chain is { } chain) chain.TapEnabled = value; _tapWanted = value; }
    }
    private bool _tapWanted;

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            if (_chain is { } chain) chain.Gain = (float)(_volume * _volume); // a gentle audio taper
        }
    }

    public TimeSpan Position
    {
        get
        {
            if (_chain is not { } chain || chain.SampleRate == 0) return TimeSpan.Zero;
            var seconds = chain.FramesDelivered / (double)chain.SampleRate;
            if (_player is not null && !chain.Ended) seconds -= _latencySeconds;
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Duration.TotalSeconds > 0 ? Duration.TotalSeconds : seconds));
        }
    }

    // The frame that is sounding now (what the visualisation should show).
    public long PlayedFrames => _chain is { } chain
        ? Math.Max(0, chain.FramesDelivered - (long)(_latencySeconds * chain.SampleRate))
        : 0;

    public async Task<OpenedAudio> OpenAsync(string path, bool play, TimeSpan knownDuration, CancellationToken cancellation)
    {
        var generation = Interlocked.Increment(ref _generation);
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await ReleaseAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            var volume = _volume;
            var tap = _tapWanted;
            var (source, chain, player, latency) = await Task.Run(() =>
            {
                var source = AudioSourceFactory.Open(path);
                try
                {
                    var chain = new PlaybackChain(source) { Gain = (float)(volume * volume), TapEnabled = tap };
                    var (player, latency) = CreatePlayer(chain);
                    return (source, chain, player, latency);
                }
                catch
                {
                    source.Dispose();
                    throw;
                }
            }, CancellationToken.None).ConfigureAwait(false);

            if (cancellation.IsCancellationRequested || _disposed || generation != _generation)
            {
                await Task.Run(() => { player.Dispose(); source.Dispose(); }, CancellationToken.None).ConfigureAwait(false);
                throw new OperationCanceledException(cancellation);
            }

            var duration = source.TotalFrames > 0 ? TimeSpan.FromSeconds(source.TotalFrames / (double)source.SampleRate) : knownDuration;
            _source = source;
            _chain = chain;
            _player = player;
            _latencySeconds = latency;
            Duration = duration;
            chain.ReachedEnd += () => OnReachedEnd(generation);
            _wantsPlay = play;
            if (play) player.Play();
            return new OpenedAudio(source.SampleRate, source.Channels, duration, source.DecoderName);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Creates the WASAPI stream on the default output and wires it to the chain. Runs on a worker thread.
    private static (WasapiPlayer Player, double Latency) CreatePlayer(PlaybackChain chain)
    {
        var player = new WasapiPlayerBuilder()
            .WithSharedMode()
            .WithEventSync()
            .WithLatency(LatencyMilliseconds)
            .WithMmcssThreadPriority("Audio")
            .Build();
        try
        {
            player.Init(chain);
            return (player, Math.Max(0.02, player.AverageLatency.TotalSeconds));
        }
        catch
        {
            player.Dispose();
            throw;
        }
    }

    private void OnReachedEnd(int generation)
    {
        // The decoder is dry, but the device still holds a fraction of a second: let it play out.
        Task.Delay(TimeSpan.FromSeconds(_latencySeconds + 0.05)).ContinueWith(_ => _ui.Post(_ =>
        {
            if (generation != _generation || _disposed) return;
            _wantsPlay = false;
            Ended?.Invoke();
        }, null), TaskScheduler.Default);
    }

    public async Task PlayAsync()
    {
        if (_chain is not { } chain || _disposed) return;
        var generation = _generation;
        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (generation != _generation || _chain != chain || _disposed) return;
            _wantsPlay = true;
            if (_player is null)
            {
                // After the end of a file the stream is spent; a fresh one picks up from the chain's position.
                if (chain.Ended) chain.SeekFrames(0);
                var (player, latency) = await Task.Run(() => CreatePlayer(chain)).ConfigureAwait(true);
                _player = player;
                _latencySeconds = latency;
            }
            _player.Play();
        }
        catch (Exception exception)
        {
            _wantsPlay = false;
            Debug.WriteLine($"Play failed: {exception}");
            Failed?.Invoke("The audio output isn't available");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Pause()
    {
        _wantsPlay = false;
        try { _player?.Pause(); }
        catch (Exception exception) { Debug.WriteLine($"Pause failed: {exception.Message}"); }
    }

    public void Seek(TimeSpan position)
    {
        if (_chain is not { } chain) return;
        var seconds = Math.Clamp(position.TotalSeconds, 0, Math.Max(0, Duration.TotalSeconds - 0.05));
        try { chain.SeekFrames((long)(seconds * chain.SampleRate)); }
        catch (Exception exception) { Debug.WriteLine($"Seek failed: {exception.Message}"); }
    }

    // Stops and lets go of the file and the audio stream. Awaiting it guarantees both are released.
    public async Task CloseAsync()
    {
        Interlocked.Increment(ref _generation);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await ReleaseAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task ReleaseAsync()
    {
        _wantsPlay = false;
        var (player, source) = (_player, _source);
        _player = null;
        _source = null;
        _chain = null;
        Duration = TimeSpan.Zero;
        if (player is null && source is null) return;
        await Task.Run(() =>
        {
            try { player?.Dispose(); } catch (Exception exception) { Debug.WriteLine($"Player dispose: {exception.Message}"); }
            try { source?.Dispose(); } catch (Exception exception) { Debug.WriteLine($"Source dispose: {exception.Message}"); }
        }).ConfigureAwait(false);
    }

    // Loads the audio libraries and opens the output once, so the first real preview doesn't pay for it.
    public static void WarmUp()
    {
        try
        {
            _ = DecoderCatalog.Describe();
            WarmDecoder();
            var silence = new PlaybackChain(new SilentSource());
            var (player, _) = CreatePlayer(silence);
            player.Dispose();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Audio warm-up skipped: {exception.Message}");
        }
    }

    // Decodes a split second of a made-up WAV file through the real path (Media Foundation and the sample conversion).
    private static void WarmDecoder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"peeklet-warm-{Environment.ProcessId}.wav");
        try
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var writer = new BinaryWriter(stream))
            {
                const int frames = 4410;
                writer.Write("RIFF"u8); writer.Write(36 + frames * 4); writer.Write("WAVEfmt "u8);
                writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(44100); writer.Write(44100 * 4);
                writer.Write((short)4); writer.Write((short)16); writer.Write("data"u8); writer.Write(frames * 4);
                writer.Write(new byte[frames * 4]);
            }
            using var source = AudioSourceFactory.Open(path);
            var buffer = new float[4096];
            _ = source.Read(buffer, 0, buffer.Length);
            source.PositionFrames = 100;
        }
        catch (Exception exception) { Debug.WriteLine($"Decoder warm-up skipped: {exception.Message}"); }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    private sealed class SilentSource : IAudioSource
    {
        public int SampleRate => 44100;
        public int Channels => 2;
        public long TotalFrames => 0;
        public long PositionFrames { get; set; }
        public string DecoderName => "silence";
        public int Read(float[] buffer, int offset, int count) => 0;
        public void Dispose() { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _generation);
        _wantsPlay = false;
        var (player, source) = (_player, _source);
        _player = null;
        _source = null;
        _chain = null;
        try { player?.Dispose(); } catch (Exception exception) { Debug.WriteLine(exception.Message); }
        try { source?.Dispose(); } catch (Exception exception) { Debug.WriteLine(exception.Message); }
    }
}
