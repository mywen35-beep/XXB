using System.IO;
using XXB.Windows.Storage;

namespace XXB.Desktop.ChildSession;

internal sealed class ChildSessionDataStore
{
    private const string PreferencesFile = "config/child-session.json";
    private static readonly string[] UserFiles =
    [
        "config/settings.json",
        "config/creature-catalog.json",
        "config/legacy-templates.json",
        "config/preview.json",
        "stats/creatures.json"
    ];
    private readonly PortableStore parentStore;
    private readonly PortableStore childStore;

    public ChildSessionDataStore(string parentDataDirectory)
    {
        var fullDataDirectory = Path.GetFullPath(parentDataDirectory);
        var parentRoot = Directory.GetParent(fullDataDirectory)?.FullName
            ?? throw new ArgumentException("XXB 数据目录无效。", nameof(parentDataDirectory));
        parentStore = new PortableStore(parentRoot);
        ChildDataRoot = Path.Combine(fullDataDirectory, "child-session");
        childStore = new PortableStore(ChildDataRoot);
    }

    public string ChildDataRoot { get; }

    public string? SelectedExecutablePath
    {
        get
        {
            try
            {
                return parentStore.Read<Preferences>(PreferencesFile)?.ExecutablePath;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    public void SaveSelectedExecutablePath(string executablePath) =>
        parentStore.Write(PreferencesFile, new Preferences(Path.GetFullPath(executablePath)));

    public string PrepareChildStore()
    {
        foreach (var relativePath in UserFiles)
            CopyFromParent(relativePath);

        CopyDirectoryFromParent("fishing-images");
        return ChildDataRoot;
    }

    private void CopyDirectoryFromParent(string relativeDirectory)
    {
        var sourceDirectory = Path.Combine(parentStore.DataDirectory, relativeDirectory);
        if (!Directory.Exists(sourceDirectory))
            return;

        foreach (var source in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(parentStore.DataDirectory, source);
            CopyFromParent(relativePath);
        }
    }

    private void CopyFromParent(string relativePath)
    {
        var source = Path.Combine(parentStore.DataDirectory, relativePath);
        var destination = Path.Combine(childStore.DataDirectory, relativePath);
        if (!File.Exists(source))
            return;
        if (File.Exists(destination))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            try
            {
                File.Move(temporary, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record Preferences(string? ExecutablePath);
}
