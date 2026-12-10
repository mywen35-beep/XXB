using System.IO;
using System.Windows.Input;
using NUnit.Framework;
using XXB.Core.Woodcutting;
using XXB.Desktop.Session;
using XXB.Windows.Storage;

namespace XXB.Tests;

[TestFixture]
public sealed class WoodcuttingTests
{
    [Test]
    public async Task Route_chops_each_tree_three_times_and_reverses_on_the_second_row()
    {
        var input = new RecordedInput();
        var progress = new List<(int, int)>();
        var options = new WoodOptions(Rows: 2, Columns: 2);
        await WoodRoute.RunAsync(options, input, (row, column) => progress.Add((row, column)), CancellationToken.None);

        const string chop = "click delay:900 click delay:900 click delay:1800 pickup:800";
        Assert.That(string.Join(' ', input.Actions), Is.EqualTo(
            $"{chop} Right:700 Forward:50 delay:200 {chop} Right:300 " +
            $"Forward:1000 Left:50 delay:45 Left:50 delay:45 Left:50 delay:45 Forward:50 delay:200 {chop} " +
            $"Left:700 Forward:50 delay:200 {chop}"));
        Assert.That(progress, Is.EqualTo(new[] { (1, 1), (1, 2), (2, 1), (2, 2) }));
    }

    [Test]
    public void Cancelled_route_sends_no_more_input()
    {
        using var cancellation = new CancellationTokenSource();
        var input = new RecordedInput(cancellation.Cancel);
        Assert.ThrowsAsync<OperationCanceledException>(() =>
            WoodRoute.RunAsync(new WoodOptions(2, 2), input, (_, _) => Assert.Fail(), cancellation.Token));
        Assert.That(input.Actions, Is.EqualTo(new[] { "click" }));
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Legacy_options_and_hotkey_load_and_explicitly_cleared_hotkey_stays_cleared()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"wood-settings-test-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        Directory.CreateDirectory(store.DataDirectory);
        var xml = Path.Combine(store.DataDirectory, "wood-settings.xml");
        var hotkey = Path.Combine(store.DataDirectory, "wood-hotkey.txt");
        try
        {
            File.WriteAllText(xml, "<WoodSettings><Rows>4</Rows><Columns>3</Columns><TurnDelay>0</TurnDelay></WoodSettings>");
            File.WriteAllText(hotkey, "D1 None");
            var expected = new WoodOptions(Rows: 4, Columns: 3, TurnDelay: 0);

            using (var session = new WorkingSession(store))
            {
                Assert.That(session.WoodOptions, Is.EqualTo(expected));
                Assert.That(session.GetModuleHotkey(ModuleId.Wood), Is.EqualTo(new ModuleHotkey(Key.D1, ModifierKeys.None)));
                session.SetModuleHotkey(ModuleId.Wood, null);
                session.SetSafeMode(true);
                session.SetModuleRunning(ModuleId.Wood, true);
                Assert.That(session.GetModule(ModuleId.Wood).IsRunning, Is.False);
            }

            using var restored = new WorkingSession(store);
            Assert.That(restored.WoodOptions, Is.EqualTo(expected));
            Assert.That(restored.GetModuleHotkey(ModuleId.Wood), Is.Null);
        }
        finally
        {
            File.Delete(xml);
            File.Delete(hotkey);
            foreach (var file in Directory.EnumerateFiles(store.DataDirectory, "*", SearchOption.AllDirectories))
                File.Delete(file);
            foreach (var directory in Directory.EnumerateDirectories(store.DataDirectory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length))
                Directory.Delete(directory);
            Directory.Delete(store.DataDirectory);
            Directory.Delete(root);
        }
    }

    private sealed class RecordedInput(Action? clicked = null) : IWoodInput
    {
        public List<string> Actions { get; } = [];

        public Task HoldAsync(WoodDirection direction, int milliseconds, CancellationToken cancellationToken) =>
            Record($"{direction}:{milliseconds}", cancellationToken);

        public Task HoldPickupAsync(int milliseconds, CancellationToken cancellationToken) =>
            Record($"pickup:{milliseconds}", cancellationToken);

        public Task DelayAsync(int milliseconds, CancellationToken cancellationToken) =>
            Record($"delay:{milliseconds}", cancellationToken);

        public Task ClickAsync(CancellationToken cancellationToken)
        {
            var result = Record("click", cancellationToken);
            clicked?.Invoke();
            return result;
        }

        private Task Record(string action, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }
}
