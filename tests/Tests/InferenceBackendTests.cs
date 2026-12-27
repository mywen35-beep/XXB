using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using XXB.Core.Abstractions;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Windows.Inference;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestInferenceDeviceLock()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"inference-lock-{Guid.NewGuid():N}");
        try
        {
            using var session = new WorkingSession(new PortableStore(root));
            Check(!session.SafeMode, "safe mode is off by default for a new profile");
            session.SetSafeMode(true);
            session.SetFishingOptions(session.FishingOptions with { AutoFind = true, AutoPatrol = true, Reel = false, Stamina = false });
            var fish = session.GetInference(InferenceTask.Detection) with { Backend = Backend.CPU };
            var patrol = session.GetInference(InferenceTask.LineSegmentation) with { Backend = Backend.DirectML };
            session.SetInference(InferenceTask.Detection, fish);
            session.SetInference(InferenceTask.LineSegmentation, patrol);
            var app = new App();
            app.InitializeComponent();
            var vm = new WorkbenchViewModel(session);
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                Check(vm.Backends.SequenceEqual([Backend.CPU, Backend.DirectML, Backend.CUDA, Backend.TensorRT]),
                    "the same workbench offers four backends");

                vm.Navigate.Execute("Fishing");
                SlidingTabControl? tabs = null;
                Check(PumpUntil(() => (tabs = FindVisual<SlidingTabControl>(window,
                    t => t.Items.Count == 7)) is { IsVisible: true }, 3000), "the fishing tabs are visible");
                tabs!.SetCurrentValue(Selector.SelectedIndexProperty, 2);
                Check(PumpUntil(() => FindVisual<ComboBox>(window, c => c.Name == "DetectionDevice") is
                    { IsVisible: true, IsEnabled: true, SelectedItem: Backend.CPU }, 3000), "idle fish device picker is editable");
                tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
                Check(PumpUntil(() => FindVisual<ComboBox>(window, c => c.Name == "PatrolDevice") is
                    { IsVisible: true, IsEnabled: true, SelectedItem: Backend.DirectML }, 3000), "idle patrol device picker is editable");

                session.SetModuleRunning(ModuleId.Fishing, true);
                Check(session.GetModule(ModuleId.Fishing).IsRunning && !vm.CanEditInferenceDevice &&
                    FindVisual<ComboBox>(window, c => c.Name == "PatrolDevice") is { IsEnabled: false },
                    "patrol picker locks during fishing");
                tabs.SetCurrentValue(Selector.SelectedIndexProperty, 2);
                Check(PumpUntil(() => FindVisual<ComboBox>(window, c => c.Name == "DetectionDevice") is
                    { IsEnabled: false }, 3000), "fish picker locks during fishing");
                session.SetInference(InferenceTask.Detection, fish with { Backend = Backend.CUDA });
                session.SetInference(InferenceTask.LineSegmentation, patrol with { Backend = Backend.TensorRT });
                Check(session.GetInference(InferenceTask.Detection) == fish &&
                    session.GetInference(InferenceTask.LineSegmentation) == patrol,
                    "the session rejects backend changes during fishing");

                session.SetModuleRunning(ModuleId.Fishing, false);
                Check(PumpUntil(() => !session.GetModule(ModuleId.Fishing).IsRunning && vm.CanEditInferenceDevice, 5000),
                    "the same workbench unlocks after fishing stops");
                vm.DetectionBackend = Backend.DirectML;
                vm.LineBackend = Backend.CPU;
                session.SetModuleRunning(ModuleId.Fishing, true);
                Check(session.GetModule(ModuleId.Fishing).IsRunning && vm.DetectionBackend == Backend.DirectML &&
                    vm.LineBackend == Backend.CPU && !vm.CanEditInferenceDevice,
                    "an independent pair takes effect for the next run without restarting the workbench");
                session.SetModuleRunning(ModuleId.Fishing, false);
                Check(PumpUntil(() => !session.GetModule(ModuleId.Fishing).IsRunning, 5000), "fishing stops cleanly");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS fishing backend lock and stopped-only switching");
    }

    private static void TestFishingTensorRtReuse(string? seedCache)
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"tensorrt-reuse-{Guid.NewGuid():N}");
        try
        {
            var store = new PortableStore(root);
            if (seedCache is not null)
            {
                foreach (var engine in Directory.EnumerateFiles(seedCache, "*.engine", SearchOption.AllDirectories))
                {
                    var destination = Path.Combine(store.DataDirectory, "cache", "tensorrt", Path.GetRelativePath(seedCache, engine));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(engine, destination);
                }
            }

            using var session = new WorkingSession(store);
            var fishOptions = session.GetInference(InferenceTask.Detection) with { Backend = Backend.TensorRT };
            var lineOptions = session.GetInference(InferenceTask.LineSegmentation) with { Backend = Backend.TensorRT };
            session.SetInference(InferenceTask.Detection, fishOptions);
            session.SetInference(InferenceTask.LineSegmentation, lineOptions);
            var frame = new CapturedFrame(1, 320, 180, new byte[320 * 180 * 4]);
            var coldAt = Stopwatch.GetTimestamp();
            var first = RunModels();
            var cold = Stopwatch.GetElapsedTime(coldAt);
            var warmAt = Stopwatch.GetTimestamp();
            var second = RunModels(first);
            var warm = Stopwatch.GetElapsedTime(warmAt);

            session.SetInference(InferenceTask.Detection, fishOptions with { Backend = Backend.CPU });
            Check(!second.Fish.HasLiveWorker && second.Line.HasLiveWorker,
                "switching the fish backend retires only the idle fish worker");
            session.Dispose();
            Check(!second.Line.HasLiveWorker, "workbench shutdown closes the remaining idle worker");
            Console.WriteLine($"PASS TensorRT workers reused with inference: cold {cold.TotalMilliseconds:F0} ms, warm {warm.TotalMilliseconds:F0} ms");

            (YoloModel Fish, YoloModel Line) RunModels((YoloModel Fish, YoloModel Line)? expected = null)
            {
                using var run = new CancellationTokenSource();
                using var fish = new WorkingSession.YoloRoute(session, YoloModelKind.Fish, run.Token);
                using var line = new WorkingSession.YoloRoute(session, YoloModelKind.WhiteLine, run.Token);
                var loadTimeout = expected.HasValue ? 5000 : 300000;
                Check(PumpUntil(() =>
                {
                    var fishError = fish.Poll(fishOptions);
                    var lineError = line.Poll(lineOptions);
                    if ((fishError ?? lineError) is { } error)
                        throw error;
                    return fish.Model is not null && line.Model is not null;
                }, loadTimeout), "both TensorRT routes are ready");
                var actual = (Fish: fish.Model!, Line: line.Model!);
                if (expected is { } previous)
                    Check(actual == previous, "restart rents the exact same initialized model objects");
                Check(actual.Fish.HasLiveWorker && actual.Line.HasLiveWorker, "both NVIDIA workers are alive");
                _ = actual.Fish.Detect(frame, .5f);
                _ = actual.Line.FindWhiteLine(frame, .5f, new(), 120);
                run.Cancel();
                return actual;
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestInferenceMatrix(string assets, string cache)
    {
        // 不再依赖内置默认名：直接取各目录里实际存在的模型。
        var catalog = new YoloModelCatalog(assets);
        var fishPath = catalog.RequirePath(YoloModelKind.Fish, null);
        var whitePath = catalog.RequirePath(YoloModelKind.WhiteLine, null);
        var coastPath = catalog.RequirePath(YoloModelKind.Coastline, null);
        var backends = Enum.GetValues<OnnxBackend>();
        foreach (var fishBackend in backends)
        {
            using var fish = new OnnxModel(fishPath, fishBackend, cache);
            var fishInput = CreateInput(fish);
            foreach (var patrolBackend in backends.Where(backend => backend != fishBackend))
            {
                TestPatrol("white line", whitePath, 1, patrolBackend);
                TestPatrol("coastline", coastPath, 2, patrolBackend);
            }

            void TestPatrol(string name, string modelPath, int expectedOutputs, OnnxBackend patrolBackend)
            {
                using var patrol = new OnnxModel(modelPath, patrolBackend, cache);
                var patrolInput = CreateInput(patrol);
                using var start = new Barrier(2);
                for (var i = 0; i < 3; i++)
                {
                    Parallel.Invoke(() => Run(fish, fishInput, 1), () => Run(patrol, patrolInput, expectedOutputs));
                }
                Console.WriteLine($"PASS fish={fishBackend}, {name}={patrolBackend} (3 paired runs)");

                void Run(OnnxModel model, (float[] Data, int H, int W) input, int outputCount)
                {
                    Check(start.SignalAndWait(TimeSpan.FromSeconds(15)), "both routes enter inference together");
                    var output = model.RunOutputs(input.Data, input.H, input.W);
                    Check(output.Length == outputCount && output.All(t => t.Length > 0 && t.All(float.IsFinite)),
                        $"{name} and fish yield finite output tensors");
                }
            }
        }
        Check(Directory.EnumerateFiles(cache, "*.engine", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName).Distinct().Count() >= 3,
            "TensorRT generated engines for fish, white line, and coastline");

        static (float[] Data, int H, int W) CreateInput(OnnxModel model)
        {
            var height = model.InputDimensions[2];
            var width = model.InputDimensions[3];
            var data = new float[3 * height * width];
            var random = new Random(23);
            for (var i = 0; i < data.Length; i++)
                data[i] = random.NextSingle();
            return (data, height, width);
        }
    }
}
