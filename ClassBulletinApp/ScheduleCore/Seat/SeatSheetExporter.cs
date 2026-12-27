using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ScheduleCore.Seat;

/// <summary>
/// r338/r339 导出可编辑 / 可打印的座位表（.xlsx）：
/// 按真实座位位置排布 —— 讲台行在顶部（讲台左 / 右两侧放讲台侧加座）；
/// 总网格 Cols×Rows 逐格原位：主阵列 + 左 / 右外侧加座列 + 后排加座排（已标注加座格按原坐标显示，未标注格留浅灰空白格占位，不挪到文末）；
/// 文末只留未排座学生与图例 / 口径附注。纯数据导出，不写任何本机数据文件；A4 横向、按一页缩放。
/// </summary>
public static class SeatSheetExporter
{
    public const string SheetName = "座位表";

    static readonly XLColor Ink = XLColor.FromHtml("#1B2836");
    static readonly XLColor Body = XLColor.FromHtml("#475467");
    static readonly XLColor Muted = XLColor.FromHtml("#667085");
    static readonly XLColor Hint = XLColor.FromHtml("#98A2B3");
    static readonly XLColor Line = XLColor.FromHtml("#D5DCE6");
    static readonly XLColor Primary = XLColor.FromHtml("#1E4FA3");
    static readonly XLColor PrimarySoft = XLColor.FromHtml("#E9EFF9");
    static readonly XLColor PrimaryBorder = XLColor.FromHtml("#C2D2E9");
    static readonly XLColor BandFill = XLColor.FromHtml("#FFF8EA");
    static readonly XLColor BandEdge = XLColor.FromHtml("#E6D2AB");
    static readonly XLColor BandBlankFill = XLColor.FromHtml("#FAFBFD");
    static readonly XLColor BandBlankEdge = XLColor.FromHtml("#EDF1F6");
    static readonly XLColor PodiumFill = XLColor.FromHtml("#EEF4FC");

    public static string DefaultFileName(string? className, DateTime date)
    {
        string cls = string.IsNullOrWhiteSpace(className) ? "班级" : className.Trim();
        foreach (char ch in Path.GetInvalidFileNameChars()) cls = cls.Replace(ch, '_');
        return $"座位表_{cls}_{date:yyyyMMdd}.xlsx";
    }

    /// <summary>导出座位表；返回一句话摘要（不含路径，供界面状态行 / 诊断断言用）。</summary>
    public static string Export(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        string outPath, DateTime? time = null)
    {
        if (string.IsNullOrWhiteSpace(outPath)) throw new ArgumentException("导出路径不能为空", nameof(outPath));
        roster ??= new SeatRoster();
        seating ??= SeatService.CreateDefaultLayout();
        if (seating.Schema < 4) seating = SeatService.EnsureLayoutV4(seating);
        groups ??= SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        SeatService.EnsureDefaultScheme(groups);

        DateTime dt = time ?? DateTime.Now;
        int cols = Math.Max(1, seating.Cols);
        int rows = Math.Max(1, seating.Rows);
        int el = Math.Max(0, seating.ExtraLeftCols);
        int er = Math.Max(0, seating.ExtraRightCols);
        int eb = Math.Max(0, seating.ExtraBottomRows);
        int mainCols = SeatService.MainCols(seating);
        int mainRows = SeatService.MainRows(seating);
        string cls = string.IsNullOrWhiteSpace(roster.ClassName) ? "班级" : roster.ClassName.Trim();

        // 讲台左 / 右侧加座（按座槽顺序）：放在讲台同一行的两侧
        var podiumLeft = PodiumSlots(roster, groups, seating, "podium-left");
        var podiumRight = PodiumSlots(roster, groups, seating, "podium-right");

        // r340：总列数 = 总网格列数，不再为讲台侧加座补扩展列；讲台固定合并正中 2 格。
        // 偶数总列 = 正中两格（8 → 第 4、5 列），奇数总列取正中偏左两格（7 → 第 3、4 列）。
        // 讲台侧加座每侧最多 2 个，总网格最小 6 列，正中 2 格后左右各至少剩 2 格，不会溢出。
        int totalCols = cols;
        int podiumStartCol = cols <= 1 ? 1 : Math.Min(cols - 1, cols / 2);
        int podiumEndCol = Math.Min(totalCols, podiumStartCol + 1);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SheetName);
        ws.Style.Font.FontName = "微软雅黑";
        ws.Style.Font.FontSize = 10;
        for (int c = 1; c <= totalCols; c++) ws.Column(c).Width = 15.5;

        int row = 1;

        // ---- 标题 ----
        ws.Range(row, 1, row, totalCols).Merge();
        var title = ws.Cell(row, 1);
        title.Value = cls + " · 座位表";
        title.Style.Font.Bold = true;
        title.Style.Font.FontSize = 18;
        title.Style.Font.FontColor = Ink;
        title.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        title.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(row).Height = 32;
        row++;

        // ---- 副标题 ----
        ws.Range(row, 1, row, totalCols).Merge();
        var sub = ws.Cell(row, 1);
        sub.Value = $"导出时间 {dt:yyyy-MM-dd HH:mm}　·　总网格 {cols} 列 × {rows} 排（主阵列 {mainCols} × {mainRows}）　·　讲台在上方，学生面向讲台（↑）";
        sub.Style.Font.FontSize = 9;
        sub.Style.Font.FontColor = Muted;
        sub.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        sub.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(row).Height = 18;
        row++;

        // ---- 讲台行：讲台只占正中 2 格，左 / 右侧格放讲台侧加座，其余浅灰留白 ----
        int podiumRow = row;
        ws.Row(row).Height = podiumLeft.Count + podiumRight.Count > 0 ? 42 : 26;
        ws.Range(row, podiumStartCol, row, podiumEndCol).Merge();
        var pod = ws.Cell(row, podiumStartCol);
        pod.Value = "讲　台";
        pod.Style.Font.Bold = true;
        pod.Style.Font.FontSize = 12;
        pod.Style.Font.FontColor = Primary;
        pod.Style.Fill.BackgroundColor = PrimarySoft;
        pod.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        pod.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ThinBorder(ws.Range(row, podiumStartCol, row, podiumEndCol), PrimaryBorder);
        // 讲台左侧：从紧靠讲台的那格起往左排（第 1 位最靠讲台）
        for (int i = 0; i < podiumLeft.Count; i++)
            WritePodiumCell(ws.Cell(podiumRow, podiumStartCol - 1 - i), podiumLeft[i].Text, podiumLeft[i].Empty);
        // 讲台右侧：从紧靠讲台的那格起往右排
        for (int i = 0; i < podiumRight.Count; i++)
            WritePodiumCell(ws.Cell(podiumRow, podiumEndCol + 1 + i), podiumRight[i].Text, podiumRight[i].Empty);
        // 讲台行未被占用的格：浅灰空白占位（不填字、不占座），保持列位对齐
        for (int c = 1; c <= totalCols; c++)
        {
            if (c >= podiumStartCol && c <= podiumEndCol) continue;
            bool isSeat = false;
            for (int i = 0; i < podiumLeft.Count; i++)
                if (c == podiumStartCol - 1 - i) isSeat = true;
            for (int i = 0; i < podiumRight.Count; i++)
                if (c == podiumEndCol + 1 + i) isSeat = true;
            if (isSeat) continue;
            var blank = ws.Cell(podiumRow, c);
            blank.Style.Fill.BackgroundColor = BandBlankFill;
            ThinBorder(blank, BandBlankEdge);
        }
        row++;

        // ---- 总网格：主阵列 + 加座带逐格原位 ----
        int seatedMain = 0, emptyMain = 0;
        int bandMarked = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int outCol = c + 1;
                var box = ws.Cell(row, outCol);
                bool band = SeatService.IsBandCell(seating, r, c);
                string? idx = SeatService.IndexAt(seating, r, c);
                if (idx == null)
                {
                    // 加座带未标注格：留浅灰空白格占位（不占座）
                    box.Style.Fill.BackgroundColor = BandBlankFill;
                    ThinBorder(box, BandBlankEdge);
                    continue;
                }
                var cell = SeatService.CellOf(seating, idx);
                string sid = cell?.StudentId ?? "";
                if (band) bandMarked++;
                else if (sid.Length > 0) seatedMain++;
                else emptyMain++;

                if (sid.Length > 0)
                {
                    var (name, meta) = DescribeStudent(roster, groups, sid);
                    box.Value = meta.Length > 0 ? name + "\n" + meta : name;
                    box.Style.Font.Bold = true;
                    box.Style.Font.FontSize = band ? 10 : 11;
                    box.Style.Font.FontColor = Ink;
                }
                else
                {
                    box.Value = "空位";
                    box.Style.Font.FontSize = 9;
                    box.Style.Font.FontColor = Hint;
                }
                if (band)
                {
                    box.Style.Fill.BackgroundColor = BandFill;
                    ThinBorder(box, BandEdge);
                }
                else ThinBorder(box, Line);
                box.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                box.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                box.Style.Alignment.WrapText = true;
            }
            ws.Row(row).Height = 46;
            row++;
        }

        // ---- 未排座学生 + 图例 / 口径附注（不移动任何加座位置） ----
        var seatedIds = new HashSet<string>(
            seating.Cells.Where(c => !string.IsNullOrWhiteSpace(c.StudentId)).Select(c => c.StudentId!),
            StringComparer.Ordinal);
        var unseated = roster.ActiveStudents
            .Where(s => !seatedIds.Contains(s.StudentId))
            .Select(s => string.IsNullOrWhiteSpace(s.Name) ? "（未命名）" : s.Name.Trim()).ToList();
        SectionTitle(ws, ref row, totalCols, "附注");
        NoteLine(ws, ref row, totalCols, unseated.Count == 0
            ? "未排座学生：0 人（全部在读学生均已排座）"
            : $"未排座学生（{unseated.Count} 人）：{string.Join("、", unseated)}");
        bool hasBandArea = el + er + eb > 0;
        if (hasBandArea || bandMarked > 0)
            NoteLine(ws, ref row, totalCols,
                "加座带图例：浅黄格 = 已标注加座（按原位显示在左 / 右外侧列或后排，不挪到下方）；浅灰空白格 = 加座带未标注（该格不占座）。");
        if (podiumLeft.Count + podiumRight.Count > 0)
            NoteLine(ws, ref row, totalCols,
                "讲台侧加座图例：浅蓝格 = 讲台左 / 右侧加座（与讲台同一行，紧贴正中讲台左右排列）；浅灰空白格 = 讲台行其余格不作座位，仅保持列位对齐。");
        NoteLine(ws, ref row, totalCols,
            "口径：姓名 / 分组方案 · 组内编号（1号最强）；换座、换组不影响编号；讲台在上方，学生面向讲台（↑）。");

        // ---- 打印版式：A4 横向、一页宽 ----
        try
        {
            ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
            ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
            ws.PageSetup.FitToPages(1, 1);
            ws.PageSetup.CenterHorizontally = true;
            ws.PageSetup.Margins.Top = 0.4;
            ws.PageSetup.Margins.Bottom = 0.4;
            ws.PageSetup.Margins.Left = 0.3;
            ws.PageSetup.Margins.Right = 0.3;
        }
        catch { /* 打印设置失败不影响数据导出 */ }

        string? dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        wb.SaveAs(outPath);

        int podiumOccupied = podiumLeft.Count(x => !x.Empty) + podiumRight.Count(x => !x.Empty);
        return $"已导出座位表：主阵列 {mainCols}×{mainRows} · 已排 {seatedMain} 人 · 空位 {emptyMain} · 加座带 {bandMarked} 格 · 讲台侧 {podiumOccupied} 人";
    }

    static List<(string Text, bool Empty)> PodiumSlots(SeatRoster roster, MemberGroupsFile groups, SeatingLayout seating, string anchor)
    {
        var list = new List<(string, bool)>();
        foreach (var z in (seating.ExtraZones ?? new()).Where(z => z != null && z.Anchor == anchor))
        {
            foreach (string idx in SeatService.ExtraZoneSlots(z))
            {
                var cell = SeatService.CellOf(seating, idx);
                string sid = cell?.StudentId ?? "";
                if (sid.Length > 0) list.Add((StudentLine(roster, groups, sid), false));
                else list.Add(("空位", true));
            }
        }
        return list;
    }

    static void WritePodiumCell(IXLCell box, string text, bool empty)
    {
        box.Value = text;
        box.Style.Fill.BackgroundColor = PodiumFill;
        ThinBorder(box, PrimaryBorder);
        box.Style.Font.FontSize = empty ? 9 : 9.5;
        box.Style.Font.FontColor = empty ? Hint : Ink;
        box.Style.Font.Bold = !empty;
        box.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        box.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        box.Style.Alignment.WrapText = true;
    }

    static (string Name, string Meta) DescribeStudent(SeatRoster roster, MemberGroupsFile groups, string sid)
    {
        var st = roster.Find(sid);
        string name = st == null || st.Removed ? "（已移除）" : (string.IsNullOrWhiteSpace(st.Name) ? "（未命名）" : st.Name.Trim());
        var mg = SeatService.MemberGroupOf(groups, sid);
        string group = mg != null && !string.IsNullOrWhiteSpace(mg.Name) ? mg.Name.Trim() : "未分组";
        int tier = SeatService.TierOf(groups, sid);
        string meta = tier > 0 ? $"{group} · {tier}号" : group;
        return (name, meta);
    }

    static string StudentLine(SeatRoster roster, MemberGroupsFile groups, string sid)
    {
        var (name, meta) = DescribeStudent(roster, groups, sid);
        return $"{name}\n{meta}";
    }

    static void ThinBorder(IXLRange range, XLColor color)
    {
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.OutsideBorderColor = color;
    }

    static void ThinBorder(IXLCell cell, XLColor color)
    {
        cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        cell.Style.Border.OutsideBorderColor = color;
    }

    static void SectionTitle(IXLWorksheet ws, ref int row, int totalCols, string text)
    {
        if (row > 1) row++;
        ws.Range(row, 1, row, totalCols).Merge();
        var c = ws.Cell(row, 1);
        c.Value = text;
        c.Style.Font.Bold = true;
        c.Style.Font.FontSize = 11;
        c.Style.Font.FontColor = Primary;
        c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        c.Style.Fill.BackgroundColor = PrimarySoft;
        ws.Row(row).Height = 22;
        row++;
    }

    static void NoteLine(IXLWorksheet ws, ref int row, int totalCols, string text)
    {
        ws.Range(row, 1, row, totalCols).Merge();
        var c = ws.Cell(row, 1);
        c.Value = text;
        c.Style.Font.FontSize = 9.5;
        c.Style.Font.FontColor = Muted;
        c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        c.Style.Alignment.WrapText = true;
        ws.Row(row).Height = 18;
        row++;
    }
}
