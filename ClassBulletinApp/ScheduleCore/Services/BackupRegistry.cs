using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ScheduleCore.Grades;
using ScheduleCore.Models;
using ScheduleCore.Seat;

namespace ScheduleCore.Services;

public sealed class BackupEntry
{
    public string Name { get; set; } = "";
    public string Dir { get; set; } = "";
    public DateTime Time { get; set; }
    public string Reason { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool Protected { get; set; }
    public string Tag { get; set; } = "自动";
    public string DisplayTime => Time > DateTime.MinValue ? Time.ToString("MM-dd HH:mm") : Name;
    public string SizeText => BackupPolicy.FormatBytes(SizeBytes);
}

/// <summary>
/// 备份参与者：核心 / 座位 / 成绩 / 未来独立插件各自提供自己的清单、保护规则与轮转实现。
/// <para>无插件时注册表只有三项内建，界面不显示空插件卡。</para>
/// </summary>
public interface IBackupParticipant
{
    string OwnerId { get; }
    string DisplayName { get; }
    string Description { get; }
    /// <summary>该分类是否在当前设备显示（如成绩模块未启用时返回 false）。</summary>
    bool IsActive { get; }
    IReadOnlyCollection<string> ProtectedNames();
    (int KeepCount, long MaxBytes) GetPolicy(BackupPolicy policy);
    List<BackupEntry> Inspect();
    (int Deleted, long FreedBytes) Prune(int keepCount, long maxBytes, bool autoPrune);
}

public sealed class BackupCategory
{
    public string OwnerId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public int Count { get; set; }
    public long Bytes { get; set; }
    public long MaxBytes { get; set; }
    public int KeepCount { get; set; }
    public List<BackupEntry> Entries { get; set; } = new();
}

public static class BackupRegistry
{
    static readonly object Sync = new();
    static readonly Dictionary<string, IBackupParticipant> Participants =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["core"] = new CoreBackupParticipant(),
            ["seat"] = new SeatBackupParticipant(),
            ["grades"] = new GradeBackupParticipant(),
        };

    /// <summary>注册独立插件的备份参与者（ownerId 重复则替换）。</summary>
    public static void Register(IBackupParticipant p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.OwnerId)) return;
        lock (Sync) Participants[p.OwnerId] = p;
    }

    public static void Unregister(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return;
        lock (Sync) Participants.Remove(ownerId);
    }

    public static List<IBackupParticipant> List()
    {
        lock (Sync) return Participants.Values.ToList();
    }

    public static List<BackupCategory> Categories()
    {
        var policy = Store.GetBackupPolicy();
        var result = new List<BackupCategory>();
        foreach (var p in List())
        {
            if (!p.IsActive) continue;
            var entries = p.Inspect();
            var (keep, max) = p.GetPolicy(policy);
            result.Add(new BackupCategory
            {
                OwnerId = p.OwnerId,
                DisplayName = p.DisplayName,
                Description = p.Description,
                Count = entries.Count,
                Bytes = entries.Sum(e => e.SizeBytes),
                MaxBytes = max,
                KeepCount = keep,
                Entries = entries
            });
        }
        return result;
    }

    public static (int Deleted, long FreedBytes) CleanOldAuto()
    {
        var policy = Store.GetBackupPolicy();
        int deleted = 0; long freed = 0;
        foreach (var p in List())
        {
            if (!p.IsActive) continue;
            var (keep, max) = p.GetPolicy(policy);
            var r = p.Prune(keep, max, true);
            deleted += r.Deleted;
            freed += r.FreedBytes;
        }
        return (deleted, freed);
    }

    public static long TotalBytes() => Categories().Sum(c => c.Bytes);
}

/// <summary>核心课表 / 设置 / 用户备份参与者（backup\yyyyMMdd-HHmmss）。</summary>
public sealed class CoreBackupParticipant : IBackupParticipant
{
    public string OwnerId => "core";
    public string DisplayName => "核心课表与设置";
    public string Description => "schedule / teacher_schedule / settings / users …（13 个文件）";
    public bool IsActive => true;
    public IReadOnlyCollection<string> ProtectedNames() => Store.ProtectedBackupNames;
    public (int KeepCount, long MaxBytes) GetPolicy(BackupPolicy p) => (p.CoreKeepCount, p.CoreMaxBytes);

    public List<BackupEntry> Inspect()
    {
        var list = new List<BackupEntry>();
        try
        {
            if (!Directory.Exists(Store.BackupRoot)) return list;
            foreach (var dir in Directory.GetDirectories(Store.BackupRoot)
                                         .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                var reason = "";
                try
                {
                    var rf = Path.Combine(dir, "_reason.txt");
                    if (File.Exists(rf))
                    {
                        var lines = File.ReadAllLines(rf);
                        reason = lines.Length > 1 ? string.Join(" ", lines.Skip(1)).Trim() : "";
                    }
                }
                catch { }
                var prot = BackupPruner.IsProtectedTag(dir) || Store.ProtectedBackupNames.Contains(name);
                var tags = BackupPruner.ReadTags(dir);
                list.Add(new BackupEntry
                {
                    Name = name,
                    Dir = dir,
                    Time = DateTime.TryParseExact(name.Length >= 15 ? name[..15] : name,
                        "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out var t)
                        ? t : Directory.GetLastWriteTime(dir),
                    Reason = reason,
                    SizeBytes = BackupPruner.DirectoryBytes(dir),
                    Protected = prot,
                    Tag = prot ? "受保护" : tags.Contains("manual") ? "手动" : "自动"
                });
            }
        }
        catch { }
        return list;
    }

    public (int Deleted, long FreedBytes) Prune(int keepCount, long maxBytes, bool autoPrune) =>
        BackupPruner.PruneDirectories(Store.BackupRoot, keepCount, maxBytes,
            ProtectedNames(), 1, OwnerId, autoPrune);
}

/// <summary>座位表备份参与者（seat\backups\yyyyMMdd-HHmmss-fff，内容去重 + manifest）。</summary>
public sealed class SeatBackupParticipant : IBackupParticipant
{
    public string OwnerId => "seat";
    public string DisplayName => "座位表";
    public string Description => "seat\\backups · 已按内容去重，每份仅存变化文件";
    public bool IsActive => Directory.Exists(SeatStore.BackupDir)
                         || Directory.Exists(SeatStore.Dir);
    public IReadOnlyCollection<string> ProtectedNames() => SeatStore.ProtectedBackupNames;
    public (int KeepCount, long MaxBytes) GetPolicy(BackupPolicy p) => (p.SeatKeepCount, p.SeatMaxBytes);

    public List<BackupEntry> Inspect()
    {
        var list = new List<BackupEntry>();
        try
        {
            if (!Directory.Exists(SeatStore.BackupDir)) return list;
            foreach (var dir in Directory.GetDirectories(SeatStore.BackupDir)
                                         .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                var reason = "";
                var isFull = false;
                try
                {
                    var mf = Path.Combine(dir, "_manifest.txt");
                    if (File.Exists(mf))
                    {
                        foreach (var line in File.ReadAllLines(mf))
                        {
                            if (line.StartsWith("reason=", StringComparison.Ordinal)) reason = line[7..].Trim();
                            else if (line.StartsWith("full=1", StringComparison.Ordinal)) isFull = true;
                        }
                    }
                    else
                    {
                        var rf = Path.Combine(dir, "_reason.txt");
                        if (File.Exists(rf)) reason = File.ReadAllText(rf).Trim();
                        isFull = true;
                    }
                }
                catch { }
                var tags = BackupPruner.ReadTags(dir);
                var prot = BackupPruner.IsProtectedTag(dir) || SeatStore.ProtectedBackupNames.Contains(name);
                list.Add(new BackupEntry
                {
                    Name = name,
                    Dir = dir,
                    Time = DateTime.TryParseExact(name, "yyyyMMdd-HHmmss-fff", null,
                        System.Globalization.DateTimeStyles.None, out var t)
                        ? t : Directory.GetLastWriteTime(dir),
                    Reason = reason,
                    SizeBytes = BackupPruner.DirectoryBytes(dir),
                    Protected = prot,
                    Tag = prot ? "受保护" : isFull ? "完整快照" : "自动"
                });
            }
        }
        catch { }
        return list;
    }

    public (int Deleted, long FreedBytes) Prune(int keepCount, long maxBytes, bool autoPrune) =>
        BackupPruner.PruneDirectories(SeatStore.BackupDir, keepCount, maxBytes,
            ProtectedNames(), 1, OwnerId, autoPrune);
}

/// <summary>成绩滚动备份参与者（grades.bak-1..N[.gz] 平铺文件）。模块未启用且无文件时隐藏。</summary>
public sealed class GradeBackupParticipant : IBackupParticipant
{
    public string OwnerId => "grades";
    public string DisplayName => "成绩滚动备份";
    public string Description => "grades.bak-1..N · 教室机仅留 1~2 份 gzip";
    public bool IsActive => BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Grades)
                         || Inspect().Count > 0;
    public IReadOnlyCollection<string> ProtectedNames() => Array.Empty<string>();
    public (int KeepCount, long MaxBytes) GetPolicy(BackupPolicy p) => (p.GradeKeepCount, p.GradeMaxBytes);

    public List<BackupEntry> Inspect()
    {
        var list = new List<BackupEntry>();
        try
        {
            if (!Directory.Exists(GradeStore.DataDir)) return list;
            foreach (var f in Directory.GetFiles(GradeStore.DataDir, "grades.bak-*")
                                       .OrderBy(p => GradeBackupIndex(p))
                                       .ThenBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(f);
                list.Add(new BackupEntry
                {
                    Name = name,
                    Dir = f,
                    Time = File.GetLastWriteTime(f),
                    Reason = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                        ? "gzip 压缩滚动备份" : "明文滚动备份（旧格式）",
                    SizeBytes = new FileInfo(f).Length,
                    Protected = false,
                    Tag = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? "gzip" : "自动"
                });
            }
        }
        catch { }
        return list;
    }

    public static int GradeBackupIndex(string path)
    {
        var name = Path.GetFileName(path);
        var s = name.StartsWith("grades.bak-", StringComparison.OrdinalIgnoreCase)
            ? name["grades.bak-".Length..] : "999";
        if (s.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) s = s[..^3];
        return int.TryParse(s, out int n) ? n : 999;
    }

    public (int Deleted, long FreedBytes) Prune(int keepCount, long maxBytes, bool autoPrune)
    {
        if (!autoPrune) return (0, 0);
        var list = Inspect();                 // 按序号升序（1 最新，N 最旧）
        if (list.Count <= 1) return (0, 0);
        int deleted = 0; long freed = 0;
        int count = list.Count;
        long total = list.Sum(e => e.SizeBytes);
        foreach (var e in list)
        {
            if (count <= Math.Max(1, keepCount) && total <= maxBytes) break;
            try
            {
                long sz = e.SizeBytes;
                File.Delete(e.Dir);
                count--; total -= sz; deleted++; freed += sz;
            }
            catch { }
        }
        return (deleted, freed);
    }
}

/// <summary>
/// 通用目录式备份参与者，供未来独立插件快速接入（只需实例化并 <see cref="BackupRegistry.Register"/>）。
/// </summary>
public sealed class SimpleDirectoryBackupParticipant : IBackupParticipant
{
    readonly string _dir;
    readonly HashSet<string> _protected = new(StringComparer.OrdinalIgnoreCase);

    public SimpleDirectoryBackupParticipant(string ownerId, string displayName, string backupDir, string? description = null)
    {
        OwnerId = ownerId;
        DisplayName = displayName;
        _dir = backupDir;
        Description = description ?? "独立插件备份目录";
    }

    public string OwnerId { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public bool IsActive => true;
    public IReadOnlyCollection<string> ProtectedNames() => _protected;
    public (int KeepCount, long MaxBytes) GetPolicy(BackupPolicy p) => (p.SeatKeepCount, p.PerPluginMaxBytes);

    public List<BackupEntry> Inspect()
    {
        var list = new List<BackupEntry>();
        try
        {
            if (!Directory.Exists(_dir)) return list;
            foreach (var d in Directory.GetDirectories(_dir).OrderByDescending(x => Path.GetFileName(x), StringComparer.Ordinal))
            {
                var name = Path.GetFileName(d);
                list.Add(new BackupEntry
                {
                    Name = name, Dir = d, Time = Directory.GetLastWriteTime(d),
                    Reason = "插件自动存档",
                    SizeBytes = BackupPruner.DirectoryBytes(d),
                    Protected = BackupPruner.IsProtectedTag(d) || _protected.Contains(name),
                    Tag = "插件"
                });
            }
        }
        catch { }
        return list;
    }

    /// <summary>新增一份插件备份并登记（供插件安装 / 升级前自动存档调用）。</summary>
    public string BackupNow(string reason = "插件存档", bool protect = true)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string target = Path.Combine(_dir, name);
            Directory.CreateDirectory(target);
            var tags = new List<string> { "owner=" + OwnerId };
            if (protect) tags.Add("protected");
            BackupPruner.WriteTags(target, tags, reason);
            if (protect) _protected.Add(name);
            var (keep, max) = GetPolicy(Store.GetBackupPolicy());
            Prune(keep, max, true);
            return name;
        }
        catch { return ""; }
    }

    public (int Deleted, long FreedBytes) Prune(int keepCount, long maxBytes, bool autoPrune) =>
        BackupPruner.PruneDirectories(_dir, keepCount, maxBytes, _protected, 1, OwnerId, autoPrune);
}
