using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>「上次」同科成绩与班排（明细「较上次 / 名次进步」用）。</summary>
public sealed class PrevScoreInfo
{
    public decimal Score { get; init; }
    /// <summary>上次在「他当时所在班」里的班排（表内班排优先，空则按实考分现算，同分并列）。</summary>
    public int Rank { get; init; }
    public string ExamId { get; init; } = "";
    public string ExamTitle { get; init; } = "";
    public string ClassKey { get; init; } = "";
    /// <summary>true = 这次「上次」来自升学前（不同年级），如 七下 → 八上。</summary>
    public bool CrossGrade { get; init; }
}

/// <summary>
/// 跨考次「上次成绩」查找（v1.6）：解决升级（七年级 → 八年级）后「较上次 / 名次进步」全空的问题。
/// <para>规则：按考试顺序往前找，<b>同班同科优先</b>（沿用 r294 的匹配键：StableId → 姓名+考号 → 同班唯一姓名）；
/// 该考次没有这个班时，再按<b>同一个学生</b>跨班 / 跨年级找（StableId → 升学键 入学届+班号+姓名 → 姓名+班号），
/// 命中最近一次有该科成绩的考次即停。</para>
/// <para>纯只读；一次明细刷新建一个实例（按考次缓存匹配表），供整表逐行查询。</para>
/// </summary>
public sealed class PrevLookup
{
    readonly GradeBook _book;
    readonly GradeExam _cur;
    readonly string _subject;
    readonly bool _zeroAs;
    readonly List<GradeExam> _order;
    readonly int _curIdx;
    readonly Dictionary<string, GradeStudent> _stuById = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, PrevScoreInfo>?> _sameCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, PrevScoreInfo?>> _crossCache = new(StringComparer.Ordinal);

    public PrevLookup(GradeBook book, GradeExam cur, string subject, bool zeroAs)
    {
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _cur = cur ?? throw new ArgumentNullException(nameof(cur));
        _subject = GradeConst.NormSubject(subject ?? "");
        _zeroAs = zeroAs;
        // 与成绩中心「考试顺序」一致：日期 → 创建时间 → 标题
        _order = (book.Exams ?? new List<GradeExam>())
            .Where(e => e != null)
            .OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
            .ThenBy(e => e.CreatedAt ?? "", StringComparer.Ordinal)
            .ThenBy(e => e.Title ?? "", StringComparer.Ordinal)
            .ToList();
        _curIdx = _order.FindIndex(e => e.Id == cur.Id);
        if (_curIdx < 0) _curIdx = _order.Count;   // 不在册（临时考试对象）时按「排最后」处理
        if (book.Students != null)
            foreach (var s in book.Students)
                if (s != null && !string.IsNullOrEmpty(s.Id)) _stuById.TryAdd(s.Id, s);
    }

    public string Subject => _subject;

    static bool Admitted(ScoreRow r, bool zeroAs)
        => r != null && r.Status == GradeConst.StatusOk && r.Score != null && (r.Score.Value > 0 || zeroAs);

    static int RankOf(ScoreRow row, List<ScoreRow> attended)
        => row.ClassRank ?? (attended.Count(x => x.Score!.Value > row.Score!.Value) + 1);

    /// <summary>某考次某班的匹配表：沿用原明细的键（含同班唯一姓名兜底）。该班该科没成绩单返回 null。</summary>
    Dictionary<string, PrevScoreInfo>? SameMap(GradeExam e, string classKey)
    {
        string ckKey = classKey + "\u0001" + e.Id;
        if (_sameCache.TryGetValue(ckKey, out var cached)) return cached;
        var sh = _book.Sheets.FirstOrDefault(s => s != null && s.ExamId == e.Id && s.Kind == GradeConst.KindSubject
                                                  && s.ClassKey == classKey && s.Subject == _subject);
        if (sh == null) { _sameCache[ckKey] = null; return null; }
        var att = sh.Rows.Where(r => Admitted(r, _zeroAs)).ToList();
        if (att.Count == 0) { _sameCache[ckKey] = new Dictionary<string, PrevScoreInfo>(StringComparer.Ordinal); return _sameCache[ckKey]; }

        var nameCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r0 in att)
        {
            if (!_stuById.TryGetValue(r0.StudentId, out var st0)) continue;
            string nm = st0.Name ?? "";
            nameCount[nm] = nameCount.TryGetValue(nm, out var nc) ? nc + 1 : 1;
        }
        var m = new Dictionary<string, PrevScoreInfo>(StringComparer.Ordinal);
        foreach (var r0 in att)
        {
            if (!_stuById.TryGetValue(r0.StudentId, out var st0)) continue;
            bool uniqueName = nameCount.TryGetValue(st0.Name ?? "", out var nc1) && nc1 == 1;
            var info = new PrevScoreInfo
            {
                Score = r0.Score!.Value, Rank = RankOf(r0, att), ExamId = e.Id, ExamTitle = e.Title ?? "",
                ClassKey = classKey, CrossGrade = false
            };
            // 同名多人不写 N2 键，避免误配
            foreach (var pkey in GradeCalculator.PrevMatchKeys(st0, uniqueName)) m.TryAdd(pkey, info);
        }
        _sameCache[ckKey] = m;
        return m;
    }

    /// <summary>
    /// 某考次「全部班级」的跨班 / 跨年级匹配表：键 = StableId / 升学键 / 姓名+班号。
    /// 同一键出现多条（重名、跨班混乱）时置 null 表示歧义、不匹配。
    /// </summary>
    Dictionary<string, PrevScoreInfo?> CrossMap(GradeExam e)
    {
        if (_crossCache.TryGetValue(e.Id, out var cached)) return cached;
        var map = new Dictionary<string, PrevScoreInfo?>(StringComparer.Ordinal);
        void Add(string key, PrevScoreInfo info)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (map.ContainsKey(key)) { map[key] = null; return; }   // 有歧义：同键多人 → 不猜
            map[key] = info;
        }
        foreach (var sh in _book.Sheets.Where(s => s != null && s.ExamId == e.Id && s.Kind == GradeConst.KindSubject && s.Subject == _subject))
        {
            var att = sh.Rows.Where(r => Admitted(r, _zeroAs)).ToList();
            if (att.Count == 0) continue;
            foreach (var r0 in att)
            {
                if (!_stuById.TryGetValue(r0.StudentId, out var st0)) continue;
                var info = new PrevScoreInfo
                {
                    Score = r0.Score!.Value, Rank = RankOf(r0, att), ExamId = e.Id, ExamTitle = e.Title ?? "",
                    ClassKey = sh.ClassKey, CrossGrade = false
                };
                string stable = (st0.StableId ?? "").Trim();
                if (stable.Length > 0) Add("S:" + stable, info);
                string pk = GradeConst.PromoteKey(GradeConst.EnrollYearOf(st0.StableId), st0.Name, sh.ClassKey);
                if (pk.Length > 0) Add("P:" + pk, info);
                string cn = GradeConst.ClassNo(sh.ClassKey);
                string nm = (st0.Name ?? "").Trim();
                if (nm.Length > 0 && cn.Length > 0) Add("N:" + nm + "|" + cn, info);
            }
        }
        _crossCache[e.Id] = map;
        return map;
    }

    static IEnumerable<string> CrossKeys(GradeStudent stu, string curClassKey)
    {
        string stable = (stu.StableId ?? "").Trim();
        if (stable.Length > 0) yield return "S:" + stable;
        string pk = GradeConst.PromoteKey(GradeConst.EnrollYearOf(stu.StableId), stu.Name, curClassKey);
        if (pk.Length > 0) yield return "P:" + pk;
        string cn = GradeConst.ClassNo(curClassKey);
        string nm = (stu.Name ?? "").Trim();
        if (nm.Length > 0 && cn.Length > 0) yield return "N:" + nm + "|" + cn;
    }

    static PrevScoreInfo MarkCross(PrevScoreInfo hit, string curClassKey)
    {
        string gPrev = GradeConst.GradeOfClass(hit.ClassKey);
        string gCur = GradeConst.GradeOfClass(curClassKey);
        bool cross = gPrev.Length > 0 && gCur.Length > 0 ? gPrev != gCur
                    : !string.Equals(hit.ClassKey, curClassKey, StringComparison.Ordinal);
        if (!cross) return hit;
        return new PrevScoreInfo
        {
            Score = hit.Score, Rank = hit.Rank, ExamId = hit.ExamId, ExamTitle = hit.ExamTitle,
            ClassKey = hit.ClassKey, CrossGrade = true
        };
    }

    /// <summary>
    /// 找该生在当前考次之前最近一次同科成绩（同班优先，其次跨年级同一人）。
    /// 找不到（首场 / 之前没考过 / 缺考）返回 false。
    /// </summary>
    public bool TryFind(GradeStudent stu, string curClassKey, out PrevScoreInfo info)
    {
        info = null!;
        if (stu == null || _curIdx <= 0) return false;
        curClassKey = GradeConst.NormClass(curClassKey ?? stu.ClassKey ?? "");
        if (curClassKey.Length == 0) curClassKey = stu.ClassKey ?? "";
        for (int k = _curIdx - 1; k >= 0; k--)
        {
            var e = _order[k];
            var same = SameMap(e, curClassKey);
            if (same != null && same.Count > 0)
            {
                foreach (var key in GradeCalculator.PrevMatchKeys(stu, true))
                    if (same.TryGetValue(key, out var hit)) { info = hit; return true; }
            }
            var cross = CrossMap(e);
            if (cross.Count == 0) continue;
            foreach (var key in CrossKeys(stu, curClassKey))
                if (cross.TryGetValue(key, out var hit) && hit != null) { info = MarkCross(hit, curClassKey); return true; }
        }
        return false;
    }
}

/// <summary>升级 / 升学相关的班集辅助（v1.6）。</summary>
public static class GradeProgress
{
    /// <summary>
    /// 给定当前范围班级（如 八年级22班），返回「同一批学生的历史班级」集合：
    /// 当前班 + 花名册里这些班学生曾就读过的班（如 七年级22班）+ 同班号的低年级班兜底。
    /// <para>用于总览「历次均分走势 / 较上次」把升学前同班号（同一届）的考试接上，不让走势在升级后断档。</para>
    /// </summary>
    public static HashSet<string> CohortClasses(GradeBook? book, IEnumerable<string>? scopeClasses)
    {
        var scope = (scopeClasses ?? Enumerable.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => GradeConst.NormClass(c))
            .ToHashSet(StringComparer.Ordinal);
        var res = new HashSet<string>(scope, StringComparer.Ordinal);
        if (book == null) return res;

        // ① 花名册：当前班或曾读班命中 scope 的学生 → 并入其全部就读班
        if (book.Roster != null)
        {
            foreach (var r in book.Roster)
            {
                if (r == null) continue;
                var pls = r.Placements ?? new List<RosterPlacement>();
                bool hit = scope.Contains(GradeConst.NormClass(r.ClassKey ?? ""))
                           || pls.Any(p => p != null && scope.Contains(GradeConst.NormClass(p.ClassKey ?? "")));
                if (!hit) continue;
                foreach (var p in pls)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.ClassKey)) continue;
                    res.Add(GradeConst.NormClass(p.ClassKey));
                }
                if (!string.IsNullOrWhiteSpace(r.ClassKey)) res.Add(GradeConst.NormClass(r.ClassKey));
            }
        }

        // ② 兜底（老数据没花名册 / 没写轨迹）：同班号的低年级班（如 八22 → 七22）
        var allClassKeys = new HashSet<string>(StringComparer.Ordinal);
        if (book.Sheets != null)
            foreach (var sh in book.Sheets)
                if (sh != null && !string.IsNullOrWhiteSpace(sh.ClassKey) && sh.Kind == GradeConst.KindSubject)
                    allClassKeys.Add(GradeConst.NormClass(sh.ClassKey));
        foreach (var ck in scope)
        {
            int gi = GradeConst.GradeIndex(GradeConst.GradeOfClass(ck));
            string no = GradeConst.ClassNo(ck);
            if (gi <= 0 || no.Length == 0) continue;
            foreach (var other in allClassKeys)
            {
                if (GradeConst.ClassNo(other) != no) continue;
                int oi = GradeConst.GradeIndex(GradeConst.GradeOfClass(other));
                if (oi >= 0 && oi < gi) res.Add(other);
            }
        }
        return res;
    }
}
