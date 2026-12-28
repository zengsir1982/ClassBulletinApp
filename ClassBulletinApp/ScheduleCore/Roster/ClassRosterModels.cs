using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Roster;

/// <summary>主花名册常量与内置字段目录（跨模块唯一权威身份源）。</summary>
public static class RosterConst
{
    public const string Schema = "cbroster-book/1";
    public const int MaxCustomFields = 20;

    public const string StatusActive = "active";
    public const string StatusLeft = "left";
    public const string StatusPending = "pending";

    public const string LevelStable = "stable";
    public const string LevelNo = "no";
    public const string LevelName = "name";

    public const string SourceManual = "manual";
    public const string SourceExcel = "excel";
    public const string SourceGrades = "grades";
    public const string SourceSeat = "seat";
    public const string SourceOcr = "ocr";

    // 内置字段 Id（与表格列、导入表头、粘贴列一一对应）
    public const string FName = "name";
    public const string FStudentNo = "studentno";
    public const string FClass = "class";
    public const string FEnrollYear = "enrollyear";
    public const string FGender = "gender";
    public const string FStatus = "status";
    public const string FSource = "source";
    public const string FNote = "note";

    /// <summary>内置字段定义：(Id, 名称, 类型, 默认宽度)。姓名不可删除；其余可调显隐/宽度/顺序。</summary>
    public static readonly (string Id, string Name, string Type, double Width)[] BuiltIns =
    {
        (FName, "姓名", "text", 92),
        (FStudentNo, "学号 / 考号", "text", 112),
        (FClass, "班级", "text", 118),
        (FEnrollYear, "入学届", "text", 68),
        (FGender, "性别", "text", 54),
        (FStatus, "在册状态", "text", 86),
        (FSource, "来源", "text", 80),
        (FNote, "备注", "text", 140)
    };

    public static string StatusLabel(string? status) => (status ?? "").ToLowerInvariant() switch
    {
        StatusLeft => "已转出",
        StatusPending => "待校对",
        _ => "在册"
    };

    public static string SourceLabel(string? source) => (source ?? "").ToLowerInvariant() switch
    {
        SourceExcel => "电子表格",
        SourceGrades => "成绩中心",
        SourceSeat => "座位表",
        SourceOcr => "图片识别",
        _ => "手工"
    };
}

/// <summary>花名册字段定义（内置列 + 自定义列统一登记，支持显隐 / 宽度 / 顺序 / 软删除）。</summary>
public class RosterFieldDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>text | number | date | single | tags</summary>
    public string Type { get; set; } = "text";
    public bool BuiltIn { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>软删除：列隐藏、历史值保留在 <see cref="ClassRosterStudent.Extra"/>，可恢复。</summary>
    public bool Deleted { get; set; }
    public double Width { get; set; } = 112;
    public int Order { get; set; }
}

/// <summary>主花名册一名学生（跨模块稳定身份）。</summary>
public class ClassRosterStudent
{
    /// <summary>稳定身份：优先沿用成绩花名册 StableId（入学届|姓名|考号）；无考号时 nm:姓名。</summary>
    public string StudentId { get; set; } = "";
    public string Name { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string EnrollYear { get; set; } = "";
    public string Gender { get; set; } = "";
    /// <summary>active | left | pending</summary>
    public string Status { get; set; } = RosterConst.StatusActive;
    /// <summary>stable（带 StableId/学号）| no（仅学号）| name（仅姓名，弱身份，需校对）</summary>
    public string IdentityLevel { get; set; } = RosterConst.LevelStable;
    /// <summary>manual | excel | grades | seat | ocr</summary>
    public string Source { get; set; } = RosterConst.SourceManual;
    public string Note { get; set; } = "";
    /// <summary>自定义字段值：字段 Id → 文本。</summary>
    public Dictionary<string, string> Extra { get; set; } = new(StringComparer.Ordinal);
    /// <summary>班级轨迹（迁移自成绩花名册或手工改班时追加）。</summary>
    public List<RosterClassChange> History { get; set; } = new();
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    public bool IsActive => string.Equals(Status, RosterConst.StatusActive, StringComparison.OrdinalIgnoreCase);
}

public class RosterClassChange
{
    public string ClassKey { get; set; } = "";
    public string At { get; set; } = "";
    public string Note { get; set; } = "";
}

public class RosterSyncLog
{
    public string At { get; set; } = "";
    /// <summary>excel | grades | seat | manual | bootstrap</summary>
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Added { get; set; }
    public int Renamed { get; set; }
    public int Updated { get; set; }
    public int Conflict { get; set; }
}

/// <summary>主花名册总账（DataDir\roster\roster.json）。</summary>
public class ClassRosterBook
{
    public string Schema { get; set; } = RosterConst.Schema;
    public string UpdatedAt { get; set; } = "";
    public List<RosterFieldDef> Fields { get; set; } = new();
    public List<ClassRosterStudent> Students { get; set; } = new();
    public List<RosterSyncLog> SyncLogs { get; set; } = new();

    /// <summary>
    /// 各账号在「学生花名册」里勾选的维护班级子集：键 = "u:登录名"，值 = 归一后的班级名。
    /// <para>★ 空 / 不存在 = 该账号默认维护全部任教班；管理员恒看全校班级，不使用本项。</para>
    /// <para>★ 存本机 roster.json 而不写 users.json，避免随用户包下发覆盖教师机上的个人选择。</para>
    /// </summary>
    public Dictionary<string, List<string>> MaintenanceScopes { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>同步/导入差异：新增 / 改名 / 更新 / 同名冲突 / 疑似转出 / 未变化。</summary>
public class RosterSyncItem
{
    /// <summary>new | rename | update | conflict | left | unchanged | restore</summary>
    public string Kind { get; set; } = "new";
    public string StudentId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string Source { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string EnrollYear { get; set; } = "";
    /// <summary>冲突候选（同名不同班等），供界面选择。</summary>
    public List<string> Candidates { get; set; } = new();
}

public class RosterSyncDiff
{
    public int Added { get; set; }
    public int Renamed { get; set; }
    public int Updated { get; set; }
    public int Conflict { get; set; }
    public int LeftPending { get; set; }
    public int Unchanged { get; set; }
    public List<RosterSyncItem> Items { get; set; } = new();
    public List<RosterIncomingStudent> Incoming { get; set; } = new();

    public string Summary => $"新增 {Added} / 改名 {Renamed} / 更新 {Updated} / 同名冲突 {Conflict} / 疑似转出 {LeftPending} / 未变化 {Unchanged}";
}

/// <summary>从外部来源读入的一条待同步学生（电子表格 / 成绩 / 座位表 / 座位表识别）。</summary>
public class RosterIncomingStudent
{
    public string StudentId { get; set; } = "";
    public string Name { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string EnrollYear { get; set; } = "";
    public string Gender { get; set; } = "";
    public string Note { get; set; } = "";
    public string Source { get; set; } = RosterConst.SourceExcel;
    public Dictionary<string, string> Extra { get; set; } = new(StringComparer.Ordinal);
}
