using System.Globalization;
using System.Text;

namespace XXB.Desktop.Session;

/// <summary>
/// 识别统计 CSV：日期是一级标题、导出时刻是二级标题。
/// 二级块记录导出时的累计时间与累计总数；一级（日期）的累计时间是该日所有二级之和，
/// 总计同理（按用户明确要求直接相加，含历史重复计算）。每次导出重算并整体重写。
/// </summary>
internal static class RecognitionCsvExport
{
    private const string HabitatHeader = "栖息地";
    private const string NameHeader = "名称";
    private const string TotalHeader = "累计";
    private const string UncataloguedHabitat = "未收录";

    public static string Build(
        IReadOnlyList<RecognitionDetailGroup> groups,
        DateTime date,
        string runtime,
        int total,
        string? existing)
    {
        var days = Parse(existing);
        var day = GetOrAdd(days, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        day.Entries.Add(new Entry(
            date.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            ParseDuration(runtime),
            total,
            groups.OrderBy(group => group.Habitat == UncataloguedHabitat)
                .ThenBy(group => group.Habitat, StringComparer.Ordinal)
                .SelectMany(group => group.Rows
                    .Where(row => row.TotalCount > 0)
                    .OrderByDescending(row => row.TotalCount)
                    .ThenBy(row => row.Name, StringComparer.Ordinal)
                    .Select(row => new Row(group.Habitat, row.Name, row.TotalCount)))
                .ToList()));
        return Render(days);
    }

    private static string Render(List<Day> days)
    {
        var builder = new StringBuilder();
        foreach (var day in days.OrderBy(item => item.Date, StringComparer.Ordinal))
        {
            day.Entries.Sort((left, right) => string.CompareOrdinal(left.Time, right.Time));
            var runtime = TimeSpan.Zero;
            var total = 0;
            foreach (var entry in day.Entries)
            {
                runtime += entry.Runtime;
                total += entry.Total;
            }

            builder.Append("日期,").Append(day.Date).Append("\r\n");
            builder.Append("累计时间,").Append(FormatDuration(runtime)).Append("\r\n");
            builder.Append("总计,").Append(total.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            builder.Append("\r\n");

            foreach (var entry in day.Entries)
            {
                builder.Append("  时间,").Append(entry.Time).Append("\r\n");
                builder.Append("  累计时间,").Append(FormatDuration(entry.Runtime)).Append("\r\n");
                builder.Append("  总计,").Append(entry.Total.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                builder.Append("  ").Append(HabitatHeader).Append(',').Append(NameHeader).Append(',').Append(TotalHeader).Append("\r\n");
                foreach (var row in entry.Rows)
                    builder.Append("  ").Append(Escape(row.Habitat)).Append(',')
                        .Append(Escape(row.Name)).Append(',')
                        .Append(row.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                builder.Append("\r\n");
            }
        }

        return builder.Length == 0 ? "" : builder.ToString().TrimEnd('\r', '\n') + "\r\n";
    }

    private static List<Day> Parse(string? text)
    {
        var days = new List<Day>();
        if (string.IsNullOrWhiteSpace(text))
            return days;

        Day? day = null;
        Entry? entry = null;
        var heading = "";
        var inBody = false;

        foreach (var raw in text.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                inBody = false;
                continue;
            }

            if (!IsHeading(line) && inBody)
            {
                var fields = Split(line);
                if (fields.Count >= 3 &&
                    int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                    entry?.Rows.Add(new Row(Restore(fields[0]), Restore(fields[1]), count));
                continue;
            }

            inBody = false;
            var parts = Split(line);
            var key = parts[0];
            var value = parts.Count > 1 ? parts[1] : "";
            switch (key)
            {
                case "日期":
                    day = GetOrAdd(days, value);
                    entry = null;
                    heading = "day";
                    break;
                case "导出日期":
                    // 兼容旧版单块格式：日期与时刻写在同一行。
                    var stamp = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    day = GetOrAdd(days, stamp.Length > 0 ? stamp[0] : value);
                    entry = new Entry(stamp.Length > 1 ? stamp[1] : "00:00:00", TimeSpan.Zero, 0, []);
                    day.Entries.Add(entry);
                    heading = "entry";
                    break;
                case "时间":
                    day ??= AddDay(days, "");
                    entry = new Entry(value, TimeSpan.Zero, 0, []);
                    day.Entries.Add(entry);
                    heading = "entry";
                    break;
                case "累计时间":
                    if (heading == "entry" && entry is not null)
                        entry.Runtime = ParseDuration(value);
                    break;
                case "总计" or "总数":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var total))
                        break;
                    if (heading == "entry" && entry is not null)
                        entry.Total = total;
                    break;
                case HabitatHeader:
                    inBody = true;
                    break;
            }
        }

        return days;
    }

    private static bool IsHeading(string line) =>
        line.StartsWith("日期,", StringComparison.Ordinal) ||
        line.StartsWith("导出日期,", StringComparison.Ordinal) ||
        line.StartsWith("时间,", StringComparison.Ordinal) ||
        line.StartsWith("累计时间,", StringComparison.Ordinal) ||
        line.StartsWith("总计,", StringComparison.Ordinal) ||
        line.StartsWith("总数,", StringComparison.Ordinal) ||
        line.StartsWith(HabitatHeader + ",", StringComparison.Ordinal);

    private static Day GetOrAdd(List<Day> days, string date)
    {
        var day = days.FirstOrDefault(item => item.Date == date);
        if (day is null)
        {
            day = new Day(date);
            days.Add(day);
        }

        return day;
    }

    private static Day AddDay(List<Day> days, string date)
    {
        var day = new Day(date);
        days.Add(day);
        return day;
    }

    private static List<string> Split(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quoted)
            {
                if (character != '"')
                    current.Append(character);
                else if (index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                    quoted = false;
            }
            else if (character == '"')
                quoted = true;
            else if (character == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(character);
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static TimeSpan ParseDuration(string value) =>
        TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var duration) ? duration : TimeSpan.Zero;

    private static string FormatDuration(TimeSpan value) =>
        $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";

    private static string Escape(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@')
            value = "'" + value;
        return value.IndexOfAny(['"', ',', '\n', '\r']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private static string Restore(string value) =>
        value.Length > 1 && value[0] == '\'' && value[1] is '=' or '+' or '-' or '@'
            ? value[1..]
            : value;

    private sealed class Day(string date)
    {
        public string Date { get; } = date;
        public List<Entry> Entries { get; } = [];
    }

    private sealed class Entry(string time, TimeSpan runtime, int total, List<Row> rows)
    {
        public string Time { get; } = time;
        public TimeSpan Runtime { get; set; } = runtime;
        public int Total { get; set; } = total;
        public List<Row> Rows { get; } = rows;
    }

    private sealed record Row(string Habitat, string Name, int Count);
}
