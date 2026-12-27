using System;
using System.Runtime.InteropServices;
using System.Windows;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 课堂浮层的位置 / 尺寸计算（纯函数 + 屏幕工作区换算）。
/// <para>基准口径（v0.3 效果图）：占课件所在屏工作区的 90%，居中；屏幕较小（如 1024×768 投影）时保底
/// 1024×640 但不超出工作区。单列出来是为了 <c>--ui-check</c> 能直接给矩形断言，不必真上多屏。</para>
/// </summary>
internal static class ClassroomOverlayLayout
{
    internal const double Ratio = 0.90;
    internal const double MinWidth = 1024;
    internal const double MinHeight = 640;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    /// <summary>工作区（DIP）→ 浮层窗口矩形（DIP）：90% 居中、保底 1024×640、不超出工作区。</summary>
    internal static Rect ComputeBounds(Rect workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return workArea;

        double w = Math.Round(workArea.Width * Ratio);
        double h = Math.Round(workArea.Height * Ratio);
        if (w < MinWidth) w = Math.Min(workArea.Width, MinWidth);
        if (h < MinHeight) h = Math.Min(workArea.Height, MinHeight);
        w = Math.Min(w, workArea.Width);
        h = Math.Min(h, workArea.Height);

        double x = workArea.X + Math.Round((workArea.Width - w) / 2);
        double y = workArea.Y + Math.Round((workArea.Height - h) / 2);
        return new Rect(x, y, w, h);
    }

    /// <summary>某个窗口所在显示器的工作区（DIP）。句柄为 0 时退回主屏。</summary>
    internal static Rect WorkAreaDipOf(IntPtr hwnd) => MonitorRectDip(hwnd, workArea: true);

    /// <summary>r346：某个窗口所在显示器的整屏矩形（DIP，含任务栏）；全屏态用。句柄为 0 时退回主屏。</summary>
    internal static Rect ScreenBoundsDipOf(IntPtr hwnd) => MonitorRectDip(hwnd, workArea: false);

    static Rect MonitorRectDip(IntPtr hwnd, bool workArea)
    {
        try
        {
            var scr = hwnd != IntPtr.Zero
                ? System.Windows.Forms.Screen.FromHandle(hwnd)
                : System.Windows.Forms.Screen.PrimaryScreen;
            if (scr == null)
                return workArea
                    ? SystemParameters.WorkArea
                    : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);

            double scale = 1.0;
            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    if (dpi >= 72) scale = dpi / 96.0;
                }
                else
                {
                    // 主屏：用系统 DPI（与 WPF 的 DIP 口径一致）
                    scale = SystemParameters.WorkArea.Width > 0
                        ? System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea.Width / SystemParameters.WorkArea.Width
                        : 1.0;
                    if (scale <= 0.5 || scale > 4) scale = 1.0;
                }
            }
            catch { scale = 1.0; }
            if (scale <= 0) scale = 1.0;

            var a = workArea ? scr.WorkingArea : scr.Bounds;
            return new Rect(a.Left / scale, a.Top / scale, a.Width / scale, a.Height / scale);
        }
        catch
        {
            return workArea
                ? SystemParameters.WorkArea
                : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }
    }

    /// <summary>r346：把记住的窗口矩形夹回工作区（不超出、不跑到屏外）。</summary>
    internal static Rect ClampToWorkArea(Rect r, Rect workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return r;
        double w = Math.Min(r.Width, workArea.Width), h = Math.Min(r.Height, workArea.Height);
        double x = Math.Clamp(r.X, workArea.Left, Math.Max(workArea.Left, workArea.Right - w));
        double y = Math.Clamp(r.Y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - h));
        return new Rect(x, y, w, h);
    }

    /// <summary>
    /// r346：拖浮层边 / 角缩放（纯函数，诊断直接测）。
    /// <para><paramref name="flags"/>：1 左 / 2 右 / 4 上 / 8 下（角 = 横纵按位或）；<paramref name="dx"/><paramref name="dy"/> 为屏幕位移（DIP）。
    /// 最小 <see cref="MinWidth"/>×<see cref="MinHeight"/>（工作区不够大时按工作区），最大不超出工作区。</para>
    /// </summary>
    internal static Rect ResizeBounds(Rect start, int flags, double dx, double dy, Rect workArea)
    {
        double minW = Math.Min(MinWidth, workArea.Width), minH = Math.Min(MinHeight, workArea.Height);
        double l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
        if ((flags & 1) != 0) l = Math.Clamp(start.Left + dx, workArea.Left, Math.Max(workArea.Left, r - minW));
        if ((flags & 2) != 0) r = Math.Clamp(start.Right + dx, Math.Min(workArea.Right, l + minW), workArea.Right);
        if ((flags & 4) != 0) t = Math.Clamp(start.Top + dy, workArea.Top, Math.Max(workArea.Top, b - minH));
        if ((flags & 8) != 0) b = Math.Clamp(start.Bottom + dy, Math.Min(workArea.Bottom, t + minH), workArea.Bottom);
        return new Rect(l, t, Math.Max(0, r - l), Math.Max(0, b - t));
    }
}

/// <summary>
/// r335 课堂浮层服务：全程序唯一的浮层窗口 + 权限 / 模块复核 + 收起还焦点。
/// <para><b>三个入口共用这一处</b>：全局热键 <c>Ctrl+Alt+S</c>、右下「考勤点评」把手、悬浮课表「💺 座位 / 📊 成绩」胶囊。
/// 入口只负责把页签告诉这里，能不能开、开哪一段、失败给什么文案都由这里统一判断。</para>
/// <para><b>页签</b>：<c>seat</c> / <c>attendance</c> / <c>review</c> / <c>grades</c>；传 <c>""</c>（热键）或 <c>"seat"</c>（座位胶囊 / 把手）
/// 时按「上次停留的座位家族子模式优先，默认考勤」解析。</para>
/// </summary>
internal static class ClassroomOverlayService
{
    internal const string TabSeat = "seat";
    internal const string TabAttendance = "attendance";
    internal const string TabReview = "review";
    internal const string TabGrades = "grades";

    static ClassroomOverlayWindow? _win;

    /// <summary>浮层当前是否开着。</summary>
    internal static bool IsOpen => _win != null && _win.IsVisible;

    /// <summary>r346：展示悬浮窗当前是否开着（与课堂浮层同级的另一块面：可置顶 / 可最小化回把手）。</summary>
    internal static bool IsDisplayOpen => SeatDisplayFloatWindow.IsOpen;

    /// <summary>r346：任一浮层开着（课堂浮层或展示悬浮窗）→ 右下「考勤点评」把手让位。</summary>
    internal static bool IsAnyOpen => IsOpen || IsDisplayOpen;

    /// <summary>浮层收起之后（主窗据此重载自己的页面实例，避免看到浮层改之前的旧数据）。</summary>
    internal static event Action? Hidden;

    /// <summary>浮层相关设置被改了（把手上的右键「隐藏把手」、改键后）：设置页勾选 / 热键状态文字跟着刷新。</summary>
    internal static event Action? SettingsChanged;

    internal static void RaiseSettingsChanged()
    {
        try { SettingsChanged?.Invoke(); } catch { }
    }

    internal static bool IsKnownTab(string? tab)
        => tab is TabSeat or TabAttendance or TabReview or TabGrades;

    /// <summary>上次停留的段（读设置；没存过 / 不认识 → 点评，考勤点评默认进点评）。</summary>
    internal static string LastTab()
    {
        try
        {
            string t = (Store.LoadSettings().ClassroomOverlayLastTab ?? "").Trim().ToLowerInvariant();
            return IsKnownTab(t) ? t : TabReview;
        }
        catch { return TabReview; }
    }

    internal static void RememberTab(string tab)
    {
        if (!IsKnownTab(tab)) return;
        try
        {
            var s = Store.LoadSettings();
            if (!string.Equals(s.ClassroomOverlayLastTab, tab, StringComparison.Ordinal))
            {
                s.ClassroomOverlayLastTab = tab;
                Store.SaveSettings(s);
            }
        }
        catch { }
    }

    /// <summary>
    /// 复核 + 解析页签（纯逻辑，<c>--ui-check</c> 直接测）。
    /// 返回空串 = 通过，<paramref name="resolved"/> 为最终页签；否则为可直接显示的拒绝原因。
    /// </summary>
    internal static string Resolve(string? tab, out string resolved)
    {
        resolved = TabAttendance;
        string t = (tab ?? "").Trim().ToLowerInvariant();
        string last = LastTab();
        if (t.Length == 0) t = last;

        if (t == TabSeat)
        {
            // r340：座位胶囊 / 热键首次默认点评，之后记住上次停留的考勤 / 点评；
            // 「考勤点评」把手走 TabReview 直接进点评。
            resolved = last is TabAttendance or TabReview ? last : TabReview;
        }
        else if (IsKnownTab(t)) resolved = t;
        else return "未知的课堂浮层页签：" + tab;

        if (string.Equals(resolved, TabGrades, StringComparison.Ordinal))
        {
            // ★ 与主窗入口（只挡学生）不同：浮层会在教室大屏直接弹成绩，游客（未登录）也不开放
            if (UserSession.IsStudent) return "学生账号不开放成绩中心。";
            if (UserSession.IsGuest) return "游客模式不开放成绩中心，请先登录教师 / 管理员账号。";
            if (!BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Grades))
                return "成绩中心模块未启用，可在「设置 → 模块管理」里打开。";
        }
        else
        {
            if (!BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Seat))
                return "座位表模块未启用，可在「设置 → 模块管理」里打开。";
        }
        return "";
    }

    /// <summary>呼出课堂浮层。成功返回空串；失败返回可直接写状态栏的原因。</summary>
    internal static string Show(string? tab)
    {
        string why = Resolve(tab, out string resolved);
        if (why.Length > 0) return why;

        try
        {
            // r346：展示悬浮窗与课堂浮层互斥：打开课堂浮层前先把展示窗最小化到把手
            if (SeatDisplayFloatWindow.IsOpen) SeatDisplayFloatWindow.CloseForOverlay();

            if (_win == null)
            {
                _win = new ClassroomOverlayWindow();
                _win.Closed += (_, _) => _win = null;
            }
            string err = _win.OpenOn(resolved);
            if (err.Length > 0) return err;
            RememberTab(resolved);
            ClassroomOverlayHandle.Sync();     // 浮层开着时把手让位
            return "";
        }
        catch (Exception ex)
        {
            return "打开课堂浮层失败：" + ex.Message;
        }
    }

    /// <summary>收起浮层：当前页面 OnLeaving 保存、还焦点给原窗口、刷新把手与主窗页面。</summary>
    internal static void Hide()
    {
        bool wasOpen = IsOpen;
        try { _win?.HideOverlay(); } catch { }
        if (wasOpen)
        {
            try { Hidden?.Invoke(); } catch { }
        }
        ClassroomOverlayHandle.Sync();
    }

    /// <summary>有则收、无则开（把手 / 热键用）。</summary>
    internal static void Toggle(string? tab)
    {
        if (IsOpen) Hide();
        else Show(tab);
    }

    /// <summary>全局热键 <c>Ctrl+Alt+S</c>：开着 → 收起；关着 → 打开上次停留的段。</summary>
    internal static void OnHotkey() => Toggle("");

    /// <summary>诊断 / 退出时强制关掉窗口（不还焦点、不写设置）。</summary>
    internal static void DiagForceClose()
    {
        try { _win?.ForceClose(); } catch { }
        _win = null;
    }

    /// <summary>诊断：当前浮层窗口（未创建为 null）。</summary>
    internal static ClassroomOverlayWindow? DiagWindow => _win;
}
