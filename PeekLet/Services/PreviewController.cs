using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PeekLet.Audio;
using PeekLet.Controls;
using PeekLet.Preview;
using PeekLet.Shell;
using PeekLet.Views;

namespace PeekLet.Services;

// Runs one preview from start to finish: the window, the sound, the tags, the waveform and the folder's other files all
// start together and report back as they finish, each only if the file they were started for is still the one shown. Every
// slow thing happens off the UI thread and can be cancelled; the UI thread only ever applies results.
internal sealed class PreviewController : IPreviewModule
{
    private const double SeekStepMinimumSeconds = 0.06;

    private readonly PreviewWindow _window;
    private readonly AppSettings _settings;
    private readonly AudioPlayer _player = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private CancellationTokenSource? _loading;
    private Playlist _playlist = Playlist.Empty;
    private string? _path;
    private IntPtr _returnTo;
    private int _generation;
    private bool _wantPlay;
    private bool _open;
    private bool _rendering;
    private bool _firstFrameLogged;
    private long _requestTimestamp;
    private long _lastSeekTick;
    private int _shownSecond = -1;
    private SpectrumAnalyzer? _analyzer;
    private TimeSpan _lastFrame;
    private DispatcherTimer? _trimTimer;
    private ImageSource? _fallbackImage;
    private string? _fallbackSeed;

    public PreviewController(PreviewWindow window, AppSettings settings)
    {
        _window = window;
        _settings = settings;

        _window.PlayPauseRequested += TogglePlay;
        _window.PreviousRequested += () => Step(-1);
        _window.NextRequested += () => Step(1);
        _window.CloseRequested += Close;
        _window.MuteRequested += () => _window.Model.IsMuted = !_window.Model.IsMuted;
        _window.SeekRequested += OnSeekRequested;
        _window.SeekByRequested += OnSeekBy;
        _window.FileDropped += path => FileDropped?.Invoke(path);
        _window.Model.PropertyChanged += Model_PropertyChanged;
        _player.Ended += OnEnded;
        _player.Failed += message => ShowProblem(message);
        _settings.PropertyChanged += Settings_PropertyChanged;

        _window.Model.Volume = _settings.Volume;
        ApplyVolume();
        ApplySettings();
    }

    public string Name => "Audio";
    public IReadOnlyCollection<string> Extensions => AudioFormats.Extensions;
    public bool IsOpen => _open;
    public string? CurrentPath => _path;

    // A file was dropped on the player: the hub decides which module shows it.
    public event Action<string>? FileDropped;

    public void Open(string path, IntPtr anchor, long timestamp) => Open(path, anchor, PreviewTrigger.Hotkey, timestamp);

    // Raised when a preview opens or closes, so the keyboard hook can start or stop following Explorer's selection.
    public event Action<bool>? OpenChanged;

    // ---- requests ----------------------------------------------------------------------------------------------------

    // Starts previewing a file (or switches to it when a preview is already up).
    public void Open(string path, IntPtr anchor, PreviewTrigger source, long timestamp)
    {
        if (!File.Exists(path)) return;
        if (anchor != IntPtr.Zero) _returnTo = anchor;
        var direction = 1;
        if (_open && _playlist.Files.Count > 0)
        {
            var target = IndexOf(path);
            if (target >= 0 && _playlist.Index >= 0) direction = target >= _playlist.Index ? 1 : -1;
        }
        _requestTimestamp = timestamp;
        _firstFrameLogged = false;
        _ = StartAsync(path, anchor, direction);
    }

    private void Step(int direction)
    {
        var target = _playlist.Index + direction;
        if (target < 0 || target >= _playlist.Files.Count) return;
        _requestTimestamp = Stopwatch.GetTimestamp();
        _ = StartAsync(_playlist.Files[target], IntPtr.Zero, direction, _playlist.WithIndex(target));
    }

    private async Task StartAsync(string path, IntPtr anchor, int direction, Playlist? known = null)
    {
        var generation = ++_generation;
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var token = loading.Token;
        var wasOpen = _open;
        _trimTimer?.Stop();
        _path = path;
        _wantPlay = _settings.AutoPlay;

        // Everything slow starts now, side by side.
        var infoTask = Task.Run(() => TrackInfoLoader.Load(path, token), token);
        var playlistTask = known is not null ? Task.FromResult(known) : Task.Run(() => Playlist.ForFile(path, AudioFormats.IsSupported));
        var model = _window.Model;
        var fallbackTitle = Path.GetFileNameWithoutExtension(path);
        var audioTask = OpenAudioAsync(path, generation, token);

        // The tags are usually ready within a few milliseconds; waiting for them a moment avoids showing the file name
        // and a stand-in cover only to swap them. If they are slow, the window opens without them.
        TrackInfo info;
        bool haveInfo;
        try
        {
            var finished = await Task.WhenAny(infoTask, Task.Delay(40, token));
            haveInfo = finished == infoTask && infoTask.IsCompletedSuccessfully;
            info = haveInfo ? infoTask.Result : TrackInfo.Basic(path);
        }
        catch (OperationCanceledException) { return; }
        if (generation != _generation) return;

        ApplyInfo(info, direction, animate: wasOpen && _window.IsVisible, sameText: false);
        model.CurrentTime = "0:00";
        model.TotalTime = FormatTime(info.Duration);
        model.CanPlay = true;
        model.IsPlaying = _wantPlay;
        model.Message = "";
        _window.SetWaveform(null);
        _window.SetPosition(0, canSeek: false, force: true);
        _shownSecond = -1;
        _window.SetSpectrumVisible(_settings.LiveVisualization);

        if (!_open)
        {
            _open = true;
            OpenChanged?.Invoke(true);
        }
        _window.Present(anchor != IntPtr.Zero ? anchor : _returnTo, _settings.KeepOnTop);
        LogFirstFrame("window");

        // The tags were not ready in time: apply them when they land (at once, if they just did).
        if (!haveInfo)
        {
            _ = infoTask.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully)
                    _dispatcher.BeginInvoke(() => { if (generation == _generation) ApplyInfo(task.Result, direction, animate: true, sameText: true); });
            }, TaskScheduler.Default);
        }

        var playlist = await playlistTask;
        if (generation != _generation) return;
        _playlist = playlist;
        model.CanPrevious = playlist.CanPrevious;
        model.CanNext = playlist.CanNext;

        await audioTask;
        if (generation != _generation) return;
        StartWaveform(path, generation, token, info.Duration > TimeSpan.Zero ? info.Duration : _player.Duration);
    }

    private void ApplyInfo(TrackInfo info, int direction, bool animate, bool sameText)
    {
        var model = _window.Model;
        model.Title = info.Title;
        model.Subtitle = SubtitleOf(info);
        model.Format = info.Format;
        model.TotalTime = FormatTime(info.Duration);

        ImageSource cover;
        ImageSource? ambient = null;
        ArtworkPalette palette;
        if (info.Cover is not null && info.Palette is { } extracted)
        {
            cover = info.Cover;
            ambient = info.Ambient;
            palette = extracted;
        }
        else
        {
            // No cover in the file or folder: a composition of FluentFlow's own, in this file's hue.
            var seed = info.Title + "|" + info.Artist;
            if (_fallbackSeed != seed || _fallbackImage is null)
            {
                var made = FallbackArtwork.Create(seed);
                _fallbackImage = made.Image;
                _fallbackPalette = made.Palette;
                _fallbackSeed = seed;
            }
            cover = _fallbackImage;
            palette = _fallbackPalette;
        }
        _window.ShowTrack(cover, ambient, palette, direction, animate);
    }
    private ArtworkPalette _fallbackPalette = ArtworkPalette.Default;

    private static string SubtitleOf(TrackInfo info)
    {
        if (info.Artist.Length > 0 && info.Album.Length > 0 && !info.Album.Equals(info.Title, StringComparison.OrdinalIgnoreCase))
            return info.Artist + " · " + info.Album;
        if (info.Artist.Length > 0) return info.Artist;
        if (info.Album.Length > 0) return info.Album;
        // Nothing in the tags: the folder tells where it came from.
        return Path.GetFileName(Path.GetDirectoryName(info.Path)) ?? "";
    }

    private async Task OpenAudioAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            var opened = await _player.OpenAsync(path, _wantPlay, TimeSpan.Zero, token);
            if (generation != _generation) return;
            Diag.Log($"audio open: {opened.Decoder} {opened.SampleRate} Hz x{opened.Channels}, {opened.Duration:m\\:ss}");
            LogFirstFrame("audio ready");
            var model = _window.Model;
            model.TotalTime = FormatTime(opened.Duration);
            _analyzer = new SpectrumAnalyzer(opened.SampleRate, 20);
            _player.TapEnabled = _settings.LiveVisualization;
            if (_wantPlay != _player.IsPlaying)
            {
                if (_wantPlay) await _player.PlayAsync();
                else _player.Pause();
            }
            model.IsPlaying = _player.IsPlaying;
            _window.SetPosition(0, canSeek: opened.Duration > TimeSpan.Zero);
            UpdateRendering();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (generation == _generation)
        {
            Debug.WriteLine($"Open failed: {exception}");
            ShowProblem(exception switch
            {
                DecoderUnavailableException => exception.Message,
                FileNotFoundException => "The file isn't there anymore",
                IOException => "The file can't be read right now",
                _ => "Can't open the audio output"
            });
        }
    }

    private void StartWaveform(string path, int generation, CancellationToken token, TimeSpan duration)
    {
        var key = WaveformBuilder.KeyFor(path);
        if (WaveformBuilder.TryGetCached(key, out var cached))
        {
            _window.SetWaveform(cached);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var bars = await WaveformBuilder.BuildAsync(path, key, duration,
                    (partial, _) => _dispatcher.BeginInvoke(DispatcherPriority.Background,
                        () => { if (generation == _generation) _window.SetWaveform(partial); }), token);
                Diag.Log($"waveform ready ({bars.Length} bars)");
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) { Debug.WriteLine($"Waveform failed: {exception.Message}"); }
        }, token);
    }

    private void ShowProblem(string message)
    {
        var model = _window.Model;
        model.Message = message;
        model.IsPlaying = false;
        _wantPlay = false;
        model.CanPlay = false;
        _window.SetPosition(0, canSeek: false, force: true);
        UpdateRendering();
    }

    // ---- closing -----------------------------------------------------------------------------------------------------

    public void Close() => Close(restoreFocus: true);

    public void Close(bool restoreFocus)
    {
        if (!_open) return;
        _open = false;
        _generation++;
        _loading?.Cancel();
        _wantPlay = false;
        StopRendering();
        OpenChanged?.Invoke(false);
        var returnTo = _returnTo;

        // Silence and the file handle go at once; the window fades out meanwhile.
        var closing = _player.CloseAsync();
        _window.Dismiss(async () =>
        {
            try { await closing; }
            catch (Exception exception) { Debug.WriteLine($"Close: {exception.Message}"); }
            _window.ClearImages();
            _window.Model.IsPlaying = false;
            _playlist = Playlist.Empty;
            _path = null;
            _analyzer = null;
            if (restoreFocus && returnTo != IntPtr.Zero && Native.IsWindow(returnTo)) Native.ForceForeground(returnTo);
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

    // ---- transport ---------------------------------------------------------------------------------------------------

    private async void TogglePlay()
    {
        var model = _window.Model;
        if (!model.CanPlay) return;
        _wantPlay = !_wantPlay;
        model.IsPlaying = _wantPlay;
        if (!_player.IsOpen) return; // still opening: the flag is applied when it opens
        if (_wantPlay)
        {
            // From the end of a file, play starts over.
            if (_player.Duration > TimeSpan.Zero && _player.Position >= _player.Duration - TimeSpan.FromMilliseconds(250)) _player.Seek(TimeSpan.Zero);
            await _player.PlayAsync();
        }
        else
        {
            _player.Pause();
        }
        model.IsPlaying = _player.IsPlaying;
        UpdateRendering();
    }

    private void OnSeekRequested(double fraction, bool final)
    {
        if (!_player.IsOpen || _player.Duration <= TimeSpan.Zero) return;
        var now = Stopwatch.GetTimestamp();
        if (final || Stopwatch.GetElapsedTime(_lastSeekTick, now).TotalSeconds >= SeekStepMinimumSeconds)
        {
            _lastSeekTick = now;
            _player.Seek(TimeSpan.FromSeconds(fraction * _player.Duration.TotalSeconds));
        }
        _window.SetPosition(fraction, canSeek: true, force: true);
        _window.Model.CurrentTime = FormatTime(TimeSpan.FromSeconds(fraction * _player.Duration.TotalSeconds));
        UpdateRendering();
    }

    private void OnSeekBy(double seconds)
    {
        if (!_player.IsOpen || _player.Duration <= TimeSpan.Zero) return;
        var target = Math.Clamp(_player.Position.TotalSeconds + seconds, 0, _player.Duration.TotalSeconds);
        _player.Seek(TimeSpan.FromSeconds(target));
        ShowPosition(target);
        UpdateRendering();
    }

    private void OnEnded()
    {
        _wantPlay = false;
        _player.Seek(TimeSpan.Zero);
        _window.Model.IsPlaying = false;
        ShowPosition(0);
        UpdateRendering();
    }

    // ---- the clock ---------------------------------------------------------------------------------------------------

    // Frames are drawn only while there is something moving: playing, or a spectrum still falling.
    private void UpdateRendering()
    {
        var needed = _open && _window.IsVisible && (_player.IsPlaying || (_settings.LiveVisualization && AnalyzerAlive()));
        if (needed && !_rendering)
        {
            _rendering = true;
            _lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
        }
        else if (!needed && _rendering)
        {
            StopRendering();
        }
    }

    private bool AnalyzerAlive() => _analyzer is { } analyzer && analyzer.Levels.Any(level => level > 0.01f);

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        var elapsed = _lastFrame == TimeSpan.Zero ? 1.0 / 60 : (time - _lastFrame).TotalSeconds;
        if (elapsed <= 0) return; // the same frame twice
        _lastFrame = time;

        if (_player.IsOpen)
        {
            var position = _player.Position.TotalSeconds;
            if (!_window.IsScrubbing) ShowPosition(position);

            if (_settings.LiveVisualization && _analyzer is { } analyzer && _player.Tap is { } tap)
            {
                analyzer.Update(tap, _player.PlayedFrames, elapsed, silent: !_player.IsPlaying);
                _window.SetSpectrum(analyzer.Levels);
            }
        }
        if (!_player.IsPlaying && !(_settings.LiveVisualization && AnalyzerAlive())) UpdateRendering();
    }

    private void ShowPosition(double seconds)
    {
        var duration = _player.Duration.TotalSeconds;
        _window.SetPosition(duration > 0 ? Math.Clamp(seconds / duration, 0, 1) : 0, canSeek: duration > 0);
        var whole = (int)seconds;
        if (whole == _shownSecond) return;
        _shownSecond = whole;
        _window.Model.CurrentTime = FormatTime(TimeSpan.FromSeconds(whole));
    }

    // ---- settings and volume -----------------------------------------------------------------------------------------

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.Volume) or nameof(PlayerViewModel.IsMuted))
        {
            ApplyVolume();
            if (e.PropertyName == nameof(PlayerViewModel.Volume)) _settings.Volume = _window.Model.Volume;
        }
    }

    private void ApplyVolume() => _player.Volume = _window.Model.IsMuted ? 0 : _window.Model.Volume;

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e) => _dispatcher.BeginInvoke(ApplySettings);

    private void ApplySettings()
    {
        _window.Topmost = _settings.KeepOnTop;
        _window.SetSpectrumVisible(_settings.LiveVisualization && _open);
        _player.TapEnabled = _settings.LiveVisualization;
        UpdateRendering();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private int IndexOf(string path)
    {
        for (var i = 0; i < _playlist.Files.Count; i++)
            if (PathEquals(_playlist.Files[i], path)) return i;
        return -1;
    }

    private static bool PathEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static string FormatTime(TimeSpan time)
    {
        var total = (int)time.TotalSeconds;
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{total / 60}:{total % 60:00}");
    }

    private void LogFirstFrame(string what)
    {
        if (!Diag.Enabled || _requestTimestamp == 0) return;
        Diag.Log($"{what}: +{Stopwatch.GetElapsedTime(_requestTimestamp).TotalMilliseconds:0.0} ms since key");
        if (_firstFrameLogged || what != "window") return;
        _firstFrameLogged = true;
        var stamp = _requestTimestamp;
        // The first frame after the window was shown: what the user actually sees.
        void OnRendered(object? sender, EventArgs args)
        {
            CompositionTarget.Rendering -= OnRendered;
            Diag.Log($"FIRST FRAME: +{Stopwatch.GetElapsedTime(stamp).TotalMilliseconds:0.0} ms since key");
        }
        CompositionTarget.Rendering += OnRendered;
    }

    public void Dispose()
    {
        _loading?.Cancel();
        StopRendering();
        _player.Dispose();
    }
}
