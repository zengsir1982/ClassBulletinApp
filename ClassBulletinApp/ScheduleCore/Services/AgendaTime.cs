using System;
using System.Globalization;
using System.Text;

namespace ScheduleCore.Services;

/// <summary>
/// 日程时间的输入解析。★ 老师习惯手敲，不习惯在 288 项下拉里翻：
/// 「9:30」「09:30」「930」「9点30」「下午3:20」都要能认，认出来再统一成 HH:mm。
/// <para>★ 纯函数放这里而不是写在窗口里 —— 诊断可以直接断言各种写法，不用起界面。</para>
/// </summary>
public static class AgendaTime
{
    /// <summary>结束时间的「不设结束」项，界面直接用它当文案，避免两处写死。</summary>
    public const string NoEnd = "不设结束";

    /// <summary>
    /// 解析一条时间输入。空串：allowEmpty=true 时返回成功且值为 ""（表示不设）。
    /// 解析不出合法时间返回 false，由调用方提示，绝不静默塞一个 00:00。
    /// </summary>
    public static bool TryParse(string? raw, bool allowEmpty, out string hhmm)
    {
        hhmm = "";
        string s = Normalize(raw);
        if (s.Length == 0) return allowEmpty;
        if (string.Equals(s, NoEnd, StringComparison.Ordinal)) return allowEmpty;

        bool pm = false, am = false;
        foreach (var (prefix, isPm) in Prefixes)
        {
            if (!s.StartsWith(prefix, StringComparison.Ordinal)) continue;
            s = s.Substring(prefix.Length).Trim();
            if (isPm) pm = true; else am = true;
            break;
        }
        if (s.Length == 0) return false;

        // 「9点30」「9时30分」→ 统一成冒号，再按冒号切
        s = s.Replace('点', ':').Replace('时', ':').Replace("分", "").Replace("钟", "");

        int hour, minute = 0;
        int colon = s.IndexOf(':');
        if (colon >= 0)
        {
            string h = s.Substring(0, colon).Trim();
            string m = s.Substring(colon + 1).Trim();
            if (!TryInt(h, out hour)) return false;
            if (m.Length > 0 && !TryInt(m, out minute)) return false;
        }
        else
        {
            // 「930」「0930」这类不带分隔符的写法：3–4 位按 HHmm 拆，1–2 位当整点
            if (!TryInt(s, out int digits)) return false;
            if (s.Length > 4) return false;
            hour = s.Length <= 2 ? digits : digits / 100;
            minute = s.Length <= 2 ? 0 : digits % 100;
        }

        if (pm && hour < 12) hour += 12;
        if (am && hour == 12) hour = 0;          // 上午 12 点 = 00:xx
        if (hour < 0 || hour > 23 || minute < 0 || minute > 59) return false;

        hhmm = hour.ToString("00", CultureInfo.InvariantCulture)
             + ":" + minute.ToString("00", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>按分钟微调（↑↓ 键用）。输入不合法时返回原串，不动用户正在敲的内容。</summary>
    public static string Step(string? raw, int deltaMinutes)
    {
        if (!TryParse(raw, allowEmpty: false, out string hhmm)) return (raw ?? "").Trim();
        var p = hhmm.Split(':');
        int total = int.Parse(p[0], CultureInfo.InvariantCulture) * 60 + int.Parse(p[1], CultureInfo.InvariantCulture);
        total = ((total + deltaMinutes) % (24 * 60) + 24 * 60) % (24 * 60);
        return (total / 60).ToString("00", CultureInfo.InvariantCulture)
             + ":" + (total % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>分钟数（用于比较先后）。解析不出返回 -1。</summary>
    public static int Minutes(string? raw)
        => TryParse(raw, allowEmpty: false, out string hhmm) && hhmm.Length >= 4
            ? int.Parse(hhmm.Substring(0, 2), CultureInfo.InvariantCulture) * 60
              + int.Parse(hhmm.Substring(3, 2), CultureInfo.InvariantCulture)
            : -1;

    private static readonly (string Prefix, bool IsPm)[] Prefixes =
    {
        ("下午", true), ("晚上", true), ("傍晚", true), ("中午", true),
        ("上午", false), ("早上", false), ("凌晨", false)
    };

    private static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            sb.Append(ch switch
            {
                '：' => ':',
                '　' => ' ',
                _ => ch >= '０' && ch <= '９' ? (char)('0' + (ch - '０')) : ch
            });
        }
        return sb.ToString().Trim();
    }

    private static bool TryInt(string? s, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        foreach (char ch in s.Trim())
            if (ch < '0' || ch > '9') return false;
        return int.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
