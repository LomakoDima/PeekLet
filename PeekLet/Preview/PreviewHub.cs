using System.IO;
using PeekLet.Shell;

namespace PeekLet.Preview;

// Decides which module shows a file, and keeps modules from fighting over the screen: Space toggles whatever is open,
// and a file of another kind (arrow keys in Explorer, a drop, the command line) hands the screen over.
internal sealed class PreviewHub : IDisposable
{
    private readonly IReadOnlyList<IPreviewModule> _modules;

    public PreviewHub(IReadOnlyList<IPreviewModule> modules)
    {
        _modules = modules;
        foreach (var module in modules) module.OpenChanged += _ => OpenChanged?.Invoke(IsOpen);
    }

    public bool IsOpen => _modules.Any(module => module.IsOpen);

    // Raised with true while any module is showing something.
    public event Action<bool>? OpenChanged;

    public bool CanHandle(string? path) => ModuleFor(path) is not null;

    public IPreviewModule? ModuleFor(string? path)
        => string.IsNullOrEmpty(path) ? null : _modules.FirstOrDefault(module => module.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));

    // A keystroke in Explorer, already resolved to a file. Space (or the alternative key) toggles; arrows in Explorer
    // follow the selection, across modules.
    public void Handle(PreviewRequest request)
    {
        var open = _modules.FirstOrDefault(module => module.IsOpen);
        if (request.Trigger == PreviewTrigger.Navigation)
        {
            if (open is not null && request.Path is { } followed && !string.Equals(followed, open.CurrentPath, StringComparison.OrdinalIgnoreCase))
                Open(followed, request.Foreground, request.Timestamp);
            return;
        }
        if (open is not null)
        {
            open.Close();
            return;
        }
        if (request.Path is { } path) Open(path, request.Foreground, request.Timestamp);
    }

    // Shows a file in the module that understands it, closing another module's preview first (without taking the focus
    // back to Explorer, since a new preview is about to take it).
    public void Open(string path, IntPtr anchor, long timestamp)
    {
        var target = ModuleFor(path);
        if (target is null) return;
        foreach (var other in _modules)
            if (other != target && other.IsOpen) other.Close(restoreFocus: false);
        target.Open(path, anchor, timestamp);
    }

    public void Dispose()
    {
        foreach (var module in _modules) module.Dispose();
    }
}
