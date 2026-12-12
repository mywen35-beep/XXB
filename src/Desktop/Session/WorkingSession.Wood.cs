using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using XXB.Core.Woodcutting;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    public WoodOptions WoodOptions => settings.Wood is { IsValid: true } wood ? wood : new();
    public bool WoodPaused { get; private set; }

    public void SetWoodOptions(WoodOptions options)
    {
        if (!options.IsValid || options == WoodOptions || running.ContainsKey(ModuleId.Wood))
            return;
        settings = settings with { Wood = options };
        SetPhase(ModuleId.Wood, "待启动");
        SaveSettings();
    }

    public void ToggleWoodPause()
    {
        if (running.TryGetValue(ModuleId.Wood, out var run) && !run.Source.IsCancellationRequested)
        {
            WoodPaused = !WoodPaused;
            Notify();
        }
    }

    private string? WoodStartError() => SafeMode ? "请先关闭安全模式" :
        CalibrationRunning || running.ContainsKey(ModuleId.Fishing) || running.ContainsKey(ModuleId.Cooking)
            ? "请先停止钓鱼、批量烹饪或校准" :
        WoodOptions.Columns == 0 ? "请设置每行树木数量" : null;

    private Task RunWoodAsync(CancellationToken cancellationToken)
    {
        var options = WoodOptions;
        var progress = "等待目标窗口";
        var controls = new WoodInput(TargetIdentity, () => WoodPaused, ToggleWoodPause,
            () => SetModuleRunning(ModuleId.Wood, false),
            hint => SetPhase(ModuleId.Wood, hint ?? progress));
        SetPhase(ModuleId.Wood, progress);
        return WoodRoute.RunAsync(options, controls, (row, column) =>
        {
            progress = $"第 {row}/{options.Rows} 行 · 第 {column}/{options.Columns} 棵";
            SetPhase(ModuleId.Wood, progress);
        }, cancellationToken);
    }

    private void RestoreWoodSettings(JsonElement document)
    {
        try
        {
            var path = Path.Combine(store.DataDirectory, "wood-settings.xml");
            if (settings.Wood is null && File.Exists(path) && XDocument.Load(path).Root is { Name.LocalName: "WoodSettings" } xml)
            {
                var defaults = new WoodOptions();
                int Read(string name, int fallback) =>
                    int.TryParse(xml.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                        ? value : fallback;
                var options = new WoodOptions(Read("Rows", defaults.Rows), Read("Columns", defaults.Columns),
                    Read("ChopInterval", defaults.ChopInterval), Read("TurnDelay", defaults.TurnDelay),
                    Read("Horizontal", defaults.Horizontal), Read("Vertical", defaults.Vertical),
                    Read("AfterBoundary", defaults.AfterBoundary))
                {
                    PickupDelay = Read("PickupDelay", defaults.PickupDelay),
                    PickupHold = Read("PickupHold", defaults.PickupHold)
                };
                if (options.IsValid)
                    settings = settings with { Wood = options };
            }

            path = Path.Combine(store.DataDirectory, "wood-hotkey.txt");
            var hasHotkey = document.ValueKind == JsonValueKind.Object && document.TryGetProperty("WoodHotkey", out _);
            if (!hasHotkey && File.Exists(path) &&
                File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    is [var keyName, var modifiers] &&
                Enum.TryParse<Key>(keyName, out var key) && Enum.TryParse<ModifierKeys>(modifiers, out var flags))
            {
                var hotkey = new ModuleHotkey(key, flags);
                if (hotkey.IsSupported())
                    settings = settings with { WoodHotkey = hotkey };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            Log(LogLevel.Warning, "砍树", $"读取原版设置失败：{error.Message}");
        }
    }
}
