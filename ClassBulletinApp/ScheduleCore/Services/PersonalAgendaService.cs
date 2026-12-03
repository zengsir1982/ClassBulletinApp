using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 教师个人日程：分类表维护 + 自定义事项合成。
/// <para>★ 纯本机数据，不读写共享目录、不进同步包、不碰任何班级数据。</para>
/// <para>★ 这里只负责"自定义事项"这一段；课表 / 待办 / 通知由界面把已有口径的结果作为
/// <see cref="AgendaEntry"/> 传进来一起排序，避免在 Service 里另算一遍课表（跨周调代课刚踩过这个坑）。</para>
/// </summary>
public static class PersonalAgendaService
{
    /// <summary>新数据里完整时间戳的格式。老数据的 "HH:mm" 仍兼容。</summary>
    public const string FullTimeFormat = "yyyy-MM-dd HH:mm";

    public static string FormatFull(DateTime dt) => dt.ToString(FullTimeFormat, CultureInfo.InvariantCulture);

    public static bool TryDate(string? s, out DateTime date)
        => DateTime.TryParseExact((s ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    public static bool TryFull(string? s, out DateTime dt)
        => DateTime.TryParseExact((s ?? "").Trim(), FullTimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out dt);

    /// <summary>取事项的开始时刻：新数据是完整时间戳；老数据用 Date + HH:mm 拼。</summary>
    public static bool TryStart(AgendaItem it, out DateTime dt)
    {
        if (TryFull(it.Start, out dt)) return true;
        if (TryDate(it.Date, out var d) && AgendaTime.TryParse(it.Start, false, out string hhmm))
        {
            var p = hhmm.Split(':');
            dt = d.AddHours(int.Parse(p[0], CultureInfo.InvariantCulture))
                 .AddMinutes(int.Parse(p[1], CultureInfo.InvariantCulture));
            return true;
        }
        dt = default;
        return false;
    }

    /// <summary>取结束时刻。空 / 「不设结束」返回 null；老数据只有 HH:mm 时与开始日拼。</summary>
    public static DateTime? TryEnd(AgendaItem it)
    {
        string raw = (it.End ?? "").Trim();
        if (raw.Length == 0 || string.Equals(raw, AgendaTime.NoEnd, StringComparison.Ordinal)) return null;
        if (TryFull(raw, out var full)) return full;
        if (!TryDate(it.Date, out var d) || !AgendaTime.TryParse(raw, false, out string hhmm)) return null;
        var p = hhmm.Split(':');
        var t = d.AddHours(int.Parse(p[0], CultureInfo.InvariantCulture))
                 .AddMinutes(int.Parse(p[1], CultureInfo.InvariantCulture));
        // 老数据里结束早于开始 = 跨到次日（编辑窗原本禁止这种写法，手改 JSON 时兜底）
        if (TryStart(it, out var st) && t < st) t = t.AddDays(1);
        return t;
    }

    /// <summary>结束时刻相对开始时刻的跨度；不设结束时为 null。</summary>
    private static TimeSpan? Span(AgendaItem it)
    {
        var end = TryEnd(it);
        return TryStart(it, out var start) && end != null ? end.Value - start : null;
    }

    private static bool IsExcluded(AgendaItem it, DateTime date)
        => it.ExcludedDates?.Any(x => x == date.ToString("yyyy-MM-dd")) == true;

    /// <summary>母版的某一天是否要展开一个实例。规则都从母版的开始日算起。</summary>
    private static bool Matches(AgendaItem it, DateTime day, DateTime anchor)
    {
        if (day < anchor.Date) return false;
        string until = (it.RepeatUntil ?? "").Trim();
        if (until.Length > 0 && TryDate(until, out var last) && day.Date > last.Date) return false;

        string repeat = (it.Repeat ?? "").Trim().ToLowerInvariant();
        switch (repeat)
        {
            case AgendaRepeat.Daily: return true;
            case AgendaRepeat.Weekdays: return day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday;
            case AgendaRepeat.Weekly:
            {
                int wd = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;
                return (it.RepeatWeekdays ?? "").Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Any(x => int.TryParse(x, out int n) && n == wd);
            }
            case AgendaRepeat.Monthly:
                return day.Day == anchor.Day;   // 没有这一天的月份自然跳过
            case AgendaRepeat.Custom:
            {
                int n = it.RepeatInterval > 0 ? it.RepeatInterval : 1;
                bool week = string.Equals(it.RepeatUnit, "week", StringComparison.OrdinalIgnoreCase);
                int diff = week ? (int)((day.Date - anchor.Date).TotalDays / 7) : (int)(day.Date - anchor.Date).TotalDays;
                return diff >= 0 && diff % n == 0 && (week ? day.DayOfWeek == anchor.DayOfWeek : true);
            }
            default: return day.Date == anchor.Date;   // none / 未知值：只当天
        }
    }

    /// <summary>
    /// 某一天能看到的全部实例：含跨天区间的后续日，也含周期日程当天展开的实例。
    /// ★ 只虚拟展开，不写回 JSON —— 周期条目在文件里永远只有一条。
    /// </summary>
    public static List<AgendaOccurrence> OccurrencesForDate(PersonalAgendaBoard board, DateTime date)
    {
        var result = new List<AgendaOccurrence>();
        foreach (var it in board.Items ?? new List<AgendaItem>())
        {
            if (!TryStart(it, out var start)) continue;
            var end = TryEnd(it);
            var span = end != null ? end.Value - start : (TimeSpan?)null;
            string repeat = (it.Repeat ?? "").Trim().ToLowerInvariant();
            bool periodic = !string.Equals(repeat, AgendaRepeat.None, StringComparison.OrdinalIgnoreCase)
                            && Array.Exists(AgendaRepeat.All, x => x == repeat);

            if (!periodic)
            {
                var s = start;
                var e = span == null ? (DateTime?)s : s + span.Value;
                if (date.Date < s.Date || (e != null && date.Date > e.Value.Date)) continue;
                result.Add(new AgendaOccurrence
                {
                    Item = it, Date = date.Date, Start = s, End = e,
                    Continuation = date.Date > s.Date
                });
                continue;
            }

            if (IsExcluded(it, date.Date)) { /* 那一天被「仅这一次」改掉了，母版不再出 */ }
            // 往前扫最多 5 年：足以覆盖任何跨天区间 + 每月 / 每周规则，避免按天生成上百万条
            for (var cursor = start.Date; cursor <= date.Date; cursor = cursor.AddDays(1))
            {
                if ((date.Date - cursor).TotalDays > 366 * 5) break;
                if (!Matches(it, cursor, start) || IsExcluded(it, cursor)) continue;
                var s = cursor.Add(start.TimeOfDay);
                var e = span == null ? (DateTime?)s : s + span.Value;
                if (date.Date >= s.Date && (e == null || date.Date <= e.Value.Date))
                    result.Add(new AgendaOccurrence
                    {
                        Item = it, Date = date.Date, Start = s, End = e,
                        Continuation = date.Date > s.Date
                    });
                // 不能提前 break：每周只在周一展开时，周三这一格要靠继续往前扫才能找到那次实例
            }
        }
        return result;
    }

    /// <summary>内置四类的默认值。顺序即显示顺序。</summary>
    public static readonly (string Key, string Name, string Color)[] BuiltInDefaults =
    {
        (AgendaKind.Exam,     "考试",   "#EF4444"),
        (AgendaKind.Teaching, "教研",   "#3B82F6"),
        (AgendaKind.Material, "交材料", "#F59E0B"),
        (AgendaKind.Other,    "其他",   "#8B5CF6")
    };

    /// <summary>补齐缺失的内置分类并排序；返回是否有改动（有改动才需要落盘）。</summary>
    public static bool EnsureBuiltIns(PersonalAgendaBoard board)
    {
        bool changed = false;
        board.Categories ??= new List<AgendaCategory>();
        board.Items ??= new List<AgendaItem>();

        foreach (var (key, name, color) in BuiltInDefaults)
        {
            if (board.Categories.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)))
                continue;
            board.Categories.Add(new AgendaCategory
            {
                Key = key, Name = name, Color = color, BuiltIn = true,
                Sort = Array.FindIndex(BuiltInDefaults, x => x.Key == key)
            });
            changed = true;
        }
        foreach (var c in board.Categories)
            if (AgendaKind.IsBuiltIn(c.Key)) c.BuiltIn = true;
        return changed;
    }

    /// <summary>取分类名；未知分类原样显示 key，保证手改 JSON 也不会静默吞掉事项。</summary>
    public static string NameOf(PersonalAgendaBoard board, string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "其他";
        var c = board.Categories?.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        return c == null ? key : string.IsNullOrWhiteSpace(c.Name) ? key : c.Name;
    }

    public static string ColorOf(PersonalAgendaBoard board, string? key)
    {
        var c = board.Categories?.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(c?.Color) ? "#3B82F6" : c.Color;
    }

    /// <summary>
    /// 新增自定义分类。重名（忽略大小写）拒绝，返回 null；调用方据此提示，不要静默替换。
    /// </summary>
    public static AgendaCategory? AddCategory(PersonalAgendaBoard board, string name, string color)
    {
        string n = (name ?? "").Trim();
        if (n.Length == 0) return null;
        if (board.Categories == null) board.Categories = new List<AgendaCategory>();
        if (board.Categories.Any(c => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(c.Key, n, StringComparison.OrdinalIgnoreCase)))
            return null;

        string key = "custom_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var c = new AgendaCategory
        {
            Key = key, Name = n,
            Color = string.IsNullOrWhiteSpace(color) ? "#3B82F6" : color,
            BuiltIn = false, Sort = board.Categories.Count
        };
        board.Categories.Add(c);
        board.UpdatedAt = DateTime.Now;
        return c;
    }

    /// <summary>改名。内置分类只允许改名，不允许删除（「其他」是删除自定义分类时的兜底）。</summary>
    public static bool RenameCategory(PersonalAgendaBoard board, string key, string newName)
    {
        string n = (newName ?? "").Trim();
        if (n.Length == 0) return false;
        var c = board.Categories?.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        if (c == null) return false;
        if (board.Categories!.Any(x => x != c && string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase)))
            return false;
        c.Name = n;
        board.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>
    /// 删除分类。内置分类一律拒绝；自定义分类删除时，把使用它的事项迁到「其他」，
    /// 返回迁移条数（可能为 0）。★ 绝不连带删除事项 —— 那是用户的数据。
    /// </summary>
    public static int RemoveCategory(PersonalAgendaBoard board, string key, out string error)
    {
        error = "";
        var c = board.Categories?.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        if (c == null) { error = "分类不存在"; return -1; }
        if (c.BuiltIn || AgendaKind.IsBuiltIn(c.Key)) { error = "内置分类不能删除"; return -1; }

        int moved = 0;
        if (board.Items != null)
            foreach (var it in board.Items)
                if (string.Equals(it.Kind, c.Key, StringComparison.OrdinalIgnoreCase))
                { it.Kind = AgendaKind.Other; moved++; }

        board.Categories!.Remove(c);
        board.UpdatedAt = DateTime.Now;
        return moved;
    }

    /// <summary>新增 / 编辑一条事项。无 Id 时补确定性 Id（时间 + 标题 + 分类，便于诊断复现）。</summary>
    public static AgendaItem Upsert(PersonalAgendaBoard board, AgendaItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
            item.Id = "ag" + (item.Date + item.Start + item.Title + item.Kind).GetHashCode().ToString("X8");
        var old = board.Items?.FirstOrDefault(x => x.Id == item.Id);
        if (old == null) board.Items!.Add(item);
        else
        {
            old.Title = item.Title; old.Date = item.Date; old.Start = item.Start; old.End = item.End;
            old.Kind = item.Kind; old.Classes = item.Classes ?? new List<string>();
            old.Note = item.Note; old.RemindMinutes = item.RemindMinutes;
            old.Repeat = item.Repeat; old.RepeatWeekdays = item.RepeatWeekdays;
            old.RepeatInterval = item.RepeatInterval; old.RepeatUnit = item.RepeatUnit;
            old.RepeatUntil = item.RepeatUntil; old.ExcludedDates = item.ExcludedDates ?? new List<string>();
        }
        board.UpdatedAt = DateTime.Now;
        return old ?? item;
    }

    public static bool RemoveItem(PersonalAgendaBoard board, string id)
    {
        var it = board.Items?.FirstOrDefault(x => x.Id == id);
        if (it == null) return false;
        board.Items!.Remove(it);
        board.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>取某一天的自定义事项（含周期展开、跨天续天），转成统一行。</summary>
    public static List<AgendaEntry> CustomEntriesForDate(PersonalAgendaBoard board, DateTime date)
    {
        EnsureBuiltIns(board);
        var list = new List<AgendaEntry>();
        foreach (var occ in OccurrencesForDate(board, date))
        {
            var it = occ.Item;
            string time = TimeText(occ);
            string detail = (it.Classes == null || it.Classes.Count == 0 ? "" : string.Join("、", it.Classes))
                            + (string.IsNullOrWhiteSpace(it.Note) ? "" : (it.Classes?.Count > 0 ? " · " : "") + it.Note)
                            + (occ.Continuation ? " · 持续中" : "");
            list.Add(new AgendaEntry
            {
                Time = time,
                Title = it.Title,
                Detail = detail,
                Kind = it.Kind,
                KindName = NameOf(board, it.Kind),
                Color = ColorOf(board, it.Kind),
                Source = "我的日程",
                ItemId = it.Id,
                Note = it.Note ?? "",
                Done = IsDone(it, occ.Date),
                InstanceDate = occ.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                SortKey = occ.Start.Hour * 60 + occ.Start.Minute
            });
        }
        return Sort(list);
    }

    /// <summary>r234 这条事项在某一天算不算已完成：一次性看条目标记，周期按日期记 DoneDates。
    /// ★ 周期日程当天勾选只代表当天完成，别的周 / 天照旧未完成 —— 所以圆圈永远都显示，做完的重复事项第二天还会再出现。</summary>
    public static bool IsDone(AgendaItem it, DateTime date)
    {
        if (string.Equals(it.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase)) return it.Done;
        string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return it.DoneDates?.Contains(key, StringComparer.Ordinal) == true;
    }

    /// <summary>r234 切换某条事项在某一天的完成状态：一次性翻转条目标记，周期增删当日键。只动内存，存盘归调用方。</summary>
    public static void ToggleDone(AgendaItem it, DateTime date, PersonalAgendaBoard? board = null)
    {
        if (string.Equals(it.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase))
        {
            it.Done = !it.Done;
        }
        else
        {
            string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            it.DoneDates ??= new List<string>();
            if (!it.DoneDates.Remove(key)) it.DoneDates.Add(key);
        }
        if (board != null) board.UpdatedAt = DateTime.Now;
    }

    /// <summary>一行里的时间文案：同日只写 HH:mm–HH:mm，跨天带日期箭头。</summary>
    public static string TimeText(AgendaOccurrence occ)
    {
        string s = occ.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (occ.End == null) return s;
        var e = occ.End.Value;
        return occ.Start.Date == e.Date
            ? s + "–" + e.ToString("HH:mm", CultureInfo.InvariantCulture)
            : occ.Start.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture)
              + " → " + e.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>周期日程「仅这一次」：复制成一次性条目，母版那天打排除标记。</summary>
    public static AgendaItem MakeSingleOccurrence(AgendaItem master, DateTime instanceDate, out string excludedDate)
    {
        excludedDate = instanceDate.ToString("yyyy-MM-dd");
        TryStart(master, out var srcStart);
        var start = instanceDate.Date.Add(srcStart.TimeOfDay);
        var span = Span(master);
        var copy = new AgendaItem
        {
            Id = "ag" + Guid.NewGuid().ToString("N").Substring(0, 12),
            Title = master.Title,
            Date = excludedDate,
            Start = FormatFull(start),
            End = span == null ? "" : FormatFull(start + span.Value),
            Kind = master.Kind,
            Classes = new List<string>(master.Classes ?? new List<string>()),
            Note = master.Note,
            RemindMinutes = master.RemindMinutes,
            CreatedAt = DateTime.Now,
            Repeat = AgendaRepeat.None
        };
        return copy;
    }

    /// <summary>导出整包：分类 + 事项 + 版本，写进 .json 文件即可备份 / 迁移。</summary>
    public static string ExportJson(PersonalAgendaBoard board)
    {
        var pack = new PersonalAgendaExport
        {
            Version = 2,
            ExportedAt = DateTime.Now,
            Categories = board.Categories ?? new List<AgendaCategory>(),
            Items = board.Items ?? new List<AgendaItem>()
        };
        return JsonSerializer.Serialize(pack, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 导入整包。Mode: merge = 同 Id 保留本机；replace = 整包覆盖。
    /// 未知字段 / 旧版本缺字段都能吃，内置分类自动补齐。
    /// </summary>
    public static bool TryImportJson(string json, string mode, out PersonalAgendaBoard? imported, out string error)
    {
        imported = null;
        error = "";
        try
        {
            var pack = JsonSerializer.Deserialize<PersonalAgendaExport>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (pack?.Items == null) { error = "文件里没有日程列表。"; return false; }
            var board = new PersonalAgendaBoard
            {
                Categories = pack.Categories ?? new List<AgendaCategory>(),
                Items = pack.Items,
                UpdatedAt = DateTime.Now
            };
            EnsureBuiltIns(board);

            var current = new PersonalAgendaBoard { Categories = new List<AgendaCategory>(), Items = new List<AgendaItem>() };
            if (string.Equals(mode, "merge", StringComparison.OrdinalIgnoreCase))
            {
                var mine = Store.LoadPersonalAgenda();
                current.Categories = mine.Categories ?? new List<AgendaCategory>();
                current.Items = mine.Items ?? new List<AgendaItem>();
                EnsureBuiltIns(current);
                var ids = new HashSet<string>(current.Items.Select(x => x.Id), StringComparer.Ordinal);
                foreach (var it in board.Items)
                    if (!ids.Contains(it.Id)) { current.Items.Add(it); ids.Add(it.Id); }
                foreach (var c in board.Categories)
                    if (!current.Categories.Any(x => string.Equals(x.Key, c.Key, StringComparison.OrdinalIgnoreCase)
                                                     || string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase)))
                        current.Categories.Add(c);
                imported = current;
            }
            else imported = board;
            return true;
        }
        catch (Exception ex) { error = "文件读不懂：" + ex.Message; return false; }
    }

    /// <summary>
    /// 「关联班级」候选：账号上的任教班 + 当前教师所有调代课涉及的班。
    /// ★ 代课班常常不在账号的 ClassNames 里，但老师确实要给那个班留日程 / 交材料，必须能选到。
    /// </summary>
    public static List<string> ClassOptions(AppUser? user, ScheduleFile? teacherSchedule,
        IEnumerable<LessonOverride>? overrides)
    {
        var list = new List<string>();
        void Add(string? s)
        {
            string v = (s ?? "").Trim();
            if (v.Length > 0 && !list.Contains(v, StringComparer.Ordinal)) list.Add(v);
        }

        foreach (var c in user?.ClassNames ?? new List<string>()) Add(c);

        string me = TeacherScheduleMaintenance.MatchTeacher(user, teacherSchedule)
                    ?? (user?.Username ?? "");
        if (!string.IsNullOrWhiteSpace(me))
            foreach (var o in overrides ?? Enumerable.Empty<LessonOverride>())
                if (SameTeacher(o.Teacher, me) || SameTeacher(o.Teacher, user?.Username))
                    Add(o.ClassName);
        return list;
    }

    private static bool SameTeacher(string? a, string? b)
    {
        string x = NormTeacher(a), y = NormTeacher(b);
        return x.Length > 0 && y.Length > 0 && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormTeacher(string? s)
        => new string((s ?? "").Where(ch => !char.IsWhiteSpace(ch)
                                             && ch != '(' && ch != ')' && ch != '（' && ch != '）').ToArray());

    public static List<AgendaEntry> Sort(IEnumerable<AgendaEntry> entries)
        => entries.OrderBy(e => e.SortKey).ThenBy(e => e.Time, StringComparer.Ordinal).ToList();

    private static int ParseTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || !s.Contains(':')) return int.MaxValue;
        var p = s.Split(':');
        return int.TryParse(p[0], out int h) && int.TryParse(p[1], out int m) ? h * 60 + m : int.MaxValue;
    }
}
