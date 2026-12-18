using System.Diagnostics;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace PeekLet.Video;

internal enum VideoState { Opening, Playing, Paused, Ended, Failed }

// One video file being played: its LibVLC player, its surface and what LibVLC reports about it. No UI here: the window
// listens to the events, which always arrive on the UI thread, and only while the session is alive. Everything in LibVLC
// that can block (parsing, stopping, releasing) runs on worker threads.
internal sealed class VideoSession : IDisposable
{
    private readonly LibVLC _vlc;
    private readonly Dispatcher _ui;
    private Media _media;
    private readonly MediaPlayer _player;
    private volatile bool _alive = true;
    private bool _logging;
    private string? _unsupportedCodec;
    private long _lastTime;
    private long _lastTimeStamp;
    private float _rate = 1;
    private bool _software;              // decoding was moved to the CPU so subtitles can be drawn
    private string? _subtitleFile;       // an external file the user loaded (re-attached when decoding moves)
    private bool _pauseOnFrame;

    public VideoSession(LibVLC vlc, string path, Dispatcher ui)
    {
        _vlc = vlc;
        _ui = ui;
        Path = path;
        Surface = new VideoSurface(ui);
        _media = new Media(vlc, path, FromType.FromPath);
        _player = new MediaPlayer(_media) { EnableHardwareDecoding = true };
        Surface.Attach(_player);
        _player.Playing += (_, _) => Post(() => SetState(VideoState.Playing));
        _player.Paused += (_, _) => Post(() => SetState(VideoState.Paused));
        _player.EndReached += (_, _) => Post(() => { SetState(VideoState.Ended); Ended?.Invoke(); });
        _player.EncounteredError += (_, _) => Post(() => Fail("Can't play this video", "The file may be damaged or incomplete"));
        _player.TimeChanged += (_, e) =>
        {
            var time = e.Time;
            Post(() =>
            {
                _lastTime = time;
                _lastTimeStamp = Stopwatch.GetTimestamp();
            });
        };
        _player.LengthChanged += (_, e) => { var length = e.Length; Post(() => { if (length > 0) Length = TimeSpan.FromMilliseconds(length); }); };
        _player.ESAdded += (_, _) => Post(() => TracksChanged?.Invoke());
        _player.ESDeleted += (_, _) => Post(() => TracksChanged?.Invoke());
        _player.ESSelected += (_, e) =>
        {
            if (e.Type == TrackType.Text && e.Id >= 0) Post(SubtitlesShown);
        };
        Surface.FrameShown += OnFrameShown;
    }

    public string Path { get; }
    public VideoSurface Surface { get; }
    public VideoInfo? Info { get; private set; }
    public VideoState State { get; private set; } = VideoState.Opening;
    public TimeSpan Length { get; private set; }
    public bool HasFrame => Surface.FramesShown > 0;
    public bool? HardwareDecoding { get; private set; }
    public string? HardwareApi { get; private set; }
    public bool Loop { get; set; }

    public event Action<VideoState>? StateChanged;
    public event Action? FirstFrame, Ended, TracksChanged, DecodingKnown;
    public event Action<string, string>? Failed;

    // ---- opening -----------------------------------------------------------------------------------------------------

    // Reads the file's streams (codec, size, frame rate, tracks) without playing it. Null when the file can't be read.
    public async Task<VideoInfo?> ParseAsync(CancellationToken token)
    {
        MediaParsedStatus status;
        try { status = await _media.Parse(MediaParseOptions.ParseLocal, 4000, token).ConfigureAwait(true); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Debug.WriteLine($"Parse failed: {exception.Message}");
            return null;
        }
        if (!_alive || status != MediaParsedStatus.Done) return null;
        Info = VideoInfo.From(Path, _media);
        if (Info.Duration > TimeSpan.Zero) Length = Info.Duration;
        Surface.DisplayAspect = Info.DisplayAspect;
        return Info;
    }

    public void Start(bool paused, int volume, bool muted)
    {
        StartLogWatch();
        _player.Volume = volume;
        _player.Mute = muted;
        if (paused) _media.AddOption(":start-paused");
        // LibVLC 3 can't draw subtitles onto hardware-decoded (D3D11) pictures; a subtitle file next to the video is always
        // loaded and shown, so such a video is decoded on the CPU from the start.
        if (HasSubtitleFileBeside(Path)) UseSoftwareDecoding(_media);
        _player.Play();
        // A file that never produces a picture: LibVLC can't decode its video (the log said why) or the file is broken.
        var check = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(5) };
        check.Tick += (_, _) =>
        {
            check.Stop();
            if (!_alive || HasFrame || State == VideoState.Failed) return;
            if (Info is { HasVideo: false }) return; // nothing to show; the window says so already
            Fail(_unsupportedCodec is { } codec ? "This video's format isn't supported" : "Can't decode this video",
                 _unsupportedCodec is { } c ? $"No decoder for {c}" : "No picture could be decoded from the file");
        };
        check.Start();
    }

    private void OnFrameShown()
    {
        if (_pauseOnFrame)
        {
            _pauseOnFrame = false;
            _player.SetPause(true);
        }
        if (Surface.FramesShown != 1) return;
        FirstFrame?.Invoke();
        // The decoder announces hardware decoding while it starts; if it hasn't by now, the video is decoded in software.
        var settle = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromMilliseconds(1500) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (!_alive) return;
            HardwareDecoding ??= false;
            StopLogWatch();
            DecodingKnown?.Invoke();
        };
        settle.Start();
    }

    // LibVLC reports what it decodes with, and why a codec failed, only in its log; it is watched while the file opens.
    private void StartLogWatch()
    {
        if (_logging) return;
        _logging = true;
        _vlc.Log += OnLog;
    }

    private void StopLogWatch()
    {
        if (!_logging) return;
        _logging = false;
        _vlc.Log -= OnLog;
    }

    private void OnLog(object? sender, LogEventArgs e)
    {
        var message = e.Message;
        if (Diag.Enabled && Environment.GetEnvironmentVariable("PEEKLET_VLCLOG") is not null) Diag.Log($"vlc {e.Level} {e.Module}: {message}");
        if (e.Level < LogLevel.Notice) return;
        if (message.Contains("for hardware decoding", StringComparison.OrdinalIgnoreCase) && message.StartsWith("Using ", StringComparison.Ordinal))
        {
            // "Using D3D11VA (NVIDIA GeForce ..., vendor 10de(NVIDIA), ...) for hardware decoding"
            var api = message[6..message.IndexOf(" for hardware decoding", StringComparison.OrdinalIgnoreCase)];
            var paren = api.IndexOf(" (", StringComparison.Ordinal);
            if (paren > 0) api = api[..paren];
            Post(() =>
            {
                if (_software) return;
                HardwareDecoding = true;
                HardwareApi = api;
                DecodingKnown?.Invoke();
                // A subtitle track LibVLC chose by itself before the decoder said what it is.
                if (_player.Spu >= 0) SubtitlesShown();
            });
        }
        else if (e.Level == LogLevel.Error && message.Contains("is not supported", StringComparison.OrdinalIgnoreCase) && message.StartsWith("Codec", StringComparison.Ordinal))
        {
            // "Codec `xyz' (Some Codec) is not supported."
            var open = message.IndexOf('(');
            var close = message.IndexOf(')', Math.Max(0, open));
            _unsupportedCodec = open > 0 && close > open ? message[(open + 1)..close] : message;
        }
    }

    // ---- playback ----------------------------------------------------------------------------------------------------

    public bool IsPlaying => State == VideoState.Playing;

    // Where playback is now, smoothed between LibVLC's time reports (they come a few times a second).
    public TimeSpan Position
    {
        get
        {
            var time = _lastTime;
            if (State == VideoState.Playing && _lastTimeStamp != 0)
                time += (long)(Stopwatch.GetElapsedTime(_lastTimeStamp).TotalMilliseconds * _rate);
            if (Length > TimeSpan.Zero) time = Math.Min(time, (long)Length.TotalMilliseconds);
            return TimeSpan.FromMilliseconds(Math.Max(0, time));
        }
    }

    public void TogglePlay()
    {
        if (State == VideoState.Ended) { Restart(); return; }
        if (State == VideoState.Playing) _player.SetPause(true);
        else _player.SetPause(false);
    }

    public void Play()
    {
        if (State == VideoState.Ended) Restart();
        else _player.SetPause(false);
    }

    public void Pause() => _player.SetPause(true);

    private void Restart()
    {
        _lastTime = 0;
        _lastTimeStamp = 0;
        var player = _player;
        Task.Run(() => { try { player.Stop(); player.Play(); } catch (Exception) { } });
    }

    public void Seek(TimeSpan time)
    {
        if (Length > TimeSpan.Zero) time = TimeSpan.FromMilliseconds(Math.Clamp(time.TotalMilliseconds, 0, Math.Max(0, Length.TotalMilliseconds - 200)));
        if (State == VideoState.Ended) { Restart(); }
        _player.Time = (long)time.TotalMilliseconds;
        _lastTime = (long)time.TotalMilliseconds;
        _lastTimeStamp = Stopwatch.GetTimestamp();
    }

    public void SeekBy(double seconds) => Seek(Position + TimeSpan.FromSeconds(seconds));

    public void StepFrame(int direction)
    {
        if (State == VideoState.Playing) _player.SetPause(true);
        if (direction > 0) { _player.NextFrame(); return; }
        var frame = Info is { FrameRate: > 0 } info ? 1000 / info.FrameRate : 40;
        Seek(Position - TimeSpan.FromMilliseconds(frame));
    }

    public void SetVolume(int volume) => _player.Volume = Math.Clamp(volume, 0, 100);
    public void SetMuted(bool muted) => _player.Mute = muted;

    public void SetRate(float rate)
    {
        _lastTime = (long)Position.TotalMilliseconds;
        _lastTimeStamp = Stopwatch.GetTimestamp();
        _rate = rate;
        _player.SetRate(rate);
    }

    public float Rate => _rate;

    // ---- subtitles and the decoder -----------------------------------------------------------------------------------

    private static bool HasSubtitleFileBeside(string path)
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(path);
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (folder is null) return false;
            return System.IO.Directory.EnumerateFiles(folder, name + ".*")
                .Any(f => VideoFormats.SubtitleExtensions.Contains(System.IO.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception) { return false; }
    }

    private void UseSoftwareDecoding(Media media)
    {
        _software = true;
        // Both: LibVLCSharp adds its own ":avcodec-hw=any" to the media on Play while EnableHardwareDecoding is set.
        _player.EnableHardwareDecoding = false;
        media.AddOption(":avcodec-hw=none");
        HardwareDecoding = false;
        HardwareApi = null;
    }

    // A subtitle track became visible. On hardware-decoded video LibVLC 3 would drop it ("blending YUVA to DX11 failed"),
    // so playback reopens at the same moment with the CPU decoder and the same subtitles.
    private void SubtitlesShown()
    {
        if (_software || HardwareDecoding != true || State is VideoState.Failed or VideoState.Opening) return;
        var position = (long)Position.TotalMilliseconds;
        var wasPaused = State != VideoState.Playing;
        var track = _player.Spu;
        var file = _subtitleFile;
        var old = _media;
        var media = new Media(_vlc, Path, FromType.FromPath);
        UseSoftwareDecoding(media);
        media.AddOption($":start-time={position / 1000.0:0.###}".Replace(',', '.'));
        if (file is not null) media.AddSlave(MediaSlaveType.Subtitle, 4, new Uri(file).AbsoluteUri);
        _media = media;
        _pauseOnFrame = wasPaused;
        DecodingKnown?.Invoke();
        var player = _player;
        var embedded = file is null ? track : -2;
        Task.Run(() =>
        {
            try
            {
                player.Stop();
                player.Media = media;
                player.Play();
                old.Dispose();
                if (embedded >= 0) player.SetSpu(embedded);
            }
            catch (Exception exception) { Debug.WriteLine($"Switching decoder: {exception.Message}"); }
        });
    }

    // ---- tracks ------------------------------------------------------------------------------------------------------

    public IReadOnlyList<TrackDescription> AudioTracks => _player.AudioTrackDescription.Where(t => t.Id >= 0).ToList();
    public int AudioTrack => _player.AudioTrack;
    public void SetAudioTrack(int id) => _player.SetAudioTrack(id);

    public IReadOnlyList<TrackDescription> SubtitleTracks => _player.SpuDescription.Where(t => t.Id >= 0).ToList();
    public int SubtitleTrack => _player.Spu;
    public void SetSubtitleTrack(int id) => _player.SetSpu(id);
    public void AddSubtitleFile(string path)
    {
        _subtitleFile = path;
        _player.AddSlave(MediaSlaveType.Subtitle, new Uri(path).AbsoluteUri, true);
    }

    // Positive: subtitles come later.
    public TimeSpan SubtitleDelay
    {
        get => TimeSpan.FromMilliseconds(_player.SpuDelay / 1000.0);
        set => _player.SetSpuDelay((long)(value.TotalMilliseconds * 1000));
    }

    // The frame on screen, at the video's own resolution, written by LibVLC as PNG.
    public bool SaveFrame(string path) => _player.TakeSnapshot(0, path, 0, 0);

    // ---- state -------------------------------------------------------------------------------------------------------

    private void SetState(VideoState state)
    {
        if (State == VideoState.Failed) return;
        if (state == VideoState.Playing && State == VideoState.Opening && !HasFrame && Info is { HasVideo: true })
        {
            // LibVLC says "playing" before the first picture; the window keeps its opening look until the frame arrives.
        }
        State = state;
        if (state == VideoState.Ended && Loop)
        {
            Restart();
            return;
        }
        StateChanged?.Invoke(state);
    }

    // The file can't be played at all (found before playback starts).
    public void Reject(string title, string detail) => Fail(title, detail);

    private void Fail(string title, string detail)
    {
        if (State == VideoState.Failed || !_alive) return;
        State = VideoState.Failed;
        StopLogWatch();
        Failed?.Invoke(title, detail);
        StateChanged?.Invoke(State);
    }

    private void Post(Action action)
    {
        if (!_alive) return;
        _ui.BeginInvoke(DispatcherPriority.Normal, () => { if (_alive) action(); });
    }

    // Stops everything at once (nothing plays on after the window is gone) and releases the player, the decoder, the file
    // and the frame buffers on a worker thread: stopping LibVLC waits for its threads.
    public void Dispose()
    {
        if (!_alive) return;
        _alive = false;
        StopLogWatch();
        Surface.FrameShown -= OnFrameShown;
        var player = _player;
        var media = _media;
        var surface = Surface;
        try { player.Mute = true; } catch (Exception) { }
        Task.Run(() =>
        {
            try
            {
                player.Stop();
                player.Dispose();
                media.Dispose();
            }
            catch (Exception exception) { Debug.WriteLine($"Video release: {exception.Message}"); }
            finally { surface.Dispose(); }
        });
    }
}
