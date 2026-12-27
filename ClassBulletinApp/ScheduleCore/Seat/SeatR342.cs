using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ScheduleCore.Models;

namespace ScheduleCore.Seat;

/// <summary>
/// r342：记录保留范围（自然周 / 自然月 / 一学期界）与导出、以及按方式（全班 / 按小组 / 按层次）+ 加权系数的随机抽人。
/// 纯函数集中在这里，界面只做薄封装，便于诊断断言。
/// </summary>
public static class SeatR342
{
    public const int KeepDaysFallback = 140;   // 未设置学期开始日时的回退：140 天
    public const double MinWeight = 0.1, MaxWeight = 10;

    // =====================================================================
    // 时间范围：自然周（周一~周日）/ 自然月（1 日~月末）/ 学期界
    // =====================================================================
    public static (DateTime From, DateTime To) NaturalWeek(DateTime today)
    {
        var d = today.Date;
        int off = ((int)d.DayOfWeek + 6) % 7;   // 周一 = 0
        var mon = d.AddDays(-off);
        return (mon, mon.AddDays(6));
    }

    public static (DateTime From, DateTime To) NaturalMonth(DateTime today)
    {
        var d = today.Date;
        var first = new DateTime(d.Year, d.Month, 1);
        return (first, first.AddMonths(1).AddDays(-1));
    }

    /// <summary>一学期界：SemesterStartMonday 的 00:00；未设置 / 无法解析时回退今天往前 140 天。</summary>
    public static DateTime SemesterCutoff(string? semesterStartMonday, DateTime? today = null)
    {
        var t = (today ?? DateTime.Today).Date;
        if (!string.IsNullOrWhiteSpace(semesterStartMonday)
            && DateTime.TryParse(semesterStartMonday, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d.Date;
        return t.AddDays(-KeepDaysFallback);
    }

    /// <summary>把范围键换算成闭区间；"week"/"month" 取自然周 / 自然月，"all" 取全部。</summary>
    public static (DateTime From, DateTime To) RangeOf(string range, DateTime today)
    {
        return range switch
        {
            "week" => NaturalWeek(today),
            "month" => NaturalMonth(today),
            "all" => (DateTime.MinValue, DateTime.MaxValue),
            _ => (today.Date, today.Date)
        };
    }

    static bool SessionInRange(AttendanceSession s, DateTime from, DateTime to)
    {
        if (!DateTime.TryParse(s.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return false;
        return d.Date >= from.Date && d.Date <= to.Date;
    }

    // =====================================================================
    // 一学期保留：超期统计与物理清理（学期结束清理 = 物理删除，界面须先提醒导出）
    // =====================================================================
    public static List<AttendanceSession> OverdueSessions(AttendanceFile attendance, DateTime cutoff)
        => (attendance.Sessions ?? new List<AttendanceSession>())
            .Where(s => DateTime.TryParse(s.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Date < cutoff.Date)
            .ToList();

    public static List<ReviewEvent> OverdueReviews(ReviewsFile reviews, DateTime cutoff)
        => (reviews.Events ?? new List<ReviewEvent>()).Where(e => e.CreatedAt.Date < cutoff.Date).ToList();

    public static int PurgeAttendanceBefore(AttendanceFile attendance, DateTime cutoff)
    {
        var old = OverdueSessions(attendance, cutoff);
        if (old.Count == 0) return 0;
        attendance.Sessions.RemoveAll(s => old.Contains(s));
        return old.Count;
    }

    public static int PurgeReviewsBefore(ReviewsFile reviews, DateTime cutoff)
    {
        var old = OverdueReviews(reviews, cutoff);
        if (old.Count == 0) return 0;
        var set = old.ToHashSet();
        reviews.Events.RemoveAll(e => set.Contains(e));
        return old.Count;
    }

    /// <summary>同界清理随机抽人轮次（已结束且开始时间早于界）。</summary>
    public static int PurgeDrawBefore(DrawFile draw, DateTime cutoff)
    {
        var old = draw.Rounds.Where(r => r.EndedAt != null && r.StartedAt.Date < cutoff.Date).ToList();
        if (old.Count == 0) return 0;
        foreach (var r in old) draw.Rounds.Remove(r);
        return old.Count;
    }

    // =====================================================================
    // 范围导出（长表：每生每节一行 / 每条点评一行）
    // =====================================================================
    static string Csv(string? s)
    {
        string v = s ?? "";
        return v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r')
            ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string ExportAttendanceRangeCsv(SeatRoster roster, AttendanceFile attendance, DateTime from, DateTime to)
    {
        var sb = new StringBuilder();
        sb.AppendLine("日期,节次,科目,学号,姓名,状态,记录人,课表任课老师,是否手改");
        var sessions = (attendance.Sessions ?? new List<AttendanceSession>())
            .Where(s => SessionInRange(s, from, to))
            .OrderBy(s => s.Date, StringComparer.Ordinal).ThenBy(s => s.Period).ToList();
        foreach (var s in sessions)
        {
            foreach (var st in roster.ActiveStudents)
            {
                s.Records.TryGetValue(st.StudentId, out var rec);
                sb.AppendLine(string.Join(",",
                    Csv(s.Date), Csv(s.Period.ToString(CultureInfo.InvariantCulture)), Csv(s.Subject),
                    Csv(st.StudentNo), Csv(st.Name), Csv(SeatService.StatusText(rec?.Status ?? "present")),
                    Csv(s.CurrentRecorder.Display), Csv(s.RecorderDefault.TimetableTeacher),
                    Csv(s.RecorderManual != null ? "是" : "否")));
            }
        }
        return sb.ToString();
    }

    public static string ExportReviewsRangeCsv(SeatRoster roster, ReviewsFile reviews, DateTime from, DateTime to,
        ScheduleFile? schedule = null, IEnumerable<LessonOverride>? overrides = null, string? semesterStartMonday = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("学号,姓名,点评类型,标签,内容,记录人,课表任课老师,是否手改,时间");
        foreach (var e in (reviews.Events ?? new List<ReviewEvent>())
                     .Where(e => !e.Revoked && e.CreatedAt.Date >= from.Date && e.CreatedAt.Date <= to.Date)
                     .OrderBy(e => e.CreatedAt))
        {
            string timetable = "";
            if (e.SessionKey.Contains('|'))
            {
                var parts = e.SessionKey.Split('|');
                if (parts.Length == 2 && int.TryParse(parts[1], out int period) && DateTime.TryParse(parts[0], out var d))
                    timetable = SeatService.ResolveRecorder(d, period, roster.ClassName, schedule, overrides, semesterStartMonday).TimetableTeacher;
            }
            sb.AppendLine(string.Join(",",
                Csv(roster.Find(e.StudentId)?.StudentNo ?? ""),
                Csv(SeatService.DisplayName(roster, e.StudentId)),
                Csv(e.Kind == "praise" ? "表扬" : "提醒"),
                Csv(e.Tag), Csv(e.Text), Csv(e.Recorder.Display),
                Csv(timetable), Csv(e.Recorder.Source == "manual" ? "是" : "否"),
                Csv(e.CreatedAt.ToString("yyyy-MM-dd HH:mm"))));
        }
        return sb.ToString();
    }

    // =====================================================================
    // 随机抽人：方式（all / group / tier）+ 放回 / 不放回 + 加权系数
    // =====================================================================
    public static double ClampWeight(double w) => double.IsNaN(w) || w <= 0 ? 1.0 : Math.Min(MaxWeight, Math.Max(MinWeight, w));

    /// <summary>有效权重 = 层次倍率（按分组方案组内编号）× 个人倍率；无设置时为 1。</summary>
    public static double WeightOf(SeatSettings s, MemberGroupsFile groups, string studentId)
    {
        double w = 1.0;
        if (s.DrawTierWeights != null && s.DrawTierWeights.Count > 0)
        {
            int tier = SeatService.TierOf(groups, studentId);
            if (tier >= 1 && s.DrawTierWeights.TryGetValue(tier.ToString(CultureInfo.InvariantCulture), out double tw) && tw > 0)
                w *= ClampWeight(tw);
        }
        if (s.DrawStudentWeights != null && s.DrawStudentWeights.TryGetValue(studentId, out double sw) && sw > 0)
            w *= ClampWeight(sw);
        return ClampWeight(w);
    }

    public static bool HasWeights(SeatSettings s)
    {
        bool any(Dictionary<string, double>? d) => d != null && d.Values.Any(v => v > 0 && Math.Abs(v - 1.0) > 1e-9);
        return any(s.DrawTierWeights) || any(s.DrawStudentWeights);
    }

    /// <summary>基础池：已排座 + 非固定不抽 + 本节非请假/缺勤 +（不放回时）本轮未抽过。</summary>
    public static List<string> BasePool(SeatRoster roster, SeatingLayout seating, AttendanceSession? session,
        DrawFile draw, SeatSettings settings, bool replace)
    {
        var seated = seating.Cells
            .Where(c => !string.IsNullOrWhiteSpace(c.StudentId))
            .Select(c => c.StudentId!)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        if (!replace && draw.Current != null)
            drawn = draw.Current.Drawn.Select(d => d.StudentId).ToHashSet(StringComparer.Ordinal);

        var pool = new List<string>();
        foreach (var st in roster.ActiveStudents)
        {
            if (!seated.Contains(st.StudentId)) continue;
            if (seating.FixedNotDrawn.Contains(st.StudentId, StringComparer.Ordinal)) continue;
            if (drawn.Contains(st.StudentId)) continue;
            if (session != null && session.Records.TryGetValue(st.StudentId, out var rec)
                && (rec.Status == "leave" || rec.Status == "absent")) continue;
            pool.Add(st.StudentId);
        }
        return pool;
    }

    /// <summary>按方式把池子切成若干候选组（all/tier = 单组整体；group = 每个分组方案小组一组）。</summary>
    public static List<(string Label, List<string> Pool)> Buckets(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        AttendanceSession? session, DrawFile draw, SeatSettings settings, bool replace, string mode)
    {
        var basePool = BasePool(roster, seating, session, draw, settings, replace);
        mode = mode == "group" || mode == "tier" ? mode : "all";
        if (mode == "tier")
        {
            // r343：按层次必须显式勾选组内编号；未勾选 = 不可抽（不再默认全班层次）
            var tiers = settings.DrawTiers ?? new List<int>();
            var set = tiers.ToHashSet();
            basePool = tiers.Count == 0
                ? new List<string>()
                : basePool.Where(id => set.Contains(SeatService.TierOf(groups, id))).ToList();
            return new List<(string, List<string>)> { ("按层次", basePool) };
        }
        if (mode == "group")
        {
            var active = SeatService.EnsureDefaultScheme(groups).Active;
            var res = new List<(string, List<string>)>();
            if (active != null)
            {
                var picked = new HashSet<string>(StringComparer.Ordinal);
                var gs = active.Groups.AsEnumerable();
                if (settings.DrawGroups != null && settings.DrawGroups.Count > 0)
                {
                    var wanted = settings.DrawGroups.ToHashSet(StringComparer.Ordinal);
                    gs = gs.Where(g => wanted.Contains(g.Id));
                }
                foreach (var g in gs)
                {
                    var p = basePool.Where(id => g.StudentIds.Contains(id, StringComparer.Ordinal)).ToList();
                    if (p.Count > 0) res.Add((g.Name, p));
                    foreach (var id in p) picked.Add(id);
                }
            }
            return res;
        }
        return new List<(string, List<string>)> { ("全班", basePool) };
    }

    /// <summary>按方式当前可选学生（去重，供「本轮进度 x / y」显示）。</summary>
    public static List<string> PoolOf(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        AttendanceSession? session, DrawFile draw, SeatSettings settings, bool replace, string mode)
        => Buckets(roster, seating, groups, session, draw, settings, replace, mode)
            .SelectMany(b => b.Pool).Distinct(StringComparer.Ordinal).ToList();

    static List<string> WeightedPick(List<string> pool, int k, Func<string, double> weight, Random rng, bool withoutReplacement, HashSet<string> already)
    {
        var cand = pool.Where(id => !already.Contains(id)).ToList();
        k = Math.Min(k, cand.Count);
        var res = new List<string>();
        if (k <= 0) return res;
        var ws = cand.Select(weight).ToList();
        if (withoutReplacement)
        {
            // Efraimidis–Spirakis：key = u^(1/w)，取最大的 k 个
            var keys = new List<(string Id, double Key)>();
            for (int i = 0; i < cand.Count; i++)
            {
                double u = Math.Max(1e-12, rng.NextDouble());
                keys.Add((cand[i], Math.Pow(u, 1.0 / Math.Max(1e-6, ws[i]))));
            }
            res.AddRange(keys.OrderByDescending(x => x.Key).Take(k).Select(x => x.Id));
        }
        else
        {
            // 轮盘：同一批内不重复；放回语义体现在池子已含本轮已抽者
            var ids = cand.ToList(); var w2 = ws.ToList();
            for (int n = 0; n < k && ids.Count > 0; n++)
            {
                double total = w2.Sum();
                double r = rng.NextDouble() * total, acc = 0;
                int pick = ids.Count - 1;
                for (int i = 0; i < ids.Count; i++)
                {
                    acc += w2[i];
                    if (r <= acc) { pick = i; break; }
                }
                res.Add(ids[pick]);
                ids.RemoveAt(pick); w2.RemoveAt(pick);
            }
        }
        return res;
    }

    /// <summary>按方式抽一批：all/tier 抽 count 人；group 每个小组抽 1 人。replace=true 为「放回随机」（本轮已抽仍可再中），false 为「不放回随机」。</summary>
    public static DrawBatch? Draw(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        AttendanceSession? session, DrawFile draw, SeatSettings settings, int count, SeatRecorder recorder,
        string mode, bool replace, Random? rng = null, DateTime? now = null)
    {
        mode = mode == "group" || mode == "tier" ? mode : "all";
        rng ??= new Random();
        var at = now ?? DateTime.Now;
        var buckets = Buckets(roster, seating, groups, session, draw, settings, replace, mode);
        var allPool = buckets.SelectMany(b => b.Pool).Distinct(StringComparer.Ordinal).ToList();
        if (allPool.Count == 0) return null;

        List<string> picked;
        if (mode == "group")
        {
            picked = new List<string>();
            if (buckets.Count == 0) return null;
            foreach (var (_, pool) in buckets)
            {
                var one = WeightedPick(pool, 1, id => WeightOf(settings, groups, id), rng, withoutReplacement: true, new HashSet<string>(picked, StringComparer.Ordinal));
                if (one.Count > 0) picked.Add(one[0]);
            }
        }
        else
        {
            if (count < 1) return null;
            double W(string id)
            {
                double w = WeightOf(settings, groups, id);
                if (settings.DrawRebalance)
                {
                    int drawnCnt = draw.Current?.Drawn.Count(d => string.Equals(d.StudentId, id, StringComparison.Ordinal)) ?? 0;
                    w /= 1.0 + drawnCnt;   // 少抽优先纠偏：已抽过的权重递减
                }
                return w;
            }
            picked = WeightedPick(allPool, count, W, rng, withoutReplacement: true, new HashSet<string>(StringComparer.Ordinal));
        }
        if (picked.Count == 0) return null;

        if (draw.Current == null)
        {
            draw.Rounds.Add(new DrawRound
            {
                RoundId = SeatService.NewId("rd"),
                StartedAt = at,
                Scope = mode == "group" ? "按小组（每组 1 人）" : mode == "tier" ? "按层次" : "全班（排除请假 / 缺勤）"
            });
        }
        var round = draw.Current!;
        round.Pool = allPool;
        var batch = new DrawBatch
        {
            BatchId = SeatService.NewId("bt"),
            Count = picked.Count,
            StudentIds = picked,
            Source = "random",
            At = at,
            Recorder = recorder
        };
        round.Batches.Add(batch);
        foreach (var id in picked)
            round.Drawn.Add(new DrawEntry { StudentId = id, At = at, Recorder = recorder });
        settings.LastRandomCount = picked.Count;
        return batch;
    }
}
