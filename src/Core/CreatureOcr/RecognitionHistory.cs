using System.Globalization;
using System.Text.RegularExpressions;

namespace XXB.Core.CreatureOcr;

public sealed class RecognitionHistory(IReadOnlyDictionary<string, string> catalog, Dictionary<string, int> existing,
    Dictionary<string, int>? sessionCounts = null, Dictionary<string, int>? runCounts = null)
{
    private static readonly Regex Spaces = new(@"\s+");
    private static readonly Regex Chinese = new(@"\A[\u3400-\u4dbf\u4e00-\u9fff]+\z");
    private static readonly Regex EnglishOrDigits = new(@"\A[A-Za-z\p{Nd}]+\z");
    private static readonly IReadOnlyDictionary<char, char> OrthographicForms = new Dictionary<char, char>
    {
        ['鱂'] = '鳉', ['漿'] = '浆'
    };
    private static readonly IReadOnlyDictionary<char, char> MissingGlyphForms = new Dictionary<char, char>
    {
        ['鲫'] = '即', ['鲤'] = '里', ['鳜'] = '厥', ['鲑'] = '圭', ['鲷'] = '周', ['鲳'] = '昌',
        ['鳕'] = '雪', ['鳝'] = '善', ['鲈'] = '卢', ['鳗'] = '曼', ['鳟'] = '尊', ['鳍'] = '耆',
        ['鳞'] = '粦', ['鲀'] = '屯', ['鳀'] = '是', ['鳅'] = '秋', ['鲔'] = '有', ['鲍'] = '包',
        ['鳢'] = '豊', ['蜻'] = '青', ['蜓'] = '廷', ['螳'] = '堂', ['螂'] = '郎', ['蜣'] = '羌',
        ['螺'] = '累', ['蛤'] = '合', ['蛏'] = '圣', ['螯'] = '敖', ['蛾'] = '我', ['蚕'] = '天',
        ['蛱'] = '夹', ['蟹'] = '解', ['虾'] = '下', ['鳃'] = '思'
    };
    private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>
    {
        ["桂鱼"] = "鲑鱼", ["彩石磅皱"] = "彩石鳑鲏", ["彩石酵螃皱"] = "彩石鳑鲏",
        ["庶目鱼"] = "遮目鱼", ["赵目鱼"] = "遮目鱼",
        ["意目鱼"] = "遮目鱼", ["彩虹鳜"] = "彩虹鱥", ["蟑螂"] = "蜣螂",
        ["花蚊"] = "花鳅", ["虹鱼尊"] = "虹鳟",
        ["彩虹誠"] = "彩虹鳟", ["花耿"] = "花鳅", ["青锵"] = "青鳉",
        ["红纹鱼厥"] = "红纹鳜", ["红纹鱼跃"] = "红纹鳜",
        ["马口鱼帐"] = "马口鱼", ["阴明影钝鲈"] = "阴影钝鲈", ["花啾"] = "花鳅",
        ["彩石酵磅颤"] = "彩石鳑鲏", ["红纹鱼联"] = "红纹刺鳅",
        ["醍鱼"] = "鳀鱼", ["赤紅"] = "赤魟", ["黄脚立1"] = "黄脚立",
        ["鱼鳄雀鳝"] = "鳄雀鳝", ["红鲜"] = "红鲑",
        ["翡翠玫斑马鱼"] = "翡翠斑马鱼", ["彩石磅螃皱"] = "彩石鳑鲏"
    };
    private static readonly IReadOnlyDictionary<char, string> Confusions = new Dictionary<char, string>
    {
        ['毬'] = "球", ['魟'] = "红虹缸江", ['鮨'] = "指旨脂鳍", ['鲀'] = "纯吨钝炖屯",
        ['鲏'] = "皱披波破皮", ['鲔'] = "伟有佑侑", ['鲹'] = "参掺渗惨", ['鳀'] = "提堤题缇是",
        ['鳇'] = "黄皇煌蝗凰惶", ['鳉'] = "将蒋奖桨酱", ['鳑'] = "磅旁傍膀榜", ['鳢'] = "礼醴理鲤",
        ['鿕'] = "丹舟凡", ['鲑'] = "桂娃洼蛙", ['鳜'] = "桂撅蕨厥"
    };

    private readonly Queue<string> votes = new();
    private int emptyReadings;
    private string? lastVote;
    private string? activePopup;
    public Dictionary<string, int> ThisSession { get; } = NormalizeAliases(sessionCounts ?? new(), catalog);
    /// <summary>本次运行（模块启动到停止）的计数；未单独传入时与 <see cref="ThisSession"/> 共用。</summary>
    public Dictionary<string, int> ThisRun { get; } = NormalizeAliases(runCounts ?? sessionCounts ?? new(), catalog);
    public Dictionary<string, int> Total { get; } = NormalizeAliases(new(existing), catalog);

    public string? Observe(string text)
    {
        text = Spaces.Replace(text.Trim(), " ");
        if (text.Length == 0)
        {
            if (++emptyReadings >= 3)
            {
                emptyReadings = 3;
                votes.Clear();
                lastVote = activePopup = null;
            }
            return null;
        }

        var compact = text.Replace(" ", "");
        var characters = StringInfo.GetTextElementEnumerator(compact);
        var hasCharacter = characters.MoveNext();
        var hasMultipleCharacters = hasCharacter && characters.MoveNext();
        if (!hasCharacter || !hasMultipleCharacters || EnglishOrDigits.IsMatch(compact))
            return null;

        emptyReadings = 0;
        votes.Enqueue(Chinese.IsMatch(compact) ? compact : text);
        if (votes.Count > 5)
            votes.Dequeue();
        var winner = votes.GroupBy(value => value).OrderByDescending(group => group.Count()).First();
        if (winner.Key == lastVote || (winner.Count() < 3 && !catalog.ContainsKey(winner.Key)))
            return null;
        lastVote = winner.Key;

        var name = Correct(winner.Key);
        if (activePopup == name || activePopup is not null && !catalog.ContainsKey(name))
            return null;
        if (activePopup is not null)
            Count(activePopup, -1);
        activePopup = name;
        Count(name, 1);
        return name;
    }

    /// <summary>本次运行、本进程累计、历史总量三份计数同步变更（共用字典时不重复计）。</summary>
    private void Count(string name, int increment)
    {
        Change(ThisSession, name, increment);
        if (!ReferenceEquals(ThisRun, ThisSession))
            Change(ThisRun, name, increment);
        Change(Total, name, increment);
    }

    private string Correct(string text)
    {
        if (catalog.ContainsKey(text))
            return text;
        var normalizedText = Normalize(text);
        var normalizedCatalog = catalog.Keys
            .Select(name => (Name: name, Normalized: Normalize(name)))
            .ToArray();
        var exact = normalizedCatalog.Where(entry => entry.Normalized == normalizedText).Take(2).ToArray();
        if (exact.Length == 1)
            return exact[0].Name;
        if (exact.Length > 1)
            return text;
        if (Aliases.TryGetValue(normalizedText, out var alias) && catalog.ContainsKey(alias))
            return alias;
        if (normalizedText.Length < 2 || !Chinese.IsMatch(normalizedText) ||
            !normalizedCatalog.Any(entry => entry.Normalized.Length >= normalizedText.Length))
            return text;

        var glyphText = NormalizeMissingGlyphs(normalizedText);
        var glyphMatches = normalizedCatalog.Where(entry => NormalizeMissingGlyphs(entry.Normalized) == glyphText)
            .Take(2).ToArray();
        if (glyphMatches.Length == 1)
            return glyphMatches[0].Name;
        if (glyphMatches.Length > 1)
            return text;

        var visual = normalizedCatalog.Where(entry => entry.Normalized.Length == normalizedText.Length &&
            entry.Normalized.Select((character, index) => character == normalizedText[index] ||
                Confusions.TryGetValue(character, out var values) && values.Contains(normalizedText[index]))
                .All(match => match))
            .Select(entry => entry.Name).Distinct().Take(2).ToArray();
        if (visual.Length > 0)
            return visual.Length == 1 ? visual[0] : text;
        for (var length = normalizedText.Length; length >= 2; length--)
        {
            var prefix = normalizedText[..length];
            var matches = normalizedCatalog.Where(entry =>
                    entry.Normalized.StartsWith(prefix, StringComparison.Ordinal))
                .Select(entry => entry.Name).Distinct().Take(2).ToArray();
            if (matches.Length > 0)
                return matches.Length == 1 && Normalize(matches[0]).Length >= normalizedText.Length
                    ? matches[0] : text;
        }
        var substitutions = normalizedCatalog.Where(entry => normalizedText.Length >= 3 &&
                entry.Normalized.Length == normalizedText.Length &&
                entry.Normalized.Where((character, index) => character != normalizedText[index]).Count() == 1)
            .Select(entry => entry.Name).Distinct().Take(2).ToArray();
        return substitutions.Length == 1 ? substitutions[0] : text;
    }

    private static string Normalize(string text) => string.Concat(text.Select(character =>
        OrthographicForms.TryGetValue(character, out var simplified) ? simplified : character));

    private static string NormalizeMissingGlyphs(string text) => string.Concat(text.Select(character =>
        MissingGlyphForms.TryGetValue(character, out var substitute) ? substitute : character));

    private static Dictionary<string, int> NormalizeAliases(
        Dictionary<string, int> counts, IReadOnlyDictionary<string, string> catalog)
    {
        foreach (var (alias, name) in Aliases)
        {
            if (catalog.ContainsKey(name) && counts.Remove(alias, out var count))
                Change(counts, name, count);
        }
        return counts;
    }

    private static void Change(Dictionary<string, int> counts, string name, int increment)
    {
        var count = counts.GetValueOrDefault(name) + increment;
        if (count == 0)
            counts.Remove(name);
        else
            counts[name] = count;
    }
}
