using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ScheduleCore.Grades;

public class ExportOptions
{
    /// <summary>null = 跟随设置（默认脱敏）。</summary>
    public bool? MaskName { get; set; }
    public bool? MaskExamNo { get; set; }
    /// <summary>只导某个班（null = 全部）。</summary>
    public string? ClassKey { get; set; }
    /// <summary>
    /// 个人成绩条模式：每个学生记录之间空一行，方便打印后切成小条发给学生。
    /// 成绩单 = 每行学生后空一行；逐题统计 = 另出「个人成绩条」工作表（每生一块，块间空行）。
    /// </summary>
    public bool ScoreSlip { get; set; }
    /// <summary>v1.7：统计科目为「总分 / 总分A / 总分B」时，导出按该总分口径出单（null = 常规全科目成绩单）。</summary>
    public string? TotalSubject { get; set; }
}

/// <summary>
/// 成绩导出（v0.7）：成绩单（默认脱敏 + 口径行）、逐题统计（一行一题，年级 + 各班）。
/// 导出不带任何日志；默认按 GradeSettings.MaskNameOnExport / MaskExamNo 脱敏。
/// </summary>
public static class GradeExporter
{
    static readonly string[] SubjectOrder = { "语文", "数学", "英语", "物理", "化学", "历史", "道法", "地理", "生物", "体育" };

    static IEnumerable<string> OrderedSubjects(IEnumerable<string> subjects)
    {
        var set = subjects.Distinct().ToList();
        foreach (var s in SubjectOrder) if (set.Contains(s)) yield return s;
        foreach (var s in set.Where(x => !SubjectOrder.Contains(x)).OrderBy(x => x)) yield return s;
    }

    /// <summary>当前口径一行（导出成绩单 / 逐题统计都会打在最上面）。</summary>
    public static string CaliberLine(GradeBook book, GradeExam exam)
    {
        var st = book.Settings;
        var parts = new List<string>();
        parts.Add(st.CountZeroAsAttended ? "0 分计入实考" : "0 分不计入实考");

        var rules = st.SubjectRules ?? new List<SubjectRule>();
        var oral = rules.FirstOrDefault(r => r.Subject == "英语" && r.IncludeOral);
        parts.Add(oral == null ? "英语不含口语" : "英语含笔试+口语" + (oral.WrittenFullNote.Length > 0 ? $"（{oral.WrittenFullNote}）" : ""));
        var comps = rules.Where(r => r.IncludeExperiment).Select(r => r.Subject).ToList();
        if (comps.Count > 0) parts.Add(string.Join("/", comps) + "含实验 10%");

        foreach (var cr in (st.CompositeRules ?? new List<CompositeRule>()).Where(c => c.Key != GradeConst.CompRaw))
        {
            var w = string.Join("、", cr.Weights.Where(kv => kv.Value != 1m).Select(kv => $"{kv.Key}×{kv.Value:0.##}"));
            parts.Add($"{cr.Name} {cr.FullScore:0.#} 分" + (w.Length > 0 ? $"（{w}）" : ""));
        }

        var itemSubjects = book.ItemSets.Where(s => s.ExamId == exam.Id).Select(s => s.Subject).ToList();
        if (itemSubjects.Count > 0)
        {
            var desc = string.Join("、", book.ItemSets.Where(s => s.ExamId == exam.Id).Select(s =>
            {
                var tpl = book.FullScoreTemplates.FirstOrDefault(t => t.Id == s.TemplateId);
                return s.Subject + " " + s.Items.Count + " 列" + (tpl != null ? $"·{tpl.Name}" : "·满分推断");
            }));
            parts.Add("逐题诊断：" + desc);
        }

        var srcs = book.Sheets.Where(s => s.ExamId == exam.Id && s.BandSource.Length > 0).Select(s => s.BandSource).Distinct().ToList();
        if (srcs.Count > 0) parts.Add("等级口径：" + string.Join("/", srcs));
        parts.Add(st.GradeBandPolicy == "ImportedVersion" ? "同场 G/无G 以导入版本等级列为准" : "同场等级按本机线重算");

        var tgtSrcs = book.Sheets.Where(s => s.ExamId == exam.Id && GradeCalculator.TargetsImported(s)).Select(s => s.TargetSource).Distinct().ToList();
        parts.Add(tgtSrcs.Count > 0 ? "目标来源：" + string.Join("/", tgtSrcs) : "目标来源：系统设定（实考×锚点）");

        if (st.MaskNameOnExport) parts.Add("姓名已脱敏");
        if (st.MaskExamNo) parts.Add("考号已脱敏");
        return "口径：" + string.Join(" · ", parts);
    }

    // ── 成绩单 ────────────────────────────────────────────────
    public static int ExportScoreSheet(GradeBook book, GradeExam exam, string outPath, ExportOptions? opt = null)
    {
        opt ??= new ExportOptions();
        if (GradeTotalView.IsTotalSubject(opt.TotalSubject))
            return ExportTotalSheet(book, exam, opt.TotalSubject!, outPath, opt);
        bool maskName = opt.MaskName ?? book.Settings.MaskNameOnExport;
        bool maskNo = opt.MaskExamNo ?? book.Settings.MaskExamNo;

        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
                                           && (opt.ClassKey == null || s.ClassKey == opt.ClassKey)).ToList();
        var subjects = OrderedSubjects(sheets.Select(s => s.Subject)).ToList();
        var classes = sheets.Select(s => s.ClassKey).Distinct()
            .OrderBy(c => c, GradeConst.ClassComparer).ToList();

        // 学生：本场所有成绩单里出现过的（按班、考号）
        var studentIds = sheets.SelectMany(s => s.Rows.Select(r => r.StudentId)).Distinct().ToList();
        var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
        var rows = studentIds.Select(id => stuMap.TryGetValue(id, out var st) ? st : null).Where(s => s != null).Select(s => s!).ToList();
        var classOrder = classes.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        rows = rows.OrderBy(s => classOrder.TryGetValue(s.ClassKey, out var ci) ? ci : 999)
                   .ThenBy(s => s.ExamNo, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("成绩单");
        ws.Cell(1, 1).Value = exam.Title + " · 成绩单" + (opt.ClassKey != null ? $"（{opt.ClassKey}）" : "");
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = CaliberLine(book, exam);
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");

        // 合成总分：优先 book.Totals（可能来自表内列 = 导入值；否则本机规则现算）
        var totals = book.Totals.Where(t => t.ExamId == exam.Id && (opt.ClassKey == null || t.ClassKey == opt.ClassKey)).ToList();
        bool hasTableTotals = totals.Count > 0;

        int hc = 4 + subjects.Count; // 考号/姓名/班级 + 各科目之后才是总分列
        int cA = hc++, cB = hc++, cR = hc++;
        int cRkA = hasTableTotals ? hc++ : 0, cRkB = hasTableTotals ? hc++ : 0, cRkR = hasTableTotals ? hc++ : 0;
        // v1.5：成绩单上的校排 / 联排 —— 只在本场数据里确实带排名时才出列，避免整列空白
        bool hasAnySchoolRank = sheets.Any(s => s.Rows.Any(r => r.SchoolRank.HasValue))
            || totals.Any(t => t.SchoolRankA.HasValue || t.SchoolRankB.HasValue || t.SchoolRankRaw.HasValue);
        bool hasAnyLeagueRank = sheets.Any(s => s.Rows.Any(r => r.LeagueRank.HasValue))
            || totals.Any(t => t.LeagueRankA.HasValue || t.LeagueRankB.HasValue || t.LeagueRankRaw.HasValue);
        int cSch = hasAnySchoolRank ? hc++ : 0;
        int cLg = hasAnyLeagueRank ? hc++ : 0;
        // v1.4：成绩条模式下每个学生前都要重复这条表头（打印裁切后每小条都看得懂各列是什么）
        void WriteSlipHeader(int row)
        {
            int c = 1;
            ws.Cell(row, c++).Value = "考号";
            ws.Cell(row, c++).Value = "姓名";
            ws.Cell(row, c++).Value = "班级";
            foreach (var subj in subjects) ws.Cell(row, c++).Value = subj;
            ws.Cell(row, cA).Value = "总分A";
            ws.Cell(row, cB).Value = "总分B";
            ws.Cell(row, cR).Value = "总分";
            if (hasTableTotals)
            {
                ws.Cell(row, cRkA).Value = "总分A班排";
                ws.Cell(row, cRkB).Value = "总分B班排";
                ws.Cell(row, cRkR).Value = "总分班排";
            }
            if (cSch > 0) ws.Cell(row, cSch).Value = "校排";
            if (cLg > 0) ws.Cell(row, cLg).Value = "联排";
            ws.Range(row, 1, row, hc - 1).Style.Font.Bold = true;
            ws.Range(row, 1, row, hc - 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        }

        var calcTotals = new Dictionary<string, ExamTotal>();
        if (!hasTableTotals)
        {
            foreach (var ck in classes)
            {
                // 仅本场成绩单里已出现的科目参与 Raw；A/B 未开课科目按规则只算已开
                var ct = GradeCalculator.ComputeTotals(book, exam, ck);
                foreach (var t in ct) calcTotals[t.StudentId] = t;
            }
        }
        WriteSlipHeader(4);

        var subjSheet = sheets.GroupBy(s => s.Subject).ToDictionary(g => g.Key, g => g.GroupBy(s => s.ClassKey).ToDictionary(x => x.Key, x => x.First()));
        var totalByStu = totals.GroupBy(t => t.StudentId).ToDictionary(g => g.Key, g => g.First());

        // 表内总分没带校排、但本场单科带了校排时：按本机总分现算年级名次（同分并列），让成绩单也能看到定位
        var calcSchoolRank = new Dictionary<string, int>(StringComparer.Ordinal);
        if (cSch > 0 && !totals.Any(t => t.SchoolRankA.HasValue || t.SchoolRankB.HasValue || t.SchoolRankRaw.HasValue))
        {
            var rankSrc = (hasTableTotals ? totals : calcTotals.Values.ToList())
                .Where(t => t.TotalRaw.HasValue).ToList();
            int pos = 0, rank = 0; decimal? last = null;
            foreach (var t in rankSrc.OrderByDescending(x => x.TotalRaw!.Value))
            {
                pos++;
                if (last == null || t.TotalRaw!.Value != last.Value) rank = pos;
                calcSchoolRank[t.StudentId] = rank;
                last = t.TotalRaw!.Value;
            }
        }

        int r = 5;
        bool firstStudent = true;
        foreach (var s in rows)
        {
            // 成绩条：除首名（第 4 行已写）外，每名学生前重复一行表头
            if (opt.ScoreSlip && !firstStudent) { WriteSlipHeader(r); r++; }
            firstStudent = false;
            int c = 1;
            ws.Cell(r, c++).Value = maskNo ? GradeConst.MaskExamNo(s.ExamNo) : s.ExamNo;
            ws.Cell(r, c++).Value = maskName ? GradeConst.MaskName(s.Name) : s.Name;
            ws.Cell(r, c++).Value = s.ClassKey;
            foreach (var subj in subjects)
            {
                decimal? sc = null;
                if (subjSheet.TryGetValue(subj, out var byCls) && byCls.TryGetValue(s.ClassKey, out var sh))
                {
                    var row = sh.Rows.FirstOrDefault(x => x.StudentId == s.Id);
                    if (row != null && row.Status == GradeConst.StatusOk) sc = row.Score;
                }
                if (sc != null) ws.Cell(r, c).Value = sc.Value;
                c++;
            }
            if (hasTableTotals)
            {
                totalByStu.TryGetValue(s.Id, out var t);
                if (t?.TotalA != null) ws.Cell(r, cA).Value = t.TotalA.Value;
                if (t?.TotalB != null) ws.Cell(r, cB).Value = t.TotalB.Value;
                if (t?.TotalRaw != null) ws.Cell(r, cR).Value = t.TotalRaw.Value;
                if (t?.ClassRankA != null) ws.Cell(r, cRkA).Value = t.ClassRankA.Value;
                if (t?.ClassRankB != null) ws.Cell(r, cRkB).Value = t.ClassRankB.Value;
                if (t?.ClassRankRaw != null) ws.Cell(r, cRkR).Value = t.ClassRankRaw.Value;
            }
            else
            {
                calcTotals.TryGetValue(s.Id, out var t);
                if (t?.TotalA != null) ws.Cell(r, cA).Value = t.TotalA.Value;
                if (t?.TotalB != null) ws.Cell(r, cB).Value = t.TotalB.Value;
                if (t?.TotalRaw != null) ws.Cell(r, cR).Value = t.TotalRaw.Value;
            }
            // v1.5：校排 / 联排（总分口径）——表内排名优先，表内只有单科校排时按总分现算校排
            if (cSch > 0 || cLg > 0)
            {
                ExamTotal? tt = hasTableTotals
                    ? (totalByStu.TryGetValue(s.Id, out var tv) ? tv : null)
                    : (calcTotals.TryGetValue(s.Id, out var cv) ? cv : null);
                if (cSch > 0)
                {
                    int? sr = tt?.SchoolRankRaw ?? tt?.SchoolRankB ?? tt?.SchoolRankA;
                    if (sr == null && calcSchoolRank.TryGetValue(s.Id, out var csr)) sr = csr;
                    if (sr.HasValue) ws.Cell(r, cSch).Value = sr.Value;
                }
                if (cLg > 0)
                {
                    int? lr = tt?.LeagueRankRaw ?? tt?.LeagueRankB ?? tt?.LeagueRankA;
                    if (lr.HasValue) ws.Cell(r, cLg).Value = lr.Value;
                }
            }
            r++;
            // v1.2 个人成绩条：每个学生之间空一行，方便打印后切成小条
            if (opt.ScoreSlip)
            {
                // 空行下沿画虚线 = 剪切线
                ws.Range(r, 1, r, hc - 1).Style.Border.BottomBorder = XLBorderStyleValues.Dashed;
                ws.Range(r, 1, r, hc - 1).Style.Border.BottomBorderColor = XLColor.FromHtml("#94A3B8");
                r++;
            }
        }
        int lastRow = Math.Max(4, r - 1);
        ws.Range(4, 1, lastRow, hc - 1).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(4, 1, lastRow, hc - 1).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        ws.SheetView.FreezeRows(4);
        ws.Columns(1, hc - 1).AdjustToContents(8, 40);

        SaveWorkbook(wb, outPath);
        return rows.Count;
    }

    /// <summary>
    /// v1.7：统计科目选「总分 / 总分A / 总分B」时的成绩单导出。
    /// 用 <see cref="GradeTotalView.VirtualSheets"/> 取总分排名 / 等级线 / 临界口径，不出各科列，不写回成绩册。
    /// </summary>
    public static int ExportTotalSheet(GradeBook book, GradeExam exam, string subj, string outPath, ExportOptions? opt = null)
    {
        opt ??= new ExportOptions();
        if (!GradeTotalView.IsTotalSubject(subj))
            throw new InvalidOperationException("总分口径导出只支持「总分 / 总分A / 总分B」");
        bool maskName = opt.MaskName ?? book.Settings.MaskNameOnExport;
        bool maskNo = opt.MaskExamNo ?? book.Settings.MaskExamNo;
        var sheets = GradeTotalView.VirtualSheets(book, exam, subj,
            opt.ClassKey == null ? null : new[] { opt.ClassKey });
        var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
        bool hasSchool = sheets.Any(s => s.Rows.Any(r => r.SchoolRank.HasValue));
        bool hasLeague = sheets.Any(s => s.Rows.Any(r => r.LeagueRank.HasValue));

        int hc = 1;
        int cNo = hc++, cName = hc++, cCls = hc++, cScore = hc++, cRank = hc++;
        int cSch = hasSchool ? hc++ : 0, cLg = hasLeague ? hc++ : 0;
        int cBand = hc++, cCrit = hc++, cFull = hc++;

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("总分成绩单");
        ws.Cell(1, 1).Value = $"{exam.Title} · {subj} 成绩单" + (opt.ClassKey != null ? $"（{opt.ClassKey}）" : "");
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = CaliberLine(book, exam) + $" · 统计口径：{subj}（等级线取总分等级线）";
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");

        void WriteSlipHeader(int row)
        {
            int c = 1;
            ws.Cell(row, c++).Value = "考号";
            ws.Cell(row, c++).Value = "姓名";
            ws.Cell(row, c++).Value = "班级";
            ws.Cell(row, c++).Value = subj;
            ws.Cell(row, c++).Value = "班排";
            if (cSch > 0) ws.Cell(row, cSch).Value = "校排";
            if (cLg > 0) ws.Cell(row, cLg).Value = "联排";
            ws.Cell(row, cBand).Value = "等级";
            ws.Cell(row, cCrit).Value = "临界标记";
            ws.Cell(row, cFull).Value = "满分";
            ws.Range(row, 1, row, hc - 1).Style.Font.Bold = true;
            ws.Range(row, 1, row, hc - 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        }

        WriteSlipHeader(4);
        int r = 5, count = 0;
        bool first = true;
        foreach (var sh in sheets)
        {
            var crit = GradeCalculator.Critical(sh).GroupBy(c => c.StudentId).ToDictionary(g => g.Key, g => g.First());
            var byScore = sh.Rows.Where(x => x.Score.HasValue).OrderByDescending(x => x.Score!.Value).ToList();
            foreach (var row in byScore)
            {
                if (!stuMap.TryGetValue(row.StudentId, out var stu)) continue;
                if (opt.ClassKey != null && stu.ClassKey != opt.ClassKey) continue;
                if (opt.ScoreSlip && !first) { WriteSlipHeader(r); r++; }
                first = false;
                ws.Cell(r, cNo).Value = maskNo ? GradeConst.MaskExamNo(stu.ExamNo) : stu.ExamNo;
                ws.Cell(r, cName).Value = maskName ? GradeConst.MaskName(stu.Name) : stu.Name;
                ws.Cell(r, cCls).Value = sh.ClassKey;
                ws.Cell(r, cScore).Value = row.Score!.Value;
                int rank = byScore.Count(x => x.Score!.Value > row.Score!.Value) + 1;
                ws.Cell(r, cRank).Value = row.ClassRank ?? rank;
                if (cSch > 0 && row.SchoolRank.HasValue) ws.Cell(r, cSch).Value = row.SchoolRank.Value;
                if (cLg > 0 && row.LeagueRank.HasValue) ws.Cell(r, cLg).Value = row.LeagueRank.Value;
                ws.Cell(r, cBand).Value = GradeCalculator.RowBand(sh, row);
                ws.Cell(r, cCrit).Value = crit.TryGetValue(row.StudentId, out var c) ? $"{c.Group} 距线 {c.Gap:0.##}" : "";
                ws.Cell(r, cFull).Value = sh.FullScore;
                r++;
                count++;
                if (opt.ScoreSlip)
                {
                    ws.Range(r, 1, r, hc - 1).Style.Border.BottomBorder = XLBorderStyleValues.Dashed;
                    ws.Range(r, 1, r, hc - 1).Style.Border.BottomBorderColor = XLColor.FromHtml("#94A3B8");
                    r++;
                }
            }
        }
        int lastRow = Math.Max(4, r - 1);
        ws.Range(4, 1, lastRow, hc - 1).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(4, 1, lastRow, hc - 1).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        ws.SheetView.FreezeRows(4);
        ws.Columns(1, hc - 1).AdjustToContents(8, 40);
        SaveWorkbook(wb, outPath);
        return count;
    }

    // ── 逐题统计 ──────────────────────────────────────────────
    public static void ExportItemStats(GradeBook book, GradeExam exam, string subject, string outPath, ExportOptions? opt = null)
    {
        opt ??= new ExportOptions();
        var set = book.ItemSets.FirstOrDefault(s => s.ExamId == exam.Id && s.Subject == subject);
        if (set == null) throw new InvalidOperationException($"「{exam.Title}」没有 {subject} 的逐题数据，无法导出逐题统计");
        var stats = book.ItemStats.Where(s => s.ExamId == exam.Id && s.Subject == subject).ToList();
        var grade = stats.FirstOrDefault(s => s.Scope == "年级");
        var classes = stats.Where(s => s.Scope == "班级").OrderBy(s => s.ClassKey, GradeConst.ClassComparer).ToList();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("逐题统计");
        ws.Cell(1, 1).Value = $"{exam.Title} · {subject} · 逐题诊断（{set.Items.Count} 列，满分 {set.FullScore:0.#}）";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = CaliberLine(book, exam);
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");

        int hc = 1;
        var col = new Dictionary<string, int>();
        void H(string key, string title) { ws.Cell(4, hc).Value = title; col[key] = hc; hc++; }
        H("code", "题号");
        H("tag", "知识点");
        H("type", "类型");
        H("full", "满分");
        H("n", "年级N");
        H("mean", "年级均分");
        H("p", "得分率P%");
        H("zero", "0分率%");
        H("absent", "未录率%");
        H("d", "区分度D");
        H("r", "与总分r");
        H("cp", "临界段P%");
        H("cg", "临界差pp");
        foreach (var cs in classes)
        {
            var k = "c:" + cs.ClassKey;
            H(k + ":n", cs.ClassKey + " N");
            H(k + ":p", cs.ClassKey + " P%");
            H(k + ":z", cs.ClassKey + " 0分率%");
        }
        ws.Range(4, 1, 4, hc - 1).Style.Font.Bold = true;
        ws.Range(4, 1, 4, hc - 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");

        int r = 5;
        for (int i = 0; i < set.Items.Count; i++)
        {
            var def = set.Items[i];
            var g = grade != null && i < grade.Items.Count ? grade.Items[i] : null;
            ws.Cell(r, col["code"]).Value = def.Code;
            ws.Cell(r, col["tag"]).Value = def.KnowledgeTag ?? "";
            ws.Cell(r, col["type"]).Value = def.Type == "ItemGroup" ? $"题组×{def.GroupSize}" : "题";
            ws.Cell(r, col["full"]).Value = def.FullScore;
            if (g != null)
            {
                ws.Cell(r, col["n"]).Value = g.N;
                ws.Cell(r, col["mean"]).Value = Math.Round(g.Mean, 2);
                ws.Cell(r, col["p"]).Value = Math.Round(g.P, 1);
                ws.Cell(r, col["zero"]).Value = Math.Round(g.ZeroRate, 1);
                ws.Cell(r, col["absent"]).Value = Math.Round(g.AbsentRate, 1);
                if (g.D != null) ws.Cell(r, col["d"]).Value = Math.Round(g.D.Value, 1);
                if (g.R != null) ws.Cell(r, col["r"]).Value = Math.Round(g.R.Value, 3);
                if (g.CohortP != null) ws.Cell(r, col["cp"]).Value = Math.Round(g.CohortP.Value, 1);
                if (g.CohortGap != null) ws.Cell(r, col["cg"]).Value = Math.Round(g.CohortGap.Value, 1);
            }
            foreach (var cs in classes)
            {
                var k = "c:" + cs.ClassKey;
                ws.Cell(r, col[k + ":n"]).Value = cs.N;
                if (i < cs.Items.Count)
                {
                    var ci = cs.Items[i];
                    ws.Cell(r, col[k + ":p"]).Value = Math.Round(ci.P, 1);
                    ws.Cell(r, col[k + ":z"]).Value = Math.Round(ci.ZeroRate, 1);
                }
            }
            r++;
        }
        ws.Range(4, 1, r - 1, hc - 1).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(4, 1, r - 1, hc - 1).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        ws.SheetView.FreezeRows(4);
        ws.SheetView.FreezeColumns(1);
        ws.Columns(1, hc - 1).AdjustToContents(8, 16);

        // 概况
        var ov = wb.Worksheets.Add("概况");
        ov.Cell(1, 1).Value = $"{exam.Title} · {subject} · 概况";
        ov.Cell(1, 1).Style.Font.Bold = true;
        ov.Cell(1, 1).Style.Font.FontSize = 13;
        string[] heads = { "范围", "实考N", "均分", "及格率%", "满分", "更新时间" };
        for (int i = 0; i < heads.Length; i++) ov.Cell(3, i + 1).Value = heads[i];
        ov.Range(3, 1, 3, heads.Length).Style.Font.Bold = true;
        ov.Range(3, 1, 3, heads.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        int rr = 4;
        foreach (var s in (grade != null ? new[] { grade } : Array.Empty<ItemStats>()).Concat(classes))
        {
            ov.Cell(rr, 1).Value = s.Scope == "年级" ? "年级" : s.ClassKey;
            ov.Cell(rr, 2).Value = s.N;
            ov.Cell(rr, 3).Value = Math.Round(s.Mean, 2);
            ov.Cell(rr, 4).Value = Math.Round(s.PassRate, 1);
            ov.Cell(rr, 5).Value = s.FullScore;
            ov.Cell(rr, 6).Value = s.UpdatedAt;
            rr++;
        }
        ov.Columns(1, heads.Length).AdjustToContents(8, 26);

        // v1.2 个人成绩条：每生一块（姓名/考号 + 各题得分），块间空一行，方便打印切条
        if (opt.ScoreSlip)
        {
            bool maskName = opt.MaskName ?? book.Settings.MaskNameOnExport;
            bool maskNo = opt.MaskExamNo ?? book.Settings.MaskExamNo;
            var mx = GradeStore.LoadMatrix(set.Id);
            var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
            // 本场本考次、该科有成绩的学生
            var sheet = book.Sheets.FirstOrDefault(s => s.ExamId == exam.Id && s.Subject == subject && s.Kind == GradeConst.KindSubject
                                                       && (opt.ClassKey == null || s.ClassKey == opt.ClassKey));
            var stuIds = (sheet?.Rows ?? new List<ScoreRow>()).Where(r => r.StudentId.Length > 0).Select(r => r.StudentId).Distinct().ToList();
            var students = stuIds.Select(id => stuMap.TryGetValue(id, out var st) ? st : null).Where(s => s != null).Select(s => s!)
                .OrderBy(s => s.ClassKey, GradeConst.ClassComparer).ThenBy(s => s.ExamNo, StringComparer.Ordinal).ToList();

            var sw = wb.Worksheets.Add("个人成绩条");
            sw.Cell(1, 1).Value = $"{exam.Title} · {subject} · 个人成绩条（打印后沿虚线切开分发）";
            sw.Cell(1, 1).Style.Font.Bold = true;
            sw.Cell(1, 1).Style.Font.FontSize = 13;
            sw.Cell(2, 1).Value = "每个学生一块，块间空行；虚线 = 剪切线。" + (maskName ? " 姓名已脱敏 · " : "") + (maskNo ? "考号已脱敏" : "");
            sw.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");

            int sr = 4;
            foreach (var st in students)
            {
                // 块头：姓名 · 考号 · 班级 · 总分
                var row = sheet?.Rows.FirstOrDefault(x => x.StudentId == st.Id);
                sw.Cell(sr, 1).Value = maskName ? GradeConst.MaskName(st.Name) : st.Name;
                sw.Cell(sr, 1).Style.Font.Bold = true;
                sw.Cell(sr, 2).Value = maskNo ? GradeConst.MaskExamNo(st.ExamNo) : st.ExamNo;
                sw.Cell(sr, 3).Value = st.ClassKey;
                sw.Cell(sr, 4).Value = "得分";
                sw.Cell(sr, 5).Value = row?.Score != null ? row.Score.Value : "";
                sw.Cell(sr, 6).Value = $"/ {set.FullScore:0.#}";
                sr++;
                // 题号行 + 得分行
                List<decimal?>? itemScores = null;
                if (mx != null) mx.Rows.TryGetValue(st.Id, out itemScores);
                for (int i = 0; i < set.Items.Count; i++)
                {
                    sw.Cell(sr, 1 + i).Value = set.Items[i].Code;
                    sw.Cell(sr, 1 + i).Style.Font.Bold = true;
                    sw.Cell(sr, 1 + i).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
                }
                sr++;
                for (int i = 0; i < set.Items.Count; i++)
                {
                    if (itemScores != null && i < itemScores.Count && itemScores[i] != null)
                        sw.Cell(sr, 1 + i).Value = itemScores[i]!.Value;
                    else
                        sw.Cell(sr, 1 + i).Value = "—";
                }
                sr++;
                // 剪切线：空行下沿虚线
                sw.Range(sr, 1, sr, Math.Max(6, set.Items.Count)).Style.Border.BottomBorder = XLBorderStyleValues.Dashed;
                sw.Range(sr, 1, sr, Math.Max(6, set.Items.Count)).Style.Border.BottomBorderColor = XLColor.FromHtml("#94A3B8");
                sr++;
            }
            sw.Columns(1, Math.Max(6, set.Items.Count)).AdjustToContents(6, 12);
        }

        SaveWorkbook(wb, outPath);
    }

    // ── 成长报告（图 04 · 导出） ───────────────────────────────
    /// <summary>导出学生成长报告（默认脱敏；只读，不改成绩册）。</summary>
    public static int ExportGrowthReport(GradeBook book, GrowthReport r, string outPath, ExportOptions? opt = null)
    {
        opt ??= new ExportOptions();
        bool maskName = opt.MaskName ?? book.Settings.MaskNameOnExport;
        bool maskNo = opt.MaskExamNo ?? book.Settings.MaskExamNo;
        string name = maskName ? GradeConst.MaskName(r.Name) : r.Name;
        string no = maskNo ? GradeConst.MaskExamNo(r.ExamNo) : r.ExamNo;

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("成长报告");
        ws.Cell(1, 1).Value = $"{name} · {r.Subject} · 成长轨迹（{r.ExamTitle}）";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = "口径：只存本机 · 成长报告按姓名 + 考号跨考次关联（跨考次只比得分率，等级 / 目标不跨场互比）"
            + (maskName ? " · 姓名已脱敏" : "") + (maskNo ? " · 考号已脱敏" : "") + " · 备注仅本机可见";
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");

        int row = 4;
        void Line(string k, string v)
        {
            ws.Cell(row, 1).Value = k; ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = v;
            row++;
        }
        Line("姓名", name);
        Line("考号", no);
        Line("班级", r.ClassKey);
        Line("考试", $"{r.ExamTitle}（{r.ExamKind} · {r.ExamDate}）");
        Line("科目", r.Subject);
        Line("本次", r.Score != null ? $"{r.Score:0.##} / {r.FullScore:0.##}（{r.Band}）· 得分率 {(r.FullScore > 0 ? (double)(r.Score.Value / r.FullScore * 100) : 0):0.0}%" : "未录 / 缺考");
        Line("班内排名", r.Rank > 0 ? $"{r.Rank} / {r.RankN}" : "—");
        Line("较上次", r.DeltaScore != null ? $"{(r.DeltaScore > 0 ? "+" : "")}{r.DeltaScore:0.##} 分" + (r.BandChange.Length > 0 ? $"（{r.BandChange}）" : "") : "—");
        Line("连续上升", r.ConsecutiveRise > 0 ? $"连续 {r.ConsecutiveRise} 次" : "—");
        Line("临界", r.CriticalGroup.Length > 0 ? $"{r.CriticalGroup}（距线 {r.CriticalGap:0.##} 分）" : "—");
        if (!string.IsNullOrWhiteSpace(r.MostAttentionSubject))
            Line("最需关注", $"{r.MostAttentionSubject} {r.MostAttentionRate:0.0}%（低于个人均分 {r.MostAttentionGap:0.0} 分）");
        if (!string.IsNullOrWhiteSpace(r.BestSubject))
            Line("最强科", $"{r.BestSubject} {r.BestRate:0.0}%");
        row++;

        // 历次记录
        ws.Cell(row, 1).Value = "历次记录";
        ws.Cell(row, 1).Style.Font.Bold = true;
        row++;
        string[] h1 = { "考试", "日期", "类型", "分数", "满分", "得分率%", "等级", "班排", "较上次", "等级变化" };
        for (int i = 0; i < h1.Length; i++) ws.Cell(row, i + 1).Value = h1[i];
        ws.Range(row, 1, row, h1.Length).Style.Font.Bold = true;
        ws.Range(row, 1, row, h1.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        row++;
        foreach (var p in r.History)
        {
            ws.Cell(row, 1).Value = p.ExamTitle;
            ws.Cell(row, 2).Value = p.Date;
            ws.Cell(row, 3).Value = p.Kind;
            if (p.Score != null) ws.Cell(row, 4).Value = p.Score.Value;
            ws.Cell(row, 5).Value = p.FullScore;
            ws.Cell(row, 6).Value = Math.Round(p.Rate, 1);
            ws.Cell(row, 7).Value = p.Band;
            if (p.Rank != null) ws.Cell(row, 8).Value = p.Rank.Value;
            if (p.DeltaScore != null) ws.Cell(row, 9).Value = p.DeltaScore.Value;
            ws.Cell(row, 10).Value = p.BandChange;
            row++;
        }
        row++;

        // 各科得分率
        if (r.SubjectRates.Count > 0)
        {
            ws.Cell(row, 1).Value = $"各科得分率（{r.ExamTitle} · 个人平均 {r.AvgRate:0.0}%）";
            ws.Cell(row, 1).Style.Font.Bold = true;
            row++;
            string[] h2 = { "科目", "分数", "满分", "得分率%", "等级", "标记" };
            for (int i = 0; i < h2.Length; i++) ws.Cell(row, i + 1).Value = h2[i];
            ws.Range(row, 1, row, h2.Length).Style.Font.Bold = true;
            ws.Range(row, 1, row, h2.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
            row++;
            foreach (var s in r.SubjectRates)
            {
                ws.Cell(row, 1).Value = s.Subject;
                if (s.Score != null) ws.Cell(row, 2).Value = s.Score.Value;
                ws.Cell(row, 3).Value = s.FullScore;
                ws.Cell(row, 4).Value = Math.Round(s.Rate, 1);
                ws.Cell(row, 5).Value = s.BandText;
                ws.Cell(row, 6).Value = s.Weak ? "偏弱" : (s.Strong ? "最强科" : "");
                row++;
            }
            row++;
        }

        // 辅导备注（可见范围由调用方先过滤）
        ws.Cell(row, 1).Value = $"辅导备注（{r.Notes.Count} 条，仅本机可见）";
        ws.Cell(row, 1).Style.Font.Bold = true;
        row++;
        string[] h3 = { "时间", "科目", "状态", "来源", "内容" };
        for (int i = 0; i < h3.Length; i++) ws.Cell(row, i + 1).Value = h3[i];
        ws.Range(row, 1, row, h3.Length).Style.Font.Bold = true;
        ws.Range(row, 1, row, h3.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        row++;
        foreach (var n in r.Notes)
        {
            ws.Cell(row, 1).Value = n.UpdatedAt;
            ws.Cell(row, 2).Value = n.Subject.Length > 0 ? n.Subject : "通用";
            ws.Cell(row, 3).Value = n.Status;
            ws.Cell(row, 4).Value = n.Source;
            ws.Cell(row, 5).Value = n.Text;
            row++;
        }
        ws.Columns(1, 10).AdjustToContents(8, 46);
        SaveWorkbook(wb, outPath);
        return row;
    }

    // ── 辅导清单导出（图 03 右栏 · 辅导清单） ───────────────────
    /// <summary>导出辅导清单（按学生聚合；默认脱敏）。</summary>
    public static int ExportCoachingList(GradeBook book, List<CoachingRow> rows, string title, string outPath, ExportOptions? opt = null)
    {
        opt ??= new ExportOptions();
        bool maskName = opt.MaskName ?? book.Settings.MaskNameOnExport;
        bool maskNo = opt.MaskExamNo ?? book.Settings.MaskExamNo;
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("辅导清单");
        ws.Cell(1, 1).Value = $"{title} · 辅导清单";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(2, 1).Value = "口径：只存本机 · 备注不进数据包、不上传 · 按学生聚合（状态 = 最近一条备注；跨考次按姓名 + 考号关联）"
            + (maskName ? " · 姓名已脱敏" : "") + (maskNo ? " · 考号已脱敏" : "");
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#666666");
        string[] heads = { "姓名", "考号", "班级", "状态", "临界类型", "本次分数", "等级", "距线", "备注条数", "最近备注", "科目", "最近更新" };
        int hc = 1;
        foreach (var h in heads) ws.Cell(4, hc++).Value = h;
        ws.Range(4, 1, 4, heads.Length).Style.Font.Bold = true;
        ws.Range(4, 1, 4, heads.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        int r = 5;
        foreach (var x in rows)
        {
            int c = 1;
            ws.Cell(r, c++).Value = maskName ? GradeConst.MaskName(x.StudentName) : x.StudentName;
            ws.Cell(r, c++).Value = maskNo ? GradeConst.MaskExamNo(x.ExamNo) : x.ExamNo;
            ws.Cell(r, c++).Value = x.ClassKey;
            ws.Cell(r, c++).Value = x.Status;
            ws.Cell(r, c++).Value = x.CriticalGroup;
            if (x.Score != null) ws.Cell(r, c).Value = x.Score.Value; c++;
            ws.Cell(r, c++).Value = x.Band;
            if (x.Gap != null) ws.Cell(r, c).Value = x.Gap.Value; c++;
            ws.Cell(r, c++).Value = x.NoteCount;
            ws.Cell(r, c++).Value = x.LatestText;
            ws.Cell(r, c++).Value = x.LatestSubject;
            ws.Cell(r, c++).Value = x.UpdatedAt;
            r++;
        }
        ws.Range(4, 1, Math.Max(4, r - 1), heads.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(4, 1, Math.Max(4, r - 1), heads.Length).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        ws.SheetView.FreezeRows(4);
        ws.Columns(1, heads.Length).AdjustToContents(8, 40);
        SaveWorkbook(wb, outPath);
        return rows.Count;
    }

    static void SaveWorkbook(XLWorkbook wb, string outPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        wb.SaveAs(outPath);
    }
}
