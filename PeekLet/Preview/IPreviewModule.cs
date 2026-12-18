namespace PeekLet.Preview;

// One kind of preview (audio, images...). The app owns exactly one window per module; the hub makes sure at most one
// module is on screen at a time and routes files to the module that understands them.
internal interface IPreviewModule : IDisposable
{
    string Name { get; }

    // Extensions (with the dot) this module can show. Whether the machine can really decode one is the module's business.
    IReadOnlyCollection<string> Extensions { get; }

    bool IsOpen { get; }
    string? CurrentPath { get; }

    // Raised when the module's preview opens or closes.
    event Action<bool>? OpenChanged;

    // Starts previewing a file, or switches to it when this module's preview is already up. anchor is the Explorer
    // window the request came from (it decides the monitor and gets the focus back on close); timestamp starts the
    // latency clock.
    void Open(string path, IntPtr anchor, long timestamp);

    // restoreFocus: give the keyboard back to the Explorer window the preview came from. False when another preview
    // takes over at once.
    void Close(bool restoreFocus = true);
}
