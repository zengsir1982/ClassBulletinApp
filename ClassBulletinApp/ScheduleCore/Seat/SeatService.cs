using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 座位表 / 考勤 / 点评 / 随机 / 双分组 / 座位包的核心业务规则（纯逻辑，不依赖 WPF）。
/// <para>所有口径以《座位表考勤点评_设计方案_v0.6.md》实现基线为准。</para>
/// </summary>
public static class SeatService
{
    public static string SessionKey(DateTime date, int period) => $"{date:yyyy-MM-dd}|{period}";
    public static string DateKey(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    /// <summary>
    /// r333：ID 必须保证同一毫秒 / 同一循环内批量生成也不重复。
    /// 旧实现截断成 prefix + 16 位时间戳（毫秒），位置小组转存一次循环建 8 个组会得到完全相同的 Id，
    /// 导致分组方案拖拽 / 右键移组都只命中 FirstOrDefault 的第 1 组。
    /// </summary>
    public static string NewId(string prefix = "s")
        => $"{prefix}{DateTime.Now:yyMMddHHmm}{Guid.NewGuid():N}"[..(prefix.Length + 16)];

    // =====================================================================
    // 记录人：登录身份 ≠ 记录人；默认取课表当节任课老师 + 当日调代课覆盖
    // =====================================================================

    /// <summary>
    /// 解析某日某节的课表任课老师（含单双周与当日调代课）。无底表 / 无老师返回 null。
    /// </summary>
    public static Lesson? LessonFor(DateTime date, int period, string? className, ScheduleFile? schedule,
        IEnumerable<LessonOverride>? overrides, string? semesterStartMonday = null)
    {
        if (string.IsNullOrWhiteSpace(className) || schedule?.Classes == null) return null;
        var cls = schedule.Classes.FirstOrDefault(c =>
            string.Equals(c.ClassName, className, StringComparison.OrdinalIgnoreCase)
            || string.Equals(StripManualSuffix(c.ClassName), StripManualSuffix(className), StringComparison.OrdinalIgnoreCase));
        if (cls?.Data == null) return null;

        int dayIdx = ((int)date.DayOfWeek + 6) % 7;   // 0=周一
        int parity = WeekHelper.GetParity(date, semesterStartMonday);
        var lessons = new List<Lesson>();
        if (cls.Data.TryGetValue(dayIdx, out var byPeriod) && byPeriod.TryGetValue(period, out var list) && list != null)
            lessons.AddRange(list.Where(l => l != null && (l.Week == 0 || l.Week == parity)));

        var map = OverrideExpander.MapForDate(overrides, className, date);
        string ovKey = OverrideExpander.CellKey(className, dayIdx, period);
        if (map.TryGetValue(ovKey, out var ov))
        {
            if (ov.IsEmpty) return null;
            if (!string.IsNullOrWhiteSpace(ov.Teacher) || !string.IsNullOrWhiteSpace(ov.Subject))
            {
                var replaced = lessons.FirstOrDefault();
                return new Lesson
                {
                    Period = period,
                    Subject = string.IsNullOrWhiteSpace(ov.Subject) ? (replaced?.Subject ?? "") : ov.Subject,
                    Teacher = string.IsNullOrWhiteSpace(ov.Teacher) ? (replaced?.Teacher ?? "") : ov.Teacher,
                    Week = 0,
                    TimeRange = replaced?.TimeRange ?? ""
                };
            }
        }
        return lessons.FirstOrDefault();
    }

    static string StripManualSuffix(string? s)
    {
        string n = s ?? "";
        if (n.EndsWith(ClassSchedule.ManualSuffix, StringComparison.Ordinal))
            return n[..^ClassSchedule.ManualSuffix.Length];
        if (n.EndsWith(ClassSchedule.LegacyManualSuffix, StringComparison.Ordinal))
            return n[..^ClassSchedule.LegacyManualSuffix.Length];
        return n;
    }

    /// <summary>默认记录人（课表当节老师）；无课表老师时返回空 Name，由界面让教师手选。</summary>
    public static SeatRecorder ResolveRecorder(DateTime date, int period, string? className,
        ScheduleFile? schedule, IEnumerable<LessonOverride>? overrides, string? semesterStartMonday = null)
    {
        var lesson = LessonFor(date, period, className, schedule, overrides, semesterStartMonday);
        string teacher = (lesson?.Teacher ?? "").Trim();
        return new SeatRecorder
        {
            Name = teacher,
            Subject = lesson?.Subject ?? "",
            Source = teacher.Length > 0 ? "timetable" : "public",
            Detail = teacher.Length > 0 ? $"课表第 {period} 节 · {lesson!.Subject}" : "课表无任课老师，请点上方记录人指定",
            TimetableTeacher = teacher
        };
    }

    /// <summary>手动更换记录人：只对当前 日期 + 节次 生效，绝不改课表。</summary>
    public static void SetManualRecorder(AttendanceFile file, DateTime date, int period, SeatRecorder recorder)
    {
        var s = GetOrCreateSession(file, date, period, recorder);
        s.RecorderManual = new SeatRecorder
        {
            Name = recorder.Name,
            Subject = recorder.Subject,
            Source = "manual",
            Detail = $"本节手动指定（{date:yyyy-MM-dd} 第 {period} 节）",
            TimetableTeacher = s.RecorderDefault.TimetableTeacher
        };
    }

    public static AttendanceSession GetOrCreateSession(AttendanceFile file, DateTime date, int period, SeatRecorder? fallback = null)
    {
        string key = SessionKey(date, period);
        var existing = file.Find(key);
        if (existing != null) return existing;
        var s = new AttendanceSession
        {
            SessionKey = key,
            Date = DateKey(date),
            Period = period,
            RecorderDefault = fallback ?? new SeatRecorder { Source = "public", Detail = "课表无任课老师" }
        };
        file.Sessions.Add(s);
        return s;
    }

    // =====================================================================
    // 主阵列、附加座区与位置小组
    // =====================================================================

    public const int MinCols = 6, MaxCols = 10, MinRows = 6, MaxRows = 8;

    /// <summary>默认 8 列步长（v0.4 前旧索引口径，供兼容调用；新代码用 <see cref="CellIndex"/>）。</summary>
    public static string MainCellIndex(int row, int col) => (row * 8 + col).ToString(CultureInfo.InvariantCulture);

    /// <summary>总网格格索引（按 layout.Cols 步长）：r * Cols + c。</summary>
    public static string CellIndex(SeatingLayout layout, int row, int col)
        => (row * Math.Max(1, layout.Cols) + col).ToString(CultureInfo.InvariantCulture);

    /// <summary>主阵列列数（扣除左右外侧连续加座列）。</summary>
    public static int MainCols(SeatingLayout l) => Math.Max(1, l.Cols - l.ExtraLeftCols - l.ExtraRightCols);
    /// <summary>主阵列排数（扣除底部连续加座排）。</summary>
    public static int MainRows(SeatingLayout l) => Math.Max(1, l.Rows - l.ExtraBottomRows);

    public static bool IsMainCell(SeatingLayout l, int r, int c)
        => r >= 0 && r < MainRows(l) && c >= l.ExtraLeftCols && c < l.Cols - l.ExtraRightCols;

    /// <summary>是否落在加座带（左/右加座列 ∪ 底部加座排）。</summary>
    public static bool IsBandCell(SeatingLayout l, int r, int c)
        => r >= 0 && r < l.Rows && c >= 0 && c < l.Cols && !IsMainCell(l, r, c);

    public static string BandKey(int r, int c) => r.ToString(CultureInfo.InvariantCulture) + "," + c.ToString(CultureInfo.InvariantCulture);

    public static bool TryParseBandKey(string? key, out int r, out int c)
    {
        r = c = -1;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split(',');
        return parts.Length == 2 && int.TryParse(parts[0], out r) && int.TryParse(parts[1], out c);
    }

    public static bool IsExtraMarked(SeatingLayout l, int r, int c)
        => IsBandCell(l, r, c) && (l.ExtraSeats ?? new()).Contains(BandKey(r, c), StringComparer.Ordinal);

    /// <summary>(r,c) → 格索引：主阵列或已标加座返回对应索引；未标加座带 / 越界返回 null。</summary>
    public static string? IndexAt(SeatingLayout l, int r, int c)
    {
        if (IsMainCell(l, r, c)) return CellIndex(l, r, c);
        if (IsExtraMarked(l, r, c)) return CellIndex(l, r, c);
        return null;
    }

    public static (int Row, int Col) CoordOf(SeatingLayout l, SeatCell cell)
    {
        if (cell.Row >= 0) return (cell.Row, cell.Col);
        if (int.TryParse(cell.Index, out int n) && l.Cols > 0) return (n / l.Cols, n % l.Cols);
        return (-1, -1);
    }

    public static SeatingLayout CreateDefaultLayout(int cols = 8, int rows = 6)
    {
        var layout = new SeatingLayout { Schema = 4, Cols = cols, Rows = rows };
        RebuildCells(layout);
        layout.Grouping = GeneratePositionGroups(layout, "grid2x3");
        return layout;
    }

    /// <summary>旧 schema（≤3，附加座区制）迁移到 v0.4 总网格 + 加座带；幂等。</summary>
    public static SeatingLayout EnsureLayoutV4(SeatingLayout v)
    {
        if (v == null) return new SeatingLayout();
        v.ExtraZones ??= new();
        v.ExtraSeats ??= new();
        v.Cells ??= new();
        v.FixedNotDrawn ??= new();
        v.Grouping ??= new SeatGrouping();
        v.Grouping.Groups ??= new();
        foreach (var z in v.ExtraZones) z.Slots ??= new();
        foreach (var g in v.Grouping.Groups) g.Slots ??= new();

        if (v.Schema >= 4)
        {
            ClampLayout(v);
            SanitizeExtraSeatsInPlace(v);
            return v;
        }

        // ---- 旧版迁移（只做一次；调用方负责先备份） ----
        int oldCols = v.Cols >= 2 ? v.Cols : 8;
        int oldRows = v.Rows >= 1 ? v.Rows : 6;
        int oldEL = 0;
        // 旧 cells 按旧步长解析坐标（旧代码固定 8 列 MainCellIndex）
        var mainSid = new Dictionary<(int, int), string?>();
        foreach (var c in v.Cells)
        {
            if (c.Row >= 0 && !c.Index.StartsWith("ex:", StringComparison.Ordinal))
                mainSid[(c.Row, c.Col)] = string.IsNullOrWhiteSpace(c.StudentId) ? null : c.StudentId;
        }
        var oldExtraSid = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var c in v.Cells.Where(c => c.Row < 0))
            if (c != null && !string.IsNullOrEmpty(c.Index) && !oldExtraSid.ContainsKey(c.Index))
                oldExtraSid[c.Index] = string.IsNullOrWhiteSpace(c.StudentId) ? null : c.StudentId;

        var podium = v.ExtraZones.Where(z => z.Anchor is "podium-left" or "podium-right").ToList();
        var ml = v.ExtraZones.FirstOrDefault(z => z.Anchor == "main-left");
        var mr = v.ExtraZones.FirstOrDefault(z => z.Anchor == "main-right");
        var back = v.ExtraZones.Where(z => z.Anchor is not ("podium-left" or "podium-right" or "main-left" or "main-right")).ToList();
        int el = ml != null ? 1 : 0;
        int er = mr != null ? 1 : 0;
        int eb = back.Count > 0 ? 1 : 0;
        int newCols = oldCols + el + er;
        int newRows = oldRows + eb;
        if (newCols > MaxCols) { newCols = MaxCols; }
        if (newRows > MaxRows) { newRows = MaxRows; }
        // 若已到上限导致放不下加座带，则不加带（学生回落未排座，数据不丢在 Cells 里）
        int bandRight = newCols - oldCols - el;   // 实际可用右加座列数
        int bandBottom = newRows - oldRows;

        var extraSid = new Dictionary<(int, int), string?>();
        var extraKeys = new List<string>();
        void PutZone(SeatExtraZone? z, int kind)
        {
            if (z == null) return;
            int n = 0;
            foreach (string idx in ExtraZoneSlots(z))
            {
                int r = -1, c = -1;
                if (kind == 0) { r = n; c = 0; }                              // main-left → 左加座列自上而下
                else if (kind == 1) { r = n; c = newCols - 1; }               // main-right → 右加座列自上而下
                else { r = oldRows; c = el + n; }                             // back-row → 最后一排从左往右（对齐主阵列）
                n++;
                if (r < 0 || r >= newRows || c < 0 || c >= newCols) continue;
                // 右加座列数量不足时不出带；底部软上限同理
                if (kind == 1 && bandRight <= 0) continue;
                if (kind == 2 && bandBottom <= 0) continue;
                var key = BandKey(r, c);
                if (extraKeys.Contains(key, StringComparer.Ordinal)) continue;
                extraKeys.Add(key);
                oldExtraSid.TryGetValue(idx, out var sid);
                extraSid[(r, c)] = sid;
            }
        }
        PutZone(ml, 0); PutZone(mr, 1);
        foreach (var z in back) PutZone(z, 2);

        int effEL = el > 0 ? 1 : 0;
        int effER = bandRight > 0 ? 1 : 0;
        int effEB = bandBottom > 0 ? 1 : 0;
        v.Schema = 4;
        v.Cols = newCols; v.Rows = newRows;
        v.ExtraLeftCols = effEL; v.ExtraRightCols = effER; v.ExtraBottomRows = effEB;
        v.ExtraSeats = extraKeys;
        v.ExtraZones = podium;

        var cells = new List<SeatCell>();
        int mRows = MainRows(v), mCols = MainCols(v);
        for (int r = 0; r < mRows; r++)
            for (int c = 0; c < mCols; c++)
            {
                int oc = c;   // 旧主阵列从 0 列开始
                mainSid.TryGetValue((r, oc), out var sid);
                cells.Add(new SeatCell { Index = CellIndex(v, r, v.ExtraLeftCols + c), Row = r, Col = v.ExtraLeftCols + c, StudentId = sid });
            }
        foreach (var key in extraKeys)
        {
            if (!TryParseBandKey(key, out int r, out int c)) continue;
            if (!IsBandCell(v, r, c)) continue;
            extraSid.TryGetValue((r, c), out var sid);
            cells.Add(new SeatCell { Index = CellIndex(v, r, c), Row = r, Col = c, StudentId = sid });
        }
        foreach (var z in podium)
        {
            if (string.IsNullOrWhiteSpace(z.Id)) continue;
            foreach (string idx in ExtraZoneSlots(z))
            {
                oldExtraSid.TryGetValue(idx, out var sid);
                cells.Add(new SeatCell { Index = idx, Row = -1, Col = -1, Zone = z.Id, StudentId = sid });
            }
        }
        v.Cells = cells;

        // 位置小组槽位按坐标重映射（主阵列尺寸不变时槽位与组不变）
        if (v.Grouping.Groups.Count > 0)
        {
            foreach (var g in v.Grouping.Groups)
            {
                var remapped = new List<string>();
                foreach (var slot in g.Slots)
                {
                    if (int.TryParse(slot, out int n) && oldCols > 0)
                    {
                        int r = n / oldCols, c = n % oldCols;
                        if (r >= 0 && r < mRows && c >= 0 && c < mCols)
                            remapped.Add(CellIndex(v, r, v.ExtraLeftCols + c));
                    }
                    else if (slot.StartsWith("ex:", StringComparison.Ordinal))
                        remapped.Add(slot);
                }
                g.Slots = remapped;
            }
            v.Grouping.Groups.RemoveAll(g => g.Slots.Count == 0);
        }
        else
        {
            v.Grouping = GeneratePositionGroups(v, v.Grouping.Mode ?? "grid2x3", v.GroupCols, v.GroupRows);
        }
        return v;
    }

    static void ClampLayout(SeatingLayout v)
    {
        if (v.Cols < MinCols) v.Cols = 8;
        if (v.Rows < MinRows) v.Rows = 6;
        if (v.Cols > MaxCols) v.Cols = MaxCols;
        if (v.Rows > MaxRows) v.Rows = MaxRows;
        if (v.ExtraLeftCols < 0) v.ExtraLeftCols = 0;
        if (v.ExtraRightCols < 0) v.ExtraRightCols = 0;
        if (v.ExtraBottomRows < 0) v.ExtraBottomRows = 0;
        while (v.ExtraLeftCols + v.ExtraRightCols > v.Cols - 2)
        {
            if (v.ExtraRightCols > 0) v.ExtraRightCols--; else v.ExtraLeftCols--;
        }
        if (v.ExtraBottomRows > v.Rows - 2) v.ExtraBottomRows = Math.Max(0, v.Rows - 2);
        if (v.GroupCols < 1) v.GroupCols = 2;
        if (v.GroupRows < 1) v.GroupRows = 3;
        if (v.Schema < 4) v.Schema = 4;
    }

    static void SanitizeExtraSeatsInPlace(SeatingLayout v)
    {
        var clean = new List<string>();
        foreach (var k in v.ExtraSeats ?? new())
            if (TryParseBandKey(k, out int r, out int c) && IsBandCell(v, r, c) && !clean.Contains(BandKey(r, c), StringComparer.Ordinal))
                clean.Add(BandKey(r, c));
        v.ExtraSeats = clean;
        // 仅保留讲台侧附加区（旧锚点若仍存在则先迁移已由 EnsureLayoutV4 处理）；
        // 同锚点重复区会导致重复 ex:pl:1 / ex:pr:1 座槽，只保留第一条
        var seenZones = new HashSet<string>(StringComparer.Ordinal);
        v.ExtraZones.RemoveAll(z => z.Anchor is not ("podium-left" or "podium-right") || !seenZones.Add(z.Anchor));
    }

    public static List<string> SanitizeExtraSeats(int cols, int rows, int el, int er, int eb, IEnumerable<string>? keys)
    {
        var tmp = new SeatingLayout { Schema = 4, Cols = cols, Rows = rows, ExtraLeftCols = el, ExtraRightCols = er, ExtraBottomRows = eb };
        var list = new List<string>();
        foreach (var k in keys ?? Enumerable.Empty<string>())
            if (TryParseBandKey(k, out int r, out int c) && IsBandCell(tmp, r, c))
            {
                var kk = BandKey(r, c);
                if (!list.Contains(kk, StringComparer.Ordinal)) list.Add(kk);
            }
        return list;
    }

    /// <summary>按总网格 / 加座带 / 已标加座重建 cells（保留原座学生；擂台侧 ex:pl/pr 原样保留）。</summary>
    public static void SyncExtraZoneCells(SeatingLayout layout)
    {
        if (layout == null) return;
        if (layout.Schema < 4) EnsureLayoutV4(layout);
        RebuildCells(layout);
    }

    public static void RebuildCells(SeatingLayout layout)
    {
        layout.Cells ??= new();
        layout.ExtraZones ??= new();
        layout.ExtraSeats ??= new();
        // 历史数据可能残留重复 Index，取第一条非空学生，避免 ToDictionary 抛重复键
        var old = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var c in layout.Cells)
        {
            if (c == null || string.IsNullOrEmpty(c.Index)) continue;
            if (!old.TryGetValue(c.Index, out var prev) || string.IsNullOrWhiteSpace(prev))
                old[c.Index] = string.IsNullOrWhiteSpace(c.StudentId) ? null : c.StudentId;
        }
        var cells = new List<SeatCell>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        int mRows = MainRows(layout), mCols = MainCols(layout);
        for (int r = 0; r < mRows; r++)
            for (int c = layout.ExtraLeftCols; c < layout.ExtraLeftCols + mCols; c++)
            {
                string idx = CellIndex(layout, r, c);
                if (!emitted.Add(idx)) continue;
                old.TryGetValue(idx, out var sid);
                cells.Add(new SeatCell { Index = idx, Row = r, Col = c, StudentId = sid });
            }
        foreach (var key in layout.ExtraSeats.ToList())
        {
            if (!TryParseBandKey(key, out int r, out int c) || !IsBandCell(layout, r, c)) continue;
            string idx = CellIndex(layout, r, c);
            if (!emitted.Add(idx)) continue;
            old.TryGetValue(idx, out var sid);
            cells.Add(new SeatCell { Index = idx, Row = r, Col = c, StudentId = sid });
        }
        foreach (var z in layout.ExtraZones)
        {
            if (string.IsNullOrWhiteSpace(z.Id)) continue;
            if (z.Anchor is not ("podium-left" or "podium-right")) continue;
            foreach (string idx in ExtraZoneSlots(z))
            {
                if (!emitted.Add(idx)) continue;
                old.TryGetValue(idx, out var sid);
                cells.Add(new SeatCell { Index = idx, Row = -1, Col = -1, Zone = z.Id, StudentId = sid });
            }
        }
        layout.Cells = cells;
    }

    /// <summary>旧名兼容：按 cols × rows 重建主阵列座槽（新模型走 <see cref="RebuildCells"/>）。</summary>
    public static void RebuildMainCells(SeatingLayout layout)
    {
        if (layout.Schema < 4) EnsureLayoutV4(layout);
        RebuildCells(layout);
    }

    public static IEnumerable<string> ExtraZoneSlots(SeatExtraZone zone)
    {
        for (int i = 1; i <= Math.Max(0, zone.Slots.Count); i++)
            yield return $"ex:{zone.Id}:{i}";
    }

    public static SeatCell? CellOf(SeatingLayout layout, string cellIndex)
        => layout.Cells.FirstOrDefault(c => string.Equals(c.Index, cellIndex, StringComparison.Ordinal));

    public static SeatCell? CellOfStudent(SeatingLayout layout, string? studentId)
        => string.IsNullOrWhiteSpace(studentId) ? null
            : layout.Cells.FirstOrDefault(c => string.Equals(c.StudentId, studentId, StringComparison.Ordinal));

    public static string? StudentAt(SeatingLayout layout, int row, int col)
        => CellOf(layout, CellIndex(layout, row, col))?.StudentId;

    /// <summary>
    /// 位置小组模板：grid2x3 / grid2x4 / grid4x2 / custom；只在主阵列（扣除加座带后的连续矩形）内切分。
    /// </summary>
    public static SeatGrouping GeneratePositionGroups(SeatingLayout layout, string mode, int customCols = 2, int customRows = 3)
    {
        int cols = MainCols(layout), rows = MainRows(layout);
        int cOff = layout.ExtraLeftCols;
        int gc = 2, gr = 3;
        switch (mode)
        {
            case "grid2x4": gc = 2; gr = 4; break;
            case "grid4x2": gc = 4; gr = 2; break;
            case "custom": gc = Math.Max(1, customCols); gr = Math.Max(1, customRows); break;
            default: mode = "grid2x3"; gc = 2; gr = 3; break;
        }
        var groups = new List<SeatPositionGroup>();
        string[] palette = { "pri", "teal", "amber", "violet", "rose", "blue", "green", "orange", "slate", "cyan", "pink", "lime" };
        int n = 0;
        // 从上到下、从左到右按「行带 × 列带」切分，保证组号顺序与自然阅读一致
        for (int r0 = 0; r0 < rows; r0 += gr)
        {
            for (int c0 = 0; c0 < cols; c0 += gc)
            {
                var slots = new List<string>();
                int r1 = Math.Min(r0 + gr, rows), c1 = Math.Min(c0 + gc, cols);
                for (int r = r0; r < r1; r++)
                    for (int c = c0; c < c1; c++)
                        slots.Add(CellIndex(layout, r, c + cOff));
                if (slots.Count == 0) continue;
                n++;
                groups.Add(new SeatPositionGroup
                {
                    Id = $"pg{n}",
                    Name = $"{n}组",
                    ColorKey = palette[(n - 1) % palette.Length],
                    Slots = slots
                });
            }
        }
        return new SeatGrouping { Mode = mode, CountEmptyAsSlot = true, Groups = groups };
    }

    /// <summary>座槽所属位置小组（"未分组" 返回 null）；仅为显示用。</summary>
    public static SeatPositionGroup? PositionGroupOf(SeatingLayout layout, string cellIndex)
        => layout.Grouping?.Groups.FirstOrDefault(g => g.Slots.Contains(cellIndex, StringComparer.Ordinal));

    public static List<string> OrderedGroupSlots(SeatingLayout layout, SeatPositionGroup group)
        => group.Slots
            .OrderBy(s => int.TryParse(s, out int n) ? n : int.MaxValue)
            .ThenBy(s => s, StringComparer.Ordinal)
            .ToList();

    /// <summary>整组对调预览/执行。onlyPeople=true 时两组实到人数必须相同，空位保持原位。</summary>
    public static bool TrySwapPositionGroups(SeatingLayout layout, string groupAId, string groupBId,
        bool onlyPeople, out string error, bool apply = true)
    {
        error = "";
        if (groupAId == groupBId) { error = "请选择两个不同的位置小组"; return false; }
        var a = layout.Grouping?.Groups.FirstOrDefault(g => g.Id == groupAId);
        var b = layout.Grouping?.Groups.FirstOrDefault(g => g.Id == groupBId);
        if (a == null || b == null) { error = "位置小组不存在"; return false; }

        var slotsA = OrderedGroupSlots(layout, a);
        var slotsB = OrderedGroupSlots(layout, b);
        var valsA = slotsA.Select(s => CellOf(layout, s)?.StudentId ?? null).ToList();
        var valsB = slotsB.Select(s => CellOf(layout, s)?.StudentId ?? null).ToList();

        List<string?> newA, newB;
        if (onlyPeople)
        {
            if (valsA.Count(v => v != null) != valsB.Count(v => v != null))
            {
                error = "两组实到人数不同，请使用「按座槽逐一交换」";
                return false;
            }
            var peopleA = valsA.Where(v => v != null).ToList();
            var peopleB = valsB.Where(v => v != null).ToList();
            int ia = 0, ib = 0;
            newA = valsA.Select(v => v != null ? peopleB[ia++] : null).ToList();
            newB = valsB.Select(v => v != null ? peopleA[ib++] : null).ToList();
        }
        else
        {
            newA = Enumerable.Repeat<string?>(null, slotsA.Count).ToList();
            newB = Enumerable.Repeat<string?>(null, slotsB.Count).ToList();
            for (int i = 0; i < Math.Max(slotsA.Count, slotsB.Count); i++)
            {
                string? va = i < valsA.Count ? valsA[i] : null;
                string? vb = i < valsB.Count ? valsB[i] : null;
                if (i < newA.Count) newA[i] = vb;
                if (i < newB.Count) newB[i] = va;
            }
        }
        if (apply)
        {
            for (int i = 0; i < slotsA.Count; i++) SetCellStudent(layout, slotsA[i], newA[i]);
            for (int i = 0; i < slotsB.Count; i++) SetCellStudent(layout, slotsB[i], newB[i]);
            layout.UpdatedAt = DateTime.Now;
        }
        return true;
    }

    /// <summary>两座对调 / 挪位（两格都有学生=互换；一格有人一格空=挪到空位）。加座带已标格同主阵列一样参与。</summary>
    public static bool SwapCells(SeatingLayout layout, string cellIndexA, string cellIndexB, out string error)
    {
        error = "";
        if (layout == null) { error = "座位表不存在"; return false; }
        if (string.IsNullOrWhiteSpace(cellIndexA) || string.IsNullOrWhiteSpace(cellIndexB))
        { error = "座位不存在"; return false; }
        if (string.Equals(cellIndexA, cellIndexB, StringComparison.Ordinal))
        { error = "请拖到另一个座位"; return false; }
        var a = CellOf(layout, cellIndexA);
        var b = CellOf(layout, cellIndexB);
        if (a == null || b == null) { error = "座位不存在"; return false; }
        if (string.Equals(a.StudentId ?? "", b.StudentId ?? "", StringComparison.Ordinal))
        { error = "两个座位都是空位（或同一学生），无需对调"; return false; }
        (a.StudentId, b.StudentId) = (b.StudentId, a.StudentId);
        layout.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>两列对调：只交换主阵列第 colA / colB 列（相对主阵列 0 起）全部座槽；加座带与讲台侧不动。</summary>
    public static bool SwapColumns(SeatingLayout layout, int colA, int colB, out string error)
    {
        error = "";
        if (layout == null) { error = "座位表不存在"; return false; }
        if (colA == colB) { error = "请拖到另一列"; return false; }
        int mc = MainCols(layout);
        if (colA < 0 || colB < 0 || colA >= mc || colB >= mc)
        { error = "列号超出范围"; return false; }
        bool any = false;
        for (int r = 0; r < MainRows(layout); r++)
        {
            var ca = CellOf(layout, CellIndex(layout, r, layout.ExtraLeftCols + colA));
            var cb = CellOf(layout, CellIndex(layout, r, layout.ExtraLeftCols + colB));
            if (ca == null || cb == null) continue;
            (ca.StudentId, cb.StudentId) = (cb.StudentId, ca.StudentId);
            any = true;
        }
        if (!any) { error = "该列没有可对调的座槽"; return false; }
        layout.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>两排对调：只交换主阵列第 rowA / rowB 排（相对主阵列 0 起）全部座槽；加座带与讲台侧不动。</summary>
    public static bool SwapRows(SeatingLayout layout, int rowA, int rowB, out string error)
    {
        error = "";
        if (layout == null) { error = "座位表不存在"; return false; }
        if (rowA == rowB) { error = "请拖到另一排"; return false; }
        int mr = MainRows(layout);
        if (rowA < 0 || rowB < 0 || rowA >= mr || rowB >= mr)
        { error = "排号超出范围"; return false; }
        bool any = false;
        int mc = MainCols(layout);
        for (int c = 0; c < mc; c++)
        {
            int cc = layout.ExtraLeftCols + c;
            var ca = CellOf(layout, CellIndex(layout, rowA, cc));
            var cb = CellOf(layout, CellIndex(layout, rowB, cc));
            if (ca == null || cb == null) continue;
            (ca.StudentId, cb.StudentId) = (cb.StudentId, ca.StudentId);
            any = true;
        }
        if (!any) { error = "该排没有可对调的座槽"; return false; }
        layout.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>按名单顺序一键排座：清空主阵列座槽，把在读学生从主阵列第 1 排左到右依次落位；加座带已标格与讲台侧保持不动。</summary>
    public static (int Placed, int Unplaced) AutoArrangeByRosterOrder(SeatRoster roster, SeatingLayout seating)
    {
        if (roster == null || seating == null) return (0, 0);
        EnsureLayoutV4(seating);
        foreach (var cell in seating.Cells)
        {
            if (cell.Row < 0 || cell.Index.StartsWith("ex:", StringComparison.Ordinal)) continue;
            if (IsMainCell(seating, cell.Row, cell.Col)) cell.StudentId = null;
        }
        var extraSeated = new HashSet<string>(
            seating.Cells.Where(c => !(c.Row >= 0 && IsMainCell(seating, c.Row, c.Col)) && !string.IsNullOrWhiteSpace(c.StudentId))
                         .Select(c => c.StudentId!), StringComparer.Ordinal);
        var todo = roster.ActiveStudents
            .Where(s => !string.IsNullOrWhiteSpace(s.StudentId) && !extraSeated.Contains(s.StudentId))
            .ToList();
        int placed = 0;
        int cols = MainCols(seating), rows = MainRows(seating);
        for (int r = 0; r < rows && placed < todo.Count; r++)
        {
            for (int c = 0; c < cols && placed < todo.Count; c++)
            {
                string idx = CellIndex(seating, r, seating.ExtraLeftCols + c);
                SetCellStudent(seating, idx, todo[placed].StudentId);
                placed++;
            }
        }
        return (placed, Math.Max(0, todo.Count - placed));
    }

    public static void SetCellStudent(SeatingLayout layout, string cellIndex, string? studentId)
    {
        var cell = CellOf(layout, cellIndex);
        if (cell == null)
        {
            cell = new SeatCell { Index = cellIndex };
            if (cellIndex.StartsWith("ex:", StringComparison.Ordinal))
            {
                var parts = cellIndex.Split(':');
                if (parts.Length >= 3) { cell.Row = -1; cell.Zone = parts[1]; }
            }
            else if (int.TryParse(cellIndex, out int n) && layout.Cols > 0)
            {
                cell.Row = n / layout.Cols;
                cell.Col = n % layout.Cols;
            }
            layout.Cells.Add(cell);
        }
        cell.StudentId = string.IsNullOrWhiteSpace(studentId) ? null : studentId;
    }

    /// <summary>
    /// 应用总网格与加座带配置（v0.4）：保留同坐标主阵列 / 已标加座 / 讲台侧学生；
    /// 主阵列尺寸变化时按当前模板（默认 2列×3行）重算位置小组；否则槽位按相对坐标平移重映射。
    /// </summary>
    public static LayoutConfigResult ApplyLayoutConfig(SeatingLayout layout, int cols, int rows,
        int extraLeft, int extraRight, int extraBottom, IEnumerable<string>? extraKeys)
    {
        EnsureLayoutV4(layout);
        var res = new LayoutConfigResult();
        cols = Math.Clamp(cols, MinCols, MaxCols);
        rows = Math.Clamp(rows, MinRows, MaxRows);
        extraLeft = Math.Max(0, extraLeft); extraRight = Math.Max(0, extraRight); extraBottom = Math.Max(0, extraBottom);
        while (extraLeft + extraRight > cols - 2)
        {
            if (extraRight > 0) extraRight--; else extraLeft--;
        }
        if (extraBottom > rows - 2) extraBottom = Math.Max(0, rows - 2);

        int oldCols = Math.Max(1, layout.Cols);
        int oldEL = layout.ExtraLeftCols, oldER = layout.ExtraRightCols;
        int oldMainCols = MainCols(layout), oldMainRows = MainRows(layout);
        int newMainCols = cols - extraLeft - extraRight, newMainRows = rows - extraBottom;
        res.MainChanged = oldMainCols != newMainCols || oldMainRows != newMainRows;
        res.MainCols = newMainCols; res.MainRows = newMainRows;
        res.Cols = cols; res.Rows = rows;
        res.OldExtraLeft = oldEL;

        var oldKeys = new HashSet<string>(layout.ExtraSeats ?? new(), StringComparer.Ordinal);
        var newKeys = SanitizeExtraSeats(cols, rows, extraLeft, extraRight, extraBottom, extraKeys);
        var newKeySet = new HashSet<string>(newKeys, StringComparer.Ordinal);
        res.DroppedExtra = oldKeys.Count(k => !newKeySet.Contains(k));
        res.ExtraMarked = newKeys.Count;

        // 旧座学生按「类型 + 坐标」整理
        var oldMainSid = new Dictionary<(int, int), string?>();
        var oldExtraSid = new Dictionary<(int, int), string?>();
        var podiumSid = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var c in layout.Cells)
        {
            string? sid = string.IsNullOrWhiteSpace(c.StudentId) ? null : c.StudentId;
            if (c.Row < 0)
            {
                if (c.Index.StartsWith("ex:", StringComparison.Ordinal)) podiumSid[c.Index] = sid;
                continue;
            }
            if (IsMainCell(layout, c.Row, c.Col)) oldMainSid[(c.Row, c.Col)] = sid;
            else oldExtraSid[(c.Row, c.Col)] = sid;
        }

        // 主阵列学生：按相对主阵列坐标迁移；超出新主阵列 → 未排座（计入 RemovedOccupied）
        var newMainSid = new Dictionary<(int, int), string?>();
        foreach (var kv in oldMainSid)
        {
            var (r, c) = kv.Key;
            int relC = c - oldEL;
            if (r >= 0 && r < newMainRows && relC >= 0 && relC < newMainCols)
                newMainSid[(r, extraLeft + relC)] = kv.Value;
            else if (kv.Value != null)
                res.RemovedOccupied++;
        }
        // 已标加座学生：仅同坐标仍在新加座带且仍已标注时保留，否则未排座
        var newExtraSid = new Dictionary<(int, int), string?>();
        foreach (var kv in oldExtraSid)
        {
            var (r, c) = kv.Key;
            if (newKeySet.Contains(BandKey(r, c)))
                newExtraSid[(r, c)] = kv.Value;
            else if (kv.Value != null)
                res.RemovedOccupied++;
        }

        layout.Schema = 4;
        layout.Cols = cols; layout.Rows = rows;
        layout.ExtraLeftCols = extraLeft; layout.ExtraRightCols = extraRight; layout.ExtraBottomRows = extraBottom;
        layout.ExtraSeats = newKeys;
        layout.ExtraZones = (layout.ExtraZones ?? new()).Where(z => z.Anchor is "podium-left" or "podium-right").ToList();
        layout.Cells = new List<SeatCell>();
        for (int r = 0; r < newMainRows; r++)
            for (int c = extraLeft; c < extraLeft + newMainCols; c++)
            {
                newMainSid.TryGetValue((r, c), out var sid);
                layout.Cells.Add(new SeatCell { Index = CellIndex(layout, r, c), Row = r, Col = c, StudentId = sid });
            }
        foreach (var key in newKeys)
        {
            if (!TryParseBandKey(key, out int r, out int c)) continue;
            newExtraSid.TryGetValue((r, c), out var sid);
            layout.Cells.Add(new SeatCell { Index = CellIndex(layout, r, c), Row = r, Col = c, StudentId = sid });
        }
        foreach (var z in layout.ExtraZones)
        {
            if (string.IsNullOrWhiteSpace(z.Id)) continue;
            foreach (string idx in ExtraZoneSlots(z))
            {
                podiumSid.TryGetValue(idx, out var sid);
                layout.Cells.Add(new SeatCell { Index = idx, Row = -1, Col = -1, Zone = z.Id, StudentId = sid });
            }
        }

        if (res.MainChanged)
        {
            layout.Grouping = GeneratePositionGroups(layout, layout.Grouping?.Mode ?? "grid2x3", layout.GroupCols, layout.GroupRows);
        }
        else
        {
            // 主阵列尺寸不变：位置小组槽位按相对坐标平移重映射（组结构与空位随槽不变）
            foreach (var g in layout.Grouping.Groups)
            {
                var mapped = new List<string>();
                foreach (var slot in g.Slots)
                {
                    if (int.TryParse(slot, out int n))
                    {
                        int r = n / oldCols, c = n % oldCols;
                        int relC = c - oldEL;
                        if (r >= 0 && r < newMainRows && relC >= 0 && relC < newMainCols)
                            mapped.Add(CellIndex(layout, r, extraLeft + relC));
                    }
                    else if (slot.StartsWith("ex:", StringComparison.Ordinal)) mapped.Add(slot);
                }
                g.Slots = mapped.Distinct(StringComparer.Ordinal).ToList();
            }
            layout.Grouping.Groups.RemoveAll(g => g.Slots.Count == 0);
            layout.Grouping.Mode ??= "grid2x3";
        }
        layout.UpdatedAt = DateTime.Now;
        return res;
    }

    /// <summary>深拷贝布局（界面先试探性计算改网格影响，不改原对象）。</summary>
    public static SeatingLayout CloneLayout(SeatingLayout v) => new()
    {
        Schema = v.Schema, Cols = v.Cols, Rows = v.Rows,
        ExtraLeftCols = v.ExtraLeftCols, ExtraRightCols = v.ExtraRightCols, ExtraBottomRows = v.ExtraBottomRows,
        ExtraSeats = (v.ExtraSeats ?? new()).ToList(),
        GroupCols = v.GroupCols, GroupRows = v.GroupRows,
        ExtraZones = (v.ExtraZones ?? new()).Select(z => new SeatExtraZone { Id = z.Id, Name = z.Name, Anchor = z.Anchor, Slots = z.Slots.ToList() }).ToList(),
        Cells = (v.Cells ?? new()).Select(c => new SeatCell { Index = c.Index, Row = c.Row, Col = c.Col, Zone = c.Zone, StudentId = c.StudentId }).ToList(),
        FixedNotDrawn = (v.FixedNotDrawn ?? new()).ToList(),
        Grouping = new SeatGrouping
        {
            Mode = v.Grouping?.Mode ?? "grid2x3", CountEmptyAsSlot = v.Grouping?.CountEmptyAsSlot ?? true,
            Groups = (v.Grouping?.Groups ?? new()).Select(g => new SeatPositionGroup { Id = g.Id, Name = g.Name, ColorKey = g.ColorKey, Slots = g.Slots.ToList() }).ToList()
        },
        UpdatedAt = v.UpdatedAt, EditorName = v.EditorName
    };

    /// <summary>在加座带标注 / 取消标注一格（编辑态点空白格增、取消标记减）；返回是否成功。</summary>
    public static bool SetExtraBandMark(SeatingLayout layout, int r, int c, bool on, out string message)
    {
        message = "";
        EnsureLayoutV4(layout);
        if (!IsBandCell(layout, r, c)) { message = "该格不在加座带内"; return false; }
        string key = BandKey(r, c);
        var list = layout.ExtraSeats ??= new();
        if (on)
        {
            if (list.Contains(key, StringComparer.Ordinal)) return false;
            list.Add(key);
            RebuildCells(layout);
            layout.UpdatedAt = DateTime.Now;
            message = $"已标注加座：总第 {r + 1} 排第 {c + 1} 列";
            return true;
        }
        var cell = CellOf(layout, CellIndex(layout, r, c));
        if (cell != null && !string.IsNullOrWhiteSpace(cell.StudentId))
        { message = "该加座还有学生，请先把学生移出座位再取消加座标注"; return false; }
        if (!list.Remove(key)) return false;
        layout.Cells.RemoveAll(x => string.Equals(x.Index, CellIndex(layout, r, c), StringComparison.Ordinal));
        layout.UpdatedAt = DateTime.Now;
        message = $"已取消加座标注：总第 {r + 1} 排第 {c + 1} 列（该格留空）";
        return true;
    }

    /// <summary>分组方案内分层号（1 号最强，按 StudentIds 顺序）；未分组返回 0。</summary>
    public static int TierOf(MemberGroupsFile file, string? studentId)
    {
        if (string.IsNullOrWhiteSpace(studentId)) return 0;
        var g = MemberGroupOf(file, studentId);
        if (g == null) return 0;
        int i = g.StudentIds.FindIndex(x => string.Equals(x, studentId, StringComparison.Ordinal));
        return i < 0 ? 0 : i + 1;
    }

    /// <summary>调整某组成员顺序（分层号随之改写）；可选把学生从当前方案其他组移出。</summary>
    public static void SetGroupMembers(MemberGroupsFile file, string groupId, IEnumerable<string> orderedIds)
    {
        var active = EnsureDefaultScheme(file).Active;
        if (active == null) return;
        var g = active.Groups.FirstOrDefault(x => x.Id == groupId);
        if (g == null) return;
        var ids = orderedIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        foreach (var other in active.Groups)
            if (other.Id != groupId)
                other.StudentIds.RemoveAll(id => ids.Contains(id, StringComparer.Ordinal));
        g.StudentIds = ids;
    }

    /// <summary>从当前位置小组转存一份分组方案方案（按组内已落座学生，空位不计）。</summary>
    public static MemberGroupScheme SchemeFromPositionGroups(SeatingLayout layout, string name = "合作小组")
    {
        var scheme = new MemberGroupScheme { Id = NewId("mg"), Name = name, CreatedFrom = "位置小组转存" };
        foreach (var pg in layout.Grouping.Groups)
        {
            var ids = pg.Slots
                .Select(s => CellOf(layout, s)?.StudentId)
                .OfType<string>()
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            scheme.Groups.Add(new MemberGroup
            {
                Id = NewId("g"),
                Name = pg.Name,
                ColorKey = pg.ColorKey,
                StudentIds = ids
            });
        }
        return scheme;
    }

    public static MemberGroupScheme DefaultMemberScheme()
    {
        var s = new MemberGroupScheme { Id = "coop", Name = "合作小组", CreatedFrom = "默认分组方案" };
        s.Groups.Add(new MemberGroup { Id = "g1", Name = "1组", ColorKey = "pri" });
        s.Groups.Add(new MemberGroup { Id = "g2", Name = "2组", ColorKey = "teal" });
        return s;
    }

    public static MemberGroupsFile EnsureDefaultScheme(MemberGroupsFile file)
    {
        file.Schemes ??= new();
        if (file.Schemes.Count == 0) file.Schemes.Add(DefaultMemberScheme());
        if (file.Schemes.All(s => s.Id != file.ActiveSchemeId))
            file.ActiveSchemeId = file.Schemes[0].Id;
        return file;
    }

    public static MemberGroup? MemberGroupOf(MemberGroupsFile file, string? studentId)
    {
        var active = EnsureDefaultScheme(file).Active;
        return active?.Groups.FirstOrDefault(g => g.StudentIds.Contains(studentId ?? "", StringComparer.Ordinal));
    }

    // =====================================================================
    // 名单合并（StableId 主键对齐，禁止按姓名匹配）
    // =====================================================================

    public static (SeatRoster Merged, SeatDiff Diff) MergeRoster(SeatRoster current,
        IEnumerable<RosterExchangeStudent> incoming, string? className = null, string fileName = "")
    {
        var merged = new SeatRoster
        {
            Schema = 1,
            ClassName = string.IsNullOrWhiteSpace(className) ? current.ClassName : className!,
            ClassKey = current.ClassKey,
            Imports = current.Imports.ToList()
        };
        var byId = new Dictionary<string, SeatStudent>(StringComparer.Ordinal);
        foreach (var s in current.Students)
        {
            var clone = Clone(s);
            merged.Students.Add(clone);
            if (!string.IsNullOrWhiteSpace(clone.StudentId)) byId[clone.StudentId] = clone;
            foreach (var alias in clone.AliasStableIds)
                if (!string.IsNullOrWhiteSpace(alias)) byId[alias] = clone;
        }
        var diff = new SeatDiff();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int no = 0;
        foreach (var item in incoming)
        {
            string sid = (item.StableId ?? "").Trim();
            string name = (item.Name ?? "").Trim();
            if (name.Length == 0) continue;
            if (sid.Length == 0) sid = "nm:" + name;   // 仅无稳定 ID 的手工表兜底
            seen.Add(sid);
            no++;
            if (byId.TryGetValue(sid, out var existing))
            {
                if (existing.Removed)
                {
                    existing.Removed = false;
                    existing.Status = "active";
                    diff.Added++;
                    diff.Items.Add(new SeatDiffItem { Kind = "restore", StudentId = sid, Text = name, Detail = "恢复已移除档案" });
                }
                else if (!string.Equals(existing.Name, name, StringComparison.Ordinal))
                {
                    diff.Renamed++;
                    diff.Items.Add(new SeatDiffItem { Kind = "rename", StudentId = sid, Text = $"{existing.Name} → {name}" });
                    existing.Name = name;
                    existing.UpdatedAt = DateTime.Now;
                }
                else
                {
                    diff.Unchanged++;
                }
                existing.Status = "active";
                if (!string.IsNullOrWhiteSpace(item.StudentNo)) existing.StudentNo = item.StudentNo.Trim();
                if (existing.SeatNo == 0) existing.SeatNo = no;
            }
            else
            {
                var st = new SeatStudent
                {
                    StudentId = sid, Name = name, StudentNo = (item.StudentNo ?? "").Trim(),
                    SeatNo = no, Origin = "rosterfile"
                };
                merged.Students.Add(st);
                byId[sid] = st;
                diff.Added++;
                diff.Items.Add(new SeatDiffItem { Kind = "add", StudentId = sid, Text = name });
            }
        }
        foreach (var st in merged.Students)
        {
            if (st.IsActive && !seen.Contains(st.StudentId))
            {
                st.Status = "left";
                diff.Left++;
                diff.Items.Add(new SeatDiffItem { Kind = "left", StudentId = st.StudentId, Text = st.Name, Detail = "档案保留，可恢复" });
            }
        }
        merged.Imports.Add(new SeatImportLog
        {
            Kind = "roster", FileName = fileName,
            Added = diff.Added, Renamed = diff.Renamed, Left = diff.Left, Unchanged = diff.Unchanged
        });
        return (merged, diff);
    }

    static SeatStudent Clone(SeatStudent s) => new()
    {
        StudentId = s.StudentId, StudentNo = s.StudentNo, Name = s.Name, Status = s.Status,
        Removed = s.Removed, SeatNo = s.SeatNo, Origin = s.Origin,
        CreatedAt = s.CreatedAt, UpdatedAt = s.UpdatedAt,
        AliasStableIds = s.AliasStableIds.ToList(), Aliases = s.Aliases.ToList()
    };

    /// <summary>彻底移除学生：姓名不再显示，历史考勤 / 点评 / 抽人按 studentId 匿名保留统计。</summary>
    public static bool RemoveStudentCompletely(SeatRoster roster, string studentId)
    {
        var st = roster.Find(studentId);
        if (st == null) return false;
        st.Removed = true;
        st.Name = "";
        st.StudentNo = "";
        st.UpdatedAt = DateTime.Now;
        return true;
    }

    public static string DisplayName(SeatRoster roster, string? studentId)
    {
        var st = roster.Find(studentId);
        return st == null || st.Removed ? "（已移除）" : st.Name;
    }

    // =====================================================================
    // 座位包（.cbseat / EntitySeatPlan）：校验 → 差异预览 → 只覆盖三类数据
    // =====================================================================

    public static SeatDiff DiffSeatPackage(SeatRoster curRoster, SeatingLayout curSeating, MemberGroupsFile curGroups, SeatPackage pkg)
    {
        var diff = new SeatDiff();
        var curById = curRoster.Students.ToDictionary(s => s.StudentId, StringComparer.Ordinal);
        var newById = pkg.Roster.Students.ToDictionary(s => s.StudentId, StringComparer.Ordinal);
        foreach (var st in pkg.Roster.Students)
        {
            if (!curById.TryGetValue(st.StudentId, out var old))
            {
                diff.Added++;
                diff.Items.Add(new SeatDiffItem { Kind = "add", StudentId = st.StudentId, Text = st.Name });
            }
            else if (!string.Equals(old.Name, st.Name, StringComparison.Ordinal))
            {
                diff.Renamed++;
                diff.Items.Add(new SeatDiffItem { Kind = "rename", StudentId = st.StudentId, Text = $"{old.Name} → {st.Name}" });
            }
            else diff.Unchanged++;
        }
        foreach (var old in curRoster.Students.Where(s => s.IsActive))
            if (!newById.ContainsKey(old.StudentId))
            {
                diff.Left++;
                diff.Items.Add(new SeatDiffItem { Kind = "left", StudentId = old.StudentId, Text = old.Name });
            }

        var oldSeats = curSeating.Cells.Where(c => !string.IsNullOrWhiteSpace(c.StudentId))
            .ToDictionary(c => c.StudentId!, c => c.Index, StringComparer.Ordinal);
        var newSeats = pkg.Seating.Cells.Where(c => !string.IsNullOrWhiteSpace(c.StudentId))
            .ToDictionary(c => c.StudentId!, c => c.Index, StringComparer.Ordinal);
        foreach (var kv in newSeats)
            if (!oldSeats.TryGetValue(kv.Key, out var oldIdx) || oldIdx != kv.Value)
            {
                diff.SeatChanged++;
                diff.Items.Add(new SeatDiffItem { Kind = "seat", StudentId = kv.Key, Text = DisplayName(pkg.Roster, kv.Key), Detail = $"{oldSeats.GetValueOrDefault(kv.Key, "未排")} → {kv.Value}" });
            }

        string OldGroupOf(string? sid)
        {
            var g = MemberGroupOf(curGroups, sid);
            return g?.Id ?? "";
        }
        string NewGroupOf(string? sid)
        {
            var g = MemberGroupOf(EnsureDefaultScheme(pkg.MemberGroups), sid);
            return g?.Id ?? "";
        }
        foreach (var st in pkg.Roster.Students)
            if (OldGroupOf(st.StudentId) != NewGroupOf(st.StudentId)) diff.GroupChanged++;
        return diff;
    }

    /// <summary>
    /// 应用座位包：只覆盖 roster / seating / member_groups 三类数据；
    /// 绝不触碰 attendance / reviews / draw。返回差异摘要。
    /// </summary>
    public static SeatDiff ApplySeatPackage(SeatRoster curRoster, SeatingLayout curSeating, MemberGroupsFile curGroups, SeatPackage pkg)
    {
        var diff = DiffSeatPackage(curRoster, curSeating, curGroups, pkg);
        curRoster.ClassName = string.IsNullOrWhiteSpace(pkg.ClassName) ? curRoster.ClassName : pkg.ClassName;
        curRoster.ClassKey = string.IsNullOrWhiteSpace(pkg.ClassKey) ? curRoster.ClassKey : pkg.ClassKey;
        curRoster.Students = pkg.Roster.Students.Select(Clone).ToList();
        curRoster.Imports.Add(new SeatImportLog
        {
            Kind = "seatpackage", FileName = pkg.ClassName,
            Added = diff.Added, Renamed = diff.Renamed, Left = diff.Left, Unchanged = diff.Unchanged
        });
        curSeating.Schema = 4;
        curSeating.Cols = pkg.Seating.Cols;
        curSeating.Rows = pkg.Seating.Rows;
        curSeating.ExtraLeftCols = pkg.Seating.ExtraLeftCols;
        curSeating.ExtraRightCols = pkg.Seating.ExtraRightCols;
        curSeating.ExtraBottomRows = pkg.Seating.ExtraBottomRows;
        curSeating.ExtraSeats = (pkg.Seating.ExtraSeats ?? new()).ToList();
        curSeating.GroupCols = pkg.Seating.GroupCols;
        curSeating.GroupRows = pkg.Seating.GroupRows;
        curSeating.ExtraZones = pkg.Seating.ExtraZones;
        curSeating.Cells = pkg.Seating.Cells;
        curSeating.FixedNotDrawn = pkg.Seating.FixedNotDrawn;
        curSeating.Grouping = pkg.Seating.Grouping;
        curSeating.UpdatedAt = DateTime.Now;
        curSeating.EditorName = pkg.ExportedBy;
        curGroups.Schemes = pkg.MemberGroups.Schemes;
        curGroups.ActiveSchemeId = pkg.MemberGroups.ActiveSchemeId;
        EnsureDefaultScheme(curGroups);
        return diff;
    }

    public static SeatPackage BuildSeatPackage(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        string className, string classKey, string exportedBy)
        => new()
        {
            Schema = "cbseat/1",
            Kind = "seatplan",
            ExportedAt = DateTime.Now,
            ExportedBy = exportedBy,
            ClassName = className,
            ClassKey = classKey,
            Roster = new SeatRoster
            {
                Schema = 1, ClassName = className, ClassKey = classKey,
                Students = roster.Students.Select(Clone).ToList()
            },
            Seating = seating,
            MemberGroups = EnsureDefaultScheme(groups)
        };

    public static RosterExchangeFile BuildRosterExchange(SeatRoster roster, string className, string source = "grades")
        => new()
        {
            Schema = "cbbroster/1",
            ExportedAt = DateTime.Now,
            Source = source,
            ClassName = className,
            Students = roster.ActiveStudents.Select(s => new RosterExchangeStudent
            {
                StableId = s.StudentId, StudentNo = s.StudentNo, Name = s.Name
            }).ToList()
        };

    // =====================================================================
    // 考勤
    // =====================================================================

    public static void SetAttendanceStatus(AttendanceFile file, AttendanceSession session, string studentId,
        string status, SeatRecorder recorder, string note = "")
    {
        if (!session.Records.TryGetValue(studentId, out var rec))
        {
            rec = new AttendanceRecord { Status = "present", Recorder = recorder };
            session.Records[studentId] = rec;
        }
        if (rec.Status == status && string.IsNullOrWhiteSpace(note)) return;
        rec.Revisions.Add(new AttendanceRevision
        {
            From = rec.Status, To = status, Recorder = recorder, At = DateTime.Now, Note = note
        });
        rec.Status = status;
        rec.Recorder = recorder;
        rec.RecordedAt = DateTime.Now;
    }

    public static string StatusText(string status) => status switch
    {
        "late" => "迟到", "leave" => "请假", "absent" => "缺勤", _ => "出勤"
    };

    // =====================================================================
    // 点评与小组得分
    // =====================================================================

    // ---- r348：评价方案（标签权重） ----

    static void CleanReviewTagWeights(Dictionary<string, int> map, List<string> tags, bool praise)
    {
        // 权重表里出现（且权重非 0）、标签列表里没有的标签补进标签池（手改文件 / 旧版本容错）；
        // 标签列表里有但权重表没有 = 沿用方案默认分。
        foreach (var key in map.Keys.ToList())
        {
            int raw = map[key];
            string k = (key ?? "").Trim();
            if (!string.Equals(k, key, StringComparison.Ordinal))
            {
                map.Remove(key!);
                if (k.Length > 0 && raw != 0) map[k] = raw;
            }
            if (k.Length == 0 || raw == 0) continue;
            if (!tags.Contains(k, StringComparer.Ordinal)) tags.Add(k);
        }
        var keep = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in tags)
        {
            if (!map.TryGetValue(t, out int w)) continue;
            int v = praise ? Math.Abs(w) : -Math.Abs(w);
            if (v != 0) keep[t] = v;
        }
        map.Clear();
        foreach (var kv in keep) map[kv.Key] = kv.Value;
    }

    /// <summary>
    /// r348：保证 settings 至少有一套评价方案，并规范化所有方案（Id / 名称 / 标签 / 权重符号）；
    /// 默认把当前方案镜像回旧字段 PraiseWeight / RemindWeight / QuickPraiseTags / QuickRemindTags。
    /// 旧版 settings.json 没有 ReviewSchemes 时，自动把旧字段迁成「默认方案」。
    /// </summary>
    public static ReviewScheme EnsureActiveReviewScheme(SeatSettings settings, bool syncMirror = true)
    {
        if (settings.ReviewSchemes == null) settings.ReviewSchemes = new();
        if (settings.ReviewSchemes.Count == 0)
        {
            var first = new ReviewScheme
            {
                Id = "rs_default",
                Name = "默认方案",
                PraiseWeight = Math.Abs(settings.PraiseWeight),
                RemindWeight = -Math.Abs(settings.RemindWeight),
                PraiseTags = (settings.QuickPraiseTags ?? new List<string>()).Select(x => (x ?? "").Trim())
                    .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList(),
                RemindTags = (settings.QuickRemindTags ?? new List<string>()).Select(x => (x ?? "").Trim())
                    .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList()
            };
            settings.ReviewSchemes.Add(first);
            settings.ActiveReviewSchemeId = first.Id;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < settings.ReviewSchemes.Count; i++)
        {
            var rs = settings.ReviewSchemes[i] ??= new ReviewScheme();
            rs.PraiseTags ??= new();
            rs.RemindTags ??= new();
            rs.PraiseTagWeights ??= new();
            rs.RemindTagWeights ??= new();
            rs.Name = string.IsNullOrWhiteSpace(rs.Name) ? $"方案{i + 1}" : rs.Name.Trim();
            if (string.IsNullOrWhiteSpace(rs.Id) || !ids.Add(rs.Id))
            {
                rs.Id = NewId("rs");
                while (!ids.Add(rs.Id)) rs.Id = NewId("rs");
            }
            // 允许默认分为 0（等于该类型不自动计分），但符号统一：表扬 >= 0 / 提醒 <= 0
            rs.PraiseWeight = Math.Abs(rs.PraiseWeight);
            rs.RemindWeight = -Math.Abs(rs.RemindWeight);
            // 标签去空白 / 去重
            static List<string> NormTags(List<string> src)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var res = new List<string>();
                foreach (var t in src)
                {
                    string s = (t ?? "").Trim();
                    if (s.Length > 0 && seen.Add(s)) res.Add(s);
                }
                return res;
            }
            var pt = NormTags(rs.PraiseTags);
            rs.PraiseTags.Clear(); rs.PraiseTags.AddRange(pt);
            var rt = NormTags(rs.RemindTags);
            rs.RemindTags.Clear(); rs.RemindTags.AddRange(rt);
            CleanReviewTagWeights(rs.PraiseTagWeights, rs.PraiseTags, true);
            CleanReviewTagWeights(rs.RemindTagWeights, rs.RemindTags, false);
        }
        var active = settings.ReviewSchemes.FirstOrDefault(x => string.Equals(x.Id, settings.ActiveReviewSchemeId, StringComparison.Ordinal));
        if (active == null)
        {
            active = settings.ReviewSchemes[0];
            settings.ActiveReviewSchemeId = active.Id;
        }
        if (syncMirror)
        {
            settings.PraiseWeight = active.PraiseWeight;
            settings.RemindWeight = active.RemindWeight;
            settings.QuickPraiseTags = active.PraiseTags.ToList();
            settings.QuickRemindTags = active.RemindTags.ToList();
        }
        return active;
    }

    /// <summary>r348：当前生效的评价方案（settings 尚未规范化时用旧字段合成临时默认方案，不修改 settings）。</summary>
    public static ReviewScheme ActiveReviewScheme(SeatSettings settings)
    {
        if (settings.ReviewSchemes != null && settings.ReviewSchemes.Count > 0)
        {
            var hit = settings.ReviewSchemes.FirstOrDefault(x => x != null && string.Equals(x.Id, settings.ActiveReviewSchemeId, StringComparison.Ordinal))
                      ?? settings.ReviewSchemes.FirstOrDefault(x => x != null);
            if (hit != null) return hit;
        }
        return new ReviewScheme
        {
            Id = "rs_default",
            Name = "默认方案",
            PraiseWeight = settings.PraiseWeight,
            RemindWeight = settings.RemindWeight,
            PraiseTags = (settings.QuickPraiseTags ?? new List<string>()).ToList(),
            RemindTags = (settings.QuickRemindTags ?? new List<string>()).ToList()
        };
    }

    /// <summary>r348：当前方案下某个（类型 + 标签）的每条权重：命中标签权重优先，否则回退方案默认分。</summary>
    public static int ReviewWeight(SeatSettings settings, string kind, string tag)
    {
        var sch = ActiveReviewScheme(settings);
        string t = (tag ?? "").Trim();
        if (kind == "praise")
        {
            if (t.Length > 0 && sch.PraiseTagWeights != null && sch.PraiseTagWeights.TryGetValue(t, out int w) && w != 0) return w;
            return sch.PraiseWeight;
        }
        if (t.Length > 0 && sch.RemindTagWeights != null && sch.RemindTagWeights.TryGetValue(t, out int rw) && rw != 0) return rw;
        return sch.RemindWeight;
    }

    /// <summary>r348：单条点评的计入分 = 权重 × 分值倍数（Points 旧记录默认 1）。三处计分统一走这里。</summary>
    public static int ReviewScore(SeatSettings settings, ReviewEvent e)
        => ReviewWeight(settings, e.Kind, e.Tag) * Math.Max(1, e.Points);

    public static List<string> ActivePraiseTags(SeatSettings settings) => ActiveReviewScheme(settings).PraiseTags ?? new List<string>();
    public static List<string> ActiveRemindTags(SeatSettings settings) => ActiveReviewScheme(settings).RemindTags ?? new List<string>();

    public static ReviewEvent AddReview(ReviewsFile file, AttendanceSession session, string studentId,
        string kind, string tag, string text, SeatRecorder recorder, string? batchId, string source, int points = 1)
    {
        var ev = new ReviewEvent
        {
            Id = NewId("rv"),
            SessionKey = session.SessionKey,
            StudentId = studentId,
            Kind = kind == "reminder" ? "reminder" : "praise",
            Points = Math.Clamp(points, 1, 10),
            Tag = (tag ?? "").Trim(),
            Text = (text ?? "").Trim(),
            Recorder = recorder,
            CreatedAt = DateTime.Now,
            Display = true,
            BatchId = batchId,
            Source = source
        };
        file.Events.Add(ev);
        return ev;
    }

    public static bool RevokeReview(ReviewsFile file, string id, string by)
    {
        var ev = file.Events.FirstOrDefault(e => e.Id == id);
        if (ev == null || ev.Revoked) return false;
        ev.Revoked = true;
        ev.RevokedAt = DateTime.Now;
        ev.RevokedBy = by;
        return true;
    }

    public static List<ReviewEvent> TodayPraise(ReviewsFile file, DateTime date, SeatSettings settings)
        => file.Events.Where(e => !e.Revoked && e.Kind == "praise"
                                  && e.CreatedAt.Date == date.Date
                                  && (settings.DisplayMode != "praise" || e.Display))
            .OrderBy(e => e.CreatedAt).ToList();

    public static List<SeatGroupScore> ComputeGroupScores(MemberGroupsFile groups, ReviewsFile reviews,
        SeatSettings settings, DateTime? since = null)
    {
        EnsureDefaultScheme(groups);
        var active = groups.Active!;
        var live = reviews.Events.Where(e => !e.Revoked && (!since.HasValue || e.CreatedAt.Date >= since.Value.Date)).ToList();
        var res = active.Groups.Select(g => new SeatGroupScore
        {
            GroupId = g.Id, Name = g.Name, StudentIds = g.StudentIds.ToList()
        }).ToList();
        foreach (var e in live)
        {
            var g = res.FirstOrDefault(x => x.StudentIds.Contains(e.StudentId, StringComparer.Ordinal));
            if (g == null) continue;
            if (e.Kind == "praise") g.Praise++;
            else g.Remind++;
            // 每条按 1~10 分记权（旧记录 Points 默认 1，口径不变）；r348：命中标签权重优先
            g.Score += ReviewScore(settings, e);
        }
        return res.OrderByDescending(g => g.Score).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// r337 个人得分排行榜：口径与 <see cref="ComputeGroupScores"/> 完全一致（未撤销点评，表扬 / 提醒权重 × 每条 1~10 分），
    /// 所以小组成员个人分之和 = 小组分。名单取当前在读学生（含未分组，未分组也计入个人榜），按分数降序 →
    /// 表扬多优先 → 提醒少优先 → 姓名；同分并列名次（1,2,2,4）。
    /// </summary>
    public static List<SeatStudentScore> ComputeStudentScores(SeatRoster? roster, MemberGroupsFile groups, ReviewsFile reviews,
        SeatSettings settings, DateTime? since = null)
    {
        EnsureDefaultScheme(groups);
        var res = (roster?.ActiveStudents ?? new List<SeatStudent>()).Select(st =>
        {
            var mg = MemberGroupOf(groups, st.StudentId);
            string gn = mg != null && !string.IsNullOrWhiteSpace(mg.Name) ? mg.Name.Trim() : "未分组";
            return new SeatStudentScore { StudentId = st.StudentId, Name = st.Name ?? "", GroupName = gn };
        }).ToList();
        if (res.Count == 0) return res;
        var map = new Dictionary<string, SeatStudentScore>(StringComparer.Ordinal);
        foreach (var x in res) if (!map.ContainsKey(x.StudentId)) map[x.StudentId] = x;

        var live = reviews.Events.Where(e => !e.Revoked && (!since.HasValue || e.CreatedAt.Date >= since.Value.Date));
        foreach (var e in live)
        {
            if (e.StudentId == null || !map.TryGetValue(e.StudentId, out var x)) continue;
            if (e.Kind == "praise") x.Praise++;
            else x.Remind++;
            // 与小组得分同一条公式：旧记录 Points 默认 1，按 1~10 分加权；r348：命中标签权重优先
            x.Score += ReviewScore(settings, e);
        }

        var sorted = res.OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Praise)
            .ThenBy(x => x.Remind)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ThenBy(x => x.StudentId, StringComparer.Ordinal)
            .ToList();
        int rank = 0, prev = int.MinValue;
        for (int i = 0; i < sorted.Count; i++)
        {
            if (i == 0 || sorted[i].Score != prev) { rank = i + 1; prev = sorted[i].Score; }
            sorted[i].Rank = rank;
        }
        return sorted;
    }

    public static (int Praise, int Remind) StudentReviewCounts(ReviewsFile reviews, string studentId, DateTime? since = null)
    {
        var live = reviews.Events.Where(e => !e.Revoked && e.StudentId == studentId
                                            && (!since.HasValue || e.CreatedAt.Date >= since.Value.Date)).ToList();
        return (live.Count(e => e.Kind == "praise"), live.Count(e => e.Kind == "reminder"));
    }

    /// <summary>
    /// r338 姓名卡四角加权分：口径同小组得分 / 个人榜（未撤销事件，权重 × 每条 1~10 分）。
    /// 表扬分一般为正、提醒分按 RemindWeight（默认 -1）为负；为 0 时由界面留空。
    /// </summary>
    public static (int PraiseScore, int RemindScore) StudentReviewWeights(ReviewsFile reviews, string studentId, SeatSettings settings)
    {
        int praise = 0, remind = 0;
        foreach (var e in reviews.Events)
        {
            if (e.Revoked || !string.Equals(e.StudentId, studentId, StringComparison.Ordinal)) continue;
            int pts = Math.Max(1, e.Points);
            int w = ReviewWeight(settings, e.Kind, e.Tag);
            if (e.Kind == "praise") praise += w * pts;
            else remind += w * pts;
        }
        return (praise, remind);
    }

    /// <summary>r338：加权分带符号显示（+6 / -3），供姓名卡角标使用。</summary>
    public static string SignedScore(int score) => score > 0 ? "+" + score.ToString(CultureInfo.InvariantCulture)
        : score.ToString(CultureInfo.InvariantCulture);

    // =====================================================================
    // 随机抽人（本轮不重复默认开）
    // =====================================================================

    /// <summary>随机池：已排座 + 非固定不抽 + 本节非请假/缺勤 + 本轮未抽过（按设置）+ 范围筛选。</summary>
    public static List<string> DrawPool(SeatRoster roster, SeatingLayout seating, AttendanceSession? session,
        DrawFile draw, SeatSettings settings, string scope = "all")
    {
        var seated = seating.Cells
            .Where(c => !string.IsNullOrWhiteSpace(c.StudentId))
            .Select(c => c.StudentId!)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var drawn = new HashSet<string>(StringComparer.Ordinal);
        if (settings.RandomNoRepeat && draw.Current != null)
            drawn = draw.Current.Drawn.Select(d => d.StudentId).ToHashSet(StringComparer.Ordinal);

        var pool = new List<string>();
        foreach (var st in roster.ActiveStudents)
        {
            if (!seated.Contains(st.StudentId)) continue;
            if (seating.FixedNotDrawn.Contains(st.StudentId, StringComparer.Ordinal)) continue;
            if (drawn.Contains(st.StudentId)) continue;
            if (session != null && session.Records.TryGetValue(st.StudentId, out var rec)
                && (rec.Status == "leave" || rec.Status == "absent")) continue;

            if (scope.StartsWith("pos:", StringComparison.Ordinal))
            {
                var g = seating.Grouping.Groups.FirstOrDefault(x => x.Id == scope[4..]);
                if (g == null || !g.Slots.Any(s => string.Equals(CellOf(seating, s)?.StudentId, st.StudentId, StringComparison.Ordinal)))
                    continue;
            }
            // 分组方案范围需方案数据，统一走 DrawPoolWithGroups
            pool.Add(st.StudentId);
        }
        return pool;
    }

    public static List<string> DrawPoolWithGroups(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        AttendanceSession? session, DrawFile draw, SeatSettings settings, string scope = "all")
    {
        if (!scope.StartsWith("mem:", StringComparison.Ordinal))
            return DrawPool(roster, seating, session, draw, settings, scope);
        var gid = scope[4..];
        var grp = EnsureDefaultScheme(groups).Active?.Groups.FirstOrDefault(g => g.Id == gid);
        var basePool = DrawPool(roster, seating, session, draw, settings, "all");
        return grp == null ? basePool : basePool.Where(id => grp.StudentIds.Contains(id, StringComparer.Ordinal)).ToList();
    }

    /// <summary>按当前人数设置重抽一批（每次重抽替换“本批展示”，但计入本轮已抽）。</summary>
    public static DrawBatch? DrawBatch(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups,
        AttendanceSession? session, DrawFile draw, SeatSettings settings, int count, SeatRecorder recorder,
        string scope = "all", Random? rng = null)
    {
        var pool = DrawPoolWithGroups(roster, seating, groups, session, draw, settings, scope);
        if (pool.Count == 0 || count < 1) return null;
        count = Math.Min(count, pool.Count);
        rng ??= new Random();
        var picked = pool.OrderBy(_ => rng.Next()).Take(count).ToList();
        if (draw.Current == null)
        {
            draw.Rounds.Add(new DrawRound
            {
                RoundId = NewId("rd"),
                StartedAt = DateTime.Now,
                Scope = scope == "all" ? "全班（排除请假 / 缺勤）" : scope
            });
        }
        var round = draw.Current!;
        round.Pool = pool;
        var batch = new DrawBatch
        {
            BatchId = NewId("bt"),
            Count = picked.Count,
            StudentIds = picked,
            Source = "random",
            At = DateTime.Now,
            Recorder = recorder
        };
        round.Batches.Add(batch);
        foreach (var id in picked)
            round.Drawn.Add(new DrawEntry { StudentId = id, At = DateTime.Now, Recorder = recorder });
        settings.LastRandomCount = count;
        return batch;
    }

    /// <summary>重置本轮：开启新一轮，已抽集合清空。</summary>
    public static DrawRound ResetRound(DrawFile draw)
    {
        if (draw.Current != null) draw.Current.EndedAt = DateTime.Now;
        var r = new DrawRound { RoundId = NewId("rd"), StartedAt = DateTime.Now };
        draw.Rounds.Add(r);
        return r;
    }

    // =====================================================================
    // 导出（本节考勤 / 点评汇总 CSV）
    // =====================================================================

    public static string ExportSessionCsv(SeatRoster roster, AttendanceSession session)
    {
        var sb = new StringBuilder();
        sb.AppendLine("学号,姓名,状态,记录人,课表任课老师,是否手改");
        foreach (var st in roster.ActiveStudents)
        {
            session.Records.TryGetValue(st.StudentId, out var rec);
            string status = StatusText(rec?.Status ?? "present");
            var recorder = session.CurrentRecorder;
            sb.AppendLine(string.Join(",",
                Csv(st.StudentNo), Csv(st.Name), Csv(status),
                Csv(recorder.Display), Csv(session.RecorderDefault.TimetableTeacher),
                Csv(session.RecorderManual != null ? "是" : "否")));
        }
        return sb.ToString();
    }

    /// <summary>导出全天考勤：每行一名学生、每列一个节次状态，表头下附该节记录人行。</summary>
    public static string ExportDayCsv(SeatRoster roster, AttendanceFile attendance, DateTime date)
    {
        var key = DateKey(date);
        var day = (attendance.Sessions ?? new List<AttendanceSession>())
            .Where(s => s.Date == key).OrderBy(s => s.Period).ToList();
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", new[] { "学号", "姓名" }.Concat(day.Select(s => Csv($"第 {s.Period} 节")))));
        sb.AppendLine(string.Join(",", new[] { "", "本节记录人" }
            .Concat(day.Select(s => Csv(s.CurrentRecorder.Display + ((s.Subject ?? "").Length > 0 ? "（" + s.Subject + "）" : ""))))));
        foreach (var st in roster.ActiveStudents)
            sb.AppendLine(string.Join(",", new[] { Csv(st.StudentNo), Csv(st.Name) }
                .Concat(day.Select(s => Csv(StatusText(s.Records.TryGetValue(st.StudentId, out var r) ? r.Status : "present"))))));
        return sb.ToString();
    }

    public static string ExportReviewsCsv(SeatRoster roster, ReviewsFile reviews, DateTime? since = null,
        ScheduleFile? schedule = null, IEnumerable<LessonOverride>? overrides = null, string? semesterStartMonday = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("学号,姓名,点评类型,标签,内容,记录人,课表任课老师,是否手改,时间");
        foreach (var e in reviews.Events.Where(e => !e.Revoked
                                                    && (!since.HasValue || e.CreatedAt.Date >= since.Value.Date))
                     .OrderBy(e => e.CreatedAt))
        {
            string timetable = "";
            if (e.SessionKey.Contains('|'))
            {
                var parts = e.SessionKey.Split('|');
                if (parts.Length == 2 && int.TryParse(parts[1], out int period) && DateTime.TryParse(parts[0], out var d))
                    timetable = ResolveRecorder(d, period, roster.ClassName, schedule, overrides, semesterStartMonday).TimetableTeacher;
            }
            sb.AppendLine(string.Join(",",
                Csv(roster.Find(e.StudentId)?.StudentNo ?? ""),
                Csv(DisplayName(roster, e.StudentId)),
                Csv(e.Kind == "praise" ? "表扬" : "提醒"),
                Csv(e.Tag), Csv(e.Text), Csv(e.Recorder.Display),
                Csv(timetable), Csv(e.Recorder.Source == "manual" ? "是" : "否"),
                Csv(e.CreatedAt.ToString("yyyy-MM-dd HH:mm"))));
        }
        return sb.ToString();
    }

    static string Csv(string? s)
    {
        string v = s ?? "";
        return v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r')
            ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

/// <summary>应用总网格 / 加座带配置的结果（界面据此弹确认）。</summary>
public sealed class LayoutConfigResult
{
    public bool MainChanged { get; set; }
    public int DroppedExtra { get; set; }
    public int RemovedOccupied { get; set; }
    public int ExtraMarked { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public int MainCols { get; set; }
    public int MainRows { get; set; }
    public int OldExtraLeft { get; set; }
}
}

