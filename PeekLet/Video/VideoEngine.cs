using System.Diagnostics;
using LibVLCSharp.Shared;

namespace PeekLet.Video;

// The one LibVLC instance of the app, created the first time a video is opened (loading LibVLC and its plugins costs
// time and memory that a user who only previews pictures and music should never pay), on a worker thread.
//
// Why LibVLC: it decodes everything the module claims (H.264, HEVC, VP8/9, AV1, MPEG-2/4, ProRes, WMV...) with D3D11 /
// DXVA hardware decoding and a software fallback, reads every container, brings audio tracks and embedded or external
// subtitles (SRT, ASS/SSA, WebVTT), and is LGPL, so it can ship with the app as separate DLLs. Its video is not shown
// in its own child window (that is what makes floating WPF panels, rounded corners and blur impossible over video —
// the "airspace" problem): VideoSurface takes the decoded frames into a WPF bitmap instead.
internal static class VideoEngine
{
    private static Task<LibVLC>? _instance;
    private static readonly object Gate = new();

    public static Task<LibVLC> GetAsync()
    {
        lock (Gate)
        {
            return _instance ??= Task.Run(() =>
            {
                var started = Stopwatch.GetTimestamp();
                Core.Initialize();
                var vlc = new LibVLC(
                    "--no-osd", "--no-video-title-show", "--no-snapshot-preview", "--no-stats", "--no-lua",
                    "--avcodec-hw=any", "--no-xlib", "--quiet-synchro",
                    // Subtitle type a little smaller than LibVLC's default, which is sized for a full-screen player, and
                    // lifted clear of the floating dock. LibVLC 3 takes the margin only for the whole instance, in frame
                    // pixels; frames are at most screen-sized, so a share of the screen height keeps them above the dock.
                    "--sub-text-scale=75", $"--sub-margin={SubtitleMargin()}");
                Diag.Log($"LibVLC {vlc.Version} ready in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
                return vlc;
            });
        }
    }

    private static int SubtitleMargin()
    {
        var screenHeight = GetSystemMetrics(1); // SM_CYSCREEN, device pixels (the app is per-monitor DPI aware)
        return (int)Math.Round(Math.Clamp(screenHeight, 720, 2160) * 0.105);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
