using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ScheduleCore.Roster;

namespace ScheduleCore.Seat;

/// <summary>座位表源（表格单元格 / OCR 文本）里识别到的一处姓名命中，尚未决定对应哪位学生。</summary>
public sealed class SeatChartNameHit
{
    public string RawText { get; set; } = "";
    /// <summary>表格：源单元格行/列；图片：OCR 聚类后的行/列序号。</summary>
    public int R { get; set; }
    public int C { get; set; }
    public bool IsZone { get; set; }
    /// <summary>podium-left / podium-right</summary>
    public string Zone { get; set; } = "";
    public int Slot { get; set; }
}

/// <summary>
/// 名单校对项：一处识别到的姓名如何处理。
/// Action：new = 新建 / 沿用主花名册身份；use = 采用座位表现有学生；ignore = 不导入。
/// </summary>
public sealed class SeatChartNameDecision
{
    public string RawText { get; set; } = "";
    public int R { get; set; }
    public int C { get; set; }
    public bool IsZone { get; set; }
    public string Zone { get; set; } = "";
    public int Slot { get; set; }

    public string Action { get; set; } = "new";

    // —— 采用现有（座位表现有学生）——
    public string UseId { get; set; } = "";
    public string UseName { get; set; } = "";
    public string UseNo { get; set; } = "";
    /// <summary>high = 完全一致；mid = 姓名相近（编辑距离 ≤1 / 包含）。</summary>
    public string UseLevel { get; set; } = "";

    // —— 新建 / 沿用主花名册 ——
    public string Name { get; set; } = "";
    public string StudentNo { get; set; } = "";
    /// <summary>主花名册同一班级已存在此人时，沿用其 StudentId（改名或改学号后由校对窗清空）。</summary>
    public string FromMainId { get; set; } = "";
    public string MainName { get; set; } = "";
    public string Note { get; set; } = "";

    // —— Finalize 之后填充 ——
    public string StudentId { get; set; } = "";
    /// <summary>预览配色：high → 绿色；mid → 黄色提醒。</summary>
    public string FinalLevel { get; set; } = "high";

    public bool IsNew => string.Equals(Action, "new", StringComparison.OrdinalIgnoreCase);
    public bool IsUse => string.Equals(Action, "use", StringComparison.OrdinalIgnoreCase);
    public bool IsIgnore => string.Equals(Action, "ignore", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 按表格 / 图片位置排座时的「名单引导」引擎：
/// 没有名单 → 按座位表里的姓名自动新建名单；已有名单 → 与座位表 + 主花名册比对后给出校对建议。
/// 只做纯逻辑，不写盘；写入与备份由座位表 / 主花名册调用方负责。
/// </summary>
public static class SeatChartRosterBootstrap
{
    static readonly string[] BlockWords =
    {
        "讲台", "姓名", "学号", "编号", "班级", "年级", "老师", "教师", "值日", "卫生", "纪律",
        "出勤", "应到", "实到", "星期", "备注", "说明", "合计", "总计", "小组", "组长",
        "过道", "走廊", "前门", "后门", "黑板", "屏幕", "多媒体", "课程", "课表", "时间",
        "上午", "下午", "中午", "空位", "空座", "第一", "第二", "第三", "第四", "第五",
        "第六", "第七", "第八", "第九", "第十", "名单", "座位", "邀请", "欢迎", "请假",
        "附注", "图例", "口径", "未排座", "已排座", "导出", "总网格", "主阵列", "加座带", "讲台侧"
    };

    // 座位表单元格里姓名前后常见的装饰：组长标记（※ / * / ★）、项目符号、括号编号与尾部标点 / 编号
    const string LeadMarks = "※*★☆√✓✔#●○■□▲△◆◇·•-—_ ";
    const string TailMarks = "，,。.、;；:：!！?？~～-—_*※★☆·•/\\| ";

    /// <summary>
    /// 从座位表单元格文字中提取学生姓名：兼容
    /// 「姓名+组内编号 / 学号」（如 侯景腾1、※侯景腾1、林昊6,）、「姓名↵N组 · N号」（本机导出的多行单元格）、
    /// 以及两侧带装饰符号 / 括号编号的写法；取不出像姓名的文字时返回空串（表头 / 标签 / 说明会被过滤）。
    /// </summary>
    public static string ExtractName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00A0', ' ');
        foreach (var line in text.Split('\n'))
        {
            string one = CleanNameLine(line);
            if (one.Length > 0) return one;
        }
        return "";
    }

    static string CleanNameLine(string? line)
    {
        string s = (line ?? "").Trim();
        s = s.Trim(LeadMarks.ToCharArray()).Trim();
        if (s.Length == 0) return "";
        // 去掉行首序号（"1. 张三" / "1、张三"）
        s = Regex.Replace(s, @"^\d+\s*[\.、\)）]\s*", "").Trim();
        for (int guard = 0; guard < 6 && s.Length > 0; guard++)
        {
            string prev = s;
            s = s.TrimEnd().TrimEnd(TailMarks.ToCharArray()).Trim();
            if (s.Length == 0) return "";
            // 尾部括号编号：张三(1) / 张三（1号）
            var m = Regex.Match(s, @"[\(（]\s*\d+\s*号?\s*[\)）]$");
            if (m.Success) { s = s.Substring(0, s.Length - m.Length); continue; }
            // 尾部「第N号 / N号 / N名 / N位 / N组」
            m = Regex.Match(s, @"(?:第\s*)?\d+\s*[组号名位]$");
            if (m.Success) { s = s.Substring(0, s.Length - m.Length); continue; }
            // 尾部纯数字（姓名+编号）
            m = Regex.Match(s, @"\d+$");
            if (m.Success) { s = s.Substring(0, s.Length - m.Length); continue; }
            if (s == prev) break;
        }
        s = s.Trim();
        if (s.Length < 2) return "";
        if (s.Any(char.IsWhiteSpace)) return "";        // 「张小明 李四」这种一格多人不算单个姓名
        foreach (char ch in s)
            if (!(char.IsLetter(ch) || char.IsSurrogate(ch) || ch == '·' || ch == '•')) return "";
        string compact = SeatImporter.NormalizeName(s);
        if (compact.Length < 2 || compact.Length > 8) return "";
        if (compact.Length > 4 && !s.Contains('·') && !s.Contains('•')) return "";   // 长句多为标题 / 说明
        foreach (var w in BlockWords)
            if (compact.Contains(w, StringComparison.Ordinal)) return "";
        return s;
    }

    /// <summary>判断一段文字是否像学生姓名（过滤表头 / 标签 / 数字 / 标点 / 长句；兼容姓名后带编号与装饰标记）。</summary>
    public static bool IsNameCandidate(string? raw) => ExtractName(raw).Length > 0;

    static string NormKey(string? s) => ClassRosterService.NormalizeName(s);

    /// <summary>
    /// 对识别到的姓名逐条给出处理建议（不改动入参）：
    /// 1) 座位表现有学生姓名完全一致 → 采用现有；
    /// 2) 主花名册同班有同名学生 → 新建（沿用主花名册身份 StudentId / 学号）；
    /// 3) 座位表姓名相近（编辑距离 ≤1 / 包含）→ 默认采用现有并标「疑似」；
    /// 4) 其余 → 新建（弱身份 nm:姓名）；
    /// 5) 同一姓名重复出现 → 后续默认忽略。
    /// </summary>
    public static List<SeatChartNameDecision> BuildDecisions(IReadOnlyList<SeatChartNameHit> hits,
        SeatRoster? seatRoster, ClassRosterBook? mainBook, string? classKey)
    {
        var list = new List<SeatChartNameDecision>();
        var roster = seatRoster ?? new SeatRoster();
        var active = roster.ActiveStudents;
        string cls = ClassRosterService.NormClass(string.IsNullOrWhiteSpace(classKey)
            ? (string.IsNullOrWhiteSpace(roster.ClassKey) ? roster.ClassName : roster.ClassKey)
            : classKey);
        var seenRaw = new Dictionary<string, SeatChartNameDecision>(StringComparer.Ordinal);

        foreach (var h in hits ?? Array.Empty<SeatChartNameHit>())
        {
            string raw = ExtractName(h.RawText);
            if (raw.Length == 0) continue;
            string key = NormKey(raw);
            if (key.Length == 0) continue;

            var d = new SeatChartNameDecision
            {
                RawText = raw, R = h.R, C = h.C, IsZone = h.IsZone, Zone = h.Zone, Slot = h.Slot,
                Name = raw
            };

            if (seenRaw.TryGetValue(key, out var first))
            {
                d.Action = "ignore";
                d.Note = $"与前面「{first.RawText}」同名重复出现，默认不重复导入";
                list.Add(d);
                continue;
            }

            // 1) 座位表现有学生：完全一致优先；其次保留「疑似」建议（mid）
            var m = SeatImporter.MatchStudent(raw, active);
            if (m.Student != null && m.Level == "high")
            {
                d.Action = "use";
                d.UseId = m.Student.StudentId; d.UseName = m.Student.Name; d.UseNo = m.Student.StudentNo ?? "";
                d.UseLevel = "high";
                d.Name = m.Student.Name; d.StudentNo = m.Student.StudentNo ?? "";
                d.Note = "采用座位表现有学生（姓名一致）";
                seenRaw[key] = d;
                list.Add(d);
                continue;
            }
            if (m.Student != null && m.Level == "mid")
            {
                d.Action = "use";
                d.UseId = m.Student.StudentId; d.UseName = m.Student.Name; d.UseNo = m.Student.StudentNo ?? "";
                d.UseLevel = "mid";
                d.Name = raw; d.StudentNo = "";
                d.Note = $"疑似座位表现有「{m.Student.Name}」（姓名相近），默认采用；如不是同一人请改为新建";
                seenRaw[key] = d;
                list.Add(d);
                continue;
            }

            // 2) 主花名册同班同名（在册 / 待校对）
            var mainHits = (mainBook?.Students ?? new List<ClassRosterStudent>())
                .Where(s => s.IsActive && NormKey(s.Name) == key).ToList();
            var sameClass = mainHits.Where(s => cls.Length > 0 && ClassRosterService.NormClass(s.ClassKey) == cls).ToList();
            if (sameClass.Count == 1)
            {
                var ms = sameClass[0];
                d.Action = "new";
                d.FromMainId = ms.StudentId; d.MainName = ms.Name;
                d.Name = ms.Name; d.StudentNo = ms.StudentNo ?? "";
                d.Note = "主花名册已有此人，沿用其身份（不再重复建档）";
                seenRaw[key] = d;
                list.Add(d);
                continue;
            }
            if (sameClass.Count > 1)
            {
                d.Action = "ignore";
                d.Note = $"主花名册「{cls}」里有 {sameClass.Count} 条同名记录，请先到花名册核对姓名后再导入";
                seenRaw[key] = d;
                list.Add(d);
                continue;
            }
            if (mainHits.Count > 0)
            {
                // 同名但在其他班级：不自动跨班沿用，按新学生处理并提示
                d.Action = "new";
                d.Note = $"主花名册其他班级有同名「{raw}」，默认按新学生处理";
                d.Name = raw;
                seenRaw[key] = d;
                list.Add(d);
                continue;
            }

            // 3) 其余：按座位表姓名新建（低相似只提示，不默认合并）
            d.Action = "new";
            d.Name = raw;
            d.Note = m.Student != null && m.Level == "low" ? $"与座位表「{m.Student.Name}」相近但不确定，默认按新学生" : "新建学生";
            seenRaw[key] = d;
            list.Add(d);
        }
        return list;
    }

    /// <summary>
    /// 校对确认后定稿：清理忽略项、按修订后的姓名 / 学号给新建学生分配唯一 StudentId，
    /// 同名重复自动并为同一人（不重复建两个同名学生），返回需要追加进座位表名单的新学生列表。
    /// </summary>
    public static List<SeatStudent> FinalizeDecisions(IList<SeatChartNameDecision> decisions,
        SeatRoster seatRoster, string origin, out List<string> warnings)
    {
        warnings = new List<string>();
        var result = new List<SeatStudent>();
        var roster = seatRoster ?? new SeatRoster();
        var usedIds = new HashSet<string>(roster.Students.Select(s => s.StudentId), StringComparer.Ordinal);
        var newByKey = new Dictionary<string, SeatChartNameDecision>(StringComparer.Ordinal);
        DateTime now = DateTime.Now;

        foreach (var d in decisions ?? Array.Empty<SeatChartNameDecision>())
        {
            d.StudentId = "";
            d.FinalLevel = "high";
            if (d.IsIgnore) { d.Note = "不导入"; continue; }

            if (d.IsUse)
            {
                if (string.IsNullOrWhiteSpace(d.UseId))
                {
                    d.Action = "ignore"; d.Note = "没有可采用的现有学生，已忽略";
                    continue;
                }
                d.StudentId = d.UseId;
                d.Name = d.UseName;
                d.StudentNo = d.UseNo ?? "";
                d.FinalLevel = d.UseLevel == "high" ? "high" : "mid";
                if (string.IsNullOrWhiteSpace(d.Note)) d.Note = d.FinalLevel == "high" ? "采用座位表现有学生" : $"疑似「{d.UseName}」";
                continue;
            }

            // new（姓名同样做一次清洗：去掉 ※ 等装饰与尾部编号，避免把「侯景腾1」这类文本建成学生）
            string name = ExtractName(d.Name);
            if (name.Length == 0) name = ExtractName(d.RawText);
            string key = NormKey(name);
            if (name.Length == 0 || key.Length == 0)
            {
                d.Action = "ignore"; d.Note = "姓名为空或不像姓名，已忽略";
                warnings.Add($"第 {d.R + 1} 行「{d.RawText}」姓名无效，已忽略");
                continue;
            }
            d.Name = name;

            if (newByKey.TryGetValue(key, out var first))
            {
                // 本次新建里同名：按同一人处理
                d.Action = "use";
                d.UseId = first.StudentId; d.UseName = first.Name; d.UseNo = first.StudentNo;
                d.StudentId = first.StudentId; d.StudentNo = first.StudentNo; d.FinalLevel = "high";
                d.Note = $"与前面的「{first.Name}」同名，按同一人处理";
                continue;
            }

            string no = (d.StudentNo ?? "").Trim();
            bool keepMain = d.FromMainId.Length > 0
                            && (string.IsNullOrEmpty(d.MainName) || NormKey(d.MainName) == key);
            string desired = keepMain ? d.FromMainId : "nm:" + key;
            string id = desired;
            while (usedIds.Contains(id))
            {
                // 已有同 id：若姓名也一致 → 直接用现有学生；否则加后缀避免身份冲突
                var ex = roster.Students.FirstOrDefault(s => string.Equals(s.StudentId, id, StringComparison.Ordinal));
                if (ex != null && NormKey(ex.Name) == key && !newByKey.ContainsKey(key))
                {
                    d.Action = "use";
                    d.UseId = ex.StudentId; d.UseName = ex.Name; d.UseNo = ex.StudentNo ?? "";
                    d.StudentId = ex.StudentId; d.StudentNo = ex.StudentNo ?? "";
                    d.FinalLevel = "high";
                    d.Note = "座位表已有同名同身份学生，直接采用";
                    break;
                }
                int n = 2;
                string baseId = desired;
                do { id = baseId + "#" + n++; } while (usedIds.Contains(id));
            }
            if (d.IsUse) { newByKey[key] = d; continue; }

            usedIds.Add(id);
            d.StudentId = id;
            d.StudentNo = no;
            d.FinalLevel = "high";
            d.Note = keepMain ? "沿用主花名册身份" : "新建学生";
            var st = new SeatStudent
            {
                StudentId = id, Name = name, StudentNo = no, Status = "active",
                Origin = string.IsNullOrWhiteSpace(origin) ? "chart" : origin,
                CreatedAt = now, UpdatedAt = now
            };
            result.Add(st);
            newByKey[key] = d;
        }
        return result;
    }
}
