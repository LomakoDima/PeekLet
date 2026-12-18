using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using PeekLet.Audio;
using PeekLet.Images;
using PeekLet.Preview;
using PeekLet.Services;
using PeekLet.Shell;
using PeekLet.Views;

namespace PeekLet;

public partial class App : Application
{
    private const string SettingsCommand = "peeklet:settings";

    private Mutex? _instance;
    private AppSettings? _settings;
    private string _settingsPath = "";
    private DispatcherTimer? _saveTimer;
    private PreviewWindow? _window;
    private ImageWindow? _imageWindow;
    private PreviewController? _audio;
    private ImagePreviewController? _images;
    private VideoWindow? _videoWindow;
    private VideoPreviewController? _videos;
    private PreviewHub? _hub;
    private TrayHost? _tray;
    private KeyboardHook? _hook;
    private ShellWatcher? _watcher;
    private SettingsWindow? _settingsWindow;

    // "--profile name": separate settings, a separate "already running" lock and a separate startup entry, for running
    // copies side by side and for tests.
    public static string? ProfileName { get; private set; }

    // True once the app is on its way out; the preview window only hides itself until then.
    internal bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var started = Stopwatch.GetTimestamp();
        ProfileName = ParseValue(e.Args, "--profile");
        var suffix = string.IsNullOrWhiteSpace(ProfileName) ? "" : "." + ProfileName;
        var windowName = "PeekLet.Message" + suffix;
        var pathArgument = e.Args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal) && PreviewFormats.IsSupported(arg) && File.Exists(arg));
        pathArgument = pathArgument is null ? null : Path.GetFullPath(pathArgument);

        // A second launch hands its request to the first one (a file to preview, or just "show yourself") and leaves.
        _instance = new Mutex(true, @"Local\PeekLet.SingleInstance" + suffix, out var first);
        if (!first)
        {
            SendToRunningInstance(windowName, pathArgument ?? SettingsCommand);
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }

        base.OnStartup(e);
        _settingsPath = AppSettings.PathForProfile(ProfileName);
        _settings = AppSettings.Load(_settingsPath);
        _settings.PropertyChanged += (_, _) => ScheduleSave();

        _window = new PreviewWindow();
        _imageWindow = new ImageWindow();
        _audio = new PreviewController(_window, _settings);
        _images = new ImagePreviewController(_imageWindow, _settings);
        _videoWindow = new VideoWindow();
        _videos = new VideoPreviewController(_videoWindow, _settings);
        _hub = new PreviewHub([_audio, _images, _videos]);
        _audio.FileDropped += path => _hub.Open(path, IntPtr.Zero, Stopwatch.GetTimestamp());
        _images.FileDropped += path => _hub.Open(path, IntPtr.Zero, Stopwatch.GetTimestamp());
        _videos.FileDropped += path => _hub.Open(path, IntPtr.Zero, Stopwatch.GetTimestamp());

        _tray = new TrayHost(windowName, "PeekLet");
        _tray.AutostartState = () => StartupRegistration.IsEnabled;
        _tray.OpenFileRequested += OpenFileFromDialog;
        _tray.SettingsRequested += ShowSettings;
        _tray.AutostartToggled += () => StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled);
        _tray.ExitRequested += ExitApp;
        var trayMenu = new TrayMenu { AutostartState = () => StartupRegistration.IsEnabled };
        trayMenu.OpenFile += OpenFileFromDialog;
        trayMenu.Settings += ShowSettings;
        trayMenu.Autostart += () => StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled);
        trayMenu.Exit += ExitApp;
        _tray.CustomMenu = trayMenu.Show;
        _tray.PathReceived += OnPathReceived;
        _tray.Show();

        _hook = new KeyboardHook();
        ApplyHookSettings();
        _settings.PropertyChanged += (_, _) => ApplyHookSettings();
        _hub.OpenChanged += open => _hook.NavigationEnabled = open;
        _hook.Start();
        _watcher = new ShellWatcher(_hook,
            request => Dispatcher.BeginInvoke(DispatcherPriority.Send, () => _hub.Handle(request)),
            trigger => trigger != PreviewTrigger.Space || WantsSpace(),
            path => _hub.CanHandle(path));

        // Warm everything the first preview would otherwise pay for, once the app is up and the user isn't waiting.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _window.WarmUp();
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => _imageWindow.WarmUp());
            // Only the window is warmed: LibVLC itself loads with the first video, so it costs nothing until then.
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => _videoWindow.WarmUp());
            Task.Run(async () =>
            {
                TrackInfoLoader.WarmUp();
                ImageDecoder.WarmUp();
                AudioPlayer.WarmUp();
                await Task.Delay(1500);
                MemoryTrimmer.Trim(); // the warm-up is compiled and cached now; give back what it only needed to get there
            });
            Diag.Log($"startup {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
        });

        if (pathArgument is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _hub.Open(pathArgument, IntPtr.Zero, Stopwatch.GetTimestamp()));
        else if (!e.Args.Contains(StartupRegistration.AutostartArgument, StringComparer.OrdinalIgnoreCase) && e.Args.Contains("--settings", StringComparer.OrdinalIgnoreCase))
            ShowSettings();
    }

    private static void SendToRunningInstance(string windowName, string payload)
    {
        // The first instance may still be starting: give it a moment to open its message window.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (TrayHost.SendPath(windowName, payload)) return;
            Thread.Sleep(150);
        }
    }

    private void OnPathReceived(string text)
    {
        if (text == SettingsCommand) ShowSettings();
        else if (PreviewFormats.IsSupported(text) && File.Exists(text)) _hub?.Open(text, IntPtr.Zero, Stopwatch.GetTimestamp());
    }

    private bool WantsSpace() => _settings!.SpaceMode switch
    {
        SpaceMode.Always => true,
        SpaceMode.Auto => !QuickLookDetector.IsRunning,
        _ => false
    };

    private void ApplyHookSettings()
    {
        if (_hook is null || _settings is null) return;
        _hook.SpaceEnabled = _settings.SpaceMode != SpaceMode.Off;
        _hook.Alternative = Hotkey.TryParse(_settings.AlternativeHotkey, out var hotkey) ? hotkey : null;
    }

    private void OpenFileFromDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = PreviewFormats.DialogFilter, Title = "Open file" };
        if (dialog.ShowDialog() == true) _hub?.Open(dialog.FileName, IntPtr.Zero, Stopwatch.GetTimestamp());
    }

    private void ShowSettings()
    {
        if (_settings is null) return;
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_settings, QuickLookDetector.IsRunning);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
        _settingsWindow.Activate();
    }

    // Settings are written a moment after the last change, so dragging a slider doesn't hit the disk on every step.
    private void ScheduleSave()
    {
        _saveTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick -= SaveNow;
        _saveTimer.Tick += SaveNow;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow(object? sender, EventArgs e)
    {
        _saveTimer?.Stop();
        _settings?.Save(_settingsPath);
    }

    private void ExitApp()
    {
        IsExiting = true;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        _saveTimer?.Stop();
        _settings?.Save(_settingsPath);
        _hook?.Dispose();
        _watcher?.Dispose();
        _hub?.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private static string? ParseValue(string[] args, string name)
    {
        var index = Array.FindIndex(args, arg => arg.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index < 0 || index + 1 >= args.Length ? null : args[index + 1];
    }
}
