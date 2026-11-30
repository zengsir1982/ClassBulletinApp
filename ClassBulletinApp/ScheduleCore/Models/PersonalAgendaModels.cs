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

/// <summary>一条自定义日程事项。Date/Start/End 存字符串，避免 DateTime 的时区与 Kind 干扰。</summary>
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

    /// <summary>给 ToolTip 用：没有备注时返回 null，WPF 就不会弹一个空白提示框。</summary>
    public string? NoteTip => string.IsNullOrWhiteSpace(Note) ? null : Note;
}
