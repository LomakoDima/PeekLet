using System.Diagnostics;
using System.IO;

namespace PeekLet;

// Timings and decisions, written to a file when PEEKLET_TRACE is set. Off, it costs one boolean check.
internal static class Diag
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("PEEKLET_TRACE");
    private static readonly object Lock = new();
    private static readonly long Start = Stopwatch.GetTimestamp();

    public static bool Enabled => !string.IsNullOrEmpty(Path);

    public static void Log(string message)
    {
        if (Path is null) return;
        var line = $"{Stopwatch.GetElapsedTime(Start).TotalMilliseconds,10:0.0} ms  [{Environment.CurrentManagedThreadId,2}] {message}{Environment.NewLine}";
        lock (Lock)
        {
            try { File.AppendAllText(Path, line); } catch (IOException) { }
        }
    }
}
