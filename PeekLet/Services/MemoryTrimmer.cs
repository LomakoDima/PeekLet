using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace PeekLet.Services;

// While the app waits in the background it should weigh as little as possible: after a preview closes, collect what it
// left behind and hand the pages back to Windows (they come back on demand when the next preview needs them).
internal static class MemoryTrimmer
{
    public static void Trim()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1); }
        catch (Exception exception) { Debug.WriteLine($"Working set not trimmed: {exception.Message}"); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
