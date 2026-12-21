using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

public class CriticalStudent
{
    public string StudentId { get; set; } = "";
    public decimal Score { get; set; }
    public string Band { get; set; } = "";
    public string Group { get; set; } = "";
    public decimal Gap { get; set; }
}

/// <summary>成绩规则引擎：划线 / 目标 / 临界 / 合成总分 / 逐题统计（纯函数，无 IO）。</summary>
public static class GradeCalculator
{
    static decimal R25(decimal v) => Math.Round(v * 4m, MidpointRounding.AwayFromZero) / 4m;

    /// <summary>
    /// 目标人数（累计口径，v6 起）：A+~B = 达到该等级线及以上「至少 N 人」（锚点 10 / 35 / 60 / 80%，含上一档）；
    /// C = 低于 B 线「至多 N 人」（取 (100-前四档合计)%）。
    /// <para>例：50 人 × 10/25/25/20/20 → A+ 5 / A 18 / B+ 30 / B 40 / C ≤10（A 的 18 人里含 A+ 的 5 人）。</para>
    /// </summary>
    public static int[] TargetCounts(int actual, decimal[] anchors)
    {
        var res = new int[5];
        if (actual <= 0) return res;
        var a = anchors.Length >= 5 ? anchors : new decimal[] { 10, 25, 25, 20, 20 };
        int c1 = (int)Math.Round(actual * a[0] / 100m, MidpointRounding.AwayFromZero);
        int c2 = (int)Math.Round(actual * (a[0] + a[1]) / 100m, MidpointRounding.AwayFromZero);
        int c3 = (int)Math.Round(actual * (a[0] + a[1] + a[2]) / 100m, MidpointRounding.AwayFromZero);
        int c4 = (int)Math.Round(actual * (a[0] + a[1] + a[2] + a[3]) / 100m, MidpointRounding.AwayFromZero);
        c1 = Math.Clamp(c1, 0, actual); c2 = Math.Clamp(c2, c1, actual); c3 = Math.Clamp(c3, c2, actual); c4 = Math.Clamp(c4, c3, actual);
        res[0] = c1; res[1] = c2; res[2] = c3; res[3] = c4; res[4] = actual - c4;
        return res;
    }

    /// <summary>按实考分默认切线：累计 10 / 35 / 60 / 80%，B+ ≤ 75% 满分、B ≤ 60% 满分，C ≤ 20%。</summary>
    public static List<Band> DefaultBands(IReadOnlyList<decimal> scores, decimal fullScore, decimal[] anchors, decimal capBp = 0.75m, decimal capB = 0.60m)
    {
        var s = scores.Where(x => x > 0 || x == 0).OrderByDescending(x => x).ToList();
        int n = s.Count;
        var lines = new decimal[5];
        var a = anchors.Length >= 5 ? anchors : new decimal[] { 10, 25, 25, 20, 20 };
        decimal[] cum = { a[0], a[0] + a[1], a[0] + a[1] + a[2], a[0] + a[1] + a[2] + a[3] };
        for (int i = 0; i < 4; i++)
        {
            int pos = (int)Math.Round(n * cum[i] / 100m, MidpointRounding.AwayFromZero);
            if (n == 0) lines[i] = 0;
            else if (pos <= 0) lines[i] = fullScore;
            else if (pos >= n) lines[i] = s[^1];
            else lines[i] = s[pos - 1];
        }
        // 封顶：B+ 线 > 满分 75% → 取 75%；B 线 > 60% → 取 60%
        if (fullScore > 0)
        {
            lines[2] = Math.Min(lines[2], R25(fullScore * capBp));
            lines[3] = Math.Min(lines[3], R25(fullScore * capB));
        }
        // 单调
        for (int i = 1; i < 4; i++) if (lines[i] > lines[i - 1]) lines[i] = lines[i - 1];
        if (lines[3] < 0) lines[3] = 0;

        var list = new List<Band>();
        for (int i = 0; i < 4; i++)
            list.Add(new Band { Name = GradeConst.BandOrder[i], MinScore = R25(lines[i]), BandText = $"{GradeConst.BandOrder[i]} ≥ {lines[i]:0.##}", Direction = "ge" });
        list.Add(new Band { Name = "C", MinScore = 0, BandText = "C ≤ 其他", Direction = "le" });
        return list;
    }

    public static string BandOf(decimal score, IReadOnlyList<Band> bands)
    {
        foreach (var b in bands)
        {
            if (b.Name == "C") continue;
            if (score >= b.MinScore) return b.Name;
        }
        return "C";
    }

    /// <summary>一条成绩行的等级：导入版本优先（BandFromSource），否则按本切线。</summary>
    public static string RowBand(ExamSheet sheet, ScoreRow row)
    {
        if (row.Status != GradeConst.StatusOk || row.Score == null) return "";
        bool imported = sheet.BandSource.StartsWith("导入版本", StringComparison.Ordinal);
        if (imported && !string.IsNullOrWhiteSpace(row.BandFromSource)) return row.BandFromSource!;
        if (sheet.Bands.Count > 0) return BandOf(row.Score.Value, sheet.Bands);
        return row.BandFromSource ?? "";
    }

    /// <summary>
    /// 各等级「独占人数」（只算正好落在该档的学生，不含上一档）：A+~B 互斥、Σ = 有等级人数。
    /// 只用于内部换算 / 校验，不直接展示（展示用累计口径 <see cref="CountBands"/>）。
    /// </summary>
    public static int[] CountBandsExclusive(ExamSheet sheet)
    {
        var cnt = new int[5];
        foreach (var r in sheet.Rows)
        {
            var b = RowBand(sheet, r);
            int i = Array.IndexOf(GradeConst.BandOrder, b);
            if (i >= 0) cnt[i]++;
        }
        return cnt;
    }

    /// <summary>
    /// 各等级人数（累计口径，v1.3 起）：A+ = 达到 A+ 线及以上人数；A = 达到 A 线及以上人数（含 A+）；B+ / B 同理；
    /// C = 低于 B 线人数（其余）。
    /// <para>例：≥104 有 4 人、≥89 有 17 人 → A+ 4、A 17（不再扣掉 A+ 的 4 人变成 13）。</para>
    /// </summary>
    public static int[] CountBands(ExamSheet sheet)
    {
        var ex = CountBandsExclusive(sheet);
        var cnt = new int[5];
        cnt[0] = ex[0];
        cnt[1] = cnt[0] + ex[1];
        cnt[2] = cnt[1] + ex[2];
        cnt[3] = cnt[2] + ex[3];
        cnt[4] = ex[4];
        return cnt;
    }

    /// <summary>是否达标（累计口径）：A+~B 看「达到该线及以上人数 ≥ 目标」，C 看「低于 B 线人数 ≤ 上限」。</summary>
    public static bool IsAchieved(int bandIndex, int count, int target)
        => bandIndex == 4 ? count <= target : count >= target;

    /// <summary>
    /// 目标人数校验（累计口径）：非负；A+~B 的目标必须逐档不减（≥A+ 的人一定也 ≥A 线，所以 A 目标不能小于 A+ 目标）。
    /// 空值表示不设该档目标，遇到空值跳过与上一档的比较。返回空串 = 通过。
    /// </summary>
    public static string ValidateTargets(int?[]? targets)
    {
        if (targets == null) return "";
        for (int i = 0; i < targets.Length; i++)
            if (targets[i] != null && targets[i] < 0) return "目标人数不能是负数（不设可留空）。";
        int prev = -1; string prevName = "";
        for (int i = 0; i < targets.Length && i < 4; i++)
        {
            if (!targets[i].HasValue) continue;
            int cur = targets[i]!.Value;
            if (prev > cur)
                return $"目标人数按累计口径（达到该线及以上的人数）：{GradeConst.BandOrder[i]} 目标 {cur} 不能小于 {prevName} 目标 {prev}。";
            prev = cur; prevName = GradeConst.BandOrder[i];
        }
        return "";
    }

    /// <summary>临界生：冲级（线下 d 内）+ 守线（刚过线 d 内），一人一类。</summary>
    public static List<CriticalStudent> Critical(ExamSheet sheet, decimal? margin = null)
    {
        decimal d = margin ?? sheet.CriticalMargin;
        var list = new List<CriticalStudent>();
        if (d <= 0 || sheet.Bands.Count == 0) return list;
        var lines = new List<(string Name, decimal Min)>();
        foreach (var b in sheet.Bands)
            if (b.Name != "C") lines.Add((b.Name, b.MinScore));
        lines = lines.OrderByDescending(x => x.Min).ToList(); // A+ first

        foreach (var r in sheet.Rows)
        {
            if (r.Status != GradeConst.StatusOk || r.Score == null) continue;
            decimal sc = r.Score.Value;
            string band = RowBand(sheet, r);
            bool assigned = false;

            // 冲级：从低线到高线，最近的一条「上方线」
            foreach (var ln in lines.OrderBy(x => x.Min))
            {
                if (sc >= ln.Min - d && sc < ln.Min)
                {
                    list.Add(new CriticalStudent { StudentId = r.StudentId, Score = sc, Band = band, Group = "冲 " + ln.Name, Gap = ln.Min - sc });
                    assigned = true;
                    break;
                }
            }
            if (assigned) continue;
            // 守线：刚过线 d 内（且当前就在该档）
            foreach (var ln in lines)
            {
                if (sc >= ln.Min && sc <= ln.Min + d && band == ln.Name)
                {
                    list.Add(new CriticalStudent { StudentId = r.StudentId, Score = sc, Band = band, Group = "守线", Gap = sc - ln.Min });
                    break;
                }
            }
        }
        return list;
    }

    /// <summary>默认单科合成规则（英语含口语、物化含实验 10%）。</summary>
    public static List<SubjectRule> DefaultSubjectRules() => new()
    {
        new SubjectRule { Subject = "英语", FullScore = 120, IncludeOral = true, WrittenFull = 90, OralFull = 30, WrittenFullNote = "期中 95 + 25 / 中考 90 + 30" },
        new SubjectRule { Subject = "物理", FullScore = 100, IncludeExperiment = true, ExperimentFull = 10, ExperimentWeightOfSubject = 0.10m },
        new SubjectRule { Subject = "化学", FullScore = 100, IncludeExperiment = true, ExperimentFull = 10, ExperimentWeightOfSubject = 0.10m },
    };

    /// <summary>默认三张合成总分规则（中考 600 分口径）。</summary>
    public static List<CompositeRule> DefaultCompositeRules() => new()
    {
        new CompositeRule { Key = GradeConst.CompA, Name = "总分A", FullScore = 600, Weights = new Dictionary<string, decimal> { ["语文"] = 1, ["数学"] = 1, ["英语"] = 1, ["体育"] = 1, ["物理"] = 1, ["化学"] = 0.9m } },
        new CompositeRule { Key = GradeConst.CompB, Name = "总分B", FullScore = 600, Weights = new Dictionary<string, decimal> { ["语文"] = 1, ["数学"] = 1, ["英语"] = 1, ["体育"] = 1, ["历史"] = 1, ["道法"] = 0.9m } },
        new CompositeRule { Key = GradeConst.CompRaw, Name = "总分", FullScore = 0, Weights = new Dictionary<string, decimal>() },
    };

    /// <summary>
    /// 查某条合成总分的等级（v1.2f）：用这场考试导入的 总分A / 总分B / 总分 等级线（<see cref="GradeExam.TotalBands"/>）。
    /// 没导入该总分线或分数为空 → 返回空串。
    /// </summary>
    public static string TotalBandOf(GradeExam? exam, string key, decimal? score)
    {
        if (exam?.TotalBands == null || score == null) return "";
        var tb = exam.TotalBands.FirstOrDefault(x => x.Key == key);
        if (tb?.Bands == null || tb.Bands.Count == 0) return "";
        foreach (var b in tb.Bands.Where(b => b.Direction == "ge").OrderByDescending(b => b.MinScore))
            if (score.Value >= b.MinScore) return b.Name;
        return tb.Bands.Any(b => b.Name == "C") ? "C" : "";
    }

    /// <summary>
    /// 合成总分：按权重从各科成绩单派生。返回每个学生的三张总分（未开课科目排除并标 Partial；缺考/未录 → 该项 null + Missing）。
    /// </summary>
    public static List<ExamTotal> ComputeTotals(GradeBook book, GradeExam exam, string classKey)
    {
        var settings = book.Settings;
        var rules = settings.CompositeRules != null && settings.CompositeRules.Count > 0 ? settings.CompositeRules : DefaultCompositeRules();
        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.ClassKey == classKey && s.Kind == GradeConst.KindSubject).ToList();
        var bySubject = sheets.GroupBy(s => s.Subject).ToDictionary(g => g.Key, g => g.First());
        var studentIds = sheets.SelectMany(s => s.Rows.Select(r => r.StudentId)).Distinct().ToList();
        var result = new List<ExamTotal>();

        foreach (var sid in studentIds)
        {
            var t = new ExamTotal { ExamId = exam.Id, ClassKey = classKey, StudentId = sid };
            foreach (var rule in rules)
            {
                decimal sum = 0; bool hasAny = false; bool missing = false;
                var missingNames = new List<string>();
                var weights = rule.Weights ?? new Dictionary<string, decimal>();
                // Raw（权重表为空）：所有已开单科，各 1
                var use = weights.Count == 0
                    ? bySubject.Keys.Select(k => new KeyValuePair<string, decimal>(k, 1m)).ToList()
                    : weights.ToList();
                foreach (var kv in use)
                {
                    if (!bySubject.TryGetValue(kv.Key, out var src))
                    {
                        // 权重里有、但本班没有这一科的成绩单 → 未开课：不算缺，但标 Partial + Missing
                        if (weights.Count > 0 && !t.Missing.Contains(kv.Key)) t.Missing.Add(kv.Key);
                        continue;
                    }
                    var row = src.Rows.FirstOrDefault(r => r.StudentId == sid);
                    if (row == null || row.Status != GradeConst.StatusOk || row.Score == null)
                    {
                        if (row != null && row.Status == GradeConst.StatusExempt) continue; // 免考：不算缺
                        missing = true;
                        missingNames.Add(kv.Key);
                        continue;
                    }
                    sum += row.Score.Value * kv.Value;
                    hasAny = true;
                }
                decimal? val = (!missing && hasAny) ? Math.Round(sum, 0, MidpointRounding.AwayFromZero) : null;
                foreach (var n in missingNames)
                    if (!t.Missing.Contains(n)) t.Missing.Add(n);
                switch (rule.Key)
                {
                    case GradeConst.CompA: t.TotalA = val; break;
                    case GradeConst.CompB: t.TotalB = val; break;
                    default: t.TotalRaw = val; break;
                }
                if (t.Missing.Count > 0) t.Partial = true;
            }
            result.Add(t);
        }
        return result;
    }

    /// <summary>单科合成：英语（笔试 + 口语）/ 物化（笔试×90% + 实验），其余直取。</summary>
    public static decimal? ComposeSubjectScore(ScoreRow row, SubjectRule? rule)
    {
        if (row.Parts == null || row.Parts.Count == 0) return row.Score;
        if (rule != null && rule.IncludeOral && row.Parts.TryGetValue("笔试", out var w))
        {
            if (row.Parts.TryGetValue("口语", out var o)) return w + o;
            row.MissingParts ??= new List<string>();
            if (!row.MissingParts.Contains("口语")) row.MissingParts.Add("口语");
            return row.Score ?? w;
        }
        if (rule != null && rule.IncludeExperiment && row.Parts.TryGetValue("笔试", out var ew))
        {
            if (row.Parts.TryGetValue("实验", out var ex))
                return Math.Round(ew * (1 - rule.ExperimentWeightOfSubject) + ex, 4, MidpointRounding.AwayFromZero);
            row.MissingParts ??= new List<string>();
            if (!row.MissingParts.Contains("实验")) row.MissingParts.Add("实验");
            return row.Score ?? ew;
        }
        return row.Score;
    }

    // ───────────── 逐题统计 ─────────────

    /// <summary>计算年级 + 各班级的逐题统计（写入 book.ItemStats）。</summary>
    public static List<ItemStats> ComputeItemStats(GradeBook book, GradeExam exam, ExamItemSet set, ItemScoreMatrix matrix, string updatedAt)
    {
        var result = new List<ItemStats>();
        var students = book.Students.ToDictionary(s => s.Id, s => s);
        var full = set.Items.ToDictionary(i => i.Code, i => i.FullScore);

        // 各班该科实考成绩（作为分组 / 及格线参照）
        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Subject == set.Subject && s.Kind == GradeConst.KindSubject).ToList();
        var totals = new Dictionary<string, decimal>();
        var classOf = new Dictionary<string, string>();
        foreach (var sh in sheets)
        {
            foreach (var r in sh.Rows)
            {
                if (r.Status == GradeConst.StatusOk && r.Score != null)
                {
                    totals[r.StudentId] = r.Score.Value;
                    classOf[r.StudentId] = sh.ClassKey;
                }
            }
        }
        decimal fullScore = sheets.FirstOrDefault()?.FullScore ?? set.FullScore;
        if (fullScore <= 0) fullScore = set.FullScore;

        bool zeroCounts = book.Settings.CountZeroAsAttended;
        result.Add(BuildStats(set, matrix, totals, classOf, null, "年级", "", fullScore, updatedAt, zeroCounts));
        foreach (var ck in classOf.Values.Distinct().OrderBy(x => x))
        {
            result.Add(BuildStats(set, matrix, totals, classOf, ck, "班级", ck, fullScore, updatedAt, zeroCounts));
        }
        foreach (var st in result) { st.ExamId = exam.Id; st.Subject = set.Subject; }
        return result;
    }

    static ItemStats BuildStats(ExamItemSet set, ItemScoreMatrix matrix, Dictionary<string, decimal> totals,
        Dictionary<string, string> classOf, string? onlyClass, string scope, string classKey, decimal fullScore, string updatedAt,
        bool zeroCounts)
    {
        var sids = matrix.Rows.Keys.Where(id => totals.ContainsKey(id) && (onlyClass == null || (classOf.TryGetValue(id, out var ck) && ck == onlyClass))).ToList();
        var st = new ItemStats { Scope = scope, ClassKey = classKey, UpdatedAt = updatedAt, FullScore = (double)fullScore };

        // 实考：分数 > 0，或 0 分且 CountZeroAsAttended
        sids = sids.Where(id => totals.TryGetValue(id, out var sc) && (sc > 0 || zeroCounts)).ToList();
        st.N = sids.Count;
        if (sids.Count == 0) return st;
        var scores = sids.Select(id => totals[id]).ToList();
        st.Mean = Math.Round((double)scores.Average(), 4);
        decimal passLine = fullScore * 0.60m;
        st.PassRate = Math.Round(scores.Count(x => x >= passLine) * 100.0 / Math.Max(1, scores.Count), 2);

        int k = (int)Math.Round(sids.Count * 0.27, MidpointRounding.AwayFromZero);
        var sortedDesc = sids.OrderByDescending(id => totals[id]).ToList();
        var top = sortedDesc.Take(k).ToHashSet();
        var bottom = sortedDesc.Skip(Math.Max(0, sortedDesc.Count - k)).ToHashSet();
        var cohort = sids.Where(id => Math.Abs(totals[id] - passLine) <= 4m).ToList();
        var passed = sids.Where(id => totals[id] >= passLine).ToList();

        for (int i = 0; i < set.Items.Count; i++)
        {
            var def = set.Items[i];
            var row = new ItemStatRow { Code = def.Code, Label = string.IsNullOrEmpty(def.Label) ? def.Code : def.Label, Type = def.Type, FullScore = def.FullScore, GroupSize = def.GroupSize };
            var vals = new List<(decimal item, decimal total)>();
            int zero = 0, absent = 0;
            foreach (var id in sids)
            {
                var arr = matrix.Rows[id];
                decimal? v = i < arr.Count ? arr[i] : null;
                if (v == null) { absent++; continue; }
                if (v.Value == 0) zero++;
                vals.Add((v.Value, totals[id]));
            }
            row.N = vals.Count;
            row.AbsentRate = Math.Round(absent * 100.0 / Math.Max(1, sids.Count), 2);
            row.BlankRate = 0;
            if (vals.Count == 0 || def.FullScore <= 0)
            {
                st.Items.Add(row);
                continue;
            }
            row.Mean = Math.Round((double)vals.Average(x => x.item), 4);
            row.P = Math.Round(row.Mean / (double)def.FullScore * 100.0, 2);
            row.ZeroRate = Math.Round(zero * 100.0 / vals.Count, 2);

            if (scope == "年级")
            {
                // 区分度 D：前 27% − 后 27%
                if (k > 0)
                {
                    double RateOf(HashSet<string> grp)
                    {
                        var vv = new List<decimal>();
                        for (int j = 0; j < sids.Count; j++)
                        {
                            var id = sids[j];
                            if (!grp.Contains(id)) continue;
                            var arr = matrix.Rows[id];
                            if (i < arr.Count && arr[i] != null) vv.Add(arr[i]!.Value);
                        }
                        return vv.Count == 0 ? 0 : vv.Average(x => (double)x) / (double)def.FullScore * 100.0;
                    }
                    row.D = Math.Round(RateOf(top) - RateOf(bottom), 2);
                }
                // Pearson r（题分 vs 总分）
                if (vals.Count >= 30)
                {
                    double mx = vals.Average(x => (double)x.item), my = vals.Average(x => (double)x.total);
                    double sxy = 0, sxx = 0, syy = 0;
                    foreach (var v in vals) { double dx = (double)v.item - mx, dy = (double)v.total - my; sxy += dx * dy; sxx += dx * dx; syy += dy * dy; }
                    row.R = (sxx <= 0 || syy <= 0) ? 0 : Math.Round(sxy / Math.Sqrt(sxx * syy), 3);
                }
            }
            // 临界段对比（仅年级口径；班级 n≈50 不出）
            if (scope == "年级" && cohort.Count >= 5 && passed.Count >= 5)
            {
                double Crate(List<string> ids)
                {
                    var vv = new List<decimal>();
                    foreach (var id in ids)
                    {
                        var arr = matrix.Rows[id];
                        if (i < arr.Count && arr[i] != null) vv.Add(arr[i]!.Value);
                    }
                    return vv.Count == 0 ? 0 : vv.Average(x => (double)x) / (double)def.FullScore * 100.0;
                }
                row.CohortN = cohort.Count;
                row.CohortP = Math.Round(Crate(cohort), 2);
                row.CohortGap = Math.Round(row.CohortP.Value - Crate(passed), 2);
            }
            st.Items.Add(row);
        }
        return st;
    }

    // ───────────── 口径变更后的重算（设置弹窗 / 重新计算） ─────────────

    /// <summary>目标人数是否来自导入（起点指标等）——是则重算默认线时不能覆盖。</summary>
    public static bool TargetsImported(ExamSheet sh)
        => !string.IsNullOrWhiteSpace(sh.TargetSource) && sh.TargetSource != GradeConst.TargetSourceDefault;

    /// <summary>
    /// 换一套等级线：默认目标人数用 <paramref name="defaults"/>；若该成绩单的目标来自导入（起点指标），保留原目标值。
    /// </summary>
    public static void ApplyBands(ExamSheet sh, List<Band> bands, int[]? defaults)
    {
        Dictionary<string, int?>? old = null;
        if (TargetsImported(sh) && sh.Bands.Count > 0)
        {
            old = new Dictionary<string, int?>();
            foreach (var b in sh.Bands) if (!old.ContainsKey(b.Name)) old[b.Name] = b.TargetCount;
        }
        for (int i = 0; i < bands.Count; i++)
        {
            int? t = defaults != null && i < defaults.Length ? defaults[i] : null;
            if (old != null && old.TryGetValue(bands[i].Name, out var ot) && ot.HasValue) t = ot;
            bands[i].TargetCount = t;
        }
        sh.Bands = bands;
    }

    /// <summary>按当前设置重算某场各科成绩单的默认线 / 目标 / 临界幅度（「导入表」的线保留不重算；导入的目标人数也保留）。</summary>
    public static void RecalcBands(GradeBook book, GradeExam exam)
    {
        var st = book.Settings;
        foreach (var sh in book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject))
        {
            sh.CriticalMargin = st.CriticalMargin;
            sh.ZeroCounts = st.CountZeroAsAttended;
            // 导入表 / 手填的线都保留：前者来自学校线表，后者是老师在「等级分与目标…」里手改的（手改以手改为准）
            if (sh.BandSource == GradeConst.BandSourceTable || sh.BandSource == GradeConst.BandSourceManual) continue;
            var scs = sh.Rows.Where(x => x.Status == GradeConst.StatusOk && x.Score != null && x.Score > 0).Select(x => x.Score!.Value).ToList();
            if (scs.Count == 0) continue;
            var bands = DefaultBands(scs, sh.FullScore, st.CoverAnchors, st.CapBPlus, st.CapB);
            var actual = sh.Rows.Count(x => x.Status == GradeConst.StatusOk && (x.Score > 0 || (x.Score == 0 && st.CountZeroAsAttended)));
            ApplyBands(sh, bands, TargetCounts(actual, st.CoverAnchors));
        }
    }

    /// <summary>按当前设置重算全部逐题统计（重读 items/&lt;id&gt;.json 矩阵）。</summary>
    public static void RecomputeAllItemStats(GradeBook book)
    {
        foreach (var set in book.ItemSets.ToList())
        {
            var exam = book.Exams.FirstOrDefault(e => e.Id == set.ExamId);
            if (exam == null) continue;
            var mx = GradeStore.LoadMatrix(set.Id);
            if (mx == null) continue;
            book.ItemStats.RemoveAll(s => s.ExamId == set.ExamId && s.Subject == set.Subject);
            book.ItemStats.AddRange(ComputeItemStats(book, exam, set, mx, DateTime.Now.ToString("yyyy-MM-dd HH:mm")));
        }
    }

    // ───────────── 组列补录子题分（v0.7 拍板） ─────────────

    /// <summary>
    /// 给某学生的题组（如 一.11-15）补录子题分：长度 = GroupSize，且 Σ子题 = 组得分 才保存（写入矩阵 SubRows）。
    /// 子题默认只作个人失分画像参考，不参与题号排名；不传则组级保持不变。
    /// </summary>
    public static bool SetSubScores(GradeBook book, ExamItemSet set, ItemScoreMatrix matrix, string studentId, string groupCode,
        List<decimal?> subScores, out string message)
    {
        message = "";
        var def = set.Items.FirstOrDefault(i => i.Code == groupCode);
        if (def == null) { message = "题号不存在"; return false; }
        if (def.Type != "ItemGroup" || def.GroupSize <= 0) { message = $"{groupCode} 不是题组列，无需补录子题"; return false; }
        if (subScores.Count != def.GroupSize) { message = $"子题数量应为 {def.GroupSize}，实际 {subScores.Count}"; return false; }
        if (!matrix.Rows.TryGetValue(studentId, out var arr)) { message = "该生没有逐题得分"; return false; }
        int idx = matrix.Items.IndexOf(groupCode);
        if (idx < 0 || idx >= arr.Count) { message = "矩阵列序与题目元数据不一致"; return false; }
        decimal groupScore = arr[idx] ?? 0m;
        decimal subSum = subScores.Sum(x => x ?? 0m);
        if (Math.Abs(subSum - groupScore) > 0.01m)
        {
            message = $"Σ子题 {subSum:0.##} ≠ 组得分 {groupScore:0.##}（不保存）";
            return false;
        }
        matrix.SubRows ??= new Dictionary<string, Dictionary<string, List<decimal?>>>();
        if (!matrix.SubRows.TryGetValue(studentId, out var map)) { map = new Dictionary<string, List<decimal?>>(); matrix.SubRows[studentId] = map; }
        map[groupCode] = new List<decimal?>(subScores);
        message = $"已保存 {groupCode} 的 {subScores.Count} 个子题分（Σ {subSum:0.##}）";
        return true;
    }
    // ───────────── 图 05 · 等级分与目标（手填线 / 目标，带封顶校验） ─────────────

    static List<Band> BuildManualBands(decimal[] upperLines, int?[] targets)
    {
        var list = new List<Band>();
        for (int i = 0; i < 4; i++)
            list.Add(new Band
            {
                Name = GradeConst.BandOrder[i], MinScore = upperLines[i],
                BandText = $"{GradeConst.BandOrder[i]} ≥ {upperLines[i]:0.##}", Direction = "ge",
                TargetCount = targets != null && i < targets.Length ? targets[i] : null
            });
        decimal cLine = upperLines[3] >= 1m ? upperLines[3] - 1m : 0m;
        list.Add(new Band
        {
            Name = "C", MinScore = 0, Direction = "le",
            BandText = upperLines[3] >= 1m ? $"C ≤ {cLine:0.##}" : "C ≤ 其他",
            TargetCount = targets != null && targets.Length > 4 ? targets[4] : null
        });
        return list;
    }

    static string ValidateManual(decimal fullScore, decimal[] upperLines, int?[] targets, decimal margin)
    {
        if (fullScore <= 0) return "满分必须大于 0。";
        if (upperLines == null || upperLines.Length != 4) return "需要 A+ / A / B+ / B 四条等级分下限。";
        if (targets == null || targets.Length != 5) return "需要 5 个目标人数（可留空）。";
        if (margin < 0 || margin > 60) return "临界幅度请填 0–60 的数字。";
        for (int i = 0; i < 4; i++)
            if (upperLines[i] < 0 || upperLines[i] > fullScore) return $"{GradeConst.BandOrder[i]} 线要在 0–{fullScore:0.##} 之间。";
        for (int i = 0; i < 3; i++)
            if (upperLines[i] <= upperLines[i + 1]) return "等级分下限要从高到低：A+ > A > B+ > B。";
        var tErr = ValidateTargets(targets);
        if (tErr.Length > 0) return tErr;
        return "";
    }

    /// <summary>
    /// 图 05「保存并重算临界生」：把老师手填的等级线（A+/A/B+/B 下限）与目标人数写进成绩单。
    /// <para>★ 封顶校验：B+ 线超过 满分 × CapBPlus（默认 75%）、B 线超过 满分 × CapB（默认 60%）时按封顶值保存并返回提示；
    /// 写后 <see cref="ExamSheet.BandSource"/> 标「手填」，目标改过则 <see cref="ExamSheet.TargetSource"/> 标「手填」（重算不覆盖）；未改的目标来源保持原值。</para>
    /// </summary>
    public static List<string> SetManualBands(GradeBook book, ExamSheet sh, decimal[] upperLines, int?[] targets, decimal margin,
        out bool bandsChanged, out bool targetsChanged, out string error)
    {
        var warnings = new List<string>();
        bandsChanged = targetsChanged = false;
        error = ValidateManual(sh.FullScore, upperLines, targets, margin);
        if (error.Length > 0) return warnings;
        var lines = (decimal[])upperLines.Clone();
        decimal full = sh.FullScore;
        decimal capP = R25(full * (book?.Settings?.CapBPlus ?? 0.75m));
        decimal capB = R25(full * (book?.Settings?.CapB ?? 0.60m));
        if (lines[2] > capP)
        {
            warnings.Add($"B+ 线 {lines[2]:0.##} 超过封顶 {capP:0.##}（满分 {full:0.##} × {(book?.Settings?.CapBPlus ?? 0.75m) * 100:0.#}%），已按封顶值保存。");
            lines[2] = capP;
        }
        if (lines[3] > capB)
        {
            warnings.Add($"B 线 {lines[3]:0.##} 超过封顶 {capB:0.##}（满分 {full:0.##} × {(book?.Settings?.CapB ?? 0.60m) * 100:0.#}%），已按封顶值保存。");
            lines[3] = capB;
        }
        if (lines[2] <= lines[3])
        {
            error = "封顶后 B+ 线必须仍高于 B 线，请调低 B 线或调高 B+ 线。";
            return warnings;
        }

        var old = sh.Bands ?? new List<Band>();
        for (int i = 0; i < 4; i++)
            if (i >= old.Count || old[i].MinScore != lines[i]) bandsChanged = true;
        if (old.Count != 5) bandsChanged = true;
        for (int i = 0; i < 5; i++)
        {
            int? ot = i < old.Count ? old[i].TargetCount : null;
            if (ot != targets[i]) targetsChanged = true;
        }
        if (sh.CriticalMargin != margin) bandsChanged = true;

        var nb = BuildManualBands(lines, targets);
        sh.Bands = nb;
        sh.CriticalMargin = margin;
        if (bandsChanged)
        {
            sh.BandSource = GradeConst.BandSourceManual;
            sh.BandVersion = "";
            sh.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        }
        if (targetsChanged) sh.TargetSource = "手填";
        return warnings;
    }

    /// <summary>
    /// 图 05 实时预览：用「正在编辑的线 + 临界幅度」算当前实有（累计口径）与临界生（不改成绩单）。
    /// 预览强制按本机线算等级（忽略导入版本的 BandFromSource）。
    /// </summary>
    public static void PreviewBands(ExamSheet sh, decimal[] upperLines, decimal margin, int?[]? targets,
        out int[] counts, out List<CriticalStudent> crit, out string error)
    {
        counts = new int[5];
        crit = new List<CriticalStudent>();
        error = ValidateManual(sh.FullScore, upperLines, targets ?? new int?[5], margin);
        if (error.Length > 0) return;
        var temp = new ExamSheet
        {
            Rows = sh.Rows, FullScore = sh.FullScore, BandSource = GradeConst.BandSourceManual,
            Bands = BuildManualBands((decimal[])upperLines.Clone(), targets), CriticalMargin = margin
        };
        counts = CountBands(temp);
        crit = Critical(temp);
    }

    /// <summary>
    /// v1.4「较上次 / 名次进步」的匹配键：稳定身份优先 → 姓名+考号 → 同班唯一姓名。
    /// 八年级考号改流水号后，旧版只按姓名+考号会找不到上次成绩；StableId 兜底后即可对上。
    /// </summary>
    public static IEnumerable<string> PrevMatchKeys(GradeStudent stu, bool nameIsUnique = false)
    {
        if (stu == null) yield break;
        string sid = stu.StableId ?? "";
        if (sid.Length > 0) yield return "S:" + sid;
        yield return "N:" + (stu.Name ?? "") + "|" + (stu.ExamNo ?? "");
        if (nameIsUnique && (stu.Name ?? "").Length > 0) yield return "N2:" + stu.Name;
    }

}
