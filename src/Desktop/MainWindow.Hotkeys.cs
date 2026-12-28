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
    private readonly Dictionary<Guid, List<HotkeyRegistration>> houseFamilyHotkeys = [];
    private HotkeyRegistration? stopAllHotkey;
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

    private void OnStopAllHotkeyEditRequested(object? sender, EventArgs e)
    {
        if (DataContext is not WorkbenchViewModel viewModel)
            return;

        var dialog = new ModuleHotkeyDialog("停止全部模块", viewModel.Session.StopAllHotkey, ChangeStopAllHotkey, "热键")
        {
            Owner = this
        };
        hotkeyDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { hotkeyDialog = null; }
    }

    internal string? ChangeStopAllHotkey(ModuleHotkey hotkey)
    {
        if (hotkeySource is not { } source || DataContext is not WorkbenchViewModel viewModel)
            return "无法设置热键。";
        if (stopAllHotkey is { } current && current.Hotkey == hotkey)
            return null;
        if (!hotkey.IsSupported())
            return "无法使用此热键。";
        if (viewModel.Modules.Any(module => module.Hotkey is { } existing &&
                GetRegisteredHotkeys(module, existing).Contains(hotkey)))
            return "此热键已分配给另一个模块。";
        if (viewModel.HouseFamilyEntries.Any(entry => entry.Hotkey == hotkey))
            return "此热键已分配给传送自动化。";
        if (TryRegister(source.Handle, hotkey) is not { } replacement)
            return "此热键不可用或已被占用。";

        try
        {
            viewModel.Session.SetStopAllHotkey(hotkey);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UnregisterHotkeys(source.Handle, replacement);
            return "无法保存热键设置。";
        }

        if (stopAllHotkey is { } old)
            UnregisterHotKey(source.Handle, old.Id);
        stopAllHotkey = replacement[0];
        viewModel.RefreshStopAllHotkey(null);
        return null;
    }

    internal void EditHouseFamilyHotkey(Guid entryId)
    {
        if (DataContext is not WorkbenchViewModel viewModel)
            return;

        if (viewModel.HouseFamilyEntries.FirstOrDefault(candidate => candidate.Id == entryId) is not { } entry)
            return;

        var dialog = new ModuleHotkeyDialog(
            entry.DisplayLabel,
            entry.Hotkey,
            hotkey => ChangeHouseFamilyHotkey(entry.Id, hotkey))
        {
            Owner = this
        };
        hotkeyDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { hotkeyDialog = null; }
    }

    private string? ChangeHouseFamilyHotkey(Guid entryId, ModuleHotkey hotkey)
    {
        if (hotkeySource is not { } source || DataContext is not WorkbenchViewModel viewModel)
            return "无法设置热键。";
        if (!viewModel.CanSelectHouseFamily)
            return "请先停止当前传送操作。";
        if (!viewModel.HouseFamilyEntries.Any(entry => entry.Id == entryId))
            return "传送项目已不存在。";
        if (!hotkey.IsSupported())
            return "无法使用此热键。";
        if (hotkey == viewModel.Session.StopAllHotkey)
            return "此热键已分配给停止全部模块。";
        if (moduleHotkeys.Keys.Any(module => module.Hotkey is { } existing &&
                GetRegisteredHotkeys(module, existing).Contains(hotkey)))
            return "此热键已分配给另一个模块。";
        if (viewModel.HouseFamilyEntries.Any(entry =>
                entry.Id != entryId && entry.Hotkey == hotkey))
            return "此热键已分配给另一个传送项目。";

        var alreadyRegistered = houseFamilyHotkeys.TryGetValue(entryId, out var currentRegistrations) &&
                                currentRegistrations.Any(registration => registration.Hotkey == hotkey);
        var replacement = alreadyRegistered ? null : TryRegister(source.Handle, hotkey);
        if (!alreadyRegistered && replacement is null)
            return "此热键不可用或已被占用。";

        houseFamilyHotkeys.TryGetValue(entryId, out var previousRegistrations);
        if (replacement is not null)
            houseFamilyHotkeys[entryId] = replacement;

        try
        {
            viewModel.SaveHouseFamilyHotkey(entryId, hotkey);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (replacement is not null)
            {
                houseFamilyHotkeys.Remove(entryId);
                UnregisterHotkeys(source.Handle, replacement);
            }
            if (previousRegistrations is not null)
                houseFamilyHotkeys[entryId] = previousRegistrations;
            return "无法保存热键设置。";
        }

        if (replacement is not null)
        {
            if (previousRegistrations is not null)
                UnregisterHotkeys(source.Handle, previousRegistrations);
        }
        viewModel.SetHouseFamilyHotkeyError(entryId, null);
        return null;
    }

    private void OnHouseFamilyHotkeyEditRequested(object? sender, HouseFamilyHotkeyEditEventArgs e) =>
        EditHouseFamilyHotkey(e.EntryId);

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
            if (GetRegisteredHotkeys(module, value).Contains(viewModel.Session.StopAllHotkey))
                return "此热键已分配给停止全部模块。";
            if (GetRegisteredHotkeys(module, value)
                .Any(candidate => viewModel.HouseFamilyEntries.Any(entry => entry.Hotkey == candidate)))
                return "此热键已分配给传送自动化。";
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

        houseFamilyHotkeys.Clear();
        foreach (var entry in viewModel.HouseFamilyEntries)
            viewModel.SetHouseFamilyHotkeyError(entry.Id, null);
        RefreshHouseFamilyHotkeys(viewModel);
        if (ChangeStopAllHotkey(viewModel.Session.StopAllHotkey) is { } stopError)
            viewModel.RefreshStopAllHotkey(stopError);
    }

    internal void RefreshHouseFamilyHotkeys(WorkbenchViewModel viewModel)
    {
        if (hotkeySource is not { } source)
            return;

        var entries = viewModel.HouseFamilyEntries.ToDictionary(entry => entry.Id);
        foreach (var (entryId, registrations) in houseFamilyHotkeys.ToArray())
        {
            if (entries.TryGetValue(entryId, out var entry) &&
                registrations.Any(registration => registration.Hotkey == entry.Hotkey))
                continue;

            UnregisterHotkeys(source.Handle, registrations);
            houseFamilyHotkeys.Remove(entryId);
        }

        foreach (var entry in viewModel.HouseFamilyEntries)
        {
            if (entry.Hotkey is not { } hotkey)
            {
                viewModel.SetHouseFamilyHotkeyError(entry.Id, null);
                continue;
            }

            if (houseFamilyHotkeys.TryGetValue(entry.Id, out var current) &&
                current.Any(registration => registration.Hotkey == hotkey))
            {
                viewModel.SetHouseFamilyHotkeyError(entry.Id, null);
                continue;
            }

            if (stopAllHotkey?.Hotkey == hotkey)
            {
                viewModel.SetHouseFamilyHotkeyError(entry.Id, "此热键已分配给停止全部模块。");
                continue;
            }

            var conflictsWithModule = moduleHotkeys.Keys.Any(module => module.Hotkey is { } moduleHotkey &&
                GetRegisteredHotkeys(module, moduleHotkey).Contains(hotkey));
            var conflictsWithTransfer = houseFamilyHotkeys.Values
                .SelectMany(registrations => registrations)
                .Any(registration => registration.Hotkey == hotkey);
            if (conflictsWithModule || conflictsWithTransfer)
            {
                viewModel.SetHouseFamilyHotkeyError(entry.Id, "此热键已分配给另一个模块或传送项目。");
                continue;
            }

            if (hotkey.IsSupported() && TryRegister(source.Handle, hotkey) is { } registrations)
            {
                houseFamilyHotkeys.Add(entry.Id, registrations);
                viewModel.SetHouseFamilyHotkeyError(entry.Id, null);
            }
            else
            {
                viewModel.SetHouseFamilyHotkeyError(entry.Id, "此热键不可用或已被占用。");
            }
        }
    }

    private List<HotkeyRegistration>? TryRegister(nint window, ModuleRow module, ModuleHotkey hotkey)
        => TryRegister(window, hotkey, GetRegisteredHotkeys(module, hotkey));

    private List<HotkeyRegistration>? TryRegister(nint window, ModuleHotkey hotkey)
        => TryRegister(window, hotkey, [hotkey]);

    private List<HotkeyRegistration>? TryRegister(
        nint window,
        ModuleHotkey hotkey,
        IEnumerable<ModuleHotkey> hotkeysToRegister)
    {
        var registrations = new List<HotkeyRegistration>();
        foreach (var registeredHotkey in hotkeysToRegister)
        {
            do
            {
                nextHotkeyId = nextHotkeyId % 0xBFFF + 1;
            }
            while (stopAllHotkey?.Id == nextHotkeyId ||
                   moduleHotkeys.Values.SelectMany(entries => entries)
                       .Concat(houseFamilyHotkeys.Values.SelectMany(entries => entries))
                       .Any(entry => entry.Id == nextHotkeyId));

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

        if (stopAllHotkey is { } stop && stop.Id == id)
        {
            handled = true;
            if (DataContext is WorkbenchViewModel viewModel)
                viewModel.Session.StopAllFromHotkey();
            hotkeyDialog?.CaptureRegisteredHotkey(stop.Hotkey);
            return 0;
        }

        foreach (var (entryId, registrations) in houseFamilyHotkeys)
        {
            foreach (var registration in registrations)
            {
                if (registration.Id != id)
                    continue;

                handled = true;
                if (hotkeyDialog is { } dialog)
                    dialog.CaptureRegisteredHotkey(registration.Hotkey);
                else if (DataContext is WorkbenchViewModel viewModel)
                    viewModel.ToggleHouseFamilyAutomation(entryId);
                return 0;
            }
        }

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
        {
            if (stopAllHotkey is { } stop)
                UnregisterHotKey(source.Handle, stop.Id);
            foreach (var registration in moduleHotkeys.Values)
                UnregisterHotkeys(source.Handle, registration);
            foreach (var registration in houseFamilyHotkeys.Values)
                UnregisterHotkeys(source.Handle, registration);
        }
        stopAllHotkey = null;
        moduleHotkeys.Clear();
        houseFamilyHotkeys.Clear();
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
