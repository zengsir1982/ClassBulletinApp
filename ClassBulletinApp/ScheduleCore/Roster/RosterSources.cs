using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;
using ScheduleCore.Grades;
using ScheduleCore.Seat;
using ScheduleCore.Services;

namespace ScheduleCore.Roster;

/// <summary>
/// 主花名册来源读取与导出：电子表格（.xlsx/.csv）、.cbroster、成绩中心 GradeBook.Roster、座位表 seat\roster.json；
/// 以及导出 Excel / .cbroster。全部只读外部文件，不写盘（导出由调用方给路径）。
/// </summary>
public static class RosterSources
{
    // =====================================================================
    // 成绩中心 / 座位表
    // =====================================================================

    public static List<RosterIncomingStudent> FromGradeBook(GradeBook? book, string? onlyClass = null)
    {
        var res = new List<RosterIncomingStudent>();
        if (book?.Roster == null) return res;
        string cls = ClassRosterService.NormClass(onlyClass);
        foreach (var r in book.Roster)
        {
            if (string.IsNullOrWhiteSpace(r.Name) || !r.Active) continue;
            string c = ClassRosterService.NormClass(r.ClassKey);
            if (cls.Length > 0 && !string.Equals(c, cls, StringComparison.Ordinal)) continue;
            res.Add(new RosterIncomingStudent
            {
                StudentId = r.StableId,
                Name = r.Name,
                StudentNo = r.ExamNo,
                ClassKey = c,
                EnrollYear = r.EnrollYear,
                Source = RosterConst.SourceGrades
            });
        }
        return res;
    }

    public static List<RosterIncomingStudent> FromSeatRoster(SeatRoster? roster)
    {
        var res = new List<RosterIncomingStudent>();
        if (roster == null) return res;
        string cls = ClassRosterService.NormClass(string.IsNullOrWhiteSpace(roster.ClassKey) ? roster.ClassName : roster.ClassKey);
        foreach (var s in roster.Students)
        {
            if (s.Removed || !s.IsActive) continue;
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            string sid = (s.StudentId ?? "").Trim();
            // 座位表的手工兜底 Id「nm:姓名」与主花名册同名规则一致，可直接沿用
            res.Add(new RosterIncomingStudent
            {
                StudentId = sid,
                Name = s.Name,
                StudentNo = s.StudentNo ?? "",
                ClassKey = cls,
                Source = RosterConst.SourceSeat
            });
        }
        return res;
    }

    public static List<RosterIncomingStudent> FromExchangeFile(string path, out string error)
    {
        error = "";
        var f = SeatStore.ReadRosterExchange(path);
        if (f == null) { error = "名单文件格式不符（需要 cbbroster/1）"; return new(); }
        string cls = ClassRosterService.NormClass(f.ClassName);
        var res = new List<RosterIncomingStudent>();
        foreach (var s in f.Students)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            res.Add(new RosterIncomingStudent
            {
                StudentId = s.StableId ?? "",
                Name = s.Name,
                StudentNo = s.StudentNo ?? "",
                ClassKey = cls,
                Source = RosterConst.SourceExcel
            });
        }
        return res;
    }

    // =====================================================================
    // 电子表格解析（.xlsx / .xlsm / .csv）
    // =====================================================================

    public class SheetParseResult
    {
        public List<RosterIncomingStudent> Rows { get; set; } = new();
        /// <summary>识别到的未知表头 → 建议的列名（由界面勾选后建成自定义字段）。</summary>
        public List<string> UnknownHeaders { get; set; } = new();
        /// <summary>表头 → 字段 Id（或 "new:列名"）；与列顺序一致。</summary>
        public List<string> ColumnFieldIds { get; set; } = new();
        public bool HasHeader { get; set; }
        public string Error { get; set; } = "";
    }

    static readonly string[] NameHeaders = { "姓名", "学生姓名", "名字", "学生" };
    static readonly string[] NoHeaders = { "学号", "考号", "编号", "学籍号", "座位号" };
    static readonly string[] ClassHeaders = { "班级", "班别", "班号", "所在班级", "行政班" };
    static readonly string[] EnrollHeaders = { "入学届", "届别", "入学年份", "入学年" };
    static readonly string[] GenderHeaders = { "性别" };
    static readonly string[] NoteHeaders = { "备注", "说明", "情况" };
    static readonly string[] IgnoreHeaders = { "序号", "排名", "名次", "来源", "状态", "在册状态", "组别", "小组", "组内编号", "分数", "成绩", "总分", "平均分", "等级" };

    static string MapHeader(string raw)
    {
        string h = (raw ?? "").Trim().Replace(" ", "").Replace("　", "");
        if (h.Length == 0) return "";
        foreach (var x in NameHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FName;
        foreach (var x in NoHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FStudentNo;
        foreach (var x in ClassHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FClass;
        foreach (var x in EnrollHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FEnrollYear;
        foreach (var x in GenderHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FGender;
        foreach (var x in NoteHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return RosterConst.FNote;
        foreach (var x in IgnoreHeaders) if (string.Equals(h, x, StringComparison.Ordinal)) return "ignore";
        if (h.Contains("姓名") && h.Length <= 6) return RosterConst.FName;
        if ((h.Contains("学号") || h.Contains("考号")) && h.Length <= 6) return RosterConst.FStudentNo;
        if (h.Contains("班级") && h.Length <= 6) return RosterConst.FClass;
        if (h.Contains("性别")) return RosterConst.FGender;
        if (h.Contains("备注")) return RosterConst.FNote;
        // 其它列当自定义字段候选（列名清洗后保留）
        return "new:" + h;
    }

    static List<string[]> ReadTable(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".csv")
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch { text = File.ReadAllText(path, Encoding.Default); }
            return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimStart('\uFEFF').Split(',').Select(c => c.Trim().Trim('"')).ToArray()).ToList();
        }
        using var wb = ExcelFile.OpenRead(path);
        var ws = wb.Worksheets.FirstOrDefault() ?? throw new Exception("Excel 无工作表");
        var used = ws.RangeUsed() ?? throw new Exception("Excel 为空");
        return used.Rows().Select(r => r.Cells().Select(c => c.GetString().Trim()).ToArray()).ToList();
    }

    /// <summary>解析电子表格：自动识别表头与姓名列；无表头时取首个 2–6 字中文列作为姓名列。</summary>
    public static SheetParseResult ParseSheet(string path, string? defaultClassKey)
    {
        var res = new SheetParseResult();
        List<string[]> table;
        try
        {
            if (!File.Exists(path)) { res.Error = "文件不存在"; return res; }
            table = ReadTable(path);
        }
        catch (Exception ex) { res.Error = "读取失败：" + ex.Message; return res; }
        if (table.Count == 0) { res.Error = "表格为空"; return res; }

        // 表头行：找包含「姓名 / 学生姓名 / 名字」或不含数字的有效行
        int headerRow = -1;
        for (int r = 0; r < Math.Min(table.Count, 5) && headerRow < 0; r++)
        {
            if (table[r].Any(c => MapHeader(c) == RosterConst.FName)) headerRow = r;
        }
        bool hasHeader = headerRow >= 0;
        res.HasHeader = hasHeader;
        int cols = table.Max(r => r.Length);
        var map = new string[cols];
        if (hasHeader)
        {
            for (int c = 0; c < cols; c++)
                map[c] = c < table[headerRow].Length ? MapHeader(table[headerRow][c]) : "";
            // 去重：同字段只认首列；未知列保留首次出现
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (int c = 0; c < cols; c++)
            {
                if (map[c].Length == 0) { map[c] = "ignore"; continue; }
                if (map[c].StartsWith("new:", StringComparison.Ordinal))
                {
                    string h = map[c][4..];
                    if (!used.Add("new:" + h)) map[c] = "ignore";
                    else res.UnknownHeaders.Add(h);
                    continue;
                }
                if (!used.Add(map[c])) map[c] = "ignore";
            }
        }
        else
        {
            // 无表头：首列是姓名（文本），第二列若像学号则作学号
            int nameCol = -1;
            for (int c = 0; c < cols && nameCol < 0; c++)
                if (table.Take(Math.Min(8, table.Count)).Any(r => c < r.Length && c < 20 && IsNameLike(r[c])))
                    nameCol = c;
            if (nameCol < 0) nameCol = 0;
            for (int c = 0; c < cols; c++) map[c] = c == nameCol ? RosterConst.FName
                : (c == nameCol + 1 ? RosterConst.FStudentNo : "ignore");
        }

        res.ColumnFieldIds = map.ToList();
        string defCls = ClassRosterService.NormClass(defaultClassKey);
        foreach (var row in table.Skip(hasHeader ? headerRow + 1 : 0))
        {
            string name = "", no = "", cls = "", enroll = "", gender = "", note = "";
            var extra = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int c = 0; c < cols; c++)
            {
                string v = c < row.Length ? (row[c] ?? "").Trim() : "";
                if (v.Length == 0) continue;
                string f = map[c];
                switch (f)
                {
                    case RosterConst.FName: name = v; break;
                    case RosterConst.FStudentNo: no = v; break;
                    case RosterConst.FClass: cls = ClassRosterService.NormClass(v); break;
                    case RosterConst.FEnrollYear: enroll = v; break;
                    case RosterConst.FGender: gender = v; break;
                    case RosterConst.FNote: note = v; break;
                    default:
                        if (f.StartsWith("new:", StringComparison.Ordinal)) extra[f] = v;
                        break;
                }
            }
            if (name.Length == 0) continue;
            if (name.Contains("姓名") || name == "合计" || name == "总计") continue;
            if (name.Length > 12) continue;
            if (cls.Length == 0) cls = defCls;
            res.Rows.Add(new RosterIncomingStudent
            {
                Name = name, StudentNo = no, ClassKey = cls, EnrollYear = enroll, Gender = gender, Note = note,
                Source = RosterConst.SourceExcel, Extra = extra
            });
        }
        if (res.Rows.Count == 0) res.Error = "未识别到学生姓名（请确认表格含「姓名」列）";
        return res;
    }

    static bool IsNameLike(string? s)
    {
        string v = (s ?? "").Trim();
        if (v.Length < 2 || v.Length > 6) return false;
        if (v.Any(char.IsDigit)) return false;
        return v.All(c => char.IsLetter(c) || c == '·' || c == '•');
    }

    /// <summary>把解析结果里的未知列登记为自定义字段，并把 Rows.Extra 的 "new:列名" 键改写成字段 Id。返回新建字段数。</summary>
    public static int MaterializeExtraFields(ClassRosterBook book, SheetParseResult sheet, ICollection<string>? selectedHeaders = null)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var h in sheet.UnknownHeaders)
        {
            if (selectedHeaders != null && !selectedHeaders.Contains(h)) continue;
            var def = ClassRosterService.AddField(book, h, out _)
                      ?? book.Fields.FirstOrDefault(f => !f.Deleted && string.Equals(f.Name, h, StringComparison.Ordinal));
            if (def != null) map["new:" + h] = def.Id;
        }
        if (map.Count == 0) return 0;
        for (int i = 0; i < sheet.ColumnFieldIds.Count; i++)
            if (map.TryGetValue(sheet.ColumnFieldIds[i], out var fid)) sheet.ColumnFieldIds[i] = fid;
        foreach (var row in sheet.Rows)
        {
            var keys = row.Extra.Keys.ToList();
            foreach (var k in keys)
            {
                if (!map.TryGetValue(k, out var fid)) continue;
                row.Extra[fid] = row.Extra[k];
                row.Extra.Remove(k);
            }
        }
        return map.Count;
    }

    // =====================================================================
    // 导出
    // =====================================================================

    public static RosterExchangeFile BuildExchangeFile(ClassRosterBook book, string? classKey = null)
    {
        string cls = ClassRosterService.NormClass(classKey);
        return new RosterExchangeFile
        {
            Schema = "cbbroster/1",
            ExportedAt = DateTime.Now,
            Source = "roster",
            ClassName = cls,
            Students = book.Students
                .Where(s => s.IsActive && (cls.Length == 0 || string.Equals(ClassRosterService.NormClass(s.ClassKey), cls, StringComparison.Ordinal)))
                .OrderBy(s => s.StudentNo, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new RosterExchangeStudent { StableId = s.StudentId, StudentNo = s.StudentNo, Name = s.Name })
                .ToList()
        };
    }

    public static bool ExportExcel(ClassRosterBook book, string? classKey, string path, out string error, bool onlyActive = true)
    {
        error = "";
        try
        {
            var fields = ClassRosterService.AllVisibleFields(book);
            var rows = ClassRosterService.Query(book, classKey, onlyActive ? RosterConst.StatusActive : "", "");
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("花名册");
            for (int c = 0; c < fields.Count; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = fields[c].Name;
                cell.Style.Font.Bold = true;
            }
            for (int r = 0; r < rows.Count; r++)
            {
                var s = rows[r];
                for (int c = 0; c < fields.Count; c++)
                {
                    string v = CellText(book, s, fields[c].Id, labelStatus: true);
                    ws.Cell(r + 2, c + 1).SetValue(v);
                }
            }
            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents();
            foreach (var col in ws.ColumnsUsed())
            {
                double w = col.Width;
                if (w > 36) col.Width = 36;
            }
            wb.SaveAs(path);
            return true;
        }
        catch (Exception ex) { error = "导出失败：" + ex.Message; return false; }
    }

    /// <summary>读取单元格显示文本（状态 / 来源翻译成中文）。</summary>
    public static string CellText(ClassRosterBook book, ClassRosterStudent s, string fieldId, bool labelStatus)
    {
        switch (fieldId)
        {
            case RosterConst.FName: return s.Name ?? "";
            case RosterConst.FStudentNo: return s.StudentNo ?? "";
            case RosterConst.FClass: return s.ClassKey ?? "";
            case RosterConst.FEnrollYear: return s.EnrollYear ?? "";
            case RosterConst.FGender: return s.Gender ?? "";
            case RosterConst.FStatus: return labelStatus ? RosterConst.StatusLabel(s.Status) : s.Status;
            case RosterConst.FSource: return labelStatus ? RosterConst.SourceLabel(s.Source) : s.Source;
            case RosterConst.FNote: return s.Note ?? "";
            default:
                return s.Extra != null && s.Extra.TryGetValue(fieldId, out var v) ? v ?? "" : "";
        }
    }
}
