using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;

namespace XXB.Desktop;

public partial class MainWindow
{
    private const int HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    private readonly Dictionary<ModuleRow, List<HotkeyRegistration>> moduleHotkeys = [];
    private HwndSource? hotkeySource;
    private int nextHotkeyId;
    private ModuleHotkeyDialog? hotkeyDialog;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        hotkeySource = (HwndSource)PresentationSource.FromVisual(this);
        hotkeySource.AddHook(HandleHotkey);
        if (DataContext is WorkbenchViewModel viewModel)
            RestoreModuleHotkeys(viewModel);
    }

    internal void EditModuleHotkey(ModuleRow module)
    {
        var dialog = new ModuleHotkeyDialog(module.Name, module.Hotkey, hotkey => ChangeModuleHotkey(module, hotkey))
        {
            Owner = this
        };
        hotkeyDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { hotkeyDialog = null; }
    }

    internal string? ChangeModuleHotkey(ModuleRow module, ModuleHotkey? hotkey)
    {
        if (hotkeySource is not { } source || DataContext is not WorkbenchViewModel viewModel ||
            !viewModel.Modules.Contains(module))
            return "无法设置热键。";

        List<HotkeyRegistration>? replacement = null;
        if (hotkey is { } value && (!moduleHotkeys.ContainsKey(module) || module.Hotkey != value))
        {
            if (!value.IsSupported())
                return "无法使用此热键。";
            if (viewModel.Modules.Any(other => other != module && other.Hotkey == value))
                return "此热键已分配给另一个模块。";
            replacement = TryRegister(source.Handle, module, value);
            if (replacement is null)
                return "此热键不可用或已被占用。";
        }

        try
        {
            module.SaveHotkey(hotkey);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (replacement is { } registrations)
                UnregisterHotkeys(source.Handle, registrations);
            return "无法保存热键设置。";
        }

        if (hotkey is null || replacement is not null)
        {
            if (moduleHotkeys.Remove(module, out var old))
                UnregisterHotkeys(source.Handle, old);
            if (replacement is { } registrations)
                moduleHotkeys.Add(module, registrations);
        }
        module.SetHotkeyError(null);
        return null;
    }

    private void RestoreModuleHotkeys(WorkbenchViewModel viewModel)
    {
        if (hotkeySource is not { } source)
            return;

        foreach (var module in viewModel.Modules)
        {
            module.SetHotkeyError(null);
            if (module.Hotkey is not { } hotkey)
                continue;

            if (hotkey.IsSupported() && TryRegister(source.Handle, module, hotkey) is { } registrations)
                moduleHotkeys.Add(module, registrations);
            else
                module.SetHotkeyError("此热键不可用或已被占用。");
        }
    }

    private List<HotkeyRegistration>? TryRegister(nint window, ModuleRow module, ModuleHotkey hotkey)
    {
        var registrations = new List<HotkeyRegistration>();
        foreach (var registeredHotkey in GetRegisteredHotkeys(module, hotkey))
        {
            do
            {
                nextHotkeyId = nextHotkeyId % 0xBFFF + 1;
            }
            while (moduleHotkeys.Values.SelectMany(entries => entries).Any(entry => entry.Id == nextHotkeyId));

            var virtualKey = KeyInterop.VirtualKeyFromKey(registeredHotkey.Key);
            if (!RegisterHotKey(window, nextHotkeyId, (uint)registeredHotkey.Modifiers | NoRepeat, (uint)virtualKey))
            {
                UnregisterHotkeys(window, registrations);
                return null;
            }

            registrations.Add(new HotkeyRegistration(nextHotkeyId, hotkey));
        }
        return registrations;
    }

    private static IEnumerable<ModuleHotkey> GetRegisteredHotkeys(ModuleRow module, ModuleHotkey hotkey)
    {
        yield return hotkey;
        if ((module.Id is ModuleId.Fishing or ModuleId.Recognition) &&
            !hotkey.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            yield return hotkey with { Modifiers = hotkey.Modifiers | ModifierKeys.Shift };
        }
    }

    private nint HandleHotkey(nint window, int message, nint id, nint data, ref bool handled)
    {
        if (message != HotkeyMessage)
            return 0;

        foreach (var (module, registrations) in moduleHotkeys)
        {
            foreach (var registration in registrations)
            {
                if (registration.Id != id)
                    continue;

                handled = true;
                if (hotkeyDialog is { } dialog)
                    dialog.CaptureRegisteredHotkey(registration.Hotkey);
                else
                    module.ToggleFromHotkey();
                return 0;
            }
        }
        return 0;
    }

    private static void UnregisterHotkeys(nint window, IEnumerable<HotkeyRegistration> registrations)
    {
        foreach (var registration in registrations)
            UnregisterHotKey(window, registration.Id);
    }

    private void UnregisterModuleHotkeys()
    {
        if (hotkeySource is { } source)
            foreach (var registration in moduleHotkeys.Values)
                UnregisterHotkeys(source.Handle, registration);
        moduleHotkeys.Clear();
    }

    private void ReleaseModuleHotkeys()
    {
        UnregisterModuleHotkeys();
        hotkeySource?.RemoveHook(HandleHotkey);
        hotkeySource = null;
    }

    private readonly record struct HotkeyRegistration(int Id, ModuleHotkey Hotkey);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
