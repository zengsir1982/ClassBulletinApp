using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace ClassBulletinApp;

/// <summary>
/// 量「桌面图标实际占多宽」，给贴桌面窗口让出左侧图标区用。
/// <para>★ 为什么不能写死 96 DIP：图标在 Windows 上按<b>物理像素</b>网格排布，
/// 列数随用户摆放 / 分辨率 / 缩放变；96 DIP 在 125%/150% 缩放或两列图标时必然盖住图标。
/// 这里直接问 Explorer 的 SysListView32 要每个图标的真实矩形，取最右边界。</para>
/// <para>★ 绝不让探测失败影响贴桌面：任何一步异常都用 <see cref="FallbackDip"/> 兜底，
/// 且结果 clamp 在安全区间，避免图标被拖散时把窗口挤没。</para>
/// </summary>
internal static class DesktopIconProbe
{
    /// <summary>探测彻底失败 / 没有桌面图标时的保守预留宽度（DIP），约等于一列图标 + 边距。</summary>
    internal const double FallbackDip = 112;

    /// <summary>手动覆盖值下限 / 上限（DIP）：给设置页的输入框做钳制。</summary>
    internal const double MinDip = 0;
    internal const double MaxDip = 640;

    const int LVIR_BOUNDS = 0;
    const uint LVM_GETITEMCOUNT = 0x1004;
    const uint LVM_GETITEMRECT = 0x100E;
    const int LV_VIEW_ICON = 0;
    const uint LVM_GETVIEW = 0x108F;
    const uint PROCESS_VM_OPERATION = 0x0008;
    const uint PROCESS_VM_READ = 0x0010;
    const uint PROCESS_VM_WRITE = 0x0020;
    const uint MEM_COMMIT = 0x1000;
    const uint MEM_RESERVE = 0x2000;
    const uint PAGE_READWRITE = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc proc, IntPtr l);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")]
    static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, int size, uint type, uint protect);
    [DllImport("kernel32.dll")]
    static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, int size, uint type);
    [DllImport("kernel32.dll")]
    static extern bool WriteProcessMemory(IntPtr proc, IntPtr addr, ref RECT buf, int size, out int written);
    [DllImport("kernel32.dll")]
    static extern bool ReadProcessMemory(IntPtr proc, IntPtr addr, out RECT buf, int size, out int read);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT rect);

    /// <summary>
    /// 返回图标区右边界，换算成 DIP（相对屏幕左边缘，含一点安全边距）。
    /// <paramref name="reserveDip"/> &gt; 0 时直接用这个手动值，不探测；= 0 走自动测量。
    /// </summary>
    internal static double Measure(double reserveDip = 0)
    {
        if (reserveDip > 0) return Math.Clamp(reserveDip, MinDip, MaxDip);

        try
        {
            var lv = FindDesktopListView();
            if (lv == IntPtr.Zero) return FallbackDip;

            // 有些第三方桌面整理软件把图标做成别的视图，不是大图标 → 不硬套网格算法
            if (SendMessage(lv, LVM_GETVIEW, IntPtr.Zero, IntPtr.Zero).ToInt32() != LV_VIEW_ICON)
                return FallbackDip;

            int count = SendMessage(lv, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt32();
            if (count <= 0) return FallbackDip;

            // ★ 只量左侧图标：用户把图标拖得到处都是时，取全屏最大 right 会把窗口挤没。
            //   取「屏幕中线以内的图标」的最大右边界，超过中线的忽略（那不是"左侧图标区"）。
            GetWindowRect(lv, out RECT lvRect);
            double midX = (lvRect.Left + lvRect.Right) / 2.0;
            double scale = DpiScale();

            int maxRightPx = 0;
            GetWindowThreadProcessId(lv, out uint pid);
            IntPtr proc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
            if (proc == IntPtr.Zero) return FallbackDip;

            int size = Marshal.SizeOf<RECT>();
            IntPtr mem = IntPtr.Zero;
            try
            {
                mem = VirtualAllocEx(proc, IntPtr.Zero, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (mem == IntPtr.Zero) return FallbackDip;

                for (int i = 0; i < count; i++)
                {
                    var query = new RECT { Left = LVIR_BOUNDS };
                    if (!WriteProcessMemory(proc, mem, ref query, size, out _)) continue;
                    SendMessage(lv, LVM_GETITEMRECT, new IntPtr(i), mem);
                    if (!ReadProcessMemory(proc, mem, out RECT r, size, out _)) continue;
                    // 只统计中心点落在左半屏的图标
                    double centerPx = lvRect.Left + (r.Left + r.Right) / 2.0;
                    if (centerPx <= midX && r.Right > maxRightPx) maxRightPx = r.Right;
                }
            }
            finally
            {
                if (mem != IntPtr.Zero) VirtualFreeEx(proc, mem, 0, 0x8000); // MEM_RELEASE
                CloseHandle(proc);
            }

            if (maxRightPx <= 0) return FallbackDip;

            // 图标矩形是相对 ListView 客户区的坐标，+ Left 得到屏幕物理坐标，再除缩放成 DIP
            double dip = (lvRect.Left + maxRightPx) / scale + 12;   // 12 DIP 安全边距
            double cap = Math.Min(MaxDip, SystemParameters.WorkArea.Width * 0.35);
            return Math.Clamp(Math.Round(dip, 1), FallbackDip * 0.6, cap);
        }
        catch { return FallbackDip; }
    }

    /// <summary>找桌面图标的 SysListView32：先 Progman，找不到再遍历 WorkerW（Win10/11 多宿主）。</summary>
    static IntPtr FindDesktopListView()
    {
        IntPtr progman = FindWindow("Progman", "Program Manager");
        if (progman != IntPtr.Zero)
        {
            var dv = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero)
            {
                var lv = FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
                if (lv != IntPtr.Zero) return lv;
            }
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!string.Equals(GetClassName(h), "WorkerW", StringComparison.Ordinal)) return true;
            var dv = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv == IntPtr.Zero) return true;
            found = FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
            return found == IntPtr.Zero;
        }, IntPtr.Zero);
        return found;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern int GetClassName(IntPtr h, System.Text.StringBuilder buf, int max);

    static string GetClassName(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(64);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static double DpiScale()
    {
        try
        {
            var w = System.Windows.Application.Current?.MainWindow;
            if (w != null)
            {
                var d = VisualTreeHelper.GetDpi(w);
                if (d.DpiScaleX > 0) return d.DpiScaleX;
            }
        }
        catch { }
        // 没有主窗（诊断 / 截图辅助单独起窗口）时用系统 DPI
        try
        {
            using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
            return g.DpiX / 96.0;
        }
        catch { return 1; }
    }
}
