using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using ScheduleCore.Services;

namespace ScheduleCore.Grades;

/// <summary>一个知识点（标签）的掌握情况：把带同一标签的题合在一起算加权得分率。</summary>
public sealed class KnowledgeStat
{
    public string Tag { get; init; } = "";
    public List<string> Codes { get; init; } = new();
    public int ItemCount { get; init; }
    public decimal FullScore { get; init; }
    /// <summary>年级得分率（0–100）：该标签下所有题的均分之和 ÷ 满分之和。</summary>
    public double? GradeP { get; init; }
    /// <summary>本班得分率（0–100）；没选班时为空。</summary>
    public double? ClassP { get; init; }
    /// <summary>本班 − 年级（百分点）。</summary>
    public double? DeltaP { get; init; }
    /// <summary>掌握率（本班优先，没选班看年级）低于 60% → 薄弱知识点。</summary>
    public bool Weak { get; init; }
    public double? Mastery => ClassP ?? GradeP;
}

public sealed class KnowledgeImportResult
{
    public int Tagged { get; set; }
    public int Cleared { get; set; }
    public int Unchanged { get; set; }
    public int RowsSkipped { get; set; }
    public List<string> Errors { get; } = new();
    public bool Changed => Tagged > 0 || Cleared > 0;
}

/// <summary>
/// 题目知识点标签（v1.6）：按题打标签（<see cref="ItemDef.KnowledgeTag"/>，多个用「、」隔开），
/// 支持表格导入 / 导出模板，并按标签聚合得分率（薄弱知识点）。
/// </summary>
public static class GradeKnowledge
{
    static readonly char[] Separators = { '、', ';', '；', ',', '，' };

    /// <summary>把一格里的标签拆开：支持「、；，,;」分隔，去空去重（保持原顺序）。</summary>
    public static List<string> SplitTags(string? raw)
    {
        var res = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return res;
        foreach (var part in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = part.Trim();
            if (t.Length == 0) continue;
            if (!res.Contains(t)) res.Add(t);
        }
        return res;
    }

    /// <summary>规范化标签文本：拆开去重后用「、」重新连接；空串返回空。</summary>
    public static string NormalizeTagText(string? raw) => string.Join("、", SplitTags(raw));

    static string NormCode(string? s)
        => (s ?? "").Trim().Replace(" ", "").Replace("　", "")
            .Replace('．', '.').Replace('－', '-').Replace('—', '-').Replace('–', '-');

    /// <summary>
    /// 按知识点聚合：每个标签下的题合起来算加权得分率（Σ 均分 ÷ Σ 满分）。
    /// <para>年级口径取 <paramref name="grade"/>；本班口径取 <paramref name="cls"/>（可为 null）。
    /// 结果按掌握率从低到高排（最薄弱的排最前），没有标签的题不计。</para>
    /// </summary>
    public static List<KnowledgeStat> Aggregate(ExamItemSet set, ItemStats? grade, ItemStats? cls)
    {
        var res = new List<KnowledgeStat>();
        if (set == null) return res;
        var gMap = grade?.Items?.Where(x => x != null).GroupBy(x => x.Code).ToDictionary(g => g.Key, g => g.First())
                   ?? new Dictionary<string, ItemStatRow>();
        var cMap = cls?.Items?.Where(x => x != null).GroupBy(x => x.Code).ToDictionary(g => g.Key, g => g.First())
                   ?? new Dictionary<string, ItemStatRow>();

        var acc = new Dictionary<string, (List<string> Codes, decimal Full, decimal GSum, decimal GFull, bool GAny, decimal CSum, decimal CFull, bool CAny)>(StringComparer.Ordinal);
        foreach (var def in set.Items)
        {
            var tags = SplitTags(def.KnowledgeTag);
            if (tags.Count == 0) continue;
            gMap.TryGetValue(def.Code, out var gr);
            cMap.TryGetValue(def.Code, out var cr);
            bool gHas = gr != null && gr.N > 0;
            bool cHas = cr != null && cr.N > 0;
            foreach (var tag in tags)
            {
                if (!acc.TryGetValue(tag, out var a))
                    a = (new List<string>(), 0m, 0m, 0m, false, 0m, 0m, false);
                if (!a.Codes.Contains(def.Code)) a.Codes.Add(def.Code);
                a.Full += def.FullScore;
                if (gHas)
                {
                    a.GSum += (decimal)gr!.Mean;
                    a.GFull += def.FullScore;
                    a.GAny = true;
                }
                if (cHas)
                {
                    a.CSum += (decimal)cr!.Mean;
                    a.CFull += def.FullScore;
                    a.CAny = true;
                }
                acc[tag] = a;
            }
        }

        foreach (var kv in acc)
        {
            var a = kv.Value;
            double? gp = a.GAny && a.GFull > 0 ? (double)(a.GSum / a.GFull * 100m) : (double?)null;
            double? cp = a.CAny && a.CFull > 0 ? (double)(a.CSum / a.CFull * 100m) : (double?)null;
            double? dp = gp != null && cp != null ? cp - gp : null;
            double? mastery = cp ?? gp;
            res.Add(new KnowledgeStat
            {
                Tag = kv.Key,
                Codes = a.Codes,
                ItemCount = a.Codes.Count,
                FullScore = a.Full,
                GradeP = gp != null ? Math.Round(gp.Value, 1) : null,
                ClassP = cp != null ? Math.Round(cp.Value, 1) : null,
                DeltaP = dp != null ? Math.Round(dp.Value, 1) : null,
                Weak = mastery != null && mastery.Value < 60.0
            });
        }
        return res.OrderBy(x => x.Mastery ?? 999).ThenBy(x => x.Tag, StringComparer.Ordinal).ToList();
    }

    /// <summary>导出当前题目的知识点标签表（题号 / 题型 / 满分 / 知识点），可直接改完再导入。</summary>
    public static void ExportTemplate(ExamItemSet set, string outPath, string? title = null)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("知识点标签");
        ws.Cell(1, 1).Value = (title ?? "知识点标签表") + " · 题号不要改；知识点可填多个（用「、」隔开）；清空=删除该题标签";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 12;
        ws.Range(1, 1, 1, 4).Merge();
        string[] heads = { "题号", "题型", "满分", "知识点" };
        for (int i = 0; i < heads.Length; i++)
        {
            ws.Cell(2, i + 1).Value = heads[i];
            ws.Cell(2, i + 1).Style.Font.Bold = true;
        }
        ws.Range(2, 1, 2, 4).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2F7");
        int r = 3;
        foreach (var def in set.Items.OrderBy(x => x.Order).ThenBy(x => x.Code, StringComparer.Ordinal))
        {
            ws.Cell(r, 1).SetValue(def.Code);
            ws.Cell(r, 2).SetValue(def.Type == "ItemGroup" ? $"题组×{def.GroupSize}" : "题");
            ws.Cell(r, 3).Value = def.FullScore;
            ws.Cell(r, 4).SetValue(def.KnowledgeTag ?? "");
            r++;
        }
        ws.Range(2, 1, r - 1, 4).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(2, 1, r - 1, 4).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        ws.SheetView.FreezeRows(2);
        ws.Columns(1, 4).AdjustToContents(8, 36);
        wb.SaveAs(outPath);
    }

    /// <summary>
    /// 从 Excel 导入知识点标签：表头只要认得出「题号」和「知识点」两列即可（前 10 行内找表头）。
    /// <para>题号按 <see cref="ExamItemSet.Items"/> 的 Code 匹配（忽略空格 / 全半角点划）；
    /// 知识点为空 = 清除该题标签；找不到的题号记入 Errors，不影响其它行。</para>
    /// </summary>
    public static KnowledgeImportResult Import(ExamItemSet set, string filePath)
    {
        var res = new KnowledgeImportResult();
        using var wb = ExcelFile.OpenRead(filePath);
        var ws = wb.Worksheets.FirstOrDefault();
        if (ws == null) { res.Errors.Add("表格里没有工作表。"); return res; }
        int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        if (lastRow < 2 || lastCol < 2) { res.Errors.Add("表格内容为空，或不是知识点标签表。"); return res; }

        int headRow = 0, codeCol = 0, tagCol = 0;
        for (int r = 1; r <= Math.Min(lastRow, 10); r++)
        {
            int cc = 0, tc = 0;
            for (int c = 1; c <= lastCol; c++)
            {
                string t = ws.Cell(r, c).GetString().Trim().Replace(" ", "").Replace("　", "");
                if (cc == 0 && t == "题号") cc = c;
                else if (tc == 0 && (t == "知识点" || t == "知识点标签" || t == "知识模块" || t == "标签")) tc = c;
            }
            if (cc > 0 && tc > 0) { headRow = r; codeCol = cc; tagCol = tc; break; }
        }
        if (headRow == 0)
        {
            res.Errors.Add("没认出表头：需要「题号」和「知识点」两列（可先点「导出标签表…」在模板上改）。");
            return res;
        }

        var byCode = new Dictionary<string, ItemDef>(StringComparer.Ordinal);
        foreach (var def in set.Items)
        {
            string key = NormCode(def.Code);
            if (key.Length > 0) byCode.TryAdd(key, def);
        }

        for (int r = headRow + 1; r <= lastRow; r++)
        {
            string codeRaw = ws.Cell(r, codeCol).GetString().Trim();
            string tagRaw = ws.Cell(r, tagCol).GetString().Trim();
            if (codeRaw.Length == 0 && tagRaw.Length == 0) { res.RowsSkipped++; continue; }
            if (codeRaw.Length == 0) { res.Errors.Add($"第 {r} 行：题号为空"); continue; }
            if (!byCode.TryGetValue(NormCode(codeRaw), out var def))
            {
                res.Errors.Add($"第 {r} 行：本题没有这个题号「{codeRaw}」");
                continue;
            }
            string newTag = NormalizeTagText(tagRaw);
            string oldTag = NormalizeTagText(def.KnowledgeTag);
            if (newTag == oldTag) { res.Unchanged++; continue; }
            def.KnowledgeTag = newTag.Length == 0 ? null : newTag;
            if (newTag.Length == 0) res.Cleared++; else res.Tagged++;
        }
        return res;
    }
}
