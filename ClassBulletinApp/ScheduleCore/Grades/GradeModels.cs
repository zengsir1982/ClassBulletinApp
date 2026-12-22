using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ScheduleCore.Grades;

/// <summary>成绩统计模块的常量与归一化工具（v0.7 口径）。</summary>
public static class GradeConst
{
    /// <summary>v6（v1.3）：等级人数 / 目标人数改为累计口径（≥ 该等级线），旧库载入时自动换算。</summary>
    public const int SchemaVersion = 6;

    public const string KindSubject = "Subject";
    public const string KindComposite = "Composite";
    public const string CompA = "A";
    public const string CompB = "B";
    public const string CompRaw = "Raw";

    public static readonly string[] BandOrder = { "A+", "A", "B+", "B", "C" };

    /// <summary>辅导清单状态（v0.9）。</summary>
    public static readonly string[] NoteStatuses = { "待跟进", "辅导中", "已提升", "已转化" };

    public const string StatusOk = "正常";
    public const string StatusAbsent = "缺考";
    public const string StatusEmpty = "未录";
    public const string StatusExempt = "免考";

    public const string BandSourceDefault = "系统设定";
    public const string BandSourceImportedG = "导入版本(G)";
    public const string BandSourceImportedPlain = "导入版本(无G)";
    public const string BandSourceTable = "导入表";
    public const string BandSourceManual = "手填";
    public const string BandSourceRecalc = "重算";

    /// <summary>目标人数来源：系统设定（实考 × 锚点） / 导入·起点指标（起点 ≠ 本次目标，默认不接，需老师明确导入）。</summary>
    public const string TargetSourceDefault = "系统设定";
    public const string TargetSourceStart = "导入·起点指标（起点≠目标）";

    /// <summary>科目同名归一：道法/道德与法治、生物/生物学 等。</summary>
    public static string NormSubject(string? s)
    {
        var v = (s ?? "").Trim().Replace(" ", "").Replace("　", "");
        if (v.Length == 0) return "";
        if (v is "总分A" or "总分a") return "总分A";
        if (v is "总分B" or "总分b") return "总分B";
        if (v.StartsWith("总分A") && v.Length <= 6 && !v.Contains("等级")) return "总分A";
        if (v.StartsWith("总分B") && v.Length <= 6 && !v.Contains("等级")) return "总分B";
        if (v == "道德与法治" || v == "道德法治" || v == "政治" || v == "思想品德") return "道法";
        if (v == "生物学") return "生物";
        if (v == "体育与健康" || v == "体育健康") return "体育";
        return v;
    }

    /// <summary>班级名归一：七年级22班 / 七22 / 七01 / 22班 → 七年级22班；八年级22班 / 八22 / 22 → 八年级22班；无年级前缀时保持「N班」。</summary>
    public static string NormClass(string? s)
    {
        var v = (s ?? "").Trim().Replace(" ", "").Replace("　", "");
        if (v.Length == 0) return "";
        var m = Regex.Match(v, @"^七(?:年级)?[（(]?(\d+)[)）]?班?$");
        if (m.Success) return "七年级" + int.Parse(m.Groups[1].Value) + "班";
        m = Regex.Match(v, @"^八(?:年级)?[（(]?(\d+)[)）]?班?$");
        if (m.Success) return "八年级" + int.Parse(m.Groups[1].Value) + "班";
        m = Regex.Match(v, @"^九(?:年级)?[（(]?(\d+)[)）]?班?$");
        if (m.Success) return "九年级" + int.Parse(m.Groups[1].Value) + "班";
        m = Regex.Match(v, @"^(七年级|八年级|九年级)[（(]?(\d+)[)）]?(班)?$");
        if (m.Success) return m.Groups[1].Value + int.Parse(m.Groups[2].Value) + "班";
        m = Regex.Match(v, @"^(\d+)[班]?$");
        if (m.Success) return int.Parse(m.Groups[1].Value) + "班";
        return v;
    }

    /// <summary>
    /// 两个班名是否指同一个班：先 <see cref="NormClass"/> 归一（八年级(22)班 / 八22 → 八年级22班）。
    /// <para>账号里只写「22班」（不带年级前缀）时按班号匹配任意年级（七22 / 八22 都算）；
    /// 带年级前缀的必须年级 + 班号都一致。成绩册里的 ClassKey 一律是归一后的全名。</para>
    /// </summary>
    public static bool SameClass(string? a, string? b)
    {
        string na = NormClass(a), nb = NormClass(b);
        if (na.Length == 0 || nb.Length == 0) return false;
        if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)) return true;
        if (na.StartsWith("七") || na.StartsWith("八") || na.StartsWith("九")) return false;
        string ca = ClassNo(na), cb = ClassNo(nb);
        return ca.Length > 0 && ca == cb;
    }

    /// <summary>班级自然排序拆分：年级（七年级 1 / 八年级 2 / 九年级 3 / 其它 9）+ 班号数值（取不到 = int.MaxValue）。</summary>
    public static (int Grade, int No) ClassSortParts(string? classKey)
    {
        string c = NormClass(classKey ?? "");
        int g = c.StartsWith("七年级") ? 1 : c.StartsWith("八年级") ? 2 : c.StartsWith("九年级") ? 3 : 9;
        string no = ClassNo(c);
        int n = int.TryParse(no, out var v) ? v : int.MaxValue;
        return (g, n);
    }

    /// <summary>班级自然排序比较器：年级 → 班号数值 → 原名（八2班 在 八10班 前，不能按字符串逐位比）。</summary>
    public static int CompareClass(string? a, string? b)
    {
        var pa = ClassSortParts(a);
        var pb = ClassSortParts(b);
        int c = pa.Grade.CompareTo(pb.Grade);
        if (c != 0) return c;
        c = pa.No.CompareTo(pb.No);
        if (c != 0) return c;
        return string.Compare(a ?? "", b ?? "", StringComparison.Ordinal);
    }

    /// <summary>班级名比较器（OrderBy / ThenBy 用）。</summary>
    public static readonly IComparer<string> ClassComparer = Comparer<string>.Create(CompareClass);

    /// <summary>
    /// 班级排序键（字符串，可直接当 DataGrid 的 SortMemberPath）：
    /// 如 八2班 → <c>"02|00002|八年级2班"</c>、八10班 → <c>"02|00010|八年级10班"</c>，按字符串升序即自然序号顺序。
    /// </summary>
    public static string ClassSortKey(string? classKey)
    {
        var (g, n) = ClassSortParts(classKey);
        if (n == int.MaxValue) n = 99999;
        return $"{g:D2}|{n:D5}|{NormClass(classKey ?? "")}";
    }

    /// <summary>去掉「考生数学成绩表 / 成绩表」等尾巴，让同场考试不同导出版本落到同一考次。</summary>
    public static string NormExamTitle(string? s)
    {
        var v = (s ?? "").Trim();
        if (v.Length == 0) return "";
        v = Regex.Replace(v, @"[（(]?(分班版|联考版|校级)[)）]?$", "");
        v = Regex.Replace(v, @"(考生[^0-9]{0,8}?)?(成绩)?表$", "");
        v = Regex.Replace(v, @"考生[^0-9]{0,8}?成绩$", "");
        v = v.Trim(' ', '-', '_', '·', '：', ':');
        return v.Length == 0 ? (s ?? "").Trim() : v;
    }

    /// <summary>姓名脱敏：三字 林*满、两字 林*、四字 欧**娜。</summary>
    public static string MaskName(string? name)
    {
        var v = (name ?? "").Trim();
        if (v.Length <= 1) return v;
        if (v.Length == 2) return v[..1] + "*";
        return v[..1] + new string('*', v.Length - 2) + v[^1..];
    }

    /// <summary>考号脱敏：5625••07（8 位）；更短的只留前 2 后 1 或全掩码。</summary>
    public static string MaskExamNo(string? no)
    {
        var v = (no ?? "").Trim();
        if (v.Length == 0) return "";
        if (v.Length >= 7) return v[..4] + "••" + v[^2..];
        if (v.Length >= 4) return v[..2] + "••" + v[^1..];
        return new string('•', v.Length);
    }

    /// <summary>
    /// 学生内部主键（v0.8 修正）：考次 + 班级 + 考号。
    /// 考号只在「同一次考试内」唯一，跨年级 / 跨届会重复（如 七22班 与 八22班 同考号是不同学生），
    /// 所以主键必须带考次与班级，否则学生名册会互相覆盖（临界生名单串班）。
    /// </summary>
    public static string StudentId(string examId, string classKey, string examNo, string name)
        => !string.IsNullOrWhiteSpace(examNo)
            ? $"{examId}|{classKey}|{examNo.Trim()}"
            : $"{examId}|{classKey}|L:{name.Trim()}";

    /// <summary>同一学生跨考次判定：姓名 + 考号一致（考号两端都为空时才只比姓名）。</summary>
    public static bool SameStudent(string? nameA, string? examNoA, string? nameB, string? examNoB)
    {
        var na = (nameA ?? "").Trim(); var nb = (nameB ?? "").Trim();
        var ea = (examNoA ?? "").Trim(); var eb = (examNoB ?? "").Trim();
        if (na.Length == 0 && ea.Length == 0) return false;
        if (ea.Length > 0 && eb.Length > 0) return ea == eb && na == nb;
        return na.Length > 0 && na == nb;
    }

    /// <summary>
    /// 稳定学生身份（花名册 · v1.0）：入学届 + 姓名 + 考号。跨考次 / 跨班级 / 跨年级不变，
    /// 解决七年级 → 八年级同一学生升学后成长轨迹断线（考次主键按场隔离，不能当身份用）。
    /// <para>入学届未知时用「?」，只按姓名 + 考号关联（并提示补全花名册）。</para>
    /// </summary>
    public static string StableId(string? name, string? examNo, string? enrollYear)
    {
        var n = (name ?? "").Trim().Replace(" ", "").Replace("　", "");
        var e = (examNo ?? "").Trim().Replace(" ", "").Replace("　", "");
        var y = (enrollYear ?? "").Trim();
        if (y.Length == 0) y = "?";
        if (n.Length == 0 && e.Length == 0) return "";
        return y + "|" + n + "|" + e;
    }

    /// <summary>班级年级前缀：七年级 / 八年级 / 九年级；认不出返回空。</summary>
    public static string GradeOfClass(string? classKey)
    {
        var c = NormClass(classKey);
        if (c.StartsWith("七年级")) return "七年级";
        if (c.StartsWith("八年级")) return "八年级";
        if (c.StartsWith("九年级")) return "九年级";
        return "";
    }

    /// <summary>年级 → 入学届序号（七年级 = 0，八年级 = 1，九年级 = 2）。</summary>
    public static int GradeIndex(string grade)
        => grade == "七年级" ? 0 : grade == "八年级" ? 1 : grade == "九年级" ? 2 : -1;

    /// <summary>
    /// 提取班号（七年级22班 / 八22 / 22班 → "22"）。
    /// 升学前后班号不变（22班升22班），是跨年级匹配同一学生的关键 —— 因为考号编码会变：
    /// 七年级「班级+序号」(56252201 = 22班01号)，八年级「年级流水号」(56250719)，不能靠考号跨年级关联。
    /// </summary>
    public static string ClassNo(string? classKey)
    {
        var c = NormClass(classKey);
        var m = Regex.Match(c, @"(\d+)班$");
        return m.Success ? m.Groups[1].Value : "";
    }

    /// <summary>
    /// 升学匹配键：入学届 + 班号 + 姓名。
    /// <para>用于跨年级把同一学生串成一条花名册：考号在七→八之间会重新编号（班级+序号 → 年级流水号），
    /// 而班号 + 姓名升学前后稳定、且同班同名实测为 0，可作为可靠关联键。</para>
    /// </summary>
    public static string PromoteKey(string? enrollYear, string? name, string? classKey)
    {
        var n = (name ?? "").Trim().Replace(" ", "").Replace("　", "");
        var no = ClassNo(classKey);
        if (n.Length == 0 || no.Length == 0) return "";
        var y = (enrollYear ?? "").Trim();
        return y + "|" + no + "|" + n;
    }

    /// <summary>从 StableId（入学届|姓名|考号）里取出入学届；取不到返回空。</summary>
    public static string EnrollYearOf(string? stableId)
    {
        var s = (stableId ?? "").Trim();
        if (s.Length == 0) return "";
        int i = s.IndexOf('|');
        return i > 0 ? s.Substring(0, i) : "";
    }

    /// <summary>表内科目 → 内部科目集（忽略「总分」三张：由合成总分单独算）。</summary>
    public static readonly string[] CompositeComponentsA = { "语文", "数学", "英语", "体育", "物理", "化学" };
}

/// <summary>成绩册（只在教师机本机：%APPDATA%\ClassBulletinApp\grades.json）。</summary>
public class GradeBook
{
    public int SchemaVersion { get; set; } = GradeConst.SchemaVersion;
    public List<GradeStudent> Students { get; set; } = new();
    public List<GradeExam> Exams { get; set; } = new();
    public List<ExamSheet> Sheets { get; set; } = new();
    public List<ExamTotal> Totals { get; set; } = new();
    public GradeSettings Settings { get; set; } = new();
    public List<FullScoreTemplate> FullScoreTemplates { get; set; } = new();
    public List<ExamItemSet> ItemSets { get; set; } = new();
    public List<ItemStats> ItemStats { get; set; } = new();
    /// <summary>辅导备注 / 辅导清单（v0.9）：按学生记录，跨考次用 姓名 + 考号 关联。</summary>
    public List<StudentNote> Notes { get; set; } = new();
    /// <summary>任教班级花名册（v1.0）：跨考次 / 跨年级稳定学生身份，按 StableId 关联成长轨迹。</summary>
    public List<RosterStudent> Roster { get; set; } = new();
    public string LastImportNote { get; set; } = "";
}

public class GradeStudent
{
    /// <summary>内部主键：有考号用考号；没有则用本地键（不会写进导出、日志）。</summary>
    public string Id { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string ExamNo { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    /// <summary>花名册稳定身份（v1.0）：入学届 + 姓名 + 考号。跨考次 / 年级不变，空 = 未关联。</summary>
    public string StableId { get; set; } = "";
}

/// <summary>
/// 花名册学生（v1.0）：一个真实学生跨年级 / 跨考次只有一条，StableId = 入学届 + 姓名 + 考号。
/// <para>七年级 22 班升到八年级 22 班时考号 / 班级会变，但 StableId 不变 → 成长轨迹不断线。</para>
/// </summary>
public class RosterStudent
{
    /// <summary>稳定身份（GradeConst.StableId 生成）。</summary>
    public string StableId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ExamNo { get; set; } = "";
    /// <summary>入学届（如 2026 = 2026 年秋入七年级；空 = 未知，按姓名 + 考号关联）。</summary>
    public string EnrollYear { get; set; } = "";
    /// <summary>当前年级（七 / 八 / 九年级），升学后更新。</summary>
    public string Grade { get; set; } = "";
    /// <summary>当前班级（升学后更新为八年级 XX 班）。</summary>
    public string ClassKey { get; set; } = "";
    /// <summary>历次就读班级（年级 + 班级 + 起止考次），供成长轨迹跨年级对照。</summary>
    public List<RosterPlacement> Placements { get; set; } = new();
    public bool Active { get; set; } = true;
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>花名册学生的一次班级归属（如 七年级22班 @ 七上期中 → 八年级22班 @ 八上月考）。</summary>
public class RosterPlacement
{
    public string ClassKey { get; set; } = "";
    public string Grade { get; set; } = "";
    /// <summary>该班级里的考号（升学后可能重排）。</summary>
    public string ExamNo { get; set; } = "";
    /// <summary>开始考次 Id / 标题。</summary>
    public string FromExamId { get; set; } = "";
    public string FromExamTitle { get; set; } = "";
    public string ToExamTitle { get; set; } = "";
}

public class GradeExam
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string NormalizedTitle { get; set; } = "";
    public string Kind { get; set; } = "其他";
    public string Scope { get; set; } = "市级统考";
    public bool IsJoint { get; set; }
    public string Term { get; set; } = "";
    public string Date { get; set; } = "";
    /// <summary>表内列 / 重算（合成总分口径）。</summary>
    public string CompositeMode { get; set; } = "表内列";
    public string CreatedAt { get; set; } = "";
    /// <summary>合成总分等级线（v1.2f · 等级分数线表导入）：总分A / 总分B / 总分 各一套。</summary>
    public List<ExamTotalBands> TotalBands { get; set; } = new();
}

/// <summary>一场考试里某条合成总分（总分A / 总分B / 总分）的等级线（v1.2f · 等级分数线表导入）。</summary>
public class ExamTotalBands
{
    /// <summary>A = 总分A / B = 总分B / Raw = 总分（原始）。</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>来源：导入表；空 = 没导入。</summary>
    public string Source { get; set; } = "";
    public List<Band> Bands { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
}

public class Band
{
    public string Name { get; set; } = "";
    public decimal MinScore { get; set; }
    public string BandText { get; set; } = "";
    /// <summary>
    /// 目标人数（累计口径，v6 起）：A+~B = 达到该等级线及以上「至少 N 人」；C = 低于 B 线「至多 N 人」。
    /// <para>例：A+ 4、A 17 表示 ≥A+ 线 4 人、≥A 线 17 人（含 A+ 那 4 人）；A 的目标 17 也含 A+ 目标。</para>
    /// </summary>
    public int? TargetCount { get; set; }
    /// <summary>目标方向：ge（至少 N 人，A+~B 累计） / le（压降到 ≤N，C）。</summary>
    public string Direction { get; set; } = "ge";
}

public class ScoreRow
{
    public string StudentId { get; set; } = "";
    public decimal? Score { get; set; }
    public string Status { get; set; } = GradeConst.StatusOk;
    public int? ClassRank { get; set; }
    public int? SchoolRank { get; set; }
    public int? LeagueRank { get; set; }
    /// <summary>导入表里的等级列（G / 无G 各自一套）；未导入等级则为空。</summary>
    public string? BandFromSource { get; set; }
    /// <summary>导入的等级口径版本：G / 无G；未导入为空。</summary>
    public string BandVersion { get; set; } = "";
    /// <summary>分项：笔试 / 口语 / 实验 / 卷1 / 卷2。</summary>
    public Dictionary<string, decimal>? Parts { get; set; }
    public List<string>? MissingParts { get; set; }
    public decimal? GradePoint { get; set; }
}

public class ExamSheet
{
    public string Id { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string ClassKey { get; set; } = "";
    /// <summary>Subject（单科）/ Composite（合成成绩单）。</summary>
    public string Kind { get; set; } = GradeConst.KindSubject;
    /// <summary>合成键：A / B / Raw；单科为空。</summary>
    public string CompositeKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public decimal FullScore { get; set; }
    public string BandSource { get; set; } = GradeConst.BandSourceDefault;
    public string BandVersion { get; set; } = "";
    public List<Band> Bands { get; set; } = new();
    public string TargetSource { get; set; } = "系统设定";
    public decimal CriticalMargin { get; set; } = 4m;
    public bool ZeroCounts { get; set; } = true;
    public List<ScoreRow> Rows { get; set; } = new();
    public bool Edited { get; set; }
    public string UpdatedAt { get; set; } = "";
}

public class ExamTotal
{
    public string ExamId { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string StudentId { get; set; } = "";
    public decimal? TotalA { get; set; }
    public decimal? TotalB { get; set; }
    public decimal? TotalRaw { get; set; }
    public decimal? GradePointTotal { get; set; }
    public int? ClassRankA { get; set; }
    public int? ClassRankB { get; set; }
    public int? ClassRankRaw { get; set; }
    public int? SchoolRankA { get; set; }
    public int? SchoolRankB { get; set; }
    public int? SchoolRankRaw { get; set; }
    public int? LeagueRankA { get; set; }
    public int? LeagueRankB { get; set; }
    public int? LeagueRankRaw { get; set; }
    public bool Partial { get; set; }
    public List<string> Missing { get; set; } = new();
}

public class SubjectRule
{
    public string Subject { get; set; } = "";
    public decimal FullScore { get; set; }
    /// <summary>英语：含口语；物化：含实验。</summary>
    public bool IncludeOral { get; set; }
    public bool IncludeExperiment { get; set; }
    /// <summary>中考口径的笔试 / 口语满分（仅提示用；每次考试可改）。</summary>
    public decimal WrittenFull { get; set; }
    public decimal OralFull { get; set; }
    public decimal ExperimentFull { get; set; } = 10m;
    public decimal ExperimentWeightOfSubject { get; set; } = 0.10m;
    /// <summary>口径说明（如「期中 95 + 25 / 中考 90 + 30」）。</summary>
    public string WrittenFullNote { get; set; } = "";
}

public class CompositeRule
{
    public string Key { get; set; } = "A";
    public string Name { get; set; } = "总分A";
    public decimal FullScore { get; set; } = 600m;
    /// <summary>科目 → 折算权重（0 或缺席按未开课处理）。</summary>
    public Dictionary<string, decimal> Weights { get; set; } = new();
}

public class GradeSettings
{
    public decimal CriticalMargin { get; set; } = 4m;
    public decimal TotalCriticalMargin { get; set; } = 8m;
    public bool OnlyPushUnmetBands { get; set; } = true;
    /// <summary>默认锚点：A+ 10 / A 25 / B+ 25 / B 20 / C ≤20（累计 10 / 35 / 60 / 80）。</summary>
    public decimal[] CoverAnchors { get; set; } = { 10m, 25m, 25m, 20m, 20m };
    public bool CountZeroAsAttended { get; set; } = true;
    /// <summary>v1.5 等级达标率排位权重（A+ / B+ / B / 平均分），默认 10/20/10/10。</summary>
    public RankWeights RankWeights { get; set; } = new();
    public bool ShowSchoolRank { get; set; } = true;
    public bool ShowLeagueRank { get; set; } = true;
    public bool SubjectSeeAllSubjects { get; set; } = true;
    public bool SubjectSeeOtherNotes { get; set; } = false;
    public bool SubjectExportAllDetails { get; set; } = false;
    public bool MaskNameOnExport { get; set; } = true;
    public bool MaskExamNo { get; set; } = true;
    public bool ExportCaliberLine { get; set; } = true;
    /// <summary>同场 G / 无 G 等级口径：ImportedVersion（默认，以导入版本等级列为准）/ Recalc（按本机线重算）。</summary>
    public string GradeBandPolicy { get; set; } = "ImportedVersion";
    public decimal CapBPlus { get; set; } = 0.75m;
    public decimal CapB { get; set; } = 0.60m;
    public List<SubjectRule> SubjectRules { get; set; } = new();
    public List<CompositeRule> CompositeRules { get; set; } = new();
    public string LastImportedSignature { get; set; } = "";
}

/// <summary>辅导备注 / 辅导清单记录（v0.9）：只存本机成绩册，不进数据包、不上传。</summary>
public class StudentNote
{
    public string Id { get; set; } = "";
    /// <summary>录入时所在考次的学生主键；跨考次用 姓名 + 考号 关联。</summary>
    public string StudentId { get; set; } = "";
    public string StudentName { get; set; } = "";
    public string ExamNo { get; set; } = "";
    public string ClassKey { get; set; } = "";
    /// <summary>花名册稳定身份（v1.0）：升学后考号重排也能按同一人聚合备注；空 = 老备注按姓名+考号。</summary>
    public string StableId { get; set; } = "";
    /// <summary>相关考次 / 科目（空 = 通用 / 班主任）。</summary>
    public string ExamId { get; set; } = "";
    public string Subject { get; set; } = "";
    /// <summary>待跟进 / 辅导中 / 已提升 / 已转化。</summary>
    public string Status { get; set; } = "待跟进";
    public string Text { get; set; } = "";
    public string Author { get; set; } = "";
    /// <summary>手工 / 逐题热力 / 成长轨迹 / 辅导清单。</summary>
    public string Source { get; set; } = "手工";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>满分表模板（v0.7 拍板 · 数学 120 预置两套，可另存）。</summary>
public class FullScoreTemplate
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subject { get; set; } = "数学";
    public decimal PaperFull { get; set; } = 120m;
    public List<FullScoreTemplateItem> Items { get; set; } = new();
}

public class FullScoreTemplateItem
{
    public string Code { get; set; } = "";
    public decimal FullScore { get; set; }
    public string Paper { get; set; } = "卷2";
    public string Type { get; set; } = "Item";
    public int GroupSize { get; set; }
}

/// <summary>逐题题目元数据：每场 × 每科一份。</summary>
public class ExamItemSet
{
    public string Id { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string Subject { get; set; } = "";
    public decimal FullScore { get; set; }
    public string TemplateId { get; set; } = "";
    public string Source { get; set; } = "推断+确认";
    public string ConfirmedBy { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public List<ItemDef> Items { get; set; } = new();
}

public class ItemDef
{
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public string Group { get; set; } = "";
    public int Order { get; set; }
    public decimal FullScore { get; set; }
    public decimal Step { get; set; } = 1m;
    /// <summary>Item / ItemGroup / SubItem</summary>
    public string Type { get; set; } = "Item";
    public int GroupSize { get; set; }
    public string Paper { get; set; } = "";
    /// <summary>组列补录子题分（长度 = GroupSize；默认 null → 只出组级）。</summary>
    public List<decimal?>? SubScores { get; set; }
    /// <summary>首版留空不建库。</summary>
    public string? KnowledgeTag { get; set; }
}

/// <summary>得分矩阵：items 定列序；rows[StudentId] = 每列得分（null = 缺考 / 未录，0 = 0 分）。</summary>
public class ItemScoreMatrix
{
    public int V { get; set; } = 1;
    public string ItemSetId { get; set; } = "";
    public List<string> Items { get; set; } = new();
    public Dictionary<string, List<decimal?>> Rows { get; set; } = new();
    /// <summary>组列补录的子题分（仅补录过的学生）。</summary>
    public Dictionary<string, Dictionary<string, List<decimal?>>>? SubRows { get; set; }
}

public class ItemStatRow
{
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "Item";
    public decimal FullScore { get; set; }
    public int N { get; set; }
    public double Mean { get; set; }
    /// <summary>得分率（0–100 的百分数）。</summary>
    public double P { get; set; }
    public double ZeroRate { get; set; }
    public double BlankRate { get; set; }
    public double AbsentRate { get; set; }
    /// <summary>区分度（前 27% − 后 27% 得分率，pp），仅年级。</summary>
    public double? D { get; set; }
    /// <summary>与总分 Pearson 相关，仅年级。</summary>
    public double? R { get; set; }
    /// <summary>临界段（及格线 ±4）得分率（pp 百分数）。</summary>
    public double? CohortP { get; set; }
    public int CohortN { get; set; }
    /// <summary>临界段对比（≥及格群体的 P 差，pp）。</summary>
    public double? CohortGap { get; set; }
    public int GroupSize { get; set; }
}

public class ItemStats
{
    public string ExamId { get; set; } = "";
    public string Subject { get; set; } = "";
    /// <summary>年级 / 班级</summary>
    public string Scope { get; set; } = "年级";
    public string ClassKey { get; set; } = "";
    public int N { get; set; }
    public double Mean { get; set; }
    public double PassRate { get; set; }
    public double FullScore { get; set; }
    public List<ItemStatRow> Items { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
}
