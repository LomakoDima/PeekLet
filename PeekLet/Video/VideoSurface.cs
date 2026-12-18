using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace PeekLet.Video;

// Receives a player's decoded frames and shows them as a WPF bitmap, so the video is part of the WPF scene like any picture:
// glass panels blur it, menus and tooltips sit over it, the window's corners clip it.
//
// The decoder (hardware where possible) works on the GPU; LibVLC then converts and scales the frame straight into one of
// three buffers here, at no more than the screen's size (a 4K or 8K video on a 1440p screen is delivered at 1440p, so the
// copy never exceeds what can be shown). The UI thread picks up only the newest frame and copies it into the bitmap; a frame
// that arrives while the UI is busy replaces the one waiting, it never queues.
internal sealed class VideoSurface : IDisposable
{
    private const int BufferCount = 3;
    private enum Slot { Free, Writing, Ready }

    private readonly Dispatcher _ui;
    private readonly object _gate = new();
    private readonly IntPtr[] _buffers = new IntPtr[BufferCount];
    private readonly Slot[] _slots = new Slot[BufferCount];
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
    private int _width, _height, _stride, _generation, _bitmapGeneration = -1, _ready = -1;
    private volatile int _maxWidth = 1920, _maxHeight = 1080;
    private volatile bool _disposed;
    private bool _pullQueued;
    private WriteableBitmap? _bitmap;
    private long _frames;

    public VideoSurface(Dispatcher ui)
    {
        _ui = ui;
        _format = OnFormat;
        _cleanup = OnCleanup;
        _lock = OnLock;
        _display = OnDisplay;
    }

    // The display aspect ratio of the video (pixel aspect included), when the file says; else the frame's own.
    public double DisplayAspect { get; set; }

    public WriteableBitmap? Bitmap => _bitmap;
    public long FramesShown => _frames;

    // UI thread: a new bitmap (first frame, or the video changed size).
    public event Action<WriteableBitmap>? BitmapChanged;

    // UI thread: a frame is on screen (the first one tells the window the video has started).
    public event Action? FrameShown;

    // The largest frame worth delivering, in device pixels: the monitor the window is on.
    public void SetMaximum(int width, int height)
    {
        _maxWidth = Math.Max(320, width);
        _maxHeight = Math.Max(240, height);
    }

    public void Attach(MediaPlayer player)
    {
        player.SetVideoFormatCallbacks(_format, _cleanup);
        player.SetVideoCallbacks(_lock, null, _display);
    }

    // ---- LibVLC's video thread ---------------------------------------------------------------------------------------

    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        double sourceWidth = width, sourceHeight = height;
        var aspect = DisplayAspect > 0.05 ? DisplayAspect : sourceWidth / Math.Max(1, sourceHeight);
        // The frame as it should look (square pixels), scaled down to the screen when larger; never scaled up.
        var displayWidth = sourceHeight * aspect;
        var scale = Math.Min(1, Math.Min(_maxWidth / displayWidth, _maxHeight / sourceHeight));
        var outWidth = Math.Max(2, (int)Math.Round(displayWidth * scale) & ~1);
        var outHeight = Math.Max(2, (int)Math.Round(sourceHeight * scale) & ~1);

        Marshal.WriteInt32(chroma, 'R' | 'V' << 8 | '3' << 16 | '2' << 24); // 32-bit BGRX
        width = (uint)outWidth;
        height = (uint)outHeight;
        pitches = (uint)(outWidth * 4);
        lines = (uint)outHeight;

        lock (_gate)
        {
            FreeBuffers();
            _width = outWidth;
            _height = outHeight;
            _stride = outWidth * 4;
            for (var i = 0; i < BufferCount; i++)
            {
                _buffers[i] = Marshal.AllocHGlobal(_stride * _height);
                _slots[i] = Slot.Free;
            }
            _ready = -1;
            _generation++;
        }
        return BufferCount;
    }

    private void OnCleanup(ref IntPtr opaque)
    {
        lock (_gate) FreeBuffers();
    }

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        lock (_gate)
        {
            var index = Array.IndexOf(_slots, Slot.Free);
            if (index < 0) index = _ready >= 0 ? _ready : 0; // everything busy: overwrite the frame nobody took
            if (index == _ready) _ready = -1;
            _slots[index] = Slot.Writing;
            Marshal.WriteIntPtr(planes, _buffers[index]);
            return new IntPtr(index + 1);
        }
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        var index = (int)picture - 1;
        lock (_gate)
        {
            if (index < 0 || index >= BufferCount || _buffers[index] == IntPtr.Zero) return;
            if (_ready >= 0 && _ready != index) _slots[_ready] = Slot.Free;
            _ready = index;
            _slots[index] = Slot.Ready;
            if (_pullQueued || _disposed) return;
            _pullQueued = true;
        }
        _ui.BeginInvoke(DispatcherPriority.Render, Pull);
    }

    private void FreeBuffers()
    {
        for (var i = 0; i < BufferCount; i++)
        {
            if (_buffers[i] != IntPtr.Zero) Marshal.FreeHGlobal(_buffers[i]);
            _buffers[i] = IntPtr.Zero;
            _slots[i] = Slot.Free;
        }
        _ready = -1;
    }

    // ---- UI thread ---------------------------------------------------------------------------------------------------

    private void Pull()
    {
        var changed = false;
        lock (_gate)
        {
            _pullQueued = false;
            if (_disposed || _ready < 0) return;
            if (_bitmap is null || _bitmapGeneration != _generation)
            {
                _bitmap = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgr32, null);
                _bitmapGeneration = _generation;
                changed = true;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, _width, _height), _buffers[_ready], _stride * _height, _stride);
            _slots[_ready] = Slot.Free;
            _ready = -1;
        }
        _frames++;
        if (changed) BitmapChanged?.Invoke(_bitmap);
        FrameShown?.Invoke();
    }

    // A still copy of the frame on screen (for the palette).
    public BitmapSource? Still()
    {
        if (_bitmap is null) return null;
        var copy = new WriteableBitmap(_bitmap);
        copy.Freeze();
        return copy;
    }

    // After the player is stopped (no more callbacks can come).
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            FreeBuffers();
        }
    }
}
