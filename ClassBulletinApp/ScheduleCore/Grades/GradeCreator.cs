using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

public class CreateExamOptions
{
    public string Title { get; set; } = "";
    /// <summary>平时小测 / 月考 / 期中 / 期末 / 单元测 / 周测。</summary>
    public string Kind { get; set; } = "平时小测";
    /// <summary>班内平时 / 校内 / 市级统考 / 联考。</summary>
    public string Scope { get; set; } = "班内平时";
    public string Date { get; set; } = "";
    public List<string> Classes { get; set; } = new();
    public List<string> Subjects { get; set; } = new();
    public decimal FullScore { get; set; } = 120m;
    public decimal CriticalMargin { get; set; } = 4m;
    /// <summary>手填（使用 ManualLines / Targets）或 按本班实考折算（默认：系统设定，录入分数后重算）。</summary>
    public string BandMode { get; set; } = "按本班实考折算";
    /// <summary>A+ / A / B+ / B 四条等级分下限（BandMode=手填 时必填）。</summary>
    public decimal[]? ManualLines { get; set; }
    /// <summary>系统设定（实考 × 锚点） / 手填 / 沿用上次同班同科。</summary>
    public string TargetMode { get; set; } = "系统设定";
    public int?[]? Targets { get; set; }
    public bool CreateComposite { get; set; } = true;
    /// <summary>
    /// BandMode=读年级统计表 时，直接传入从 Excel 读出的四条线（归一科目 → A+ / A / B+ / B）。
    /// 由 <see cref="GradeImporter.ReadBandTable"/> 解析；缺科目的成绩单回退折算线并给警告。
    /// </summary>
    public Dictionary<string, decimal[]>? ImportedBandLines { get; set; }
    /// <summary>年级统计表文件路径（仅用于创建结果里的提示文案）。</summary>
    public string ImportedBandFile { get; set; } = "";
}

public class CreateExamResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string ExamId { get; set; } = "";
    public int Sheets { get; set; }
    public List<string> Warnings { get; set; } = new();
}

/// <summary>新建考试（图 09 · 平时测试 / 统考共用）：建考次 + 按班按科建空成绩单（等录入 / 导入 / 粘贴）。</summary>
public static class GradeCreator
{
    public static readonly string[] KindOptions = { "平时小测", "单元测", "周测", "月考", "期中", "期末" };
    public static readonly string[] ScopeOptions = { "班内平时", "校内", "市级统考", "联考" };

    static decimal Q(decimal full, decimal ratio) => Math.Round(full * ratio * 4m, MidpointRounding.AwayFromZero) / 4m;

    static List<Band> Provisional(decimal full)
    {
        var lines = new[] { Q(full, 0.90m), Q(full, 0.80m), Q(full, 0.60m), Q(full, 0.40m) };
        // 封顶：B+ ≤ 75%、B ≤ 60%
        lines[2] = Math.Min(lines[2], Q(full, 0.75m));
        lines[3] = Math.Min(lines[3], Q(full, 0.60m));
        return Build(lines, new int?[5]);
    }

    static List<Band> BuildTable(decimal[] lines, int?[] targets)
    {
        var list = Build(lines, targets);
        for (int i = 0; i < 4 && i < list.Count; i++)
            list[i].BandText = $"{GradeConst.BandOrder[i]} ≥ {lines[i]:0.##}（导入表）";
        return list;
    }

    static List<Band> Build(decimal[] lines, int?[] targets)
    {
        var list = new List<Band>();
        for (int i = 0; i < 4; i++)
            list.Add(new Band
            {
                Name = GradeConst.BandOrder[i], MinScore = lines[i], Direction = "ge",
                BandText = $"{GradeConst.BandOrder[i]} ≥ {lines[i]:0.##}",
                TargetCount = targets != null && i < targets.Length ? targets[i] : null
            });
        decimal cLine = lines[3] >= 1m ? lines[3] - 1m : 0m;
        list.Add(new Band
        {
            Name = "C", MinScore = 0, Direction = "le",
            BandText = lines[3] >= 1m ? $"C ≤ {cLine:0.##}" : "C ≤ 其他",
            TargetCount = targets != null && targets.Length > 4 ? targets[4] : null
        });
        return list;
    }

    public static CreateExamResult Create(GradeBook book, CreateExamOptions o)
    {
        var res = new CreateExamResult();
        string title = (o.Title ?? "").Trim();
        if (title.Length == 0) { res.Message = "请填写考试名称。"; return res; }
        if (o.FullScore <= 0 || o.FullScore > 1000) { res.Message = "满分请填 1–1000 的数字。"; return res; }
        if (o.CriticalMargin < 0 || o.CriticalMargin > 60) { res.Message = "临界幅度请填 0–60 的数字。"; return res; }
        var classes = (o.Classes ?? new()).Select(GradeConst.NormClass).Where(c => c.Length > 0).Distinct().ToList();
        var subjects = (o.Subjects ?? new()).Select(GradeConst.NormSubject).Where(c => c.Length > 0).Distinct().ToList();
        if (classes.Count == 0) { res.Message = "至少选一个班级。"; return res; }
        if (subjects.Count == 0) { res.Message = "至少选一个科目。"; return res; }
        string norm = GradeConst.NormExamTitle(title);
        if (book.Exams.Any(e => e.NormalizedTitle == norm))
        { res.Message = $"已存在同名考次「{book.Exams.First(e => e.NormalizedTitle == norm).Title}」，请换个名称（或直接打开已有考次导入 / 编辑分数）。"; return res; }

        bool manual = o.BandMode == "手填";
        if (manual)
        {
            if (o.ManualLines == null || o.ManualLines.Length != 4) { res.Message = "手填等级线需要 A+ / A / B+ / B 四条下限。"; return res; }
            for (int i = 0; i < 4; i++)
                if (o.ManualLines[i] < 0 || o.ManualLines[i] > o.FullScore) { res.Message = $"{GradeConst.BandOrder[i]} 线要在 0–{o.FullScore:0.##} 之间。"; return res; }
            for (int i = 0; i < 3; i++)
                if (o.ManualLines[i] <= o.ManualLines[i + 1]) { res.Message = "等级分下限要从高到低：A+ > A > B+ > B。"; return res; }
        }
        bool manualTargets = o.TargetMode == "手填";
        if (manualTargets)
        {
            if (o.Targets == null || o.Targets.Length != 5) { res.Message = "手填目标人数需要 5 个值。"; return res; }
            var tErr = GradeCalculator.ValidateTargets(o.Targets);
            if (tErr.Length > 0) { res.Message = tErr; return res; }
        }
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        var exam = new GradeExam
        {
            Id = GradeStore.NewtonId("exam"),
            Title = title,
            NormalizedTitle = norm,
            Kind = (o.Kind ?? "平时小测").Trim(),
            Scope = (o.Scope ?? "班内平时").Trim(),
            IsJoint = (o.Scope ?? "").Trim() == "联考",
            Date = (o.Date ?? "").Trim(),
            CompositeMode = o.CreateComposite ? "重算" : "表内列",
            CreatedAt = now
        };
        book.Exams.Add(exam);

        int sheetsMade = 0;
        foreach (var cls in classes)
        {
            foreach (var subj in subjects)
            {
                var sh = new ExamSheet
                {
                    Id = GradeStore.NewtonId("sh"),
                    ExamId = exam.Id,
                    ClassKey = cls,
                    Kind = GradeConst.KindSubject,
                    Subject = subj,
                    FullScore = o.FullScore,
                    CriticalMargin = o.CriticalMargin,
                    ZeroCounts = book.Settings.CountZeroAsAttended,
                    TargetSource = GradeConst.TargetSourceDefault,
                    UpdatedAt = now,
                    Rows = new List<ScoreRow>()
                };
                if (manual)
                {
                    var tg = manualTargets && o.Targets != null ? (int?[])o.Targets.Clone() : new int?[5];
                    var lines = (decimal[])o.ManualLines!.Clone();
                    var warns = GradeCalculator.SetManualBands(book, sh, lines, tg, o.CriticalMargin, out _, out var tch, out var err);
                    if (err.Length > 0) { res.Message = err; return res; }
                    res.Warnings.AddRange(warns);
                    if (!manualTargets && tch) { sh.TargetSource = GradeConst.TargetSourceDefault; for (int i = 0; i < sh.Bands.Count; i++) sh.Bands[i].TargetCount = null; }
                }
                else
                {
                    int?[]? tg = manualTargets ? (int?[])o.Targets!.Clone() : null;
                    if (tg == null && o.TargetMode == "沿用上次")
                    {
                        var prev = book.Sheets.Where(s => s.ExamId != exam.Id && s.Kind == GradeConst.KindSubject
                                && s.ClassKey == cls && s.Subject == subj && s.Bands.Count >= 5)
                            .OrderByDescending(s => book.Exams.FirstOrDefault(e => e.Id == s.ExamId)?.Date ?? "", StringComparer.Ordinal)
                            .ThenByDescending(s => s.UpdatedAt, StringComparer.Ordinal).FirstOrDefault();
                        if (prev != null)
                        {
                            tg = prev.Bands.Take(5).Select(b => b.TargetCount).ToArray();
                            res.Warnings.Add($"{cls} {subj}：目标人数沿用上次（{book.Exams.FirstOrDefault(e => e.Id == prev.ExamId)?.Title ?? "上次考试"}）");
                        }
                    }
                    bool wantTable = (o.BandMode ?? "").Trim() == "读年级统计表";
                    decimal[]? tableLines = null;
                    if (wantTable && o.ImportedBandLines != null
                        && o.ImportedBandLines.TryGetValue(GradeConst.NormSubject(subj), out var readLines)
                        && readLines != null && readLines.Length == 4 && readLines.All(x => x >= 0 && x <= o.FullScore)
                        && readLines[0] > readLines[1] && readLines[1] > readLines[2] && readLines[2] > readLines[3])
                        tableLines = readLines;
                    if (wantTable && tableLines == null)
                        res.Warnings.Add($"{cls} {subj}：年级统计表里没有本科四条有效线，已回退为按本班实考折算（可在「等级分与目标…」手改）");
                    sh.Bands = tableLines != null
                        ? BuildTable(tableLines, manualTargets || tg != null ? tg ?? new int?[5] : new int?[5])
                        : (manualTargets || tg != null ? Build(ProvisionalLines(o.FullScore), tg ?? new int?[5]) : Provisional(o.FullScore));
                    sh.BandSource = tableLines != null ? GradeConst.BandSourceTable : GradeConst.BandSourceDefault;
                    if (manualTargets) sh.TargetSource = "手填";
                    else if (o.TargetMode == "沿用上次" && tg != null) sh.TargetSource = "沿用上次";
                }
                book.Sheets.Add(sh);
                sheetsMade++;
            }
        }
        res.Ok = true;
        res.ExamId = exam.Id;
        res.Sheets = sheetsMade;
        res.Message = $"已创建「{exam.Title}」：{classes.Count} 个班 × {subjects.Count} 科 = {sheetsMade} 份空成绩单（未录）。";
        return res;
    }

    static decimal[] ProvisionalLines(decimal full)
    {
        var lines = new[] { Q(full, 0.90m), Q(full, 0.80m), Q(full, 0.60m), Q(full, 0.40m) };
        lines[2] = Math.Min(lines[2], Q(full, 0.75m));
        lines[3] = Math.Min(lines[3], Q(full, 0.60m));
        return lines;
    }
}
