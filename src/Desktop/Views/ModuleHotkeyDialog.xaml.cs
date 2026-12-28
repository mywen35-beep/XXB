using System.Windows;
using System.Windows.Input;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal partial class ModuleHotkeyDialog : WorkbenchWindow
{
    private readonly Func<ModuleHotkey, string?> apply;
    private ModuleHotkey? selectedHotkey;

    public ModuleHotkeyDialog(string moduleName, ModuleHotkey? initial, Func<ModuleHotkey, string?> apply,
        string hotkeyLabel = "启停热键")
    {
        this.apply = apply;
        InitializeComponent();
        Title = moduleName + hotkeyLabel;
        HotkeyLabel.Content = hotkeyLabel;
        SetSelection(initial is { } hotkey && hotkey.IsSupported() ? hotkey : null);
    }

    private void CaptureKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab or Key.Enter or Key.Escape)
            return;

        e.Handled = true;
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        var hotkey = new ModuleHotkey(key, e.KeyboardDevice.Modifiers);
        if (hotkey.IsSupported())
            SetSelection(hotkey);
        else
            ShowError("无法使用此按键。");
    }

    internal void CaptureRegisteredHotkey(ModuleHotkey hotkey)
    {
        if (IsActive && HotkeyInput.IsKeyboardFocused)
            SetSelection(hotkey);
    }

    private void SetSelection(ModuleHotkey? hotkey)
    {
        selectedHotkey = hotkey;
        HotkeyInput.Text = hotkey?.ToString() ?? "未设置";
        ApplyButton.IsEnabled = hotkey is not null;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        if (selectedHotkey is not { } hotkey)
            return;

        if (apply(hotkey) is { } error)
            ShowError(error);
        else
            DialogResult = true;
    }

    private void ShowError(string error)
    {
        ErrorText.Text = error;
        ErrorText.Visibility = Visibility.Visible;
    }
}
