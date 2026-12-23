using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>成长轨迹 · 历次考试的一个点（图 04 左列折线 / 右列历次记录）。</summary>
public class GrowthPoint
{
    public string ExamId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Date { get; set; } = "";
    public decimal? Score { get; set; }
    public decimal FullScore { get; set; }
    /// <summary>得分率 0–100（原始分 ÷ 满分）。</summary>
    public double Rate { get; set; }
    /// <summary>同班同科均分得分率 0–100（班均线）。</summary>
    public double ClassRate { get; set; }
    public string Band { get; set; } = "";
    /// <summary>班内排名（并列同名次）；仅实考行参与。</summary>
    public int? Rank { get; set; }
    public int N { get; set; }
    public decimal? DeltaScore { get; set; }
    public string BandChange { get; set; } = "";
}

/// <summary>成长轨迹 · 各科得分率横条（图 04 左下）。</summary>
public class GrowthSubjectRate
{
    public string Subject { get; set; } = "";
    public decimal? Score { get; set; }
    public decimal FullScore { get; set; }
    /// <summary>得分率 0–100。</summary>
    public double Rate { get; set; }
    public string BandText { get; set; } = "";
    /// <summary>低于个人平均得分率 10 个百分点以上 → 偏弱（橙条）。</summary>
    public bool Weak { get; set; }
    /// <summary>高于个人平均得分率 5 个百分点以上 → 最强科。</summary>
    public bool Strong { get; set; }
}

/// <summary>学生成长轨迹报告（图 04）。</summary>
public class GrowthReport
{
    public string StudentId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ExamNo { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public string ExamKind { get; set; } = "";
    public string ExamDate { get; set; } = "";
    public string Subject { get; set; } = "";
    public decimal? Score { get; set; }
    public decimal FullScore { get; set; }
    public string Band { get; set; } = "";
    public string CriticalGroup { get; set; } = "";
    public decimal? CriticalGap { get; set; }
    public int Rank { get; set; }
    public int RankN { get; set; }
    public int? PrevRank { get; set; }
    public decimal? PrevScore { get; set; }
    public decimal? DeltaScore { get; set; }
    public string BandChange { get; set; } = "";
    public string PrevBand { get; set; } = "";
    /// <summary>连续上升次数（从最近一次往前数，Δ 分 &gt; 0 的连续次数）。</summary>
    public int ConsecutiveRise { get; set; }
    public double AvgRate { get; set; }
    public string BestSubject { get; set; } = "";
    public double BestRate { get; set; }
    public string MostAttentionSubject { get; set; } = "";
    public double MostAttentionRate { get; set; }
    public double MostAttentionGap { get; set; }
    public List<GrowthPoint> History { get; set; } = new();
    public List<GrowthSubjectRate> SubjectRates { get; set; } = new();
    public List<StudentNote> Notes { get; set; } = new();
}

/// <summary>
/// 成长轨迹（v0.9 图 04）：按学生跨考次（姓名 + 考号 / 同考次主键）取历次该科成绩、得分率、班均得分率、班排、较上次，
/// 以及本次各科得分率与 2×2 指标（本次 / 较上次 / 等级变化 / 最需关注）。纯读，不改成绩册。
/// </summary>
public static class GradeGrowth
{
    static readonly string[] SubjectOrder = { "语文", "数学", "英语", "物理", "化学", "历史", "道法", "地理", "生物", "体育" };

    static IEnumerable<string> Ordered(IEnumerable<string> subs)
    {
        var set = subs.Distinct().ToList();
        foreach (var s in SubjectOrder) if (set.Contains(s)) yield return s;
        foreach (var s in set.Where(x => !SubjectOrder.Contains(x)).OrderBy(x => x)) yield return s;
    }

    /// <summary>同班同科一场考试的统计：实考均分得分率 + 班内并列排名。</summary>
    static (double classRate, int? rank, int n, string band, decimal? score, bool attended) PointOf(GradeBook book, ExamSheet sh, string? sid)
    {
        bool zeroAs = book.Settings.CountZeroAsAttended;
        var okRows = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null).ToList();
        var attended = okRows.Where(r => r.Score > 0 || (r.Score == 0 && zeroAs)).ToList();
        double full = (double)sh.FullScore;
        double classRate = attended.Count > 0 && full > 0 ? attended.Average(r => (double)r.Score!.Value) / full * 100.0 : 0;
        var row = sid == null ? null : okRows.FirstOrDefault(r => r.StudentId == sid);
        if (row == null) return (classRate, null, okRows.Count, "", null, false);
        decimal sc = row.Score!.Value;
        bool ok = sc > 0 || (sc == 0 && zeroAs);
        int rank = ok ? okRows.Count(r => (r.Score!.Value > 0 || (r.Score == 0 && zeroAs)) && r.Score!.Value > sc) + 1 : 0;
        return (classRate, ok && rank > 0 ? rank : null, okRows.Count(r => r.Score > 0 || (r.Score == 0 && zeroAs)),
            GradeCalculator.RowBand(sh, row), sc, ok);
    }

    /// <summary>
    /// 生成某生在某场某科的成长轨迹报告；本场该科没有成绩行（未录 / 缺考）时也返回报告（Score=null），
    /// 名册里找不到该生时返回 null。
    /// </summary>
    public static GrowthReport? Build(GradeBook book, GradeStudent stu, GradeExam exam, string subject,
        bool isSubjectTeacher, string? mySubject, bool seeAllSubjects)
    {
        if (book == null || stu == null || exam == null) return null;
        subject = GradeConst.NormSubject(subject);
        if (subject.Length == 0) return null;
        // v1.7：统计科目可为「总分 / 总分A / 总分B」，用虚拟成绩单复用同一套跨考次轨迹逻辑
        if (GradeTotalView.IsTotalSubject(subject))
            book = GradeTotalView.WithVirtualSheets(book, subject);

        // 同学的判定（v1.0 花名册）：优先用 StableId 跨班级 / 跨年级定位该考次自己的学生主键，
        // 升学后班级从七年级变成八年级也能对上；未关联花名册时回退「同考次前缀 + 姓名 + 考号」。
        string stableId = string.IsNullOrWhiteSpace(stu.StableId)
            ? GradeConst.StableId(stu.Name, stu.ExamNo, "")
            : stu.StableId;
        string IdOf(GradeExam e, string cls, out string actualClass)
        {
            actualClass = cls;
            if (e.Id == exam.Id) return stu.Id;
            // 1) 花名册稳定身份：跨班级 / 跨年级查
            if (!string.IsNullOrWhiteSpace(stableId))
            {
                var byStable = book.Students.FirstOrDefault(s =>
                    s.Id.StartsWith(e.Id + "|", StringComparison.Ordinal) && s.StableId == stableId);
                if (byStable != null) { actualClass = byStable.ClassKey; return byStable.Id; }
            }
            // 2) 升学键（入学届 + 班号 + 姓名）：考号在七→八之间会改编码，此键升学前后稳定
            if (!string.IsNullOrWhiteSpace(stu.Name) && !string.IsNullOrWhiteSpace(stu.ClassKey))
            {
                string pk = GradeConst.PromoteKey(GradeConst.EnrollYearOf(stu.StableId), stu.Name, stu.ClassKey);
                if (pk.Length > 0)
                {
                    var byPk = book.Students.FirstOrDefault(s =>
                        s.Id.StartsWith(e.Id + "|", StringComparison.Ordinal) && s.Name == stu.Name
                        && GradeConst.PromoteKey(GradeConst.EnrollYearOf(s.StableId), s.Name, s.ClassKey) == pk);
                    if (byPk != null) { actualClass = byPk.ClassKey; return byPk.Id; }
                    // 七→八：班号不变，直接按「同班号 + 姓名」找（入学届推不到时的最后兜底）
                    var byClassNo = book.Students.FirstOrDefault(s =>
                        s.Id.StartsWith(e.Id + "|", StringComparison.Ordinal) && s.Name == stu.Name
                        && GradeConst.ClassNo(s.ClassKey).Length > 0
                        && GradeConst.ClassNo(s.ClassKey) == GradeConst.ClassNo(stu.ClassKey));
                    if (byClassNo != null) { actualClass = byClassNo.ClassKey; return byClassNo.Id; }
                }
            }
            // 3) 回退：姓名 + 考号（同考次前缀，任意班）
            var hit = book.Students.FirstOrDefault(s => s.Id.StartsWith(e.Id + "|", StringComparison.Ordinal)
                && GradeConst.SameStudent(s.Name, s.ExamNo, stu.Name, stu.ExamNo));
            if (hit != null) { actualClass = hit.ClassKey; return hit.Id; }
            return GradeConst.StudentId(e.Id, cls, stu.ExamNo, stu.Name);
        }

        var rep = new GrowthReport
        {
            StudentId = stu.Id, Name = stu.Name, ExamNo = stu.ExamNo, ClassKey = stu.ClassKey,
            ExamId = exam.Id, ExamTitle = exam.Title, ExamKind = exam.Kind, ExamDate = exam.Date, Subject = subject
        };

        // 历次：该生（含升学前的旧班级）+ 本科 + 有成绩单。
        // v1.0：用花名册 StableId 找出该生所有就读班级，升学前后同一人的考次都进轨迹。
        var myClasses = new HashSet<string>(StringComparer.Ordinal) { stu.ClassKey };
        if (!string.IsNullOrWhiteSpace(stableId))
        {
            var r = book.Roster.FirstOrDefault(x => x.StableId == stableId);
            if (r != null)
            {
                myClasses.Add(r.ClassKey);
                foreach (var p in r.Placements) if (p.ClassKey.Length > 0) myClasses.Add(p.ClassKey);
            }
            // 名册未建时：按升学键 / 姓名 + 考号把其它班级里同一人的班级也拉进来
            foreach (var s in book.Students)
            {
                if (GradeConst.SameStudent(s.Name, s.ExamNo, stu.Name, stu.ExamNo)) { myClasses.Add(s.ClassKey); continue; }
                if (s.Name == stu.Name && s.Name.Length > 0
                    && GradeConst.ClassNo(s.ClassKey).Length > 0
                    && GradeConst.ClassNo(s.ClassKey) == GradeConst.ClassNo(stu.ClassKey))
                    myClasses.Add(s.ClassKey);
            }
        }
        var seq = book.Exams
            .Where(e => book.Sheets.Any(s => s.ExamId == e.Id && s.Kind == GradeConst.KindSubject
                                             && myClasses.Contains(s.ClassKey) && s.Subject == subject))
            .OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
            .ThenBy(e => e.CreatedAt, StringComparer.Ordinal)
            .ThenBy(e => e.Title, StringComparer.Ordinal)
            .ToList();

        GrowthPoint? prev = null;
        GrowthPoint? cur = null;
        foreach (var e in seq)
        {
            string actualClass = stu.ClassKey;
            string sid = IdOf(e, stu.ClassKey, out actualClass);
            var sh = book.Sheets.FirstOrDefault(s => s.ExamId == e.Id && s.Kind == GradeConst.KindSubject
                                                     && s.ClassKey == actualClass && s.Subject == subject);
            if (sh == null) continue;
            // 跨考次：该考次名册里必须有对应的学生；否则（没在这考次考过）跳过
            if (e.Id != exam.Id && book.Students.All(s => s.Id != sid)) continue;
            var (classRate, rank, n, band, score, attended) = PointOf(book, sh, sid);
            if (e.Id != exam.Id && !attended && score == null) continue; // 别的考次没成绩不画点
            var p = new GrowthPoint
            {
                ExamId = e.Id, ExamTitle = e.Title, Kind = e.Kind, Date = e.Date,
                Score = attended ? score : null, FullScore = sh.FullScore,
                Rate = attended && sh.FullScore > 0 ? (double)(score!.Value / sh.FullScore * 100) : 0,
                ClassRate = classRate, Band = band, Rank = rank, N = n
            };
            if (p.Score != null && prev != null && prev.Score != null) p.DeltaScore = p.Score - prev.Score;
            if (band.Length > 0 && prev != null && prev.Band.Length > 0 && prev.Band != band) p.BandChange = $"{prev.Band} → {band}";
            rep.History.Add(p);
            if (e.Id == exam.Id) cur = p;
            if (p.Score != null) prev = p; else prev ??= null;
        }

        if (cur == null)
        {
            // 本场没有成绩行（缺考 / 未录）：补一个空点，方便窗口展示「本次 —」
            var sh = book.Sheets.FirstOrDefault(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
                                                     && s.ClassKey == stu.ClassKey && s.Subject == subject);
            rep.FullScore = sh?.FullScore ?? 0;
        }
        else
        {
            rep.Score = cur.Score; rep.FullScore = cur.FullScore; rep.Band = cur.Band;
            rep.Rank = cur.Rank ?? 0; rep.RankN = cur.N;
            rep.DeltaScore = cur.DeltaScore; rep.BandChange = cur.BandChange;
            if (cur.Rank != null)
            {
                // 上一次有排名的点（不等同于 previous point 若上次缺考）
                var prevWithRank = rep.History.Where(h => h.ExamId != exam.Id && h.Rank != null && h.Score != null).LastOrDefault();
                if (prevWithRank != null) { rep.PrevRank = prevWithRank.Rank; rep.PrevScore = prevWithRank.Score; rep.PrevBand = prevWithRank.Band; }
            }
            var sh = book.Sheets.FirstOrDefault(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
                                                     && s.ClassKey == stu.ClassKey && s.Subject == subject);
            var row = sh?.Rows.FirstOrDefault(r => r.StudentId == stu.Id);
            if (sh != null && row != null)
            {
                var c = GradeCalculator.Critical(sh).FirstOrDefault(x => x.StudentId == stu.Id);
                if (c != null) { rep.CriticalGroup = c.Group; rep.CriticalGap = c.Gap; }
            }
        }

        // 连续上升：从最近一个有点开始往前数 Δ>0
        int rise = 0;
        for (int i = rep.History.Count - 1; i >= 0; i--)
        {
            var h = rep.History[i];
            if (h.DeltaScore == null) break;
            if (h.DeltaScore > 0) rise++; else break;
        }
        rep.ConsecutiveRise = rise;

        // 各科得分率（本次，本班）：科任只读权限：未开「看全科」时只给自己这一科
        bool restrict = isSubjectTeacher && !seeAllSubjects && !string.IsNullOrWhiteSpace(mySubject);
        string mine = GradeConst.NormSubject(mySubject ?? "");
        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == stu.ClassKey).ToList();
        foreach (var subj in Ordered(sheets.Select(s => s.Subject)))
        {
            if (restrict && GradeConst.NormSubject(subj) != mine) continue;
            var sh = sheets.First(s => s.Subject == subj);
            var r = sh.Rows.FirstOrDefault(x => x.StudentId == stu.Id);
            if (r == null || r.Status != GradeConst.StatusOk || r.Score == null) continue;
            decimal full = sh.FullScore;
            double rate = full > 0 ? (double)(r.Score.Value / full * 100) : 0;
            rep.SubjectRates.Add(new GrowthSubjectRate
            {
                Subject = subj, Score = r.Score, FullScore = full, Rate = rate,
                BandText = GradeCalculator.RowBand(sh, r)
            });
        }
        if (rep.SubjectRates.Count > 0)
        {
            rep.AvgRate = rep.SubjectRates.Average(x => x.Rate);
            foreach (var x in rep.SubjectRates)
            {
                x.Weak = x.Rate <= rep.AvgRate - 10.0;
                x.Strong = x.Rate >= rep.AvgRate + 5.0;
            }
            var best = rep.SubjectRates.OrderByDescending(x => x.Rate).ThenBy(x => SubjectRank(x.Subject)).First();
            rep.BestSubject = best.Subject; rep.BestRate = best.Rate;
            var worst = rep.SubjectRates.OrderBy(x => x.Rate).ThenBy(x => SubjectRank(x.Subject)).First();
            rep.MostAttentionSubject = worst.Subject; rep.MostAttentionRate = worst.Rate;
            rep.MostAttentionGap = rep.AvgRate - worst.Rate;
        }

        // 辅导备注（按可见性过滤：科任默认只看本科 / 通用；SubjectSeeOtherNotes 开后全看）
        rep.Notes = GradeNotes.ForStudent(book, stu.Id, stu.Name, stu.ExamNo, isSubjectTeacher, mySubject, stableId);
        return rep;
    }

    static int SubjectRank(string s) => Array.IndexOf(SubjectOrder, s) is int i && i >= 0 ? i : 99;
}
