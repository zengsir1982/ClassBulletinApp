using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 课表更新回执：教室机写、发布端读。
///
/// <para>写：<c>status/u-&lt;ActorId&gt;.json</c>，每台只覆盖自己那份，Seq 递增。
/// 读：把每条回执和当前 manifest 比一次，得出「最新 / 版本落后 / 失败 / 失联 / 数据异常」。</para>
///
/// <para>★ 失联 ≠ 失败：数据源连不上时教室机根本写不了回执，那份「没有文件」只能说明「不知道」。
/// ★ 墙钟只用于显示：现场机器时间不准是常态，状态判定靠 Seq 与 TargetSha。</para>
/// </summary>
public static class UpdateReceiptService
{
    static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>单份回执超过这个大小直接当异常，不解析（共享盘上的文件谁都能写）。</summary>
    const int MaxReceiptChars = 16 * 1024;

    static string AliasPath => Path.Combine(Store.AppDir, "receipt-aliases.json");
    static string SeenPath => Path.Combine(Store.AppDir, "receipt-seen.json");
    static string ArchivePath => Path.Combine(Store.AppDir, "receipt-archives.json");

    /// <summary>把所有来源不可信的文本压成一行短串（去控制符、限长）。</summary>
    public static string ClampText(string? text, int max = 64)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (char ch in text.Trim())
        {
            if (sb.Length >= max) break;
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 教室机本机绑定班级（权威键取 <see cref="BoardSyncService.LockedClassKey"/>）。
    /// 只用于回执展示与按班核对「哪些班级已上线」，<b>不参与订单匹配</b>。
    /// </summary>
    public static (string Key, string Name) LocalBinding(AppSettings? s = null)
    {
        try
        {
            s ??= Store.LoadSettings();
            string key = BoardSyncService.LockedClassKey(s);
            if (key.Length == 0) return ("", "");
            string name = key;
            try
            {
                var classes = ClassKeyService.ScheduleClasses();
                string? hit = classes.FirstOrDefault(c => ScheduleCore.Grades.GradeConst.SameClass(c, key));
                if (!string.IsNullOrWhiteSpace(hit)) name = hit!;
                string sel = (s.SelectedClass ?? "").Trim();
                if (sel.Length > 0 && ScheduleCore.Grades.GradeConst.SameClass(sel, key)) name = sel;
            }
            catch { }
            return (ClampText(key, 64), ClampText(name, 64));
        }
        catch { return ("", ""); }
    }

    // =====================================================================
    //  教室机侧：写
    // =====================================================================

    /// <summary>回执文件名（纯 ASCII，ActorId 本身已是十六进制串）。</summary>
    public static string FileName(string actorId)
    {
        string safe = new string((actorId ?? "unknown").Where(char.IsAsciiLetterOrDigit).ToArray());
        if (safe.Length == 0) safe = "unknown";
        if (safe.Length > 48) safe = safe[..48];
        return "u-" + safe + ".json";
    }

    /// <summary>
    /// 写一份回执。读回自己旧那份拿 Seq（跨重装 / 恢复备份时 Seq 会倒退，发布端据此报警）。
    /// ★ 调用方负责 try/catch：写回执失败绝不能反过来让更新失败。
    /// </summary>
    public static long Write(IFeedSource src, UpdateReceipt r, DateTime? createdAt = null)
    {
        if (!Store.EnablePersistence) return r.Seq;   // 游客模式不写盘，也不假装上报

        string name = FileName(r.ActorId);
        long prev = 0;
        try
        {
            var oldText = src.ReadStatus(name);
            if (!string.IsNullOrWhiteSpace(oldText) && oldText.Length <= MaxReceiptChars)
            {
                var old = JsonSerializer.Deserialize<UpdateReceipt>(oldText, Opt);
                if (old != null) prev = Math.Max(0, old.Seq);
            }
        }
        catch { /* 旧回执坏了就从 1 重新数，不当成写失败 */ }

        r.Seq = prev + 1;
        if (string.IsNullOrWhiteSpace(r.ReceiptId)) r.ReceiptId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(r.DeviceName)) r.DeviceName = Environment.MachineName;
        r.CreatedAt = createdAt ?? DateTime.Now;   // 诊断可指定旧时间造「失联」场景；生产恒为现在
        // 教室机回执自动带上本机绑定班级（老回执缺字段读取端照旧兼容）
        try
        {
            if (string.IsNullOrWhiteSpace(r.ClassKey))
            {
                var (ck, cn) = LocalBinding();
                if (ck.Length > 0)
                {
                    r.ClassKey = ck;
                    r.ClassName = cn.Length > 0 ? cn : ck;
                }
            }
            else if (string.IsNullOrWhiteSpace(r.ClassName)) r.ClassName = r.ClassKey;
        }
        catch { }

        src.WriteStatusOwn(name, JsonSerializer.Serialize(r, Opt));
        return r.Seq;
    }

    /// <summary>读本机上一份回执的写入时间（心跳节流用）；读不到返回 null。</summary>
    public static DateTime? LastWrittenAt(IFeedSource src, string actorId)
    {
        try
        {
            var text = src.ReadStatus(FileName(actorId));
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxReceiptChars) return null;
            var old = JsonSerializer.Deserialize<UpdateReceipt>(text, Opt);
            return old?.CreatedAt;
        }
        catch { return null; }
    }

    /// <summary>把异常消息压成一行人话：去掉路径、账号、地址与完整异常栈。</summary>
    public static string SafeReason(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = text.Split('\n', '\r')[0].Trim();
        s = Regex.Replace(s, @"[A-Za-z]:\\[^\s，,；;）)]+", "<路径>");
        s = Regex.Replace(s, @"(?i)(ftp|https?)://[^\s，,；;）)]+", "<地址>");
        s = Regex.Replace(s, @"(?i)(password|pwd|密码)\s*[=:：]\s*\S+", "$1=<已隐藏>");
        if (s.Length > 180) s = s[..180] + "…";
        return s;
    }

    /// <summary>按更新流程的出错文本归一个机器可判的码。</summary>
    public static string ReasonCode(string? message)
    {
        string s = message ?? "";
        if (s.Contains("高于本程序支持", StringComparison.Ordinal)) return "SCHEMA_NEW";
        if (s.Contains("下载失败", StringComparison.Ordinal)) return "DOWNLOAD_FAIL";
        if (s.Contains("数据包无效", StringComparison.Ordinal) || s.Contains("校验", StringComparison.Ordinal))
            return "VERIFY_FAIL";
        if (s.Contains("应用失败", StringComparison.Ordinal)) return "APPLY_FAIL";
        if (s.Contains("manifest", StringComparison.OrdinalIgnoreCase) || s.Contains("检查失败", StringComparison.Ordinal))
            return "CHECK_FAIL";
        return "UNKNOWN";
    }

    // =====================================================================
    //  发布端侧：读 + 判定
    // =====================================================================

    /// <summary>一台机的判定结果。</summary>
    public class DeviceStatus
    {
        public string ActorId { get; set; } = "";
        public string Name { get; set; } = "";         // 别名 > 机器名 > ActorId
        public string? Alias { get; set; }
        public string Code { get; set; } = "missing"; // latest | behind | failed | stale | invalid
        public string Label { get; set; } = "未上报";
        public string Detail { get; set; } = "";
        public string Reason { get; set; } = "";
        public UpdateReceipt? Receipt { get; set; }

        /// <summary>本机上报的绑定班级（未上报为空；旧回执没有这两个字段）。</summary>
        public string ClassKey { get; set; } = "";
        public string ClassName { get; set; } = "";

        /// <summary>发布端本地归档标记（仅隐藏，不删远端回执文件）。</summary>
        public bool Archived { get; set; }
        public DateTime? ArchivedAt { get; set; }
        public string ArchivedBy { get; set; } = "";
        public string ArchiveNote { get; set; } = "";
    }

    public class Summary
    {
        public int Total, Latest, Behind, Failed, Stale;

        /// <summary>已归档（仅发布端本地隐藏，不回显到分母）。</summary>
        public int Archived;

        /// <summary>已上线班级数（有非失联、未归档机台上报绑定班级的班级去重数）。</summary>
        public int OnlineClasses;

        /// <summary>已知全校班级数（取发布端课表班级；课表缺失时退化为已上报班级去重数）。</summary>
        public int KnownClasses;

        /// <summary>
        /// r153：数据源的 <c>status/</c> 到底读到了没有。
        /// <para>false = 连不上（网络 / 共享名 / 权限），<b>不是</b>「没有回执」——
        /// 界面必须分开说，否则共享盘掉线时会误导成「一台都没上报」。</para>
        /// </summary>
        public bool Reachable = true;
    }

    /// <summary>
    /// 汇总发布端看到的所有回执。<paramref name="currentSha"/> = 当前 manifest 的 DataSha256。
    /// <para>只读远端；别名与「上次见到的 Seq」存在发布机本地，不随包下发。</para>
    /// </summary>
    public static (Summary Summary, List<DeviceStatus> Devices) Collect(
        IFeedSource src, string currentSha, int intervalMinutes, bool persistSeen = true)
    {
        var aliases = LoadAliases();
        var seen = LoadSeen();
        var archives = LoadArchives();
        bool archivesDirty = false;
        var devices = new List<DeviceStatus>();
        var now = new Dictionary<string, long>();
        var sum = new Summary();

        int staleMinutes = Math.Max(60, Math.Max(1, intervalMinutes) * 2);

        var (statusNames, reachable) = src.ListStatusEx();
        sum.Reachable = reachable;

        foreach (string name in statusNames)
        {
            if (!name.StartsWith("u-", StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal)) continue;

            string? json = src.ReadStatus(name);
            if (json == null) continue;
            if (json.Length > MaxReceiptChars)
            {
                sum.Failed++;
                devices.Add(new DeviceStatus
                {
                    ActorId = name, Name = name, Code = "invalid", Label = "数据异常",
                    Detail = "回执文件过大，已忽略。"
                });
                continue;
            }

            UpdateReceipt? r;
            try { r = JsonSerializer.Deserialize<UpdateReceipt>(json, Opt); }
            catch { r = null; }
            if (r == null || string.IsNullOrWhiteSpace(r.ActorId))
            {
                sum.Failed++;
                devices.Add(new DeviceStatus
                {
                    ActorId = name, Name = name, Code = "invalid", Label = "数据异常",
                    Detail = "回执内容无法解析（可能写了一半或被人改过）。"
                });
                continue;
            }

            aliases.Names.TryGetValue(r.ActorId, out string? alias);
            string display = string.IsNullOrWhiteSpace(alias)
                ? (string.IsNullOrWhiteSpace(r.DeviceName) ? r.ActorId : r.DeviceName)
                : alias!;

            string cKey = ClampText(r.ClassKey, 64);
            string cName = ClampText(r.ClassName, 64);
            if (cName.Length == 0) cName = cKey;
            var d = new DeviceStatus
            {
                ActorId = r.ActorId, Alias = alias, Name = display, Receipt = r,
                ClassKey = cKey, ClassName = cName
            };
            // 归档机：一有新回执（ReceiptId 变化或 Seq 前进）就自动取消归档复活，绝不漏机
            if (archives.Entries.TryGetValue(r.ActorId, out var arc))
            {
                bool fresh = (!string.IsNullOrEmpty(arc.ReceiptId)
                              && !string.Equals(arc.ReceiptId, r.ReceiptId ?? "", StringComparison.Ordinal))
                             || r.Seq > arc.Seq;
                if (fresh)
                {
                    archives.Entries.Remove(r.ActorId);
                    archivesDirty = true;
                }
                else
                {
                    d.Archived = true;
                    d.ArchivedAt = arc.ArchivedAt;
                    d.ArchivedBy = arc.ArchivedBy;
                    d.ArchiveNote = arc.Note;
                }
            }
            string sha = r.TargetSha ?? "";
            string state = (r.State ?? "checked").ToLowerInvariant();
            double ageMin = (DateTime.UtcNow - r.CreatedAt.ToUniversalTime()).TotalMinutes;

            // ① 明确的失败最优先 —— 哪怕它也是旧包，先看错误
            if (state == "failed")
            {
                d.Code = "failed";
                d.Label = "失败";
                d.Detail = string.IsNullOrEmpty(r.ReasonCode) ? "本机检查 / 更新失败" : r.ReasonCode;
                d.Reason = r.ReasonText;
                sum.Failed++;
            }
            // ② Seq 倒退：恢复备份 / 换了机器，这份回执已经不能代表当前设备
            else if (seen.TryGetValue(r.ActorId, out long lastSeq) && r.Seq < lastSeq)
            {
                d.Code = "invalid";
                d.Label = "序号倒退";
                d.Detail = "本机回执从 " + lastSeq + " 退回 " + r.Seq + "（可能恢复了备份）";
                sum.Failed++;
            }
            // ③ 超过两个检查周期没有任何新回执 = 失联（不是失败，是「不知道」）
            else if (ageMin > staleMinutes)
            {
                d.Code = "stale";
                d.Label = "失联";
                d.Detail = "距上次上报 " + Math.Round(ageMin) + " 分钟（阈值 " + staleMinutes + " 分钟）";
                sum.Stale++;
            }
            // ④ 回的是别的包 —— 在线，只是还没拉到这次发布的版本
            else if (!string.IsNullOrWhiteSpace(currentSha) &&
                     !string.Equals(sha, currentSha, StringComparison.OrdinalIgnoreCase))
            {
                d.Code = "behind";
                d.Label = "版本落后";
                d.Detail = "本机停在 " + (r.TargetBuiltAt == default ? "未知" : r.TargetBuiltAt.ToString("MM-dd HH:mm"))
                           + " 的包";
                sum.Behind++;
            }
            // ⑤ 回的就是当前包，且这次没报失败
            else if (string.IsNullOrWhiteSpace(sha))
            {
                d.Code = "invalid";
                d.Label = "数据异常";
                d.Detail = "回执没有记录目标包摘要";
                sum.Failed++;
            }
            else
            {
                d.Code = "latest";
                d.Label = "最新";
                d.Detail = state == "applied"
                    ? "已应用 " + r.TargetBuiltAt.ToString("MM-dd HH:mm") + " 的版本"
                    : "已核对，内容无变化";
                sum.Latest++;
            }

            if (d.Archived)
            {
                // 归档机从「共 X 台 / 已上线班级」分母排除，但保留在列表里可切「显示已归档」查看
                switch (d.Code)
                {
                    case "failed": case "invalid": sum.Failed--; break;
                    case "stale": sum.Stale--; break;
                    case "behind": sum.Behind--; break;
                    case "latest": sum.Latest--; break;
                }
                sum.Archived++;
            }

            now[r.ActorId] = Math.Max(r.Seq, seen.TryGetValue(r.ActorId, out var prevSeq) ? prevSeq : 0);
            devices.Add(d);
        }

        devices.Sort((a, b) =>
        {
            int rank(string c) => c switch { "failed" => 0, "invalid" => 1, "stale" => 2, "behind" => 3, _ => 4 };
            int x = rank(a.Code).CompareTo(rank(b.Code));
            return x != 0 ? x : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        sum.Total = devices.Count(x => !x.Archived);

        // 按班级维度统计「已上线班级 X / Y」（仅未归档、非失联、带绑定班级的上报）
        var online = new List<string>();
        foreach (var dv in devices)
        {
            if (dv.Archived || dv.Receipt == null) continue;
            if (dv.Code == "stale" || dv.ClassKey.Length == 0) continue;
            if (!online.Any(c => ScheduleCore.Grades.GradeConst.SameClass(c, dv.ClassKey)))
                online.Add(dv.ClassName.Length > 0 ? dv.ClassName : dv.ClassKey);
        }
        sum.OnlineClasses = online.Count;
        int known = 0;
        try { known = ClassKeyService.ScheduleClasses().Count; } catch { known = 0; }
        if (known == 0)
        {
            var reported = new List<string>();
            foreach (var dv in devices)
            {
                if (dv.ClassKey.Length == 0) continue;
                if (!reported.Any(c => ScheduleCore.Grades.GradeConst.SameClass(c, dv.ClassKey)))
                    reported.Add(dv.ClassKey);
            }
            known = reported.Count;
        }
        sum.KnownClasses = known;

        if (persistSeen && Store.EnablePersistence)
        {
            SaveSeen(now);
            if (archivesDirty) SaveArchives(archives);
        }
        return (sum, devices);
    }

    // =====================================================================
    //  发布端本地：别名表 / 高水位序号
    // =====================================================================

    public static UpdateReceiptAliases LoadAliases()
    {
        try
        {
            if (!File.Exists(AliasPath)) return new UpdateReceiptAliases();
            var a = JsonSerializer.Deserialize<UpdateReceiptAliases>(File.ReadAllText(AliasPath), Opt)
                    ?? new UpdateReceiptAliases();
            a.Names ??= new Dictionary<string, string>();
            return a;
        }
        catch { return new UpdateReceiptAliases(); }
    }

    public static bool SaveAlias(string actorId, string alias)
    {
        if (!Store.EnablePersistence || string.IsNullOrWhiteSpace(actorId)) return false;
        try
        {
            var a = LoadAliases();
            alias = alias.Trim();
            if (alias.Length == 0) a.Names.Remove(actorId);
            else a.Names[actorId] = alias;
            File.WriteAllText(AliasPath, JsonSerializer.Serialize(a, Opt), new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    // =====================================================================
    //  发布端本地：失联教室机归档（仅记忽略标记，不删 status/u-*.json）
    // =====================================================================

    public static UpdateReceiptArchives LoadArchives()
    {
        try
        {
            if (!File.Exists(ArchivePath)) return new UpdateReceiptArchives();
            var a = JsonSerializer.Deserialize<UpdateReceiptArchives>(File.ReadAllText(ArchivePath), Opt)
                    ?? new UpdateReceiptArchives();
            a.Entries ??= new Dictionary<string, UpdateReceiptArchiveEntry>();
            return a;
        }
        catch { return new UpdateReceiptArchives(); }
    }

    public static bool SaveArchives(UpdateReceiptArchives a)
    {
        if (!Store.EnablePersistence) return false;
        try
        {
            Directory.CreateDirectory(Store.AppDir);
            File.WriteAllText(ArchivePath, JsonSerializer.Serialize(a, Opt), new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    /// <summary>归档一台失联教室机（只在本机记忽略标记；新回执到达自动复活）。</summary>
    public static bool Archive(string actorId, long seq, string receiptId, string by, string note = "")
    {
        if (!Store.EnablePersistence || string.IsNullOrWhiteSpace(actorId)) return false;
        var a = LoadArchives();
        a.Entries[actorId] = new UpdateReceiptArchiveEntry
        {
            ActorId = actorId,
            Seq = seq,
            ReceiptId = receiptId ?? "",
            ArchivedAt = DateTime.Now,
            ArchivedBy = ClampText(by, 40),
            Note = ClampText(note, 120)
        };
        return SaveArchives(a);
    }

    public static bool Unarchive(string actorId)
    {
        if (!Store.EnablePersistence || string.IsNullOrWhiteSpace(actorId)) return false;
        var a = LoadArchives();
        if (!a.Entries.Remove(actorId)) return false;
        return SaveArchives(a);
    }

    static Dictionary<string, long> LoadSeen()
    {
        try
        {
            if (!File.Exists(SeenPath)) return new Dictionary<string, long>();
            return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(SeenPath), Opt)
                   ?? new Dictionary<string, long>();
        }
        catch { return new Dictionary<string, long>(); }
    }

    static void SaveSeen(Dictionary<string, long> now)
    {
        try
        {
            // 合并而不是覆盖：本次没回执的机器仍记住上次 Seq，等它回来还能识别倒退
            var all = LoadSeen();
            foreach (var kv in now) all[kv.Key] = kv.Value;
            File.WriteAllText(SeenPath, JsonSerializer.Serialize(all, Opt), new UTF8Encoding(false));
        }
        catch { }
    }
}
