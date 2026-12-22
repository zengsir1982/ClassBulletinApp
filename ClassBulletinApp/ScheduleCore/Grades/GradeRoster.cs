using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ScheduleCore.Grades;

/// <summary>花名册重建结果（给界面/测试看汇总用）。</summary>
public class RosterBuildResult
{
    public int Created { get; set; }
    public int Updated { get; set; }
    public int LinkedStudents { get; set; }
    public int UnknownEnroll { get; set; }
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// 任教班级花名册（v1.0）：一个真实学生跨考次 / 跨年级只有一条稳定记录。
/// <para>StableId = 入学届 + 姓名 + 考号（<see cref="GradeConst.StableId"/>）。入学届从「年级 + 考试日期」推算：
/// 七年级 2025 秋入学 = 2025；2026 春仍在七年级也是 2025；升八年级后仍是 2025 → 成长轨迹不断线。</para>
/// <para>纯内存操作，不写盘；调用方负责 <see cref="GradeStore.Save"/>。</para>
/// </summary>
public static class GradeRoster
{
    /// <summary>
    /// 由一场考试 + 班级推算入学届（年）。无法从本场日期/标题/title 推到时，
    /// 退而用同年级其它考次的日期；都推不到返回空（此时 StableId 用「?」占位的入学届，仍可按姓名+考号关联）。
    /// </summary>
    public static string InferEnrollYear(GradeBook book, GradeExam exam, string classKey)
    {
        string grade = GradeConst.GradeOfClass(classKey);
        int gi = GradeConst.GradeIndex(grade);
        if (gi < 0) return "";

        // 依次试：本场日期 → 本场标题年月 → 本场标题年份(按秋) → 同年级其它考次日期
        var candidates = new List<GradeExam>();
        if (exam != null) candidates.Add(exam);
        if (book != null && exam != null)
            candidates.AddRange(book.Exams.Where(e => e.Id != exam.Id && !string.IsNullOrWhiteSpace(e.Date)
                && book.Sheets.Any(s => s.ExamId == e.Id && GradeConst.GradeOfClass(s.ClassKey) == grade)));

        foreach (var e in candidates)
        {
            int y = 0, mo = 0;
            var m = Regex.Match(e.Date ?? "", @"(\d{4})\s*[-/年.]\s*(\d{1,2})");
            if (m.Success)
            { y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); }
            else
            {
                m = Regex.Match(e.Title ?? "", @"(\d{4})\s*年\s*(\d{1,2})\s*月");
                if (m.Success)
                { y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); }
                else
                {
                    m = Regex.Match(e.Title ?? "", @"(\d{4})");
                    if (m.Success) { y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); mo = 9; }
                }
            }
            if (y <= 0) continue;
            // 中国学年：9–12 月 = 当年秋季（第一学期）；1 月 = 上一年秋季；2–8 月 = 上一年春季/暑假
            int academic = mo >= 9 ? y : y - 1;
            int enroll = academic - gi;
            if (enroll > 1990 && enroll < 2100) return enroll.ToString(CultureInfo.InvariantCulture);
        }
        return "";
    }

    /// <summary>
    /// 花名册索引（v1.2e 性能）：把原先「每行学生都线性扫一遍花名册」的 O(学生数 × 花名册数)
    /// 降到 O(1) 查找（实测 34,950 行 / 1,628 名册：17.8s → 几十毫秒）。
    /// 键与 <see cref="ResolveStableId"/> 的匹配条件一一对应，首个命中者优先（TryAdd，与 FirstOrDefault 同义）。
    /// </summary>
    sealed class RosterIndex
    {
        public readonly Dictionary<string, RosterStudent> ByStable = new(StringComparer.Ordinal);
        public readonly Dictionary<string, RosterStudent> ByNameNo = new(StringComparer.Ordinal);
        public readonly Dictionary<string, RosterStudent> ByPromote = new(StringComparer.Ordinal);
        public readonly Dictionary<string, RosterStudent> ByNameClass = new(StringComparer.Ordinal);
        public readonly Dictionary<string, RosterStudent> ByNameClassNo = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> EnrollCache = new(StringComparer.Ordinal);

        public RosterIndex(IEnumerable<RosterStudent> roster)
        {
            if (roster == null) return;
            foreach (var r in roster) Add(r);
        }

        public void Add(RosterStudent r)
        {
            if (r == null) return;
            if (!string.IsNullOrEmpty(r.StableId)) ByStable.TryAdd(r.StableId, r);
            AddKeys(r);
        }

        /// <summary>只补「姓名 / 班级 / 考号 / 升学键」索引（入学届补填后重新登记升学键用）。</summary>
        public void AddKeys(RosterStudent r)
        {
            if (r == null) return;
            string nm = r.Name ?? "";
            if (nm.Length == 0) return;
            if (!string.IsNullOrEmpty(r.ExamNo)) ByNameNo.TryAdd(nm + "\u0001" + r.ExamNo, r);
            if (r.Placements != null)
                foreach (var p in r.Placements)
                    if (!string.IsNullOrEmpty(p.ExamNo)) ByNameNo.TryAdd(nm + "\u0001" + p.ExamNo, r);
            string rcls = r.ClassKey ?? "";
            if (rcls.Length > 0)
            {
                ByNameClass.TryAdd(nm + "\u0001" + rcls, r);
                if (!string.IsNullOrEmpty(r.ExamNo)) ByNameClassNo.TryAdd(nm + "\u0001" + rcls + "\u0001" + r.ExamNo, r);
            }
            string pk = GradeConst.PromoteKey(r.EnrollYear, nm, r.ClassKey ?? "");
            if (pk.Length > 0) ByPromote.TryAdd(pk, r);
            if (r.Placements != null)
                foreach (var p in r.Placements)
                {
                    string pk2 = GradeConst.PromoteKey(r.EnrollYear, nm, p.ClassKey ?? "");
                    if (pk2.Length > 0) ByPromote.TryAdd(pk2, r);
                }
        }
    }

    /// <summary>按（考次, 年级）缓存入学届推算：只依赖年级与考次日期，同一场几百行不用重复推。</summary>
    static string EnrollOf(GradeBook book, GradeExam exam, string classKey, RosterIndex idx)
    {
        string grade = GradeConst.GradeOfClass(classKey);
        string key = (exam?.Id ?? "") + "|" + grade;
        if (idx.EnrollCache.TryGetValue(key, out var cached)) return cached;
        string v = InferEnrollYear(book, exam, classKey);
        idx.EnrollCache[key] = v;
        return v;
    }

    static string ResolveStableIdCore(GradeBook book, GradeStudent stu, GradeExam exam, string classKey,
        RosterIndex idx, out bool createdNew)
    {
        createdNew = false;
        if (book == null || stu == null) return "";
        string name = (stu.Name ?? "").Trim();
        string no = (stu.ExamNo ?? "").Trim();
        if (name.Length == 0 && no.Length == 0) return "";

        if (!string.IsNullOrWhiteSpace(stu.StableId)
            && idx.ByStable.ContainsKey(stu.StableId))
            return stu.StableId;

        string enroll = EnrollOf(book, exam, classKey, idx);
        string sid = GradeConst.StableId(name, no, enroll);
        idx.ByStable.TryGetValue(sid, out var roster);
        // 同年级：考号可靠（本场或历次考号）→ 先按考号关联
        if (roster == null && no.Length > 0)
            idx.ByNameNo.TryGetValue(name + "\u0001" + no, out roster);
        // 跨年级升学：考号会重新编号（七年级班级+序号 → 八年级年级流水号），考号不可靠；
        // 改用「入学届 + 班号 + 姓名」关联（班号升学前后不变、同班同名实测为 0）。
        if (roster == null)
        {
            string pk = GradeConst.PromoteKey(enroll, name, classKey);
            if (pk.Length > 0)
                idx.ByPromote.TryGetValue(pk, out roster);
        }
        if (roster == null)
        {
            string key = name + "\u0001" + classKey;
            if (no.Length == 0) idx.ByNameClass.TryGetValue(key, out roster);
            else idx.ByNameClassNo.TryGetValue(key + "\u0001" + no, out roster);
        }

        if (roster != null)
        {
            if (roster.EnrollYear.Length == 0 && enroll.Length > 0)
            {
                roster.EnrollYear = enroll;
                idx.AddKeys(roster);
            }
            return roster.StableId;
        }

        // 没有匹配 → 新建一条花名册记录
        roster = new RosterStudent
        {
            StableId = sid, Name = name, ExamNo = no, EnrollYear = enroll,
            Grade = GradeConst.GradeOfClass(classKey), ClassKey = GradeConst.NormClass(classKey),
            Active = true,
            CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
        };
        if (no.Length > 0 || name.Length > 0)
            roster.Placements.Add(new RosterPlacement
            {
                ClassKey = roster.ClassKey, Grade = roster.Grade, ExamNo = no,
                FromExamId = exam?.Id ?? "", FromExamTitle = exam?.Title ?? ""
            });
        book.Roster.Add(roster);
        idx.Add(roster);
        createdNew = true;
        return roster.StableId;
    }

    /// <summary>
    /// 给「某场考试里的某个学生」解析稳定身份：先看该生是否已绑定；否则按
    /// StableId → 姓名+历次考号 → 同名同班 的顺序找花名册，找到就复用（保持升学前后同一人）。
    /// 不修改成绩册；返回空表示无法关联（姓名考号都空）。
    /// </summary>
    public static string ResolveStableId(GradeBook book, GradeStudent stu, GradeExam exam, string classKey,
        out bool createdNew)
    {
        createdNew = false;
        if (book == null || stu == null) return "";
        GradeStore.Normalize(book);
        var idx = new RosterIndex(book.Roster);
        return ResolveStableIdCore(book, stu, exam, classKey, idx, out createdNew);
    }

    /// <summary>
    /// 从全部考次重建花名册：给每个 GradeStudent 绑定 StableId；同一 StableId 的学生跨考次 / 跨年级
    /// 汇成一条花名册记录，并记录班级迁移。幂等，可反复执行。
    /// </summary>
    public static RosterBuildResult Rebuild(GradeBook book)
    {
        var res = new RosterBuildResult();
        if (book == null) return res;
        GradeStore.Normalize(book);
        var stuById = new Dictionary<string, GradeStudent>(StringComparer.Ordinal);
        foreach (var s in book.Students) stuById.TryAdd(s.Id, s);
        var idx = new RosterIndex(book.Roster);
        var classInfo = new Dictionary<string, (string Grade, string Cls)>(StringComparer.Ordinal);

        var exams = book.Exams.OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
            .ThenBy(e => e.CreatedAt, StringComparer.Ordinal).ThenBy(e => e.Title, StringComparer.Ordinal).ToList();
        // v1.4 性能：按考次分桶，避免「每个考次 × 全部成绩表」的重复扫描
        var sheetsByExam = book.Sheets.Where(s => s.Kind == GradeConst.KindSubject)
            .GroupBy(s => s.ExamId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var exam in exams)
        {
            foreach (var sh in sheetsByExam.TryGetValue(exam.Id, out var examSheets) ? examSheets : Enumerable.Empty<ExamSheet>())
            {
                if (!classInfo.TryGetValue(sh.ClassKey, out var ci))
                {
                    ci = (GradeConst.GradeOfClass(sh.ClassKey), GradeConst.NormClass(sh.ClassKey));
                    classInfo[sh.ClassKey] = ci;
                }
                foreach (var row in sh.Rows)
                {
                    if (!stuById.TryGetValue(row.StudentId, out var stu)) continue;
                    string before = stu.StableId;
                    bool isNew;
                    string sid = ResolveStableIdCore(book, stu, exam, sh.ClassKey, idx, out isNew);
                    if (sid.Length == 0) continue;
                    if (isNew) res.Created++;
                    string enroll = EnrollOf(book, exam, sh.ClassKey, idx);
                    if (enroll.Length == 0) res.UnknownEnroll++;

                    if (!idx.ByStable.TryGetValue(sid, out var r)) continue;
                    string grade = ci.Grade;
                    string cls = ci.Cls;
                    string no = (stu.ExamNo ?? "").Trim();
                    // 班级迁移：同考次同年级不同班（转班）或升学（年级变大）都记一笔
                    if (r.Placements.All(p => p.ClassKey != cls || p.Grade != grade))
                    {
                        r.Placements.Add(new RosterPlacement
                        {
                            ClassKey = cls, Grade = grade, ExamNo = no,
                            FromExamId = exam.Id, FromExamTitle = exam.Title
                        });
                        r.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                        res.Updated++;
                    }
                    // 当前班级 / 年级取最近一次考次（exams 已按日期升序）
                    if (grade.Length > 0 && GradeConst.GradeIndex(grade) >= GradeConst.GradeIndex(r.Grade))
                    {
                        r.Grade = grade; r.ClassKey = cls; r.ExamNo = no;
                    }
                    r.Active = true;
                    if (before != sid) res.LinkedStudents++;
                    stu.StableId = sid;
                }
            }
        }
        // v1.1：合并历史遗留的跨年级重复记录（八年级考号改流水号后，早期按考号建册会拆成两条）
        int merged = MergeByPromoteKey(book);
        if (merged > 0)
            res.Updated += merged;
        if (res.UnknownEnroll > 0)
            res.Warnings.Add($"有 {res.UnknownEnroll} 条学生记录推不到入学届（考试日期缺失），已按「?届 + 姓名 + 考号」关联；可在花名册里补入学届。");
        return res;
    }

    /// <summary>
    /// 合并跨年级重复记录（v1.1）：学校八年级考号改成了年级流水号，与七年级「班级+序号」不同，
    /// 早期按考号建册会把同一学生拆成七年级 / 八年级两条。按「入学届 + 班号 + 姓名」把它们并成一条，
    /// 保留年级最低（最早）那条为主记录，汇总 Placements，并把所有学生 / 备注的 StableId 重指向主记录。
    /// 幂等，返回合并掉的条数。
    /// </summary>
    public static int MergeByPromoteKey(GradeBook book)
    {
        if (book?.Roster == null) return 0;
        var groups = book.Roster.Where(r => r.Name.Length > 0 && r.EnrollYear.Length > 0)
            .GroupBy(r => GradeConst.PromoteKey(r.EnrollYear, r.Name, r.ClassKey), StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.Count() > 1).ToList();
        int removed = 0;
        var remap = new Dictionary<string, string>(StringComparer.Ordinal); // 旧 StableId → 主 StableId
        foreach (var g in groups)
        {
            // 主记录：年级最低（七年级优先）→ 建册时间最早；用同键下所有 Placement 的班号已保证同键
            var main = g.OrderBy(r => GradeConst.GradeIndex(r.Grade)).ThenBy(r => r.CreatedAt, StringComparer.Ordinal)
                .ThenBy(r => r.StableId, StringComparer.Ordinal).First();
            foreach (var other in g.Where(x => !ReferenceEquals(x, main)))
            {
                // 汇总班级归属（按 班号+年级 去重）
                foreach (var p in other.Placements)
                    if (main.Placements.All(q => q.ClassKey != p.ClassKey || q.Grade != p.Grade))
                        main.Placements.Add(new RosterPlacement
                        {
                            ClassKey = p.ClassKey, Grade = p.Grade, ExamNo = p.ExamNo,
                            FromExamId = p.FromExamId, FromExamTitle = p.FromExamTitle, ToExamTitle = p.ToExamTitle
                        });
                // 当前班级 / 年级取最高年级那条（最新的在读状态）
                if (GradeConst.GradeIndex(other.Grade) > GradeConst.GradeIndex(main.Grade))
                { main.Grade = other.Grade; main.ClassKey = other.ClassKey; main.ExamNo = other.ExamNo; }
                remap[other.StableId] = main.StableId;
                book.Roster.Remove(other);
                removed++;
            }
            main.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        }
        if (remap.Count == 0) return 0;
        // 重指向：学生记录 / 备注 / 历史花名册引用的 StableId
        foreach (var s in book.Students)
            if (remap.TryGetValue(s.StableId, out var dst)) s.StableId = dst;
        foreach (var n in book.Notes)
            if (remap.TryGetValue(n.StableId, out var dst)) n.StableId = dst;
        return removed;
    }

    /// <summary>某稳定学生在全部考次里的所有学生记录（按考试日期升序）。</summary>
    public static List<(GradeExam Exam, GradeStudent Stu, string ClassKey)> HistoryOf(GradeBook book, string stableId)
    {
        if (book == null || string.IsNullOrWhiteSpace(stableId)) return new();
        var examById = book.Exams.ToDictionary(e => e.Id, e => e);
        // v1.4 性能：原来每行 book.Students.FirstOrDefault 是 O(学生数 × 成绩行数)，
        // 花名册窗口点一次学生要扫几百万次；改成一次建索引，O(学生数 + 成绩行数)。
        var stuById = new Dictionary<string, GradeStudent>(StringComparer.Ordinal);
        foreach (var s in book.Students) stuById.TryAdd(s.Id, s);
        var list = new List<(GradeExam, GradeStudent, string)>();
        foreach (var sh in book.Sheets.Where(s => s.Kind == GradeConst.KindSubject))
        {
            if (!examById.TryGetValue(sh.ExamId, out var exam)) continue;
            foreach (var row in sh.Rows)
            {
                if (!stuById.TryGetValue(row.StudentId, out var stu) || stu.StableId != stableId) continue;
                list.Add((exam, stu, sh.ClassKey));
            }
        }
        return list.OrderBy(x => string.IsNullOrWhiteSpace(x.Item1.Date) ? "9999" : x.Item1.Date, StringComparer.Ordinal)
            .ThenBy(x => x.Item1.Title, StringComparer.Ordinal).ToList();
    }

    /// <summary>某场考试里稳定身份对应的学生主键（跨班级查，升学后班级变了也能对上）。</summary>
    public static string StudentIdInExam(GradeBook book, string examId, string stableId)
    {
        if (book == null || stableId.Length == 0) return "";
        foreach (var sh in book.Sheets.Where(s => s.ExamId == examId && s.Kind == GradeConst.KindSubject))
            foreach (var row in sh.Rows)
            {
                var stu = book.Students.FirstOrDefault(s => s.Id == row.StudentId);
                if (stu != null && stu.StableId == stableId) return stu.Id;
            }
        // 名册里有但本场无成绩行（未录 / 缺考）也认
        var byName = book.Roster.FirstOrDefault(r => r.StableId == stableId);
        if (byName != null)
        {
            var cand = book.Students.FirstOrDefault(s =>
                s.Id.StartsWith(examId + "|", StringComparison.Ordinal)
                && (GradeConst.SameStudent(s.Name, s.ExamNo, byName.Name, byName.ExamNo)
                    || (s.Name == byName.Name && byName.Placements.Any(p => p.ExamNo == s.ExamNo))));
            if (cand != null) return cand.Id;
        }
        return "";
    }

    /// <summary>
    /// 升学：把某班花名册整体升到新年级（如 七年级22班 → 八年级22班）。
    /// StableId 不变，只更新当前年级 / 班级，并给每名学生追加一条班级归属。
    /// 返回迁移人数；找不到该班花名册返回 0。
    /// </summary>
    public static int Promote(GradeBook book, string fromClassKey, string toClassKey, out string error)
    {
        error = "";
        if (book == null) { error = "成绩册为空"; return 0; }
        string from = GradeConst.NormClass(fromClassKey), to = GradeConst.NormClass(toClassKey);
        if (from.Length == 0 || to.Length == 0) { error = "请填原班级和新班级。"; return 0; }
        string fg = GradeConst.GradeOfClass(from), tg = GradeConst.GradeOfClass(to);
        if (GradeConst.GradeIndex(tg) <= GradeConst.GradeIndex(fg))
        { error = "新年级要比原年级高（如 七年级22班 → 八年级22班）。"; return 0; }
        var list = book.Roster.Where(r => r.ClassKey == from).ToList();
        if (list.Count == 0) { error = $"花名册里没有「{from}」（先导入该班成绩表或重建花名册）。"; return 0; }
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        foreach (var r in list)
        {
            r.Placements.Add(new RosterPlacement
            {
                ClassKey = to, Grade = tg, ExamNo = r.ExamNo,
                FromExamTitle = "升学", ToExamTitle = "在读"
            });
            r.Grade = tg; r.ClassKey = to; r.UpdatedAt = now;
        }
        // 把该班旧考次的学生也连带更新 StableId 指向（本就相同，这里确保无遗漏）
        foreach (var s in book.Students.Where(s => s.ClassKey == from && s.StableId.Length > 0))
        {
            var r = book.Roster.FirstOrDefault(x => x.StableId == s.StableId);
            if (r != null && r.ClassKey == to) s.StableId = r.StableId;
        }
        return list.Count;
    }

    /// <summary>花名册汇总（界面标题用）。</summary>
    public static string Summary(GradeBook book)
    {
        if (book?.Roster == null) return "花名册为空";
        int classes = book.Roster.Select(r => r.ClassKey).Where(c => c.Length > 0).Distinct().Count();
        int grades = book.Roster.Select(r => r.Grade).Where(g => g.Length > 0).Distinct().Count();
        int linked = book.Students.Count(s => s.StableId.Length > 0);
        return $"{book.Roster.Count} 人 · {classes} 个班 · {grades} 个年级 · {linked} 条学生记录已关联";
    }

    // ══════════════════════════════════════════════════════════════════
    // v1.2 匹配校对：默认自动匹配，错了可部分 / 全部改（合并、拆出、改绑）
    // ══════════════════════════════════════════════════════════════════

    /// <summary>匹配校对汇总（导入后 / 校对窗口用）。</summary>
    public class MatchReview
    {
        /// <summary>已关联花名册的学生记录数。</summary>
        public int Linked { get; set; }
        /// <summary>自动新建花名册条目的学生数（导入的新面孔，含转入 / 新生）。</summary>
        public int Created { get; set; }
        /// <summary>待确认：可疑误合并（仅姓名对上、班号不同的）。</summary>
        public int Suspicious { get; set; }
        /// <summary>待确认：无花名册绑定的学生记录。</summary>
        public int Unlinked { get; set; }
        public List<MatchItem> Items { get; set; } = new();
        public string SummaryText()
            => $"自动匹配 {Linked} 人 · 新建 {Created} 人 · 待确认 {Suspicious + Unlinked} 人（可疑 {Suspicious} / 未关联 {Unlinked}）";
    }

    /// <summary>一条待校对的学生记录（考次级）及其当前花名册绑定。</summary>
    public class MatchItem
    {
        public string StudentId { get; set; } = "";
        public string ExamId { get; set; } = "";
        public string ExamTitle { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string Name { get; set; } = "";
        public string ExamNo { get; set; } = "";
        public string StableId { get; set; } = "";
        /// <summary>花名册当前班级（未关联为空）。</summary>
        public string RosterClass { get; set; } = "";
        /// <summary>linked=已匹配 · new=自动新建 · suspicious=可疑误合并 · unlinked=未关联。</summary>
        public string Kind { get; set; } = "linked";
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// 扫一遍学生记录的匹配情况。默认自动匹配（Rebuild 已做过），
    /// 这里只负责列出结果 + 标出可疑项，供人工部分 / 全部修改。
    /// </summary>
    public static MatchReview Review(GradeBook book)
    {
        var res = new MatchReview();
        if (book?.Students == null) return res;
        // v1.4b：历史数据里可能有重复 Id / StableId（拆出独立、误合并、手工改绑后），
        // 原 ToDictionary 会抛「已添加具有相同键的项」导致校对窗打不开；改成容错取第一条。
        var examById = new Dictionary<string, GradeExam>(StringComparer.Ordinal);
        foreach (var e in book.Exams) examById.TryAdd(e.Id, e);
        var rosterById = new Dictionary<string, RosterStudent>(StringComparer.Ordinal);
        foreach (var r in book.Roster) rosterById.TryAdd(r.StableId, r);

        foreach (var s in book.Students)
        {
            var exam = examById.TryGetValue(s.Id.Contains('|') ? s.Id.Split('|')[0] : "", out var e) ? e : null;
            var item = new MatchItem
            {
                StudentId = s.Id, ExamId = exam?.Id ?? "", ExamTitle = exam?.Title ?? "",
                ClassKey = s.ClassKey, Name = s.Name, ExamNo = s.ExamNo, StableId = s.StableId
            };
            if (s.StableId.Length == 0 || !rosterById.TryGetValue(s.StableId, out var r))
            {
                item.Kind = "unlinked";
                item.Reason = s.StableId.Length == 0 ? "还没关联花名册" : "StableId 指向的花名册条目已不在";
                res.Unlinked++;
            }
            else
            {
                item.RosterClass = r.ClassKey;
                // 可疑：姓名对上了，但班号对不上（升学键匹配不上，只靠姓名兜底）→ 可能是同名误合并
                string sc = GradeConst.ClassNo(s.ClassKey);
                string rc = GradeConst.ClassNo(r.ClassKey);
                bool nameOnly = sc.Length > 0 && rc.Length > 0 && sc != rc
                                && r.Placements.All(p => GradeConst.ClassNo(p.ClassKey) != sc);
                if (nameOnly)
                {
                    item.Kind = "suspicious";
                    item.Reason = $"班号对不上（学生 {sc} 班 vs 花名册 {rc} 班），仅姓名匹配，可能是同名误合并";
                    res.Suspicious++;
                }
                else
                {
                    item.Kind = "linked";
                    item.Reason = "自动匹配";
                    res.Linked++;
                }
            }
            res.Items.Add(item);
        }
        // 反向：花名册里没被任何学生记录引用的条目（孤立）也算待确认
        var used = book.Students.Select(s => s.StableId).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (var r in book.Roster.Where(r => !used.Contains(r.StableId)))
        {
            res.Items.Add(new MatchItem
            {
                StableId = r.StableId, Name = r.Name, ExamNo = r.ExamNo, ClassKey = r.ClassKey,
                RosterClass = r.ClassKey, Kind = "orphan",
                Reason = "花名册条目没有关联任何成绩记录（可能导入时被误合并 / 已离校）"
            });
        }
        return res;
    }

    /// <summary>
    /// 把某条学生记录改绑到另一花名册条目（人工修正匹配）。
    /// <paramref name="targetStableId"/> 为空 = 解绑（拆出成独立，不再并入任何人）。
    /// 会自动给目标条目补班级轨迹；返回 true = 改动了。
    /// </summary>
    public static bool RelinkStudent(GradeBook book, string studentId, string? targetStableId, out string error)
    {
        error = "";
        if (book?.Students == null) { error = "成绩册为空"; return false; }
        var stu = book.Students.FirstOrDefault(s => s.Id == studentId);
        if (stu == null) { error = "找不到这条学生记录"; return false; }
        string target = (targetStableId ?? "").Trim();
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

        if (target.Length == 0)
        {
            // 解绑：给它单独建一条花名册
            string enroll = GradeConst.EnrollYearOf(stu.StableId);
            if (enroll.Length == 0) enroll = "?";
            string neu = GradeConst.StableId(stu.Name, stu.ExamNo, enroll);
            // v1.4b：已有同 StableId 条目就直接指过去（不管是不是当前条目），
            // 否则重复新建会造成同名花名册两条 → Review 里重复键报错。
            if (book.Roster.Any(r => r.StableId == neu))
            {
                bool changed = stu.StableId != neu;
                stu.StableId = neu;
                return changed;
            }
            var nr = new RosterStudent
            {
                StableId = neu, Name = stu.Name, ExamNo = stu.ExamNo, ClassKey = stu.ClassKey,
                Grade = GradeConst.GradeOfClass(stu.ClassKey), EnrollYear = enroll == "?" ? "" : enroll,
                CreatedAt = now, UpdatedAt = now
            };
            if (stu.ClassKey.Length > 0)
                nr.Placements.Add(new RosterPlacement { ClassKey = stu.ClassKey, Grade = nr.Grade, ExamNo = stu.ExamNo });
            book.Roster.Add(nr);
            stu.StableId = neu;
            return true;
        }

        var dest = book.Roster.FirstOrDefault(r => r.StableId == target);
        if (dest == null) { error = "目标花名册条目不存在"; return false; }
        if (dest.StableId == stu.StableId) { error = "本来就绑在这条上"; return false; }

        // 改绑
        stu.StableId = dest.StableId;
        // 目标条目补班级轨迹（若没记过这个班）
        if (stu.ClassKey.Length > 0 && dest.Placements.All(p => p.ClassKey != stu.ClassKey))
        {
            dest.Placements.Add(new RosterPlacement
            {
                ClassKey = stu.ClassKey, Grade = GradeConst.GradeOfClass(stu.ClassKey), ExamNo = stu.ExamNo
            });
        }
        dest.UpdatedAt = now;
        // 源条目若已无任何学生引用 → 保留但可由 orphan 清理；这里不自动删，避免误删成绩
        return true;
    }

    /// <summary>
    /// 批量改绑：把多条学生记录都并到同一条花名册（部分 / 全部修改匹配）。
    /// 返回成功条数。
    /// </summary>
    public static int RelinkStudents(GradeBook book, IEnumerable<string> studentIds, string? targetStableId, out string error)
    {
        error = "";
        int n = 0;
        foreach (var id in studentIds.Distinct(StringComparer.Ordinal).ToList())
        {
            if (RelinkStudent(book, id, targetStableId, out var e)) n++;
            else if (error.Length == 0) error = e;
        }
        return n;
    }

    /// <summary>
    /// 合并两条花名册条目：源并入目标（源的全部学生记录改绑、Placements 汇总、源条目删除）。
    /// 用于撤销误合并的反向操作 —— 两人本是同一人却拆开了时，把它们并回去。
    /// 返回 true = 改动了。
    /// </summary>
    public static bool MergeRoster(GradeBook book, string sourceStableId, string targetStableId, out string error)
    {
        error = "";
        if (book?.Roster == null) { error = "花名册为空"; return false; }
        if (sourceStableId == targetStableId) { error = "不能自己并自己"; return false; }
        var src = book.Roster.FirstOrDefault(r => r.StableId == sourceStableId);
        var dst = book.Roster.FirstOrDefault(r => r.StableId == targetStableId);
        if (src == null || dst == null) { error = "找不到要合并的花名册条目"; return false; }
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        foreach (var p in src.Placements)
            if (dst.Placements.All(q => q.ClassKey != p.ClassKey || q.Grade != p.Grade))
                dst.Placements.Add(new RosterPlacement
                {
                    ClassKey = p.ClassKey, Grade = p.Grade, ExamNo = p.ExamNo,
                    FromExamId = p.FromExamId, FromExamTitle = p.FromExamTitle, ToExamTitle = p.ToExamTitle
                });
        if (GradeConst.GradeIndex(src.Grade) > GradeConst.GradeIndex(dst.Grade))
        { dst.Grade = src.Grade; dst.ClassKey = src.ClassKey; dst.ExamNo = src.ExamNo; }
        foreach (var s in book.Students.Where(s => s.StableId == src.StableId))
            s.StableId = dst.StableId;
        foreach (var n in book.Notes.Where(n => n.StableId == src.StableId))
            n.StableId = dst.StableId;
        book.Roster.Remove(src);
        dst.UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// 从花名册条目里拆出某条学生记录成独立条目（撤销误合并）。
    /// 若该条目只剩这一条学生记录，则只改绑不新建。返回 true = 改动了。
    /// </summary>
    public static bool SplitOut(GradeBook book, string studentId, out string error)
        => RelinkStudent(book, studentId, "", out error);

    // ══════════════════════════════════════════════════════════════════
    // v1.2 滞留 / 离校学生：多数已升级、少数留在原班（转学等），提示老师定夺
    // ══════════════════════════════════════════════════════════════════

    /// <summary>一个「多数已升级、少数滞留」的班。</summary>
    public class LeftBehindClass
    {
        public string ClassKey { get; set; } = "";
        /// <summary>升到哪个班（同班号高年级，如 八年级22班）。</summary>
        public string PromotedTo { get; set; } = "";
        /// <summary>已升级人数（Placements 里有高年级同班号）。</summary>
        public int PromotedCount { get; set; }
        /// <summary>滞留人数（当前还在原班、没升级轨迹）。</summary>
        public List<RosterStudent> LeftStudents { get; set; } = new();
        public int LeftCount => LeftStudents.Count;
    }

    /// <summary>
    /// 找出「多数已升级、少数滞留」的班（如七年级22班 51 人升八年级22班、剩 3 人转学）。
    /// <para>口径：凡是在这个班读过的（当前班级 = 它 或 Placements 含它）都算成员；</para>
    /// <para>已升级 = 当前年级更高 或 Placements 有高年级同班号；滞留 = 当前仍在这个班且没升级。</para>
    /// 只在「多数已升级、滞留 ≤ 1/3」时返回（典型转学场景）。
    /// </summary>
    public static List<LeftBehindClass> FindLeftBehind(GradeBook book)
    {
        var res = new List<LeftBehindClass>();
        if (book?.Roster == null) return res;
        // 所有出现过的班级（当前 + 历史轨迹）
        var allClasses = book.Roster.Select(r => r.ClassKey).Where(c => c.Length > 0)
            .Concat(book.Roster.SelectMany(r => r.Placements.Select(p => p.ClassKey)).Where(c => c.Length > 0))
            .Distinct().ToList();
        foreach (var cls in allClasses)
        {
            string grade = GradeConst.GradeOfClass(cls);
            string classNo = GradeConst.ClassNo(cls);
            if (grade.Length == 0 || classNo.Length == 0) continue;
            string nextGrade = GradeConst.GradeIndex(grade) switch { 0 => "八年级", 1 => "九年级", _ => "" };
            if (nextGrade.Length == 0) continue;
            string to = nextGrade + classNo + "班";
            // 成员 = 曾在这个班读过的所有人
            var members = book.Roster.Where(r => r.ClassKey == cls || r.Placements.Any(p => p.ClassKey == cls)).ToList();
            if (members.Count == 0) continue;
            bool IsPromoted(RosterStudent r)
                => GradeConst.GradeIndex(r.Grade) > GradeConst.GradeIndex(grade)
                   || r.Placements.Any(p => GradeConst.ClassNo(p.ClassKey) == classNo
                                            && GradeConst.GradeIndex(p.Grade) > GradeConst.GradeIndex(grade));
            var promoted = members.Where(IsPromoted).ToList();
            var left = members.Where(r => r.ClassKey == cls && !IsPromoted(r)).ToList();
            if (promoted.Count == 0 || left.Count == 0) continue;
            if (left.Count * 3 > promoted.Count + left.Count) continue; // 滞留超 1/3 不算典型转学场景
            bool toExists = book.Roster.Any(r => r.ClassKey == to || r.Placements.Any(p => p.ClassKey == to));
            if (!toExists) continue;
            res.Add(new LeftBehindClass
            {
                ClassKey = cls, PromotedTo = to,
                PromotedCount = promoted.Count,
                LeftStudents = left.OrderBy(r => r.ExamNo, StringComparer.Ordinal).ToList()
            });
        }
        return res.OrderBy(x => x.ClassKey, GradeConst.ClassComparer).ToList();
    }

    /// <summary>
    /// 从花名册移除学生（清理转学 / 离校）。
    /// 只删花名册条目，**不删成绩**（成绩单 / 学生记录保留，只是不再算在册）。
    /// 返回移除条数。
    /// </summary>
    public static int RemoveFromRoster(GradeBook book, IEnumerable<string> stableIds, out string error)
    {
        error = "";
        if (book?.Roster == null) { error = "花名册为空"; return 0; }
        var ids = stableIds.Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
        int n = 0;
        foreach (var r in book.Roster.Where(r => ids.Contains(r.StableId)).ToList())
        {
            book.Roster.Remove(r);
            n++;
        }
        if (n == 0) error = "没有可移除的花名册条目";
        return n;
    }
}
