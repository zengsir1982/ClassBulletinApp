using System;
using System.Windows;
using System.Windows.Media;
using ScheduleCore.Models;
// ★ 本项目 UseWindowsForms=true，System.Drawing / System.Windows.Forms 会进隐式 using，
//   直接写 Brush / Color / Application 会撞成 CS0104，必须显式指定到 WPF 那一支。
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace ClassBulletinApp;

/// <summary>
/// r232：把「用户自定义的桌面配色 / 设置卡片底色」落到 <see cref="Application.Resources"/> 上。
/// <para>★ 走的还是 <see cref="ThemeManager"/> 那条路：<c>Application.Resources["DeskBrush"]</c>
/// 直接赋值会<b>盖住</b> DesignTokens.xaml 里合并进来的同名键（直挂条目优先于 MergedDictionaries），
/// 所以 XAML 里所有 <c>{DynamicResource DeskBrush}</c> 会自动跟着换，一处不用改。</para>
/// <para>★ 清空（设为「跟随主题」）时必须 <c>Remove</c> 掉直挂条目，不能赋一个新画刷 ——
/// 否则主题里的 DeskBrush 永远被这条挡着，换配色方案也回不去。</para>
/// <para>★ 画刷都 <c>Freeze()</c>：这些是全局共享的，冻结之后 WPF 才能跨线程 / 走渲染快速路径。</para>
/// </summary>
public static class PaletteOverrides
{
    /// <summary>把设置里的自定义底色应用上去（无自定义项时自动清除覆盖）。</summary>
    public static void Apply(AppSettings? s)
    {
        var app = Application.Current;
        if (app == null) return;

        SetOrClear(app, "DeskBrush", Make(s?.DeskColor, s?.DeskColor2, s?.DeskGradientAngle ?? 90));
        SetOrClear(app, "CardBrush", Make(s?.CardColor, s?.CardColor2, s?.CardGradientAngle ?? 90));
        ApplyTopBarInk(app, s);
    }

    /// <summary>
    /// r233：桌面配色偏暗时，把顶栏 / 侧栏那几个前景键覆盖成浅色系（DynamicResource 自动刷全顶栏）；
    /// 浅色 / 未自定义时清掉覆盖，回落 DesignTokens 里的默认墨色。
    /// <para>★ 只动顶栏专属键（TitleBar*Brush），绝不碰全局 InkBrush —— 内容区白纸上的深色字必须保持原样。</para>
    /// </summary>
    private static void ApplyTopBarInk(Application app, AppSettings? s)
    {
        bool dark = DeskIsDark(s);
        SetOrClear(app, "TitleBarInkBrush",
            dark ? Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF5, 0xF9))) : null);
        SetOrClear(app, "TitleBarBodyBrush",
            dark ? Frozen(new SolidColorBrush(Color.FromRgb(0xD6, 0xDE, 0xE8))) : null);
        SetOrClear(app, "TitleBarMutedBrush",
            dark ? Frozen(new SolidColorBrush(Color.FromRgb(0xA8, 0xB4, 0xC4))) : null);
        SetOrClear(app, "TitleBarGlyphBrush",
            dark ? Frozen(new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF5))) : null);

        // 强调色（顶栏小方块 + 「我的课表 / 我的班级」文字）：亮底永远跟主题主色，
        // 暗底换浅蓝 —— 主题主色（#1E4FA3 这类深蓝）在深色桌面上只有 1.5:1，等于看不见。
        // ★ 这里永远直挂（不 Remove）：亮底时要跟住主题主色，主题切换后 Apply 会再算一遍。
        var accent = dark
            ? Frozen(new SolidColorBrush(Color.FromRgb(0x8F, 0xB8, 0xE8)))
            : (app.TryFindResource("PrimaryBrush") as Brush
               ?? Frozen(new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xA3))));
        app.Resources["TitleBarAccentBrush"] = accent;
    }

    /// <summary>是否有自定义桌面配色（决定「关闭外壳」时顶栏用自定义色还是资源管理器色）。</summary>
    public static bool HasDeskColor(AppSettings? s)
        => !string.IsNullOrWhiteSpace((s?.DeskColor ?? "").Trim());

    /// <summary>
    /// r233：桌面配色是否偏暗（顶栏 / 侧栏文字需要翻成浅色系，否则深底黑字看不见）。
    /// <para>★ 渐变取两端里<b>更暗的那端</b>判断 —— 保证渐变最暗处文字也可读，
    /// 宁可整条顶栏都用浅色字，也不让某一端彻底糊掉。</para>
    /// </summary>
    public static bool DeskIsDark(AppSettings? s)
    {
        string c1 = (s?.DeskColor ?? "").Trim();
        if (c1.Length == 0) return false;
        double l1 = Luma(Parse(c1, Colors.White));
        string c2 = (s?.DeskColor2 ?? "").Trim();
        if (c2.Length == 0) return l1 < 0.42;
        return Math.Min(l1, Luma(Parse(c2, Colors.White))) < 0.42;
    }

    /// <summary>近似相对亮度：0 = 纯黑，1 = 纯白（sRGB 加权，不动 gamma，够用了）。</summary>
    public static double Luma(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static void SetOrClear(Application app, string key, Brush? brush)
    {
        if (brush == null) app.Resources.Remove(key);
        else app.Resources[key] = brush;
    }

    /// <summary>
    /// 由两个色值 + 角度造画刷。第一色为空 = 返回 null（= 不覆盖，跟随主题）；
    /// 第二色为空 / 与第一色相同 = 纯色。
    /// </summary>
    public static Brush? Make(string? color1, string? color2, double angleDeg)
        => Make(color1, color2, angleDeg, 0xFF);

    /// <summary>
    /// 同上，但把两端的 alpha 统一压到 <paramref name="alpha"/>。
    /// <para>★ 玻璃外壳要用：外壳底色必须半透，否则顶栏那条半透明玻璃带底下是一块实色，
    /// 玻璃通透感会整个消失（自定义桌面配色的机器上最容易出这个）。</para>
    /// </summary>
    public static Brush? Make(string? color1, string? color2, double angleDeg, byte alpha)
    {
        string c1 = (color1 ?? "").Trim();
        if (c1.Length == 0) return null;

        var a = WithAlpha(Parse(c1, Colors.White), alpha);
        string c2 = (color2 ?? "").Trim();
        if (c2.Length == 0) return Frozen(new SolidColorBrush(a));

        var b = WithAlpha(Parse(c2, a), alpha);
        if (b == a) return Frozen(new SolidColorBrush(a));

        // WPF 的 StartPoint/EndPoint 是 0~1 的相对坐标：把角度换算成单位圆上的两个点。
        // 90° = 上到下（0,0 → 0,1），0° = 左到右，45° = 左上到右下。
        double rad = angleDeg * Math.PI / 180.0;
        double dx = Math.Cos(rad), dy = Math.Sin(rad);
        var brush = new LinearGradientBrush(a, b, new Point(0.5 - dx / 2, 0.5 - dy / 2), new Point(0.5 + dx / 2, 0.5 + dy / 2));
        return Frozen(brush);
    }

    private static Color WithAlpha(Color c, byte alpha)
        => alpha >= 0xFF ? Color.FromRgb(c.R, c.G, c.B) : Color.FromArgb(alpha, c.R, c.G, c.B);

    /// <summary>#RRGGBB / #AARRGGBB → Color；解析失败回退。</summary>
    public static Color Parse(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return (Color)ColorConverter.ConvertFromString(hex.Trim());
        }
        catch { }
        return fallback;
    }

    private static Brush Frozen(Brush b)
    {
        try { b.Freeze(); } catch { }
        return b;
    }
}
