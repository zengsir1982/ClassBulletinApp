using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>
/// v1.5 等级达标率排位权重：A+ / B+ / B / 平均分四项。
/// 默认 10 / 20 / 10 / 10；每项得分 = 权重 × 达标率（达标率 ≤ 1，故不超过权重），
/// 平均分率 = 班均分 ÷ 全级均分（可能 &gt; 1，封顶按权重算）。
/// </summary>
public class RankWeights
{
    public decimal APlus { get; set; } = 10m;
    public decimal BPlus { get; set; } = 20m;
    public decimal B { get; set; } = 10m;
    public decimal Average { get; set; } = 10m;

    public decimal[] Values() => new[] { APlus, BPlus, B, Average };
    public static readonly string[] Names = { "A+达标", "B+达标", "B达标", "平均分" };

    public string ValidateError(out decimal[] values)
    {
        values = Values();
        for (int i = 0; i < values.Length; i++)
            if (values[i] < 0 || values[i] > 1000)
                return $"{Names[i]} 权重要在 0 ~ 1000 之间。";
        return "";
    }

    public void Apply(decimal[] v)
    {
        if (v == null || v.Length < 4) return;
        APlus = v[0]; BPlus = v[1]; B = v[2]; Average = v[3];
    }
}

/// <summary>某班某科的达标率与得分明细（累计口径：≥A+线 / ≥B+线 / ≥B线）。</summary>
public class SubjectAchieve
{
    public string ClassKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public int Attended { get; set; }
    public int APlusCount { get; set; }
    public int BPlusCount { get; set; }
    public int BCount { get; set; }
    public int APlusTarget { get; set; }
    public int BPlusTarget { get; set; }
    public int BTarget { get; set; }
    public decimal APlusRate { get; set; }
    public decimal BPlusRate { get; set; }
    public decimal BRate { get; set; }
    public decimal ClassMean { get; set; }
    public decimal GradeMean { get; set; }
    public decimal AvgRate { get; set; }
    public decimal APlusScore { get; set; }
    public decimal BPlusScore { get; set; }
    public decimal BScore { get; set; }
    public decimal AvgScore { get; set; }
    public decimal Total => APlusScore + BPlusScore + BScore + AvgScore;
    public int Rank { get; set; }
    public int RankCount { get; set; }
}

/// <summary>某班全部科目的得分汇总（班级总分榜）。</summary>
public class ClassAchieve
{
    public string ClassKey { get; set; } = "";
    public decimal APlusScore { get; set; }
    public decimal BPlusScore { get; set; }
    public decimal BScore { get; set; }
    public decimal AvgScore { get; set; }
    public decimal Total => APlusScore + BPlusScore + BScore + AvgScore;
    public int Rank { get; set; }
    public int RankCount { get; set; }
}

/// <summary>
/// 等级达标率排位计算（v1.5）。
/// <para>口径：达标率 = 达到该等级线及以上的人数 ÷ 该档目标人数（单科等级线，累计口径，与明细表一致）。目标为空时按系统锚点折算。</para>
/// <para>得分：A+ = 权重×达标率、B+ = 权重×达标率、B = 权重×达标率、平均分 = 权重×min(班均分÷全级均分, 1)；达标可超 100%，但单项封顶即权重本身。</para>
/// <para>班级总分 = 该班各科目四项得分累加；班级榜与每科榜各自按总分降序排位（同分并列）。</para>
/// </summary>
public static class GradeRanking
{
    public static List<SubjectAchieve> ComputeSubjects(GradeBook book, GradeExam exam,
        IEnumerable<string> classes, IEnumerable<string> subjects, bool zeroAs, RankWeights? weights = null)
    {
        weights ??= new RankWeights();
        var res = new List<SubjectAchieve>();
        if (book == null || exam == null) return res;
        var clsSet = classes.ToHashSet(StringComparer.Ordinal);
        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
            && clsSet.Contains(s.ClassKey)).ToList();

        foreach (var subj in subjects)
        {
            var ss = sheets.Where(s => s.Subject == subj).ToList();
            if (ss.Count == 0) continue;
            // 全级均分：该科所有可见班实考行合并
            var gradeVals = ss.SelectMany(s => Attended(s, zeroAs).Select(r => r.Score!.Value)).ToList();
            decimal gradeMean = gradeVals.Count > 0 ? gradeVals.Average() : 0m;

            foreach (var sh in ss)
            {
                var att = Attended(sh, zeroAs);
                if (att.Count == 0) continue;
                // 累计达标人数：band 序号 0(A+) / 2(B+) / 3(B)，含更优档
                int aPlus = 0, bPlus = 0, bCnt = 0;
                foreach (var r in att)
                {
                    string band = GradeCalculator.RowBand(sh, r);
                    int i = Array.IndexOf(GradeConst.BandOrder, band);
                    if (i < 0) continue;
                    if (i <= 0) aPlus++;
                    if (i <= 2) bPlus++;
                    if (i <= 3) bCnt++;
                }
                // v1.5 更正：达标率 = 达标人数 ÷ 目标人数（不是实考人数）。
                // 目标取该科 Band.TargetCount（累计口径）；未设目标时按系统锚点折算，避免除零。
                var fallbackTargets = GradeCalculator.TargetCounts(att.Count, book.Settings.CoverAnchors);
                int targetOf(int bandIndex) => sh.Bands.FirstOrDefault(b => b.Name == GradeConst.BandOrder[bandIndex])?.TargetCount
                    ?? fallbackTargets[bandIndex];
                int aTarget = targetOf(0), bpTarget = targetOf(2), bTarget = targetOf(3);
                decimal classMean = att.Average(r => r.Score!.Value);
                decimal aRate = aTarget > 0 ? (decimal)aPlus / aTarget : 0m;
                decimal bpRate = bpTarget > 0 ? (decimal)bPlus / bpTarget : 0m;
                decimal bRate = bTarget > 0 ? (decimal)bCnt / bTarget : 0m;
                decimal avgRate = gradeMean > 0 ? classMean / gradeMean : 0m;
                if (avgRate < 0) avgRate = 0m;

                res.Add(new SubjectAchieve
                {
                    ClassKey = sh.ClassKey, Subject = subj, Attended = att.Count,
                    APlusCount = aPlus, BPlusCount = bPlus, BCount = bCnt,
                    APlusTarget = aTarget, BPlusTarget = bpTarget, BTarget = bTarget,
                    APlusRate = aRate, BPlusRate = bpRate, BRate = bRate,
                    ClassMean = classMean, GradeMean = gradeMean, AvgRate = avgRate,
                    APlusScore = Capped(aRate, weights.APlus),
                    BPlusScore = Capped(bpRate, weights.BPlus),
                    BScore = Capped(bRate, weights.B),
                    AvgScore = Capped(avgRate, weights.Average)
                });
            }
        }
        // v1.5：每科明细排名 = 同科各班之间比（同分并列），不是把全部科目混在一起排
        foreach (var g in res.GroupBy(x => x.Subject, StringComparer.Ordinal))
        {
            var group = g.ToList();
            AssignRank(group, x => x.Total, x => x.ClassKey, (x, r, c) => { x.Rank = r; x.RankCount = c; });
        }
        return res;
    }

    public static List<ClassAchieve> ComputeClasses(IEnumerable<SubjectAchieve> subjects)
    {
        var res = new List<ClassAchieve>();
        foreach (var g in subjects.GroupBy(x => x.ClassKey, StringComparer.Ordinal))
            res.Add(new ClassAchieve
            {
                ClassKey = g.Key,
                APlusScore = g.Sum(x => x.APlusScore),
                BPlusScore = g.Sum(x => x.BPlusScore),
                BScore = g.Sum(x => x.BScore),
                AvgScore = g.Sum(x => x.AvgScore)
            });
        AssignRank(res, x => x.Total, x => x.ClassKey, (x, r, c) => { x.Rank = r; x.RankCount = c; });
        return res;
    }

    /// <summary>
    /// 单科横向对比「本班在年级排位」的备选口径：按班级均分降序排（同分并列，1,2,2,4）。
    /// <para>默认口径（等级得分）直接用 <see cref="SubjectAchieve.Rank"/>（= 每科得分明细榜同口径）；
    /// 本方法只给「按平均分」选项用。</para>
    /// </summary>
    public static (int Rank, int Count) RankByMean(IEnumerable<SubjectAchieve> perSubj, string subject, string classKey)
    {
        var list = perSubj.Where(x => x.Subject == subject).ToList();
        var me = list.FirstOrDefault(x => x.ClassKey == classKey);
        if (me == null) return (0, list.Count);
        int rank = 1 + list.Count(x => x.ClassMean > me.ClassMean);
        return (rank, list.Count);
    }

    /// <summary>
    /// 某科的全年级达标汇总（单科横向对比用）：分子 = 各班达标人数之和，分母 = 各班目标人数之和，
    /// 再按权重算四项得分（封顶同班级口径）。与"各班达标率的平均"不同，这是全级整体口径。
    /// </summary>
    public static SubjectAchieve? ComputeSubjectSummary(IEnumerable<SubjectAchieve> perSubj, string subject)
    {
        var list = perSubj.Where(x => x.Subject == subject).ToList();
        if (list.Count == 0) return null;
        int ap = list.Sum(x => x.APlusCount), bp = list.Sum(x => x.BPlusCount), b = list.Sum(x => x.BCount);
        int apt = list.Sum(x => x.APlusTarget), bpt = list.Sum(x => x.BPlusTarget), bt = list.Sum(x => x.BTarget);
        // 年级均分取各班实考加权平均（按实考人数加权，与全级合并行一致）
        int n = list.Sum(x => x.Attended);
        decimal gmean = n > 0 ? list.Sum(x => x.ClassMean * x.Attended) / n : 0m;
        return new SubjectAchieve
        {
            Subject = subject, ClassKey = "全年级", Attended = n,
            APlusCount = ap, BPlusCount = bp, BCount = b,
            APlusTarget = apt, BPlusTarget = bpt, BTarget = bt,
            APlusRate = apt > 0 ? (decimal)ap / apt : 0m,
            BPlusRate = bpt > 0 ? (decimal)bp / bpt : 0m,
            BRate = bt > 0 ? (decimal)b / bt : 0m,
            ClassMean = gmean, GradeMean = gmean, AvgRate = 1m
        };
    }

    /// <summary>竞争排名：同分并列（1, 2, 2, 4）。</summary>
    static void AssignRank<T>(List<T> list, Func<T, decimal> score, Func<T, string> tieKey, Action<T, int, int> set)
    {
        var ordered = list.OrderByDescending(score).ThenBy(tieKey, StringComparer.Ordinal).ToList();
        decimal prev = decimal.MinValue;
        int rank = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            decimal cur = score(ordered[i]);
            if (i == 0 || cur != prev) rank = i + 1; // 同分并列（1, 2, 2, 4）
            prev = cur;
            set(ordered[i], rank, ordered.Count);
        }
    }

    static List<ScoreRow> Attended(ExamSheet sh, bool zeroAs)
        => sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null
            && (r.Score > 0 || (r.Score == 0 && zeroAs))).ToList();

    /// <summary>单项得分：权重 × 达标率，达标率 ≥ 1 时按权重封顶。</summary>
    public static decimal CappedScore(decimal rate, decimal weight) => Capped(rate, weight);

    static decimal Capped(decimal rate, decimal weight)
    {
        if (rate <= 0 || weight <= 0) return 0m;
        return rate >= 1m ? weight : weight * rate;
    }
}
