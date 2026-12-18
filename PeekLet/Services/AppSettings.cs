using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeekLet.Services;

// Space is the natural key, but QuickLook owns it on many machines. Auto leaves Space alone while QuickLook is running.
public enum SpaceMode { Auto, Always, Off }

// Everything the user can change. Setters clamp or reject bad values, so a hand-edited or corrupt file can never put the
// app in an impossible state.
public sealed class AppSettings : INotifyPropertyChanged
{
    public const string DefaultHotkey = "Shift+Space";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private SpaceMode _spaceMode = SpaceMode.Auto;
    private string _alternativeHotkey = DefaultHotkey;
    private bool _autoPlay = true;
    private bool _liveVisualization;
    private bool _keepOnTop = true;
    private double _volume = 0.8;
    private bool _imagePinned;
    private bool _imageStripOpen;
    private bool _videoPinned;
    private double _videoVolume = 0.8;
    private bool _videoMuted;

    public event PropertyChangedEventHandler? PropertyChanged;

    public SpaceMode SpaceMode { get => _spaceMode; set => Set(ref _spaceMode, Enum.IsDefined(value) ? value : SpaceMode.Auto); }

    // "Shift+Space", "Ctrl+Alt+P"... empty turns the alternative key off.
    public string AlternativeHotkey
    {
        get => _alternativeHotkey;
        set => Set(ref _alternativeHotkey, Hotkey.TryParse(value, out _) || string.IsNullOrEmpty(value) ? value ?? "" : DefaultHotkey);
    }

    public bool AutoPlay { get => _autoPlay; set => Set(ref _autoPlay, value); }
    public bool LiveVisualization { get => _liveVisualization; set => Set(ref _liveVisualization, value); }
    public bool KeepOnTop { get => _keepOnTop; set => Set(ref _keepOnTop, value); }
    // Image viewer: stay above other windows, and the strip of neighbouring pictures. Both follow the buttons in the window.
    public bool ImagePinned { get => _imagePinned; set => Set(ref _imagePinned, value); }
    public bool ImageStripOpen { get => _imageStripOpen; set => Set(ref _imageStripOpen, value); }
    // Video viewer: stay above other windows, and its own volume (videos are often louder or quieter than music).
    public bool VideoPinned { get => _videoPinned; set => Set(ref _videoPinned, value); }
    public double VideoVolume { get => _videoVolume; set => Set(ref _videoVolume, double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.8); }
    public bool VideoMuted { get => _videoMuted; set => Set(ref _videoMuted, value); }
    public double Volume { get => _volume; set => Set(ref _volume, double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.8); }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public static string PathForProfile(string? profile)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PeekLet");
        return Path.Combine(folder, string.IsNullOrWhiteSpace(profile) ? "settings.json" : $"settings.{profile}.json");
    }

    public static AppSettings Load(string path)
    {
        var settings = new AppSettings();
        try
        {
            if (!File.Exists(path)) return settings;
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            if (loaded is null) return settings;
            // Through the setters, so bad values are repaired instead of trusted.
            settings.SpaceMode = loaded.SpaceMode;
            settings.AlternativeHotkey = loaded.AlternativeHotkey;
            settings.AutoPlay = loaded.AutoPlay;
            settings.LiveVisualization = loaded.LiveVisualization;
            settings.KeepOnTop = loaded.KeepOnTop;
            settings.Volume = loaded.Volume;
            settings.ImagePinned = loaded.ImagePinned;
            settings.ImageStripOpen = loaded.ImageStripOpen;
            settings.VideoPinned = loaded.VideoPinned;
            settings.VideoVolume = loaded.VideoVolume;
            settings.VideoMuted = loaded.VideoMuted;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Settings unreadable, using defaults: {exception.Message}");
        }
        return settings;
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Settings not saved: {exception.Message}");
        }
    }
}
