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
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 离线数据包（<c>.cbpack</c>）—— 公共同步数据的分发载体。
///
/// <para><b>只装"全校应该一样"的东西</b>：底表、调代覆盖（不含手工记录）、全校通知、开学周/主题等全局设置。
/// 本机专属内容（显示哪个班、窗口布局、密码、作业、缺交、自定义便签、快捷方式）<b>一律不进包</b>，
/// 导入时也不会被覆盖 —— 否则一台机器配好作业和窗口位置，拷到别的班就串了。</para>
///
/// <para>包内结构（zip）：</para>
/// <code>
/// manifest.json         清单 + 每个文件的 SHA-256
/// schedule.json         底表（90 班）
/// overrides.public.json 只含 temp / remote / basePatch
/// notices.school.json   只含 Scope = school 的通知
/// meta.json             开学周 / 主题 / 提醒
/// </code>
///
/// <para>教师表（teacher_schedule.json）<b>故意不打进包</b>：由底表重建只需 12 ms，
/// 各机导入后自己重建即可，包体积少一半。</para>
/// </summary>
public static class SchedulePackage
{
    public const int SchemaVersion = 1;

    public const string FileManifest = "manifest.json";
    public const string FileSchedule = "schedule.json";
    public const string FileOverrides = "overrides.public.json";
    public const string FileNotices = "notices.school.json";
    public const string FileMeta = "meta.json";

    /// <summary>
    /// 用户表（可选文件）。随包下发，管理员改一次全校生效。
    /// 旧包没有这个文件，导入时保持本机用户表不动。
    /// </summary>
    public const string FileUsers = "users.json";

    static readonly JsonSerializerOptions WriteOpt = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    static readonly JsonSerializerOptions ReadOpt = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>包内不参与分发的来源（手工改课只属于本机）。</summary>
    static bool IsPublicOverride(LessonOverride o)
        => o.Source is "temp" or "remote" or "basePatch";

    /// <summary>
    /// 「导入来源」——同步时可以按周整体替换掉的记录。
    /// <para>★ <c>basePatch</c>（长期改课）永远不在此列：它改的是底表本身，
    /// 不属于任何一个"临时课表周"，清掉就找不回来了。</para>
    /// <para><c>manual</c> 也不在此列：是否覆盖由包里的
    /// <see cref="PackageManifest.OverrideIncludeManual"/> 决定，且是「停用」而不是删除。</para>
    /// </summary>
    static bool IsImportSource(LessonOverride o)
        => o.Source is "temp" or "remote";

    // ==================================================================
    //  导出
    // ==================================================================

    public class ExportResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public int ClassCount { get; set; }
        public int OverrideCount { get; set; }
        public int NoticeCount { get; set; }
        public string OverrideRange { get; set; } = "";
    }

    /// <summary>
    /// 导出数据包。只写入"公共"部分；<paramref name="overrides"/> 与 <paramref name="notices"/>
    /// 传全量即可，方法内部按来源/范围过滤。
    /// </summary>
    /// <param name="clearFrom">包所"完整描述"的时间范围起点（含）。</param>
    /// <param name="clearTo">同上终点（含）。</param>
    /// <param name="overridesAuthoritative">
    /// true = 本包对"调代课"是<b>完整权威</b>的：教室机收到后清掉本机<b>全部</b>导入来源的调代课
    /// （temp / remote），只保留包内的 + 本机手工记录 + 长期改课。
    /// <para>临时课表都是一周一份的快照，source 里没有的周就代表"那一周没有调代课"，
    /// 因此同步时没被覆盖到的周也必须把旧的调代标记取消、还原成底表原课程。</para>
    /// <para>只在"发布机从 source 目录重新生成包"时为 true；手工「导出数据包」保持 false（保守）。</para>
    /// </param>
    /// <remarks>
    /// ★ <paramref name="clearFrom"/> / <paramref name="clearTo"/> 是"这周的调代课由我说了算"的声明：
    /// 教室机收到包后会把这个范围内的 temp/remote 记录<b>整段清掉</b>再写入包内记录。
    /// 临时课表本身是"整周快照"，因此只要 source 里有某一周的临时课表，
    /// 那一周内<b>没有被标记 调/代 的格子就必须回到基础课表原课程</b>（= 取消调代）。
    /// 若这里只按"恰好有改动的那几周"算，取消调代的格子就会一直挂着旧记录清不掉。
    /// 不传则退化为"按包内记录自身的区间"（旧行为）。
    /// </remarks>
    public static ExportResult Export(
        string outPath,
        ScheduleFile? schedule,
        IReadOnlyList<LessonOverride>? overrides,
        IReadOnlyList<Notification>? notices,
        AppSettings? settings,
        string builtBy = "",
        DateOnly? clearFrom = null,
        DateOnly? clearTo = null,
        bool overridesAuthoritative = false,
        bool includeManualOverrides = false,
        int rev = 0,
        UserBook? userBook = null,
        bool includeSettings = true)
    {
        var res = new ExportResult { Path = outPath };

        if (schedule == null || schedule.Classes.Count == 0)
        {
            res.Error = "当前没有基础课表，无法导出数据包。请先导入全校总课程表。";
            return res;
        }

        try
        {
            var pubOverrides = (overrides ?? Array.Empty<LessonOverride>())
                .Where(IsPublicOverride)
                .ToList();

            var schoolNotices = (notices ?? Array.Empty<Notification>())
                .Where(n => n.Scope == "school")
                .ToList();

            var meta = new PackageMeta
            {
                SemesterStartMonday = settings?.SemesterStartMonday ?? "",
                Theme = settings?.Theme ?? ""
                // ★ r113：提醒退出随包通道（见下面 BuildPackageSettings 的说明）。
                //   这里不再写 meta.Reminder —— 新包一律不带提醒，读取端仍兼容老包。
            };

            // 设置白名单：只拷"换台电脑也想一样"的项，且绝不写密码 / 设备 ID / 窗口布局。
            // ★ 代次由「内容指纹」驱动：内容没变就不升代次 → 教室机判定"代次未提升"直接跳过，
            //   不会再出现"每次课表发布都把教室机设置重刷一遍"。
            // ★ 不进随包通道的两类：更新来源 + 同步根目录（SourceGroup）、提醒（r113）。
            //   它们只由「下发设置到教室机」的独立通道显式推送。
            if (includeSettings && settings != null)
            {
                var ps = BuildPackageSettings(settings, includeSourceGroup: false);

                // ★ r113：提醒（上下课提醒 / 语音 / 提示音 / 课表变化提醒）**退出随包通道**。
                //   随包每次课表发布都会整套写一遍设置，管理员刚用「下发设置」改的提醒
                //   会被随后应用的包踩回去（现场：改成"关"、教室机回执"已应用"，
                //   实际被包里的旧值改回"开"，教室里照响）。
                //   提醒是现场行为开关、与课表数据无关，只由独立下发通道（PushId）携带：
                //   置 null = 本包不带提醒，`ApplyPackageSettings` 会跳过该项（老包仍兼容）。
                ps.Reminder = null;

                // ★ 教师机轮询开关同理退出随包通道：它是按现场负载决定的运维策略，
                //   发布机（个人台式机）的取值不该在每次发课表时把已下发的「关」冲回「开」。
                //   null = 本包不带，`ApplyPackageSettings` 跳过；只由独立下发通道携带。
                ps.BoardSyncTeacherPolling = null;

                // ★ r264 播报打断两项（播报条 / 允许静音）也退出随包通道，理由与上面两条完全同源：
                //   管理员用「下发设置」把某几台教室机改成「不显示播报条 / 不许自行静音」之后，
                //   下一次发课表就会按发布机自己的值（默认全开）把它们踩回去 ——
                //   教室机回执还写"已应用"，现场却照旧弹条、老师照旧能静音，
                //   这种"回执说成功、行为没变"的故障最难查（r113 已经栽过一次）。
                //   两项都默认开、极少改，只有独立下发通道显式推送才有意义。
                ps.VoiceBarEnabled = null;
                ps.VoiceMuteAllowsAll = null;

                string fp = SettingsFingerprint(ps);

                bool contentChanged = !string.Equals(fp, settings.SettingsPublishFingerprint,
                    StringComparison.Ordinal);
                int settingsRev = contentChanged
                    ? Math.Max(1, settings.SettingsPublishRev + 1)
                    : Math.Max(1, settings.SettingsPublishRev);

                meta.SettingsIncluded = true;
                meta.SettingsRev = settingsRev;
                meta.Settings = ps;

                // 发布端状态写回（这里 settings 是调用方 Store.LoadSettings() 的实例，直接改对象即可）
                settings.SettingsPublishRev = settingsRev;
                settings.SettingsPublishFingerprint = fp;
            }

            // r143 教学日历：校历本身随这份 schedule.json 一起进包，这里只记"这一版日历有多新"。
            // ★ 内容没变就沿用旧代次：否则每次发课表都涨代次，管理员刚用「下发设置」推的调休
            //   会被下一版课表包按"代次更高"冲回旧值。
            meta.CalendarIncluded = true;
            meta.CalendarRev = NextCalendarRev(settings, settings?.SemesterStartMonday, schedule.Calendar);

            // 包覆盖的时间范围：导入时用它决定"清掉本机哪一段的旧调代课"。
            // 即使包内没有任何调代课，也要给一个范围（当前周）——
            // 否则"这周全校都取消调课"这种情形下，各机上的旧记录永远清不掉、会一直显示。
            string range;
            var dated = pubOverrides.Where(o => o.HasRange).ToList();
            if (clearFrom.HasValue && clearTo.HasValue)
            {
                // 发布方明确声明了"这几周由本包完整描述"（见 Export 的 remarks）
                range = $"{clearFrom.Value:yyyy-MM-dd}~{clearTo.Value:yyyy-MM-dd}";
            }
            else if (dated.Count > 0)
            {
                var from = dated.Min(o => o.ValidFrom!.Value);
                var to = dated.Max(o => o.ValidTo!.Value);
                range = $"{from:yyyy-MM-dd}~{to:yyyy-MM-dd}";
            }
            else
            {
                var (ws, we) = WeekHelper.WeekWindow(DateTime.Today,
                    settings?.WeekStartDay ?? WeekHelper.DefaultWeekStartDay);
                range = $"{ws:yyyy-MM-dd}~{we:yyyy-MM-dd}";
            }

            var files = new List<PackageFile>();

            // 先删旧包，避免 AppEnd 出双份
            if (File.Exists(outPath)) File.Delete(outPath);

            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddEntry(zip, files, FileSchedule, JsonSerializer.Serialize(schedule, WriteOpt));
                AddEntry(zip, files, FileOverrides, JsonSerializer.Serialize(pubOverrides, WriteOpt));
                AddEntry(zip, files, FileNotices, JsonSerializer.Serialize(schoolNotices, WriteOpt));
                AddEntry(zip, files, FileMeta, JsonSerializer.Serialize(meta, WriteOpt));

                // 用户表随包下发（可选）。★ 只写用户名 / 哈希 / 盐 / 角色 / 班级，绝不含明文密码。
                //   按用户名排序后再序列化：同输入必同摘要，否则每次打包摘要都变、30 台天天重下。
                //   ★ 必须连角色权限 Policies（与 Schema）一起带：权限配置存在 UserBook.Policies 里，
                //     只传 Users 列表会丢权限，导致"发布机改了权限、教室机收不到"
                //     （2026-11-01 现场反馈：电教管理员权限改完不同步）。
                if (userBook is { Users.Count: > 0 })
                {
                    var book = new UserBook
                    {
                        Users = userBook.Users.OrderBy(u => u.Username, StringComparer.Ordinal).ToList(),
                        Policies = userBook.Policies,
                        Schema = userBook.Schema,
                        UpdatedAt = null
                    };
                    AddEntry(zip, files, FileUsers, JsonSerializer.Serialize(book, WriteOpt));
                }

                var manifest = new PackageManifest
                {
                    Schema = SchemaVersion,
                    Kind = "data",
                    BuiltAt = DateTime.Now,
                    BuiltBy = builtBy,
                    ClassCount = schedule.Classes.Count,
                    OverrideCount = pubOverrides.Count,
                    OverrideRange = range,
                    OverrideAuthoritative = overridesAuthoritative,
                    OverrideIncludeManual = includeManualOverrides,
                    Rev = rev,
                    NoticeCount = schoolNotices.Count,
                    UserCount = userBook?.Users.Count ?? 0,
                    Files = files,
                    DataSha256 = ComputeDataSha(files, rev)
                };
                // manifest 最后写：它的内容依赖前面几个文件的校验和
                AddEntry(zip, null, FileManifest, JsonSerializer.Serialize(manifest, WriteOpt));
            }

            res.Ok = true;
            res.Size = new FileInfo(outPath).Length;
            res.ClassCount = schedule.Classes.Count;
            res.OverrideCount = pubOverrides.Count;
            res.NoticeCount = schoolNotices.Count;
            res.OverrideRange = range;
            return res;
        }
        catch (Exception ex)
        {
            res.Error = ex.Message;
            return res;
        }
    }

    static void AddEntry(ZipArchive zip, List<PackageFile>? collector, string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using (var s = entry.Open()) s.Write(bytes, 0, bytes.Length);

        collector?.Add(new PackageFile
        {
            Name = name,
            Sha256 = Sha(bytes),
            Size = bytes.Length
        });
    }

    static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>整包摘要：把各文件名+哈希按名排序拼接后再哈希，任何文件变化都会变。</summary>
    /// <summary>
    /// 整包摘要。
    /// <para>★ <paramref name="rev"/> 必须算进来：策略开关（是否覆盖手工调课、是否权威）
    /// 存在 manifest 里、不改任何文件，如果摘要只算文件，就会出现
    /// "改了策略但摘要不变 → 各机认为已是最新 → 永远不 Apply"。这个坑不显眼但必踩。</para>
    /// </summary>
    static string ComputeDataSha(List<PackageFile> files, int rev)
    {
        var sb = new StringBuilder();
        sb.Append("rev:").Append(rev).Append('\n');
        foreach (var f in files.OrderBy(x => x.Name, StringComparer.Ordinal))
            sb.Append(f.Name).Append(':').Append(f.Sha256).Append('\n');
        return Sha(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    /// <summary>从 manifest 原文解析出整包摘要（发布/检查时统一用它做版本比对）。</summary>
    public static string ReadDataSha(string manifestJson)
    {
        try
        {
            var m = JsonSerializer.Deserialize<PackageManifest>(manifestJson, ReadOpt);
            return m?.DataSha256 ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 反序列化 manifest（供检查 / 发布用）。
    /// 解析失败或传入空串时返回 null，调用方按"远端没有清单"处理。
    /// </summary>
    public static PackageManifest? ParseManifest(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson)) return null;
        try { return JsonSerializer.Deserialize<PackageManifest>(manifestJson, ReadOpt); }
        catch { return null; }
    }

    /// <summary>把 manifest 序列化成上传用的 JSON 文本（独立设置下发通道改完清单后用）。</summary>
    public static string SerializeManifest(PackageManifest man)
        => JsonSerializer.Serialize(man, WriteOpt);

    // ==================================================================
    //  检查（不写盘）
    // ==================================================================

    public class InspectResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string Path { get; set; } = "";
        public PackageManifest? Manifest { get; set; }
        public ScheduleFile? Schedule { get; set; }
        public List<LessonOverride> Overrides { get; set; } = new();
        public List<Notification> Notices { get; set; } = new();
        public PackageMeta? Meta { get; set; }

        /// <summary>
        /// 包内用户表（可选）。null = 本包不带用户表，导入时保持本机用户表不动。
        /// </summary>
        public UserBook? Users { get; set; }

        public List<string> Warnings { get; set; } = new();

        /// <summary>一句话摘要，用于预览窗口标题。</summary>
        public string Summary => Manifest == null ? "" :
            $"{Manifest.ClassCount} 个班 · 调代 {Manifest.OverrideCount} 条" +
            (string.IsNullOrEmpty(Manifest.OverrideRange) ? "" : $"（{Manifest.OverrideRange}）") +
            (Manifest.NoticeCount > 0 ? $" · 全校通知 {Manifest.NoticeCount} 条" : "");
    }

    /// <summary>只读检查：解包、校验 SHA-256、把内容读进内存，<b>不写任何本机数据</b>。</summary>
    public static InspectResult Inspect(string path)
    {
        var res = new InspectResult { Path = path };

        if (!File.Exists(path))
        {
            res.Error = "文件不存在：" + path;
            return res;
        }

        try
        {
            using var zip = ZipFile.OpenRead(path);

            var manifestEntry = zip.GetEntry(FileManifest);
            if (manifestEntry == null)
            {
                res.Error = "这不是班级公布栏数据包（缺少 manifest.json）。";
                return res;
            }

            var manifest = JsonSerializer.Deserialize<PackageManifest>(ReadText(manifestEntry), ReadOpt);
            if (manifest == null)
            {
                res.Error = "manifest.json 无法解析（可能已损坏）。";
                return res;
            }
            if (manifest.Schema > SchemaVersion)
            {
                res.Error = $"数据包格式版本为 {manifest.Schema}，本程序只支持到 {SchemaVersion}。请先升级程序。";
                return res;
            }
            if (!string.Equals(manifest.Kind, "data", StringComparison.OrdinalIgnoreCase))
            {
                res.Error = $"这是「{manifest.Kind}」包，不是数据包。";
                return res;
            }
            res.Manifest = manifest;

            // 逐文件校验 SHA-256 —— 防半传/损坏，比看时间戳可靠
            foreach (var pf in manifest.Files)
            {
                var e = zip.GetEntry(pf.Name);
                if (e == null)
                {
                    res.Error = $"数据包不完整：缺少 {pf.Name}。";
                    return res;
                }
                var bytes = ReadBytes(e);
                if (bytes.Length != pf.Size || Sha(bytes) != pf.Sha256)
                {
                    res.Error = $"文件校验失败：{pf.Name}（大小或校验和不符，包可能损坏或被改动）。";
                    return res;
                }
            }

            // 内容
            var se = zip.GetEntry(FileSchedule);
            if (se != null)
            {
                res.Schedule = SafeDeserialize<ScheduleFile>(ReadText(se), res.Warnings, FileSchedule);
            }

            var oe = zip.GetEntry(FileOverrides);
            if (oe != null)
            {
                res.Overrides = SafeDeserialize<List<LessonOverride>>(ReadText(oe), res.Warnings, FileOverrides) ?? new();
                res.Overrides.RemoveAll(o => !IsPublicOverride(o));
            }

            var ne = zip.GetEntry(FileNotices);
            if (ne != null)
            {
                res.Notices = SafeDeserialize<List<Notification>>(ReadText(ne), res.Warnings, FileNotices) ?? new();
                // 只接受全校通知，包里若混进本班通知就丢掉（防误打包外泄）
                int dropped = res.Notices.RemoveAll(n => n.Scope != "school");
                if (dropped > 0) res.Warnings.Add($"包里混有 {dropped} 条非全校通知，已忽略。");
            }

            var me = zip.GetEntry(FileMeta);
            if (me != null)
            {
                res.Meta = SafeDeserialize<PackageMeta>(ReadText(me), res.Warnings, FileMeta);
            }

            // 用户表（可选）。只接受结构完整的记录：没有用户名 / 哈希 / 盐的一律丢弃，
            // 否则会出现"能看到的账号但永远登不进去"这种莫名其妙的状态。
            var ue = zip.GetEntry(FileUsers);
            if (ue != null)
            {
                var book = SafeDeserialize<UserBook>(ReadText(ue), res.Warnings, FileUsers);
                if (book != null)
                {
                    int before = book.Users.Count;
                    book.Users.RemoveAll(u => u == null
                        || string.IsNullOrWhiteSpace(u.Username)
                        || string.IsNullOrEmpty(u.PasswordHash)
                        || string.IsNullOrEmpty(u.Salt));
                    if (book.Users.Count < before)
                        res.Warnings.Add($"用户表里有 {before - book.Users.Count} 条记录缺少用户名或密码，已丢弃。");

                    // 角色写错的按最低权限（student）处理，绝不因一个拼写错误给人管理员
                    foreach (var u in book.Users)
                    {
                        u.Role = (u.Role ?? "").Trim().ToLowerInvariant();
                        if (!UserRole.IsValid(u.Role)) u.Role = UserRole.Student;
                    }
                    res.Users = book;
                }
            }

            if (res.Schedule == null || res.Schedule.Classes.Count == 0)
            {
                res.Error = "数据包里没有可用的基础课表。";
                return res;
            }

            res.Ok = true;
            return res;
        }
        catch (InvalidDataException)
        {
            res.Error = "文件不是有效的 zip 包（可能下载未完成）。";
            return res;
        }
        catch (Exception ex)
        {
            res.Error = "读取数据包失败：" + ex.Message;
            return res;
        }
    }

    static T? SafeDeserialize<T>(string json, List<string> warnings, string name) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, ReadOpt);
        }
        catch (Exception ex)
        {
            warnings.Add($"{name} 解析失败，已跳过：{ex.Message}");
            return null;
        }
    }

    static string ReadText(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    static byte[] ReadBytes(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ==================================================================
    //  应用（写盘）
    // ==================================================================

    public class ApplyResult
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public string BackupDir { get; set; } = "";
        public int ClassCount { get; set; }
        public int OverrideAdded { get; set; }
        public int OverrideRemoved { get; set; }

        /// <summary>本次是「权威包」清理（清掉了本机全部导入来源的调代课，含没被覆盖的周）。</summary>
        public bool AuthoritativeCleared { get; set; }

        /// <summary>
        /// 本次被主机策略<b>停用</b>的本机手工调课条数（不是删除，可在「恢复被主机停用的本机调课」里复活）。
        /// </summary>
        public int ManualSuspended { get; set; }

        public int NoticeAdded { get; set; }
        public int NoticeKept { get; set; }

        /// <summary>本次随包更新的用户表条目数（0 = 包内没有用户表，本机用户表未动）。</summary>
        public int UserCount { get; set; }

        /// <summary>本次随包带来的角色权限与原来不同（界面需要重刷按钮可用性）。</summary>
        public bool PolicyApplied { get; set; }

        /// <summary>本次是否应用了随包下发的设置白名单（0 = 包没带设置，或代次未提升）。</summary>
        public bool SettingsApplied { get; set; }

        /// <summary>本次应用设置的原因（首次初始化 / 代次提升 / 手动导入覆盖 / 代次未提升跳过）。</summary>
        public string SettingsReason { get; set; } = "";

        /// <summary>
        /// 应用后对当前登录身份的重新绑定结果。
        /// <para>★ <c>Removed</c> / <c>Disabled</c> 表示"我自己被这个包踢掉了"：
        /// 调用方必须提示并回登录窗，否则那台机器会带着一个已失效的身份继续跑，
        /// 用户还会以为自己有权限。</para>
        /// </summary>
        public RebindResult Identity { get; set; } = RebindResult.Guest;

        public List<string> Warnings { get; set; } = new();
    }

    /// <summary>
    /// 包内用户表会不会让本机<b>开机后进不去</b>（自动登录账号被删 / 停用 / 升成未确认的管理员）。
    /// <para>本机没开自动登录、或没配自动登录账号时一律返回 false ——
    /// 那种机器本来就是开机弹登录窗的，用户表怎么变都不影响它。</para>
    /// <para>★ v1.7：管理员账号也能自动登录，但必须本机确认过风险（<see cref="AppSettings.AutoLoginAdminAck"/>）。
    /// 包把自动登录账号升成管理员而本机未确认时仍算「会断自动登录」，避免教室机静默停在登录窗。</para>
    /// </summary>
    static bool AutoLoginWouldBreak(UserBook incoming, out string why)
    {
        why = "";
        var st = Store.LoadSettings();
        if (!st.AutoLogin) return false;

        string name = (st.AutoLoginUser ?? "").Trim();
        if (name.Length == 0) return false;

        var u = incoming.Find(name);
        if (u == null) { why = $"包里已经没有账号「{name}」"; return true; }
        if (!u.Enabled) { why = $"账号「{name}」在包里是停用状态"; return true; }
        if (u.Role == UserRole.Admin && !st.AutoLoginAdminAck)
        {
            why = $"账号「{name}」在包里变成了管理员，而本机尚未确认允许管理员自动登录";
            return true;
        }
        return false;
    }

    /// <summary>两份用户表的角色权限是否不同（决定应用后要不要重刷界面按钮）。</summary>
    static bool PolicyDiffers(UserBook a, UserBook b)
    {
        foreach (var role in new[] { UserRole.Teacher, UserRole.SubjectTeacher, UserRole.Student })
            if (!string.Equals(a.PolicyFor(role).Describe(), b.PolicyFor(role).Describe(), StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 是否应用包内设置。三分支（见方案图）：本机无代次记录 → 全量应用；包代次更高 → 覆盖；否则跳过。
    /// <para>手动导入（settingsByRev=false）永远应用（用户主动选择"包设置覆盖本机"）。</para>
    /// </summary>
    public static bool ShouldApplySettings(int localRev, int packageRev, bool settingsByRev, out string why)
    {
        if (!settingsByRev)
        {
            why = "手动导入覆盖";
            return true;
        }
        if (localRev <= 0)
        {
            why = "首次全量应用初始设置";
            return true;
        }
        if (packageRev > localRev)
        {
            why = "代次提升";
            return true;
        }
        why = "代次未提升跳过";
        return false;
    }

    /// <summary>
    /// 从本机设置构造包里要带的白名单。
    /// <para><paramref name="includeSourceGroup"/> = false（随包通道）时，
    /// 「更新来源 + 同步根目录」留空且 <see cref="PackageSettings.SourceGroupIncluded"/> = false，
    /// 应用侧据此跳过这几项——避免每次课表发布重置教室机的数据源路径。</para>
    /// </summary>
    public static PackageSettings BuildPackageSettings(AppSettings s, bool includeSourceGroup,
        bool includeClassKeyAuth = false)
    {
        var ps = new PackageSettings
        {
            // 观感类：各机应当一致，随包通道正常携带
            WeekStartDay = s.WeekStartDay,
            ShowPanelOnStart = s.ShowPanelOnStart,
            AutoShowSchedule = s.AutoShowSchedule,
            AutoShowNotification = s.AutoShowNotification,
            AutoShowHomework = s.AutoShowHomework,
            AutoShowMissing = s.AutoShowMissing,
            AutoShowNotice = s.AutoShowNotice,
            DoodleRestoreOnStart = s.DoodleRestoreOnStart,
            DoodleStartCollapsed = s.DoodleStartCollapsed,
            // 提醒：本方法构造的是"完整白名单"（独立下发通道用）。
            // ★ 随包通道在 Export 里会把 Reminder 置空 —— 见那里的 r113 说明。
            Reminder = s.Reminder,

            // 同步开关（不含 BoardSyncRoot / ActorId）
            BoardSyncEnabled = s.BoardSyncEnabled,
            BoardSyncPopupDuringBreak = s.BoardSyncPopupDuringBreak,
            BoardSyncFullScreenReminder = s.BoardSyncFullScreenReminder,
            BoardSyncVoiceReminder = s.BoardSyncVoiceReminder,
            BoardSyncAutoApply = s.BoardSyncAutoApply,
            BoardSyncTeacherPolling = s.BoardSyncTeacherPolling,
            // r264 播报打断：完整白名单里有，但随包通道会把这两项置空（见 Export 的说明）
            VoiceBarEnabled = s.VoiceBarEnabled,
            VoiceMuteAllowsAll = s.VoiceMuteAllowsAll,

            SourceGroupIncluded = includeSourceGroup
        };

        if (includeSourceGroup)
        {
            ps.AutoUpdateEnabled = s.AutoUpdateEnabled;
            ps.UpdateSourceKind = s.UpdateSourceKind;
            ps.UpdateFolderPath = s.UpdateFolderPath;
            ps.UpdateFtpUrl = s.UpdateFtpUrl;
            ps.UpdateIntervalMinutes = s.UpdateIntervalMinutes;
            ps.UpdateStartupDelaySeconds = s.UpdateStartupDelaySeconds;
            ps.BoardSyncRoot = s.BoardSyncRoot;
        }

        // r263 认班授权：只有「下发设置」面板勾了才带；随包通道（默认 false）永远不带。
        if (includeClassKeyAuth)
        {
            ps.ClassKeyAuthIncluded = true;
            ps.ClassKeyAuthMode = ClassKeyService.NormalizeMode(s.ClassKeyAuthMode);
            ps.ClassKeyAuthUntil = s.ClassKeyAuthUntil;
            ps.ClassKeyAuthRoles = s.ClassKeyAuthRoles;
            ps.ClassKeyAuthClasses = s.ClassKeyAuthClasses;
            ps.ClassKeyAuthRev = s.ClassKeyAuthRev;
            ps.ClassKeyChangeClearBoard = s.ClassKeyChangeClearBoard;
        }

        return ps;
    }

    /// <summary>
    /// 把本机「教学日历」装进下发白名单（r143）。只在下发面板勾了「教学日历」时调用。
    /// <para>开学日取本机设置，校历取本机 schedule.json —— 管理员的操作顺序就是
    /// 「先在本机把校历改好 → 再来这里勾上下发」。</para>
    /// </summary>
    public static void IncludeCalendarGroup(PackageSettings ps, AppSettings settings, ScheduleFile? schedule)
    {
        ps.CalendarIncluded = true;
        ps.SemesterStartMonday = settings.SemesterStartMonday ?? "";
        ps.Calendar = (schedule?.Calendar ?? new List<SchoolCalendarRule>())
            .Where(r => !string.IsNullOrWhiteSpace(r.Date))
            .OrderBy(r => r.Date, StringComparer.Ordinal)
            .Select(r => new SchoolCalendarRule
            {
                Date = r.Date, Kind = r.Kind, AsDate = r.AsDate,
                InheritOverrides = r.InheritOverrides, Note = r.Note
            })
            .ToList();
        ps.CalendarRev = NextCalendarRev(settings, ps.SemesterStartMonday, ps.Calendar);
    }

    /// <summary>
    /// 教学日历内容指纹（r143）：只认「开学日 + 校历规则」，与学期名/备注/顺序无关。
    /// <para>用途和 <see cref="SettingsFingerprint"/> 一样——内容没变就不涨代次，
    /// 免得每次发课表都把代次推高、把管理员刚下发的调休冲掉。</para>
    /// </summary>
    public static string CalendarFingerprint(string? semesterStart, IEnumerable<SchoolCalendarRule>? rules)
    {
        var sb = new StringBuilder();
        sb.Append('S').Append('=').Append(semesterStart ?? "").Append('\n');
        foreach (var r in (rules ?? Enumerable.Empty<SchoolCalendarRule>())
                     .OrderBy(r => r.Date ?? "", StringComparer.Ordinal))
        {
            sb.Append('R').Append('=')
              .Append(r.Date ?? "").Append(',')
              .Append(r.Kind ?? "").Append(',')
              .Append(r.AsDate ?? "").Append(',')
              .Append(r.InheritOverrides ? '1' : '0')
              .Append('\n');
        }
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// 发布端：算出「这一版教学日历的代次」，并把计数器/指纹写回 <paramref name="settings"/>。
    /// <para>导出整包与「下发设置」走同一份逻辑，两条通道的代次才可比。</para>
    /// </summary>
    public static int NextCalendarRev(AppSettings? settings, string? semesterStart,
        IEnumerable<SchoolCalendarRule>? rules)
    {
        string fp = CalendarFingerprint(semesterStart, rules);
        if (settings == null) return 1;
        bool changed = !string.Equals(fp, settings.CalendarPublishFingerprint, StringComparison.Ordinal);
        int rev = changed ? Math.Max(1, settings.CalendarPublishRev + 1)
                          : Math.Max(1, settings.CalendarPublishRev);
        settings.CalendarPublishRev = rev;
        settings.CalendarPublishFingerprint = fp;
        return rev;
    }

    /// <summary>
    /// 教室机：把校历写进本机 schedule.json（只换 Calendar，其它字段一个不碰）。
    /// <para>★ 调用方必须先判代次；这里不做裁决，只负责落盘。</para>
    /// </summary>
    /// <returns>写入的规则条数；课表还没加载时返回 -1（调用方不要抬高代次）。</returns>
    public static int ApplyCalendarToLocalSchedule(IEnumerable<SchoolCalendarRule>? rules)
    {
        var sf = Store.LoadSchedule();
        if (sf == null) return -1;
        sf.Calendar = (rules ?? Enumerable.Empty<SchoolCalendarRule>())
            .Where(r => !string.IsNullOrWhiteSpace(r.Date))
            .Select(r => new SchoolCalendarRule
            {
                Date = r.Date, Kind = r.Kind, AsDate = r.AsDate,
                InheritOverrides = r.InheritOverrides, Note = r.Note
            })
            .OrderBy(r => r.Date, StringComparer.Ordinal)
            .ToList();
        Store.SaveSchedule(sf);
        return sf.Calendar.Count;
    }

    /// <summary>
    /// 白名单内容指纹（稳定序列化后取 SHA-256）。
    /// <para>只比对"会被下发的内容"，不含代次 / 时间戳等易变字段，
    /// 因此同一份设置反复导出必得同一指纹。</para>
    /// </summary>
    public static string SettingsFingerprint(PackageSettings ps)
    {
        try
        {
            // 固定字段顺序：用排序后的键值对拼串，避免不同序列化器版本造成伪差异
            var sb = new System.Text.StringBuilder();
            void B(string k, object? v) => sb.Append(k).Append('=').Append(
                v is bool b ? (b ? "1" : "0") : (v?.ToString() ?? "")).Append('\n');

            B("WeekStartDay", ps.WeekStartDay);
            B("ShowPanelOnStart", ps.ShowPanelOnStart);
            B("AutoShowSchedule", ps.AutoShowSchedule);
            B("AutoShowNotification", ps.AutoShowNotification);
            B("AutoShowHomework", ps.AutoShowHomework);
            B("AutoShowMissing", ps.AutoShowMissing);
            B("AutoShowNotice", ps.AutoShowNotice);
            B("DoodleRestoreOnStart", ps.DoodleRestoreOnStart);
            B("DoodleStartCollapsed", ps.DoodleStartCollapsed);
            B("Reminder", ps.Reminder == null ? "" : JsonSerializer.Serialize(ps.Reminder, ReadOpt));
            B("BoardSyncEnabled", ps.BoardSyncEnabled);
            B("BoardSyncPopupDuringBreak", ps.BoardSyncPopupDuringBreak);
            B("BoardSyncFullScreenReminder", ps.BoardSyncFullScreenReminder);
            B("BoardSyncVoiceReminder", ps.BoardSyncVoiceReminder);
            B("BoardSyncAutoApply", ps.BoardSyncAutoApply);
            B("BoardSyncTeacherPolling", ps.BoardSyncTeacherPolling);
            B("VoiceBarEnabled", ps.VoiceBarEnabled);
            B("VoiceMuteAllowsAll", ps.VoiceMuteAllowsAll);
            if (ps.SourceGroupIncluded)
            {
                B("AutoUpdateEnabled", ps.AutoUpdateEnabled);
                B("UpdateSourceKind", ps.UpdateSourceKind);
                B("UpdateFolderPath", ps.UpdateFolderPath);
                B("UpdateFtpUrl", ps.UpdateFtpUrl);
                B("UpdateIntervalMinutes", ps.UpdateIntervalMinutes);
                B("UpdateStartupDelaySeconds", ps.UpdateStartupDelaySeconds);
                B("BoardSyncRoot", ps.BoardSyncRoot);
            }

            if (ps.ClassKeyAuthIncluded)
            {
                B("ClassKeyAuthMode", ps.ClassKeyAuthMode);
                B("ClassKeyAuthUntil", ps.ClassKeyAuthUntil);
                B("ClassKeyAuthRoles", ps.ClassKeyAuthRoles);
                B("ClassKeyAuthClasses", ps.ClassKeyAuthClasses);
                B("ClassKeyChangeClearBoard", ps.ClassKeyChangeClearBoard);
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch
        {
            // 指纹算不出来时保守当作"内容变了"，宁可按新内容下发
            return Guid.NewGuid().ToString("N");
        }
    }

    /// <summary>把包内设置白名单逐项写入本机设置（只碰白名单字段，其余一律不动）。</summary>
    /// <param name="includeCalendar">
    /// 是否连「教学日历」组的开学日一起写。独立下发通道在日历代次不够时会传 false ——
    /// 校历不让覆盖，开学日也跟着不能让，否则周次会被旧值算歪。
    /// </param>
    public static void ApplyPackageSettings(AppSettings st, PackageSettings ps, bool includeCalendar = true)
    {
        st.WeekStartDay = ps.WeekStartDay;
        st.ShowPanelOnStart = ps.ShowPanelOnStart;
        st.AutoShowSchedule = ps.AutoShowSchedule;
        st.AutoShowNotification = ps.AutoShowNotification;
        st.AutoShowHomework = ps.AutoShowHomework;
        st.AutoShowMissing = ps.AutoShowMissing;
        st.AutoShowNotice = ps.AutoShowNotice;
        st.DoodleRestoreOnStart = ps.DoodleRestoreOnStart;
        st.DoodleStartCollapsed = ps.DoodleStartCollapsed;
        if (ps.Reminder != null) st.Reminder = ps.Reminder;
        st.BoardSyncEnabled = ps.BoardSyncEnabled;
        st.BoardSyncPopupDuringBreak = ps.BoardSyncPopupDuringBreak;
        st.BoardSyncFullScreenReminder = ps.BoardSyncFullScreenReminder;
        st.BoardSyncVoiceReminder = ps.BoardSyncVoiceReminder;
        st.BoardSyncAutoApply = ps.BoardSyncAutoApply;
        // ★ null = 这次下发/这个包没带本项（老客户端 / 随包通道）：保留本机原值。
        //   老版本发布端没有这个字段，反序列化后是 null，升级后不会被误关掉。
        if (ps.BoardSyncTeacherPolling.HasValue)
            st.BoardSyncTeacherPolling = ps.BoardSyncTeacherPolling.Value;

        // r264 播报打断两项：同样是「null = 这次没带」，保留本机原值（老发布端兼容）
        if (ps.VoiceBarEnabled.HasValue)
            st.VoiceBarEnabled = ps.VoiceBarEnabled.Value;
        if (ps.VoiceMuteAllowsAll.HasValue)
            st.VoiceMuteAllowsAll = ps.VoiceMuteAllowsAll.Value;

        // ★ 更新来源 + 同步根目录只在显式声明包含时才写，否则一律保留本机原值。
        if (ps.SourceGroupIncluded)
        {
            st.AutoUpdateEnabled = ps.AutoUpdateEnabled;
            st.UpdateSourceKind = ps.UpdateSourceKind;
            st.UpdateFolderPath = ps.UpdateFolderPath;
            st.UpdateFtpUrl = ps.UpdateFtpUrl;
            st.UpdateIntervalMinutes = ps.UpdateIntervalMinutes;
            st.UpdateStartupDelaySeconds = ps.UpdateStartupDelaySeconds;
            st.BoardSyncRoot = ps.BoardSyncRoot;
        }

        // r248 通知清理组：只在显式声明包含时才写。★ 保留期与「一刀切截止日」是两件事 ——
        //   前者是长期口径（教室机每天启动自查），后者是一次性指令（本次下发完就该清空）。
        //   所以截止日由调用方（SettingsPushService）在用完立刻擦掉，这里照样写进来。
        if (ps.NoticeCleanupIncluded)
        {
            st.NoticeTombstoneKeepDays = Math.Clamp(ps.NoticeTombstoneKeepDays, 0, 3650);
            st.NoticePurgeBefore = (ps.NoticePurgeBefore ?? "").Trim();
        }

        // r263 认班授权组：显式包含才写。★ 用掉记录一并清零 —— 新一次授权代表
        //   "管理员刚刚又批了一次"，一次性形态必须重新可用，否则下发的新授权等于摆设。
        if (ps.ClassKeyAuthIncluded)
        {
            st.ClassKeyAuthMode = ClassKeyService.NormalizeMode(ps.ClassKeyAuthMode);
            st.ClassKeyAuthUntil = (ps.ClassKeyAuthUntil ?? "").Trim();
            st.ClassKeyAuthRoles = (ps.ClassKeyAuthRoles ?? "").Trim();
            st.ClassKeyAuthClasses = (ps.ClassKeyAuthClasses ?? "").Trim();
            st.ClassKeyAuthRev = ps.ClassKeyAuthRev;
            st.ClassKeyAuthUsedAt = "";
            st.ClassKeyChangeClearBoard = ps.ClassKeyChangeClearBoard;
        }

        // r143 教学日历组：这里只写「开学日」（它在 settings.json 里）。
        // 校历本体住在 schedule.json，由调用方按代次判定后另写（见 ApplyCalendarToLocalSchedule）。
        if (includeCalendar && ps.CalendarIncluded && !string.IsNullOrWhiteSpace(ps.SemesterStartMonday))
            st.SemesterStartMonday = ps.SemesterStartMonday;
    }

    /// <summary>
    /// 把检查过的包写入本机。**写盘前自动备份**；本机手工调课（Source=manual）与
    /// 本班通知（Scope=local）一律保留。
    /// </summary>
    /// <param name="settingsByRev">
    /// 设置白名单是否按代次应用：
    /// <para><b>true（自动更新通道）</b>：本机无代次记录 → 全量应用；包代次更高 → 覆盖；否则不动本机设置。</para>
    /// <para><b>false（手动导入 / 默认）</b>：包带设置就一律覆盖本机，并把本机代次同步到包代次。</para>
    /// </param>
    public static ApplyResult Apply(InspectResult pkg, bool writeMeta = true, bool settingsByRev = false)
    {
        var res = new ApplyResult();
        if (pkg?.Schedule == null || pkg.Manifest == null)
        {
            res.Error = "没有可应用的数据包内容。";
            return res;
        }

        try
        {
            // 1) 备份（游客模式不落盘，也就无需备份）
            if (Store.EnablePersistence)
                res.BackupDir = Store.BackupNow("导入数据包 " + Path.GetFileName(pkg.Path));

            // 2) 底表：整份覆盖（包里是完整的 90 班底表）
            //    ★ r129：手动录入的班级不在包里（或包还是旧版本）时保留本机那份，否则一次自动更新
            //      就把用户手排的课表抹掉了。只保留「本机能查到它的课程设置」的班 —— 说明是在这台
            //      机器上手排的；从别的机器同步过来的手动班仍以包为准，发布端删了教室机也会跟着消失。
            var localSchedule = Store.LoadSchedule();
            pkg.Schedule.MergeManualFrom(localSchedule,
                c => Store.LoadScheduleTemplates().FindSetup(c.ClassName) != null);
            // r136：基础数据清单里的手动 / 已排除项也要并回，否则一次更新会把管理员手填的
            // 班级 / 科目 / 教师名单冲掉，人工排除（墓碑）的名字下次整理又活过来。
            pkg.Schedule.MergeBaseDataFrom(localSchedule);

            // r143 教学日历：校历是"整份 replacement"这条线上唯一需要单独裁决的东西。
            //   包里那份可能是老的（管理员改完校历后用「下发设置」推过一次，随后才发课表），
            //   这时候必须保留本机那份更新的，否则管理员刚推的调休会被静默冲回旧值。
            bool calendarAccept = true;
            int appliedCalRev = 0;
            if (pkg.Meta is { CalendarIncluded: true })
            {
                appliedCalRev = Store.LoadSettings().AppliedCalendarRev;
                if (pkg.Meta.CalendarRev <= appliedCalRev)
                {
                    calendarAccept = false;
                    pkg.Schedule.Calendar = localSchedule?.Calendar ?? new List<SchoolCalendarRule>();
                    res.Warnings.Add($"包内教学日历代次 {pkg.Meta.CalendarRev} 不高于本机已应用 "
                                   + $"{appliedCalRev}，已保留本机校历（多半是「下发设置」推过来的更新的那份）。");
                }
            }

            Store.SaveSchedule(pkg.Schedule);
            res.ClassCount = pkg.Schedule.Classes.Count;

            // 3) 调代覆盖：先按包声明的范围清理本机的 temp/remote，再加包内记录。
            //    临时课表本身是"整周快照"，所以这一段内没出现在包里的格子 = 该周没有调代课，
            //    必须回到底表原课程（= 取消调代）。basePatch（长期改课）不参与清除。
            //
            //    ★ 包声明 OverrideAuthoritative 时改为"清掉本机全部 temp/remote"：
            //      临时课表一周一份，source 里没有的周（更早的、中间的、将来的）同样属于
            //      "没有被这次同步覆盖到"，那些残留的调代标记也要一起取消，
            //      否则一旦翻到那几周的周视图，就会看到源数据里根本不存在的调代课。
            var local = Store.LoadOverrides();
            var (rf, rt) = ParseRange(pkg.Manifest.OverrideRange);

            // ★ 主机策略：本包是否连"本机手工调课"一起覆盖（旧包无此字段 → false → 保留）
            bool includeManual = pkg.Manifest.OverrideIncludeManual;

            // 「这一条要不要被本次同步处理」
            bool Hit(LessonOverride o)
            {
                if (IsImportSource(o)) return true;               // temp / remote：按包的规则清
                if (o.Source == "manual") return includeManual;    // 手工调课：看主机策略
                return false;                                      // basePatch 等：永远不动
            }

            // 命中范围：权威包 = 全部；否则 = 与包声明的区间有交集
            bool InScope(LessonOverride o)
            {
                if (pkg.Manifest.OverrideAuthoritative) return true;
                if (!rf.HasValue || !rt.HasValue) return false;
                if (!o.ValidFrom.HasValue || !o.ValidTo.HasValue) return true;   // 无区间的旧记录按命中算
                return o.ValidFrom.Value <= rt.Value && o.ValidTo.Value >= rf.Value;
            }

            string stamp = $"包 {pkg.Manifest.BuiltAt:MM-dd HH:mm}";
            int removed = 0, suspended = 0;

            foreach (var o in local.ToList())
            {
                if (!Hit(o) || !InScope(o)) continue;

                if (o.Source == "manual")
                {
                    // ★ 软覆盖：停用而不是删除。
                    //   教室机上的手工调课是老师的工作成果，删掉只能靠 20 份轮转备份找回，
                    //   而教室机现场没人会去翻备份。停用后不显示，策略改回去可一键恢复。
                    if (!o.Suspended)
                    {
                        o.Suspended = true;
                        o.SuspendedAt = DateTime.Now;
                        o.SuspendedBy = stamp;
                        suspended++;
                    }
                }
                else
                {
                    local.Remove(o);
                    removed++;
                }
            }

            if (pkg.Manifest.OverrideAuthoritative) res.AuthoritativeCleared = true;

            if (!pkg.Manifest.OverrideAuthoritative
                && !(rf.HasValue && rt.HasValue)
                && pkg.Overrides.Count == 0)
            {
                // 包里明确"这段时间没有调代课"，但没给范围 —— 不清（宁可留着让人看见，也不静默删数据）
                res.Warnings.Add("包内没有调代课且未标注生效范围，本机原有调代课未被清理。");
            }

            // 同 Key 去重后加入。
            // ★ 不能无差别 RemoveAll：被停用的手工记录若与包内记录同 Key，会被顺手吃掉，
            //   "可恢复"就凭空消失了。只清未停用的。
            foreach (var o in pkg.Overrides)
            {
                local.RemoveAll(x => x.Key == o.Key && !x.Suspended);
                local.Add(o);
            }

            Store.SaveOverrides(local);
            res.OverrideAdded = pkg.Overrides.Count;
            res.OverrideRemoved = removed;
            res.ManualSuspended = suspended;

            // 4) 通知：全校的覆盖，本班的保留
            if (pkg.Notices.Count > 0)
            {
                // ★ 用全量：旧的全校通知打墓碑而不是物理移除 ——
                //   晚到的旧数据包再拉一次时，物理删掉的会被重新加回来。
                var cur = Store.LoadNotificationsAll();
                foreach (var old in cur.Where(n => n.Scope == "school" && !n.Deleted).ToList())
                {
                    old.Deleted = true;
                    old.DeletedAt = DateTime.Now;
                }
                // 同 Id 的以包里的为准（复活而非重复追加）
                var byId = new Dictionary<string, Notification>();
                foreach (var x in cur) byId[x.Id] = x;
                // 白名单只读一次：一条通知一次文件解析，包大时是白白的重复 IO
                var droppedIds = new HashSet<string>(
                    Store.LoadDroppedNotices().Select(x => x.Id ?? "").Where(x => x.Length > 0),
                    StringComparer.Ordinal);
                foreach (var n in pkg.Notices)
                {
                    // ★ 本机管理员「彻底删除」过的通知不再随包回来（永不复活）。
                    //   代价：发布端若不改内容就重发同一条全校通知，id 不变 → 会被这里挡住。
                    if (droppedIds.Contains(n.Id)) continue;
                    n.Deleted = false;
                    n.DeletedAt = null;
                    if (byId.TryGetValue(n.Id, out var same)) cur.Remove(same);
                    cur.Add(n);
                    byId[n.Id] = n;
                }
                Store.SaveNotifications(cur);
                res.NoticeAdded = pkg.Notices.Count;
                res.NoticeKept = cur.Count(n => n.Scope != "school" && !n.Deleted);
            }

            // 4.5) 用户表（可选）：包里有就整份替换本机用户表
            //      ★ 关键保护：包里一个启用中的管理员都没有时拒绝应用 ——
            //        否则一旦发错一版，30 台机器同时再也没人能做管理操作，只能手工改 json 救回来。
            if (pkg.Users != null && pkg.Users.Users.Count > 0)
            {
                if (pkg.Users.AdminCount == 0)
                {
                    res.Warnings.Add("包内用户表里没有启用中的管理员，已忽略（保留本机用户表）。");
                }
                else if (AutoLoginWouldBreak(pkg.Users, out string why))
                {
                    // ★ 教室机靠 AutoLoginUser 开机直接进（通常是 local）。包里把这个账号删了、
                    //   停用了、或升成管理员，那 30 台机器会同时停在登录窗——而且没人值班，
                    //   课表就挂了。宁可这次名单不同步，也不能让机器开不了机。
                    res.Warnings.Add($"包内用户表会让本机开机后无法自动登录（{why}），已忽略（保留本机用户表）。"
                                   + "请在发布机的「用户管理」里确认开机账号仍然存在，且角色是班主任 / 科任老师 / 电教管理员（或本机已确认允许管理员自动登录）。");
                }
                else
                {
                    bool policyChanged = PolicyDiffers(Store.LoadUsers(), pkg.Users);
                    Store.SaveUsers(pkg.Users);
                    res.UserCount = pkg.Users.Users.Count;
                    res.PolicyApplied = policyChanged;

                    // 角色 / 停用状态 / 角色权限任一变化都要立刻重绑：
                    // 否则要重启才生效，更糟的是"自己已被降级却仍按旧权限操作"。
                    res.Identity = UserSession.Rebind(pkg.Users);
                }
            }

            // 5) 全局设置白名单（只写这几项，其余一律不动）
            if (writeMeta && pkg.Meta != null)
            {
                var st = Store.LoadSettings();
                bool touched = false;

                if (!string.IsNullOrWhiteSpace(pkg.Meta.SemesterStartMonday) &&
                    st.SemesterStartMonday != pkg.Meta.SemesterStartMonday &&
                    calendarAccept)   // r143：开学日和校历同一组，代次不让就用本机的
                {
                    st.SemesterStartMonday = pkg.Meta.SemesterStartMonday!;
                    touched = true;
                }

                // r143：本包的日历被采纳时抬高本机高水位，下次更旧的包就再也盖不回来。
                if (pkg.Meta is { CalendarIncluded: true } && calendarAccept &&
                    pkg.Meta.CalendarRev > st.AppliedCalendarRev)
                {
                    st.AppliedCalendarRev = pkg.Meta.CalendarRev;
                    touched = true;
                }
                if (!string.IsNullOrWhiteSpace(pkg.Meta.Theme) && st.Theme != pkg.Meta.Theme)
                {
                    st.Theme = pkg.Meta.Theme!;
                    touched = true;
                }
                // ★ 老包（不带 SettingsIncluded）才用 meta.Reminder 兜底覆盖。
                //   r113 起新包**不再携带提醒**（随包通道 Reminder=null、也不写 meta.Reminder），
                //   这段只剩"兼容 v1.0.15 之前导出的老包"一个用途。
                if (!pkg.Meta.SettingsIncluded && pkg.Meta.Reminder != null)
                {
                    st.Reminder = pkg.Meta.Reminder;
                    touched = true;
                }

                // ★ 设置白名单（SettingsIncluded=true 才有），按代次决定是否应用：
                //   settingsByRev=false（手动导入）：一律覆盖，本机代次同步到包代次。
                //   settingsByRev=true（自动更新）：本机无记录→全量应用；包代次更高→覆盖；否则跳过。
                if (pkg.Meta.SettingsIncluded && pkg.Meta.Settings is { } ps)
                {
                    bool apply = ShouldApplySettings(st.AppliedSettingsRev, pkg.Meta.SettingsRev,
                        settingsByRev, out string why);
                    res.SettingsReason = why;

                    if (apply)
                    {
                        ApplyPackageSettings(st, ps);
                        // ★ r113：只升不降。原来直接赋值，一个代次更小的包就能把本机高水位拉低，
                        //   下一次大代次的包又能覆盖一遍设置（现场代次在 37 与 242 之间锯齿）。
                        st.AppliedSettingsRev = Math.Max(st.AppliedSettingsRev, pkg.Meta.SettingsRev);
                        res.SettingsApplied = true;
                        touched = true;
                    }
                    else
                    {
                        res.Warnings.Add($"包内设置代次 {pkg.Meta.SettingsRev} 未高于本机 {st.AppliedSettingsRev}，"
                                       + "已保留本机设置（管理员需提升设置代次才会下发）。");
                    }
                }

                if (touched) Store.SaveSettings(st);
            }

            // 6) 数据来源标记为 Excel（离线版主通道），避免下次启动又被二一缓存盖回去
            var s2 = Store.LoadSettings();
            bool stChanged = false;
            if (s2.ScheduleSource != "Excel") { s2.ScheduleSource = "Excel"; stChanged = true; }

            // 记下"这个包声明的同步策略"，供教室机界面显示（教室机自己不编辑这个值）
            if (s2.PackageOverwriteManual != pkg.Manifest.OverrideIncludeManual)
            {
                s2.PackageOverwriteManual = pkg.Manifest.OverrideIncludeManual;
                stChanged = true;
            }

            if (stChanged) Store.SaveSettings(s2);

            if (!Store.EnablePersistence)
                res.Warnings.Add("当前为「游客模式」，改动不会保存，重启后失效。请用账号登录后再导入。");

            res.Ok = true;
            return res;
        }
        catch (Exception ex)
        {
            res.Error = "应用数据包失败：" + ex.Message;
            return res;
        }
    }

    static (DateOnly? from, DateOnly? to) ParseRange(string? range)
    {
        if (string.IsNullOrWhiteSpace(range)) return (null, null);

        // ★ 只能按 '~' 拆：日期本身含 '-'，用 Split('~','-') 会把 "2026-10-26~2026-11-01"
        //   拆成 ["2026","10","26","2026","11","01"]，解析出的区间完全错位，
        //   结果就是"本机旧调代课清不掉"。
        var parts = range.Split('~');
        if (parts.Length < 2) return (null, null);
        if (DateOnly.TryParse(parts[0].Trim(), out var f) && DateOnly.TryParse(parts[1].Trim(), out var t))
            return (f, t);
        return (null, null);
    }
}

// ======================================================================
//  包内数据契约
// ======================================================================

public class PackageManifest
{
    public int Schema { get; set; } = 1;
    public string Kind { get; set; } = "data";
    public DateTime BuiltAt { get; set; } = DateTime.Now;
    public string BuiltBy { get; set; } = "";
    public int ClassCount { get; set; }
    public int OverrideCount { get; set; }

    /// <summary>包内调代课覆盖的时间范围（yyyy-MM-dd~yyyy-MM-dd）；空 = 无调代课。</summary>
    public string OverrideRange { get; set; } = "";

    /// <summary>
    /// 本包对调代课是否"完整权威"：true 时导入方清掉本机全部 temp/remote 记录再写入包内记录
    /// （source 里没有的周 = 那一周没有调代课，旧的必须取消、还原底表）。
    /// 旧包没有该字段，反序列化后为 false → 退回"按区间清理"。
    /// </summary>
    public bool OverrideAuthoritative { get; set; }

    /// <summary>
    /// 是否连<b>本机手工调课</b>（Source=manual）一起覆盖。
    /// <para>true 时导入方把命中的手工调课标记为「已停用」（<see cref="LessonOverride.Suspended"/>），
    /// <b>不删除</b>，可由管理员在教室机上一键恢复。</para>
    /// <para><c>basePatch</c>（长期改课）任何时候都不参与清除。</para>
    /// <para>旧包没有该字段 → false → 保留手工调课（旧行为）。</para>
    /// </summary>
    public bool OverrideIncludeManual { get; set; }

    /// <summary>
    /// 内容版本号。**唯一的强制刷新手段**：策略开关变了但 Excel 没变时，
    /// 发布方把 Rev+1，摘要随之变化，各机才会重新 Apply。
    /// 旧包没有该字段 → 0。
    /// </summary>
    public int Rev { get; set; }

    /// <summary>包内用户表条目数（0 = 本包不带用户表，各机保持原样）。</summary>
    public int UserCount { get; set; }

    public int NoticeCount { get; set; }

    /// <summary>
    /// 整包摘要（对各文件 sha 再哈希）。
    /// 只改调代课时 schedule.json 的 sha 不变，必须用整包摘要才能检测到更新。
    /// </summary>
    public string DataSha256 { get; set; } = "";

    // ── 独立设置下发通道（与 data.cbpack 内的 meta 完全解耦）────────────────────
    // ★ manifest 不参与 DataSha256 计算，所以只改这里不会改变整包摘要 →
    //   教室机不会误判"课表有更新"去下载整包，真正做到"只下发设置"。

    /// <summary>本次清单是否携带独立下发的设置（false = 没下发过，行为不变）。</summary>
    public bool SettingsIncluded { get; set; }

    /// <summary>下发代次（仅用于展示与回执；是否应用由 <see cref="SettingsPushId"/> 决定）。</summary>
    public int SettingsRev { get; set; }

    /// <summary>
    /// 推送凭据：管理员每点一次「下发设置」生成新的 GUID。
    /// <para>教室机存 <c>LastSettingsPushId</c>，两者不同就应用——<b>不看代次大小</b>，
    /// 因此本机历史代次虚高也不会让下发失效（这正是 236 那类问题的解法）。</para>
    /// </summary>
    public string SettingsPushId { get; set; } = "";

    /// <summary>下发的设置内容（完整白名单，含更新来源组）。</summary>
    public PackageSettings? Settings { get; set; }

    // ── 代次重置指令（r144）────────────────────────────────────────────────
    // 教室机的代次是本地累加的数字，一旦虚高（恢复备份 / 换机 / 手改 settings.json），
    // 管理员再怎么下发都追不上，而且现场看不出错误。这条指令让教室机把自己的高水位清零。

    /// <summary>
    /// 一次性重置指令的令牌。教室机存 <c>LastRevResetId</c>，两者不同才执行一次。
    /// <para>★ 刻意<b>不</b>在下次普通下发时清掉：离线的教室机上线后还要能补执行，
    /// 幂等性靠令牌保证，不靠"这条字段还在不在"。</para>
    /// </summary>
    public string RevResetId { get; set; } = "";

    /// <summary>清零教室机的「已应用设置代次 + 已应用教学日历代次」。</summary>
    public bool RevResetApplied { get; set; }

    /// <summary>清空教室机记住的整包摘要（= 让它下次检查时重新下载一次课表包）。</summary>
    public bool RevResetPackage { get; set; }

    public List<PackageFile> Files { get; set; } = new();
}public class PackageFile
{
    public string Name { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>包内携带的全局设置（白名单，导入时只写这几项）。</summary>
public class PackageMeta
{
    public string SemesterStartMonday { get; set; } = "";
    public string Theme { get; set; } = "";
    public ReminderSettings? Reminder { get; set; }

    /// <summary>本包是否携带设置白名单（false = 老包，行为完全不变）。</summary>
    public bool SettingsIncluded { get; set; }

    /// <summary>
    /// 设置代次：发布端每次带设置导出时自增。教室机仅在「本机无记录」或「包代次更高」时应用。
    /// <para>独立于 <see cref="PackageManifest.Rev"/>（后者只在课表策略变化时自增，反映不了"只改了设置"）。</para>
    /// </summary>
    public int SettingsRev { get; set; }

    public PackageSettings? Settings { get; set; }

    /// <summary>
    /// r143：本包是否带「教学日历」代次（false = 老包，教室机一律按"包里那份更新"处理，即旧行为）。
    /// <para>校历本身随 schedule.json 走，这里只记"这一版的日历有多新"，
    /// 好让教室机判断：是要用包里的校历，还是保留「下发设置」推过来的那份更新的。</para>
    /// </summary>
    public bool CalendarIncluded { get; set; }

    /// <summary>
    /// 教学日历代次（开学日 + 调休/放假日的内容指纹驱动，内容没变就不涨）。
    /// <para>教室机只在 <c>CalendarRev &gt; AppliedCalendarRev</c> 时才用本包的校历覆盖本机。</para>
    /// </summary>
    public int CalendarRev { get; set; }
}
/// <summary>
/// 随包下发的设置白名单——只含"换台电脑也想一样"的项。
/// <para>★ 绝不含：密码 / FTP 凭据 / BoardSyncActorId（设备身份）/ 窗口布局 / 显示班级 /
/// 发布机身份与源目录 / 保存目录。本机私有项漏进包会串到 30 台机器上。</para>
/// </summary>
public class PackageSettings
{
    // 显示
    public int WeekStartDay { get; set; }
    public bool ShowPanelOnStart { get; set; }
    public bool AutoShowSchedule { get; set; }
    public bool AutoShowNotification { get; set; }
    public bool AutoShowHomework { get; set; }
    public bool AutoShowMissing { get; set; }
    public bool AutoShowNotice { get; set; }
    public bool DoodleRestoreOnStart { get; set; }
    public bool DoodleStartCollapsed { get; set; }

    // 提醒
    public ReminderSettings? Reminder { get; set; }

    // 自动更新来源（数据源路径 / 频率——部署到新机后不必再手填）
    public bool AutoUpdateEnabled { get; set; }
    public string UpdateSourceKind { get; set; } = "Off";
    public string UpdateFolderPath { get; set; } = "";
    public string UpdateFtpUrl { get; set; } = "";
    public int UpdateIntervalMinutes { get; set; } = 30;
    public int UpdateStartupDelaySeconds { get; set; } = 30;

    /// <summary>
    /// 本组「更新来源 + 同步根目录」字段是否随本次下发（<b>应用时用它决定要不要写这几项</b>）。
    /// <para>★ 随包通道恒为 false：教室机数据源路径常与发布机不同（一个走共享盘、一个走 FTP），
    /// 每次课表发布都把路径改掉会直接把更新通道掐死，且现场无从察觉。
    /// 这几项只允许管理员在「下发设置」面板里显式推送。</para>
    /// </summary>
    public bool SourceGroupIncluded { get; set; }

    // 班级内容同步开关（不带 ActorId / PollSeconds 这类本机项）
    public bool BoardSyncEnabled { get; set; }
    public string BoardSyncRoot { get; set; } = "";
    public bool BoardSyncPopupDuringBreak { get; set; }
    public bool BoardSyncFullScreenReminder { get; set; }
    public bool BoardSyncVoiceReminder { get; set; }
    public bool BoardSyncAutoApply { get; set; }

    /// <summary>
    /// 播报时是否在屏幕顶部显示「正在播报」小条（r264）。
    /// <para>★ 可空的理由同 <see cref="BoardSyncTeacherPolling"/>：老发布端没有这个字段，
    /// 反序列化后是 <c>null</c>，必须<b>保留本机原值</b> —— 否则老版本一次下发
    /// 就会把全校教室机的播报条悄悄关掉，而现场只会觉得"新功能没生效"。</para>
    /// </summary>
    public bool? VoiceBarEnabled { get; set; }

    /// <summary>
    /// 是否允许本机按「静音到下课」（r264）。可空理由同上。
    /// <para>默认允许：静音只影响本机出声，内容照样弹窗与上通知条，不丢信息。
    /// 管理员不希望教室机自行静音时，随本通道关掉即可。</para>
    /// </summary>
    public bool? VoiceMuteAllowsAll { get; set; }

    /// <summary>
    /// 教师机是否参与定时轮询。用可空 bool 是为了区分「明确下发 false」与「老包没这个字段」——
    /// 后者必须保留本机原值，否则老版本发布端一次下发就会把全校教师机轮询误关掉。
    /// </summary>
    public bool? BoardSyncTeacherPolling { get; set; }

    // ── 教学日历（校历 + 开学日，r143）──────────────────────────────────
    // ★ 为什么单独一组而不是塞进「显示 9 项」：校历写在 schedule.json 里，不在 settings.json。
    //   应用它等于跨文件写盘 + 立刻刷屏，跟"改几个开关"不是一回事，必须能单独勾选/单独回执。
    // ★ 开学日跟着这一组走：学校的"第几周"全靠它推算，只发调休不发开学日，教室机周次会对不上。

    /// <summary>本组是否随本次下发（false = 完全不动教室机的校历与开学日）。</summary>
    public bool CalendarIncluded { get; set; }

    /// <summary>
    /// 教学日历代次（内容指纹驱动，见 <see cref="AppSettings.CalendarPublishRev"/>）。
    /// <para>教室机要求 <c>&gt;= AppliedCalendarRev</c> 才写（同代次重发也算 —— 现场被改乱了要能推回去）。</para>
    /// </summary>
    public int CalendarRev { get; set; }

    /// <summary>开学那天（yyyy-MM-dd），不必是周一。</summary>
    public string SemesterStartMonday { get; set; } = "";

    /// <summary>校历规则（调休补课 / 放假）。</summary>
    public List<SchoolCalendarRule> Calendar { get; set; } = new();

    // ── 通知清理（r248）：彻底删除过期公告，一刀切 ─────────────────────

    /// <summary>本组是否随本次下发（false = 不动教室机的清理口径）。</summary>
    public bool NoticeCleanupIncluded { get; set; }

    /// <summary>
    /// 截止时间早于这一天（yyyy-MM-dd）的通知，在教室机上<b>彻底删除</b>并记入"
    /// 永不复活"白名单。留空 = 本次不删任何东西，只同步保留期。
    /// </summary>
    public string NoticePurgeBefore { get; set; } = "";

    /// <summary>墓碑保留天数（从撤下时间算，0 = 永不自动删）。</summary>
    public int NoticeTombstoneKeepDays { get; set; } = 15;

    // ── 本机认班授权（r263）：谁能改这台机器属于哪个班 ──────────────────
    // ★ 为什么这组走「下发设置」而不是随包：授权是临时的（限时 / 一次性），
    //   跟着课表包走会被"一次发布就改回去"，而且随包通道本来就故意不带本机身份类字段。

    /// <summary>本组是否随本次下发（false = 完全不动教室机的授权状态）。</summary>
    public bool ClassKeyAuthIncluded { get; set; }

    /// <summary>授权形态：off / timed / once / open（含义见 <c>AppSettings.ClassKeyAuthMode</c>）。</summary>
    public string ClassKeyAuthMode { get; set; } = "off";

    /// <summary>限时授权的截止时刻（yyyy-MM-dd HH:mm）；空 = 未设期限（按未授权处理）。</summary>
    public string ClassKeyAuthUntil { get; set; } = "";

    /// <summary>授权允许的角色（逗号分隔：admin,teacher,student）。</summary>
    public string ClassKeyAuthRoles { get; set; } = "";

    /// <summary>授权允许改成哪些班（逗号分隔）；空 = 不限。</summary>
    public string ClassKeyAuthClasses { get; set; } = "";

    /// <summary>授权代次（下发时自增，界面显示"这是第几次授权"）。</summary>
    public int ClassKeyAuthRev { get; set; }

    /// <summary>改班时默认清空本机板报（教室机的默认勾选状态；本机改班窗里仍可临时改）。</summary>
    public bool ClassKeyChangeClearBoard { get; set; } = true;
}
