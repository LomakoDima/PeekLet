using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace PeekLet.Video;

// Frames for the timeline preview. A second, silent LibVLC player on the same file stays paused and is moved to the time
// under the pointer; each frame it shows is caught small (a few hundred kilobytes) and kept in a bounded cache. It starts on
// the first hover, seeks to the nearest keyframe (fast, and close enough for a preview), works on one request at a time
// (a newer one replaces a waiting one) and is released with the video. No external process, nothing per mouse move.
internal sealed class FrameThumbnailer : IDisposable
{
    private const int Width = 192;
    private const int CacheLimit = 60;
    private const int Buckets = 240; // the timeline is cut into this many cells; one frame per cell

    private readonly LibVLC _vlc;
    private readonly string _path;
    private readonly Dispatcher _ui;
    private readonly double _aspect;
    private readonly TimeSpan _length;
    private readonly Dictionary<int, BitmapSource> _cache = new();
    private readonly LinkedList<int> _order = new();
    private readonly object _gate = new();
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
    private MediaPlayer? _player;
    private Media? _media;
    private IntPtr _buffer;
    private int _frameWidth, _frameHeight;
    private int _inFlight = -1, _waiting = -1;
    private bool _ready, _disposed;
    private DispatcherTimer? _timeout;
    private Task _commands = Task.CompletedTask; // player calls, in order, off the UI thread
    private volatile bool _wanted;               // a seek is waiting for its frame (read on LibVLC's thread)

    public FrameThumbnailer(LibVLC vlc, string path, double aspect, TimeSpan length, Dispatcher ui)
    {
        _vlc = vlc;
        _path = path;
        _aspect = aspect > 0.05 ? aspect : 16 / 9.0;
        _length = length;
        _ui = ui;
        _format = OnFormat;
        _cleanup = OnCleanup;
        _lock = OnLock;
        _display = OnDisplay;
    }

    // UI thread: the frame for a cell arrived.
    public event Action<int, BitmapSource>? FrameReady;

    public int BucketOf(TimeSpan time)
        => _length <= TimeSpan.Zero ? 0 : Math.Clamp((int)(time.TotalMilliseconds / _length.TotalMilliseconds * Buckets), 0, Buckets - 1);

    public TimeSpan TimeOf(int bucket) => TimeSpan.FromMilliseconds((bucket + 0.5) / Buckets * _length.TotalMilliseconds);

    // The cached frame for this time, or null after asking for it (FrameReady follows).
    public BitmapSource? Request(TimeSpan time)
    {
        if (_disposed || _length <= TimeSpan.Zero) return null;
        var bucket = BucketOf(time);
        if (_cache.TryGetValue(bucket, out var cached))
        {
            _order.Remove(bucket);
            _order.AddFirst(bucket);
            return cached;
        }
        EnsureStarted();
        if (_inFlight == bucket) return null;
        if (_inFlight >= 0 || !_ready) { _waiting = bucket; return null; }
        Fetch(bucket);
        return null;
    }

    private void EnsureStarted()
    {
        if (_player is not null) return;
        _media = new Media(_vlc, _path, FromType.FromPath, ":no-audio", ":no-spu", ":no-sub-autodetect-file", ":input-fast-seek");
        _player = new MediaPlayer(_media) { EnableHardwareDecoding = true, Mute = true };
        _player.SetVideoFormatCallbacks(_format, _cleanup);
        _player.SetVideoCallbacks(_lock, null, _display);
        if (Diag.Enabled)
        {
            _player.Playing += (_, _) => Diag.Log("thumb playing");
            _player.Paused += (_, _) => Diag.Log("thumb paused");
            _player.EncounteredError += (_, _) => Diag.Log("thumb error");
            _player.Vout += (_, e) => Diag.Log($"thumb vout {e.Count}");
        }
        _wanted = true; // the first frame, then the pause
        var started = _player.Play();
        if (Diag.Enabled) Diag.Log($"thumb start {started}");
    }

    private void Fetch(int bucket)
    {
        if (_player is null) return;
        _inFlight = bucket;
        if (Diag.Enabled) Diag.Log($"thumb fetch {bucket} at {TimeOf(bucket).TotalSeconds:0.00}s");
        var player = _player;
        var time = (long)TimeOf(bucket).TotalMilliseconds;
        // While paused LibVLC does not reliably show the frame it seeks to: it seeks, plays until the first frame arrives,
        // and pauses again there.
        Command(() =>
        {
            player.Time = time;
            _wanted = true;
            player.SetPause(false);
        });
        _timeout ??= new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromMilliseconds(900) };
        _timeout.Tick -= OnTimeout;
        _timeout.Tick += OnTimeout;
        _timeout.Stop();
        _timeout.Start();
    }

    private void Command(Action action)
    {
        _commands = _commands.ContinueWith(_ =>
        {
            try { action(); }
            catch (Exception) { }
        }, TaskScheduler.Default);
    }

    private void OnTimeout(object? sender, EventArgs e)
    {
        _timeout?.Stop();
        if (Diag.Enabled) Diag.Log($"thumb timeout {_inFlight}");
        _inFlight = -1;
        Next();
    }

    private void Next()
    {
        if (_waiting < 0 || _disposed) return;
        var next = _waiting;
        _waiting = -1;
        if (_cache.TryGetValue(next, out var cached)) { FrameReady?.Invoke(next, cached); return; }
        Fetch(next);
    }

    // ---- LibVLC's video thread ---------------------------------------------------------------------------------------

    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        var w = Width & ~1;
        var h = Math.Max(2, (int)Math.Round(Width / _aspect) & ~1);
        Marshal.WriteInt32(chroma, 'R' | 'V' << 8 | '3' << 16 | '2' << 24);
        width = (uint)w;
        height = (uint)h;
        pitches = (uint)(w * 4);
        lines = (uint)h;
        lock (_gate)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = Marshal.AllocHGlobal(w * 4 * h);
            _frameWidth = w;
            _frameHeight = h;
        }
        return 1;
    }

    private void OnCleanup(ref IntPtr opaque) => FreeBuffer();

    private void FreeBuffer()
    {
        lock (_gate)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, _buffer);
        return IntPtr.Zero;
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        if (!_wanted) return;
        _wanted = false;
        var player = _player;
        if (player is not null) Command(() => { if (!_wanted) player.SetPause(true); });
        BitmapSource frame;
        lock (_gate)
        {
            if (_buffer == IntPtr.Zero || _disposed) return;
            frame = BitmapSource.Create(_frameWidth, _frameHeight, 96, 96, PixelFormats.Bgr32, null, _buffer, _frameWidth * 4 * _frameHeight, _frameWidth * 4);
        }
        frame.Freeze();
        _ui.BeginInvoke(DispatcherPriority.Normal, () => OnFrame(frame));
    }

    // ---- UI thread ---------------------------------------------------------------------------------------------------

    private void OnFrame(BitmapSource frame)
    {
        if (_disposed) return;
        if (!_ready)
        {
            // The first frame came: the player pauses there (LibVLC's own paused start never builds the video output) and is
            // ready for seeks, each of which shows one frame.
            _ready = true;
            if (_waiting >= 0) Next();
            return;
        }
        if (_inFlight < 0) return;
        var bucket = _inFlight;
        _inFlight = -1;
        _timeout?.Stop();
        _cache[bucket] = frame;
        _order.AddFirst(bucket);
        while (_order.Count > CacheLimit)
        {
            _cache.Remove(_order.Last!.Value);
            _order.RemoveLast();
        }
        FrameReady?.Invoke(bucket, frame);
        Next();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timeout?.Stop();
        _cache.Clear();
        _order.Clear();
        var player = _player;
        var media = _media;
        _player = null;
        if (player is null) return;
        _commands.ContinueWith(_ =>
        {
            try { player.Stop(); player.Dispose(); media?.Dispose(); }
            catch (Exception) { }
            FreeBuffer();
        }, TaskScheduler.Default);
    }
}
