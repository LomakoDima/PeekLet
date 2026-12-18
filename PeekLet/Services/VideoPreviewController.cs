using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using PeekLet.Preview;
using PeekLet.Video;
using PeekLet.Views;

namespace PeekLet.Services;

// Runs one video preview: loads LibVLC the first time (off the UI thread), reads the file's streams, sizes the window to the
// picture and starts playback. Switching files replaces the session; closing stops playback at once and releases the player,
// the decoder and the file. Nothing of the video module runs while no video is open.
internal sealed class VideoPreviewController : IPreviewModule
{
    private readonly VideoWindow _window;
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private VideoSession? _session;
    private CancellationTokenSource? _loading;
    private Playlist _playlist = Playlist.Empty;
    private string? _path;
    private IntPtr _returnTo;
    private int _generation;
    private bool _open;
    private long _requestTimestamp;
    private DispatcherTimer? _trimTimer;

    public VideoPreviewController(VideoWindow window, AppSettings settings)
    {
        _window = window;
        _settings = settings;
        _window.PreviousRequested += () => Step(-1);
        _window.NextRequested += () => Step(1);
        _window.CloseRequested += () => Close();
        _window.FileDropped += path => FileDropped?.Invoke(path);
        _window.PinChanged += pinned => _settings.VideoPinned = pinned;
        _window.VolumeChanged += volume =>
        {
            _settings.VideoVolume = volume;
            if (volume > 0.001) _settings.VideoMuted = false;
            ApplyVolume();
        };
        _window.MuteToggled += () =>
        {
            _settings.VideoMuted = !_settings.VideoMuted || _settings.VideoVolume <= 0.001;
            if (!_settings.VideoMuted && _settings.VideoVolume <= 0.001) _settings.VideoVolume = 0.5;
            ApplyVolume();
        };
        _window.SetVolume(_settings.VideoVolume, _settings.VideoMuted);
    }

    public string Name => "Video";
    public IReadOnlyCollection<string> Extensions => VideoFormats.Extensions;
    public bool IsOpen => _open;
    public string? CurrentPath => _path;

    public event Action<bool>? OpenChanged;
    public event Action<string>? FileDropped;

    public void Open(string path, IntPtr anchor, long timestamp)
    {
        if (!File.Exists(path)) return;
        if (anchor != IntPtr.Zero) _returnTo = anchor;
        _requestTimestamp = timestamp;
        _ = StartAsync(path, anchor, known: null);
    }

    private void Step(int direction)
    {
        var target = _playlist.Index + direction;
        if (target < 0 || target >= _playlist.Files.Count) return;
        _requestTimestamp = Stopwatch.GetTimestamp();
        _ = StartAsync(_playlist.Files[target], IntPtr.Zero, _playlist.WithIndex(target));
    }

    private async Task StartAsync(string path, IntPtr anchor, Playlist? known)
    {
        var generation = ++_generation;
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var token = loading.Token;
        var wasOpen = _open;
        var where = anchor != IntPtr.Zero ? anchor : _returnTo;
        _trimTimer?.Stop();
        _path = path;
        _window.FilePath = path;
        _window.SetTitle(Path.GetFileName(path), "");
        // The previous video stops now, not when the next one is ready.
        _session?.Dispose();
        _session = null;

        var playlistTask = known is not null ? Task.FromResult(known) : Task.Run(() => Playlist.ForFile(path, VideoFormats.IsSupported));
        if (!_open)
        {
            _open = true;
            OpenChanged?.Invoke(true);
        }

        LibVLCSharp.Shared.LibVLC vlc;
        try
        {
            var engine = VideoEngine.GetAsync();
            // The first video of the session waits for LibVLC; the window shows up meanwhile if that takes a moment.
            if (!engine.IsCompleted && !wasOpen)
            {
                await Task.WhenAny(engine, Task.Delay(120, token));
                if (generation != _generation) return;
                if (!engine.IsCompleted) _window.Present(where, _settings.VideoPinned, null);
            }
            vlc = await engine;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception)
        {
            if (generation != _generation) return;
            Debug.WriteLine($"LibVLC failed: {exception}");
            if (!_window.IsVisible) _window.Present(where, _settings.VideoPinned, null);
            _window.ShowProblem("Video playback isn't available", "The video engine (LibVLC) could not be loaded");
            return;
        }
        if (generation != _generation) return;

        var session = new VideoSession(vlc, path, _dispatcher);
        _session = session;
        _window.Attach(session, animate: wasOpen);
        session.FirstFrame += () => LogFirstFrame(generation);

        VideoInfo? info;
        try { info = await session.ParseAsync(token); }
        catch (OperationCanceledException) { return; }
        if (generation != _generation) return;

        if (!_window.IsVisible)
            _window.Present(where, _settings.VideoPinned, info is { HasVideo: true } v ? new Size(v.DisplaySize.Width, v.DisplaySize.Height) : null);
        // No streams, or only "sound" of no length: what LibVLC makes of a damaged file when it guesses at the raw bytes.
        if (info is null || !info.HasVideoStream && (!info.HasAudioStream || info.Duration <= TimeSpan.Zero))
        {
            _window.SetBusy(false);
            session.Reject("Can't open this video", "The file is damaged or isn't a video");
        }
        else
        {
            _window.ShowInfo(info, animate: wasOpen);
            session.Start(paused: false, Volume, _settings.VideoMuted);
        }

        var playlist = await playlistTask;
        if (generation != _generation) return;
        _playlist = playlist;
        _window.SetNeighbours(playlist.CanPrevious, playlist.CanNext);
        UpdateSubtitle(info);
    }

    private int Volume => (int)Math.Round(_settings.VideoVolume * 100);

    private void ApplyVolume()
    {
        _window.SetVolume(_settings.VideoVolume, _settings.VideoMuted);
        if (_session is not { } session) return;
        session.SetVolume(Volume);
        session.SetMuted(_settings.VideoMuted);
    }

    private void UpdateSubtitle(VideoInfo? info)
    {
        var parts = new List<string>();
        if (_playlist.Index >= 0 && _playlist.Files.Count > 1) parts.Add($"{_playlist.Index + 1} of {_playlist.Files.Count}");
        if (info is { HasVideo: true }) parts.Add($"{info.Width:N0} × {info.Height:N0}");
        if (info is { FrameRate: > 0 }) parts.Add($"{info.FrameRate:0.##} fps");
        _window.SetTitle(Path.GetFileName(_path ?? ""), string.Join("  ·  ", parts));
    }

    public void Close() => Close(restoreFocus: true);

    public void Close(bool restoreFocus)
    {
        if (!_open) return;
        _open = false;
        _generation++;
        _loading?.Cancel();
        // Silence and release now: nothing plays on behind a closing window.
        _session?.Dispose();
        _session = null;
        OpenChanged?.Invoke(false);
        var returnTo = _returnTo;
        _window.Dismiss(() =>
        {
            _window.Clear();
            _playlist = Playlist.Empty;
            _path = null;
            if (restoreFocus && returnTo != IntPtr.Zero && Shell.Native.IsWindow(returnTo)) Shell.Native.ForceForeground(returnTo);
            ScheduleTrim();
        });
    }

    private void ScheduleTrim()
    {
        _trimTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        _trimTimer.Tick -= TrimTick;
        _trimTimer.Tick += TrimTick;
        _trimTimer.Stop();
        _trimTimer.Start();
    }

    private void TrimTick(object? sender, EventArgs e)
    {
        _trimTimer?.Stop();
        if (!_open) MemoryTrimmer.Trim();
    }

    private void LogFirstFrame(int generation)
    {
        if (!Diag.Enabled || generation != _generation || _requestTimestamp == 0) return;
        Diag.Log($"VIDEO FIRST FRAME: +{Stopwatch.GetElapsedTime(_requestTimestamp).TotalMilliseconds:0.0} ms since key");
    }

    public void Dispose()
    {
        _loading?.Cancel();
        _session?.Dispose();
    }
}
