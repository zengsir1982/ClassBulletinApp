using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using ScheduleCore.Services;

namespace ScheduleCore.Grades;

/// <summary>
/// 补录子题分 · 表格导入 / 模板导出（v1.6）。
/// <para>模板列：考号 | 姓名 | 题组代码-1 … 题组代码-N（如 <c>一.11-15-1 … 一.11-15-5</c>）。</para>
/// <para>导入规则：空着 = 0；同一题组 Σ子题 必须等于组得分才保存（沿用 <see cref="GradeCalculator.SetSubScores"/> 的校验）；
/// 整组单元格都空白 = 该生该题组未填、不动原值。</para>
/// </summary>
public static class GradeSubScoreSheet
{
    public const string SheetName = "子题分补录";

    public sealed class ImportResult
    {
        /// <summary>至少写入了一个题组的学生数。</summary>
        public int StudentsOk { get; set; }
        /// <summary>成功写入的「学生 × 题组」条数。</summary>
        public int GroupsOk { get; set; }
        /// <summary>整行空白（跳过）的行数。</summary>
        public int RowsSkipped { get; set; }
        /// <summary>整行都填了但没有任何题组被写入的学生数。</summary>
        public int StudentsBlank { get; set; }
        public List<string> Errors { get; } = new();
        public bool Ok => GroupsOk > 0;
    }

    public static List<ItemDef> GroupsOf(ExamItemSet set)
        => set.Items.Where(i => i.Type == "ItemGroup" && i.GroupSize > 0).OrderBy(i => i.Order).ToList();

    /// <summary>模板/导入共用的子题列名：「题组代码-第几题」，如 一.11-15-1。</summary>
    public static string SubHeader(string groupCode, int index) => $"{groupCode}-{index}";

    static string NormHeader(string? s)
        => (s ?? "").Trim().Replace(" ", "").Replace("　", "")
            .Replace('－', '-').Replace('—', '-').Replace('–', '-');

    static IEnumerable<string> HeaderAliases(string groupCode, int index)
    {
        string g = groupCode.Trim();
        yield return SubHeader(g, index);
        yield return $"{g}_{index}";
        yield return $"{g}-{index}题";
        yield return $"{g}第{index}题";
        yield return $"{g}第{index}小问";
        yield return $"{g}({index})";
        yield return $"{g}（{index}）";
    }

    /// <summary>本班可补录学生（成绩单里有成绩、且逐题矩阵里有该生行），按考号 / 姓名排序。</summary>
    public static List<(GradeStudent Stu, string Id)> StudentsOf(GradeBook book, ExamSheet sheet, ItemScoreMatrix matrix)
    {
        var byId = book.Students.Where(s => s != null && s.Id.Length > 0).GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
        var res = new List<(GradeStudent, string)>();
        foreach (var r in sheet.Rows)
        {
            if (r.Status != GradeConst.StatusOk || r.Score == null) continue;
            if (!matrix.Rows.ContainsKey(r.StudentId)) continue;
            if (!byId.TryGetValue(r.StudentId, out var st)) continue;
            res.Add((st, r.StudentId));
        }
        return res.OrderBy(x => x.Item1.ExamNo, StringComparer.Ordinal).ThenBy(x => x.Item1.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 导出当前班的补录模板：已补录过的子题分会预填，其余留空；可直接在 Excel 里改完再导入。
    /// </summary>
    public static void ExportTemplate(GradeBook book, GradeExam exam, ExamItemSet set, ExamSheet sheet,
        ItemScoreMatrix matrix, string outPath)
    {
        var groups = GroupsOf(set);
        var stus = StudentsOf(book, sheet, matrix);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SheetName);
        ws.Cell(1, 1).Value = $"{exam.Title} · {set.Subject} · {sheet.ClassKey} · 补录子题分（空着=0；同一题组 Σ子题 须等于组得分；整组空白=不修改）";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 12;
        ws.Range(1, 1, 1, 2 + groups.Sum(g => g.GroupSize)).Merge();

        int hc = 1;
        void H(string title)
        {
            var c = ws.Cell(2, hc);
            c.Value = title;
            hc++;
        }
        H("考号");
        H("姓名");
        foreach (var g in groups)
            for (int i = 1; i <= g.GroupSize; i++) H(SubHeader(g.Code, i));
        int lastCol = hc - 1;
        ws.Range(2, 1, 2, lastCol).Style.Font.Bold = true;
        ws.Range(2, 1, 2, lastCol).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        ws.Range(2, 1, 2, lastCol).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(2, 1, 2, lastCol).Style.Border.InsideBorder = XLBorderStyleValues.Hair;

        int r = 3;
        foreach (var (stu, id) in stus)
        {
            // 考号按文本写，避免前导 0 被 Excel 吞掉
            ws.Cell(r, 1).Style.NumberFormat.Format = "@";
            ws.Cell(r, 1).SetValue(stu.ExamNo ?? "");
            ws.Cell(r, 2).SetValue(stu.Name ?? "");
            int col = 3;
            foreach (var g in groups)
            {
                List<decimal?>? pre = null;
                if (matrix.SubRows != null && matrix.SubRows.TryGetValue(id, out var gm) && gm != null
                    && gm.TryGetValue(g.Code, out var pv)) pre = pv;
                for (int i = 0; i < g.GroupSize; i++)
                {
                    var cell = ws.Cell(r, col);
                    if (pre != null && i < pre.Count && pre[i] != null) cell.Value = pre[i]!.Value;
                    col++;
                }
            }
            r++;
        }
        if (r > 3)
        {
            ws.Range(2, 1, r - 1, lastCol).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            ws.Range(2, 1, r - 1, lastCol).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        }
        ws.SheetView.FreezeRows(2);
        ws.Columns(1, lastCol).AdjustToContents(8, 18);
        ws.Column(1).Width = Math.Max(ws.Column(1).Width, 12);
        wb.SaveAs(outPath);
    }

    /// <summary>
    /// 从 Excel 导入子题分：按「考号（优先）/ 姓名」认学生，按列头认「题组代码-第几题」。
    /// <para>逐条校验后写入 matrix.SubRows；失败条目写进 <see cref="ImportResult.Errors"/>，不影响其它行。</para>
    /// </summary>
    public static ImportResult Import(GradeBook book, ExamItemSet set, ExamSheet sheet, ItemScoreMatrix matrix, string filePath)
    {
        var res = new ImportResult();
        var groups = GroupsOf(set);
        if (groups.Count == 0)
        {
            res.Errors.Add("这个科目没有题组列（如 一.11-15），无需补录子题分。");
            return res;
        }

        // 列名别名表：别名 → (题组, 第几题从 1 起)
        var alias = new Dictionary<string, (ItemDef Group, int Index)>(StringComparer.Ordinal);
        foreach (var g in groups)
            for (int i = 1; i <= g.GroupSize; i++)
                foreach (var a in HeaderAliases(g.Code, i))
                    alias.TryAdd(NormHeader(a), (g, i));

        using var wb = ExcelFile.OpenRead(filePath);
        var ws = wb.Worksheets.FirstOrDefault();
        if (ws == null)
        {
            res.Errors.Add("表格里没有工作表。");
            return res;
        }
        int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        if (lastRow < 2 || lastCol < 2)
        {
            res.Errors.Add("表格内容为空，或不是补录子题分模板。");
            return res;
        }

        // 找表头行（前 12 行里得分最高的一行）：要有「考号 / 姓名」，且至少认出一列「题组-第几题」
        int headRow = 0, examNoCol = 0, nameCol = 0, bestScore = 0;
        Dictionary<int, (ItemDef Group, int Index)> bestSubCols = new();
        for (int r = 1; r <= Math.Min(lastRow, 12); r++)
        {
            int no = 0, nm = 0;
            var subs = new Dictionary<int, (ItemDef, int)>();
            for (int c = 1; c <= lastCol; c++)
            {
                string t = NormHeader(ws.Cell(r, c).GetString());
                if (t.Length == 0) continue;
                if (no == 0 && t.Contains("考号")) no = c;
                else if (nm == 0 && t.Contains("姓名")) nm = c;
                if (alias.TryGetValue(t, out var hit)) subs[c] = hit;
            }
            if (subs.Count == 0 || (no == 0 && nm == 0)) continue;
            int score = subs.Count + (no > 0 ? 2 : 0) + (nm > 0 ? 2 : 0);
            if (score > bestScore)
            {
                bestScore = score; headRow = r; examNoCol = no; nameCol = nm;
                bestSubCols = subs;
            }
        }
        if (headRow == 0)
        {
            res.Errors.Add("没认出表头：需要「考号」或「姓名」列，以及「题组-第几题」列（如 一.11-15-1 … 一.11-15-5）。可先点「导出表格模板…」在模板上填。");
            return res;
        }

        var stus = StudentsOf(book, sheet, matrix);
        var byNo = new Dictionary<string, (GradeStudent Stu, string Id)>(StringComparer.Ordinal);
        var byName = new Dictionary<string, List<(GradeStudent Stu, string Id)>>(StringComparer.Ordinal);
        foreach (var x in stus)
        {
            string no = (x.Stu.ExamNo ?? "").Trim();
            if (no.Length > 0) byNo.TryAdd(no, x);
            string nm = (x.Stu.Name ?? "").Trim();
            if (nm.Length > 0)
            {
                if (!byName.TryGetValue(nm, out var list)) { list = new List<(GradeStudent, string)>(); byName[nm] = list; }
                list.Add(x);
            }
        }

        (int StuIdx, string StuId)? Resolve(string no, string nm)
        {
            if (no.Length > 0)
            {
                if (byNo.TryGetValue(no, out var hit)) return (stus.FindIndex(s => s.Id == hit.Id), hit.Id);
                // 考号没填对但姓名能唯一定位时兜底（常见：手填表把考号写错/漏填）
                if (nm.Length > 0 && byName.TryGetValue(nm, out var ln) && ln.Count == 1)
                    return (stus.FindIndex(s => s.Id == ln[0].Id), ln[0].Id);
                return null;
            }
            if (nm.Length > 0 && byName.TryGetValue(nm, out var list) && list.Count == 1)
                return (stus.FindIndex(s => s.Id == list[0].Id), list[0].Id);
            return null;
        }

        for (int r = headRow + 1; r <= lastRow; r++)
        {
            string no = examNoCol > 0 ? ws.Cell(r, examNoCol).GetString().Trim() : "";
            string nm = nameCol > 0 ? ws.Cell(r, nameCol).GetString().Trim() : "";
            if (no.Length == 0 && nm.Length == 0) { res.RowsSkipped++; continue; }

            var who = Resolve(no, nm);
            if (who == null)
            {
                res.Errors.Add($"第 {r} 行：本班找不到学生（考号「{no}」姓名「{nm}」）{(nm.Length > 0 && byName.TryGetValue(nm, out var dup) && dup.Count > 1 ? "，同名多人请填考号" : "")}");
                continue;
            }
            var stu = stus[who.Value.StuIdx].Stu;
            string stuId = who.Value.StuId;

            bool wroteAny = false;
            foreach (var g in groups)
            {
                var cells = bestSubCols.Where(kv => kv.Value.Group.Code == g.Code).OrderBy(kv => kv.Value.Index).ToList();
                if (cells.Count != g.GroupSize)
                {
                    // 模板里该题组的列不全（老师删了列或只导了别的题组）：整组跳过，不报错
                    continue;
                }
                var rawTexts = cells.Select(kv => ws.Cell(r, kv.Key).GetString().Trim()).ToList();
                if (rawTexts.All(t => t.Length == 0)) continue;   // 整组空白 = 未填，不动原值

                var vals = new List<decimal?>();
                bool bad = false;
                foreach (var t in rawTexts)
                {
                    if (t.Length == 0) { vals.Add(null); continue; }
                    if (!decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)
                        || d < 0 || d > g.FullScore)
                    {
                        res.Errors.Add($"第 {r} 行 {stu.Name}（{stu.ExamNo}）{g.Code}：子题分「{t}」无效（应为 0–{g.FullScore:0.#}）");
                        bad = true; break;
                    }
                    vals.Add(d);
                }
                if (bad) continue;

                if (!GradeCalculator.SetSubScores(book, set, matrix, stuId, g.Code, vals, out var msg))
                {
                    res.Errors.Add($"第 {r} 行 {stu.Name}（{stu.ExamNo}）{g.Code}：{msg}");
                    continue;
                }
                res.GroupsOk++;
                wroteAny = true;
            }
            if (wroteAny) res.StudentsOk++; else res.StudentsBlank++;
        }
        if (res.GroupsOk == 0 && res.Errors.Count == 0)
            res.Errors.Add("表格里没有可导入的子题分（整组空白视为未填）。");
        return res;
    }
}
