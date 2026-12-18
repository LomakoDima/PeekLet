using System.Diagnostics;
using System.Threading.Channels;

namespace PeekLet.Shell;

// What the user asked for with a keystroke in Explorer, once the shell has been asked what is selected.
internal readonly record struct PreviewRequest(PreviewTrigger Trigger, string? Path, IntPtr Foreground, long Timestamp);

// Reads the keyboard hook's events on a COM-friendly thread of its own, checks that the key was meant for the file list
// (not a rename box or the search field) and that a previewable file is selected, and reports. Exactly one request is
// examined at a time, and only the newest of a burst (held arrow key) is kept.
internal sealed class ShellWatcher : IDisposable
{
    private readonly ChannelReader<TriggerEvent> _events;
    private readonly Thread _thread;
    private readonly Action<PreviewRequest> _onRequest;
    private readonly Func<PreviewTrigger, bool> _isWanted;
    private readonly Func<string, bool> _canPreview;

    // isWanted: settings and conflicts (QuickLook) decide, per kind of key, whether it should open a preview at all.
    public ShellWatcher(KeyboardHook hook, Action<PreviewRequest> onRequest, Func<PreviewTrigger, bool> isWanted, Func<string, bool> canPreview)
    {
        _events = hook.Events;
        _onRequest = onRequest;
        _isWanted = isWanted;
        _canPreview = canPreview;
        _thread = new Thread(Run) { IsBackground = true, Name = "PeekLet shell watcher" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Run()
    {
        // The DLR and the COM proxies take a moment on first use; pay for it now, not on the first keypress.
        try { ExplorerSelection.WarmUp(); } catch { /* warm-up only */ }

        var reader = _events;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var trigger))
            {
                // A held arrow key or a burst of presses: only the last one is worth examining.
                while (trigger.Trigger == PreviewTrigger.Navigation && reader.TryPeek(out var next) && next.Trigger == PreviewTrigger.Navigation)
                    reader.TryRead(out trigger);
                try { Handle(trigger); }
                catch (Exception exception) { Debug.WriteLine($"Shell watcher: {exception}"); }
            }
        }
    }

    private void Handle(TriggerEvent trigger)
    {
        var foreground = trigger.Foreground;
        if (Native.GetForegroundWindow() != foreground) return; // the key went elsewhere in the meantime

        if (!_isWanted(trigger.Trigger))
        {
            Diag.Log($"key {trigger.Trigger} ignored by settings or QuickLook");
            return;
        }
        var onList = ExplorerSelection.IsFileListFocused(foreground, out var focusClass);
        Diag.Log($"key {trigger.Trigger} focus='{focusClass}' list={onList}");
        if (!onList) return;

        // Arrow keys in Explorer change the selection after the key is processed.
        if (trigger.Trigger == PreviewTrigger.Navigation) Thread.Sleep(90);
        var path = ExplorerSelection.GetSelectedFile(foreground, _canPreview);
        Diag.Log($"selection '{path}' +{Stopwatch.GetElapsedTime(trigger.Timestamp).TotalMilliseconds:0.0} ms");
        if (path is null && trigger.Trigger == PreviewTrigger.Navigation) return;
        _onRequest(new PreviewRequest(trigger.Trigger, path, foreground, trigger.Timestamp));
    }

    public void Dispose()
    {
        // The reader completes when the hook is disposed; the thread then ends on its own.
    }
}
