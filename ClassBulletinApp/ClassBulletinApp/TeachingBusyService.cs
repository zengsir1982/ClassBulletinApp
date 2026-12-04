using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 轻量模式前台保护：检测外部程序是否处于近乎全屏状态（PPT / 白板 / 投屏）。
/// 只按 2 秒节奏检查，不占用 1 秒以下计时器；完整模式不启动。
/// </summary>
public static class TeachingBusyService
{
    static DispatcherTimer? _timer;
    static int _busy;
    static bool _refreshPending;

    public static bool IsBusy => Volatile.Read(ref _busy) != 0;

    public static event Action? BusyChanged;
    public static event Action? RefreshRequested;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    public static void Start()
    {
        if (!LightModeService.Option(ScheduleCore.Models.LightModeOptions.PauseOnFullscreen, true)) return;
        if (_timer != null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Check();
        _timer.Start();
        Check();
    }

    public static void Stop()
    {
        _timer?.Stop();
        _timer = null;
        SetBusy(false);
    }

    public static void RequestRefresh() => _refreshPending = true;

    static void Check()
    {
        bool busy = false;
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h != IntPtr.Zero)
            {
                GetWindowThreadProcessId(h, out uint pid);
                uint me = (uint)Process.GetCurrentProcess().Id;
                if (pid != 0 && pid != me && GetWindowRect(h, out RECT r))
                {
                    int vx = GetSystemMetrics(76);   // SM_XVIRTUALSCREEN
                    int vy = GetSystemMetrics(77);   // SM_YVIRTUALSCREEN
                    int vw = GetSystemMetrics(78);   // SM_CXVIRTUALSCREEN
                    int vh = GetSystemMetrics(79);   // SM_CYVIRTUALSCREEN
                    if (vw > 0 && vh > 0)
                    {
                        double cover = (double)((r.Right - r.Left) * (r.Bottom - r.Top)) / (vw * vh);
                        bool coversX = r.Left <= vx + vw * 0.05 && r.Right >= vx + vw * 0.95;
                        bool coversY = r.Top <= vy + vh * 0.05 && r.Bottom >= vy + vh * 0.95;
                        busy = coversX && coversY && cover >= 0.85;
                    }
                }
            }
        }
        catch { busy = false; }

        if (SetBusy(busy) && !busy && _refreshPending)
        {
            _refreshPending = false;
            try { RefreshRequested?.Invoke(); } catch { }
        }
    }

    static bool SetBusy(bool busy)
    {
        int next = busy ? 1 : 0;
        int old = Interlocked.Exchange(ref _busy, next);
        if (old == next) return false;
        try { BusyChanged?.Invoke(); } catch { }
        return true;
    }
}
