using System;
using System.Collections.Generic;

namespace ScheduleCore.Models;

/// <summary>
/// 个人日程里内置的分类键。★ 用字符串不用 enum：老版本 JSON 里出现未知分类时
/// 仍能原样保留，不会因为反序列化失败把整份日程丢掉。
/// </summary>
public static class AgendaKind
{
    public const string Exam = "exam";
    public const string Teaching = "teaching";
    public const string Material = "material";
    public const string Other = "other";

    public static readonly string[] BuiltInKeys = { Exam, Teaching, Material, Other };

    public static bool IsBuiltIn(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        foreach (var k in BuiltInKeys)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>
/// 日程分类。BuiltIn=true 的四类不可删（「其他」是删除自定义分类时的兜底归处）。
/// Color 存预设 hex 字符串，属于用户数据，不跟随主题切换。
/// </summary>
public class AgendaCategory
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#3B82F6";
    public bool BuiltIn { get; set; }
    public int Sort { get; set; }
}

/// <summary>周期口径。weekday 用 1=周一 … 7=周日，避免 .NET DayOfWeek 的 0=周日跟界面习惯打架。</summary>
public static class AgendaRepeat
{
    public const string None = "none";
    public const string Daily = "daily";
    public const string Weekdays = "weekdays";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";
    public const string Custom = "custom";

    public static readonly string[] All = { None, Daily, Weekdays, Weekly, Monthly, Custom };
}

/// <summary>一条自定义日程事项。时间存字符串：
/// <para>★ 新数据是完整 "yyyy-MM-dd HH:mm"，支持跨天；老数据仍是 Date + "HH:mm"，读取时自动补齐。</para>
/// <para>★ 周期日程只存一条母版，实例由 <see cref="ScheduleCore.Services.PersonalAgendaService.OccurrencesForDate"/> 虚拟展开，
/// 「仅这一次」的改动存成独立的一次性条目，并把那天记进母版的 ExcludedDates。</para>
/// </summary>
public class AgendaItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Date { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public string Kind { get; set; } = AgendaKind.Other;
    public List<string> Classes { get; set; } = new();
    public string Note { get; set; } = "";
    public int RemindMinutes { get; set; } = 15;
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>重复方式，见 <see cref="AgendaRepeat"/>。老 JSON 缺字段＝不重复。</summary>
    public string Repeat { get; set; } = AgendaRepeat.None;

    /// <summary>每周哪几天，逗号分隔的 1–7（1=周一）。</summary>
    public string RepeatWeekdays { get; set; } = "";

    /// <summary>自定义间隔：每隔 N 天 / N 周。</summary>
    public int RepeatInterval { get; set; } = 1;

    /// <summary>自定义间隔单位：day / week。</summary>
    public string RepeatUnit { get; set; } = "day";

    /// <summary>重复截止日（含当天）；空＝一直有效。</summary>
    public string RepeatUntil { get; set; } = "";

    /// <summary>被「仅这一次」改动 / 删掉的实例起始日，母版在这些日子不再展开。</summary>
    public List<string> ExcludedDates { get; set; } = new();

    /// <summary>r234 完成标记：一次性日程直接记在这条上；周期日程不看它（按日期记 DoneDates）。</summary>
    public bool Done { get; set; }

    /// <summary>r234 周期日程的完成日期表（yyyy-MM-dd）：当天勾选只代表当天完成，别的周 / 天照旧未完成。</summary>
    public List<string> DoneDates { get; set; } = new();
}

/// <summary>周期 / 跨天日程在某一天虚拟展开出来的一个实例。</summary>
public sealed class AgendaOccurrence
{
    public AgendaItem Item { get; set; } = new();
    public DateTime Date { get; set; }
    public DateTime Start { get; set; }
    public DateTime? End { get; set; }
    /// <summary>不是起始日，而是跨天区间的后续日（工作台标「持续中」）。</summary>
    public bool Continuation { get; set; }
    public string InstanceKey => Item.Id + "|" + Date.ToString("yyyy-MM-dd");
}

/// <summary>导出文件外层：带版本，将来格式升级还能认出来。</summary>
public sealed class PersonalAgendaExport
{
    public int Version { get; set; } = 2;
    public DateTime ExportedAt { get; set; } = DateTime.Now;
    public List<AgendaCategory> Categories { get; set; } = new();
    public List<AgendaItem> Items { get; set; } = new();
}

/// <summary>个人日程整板：分类表 + 事项表，一起存在 personal_agenda.json。</summary>
public class PersonalAgendaBoard
{
    public List<AgendaCategory> Categories { get; set; } = new();
    public List<AgendaItem> Items { get; set; } = new();
    public DateTime UpdatedAt { get; set; }
}

/// <summary>合成后的一行日程（课表 / 待办 / 通知 / 自定义事项共用）。</summary>
public class AgendaEntry
{
    public string Time { get; set; } = "";

    /// <summary>
    /// 这一条真正的时间段（<c>08:00-08:45</c> 这种原始写法，可含 <c>–</c> / <c>—</c>）。
    /// <para>★ 课程卡「只看当前」按它判当前上到第几节。别去解析 <see cref="Time"/> ——
    /// 那是给人看的展示文案，可能是「第3节 · 10:00–10:45」，也可能只有「第6节」；
    /// 拿它当数据源会在文案改版时静默失效（r245 把这一行统一成「第N节 · 时间」后，
    /// 「只看当前」就一直退回整天，谁也没报错）。</para>
    /// <para>空 = 没有可用的时间段（作息表没配这一节），按「没配时间」处理。</para>
    /// </summary>
    public string TimeRange { get; set; } = "";

    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Kind { get; set; } = "";
    public string KindName { get; set; } = "";
    public string Color { get; set; } = "#3B82F6";
    public string Source { get; set; } = "";
    public string ItemId { get; set; } = "";
    public int SortKey { get; set; }

    /// <summary>备注原文。工作台把鼠标移到标题上时用它做提示，不再挤进 Detail。</summary>
    public string Note { get; set; } = "";

    /// <summary>r234 完成标记：这一天的实例是否已完成（一次性存条目、周期按日期记）。</summary>
    public bool Done { get; set; }

    /// <summary>实例日期（yyyy-MM-dd）：周期日程按日期记完成时，工作台把这一天带回给服务层。</summary>
    public string InstanceDate { get; set; } = "";

    /// <summary>行首圆圈底色：完成时填分类色（勾是白的），未完成透明只描边。</summary>
    public string CircleBack => Done ? Color : "Transparent";

    /// <summary>给 ToolTip 用：没有备注时返回 null，WPF 就不会弹一个空白提示框。</summary>
    public string? NoteTip => string.IsNullOrWhiteSpace(Note) ? null : Note;
}
