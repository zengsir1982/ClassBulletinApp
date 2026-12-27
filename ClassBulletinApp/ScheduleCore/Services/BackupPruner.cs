using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ScheduleCore.Services;

/// <summary>
/// 统一的备份容量治理：份数 + 总字节双上限、保护标记、陈旧 .tmp 清理。
/// <para>按 owner 隔离：核心 / 座位 / 成绩 / 未来插件各自独立轮转，互不误删。</para>
/// </summary>
public static class BackupPruner
{
    public const string TagsFile = "_tags.txt";

    static readonly string[] ProtectTags =
    {
        "protected", "manual", "restore-safety", "plugin-install", "import-safety"
    };

    /// <summary>目录内所有文件大小合计（含 _tags.txt / _manifest.txt）。</summary>
    public static long DirectoryBytes(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    /// <summary>读取 _tags.txt 里的标签集合（首行逗号分隔）。</summary>
    public static HashSet<string> ReadTags(string dir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var p = Path.Combine(dir, TagsFile);
            if (!File.Exists(p)) return set;
            var lines = File.ReadAllLines(p);
            if (lines.Length > 0)
                foreach (var t in lines[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    set.Add(t);
        }
        catch { }
        return set;
    }

    /// <summary>写入 _tags.txt：首行纯标签，第二行 owner=，后续为原因文本。</summary>
    public static void WriteTags(string dir, IEnumerable<string> tags, string reason = "")
    {
        try
        {
            Directory.CreateDirectory(dir);
            var all = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var owner = all.FirstOrDefault(t => t.StartsWith("owner=", StringComparison.OrdinalIgnoreCase)) ?? "";
            var clean = all.Where(t => !t.StartsWith("owner=", StringComparison.OrdinalIgnoreCase));
            var text = string.Join(",", clean) + "\r\n" + owner + "\r\n" + (reason ?? "");
            File.WriteAllText(Path.Combine(dir, TagsFile), text, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    public static bool IsProtectedTag(string dir) => ReadTags(dir).Overlaps(ProtectTags);

    /// <summary>读取备份清单里的 owner（默认 "core"）。</summary>
    public static string ReadOwner(string dir)
    {
        try
        {
            foreach (var name in new[] { "_manifest.txt", TagsFile })
            {
                var p = Path.Combine(dir, name);
                if (!File.Exists(p)) continue;
                foreach (var line in File.ReadAllLines(p))
                {
                    if (line.StartsWith("owner=", StringComparison.OrdinalIgnoreCase))
                        return line[6..].Trim();
                }
            }
        }
        catch { }
        return "core";
    }

    /// <summary>
    /// 按份数 + 总字节双上限清理旧自动快照。
    /// <paramref name="protectedNames"/> 支持目录名或完整路径；受保护份与最新 keepLatestAuto 份永不删除。
    /// 返回 (删除份数, 释放字节)。
    /// </summary>
    public static (int Deleted, long FreedBytes) PruneDirectories(
        string root, int keepCount, long maxBytes,
        IReadOnlyCollection<string>? protectedNames = null,
        int keepLatestAuto = 1, string owner = "core", bool autoPrune = true)
    {
        if (!autoPrune) return (0, 0);
        try
        {
            if (!Directory.Exists(root)) return (0, 0);
            var dirs = Directory.GetDirectories(root)
                                .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                                .ToList();
            if (dirs.Count <= 1) return (0, 0);

            var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (protectedNames != null)
            {
                foreach (var n in protectedNames)
                    if (!string.IsNullOrWhiteSpace(n)) protectedSet.Add(Path.GetFileName(n.Trim()));
            }
            foreach (var d in dirs)
                if (IsProtectedTag(d)) protectedSet.Add(Path.GetFileName(d));

            // 每类始终保留最新 1 份自动快照，避免某目录被清空后没有退路
            int keptAuto = 0;
            foreach (var d in dirs)
            {
                if (keptAuto >= keepLatestAuto) break;
                protectedSet.Add(Path.GetFileName(d));
                keptAuto++;
            }

            // 从旧到新评估删除
            var candidates = dirs.Where(d => !protectedSet.Contains(Path.GetFileName(d)))
                                 .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal)
                                 .ToList();
            int autoCount = candidates.Count;
            long total = dirs.Sum(DirectoryBytes);
            int deleted = 0;
            long freed = 0;

            foreach (var d in candidates)
            {
                if (autoCount <= Math.Max(0, keepCount) && total <= maxBytes) break;
                long sz = DirectoryBytes(d);
                try
                {
                    Directory.Delete(d, true);
                    autoCount--;
                    total -= sz;
                    deleted++;
                    freed += sz;
                }
                catch { /* 占用 / 权限：跳过，不中断清理 */ }
            }
            return (deleted, freed);
        }
        catch { return (0, 0); }
    }

    /// <summary>列出某备份根目录下所有目录的 (目录名, 体积, 是否受保护, owner)。</summary>
    public static List<(string Name, long Bytes, bool Protected, string Owner)> Inspect(string root)
    {
        var list = new List<(string, long, bool, string)>();
        try
        {
            if (!Directory.Exists(root)) return list;
            foreach (var d in Directory.GetDirectories(root).OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
                list.Add((Path.GetFileName(d), DirectoryBytes(d), IsProtectedTag(d), ReadOwner(d)));
        }
        catch { }
        return list;
    }

    /// <summary>启动清理超过 24h 的 *.tmp 残留；只扫显式声明的数据目录。</summary>
    public static int CleanStaleTmp(IEnumerable<string> roots, TimeSpan? olderThan = null)
    {
        var threshold = DateTime.UtcNow - (olderThan ?? TimeSpan.FromHours(24));
        int n = 0;
        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) < threshold)
                        {
                            File.Delete(f);
                            n++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return n;
    }
}
