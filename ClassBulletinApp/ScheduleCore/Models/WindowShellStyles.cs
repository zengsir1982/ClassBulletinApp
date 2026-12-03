namespace ScheduleCore.Models;

/// <summary>
/// 窗口外壳风格。<see cref="AppSettings.WindowShellStyle"/> 只认这三个值，
/// 其余（老配置、手改坏了）一律回落到 <see cref="Glass"/>。
/// <para>★ <b>standard</b> 是「保命档」：直角、无投影、纯白，观感等于 r230。
/// 机房老机器或投屏掉帧时，老师自己就能退回去，不用等我们发版。</para>
/// </summary>
public static class WindowShellStyles
{
    public const string Standard = "standard";
    public const string Glass = "glass";
    public const string Glow = "glow";

    public static string Normalize(string? value)
    {
        string s = (value ?? "").Trim().ToLowerInvariant();
        return s == Standard || s == Glow ? s : Glass;   // 不认识的当玻璃，至少别变成直角白板
    }

    public static string NameOf(string? value) => Normalize(value) switch
    {
        Standard => "标准",
        Glow => "动态光效",
        _ => "玻璃通透"
    };
}
