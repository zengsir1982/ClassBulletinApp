using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Seat;

/// <summary>
/// 按图片位置排座：把 OCR 文本行（中心坐标 + 文本框宽高）聚成表格的排 / 列，
/// 再按当前座位布局对齐到主阵列 / 底排加座带 / 讲台侧加座。
/// <para>相比按文本行左上角坐标 + 相邻差值中位数硬聚类，这里：
/// ① 用文本框中心（长姓名 / 短姓名不错列）与文字框高度定容差；
/// ② 先按投影法估计拍照倾斜并纠偏（只有明显更整齐时才纠）；
/// ③ 过碎的簇并回首列数之内、按相邻簇间距补回空列 / 空排；
/// ④ 同表格解析口径：主阵列取占位最多的一段连续排 / 列，靠讲台一侧多出的排归讲台侧加座，
/// 另一侧多出的排归加座带，不再出现「全部被挤出主阵列、只落位几个」。</para>
/// </summary>
public static class SeatChartOcrMapper
{
    sealed class Pt
    {
        public SeatOcrCandidate C = null!;
        public string Name = "";
        public double X, Y, W, H;
    }

    sealed class Cluster
    {
        public List<Pt> Items = new();
        public double Sum;
        public int Count => Items.Count;
        public double Mean => Count > 0 ? Sum / Count : 0;
    }

    struct Pod
    {
        public bool Valid;
        public double X, Y, W, H;
    }

    const double MaxSkewDeg = 6.0;

    /// <summary>
    /// 把 OCR 候选（文本 + 中心坐标 X / Y + 框宽 W / 框高 H）映射成座位表命中：
    /// 主阵列 / 底排加座带的 R 以「靠讲台的一排为 0」计、C 以主阵列左边界为 0 计（左加座列为负、右加座列从 mainCols 起，
    /// 与 <see cref="SeatChartTableReader"/> 口径一致）；讲台同行两侧 / 靠讲台多出的零散排归讲台侧加座。
    /// layout 为空时按 8×6 主阵列、8×6 总网格处理。
    /// </summary>
    public static List<SeatChartNameHit> Map(IReadOnlyList<SeatOcrCandidate>? detected, SeatingLayout? layout)
    {
        var all = (detected ?? Array.Empty<SeatOcrCandidate>())
            .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Text)).ToList();
        if (all.Count == 0) return new();

        // 讲台：去掉空白后 2~8 字且含「讲台」（兼容「讲　台」/ 手写识别夹空白）
        SeatOcrCandidate? podiumCand = null;
        foreach (var c in all)
        {
            string t = Compact(c.Text);
            if (t.Length >= 2 && t.Length <= 8 && t.Contains("讲台", StringComparison.Ordinal)) { podiumCand = c; break; }
        }

        // 姓名候选：清洗（去 ※ / 尾部编号 / 多行第二行）；同姓名重复识别只留置信度最高的一条
        var pts = all
            .Where(c => !ReferenceEquals(c, podiumCand))
            .Select(c => (C: c, Name: SeatChartRosterBootstrap.ExtractName(c.Text)))
            .Where(x => x.Name.Length > 0)
            .GroupBy(x => SeatImporter.NormalizeName(x.Name), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.C.Confidence).First())
            .Select(x => new Pt
            {
                C = x.C, Name = x.Name,
                X = x.C.X, Y = x.C.Y, W = Math.Max(0, x.C.W), H = Math.Max(0, x.C.H)
            })
            .ToList();

        var pod = podiumCand == null
            ? default
            : new Pod
            {
                Valid = true, X = podiumCand.X, Y = podiumCand.Y,
                W = Math.Max(0, podiumCand.W), H = Math.Max(0, podiumCand.H)
            };

        int mainCols = layout != null ? SeatService.MainCols(layout) : 8;
        int mainRows = layout != null ? SeatService.MainRows(layout) : 6;
        int totalCols = layout?.Cols ?? mainCols;
        int totalRows = layout?.Rows ?? mainRows;
        int extraLeft = layout?.ExtraLeftCols ?? 0;
        if (mainCols < 1) mainCols = 1;
        if (mainRows < 1) mainRows = 1;
        if (totalCols < mainCols) totalCols = mainCols;
        if (totalRows < mainRows) totalRows = mainRows;

        if (pts.Count == 0) return new();

        // 文字框高度中位数：估计容差与纠偏
        double medH = Median(pts.Where(p => p.H > 0.5).Select(p => p.H).ToList());

        // 拍照倾斜校正（投影法）：图片明显歪斜（同一排左右高低差超过容差）时先转正
        if (medH > 0.5 && pts.Count >= 8)
        {
            double deg = EstimateSkew(pts, medH);
            if (Math.Abs(deg) >= 0.25)
            {
                double cx = pts.Average(p => p.X), cy = pts.Average(p => p.Y);
                foreach (var p in pts) RotatePoint(ref p.X, ref p.Y, cx, cy, deg);
                if (pod.Valid) RotatePoint(ref pod.X, ref pod.Y, cx, cy, deg);
            }
        }

        double spanX = Span(pts.Select(p => p.X));
        double spanY = Span(pts.Select(p => p.Y));
        double baseTol = medH > 0.5 ? medH : Math.Max(4.0, Math.Max(spanX, spanY) * 0.035);
        double tolX = Math.Max(6.0, 1.00 * baseTol);
        double tolY = Math.Max(4.0, 0.65 * baseTol);

        // 讲台同一排左右两侧的姓名 → 讲台侧加座（讲台居中，左右各若干）
        var zonePts = new List<Pt>();
        if (pod.Valid)
        {
            double podH = pod.H > 0.5 ? pod.H : baseTol;
            double podHalf = Math.Max(pod.W * 0.5, 0.35 * podH);
            foreach (var p in pts.ToList())
            {
                if (Math.Abs(p.Y - pod.Y) > Math.Max(tolY, 0.60 * podH)) continue;
                if (Math.Abs(p.X - pod.X) <= podHalf) continue;
                zonePts.Add(p);
                pts.Remove(p);
            }
        }
        if (pts.Count == 0)
        {
            var zoneOnly = new List<SeatChartNameHit>();
            if (pod.Valid && zonePts.Count > 0) zoneOnly.AddRange(BuildZones(zonePts, pod));
            return zoneOnly;
        }

        // ---- 列：按中心 X 聚簇 → 过碎的簇并回首列数之内 → 补回空列 → 对齐主阵列左边界 ----
        var colClusters = MergeOverSplit(Cluster1D(pts, p => p.X, tolX), Math.Max(1, totalCols));
        var colCenters = colClusters.Select(c => c.Mean).ToList();
        int[] colIndex = IndexClusters(colCenters, Math.Max(1, totalCols));
        var colOf = new Dictionary<Pt, int>();
        for (int k = 0; k < colClusters.Count; k++)
            foreach (var p in colClusters[k].Items) colOf[p] = colIndex[k];
        int nCols = colIndex.Length > 0 ? colIndex[^1] + 1 : 0;
        int colShift = ChooseColumnShift(pts, colOf, nCols, mainCols, totalCols, extraLeft);

        // ---- 排：按中心 Y 聚簇 → 并回首总排数之内 → 补回空排 → 按讲台位置定前后方向 ----
        var rowClusters = MergeOverSplit(Cluster1D(pts, p => p.Y, tolY), Math.Max(1, totalRows));
        var rowCenters = rowClusters.Select(c => c.Mean).ToList();
        int[] rowIndex = IndexClusters(rowCenters, Math.Max(1, totalRows));
        int maxRowIndex = rowIndex.Length > 0 ? rowIndex[^1] : 0;
        bool podiumBottom = pod.Valid && rowCenters.Count > 0 && pod.Y > Median(new List<double>(rowCenters));
        int nSlots = maxRowIndex + 1;

        // 靠讲台的一排 = 第 0 排；检测到的排比主阵列多时，取占位最多的一段连续 mainRows 排当主阵列
        int rowStart = 0;
        if (nSlots > mainRows)
        {
            var countByFront = new int[nSlots];
            for (int k = 0; k < rowClusters.Count; k++)
                countByFront[podiumBottom ? maxRowIndex - rowIndex[k] : rowIndex[k]] += rowClusters[k].Count;
            long window = 0;
            for (int j = 0; j < mainRows; j++) window += countByFront[j];
            long best = window;
            int maxStart = nSlots - mainRows;
            for (int s = 1; s <= maxStart; s++)
            {
                window += countByFront[s + mainRows - 1] - countByFront[s - 1];
                if (window > best) { best = window; rowStart = s; }
            }
        }

        var hits = new List<SeatChartNameHit>();
        var frontExtras = new List<Pt>();
        for (int k = 0; k < rowClusters.Count; k++)
        {
            int front = podiumBottom ? maxRowIndex - rowIndex[k] : rowIndex[k];
            int r = front - rowStart;
            foreach (var p in rowClusters[k].Items)
            {
                if (r < 0 && pod.Valid)
                {
                    // 比主阵列更靠讲台的零散排：讲台侧加座（与表格解析口径一致）
                    frontExtras.Add(p);
                    continue;
                }
                hits.Add(new SeatChartNameHit { RawText = p.Name, R = r, C = colOf[p] - colShift });
            }
        }
        hits = hits.OrderBy(h => h.R).ThenBy(h => h.C).ToList();
        if (pod.Valid && (zonePts.Count > 0 || frontExtras.Count > 0))
            hits.AddRange(BuildZones(zonePts.Concat(frontExtras).ToList(), pod));
        return hits;
    }

    /// <summary>讲台侧加座：离讲台近（先纵向、再横向）的为 1 号槽，左右分列。</summary>
    static List<SeatChartNameHit> BuildZones(List<Pt> zonePts, Pod pod)
    {
        var result = new List<SeatChartNameHit>();
        foreach (var side in new[] { "podium-left", "podium-right" })
        {
            bool left = side == "podium-left";
            var ordered = zonePts.Where(x => (x.X < pod.X) == left)
                .OrderBy(x => Math.Abs(x.Y - pod.Y))
                .ThenBy(x => Math.Abs(x.X - pod.X))
                .ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
            int slot = 1;
            foreach (var x in ordered)
                result.Add(new SeatChartNameHit { RawText = x.Name, IsZone = true, Zone = side, Slot = slot++ });
        }
        return result;
    }

    // =====================================================================
    // 拍照倾斜估计与旋转
    // =====================================================================
    /// <summary>
    /// 投影法估计倾斜角：把各文本中心按候选角旋转后投影到纵轴，同一排文字越集中（投影直方图平方和越大）角度越准。
    /// 只有明显比 0° 更整齐时才返回非零角，避免把摆正的图片拧歪。
    /// </summary>
    static double EstimateSkew(List<Pt> pts, double medH)
    {
        double bin = Math.Max(2.0, medH * 0.5);
        double cx = pts.Average(p => p.X), cy = pts.Average(p => p.Y);
        double Score(double deg)
        {
            double a = deg * Math.PI / 180.0;
            double cos = Math.Cos(a), sin = Math.Sin(a);
            var buckets = new Dictionary<int, int>();
            foreach (var p in pts)
            {
                double dx = p.X - cx, dy = p.Y - cy;
                double y = -dx * sin + dy * cos;
                int k = (int)Math.Floor(y / bin);
                buckets[k] = buckets.TryGetValue(k, out int n) ? n + 1 : 1;
            }
            double s = 0;
            foreach (int n in buckets.Values) s += (double)n * n;
            return s;
        }

        double baseScore = Score(0);
        if (baseScore <= 0) return 0;
        double bestDeg = 0, bestScore = baseScore;
        for (double deg = -MaxSkewDeg; deg <= MaxSkewDeg + 1e-6; deg += 0.75)
        {
            double sc = Score(deg);
            if (sc > bestScore) { bestScore = sc; bestDeg = deg; }
        }
        if (Math.Abs(bestDeg) < 1e-6) return 0;
        for (double deg = bestDeg - 0.75; deg <= bestDeg + 0.75 + 1e-6; deg += 0.25)
        {
            double sc = Score(deg);
            if (sc > bestScore) { bestScore = sc; bestDeg = deg; }
        }
        return bestScore >= baseScore * 1.10 ? bestDeg : 0;
    }

    static void RotatePoint(ref double x, ref double y, double cx, double cy, double deg)
    {
        double a = deg * Math.PI / 180.0;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        double dx = x - cx, dy = y - cy;
        x = cx + dx * cos + dy * sin;
        y = cy - dx * sin + dy * cos;
    }

    // =====================================================================
    // 1D 聚类、容量约束与栅格序号
    // =====================================================================
    static List<Cluster> Cluster1D(List<Pt> pts, Func<Pt, double> key, double tol)
    {
        var ordered = pts.OrderBy(key).ToList();
        var clusters = new List<Cluster>();
        foreach (var p in ordered)
        {
            double v = key(p);
            var last = clusters.Count > 0 ? clusters[^1] : null;
            if (last != null && v - last.Mean <= tol)
            {
                last.Items.Add(p);
                last.Sum += v;
            }
            else
            {
                var cl = new Cluster();
                cl.Items.Add(p);
                cl.Sum = v;
                clusters.Add(cl);
            }
        }
        return clusters;
    }

    /// <summary>
    /// 簇数超过布局允许的最大值时，反复合并「明显小于正常格距（最小相邻间距 &lt; 0.62 × 中位间距）」的相邻两簇（多半是抖动 / 长短姓名造成的过度拆分）；
    /// 间距都正常（真实排 / 列数多于布局）时不硬并，留给上层按越界提示，避免把两排真实学生压成一格。
    /// </summary>
    static List<Cluster> MergeOverSplit(List<Cluster> clusters, int maxCount)
    {
        clusters = clusters.OrderBy(c => c.Mean).ToList();
        while (clusters.Count > maxCount && clusters.Count >= 2)
        {
            int best = 0;
            double bestGap = double.MaxValue;
            var gaps = new List<double>(clusters.Count - 1);
            for (int i = 0; i + 1 < clusters.Count; i++)
            {
                double gap = clusters[i + 1].Mean - clusters[i].Mean;
                gaps.Add(gap);
                if (gap < bestGap) { bestGap = gap; best = i; }
            }
            double med = Median(gaps);
            if (med <= 1e-6 || bestGap >= 0.62 * med) break;
            var merged = new Cluster { Sum = clusters[best].Sum + clusters[best + 1].Sum };
            merged.Items.AddRange(clusters[best].Items);
            merged.Items.AddRange(clusters[best + 1].Items);
            clusters[best] = merged;
            clusters.RemoveAt(best + 1);
        }
        return clusters;
    }

    /// <summary>
    /// 递增簇中心 → 栅格序号：以相邻簇中心间距的中位数为格距，间距约 2 倍格距处自动补出一个空格（空列 / 空排）。
    /// 补空后序号超出布局容量时（间距估计被噪声带偏）退回顺序序号。
    /// </summary>
    static int[] IndexClusters(List<double> centers, int maxSlots)
    {
        int n = centers.Count;
        var idx = new int[n];
        if (n == 0) return idx;
        double pitch = 0;
        var gaps = new List<double>();
        for (int i = 1; i < n; i++)
            if (centers[i] - centers[i - 1] > 1e-6) gaps.Add(centers[i] - centers[i - 1]);
        if (gaps.Count > 0)
        {
            gaps.Sort();
            pitch = gaps[gaps.Count / 2];
        }
        int prev = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == 0 || pitch <= 1e-6) { idx[i] = i; prev = i; continue; }
            int k = (int)Math.Round((centers[i] - centers[0]) / pitch);
            if (k <= prev) k = prev + 1;
            idx[i] = k;
            prev = k;
        }
        if (idx[n - 1] >= Math.Max(1, maxSlots))
            for (int i = 0; i < n; i++) idx[i] = i;
        return idx;
    }

    /// <summary>
    /// 识别到的列 → 主阵列相对列移位：布局带左右外侧加座列时，判断左边有几列加座列。
    /// 以「落在主阵列的姓名数最多」为准，其次「落在总网格（主阵列 + 加座带）的姓名数最多」，再优先贴近布局的左加座列数 el。
    /// </summary>
    static int ChooseColumnShift(List<Pt> pts, Dictionary<Pt, int> colOf, int nCols, int mainCols, int totalCols, int extraLeft)
    {
        if (nCols <= mainCols) return 0;
        int maxS = nCols - mainCols;
        int bestS = 0;
        long bestMain = -1, bestValid = -1;
        int bestDist = int.MaxValue;
        for (int s = 0; s <= maxS; s++)
        {
            long inMain = 0, valid = 0;
            foreach (var p in pts)
            {
                int c = colOf[p] - s;
                if (c >= 0 && c < mainCols) { inMain++; valid++; continue; }
                int gc = extraLeft + c;
                if (gc >= 0 && gc < totalCols) valid++;
            }
            int dist = Math.Abs(s - extraLeft);
            if (inMain > bestMain
                || (inMain == bestMain && (valid > bestValid || (valid == bestValid && dist < bestDist))))
            {
                bestMain = inMain; bestValid = valid; bestDist = dist; bestS = s;
            }
        }
        return bestS;
    }

    static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        return values[values.Count / 2];
    }

    static double Span(IEnumerable<double> values)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var v in values) { if (v < min) min = v; if (v > max) max = v; }
        return max >= min ? max - min : 0;
    }

    static string Compact(string? s) => new string((s ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray());
}
