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

namespace ScheduleCore.Grades;

// =====================================================================
//  阶段 C · 多机离线交换（快照 + 口令，不回写同步通道、不联网；v1.8 起导入可勾选考试写入本机）
//  包格式 .cbgrade = zip { manifest.json, snapshot.json[.enc] }
//  · 与公共课表包 SchedulePackage(.cbpack) 完全独立，不污染同步通道。
//  · 导出默认脱敏（姓名 / 考号按 GradeConst.MaskName/MaskExamNo）。
//  · 口令可选：给了口令用 AES-256 加密快照，manifest 只存校验哈希（不存明文口令）。
//  · 导入默认只读：Inspect 解包 → 校验 SHA + 口令 → 返回只读快照，绝不写 grades.json。
//  · v1.8 可选写入本机：GradeSnapshotImporter.Import 只写「未脱敏」快照里勾选的考次；
//    同名考试按合并补缺（保留本机已有分数，补缺失），本机没有的考次整场新建。
//  · 快照数据版本 v2（manifest 仍 V=1，老程序可忽略新增字段继续只读查看）。
// =====================================================================

/// <summary>快照里的一名学生（已按口径脱敏）。</summary>
public class SnapStudent
{
    /// <summary>快照内键（v2 起显式写入；老包可从数组序号推出 S0001…）。</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string ExamNo { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string StableId { get; set; } = "";
}

/// <summary>快照里的一行分数。</summary>
public class SnapRow
{
    public string StudentKey { get; set; } = "";   // 快照内序号，对应 SnapStudent 的键
    public decimal? Score { get; set; }
    public string Status { get; set; } = GradeConst.StatusOk;
    public string Band { get; set; } = "";
    public int? Rank { get; set; }
    /// <summary>v2：校排 / 联排 / 等级分（写入本机时一并保留）。</summary>
    public int? SchoolRank { get; set; }
    public int? LeagueRank { get; set; }
    public decimal? GradePoint { get; set; }
}

/// <summary>快照里的一份成绩单（班 × 科）。</summary>
public class SnapSheet
{
    public string ClassKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public decimal FullScore { get; set; }
    public string BandSource { get; set; } = "";
    public List<Band> Bands { get; set; } = new();
    public List<SnapRow> Rows { get; set; } = new();
    /// <summary>v2：等级版本 / 目标来源 / 临界幅度 / 零分计实考（写入本机时保留）。</summary>
    public string BandVersion { get; set; } = "";
    public string TargetSource { get; set; } = "";
    public decimal CriticalMargin { get; set; }
    public bool ZeroCounts { get; set; } = true;
}

/// <summary>快照里的一个学生总分（v2：总分 A / B / 原始 + 班排校排联排）。</summary>
public class SnapTotal
{
    public string StudentKey { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public decimal? TotalA { get; set; }
    public decimal? TotalB { get; set; }
    public decimal? TotalRaw { get; set; }
    public decimal? GradePointTotal { get; set; }
    public int? ClassRankA { get; set; }
    public int? ClassRankB { get; set; }
    public int? ClassRankRaw { get; set; }
    public int? SchoolRankA { get; set; }
    public int? SchoolRankB { get; set; }
    public int? SchoolRankRaw { get; set; }
    public int? LeagueRankA { get; set; }
    public int? LeagueRankB { get; set; }
    public int? LeagueRankRaw { get; set; }
    public bool Partial { get; set; }
    public List<string> Missing { get; set; } = new();
}

/// <summary>快照里的一场考试。</summary>
public class SnapExam
{
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Date { get; set; } = "";
    public List<SnapSheet> Sheets { get; set; } = new();
    /// <summary>v2：考试属性 / 总分等级线 / 总分数据（新包才有，老包为空按缺省处理）。</summary>
    public string CompositeMode { get; set; } = "";
    public bool IsJoint { get; set; }
    public string Term { get; set; } = "";
    public List<ExamTotalBands> TotalBands { get; set; } = new();
    public List<SnapTotal> Totals { get; set; } = new();
}

/// <summary>只读快照内容（导出 / 导入共用契约）。</summary>
public class GradeSnapshot
{
    public int V { get; set; } = 2;
    public string BuiltAt { get; set; } = "";
    public string BuiltBy { get; set; } = "";
    /// <summary>导出时是否脱敏（true = 姓名 / 考号已打码）。</summary>
    public bool Masked { get; set; } = true;
    public List<SnapStudent> Students { get; set; } = new();
    public List<SnapExam> Exams { get; set; } = new();
}

/// <summary>包清单（明文，可先看摘要再决定输不输口令）。</summary>
public class GradePackageManifest
{
    public int V { get; set; } = 1;
    public string Kind { get; set; } = "grades-snapshot";
    public string BuiltAt { get; set; } = "";
    public string BuiltBy { get; set; } = "";
    public bool Masked { get; set; } = true;
    public bool Encrypted { get; set; }
    public string SnapshotSha256 { get; set; } = "";   // 解密后明文的 SHA（防篡改 / 防半传）
    public string PasswordVerifier { get; set; } = ""; // PBKDF2(pwd, salt) 的一部分，仅验证口令，不解密用
    public string Salt { get; set; } = "";
    public int ExamCount { get; set; }
    public int SheetCount { get; set; }
    public int StudentCount { get; set; }
    public int RowCount { get; set; }
    public List<string> ExamTitles { get; set; } = new();
}

public class GradePackageExportOptions
{
    /// <summary>要导出的考次 Id（空 = 当前所有考次）。</summary>
    public List<string> ExamIds { get; set; } = new();
    /// <summary>只导某班（空 = 全部班）。</summary>
    public string ClassKey { get; set; } = "";
    /// <summary>导出人署名。</summary>
    public string BuiltBy { get; set; } = "";
    /// <summary>口令（空 = 不加密；给了口令则 AES 加密快照）。</summary>
    public string Password { get; set; } = "";
    /// <summary>是否脱敏姓名 / 考号（默认 true）。</summary>
    public bool Mask { get; set; } = true;
}

public class GradePackageExportResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public int ExamCount { get; set; }
    public int StudentCount { get; set; }
    public int RowCount { get; set; }
    public bool Encrypted { get; set; }
    public bool Masked { get; set; }
}

public class GradePackageInspectResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Path { get; set; } = "";
    public GradePackageManifest? Manifest { get; set; }
    /// <summary>是否输入了正确口令（加密包；未加密包恒 true）。</summary>
    public bool PasswordOk { get; set; }
    /// <summary>解密 / 校验成功后的只读快照；口令错误或损坏时为 null。</summary>
    public GradeSnapshot? Snapshot { get; set; }
    public string Summary => Manifest == null ? "" :
        $"{Manifest.ExamCount} 场考试 · {Manifest.SheetCount} 份成绩单 · {Manifest.StudentCount} 人 · {Manifest.RowCount} 条分数"
        + (Manifest.Masked ? " · 已脱敏" : " · ⚠ 含真实姓名")
        + (Manifest.Encrypted ? " · 口令加密" : "");
}

/// <summary>
/// 成绩离线交换包（阶段 C）：只读快照导出 / 检查；写入本机走 <see cref="GradeSnapshotImporter.Import"/>。
/// <para>本类<b>从不写本机成绩册</b>——Inspect 与 Export 只操作内存与包文件，UI 预览只读。</para>
/// </summary>
public static class GradePackage
{
    /// <summary>清单版本（保持 1：老程序仍能打开新包，忽略未知字段只读查看）。</summary>
    public const int SchemaVersion = 1;
    /// <summary>快照数据版本：v2 起带校排 / 联排 / 等级分 / 总分 / 总分等级线。</summary>
    public const int SnapshotDataVersion = 2;
    public const string FileManifest = "manifest.json";
    public const string FileSnapshot = "snapshot.json";
    public const string FileSnapshotEnc = "snapshot.enc";

    static readonly JsonSerializerOptions WriteOpt = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    static readonly JsonSerializerOptions ReadOpt = new() { PropertyNameCaseInsensitive = true };

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    // ── 导出 ────────────────────────────────────────────────────
    public static GradePackageExportResult Export(string outPath, GradeBook book, GradePackageExportOptions opt)
    {
        var res = new GradePackageExportResult { Path = outPath };
        opt ??= new GradePackageExportOptions();
        if (book == null) { res.Error = "成绩册为空。"; return res; }
        try
        {
            var wanted = (opt.ExamIds ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
            var exams = book.Exams.Where(e => wanted.Count == 0 || wanted.Contains(e.Id))
                .OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
                .ThenBy(e => e.Title, StringComparer.Ordinal).ToList();
            if (exams.Count == 0) { res.Error = "没有可导出的考次。"; return res; }
            var examIds = exams.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

            string maskName(string? s) => opt.Mask ? GradeConst.MaskName(s) : (s ?? "").Trim();
            string maskNo(string? s) => opt.Mask ? GradeConst.MaskExamNo(s) : (s ?? "").Trim();

            var snap = new GradeSnapshot
            {
                V = SnapshotDataVersion,
                BuiltAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                BuiltBy = opt.BuiltBy ?? "",
                Masked = opt.Mask
            };
            // 快照学生：只收被导出成绩单引用到的，按 StableId 去重（同一学生跨考次 / 升学只一条）；
            // 未关联花名册时退回 StudentId。导出用脱敏键。
            var keyOf = new Dictionary<string, string>(StringComparer.Ordinal);   // 原 StudentId → 快照键
            var stableToKey = new Dictionary<string, string>(StringComparer.Ordinal); // StableId → 快照键
            var stuList = new List<SnapStudent>();
            string AddStudent(string studentId)
            {
                if (keyOf.TryGetValue(studentId, out var k)) return k;
                var stu = book.Students.FirstOrDefault(s => s.Id == studentId);
                var nm = maskName(stu?.Name); var no = maskNo(stu?.ExamNo);
                var sidRaw = stu?.StableId ?? "";
                var dedup = sidRaw.Length > 0 ? "S:" + sidRaw : "I:" + studentId; // 稳定身份优先去重
                if (stableToKey.TryGetValue(dedup, out k))
                {
                    keyOf[studentId] = k;
                    return k;
                }
                var sid = opt.Mask && sidRaw.Length > 0
                    ? string.Join("|", sidRaw.Split('|').Select((part, i) => i == 1 ? maskName(part) : i == 2 ? maskNo(part) : part))
                    : sidRaw;
                k = $"S{stuList.Count + 1:0000}";
                keyOf[studentId] = k;
                stableToKey[dedup] = k;
                stuList.Add(new SnapStudent { Key = k, Name = nm, ExamNo = no, ClassKey = stu?.ClassKey ?? "", StableId = sid });
                return k;
            }

            int rowCount = 0, sheetCount = 0;
            foreach (var e in exams)
            {
                var se = new SnapExam
                {
                    Title = e.Title, Kind = e.Kind, Scope = e.Scope, Date = e.Date,
                    CompositeMode = e.CompositeMode ?? "", IsJoint = e.IsJoint, Term = e.Term ?? "",
                    TotalBands = (e.TotalBands ?? new()).Select(CloneTotalBands).ToList()
                };
                var sheets = book.Sheets.Where(s => s.ExamId == e.Id && s.Kind == GradeConst.KindSubject
                    && (string.IsNullOrWhiteSpace(opt.ClassKey) || s.ClassKey == opt.ClassKey)).ToList();
                foreach (var sh in sheets)
                {
                    var ss = new SnapSheet
                    {
                        ClassKey = sh.ClassKey, Subject = sh.Subject, FullScore = sh.FullScore,
                        BandSource = sh.BandSource, BandVersion = sh.BandVersion ?? "",
                        Bands = CloneBands(sh.Bands), TargetSource = sh.TargetSource ?? "",
                        CriticalMargin = sh.CriticalMargin, ZeroCounts = sh.ZeroCounts
                    };
                    var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
                    foreach (var r in sh.Rows)
                    {
                        var k = AddStudent(r.StudentId);
                        var band = string.IsNullOrWhiteSpace(r.BandFromSource) ? GradeCalculator.RowBand(sh, r) : r.BandFromSource!;
                        ss.Rows.Add(new SnapRow
                        {
                            StudentKey = k, Score = r.Score, Status = r.Status, Band = band, Rank = r.ClassRank,
                            SchoolRank = r.SchoolRank, LeagueRank = r.LeagueRank, GradePoint = r.GradePoint
                        });
                        rowCount++;
                    }
                    se.Sheets.Add(ss); sheetCount++;
                }
                // v2：学生总分（跨科合成 / 表内总分）与总分等级线一并入包，导入写入后总分统计口径一致
                var totals = book.Totals.Where(t => t.ExamId == e.Id
                    && (string.IsNullOrWhiteSpace(opt.ClassKey) || t.ClassKey == opt.ClassKey)).ToList();
                foreach (var t in totals)
                {
                    var k = AddStudent(t.StudentId);
                    se.Totals.Add(new SnapTotal
                    {
                        StudentKey = k, ClassKey = t.ClassKey,
                        TotalA = t.TotalA, TotalB = t.TotalB, TotalRaw = t.TotalRaw, GradePointTotal = t.GradePointTotal,
                        ClassRankA = t.ClassRankA, ClassRankB = t.ClassRankB, ClassRankRaw = t.ClassRankRaw,
                        SchoolRankA = t.SchoolRankA, SchoolRankB = t.SchoolRankB, SchoolRankRaw = t.SchoolRankRaw,
                        LeagueRankA = t.LeagueRankA, LeagueRankB = t.LeagueRankB, LeagueRankRaw = t.LeagueRankRaw,
                        Partial = t.Partial, Missing = (t.Missing ?? new()).ToList()
                    });
                }
                snap.Exams.Add(se);
            }
            snap.Students = stuList;

            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snap, WriteOpt));
            var man = new GradePackageManifest
            {
                BuiltAt = snap.BuiltAt, BuiltBy = snap.BuiltBy, Masked = opt.Mask,
                ExamCount = snap.Exams.Count, SheetCount = sheetCount,
                StudentCount = stuList.Count, RowCount = rowCount,
                ExamTitles = snap.Exams.Select(e => e.Title).ToList()
            };

            bool encrypt = !string.IsNullOrWhiteSpace(opt.Password);
            byte[] payload = plain;
            if (encrypt)
            {
                var salt = RandomNumberGenerator.GetBytes(16);
                var key = Rfc2898DeriveBytes.Pbkdf2(opt.Password!, salt, 120_000, HashAlgorithmName.SHA256, 32);
                using var aes = Aes.Create();
                aes.Key = key;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.GenerateIV();
                using var enc = aes.CreateEncryptor();
                var cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                var blob = new byte[salt.Length + aes.IV.Length + cipher.Length];
                Buffer.BlockCopy(salt, 0, blob, 0, salt.Length);
                Buffer.BlockCopy(aes.IV, 0, blob, salt.Length, aes.IV.Length);
                Buffer.BlockCopy(cipher, 0, blob, salt.Length + aes.IV.Length, cipher.Length);
                payload = blob;
                man.Encrypted = true;
                man.Salt = Convert.ToBase64String(salt);
                // 校验哈希用「口令 + salt」派生，不写入口令本身
                man.PasswordVerifier = Sha(Rfc2898DeriveBytes.Pbkdf2(opt.Password!, salt, 120_000, HashAlgorithmName.SHA256, 16));
            }
            man.SnapshotSha256 = Sha(plain);

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(outPath)) File.Delete(outPath);
            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry(encrypt ? FileSnapshotEnc : FileSnapshot, CompressionLevel.Optimal);
                using (var s = entry.Open()) s.Write(payload, 0, payload.Length);
                var mEntry = zip.CreateEntry(FileManifest, CompressionLevel.Optimal);
                using (var s = mEntry.Open())
                {
                    var mb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(man, WriteOpt));
                    s.Write(mb, 0, mb.Length);
                }
            }
            res.Ok = true;
            res.Size = new FileInfo(outPath).Length;
            res.ExamCount = man.ExamCount; res.StudentCount = man.StudentCount; res.RowCount = man.RowCount;
            res.Encrypted = encrypt; res.Masked = opt.Mask;
            return res;
        }
        catch (Exception ex)
        {
            res.Error = "导出离线包失败：" + ex.Message;
            return res;
        }
    }

    static List<Band> CloneBands(IEnumerable<Band>? bands)
        => (bands ?? Enumerable.Empty<Band>()).Select(b => new Band
        {
            Name = b.Name, MinScore = b.MinScore, BandText = b.BandText,
            Direction = b.Direction, TargetCount = b.TargetCount
        }).ToList();

    static ExamTotalBands CloneTotalBands(ExamTotalBands tb) => new()
    {
        Key = tb.Key, Name = tb.Name, Source = tb.Source,
        Bands = CloneBands(tb.Bands), UpdatedAt = tb.UpdatedAt
    };

    // ── 检查 / 只读载入（不写盘）────────────────────────────────
    public static GradePackageInspectResult Inspect(string path, string? password)
    {
        var res = new GradePackageInspectResult { Path = path };
        if (!File.Exists(path)) { res.Error = "文件不存在：" + path; return res; }
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var mEntry = zip.GetEntry(FileManifest);
            if (mEntry == null) { res.Error = "这不是成绩离线交换包（缺少 manifest.json）。"; return res; }
            string mText;
            using (var r = new StreamReader(mEntry.Open(), Encoding.UTF8)) mText = r.ReadToEnd();
            var man = JsonSerializer.Deserialize<GradePackageManifest>(mText, ReadOpt);
            if (man == null || man.Kind != "grades-snapshot") { res.Error = "包清单无法解析或类型不对（应为 grades-snapshot）。"; return res; }
            if (man.V > SchemaVersion) { res.Error = $"包版本 {man.V}，本程序只支持到 {SchemaVersion}，请升级。"; return res; }
            res.Manifest = man;

            byte[] payload;
            byte[] plain;
            var encEntry = zip.GetEntry(FileSnapshotEnc);
            var plainEntry = zip.GetEntry(FileSnapshot);
            if (man.Encrypted)
            {
                if (encEntry == null) { res.Error = "加密包缺少 snapshot.enc。"; return res; }
                using var ms = new MemoryStream();
                using (var s = encEntry.Open()) s.CopyTo(ms);
                payload = ms.ToArray();
                if (string.IsNullOrWhiteSpace(password)) { res.Error = "这是加密包，请输入口令。"; return res; }
                var salt = Convert.FromBase64String(man.Salt);
                var verifier = Sha(Rfc2898DeriveBytes.Pbkdf2(password!, salt, 120_000, HashAlgorithmName.SHA256, 16));
                if (!string.Equals(verifier, man.PasswordVerifier, StringComparison.Ordinal))
                { res.Error = "口令不正确。"; return res; }
                res.PasswordOk = true;
                try
                {
                    var key = Rfc2898DeriveBytes.Pbkdf2(password!, salt, 120_000, HashAlgorithmName.SHA256, 32);
                    using var aes = Aes.Create();
                    aes.Key = key; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                    int saltLen = salt.Length, ivLen = aes.BlockSize / 8;
                    var iv = new byte[ivLen]; Buffer.BlockCopy(payload, saltLen, iv, 0, ivLen);
                    aes.IV = iv;
                    var cipherLen = payload.Length - saltLen - ivLen;
                    using var dec = aes.CreateDecryptor();
                    plain = dec.TransformFinalBlock(payload, saltLen + ivLen, cipherLen);
                }
                catch (CryptographicException) { res.Error = "解密失败，口令可能不对或文件损坏。"; return res; }
            }
            else
            {
                if (plainEntry == null) { res.Error = "包缺少 snapshot.json。"; return res; }
                using var ms = new MemoryStream();
                using (var s = plainEntry.Open()) s.CopyTo(ms);
                plain = ms.ToArray();
                res.PasswordOk = true;
            }

            if (Sha(plain) != man.SnapshotSha256)
            { res.Error = "快照校验失败（内容被改动或传输出错）。"; return res; }
            var snap = JsonSerializer.Deserialize<GradeSnapshot>(plain, ReadOpt);
            if (snap == null) { res.Error = "快照内容无法解析。"; return res; }
            res.Snapshot = snap;
            res.Ok = true;
            return res;
        }
        catch (InvalidDataException) { res.Error = "文件不是有效的 zip 包（可能没传完）。"; return res; }
        catch (Exception ex) { res.Error = "读取离线包失败：" + ex.Message; return res; }
    }
}
