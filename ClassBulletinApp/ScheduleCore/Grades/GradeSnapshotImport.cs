using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>写入本机成绩册的结果（供界面汇报与测试断言）。</summary>
public class GradeSnapshotImportResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public int ExamsSelected { get; set; }
    public int ExamsCreated { get; set; }
    public int ExamsMerged { get; set; }
    public int SheetsCreated { get; set; }
    public int SheetsMerged { get; set; }
    public int StudentsAdded { get; set; }
    public int RowsAdded { get; set; }
    public int RowsFilled { get; set; }
    public int RowsKept { get; set; }
    public int TotalsImported { get; set; }
    public List<string> WrittenExamIds { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public string Summary =>
        $"已写入 {ExamsSelected} 场（新建 {ExamsCreated} · 合并 {ExamsMerged}）：新增学生 {StudentsAdded} 人 · 新增成绩 {RowsAdded} 条"
        + $" · 补齐 {RowsFilled} 条 · 保留本机已有 {RowsKept} 条"
        + (SheetsCreated + SheetsMerged > 0 ? $" · 成绩单 新建 {SheetsCreated} / 合并 {SheetsMerged}" : "");
}

/// <summary>
/// 离线交换包 → 本机成绩册写入（v1.8）：只允许「未脱敏」快照，用户勾选哪几场就写哪几场。
/// <para>同名考试（标题归一后相同）按<b>合并补缺</b>：保留本机已有分数 / 班级 / 科目，只补本机缺的学生与成绩；
/// 本机没有的考试整场新建（含等级线 / 总分等级线 / 总分）。</para>
/// <para>不写逐题矩阵、不碰辅导备注、不覆盖本机已有分数；写完由调用方保存并重建花名册。</para>
/// </summary>
public static class GradeSnapshotImporter
{
    public static GradeSnapshotImportResult Import(GradeBook book, GradeSnapshot snap, IEnumerable<int> examIndexes)
    {
        var res = new GradeSnapshotImportResult();
        if (book == null || snap == null) { res.Error = "成绩册或快照为空。"; return res; }
        if (snap.Masked)
        {
            res.Error = "该快照已脱敏（姓名 / 考号为打码值），只能核对查看，不能写入本机。请让导出方取消「导出前脱敏」后重新导出。";
            return res;
        }
        var idxs = (examIndexes ?? Enumerable.Empty<int>()).Distinct()
            .Where(i => i >= 0 && i < snap.Exams.Count).OrderBy(i => i).ToList();
        if (idxs.Count == 0) { res.Error = "没有选中要写入的考试。"; return res; }
        res.ExamsSelected = idxs.Count;
        GradeStore.Normalize(book);

        var stuByKey = BuildStudentMap(snap);
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        int filled = 0, kept = 0, rowsAdded = 0, totalsImported = 0, studentsAdded = 0;

        foreach (int idx in idxs)
        {
            var se = snap.Exams[idx];
            string title = (se.Title ?? "").Trim();
            string norm = GradeConst.NormExamTitle(title);
            if (norm.Length == 0)
            {
                res.Warnings.Add($"第 {idx + 1} 场考试缺少标题，已跳过。");
                continue;
            }

            var exam = book.Exams.FirstOrDefault(e => ExamMatches(e, norm));
            if (exam == null)
            {
                exam = new GradeExam
                {
                    Id = GradeStore.NewtonId("exam"),
                    Title = title,
                    NormalizedTitle = norm,
                    Kind = string.IsNullOrWhiteSpace(se.Kind) ? "其他" : se.Kind,
                    Scope = string.IsNullOrWhiteSpace(se.Scope) ? "市级统考" : se.Scope,
                    IsJoint = se.IsJoint,
                    Term = se.Term ?? "",
                    Date = se.Date ?? "",
                    CompositeMode = string.IsNullOrWhiteSpace(se.CompositeMode) ? "表内列" : se.CompositeMode,
                    CreatedAt = now,
                    TotalBands = CloneTotalBands(se.TotalBands)
                };
                book.Exams.Add(exam);
                res.ExamsCreated++;
            }
            else
            {
                res.ExamsMerged++;
                if (string.IsNullOrWhiteSpace(exam.Date) && !string.IsNullOrWhiteSpace(se.Date)) exam.Date = se.Date;
                if (string.IsNullOrWhiteSpace(exam.Kind) || exam.Kind == "其他")
                    if (!string.IsNullOrWhiteSpace(se.Kind)) exam.Kind = se.Kind;
                if (string.IsNullOrWhiteSpace(exam.Scope) && !string.IsNullOrWhiteSpace(se.Scope)) exam.Scope = se.Scope;
                if (string.IsNullOrWhiteSpace(exam.CompositeMode) && !string.IsNullOrWhiteSpace(se.CompositeMode)) exam.CompositeMode = se.CompositeMode;
                if (string.IsNullOrWhiteSpace(exam.Term) && !string.IsNullOrWhiteSpace(se.Term)) exam.Term = se.Term;
                if ((exam.TotalBands == null || exam.TotalBands.Count == 0) && se.TotalBands != null && se.TotalBands.Count > 0)
                    exam.TotalBands = CloneTotalBands(se.TotalBands);
                else if (se.TotalBands != null)
                {
                    exam.TotalBands ??= new List<ExamTotalBands>();
                    foreach (var tb in se.TotalBands)
                        if (!string.IsNullOrEmpty(tb.Key) && exam.TotalBands.All(x => x.Key != tb.Key))
                            exam.TotalBands.Add(CloneTotalBand(tb));
                }
            }
            res.WrittenExamIds.Add(exam.Id);

            // 快照键 →（本机学生 Id，仅限本场考试）；键带班级，避免同场跨班数据串位
            var stuMap = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var ss in se.Sheets ?? new List<SnapSheet>())
            {
                string cls = GradeConst.NormClass(ss.ClassKey ?? "");
                string subj = GradeConst.NormSubject(ss.Subject ?? "");
                if (cls.Length == 0 || subj.Length == 0)
                {
                    res.Warnings.Add($"「{title}」有一张成绩单缺班级或科目名，已跳过。");
                    continue;
                }

                var sheet = book.Sheets.FirstOrDefault(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
                    && s.ClassKey == cls && s.Subject == subj);
                bool newSheet = sheet == null;
                if (newSheet)
                {
                    sheet = new ExamSheet
                    {
                        Id = GradeStore.NewtonId("sh"), ExamId = exam.Id, ClassKey = cls,
                        Kind = GradeConst.KindSubject, Subject = subj,
                        FullScore = ss.FullScore > 0 ? ss.FullScore : 100m,
                        BandSource = string.IsNullOrWhiteSpace(ss.BandSource) ? GradeConst.BandSourceDefault : ss.BandSource,
                        BandVersion = ss.BandVersion ?? "",
                        Bands = CloneBands(ss.Bands),
                        TargetSource = string.IsNullOrWhiteSpace(ss.TargetSource) ? GradeConst.TargetSourceDefault : ss.TargetSource,
                        CriticalMargin = ss.CriticalMargin > 0 ? ss.CriticalMargin : book.Settings.CriticalMargin,
                        ZeroCounts = ss.ZeroCounts,
                        UpdatedAt = now
                    };
                    book.Sheets.Add(sheet);
                    res.SheetsCreated++;
                }
                else
                {
                    res.SheetsMerged++;
                    if ((sheet.Bands == null || sheet.Bands.Count == 0) && ss.Bands != null && ss.Bands.Count > 0)
                        sheet.Bands = CloneBands(ss.Bands);
                    if (sheet.FullScore <= 0 && ss.FullScore > 0) sheet.FullScore = ss.FullScore;
                    if (string.IsNullOrWhiteSpace(sheet.BandSource) && !string.IsNullOrWhiteSpace(ss.BandSource)) sheet.BandSource = ss.BandSource;
                    if (string.IsNullOrWhiteSpace(sheet.BandVersion) && !string.IsNullOrWhiteSpace(ss.BandVersion)) sheet.BandVersion = ss.BandVersion;
                    if (string.IsNullOrWhiteSpace(sheet.TargetSource) && !string.IsNullOrWhiteSpace(ss.TargetSource)) sheet.TargetSource = ss.TargetSource;
                    if (sheet.CriticalMargin <= 0 && ss.CriticalMargin > 0) sheet.CriticalMargin = ss.CriticalMargin;
                    sheet.Rows ??= new List<ScoreRow>();
                }

                int sheetKeptDiff = 0;
                foreach (var sr in ss.Rows ?? new List<SnapRow>())
                {
                    if (!stuByKey.TryGetValue(sr.StudentKey ?? "", out var ssStu)) continue;
                    string sid = EnsureLocalStudent(book, exam, cls, sr.StudentKey ?? "", ssStu, stuMap, ref studentsAdded);
                    var row = sheet.Rows.FirstOrDefault(r => r.StudentId == sid);
                    if (row == null)
                    {
                        sheet.Rows.Add(new ScoreRow
                        {
                            StudentId = sid, Score = sr.Score, Status = NormStatus(sr.Status),
                            ClassRank = sr.Rank, SchoolRank = sr.SchoolRank, LeagueRank = sr.LeagueRank,
                            BandFromSource = string.IsNullOrWhiteSpace(sr.Band) ? null : sr.Band,
                            BandVersion = ss.BandVersion ?? "", GradePoint = sr.GradePoint
                        });
                        rowsAdded++;
                    }
                    else
                    {
                        // 本机已有明确状态（缺考 / 免考）或已有不同分数 → 整行保留本机值，不拿快照的名次 / 等级去套
                        bool localFixed = row.Status == GradeConst.StatusAbsent || row.Status == GradeConst.StatusExempt;
                        bool scoreConflict = row.Score != null && sr.Score != null && row.Score.Value != sr.Score.Value;
                        if (localFixed || scoreConflict)
                        {
                            kept++;
                            if (scoreConflict) sheetKeptDiff++;
                            continue;
                        }
                        bool didFill = false;
                        if (row.Score == null && sr.Score != null) { row.Score = sr.Score; didFill = true; }
                        if ((string.IsNullOrWhiteSpace(row.Status) || row.Status == GradeConst.StatusEmpty)
                            && !string.IsNullOrWhiteSpace(sr.Status) && row.Status != sr.Status)
                        {
                            row.Status = NormStatus(sr.Status); didFill = true;
                        }
                        if (row.ClassRank == null && sr.Rank != null) { row.ClassRank = sr.Rank; didFill = true; }
                        if (row.SchoolRank == null && sr.SchoolRank != null) { row.SchoolRank = sr.SchoolRank; didFill = true; }
                        if (row.LeagueRank == null && sr.LeagueRank != null) { row.LeagueRank = sr.LeagueRank; didFill = true; }
                        if (string.IsNullOrWhiteSpace(row.BandFromSource) && !string.IsNullOrWhiteSpace(sr.Band))
                        { row.BandFromSource = sr.Band; didFill = true; }
                        if (string.IsNullOrWhiteSpace(row.BandVersion) && !string.IsNullOrWhiteSpace(ss.BandVersion))
                            row.BandVersion = ss.BandVersion;
                        if (row.GradePoint == null && sr.GradePoint != null) { row.GradePoint = sr.GradePoint; didFill = true; }
                        if (didFill) filled++;
                        else kept++;
                    }
                }
                if (sheetKeptDiff > 0)
                    res.Warnings.Add($"「{exam.Title}」{cls} {subj}：{sheetKeptDiff} 条本机已有分数与快照不同，已保留本机值。");
                sheet.UpdatedAt = now;
            }

            // 总分（v2 快照）：按学生合并补缺——本机已有该生总分保持本机，缺的学生补上快照总分
            foreach (var grp in (se.Totals ?? new List<SnapTotal>())
                         .GroupBy(t => GradeConst.NormClass(t.ClassKey ?? "")).Where(g => g.Key.Length > 0))
            {
                foreach (var st in grp)
                {
                    if (!stuByKey.TryGetValue(st.StudentKey ?? "", out var ssStu)) continue;
                    string sid = EnsureLocalStudent(book, exam, grp.Key, st.StudentKey ?? "", ssStu, stuMap, ref studentsAdded);
                    if (book.Totals.Any(t => t.ExamId == exam.Id && t.ClassKey == grp.Key && t.StudentId == sid)) continue;
                    book.Totals.Add(new ExamTotal
                    {
                        ExamId = exam.Id, ClassKey = grp.Key, StudentId = sid,
                        TotalA = st.TotalA, TotalB = st.TotalB, TotalRaw = st.TotalRaw, GradePointTotal = st.GradePointTotal,
                        ClassRankA = st.ClassRankA, ClassRankB = st.ClassRankB, ClassRankRaw = st.ClassRankRaw,
                        SchoolRankA = st.SchoolRankA, SchoolRankB = st.SchoolRankB, SchoolRankRaw = st.SchoolRankRaw,
                        LeagueRankA = st.LeagueRankA, LeagueRankB = st.LeagueRankB, LeagueRankRaw = st.LeagueRankRaw,
                        Partial = st.Partial, Missing = (st.Missing ?? new List<string>()).ToList()
                    });
                    totalsImported++;
                }
            }
            // 仍缺总分的班按本机规则由单科现算（已有总分 / 快照总分的班自动跳过）
            GradeImporter.RecomputeTotals(book, exam);
        }

        res.StudentsAdded = studentsAdded;
        res.RowsAdded = rowsAdded;
        res.RowsFilled = filled;
        res.RowsKept = kept;
        res.TotalsImported = totalsImported;
        if (res.ExamsCreated > 0 || rowsAdded > 0 || filled > 0 || totalsImported > 0)
            GradeRoster.Rebuild(book);
        res.Ok = true;
        return res;
    }

    static bool ExamMatches(GradeExam e, string norm)
        => GradeConst.NormExamTitle(e.NormalizedTitle.Length > 0 ? e.NormalizedTitle : e.Title) == norm;

    static Dictionary<string, SnapStudent> BuildStudentMap(GradeSnapshot snap)
    {
        var map = new Dictionary<string, SnapStudent>(StringComparer.Ordinal);
        var list = snap.Students ?? new List<SnapStudent>();
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            string key = string.IsNullOrWhiteSpace(s.Key) ? $"S{i + 1:0000}" : s.Key;
            map[key] = s;
        }
        return map;
    }

    static string EnsureLocalStudent(GradeBook book, GradeExam exam, string cls, string snapKey,
        SnapStudent ss, Dictionary<string, string> stuMap, ref int studentsAdded)
    {
        string mapKey = snapKey + "\u0001" + cls;
        if (stuMap.TryGetValue(mapKey, out var hit)) return hit;

        string name = (ss.Name ?? "").Trim();
        string no = (ss.ExamNo ?? "").Trim();
        string id = GradeConst.StudentId(exam.Id, cls, no, name);
        var st = book.Students.FirstOrDefault(s => s.Id == id);
        if (st == null)
        {
            // 兼容本机已有同场同班同名学生（考号为空 / 写法不同）：复用，不制造重名双份
            st = book.Students.FirstOrDefault(s =>
                s.Id.StartsWith(exam.Id + "|", StringComparison.Ordinal)
                && s.ClassKey == cls && s.Name == name
                && (s.ExamNo.Length == 0 || no.Length == 0 || s.ExamNo == no));
        }
        if (st == null)
        {
            st = new GradeStudent
            {
                Id = id, ClassKey = cls, ExamNo = no, Name = name, Active = true,
                StableId = ss.StableId ?? ""
            };
            book.Students.Add(st);
            studentsAdded++;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(st.Name)) st.Name = name;
            if (string.IsNullOrWhiteSpace(st.ExamNo)) st.ExamNo = no;
            if (string.IsNullOrWhiteSpace(st.ClassKey)) st.ClassKey = cls;
            if (string.IsNullOrWhiteSpace(st.StableId) && !string.IsNullOrWhiteSpace(ss.StableId)) st.StableId = ss.StableId;
            st.Active = true;
        }
        stuMap[mapKey] = st.Id;
        return st.Id;
    }

    static string NormStatus(string? s) => string.IsNullOrWhiteSpace(s) ? GradeConst.StatusOk : s!;

    static List<Band> CloneBands(IEnumerable<Band>? bands)
        => (bands ?? Enumerable.Empty<Band>()).Select(b => new Band
        {
            Name = b.Name, MinScore = b.MinScore, BandText = b.BandText,
            Direction = b.Direction, TargetCount = b.TargetCount
        }).ToList();

    static ExamTotalBands CloneTotalBand(ExamTotalBands tb) => new()
    {
        Key = tb.Key, Name = tb.Name, Source = tb.Source,
        Bands = CloneBands(tb.Bands), UpdatedAt = tb.UpdatedAt
    };

    static List<ExamTotalBands> CloneTotalBands(IEnumerable<ExamTotalBands>? bands)
        => (bands ?? Enumerable.Empty<ExamTotalBands>()).Select(CloneTotalBand).ToList();
}
