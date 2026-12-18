using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PeekLet.Images;
using PeekLet.Preview;
using PeekLet.Views;

namespace PeekLet.Services;

// Runs one picture preview from start to finish: decoding, the folder's other pictures, thumbnails and the window all start
// together and report back as they finish, each only if the picture they were started for is still the one shown. Slow work
// happens off the UI thread and can be cancelled; the UI thread only applies results.
internal sealed class ImagePreviewController : IPreviewModule
{
    private const int StripReach = 30;      // pictures shown either side of the current one in the strip
    private const int PrefetchLimit = 2;

    private readonly ImageWindow _window;
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ThumbnailService _thumbnails = new();
    private readonly Dictionary<string, Task<DecodedImage>> _prefetched = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _loading;
    private CancellationTokenSource? _thumbnailWork;
    private CancellationTokenSource? _background;
    private Playlist _playlist = Playlist.Empty;
    private IReadOnlyList<string> _strip = [];
    private string? _path;
    private IntPtr _returnTo;
    private int _generation;
    private bool _open;
    private bool _fullRequested;
    private bool _firstFrameLogged;
    private long _requestTimestamp;
    private DecodedImage? _current;
    private DispatcherTimer? _trimTimer;

    public ImagePreviewController(ImageWindow window, AppSettings settings)
    {
        _window = window;
        _settings = settings;
        _window.PreviousRequested += () => Step(-1);
        _window.NextRequested += () => Step(1);
        _window.CloseRequested += () => Close();
        _window.FileDropped += path => FileDropped?.Invoke(path);
        _window.FileChosen += path => Open(path, IntPtr.Zero, Stopwatch.GetTimestamp());
        _window.FullResolutionRequested += OnFullResolutionRequested;
        _window.PinChanged += pinned => _settings.ImagePinned = pinned;
        _window.StripChanged += open =>
        {
            _settings.ImageStripOpen = open;
            if (open) LoadThumbnails();
        };
        _window.SetStripOpen(_settings.ImageStripOpen, raise: false);
    }

    public string Name => "Image";
    public IReadOnlyCollection<string> Extensions => ImageFormats.Extensions;
    public bool IsOpen => _open;
    public string? CurrentPath => _path;

    public event Action<bool>? OpenChanged;

    // A file was dropped on the viewer: the hub decides which module shows it.
    public event Action<string>? FileDropped;

    // ---- requests ----------------------------------------------------------------------------------------------------

    public void Open(string path, IntPtr anchor, long timestamp)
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
        _ = StartAsync(path, anchor, direction, known: null);
    }

    private void Step(int direction)
    {
        var target = _playlist.Index + direction;
        if (target < 0 || target >= _playlist.Files.Count) return;
        _requestTimestamp = Stopwatch.GetTimestamp();
        _firstFrameLogged = false;
        _ = StartAsync(_playlist.Files[target], IntPtr.Zero, direction, _playlist.WithIndex(target));
    }

    private async Task StartAsync(string path, IntPtr anchor, int direction, Playlist? known)
    {
        var generation = ++_generation;
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var token = loading.Token;
        var wasOpen = _open;
        var where = anchor != IntPtr.Zero ? anchor : _returnTo;
        _trimTimer?.Stop();
        _path = path;
        _fullRequested = false;
        _window.FilePath = path;
        _window.SetTitle(Path.GetFileName(path), "");

        // Everything slow starts now, side by side.
        var side = _window.RecommendedDecodeSide(where);
        var decode = TakePrefetched(path) ?? Task.Run(() => ImageDecoder.Decode(path, side, token), token);
        var playlistTask = known is not null ? Task.FromResult(known) : Task.Run(() => Playlist.ForFile(path, ImageFormats.IsSupported));

        // A quick picture is decoded before the window needs to exist: it then opens already in the picture's shape.
        // A slow one gets its window (and a busy ring) at once and fills it when ready.
        try { await Task.WhenAny(decode, Task.Delay(wasOpen ? 90 : 70, token)); }
        catch (OperationCanceledException) { return; }
        if (generation != _generation) return;

        if (!_open)
        {
            _open = true;
            OpenChanged?.Invoke(true);
        }
        DecodedImage? image = null;
        if (decode.IsCompletedSuccessfully)
        {
            image = decode.Result;
            ShowDecoded(image, direction, animate: wasOpen);
            if (!wasOpen) _window.Present(where, _settings.ImagePinned, new Size(image.Width, image.Height), image.IsVector);
            LogFirstFrame();
        }
        else
        {
            if (!wasOpen) _window.Present(where, _settings.ImagePinned, null, false);
            _window.SetBusy(true);
        }

        if (image is null)
        {
            try
            {
                image = await decode;
                if (generation != _generation) return;
                ShowDecoded(image, direction, animate: true);
                LogFirstFrame();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (generation == _generation)
            {
                Debug.WriteLine($"Image failed: {exception}");
                _window.ShowProblem("Can't open this picture", exception is FileNotFoundException ? "The file isn't there anymore" : exception.Message);
                _current = null;
            }
        }

        var playlist = await playlistTask;
        if (generation != _generation) return;
        _playlist = playlist;
        _window.SetNeighbours(playlist.CanPrevious, playlist.CanNext);
        UpdateSubtitle();
        UpdateStrip();
        Prefetch(playlist, side);
    }

    private void ShowDecoded(DecodedImage image, int direction, bool animate)
    {
        _current = image;
        _window.ShowImage(image, direction, animate);
        UpdateSubtitle();
    }

    private void UpdateSubtitle()
    {
        var parts = new List<string>();
        if (_playlist.Index >= 0 && _playlist.Files.Count > 1) parts.Add($"{_playlist.Index + 1} of {_playlist.Files.Count}");
        if (_current is { } image) parts.Add($"{image.Details.Width:N0} × {image.Details.Height:N0}");
        _window.SetTitle(Path.GetFileName(_path ?? ""), string.Join("  ·  ", parts));
    }

    // ---- the strip and neighbouring pictures -------------------------------------------------------------------------

    private void UpdateStrip()
    {
        if (_playlist.Index < 0) return;
        var files = _playlist.Files;
        var from = Math.Max(0, _playlist.Index - StripReach);
        var to = Math.Min(files.Count, _playlist.Index + StripReach + 1);
        // Stepping along keeps the same tiles; only walking off the end of the window builds a new one.
        var keep = _strip.Count > 0 && IndexIn(_strip, _playlist.Files[_playlist.Index]) is var at && at >= 0
                   && (at >= 5 || from == 0 || files[from] == _strip[0]) && (at <= _strip.Count - 6 || to == files.Count || files[to - 1] == _strip[^1]);
        if (!keep) _strip = files.Skip(from).Take(to - from).ToList();
        _window.SetStrip(_strip, IndexIn(_strip, files[_playlist.Index]));
        if (_window.IsStripOpen) LoadThumbnails();
    }

    private static int IndexIn(IReadOnlyList<string> list, string path)
    {
        for (var i = 0; i < list.Count; i++)
            if (PathEquals(list[i], path)) return i;
        return -1;
    }

    private void LoadThumbnails()
    {
        if (!_open || _strip.Count == 0) return;
        _thumbnailWork?.Cancel();
        var work = _thumbnailWork = new CancellationTokenSource();
        var token = work.Token;
        var center = IndexIn(_strip, _path ?? "");
        // Nearest first: what the user is looking at fills in before what is far along the strip.
        var order = _strip.Select((path, index) => (path, distance: Math.Abs(index - center))).OrderBy(item => item.distance).Select(item => item.path).ToList();
        foreach (var path in order)
        {
            _ = Task.Run(async () =>
            {
                var image = await _thumbnails.GetAsync(path, token);
                if (image is not null && !token.IsCancellationRequested)
                    _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (!token.IsCancellationRequested) _window.SetThumbnail(path, image); });
            }, token);
        }
    }

    // The pictures on either side are decoded ahead, quietly, so stepping through a folder shows the next one at once.
    private void Prefetch(Playlist playlist, int side)
    {
        if (!_open) return;
        _background ??= new CancellationTokenSource();
        var token = _background.Token;
        var wanted = new List<string>();
        foreach (var offset in new[] { 1, -1 })
        {
            var index = playlist.Index + offset;
            if (index >= 0 && index < playlist.Files.Count) wanted.Add(playlist.Files[index]);
        }
        foreach (var stale in _prefetched.Keys.Where(key => !wanted.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList()) _prefetched.Remove(stale);
        foreach (var path in wanted.Take(PrefetchLimit))
        {
            if (_prefetched.ContainsKey(path)) continue;
            _prefetched[path] = Task.Run(() => ImageDecoder.Decode(path, side, token), token);
        }
    }

    private Task<DecodedImage>? TakePrefetched(string path)
    {
        if (!_prefetched.Remove(path, out var task)) return null;
        // A failed or cancelled prefetch is not worth reusing.
        return task.IsFaulted || task.IsCanceled ? null : task;
    }

    // ---- zooming past the first decode -------------------------------------------------------------------------------

    private void OnFullResolutionRequested()
    {
        if (_fullRequested || _path is not { } path || _loading is null) return;
        _fullRequested = true;
        var generation = _generation;
        var token = _loading.Token;
        _ = Task.Run(() =>
        {
            try
            {
                var full = ImageDecoder.DecodeFull(path, token);
                _dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (generation == _generation) _window.SetFullResolution(full); });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Debug.WriteLine($"Full resolution unavailable: {exception.Message}");
            }
        }, token);
    }

    // ---- closing -----------------------------------------------------------------------------------------------------

    public void Close() => Close(restoreFocus: true);

    public void Close(bool restoreFocus)
    {
        if (!_open) return;
        _open = false;
        _generation++;
        _loading?.Cancel();
        _thumbnailWork?.Cancel();
        _background?.Cancel();
        _background = null;
        OpenChanged?.Invoke(false);
        var returnTo = _returnTo;
        _window.Dismiss(() =>
        {
            _window.ClearImages();
            _prefetched.Clear();
            _thumbnails.Clear();
            _current = null;
            _strip = [];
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

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private int IndexOf(string path) => IndexIn(_playlist.Files, path);

    private static bool PathEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void LogFirstFrame()
    {
        if (!Diag.Enabled || _requestTimestamp == 0) return;
        Diag.Log($"image shown: +{Stopwatch.GetElapsedTime(_requestTimestamp).TotalMilliseconds:0.0} ms since key");
        if (_firstFrameLogged) return;
        _firstFrameLogged = true;
        var stamp = _requestTimestamp;
        var logged = false;
        void OnRendered(object? sender, EventArgs args)
        {
            CompositionTarget.Rendering -= OnRendered;
            if (logged) return;
            logged = true;
            Diag.Log($"FIRST FRAME: +{Stopwatch.GetElapsedTime(stamp).TotalMilliseconds:0.0} ms since key");
        }
        CompositionTarget.Rendering += OnRendered;
    }

    public void Dispose()
    {
        _loading?.Cancel();
        _thumbnailWork?.Cancel();
        _background?.Cancel();
    }
}
