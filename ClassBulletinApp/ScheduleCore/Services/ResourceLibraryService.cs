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

    private static ResourceItem? FindDuplicate(ResourceLibrary lib, string sourceFile, string hash)
    {
        long size = 0;
        try { size = new FileInfo(sourceFile).Length; } catch { }
        string name = Path.GetFileName(sourceFile);
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var x in lib.Items ?? new List<ResourceItem>())
        {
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
        if (!TryFolderSegments(folderKey, out var seg))
        {
            errors.Add("目录无效，请完整选择学科 / 年级 / 学期");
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
                var dup = FindDuplicate(lib, src, hash);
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
            .Where(x => prefix.Length == 0
                || (x.FolderKey ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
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

    /// <summary>可放文件的完整目录键（>=3 层），按注册表顺序；供导入 / 移动对话框使用。</summary>
    public static List<string> FolderKeys(ResourceLibrary lib)
        => CollectFolderKeys(lib).Where(k => TryFolderSegments(k, out _)).ToList();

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

    /// <summary>目录里还有资料 / 子目录时一律拒绝删除，先把东西搬走再来删。</summary>
    public static bool DeleteFolder(ResourceLibrary lib, string? key, out string error,
        out int fileCount, out int childCount)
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
        CountFolderContents(lib, full, out fileCount, out childCount);
        if (fileCount > 0 || childCount > 0)
        {
            error = "目录里还有 " + fileCount + " 份资料、" + childCount + " 个子目录，请先移走再删除。";
            return false;
        }
        string path = FolderPath(full);
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
        {
            error = "磁盘上这个目录里还有别的文件，为了避免误删，请自己先检查一下。";
            return false;
        }
        try { if (Directory.Exists(path)) Directory.Delete(path); }
        catch (Exception ex) { error = "删除目录失败：" + ex.Message; return false; }

        lib.Folders?.RemoveAll(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase));
        lib.UpdatedAt = DateTime.Now;
        return true;
    }

    /// <summary>
    /// 把整个子目录（含其下所有层）搬到另一个父目录下：物理副本、索引键、相对路径一起改。
    /// <para>不能搬进自己 / 自己的子孙里，目标下也不能已有同名目录 —— 这两条是防误操作的关键。</para>
    /// </summary>
    public static bool MoveFolder(ResourceLibrary lib, string? fromKey, string? toParentKey,
        out string error, out int movedFiles)
    {
        error = "";
        movedFiles = 0;
        if (!TryFolderKey(fromKey, out var fromSeg) || !TryFolderKey(toParentKey, out var parentSeg))
        {
            error = "源目录或目标目录无效。";
            return false;
        }
        string from = string.Join("|", fromSeg);
        string last = fromSeg[^1];
        string to = string.Join("|", parentSeg) + "|" + last;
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
            if (!TryFolderSegments(it.FolderKey, out var oldSeg) || oldSeg.Length < fromSeg.Length)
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
        if (!TryFolderSegments(newFolderKey, out var seg))
        {
            errors.Add("目录格式不对，请选「学科|年级|学期（|单元）」");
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
                if (File.Exists(p))
                {
                    try { File.Delete(p); }
                    catch (Exception ex) { errors.Add(it.Name + "：删除失败（可能正被打开）" + ex.Message); continue; }
                }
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
