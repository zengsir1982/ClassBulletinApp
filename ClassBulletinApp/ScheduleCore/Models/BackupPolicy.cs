using System;

namespace ScheduleCore.Models;

/// <summary>
/// 备份容量治理策略：份数 + 总字节双上限、内容去重开关。
/// <para>null = 按设备预设（教室机 / 教师机），便于旧 settings.json 兼容与「恢复默认」。</para>
/// </summary>
public sealed class BackupPolicy
{
    /// <summary>超出份数 / 容量时静默清理旧自动快照（手动与受保护备份永不删）。</summary>
    public bool AutoPrune { get; set; } = true;

    public int CoreKeepCount { get; set; } = 10;
    public long CoreMaxBytes { get; set; } = 30L * 1024 * 1024;

    public int SeatKeepCount { get; set; } = 10;
    public long SeatMaxBytes { get; set; } = 8L * 1024 * 1024;
    public bool SeatDedup { get; set; } = true;

    public int GradeKeepCount { get; set; } = 2;
    public long GradeMaxBytes { get; set; } = 20L * 1024 * 1024;
    public bool GradeGzip { get; set; } = true;

    /// <summary>未来独立插件：所有插件备份池合计上限 / 单插件上限。</summary>
    public long PluginPoolMaxBytes { get; set; } = 20L * 1024 * 1024;
    public long PerPluginMaxBytes { get; set; } = 5L * 1024 * 1024;

    /// <summary>教室机（轻量）预设：空间优先。</summary>
    public static BackupPolicy Classroom => new();

    /// <summary>教师机预设：回溯历史更久，上限更宽。</summary>
    public static BackupPolicy Teacher => new()
    {
        CoreKeepCount = 20,
        CoreMaxBytes = 60L * 1024 * 1024,
        SeatKeepCount = 20,
        GradeKeepCount = 5,
        GradeMaxBytes = 100L * 1024 * 1024,
        PluginPoolMaxBytes = 40L * 1024 * 1024,
        PerPluginMaxBytes = 10L * 1024 * 1024,
    };

    public BackupPolicy Clone() => (BackupPolicy)MemberwiseClone();

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.#") + " MB";
    }
}
