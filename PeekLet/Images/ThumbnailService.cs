using System.IO;
using System.Windows.Media;

namespace PeekLet.Images;

// Thumbnails for the strip: decoded two at a time in the background, remembered for the session (a small LRU), and dropped
// when the preview closes. Formats that need the heavy decoder get one at a time.
internal sealed class ThumbnailService
{
    private const int Capacity = 160;
    private const int Side = 112; // 2x the tile, for sharp tiles on a high-DPI screen
    private readonly Dictionary<string, (ImageSource Image, LinkedListNode<string> Node)> _cache = new();
    private readonly LinkedList<string> _order = new();
    private readonly SemaphoreSlim _lanes = new(2);
    private readonly SemaphoreSlim _heavy = new(1);

    private static string KeyOf(string path)
    {
        try { return path + "|" + File.GetLastWriteTimeUtc(path).Ticks; }
        catch (IOException) { return path; }
    }

    public bool TryGet(string path, out ImageSource? image)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(KeyOf(path), out var hit))
            {
                _order.Remove(hit.Node);
                _order.AddFirst(hit.Node);
                image = hit.Image;
                return true;
            }
        }
        image = null;
        return false;
    }

    // Decodes a thumbnail, or returns the remembered one. Null when the picture cannot be read or the work was cancelled.
    public async Task<ImageSource?> GetAsync(string path, CancellationToken token)
    {
        if (TryGet(path, out var cached)) return cached;
        var heavy = ImageFormats.RouteOf(path) is DecodeRoute.Magick or DecodeRoute.Raw or DecodeRoute.WicThenMagick;
        try
        {
            await _lanes.WaitAsync(token);
            try
            {
                if (heavy) await _heavy.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var image = await Task.Run(() => ImageDecoder.DecodeThumbnail(path, Side, token), token);
                    if (image is not null) Remember(path, image);
                    return image;
                }
                finally { if (heavy) _heavy.Release(); }
            }
            finally { _lanes.Release(); }
        }
        catch (OperationCanceledException) { return null; }
    }

    private void Remember(string path, ImageSource image)
    {
        var key = KeyOf(path);
        lock (_cache)
        {
            if (_cache.ContainsKey(key)) return;
            var node = _order.AddFirst(key);
            _cache[key] = (image, node);
            while (_cache.Count > Capacity && _order.Last is { } oldest)
            {
                _cache.Remove(oldest.Value);
                _order.RemoveLast();
            }
        }
    }

    public void Clear()
    {
        lock (_cache)
        {
            _cache.Clear();
            _order.Clear();
        }
    }
}
