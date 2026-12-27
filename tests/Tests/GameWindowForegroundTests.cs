using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using NUnit.Framework;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Windows.Capture;
using XXB.Windows.Input;
using XXB.Windows.Storage;

namespace Tests;

[Apartment(ApartmentState.STA)]
internal sealed class GameWindowForegroundTests
{
    [Test]
    public void Setting_defaults_to_off_and_is_restored_without_activating_an_idle_window()
    {
        WithStore((store, target) =>
        {
            var attempts = 0;
            GameWindowForegroundResult Maintain(WindowIdentity configuredTarget)
            {
                attempts++;
                return GameWindowForegroundResult.ForegroundOrRequested;
            }

            using (var session = new WorkingSession(store, maintainGameForeground: Maintain))
            {
                var viewModel = new WorkbenchViewModel(session);
                Assert.That(viewModel.KeepGameForeground, Is.False);
                session.SetPreview(true);
                viewModel.KeepGameForeground = true;
                Assert.That(session.KeepGameForeground, Is.True);
                Assert.That(attempts, Is.Zero);
            }

            using var restored = new WorkingSession(store, maintainGameForeground: Maintain);
            Assert.That(restored.KeepGameForeground, Is.True);
            restored.SetSafeMode(true);
            restored.SetModuleRunning(ModuleId.Dance, true);
            Assert.That(attempts, Is.Zero);
        });
    }

    [Test]
    public void Module_retries_the_bound_window_and_stops_on_toggle_off_or_cancellation()
    {
        WithStore((store, target) =>
        {
            List<WindowIdentity> attempts = [];
            GameWindowForegroundResult Maintain(WindowIdentity configuredTarget)
            {
                attempts.Add(configuredTarget);
                return GameWindowForegroundResult.ActivationDenied;
            }

            using var session = new WorkingSession(store, maintainGameForeground: Maintain);
            session.SetFishingOptions(session.FishingOptions with
            {
                Cast = false, Reel = false, AutoFind = false, AutoPatrol = false,
                Recognition = false, Stamina = false, MonthlyCard = false, FootprintClaimEnabled = false
            });
            session.SetKeepGameForeground(true);
            session.SetModuleRunning(ModuleId.Fishing, true);
            Assert.That(attempts, Is.EqualTo(new[] { target }));
            Assert.That(PumpUntil(() => attempts.Count >= 2, 2_000), Is.True);
            Assert.That(attempts, Is.All.EqualTo(target));
            Assert.That(session.Logs.Count(log => log.Message.Contains("Windows 未允许")), Is.EqualTo(1));

            session.SetKeepGameForeground(false);
            var disabledAt = attempts.Count;
            Assert.That(PumpUntil(() => attempts.Count > disabledAt, 650), Is.False);

            session.SetKeepGameForeground(true);
            Assert.That(attempts.Count, Is.EqualTo(disabledAt + 1));
            session.SetModuleRunning(ModuleId.Fishing, false);
            var stoppedAt = attempts.Count;
            Assert.That(PumpUntil(() => attempts.Count > stoppedAt, 650), Is.False);
        });
    }

    [Test]
    public void House_family_activates_the_same_target_and_stops_requesting_on_cancel()
    {
        WithStore((store, target) =>
        {
            List<WindowIdentity> attempts = [];
            using var session = new WorkingSession(store, maintainGameForeground: configuredTarget =>
            {
                attempts.Add(configuredTarget);
                return GameWindowForegroundResult.TargetUnavailable;
            });

            session.SetKeepGameForeground(true);
            session.StartHouseFamilyAutomation();
            Assert.That(attempts, Is.EqualTo(new[] { target }));
            session.StopHouseFamilyAutomation();
            Assert.That(PumpUntil(() => !session.HouseFamilyAutomationRunning, 2_000), Is.True);
            Assert.That(attempts, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void Unmatched_native_target_is_reported_without_attempting_activation()
    {
        var identity = new WindowIdentity("", $"{Guid.NewGuid():N}.exe", "");
        Assert.That(new GameWindowForeground().Maintain(identity), Is.EqualTo(GameWindowForegroundResult.TargetUnavailable));
    }

    private static void WithStore(Action<PortableStore, WindowIdentity> test)
    {
        var target = new WindowIdentity("", $"{Guid.NewGuid():N}.exe", "");
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "artifacts", "foreground-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var store = new PortableStore(root);
            store.Write("config/settings.json", new { Target = target, CaptureMethod = ScreenshotMethod.PrintWindow });
            test(store, target);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            Directory.Delete(root, recursive: true);
        }
    }

    private static bool PumpUntil(Func<bool> predicate, int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => frame.Continue = !predicate() && clock.ElapsedMilliseconds < milliseconds;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        return predicate();
    }
}
