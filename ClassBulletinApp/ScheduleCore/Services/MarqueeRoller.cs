using System;
using System.Collections.Generic;
using System.Text;

namespace ScheduleCore.Services;

/// <summary>
/// 「按轮滚」跑马灯的纯逻辑：一行文本无限横向滚动，滚完一批再换下一批。
/// <para>★ 与分屏方案的区别：没有页码、没有定格、没有翻页计时器 —— 字始终在滚，
/// 只是每一轮的「一批通知」按实际宽度凑出来，避免只看到两条、也避免一圈几分钟。</para>
/// <para>★ 纯字符串 / 集合逻辑，不碰 UI：宽度由调用方以委托注入，
/// <c>--ui-check</c> 可以用假宽度验证轮次规则。</para>
/// </summary>
public static class MarqueeRoller
{
    /// <summary>
    /// 正文里的硬换行 / 连续空白 → 单个空格。
    /// <para>★ 这是「后半截被截掉」的唯一真因：通知编辑窗允许回车，而 WPF 会把
    /// <c>Run</c> 里的 <c>\r\n</c> 画成第二行，单行高的条子用 ClipToBounds 直接裁掉它。
    /// 横向动画只动 X，不压平就永远滚不出来。</para>
    /// </summary>
    public static string Flatten(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool gap = false;
        foreach (char ch in s)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == ' ' || ch == '\u3000' || ch == '\u00A0')
            {
                gap = true;
                continue;
            }
            if (gap && sb.Length > 0) sb.Append(' ');
            gap = false;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 从候选项里凑一轮：按给定宽度累加，不超过 <paramref name="maxWidth"/>。
    /// <para>★ 至少取一条，而且单条超宽时<b>原样保留、不截断</b> —— 宁可这一轮多滚一会儿，
    /// 也不能再把文案截掉。剩余的自然排到下一轮。</para>
    /// </summary>
    /// <param name="items">已排好序的候选（置顶在前，其余按游标轮转）。</param>
    /// <param name="widthOf">每项加上「标题：」后的像素宽度。</param>
    /// <param name="maxWidth">这一轮的文本宽度上限（已扣掉「另有 N 条」的预留宽度）。</param>
    /// <param name="separatorWidth">条目之间的分隔符宽度。</param>
    public static List<T> TakeRound<T>(IReadOnlyList<T> items, Func<T, double> widthOf,
        double maxWidth, double separatorWidth = 0)
    {
        var picked = new List<T>();
        if (items == null || items.Count == 0 || widthOf == null) return picked;

        double total = 0;
        if (maxWidth <= 8) maxWidth = 8;
        for (int i = 0; i < items.Count; i++)
        {
            double w = Math.Max(0, widthOf(items[i]));
            if (picked.Count > 0) w += separatorWidth;
            if (picked.Count > 0 && total + w > maxWidth) break;
            picked.Add(items[i]);
            total += w;
        }
        return picked;
    }

    /// <summary>
    /// 把清单排成「置顶永远在前 + 普通项从游标处绕回」的候选序列。
    /// <para>★ 置顶通知每轮都排第一：老师置顶 = 这条必须长期挂着，不能被轮转压到后面。
    /// 普通项靠游标逐轮后移，第 20 条也终会轮到。</para>
    /// </summary>
    public static List<T> Rotate<T>(IReadOnlyList<T> ordered, Func<T, bool> isPinned, int cursor)
    {
        var result = new List<T>();
        var rest = new List<T>();
        if (ordered == null) return result;

        foreach (var item in ordered)
        {
            if (isPinned != null && isPinned(item)) result.Add(item);
            else rest.Add(item);
        }
        if (rest.Count == 0) return result;

        int start = ((cursor % rest.Count) + rest.Count) % rest.Count;
        for (int i = 0; i < rest.Count; i++) result.Add(rest[(start + i) % rest.Count]);
        return result;
    }
}
