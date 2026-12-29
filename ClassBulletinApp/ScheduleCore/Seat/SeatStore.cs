using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ScheduleCore.Grades;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 座位表模块本机存储：<c>&lt;DataDir&gt;\seat\</c>。
/// <para>按班级分库：每个班在 <c>seat\classes\&lt;班级键&gt;\</c> 下各存 7 份 JSON + backups 目录；
/// <c>seat\active_class.json</c> 记当前班（仅指针，不改任何班的数据文件）；
/// <c>seat\ocr_config.json</c> 全局共用。旧版单库（seat\*.json）首次使用时自动迁入当前班并留原样副本。</para>
/// <para>所有写盘都走 <see cref="Store.WriteJsonAtomic"/>，遵守 <see cref="Store.EnablePersistence"/>
/// 与 <see cref="Store.SuppressWrites"/>；关闭 seat 模块只隐藏入口，绝不删除本目录任何文件。</para>
/// </summary>
public static class SeatStore
{
    public const string Folder = "seat";
    public const string BackupFolder = "backups";
    public const string ClassesFolder = "classes";
    public const string ActiveClassFile = "active_class.json";

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly string[] DataFileNames =
    {
        "roster.json", "seating.json", "attendance.json", "reviews.json",
        "draw.json", "member_groups.json", "settings.json"
    };

    static readonly string[] DataFiles = DataFileNames;

    /// <summary>一步撤销 / 座位包回执引用的受保护备份名（不参与自动容量清理）。</summary>
    public static readonly HashSet<string> ProtectedBackupNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>距上一份完整快照达到该次数后强制落一份完整 7 文件快照。</summary>
    public const int FullSnapshotInterval = 10;

    /// <summary>座位表根目录（全局：ocr_config.json、active_class.json、classes\）。</summary>
    public static string RootDir => Path.Combine(Store.AppDir, Folder);
    public static string ClassesRoot => Path.Combine(RootDir, ClassesFolder);
    static string ActiveFilePath => Path.Combine(RootDir, ActiveClassFile);

    // ---- 按班级分库：静态当前班指针（随 Store.AppDir 变化自动重算） ----
    static readonly object ClassGate = new();
    static string _readyDir = "";
    static string _activeKey = "";
    static string _activeName = "";
    static bool _legacyFallback;

    sealed class ActiveClassDto { public string ClassKey { get; set; } = ""; public string ClassName { get; set; } = ""; }

    /// <summary>当前打开的座位表班级键（归一后的班级名，如「八年级22班」）。</summary>
    public static string ActiveClassKey { get { EnsureClassReady(); return _activeKey; } }
    /// <summary>当前打开的座位表班级显示名（如「八年级(22)班」）。</summary>
    public static string ActiveClassName { get { EnsureClassReady(); return _activeName; } }
    /// <summary>教室机且已锁定本机班级时不允许切换座位表班级。</summary>
    public static bool IsClassroomLocked => LockedMachineClassKey().Length > 0;
    public static bool SwitchAllowed => !IsClassroomLocked;

    /// <summary>当前班级数据目录（classes\&lt;班级&gt;）；未定班级或只读回退旧根目录时用 seat 根目录。</summary>
    public static string Dir { get { EnsureClassReady(); return _legacyFallback || _activeKey.Length == 0 ? RootDir : ClassDirOf(_activeKey); } }
    public static string BackupDir => Path.Combine(Dir, BackupFolder);

    public static string RosterPath => Path.Combine(Dir, "roster.json");
    public static string SeatingPath => Path.Combine(Dir, "seating.json");
    public static string AttendancePath => Path.Combine(Dir, "attendance.json");
    public static string ReviewsPath => Path.Combine(Dir, "reviews.json");
    public static string DrawPath => Path.Combine(Dir, "draw.json");
    public static string MemberGroupsPath => Path.Combine(Dir, "member_groups.json");
    public static string SettingsPath => Path.Combine(Dir, "settings.json");

    /// <summary>班级名归一（七(1)班 / 七1 → 七年级1班）；为空返回空串。</summary>
    public static string NormClassKey(string? classKey)
    {
        string v = (classKey ?? "").Trim();
        if (v.Length == 0) return "";
        string n = GradeConst.NormClass(v);
        return n.Length > 0 ? n : v.Replace(" ", "").Replace("　", "");
    }

    static string ClassDirNameOf(string key)
    {
        if (key.Length == 0) return "_未分班";
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(key.Length);
        foreach (char ch in key) sb.Append(Array.IndexOf(bad, ch) >= 0 ? '_' : ch);
        string s = sb.ToString().Trim().TrimEnd('.');
        return s.Length == 0 ? "_未分班" : s;
    }

    /// <summary>某班级的数据目录（不要求已存在）。</summary>
    public static string ClassDirOf(string? classKey)
        => Path.Combine(RootDir, ClassesFolder, ClassDirNameOf(NormClassKey(classKey)));

    static string LockedMachineClassKey()
    {
        try
        {
            if (!BoardSyncService.IsClassroomMachine) return "";
            return NormClassKey(BoardSyncService.LockedClassKey());
        }
        catch { return ""; }
    }

    static bool CanWriteLayout => Store.EnablePersistence && !Store.SuppressWrites;

    static string ClassDisplayName(string key, string? hint = null)
    {
        try
        {
            var sf = Store.LoadSchedule();
            if (sf?.Classes != null)
                foreach (var c in sf.Classes)
                {
                    string nm = (c?.ClassName ?? "").Trim();
                    if (nm.Length > 0 && string.Equals(NormClassKey(nm), key, StringComparison.Ordinal)) return nm;
                }
        }
        catch { }
        string h = (hint ?? "").Trim();
        return h.Length > 0 ? h : key;
    }

    static (string Key, string Name) FallbackClass()
    {
        try
        {
            string locked = LockedMachineClassKey();
            if (locked.Length > 0) return (locked, ClassDisplayName(locked));
            string sel = (Store.LoadSettings().SelectedClass ?? "").Trim();
            if (sel.Length > 0) { string k = NormClassKey(sel); if (k.Length > 0) return (k, sel); }
            string lkRaw = (BoardSyncService.LockedClassKey() ?? "").Trim();
            string lk = NormClassKey(lkRaw);
            if (lk.Length > 0) return (lk, ClassDisplayName(lk, lkRaw));
        }
        catch { }
        return ("", "");
    }

    /// <summary>旧版单库文件（根目录 seat\*.json / ocr_prefill.json）。</summary>
    static List<string> LegacyFilesAtRoot()
    {
        var list = new List<string>();
        try
        {
            foreach (var f in DataFileNames)
                if (File.Exists(Path.Combine(RootDir, f))) list.Add(f);
            if (File.Exists(Path.Combine(RootDir, "ocr_prefill.json"))) list.Add("ocr_prefill.json");
            if (!Directory.Exists(RootDir)) return list;
        }
        catch { }
        return list;
    }

    static void WriteActiveFile()
    {
        try
        {
            if (!CanWriteLayout || _activeKey.Length == 0) return;
            Directory.CreateDirectory(RootDir);
            Store.WriteJsonAtomic(ActiveFilePath, new ActiveClassDto { ClassKey = _activeKey, ClassName = _activeName });
        }
        catch { }
    }

    /// <summary>清空当前班缓存（诊断 / 测试改过 appDir 或锁定班级设置后强制重新解析）。</summary>
    public static void ResetClassCache()
    {
        lock (ClassGate) { _readyDir = ""; _activeKey = ""; _activeName = ""; _legacyFallback = false; }
    }

    static void EnsureClassReady()
    {
        string appDir = Store.AppDir;
        if (_readyDir == appDir && !(_legacyFallback && CanWriteLayout)) return;
        lock (ClassGate)
        {
            if (_readyDir == appDir && !(_legacyFallback && CanWriteLayout)) return;
            ResolveActiveClass();
            _readyDir = appDir;
        }
    }

    static void ResolveActiveClass()
    {
        _legacyFallback = false; _activeKey = ""; _activeName = "";
        try
        {
            string key = "", name = "";
            ActiveClassDto? act = null;
            if (File.Exists(ActiveFilePath)) act = Read<ActiveClassDto>(ActiveFilePath);
            if (act != null && !string.IsNullOrWhiteSpace(act.ClassKey))
            {
                key = NormClassKey(act.ClassKey);
                name = string.IsNullOrWhiteSpace(act.ClassName) ? key : act.ClassName.Trim();
            }

            bool legacy = LegacyFilesAtRoot().Count > 0;
            if (legacy && (key.Length == 0 || !Directory.Exists(ClassDirOf(key))))
            {
                string lkey = "", lname = "";
                try
                {
                    var lr = Read<SeatRoster>(Path.Combine(RootDir, "roster.json"));
                    lname = (lr?.ClassName ?? "").Trim();
                    lkey = NormClassKey(!string.IsNullOrWhiteSpace(lr?.ClassKey) ? lr!.ClassKey : lname);
                }
                catch { }
                if (lkey.Length == 0)
                {
                    var f = FallbackClass();
                    lkey = f.Key;
                    if (lname.Length == 0) lname = f.Name;
                }
                if (lkey.Length == 0) { lkey = "未分班"; if (lname.Length == 0) lname = "未选班级"; }
                key = lkey; name = lname.Length > 0 ? lname : lkey;
                if (CanWriteLayout && MigrateLegacyRoot(key, name))
                {
                    _activeKey = key; _activeName = name;
                    WriteActiveFile();
                }
                else
                {
                    _legacyFallback = true;
                    _activeKey = key; _activeName = name;
                }
            }
            else if (key.Length == 0)
            {
                var f = FallbackClass();
                key = f.Key; name = key.Length > 0 ? f.Name : "";
            }

            // 教室机：锁定班级是唯一权威，旧 active 文件 / 别处选择都不能带偏
            string locked = LockedMachineClassKey();
            if (locked.Length > 0)
            {
                if (!string.Equals(_activeKey, locked, StringComparison.Ordinal))
                {
                    _activeKey = locked;
                    _activeName = ClassDisplayName(locked, name);
                    _legacyFallback = false;
                }
            }
            else { _activeKey = key; _activeName = name; }

            if (CanWriteLayout && _activeKey.Length > 0 && !_legacyFallback
                && (act == null || !string.Equals(act.ClassKey, _activeKey, StringComparison.Ordinal)
                    || !string.Equals(act.ClassName, _activeName, StringComparison.Ordinal)))
                WriteActiveFile();
        }
        catch { }
    }

    /// <summary>旧版单库迁入 classes\&lt;班级&gt;\：先原样留一份副本，再移动 7 份数据 + 预填 + 备份；旧名单补归一班级键。</summary>
    static bool MigrateLegacyRoot(string key, string name)
    {
        try
        {
            var files = LegacyFilesAtRoot();
            if (files.Count == 0) return false;
            Directory.CreateDirectory(RootDir);
            string target = ClassDirOf(key);
            Directory.CreateDirectory(target);

            string keep = Path.Combine(RootDir, "legacy-before-class-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            try
            {
                Directory.CreateDirectory(keep);
                foreach (var f in files) File.Copy(Path.Combine(RootDir, f), Path.Combine(keep, f), true);
            }
            catch { }

            foreach (var f in files)
            {
                string src = Path.Combine(RootDir, f), dst = Path.Combine(target, f);
                try
                {
                    if (!File.Exists(dst)) File.Move(src, dst);
                    else if (File.Exists(src)) File.Delete(src);
                }
                catch { }
            }

            string oldBk = Path.Combine(RootDir, BackupFolder);
            if (Directory.Exists(oldBk))
            {
                string newBk = Path.Combine(target, BackupFolder);
                try { Directory.CreateDirectory(newBk); } catch { }
                foreach (var d in Directory.GetDirectories(oldBk))
                {
                    try
                    {
                        string dst = Path.Combine(newBk, Path.GetFileName(d));
                        if (!Directory.Exists(dst)) Directory.Move(d, dst);
                        else
                        {
                            foreach (var f in Directory.GetFiles(d)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
                            Directory.Delete(d, true);
                        }
                    }
                    catch { }
                }
                try { if (Directory.GetFileSystemEntries(oldBk).Length == 0) Directory.Delete(oldBk); } catch { }
            }

            try
            {
                string rp = Path.Combine(target, "roster.json");
                if (File.Exists(rp))
                {
                    var r = Read<SeatRoster>(rp);
                    if (r != null)
                    {
                        bool changed = false;
                        if (string.IsNullOrWhiteSpace(r.ClassKey)) { r.ClassKey = key; changed = true; }
                        if (string.IsNullOrWhiteSpace(r.ClassName)) { r.ClassName = name; changed = true; }
                        if (changed) Store.WriteJsonAtomic(rp, r);
                    }
                }
            }
            catch { }
            return Directory.Exists(target) && !File.Exists(Path.Combine(RootDir, "roster.json"));
        }
        catch { return false; }
    }

    static bool EnsureClassDataNorm(string key, string name)
    {
        try
        {
            string dir = ClassDirOf(key);
            string rp = Path.Combine(dir, "roster.json");
            if (File.Exists(rp)) return true;
            if (!CanWriteLayout) return false;
            Directory.CreateDirectory(dir);
            Store.WriteJsonAtomic(rp, new SeatRoster { ClassKey = key, ClassName = name });
            return File.Exists(rp);
        }
        catch { return false; }
    }

    /// <summary>确保某班座位数据目录与初始 roster.json 存在（不切换当前班；班级空名/键按归一名补齐）。</summary>
    public static bool EnsureClassData(string? classKey, string? className = null)
    {
        EnsureClassReady();
        string key = NormClassKey(classKey);
        if (key.Length == 0) return false;
        string name = ClassDisplayName(key, className);
        return EnsureClassDataNorm(key, name);
    }

    /// <summary>本机已有的座位表班级（classes 下每个班级目录一个）。</summary>
    public sealed class SeatClassInfo
    {
        public string ClassKey { get; set; } = "";
        public string ClassName { get; set; } = "";
    }

    public static List<SeatClassInfo> ListClasses()
    {
        EnsureClassReady();
        var list = new List<SeatClassInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(ClassesRoot)) return list;
            foreach (var dir in Directory.GetDirectories(ClassesRoot))
            {
                var r = Read<SeatRoster>(Path.Combine(dir, "roster.json"));
                string nm = (r?.ClassName ?? "").Trim();
                string key = NormClassKey(!string.IsNullOrWhiteSpace(r?.ClassKey) ? r!.ClassKey : nm);
                if (key.Length == 0) key = Path.GetFileName(dir);
                if (key.Length == 0 || !seen.Add(key)) continue;
                list.Add(new SeatClassInfo { ClassKey = key, ClassName = nm.Length > 0 ? nm : ClassDisplayName(key) });
            }
        }
        catch { }
        return list;
    }

    public static bool HasClassData(string? classKey)
    {
        EnsureClassReady();
        string key = NormClassKey(classKey);
        if (key.Length == 0) return false;
        string dir = ClassDirOf(key);
        return Directory.Exists(dir) && (File.Exists(Path.Combine(dir, "roster.json")) || File.Exists(Path.Combine(dir, "seating.json")));
    }

    /// <summary>
    /// 切换座位表当前班级：只移动指针（可选为目标班建空数据目录），不改任何班级的数据文件。
    /// 教室机锁定班级时拒绝切到其他班。
    /// </summary>
    public static bool SwitchClass(string? classKey, string? className = null, bool createIfMissing = false)
    {
        EnsureClassReady();
        string key = NormClassKey(classKey);
        if (key.Length == 0) return false;
        string locked = LockedMachineClassKey();
        if (locked.Length > 0 && !string.Equals(key, locked, StringComparison.Ordinal)) return false;
        string name = ClassDisplayName(key, className);
        lock (ClassGate)
        {
            // 先确保目标班可写入（无数据时建目录 + roster.json）；失败时当前班指针保持不动
            if (createIfMissing && !EnsureClassDataNorm(key, name)) return false;
            _activeKey = key; _activeName = name; _legacyFallback = false;
            _readyDir = Store.AppDir;
            if (CanWriteLayout) WriteActiveFile();
        }
        return true;
    }

    /// <summary>读 JSON；文件缺失、空文件或损坏都返回 null，绝不让界面白屏。</summary>
    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<T>(text, Opt);
        }
        catch { return null; }
    }

    /// <summary>原子写 JSON；游客模式不写，诊断静默模式由 Store.WriteJsonAtomic 统一拦住。</summary>
    public static bool Write<T>(string path, T value, bool ignoreSuppress = false)
    {
        if (!Store.EnablePersistence || value == null) return false;
        try { Directory.CreateDirectory(Dir); } catch { }
        return Store.WriteJsonAtomic(path, value, ignoreSuppress);
    }

    static string DirFor(string? classKey)
        => string.IsNullOrWhiteSpace(classKey) ? Dir : ClassDirOf(classKey);
    static string FileIn(string? classKey, string name) => Path.Combine(DirFor(classKey), name);

    public static SeatRoster LoadRoster(string? classKey = null)
        => Normalize(Read<SeatRoster>(FileIn(classKey, "roster.json")) ?? new SeatRoster());
    public static bool SaveRoster(SeatRoster v, bool ignoreSuppress = false)
    {
        EnsureClassReady();
        if (v != null)
        {
            if (string.IsNullOrWhiteSpace(v.ClassKey) && _activeKey.Length > 0) v.ClassKey = _activeKey;
            if (string.IsNullOrWhiteSpace(v.ClassName) && _activeName.Length > 0) v.ClassName = _activeName;
        }
        return Write(RosterPath, Normalize(v!), ignoreSuppress);
    }

    /// <summary>读取某班座位布局；该班还没有座位数据时给默认 8×6 布局（与座位页首次打开一致）。</summary>
    public static SeatingLayout LoadSeatingOrDefault(string? classKey = null)
    {
        var s = SeatService.EnsureLayoutV4(LoadSeating(classKey));
        if (s.Cells.Count == 0)
        {
            var def = SeatService.CreateDefaultLayout();
            s.Cols = def.Cols; s.Rows = def.Rows; s.Cells = def.Cells; s.Grouping = def.Grouping;
            s.ExtraLeftCols = def.ExtraLeftCols; s.ExtraRightCols = def.ExtraRightCols; s.ExtraBottomRows = def.ExtraBottomRows;
            s.ExtraSeats = def.ExtraSeats; s.ExtraZones = def.ExtraZones;
        }
        return s;
    }

    /// <summary>读取某班名单；没有文件时给带班级名/键的空名单（供别班预览 / 首次导入）。</summary>
    public static SeatRoster LoadRosterOrDefault(string? classKey, string? className = null)
    {
        string key = NormClassKey(classKey);
        if (key.Length == 0) return LoadRoster();
        var r = LoadRoster(key);
        if (string.IsNullOrWhiteSpace(r.ClassKey)) r.ClassKey = key;
        if (string.IsNullOrWhiteSpace(r.ClassName)) r.ClassName = ClassDisplayName(key, className);
        return r;
    }

    public static SeatingLayout LoadSeating(string? classKey = null)
        => Normalize(Read<SeatingLayout>(FileIn(classKey, "seating.json")) ?? new SeatingLayout());
    public static bool SaveSeating(SeatingLayout v, bool ignoreSuppress = false) => Write(SeatingPath, Normalize(v), ignoreSuppress);

    public static AttendanceFile LoadAttendance(string? classKey = null)
        => Normalize(Read<AttendanceFile>(FileIn(classKey, "attendance.json")) ?? new AttendanceFile());
    public static bool SaveAttendance(AttendanceFile v, bool ignoreSuppress = false) => Write(AttendancePath, Normalize(v), ignoreSuppress);

    public static ReviewsFile LoadReviews(string? classKey = null)
        => Normalize(Read<ReviewsFile>(FileIn(classKey, "reviews.json")) ?? new ReviewsFile());
    public static bool SaveReviews(ReviewsFile v, bool ignoreSuppress = false) => Write(ReviewsPath, Normalize(v), ignoreSuppress);

    public static DrawFile LoadDraw(string? classKey = null)
        => Normalize(Read<DrawFile>(FileIn(classKey, "draw.json")) ?? new DrawFile());
    public static bool SaveDraw(DrawFile v, bool ignoreSuppress = false) => Write(DrawPath, Normalize(v), ignoreSuppress);

    public static MemberGroupsFile LoadMemberGroups(string? classKey = null)
        => Normalize(Read<MemberGroupsFile>(FileIn(classKey, "member_groups.json")) ?? new MemberGroupsFile());
    public static bool SaveMemberGroups(MemberGroupsFile v, bool ignoreSuppress = false) => Write(MemberGroupsPath, Normalize(v), ignoreSuppress);

    public static SeatSettings LoadSettings(string? classKey = null)
        => Normalize(Read<SeatSettings>(FileIn(classKey, "settings.json")) ?? new SeatSettings());
    public static bool SaveSettings(SeatSettings v, bool ignoreSuppress = false) => Write(SettingsPath, Normalize(v), ignoreSuppress);

    /// <summary>反序列化后的空集合兜底，防止老文件 / 手写文件缺字段造成空引用。</summary>
    public static SeatRoster Normalize(SeatRoster v)
    {
        v.Students ??= new();
        v.Imports ??= new();
        return v;
    }

    public static SeatingLayout Normalize(SeatingLayout v)
    {
        if (v.Cols < 2) v.Cols = 8;
        if (v.Rows < 1) v.Rows = 6;
        v.ExtraZones ??= new();
        v.ExtraSeats ??= new();
        v.Cells ??= new();
        v.FixedNotDrawn ??= new();
        v.Grouping ??= new SeatGrouping();
        v.Grouping.Groups ??= new();
        foreach (var z in v.ExtraZones) z.Slots ??= new();
        foreach (var g in v.Grouping.Groups) g.Slots ??= new();
        return SeatService.EnsureLayoutV4(v);
    }

    public static AttendanceFile Normalize(AttendanceFile v)
    {
        v.Sessions ??= new();
        foreach (var s in v.Sessions)
        {
            s.Records ??= new(StringComparer.Ordinal);
            s.RecorderDefault ??= new SeatRecorder();
            foreach (var r in s.Records.Values)
            {
                r.Recorder ??= new SeatRecorder();
                r.Revisions ??= new();
            }
        }
        return v;
    }

    public static ReviewsFile Normalize(ReviewsFile v)
    {
        v.Events ??= new();
        foreach (var e in v.Events) e.Recorder ??= new SeatRecorder();
        return v;
    }

    public static DrawFile Normalize(DrawFile v)
    {
        v.Rounds ??= new();
        foreach (var r in v.Rounds)
        {
            r.Pool ??= new();
            r.Drawn ??= new();
            r.Batches ??= new();
            foreach (var d in r.Drawn) d.Recorder ??= new SeatRecorder();
            foreach (var b in r.Batches) b.Recorder ??= new SeatRecorder();
        }
        return v;
    }

    public static MemberGroupsFile Normalize(MemberGroupsFile v)
    {
        v.Schemes ??= new();
        // r333：旧版 NewId 截断到毫秒，同一批生成的方案 / 小组会撞出重复 Id；
        // 组 Id 重复会让拖拽 DropTarget 与右键「移到其他小组」全部解析到第 1 组。加载 / 保存时统一去重补齐。
        var schemeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in v.Schemes)
        {
            if (string.IsNullOrWhiteSpace(s.Id) || !schemeIds.Add(s.Id))
            {
                s.Id = SeatService.NewId("mg");
                while (!schemeIds.Add(s.Id)) s.Id = SeatService.NewId("mg");
            }
            s.Groups ??= new();
            var groupIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < s.Groups.Count; i++)
            {
                var g = s.Groups[i];
                g.StudentIds ??= new();
                // r334：小组名去首尾空白；空名回退为默认「N组」
                g.Name = (g.Name ?? "").Trim();
                if (g.Name.Length == 0) g.Name = $"{i + 1}组";
                if (string.IsNullOrWhiteSpace(g.Id) || !groupIds.Add(g.Id))
                {
                    g.Id = SeatService.NewId("g");
                    while (!groupIds.Add(g.Id)) g.Id = SeatService.NewId("g");
                }
            }
        }
        if (v.Schemes.Count > 0 && v.Schemes.All(s => s.Id != v.ActiveSchemeId))
            v.ActiveSchemeId = v.Schemes[0].Id;
        return v;
    }

    public static SeatSettings Normalize(SeatSettings v)
    {
        if (v.LastRandomCount < 1) v.LastRandomCount = 1;
        if (v.CarouselSeconds < 2) v.CarouselSeconds = 8;
        v.QuickPraiseTags ??= new SeatSettings().QuickPraiseTags;
        v.QuickRemindTags ??= new SeatSettings().QuickRemindTags;
        if (string.IsNullOrWhiteSpace(v.DutyCadreKeywords)) v.DutyCadreKeywords = "班长|班干部|值日班长";
        // r342：抽人方式与加权系数兜底
        v.DrawMode = v.DrawMode is "group" or "tier" ? v.DrawMode : "all";
        v.DrawGroups ??= new();
        v.DrawTiers ??= new();
        v.DrawTierWeights ??= new();
        v.DrawStudentWeights ??= new();
        // r348：评价方案兜底（旧字段 PraiseWeight / QuickTags → 默认方案）并同步镜像字段
        SeatService.EnsureActiveReviewScheme(v);
        return v;
    }

    /// <summary>
    /// 座位覆盖型操作前备份：按内容哈希去重复用目录，只保存本次变化的文件 + _manifest.txt；
    /// 定期 / 导入 / 受保护操作落完整 7 文件快照。返回备份文件夹名（失败返回空串）。
    /// </summary>
    public static string Backup(string reason = "", IReadOnlyCollection<string>? changedFiles = null, bool protect = false)
    {
        if (!Store.EnablePersistence || Store.SuppressWrites) return "";
        try
        {
            Directory.CreateDirectory(Dir);
            Directory.CreateDirectory(BackupDir);
            var policy = Store.GetBackupPolicy();
            var existing = BackupNames();
            string latest = existing.Count > 0 ? Path.Combine(BackupDir, existing[0]) : "";
            string snapHash = SnapshotHash();

            // 内容完全相同：不新建目录，直接复用最近一份（_lastBackup 与座位包撤销回执语义不变）
            if (policy.SeatDedup && !string.IsNullOrEmpty(latest))
            {
                var lastSnap = ReadManifestValue(latest, "snapshot");
                if (!string.IsNullOrEmpty(lastSnap)
                    && string.Equals(lastSnap, snapHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (protect)
                    {
                        BackupPruner.WriteTags(latest, new[] { "owner=seat", "protected" }, reason);
                        ProtectedBackupNames.Add(existing[0]);
                    }
                    return existing[0];
                }
            }

            var toCopy = changedFiles != null && changedFiles.Count > 0
                ? changedFiles.Where(f => DataFileNames.Contains(f, StringComparer.OrdinalIgnoreCase)).Distinct().ToList()
                : DiffFiles(latest);

            int sinceFull = CountSinceLastFull(existing);
            bool full = existing.Count == 0 || protect || !policy.SeatDedup
                     || (changedFiles == null && sinceFull >= FullSnapshotInterval);
            if (full)
                toCopy = DataFileNames.Where(f => File.Exists(Path.Combine(Dir, f))).ToList();

            if (toCopy.Count == 0 && string.IsNullOrEmpty(latest))
                toCopy = DataFileNames.Where(f => File.Exists(Path.Combine(Dir, f))).ToList();
            if (toCopy.Count == 0) return "";

            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string target = Path.Combine(BackupDir, name);
            Directory.CreateDirectory(target);
            foreach (var file in toCopy)
            {
                string src = Path.Combine(Dir, file);
                if (File.Exists(src)) File.Copy(src, Path.Combine(target, file), true);
            }
            File.WriteAllText(Path.Combine(target, "_reason.txt"), reason, new UTF8Encoding(false));
            var manifest = new StringBuilder()
                .AppendLine("owner=seat")
                .AppendLine("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                .AppendLine("reason=" + reason)
                .AppendLine("files=" + string.Join(",", toCopy))
                .AppendLine("snapshot=" + snapHash)
                .AppendLine("full=" + (full ? "1" : "0"))
                .ToString();
            File.WriteAllText(Path.Combine(target, "_manifest.txt"), manifest, new UTF8Encoding(false));

            var tags = new List<string> { "owner=seat" };
            if (protect) tags.Add("protected");
            if (reason.Contains("导入", StringComparison.Ordinal) || reason.Contains("座位包", StringComparison.Ordinal))
                tags.Add("import-safety");
            BackupPruner.WriteTags(target, tags, reason);
            if (protect) ProtectedBackupNames.Add(name);

            PruneBackups(policy.SeatKeepCount, policy.SeatMaxBytes, policy.AutoPrune);
            return name;
        }
        catch { return ""; }
    }

    static string Hash(string path)
    {
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))); }
        catch { return ""; }
    }

    /// <summary>全部 7 个文件的合并内容哈希：用于判断「本次与最近快照是否完全一致」。</summary>
    public static string SnapshotHash()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var f in DataFileNames)
            {
                var p = Path.Combine(Dir, f);
                if (File.Exists(p)) sb.Append(f).Append('=').Append(Hash(p)).Append(';');
            }
            return sb.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
        catch { return ""; }
    }

    static List<string> DiffFiles(string latestDir)
    {
        var changed = new List<string>();
        foreach (var f in DataFileNames)
        {
            var cur = Path.Combine(Dir, f);
            if (!File.Exists(cur)) continue;
            var prev = string.IsNullOrEmpty(latestDir) ? "" : Path.Combine(latestDir, f);
            if (!File.Exists(prev) || !string.Equals(Hash(cur), Hash(prev), StringComparison.OrdinalIgnoreCase))
                changed.Add(f);
        }
        return changed;
    }

    static string ReadManifestValue(string dir, string key)
    {
        try
        {
            var p = Path.Combine(dir, "_manifest.txt");
            if (!File.Exists(p)) return "";
            foreach (var line in File.ReadAllLines(p))
                if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    return line[(key.Length + 1)..].Trim();
        }
        catch { }
        return "";
    }

    static int CountSinceLastFull(List<string> names)
    {
        int n = 0;
        foreach (var name in names)
        {
            n++;
            if (ReadManifestValue(Path.Combine(BackupDir, name), "full") == "1") break;
        }
        return n;
    }

    /// <summary>按份数 + 总字节双上限轮转，受保护份不删。</summary>
    public static void PruneBackups(int keep = 20, long? maxBytes = null, bool? autoPrune = null)
    {
        var p = Store.GetBackupPolicy();
        BackupPruner.PruneDirectories(BackupDir,
            maxBytes.HasValue ? keep : p.SeatKeepCount,
            maxBytes ?? p.SeatMaxBytes,
            ProtectedBackupNames, 1, "seat", autoPrune ?? p.AutoPrune);
    }

    public static List<string> BackupNames()
    {
        try
        {
            return Directory.Exists(BackupDir)
                ? Directory.GetDirectories(BackupDir).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).OrderByDescending(n => n).ToList()!
                : new List<string>();
        }
        catch { return new(); }
    }

    /// <summary>
    /// 一键撤销：按 _manifest.txt 只恢复本次被覆盖的文件（旧目录无清单则恢复全部 7 份）。
    /// </summary>
    public static bool Restore(string backupName)
    {
        if (string.IsNullOrWhiteSpace(backupName) || backupName.Contains("..") || backupName.Contains('\\') || backupName.Contains('/'))
            return false;
        string srcDir = Path.Combine(BackupDir, backupName);
        if (!Directory.Exists(srcDir)) return false;
        try
        {
            Directory.CreateDirectory(Dir);
            var files = DataFileNames;
            var listed = ReadManifestValue(srcDir, "files");
            if (!string.IsNullOrEmpty(listed))
                files = listed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                              .Where(f => DataFileNames.Contains(f, StringComparer.OrdinalIgnoreCase)).ToArray();
            foreach (var file in files)
            {
                string src = Path.Combine(srcDir, file);
                if (File.Exists(src)) File.Copy(src, Path.Combine(Dir, file), true);
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>读纯身份名单文件（.cbroster / json），校验 schema，绝不接受成绩字段。</summary>
    public static RosterExchangeFile? ReadRosterExchange(string path)
    {
        var f = Read<RosterExchangeFile>(path);
        if (f == null || !string.Equals(f.Schema, "cbbroster/1", StringComparison.OrdinalIgnoreCase)) return null;
        f.Students ??= new();
        return f;
    }

    public static bool WriteRosterExchange(string path, RosterExchangeFile file)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(file, Opt));
            return true;
        }
        catch { return false; }
    }

    /// <summary>读座位包（.cbseat / json），校验 schema。</summary>
    public static SeatPackage? ReadSeatPackage(string path)
    {
        var p = Read<SeatPackage>(path);
        if (p == null || !string.Equals(p.Schema, "cbseat/1", StringComparison.OrdinalIgnoreCase)) return null;
        p.Roster = Normalize(p.Roster ?? new SeatRoster());
        p.Seating = Normalize(p.Seating ?? new SeatingLayout());
        p.MemberGroups = Normalize(p.MemberGroups ?? new MemberGroupsFile());
        return p;
    }

    public static bool WriteSeatPackage(string path, SeatPackage package)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(package, Opt));
            return true;
        }
        catch { return false; }
    }
}
