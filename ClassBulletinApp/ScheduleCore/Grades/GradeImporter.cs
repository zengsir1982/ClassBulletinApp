using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using ScheduleCore.Services;

namespace ScheduleCore.Grades;

public class ImportSummary
{
    public bool Ok { get; set; } = true;
    public string Template { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> Warnings { get; set; } = new();
    public string ExamId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public string Subject { get; set; } = "";
    public int Rows { get; set; }
    public int Classes { get; set; }
    public bool Merged { get; set; }
    public bool CreatedExam { get; set; }
    /// <summary>本场考试时间（yyyy-MM-dd / yyyy-MM），空 = 没识别到（成长轨迹时间轴需要，应提醒用户补）。</summary>
    public string ExamDate { get; set; } = "";
    /// <summary>考试时间来源：手动指定 / 考试标题 / 文件名 / 表内单元格 / 空。</summary>
    public string DateSource { get; set; } = "";
    public string? FullScoreTemplateId { get; set; }
    public List<ItemDef> Items { get; set; } = new();
    public int Actual { get; set; }
    public double Mean { get; set; }
    public string ItemSetId { get; set; } = "";
}

public class ImportOptions
{
    /// <summary>T5：强制用某套满分模板（null = 自动挑最贴合的一套）。</summary>
    public string? FullScoreTemplateId { get; set; }
    /// <summary>T7：把等级线绑到哪场考试。</summary>
    public string? BandExamId { get; set; }
    /// <summary>T7：各指标满分（指标 → 满分），可空。</summary>
    public Dictionary<string, decimal>? FullScores { get; set; }
    /// <summary>考试时间（yyyy-MM-dd 或 yyyy-MM）。非空则优先用它；为空则自动识别（标题 / 文件名 / 表内单元格）。</summary>
    public string? ExamDate { get; set; }
    /// <summary>v1.4：把成绩强制并入指定考次（新建考试弹窗里已先建好考次 → 按所选名称归入该场，不再按表内标题另建考次）。</summary>
    public string? TargetExamId { get; set; }
}

/// <summary>v1.4：只读探针结果——新建考试弹窗里导入成绩表时，自动回填考试名称 / 日期 / 班级 / 科目。</summary>
public class SheetProbeInfo
{
    public string Template { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Date { get; set; } = "";
    public string DateSource { get; set; } = "";
    public List<string> Subjects { get; set; } = new();
    public List<string> Classes { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>导入时考试时间的来源（给界面提示用）。</summary>
public static class ExamDateSource
{
    public const string Options = "手动指定";
    public const string Title = "考试标题";
    public const string FileName = "文件名";
    public const string Cell = "表内单元格";
    public const string Empty = "";
}

/// <summary>
/// 只读解析年级统计表（T7）的四条等级线：科目（归一后）→ A+ / A / B+ / B 下限。
/// <para>新建考试时直接读 Excel 用；导入到已有考次仍走 <see cref="GradeImporter.ImportBands"/>。</para>
/// </summary>
public class BandTableInfo
{
    public string Path { get; set; } = "";
    /// <summary>表内「年级」列的值（如 八年级）；没有则空（v1.2f）。</summary>
    public string Grade { get; set; } = "";
    /// <summary>各指标等级线：科目（归一后）→ A+ / A / B+ / B 下限。</summary>
    public Dictionary<string, decimal[]> Lines { get; set; } = new();
    /// <summary>表内「平均分」行（指标 → 平均分），只作对照参考（v1.2f）。</summary>
    public Dictionary<string, decimal> Avg { get; set; } = new();
    public List<string> Subjects => Lines.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
    /// <summary>总分等级线的键（总分A / 总分B / 总分）——会写到考次的合成总分上。</summary>
    public static bool IsTotalKey(string key) => key is "总分A" or "总分B" or "总分";
    public string PreviewText => string.Join("；", Lines.OrderBy(kv => kv.Key, StringComparer.Ordinal)
        .Select(kv => $"{kv.Key} A+≥{kv.Value[0]:0.##} / A≥{kv.Value[1]:0.##} / B+≥{kv.Value[2]:0.##} / B≥{kv.Value[3]:0.##}"));
}

/// <summary>
/// 成绩表导入（v0.7）：
/// T5 单科逐题表（29 列式，任意科）；T6 考生成绩表（54 / 59 列，N 组 × 5 列）；T7 等级分数线表。
/// 同场考试按「归一标题」去重合并；同场 G / 无 G 等级以先导入版本的等级列为准。
/// </summary>
public static class GradeImporter
{
    static readonly Regex ItemRe = new(@"^([一二三四五六七八九十]+)[.．](\d+)(?:-(\d+))?$", RegexOptions.Compiled);

    // ── 小工具 ───────────────────────────────────────────────
    static string S(IXLWorksheet ws, int r, int c) => ws.Cell(r, c).GetString().Trim();

    // ── 考试时间识别（v1.2）：标题 / 文件名 / 表内单元格 ──────
    static readonly Regex DateFullRe = new(@"(\d{4})\s*[-/.年]\s*(\d{1,2})\s*[-/.月]\s*(\d{1,2})\s*日?", RegexOptions.Compiled);
    static readonly Regex DateMonthRe = new(@"(\d{4})\s*[-/.年]\s*(\d{1,2})\s*月?", RegexOptions.Compiled);

    /// <summary>
    /// 从一段文本里抓考试时间。支持：2026年4月10日 / 2026-04-10 / 2026/4/8 / 2026.04 / 2026年4月 / 2026-04。
    /// 优先完整日期（yyyy-MM-dd，成长轨迹时间轴更准），退而求其次年月（yyyy-MM）；抓不到返回空。
    /// </summary>
    public static string ParseExamDate(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return "";
        var m = DateFullRe.Match(t);
        if (m.Success)
        {
            int y = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value), d = int.Parse(m.Groups[3].Value);
            if (y is >= 1990 and <= 2100 && mo is >= 1 and <= 12 && d is >= 1 and <= 31)
                return $"{y:0000}-{mo:00}-{d:00}";
        }
        m = DateMonthRe.Match(t);
        if (m.Success)
        {
            int y = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value);
            if (y is >= 1990 and <= 2100 && mo is >= 1 and <= 12)
                return $"{y:0000}-{mo:00}";
        }
        return "";
    }

    /// <summary>
    /// 扫表内单元格（前 8 行 × 前 12 列）找考试时间。除文本外也认 Excel 真日期单元格。
    /// 返回（日期, 来源）；抓不到日期则来源为空。
    /// </summary>
    static (string Date, string Source) DetectDateFromSheet(IXLWorksheet ws)
    {
        if (ws == null) return ("", "");
        int rows = Math.Min(8, ws.LastRowUsed()?.RowNumber() ?? 0);
        int cols = Math.Min(12, ws.LastColumnUsed()?.ColumnNumber() ?? 0);
        for (int r = 1; r <= rows; r++)
        {
            for (int c = 1; c <= cols; c++)
            {
                var cell = ws.Cell(r, c);
                // Excel 真日期 / 时间单元格
                if (cell.DataType == XLDataType.DateTime)
                {
                    try
                    {
                        var dt = cell.GetDateTime();
                        if (dt.Year is >= 1990 and <= 2100)
                            return ($"{dt.Year:0000}-{dt.Month:00}-{dt.Day:00}", ExamDateSource.Cell);
                    }
                    catch { }
                }
                var s = cell.GetString().Trim();
                if (s.Length == 0) continue;
                var d = ParseExamDate(s);
                if (d.Length > 0) return (d, ExamDateSource.Cell);
            }
        }
        return ("", "");
    }

    /// <summary>
    /// 考试时间综合识别：手动指定 → 标题 → 文件名 → 表内单元格。
    /// 返回（yyyy-MM-dd / yyyy-MM / 空, 来源）。
    /// </summary>
    public static (string Date, string Source) DetectExamDate(string? title, string? fileName, IXLWorksheet? ws, string? overrideDate = null)
    {
        var o = ParseExamDate(overrideDate);
        if (o.Length > 0) return (o, ExamDateSource.Options);
        var t = ParseExamDate(title);
        if (t.Length > 0) return (t, ExamDateSource.Title);
        var f = ParseExamDate(Path.GetFileNameWithoutExtension(fileName ?? ""));
        if (f.Length > 0) return (f, ExamDateSource.FileName);
        if (ws != null)
        {
            var c = DetectDateFromSheet(ws);
            if (c.Date.Length > 0) return c;
        }
        return ("", "");
    }

    static decimal? Dec(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var v = s!.Trim().Replace(",", "");
        if (v is "-" or "—" or "－" or "缺考" or "缺" or "/" or "\\") return null;
        if (decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        if (decimal.TryParse(v, NumberStyles.Number, CultureInfo.GetCultureInfo("zh-CN"), out d)) return d;
        return null;
    }

    static int? Int(string? s)
    {
        var d = Dec(s);
        return d == null ? null : (int)Math.Round(d.Value, MidpointRounding.AwayFromZero);
    }

    static string KindOf(string title)
    {
        if (title.Contains("期中")) return "期中";
        if (title.Contains("期末")) return "期末";
        if (title.Contains("月考")) return "月考";
        if (title.Contains("单元")) return "单元测";
        if (title.Contains("周测")) return "周测";
        if (title.Contains("平时")) return "平时小测";
        return "其他";
    }

    static string GradePrefix(string title)
    {
        if (title.Contains("七年级")) return "七年级";
        if (title.Contains("八年级")) return "八年级";
        if (title.Contains("九年级")) return "九年级";
        return "";
    }

    static string FixClass(string raw, string title)
    {
        var c = GradeConst.NormClass(raw);
        var g = GradePrefix(title);
        if (g.Length > 0 && Regex.IsMatch(c, @"^\d+班$")) return g + c;
        return c;
    }

    static bool HasMerged(IXLWorksheet ws, int row, int col)
        => ws.MergedRanges.Any(m => m.RangeAddress.FirstAddress.RowNumber <= row && m.RangeAddress.LastAddress.RowNumber >= row
            && m.RangeAddress.FirstAddress.ColumnNumber <= col && m.RangeAddress.LastAddress.ColumnNumber >= col
            && !(m.RangeAddress.FirstAddress.RowNumber == row && m.RangeAddress.FirstAddress.ColumnNumber == col));

    // ── 模板识别 ─────────────────────────────────────────────
    public static string DetectTemplate(string path) => DetectTemplate(path, out _);

    /// <summary>模板识别；无法读取文件时 <paramref name="readError"/> 给出可读原因（不再把异常吞成「认不出」）。</summary>
    public static string DetectTemplate(string path, out string readError)
    {
        readError = "";
        try
        {
            using var wb = ExcelFile.OpenRead(path);

            // 0) 起点指标（T8，默认不接）：任一表里出现「A+起点 / A起点 / B+起点 / B起点」矩阵头。
            //    只做识别与拒导提示；要真正导入目标人数必须走 ImportStartTargets（老师明确选择）。
            foreach (var wsx in wb.Worksheets)
            {
                int lr = Math.Min(wsx.LastRowUsed()?.RowNumber() ?? 0, 12);
                int lc = Math.Min(wsx.LastColumnUsed()?.ColumnNumber() ?? 0, 60);
                bool found = false;
                for (int r = 1; r <= lr && !found; r++)
                    for (int c = 1; c <= lc; c++)
                    {
                        var v = S(wsx, r, c).Replace(" ", "");
                        if (v == "A+起点" || v == "A起点" || v == "B+起点" || v == "B起点") { found = true; break; }
                    }
                if (found) return "T8";
            }

            // 1) 单科逐题表（T5）/ 考生成绩表（T6）：表头有 考号 + 姓名。
            //    v1.2e：只有「下一行有得分」才算 T6；只有「同一行有成绩列」才算 T5 ——
            //    否则可能只是「班级|考号|姓名|语文|等级|数学|等级…」这类简明成绩表（交 T9，不再错判成 T5/T7）。
            var ws0 = wb.Worksheets.First();
            int lastRow = Math.Min(ws0.LastRowUsed()?.RowNumber() ?? 0, 10);
            int lastCol = Math.Min(ws0.LastColumnUsed()?.ColumnNumber() ?? 0, 80);
            for (int r = 1; r <= lastRow; r++)
            {
                bool hasNo = false, hasNm = false, hasScoreCol = false;
                for (int c = 1; c <= lastCol; c++)
                {
                    var v = S(ws0, r, c);
                    if (v == "考号") hasNo = true;
                    if (v == "姓名") hasNm = true;
                    if (v == "成绩") hasScoreCol = true;
                }
                if (!hasNo || !hasNm) continue;
                // 下一行有「得分」→ 考生成绩表（N 组 × 5 列）
                bool subDie = false;
                for (int c = 1; c <= lastCol; c++)
                    if (r + 1 <= lastRow && S(ws0, r + 1, c) == "得分") { subDie = true; break; }
                if (subDie) return "T6";
                if (hasScoreCol) return "T5";
            }

            // 2) 简明成绩表（T9）：表头有 班级 + 姓名 + 至少一列科目成绩，例如
            //    「序号|班级|姓名|性别|语文|数学|英语」或「班级|考号|姓名|语文|等级|数学|等级|英语笔试|英语听说|英语总分|…|总分|等级」。
            //    任意一张表命中即可（一个班一表 / 全年级一表都行）。
            foreach (var ws in wb.Worksheets)
            {
                var h = FindSimpleHeader(ws);
                if (h != null && h.SubjectCols.Count > 0) return "T9";
            }

            // 3) 等级分数线表（T7）：第一张表里有「等级」列 + 至少 2 个指标表头（总分A/总分/语文…），
            //    且其下 B+ 行 / B 行有值。只看第一张表（ImportBands 也只读第一张），
            //    避免把「教师达标统计表」里夹带的分数线 sheet 当成可导入的线表。
            //    v1.2e：表头同时带「姓名 / 班级」的是学生成绩表（等级列夹在科目之间），不是线表 → 不再误判 T7。
            string[] indNames = { "总分A", "总分B", "总分", "语文", "数学", "英语", "物理", "化学", "生物", "历史", "地理", "道法", "政治", "道德与法治", "体育" };
            {
                var ws = wb.Worksheets.First();
                int lr = Math.Min(ws.LastRowUsed()?.RowNumber() ?? 0, 30);
                int lc = Math.Min(ws.LastColumnUsed()?.ColumnNumber() ?? 0, 60);
                for (int r = 1; r <= Math.Min(8, lr); r++)
                {
                    int cBand = 0, ind = 0;
                    bool hasStudentCol = false;
                    for (int c = 1; c <= lc; c++)
                    {
                        var v = S(ws, r, c);
                        if (v == "等级") cBand = c;
                        else if (indNames.Contains(v)) ind++;
                        if (v == "姓名" || v == "班级") hasStudentCol = true;
                    }
                    if (cBand == 0 || ind < 2 || hasStudentCol) continue;
                    bool bp = false, b = false;
                    for (int rr = r + 1; rr <= lr; rr++)
                    {
                        var v = S(ws, rr, cBand).Replace(" ", "");
                        if (v == "B+") bp = true;
                        else if (v == "B") b = true;
                    }
                    if (bp && b) return "T7";
                }
            }
        }
        catch (Exception ex) { readError = ExcelFile.Explain(ex); }
        return "未知";
    }

    /// <summary>自动识别并导入（T5 / T6 / T9；T7 请用 ImportBands）。</summary>
    public static ImportSummary Import(string path, GradeBook book, ImportOptions? opt = null)
    {
        opt ??= new ImportOptions();
        GradeStore.Normalize(book);
        try
        {
            var tpl = DetectTemplate(path, out string readErr);
            if (tpl == "未知" && readErr.Length > 0)
                return new ImportSummary { Ok = false, Template = "错误", Message = $"读取失败：{readErr}" };
            return tpl switch
            {
                "T5" => ImportItemSheet(path, book, opt),
                "T6" => ImportMasterSheet(path, book, opt),
                "T7" => ImportBands(path, book, opt),
                "T9" => ImportSimpleScores(path, book, opt),
                "T8" => new ImportSummary
                {
                    Ok = false, Template = "T8 起点指标",
                    Message = "这张表含「起点指标」（《教师达标统计表》/《起点计算》同版）：默认不接，不会自动当目标人数导入（教师考核本身也不进本模块）。" +
                              "若确实要把「起点指标」当目标人数用，请点「导入起点目标…」并确认（起点 = 上一次基线人数，不是本次目标）。"
                },
                _ => new ImportSummary { Ok = false, Template = "未知", Message = "认不出这张表的版式（支持：单科逐题表 / 考生成绩表 / 等级分数线表 / 简明成绩表）" }
            };
        }
        catch (Exception ex)
        {
            return new ImportSummary { Ok = false, Template = "错误", Message = "导入失败：" + ex.Message };
        }
    }

    // ── 学生 / 考次 ────────────────────────────────────────────
    static GradeStudent EnsureStudent(GradeBook book, GradeExam exam, string classKey, string examNo, string name)
    {
        // v0.8 修正：考号跨年级 / 跨届会重复，主键 = 考次 + 班级 + 考号（见 GradeConst.StudentId）
        string id = GradeConst.StudentId(exam.Id, classKey, examNo, name);
        var st = book.Students.FirstOrDefault(s => s.Id == id);
        if (st == null)
        {
            st = new GradeStudent { Id = id, ClassKey = classKey, ExamNo = examNo, Name = name, Active = true };
            book.Students.Add(st);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(classKey)) st.ClassKey = classKey;
            if (!string.IsNullOrWhiteSpace(name)) st.Name = name;
            st.Active = true;
        }
        return st;
    }

    static GradeExam EnsureExam(GradeBook book, string rawTitle, string fileName, out bool created, out string dateSource,
        List<string> warnings, IXLWorksheet? ws = null, string? overrideDate = null, string? forceExamId = null)
    {
        var title = (rawTitle ?? "").Trim();
        if (title.Length == 0) title = Path.GetFileNameWithoutExtension(fileName);
        var norm = GradeConst.NormExamTitle(title);
        var exam = !string.IsNullOrEmpty(forceExamId) ? book.Exams.FirstOrDefault(e => e.Id == forceExamId) : null;
        bool forced = exam != null;
        exam ??= book.Exams.FirstOrDefault(e => e.NormalizedTitle == norm);
        created = false;
        // v1.2：考试时间识别（手动指定 → 标题 → 文件名 → 表内单元格），成长轨迹时间轴靠它
        var (detectedDate, detectedSrc) = DetectExamDate(title, fileName, ws, overrideDate);
        dateSource = detectedSrc;
        if (exam == null)
        {
            bool joint = Regex.IsMatch(fileName, @"[（(]G[)）]") || Regex.IsMatch(title, @"[（(]G[)）]");
            exam = new GradeExam
            {
                Id = GradeStore.NewtonId("exam"),
                Title = title,
                NormalizedTitle = norm,
                Kind = KindOf(title),
                Scope = joint ? "联考" : "市级统考",
                IsJoint = joint,
                Term = title.Contains("第二学期") ? "第二学期" : (title.Contains("第一学期") || title.Contains("上学期") ? "第一学期" : ""),
                Date = detectedDate,
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            };
            book.Exams.Add(exam);
            created = true;
        }
        else
        {
            // 已存在的考次：没日期就补上识别到的；有日期且识别到的更完整（有「日」）也升级
            if (exam.Date.Length == 0 && detectedDate.Length > 0) exam.Date = detectedDate;
            else if (exam.Date.Length == 7 && detectedDate.Length == 10) exam.Date = detectedDate;
            if (!forced && exam.Title != title)
            {
                // 合并别名：保留第一次的标题
                if (!warnings.Any(w => w.Contains("同场考试")))
                    warnings.Add($"同场考试「{norm}」已存在（标题：{exam.Title}），本次按合并处理");
            }
        }
        return exam;
    }

    static string BandVersionOf(string fileName)
        => Regex.IsMatch(fileName, @"[（(]G[)）]") ? "G" : "无G";

    static ExamSheet EnsureSheet(GradeBook book, GradeExam exam, string classKey, string subject, decimal fullScore, string bandSource, string bandVersion)
    {
        var sh = book.Sheets.FirstOrDefault(s => s.ExamId == exam.Id && s.ClassKey == classKey && s.Kind == GradeConst.KindSubject && s.Subject == subject);
        if (sh == null)
        {
            sh = new ExamSheet
            {
                Id = GradeStore.NewtonId("sh"),
                ExamId = exam.Id,
                ClassKey = classKey,
                Kind = GradeConst.KindSubject,
                Subject = subject,
                FullScore = fullScore,
                BandSource = bandSource,
                BandVersion = bandVersion,
                CriticalMargin = book.Settings.CriticalMargin,
                ZeroCounts = book.Settings.CountZeroAsAttended,
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            };
            book.Sheets.Add(sh);
        }
        return sh;
    }

    // ── T5 单科逐题成绩表 ─────────────────────────────────────
    static ImportSummary ImportItemSheet(string path, GradeBook book, ImportOptions opt)
    {
        var sum = new ImportSummary { Template = "T5 单科逐题表" };
        var fileName = Path.GetFileName(path);
        using var wb = ExcelFile.OpenRead(path);
        var ws = wb.Worksheets.First();
        int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;

        // 找表头行：同时含「考号」「姓名」「成绩」
        int hdr = 0;
        for (int r = 1; r <= Math.Min(8, lastRow) && hdr == 0; r++)
        {
            bool a = false, b = false, c = false;
            for (int col = 1; col <= lastCol; col++)
            {
                var v = S(ws, r, col);
                if (v == "考号") a = true;
                if (v == "姓名") b = true;
                if (v == "成绩") c = true;
            }
            if (a && b && c) hdr = r;
        }
        if (hdr == 0) { sum.Ok = false; sum.Message = "找不到表头（需要同时有 考号 / 姓名 / 成绩）"; return sum; }

        // 是否有次表头（排名 分 班级 / 学校）
        bool hasSub = false;
        for (int col = 1; col <= lastCol; col++)
        {
            var v = S(ws, hdr + 1, col);
            if (v is "班级" or "学校" && S(ws, hdr, col).StartsWith("排名")) hasSub = true;
        }
        int dataStart = hdr + (hasSub ? 2 : 1);

        int cSchool = 0, cClass = 0, cNo = 0, cName = 0, cSubject = 0, cScore = 0, cRankCls = 0, cRankSch = 0, cP1 = 0, cP2 = 0;
        var itemCols = new List<(int Col, string Code, int From, int To)>();
        for (int col = 1; col <= lastCol; col++)
        {
            var v = S(ws, hdr, col);
            var sub = hasSub ? S(ws, hdr + 1, col) : "";
            if (v == "学校") { if (cSchool == 0) cSchool = col; }
            else if (v == "班级") { if (cClass == 0) cClass = col; }
            else if (v == "考号") cNo = col;
            else if (v == "姓名") cName = col;
            else if (v == "科目") cSubject = col;
            else if (v == "成绩") cScore = col;
            else if (v.StartsWith("排名"))
            {
                if (sub == "班级" || (hasSub == false && cRankCls == 0)) cRankCls = col;
                else if (sub == "学校" || cRankSch == 0) cRankSch = col;
            }
            else if (v.Contains("卷1")) cP1 = col;
            else if (v.Contains("卷2")) cP2 = col;
            else
            {
                var m = ItemRe.Match(v);
                if (m.Success)
                {
                    var code = v.Replace('．', '.');
                    int from = int.Parse(m.Groups[2].Value);
                    int to = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : from;
                    itemCols.Add((col, code, from, to));
                }
            }
        }
        if (itemCols.Count < 5 || cScore == 0 || cNo == 0)
        {
            sum.Ok = false; sum.Message = $"逐题列只认出 {itemCols.Count} 列（需要 ≥ 5 列，如 一.1 / 一.11-15）；请确认是单科逐题表";
            return sum;
        }

        // 先读原始行（数据）
        var raw = new List<(int Row, string ClassRaw, string ExamNo, string Name, string Subject, decimal Score, decimal? P1, decimal? P2, int? RCls, int? RSch, List<decimal?> Items)>();
        for (int r = dataStart; r <= lastRow; r++)
        {
            var no = cNo > 0 ? S(ws, r, cNo) : "";
            var nm = cName > 0 ? S(ws, r, cName) : "";
            if (no.Length == 0 && nm.Length == 0) continue;
            var scTxt = S(ws, r, cScore);
            var sc = Dec(scTxt);
            if (sc == null) continue;
            var cellScores = new List<decimal?>();
            foreach (var ic in itemCols) cellScores.Add(Dec(S(ws, r, ic.Col)) ?? 0m);
            raw.Add((r, cClass > 0 ? S(ws, r, cClass) : "", no, nm, cSubject > 0 ? GradeConst.NormSubject(S(ws, r, cSubject)) : "",
                sc.Value, cP1 > 0 ? Dec(S(ws, r, cP1)) : null, cP2 > 0 ? Dec(S(ws, r, cP2)) : null,
                cRankCls > 0 ? Int(S(ws, r, cRankCls)) : null, cRankSch > 0 ? Int(S(ws, r, cRankSch)) : null, cellScores));
        }
        if (raw.Count == 0) { sum.Ok = false; sum.Message = "没有读到有效数据行"; return sum; }

        // 满分推断：每列最大 + 模板优先
        var maxes = new decimal[itemCols.Count];
        foreach (var rw in raw)
            for (int i = 0; i < itemCols.Count; i++)
                if (rw.Items[i].HasValue && rw.Items[i]!.Value > maxes[i]) maxes[i] = rw.Items[i]!.Value;

        FullScoreTemplate? tpl = null;
        if (!string.IsNullOrEmpty(opt.FullScoreTemplateId))
            tpl = book.FullScoreTemplates.FirstOrDefault(t => t.Id == opt.FullScoreTemplateId);
        // 强制模板也要求列结构一致且每列满分 ≥ 本次观测最大值（否则忽略，回退自动 / 推断）
        if (tpl != null && (tpl.Items.Count != itemCols.Count
                            || tpl.Items.Where((it, i) => it.Code != itemCols[i].Code).Any()
                            || tpl.Items.Where((it, i) => it.FullScore < maxes[i]).Any()))
            tpl = null;
        if (tpl == null)
        {
            // 自动挑「所有列满分 ≥ 观测最大值」且总余量最小的模板
            tpl = book.FullScoreTemplates
                .Where(t => t.Items.Count == itemCols.Count
                            && t.Items.Select((it, i) => it.Code == itemCols[i].Code).All(x => x)
                            && t.Items.Select((it, i) => it.FullScore >= maxes[i]).All(x => x))
                .OrderBy(t => t.Items.Select((it, i) => it.FullScore - maxes[i]).Sum())
                .FirstOrDefault();
        }

        var items = new List<ItemDef>();
        decimal paperFull = 0;
        decimal[] nice = { 3, 4, 5, 6, 7, 8, 9, 10, 12, 14, 15, 16, 18, 20, 25 };
        for (int i = 0; i < itemCols.Count; i++)
        {
            var ic = itemCols[i];
            decimal fs;
            string type = ic.To > ic.From ? "ItemGroup" : "Item";
            string paper = "";
            if (tpl != null)
            {
                fs = tpl.Items[i].FullScore; paper = tpl.Items[i].Paper; type = tpl.Items[i].Type;
            }
            else
            {
                fs = nice.FirstOrDefault(n => n >= maxes[i]);
                if (fs <= 0) fs = Math.Max(maxes[i], 1);
            }
            paperFull += fs;
            items.Add(new ItemDef
            {
                Code = ic.Code, Label = ic.Code.StartsWith("一.") ? ic.Code[2..] : ic.Code, Group = "一", Order = i + 1,
                FullScore = fs, Step = 1, Type = type, GroupSize = ic.To > ic.From ? ic.To - ic.From + 1 : 0, Paper = paper
            });
        }

        // 行校验：Σ逐题 = 成绩；卷1 + 卷2 = 成绩
        var badRows = new List<string>();
        foreach (var rw in raw)
        {
            var sumItems = rw.Items.Sum(x => x ?? 0m);
            if (Math.Abs(sumItems - rw.Score) > 0.01m)
            {
                badRows.Add($"第 {rw.Row} 行 Σ逐题 {sumItems:0.##} ≠ 成绩 {rw.Score:0.##}");
                if (badRows.Count >= 3) break;
            }
            if (rw.P1.HasValue && rw.P2.HasValue && Math.Abs(rw.P1.Value + rw.P2.Value - rw.Score) > 0.01m)
            {
                badRows.Add($"第 {rw.Row} 行 卷1+卷2 {rw.P1 + rw.P2:0.##} ≠ 成绩 {rw.Score:0.##}");
                if (badRows.Count >= 3) break;
            }
        }
        if (badRows.Count > 0)
        {
            sum.Ok = false;
            sum.Message = "整卷校验未过（拒导）：" + string.Join("；", badRows);
            return sum;
        }

        // 考试 / 科目
        var rawTitle = S(ws, 1, 1);
        var exam = EnsureExam(book, rawTitle, fileName, out bool created, out string dsrc, sum.Warnings, ws, opt?.ExamDate, opt?.TargetExamId);
        sum.ExamDate = exam.Date; sum.DateSource = dsrc;
        if (created && exam.Date.Length == 0)
            sum.Warnings.Add("没识别到考试时间（标题 / 文件名 / 表内都没有），成长轨迹时间轴会缺这一场；请导入后到「新建考试」补日期，或重导时指定。");
        var subject = raw.FirstOrDefault(r => r.Subject.Length > 0).Subject;
        if (subject.Length == 0) subject = Regex.Match(Path.GetFileNameWithoutExtension(path), @"(语文|数学|英语|物理|化学|历史|道法|地理|生物)").Groups[1].Value;
        if (subject.Length == 0) subject = "数学";
        sum.ExamId = exam.Id; sum.ExamTitle = exam.Title; sum.Subject = subject; sum.CreatedExam = created;
        sum.FullScoreTemplateId = tpl?.Id;
        sum.Items = items;

        // 班级（按标题补年级前缀）
        var classes = raw.Select(r => FixClass(r.ClassRaw, exam.Title)).Distinct().ToList();
        sum.Classes = classes.Count;

        // 建行 / 建表 / 注册学生
        var version = BandVersionOf(fileName);
        var sheetByClass = new Dictionary<string, ExamSheet>();
        var matrix = new ItemScoreMatrix { ItemSetId = "", Items = items.Select(i => i.Code).ToList() };
        var examScoresForBands = new List<decimal>();

        foreach (var grp in raw.GroupBy(r => FixClass(r.ClassRaw, exam.Title)))
        {
            var sh = EnsureSheet(book, exam, grp.Key, subject, paperFull, GradeConst.BandSourceDefault, "");
            sheetByClass[grp.Key] = sh;
            foreach (var rw in grp)
            {
                var st = EnsureStudent(book, exam, grp.Key, rw.ExamNo, rw.Name);
                var exist = sh.Rows.FirstOrDefault(x => x.StudentId == st.Id);
                if (exist == null)
                {
                    exist = new ScoreRow { StudentId = st.Id, Score = rw.Score, Status = GradeConst.StatusOk, ClassRank = rw.RCls, SchoolRank = rw.RSch };
                    if (rw.P1.HasValue || rw.P2.HasValue)
                    {
                        exist.Parts = new Dictionary<string, decimal>();
                        if (rw.P1.HasValue) exist.Parts["卷1"] = rw.P1.Value;
                        if (rw.P2.HasValue) exist.Parts["卷2"] = rw.P2.Value;
                    }
                    sh.Rows.Add(exist);
                    sum.Rows++;
                }
                else
                {
                    sum.Merged = true;
                    if (exist.Score != null && Math.Abs(exist.Score.Value - rw.Score) > 0.01m)
                    {
                        sum.Warnings.Add($"考号 {GradeConst.MaskExamNo(rw.ExamNo)} 成绩与本机已有值不一致（保留本机值）");
                        continue;
                    }
                    if (exist.Score == null) { exist.Score = rw.Score; exist.Status = GradeConst.StatusOk; }
                    exist.ClassRank ??= rw.RCls;
                    exist.SchoolRank ??= rw.RSch;
                }
                matrix.Rows[st.Id] = rw.Items;
                if (rw.Score > 0) examScoresForBands.Add(rw.Score);
            }
            sh.FullScore = paperFull;
            sh.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        }

        // 默认切线（不覆盖导入版本的线）：线按年级统一；目标人数按「本班实考 × 锚点」逐班算
        var actualByClass = raw.GroupBy(r => FixClass(r.ClassRaw, exam.Title))
            .ToDictionary(g => g.Key, g => g.Count(x => x.Score > 0 || (x.Score == 0 && book.Settings.CountZeroAsAttended)));
        foreach (var sh in sheetByClass.Values)
        {
            if (sh.BandSource.StartsWith("导入版本", StringComparison.Ordinal) || sh.BandSource == GradeConst.BandSourceTable) continue;
            var scAll = raw.Where(r => r.Score > 0).Select(r => r.Score).ToList();
            var actualCls = actualByClass.TryGetValue(sh.ClassKey, out var ac) ? ac : 0;
            var tg = GradeCalculator.TargetCounts(actualCls, book.Settings.CoverAnchors);
            GradeCalculator.ApplyBands(sh, GradeCalculator.DefaultBands(scAll, paperFull, book.Settings.CoverAnchors, book.Settings.CapBPlus, book.Settings.CapB), tg);
        }

        // ExamItemSet + 矩阵 + 统计
        var set = book.ItemSets.FirstOrDefault(s => s.ExamId == exam.Id && s.Subject == subject);
        if (set == null)
        {
            set = new ExamItemSet { Id = GradeStore.NewtonId("its"), ExamId = exam.Id, Subject = subject, Source = "推断+确认", ConfirmedBy = "导入" };
            book.ItemSets.Add(set);
        }
        set.FullScore = paperFull;
        set.TemplateId = tpl?.Id ?? "";
        set.Items = items;
        set.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        sum.ItemSetId = set.Id;
        matrix.ItemSetId = set.Id;
        GradeStore.SaveMatrix(matrix);

        book.ItemStats.RemoveAll(s => s.ExamId == exam.Id && s.Subject == subject);
        book.ItemStats.AddRange(GradeCalculator.ComputeItemStats(book, exam, set, matrix, DateTime.Now.ToString("yyyy-MM-dd HH:mm")));

        // 合成总分（有则重算；此处可能其它科尚未导入 → Raw/A/B 覆盖已开科目）
        RecomputeTotals(book, exam);

        sum.ExamId = exam.Id;
        sum.Mean = Math.Round(raw.Where(r => r.Score > 0).DefaultIfEmpty(raw.First()).Average(r => (double)r.Score), 2);
        sum.Actual = raw.Count(r => r.Score > 0);
        sum.Message = $"已导入 {subject}（{sum.Classes} 个班 / {raw.Count} 人 / 实考 {sum.Actual} / 均分 {sum.Mean:0.##}）· 满分 {paperFull:0.#}" +
                      (tpl != null ? $" · 满分模板「{tpl.Name}」" : " · 满分由本次推断") +
                      (created ? "" : " · 并入已有同场考试");
        if (sum.Warnings.Count == 0 && raw.Any(r => r.Score == 0))
            sum.Warnings.Add($"注意：有 {raw.Count(r => r.Score == 0)} 条 0 分记录（数学表里缺考也记 0），可对照同场考生成绩表确认是否缺考");
        return sum;
    }

    // ── T6 考生成绩表（54 / 59 列，N 组 × 5 列）────────────────
    static ImportSummary ImportMasterSheet(string path, GradeBook book, ImportOptions? opt = null)
    {
        var sum = new ImportSummary { Template = "T6 考生成绩表" };
        var fileName = Path.GetFileName(path);
        using var wb = ExcelFile.OpenRead(path);
        var ws = wb.Worksheets.First();
        int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;

        int hdr = 0;
        for (int r = 1; r <= Math.Min(8, lastRow) && hdr == 0; r++)
        {
            bool a = false, b = false;
            for (int col = 1; col <= lastCol; col++)
            {
                var v = S(ws, r, col);
                if (v == "考号") a = true;
                if (v == "姓名") b = true;
            }
            if (a && b) hdr = r;
        }
        if (hdr == 0) { sum.Ok = false; sum.Message = "找不到表头（需要 考号 / 姓名）"; return sum; }
        int subRow = hdr + 1;
        int dataStart = subRow + 1;

        // 身份列
        int cClass = 0, cNo = 0, cName = 0;
        for (int c = 1; c <= lastCol; c++)
        {
            var v = S(ws, hdr, c);
            if (v == "班级" && cClass == 0) cClass = c;
            if (v == "考号") cNo = c;
            if (v == "姓名") cName = c;
        }
        // 组名映射（合并单元格 → 每列）
        var groupByCol = new Dictionary<int, string>();
        foreach (var mr in ws.MergedRanges)
        {
            if (mr.RangeAddress.FirstAddress.RowNumber == hdr && mr.RangeAddress.LastAddress.RowNumber == hdr)
            {
                var nm = S(ws, hdr, mr.RangeAddress.FirstAddress.ColumnNumber);
                for (int c = mr.RangeAddress.FirstAddress.ColumnNumber; c <= mr.RangeAddress.LastAddress.ColumnNumber; c++) groupByCol[c] = nm;
            }
        }
        // 逐列：组名 + 子列（得分/等级/班/校/联）
        var groupCols = new Dictionary<string, (int score, int band, int cls, int sch, int lg)>();
        string lastGroup = "";
        int firstGroupCol = Math.Max(cNo, cName) + 1;
        for (int c = firstGroupCol; c <= lastCol; c++)
        {
            var g = groupByCol.TryGetValue(c, out var gg) ? gg : S(ws, hdr, c);
            if (string.IsNullOrWhiteSpace(g)) g = lastGroup; else lastGroup = g;
            if (string.IsNullOrWhiteSpace(g)) continue;
            var sub = S(ws, subRow, c);
            if (sub.Length == 0) continue;
            var key = GradeConst.NormSubject(g);
            if (!groupCols.TryGetValue(key, out var gc)) gc = (0, 0, 0, 0, 0);
            if (sub.StartsWith("得分")) gc.score = c;
            else if (sub.StartsWith("等级")) gc.band = c;
            else if (sub.StartsWith("班")) gc.cls = c;
            else if (sub.StartsWith("校")) gc.sch = c;
            else if (sub.StartsWith("联")) gc.lg = c;
            groupCols[key] = gc;
        }
        // 只留「有得分列」的组；总分三组单独读
        var subjectGroups = new Dictionary<string, (int score, int band, int cls, int sch, int lg)>();
        foreach (var kv in groupCols)
        {
            if (kv.Value.score == 0) continue;
            if (kv.Key is "总分A" or "总分B" or "总分") continue;
            subjectGroups[kv.Key] = kv.Value;
        }
        if (subjectGroups.Count == 0) { sum.Ok = false; sum.Message = "没认出任何科目组（行 2 是科目组名、行 3 是 得分|等级|班|校|联）"; return sum; }

        var rawTitle = S(ws, 1, 1);
        var exam = EnsureExam(book, rawTitle, fileName, out bool created, out string dsrc, sum.Warnings, ws, opt?.ExamDate, opt?.TargetExamId);
        sum.ExamDate = exam.Date; sum.DateSource = dsrc;
        if (created && exam.Date.Length == 0)
            sum.Warnings.Add("没识别到考试时间（标题 / 文件名 / 表内都没有），成长轨迹时间轴会缺这一场；请导入后到「新建考试」补日期，或重导时指定。");
        var version = BandVersionOf(fileName);
        bool joint = version == "G";
        // 集合范围：七 54 列 = 7 科；八 59 列 = 8 科
        sum.ExamId = exam.Id; sum.ExamTitle = exam.Title; sum.CreatedExam = created;
        sum.Subject = string.Join("/", subjectGroups.Keys);

        var matrixTotals = new List<(string ClassKey, string StudentId, decimal? A, decimal? B, decimal? Raw,
            int? rkA, int? rkB, int? rkR, int? skA, int? skB, int? skR, int? lkA, int? lkB, int? lkR)>();
        int bandVersionConflicts = 0;

        for (int r = dataStart; r <= lastRow; r++)
        {
            var no = S(ws, r, cNo);
            var nm = S(ws, r, cName);
            if (no.Length == 0 && nm.Length == 0) continue;
            var classKey = FixClass(S(ws, r, cClass), exam.Title);
            if (classKey.Length == 0) classKey = "未分班";
            var st = EnsureStudent(book, exam, classKey, no, nm);
            sum.Rows++;

            foreach (var kv in subjectGroups)
            {
                var subj = kv.Key; var gc = kv.Value;
                var scTxt = S(ws, r, gc.score);
                decimal? score; string status; string band = "";
                if (scTxt.Contains("缺考")) { score = null; status = GradeConst.StatusAbsent; }
                else if (scTxt is "" or "-" or "—" or "未考") { score = null; status = GradeConst.StatusEmpty; }
                else { score = Dec(scTxt); status = score == null ? GradeConst.StatusEmpty : GradeConst.StatusOk; }
                if (gc.band > 0) band = S(ws, r, gc.band);
                if (band == "-") band = "";

                var sh = EnsureSheet(book, exam, classKey, subj, GuessSubjectFull(subj), GradeConst.BandSourceImportedG.Replace("G", version), version);
                // 同场先导入版本的等级口径为准：只在成绩单还没标口径时补（不覆盖已导入版本）
                if (sh.BandSource.Length == 0 || sh.BandSource == GradeConst.BandSourceDefault)
                {
                    sh.BandSource = version == "G" ? GradeConst.BandSourceImportedG : GradeConst.BandSourceImportedPlain;
                    sh.BandVersion = version;
                }
                var exist = sh.Rows.FirstOrDefault(x => x.StudentId == st.Id);
                if (exist == null)
                {
                    exist = new ScoreRow
                    {
                        StudentId = st.Id, Score = score, Status = status,
                        ClassRank = gc.cls > 0 ? Int(S(ws, r, gc.cls)) : null,
                        SchoolRank = gc.sch > 0 ? Int(S(ws, r, gc.sch)) : null,
                        LeagueRank = gc.lg > 0 ? Int(S(ws, r, gc.lg)) : null,
                        BandFromSource = band.Length > 0 ? band : null,
                        BandVersion = band.Length > 0 ? version : ""
                    };
                    sh.Rows.Add(exist);
                }
                else
                {
                    sum.Merged = true;
                    // 同场两版：得分必须一致；不一致保留原值并警告
                    if (exist.Score != score && !(exist.Score == null && score == null))
                    {
                        sum.Warnings.Add($"同场版本冲突：考号 {GradeConst.MaskExamNo(no)} {subj} 得分不同（保留已导入版本）");
                    }
                    else
                    {
                        // 得分一致：只补空字段（联排 / 排名）
                        exist.ClassRank ??= gc.cls > 0 ? Int(S(ws, r, gc.cls)) : null;
                        exist.SchoolRank ??= gc.sch > 0 ? Int(S(ws, r, gc.sch)) : null;
                        exist.LeagueRank ??= gc.lg > 0 ? Int(S(ws, r, gc.lg)) : null;
                        // 等级以先导入版本为准（不覆盖）；若原为空则补
                        if (string.IsNullOrEmpty(exist.BandFromSource) && band.Length > 0)
                        {
                            exist.BandFromSource = band; exist.BandVersion = version;
                        }
                        else if (!string.IsNullOrEmpty(band) && exist.BandFromSource != band)
                        {
                            bandVersionConflicts++;
                        }
                    }
                }
            }

            // 总分三组（表内值原样存）
            decimal? TotalOf(string key, out (int? cls, int? sch, int? lg) rk)
            {
                rk = (null, null, null);
                if (!groupCols.TryGetValue(key, out var gc) || gc.score == 0) return null;
                var scTxt = S(ws, r, gc.score);
                if (scTxt.Contains("缺考") || scTxt is "" or "-") return null;
                rk = (gc.cls > 0 ? Int(S(ws, r, gc.cls)) : null, gc.sch > 0 ? Int(S(ws, r, gc.sch)) : null, gc.lg > 0 ? Int(S(ws, r, gc.lg)) : null);
                return Dec(scTxt);
            }
            var tA = TotalOf("总分A", out var kA);
            var tB = TotalOf("总分B", out var kB);
            var tR = TotalOf("总分", out var kR);
            if (tA != null || tB != null || tR != null)
            {
                matrixTotals.Add((classKey, st.Id, tA, tB, tR, kA.cls, kB.cls, kR.cls, kA.sch, kB.sch, kR.sch, kA.lg, kB.lg, kR.lg));
            }
        }

        // 落库总分
        foreach (var grp in matrixTotals.GroupBy(t => t.ClassKey))
        {
            book.Totals.RemoveAll(t => t.ExamId == exam.Id && t.ClassKey == grp.Key);
            foreach (var t in grp)
            {
                book.Totals.Add(new ExamTotal
                {
                    ExamId = exam.Id, ClassKey = grp.Key, StudentId = t.StudentId,
                    TotalA = t.A, TotalB = t.B, TotalRaw = t.Raw,
                    ClassRankA = t.rkA, ClassRankB = t.rkB, ClassRankRaw = t.rkR,
                    SchoolRankA = t.skA, SchoolRankB = t.skB, SchoolRankRaw = t.skR,
                    LeagueRankA = t.lkA, LeagueRankB = t.lkB, LeagueRankRaw = t.lkR
                });
            }
        }

        // 默认切线 + 目标（导入版本口径也保留一套默认线给临界 / 达标用；「导入表」的线优先，不重算）
        foreach (var sh in book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject).ToList())
        {
            if (sh.BandSource == GradeConst.BandSourceTable) continue;
            if (sh.Bands.Count > 0 && sh.BandSource != GradeConst.BandSourceDefault && sh.BandSource.Length > 0) continue;
            var scs = sh.Rows.Where(x => x.Status == GradeConst.StatusOk && x.Score != null && x.Score > 0).Select(x => x.Score!.Value).ToList();
            if (scs.Count == 0) continue;
            sh.Bands = GradeCalculator.DefaultBands(scs, sh.FullScore, book.Settings.CoverAnchors, book.Settings.CapBPlus, book.Settings.CapB);
            var actual = sh.Rows.Count(x => x.Status == GradeConst.StatusOk && (x.Score > 0 || (x.Score == 0 && book.Settings.CountZeroAsAttended)));
            var tg = GradeCalculator.TargetCounts(actual, book.Settings.CoverAnchors);
            for (int i = 0; i < 5 && i < sh.Bands.Count; i++) sh.Bands[i].TargetCount = tg[i];
        }

        // 合成总分（本机规则现算，供对账）
        RecomputeTotalsFromSubjects(book, exam);

        sum.Classes = book.Sheets.Where(s => s.ExamId == exam.Id).Select(s => s.ClassKey).Distinct().Count();
        sum.Actual = sum.Rows;
        var allScores = book.Sheets.Where(s => s.ExamId == exam.Id && s.Subject == "数学").SelectMany(s => s.Rows).Where(r => r.Score > 0).Select(r => r.Score!.Value).ToList();
        if (allScores.Count > 0) sum.Mean = Math.Round(allScores.Average(x => (double)x), 2);
        sum.Message = $"已导入考生成绩表（{subjectGroups.Count} 个科目组 · {sum.Classes} 个班 / {sum.Rows} 人）· 等级口径：导入版本（{version}）" + (created ? "" : " · 并入已有同场考试");
        if (bandVersionConflicts > 0) sum.Warnings.Add($"同场另一版本有 {bandVersionConflicts} 格等级与本机已存版本不同（已按先导入版本保留，v0.7 拍板：以导入版本等级列为准）");
        if (matrixTotals.Count > 0) sum.Warnings.Add($"表内总分已对账入库（{matrixTotals.Count} 人）；合成总分按本机规则另算，可在总览对账");
        return sum;
    }

    static decimal GuessSubjectFull(string subj) => subj switch
    {
        "语文" or "数学" or "英语" => 120m,
        "体育" => 50m,
        _ => 100m
    };

    // ── T9 简明成绩表（班级 + 姓名 + 科目成绩，可带考号 / 等级 / 总分）──────
    /// <summary>简明成绩表：一个科目的列组（总分列 / 等级列 / 分项如 英语笔试、英语听说）。</summary>
    public class SimpleSubjectCol
    {
        public string Subject { get; set; } = "";
        public int ScoreCol { get; set; }
        public int BandCol { get; set; }
        public Dictionary<string, int> Parts { get; set; } = new();
    }

    /// <summary>简明成绩表表头（v1.2e）：一行表头，每科一列（或「等级」紧跟其后）。</summary>
    public class SimpleHeader
    {
        public int Row { get; set; }
        public int ClassCol { get; set; }
        public int NoCol { get; set; }
        public int NameCol { get; set; }
        public int TotalRawCol { get; set; }
        public int TotalACol { get; set; }
        public int TotalBCol { get; set; }
        public List<SimpleSubjectCol> SubjectCols { get; set; } = new();
    }

    static readonly string[] SimpleSubjects = { "语文", "数学", "英语", "物理", "化学", "生物", "道法", "历史", "地理", "体育" };

    static SimpleSubjectCol GetOrAddSubject(List<SimpleSubjectCol> list, string subject)
    {
        var s = list.FirstOrDefault(x => x.Subject == subject);
        if (s == null) { s = new SimpleSubjectCol { Subject = subject }; list.Add(s); }
        return s;
    }

    static string NormSimpleSubject(string v)
    {
        var t = (v ?? "").Trim();
        if (t.Length == 0) return "";
        foreach (var sfx in new[] { "成绩", "分数", "得分", "卷面" })
            if (t.EndsWith(sfx) && t.Length > sfx.Length) { t = t[..^sfx.Length]; break; }
        var ns = GradeConst.NormSubject(t);
        return SimpleSubjects.Contains(ns) ? ns : "";
    }

    /// <summary>
    /// 解析一行表头：认 班级 / 考号 / 姓名 / 总分 / 各科目（含 等级 列与 英语笔试·听说 分项）。
    /// 认不出列名的一律忽略（序号、性别、排名、备注…），不打断「科目 → 紧跟其后的等级列」关联。
    /// </summary>
    static SimpleHeader ParseSimpleHeader(IXLWorksheet ws, int row, int lastCol)
    {
        var h = new SimpleHeader { Row = row };
        SimpleSubjectCol? last = null;
        bool lastIsTotal = false;
        for (int c = 1; c <= lastCol; c++)
        {
            var raw = S(ws, row, c);
            if (raw.Length == 0) continue;
            var v = raw.Replace(" ", "").Replace("　", "");
            if (v is "班级" or "班别" or "行政班" or "班") { if (h.ClassCol == 0) h.ClassCol = c; continue; }
            if (v is "考号" or "考生号" or "准考证号") { if (h.NoCol == 0) h.NoCol = c; continue; }
            if (v is "姓名" or "学生姓名" or "名字") { if (h.NameCol == 0) h.NameCol = c; continue; }
            if (v is "等级" or "等第" or "等级分" or "等级成绩" or "等次")
            {
                if (!lastIsTotal && last != null && last.BandCol == 0) last.BandCol = c;
                continue;
            }
            if (v.StartsWith("总分") || v is "总成绩" or "合计" or "总合" or "原始总分")
            {
                if (v.Contains("A") && v.Length <= 6) { if (h.TotalACol == 0) h.TotalACol = c; }
                else if (v.Contains("B") && v.Length <= 6) { if (h.TotalBCol == 0) h.TotalBCol = c; }
                else if (h.TotalRawCol == 0) h.TotalRawCol = c;
                last = null; lastIsTotal = true;
                continue;
            }
            if (v.StartsWith("英语"))
            {
                var s = GetOrAddSubject(h.SubjectCols, "英语");
                var tail = v.Length > 2 ? v[2..] : "";
                if (tail.Length == 0 || tail.StartsWith("总分") || tail.StartsWith("成绩") || tail.StartsWith("得分") || tail.StartsWith("卷面"))
                { if (s.ScoreCol == 0) s.ScoreCol = c; }
                else if (tail.StartsWith("笔试") || tail.StartsWith("卷面")) s.Parts["笔试"] = c;
                else if (tail.StartsWith("听说")) s.Parts["听说"] = c;
                else if (tail.StartsWith("听力")) s.Parts["听力"] = c;
                else if (tail.StartsWith("口语") || tail.StartsWith("口试")) s.Parts["口语"] = c;
                else if (tail.StartsWith("等级")) { if (s.BandCol == 0) s.BandCol = c; }
                else s.Parts[tail] = c;
                last = s; lastIsTotal = false;
                continue;
            }
            var subj = NormSimpleSubject(v);
            if (subj.Length > 0)
            {
                var s = GetOrAddSubject(h.SubjectCols, subj);
                if (s.ScoreCol == 0) s.ScoreCol = c;
                last = s; lastIsTotal = false;
                continue;
            }
        }
        return h;
    }

    /// <summary>在表的前 12 行里找「班级 + 姓名 + 至少一列科目」的表头；找不到返回 null。</summary>
    static SimpleHeader? FindSimpleHeader(IXLWorksheet ws)
    {
        int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        for (int r = 1; r <= Math.Min(12, lastRow); r++)
        {
            var h = ParseSimpleHeader(ws, r, lastCol);
            if (h.NameCol > 0 && h.ClassCol > 0 && h.SubjectCols.Count > 0) return h;
        }
        return null;
    }

    static bool IsSummaryName(string name)
        => name is "合计" or "总计" or "平均" or "平均分" or "均分" or "年级平均" or "年级平均分"
            or "最高分" or "最低分" or "小计" or "人数" or "姓名";

    static bool IsTitleCell(string t)
    {
        if (t.Length < 4) return false;
        if (!t.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF)) return false;
        return !(t is "序号" or "班级" or "姓名" or "考号" or "学号" or "性别" or "成绩" or "总分");
    }

    static decimal? DecCellOrNull(IXLWorksheet ws, int r, int c)
    {
        var t = S(ws, r, c);
        if (t.Length == 0 || t.Contains("缺考") || t is "-" or "—" or "－" or "未考") return null;
        return Dec(t);
    }

    static bool ColumnHasValue(IXLWorksheet ws, SimpleSubjectCol sc, int fromRow, int lastRow)
    {
        if (sc.ScoreCol > 0)
            for (int r = fromRow; r <= lastRow; r++)
                if (S(ws, r, sc.ScoreCol).Length > 0) return true;
        foreach (var pc in sc.Parts.Values)
            for (int r = fromRow; r <= lastRow; r++)
                if (S(ws, r, pc).Length > 0) return true;
        return false;
    }

    /// <summary>
    /// T9 简明成绩表导入（v1.2e）：一行一个学生，列里有 班级 / 姓名（考号、等级、总分可选）+ 各科成绩。
    /// <para>适用：①「序号|班级|姓名|性别|语文|数学|英语」型（无考号也能导）；
    /// ②「班级|考号|姓名|语文|等级|数学|等级|英语笔试|…|英语总分|…|总分|等级」型（等级列夹在科目间、一表全年级）。</para>
    /// <para>等级列写进 ScoreRow.BandFromSource（口径 = 导入版本）；英语分项（笔试/听说）写进 Parts；
    /// 表内「总分」写进 Totals；全空科目列自动跳过（如七年级的物理列）。</para>
    /// </summary>
    static ImportSummary ImportSimpleScores(string path, GradeBook book, ImportOptions? opt = null)
    {
        var sum = new ImportSummary { Template = "T9 简明成绩表" };
        var fileName = Path.GetFileName(path);
        using var wb = ExcelFile.OpenRead(path);
        var version = BandVersionOf(fileName);

        var found = new List<(IXLWorksheet Ws, SimpleHeader H)>();
        foreach (var ws in wb.Worksheets)
        {
            var h = FindSimpleHeader(ws);
            if (h != null && h.SubjectCols.Count > 0) found.Add((ws, h));
        }
        if (found.Count == 0) { sum.Ok = false; sum.Message = "找不到表头（需要 班级 / 姓名 / 至少一列科目成绩）"; return sum; }

        // 考试名：表头上方的标题（合并单元格标题取左上格）；没有就用文件名（如「2026-04七年级第二学期期中学生成绩表」）
        string rawTitle = "";
        var first = found[0];
        int firstLastCol = Math.Min(first.Ws.LastColumnUsed()?.ColumnNumber() ?? 0, 8);
        for (int r = 1; r < first.H.Row && rawTitle.Length == 0; r++)
            for (int c = 1; c <= firstLastCol; c++)
            {
                var t = S(first.Ws, r, c);
                if (IsTitleCell(t)) { rawTitle = t; break; }
            }
        if (rawTitle.Length == 0) rawTitle = Path.GetFileNameWithoutExtension(fileName);

        var exam = EnsureExam(book, rawTitle, fileName, out bool created, out string dsrc, sum.Warnings, first.Ws, opt?.ExamDate, opt?.TargetExamId);
        sum.ExamDate = exam.Date; sum.DateSource = dsrc;
        if (created && exam.Date.Length == 0)
            sum.Warnings.Add("没识别到考试时间（标题 / 文件名 / 表内都没有），成长轨迹时间轴会缺这一场；请导入后到「新建考试」补日期，或重导时指定。");
        sum.ExamId = exam.Id; sum.ExamTitle = exam.Title; sum.CreatedExam = created;

        var subjectNames = new List<string>();
        var totals = new List<ExamTotal>();
        int bandVersionConflicts = 0;

        foreach (var (ws, h) in found)
        {
            int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
            var active = h.SubjectCols.Where(sc => ColumnHasValue(ws, sc, h.Row + 1, lastRow)).ToList();
            if (active.Count == 0) continue;
            foreach (var sc in active) if (!subjectNames.Contains(sc.Subject)) subjectNames.Add(sc.Subject);

            for (int r = h.Row + 1; r <= lastRow; r++)
            {
                var nm = S(ws, r, h.NameCol);
                var no = h.NoCol > 0 ? S(ws, r, h.NoCol) : "";
                var rawCls = S(ws, r, h.ClassCol);
                if (nm.Length == 0) continue;              // 空行 / 合计行 / 重复表头（没名字）
                if (IsSummaryName(nm)) continue;
                var classKey = FixClass(rawCls, exam.Title);
                if (classKey.Length == 0) classKey = "未分班";
                var st = EnsureStudent(book, exam, classKey, no, nm);
                sum.Rows++;

                foreach (var sc in active)
                {
                    decimal? score = null; string status; string band = "";
                    if (sc.ScoreCol > 0)
                    {
                        var scTxt = S(ws, r, sc.ScoreCol);
                        if (scTxt.Contains("缺考")) { score = null; status = GradeConst.StatusAbsent; }
                        else if (scTxt.Length == 0 || scTxt is "-" or "—" or "－" or "未考") { score = null; status = GradeConst.StatusEmpty; }
                        else { score = Dec(scTxt); status = score == null ? GradeConst.StatusEmpty : GradeConst.StatusOk; }
                    }
                    else
                    {
                        // 没有总分列（如只有 英语笔试 + 英语听说）→ 分项求和
                        decimal? acc = null;
                        foreach (var pc in sc.Parts.Values)
                        {
                            var pv = DecCellOrNull(ws, r, pc);
                            if (pv.HasValue) acc = (acc ?? 0) + pv.Value;
                        }
                        score = acc; status = acc == null ? GradeConst.StatusEmpty : GradeConst.StatusOk;
                    }
                    if (sc.BandCol > 0)
                    {
                        band = S(ws, r, sc.BandCol);
                        if (band is "-" or "—" or "－" or "无") band = "";
                    }

                    var sh = EnsureSheet(book, exam, classKey, sc.Subject, GuessSubjectFull(sc.Subject), GradeConst.BandSourceImportedPlain, version);
                    if (sh.BandSource.Length == 0 || sh.BandSource == GradeConst.BandSourceDefault)
                    {
                        sh.BandSource = version == "G" ? GradeConst.BandSourceImportedG : GradeConst.BandSourceImportedPlain;
                        sh.BandVersion = version;
                    }
                    var exist = sh.Rows.FirstOrDefault(x => x.StudentId == st.Id);
                    if (exist == null)
                    {
                        exist = new ScoreRow
                        {
                            StudentId = st.Id, Score = score, Status = status,
                            BandFromSource = band.Length > 0 ? band : null,
                            BandVersion = band.Length > 0 ? version : ""
                        };
                        sh.Rows.Add(exist);
                    }
                    else
                    {
                        sum.Merged = true;
                        if (exist.Score != score && !(exist.Score == null && score == null))
                        {
                            sum.Warnings.Add($"同场重复导入：{sc.Subject} 成绩不一致（保留已导入版本）");
                        }
                        else
                        {
                            if (exist.Score == null && score != null) { exist.Score = score; exist.Status = status; }
                            if (string.IsNullOrEmpty(exist.BandFromSource) && band.Length > 0) { exist.BandFromSource = band; exist.BandVersion = version; }
                            else if (!string.IsNullOrEmpty(band) && exist.BandFromSource != band) bandVersionConflicts++;
                        }
                    }
                    if (sc.Parts.Count > 0)
                    {
                        exist.Parts ??= new Dictionary<string, decimal>();
                        foreach (var pc in sc.Parts)
                        {
                            var pv = DecCellOrNull(ws, r, pc.Value);
                            if (pv.HasValue && !exist.Parts.ContainsKey(pc.Key)) exist.Parts[pc.Key] = pv.Value;
                        }
                    }
                }

                decimal? totR = h.TotalRawCol > 0 ? DecCellOrNull(ws, r, h.TotalRawCol) : null;
                decimal? totA = h.TotalACol > 0 ? DecCellOrNull(ws, r, h.TotalACol) : null;
                decimal? totB = h.TotalBCol > 0 ? DecCellOrNull(ws, r, h.TotalBCol) : null;
                if (totR != null || totA != null || totB != null)
                    totals.Add(new ExamTotal
                    {
                        ExamId = exam.Id, ClassKey = classKey, StudentId = st.Id,
                        TotalA = totA, TotalB = totB, TotalRaw = totR
                    });
            }
        }

        if (sum.Rows == 0) { sum.Ok = false; sum.Message = "没读到有效学生行（班级 / 姓名 列都空）"; return sum; }

        // 表内总分入库（按班替换，避免重复叠加）
        foreach (var grp in totals.GroupBy(t => t.ClassKey))
        {
            book.Totals.RemoveAll(t => t.ExamId == exam.Id && t.ClassKey == grp.Key);
            foreach (var t in grp) book.Totals.Add(t);
        }

        // 默认切线 + 目标（与 T6 同口径：导入版本的等级为准；默认线只给临界 / 达标参考）
        foreach (var sh in book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject).ToList())
        {
            if (sh.BandSource == GradeConst.BandSourceTable) continue;
            if (sh.Bands.Count > 0 && sh.BandSource != GradeConst.BandSourceDefault && sh.BandSource.Length > 0) continue;
            var scs = sh.Rows.Where(x => x.Status == GradeConst.StatusOk && x.Score != null && x.Score > 0).Select(x => x.Score!.Value).ToList();
            if (scs.Count == 0) continue;
            sh.Bands = GradeCalculator.DefaultBands(scs, sh.FullScore, book.Settings.CoverAnchors, book.Settings.CapBPlus, book.Settings.CapB);
            var actual = sh.Rows.Count(x => x.Status == GradeConst.StatusOk && (x.Score > 0 || (x.Score == 0 && book.Settings.CountZeroAsAttended)));
            var tg = GradeCalculator.TargetCounts(actual, book.Settings.CoverAnchors);
            for (int i = 0; i < 5 && i < sh.Bands.Count; i++) sh.Bands[i].TargetCount = tg[i];
        }

        RecomputeTotalsFromSubjects(book, exam);

        sum.Classes = book.Sheets.Where(s => s.ExamId == exam.Id).Select(s => s.ClassKey).Distinct().Count();
        sum.Subject = string.Join("/", subjectNames);
        sum.Actual = sum.Rows;
        var meanSub = subjectNames.Contains("数学") ? "数学" : (subjectNames.FirstOrDefault() ?? "");
        var allScores = book.Sheets.Where(s => s.ExamId == exam.Id && s.Subject == meanSub).SelectMany(s => s.Rows)
            .Where(r => r.Score != null && r.Score > 0).Select(r => r.Score!.Value).ToList();
        if (allScores.Count > 0) sum.Mean = Math.Round(allScores.Average(x => (double)x), 2);
        sum.Message = $"已导入简明成绩表（{subjectNames.Count} 个科目：{string.Join("/", subjectNames)} · {sum.Classes} 个班 / {sum.Rows} 人）· 等级口径：导入版本（{version}）" +
                      (created ? "" : " · 并入已有同场考试");
        if (bandVersionConflicts > 0) sum.Warnings.Add($"同场重复导入有 {bandVersionConflicts} 格等级与本机已存版本不同（已按先导入版本保留）");
        return sum;
    }

    // ── 只读探针（v1.4）：新建考试弹窗导成绩表前，自动回填名称 / 日期 / 班级 / 科目 ──
    /// <summary>
    /// 只读探测一份成绩表：模板（T5 / T6 / T9；其余返回 T7 / T8 / 未知）、表内考试名、识别到的日期（含来源）、
    /// 班名（归一后）与科目。不改任何数据；用于新建考试弹窗自动填表。
    /// </summary>
    public static SheetProbeInfo ProbeSheet(string path)
    {
        var info = new SheetProbeInfo { FileName = Path.GetFileName(path ?? "") };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            info.Warnings.Add("文件不存在");
            return info;
        }
        try
        {
            info.Template = DetectTemplate(path);
            using var wb = ExcelFile.OpenRead(path);
            var ws0 = wb.Worksheets.First();
            int lastRow = ws0.LastRowUsed()?.RowNumber() ?? 0;
            int lastCol = ws0.LastColumnUsed()?.ColumnNumber() ?? 0;
            string title = "";
            var classes = new List<string>();
            var subjects = new List<string>();
            IXLWorksheet dateWs = ws0;

            if (info.Template == "T5")
            {
                title = S(ws0, 1, 1);
                int hdr = 0;
                for (int r = 1; r <= Math.Min(8, lastRow) && hdr == 0; r++)
                {
                    bool a = false, b = false, c = false;
                    for (int col = 1; col <= lastCol; col++)
                    {
                        var v = S(ws0, r, col);
                        if (v == "考号") a = true;
                        if (v == "姓名") b = true;
                        if (v == "成绩") c = true;
                    }
                    if (a && b && c) hdr = r;
                }
                if (hdr > 0)
                {
                    bool hasSub = false;
                    for (int col = 1; col <= lastCol; col++)
                        if (S(ws0, hdr + 1, col) is "班级" or "学校" && S(ws0, hdr, col).StartsWith("排名")) hasSub = true;
                    int cClass = 0;
                    for (int col = 1; col <= lastCol; col++) if (S(ws0, hdr, col) == "班级" && cClass == 0) cClass = col;
                    if (cClass > 0)
                        for (int r = hdr + (hasSub ? 2 : 1); r <= lastRow; r++)
                        {
                            var raw = S(ws0, r, cClass);
                            if (raw.Length == 0) continue;
                            var ck = FixClass(raw, title);
                            if (ck.Length > 0 && !classes.Contains(ck)) classes.Add(ck);
                        }
                }
                var subj = ProbeItemSheetSubject(path);
                if (subj.Length > 0) subjects.Add(subj);
            }
            else if (info.Template == "T6")
            {
                title = S(ws0, 1, 1);
                int hdr = 0;
                for (int r = 1; r <= Math.Min(8, lastRow) && hdr == 0; r++)
                {
                    bool a = false, b = false;
                    for (int col = 1; col <= lastCol; col++)
                    {
                        var v = S(ws0, r, col);
                        if (v == "考号") a = true;
                        if (v == "姓名") b = true;
                    }
                    if (a && b) hdr = r;
                }
                if (hdr > 0)
                {
                    var groupByCol = new Dictionary<int, string>();
                    foreach (var mr in ws0.MergedRanges)
                        if (mr.RangeAddress.FirstAddress.RowNumber == hdr && mr.RangeAddress.LastAddress.RowNumber == hdr)
                        {
                            var nm = S(ws0, hdr, mr.RangeAddress.FirstAddress.ColumnNumber);
                            for (int c = mr.RangeAddress.FirstAddress.ColumnNumber; c <= mr.RangeAddress.LastAddress.ColumnNumber; c++) groupByCol[c] = nm;
                        }
                    string lastGroup = "";
                    int cClass = 0;
                    for (int c = 1; c <= lastCol; c++)
                    {
                        var h = S(ws0, hdr, c);
                        if (h == "班级" && cClass == 0) cClass = c;
                        var g = groupByCol.TryGetValue(c, out var gg) ? gg : h;
                        if (string.IsNullOrWhiteSpace(g)) g = lastGroup; else lastGroup = g;
                        if (string.IsNullOrWhiteSpace(g)) continue;
                        var sub = S(ws0, hdr + 1, c);
                        if (!sub.StartsWith("得分")) continue;
                        var key = GradeConst.NormSubject(g);
                        if (key.Length == 0 || key is "总分A" or "总分B" or "总分") continue;
                        if (!subjects.Contains(key)) subjects.Add(key);
                    }
                    if (cClass > 0)
                        for (int r = hdr + 2; r <= lastRow; r++)
                        {
                            var raw = S(ws0, r, cClass);
                            if (raw.Length == 0) continue;
                            var ck = FixClass(raw, title);
                            if (ck.Length > 0 && !classes.Contains(ck)) classes.Add(ck);
                        }
                }
            }
            else if (info.Template == "T9")
            {
                var found = new List<(IXLWorksheet Ws, SimpleHeader H)>();
                foreach (var ws in wb.Worksheets)
                {
                    var h = FindSimpleHeader(ws);
                    if (h != null && h.SubjectCols.Count > 0) found.Add((ws, h));
                }
                if (found.Count > 0)
                {
                    var first = found[0];
                    dateWs = first.Ws;
                    int firstLastCol = Math.Min(first.Ws.LastColumnUsed()?.ColumnNumber() ?? 0, 8);
                    for (int r = 1; r < first.H.Row && title.Length == 0; r++)
                        for (int c = 1; c <= firstLastCol; c++)
                        {
                            var t = S(first.Ws, r, c);
                            if (IsTitleCell(t)) { title = t; break; }
                        }
                    foreach (var (ws, h) in found)
                    {
                        int lr = ws.LastRowUsed()?.RowNumber() ?? 0;
                        foreach (var sc in h.SubjectCols)
                            if (ColumnHasValue(ws, sc, h.Row + 1, lr) && !subjects.Contains(sc.Subject)) subjects.Add(sc.Subject);
                        for (int r = h.Row + 1; r <= lr; r++)
                        {
                            var nm = S(ws, r, h.NameCol);
                            if (nm.Length == 0 || IsSummaryName(nm)) continue;
                            var raw = h.ClassCol > 0 ? S(ws, r, h.ClassCol) : "";
                            var ck = FixClass(raw, title);
                            if (ck.Length == 0) ck = "未分班";
                            if (!classes.Contains(ck)) classes.Add(ck);
                        }
                    }
                }
            }
            else
            {
                // T7 等级分数线 / T8 起点指标 / 未知：不当作成绩表，仅返回模板供界面提示
                info.Title = Path.GetFileNameWithoutExtension(path);
                return info;
            }

            if (title.Trim().Length == 0) title = Path.GetFileNameWithoutExtension(path);
            info.Title = title.Trim();
            var (d, src) = DetectExamDate(info.Title, info.FileName, dateWs);
            info.Date = d; info.DateSource = src;
            info.Subjects = subjects;
            info.Classes = classes;
            return info;
        }
        catch (Exception ex)
        {
            info.Warnings.Add("读取文件信息失败：" + ex.Message);
            return info;
        }
    }

    // ── T7 等级分数线表 ────────────────────────────────────────
    /// <summary>
    /// 只读解析年级统计表（第一张 sheet）：表头「等级」+ 指标列，行 A+ / A / B+ / B。
    /// 返回归一科目 → 4 条下限；A+ / A 缺失时沿用 B+（与 T7 导入口径一致）。
    /// </summary>
    public static bool ReadBandTable(string path, out BandTableInfo info, out string error)
    {
        info = new BandTableInfo { Path = path ?? "" };
        error = "";
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { error = "请先选择年级统计表 Excel 文件。"; return false; }
        try
        {
            using var wb = ExcelFile.OpenRead(path);
            var ws = wb.Worksheets.First();
            int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
            int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
            int hdr = 0;
            for (int r = 1; r <= Math.Min(8, lastRow) && hdr == 0; r++)
                for (int c = 1; c <= lastCol; c++)
                    if (S(ws, r, c) == "等级") { hdr = r; break; }
            if (hdr == 0) { error = "找不到表头（需要「等级」列）；请选学校发的年级统计表。"; return false; }

            int cBand = 0, cGrade = 0;
            var indicators = new Dictionary<int, string>();
            for (int c = 1; c <= lastCol; c++)
            {
                var v = S(ws, hdr, c);
                if (v == "等级") cBand = c;
                else if (v == "年级") cGrade = c;
                else if (v.Length > 0 && v != "年级") indicators[c] = GradeConst.NormSubject(v);
            }
            if (cBand == 0 || indicators.Count == 0) { error = "没认出指标列 / 等级列（需要「等级」+ 至少一科指标）。"; return false; }

            var parsed = new Dictionary<string, Dictionary<string, decimal>>();
            for (int r = hdr + 1; r <= lastRow; r++)
            {
                if (info.Grade.Length == 0 && cGrade > 0)
                {
                    var gv = S(ws, r, cGrade);
                    if (gv.Length > 0) info.Grade = gv;
                }
                var band = S(ws, r, cBand).Replace(" ", "");
                if (band == "平均分" || band == "均分" || band == "平均")
                {
                    // 平均分行只作对照参考（不参与等级线）
                    foreach (var kv in indicators)
                    {
                        var d = Dec(S(ws, r, kv.Key));
                        if (d != null) info.Avg[kv.Value] = d.Value;
                    }
                    continue;
                }
                if (band is not ("A+" or "A" or "B+" or "B")) continue;
                foreach (var kv in indicators)
                {
                    var d = Dec(S(ws, r, kv.Key));
                    if (d == null) continue;
                    if (!parsed.TryGetValue(kv.Value, out var map)) { map = new Dictionary<string, decimal>(); parsed[kv.Value] = map; }
                    map[band] = d.Value;
                }
            }
            foreach (var kv in parsed)
            {
                if (!kv.Value.ContainsKey("B+") || !kv.Value.ContainsKey("B")) continue;
                decimal bp = kv.Value["B+"], b = kv.Value["B"];
                decimal ap = kv.Value.TryGetValue("A+", out var v1) ? v1 : bp;
                decimal a = kv.Value.TryGetValue("A", out var v2) ? v2 : bp;
                info.Lines[kv.Key] = new[] { ap, a, bp, b };
            }
            if (info.Lines.Count == 0)
            {
                error = "没读到 B+ / B 两行的等级线（表内需有 A+ / A / B+ / B 四档）。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "读年级统计表失败：" + ex.Message;
            return false;
        }
    }

    public static ImportSummary ImportBands(string path, GradeBook book, ImportOptions opt)
    {
        var sum = new ImportSummary { Template = "T7 等级分数线表" };
        if (string.IsNullOrEmpty(opt.BandExamId) || book.Exams.All(e => e.Id != opt.BandExamId))
        {
            sum.Ok = false;
            sum.Message = "等级分数线表不含考试名：必须先选「绑定到哪场考试」再导入";
            return sum;
        }
        if (!ReadBandTable(path, out var table, out var parseErr))
        {
            sum.Ok = false; sum.Message = parseErr; return sum;
        }
        var exam = book.Exams.First(e => e.Id == opt.BandExamId);
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        int applied = 0, totalApplied = 0;
        var skippedNames = new List<string>();
        exam.TotalBands ??= new List<ExamTotalBands>();
        foreach (var kv in table.Lines)
        {
            var L = kv.Value;
            var bands = new List<Band>
            {
                new() { Name = "A+", MinScore = L[0], BandText = $"A+ ≥ {L[0]:0.##}（导入表）", Direction = "ge" },
                new() { Name = "A",  MinScore = L[1], BandText = $"A ≥ {L[1]:0.##}（导入表）", Direction = "ge" },
                new() { Name = "B+", MinScore = L[2], BandText = $"B+ ≥ {L[2]:0.##}（导入表）", Direction = "ge" },
                new() { Name = "B",  MinScore = L[3], BandText = $"B ≥ {L[3]:0.##}（导入表）", Direction = "ge" },
                new() { Name = "C",  MinScore = 0, BandText = "C 其余（C 线按 ≤B 线 − 1 或手填）", Direction = "le" }
            };
            // v1.2f：总分A / 总分B / 总分 写进考次的「合成总分等级线」（不依赖单科成绩单存不存在）
            if (BandTableInfo.IsTotalKey(kv.Key))
            {
                string key = kv.Key == "总分A" ? GradeConst.CompA : kv.Key == "总分B" ? GradeConst.CompB : GradeConst.CompRaw;
                exam.TotalBands.RemoveAll(x => x.Key == key);
                exam.TotalBands.Add(new ExamTotalBands
                {
                    Key = key, Name = kv.Key, Source = GradeConst.BandSourceTable, Bands = bands, UpdatedAt = now
                });
                totalApplied++;
                continue;
            }
            var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.Subject == kv.Key).ToList();
            if (sheets.Count == 0) { skippedNames.Add(kv.Key); continue; }
            foreach (var sh in sheets)
            {
                var oldTargets = sh.Bands.Select(b => b.TargetCount).ToList();
                sh.Bands = bands.Select(b => new Band { Name = b.Name, MinScore = b.MinScore, BandText = b.BandText, Direction = b.Direction }).ToList();
                for (int i = 0; i < 5 && i < oldTargets.Count; i++) sh.Bands[i].TargetCount = oldTargets[i];
                sh.BandSource = GradeConst.BandSourceTable;
                sh.BandVersion = "";
                sh.UpdatedAt = now;
            }
            applied++;
        }
        sum.ExamId = exam.Id; sum.ExamTitle = exam.Title;
        if (applied == 0 && totalApplied == 0)
        {
            sum.Ok = false;
            sum.Message = "文件里的指标（" + string.Join("/", table.Subjects) + "）在本场考试里没有对应成绩单；请先导入该场成绩再导线";
            return sum;
        }
        sum.Message = $"等级分数线已绑到「{exam.Title}」：{applied} 个科目"
                      + (totalApplied > 0 ? $" + {totalApplied} 条总分线（{string.Join("/", table.Lines.Keys.Where(BandTableInfo.IsTotalKey))}）" : "")
                      + (skippedNames.Count > 0 ? $"（未开课跳过：{string.Join("、", skippedNames)}）" : "");
        sum.Warnings.Add("该表只有 A+ / A / B+ / B 四档且无满分列；C 档按 ≤B 线处理，满分沿用各成绩单");
        if (table.Grade.Length > 0 && !exam.Title.Contains(table.Grade, StringComparison.Ordinal))
            sum.Warnings.Add($"注意：表内年级是「{table.Grade}」，当前考次标题「{exam.Title}」不含该年级 —— 请确认绑定的是本场考试（绑错可在导入窗口重选考次重导）");
        return sum;
    }

    // ── 只读探测：T5 单科逐题表的科目（科任导表前校验是否本科）──
    public static string ProbeItemSheetSubject(string path)
    {
        try
        {
            using var wb = ExcelFile.OpenRead(path);
            var ws = wb.Worksheets.First();
            int lastRowAll = ws.LastRowUsed()?.RowNumber() ?? 0;
            int lastRow = Math.Min(lastRowAll, 10);
            int lastCol = Math.Min(ws.LastColumnUsed()?.ColumnNumber() ?? 0, 40);
            int hdr = 0;
            for (int r = 1; r <= lastRow && hdr == 0; r++)
            {
                bool a = false, b = false, c = false;
                for (int col = 1; col <= lastCol; col++)
                {
                    var v = S(ws, r, col);
                    if (v == "考号") a = true;
                    if (v == "姓名") b = true;
                    if (v == "成绩") c = true;
                }
                if (a && b && c) hdr = r;
            }
            if (hdr == 0) return "";
            int cSub = 0;
            for (int col = 1; col <= lastCol; col++) if (S(ws, hdr, col) == "科目") cSub = col;
            if (cSub > 0)
                for (int r = hdr + 1; r <= Math.Min(lastRowAll, hdr + 5); r++)
                {
                    var v = GradeConst.NormSubject(S(ws, r, cSub));
                    if (v.Length > 0) return v;
                }
            var m = Regex.Match(Path.GetFileNameWithoutExtension(path), @"(语文|数学|英语|物理|化学|历史|道法|地理|生物)");
            return m.Success ? m.Value : "";
        }
        catch { return ""; }
    }

    // ── T8 起点指标 → 目标人数（默认不接，必须老师明确调用）──────────
    /// <summary>
    /// 把《教师达标统计表》里的「起点指标」矩阵（30 班 × 各科 × A+起点 / A起点 / B+起点 / B起点 / 平均分）
    /// 当「目标人数」写到指定考次的各班成绩单上。
    /// <para>★ 默认不接：<see cref="Import"/> 自动识别到 T8 只会拒导提示；只有界面「导入起点目标…」且老师确认后才调本方法。
    /// 起点 = 上一次基线人数，不是本次目标，所以 <c>TargetSource</c> 会标成「导入·起点指标（起点≠目标）」，
    /// 之后重算默认线不会覆盖这些目标。</para>
    /// </summary>
    public static ImportSummary ImportStartTargets(string path, GradeBook book, string examId)
    {
        GradeStore.Normalize(book);
        var sum = new ImportSummary { Template = "T8 起点指标（目标人数）" };
        var exam = book.Exams.FirstOrDefault(e => e.Id == examId);
        if (exam == null) { sum.Ok = false; sum.Message = "请先选定一场考试，再把「起点指标」当目标人数导入。"; return sum; }
        try
        {
            using var wb = ExcelFile.OpenRead(path);
            IXLWorksheet? ws = null;
            int hdr = 0;
            foreach (var shx in wb.Worksheets)
            {
                int lr = Math.Min(shx.LastRowUsed()?.RowNumber() ?? 0, 15);
                int lc = Math.Min(shx.LastColumnUsed()?.ColumnNumber() ?? 0, 80);
                for (int r = 1; r <= lr && hdr == 0; r++)
                    for (int c = 1; c <= lc; c++)
                    {
                        var v = S(shx, r, c).Replace(" ", "");
                        if (v is "A+起点" or "A起点" or "B+起点" or "B起点") { ws = shx; hdr = r; break; }
                    }
                if (hdr > 0) break;
            }
            if (ws == null) { sum.Ok = false; sum.Message = "没找到「起点指标」矩阵（需要 A+起点 / A起点 / B+起点 / B起点 表头与逐班行）。"; return sum; }

            string HeaderAt(int row, int col)
            {
                var v = S(ws, row, col);
                if (v.Length > 0) return v;
                foreach (var mr in ws.MergedRanges)
                {
                    var a = mr.RangeAddress;
                    if (a.FirstAddress.RowNumber <= row && a.LastAddress.RowNumber >= row
                        && a.FirstAddress.ColumnNumber <= col && a.LastAddress.ColumnNumber >= col)
                        return S(ws, a.FirstAddress.RowNumber, a.FirstAddress.ColumnNumber);
                }
                return "";
            }

            int subjRow = Math.Max(1, hdr - 1);
            int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
            int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
            int clsCol = 0;
            for (int c = 1; c <= lastCol; c++)
                if (HeaderAt(subjRow, c).Contains("班级")) { clsCol = c; break; }
            if (clsCol == 0) clsCol = 1;

            // 科目 → (档名 → 列)
            var maps = new Dictionary<string, Dictionary<string, int>>();
            var totalBlocks = new List<string>();
            for (int c = 1; c <= lastCol; c++)
            {
                var sub = S(ws, hdr, c).Replace(" ", "");
                if (sub is not ("A+起点" or "A起点" or "B+起点" or "B起点")) continue;
                var band = sub[..sub.IndexOf('起')];
                var subj = GradeConst.NormSubject(HeaderAt(subjRow, c));
                if (subj.Length == 0) continue;
                if (subj is "总分" or "总分A" or "总分B")
                {
                    if (!totalBlocks.Contains(subj)) totalBlocks.Add(subj);
                    continue;
                }
                if (!maps.TryGetValue(subj, out var map)) { map = new Dictionary<string, int>(); maps[subj] = map; }
                map[band] = c;
            }
            if (maps.Count == 0)
            {
                sum.Ok = false;
                sum.Message = "「起点指标」表里没认出科目列（应是每科 5 列：A+起点 | A起点 | B+起点 | B起点 | 平均分）。";
                return sum;
            }

            var examSheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject).ToList();
            var byKey = new Dictionary<string, ExamSheet>();
            foreach (var sh in examSheets) byKey[sh.ClassKey + "|" + sh.Subject] = sh;
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            int targets = 0, sheetsTouched = 0, noBandSheets = 0;
            var appliedSubs = new List<string>();
            var appliedClasses = new HashSet<string>();
            var unmatchedClasses = new HashSet<string>();
            var examSubjects = examSheets.Select(s => s.Subject).Distinct().ToList();

            for (int r = hdr + 1; r <= lastRow; r++)
            {
                var clsRaw = S(ws, r, clsCol).Trim();
                if (clsRaw.Length == 0) continue;
                if (clsRaw.StartsWith("全级") || clsRaw.StartsWith("全校") || clsRaw.StartsWith("合计") || clsRaw.StartsWith("总计")) continue;
                var clsKey = FixClass(clsRaw, exam.Title);
                bool anyForClass = false;
                foreach (var kv in maps)
                {
                    if (!byKey.TryGetValue(clsKey + "|" + kv.Key, out var sh)) continue;
                    anyForClass = true;
                    if (sh.Bands.Count == 0) { noBandSheets++; continue; }
                    bool touched = false;
                    foreach (var b in new[] { "A+", "A", "B+", "B" })
                    {
                        if (!kv.Value.TryGetValue(b, out var col)) continue;
                        var d = Dec(S(ws, r, col));
                        if (d == null) continue;
                        var band = sh.Bands.FirstOrDefault(x => x.Name == b);
                        if (band == null) continue;
                        band.TargetCount = (int)Math.Round(d.Value, MidpointRounding.AwayFromZero);
                        targets++; touched = true;
                    }
                    if (touched)
                    {
                        sh.TargetSource = GradeConst.TargetSourceStart;
                        sh.UpdatedAt = now;
                        sheetsTouched++;
                        appliedClasses.Add(clsKey);
                        if (!appliedSubs.Contains(kv.Key)) appliedSubs.Add(kv.Key);
                    }
                }
                if (!anyForClass) unmatchedClasses.Add(clsRaw);
            }

            sum.ExamId = exam.Id;
            sum.ExamTitle = exam.Title;
            if (sheetsTouched == 0)
            {
                sum.Ok = false;
                sum.Message = $"「起点指标」里的班级 / 科目与「{exam.Title}」对不上，没写入任何目标" +
                              (unmatchedClasses.Count > 0 ? $"（如 {string.Join("、", unmatchedClasses.Take(3))}）" : "") +
                              "；请确认选对了考次，或先导入该场成绩表。";
                return sum;
            }
            sum.Ok = true;
            sum.Subject = string.Join("/", appliedSubs);
            sum.Classes = appliedClasses.Count;
            sum.Rows = targets;
            sum.Message = $"已把「起点指标」当目标人数导入「{exam.Title}」：{sum.Subject} · {sum.Classes} 个班 / {sheetsTouched} 份成绩单 · {targets} 个目标值（A+ / A / B+ / B）";
            sum.Warnings.Add("⚠ 起点 = 上一次基线人数，不是本次目标；总览「目标来源」与导出会标注「起点指标（起点≠目标）」");
            if (totalBlocks.Count > 0) sum.Warnings.Add($"{string.Join("/", totalBlocks)} 的起点人数未接入（本版合成总分不做目标达标），只导了单科");
            var missingSubs = maps.Keys.Where(k => !examSubjects.Contains(k)).ToList();
            if (missingSubs.Count > 0) sum.Warnings.Add($"起点指标里的 {string.Join("/", missingSubs)} 在本场没有成绩单，已跳过");
            sum.Warnings.Add("C 档（≤20%）起点表未提供 → C 目标保持原值");
            if (unmatchedClasses.Count > 0) sum.Warnings.Add($"有 {unmatchedClasses.Count} 个班在本场找不到成绩单（如 {string.Join("、", unmatchedClasses.Take(3))}），已跳过");
            if (noBandSheets > 0) sum.Warnings.Add($"有 {noBandSheets} 份成绩单还没切过等级线，无法写入目标，已跳过");
            return sum;
        }
        catch (Exception ex)
        {
            sum.Ok = false;
            sum.Message = "导入起点目标失败：" + ex.Message;
            return sum;
        }
    }

    // ── 合成总分重算 ──────────────────────────────────────────
    public static void RecomputeTotals(GradeBook book, GradeExam exam)
    {
        // 已有表内总分（来自 T6）的班级保留表内值；其余按规则现算
        RecomputeTotalsFromSubjects(book, exam, onlyClassesWithoutTableTotals: false);
    }

    static void RecomputeTotalsFromSubjects(GradeBook book, GradeExam exam, bool onlyClassesWithoutTableTotals = false)
    {
        var classes = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject).Select(s => s.ClassKey).Distinct().ToList();
        foreach (var ck in classes)
        {
            var hasTableTotals = book.Totals.Any(t => t.ExamId == exam.Id && t.ClassKey == ck);
            if (onlyClassesWithoutTableTotals && hasTableTotals) continue;
            if (hasTableTotals)
            {
                // 补 Partial / Missing 标记（不影响表内总分）
                var calc = GradeCalculator.ComputeTotals(book, exam, ck);
                foreach (var t in book.Totals.Where(t => t.ExamId == exam.Id && t.ClassKey == ck))
                {
                    var c = calc.FirstOrDefault(x => x.StudentId == t.StudentId);
                    if (c != null) { t.Partial = c.Partial; t.Missing = c.Missing; }
                }
                continue;
            }
            var totals = GradeCalculator.ComputeTotals(book, exam, ck);
            book.Totals.RemoveAll(t => t.ExamId == exam.Id && t.ClassKey == ck);
            book.Totals.AddRange(totals);
        }
    }
}
