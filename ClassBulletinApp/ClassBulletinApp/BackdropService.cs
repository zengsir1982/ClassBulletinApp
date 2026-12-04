using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 桌面背面服务：把「当天课表」「作业公示」「缺交作业名单」三张便签合成一张壁纸应用到桌面背景，
/// 并在课表 / 作业 / 名单内容变化、跨天时自动重绘（仅在实际已应用时才自动刷新，避免误改壁纸）。
/// </summary>
public static class BackdropService
{
    public static string OutputPath => Path.Combine(Store.AppDir, "desktop_backdrop.png");

    /// <summary>
    /// 主屏 DPI 缩放（物理像素 / 逻辑像素）。
    /// <para>壁纸按主屏<b>物理分辨率</b>画，悬浮便签按 <b>DIP</b> 画后由系统放大，
    /// 所以壁纸字号必须乘上这个比例，两者看起来才一样大（125% 缩放时不乘就会小一圈）。</para>
    /// </summary>
    public static double PrimaryDpiScale()
    {
        try
        {
            var sc = System.Windows.Forms.Screen.PrimaryScreen;
            double dip = System.Windows.SystemParameters.PrimaryScreenWidth;
            if (sc != null && dip > 1)
                return Math.Clamp(sc.Bounds.Width / dip, 0.75, 4.0);
        }
        catch { }
        return 1.0;
    }

    private static DispatcherTimer? _timer;
    private static DispatcherTimer? _debounce;
    private static string _lastSignature = "";
    private static bool _busy;
    private static bool _started;

    /// <summary>当前设置是否要求显示任一内容（课表 / 作业 / 缺交名单 / 自定义便签）。</summary>
    public static bool IsContentEnabled
    {
        get
        {
            var b = Store.LoadSettings().Backdrop ?? new BackdropSettings();
            return b.ShowSchedule || b.ShowHomework || b.ShowMissing || b.ShowAnyCustomNote();
        }
    }

    /// <summary>取出「要画到壁纸上」的自定义便签（按设置里的显示开关筛选）。</summary>
    internal static List<CustomNote> VisibleCustomNotes(AppSettings s, BackdropSettings b)
    {
        var res = new List<CustomNote>();
        if (b.CustomNotes == null || b.CustomNotes.Count == 0) return res;

        var all = s.CustomNotes ?? new List<CustomNote>();
        foreach (var note in all)
        {
            if (note == null || string.IsNullOrEmpty(note.Id)) continue;
            if (b.CustomNotes.TryGetValue(note.Id, out var entry) && entry != null && entry.Visible)
                res.Add(note);
        }
        return res;
    }

    /// <summary>当前桌面壁纸是否就是本程序生成的桌面背面图。</summary>
    public static bool IsApplied()
    {
        try
        {
            return string.Equals(WallpaperHelper.GetCurrentWallpaper(), OutputPath, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void Start()
    {
        if (_started) return;
        _started = true;
        // ★ 课表变化不立刻重绘桌面壁纸：重绘 = 按屏幕分辨率渲染整张图 + PNG 编码 + 设置系统壁纸，
        //   在教室一体机上要几百毫秒到一两秒，正好挡在"松手 → 看到调课结果"中间。
        //   改成 1.2 秒防抖：连续拖几次只画最后那一次，而且画的时候界面已经先给出结果了。
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _debounce.Tick += (_, _) => { _debounce?.Stop(); RefreshIfNeeded(); };
        AppEvents.ScheduleChanged += OnScheduleChangedDebounced;
        // ★ 远程变更单应用 / 一键确认走的是「写三份 JSON + 发事件」，
        //   绝不能在确认链里同步调 Apply()（整图渲染 + PNG + 设壁纸要 1 秒上下）。
        //   订阅作业 / 缺交两个 Changed，统一由 1.2s 防抖重绘兜底；Apply() 内部会更新
        //   _lastSignature，所以旧的显式 Apply 入口不会造成重复重绘。
        AppEvents.HomeworkChanged += OnScheduleChangedDebounced;
        AppEvents.MissingChanged += OnScheduleChangedDebounced;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _timer.Tick += (_, _) => RefreshIfNeeded();
        _timer.Start();
    }

    static void OnScheduleChangedDebounced()
    {
        if (_debounce == null) { RefreshIfNeeded(); return; }   // Start() 之前来的通知：直接刷
        _debounce.Stop();
        _debounce.Start();
    }

    /// <summary>课表变化 / 定时轮询时，若已应用到桌面则按内容签名判断是否需要重绘。</summary>
    public static void RefreshIfNeeded()
    {
        try
        {
            // 轻量模式前台保护：PPT / 白板全屏时绝不重绘壁纸。退出后由事件补一次。
            if (TeachingBusyService.IsBusy) return;
            if (!IsContentEnabled || !IsApplied()) return;
            string sig = ComputeSignature();
            if (sig == _lastSignature) return;
            Apply(silent: true);
        }
        catch { }
    }

    // ---------- 应用 / 清除 ----------
    /// <summary>按当前设置渲染并应用为桌面壁纸。</summary>
    public static bool Apply(bool silent, out string message)
    {
        message = "";
        if (_busy) return false;
        _busy = true;
        try
        {
            var s = Store.LoadSettings();
            var b = s.Backdrop ??= new BackdropSettings();

            // 作业位置统一由 Backdrop 保存，同时写回 homework.json 的 Layout，保证旧入口一致
            var board = Store.LoadHomework();
            if (b.HomeworkLayout == null && board != null)
                b.HomeworkLayout = board.Layout;   // 兼容旧数据：继承作业文件里的位置
            else if (b.HomeworkLayout != null && board != null)
                board.Layout = b.HomeworkLayout;

            if (!b.ShowSchedule && !b.ShowHomework && !b.ShowMissing
                && !b.ShowCountdown && !b.ShowDuty && !b.ShowNotice && !b.ShowAnyCustomNote())
            {
                Clear();
                message = "已关闭全部内容，桌面壁纸已恢复。";
                return true;
            }

            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen == null)
            {
                message = "无法获取主屏幕分辨率，应用桌面背景失败。";
                return false;
            }

            TodayResult? today = null;
            string title = "", dateText = "", weekText = "";
            if (b.ShowSchedule)
            {
                var built = BuildToday(s);
                if (built.HasValue)
                {
                    today = built.Value.Res;
                    title = built.Value.Title;
                    dateText = built.Value.DateText;
                    weekText = built.Value.WeekText;
                }
            }

            string? origin = string.IsNullOrWhiteSpace(s.SavedWallpaper) ? null : s.SavedWallpaper;

            var missing = b.ShowMissing ? Store.LoadMissingBoard() : null;
            var notes = VisibleCustomNotes(s, b);
            var countdown = b.ShowCountdown ? Store.LoadCountdown() : null;
            var duty = b.ShowDuty ? Store.LoadDuty() : null;
            // 事项便签只画「未撤下且未过期」的，和悬浮便签口径完全一致
            var notice = b.ShowNotice
                ? Store.LoadNotifications().Where(x => x.IsLive)
                       .OrderByDescending(x => x.Pinned)
                       .ThenBy(x => x.DueAt ?? DateTime.MaxValue)
                       .ThenByDescending(x => x.CreatedAt).ToList()
                : null;

            Directory.CreateDirectory(Store.AppDir);
            BackdropRenderer.RenderToPng(today, title, dateText, weekText,
                b.ShowHomework ? board : null, missing, notes, b,
                screen.Bounds.Width, screen.Bounds.Height, PrimaryDpiScale(), origin, OutputPath,
                countdown, duty, notice);

            // 首次应用前记录系统原壁纸，便于「清除」恢复
            var cur = WallpaperHelper.GetCurrentWallpaper();
            if (!string.Equals(cur, OutputPath, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(cur) && !string.Equals(cur, s.SavedWallpaper, StringComparison.OrdinalIgnoreCase))
            {
                s.SavedWallpaper = cur;
            }
            Store.SaveSettings(s);
            WallpaperHelper.SetWallpaper(OutputPath);
            _lastSignature = ComputeSignature();
            message = "已应用到桌面背景（" + string.Join(" + ",
                          new[]
                          {
                              b.ShowSchedule ? "当天课表" : null,
                              b.ShowHomework ? "作业公示" : null,
                              b.ShowMissing ? "缺交名单" : null,
                              b.ShowCountdown ? "倒计时" : null,
                              b.ShowDuty ? "值日生名单" : null,
                              b.ShowNotice ? "通知公告" : null,
                              notes.Count > 0 ? string.Join("、", notes.Select(n => string.IsNullOrWhiteSpace(n.Title) ? "自定义便签" : n.Title)) : null
                          }.Where(x => x != null)) + "）。";
            return true;
        }
        catch (Exception ex)
        {
            message = "应用桌面背景失败：" + ex.Message;
            return false;
        }
        finally
        {
            _busy = false;
        }
    }

    public static bool Apply(bool silent) => Apply(silent, out _);

    /// <summary>恢复系统原壁纸。</summary>
    public static void Clear()
    {
        try
        {
            var s = Store.LoadSettings();
            WallpaperHelper.SetWallpaper(string.IsNullOrEmpty(s.SavedWallpaper) ? "" : s.SavedWallpaper);
            _lastSignature = "";
        }
        catch { }
    }

    /// <summary>悬浮课表底部 / 托盘菜单：一键开关「当天课表显示在桌面背景」。</summary>
    public static bool ToggleSchedule(out string message)
    {
        var s = Store.LoadSettings();
        s.Backdrop ??= new BackdropSettings();
        bool turnOn = !s.Backdrop.ShowSchedule;
        s.Backdrop.ShowSchedule = turnOn;
        // 只切换「当天课表」这一项：作业公示是否一起显示由「显示设置」里的桌面背景区块独立控制
        Store.SaveSettings(s);

        bool ok = Apply(silent: false, out message);
        if (!ok && turnOn)
        {
            // 渲染失败时回滚开关，避免界面显示"已开启"但实际没有内容
            s.Backdrop.ShowSchedule = !turnOn;
            Store.SaveSettings(s);
        }
        return ok;
    }

    /// <summary>
    /// 悬浮课表底部 / 托盘菜单：一键开关「作业公示显示在桌面背景」。
    /// 翻转 Backdrop.ShowHomework 并按当前设置重绘（含缺交名单）。
    /// </summary>
    public static bool ToggleHomework(out string message)
    {
        var s = Store.LoadSettings();
        s.Backdrop ??= new BackdropSettings();
        bool turnOn = !s.Backdrop.ShowHomework;
        s.Backdrop.ShowHomework = turnOn;
        // 只切换「作业公示」这一项：当天课表 / 缺交名单是否一起显示由各自开关独立控制
        Store.SaveSettings(s);

        bool ok = Apply(silent: false, out message);
        if (!ok && turnOn)
        {
            s.Backdrop.ShowHomework = !turnOn;
            Store.SaveSettings(s);
        }
        return ok;
    }

    /// <summary>
    /// 缺交名单便签底部 / 托盘菜单：一键开关「缺交作业名单显示在桌面背景」。
    /// 翻转 Backdrop.ShowMissing 并按当前设置重绘。
    /// </summary>
    public static bool ToggleMissing(out string message)
    {
        var s = Store.LoadSettings();
        s.Backdrop ??= new BackdropSettings();
        bool turnOn = !s.Backdrop.ShowMissing;
        s.Backdrop.ShowMissing = turnOn;
        Store.SaveSettings(s);

        bool ok = Apply(silent: false, out message);
        if (!ok && turnOn)
        {
            s.Backdrop.ShowMissing = !turnOn;
            Store.SaveSettings(s);
        }
        return ok;
    }

    /// <summary>
    /// 预览 / 诊断：按当前设置渲染一张桌面背景图到指定路径（不修改系统壁纸）。
    /// 用于「应用前先看效果」，也便于自动化测试。
    /// </summary>
    public static bool RenderPreview(string outPath, int width, int height, out string message)
    {
        message = "";
        try
        {
            var s = Store.LoadSettings();
            var b = s.Backdrop ?? new BackdropSettings();
            var board = Store.LoadHomework();

            TodayResult? today = null;
            string title = "", dateText = "", weekText = "";
            if (b.ShowSchedule)
            {
                var built = BuildToday(s);
                if (built.HasValue)
                {
                    today = built.Value.Res;
                    title = built.Value.Title;
                    dateText = built.Value.DateText;
                    weekText = built.Value.WeekText;
                }
            }

            BackdropRenderer.RenderToPng(today, title, dateText, weekText,
                b.ShowHomework ? board : null,
                b.ShowMissing ? Store.LoadMissingBoard() : null,
                VisibleCustomNotes(s, b),
                b, width, height, PrimaryDpiScale(),
                string.IsNullOrWhiteSpace(s.SavedWallpaper) ? null : s.SavedWallpaper, outPath,
                b.ShowCountdown ? Store.LoadCountdown() : null,
                b.ShowDuty ? Store.LoadDuty() : null,
                b.ShowNotice
                    ? Store.LoadNotifications().Where(x => x.IsLive)
                           .OrderByDescending(x => x.Pinned)
                           .ThenBy(x => x.DueAt ?? DateTime.MaxValue)
                           .ThenByDescending(x => x.CreatedAt).ToList()
                    : null);
            message = "已生成桌面背景预览图：" + outPath;
            return true;
        }
        catch (Exception ex)
        {
            message = "生成预览图失败：" + ex.Message;
            return false;
        }
    }

    // ---------- 内容构建 ----------
    internal static (TodayResult Res, string Title, string DateText, string WeekText)? BuildToday(AppSettings s)
    {
        bool teacher = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
        var sf = teacher ? Store.LoadTeacherSchedule() : Store.LoadSchedule();
        string name = teacher ? s.SelectedTeacher : s.SelectedClass;
        if (sf == null || sf.Classes.Count == 0 || string.IsNullOrEmpty(name)) return null;

        var date = BoardBuilder.ResolveDisplayDate(s);
        List<LessonOverride>? overrides = null;
        if (teacher)
            overrides = TeacherOverrideApplier.BuildTeacherOverrides(sf, name, Store.LoadOverrides());

        var res = BoardBuilder.Build(name, s.SemesterStartMonday, sf, date, overrides,
                                     showAlternateWeek: s.ShowAlternateWeekLessons);
        string title = string.IsNullOrWhiteSpace(res.ClassName) ? name : res.ClassName;
        if (teacher && !string.IsNullOrWhiteSpace(title)) title = title + " 老师";
        // r133/r137：调休补课 / 放假的标签跟标题行一起画进背景，远看就知道「今天按第12周周三上课」
        string weekText = res.WeekLine;
        // r137 起 WeekLine 在调休日已经就是完整标签，别再拼一遍变成「按…上课　按…上课」
        if (!string.IsNullOrWhiteSpace(res.DayTag)
            && !weekText.EndsWith(res.DayTag, StringComparison.Ordinal))
            weekText += "　" + res.DayTag;
        return (res, title, res.DateText, weekText);
    }

    /// <summary>内容签名：用于判断是否真的需要重绘（日期 / 显示对象 / 课程内容任一变化）。</summary>
    private static string ComputeSignature()
    {
        try
        {
            var s = Store.LoadSettings();
            var b = s.Backdrop ?? new BackdropSettings();
            var sb = new StringBuilder();
            var dispDate = BoardBuilder.ResolveDisplayDate(s);
            // r133：校历改了（今天从"按周三"改成放假等）背景要重画，否则壁纸停在旧的课表上
            var calSchedule = Store.LoadSchedule();
            var calPlan = SchoolCalendar.Resolve(calSchedule, dispDate, s.SemesterStartMonday);
            sb.Append(s.ScheduleKind).Append('|').Append(s.SelectedClass).Append('|')
              .Append(s.SelectedTeacher).Append('|').Append(dispDate.ToString("yyyyMMdd"))
              .Append("|CAL").Append(calPlan.DayIdx).Append(',').Append(calPlan.IsOff).Append(',')
              .Append(calPlan.IsMakeup).Append(',').Append(calPlan.Note)
              // r135：课表作息改了也要重绘壁纸（否则节次时间停在旧值上）
              .Append("|BELL").Append(calSchedule?.Bell?.UpdatedAt?.Ticks.ToString() ?? "-")
              .Append(calSchedule?.Bell?.Name ?? "");
            foreach (var p in (calSchedule?.Bell?.Periods ?? new List<ScheduleCore.Models.PeriodTime>()).OrderBy(x => x.Index))
                sb.Append('#').Append(p.Index).Append(':').Append(p.TimeRange);
            foreach (var f in calSchedule?.Bell?.FixedSlots ?? new List<ScheduleCore.Models.FixedSlot>())
                sb.Append('@').Append(f.AfterPeriod).Append(':').Append(f.Name).Append(':').Append(f.TimeRange);

            sb.Append('|').Append(b.ShowSchedule).Append('|').Append(b.ShowHomework).Append('|').Append(b.ShowMissing)
              .Append('|').Append(b.ShowCountdown).Append('|').Append(b.ShowDuty)
              .Append('|').Append(b.ShowNotice)
              .Append('|').Append(b.ShowAnyCustomNote());

            // 倒计时 / 值日生：内容或样式一改就要重绘（否则壁纸停在旧天数上）
            if (b.ShowCountdown)
            {
                var cd = Store.LoadCountdown();
                sb.Append("|CD").Append(cd.Title).Append(cd.Theme).Append(cd.UpdatedAt.Ticks)
                  .Append(cd.TitleStyle?.Bold).Append(cd.TitleStyle?.Color).Append(cd.TitleStyle?.SizeLevel)
                  .Append(cd.ContentStyle?.Bold).Append(cd.ContentStyle?.Color).Append(cd.ContentStyle?.SizeLevel);
                foreach (var it in cd.SortedItems())
                    sb.Append('#').Append(it.Name).Append(',').Append(it.TargetDate).Append(',').Append(it.Note);
                var clay = b.CountdownLayout;
                sb.Append("|CL").Append(clay?.Anchor).Append(clay?.OffsetX).Append(clay?.OffsetY)
                  .Append(clay?.WidthRatio).Append(clay?.UseFixedSize).Append(clay?.FixedWidth).Append(clay?.FixedHeight);
            }

            if (b.ShowDuty)
            {
                var dt = Store.LoadDuty();
                sb.Append("|DT").Append(dt.Title).Append(dt.Theme).Append(dt.UpdatedAt.Ticks)
                  .Append(dt.TitleStyle?.Bold).Append(dt.TitleStyle?.Color).Append(dt.TitleStyle?.SizeLevel)
                  .Append(dt.ContentStyle?.Bold).Append(dt.ContentStyle?.Color).Append(dt.ContentStyle?.SizeLevel);
                foreach (var it in dt.SortedItems())
                    sb.Append('#').Append(it.Day).Append(',').Append(it.Duty).Append(',').Append(it.Names);
                var dlay = b.DutyLayout;
                sb.Append("|DL").Append(dlay?.Anchor).Append(dlay?.OffsetX).Append(dlay?.OffsetY)
                  .Append(dlay?.WidthRatio).Append(dlay?.UseFixedSize).Append(dlay?.FixedWidth).Append(dlay?.FixedHeight);
            }

            // 通知公告：内容 / 截止 / 置顶 / 文字格式任一变化都要重绘。
            // ★ r72 补上：以前签名里只有 ShowNotice 这个开关，改通知文字或格式壁纸会停在旧画面。
            if (b.ShowNotice)
            {
                var notice = Store.LoadNotifications().Where(x => x.IsLive)
                    .OrderByDescending(x => x.Pinned)
                    .ThenBy(x => x.DueAt ?? DateTime.MaxValue)
                    .ThenByDescending(x => x.CreatedAt);
                sb.Append("|NT");
                foreach (var n in notice)
                    sb.Append('#').Append(n.Id).Append(',').Append(n.Title).Append(',')
                      .Append(n.Content).Append(',').Append(n.DueText).Append(',').Append(n.Pinned)
                      .Append('~').Append(n.StyleSignature);
            }

            if (b.ShowSchedule)
            {
                var built = BuildToday(s);
                if (built.HasValue)
                {
                    foreach (var r in built.Value.Res.Rows)
                    {
                        sb.Append('#').Append(r.PeriodText).Append(r.TimeRange);
                        foreach (var l in r.Lessons)
                            sb.Append(l.DisplaySubject).Append(',').Append(l.Teacher).Append(',').Append(l.OverrideBadgeText);
                    }
                    var slay = b.ScheduleLayout;
                    sb.Append("|L").Append(slay?.Anchor).Append(slay?.OffsetX)
                      .Append(slay?.OffsetY).Append(slay?.WidthRatio)
                      .Append(slay?.UseFixedSize).Append(slay?.FixedWidth).Append(slay?.FixedHeight)
                      .Append("|ST").Append(b.ScheduleTheme);
                }
            }

            if (b.ShowHomework)
            {
                var board = Store.LoadHomework();
                if (board != null)
                {
                    sb.Append('|').Append(board.Title).Append(board.UpdatedAt.Ticks);
                    // 文本样式（加粗 / 颜色 / 字号档位）也纳入签名，改格式能触发重绘
                    // ★ 签名只算可见条目，墓碑不能让「相同的画面」被判定成变了而白白重绘
                    foreach (var it in board.LiveItems)
                        sb.Append('#').Append(it.Subject).Append(',').Append(it.Content)
                          .Append('~').Append(it.Bold).Append(it.Color).Append(it.SizeLevel);
                }
                var hwLay = b.HomeworkLayout ?? board?.Layout;
                sb.Append("|H").Append(hwLay?.Anchor).Append(hwLay?.OffsetX)
                  .Append(hwLay?.OffsetY).Append(hwLay?.WidthRatio)
                  .Append(hwLay?.UseFixedSize).Append(hwLay?.FixedWidth).Append(hwLay?.FixedHeight)
                  .Append("|T").Append(board?.Theme);
            }

            if (b.ShowMissing)
            {
                var mb = Store.LoadMissingBoard();
                sb.Append('|').Append(mb.Title).Append(mb.UpdatedAt.Ticks).Append("|MT").Append(mb.Theme);
                foreach (var m in mb.LiveItems)
                    sb.Append('@').Append(m.Subject).Append(',').Append(m.Students)
                      .Append('~').Append(m.Bold).Append(m.Color).Append(m.SizeLevel);

                var mlay = b.MissingLayout;
                sb.Append("|M").Append(mlay?.Anchor).Append(mlay?.OffsetX)
                  .Append(mlay?.OffsetY).Append(mlay?.WidthRatio)
                  .Append(mlay?.UseFixedSize).Append(mlay?.FixedWidth).Append(mlay?.FixedHeight);
            }

            // 自定义便签：内容 / 主题 / 位置任一变化都要重绘（含"哪几张在显示"这一开关状态）
            foreach (var n in VisibleCustomNotes(s, b))
            {
                var ent = b.EntryOf(n.Id);
                var lay = ent.Layout;
                sb.Append("|N").Append(n.Id).Append(',').Append(n.Title).Append(',').Append(n.Content)
                  .Append(',').Append(n.UpdatedAt.Ticks).Append(',').Append(n.Theme)
                  .Append(',').Append(n.Bold).Append(',').Append(n.Color).Append(',').Append(n.SizeLevel)
                  .Append('@').Append(lay?.Anchor).Append(lay?.OffsetX).Append(lay?.OffsetY)
                  .Append(lay?.WidthRatio).Append(lay?.UseFixedSize).Append(lay?.FixedWidth).Append(lay?.FixedHeight);
            }
            sb.Append("|NC").Append(b.CustomNotes?.Count ?? 0);

            return sb.ToString();
        }
        catch { return Guid.NewGuid().ToString(); }
    }
}
