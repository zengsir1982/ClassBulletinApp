using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>取某一天的自定义事项，转成统一行；颜色与分类名走同一张分类表。</summary>
    public static List<AgendaEntry> CustomEntriesForDate(PersonalAgendaBoard board, DateTime date)
    {
        string key = date.ToString("yyyy-MM-dd");
        EnsureBuiltIns(board);
        var list = new List<AgendaEntry>();
        foreach (var it in board.Items ?? new List<AgendaItem>())
        {
            if (!string.Equals(it.Date, key, StringComparison.Ordinal)) continue;
            string time = string.IsNullOrWhiteSpace(it.End) ? it.Start
                : string.IsNullOrWhiteSpace(it.Start) ? it.End : it.Start + "–" + it.End;
            list.Add(new AgendaEntry
            {
                Time = time,
                Title = it.Title,
                Detail = (it.Classes == null || it.Classes.Count == 0 ? "" : string.Join("、", it.Classes))
                         + (string.IsNullOrWhiteSpace(it.Note) ? "" : (it.Classes?.Count > 0 ? " · " : "") + it.Note),
                Kind = it.Kind,
                KindName = NameOf(board, it.Kind),
                Color = ColorOf(board, it.Kind),
                Source = "我的日程",
                ItemId = it.Id,
                Note = it.Note ?? "",
                SortKey = ParseTime(it.Start)
            });
        }
        return Sort(list);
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
