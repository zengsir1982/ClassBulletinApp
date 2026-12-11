using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;

namespace ClassBulletinApp;

/// <summary>
/// 岗位矩阵的一格。<b>Primary</b> 是写回时继续使用的那条 Id；同格老数据里的其余条目放进
/// <see cref="Duplicates"/>，保存时打墓碑，墓碑仍留在文件里给晚到的旧指令 / 回执对账。
/// </summary>
internal sealed class DutyMatrixEntry
{
    public string Day { get; init; } = "";
    public string Role { get; init; } = "";
    public string Names { get; set; } = "";
    public DutyItem? Primary { get; init; }
    public List<DutyItem> Duplicates { get; init; } = new();
}

/// <summary>
/// 值日岗位矩阵的共同口径：编辑窗、悬浮便签、桌面背景都从这里取岗位和单元格文本。
/// <para>★ 只做显示 / 编辑辅助；真正的落盘仍走 DutyBoard 与 BoardSyncService.Apply()。</para>
/// </summary>
internal static class DutyPresentation
{
    /// <summary>岗位预设的展示顺序；选中后复制到班级，班级自己再改。</summary>
    public static readonly string[] PresetNames =
    {
        "常用五岗", "教室值日", "班级岗位", "卫生角", "简洁两岗"
    };

    static readonly Dictionary<string, string[]> Presets = new(StringComparer.Ordinal)
    {
        ["常用五岗"] = new[] { "扫地", "拖地", "擦黑板", "倒垃圾", "整理桌椅" },
        ["教室值日"] = new[] { "扫地", "拖地", "擦黑板", "倒垃圾", "关门窗", "讲台整理" },
        ["班级岗位"] = new[] { "值日班长", "晨检", "领读", "路队", "卫生区", "关灯断电" },
        ["卫生角"] = new[] { "扫地", "拖地", "擦窗台", "倒垃圾", "整理卫生角" },
        ["简洁两岗"] = new[] { "值日", "卫生" }
    };

    /// <summary>取一份新的预设副本：改返回的 List 绝不会改到预设库本身。</summary>
    public static List<string> FromPreset(string name)
    {
        if (Presets.TryGetValue(name ?? "", out var roles))
            return roles.ToList();
        return new List<string>();
    }

    /// <summary>岗位名：空值不建列；首尾空白去掉。</summary>
    public static string RoleName(string? s) => (s ?? "").Trim();

    /// <summary>
    /// 实际要画出来的岗位列：先用班级自己的 Roles；没有就从旧条目的 Duty 反推，
    /// 一条都没有时给一列「值日」，保证空板也能开始填。
    /// </summary>
    public static List<string> EffectiveRoles(DutyBoard board)
    {
        var roles = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in board.Roles ?? new List<DutyRole>())
        {
            string name = RoleName(r.Name);
            if (name.Length > 0 && seen.Add(name)) roles.Add(name);
        }

        var merged = Merge(board);
        foreach (string day in DutyItem.DayNames)
            foreach (var e in merged.Where(x => x.Day == day))
                if (e.Role.Length > 0 && seen.Add(e.Role)) roles.Add(e.Role);

        if (roles.Count == 0) roles.Add("值日");
        return roles;
    }

    /// <summary>
    /// 按 (星期, 岗位) 合并老条目：姓名不丢，重复项留作墓碑。
    /// </summary>
    public static List<DutyMatrixEntry> Merge(DutyBoard board)
    {
        var result = new List<DutyMatrixEntry>();
        var byKey = new Dictionary<string, DutyMatrixEntry>(StringComparer.Ordinal);

        foreach (var it in board.SortedItems())
        {
            string day = string.IsNullOrWhiteSpace(it.Day) ? "周一" : it.Day.Trim();
            string role = RoleName(it.Duty);
            if (role.Length == 0) role = "值日";
            string key = day + "\u001f" + role;

            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = new DutyMatrixEntry { Day = day, Role = role, Primary = it };
                byKey[key] = entry;
                result.Add(entry);
            }
            else if (!ReferenceEquals(entry.Primary, it))
            {
                entry.Duplicates.Add(it);
            }

            string names = (it.Names ?? "").Trim();
            if (names.Length == 0) continue;
            entry.Names = entry.Names.Length == 0 ? names : entry.Names + "、" + names;
        }

        return result;
    }

    /// <summary>取一格的人名（整板）。</summary>
    public static string CellText(DutyBoard board, string day, string role)
        => CellText(Merge(board), day, role);

    /// <summary>取一格的人名（已合并列表，渲染循环里避免反复 Merge）。</summary>
    public static string CellText(IEnumerable<DutyMatrixEntry> entries, string day, string role)
    {
        string d = (day ?? "").Trim();
        string r = RoleName(role);
        var sb = new System.Text.StringBuilder();
        foreach (var e in entries)
        {
            if (!string.Equals(e.Day, d, StringComparison.Ordinal)) continue;
            if (!string.Equals(e.Role, r, StringComparison.Ordinal)) continue;
            if (sb.Length > 0) sb.Append('、');
            sb.Append(e.Names);
        }
        return sb.ToString().Trim('、');
    }

    /// <summary>
    /// 今日主表要显示的星期：固定「每天」+ 今天。
    /// <para>r254：5 天模式下周末没有值日，周六 / 周日只留「每天」，不要把周末那两行又摆出来。</para>
    /// </summary>
    public static IReadOnlyList<string> TodayDays(DateTime date, int weekDays = 7)
    {
        string week = BackdropRenderer.WeekDayText(date.DayOfWeek);
        if (weekDays == 5 && (week == "周六" || week == "周日")) return new[] { "每天" };
        return new[] { "每天", week };
    }

    /// <summary>展示模式按钮 / 下拉上的中文标签。</summary>
    public static string ModeLabel(string mode) => mode switch
    {
        DutyViewModes.TodayFold => "今天",
        DutyViewModes.Week => "全周矩阵",
        DutyViewModes.Role => "岗位视图",
        _ => "今天"
    };

    /// <summary>三种模式的循环顺序（悬浮窗「视图」按钮用）。</summary>
    public static string NextMode(string mode) => mode switch
    {
        DutyViewModes.TodayFold => DutyViewModes.Week,
        DutyViewModes.Week => DutyViewModes.Role,
        _ => DutyViewModes.TodayFold
    };
}
