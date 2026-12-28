namespace XXB.Desktop.Session;

internal sealed record FriendlyDailyResultRow(string Name, string Chat, string Gift, string Special);

internal sealed class FriendlyDailyRunReport(IReadOnlyList<FriendlyDailyNeighbor> neighbors)
{
    private enum Outcome { Pending, Reviewed, Completed, FallbackChat, NoGiftOption }

    private readonly Dictionary<string, (Outcome Chat, Outcome Gift)> results = new(StringComparer.Ordinal);

    internal IReadOnlyList<FriendlyDailyNeighbor> Neighbors { get; } = neighbors.ToArray();

    internal void RecordReview(string name, FriendlyDailyChecks checks)
    {
        var (chat, gift) = results.GetValueOrDefault(name);
        var reviewedChat = checks.Chat && !Neighbors.Any(neighbor => neighbor.Name == name && neighbor.RepeatsChat);
        results[name] = (reviewedChat ? Outcome.Reviewed : chat, checks.Gift ? Outcome.Reviewed : gift);
    }

    internal void RecordChat(string name, bool fallback = false)
    {
        var (chat, gift) = results.GetValueOrDefault(name);
        if (!fallback || chat == Outcome.Pending)
            results[name] = (fallback ? Outcome.FallbackChat : Outcome.Completed, gift);
    }

    internal void RecordGift(string name, bool completed)
    {
        var (chat, _) = results.GetValueOrDefault(name);
        results[name] = (chat, completed ? Outcome.Completed : Outcome.NoGiftOption);
    }

    internal IReadOnlyList<FriendlyDailyResultRow> GetRows() =>
        Neighbors.Select(neighbor =>
        {
            var (chat, gift) = results.GetValueOrDefault(neighbor.Name);
            var special = neighbor.SpecialLabel is { } label
                ? $"{label}\n{(neighbor.Special ? "开启 · 未实现" : "关闭 · 未执行")}"
                : "关闭 · 无专属";
            return new FriendlyDailyResultRow(neighbor.Name, Format(neighbor.Chat, chat),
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
