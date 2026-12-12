using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 「静音到下课」的唯一决策点：算时长、判权限、写审计。
/// <para>★ 为什么单独一个类：这条动作有四个入口（顶部播报条、全屏裁决窗上的小喇叭、
/// 提醒卡上的小喇叭、全局热键 <c>Ctrl+Shift+M</c>）。四处各写一份「静音多久、准不准、
/// 记给谁」，早晚出现「同一个手势在不同窗口静音时长不一样」这种查不出来的怪事。</para>
/// </summary>
internal static class VoiceMute
{
    /// <summary>没课可参照时的兜底时长。</summary>
    private static readonly TimeSpan Fallback = TimeSpan.FromMinutes(30);

    /// <summary>静音时长上限（防止课表时间异常时算出个几小时的静音）。</summary>
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(6);

    /// <summary>本机是否允许「静音到下课」（管理员可随下发关掉）。</summary>
    internal static bool Allowed
    {
        get
        {
            try { return Store.LoadSettings().VoiceMuteAllowsAll; }
            catch { return true; }
        }
    }

    /// <summary>当前按静音的人 / 身份（写进本机审计）。</summary>
    internal static string By
    {
        get
        {
            try
            {
                string c = UserSession.Caption;
                return string.IsNullOrWhiteSpace(c) ? "本机" : c;
            }
            catch { return "本机"; }
        }
    }

    /// <summary>
    /// 静音时长：设置里填了分钟就按分钟；否则「到本节课下课」。
    /// <para>正在上课 → 到这一节下课；还没到第一节 / 已经放学 / 读不到课表 → 30 分钟。</para>
    /// </summary>
    internal static TimeSpan Duration()
    {
        TimeSpan? end = CurrentClassEnd();
        if (end.HasValue)
        {
            var d = end.Value - DateTime.Now.TimeOfDay;
            if (d > TimeSpan.FromMinutes(1)) return d > MaxDuration ? MaxDuration : d;
        }

        try
        {
            int m = Store.LoadSettings().VoiceMuteMinutes;
            if (m > 0) return TimeSpan.FromMinutes(Math.Clamp(m, 1, 720));
        }
        catch { }

        return Fallback;
    }

    /// <summary>
    /// 按下静音：不允许时降到「只停这一句」，返回实际做了哪种动作。
    /// <para>★ 不允许静音时不要弹「没有权限」的对话框：老师只是想让声音停下，
    /// 停不了就退化成单击效果即可，不值得为它打断手上的事。</para>
    /// </summary>
    /// <param name="active">是否真的进入静音（false = 只停了当前这一句）。</param>
    /// <param name="until">静音截止时刻（未静音时为 null）。</param>
    internal static void MuteNow(out bool active, out DateTime? until)
    {
        if (!Allowed)
        {
            VoiceSpeaker.Stop();
            active = false;
            until = null;
            return;
        }

        var span = Duration();
        string by = By;
        VoiceSpeaker.Mute(span, by);

        until = DateTime.Now + span;
        active = true;
        WriteAudit(by, until.Value);
    }

    /// <summary>静音到点 / 手动解除时的收尾（目前只负责刷新界面，不写盘）。</summary>
    internal static void End() => VoiceSpeaker.Unmute();

    /// <summary>给用户看的一句话，如「静音到 11:35」「静音 30 分钟」。</summary>
    internal static string Describe(DateTime? until)
    {
        if (until == null) return "静音中";
        var left = until.Value - DateTime.Now;
        if (left <= TimeSpan.Zero) return "静音已结束";

        // 到的是「下课时刻」还是「N 分钟后」，两种文案都说得通；这里优先说时刻，更好核对
        return until.Value.Date == DateTime.Today
            ? $"静音到 {until.Value:HH:mm}"
            : $"静音到 {until.Value:M月d日 HH:mm}";
    }

    /// <summary>按钮 / 热键的悬停说明（说清楚单击与长按是两件事）。</summary>
    internal static string Hint => Allowed
        ? "单击：停这一句　·　长按 600ms：静音到下课"
        : "单击：停这一句（本机已关闭静音功能）";

    private static void WriteAudit(string by, DateTime until)
    {
        try
        {
            var s = Store.LoadSettings();
            s.LastVoiceMuteBy = by;
            s.LastVoiceMuteAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            Store.SaveSettings(s);
        }
        catch { }
    }

    /// <summary>
    /// 本节课的下课时刻（当天课表里「now 落在哪一节的区间内」那一节的结束时间）。
    /// <para>落不进任何一节（课间 / 课前 / 放学后）时返回 null，由调用方退回兜底时长。
    /// ★ 与 <c>ReminderService.CollectSlots</c> 同一套取数口径：教师模式读教师个人课表，
    /// 否则读当前显示班级，行的时间区间来自 <c>row.TimeRange</c>（"08:00-08:45"）。</para>
    /// </summary>
    private static TimeSpan? CurrentClassEnd()
    {
        try
        {
            var s = Store.LoadSettings();
            bool teacher = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
            var schedule = teacher ? Store.LoadTeacherSchedule() : Store.LoadSchedule();
            string name = teacher ? s.SelectedTeacher : s.SelectedClass;
            if (schedule == null || string.IsNullOrEmpty(name)) return null;

            var date = BoardBuilder.ResolveDisplayDate(s);
            List<LessonOverride>? ov = teacher
                ? TeacherOverrideApplier.BuildTeacherOverrides(schedule, name, Store.LoadOverrides())
                : null;
            var res = BoardBuilder.Build(name, s.SemesterStartMonday, schedule, date, ov,
                                         showAlternateWeek: false);

            var now = DateTime.Now.TimeOfDay;
            foreach (var row in res.Rows)
            {
                if (row.IsFixed || row.Period <= 0 || string.IsNullOrWhiteSpace(row.TimeRange)) continue;
                var parts = row.TimeRange.Split('-');
                if (parts.Length != 2) continue;
                if (!TimeSpan.TryParse(parts[0].Trim(), out var st)) continue;
                if (!TimeSpan.TryParse(parts[1].Trim(), out var en)) continue;
                if (now >= st && now < en) return en;
            }
        }
        catch { }
        return null;
    }
}
