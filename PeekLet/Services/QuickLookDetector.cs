using System.Diagnostics;

namespace PeekLet.Services;

// QuickLook (https://github.com/QL-Win/QuickLook) listens for Space in Explorer with a keyboard hook of its own, so with both
// running a Space press would open two previews. Whether it is running is looked up when a key arrives, and remembered for a
// few seconds so a burst of keys costs one lookup.
internal static class QuickLookDetector
{
    private static readonly TimeSpan Memory = TimeSpan.FromSeconds(3);
    private static long _checkedAt;
    private static bool _running;

    public static bool IsRunning
    {
        get
        {
            var now = Stopwatch.GetTimestamp();
            if (_checkedAt != 0 && Stopwatch.GetElapsedTime(_checkedAt, now) < Memory) return _running;
            try
            {
                var processes = Process.GetProcessesByName("QuickLook");
                _running = processes.Length > 0;
                foreach (var process in processes) process.Dispose();
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"QuickLook lookup failed: {exception.Message}");
                _running = false;
            }
            _checkedAt = now;
            return _running;
        }
    }
}
