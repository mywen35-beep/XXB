namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyResultRow(string Name, string Chat, string Gift, string Special);

internal sealed class FriendlyDailyRunReport(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
{
    private enum Outcome { Pending, Reviewed, Completed, FallbackChat, NoGiftOption }

    private readonly Dictionary<string, (Outcome Chat, Outcome Gift, int ChatClicks)> results = new(StringComparer.Ordinal);

    internal IReadOnlyList<FriendlyDailyNeighbor> Neighbors { get; } = neighbors.ToArray();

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

    internal IReadOnlyList<FriendlyDailyResultRow> GetRows() =>
        Neighbors.Select(neighbor =>
        {
            var (chat, gift, chatClicks) = results.GetValueOrDefault(neighbor.Name);
            var chatStatus = Format(neighbor.Chat, chat);
            if (neighbor.RepeatsChat)
                chatStatus += $"（已点击 {chatClicks}/{neighbor.ChatCount}）";
            var special = neighbor.SpecialLabel is { } label
                ? $"{label}\n{(neighbor.Special ? "开启 · 未实现" : "关闭 · 未执行")}"
                : "关闭 · 无专属";
            return new FriendlyDailyResultRow(neighbor.Name, chatStatus,
                Format(neighbor.Gift, gift), special);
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
