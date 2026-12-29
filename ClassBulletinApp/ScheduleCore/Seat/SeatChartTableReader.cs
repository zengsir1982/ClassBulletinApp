using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 按表格位置排座：读取 Excel（xlsx / xlsm）/ CSV 座位表里的姓名与位置。
/// <para>兼容老师手工画的原表（合并单元格上下错开、姓名后带组内编号 / ※ 组长标记、讲台在上或在下）、
/// 整理过的纯名单网格表、以及本机导出的座位表（「姓名↵N组 · N号」多行单元格 + 附注行）。</para>
/// </summary>
public static class SeatChartTableReader
{
    sealed class ChartCell
    {
        public int Row, Col;                          // 0-based 锚点行列
        public double Top, Bottom, Left, Right;       // 物理坐标（行高 / 列宽累计）
        public string Text = "";
        public double Height => Math.Max(0.01, Bottom - Top);
        public double CenterY => (Top + Bottom) / 2;
        public double CenterX => (Left + Right) / 2;
    }

    /// <summary>
    /// 读取表格并识别姓名命中。
    /// layout 为空：保持"原始行列"坐标（供 CSV 诊断 / 老路径使用）；
    /// layout 非空：按讲台方向把座位排成"靠讲台为第 1 排"，按占位最多的连续行 / 列选出主阵列，
    /// 主阵列之外靠讲台一侧的零散排归讲台侧加座，另一侧的零散排归加座带；返回的 R / C 已是最终落位坐标。
    /// </summary>
    public static List<SeatChartNameHit> ReadHits(string path, SeatingLayout? layout)
    {
        var cells = ReadCells(path);
        if (cells.Count == 0) return new();

        // 讲台：单元格文字去掉空白后含「讲台」（兼容「讲　台」这种中间带全角空格的写法）
        ChartCell? podium = null;
        foreach (var c in cells)
        {
            string compact = Compact(c.Text);
            if (compact.Length >= 2 && compact.Length <= 8 && compact.Contains("讲台", StringComparison.Ordinal))
            { podium = c; break; }
        }

        // 姓名候选：清洗掉 ※ 标记 / 尾部编号 / 多行单元格的第二行说明
        var gridCells = new List<ChartCell>();
        var gridNames = new List<string>();
        var zoneCells = new List<(ChartCell Cell, string Name)>();
        foreach (var c in cells)
        {
            if (ReferenceEquals(c, podium)) continue;
            string name = SeatChartRosterBootstrap.ExtractName(c.Text);
            if (name.Length == 0) continue;
            // 与讲台同一排左右两侧 → 讲台侧加座
            if (podium != null && Overlap(c.Top, c.Bottom, podium.Top, podium.Bottom) >= 0.5 * c.Height)
            {
                zoneCells.Add((c, name));
                continue;
            }
            gridCells.Add(c);
            gridNames.Add(name);
        }

        // ---------- 无布局：返回原始行列（与旧口径一致） ----------
        if (layout == null)
        {
            var rawHits = new List<SeatChartNameHit>();
            for (int i = 0; i < gridCells.Count; i++)
                rawHits.Add(new SeatChartNameHit { RawText = gridNames[i], R = gridCells[i].Row, C = gridCells[i].Col });
            rawHits = rawHits.OrderBy(h => h.R).ThenBy(h => h.C).ToList();
            rawHits.AddRange(BuildZoneHits(zoneCells, podium, preferVertical: false));
            return rawHits;
        }

        // ---------- 列映射：座位列（有姓名 / 空位占位）→ 主阵列相对列（左加座列为负、右加座列从 mainCols 起） ----------
        int mainCols = Math.Max(1, SeatService.MainCols(layout));
        var gridCols = new SortedSet<int>();
        var colSeatCount = new Dictionary<int, int>();
        foreach (var c in cells)
        {
            bool seat = SeatChartRosterBootstrap.ExtractName(c.Text).Length > 0 || IsEmptySeatMarker(c.Text);
            if (!seat) continue;
            gridCols.Add(c.Col);
            colSeatCount[c.Col] = colSeatCount.TryGetValue(c.Col, out int n) ? n + 1 : 1;
        }
        var colList = gridCols.ToList();
        int colStart = 0;
        if (colList.Count > mainCols)
        {
            if (colList.Count == layout.Cols)
            {
                // 表格列数正好等于总网格列数：按绝对列原位映射（含左右加座带列）
                colStart = Math.Clamp(layout.ExtraLeftCols, 0, colList.Count - mainCols);
            }
            else
            {
                // 列数多出总列数的特殊表：取座位格最多的一段连续 mainCols 列当主阵列
                long best = -1; int bestDist = int.MaxValue;
                for (int s = 0; s + mainCols <= colList.Count; s++)
                {
                    long sc = 0;
                    for (int j = s; j < s + mainCols; j++) sc += colSeatCount[colList[j]];
                    int dist = Math.Abs(s - layout.ExtraLeftCols);
                    if (sc > best || (sc == best && dist < bestDist)) { best = sc; bestDist = dist; colStart = s; }
                }
            }
        }
        var colRel = new Dictionary<int, int>();
        for (int j = 0; j < colList.Count; j++) colRel[colList[j]] = j - colStart;

        // ---------- 行聚类：纵向区间重叠 ≥50% 视为同一排 ----------
        var rowClusters = ClusterRows(gridCells);
        var rowRank = new int[gridCells.Count];
        var rowCenters = new List<double>();
        foreach (var cl in rowClusters)
        {
            for (int i = 0; i < gridCells.Count; i++)
                if (cl.Contains(i)) rowRank[i] = rowCenters.Count;
            rowCenters.Add(cl.Average(i => gridCells[i].CenterY));
        }

        int nRows = rowClusters.Count;
        int mainRows = Math.Max(1, SeatService.MainRows(layout));
        var frontOrder = Enumerable.Range(0, nRows).ToList();
        if (podium != null)
        {
            bool podiumBottom = podium.CenterY > rowCenters.Average();
            if (podiumBottom) frontOrder.Reverse();   // 讲台在下方：表底那排才是靠讲台的第 1 排
        }

        // 选主阵列窗口：排数多于主阵列时，取人数最多的一段连续 mainRows 排当主阵列，其余按前后归加座
        int start = 0;
        if (nRows > mainRows)
        {
            long best = -1;
            for (int s = 0; s + mainRows <= nRows; s++)
            {
                long sc = 0;
                for (int j = s; j < s + mainRows; j++) sc += rowClusters[frontOrder[j]].Count;
                if (sc > best) { best = sc; start = s; }
            }
        }
        var posOfRow = new int[nRows];
        for (int j = 0; j < nRows; j++) posOfRow[frontOrder[j]] = j;

        var hits = new List<SeatChartNameHit>();
        var frontExtras = new List<(ChartCell Cell, string Name)>();
        for (int i = 0; i < gridCells.Count; i++)
        {
            var c = gridCells[i];
            int pos = posOfRow[rowRank[i]];
            int col = colRel.TryGetValue(c.Col, out int rc) ? rc : 0;
            if (pos < start)
            {
                // 比主阵列更靠讲台的零散排：讲台侧加座；无讲台时记为越界（R 为负）
                if (podium != null) frontExtras.Add((c, gridNames[i]));
                else hits.Add(new SeatChartNameHit { RawText = gridNames[i], R = pos - start, C = col });
                continue;
            }
            if (pos < start + mainRows)
            {
                hits.Add(new SeatChartNameHit { RawText = gridNames[i], R = pos - start, C = col });
                continue;
            }
            // 主阵列后方（离讲台更远）的零散排：加座带各排
            hits.Add(new SeatChartNameHit { RawText = gridNames[i], R = mainRows + (pos - start - mainRows), C = col });
        }
        hits = hits.OrderBy(h => h.R).ThenBy(h => h.C).ToList();
        hits.AddRange(BuildZoneHits(zoneCells.Concat(frontExtras).ToList(), podium, preferVertical: true));
        return hits;
    }

    static List<SeatChartNameHit> BuildZoneHits(IEnumerable<(ChartCell Cell, string Name)> cells, ChartCell? podium, bool preferVertical)
    {
        var result = new List<SeatChartNameHit>();
        if (podium == null) return result;
        var list = cells.ToList();
        foreach (var side in new[] { "podium-left", "podium-right" })
        {
            bool left = side == "podium-left";
            var sideCells = list.Where(x => (x.Cell.CenterX < podium.CenterX) == left).ToList();
            var ordered = preferVertical
                ? sideCells.OrderBy(x => Math.Abs(x.Cell.CenterY - podium.CenterY))
                           .ThenBy(x => Math.Abs(x.Cell.CenterX - podium.CenterX))
                           .ThenBy(x => x.Name, StringComparer.Ordinal)
                : sideCells.OrderBy(x => Math.Abs(x.Cell.CenterX - podium.CenterX))
                           .ThenBy(x => x.Name, StringComparer.Ordinal);
            int slot = 1;
            foreach (var x in ordered)
                result.Add(new SeatChartNameHit { RawText = x.Name, IsZone = true, Zone = side, Slot = slot++ });
        }
        return result;
    }

    static List<List<int>> ClusterRows(List<ChartCell> cells)
    {
        int n = cells.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[b] = a; }
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                double ov = Overlap(cells[i].Top, cells[i].Bottom, cells[j].Top, cells[j].Bottom);
                if (ov <= 0) continue;
                if (ov / Math.Min(cells[i].Height, cells[j].Height) >= 0.5) Union(i, j);
            }
        var groups = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out var g)) groups[r] = g = new List<int>();
            g.Add(i);
        }
        return groups.Values.OrderBy(g => g.Average(i => cells[i].CenterY)).ToList();
    }

    static double Overlap(double a0, double a1, double b0, double b1) => Math.Max(0, Math.Min(a1, b1) - Math.Max(a0, b0));

    static string Compact(string? s) => new string((s ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray());

    static bool IsEmptySeatMarker(string? s)
    {
        string t = Compact(s);
        return t is "空位" or "空座" or "空";
    }

    // =====================================================================
    // 读表：xlsx / xlsm（含合并单元格与行高列宽） / csv
    // =====================================================================
    static List<ChartCell> ReadCells(string path)
    {
        string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
        if (ext == ".csv") return ReadCsvCells(path);
        using var wb = ExcelFile.OpenRead(path);
        var ws = wb.Worksheets.FirstOrDefault() ?? throw new Exception("Excel 无工作表");
        var used = ws.RangeUsed() ?? throw new Exception("Excel 为空");
        int maxRow = used.RangeAddress.LastAddress.RowNumber;
        int maxCol = used.RangeAddress.LastAddress.ColumnNumber;
        var merges = new Dictionary<(int, int), (int R1, int C1)>();
        foreach (var mr in ws.MergedRanges)
        {
            var ra = mr.RangeAddress;
            int r0 = ra.FirstAddress.RowNumber, c0 = ra.FirstAddress.ColumnNumber;
            int r1 = ra.LastAddress.RowNumber, c1 = ra.LastAddress.ColumnNumber;
            merges[(r0, c0)] = (r1, c1);
            if (r1 > maxRow) maxRow = r1;
            if (c1 > maxCol) maxCol = c1;
        }
        var rowTop = new double[maxRow + 2];
        var rowH = new double[maxRow + 2];
        double acc = 0;
        for (int r = 1; r <= maxRow; r++)
        {
            double h = 15;
            try { h = ws.Row(r).Height; } catch { }
            if (double.IsNaN(h) || h <= 0.05) h = 0.05;
            rowTop[r] = acc; rowH[r] = h; acc += h;
        }
        var colLeft = new double[maxCol + 2];
        var colW = new double[maxCol + 2];
        acc = 0;
        for (int c = 1; c <= maxCol; c++)
        {
            double w = 9;
            try { w = ws.Column(c).Width; } catch { }
            if (double.IsNaN(w) || w <= 0.05) w = 0.05;
            colLeft[c] = acc; colW[c] = w; acc += w;
        }
        var cells = new List<ChartCell>();
        foreach (var cell in used.CellsUsed())
        {
            string text = (cell.GetString() ?? "").Trim();
            if (text.Length == 0) continue;
            int r0 = cell.Address.RowNumber, c0 = cell.Address.ColumnNumber;
            if (r0 > maxRow || c0 > maxCol) continue;
            int r1 = r0, c1 = c0;
            if (merges.TryGetValue((r0, c0), out var m)) { r1 = m.R1; c1 = m.C1; }
            cells.Add(new ChartCell
            {
                Row = r0 - 1, Col = c0 - 1,
                Top = rowTop[r0], Bottom = rowTop[r1] + rowH[r1],
                Left = colLeft[c0], Right = colLeft[c1] + colW[c1],
                Text = text
            });
        }
        return cells;
    }

    static List<ChartCell> ReadCsvCells(string path)
    {
        string text;
        try { text = File.ReadAllText(path, Encoding.UTF8); }
        catch { text = File.ReadAllText(path, Encoding.Default); }
        var cells = new List<ChartCell>();
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        for (int r = 0; r < lines.Length; r++)
        {
            var fields = lines[r].TrimStart('\uFEFF').Split(',');
            for (int c = 0; c < fields.Length; c++)
            {
                string t = fields[c].Trim();
                if (t.Length == 0) continue;
                cells.Add(new ChartCell { Row = r, Col = c, Top = r, Bottom = r + 1, Left = c, Right = c + 1, Text = t });
            }
        }
        return cells;
    }
}
