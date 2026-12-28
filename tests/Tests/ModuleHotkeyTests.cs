using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Capture;
using XXB.Windows.Input;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestStopAllHotkey()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"stop-all-hotkey-test-{Guid.NewGuid():N}");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Load the workbench resources without invoking XXB's single-instance startup.
        foreach (var dictionary in new[]
        {
            "Themes/Workbench", "Themes/Inputs", "Themes/Windows",
            "Views/RunView", "Views/FishingView", "Views/RecognitionView", "Views/WoodView",
            "Views/FriendlyDailyView", "Views/AuxiliaryCalibrationView", "Views/FlowerHybridizationView",
            "Views/ChildControlView", "Views/DesktopTwinView", "Views/GameOverlayView", "Views/DebugView", "Views/SettingsView"
        })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/XXB;component/{dictionary}.xaml")
            });
        }
        var store = new PortableStore(root);
        var defaultKey = new ModuleHotkey(Key.K, ModifierKeys.Alt);
        var newKey = new ModuleHotkey(Key.F23, ModifierKeys.Shift);
        var occupiedKey = new ModuleHotkey(Key.F22, ModifierKeys.None);
        var transferKey = new ModuleHotkey(Key.F21, ModifierKeys.None);
        var target = new WindowIdentity("", $"{Guid.NewGuid():N}.exe", "");
        store.Write("config/settings.json", new { Target = target, CaptureMethod = ScreenshotMethod.PrintWindow });

        MainWindow Open(WorkbenchViewModel model)
        {
            var window = new MainWindow { DataContext = model, ShowActivated = false, ShowInTaskbar = false };
            app.MainWindow = window;
            window.Show();
            window.Hide();
            return window;
        }

        try
        {
            var legacy = new PreviewSession();
            legacy.SetModuleHotkey(ModuleId.Fishing, defaultKey);
            var legacyModel = new WorkbenchViewModel(legacy);
            var legacyWindow = Open(legacyModel);
            Check(legacyModel.StopAllHotkeyError is not null && legacyModel.Fishing.HotkeyError is null,
                "the stop default does not replace a pre-existing module hotkey");
            legacyWindow.Close();

            var foregroundAttempts = 0;
            using (var session = new WorkingSession(store, maintainGameForeground: _ =>
            {
                foregroundAttempts++;
                return GameWindowForegroundResult.ForegroundOrRequested;
            }))
            {
                var model = new WorkbenchViewModel(session);
                model.Navigate.Execute("Settings");
                var window = Open(model);
                using var outside = new HwndSource(new HwndSourceParameters("XXB stop-all hotkey test"));
                try
                {
                    Check(session.StopAllHotkey == defaultKey && model.StopAllHotkeyLabel == "Alt+K" &&
                        model.StopAllHotkeyError is null && !Reserve(outside, 1, defaultKey),
                        "old settings register Alt+K by default");
                    var edit = FindVisual<Button>(window, item =>
                        AutomationProperties.GetAutomationId(item) == "EditStopAllHotkey");
                    Check(edit?.Content is "Alt+K" && edit.Command == model.EditStopAllHotkey,
                        "the Settings page presents the active shortcut and its edit action");
                    Check(window.ChangeModuleHotkey(model.Fishing, defaultKey) is not null,
                        "the module editor cannot take the stop shortcut");

                    var fishingKey = new ModuleHotkey(Key.F24, ModifierKeys.Alt);
                    Check(window.ChangeModuleHotkey(model.Fishing, fishingKey) is null &&
                        window.ChangeStopAllHotkey(fishingKey with { Modifiers = ModifierKeys.Alt | ModifierKeys.Shift }) is not null,
                        "the stop editor detects a module's implicit Shift binding");
                    var entry = session.SelectedHouseFamilyEntry!;
                    session.SetHouseFamilyEntryHotkey(entry.Id, transferKey);
                    window.RefreshHouseFamilyHotkeys(model);
                    Check(window.ChangeStopAllHotkey(transferKey) is not null,
                        "the stop editor detects a transfer binding");
                    Check(Reserve(outside, 2, occupiedKey) && window.ChangeStopAllHotkey(occupiedKey) is not null &&
                        session.StopAllHotkey == defaultKey && !Reserve(outside, 3, defaultKey),
                        "OS-level conflicts preserve the active registration and setting");

                    session.SetFishingOptions(session.FishingOptions with
                    {
                        Cast = false, Reel = false, AutoFind = false, AutoPatrol = false,
                        Recognition = false, Stamina = false, MonthlyCard = false, FootprintClaimEnabled = false
                    });
                    session.SetKeepGameForeground(true);
                    session.SetModuleRunning(ModuleId.Fishing, true);
                    Check(session.GetModule(ModuleId.Fishing).IsRunning && foregroundAttempts == 1,
                        "the active module starts foreground maintenance");
                    DispatchStop(window);
                    Check(PumpUntil(() => !session.GetModule(ModuleId.Fishing).IsRunning, 2_000),
                        "WM_HOTKEY stops an active module with a hidden workbench");
                    var stoppedAt = foregroundAttempts;
                    Check(!PumpUntil(() => foregroundAttempts > stoppedAt, 650) && session.KeepGameForeground,
                        "the hotkey stops foreground maintenance without disabling its preference");

                    session.StartHouseFamilyAutomation();
                    Check(session.HouseFamilyAutomationRunning && foregroundAttempts == stoppedAt + 1,
                        "household automation starts foreground maintenance");
                    DispatchStop(window);
                    Check(PumpUntil(() => !session.HouseFamilyAutomationRunning, 2_000),
                        "the same hotkey cancels household automation");

                    session.SetInference(InferenceTask.Detection, new InferenceOptions(Backend.CPU, 50, "missing.onnx"));
                    session.SetCalibration(true);
                    Check(session.CalibrationRunning, "the calibration is active");
                    DispatchStop(window);
                    Check(PumpUntil(() => !session.CalibrationRunning, 2_000), "the same hotkey stops calibration");

                    session.SetFriendlyDailyNeighbors([new("热贝尔", Chat: true)]);
                    session.SetModuleRunning(ModuleId.FriendlyDaily, true);
                    Check(session.GetModule(ModuleId.FriendlyDaily).IsRunning, "the friendly daily module is active");
                    var reportOpened = false;
                    var reportWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                    reportWatch.Tick += (_, _) =>
                    {
                        foreach (var report in app.Windows.OfType<FriendlyDailyResultsDialog>().ToArray())
                        {
                            reportOpened = true;
                            report.Close();
                        }
                    };
                    reportWatch.Start();
                    try
                    {
                        DispatchStop(window);
                        Check(PumpUntil(() => !session.GetModule(ModuleId.FriendlyDaily).IsRunning, 2_000),
                            "the hotkey cancels friendly daily");
                        Check(!PumpUntil(() => reportOpened, 150), "the hotkey does not open a modal run report");
                    }
                    finally
                    {
                        reportWatch.Stop();
                    }

                    Check(window.ChangeStopAllHotkey(newKey) is null && model.StopAllHotkeyLabel == newKey.ToString() &&
                        Reserve(outside, 4, defaultKey) && !Reserve(outside, 5, newKey),
                        "rebinding releases the default, refreshes the settings label, and registers the replacement");
                    Check(window.ChangeModuleHotkey(model.Recognition, newKey with { Modifiers = ModifierKeys.None }) is not null,
                        "a module cannot indirectly take the stop shortcut through its Shift variant");
                }
                finally
                {
                    window.Close();
                }
                Check(Reserve(outside, 6, newKey), "closing the workbench releases the stop hotkey");
            }

            using var restored = new WorkingSession(store);
            var restoredModel = new WorkbenchViewModel(restored);
            var restoredWindow = Open(restoredModel);
            try
            {
                Check(restored.StopAllHotkey == newKey && restoredModel.StopAllHotkeyError is null,
                    "the custom stop shortcut survives restart and registers again");
            }
            finally
            {
                restoredWindow.Close();
            }
            Console.WriteLine("PASS global stop hotkey default, conflicts, dispatch and persistence");
        }
        finally
        {
            app.Shutdown();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        static bool Reserve(HwndSource window, int id, ModuleHotkey shortcut) =>
            ReserveTestHotkey(window.Handle, id, (uint)shortcut.Modifiers, (uint)KeyInterop.VirtualKeyFromKey(shortcut.Key));

        static void DispatchStop(MainWindow window)
        {
            // Drive WPF's native message hook without relying on keyboard focus in CI.
            var registration = typeof(MainWindow).GetField("stopAllHotkey", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window) ?? throw new InvalidOperationException("The stop hotkey is not registered.");
            var id = (int)registration.GetType().GetProperty("Id")!.GetValue(registration)!;
            SendTestHotkeyMessage(new WindowInteropHelper(window).Handle, 0x0312, id, 0);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendTestHotkeyMessage(nint window, uint message, nint id, nint data);

    private static void TestModuleHotkeys()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"module-hotkey-test-{Guid.NewGuid():N}");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var fishing = new ModuleHotkey(Key.D1, ModifierKeys.Alt);
        var recognition = new ModuleHotkey(Key.F21, ModifierKeys.None);
        var occupied = new ModuleHotkey(Key.F22, ModifierKeys.None);
        var store = new PortableStore(root);

        try
        {
            using (var session = new WorkingSession(store))
            {
                var viewModel = new WorkbenchViewModel(session);
                var window = new MainWindow { DataContext = viewModel, Width = 730, Height = 505 };
                app.MainWindow = window;
                window.Show();
                window.UpdateLayout();
                var details = FindVisual<Border>(window, item => AutomationProperties.GetAutomationId(item) == "ModuleDetailPane")!;
                var edit = FindVisual<Button>(details, item => AutomationProperties.GetAutomationId(item) == "EditModuleHotkey")!;
                var clear = FindVisual<Button>(details, item => AutomationProperties.GetAutomationId(item) == "ClearModuleHotkey")!;
                var moduleList = FindVisual<ListBox>(window, item => AutomationProperties.GetName(item) == "模块清单")!;
                var fishingName = FindVisual<TextBlock>(moduleList, item => item.Text == "钓鱼");
                var recognitionName = FindVisual<TextBlock>(moduleList, item => item.Text == "获取统计");
                var woodName = FindVisual<TextBlock>(moduleList, item => item.Text == "砍树");
                var detailRows = (StackPanel)details.Child;

                Check(viewModel.Modules.All(module => module.Hotkey is null) && !clear.IsEnabled &&
                    fishingName is not null && woodName is not null && recognitionName is null,
                    "the module list keeps fishing and wood while statistics is hidden");
                Check(detailRows.Children[0] is ModuleHotkeyEditor &&
                    FindVisual<ComboBox>(details, item => AutomationProperties.GetName(item) == "钓鱼模板") is { IsVisible: true } &&
                    FindVisual<TextBlock>(details, item => item.Text is "找鱼推理设备和模型" or "寻路推理设备和模型") is null,
                    "fishing details put the hotkey first and retain the template without inference summaries");
                Check(FindVisual<Button>(details, item => item.Content is "打开钓鱼参数" or "打开获取统计") is null,
                    "fishing details omit the old page link");

                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var dialog = app.Windows.OfType<ModuleHotkeyDialog>().Single();
                    try
                    {
                        var input = (TextBox)dialog.FindName("HotkeyInput");
                        var apply = (Button)dialog.FindName("ApplyButton");
                        Check(!apply.IsEnabled && input.IsReadOnly && input.Focus(),
                            "the editor requires a captured shortcut before applying");

                        PressTestKey(Key.D);
                        Check(PumpUntil(() => input.Text == "D", 1000) && apply.IsEnabled,
                            "an unmodified letter can be captured");
                        PressTestKey(Key.D1);
                        Check(PumpUntil(() => input.Text == "1", 1000),
                            "an unmodified digit can be captured");
                        PressTestKey(Key.D, Key.LeftCtrl);
                        Check(PumpUntil(() => input.Text == "Ctrl+D", 1000),
                            "pressing Ctrl+D displays the shortcut and enables Apply");
                        PressTestKey(Key.D, Key.LeftAlt);
                        Check(PumpUntil(() => input.Text == "Alt+D", 1000),
                            "pressing Alt+D captures the WPF system key");
                        PressTestKey(recognition.Key);
                        Check(PumpUntil(() => input.Text == recognition.ToString(), 1000),
                            "an unmodified function key can be captured");
                        PressTestKey(fishing.Key, Key.LeftAlt);
                        Check(PumpUntil(() => input.Text == fishing.ToString(), 1000) && viewModel.Fishing.Hotkey is null,
                            "pressing Alt+1 displays the shortcut without saving until confirmation");
                        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally
                    {
                        if (dialog.IsVisible)
                            dialog.Close();
                    }
                });
                edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(viewModel.Fishing.Hotkey == fishing && clear.IsEnabled, "the dialog sets the fishing hotkey");
                Check(fishingName?.Text == $"钓鱼（{fishing}）", "saving the fishing shortcut updates its module name");

                viewModel.SelectedModule = viewModel.Recognition;
                window.UpdateLayout();
                Check(detailRows.Children[0] is ModuleHotkeyEditor && edit.IsVisible && !clear.IsEnabled &&
                    FindVisual<Button>(details, item => item.Content is "打开钓鱼参数" or "打开获取统计") is null,
                    "statistics details put their hotkey editor first instead of showing the old page link");
                Check(window.ChangeModuleHotkey(viewModel.Recognition, recognition) is null,
                    "the hidden statistics module can still register its hotkey");
                Check(recognitionName is null && viewModel.Recognition.Hotkey == recognition,
                    "the statistics shortcut is saved without adding a module row");

                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var dialog = app.Windows.OfType<ModuleHotkeyDialog>().Single();
                    try
                    {
                        var input = (TextBox)dialog.FindName("HotkeyInput");
                        var apply = (Button)dialog.FindName("ApplyButton");
                        var error = (TextBlock)dialog.FindName("ErrorText");
                        Check(input.Text == recognition.ToString() && input.Focus(),
                            "the editor displays the stored shortcut");
                        PressTestKey(fishing.Key, Key.LeftAlt);
                        Check(PumpUntil(() => input.Text == fishing.ToString(), 1000) && !viewModel.Fishing.IsRunning,
                            "a registered shortcut goes to the input instead of toggling its module");
                        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(error.IsVisible && viewModel.Recognition.Hotkey == recognition,
                            "a duplicate shortcut keeps the current statistics binding");

                        PressTestKey(Key.D, Key.LeftCtrl);
                        Check(PumpUntil(() => input.Text == "Ctrl+D", 1000), "a new shortcut can replace the rejected capture");
                        PressTestKey(Key.Escape);
                        Check(PumpUntil(() => !dialog.IsVisible, 1000), "Escape cancels editing from the input");
                    }
                    finally
                    {
                        if (dialog.IsVisible)
                            dialog.Close();
                    }
                });
                edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(viewModel.Recognition.Hotkey == recognition, "canceling does not save the captured shortcut");

                using var outside = new HwndSource(new HwndSourceParameters("XXB hotkey conflict test"));
                Check(ReserveTestHotkey(outside.Handle, 1, 0, (uint)KeyInterop.VirtualKeyFromKey(occupied.Key)),
                    "a separate window reserves the conflict test key");
                Check(window.ChangeModuleHotkey(viewModel.Recognition, occupied) is not null && viewModel.Recognition.Hotkey == recognition,
                    "an OS-level conflict keeps the current binding");
                window.Close();
            }

            using (var restored = new WorkingSession(store))
            {
                Check(restored.GetModuleHotkey(ModuleId.Fishing) == fishing &&
                    restored.GetModuleHotkey(ModuleId.Recognition) == recognition, "both bindings survive restart");
                var session = new PreviewSession();
                session.SetModuleHotkey(ModuleId.Fishing, restored.GetModuleHotkey(ModuleId.Fishing));
                session.SetModuleHotkey(ModuleId.Recognition, restored.GetModuleHotkey(ModuleId.Recognition));
                var viewModel = new WorkbenchViewModel(session);
                var window = new MainWindow { DataContext = viewModel };
                app.MainWindow = window;
                window.Show();
                var target = new Window { Title = "XXB hotkey test target", Width = 220, Height = 120, ShowInTaskbar = false };
                target.Show();
                target.Activate();
                Check(PumpUntil(() => ForegroundTestWindow() == new WindowInteropHelper(target).Handle, 1000),
                    "a different window is foreground for the global hotkey test");
                PressTestKey(fishing.Key, Key.LeftAlt);
                Check(PumpUntil(() => viewModel.Fishing.IsRunning, 1000) && !viewModel.Recognition.IsRunning,
                    "the fishing hotkey starts only fishing with the main app in the background");
                PressTestKey(recognition.Key);
                Check(PumpUntil(() => viewModel.Recognition.IsRunning, 1000), "the statistics hotkey starts statistics");
                PressTestKey(fishing.Key, Key.LeftAlt, Key.LeftShift);
                PressTestKey(recognition.Key);
                Check(PumpUntil(() => !viewModel.Fishing.IsRunning && !viewModel.Recognition.IsRunning, 1000),
                    "holding Shift while the fishing hotkey is pressed still stops the running module");
                target.Close();
                window.Close();
            }

            using (var session = new WorkingSession(store))
            {
                var viewModel = new WorkbenchViewModel(session);
                var window = new MainWindow { DataContext = viewModel };
                app.MainWindow = window;
                window.Show();
                window.UpdateLayout();
                var clear = FindVisual<Button>(window, item => AutomationProperties.GetAutomationId(item) == "ClearModuleHotkey")!;
                var moduleList = FindVisual<ListBox>(window, item => AutomationProperties.GetName(item) == "模块清单")!;
                var fishingName = FindVisual<TextBlock>(moduleList, item => item.Text == $"钓鱼（{fishing}）");
                Check(fishingName is not null, "a saved shortcut is shown when the module list is opened");
                clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(fishingName?.Text == "钓鱼", "clearing a shortcut removes the suffix without renaming the module");
                using var outside = new HwndSource(new HwndSourceParameters("XXB cleared hotkey test"));
                Check(!clear.IsEnabled &&
                    ReserveTestHotkey(outside.Handle, 1, (uint)fishing.Modifiers, (uint)KeyInterop.VirtualKeyFromKey(fishing.Key)),
                    "clearing the fishing binding releases its global hotkey");
                window.Close();
            }

            using var cleared = new WorkingSession(store);
            Check(cleared.GetModuleHotkey(ModuleId.Fishing) is null && cleared.GetModuleHotkey(ModuleId.Recognition) == recognition,
                "clearing one binding persists without clearing the other");
            Console.WriteLine("PASS module hotkey editor, native conflicts, background toggling, clearing and persistence");
        }
        finally
        {
            app.Shutdown();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void PressTestKey(Key key, params Key[] modifiers)
    {
        foreach (var modifier in modifiers)
            EmitTestKey((byte)KeyInterop.VirtualKeyFromKey(modifier), 0, 0, 0);
        var code = (byte)KeyInterop.VirtualKeyFromKey(key);
        EmitTestKey(code, 0, 0, 0);
        EmitTestKey(code, 0, 2, 0);
        foreach (var modifier in modifiers.Reverse())
            EmitTestKey((byte)KeyInterop.VirtualKeyFromKey(modifier), 0, 2, 0);
    }

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey")]
    private static extern bool ReserveTestHotkey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint ForegroundTestWindow();

    [DllImport("user32.dll", EntryPoint = "keybd_event")]
    private static extern void EmitTestKey(byte key, byte scan, uint flags, nuint extra);
}
