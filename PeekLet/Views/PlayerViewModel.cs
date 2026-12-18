using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PeekLet.Views;

// What the preview window shows, as plain properties the XAML binds to. The controller writes them; the window reads them.
public sealed class PlayerViewModel : INotifyPropertyChanged
{
    private string _title = "";
    private string _subtitle = "";
    private string _format = "";
    private string _currentTime = "0:00";
    private string _totalTime = "0:00";
    private string _message = "";
    private bool _isPlaying;
    private bool _canPrevious, _canNext, _canPlay;
    private double _volume = 0.8;
    private bool _isMuted;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get => _title; set => Set(ref _title, value); }
    public string Subtitle { get => _subtitle; set => Set(ref _subtitle, value); }
    public string Format { get => _format; set => Set(ref _format, value); }
    public string CurrentTime { get => _currentTime; set => Set(ref _currentTime, value); }
    public string TotalTime { get => _totalTime; set => Set(ref _totalTime, value); }

    // A problem with this file ("Windows has no FLAC decoder installed"), shown where the artist goes.
    public string Message
    {
        get => _message;
        set { if (Set(ref _message, value)) Raise(nameof(HasMessage)); }
    }
    public bool HasMessage => _message.Length > 0;

    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (Set(ref _isPlaying, value)) Raise(nameof(PlayPauseDescription)); }
    }

    public bool CanPrevious { get => _canPrevious; set => Set(ref _canPrevious, value); }
    public bool CanNext { get => _canNext; set => Set(ref _canNext, value); }
    public bool CanPlay { get => _canPlay; set => Set(ref _canPlay, value); }

    public string PlayPauseDescription => _isPlaying ? "Pause" : "Play";

    public double Volume
    {
        get => _volume;
        set
        {
            value = Math.Clamp(value, 0, 1);
            if (!Set(ref _volume, value)) return;
            if (value > 0 && _isMuted) IsMuted = false;
            Raise(nameof(VolumeIcon));
            Raise(nameof(VolumeDescription));
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (!Set(ref _isMuted, value)) return;
            Raise(nameof(VolumeIcon));
            Raise(nameof(VolumeDescription));
        }
    }

    // Segoe Fluent Icons: mute, then three steps of speaker.
    public string VolumeIcon => _isMuted || _volume <= 0 ? "" : _volume < 0.34 ? "" : _volume < 0.67 ? "" : "";
    public string VolumeDescription => _isMuted ? "Unmute" : $"Mute (volume {Math.Round(_volume * 100)} %)";

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
