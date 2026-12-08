using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 通知的「彻底删除」：一次性把数据从 <c>notifications.json</c> 抹掉，并把 id 记进
/// <c>notifications_dropped.json</c> 白名单 —— 只删数据不记名单等于白删。
///
/// <para>三条入口共用一个收口：</para>
/// <list type="bullet">
/// <item>保留期到期（<c>retention</c>）：从<b>撤下时间</b> <see cref="Notification.DeletedAt"/> 起算，
/// 默认 15 天，0 = 永不自动删；</item>
/// <item>管理员手动（<c>manual</c>）：编辑窗里对「已过期 + 已撤下」的项执行，不走保留期；</item>
/// <item>管理员下发（<c>push</c>）：一刀切 —— 截止时间早于某个日期的通知全删。</item>
/// </list>
///
/// <para>★ 为什么删的时候还要 <c>Store.SaveNotifications</c> 而不是只改列表：编辑窗的
/// <c>Persist()</c> 会把 <c>_items</c> patch 回全量，两边必须写同一份文件，否则下一次保存又把它带回来。</para>
/// </summary>
public static class NotificationCleanupService
{
    /// <summary>
    /// 真正下刀的条件：已撤下、有撤下时间、且已经过 keepDays 天。
    /// <para>★ 公开成纯函数（不碰磁盘）是给诊断用的：留在这条线上的判据一旦被"优化"
    /// 成按截止时间算，过期半年的老数据一上线就被判到点可删，人工确认等于被绕过。</para>
    /// </summary>
    public static bool RetentionDue(Notification n, int keepDays, DateTime now)
    {
        if (keepDays <= 0) return false;                       // 0 = 永不自动删除
        if (!n.Deleted) return false;                          // 还在用的不能删
        if (n.Pinned) return false;                            // 置顶的一律不自动删（与一刀切同口径）
        var at = n.DeletedAt ?? n.CreatedAt;                   // 老数据没有 DeletedAt，退回创建时间
        return (now - at).TotalDays >= keepDays;
    }

    /// <summary>一刀切命中判定：<b>非置顶</b>且截止时间早于 <paramref name="before"/>（按日比）。</summary>
    public static bool HitsPurgeBefore(Notification n, DateTime before)
        => !n.Pinned && n.DueAt is DateTime d && d.Date < before.Date;

    /// <summary>
    /// 按保留期清墓碑。返回删掉的条数。
    /// <para>★ 只删「已撤下」的，不删光「已过期但还挂在便签上」的 —— 那种还在显示中，
    /// 老师随时可能延期继续用。</para>
    /// </summary>
    public static int PurgeByRetention(int keepDays, DateCheck? clock = null)
    {
        if (keepDays <= 0) return 0;
        var now = clock?.Invoke() ?? DateTime.Now;
        var all = Store.LoadNotificationsAll();
        var due = all.Where(x => RetentionDue(x, keepDays, now)).ToList();
        if (due.Count == 0) return 0;
        foreach (var n in due) all.Remove(n);
        Store.SaveNotifications(all);
        Remember(due, "retention", now);
        return due.Count;
    }

    /// <summary>
    /// 管理员手动彻底删除：**只对「已过期 + 已撤下」的项生效**。
    /// 还在显示中的、或过期但没撤下的，一律跳过 —— 这个按钮不该变成"顺手删掉别人的通知"。
    /// </summary>
    public static int DropManually(IEnumerable<string> ids)
    {
        var set = new HashSet<string>((ids ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()), StringComparer.Ordinal);
        if (set.Count == 0) return 0;
        var all = Store.LoadNotificationsAll();
        var hit = all.Where(x => set.Contains(x.Id) && x.Deleted && x.IsExpired).ToList();
        if (hit.Count == 0) return 0;
        foreach (var n in hit) all.Remove(n);
        Store.SaveNotifications(all);
        Remember(hit, "manual", DateTime.Now);
        return hit.Count;
    }

    /// <summary>
    /// 管理员下发的一刀切：截止时间早于 <paramref name="beforeDate"/>（yyyy-MM-dd）的通知全部删除。
    /// <para>★ 置顶的跳过：置顶的语义就是「到期也不撤」，不该被一次下发抹掉。</para>
    /// </summary>
    public static int PurgeBefore(string? beforeDate, DateCheck? clock = null)
    {
        if (!TryParseDate(beforeDate, out var before)) return 0;
        var now = clock?.Invoke() ?? DateTime.Now;
        var all = Store.LoadNotificationsAll();
        var hit = all.Where(x => HitsPurgeBefore(x, before)).ToList();
        if (hit.Count == 0) return 0;
        foreach (var n in hit) all.Remove(n);
        Store.SaveNotifications(all);
        Remember(hit, "push", now);
        return hit.Count;
    }

    /// <summary>同步链落地前的最后一道闸：把已彻底删除的 id 从待写列表里剔掉。</summary>
    public static List<Notification> FilterDropped(IEnumerable<Notification> src)
    {
        var list = src as List<Notification> ?? src.ToList();
        if (list.Count == 0) return list;
        var dropped = new HashSet<string>(Store.LoadDroppedNotices()
            .Select(x => x.Id ?? "").Where(x => x.Length > 0), StringComparer.Ordinal);
        if (dropped.Count == 0) return list;
        return list.Where(x => !dropped.Contains(x.Id)).ToList();
    }

    /// <summary>id 是否已被彻底删除。</summary>
    public static bool IsDropped(string? id) => Store.IsNoticeDropped(id);

    /// <summary>
    /// 把 id 从白名单里摘掉（撤销裁决 / 管理员明确要求恢复时用）。
    /// <para>不摘掉的话会出现"数据活着、名字却在黑名单里"的鬼状态：同 id 以后再也插不回来。</para>
    /// </summary>
    public static void Revive(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var dropped = Store.LoadDroppedNotices();
        int n = dropped.RemoveAll(x => string.Equals(x.Id, id.Trim(), StringComparison.Ordinal));
        if (n > 0) Store.SaveDroppedNotices(dropped);
    }

    /// <summary>启动时按本机设置扫一遍（0 = 不动）。</summary>
    public static int SweepOnStartup()
    {
        try
        {
            if (!Store.EnablePersistence) return 0;      // 游客 / 诊断模式绝不写盘
            var s = Store.LoadSettings();
            return PurgeByRetention(Math.Clamp(s.NoticeTombstoneKeepDays, 0, 3650));
        }
        catch { return 0; }
    }

    static bool _sweptOnce;

    /// <summary>启动扫一次就够：挂在刷新链 / 轮询上会反复写盘。诊断里 MainWindow 反复构造也只会跑第一次。</summary>
    public static int SweepOnStartupOnce()
    {
        if (_sweptOnce) return 0;
        _sweptOnce = true;
        return SweepOnStartup();
    }

    /// <summary>把删掉的一批记进白名单（已存在的不重复记）。</summary>
    static void Remember(List<Notification> removed, string reason, DateTime now)
    {
        if (removed.Count == 0) return;
        var dropped = Store.LoadDroppedNotices();
        var have = new HashSet<string>(dropped.Select(x => x.Id ?? ""), StringComparer.Ordinal);
        foreach (var n in removed)
        {
            if (string.IsNullOrWhiteSpace(n.Id) || !have.Add(n.Id)) continue;
            dropped.Add(new DroppedNotice
            {
                Id = n.Id,
                DroppedAt = now,
                Reason = reason,
                Preview = Trim(string.IsNullOrEmpty(n.Title) ? n.Content : n.Title)
            });
        }
        Store.SaveDroppedNotices(dropped);
    }

    static string Trim(string s)
    {
        var t = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= 40 ? t : t.Substring(0, 40) + "…";
    }

    /// <summary>yyyy-MM-dd 解析（也接受 yyyy/M/d）。空 / 非法一律当作"不清理"。</summary>
    public static bool TryParseDate(string? s, out DateTime date)
    {
        date = default;
        var v = (s ?? "").Trim();
        if (v.Length == 0) return false;
        if (DateTime.TryParse(v, out var d)) { date = d.Date; return true; }
        return false;
    }

    /// <summary>测试 / 诊断注入时钟用（生产传 null 即 DateTime.Now）。</summary>
    public delegate DateTime DateCheck();
}
