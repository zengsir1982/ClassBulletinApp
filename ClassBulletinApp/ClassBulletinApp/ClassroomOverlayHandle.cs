using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>前台窗口分类（只看类型，不关心是 PPT / WPS / 希沃白板：凡是别人的可见窗口都算「课件可能在前台」）。</summary>
internal enum OverlayForegroundKind
{
    None,        // 拿不到句柄
    External,    // 其它程序的可见窗口（PPT / WPS / 希沃白板 / 浏览器…）
    Self,        // 本程序自己的窗口（主窗 / 悬浮课表 / 浮层…）
    Desktop,     // 桌面（Progman / WorkerW）
    Taskbar,     // 任务栏 / 托盘溢出
    Minimized    // 最小化或不可见
}

/// <summary>
/// r335 课堂浮层右下贴边把手（A 方案）的控制器：400ms 轮询前台窗口，决定把手显不显示。
/// <para><b>可见性规则</b>（r337 三态，纯函数 <see cref="ShouldShowHandle"/>，<c>--ui-check</c> 表驱动测）：
/// <c>always</c>（默认常驻）且浮层没开 → 一直显示（桌面 / 本程序 / 课件 / 其它程序都显示）；
/// <c>external</c> 且浮层没开 → 只在别的程序的可见窗口在前台时显示；
/// <c>off</c> 或浮层开着 → 不显示（浮层打开时把手让位，收起即回来）。</para>
/// <para><b>为什么不钩全局键鼠</b>：400ms 轮询一次 GetForegroundWindow 开销可忽略，
/// 不装钩子也就不会拖慢输入、不会被安全软件当成可疑行为。</para>
/// </summary>
internal static class ClassroomOverlayHandle
{
    internal const double HandleWidth = 44;
    internal const double HandleHeight = 156;

    /// <summary>默认位置距工作区底 104 DIP：避开希沃底部书写工具条的常见占用区。</summary>
    internal const double BottomGap = 104;

    /// <summary>r337 把手显示方式：常驻（默认）。</summary>
    internal const string ModeAlways = "always";
    /// <summary>r337 把手显示方式：仅打开其它窗口（PPT / 课件等）时显示。</summary>
    internal const string ModeExternal = "external";
    /// <summary>r337 把手显示方式：关闭（仍可用热键 / 悬浮课表胶囊）。</summary>
    internal const string ModeOff = "off";

    /// <summary>规范成三态之一；认不出来返回空串。</summary>
    internal static string NormalizeMode(string? raw)
    {
        string m = (raw ?? "").Trim().ToLowerInvariant();
        return m is ModeAlways or ModeExternal or ModeOff ? m : "";
    }

    /// <summary>老配置（没有 ClassroomHandleMode）按 ShowClassroomHandle 迁移：false → off，true → 默认常驻 always。</summary>
    internal static string ResolveMode(string? stored, bool legacyShowHandle)
    {
        string m = NormalizeMode(stored);
        if (m.Length > 0) return m;
        return legacyShowHandle ? ModeAlways : ModeOff;
    }

    /// <summary>从设置对象取当前生效的显示方式（空串 / 老配置自动迁移）。</summary>
    internal static string EffectiveMode(AppSettings s) => ResolveMode(s.ClassroomHandleMode, s.ShowClassroomHandle);

    /// <summary>诊断（--ui-check / --shot）期间不启动轮询，避免把手在测试 / 截图时弹出来。</summary>
    internal static bool DiagnosticOff { get; set; }

    static ClassroomOverlayHandleWindow? _win;
    static DispatcherTimer? _timer;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    // =====================================================================
    // 纯逻辑（诊断直接测）
    // =====================================================================

    internal static bool ShouldShowHandle(string? mode, bool overlayOpen, OverlayForegroundKind kind)
    {
        if (overlayOpen) return false;
        return NormalizeMode(mode) switch
        {
            ModeAlways => true,
            ModeExternal => kind == OverlayForegroundKind.External,
            _ => false
        };
    }

    /// <summary>r335 旧签名兼容（true = 原「仅其它窗口时显示」；r337 新逻辑统一用三态重载）。</summary>
    internal static bool ShouldShowHandle(bool settingOn, bool overlayOpen, OverlayForegroundKind kind)
        => ShouldShowHandle(settingOn ? ModeExternal : ModeOff, overlayOpen, kind);

    internal static OverlayForegroundKind ClassifyForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return OverlayForegroundKind.None;
        try
        {
            if (IsIconic(hwnd) || !IsWindowVisible(hwnd)) return OverlayForegroundKind.Minimized;

            var sb = new StringBuilder(128);
            GetClassName(hwnd, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW") return OverlayForegroundKind.Desktop;
            if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow"
                or "TopLevelWindowForOverflowXamlIsland")
                return OverlayForegroundKind.Taskbar;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return OverlayForegroundKind.Self;
            return OverlayForegroundKind.External;
        }
        catch { return OverlayForegroundKind.None; }
    }

    /// <summary>默认位置：工作区右下贴右边，底距 <see cref="BottomGap"/>。</summary>
    internal static Rect ComputeDefaultPosition(Rect workAreaDip)
        => new(workAreaDip.Right - HandleWidth, workAreaDip.Bottom - BottomGap - HandleHeight, HandleWidth, HandleHeight);

    /// <summary>把存档位置夹回工作区（换了屏 / 改了分辨率后不至于跑到屏幕外找不到）。</summary>
    internal static Rect ClampPosition(double left, double top, Rect workAreaDip)
    {
        double w = HandleWidth, h = HandleHeight;
        double x = Math.Clamp(left, workAreaDip.Left, Math.Max(workAreaDip.Left, workAreaDip.Right - w));
        double y = Math.Clamp(top, workAreaDip.Top, Math.Max(workAreaDip.Top, workAreaDip.Bottom - h));
        return new Rect(x, y, w, h);
    }

    /// <summary>拖完松手时贴到最近的一侧（左半屏贴左、右半屏贴右）；上下只夹在工作区内。</summary>
    internal static Rect SnapToSide(double left, double top, Rect workAreaDip)
    {
        double w = HandleWidth, h = HandleHeight;
        double center = left + w / 2;
        double x = center < workAreaDip.Left + workAreaDip.Width / 2
            ? workAreaDip.Left
            : workAreaDip.Right - w;
        double y = Math.Clamp(top, workAreaDip.Top + 8, Math.Max(workAreaDip.Top + 8, workAreaDip.Bottom - 8 - h));
        return new Rect(x, y, w, h);
    }

    /// <summary>贴右边 = 圆角在左（朝屏内）；贴左边 = 圆角在右。</summary>
    internal static bool DockedRight(double left, Rect workAreaDip)
        => Math.Abs(workAreaDip.Right - (left + HandleWidth)) <= Math.Abs(left - workAreaDip.Left);

    // =====================================================================
    // 轮询与显隐
    // =====================================================================

    /// <summary>主窗 Loaded 后调一次；设置变化 / 浮层开合也调（幂等）。</summary>
    internal static void Sync()
    {
        try
        {
            if (DiagnosticOff) { HideWin(); return; }
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
                _timer.Tick += (_, _) => Tick();
                _timer.Start();
            }
            Tick();
        }
        catch { }
    }

    static void Tick()
    {
        try
        {
            if (DiagnosticOff) { HideWin(); return; }

            string mode = ModeAlways;
            try { mode = EffectiveMode(Store.LoadSettings()); } catch { }

            IntPtr fg = GetForegroundWindow();
            var kind = ClassifyForeground(fg);
            // r346：课堂浮层或展示悬浮窗任一开着 → 把手让位（展示窗最小化/关闭后把手回来）
            bool show = ShouldShowHandle(mode, ClassroomOverlayService.IsAnyOpen, kind);
            if (!show) { HideWin(); return; }
            ShowWin(fg);
        }
        catch { }
    }

    static void ShowWin(IntPtr fg)
    {
        try
        {
            if (_win == null)
            {
                _win = new ClassroomOverlayHandleWindow();
                _win.Closed += (_, _) => _win = null;
                _win.InitializeForForeground(fg);
            }
            if (!_win.IsVisible) _win.Show();
        }
        catch { }
    }

    static void HideWin()
    {
        try { if (_win != null && _win.IsVisible) _win.Hide(); } catch { }
    }

    /// <summary>诊断：主动隐藏 / 显示（--ui-check 用，不改设置）。</summary>
    internal static void DiagHide() => HideWin();
}
