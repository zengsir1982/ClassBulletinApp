using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

// 项目同时引用 WinForms 与 WPF，Point / ButtonBase 会同名冲突，这里显式指向 WPF 版本。
using Point = System.Windows.Point;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace ClassBulletinApp;

/// <summary>
/// 贴桌面态下用手指点「穿透白名单」里的按钮。
///
/// <para><b>为什么必须有这个类：</b>贴桌面窗口是整窗 <c>WS_EX_TRANSPARENT</c> + <c>WS_EX_NOACTIVATE</c>。
/// 鼠标能点，是因为 <see cref="FloatingHelper"/> 挂的 WM_NCHITTEST 钩子对白名单区域显式回答
/// <c>HTCLIENT</c>，鼠标消息直接进窗口。手指走的是另一条链路：触摸消息先到窗口，再由 WPF 的笔/触摸栈
/// 提升成鼠标事件——在这套穿透 + 不激活的窗口上这一步不成立，表现就是<b>「按钮看得见，鼠标点得到，
/// 手指点不动」</b>（教室大屏上等于不可用）。</para>
///
/// <para><b>办法：</b>不看 WPF 的转换结果，直接在窗口消息层读触摸点：
/// <list type="bullet">
/// <item>WM_TOUCH（窗口注册了触摸时系统发这个）→ GetTouchInputInfo 取触点；</item>
/// <item>WM_POINTERDOWN/UP（未注册触摸时发这个）→ GetPointerInfo 取触点；</item>
/// <item>按窗内坐标判是否落在白名单元素上，落在就自己派发一次 Click，并置 handled=true
///      不让 WPF 再转一遍（否则会重复触发）。</item>
/// </list>
/// 不在白名单上的触点<b>一律不管</b>（不置 handled），桌面图标照样能用手指点——
/// 穿透的意义就在这里，不能因为接管了触摸就把整块屏幕吃掉。</para>
///
/// <para><b>只在「贴桌面 + 穿透开」时接管：</b>不穿透时窗口是普通状态，WPF 自己的触摸转换本来是好的，
/// 再接管就会和它重复触发（点一下解锁解两次锁）。</para>
/// </summary>
internal static class DeskPinTouchRelay
{
    private const int WM_TOUCH = 0x0240;
    private const int WM_POINTERDOWN = 0x0246;
    private const int WM_POINTERUP = 0x0247;

    private const int TOUCHEVENTF_DOWN = 0x0001;
    private const int TOUCHEVENTF_UP = 0x0004;

    private const uint TWF_FINETOUCH = 0x00000001;

    private const int PT_TOUCH = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetTouchInputInfo(IntPtr hTouchInput, int cInputs,
                                                 [In, Out] TOUCHINPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseTouchInputHandle(IntPtr hTouchInput);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterTouchWindow(IntPtr hwnd, uint ulFlags);

    [DllImport("user32.dll")]
    private static extern bool IsTouchWindow(IntPtr hwnd, out uint pulFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO pInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOUCHINPUT
    {
        public int x;             // 屏幕坐标，单位 0.01 像素
        public int y;             // 同上
        public IntPtr hSource;
        public int dwID;
        public int dwFlags;
        public int dwMask;
        public int dwTime;
        public IntPtr dwExtraInfo;
        public int cxContact;
        public int cyContact;
    }

    /// <summary>
    /// ★ 必须和 Win10 SDK 的 POINTER_INFO 完全一致（字段多一个少一个都会让 ptPixelLocation 错位，
    /// 读出来是垃圾坐标，表现为「触摸进来了但永远命不中按钮」）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public int pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;          // 屏幕物理像素
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputState;
        public uint KeyModifiers;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private static Window? _w;
    private static Func<FrameworkElement[]>? _items;
    private static Func<bool>? _gate;
    private static Func<bool>? _traceOn;
    private static FrameworkElement? _down;
    private static int _downId;
    private static bool _hooked;
    private static bool _touchRegistered;

    /// <summary>诊断计数（供 --ui-check / 探针读取，能证明「触摸真的进来了」）。</summary>
    internal static int DiagTouchDowns { get; private set; }
    internal static int DiagTouchUps { get; private set; }
    internal static int DiagPointerDowns { get; private set; }
    internal static int DiagInvoked { get; private set; }
    internal static string DiagLastError { get; private set; } = "";

    /// <summary>供探针读取：本窗是否已注册触摸（IsTouchWindow）。</summary>
    internal static bool DiagRegistered { get; private set; }

    /// <summary>供探针读取：消息钩子是否已挂上（挂不上 = 触摸永远进不来）。</summary>
    internal static bool DiagHooked => _hooked;

    /// <summary>供探针读取：最近收到的那条指针/触摸消息 id（0 = 一条都没收到）。</summary>
    internal static int DiagLastMsg { get; private set; }

    /// <summary>
    /// 手指按下 / 松手（落在白名单元素上时）。主窗靠它做「长按进度环」：
    /// 触摸不上报这些事件的话，长按就只能靠 WPF 的鼠标按下 —— 而手指那条路本来就不通。
    /// 参数是命中的元素；同一根手指的按下与松手保证成对。
    /// </summary>
    internal static event Action<FrameworkElement>? PressStarted;
    internal static event Action<FrameworkElement>? PressEnded;

    private static void RaisePressStarted(FrameworkElement el)
    {
        try { PressStarted?.Invoke(el); } catch { }
    }

    private static void RaisePressEnded(FrameworkElement el)
    {
        try { PressEnded?.Invoke(el); } catch { }
    }

    /// <summary>供探针把计数清零，便于跑一段只数这一段的触摸。</summary>
    internal static void DiagResetCounters()
    {
        DiagTouchDowns = DiagTouchUps = DiagPointerDowns = DiagInvoked = 0;
        DiagLastMsg = 0;
        DiagLastError = "";
    }

    /// <summary>触摸日志：默认写临时目录，便于出问题时看「触摸到底有没有进来」。</summary>
    private static readonly string LogPath =
        Path.Combine(Path.GetTempPath(), "ClassBulletinApp.touch.log");

    private static void Log(string line)
    {
        try
        {
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {line}\n", Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>日志只留最近 200 行，别把老师的临时目录塞满。</summary>
    private static void TrimLog()
    {
        try
        {
            if (!File.Exists(LogPath)) return;
            var lines = File.ReadAllLines(LogPath);
            if (lines.Length <= 200) return;
            File.WriteAllLines(LogPath, lines[(lines.Length - 120)..], Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>
    /// 挂上触摸中继（幂等）。<paramref name="gate"/> 决定「此刻要不要接管」，
    /// 由主窗按「贴桌面 + 穿透开 + 非编辑态」实时判断。
    /// </summary>
    internal static void Attach(Window w, Func<bool> gate, Func<FrameworkElement[]> items,
                                Func<bool>? traceOn = null)
    {
        // ★ 可重复调用：窗口构造时 HwndSource 可能还没建好（FromHwnd 返回 null），
        //   那样钩子就永远挂不上、触摸一个都进不来。所以挂失败时不置 _hooked，
        //   由 Loaded 再调一次补上。这个坑在 r250c 诊断里被「触摸日志全空」暴露过。
        _w = w;
        _gate = gate;
        _items = items;
        _traceOn = traceOn ?? gate;
        if (_hooked) return;

        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(w).EnsureHandle();
            if (hwnd == IntPtr.Zero) { DiagLastError = "窗口句柄还没建出来"; return; }

            if (!_touchRegistered)
            {
                TrimLog();
                bool ok = RegisterTouchWindow(hwnd, TWF_FINETOUCH);
                IsTouchWindow(hwnd, out uint flags);
                DiagRegistered = flags != 0;
                _touchRegistered = true;
                Log($"Attach: RegisterTouchWindow={ok} IsTouchWindow={flags != 0} flags={flags} "
                    + $"err={Marshal.GetLastWin32Error()}");
            }

            var src = HwndSource.FromHwnd(hwnd);
            if (src == null)
            {
                DiagLastError = "HwndSource 还没建好，等 Loaded 再挂";
                Log(DiagLastError);
                return;
            }
            src.AddHook(Hook);
            _hooked = true;
            DiagLastError = "";
            Log("hook 已挂上");
        }
        catch (Exception ex)
        {
            DiagLastError = ex.GetType().Name + ": " + ex.Message;
            Log("Attach 异常: " + DiagLastError);
        }
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            // ★ 贴桌面态把「指针/触摸」全量记一笔：只记 DOWN/UP 的话，
            //   「只来了悬停、没来按下」这种情况会看成「什么都没发生」。
            if (msg is >= 0x0240 and <= 0x0249 or 0x02D3)
            {
                DiagLastMsg = msg;
                if (TraceOn()) Log($"msg=0x{msg:X4} wParam=0x{wParam.ToInt64():X} gate={GateOn()}");
            }

            if (msg == WM_TOUCH) return OnTouch(wParam, lParam, ref handled);
            if (msg == WM_POINTERDOWN || msg == WM_POINTERUP)
                return OnPointer(msg, wParam, ref handled);
        }
        catch (Exception ex)
        {
            DiagLastError = ex.GetType().Name + ": " + ex.Message;
            Log("Hook 异常: " + DiagLastError);
        }
        return IntPtr.Zero;
    }

    private static bool GateOn()
    {
        try { return _gate != null && _gate(); }
        catch { return false; }
    }

    private static bool TraceOn()
    {
        try { return _traceOn != null && _traceOn(); }
        catch { return false; }
    }

    // ---------------------------------------------------------------- WM_TOUCH

    private static IntPtr OnTouch(IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        int count = (int)(wParam.ToInt64() & 0xFFFF);
        if (count <= 0) return IntPtr.Zero;

        // ★ 先记账再判要不要接管：诊断要能回答「触摸到底有没有到窗口」，
        //   否则「没到」和「到了但没接管」两种情况分不清。
        // ★ 日志只在不接管以外的情况下写盘？反过来：只在接管态写。普通窗口里
        //   每一次手指点都写文件会在 UI 线程做 I/O，教室机上就是一顿一顿的。
        bool gate = GateOn();
        DiagTouchDowns++;
        if (gate) Log($"WM_TOUCH count={count}");
        if (!gate) return IntPtr.Zero;          // 不穿透时交给 WPF 自己处理，避免重复触发

        var inputs = new TOUCHINPUT[count];
        if (!GetTouchInputInfo(lParam, count, inputs, Marshal.SizeOf<TOUCHINPUT>()))
        {
            DiagLastError = "GetTouchInputInfo 失败 err=" + Marshal.GetLastWin32Error();
            Log(DiagLastError);
            return IntPtr.Zero;
        }

        bool consumed = false;
        foreach (var ti in inputs)
        {
            // ★ 触点单位是「0.01 像素」，且是屏幕坐标；除以 100 才是物理像素。
            double sx = ti.x / 100.0, sy = ti.y / 100.0;

            if ((ti.dwFlags & TOUCHEVENTF_DOWN) != 0)
            {
                var el = HitTest(sx, sy);
                Log($"TOUCH DOWN ({sx:0.#},{sy:0.#}) -> {(el == null ? "无" : Name(el))}");
                if (el != null)
                {
                    _down = el;
                    _downId = ti.dwID;
                    consumed = true;
                    RaisePressStarted(el);
                }
            }
            else if ((ti.dwFlags & TOUCHEVENTF_UP) != 0)
            {
                DiagTouchUps++;
                var el = HitTest(sx, sy);
                Log($"TOUCH UP ({sx:0.#},{sy:0.#}) -> {(el == null ? "无" : Name(el))} "
                    + $"down={(_down == null ? "无" : Name(_down))}");
                if (_down != null && ti.dwID == _downId && el != null && SameTarget(el, _down))
                {
                    RaisePressEnded(_down);   // 先停进度环，再派发 Click（顺序反了会先解锁又被判定成"没按满"）
                    Invoke(_down);
                    consumed = true;
                }
                else if (_down != null && ti.dwID == _downId)
                {
                    RaisePressEnded(_down);   // 滑出按钮再松手：只停环，不算点击
                }
                if (ti.dwID == _downId) _down = null;
            }
        }

        if (consumed)
        {
            // 我们接管了这一下：必须自己关句柄（handled=true 之后 WPF 不会再看它）
            CloseTouchInputHandle(lParam);
            handled = true;
        }
        else
        {
            // 没接管就不碰句柄：WPF 的笔栈会自己 Close，提前关了会让它读不到输入
        }
        return IntPtr.Zero;
    }

    // -------------------------------------------------------------- WM_POINTER

    private static IntPtr OnPointer(int msg, IntPtr wParam, ref bool handled)
    {
        bool gate = GateOn();
        if (msg == WM_POINTERDOWN) { DiagPointerDowns++; if (gate) Log("WM_POINTERDOWN"); }
        if (!gate) return IntPtr.Zero;

        uint id = (uint)(wParam.ToInt64() & 0xFFFF);
        if (!GetPointerInfo(id, out var pi)) return IntPtr.Zero;
        if (pi.pointerType != PT_TOUCH) return IntPtr.Zero;   // 笔 / 鼠标不管

        double sx = pi.ptPixelLocation.X, sy = pi.ptPixelLocation.Y;

        if (msg == WM_POINTERDOWN)
        {
            var el = HitTest(sx, sy);
            Log($"POINTER DOWN ({sx:0.#},{sy:0.#}) -> {(el == null ? "无" : Name(el))}");
            if (el != null)
            {
                _down = el;
                _downId = (int)id;
                handled = true;
                RaisePressStarted(el);
            }
        }
        else if (_down != null && (int)id == _downId)
        {
            var el = HitTest(sx, sy);
            Log($"POINTER UP ({sx:0.#},{sy:0.#}) -> {(el == null ? "无" : Name(el))}");
            var pressed = _down;
            RaisePressEnded(pressed);
            if (el != null && SameTarget(el, pressed)) Invoke(pressed);
            _down = null;
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ 命中与派发

    /// <summary>屏幕物理像素 → 窗内坐标，再看落在哪个白名单元素上（与 FloatingHelper 同一套换算）。</summary>
    private static FrameworkElement? HitTest(double screenX, double screenY)
    {
        if (_w == null || _items == null) return null;
        var rel = _w.PointFromScreen(new Point(screenX, screenY));
        var list = _items();
        // 倒着找：条子底板的矩形把「解锁 / 取消」两个按钮包在里面，
        // 正着找会先命中底板，按钮就永远轮不到。
        for (int i = list.Length - 1; i >= 0; i--)
        {
            var el = list[i];
            if (el == null || el.ActualWidth <= 0 || el.ActualHeight <= 0) continue;
            if (el.Visibility != Visibility.Visible) continue;
            var tb = el.TransformToVisual(_w)
                       .TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            if (tb.Contains(rel)) return el;
        }
        return null;
    }

    /// <summary>松手那一下必须还落在按下去的那个元素上（手指滑出去就不算点击）。</summary>
    private static bool SameTarget(FrameworkElement up, FrameworkElement down)
        => ReferenceEquals(up, down) || up.IsAncestorOf(down);

    private static void Invoke(FrameworkElement el)
    {
        if (el is not Button b) return;
        DiagInvoked++;
        Log("派发 Click: " + Name(b));
        b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b));
    }

    private static string Name(FrameworkElement el)
        => el.Name is { Length: > 0 } n ? el.GetType().Name + "#" + n : el.GetType().Name;
}
