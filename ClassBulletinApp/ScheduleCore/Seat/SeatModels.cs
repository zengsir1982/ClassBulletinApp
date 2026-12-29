using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Seat;

/// <summary>座位表 / 考勤 / 点评模块的本机数据模型（v0.6 实现基线）。</summary>

/// <summary>记录人快照：写记录当时固化，后续换人不改写旧记录。</summary>
public class SeatRecorder
{
    public string Name { get; set; } = "";
    public string Subject { get; set; } = "";
    /// <summary>timetable | manual | duty | public</summary>
    public string Source { get; set; } = "timetable";
    public string Detail { get; set; } = "";
    public string TimetableTeacher { get; set; } = "";
    public string Display => string.IsNullOrWhiteSpace(Name) ? "未指定" : Name;
}

public class SeatStudent
{
    public string StudentId { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>active | left</summary>
    public string Status { get; set; } = "active";
    /// <summary>彻底移除后不再显示姓名，历史考勤 / 点评按 studentId 匿名保留统计。</summary>
    public bool Removed { get; set; }
    public List<string> AliasStableIds { get; set; } = new();
    public List<string> Aliases { get; set; } = new();
    public int SeatNo { get; set; }
    public string Origin { get; set; } = "rosterfile";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public bool IsActive => !Removed && string.Equals(Status, "active", StringComparison.OrdinalIgnoreCase);
}

public class SeatImportLog
{
    public DateTime At { get; set; } = DateTime.Now;
    public string Kind { get; set; } = "";
    public string FileName { get; set; } = "";
    public int Added { get; set; }
    public int Renamed { get; set; }
    public int Left { get; set; }
    public int Unchanged { get; set; }
    public int Conflicts { get; set; }
}

public class SeatRoster
{
    public int Schema { get; set; } = 1;
    public string ClassName { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public List<SeatStudent> Students { get; set; } = new();
    public List<SeatImportLog> Imports { get; set; } = new();
    public List<SeatStudent> ActiveStudents => Students.Where(s => s.IsActive).ToList();
    public SeatStudent? Find(string? studentId)
        => Students.FirstOrDefault(s => string.Equals(s.StudentId, studentId, StringComparison.Ordinal));
}

/// <summary>附加座区：讲台左右、主阵列靠墙、后排加座等主阵列之外的零星座位。</summary>
public class SeatExtraZone
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>podium-left | podium-right | main-left | main-right | back-row</summary>
    public string Anchor { get; set; } = "podium-left";
    public List<string> Slots { get; set; } = new();
}

public class SeatCell
{
    /// <summary>主阵列是整数序号字符串 "0".."47"；附加座是 "ex:&lt;zoneId&gt;:&lt;n&gt;"。</summary>
    public string Index { get; set; } = "";
    public int Row { get; set; } = -1;
    public int Col { get; set; } = -1;
    public string? Zone { get; set; }
    public string? StudentId { get; set; }
}

public class SeatPositionGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ColorKey { get; set; } = "pri";
    /// <summary>有序座槽列表（从上到下、从左到右）。</summary>
    public List<string> Slots { get; set; } = new();
}

public class SeatGrouping
{
    /// <summary>grid2x3 | grid2x4 | grid4x2 | custom</summary>
    public string Mode { get; set; } = "grid2x3";
    public bool CountEmptyAsSlot { get; set; } = true;
    public List<SeatPositionGroup> Groups { get; set; } = new();
}

public class SeatingLayout
{
    /// <summary>schema 4：总网格 Cols×Rows（含外侧连续加座带），主阵列 = 去掉外侧加座列/排后的连续矩形。</summary>
    public int Schema { get; set; } = 4;
    /// <summary>总列数（6~10，含左右加座列）。</summary>
    public int Cols { get; set; } = 8;
    /// <summary>总排数（6~8，含底部加座排）。</summary>
    public int Rows { get; set; } = 6;
    /// <summary>最左侧连续加座列数（0 起；加座列只允许从最外侧连续选）。</summary>
    public int ExtraLeftCols { get; set; }
    /// <summary>最右侧连续加座列数。</summary>
    public int ExtraRightCols { get; set; }
    /// <summary>底部连续加座排数。</summary>
    public int ExtraBottomRows { get; set; }
    /// <summary>加座带中已标注为加座的格（"r,c" 坐标，仅落在加座带内有效；未标注格留空不占座）。</summary>
    public List<string> ExtraSeats { get; set; } = new();
    /// <summary>自定义位置小组模板尺寸（custom 模式记忆）。</summary>
    public int GroupCols { get; set; } = 2;
    public int GroupRows { get; set; } = 3;
    /// <summary>仅保留讲台侧加座区（podium-left / podium-right）；左右靠墙/后排加座已迁移进总网格加座带。</summary>
    public List<SeatExtraZone> ExtraZones { get; set; } = new();
    public List<SeatCell> Cells { get; set; } = new();
    public List<string> FixedNotDrawn { get; set; } = new();
    public SeatGrouping Grouping { get; set; } = new();
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string? EditorName { get; set; }
}

public class MemberGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ColorKey { get; set; } = "pri";
    public List<string> StudentIds { get; set; } = new();
}

public class MemberGroupScheme
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedFrom { get; set; } = "";
    public List<MemberGroup> Groups { get; set; } = new();
}

public class MemberGroupsFile
{
    public int Schema { get; set; } = 1;
    public string ActiveSchemeId { get; set; } = "coop";
    public List<MemberGroupScheme> Schemes { get; set; } = new();
    public MemberGroupScheme? Active => Schemes.FirstOrDefault(s => s.Id == ActiveSchemeId);
}

public class AttendanceRevision
{
    public string From { get; set; } = "present";
    public string To { get; set; } = "present";
    public SeatRecorder Recorder { get; set; } = new();
    public DateTime At { get; set; } = DateTime.Now;
    public string Note { get; set; } = "";
}

public class AttendanceRecord
{
    /// <summary>present | late | leave | absent</summary>
    public string Status { get; set; } = "present";
    public SeatRecorder Recorder { get; set; } = new();
    public DateTime RecordedAt { get; set; } = DateTime.Now;
    public List<AttendanceRevision> Revisions { get; set; } = new();
}

public class AttendanceSession
{
    /// <summary>"yyyy-MM-dd|period" 或预留的非课表时段 "yyyy-MM-dd|morning"。</summary>
    public string SessionKey { get; set; } = "";
    public string Date { get; set; } = "";
    public int Period { get; set; }
    public string Subject { get; set; } = "";
    public string TimetableTeacher { get; set; } = "";
    public SeatRecorder RecorderDefault { get; set; } = new();
    public SeatRecorder? RecorderManual { get; set; }
    public Dictionary<string, AttendanceRecord> Records { get; set; } = new(StringComparer.Ordinal);
    public SeatRecorder CurrentRecorder => RecorderManual ?? RecorderDefault;
}

public class AttendanceFile
{
    public int Schema { get; set; } = 1;
    public List<AttendanceSession> Sessions { get; set; } = new();
    public AttendanceSession? Find(string sessionKey)
        => Sessions.FirstOrDefault(s => string.Equals(s.SessionKey, sessionKey, StringComparison.Ordinal));
}

public class ReviewEvent
{
    public string Id { get; set; } = "";
    public string SessionKey { get; set; } = "";
    public string StudentId { get; set; } = "";
    /// <summary>praise | reminder</summary>
    public string Kind { get; set; } = "praise";
    /// <summary>本次加 / 扣几分（1~10，旧记录按 1 分兼容）。</summary>
    public int Points { get; set; } = 1;
    public string Tag { get; set; } = "";
    public string Text { get; set; } = "";
    public SeatRecorder Recorder { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool Display { get; set; } = true;
    public bool Revoked { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
    public string? BatchId { get; set; }
    /// <summary>random | manual</summary>
    public string Source { get; set; } = "manual";
}

public class ReviewsFile
{
    public int Schema { get; set; } = 1;
    public List<ReviewEvent> Events { get; set; } = new();
    public List<ReviewEvent> Live => Events.Where(e => !e.Revoked).ToList();
}

public class DrawEntry
{
    public string StudentId { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;
    public SeatRecorder Recorder { get; set; } = new();
}

public class DrawBatch
{
    public string BatchId { get; set; } = "";
    public int Count { get; set; }
    public List<string> StudentIds { get; set; } = new();
    /// <summary>random | manual</summary>
    public string Source { get; set; } = "random";
    public DateTime At { get; set; } = DateTime.Now;
    public SeatRecorder Recorder { get; set; } = new();
}

public class DrawRound
{
    public string RoundId { get; set; } = "";
    public DateTime StartedAt { get; set; } = DateTime.Now;
    public string Scope { get; set; } = "全班（排除请假 / 缺勤）";
    public List<string> Pool { get; set; } = new();
    public List<DrawEntry> Drawn { get; set; } = new();
    public List<DrawBatch> Batches { get; set; } = new();
    public DateTime? EndedAt { get; set; }
}

public class DrawFile
{
    public int Schema { get; set; } = 1;
    public List<DrawRound> Rounds { get; set; } = new();
    public DrawRound? Current => Rounds.LastOrDefault(r => r.EndedAt == null);
}

/// <summary>
/// r348 评价方案：一套表扬 / 提醒标签及其权重（可保存多套切换）。
/// 权重语义：每条该标签点评的得分 = 标签权重 × 分值倍数（Points，默认 1，可在面板 −/＋ 调 1~10）。
/// 表扬标签权重为正（如 +2），提醒标签权重为负（如 -2）；未选标签或标签未设权重时回退方案默认分 PraiseWeight / RemindWeight。
/// </summary>
public class ReviewScheme
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "默认方案";
    /// <summary>未选标签（或标签未设权重）时每条表扬默认分，正数，默认 1。</summary>
    public int PraiseWeight { get; set; } = 1;
    /// <summary>未选标签（或标签未设权重）时每条提醒默认分，负数，默认 -1。</summary>
    public int RemindWeight { get; set; } = -1;
    public List<string> PraiseTags { get; set; } = new();
    public List<string> RemindTags { get; set; } = new();
    /// <summary>表扬标签 → 每条分值（正数，1~10）。缺省 = PraiseWeight。</summary>
    public Dictionary<string, int> PraiseTagWeights { get; set; } = new();
    /// <summary>提醒标签 → 每条分值（负数，-1~-10）。缺省 = RemindWeight。</summary>
    public Dictionary<string, int> RemindTagWeights { get; set; } = new();
}

public class SeatSettings
{
    public int Schema { get; set; } = 1;
    public int LastRandomCount { get; set; } = 1;
    public bool RandomNoRepeat { get; set; } = true;
    public int PraiseWeight { get; set; } = 1;
    public int RemindWeight { get; set; } = -1;
    public List<string> QuickPraiseTags { get; set; } = new()
    { "主动发言", "思路清晰", "专注认真", "进步明显", "作业优秀", "乐于助人" };
    public List<string> QuickRemindTags { get; set; } = new()
    { "走神", "说话", "未带材料", "未交作业" };
    /// <summary>r348：评价方案列表（标签 + 标签权重 + 默认分）；至少 1 套，由 EnsureActiveReviewScheme 兜底。</summary>
    public List<ReviewScheme> ReviewSchemes { get; set; } = new();
    /// <summary>r348：当前生效的方案 Id；切换后计分与点评标签立即按该方案执行。</summary>
    public string ActiveReviewSchemeId { get; set; } = "";
    /// <summary>praise（只展示表扬）| all</summary>
    public string DisplayMode { get; set; } = "praise";
    public int CarouselSeconds { get; set; } = 8;
    public bool ShowGroupLeaderboard { get; set; }
    public string DutyCadreKeywords { get; set; } = "班长|班干部|值日班长";
    public bool NonClassPeriodsEnabled { get; set; }
    /// <summary>云端 OCR 应急预填默认关闭；密钥不写入本机设置。</summary>
    public bool SeatOcrEnabled { get; set; }
    public string SeatOcrProvider { get; set; } = "tencent";

    // r342：随机抽人方式（all 全班 / group 按小组每组 1 人 / tier 按层次选定组内编号）+ 加权系数
    public string DrawMode { get; set; } = "all";
    /// <summary>按小组模式下参与的小组 Id（空 = 当前分组方案全部小组）。</summary>
    public List<string> DrawGroups { get; set; } = new();
    /// <summary>按层次模式选定的组内编号（1 起；空 = 全部编号）。</summary>
    public List<int> DrawTiers { get; set; } = new();
    /// <summary>组内编号倍率：键 "1".."6" → 倍率（1 = 不变，小于 1 少抽，大于 1 多抽）。</summary>
    public Dictionary<string, double> DrawTierWeights { get; set; } = new();
    /// <summary>个人倍率：学号 StableId → 倍率。</summary>
    public Dictionary<string, double> DrawStudentWeights { get; set; } = new();
    /// <summary>少抽优先纠偏：本轮已抽过者权重按 1/(1+已抽次数) 递减。</summary>
    public bool DrawRebalance { get; set; } = true;

    // r344：展示模式悬浮窗（个人榜 / 小组得分）—— 置顶默认开并记住；位置 0 = 未记录（默认贴右上）
    public bool DisplayPinned { get; set; } = true;
    public double DisplayFloatLeft { get; set; }
    public double DisplayFloatTop { get; set; }
    /// <summary>r345：悬浮窗手动调的宽 / 高（0 = 默认宽 252 / 高度随内容自适应）。</summary>
    public double DisplayFloatWidth { get; set; }
    public double DisplayFloatHeight { get; set; }
}

/// <summary>教师机导出的纯身份名单文件（cbbroster/1），绝不含成绩。</summary>
public class RosterExchangeFile
{
    public string Schema { get; set; } = "cbbroster/1";
    public DateTime ExportedAt { get; set; } = DateTime.Now;
    public string Source { get; set; } = "grades";
    public string ClassName { get; set; } = "";
    public List<RosterExchangeStudent> Students { get; set; } = new();
}

public class RosterExchangeStudent
{
    public string StableId { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>教师机 → 教室机的完整座位包（.cbseat），含可选分组方案、不含成绩与历史。</summary>
public class SeatPackage
{
    public string Schema { get; set; } = "cbseat/1";
    public string Kind { get; set; } = "seatplan";
    public DateTime ExportedAt { get; set; } = DateTime.Now;
    public string ExportedBy { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public SeatRoster Roster { get; set; } = new();
    public SeatingLayout Seating { get; set; } = new();
    public MemberGroupsFile MemberGroups { get; set; } = new();
}

public class SeatDiffItem
{
    public string Kind { get; set; } = "";
    public string StudentId { get; set; } = "";
    public string Text { get; set; } = "";
    public string Detail { get; set; } = "";
}

public class SeatDiff
{
    public int Added { get; set; }
    public int Renamed { get; set; }
    public int Left { get; set; }
    public int Unchanged { get; set; }
    public int SeatChanged { get; set; }
    public int GroupChanged { get; set; }
    public List<SeatDiffItem> Items { get; set; } = new();
    public string Summary => $"新增 {Added} / 改名 {Renamed} / 转出 {Left} / 未变化 {Unchanged} / 座位变化 {SeatChanged} / 分组变化 {GroupChanged}";
}

public class SeatGroupScore
{
    public string GroupId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Score { get; set; }
    public int Praise { get; set; }
    public int Remind { get; set; }
    public List<string> StudentIds { get; set; } = new();
}

/// <summary>r337 个人得分榜一行：口径与小组得分完全一致（同分并列名次，含未分组学生）。</summary>
public class SeatStudentScore
{
    public string StudentId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>分组方案当前方案里的组名；未分组 = "未分组"。</summary>
    public string GroupName { get; set; } = "未分组";
    public int Score { get; set; }
    public int Praise { get; set; }
    public int Remind { get; set; }
    /// <summary>并列名次（1,2,2,4；按 Score 相等并列）。</summary>
    public int Rank { get; set; }
}
