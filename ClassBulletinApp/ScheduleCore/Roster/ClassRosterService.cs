using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ScheduleCore.Grades;

namespace ScheduleCore.Roster;

/// <summary>
/// 主花名册纯逻辑：字段管理、增删改、批量操作、来源同步差异（不读写盘、不依赖 WPF）。
/// <para>★ 身份对齐原则：StableId → 学号+姓名 → 姓名+班级；仅姓名命中时若跨班 / 多名候选一律标冲突，
/// 绝不静默合并；删除默认软删（转出），不触碰成绩 / 考勤历史。</para>
/// </summary>
public static class ClassRosterService
{
    public static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string NormalizeName(string? s)
        => new string((s ?? "").Where(c => !char.IsWhiteSpace(c) && c != '·' && c != '•' && c != '　').ToArray());

    public static string NormClass(string? classKey)
    {
        string v = (classKey ?? "").Trim();
        if (v.Length == 0) return "";
        string n = GradeConst.NormClass(v);
        return n.Length > 0 ? n : v.Replace(" ", "").Replace("　", "");
    }

    static bool SameClass(string? a, string? b)
    {
        string x = NormClass(a), y = NormClass(b);
        if (x.Length == 0 || y.Length == 0) return false;
        return string.Equals(x, y, StringComparison.Ordinal) || GradeConst.SameClass(x, y);
    }

    // =====================================================================
    // 基础：新建 / 归一 / 字段
    // =====================================================================

    public static ClassRosterBook NewBook()
    {
        var b = new ClassRosterBook { Schema = RosterConst.Schema, UpdatedAt = Now() };
        EnsureBuiltInFields(b);
        return b;
    }

    public static void EnsureBuiltInFields(ClassRosterBook book)
    {
        book.Fields ??= new();
        int order = 0;
        foreach (var (id, name, type, width) in RosterConst.BuiltIns)
        {
            var f = book.Fields.FirstOrDefault(x => x.Id == id);
            if (f == null)
            {
                f = new RosterFieldDef { Id = id, Name = name, Type = type, BuiltIn = true, Visible = true, Width = width };
                book.Fields.Add(f);
            }
            f.Name = name;          // 内置列名固定
            f.Type = type;
            f.BuiltIn = true;
            f.Deleted = false;      // 内置列不可软删，只能隐藏（Visible=false）
            if (f.Width <= 0) f.Width = width;
            if (f.Order <= 0) f.Order = order;
            order = Math.Max(order, f.Order) + 1;   // 逐个递增：姓名=0、学号/考号=1…，自定义列从最大值之后排
        }
    }

    public static void Normalize(ClassRosterBook book)
    {
        book.Schema = RosterConst.Schema;
        EnsureBuiltInFields(book);
        book.Students ??= new();
        book.SyncLogs ??= new();
        book.Fields ??= new();
        // 去掉无效字段：空 Id / 重复 Id
        var seenF = new HashSet<string>(StringComparer.Ordinal);
        for (int i = book.Fields.Count - 1; i >= 0; i--)
        {
            var f = book.Fields[i];
            if (string.IsNullOrWhiteSpace(f.Id) || !seenF.Add(f.Id)) book.Fields.RemoveAt(i);
            else f.Id = f.Id.Trim();
        }
        // 去掉空学生、补 StableId、去重
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = book.Students.Count - 1; i >= 0; i--)
        {
            var s = book.Students[i];
            s.Name = (s.Name ?? "").Trim();
            s.StudentNo = (s.StudentNo ?? "").Trim();
            s.ClassKey = NormClass(s.ClassKey);
            s.EnrollYear = (s.EnrollYear ?? "").Trim();
            s.Gender = (s.Gender ?? "").Trim();
            s.Note = (s.Note ?? "").Trim();
            s.Status = string.IsNullOrWhiteSpace(s.Status) ? RosterConst.StatusActive : s.Status.Trim().ToLowerInvariant();
            s.Source = string.IsNullOrWhiteSpace(s.Source) ? RosterConst.SourceManual : s.Source.Trim().ToLowerInvariant();
            s.IdentityLevel = string.IsNullOrWhiteSpace(s.IdentityLevel) ? InferLevel(s.StudentId, s.StudentNo) : s.IdentityLevel;
            s.Extra ??= new(StringComparer.Ordinal);
            s.History ??= new();
            if (s.Name.Length == 0 && s.StudentNo.Length == 0) { book.Students.RemoveAt(i); continue; }
            if (string.IsNullOrWhiteSpace(s.StudentId)) s.StudentId = MakeStudentId(book, s.Name, s.StudentNo, s.EnrollYear, out _);
            if (!seen.Add(s.StudentId))
            {
                // 重复 Id：尽量保留一条（信息更全的一条优先）
                int keep = book.Students.FindIndex(x => x.StudentId == s.StudentId);
                if (keep >= 0 && keep != i && Score(book.Students[keep]) >= Score(s)) { book.Students.RemoveAt(i); continue; }
                string newId = UniqueId(book, s.StudentId);
                s.StudentId = newId;
                seen.Add(newId);
            }
        }
    }

    static int Score(ClassRosterStudent s)
        => (string.IsNullOrEmpty(s.StudentNo) ? 0 : 2) + (s.Status == RosterConst.StatusActive ? 1 : 0) + s.Extra.Count;

    static string InferLevel(string id, string no)
    {
        string sid = (id ?? "").Trim();
        if (sid.Length > 0 && sid.StartsWith("nm:", StringComparison.Ordinal)) return RosterConst.LevelName;
        if (sid.StartsWith("?", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(no)) return RosterConst.LevelName;
        return string.IsNullOrWhiteSpace(no) ? RosterConst.LevelName : RosterConst.LevelStable;
    }

    static string UniqueId(ClassRosterBook book, string baseId)
    {
        string id = baseId;
        int n = 2;
        while (book.Students.Any(x => string.Equals(x.StudentId, id, StringComparison.Ordinal)))
            id = baseId + "#" + n++;
        return id;
    }

    /// <summary>
    /// 生成稳定身份：有学号 → 沿用成绩花名册 StableId（入学届|姓名|考号），与成绩/座位表天然对齐；
    /// 只有姓名 → nm:姓名（弱身份，重复时加 #n）。
    /// </summary>
    public static string MakeStudentId(ClassRosterBook book, string name, string studentNo, string enrollYear, out bool weak)
    {
        string nm = (name ?? "").Trim();
        string no = (studentNo ?? "").Trim();
        string sid;
        if (no.Length > 0)
        {
            weak = false;
            sid = GradeConst.StableId(nm, no, enrollYear);
            if (sid.Length == 0) sid = "no:" + no;
        }
        else
        {
            weak = true;
            sid = "nm:" + NormalizeName(nm);
        }
        return book.Students.Any(x => string.Equals(x.StudentId, sid, StringComparison.Ordinal))
            ? UniqueId(book, sid) : sid;
    }

    public static List<string> Classes(ClassRosterBook book, bool onlyActive = false)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in book.Students)
        {
            if (onlyActive && !s.IsActive) continue;
            string c = NormClass(s.ClassKey);
            if (c.Length > 0) set.Add(c);
        }
        return set.OrderBy(c => c, GradeConst.ClassComparer).ThenBy(c => c, StringComparer.Ordinal).ToList();
    }

    public static List<RosterFieldDef> CustomFields(ClassRosterBook book, bool visibleOnly = true)
        => (book.Fields ?? new()).Where(f => !f.BuiltIn && !f.Deleted && (!visibleOnly || f.Visible))
            .OrderBy(f => f.Order).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();

    public static List<RosterFieldDef> AllVisibleFields(ClassRosterBook book)
        => (book.Fields ?? new()).Where(f => f.Visible && !f.Deleted).OrderBy(f => f.Order).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();

    public static string FieldLabel(ClassRosterBook book, string fieldId)
    {
        var f = book.Fields.FirstOrDefault(x => x.Id == fieldId);
        return f != null ? f.Name : fieldId;
    }

    // =====================================================================
    // 查询
    // =====================================================================

    /// <summary>按班级 / 状态 / 关键字过滤。statusFilter: ""=全部 | active | pending | left。</summary>
    public static List<ClassRosterStudent> Query(ClassRosterBook book, string? classKey, string? statusFilter, string? keyword)
    {
        string cls = NormClass(classKey);
        string st = (statusFilter ?? "").Trim().ToLowerInvariant();
        string q = (keyword ?? "").Trim();
        var list = book.Students.Where(s =>
        {
            if (cls.Length > 0 && !SameClass(s.ClassKey, cls)) return false;
            if (st.Length > 0 && !string.Equals(s.Status, st, StringComparison.OrdinalIgnoreCase)) return false;
            if (q.Length > 0 && !Matches(s, q, book)) return false;
            return true;
        }).ToList();
        return list.OrderBy(s => s.ClassKey, GradeConst.ClassComparer)
            .ThenBy(s => s, Comparer<ClassRosterStudent>.Create(CompareSeatNoOrName)).ToList();
    }

    static int CompareSeatNoOrName(ClassRosterStudent a, ClassRosterStudent b)
    {
        bool an = long.TryParse(a.StudentNo, out long na), bn = long.TryParse(b.StudentNo, out long nb);
        if (an && bn && na != nb) return na.CompareTo(nb);
        if (an != bn) return an ? -1 : 1;
        int c = string.CompareOrdinal(a.StudentNo, b.StudentNo);
        return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
    }

    static bool Matches(ClassRosterStudent s, string q, ClassRosterBook book)
    {
        if ((s.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((s.StudentNo ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((s.ClassKey ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((s.EnrollYear ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((s.Note ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        foreach (var kv in s.Extra)
        {
            if ((kv.Value ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if ((FieldLabel(book, kv.Key) ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    public static ClassRosterStudent? FindById(ClassRosterBook book, string? studentId)
    {
        string id = (studentId ?? "").Trim();
        return id.Length == 0 ? null : book.Students.FirstOrDefault(s => string.Equals(s.StudentId, id, StringComparison.Ordinal));
    }

    // =====================================================================
    // 单条增改 / 批量操作
    // =====================================================================

    public static ClassRosterStudent? AddStudent(ClassRosterBook book, string name, out string error,
        string? studentNo = null, string? classKey = null, string? gender = null, string? enrollYear = null,
        string source = RosterConst.SourceManual, string? note = null)
    {
        error = "";
        string nm = (name ?? "").Trim();
        if (nm.Length == 0) { error = "姓名不能为空"; return null; }
        string cls = NormClass(classKey);
        if (book.Students.Any(s => SameClass(s.ClassKey, cls) && NormalizeName(s.Name) == NormalizeName(nm)))
        {
            error = $"「{cls}」已有同名学生「{nm}」";   // 同名同班禁止静默重复新增
            return null;
        }
        string no = (studentNo ?? "").Trim();
        string enroll = (enrollYear ?? "").Trim();
        string now = Now();
        var st = new ClassRosterStudent
        {
            StudentId = MakeStudentId(book, nm, no, enroll, out bool weak),
            Name = nm, StudentNo = no, ClassKey = cls, EnrollYear = enroll,
            Gender = (gender ?? "").Trim(), Note = (note ?? "").Trim(),
            Status = RosterConst.StatusActive,
            IdentityLevel = no.Length == 0 ? RosterConst.LevelName : weak ? RosterConst.LevelNo : RosterConst.LevelStable,
            Source = source, CreatedAt = now, UpdatedAt = now
        };
        if (cls.Length > 0) st.History.Add(new RosterClassChange { ClassKey = cls, At = now, Note = "建档" });
        book.Students.Add(st);
        book.UpdatedAt = now;
        return st;
    }

    /// <summary>就地改单元格：内置字段或自定义字段。返回是否有变化。</summary>
    public static bool SetFieldValue(ClassRosterBook book, ClassRosterStudent s, string fieldId, string? value)
    {
        string v = (value ?? "").Trim();
        string old;
        switch (fieldId)
        {
            case RosterConst.FName:
                if (v.Length == 0) return false;   // 姓名不可清空
                old = s.Name; if (old == v) return false;
                // 同班同名冲突检查
                if (book.Students.Any(x => !ReferenceEquals(x, s) && x.StudentId != s.StudentId
                        && SameClass(x.ClassKey, s.ClassKey) && NormalizeName(x.Name) == NormalizeName(v)))
                    return false;
                s.Name = v; break;
            case RosterConst.FStudentNo:
                old = s.StudentNo; if (old == v) return false; s.StudentNo = v; break;
            case RosterConst.FClass:
                old = s.ClassKey;
                v = NormClass(v);
                if (SameClass(old, v) || old == v) return false;
                s.ClassKey = v;
                if (v.Length > 0) s.History.Add(new RosterClassChange { ClassKey = v, At = Now(), Note = "修改班级" });
                break;
            case RosterConst.FEnrollYear:
                old = s.EnrollYear; if (old == v) return false; s.EnrollYear = v; break;
            case RosterConst.FGender:
                old = s.Gender; if (old == v) return false; s.Gender = v; break;
            case RosterConst.FStatus:
                v = v.ToLowerInvariant();
                if (v is not (RosterConst.StatusActive or RosterConst.StatusLeft or RosterConst.StatusPending)) return false;
                old = s.Status; if (old == v) return false; s.Status = v; break;
            case RosterConst.FSource:
                v = v.ToLowerInvariant();
                if (v is not (RosterConst.SourceManual or RosterConst.SourceExcel or RosterConst.SourceGrades or RosterConst.SourceSeat or RosterConst.SourceOcr)) return false;
                old = s.Source; if (old == v) return false; s.Source = v; break;
            case RosterConst.FNote:
                old = s.Note; if (old == v) return false; s.Note = v; break;
            default:
                s.Extra ??= new(StringComparer.Ordinal);
                old = s.Extra.TryGetValue(fieldId, out var ov) ? ov : "";
                if (old == v) return false;
                if (v.Length == 0) s.Extra.Remove(fieldId); else s.Extra[fieldId] = v;
                break;
        }
        // 学号/入学届变化后刷新身份等级（不改变已生成的 StudentId，保持引用稳定）
        if (fieldId is RosterConst.FStudentNo or RosterConst.FEnrollYear)
            s.IdentityLevel = string.IsNullOrWhiteSpace(s.StudentNo) ? RosterConst.LevelName
                : (s.StudentId.StartsWith("nm:", StringComparison.Ordinal) ? RosterConst.LevelNo : s.IdentityLevel);
        s.UpdatedAt = Now();
        book.UpdatedAt = s.UpdatedAt;
        return true;
    }

    public static int BatchSetClass(ClassRosterBook book, IEnumerable<string> ids, string classKey)
    {
        string cls = NormClass(classKey);
        if (cls.Length == 0) return 0;
        int n = 0;
        foreach (var s in Resolve(book, ids))
            if (SetFieldValue(book, s, RosterConst.FClass, cls)) n++;
        return n;
    }

    public static int BatchSetStatus(ClassRosterBook book, IEnumerable<string> ids, string status)
    {
        string st = (status ?? "").Trim().ToLowerInvariant();
        if (st is not (RosterConst.StatusActive or RosterConst.StatusLeft or RosterConst.StatusPending)) return 0;
        int n = 0;
        foreach (var s in Resolve(book, ids))
            if (s.Status != st) { s.Status = st; s.UpdatedAt = Now(); n++; }
        if (n > 0) book.UpdatedAt = Now();
        return n;
    }

    public static int BatchSetExtra(ClassRosterBook book, IEnumerable<string> ids, string fieldId, string? value)
    {
        if (string.IsNullOrWhiteSpace(fieldId)) return 0;
        int n = 0;
        foreach (var s in Resolve(book, ids))
            if (SetFieldValue(book, s, fieldId, value)) n++;
        return n;
    }

    public static int BatchRemoveSoft(ClassRosterBook book, IEnumerable<string> ids)
        => BatchSetStatus(book, ids, RosterConst.StatusLeft);

    /// <summary>彻底移除：只删主花名册条目；成绩 / 考勤 / 点评历史不动。</summary>
    public static int BatchRemoveHard(ClassRosterBook book, IEnumerable<string> ids)
    {
        var set = ids.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
        if (set.Count == 0) return 0;
        int n = book.Students.RemoveAll(s => set.Contains(s.StudentId));
        if (n > 0) book.UpdatedAt = Now();
        return n;
    }

    static IEnumerable<ClassRosterStudent> Resolve(ClassRosterBook book, IEnumerable<string> ids)
    {
        var set = (ids ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
        return book.Students.Where(s => set.Contains(s.StudentId)).ToList();
    }

    public static List<string> SelectedIds(IEnumerable<ClassRosterStudent> selected)
        => selected.Where(s => s != null).Select(s => s.StudentId).Distinct(StringComparer.Ordinal).ToList();

    // =====================================================================
    // 批量粘贴新增（从 Excel 复制多行多列）
    // =====================================================================

    /// <summary>把剪贴板文本切成二维单元格（Tab 分列、换行分行，忽略全空行）。</summary>
    public static List<string[]> SplitPasteRows(string? text)
    {
        var rows = new List<string[]>();
        if (string.IsNullOrEmpty(text)) return rows;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            var cells = line.Split('\t').Select(c => c.Trim().Trim('"')).ToArray();
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            rows.Add(cells);
        }
        return rows;
    }

    /// <summary>
    /// 按列顺序把粘贴行追加进花名册：按姓名+班级去重（同班同名跳过并计数），
    /// 列字段可为内置字段 Id 或自定义字段 Id（若为 "new:字段名" 则自动建字段）。
    /// </summary>
    /// <summary>
    /// 批量粘贴导入：新增学生，并对已存在的同班同名学生<b>只补空字段</b>（学号 / 入学届 / 性别 / 备注 / 自定义列），
    /// 不覆盖已有手工值；返回 (新增, 补全已有, 跳过, 新建字段)。
    /// </summary>
    public static (int Added, int Updated, int Skipped, int FieldsCreated) ImportPasteRows(ClassRosterBook book,
        IReadOnlyList<string[]> rows, IReadOnlyList<string> columnFieldIds, string? defaultClassKey, string source = RosterConst.SourceManual)
    {
        int added = 0, updated = 0, skipped = 0, fieldsCreated = 0;
        string cls = NormClass(defaultClassKey);
        // 列映射先固化：同一批粘贴里多个 "new:列名" 只建一次字段，后续行复用同一字段 Id
        var fids = new List<string>(columnFieldIds ?? Array.Empty<string>());
        for (int i = 0; i < fids.Count; i++)
        {
            string fid = fids[i] ?? "";
            if (fid.StartsWith("new:", StringComparison.Ordinal))
            {
                string fn = fid[4..].Trim();
                var existing = book.Fields.FirstOrDefault(f => !f.Deleted && string.Equals(f.Name, fn, StringComparison.Ordinal));
                if (existing != null) fids[i] = existing.Id;
                else
                {
                    var def = fn.Length > 0 ? AddField(book, fn, out _) : null;
                    if (def != null) { fieldsCreated++; fids[i] = def.Id; }
                    else fids[i] = "ignore";
                }
            }
        }
        foreach (var cells in rows ?? Array.Empty<string[]>())
        {
            string name = "", no = "", enroll = "", gender = "", note = "", c = cls;
            var extras = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < cells.Length && i < fids.Count; i++)
            {
                string fid = fids[i];
                string v = (cells[i] ?? "").Trim();
                if (v.Length == 0 || fid == "ignore") continue;
                switch (fid)
                {
                    case RosterConst.FName: name = v; break;
                    case RosterConst.FStudentNo: no = v; break;
                    case RosterConst.FClass: c = NormClass(v); break;
                    case RosterConst.FEnrollYear: enroll = v; break;
                    case RosterConst.FGender: gender = v; break;
                    case RosterConst.FNote: note = v; break;
                    case RosterConst.FStatus: break;
                    case RosterConst.FSource: break;
                    default: extras[fid] = v; break;
                }
            }
            if (name.Length == 0) { skipped++; continue; }
            var matches = book.Students.Where(s => SameClass(s.ClassKey, c) && NormalizeName(s.Name) == NormalizeName(name)).ToList();
            if (matches.Count > 0)
            {
                if (matches.Count != 1) { skipped++; continue; }
                var exist = matches[0];
                int filled = 0;
                if (exist.StudentNo.Length == 0 && no.Length > 0) { exist.StudentNo = no; filled++; }
                if (exist.EnrollYear.Length == 0 && enroll.Length > 0) { exist.EnrollYear = enroll; filled++; }
                if (exist.Gender.Length == 0 && gender.Length > 0) { exist.Gender = gender; filled++; }
                if (exist.Note.Length == 0 && note.Length > 0) { exist.Note = note; filled++; }
                foreach (var kv in extras)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value)
                        && (!exist.Extra.TryGetValue(kv.Key, out var old) || string.IsNullOrWhiteSpace(old)))
                    { exist.Extra[kv.Key] = kv.Value; filled++; }
                }
                if (filled > 0)
                {
                    if (exist.StudentNo.Length > 0 && exist.IdentityLevel == RosterConst.LevelName)
                        exist.IdentityLevel = exist.StudentId.StartsWith("nm:", StringComparison.Ordinal)
                            ? RosterConst.LevelNo : RosterConst.LevelStable;
                    exist.UpdatedAt = Now();
                    updated++;
                }
                else skipped++;
                continue;
            }
            var st = AddStudent(book, name, out string err, no, c, gender, enroll, source, note);
            if (st == null) { skipped++; continue; }
            foreach (var kv in extras) st.Extra[kv.Key] = kv.Value;
            added++;
        }
        if (added > 0 || updated > 0 || fieldsCreated > 0) book.UpdatedAt = Now();
        return (added, updated, skipped, fieldsCreated);
    }

    // =====================================================================
    // 字段管理
    // =====================================================================

    public static RosterFieldDef? AddField(ClassRosterBook book, string name, out string error, string type = "text", double width = 112)
    {
        error = "";
        string nm = (name ?? "").Trim();
        if (nm.Length == 0) { error = "字段名不能为空"; return null; }
        if (book.Fields.Any(f => !f.Deleted && string.Equals(f.Name, nm, StringComparison.Ordinal)))
        { error = "已有同名字段"; return null; }
        // 同名软删字段：直接恢复（历史值保留在 Extra，不新建重复列）
        var del = book.Fields.FirstOrDefault(f => f.Deleted && string.Equals(f.Name, nm, StringComparison.Ordinal));
        if (del != null) { del.Deleted = false; del.Visible = true; error = ""; return del; }
        if (CustomFields(book, false).Count >= RosterConst.MaxCustomFields)
        {
            error = $"自定义字段最多 {RosterConst.MaxCustomFields} 个（防止宽表溢出）";
            return null;
        }
        int maxOrder = book.Fields.Count == 0 ? 0 : book.Fields.Max(f => f.Order);
        string id = "f" + (CustomFields(book, false).Select(f => f.Id).Where(x => x.StartsWith("f", StringComparison.Ordinal))
            .Select(x => int.TryParse(x[1..], out int n) ? n : 0).DefaultIfEmpty(0).Max() + 1);
        var def = new RosterFieldDef { Id = id, Name = nm, Type = string.IsNullOrWhiteSpace(type) ? "text" : type, Width = width, Visible = true, Order = maxOrder + 1 };
        book.Fields.Add(def);
        book.UpdatedAt = Now();
        return def;
    }

    public static bool RenameField(ClassRosterBook book, string fieldId, string newName, out string error)
    {
        error = "";
        var f = book.Fields.FirstOrDefault(x => x.Id == fieldId);
        if (f == null) { error = "字段不存在"; return false; }
        if (f.BuiltIn) { error = "内置字段不能改名"; return false; }
        string nm = (newName ?? "").Trim();
        if (nm.Length == 0) { error = "字段名不能为空"; return false; }
        if (book.Fields.Any(x => !ReferenceEquals(x, f) && !x.Deleted && string.Equals(x.Name, nm, StringComparison.Ordinal)))
        { error = "已有同名字段"; return false; }
        f.Name = nm;
        book.UpdatedAt = Now();
        return true;
    }

    public static bool SoftDeleteField(ClassRosterBook book, string fieldId, out string error)
    {
        error = "";
        var f = book.Fields.FirstOrDefault(x => x.Id == fieldId);
        if (f == null) { error = "字段不存在"; return false; }
        if (f.BuiltIn) { error = "内置字段不能删除，只能隐藏列"; return false; }
        f.Deleted = true;
        f.Visible = false;
        book.UpdatedAt = Now();
        return true;
    }

    public static bool RestoreField(ClassRosterBook book, string fieldId)
    {
        var f = book.Fields.FirstOrDefault(x => x.Id == fieldId);
        if (f == null || !f.Deleted) return false;
        f.Deleted = false;
        f.Visible = true;
        book.UpdatedAt = Now();
        return true;
    }

    public static bool SetFieldVisible(ClassRosterBook book, string fieldId, bool visible)
    {
        var f = book.Fields.FirstOrDefault(x => x.Id == fieldId);
        if (f == null || f.Deleted) return false;
        if (f.BuiltIn && f.Id == RosterConst.FName && !visible) return false; // 姓名列恒显
        if (f.Visible == visible) return false;
        f.Visible = visible;
        book.UpdatedAt = Now();
        return true;
    }

    public static bool MoveField(ClassRosterBook book, string fieldId, int delta)
    {
        var ordered = AllVisibleFields(book);
        int i = ordered.FindIndex(f => f.Id == fieldId);
        int j = i + delta;
        if (i < 0 || j < 0 || j >= ordered.Count) return false;
        var a = ordered[i]; var b = ordered[j];
        // 第 1 个内置列（姓名）固定最前
        if (a.BuiltIn && a.Id == RosterConst.FName) return false;
        if (b.BuiltIn && b.Id == RosterConst.FName) return false;
        (a.Order, b.Order) = (b.Order, a.Order);
        // 防同序：按顺序重排
        int k = 0;
        foreach (var f in AllVisibleFields(book)) if (f.Order <= 0) f.Order = k;
        book.UpdatedAt = Now();
        return true;
    }

    // =====================================================================
    // 来源同步（差异计算 + 应用）
    // =====================================================================

    static (ClassRosterStudent? Hit, string Conflict, List<string> Candidates) ResolveForSync(
        ClassRosterBook book, RosterIncomingStudent inc, bool scopeByClass)
    {
        string nm = (inc.Name ?? "").Trim();
        string key = NormalizeName(nm);
        string no = (inc.StudentNo ?? "").Trim();
        string cls = NormClass(inc.ClassKey);
        string sid = (inc.StudentId ?? "").Trim();

        // 1) 显式 StudentId / StableId 精确
        if (sid.Length > 0)
        {
            var hit = FindById(book, sid);
            if (hit != null) return (hit, "", new());
            if (no.Length > 0)
            {
                string calc = GradeConst.StableId(nm, no, inc.EnrollYear);
                hit = FindById(book, calc);
                if (hit != null) return (hit, "", new());
            }
        }
        // 2) 学号 + 姓名 精确（无 StableId 的老数据）
        if (no.Length > 0 && key.Length > 0)
        {
            var byNo = book.Students.Where(s => s.StudentNo == no && NormalizeName(s.Name) == key).ToList();
            if (byNo.Count == 1) return (byNo[0], "", new());
            if (byNo.Count > 1) return (null, $"学号 {no} + 姓名「{nm}」在花名册里有多条", byNo.Select(s => s.StudentId).ToList());
        }
        // 3) 姓名 + 班级 精确
        if (key.Length > 0 && cls.Length > 0)
        {
            var byCls = book.Students.Where(s => NormalizeName(s.Name) == key && SameClass(s.ClassKey, cls)).ToList();
            if (byCls.Count == 1) return (byCls[0], "", new());
            if (byCls.Count > 1) return (null, $"「{cls}」同名「{nm}」有多条，需人工指定", byCls.Select(s => s.StudentId).ToList());
        }
        // 4) 仅姓名：唯一才认；跨班 / 多条一律冲突（不静默合并）
        if (key.Length > 0)
        {
            var byName = book.Students.Where(s => NormalizeName(s.Name) == key).ToList();
            if (byName.Count == 1)
            {
                var only = byName[0];
                bool bookHasCls = NormClass(only.ClassKey).Length > 0;
                if (!scopeByClass && cls.Length == 0 && !bookHasCls) return (only, "", new());
                if (cls.Length > 0 && bookHasCls && !SameClass(only.ClassKey, cls))
                    return (null, $"姓名「{nm}」命中的花名册学生在「{only.ClassKey}」，与来源班级「{cls}」不一致", new() { only.StudentId });
                return (only, "", new());
            }
            if (byName.Count > 1)
                return (null, $"姓名「{nm}」在花名册中有 {byName.Count} 条同名记录", byName.Select(s => s.StudentId).ToList());
        }
        return (null, "", new());
    }

    /// <summary>
    /// 计算来源同步差异（不落盘）。scopeClass 非空时「疑似转出」只在该班范围内比对。
    /// </summary>
    public static RosterSyncDiff BuildDiff(ClassRosterBook book, IEnumerable<RosterIncomingStudent> incoming,
        string source, string? scopeClass = null, string? scopeStudentId = null,
        IEnumerable<string>? leftScopeClasses = null)
    {
        EnsureBuiltInFields(book);
        var diff = new RosterSyncDiff();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        string scope = NormClass(scopeClass);
        bool scopeByClass = scopeStudentId != null || scope.Length > 0;
        var leftClasses = leftScopeClasses == null
            ? null
            : leftScopeClasses.Select(NormClass).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);

        foreach (var raw in incoming ?? Enumerable.Empty<RosterIncomingStudent>())
        {
            var inc = raw;
            string nm = (inc.Name ?? "").Trim();
            if (NormalizeName(nm).Length == 0) continue;
            inc.Name = nm;
            inc.StudentNo = (inc.StudentNo ?? "").Trim();
            inc.ClassKey = NormClass(inc.ClassKey);
            inc.Source = string.IsNullOrWhiteSpace(inc.Source) ? source : inc.Source;
            inc.Extra ??= new(StringComparer.Ordinal);

            var (hit, conflict, cands) = ResolveForSync(book, inc, scopeByClass);
            if (conflict.Length > 0)
            {
                diff.Conflict++;
                diff.Items.Add(new RosterSyncItem
                {
                    Kind = "conflict", Name = nm, ClassKey = inc.ClassKey, StudentNo = inc.StudentNo,
                    Source = inc.Source, Detail = conflict, Candidates = cands
                });
                continue;
            }
            if (hit == null)
            {
                diff.Added++;
                diff.Incoming.Add(inc);
                diff.Items.Add(new RosterSyncItem
                {
                    Kind = "new", Name = nm, ClassKey = inc.ClassKey, StudentNo = inc.StudentNo,
                    Source = inc.Source, Detail = "花名册中无此人，将新建"
                });
                continue;
            }
            seenIds.Add(hit.StudentId);
            if (hit.Status == RosterConst.StatusLeft)
            {
                diff.Updated++;
                diff.Incoming.Add(inc);
                diff.Items.Add(new RosterSyncItem { Kind = "restore", StudentId = hit.StudentId, Name = nm, ClassKey = hit.ClassKey, Detail = "原为已转出，将恢复在册" });
                continue;
            }
            var changes = new List<string>();
            if (!string.Equals(hit.Name, nm, StringComparison.Ordinal)) changes.Add($"改名「{hit.Name}」→「{nm}」");
            if (!string.Equals(hit.StudentNo, inc.StudentNo, StringComparison.Ordinal) && inc.StudentNo.Length > 0)
                changes.Add(hit.StudentNo.Length == 0 ? $"补学号 {inc.StudentNo}" : $"学号 {hit.StudentNo} → {inc.StudentNo}");
            if (inc.ClassKey.Length > 0 && !SameClass(hit.ClassKey, inc.ClassKey)) changes.Add($"班级「{hit.ClassKey}」→「{inc.ClassKey}」");
            if (inc.EnrollYear.Length > 0 && hit.EnrollYear.Length == 0) changes.Add($"补入学届 {inc.EnrollYear}");
            if (inc.Gender.Length > 0 && hit.Gender.Length == 0) changes.Add("补性别");
            if (inc.Note.Length > 0 && hit.Note.Length == 0) changes.Add("补备注");
            foreach (var kv in inc.Extra)
                if (!string.IsNullOrWhiteSpace(kv.Value) && (!hit.Extra.TryGetValue(kv.Key, out var old) || string.IsNullOrWhiteSpace(old)))
                    changes.Add($"补字段「{FieldLabel(book, kv.Key)}」");

            if (changes.Count == 0)
            {
                diff.Unchanged++;
                continue;
            }
            bool renameOnly = changes.Count == 1 && changes[0].StartsWith("改名", StringComparison.Ordinal);
            if (renameOnly) diff.Renamed++; else diff.Updated++;
            diff.Incoming.Add(inc);
            diff.Items.Add(new RosterSyncItem
            {
                Kind = renameOnly ? "rename" : "update", StudentId = hit.StudentId, Name = nm,
                ClassKey = inc.ClassKey, StudentNo = inc.StudentNo, Source = inc.Source,
                Detail = string.Join("；", changes)
            });
        }

        // 疑似转出：本作用域内在册、但本次来源没出现的（只提示，不自动改状态）
        foreach (var s in book.Students)
        {
            if (!s.IsActive) continue;
            if (seenIds.Contains(s.StudentId)) continue;
            if (leftClasses != null)
            {
                if (leftClasses.Count == 0) continue;
                if (!leftClasses.Any(c => SameClass(s.ClassKey, c))) continue;
            }
            else if (scope.Length > 0 && !SameClass(s.ClassKey, scope)) continue;
            if (scopeStudentId != null && !string.Equals(s.StudentId, scopeStudentId, StringComparison.Ordinal)) continue;
            if (NormalizeName(s.Name).Length == 0) continue;
            diff.LeftPending++;
            diff.Items.Add(new RosterSyncItem
            {
                Kind = "left", StudentId = s.StudentId, Name = s.Name, ClassKey = s.ClassKey,
                StudentNo = s.StudentNo, Detail = "本次来源未出现（保留档案，仅提示）"
            });
        }
        return diff;
    }

    /// <summary>
    /// 应用差异：新建 / 改名 / 补空字段 / 恢复在册；冲突项跳过；疑似转出默认不处理。
    /// 不覆盖手工已填的值（自定义字段只补空，不改已有内容）。
    /// </summary>
    public static (int Added, int Renamed, int Updated, int Skipped) ApplyDiff(ClassRosterBook book, RosterSyncDiff diff,
        string source, bool markLeftAsLeft = false, Action<string>? log = null)
    {
        int added = 0, renamed = 0, updated = 0, skipped = diff.Conflict;
        var incByKey = new Dictionary<string, RosterIncomingStudent>(StringComparer.Ordinal);
        foreach (var inc in diff.Incoming)
        {
            string k = SyncKey(inc);
            if (!incByKey.ContainsKey(k)) incByKey[k] = inc;
        }
        var leftIds = new HashSet<string>(StringComparer.Ordinal);
        string now = Now();
        foreach (var item in diff.Items)
        {
            switch (item.Kind)
            {
                case "new":
                {
                    var inc = FindIncoming(incByKey, item);
                    if (inc == null) { skipped++; break; }
                    var st = AddStudent(book, inc.Name, out string err, inc.StudentNo, inc.ClassKey, inc.Gender, inc.EnrollYear, source, inc.Note);
                    if (st == null) { skipped++; break; }
                    // 来源自带稳定 Id（成绩中心 StableId）且未占用时沿用，保证跨模块身份对齐
                    if (inc.StudentId.Length > 0 && inc.StudentId != st.StudentId && FindById(book, inc.StudentId) == null)
                    {
                        st.StudentId = inc.StudentId;
                        if (!st.StudentId.StartsWith("nm:", StringComparison.Ordinal)) st.IdentityLevel = RosterConst.LevelStable;
                    }
                    foreach (var kv in inc.Extra) if (!string.IsNullOrWhiteSpace(kv.Value)) st.Extra[kv.Key] = kv.Value.Trim();
                    added++;
                    break;
                }
                case "rename":
                case "update":
                case "restore":
                {
                    var hit = FindById(book, item.StudentId);
                    if (hit == null) { skipped++; break; }
                    var inc = FindIncoming(incByKey, item);
                    if (inc == null) { skipped++; break; }
                    bool renamedThis = false;
                    if (item.Kind == "rename" || (inc.Name.Length > 0 && hit.Name != inc.Name))
                    {
                        if (inc.Name.Length > 0 && !SameNameClassExists(book, hit, inc.Name, hit.ClassKey)) { hit.Name = inc.Name; renamedThis = true; }
                    }
                    if (hit.StudentNo.Length == 0 && inc.StudentNo.Length > 0) hit.StudentNo = inc.StudentNo;
                    if (inc.ClassKey.Length > 0 && !SameClass(hit.ClassKey, inc.ClassKey))
                    {
                        hit.ClassKey = inc.ClassKey;
                        hit.History.Add(new RosterClassChange { ClassKey = inc.ClassKey, At = now, Note = "来源同步" });
                    }
                    if (hit.EnrollYear.Length == 0 && inc.EnrollYear.Length > 0) hit.EnrollYear = inc.EnrollYear;
                    if (hit.Gender.Length == 0 && inc.Gender.Length > 0) hit.Gender = inc.Gender;
                    if (hit.Note.Length == 0 && inc.Note.Length > 0) hit.Note = inc.Note;
                    foreach (var kv in inc.Extra)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                        if (!hit.Extra.TryGetValue(kv.Key, out var old) || string.IsNullOrWhiteSpace(old))
                            hit.Extra[kv.Key] = kv.Value.Trim();
                    }
                    if (item.Kind == "restore") hit.Status = RosterConst.StatusActive;
                    if (!string.IsNullOrWhiteSpace(hit.StudentNo) && hit.IdentityLevel == RosterConst.LevelName)
                        hit.IdentityLevel = hit.StudentId.StartsWith("nm:", StringComparison.Ordinal) ? RosterConst.LevelNo : RosterConst.LevelStable;
                    hit.UpdatedAt = now;
                    if (renamedThis) renamed++; else updated++;
                    break;
                }
                case "left":
                    leftIds.Add(item.StudentId);
                    break;
            }
        }
        if (markLeftAsLeft)
            foreach (var id in leftIds)
            {
                var s = FindById(book, id);
                if (s != null && s.IsActive) { s.Status = RosterConst.StatusLeft; s.UpdatedAt = now; }
            }
        book.UpdatedAt = now;
        book.SyncLogs.Add(new RosterSyncLog
        {
            At = now, Kind = source, Added = added, Renamed = renamed, Updated = updated,
            Conflict = diff.Conflict, Detail = diff.Summary
        });
        if (book.SyncLogs.Count > 30) book.SyncLogs.RemoveRange(0, book.SyncLogs.Count - 30);
        return (added, renamed, updated, skipped);
    }

    static bool SameNameClassExists(ClassRosterBook book, ClassRosterStudent self, string newName, string classKey)
        => book.Students.Any(x => !ReferenceEquals(x, self) && x.StudentId != self.StudentId
            && SameClass(x.ClassKey, classKey) && NormalizeName(x.Name) == NormalizeName(newName));

    static string SyncKey(RosterIncomingStudent inc)
        => (inc.StudentId ?? "") + "\u0001" + NormalizeName(inc.Name) + "\u0001" + (inc.StudentNo ?? "") + "\u0001" + NormClass(inc.ClassKey);

    static RosterIncomingStudent? FindIncoming(Dictionary<string, RosterIncomingStudent> map, RosterSyncItem item)
    {
        // 优先按 StudentId 定位（改名 / 更新项），否则按姓名+班级
        if (item.StudentId.Length > 0)
            foreach (var kv in map)
                if (kv.Key.StartsWith(item.StudentId + "\u0001", StringComparison.Ordinal)) return kv.Value;
        foreach (var kv in map)
        {
            var inc = kv.Value;
            if (NormalizeName(inc.Name) == NormalizeName(item.Name)
                && (item.ClassKey.Length == 0 || SameClass(inc.ClassKey, item.ClassKey))
                && (item.StudentNo.Length == 0 || inc.StudentNo == item.StudentNo))
                return inc;
        }
        foreach (var kv in map)
            if (NormalizeName(kv.Value.Name) == NormalizeName(item.Name)) return kv.Value;
        return null;
    }

    // =====================================================================
    // 迁移 / 统计
    // =====================================================================

    /// <summary>把成绩中心花名册（GradeBook.Roster）一次性并入主花名册（按 StableId 对齐，不重复建）。</summary>
    public static (int Added, int Updated, int Skipped) MigrateFromGrades(ClassRosterBook book, GradeBook gradeBook)
    {
        if (gradeBook == null) return (0, 0, 0);
        var inc = gradeBook.Roster.Where(r => r.Active && !string.IsNullOrWhiteSpace(r.Name)).Select(r => new RosterIncomingStudent
        {
            StudentId = r.StableId,
            Name = r.Name,
            StudentNo = r.ExamNo,
            ClassKey = NormClass(r.ClassKey),
            EnrollYear = r.EnrollYear,
            Source = RosterConst.SourceGrades
        }).ToList();
        var diff = BuildDiff(book, inc, RosterConst.SourceGrades, null, "");
        // 迁移不做「疑似转出」提示：仅把新面孔 / 需要补全的写入
        var toApply = new RosterSyncDiff
        {
            Items = diff.Items.Where(i => i.Kind is "new" or "rename" or "update" or "restore").ToList(),
            Incoming = diff.Incoming,
            Added = diff.Added, Renamed = diff.Renamed, Updated = diff.Updated, Conflict = diff.Conflict
        };
        var r = ApplyDiff(book, toApply, RosterConst.SourceGrades);
        return (r.Added, r.Renamed + r.Updated, r.Skipped);
    }

    public static (int Total, int Active, int Pending, int Left, int CustomFields) Stats(ClassRosterBook book)
    {
        int total = book.Students.Count;
        int active = book.Students.Count(s => s.IsActive);
        int pending = book.Students.Count(s => s.Status == RosterConst.StatusPending);
        int left = book.Students.Count(s => s.Status == RosterConst.StatusLeft);
        int fields = (book.Fields ?? new()).Count(f => !f.BuiltIn && !f.Deleted);
        return (total, active, pending, left, fields);
    }
}
