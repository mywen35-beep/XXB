using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Capture;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestFriendlyDailyPage(MainWindow window, WorkbenchViewModel viewModel)
    {
        var normalWidth = window.Width;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        var pageScroll = (ScrollViewer)window.FindName("PageScroll");
        var navigation = FindVisual<Button>(window,
            button => AutomationProperties.GetAutomationId(button) == "FriendlyDailyNavigation")
            ?? throw new InvalidOperationException("The Friendly Daily sidebar entry was not rendered.");
        var sidebar = FindVisual<ScrollViewer>(window,
            scroll => FindVisual<Button>(scroll, button => ReferenceEquals(button, navigation)) is not null);
        var settings = FindVisual<Button>(window, button => Equals(button.CommandParameter, "Settings"));
        Check(sidebar is { VerticalScrollBarVisibility: ScrollBarVisibility.Auto } &&
            settings is { IsVisible: true } &&
            settings.TranslatePoint(new Point(0, settings.ActualHeight), window).Y <= window.ActualHeight &&
            FindVisual<Button>(sidebar, button => ReferenceEquals(button, settings)) is null,
            "the sidebar scrolls independently of the pinned Settings button");

        navigation.Command.Execute(navigation.CommandParameter);
        window.UpdateLayout();
        Check(viewModel.Page == "FriendlyDaily" && Selector.GetIsSelected(navigation),
            "the sidebar entry opens and selects the Friendly Daily page");
        var tabs = FindVisual<SlidingTabControl>(window,
            control => AutomationProperties.GetAutomationId(control) == "FriendlyDailyTabs")
            ?? throw new InvalidOperationException("The Friendly Daily tabs were not rendered.");
        Check(tabs.SelectedIndex == 0 &&
            tabs.Items.OfType<TabItem>().Select(tab => tab.Header).SequenceEqual(new[] { "友邻列表", "高级设置" }),
            "the Friendly Daily list opens before its advanced settings");
        var list = FindVisual<ItemsControl>(window,
            control => AutomationProperties.GetAutomationId(control) == "FriendlyDailyNeighbors")
            ?? throw new InvalidOperationException("The Friendly Daily list was not rendered.");
        var add = FindVisual<Button>(window,
            button => AutomationProperties.GetAutomationId(button) == "AddFriendlyDailyNeighbor")
            ?? throw new InvalidOperationException("The Add Neighbor button was not rendered.");
        var navigate = FindVisual<ToggleSwitch>(window,
            toggle => AutomationProperties.GetAutomationId(toggle) == "FriendlyDailyNavigateSwitch")
            ?? throw new InvalidOperationException("The global navigation switch was not rendered.");
        Check(PumpUntil(() => list.IsLoaded && navigate.IsLoaded && add.IsLoaded, 1500),
            "the Friendly Daily controls are loaded before editing settings");
        Check(navigate.IsChecked == false && navigate.TranslatePoint(new Point(), pageScroll).Y <
            list.TranslatePoint(new Point(), pageScroll).Y, "the global navigation switch is off and above the list");
        navigate.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Check(viewModel.Session.FriendlyDailyNavigate, "the global navigation switch updates the module setting");
        add.Command.Execute(null);
        add.Command.Execute(null);
        window.UpdateLayout();
        Check(list.Items.Count == 2, "two added neighbors appear in the configuration page");
        var row = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(0);
        var picker = FindVisual<ComboBox>(row, box => AutomationProperties.GetName(box) == "友邻姓名")
            ?? throw new InvalidOperationException("The neighbor picker was not rendered.");
        Check(PumpUntil(() => picker.IsLoaded, 1500), "the added neighbor row is loaded before editing");
        var steps = Descendants(row).OfType<CheckBox>().ToArray();
        var chatSettings = FindVisual<ToggleButton>(row,
            button => AutomationProperties.GetAutomationId(button) == "FriendlyDailyChatSettings")
            ?? throw new InvalidOperationException("The chat settings gear was not rendered.");
        var chatPopup = FindVisual<Popup>(row, popup => ReferenceEquals(popup.PlacementTarget, chatSettings))
            ?? throw new InvalidOperationException("The chat settings popup was not rendered.");
        var giftPage = FindVisual<ComboBox>(row, box => AutomationProperties.GetName(box) == "礼物页数")
            ?? throw new InvalidOperationException("The gift page selector was not rendered.");
        var capture = FindVisual<Button>(row, button => AutomationProperties.GetName(button) == "截取礼物截图")
            ?? throw new InvalidOperationException("The gift capture button was not rendered.");
        var remove = FindVisual<Button>(row, button => AutomationProperties.GetName(button) == "移除此友邻")
            ?? throw new InvalidOperationException("The Remove Neighbor button was not rendered.");
        double Left(FrameworkElement control) => control.TranslatePoint(new Point(), pageScroll).X;
        double Top(FrameworkElement control) => control.TranslatePoint(new Point(), pageScroll).Y;
        double Right(FrameworkElement control) =>
            control.TranslatePoint(new Point(control.ActualWidth, 0), pageScroll).X;
        TextBlock Header(string text) => FindVisual<TextBlock>(pageScroll, block => block.Text == text && block.IsVisible)
            ?? throw new InvalidOperationException($"The {text} column header was not rendered.");
        var neighborHeader = Header("友邻");
        var stepsHeader = Header("步骤");
        var specialHeader = Header("专属");
        var clear = FindVisual<Button>(row, button => AutomationProperties.GetName(button) == "清除礼物截图")
            ?? throw new InvalidOperationException("The Clear Gift button was not rendered.");
        double ChatGiftGap() => Left(steps[1]) - Right(chatSettings);
        bool NeighborGapFits() => Left(steps[0]) - Right(picker) is >= 16 and <= 20;
        bool RemoveAtRowEnd() => Right(steps[2]) <= Left(remove) &&
            Math.Abs(Right(remove) - Right(row)) <= 1 && Right(remove) <= pageScroll.ViewportWidth + 1;
        Check(steps.Select(step => step.Content).SequenceEqual(new[] { "闲聊", "礼物", "好运猜石" }) &&
            steps[2].Visibility == Visibility.Visible &&
            NeighborGapFits() && ChatGiftGap() is >= 26 and <= 30 &&
            Right(steps[0]) <= Left(chatSettings) && Math.Abs(Top(steps[0]) - Top(steps[1])) <= 1 &&
            (Right(steps[1]) < Left(giftPage) || Top(giftPage) >= Top(steps[1]) + steps[1].ActualHeight - 1) &&
            Right(giftPage) < Left(capture) &&
            Right(capture) <= Left(clear) && Right(clear) <= Left(steps[2]) &&
            RemoveAtRowEnd(),
            $"compact gift controls fit (gear/gift gap {ChatGiftGap()}, gift right {Right(steps[1])}, " +
            $"chat right {Right(steps[0])}, gear {Left(chatSettings)}-{Right(chatSettings)}, gift left {Left(steps[1])}, " +
            $"page {Left(giftPage)}-{Right(giftPage)}, capture {Left(capture)}-{Right(capture)}, " +
            $"clear {Left(clear)}-{Right(clear)}, special {Left(steps[2])}-{Right(steps[2])}, " +
            $"remove {Left(remove)}-{Right(remove)}, viewport {pageScroll.ViewportWidth})");
        bool HeadersAlign() => Math.Abs(Left(neighborHeader) - Left(picker)) <= 1 &&
            Math.Abs(Left(stepsHeader) - Left(steps[0])) <= 1 &&
            Math.Abs(Left(specialHeader) - Left(steps[2])) <= 1;
        Check(HeadersAlign(), "the neighbor, steps, and special headers align at minimum width");
        foreach (var width in new[] { normalWidth, normalWidth + 280 })
        {
            window.Width = width;
            window.UpdateLayout();
            var specialGap = Left(steps[2]) - Right(clear);
            Check(HeadersAlign() && NeighborGapFits() && RemoveAtRowEnd() &&
                Right(steps[1]) < Left(giftPage) && Math.Abs(Top(giftPage) - Top(steps[1])) <= 1 &&
                Math.Abs(ChatGiftGap() - specialGap) <= 2,
                $"the gaps match and remove stays at the row end at width {width} " +
                $"(gear/gift gap {ChatGiftGap()}, clear/special gap {specialGap})");
        }
        window.Width = window.MinWidth;
        window.UpdateLayout();

        chatSettings.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Check(PumpUntil(() => chatPopup.IsOpen, 1000), "the gear opens the chat settings popup");
        var chatCount = FindVisual<IntegerBox>(chatPopup.Child,
            input => AutomationProperties.GetAutomationId(input) == "FriendlyDailyChatCount")
            ?? throw new InvalidOperationException("The chat count input was not rendered.");
        Check(chatCount.Value == 1 && chatCount.Minimum == 1, "chat count defaults to one and is positive");
        chatCount.Text = "3";
        Check(viewModel.Session.FriendlyDailyNeighbors is [{ Chat: false, ChatCount: 3 }, { ChatCount: 1 }],
            "editing chat count affects only the selected row without enabling chat");
        chatCount.Text = "abc";
        Check(chatCount.HasInputError && viewModel.Session.FriendlyDailyNeighbors[0].ChatCount == 3,
            "invalid input does not overwrite the saved chat count");
        chatCount.Text = "3";
        chatSettings.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Check(!chatPopup.IsOpen, "the gear can close the chat settings popup");

        Check(giftPage.Items.OfType<FriendlyDailyRow.GiftPageChoice>().Select(choice => choice.Label)
            .SequenceEqual(new[] { "消耗品", "种植及材料", "生物" }) &&
            giftPage.SelectedIndex == -1 && !capture.IsEnabled,
            "the three categories start unselected and capture is disabled");
        var selectByMouse = typeof(ComboBox).GetMethod("NotifyComboBoxItemMouseUp", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The WPF dropdown mouse selection handler was not found.");
        giftPage.SetCurrentValue(ComboBox.IsDropDownOpenProperty, true);
        Check(PumpUntil(() => giftPage.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem, 1000),
            "the dropdown renders a selectable gift category");
        selectByMouse.Invoke(giftPage, [giftPage.ItemContainerGenerator.ContainerFromIndex(1)]);
        Check(PumpUntil(() => capture.IsEnabled && viewModel.Session.FriendlyDailyNeighbors is
                [{ GiftPage: FriendlyDailyGiftPage.PlantingMaterials }, { GiftPage: null }], 1000),
            "selecting a category enables capture and changes only the selected neighbor");

        steps[0].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        steps[1].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        steps[2].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Check(viewModel.Session.FriendlyDailyNeighbors is [{ Chat: true, Gift: true, Special: true }, { Chat: false, Gift: false, Special: false }],
            "step checkboxes update only the selected neighbor");

        var original = viewModel.Session.FriendlyDailyNeighbors[0].Name;
        var other = viewModel.Session.FriendlyDailyNeighbors[1].Name;
        const string next = "缇卡";
        void ChangeNeighbor(string previous, string name)
        {
            Check(PumpUntil(() => picker.IsLoaded, 1000), "the neighbor picker is loaded before opening");
            picker.SetCurrentValue(ComboBox.IsDropDownOpenProperty, true);
            Check(PumpUntil(() => picker.ItemContainerGenerator.ContainerFromItem(name) is ComboBoxItem, 1000),
                $"the dropdown renders a selectable neighbor (open={picker.IsDropDownOpen}, items={picker.Items.Count})");
            var item = (ComboBoxItem)picker.ItemContainerGenerator.ContainerFromItem(name);
            // Exercise the same selection transaction as a popup mouse click without moving the system cursor.
            selectByMouse.Invoke(picker, [item]);
            Check(viewModel.Session.FriendlyDailyNeighbors[0].Name == previous,
                "mouse selection completes before the view model commits the change");
            Check(PumpUntil(() => viewModel.Session.FriendlyDailyNeighbors[0].Name == name, 1000),
                "the changed neighbor is saved after selection");
            window.UpdateLayout();
            Check(ReferenceEquals(list.ItemContainerGenerator.ContainerFromIndex(0), row) &&
                Equals(picker.SelectedItem, name) &&
                viewModel.Session.FriendlyDailyNeighbors is [{ Chat: true, Gift: true, GiftPage: null }, { Chat: false, Gift: false }] &&
                giftPage.SelectedIndex == -1 && !capture.IsEnabled &&
                viewModel.Session.FriendlyDailyNeighbors[1].Name == other &&
                !picker.Items.Contains(other),
                "changing neighbor keeps the row, selection, step flags and unique choices");
            var secondRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(1);
            var secondPicker = FindVisual<ComboBox>(secondRow, box => AutomationProperties.GetName(box) == "友邻姓名");
            Check(secondPicker is not null && Equals(secondPicker.SelectedItem, other) &&
                secondPicker.Items.Contains(previous) && !secondPicker.Items.Contains(name),
                "the other dropdown releases the old name and excludes the new name");
        }
        ChangeNeighbor(original, next);
        Check(steps[2].Visibility == Visibility.Collapsed && steps[2].IsChecked == false &&
            !viewModel.Session.FriendlyDailyNeighbors[0].Special,
            "a neighbor without a special step has no visible checkbox or saved selection");
        var otherSpecial = FindVisual<CheckBox>((FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(1),
            step => Equals(step.Content, "探险"));
        Check(otherSpecial is { IsVisible: true } && Math.Abs(Left(specialHeader) - Left(otherSpecial)) <= 1,
            "a blank special cell does not shift the next row's checkbox");
        ChangeNeighbor(next, original);
        Check(steps[2].Visibility == Visibility.Visible && Equals(steps[2].Content, "好运猜石") &&
            steps[2].IsChecked == false, "switching back restores the named checkbox without a stale selection");

        remove.Command.Execute(null);
        Check(viewModel.Session.FriendlyDailyNeighbors is [{ Chat: false, Gift: false }],
            "removing a row preserves the other neighbor");
        Check(navigate.IsChecked == true && viewModel.Session.FriendlyDailyNavigate,
            "editing neighbors does not change the global navigation setting");
        navigate.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Check(!viewModel.Session.FriendlyDailyNavigate, "the global navigation switch can be turned off");

        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
        window.UpdateLayout();
        var speed = FindVisual<IntegerBox>(tabs,
            box => AutomationProperties.GetAutomationId(box) == "FriendlyDailyMouseSpeed");
        var down = FindVisual<IntegerBox>(tabs,
            box => AutomationProperties.GetAutomationId(box) == "FriendlyDailyInitialDown");
        var review = FindVisual<ToggleSwitch>(tabs,
            toggle => AutomationProperties.GetAutomationId(toggle) == "FriendlyDailyReviewSwitch")
            ?? throw new InvalidOperationException("The Friendly Daily review switch was not rendered.");
        Check(speed is { IsEnabled: true } && down is { IsEnabled: true } && add.Visibility == Visibility.Collapsed,
            "the settings tab has both inputs without exposing the list-only add button");
        Check(review.IsEnabled && review.IsChecked == true && Top(review) + review.ActualHeight <= Top(speed!),
            "the review switch is enabled, on by default, and above the inputs");
        review.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Check(!viewModel.Session.FriendlyDailyReviewEnabled && !viewModel.Session.FriendlyDailyNavigate,
            "the review switch turns off independently of navigation");
        review.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Check(viewModel.Session.FriendlyDailyReviewEnabled, "the review switch can be turned back on");
        speed!.SetCurrentValue(IntegerBox.ValueProperty, 1150);
        down!.SetCurrentValue(IntegerBox.ValueProperty, 310);
        Check(viewModel.Session.FriendlyDailyNavigation == new FriendlyDailyNavigationOptions(1150, 310),
            "both navigation inputs update their respective setting");

        viewModel.Navigate.Execute("Run");
        viewModel.SelectedModule = viewModel.FriendlyDaily;
        window.UpdateLayout();
        Check(FindVisual<ItemsControl>(window,
                control => AutomationProperties.GetAutomationId(control) == "FriendlyDailyNeighbors") is null &&
            FindVisual<Button>(window, button => ReferenceEquals(button.Command, viewModel.FriendlyDaily.Toggle)) is not null,
            "the Run page keeps the module toggle without duplicating its configuration list");
    }

    private static void TestFriendlyDailyExpeditionSettings()
    {
        var app = new App();
        app.InitializeComponent();
        try
        {
            var session = new PreviewSession();
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            session.SetFriendlyDailyNeighbors([
                new("萨飞里", ExpeditionScreenshots: new(first, second, null)), new("蛮蛮", Special: true)
            ]);
            var workbench = new WorkbenchViewModel(session);
            var content = new ContentPresenter
            {
                Content = workbench.FriendlyDaily,
                ContentTemplate = (DataTemplate)app.FindResource("FriendlyDailyList")
            };
            foreach (var width in new[] { 500, 850 })
            {
                content.Measure(new Size(width, 400));
                content.Arrange(new Rect(0, 0, width, content.DesiredSize.Height));
                content.UpdateLayout();
                var gears = Descendants(content).OfType<ToggleButton>()
                    .Where(button => AutomationProperties.GetAutomationId(button) == "FriendlyDailyExpeditionSettings").ToArray();
                Check(gears.Length == 2 && gears[0].Visibility == Visibility.Visible && gears[1].Visibility == Visibility.Collapsed,
                    $"the expedition gear appears only for Safiri, even when the activity is unchecked " +
                    $"({string.Join(", ", gears.Select(gear => gear.Visibility))})");
                var remove = FindVisual<Button>(content, button => button.DataContext == gears[0].DataContext &&
                    AutomationProperties.GetName(button) == "移除此友邻")!;
                var check = FindVisual<CheckBox>(content, item => Equals(item.Content, "探险"))!;
                var right = gears[0].TranslatePoint(new Point(gears[0].ActualWidth, 0), content).X;
                Check(check.TranslatePoint(new Point(check.ActualWidth, 0), content).X <=
                    gears[0].TranslatePoint(new Point(), content).X &&
                    right <= remove.TranslatePoint(new Point(), content).X,
                    $"the expedition gear fits between the checkbox and remove button at width {width}");

                var sparring = FindVisual<CheckBox>(content, item => Equals(item.Content, "切磋（未实装）"))!;
                var sparringText = FindVisual<TextBlock>(sparring, text => text.Text == "切磋（未实装）")!;
                var sparringColumn = (FrameworkElement)VisualTreeHelper.GetParent(sparring);
                Check(sparring.IsChecked == true && sparringText.ActualHeight > sparringText.FontSize * 1.5 &&
                    sparring.ActualWidth <= sparringColumn.ActualWidth + 1,
                    $"the unimplemented sparring label wraps inside its column at width {width}");

                var popup = FindVisual<Popup>(content, value => ReferenceEquals(value.PlacementTarget, gears[0]))!;
                var panel = (FrameworkElement)popup.Child;
                panel.Measure(new Size(300, 250));
                panel.Arrange(new Rect(panel.DesiredSize));
                var slots = FindVisual<ItemsControl>(panel, control =>
                    AutomationProperties.GetAutomationId(control) == "FriendlyDailyExpeditionSlots")!;
                Check(slots.Items.OfType<FriendlyDailyRow.ExpeditionScreenshotSlot>().Select(slot => slot.Label)
                    .SequenceEqual(new[] { "补给1", "补给2", "物资" }), "the popup has three ordered screenshot slots");
                var capture = Descendants(slots).OfType<Button>().Where(button =>
                    AutomationProperties.GetName(button).StartsWith("截取或替换", StringComparison.Ordinal)).ToArray();
                var clear = Descendants(slots).OfType<Button>().Where(button =>
                    AutomationProperties.GetName(button).StartsWith("清除", StringComparison.Ordinal)).ToArray();
                Check(capture.Length == 3 && capture.All(button => button.IsEnabled) &&
                    clear.Select(button => button.IsEnabled).SequenceEqual(new[] { true, true, false }),
                    "each slot has its own capture and clear buttons, enabled independently of the gift page");
                if (width == 850)
                {
                    clear[0].Command.Execute(null);
                    Check(session.FriendlyDailyNeighbors[0].ExpeditionScreenshots == new FriendlyDailyExpeditionScreenshots(null, second, null),
                        "clearing the first slot preserves the second");
                }
            }
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void TestFriendlyDailyOverlay()
    {
        var app = new App();
        app.InitializeComponent();
        var title = $"Friendly Daily overlay {Guid.NewGuid():N}";
        using var target = StartWindowTarget(title);

        RunningStatusOverlayView[] Overlays() => app.Windows.OfType<Window>()
            .Select(window => window.Content).OfType<Grid>()
            .SelectMany(grid => grid.Children.OfType<RunningStatusOverlayView>()).ToArray();
        static IEnumerable<TextBlock> OverlayText(DependencyObject root) => root is TextBlock text
            ? [text]
            : LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(OverlayText);
        bool HasText(RunningStatusOverlayView overlay, string text) =>
            OverlayText(overlay).Any(block => block.Text == text);
        string[] DetailLines(RunningStatusOverlayView overlay) =>
            OverlayText(overlay).FirstOrDefault(block =>
                block.Text.StartsWith("运行状态：", StringComparison.Ordinal))?.Parent is StackPanel details
            ? details.Children.OfType<TextBlock>().Select(block => block.Text).ToArray()
            : [];
        WorkbenchViewModel? viewModel = null;

        try
        {
            using var capture = new PrintWindowCapture();
            var identity = WaitForTarget(capture, target, title);
            Check(WindowGeometry.TryResolveWindow(identity, out var handle, out var processId),
                "Friendly Daily: resolve the test game window by identity");
            var session = new FriendlyDailyOverlaySession(identity,
                new CapturedFrame(0, 1, 1, new byte[4], handle, processId));
            viewModel = new WorkbenchViewModel(session);
            Check(Overlays().Length == 0, "Friendly Daily: the idle overlay starts hidden");
            session.SetModuleRunning(ModuleId.FriendlyDaily, true);
            Check(PumpUntil(() => Overlays() is [var visual, var interactive] &&
                HasText(visual, "友邻日常运行中") && HasText(interactive, "友邻日常运行中"), 1500),
                $"Friendly Daily: both overlay layers mount even when idle display is disabled (layers={Overlays().Length})");
            var overlay = Overlays()[0];
            Check(RunningStatusOverlayView.GetIsDetailsExpanded(overlay) &&
                DetailLines(overlay).SequenceEqual(
                    ["运行状态：等待友邻提示（剩余 2 位）", "待完成友邻：热贝尔、云果", "已完成友邻：无"]),
                $"Friendly Daily: details show only the three requested lines (lines={string.Join(" | ", DetailLines(overlay))})");

            session.SetPhase("云果：查找礼物");
            Check(PumpUntil(() => HasText(overlay, "运行状态：云果：查找礼物") &&
                    HasText(overlay, "待完成友邻：热贝尔、云果"), 1000),
                "Friendly Daily: the current neighbor remains pending during its steps");
            session.Complete("云果");
            Check(PumpUntil(() => HasText(overlay, "待完成友邻：热贝尔") &&
                    HasText(overlay, "已完成友邻：云果"), 1000),
                "Friendly Daily: a completed neighbor moves between lists");
            session.Complete("热贝尔");
            Check(PumpUntil(() => HasText(overlay, "待完成友邻：无") &&
                    HasText(overlay, "已完成友邻：云果、热贝尔"), 1000),
                "Friendly Daily: all completed names appear in completion order");

            session.SetModuleRunning(ModuleId.FriendlyDaily, false);
            Check(Overlays().Length == 0, "Friendly Daily: stopping hides the layer with idle display disabled");
            session.SetModuleRunning(ModuleId.FriendlyDaily, true);
            Check(PumpUntil(() => Overlays() is [var restarted, _] &&
                    HasText(restarted, "待完成友邻：热贝尔、云果") && HasText(restarted, "已完成友邻：无"), 1000),
                "Friendly Daily: a new run resets both lists");
            session.SetRunningOverlayAppearance(session.RunningOverlayAppearance with { ShowWhenIdle = true });
            session.SetModuleRunning(ModuleId.FriendlyDaily, false);
            Check(PumpUntil(() => Overlays() is [var idle, _] && HasText(idle, "无运行模块"), 1500),
                "Friendly Daily: stopping restores idle content when idle display is enabled");
        }
        finally
        {
            viewModel?.DisposeFloatingOverlay();
            CloseWindowTarget(target);
            app.Shutdown();
        }
    }

    private sealed class FriendlyDailyOverlaySession(WindowIdentity target, CapturedFrame frame) : IWorkbenchSession
    {
        private bool running;
        private string phase = "待启动";
        private long sequence;
        public event EventHandler? Changed;
        public event Action<LogEntry>? LogAdded { add { } remove { } }
        public event Action? DanceJudgmentCountsChanged { add { } remove { } }
        public WindowTarget Target { get; } = new("test", "Overlay target");
        public IReadOnlyList<WindowTarget> Targets => [Target];
        public bool SafeMode => false;
        public bool PreviewVisible => false;
        public bool RunningStatusOverlayEnabled => true;
        public RunningOverlayOptions RunningOverlayAppearance { get; private set; } =
            RunningOverlayOptions.Default with { ShowWhenIdle = false, AnimateTransitions = false };
        public WindowIdentity FloatingOverlayTarget => target;
        public CapturedFrame? LatestCapturedFrame => running ? frame with { Sequence = ++sequence } : null;
        public IReadOnlyList<LogEntry> Logs => [];
        public IReadOnlyList<RecognitionCountGroup> RecognitionGroups => [];
        public IReadOnlyList<FriendlyDailyNeighbor> FriendlyDailyNeighbors { get; } =
            [new("热贝尔", Chat: true), new("伊佐奇", Special: true), new("云果", Gift: true)];
        public IReadOnlyList<string> FriendlyDailyCompletedNeighbors { get; private set; } = [];
        public ModuleState GetModule(ModuleId module) => module == ModuleId.FriendlyDaily
            ? new(module, running, phase)
            : new(module, false, "待启动");
        public ModuleHotkey? GetModuleHotkey(ModuleId module) => null;
        public InferenceOptions GetInference(InferenceTask task) => new(Backend.CPU, 50);
        public string? ApplyRegion(RecognitionRegion kind, WindowRegion region) => null;
        public void SetModuleHotkey(ModuleId module, ModuleHotkey? hotkey) { }
        public void SelectTarget(WindowTarget value) { }
        public void SetInference(InferenceTask task, InferenceOptions options) { }
        public void SetSafeMode(bool enabled) { }
        public void SetPreview(bool enabled) { }
        public void StopAll() => SetModuleRunning(ModuleId.FriendlyDaily, false);
        public void SetModuleRunning(ModuleId module, bool value)
        {
            if (module != ModuleId.FriendlyDaily)
                return;
            running = value;
            if (value)
                FriendlyDailyCompletedNeighbors = [];
            SetPhase(value ? "等待友邻提示（剩余 2 位）" : "已停止");
        }
        public void Complete(string name)
        {
            FriendlyDailyCompletedNeighbors = [..FriendlyDailyCompletedNeighbors, name];
            Changed?.Invoke(this, EventArgs.Empty);
        }
        public void SetPhase(string value)
        {
            phase = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        public void SetRunningOverlayAppearance(RunningOverlayOptions options)
        {
            RunningOverlayAppearance = options;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static void TestFishingRunSwitches()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"fishing-run-switches-{Guid.NewGuid():N}");
        var app = new App();
        app.InitializeComponent();
        var store = new PortableStore(root);
        using var session = new WorkingSession(store);
        var viewModel = new WorkbenchViewModel(session);
        var window = new MainWindow { DataContext = viewModel, Width = 730, Height = 505 };
        app.MainWindow = window;
        try
        {
            viewModel.SelectedModule = viewModel.Fishing;
            window.Show();
            window.UpdateLayout();
            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            var switches = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "CommonFishingSwitches")
                ?? throw new InvalidOperationException("The fishing switches were not rendered.");
            var toggles = switches.Children.OfType<ToggleSwitch>().ToArray();
            Check(toggles.Length == 4 &&
                toggles.Select(toggle => toggle.Content).SequenceEqual(
                    new[] { "体力", "识别统计", "月/季卡跳过", "足迹领取" }),
                "Run detail exposes the four fishing switches with the updated card label");
            foreach (var width in new[] { 730d, 1060d })
            {
                window.Width = width;
                window.UpdateLayout();
                var positions = toggles.Select(toggle => toggle.TranslatePoint(new Point(), switches)).ToArray();
                Check(positions[0].X < positions[1].X && positions[2].X < positions[3].X &&
                    Math.Abs(positions[0].Y - positions[1].Y) <= 1 &&
                    Math.Abs(positions[2].Y - positions[3].Y) <= 1 &&
                    positions[0].Y < positions[2].Y,
                    $"the four switches use two aligned rows and columns at window width {width}");
                var switchOrigin = switches.TranslatePoint(new Point(), pageScroll);
                Check(switchOrigin.X >= 0 &&
                    switchOrigin.X + switches.ActualWidth <= pageScroll.ViewportWidth + 1,
                    $"the switch grid fits the viewport at width {width} " +
                    $"(left={switchOrigin.X}, width={switches.ActualWidth}, viewport={pageScroll.ViewportWidth})");
                foreach (var toggle in toggles)
                {
                    var label = FindVisual<TextBlock>(toggle, text => text.Text == toggle.Content?.ToString())
                        ?? throw new InvalidOperationException("A switch label was not rendered.");
                    var labelOrigin = label.TranslatePoint(new Point(), toggle);
                    Check(labelOrigin.X + label.ActualWidth <= toggle.ActualWidth + 1,
                        $"the {toggle.Content} label fits its switch at window width {width}");
                }
            }

            var footprint = toggles.Single(toggle => Equals(toggle.Content, "足迹领取"));
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            window.UpdateLayout();
            Check(session.FishingOptions.FootprintClaimEnabled &&
                viewModel.Fishing.FootprintClaimEnabled,
                "the Run detail footprint switch writes through to fishing settings");
            session.SaveFishingTemplate("运行页足迹开关测试", false);
            Check(viewModel.Fishing.FishingEnabledSteps.Contains("足迹领取"),
                "the selected template summary includes the saved footprint setting");
            session.SetFishingOptions(session.FishingOptions with { FootprintClaimEnabled = false });
            window.UpdateLayout();
            Check(footprint.IsChecked == false,
                "external fishing settings refresh the Run detail footprint switch");
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, true);

            viewModel.Navigate.Execute("Fishing");
            window.UpdateLayout();
            var tabs = FindVisual<TabControl>(window, control =>
                control.Items.OfType<TabItem>().Any(item => Equals(item.Header, "足迹领取")))
                ?? throw new InvalidOperationException("The fishing tabs were not rendered.");
            tabs.SetCurrentValue(Selector.SelectedItemProperty,
                tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, "足迹领取")));
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(tabs, toggle => toggle.IsVisible) is null,
                "the Footprint Claim tab has no duplicate enable switch");
            var hour = FindVisual<IntegerBox>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "FootprintClaimHour")
                ?? throw new InvalidOperationException("The footprint hour field was not rendered.");
            var minute = FindVisual<IntegerBox>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "FootprintClaimMinute")
                ?? throw new InvalidOperationException("The footprint minute field was not rendered.");
            hour.SetCurrentValue(IntegerBox.ValueProperty, 5);
            minute.SetCurrentValue(IntegerBox.ValueProperty, 58);
            Check(session.FishingOptions.FootprintClaimTime == new TimeOnly(5, 58),
                "the Footprint Claim tab still configures the daily claim time");

            session.SetFishingOptions(session.FishingOptions with { AutoPatrol = true, PatrolMethod = PatrolMethod.Coastline });
            tabs.SetCurrentValue(Selector.SelectedItemProperty,
                tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, "寻路")));
            window.UpdateLayout();
            var earlyFish = FindVisual<ToggleSwitch>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "FishingEarlyFishAfterBiteSwitch")
                ?? throw new InvalidOperationException("The early fish switch was not rendered.");
            var patrolMethod = FindVisual<ComboBox>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "PatrolMethod")
                ?? throw new InvalidOperationException("The patrol method selector was not rendered.");
            Check(earlyFish.Visibility == Visibility.Collapsed, "the early fish switch starts hidden with Coastline patrol");

            patrolMethod.SetCurrentValue(Selector.SelectedIndexProperty, (int)PatrolMethod.WhiteLine);
            window.UpdateLayout();
            Check(session.PatrolMethod == PatrolMethod.WhiteLine, "the patrol method selector switches to White Line");
            Check(earlyFish is { IsVisible: true, IsEnabled: true, IsChecked: false },
                "the early fish switch is visible and initially off with White Line patrol");
            earlyFish.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Check(session.FishingOptions.EarlyFishAfterBite, "the early fish switch writes through to settings");

            patrolMethod.SetCurrentValue(Selector.SelectedIndexProperty, (int)PatrolMethod.Coastline);
            window.UpdateLayout();
            Check(session.PatrolMethod == PatrolMethod.Coastline && earlyFish.Visibility == Visibility.Collapsed,
                "switching to Coastline patrol hides the early fish switch");
            Check(session.FishingOptions.EarlyFishAfterBite, "hiding the early fish switch keeps its setting");
            patrolMethod.SetCurrentValue(Selector.SelectedIndexProperty, (int)PatrolMethod.WhiteLine);
            window.UpdateLayout();
            Check(session.PatrolMethod == PatrolMethod.WhiteLine && earlyFish is { IsVisible: true, IsChecked: true },
                "switching back to White Line patrol shows the previous early fish selection");

            using var restored = new WorkingSession(store);
            Check(restored.FishingOptions.FootprintClaimEnabled &&
                restored.FishingOptions.FootprintClaimTime == new TimeOnly(5, 58),
                "the relocated footprint switch and time persist across sessions");
            Check(restored.FishingOptions.EarlyFishAfterBite, "the early fish switch persists across sessions");
        }
        finally
        {
            window.Close();
            app.Shutdown();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS fishing Run detail switch layout, bindings and footprint time persistence");
    }

    private static void TestLayoutUi()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"layout-ui-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var app = new App();
            app.InitializeComponent();
            Check(((DataTemplate)app.FindResource("ChildRecognitionPage")).LoadContent() is not null &&
                ((DataTemplate)app.FindResource("RecognitionStatisticsBlock")).LoadContent() is not null,
                "the twin recognition page and shared statistics block templates instantiate");
            var store = new PortableStore(Path.Combine(root, "working"));
            using var session = new WorkingSession(store);
            var viewModel = new WorkbenchViewModel(session);
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 730,
                Height = 505
            };
            app.MainWindow = window;
            window.Show();
            window.UpdateLayout();

            var surface = window.Template.FindName("Surface", window) as RoundedClipBorder;
            Check(surface?.Clip is RectangleGeometry clip &&
                clip.RadiusX > 0 &&
                Math.Abs(clip.Rect.Width - surface.ActualWidth) <= 1 &&
                Math.Abs(clip.Rect.Height - surface.ActualHeight) <= 1,
                "main window clips its content to the rounded surface");
            Check(window.CaptionActions is null &&
                window.Template.FindName("MaximizeButton", window) is Button { Visibility: Visibility.Collapsed, ActualWidth: 0 } &&
                window.Template.FindName("MinimizeButton", window) is Button { IsVisible: true },
                "the main title bar has no GitHub or maximize slot and still shows minimize");

            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            Check(Math.Abs(window.ActualWidth - window.MinWidth) <= 1,
                "layout verification uses the minimum main-window width");

            void CheckHorizontalFit(string page)
            {
                viewModel.Navigate.Execute(page);
                window.UpdateLayout();
                var pageContent = FindVisual<ContentControl>(window,
                    control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                    ?? throw new InvalidOperationException("Main page content was not rendered.");
                var overflow = Descendants(pageContent)
                    .OfType<FrameworkElement>()
                    .Where(element => element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0)
                    .Where(element => element is TextBlock or ButtonBase or TextBox or ComboBox)
                    .Select(element => (Element: element, Bounds: element.TranslatePoint(new Point(), pageScroll)))
                    .Where(item => item.Bounds.X < -1 || item.Bounds.X + item.Element.ActualWidth > pageScroll.ViewportWidth + 1)
                    .ToArray();
                Check(overflow.Length == 0,
                    $"{page} keeps visible labels and controls inside the viewport" +
                    (overflow.Length == 0 ? "" : $": {string.Join(", ", overflow.Select(item => item.Element.GetType().Name))}"));
            }

            var titlePositions = new List<Point>();
            var titleRowHeight = (double)app.FindResource("ControlHeight");
            foreach (var (page, title) in new[]
            {
                ("Run", "运行"),
                ("Debug", "日志"),
                ("Fishing", "钓鱼"),
                ("Recognition", "获取统计"),
                ("Wood", "砍树"),
                ("Settings", "设置")
            })
            {
                viewModel.Navigate.Execute(page);
                window.UpdateLayout();
                var pageContent = FindVisual<ContentControl>(window,
                    control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                    ?? throw new InvalidOperationException($"{page} page content was not rendered.");
                var titleBlock = FindVisual<TextBlock>(pageContent,
                    text => text.Text == title && text.Style == app.FindResource("PageTitle"))
                    ?? throw new InvalidOperationException($"The {page} page title was not rendered.");
                var titleRow = page == "Run"
                    ? VisualTreeHelper.GetParent(titleBlock) as FrameworkElement
                    : titleBlock;
                Check(titleRow is not null &&
                    Math.Abs(titleRow.ActualHeight - titleRowHeight) <= 1 &&
                    Math.Abs(titleRow.Margin.Bottom - 16) <= 0.1,
                    $"{page} uses the shared title row height and bottom spacing");
                titlePositions.Add(titleBlock.TranslatePoint(new Point(), pageScroll));
            }
            var firstTitlePosition = titlePositions[0];
            Check(titlePositions.All(position =>
                    Math.Abs(position.X - firstTitlePosition.X) <= 1 &&
                    Math.Abs(position.Y - firstTitlePosition.Y) <= 1),
                "all main page titles share the same viewport position");

            CheckHorizontalFit("Wood");
            CheckHorizontalFit("Recognition");
            var recognitionContent = FindVisual<ContentControl>(window,
                control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)!;
            var statistics = FindVisual<ContentControl>(recognitionContent, control =>
                control.Content is IReadOnlyList<RecognitionDetailGroup>)
                ?? throw new InvalidOperationException("The recognition statistics content was not bound.");
            var detailExpander = FindVisual<Expander>(recognitionContent, expander =>
                AutomationProperties.GetAutomationId(expander) == "RecognitionDetails")
                ?? throw new InvalidOperationException("The recognition details expander was not rendered.");
            var runRuntimeValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRunRuntimeValue");
            var runCountValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRunCountValue");
            var runtimeValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRuntimeValue");
            var totalValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionTotalCountValue");
            Check(runRuntimeValue is { FontSize: >= 20 } && runRuntimeValue.FontWeight.ToOpenTypeWeight() >= 600 &&
                runCountValue is { FontSize: >= 20 } && runCountValue.FontWeight.ToOpenTypeWeight() >= 600 &&
                runtimeValue is { FontSize: >= 16 } && totalValue is { FontSize: >= 16 } &&
                FindVisual<ContentControl>(recognitionContent, control => ReferenceEquals(control.Content, viewModel.OcrRegion)) is not null &&
                FindVisual<Button>(recognitionContent, button => button.Command == viewModel.EditCatalog) is not null &&
                detailExpander.IsExpanded &&
                FindVisual<TextBlock>(recognitionContent, text =>
                    text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path
                        is nameof(ModuleRow.Status) or nameof(ModuleRow.Phase)) is null &&
                ReferenceEquals(statistics.Content, viewModel.RecognitionDetailGroups),
                "statistics keeps the recognition area, emphasizes this-run metrics, and omits page status text");

            CheckHorizontalFit("DesktopTwin");
            var twinNavigation = FindVisual<Button>(window, button => Equals(button.CommandParameter, "DesktopTwin"))
                ?? throw new InvalidOperationException("The desktop twin navigation button was not rendered.");
            var navigationItems = ((StackPanel)twinNavigation.Parent).Children;
            var twinNavigationIndex = navigationItems.IndexOf(twinNavigation);
            Check(twinNavigationIndex >= 2 &&
                navigationItems[twinNavigationIndex - 2] is TextBlock { Text: "工具" } &&
                navigationItems[twinNavigationIndex - 1] is Button { CommandParameter: "FlowerHybridization" } &&
                Selector.GetIsSelected(twinNavigation),
                "the selected desktop twin entry appears in Tools after flower hybridization");
            var twinHelpButton = FindVisual<Button>(window,
                button => AutomationProperties.GetName(button) == "桌面分身使用说明");
            Check(twinHelpButton is { IsVisible: true, Width: 24, Height: 24 } &&
                ReferenceEquals(twinHelpButton.Command, viewModel.OpenDesktopTwinHelp),
                "the desktop twin title exposes the help command");
            var twinHelp = new DesktopTwinHelpDialog { Owner = window };
            try
            {
                twinHelp.Show();
                twinHelp.UpdateLayout();
                var helpContent = (StackPanel)((ScrollViewer)twinHelp.Content).Content;
                Check(twinHelp.Title == "桌面分身使用说明" &&
                    helpContent.Children[^1] is TextBlock acknowledgment &&
                    acknowledgment.Text.Contains("BetterGI"),
                    "the desktop twin help dialog ends with the BetterGI acknowledgment");
            }
            finally
            {
                twinHelp.Close();
            }

            CheckHorizontalFit("Settings");
            var settingsContent = FindVisual<ContentControl>(window,
                control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)!;
            var path = FindVisual<TextBlock>(settingsContent, text => text.Text == viewModel.DataDirectory);
            Check(path is { TextWrapping: TextWrapping.Wrap } &&
                FindVisual<Button>(settingsContent, button => Equals(button.Content, "导入旧版数据")) is null &&
                FindVisual<ToggleSwitch>(settingsContent, control => Equals(control.Content, "管理员启动")) is not null &&
                FindVisual<Button>(settingsContent, button => AutomationProperties.GetAutomationId(button) == "OpenControls") is null &&
                FindVisual<TextBlock>(settingsContent, text => text.Text == "控件展示") is null,
                "settings keeps data and startup controls without import or the controls showcase");
            var settingsGrid = FindVisual<Grid>(settingsContent,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsContent");
            Check(settingsGrid is { MaxWidth: 760 } && settingsGrid.ActualWidth <= settingsGrid.MaxWidth,
                "settings content is limited to a readable width");
            var aboutRow = FindVisual<Grid>(settingsContent,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsAbout")
                ?? throw new InvalidOperationException("The settings About row was not rendered.");
            var aboutTitle = FindVisual<TextBlock>(aboutRow, text => text.Text == "关于");
            var aboutContent = FindVisual<StackPanel>(aboutRow, panel => Grid.GetColumn(panel) == 1);
            var githubRepository = FindVisual<Button>(aboutRow,
                button => AutomationProperties.GetAutomationId(button) == "GitHubRepositoryButton");
            Check(githubRepository is { IsVisible: true, IsEnabled: true, ToolTip: "打开 GitHub 仓库" } &&
                ReferenceEquals(githubRepository.Command, viewModel.OpenGitHubRepository),
                "the configured GitHub repository button is enabled and bound in Settings About");
            Check(aboutRow is { ColumnDefinitions.Count: 2 } &&
                aboutRow.ColumnDefinitions[0].Width.Value == 100 &&
                aboutTitle is not null && Grid.GetColumn(aboutTitle) == 0 &&
                aboutContent is not null &&
                FindVisual<TextBlock>(settingsContent,
                    text => text.Text is "01" or "02" or "03") is null,
                "settings About uses the same unnumbered section row layout");
            var licenseButton = FindVisual<Button>(settingsContent, button => Equals(button.Content, "查看许可证"));
            var projectNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.Contains("GPL-3.0-only"));
            var licensePathNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.Contains("LICENSE.txt"));
            var fanNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.StartsWith("独立非官方粉丝项目"));
            Check(licenseButton is null && licensePathNotice is not null &&
                projectNotice is not null && projectNotice.Text.Contains("免费提供") && fanNotice is not null,
                "settings shows the free, unofficial project license and packaged license path without a button");

            viewModel.Navigate.Execute("Debug");
            window.UpdateLayout();
            var debugContent = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "DebugContent")
                ?? throw new InvalidOperationException("Debug content was not rendered.");
            var debugTabs = FindVisual<TabControl>(debugContent, tabs => tabs.Items.Count == 2)
                ?? throw new InvalidOperationException("Debug tabs were not rendered.");
            debugTabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
            window.UpdateLayout();
            var cleanupSettings = FindVisual<Grid>(debugContent,
                grid => AutomationProperties.GetAutomationId(grid) == "LogCleanupSettings");
            var manualSettings = FindVisual<Grid>(debugContent,
                grid => AutomationProperties.GetAutomationId(grid) == "LogManualSettings");
            Check(debugContent.MaxWidth == 760 && debugContent.ActualWidth <= debugContent.MaxWidth &&
                cleanupSettings is { ColumnDefinitions.Count: 2 } &&
                cleanupSettings.ColumnDefinitions[0].Width.Value == 100 &&
                manualSettings is { ColumnDefinitions.Count: 2 } &&
                manualSettings.ColumnDefinitions[0].Width.Value == 100,
                "log cleanup uses the settings page's bounded two-column section layout");

            CheckHorizontalFit("Fishing");
            const string renamedTemplate = "改名后的模板";
            var originalTemplate = viewModel.SelectedFishingTemplate!;
            var savedThreshold = session.ReadFishingTemplate(originalTemplate)!.Detection.Threshold;
            var templateSelector = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new InvalidOperationException("Fishing template selector was not rendered.");
            Check(Equals(templateSelector.SelectedItem, originalTemplate), "the original fishing template is initially selected");
            viewModel.DetectionThreshold = savedThreshold == 73 ? 74 : 73;
            viewModel.TemplateNamePrompt = _ => renamedTemplate;
            viewModel.RenameFishingTemplate.Execute(null);
            window.UpdateLayout();
            Check(Equals(templateSelector.SelectedItem, renamedTemplate),
                "confirming a template rename selects the new name in the fishing page");
            Check(viewModel.DetectionThreshold == savedThreshold && viewModel.TemplateDifferences.Count == 0,
                "confirming a template rename reapplies its saved settings");

            viewModel.Navigate.Execute("Run");
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            var runTemplateSelector = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板");
            Check(Equals(runTemplateSelector?.SelectedItem, renamedTemplate),
                "the Run page reflects the renamed template");
            var moduleDetail = FindVisual<Border>(window,
                border => AutomationProperties.GetAutomationId(border) == "ModuleDetailPane")
                ?? throw new InvalidOperationException("The run module detail pane was not rendered.");
            var tutorialButton = FindVisual<Button>(window,
                button => AutomationProperties.GetName(button) == "钓鱼模块使用教程")
                ?? throw new InvalidOperationException("The fishing tutorial button was not rendered.");
            var dpi = VisualTreeHelper.GetDpi(tutorialButton);
            var pixel = 1 / Math.Min(dpi.DpiScaleX, dpi.DpiScaleY);
            Check(tutorialButton is { IsVisible: true, Width: 24, Height: 24 } &&
                ReferenceEquals(tutorialButton.Command, viewModel.OpenFishingTutorial) &&
                Math.Abs(tutorialButton.ActualWidth - 24) <= pixel &&
                Math.Abs(tutorialButton.ActualHeight - 24) <= pixel &&
                Math.Abs(tutorialButton.ActualWidth - tutorialButton.ActualHeight) <= pixel,
                $"the fishing module title exposes a 24-by-24 tutorial button (actual {tutorialButton.RenderSize})");
            var lineColor = ((SolidColorBrush)tutorialButton.FindResource("Line")).Color;
            var mutedColor = ((SolidColorBrush)tutorialButton.FindResource("Muted")).Color;
            var fillColor = tutorialButton.IsMouseOver
                ? ((SolidColorBrush)tutorialButton.FindResource("Rail")).Color
                : Colors.Transparent;
            Check(tutorialButton.BorderBrush is SolidColorBrush outline && outline.Color == lineColor &&
                tutorialButton.Foreground is SolidColorBrush glyph && glyph.Color == mutedColor &&
                tutorialButton.Background is SolidColorBrush fill && fill.Color == fillColor &&
                tutorialButton.BorderThickness == new Thickness(1) && tutorialButton.FontSize == 13,
                "the tutorial button uses a muted symbol, thin neutral outline, and quiet fill");
            var fishingDetailTop = moduleDetail.TranslatePoint(new Point(), window).Y;
            viewModel.SelectedModule = viewModel.Recognition;
            window.UpdateLayout();
            Check(tutorialButton.Visibility == Visibility.Collapsed,
                "the tutorial help button is hidden for the recognition module");
            Check(Math.Abs(moduleDetail.TranslatePoint(new Point(), window).Y - fishingDetailTop) <= pixel,
                "the module detail stays in place when the tutorial button is hidden");
            var runtimeLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "运行时间");
            var detailRuntimeValue = FindVisual<TextBlock>(moduleDetail, text =>
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path ==
                nameof(ModuleRow.RecognitionRuntime));
            var totalLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "统计总数");
            var detailTotalValue = FindVisual<TextBlock>(moduleDetail, text =>
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path ==
                nameof(ModuleRow.RecognitionTotalCount));
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            var tutorial = new FishingTutorialDialog { Owner = window };
            try
            {
                tutorial.Show();
                tutorial.UpdateLayout();
                var tutorialScrollViewer = (ScrollViewer)tutorial.Content;
                var tutorialContent = tutorialScrollViewer.Content as StackPanel;
                var tutorialImage = FindVisual<Image>(tutorial,
                    image => AutomationProperties.GetName(image) == "老实钓鱼，很枯燥吧？")
                    ?? throw new InvalidOperationException("The fishing tutorial image was not rendered.");
                var tutorialLakeImage = FindVisual<Image>(tutorial,
                    image => AutomationProperties.GetName(image) == "湖钓示意图")
                    ?? throw new InvalidOperationException("The lake fishing tutorial image was not rendered.");
                var tutorialDetailsPanel = tutorialContent?.Children[0] as StackPanel
                    ?? throw new InvalidOperationException("The fishing tutorial detail panel was not rendered.");
                var tutorialScrollBar = FindVisual<ScrollBar>(tutorial,
                    bar => bar.Orientation == Orientation.Vertical)
                    ?? throw new InvalidOperationException("The fishing tutorial scroll bar was not rendered.");
                Check(tutorial.Title == "钓鱼模块使用教程" && tutorial.ResizeMode == ResizeMode.NoResize &&
                    tutorial.Width == 520 && tutorial.Height == 360 &&
                    tutorialImage.Source is BitmapSource { PixelWidth: 2048, PixelHeight: 1152 } &&
                    tutorialLakeImage.Source is BitmapSource { PixelWidth: 916, PixelHeight: 780 } &&
                    tutorialContent is { Children.Count: 2 } &&
                    tutorialDetailsPanel.Children.Count == 5 &&
                    ReferenceEquals(tutorialDetailsPanel.Children[1], tutorialLakeImage) &&
                    ReferenceEquals(tutorialContent.Children[1], tutorialImage) &&
                    tutorialScrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Auto &&
                    tutorialScrollViewer.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled &&
                    tutorialScrollViewer.ScrollableHeight > 0 &&
                    tutorialScrollBar.Style?.BasedOn == tutorial.FindResource("PageScrollBar") &&
                    tutorialScrollBar.Width == 12,
                    "the fishing tutorial dialog keeps its size and uses the shared styled vertical scroll bar");
                var tutorialCaption = (Border)tutorial.Template.FindName("Caption", tutorial);
                var tutorialTitle = FindVisual<TextBlock>(tutorialCaption, text => text.Text == tutorial.Title);
                Check(Math.Abs(tutorialCaption.ActualHeight - 38) <= pixel && tutorialTitle is { FontSize: 14 },
                    "the fishing tutorial dialog renders a compact title bar");
                Check(tutorialImage.Stretch == Stretch.Uniform && tutorialImage.ActualWidth > 0 &&
                    Math.Abs(tutorialImage.ActualWidth * 9 / 16 - tutorialImage.ActualHeight) <= pixel,
                    "the fishing tutorial image is displayed at its original aspect ratio");
                Check(tutorialLakeImage.Stretch == Stretch.Uniform && tutorialLakeImage.ActualWidth > 0 &&
                    Math.Abs(tutorialLakeImage.ActualWidth * 780 / 916 - tutorialLakeImage.ActualHeight) <= pixel &&
                    tutorialLakeImage.ActualWidth <= 460 + pixel,
                    "the lake fishing tutorial image appears below the lake-fishing detail at its original aspect ratio");
                var tutorialDetails = new[]
                {
                    (Name: "①湖钓：需要用地面贴图在湖边画上白线，围成一个圈即可循环自动钓鱼。", Heading: "①湖钓："),
                    (Name: "②海钓：走到海边启动钓鱼模块即可沿着海岸线自动寻路找鱼钓鱼，需要地图全开才可实现循环。", Heading: "②海钓："),
                    (Name: "③体力：需要先配置好食物，0体力时自动补充。", Heading: "③体力："),
                    (Name: "④拉线：自动识别咬钩标志并拉线；支持海钓红线自动拉线；支持后台拉线。", Heading: "④拉线：")
                };
                Check(tutorialDetails.All(detail =>
                {
                    var detailBlock = FindVisual<TextBlock>(tutorial,
                        text => AutomationProperties.GetName(text) == detail.Name);
                    return detailBlock?.Inlines.FirstInline is Run heading &&
                        heading.Text == detail.Heading && heading.FontWeight == FontWeights.Bold;
                }), "the fishing tutorial dialog bolds the four detail headings");
            }
            finally
            {
                tutorial.Close();
            }
            var fishingTemplateLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "钓鱼模板");
            var fishingStepsLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "已开启步骤");
            var enabledSteps = FindVisual<TextBlock>(moduleDetail,
                text => AutomationProperties.GetAutomationId(text) == "FishingEnabledStepsValue")
                ?? throw new InvalidOperationException("The enabled fishing steps text was not rendered.");
            Check(fishingTemplateLabel?.Margin.Bottom == runtimeLabel?.Margin.Bottom &&
                runTemplateSelector?.Margin.Bottom == detailRuntimeValue?.Margin.Bottom &&
                fishingStepsLabel?.Margin.Bottom == totalLabel?.Margin.Bottom &&
                enabledSteps.Margin.Bottom == detailTotalValue?.Margin.Bottom,
                "fishing and statistics module details use matching field spacing");
            using (var reopened = new WorkingSession(store))
            {
                Check(reopened.SelectedFishingTemplate == renamedTemplate &&
                    reopened.ReadFishingTemplate(originalTemplate) is null &&
                    reopened.CurrentFishingPreset.Detection.Threshold == savedThreshold,
                    "the renamed template and applied settings persist across restarts");
            }
            session.SetFishingOptions(session.FishingOptions with
            {
                AutoPatrol = true,
                PatrolMethod = PatrolMethod.WhiteLine,
                AutoFind = true,
                Cast = false,
                Reel = true,
                Stamina = true,
                MonthlyCard = true,
                FootprintClaimEnabled = true
            });
            session.SaveFishingTemplate("运行页步骤测试", false);
            window.UpdateLayout();
            var commonStamina = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonStaminaSwitch");
            var commonOcr = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonOcrSwitch");
            var commonMonthlyCard = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonMonthlyCardSwitch");
            var commonFootprintClaim = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonFootprintClaimSwitch");
            var commonFishingSwitches = FindVisual<Grid>(moduleDetail,
                grid => AutomationProperties.GetAutomationId(grid) == "CommonFishingSwitches");
            Check(Equals(runTemplateSelector?.SelectedItem, "运行页步骤测试") &&
                enabledSteps.Text == "白线巡线 - 找鱼 - 收线 - 体力检测 - 月/季卡跳过 - 足迹领取" &&
                commonStamina is not null && commonOcr is not null &&
                commonMonthlyCard is not null && commonMonthlyCard.Content?.ToString() == "月/季卡跳过" &&
                commonMonthlyCard.IsChecked == true &&
                commonFootprintClaim is not null && commonFootprintClaim.Content?.ToString() == "足迹领取" &&
                commonFootprintClaim.IsChecked == true &&
                AutomationProperties.GetAutomationId(commonFootprintClaim) == "CommonFootprintClaimSwitch" &&
                commonFishingSwitches?.Children.OfType<ToggleSwitch>().Count() == 4 &&
                fishingStepsLabel is not null &&
                commonStamina.TranslatePoint(new Point(), moduleDetail).Y <
                fishingStepsLabel.TranslatePoint(new Point(), moduleDetail).Y &&
                FindVisual<ToggleSwitch>(moduleDetail, control => Equals(control.Content, "寻路")) is null,
                "the Run detail shows all four common fishing switches above the enabled steps");
            if (commonStamina is not null && commonOcr is not null &&
                commonMonthlyCard is not null && commonFootprintClaim is not null)
            {
                var staminaPosition = commonStamina.TranslatePoint(new Point(), moduleDetail);
                var ocrPosition = commonOcr.TranslatePoint(new Point(), moduleDetail);
                var monthlyCardPosition = commonMonthlyCard.TranslatePoint(new Point(), moduleDetail);
                var footprintPosition = commonFootprintClaim.TranslatePoint(new Point(), moduleDetail);
                Check(staminaPosition.X < ocrPosition.X &&
                    monthlyCardPosition.X < footprintPosition.X &&
                    staminaPosition.Y < monthlyCardPosition.Y &&
                    ocrPosition.Y < footprintPosition.Y,
                    "the four Run detail switches render in two columns");
            }
            session.SetFishingOptions(session.FishingOptions with
            {
                AutoPatrol = false,
                AutoFind = false,
                Cast = false,
                Reel = false,
                Stamina = false,
                MonthlyCard = false,
                FootprintClaimEnabled = false
            });
            session.SaveFishingTemplate("运行页全部关闭", false);
            window.UpdateLayout();
            Check(enabledSteps.Text == "无",
                "the Run detail reports no enabled steps for a template with every step disabled");
            viewModel.Navigate.Execute("Fishing");
            window.UpdateLayout();
            var fishingTabs = FindVisual<TabControl>(window, tabs => tabs.Items.Count == 7)
                ?? throw new InvalidOperationException("Fishing tabs were not rendered.");
            var footprintIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "足迹领取"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, footprintIndex);
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimEnabled") is null &&
                FindVisual<IntegerBox>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimHour") is not null &&
                FindVisual<IntegerBox>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimMinute") is not null,
                "the Footprint Claim page keeps daily time controls without its enable switch");
            var seekIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "寻路"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, seekIndex);
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "PatrolTestSwitch") is null &&
                FindVisual<Label>(fishingTabs, label => Equals(label.Content, "寻路方法")) is not null,
                "the standalone patrol test is removed while pathfinding settings remain");

            var castIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "抛竿"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, castIndex);
            window.UpdateLayout();
            var correction = FindVisual<Button>(fishingTabs,
                button => AutomationProperties.GetAutomationId(button) == "DragCorrectionAction" &&
                    Equals(button.Content, "拖动修正"));
            var apply = FindVisual<Button>(fishingTabs,
                button => AutomationProperties.GetAutomationId(button) == "ApplyDragCorrection");
            Check(correction is { IsVisible: true } && apply is { IsVisible: true },
                "drag correction and apply actions are visible on the Cast page");

            var runField = typeof(WorkingSession).GetField("calibrationRun",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Calibration cancellation state was not found.");
            var run = Activator.CreateInstance(runField.FieldType, nonPublic: true)
                ?? throw new InvalidOperationException("Calibration run state could not be created.");
            var source = (CancellationTokenSource?)runField.FieldType
                .GetProperty("Source", BindingFlags.Instance | BindingFlags.Public)?.GetValue(run)
                ?? throw new InvalidOperationException("Calibration run cancellation source was not found.");
            var completion = (TaskCompletionSource?)runField.FieldType
                .GetProperty("Completion", BindingFlags.Instance | BindingFlags.Public)?.GetValue(run)
                ?? throw new InvalidOperationException("Calibration run completion state was not found.");
            runField.SetValue(session, run);
            try
            {
                typeof(WorkbenchViewModel).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(viewModel, null);
                window.UpdateLayout();
                Check(viewModel.ToggleCalibration.CanExecute(null) &&
                    viewModel.CalibrationLabel == "取消拖动修正" &&
                    correction?.Content as string == "取消拖动修正",
                    "running drag correction remains cancellable from the Cast page");
                viewModel.ToggleCalibration.Execute(null);
                Check(source.IsCancellationRequested,
                    "the active drag correction action cancels its session token");
            }
            finally
            {
                if (!source.IsCancellationRequested)
                    source.Cancel();
                runField.SetValue(session, null);
                source.Dispose();
                completion.SetResult();
            }

            TestRecognitionStatisticsPresentation();
            window.Close();
            app.Shutdown();
            Console.WriteLine("PASS minimum-width statistics/settings layouts and fishing control placement");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRecognitionStatisticsPresentation()
    {
        var viewModel = new WorkbenchViewModel(new PreviewSession());
        viewModel.Navigate.Execute("Recognition");
        var window = new MainWindow { DataContext = viewModel, Width = 900, Height = 600 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var page = FindVisual<ContentControl>(window, control =>
                ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                ?? throw new InvalidOperationException("The recognition statistics page was not rendered.");
            var details = FindVisual<Expander>(page, expander =>
                AutomationProperties.GetAutomationId(expander) == "RecognitionDetails")
                ?? throw new InvalidOperationException("The recognition details expander was not rendered.");
            var groups = FindVisual<ItemsControl>(details, control =>
                AutomationProperties.GetAutomationId(control) == "RecognitionCounts")
                ?? throw new InvalidOperationException("The recognition groups were not rendered.");
            var habitats = Descendants(groups).OfType<Expander>().ToArray();
            var river = habitats.Single(expander =>
                expander.DataContext is RecognitionDetailGroup group && group.Habitat == "河流");
            var coast = habitats.Single(expander =>
                expander.DataContext is RecognitionDetailGroup group && group.Habitat == "海岸");
            var riverTotal = FindVisual<TextBlock>(river, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionHabitatTotal")
                ?? throw new InvalidOperationException("The river total was not rendered.");
            var coastTotal = FindVisual<TextBlock>(coast, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionHabitatTotal")
                ?? throw new InvalidOperationException("The coast total was not rendered.");
            var runtimeValue = FindVisual<TextBlock>(page, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRuntimeValue")
                ?? throw new InvalidOperationException("The recognition runtime was not rendered.");
            var totalValue = FindVisual<TextBlock>(page, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionTotalCountValue")
                ?? throw new InvalidOperationException("The recognition total was not rendered.");

            Check(details.IsExpanded && habitats.All(expander => !expander.IsExpanded) &&
                riverTotal.Text == "8" && coastTotal.Text == "4" && viewModel.RecognitionTotalCount == 12,
                "recognition details stay open while habitat groups start collapsed and show summed counts");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            var overflow = Descendants(page)
                .OfType<FrameworkElement>()
                .Where(element => element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0)
                .Where(element => element is TextBlock or ButtonBase or TextBox or ComboBox)
                .Select(element => (Element: element, Bounds: element.TranslatePoint(new Point(), pageScroll)))
                .Where(item => item.Bounds.X < -1 ||
                    item.Bounds.X + item.Element.ActualWidth > pageScroll.ViewportWidth + 1)
                .ToArray();
            Check(overflow.Length == 0, "habitat labels and totals fit the minimum-width statistics page");

            river.IsExpanded = true;
            coast.IsExpanded = true;
            window.UpdateLayout();
            var riverFish = FindVisual<TextBlock>(river, text => text.Text == "溪鱼")
                ?? throw new InvalidOperationException("The river creature row was not rendered.");
            var coastFish = FindVisual<TextBlock>(coast, text => text.Text == "银鳍鱼")
                ?? throw new InvalidOperationException("The coast creature row was not rendered.");
            Check(riverFish.IsVisible && coastFish.IsVisible,
                "habitat creature rows render when their groups are expanded");
            river.IsExpanded = false;
            window.UpdateLayout();
            Check(details.IsExpanded && !riverFish.IsVisible && coast.IsExpanded && coastFish.IsVisible,
                "collapsing one habitat leaves the other habitat and details section open");
            river.IsExpanded = true;
            window.UpdateLayout();
            details.IsExpanded = false;
            window.UpdateLayout();
            Check(!details.IsExpanded && river.IsExpanded && !riverFish.IsVisible,
                "collapsing the details section preserves each habitat's independent state");
            Check(runtimeValue.IsVisible && totalValue.IsVisible,
                "runtime and total metrics remain visible while details are collapsed");
            details.IsExpanded = true;
            window.UpdateLayout();
            Check(riverFish.IsVisible,
                "reopening the details section restores the still-expanded habitat records");
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }
}
