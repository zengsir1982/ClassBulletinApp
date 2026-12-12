using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 认班变更回执：教室机写、发布端读（r263）。
///
/// <para>写：<c>status/c-&lt;设备Id&gt;.json</c>，每台只覆盖自己那份，<c>Seq</c> 递增、<c>History[0]</c> 是最新一条。
/// 读：把 <c>c-</c> 开头的回执列出来，只读这些文件（一般 0~十几份，不是 390 份）。</para>
///
/// <para>★ 与 <see cref="UpdateReceiptService"/> 各管一份文件，互不覆盖：
/// 更新回执回答「这台机停在哪个包」（每轮检查都写），认班回执回答「这台机被谁改成过哪个班」（低频）。
/// 两份都放在 <c>status/</c>，靠文件名前缀 <c>u-</c> / <c>c-</c> 区分。</para>
///
/// <para>★ 写回执失败<b>绝不允许</b>反过来让改班失败：调用方一律 try/catch，只把结果写进提示文案。</para>
/// </summary>
public static class ClassKeyReceiptService
{
    /// <summary>每台机保留的改班历史条数（一条约 200 字节，20 条 ≈ 4KB）。</summary>
    public const int MaxHistory = 20;

    /// <summary>单份回执超过这个大小直接当异常，不解析。</summary>
    const int MaxChars = 32 * 1024;

    static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>回执文件名（纯 ASCII；前缀 <c>c-</c> 与更新回执的 <c>u-</c> 区分）。</summary>
    public static string FileName(string actorId)
    {
        string safe = new string((actorId ?? "unknown").Where(char.IsAsciiLetterOrDigit).ToArray());
        if (safe.Length == 0) safe = "unknown";
        if (safe.Length > 48) safe = safe[..48];
        return "c-" + safe + ".json";
    }

    /// <summary>
    /// 追加一条改班记录：读回自己旧那份 → 插到最前 → 截断 → 序号 +1 → 写回。
    /// <para>旧文件坏了 / 读不到，就从 1 重新数（不抛异常，别让一份坏文件挡住改班）。</para>
    /// </summary>
    public static bool Write(IFeedSource src, ClassKeyChangeRecord rec, string actorId,
                             string? deviceName = null, string? appVersion = null)
    {
        if (!Store.EnablePersistence || rec == null || string.IsNullOrWhiteSpace(actorId)) return false;

        var old = ReadOwn(src, actorId);
        var receipt = new ClassKeyReceipt
        {
            Seq = (old?.Seq ?? 0) + 1,
            ActorId = actorId!,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName!,
            AppVersion = appVersion ?? "",
            CreatedAt = DateTime.Now,
            History = old?.History ?? new List<ClassKeyChangeRecord>()
        };

        receipt.History.Insert(0, rec);
        while (receipt.History.Count > MaxHistory) receipt.History.RemoveAt(receipt.History.Count - 1);

        src.WriteStatusOwn(FileName(actorId), JsonSerializer.Serialize(receipt, Opt));
        return true;
    }

    /// <summary>读本机自己那份回执；没有 / 坏了都返回 null。</summary>
    public static ClassKeyReceipt? ReadOwn(IFeedSource src, string actorId)
    {
        try
        {
            string? text = src.ReadStatus(FileName(actorId));
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxChars) return null;
            var r = JsonSerializer.Deserialize<ClassKeyReceipt>(text, Opt);
            if (r == null) return null;
            r.History ??= new List<ClassKeyChangeRecord>();
            return r;
        }
        catch { return null; }
    }

    /// <summary>发布端看到的一台机器（只带最新一条，界面点开再看历史）。</summary>
    public sealed class DeviceEntry
    {
        public string ActorId { get; set; } = "";

        /// <summary>别名 &gt; 机器名 &gt; 设备 Id。</summary>
        public string Name { get; set; } = "";

        public ClassKeyReceipt Receipt { get; set; } = new();

        /// <summary>最新一条改班记录（<c>History[0]</c>）。</summary>
        public ClassKeyChangeRecord? Latest => Receipt.History.FirstOrDefault();

        /// <summary>最近 24 小时内改过 —— 发布端要一眼能看见「这台刚被人动过」。</summary>
        public bool Recent { get; set; }

        /// <summary>一行摘要，给列表与详情共用。</summary>
        public string OneLine()
        {
            var l = Latest;
            if (l == null) return "（没有记录）";
            string from = string.IsNullOrWhiteSpace(l.From) ? "未认班" : l.From;
            string tail = l.ClearedBoard ? "，清空了旧班板报" : "，旧班板报保留";
            return $"{from} → {l.To}　{l.By}（{l.Role}）　{l.At}{tail}";
        }
    }

    /// <summary>
    /// 列出发布端能看到的所有认班回执，按最新一条的时间倒序。
    /// <para>★ 这是同步调用，可能因 SMB / FTP 超时阻塞，只许在后台线程调。
    /// 但只读 <c>c-</c> 开头的文件，数量一般是个位数。</para>
    /// </summary>
    public static (List<DeviceEntry> Items, bool Reachable, int Bad) Collect(IFeedSource src)
    {
        var items = new List<DeviceEntry>();
        if (src == null) return (items, false, 0);

        var (names, reachable) = src.ListStatusEx();
        if (!reachable) return (items, false, 0);

        var aliases = UpdateReceiptService.LoadAliases();
        int bad = 0;

        foreach (string name in names)
        {
            if (!name.StartsWith("c-", StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal)) continue;

            string? json = src.ReadStatus(name);
            if (json == null) continue;
            if (json.Length > MaxChars) { bad++; continue; }

            ClassKeyReceipt? r;
            try { r = JsonSerializer.Deserialize<ClassKeyReceipt>(json, Opt); }
            catch { r = null; }

            if (r == null || string.IsNullOrWhiteSpace(r.ActorId) ||
                r.History == null || r.History.Count == 0)
            {
                bad++;
                continue;
            }

            aliases.Names.TryGetValue(r.ActorId, out string? alias);
            string display = string.IsNullOrWhiteSpace(alias)
                ? (string.IsNullOrWhiteSpace(r.DeviceName) ? r.ActorId : r.DeviceName)
                : alias!;

            items.Add(new DeviceEntry
            {
                ActorId = r.ActorId,
                Name = display,
                Receipt = r,
                Recent = IsRecent(r.History[0].At)
            });
        }

        // 时间字符串是 yyyy-MM-dd HH:mm:ss，字典序即时间序；倒序 = 最新改过的排最前
        items.Sort((a, b) => string.Compare(b.Receipt.History[0].At ?? "", a.Receipt.History[0].At ?? "",
                                            StringComparison.Ordinal));
        return (items, true, bad);
    }

    static bool IsRecent(string? at)
    {
        if (string.IsNullOrWhiteSpace(at)) return false;
        if (!DateTime.TryParse(at, out var dt)) return false;
        return (DateTime.Now - dt).TotalHours <= 24;
    }
}
