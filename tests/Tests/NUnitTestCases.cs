using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using XXB.Desktop;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Windows.Inference;

internal enum NUnitTestCase
{
    Recognition,
    Fishing,
    WhiteLinePatrol,
    CoastlinePatrol,
    CapturedFrameMat,
    SharedCapture,
    StaleCapture,
    LegacyFishingTemplateCompatibility,
    CatalogEdits,
    RegionMigration,
    PortableStorePathSelection,
    AdministratorPreference,
    FishingTemplates,
    FirstRunNotice,
    PrintWindow,
    BackgroundInput,
    RegionPreview,
    PreviewOverlay,
    InferenceDeviceLock,
    FishingTensorRtReuse,
    Workbench,
    NativeModuleIsolation,
    YoloModels,
    CoastlineSemModel,
    InferenceMatrix,
    RuntimeEnvironment,
    Themes,
    AccentThemes,
    ModuleHotkeys,
    StopAllHotkey,
    Logs,
    LayoutUi,
    RunPageScrolling,
    FishingRunSwitches,
    FriendlyDailyPage,
    FriendlyDailyOverlay,
    FishingTutorialImage,
    SharedControls,
    SwitchInteraction,
    TabTransitions,
    FishingImageSearch,
    FishingNewCatchOcr,
    RecordedFrames,
    FishingRedLineSlopeConsistency,
    NvidiaGpuCompatibility,
    FishingDetectionLoop,
    Cooking,
    WoodCalibrationPage,
    ShimmerScreenshotFilenames,
    FriendlyDailyExpeditionSettings
}

internal static partial class Program
{
    private static void RunNUnitTest(NUnitTestCase testCase, string[] arguments)
    {
        switch (testCase)
        {
            case NUnitTestCase.Recognition:
                TestRecognition();
                break;
            case NUnitTestCase.ShimmerScreenshotFilenames:
                TestShimmerScreenshotFilenames();
                break;
            case NUnitTestCase.Fishing:
                TestFishing();
                break;
            case NUnitTestCase.WhiteLinePatrol:
                TestWhiteLinePatrol();
                break;
            case NUnitTestCase.CoastlinePatrol:
                TestCoastlinePatrol();
                break;
            case NUnitTestCase.CapturedFrameMat:
                TestCapturedFrameMat();
                break;
            case NUnitTestCase.SharedCapture:
                TestSharedCapture();
                break;
            case NUnitTestCase.StaleCapture:
                TestStaleCapture();
                break;
            case NUnitTestCase.LegacyFishingTemplateCompatibility:
                TestLegacyFishingTemplateCompatibility();
                break;
            case NUnitTestCase.CatalogEdits:
                TestCatalogEdits();
                break;
            case NUnitTestCase.RegionMigration:
                TestRegionMigration();
                break;
            case NUnitTestCase.PortableStorePathSelection:
                TestPortableStorePathSelection();
                break;
            case NUnitTestCase.AdministratorPreference:
                TestAdministratorPreference();
                break;
            case NUnitTestCase.FishingTemplates:
                TestFishingTemplates();
                break;
            case NUnitTestCase.FirstRunNotice:
                TestFirstRunNotice();
                break;
            case NUnitTestCase.PrintWindow:
                TestPrintWindow();
                break;
            case NUnitTestCase.BackgroundInput:
                TestBackgroundInput();
                break;
            case NUnitTestCase.RegionPreview:
                TestRegionPreview();
                break;
            case NUnitTestCase.PreviewOverlay:
                TestPreviewOverlay();
                break;
            case NUnitTestCase.InferenceDeviceLock:
                TestInferenceDeviceLock();
                break;
            case NUnitTestCase.FishingTensorRtReuse:
                TestFishingTensorRtReuse(arguments.SingleOrDefault());
                break;
            case NUnitTestCase.Workbench:
                TestWorkbench(arguments is ["DirectML"]);
                break;
            case NUnitTestCase.NativeModuleIsolation:
                TestNativeModuleIsolation();
                break;
            case NUnitTestCase.YoloModels:
                TestYoloModels(Enum.Parse<Backend>(arguments.Single(), ignoreCase: true));
                break;
            case NUnitTestCase.CoastlineSemModel:
                TestCoastlineSemModel(arguments is ["DirectML"] ? OnnxBackend.DirectML : OnnxBackend.CPU);
                break;
            case NUnitTestCase.InferenceMatrix:
            {
                var cache = Path.Combine(AppContext.BaseDirectory, "TestResults", $"tensorrt-{Guid.NewGuid():N}");
                try
                {
                    TestInferenceMatrix(Path.Combine(AppContext.BaseDirectory, "assets"), cache);
                }
                finally
                {
                    if (Directory.Exists(cache))
                        Directory.Delete(cache, recursive: true);
                }
                break;
            }
            case NUnitTestCase.RuntimeEnvironment:
                TestRuntimeEnvironment(arguments);
                break;
            case NUnitTestCase.Themes:
                TestThemes();
                break;
            case NUnitTestCase.AccentThemes:
                TestAccentThemes();
                break;
            case NUnitTestCase.ModuleHotkeys:
                TestModuleHotkeys();
                break;
            case NUnitTestCase.StopAllHotkey:
                TestStopAllHotkey();
                break;
            case NUnitTestCase.Logs:
                TestLogs();
                break;
            case NUnitTestCase.LayoutUi:
                TestLayoutUi();
                break;
            case NUnitTestCase.RunPageScrolling:
                RunPreviewWorkbenchTest(TestRunPageScrolling);
                break;
            case NUnitTestCase.FishingRunSwitches:
                TestFishingRunSwitches();
                break;
            case NUnitTestCase.FriendlyDailyPage:
                RunPreviewWorkbenchTest(TestFriendlyDailyPage);
                break;
            case NUnitTestCase.FriendlyDailyExpeditionSettings:
                TestFriendlyDailyExpeditionSettings();
                break;
            case NUnitTestCase.FriendlyDailyOverlay:
                TestFriendlyDailyOverlay();
                break;
            case NUnitTestCase.FishingTutorialImage:
                TestFishingTutorialImage();
                break;
            case NUnitTestCase.SharedControls:
                RunPreviewWorkbenchTest(TestSharedControls);
                break;
            case NUnitTestCase.SwitchInteraction:
                RunPreviewWorkbenchTest(TestSwitchInteraction);
                break;
            case NUnitTestCase.TabTransitions:
                RunPreviewWorkbenchTest(TestTabTransitions);
                break;
            case NUnitTestCase.FishingImageSearch:
                TestFishingImageSearch();
                break;
            case NUnitTestCase.Cooking:
                TestCooking();
                break;
            case NUnitTestCase.FishingNewCatchOcr:
                TestFishingNewCatchOcr(Path.Combine(AppContext.BaseDirectory, "assets"));
                break;
            case NUnitTestCase.RecordedFrames:
                if (arguments.Length < 2)
                    throw new ArgumentException("Recorded-frame tests require an asset directory and at least one frame path.");
                TestRecordedFrames(Path.GetFullPath(arguments[0]), arguments[1..]);
                break;
            case NUnitTestCase.FishingRedLineSlopeConsistency:
                TestRedLineSegmentSlopeConsistency();
                break;
            case NUnitTestCase.NvidiaGpuCompatibility:
                TestNvidiaGpuCompatibility();
                break;
            case NUnitTestCase.FishingDetectionLoop:
                TestFishingDetectionLoop();
                break;
            case NUnitTestCase.WoodCalibrationPage:
                TestWoodCalibrationPage();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, "Unknown NUnit test case.");
        }
    }

    private static void RunPreviewWorkbenchTest(Action<MainWindow, WorkbenchViewModel> test)
    {
        var application = new App();
        application.InitializeComponent();
        var viewModel = new WorkbenchViewModel(new PreviewSession());
        var window = new MainWindow { DataContext = viewModel };
        application.MainWindow = window;
        window.Show();
        window.UpdateLayout();
        try
        {
            test(window, viewModel);
        }
        finally
        {
            window.Close();
            application.Shutdown();
        }
    }
}

[TestFixture]
[NonParallelizable]
public sealed class NUnitTestCases
{
    private const int DefaultTimeoutMilliseconds = 180_000;

    [Test]
    [Category("Unit")]
    public void RecognitionHistory_tracks_votes_and_corrected_catches() => Run(NUnitTestCase.Recognition);

    [Test]
    [Category("Unit")]
    public void Shimmer_screenshots_use_local_time_and_fish_names_without_overwriting() =>
        Run(NUnitTestCase.ShimmerScreenshotFilenames);

    [Test]
    [Category("Unit")]
    public void FishingCycle_transitions_follow_actions_and_timeouts() => Run(NUnitTestCase.Fishing);

    [Test]
    [Category("Unit")]
    public void FishingDetectionLoop_publishes_snapshots_and_stops_cleanly() => Run(NUnitTestCase.FishingDetectionLoop);

    [Test]
    [Category("UI")]
    public void WoodCalibrationPage_loads_inside_wood_tabs() => Run(NUnitTestCase.WoodCalibrationPage);

    [Test]
    [Category("UI")]
    public void RunPage_scrolls_over_compact_modules_and_matches_report_scrollbar() => Run(NUnitTestCase.RunPageScrolling);

    [Test]
    [Category("Unit")]
    public void WhiteLinePatrol_filters_noise_and_steers() => Run(NUnitTestCase.WhiteLinePatrol);

    [Test]
    [Category("Unit")]
    public void CoastlinePatrol_follows_navigation_state() => Run(NUnitTestCase.CoastlinePatrol);

    [Test]
    [Category("Vision")]
    public void CapturedFrameMat_preserves_image_dimensions() => Run(NUnitTestCase.CapturedFrameMat);

    [Test]
    [Category("Unit")]
    public void SharedCapture_serializes_capture_requests() => Run(NUnitTestCase.SharedCapture);

    [Test]
    [Category("Unit")]
    public void SharedCapture_discards_stale_frames() => Run(NUnitTestCase.StaleCapture);

    [Test]
    [Category("Storage")]
    public void FishingTemplate_legacy_settings_remain_compatible() => Run(NUnitTestCase.LegacyFishingTemplateCompatibility);

    [Test]
    [Category("Storage")]
    public void CreatureCatalog_edits_preserve_ids_and_history() => Run(NUnitTestCase.CatalogEdits);

    [Test]
    [Category("Storage")]
    public void RegionSettings_migrate_and_round_trip() => Run(NUnitTestCase.RegionMigration);

    [Test]
    [Category("Storage")]
    public void PortableStore_selects_source_development_and_package_paths() => Run(NUnitTestCase.PortableStorePathSelection);

    [Test]
    [Category("Storage")]
    public void AdministratorPreference_persists_across_sessions() => Run(NUnitTestCase.AdministratorPreference);

    [Test]
    [Category("Storage")]
    public void FishingTemplates_support_defaults_edits_and_deletion() => Run(NUnitTestCase.FishingTemplates);

    [Test]
    [Category("UI")]
    public void FirstRunNotice_shows_acknowledge_and_decline_choices() => Run(NUnitTestCase.FirstRunNotice);

    [Test]
    [Category("NativeIntegration")]
    public void PrintWindow_captures_the_target_window() => Run(NUnitTestCase.PrintWindow);

    [Test]
    [Category("NativeIntegration")]
    public void BackgroundInput_respects_window_and_safety_gates() => Run(NUnitTestCase.BackgroundInput);

    [Test]
    [Category("UI")]
    public void RegionPreview_renders_expected_overlay_geometry() => Run(NUnitTestCase.RegionPreview);

    [Test]
    [Category("UI")]
    public void PreviewOverlay_tracks_the_active_region() => Run(NUnitTestCase.PreviewOverlay);

    [Test]
    [Category("UI")]
    public void InferenceDeviceLock_disables_changes_while_running() => Run(NUnitTestCase.InferenceDeviceLock);

    [Test]
    [Category("GPU")]
    [Explicit("Loads fishing TensorRT models and reuses their NVIDIA worker processes.")]
    public void FishingTensorRt_reuses_ready_models_across_runs() => Run(NUnitTestCase.FishingTensorRtReuse);

    [Test]
    [Category("GPU")]
    [Explicit("Runs full workbench and model inference checks.")]
    public void Workbench_runs_with_cpu_inference() => Run(NUnitTestCase.Workbench);

    [Test]
    [Category("GPU")]
    [Explicit("Runs full workbench using DirectML.")]
    public void Workbench_runs_with_directml_inference() => Run(NUnitTestCase.Workbench, "DirectML");

    [Test]
    [Category("NativeIntegration")]
    public void NativeModules_do_not_conflict_when_loaded_together() => Run(NUnitTestCase.NativeModuleIsolation);

    [TestCase("CPU")]
    [TestCase("DirectML")]
    [TestCase("CUDA")]
    [TestCase("TensorRT")]
    [Category("GPU")]
    [Explicit("Runs YOLO model inference; device availability varies by machine.")]
    public void YoloModels_run_on_the_selected_backend(string backend) =>
        Run(NUnitTestCase.YoloModels, backend);

    [Test]
    [Category("VisionIntegration")]
    [Explicit("Runs the bundled semantic coastline model.")]
    public void CoastlineSemModel_decodes_class_index_output() =>
        Run(NUnitTestCase.CoastlineSemModel);

    [Test]
    [Category("GPU")]
    [Explicit("Runs concurrent inference across backends and generates TensorRT engines.")]
    public void InferenceMatrix_runs_concurrent_backend_pairs() => Run(NUnitTestCase.InferenceMatrix);

    [Test]
    [Category("RuntimeIntegration")]
    [Explicit("Runs native dependency checks and opens the runtime settings dialog.")]
    public void RuntimeEnvironment_reports_dependencies_and_refreshes() => Run(NUnitTestCase.RuntimeEnvironment);

    [Test]
    [Category("UI")]
    public void Themes_apply_to_workbench_and_catalog_views() => Run(NUnitTestCase.Themes);

    [Test]
    [Category("UI")]
    public void AccentThemes_apply_saved_accent_colors() => Run(NUnitTestCase.AccentThemes);

    [Test]
    [Category("NativeIntegration")]
    public void ModuleHotkeys_capture_conflicts_and_persist() => Run(NUnitTestCase.ModuleHotkeys);

    [Test]
    [Category("NativeIntegration")]
    public void StopAllHotkey_dispatches_quietly_and_preserves_conflicting_bindings() => Run(NUnitTestCase.StopAllHotkey);

    [Test]
    [Category("UI")]
    public void Logs_display_entries_and_handle_shutdown() => Run(NUnitTestCase.Logs);

    [Test]
    [Category("UI")]
    public void Layout_matches_expected_page_and_dialog_geometry() => Run(NUnitTestCase.LayoutUi);

    [Test]
    [Category("UI")]
    public void FishingRunSwitches_use_two_columns_and_persist_footprint_settings() =>
        Run(NUnitTestCase.FishingRunSwitches);

    [Test]
    [Category("UI")]
    public void FriendlyDailyPage_hosts_per_neighbor_controls_outside_the_Run_page() =>
        Run(NUnitTestCase.FriendlyDailyPage);

    [Test]
    [Category("UI")]
    public void FriendlyDailyExpeditionSettings_fit_and_show_three_independent_slots() =>
        Run(NUnitTestCase.FriendlyDailyExpeditionSettings);

    [Test]
    [Category("UI")]
    public void FriendlyDailyOverlay_tracks_running_status_and_respects_idle_visibility() =>
        Run(NUnitTestCase.FriendlyDailyOverlay);

    [Test]
    [Category("UI")]
    public void Fishing_tutorial_image_is_below_lake_fishing_detail() =>
        Run(NUnitTestCase.FishingTutorialImage);

    [Test]
    [Category("UI")]
    public void SharedControls_render_expected_states() => Run(NUnitTestCase.SharedControls);

    [Test]
    [Category("UI")]
    public void SwitchInteraction_updates_the_view_model() => Run(NUnitTestCase.SwitchInteraction);

    [Test]
    [Category("UI")]
    public void TabTransitions_preserve_input_and_hit_testing() => Run(NUnitTestCase.TabTransitions);

    [Test]
    [Category("Vision")]
    public void FishingImageSearch_matches_templates_and_ocr_regions() => Run(NUnitTestCase.FishingImageSearch);

    [Test]
    [Category("Unit")]
    public void Cooking_maps_reference_coordinates_and_matches_multi_size_templates() => Run(NUnitTestCase.Cooking);

    [Test]
    [Category("VisionIntegration")]
    [Explicit("Runs OCR inference using the bundled model assets.")]
    public void FishingNewCatchOcr_recognizes_the_game_notification() => Run(NUnitTestCase.FishingNewCatchOcr);

    [Test]
    [Category("Unit")]
    public void NvidiaGpuCompatibility_checks_driver_and_architecture_limits() =>
        Run(NUnitTestCase.NvidiaGpuCompatibility);

    [TestCaseSource(nameof(RecordedFrameCases))]
    public void RecordedFrames_match_expected_vision_results(string[] paths) =>
        Run(NUnitTestCase.RecordedFrames, [Path.Combine(AppContext.BaseDirectory, "assets"), .. paths]);

    [Test]
    [Category("Vision")]
    public void FishingRedLine_rejects_inconsistent_segment_slopes() =>
        Run(NUnitTestCase.FishingRedLineSlopeConsistency);

    private static IEnumerable<TestCaseData> RecordedFrameCases()
    {
        var configuredPaths = Environment.GetEnvironmentVariable("XXB_RECORDED_FRAME_PATHS");
        if (string.IsNullOrWhiteSpace(configuredPaths))
            yield break;

        var paths = configuredPaths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        if (paths.Length != 0)
            yield return new TestCaseData(paths)
                .SetName("RecordedFrames_match_configured_vision_samples")
                .SetCategory("VisionIntegration");
    }

    private static void Run(NUnitTestCase testCase, params string[] arguments)
    {
        var assemblyPath = typeof(Program).Assembly.Location;
        var executablePath = Path.ChangeExtension(assemblyPath, ".exe");
        Assert.That(File.Exists(executablePath), Is.True,
            $"Test helper executable was not generated next to {assemblyPath}.");

        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("--nunit-test");
        startInfo.ArgumentList.Add(testCase.ToString());
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        Assert.That(process, Is.Not.Null, $"Could not start isolated test process for {testCase}.");
        var output = process!.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        var timeout = testCase is NUnitTestCase.InferenceMatrix or NUnitTestCase.YoloModels or NUnitTestCase.FishingTensorRtReuse
            ? 900_000
            : DefaultTimeoutMilliseconds;

        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"Isolated test {testCase} exceeded {timeout / 1000} seconds.");
        }

        Task.WaitAll(output, error);
        if (!string.IsNullOrWhiteSpace(output.Result))
            TestContext.Progress.WriteLine(output.Result);
        Assert.That(process.ExitCode, Is.Zero,
            $"Isolated test {testCase} failed.{Environment.NewLine}{output.Result}{Environment.NewLine}{error.Result}");
    }
}
