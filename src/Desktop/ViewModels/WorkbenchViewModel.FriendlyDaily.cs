using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private UiCommand? addFriendlyDailyNeighbor;
    private IReadOnlyList<FriendlyDailyNeighbor> shownFriendlyDailyNeighbors = [];
    private (FriendlyDailyRow Row, string Name)? friendlyDailyRename;
    internal bool FriendlyDailyPicking { get; private set; }
    internal ObservableCollection<FriendlyDailyRow> FriendlyDailyRows { get; } = [];
    internal UiCommand AddFriendlyDailyNeighbor => addFriendlyDailyNeighbor ??= new UiCommand(_ =>
    {
        if (FriendlyDailyNeighbor.Names.FirstOrDefault(name =>
                session.FriendlyDailyNeighbors.All(row => row.Name != name)) is { } name)
            EditFriendlyDaily(() => session.SetFriendlyDailyNeighbors([.. session.FriendlyDailyNeighbors, new(name)]));
    }, () => !FriendlyDaily.IsRunning && !FriendlyDailyPicking &&
             session.FriendlyDailyNeighbors.Count < FriendlyDailyNeighbor.Names.Count);

    internal void SetFriendlyDailyNavigate(bool enabled)
    {
        if (!FriendlyDaily.CanEditFriendlyDaily || session.FriendlyDailyNavigate == enabled)
            return;
        EditFriendlyDaily(() => session.SetFriendlyDailyNavigate(enabled));
        if (session.FriendlyDailyNavigate != enabled)
            FriendlyDaily.Refresh();
    }

    internal void SetFriendlyDailyReviewEnabled(bool enabled)
    {
        if (!FriendlyDaily.CanEditFriendlyDaily || session.FriendlyDailyReviewEnabled == enabled)
            return;
        EditFriendlyDaily(() => session.SetFriendlyDailyReviewEnabled(enabled));
        if (session.FriendlyDailyReviewEnabled != enabled)
            FriendlyDaily.Refresh();
    }

    internal void SetFriendlyDailyNavigation(FriendlyDailyNavigationOptions value)
    {
        if (!FriendlyDaily.CanEditFriendlyDaily || session.FriendlyDailyNavigation == value)
            return;
        EditFriendlyDaily(() => session.SetFriendlyDailyNavigation(value));
        if (session.FriendlyDailyNavigation != value)
            FriendlyDaily.Refresh();
    }

    private void RefreshFriendlyDailyRows()
    {
        var entries = session.FriendlyDailyNeighbors;
        if (shownFriendlyDailyNeighbors.SequenceEqual(entries))
            return;
        shownFriendlyDailyNeighbors = entries.ToArray();
        var used = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        string RowName(FriendlyDailyRow row) =>
            friendlyDailyRename is { } rename && ReferenceEquals(rename.Row, row) ? rename.Name : row.Name;
        for (var index = FriendlyDailyRows.Count - 1; index >= 0; index--)
            if (!used.Contains(RowName(FriendlyDailyRows[index])))
                FriendlyDailyRows.RemoveAt(index);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var row = FriendlyDailyRows.FirstOrDefault(item => RowName(item) == entry.Name);
            if (row is null)
            {
                row = new FriendlyDailyRow(this, entry);
                FriendlyDailyRows.Insert(index, row);
            }
            else
            {
                var oldIndex = FriendlyDailyRows.IndexOf(row);
                if (oldIndex != index)
                    FriendlyDailyRows.Move(oldIndex, index);
            }
            row.Refresh(entry, FriendlyDailyNeighbor.Names
                .Where(name => name == entry.Name || !used.Contains(name)).ToArray());
        }
        AddFriendlyDailyNeighbor.Requery();
    }

    internal void UpdateFriendlyDaily(FriendlyDailyRow row, FriendlyDailyNeighbor previous, FriendlyDailyNeighbor? replacement)
    {
        if (!FriendlyDaily.CanEditFriendlyDaily || !FriendlyDailyRows.Contains(row))
            return;
        var entries = session.FriendlyDailyNeighbors.ToList();
        var index = entries.IndexOf(previous);
        if (index < 0)
            return;
        if (replacement is null)
            entries.RemoveAt(index);
        else
            entries[index] = replacement;
        EditFriendlyDaily(() =>
        {
            if (replacement is { } updated && updated.Name != previous.Name)
                friendlyDailyRename = (row, updated.Name);
            try { session.SetFriendlyDailyNeighbors(entries); }
            finally { friendlyDailyRename = null; }
        });
    }

    internal string? FriendlyDailyScreenshotPath(Guid? template) => session.FriendlyDailyScreenshotPath(template);

    internal Task PickFriendlyDailyGiftAsync(string name) =>
        PickFriendlyDailyScreenshotAsync($"{name}的礼物截图", FriendlyDailyGame.GiftArea,
            () => session.CaptureFriendlyDailyGiftAsync(name), png => session.SaveFriendlyDailyGift(name, png));

    internal Task PickFriendlyDailyExpeditionAsync(string name, int slot) =>
        PickFriendlyDailyScreenshotAsync($"{name}的{FriendlyDailyExpeditionScreenshots.GetLabel(slot)}截图",
            FriendlyDailyGame.ExpeditionScreenshotArea,
            () => session.CaptureFriendlyDailyExpeditionAsync(name, slot),
            png => session.SaveFriendlyDailyExpedition(name, slot, png));

    private async Task PickFriendlyDailyScreenshotAsync(string label, WindowRegion area,
        Func<Task<CapturedFrame>> capture, Action<byte[]> save)
    {
        if (!FriendlyDaily.CanEditFriendlyDaily)
            return;
        FriendlyDailyPicking = true;
        FriendlyDaily.Refresh();
        AddFriendlyDailyNeighbor.Requery();
        try
        {
            var target = session.Target;
            var frame = await capture();
            var dialog = new FriendlyDailyScreenshotPicker(label, frame, area);
            if (Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) is { } owner)
                dialog.Owner = owner;
            if (dialog.ShowDialog() == true && dialog.Png is { } png)
            {
                if (session.Target != target)
                    throw new InvalidOperationException("目标窗口已变更，截图未保存。");
                save(png);
            }
        }
        catch (Exception error) when (IsFriendlyDailyEditError(error)) { ShowFriendlyDailyError(error); }
        finally
        {
            FriendlyDailyPicking = false;
            FriendlyDaily.Refresh();
            AddFriendlyDailyNeighbor.Requery();
        }
    }

    private static void EditFriendlyDaily(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsFriendlyDailyEditError(error)) { ShowFriendlyDailyError(error); }
    }

    private static bool IsFriendlyDailyEditError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException;

    private static void ShowFriendlyDailyError(Exception error) =>
        MessageBox.Show(error.Message, "友邻日常", MessageBoxButton.OK, MessageBoxImage.Warning);
}

internal sealed class FriendlyDailyRow : INotifyPropertyChanged
{
    public sealed record GiftPageChoice(FriendlyDailyGiftPage Value, string Label);

    private static readonly IReadOnlyList<GiftPageChoice> giftPageChoices = [
        new(FriendlyDailyGiftPage.Consumables, "消耗品"),
        new(FriendlyDailyGiftPage.PlantingMaterials, "种植及材料"),
        new(FriendlyDailyGiftPage.Creatures, "生物")
    ];
    private readonly WorkbenchViewModel owner;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private FriendlyDailyNeighbor entry;
    private Guid? displayedTemplate;
    private DispatcherOperation? renameOperation;

    public FriendlyDailyRow(WorkbenchViewModel owner, FriendlyDailyNeighbor entry)
    {
        this.owner = owner;
        this.entry = entry;
        Capture = new UiCommand(async _ => await owner.PickFriendlyDailyGiftAsync(Name), () => GiftPage.HasValue);
        Clear = new UiCommand(_ => Replace(this.entry with { GiftTemplateRef = null }));
        Remove = new UiCommand(_ => owner.UpdateFriendlyDaily(this, this.entry, null));
        ExpeditionSlots = Enumerable.Range(1, FriendlyDailyExpeditionScreenshots.Count)
            .Select(slot => new ExpeditionScreenshotSlot(slot, owner,
                new UiCommand(async _ => await owner.PickFriendlyDailyExpeditionAsync(Name, slot)),
                new UiCommand(_ => Replace(this.entry with
                    { ExpeditionScreenshots = this.entry.ExpeditionScreenshots.With(slot, null) }))))
            .ToArray();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name
    {
        get => entry.Name;
        set
        {
            if (!Choices.Contains(value))
                return;
            renameOperation?.Abort();
            renameOperation = value == Name ? null : dispatcher.InvokeAsync(() =>
            {
                // Let WPF finish committing the selection before saving can refresh the list.
                renameOperation = null;
                if (value != Name && Choices.Contains(value))
                    Replace(entry with { Name = value, GiftTemplateRef = null, GiftPage = null, ExpeditionScreenshots = default });
                else
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }, DispatcherPriority.DataBind);
        }
    }
    public string[] Choices { get; private set; } = [];
    public bool SupportsChatAndGift => entry.SupportsChatAndGift;
    public bool Chat { get => entry.Chat; set => Replace(entry with { Chat = value }); }
    public int ChatCount
    {
        get => entry.ChatCount;
        set { if (value > 0) Replace(entry with { ChatCount = value }); }
    }
    public bool Gift { get => entry.Gift; set => Replace(entry with { Gift = value }); }
    public string? SpecialLabel
    {
        get
        {
            var label = entry.SpecialLabel;
            return label is not null && !entry.SupportsSpecial ? $"{label}（未实装）" : label;
        }
    }
    public bool HasSpecial => entry.SpecialLabel is not null;
    public bool HasExpeditionSettings => entry.IsExpedition;
    public IReadOnlyList<ExpeditionScreenshotSlot> ExpeditionSlots { get; }
    public string? SpecialToolTip => entry.SupportsSpecial ? SpecialLabel : "尚未实现，本轮跳过";
    public bool Special { get => entry.Special && HasSpecial; set => Replace(entry with { Special = value && HasSpecial }); }
    public IReadOnlyList<GiftPageChoice> GiftPageChoices => giftPageChoices;
    public FriendlyDailyGiftPage? GiftPage
    {
        get => entry.GiftPage;
        set
        {
            if (value is { } page)
                Replace(entry with { GiftPage = page });
        }
    }
    public bool HasGift => entry.GiftTemplateRef.HasValue;
    public BitmapSource? Thumbnail { get; private set; }
    public UiCommand Capture { get; }
    public UiCommand Clear { get; }
    public UiCommand Remove { get; }

    private void Replace(FriendlyDailyNeighbor replacement)
    {
        if (replacement != entry)
        {
            owner.UpdateFriendlyDaily(this, entry, replacement);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    internal void Refresh(FriendlyDailyNeighbor value, string[] choices)
    {
        entry = value;
        Capture.Requery();
        if (!Choices.SequenceEqual(choices))
            Choices = choices;
        if (displayedTemplate != value.GiftTemplateRef)
        {
            displayedTemplate = value.GiftTemplateRef;
            Thumbnail = ReadThumbnail(owner.FriendlyDailyScreenshotPath(displayedTemplate));
        }
        foreach (var slot in ExpeditionSlots)
            slot.Refresh(value.ExpeditionScreenshots.Get(slot.Number));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private static BitmapSource? ReadThumbnail(string? path)
    {
        if (path is null)
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 96;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public sealed class ExpeditionScreenshotSlot(int number, WorkbenchViewModel owner, UiCommand capture, UiCommand clear)
        : INotifyPropertyChanged
    {
        private Guid? displayedScreenshot;
        internal int Number { get; } = number;
        public string Label => FriendlyDailyExpeditionScreenshots.GetLabel(Number);
        public bool HasScreenshot => displayedScreenshot.HasValue;
        public BitmapSource? Thumbnail { get; private set; }
        public UiCommand Capture { get; } = capture;
        public UiCommand Clear { get; } = clear;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Refresh(Guid? screenshot)
        {
            if (screenshot == displayedScreenshot)
                return;
            displayedScreenshot = screenshot;
            Thumbnail = ReadThumbnail(owner.FriendlyDailyScreenshotPath(screenshot));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}
