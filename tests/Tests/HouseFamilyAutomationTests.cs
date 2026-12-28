using System.Diagnostics;
using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;

[TestFixture]
public sealed class HouseFamilyAutomationTests
{
    private const ushort ScanS = 0x1F;
    private const ushort ScanF = 0x21;

    [TestCase(true)]
    [TestCase(false)]
    public async Task LocationResetSkipsOnlyTheFamilyPortrait(bool reset)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var game = new TransferGame();
        using var worker = game.CreateWorker();
        if (reset)
            await worker.RunLocationResetAsync(0, ct.Token);
        else
            await worker.RunAsync(HouseFamilyAutomationCatalog.DefaultFamily, 0).WaitAsync(ct.Token);

        Assert.That(game.Clicks, Has.Count.EqualTo(reset ? 3 : 4));
        Assert.That(game.Clicks[0].X, Is.InRange(300, 450));
        if (!reset)
            Assert.That(game.Clicks[1].X, Is.InRange(40, 220));
        Assert.That(game.Clicks.TakeLast(2), Is.EqualTo(new[] { (1740d, 1000d), (1152d, 680d) }));
        if (reset)
        {
            Assert.That(game.FixedClicksOnReadyFrames, Is.EqualTo(new[] { true, true }));
            Assert.That(game.Statuses, Does.Contain("家装坐标 (1740,1000)：画面已变化并稳定，已发送点击"));
            Assert.That(game.Statuses, Does.Contain("家装坐标 (1152,680)：画面已变化并稳定，已发送点击"));
            Assert.That(game.Statuses, Does.Not.Contain("已完成"));
        }
        else
            Assert.That(game.Statuses[^1], Is.EqualTo("已完成"));
        Assert.That(game.Keys, Is.EqualTo(new[] { (ScanS, false), (ScanS, true), (ScanF, false), (ScanF, true) }));
    }

    [TestCase(1, "(1740,1000)")]
    [TestCase(2, "(1152,680)")]
    public void LocationResetStopsAtThePointWhoseScreenDidNotChange(int blockedPoint, string expectedPoint)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var game = new TransferGame(blockedPoint);
        using var worker = game.CreateWorker();

        var error = Assert.ThrowsAsync<TimeoutException>(() => worker.RunLocationResetAsync(0, ct.Token));

        Assert.That(error!.Message, Does.Contain(expectedPoint).And.Contain("未检测到画面变化并稳定"));
        Assert.That(game.Clicks, Has.Count.EqualTo(blockedPoint));
        Assert.That(game.Keys, Is.Empty);
    }

    [Test]
    public void CancellingLocationResetWhileHoldingSReleasesItAndDoesNotPressF()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var game = new TransferGame();
        using var worker = game.CreateWorker((key, up) =>
        {
            if (key == ScanS && !up)
                ct.Cancel();
        });

        Assert.CatchAsync<OperationCanceledException>(() => worker.RunLocationResetAsync(0, ct.Token));
        Assert.That(game.Keys, Is.EqualTo(new[] { (ScanS, false), (ScanS, true) }));
    }

    private sealed class TransferGame
    {
        private readonly byte[] menu;
        private readonly byte[] loading;
        private readonly byte[] transient;
        private readonly byte[] noTransition;
        private readonly byte[] readyToVisit;
        private readonly byte[] waitingForConfirmation;
        private readonly byte[] readyToConfirm;
        private readonly byte[] arrived;
        private readonly int blockedPoint;
        private long sequence;
        private long lastClickTime;
        private int fixedClicks;
        public List<(double X, double Y)> Clicks { get; } = [];
        public List<(ushort Scan, bool Up)> Keys { get; } = [];
        public List<bool> FixedClicksOnReadyFrames { get; } = [];
        public List<string> Statuses { get; } = [];

        public TransferGame(int blockedPoint = 0)
        {
            this.blockedPoint = blockedPoint;
            using var frame = new Mat(1080, 1920, MatType.CV_8UC4, new Scalar(42, 35, 31, 255));
            Place("家装.png", 320, 400);
            Place($"{HouseFamilyAutomationCatalog.DefaultFamily}.png", 44, 300);
            menu = Snapshot();
            loading = new byte[menu.Length];
            DrawButton(1740, 1000);
            transient = Snapshot();
            using (var button = new Mat(frame, new Rect(1676, 960, 128, 80)))
                button.SetTo(new Scalar(42, 35, 31, 255));
            using (var unrelated = new Mat(frame, new Rect(700, 420, 280, 210)))
                unrelated.SetTo(new Scalar(245, 245, 245, 255));
            noTransition = Snapshot();
            DrawButton(1740, 1000);
            readyToVisit = Snapshot();
            using (var unrelated = new Mat(frame, new Rect(700, 420, 280, 210)))
                unrelated.SetTo(new Scalar(110, 165, 195, 255));
            waitingForConfirmation = Snapshot();
            DrawButton(1152, 680);
            readyToConfirm = Snapshot();
            Place("F.png", 1250, 600);
            arrived = Snapshot();

            byte[] Snapshot()
            {
                var bytes = new byte[1920 * 1080 * 4];
                Marshal.Copy(frame.Data, bytes, 0, bytes.Length);
                return bytes;
            }

            void DrawButton(int x, int y)
            {
                Cv2.Rectangle(frame, new Rect(x - 52, y - 24, 104, 48), new Scalar(160, 220, 245, 255), -1);
                Cv2.Rectangle(frame, new Rect(x - 20, y - 3, 40, 6), new Scalar(60, 65, 70, 255), -1);
            }

            void Place(string asset, int x, int y)
            {
                using var image = Cv2.ImRead(HouseFamilyAutomationCatalog.AssetPath(asset));
                Assert.That(image.Empty(), Is.False, asset);
                using var region = new Mat(frame, new Rect(x, y, image.Width, image.Height));
                Cv2.CvtColor(image, region, ColorConversionCodes.BGR2BGRA);
            }
        }

        private CapturedFrame NextFrame()
        {
            var elapsed = Stopwatch.GetElapsedTime(lastClickTime).TotalMilliseconds;
            var pixels = fixedClicks switch
            {
                _ when Clicks.Count == 0 => menu,
                0 when elapsed is >= 340 and < 410 => transient,
                0 when elapsed < 480 => loading,
                0 when blockedPoint == 1 || elapsed < 550 => noTransition,
                0 => readyToVisit,
                1 when blockedPoint == 2 || elapsed < 900 => waitingForConfirmation,
                1 => readyToConfirm,
                _ => arrived
            };
            return new CapturedFrame(++sequence, 1920, 1080, pixels)
            {
                CapturedContentTimestamp = Stopwatch.GetTimestamp()
            };
        }

        public HouseFamilyAutomationWorker CreateWorker(Action<ushort, bool>? onKey = null) =>
            new(NextFrame, () => false, Statuses.Add,
                isForeground: _ => true,
                clickPoint: (frame, x, y) =>
                {
                    Clicks.Add((x, y));
                    lastClickTime = Stopwatch.GetTimestamp();
                    if ((x, y) is (1740, 1000) or (1152, 680))
                    {
                        FixedClicksOnReadyFrames.Add(frame.Bgra.Equals(x == 1740
                            ? new ReadOnlyMemory<byte>(readyToVisit)
                            : new ReadOnlyMemory<byte>(readyToConfirm)));
                        fixedClicks++;
                    }
                    return true;
                },
                sendKey: (key, up) =>
                {
                    Keys.Add((key, up));
                    onKey?.Invoke(key, up);
                    return true;
                });
    }
}
