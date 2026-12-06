using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 本机资料管理：文件副本放在 %APPDATA%\ClassBulletinApp\resources\ 下，索引放 resource_library.json。
/// <para>★ 纯本机。绝不写入 board/&lt;班级哈希&gt;/ 共享目录，也不接 BoardSyncService —— 这些文件可能含学生个人信息。</para>
/// <para>★ 路径安全是硬要求：索引里的相对路径和目录键都可能是手改过的，读之前必须规范化并确认仍在根目录内。</para>
/// </summary>
public static class ResourceLibraryService
{
    /// <summary>默认位置（旧版本一直用的位置）。</summary>
    public static string DefaultRoot => Path.Combine(Store.AppDir, "resources");

    /// <summary>
    /// 资料副本根目录。老师可在资料管理窗里改成自己的教学资料文件夹；
    /// 未设置或设置损坏时回默认位置，绝不因为一条坏配置打不开资料。
    /// </summary>
    public static string Root
    {
        get
        {
            try
            {
                string custom = (Store.LoadSettings().ResourceRootPath ?? "").Trim();
                if (custom.Length == 0) return DefaultRoot;
                return TryNormalizeRoot(custom, out string root, out _) ? root : DefaultRoot;
            }
            catch { return DefaultRoot; }
        }
    }

    private static readonly char[] Invalid = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>规范化并校验老师选的资料根目录。空值表示恢复默认位置。</summary>
    public static bool TryNormalizeRoot(string? raw, out string root, out string error)
    {
        root = "";
        error = "";
        string p = (raw ?? "").Trim().Trim('"');
        if (p.Length == 0) { root = DefaultRoot; return true; }
        try { p = Path.GetFullPath(p); }
        catch (Exception ex) { error = "路径无效：" + ex.Message; return false; }

        if (!Path.IsPathRooted(p)) { error = "请选择绝对路径。"; return false; }
        string trimmed = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? drive = Path.GetPathRoot(p)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || string.Equals(trimmed, drive, StringComparison.OrdinalIgnoreCase))
        {
            error = "不能把磁盘根目录直接作为资料文件夹。";
            return false;
        }
        if (IsUnder(p, AppContext.BaseDirectory))
        {
            error = "资料不要放在软件安装目录里：升级或卸载时容易被误删，请另选一个文件夹。";
            return false;
        }
        root = trimmed;
        return true;
    }

    /// <summary>
    /// 更换资料保存位置。只搬索引里登记过的文件，不碰目录里的其它内容；
    /// 目标必须为空，避免和老师原有的文件混在一起。
    /// </summary>
    public static bool ChangeRoot(ResourceLibrary lib, string? newRoot, out string error, out int moved)
    {
        error = "";
        moved = 0;
        if (!TryNormalizeRoot(newRoot, out string target, out error)) return false;

        string oldRoot = Root;
        if (SamePath(oldRoot, target)) return true;
        if (IsUnder(target, oldRoot) || IsUnder(oldRoot, target))
        {
            error = "新位置不能是当前资料目录的子目录或上级目录。";
            return false;
        }
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            error = "新文件夹里已经有文件，请选一个空文件夹。";
            return false;
        }

        try
        {
            Directory.CreateDirectory(target);
            var copied = new List<(string OldPath, string NewPath)>();
            foreach (var it in lib.Items ?? new List<ResourceItem>())
            {
                if (!IsSafeRelative(it.RelativePath)) continue;
                string oldPath = Path.Combine(oldRoot, it.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(oldPath)) continue;

                string newPath = Path.Combine(target, it.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string? dir = Path.GetDirectoryName(newPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(oldPath, newPath, false);
                copied.Add((oldPath, newPath));
                moved++;
            }

            var s = Store.LoadSettings();
            s.ResourceRootPath = SamePath(target, DefaultRoot) ? "" : target;
            Store.SaveSettings(s);

            // 设置写成功后才删旧文件；删不掉也只是留下重复副本，不影响索引。
            foreach (var (oldPath, _) in copied)
            {
                try { File.Delete(oldPath); } catch { /* 被占用就留着 */ }
            }
            TryRemoveEmptyDirs(oldRoot);
            return true;
        }
        catch (Exception ex)
        {
            error = "搬迁资料失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>删除本机资料副本。文件删不掉时保留索引，方便用户重试。</summary>
    public static bool DeleteCopy(ResourceLibrary lib, string id, out string error)
    {
        error = "";
        var it = lib.Items?.FirstOrDefault(x => x.Id == id);
        if (it == null) { error = "资料不存在。"; return false; }
        string p = FullPath(it);
        if (p.Length == 0) { error = "路径不安全，已拒绝删除。"; return false; }
        if (File.Exists(p))
        {
            try { File.Delete(p); }
            catch (Exception ex)
            {
                error = "副本删除失败（可能正被打开）：" + ex.Message;
                return false;
            }
        }
        lib.Items!.Remove(it);
        lib.UpdatedAt = DateTime.Now;
        TryRemoveEmptyDirs(Root);
        return true;
    }

    public static string ComputeSha256(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch { return ""; }
    }

    private static ResourceItem? FindDuplicate(ResourceLibrary lib, string sourceFile, string hash,
        string? folderKey = null)
    {
        long size = 0;
        try { size = new FileInfo(sourceFile).Length; } catch { }
        string name = Path.GetFileName(sourceFile);
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var x in lib.Items ?? new List<ResourceItem>())
        {
            // ★ 判重只在「同一个目标目录」里做：同一份模板放进两个单元 / 两个班是正常需求，
            //   以前按全库内容判重会把它们当成「已导入过」直接跳过 —— 用户看到的就是
            //   「目录都建好了，有些文件却没出现在列表里」。
            if (!string.IsNullOrWhiteSpace(folderKey)
                && !string.Equals(x.FolderKey, folderKey, StringComparison.OrdinalIgnoreCase)) continue;

            if (!string.IsNullOrWhiteSpace(x.Sha256))
            {
                if (string.Equals(x.Sha256, hash, StringComparison.OrdinalIgnoreCase)) return x;
                continue;
            }

            // 旧索引没有哈希：先按大小过滤，再对同名文件做一次内容比对。
            if (x.SizeBytes != size) continue;
            string p = FullPath(x);
            if (p.Length == 0) continue;
            if (!File.Exists(p))
            {
                if (string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) return x;
                continue;
            }
            if (!cache.TryGetValue(p, out string? oldHash))
            {
                oldHash = ComputeSha256(p);
                cache[p] = oldHash;
            }
            if (oldHash.Length > 0 && string.Equals(oldHash, hash, StringComparison.OrdinalIgnoreCase)) return x;
        }
        return null;
    }

    private static bool IsUnder(string path, string parent)
    {
        try
        {
            string p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            string q = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            return p.StartsWith(q, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void TryRemoveEmptyDirs(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(x => x.Length))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { /* 清理失败无关紧要 */ }
    }

    /// <summary>目录层级上限。够老师用到「学科|年级|学期|单元|章节|专题…」，又不会让手输的坏键无限长。</summary>
    public const int MaxFolderDepth = 16;

    /// <summary>
    /// 目录键（1 层以上）→ 安全路径段。任何 ".." / 路径符 / 非法字符一律拒绝。
    /// <para>1～2 层只是结构目录，不能放文件；第 3 层起才是可导入的完整目录。</para>
    /// </summary>
    public static bool TryFolderKey(string? folderKey, out string[] segments)
    {
        segments = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(folderKey)) return false;
        var parts = folderKey.Split('|');
        if (parts.Length < 1 || parts.Length > MaxFolderDepth) return false;
        var list = new List<string>();
        foreach (var raw in parts)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) continue;
            if (s == "." || s == ".." || s.IndexOfAny(Invalid) >= 0) return false;
            list.Add(s);
        }
        if (list.Count < 1 || list.Count > MaxFolderDepth) return false;
        segments = list.ToArray();
        return true;
    }

    /// <summary>能放文件的完整目录：至少有三级。老格式（3/4 级）照旧，更深的子目录也支持。</summary>
    public static bool TryFolderSegments(string? folderKey, out string[] segments)
        => TryFolderKey(folderKey, out segments) && segments.Length >= 3;

    // ---------------- 「本层可放资料」规则 ----------------
    //
    // 为什么要这一层：目录的分类其实是异构的 —— 教学资料天然是「科目|年级|学期|单元」，
    // 班主任工作只有「事项|时间」两层，综合资料一层就够。用统一的「至少 3 层」去卡，
    // 后两类就被迫造空壳目录；可如果完全不卡，同一层又会堆出十几个同义目录。
    // 折中：给每个目录一条「本层能不能直接放资料」的开关，默认 1–2 层不能、第 3 层起能放，
    // 谁需要谁在右键里勾一下。规则不向下继承，但新建子目录时会复制父目录的当前值当默认。

    /// <summary>默认从第几层起可以放资料。</summary>
    public const int DefaultFileDepth = 3;

    /// <summary>没设过例外时，按深度判断这一层能不能放资料。</summary>
    public static bool DefaultAllowsFiles(string? folderKey)
        => TryFolderKey(folderKey, out var seg) && seg.Length >= DefaultFileDepth;

    /// <summary>这一层能不能直接放资料。有例外听例外，没有例外按深度默认。</summary>
    public static bool AllowsFiles(ResourceLibrary lib, string? folderKey)
    {
        if (!TryFolderKey(folderKey, out var seg)) return false;
        string key = string.Join("|", seg);
        if (lib.FolderFileRules != null
            && lib.FolderFileRules.TryGetValue(key, out bool on)) return on;
        return seg.Length >= DefaultFileDepth;
    }

    /// <summary>这一层的规则是不是用户手动设过的（界面上用来区分「默认」和「我改过」）。</summary>
    public static bool HasFolderRule(ResourceLibrary lib, string? folderKey)
        => TryFolderKey(folderKey, out var seg)
           && lib.FolderFileRules != null
           && lib.FolderFileRules.ContainsKey(string.Join("|", seg));

    /// <summary>设置「本层可放资料」。与默认值相同时**删掉例外**，让存档保持干净。</summary>
    public static bool SetAllowsFiles(ResourceLibrary lib, string? folderKey, bool on, out string error)
    {
        error = "";
        if (!TryFolderKey(folderKey, out var seg))
        {
            error = "目录无效。";
            return false;
        }
        string key = string.Join("|", seg);
        lib.FolderFileRules ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (on == (seg.Length >= DefaultFileDepth)) lib.FolderFileRules.Remove(key);
        else lib.FolderFileRules[key] = on;
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>目录改名 / 移动后，把挂在旧键上的例外搬到新键（含全部子孙）。</summary>
    private static void RekeyFolderRules(ResourceLibrary lib, string from, string to)
    {
        if (lib.FolderFileRules == null || lib.FolderFileRules.Count == 0) return;
        string prefix = from + "|";
        var next = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in lib.FolderFileRules)
        {
            string k = kv.Key ?? "";
            if (string.Equals(k, from, StringComparison.OrdinalIgnoreCase)
                || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                k = to + k.Substring(from.Length);
            next[k] = kv.Value;
        }
        lib.FolderFileRules = next;
    }

    /// <summary>删目录后清掉它的例外（含子孙），免得日后同名目录继承到旧规则。</summary>
    private static void DropFolderRules(ResourceLibrary lib, string key)
    {
        if (lib.FolderFileRules == null || lib.FolderFileRules.Count == 0) return;
        string prefix = key + "|";
        foreach (var k in lib.FolderFileRules.Keys
                     .Where(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)
                              || (x ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
            lib.FolderFileRules.Remove(k);
    }

    public static string FolderPath(string folderKey)
    {
        if (!TryFolderKey(folderKey, out var seg)) return "";
        return Path.Combine(new[] { Root }.Concat(seg).ToArray());
    }

    /// <summary>确认相对路径仍在 resources 根内，防目录穿越。</summary>
    public static bool IsSafeRelative(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return false;
        string normalized = rel.Replace('/', Path.DirectorySeparatorChar);
        string full;
        try { full = Path.GetFullPath(Path.Combine(Root, normalized)); }
        catch { return false; }
        string root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar)
                      + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    public static string FullPath(ResourceItem item) => IsSafeRelative(item.RelativePath)
        ? Path.Combine(Root, item.RelativePath.Replace('/', Path.DirectorySeparatorChar)) : "";

    /// <summary>
    /// 把外部文件的副本导入到目录键下。重名自动加序号，不改源文件。
    /// 返回新增条数；每条失败原因写入 errors，界面逐条提示，不做"部分成功也报全成功"。
    /// </summary>
    public static int Import(ResourceLibrary lib, IEnumerable<string> sourceFiles, string folderKey,
        IEnumerable<string>? tags, string note, out List<string> errors, out List<string> skipped)
    {
        errors = new List<string>();
        skipped = new List<string>();
        lib.Items ??= new List<ResourceItem>();
        if (!TryFolderKey(folderKey, out var seg))
        {
            errors.Add("目录无效，请重新选一个目录。");
            return 0;
        }
        if (!AllowsFiles(lib, folderKey))
        {
            errors.Add("「" + string.Join(" / ", seg) + "」设成了「只放子目录」，不能直接放资料。"
                       + "在左侧右键它勾选「本层可放资料」，或者换一个能放资料的目录。");
            return 0;
        }

        string dir = Path.Combine(new[] { Root }.Concat(seg).ToArray());
        int added = 0;
        foreach (var src in sourceFiles ?? Array.Empty<string>())
        {
            try
            {
                if (!File.Exists(src)) { errors.Add(Path.GetFileName(src) + "：源文件不存在"); continue; }
                string name = Path.GetFileName(src);
                if (name.IndexOfAny(Invalid) >= 0) { errors.Add(name + "：文件名含非法字符"); continue; }

                string hash = ComputeSha256(src);
                var dup = FindDuplicate(lib, src, hash, folderKey);
                if (dup != null)
                {
                    skipped.Add(name + "（已导入为「" + dup.Name + "」）");
                    continue;
                }

                string target = Path.Combine(dir, name);
                int n = 1;
                while (File.Exists(target))
                {
                    string stem = Path.GetFileNameWithoutExtension(name);
                    string ext = Path.GetExtension(name);
                    target = Path.Combine(dir, stem + " (" + n++ + ")" + ext);
                }
                Directory.CreateDirectory(dir);
                File.Copy(src, target, false);

                string rel = string.Join("/", seg) + "/" + Path.GetFileName(target);
                lib.Items.Add(new ResourceItem
                {
                    Id = "res" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    Name = Path.GetFileName(target),
                    RelativePath = rel,
                    Ext = Path.GetExtension(target).TrimStart('.'),
                    SizeBytes = new FileInfo(target).Length,
                    FolderKey = folderKey,
                    Tags = (tags ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList(),
                    Note = note ?? "",
                    SourcePath = src,
                    Sha256 = hash,
                    ImportedAt = DateTime.Now
                });
                added++;
            }
            catch (Exception ex)
            {
                errors.Add(Path.GetFileName(src) + "：" + ex.Message);
            }
        }
        if (added > 0) lib.UpdatedAt = DateTime.Now;
        return added;
    }

    public static List<ResourceItem> Search(ResourceLibrary lib, string? keyword, string? folderKey = null)
    {
        string kw = (keyword ?? "").Trim();
        bool hasFolder = !string.IsNullOrWhiteSpace(folderKey);
        return (lib.Items ?? new List<ResourceItem>())
            .Where(x => !hasFolder || string.Equals(x.FolderKey, folderKey, StringComparison.OrdinalIgnoreCase))
            .Where(x => kw.Length == 0
                || x.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (x.Note ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (x.Tags ?? new List<string>()).Any(t => t.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0))
            .OrderByDescending(x => x.ImportedAt).ToList();
    }

    /// <summary>资料类型分组：按扩展名归堆，认不出的一律进 other。筛选用字符串键，坏值不会炸。</summary>
    public static class TypeKeys
    {
        public const string All = "all";
        public const string Doc = "doc";
        public const string Sheet = "sheet";
        public const string Slide = "slide";
        public const string Pdf = "pdf";
        public const string Image = "image";
        public const string Other = "other";

        public static string Of(ResourceItem? item)
        {
            string ext = (item?.Ext ?? "").Trim().TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "doc" or "docx" or "wps" or "rtf" or "txt" or "md" => Doc,
                "xls" or "xlsx" or "csv" or "et" => Sheet,
                "ppt" or "pptx" or "dps" => Slide,
                "pdf" => Pdf,
                "png" or "jpg" or "jpeg" or "gif" or "bmp" or "webp" => Image,
                _ => Other
            };
        }
    }

    /// <summary>排序键。坏值回退 newest，不抛异常。</summary>
    public static class SortKeys
    {
        public const string Newest = "newest";
        public const string Name = "name";
        public const string Size = "size";
        public const string Folder = "folder";

        public static string Normalize(string? key) => key switch
        {
            Name => Name,
            Size => Size,
            Folder => Folder,
            _ => Newest
        };
    }

    /// <summary>
    /// 目录键是不是 prefix 本身或它的子孙。按 <c>|</c> 分段比较 —— 只做 <c>StartsWith</c> 会让
    /// 「数学」把「数学试卷」也一起算进来，选中一个目录结果多出别的目录的资料。
    /// </summary>
    public static bool IsSameOrUnder(string? key, string? prefix)
    {
        string k = (key ?? "").Trim();
        string p = (prefix ?? "").Trim();
        if (p.Length == 0) return true;
        if (string.Equals(k, p, StringComparison.OrdinalIgnoreCase)) return true;
        return k.StartsWith(p + "|", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 列表查询：关键词 + 目录前缀 + 类型 + 最近天数，最后按 sortKey 排。
    /// <para>方向固定（新→旧 / 名称升序 / 大→小 / 目录升序），不做正反切换，少一个记不住的状态。</para>
    /// </summary>
    public static List<ResourceItem> Query(ResourceLibrary lib, string? keyword, string? folderPrefix,
        string? typeKey, string? sortKey, int withinDays = 0)
    {
        string kw = (keyword ?? "").Trim();
        string prefix = (folderPrefix ?? "").Trim();
        string type = string.IsNullOrWhiteSpace(typeKey) ? TypeKeys.All : typeKey;
        DateTime since = withinDays > 0 ? DateTime.Now.AddDays(-withinDays) : DateTime.MinValue;

        var q = (lib.Items ?? new List<ResourceItem>())
            .Where(x => IsSameOrUnder(x.FolderKey, prefix))
            .Where(x => type == TypeKeys.All || string.Equals(TypeKeys.Of(x), type, StringComparison.OrdinalIgnoreCase))
            .Where(x => since == DateTime.MinValue || x.ImportedAt >= since)
            .Where(x => kw.Length == 0
                || (x.Name ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (x.Note ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                || (x.Tags ?? new List<string>()).Any(t => (t ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0));

        return SortKeys.Normalize(sortKey) switch
        {
            SortKeys.Name => q.OrderBy(x => x.Name, StringComparer.CurrentCulture)
                                .ThenBy(x => x.FolderKey).ToList(),
            SortKeys.Size => q.OrderByDescending(x => x.SizeBytes)
                                .ThenBy(x => x.Name, StringComparer.CurrentCulture).ToList(),
            SortKeys.Folder => q.OrderBy(x => x.FolderKey, StringComparer.CurrentCulture)
                                .ThenBy(x => x.Name, StringComparer.CurrentCulture).ToList(),
            _ => q.OrderByDescending(x => x.ImportedAt)
                  .ThenBy(x => x.Name, StringComparer.CurrentCulture).ToList()
        };
    }

    // ---------------- 磁盘 ↔ 目录表：扫描 / 对齐 ----------------
    //
    // 为什么只做「扫描 + 人工确认」，不做实时双向：
    // 磁盘上只有路径、没有身份。在资源管理器里把「九年级」改成「初三」，从程序角度看就是
    // 「删掉一个目录 + 新建一个空目录」，没法确定是同一个；靠猜（同位置 / 同内容）猜错的话，
    // 目录顺序和「本层可放资料」就会挂到错误的地方，比不同步更糟。
    // 所以这里只负责算差异，合并交给用户勾；删除磁盘上的东西，永远只在「删目录」里显式发生。

    /// <summary>扫描磁盘，算出目录表 / 资料索引与真实文件夹的差异。★ 只读，绝不修改任何数据。</summary>
    public static ResourceSyncDiff ScanDisk(ResourceLibrary lib)
    {
        var diff = new ResourceSyncDiff();
        string root = Root;
        // 还没建过 resources 目录 = 全新用户，什么差异都不算
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return diff;

        var diskFolders = new List<string>();
        foreach (string dir in WalkDirectories(root))
        {
            string key = KeyOfRelative(Path.GetRelativePath(root, dir));
            if (key.Length > 0 && TryFolderKey(key, out _)) diskFolders.Add(key);
        }

        var known = new HashSet<string>(CollectFolderKeys(lib), StringComparer.OrdinalIgnoreCase);
        var onDisk = new HashSet<string>(diskFolders, StringComparer.OrdinalIgnoreCase);
        diff.NewFolders.AddRange(diskFolders.Where(k => !known.Contains(k))
            .OrderBy(x => x, StringComparer.CurrentCulture));
        diff.GoneFolders.AddRange(known.Where(k => !onDisk.Contains(k))
            .OrderBy(x => x, StringComparer.CurrentCulture));

        var indexed = new HashSet<string>(
            (lib.Items ?? new List<ResourceItem>())
                .Select(x => (x.RelativePath ?? "").Replace('\\', '/').Trim('/')),
            StringComparer.OrdinalIgnoreCase);
        foreach (string file in WalkFiles(root))
        {
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (indexed.Contains(rel)) continue;
            string name = Path.GetFileName(file);
            if (LooksLikeTempFile(name)) continue;
            diff.NewFiles.Add(file);
        }
        diff.NewFiles.Sort(StringComparer.CurrentCulture);

        foreach (var it in lib.Items ?? new List<ResourceItem>())
        {
            string p = FullPath(it);
            if (p.Length == 0 || !File.Exists(p)) diff.MissingFiles.Add(it);
        }
        return diff;
    }

    /// <summary>
    /// 逐层走子目录。★ 故意不用 <c>SearchOption.AllDirectories</c>：只要有一个子目录没权限，
    /// 那个 API 会整体抛异常，扫描就只剩一半结果（用户看到「明明有文件却没扫到」）。
    /// </summary>
    private static IEnumerable<string> WalkDirectories(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            string[] subs;
            try { subs = Directory.GetDirectories(cur); } catch { continue; }
            foreach (string s in subs)
            {
                yield return s;
                stack.Push(s);
            }
        }
    }

    /// <summary>同上：逐层走文件，某个目录读不了就跳过它，不影响其它目录。</summary>
    private static IEnumerable<string> WalkFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            string[] subs, files;
            try { subs = Directory.GetDirectories(cur); } catch { subs = Array.Empty<string>(); }
            try { files = Directory.GetFiles(cur); } catch { files = Array.Empty<string>(); }
            foreach (string f in files) yield return f;
            foreach (string s in subs) stack.Push(s);
        }
    }

    /// <summary>Office 临时锁文件、隐藏文件、没下完的下载：不该被当成「新资料」收编。</summary>
    private static bool LooksLikeTempFile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal))
            return true;
        return Path.GetExtension(name).ToLowerInvariant() is ".tmp" or ".part" or ".crdownload" or ".download";
    }

    /// <summary>相对路径 → 目录键（分隔符统一成 |）。落在根下的文件返回空串。</summary>
    private static string KeyOfRelative(string? relativePath)
        => string.Join("|", (relativePath ?? "")
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>把磁盘上多出来的目录登记进目录表。只登记目录，不动任何文件。</summary>
    public static int AdoptDiskFolders(ResourceLibrary lib, IEnumerable<string>? keys)
    {
        lib.Folders ??= new List<string>();
        int n = 0;
        foreach (string key in NormalizeFolderSet(keys))
        {
            if (lib.Folders.Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase))) continue;
            lib.Folders.Add(key);
            n++;
        }
        if (n > 0) lib.UpdatedAt = DateTime.Now;
        return n;
    }

    /// <summary>
    /// 把目录表里已经不在磁盘上的目录忘掉：只删表项和它的「本层可放资料」规则，
    /// <b>绝不动资料索引、更不动磁盘</b>（索引里对应的条目会以「副本丢失」出现在差异里，让用户自己决定）。
    /// </summary>
    public static int ForgetFolders(ResourceLibrary lib, IEnumerable<string>? keys)
    {
        int n = 0;
        foreach (string key in NormalizeFolderSet(keys))
        {
            if (lib.Folders != null && lib.Folders.RemoveAll(x =>
                    string.Equals(x, key, StringComparison.OrdinalIgnoreCase)) > 0) n++;
            DropFolderRules(lib, key);
        }
        if (n > 0) lib.UpdatedAt = DateTime.Now;
        return n;
    }

    /// <summary>
    /// 收编磁盘上多出来的文件：<b>只登记、不复制</b> —— 文件本来就已经躺在资料目录的正确位置上了，
    /// 再拷一份只会变成「同一份东西两份副本」。导入时间取文件的修改时间，标签留空可后补。
    /// <para>所在目录如果是「只装子目录」，会自动给它打开「本层可放资料」。</para>
    /// </summary>
    public static int AdoptDiskFiles(ResourceLibrary lib, IEnumerable<string>? files,
        out List<string> errors, out List<string> skipped)
    {
        errors = new List<string>();
        skipped = new List<string>();
        lib.Items ??= new List<ResourceItem>();
        string root = Root;
        var indexed = new HashSet<string>(
            lib.Items.Select(x => (x.RelativePath ?? "").Replace('\\', '/').Trim('/')),
            StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (string? f in (files ?? Array.Empty<string>()).OrderBy(x => x, StringComparer.CurrentCulture))
        {
            if (string.IsNullOrWhiteSpace(f) || !File.Exists(f)) { errors.Add((f ?? "（空）") + "：源文件已不在"); continue; }
            string name = Path.GetFileName(f!);
            string rel;
            try { rel = Path.GetRelativePath(root, f!); }
            catch { errors.Add(name + "：不在资料目录里，已跳过"); continue; }
            string key = KeyOfRelative(Path.GetDirectoryName(rel) ?? "");
            if (key.Length == 0 || !TryFolderKey(key, out _))
            {
                errors.Add(name + "：直接放在资料库根目录下，先放进某个目录再收编");
                continue;
            }
            string norm = rel.Replace('\\', '/');
            if (indexed.Contains(norm)) { skipped.Add(name + "（已经登记过）"); continue; }
            try
            {
                var fi = new FileInfo(f!);
                if (!AllowsFiles(lib, key)) SetAllowsFiles(lib, key, true, out _);
                lib.Items.Add(new ResourceItem
                {
                    Id = "res" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    Name = fi.Name,
                    RelativePath = norm,
                    Ext = fi.Extension.TrimStart('.'),
                    SizeBytes = fi.Length,
                    FolderKey = key,
                    Tags = new List<string>(),
                    Note = "",
                    SourcePath = "",
                    Sha256 = ComputeSha256(f!),
                    ImportedAt = fi.LastWriteTime
                });
                indexed.Add(norm);
                added++;
            }
            catch (Exception ex) { errors.Add(name + "：" + ex.Message); }
        }
        if (added > 0)
        {
            EnsureFolders(lib);
            lib.UpdatedAt = DateTime.Now;
        }
        return added;
    }

    // ---------------- 目录树：注册表 / 新建 / 删除 / 移动 / 排序 ----------------

    /// <summary>
    /// 目录全集：注册表在前的顺序 + 从资料索引补出来的祖先目录。
    /// <para>★ 必须先补祖先：老索引只有「学科|年级|学期|单元」，没有单独的中间节点记录，
    /// 不补齐的话目录树会缺层，右键也就没法在「学科 / 年级」那两级建子目录。</para>
    /// </summary>
    public static List<string> CollectFolderKeys(ResourceLibrary lib)
    {
        var list = new List<string>();
        void Add(string? key)
        {
            if (!TryFolderKey(key, out var seg)) return;
            for (int n = 1; n <= seg.Length; n++)
            {
                string prefix = string.Join("|", seg.Take(n));
                if (!list.Any(x => string.Equals(x, prefix, StringComparison.OrdinalIgnoreCase))) list.Add(prefix);
            }
        }
        foreach (var key in lib.Folders ?? new List<string>()) Add(key);
        foreach (var it in lib.Items ?? new List<ResourceItem>()) Add(it.FolderKey);
        return list;
    }

    /// <summary>把从索引反推出来的目录也写回注册表，老索引升级后就能记住顺序。</summary>
    public static bool EnsureFolders(ResourceLibrary lib)
    {
        lib.Folders ??= new List<string>();
        var all = CollectFolderKeys(lib);
        if (all.SequenceEqual(lib.Folders, StringComparer.OrdinalIgnoreCase)) return false;
        lib.Folders = all;
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>可放资料的目录键，按注册表顺序；供导入 / 移动对话框使用。
    /// <para>★ 判断走 <see cref="AllowsFiles"/>：既包括默认的第 3 层起，也包括用户手动开了
    /// 「本层可放资料」的第 1、2 层目录。</para></summary>
    public static List<string> FolderKeys(ResourceLibrary lib)
        => CollectFolderKeys(lib).Where(k => AllowsFiles(lib, k)).ToList();

    /// <summary>在指定目录下新建一层子目录，同时把空目录建在磁盘上（下次打开还在）。
    /// parentKey 传 null 表示建顶级目录（例如给「数学」再添一个同级学科）。</summary>
    public static bool CreateSubfolder(ResourceLibrary lib, string? parentKey, string? name,
        out string newKey, out string error)
    {
        newKey = "";
        error = "";
        var parent = Array.Empty<string>();
        if (parentKey != null && !TryFolderKey(parentKey, out parent))
        {
            error = "父目录无效。";
            return false;
        }
        string child = (name ?? "").Trim();
        if (child.Length == 0) { error = "请填写子目录名。"; return false; }
        newKey = parent.Length == 0 ? child : string.Join("|", parent) + "|" + child;
        if (!TryFolderKey(newKey, out _))
        {
            error = "目录名不能含 \\ / : * ? \" < > |，也不能是 . 或 ..";
            return false;
        }
        string candidate = newKey;
        if (CollectFolderKeys(lib).Any(x => string.Equals(x, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            error = "这层已经有同名目录了。";
            return false;
        }
        try { Directory.CreateDirectory(FolderPath(newKey)); }
        catch (Exception ex) { error = "建目录失败：" + ex.Message; return false; }

        lib.Folders ??= new List<string>();
        lib.Folders.Add(newKey);
        // 新建的子目录默认跟父目录同档：父目录「本层可放资料」开着，子目录也开着，
        // 免得在「综合资料」下面每建一层都要再勾一次；不想要就单独关掉。
        if (parent.Length > 0 && AllowsFiles(lib, string.Join("|", parent)))
            SetAllowsFiles(lib, newKey, true, out _);
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>
    /// 目录改名：只改这一层的名字，里面的资料和子目录原地不动。
    /// 磁盘目录、注册表、资料索引键、相对路径一起重写；磁盘上目录不存在时只改索引。
    /// </summary>
    public static bool RenameFolder(ResourceLibrary lib, string? key, string? newName,
        out string newKey, out string error)
    {
        newKey = "";
        error = "";
        if (!TryFolderKey(key, out var seg))
        {
            error = "目录无效。";
            return false;
        }
        string name = (newName ?? "").Trim();
        if (name.Length == 0) { error = "请填写新目录名。"; return false; }
        string from = string.Join("|", seg);
        var parentSeg = seg.Take(seg.Length - 1).ToArray();
        newKey = parentSeg.Length == 0 ? name : string.Join("|", parentSeg) + "|" + name;
        if (!TryFolderKey(newKey, out var newSeg))
        {
            error = "目录名不能含 \\ / : * ? \" < > |，也不能是 . 或 ..";
            return false;
        }
        if (string.Equals(newKey, from, StringComparison.OrdinalIgnoreCase)) return true; // 名字没变
        string target = newKey;   // out 参数不能进 lambda，拷给局部变量再用
        if (CollectFolderKeys(lib).Any(x => string.Equals(x, target, StringComparison.OrdinalIgnoreCase)))
        {
            error = "这层已经有同名目录了。";
            return false;
        }

        string fromPath = FolderPath(from);
        if (Directory.Exists(fromPath))
        {
            try { Directory.Move(fromPath, FolderPath(newKey)); }
            catch (Exception ex) { error = "改名失败：" + ex.Message; return false; }
        }

        string fromPrefix = from + "|";
        foreach (var it in lib.Items ?? new List<ResourceItem>())
        {
            bool self = string.Equals(it.FolderKey, from, StringComparison.OrdinalIgnoreCase);
            bool child = (it.FolderKey ?? "").StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase);
            if (!self && !child) continue;
            if (TryFolderKey(it.FolderKey, out var itSeg))
            {
                string[] next = newSeg.Concat(itSeg.Skip(seg.Length)).ToArray();
                it.FolderKey = string.Join("|", next);
                string relPrefix = string.Join("/", seg) + "/";
                if (!string.IsNullOrEmpty(it.RelativePath) && it.RelativePath.StartsWith(relPrefix, StringComparison.Ordinal))
                    it.RelativePath = string.Join("/", next) + "/" + it.RelativePath.Substring(relPrefix.Length);
            }
            else it.FolderKey = newKey;
        }

        var folders = new List<string>();
        foreach (var f in lib.Folders ?? new List<string>())
        {
            string next = string.Equals(f, from, StringComparison.OrdinalIgnoreCase) || f.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase)
                ? newKey + f.Substring(from.Length)
                : f;
            if (!folders.Any(x => string.Equals(x, next, StringComparison.OrdinalIgnoreCase))) folders.Add(next);
        }
        lib.Folders = folders;
        RekeyFolderRules(lib, from, newKey);
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>删目录前先看里面有多少东西：UI 拿它写提示、决定要不要拦下来。</summary>
    public static void CountFolderContents(ResourceLibrary lib, string? key, out int fileCount, out int childCount)
    {
        fileCount = 0;
        childCount = 0;
        if (!TryFolderKey(key, out var seg)) return;
        string full = string.Join("|", seg);
        string prefix = full + "|";
        fileCount = (lib.Items ?? new List<ResourceItem>()).Count(x =>
            string.Equals(x.FolderKey, full, StringComparison.OrdinalIgnoreCase)
            || (x.FolderKey ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        childCount = CollectFolderKeys(lib).Count(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 删目录。<paramref name="removeEmptyChildren"/>=true 时允许把这层下面<b>只有空子目录</b>的整棵树一起删
    /// （老师习惯先把「科目 / 年级 / 学期」的骨架搭起来，改主意时一层层删太折磨）。
    /// <para>★ 只要子树里有任何一个文件 —— 索引里的，或者磁盘上没登记的文件 —— 一律拦住：
    /// 删目录绝不能顺手带走资料。</para>
    /// </summary>
    public static bool DeleteFolder(ResourceLibrary lib, string? key, out string error,
        out int fileCount, out int childCount, bool removeEmptyChildren = false)
    {
        error = "";
        if (!TryFolderKey(key, out var seg))
        {
            fileCount = 0;
            childCount = 0;
            error = "目录无效。";
            return false;
        }
        string full = string.Join("|", seg);
        string keyPrefix = full + "|";
        CountFolderContents(lib, full, out fileCount, out childCount);
        if (fileCount > 0)
        {
            error = "目录里还有 " + fileCount + " 份资料（含子目录里的），请先把资料移走或删掉。";
            return false;
        }
        if (childCount > 0 && !removeEmptyChildren)
        {
            error = "目录里还有 " + childCount + " 个子目录，请先移走再删除。";
            return false;
        }
        string path = FolderPath(full);
        if (Directory.Exists(path))
        {
            // 磁盘上可能还有没登记进索引的文件，删之前必须自己看一眼
            List<string> strayFiles;
            try { strayFiles = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Take(6).ToList(); }
            catch (Exception ex) { error = "读目录失败，先不删：" + ex.Message; return false; }
            if (strayFiles.Count > 0)
            {
                error = "磁盘上这个目录里还有没登记进资料库的文件，为了不误删，请自己先检查一下：\n"
                        + string.Join("\n", strayFiles.Select(Path.GetFileName));
                return false;
            }
        }
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, removeEmptyChildren && childCount > 0);
        }
        catch (Exception ex) { error = "删除目录失败：" + ex.Message; return false; }

        // 注册表、例外规则、后代节点一起清掉
        lib.Folders?.RemoveAll(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase)
                                    || (x ?? "").StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase));
        DropFolderRules(lib, full);
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>
    /// 批量删目录：浅的先生（父目录删掉后，选中的子目录自然也一起没了，不算失败）。
    /// <para>返回真正删掉的个数；<paramref name="blocked"/> 里是「因为里面还有资料」被拦下的目录及原因。</para>
    /// </summary>
    public static int DeleteFolders(ResourceLibrary lib, IEnumerable<string> keys,
        out List<string> blocked)
    {
        blocked = new List<string>();
        int done = 0;
        foreach (string key in NormalizeFolderSet(keys))
        {
            // 父目录已经把它带走了：不再报错，安静跳过
            if (!CollectFolderKeys(lib).Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase))) continue;
            if (DeleteFolder(lib, key, out string error, out _, out _, removeEmptyChildren: true)) done++;
            else blocked.Add(FolderLabel(key) + "：" + error);
        }
        return done;
    }

    /// <summary>
    /// 批量移动目录到同一个父目录下。<paramref name="targetParentKey"/> 传空 = 全部提升到资料库根下。
    /// <para>返回搬成功的个数；失败原因（目标在它自己下面、同名冲突、文件被占用）逐条写进 errors。</para>
    /// </summary>
    public static int MoveFolders(ResourceLibrary lib, IEnumerable<string> keys, string? targetParentKey,
        out int movedFiles, out List<string> errors)
    {
        errors = new List<string>();
        movedFiles = 0;
        int done = 0;
        string parent = (targetParentKey ?? "").Trim();
        foreach (string key in NormalizeFolderSet(keys))
        {
            if (string.Equals(ParentKeyOf(key), parent, StringComparison.OrdinalIgnoreCase)) continue;  // 已经在那儿了
            if (parent.Length > 0
                && (string.Equals(key, parent, StringComparison.OrdinalIgnoreCase)
                    || parent.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add(FolderLabel(key) + "：不能移到它自己或它的子目录里");
                continue;
            }
            if (MoveFolder(lib, key, parent.Length == 0 ? null : parent, out string error, out int moved))
            {
                done++;
                movedFiles += moved;
            }
            else errors.Add(FolderLabel(key) + "：" + (string.IsNullOrWhiteSpace(error) ? "没搬动" : error));
        }
        return done;
    }

    /// <summary>去重 + 按层数从浅到深排序（删父目录、搬父目录都要先处理浅的那层）。</summary>
    private static List<string> NormalizeFolderSet(IEnumerable<string>? keys)
    {
        var list = new List<string>();
        foreach (string k in keys ?? Array.Empty<string>())
        {
            if (!TryFolderKey(k, out var seg)) continue;
            string full = string.Join("|", seg);
            if (!list.Any(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase))) list.Add(full);
        }
        return list.OrderBy(x => x.Count(c => c == '|')).ThenBy(x => x, StringComparer.CurrentCulture).ToList();
    }

    private static string? ParentKeyOf(string key)
    {
        int p = (key ?? "").LastIndexOf('|');
        return p < 0 ? "" : key[..p];
    }

    private static string FolderLabel(string key) => "「" + (key ?? "").Replace("|", " / ") + "」";

    /// <summary>
    /// 把整个子目录（含其下所有层）搬到另一个父目录下：物理副本、索引键、相对路径一起改。
    /// <para>不能搬进自己 / 自己的子孙里，目标下也不能已有同名目录 —— 这两条是防误操作的关键。</para>
    /// </summary>
    public static bool MoveFolder(ResourceLibrary lib, string? fromKey, string? toParentKey,
        out string error, out int movedFiles)
    {
        error = "";
        movedFiles = 0;
        if (!TryFolderKey(fromKey, out var fromSeg))
        {
            error = "源目录无效。";
            return false;
        }
        // ★ 目标父目录留空 = 搬到资料库根下，也就是「把这个子目录提升成一个顶层目录」。
        var parentSeg = Array.Empty<string>();
        if (!string.IsNullOrWhiteSpace(toParentKey) && !TryFolderKey(toParentKey, out parentSeg))
        {
            error = "目标目录无效。";
            return false;
        }
        string from = string.Join("|", fromSeg);
        string last = fromSeg[^1];
        string to = parentSeg.Length == 0 ? last : string.Join("|", parentSeg) + "|" + last;
        if (!TryFolderKey(to, out var toSeg))
        {
            error = "移动后层级太深或目录名不合法。";
            return false;
        }
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            error = "目录已经在那里了。";
            return false;
        }
        if (to.StartsWith(from + "|", StringComparison.OrdinalIgnoreCase))
        {
            error = "不能把目录移到它自己的子目录里。";
            return false;
        }
        if (CollectFolderKeys(lib).Any(x => string.Equals(x, to, StringComparison.OrdinalIgnoreCase)))
        {
            error = "目标父目录下已经有同名目录；请先改名或换一个父目录。";
            return false;
        }

        string fromPrefix = from + "|";
        var affected = (lib.Items ?? new List<ResourceItem>()).Where(x =>
            string.Equals(x.FolderKey, from, StringComparison.OrdinalIgnoreCase)
            || (x.FolderKey ?? "").StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var failures = new List<string>();

        foreach (var it in affected)
        {
            string src = FullPath(it);
            if (src.Length == 0 || !File.Exists(src)) { failures.Add(it.Name + "：副本不存在，索引先没动"); continue; }
            if (!TryFolderKey(it.FolderKey, out var oldSeg) || oldSeg.Length < fromSeg.Length)
            { failures.Add(it.Name + "：目录键对不上"); continue; }

            string[] newSeg = toSeg.Concat(oldSeg.Skip(fromSeg.Length)).ToArray();
            string dir = Path.Combine(new[] { Root }.Concat(newSeg).ToArray());
            string newFolderKey = string.Join("|", newSeg);
            try
            {
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, Path.GetFileName(src));
                int n = 1;
                while (File.Exists(target))
                {
                    string stem = Path.GetFileNameWithoutExtension(it.Name);
                    target = Path.Combine(dir, stem + " (" + n++ + ")" + Path.GetExtension(it.Name));
                }
                MoveFile(src, target);
                it.Name = Path.GetFileName(target);
                it.FolderKey = newFolderKey;
                it.RelativePath = string.Join("/", newSeg) + "/" + it.Name;
                movedFiles++;
            }
            catch (Exception ex) { failures.Add(it.Name + "：" + ex.Message); }
        }

        // 空目录（注册表里的子节点）也要跟着搬家：先建新目录，再重写注册表，最后清掉搬空的旧目录。
        var newFolders = new List<string>();
        foreach (var key in lib.Folders ?? new List<string>())
        {
            string next = key;
            if (string.Equals(key, from, StringComparison.OrdinalIgnoreCase)
                || key.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string suffix = key.Length > from.Length ? key.Substring(from.Length).TrimStart('|') : "";
                next = suffix.Length == 0 ? to : to + "|" + suffix;
                if (TryFolderKey(next, out _)) Directory.CreateDirectory(FolderPath(next));
            }
            if (!newFolders.Any(x => string.Equals(x, next, StringComparison.OrdinalIgnoreCase))) newFolders.Add(next);
        }
        lib.Folders = newFolders;
        RekeyFolderRules(lib, from, to);
        TryDeleteOldTree(from);

        lib.UpdatedAt = DateTime.Now;
        if (failures.Count > 0)
            error = "已搬 " + movedFiles + " 份，有 " + failures.Count + " 份没搬成：" + string.Join("；", failures.Take(3));
        return failures.Count == 0 || movedFiles > 0;
    }

    private static void TryDeleteIfEmpty(string path)
    {
        try { if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path); }
        catch { }
    }

    /// <summary>从最深一层往上删这次搬空的旧目录，删不掉就留着（不影响索引）。</summary>
    private static void TryDeleteOldTree(string folderKey)
    {
        if (!TryFolderKey(folderKey, out var seg)) return;
        string path = FolderPath(folderKey);
        try
        {
            if (Directory.Exists(path))
                foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                             .OrderByDescending(x => x.Length))
                    TryDeleteIfEmpty(dir);
            TryDeleteIfEmpty(path);
        }
        catch { }
    }

    // ---------------- 顶层目录：集中管理 / 合并 ----------------
    //
    // 顶层目录 = 资料库最外面那一层大类（教学资料 / 班会材料 / 综合资料）。
    // 老师的分法往往一开始没想清楚：先建五六个，用一阵发现有两个其实是同一类，于是要「合并」。
    // 这里给三件东西：
    //   ① 一份「建议 4–8 个」的软提示 —— 只提示，永远不拦；
    //   ② 有内容就删不掉的守卫（资料不能顺手带走）；
    //   ③ 合并：把源目录整棵树并进目标目录的同一层，子目录同名就并进同一个。

    /// <summary>顶层目录个数的建议下限。</summary>
    public const int TopFolderSoftMin = 4;

    /// <summary>顶层目录个数的建议上限（软上限：超了只提示，不禁止新建）。</summary>
    public const int TopFolderSoftMax = 8;

    /// <summary>一个顶层目录的概况，供「管理顶层目录」窗口列表用。</summary>
    public sealed class TopFolderInfo
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>含所有子目录里的资料份数。</summary>
        public int FileCount { get; set; }
        /// <summary>子孙目录个数（不含自己）。</summary>
        public int ChildCount { get; set; }
        /// <summary>这一层能不能直接放资料（已经把默认规则算进去）。</summary>
        public bool AllowsFiles { get; set; }
        /// <summary>规则是用户手动设过的，而不是按深度默认来的。</summary>
        public bool HasExplicitRule { get; set; }
    }

    /// <summary>合并两个顶层目录的结果。</summary>
    public sealed class MergeTopFolderResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        /// <summary>真正搬过去的资料份数。</summary>
        public int MovedFiles { get; set; }
        /// <summary>因为目标里已有同名文件、自动加了序号的份数。</summary>
        public int Renamed { get; set; }
        /// <summary>并进去的子目录个数。</summary>
        public int Folders { get; set; }
        /// <summary>目标层原来是「只装子目录」，因为并进来的资料就在这一层，自动打开了「本层可放资料」。</summary>
        public bool OpenedRule { get; set; }
        /// <summary>没搬成的、或者只挪了登记的，逐条说清楚。</summary>
        public List<string> Warnings { get; set; } = new();
    }

    /// <summary>按目录表顺序列出所有顶层目录，带资料 / 子目录计数和当前规则。</summary>
    public static List<TopFolderInfo> TopFolders(ResourceLibrary lib)
    {
        var list = new List<TopFolderInfo>();
        foreach (string key in CollectFolderKeys(lib))
        {
            if (key.Contains('|')) continue;                      // 只看最外面那一层
            CountFolderContents(lib, key, out int files, out int children);
            list.Add(new TopFolderInfo
            {
                Key = key,
                Name = key,
                FileCount = files,
                ChildCount = children,
                AllowsFiles = AllowsFiles(lib, key),
                HasExplicitRule = HasFolderRule(lib, key)
            });
        }
        return list;
    }

    /// <summary>数量提示文案。<c>Warn</c>=true 表示偏多（软上限，只提醒不拦）。</summary>
    public static (string Text, bool Warn) TopFolderAdvice(int count)
    {
        if (count > TopFolderSoftMax)
            return ("共 " + count + " 个顶层目录，偏多了（建议 " + TopFolderSoftMin + "–" + TopFolderSoftMax
                    + " 个）：内容少的可以合并到一起。", true);
        if (count < TopFolderSoftMin)
            return ("共 " + count + " 个顶层目录，偏少（建议 " + TopFolderSoftMin + "–" + TopFolderSoftMax
                    + " 个）：大类可以再分一分。", false);
        return ("共 " + count + " 个顶层目录，正合适（建议 " + TopFolderSoftMin + "–" + TopFolderSoftMax + " 个）。", false);
    }

    /// <summary>
    /// 顶层目录能不能直接删。<para>★ <b>有资料就一律不行</b>（含子目录里的），只给两条出路：合并到别处，或者到目录树里逐份处理。
    /// 只剩空子目录时返回 true，调用方要再确认一次「空子目录也会一起删」。</para>
    /// </summary>
    public static bool CanDeleteTopFolder(ResourceLibrary lib, string? key,
        out string reason, out int fileCount, out int childCount)
    {
        reason = "";
        fileCount = 0;
        childCount = 0;
        if (!TryFolderKey(key, out var seg) || seg.Length != 1)
        {
            reason = "只能删顶层目录。";
            return false;
        }
        string name = seg[0];
        CountFolderContents(lib, name, out fileCount, out childCount);
        if (fileCount > 0)
        {
            reason = "「" + name + "」里还有 " + fileCount + " 份资料"
                     + (childCount > 0 ? "、" + childCount + " 个子目录" : "")
                     + "，不能直接删。\n可以①把它合并到别的顶层目录，②或者到目录树里逐份删 / 移。";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 把 <paramref name="fromKey"/> 整个合并进 <paramref name="intoKey"/>（两个都必须是顶层目录）。
    /// <para>语义是「并成一层」，不是「塞进去当子目录」：</para>
    /// <list type="bullet">
    /// <item>源目录<b>直接</b>放着的资料 → 进目标目录这一层；</item>
    /// <item>源的子目录 → 挂到目标下同一位置，目标里已有同名子目录就并进那一个（这正是合并的本意）；</item>
    /// <item>同名文件自动加 (1)(2)，一份不丢；</item>
    /// <item>规则跟着走；目标是「只装子目录」而现在这一层有了资料 → 自动勾上「本层可放资料」并如实告诉用户。</item>
    /// </list>
    /// <para>源目录最后从目录表里消失，磁盘上搬空的目录顺手清掉（删不掉就留着，不影响索引）。</para>
    /// </summary>
    public static MergeTopFolderResult MergeTopFolder(ResourceLibrary lib, string? fromKey, string? intoKey)
    {
        var r = new MergeTopFolderResult();
        if (!TryFolderKey(fromKey, out var fSeg) || fSeg.Length != 1) { r.Error = "只能合并顶层目录。"; return r; }
        if (!TryFolderKey(intoKey, out var tSeg) || tSeg.Length != 1) { r.Error = "只能合并到另一个顶层目录。"; return r; }
        string from = fSeg[0];
        string into = tSeg[0];
        if (string.Equals(from, into, StringComparison.OrdinalIgnoreCase)) { r.Error = "选的是同一个目录。"; return r; }

        var known = CollectFolderKeys(lib);
        if (!known.Any(x => string.Equals(x, from, StringComparison.OrdinalIgnoreCase)))
        { r.Error = "要合并的目录已经不存在了。"; return r; }
        if (!known.Any(x => string.Equals(x, into, StringComparison.OrdinalIgnoreCase)))
        { r.Error = "目标目录已经不存在了。"; return r; }

        bool intoAllowedBefore = AllowsFiles(lib, into);
        string fromPrefix = from + "|";
        var items = (lib.Items ?? new List<ResourceItem>()).Where(x =>
            string.Equals(x.FolderKey, from, StringComparison.OrdinalIgnoreCase)
            || (x.FolderKey ?? "").StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        int directFiles = items.Count(x => string.Equals(x.FolderKey, from, StringComparison.OrdinalIgnoreCase));

        // ① 资料：物理搬 + 索引改键 + 相对路径重写
        foreach (var it in items)
        {
            if (!TryFolderKey(it.FolderKey, out var oldSeg)) continue;
            var newSeg = new[] { into }.Concat(oldSeg.Skip(1)).ToArray();
            string newKey = string.Join("|", newSeg);
            string name = string.IsNullOrWhiteSpace(it.Name) ? "" : it.Name;
            string src = FullPath(it);
            if (src.Length == 0 || !File.Exists(src))
            {
                // 副本不在了（网盘没同步 / 被人手工删了）：登记也跟着走，别留在已经没了的目录上
                it.FolderKey = newKey;
                if (!string.IsNullOrEmpty(it.RelativePath) && name.Length > 0)
                    it.RelativePath = string.Join("/", newSeg) + "/" + name;
                r.Warnings.Add((name.Length > 0 ? name : newKey) + "：副本没找到，只把登记挪了过来");
                continue;
            }
            try
            {
                string dir = Path.Combine(new[] { Root }.Concat(newSeg).ToArray());
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, name);
                if (File.Exists(target))
                {
                    string stem = Path.GetFileNameWithoutExtension(name);
                    string ext = Path.GetExtension(name);
                    int n = 1;
                    do { target = Path.Combine(dir, stem + " (" + n++ + ")" + ext); } while (File.Exists(target));
                    r.Renamed++;
                }
                MoveFile(src, target);
                it.Name = Path.GetFileName(target);
                it.FolderKey = newKey;
                it.RelativePath = string.Join("/", newSeg) + "/" + it.Name;
                r.MovedFiles++;
            }
            catch (Exception ex) { r.Warnings.Add(name + "：" + ex.Message); }
        }

        // ② 目录表：源子树整体改挂到目标下；目标侧已有同名目录就并进那一个
        var folders = new List<string>();
        foreach (string key in lib.Folders ?? new List<string>())
        {
            bool inside = string.Equals(key, from, StringComparison.OrdinalIgnoreCase)
                          || key.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase);
            string next = key;
            if (inside)
            {
                string suffix = key.Length > from.Length ? key.Substring(from.Length).TrimStart('|') : "";
                next = suffix.Length == 0 ? into : into + "|" + suffix;
                if (suffix.Length > 0)
                {
                    try { Directory.CreateDirectory(FolderPath(next)); } catch { }
                    r.Folders++;
                }
            }
            if (!folders.Any(x => string.Equals(x, next, StringComparison.OrdinalIgnoreCase))) folders.Add(next);
        }
        lib.Folders = folders;

        // ③ 规则跟着走；两边同一层都有规则时取「或」——合并后这一层原来能放的照放，新并进来的也要能放
        if (lib.FolderFileRules != null && lib.FolderFileRules.Count > 0)
        {
            var nextRules = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in lib.FolderFileRules)
            {
                string k = kv.Key ?? "";
                bool inside = string.Equals(k, from, StringComparison.OrdinalIgnoreCase)
                              || k.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase);
                string nk = k;
                if (inside)
                {
                    string suffix = k.Length > from.Length ? k.Substring(from.Length).TrimStart('|') : "";
                    nk = suffix.Length == 0 ? into : into + "|" + suffix;
                }
                if (nextRules.TryGetValue(nk, out bool had)) nextRules[nk] = had || kv.Value;
                else nextRules[nk] = kv.Value;
            }
            lib.FolderFileRules = nextRules;
        }

        // ④ 目标层原来「只装子目录」，但源目录直接放着的资料现在就在这一层 —— 必须放开，且明说
        r.OpenedRule = directFiles > 0 && !intoAllowedBefore;
        if (r.OpenedRule) SetAllowsFiles(lib, into, true, out _);

        lib.UpdatedAt = DateTime.Now;
        TryDeleteOldTree(from);
        r.Ok = true;
        return r;
    }


    /// <summary>
    /// 同级拖动排序：把移动节点连同它的整棵子树搬到目标前 / 后。
    /// <para>跨父级的拖动由 <see cref="MoveFolder"/> 负责，这里只改顺序、不碰磁盘。</para>
    /// </summary>
    public static List<string> ReorderFolderKeys(IEnumerable<string>? keys, string movingKey, string? targetKey, bool after)
    {
        var list = (keys ?? Array.Empty<string>()).ToList();
        if (!TryFolderKey(movingKey, out var mv)) return list;
        string moving = string.Join("|", mv);
        if (!list.Any(x => string.Equals(x, moving, StringComparison.OrdinalIgnoreCase))) return list;

        string? target = null;
        if (targetKey != null && TryFolderKey(targetKey, out var tv))
            target = string.Join("|", tv);

        static string? ParentOf(string key)
        {
            int p = key.LastIndexOf('|');
            return p < 0 ? null : key[..p];
        }
        string? movingParent = ParentOf(moving);
        if (target != null && !string.Equals(ParentOf(target), movingParent, StringComparison.OrdinalIgnoreCase))
            return list;   // 不是同级，交给 MoveFolder

        var subtree = list.Where(x => string.Equals(x, moving, StringComparison.OrdinalIgnoreCase)
            || x.StartsWith(moving + "|", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in subtree) list.RemoveAll(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));

        if (target == null) list.AddRange(subtree);
        else
        {
            int idx = list.FindIndex(x => string.Equals(x, target, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = list.Count;
            list.InsertRange(after ? idx + 1 : idx, subtree);
        }
        return list;
    }

    public static void Open(ResourceItem item)
    {
        string p = FullPath(item);
        if (p.Length == 0 || !File.Exists(p)) throw new FileNotFoundException("文件不存在或路径不安全", item.Name);
        Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
    }

    public static void OpenFolder(ResourceItem item)
    {
        string p = FullPath(item);
        if (p.Length == 0) throw new InvalidOperationException("路径不安全");
        string dir = Path.GetDirectoryName(p) ?? Root;
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
        Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = "\"" + dir + "\"", UseShellExecute = true });
    }

    /// <summary>
    /// 按目录键在资源管理器里打开对应文件夹。目录只在注册表里、磁盘上还没建过时先建出来
    /// —— 老师想往外拷东西，不能因为「这个空目录还没落盘」就打不开。
    /// </summary>
    public static void OpenFolderByKey(string? folderKey)
    {
        if (!TryFolderKey(folderKey, out _)) throw new InvalidOperationException("目录无效");
        string dir = FolderPath(folderKey);
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = "\"" + dir + "\"", UseShellExecute = true });
    }

    /// <summary>
    /// 从索引移除一条。★ 默认不删物理文件 —— 误点「移出索引」不该丢文件；
    /// 只有调用方明确传入 alsoDeleteFile=true（二次确认后）才删除副本。
    /// </summary>
    public static bool RemoveIndex(ResourceLibrary lib, string id, bool alsoDeleteFile = false)
    {
        var it = lib.Items?.FirstOrDefault(x => x.Id == id);
        if (it == null) return false;
        if (alsoDeleteFile)
        {
            string p = FullPath(it);
            if (p.Length > 0 && File.Exists(p))
                try { File.Delete(p); } catch { /* 文件被占用不影响索引移除 */ }
        }
        lib.Items!.Remove(it);
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>
    /// 批量移动目录：物理文件搬到新目录，索引里的相对路径与目录键一起改。
    /// <para>· 目标目录里已有同名文件时自动加序号，不覆盖；</para>
    /// <para>· 单条失败（文件被占用 / 文件不存在）不影响其它条目，原因写进 errors。</para>
    /// </summary>
    public static int MoveToFolder(ResourceLibrary lib, IEnumerable<string> ids, string newFolderKey,
        out List<string> errors)
    {
        errors = new List<string>();
        if (!TryFolderKey(newFolderKey, out var seg))
        {
            errors.Add("目录格式不对，请重新选一个目录");
            return 0;
        }
        if (!AllowsFiles(lib, newFolderKey))
        {
            errors.Add("目标目录「" + string.Join(" / ", seg) + "」设成了「只放子目录」，先把它的「本层可放资料」打开再移");
            return 0;
        }
        string dir = Path.Combine(new[] { Root }.Concat(seg).ToArray());
        string prefix = string.Join("/", seg);
        int moved = 0;

        foreach (var it in Pick(lib, ids))
        {
            if (string.Equals(it.FolderKey, newFolderKey, StringComparison.OrdinalIgnoreCase)) continue;
            string src = FullPath(it);
            if (src.Length == 0) { errors.Add(it.Name + "：路径不安全，已跳过"); continue; }
            if (!File.Exists(src)) { errors.Add(it.Name + "：副本文件不存在，已跳过"); continue; }

            try
            {
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, Path.GetFileName(src));
                int n = 1;
                while (File.Exists(target))
                {
                    string stem = Path.GetFileNameWithoutExtension(it.Name);
                    string ext = Path.GetExtension(it.Name);
                    target = Path.Combine(dir, stem + " (" + n++ + ")" + ext);
                }
                MoveFile(src, target);
                it.Name = Path.GetFileName(target);
                it.RelativePath = prefix + "/" + it.Name;
                it.FolderKey = newFolderKey;
                moved++;
            }
            catch (Exception ex) { errors.Add(it.Name + "：" + ex.Message); }
        }

        if (moved > 0)
        {
            lib.UpdatedAt = DateTime.Now;
            TryRemoveEmptyDirs(Root);
        }
        return moved;
    }

    /// <summary>批量改标签：整组替换（不是追加），留空即清除。</summary>
    public static int SetTags(ResourceLibrary lib, IEnumerable<string> ids, IEnumerable<string>? tags)
    {
        var clean = (tags ?? Array.Empty<string>()).Select(t => (t ?? "").Trim())
            .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int n = 0;
        foreach (var it in Pick(lib, ids))
        {
            it.Tags = new List<string>(clean);
            n++;
        }
        if (n > 0) lib.UpdatedAt = DateTime.Now;
        return n;
    }

    /// <summary>
    /// 批量移出索引 / 删除副本。alsoDeleteFile=true 时删不掉的文件**保留在索引里**并报错，
    /// 不让「删失败」悄悄变成「索引没了、文件还在」。
    /// </summary>
    public static int RemoveIndexMany(ResourceLibrary lib, IEnumerable<string> ids, bool alsoDeleteFile,
        out List<string> errors)
    {
        errors = new List<string>();
        int removed = 0;
        foreach (var it in Pick(lib, ids).ToList())
        {
            if (alsoDeleteFile)
            {
                string p = FullPath(it);
                if (p.Length == 0) { errors.Add(it.Name + "：路径不安全，已跳过"); continue; }
                if (!TryDeleteCopy(p, out string why)) { errors.Add(it.Name + "：" + why); continue; }
            }
            lib.Items!.Remove(it);
            removed++;
        }
        if (removed > 0)
        {
            lib.UpdatedAt = DateTime.Now;
            TryRemoveEmptyDirs(Root);
        }
        return removed;
    }

    /// <summary>
    /// 删掉一份本机副本。老师反馈「明明没打开却说正被打开」，真实原因多为
    /// <b>只读属性</b>（从光盘 / 共享盘 / 别人电脑拷来的文件会带）或<b>杀毒软件、资源管理器预览窗格短暂占用</b>。
    /// 所以先摘掉只读再删、失败重试几次，仍然删不掉才把确切原因带回去，而不是笼统说「可能正被打开」。
    /// </summary>
    public static bool TryDeleteCopy(string path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path)) { reason = "路径为空"; return false; }
        const FileAttributes strip = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return true;             // 已经不在了，等于删成功
                var attr = File.GetAttributes(path);
                if ((attr & strip) != 0) File.SetAttributes(path, attr & ~strip);
                File.Delete(path);
                if (!File.Exists(path)) return true;
                reason = "删除后文件仍然在：" + path;
                return false;
            }
            catch (Exception ex)
            {
                reason = DescribeDeleteError(ex, path);
                if (attempt < 2) System.Threading.Thread.Sleep(120);   // 等杀毒 / 缩略图松手再试一次
            }
        }
        return false;
    }

    /// <summary>把删除失败的原因说成人话（例外类型比 ex.Message 更能说明该怎么办）。</summary>
    private static string DescribeDeleteError(Exception ex, string path) => ex switch
    {
        DirectoryNotFoundException => "文件所在目录已经不在了：" + path,
        PathTooLongException => "路径太长，系统删不掉：" + path,
        UnauthorizedAccessException => "没有权限删除（文件可能是只读，或被权限 / 权限软件挡住）：" + path,
        IOException => "文件正被别的程序占用（Word、资源管理器预览窗格、杀毒软件；资料放在网盘同步目录时也可能是同步客户端）：" + path,
        _ => "删除失败：" + ex.Message + "（" + path + "）"
    };

    /// <summary>按 Id 取出索引条目，忽略不存在 / 重复的 Id。</summary>
    private static List<ResourceItem> Pick(ResourceLibrary lib, IEnumerable<string>? ids)
    {
        var set = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
        if (set.Count == 0) return new List<ResourceItem>();
        return (lib.Items ?? new List<ResourceItem>()).Where(x => set.Contains(x.Id)).ToList();
    }

    /// <summary>跨盘符时 File.Move 会失败，退回复制再删。</summary>
    private static void MoveFile(string src, string target)
    {
        try { File.Move(src, target); }
        catch (IOException)
        {
            File.Copy(src, target, false);
            File.Delete(src);
        }
    }
}
