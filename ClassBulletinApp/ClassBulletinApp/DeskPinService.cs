using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 「贴桌面」：把主窗压到所有普通窗口之下、桌面图标之上（方案 B · 置底常驻）。
/// <para>★ 只改窗口的扩展样式与 Z 序，不 SetParent、不碰 Explorer 的 WorkerW。
/// 这样 Explorer 重启 / 换壁纸 / 装桌面整理软件都不会让窗口"消失"。图标层级（方案 A）
/// 留在 <see cref="AppSettings.DeskPinLayer"/> 字段里，但本版不实现。</para>
/// <para>★ 三条退出路径必须都留着：托盘命令、全局热键 Ctrl+Alt+D、调用设置窗口把开关关掉。
/// 任何一条漏了，老师都会遇到"程序在跑但屏幕上什么都没有、也点不到"的死局。</para>
/// </summary>
public sealed class DeskPinService : IDisposable
{
    const int GWL_EXSTYLE = -20;
    const long WS_EX_TOOLWINDOW = 0x00000080L;
    const long WS_EX_NOACTIVATE = 0x08000000L;
    const int WM_WINDOWPOSCHANGING = 0x0046;
    const int WM_HOTKEY = 0x0312;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOSENDCHANGING = 0x0400;
    const int SW_SHOWNOACTIVATE = 4;
    const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    const uint MOD_ALT = 0x0001;
    const uint MOD_CONTROL = 0x0002;
    const int HOTKEY_EDIT = 1;
    const int HOTKEY_EXIT = 2;
    const uint VK_E = 0x45;
    const uint VK_D = 0x44;
    static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
    static readonly IntPtr HWND_TOP = IntPtr.Zero;
    static readonly TimeSpan EditIdle = TimeSpan.FromSeconds(30);

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    static extern int GetWindowLong32(IntPtr h, int idx);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    static extern IntPtr GetWindowLongPtr64(IntPtr h, int idx);
    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    static extern int SetWindowLong32(IntPtr h, int idx, int value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    static extern IntPtr SetWindowLongPtr64(IntPtr h, int idx, IntPtr value);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr h, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc,
        IntPtr idProcess, uint idThread, uint flags);
    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(IntPtr hook);

    // ---------- Alt+F4 守卫（r254） ----------
    // ★ 为什么必须用低级键盘钩子：Alt+F4 被系统翻译成 WM_SYSCOMMAND / SC_CLOSE，
    //   只发**当前前台窗口**，而贴桌面的主窗是 WS_EX_NOACTIVATE —— 它永远当不了前台窗口，
    //   所以窗口级拦截（WM_SYSCOMMAND / OnClosing）在这条路上根本收不到消息。
    //   实际后果是：Alt+F4 依次关掉悬浮课表、悬浮通知条，等本程序窗口全没了就落到桌面，
    //   Explorer 把桌面上的 SC_CLOSE 当「关闭 Windows」，直接弹关机面板 —— 教室机上误按两下就关机。
    //   只有按键级钩子能在这个链条之前把键吃掉。只在贴桌面（含编辑态）期间安装。
    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;
    const uint VK_F4 = 0x73;
    const uint LLKHF_ALTDOWN = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string? lpModuleName);

    // ---------- 任务栏按钮（r254） ----------
    // ★ 只加 WS_EX_TOOLWINDOW 是不够的：这个样式位只在「shell 决定要不要建任务栏按钮」的那一刻起作用。
    //   窗口已经 Show 过、任务栏按钮已经建好了，再补样式位，那个按钮会一直留在任务栏上 ——
    //   老师一按就能把工作台关掉，贴桌面就白贴了。
    //   正确做法是走 shell 自己的 ITaskbarList：DeleteTab 摘按钮、AddTab 还回去，
    //   全程不重建 HWND，TOOLWINDOW / NOACTIVATE / 穿透钩子 / 全局热键一个都不会丢。
    //   （WPF 的 ShowInTaskbar 会重建窗口，上面这些全得重来，所以不用它。）
    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }

    static ITaskbarList? _taskbar;
    static string _taskbarError = "";

    /// <summary>供诊断读：调 shell 的 ITaskbarList 摘 / 还按钮时出错没有（空串 = 一路顺）。</summary>
    internal static string DiagTaskbarError => _taskbarError;

    /// <summary>供诊断读：shell 的 ITaskbarList 拿没拿到。</summary>
    internal static bool DiagTaskbarAvailable => Taskbar() != null;

    static ITaskbarList? Taskbar()
    {
        if (_taskbar != null) return _taskbar;
        try
        {
            var t = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"));
            if (t == null) { _taskbarError = "拿不到 CLSID 56FDF344 的类型"; return null; }
            var list = (ITaskbarList?)Activator.CreateInstance(t);
            list?.HrInit();
            _taskbar = list;
            if (list == null) _taskbarError = "Activator 建不出 ITaskbarList";
        }
        catch (Exception ex) { _taskbarError = ex.GetType().Name + ": " + ex.Message; _taskbar = null; }
        return _taskbar;
    }

    // ---------- Alt+F4 守卫 ----------

    LowLevelKeyboardProc? _kbdProc;
    IntPtr _kbdHook;

    /// <summary>供诊断读：Alt+F4 守卫的钩子是否挂着（贴桌面态应为 true，退出后 false）。</summary>
    internal bool DiagAltF4GuardInstalled => _kbdHook != IntPtr.Zero;

    void InstallAltF4Guard()
    {
        if (_kbdHook != IntPtr.Zero) return;
        _kbdProc = AltF4Hook;   // ★ 必须留住委托：被 GC 掉以后再回调就是进程崩溃
        try { _kbdHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, GetModuleHandle(null), 0); }
        catch { _kbdHook = IntPtr.Zero; }
    }

    void UninstallAltF4Guard()
    {
        if (_kbdHook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_kbdHook); } catch { }
        _kbdHook = IntPtr.Zero;
        _kbdProc = null;
    }

    IntPtr AltF4Hook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // nCode < 0 一律放行（钩子链的约定）
        if (nCode >= 0 && _active)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                try
                {
                    var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    // 用 flags 里的 ALTDOWN 位判 Alt，比 GetAsyncKeyState 少一次时序依赖
                    if (kb.vkCode == VK_F4 && (kb.flags & LLKHF_ALTDOWN) != 0)
                        return new IntPtr(1);   // 吃掉：贴桌面态按 Alt+F4 什么都不发生
                }
                catch { }
            }
        }
        return CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    /// <summary>从任务栏摘掉这个窗口的按钮。贴桌面 / 编辑态全程都摘，老师就没法从任务栏关掉工作台。</summary>
    void RemoveTaskbarTab()
    {
        if (_hwnd == IntPtr.Zero) return;
        var list = Taskbar();
        if (list == null) return;
        try { list.DeleteTab(_hwnd); }
        catch (Exception ex) { _taskbarError = "DeleteTab: " + ex.GetType().Name + ": " + ex.Message; }
    }

    /// <summary>退出贴桌面时把任务栏按钮还回去（否则程序就"消失"了，只能去托盘找）。</summary>
    void RestoreTaskbarTab()
    {
        if (_hwnd == IntPtr.Zero) return;
        var list = Taskbar();
        if (list == null) return;
        try { list.AddTab(_hwnd); }
        catch (Exception ex) { _taskbarError = "AddTab: " + ex.GetType().Name + ": " + ex.Message; }
    }

    static IntPtr GetEx(IntPtr h) => IntPtr.Size == 8
        ? GetWindowLongPtr64(h, GWL_EXSTYLE)
        : new IntPtr(GetWindowLong32(h, GWL_EXSTYLE));

    static void SetEx(IntPtr h, IntPtr value)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(h, GWL_EXSTYLE, value);
        else SetWindowLong32(h, GWL_EXSTYLE, value.ToInt32());
    }

    readonly Window _w;
    IntPtr _hwnd;
    long _oldEx;
    double _oldL, _oldT, _oldW, _oldH;
    WindowState _oldState;
    HwndSourceHook? _hook;
    WinEventProc? _winEventProc;
    IntPtr _winEventHook;
    DispatcherTimer? _watch;
    DispatcherTimer? _idle;
    Stopwatch? _idleSw;
    TimeSpan _idleDiagOffset;   // 诊断用：把空闲时间推到临界点，验真实 tick 分支
    bool _idleWarned;
    bool _active, _editing, _hotkeys, _disposed;
    // r249c：两个热键各自的成功标志 —— 原来用 `A && B` 连写，A 被占用时 B 根本不注册，
    // 且 _hotkeys=false 导致退出时一个都不注销（残留全局热键）。必须拆开。
    bool _editHotkeyOk, _exitHotkeyOk;
    string _lastError = "";

    /// <summary>当前是否处于贴桌面（含临时编辑态）。</summary>
    public bool IsActive => _active;

    /// <summary>当前是否临时浮起来可编辑（编辑态下不强制置底）。</summary>
    public bool IsEditing => _active && _editing;

    /// <summary>
    /// r250：穿透态下仍允许点击的元素（贴桌面细条上的「编辑 / 退出」两个按钮）。
    /// <para>★ 整窗 WS_EX_TRANSPARENT 之后，WM_NCHITTEST 只有命名单里的元素能返回 HTCLIENT，
    /// 其余照旧穿透。折叠外壳时这一条是老师唯一看得见的退出入口，必须能点。</para>
    /// </summary>
    public FrameworkElement[] Interactive { get; set; } = System.Array.Empty<FrameworkElement>();

    /// <summary>
    /// 当前窗口是否处于「整窗鼠标穿透」（<c>WS_EX_TRANSPARENT</c> + 白名单钩子）。
    /// <para>★ 触摸中继（<see cref="DeskPinTouchRelay"/>）只在穿透态接管手指点击：
    /// 不穿透时窗口是普通状态，WPF 自己的触摸→鼠标转换本来是好的，再接管会重复触发
    /// （点一下「解锁」解两次锁）。缓存成属性是为了避免每次触摸都去 LoadSettings 读盘。</para>
    /// </summary>
    public bool PassthroughOn { get; private set; }

    /// <summary>供诊断读：全局热键是否注册成功（穿透窗收不到普通 KeyDown，必须靠它退出）。</summary>
    internal bool DiagHotkeysRegistered => _hotkeys;

    /// <summary>r249c：Ctrl+Alt+E（浮起编辑）是否注册成功；失败时 MainWindow 提示走托盘兜底。</summary>
    internal bool EditHotkeyOk => _editHotkeyOk;

    /// <summary>r249c：Ctrl+Alt+D（退出）是否注册成功。</summary>
    internal bool ExitHotkeyOk => _exitHotkeyOk;

    /// <summary>供诊断读：原生扩展样式，断言 TOOLWINDOW / NOACTIVATE 位。
    /// ★ 服务尚未 Enter 时 _hwnd 还是 0，但诊断要在进贴桌面之前读基准值，
    ///   所以回退到窗口自身句柄（EnsureHandle 之后就已存在），不能返回 0 说谎。</summary>
    internal long DiagExStyle
    {
        get
        {
            var h = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(_w).Handle;
            return h == IntPtr.Zero ? 0 : GetEx(h).ToInt64();
        }
    }

    /// <summary>供诊断读：Enter / Exit 失败时的具体异常，避免只报"拿不到句柄"。</summary>
    internal string DiagLastError => _lastError;

    /// <summary>供诊断读：Enter 时保存的原始扩展样式，用于比对退出是否完全复原。</summary>
    internal long DiagOldEx => _oldEx;

    public event EventHandler<bool>? StateChanged;

    /// <summary>r249c：编辑态进出事件。MainWindow 用它把「锁定」临时挂起 / 恢复——
    /// 否则浮起后鼠标仍被藏、点击仍被 LockOverlay 拦，用户以为 Ctrl+Alt+E 没生效。</summary>
    public event EventHandler<bool>? EditStateChanged;

    /// <summary>编辑态空闲到「还剩 5 秒沉回」时触发一次，参数是剩余秒数（供角标预告）。</summary>
    public event EventHandler<int>? EditIdleWarning;

    /// <summary>供诊断读：本次编辑态是否已经发过 5 秒预告。</summary>
    internal bool DiagIdleWarned => _idleWarned;

    /// <summary>诊断用：不等 25 秒，直接触发一次 5 秒预告（验角标文案）。</summary>
    internal void DiagFireIdleWarning()
    {
        if (!_editing) return;
        _idleWarned = true;
        EditIdleWarning?.Invoke(this, 5);
    }

    /// <summary>诊断用：把空闲计时推到指定秒数，再走一次真实 tick 分支。</summary>
    internal void DiagTickIdleAt(double seconds)
    {
        if (!_editing || _idleSw == null) return;
        _idleDiagOffset = TimeSpan.FromSeconds(seconds) - _idleSw.Elapsed;
        OnIdleTick(this, EventArgs.Empty);
    }

    public DeskPinService(Window w)
    {
        _w = w ?? throw new ArgumentNullException(nameof(w));
        Current = this;
    }

    /// <summary>
    /// 当前实例（一条进程只有一个）。
    /// <para>★ 给「与贴桌面形态冲突的浮层」用：顶部播报条在贴桌面沉底时不能悬浮
    /// （那套界面的规矩是桌面上只留工作台），而它拿不到 <c>MainWindow._deskPin</c> 这个私有字段。
    /// 走静态引用比加一圈事件更省事，也不引入窗口之间的生命周期耦合。</para>
    /// </summary>
    internal static DeskPinService? Current { get; private set; }

    /// <summary>
    /// r268（A）：让位之后「卡片至少还要剩下多少」（DIP）。低于这个宽度连侧栏 + 一张卡都摆不下。
    /// <para>★ 这是一个「地板」而不是「上限」：预留最多吃到 <c>工作区宽 − 880 − 16</c>，
    /// 剩下全归卡片。以前拿 1180 当硬顶，直接导致 150% 缩放下只让出 84 DIP。</para>
    /// </summary>
    internal const double MinContentDip = 880;

    /// <summary>
    /// r267：本次贴桌面要让给左侧桌面图标的宽度（DIP）。0 = 不让位（整屏铺满）。
    /// <para>★ 为什么把「让多少」单独记出来、而不是直接把窗口砍窄：
    /// 窗口有 <c>MinWidth</c>（1180），砍到 1043 会被 <c>WM_GETMINMAXINFO</c> 顶回去，
    /// 变成「宽度回来了、左边界还在预留处」，右边缘直接溢出屏幕 205px（1080p@150% + 三列图标实测）。
    /// 现在窗口恒等于工作区，由主窗裁窗口区域 + 内容右移来实现让位，宽度永不受最小宽度约束。</para>
    /// </summary>
    public double IconReserveDip { get; private set; }

    /// <summary>
    /// r267：把窗口铺到当前工作区，并重新量一次图标区。
    /// <para>★ 只改窗口矩形与 <see cref="IconReserveDip"/>，不碰样式 / 钩子 / 热键，
    /// 所以分辨率变化后可以随时重跑（改缩放同理）。</para>
    /// </summary>
    void ApplyPinGeometry()
    {
        var wa = SystemParameters.WorkArea;   // 已是 DIP
        if (!double.IsFinite(wa.Width) || wa.Width < 100) return;

        _w.WindowState = WindowState.Normal;
        _w.Left = wa.Left; _w.Top = wa.Top;
        _w.Width = wa.Width; _w.Height = wa.Height;

        IconReserveDip = 0;
        var st = Store.LoadSettings();
        if (!st.DeskPinAvoidIcons) return;

        // ★ 不再写死 96：量桌面图标真实右边界（按 DPI 换算成 DIP），
        // 两列图标 / 125% 缩放都避得开。手动覆盖值 > 0 时直接用它。
        double reserve = DesktopIconProbe.Measure(st.DeskPinIconReserveDip);
        // ★ r268（A）：不再拿「窗口最小宽度 1180」压预留。
        //   1080p@150% 的工作区只有 1280，1180 一压就只剩 84 DIP —— 连一列图标（87）都不够，
        //   三列图标全在窗口底下。窗口本身早已铺满工作区，跟 MinWidth 没有冲突，
        //   唯一会真的被挤坏的是「卡片内容」；所以这里只留一条 880 的地板，其余交给内容去自适应。
        reserve = Math.Min(reserve, Math.Max(0, wa.Width - MinContentDip - 16));
        reserve = Math.Min(reserve, DesktopIconProbe.MaxDip);
        IconReserveDip = Math.Round(reserve, 1);
    }

    /// <summary>
    /// r267：分辨率 / 缩放变了，重新铺一次（图标列数会变，预留宽度必须跟着重测）。
    /// <para>★ 私有字段 <c>_active</c> 为 false 时什么都不做 —— 没贴桌面就别动窗口。</para>
    /// </summary>
    public bool ReapplyGeometry()
    {
        if (!_active || _disposed) return false;
        try
        {
            ApplyPinGeometry();
            StateChanged?.Invoke(this, true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 进入贴桌面。★ 必须等窗口句柄创建出来（OnSourceInitialized 之后）才能调用。
    /// </summary>
    public bool Enter()
    {
        if (_active || _disposed)
        {
            _lastError = _active ? "already active" : "disposed";
            return false;
        }
        try
        {
            // ★ 不能只读 .Handle：未 Show 的窗口它恒为 0（诊断 / 截图辅助就是这种）。
            // EnsureHandle 会强制建句柄并触发 SourceInitialized；句柄已存在时直接复用，不会重入。
            var helper = new WindowInteropHelper(_w);
            _hwnd = helper.Handle;
            if (_hwnd == IntPtr.Zero) _hwnd = helper.EnsureHandle();
            if (_hwnd == IntPtr.Zero) { _lastError = "hwnd is zero"; return false; }

            _oldEx = GetEx(_hwnd).ToInt64();
            _oldState = _w.WindowState;
            _oldL = _w.Left; _oldT = _w.Top; _oldW = _w.Width; _oldH = _w.Height;

            // 矩形取工作区（已让出任务栏）。★ 用 DIP，不要再乘 DPI —— WPF 的 Left/Top 就是 DIP。
            ApplyPinGeometry();

            SetEx(_hwnd, new IntPtr(_oldEx | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
            // 复用现成的 WS_EX_TRANSPARENT + 局部命中钩子；关掉穿透时老师能直接点面板
            bool pass = Store.LoadSettings().DeskPinPassthrough;
            PassthroughOn = pass;
            FloatingHelper.SetClickThrough(_w, pass, Interactive);

            _editing = false;
            _active = true;
            RemoveTaskbarTab();   // r254：先把任务栏那枚按钮摘掉，再干后面的活
            InstallHooks();
            ForceBottom();
            StateChanged?.Invoke(this, true);
            return true;
        }
        catch (Exception ex) { _lastError = ex.ToString(); Rollback(); return false; }
    }

    /// <summary>退出贴桌面，把样式、矩形、热键、钩子全部还原。</summary>
    public bool Exit()
    {
        if (!_active) return false;
        try
        {
            LeaveEdit(silent: true);
            UninstallHooks();
            PassthroughOn = false;
            FloatingHelper.SetClickThrough(_w, false);
            if (_hwnd != IntPtr.Zero) SetEx(_hwnd, new IntPtr(_oldEx));
            RestoreTaskbarTab();   // r254：退出后任务栏按钮要还回去
            _w.Left = _oldL; _w.Top = _oldT; _w.Width = _oldW; _w.Height = _oldH;
            _w.WindowState = _oldState;
        }
        catch { }
        finally
        {
            _active = false;
            _editing = false;
            StateChanged?.Invoke(this, false);
        }
        return true;
    }

    /// <summary>临时浮起来编辑：去掉 NOACTIVATE 与穿透，不再压 Z 序；30 秒无操作沉回去。</summary>
    public bool EnterEdit()
    {
        if (!_active || _editing) return false;
        try
        {
            _editing = true;
            SetEx(_hwnd, new IntPtr((GetEx(_hwnd).ToInt64() & ~WS_EX_NOACTIVATE) | WS_EX_TOOLWINDOW));
            PassthroughOn = false;
            FloatingHelper.SetClickThrough(_w, false);
            SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOSENDCHANGING);
            // r254：Activate 有可能让 shell 把任务栏按钮又建出来，摘一次
            RemoveTaskbarTab();
            // ★ Activate 只是"锦上添花"让焦点回来；未 Show 的诊断窗 / 某些环境会抛异常，
            //   绝不能因此让整个编辑态回滚（否则老师点一下就弹回贴桌面）。
            try { _w.Activate(); } catch { }
            // 每秒一跳：既能 30 秒到点沉回，也能在剩 5 秒时发一次预告。
            // ★ 原来只有一枚 30 秒 timer，无法提前提示；改成 Stopwatch 计时后
            //   NoteEditActivity 只要 Restart，中途松手 / 按键都从头算。
            _idleWarned = false;
            _idleDiagOffset = TimeSpan.Zero;
            _idleSw = Stopwatch.StartNew();
            _idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _idle.Tick += OnIdleTick;
            _idle.Start();
            StateChanged?.Invoke(this, true);
            EditStateChanged?.Invoke(this, true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>从编辑态沉回贴桌面。</summary>
    public bool LeaveEdit(bool silent = false)
    {
        if (!_active || !_editing) return false;
        try
        {
            _idle?.Stop();
            _idle = null;
            _idleSw?.Stop();
            _idleSw = null;
            _idleWarned = false;
            _editing = false;
            SetEx(_hwnd, new IntPtr(GetEx(_hwnd).ToInt64() | WS_EX_NOACTIVATE));
            bool passBack = Store.LoadSettings().DeskPinPassthrough;
            PassthroughOn = passBack;
            FloatingHelper.SetClickThrough(_w, passBack, Interactive);
            ForceBottom();
            if (!silent)
            {
                StateChanged?.Invoke(this, true);
                EditStateChanged?.Invoke(this, false);
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>编辑态里有任何鼠标 / 键盘动作就重新计时（连预告一起撤销）。</summary>
    internal void NoteEditActivity()
    {
        if (_idle == null || _idleSw == null) return;
        _idleSw.Restart();
        _idleDiagOffset = TimeSpan.Zero;
        if (_idleWarned)
        {
            _idleWarned = false;
            EditIdleWarning?.Invoke(this, 0);   // 0 = 撤销预告，角标恢复原文案
        }
    }

    void OnIdleTick(object? sender, EventArgs e)
    {
        if (_idleSw == null) return;
        var elapsed = _idleSw.Elapsed + _idleDiagOffset;
        if (elapsed >= EditIdle)
        {
            LeaveEdit(silent: false);
            return;
        }
        if (!_idleWarned && elapsed >= EditIdle - TimeSpan.FromSeconds(5))
        {
            _idleWarned = true;
            EditIdleWarning?.Invoke(this, 5);
        }
    }

    void ForceBottom()
    {
        if (_hwnd == IntPtr.Zero || _editing) return;
        // 这里不设 SWP_NOACTIVATE：进入贴桌面时窗口本来就没焦点
        SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
        // ★ r254 兜底：Win+D / 从任务栏还原 / shell 刷新都可能把按钮重新建出来，
        //   每次沉底顺手再摘一次（DeleteTab 幂等，重复调用没有副作用）。
        RemoveTaskbarTab();
    }

    void InstallHooks()
    {
        var src = HwndSource.FromHwnd(_hwnd);
        if (src != null)
        {
            _hook = PinHook;
            src.AddHook(_hook);
        }

        // ★ 穿透窗收不到普通 KeyDown：Ctrl+Alt+E/D 必须注册成全局热键。
        // HWND 自己收 WM_HOTKEY，不要求它是前台窗口。
        // ★ 必须分别注册：Ctrl+Alt+E 常被输入法 / 显卡驱动占用，
        //   用 && 连写会让占用时连 Ctrl+Alt+D 都不注册，退出热键一起失灵。
        _editHotkeyOk = RegisterHotKey(_hwnd, HOTKEY_EDIT, MOD_CONTROL | MOD_ALT, VK_E);
        _exitHotkeyOk = RegisterHotKey(_hwnd, HOTKEY_EXIT, MOD_CONTROL | MOD_ALT, VK_D);
        _hotkeys = _editHotkeyOk || _exitHotkeyOk;

        _winEventProc = WinEventCallback;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZESTART,
            IntPtr.Zero, _winEventProc, IntPtr.Zero, 0, WINEVENT_OUTOFCONTEXT);

        // r254：贴桌面期间把 Alt+F4 吃掉（否则会连关悬浮窗，最后弹关机面板）
        InstallAltF4Guard();

        // 兜底：Win+D 被某些桌面软件改写时不发事件，1 秒查一次 IsIconic（只在贴桌面态存在）
        _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _watch.Tick += (_, _) =>
        {
            if (!_active || !Store.LoadSettings().DeskPinRestoreOnShowDesktop) return;
            if (_hwnd != IntPtr.Zero && IsIconic(_hwnd))
            {
                // ★ SW_SHOWNOACTIVATE：绝不能把它还原到前台，否则老师正打的字全丢了
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                ForceBottom();
            }
        };
        _watch.Start();
    }

    void UninstallHooks()
    {
        // r254：先卸 Alt+F4 守卫，再卸热键 / 事件钩子
        UninstallAltF4Guard();
        if (_hwnd != IntPtr.Zero)
        {
            if (_hook != null) HwndSource.FromHwnd(_hwnd)?.RemoveHook(_hook);
            if (_editHotkeyOk) UnregisterHotKey(_hwnd, HOTKEY_EDIT);
            if (_exitHotkeyOk) UnregisterHotKey(_hwnd, HOTKEY_EXIT);
        }
        _hook = null;
        _hotkeys = false;
        _editHotkeyOk = false;
        _exitHotkeyOk = false;
        if (_winEventHook != IntPtr.Zero) UnhookWinEvent(_winEventHook);
        _winEventHook = IntPtr.Zero;
        _winEventProc = null;
        _watch?.Stop();
        _watch = null;
    }

    IntPtr PinHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_active) return IntPtr.Zero;

        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_EDIT)
            {
                if (_editing) LeaveEdit(); else EnterEdit();
                handled = true;
            }
            else if (id == HOTKEY_EXIT)
            {
                Exit();
                handled = true;
            }
            return IntPtr.Zero;
        }

        // ★ 不在编辑态才压 Z 序：编辑态要临时浮起来让人点，压住就点不到了
        if (msg != WM_WINDOWPOSCHANGING || _editing || hwnd != _hwnd) return IntPtr.Zero;
        try
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.hwndInsertAfter = HWND_BOTTOM;
            wp.flags &= ~SWP_NOZORDER;     // 不清这个位，系统根本不理 hwndInsertAfter
            Marshal.StructureToPtr(wp, lParam, false);
            // 不要 handled=true：WPF / MaximizeBoundsHook 之后还要读这个结构
        }
        catch { }
        return IntPtr.Zero;
    }

    void WinEventCallback(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint thread, uint time)
    {
        if (!_active || hwnd != _hwnd) return;
        if (!Store.LoadSettings().DeskPinRestoreOnShowDesktop) return;
        // OUTOFCONTEXT 回调不在 UI 线程，切回来再做窗口操作
        try
        {
            _w.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_active) return;
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                ForceBottom();
            }));
        }
        catch { }
    }

    void Rollback()
    {
        try { UninstallHooks(); } catch { }
        _active = false;
        _editing = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_active) Exit();
        _disposed = true;
        if (ReferenceEquals(Current, this)) Current = null;
    }
}
