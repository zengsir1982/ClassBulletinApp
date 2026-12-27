using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ScheduleCore.Services;

namespace ScheduleCore.Grades;

/// <summary>
/// 成绩册存取：只写本机 %APPDATA%\ClassBulletinApp。
/// grades.json（主）+ grades.bak-1..5（备份）+ items/&lt;itemSetId&gt;.json（逐题矩阵，单独文件）。
/// 不写任何日志、不进 .cbpack。
/// </summary>
public static class GradeStore
{
    static readonly JsonSerializerOptions JsonOpt = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string DataDir => Store.AppDir;
    public static string GradePath => Path.Combine(DataDir, "grades.json");
    public static string ItemsDir => Path.Combine(DataDir, "items");

    // ── 内存缓存（v1.2e 性能）─────────────────────────────────
    // grades.json 真实数据 ~10MB / 1.6 万学生 / 3.5 万成绩行，每次 Load 全量反序列化 + 重建花名册要 1 秒上下；
    // 工作台每次刷新、成绩中心每次打开都 Load 一次很浪费。这里按「路径 + 大小 + 修改时间」缓存解析结果：
    // 文件没变直接返回同一个对象（0 ms）；文件被本进程 Save 或外部改动（时间/大小变了）自动失效重读。
    static readonly object CacheSync = new();
    static readonly object LoadSync = new();
    static GradeBook? _cacheBook;
    static string _cachePath = "";
    static long _cacheLen = -1;
    static DateTime _cacheWrite = DateTime.MinValue;

    static bool TryCacheHit(string path, out GradeBook book)
    {
        book = null!;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            lock (CacheSync)
            {
                if (_cacheBook != null && _cachePath == path && _cacheLen == fi.Length && _cacheWrite == fi.LastWriteTimeUtc)
                {
                    book = _cacheBook;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    static void RememberCache(GradeBook book, string path)
    {
        try
        {
            var fi = new FileInfo(path);
            lock (CacheSync)
            {
                _cacheBook = book;
                _cachePath = path;
                _cacheLen = fi.Exists ? fi.Length : -1;
                _cacheWrite = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
            }
        }
        catch { }
    }

    /// <summary>清掉内存缓存（测试隔离 / 强制重读用）。</summary>
    public static void InvalidateCache()
    {
        lock (CacheSync) { _cacheBook = null; _cachePath = ""; _cacheLen = -1; _cacheWrite = DateTime.MinValue; }
    }

    public static GradeBook Load()
    {
        var path = GradePath;
        if (TryCacheHit(path, out var hit)) return hit;
        lock (LoadSync)
        {
            if (TryCacheHit(path, out hit)) return hit;
            return LoadCore(path);
        }
    }

    static GradeBook LoadCore(string path)
    {
        GradeBook? book = null;
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                book = JsonSerializer.Deserialize<GradeBook>(json, JsonOpt);
            }
        }
        catch
        {
            // 坏文件：尝试最近备份（优先 gzip，兼容旧明文）
            for (int i = 1; i <= 10 && book == null; i++)
            {
                foreach (var suffix in new[] { ".gz", "" })
                {
                    var bak = Path.Combine(DataDir, $"grades.bak-{i}{suffix}");
                    try
                    {
                        if (!File.Exists(bak)) continue;
                        var text = suffix == ".gz" ? ReadGzip(bak) : File.ReadAllText(bak, Encoding.UTF8);
                        book = JsonSerializer.Deserialize<GradeBook>(text, JsonOpt);
                        if (book != null) break;
                    }
                    catch { }
                }
            }
        }
        if (book == null) book = NewBook();
        int oldVer = book.SchemaVersion;   // Normalize 会把版本号刷成最新，旧版本先记下来给迁移用
        Normalize(book);
        bool migrated = MigrateLegacyStudents(book);
        // v1.3（schema 6）：目标人数从「独占分档」改「累计口径（≥ 该线人数）」。
        // 旧库里系统设定 / 手填 / 沿用上次 / 导入表 的目标都是独占口径 → 前缀累加换算成累计；
        // 「导入·起点指标」的源表本身就是累计口径（A+ ≤ A ≤ B+ ≤ B），保持原值不再换算。
        bool targetMigrated = oldVer < 6 && MigrateTargetsToCumulative(book);
        // v1.0：花名册稳定身份。给历史学生按「入学届 + 姓名 + 考号」建册并回填 StableId，
        // 升学前后同一人汇成一条；幂等，只有真的补了关联才落盘。
        var roster = GradeRoster.Rebuild(book);
        if (migrated || targetMigrated || roster.Created > 0 || roster.LinkedStudents > 0 || roster.Updated > 0)
        {
            try { Save(book); } catch { }
        }
        RememberCache(book, path);
        return book;
    }

    /// <summary>
    /// v1.3 一次性迁移（schema &lt; 6）：把各成绩单里目标人数由「独占分档」换算为「累计口径」。
    /// <para>只改 A+ / A / B+ / B（C 仍是「≤ 上限」不变）；空值保持空值；「导入·起点指标」已是累计口径 → 跳过。</para>
    /// </summary>
    static bool MigrateTargetsToCumulative(GradeBook book)
    {
        bool any = false;
        foreach (var sh in book.Sheets)
        {
            if (sh?.Bands == null || sh.Bands.Count < 5) continue;
            if (string.Equals(sh.TargetSource, GradeConst.TargetSourceStart, StringComparison.Ordinal)) continue;
            int run = 0;
            for (int i = 0; i < 4; i++)
            {
                var t = sh.Bands[i].TargetCount;
                if (t == null) continue;
                run += t.Value;
                if (sh.Bands[i].TargetCount != run) { sh.Bands[i].TargetCount = run; any = true; }
            }
        }
        return any;
    }

    /// <summary>旧版主键（裸考号 / L:班:姓名）→ v0.8「考次|班级|考号」新主键；一次性升级，可重复执行。</summary>
    static bool MigrateLegacyStudents(GradeBook book)
    {
        if (book.Students.Count == 0 || book.Sheets.Count == 0) return false;
        bool anyLegacy = false;
        foreach (var sh in book.Sheets)
            if (sh.Rows != null && sh.Rows.Any(r => !string.IsNullOrEmpty(r.StudentId) && !r.StudentId.Contains('|'))) { anyLegacy = true; break; }
        if (!anyLegacy) return false;

        var oldMap = new Dictionary<string, GradeStudent>();
        foreach (var s in book.Students) oldMap.TryAdd(s.Id, s);

        var newList = new List<GradeStudent>();
        var newById = new Dictionary<string, GradeStudent>();
        GradeStudent Add(string id, string classKey, string examNo, string name, bool active)
        {
            if (newById.TryGetValue(id, out var got))
            {
                if (got.Name.Length == 0 && name.Length > 0) got.Name = name;
                return got;
            }
            var ns = new GradeStudent { Id = id, ClassKey = classKey, ExamNo = examNo, Name = name, Active = active };
            newById[id] = ns; newList.Add(ns);
            return ns;
        }
        foreach (var s in book.Students)
            if (s.Id.Contains('|') && !newById.ContainsKey(s.Id)) { newById[s.Id] = s; newList.Add(s); }

        string Key3(string exam, string cls, string oldId) => exam + "\u0001" + cls + "\u0001" + oldId;
        string Key2(string exam, string oldId) => exam + "\u0001" + oldId;
        var newIdOf = new Dictionary<string, string>();                // 考次|班级|旧号 → 新主键
        var byExamOld = new Dictionary<string, HashSet<string>>();     // 考次|旧号 → 同考次里对应的新主键（用于总分 / 矩阵）
        foreach (var sh in book.Sheets)
        {
            if (sh.Rows == null) continue;
            foreach (var r in sh.Rows)
            {
                var oldId = r.StudentId ?? "";
                if (oldId.Length == 0 || oldId.Contains('|')) continue;
                var k3 = Key3(sh.ExamId, sh.ClassKey, oldId);
                if (!newIdOf.TryGetValue(k3, out var newId))
                {
                    oldMap.TryGetValue(oldId, out var old);
                    bool isLocal = oldId.StartsWith("L:", StringComparison.Ordinal);
                    string examNo = isLocal ? "" : (old != null && old.ExamNo.Length > 0 ? old.ExamNo : oldId);
                    string name = "";
                    bool active = old?.Active ?? true;
                    if (old != null && old.ClassKey == sh.ClassKey) name = old.Name;      // 未被别的年级覆盖：姓名可信
                    else if (isLocal) { int ci = oldId.IndexOf(':', 2); if (ci >= 0) name = oldId[(ci + 1)..]; }
                    // 旧裸考号被别的年级 / 考次覆盖过时，名册里的姓名属于别人 → 留空，等重新导入原表时由 EnsureStudent 补回
                    newId = GradeConst.StudentId(sh.ExamId, sh.ClassKey, examNo, name);
                    newIdOf[k3] = newId;
                    Add(newId, sh.ClassKey, examNo, name, active);
                }
                r.StudentId = newId;
                var k2 = Key2(sh.ExamId, oldId);
                if (!byExamOld.TryGetValue(k2, out var set)) { set = new HashSet<string>(); byExamOld[k2] = set; }
                set.Add(newId);
            }
        }

        // 总分：按 考次 + 班级 + 旧号（找不到时看该考次内是否唯一）
        foreach (var t in book.Totals)
        {
            if (string.IsNullOrEmpty(t.StudentId) || t.StudentId.Contains('|')) continue;
            string? nid = null;
            if (!newIdOf.TryGetValue(Key3(t.ExamId, t.ClassKey, t.StudentId), out nid)
                && byExamOld.TryGetValue(Key2(t.ExamId, t.StudentId), out var hs) && hs.Count == 1)
                nid = hs.First();
            if (nid != null) t.StudentId = nid;
        }
        book.Totals.RemoveAll(t => !newById.ContainsKey(t.StudentId));

        // 逐题矩阵（只写 StudentId）：按 考次|旧号 一对一重映射；同考次同号多班有歧义时不猜
        foreach (var set in book.ItemSets)
        {
            var mx = LoadMatrix(set.Id);
            if (mx?.Rows == null || mx.Rows.Count == 0) continue;
            var rekey = new Dictionary<string, string>();
            foreach (var kv in mx.Rows)
            {
                if (kv.Key.Contains('|')) continue;
                if (byExamOld.TryGetValue(Key2(set.ExamId, kv.Key), out var hs) && hs.Count == 1) rekey[kv.Key] = hs.First();
            }
            if (rekey.Count == 0) continue;
            var rows = new Dictionary<string, List<decimal?>>();
            foreach (var kv in mx.Rows) rows[rekey.TryGetValue(kv.Key, out var nk) ? nk : kv.Key] = kv.Value;
            mx.Rows = rows;
            if (mx.SubRows != null && mx.SubRows.Count > 0)
            {
                var subs = new Dictionary<string, Dictionary<string, List<decimal?>>>();
                foreach (var kv in mx.SubRows) subs[rekey.TryGetValue(kv.Key, out var nk) ? nk : kv.Key] = kv.Value;
                mx.SubRows = subs;
            }
            try { SaveMatrix(mx); } catch { }
        }

        book.Students = newList;
        return true;
    }

    public static GradeBook NewBook()
    {
        var b = new GradeBook();
        Normalize(b);
        return b;
    }

    public static void Normalize(GradeBook book)
    {
        book.Settings ??= new GradeSettings();
        book.Settings.CoverAnchors ??= new decimal[] { 10, 25, 25, 20, 20 };
        if (book.Settings.CoverAnchors.Length < 5) book.Settings.CoverAnchors = new decimal[] { 10, 25, 25, 20, 20 };
        if (book.Settings.SubjectRules == null || book.Settings.SubjectRules.Count == 0)
            book.Settings.SubjectRules = GradeCalculator.DefaultSubjectRules();
        if (book.Settings.CompositeRules == null || book.Settings.CompositeRules.Count == 0)
            book.Settings.CompositeRules = GradeCalculator.DefaultCompositeRules();
        book.Students ??= new List<GradeStudent>();
        book.Exams ??= new List<GradeExam>();
        foreach (var ex in book.Exams) ex.TotalBands ??= new List<ExamTotalBands>();
        book.Sheets ??= new List<ExamSheet>();
        book.Totals ??= new List<ExamTotal>();
        book.ItemSets ??= new List<ExamItemSet>();
        book.ItemStats ??= new List<ItemStats>();
        book.Notes ??= new List<StudentNote>();
        book.Roster ??= new List<RosterStudent>();
        if (book.FullScoreTemplates == null || book.FullScoreTemplates.Count == 0)
            book.FullScoreTemplates = DefaultFullScoreTemplates();
        book.SchemaVersion = GradeConst.SchemaVersion;
    }

    /// <summary>预置满分表模板（v0.7 拍板）：数学 120 分制两套（七年级 13/14、八年级 12/12）。</summary>
    public static List<FullScoreTemplate> DefaultFullScoreTemplates()
    {
        static FullScoreTemplate Math(string id, string name, decimal[] tail)
        {
            // tail = 16,17,18,19,20,21,22,23 的满分（共 7 值：16..23）
            var t = new FullScoreTemplate { Id = id, Name = name, Subject = "数学", PaperFull = 120 };
            for (int i = 1; i <= 10; i++)
                t.Items.Add(new FullScoreTemplateItem { Code = $"一.{i}", FullScore = 3, Paper = "卷1", Type = "Item", GroupSize = 1 });
            t.Items.Add(new FullScoreTemplateItem { Code = "一.11-15", FullScore = 15, Paper = "卷2", Type = "ItemGroup", GroupSize = 5 });
            // 一轮接 tail：16,17,18,19,20,21,22,23（8 个值）
            int[] starts = { 16, 17, 18, 19, 20, 21, 22, 23 };
            for (int i = 0; i < 8; i++)
                t.Items.Add(new FullScoreTemplateItem { Code = $"一.{starts[i]}", FullScore = tail[i], Paper = "卷2", Type = "Item", GroupSize = 1 });
            return t;
        }
        return new List<FullScoreTemplate>
        {
            Math("tpl-math120-7", "数学 120 分制 · 七（13 / 14）", new decimal[] { 7, 7, 7, 9, 9, 9, 13, 14 }),
            Math("tpl-math120-8", "数学 120 分制 · 八（12 / 12）", new decimal[] { 8, 8, 8, 9, 9, 9, 12, 12 }),
        };
    }

    public static string ReadGzip(string path)
    {
        using var fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var sr = new StreamReader(gz, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    static void WriteGzip(string src, string dst)
    {
        var tmp = dst + ".tmp";
        using (var input = File.OpenRead(src))
        using (var output = File.Create(tmp))
        using (var gz = new GZipStream(output, CompressionLevel.Optimal))
            input.CopyTo(gz);
        File.Move(tmp, dst, true);
    }

    static string TextHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    static string BackupContentHash(string path)
    {
        var text = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? ReadGzip(path) : File.ReadAllText(path, Encoding.UTF8);
        return TextHash(text);
    }

    static List<(int Index, string Path, bool Gz)> BackupFiles()
    {
        try
        {
            if (!Directory.Exists(DataDir)) return new();
            return Directory.GetFiles(DataDir, "grades.bak-*")
                .Select(p => (Index: GradeBackupParticipant.GradeBackupIndex(p),
                              Path: p,
                              Gz: p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)))
                .GroupBy(x => x.Index)
                .Select(g => g.OrderByDescending(x => x.Gz ? 1 : 0).First())
                .OrderBy(x => x.Index)
                .ToList();
        }
        catch { return new(); }
    }

    /// <summary>
    /// 成绩备份：内容未变化不滚动；按策略份数 / 容量上限轮转，优先 gzip 压缩副本。
    /// 保持「先 Backup 再原子写主文件」顺序，备份的始终是上一版有效数据。
    /// </summary>
    public static void Backup()
    {
        try
        {
            if (!File.Exists(GradePath)) return;
            Directory.CreateDirectory(DataDir);
            var policy = Store.GetBackupPolicy();

            var currentHash = TextHash(File.ReadAllText(GradePath, Encoding.UTF8));
            var files = BackupFiles();
            if (files.Count > 0 && string.Equals(currentHash, BackupContentHash(files[0].Path), StringComparison.OrdinalIgnoreCase))
                return;   // 内容与最新备份一致，不产生冗余滚动

            // 同序号同时存在明文与 gzip 时清掉明文
            try
            {
                foreach (var p in Directory.GetFiles(DataDir, "grades.bak-*"))
                    if (!p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(p + ".gz")) File.Delete(p);
            }
            catch { }

            int keep = Math.Max(1, policy.GradeKeepCount);
            files = BackupFiles();
            // 超出份数：从最旧开始删除
            foreach (var f in files.Where(f => f.Index >= keep))
            {
                try { File.Delete(f.Path); } catch { }
            }
            // 剩余槽位后移一位（统一落成 gzip）
            files = BackupFiles().OrderByDescending(f => f.Index).ToList();
            foreach (var f in files)
            {
                var dst = Path.Combine(DataDir, $"grades.bak-{f.Index + 1}.gz");
                try
                {
                    if (f.Gz && f.Path.Equals(dst, StringComparison.OrdinalIgnoreCase)) continue;
                    if (f.Gz) File.Move(f.Path, dst, true);
                    else { WriteGzip(f.Path, dst); File.Delete(f.Path); }
                }
                catch { }
            }

            var bak1 = Path.Combine(DataDir, policy.GradeGzip ? "grades.bak-1.gz" : "grades.bak-1");
            var other = Path.Combine(DataDir, policy.GradeGzip ? "grades.bak-1" : "grades.bak-1.gz");
            try { if (File.Exists(other)) File.Delete(other); } catch { }
            if (policy.GradeGzip) WriteGzip(GradePath, bak1);
            else
            {
                var tmp = bak1 + ".tmp";
                File.Copy(GradePath, tmp, true);
                File.Move(tmp, bak1, true);
            }

            // 容量上限：从最旧开始删，至少保留 1 份
            var after = BackupFiles();
            long total = after.Sum(f => { try { return new FileInfo(f.Path).Length; } catch { return 0L; } });
            foreach (var f in after.OrderByDescending(f => f.Index).Skip(1))
            {
                if (total <= policy.GradeMaxBytes) break;
                try
                {
                    long sz = new FileInfo(f.Path).Length;
                    File.Delete(f.Path);
                    total -= sz;
                }
                catch { }
            }
        }
        catch { }
    }

    public static void Save(GradeBook book)
    {
        Directory.CreateDirectory(DataDir);
        Backup();
        var tmp = GradePath + ".tmp";
        var json = JsonSerializer.Serialize(book, JsonOpt);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        if (File.Exists(GradePath)) File.Delete(GradePath);
        File.Move(tmp, GradePath);
        // 只有「本来就是从缓存读出来的同一本」才续用缓存；新造的 / 外来对象一律清缓存，
        // 让下次 Load 走完整管线（归一化 / 旧主键迁移 / 花名册重建），避免绕过迁移。
        bool sameCached;
        lock (CacheSync) sameCached = _cacheBook != null && ReferenceEquals(_cacheBook, book) && _cachePath == GradePath;
        if (sameCached) RememberCache(book, GradePath);
        else InvalidateCache();
    }

    public static string MatrixPath(string itemSetId) => Path.Combine(ItemsDir, itemSetId + ".json");

    public static ItemScoreMatrix? LoadMatrix(string itemSetId)
    {
        try
        {
            var p = MatrixPath(itemSetId);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<ItemScoreMatrix>(File.ReadAllText(p, Encoding.UTF8), JsonOpt);
        }
        catch { return null; }
    }

    public static void SaveMatrix(ItemScoreMatrix matrix)
    {
        Directory.CreateDirectory(ItemsDir);
        var p = MatrixPath(matrix.ItemSetId);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(matrix, JsonOpt), new UTF8Encoding(false));
        if (File.Exists(p)) File.Delete(p);
        File.Move(tmp, p);
    }

    public static void DeleteMatrix(string itemSetId)
    {
        try
        {
            var p = MatrixPath(itemSetId);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    public static void DeleteExam(GradeBook book, string examId)
    {
        foreach (var set in book.ItemSets.Where(s => s.ExamId == examId).ToList())
        {
            DeleteMatrix(set.Id);
            book.ItemSets.Remove(set);
        }
        book.ItemStats.RemoveAll(s => s.ExamId == examId);
        book.Sheets.RemoveAll(s => s.ExamId == examId);
        book.Totals.RemoveAll(t => t.ExamId == examId);
        book.Exams.RemoveAll(e => e.Id == examId);
        Save(book);
    }

    public static string NewtonId(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N")[..10];
}
