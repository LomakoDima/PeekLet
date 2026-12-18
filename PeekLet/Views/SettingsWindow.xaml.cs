using System.Windows;
using System.Windows.Input;
using PeekLet.Controls;
using PeekLet.Services;

namespace PeekLet.Views;

public partial class SettingsWindow : Window
{
    private sealed record SpaceChoiceItem(SpaceMode Mode, string Label);

    private readonly AppSettings _settings;
    private bool _capturing;
    private bool _loading;

    public SettingsWindow(AppSettings settings, bool quickLookRunning)
    {
        InitializeComponent();
        _settings = settings;
        DataContext = settings;
        SourceInitialized += (_, _) => WindowBackdrop.TryApply(this, dark: true, mica: true);

        _loading = true;
        SpaceChoice.ItemsSource = new[]
        {
            new SpaceChoiceItem(SpaceMode.Auto, "Auto"), new SpaceChoiceItem(SpaceMode.Always, "Always"), new SpaceChoiceItem(SpaceMode.Off, "Off")
        };
        SpaceChoice.SelectedIndex = (int)settings.SpaceMode;
        AutostartSwitch.IsChecked = StartupRegistration.IsEnabled;
        _loading = false;
        ShowHotkey();
        QuickLookNote.Text = quickLookRunning
            ? "QuickLook is running: with Auto, Space opens its preview, and the alternative key opens this one."
            : "QuickLook isn't running, so Space opens this preview.";
        settings.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AppSettings.AlternativeHotkey)) ShowHotkey(); };
    }

    private void SpaceChoice_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading || SpaceChoice.SelectedItem is not SpaceChoiceItem item) return;
        _settings.SpaceMode = item.Mode;
    }

    private void Autostart_Click(object sender, RoutedEventArgs e)
    {
        var wanted = AutostartSwitch.IsChecked == true;
        if (!StartupRegistration.SetEnabled(wanted)) AutostartSwitch.IsChecked = StartupRegistration.IsEnabled; // refused: show the truth
    }

    // ---- the alternative key ------------------------------------------------------------------------------------------

    private void ShowHotkey()
    {
        if (_capturing) return;
        HotkeyButton.Content = _settings.AlternativeHotkey.Length == 0 ? "Off" : _settings.AlternativeHotkey;
        HotkeyClear.IsEnabled = _settings.AlternativeHotkey.Length > 0;
    }

    private void Hotkey_Click(object sender, RoutedEventArgs e)
    {
        _capturing = true;
        HotkeyButton.Content = "Press the keys…";
        HotkeyButton.Focus();
    }

    private void Hotkey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturing) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        if (key == Key.Escape)
        {
            EndCapture();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.None or Key.DeadCharProcessed or Key.ImeProcessed)
            return; // wait for the key itself

        var modifiers = HotkeyModifiers.None;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) modifiers |= HotkeyModifiers.Ctrl;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) modifiers |= HotkeyModifiers.Alt;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) modifiers |= HotkeyModifiers.Shift;
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) modifiers |= HotkeyModifiers.Win;

        var text = Hotkey.Format(key, modifiers);
        if (!Hotkey.TryParse(text, out _))
        {
            HotkeyButton.Content = "Needs Ctrl, Alt or Shift";
            return;
        }
        _settings.AlternativeHotkey = text;
        EndCapture();
    }

    private void Hotkey_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndCapture();

    private void EndCapture()
    {
        _capturing = false;
        ShowHotkey();
    }

    private void HotkeyClear_Click(object sender, RoutedEventArgs e) => _settings.AlternativeHotkey = "";

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
