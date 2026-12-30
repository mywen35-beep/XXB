namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyResultRow(string Name, string Chat, string Gift, string Special);
internal enum FriendlyDailySpecialOutcome
{
    Pending, Completed, FallbackChat, NotEnoughResources, Unconfirmed, ExpeditionScreenshotTimeout, FallbackBottomOption
}

internal sealed class FriendlyDailyRunReport(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
{
    private enum Outcome { Pending, Reviewed, Completed, FallbackChat, NoGiftOption }

    private readonly Dictionary<string, (Outcome Chat, Outcome Gift, int ChatClicks, FriendlyDailySpecialOutcome Special, int? FailedScreenshot)>
        results = new(StringComparer.Ordinal);

    internal IReadOnlyList<FriendlyDailyNeighbor> Neighbors { get; } = neighbors.ToArray();
    internal string[] ReviewNames => Neighbors.Where(neighbor => neighbor.SupportsChatAndGift)
        .Select(neighbor => neighbor.Name).ToArray();

    internal void RecordReview(string name, FriendlyDailyChecks checks)
    {
        var result = results.GetValueOrDefault(name);
        var reviewedChat = checks.Chat && !Neighbors.Any(neighbor => neighbor.Name == name && neighbor.RepeatsChat);
        if (reviewedChat)
            result.Chat = Outcome.Reviewed;
        if (checks.Gift)
            result.Gift = Outcome.Reviewed;
        results[name] = result;
    }

    internal void RecordChatClicks(string name, int clicks)
    {
        var result = results.GetValueOrDefault(name);
        result.ChatClicks = clicks;
        results[name] = result;
    }

    internal void RecordChat(string name, bool fallback = false)
    {
        var result = results.GetValueOrDefault(name);
        if (!fallback || result.Chat == Outcome.Pending)
        {
            result.Chat = fallback ? Outcome.FallbackChat : Outcome.Completed;
            results[name] = result;
        }
    }

    internal void RecordGift(string name, bool completed)
    {
        var result = results.GetValueOrDefault(name);
        result.Gift = completed ? Outcome.Completed : Outcome.NoGiftOption;
        results[name] = result;
    }

    internal void RecordSpecial(string name, FriendlyDailySpecialOutcome outcome, int? failedScreenshot = null)
    {
        var result = results.GetValueOrDefault(name);
        result.Special = outcome;
        result.FailedScreenshot = failedScreenshot;
        results[name] = result;
    }

    internal static string SpecialStatus(FriendlyDailySpecialOutcome outcome, FriendlyDailyNeighbor neighbor,
        int? failedScreenshot = null) => outcome switch
    {
        FriendlyDailySpecialOutcome.Completed => "本次完成",
        FriendlyDailySpecialOutcome.FallbackBottomOption => "未见知识问答，已选择最下方选项",
        FriendlyDailySpecialOutcome.FallbackChat when neighbor.IsTrafficQuiz => "未见问答选项，已闲聊兜底",
        FriendlyDailySpecialOutcome.FallbackChat when neighbor.IsExpedition => "未见探险选项，已闲聊兜底",
        FriendlyDailySpecialOutcome.FallbackChat when neighbor.IsHatPurchase => "未见买帽子选项，已闲聊兜底",
        FriendlyDailySpecialOutcome.FallbackChat => neighbor.IsStoneGuess ? "未见猜石选项，已闲聊兜底" : "未见兑换选项，已闲聊兜底",
        FriendlyDailySpecialOutcome.NotEnoughResources => neighbor.IsStoneGuess ? "石头不足" : "兑换卡不足",
        FriendlyDailySpecialOutcome.Unconfirmed => neighbor.IsStoneGuess ? "石头状态未确认" : "兑换卡状态未确认",
        FriendlyDailySpecialOutcome.ExpeditionScreenshotTimeout when failedScreenshot is { } slot =>
            $"探险失败：{FriendlyDailyExpeditionScreenshots.GetLabel(slot)}截图搜索确认超时",
        _ => "未完成"
    };

    internal IReadOnlyList<FriendlyDailyResultRow> GetRows() =>
        Neighbors.Select(neighbor =>
        {
            var (chat, gift, chatClicks, specialOutcome, failedScreenshot) = results.GetValueOrDefault(neighbor.Name);
            var chatStatus = neighbor.SupportsChatAndGift ? Format(neighbor.Chat, chat) : "不适用";
            if (neighbor.RepeatsChat)
                chatStatus += $"（已点击 {chatClicks}/{neighbor.ChatCount}）";
            var special = neighbor.SpecialLabel switch
            {
                null => "关闭 · 无专属",
                var label when !neighbor.Special => $"{label}\n关闭 · 未执行",
                var label when !neighbor.SupportsSpecial => $"{label}\n开启 · 未实现",
                var label => $"{label}\n开启 · {SpecialStatus(specialOutcome, neighbor, failedScreenshot)}"
            };
            return new FriendlyDailyResultRow(neighbor.Name, chatStatus,
                neighbor.SupportsChatAndGift ? Format(neighbor.Gift, gift) : "不适用", special);
        }).ToArray();

    private static string Format(bool enabled, Outcome outcome)
    {
        var status = outcome switch
        {
            Outcome.Reviewed => "核查已完成",
            Outcome.Completed => "本次完成",
            Outcome.FallbackChat => "兜底完成",
            Outcome.NoGiftOption => "未见送礼选项",
            _ => enabled ? "未完成" : "未执行"
        };
        return $"{(enabled ? "开启" : "关闭")} · {status}";
    }
}
