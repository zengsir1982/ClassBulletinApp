using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 座位表模块本机存储：<c>&lt;DataDir&gt;\seat\</c> 下 7 份 JSON + 备份目录。
/// <para>所有写盘都走 <see cref="Store.WriteJsonAtomic"/>，遵守 <see cref="Store.EnablePersistence"/>
/// 与 <see cref="Store.SuppressWrites"/>；关闭 seat 模块只隐藏入口，绝不删除本目录任何文件。</para>
/// </summary>
public static class SeatStore
{
    public const string Folder = "seat";
    public const string BackupFolder = "backups";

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

    public static string Dir => Path.Combine(Store.AppDir, Folder);
    public static string BackupDir => Path.Combine(Dir, BackupFolder);

    public static string RosterPath => Path.Combine(Dir, "roster.json");
    public static string SeatingPath => Path.Combine(Dir, "seating.json");
    public static string AttendancePath => Path.Combine(Dir, "attendance.json");
    public static string ReviewsPath => Path.Combine(Dir, "reviews.json");
    public static string DrawPath => Path.Combine(Dir, "draw.json");
    public static string MemberGroupsPath => Path.Combine(Dir, "member_groups.json");
    public static string SettingsPath => Path.Combine(Dir, "settings.json");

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

    public static SeatRoster LoadRoster() => Normalize(Read<SeatRoster>(RosterPath) ?? new SeatRoster());
    public static bool SaveRoster(SeatRoster v, bool ignoreSuppress = false) => Write(RosterPath, Normalize(v), ignoreSuppress);

    public static SeatingLayout LoadSeating() => Normalize(Read<SeatingLayout>(SeatingPath) ?? new SeatingLayout());
    public static bool SaveSeating(SeatingLayout v, bool ignoreSuppress = false) => Write(SeatingPath, Normalize(v), ignoreSuppress);

    public static AttendanceFile LoadAttendance() => Normalize(Read<AttendanceFile>(AttendancePath) ?? new AttendanceFile());
    public static bool SaveAttendance(AttendanceFile v, bool ignoreSuppress = false) => Write(AttendancePath, Normalize(v), ignoreSuppress);

    public static ReviewsFile LoadReviews() => Normalize(Read<ReviewsFile>(ReviewsPath) ?? new ReviewsFile());
    public static bool SaveReviews(ReviewsFile v, bool ignoreSuppress = false) => Write(ReviewsPath, Normalize(v), ignoreSuppress);

    public static DrawFile LoadDraw() => Normalize(Read<DrawFile>(DrawPath) ?? new DrawFile());
    public static bool SaveDraw(DrawFile v, bool ignoreSuppress = false) => Write(DrawPath, Normalize(v), ignoreSuppress);

    public static MemberGroupsFile LoadMemberGroups() => Normalize(Read<MemberGroupsFile>(MemberGroupsPath) ?? new MemberGroupsFile());
    public static bool SaveMemberGroups(MemberGroupsFile v, bool ignoreSuppress = false) => Write(MemberGroupsPath, Normalize(v), ignoreSuppress);

    public static SeatSettings LoadSettings() => Normalize(Read<SeatSettings>(SettingsPath) ?? new SeatSettings());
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
