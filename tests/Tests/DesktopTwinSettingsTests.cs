using System.IO;
using System.Reflection;
using NUnit.Framework;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Windows.Storage;

namespace Tests;

internal sealed class DesktopTwinSettingsTests
{
    [TestCase(null)]
    [TestCase("game.exe")]
    [TestCase("missing.exe")]
    public void Connection_depends_on_session_state_not_game_path(string? executable)
    {
        WithStore((root, store, settings) =>
        {
            if (executable == "game.exe")
                File.WriteAllBytes(Path.Combine(root, executable), []);
            settings.SaveSelectedExecutablePath(executable is null ? null : Path.Combine(root, executable));
            using var session = new WorkingSession(store);
            var viewModel = new WorkbenchViewModel(session);
            var requests = 0;
            viewModel.ChildSessionConnectRequested += (_, _) => requests++;

            Assert.That(viewModel.ConnectChildSession.CanExecute(null), Is.True);
            viewModel.ConnectChildSession.Execute(null);
            Assert.That(requests, Is.EqualTo(1));

            viewModel.SetChildSessionState("连接中", canConnect: false, canStop: true, sessionId: null);
            Assert.That(viewModel.ConnectChildSession.CanExecute(null), Is.False);
            Assert.That(viewModel.ClearChildSessionGame.CanExecute(null), Is.EqualTo(executable is not null));
            viewModel.ClearChildSessionGame.Execute(null);
            Assert.That(viewModel.ChildSessionGamePath, Is.Empty);
            Assert.That(new ChildSessionDataStore(store.DataDirectory).SelectedExecutablePath, Is.Null);
            Assert.That(viewModel.ConnectChildSession.CanExecute(null), Is.False);

            viewModel.SetChildSessionState("已断开", canConnect: true, canStop: false, sessionId: null);
            Assert.That(viewModel.ConnectChildSession.CanExecute(null), Is.True);
            Assert.That(new WorkbenchViewModel(session, isChildSession: true).ConnectChildSession.CanExecute(null),
                Is.False);
        });
    }

    [TestCase(null, false, false)]
    [TestCase("game.exe", true, false)]
    [TestCase("missing.exe", false, true)]
    public void Automatic_game_launch_distinguishes_blank_valid_and_stale_paths(
        string? executable, bool queued, bool warned)
    {
        WithStore((root, store, settings) =>
        {
            if (executable == "game.exe")
                File.WriteAllBytes(Path.Combine(root, executable), []);
            settings.SaveSelectedExecutablePath(executable is null ? null : Path.Combine(root, executable));
            settings.SaveChildControlCommunicationEnabled(false);
            using var session = new WorkingSession(store);
            var viewModel = new WorkbenchViewModel(session);
            const uint childId = 123;
            viewModel.SetChildSessionState("已连接", canConnect: false, canStop: true, sessionId: childId);

            const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(WorkbenchViewModel).GetMethod("QueueAutomaticChildGameLaunch", members)!
                .Invoke(viewModel, [childId]);
            var pending = typeof(WorkbenchViewModel).GetField("pendingAutomaticChildGameLaunchSessionId", members)!
                .GetValue(viewModel);
            Assert.That(pending, Is.EqualTo(queued ? (uint?)childId : null));
            Assert.That(viewModel.ChildSessionLogs.Any(message => message.Contains("游戏路径无效")), Is.EqualTo(warned));
        });
    }

    [TestCase(-5, 0)]
    [TestCase(0, 0)]
    [TestCase(37, 37)]
    [TestCase(110, 100)]
    public void Playback_volume_is_optional_clamped_and_preserved_when_path_changes(int volume, int expected)
    {
        WithStore((root, store, settings) =>
        {
            Assert.That(settings.PlaybackVolume, Is.Null);
            var gamePath = Path.Combine(root, "game.exe");
            settings.SaveSelectedExecutablePath(gamePath);
            settings.SavePlaybackVolume(volume);
            var reloaded = new ChildSessionDataStore(store.DataDirectory);
            Assert.That(reloaded.PlaybackVolume, Is.EqualTo(expected));
            Assert.That(reloaded.SelectedExecutablePath, Is.EqualTo(gamePath));

            reloaded.SaveSelectedExecutablePath(null);
            Assert.That(settings.PlaybackVolume, Is.EqualTo(expected));
            Assert.That(settings.SelectedExecutablePath, Is.Null);
        });
    }

    private static void WithStore(Action<string, PortableStore, ChildSessionDataStore> run)
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"desktop-twin-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = new PortableStore(root);
            run(root, store, new ChildSessionDataStore(store.DataDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
