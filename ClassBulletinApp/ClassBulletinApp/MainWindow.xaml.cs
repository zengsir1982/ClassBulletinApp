using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;
// UseWindowsForms=true 会把 System.Drawing 带进隐式 using，Brush/Brushes 于是和
// System.Windows.Media 撞名（CS0104）。这里钉死用 WPF 那套；System.Drawing 的 Icon
// 本来就是全限定写法，不受影响。
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace ClassBulletinApp;

public partial class MainWindow : Window
{
    /// <summary>诊断用：打开时把「提醒设置」页滚到最底部（<c>--shot mainremindend</c>）。</summary>
    internal bool ReminderScrollEnd;

    /// <summary>诊断用：打开时展开「信息管理 → ③ 同步设置」（<c>--shot maininfoopen</c>）。</summary>
    internal bool InfoSettingsExpanded;

    /// <summary>诊断用：打开便签管理页后滚到底（<c>--shot mainnotes</c>），否则「其他便签」那几张卡在折叠区外。</summary>
    internal bool NotesScrollEnd;

    /// <summary>诊断用：打开「显示设置」页后滚到底（<c>--shot maindisplayend</c>），界面主题那张卡在首屏之外。</summary>
    internal bool DisplayScrollEnd;

    private bool _isFull;
    private bool _locked;
    // r251：本次编辑态里用户是否显式按过 Ctrl+L 解锁。显式意图优先，沉回时不补锁。
    private bool _relockSuppressedForThisEdit;
    // r249c：浮起编辑时「挂起」锁定的标记。_locked 本身不变，只是临时放行鼠标 / 点击，
    // 沉回编辑态时按这个标记恢复，避免"浮起来了却点不动、鼠标也不见"。
    private bool _lockSuspendedByEdit;
    // r249：贴桌面（置底常驻）。★ 只在 OnSourceInitialized 之后 Enter —— 那时句柄才存在。
    private DeskPinService? _deskPin;
    // r250：贴桌面「收窄外壳」（顶栏 52→36 / 侧栏 104→56 图标化 / 底栏→24 / 二级条收起）。
    // ★ 必须逐条记住被藏控件的原始可见性再还原：有的控件本来就是 Collapsed
    //   （如「我的课表」只在教师模式出现），一律写回 Visible 会把它们弄出来。
    private bool _chromeCollapsed;
    private double _chromePreTitleMinH = 42;
    private double _chromePreNavMinW = 56;
    private Thickness _chromePreStatusPad = new Thickness(16, 8, 16, 8);
    private double _chromePreStatusFont = 14;
    private TextWrapping _chromePreStatusWrap = TextWrapping.Wrap;
    private readonly Dictionary<FrameworkElement, Visibility> _chromeHides = new();

    // r331：侧栏改回常驻不悬浮 —— 默认 56px 图标窄栏（文字隐藏），由顶栏 BtnNavToggle 切换展开（152px 图标 + 文字）/ 收起。
    private bool _navExpanded;
    private const double NavRailCollapsedWidth = 56;
    private const double NavRailExpandedWidth = 152;
    // r3xx（D）：座位页专注 / 展示模式（收起顶栏、侧栏、底栏，只留页面自己的 36px 浮条）。
    private bool _focusMode;
    private Thickness _focusPrePaperMargin;
    private Brush? _focusPrePaperBg;
    private static readonly string[] NavButtonNames =
        { "NavBtnToday", "NavBtnWeek", "NavBtnSeat", "NavBtnGrades", "NavBtnContent", "NavBtnMessage", "NavBtnAppearance", "NavBtnSetting" };
    private bool _exiting;

    /// <summary>P1 新导航：诊断 / 托盘是否显式指定过起始页。没指定才默认落到「今日」。</summary>
    private bool _initialTabSet;

    private ScheduleWindow? _schWin;
    private NotificationWindow? _notifWin;
    private HomeworkWindow? _hwWin;
    private MissingWindow? _msWin;
    private CountdownWindow? _cdWin;
    private DutyWindow? _dutyWin;
    private NoticeWindow? _noticeWin;
    private bool _schOn, _notOn, _hwOn, _msOn, _cdOn, _dutyOn, _noticeOn;

    /// <summary>状态栏右端的「停止播报」小胶囊（r264）。同时进贴桌面穿透白名单。</summary>
    private Controls.VoiceStopChip? _voiceChip;

    private System.Windows.Forms.NotifyIcon? _tray;

    // r147：待办角标。_lastTodo 只用来判断「从 0 变正」才闪，不做永久闪。
    private int _lastTodo = -1;

    // 教师个人课表下拉（支持输入姓名查询）
    private List<string> _allTeachers = new();
    private bool _teacherGuard;
    private bool _classGuard;   // 从设置反向同步班级下拉时防止 SelectionChanged 递归
    private bool _titleLoading; // 加载标题栏设置时防止事件递归

    // 桌面最大化窗口自动隐藏
    private readonly DispatcherTimer _winTimer;
    private bool _maxActive;
    /// <summary>教室机课程卡按作息自动翻页用的「上次刷新的分钟」，避免 2 秒轮询反复重画。</summary>
    private int _lastLessonMinute = -1;
    private bool _lessonScopeRefreshing;

    /// <summary>提醒设置控件是否已就绪（避免 XAML 加载期 TextChanged 触发保存）。</summary>
    private bool _remindReady;

    // ★ r115：界面"上次装载时的 settings.json 戳"。
    //   下发设置 / 随包应用 / 手动导入 / 外部手工改文件都会推高戳，但控件不会自己变。
    //   切页时比对一次，只有真的被外部改过才重新装载 —— 既不显示旧值，也不会冲掉用户正在输入的内容。
    private DateTime _stampReminder = DateTime.MinValue;
    private DateTime _stampInfo = DateTime.MinValue;

    public ObservableCollection<string> ClassNames { get; } = new();

    /// <summary>打开时默认选中的标签页下标（0=周课程表,1=数据管理,2=显示设置,3=提醒设置,4=通知公告,
    /// 5=便签管理,6=信息管理,7=用户中心,8=关于,9=今日首页）。
    /// 与 LayoutWindow 一样必须走属性 setter：对象初始化器的赋值发生在构造函数之后。
    /// 0~8 的顺序一个都不能动：悬浮窗快捷入口、托盘命令、截图目标都按这些下标跳转。</summary>
    public int InitialTabIndex
    {
        set
        {
            _initialTabSet = true;
            if (MainTabs != null && MainTabs.Items.Count > 0)
                MainTabs.SelectedIndex = Math.Clamp(value, 0, MainTabs.Items.Count - 1);
            ApplyNavGroup(GroupOfTab(value), false);
        }
    }

    public MainWindow()
    {
        // ★ 顺序要紧：AllowsTransparency 只能在窗口句柄创建前设一次（Show 之后就抛异常），
        //   所以「要不要分层窗口」这一项必须在 InitializeComponent 之前读出来。
        //   默认关闭 —— 开着等于整窗软件渲染，机房老机器 / 投屏会发钝。
        _layeredShell = Store.LoadSettings().ShellLayered;

        InitializeComponent();
        ApplyShellChromeMode();
        FitToWorkArea();

        // r331：侧栏默认 56px 图标窄栏（只剩图标、收起文字），只由顶栏图标展开 / 收起；不悬浮、不悬停弹出。
        try
        {
            SetNavLabels(false);
            PreviewMouseDown += (_, e) =>
            {
                if (MoreMenuPopup?.IsOpen == true && !MoreMenuPopup.IsMouseOver && !BtnMore.IsMouseOver)
                    MoreMenuPopup.IsOpen = false;
            };
            Deactivated += (_, _) =>
            {
                if (MoreMenuPopup?.IsOpen == true) MoreMenuPopup.IsOpen = false;
            };
            UpdateNavToggleUi();
            PreviewKeyDown += Window_FocusPreviewKeyDown;
        }
        catch { }

        // r264：状态栏右端那颗「停止播报」小胶囊（没有播报时自己收起，不占位）。
        // ★ 它是「贴桌面沉底 + 通知条已关」那种形态下的最后一处入口：顶部播报条刻意不悬浮，
        //   全屏裁决窗 / 提醒卡又都不在，只剩这里。没有播报时 Collapsed，白名单自动跳过。
        try
        {
            // r265：状态栏用 30 高紧凑版——播报时不能把常驻底栏撑高一截；红色实心照样显眼。
            _voiceChip = new Controls.VoiceStopChip(false, true) { VerticalAlignment = VerticalAlignment.Center };
            VoiceChipHost.Children.Add(_voiceChip);
        }
        catch { }

        // 便签编辑窗的「显示 / 隐藏」按钮：主窗是唯一知道各便签窗口活没活着的人，
        // 把查询与切换挂到桥上，编辑窗不用各自去抓主窗实例。
        NoteVisibilityHub.Query = IsNoteVisible;
        NoteVisibilityHub.Toggle = ToggleNoteVisibility;

        _deskPin = new DeskPinService(this);
        // r250：穿透态下只放行细条上那两个按钮，其余区域照旧穿透到桌面。
        // ★ 四个都要在：浮动按钮 + 确认条底板 + 条上两个按钮。
        //   底板漏了的话，点确认条空白处会穿到桌面，看着像「确认条坏了」。
        _deskPin.Interactive = new FrameworkElement[]
            { BtnDeskPinAction, DeskPinConfirm, BtnDeskPinConfirmUnlock, BtnDeskPinConfirmCancel, BtnEditLock, _voiceChip, DeskPinInsetGrip };

        // 触摸中继：贴桌面穿透态下，手指点白名单按钮由窗口消息层直接派发 Click。
        // ★ 为什么必须自己来：穿透窗口（WS_EX_TRANSPARENT + NOACTIVATE）上 WPF 的
        //   「触摸→鼠标」转换不成立 —— 鼠标能点、手指点不动。详见 DeskPinTouchRelay 注释。
        //   只在「穿透开 且 非编辑态」接管，否则会和 WPF 自己重复触发。
        // 日志范围比接管范围宽：贴桌面态就把指针/触摸消息全记下来，
        // 这样「只来了悬停没来按下」也能从日志里看出来，不会被误读成「什么都没发生」。
        DeskPinTouchRelay.Attach(this, TouchRelayGate, () => _deskPin.Interactive,
                                 () => _deskPin.IsActive);

        // 长按解锁：手指走中继的按下/松手，鼠标走 WPF 的按下/松手 —— 两条都接上，
        // 否则「手指能长按、鼠标不能」会变成新的不一致。
        DeskPinTouchRelay.PressStarted += el =>
        {
            if (ReferenceEquals(el, BtnDeskPinAction)) BeginHoldRing();
        };
        DeskPinTouchRelay.PressEnded += el =>
        {
            if (ReferenceEquals(el, BtnDeskPinAction)) EndHoldRing();
        };
        BtnDeskPinAction.PreviewMouseLeftButtonDown += (_, _) => BeginHoldRing();
        BtnDeskPinAction.PreviewMouseLeftButtonUp += (_, _) => EndHoldRing();
        BtnDeskPinAction.MouseLeave += (_, _) => EndHoldRing();
        // r258：这套东西（按钮 + 环 + 确认条 + 编辑态胶囊）共用一个可拖动的锚点。
        // ★ 挂在 Preview 上且不吞事件：拖动靠移动量判定，单击/长按的主路径一切照旧。
        BtnDeskPinAction.PreviewMouseLeftButtonDown += Dock_PreviewMouseDown;
        BtnDeskPinAction.PreviewMouseMove += Dock_PreviewMouseMove;
        BtnDeskPinAction.PreviewMouseLeftButtonUp += Dock_PreviewMouseUp;
        BtnDeskPinAction.LostMouseCapture += Dock_LostCapture;
        BtnEditLock.PreviewMouseLeftButtonDown += Dock_PreviewMouseDown;
        BtnEditLock.PreviewMouseMove += Dock_PreviewMouseMove;
        BtnEditLock.PreviewMouseLeftButtonUp += Dock_PreviewMouseUp;
        BtnEditLock.LostMouseCapture += Dock_LostCapture;
        ApplyDockLayout();
        _deskPin.StateChanged += (_, active) =>
        {
            // r267：贴桌面不再「砍窄窗口」（那会被 MinWidth 顶回去、右边缘溢出屏幕），
            //   改成「窗口铺满工作区 + 窗口区域从让位宽度开始切」。
            // r268（A）：让位按图标真实需要给足，不再被 1180 压成 84 —— 卡片窄一点，图标完整露出来。
            _deskPinNeedDip = active ? _deskPin.IconReserveDip : 0;
            _deskPinInsetDip = _deskPinNeedDip;
            if (active) ApplyShellGeometry();     // 贴桌面时顺带把圆角收掉（原来单独调 ApplyWindowRegion(0)）
            else ApplyShellStyle();               // 退出后按用户原设置画回来
            ApplyDeskPinGrip(active);
            RefreshDeskPinChrome();               // r250：进出贴桌面都要重算是否折叠外壳
        };
        // r249c：编辑态进出 → 挂起 / 恢复锁定。★ _locked 不动，只是临时放行鼠标和点击。
        // r252：编辑态角标里的「锁定并沉回」——触屏机上没有 Ctrl+L，手指要有明确的交回展示态的入口。
        // ★ 角标平时 Opacity=0，必须同步关掉命中测试，否则透明按钮仍会挡住下面内容。
        BtnEditLock.Click += (_, _) =>
        {
            // r258：拖完松手会补一次 Click —— 那一下是「没拖到位」，不是「我要锁定」
            if (Environment.TickCount64 - _dockDragEndTick < DockClickSwallowMs) return;   // r258：拖动松手补的那次 Click
            if (!_locked) ToggleLock();
            _deskPin?.LeaveEdit();
            // r260：LeaveEdit() 已经在编辑态时会同步抛 EditStateChanged(false)，那里会收；
            // 但它「本来就不在编辑态」时什么都不做（空闲自动沉回后再点一次胶囊），
            // 这里必须自己再收一次 —— 幂等，重复调用无害。
            HideEditBadge();
            TxtStatus.Text = "已锁定并沉回桌面展示";
        };
        // 窗口尺寸变了要重算锚点：坞记的是「离右/下边缘多少」，换分辨率后可能把按钮推到窗外
        SizeChanged += (_, _) =>
        {
            if (_deskPin?.IsActive == true || _dockOverrideRight != null) ApplyDockLayout();
        };

        // r267：分辨率 / 缩放变了必须重排 —— 原来整个工程没有任何监听，
        //   程序开着把缩放从 100% 改到 150%，窗口还按 1400×900 DIP 摆着，直接整块跑出屏幕。
        //   ★ SystemEvents 是静态事件，OnClosing 里必须解绑，否则留一个已关窗的强引用。
        try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch { }

        _deskPin.EditIdleWarning += (_, seconds) =>
        {
            bool willRelock = seconds > 0 && !_locked && !_relockSuppressedForThisEdit
                && (_diagRelockOnIdle ?? ShouldRelockOnIdle(BoardSyncService.IsClassroomMachine, Store.LoadSettings()));
            SetEditHint(seconds > 0
                ? (willRelock ? "编辑中：即将沉回并自动锁定 · 5 秒" : "编辑中：即将沉回 · 5 秒")
                : EditHintDefault);
        };
        _deskPin.EditStateChanged += (_, editing) =>
        {
            if (editing)
            {
                // 新一次编辑：显式解锁标记清零，5 秒预告也从头算
                _relockSuppressedForThisEdit = false;
                if (_locked)
                {
                    _lockSuspendedByEdit = true;
                    LockOverlay.Visibility = Visibility.Collapsed;
                    Cursor = System.Windows.Input.Cursors.Arrow;
                }
                // r259：提示写在状态栏（原来那块右上角角标会挡住按钮和卡片标题）。
                //   ★ 真正的显示放到 RefreshDeskPinChrome() 之后 —— 还原外壳会用 _chromeHides
                //     把 TxtEditHint 打回收窄前的 Collapsed，先设了也会被覆盖。
                ShowEditLockButton(show: true);
            }
            else
            {
                if (_lockSuspendedByEdit)
                {
                    _lockSuspendedByEdit = false;
                    if (_locked) LockOverlay.Visibility = Visibility.Visible;
                }
                // r251：只补「解锁态编辑」这一路。锁定挂起那一路上面已经恢复了，
                //   不再重复 ToggleLock（否则会误解锁）。
                if (!_locked && !_relockSuppressedForThisEdit
                    && (_diagRelockOnIdle ?? ShouldRelockOnIdle(BoardSyncService.IsClassroomMachine, Store.LoadSettings())))
                {
                    ToggleLock();   // 内部会刷新 LockOverlay 与右下角白名单按钮
                    TxtStatus.Text = "编辑空闲已沉回桌面，并自动锁定";
                }
                // ★ 收起放在下面 RefreshDeskPinChrome() 之后：先收的话 ApplyCompactChrome 会把
                //   TxtEditHint 的 Collapsed 记成「原始状态」，退出贴桌面时又按 Collapsed 还原，
                //   看着像提示自己坏了。更关键的是「胶囊」当初只在这里没被收 —— 见 HideEditBadge。
            }
            // r250：编辑态必须把完整外壳还回来 —— 老师浮起来就是为了切页、改设置、改通知
            RefreshDeskPinChrome();
            // r267：图标区调整条只在编辑态露出来（展示态留一条线在屏幕上没有意义）
            ApplyDeskPinGrip(_deskPin.IsActive);
            if (editing) SetEditHint(EditHintDefault);
            // r260：编辑态结束 = 编辑态那一套（状态栏提示 / 「锁定并沉回」胶囊 / 长按环）一次收干净。
            //   此前只在 StopDeskPin 里收，于是「点胶囊沉回」这条路把胶囊一路留在屏上，
            //   和刚露出来的挂锁（+ 它的环）叠在同一个角。
            else HideEditBadge();
        };
        // 编辑态里的任何操作都把「30 秒自动沉回」重新计时
        PreviewMouseDown += (_, _) => _deskPin?.NoteEditActivity();
        PreviewKeyDown += (_, _) => _deskPin?.NoteEditActivity();
        // r248：启动时按「墓碑保留期」清一次通知（默认 15 天，0 = 永不自动删）。
        // 只跑一次：挂在轮询 / 刷新链上会反复写盘。诊断模式 EnablePersistence=false，天然不写。
        try { ScheduleCore.Services.NotificationCleanupService.SweepOnStartupOnce(); } catch { }
        // r231：在显示之前就把外壳换好，否则会先闪一下别的底色再变
        ApplyShellStyle();
        CbClass.ItemsSource = ClassNames;

        // 桌面最大化窗口监视（2 秒轮询，开销极小）
        _winTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _winTimer.Tick += (_, _) => { CheckMaxWindow(); RefreshLessonScopeOnMinute(); };
        _winTimer.Start();

        // 悬浮课表底部的快捷按钮在这里落地。
        // 用事件总线而不是让悬浮窗持有本窗口引用：诊断模式（--shot schedulewin）会单独 new
        // 一个 ScheduleWindow，没有主窗口可调，直接调用会空引用。
        AppEvents.QuickOpenHomework += OnQuickOpenHomework;
        AppEvents.QuickOpenMissing += OnQuickOpenMissing;
        AppEvents.QuickOpenCustomNote += OnQuickOpenCustomNote;
        AppEvents.QuickOpenCountdown += OnQuickOpenCountdown;
        AppEvents.QuickOpenDuty += OnQuickOpenDuty;
        AppEvents.QuickOpenSettings += OnQuickOpenSettings;
        AppEvents.QuickOpenWeek += OnQuickOpenWeek;
        AppEvents.QuickOpenPublish += OnQuickOpenPublish;
        AppEvents.QuickOpenInfoLedger += OnQuickOpenInfoLedger;
        AppEvents.QuickOpenNotice += OnQuickOpenNotice;
        AppEvents.QuickOpenBoard += OnQuickOpenBoard;
        // r335 课堂浮层：悬浮课表两个胶囊 → 主窗复核权限 / 模块 → 交 ClassroomOverlayService
        AppEvents.QuickOpenSeatPage += OnQuickOpenSeatPage;
        AppEvents.QuickOpenGradesPage += OnQuickOpenGradesPage;
        AppEvents.QuickActionsChanged += OnQuickActionsChanged;
        // r335 课堂浮层：收起后让主窗的座位 / 成绩页面重载（浮层里可能改过考勤 / 点评 / 分数）；
        // 设置变化（把手右键隐藏、改键）时同步设置页控件。
        ClassroomOverlayService.Hidden += OnClassroomOverlayHidden;
        ClassroomOverlayService.SettingsChanged += OnClassroomOverlaySettingsChanged;
        AppEvents.QuickToolsStateQuery += OnQuickToolsStateQuery;
        AppEvents.QuickCheckUpdate += OnQuickCheckUpdate;
        // r270：通知一改（发布 / 同步 / 删除），贴桌面顶栏那条公告要立刻跟着变
        AppEvents.NotificationChanged += OnNotificationChangedForAnnounce;

        // 球上右键「隐藏」时，这里的勾选要跟着取消（球是常驻窗口，两边状态必须一致）
        AppEvents.HandwritingBallChanged += OnHandwritingBallChanged;

        // 页面级滚动已经打开触摸拖动（XAML 里 PanningMode="VerticalOnly"），
        // 但 ScrollViewer 在触摸按下的一瞬间就会捕获触摸并吃掉事件，落到子控件上的触摸
        // 也就不再下发 —— 语速 / 音量两个滑块会变成「一拖就滚页面、滑块纹丝不动」，
        // 嵌套的说明框同理。窗口的 PreviewTouchDown（隧道最外层，比 ScrollViewer 的类处理更早）
        // 里先看落点，命中滑块或「自己能滚的嵌套框」时把外层 ScrollViewer 的接管临时关掉。
        // 处理函数挂在 XAML 的 PreviewTouchDown 上，不在代码里 new 委托（省掉类型名依赖）。
    
        GlassChrome.Prepare(this);}

    /// <summary>
    /// 触摸落点保护：页面滚动开起来之后，滑块与嵌套滚动框仍然要能被手指直接操作。
    /// <para>做法是「临时摘掉外层 ScrollViewer 的接管」而不是标记事件已处理 —— 标记已处理会连
    /// 滑块自己也收不到触摸。摘掉只影响这一次按下（ScrollViewer 只在 TouchDown 时读 PanningMode），
    /// 所以按着不放拖动也不会中途被抢，延时恢复即可。</para>
    /// </summary>
    private void OnPreviewTouchDownKeepInnerTouch(object sender, TouchEventArgs e)
    {
        try
        {
            var dep = e.OriginalSource as DependencyObject;
            var host = FindTouchHostScrollViewer(dep);
            if (host == null || host.PanningMode == PanningMode.None) return;

            var old = host.PanningMode;
            host.PanningMode = PanningMode.None;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                host.PanningMode = old;
            };
            timer.Start();
        }
        catch
        {
            // 触摸自适应失败最多是「滑块拖不动」，绝不打断正常使用
        }
    }

    /// <summary>落点是否属于「必须自己处理触摸」的控件；是的话返回应当让位的那层 ScrollViewer。</summary>
    private static ScrollViewer? FindTouchHostScrollViewer(DependencyObject? dep)
    {
        // ① 滑块：滑块自己会滚（例外：滑块在哪个 ScrollViewer 里就摘哪个）
        var slider = FindAncestor<Slider>(dep);
        if (slider != null) return FindAncestor<ScrollViewer>(dep);

        // ② 嵌套滚动框（例如「关于」页里 150 高的发行说明）：它自己能滚就禁掉它的外层
        var inner = FindAncestor<ScrollViewer>(dep);
        if (inner == null || inner.ScrollableHeight <= 0.5) return null;

        if (inner.PanningMode == PanningMode.None) inner.PanningMode = PanningMode.VerticalOnly;
        return FindAncestor<ScrollViewer>(VisualTreeHelper.GetParent(inner));
    }

    private static T? FindAncestor<T>(DependencyObject? dep) where T : DependencyObject
    {
        while (dep != null)
        {
            if (dep is T t) return t;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return null;
    }

    /// <summary>
    /// 把控制面板的尺寸收进当前屏幕的工作区（只缩不放）。
    /// <para><b>为什么需要：</b>XAML 里 <c>Height="900"</c> 是按 100% 缩放（1080p 工作区约 1040 DIP）
    /// 调出来的。屏幕改成 125% 缩放后，系统只给程序 1536×830 左右的逻辑画布，900 大于 830，
    /// 而 <c>CenterScreen</c> 会忠实居中，于是顶部工具栏和底部按钮各被切掉一截 —— 而且窗口本身
    /// 没有滚动条，用户既看不到也拖不动，只能改系统缩放。</para>
    /// <para>★ r267：原来写的是 <c>maxH = Math.Max(MinHeight, wa.Height - 24)</c> ——
    /// <c>MinHeight=700</c> 会反过来赢过 <c>wa.Height-24</c>，于是 1080p@150%（工作区只有 672 DIP）
    /// 上「收尺寸」这一步等于没做：窗口仍是 700 高，上下各切掉 14 DIP，顶栏和底栏同时看不见。
    /// 现在先把下限本身降到装得下，再收尺寸 —— 下限让步给屏幕，而不是让屏幕让步给下限。</para>
    /// </summary>
    private void FitToWorkArea()
    {
        try
        {
            var wa = SystemParameters.WorkArea;          // 已是 DIP，跟随当前 DPI
            if (!double.IsFinite(wa.Width) || wa.Width < 100) return;

            // 下限先自适应：1080p@150% → 1280×672 的工作区，1180×700 根本装不下
            MinWidth = Math.Min(1024, Math.Max(880, wa.Width - 24));
            MinHeight = Math.Min(640, Math.Max(520, wa.Height - 24));

            if (Width > wa.Width - 24) Width = Math.Max(MinWidth, wa.Width - 24);
            if (Height > wa.Height - 24) Height = Math.Max(MinHeight, wa.Height - 24);
        }
        catch
        {
            // 取不到工作区（极老的系统 / 远程会话）就保持 XAML 原尺寸，至少不会崩
        }
    }

    /// <summary>
    /// r267：屏幕分辨率 / 缩放变了。重算三样东西：窗口尺寸下限（工作区可能变小）、
    /// 外壳几何（让位与区域）、贴桌面的矩形与图标区（图标列数会跟着变）。
    /// <para>★ 事件在别的线程抛，必须切回 UI 线程；再等一帧，让系统先把新的工作区摆好。</para>
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    FitToWorkArea();
                    ApplyShellGeometry();
                    if (_deskPin?.IsActive == true) _deskPin.ReapplyGeometry();
                }
                catch { }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
        catch { }
    }

    /// <summary>球被隐藏后，把控制面板里的勾选和托盘菜单的勾选一起同步。</summary>
    private void OnHandwritingBallChanged()
    {
        try
        {
            bool on = Store.LoadSettings().ShowHandwritingBall;
            if (ChkHandBall != null) ChkHandBall.IsChecked = on;
            UpdateTrayMenuState();
        }
        catch { }
    }

    // ---------- 悬浮课表快捷按钮（作业 / 缺交 / 便签 / 更新课表） ----------

    private void OnQuickOpenHomework()
    {
        if (!UserSession.CanEditBoard)
        {
            TxtStatus.Text = "当前账号（" + UserSession.Caption + "）没有编辑作业公示的权限，"
                + "需要管理员在「用户管理 → 角色权限」里打开。";
            return;
        }
        ShowHomeworkWin();
    }

    private void OnQuickOpenMissing()
    {
        if (!UserSession.CanEditBoard)
        {
            TxtStatus.Text = "当前账号（" + UserSession.Caption + "）没有编辑缺交名单的权限。";
            return;
        }
        ShowMissingWin();
    }

    /// <summary>
    /// 悬浮课表「便签」快捷入口。
    /// <para>一张便签都没有 → 走「＋ 新增」同一条流程，直接弹出编辑窗口让人马上能输入；</para>
    /// <para>已有便签 → 把该显示的便签摆出来并置前，不弹对话框（改内容在便签上双击或点「编辑」；
    /// 新增 / 删除其它便签也在那个编辑窗口里，避免这里再多一层选择界面）。</para>
    /// </summary>
    private void OnQuickOpenCustomNote()
    {
        if (!UserSession.CanEditBoard)
        {
            TxtStatus.Text = "当前账号（" + UserSession.Caption + "）没有编辑便签的权限，"
                + "需要管理员在「用户管理 → 角色权限」里打开。";
            return;
        }

        try
        {
            var s = Store.LoadSettings();
            var list = s.CustomNotes ??= new System.Collections.Generic.List<CustomNote>();

            if (list.Count == 0)
            {
                BtnCustomNote_Click(this, new RoutedEventArgs());
                return;
            }

            // 只放出「标记为显示」的便签，不把老师刻意隐藏的全部翻出来；
            // 全都隐藏过时至少放出第一张，否则点快捷等于没反应。
            var visible = list.Where(n => n.Visible).ToList();
            if (visible.Count == 0)
            {
                list[0].Visible = true;
                Store.SaveSettings(s);
                visible.Add(list[0]);
            }

            foreach (var n in visible) ShowCustomNote(n.Id);

            TxtStatus.Text = visible.Count == 1
                ? "已在桌面显示自定义便签（双击便签或点「编辑」可修改内容）。"
                : $"已在桌面显示 {visible.Count} 张自定义便签（双击便签或点「编辑」可修改内容）。";
        }
        catch (Exception ex) { TxtStatus.Text = "打开自定义便签失败：" + ex.Message; }
    }

    /// <summary>悬浮课表「倒计时」快捷入口：显示并置前倒计时便签（一张都没有时直接打开编辑窗口）。</summary>
    private void OnQuickOpenCountdown()
    {
        if (!UserSession.CanEditBoard)
        {
            TxtStatus.Text = "当前账号（" + UserSession.Caption + "）没有编辑便签的权限，"
                + "需要管理员在「用户管理 → 角色权限」里打开。";
            return;
        }
        try
        {
            bool empty = Store.LoadCountdown().Items.Count == 0;
            ShowCountdownWin();
            if (empty) OpenCountdownEditor();
            TxtStatus.Text = "倒计时便签已显示（双击便签可编辑事件）。";
        }
        catch (Exception ex) { TxtStatus.Text = "打开倒计时失败：" + ex.Message; }
    }

    /// <summary>悬浮课表「值日」快捷入口：显示并置前值日生名单便签。</summary>
    private void OnQuickOpenDuty()
    {
        if (!UserSession.CanEditBoard)
        {
            TxtStatus.Text = "当前账号（" + UserSession.Caption + "）没有编辑便签的权限，"
                + "需要管理员在「用户管理 → 角色权限」里打开。";
            return;
        }
        try
        {
            // 用 LiveCount：只有墓碑（全删过）也算空，否则会显示一张什么都没有的便签
            bool empty = Store.LoadDuty().LiveCount == 0;
            ShowDutyWin();
            if (empty) OpenDutyEditor();
            TxtStatus.Text = "值日生名单已显示（双击便签可编辑）。";
        }
        catch (Exception ex) { TxtStatus.Text = "打开值日生名单失败：" + ex.Message; }
    }

    /// <summary>
    /// 悬浮课表「设置」快捷入口：打开控制面板并切到「显示设置」页。
    /// <para>为什么是这一页：字号、颜色、悬浮窗、手写球、触摸键盘这些"看得见"的开关都在这，
    /// 老师从悬浮窗点进来通常就是奔着"字太小 / 颜色不好看 / 某个窗口不见了"。</para>
    /// </summary>
    private void OnQuickOpenSettings()
    {
        ShowMainWindow();
        if (MainTabs != null) MainTabs.SelectedIndex = 2;   // 0 周课程表 / 1 数据管理 / 2 显示设置
        TxtStatus.Text = "已打开「显示设置」：字号、颜色、悬浮窗、手写悬浮球都在这一页。";
    }

    /// <summary>悬浮课表「周课」快捷入口：打开控制面板并切到「周课程表」页。</summary>
    private void OnQuickOpenWeek()
    {
        ShowMainWindow();
        if (MainTabs != null) MainTabs.SelectedIndex = 0;   // 0 周课程表
        TxtStatus.Text = "已打开「周课程表」：拖动课程卡可交换两节课，双击卡片可编辑。";
    }

    /// <summary>
    /// 悬浮课表「信息」快捷入口：直接打开消息台账 / 回执窗口，不绕控制面板。
    /// <para>非模态（Show 而不是 ShowDialog）：它是常驻的查看窗，不该把其它窗口一起禁用。</para>
    /// </summary>
    private void OnQuickOpenInfoLedger()
    {
        try
        {
            new BoardSyncWindow().Show();
            TxtStatus.Text = UserSession.IsStudent
                ? "已打开消息台账：这里看「收件箱」，有教师机发来的变更单时逐条选「另加一条 / 替换原条 / 忽略」。"
                : "已打开消息台账：这里看「发送箱」，逐条核对教室机回执；改错了还能撤回还原。";
        }
        catch (Exception ex) { TxtStatus.Text = "打不开消息台账：" + ex.Message; }
    }

    /// <summary>
    /// 「需要你处理」卡 / 今日卡点进来：台账打开后直接筛到待办并选中第一条，
    /// 不用老师再在「待裁决 / 待核对 / 冲突」三个按钮里找一遍。
    /// </summary>
    private void OpenMyTodos()
    {
        try
        {
            var w = new BoardSyncWindow { Owner = this };
            w.Show();
            w.JumpToMyTodos();
            TxtStatus.Text = "已打开消息台账并跳到第一条待办：待裁决（教室机）/ 待核对（教师机）/ 冲突。";
        }
        catch (Exception ex) { TxtStatus.Text = "打不开待办：" + ex.Message; }
    }

    /// <summary>悬浮课表「通知」快捷入口：切换「通知公告便签」（复用显示设置里那套显隐逻辑）。</summary>
    private void OnQuickOpenNotice()
    {
        try
        {
            if (_noticeOn) HideNoticeWin();
            else ShowNoticeWin();
            TxtStatus.Text = _noticeOn
                ? "已显示通知公告便签（再点一次「通知」可收起）。"
                : "已收起通知公告便签（内容和事项都留着，下次点「通知」再显示）。";
        }
        catch (Exception ex) { TxtStatus.Text = "切换通知公告便签失败：" + ex.Message; }
    }

    /// <summary>黑板（涂鸦板）可选模块是否启用；关闭只隐藏入口 / 不启动恢复，绝不删除配置与笔迹。</summary>
    private static bool BoardModuleOn()
        => BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Board);

    /// <summary>
    /// v1.7：按内置可选模块开关显隐本窗口里的入口。
    /// <para>★ 只改 Visibility，不删任何数据；「设置 → 模块管理」保存后经 <see cref="OnQuickActionsChanged"/> 立即生效。</para>
    /// <para>★ r336：成绩中心不只是模块开关，还按身份收紧 —— 学生账号（含电教管理员）与游客一律不给入口，
    /// 与课堂浮层 / 悬浮课表胶囊共用 <see cref="QuickActionCatalog.IsAllowed"/> 这一处判定。</para>
    /// </summary>
    internal void ApplyModuleVisibility()
    {
        bool boardOn = BoardModuleOn();
        if (BoardCard != null) BoardCard.Visibility = boardOn ? Visibility.Visible : Visibility.Collapsed;
        var st = Store.LoadSettings();
        bool seatOn = BuiltInModules.IsEnabled(st, BuiltInModules.Seat);
        bool gradesOn = GradesAccessOn();
        if (NavBtnSeat != null) NavBtnSeat.Visibility = seatOn ? Visibility.Visible : Visibility.Collapsed;
        if (NavBtnGrades != null) NavBtnGrades.Visibility = gradesOn ? Visibility.Visible : Visibility.Collapsed;
        // 关闭模块 / 换到学生或游客账号后若正停在该页面，回工作台（只隐藏入口，绝不删数据）
        if (!seatOn && MainTabs != null && MainTabs.SelectedIndex == 15) ApplyNavGroup(0, true);
        if (!gradesOn && MainTabs != null && MainTabs.SelectedIndex == 16) ApplyNavGroup(0, true);
    }

    /// <summary>r336：本机当前身份能不能进成绩中心 = 非学生、非游客、且成绩模块启用（与胶囊 / 浮层同一口径）。</summary>
    private static bool GradesAccessOn()
        => QuickActionCatalog.IsAllowed(QuickActionCatalog.GradesPage);

    private static bool SeatModuleOn()
        => BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Seat);

    private static bool GradesModuleOn()
        => BuiltInModules.IsEnabled(Store.LoadSettings(), BuiltInModules.Grades);

    /// <summary>
    /// 模块开关 / 快捷入口显隐变更（模块管理保存、应用快捷方式保存）后同步主窗口：
    /// 模块被关闭时把开着的黑板收起（配置与笔迹留着），重建托盘菜单（去掉「涂鸦板」入口）。
    /// </summary>
    private void OnQuickActionsChanged()
    {
        try
        {
            if (!BoardModuleOn() && DoodleBoardService.AnyOpen)
            {
                DoodleBoardService.HideAllOpen();
                UpdateToggleLabels();
            }
            ApplyModuleVisibility();
            RebuildTrayMenu();
            PublishQuickToolsState();
        }
        catch { /* 界面刷新失败不影响已保存的开关 */ }
    }

    /// <summary>悬浮课表「黑板」快捷入口：切换全部涂鸦板（与显示设置里的黑板开关同一条逻辑）。</summary>
    private void OnQuickOpenBoard()
    {
        if (!BoardModuleOn())
        {
            TxtStatus.Text = "黑板模块未启用，可在「设置 → 模块管理」里打开。";
            PublishQuickToolsState();
            return;
        }
        try
        {
            if (DoodleBoardService.AnyOpen)
            {
                DoodleBoardService.HideAllOpen();
                TxtStatus.Text = "已收起黑板（内容与笔迹都留着，下次点「黑板」就回来）。";
            }
            else
            {
                DoodleBoardService.ShowAll();
                TxtStatus.Text = "已打开黑板，共 " + DoodleBoardService.Open.Count + " 块。";
            }
            UpdateToggleLabels();
            RefreshDoodleTrayMenu();
        }
        catch (Exception ex) { TxtStatus.Text = "切换黑板失败：" + ex.Message; }
    }

    // ---------- r335 课堂浮层：悬浮课表「座位 / 成绩」胶囊路由 ----------
    // 悬浮课表里的两个胶囊只发事件，存不存在、能不能开由这里兜底：
    // 权限 / 模块开关走 ClassroomOverlayService 的统一入口（与热键、右下把手同一套判断），
    // 失败只写状态栏，不抛、不弹窗。

    /// <summary>悬浮课表「座位」胶囊：呼出课堂浮层并停在座位表（上次的子模式优先，默认考勤）。</summary>
    private void OnQuickOpenSeatPage()
    {
        string why = ClassroomOverlayService.Show("seat");
        if (why.Length == 0) return;
        TxtStatus.Text = why;
    }

    /// <summary>悬浮课表「成绩」胶囊：呼出同一个课堂浮层并切到成绩中心。</summary>
    private void OnQuickOpenGradesPage()
    {
        string why = ClassroomOverlayService.Show("grades");
        if (why.Length == 0) return;
        TxtStatus.Text = why;
    }

    /// <summary>课堂浮层收起后：主窗里若已建好的座位 / 成绩页面重载一次，免得显示浮层改动前的旧数据。</summary>
    private void OnClassroomOverlayHidden()
    {
        try { if (SeatPageHost?.Content is SeatPage sp) sp.ReloadFromDisk(); } catch { }
        try { if (GradesPageHost?.Content is GradesPage gp) gp.OnEntered(); } catch { }
    }

    private void OnClassroomOverlaySettingsChanged()
    {
        try { SyncOverlaySettingsUi(); } catch { }
    }

    /// <summary>悬浮课表请求「通知 / 黑板」当前状态：回执一次，让底部胶囊点亮正确的高亮。</summary>
    private void OnQuickToolsStateQuery() => PublishQuickToolsState();

    /// <summary>把通知便签 / 黑板的当前开关状态广播给悬浮课表（板书由它自己读）。</summary>
    private void PublishQuickToolsState()
        => AppEvents.RaiseQuickToolsStateChanged(_noticeOn, DoodleBoardService.AnyOpen);

    /// <summary>
    /// 悬浮课表「发布」快捷入口：直接弹「新建班级内容变更单」。
    /// <para>目标班级仍以「信息管理」页勾选的为准；一个都没勾过时退到当前显示班级 /
    /// 唯一的任教班级 —— 绝不擅自把信息发到名单外的班级。</para>
    /// </summary>
    private void OnQuickOpenPublish()
    {
        if (!UserSession.CanPublishInfo) { TxtStatus.Text = UserSession.DenyPublishInfo; return; }

        var s = Store.LoadSettings();
        if (!s.BoardSyncEnabled)
        {
            TxtStatus.Text = "同步还没启用：请到「信息管理 → ③ 同步设置」勾选「启用同步」并保存后再发布。";
            return;
        }

        var mine = TeachingClasses();
        var picked = mine.Where(c => _pickedInfoClasses.Contains(c)).ToList();
        if (picked.Count == 0)
        {
            string own = (s.SelectedClass ?? "").Trim();
            if (own.Length > 0 && mine.Contains(own, StringComparer.Ordinal)) picked.Add(own);
            else if (mine.Count == 1) picked.Add(mine[0]);
        }
        if (picked.Count == 0)
        {
            TxtStatus.Text = "还没有任教班级：请到「信息管理」页从下拉里增加班级并勾选后再发布。";
            return;
        }
        PublishFor(picked, null);
    }

    private async void OnQuickCheckUpdate()
    {
        if (!UserSession.CanManageUpdate)
        {
            AppEvents.RaiseQuickCheckUpdateDone(false, "当前账号没有「自动更新」权限。");
            return;
        }

        // 后台检查正在进行时立刻回话，别让悬浮窗的按钮空转到 8 秒兜底才恢复
        if (_updBusy)
        {
            AppEvents.RaiseQuickCheckUpdateDone(false, "上一次检查还没结束，请稍等几秒再点。");
            return;
        }

        try
        {
            await ManualCheckUpdateAsync();
        }
        catch (Exception ex)
        {
            AppEvents.RaiseQuickCheckUpdateDone(false, "更新失败：" + ex.Message);
        }
    }

    // ══════════════════ r229：自绘标题栏（玻璃顶栏）══════════════════
    // 系统标题栏让给顶栏：最小化 / 最大化 / 关闭搬进顶栏右端，拖窗由 TitleBar 自己接鼠标。

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 双击顶栏空白处 = 最大化 / 还原（Windows 惯例）。
        // ★ 只接自己身上：按钮、下拉框、日期框会先吃掉 MouseLeftButtonDown，不会冒泡到这里，
        //   所以「在教师下拉上按下鼠标」不会变成拖窗。
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        try { DragMove(); } catch { /* 快速连点 / 已经松开时 DragMove 会抛，忽略 */ }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMaximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object sender, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        if (IcoMaximize != null) IcoMaximize.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
        if (IcoRestore != null) IcoRestore.Visibility = max ? Visibility.Visible : Visibility.Collapsed;
        if (BtnMaximize != null) BtnMaximize.ToolTip = max ? "向下还原" : "最大化";
        // r231：先夹一次边界，再换皮 —— ApplyShellStyle 要读 WindowState 决定直角还是圆角
        ApplyMaximizedWorkAreaClamp();
        // r231：最大化时四角切平、投影收起（系统规矩：贴边贴屏的窗口不该有圆角和外阴影）
        ApplyShellStyle();
    }

    /// <summary>
    /// r231：开了 AllowsTransparency 之后，窗口是 WS_POPUP 的 layered window，系统给它的
    /// 「最大化」是整块显示器而不是工作区 —— 底部那 48px 会把任务栏盖掉。
    /// WM_GETMINMAXINFO 那条路在「自绘边框 + 分层窗口」下不保证轮得到我们，所以这里自己补：
    /// 最大化后等系统摆完，再用 SetWindowPos 把窗口钉到当前显示器的工作区。
    /// ★ MaxWidth/MaxHeight 只是顺手设一下（它们在 Normal 状态才起作用），
    ///   最大化状态下 WPF 不认，真正生效的是下面那次 SetWindowPos。
    /// ★ 全屏展示（_isFull）不夹 —— 那时就是要盖住任务栏。
    /// </summary>
    private void ApplyMaximizedWorkAreaClamp()
    {
        if (WindowState != WindowState.Maximized || _isFull)
        {
            MaxWidth = double.PositiveInfinity;
            MaxHeight = double.PositiveInfinity;
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return;

            // GetMonitorInfo 给的是物理像素，MaxWidth/MaxHeight 吃 DIP
            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
            double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
            MaxWidth = Math.Max(320, (mi.rcWork.Right - mi.rcWork.Left) / sx);
            MaxHeight = Math.Max(240, (mi.rcWork.Bottom - mi.rcWork.Top) / sy);
        }
        catch { /* 拿不到工作区就退回系统默认（最多盖住任务栏，不影响功能） */ }
    }

    // ---------- r231 窗口外壳：圆角玻璃 / 标准 ----------
    /// <summary>
    /// 是否走分层窗口（<c>AllowsTransparency=true</c>）。只有它为 true，圆角 / 自绘投影 / 顶栏光效
    /// 这一整套才成立；false 就是 r230 那套直角窗（顶栏与侧栏同色，一整块「桌面」压一张白纸）。
    /// ★ 构造期定死，运行中不再变 —— <c>AllowsTransparency</c> 过了 Show 就改不动了。
    /// </summary>
    private bool _layeredShell;

    /// <summary>把「窗口是不是分层的」落实到窗口本体：透明与否 + 窗体底层色。只在构造期调一次。</summary>
    private void ApplyShellChromeMode()
    {
        try
        {
            AllowsTransparency = _layeredShell;
        }
        catch (InvalidOperationException)
        {
            // 极少数情况（句柄已经建好）不让改 —— 那就退回不透明，至少窗口能正常显示
            _layeredShell = false;
        }
        // 分层窗口底下必须是透明（露出桌面 + 自绘投影）；不透明窗口则自己铺「桌面」色，
        // 否则 Window.Background=Transparent 会让整窗变黑。
        Background = _layeredShell
            ? Brushes.Transparent
            : (TryFindResource("DeskBrush") as Brush ?? Brushes.White);
    }

    // 投影只做一个实例，反复挂到 ShellShadow 上。★ 绝不能用「每次都 new 一个 Effect」——
    // 每换一次窗口风格就多一个 Effect 对象，切几次就明显发钝。
    private readonly System.Windows.Media.Effects.DropShadowEffect _shellShadow = new()
    {
        Color = System.Windows.Media.Color.FromRgb(0x0F, 0x1A, 0x2B),
        BlurRadius = 26,
        ShadowDepth = 0,
        Direction = 270,
        Opacity = 0.30
    };

    /// <summary>按「界面主题 → 窗口风格」给外壳换皮。最大化 / 全屏时自动切直角、收投影。</summary>
    private void ApplyShellStyle()
    {
        if (ShellFrame == null || ShellShadow == null) return;

        var st = Store.LoadSettings();

        // 非分层窗口（默认）：没有自绘投影，三档「窗口风格」全部失效。
        // ★ r232（第 3 项）：关掉外壳时不再拿一块灰色（DeskBrush #E4E9EE）铺满顶栏 + 侧栏 ——
        //   那样看着像没上完色。改成「和 Windows 资源管理器窗口同一套配置」：
        //   顶栏近白（#F6F7F9）、侧栏同族再深半档（#F0F2F5）、两者之间一条 1px 细线，
        //   靠中间那张白纸分层。这也是资源管理器自己的分层办法。
        // ★ r233（方案 A）：自定义了桌面配色就整窗只画一次渐变 —— 窗体层铺 DeskBrush，
        //   顶栏透明透上来。原来顶栏自己也铺一份 DeskBrush，而 LinearGradientBrush 默认
        //   RelativeToBoundingBox 会在 52px 高的顶栏里把渐变重新走一遍，和窗体上那一整块
        //   对不上（像素量测：顶栏 #E4ECF5 vs 同高度侧栏 #E8EFF7），交界处一条明显的色阶缝，
        //   这就是「设了桌面底色、顶栏却不跟随」的根因。
        // ★ 圆角还在：走 SetWindowRgn 裁窗口区域，硬件渲染不受影响（代价是边缘没抗锯齿）。
        if (!_layeredShell)
        {
            ShellShadow.Visibility = Visibility.Collapsed;
            ShellShadow.Effect = null;
            // ★ r267：外边距改由 ApplyShellGeometry() 统一写（基础边距 + 贴桌面让位）
            _shellBaseMarginDip = 0;
            ShellFrame.CornerRadius = new CornerRadius(0);
            ShellFrame.BorderThickness = new Thickness(0);
            ShellFrame.BorderBrush = null;
            ShellFrame.Clip = null;

            bool customDesk = PaletteOverrides.HasDeskColor(st);
            Brush desk, topBar;
            if (customDesk)
            {
                desk = TryFindResource("DeskBrush") as Brush ?? System.Windows.Media.Brushes.White;
                topBar = System.Windows.Media.Brushes.Transparent;   // 透出窗体那一整块，渐变连续
            }
            else
            {
                desk = TryFindResource("ExplorerRailBrush") as Brush ?? System.Windows.Media.Brushes.White;
                topBar = TryFindResource("ExplorerTopBarBrush") as Brush ?? System.Windows.Media.Brushes.White;
            }

            // 窗体底层 = 桌面色（顶栏 / 侧栏透的就是它这一块）
            ShellFrame.Background = desk;
            ShellShadow.Background = desk;
            // Window.Background 也得跟着换：非分层时窗口自己铺底色，
            // 否则 Window.Background=Transparent 会把整窗渲染成黑的。
            Background = desk;
            if (TitleBar != null)
            {
                TitleBar.Background = topBar;
                // 资源管理器口径必须有那条 1px 细线（顶栏 #F6F7F9 和侧栏 #F0F2F5 只差半档，
                // 没线看不出两层）；自定义配色时顶栏和桌面连成一体，线反而碍事。
                TitleBar.BorderThickness = customDesk ? new Thickness(0) : new Thickness(0, 0, 0, 1);
                TitleBar.BorderBrush = customDesk
                    ? null
                    : TryFindResource("ExplorerLineBrush") as Brush;
            }
            if (NavRail != null) NavRail.Background = System.Windows.Media.Brushes.Transparent;
            ApplyGlowSweep(0);
            RefreshNavForeground();

            _shellRadiusDip = (int)Math.Round(Math.Clamp(st.ShellCornerRadius, 0, 18));
            ApplyShellGeometry();
            return;
        }

        string style = WindowShellStyles.Normalize(st.WindowShellStyle);
        bool glass = style != WindowShellStyles.Standard;
        bool edge = _isFull || WindowState == WindowState.Maximized;

        double radius = 0;
        if (glass && !edge)
            // 0 就是直角（圆角滑杆最小 0）。★ 以前这里把 <=0 兜成 14，
            // 现在圆角滑杆能拉到 0，再兜就变成「拉了没反应」。
            radius = Math.Clamp(st.ShellCornerRadius, 0, 18);
        // 留白 = 投影要落的地方；直角档不留，否则窗口边上会多一圈透明缝
        double gutter = radius > 0 ? 18 : 0;

        // ★ r267：外边距改由 ApplyShellGeometry() 统一写（基础边距 + 贴桌面让位）
        _shellBaseMarginDip = gutter;
        ShellShadow.CornerRadius = new CornerRadius(radius);
        ShellFrame.CornerRadius = new CornerRadius(radius);

        ShellShadow.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        ShellShadow.Effect = glass && !edge ? _shellShadow : null;

        // 标准档没有投影（也没了 r230 那圈系统窗影），补一条 1px 边线当边界，
        // 否则窗口会「糊」在桌面上，拖到哪儿都看不出边。
        ShellFrame.BorderThickness = glass ? new Thickness(0) : new Thickness(1);
        ShellFrame.BorderBrush = glass ? null : TryFindResource("LineBrush") as Brush;

        // r232：自定义桌面配色在玻璃档也要看得见 —— 外壳底色换成「同一套色相 + 0xE8 半透」，
        // 底下透出来的才是桌面，顶栏那条半透明玻璃带也不会糊在一块实色上。
        var customShell = glass
            ? PaletteOverrides.Make(st.DeskColor, st.DeskColor2, st.DeskGradientAngle, 0xE8)
            : null;
        var shellBrush = customShell ?? (glass
            ? TryFindResource("GlassShellBrush") as Brush
            : TryFindResource("DeskBrush") as Brush);
        ShellFrame.Background = shellBrush ?? Brushes.White;
        ShellShadow.Background = ShellFrame.Background;

        if (TitleBar != null)
        {
            // ★ r233（方案 A）：顶栏不再自己铺桌面渐变 —— 同一支渐变画刷赋给 52px 的顶栏和
            //   900px 的窗体，会各按自己的 bounding box 映射一次，交界处颜色对不上。
            //   自定义桌面色 / 标准档：顶栏透明，透出窗体上那一整块连续渐变；
            //   玻璃档未自定义：保留那条白蓝玻璃带（r231 的原设计，光效也有地方落）。
            TitleBar.Background = (!glass || customShell != null)
                ? Brushes.Transparent
                : (TryFindResource("GlassTopBarBrush") as Brush ?? Brushes.White);
            // 玻璃档要那条 1px 底线，不然玻璃带和白纸糊在一起；标准档顶栏与桌面连成一体，不要线。
            TitleBar.BorderThickness = glass ? new Thickness(0, 0, 0, 1) : new Thickness(0);
        }
        if (NavRail != null)
        {
            // ★ r233：侧栏永远透明透出窗体那一块 —— 原来标准档给侧栏也铺 DeskBrush，
            //   又是一处双重映射，顶栏 / 侧栏 / 窗体三块渐变各画各的。
            NavRail.Background = Brushes.Transparent;
        }

        UpdateShellClip();
        ApplyShellGeometry();
        ApplyGlowSweep(glass && style == WindowShellStyles.Glow && !edge
            ? Math.Clamp(st.ShellGlowStrength, 0, 100) : 0);
        RefreshNavForeground();
    }

    /// <summary>
    /// r233：侧栏导航的「未选中」文字色跟着桌面配色深浅翻（选中项是白底深字，不动）。
    /// <para>配色变化会先跑 PaletteOverrides.Apply（改 TitleBarInkBrush 覆盖）再进来，
    /// 这里只负责把还没被下次导航刷新的按钮补上。</para>
    /// </summary>
    private void RefreshNavForeground()
    {
        var fg = TryFindResource("TitleBarInkBrush") as Brush;
        if (fg == null) return;
        var buttons = new[] { NavBtnToday, NavBtnWeek, NavBtnContent, NavBtnMessage, NavBtnSetting };
        foreach (var b in buttons)
            // 选中项 Background 是共享的白画刷（ApplyNavGroup），未选中是共享的透明画刷
            if (b != null && ReferenceEquals(b.Background, Brushes.Transparent))
                b.Foreground = fg;
    }

    /// <summary>Border 的 CornerRadius 不会裁子元素，圆角得自己上 Clip，否则白纸的直角会顶出圆角外面。</summary>
    private void UpdateShellClip()
    {
        if (ShellFrame == null) return;
        // ★ r267：贴桌面让位时四角会被改成 (0,r,r,0)，只看 TopLeft 会误判成「直角→不裁」，
        //   右侧圆角里就会顶出白纸的直角。取四角最大值。
        var c = ShellFrame.CornerRadius;
        double r = Math.Max(Math.Max(c.TopLeft, c.TopRight), Math.Max(c.BottomLeft, c.BottomRight));
        if (r <= 0.1)
        {
            ShellFrame.Clip = null;
            return;
        }
        ShellFrame.Clip = new RectangleGeometry(
            new Rect(0, 0, Math.Max(0, ShellFrame.ActualWidth), Math.Max(0, ShellFrame.ActualHeight)), r, r);
    }

    // ---------- r231 不开分层窗口也要圆角：窗口区域裁切 ----------
    private int _shellRadiusDip;

    /// <summary>r267：外壳自己算出来的基础外边距（分层=投影留白 18 / 非分层=0）。</summary>
    private double _shellBaseMarginDip;

    /// <summary>
    /// r267：贴桌面时让给左侧桌面图标的宽度（DIP）。0 = 整屏铺满。
    /// <para>★ 窗口矩形恒等于工作区，这一条只决定「窗口区域从哪儿开始」和「卡片右移多少」，
    /// 所以再大的预留都不会把窗口顶出屏幕。</para>
    /// </summary>
    private double _deskPinInsetDip;

    /// <summary>r268：进贴桌面时量到的「图标真实需要多少」（DIP）。面板用它告出「需 237」。</summary>
    private double _deskPinNeedDip;

    /// <summary>供诊断读：当前让位宽度（DIP）与外壳基础边距。</summary>
    internal double DiagDeskPinInset => _deskPinInsetDip;
    internal double DiagShellBaseMargin => _shellBaseMarginDip;

    /// <summary>诊断用：读回窗口区域的外接矩形（物理像素）。全 0 = 当前没设区域。</summary>
    internal (int L, int T, int R, int B) DiagRegionBox()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return (0, 0, 0, 0);
        try
        {
            if (GetWindowRgnBox(hwnd, out RECT r) == 0) return (0, 0, 0, 0);
            return (r.Left, r.Top, r.Right, r.Bottom);
        }
        catch { return (0, 0, 0, 0); }
    }

    /// <summary>诊断用：走一次真实的钳制链路，返回落定的让位宽度（不落盘）。</summary>
    internal double DiagClampInset(double dip)
    {
        PreviewDeskPinInset(dip);
        return _deskPinInsetDip;
    }

    /// <summary>
    /// r267：外壳几何的唯一出口 —— 基础外边距 + 贴桌面让位 + 窗口区域，一次算完。
    /// <para>★ 为什么必须收敛到一个方法：<see cref="ApplyShellStyle"/> 自己会写
    /// <c>ShellFrame.Margin</c>（分层 18、非分层 0），贴桌面又要把卡片整体右移。
    /// 两处各写一次必然互相覆盖 —— 表现就是「换一次窗口风格，图标区又盖回去了」。</para>
    /// </summary>
    private void ApplyShellGeometry()
    {
        if (ShellFrame == null) return;

        double margin = _shellBaseMarginDip;
        double inset = double.IsFinite(_deskPinInsetDip) ? Math.Max(0, _deskPinInsetDip) : 0;
        var box = new Thickness(margin + inset, margin, margin, margin);
        ShellFrame.Margin = box;
        if (ShellShadow != null) ShellShadow.Margin = box;

        // 贴桌面时一律直角（别看成一张浮窗，r231 的口径）；让位后左边是窗口裁出来的直边，
        // 圆角只留给右侧，否则左上角的圆弧会和那条直边错开几个像素。
        double r = _deskPin?.IsActive == true ? 0 : ShellRadiusOnFrame();
        ShellFrame.CornerRadius = inset > 0 ? new CornerRadius(0, r, r, 0) : new CornerRadius(r);
        if (ShellShadow != null) ShellShadow.CornerRadius = new CornerRadius(r);

        UpdateShellClip();
        ApplyWindowRegion(_deskPin?.IsActive == true ? 0 : _shellRadiusDip);
    }

    /// <summary>从当前 CornerRadius 反推外壳圆角（四角可能被让位改成不对称，取最大值）。</summary>
    private double ShellRadiusOnFrame()
    {
        if (ShellFrame == null) return 0;
        var c = ShellFrame.CornerRadius;
        return Math.Max(Math.Max(c.TopLeft, c.TopRight), Math.Max(c.BottomLeft, c.BottomRight));
    }

    /// <summary>
    /// 用 <c>SetWindowRgn</c> 把窗口裁成圆角。这是「关掉软件渲染还想要圆角」的唯一办法 ——
    /// 区域由合成器裁，窗口本身的硬件渲染不受影响。
    /// <para>★ 代价一：区域裁切没有抗锯齿，圆角边缘是 1px 台阶。小圆角（4~8）反而比大圆角更明显。</para>
    /// <para>★ 代价二：没法在窗口外面画投影（外面已经被裁掉了），只能靠系统给的那层窗口阴影。</para>
    /// <para>★ 圆角值 0 / 最大化 / 全屏 → 传 IntPtr.Zero 取消区域，窗口回到普通矩形。</para>
    /// <para>★ r267：左边界再按 <see cref="_deskPinInsetDip"/> 往里切一刀。切掉的那一条
    /// <b>既看不见也点不到</b>（鼠标消息根本不进窗口），桌面图标照常显示、照常双击 ——
    /// 这就是「窗口铺满工作区也不盖图标」的全部机密。贴桌面让位时即使该直角也不能取消区域，
    /// 否则那条图标带又归窗口所有，立刻被盖住。</para>
    /// </summary>
    private void ApplyWindowRegion(int radiusDip)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
        double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
        int inset = (int)Math.Round(Math.Max(0, double.IsFinite(_deskPinInsetDip) ? _deskPinInsetDip : 0) * sx);

        bool square = radiusDip <= 0 || _isFull || WindowState == WindowState.Maximized;
        if (square && inset <= 0)
        {
            SetWindowRgn(hwnd, IntPtr.Zero, true);   // 取消区域 = 恢复矩形
            return;
        }

        // ★ 优先用显式 Width/Height：诊断 / 截图辅助的窗口没 Show 过，ActualWidth 还是 0，
        //   拿 0 算区域会直接返回（区域没设，贴桌面那条图标带又被盖回去）。
        double wd = double.IsFinite(Width) && Width > 0 ? Width : ActualWidth;
        double hd = double.IsFinite(Height) && Height > 0 ? Height : ActualHeight;
        int w = (int)Math.Round(wd * sx);
        int h = (int)Math.Round(hd * sy);
        if (w <= 0 || h <= 0) return;
        int r = square ? 0 : Math.Max(1, (int)Math.Round(radiusDip * sx));

        // CreateRoundRectRgn 的 w/h 是「椭圆」的宽高，所以要 2r；
        // 右下角 +1 是把最后一行 / 一列包进去（区域矩形是左闭右开）。
        // ★ inset > 0 只出现在贴桌面（那里 radius 恒为 0），所以直接给矩形区域；
        //   将来若允许「贴桌面 + 圆角」同时成立，这里要改成 CombineRgn(RGN_AND) 求交。
        IntPtr rgn = r > 0
            ? CreateRoundRectRgn(inset, 0, w + 1, h + 1, r * 2, r * 2)
            : CreateRectRgn(inset, 0, w + 1, h + 1);
        if (rgn == IntPtr.Zero) return;
        // ★ SetWindowRgn 成功之后区域归系统所有，绝不能再 DeleteObject；只有失败时才自己删，否则泄漏 GDI 句柄。
        if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn);
    }

    private void ShellFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateShellClip();
        // 非分层时窗口区域要跟着尺寸重算，否则拉伸完圆角还留在原来的位置。
        // ★ r267：改走 ApplyShellGeometry()，否则这里会把贴桌面的让位宽度冲掉（只按圆角重裁）。
        if (!_layeredShell) ApplyShellGeometry();
    }

    // ---------- r231 外壳诊断接口（--ui-check 用，不参与运行时逻辑） ----------
    internal bool DiagAllowsTransparency => AllowsTransparency;
    internal bool DiagShellLayered => _layeredShell;

    // r249 贴桌面诊断钩子（同程序集可见，不进正式界面）
    internal DeskPinService? DiagDeskPin => _deskPin;

    // r250 折叠外壳诊断钩子
    internal bool DiagChromeCollapsed => _chromeCollapsed;
    internal bool DiagLocked => _locked;

    // r269 贴桌面「只留卡片」与顶栏身份名诊断钩子
    /// <summary>顶栏左侧那一段此刻写的是什么（普通态 = 班级公布栏，贴桌面 = 身份名）。</summary>
    internal string DiagHeaderName => TxtAppName?.Text ?? "";
    /// <summary>
    /// 贴桌面展示态是否已经切到「顶栏做公告 + 页头一行」：快捷动作行收起、
    /// 页标题与副标题在同一行、顶栏公告区可见。
    /// <para>★ r270 改口径：r269 在这里判的是「页标题 / 副标题都 Collapsed」，
    /// 用户把页头要回来后这条判据就反了 —— 判据必须跟着形态走，否则诊断会一直红。</para>
    /// </summary>
    internal bool DiagLeanActive
        => TxtTodayPageTitle != null && TxtTodayPageTitle.Visibility == Visibility.Visible
           && TxtTodaySubtitle != null && Grid.GetRow(TxtTodaySubtitle) == 0
           && WorkbenchRoot?.DiagQuickActionsVisible != true;
    /// <summary>r270：顶栏公告区此刻是否真的在显示（开关关掉时为 false）。</summary>
    internal bool DiagAnnounceOn => TitleBarAnnounce != null && TitleBarAnnounce.Visibility == Visibility.Visible;
    /// <summary>r270：页头是否处于「一行」形态（诊断用，不依赖上面那串组合）。</summary>
    internal bool DiagHeaderInline
        => TxtTodaySubtitle != null && Grid.GetRow(TxtTodaySubtitle) == 0 && Grid.GetColumn(TxtTodaySubtitle) == 1;
    /// <summary>r270：顶栏公告此刻显示的正文（空 = 没在展示态）。</summary>
    /// <summary>
    /// 诊断：顶栏公告真实显示的字。r273 起文字写在 Inlines 里（标题加粗 + 正文），
    /// <c>TextBlock.Text</c> 读不回来，必须按 Run 拼，否则 r270 会假红。
    /// </summary>
    internal string DiagAnnounceText
    {
        get
        {
            if (TxtAnnounce == null) return "";
            if (TxtAnnounce.Inlines.Count == 0) return TxtAnnounce.Text ?? "";
            var sb = new System.Text.StringBuilder();
            foreach (var inline in TxtAnnounce.Inlines)
            {
                if (inline is Run r) sb.Append(r.Text);
                else if (inline is LineBreak) sb.Append('\n');
            }
            return sb.ToString();
        }
    }
    /// <summary>r270：顶栏公告区的实际字号（按顶栏高度封顶后）。</summary>
    internal double DiagAnnounceFontSize => TxtAnnounce?.FontSize ?? 0;
    /// <summary>r270：诊断直接跑一次「今日页刷新」——它就是每分钟把页头改回去的那个入口。</summary>
    internal void DiagRefreshToday() { try { RefreshTodayPage(); } catch { } }
    /// <summary>身份名的原始结果（诊断拿来对照顶栏，避免依赖本机有没有老师名）。</summary>
    internal string DiagDeskPinIdentity() => DeskPinIdentity();
    /// <summary>r251：诊断覆盖「沉回补锁」开关，避免依赖诊断数据是不是教室机。</summary>
    private bool? _diagRelockOnIdle;
    internal void DiagSetRelockOnIdle(bool? v) => _diagRelockOnIdle = v;
    internal bool DiagRelockSuppressed => _relockSuppressedForThisEdit;
    /// <summary>截图用：不进贴桌面，直接摆出编辑态（状态栏提示 + 右下角「锁定并沉回」）。</summary>
    internal void DiagShowEditBadge()
    {
        SetEditHint(EditHintDefault);
        ShowEditLockButton(show: true);
    }
    /// <summary>r256：编辑态提示（状态栏那行）或右下角「锁定并沉回」是否还露在屏幕上。</summary>
    internal bool DiagEditBadgeVisible
        => TxtEditHint?.Visibility == Visibility.Visible || BtnEditLock?.Visibility == Visibility.Visible;
    /// <summary>r259：右上角那块会挡内容/挡按钮的角标必须已经不存在。</summary>
    internal bool DiagEditBadgeRemoved => FindName("EditBadge") == null;
    /// <summary>r259：编辑态提示是否落在状态栏里（而不是浮在内容上的角标）。</summary>
    internal bool DiagEditHintInStatusBar
        => TxtEditHint != null && StatusBarHost != null && StatusBarHost.IsAncestorOf(TxtEditHint);
    /// <summary>r258：「锁定并沉回」按钮是否在右下角（浮起编辑时它才是那枚动作按钮）。</summary>
    internal bool DiagEditLockInBottomRight
        => BtnEditLock != null
           && BtnEditLock.HorizontalAlignment == System.Windows.HorizontalAlignment.Right
           && BtnEditLock.VerticalAlignment == System.Windows.VerticalAlignment.Bottom;
    /// <summary>r259：点在胶囊上时，命中链上第一个是不是它（验证「看得见但点不到」）。</summary>
    internal string DiagHitTestEditLock()
    {
        if (BtnEditLock == null || BtnEditLock.Visibility != Visibility.Visible) return "not-visible";
        if (BtnEditLock.ActualWidth <= 0 || BtnEditLock.ActualHeight <= 0) return "zero-size";
        var p = BtnEditLock.TransformToVisual(this)
                            .Transform(new System.Windows.Point(BtnEditLock.ActualWidth / 2, BtnEditLock.ActualHeight / 2));
        var hit = InputHitTest(p) as System.Windows.DependencyObject;
        if (hit == null) return "null";
        if (ReferenceEquals(hit, BtnEditLock) || BtnEditLock.IsAncestorOf(hit)) return "ok";
        return hit.GetType().Name;
    }
    internal void DiagToggleLock() => ToggleLock();
    internal void DiagRefreshChrome() => RefreshDeskPinChrome();

    /// <summary>r256：收窄态顶栏是不是只剩标题（窗控组 / 上下文组都收起、页标题还在）。</summary>
    internal bool DiagTitleBarCaptionHidden
        => TitleBarCaptionButtons?.Visibility == Visibility.Collapsed;
    internal bool DiagTitleBarContextHidden
        => TitleBarContextPanel?.Visibility == Visibility.Collapsed;
    internal bool DiagTitleBarTitleKept
        => TxtPageTitle != null && TxtPageTitle.Visibility == Visibility.Visible;

    /// <summary>r256：外观 › 通知悬浮窗页的「编辑通知公告」是否显示。</summary>
    internal bool DiagFloatNoticeEditShown
        => BtnEditNoticeInFloat != null && BtnEditNoticeInFloat.Visibility == Visibility.Visible;

    /// <summary>r256：编辑按钮和通知悬浮开关是否真在同一行（同一个父容器）。</summary>
    internal bool DiagFloatNoticeEditOnSwitchRow
        => BtnEditNoticeInFloat?.Parent != null && ReferenceEquals(BtnEditNoticeInFloat.Parent, BtnToggleNot?.Parent);

    /// <summary>r256：真的点一次那个按钮（走 Button.ClickEvent，不直接调方法）。</summary>
    internal void DiagClickFloatNoticeEdit()
    {
        BtnEditNoticeInFloat?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /// <summary>r250：截图用 —— 不进贴桌面，直接按收窄口径摆一次（见 App.DiagDeskPinCompactShot）。</summary>
    internal void DiagForceCompact()
    {
        ApplyCompactChrome(true);
        _chromeCollapsed = true;
        UpdateDeskPinActionButton();
        WorkbenchRoot?.SetRelaxBases(true);
    }
    /// <summary>班级锁定改造后，强制按当前设置刷新顶栏 / 权限口径（诊断用，不写盘）。</summary>
    internal void DiagRefreshClassLock()
    {
        UpdateModeIndicator();
        ApplyBoardPermissions();
    }

    /// <summary>
    /// 验教室机「顶栏干净 + 状态栏可见 + 订阅 / 显示 / 数据归属都认锁定班级」。
    /// </summary>
    internal string DiagClassLockProbe()
    {
        var s = Store.LoadSettings();
        string locked = BoardSyncService.LockedClassKey(s);
        string other = "__诊断别班__";
        var subs = BoardSyncService.SubscribedClasses();

        bool topClean = LblClass?.Visibility == Visibility.Collapsed
                        && CbClass?.Visibility == Visibility.Collapsed
                        && TxtCurrentMode?.Visibility == Visibility.Collapsed
                        // r258：教师下拉也收起了 —— 查老师课表走周课表页的「临时看」
                        && LblTeacher?.Visibility == Visibility.Collapsed
                        && CbTeacher?.Visibility == Visibility.Collapsed;
        bool statusOk = TxtClassBinding?.Visibility == Visibility.Visible
                        && (TxtClassBinding.Text ?? "").Contains(locked)
                        && (TxtClassBinding.Text ?? "").Contains("本机锁定");
        bool displayOk = string.Equals(CurrentDisplayClass(), locked, StringComparison.Ordinal);
        bool subscribeOk = subs.Length == 1 && string.Equals(subs[0], locked, StringComparison.Ordinal);
        bool orderOk = BoardSyncService.OrderMatchesThisMachine(locked)
                       && !BoardSyncService.OrderMatchesThisMachine(other);
        // r280：本机白名单必须过「改课表 / 作业/缺交」能力闸 —— 管理员关掉某项能力后，
        // 白名单不能再放行；因此期望值按当前角色策略动态算，两种能力状态都必须正确。
        bool capSchedule = UserSession.HasEditScheduleCapability;
        bool capBoard = UserSession.HasEditBoardCapability;
        bool localOp = UserSession.Current != null
                       && (UserSession.IsAdmin || UserSession.IsStudent
                           || string.Equals(UserSession.Current.Username, Store.LocalUserName, StringComparison.OrdinalIgnoreCase));
        bool ownMachineBoard = BoardSyncService.IsClassroomMachine && localOp && capBoard && BoardSyncService.OrderMatchesThisMachine(locked);
        bool ownMachineClass = BoardSyncService.IsClassroomMachine && localOp && capSchedule && BoardSyncService.OrderMatchesThisMachine(locked);
        bool boardOk = BoardSyncService.CanEditLocalBoard(locked) == ownMachineBoard
                       && !BoardSyncService.CanEditLocalBoard(other);
        bool classOk = BoardSyncService.CanEditLocalClass(locked) == ownMachineClass
                       && !BoardSyncService.CanEditLocalClass(other);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"locked={locked} selected={s.SelectedClass} topClean={topClean} status={TxtClassBinding?.Text}");
        sb.AppendLine($"display={CurrentDisplayClass()} subs=[{string.Join(",", subs)}] orderGate={orderOk}");
        sb.AppendLine($"capSchedule={capSchedule} capBoard={capBoard} localBoardGate={boardOk} localClassGate={classOk}");
        sb.AppendLine("RESULT=" + (topClean && statusOk && displayOk && subscribeOk && orderOk && boardOk && classOk
            ? "OK" : "FAIL"));
        return sb.ToString();
    }

    /// <summary>r255：一级导航的分组号（0 工作台 / 1 课程表 / 2 内容 / 3 消息 / 4 外观 / 5 设置）。</summary>
    internal static int DiagNavGroupOf(int tabIndex) => GroupOfTab(tabIndex);

    /// <summary>r255：当前页标题（验「设置在最下、外观在它上面」两组的标题有没有跟错）。</summary>
    internal string DiagPageTitle => TxtPageTitle.Text;

    /// <summary>r255：某个一级导航按钮里的文字标签是否可见（收窄成图标时必须是 false）。</summary>
    internal bool DiagNavLabelVisible(string name)
    {
        if (FindName(name) is not System.Windows.Controls.Button b
            || b.Content is not System.Windows.Controls.Panel p) return false;
        foreach (var child in p.Children)
            if (child is System.Windows.Controls.TextBlock tb)
                return tb.Visibility == Visibility.Visible;
        return false;
    }

    /// <summary>r255：悬浮开关当前外观 —— "primary"（开着，实心主色）/ "soft"（关着，浅底描边）。</summary>
    internal string DiagSwitchLook(string name)
    {
        if (FindName(name) is not System.Windows.Controls.Button b) return "missing";
        return ReferenceEquals(b.Style, TryFindResource("AppPrimaryButton")) ? "primary" : "soft";
    }

    /// <summary>r255：临时按收窄口径摆一次，看某个导航按钮的文字还在不在，然后还原（诊断用）。</summary>
    internal static bool DiagNavLabelVisibleAfterCompact(MainWindow w, string name)
    {
        w.SetNavLabels(false);
        bool visible = w.DiagNavLabelVisible(name);
        w.SetNavLabels(true);
        return visible;
    }

    /// <summary>
    /// r256：<b>真的点一下侧栏按钮</b>（走 Button.Click 路由），返回点完之后的页标题与选中页索引。
    /// <para>★ 这条钩子是补上来的：之前只按「页索引 → 组号」验，从没点过侧栏，
    /// 所以 `NavGroup_Click` 里那份 Tag→组号 映射漏改（外观/设置对调后没跟着换）一直没被发现。</para>
    /// </summary>
    internal (string Title, int Tab) DiagClickNav(string name)
    {
        if (FindName(name) is System.Windows.Controls.Button b)
        {
            b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            return (TxtPageTitle.Text, MainTabs?.SelectedIndex ?? -1);
        }
        return ("", -1);
    }

    /// <summary>r255：某个控件挂在哪一页（TabItem.Header）。验「按钮真的搬进了外观页」，不是只留在窗口某处。</summary>
    internal static string DiagOwningTabHeader(System.Windows.DependencyObject el)
    {
        System.Windows.DependencyObject? cur = el;
        for (int i = 0; i < 64 && cur != null; i++)
        {
            if (cur is System.Windows.Controls.TabItem ti) return ti.Header as string ?? "";
            System.Windows.DependencyObject? parent = null;
            try { parent = System.Windows.LogicalTreeHelper.GetParent(cur); } catch { }
            if (parent == null && cur is System.Windows.Media.Visual)
            {
                try { parent = System.Windows.Media.VisualTreeHelper.GetParent(cur); } catch { }
            }
            cur = parent;
        }
        return "";
    }

    internal bool DiagTrayHasDeskPinExit
    {
        get
        {
            if (_trayMenu == null) return false;
            foreach (System.Windows.Forms.ToolStripItem i in _trayMenu.Items)
                if (i is System.Windows.Forms.ToolStripMenuItem m && (m.Tag as string) == TrayCommands.DeskPin)
                    return true;
            return false;
        }
    }
    /// <summary>设置页那几个控件平时由 Loaded 里的 InitShellControls 装载；诊断不 Show 窗口，得手动叫一次。</summary>
    internal void DiagInitShell() => InitShellControls();
    internal bool DiagShellLayeredChecked => ChkShellLayered?.IsChecked == true;
    internal bool DiagShellStyleBoxEnabled => PnlShellStyleBox?.IsEnabled ?? true;
    /// <summary>顶栏和外壳（= 侧栏透出来的那块色）是不是同一个颜色。
    /// <para>★ r232 起<b>只有自定义桌面配色时</b>才要求完全同色；用内置资源管理器口径时
    /// 顶栏 #F6F7F9 / 窗体 #F0F2F5 是故意差半档的（资源管理器自己就是这么分层的），
    /// 那时候看的是 <see cref="DiagShellUsesExplorerColors"/>。</para></summary>
    internal bool DiagTitleBarSameAsRail
        => TitleBar?.Background is SolidColorBrush a
           && ShellFrame?.Background is SolidColorBrush b
           && a.Color == b.Color;

    /// <summary>非分层外壳是否落在「资源管理器」那套配色上（顶栏 / 窗体底分别取两支 token）。</summary>
    internal bool DiagShellUsesExplorerColors
    {
        get
        {
            var top = TryFindResource("ExplorerTopBarBrush") as SolidColorBrush;
            var rail = TryFindResource("ExplorerRailBrush") as SolidColorBrush;
            if (top == null || rail == null) return false;
            return TitleBar?.Background is SolidColorBrush t && t.Color == top.Color
                   && ShellFrame?.Background is SolidColorBrush f && f.Color == rail.Color;
        }
    }

    /// <summary>顶栏那条 1px 底线是不是在（资源管理器口径必须有，自定义配色时故意不要）。</summary>
    internal bool DiagTitleBarHasBottomLine
        => TitleBar != null && TitleBar.BorderThickness.Bottom > 0.5;

    /// <summary>
    /// r233（方案 A）：自定义桌面色时，顶栏是否「透出窗体那一整块」——
    /// 不再自己铺一遍渐变（同一支 LinearGradientBrush 赋给 52px 顶栏和 900px 窗体，
    /// RelativeToBoundingBox 会各映射一次，交界处颜色对不上）。
    /// </summary>
    internal bool DiagTitleBarFollowsDesk
    {
        get
        {
            if (TitleBar == null || ShellFrame == null) return false;
            // 顶栏透明 = 让窗体那一整块透上来；纯色兜底口径 = 与窗体同支画刷
            if (TitleBar.Background is SolidColorBrush t && t.Color.A == 0) return true;
            return ReferenceEquals(TitleBar.Background, ShellFrame.Background);
        }
    }

    /// <summary>r233：顶栏主文字色是否已经是浅色系（深色桌面自适应之后）。</summary>
    internal bool DiagTopBarInkIsLight
        => TryFindResource("TitleBarInkBrush") is SolidColorBrush b
           && (b.Color.R + b.Color.G + b.Color.B) > 450;

    /// <summary>把更新状态块按「检查失败」翻红一次（诊断用，验完自动还原）。</summary>
    internal void DiagForceUpdateTone(int tone, string badge) => SetUpdateTone(badge, tone);

    /// <summary>更新状态块的底色 / 边框厚度（诊断断言用）。</summary>
    internal string DiagUpdateStatusBackground
        => (BdUpdateStatus?.Background as SolidColorBrush)?.Color.ToString() ?? "";

    internal double DiagUpdateStatusBorderThickness => BdUpdateStatus?.BorderThickness.Left ?? 0;

    /// <summary>顶栏「班级公布栏」与「标签名」两段文字的字号 / 字重是否一致（r232 第 4 项）。</summary>
    internal bool DiagTitleBarFontsMatch
    {
        get
        {
            if (TxtPageTitle?.Parent is not StackPanel host) return false;
            TextBlock? appName = null;
            foreach (var c in host.Children)
                if (c is TextBlock tb && tb != TxtPageTitle) { appName = tb; break; }
            if (appName == null) return false;
            return Math.Abs(appName.FontSize - TxtPageTitle.FontSize) < 0.01
                   && appName.FontWeight == TxtPageTitle.FontWeight;
        }
    }

    /// <summary>卡片描边 token 的厚度（设置卡片 / 工作台内容卡片都用它）。</summary>
    internal static double DiagCardEdgeThickness(string styleKey)
    {
        var st = System.Windows.Application.Current?.TryFindResource(styleKey) as Style;
        var setter = st?.Setters.OfType<Setter>()
            .FirstOrDefault(x => x.Property == System.Windows.Controls.Border.BorderThicknessProperty);
        return setter?.Value is Thickness t ? t.Left : -1;
    }

    // ---------- r231 界面主题 → 窗口风格（三选卡 + 圆角 + 光效强度） ----------
    private bool _shellWired;

    /// <summary>从设置读出外壳控件并挂事件（只在窗口构造时调一次，和 InitGlassControls 一样）。</summary>
    private void InitShellControls()
    {
        if (_shellWired || RbShellGlass == null) return;

        var s = Store.LoadSettings();
        // ★ 这些赋值都发生在 _shellWired 置位之前：XAML 里挂好的 Checked / ValueChanged
        //   会在这几行触发，靠那个标志挡住，免得一开设置页就先落一次盘。
        if (ChkShellLayered != null) ChkShellLayered.IsChecked = s.ShellLayered;
        SlShellRadius.Value = Math.Clamp(s.ShellCornerRadius, SlShellRadius.Minimum, SlShellRadius.Maximum);
        SlShellGlow.Value = Math.Clamp(s.ShellGlowStrength, SlShellGlow.Minimum, SlShellGlow.Maximum);

        // ★ 先写滑杆再勾单选框：Checked 事件里会读一遍滑杆值落盘，
        //   反过来做会把刚读出来的圆角 / 强度写成滑杆的默认值。
        string style = WindowShellStyles.Normalize(s.WindowShellStyle);
        if (style == WindowShellStyles.Standard) RbShellStandard.IsChecked = true;
        else if (style == WindowShellStyles.Glow) RbShellGlow.IsChecked = true;
        else RbShellGlass.IsChecked = true;

        _shellWired = true;
        SyncShellUi(style);
        SyncShellLayeredUi(s.ShellLayered);
    }

    /// <summary>
    /// 总开关「启用圆角玻璃外壳」。它决定的是窗口**有没有**分层窗口（也就是有没有圆角 / 投影），
    /// 而 <c>AllowsTransparency</c> 过了 Show 就改不动 —— 所以这里只存值 + 提示重启，
    /// 不像其它外壳控件那样即时生效。下面三档「窗口风格」在关着的时候整体置灰。
    /// </summary>
    private void ChkShellLayered_Click(object sender, RoutedEventArgs e)
    {
        if (!_shellWired) return;
        if (LightModeService.IsManaged(nameof(AppSettings.ShellLayered))) return;
        bool on = ChkShellLayered.IsChecked == true;
        try
        {
            var s = Store.LoadSettings();
            s.ShellLayered = on;
            Store.SaveSettings(s);
            SyncShellLayeredUi(on);
            TxtStatus.Text = on
                ? "已开启圆角玻璃外壳，重启程序后生效（窗口会改用软件渲染，老机器留意是否变钝）。"
                : "已关闭圆角玻璃外壳，重启程序后生效（窗口恢复直角，顶栏与侧栏同色）。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "保存窗口外壳设置失败：" + ex.Message;
        }
    }

    private void SyncShellLayeredUi(bool on)
    {
        if (PnlShellStyleBox != null)
        {
            PnlShellStyleBox.IsEnabled = on;
            // ★ 三档卡片是自定义 ControlTemplate，模板里没有 IsEnabled 触发器，
            //   只设 IsEnabled 的话画面一点变化都没有 —— 必须自己压透明度才看得出「现在不生效」。
            PnlShellStyleBox.Opacity = on ? 1.0 : 0.45;
        }
        if (TxtShellLayeredHint != null)
            TxtShellLayeredHint.Text = on
                ? "已开启：窗口走分层窗口（软件渲染），圆角 / 投影 / 光效才有效。老机器、投屏、远程桌面觉得发钝就关掉，重启程序生效。"
                : "默认关闭：窗口为直角、无投影，顶栏与侧栏同色。打开后重启程序生效。";
    }

    private void ShellStyle_Checked(object sender, RoutedEventArgs e)
    {
        if (LightModeService.IsManaged(nameof(AppSettings.WindowShellStyle))) return;
        if (sender is not RadioButton rb || rb.Tag is not string style) return;
        style = WindowShellStyles.Normalize(style);
        try
        {
            var s = Store.LoadSettings();
            s.WindowShellStyle = style;
            Store.SaveSettings(s);
            SyncShellUi(style);
            ApplyShellStyle();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换窗口风格失败：" + ex.Message;
        }
    }

    private void ShellSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_shellWired) return;
        if (LightModeService.IsManaged(nameof(AppSettings.ShellLayered))) return;
        try
        {
            var s = Store.LoadSettings();
            // 滑杆都是整数值，四舍五入后存；圆角读回时 <=0 会被 ApplyShellStyle 兜成 14
            s.ShellCornerRadius = Math.Round(SlShellRadius.Value);
            s.ShellGlowStrength = (int)Math.Round(SlShellGlow.Value);
            Store.SaveSettings(s);
            SyncShellUi(WindowShellStyles.Normalize(s.WindowShellStyle));
            ApplyShellStyle();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "调整窗口外壳失败：" + ex.Message;
        }
    }

    /// <summary>刷新说明文字与「光效强度」这一行的显隐。只在动态光效档可调。</summary>
    private void SyncShellUi(string style)
    {
        if (TxtShellRadius != null)
            TxtShellRadius.Text = $"{Math.Round(SlShellRadius.Value)} px";
        if (TxtShellGlow != null)
            TxtShellGlow.Text = $"{(int)Math.Round(SlShellGlow.Value)} %";
        // 圆角滑杆：两种外壳都吃它（分层时管 Border，非分层时管 SetWindowRgn），
        // 只有「分层 + 标准档」那一档它没意义 —— 那档本来就是直角。
        if (PnlShellRadius != null)
            PnlShellRadius.IsEnabled = !_layeredShell || style != WindowShellStyles.Standard;
        if (PnlShellGlow != null)
            PnlShellGlow.Visibility = style == WindowShellStyles.Glow ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 动态光效：一道斜向柔光在顶栏上缓慢来回扫。强度 0 就停掉动画并隐藏，
    /// 免得看不见的东西还在 60fps 空转（软件渲染下这是实打实的 CPU）。
    /// </summary>
    private void ApplyGlowSweep(int strength)
    {
        if (GlowSweep == null || GlowShift == null) return;
        if (strength <= 0)
        {
            GlowShift.BeginAnimation(TranslateTransform.XProperty, null);
            GlowSweep.Opacity = 0;
            return;
        }
        GlowSweep.Opacity = strength / 100.0;
        double w = Math.Max(600, TitleBarHost?.ActualWidth ?? 1200);
        var anim = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = -460,
            To = w + 40,
            Duration = TimeSpan.FromSeconds(7),
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.SineEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut
            }
        };
        GlowShift.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    // ---- WM_GETMINMAXINFO：修「最大化后被屏幕切掉一圈」----
    // WindowStyle=None + WindowChrome 时，最大化窗口会按「工作区 + 一圈缩放边框」铺开，
    // 而 WindowChrome 又把客户区顶到窗口边 → 顶栏顶部、左侧会被屏幕吃掉 7~8px。
    // 直接把最大化尺寸钉成显示器工作区，比事后给根容器加 Margin 干净（加 Margin 在没裁的时候会多出一条缝）。
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    // r231：WM_WINDOWPOSCHANGING 的载荷
    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public int flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    // r231：窗口最大化后自己把它钉回工作区（AllowsTransparency 下系统给的是整块显示器）
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    // r231：不开分层窗口也要圆角 —— 用窗口区域裁切（硬件渲染不受影响）
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    // r267：贴桌面让位 —— 矩形区域（左边界从让位宽度开始）
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

    // r267：诊断读回窗口区域的外接矩形（验「真的切了」而不是只改了变量）
    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(IntPtr hWnd, out RECT lprc);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    // r259：诊断专用 —— 用真鼠标消息点一下某个元素。RaiseEvent(Click) 绕过命中测试与
    // ButtonBase 的按下/松手判定，测不出「看得见但点不到」这类 bug（r258 就是这么漏掉的）。
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void AllowSetForegroundWindow(uint dwProcessId);

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    /// <summary>诊断用：真鼠标落点实际命中的是谁（排查「点了没反应」是坐标错还是被别的元素挡住）。</summary>
    internal static string DiagLastRealClickHit = "";

    /// <summary>诊断用：把光标移到元素中心并真按一下左键（会短暂动到真实光标）。</summary>
    internal static bool DiagRealClick(FrameworkElement? el)
    {
        try
        {
            if (el == null || !el.IsVisible) return false;
            var w = Window.GetWindow(el);
            if (w == null || el.ActualWidth <= 0 || el.ActualHeight <= 0) return false;
            // ★ 真鼠标消息按屏幕坐标投递，若此刻别的窗口抢着前台，点击会落到那扇窗上，
            //   表现为「元素看得见、Click 没发出来」的假红。先把目标窗提到前台。
            try
            {
                var hw = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (hw != IntPtr.Zero)
                {
                    AllowSetForegroundWindow(uint.MaxValue);
                    BringWindowToTop(hw);
                    SetForegroundWindow(hw);
                }
                w.Activate();
                System.Threading.Thread.Sleep(80);
            }
            catch { }
            var p = el.TransformToVisual(w)
                      .Transform(new System.Windows.Point(el.ActualWidth / 2, el.ActualHeight / 2));
            var sp = w.PointToScreen(p);
            try
            {
                var hit = w.InputHitTest(p) as DependencyObject;
                string who = "null";
                while (hit != null)
                {
                    string n = (hit as FrameworkElement)?.Name ?? "";
                    if (n.Length > 0) { who = n; break; }
                    who = hit.GetType().Name;
                    hit = VisualTreeHelper.GetParent(hit);
                }
                DiagLastRealClickHit = who + " @ " + sp.X.ToString("0") + "," + sp.Y.ToString("0")
                    + " (target " + el.Name + ")";
            }
            catch { DiagLastRealClickHit = "<hit-test 失败>"; }
            SetCursorPos((int)Math.Round(sp.X), (int)Math.Round(sp.Y));
            System.Threading.Thread.Sleep(150);      // 让 WPF 先把鼠标位置/悬停态吃完
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            System.Threading.Thread.Sleep(60);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            return true;
        }
        catch { return false; }
    }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int SWP_NOSIZE = 0x0001;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var src = PresentationSource.FromVisual(this) as HwndSource;
            src?.AddHook(MaximizeBoundsHook);
            // r264：播报打断的全局热键挂在主窗自己的句柄上（消息钩子收 WM_HOTKEY）。
            // ★ 不挂 DeskPinService 那套：它跟随贴桌面态反复注册 / 注销，会与这里互相覆盖。
            src?.AddHook(VoiceHotkeyMessageHook);
            if (src != null) VoiceHotkey.Attach(src.Handle);
            // r335 课堂浮层：Ctrl+Alt+S 挂在主窗句柄上（常驻注册；与 VoiceHotkey 的 id 分开）
            src?.AddHook(ClassroomOverlayHotkeyHook);
            if (src != null)
            {
                ClassroomOverlayHotkey.Attach(src.Handle);
                // 热键被别的软件占用时明确说一声（状态栏 + 设置页状态文字），不能悄悄失灵
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (ClassroomOverlayHotkey.DiagError.Length > 0)
                            TxtStatus.Text = "课堂浮层热键暂不可用：" + ClassroomOverlayHotkey.DiagError;
                    }
                    catch { }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        catch { /* 拿不到句柄就退回系统默认边界，最坏是最大化时差几个像素 */ }

        // r249b：开机自启不能放在这里 —— SourceInitialized 早于 Show()，
        //   WPF 在 Show() 时会重设扩展样式，把 WS_EX_TOOLWINDOW / NOACTIVATE 冲掉，
        //   结果"设置说开着、屏幕上是普通窗口"。改到 Loaded（窗口已显示）里执行。
    }

    /// <summary>r249：进入贴桌面。失败绝不写 DeskPinEnabled —— 否则会出现"设置说开着、屏幕啥也没有"。</summary>
    public bool StartDeskPin()
    {
        if (_deskPin == null || _deskPin.IsActive) return false;
        if (!_deskPin.Enter()) return false;
        try
        {
            var s = Store.LoadSettings();
            s.DeskPinEnabled = true;
            Store.SaveSettings(s);
            if (s.DeskPinLockOnEnter && !_locked) ToggleLock();
            string hotkeyHint = "已贴到桌面底层：课件会盖住它；Ctrl+Alt+E 编辑，Ctrl+Alt+D 退出";
            // r249c：热键被占用时明确提示，并给出托盘兜底路径（不再悄悄失灵）
            if (!_deskPin.EditHotkeyOk)
                hotkeyHint += "；⚠ Ctrl+Alt+E 被占用，请用托盘「浮起编辑 / 沉回」";
            if (!_deskPin.ExitHotkeyOk)
                hotkeyHint += "；⚠ Ctrl+Alt+D 被占用，请用托盘「退出贴桌面」";
            TxtStatus.Text = hotkeyHint;
            RebuildTrayMenu();
        }
        catch { }
        return true;
    }

    // ---------- r267：贴桌面「图标区」调整条 ----------

    private bool _gripDrag;
    private double _gripStartX, _gripStartDip;
    private long _gripRegionTick;

    /// <summary>让位宽度的上限：卡片至少还要留 <see cref="DeskPinService.MinContentDip"/>。</summary>
    private double MaxDeskPinInset()
    {
        double w = double.IsFinite(Width) && Width > 0 ? Width : ActualWidth;
        return Math.Max(0, w - DeskPinService.MinContentDip - 16);
    }

    /// <summary>
    /// r268（B）：让位之后卡片装不下「完整外壳」时返回 true。
    /// <para>★ 典型场景：1080p@150%（工作区 1280）+ 三列图标（让位 237）→ 卡片只剩 1043，
    /// 侧栏带文字（104~140）会把内容挤到 900 出头。这时自动切成收窄外壳（侧栏 104→56、
    /// 顶栏 52→36），等于凭空多出 48~84 DIP，和正常 1180 的手感几乎一样。</para>
    /// <para>★ 只影响展示态：浮起编辑时仍然还完整外壳，老师要切页、改设置。</para>
    /// </summary>
    private bool DeskPinShellIsTight()
        => _deskPinInsetDip > 0 && SystemParameters.WorkArea.Width - _deskPinInsetDip < 1180;

    /// <summary>
    /// r267：显示 / 收起「图标区」调整条。只在「贴桌面 + 浮起编辑」时露出来 ——
    /// 展示态留一条线在屏幕上没有意义，还容易被当成脏东西。
    /// </summary>
    private void ApplyDeskPinGrip(bool active)
    {
        if (DeskPinInsetGrip == null) return;
        bool show = active && _deskPin?.IsEditing == true;
        _gripDrag = false;
        DeskPinInsetGrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        DeskPinInsetGrip.Margin = new Thickness(Math.Max(0, _deskPinInsetDip), 0, 0, 0);
        UpdateGripReadout();
    }

    /// <summary>面板读数：当前让位 + 图标实际需要。不够时把「需」标红，别让老师以为探测坏了。</summary>
    private void UpdateGripReadout()
    {
        if (TxtGripValue != null)
            TxtGripValue.Text = ((int)Math.Round(Math.Max(0, _deskPinInsetDip))).ToString();
        if (TxtGripNeed == null) return;
        TxtGripNeed.Text = "需 " + (int)Math.Round(Math.Max(0, _deskPinNeedDip));
        bool enough = _deskPinInsetDip + 1 >= Math.Max(1, _deskPinNeedDip);
        TxtGripNeed.Foreground = (TryFindResource(enough ? "MutedBrush" : "DangerBrush") as Brush)
                                 ?? System.Windows.Media.Brushes.Gray;
    }

    private void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_deskPin?.IsEditing != true) return;
        _gripDrag = true;
        _gripStartX = e.GetPosition(this).X;
        _gripStartDip = Math.Max(0, _deskPinInsetDip);
        DeskPinInsetGrip?.CaptureMouse();
        e.Handled = true;
    }

    private void Grip_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_gripDrag) return;
        PreviewDeskPinInset(_gripStartDip + (e.GetPosition(this).X - _gripStartX));
    }

    private void Grip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_gripDrag) return;
        _gripDrag = false;
        DeskPinInsetGrip?.ReleaseMouseCapture();
        CommitDeskPinInset(_deskPinInsetDip);
    }

    /// <summary>拖动中被别的东西抢走捕获（Alt+Tab、右键菜单）：按当前值落盘，别丢一个半路状态。</summary>
    private void Grip_LostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_gripDrag) return;
        _gripDrag = false;
        CommitDeskPinInset(_deskPinInsetDip);
    }

    /// <summary>
    /// 拖动中的实时预览。★ 只挪「画」不挪「布局」：改 Margin 会整棵外壳重排
    /// （一屏几十张卡），教室机上拖一下就卡；TranslateTransform 走合成线程，全程跟手。
    /// 区域（SetWindowRgn）要跟着走，否则拖出来的那一条还归窗口，图标看不见。
    /// </summary>
    private void PreviewDeskPinInset(double dip)
    {
        if (_deskPin?.IsActive != true) return;
        double max = Math.Min(DesktopIconProbe.MaxDip, MaxDeskPinInset());
        dip = Math.Round(Math.Clamp(dip, 0, max), 1);

        double delta = dip - _deskPinInsetDip;
        _deskPinInsetDip = dip;
        if (ShellFrame != null)
            ShellFrame.RenderTransform = Math.Abs(delta) < 0.01
                ? Transform.Identity : new TranslateTransform(delta, 0);

        if (DeskPinInsetGrip != null) DeskPinInsetGrip.Margin = new Thickness(dip, 0, 0, 0);
        UpdateGripReadout();

        // 区域重算节流到 ~16ms：一次 SetWindowRgn 是全窗区域更新，按指针事件频率调用会闪。
        long now = Environment.TickCount64;
        if (now - _gripRegionTick >= 16)
        {
            _gripRegionTick = now;
            ApplyWindowRegion(_deskPin?.IsActive == true ? 0 : _shellRadiusDip);
        }
    }

    /// <summary>松手才真正重排 + 落盘：这时卡片宽度才对齐新的让位。</summary>
    private void CommitDeskPinInset(double dip)
    {
        dip = Math.Round(Math.Clamp(dip, 0, Math.Min(DesktopIconProbe.MaxDip, MaxDeskPinInset())), 1);
        if (ShellFrame != null) ShellFrame.RenderTransform = Transform.Identity;
        _deskPinInsetDip = dip;
        ApplyShellGeometry();          // 这一次真的重排（一次，不抖）
        if (DeskPinInsetGrip != null) DeskPinInsetGrip.Margin = new Thickness(dip, 0, 0, 0);
        UpdateGripReadout();

        try
        {
            var s = Store.LoadSettings();
            s.DeskPinIconReserveDip = dip;   // 0 = 自动（下次进贴桌面重新测）
            Store.SaveSettings(s);
        }
        catch { }

        TxtStatus.Text = dip <= 0
            ? "图标区已改回「自动」：下次进贴桌面重新测量图标真实宽度"
            : "图标区已设为 " + (int)Math.Round(dip) + " 像素 — 拖动竖线或点 ± 继续调，「自动」恢复测量";
    }

    /// <summary>触摸屏上拖不精确时的微调：每次 ±8 像素。</summary>
    private void Grip_Nudge(object sender, RoutedEventArgs e)
    {
        if (_deskPin?.IsEditing != true) return;
        double step = 0;
        if (sender is FrameworkElement el && el.Tag != null)
            double.TryParse(el.Tag.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out step);
        PreviewDeskPinInset(Math.Max(0, _deskPinInsetDip) + step);
        CommitDeskPinInset(_deskPinInsetDip);
    }

    /// <summary>恢复自动：设置清 0，再让服务按自动口径重测一次（也顺带重铺矩形）。</summary>
    private void Grip_Auto(object sender, RoutedEventArgs e)
    {
        if (_deskPin?.IsEditing != true) return;
        try
        {
            var s = Store.LoadSettings();
            s.DeskPinIconReserveDip = 0;
            Store.SaveSettings(s);
        }
        catch { }
        ShellFrame.RenderTransform = Transform.Identity;
        // ReapplyGeometry 内部会抛 StateChanged(true)，让位 / 区域 / 读数 / 外壳收窄在那里统一重算。
        bool ok = _deskPin?.ReapplyGeometry() == true;
        _deskPinNeedDip = _deskPin?.IconReserveDip ?? 0;
        UpdateGripReadout();
        TxtStatus.Text = !ok
            ? "图标区改为自动测量：重测没跑起来，退出再进一次贴桌面"
            : _deskPinInsetDip <= 0
                ? "图标区改为自动测量：这次没测到图标宽度，可以手动拖或点 +"
                : "图标区改为自动测量（本次 " + (int)Math.Round(_deskPinInsetDip) + " 像素）";
    }

    /// <summary>编辑态提示（r259 起写在状态栏，不再有右上角角标）。</summary>
    private const string EditHintDefault = "编辑中：30 秒无操作自动沉回 · Esc 沉回 · 右下角「锁定并沉回」";

    /// <summary>写 / 改编辑态提示；<c>null</c> 或空串表示收起。</summary>
    private void SetEditHint(string? text)
    {
        if (TxtEditHint == null) return;
        if (string.IsNullOrEmpty(text)) { TxtEditHint.Visibility = Visibility.Collapsed; return; }
        TxtEditHint.Text = text;
        TxtEditHint.Visibility = Visibility.Visible;
    }

    private void HideEditHint() => SetEditHint(null);

    /// <summary>
    /// 收起编辑态那一套：状态栏提示 + 右下角「锁定并沉回」胶囊 + 还在转/没退干净的长按环。
    /// <para>★ 三样必须一起收：它们和展示态的挂锁/铅笔共用同一个锚点，只要漏掉一样，
    /// 那个角上就会同时叠着「锁定并沉回」和挂锁（用户实测就是这么看到的）。</para>
    /// </summary>
    private void HideEditBadge()
    {
        HideEditHint();
        ShowEditLockButton(show: false);
        // 环是「按住」的视觉反馈，不是状态灯：编辑态一结束它就不该还挂在屏上
        if (DeskPinHoldRingHost != null && DeskPinHoldRingHost.Visibility == Visibility.Visible)
            HideHoldRing();
    }

    /// <summary>
    /// r258：「锁定并沉回」按钮只在编辑态出现，位置是贴桌面右下角那枚浮动按钮的原位。
    /// <para>★ 两个按钮同一个角：编辑态出它，展示态（收窄）出挂锁/铅笔，互斥，
    /// 所以不用做左右避让，也不会互相盖住。</para>
    /// </summary>
    private void ShowEditLockButton(bool show)
    {
        if (BtnEditLock == null) return;
        BtnEditLock.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) ApplyDockLayout();   // 和铅笔/挂锁/解锁环共用锚点
    }

    /// <summary>r249：退出贴桌面。save=false 用于设置窗已经写过 DeskPinEnabled 的情况。</summary>
    public void StopDeskPin(bool save = true)
    {
        if (_deskPin == null || !_deskPin.IsActive) return;
        var s = Store.LoadSettings();
        bool unlock = s.DeskPinLockOnEnter && _locked;
        // ★ r256：浮起编辑时直接退出贴桌面（Ctrl+Alt+D / 托盘），Exit() 不保证走
        //   EditStateChanged(false)，角标会留在桌面上；那枚按钮点下去只锁不沉回（DeskPin 已经不在了）。
        //   所以退出路径必须自己收一次，不等事件补偿。
        HideEditBadge();
        _deskPin.Exit();
        if (save)
        {
            s.DeskPinEnabled = false;
            Store.SaveSettings(s);
        }
        if (unlock) ToggleLock();
        TxtStatus.Text = "已退出贴桌面，窗口恢复为普通窗口";
        RebuildTrayMenu();
    }

    /// <summary>布局设置窗保存后调用：开关状态变了就立刻生效，不等重启。</summary>
    public void ApplyDeskPinSettingFromUi()
    {
        var s = Store.LoadSettings();
        if (s.DeskPinEnabled && _deskPin?.IsActive != true) StartDeskPin();
        else if (!s.DeskPinEnabled && _deskPin?.IsActive == true) StopDeskPin(save: false);
        // r250：折叠外壳的勾选也是在这里生效（贴桌面开着时改勾选要立刻反映到界面上）
        RefreshDeskPinChrome();
    }

    /// <summary>
    /// r250：贴桌面是否该收起外壳（纯函数，诊断直接验）。
    /// <para>★ 三态而不是一个 bool：<see cref="ScheduleCore.Models.AppSettings.DeskPinCollapseChromeSet"/>
    /// 为 false 表示"用户没动过"，此时按机型默认 —— 教室机开、其他机关。
    /// 教室机显示的是班级工作台（侧栏对它没用），教师机的侧栏是主要入口，两者不该同一个默认。</para>
    /// </summary>
    internal static bool ShouldCollapseOnDeskPin(bool isClassroomMachine, ScheduleCore.Models.AppSettings st)
        => st.DeskPinCollapseChromeSet ? st.DeskPinCollapseChrome : isClassroomMachine;

    /// <summary>
    /// r251：解锁态编辑沉回时是否自动补锁。三态：用户没动过就按机型默认（教室机开、办公室机关）。
    /// <para>抽成纯函数供诊断同一口径；与 <see cref="ShouldCollapseOnDeskPin"/> 同一套约定。</para>
    /// </summary>
    internal static bool ShouldRelockOnIdle(bool isClassroomMachine, ScheduleCore.Models.AppSettings st)
        => st.DeskPinRelockOnIdleSet ? st.DeskPinRelockOnIdle : isClassroomMachine;

    // ---------- r269：贴桌面「只留卡片」 + 顶栏身份名 ----------

    /// <summary>顶栏左侧那一段：普通态是应用名，贴桌面换成「这屏是谁的」。</summary>
    private void ApplyDeskPinHeader(bool active)
    {
        if (TxtAppName == null) return;
        string want = active ? DeskPinIdentity() : "班级公布栏";
        if (!string.Equals(TxtAppName.Text, want, StringComparison.Ordinal)) TxtAppName.Text = want;
        // 身份名比「班级公布栏」长，窄卡片上让它自己省略，不许把顶栏撑出去
        TxtAppName.MaxWidth = active ? 320 : double.PositiveInfinity;
        TxtAppName.TextTrimming = TextTrimming.CharacterEllipsis;
    }

    /// <summary>
    /// 这一屏是谁的：教室机 = 本机锁定的班级名（如「八年级(22)班」）；教师机 = 「某某老师」。
    /// 都取不到就退回应用名，绝不在大屏上留一段空白。
    /// </summary>
    private string DeskPinIdentity()
    {
        try
        {
            var st = Store.LoadSettings();
            string cls = (st.BoardSyncClassKey ?? "").Trim();
            if (cls.Length == 0) cls = (st.SelectedClass ?? "").Trim();
            if (BoardSyncService.IsClassroomMachine && cls.Length > 0) return cls;

            string me = ResolveOwnTeacherName(UserSession.Current, Store.LoadTeacherSchedule(), false) ?? "";
            if (me.Length == 0) me = (UserSession.Current?.Caption ?? "").Trim();
            if (me.Length > 0) return me.EndsWith("老师", StringComparison.Ordinal) ? me : me + "老师";
            if (cls.Length > 0) return cls;
        }
        catch { }
        return "班级公布栏";
    }

    /// <summary>
    /// 贴桌面展示态：顶栏整条换成「通知公告」，页头恢复显示并合成一行（标题 + 右侧日期）。
    /// <para>★ 只认「贴桌面 && 非编辑态」：浮起编辑（Ctrl+Alt+E）必须还原完整外壳，
    /// 老师就是要在那一态切页、发布、改设置。</para>
    /// <para>★ r270 改口径（用户要求）：r269 的「页头整块收起、只留卡片」撤销 ——
    /// 大屏上没有一个页名，卡片区看起来像一堵没有开头的墙。现在顶栏去做公告，
    /// 页头让出 46 DIP 回来，但合成一行（标题左、日期右），不再是原来的双行大标题。</para>
    /// </summary>
    private void ApplyDeskPinLean(bool active)
    {
        bool lean = active && _deskPin?.IsEditing == false;
        _leanHeaderOn = lean;
        // 顶栏公告是可选件（设置 → 外观 → 贴桌面）：关掉就退回「身份名 | 当前标签」
        bool announce = lean && Store.LoadSettings().DeskPinTopAnnounce;

        RefreshTitleAnnounce();
        ApplyLeanHeaderLayout();
        ApplyHeaderSubtitleText();

        try { WorkbenchRoot?.ShowQuickActions(!lean); } catch { }
        if (TodayScroller != null)
            // r270：上 12 / 下 6。上面比下面松一点 —— 标题行自己还有 16 的下边距，
            //       合起来就是「标题离卡片 22、离顶栏 12」，读起来属于下面的内容。
            TodayScroller.Margin = lean ? new Thickness(10, 12, 10, 6) : new Thickness(20);

        // 只有顶栏真的在播公告，浮窗通知条才需要让位（否则同一句话一处都没了）
        ParkNotificationForLean(announce);
    }

    // ---------- r270：贴桌面展示态的「一行页头」 ----------

    /// <summary>此刻是否处于贴桌面展示态（顶栏做公告、页头合成一行的那一态）。</summary>
    private bool LeanNow => _deskPin?.IsActive == true && _deskPin.IsEditing == false;

    /// <summary>
    /// 页头的排布：普通态两行（标题 / 副标题各一行）；展示态一行（标题左、日期右）。
    /// <para>★ 只改布局与间距，不改字号 —— 页标题字号本来就是用户可设的
    /// （教师机 5–48、教室机大屏档位），这里再压一档会把他的设置吃掉。</para>
    /// </summary>
    private void ApplyLeanHeaderLayout()
    {
        if (TodayHeaderGrid == null || TxtTodayPageTitle == null || TxtTodaySubtitle == null) return;
        if (_leanHeaderOn)
        {
            Grid.SetRow(TxtTodayPageTitle, 0);
            Grid.SetColumn(TxtTodayPageTitle, 0);
            Grid.SetColumnSpan(TxtTodayPageTitle, 1);
            TxtTodayPageTitle.VerticalAlignment = System.Windows.VerticalAlignment.Bottom;

            Grid.SetRow(TxtTodaySubtitle, 0);
            Grid.SetColumn(TxtTodaySubtitle, 1);
            Grid.SetColumnSpan(TxtTodaySubtitle, 1);
            // 底对齐 + 2 的微垫：20 号标题与 13 号日期字底齐平，日期会显得往上飘
            TxtTodaySubtitle.Margin = new Thickness(14, 0, 0, 2);
            TxtTodaySubtitle.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            TxtTodaySubtitle.VerticalAlignment = System.Windows.VerticalAlignment.Bottom;
            TxtTodaySubtitle.TextWrapping = TextWrapping.NoWrap;
            TxtTodaySubtitle.TextTrimming = TextTrimming.CharacterEllipsis;

            // 上小下大：16 的下边距让标题"属于下面的内容"
            TodayHeaderGrid.Margin = new Thickness(0, 0, 0, 16);
        }
        else
        {
            Grid.SetRow(TxtTodayPageTitle, 0);
            Grid.SetColumn(TxtTodayPageTitle, 0);
            Grid.SetColumnSpan(TxtTodayPageTitle, 2);
            TxtTodayPageTitle.ClearValue(FrameworkElement.VerticalAlignmentProperty);

            Grid.SetRow(TxtTodaySubtitle, 1);
            Grid.SetColumn(TxtTodaySubtitle, 0);
            Grid.SetColumnSpan(TxtTodaySubtitle, 2);
            // ★ 不能 ClearValue：XAML 里那个 "0,4,0,0" 本身就是本地值，清掉会变成 0
            TxtTodaySubtitle.Margin = new Thickness(0, 4, 0, 0);
            TxtTodaySubtitle.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
            TxtTodaySubtitle.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            TxtTodaySubtitle.ClearValue(TextBlock.TextWrappingProperty);
            TxtTodaySubtitle.ClearValue(TextBlock.TextTrimmingProperty);

            TodayHeaderGrid.Margin = new Thickness(0, 0, 0, 18);
        }
    }

    /// <summary>
    /// 副标题此刻该显示哪一版。★ 唯一出口：刷新链每分钟都会重算一次副标题，
    /// 任何「直接写 TxtTodaySubtitle.Text」的写法都会在几秒后把展示态的短版覆盖成长版
    /// （r269 的「页标题自己回来」就是同一类毛病：刷新链绕过了展示态的口径）。
    /// </summary>
    private void ApplyHeaderSubtitleText()
    {
        if (TxtTodaySubtitle == null) return;
        string want = _leanHeaderOn ? _headerSubLean : _headerSubFull;
        if (!string.Equals(TxtTodaySubtitle.Text, want, StringComparison.Ordinal))
            TxtTodaySubtitle.Text = want;
    }

    private string _headerSubFull = "";
    private string _headerSubLean = "";

    /// <summary>记下两种版本的副标题并按当前状态落一个（刷新链只调这个，不直写 Text）。</summary>
    private void SetHeaderSubtitle(string full, string leanShort)
    {
        _headerSubFull = full ?? "";
        _headerSubLean = string.IsNullOrWhiteSpace(leanShort) ? _headerSubFull : leanShort;
        ApplyHeaderSubtitleText();
    }

    // ---------- r270：顶栏「通知公告」跑马灯 ----------

    private int _announceRetry;

    /// <summary>
    /// 顶栏公告区的显隐与内容。只在贴桌面展示态出现：那一态顶栏本来只剩一条空白，
    /// 正好把「最新两条通知」放上去；浮窗通知条同时收起来，避免同一句话在大屏上出现两遍。
    /// </summary>
    private void RefreshTitleAnnounce()
    {
        if (TitleBarAnnounce == null) return;
        // 展示态 + 开关打开，两个条件缺一不可（开关在 设置 → 外观 → 贴桌面）
        bool lean = LeanNow && Store.LoadSettings().DeskPinTopAnnounce;
        TitleBarAnnounce.Visibility = lean ? Visibility.Visible : Visibility.Collapsed;
        // 展示态顶栏让给公告：左侧那组「色块 + 应用名 | 标签名」整组收起
        if (TitleBarTitleGroup != null)
            TitleBarTitleGroup.Visibility = lean ? Visibility.Collapsed : Visibility.Visible;
        if (!lean)
        {
            _announceIdleTimer?.Stop();
            if (TxtAnnounce != null) TxtAnnounce.Text = "";
            return;
        }

        string text = BuildAnnounceText();
        if (TxtAnnounce != null)
        {
            if (!string.Equals(TxtAnnounce.Text, text, StringComparison.Ordinal))
                TxtAnnounce.Text = text;
        }
        _announceRetry = 4;
        // ★ 不能当场量宽度：这一态刚由 Collapsed 变 Visible，ActualWidth 还是 0。
        //   推到 Loaded 优先级再跑一次，等布局真的给了新宽度。
        Dispatcher.BeginInvoke(new Action(StartAnnounceMarquee), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 公告正文。与悬浮通知条同一份数据、同一条口径：置顶优先 → 最新，最多
    /// <see cref="NotificationWindow.MarqueeMax"/> 条，再多就补一句「另有 N 条」。
    /// <para>★ 顶栏这一行只做纯文字：标题样式 / 逐条颜色在这条 40 高的带子上没有意义，
    /// 反而会和顶栏墨色打架。</para>
    /// </summary>
    private string BuildAnnounceText()
    {
        try
        {
            var live = Store.LoadNotifications().Where(x => x.IsLive).ToList();
            var top = live.OrderByDescending(n => n.Pinned)
                          .ThenByDescending(n => n.CreatedAt)
                          .Take(NotificationWindow.MarqueeMax)
                          .ToList();
            if (top.Count == 0) return "暂无通知";
            var parts = new List<string>();
            foreach (var n in top)
            {
                string title = (n.Title ?? "").Trim();
                string body = (n.Content ?? "").Trim().Replace("\r", " ").Replace("\n", " ");
                string one = title.Length == 0 ? body : body.Length == 0 ? title : title + "：" + body;
                if (one.Length > 0) parts.Add(one);
            }
            string s = string.Join("　　◆　　", parts);
            int more = live.Count - top.Count;
            if (more > 0) s += "　　◆　　另有 " + more + " 条";
            return s.Length == 0 ? "暂无通知" : s;
        }
        catch { return "暂无通知"; }
    }

    /// <summary>
    /// 顶栏跑马灯：装得下就左端对齐不动；装不下才滚。
    /// <para>★ 字号按顶栏实际高度封顶（0.55×）：顶栏收窄态 40 高 → 22 号，
    /// 再大的字号会把 40 的带子撑破，字上下被切掉。</para>
    /// </summary>
    // ==================== r273 顶栏「按轮滚」公告 ====================
    // 与悬浮通知条同一套口径：一轮按宽度凑约 2 个视口宽的通知，横向滚完再换下一批。
    // 不做分屏 / 页码 / 定格；速度沿用 MarqueeSpeed × 0.8（顶栏原来就是 96 px/s）。

    private int _announceCursor;
    private bool _announceDirty;
    private int _announceGen;
    private DispatcherTimer? _announceIdleTimer;
    private double _announceTargetX;
    private double _announceDuration;

    internal double DiagAnnounceTargetX => _announceTargetX;
    internal double DiagAnnounceDuration => _announceDuration;
    internal int DiagAnnounceRoundCount => _announceGen;
    // r282：公告文字的真实布局宽度必须 > 视口宽（否则又是被夹成视口、只显示第一屏）
    internal double DiagAnnounceHostWidth => AnnounceHost?.ActualWidth ?? 0;
    internal double DiagAnnounceLaidOutWidth => TxtAnnounce?.ActualWidth ?? 0;

    /// <summary>r282 诊断：让顶栏公告显示一条超长文字，随后由诊断手工触发布局再读宽度。</summary>
    internal void DiagFillLongAnnounce(string text)
    {
        if (TxtAnnounce == null || TitleBarAnnounce == null) return;
        TitleBarAnnounce.Visibility = Visibility.Visible;
        TxtAnnounce.Inlines.Clear();
        TxtAnnounce.Inlines.Add(new Run(text));
        TxtAnnounce.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        CenterAnnounceText();
    }

    /// <summary>
    /// r282：顶栏公告文字垂直居中。★ 文字住在 Canvas 里（整条真实宽度排版、不被视口夹住），
    /// Canvas 子项不认 VerticalAlignment，只能显式写 Canvas.Top。
    /// </summary>
    private void CenterAnnounceText()
    {
        if (TxtAnnounce == null || AnnounceHost == null) return;
        double hostH = AnnounceHost.ActualHeight;
        if (hostH <= 0 && TitleBar != null) hostH = TitleBar.ActualHeight;
        if (hostH <= 0) hostH = 40;
        double textH = TxtAnnounce.DesiredSize.Height;
        if (textH <= 0) return;
        Canvas.SetTop(TxtAnnounce, Math.Max(0, (hostH - textH) / 2));
    }

    private void StartAnnounceMarquee() => BuildAnnounceRound(keepCursor: false);

    /// <summary>宽度变了：同一批重排，游标不动。</summary>
    private void RestartAnnounceSameRound() => BuildAnnounceRound(keepCursor: true);

    private void BuildAnnounceRound(bool keepCursor)
    {
        if (TxtAnnounce == null || AnnounceHost == null || !LeanNow) return;
        var st = Store.LoadSettings();
        if (!st.DeskPinTopAnnounce) return;
        _announceGen++;
        int gen = _announceGen;
        _announceIdleTimer?.Stop();
        try
        {
            // 文字色。空值必须重新挂回动态资源，否则换主题后公告不跟着变。
            if (string.IsNullOrWhiteSpace(st.DeskPinAnnounceColor))
                TxtAnnounce.SetResourceReference(TextBlock.ForegroundProperty, "TitleBarInkBrush");
            else
                TxtAnnounce.Foreground = ThemeHelper.Brush(st.DeskPinAnnounceColor,
                    System.Windows.Media.Color.FromRgb(0x1B, 0x28, 0x36));

            double h = TitleBar?.ActualHeight ?? 0;
            if (h <= 8) h = 40;
            int want = st.DeskPinAnnounceFontSize;
            double auto = Math.Clamp(h * 0.55, 12, 22);
            double fs = want > 0 ? want : auto;
            TxtAnnounce.FontSize = Math.Clamp(fs, 10, Math.Max(12, h * 0.62));

            double hostW = AnnounceHost.ActualWidth;
            if (hostW <= 1)
            {
                if (_announceRetry-- > 0)
                    Dispatcher.BeginInvoke(new Action(StartAnnounceMarquee), DispatcherPriority.Loaded);
                return;
            }
            _announceRetry = 4;

            var live = Store.LoadNotifications().Where(x => x.IsLive).ToList();
            var ordered = live.OrderByDescending(n => n.Pinned)
                              .ThenByDescending(n => n.CreatedAt)
                              .ToList();
            if (_announceDirty || !keepCursor) _announceCursor = 0;
            _announceDirty = false;

            int pinnedCount = ordered.Count(n => n.Pinned);
            var candidates = MarqueeRoller.Rotate(ordered, n => n.Pinned, _announceCursor);
            const string sep = "　◆　";
            const string suffix = "　◆　另有 000 条 · 下轮继续";
            double sepW = MeasureAnnounceText(sep);
            double reserveW = MeasureAnnounceText(suffix);
            double budget = Math.Max(hostW, hostW * 2.0 - reserveW);
            var picked = MarqueeRoller.TakeRound(candidates, MeasureAnnounceNotice, budget, sepW);

            int usedRest = Math.Max(0, picked.Count - pinnedCount);
            int restCount = Math.Max(1, live.Count - pinnedCount);
            _announceCursor = (_announceCursor + usedRest) % restCount;

            TxtAnnounce.Inlines.Clear();
            if (picked.Count == 0)
            {
                TxtAnnounce.Inlines.Add(new Run("暂无通知"));
            }
            else
            {
                for (int i = 0; i < picked.Count; i++)
                {
                    var n = picked[i];
                    if (i > 0) TxtAnnounce.Inlines.Add(new Run(sep));
                    string title = (n.Title ?? "").Trim();
                    string body = MarqueeRoller.Flatten(n.Content);
                    if (title.Length > 0) TxtAnnounce.Inlines.Add(new Run(title + "：") { FontWeight = FontWeights.Bold });
                    TxtAnnounce.Inlines.Add(new Run(body));
                }
                int more = live.Count - picked.Count;
                if (more > 0) TxtAnnounce.Inlines.Add(new Run("　◆　另有 " + more + " 条 · 下轮继续"));
            }

            TxtAnnounce.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double textW = TxtAnnounce.DesiredSize.Width;
            CenterAnnounceText();
            var tt = TxtAnnounce.RenderTransform as TranslateTransform;
            if (tt == null) { tt = new TranslateTransform(); TxtAnnounce.RenderTransform = tt; }
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.X = 0;

            if (textW <= hostW)
            {
                _announceTargetX = 0;
                _announceDuration = 0;
                StartAnnounceIdleTimer(6, gen);
                return;
            }

            double speed = Math.Max(40, st.NotificationLayout?.MarqueeSpeed ?? 120) * 0.8;
            double dur = Math.Max(8, (textW + hostW) / speed);
            var anim = new DoubleAnimation(hostW, -textW - 32, TimeSpan.FromSeconds(dur));
            anim.Completed += (_, _) =>
            {
                if (gen == _announceGen && LeanNow) BuildAnnounceRound(keepCursor: true);
            };
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
            _announceTargetX = -textW - 32;
            _announceDuration = dur;
        }
        catch { }
    }

    private void StartAnnounceIdleTimer(double seconds, int gen)
    {
        _announceIdleTimer?.Stop();
        _announceIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _announceIdleTimer.Tick += (_, _) =>
        {
            if (gen != _announceGen || !LeanNow) return;
            _announceIdleTimer?.Stop();
            BuildAnnounceRound(keepCursor: true);
        };
        _announceIdleTimer.Start();
    }

    private double MeasureAnnounceText(string s)
    {
        var probe = new TextBlock
        {
            Text = s,
            FontFamily = TxtAnnounce.FontFamily,
            FontSize = TxtAnnounce.FontSize,
            FontWeight = TxtAnnounce.FontWeight,
            TextWrapping = TextWrapping.NoWrap,
        };
        probe.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private double MeasureAnnounceNotice(Notification n)
    {
        string title = (n.Title ?? "").Trim();
        string body = MarqueeRoller.Flatten(n.Content);
        return MeasureAnnounceText(title.Length == 0 ? body
            : body.Length == 0 ? title : title + "：" + body);
    }

    private void AnnounceHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!LeanNow) return;
        RestartAnnounceSameRound();
    }

    /// <summary>通知台账变了：不打断正在滚的一轮，下一轮重建队列。</summary>
    private void OnNotificationChangedForAnnounce()
    {
        _announceDirty = true;
    }

    /// <summary>
    /// 展示态把浮窗通知条收起来（顶栏已经在播同一句话），退出时按原样放回。
    /// <para>★ 只 Hide / Show 窗口，绝不动 <c>AutoShowNotification</c> 那套设置 ——
    /// 用户的开关是用户的选择，这里只是「这一态暂时不需要它」。</para>
    /// </summary>
    private void ParkNotificationForLean(bool lean)
    {
        if (_notifWin == null) { _notifParkedForLean = false; return; }
        if (lean)
        {
            if (_notOn && _notifWin.IsVisible)
            {
                _notifWin.Hide();
                _notifParkedForLean = true;
            }
        }
        else if (_notifParkedForLean)
        {
            _notifParkedForLean = false;
            if (_notOn && _notifWin != null) { try { _notifWin.Show(); } catch { } }
        }
    }

    private bool _notifParkedForLean;
    private bool _leanHeaderOn;

    /// <summary>
    /// r250：按当前状态重算「收窄外壳」。三处调用：进出贴桌面、进出编辑态、设置窗保存。
    /// <para>收窄态 = 贴桌面 且 不在编辑态 且 设置允许。编辑态一定恢复完整外壳，
    /// 否则老师浮起来却点不到导航、改不了设置 —— 等于白浮。</para>
    /// </summary>
    internal void RefreshDeskPinChrome()
    {
        try
        {
            // r269：顶栏身份名 + 「只留卡片」跟收窄态同一批重算，三处入口自然全覆盖。
            ApplyDeskPinHeader(_deskPin?.IsActive == true);
            ApplyDeskPinLean(_deskPin?.IsActive == true);

            if (TitleBar == null || NavRail == null || SubNavStrip == null || StatusBarHost == null) return;

            bool want = _deskPin?.IsActive == true
                        && _deskPin.IsEditing == false
                        && (ShouldCollapseOnDeskPin(BoardSyncService.IsClassroomMachine, Store.LoadSettings())
                            || DeskPinShellIsTight());   // r268（B）：空间不够时也自动收窄

            if (want && _focusMode) SetFocusMode(false);
            if (want != _chromeCollapsed)
            {
                ApplyCompactChrome(want);
                _chromeCollapsed = want;
                // ★ 列宽：Pixel 锁定的列只会"太窄时降级"，不会"变宽时铺满"，
                //   侧栏窄掉 48px 若不放开就留一条空白。这里临时按比例，退出即恢复。
                WorkbenchRoot?.SetRelaxBases(want);
            }
            UpdateDeskPinActionButton();
        }
        catch { }
    }

    /// <summary>
    /// r250：收窄 / 还原外壳。
    /// <para>r256 改口径（用户要求）：顶栏 52→36 且**只剩标题一条** —— 窗控按钮组和「教师 / 班级 /
    /// 开学日期 / 开机自启 / 当前模式」那组整组收起。这样悬浮通知条底色透明时，顶栏可以当它的背景，
    /// 后面不会再露出任何按钮。侧栏 104→56（只剩图标）、底栏 16~36→24、二级条整条收起照旧。</para>
    /// <para>★ 控件回到完整外壳（退出贴桌面或浮起编辑）就能用，不需要搬去设置页另做一份。</para>
    /// <para>★ 每个被藏控件的原始可见性都记在 <see cref="_chromeHides"/> 里逐条还原：
    /// 有的控件本来就是 Collapsed（如「我的课表」只在教师模式出现），一律写回 Visible 会把它们弄出来。</para>
    /// </summary>
    private void ApplyCompactChrome(bool on)
    {
        if (on)
        {
            _chromePreTitleMinH = TitleBar.MinHeight;
            _chromePreNavMinW = NavRail.MinWidth;
            _chromePreStatusPad = StatusBarHost.Padding;
            _chromePreStatusFont = TxtStatus.FontSize;
            _chromePreStatusWrap = TxtStatus.TextWrapping;

            // 顶栏：收窄 + 只剩一条（r270：36 → 40，这条带子现在要装「公告」跑马灯，
            // 40 高才能让封顶后的字号到 22 号，150% 大屏上看得清；多出的 4 DIP 从页头让）。
            // ★ r256：两组整组收起才是「干净的一条顶」—— 只逐项藏几个控件的话，窗控按钮和
            //   教师 / 班级下拉还会留在顶栏右端，透明通知条一压上去就会露出来。
            TitleBar.MinHeight = 40;
            HideForCompact(TitleBarCaptionButtons);
            HideForCompact(TitleBarContextPanel);
            if (MoreMenuPopup != null) MoreMenuPopup.IsOpen = false;
            BtnMinimize.Height = 40;
            BtnMaximize.Height = 40;
            BtnClose.Height = 40;
            HideForCompact(BtnMySchedule);
            HideForCompact(BtnShowClassCombo);
            HideForCompact(TxtCurrentMode);
            // 状态栏右侧的本班提示在贴桌面收窄态一并藏起，避免和状态文字 / 浮动按钮挤在一起。
            HideForCompact(TxtClassBinding);
            // r259：编辑态提示同样只在完整外壳下有意义（收窄态本来就不在编辑）
            HideForCompact(TxtEditHint);
            HideForCompact(LblSemester);
            HideForCompact(DpSemester);
            HideForCompact(ChkAutoStartTitle);

            // 侧栏：r331 默认 56px 图标窄栏；收窄态强制收起（只剩图标）、隐藏底部提示
            NavRail.MinWidth = NavRailCollapsedWidth;
            _navExpanded = false;
            if (NavItemsHost != null) NavItemsHost.Margin = new Thickness(8, 10, 8, 8);
            if (NavFooterHost != null) NavFooterHost.Visibility = Visibility.Collapsed;
            SetNavLabels(false);

            // 二级条：整条收起（工作台页它只有一句提示，却占 62px）
            SubNavStrip.Visibility = Visibility.Collapsed;

            // 底栏：压到 26（按钮 20 + 上下各 3 的呼吸，贴着边太局促）
            // ★ 右边留 152：右下角那枚浮动按钮是 48 高、离边 12，会压住底栏右端，
            //   状态文字不避开就会被它盖住半句。
            StatusBarHost.Padding = new Thickness(10, 3, 152, 3);
            TxtStatus.FontSize = 12;
            TxtStatus.TextWrapping = TextWrapping.NoWrap;
        }
        else
        {
            TitleBar.MinHeight = _chromePreTitleMinH;
            BtnMinimize.ClearValue(FrameworkElement.HeightProperty);
            BtnMaximize.ClearValue(FrameworkElement.HeightProperty);
            BtnClose.ClearValue(FrameworkElement.HeightProperty);
            foreach (var kv in _chromeHides) kv.Key.Visibility = kv.Value;
            _chromeHides.Clear();

            NavRail.MinWidth = _chromePreNavMinW;
            _navExpanded = false;
            if (NavItemsHost != null) NavItemsHost.Margin = new Thickness(8, 10, 8, 8);
            if (NavFooterHost != null) NavFooterHost.Visibility = Visibility.Visible;
            SetNavLabels(false);

            SubNavStrip.Visibility = Visibility.Visible;

            StatusBarHost.Padding = _chromePreStatusPad;
            TxtStatus.FontSize = _chromePreStatusFont;
            TxtStatus.TextWrapping = _chromePreStatusWrap;
        }
    }

    /// <summary>r250：藏起顶栏某件控件，同时把它原来的可见性记下来（还原时逐条还回去）。</summary>
    private void HideForCompact(FrameworkElement? el)
    {
        if (el == null) return;
        if (!_chromeHides.ContainsKey(el)) _chromeHides[el] = el.Visibility;
        el.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// r331：侧栏展开 / 收起（常驻布局栏，不悬浮）。
    /// 收起 = 56px 图标窄栏（只剩图标、文字隐藏）；展开 = 152px 完整导航（图标 + 文字，纸页向右推挤）。
    /// 收窄外壳 / 专注模式下恒为收起态。
    /// </summary>
    private void SetNavLabels(bool visible)
    {
        bool show = visible && !_chromeCollapsed && !_focusMode;
        _navExpanded = show;
        if (NavRail != null)
        {
            NavRail.MinWidth = NavRailCollapsedWidth;
            NavRail.Width = show ? NavRailExpandedWidth : NavRailCollapsedWidth;
        }
        if (NavItemsHost != null) NavItemsHost.Margin = new Thickness(8, 10, 8, 8);
        foreach (var name in NavButtonNames)
        {
            if (FindName(name) is not System.Windows.Controls.Button b) continue;
            if (b.Content is System.Windows.Controls.Panel panel)
                foreach (var child in panel.Children)
                    if (child is System.Windows.Controls.TextBlock tb)
                    {
                        tb.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                        tb.Margin = new Thickness(8, 0, 0, 0);
                    }
            b.Width = show ? NavRailExpandedWidth - 16 : 40;
            b.Padding = show ? new Thickness(12, 0, 0, 0) : new Thickness(0);
            b.HorizontalContentAlignment = show
                ? System.Windows.HorizontalAlignment.Left
                : System.Windows.HorizontalAlignment.Center;
        }
        UpdateNavToggleUi();
    }

    // =====================================================================
    // r331：侧栏展开 / 收起（只由顶栏图标 BtnNavToggle 控制）
    // =====================================================================
    private void UpdateNavToggleUi()
    {
        if (BtnNavToggle == null) return;
        bool open = _navExpanded;
        BtnNavToggle.ToolTip = open ? "收起侧栏" : "展开侧栏";
        BtnNavToggle.Background = open
            ? (TryFindResource("PrimarySoftBrush") as Brush ?? System.Windows.Media.Brushes.Transparent)
            : System.Windows.Media.Brushes.Transparent;
    }

    private void BtnNavToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_chromeCollapsed || _focusMode) return;
        SetNavExpanded(!_navExpanded);
    }

    private void SetNavExpanded(bool on)
    {
        if (on && (_chromeCollapsed || _focusMode)) return;
        SetNavLabels(on);
    }

    // =====================================================================
    // r3xx（B）：「⋯」更多菜单
    // =====================================================================
    private void BtnMore_Click(object sender, RoutedEventArgs e)
    {
        if (MoreMenuPopup == null) return;
        if (MoreMenuPopup.IsOpen)
        {
            MoreMenuPopup.IsOpen = false;
            return;
        }
        LoadTitleBarSettings();
        MoreMenuPopup.IsOpen = true;
    }

    // =====================================================================
    // r3xx（D）：座位页专注 / 展示模式（收起顶栏、侧栏、底栏；纸页铺满窗口）
    // =====================================================================
    internal bool DiagFocusMode => _focusMode;
    internal bool DiagFocusChromeHidden
        => _focusMode
           && TitleBarHost?.Visibility == Visibility.Collapsed
           && NavRail?.Visibility == Visibility.Collapsed
           && StatusBarHost?.Visibility == Visibility.Collapsed;
    internal bool DiagFocusChromeRestored
        => !_focusMode
           && TitleBarHost?.Visibility == Visibility.Visible
           && NavRail?.Visibility == Visibility.Visible
           && StatusBarHost?.Visibility == Visibility.Visible;

    internal void ToggleFocusMode() => SetFocusMode(!_focusMode);

    internal void SetFocusMode(bool on)
    {
        if (on && (MainTabs?.SelectedIndex != 15 || _chromeCollapsed))
        {
            on = false;
            if (!_focusMode) return;
        }
        if (_focusMode == on)
        {
            (SeatPageHost?.Content as SeatPage)?.SetFocusChrome(on);
            return;
        }
        _focusMode = on;
        if (on)
        {
            if (MoreMenuPopup != null) MoreMenuPopup.IsOpen = false;
            SetNavLabels(false);
            _focusPrePaperMargin = PaperHostGrid.Margin;
            _focusPrePaperBg = PaperSurface.Background;
            TitleBarHost.Visibility = Visibility.Collapsed;
            NavRail.Visibility = Visibility.Collapsed;
            StatusBarHost.Visibility = Visibility.Collapsed;
            SubNavStrip.Visibility = Visibility.Collapsed;
            PaperHostGrid.Margin = new Thickness(0, 8, 12, 10);
            PaperSurface.Background = System.Windows.Media.Brushes.Transparent;
            if (MainTabs != null) MainTabs.Margin = new Thickness(0);
        }
        else
        {
            TitleBarHost.Visibility = Visibility.Visible;
            NavRail.Visibility = Visibility.Visible;
            StatusBarHost.Visibility = Visibility.Visible;
            PaperHostGrid.Margin = _focusPrePaperMargin;
            if (_focusPrePaperBg != null) PaperSurface.Background = _focusPrePaperBg;
            if (MainTabs != null) MainTabs.Margin = new Thickness(10);
            ApplySubNavHighlight(GroupOfTab(MainTabs?.SelectedIndex ?? 15));
        }
        (SeatPageHost?.Content as SeatPage)?.SetFocusChrome(on);
        TxtStatus.Text = on ? "专注 / 展示模式：按 Esc 或 F11 退出" : "已退出专注模式";
    }

    private void Window_FocusPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        try
        {
            if (e.Key == System.Windows.Input.Key.F11 && MainTabs?.SelectedIndex == 15 && !_chromeCollapsed)
            {
                ToggleFocusMode();
                e.Handled = true;
                return;
            }
            if (e.Key == System.Windows.Input.Key.Escape && _focusMode)
            {
                SetFocusMode(false);
                e.Handled = true;
            }
        }
        catch { }
    }

    internal void DiagSetFocusMode(bool on) => SetFocusMode(on);

    /// <summary>r331：侧栏是否展开（兼容旧诊断名 DiagNavOverlayOpen）。</summary>
    internal bool DiagNavOverlayOpen => _navExpanded;
    internal bool DiagNavToggleOpen => _navExpanded;
    internal bool DiagNavExpanded => _navExpanded;
    internal double DiagNavRailWidth => NavRail?.Width ?? 0;
    internal int DiagSelectedTab => MainTabs?.SelectedIndex ?? -1;
    internal void DiagShowNavOverlay() => SetNavExpanded(true);
    internal void DiagNavToggleClick() => BtnNavToggle_Click(BtnNavToggle, new RoutedEventArgs());
    internal void DiagClickRailNav(string tag)
    {
        foreach (var name in NavButtonNames)
            if (FindName(name) is Button b && (b.Tag as string) == tag)
            {
                NavGroup_Click(b, new RoutedEventArgs());
                return;
            }
    }
    internal void DiagClickOverlayNav(int group)
    {
        ApplyNavGroup(group, true);
        if (group == 0) RefreshTodayPage();
    }
    internal int DiagNavOverlayItemCount => NavButtonNames.Length;
    internal bool DiagNavOverlayLabelsAllVisible
    {
        get
        {
            if (!_navExpanded) return false;
            foreach (var name in NavButtonNames)
            {
                if (FindName(name) is not Button b || b.Visibility != Visibility.Visible) continue;
                if (b.Content is not System.Windows.Controls.Panel p) return false;
                bool hasText = false;
                foreach (var ch in p.Children)
                    if (ch is System.Windows.Controls.TextBlock tb)
                    {
                        if (tb.Visibility != Visibility.Visible || string.IsNullOrWhiteSpace(tb.Text)) return false;
                        hasText = true;
                    }
                if (!hasText) return false;
            }
            return true;
        }
    }
    internal bool DiagNavOverlayActiveGroupOk
    {
        get
        {
            int g = GroupOfTab(MainTabs?.SelectedIndex ?? 0);
            var buttons = new[] { NavBtnToday, NavBtnWeek, NavBtnSeat, NavBtnGrades, NavBtnContent, NavBtnMessage, NavBtnAppearance, NavBtnSetting };
            if (g < 0 || g >= buttons.Length) return false;
            var b = buttons[g];
            return b != null && !ReferenceEquals(b.Background, Brushes.Transparent)
                   && (b.FontWeight == FontWeights.Medium || b.FontWeight == FontWeights.SemiBold);
        }
    }
    internal bool DiagMoreMenuContains(string name)
    {
        if (MoreMenuPopup?.Child is not DependencyObject root) return false;
        if (FindName(name) is not DependencyObject target) return false;
        for (DependencyObject? cur = target; cur != null; cur = LogicalTreeHelper.GetParent(cur))
            if (ReferenceEquals(cur, root)) return true;
        return false;
    }
    internal bool DiagMoreMenuOpen => MoreMenuPopup?.IsOpen == true;
    internal double DiagPaperOpacityState => PaperSurface?.Background == null ? 0 : 1;
    internal void DiagEnterSeat() { if (MainTabs != null) MainTabs.SelectedIndex = 15; EnsureSeatPage(); }
    /// <summary>r337：诊断 / 截图 —— 进入座位页并切点评模式的指定页签（cards / scores / students）。</summary>
    internal void DiagOpenSeatReviewTab(string tab)
    {
        DiagEnterSeat();
        if (SeatPageHost?.Content is SeatPage sp) sp.DiagEnterReview(tab);
    }
    /// <summary>r337：截图「显示设置 · 课堂浮层」时滚到该段。</summary>
    internal void DiagScrollToOverlaySettings()
    {
        try { ChkOverlayHotkey?.BringIntoView(); } catch { }
    }

    // ---------- r258：贴桌面「操作坞」——右下角那一整套东西整体可拖动 ----------

    /// <summary>默认锚点：离右/下各 12（留出系统边缘手势区，又是触屏够得到的角）。</summary>
    private const double DockDefaultOffset = 12;

    /// <summary>拖动时至少留 8：和既有判据「离屏幕边缘 ≥ 8」同一个口径，拖不出屏幕外。</summary>
    private const double DockMinOffset = 8;

    private bool _dockDragging;
    private bool _dockDragMoved;
    /// <summary>拖完松手的时刻：系统还会补一次 Click，必须吞掉。
    /// <para>★ 用时刻而不是布尔标记：拖到窗口外松手时 Click 可能根本不来，
    /// 布尔标记就会一直挂着，把下一次真正的点击也吃掉（用户表现为「要点两下」）。</para></summary>
    private long _dockDragEndTick = -100000;
    private const int DockClickSwallowMs = 400;

    /// <summary>拖动死区（DIP）。触摸屏上手指的抖动实测常在 6px 以上，取 12 才分得清「点」和「拖」。</summary>
    private const double DockDragSlop = 12;
    private System.Windows.Point _dockDragStart;
    private double _dockGrabRight, _dockGrabBottom;
    private double? _dockOverrideRight, _dockOverrideBottom;

    private static bool DockOffsetValid(double? v) => v is double d && double.IsFinite(d) && d >= 0;

    /// <summary>
    /// 当前锚点（离窗口右 / 下边缘的 DIP）。
    /// <para>★ 拖动中是 <c>_dockOverride*</c>，平时是设置里存的值，都没存过就是默认 12。</para>
    /// </summary>
    private (double R, double B) DockAnchor()
    {
        var s = Store.LoadSettings();
        double r = _dockOverrideRight
                   ?? (DockOffsetValid(s.DeskPinDockRight) ? s.DeskPinDockRight!.Value : DockDefaultOffset);
        double b = _dockOverrideBottom
                   ?? (DockOffsetValid(s.DeskPinDockBottom) ? s.DeskPinDockBottom!.Value : DockDefaultOffset);
        return (r, b);
    }

    private static double ClampDock(double v, double extent)
    {
        double max = extent > 160 ? extent - 80 : DockMinOffset;
        if (max < DockMinOffset) max = DockMinOffset;
        return Math.Max(DockMinOffset, Math.Min(v, max));
    }

    /// <summary>
    /// 把「操作坞」的四个成员摆到同一锚点：
    /// 铅笔/挂锁按钮、套在它外面的长按进度环、按钮上方的解锁确认条、编辑态的「锁定并沉回」胶囊。
    /// <para>★ 为什么必须一起动：用户拖动的是「这里有个按钮」这件事，环和确认条是它的附件；
    /// 只挪按钮会留下一个孤零零转圈的空环，看着像坏了。</para>
    /// </summary>
    private void ApplyDockLayout()
    {
        // ★ 优先用显式 Width/Height：FitToWorkArea 在构造里按屏幕工作区收小窗口后，
        //   还没 Show 过的窗口 ActualWidth 仍是 XAML 旧值；拿旧值夹锚点会把坞摆到屏幕外。
        double w = double.IsFinite(Width) && Width > 0 ? Width : (ActualWidth > 0 ? ActualWidth : 1180);
        double h = double.IsFinite(Height) && Height > 0 ? Height : (ActualHeight > 0 ? ActualHeight : 900);
        var (r0, b0) = DockAnchor();
        double r = ClampDock(r0, w), b = ClampDock(b0, h);

        if (BtnDeskPinAction != null) BtnDeskPinAction.Margin = new Thickness(0, 0, r, b);
        // 环比按钮大 18（66 vs 48）：各退 9 才同心
        if (DeskPinHoldRingHost != null)
            DeskPinHoldRingHost.Margin = new Thickness(0, 0, Math.Max(0, r - 9), Math.Max(0, b - 9));
        // 确认条挂在按钮正上方，留 8 的间隙
        if (DeskPinConfirm != null) DeskPinConfirm.Margin = new Thickness(0, 0, r, b + 56);
        // 编辑态胶囊在同一个角，但抬高 34 让开底栏那行「本班信息：X（本机锁定）」
        if (BtnEditLock != null) BtnEditLock.Margin = new Thickness(0, 0, r, b + 34);
    }

    private void MoveDock(double right, double bottom)
    {
        double w = double.IsFinite(Width) && Width > 0 ? Width : (ActualWidth > 0 ? ActualWidth : 1180);
        double h = double.IsFinite(Height) && Height > 0 ? Height : (ActualHeight > 0 ? ActualHeight : 900);
        _dockOverrideRight = ClampDock(right, w);
        _dockOverrideBottom = ClampDock(bottom, h);
        ApplyDockLayout();
    }

    /// <summary>松手才落盘：拖动过程中每帧写 settings.json 会把盘写穿。</summary>
    private void PersistDockAnchor()
    {
        var (r, b) = DockAnchor();
        double w = ActualWidth > 0 ? ActualWidth : 1180;
        double h = ActualHeight > 0 ? ActualHeight : 900;
        r = ClampDock(r, w); b = ClampDock(b, h);
        _dockOverrideRight = r;
        _dockOverrideBottom = b;
        ApplyDockLayout();

        var s = Store.LoadSettings();
        bool same = Math.Abs((s.DeskPinDockRight ?? DockDefaultOffset) - r) < 0.5
                    && Math.Abs((s.DeskPinDockBottom ?? DockDefaultOffset) - b) < 0.5;
        if (same) return;
        s.DeskPinDockRight = r;
        s.DeskPinDockBottom = b;
        Store.SaveSettings(s);
    }

    /// <summary>
    /// 按下：只记起点，<b>完全不碰鼠标捕获</b>。
    /// <para>★ 为什么一点都不碰：按钮类（<c>ButtonBase</c>）自己会在按下时捕获鼠标，
    /// 我们再 <c>CaptureMouse()/ReleaseMouseCapture()</c> 插一手，就会改写它判定「这次算不算点击」
    /// 的依据 —— 表现就是「看得见、点下去没反应」，而且 <c>RaiseEvent(Click)</c> 式的诊断查不出来。</para>
    /// <para>★ 不捕获也能拖：按下后鼠标本来就被按钮捕获着，移动事件照样会送到这里。</para>
    /// </summary>
    private void Dock_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_deskPin?.IsActive != true) return;          // 只有贴桌面态的坞才拖得动
        if (sender is not FrameworkElement) return;
        var (r, b) = DockAnchor();
        _dockDragging = true;
        _dockDragMoved = false;
        _dockDragStart = e.GetPosition(this);
        _dockGrabRight = r;
        _dockGrabBottom = b;
    }

    private void Dock_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dockDragging) return;
        // 松手事件在窗口外丢了（换焦点 / 拖到别的屏）：别把跟踪状态挂在那儿
        if (e.LeftButton != MouseButtonState.Pressed) { _dockDragging = false; return; }
        var cur = e.GetPosition(this);
        double dx = cur.X - _dockDragStart.X;
        double dy = cur.Y - _dockDragStart.Y;
        // 死区 12：手指按住时的抖动（实测 6px 以内很常见）不能算拖，
        // 否则「点一下」会被当成拖动，Click 被吞掉 —— 用户看到的就是「点了没反应」。
        if (!_dockDragMoved && Math.Abs(dx) + Math.Abs(dy) < DockDragSlop) return;
        if (!_dockDragMoved)
        {
            _dockDragMoved = true;
            EndHoldRing();          // 一旦开始拖，这次按下就不是「长按解锁」
            HideDeskPinConfirm();
        }
        MoveDock(_dockGrabRight - dx, _dockGrabBottom - dy);
    }

    private void Dock_PreviewMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_dockDragging) return;
        bool moved = _dockDragMoved;
        if (!moved)
        {
            // ★ 没拖动：只把跟踪状态收掉。捕获（按钮自己那把）和 Click 一律不碰。
            _dockDragging = false;
            return;
        }
        EndDockDrag(sender as FrameworkElement, persist: true);
        _dockDragEndTick = Environment.TickCount64;
    }

    private void EndDockDrag(FrameworkElement? fe, bool persist)
    {
        _dockDragging = false;
        _dockDragMoved = false;
        if (persist) PersistDockAnchor();
        else ApplyDockLayout();
    }

    private void Dock_LostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 拖到窗口外松手 / 被别的窗抢走捕获：按「已经停在这里」收尾，别留个半吊子状态
        if (_dockDragging) EndDockDrag(sender as FrameworkElement, persist: true);
    }

    /// <summary>诊断用：当前锚点（离右/下边缘）。</summary>
    internal (double R, double B) DiagDockAnchor => DockAnchor();
    /// <summary>诊断用：不写盘地挪一次坞（验证环 / 确认条 / 胶囊是否跟着走）。</summary>
    internal void DiagMoveDock(double right, double bottom) => MoveDock(right, bottom);
    /// <summary>诊断用：恢复默认 12/12（不写盘）。</summary>
    internal void DiagResetDock()
    {
        _dockOverrideRight = _dockOverrideBottom = null;
        ApplyDockLayout();
    }

    // ---------- r250c：贴桌面态右下角那枚浮动按钮 ----------

    private DispatcherTimer? _confirmTimer;

    private const string IconPencil = "M2.2 9.8 L2.2 8.2 L8 2.4 L9.6 4 L3.8 9.8 Z M7.2 3.2 L8.8 4.8";
    /// <summary>开着的挂锁：右边那条锁梁停在锁体上方 —— "能解开"的语义，别用闭合的锁（那像状态灯）。</summary>
    private const string IconLockOpen = "M3 6.4 H9.6 V10.6 H3 Z M4.6 6.4 V4.4 A1.9 1.9 0 0 1 8.4 4.4 V5.2";

    /// <summary>
    /// r250c：右下角浮动按钮 —— 未锁定 = 铅笔，锁定 = 开着的挂锁。
    /// <para>★ 为什么锁定态不直接解锁：触屏上「长按」会把系统右键手势一起引出来
    /// （实测按住根本不解锁），而单点直接解锁又等于不设防。所以改成
    /// 「点一下 → 弹确认条 → 再点解锁」，每一步都是普通按钮点击，触屏上一定可用。</para>
    /// <para>★ 只放图标（用户拍板）：48×48 刚好是触屏最小命中区，加文字就得拉长成胶囊。</para>
    /// </summary>
    private void UpdateDeskPinActionButton()
    {
        if (BtnDeskPinAction == null) return;
        ApplyDockLayout();      // r258：锚点可能在设置页 / 上次拖动里变过
        bool show = _chromeCollapsed;
        BtnDeskPinAction.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        bool locked = _locked;
        BtnDeskPinAction.Tag = locked ? "locked" : null;
        if (IcoDeskPinAction != null)
        {
            IcoDeskPinAction.Data = Geometry.Parse(locked ? IconLockOpen : IconPencil);
            IcoDeskPinAction.Stroke = locked
                ? System.Windows.Media.Brushes.White
                : (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        }
        BtnDeskPinAction.ToolTip = !locked
            ? "进入编辑（同 Ctrl+Alt+E）· 按住可拖到别处"
            : HoldMode ? "已锁定：按住约 1 秒解锁（进度环转满）· 按住可拖到别处"
                       : "已锁定：点这里可解锁并进入编辑 · 按住可拖到别处";

        // 确认条只在「收窄 + 锁定」时有意义；其它状态一律收起
        if (!show || !locked) HideDeskPinConfirm();

        // 锁定提示条：收窄态让位给右下角按钮，文案也换口径
        // —— 贴桌面时按 Ctrl+L 是没反应的，别让老师白按。
        if (LockHintBox != null)
            LockHintBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (TxtLockHint != null)
            TxtLockHint.Text = show
                ? "展示模式已锁定　·　点右下角按钮解锁"
                : "展示模式已锁定　·　按 Ctrl+L 解锁";
    }

    /// <summary>
    /// 点浮动按钮：未锁定就直接浮起编辑；锁定态按当前解锁方式处理。
    /// <list type="bullet">
    /// <item>长按模式：单击不动作（进度环已经在按下时启动，松手会自己回退），
    ///       这里只负责把「长按完成后系统补发的这一次 Click」吞掉 —— 否则刚解锁就被它切回沉底。</item>
    /// <item>确认条模式：弹确认条。</item>
    /// </list>
    /// </summary>
    private void BtnDeskPinAction_Click(object sender, RoutedEventArgs e)
    {
        if (_deskPin?.IsActive != true) return;
        if (Environment.TickCount64 - _dockDragEndTick < DockClickSwallowMs) return;   // r258：拖动松手补的那次 Click
        if (_holdJustCompleted) { _holdJustCompleted = false; return; }
        if (!_locked)
        {
            if (_deskPin.IsEditing) _deskPin.LeaveEdit();
            else _deskPin.EnterEdit();
            return;
        }
        if (HoldMode) return;              // 长按模式：锁定时单击不做事
        ShowDeskPinConfirm();
    }

    /// <summary>确认条里的「解锁」：解锁 + 直接浮起编辑（老师一次动作到位）。</summary>
    private void BtnDeskPinConfirmUnlock_Click(object sender, RoutedEventArgs e)
    {
        HideDeskPinConfirm();
        if (!_locked) return;
        ToggleLock();                    // 解锁
        _deskPin?.EnterEdit();           // 直接浮起，不用再点第二下
    }

    private void BtnDeskPinConfirmCancel_Click(object sender, RoutedEventArgs e) => HideDeskPinConfirm();

    private void ShowDeskPinConfirm()
    {
        if (DeskPinConfirm == null) return;
        // 长按模式下确认条整个停用（用户拍板二选一），别让人从别的入口把它叫出来
        if (HoldMode) return;
        DeskPinConfirm.Visibility = Visibility.Visible;
        // 6 秒没人理就自己收起来，免得确认条一直挂在画面上（学生也看不懂它）
        _confirmTimer?.Stop();
        _confirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _confirmTimer.Tick += (_, _) => HideDeskPinConfirm();
        _confirmTimer.Start();
    }

    private void HideDeskPinConfirm()
    {
        _confirmTimer?.Stop();
        _confirmTimer = null;
        if (DeskPinConfirm != null) DeskPinConfirm.Visibility = Visibility.Collapsed;
    }

    /// <summary>诊断 / 截图用：确认条是否正在显示。</summary>
    internal bool DiagConfirmVisible => DeskPinConfirm?.Visibility == Visibility.Visible;

    /// <summary>诊断用：直接弹出确认条（等价于点一下浮动按钮）。</summary>
    internal void DiagShowConfirm() => ShowDeskPinConfirm();
    internal void DiagHideConfirm() => HideDeskPinConfirm();

    // ---------- r250f：长按解锁（按钮外圈转进度环）----------

    /// <summary>按住多久算解锁成功。1.1 秒：比「误触一下」明显长，又不用老师憋着。</summary>
    private static readonly TimeSpan HoldDuration = TimeSpan.FromMilliseconds(1100);

    private DispatcherTimer? _holdTimer;
    private System.Diagnostics.Stopwatch? _holdWatch;
    private bool _holdJustCompleted;      // 长按完成后吞掉系统补发的 Click

    /// <summary>诊断用覆盖值：不写盘也能在两种解锁方式之间切（探针要各验一遍）。</summary>
    private bool? _diagUnlockMode;

    /// <summary>当前是否「长按解锁」模式。空/脏值一律当长按（用户拍板的默认）。</summary>
    private bool HoldMode => _diagUnlockMode
        ?? !string.Equals(Store.LoadSettings().DeskPinUnlockMode, "confirm", StringComparison.OrdinalIgnoreCase);

    /// <summary>按下时启动进度环。只在「锁定 + 收窄 + 没在编辑」时启动。</summary>
    private void BeginHoldRing()
    {
        if (!HoldMode || !_locked || !_chromeCollapsed) return;
        if (_deskPin?.IsActive != true) return;
        if (DeskPinHoldRingHost == null) return;

        DeskPinHoldRingHost.Visibility = Visibility.Visible;
        SetHoldRingFraction(0);
        _holdJustCompleted = false;

        _holdWatch = System.Diagnostics.Stopwatch.StartNew();
        _holdTimer ??= new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        if (_holdTimer.Tag == null)
        {
            _holdTimer.Tag = true;
            _holdTimer.Tick += OnHoldTick;
        }
        _holdTimer.Start();
    }

    private void OnHoldTick(object? sender, EventArgs e)
    {
        if (_holdWatch == null) { EndHoldRing(); return; }
        double t = _holdWatch.Elapsed.TotalMilliseconds / HoldDuration.TotalMilliseconds;
        if (t >= 1)
        {
            SetHoldRingFraction(1);
            CompleteHold();
            return;
        }
        SetHoldRingFraction(t);
    }

    /// <summary>进度环转满了：解锁 + 直接浮起编辑，一次动作到位。</summary>
    private void CompleteHold()
    {
        EndHoldRing(hideRing: true);
        if (!_locked) return;
        _holdJustCompleted = true;        // 松手时系统还会补一次 Click，必须吞掉
        ToggleLock();
        _deskPin?.EnterEdit();
    }

    /// <summary>松手 / 滑出 / 状态变了：停表。没转满就把环退回去（当作「要按住」的提示）。</summary>
    private void EndHoldRing(bool hideRing = false)
    {
        _holdTimer?.Stop();
        _holdWatch = null;
        if (DeskPinHoldRingHost == null) return;
        if (hideRing || DeskPinHoldRingHost.Visibility != Visibility.Visible) { HideHoldRing(); return; }

        // 轻点：让环快速退回去，老师一眼就懂「这个要按住」
        double from = _holdFraction;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(180));
        anim.Completed += (_, _) => HideHoldRing();
        DeskPinHoldRingHost.BeginAnimation(OpacityProperty, anim);
    }

    private void HideHoldRing()
    {
        if (DeskPinHoldRingHost == null) return;
        DeskPinHoldRingHost.BeginAnimation(OpacityProperty, null);
        DeskPinHoldRingHost.Opacity = 1;
        DeskPinHoldRingHost.Visibility = Visibility.Collapsed;
        SetHoldRingFraction(0);
    }

    private double _holdFraction;

    /// <summary>环的直径与线宽 —— 必须和 XAML 里 Canvas/Ellipse 的 Width/Height、
    /// StrokeThickness 一致，否则圆弧会和底圈对不上（错半个像素都看得出来）。</summary>
    private const double RingSize = 66;
    private const double RingThickness = 3.5;

    /// <summary>把进度画成圆弧：从 12 点方向顺时针走 <paramref name="t"/> 圈。</summary>
    private void SetHoldRingFraction(double t)
    {
        _holdFraction = Math.Clamp(t, 0, 1);
        if (DeskPinHoldRing == null) return;
        DeskPinHoldRing.Data = t <= 0.0001 ? null : BuildRingArc(RingSize, RingThickness, _holdFraction);
    }

    /// <summary>
    /// 画 64×64 画布里的圆弧。端点用三角算，不用 ArcSegment 的 large-arc 判断 ——
    /// 满圈时起终点重合，ArcSegment 会画出空图形，所以到这里最多画到 359.9°。
    /// </summary>
    private static System.Windows.Media.Geometry BuildRingArc(double size, double thickness, double t)
    {
        double r = (size - thickness) / 2;
        double c = size / 2;
        double sweep = Math.Min(t, 0.9999) * 360.0;
        double endRad = (-90 + sweep) * Math.PI / 180;
        var start = new System.Windows.Point(c, c - r);
        var end = new System.Windows.Point(c + r * Math.Cos(endRad), c + r * Math.Sin(endRad));

        var fig = new System.Windows.Media.PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new System.Windows.Media.ArcSegment(
            end, new System.Windows.Size(r, r), 0,
            sweep > 180,
            System.Windows.Media.SweepDirection.Clockwise, true));
        var geo = new System.Windows.Media.PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    /// <summary>诊断：进度环是否在显示 / 当前比例。</summary>
    internal bool DiagRingVisible => DeskPinHoldRingHost?.Visibility == Visibility.Visible;
    internal double DiagRingFraction => _holdFraction;
    internal bool DiagHoldMode => HoldMode;
    internal void DiagBeginHold() => BeginHoldRing();

    /// <summary>诊断 / 截图用：直接把进度环定格在某个比例（不动锁定状态）。</summary>
    internal void DiagSetHoldRing(double fraction)
    {
        if (DeskPinHoldRingHost == null) return;
        DeskPinHoldRingHost.Visibility = Visibility.Visible;
        SetHoldRingFraction(fraction);
    }
    internal void DiagEndHold() => EndHoldRing();
    internal void DiagSetUnlockMode(string mode)
    {
        // 不写盘：只影响本次诊断（settings.json 是老师的真实配置，诊断不该改它）
        _diagUnlockMode = string.Equals(mode, "confirm", StringComparison.OrdinalIgnoreCase) ? false : true;
        UpdateDeskPinActionButton();
        // 切换方式要把另一套的残留清干净：环 ⟷ 条，不能两个都挂在屏幕上
        if (HoldMode) HideDeskPinConfirm();
        else HideHoldRing();
    }

    /// <summary>
    /// DIP → 物理像素的最小拖动尺寸。
    /// <para>★ 这段必须和 <see cref="MaximizeBoundsHook"/> 里写 ptMinTrackSize 的那一句同源：
    /// 之前钩子只改 ptMax* 就 <c>handled = true</c>，把 WPF 写 ptMinTrackSize 的那一步也吞了，
    /// 于是 XAML 里的 MinWidth/MinHeight 形同虚设，窗口能一路拖到只剩一条缝。</para>
    /// </summary>
    internal static (int W, int H) MinTrackPixels(double minWidthDip, double minHeightDip, double sx, double sy)
    {
        double w = double.IsFinite(minWidthDip) && minWidthDip > 0 ? minWidthDip : 1180;
        double h = double.IsFinite(minHeightDip) && minHeightDip > 0 ? minHeightDip : 700;
        return ((int)Math.Ceiling(w * (sx > 0 ? sx : 1)),
                (int)Math.Ceiling(h * (sy > 0 ? sy : 1)));
    }

    private IntPtr MaximizeBoundsHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // ① 用户拖到屏幕顶 / Snap 时系统问「最大化能占多大」——回答工作区
        if (msg == WM_GETMINMAXINFO)
        {
            try
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(mon, ref mi))
                {
                    RECT w = mi.rcWork, m = mi.rcMonitor;
                    mmi.ptMaxPosition.X = w.Left - m.Left;
                    mmi.ptMaxPosition.Y = w.Top - m.Top;
                    mmi.ptMaxSize.X = w.Right - w.Left;
                    mmi.ptMaxSize.Y = w.Bottom - w.Top;
                    // ★ 既然这里 handled=true，就得自己把「不允许拖得更小」也答上，
                    //   否则系统会按 0 处理 —— 这就是「控制面板没有最小尺寸」的根因。
                    var dpi = VisualTreeHelper.GetDpi(this);
                    var min = MinTrackPixels(MinWidth, MinHeight, dpi.DpiScaleX, dpi.DpiScaleY);
                    mmi.ptMinTrackSize.X = min.W;
                    mmi.ptMinTrackSize.Y = min.H;
                    Marshal.StructureToPtr(mmi, lParam, false);
                    handled = true;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        // ② 程序里设 WindowState=Maximized 走的是 WPF 自己算矩形 + SetWindowPos，
        //    根本不发 WM_GETMINMAXINFO —— 所以还得在 WINDOWPOSCHANGING 上拦一道。
        if (msg != WM_WINDOWPOSCHANGING) return IntPtr.Zero;
        if (_isFull || WindowState != WindowState.Maximized) return IntPtr.Zero;
        try
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((wp.flags & SWP_NOSIZE) != 0) return IntPtr.Zero;

            IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return IntPtr.Zero;

            int monW = mi.rcMonitor.Right - mi.rcMonitor.Left;
            int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            // 只认「系统这次要铺满整个显示器」的那一下；还原、拖动、改尺寸都别的尺寸，放过去
            if (wp.cx < monW - 1 || wp.cy < monH - 1) return IntPtr.Zero;

            wp.x = mi.rcWork.Left;
            wp.y = mi.rcWork.Top;
            wp.cx = mi.rcWork.Right - mi.rcWork.Left;
            wp.cy = mi.rcWork.Bottom - mi.rcWork.Top;
            Marshal.StructureToPtr(wp, lParam, false);
            // ★ 不要设 handled：WPF 之后还要读这个结构同步它自己的 Left/Top/Width/Height
        }
        catch { }
        return IntPtr.Zero;
    }
    /// <summary>
    /// r264：播报打断热键的消息入口（<c>WM_HOTKEY</c>）。
    /// <para>★ 全局热键只在「有播报在念 / 处于静音」时才注册（见 <see cref="SyncVoiceHotkeys"/>），
    /// 因为 <c>RegisterHotKey</c> 是全系统抢占，常驻会把别的软件的 Ctrl+M 一起吃掉。</para>
    /// </summary>
    private IntPtr VoiceHotkeyMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != VoiceHotkey.WM_HOTKEY) return IntPtr.Zero;
        if (!VoiceHotkey.Handle(wParam)) return IntPtr.Zero;

        handled = true;
        try
        {
            TxtStatus.Text = VoiceSpeaker.IsMuted
                ? "已静音：" + VoiceMute.Describe(VoiceSpeaker.MuteUntil) + "（内容仍会弹窗提示）"
                : "已停止语音播报";
        }
        catch { }
        return IntPtr.Zero;
    }

    /// <summary>
    /// r335 课堂浮层热键 <c>Ctrl+Alt+S</c> 的消息入口（<c>WM_HOTKEY</c>）。
    /// <para>开着 → 收起（还焦点回课件）；关着 → 打开上次停留的段（首次默认考勤）。
    /// 与播报热键共用主窗钩子但 id 独立，互不干扰。</para>
    /// </summary>
    private IntPtr ClassroomOverlayHotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != ClassroomOverlayHotkey.WM_HOTKEY) return IntPtr.Zero;
        if (!ClassroomOverlayHotkey.Handle(wParam)) return IntPtr.Zero;

        handled = true;
        try
        {
            ClassroomOverlayService.OnHotkey();
        }
        catch (Exception ex)
        {
            try { TxtStatus.Text = "课堂浮层热键处理失败：" + ex.Message; } catch { }
        }
        return IntPtr.Zero;
    }

    /// <summary>已经提示过「热键被占用」（只在第一次提示，别每句播报都刷一遍状态栏）。</summary>
    private bool _voiceHotkeyWarned;

    /// <summary>
    /// 按会话状态开 / 关全局热键：有播报或有静音才注册，念完立刻还键。
    /// <para>★ 注册失败必须说出来：否则老师按 Ctrl+M 没反应，会以为程序卡死了。
    /// 挂不上时窗口级 <c>KeyDown</c> 仍然是兜底（主窗有焦点时有效），托盘菜单永远可用。</para>
    /// </summary>
    private void SyncVoiceHotkeys()
    {
        try
        {
            bool want = VoiceSpeaker.Current != null || VoiceSpeaker.IsMuted;
            VoiceHotkey.Sync(want);
            if (want && (!VoiceHotkey.StopOk || !VoiceHotkey.MuteOk) && !_voiceHotkeyWarned)
            {
                _voiceHotkeyWarned = true;
                string who = !VoiceHotkey.StopOk ? "Ctrl+M" : "Ctrl+Shift+M";
                TxtStatus.Text = $"⚠ 全局热键 {who} 被别的软件占用，播报时请用托盘「停止播报」或屏幕上的停止按钮";
            }
        }
        catch { }
    }

    /// <summary>
    /// 手指输入要不要由 <see cref="DeskPinTouchRelay"/> 接管：贴桌面 + 非编辑态 + 窗口确实挂着穿透钩子。
    /// <para>★ 最后一条用钩子实际状态判（<see cref="FloatingHelper.IsClickThrough"/>），不读设置缓存：
    /// 设置里临时改了穿透、还没重进贴桌面时，缓存位是旧的，接管/不接管都会错。</para>
    /// </summary>
    private bool TouchRelayGate()
    {
        if (_deskPin == null || !_deskPin.IsActive || _deskPin.IsEditing) return false;
        try { return FloatingHelper.IsClickThrough(new WindowInteropHelper(this).Handle); }
        catch { return false; }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 触摸中继补挂：构造时 HwndSource 可能还没建好，这里再试一次（Attach 内部幂等）。
        // 日志范围比接管范围宽：贴桌面态就把指针/触摸消息全记下来，
        // 这样「只来了悬停没来按下」也能从日志里看出来，不会被误读成「什么都没发生」。
        DeskPinTouchRelay.Attach(this, TouchRelayGate, () => _deskPin.Interactive,
                                 () => _deskPin.IsActive);

        var settings = Store.LoadSettings();
        try
        {
            // ---------- 数据源分支（P2：二一排课主通道） ----------
            // ScheduleSource=="ErYi" 时优先从抓包缓存构建全校课表 + 今日调代课；
            // 失败 / 空缓存时回退到 Store.LoadSchedule()（此前 Excel 导入持久化的结果）。
            bool fromErYi = false;
            int eryiOverrideCount = 0;
            ScheduleFile? schedule = TryLoadErYi(settings, out fromErYi, out eryiOverrideCount);
            if (schedule == null)
                schedule = Store.LoadSchedule();

            if (schedule != null)
            {
                foreach (var c in schedule.Classes) ClassNames.Add(c.ClassName);
                // ★ r157：这里必须抑制 SelectionChanged。以前无条件赋值会把 ScheduleKind 写成 "Class"，
                // 于是「上次在看我的课表」每次启动都被悄悄改回班级课表 —— 老师以为程序没记住。
                _classGuard = true;
                try
                {
                    if (!string.IsNullOrEmpty(settings.SelectedClass) && ClassNames.Contains(settings.SelectedClass))
                        CbClass.SelectedItem = settings.SelectedClass;
                    else if (ClassNames.Count > 0)
                        CbClass.SelectedIndex = 0;
                }
                finally { _classGuard = false; }
                TxtStatus.Text = fromErYi
                    ? $"已从二一排课缓存加载 {ClassNames.Count} 个班级课表，今日调代课 {eryiOverrideCount} 条。"
                    : $"已加载 {ClassNames.Count} 个班级课表。";
            }
            else
            {
                TxtStatus.Text = "尚未导入课表，请到「数据管理」导入全校总课程表 Excel 文件。";
            }

            // r157：教师 / 科任老师登录后默认看「我的课表」（管理员与自动登录的教室机不参与）。
            // r162：人从登录窗亲手登录时要传 manual=true —— 否则教室机上这台机器自身的
            //   BoardSyncIsClassroom 标记会把老师挡在本班课表上（另一台非教室机却正常）。
            // ★ 先判「我的课表」再判「任教班默认」：否则教师账号每次启动都会被任教班默认改成
            //   班级课表（先写 Class 再翻回 Teacher，中间那一下若被界面/诊断读到就是「我的课表丢了」）。
            // r157：教师个人课表可能落后于底表（二一缓存启动 / 别人直接换 data 目录都没走导入链路），
            // 老师登录会看到上周的课、提醒也跟着错。这里比一次时间戳，旧了就重建（10 毫秒级）。
            EnsureTeacherScheduleFresh();
            bool teacherApplied = ApplyOwnScheduleDefault(App.StartupLoginWasManual);

            // 登录账号所属班级优先：电教管理员 / 班主任 / 科任老师默认显示自己班（需求三）
            // 已经有「我的课表」的教师不再退回到任教班默认。
            bool ownApplied = teacherApplied || ApplyOwnClassDefault();

            // F5：用户名为班级名时，默认显示该班课表（在已导入班级中匹配）
            if (!BoardSyncService.IsClassroomMachine && !ownApplied
                && !string.IsNullOrEmpty(settings.Username) && ClassNames.Contains(settings.Username))
            {
                settings.SelectedClass = settings.Username;
                settings.ScheduleKind = "Class";
                CbClass.SelectedItem = settings.Username;
                if (Store.EnablePersistence) Store.SaveSettings(settings);
            }

            // 用户中心：显示当前用户名 + 邮箱 / 手机 / 密保
            // ★ 必须取登录身份（UserSession），不能取 settings.Username：
            //   升级后 settings.Username 是迁移前的管理员名，而实际登录的可能是 local（电教管理员），
            //   照 settings 显示会让坐在教室机前的人以为自己在编辑管理员账号。
            if (TxtCurUser != null) TxtCurUser.Text = UserSession.Current?.Username ?? "（游客）";
            // 当前密码框永不在界面上回显任何内容（有 PasswordBox 也不预填）
            if (TxtCurPwd != null) TxtCurPwd.Password = "";
            if (TxtEmail != null) TxtEmail.Text = settings.Email ?? "";
            if (TxtPhone != null) TxtPhone.Text = settings.Phone ?? "";
            if (CbSecQuestion != null)
            {
                // 选中与已保存密保问题一致的预设项；未设置则回到占位项
                bool matched = false;
                for (int i = 0; i < CbSecQuestion.Items.Count; i++)
                {
                    if (CbSecQuestion.Items[i] is ComboBoxItem ci && (ci.Content as string) == settings.SecurityQuestion)
                    { CbSecQuestion.SelectedIndex = i; matched = true; break; }
                }
                if (!matched) CbSecQuestion.SelectedIndex = 0;
            }
            if (TxtSecAnswer != null) TxtSecAnswer.Text = settings.SecurityAnswer ?? "";
            if (ChkRememberUser != null) ChkRememberUser.IsChecked = settings.RememberUsername;
            if (ChkRememberPwd != null) ChkRememberPwd.IsChecked = settings.RememberPassword;
            if (ChkAutoLogin != null) ChkAutoLogin.IsChecked = settings.AutoLogin;

            ChkMaxHide.IsChecked = settings.AutoHideOnMaxWindow;
            if (ChkTouchKb != null) ChkTouchKb.IsChecked = settings.TouchKeyboardAutoShow;
            if (ChkHandBall != null) ChkHandBall.IsChecked = settings.ShowHandwritingBall;
            // 黑板启动选项：勾选状态如实反映设置，两个勾选有从属关系（不自动打开就谈不上先收起）
            SyncBoardStartOptions(settings);
            if (ChkBothWeeks != null) ChkBothWeeks.IsChecked = settings.ShowAlternateWeekLessons;
            if (ChkTwoFinger != null) ChkTwoFinger.IsChecked = settings.TwoFingerScroll;
            TouchInputBinder.RefreshSetting();
            ReloadHomework();
            ReloadMissing();
            ReloadCountdownPreview();
            ReloadDutyPreview();
            ReloadNoticePreview();
            ReloadCustomPreview();
            PopulateThemeCombo(settings.Theme);
            PopulateClockCombo(settings.ScheduleClockMode);
            InitGlassControls();
            InitShellControls();
            InitCustomColorControls();
            RefreshTeacherCombo();
            UpdateModeIndicator();
            ReloadReminderUi();
            LoadTitleBarSettings();
            // r335 课堂浮层：设置页里的热键 / 把手勾选与状态回显
            SyncOverlaySettingsUi();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "加载数据出错：" + ex.Message;
        }

        // r335 课堂浮层右下「考勤点评」把手：进入事件循环后开始 400ms 轮询前台窗口（诊断模式内部自动不启动）
        try { ClassroomOverlayHandle.Sync(); } catch { }

        // 课表数据 / 显示对象变化时（含悬浮窗与周视图的双击切换），同步顶栏下拉与模式提示
        AppEvents.ScheduleChanged += SyncTargetUi;

        // 诊断用：截图时把「提醒设置」页滚到最底部，便于核对新增区块
        if (ReminderScrollEnd)
            Dispatcher.BeginInvoke(new Action(() => { try { ReminderScroll?.ScrollToEnd(); } catch { } }));

        // 诊断用：截图时展开「信息管理 → ③ 同步设置」（否则新增开关在折叠区里看不到）
        if (InfoSettingsExpanded)
            Dispatcher.BeginInvoke(new Action(() => { try { ExpInfoSettings.IsExpanded = true; } catch { } }));

        // 诊断用：便签管理页滚到底，才拍得到「其他便签」那几张卡（含事项列表）
        if (NotesScrollEnd)
            Dispatcher.BeginInvoke(new Action(() => { try { NotesScroll?.ScrollToEnd(); } catch { } }));

        // 诊断用：显示设置页滚到底，界面主题 / 玻璃底色那两张卡在首屏之外
        if (DisplayScrollEnd)
            Dispatcher.BeginInvoke(new Action(() => { try { DisplayScroll?.ScrollToEnd(); } catch { } }));

        // 上下课提醒后台服务
        try { ReminderService.Start(); }
        catch (Exception ex) { TxtStatus.Text += " [提醒服务启动失败：" + ex.Message + "]"; }

        // 课表内容变化监视（手动调课 / 导入临时表 / 更新课表后主动提示）
        try { ScheduleChangeWatcher.Start(); }
        catch (Exception ex) { TxtStatus.Text += " [变化提醒启动失败：" + ex.Message + "]"; }

        // r264 全局播报条：播报会话还在，屏幕上就总有一处能按停（托盘 / 热键之外的就地入口）
        try { VoiceBar.Attach(); }
        catch (Exception ex) { TxtStatus.Text += " [播报条启动失败：" + ex.Message + "]"; }

        // r264：Ctrl+M / Ctrl+Shift+M 只在有播报（或静音中）时注册为全局热键 ——
        // 常驻注册会把别的软件的 Ctrl+M 一起吃掉。
        try
        {
            AppEvents.VoiceStateChanged -= SyncVoiceHotkeys;
            AppEvents.VoiceStateChanged += SyncVoiceHotkeys;
            SyncVoiceHotkeys();
        }
        catch (Exception ex) { TxtStatus.Text += " [播报热键启动失败：" + ex.Message + "]"; }

        // 桌面背景：课表 / 作业变化、跨天时自动重绘（仅在已应用时）
        try
        {
            BackdropService.Start();
            AppEvents.BackdropChanged += UpdateTrayMenuState;
            AppEvents.BackdropChanged += UpdateMsWpButton;
            // r254：壁纸被别处改过（托盘 / 排版窗 / 同步）时，正停在外观 → 桌面背景页就把勾选同步回来
            AppEvents.BackdropChanged += OnBackdropChangedOnPage;
            AppEvents.HomeworkChanged += ReloadHomework;
            AppEvents.MissingChanged += ReloadMissing;
            AppEvents.CountdownChanged += ReloadCountdownPreview;
            AppEvents.DutyChanged += ReloadDutyPreview;
            AppEvents.NotificationChanged += ReloadNoticePreview;
            AppEvents.CustomNoteChanged += OnCustomNoteChanged;
            AppEvents.RestoreFloating += OnRestoreFloating;
        }
        catch { }

        // r147：台账一变就回 UI 线程重算角标（SaveState 在后台线程触发，不能直接碰控件）
        try
        {
            BoardSyncService.LedgerChanged += () =>
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        RefreshTrayBadge();
                        // r154：只重算「需要你处理」那一张卡，而且合并 300ms。
                        // 一轮轮询会 SaveState 好几次（落账 / 推进回执 / 自动应用），
                        // 以前每次都跑一遍 RefreshTodayPage —— 里面要 BoardBuilder.Build 全校课表，
                        // 连来几条就能把 UI 线程占满，用户点别的窗口自然"没反应"。
                        if (MainTabs != null && MainTabs.SelectedIndex == 9) BumpTodayTodoCard();
                    }));
                }
                catch { /* 正在退出 */ }
            };
        }
        catch { }

        // 托盘初始化失败不应拖垮主窗口
        try { SetupTray(); }
        catch (Exception ex) { TxtStatus.Text += " [托盘初始化失败：" + ex.Message + "]"; }

        // 轻量模式前台保护：PPT / 白板全屏时只入队不打扰
        TeachingBusyService.RefreshRequested += OnTeachingBusyExitRefresh;
        if (LightModeService.ShouldPauseUiOnFullscreen()) TeachingBusyService.Start();

        // 悬浮窗创建失败也不影响控制面板
        try
        {
            bool suppressFloating = LightModeService.Option(LightModeOptions.NoFloating);
            if (!suppressFloating && settings.AutoShowSchedule) ShowScheduleWin();
            if (!suppressFloating && settings.AutoShowNotification) ShowNotificationWin();
            if (!suppressFloating && settings.AutoShowHomework) ShowHomeworkWin();
            if (!suppressFloating && settings.AutoShowMissing) ShowMissingWin();
            // 事项便签默认显示：它才是通知的完整清单，跑马灯只滚最新两条
            // ★ 事项便签（通知公告）按「上次实际是显示还是收起」恢复：
            //   以前只看 AutoShowNotice（默认 true，而且没人写回），所以每次开机都自己弹出来，
            //   用户关掉也没用。现在读 Placement.Visible —— Show/Hide 时都会记这个值；
            //   只有「从没记录过」的老配置才退回旧的默认开关。
            bool noticeEverSet = settings.NoteWindows?.ContainsKey(NoticeWindow.PlacementKey) == true;
            bool noticeVisible = noticeEverSet
                ? settings.PlacementOf(NoticeWindow.PlacementKey).Visible
                : settings.AutoShowNotice;
            if (!suppressFloating && noticeVisible) ShowNoticeWin();
            // 自定义便签：每张各自记住 Visible 开关，启动即恢复显示中的便签
            if (!suppressFloating)
                foreach (var cn in settings.CustomNotes)
                    if (cn.Visible) ShowCustomNote(cn.Id);
            // 倒计时 / 值日生名单：同样按记录恢复（默认 Visible=true，第一次启动就浮出来）
            if (!suppressFloating && settings.PlacementOf(CountdownWindow.PlacementKey).Visible) ShowCountdownWin();
            if (!suppressFloating && settings.PlacementOf(DutyWindow.PlacementKey).Visible) ShowDutyWin();
        }
        catch (Exception ex) { TxtStatus.Text += " [悬浮窗启动失败：" + ex.Message + "]"; }

        // 自动更新：先回显状态，再按设置挂上定时器（启动延迟见 UpdateStartupDelaySeconds）
        try
        {
            RefreshUpdateStatus();
            SetupUpdateTimer();
            RefreshSaveDirsUi();     // 「保存位置」两项路径回显（r79）
        }
        catch (Exception ex) { TxtStatus.Text += " [自动更新初始化失败：" + ex.Message + "]"; }

        UpdateToggleLabels();
        ApplyModuleVisibility();
        ApplyPermissions();
        InitInfoTab();   // 班级下拉要在 ClassNames 填充完后才有内容

        try
        {
            if (settings.LaunchFullscreen || settings.LaunchLocked) SetFullscreen(true);
            if (settings.LaunchLocked) ToggleLock();
        }
        catch { }

        // r249b/r251：开机自启必须等窗口 Show() 之后 —— WPF 在 Show() 时会重设扩展样式，
        //   放在 OnSourceInitialized 里会被冲掉，变成"设置开着、屏幕上是普通窗口"。
        //   ★ 这里本来套了一层 Loaded += (...) 再执行：但本方法本身就是 Loaded 事件处理器，
        //     事件已经派发完了才注册新处理器，永远不会被调用 —— 表现就是"勾了自启却从来不贴桌面"。
        //     直接在 Window_Loaded 里做即可（此时窗口已经 Show 过，时机是对的）。
        try
        {
            if (Store.LoadSettings().DeskPinAutoStart && _deskPin?.IsActive != true)
                StartDeskPin();
        }
        catch { }
        // 升级后一次性说明：窗口已显示，Owner 已就位
        ShowUpgradeNoticeOnce();

        // ★ r271：设置文件读坏过（已从备份恢复 / 退回默认值）必须让老师看见一句话。
        //   不提示的话，他只会发现"FTP 地址又没了"，而现场其实已经留证、也能救回来。
        //   走 ApplicationIdle：启动期还有别的例行提示在写 TxtStatus，抢在它们后面才不会一闪而过。
        try
        {
            var recovery = Store.TakeRecoveryNote();
            if (!string.IsNullOrEmpty(recovery))
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { TxtStatus.Text = recovery; } catch { }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        catch { }
        // r249：教室机第一次开机问一次「要不要贴桌面」；诊断 / 截图模式跳过（模态框会挂死自动化）。
        AskDeskPinOnClassroomOnce();
        // 软件自身更新已改为纯手动：只有「关于 → 检查更新」才联网，不再启动后自动弹窗。

        // 空闲预热：把"第一次调课为什么要等几秒"摊到启动后的空闲时间上。
        // 首次拖动要现读全校课表 / 覆盖表 + 现 JIT 建表与刷新路径，冷启动那一下能明显卡住；
        // 这些 read 有签名缓存，预热一次之后拖动就只走内存。
        // P1 新导航：默认落到「今日」；诊断 / 托盘显式指定 InitialTabIndex 时不覆盖
        InitNavShell();

        Dispatcher.BeginInvoke(new Action(WarmUpForFirstDrag),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        // 上次留着的涂鸦板：等主窗立起来再恢复，否则它们会先于主窗抢到焦点。
        // 诊断/截图模式（SuppressWrites）不恢复，免得一堆板盖住被测窗口。
        try
        {
            // 「显示设置 → 黑板」里的两个启动选项：不勾「启动时自动打开」就保持关闭；
            // 勾了「先收成板名条」则这次启动只露出板头那一条。
            var boardStart = Store.LoadSettings();
            if (!Store.SuppressWrites && boardStart.DoodleRestoreOnStart
                && BuiltInModules.IsEnabled(boardStart, BuiltInModules.Board))
                DoodleBoardService.RestoreAll(boardStart.DoodleStartCollapsed);
        }
        catch (Exception ex) { TxtStatus.Text += " [涂鸦板恢复失败：" + ex.Message + "]"; }
    }

    /// <summary>空闲时把课表 / 覆盖表 / 今日看板读一遍，消除首次调课时的冷启动卡顿。</summary>
    private void WarmUpForFirstDrag()
    {
        // v1.2e 性能：成绩册后台预热。grades.json 真实数据 ~10MB（1.6 万学生 / 3.5 万成绩行），
        // 第一次读要几百毫秒到几秒；启动后空闲时在后台线程读进 GradeStore 内存缓存，
        // 之后打开工作台 / 成绩中心直接命中缓存（0 ms），不再黑屏 / 白屏。
        // 诊断 / 截图模式（SuppressWrites）不预热，避免干扰自动化。
        try
        {
            if (!Store.SuppressWrites
                && ScheduleCore.Models.BuiltInModules.IsEnabled(Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Grades))
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { ScheduleCore.Grades.GradeStore.Load(); } catch { /* 预热失败不影响任何功能 */ }
                });
        }
        catch { }
        try
        {
            var s = Store.LoadSettings();
            _ = Store.LoadOverrides();
            var sf = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase)
                ? (Store.LoadTeacherSchedule() ?? Store.LoadSchedule())
                : Store.LoadSchedule();
            if (sf == null) return;
            string name = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase)
                ? s.SelectedTeacher : s.SelectedClass;
            if (string.IsNullOrEmpty(name)) return;
            // 走一遍建表（含覆盖表展开）：这条链正是调课后刷新要跑的
            _ = BoardBuilder.Build(name, s.SemesterStartMonday, sf, BoardBuilder.ResolveDisplayDate(s),
                                   null, showAlternateWeek: s.ShowAlternateWeekLessons);
        }
        catch { /* 预热失败无所谓，真用到时会再算 */ }
    }

    /// <summary>
    /// 同一版本只提示一次（<see cref="ScheduleCore.Models.AppSettings.UpgradeNoticeShownFor"/>）。
    /// <para>诊断 / 截图模式（<c>--ui-check</c>、<c>--shot</c>）直接跳过 —— 自动化流程卡在模态框上等于挂死。</para>
    /// </summary>
    private void ShowUpgradeNoticeOnce()
    {
        if (App.IsDiagnostic) return;

        try
        {
            var st = Store.LoadSettings();
            string cur = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
            if (string.Equals(st.UpgradeNoticeShownFor, cur, StringComparison.Ordinal)) return;

            // 先碰一次 overrides：旧记录若还没归周，这一步会触发迁移并写下 MigratedAt，
            // 提示里才能说清"你原来的记录被归到哪了"。失败不影响提示本身。
            try { _ = Store.LoadOverrides().Count; } catch { }
            st = Store.LoadSettings();

            var items = UpgradeNoticeWindow.BuildItems(
                new AppSettingsSnapshot(st.WeekStartDay, st.OverridesMigratedAt),
                st.UpgradeNoticeShownFor);

            // ★ 没有可说的就别弹空白窗：从 1.0.25 起没有新说明，老机器从 1.0.44 跳上来
            //   本来就没有内容，过去却还是弹一个"已更新到 1.0.44.0 / 只会出现一次"，
            //   用户每次启动都能看见，等于噪音。这里直接把版本标记追平。
            if (items.Count == 0)
            {
                st.UpgradeNoticeShownFor = cur;
                Store.SaveSettings(st);
                return;
            }

            // ★ 标记先落盘再弹窗：万一窗口被强制关掉 / 后续流程改了设置，
            //   下次启动也不该把同一份说明再念一遍。
            st.UpgradeNoticeShownFor = cur;
            Store.SaveSettings(st);

            new UpgradeNoticeWindow(cur, items) { Owner = this }.ShowDialog();

            // 弹窗期间可能有其它流程写过设置，用最新对象再确认一次标记，防止被旧值覆盖回来。
            st = Store.LoadSettings();
            if (!string.Equals(st.UpgradeNoticeShownFor, cur, StringComparison.Ordinal))
            {
                st.UpgradeNoticeShownFor = cur;
                Store.SaveSettings(st);
            }
        }
        catch (Exception ex)
        {
            TxtStatus.Text += " [更新说明显示失败：" + ex.Message + "]";
        }
    }

    /// <summary>
    /// r249：教室机第一次开机问一次「要不要把窗口贴在桌面上」。
    /// <para>★ 三条铁律：① 只在<b>教室机</b>问（<see cref="BoardSyncService.IsClassroomMachine"/>），
    /// 办公室机默认关、绝不打扰；② 靠 <see cref="AppSettings.DeskPinAsked"/> 保证只问一次，
    /// 同意 / 拒绝都写盘，以后开机不再弹；③ 诊断 / 截图模式（<see cref="App.IsDiagnostic"/>）直接跳过，
    /// 模态框挂在自动化流程上等于死机。</para>
    /// <para>选「是」= 进入贴桌面并开开机自启；选「否」= 保持普通窗口、标记已问。
    /// 之后随时可用托盘菜单 / 显示设置改，问一次不等于锁死。</para>
    /// </summary>
    private void AskDeskPinOnClassroomOnce()
    {
        if (App.IsDiagnostic) return;
        try
        {
            // 只认真正的教室机；办公室机（含管理员发布机）默认关，不提示
            bool isClassroom = BoardSyncService.IsClassroomMachine;
            var st = Store.LoadSettings();
            if (!ShouldAskDeskPinOnce(isClassroom, st))
            {
                // 已被人工开启 / 已问过但没进：把「已开启」这种情况补记一次 Asked，
                // 免得用户明明设好了、下次又被问。未问过的办公室机保持 false，将来真成教室机还能问。
                if (isClassroom && !st.DeskPinAsked && (st.DeskPinEnabled || st.DeskPinAutoStart))
                {
                    st.DeskPinAsked = true;
                    Store.SaveSettings(st);
                }
                return;
            }

            var result = System.Windows.MessageBox.Show(
                this,
                "检测到这台机器是教室机。\n\n" +
                "要不要把控制面板窗口「贴在桌面上」？贴上去之后：\n" +
                "  • 平时只铺在桌面图标上方，一打开课件就被自动盖住，不挡讲课；\n" +
                "  • 按 Ctrl+Alt+E 临时浮起来编辑，Ctrl+Alt+D 退出；\n" +
                "  • 托盘菜单里也能随时开关。\n\n" +
                "选「是」以后开机自动进入贴桌面；选「否」保持现在的普通窗口。\n" +
                "这个选择只问这一次，之后到「显示设置 → 贴桌面」随时能改。",
                "教室机：把窗口贴在桌面上？",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No);

            st = Store.LoadSettings();
            st.DeskPinAsked = true;   // 无论同意 / 拒绝，问过就不再问
            if (result == System.Windows.MessageBoxResult.Yes)
            {
                st.DeskPinAutoStart = true;
                Store.SaveSettings(st);
                StartDeskPin();
                TxtStatus.Text = "已贴到桌面底层（开机自动生效）：Ctrl+Alt+E 编辑，Ctrl+Alt+D 退出";
            }
            else
            {
                st.DeskPinAutoStart = false;
                Store.SaveSettings(st);
                TxtStatus.Text = "保持普通窗口。以后可在「显示设置 → 贴桌面」或托盘菜单里开启";
            }
        }
        catch { /* 弹窗失败绝不能挡住启动 */ }
    }

    /// <summary>
    /// r249：是否该弹「教室机贴桌面」询问。抽成纯函数，供启动流程与诊断同一口径。
    /// <para>只有「教室机 + 没问过 + 当前没开贴桌面」三者同时成立才问；办公室机永远 false（默认关、不打扰）。</para>
    /// </summary>
    internal static bool ShouldAskDeskPinOnce(bool isClassroomMachine, ScheduleCore.Models.AppSettings st)
        => isClassroomMachine && !st.DeskPinAsked && !st.DeskPinEnabled && !st.DeskPinAutoStart;

    // ---------- 二一排课数据源（P2） ----------

    /// <summary>
    /// 当 ScheduleSource=="ErYi" 时，从二一排课抓包缓存目录构建全校课表 + 今日生效的调代课覆盖。
    /// 成功：返回构建出的 ScheduleFile，并持久化 schedule.json / overrides.json（保留 manual 覆盖）；
    /// 缓存为空、目录不存在或异常：返回 null，由调用方回退到 Excel 持久化的课表。
    /// </summary>
    private ScheduleFile? TryLoadErYi(AppSettings settings, out bool fromErYi, out int overrideCount)
    {
        fromErYi = false;
        overrideCount = 0;
        if (settings.ScheduleSource != "ErYi")
            return null;

        var dir = ResolveErYiDataDir(settings);
        try
        {
            var result = ErYiClient.BuildFromCache(dir);
            if (result.Schedule.Classes.Count == 0)
            {
                TxtStatus.Text = "二一排课缓存为空或不存在，回退到本地课表。";
                return null;
            }
            // 合并调代覆盖：用新的 temp 覆盖替换旧的 temp，保留用户手填的 manual（与 ImportTempSchedule 语义一致）
            var manual = Store.LoadOverrides().Where(o => o.Source != "temp").ToList();
            // r129：手动录入的班级不在二一缓存里，整份覆盖前先并回来（本机有课程设置的才算本机手排的）
            result.Schedule.MergeManualFrom(Store.LoadSchedule(),
                c => Store.LoadScheduleTemplates().FindSetup(c.ClassName) != null);
            Store.SaveSchedule(result.Schedule);
            Store.SaveOverrides(result.Overrides.Concat(manual).ToList());
            fromErYi = true;
            // 缓存里有全量历史调代课（含已过期）：状态栏只报"今天实际生效"的条数
            overrideCount = result.Overrides.Count(o => o.IsActiveOn(DateTime.Today));
            return result.Schedule;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "二一排课缓存加载失败，回退本地：" + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 解析二一排课缓存目录：优先用设置项 ErYiDataDir；否则默认 %APPDATA%/ClassBulletinApp/eryi；
    /// DEBUG 构建下若默认目录不存在，回退到开发机原始数据目录，便于免复制直接验证。
    /// </summary>
    private static string ResolveErYiDataDir(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ErYiDataDir))
            return settings.ErYiDataDir;
        var dir = Path.Combine(Store.AppDir, "eryi");
#if DEBUG
        if (!Directory.Exists(dir))
        {
            var dev = @"F:\study\班级公布栏\数据对接方案\data";
            if (Directory.Exists(dev)) return dev;
        }
#endif
        return dir;
    }

    // ---------- 悬浮窗管理 ----------
    private void ShowScheduleWin()
    {
        if (_schWin == null)
        {
            _schWin = new ScheduleWindow();
            _schWin.Closed += (_, _) => { _schWin = null; _schOn = false; UpdateToggleLabels(); };
        }
        _schWin.Show();
        _schOn = true;
        UpdateToggleLabels();
    }

    private void HideScheduleWin()
    {
        _schWin?.Hide();
        _schOn = false;
        UpdateToggleLabels();
    }

    private void ShowNotificationWin()
    {
        if (_notifWin == null)
        {
            _notifWin = new NotificationWindow();
            _notifWin.Closed += (_, _) => { _notifWin = null; _notOn = false; UpdateToggleLabels(); };
        }
        _notifWin.Show();
        _notOn = true;
        SetNotificationVisible(true);
        UpdateToggleLabels();
        // r270：展示态里顶栏正在播公告 —— 这时候又把浮条打开，同一句话会在大屏上出现两遍。
        // 先按展示态让位，退出展示态时 ParkNotificationForLean(false) 会照原样放回来。
        ParkNotificationForLean(LeanNow && Store.LoadSettings().DeskPinTopAnnounce);
    }

    private void HideNotificationWin()
    {
        _notifWin?.Hide();
        _notOn = false;
        SetNotificationVisible(false);
        UpdateToggleLabels();
    }

    /// <summary>
    /// 记住通知条「上次是显示还是收起」。
    /// <para>★ 只写 <c>AutoShowNotification</c> 还不够：老配置里的
    /// <c>NotificationShowDefaultsRev</c> 若还是 0，下次启动 <c>UpgradeNotificationShowDefaults</c>
    /// 会把它强行改回 true，用户关掉的条子又自己回来了。所以顺手把代次压成 1（= 升级已跑过），
    /// 之后这个开关就完全由用户决定。</para>
    /// </summary>
    private static void SetNotificationVisible(bool visible)
    {
        try
        {
            var s = Store.LoadSettings();
            bool changed = s.AutoShowNotification != visible || s.NotificationShowDefaultsRev < 1;
            if (s.NotificationShowDefaultsRev < 1) s.NotificationShowDefaultsRev = 1;
            s.AutoShowNotification = visible;
            if (changed) Store.SaveSettings(s);
        }
        catch { }
    }

    private void ShowHomeworkWin()
    {
        if (_hwWin == null)
        {
            _hwWin = new HomeworkWindow();
            _hwWin.Closed += (_, _) => { _hwWin = null; _hwOn = false; UpdateToggleLabels(); };
            // ★ 便签右上角的 ✕ 是 Hide（不是 Close），不会触发 Closed 事件。
            //   不同步这里，控制面板会一直显示「隐藏作业便签」，用户点一次等于再隐藏一次、
            //   要点两次才能重新显示（2026-11-01 现场反馈）。
            _hwWin.IsVisibleChanged += (_, _) =>
            {
                bool vis = _hwWin?.IsVisible == true;
                if (_hwOn != vis) { _hwOn = vis; UpdateToggleLabels(); }
            };
        }
        _hwWin.Show();
        // 先收屏再提到最前，确保便签一定出现在桌面可见区域内（不被控制面板 / 全屏展示盖住）
        FloatingHelper.ClampToScreen(_hwWin);
        FloatingHelper.BringToFront(_hwWin);
        _hwOn = true;
        UpdateToggleLabels();
    }

    private void HideHomeworkWin()
    {
        _hwWin?.Hide();
        _hwOn = false;
        UpdateToggleLabels();
    }

    private void ShowMissingWin()
    {
        if (_msWin == null)
        {
            _msWin = new MissingWindow();
            _msWin.Closed += (_, _) => { _msWin = null; _msOn = false; UpdateToggleLabels(); };
            // 同上：✕ 只是 Hide，靠可见性变化把按钮文案拉回来
            _msWin.IsVisibleChanged += (_, _) =>
            {
                bool vis = _msWin?.IsVisible == true;
                if (_msOn != vis) { _msOn = vis; UpdateToggleLabels(); }
            };
        }
        _msWin.Show();
        FloatingHelper.ClampToScreen(_msWin);
        FloatingHelper.BringToFront(_msWin);
        _msOn = true;
        UpdateToggleLabels();
    }

    private void HideMissingWin()
    {
        _msWin?.Hide();
        _msOn = false;
        UpdateToggleLabels();
    }

    // ---------- 倒计时 / 值日生名单（与作业便签同一套：悬浮 + 设为背景 + 位置记忆） ----------

    private void ShowCountdownWin()
    {
        if (_cdWin == null)
        {
            _cdWin = new CountdownWindow();
            _cdWin.Closed += (_, _) => { _cdWin = null; _cdOn = false; UpdateToggleLabels(); };
            // ✕ 只是 Hide，靠可见性变化把按钮文案拉回来
            _cdWin.IsVisibleChanged += (_, _) =>
            {
                bool vis = _cdWin?.IsVisible == true;
                if (_cdOn != vis) { _cdOn = vis; UpdateToggleLabels(); }
            };
        }
        _cdWin.Show();
        FloatingHelper.ClampToScreen(_cdWin);
        FloatingHelper.BringToFront(_cdWin);
        SetNoteVisible(CountdownWindow.PlacementKey, true);
        _cdOn = true;
        UpdateToggleLabels();
    }

    private void HideCountdownWin()
    {
        _cdWin?.Hide();
        SetNoteVisible(CountdownWindow.PlacementKey, false);
        _cdOn = false;
        UpdateToggleLabels();
    }

    private void ShowDutyWin()
    {
        if (_dutyWin == null)
        {
            _dutyWin = new DutyWindow();
            _dutyWin.Closed += (_, _) => { _dutyWin = null; _dutyOn = false; UpdateToggleLabels(); };
            _dutyWin.IsVisibleChanged += (_, _) =>
            {
                bool vis = _dutyWin?.IsVisible == true;
                if (_dutyOn != vis) { _dutyOn = vis; UpdateToggleLabels(); }
            };
        }
        _dutyWin.Show();
        FloatingHelper.ClampToScreen(_dutyWin);
        FloatingHelper.BringToFront(_dutyWin);
        SetNoteVisible(DutyWindow.PlacementKey, true);
        _dutyOn = true;
        UpdateToggleLabels();
    }

    private void HideDutyWin()
    {
        _dutyWin?.Hide();
        SetNoteVisible(DutyWindow.PlacementKey, false);
        _dutyOn = false;
        UpdateToggleLabels();
    }

    // ---------- 事项列表便签（通知 / 公告的便签形态） ----------
    private void ShowNoticeWin()
    {
        if (_noticeWin == null)
        {
            _noticeWin = new NoticeWindow();
            _noticeWin.Closed += (_, _) => { _noticeWin = null; _noticeOn = false; UpdateToggleLabels(); };
            // ✕ 是 Hide 不是 Close，不会触发 Closed：不同步这里，按钮文案会一直停在「显示事项便签」
            _noticeWin.IsVisibleChanged += (_, _) =>
            {
                bool vis = _noticeWin?.IsVisible == true;
                if (_noticeOn != vis) { _noticeOn = vis; UpdateToggleLabels(); }
            };
        }
        _noticeWin.Show();
        FloatingHelper.ClampToScreen(_noticeWin);
        FloatingHelper.BringToFront(_noticeWin);
        SetNoteVisible(NoticeWindow.PlacementKey, true);
        _noticeOn = true;
        UpdateToggleLabels();
    }

    private void HideNoticeWin()
    {
        _noticeWin?.Hide();
        SetNoteVisible(NoticeWindow.PlacementKey, false);
        _noticeOn = false;
        UpdateToggleLabels();
    }

    private void BtnToggleNotice_Click(object sender, RoutedEventArgs e)
    {
        if (_noticeOn) HideNoticeWin();
        else ShowNoticeWin();
    }

    /// <summary>
    /// 编辑窗查「这张便签现在显示着吗」。
    /// <para>★ 自定义便签认 settings 里的 Visible，不认窗口是否还在：窗口被 Esc / ✕ 收起时
    /// 关闭回调会写 Visible=false，两者本来就同步；但新建后尚未 Show 的便签默认 Visible=true，
    /// 以 settings 为准才不会让按钮文案和用户看到的开关打架。</para>
    /// </summary>
    internal bool IsNoteVisible(NoteKind kind, string? id)
    {
        switch (kind)
        {
            case NoteKind.Homework: return _hwOn;
            case NoteKind.Missing: return _msOn;
            case NoteKind.Countdown: return _cdOn;
            case NoteKind.Duty: return _dutyOn;
            case NoteKind.Notice: return _noticeOn;
            case NoteKind.CustomNote:
                if (string.IsNullOrWhiteSpace(id)) return false;
                try
                {
                    var n = Store.LoadSettings().CustomNotes?.FirstOrDefault(x => x.Id == id);
                    return n?.Visible == true;
                }
                catch { return false; }
            default: return false;
        }
    }

    /// <summary>
    /// 编辑窗点「显示 / 隐藏」时切一次，返回切换后的状态。
    /// 走的是主窗现有的 Show/Hide 方法，所以托盘勾选、控制面板文案、位置记忆都会一起更新。
    /// </summary>
    internal bool ToggleNoteVisibility(NoteKind kind, string? id)
    {
        switch (kind)
        {
            case NoteKind.Homework:
                if (_hwOn) HideHomeworkWin(); else ShowHomeworkWin();
                break;
            case NoteKind.Missing:
                if (_msOn) HideMissingWin(); else ShowMissingWin();
                break;
            case NoteKind.Countdown:
                if (_cdOn) HideCountdownWin(); else ShowCountdownWin();
                break;
            case NoteKind.Duty:
                if (_dutyOn) HideDutyWin(); else ShowDutyWin();
                break;
            case NoteKind.Notice:
                if (_noticeOn) HideNoticeWin(); else ShowNoticeWin();
                break;
            case NoteKind.CustomNote:
                if (string.IsNullOrWhiteSpace(id)) return false;
                try
                {
                    var s = Store.LoadSettings();
                    var n = s.CustomNotes?.FirstOrDefault(x => x.Id == id);
                    if (n == null) return false;
                    n.Visible = !n.Visible;
                    Store.SaveSettings(s);
                    if (n.Visible) ShowCustomNote(id); else HideCustomNote(id);
                }
                catch { return false; }
                break;
        }
        return IsNoteVisible(kind, id);
    }

    private void BtnEditNotice_Click(object sender, RoutedEventArgs e) => OpenNotificationEditor();

    /// <summary>r256：诊断模式下「本该弹编辑窗」的次数 —— 用来验证外观页那个直达按钮真的接上了。</summary>
    internal static int DiagNoticeEditorOpenCount { get; private set; }

    /// <summary>打开通知编辑窗口（便签管理页与事项便签共用同一入口）。</summary>
    private void OpenNotificationEditor()
    {
        // ★ 诊断 / 截图模式绝不能弹模态框：headless 会卡在没人点的对话框上。
        //   这里只记一次「请求过」，断言据此核对按钮的 Click 路由是否真的接上。
        if (App.IsDiagnostic) { DiagNoticeEditorOpenCount++; return; }
        try
        {
            var dlg = new NotificationEditWindow { Owner = this };
            dlg.ShowDialog();
            AppEvents.RaiseNotificationChanged();
        }
        catch { }
    }

    /// <summary>
    /// 工作台自定义便签卡右上「编辑便签 ›」。
    /// <para>复用「＋ 新增 / 编辑自定义便签」那一个入口（<see cref="BtnCustomNote_Click"/>），
    /// 没有便签时会先建一张再打开窗口 —— 卡上写「还没有自定义便签」时点一下就能上手，
    /// 不用先去便签管理页找按钮。</para>
    /// </summary>
    private void OpenCustomNoteEditor()
    {
        try { BtnCustomNote_Click(this, new RoutedEventArgs()); }
        catch (Exception ex) { TxtStatus.Text = "自定义便签操作失败：" + ex.Message; }
    }

    /// <summary>记住这张便签"下次启动要不要自己浮出来"。</summary>
    private static void SetNoteVisible(string key, bool visible)
    {
        try
        {
            var s = Store.LoadSettings();
            var p = s.PlacementOf(key);
            if (p.Visible == visible) return;
            p.Visible = visible;
            Store.SaveSettings(s);
        }
        catch { }
    }

    private void OpenCountdownEditor()
    {
        try
        {
            bool wasTop = _cdWin?.Topmost == true;
            if (_cdWin != null) _cdWin.Topmost = false;
            new CountdownEditWindow { Owner = _cdWin }.ShowDialog();
            if (_cdWin != null) _cdWin.Topmost = wasTop;
            AppEvents.RaiseCountdownChanged();
        }
        catch (Exception ex) { TxtStatus.Text = "编辑倒计时失败：" + ex.Message; }
    }

    private void OpenDutyEditor()
    {
        try
        {
            bool wasTop = _dutyWin?.Topmost == true;
            if (_dutyWin != null) _dutyWin.Topmost = false;
            new DutyEditWindow { Owner = _dutyWin }.ShowDialog();
            if (_dutyWin != null) _dutyWin.Topmost = wasTop;
            AppEvents.RaiseDutyChanged();
        }
        catch (Exception ex) { TxtStatus.Text = "编辑值日生名单失败：" + ex.Message; }
    }

    // ---------- 取消桌面背景（「设为背景」的反向操作） ----------

    /// <summary>
    /// 取消桌面背景：恢复系统原壁纸，并把当初「设为背景」时藏掉的悬浮窗放回来。
    /// <para>入口两处：外观 → 桌面背景页的「取消背景」、托盘菜单。
    /// （原来「展示与交互」页还有一个同名按钮，r254 删掉了 —— 同一件事留一个入口就够。）</para>
    /// </summary>
    private void CancelBackdrop(bool confirm)
    {
        try
        {
            if (confirm)
            {
                var r = MessageBox.Show(this,
                    "取消桌面背景后：\n\n· 桌面壁纸恢复为系统原壁纸\n· 当初用「设为背景」隐藏的课表 / 便签会重新浮在桌面上\n\n要继续吗？",
                    "取消桌面背景", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (r != MessageBoxResult.OK) return;
            }

            BackdropPin.Unpin(out string msg);
            TxtStatus.Text = msg;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "取消桌面背景失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 「取消桌面背景」之后把窗口放回来。清单由 <see cref="BackdropPin.Unpin"/> 给出，
    /// 只包含当初确实被藏掉的窗口（用户本来就关着的便签不会被硬弹出来）。
    /// </summary>
    private void OnRestoreFloating(string[] tokens)
    {
        if (tokens == null || tokens.Length == 0) return;

        bool layoutChanged = false;
        foreach (var token in tokens)
        {
            try
            {
                if (string.Equals(token, "Schedule", StringComparison.OrdinalIgnoreCase))
                {
                    // 「设为背景」时把悬浮课表改成了靠边自动隐藏，这里改回常驻显示
                    var s = Store.LoadSettings();
                    var l = s.ScheduleLayout ??= new PanelLayout();
                    if (l.AutoHide)
                    {
                        l.AutoHide = false;
                        Store.SaveSettings(s);
                        layoutChanged = true;
                    }
                    ShowScheduleWin();
                }
                else if (string.Equals(token, "Homework", StringComparison.OrdinalIgnoreCase))
                {
                    ShowHomeworkWin();
                }
                else if (string.Equals(token, "Missing", StringComparison.OrdinalIgnoreCase))
                {
                    ShowMissingWin();
                }
                else if (string.Equals(token, "Countdown", StringComparison.OrdinalIgnoreCase))
                {
                    ShowCountdownWin();
                }
                else if (string.Equals(token, "Duty", StringComparison.OrdinalIgnoreCase))
                {
                    ShowDutyWin();
                }
                else if (token.StartsWith("note:", StringComparison.OrdinalIgnoreCase))
                {
                    string id = token.Substring(5);
                    var s = Store.LoadSettings();
                    var note = s.CustomNotes?.FirstOrDefault(x => x.Id == id);
                    if (note == null) continue;      // 便签已被删除
                    if (!note.Visible)
                    {
                        note.Visible = true;         // 自定义便签的可见性是持久化的，不放回会「消失」
                        Store.SaveSettings(s);
                    }
                    ShowCustomNote(id);
                }
            }
            catch { }
        }

        if (layoutChanged) AppEvents.RaiseLayoutChanged();   // 让悬浮课表按新状态重建自动隐藏矩形
    }

    /// <summary>
    /// r255：悬浮开关的「显眼」做法 —— 开 = 实心主色白字（AppPrimaryButton），关 = 浅底描边（AppSoftButton）。
    /// <para>★ 只换 Style，不内联 Background/Foreground：两个样式各自带模板，内联色会被模板吃掉，
    /// 而且悬浮态、禁用态的行为也不一致。</para>
    /// </summary>
    private void ApplySwitchLook(System.Windows.Controls.Button? b, bool on)
    {
        if (b == null) return;
        var key = on ? "AppPrimaryButton" : "AppSoftButton";
        if (TryFindResource(key) is Style st && !ReferenceEquals(b.Style, st)) b.Style = st;
        b.FontSize = 15;
        b.Padding = new Thickness(18, 10, 18, 10);
        b.MinWidth = 132;
        b.FontWeight = FontWeights.Medium;
    }

    private void UpdateToggleLabels()
    {
        // r255：两个悬浮总开关搬到「外观」各自页面后，用按钮外观本身表达开关状态 ——
        // 开着是实心主色白字，关着是浅底描边，比只改两个字更快看出来。
        BtnToggleSch.Content = _schOn ? "课表悬浮：已开启" : "课表悬浮：已关闭";
        ApplySwitchLook(BtnToggleSch, _schOn);
        BtnToggleNot.Content = _notOn ? "通知悬浮：已开启" : "通知悬浮：已关闭";
        ApplySwitchLook(BtnToggleNot, _notOn);
        if (BtnToggleBoard != null)
            BtnToggleBoard.Content = DoodleBoardService.AnyOpen ? "黑板：开" : "黑板：关";
        // 作业 / 缺交便签的开关只在「作业公示」标签页里（显示设置页已不再重复放一套）
        if (BtnToggleHw2 != null) BtnToggleHw2.Content = _hwOn ? "隐藏作业便签" : "显示作业便签";
        if (BtnToggleMs2 != null) BtnToggleMs2.Content = _msOn ? "隐藏缺交便签" : "显示缺交便签";
        if (BtnToggleCd != null) BtnToggleCd.Content = _cdOn ? "隐藏倒计时便签" : "显示倒计时便签";
        if (BtnToggleDuty != null) BtnToggleDuty.Content = _dutyOn ? "隐藏值日便签" : "显示值日便签";
        if (BtnToggleNotice != null) BtnToggleNotice.Content = _noticeOn ? "隐藏通知公告便签" : "显示通知公告便签";
        if (BtnToggleCustomAll != null)
        {
            bool anyCustom = Store.LoadSettings().CustomNotes?.Any(n => n.Visible) == true;
            BtnToggleCustomAll.Content = anyCustom ? "隐藏全部自定义便签" : "显示全部自定义便签";
        }
        UpdateModeIndicator();
        // 悬浮课表底部「通知 / 黑板」胶囊据此同步高亮（所有开关路径最终都会走到这里）
        PublishQuickToolsState();
    }

    /// <summary>
    /// 按当前登录角色统一设置界面入口的可用性。
    /// ★ 权限判定只走 <see cref="UserSession"/>，不在各处散写 <c>if (isAdmin)</c> ——
    /// 全校有十几处能改数据的入口，漏一处就是一个后门。
    /// </summary>
    private void ApplyPermissions()
    {
        bool canData = UserSession.CanManageData;
        bool canPack = UserSession.CanManagePackage;
        bool canTemp = UserSession.CanImportTemp;
        bool canPublish = UserSession.CanPublish;

        void Set(Button? b, bool enabled, string deny)
        {
            if (b == null) return;
            b.IsEnabled = enabled;
            b.ToolTip = enabled ? null : deny;
        }

        // 整份数据（影响全部班级 / 全部教室机）
        Set(BtnClearOverrides, canData, UserSession.DenyManageData);
        Set(BtnClearImported, canData, UserSession.DenyManageData);

        // 数据包收发与备份恢复：不动别的机器，班主任默认有（需求二）
        Set(BtnExportPackage, canPack, UserSession.DenyManagePackage);
        Set(BtnImportPackage, canPack, UserSession.DenyManagePackage);
        Set(BtnBackup, canPack, UserSession.DenyManagePackage);

        // ★ 二一专用导入是四合一入口：总课表 / 单班 / 教师需 ManageData，临时课表可单独授权 ImportTemp。
        //   任一有权即可进入，窗口内按类型逐项禁用无权选项（判定仍只走 UserSession）。
        //   单班 / 教师刻意留在 ManageData 下，不给只有 ImportTemp 的角色开 —— 否则能覆盖任意班。
        Set(BtnImportEryi, canData || canTemp,
            canData ? null : UserSession.DenyImportTemp);

        // 手动录入基础课表：整班覆盖底表 = 导入级操作，走 ManageData。
        // （时间表与科目设置的入口已挪进手动录入窗口，数据管理页不再单独放按钮）
        Set(BtnManualSchedule, canData, UserSession.DenyManageData);
        // r136：校历 / 调休改的是"全校上哪天的课"，与课表同等重要，走同一权限。
        // r142：开学日期回到标题栏（原本就在这），权限同样跟数据管理走；
        //       没权限时禁用而不是隐藏 —— 位置固定，用户不会以为功能被删了。
        Set(BtnSchoolCalendar, canData, UserSession.DenyManageData);
        DpSemester.IsEnabled = canData;
        DpSemester.ToolTip = canData
            ? "开学那天（不必是周一）：用于计算「第几周」教学周，同一周都算第 1 周。改完要发布 / 同步才到教室机。"
            : "没有「数据管理」权限，不能修改开学日期。" + UserSession.DenyManageData;

        // 下载导入模板 = 导入的前置辅助，跟着智能导入同一权限。
        Set(BtnDownloadTemplates, canData, UserSession.DenyManageData);
        // r144：智能导入会整班覆盖底表，影响面与「总课表 / 清除课表」同级 → 并入 ManageData。
        //   ★ 之前只锁了旁边的「下载模板」，主按钮反而敞着，等于留了个后门（权限表形同虚设）。
        Set(BtnImportSmart, canData, UserSession.DenyManageData);

        // 发布 / 同步策略（一次点击影响 30 台机器）；名单管理能给自己升管理员 —— 这两项恒只给管理员
        // ★ 自动更新设置（BtnUpdateSettings）走 CanManageUpdate：所有角色默认都能改本机更新来源，
        //   否则教室机改了共享文件夹就再也收不到更新（需求三）。
        Set(BtnUpdateSettings, UserSession.CanManageUpdate, UserSession.DenyManageUpdate);
        // r148：「立即检查更新」会真正应用整包，跟自动更新设置同一权限。
        //   悬浮课表走 OnQuickCheckUpdate，已有同一道闸；这里补主窗按钮这一道。
        Set(BtnUpdateCheck, UserSession.CanManageUpdate, UserSession.DenyManageUpdate);
        // r144：代次维护管的是「本机记住的已应用代次」，不写任何内容，风险最低，
        //   但最需要它的人恰恰是教室机上的电教管理员（默认没有 ManageData）。
        //   因此跟「自动更新设置」同一权限：所有角色默认开着，现场才能自救。
        Set(BtnResetRev, UserSession.CanManageUpdate, UserSession.DenyManageUpdate);
        Set(BtnPublishNow, canPublish, UserSession.DenyPublish);
        // 设置下发会覆盖所有教室机的显示 / 同步 / 数据源，等同发布级操作 → 仅管理员
        Set(BtnPushSettings, canPublish, UserSession.DenyPublish);
        // r146：回执面板含机器名 / 部署信息，只读但属于发布端总览 → 同下发设置，仅管理员
        Set(BtnUpdateReceipts, canPublish, UserSession.DenyPublish);
        Set(BtnManageUsers, UserSession.CanManageUsers, "只有管理员可以管理用户。");

        // 恢复本机被停用的调课（班主任默认有：那是他自己班的记录）
        Set(BtnRestoreSuspended, UserSession.CanRestoreSuspended, UserSession.DenyRestoreSuspended);

        // 作业公示 / 缺交名单：范围受账号所属班级限制（科任老师只能改自己任教的班）
        ApplyBoardPermissions();

        // 改自己的账号信息：游客没有账号可改（点了也只会报"未登录"）
        Set(BtnSaveUser, UserSession.Current != null, "游客模式没有账号可修改，请先切换/登录一个账号。");

        // 找回密码信息（邮箱 / 手机 / 密保）存在 settings.json 里，全机只有一份，不是每个账号各自一份。
        // 多账号下让非管理员改，等于悄悄覆盖了管理员的找回方式；而找回入口本身也只对管理员开放
        // （其他角色忘密码由管理员重置），所以这一块只给管理员编辑。
        if (PanelRecovery != null)
        {
            PanelRecovery.IsEnabled = UserSession.IsAdmin;
            // 只靠 IsEnabled 看不出来：里面的 TextBox 显式设了白底，禁用后只是字变灰一点，
            // 用户会以为还能改。压暗整块，一眼就能看出"这块不归我管"。
            PanelRecovery.Opacity = UserSession.IsAdmin ? 1.0 : 0.5;
            PanelRecovery.ToolTip = UserSession.IsAdmin
                ? null
                : "找回密码信息是这台机器共用的一份（存在设置里），只有管理员可以修改。忘记密码请让管理员重置。";
        }

        // 身份行带上"这个身份到底能干什么"：权限可配之后，"我是班主任但改不了课"
        // 会让用户以为是程序坏了，写清楚省一轮排查。
        if (TxtRoleLine != null)
            TxtRoleLine.Text = $"当前身份：{UserSession.Caption}　｜　可用权限：{UserSession.PolicySummary}";

        // 「信息管理」页的发布按钮（含三类快发）也按同一套权限刷新：
        // 电教管理员默认没有发布权限，切换账号后必须立刻变灰，不能等重启。
        ApplyInfoPermissions();

        // r148：今日页只显示当前身份能用的更新入口，避免看到点了又被拒的按钮。
        if (BtnTodayCheckUpdate != null)
            BtnTodayCheckUpdate.Visibility = UserSession.CanManageUpdate ? Visibility.Visible : Visibility.Collapsed;
        if (BtnTodayReceipts != null)
            BtnTodayReceipts.Visibility = UserSession.CanPublish ? Visibility.Visible : Visibility.Collapsed;
        // r149：待办卡里的「发布内容」跟信息管理页的发布入口同一把权限；
        // 没有发布权时连卡片说明都不提它，免得看到一句点不了的提示。
        if (BtnTodayPublish != null)
            BtnTodayPublish.Visibility = UserSession.CanPublishInfo ? Visibility.Visible : Visibility.Collapsed;
        if (TxtTodayTodoDetail != null)
            RefreshTodayTodoCard();
    }

    /// <summary>
    /// 当前业务口径的班级（作业 / 缺交 / 今日页 / 工作台 / 快照目标）。
    /// <para>★ 教室机只认本机锁定班级，顶栏下拉、账号班级、临时浏览班级都不参与；
    /// 教师机保持"下拉优先、设置兜底"的旧口径（诊断 / 游客模式不落盘时尤其重要）。</para>
    /// </summary>
    private string CurrentDisplayClass()
    {
        if (BoardSyncService.IsClassroomMachine)
        {
            string locked = BoardSyncService.LockedClassKey();
            if (!string.IsNullOrWhiteSpace(locked)) return locked;
        }
        return (CbClass?.SelectedItem as string) ?? Store.LoadSettings().SelectedClass ?? "";
    }

    /// <summary>
    /// 作业公示 / 缺交名单的入口开关。
    /// <para>★ 这两块板报是"本机当前显示的那个班"的，所以除了看能力，还要看这个班在不在
    /// 账号的 <see cref="AppUser.ClassNames"/> 里 —— 科任老师默认只能改自己任教的班。</para>
    /// </summary>
    private void ApplyBoardPermissions()
    {
        string cur = CurrentDisplayClass();
        bool ok = BoardSyncService.CanEditLocalBoard(cur);
        string deny = UserSession.DenyEditBoard(cur);

        if (BtnEditHw != null)
        {
            BtnEditHw.IsEnabled = ok;
            BtnEditHw.ToolTip = ok ? null : deny;
            BtnEditHw.Opacity = ok ? 1.0 : 0.55;
        }
        if (BtnEditMs != null)
        {
            BtnEditMs.IsEnabled = ok;
            BtnEditMs.ToolTip = ok ? null : deny;
            BtnEditMs.Opacity = ok ? 1.0 : 0.55;
        }
    }

    /// <summary>状态栏常驻显示教室机的本机锁定班级；教师机不显示。</summary>
    private void UpdateClassBindingHint()
    {
        // 贴桌面收窄态由 ApplyCompactChrome 统一藏 / 还原，这里不要抢着把提示放回来。
        if (TxtClassBinding == null || _chromeHides.ContainsKey(TxtClassBinding)) return;
        if (!BoardSyncService.IsClassroomMachine)
        {
            TxtClassBinding.Visibility = Visibility.Collapsed;
            TxtClassBinding.Text = "";
            return;
        }
        string locked = BoardSyncService.LockedClassKey();
        TxtClassBinding.Visibility = Visibility.Visible;
        TxtClassBinding.Text = string.IsNullOrWhiteSpace(locked)
            ? "本班信息：还没认班（点这里设置）"
            : $"本班信息：{locked}（本机锁定）";

        // r263：这行本身就是「修改本机所属班级」的入口之一（另两个：用户中心 / 信息管理）。
        // 没权限时也照样可点 —— 打开那个窗会写明为什么不能改，比"点了没反应"清楚得多。
        var d = ClassKeyService.Evaluate(null);
        TxtClassBinding.Cursor = d.Allowed ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        TxtClassBinding.ToolTip = d.Allowed
            ? "点这里可以改这台机器属于哪个班（只影响本机）"
            : "本机所属班级由管理员设置。" + d.Deny;

        UpdateClassKeyCards();
    }

    /// <summary>
    /// r263：用户中心 / 信息管理两处「本机所属班级」卡片的文字与可用性。
    /// <para>三处入口共用这一份口径，避免一个地方说"能改"、另一个地方按钮是灰的。</para>
    /// </summary>
    private void UpdateClassKeyCards()
    {
        try
        {
            bool classroom = BoardSyncService.IsClassroomMachine;
            string locked = BoardSyncService.LockedClassKey();
            var d = ClassKeyService.Evaluate(null);

            string value = string.IsNullOrWhiteSpace(locked)
                ? "还没认班（收不到任何班的作业 / 通知，也不会发布快照）"
                : locked;
            string auth = d.Allowed
                ? (string.Equals(d.Source, "ability", StringComparison.Ordinal)
                    ? "当前身份可以直接修改；改完只影响这台机器。"
                    : "已授权：" + d.Describe() + "。")
                : d.Deny;

            if (PnlClassKeyCard != null)
            {
                PnlClassKeyCard.Visibility = classroom ? Visibility.Visible : Visibility.Collapsed;
                if (TxtClassKeyValueUser != null) TxtClassKeyValueUser.Text = value;
                if (TxtClassKeyAuthUser != null) TxtClassKeyAuthUser.Text = auth;
                if (BtnChangeClassKeyUser != null)
                    BtnChangeClassKeyUser.ToolTip = d.Allowed ? "修改这台机器属于哪个班" : d.Deny;
            }

            if (PnlClassKeyCardInfo != null)
            {
                PnlClassKeyCardInfo.Visibility = classroom ? Visibility.Visible : Visibility.Collapsed;
                if (TxtClassKeyValueInfo != null) TxtClassKeyValueInfo.Text = value;
                if (TxtClassKeyAuthInfo != null) TxtClassKeyAuthInfo.Text = auth;
                if (BtnChangeClassKeyInfo != null)
                    BtnChangeClassKeyInfo.ToolTip = d.Allowed ? "修改这台机器属于哪个班" : d.Deny;
            }
        }
        catch { /* 卡片刷新失败不能影响主流程 */ }
    }

    /// <summary>状态栏「本班信息」点击 —— 三处入口同一个动作。</summary>
    private void TxtClassBinding_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenChangeClassKey();
    }

    /// <summary>用户中心 / 信息管理的「修改」按钮 —— 同一个动作。</summary>
    private void BtnChangeClassKey_Click(object sender, RoutedEventArgs e) => OpenChangeClassKey();

    /// <summary>
    /// 打开「修改本机所属班级」窗（r263）。三个入口都走这里，
    /// 权限判定、清空策略、审计与拉取全在 <see cref="ClassKeyService"/> 里做，这里只负责刷新界面。
    /// </summary>
    private void OpenChangeClassKey()
    {
        try
        {
            if (!BoardSyncService.IsClassroomMachine)
            {
                TxtStatus.Text = "这台机器是教师机（按任教班订阅多个班），没有「本机所属班级」这一项。";
                return;
            }

            var w = new ChangeClassKeyWindow { Owner = this };
            w.ShowDialog();
            if (!w.Changed) return;

            UpdateClassBindingHint();
            UpdateClassKeyCards();
            try { LoadInfoSettings(); } catch { }
            // 班级锚点换了：大屏 / 悬浮课表 / 周视图 / 三类板报都得按新班重读
            try
            {
                AppEvents.RaiseScheduleChanged();
                AppEvents.RaiseHomeworkChanged();
                AppEvents.RaiseMissingChanged();
                AppEvents.RaiseNotificationChanged();
            }
            catch { }
            try { RefreshTodayPage(); } catch { }

            TxtStatus.Text = "已修改本机所属班级：" + BoardSyncService.LockedClassKey();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打不开「修改本机所属班级」：" + ex.Message;
        }
    }

    /// <summary>顶栏提示当前悬浮课表显示的是班级课表还是教师个人课表。</summary>
    private void UpdateModeIndicator()
    {
        var s = Store.LoadSettings();
        bool teacher = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
        bool classroom = BoardSyncService.IsClassroomMachine;
        UpdateClassBindingHint();

        // ★ 教室机顶栏不放班级下拉，也不放「当前显示：X」替代文本：
        //   顶栏要作为透明通知条的干净背景，任何残留控件都会从通知条后面透出来。
        //   本班信息统一写在底部状态栏；查别班课表去周课表页的临时选择器。
        if (classroom)
        {
            TxtCurrentMode.Text = "";
            TxtCurrentMode.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtCurrentMode.Visibility = Visibility.Visible;
            TxtCurrentMode.Text = teacher
                ? $"我的课表 · {s.SelectedTeacher}"
                : $"当前显示：{s.SelectedClass}";
        }

        try
        {
            var hide = classroom || teacher ? Visibility.Collapsed : Visibility.Visible;
            if (LblClass != null) LblClass.Visibility = hide;
            if (CbClass != null) CbClass.Visibility = hide;

            // r258：「教师」下拉在教室机上也收起 —— 查某位老师的课表改到周课表页的「临时看」，
            //   顶栏才能整条交给透明通知条当干净背景。教师机照旧显示（那是它的主入口）。
            var hideTeacher = classroom ? Visibility.Collapsed : Visibility.Visible;
            if (LblTeacher != null) LblTeacher.Visibility = hideTeacher;
            if (CbTeacher != null) CbTeacher.Visibility = hideTeacher;

            // 顶栏快捷入口：教师模式也要能一键回班级（班级下拉此刻是收起的）。
            // 教室机不需要这个按钮：本班是机器身份，不在账号里切。
            bool hasOwnClass = !classroom
                               && ((UserSession.Current?.HeadClassNames?.Count ?? 0) > 0
                                   || UserSession.SessionClassNames.Count > 0);
            if (BtnShowClassCombo != null)
            {
                BtnShowClassCombo.Visibility = !classroom && (teacher || hasOwnClass)
                    ? Visibility.Visible : Visibility.Collapsed;
                BtnShowClassCombo.Content = hasOwnClass ? "我的班级" : "改看班级课表";
            }
            // 「我的课表」：与登录时切自己课表同一个认人判据，认不出人就不摆这个按钮
            if (BtnMySchedule != null)
            {
                string? me = ResolveOwnTeacherName(UserSession.Current, Store.LoadTeacherSchedule(), classroom);
                BtnMySchedule.Visibility = string.IsNullOrWhiteSpace(me) ? Visibility.Collapsed : Visibility.Visible;
            }
            // r3xx（B）：「⋯」更多菜单在教室机上同样收起 —— 顶栏保持干净（透明通知条背景）。
            if (BtnMore != null) BtnMore.Visibility = classroom ? Visibility.Collapsed : Visibility.Visible;
            if (classroom && MoreMenuPopup?.IsOpen == true) MoreMenuPopup.IsOpen = false;
        }
        catch (Exception ex) { DiagModeIndicatorError = ex.GetType().Name + ": " + ex.Message; }
    }

    /// <summary>诊断用：顶栏模式刷新里被吞掉的异常（正常情况下应为空串）。</summary>
    internal static string DiagModeIndicatorError = "";

    /// <summary>把开学周 / 开机自启同步到标题栏控件。</summary>
    private void LoadTitleBarSettings()
    {
        var s = Store.LoadSettings();
        _titleLoading = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(s.SemesterStartMonday) && DateTime.TryParse(s.SemesterStartMonday, out var d))
                DpSemester.SelectedDate = d;
            else
                DpSemester.SelectedDate = null;
            ChkAutoStartTitle.IsChecked = s.AutoStart;
        }
        finally { _titleLoading = false; }
    }

    private void DpSemester_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_titleLoading) return;
        try
        {
            var s = Store.LoadSettings();
            s.SemesterStartMonday = DpSemester.SelectedDate?.ToString("yyyy-MM-dd") ?? "";
            Store.SaveSettings(s);
            AppEvents.RaiseScheduleChanged();   // 开学周变化后刷新周视图 / 悬浮课表的「第几周」
            TxtStatus.Text = string.IsNullOrEmpty(s.SemesterStartMonday)
                ? "已清除开学周，按系统日历周自动估算。"
                : $"开学周已设为 {DpSemester.SelectedDate:yyyy-MM-dd}。";
        }
        catch { }
    }

    private void ChkAutoStartTitle_Changed(object sender, RoutedEventArgs e)
    {
        if (_titleLoading) return;
        try
        {
            bool on = ChkAutoStartTitle.IsChecked == true;
            var s = Store.LoadSettings();
            s.AutoStart = on;
            Store.SaveSettings(s);
            SettingsWindow.ApplyAutoStart(on);
            TxtStatus.Text = on ? "已开启开机自启（写入当前用户启动项）。" : "已关闭开机自启。";
        }
        catch { }
    }

    /// <summary>
    /// 课表 / 显示对象变化后（含悬浮课表、周课程表里双击姓名互切），
    /// 把顶栏「教师 / 班级」下拉同步为设置中的当前值。
    /// </summary>
    private void SyncTargetUi()
    {
        if (!IsLoaded) return;
        try
        {
            var s = Store.LoadSettings();
            bool teacher = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
            _teacherGuard = true;
            _classGuard = true;
            try
            {
                if (teacher)
                {
                    if (_allTeachers.Contains(s.SelectedTeacher)) CbTeacher.Text = s.SelectedTeacher;
                }
                else
                {
                    if (ClassNames.Contains(s.SelectedClass)) CbClass.SelectedItem = s.SelectedClass;
                }
            }
            finally { _teacherGuard = false; _classGuard = false; }
            UpdateModeIndicator();
            if (TxtRemindTarget != null)
                TxtRemindTarget.Text = "当前提醒对象：" + ReminderService.DescribeTarget();
        }
        catch { }
    }

    // ---------- 上下课提醒设置 ----------
    private void ReloadReminderUi()
    {
        var r = Store.LoadSettings().Reminder ?? new ScheduleCore.Models.ReminderSettings();
        _remindReady = false;
        ChkRemindEnabled.IsChecked = r.Enabled;
        // r157：明确告诉老师「现在提醒的是谁的课」——教师模式读的是我的课表，不是某个班
        if (TxtRemindTarget != null) TxtRemindTarget.Text = "当前提醒对象：" + ReminderService.DescribeTarget();

        // P4：上课 / 下课 / 放学三组完全同构 —— 一套读写 + 三次调用，只编辑差异
        LoadReminderProfile(r.ClassStart, ChkCsOn, TxtCsLead, TxtCsTitle, TxtCsDetail, TxtCsVoice, TxtCsDanmaku);
        LoadReminderProfile(r.ClassEnd, ChkCeOn, TxtCeLead, TxtCeTitle, TxtCeDetail, TxtCeVoice, TxtCeDanmaku);
        LoadReminderProfile(r.AfterSchool, ChkAsOn, TxtAsLead, TxtAsTitle, TxtAsDetail, TxtAsVoice, TxtAsDanmaku);

        TxtRemindSeconds.Text = Math.Clamp(r.DisplaySeconds, 3, 60).ToString();
        ChkRemindSound.IsChecked = r.PlaySound;

        // 课表变化提醒
        ChkChangeOn.IsChecked = r.ChangeEnabled;
        ChkChangeFull.IsChecked = r.ChangeFullScreen;
        ChkChangeVoice.IsChecked = r.ChangeVoice;
        TxtChangeSeconds.Text = Math.Clamp(r.ChangeSeconds, 1, 60).ToString();
        TxtChangeStatusMin.Text = Math.Clamp(r.ChangeStatusMinutes, 1, 120).ToString();
        TxtChangeDelay.Text = Math.Clamp(r.ChangeDelayMinutes, 0, 60).ToString();
        UpdateChangeDelayHint(r.ChangeDelayMinutes);

        // 语音：列出系统已安装语音，首项「系统默认」会自动优先选择中文语音
        ChkRemindVoice.IsChecked = r.VoiceEnabled;
        var voices = new List<string> { "（系统默认 · 自动选中文语音）" };
        voices.AddRange(VoiceSpeaker.GetInstalledVoices().Where(v => !voices.Contains(v)));
        CbRemindVoice.ItemsSource = voices;
        int idx = string.IsNullOrWhiteSpace(r.VoiceName) ? 0 : voices.IndexOf(r.VoiceName);
        CbRemindVoice.SelectedIndex = idx < 0 ? 0 : idx;
        SlVoiceRate.Value = Math.Clamp(r.VoiceRate, -10, 10);
        SlVoiceVolume.Value = Math.Clamp(r.VoiceVolume, 0, 100);
        UpdateVoiceLabels();
        UpdateVoiceEnabledUi();
        UpdatePopupLayoutText(r);
        ReloadPopupStyleUi(r);

        _remindReady = true;
        _stampReminder = Store.SettingsStamp;   // 记下本次装载对应的设置文件戳（切页时用来判断是否需要重载）
    }

    /// <summary>P4：三组提醒字段同构，收敛成一套读写 + 三次调用。
    /// 控件名、事件、就绪标志、解析规则、默认值全部不变，纯等价重构（不动持久化模型，不需要新 Rev）。</summary>
    private static void LoadReminderProfile(ScheduleCore.Models.ReminderProfile p,
        System.Windows.Controls.CheckBox on, System.Windows.Controls.TextBox lead,
        System.Windows.Controls.TextBox title, System.Windows.Controls.TextBox detail,
        System.Windows.Controls.TextBox voice, System.Windows.Controls.TextBox danmaku)
    {
        on.IsChecked = p.Enabled;
        lead.Text = Math.Max(0, p.LeadSeconds).ToString();
        title.Text = p.Title;
        detail.Text = p.Detail;
        voice.Text = p.VoiceText;
        danmaku.Text = p.Danmaku;
    }

    private static void SaveReminderProfile(ScheduleCore.Models.ReminderProfile p,
        System.Windows.Controls.CheckBox on, System.Windows.Controls.TextBox lead,
        System.Windows.Controls.TextBox title, System.Windows.Controls.TextBox detail,
        System.Windows.Controls.TextBox voice, System.Windows.Controls.TextBox danmaku)
    {
        p.Enabled = on.IsChecked == true;
        p.LeadSeconds = ParseNonNeg(lead.Text);
        p.Title = title.Text ?? "";
        p.Detail = detail.Text ?? "";
        p.VoiceText = voice.Text ?? "";
        p.Danmaku = danmaku.Text ?? "";
    }

    // ---------- 提醒提示外观（小窗 + 全屏共用） ----------
    // 颜色下拉项与通知条共用同一形态；通知条设置已并入编辑窗，这里只留下提醒外观仍需要的部分。
    private sealed class NotifColorOption
    {
        public string Name { get; init; } = "";
        public string Hex { get; init; } = "";
        public System.Windows.Media.Brush Swatch { get; init; } = System.Windows.Media.Brushes.Transparent;
    }

    private static NotifColorOption ColorOption(string name, string hex) => new()
    {
        Name = name,
        Hex = hex,
        Swatch = ThemeHelper.Brush(hex, System.Windows.Media.Colors.Gray)
    };

    private static NotifColorOption EnsureNotifColor(List<NotifColorOption> list, string? hex)
    {
        var v = (hex ?? "").Trim();
        var hit = list.FirstOrDefault(x => string.Equals(x.Hex, v, StringComparison.OrdinalIgnoreCase));
        if (hit != null) return hit;
        var opt = ColorOption(string.IsNullOrEmpty(v) ? "默认" : "自定义 " + v.ToUpperInvariant(), v);
        list.Add(opt);
        return opt;
    }

    /// <summary>外观控件是否已就绪（避免加载期 SelectionChanged / ValueChanged 触发保存）。</summary>
    private bool _popupStyleReady;

    /// <summary>提醒提示可选的文字 / 底色。深浅两类都放进来：白底要深字，深底要浅字。</summary>
    private static List<NotifColorOption> PopupColorOptions() => new()
    {
        ColorOption("白色", "#FFFFFF"),
        ColorOption("米白", "#FFF8E7"),
        ColorOption("纯黑", "#111111"),
        ColorOption("深灰", "#1B2836"),
        ColorOption("中灰", "#475467"),
        ColorOption("深蓝", "#123A6B"),
        ColorOption("海军蓝", "#0B2545"),
        ColorOption("深绿", "#14532D"),
        ColorOption("墨绿", "#10403B"),
        ColorOption("酒红", "#5B1F2A"),
        ColorOption("亮黄", "#FFD54F"),
        ColorOption("金黄", "#E6A700"),
        ColorOption("正红", "#D32F2F"),
        ColorOption("草绿", "#2E7D32"),
        ColorOption("天蓝", "#1565C0"),
        ColorOption("淡蓝", "#DCEBFF"),
        ColorOption("浅灰", "#D8DEE9"),
        ColorOption("护眼绿", "#E7F4E9")
    };

    /// <summary>把设置里的风格 / 不透明度 / 字号 / 自定义颜色同步到控件（不触发保存）。</summary>
    private void ReloadPopupStyleUi(ScheduleCore.Models.ReminderSettings r)
    {
        _popupStyleReady = false;
        try
        {
            CbPopupStyle.ItemsSource = ReminderVisualStyle.Presets.Select(p => p.Name).ToList();
            string key = (r.PopupStyle ?? "classic").Trim().ToLowerInvariant();
            int idx = Array.FindIndex(ReminderVisualStyle.Presets, p => p.Key == key);
            CbPopupStyle.SelectedIndex = idx < 0 ? 0 : idx;

            SlPopupOpacity.Value = Math.Round(Math.Clamp(r.PopupOpacity <= 0 ? 1 : r.PopupOpacity, 0.55, 1.0) * 100);
            SlPopupFont.Value = Math.Round(Math.Clamp(r.PopupFontScale <= 0 ? 1 : r.PopupFontScale, 0.8, 1.8) * 100);

            var texts = PopupColorOptions();
            CbPopupText.ItemsSource = texts;
            CbPopupText.SelectedItem = EnsureNotifColor(texts, string.IsNullOrWhiteSpace(r.PopupTextColor) ? "#1B2836" : r.PopupTextColor);

            var cards = PopupColorOptions();
            CbPopupCard.ItemsSource = cards;
            CbPopupCard.SelectedItem = EnsureNotifColor(cards, string.IsNullOrWhiteSpace(r.PopupCardColor) ? "#FFFFFF" : r.PopupCardColor);
        }
        finally
        {
            _popupStyleReady = true;
            UpdatePopupStyleLabels();
        }
    }

    private string SelectedPopupStyleKey()
    {
        int i = CbPopupStyle?.SelectedIndex ?? 0;
        return i >= 0 && i < ReminderVisualStyle.Presets.Length ? ReminderVisualStyle.Presets[i].Key : "classic";
    }

    private void UpdatePopupStyleLabels()
    {
        if (TxtPopupOpacity != null) TxtPopupOpacity.Text = $"{SlPopupOpacity.Value:0}%";
        if (TxtPopupFont != null) TxtPopupFont.Text = $"{SlPopupFont.Value:0}%";

        // 自定义颜色只在「自定义」风格下有意义：变灰但不隐藏，用户能看到还有这两个选项
        bool custom = SelectedPopupStyleKey() == "custom";
        if (WrapPopupCustom != null)
        {
            WrapPopupCustom.IsEnabled = custom;
            WrapPopupCustom.Opacity = custom ? 1.0 : 0.45;
        }
    }

    private void PopupStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_popupStyleReady) return;
        UpdatePopupStyleLabels();
        SaveReminderUi();
    }

    private void PopupStyle_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_popupStyleReady) return;
        UpdatePopupStyleLabels();
        SaveReminderUi();
    }

    /// <summary>预览：先把当前界面值落盘，再用真实提醒窗口弹一次（看到的就是实际效果）。</summary>
    private void BtnPopupPreview_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SaveReminderUi();
            var r = Store.LoadSettings().Reminder ?? new ScheduleCore.Models.ReminderSettings();
            ScheduleChangeWatcher.Preview(r);
            TxtStatus.Text = r.ChangeFullScreen
                ? "已按当前外观弹一次全屏预览（点任意处或几秒后自动关闭）。"
                : "已按当前外观弹一次小窗预览（几秒后自动消失）。";
        }
        catch (Exception ex) { TxtStatus.Text = "预览失败：" + ex.Message; }
    }

    private void BtnPopupTextPick_Click(object sender, RoutedEventArgs e) => PickPopupColor(text: true);

    private void BtnPopupCardPick_Click(object sender, RoutedEventArgs e) => PickPopupColor(text: false);

    /// <summary>系统取色器：取到的色补进下拉（下次打开还在），取消则保持原样。</summary>
    private void PickPopupColor(bool text)
    {
        var cb = text ? CbPopupText : CbPopupCard;
        if (cb == null) return;

        var cur = cb.SelectedItem as NotifColorOption;
        if (!EditorStyleOptions.TryPickColor(cur?.Hex, out string hex))
        {
            TxtStatus.Text = "没有取到颜色，保持原样。";
            return;
        }

        var list = cb.ItemsSource as List<NotifColorOption> ?? PopupColorOptions();
        var opt = EnsureNotifColor(list, hex);

        _popupStyleReady = false;
        try
        {
            cb.ItemsSource = null;
            cb.ItemsSource = list;
            cb.SelectedItem = opt;
        }
        finally { _popupStyleReady = true; }

        SaveReminderUi();
    }

    /// <summary>「调整小窗位置与大小」：开一个和真实提醒一模一样的小窗，拖完保存。</summary>
    private void BtnPopupLayout_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            var r = s.Reminder ??= new ReminderSettings();

            var w = new ReminderPopup(interactive: true);
            w.BeginLayoutEdit(r, saved =>
            {
                try
                {
                    var s2 = Store.LoadSettings();
                    s2.Reminder ??= new ReminderSettings();
                    s2.Reminder.PopupScale = saved.PopupScale;
                    s2.Reminder.PopupLeft = saved.PopupLeft;
                    s2.Reminder.PopupTop = saved.PopupTop;
                    Store.SaveSettings(s2);
                    UpdatePopupLayoutText(s2.Reminder);
                    TxtStatus.Text = "已保存提醒小窗的位置与大小。";
                }
                catch (Exception ex) { TxtStatus.Text = "保存小窗位置失败：" + ex.Message; }
            });
        }
        catch (Exception ex) { TxtStatus.Text = "打开小窗调整失败：" + ex.Message; }
    }

    /// <summary>把当前小窗位置与大小写成一句人话（顶部居中 / 已自定义 · 缩放百分比）。</summary>
    private void UpdatePopupLayoutText(ReminderSettings? r)
    {
        if (TxtPopupLayout == null) return;
        double s = r != null && r.PopupScale > 0 ? r.PopupScale : 1;
        string where = r?.PopupLeft is double && r?.PopupTop is double ? "已自定义位置" : "右下角";
        TxtPopupLayout.Text = $"当前：{where} · {s * 100:0}%";
    }

    private void UpdateVoiceLabels()
    {
        if (TxtVoiceRate != null) TxtVoiceRate.Text = SlVoiceRate.Value switch
        {
            0 => "正常",
            > 0 => $"偏快 +{SlVoiceRate.Value:0}",
            _ => $"偏慢 {SlVoiceRate.Value:0}"
        };
        if (TxtVoiceVolume != null) TxtVoiceVolume.Text = $"{SlVoiceVolume.Value:0}%";
    }

    private void UpdateVoiceEnabledUi()
    {
        bool on = ChkRemindVoice.IsChecked == true;
        var vis = on ? Visibility.Visible : Visibility.Collapsed;
        if (CbRemindVoice != null) CbRemindVoice.IsEnabled = on;
        if (BtnVoiceTest != null) BtnVoiceTest.IsEnabled = on;
        if (SlVoiceRate != null) SlVoiceRate.IsEnabled = on;
        if (SlVoiceVolume != null) SlVoiceVolume.IsEnabled = on;
        if (TxtVoiceRate != null) TxtVoiceRate.Visibility = vis;
        if (TxtVoiceVolume != null) TxtVoiceVolume.Visibility = vis;
    }

    private void RemindSetting_Changed(object sender, RoutedEventArgs e)
    {
        UpdateVoiceEnabledUi();
        SaveReminderUi();
    }

    private void RemindSetting_TextChanged(object sender, TextChangedEventArgs e) => SaveReminderUi();

    private void RemindVoice_Selected(object sender, SelectionChangedEventArgs e) => SaveReminderUi();

    private void RemindVoice_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtVoiceRate == null || TxtVoiceVolume == null) return;
        UpdateVoiceLabels();
        SaveReminderUi();
    }

    private void BtnVoiceTest_Click(object sender, RoutedEventArgs e)
    {
        VoiceSpeaker.Speak("第3节 语文 即将上课，请回座位准备", SelectedVoiceName(), (int)SlVoiceRate.Value, (int)SlVoiceVolume.Value, VoiceSource.Preview);
        TxtStatus.Text = "已试听语音播报（若没听到声音，请检查系统音量或安装中文语音包）。";
    }

    /// <summary>
    /// r265：播报条只在真有播报会话时在屏，平时"什么都没有"是正常现象。
    /// 这里就地念一句例句，让管理员不用等真实变更单就能看到那条子、试单击与长按。
    /// </summary>
    private void BtnVoiceBarPreview_Click(object sender, RoutedEventArgs e)
    {
        VoiceSpeaker.Speak("这是一次播报预览。屏幕顶部这条小条会在播报期间一直显示，单击停这一句，长按静音到下课。",
            SelectedVoiceName(), (int)SlVoiceRate.Value, (int)SlVoiceVolume.Value, VoiceSource.Preview);
        TxtStatus.Text = "已开始播报预览：屏幕顶部应出现「正在播报」小条，点一下停这一句、按住 600ms 静音到下课。若没出现，检查「播报时显示顶部播报条」是否已保存勾选，以及是否正处于贴桌面沉底 / 全屏裁决窗。";
    }

    private string SelectedVoiceName()
    {
        string v = CbRemindVoice.SelectedItem as string ?? "";
        return v.StartsWith("（") ? "" : v;
    }

    private void SaveReminderUi()
    {
        if (!_remindReady) return;
        try
        {
            var s = Store.LoadSettings();
            s.Reminder ??= new ScheduleCore.Models.ReminderSettings();
            var r = s.Reminder;
            r.Enabled = ChkRemindEnabled.IsChecked == true;

            SaveReminderProfile(r.ClassStart, ChkCsOn, TxtCsLead, TxtCsTitle, TxtCsDetail, TxtCsVoice, TxtCsDanmaku);
            SaveReminderProfile(r.ClassEnd, ChkCeOn, TxtCeLead, TxtCeTitle, TxtCeDetail, TxtCeVoice, TxtCeDanmaku);
            SaveReminderProfile(r.AfterSchool, ChkAsOn, TxtAsLead, TxtAsTitle, TxtAsDetail, TxtAsVoice, TxtAsDanmaku);

            r.DisplaySeconds = ParseSeconds(TxtRemindSeconds.Text);
            r.PlaySound = ChkRemindSound.IsChecked == true;

            r.ChangeEnabled = ChkChangeOn.IsChecked == true;
            r.ChangeFullScreen = ChkChangeFull.IsChecked == true;
            r.ChangeVoice = ChkChangeVoice.IsChecked == true;
            r.ChangeSeconds = ParseRange(TxtChangeSeconds.Text, 1, 60, 15);
            r.ChangeStatusMinutes = ParseRange(TxtChangeStatusMin.Text, 1, 120, 10);
            r.ChangeDelayMinutes = ParseRange(TxtChangeDelay.Text, 0, 60, 2);
            UpdateChangeDelayHint(r.ChangeDelayMinutes);

            // 提示外观（小窗 + 全屏共用）
            r.PopupStyle = SelectedPopupStyleKey();
            r.PopupOpacity = Math.Round(Math.Clamp(SlPopupOpacity.Value / 100.0, 0.55, 1.0), 2);
            r.PopupFontScale = Math.Round(Math.Clamp(SlPopupFont.Value / 100.0, 0.8, 1.8), 2);
            r.PopupCardColor = (CbPopupCard.SelectedItem as NotifColorOption)?.Hex ?? "";
            r.PopupTextColor = (CbPopupText.SelectedItem as NotifColorOption)?.Hex ?? "";

            r.VoiceEnabled = ChkRemindVoice.IsChecked == true;
            r.VoiceName = SelectedVoiceName();
            r.VoiceRate = (int)SlVoiceRate.Value;
            r.VoiceVolume = (int)SlVoiceVolume.Value;
            Store.SaveSettings(s);
        }
        catch { }
    }

    private static int ParseNonNeg(string? text)
        => int.TryParse(text?.Trim(), out var v) && v >= 0 && v <= 3600 ? v : 0;

    private static int ParseSeconds(string? text)
        => int.TryParse(text?.Trim(), out var v) && v >= 3 && v <= 60 ? v : 8;

    /// <summary>解析有范围的整数设置；空或越界时返回默认值（避免用户删空输入框就把设置归零）。</summary>
    private static int ParseRange(string? text, int min, int max, int fallback)
        => int.TryParse(text?.Trim(), out var v) && v >= min && v <= max ? v : fallback;

    /// <summary>
    /// 把「上课中发生变化，延后到下课 N 分钟」的当前生效值直接显示在输入框下方。
    /// <para>用户反馈"设了 2 分钟，上课时却立刻弹窗"——实际是输入框被填成了 0（0 = 立即弹）。
    /// 光看数字 0 不直观，这里给一句人话，让设置是否生效一眼可见。</para>
    /// </summary>
    private void UpdateChangeDelayHint(int minutes)
    {
        if (TxtChangeDelayHint == null) return;
        if (minutes <= 0)
        {
            TxtChangeDelayHint.Text = "当前：0 分钟 = 上课时间也会立即弹窗（课堂上会打断教学，建议填 2）";
            TxtChangeDelayHint.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B));   // 红：提醒这是"不延迟"
        }
        else
        {
            TxtChangeDelayHint.Text = $"当前：上课中发生变化时，延后到该节下课 {minutes} 分钟后再弹窗";
            TxtChangeDelayHint.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32));   // 绿：已按设置生效
        }
    }

    /// <summary>用户中心的三个登录偏好勾选联动：自动登录必须有密码；取消记住密码则自动登录一并取消。</summary>
    private void UserLoginPref_Changed(object sender, RoutedEventArgs e)
    {
        if (ChkAutoLogin == null || ChkRememberPwd == null) return;

        if (ChkAutoLogin.IsChecked == true && ChkRememberPwd.IsChecked != true)
            ChkRememberPwd.IsChecked = true;

        if (ChkRememberPwd.IsChecked != true && ChkAutoLogin.IsChecked == true)
            ChkAutoLogin.IsChecked = false;
    }

    private void BtnToggleSch_Click(object sender, RoutedEventArgs e)
    {
        if (_schOn) HideScheduleWin(); else ShowScheduleWin();
    }

    private void BtnToggleNot_Click(object sender, RoutedEventArgs e)
    {
        if (_notOn) HideNotificationWin(); else ShowNotificationWin();
    }

    /// <summary>
    /// 「显示设置 → 黑板」的开关：一键把全部黑板打开 / 收起。
    /// <para>★ 收起只是关窗口，配置与笔迹都留着 —— 这是黑板一贯的语义（同窗口上的 ✕），
    /// 真正的「删掉这块板」在「黑板管理…」里。</para>
    /// </summary>
    private void BtnToggleBoard_Click(object sender, RoutedEventArgs e)
    {
        if (!BoardModuleOn())
        {
            TxtStatus.Text = "黑板模块未启用，可在「设置 → 模块管理」里打开。";
            return;
        }
        try
        {
            if (DoodleBoardService.AnyOpen)
            {
                DoodleBoardService.HideAllOpen();
                TxtStatus.Text = "已收起黑板（内容与笔迹都留着，下次点「黑板：开」就回来）。";
            }
            else
            {
                DoodleBoardService.ShowAll();
                TxtStatus.Text = "已打开黑板，共 " + DoodleBoardService.Open.Count + " 块。";
            }
            UpdateToggleLabels();
            RefreshDoodleTrayMenu();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换黑板失败：" + ex.Message;
        }
    }

    private void BtnBoardManager_Click(object sender, RoutedEventArgs e)
    {
        if (!BoardModuleOn())
        {
            TxtStatus.Text = "黑板模块未启用，可在「设置 → 模块管理」里打开。";
            return;
        }
        OpenDoodleManager();
        UpdateToggleLabels();
    }

    /// <summary>
    /// 「显示设置 → 黑板」这几个控件的回显（Window_Loaded 与诊断共用一条）。
    /// <para>★ 两个勾选有从属关系：不「自动打开」就谈不上「先收成板名条」，后者置灰。</para>
    /// </summary>
    private void SyncBoardStartOptions(AppSettings settings)
    {
        if (ChkBoardRestore != null) ChkBoardRestore.IsChecked = settings.DoodleRestoreOnStart;
        if (ChkBoardStartMin != null)
        {
            ChkBoardStartMin.IsChecked = settings.DoodleStartCollapsed;
            ChkBoardStartMin.IsEnabled = settings.DoodleRestoreOnStart;
        }
        if (BtnToggleBoard != null)
            BtnToggleBoard.Content = DoodleBoardService.AnyOpen ? "黑板：开" : "黑板：关";
    }

    /// <summary>诊断用：窗口没 Show 时 Loaded 不会触发，这里手动回显一次（与真机同一份代码）。</summary>
    internal void DiagSyncBoardStartOptions() => SyncBoardStartOptions(Store.LoadSettings());

    /// <summary>启动时是否自动打开黑板（写进 DoodleRestoreOnStart）。</summary>
    private void ChkBoardRestore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.DoodleRestoreOnStart = ChkBoardRestore.IsChecked == true;
            Store.SaveSettings(s);

            if (ChkBoardStartMin != null) ChkBoardStartMin.IsEnabled = s.DoodleRestoreOnStart;
            TxtStatus.Text = s.DoodleRestoreOnStart
                ? "下次启动会自动打开上次没关的黑板。"
                : "下次启动黑板保持关闭，要用时在这里点「黑板：开」。";
        }
        catch { /* 存不上就下次再设 */ }
    }

    /// <summary>启动时是否先收成板名条（写进 DoodleStartCollapsed）。</summary>
    private void ChkBoardStartMin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.DoodleStartCollapsed = ChkBoardStartMin.IsChecked == true;
            Store.SaveSettings(s);
            TxtStatus.Text = s.DoodleStartCollapsed
                ? "下次启动黑板只露出板名条，点「展开」才铺满。"
                : "下次启动黑板按上次的大小铺开。";
        }
        catch { }
    }

    private void BtnToggleHw_Click(object sender, RoutedEventArgs e)
    {
        if (_hwOn) HideHomeworkWin(); else ShowHomeworkWin();
    }

    private void BtnToggleMs_Click(object sender, RoutedEventArgs e)
    {
        if (_msOn) HideMissingWin(); else ShowMissingWin();
    }

    private void BtnToggleCd_Click(object sender, RoutedEventArgs e)
    {
        if (_cdOn) HideCountdownWin(); else ShowCountdownWin();
    }

    private void BtnToggleDuty_Click(object sender, RoutedEventArgs e)
    {
        if (_dutyOn) HideDutyWin(); else ShowDutyWin();
    }

    private void BtnEditCountdown_Click(object sender, RoutedEventArgs e) => OpenCountdownEditor();

    private void BtnEditDuty_Click(object sender, RoutedEventArgs e) => OpenDutyEditor();

    // ---------- 缺交作业名单（独立便签，内容 / 格式 / 主题都在弹窗里改） ----------
    private void ReloadMissing()
    {
        try
        {
            var mb = Store.LoadMissingBoard();   // 首次调用会从 homework.json 迁移旧缺交数据
            ImgMsPreview.Source = BackdropRenderer.RenderMissingPreview(mb, 320, 380);
        }
        catch { }
        UpdateMsWpButton();
    }

    // ---------- 便签管理页另外四张预览卡 ----------
    /// <summary>倒计时便签预览：与桌面背景 / 悬浮便签同一套卡片渲染。</summary>
    private void ReloadCountdownPreview()
    {
        try
        {
            var board = Store.LoadCountdown();
            ImgCdPreview.Source = BackdropRenderer.RenderCountdownPreview(board, 320, 380);
        }
        catch { }
    }

    /// <summary>值日名单便签预览。</summary>
    private void ReloadDutyPreview()
    {
        try
        {
            var board = Store.LoadDuty();
            ImgDutyPreview.Source = BackdropRenderer.RenderDutyPreview(board, 320, 380);
        }
        catch { }
    }

    /// <summary>通知公告便签预览：与悬浮便签一样只画未撤下、未过期的通知。</summary>
    private void ReloadNoticePreview()
    {
        try
        {
            var live = NoticeWindow.LiveForBoard();
            ImgNoticePreview.Source = BackdropRenderer.RenderNoticePreview(live, 320, 380);
        }
        catch { }
    }

    /// <summary>自定义便签预览：多张时取第一张，单张可见性仍在编辑窗里控制。</summary>
    private void ReloadCustomPreview()
    {
        try
        {
            if (ImgCustomPreview == null) return;
            var note = Store.LoadSettings().CustomNotes?.FirstOrDefault();
            if (note != null)
            {
                ImgCustomPreview.Source = BackdropRenderer.RenderCustomNotePreview(note, 320, 380);
                ImgCustomPreview.Visibility = Visibility.Visible;
                if (TxtCustomEmpty != null) TxtCustomEmpty.Visibility = Visibility.Collapsed;
            }
            else
            {
                ImgCustomPreview.Source = null;
                ImgCustomPreview.Visibility = Visibility.Collapsed;
                if (TxtCustomEmpty != null) TxtCustomEmpty.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    /// <summary>自定义便签总开关：任一张显示时一键全隐；全隐时一键全显。</summary>
    private void BtnToggleCustomAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            var notes = s.CustomNotes ?? new System.Collections.Generic.List<CustomNote>();
            if (notes.Count == 0)
            {
                TxtStatus.Text = "还没有自定义便签，请先点「新增 / 编辑…」。";
                return;
            }
            bool anyVisible = notes.Any(n => n.Visible);
            foreach (var n in notes) n.Visible = !anyVisible;
            Store.SaveSettings(s);
            foreach (var n in notes)
            {
                if (n.Visible) ShowCustomNote(n.Id);
                else HideCustomNote(n.Id, forceClose: true);
            }
            ReloadCustomPreview();
            UpdateToggleLabels();
            AppEvents.RaiseCustomNoteChanged();
        }
        catch (Exception ex) { TxtStatus.Text = "切换自定义便签失败：" + ex.Message; }
    }

    private void BtnEditMs_Click(object sender, RoutedEventArgs e) => EditMissingLocal();

    /// <summary>编辑本班缺交名单：内容页按钮与教室机工作台「缺交名单」卡头「编辑 ›」共用。</summary>
    private void EditMissingLocal()
    {
        string showClass = CurrentDisplayClass();
        if (!BoardSyncService.CanEditLocalBoard(showClass))
        {
            TxtStatus.Text = UserSession.DenyEditBoard(showClass);
            return;
        }
        try
        {
            var dlg = new MissingEditWindow(Store.LoadMissingBoard());
            if (dlg.ShowDialog() != true) return;

            var saved = dlg.BuildBoard();
            Store.SaveMissingBoard(saved);
            string? writeErr = Store.LastWriteError;
            if (writeErr != null)
            {
                TxtStatus.Text = "⚠ 缺交名单没有保存：" + writeErr + "（改动只在内存里，请检查账号与磁盘权限后重试）";
                return;
            }

            // ★ 同作业公示：壁纸由 MissingChanged 的 1.2s 防抖订阅负责，不在确认链里同步渲染
            ReloadMissing();
            AppEvents.RaiseMissingChanged();
            AppEvents.RaiseBackdropChanged();
            TxtStatus.Text = "缺交作业名单已更新（共 " + saved.LiveCount + " 条记录）";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打开缺交名单编辑失败：" + ex.Message;
        }
    }

    /// <summary>同步「缺交名单 → 桌面背景」按钮状态。</summary>
    private void UpdateMsWpButton()
    {
        if (BtnMsWp == null) return;
        bool on = (Store.LoadSettings().Backdrop ?? new BackdropSettings()).ShowMissing;
        BtnMsWp.Content = on ? "缺交→桌面背景：开" : "缺交→桌面背景：关";
        BtnMsWp.Background = on
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3))
            : System.Windows.Media.Brushes.White;
        BtnMsWp.Foreground = on ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Black;
    }

    private void BtnMsWp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BackdropService.ToggleMissing(out string msg);
            TxtStatus.Text = msg;
            UpdateMsWpButton();
            UpdateTrayMenuState();
            AppEvents.RaiseBackdropChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换缺交名单桌面背景失败：" + ex.Message;
        }
    }

    // ---------- 自定义便签（用户自建自由内容） ----------
    private readonly System.Collections.Generic.Dictionary<string, CustomNoteWindow> _customWins = new();

    private void BtnToggleCustom_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string id) return;
        try
        {
            var s = Store.LoadSettings();
            var n = s.CustomNotes.FirstOrDefault(x => x.Id == id);
            if (n == null) return;
            n.Visible = !n.Visible;
            Store.SaveSettings(s);
            if (n.Visible) ShowCustomNote(id); else HideCustomNote(id);
        }
        catch (Exception ex) { TxtStatus.Text = "切换自定义便签失败：" + ex.Message; }
    }

    /// <summary>
    /// 「＋ 新增 / 编辑自定义便签」：单一入口。
    /// 还没有便签时先新建一张并立即打开编辑窗口（此时便签窗口临时取消置顶，避免挡住对话框）；
    /// 已有便签时直接打开编辑窗口，可在窗口内切换 / 新建 / 删除。
    /// </summary>
    private void BtnCustomNote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.CustomNotes ??= new System.Collections.Generic.List<CustomNote>();

            CustomNote? target = null;
            bool isNew = s.CustomNotes.Count == 0;
            if (isNew)
            {
                target = new CustomNote
                {
                    Title = "自定义便签",
                    Content = "",
                    Theme = "plain",
                    Visible = true,
                    UpdatedAt = DateTime.Now
                };
                s.CustomNotes.Add(target);
                Store.SaveSettings(s);
            }
            else
            {
                target = s.CustomNotes.FirstOrDefault();
            }
            if (target == null) return;

            // 先把便签窗口显示出来，再临时取消置顶，保证编辑对话框在最前面
            var win = ShowCustomNote(target.Id);
            if (win != null) win.Topmost = false;

            var dlg = new CustomNoteEditWindow(target.Id) { Owner = this };
            bool ok = dlg.ShowDialog() == true;

            // 恢复置顶状态（按便签自身设置）
            if (win != null)
            {
                var after = Store.LoadSettings().CustomNotes.FirstOrDefault(x => x.Id == target.Id);
                win.Topmost = after?.TopMost ?? true;
            }

            var s2 = Store.LoadSettings();
            // 取消新建且内容仍为空：回收这张空便签，避免留下空白窗口
            if (!ok && isNew)
            {
                var n = s2.CustomNotes.FirstOrDefault(x => x.Id == target.Id);
                if (n != null && string.IsNullOrWhiteSpace(n.Content) && string.IsNullOrWhiteSpace(n.Title))
                {
                    s2.CustomNotes.RemoveAll(x => x.Id == target.Id);
                    Store.SaveSettings(s2);
                    HideCustomNote(target.Id, forceClose: true);
                }
            }

            // 编辑窗口里可能新建了其它便签：把需要显示的都显示出来
            foreach (var n in Store.LoadSettings().CustomNotes)
                if (n.Visible && !_customWins.ContainsKey(n.Id)) ShowCustomNote(n.Id);

            TxtStatus.Text = ok ? "自定义便签已保存。" : "";
        }
        catch (Exception ex) { TxtStatus.Text = "自定义便签操作失败：" + ex.Message; }
    }

    /// <summary>显示指定自定义便签的悬浮窗，返回该窗口（便于临时调整置顶）。</summary>
    private CustomNoteWindow? ShowCustomNote(string id)
    {
        if (_customWins.TryGetValue(id, out var existing))
        {
            if (!existing.IsVisible) existing.Show();
            FloatingHelper.ClampToScreen(existing);
            FloatingHelper.BringToFront(existing);
            return existing;
        }
        var win = new CustomNoteWindow(id);
        win.Closed += (_, _) =>
        {
            _customWins.Remove(id);
            var s = Store.LoadSettings();
            var n = s.CustomNotes.FirstOrDefault(x => x.Id == id);
            if (n != null) { n.Visible = false; Store.SaveSettings(s); }
        };
        _customWins[id] = win;
        win.Show();
        FloatingHelper.ClampToScreen(win);
        FloatingHelper.BringToFront(win);
        return win;
    }

    private void HideCustomNote(string id, bool forceClose = false)
    {
        if (_customWins.TryGetValue(id, out var win))
        {
            if (forceClose) win.Close(); else win.Hide();
            _customWins.Remove(id);
        }
    }

    private void OnCustomNoteChanged(string? id)
    {
        // 浮动窗已各自刷新；这里只同步便签管理页的预览与总开关文案。
        ReloadCustomPreview();
        UpdateToggleLabels();
    }

    // ================= r254 外观组（索引 10~13） =================
    // 为什么从「布局设置…」那个模态弹窗搬成一节一页：
    //   ① 弹窗藏在「设置 → 显示设置」那一排小按钮里，老师根本找不到；
    //   ② 它是模态的：调透明度时要看底下悬浮窗变没变，得先点「保存并应用」再关窗才知道结果。
    // 现在四件事各占一页，控件一改就写盘 + 立刻生效（没有保存按钮）。
    // ★ 旧 LayoutWindow 保留，但界面入口全部改到这里；它只剩诊断与老调用路径在用。

    /// <summary>灌数据期间控件事件一律忽略（否则 Load 的赋值会被当成用户改动去写盘）。</summary>
    private bool _lpLoading;

    /// <summary>滑杆落盘防抖：拖动过程只让悬浮窗看到效果，手停下来才写 settings.json。</summary>
    private DispatcherTimer? _lpSaveTimer;

    /// <summary>桌面背景节已按设置填好（防止重灌时把赋值当成用户勾选）。</summary>
    private bool _lpWpReady;
    private DispatcherTimer? _lpWpSaveTimer;
    private DispatcherTimer? _lpWpApplyTimer;

    /// <summary>桌面背景页「自定义便签」勾选框：便签 Id → 控件。</summary>
    private readonly Dictionary<string, System.Windows.Controls.CheckBox> _lpNoteChecks = new();

    /// <summary>「布局设置…」（显示设置页那枚旧按钮）现在只是跳转：外观 → 课表悬浮窗。</summary>
    private void BtnLayout_Click(object sender, RoutedEventArgs e) => OpenAppearancePage(10);

    /// <summary>跳到外观组某一页：10 课表悬浮窗 / 11 通知悬浮窗 / 12 桌面背景 / 13 贴桌面。</summary>
    private void OpenAppearancePage(int index)
    {
        ApplyNavGroup(6, false);
        if (MainTabs != null)
            MainTabs.SelectedIndex = Math.Clamp(index, 0, MainTabs.Items.Count - 1);
        ApplySubNavHighlight(6);
    }

    /// <summary>按当前设置把四页的控件填一遍（进入外观组时调）。</summary>
    private void LpLoadAll()
    {
        // XAML 还没把四页的控件建完时（InitializeComponent 期间 SelectionChanged 会先响）直接跳过：
        // 真正的装载由 InitNavShell / 切页触发，这里只需要不抛异常。
        if (LpSchOpacity == null || LpNotSpeed == null || LpWpSchedule == null || LpTxtDeskPinReserve == null)
            return;

        _lpLoading = true;
        try
        {
            var s = Store.LoadSettings();

            var sl = s.ScheduleLayout;
            LpSchOpacity.Value = sl.Opacity;
            LpSchOverlay.Value = sl.OverlayOpacity;
            LpSchTop.IsChecked = sl.TopMost;
            LpSchClick.IsChecked = sl.ClickThrough;
            LpSchHide.IsChecked = sl.AutoHide;
            LpSchClassHide.IsChecked = sl.AutoHideDuringClass;
            LpSchPeek.Value = Math.Clamp(sl.EdgePeek, LpSchPeek.Minimum, LpSchPeek.Maximum);
            LpSchEdge.Value = Math.Clamp(sl.EdgeTrigger, LpSchEdge.Minimum, LpSchEdge.Maximum);

            var nl = s.NotificationLayout;
            LpNotSpeed.Value = nl.MarqueeSpeed;
            LpNotOpacity.Value = nl.Opacity;
            LpNotOverlay.Value = nl.OverlayOpacity;
            LpNotTop.IsChecked = nl.TopMost;
            LpNotClick.IsChecked = nl.ClickThrough;
            LpNotHoverFade.IsChecked = nl.HoverFade;
            LpNotCountdownBadge.IsChecked = nl.ShowCountdownBadge;
            LpNotHide.IsChecked = nl.AutoHide;
            LpNotClassHide.IsChecked = nl.AutoHideDuringClass;
            LpNotPeek.Value = Math.Clamp(nl.EdgePeek, LpNotPeek.Minimum, LpNotPeek.Maximum);
            LpNotEdge.Value = Math.Clamp(nl.EdgeTrigger, LpNotEdge.Minimum, LpNotEdge.Maximum);

            // 贴桌面：与旧弹窗同一套「没设过就按机型默认」口径
            LpChkDeskPinEnable.IsChecked = s.DeskPinEnabled;
            LpChkDeskPinAutoStart.IsChecked = s.DeskPinAutoStart;
            LpChkDeskPinAvoidIcons.IsChecked = s.DeskPinAvoidIcons;
            LpTxtDeskPinReserve.Text = s.DeskPinIconReserveDip > 0
                ? ((int)Math.Round(s.DeskPinIconReserveDip)).ToString() : "0";
            LpChkDeskPinPassthrough.IsChecked = s.DeskPinPassthrough;
            LpChkDeskPinLock.IsChecked = s.DeskPinLockOnEnter;
            LpChkDeskPinRelock.IsChecked = s.DeskPinRelockOnIdleSet
                ? s.DeskPinRelockOnIdle
                : BoardSyncService.IsClassroomMachine;
            bool hold = !string.Equals(s.DeskPinUnlockMode, "confirm", StringComparison.OrdinalIgnoreCase);
            LpRbDeskPinUnlockHold.IsChecked = hold;
            LpRbDeskPinUnlockConfirm.IsChecked = !hold;
            LpChkDeskPinRestore.IsChecked = s.DeskPinRestoreOnShowDesktop;
            LpChkDeskPinCollapse.IsChecked = ShouldCollapseOnDeskPin(BoardSyncService.IsClassroomMachine, s);
            LpChkDeskPinAnnounce.IsChecked = s.DeskPinTopAnnounce;
            SelectComboByTag(LpCbDeskPinAnnounceSize, s.DeskPinAnnounceFontSize.ToString());
            _lpAnnounceColor = s.DeskPinAnnounceColor ?? "";
            UpdateLpAnnounceColorSwatch();
            LpRbDeskAboveIcons.IsChecked = !string.Equals(s.DeskPinLayer, "belowIcons", StringComparison.OrdinalIgnoreCase);
        }
        finally { _lpLoading = false; }

        UpdateLpHoverFadeEnabled();
        UpdateLpLabels();
        LpReloadBackdrop(Store.LoadSettings());
    }

    /// <summary>界面 → 设置对象。<paramref name="withDeskPin"/> 为 false 时不碰贴桌面那几项：
    /// 拖课表透明度不该顺便把「重新锁定 / 收窄外壳」标成"用户亲手设过"（那会让机型默认失效）。</summary>
    private void LpSyncTo(AppSettings s, bool withDeskPin)
    {
        var sl = s.ScheduleLayout;
        sl.Opacity = LpSchOpacity.Value;
        sl.OverlayOpacity = LpSchOverlay.Value;
        sl.TopMost = LpSchTop.IsChecked == true;
        sl.ClickThrough = LpSchClick.IsChecked == true;
        sl.AutoHide = LpSchHide.IsChecked == true && !sl.ClickThrough;
        sl.AutoHideDuringClass = LpSchClassHide.IsChecked == true && !sl.ClickThrough;
        sl.EdgePeek = LpSchPeek.Value;
        sl.EdgeTrigger = LpSchEdge.Value;

        var nl = s.NotificationLayout;
        // 字幕字号不在这里写：它唯一的入口是「内容 → 通知公告」的字号下拉（12~96 档）
        nl.MarqueeSpeed = LpNotSpeed.Value;
        nl.Opacity = LpNotOpacity.Value;
        nl.OverlayOpacity = LpNotOverlay.Value;
        nl.TopMost = LpNotTop.IsChecked == true;
        nl.ClickThrough = LpNotClick.IsChecked == true;
        nl.HoverFade = LpNotHoverFade.IsChecked == true;
        nl.ShowCountdownBadge = LpNotCountdownBadge.IsChecked == true;
        nl.AutoHide = LpNotHide.IsChecked == true && !nl.ClickThrough;
        // 「上课时间自动隐藏」与「鼠标穿透」可以同时成立；真正互斥的只有「自动靠边隐藏」
        nl.AutoHideDuringClass = LpNotClassHide.IsChecked == true;
        nl.EdgePeek = LpNotPeek.Value;
        nl.EdgeTrigger = LpNotEdge.Value;

        if (!withDeskPin) return;

        s.DeskPinEnabled = LpChkDeskPinEnable.IsChecked == true;
        s.DeskPinAutoStart = LpChkDeskPinAutoStart.IsChecked == true;
        s.DeskPinAvoidIcons = LpChkDeskPinAvoidIcons.IsChecked == true;
        double reserve = 0;
        double.TryParse(LpTxtDeskPinReserve.Text?.Trim(), out reserve);
        s.DeskPinIconReserveDip = Math.Clamp(reserve, 0, 640);
        s.DeskPinPassthrough = LpChkDeskPinPassthrough.IsChecked == true;
        s.DeskPinLockOnEnter = LpChkDeskPinLock.IsChecked == true;
        s.DeskPinRelockOnIdle = LpChkDeskPinRelock.IsChecked == true;
        s.DeskPinRelockOnIdleSet = true;
        s.DeskPinUnlockMode = LpRbDeskPinUnlockConfirm.IsChecked == true ? "confirm" : "hold";
        s.DeskPinRestoreOnShowDesktop = LpChkDeskPinRestore.IsChecked == true;
        s.DeskPinCollapseChrome = LpChkDeskPinCollapse.IsChecked == true;
        s.DeskPinCollapseChromeSet = true;
        s.DeskPinTopAnnounce = LpChkDeskPinAnnounce.IsChecked == true;
        s.DeskPinAnnounceColor = _lpAnnounceColor ?? "";
        s.DeskPinAnnounceFontSize = 0;
        if (LpCbDeskPinAnnounceSize?.SelectedItem is System.Windows.Controls.ComboBoxItem ai
            && int.TryParse(ai.Tag as string, out int afs))
            s.DeskPinAnnounceFontSize = Math.Clamp(afs, 0, 32);
        // 本版只有 aboveIcons；belowIcons 的 RadioButton 是禁用的，不能被存档里的脏值带过去
        s.DeskPinLayer = "aboveIcons";
    }

    /// <summary>滑杆旁的数值 / 说明文字。拖动和重灌都要调，否则第一次进来要动一下才看得到数字。</summary>
    private void UpdateLpLabels()
    {
        // XAML 灌 Minimum 时会先触发一次 ValueChanged：那一刻同节的说明文字还没建出来
        if (TxtLpSchOpacity == null || TxtLpSchEdge == null
            || TxtLpNotSpeed == null || TxtLpNotEdge == null) return;

        TxtLpSchOpacity.Text = $"{LpSchOpacity.Value:0%}";
        TxtLpSchOverlay.Text = $"{LpSchOverlay.Value:0%}";
        TxtLpSchPeek.Text = LpSchPeek.Value <= 0
            ? "0 像素 · 完全移出屏幕（推荐）"
            : $"{LpSchPeek.Value:0} 像素（保留一条可点的细边）";
        TxtLpSchEdge.Text = $"{LpSchEdge.Value:0} 像素";
        TxtLpNotSpeed.Text = $"{LpNotSpeed.Value:0} 像素/秒";
        TxtLpNotOpacity.Text = $"{LpNotOpacity.Value:0%}";
        TxtLpNotOverlay.Text = $"{LpNotOverlay.Value:0%}";
        TxtLpNotPeek.Text = LpNotPeek.Value <= 0
            ? "0 像素 · 完全移出屏幕（推荐）"
            : $"{LpNotPeek.Value:0} 像素（保留一条可点的细边）";
        TxtLpNotEdge.Text = $"{LpNotEdge.Value:0} 像素";
    }

    /// <summary>「移上去变透明」只在「穿透 + 不是靠边隐藏」时有意义，否则等于对着空气点。</summary>
    private void UpdateLpHoverFadeEnabled()
    {
        bool usable = LpNotClick.IsChecked == true && LpNotHide.IsChecked != true;
        LpNotHoverFade.IsEnabled = usable;
        LpNotHoverFade.Content = usable
            ? "鼠标移到通知条上时自动变透明（离开恢复，不挡视线）"
            : "鼠标移到通知条上时自动变透明（需先勾选「鼠标穿透」且不勾「自动靠边隐藏」）";
    }

    /// <summary>滑杆拖动：只让悬浮窗看到效果（内存值），落盘等手停下来。</summary>
    private void LpSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtLpSchOpacity == null || TxtLpNotEdge == null) return;   // XAML 建控件的路上，别当成用户改动
        UpdateLpLabels();
        if (_lpLoading) return;
        try
        {
            var s = Store.LoadSettings();
            LpSyncTo(s, withDeskPin: false);
            // null 会让订阅方自己重新读盘；这里给对象是让拖动「即时可见」而不写盘
            AppEvents.RaiseLayoutChanged(s.ScheduleLayout, s.NotificationLayout);
        }
        catch { }
        LpSaveLater();
    }

    /// <summary>勾选框 / 单选框：立即落盘生效（便宜操作，不必防抖）。</summary>
    private void LpToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_lpLoading) return;
        // 同上的守卫：XAML 里 IsChecked="True" 的按钮会在建控件时提前触发一次
        if (LpSchOpacity == null || LpTxtDeskPinReserve == null) return;
        UpdateLpHoverFadeEnabled();
        LpSaveNow(IsDeskPinControl(sender));
    }

    private static bool IsDeskPinControl(object? sender)
        => sender is FrameworkElement fe
           && (fe.Name.StartsWith("LpChkDeskPin", StringComparison.Ordinal)
               || fe.Name.StartsWith("LpRbDeskPin", StringComparison.Ordinal));

    private void LpTxtDeskPinReserve_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_lpLoading) return;
        LpSaveNow(deskPin: true);
    }

    /// <summary>r270：顶栏公告字号。属于贴桌面那几项（要立刻反映到正在展示的顶栏上）。</summary>
    private void LpCbDeskPinAnnounce_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_lpLoading) return;
        if (LpChkDeskPinAnnounce == null) return;   // 建控件期会提前触发一次
        LpSaveNow(deskPin: true);
    }

    /// <summary>按 Tag 选中下拉项（找不到就退回第一项 = 自动）。</summary>
    private static void SelectComboByTag(System.Windows.Controls.ComboBox? cb, string tag)
    {
        if (cb == null) return;
        foreach (var o in cb.Items)
            if (o is System.Windows.Controls.ComboBoxItem it
                && string.Equals(it.Tag as string, tag, StringComparison.Ordinal))
            {
                cb.SelectedItem = it;
                return;
            }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    /// <summary>r270：顶栏公告文字色（空 = 跟顶栏墨色）。</summary>
    private string _lpAnnounceColor = "";

    private void LpBtnDeskPinAnnounceColor_Click(object sender, RoutedEventArgs e)
    {
        if (EditorStyleOptions.TryPickColor(_lpAnnounceColor, out string hex))
        {
            _lpAnnounceColor = hex;
            UpdateLpAnnounceColorSwatch();
            LpSaveNow(deskPin: true);   // 保存即生效：贴桌面展示态当场换色
        }
    }

    private void LpBtnDeskPinAnnounceColorDef_Click(object sender, RoutedEventArgs e)
    {
        _lpAnnounceColor = "";
        UpdateLpAnnounceColorSwatch();
        LpSaveNow(deskPin: true);
    }

    /// <summary>
    /// 色块预览。空值必须用 SetResourceReference 重新挂回动态资源 ——
    /// 直接写本地色会把「跟主题走」这条链切掉，换主题后预览还是旧色。
    /// </summary>
    private void UpdateLpAnnounceColorSwatch()
    {
        if (LpAnnounceColorSwatch == null) return;
        if (string.IsNullOrWhiteSpace(_lpAnnounceColor))
            LpAnnounceColorSwatch.SetResourceReference(Border.BackgroundProperty, "TitleBarInkBrush");
        else
            LpAnnounceColorSwatch.Background = ThemeHelper.Brush(_lpAnnounceColor, System.Windows.Media.Color.FromRgb(0x1B, 0x28, 0x36));
        if (LpTxtAnnounceColorHint != null)
            LpTxtAnnounceColorHint.Text = string.IsNullOrWhiteSpace(_lpAnnounceColor)
                ? "默认 = 跟顶栏墨色"
                : (_lpAnnounceColor ?? "").ToUpperInvariant();
    }

    /// <summary>350ms 防抖落盘：连续拖滑杆只写一次文件。</summary>
    private void LpSaveLater()
    {
        _lpSaveTimer?.Stop();
        _lpSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _lpSaveTimer.Tick += (_, _) => { _lpSaveTimer?.Stop(); LpSaveNow(deskPin: false); };
        _lpSaveTimer.Start();
    }

    private void LpSaveNow(bool deskPin)
    {
        _lpSaveTimer?.Stop();
        try
        {
            var s = Store.LoadSettings();
            LpSyncTo(s, deskPin);
            Store.SaveSettings(s);
            AppEvents.RaiseLayoutChanged();       // 落盘后让订阅方按新值再走一遍
            if (deskPin) ApplyDeskPinSettingFromUi();   // 贴桌面开关不等重启
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "外观设置没存上：" + ex.Message;
        }
    }

    private void LpResetSchedule_Click(object sender, RoutedEventArgs e)
    {
        var d = new AppSettings().ScheduleLayout;
        _lpLoading = true;
        try
        {
            LpSchOpacity.Value = d.Opacity;
            LpSchOverlay.Value = d.OverlayOpacity;
            LpSchTop.IsChecked = d.TopMost;
            LpSchClick.IsChecked = d.ClickThrough;
            LpSchHide.IsChecked = d.AutoHide;
            LpSchClassHide.IsChecked = d.AutoHideDuringClass;
            LpSchPeek.Value = Math.Clamp(d.EdgePeek, LpSchPeek.Minimum, LpSchPeek.Maximum);
            LpSchEdge.Value = Math.Clamp(d.EdgeTrigger, LpSchEdge.Minimum, LpSchEdge.Maximum);
        }
        finally { _lpLoading = false; }
        UpdateLpLabels();
        LpSaveNow(deskPin: false);
        TxtStatus.Text = "课表悬浮窗已恢复默认。";
    }

    private void LpResetNotice_Click(object sender, RoutedEventArgs e)
    {
        var d = new AppSettings().NotificationLayout;
        _lpLoading = true;
        try
        {
            LpNotSpeed.Value = d.MarqueeSpeed;
            LpNotOpacity.Value = d.Opacity;
            LpNotOverlay.Value = d.OverlayOpacity;
            LpNotTop.IsChecked = d.TopMost;
            LpNotClick.IsChecked = d.ClickThrough;
            LpNotHoverFade.IsChecked = d.HoverFade;
            LpNotCountdownBadge.IsChecked = d.ShowCountdownBadge;
            LpNotHide.IsChecked = d.AutoHide;
            LpNotClassHide.IsChecked = d.AutoHideDuringClass;
            LpNotPeek.Value = Math.Clamp(d.EdgePeek, LpNotPeek.Minimum, LpNotPeek.Maximum);
            LpNotEdge.Value = Math.Clamp(d.EdgeTrigger, LpNotEdge.Minimum, LpNotEdge.Maximum);
        }
        finally { _lpLoading = false; }
        UpdateLpHoverFadeEnabled();
        UpdateLpLabels();
        LpSaveNow(deskPin: false);
        TxtStatus.Text = "通知悬浮窗已恢复默认。";
    }

    private void LpResetDeskPin_Click(object sender, RoutedEventArgs e)
    {
        var d = new AppSettings();
        bool classroom = BoardSyncService.IsClassroomMachine;
        _lpLoading = true;
        try
        {
            LpChkDeskPinEnable.IsChecked = d.DeskPinEnabled;
            LpChkDeskPinAutoStart.IsChecked = d.DeskPinAutoStart;
            LpChkDeskPinAvoidIcons.IsChecked = d.DeskPinAvoidIcons;
            LpTxtDeskPinReserve.Text = "0";
            LpChkDeskPinPassthrough.IsChecked = d.DeskPinPassthrough;
            LpChkDeskPinLock.IsChecked = d.DeskPinLockOnEnter;
            // 没设过的项回到「按机型默认」，不再假装用户亲手设过
            LpChkDeskPinRelock.IsChecked = classroom;
            LpRbDeskPinUnlockHold.IsChecked = true;
            LpRbDeskPinUnlockConfirm.IsChecked = false;
            LpChkDeskPinRestore.IsChecked = d.DeskPinRestoreOnShowDesktop;
            LpChkDeskPinCollapse.IsChecked = classroom;
            LpRbDeskAboveIcons.IsChecked = true;
        }
        finally { _lpLoading = false; }

        try
        {
            var s = Store.LoadSettings();
            LpSyncTo(s, withDeskPin: true);
            s.DeskPinRelockOnIdleSet = false;      // 回到「没设过」
            s.DeskPinCollapseChromeSet = false;
            Store.SaveSettings(s);
            ApplyDeskPinSettingFromUi();
        }
        catch (Exception ex) { TxtStatus.Text = "贴桌面设置没存上：" + ex.Message; }
        TxtStatus.Text = "贴桌面已恢复默认。";
    }

    /// <summary>诊断用：立刻把外观页当前值落盘（跳过 350ms 防抖），返回写盘后的课表透明度。</summary>
    internal double DiagLpCommit(double opacity)
    {
        LpSchOpacity.Value = opacity;
        LpSaveNow(deskPin: false);
        return Store.LoadSettings().ScheduleLayout.Opacity;
    }

    // ---------- 外观 12：桌面背景 ----------
    /// <summary>桌面背景页可见时，壁纸状态变了（托盘 / 排版窗 / 同步）就把勾选重灌一遍。</summary>
    private void OnBackdropChangedOnPage()
    {
        try
        {
            if (MainTabs?.SelectedIndex != 12 || !LpWpSchedule.IsLoaded) return;
            _lpWpReady = false;
            try { LpReloadBackdrop(Store.LoadSettings()); } finally { _lpWpReady = true; }
        }
        catch { }
    }

    private void LpReloadBackdrop(AppSettings s)
    {
        var b = s.Backdrop ?? new BackdropSettings();
        _lpWpReady = false;
        try
        {
            LpWpSchedule.IsChecked = b.ShowSchedule;
            LpWpHomework.IsChecked = b.ShowHomework;
            LpWpMissing.IsChecked = b.ShowMissing;
            LpWpCountdown.IsChecked = b.ShowCountdown;
            LpWpDuty.IsChecked = b.ShowDuty;
            LpWpNotice.IsChecked = b.ShowNotice;
            LpWpOrigin.IsChecked = b.UseOriginWallpaper;

            LpFillThemeCombo(LpCbWpSchTheme, b.ScheduleTheme);
            LpFillThemeCombo(LpCbWpHwTheme, Store.LoadHomework()?.Theme);
            LpFillThemeCombo(LpCbWpMsTheme, Store.LoadMissingBoard().Theme);

            LpBuildNoteCheckboxes(b, s);
        }
        finally { _lpWpReady = true; }
    }

    /// <summary>一张便签一行勾选框：勾上即画到壁纸上。</summary>
    private void LpBuildNoteCheckboxes(BackdropSettings b, AppSettings s)
    {
        _lpNoteChecks.Clear();
        LpWpNotePanel.Children.Clear();

        var notes = s.CustomNotes ?? new List<CustomNote>();
        if (notes.Count == 0) return;

        LpWpNotePanel.Children.Add(new TextBlock
        {
            Text = "自定义便签",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = TryFindResource("InkBrush") as Brush ?? Brushes.Black,
            Margin = new Thickness(0, 2, 0, 2)
        });

        foreach (var n in notes)
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = string.IsNullOrWhiteSpace(n.Title) ? "自定义便签" : n.Title,
                FontSize = 14,
                Margin = new Thickness(0, 2, 0, 0),
                IsChecked = b.EntryOf(n.Id).Visible,
                Tag = n.Id
            };
            cb.Click += LpWpToggle_Changed;
            _lpNoteChecks[n.Id] = cb;
            LpWpNotePanel.Children.Add(cb);
        }
    }

    private static void LpFillThemeCombo(System.Windows.Controls.ComboBox cb, string? key)
    {
        if (cb.ItemsSource == null)
        {
            cb.ItemsSource = HomeworkThemes.Presets
                .Select(t => new
                {
                    t.Name,
                    Background = (Brush)ThemeHelper.Brush(t.Background, System.Windows.Media.Colors.White)
                })
                .ToList();
        }
        cb.SelectedIndex = HomeworkThemes.IndexOf(key);
    }

    private static string LpSelectedThemeKey(System.Windows.Controls.ComboBox cb, string fallback)
    {
        int i = cb.SelectedIndex;
        return i >= 0 && i < HomeworkThemes.Presets.Count ? HomeworkThemes.Presets[i].Key : fallback;
    }

    private bool LpAnyNoteChecked => _lpNoteChecks.Values.Any(cb => cb.IsChecked == true);

    private bool LpAnyBackdropChecked =>
        LpWpSchedule.IsChecked == true || LpWpHomework.IsChecked == true
        || LpWpMissing.IsChecked == true || LpWpCountdown.IsChecked == true
        || LpWpDuty.IsChecked == true || LpWpNotice.IsChecked == true
        || LpAnyNoteChecked;

    /// <summary>把界面上的桌面背景勾选 / 课表主题写进设置文件（不改位置大小 —— 那些由排版窗维护）。</summary>
    private void LpSaveWp()
    {
        try
        {
            var s = Store.LoadSettings();
            s.Backdrop ??= new BackdropSettings();
            s.Backdrop.ShowSchedule = LpWpSchedule.IsChecked == true;
            s.Backdrop.ShowHomework = LpWpHomework.IsChecked == true;
            s.Backdrop.ShowMissing = LpWpMissing.IsChecked == true;
            s.Backdrop.ShowCountdown = LpWpCountdown.IsChecked == true;
            s.Backdrop.ShowDuty = LpWpDuty.IsChecked == true;
            s.Backdrop.ShowNotice = LpWpNotice.IsChecked == true;
            s.Backdrop.UseOriginWallpaper = LpWpOrigin.IsChecked == true;
            s.Backdrop.ScheduleTheme = LpSelectedThemeKey(LpCbWpSchTheme, "blue");
            foreach (var kv in _lpNoteChecks)
                s.Backdrop.EntryOf(kv.Key).Visible = kv.Value.IsChecked == true;
            Store.SaveSettings(s);
        }
        catch (Exception ex) { TxtLpWpStatus.Text = "桌面背景设置没存上：" + ex.Message; }
    }

    private void LpWpToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_lpWpReady) return;
        LpSaveWp();
        LpWpRepaint();
        TxtLpWpStatus.Text = "桌面背景内容已更新"
            + (BackdropService.IsApplied() ? "，正在重绘壁纸…" : "，点「应用到桌面背景」即可生效。");
    }

    /// <summary>课表便签主题：存进 Backdrop，改完重绘。</summary>
    private void LpWpSchTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_lpWpReady) return;
        LpSaveWp();
        LpWpRepaint();
        AppEvents.RaiseBackdropChanged();
    }

    /// <summary>作业 / 缺交便签主题：主题存在各自内容文件里，切完立即落盘并通知其它窗口刷新。</summary>
    private void LpWpHwMsTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_lpWpReady) return;
        try
        {
            if (ReferenceEquals(sender, LpCbWpHwTheme))
            {
                var board = Store.LoadHomework() ?? new HomeworkBoard();
                board.Theme = LpSelectedThemeKey(LpCbWpHwTheme, "classic");
                Store.SaveHomework(board);
                AppEvents.RaiseHomeworkChanged();
            }
            else if (ReferenceEquals(sender, LpCbWpMsTheme))
            {
                var mb = Store.LoadMissingBoard();
                mb.Theme = LpSelectedThemeKey(LpCbWpMsTheme, "pink");
                Store.SaveMissingBoard(mb);
                AppEvents.RaiseMissingChanged();
            }
        }
        catch { }

        LpWpRepaint();
        AppEvents.RaiseBackdropChanged();
    }

    private void LpWpRepaint()
    {
        if (!BackdropService.IsApplied()) return;
        _lpWpApplyTimer?.Stop();
        _lpWpApplyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _lpWpApplyTimer.Tick += (_, _) =>
        {
            _lpWpApplyTimer?.Stop();
            BackdropService.Apply(silent: true);
        };
        _lpWpApplyTimer.Start();
    }

    private void LpBtnWpEdit_Click(object sender, RoutedEventArgs e)
    {
        LpSaveWp();   // 先把勾选 / 主题落盘，编辑器读到的就是最新状态
        if (!LpAnyBackdropChecked)
        {
            TxtLpWpStatus.Text = "请先勾选要显示的便签（当天课表 / 作业公示 / 缺交作业名单 / 倒计时 / 值日生名单 / 通知公告 / 自定义便签），再打开排版窗口。";
            return;
        }

        bool saved;
        try
        {
            var w = new BackdropEditorWindow { Owner = this };
            saved = w.ShowDialog() == true;
        }
        catch (Exception ex)
        {
            TxtLpWpStatus.Text = "打不开排版窗口：" + ex.Message;
            return;
        }

        LpReloadBackdrop(Store.LoadSettings());
        TxtLpWpStatus.Text = saved
            ? "便签位置与大小已保存" + (BackdropService.IsApplied() ? "，壁纸已重绘。" : "，点「应用到桌面背景」即可生效。")
            : "已取消，便签位置 / 大小保持不变。";
    }

    private void LpBtnApplyWp_Click(object sender, RoutedEventArgs e)
    {
        LpSaveWp();
        if (!LpAnyBackdropChecked)
        {
            TxtLpWpStatus.Text = "请至少勾选一项要显示在桌面背景上的内容。";
            return;
        }
        BackdropService.Apply(silent: false, out string msg);
        TxtLpWpStatus.Text = msg;
        AppEvents.RaiseBackdropChanged();
    }

    private void LpBtnClearWp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var r = MessageBox.Show(this,
                "取消桌面背景后：\n\n· 桌面壁纸恢复为系统原壁纸\n· 当初用「设为背景」隐藏的课表 / 便签会重新浮在桌面上\n\n要继续吗？",
                "取消桌面背景", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;

            LpSaveWp();     // 本页还没落盘的勾选先写进去，取消时才能把刚勾上的也算进恢复清单
            BackdropPin.Unpin(out string msg);
            LpReloadBackdrop(Store.LoadSettings());
            TxtLpWpStatus.Text = msg;
        }
        catch (Exception ex)
        {
            TxtLpWpStatus.Text = "取消桌面背景失败：" + ex.Message;
        }
    }

    // ---------- 悬浮课表日期旁的实时时钟 ----------
    /// <summary>时钟已初始化（防止 SelectionChanged 在灌数据时回写设置）。</summary>
    private bool _clockModeLoading;

    /// <summary>填充「日期旁时钟」下拉（不显示 / 时:分 / 时:分:秒）。</summary>
    private void PopulateClockCombo(int mode)
    {
        if (CbClockMode == null) return;
        _clockModeLoading = true;
        try
        {
            CbClockMode.Items.Clear();
            CbClockMode.Items.Add(new ComboBoxItem { Content = "不显示", Tag = 0 });
            CbClockMode.Items.Add(new ComboBoxItem { Content = "显示 时:分", Tag = 1 });
            CbClockMode.Items.Add(new ComboBoxItem { Content = "显示 时:分:秒", Tag = 2 });
            CbClockMode.SelectedIndex = Math.Clamp(mode, 0, 2);
        }
        finally { _clockModeLoading = false; }
    }

    private void CbClockMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_clockModeLoading || CbClockMode == null) return;
        try
        {
            var s = Store.LoadSettings();
            s.ScheduleClockMode = Math.Clamp(CbClockMode.SelectedIndex, 0, 2);
            Store.SaveSettings(s);
            // 走课表变化事件：悬浮课表 Refresh 时会重读设置，立刻显示 / 收起时钟
            AppEvents.RaiseScheduleChanged();
            TxtStatus.Text = s.ScheduleClockMode == 0
                ? "已关闭悬浮课表的日期时钟。"
                : $"悬浮课表日期旁已显示实时时钟（{CbClockMode.Text}）。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换时钟显示失败：" + ex.Message;
        }
    }

    // ---------- 界面主题（配色方案） ----------
    private void PopulateThemeCombo(string currentTheme)
    {
        if (CbTheme == null) return;
        CbTheme.ItemsSource = ThemeManager.Themes
            .Select(t => new { Key = t.Key, Name = t.Name })
            .ToList();
        // ★ 用 ItemTemplate 而不是 DisplayMemberPath（r169）：AppCombo 是自定义模板，
        //   DisplayMemberPath 在 SelectionBoxItem 上不生效，框里会显示对象的 ToString
        //   「{ Key = ClassicBlue, Name = 经典蓝 }」。
        CbTheme.ItemTemplate = TryFindResource("ThemeComboItem") as DataTemplate;
        CbTheme.SelectedValuePath = "Key";
        CbTheme.SelectedValue = ThemeManager.Themes.Any(t => t.Key == currentTheme)
            ? currentTheme
            : "ClassicBlue";
    }

    private void CbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CbTheme?.SelectedValue is not string key || string.IsNullOrEmpty(key)) return;
        try
        {
            ThemeManager.Apply(key);
            var s = Store.LoadSettings();
            s.Theme = key;
            Store.SaveSettings(s);
            // 自定义底色是直挂在 Application.Resources 上的覆盖项，换主色不影响它，
            // 这里补一次纯粹是为了「先主色后底色」的顺序永远一致（幂等，代价可忽略）。
            PaletteOverrides.Apply(s);
            // r231：外壳的画刷（DeskBrush / GlassShellBrush / GlassTopBarBrush）都是 DynamicResource，
            // 换主题时字典里的对象全换了，外壳得重刷一遍，否则顶栏和侧栏会停在旧配色上。
            ApplyShellStyle();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换主题失败：" + ex.Message;
        }
    }

    private void BtnThemeReset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ThemeManager.Apply("ClassicBlue");
            var s = Store.LoadSettings();
            s.Theme = "ClassicBlue";
            Store.SaveSettings(s);
            PaletteOverrides.Apply(s);
            if (CbTheme != null) CbTheme.SelectedValue = "ClassicBlue";
            TxtStatus.Text = "已恢复默认配色（经典蓝）。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "恢复默认主题失败：" + ex.Message;
        }
    }

    // ---------- r232 自定义底色：桌面配色 / 设置卡片底色 ----------
    private bool _colorWired;

    /// <summary>
    /// 搭出「桌面配色」「设置卡片底色」两行选色器（各含预设色块 / 自定义取色 / 渐变第二色 / 方向 / 预览）。
    /// <para>★ 只在窗口构造时调一次：控件是纯代码拼的，重复调会叠出第二份。</para>
    /// </summary>
    private void InitCustomColorControls()
    {
        if (_colorWired || HostDeskColor == null || HostCardColor == null) return;
        _colorWired = true;

        var s = Store.LoadSettings();

        var desk = new Controls.ColorPairPicker("桌面配色", s.DeskColor, s.DeskColor2, s.DeskGradientAngle,
            (c1, c2, ang) => SaveCustomColors(true, c1, c2, ang));
        HostDeskColor.Children.Add(desk.Root);

        var card = new Controls.ColorPairPicker("卡片底色", s.CardColor, s.CardColor2, s.CardGradientAngle,
            (c1, c2, ang) => SaveCustomColors(false, c1, c2, ang));
        HostCardColor.Children.Add(card.Root);
    }

    /// <summary>写盘 + 立刻重刷（外壳画刷是 DynamicResource，覆盖 Application.Resources 后必须重跑 ApplyShellStyle）。</summary>
    private void SaveCustomColors(bool desk, string c1, string c2, double angle)
    {
        try
        {
            var s = Store.LoadSettings();
            if (desk)
            {
                s.DeskColor = c1 ?? "";
                s.DeskColor2 = c2 ?? "";
                s.DeskGradientAngle = angle;
            }
            else
            {
                s.CardColor = c1 ?? "";
                s.CardColor2 = c2 ?? "";
                s.CardGradientAngle = angle;
            }
            if (Store.EnablePersistence) Store.SaveSettings(s);
            PaletteOverrides.Apply(s);
            ApplyShellStyle();
            if (TxtStatus != null)
                TxtStatus.Text = desk
                    ? (string.IsNullOrWhiteSpace(s.DeskColor) ? "桌面配色已恢复跟随主题。" : "桌面配色已更新。")
                    : (string.IsNullOrWhiteSpace(s.CardColor) ? "卡片底色已恢复跟随主题。" : "卡片底色已更新。");
        }
        catch (Exception ex)
        {
            if (TxtStatus != null) TxtStatus.Text = "保存配色失败：" + ex.Message;
        }
    }

    // ---------- 全局玻璃底色（r77：从「布局设置」迁到界面主题） ----------
    private bool _glassWired;

    /// <summary>从设置读出玻璃控件并挂事件（只在窗口构造时调一次）。</summary>
    private void InitGlassControls()
    {
        if (_glassWired || ChkGlassOn == null) return;
        _glassWired = true;

        var s = Store.LoadSettings();
        ChkGlassOn.IsChecked = s.GlassEnabled;
        ChkGlassFloat.IsChecked = s.GlassFloatEnabled;
        SlGlass.Value = Math.Clamp(s.GlassOpacity, SlGlass.Minimum, SlGlass.Maximum);
        ChkGlassAll.IsChecked = s.GlassAllWindows;
        SlGlassChrome.Value = Math.Clamp(s.GlassChromeOpacity, SlGlassChrome.Minimum, SlGlassChrome.Maximum);
        SelectGlassMode(s.GlassBackdropMode);
        RefreshGlassUi();
        ApplyLightModeLocks();

        ChkGlassOn.Click += (_, _) => ApplyGlassChange();
        ChkGlassFloat.Click += (_, _) => ApplyGlassChange();
        ChkGlassAll.Click += (_, _) => ApplyGlassChange();
        SlGlass.ValueChanged += (_, _) => ApplyGlassChange();
        SlGlassChrome.ValueChanged += (_, _) => ApplyGlassChange();
        CbGlassMode.SelectionChanged += (_, _) => ApplyGlassChange();
    }

    /// <summary>把轻量清单接管的普通设置项灰化并给出跳转提示。</summary>
    private void ApplyLightModeLocks()
    {
        LightModeUi.ApplyLocks(
            (ChkShellLayered, nameof(AppSettings.ShellLayered)),
            (PnlShellStyleBox, nameof(AppSettings.WindowShellStyle)),
            (ChkGlassOn, nameof(AppSettings.GlassEnabled)),
            (ChkGlassFloat, nameof(AppSettings.GlassFloatEnabled)),
            (SlGlass, nameof(AppSettings.GlassOpacity)),
            (ChkGlassAll, nameof(AppSettings.GlassAllWindows)),
            (SlGlassChrome, nameof(AppSettings.GlassChromeOpacity)),
            (CbGlassMode, nameof(AppSettings.GlassBackdropMode)),
            (ChkTouchKb, nameof(AppSettings.TouchKeyboardAutoShow)),
            (ChkHandBall, nameof(AppSettings.ShowHandwritingBall)));
    }

    private void BtnLightMode_Click(object sender, RoutedEventArgs e) => OpenLightModeWindow();

    /// <summary>托盘与设置页共用的轻量模式入口。</summary>
    private void OpenLightModeWindow()
    {
        try
        {
            var win = new LightModeWindow { Owner = this };
            win.ShowDialog();
            if (!win.Saved) return;

            ApplyLightModeLocks();
            SyncShellLayeredUi(Store.LoadSettings().ShellLayered);
            BoardSyncNotifier.RefreshPolling();
            if (LightModeService.ShouldPauseUiOnFullscreen()) TeachingBusyService.Start();
            else TeachingBusyService.Stop();
            TxtStatus.Text = LightModeService.IsActive
                ? "轻量模式已应用；标注「重启生效」的项将在下次启动后生效。"
                : "已退出轻量模式，完整模式设置已恢复。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打开轻量模式设置失败：" + ex.Message;
        }
    }

    void OnTeachingBusyExitRefresh()
    {
        if (!LightModeService.IsActive) return;
        try
        {
            AppEvents.RaiseBackdropChanged();
            AppEvents.RaiseNotificationChanged();
        }
        catch { }
    }

    /// <summary>玻璃开关 / 通透度 / 档位：即时写盘，刷新文字并让已打开的窗口立刻跟上。</summary>
    private void ApplyGlassChange()
    {
        if (!_glassWired) return;
        if (LightModeService.IsManaged(nameof(AppSettings.GlassEnabled))) return;
        try
        {
            var s = Store.LoadSettings();
            s.GlassEnabled = ChkGlassOn.IsChecked == true;
            s.GlassFloatEnabled = ChkGlassFloat.IsChecked == true;
            s.GlassOpacity = SlGlass.Value;
            s.GlassAllWindows = ChkGlassAll.IsChecked == true;
            s.GlassChromeOpacity = SlGlassChrome.Value;
            s.GlassBackdropMode = SelectedGlassMode();
            if (Store.EnablePersistence) Store.SaveSettings(s);
            RefreshGlassUi();
            GlassBrush.RefreshAll(s);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换玻璃效果失败：" + ex.Message;
        }
    }

    private string SelectedGlassMode()
        => (CbGlassMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string
           ?? GlassBackdrop.ModeAuto;

    private void SelectGlassMode(string? mode)
    {
        string m = string.IsNullOrWhiteSpace(mode) ? GlassBackdrop.ModeAuto : mode!;
        foreach (var o in CbGlassMode.Items)
            if (o is System.Windows.Controls.ComboBoxItem it
                && string.Equals(it.Tag as string, m, StringComparison.OrdinalIgnoreCase))
            { CbGlassMode.SelectedItem = it; return; }
        CbGlassMode.SelectedIndex = 0;
    }

    private void RefreshGlassUi()
    {
        if (ChkGlassOn == null) return;
        bool on = ChkGlassOn.IsChecked == true;
        bool floatOn = on && ChkGlassFloat.IsChecked == true;
        bool chromeOn = on && ChkGlassAll.IsChecked == true;

        ChkGlassFloat.IsEnabled = on;
        SlGlass.IsEnabled = floatOn;
        ChkGlassAll.IsEnabled = on;
        SlGlassChrome.IsEnabled = chromeOn;
        CbGlassMode.IsEnabled = chromeOn;

        TxtGlass.Text = floatOn ? $"{SlGlass.Value:0}% 通透" : "未启用";
        TxtGlassChrome.Text = chromeOn ? $"{SlGlassChrome.Value:0}% 通透" : "未启用";
    }

    // ---------- 作业公示 → 桌面背景位置调整 ----------
    private void BtnWpSettings_Click(object sender, RoutedEventArgs e)
    {
        // r254：桌面背景已经独立成「外观 → 桌面背景」一页，不再弹 LayoutWindow
        OpenAppearancePage(13);
    }

    // ---------- 托盘 ----------
    private System.Windows.Forms.ContextMenuStrip? _trayMenu;
    /// <summary>托盘里的「涂鸦板 ▸」子菜单；内容每次菜单弹出时重建（板可能刚被关掉 / 新建）。</summary>
    private System.Windows.Forms.ToolStripMenuItem? _doodleMenu;

    private void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "班级公布栏",
            Visible = true
        };
        RebuildTrayMenu();
        // r147：双击托盘 = 有待办进信息管理，没待办进控制面板「今日」页
        _tray.DoubleClick += (_, _) => OpenTrayLanding();
        RefreshTrayBadge(initial: true);
    }

    /// <summary>
    /// 双击托盘的落地页：有待办 → 信息管理页（能直接逐条办掉）；
    /// 没待办 → 控制面板「今日」页（看当天安排，不弹一堆空台账）。
    /// </summary>
    public void OpenTrayLanding()
    {
        var c = PendingTodoService.Compute();
        ShowMainWindow();
        if (c.Any)
        {
            // 直接进消息台账窗（就是「信息管理器」），顶部有待办分组，一键跳到对应筛选
            try { new BoardSyncWindow().Show(); }
            catch (Exception ex) { TxtStatus.Text = "打不开信息管理器：" + ex.Message; }
            TxtStatus.Text = $"有 {c.Todo} 条待办：在消息台账里逐条裁决 / 核对。";
        }
        else
        {
            MainTabs.SelectedIndex = 9;   // 今日
            RefreshTodayPage();
            TxtStatus.Text = "没有待办，已打开「今日」页。";
        }
    }

    /// <summary>
    /// 重画托盘角标。<paramref name="initial"/> = 首次装载（只更新、不闪）；
    /// 之后待办数从 0 变正才闪几下，数字变化只换图标不吵人。
    /// </summary>
    public void RefreshTrayBadge(bool initial = false)
    {
        if (_tray == null) return;
        try
        {
            var c = PendingTodoService.Compute();
            int n = c.Todo;
            bool grew = !initial && _lastTodo <= 0 && n > 0;
            bool changed = _lastTodo != n;
            _lastTodo = n;

            SetTrayIcon(n > 0 ? TrayBadgeService.Badged(n) : TrayBadgeService.Plain);

            string label = n > 0
                ? $"班级公布栏 · {n} 条待办（双击查看）"
                : "班级公布栏 · 双击打开今日";
            _tray.Text = label.Length <= 63 ? label : label[..63];  // WinForms ToolTip 上限
            UpdateTodoViews(c);

            if (grew)
                TrayFlash.Start(flashOn =>
                    SetTrayIcon(flashOn ? TrayBadgeService.Badged(n) : TrayBadgeService.Plain));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[Tray badge] " + ex.Message);
        }
    }

    /// <summary>
    /// 换托盘图标：<b>先</b>让 NotifyIcon 指向新 Icon，<b>再</b>释放旧的自绘 Icon。
    /// 系统共享图标（Plain）绝不释放。闪动的每一帧都走这里，句柄不会越攒越多。
    /// </summary>
    private void SetTrayIcon(System.Drawing.Icon next)
    {
        if (_tray == null) return;
        var old = _tray.Icon;
        _tray.Icon = next;
        if (old != null && !TrayBadgeService.IsSystemIcon(old))
        {
            try { old.Dispose(); } catch { }
        }
    }

    /// <summary>把待办数字同步到信息管理页与悬浮课表胶囊（两处都从同一份口径取）。</summary>
    private void UpdateTodoViews(PendingTodoService.Counts c)
    {
        if (TxtInfoTodo != null)
            TxtInfoTodo.Text = c.Any
                ? $"待办 {c.Todo} 条：待裁决 {c.NeedDecision} · 待核对 {c.NeedVerify}"
                  + (c.Conflict > 0 ? $" · 冲突 {c.Conflict}" : "")
                : "当前没有待办";
        try { _schWin?.RefreshTodoBadge(c.Todo); } catch { }
    }

    /// <summary>
    /// 决定这次托盘菜单用哪一份配置。
    /// <para>★ r240 迁移：老版本的默认是「打开控制面板 / 用户中心 / 分隔线 / 手写悬浮球 / 退出」。
    /// 从没动过「任务栏菜单…」的人，存档里躺着的就是这一份 —— 必须换成新默认，否则升级后
    /// 菜单还是老样子：用户中心照样显示，而轻量模式与停止播报因为固定项被拆掉反而丢了。</para>
    /// <para>增删过、改过名字的配置一律原样用 —— 那是用户自己排的，不替他改。</para>
    /// </summary>
    private static System.Collections.Generic.List<TrayMenuItem> TrayMenuFor(AppSettings s)
    {
        var saved = s.TrayMenuItems;
        if (saved == null || saved.Count == 0) return TrayCommands.Defaults();
        if (TrayCommands.IsLegacyDefault(saved)) return TrayCommands.Defaults();
        // r249b / r249c：历史默认都要升级，否则老用户托盘里看不到新入口
        if (TrayCommands.IsPreviousDefault(saved)) return TrayCommands.Defaults();
        if (TrayCommands.IsR249bDefault(saved)) return TrayCommands.Defaults();
        return saved;
    }

    /// <summary>
    /// 按设置重建托盘右键菜单。
    /// <para>★ 菜单项来自 <see cref="AppSettings.TrayMenuItems"/>（用户在「任务栏菜单…」里配）。
    /// r240 起默认是「打开控制面板 / 轻量模式设置 / 桌面背景设置 ── 停止播报 / 退出」，
    /// 涂鸦板与用户中心只作为可选项存在，默认不出现在菜单里。</para>
    /// </summary>
    private void RebuildTrayMenu()
    {
        if (_tray == null) return;

        var items = TrayMenuFor(Store.LoadSettings());

        _doodleMenu = null;   // 断掉对旧菜单的引用，否则它随旧菜单一起被 Dispose 后还会被刷新

        var menu = new System.Windows.Forms.ContextMenuStrip();
        foreach (var it in items)
        {
            string cmd = (it.Command ?? "").Trim();
            if (!TrayCommands.IsValid(cmd)) continue;   // 手改 json 写错的不让它炸掉整个菜单

            if (cmd == TrayCommands.Separator)
            {
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                continue;
            }

            // 涂鸦板不是一条普通命令，而是一个「列出现有黑板」的子菜单：
            // 出现在用户排到的那个位置，内容每次弹出时重建（板可能刚被关掉 / 新建）
            if (cmd == TrayCommands.DoodleRoot)
            {
                if (!BoardModuleOn()) continue;      // v1.7：黑板模块关闭时不挂「涂鸦板」入口
                if (_doodleMenu != null) continue;   // 重复加了两条，只认第一条
                _doodleMenu = new System.Windows.Forms.ToolStripMenuItem(
                    string.IsNullOrWhiteSpace(it.Text) ? "涂鸦板" : it.Text.Trim())
                {
                    Tag = TrayCommands.DoodleRoot,
                    ToolTipText = "已创建的黑板都在这里，点一下重新打开或切到前面"
                };
                menu.Items.Add(_doodleMenu);
                continue;
            }

            string text = string.IsNullOrWhiteSpace(it.Text) ? TrayCommands.LabelOf(cmd) : it.Text.Trim();
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(text, null, (_, _) => RunTrayCommand(cmd))
            {
                Tag = cmd,
                ToolTipText = TrayCommands.HintOf(cmd)
            });
        }

        // r249：贴桌面时无条件在托盘最顶端补一条退出入口（不依赖用户有没有把它排进菜单）。
        // ★ 这是"退得出来"的最后一道保险：穿透 + NOACTIVATE 之后窗口点不到，托盘必须能救。
        if (_deskPin?.IsActive == true)
        {
            bool hasPin = false;
            foreach (System.Windows.Forms.ToolStripItem i in menu.Items)
                if (i is System.Windows.Forms.ToolStripMenuItem m && (m.Tag as string) == TrayCommands.DeskPin)
                    hasPin = true;
            if (!hasPin)
            {
                menu.Items.Insert(0, new System.Windows.Forms.ToolStripMenuItem(
                    "退出贴桌面（Ctrl+Alt+D）", null, (_, _) => StopDeskPin())
                { Tag = TrayCommands.DeskPin });
                if (menu.Items.Count > 1) menu.Items.Insert(1, new System.Windows.Forms.ToolStripSeparator());
            }
        }

        // 兜底：配置被删光 / 写坏时至少留一条「退出」，否则托盘图标点不出任何东西，程序关不掉
        bool hasExit = false;
        foreach (System.Windows.Forms.ToolStripItem i in menu.Items)
            if (i is System.Windows.Forms.ToolStripMenuItem m && (m.Tag as string) == TrayCommands.Exit) hasExit = true;
        if (!hasExit)
        {
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem("退出", null, (_, _) => ExitApp())
            {
                Tag = TrayCommands.Exit
            });
        }

        menu.Opening += (_, _) => UpdateTrayMenuState();

        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = menu;
        old?.Dispose();
        _trayMenu = menu;
        UpdateTrayMenuState();
    }

    /// <summary>执行托盘菜单里的一条命令（标识见 <see cref="TrayCommands"/>）。</summary>
    private void RunTrayCommand(string cmd)
    {
        switch (cmd)
        {
            case TrayCommands.Panel: ShowMainWindow(); break;
            case TrayCommands.UserCenter: ShowMainWindow(); MainTabs.SelectedIndex = 7; break;
            case TrayCommands.LightMode: OpenLightModeWindow(); break;
            case TrayCommands.BackdropSettings: BtnWpSettings_Click(this, new RoutedEventArgs()); break;
            case TrayCommands.ToggleSchedule: BtnToggleSch_Click(this, new RoutedEventArgs()); break;
            case TrayCommands.ToggleNotice: BtnToggleNot_Click(this, new RoutedEventArgs()); break;
            case TrayCommands.ToggleHomework: BtnToggleHw_Click(this, new RoutedEventArgs()); break;
            case TrayCommands.ToggleMissing: BtnToggleMs_Click(this, new RoutedEventArgs()); break;
            case TrayCommands.BackdropSchedule: ToggleBackdropSchedule(); break;
            case TrayCommands.BackdropHomework: ToggleBackdropHomework(); break;
            case TrayCommands.BackdropMissing: ToggleBackdropMissing(); break;
            case TrayCommands.BackdropOff: CancelBackdrop(confirm: false); break;
            case TrayCommands.ToggleHandBall: SetHandwritingBall(!Store.LoadSettings().ShowHandwritingBall); break;
            case TrayCommands.DeskPin:
                if (_deskPin?.IsActive == true) StopDeskPin(); else StartDeskPin();
                break;
            case TrayCommands.DeskPinEdit:
                // r249c：非贴桌面态时这条没意义，明确提示而不是静默无反应
                if (_deskPin?.IsActive != true)
                {
                    TxtStatus.Text = "请先从托盘开启「贴桌面」，再点「浮起编辑」";
                    ShowMainWindow();
                }
                else if (_deskPin.IsEditing) _deskPin.LeaveEdit();
                else _deskPin.EnterEdit();
                break;
            case TrayCommands.ToggleLock:
                ToggleLock();
                break;
            case TrayCommands.StopVoice: StopVoiceNow(); break;
            case TrayCommands.Exit: ExitApp(); break;
        }
    }

    /// <summary>人工打断语音播报：只停这一次，不改「语音提醒」总开关，也不关任何窗口。</summary>
    private void StopVoiceNow()
    {
        VoiceSpeaker.Stop();
        TxtStatus.Text = "已停止语音播报";
    }

    /// <summary>
    /// r264：长按语义的「静音到下课」（热键 Ctrl+Shift+M / 托盘菜单 / 播报条长按都走这里）。
    /// <para>★ 本机被管理员关掉静音时降级成「只停这一句」，不弹对话框 ——
    /// 老师只是想让声音停下，为这件事打断他手上的活不值当。</para>
    /// </summary>
    private void MuteVoiceNow()
    {
        VoiceMute.MuteNow(out bool active, out _);
        TxtStatus.Text = active
            ? "已静音：" + VoiceMute.Describe(VoiceSpeaker.MuteUntil) + "（内容仍会弹窗提示）"
            : "已停止语音播报（本机已关闭静音功能）";
    }

    /// <summary>打开「任务栏菜单」编辑器；保存后立刻重建（不必重启程序）。</summary>
    private void BtnTrayMenu_Click(object sender, RoutedEventArgs e)
    {
        var w = new TrayMenuWindow { Owner = this };
        if (w.ShowDialog() == true) RebuildTrayMenu();
    }

    /// <summary>同步托盘菜单里各开关项的勾选状态（当前开着的打勾）。</summary>
    /// <summary>托盘「新建涂鸦板」。失败必须说出来 —— 点了没反应比报错更难查。</summary>
    private void NewDoodleBoard()
    {
        if (!BoardModuleOn()) { TxtStatus.Text = "黑板模块未启用，可在「设置 → 模块管理」里打开。"; return; }
        try
        {
            DoodleBoardService.CreateNew();
            RefreshDoodleTrayMenu();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "新建涂鸦板失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 重建托盘「涂鸦板 ▸」的子菜单：每块已创建的板一行，开着的标 ●、收起的标 ○。
    /// <para>★ 每次菜单弹出都重画：板可能在别处被新建、收起或删除，缓存一份就会点空。</para>
    /// </summary>
    private void RefreshDoodleTrayMenu()
    {
        if (_doodleMenu == null) return;

        var items = _doodleMenu.DropDownItems;
        var olds = new List<System.Windows.Forms.ToolStripItem>();
        foreach (System.Windows.Forms.ToolStripItem item in items) olds.Add(item);
        items.Clear();
        foreach (var old in olds) old.Dispose();

        var cfgs = DoodleBoardService.AllConfigs;
        if (cfgs.Count == 0)
        {
            items.Add(new System.Windows.Forms.ToolStripMenuItem("（还没有黑板，点下面新建）") { Enabled = false });
        }
        else
        {
            foreach (var cfg in cfgs)
            {
                bool open = DoodleBoardService.FindOpen(cfg.Id) != null;
                string id = cfg.Id;
                string name = string.IsNullOrWhiteSpace(cfg.Name) ? "涂鸦板" : cfg.Name;
                items.Add(new System.Windows.Forms.ToolStripMenuItem((open ? "● " : "○ ") + name, null, (_, _) =>
                {
                    try { DoodleBoardService.OpenOrActivate(id); }
                    catch (Exception ex) { TxtStatus.Text = "打开黑板失败：" + ex.Message; }
                })
                {
                    ToolTipText = open ? "已打开，点一下切到前面" : "已收起，点一下重新打开"
                });
            }
        }

        items.Add(new System.Windows.Forms.ToolStripSeparator());
        items.Add(new System.Windows.Forms.ToolStripMenuItem("新建黑板…", null, (_, _) => NewDoodleBoard()));
        items.Add(new System.Windows.Forms.ToolStripMenuItem("管理所有黑板…", null, (_, _) => OpenDoodleManager()));
    }

    /// <summary>打开独立的黑板管理窗（打开 / 收起 / 改名 / 删除）。</summary>
    private void OpenDoodleManager()
    {
        if (!BoardModuleOn()) { TxtStatus.Text = "黑板模块未启用，可在「设置 → 模块管理」里打开。"; return; }
        try
        {
            var w = new DoodleBoardManagerWindow { Owner = this };
            w.ShowDialog();
            RefreshDoodleTrayMenu();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打开黑板管理失败：" + ex.Message;
        }
    }

    private void UpdateTrayMenuState()
    {
        try
        {
            if (_trayMenu == null) return;
            RefreshDoodleTrayMenu();
            var b = Store.LoadSettings().Backdrop ?? new BackdropSettings();
            foreach (System.Windows.Forms.ToolStripItem item in _trayMenu.Items)
            {
                if (item is not System.Windows.Forms.ToolStripMenuItem mi) continue;
                switch (mi.Tag as string)
                {
                    case TrayCommands.ToggleSchedule: mi.Checked = _schOn; break;
                    case TrayCommands.ToggleNotice: mi.Checked = _notOn; break;
                    case TrayCommands.ToggleHomework: mi.Checked = _hwOn; break;
                    case TrayCommands.ToggleMissing: mi.Checked = _msOn; break;
                    case TrayCommands.BackdropSchedule: mi.Checked = b.ShowSchedule; break;
                    case TrayCommands.BackdropHomework: mi.Checked = b.ShowHomework; break;
                    case TrayCommands.BackdropMissing: mi.Checked = b.ShowMissing; break;
                    case TrayCommands.ToggleHandBall: mi.Checked = Store.LoadSettings().ShowHandwritingBall; break;
                    case TrayCommands.DeskPin:
                        mi.Checked = _deskPin?.IsActive == true;
                        mi.Text = _deskPin?.IsActive == true ? "退出贴桌面（Ctrl+Alt+D）" : "贴桌面：开 / 关";
                        break;
                    case TrayCommands.DeskPinEdit:
                        mi.Checked = _deskPin?.IsEditing == true;
                        mi.Text = _deskPin?.IsEditing == true ? "沉回桌面底层" : "浮起编辑 / 沉回";
                        mi.Enabled = _deskPin?.IsActive == true;   // 非贴桌面态禁用，避免点了没反应
                        break;
                    case TrayCommands.ToggleLock:
                        mi.Checked = _locked;
                        mi.Text = _locked ? "解除锁定（Ctrl+L）" : "锁定展示 / 解锁";
                        break;
                    case TrayCommands.StopVoice: mi.Visible = true; break;
                }
            }
        }
        catch { }
    }

    private void ToggleBackdropMissing()
    {
        try
        {
            BackdropService.ToggleMissing(out string msg);
            TxtStatus.Text = msg;
            UpdateTrayMenuState();
            UpdateMsWpButton();
            AppEvents.RaiseBackdropChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换桌面背景失败：" + ex.Message;
        }
    }

    private void ToggleBackdropHomework()
    {
        try
        {
            BackdropService.ToggleHomework(out string msg);
            TxtStatus.Text = msg;
            UpdateTrayMenuState();
            AppEvents.RaiseBackdropChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换桌面背景失败：" + ex.Message;
        }
    }

    private void ToggleBackdropSchedule()
    {
        try
        {
            BackdropService.ToggleSchedule(out string msg);
            TxtStatus.Text = msg;
            UpdateTrayMenuState();
            AppEvents.RaiseBackdropChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换桌面背景失败：" + ex.Message;
        }
    }

    private void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void BtnHideTray_Click(object sender, RoutedEventArgs e) => Hide();

    private void ExitApp()
    {
        _exiting = true;
        try { _deskPin?.Dispose(); } catch { }   // 退掉全局热键 / WinEvent，别留到进程外
        System.Windows.Application.Current.Shutdown();
    }

    // ---------- 用户中心 ----------
    private void BtnSaveUser_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var me = UserSession.Current;
            if (me == null)
            {
                ShowUserMsg("当前是游客模式，不能修改账号。请点「切换账号…」用账号登录后再改。", false);
                return;
            }

            var s = Store.LoadSettings();
            var book = Store.LoadUsers();
            var acc = book.Find(me.Username);
            if (acc == null)
            {
                ShowUserMsg("当前账号已不在用户表里（可能已被管理员删除），请重新登录。", false);
                return;
            }

            string newUser = (TxtNewUser.Text ?? "").Trim();
            string curPwd = TxtCurPwd?.Password ?? "";
            string p1 = TxtNewPwd.Password ?? "";
            string p2 = TxtNewPwd2.Password ?? "";

            // ★ 留空 = 不改用户名 / 不改密码：只想换密码时不必连用户名一起重填
            bool changeUser = newUser.Length > 0 && !string.Equals(newUser, acc.Username, StringComparison.Ordinal);
            bool changePwd = p1.Length > 0 || p2.Length > 0;

            if (changePwd && p1 != p2)
            {
                ShowUserMsg("两次输入的新密码不一致。", false);
                return;
            }
            if (newUser.Length == 0 && (TxtNewUser.Text ?? "").Length > 0)
            {
                ShowUserMsg("新用户名不能只有空格。", false);
                return;
            }
            if (changeUser && book.Contains(newUser))
            {
                ShowUserMsg($"用户名「{newUser}」已经被占用，请换一个。", false);
                return;
            }

            // ★ 改用户名 / 改密码必须先验当前密码：教室里是公共电脑，
            //   否则任何能碰到这台机器的人都能直接把管理员账号换掉。
            if (changeUser || changePwd)
            {
                if (curPwd.Length == 0)
                {
                    ShowUserMsg("请先在「当前密码」里输入现在的密码，再修改用户名或密码。", false);
                    TxtCurPwd?.Focus();
                    return;
                }
                if (!PasswordHasher.Verify(curPwd, acc.PasswordHash, acc.Salt))
                {
                    ShowUserMsg("当前密码不正确，修改未生效。", false);
                    TxtCurPwd?.SelectAll();
                    TxtCurPwd?.Focus();
                    return;
                }
                if (changePwd && p1.Length == 0)
                {
                    ShowUserMsg("新密码不能为空（不想改密码就留空所有新密码框）。", false);
                    return;
                }
            }

            string oldName = acc.Username;
            if (changeUser)
            {
                acc.Username = newUser;
                // 兼容旧字段：程序其他地方仍读 settings.Username（如默认为班级名时的展示）
                s.Username = newUser;
            }
            if (p1.Length > 0)
            {
                PasswordHasher.SetPassword(acc, p1);
                s.Password = p1;   // 仅作兼容保留；登录已改为校验 users.json 的哈希
            }

            s.Email = (TxtEmail?.Text ?? "").Trim();
            s.Phone = (TxtPhone?.Text ?? "").Trim();

            // 密保：选中占位项（或不设）则清空；否则保存所选问题与答案
            string secQ = "";
            if (CbSecQuestion?.SelectedItem is ComboBoxItem ci && !string.IsNullOrEmpty(ci.Content as string)
                && (ci.Content as string) != "（不设密保问题）")
                secQ = (ci.Content as string) ?? "";
            s.SecurityQuestion = secQ;
            s.SecurityAnswer = secQ == "" ? "" : (TxtSecAnswer?.Text ?? "").Trim();

            // ---- 登录偏好：记住账号 / 记住密码 / 开机自动登录 ----
            bool rememberUser = ChkRememberUser?.IsChecked == true;
            bool rememberPwd = ChkRememberPwd?.IsChecked == true;
            bool wantAuto = ChkAutoLogin?.IsChecked == true;

            // v1.7：管理员账号（含教师兼管理员）也能开启自动登录，但必须强提醒确认风险；
            // 同一管理员账号已确认过且自动登录仍开着的不重复弹窗。
            bool adminAlreadyAck = s.AutoLogin && s.AutoLoginAdminAck
                && (string.Equals(s.AutoLoginUser, acc.Username, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.AutoLoginUser, oldName, StringComparison.OrdinalIgnoreCase));
            if (acc.Role == UserRole.Admin && wantAuto && rememberPwd && !adminAlreadyAck)
            {
                var ans = MessageBox.Show(
                    this,
                    ScheduleCore.Services.AutoLoginPolicy.AdminWarningText(acc.Username),
                    "⚠ 管理员账号开机自动登录风险确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (ans != MessageBoxResult.Yes)
                {
                    wantAuto = false;
                    if (ChkAutoLogin != null) ChkAutoLogin.IsChecked = false;   // 回显为未勾选
                }
            }

            s.RememberUsername = rememberUser;
            s.RememberPassword = rememberPwd;

            // 自动登录必须有密码；管理员自动登录必须带本机确认标记（非管理员 / 未开启时清掉）
            s.AutoLogin = wantAuto && rememberPwd;
            s.AutoLoginAdminAck = s.AutoLogin && acc.Role == UserRole.Admin;

            if (rememberPwd)
            {
                s.AutoLoginUser = acc.Username;
                s.AutoLoginPassword = p1.Length > 0 ? p1 : s.AutoLoginPassword;
            }
            else
            {
                s.AutoLoginUser = "";
                s.AutoLoginPassword = "";
            }

            // 改名后自动登录里记的旧名字要跟着改，否则下次开机自动登录失败
            if (changeUser && string.Equals(s.AutoLoginUser, oldName, StringComparison.OrdinalIgnoreCase))
                s.AutoLoginUser = acc.Username;

            s.LastUsername = rememberUser ? acc.Username : "";

            // 游客模式不会落盘（EnablePersistence=false），符合「游客不保存」
            Store.SaveUsers(book);
            Store.SaveSettings(s);

            // 同一实例：改完立即生效，界面按新角色重算权限。
            // ★ 必须把 book 传进去：游客模式下 SaveUsers 不落盘，如果这里让 SignIn 自己去读盘，
            //   读到的是改之前的旧文件，刚改的角色 / 权限就不生效了。
            UserSession.SignIn(acc, book);
            ApplyPermissions();
            // 账号填了班级就顺手切到该班（用户中心里改了班也要立刻体现）
            ApplyOwnClassDefault();
            // r157：老师账号登录后默认看自己的课表（人主动登录 → 教室机上也允许切）
            ApplyOwnScheduleDefault(manual: true);
            RefreshTeacherCombo();
            _pickedInfoClasses.Clear();   // 换了账号就别沿用上一个人的发布目标

            if (TxtCurUser != null) TxtCurUser.Text = acc.Username;
            TxtNewUser.Text = "";
            TxtCurPwd!.Password = "";
            TxtNewPwd.Password = "";
            TxtNewPwd2.Password = "";

            string tail = (acc.Role != UserRole.Admin && acc.ClassNames.Count > 0)
                ? "该账号填了所属班级：登录后默认显示该班课表。"
                : (ClassNames.Contains(acc.Username) ? "用户名为班级名，下次启动将默认显示该班课表。" : "");
            string what = changeUser && changePwd ? "用户名和密码都已更新。"
                       : changeUser ? "用户名已更新（密码未变）。"
                       : changePwd ? "密码已更新（用户名未变）。"
                       : "已保存。";

            string autoMsg = s.AutoLogin
                ? (acc.Role == UserRole.Admin
                    ? "管理员账号开机自动登录已开启：任何能操作这台电脑的人都会直接拥有管理员权限。"
                    : "下次开机将直接用这个账号自动登录，不再询问。")
                : "下次启动会回到登录界面（可以换账号或改用游客体验）。";

            ShowUserMsg(what + autoMsg + tail, true);
        }
        catch (Exception ex)
        {
            ShowUserMsg("保存失败：" + ex.Message, false);
        }
    }

    private void ShowUserMsg(string text, bool ok)
    {
        if (TxtUserMsg == null) return;
        TxtUserMsg.Text = text;
        TxtUserMsg.Foreground = ok
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x8B, 0x57))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B));
        TxtUserMsg.Visibility = Visibility.Visible;
    }

    // ---------- 用户管理 / 切换账号 ----------

    private void BtnManageUsers_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanManageUsers)
        {
            ShowUserMsg("只有管理员可以管理用户。", false);
            return;
        }

        var dlg = new UserManagerWindow { Owner = this };
        bool saved = dlg.ShowDialog() == true;

        // 不管"保存并关闭"还是"取消"，都要重绑一次：用户在窗口里可能改过角色权限
        // （那是即时落盘的），此时界面按钮必须跟着变，否则要重启才生效。
        var r = UserSession.Rebind();
        ApplyPermissions();

        if (r is RebindResult.Removed or RebindResult.Disabled)
        {
            MessageBox.Show(this,
                r == RebindResult.Disabled
                    ? "你的账号已被停用，已退出登录。请用其他管理员账号登录后再操作。"
                    : "你的账号已从用户表里删除，已退出登录。",
                "需要重新登录", MessageBoxButton.OK, MessageBoxImage.Warning);
            BtnSwitchUser_Click(this, new RoutedEventArgs());
            return;
        }

        if (saved)
            ShowUserMsg("用户名单已保存。发布数据包后，各教室机会一并收到。", true);
    }

    private void BtnSwitchUser_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new LoginWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;

        if (dlg.IsGuest || dlg.User == null)
        {
            UserSession.SignOut();
            ShowUserMsg("已切换为游客：只能查看课表和控制显示，任何改动都不会保存。", true);
        }
        else
        {
            UserSession.SignIn(dlg.User);
            // 权限可配之后，不能再按"是不是管理员"猜他能干什么 —— 直接把他实际的权限念出来
            ShowUserMsg($"已切换为「{UserSession.Caption}」。可用权限：{UserSession.PolicySummary}。"
                + (UserSession.CanManageData ? "" : "本机数据的修改入口已按该身份限制。"), true);
        }

        ApplyPermissions();
        // r336：换了账号后成绩中心入口要立刻按新身份重算（学生 / 游客隐入口，正在成绩页则退回工作台）
        ApplyModuleVisibility();
        // 换了账号就按新账号的所属班级切一次（教室机上换人值班的常见场景）
        ApplyOwnClassDefault();
        // r157：老师换账号后默认看自己的课表（人主动登录，教室机上也允许切；管理员会自己跳过）
        ApplyOwnScheduleDefault(manual: true);
        RefreshTeacherCombo();
        // 换了人，发布目标不能沿用上一个人的勾选（不同老师教的班不一样）
        _pickedInfoClasses.Clear();
        if (TxtCurUser != null) TxtCurUser.Text = UserSession.Current?.Username ?? "（游客）";
        TxtNewUser.Text = "";
        TxtNewPwd.Password = "";
        TxtNewPwd2.Password = "";
        if (TxtCurPwd != null) TxtCurPwd.Password = "";

        AppEvents.RaiseScheduleChanged();
        TxtStatus.Text = $"当前身份：{UserSession.Caption}";
        if (BoardSyncService.IsClassroomMachine)
        {
            string locked = BoardSyncService.LockedClassKey();
            TxtStatus.Text += string.IsNullOrWhiteSpace(locked)
                ? "　｜　这台机器还没锁定班级，请运行写配置.ps1。"
                : $"　｜　这台机器仍属于{locked}，仍接收{locked}公告；操作权限按当前账号计算。";
            if (!Store.LoadSettings().AutoLogin)
                TxtStatus.Text += "　｜　下次开机可能显示登录窗，请确认自动登录设置。";
        }
    }

    // ---------- 关于（独立标签页：简介 + 版本 + 软件更新 + 运行信息） ----------

    /// <summary>上次检查到的 Gitee 发布版本（「下载最新版」按钮要用它的直链）。</summary>
    private UpdateChecker.ReleaseInfo? _aboutRelease;

    // 一期自更新：只下载 + 校验 + 打开所在文件夹，不执行安装包。
    private CancellationTokenSource? _aboutDownloadCts;
    private bool _aboutDownloading;
    private string _aboutDownloadedPath = "";

    /// <summary>检查更新 / 换版本时把上一次下载的界面状态清干净。</summary>
    private void ResetAboutDownloadUi()
    {
        if (PanelAboutProgress != null) PanelAboutProgress.Visibility = Visibility.Collapsed;
        if (BtnAboutOpenFolder != null) BtnAboutOpenFolder.Visibility = Visibility.Collapsed;
        if (BtnAboutCancelDownload != null) BtnAboutCancelDownload.Visibility = Visibility.Collapsed;
        if (BarAboutDownload != null) BarAboutDownload.Value = 0;
        if (TxtAboutPercent != null) TxtAboutPercent.Text = "0%";
        if (TxtAboutProgressLabel != null) TxtAboutProgressLabel.Text = "准备下载…";
        _aboutDownloadedPath = "";
    }

    /// <summary>切到「关于」标签时才刷新：里面的数据源 / 身份 / 课表规模会随操作变化。</summary>
    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        int idx = MainTabs.SelectedIndex;
        if (_focusMode && idx != 15) SetFocusMode(false);
        if (MoreMenuPopup?.IsOpen == true) MoreMenuPopup.IsOpen = false;
        // 模块已关闭 / 学生或游客账号时拒绝进入座位表 / 成绩中心页（只隐入口不删数据），异步退回工作台
        if ((idx == 15 && !SeatModuleOn()) || (idx == 16 && !GradesAccessOn()))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainTabs != null && ((MainTabs.SelectedIndex == 15 && !SeatModuleOn()) || (MainTabs.SelectedIndex == 16 && !GradesAccessOn())))
                    ApplyNavGroup(0, true);
            }), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        // 方案 A：座位表 / 成绩中心页面生命周期（离开保存、进入刷新；首次选中才创建页面）
        if (_navTabIndex == 15 && idx != 15) (SeatPageHost?.Content as SeatPage)?.OnLeaving();
        if (idx == 15) { EnsureSeatPage(); (SeatPageHost?.Content as SeatPage)?.OnEntered(); }
        if (idx == 16) { EnsureGradesPage(); (GradesPageHost?.Content as GradesPage)?.OnEntered(); }
        _navTabIndex = idx;
        if (TabAbout != null && ReferenceEquals(MainTabs.SelectedItem, TabAbout)) RefreshAboutTab();
        RefreshStaleSettingsPages();
        // r254：外观四页进入时按当前设置重灌一遍 —— 这些值可能被托盘菜单、便签编辑窗或别的机器改过
        if (idx >= 10 && idx <= 14) LpLoadAll();
        SyncNavFromTab(idx);
    }

    int _navTabIndex = -1;
    SeatPage? SeatPageInstance => SeatPageHost?.Content as SeatPage;
    GradesPage? GradesPageInstance => GradesPageHost?.Content as GradesPage;

    void EnsureSeatPage()
    {
        if (SeatPageHost != null && SeatPageHost.Content == null) SeatPageHost.Content = new SeatPage();
    }

    void EnsureGradesPage()
    {
        if (GradesPageHost != null && GradesPageHost.Content == null) GradesPageHost.Content = new GradesPage();
    }

    /// <summary>
    /// 切页时把「设置文件已经被改过、但界面还没跟上」的那一页重新装载（r115）。
    /// <para>覆盖所有改动来源：独立下发、随包应用、手动导入，甚至别人直接改 settings.json。
    /// 只在文件戳真的变过时才重载 —— 用户自己在该页填了一半、还没保存的输入不会被冲掉。</para>
    /// </summary>
    private void RefreshStaleSettingsPages()
    {
        try
        {
            var stamp = Store.SettingsStamp;
            if (TabReminder != null && ReferenceEquals(MainTabs.SelectedItem, TabReminder)
                && stamp != _stampReminder)
                ReloadReminderUi();
            if (TabInfoManage != null && ReferenceEquals(MainTabs.SelectedItem, TabInfoManage)
                && stamp != _stampInfo)
                LoadInfoSettings();
        }
        catch { /* 刷新失败不能挡住切页 */ }
    }

    // ---------------- P1 新导航（侧栏 5 组 + 二级分段条） ----------------
    // 设计要点：TabControl 的 9 个 TabItem 顺序、索引、x:Name 全部不变，
    // HeadlessTabs 样式只隐藏页头；「今日」追加在末尾 index 9。
    // 因此 SelectedIndex = 0/2/7/8、托盘命令、--shot main* 截图目标零回归。

    private static int GroupOfTab(int index) => index switch
    {
        9 => 0,        // 工作台（今日）
        0 => 1,        // 课程表
        15 => 2,       // 座位表（方案 A 一级页面）
        16 => 3,       // 成绩中心（方案 A 一级页面）
        4 or 5 => 4,   // 内容：通知公告 / 便签管理
        6 => 5,        // 消息：信息管理（同步设置 + 发布入口）
        >= 10 and <= 14 => 6, // 外观：界面主题 / 课表悬浮窗 / 通知悬浮窗 / 桌面背景 / 贴桌面（10~14）
        _ => 7,        // 设置：1 数据 / 2 显示 / 3 提醒 / 7 用户 / 8 关于
    };

    private void SyncNavFromTab(int index)
    {
        try { ApplyNavGroup(GroupOfTab(index), false); }
        catch { /* 导航外观失败不能影响内容加载 */ }
    }

    private void InitNavShell()
    {
        try
        {
            RefreshTodayPage();
            if (!_initialTabSet && MainTabs != null && MainTabs.Items.Count > 9)
                MainTabs.SelectedIndex = 9;
            ApplyNavGroup(GroupOfTab(MainTabs?.SelectedIndex ?? 0), false);
        }
        catch { }
    }

    /// <summary>
    /// r148：今日页四卡刷新。只读本机状态与既有台账，不在这里写盘、不另算口径。
    /// </summary>
    /// <summary>
    /// 教室机大屏长时间开着，课程卡「只看当前」要随时间自己往前走。
    /// 复用 2 秒轮询但只在分钟变化时重画一次，且只在工作台页可见时做。
    /// </summary>
    private void RefreshLessonScopeOnMinute()
    {
        if (!WorkspacePolicy.ShouldShowClassroomWorkbench(BoardSyncService.IsClassroomMachine)) return;
        if (MainTabs == null || MainTabs.SelectedIndex != 9) return;
        int minute = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
        if (minute == _lastLessonMinute) return;
        _lastLessonMinute = minute;
        if (_lessonScopeRefreshing) return;
        _lessonScopeRefreshing = true;
        try { RefreshTodayPage(); }
        catch { }
        finally { _lessonScopeRefreshing = false; }
    }

    private void RefreshTodayPage()
    {
        if (TxtTodaySubtitle == null || TxtTodayTodoValue == null) return;
        try
        {
            var st = Store.LoadSettings();
            var today = DateTime.Today;

            // r182：教师机看个人工作台；r220：教室机看本班工作台；其余账号仍是原四卡。
            bool classroomWorkbench = WorkspacePolicy.ShouldShowClassroomWorkbench(BoardSyncService.IsClassroomMachine);
            bool workbench = classroomWorkbench || ShouldShowWorkbench(st);
            bool classroomAdmin = classroomWorkbench && IsClassroomAdmin;
            if (WorkbenchRoot != null) WorkbenchRoot.Visibility = workbench ? Visibility.Visible : Visibility.Collapsed;
            if (LegacyTodayCards != null) LegacyTodayCards.Visibility = workbench ? Visibility.Collapsed : Visibility.Visible;
            if (TxtTodayFooterHint != null) TxtTodayFooterHint.Visibility = workbench ? Visibility.Collapsed : Visibility.Visible;
            if (TxtTodayPageTitle != null)
            {
                string pageTitle = classroomWorkbench
                    ? ClassroomWorkbenchTitle(CurrentDisplayClass(), classroomAdmin)
                    : workbench ? OwnWorkbenchTitle() : "今日";
                TxtTodayPageTitle.Text = pageTitle;

                // r230：页内大标题回来了（顶栏只写「班级公布栏 | 工作台」），
                // 两台机器各有自己的字号设置：教师机精确 5–48 号，教室机走大屏档位。
                // ★ r270：可见性改由展示态统一裁（这一行原来是硬写 Visible，于是贴桌面
                //   最多一分钟就把标题塞回「按没有标题调好」的缝里 —— 就是那个「标题自己回来」）。
                TxtTodayPageTitle.Visibility = Visibility.Visible;
                ApplyPageTitleStyle(classroomWorkbench, classroomAdmin);
            }
            if (workbench) { RefreshWorkbench(st, today); return; }

            // r157：今日页跟随顶栏的「显示对象」—— 教师模式看自己的课表，不再永远拿某个班的课。
            bool teacherMode = string.Equals(st.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
            string who = teacherMode ? (st.SelectedTeacher ?? "") : CurrentDisplayClass();
            var schedule = teacherMode ? Store.LoadTeacherSchedule() : Store.LoadSchedule();
            if (teacherMode && (schedule == null || !schedule.Classes.Any(c => c.ClassName == who)))
            {
                // 教师表还没整理出来 / 这位老师不在表里：退回班级视图，
                // 别让老师看到「暂无课表数据」还以为全校数据丢了。
                teacherMode = false;
                schedule = Store.LoadSchedule();
                who = CurrentDisplayClass();
            }
            // 教师视角的调 / 代课要换算到本人名下（与悬浮课表同一套逻辑、同一份数据）
            List<LessonOverride>? viewOverrides = null;
            if (teacherMode && schedule != null)
                viewOverrides = TeacherOverrideApplier.BuildTeacherOverrides(schedule, who, Store.LoadOverrides());

            var board = BoardBuilder.Build(who, st.SemesterStartMonday, schedule, today, viewOverrides, false);

            // 顶栏上下文：日期 / 星期 / 显示对象 / 教学周 / 单双周，调休与放假单独补一句
            string[] weeks = { "日", "一", "二", "三", "四", "五", "六" };
            string week = board.Plan?.SourceWeekLabel ?? WeekHelper.WeekLabel(today, st.SemesterStartMonday);
            string parity = board.Plan?.Parity == 1 ? "单周" : board.Plan?.Parity == 2 ? "双周" : "";
            string subDate = $"{today:yyyy 年 M 月 d 日} 星期{weeks[(int)today.DayOfWeek]}";
            string subWho = string.IsNullOrWhiteSpace(who) ? "" : teacherMode ? " · 我的课表 · " + who : " · " + who;
            string subRest = (string.IsNullOrWhiteSpace(week) ? "" : " · " + week)
                + (string.IsNullOrWhiteSpace(parity) ? "" : " · " + parity)
                + (board.IsMakeup ? " · " + board.DayTag : board.IsOff ? " · 今日放假" : "");
            // ★ r270：展示态一行页头放「日期 + 周次」就够 —— 「谁的工作台」标题里已经写了，
            //   再来一遍只是把一行撑长后被省略号吃掉。
            SetHeaderSubtitle(subDate + subWho + subRest, subDate + subRest);

            RefreshTodayTodoCard();
            RefreshTodayLessonCard(board, who, schedule == null, teacherMode);
            RefreshTodayUpdateCard(st);
            // r158：老师看自己课表时，第四张卡换成「我的班级速览」；
            // 管理员 / 教室机 / 看班级课表时仍是「本机状态」。
            if (teacherMode) RefreshTodayClassesCard(board, who);
            else RefreshTodayStatusCard(st);
        }
        catch (Exception ex)
        {
            SetHeaderSubtitle("今日概览暂时不可用：" + ex.Message, "今日概览暂时不可用");
        }
    }

    /// <summary>
    /// r182 / r204：工作台判据。★ 教室机只看 IsClassroomMachine，不看角色。
    /// <para>★ r204：管理员<b>兼课</b>时也进工作台 —— 这类账号的主业是教师，管理员只是多出来的权限。
    /// 认人的办法与登录时切自己课表完全一致（<see cref="ResolveOwnTeacherName"/>），
    /// 纯管理岗对不上教师表里的任何人，仍旧看全校四卡。</para>
    /// <para>游客 / 学生一律原四卡。</para>
    /// </summary>
    private static bool ShouldShowWorkbench(AppSettings st)
    {
        if (st == null) return false;
        bool adminIsTeacher = false;
        if (string.Equals(UserSession.Role, UserRole.Admin, StringComparison.OrdinalIgnoreCase))
            adminIsTeacher = !string.IsNullOrWhiteSpace(ResolveOwnTeacherName(
                UserSession.Current, Store.LoadTeacherSchedule(), BoardSyncService.IsClassroomMachine));
        return WorkspacePolicy.ShouldShowWorkbench(BoardSyncService.IsClassroomMachine, UserSession.Role, adminIsTeacher);
    }

    /// <summary>
    /// 教师工作台首屏。★ 只做聚合呈现：课表仍走 BuildTeacherOverrides + BoardBuilder，
    /// 待办仍走 PendingTodoService，绝不在这里另算口径或写班级数据。
    /// </summary>
    /// <summary>
    /// <summary>教师工作台页标题：认得出人就叫「某某老师工作台」，认不出退回「我的工作台」。</summary>
    private static string OwnWorkbenchTitle()
    {
        var teachers = Store.LoadTeacherSchedule();
        string me = ResolveOwnTeacherName(UserSession.Current, teachers, false) ?? "";
        string name = me.Length > 0 ? me : (UserSession.Current?.Caption ?? "").Trim();
        return (name.Length > 0 ? name : "我") + "老师工作台";
    }

    /// <summary>教室机页标题：电教管理员看到「某班工作台」，其余账号仍是原来的「某班班级工作台」。</summary>
    internal static string ClassroomWorkbenchTitle(string className, bool isClassroomAdmin)
        => (className ?? "").Trim() + (isClassroomAdmin ? "工作台" : "班级工作台");

    /// <summary>当前是不是「教室机 + 电教管理员」：本轮大屏标题与格式编辑只对这个组合生效。</summary>
    internal static bool IsClassroomAdmin
        => WorkspacePolicy.ShouldShowClassroomWorkbench(BoardSyncService.IsClassroomMachine)
           && WorkspacePolicy.CanEditClassroomModules(true, UserSession.Role);

    /// <summary>
    /// r231：页内大标题的样式入口。<b>两台机器同一套算法</b>，只有取值范围不同：
    /// 教室机走 <see cref="AppSettings.ClassroomTitleStyle"/>（5–96，默认 24 号黑色加粗），
    /// 教师机走 <see cref="AppSettings.WorkspaceTitleStyle"/>（5–48，默认 20 常规）。
    /// <para>★ 两台机器分开存：老师在自己电脑上把标题调到 14 号，不该把教室大屏也调小。</para>
    /// </summary>
    private void ApplyPageTitleStyle(bool classroom, bool classroomAdmin)
    {
        if (TxtTodayPageTitle == null) return;

        // 教室机上「不是电教管理员」= 不套大屏标题，整支回落到主题样式
        if (classroom && !classroomAdmin)
        {
            ClearPageTitleStyle();
            return;
        }

        var st = Store.LoadSettings();
        var s = classroom
            ? st.ClassroomTitleStyle ?? WorkbenchTitleStyleWindow.DefaultStyle()
            : st.WorkspaceTitleStyle ?? WorkbenchTitleStyleWindow.WorkspaceDefault();
        double def = classroom ? 24 : 20;
        double max = classroom ? 96 : 48;

        TxtTodayPageTitle.FontSize = Math.Clamp(s.ResolveSize(def), WorkbenchTextStyle.MinSize, max);
        TxtTodayPageTitle.FontWeight = s.Bold ? FontWeights.Bold : FontWeights.Normal;
        if (string.IsNullOrWhiteSpace(s.Color))
        {
            TxtTodayPageTitle.ClearValue(TextBlock.ForegroundProperty);
            return;
        }
        try
        {
            TxtTodayPageTitle.Foreground = new SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(s.Color));
        }
        catch
        {
            TxtTodayPageTitle.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    /// <summary>把页标题交回主题样式（切账号 / 换机器时用）。</summary>
    private void ClearPageTitleStyle()
    {
        if (TxtTodayPageTitle == null) return;
        TxtTodayPageTitle.ClearValue(TextBlock.FontSizeProperty);
        TxtTodayPageTitle.ClearValue(TextBlock.FontWeightProperty);
        TxtTodayPageTitle.ClearValue(TextBlock.ForegroundProperty);
    }

    /// r218：工作台<b>永远看账号本人的课表</b>，与顶栏「显示对象」彻底解耦。
    /// 老师在顶栏切到别的班 / 别的老师，只是改悬浮课表看谁，不能把工作台的
    /// 「我的任教班 / 今日我的课」也换成别人的数据；切回来自然还是自己的。
    /// </summary>
    internal static (string Who, bool TeacherMode, ScheduleFile? Schedule) OwnWorkbenchSchedule()
    {
        var teachers = Store.LoadTeacherSchedule();
        string me = ResolveOwnTeacherName(UserSession.Current, teachers, false) ?? "";
        if (!string.IsNullOrWhiteSpace(me) && teachers?.Classes?.Any(c => c.ClassName == me) == true)
            return (me, true, teachers);

        // 账号在教师表里认不出人（例如还没整理教师课表）：退回本人的班级课表，
        // 绝不退回顶栏当前选中的那个班 —— 那正是本次要修的串班问题。
        var schedule = Store.LoadSchedule();
        string own = UserSession.Current?.HeadClassNames?
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && (schedule?.Classes?.Any(x => x.ClassName == c) ?? false))
            ?? "";
        if (own.Length == 0)
            own = (UserSession.Current?.ClassNames ?? new List<string>())
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && (schedule?.Classes?.Any(x => x.ClassName == c) ?? false))
                ?? "";
        return (own, false, schedule);
    }

    /// <summary>节次时间：课表行没带 TimeRange 时从作息表 Bell 按节次补（教师表导入常见空值）。</summary>
    internal static string WorkbenchPeriodTime(ScheduleFile? schedule, PeriodRow row)
    {
        string s = (row.TimeRange ?? "").Trim().Replace('-', '–');
        if (s.Length > 0) return s;
        string bell = schedule?.Bell?.Periods?.FirstOrDefault(p => p.Index == row.Period)?.TimeRange ?? "";
        return (bell.Trim().Length > 0 ? bell.Trim().Replace('-', '–') : (row.PeriodText ?? ""));
    }

    /// <summary>
    /// 工作台课程行第一行到底写什么：<b>统一成「第N节 · HH:MM–HH:MM」</b>。
    ///
    /// <para><b>为什么要统一：</b>以前这一行直接取 <see cref="WorkbenchPeriodTime"/> 的结果 ——
    /// 课表行带了时间就写时间（<c>15:45–16:25</c>），没带时间就退回节次（<c>第6节</c>）。
    /// 同一张卡里三行各有各的样子，看着像数据错了，其实只是作息表里那几节没填时间。</para>
    ///
    /// <para><b>为什么不干脆只写时间：</b>老师嘴里说的是「第几节」，课表页、提醒、调课记录
    /// 也全按节次说话；只写时间等于把节次藏起来。</para>
    ///
    /// <para><b>为什么不干脆只写节次：</b>「第 8 节 15:45 上课」这类判断（还剩几分钟、要不要抢占屏幕）
    /// 老师得心算。两个都在，读起来最省事：节次在前定位，时间在后看钟。</para>
    ///
    /// <para>时间取不到（作息表没配这一节）就只写节次，不再出现「一天三行三种样式」。</para>
    /// </summary>
    internal static string WorkbenchPeriodLabel(ScheduleFile? schedule, PeriodRow row)
    {
        string period = (row.PeriodText ?? "").Trim();
        if (period.Length == 0 && row.Period > 0) period = "第" + row.Period + "节";
        string time = WorkbenchPeriodTime(schedule, row);
        // WorkbenchPeriodTime 在没时间时会退回 PeriodText，别写成「第6节 · 第6节」
        if (time.Length == 0 || string.Equals(time, period, StringComparison.Ordinal)) return period;
        if (period.Length == 0) return time;
        return period + " · " + time;
    }

    /// <summary>
    /// 课程行的原始时间段（<c>10:00–10:45</c>），给「只看当前」当数据源用。
    /// <para>★ 与 <see cref="WorkbenchPeriodLabel"/> 分开：那个是展示文案（带「第N节 ·」前缀），
    /// 这个只留时间。作息表里这一节没配时间时返回空串 —— 让调用方走「没配时间」兜底，
    /// 而不是把「第6节」三个字当成时间硬解析。</para>
    /// </summary>
    internal static string WorkbenchPeriodRange(ScheduleFile? schedule, PeriodRow row)
    {
        string t = WorkbenchPeriodTime(schedule, row);
        return t.IndexOf(':') >= 0 ? t : "";
    }

    private void RefreshWorkbench(AppSettings st, DateTime today)
    {
        if (WorkspacePolicy.ShouldShowClassroomWorkbench(BoardSyncService.IsClassroomMachine))
        {
            RefreshClassroomWorkbench(st, today);
            return;
        }
        var (who, teacherMode, schedule) = OwnWorkbenchSchedule();
        List<LessonOverride>? viewOverrides = null;
        if (teacherMode && schedule != null)
            viewOverrides = TeacherOverrideApplier.BuildTeacherOverrides(schedule, who, Store.LoadOverrides());
        var board = BoardBuilder.Build(who, st.SemesterStartMonday, schedule, today, viewOverrides, false);

        string[] weeks = { "日", "一", "二", "三", "四", "五", "六" };
        string week = board.Plan?.SourceWeekLabel ?? WeekHelper.WeekLabel(today, st.SemesterStartMonday);
        string subDate = $"{today:yyyy 年 M 月 d 日} 星期{weeks[(int)today.DayOfWeek]}";
        string subWho = string.IsNullOrWhiteSpace(who) ? "" : teacherMode ? " · 我的课表 · " + who : " · " + who;
        string subRest = (string.IsNullOrWhiteSpace(week) ? "" : " · " + week)
            + (board.IsMakeup ? " · " + board.DayTag : board.IsOff ? " · 今日放假" : "");
        string subtitle = subDate + subWho + subRest;

        var timeline = new List<AgendaEntry>();
        int changedCount = 0;
        foreach (var r in board.Rows.Where(x => !x.IsFixed && x.Period > 0 && x.Lessons.Count > 0)
                                    .OrderBy(x => x.Period))
        {
            var lesson = r.Lessons.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.DisplaySubject)) ?? r.Lessons[0];
            // ★ r234：调代标记细分 —— OverrideType 只有「调」「代」两种，笼统写「调代」看不出这节到底是被调走了还是别人代上
            bool isSub = lesson.OverrideType == "代";
            bool changed = lesson.IsOverridden || isSub;
            if (changed) changedCount++;
            timeline.Add(new AgendaEntry
            {
                Time = WorkbenchPeriodLabel(schedule, r),
                TimeRange = WorkbenchPeriodRange(schedule, r),
                Title = lesson.DisplaySubject,
                // ★ r234：说明只留班级 —— 教师课表的 Teacher 字段装的就是班级名（TeacherPrefix=「班级：」），
                //   右上角已有调课 / 代课标记，再来一句「调课 · 任课 初二(3)班」就是同一个信息说两遍。
                Detail = (lesson.Teacher ?? "").Trim(),
                Kind = changed ? "course-change" : "course",
                KindName = isSub ? "代课" : changed ? "调课" : "课程",
                Color = changed ? "#F59E0B" : "#3B82F6",
                Source = "课表",
                SortKey = r.Period * 100
            });
        }

        var todo = PendingTodoService.Compute();
        string todoValue = todo.Todo > 0 ? todo.Todo + " 条待办" : "没有待办";
        string todoDetail = todo.Todo > 0
            ? $"待裁决 {todo.NeedDecision} · 待核对 {todo.NeedVerify}"
              + (todo.Conflict > 0 ? " · 冲突 " + todo.Conflict : "")
            : "收发信息都已办结，托盘角标也会自动清空。";

        var agendaBoard = Store.LoadPersonalAgenda();
        var agenda = PersonalAgendaService.CustomEntriesForDate(agendaBoard, today);

        var lib = Store.LoadResourceLibrary();
        var recent = ResourceLibraryService.Search(lib, "", null).Take(3).ToList();
        var modules = WorkspaceModuleKeys.Normalize(st.WorkspaceModules, st.WorkspacePreset);
        int lessonCount = board.Rows.Count(r => !r.IsFixed && r.Period > 0 && r.Lessons.Count > 0);

        var model = new WorkbenchModel
        {
            LessonMeta = lessonCount + " 节 · 调代 " + changedCount + " 处",
            Timeline = timeline,
            LessonCount = lessonCount,
            ChangedCount = changedCount,
            TodoValue = todoValue,
            TodoDetail = todoDetail,
            TodoUrgent = todo.Todo > 0,
            Agenda = agenda,
            RecentResources = recent,
            ResourceCount = lib.Items?.Count ?? 0,
            Modules = modules,
            // 教师机现在也能调字号：默认 12.5 号 = 和以前一模一样，逐卡覆盖存在 WorkspaceCardStyles
            CardTextStyle = st.WorkspaceCardTextStyle,
            CardStyles = st.WorkspaceCardStyles,
            CardOrder = st.WorkspaceCardOrder,
            AutoWrap = st.WorkspaceAutoWrap,
            ColumnCount = WorkspaceModuleKeys.NormalizeColumnCount(st.WorkspaceColumnCount, 3),
            Columns = ColumnsFrom(st.WorkspaceColRatios, st.WorkspaceColBases,
                WorkspaceModuleKeys.NormalizeColumnCount(st.WorkspaceColumnCount, 3),
                st.WorkspaceColARatio, st.WorkspaceColCRatio),
            // 成绩速览卡（v0.8 · 图 01）：只读本机成绩册最近一场考试；模块没开就不读盘
            GradeCard = LoadGradeCardForWorkbench(modules)
        };

        // ① 我的任教班：一行一个班，行内带今天的节次 + 作业 / 缺交 ——
        //    ★ 作业公示与缺交名单并进这张卡：两件事都是任教班级的事项，
        //    老师看完这个班板上有啥，右上角「教室机当前内容」就能接着发一条。
        var periods = ClassPeriodMap(board);
        var classKeys = TeachingClasses().Select(BriefClassKey).Where(k => k.Length > 0).ToList();
        int ownClassCount = classKeys.Count;
        // 今天要去的代课班通常不在账号任教班里，也要列出来 —— 否则「今天没课」会和课表打架
        foreach (var k in periods.Keys)
            if (!classKeys.Contains(k, StringComparer.Ordinal)) classKeys.Add(k);
        var sentByClass = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        try
        {
            foreach (var r in BoardSyncService.LoadState().Records)
            {
                if (r?.Order == null) continue;
                if (r.Direction != BoardSyncConsts.DirOut) continue;
                if (r.Order.IsRevoke) continue;
                if (r.Order.CreatedAt.Date != today.Date) continue;
                if (!PendingTodoService.IsMine(r.Order)) continue;
                string ck = BriefClassKey(r.Order.ClassKey);
                if (ck.Length == 0) continue;
                string ent = (r.Order.Entity ?? "").Trim().ToLowerInvariant();
                if (ent.Length == 0) ent = BoardSyncConsts.EntityHomework;
                if (!sentByClass.TryGetValue(ck, out var m))
                    sentByClass[ck] = m = new Dictionary<string, int>(StringComparer.Ordinal);
                m[ent] = (m.TryGetValue(ent, out int n) ? n : 0) + 1;
            }
        }
        catch { /* 台账读不了不影响其它卡片 */ }

        // 要读现场的班 = 任教班 + 今天要去的代课班
        var boardClasses = TeachingClasses();
        foreach (var k in classKeys)
        {
            if (boardClasses.Any(c => WorkspaceCards.Brief(c) == k)) continue;
            string? real = ClassNames.FirstOrDefault(c => WorkspaceCards.Brief(c) == k);
            if (!string.IsNullOrWhiteSpace(real)) boardClasses.Add(real);
        }

        // ② 现场一律按<b>任教班</b>读教室机上报的快照，不读本机的 homework.json / duty.json ——
        //    那是「本机当前配置班级」的一份文件，拿它当任教班现场等于把别班内容显示成你的。
        //    ★ 共享盘 I/O 不能上 UI 线程：这里只取缓存（Peek），没有就写「正在读」，后台读完再回填。
        var viewDigests = boardClasses
            .Select(c => ClassBoardProbe.Peek(c) ?? new ClassBoardDigest
            {
                ClassKey = c,
                Problem = "正在读这间教室的现场…"
            })
            .ToList();
        int snapOk = viewDigests.Count(x => x.HasSnapshot);

        // ②-2 「只看我教的科目」（r205）：科目从<b>教师课表</b>里按班算出来 ——
        //      同一个老师在不同班教的科目可能不一样（一班数学、二班物理），
        //      所以是「班 → 科目集合」，不是账号上一个全局科目。
        //      教师表里查不到这个人时退回账号上填的任课科目；两处都没有就不过滤，并在卡上说明。
        Dictionary<string, HashSet<string>>? ownSubjects = null;
        string ownSubjectText = "";
        if (st.WorkspaceOnlyOwnSubjects)
        {
            var teachers = Store.LoadTeacherSchedule();
            string me = ResolveOwnTeacherName(UserSession.Current, teachers, BoardSyncService.IsClassroomMachine) ?? "";
            if (me.Length == 0 && teacherMode) me = who;
            ownSubjects = WorkspaceCards.OwnSubjects(teachers, me);
            if (ownSubjects.Count == 0)
                ownSubjects = WorkspaceCards.SameSubject(classKeys, UserSession.Current?.Subject);
            ownSubjectText = string.Join("、", ownSubjects.Values.SelectMany(x => x)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCulture)
                .Take(4));
            if (ownSubjects.Count == 0) ownSubjects = null;
        }
        string filterNote = !st.WorkspaceOnlyOwnSubjects ? ""
            : ownSubjects == null ? " · 没查到你的任课科目，这次没有过滤"
            : " · 只看我的科目（" + ownSubjectText + "）";

        model.ClassWorkRows = WorkspaceCards.ClassWorkLines(viewDigests, periods, sentByClass, 8, ownSubjects);
        model.ClassesMeta = classKeys.Count + " 个班"
            + (classKeys.Count > ownClassCount ? " · 含今日代课" : "");
        model.ClassesNote = (boardClasses.Count == 0
            ? "还没有任教班级，去「信息管理 → 任教班级」里加。"
            : snapOk == 0 ? "正在读各班现场…"
            : snapOk < boardClasses.Count ? "正在读其余班级…"
            : "作业与缺交取自教室机现场；选中某个班可看「教室机当前内容」。") + filterNote;

        // ③ 今日值日：班主任每天要盯的事，单独一张卡（只列今天真排了值日的班）
        model.DutyRows = WorkspaceCards.DutyLines(viewDigests, 8);
        model.DutyMeta = snapOk == 0 ? "" : model.DutyRows.Count + " 个班有值日";

        // ④ 管理员专属卡：只有管理员账号会算出行；开关没打开就不算，省一次读盘
        if (modules.TryGetValue(WorkspaceModuleKeys.Admin, out bool adminOn) && adminOn && UserSession.IsAdmin)
        {
            try
            {
                var sch = Store.LoadSchedule();
                var teachers = Store.LoadTeacherSchedule();
                var users = Store.LoadUsers();
                int clsCount = sch?.Classes?.Count ?? 0;
                int tchCount = teachers?.Classes?.Count ?? 0;
                int userAll = users?.Users?.Count ?? 0;
                int userOn = users?.Users?.Count(u => u.Enabled) ?? 0;
                model.AdminRows = new List<string>
                {
                    "全校课表：" + clsCount + " 个班 · " + tchCount + " 位教师",
                    "账号：" + userAll + " 个（启用 " + userOn + " 个）"
                };
                model.AdminMeta = "仅管理员可见";
            }
            catch { model.AdminRows = new List<string> { "管理信息暂时读不到。" }; }
        }

        // ⑤ 倒计时横幅：本机倒计时便签里最近一个还没过期的事件（带「第 N 周 · 星期几」）
        try { model.Countdown = WorkspaceCards.CountdownBanner(Store.LoadCountdown(), today, st.SemesterStartMonday); }
        catch { model.Countdown = null; }

        // ⑥ 通知：只取还在有效期的（已撤下 / 已过期的通知不该占工作台的位置）
        try
        {
            var notices = Store.LoadNotifications();
            model.NoticeRows = WorkspaceCards.NoticeRows(notices, 3);
            model.NoticeMeta = notices.Count + " 条";
        }
        catch { model.NoticeRows = new List<WorkspaceCards.ClassBoardLine>(); }

        // ⑥b 自定义便签：本机便签摊一张卡（和通知分开，这些只在本机、自己看）
        try
        {
            var notes = Store.LoadSettings().CustomNotes ?? new List<CustomNote>();
            model.CustomNoteRows = WorkspaceCards.CustomNoteRows(notes, 4);
            int shown = notes.Count(x => x.Visible);
            model.CustomNotesMeta = notes.Count == 0
                ? ""
                : "本机 " + notes.Count + " 张" + (shown == notes.Count ? "" : " · 收起 " + (notes.Count - shown));
        }
        catch
        {
            model.CustomNoteRows = new List<WorkspaceCards.ClassBoardLine>();
            model.CustomNotesMeta = "";
        }

        // ⑦ 消息台账
        try { model.LedgerText = WorkspaceCards.LedgerToday(BoardSyncService.LoadState(), today).Text; }
        catch { model.LedgerText = "台账暂时读不到。"; }

        WorkbenchRoot.Render(model);
        // 顶栏副标题保持与四卡一致，切回原视图时不会出现旧文案
        TxtTodaySubtitle.ClearValue(TextBlock.FontSizeProperty);
        // ★ r270：走统一出口 —— 展示态用短版（日期 + 周次），普通态用长版
        SetHeaderSubtitle(subtitle, subDate + subRest);

        // ⑧ 后台补读各班现场（缓存过期 / 第一次打开才真的读盘）
        KickClassBoardProbe(boardClasses, periods, sentByClass, ownSubjects);

        // ★ 隐藏的四卡仍照常刷新，但它们<b>跟随顶栏显示对象</b>（与工作台解耦）：
        //   关掉工作台后切回原四卡时不能看到过期数据；诊断 r157 也按这个口径验。
        RefreshLegacyCards(st, today);
    }

    /// <summary>
    /// 工作台「成绩速览」卡的取数入口（v0.8）：只在教师机、且模块键 <c>grades</c> 打开时读本机成绩册。
    /// <para>★ 口径全在 <see cref="WorkspaceCards.GradeCard"/>（只读不写盘）；这里只负责取当前账号的
    /// 任课科目与任教班，任何读取异常都退回 null（整卡不出现，不影响工作台其它卡）。</para>
    /// <para>★ v1.2 多班：班级<b>只在任教班里挑</b>，默认「最近有考试的任教班」；老师点过卡上 chips
    /// 就记在 <c>WorkbenchGradeCardClass</c>，下次打开优先它。</para>
    /// </summary>
    /// <summary>r336：诊断直接调同一取数入口，验学生 / 游客拿不到成绩卡（老师能拿到）。</summary>
    internal static WorkspaceCards.GradeCardInfo? DiagLoadGradeCardForWorkbench(IReadOnlyDictionary<string, bool> modules)
        => LoadGradeCardForWorkbench(modules);

    private static WorkspaceCards.GradeCardInfo? LoadGradeCardForWorkbench(IReadOnlyDictionary<string, bool> modules)
    {
        try
        {
            // r336：学生（含电教管理员）/ 游客不读成绩册，工作台也不出「成绩速览」卡
            if (!GradesAccessOn()) return null;
            if (modules == null || !modules.TryGetValue(WorkspaceModuleKeys.Grades, out bool on) || !on) return null;
            if (!ScheduleCore.Models.BuiltInModules.IsEnabled(Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Grades)) return null;
            string subj = UserSession.Subject;
            var cls = UserSession.SessionClassNames;
            string saved = "";
            try
            {
                var st = Store.LoadSettings();
                string who = UserSession.Current?.Username?.Trim() ?? "";
                if (who.Length > 0 && st.WorkbenchGradeCardClassByUser.TryGetValue(who, out var v))
                    saved = v ?? "";
            }
            catch { }
            return WorkspaceCards.GradeCard(ScheduleCore.Grades.GradeStore.Load(), subj, cls, "数学", saved);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原四卡（隐藏时也在刷）的取数口径：完全跟随顶栏的显示对象。</summary>
    private void RefreshLegacyCards(AppSettings st, DateTime today)
    {
        bool teacherMode = string.Equals(st.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
        string who = teacherMode ? (st.SelectedTeacher ?? "") : CurrentDisplayClass();
        var schedule = teacherMode ? Store.LoadTeacherSchedule() : Store.LoadSchedule();
        if (teacherMode && (schedule == null || !schedule.Classes.Any(c => c.ClassName == who)))
        {
            teacherMode = false;
            schedule = Store.LoadSchedule();
            who = CurrentDisplayClass();
        }
        List<LessonOverride>? viewOverrides = null;
        if (teacherMode && schedule != null)
            viewOverrides = TeacherOverrideApplier.BuildTeacherOverrides(schedule, who, Store.LoadOverrides());
        var board = BoardBuilder.Build(who, st.SemesterStartMonday, schedule, today, viewOverrides, false);
        RefreshTodayTodoCard();
        RefreshTodayLessonCard(board, who, schedule == null, teacherMode);
        RefreshTodayUpdateCard(st);
        if (teacherMode) RefreshTodayClassesCard(board, who); else RefreshTodayStatusCard(st);
    }

    /// <summary>
    /// r220：教室机班级工作台。数据源全是<b>本机本班</b>：作业 / 缺交 / 值日便签、课表、通知、台账。
    /// ★ 不碰共享目录的写入口径 —— 教室机仍是板书唯一写者，这里只读呈现。
    /// </summary>
    private void RefreshClassroomWorkbench(AppSettings st, DateTime today)
    {
        string cls = CurrentDisplayClass();
        var schedule = Store.LoadSchedule();
        var board = BoardBuilder.Build(cls, st.SemesterStartMonday, schedule, today, Store.LoadOverrides(), false);

        var timeline = new List<AgendaEntry>();
        int changed = 0;
        foreach (var r in board.Rows.Where(x => !x.IsFixed && x.Period > 0 && x.Lessons.Count > 0)
                                    .OrderBy(x => x.Period))
        {
            var lesson = r.Lessons.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.DisplaySubject)) ?? r.Lessons[0];
            // ★ r234：调代标记同样细分（教室机大屏与教师机同一口径）
            bool isSub = lesson.OverrideType == "代";
            bool isChanged = lesson.IsOverridden || isSub;
            if (isChanged) changed++;
            timeline.Add(new AgendaEntry
            {
                Time = WorkbenchPeriodLabel(schedule, r),
                TimeRange = WorkbenchPeriodRange(schedule, r),
                Title = lesson.DisplaySubject,
                Detail = (isChanged ? lesson.OverrideType + "课 · " : "")
                         + (string.IsNullOrWhiteSpace(lesson.Teacher) ? "" : "任课 " + lesson.Teacher),
                Kind = isChanged ? "course-change" : "course",
                KindName = isSub ? "代课" : isChanged ? "调课" : "课程",
                Color = isChanged ? "#F59E0B" : "#3B82F6",
                Source = "课表",
                SortKey = r.Period * 100
            });
        }

        // 本班作业公示 / 缺交名单：★ 分成两张独立卡，后排一眼分清「要做什么」和「谁没交」
        // ★ 每行分成「科目」+「内容」两段：卡片选了「跟随便签」时，科目跟便签的科目色、
        //   内容跟便签的内容色。光靠一整行一个颜色，科目那一截永远显示成内容色（用户报的「科目没跟色」）。
        var homework = new List<WorkspaceCards.ClassBoardLine>();
        var hw = Store.LoadHomework();
        foreach (var h in hw?.LiveItems ?? Enumerable.Empty<HomeworkItem>())
        {
            string subject = (h.Subject ?? "").Trim();
            string content = (h.Content ?? "").Trim();
            homework.Add(new WorkspaceCards.ClassBoardLine
            {
                ClassKey = cls, Text = subject + "：" + content,
                Head = subject, Sep = "：", Tail = content,
                Tip = "作业公示 · " + subject, HasSnapshot = true,
                TitleColor = h.SubjectStyle?.Color ?? "",
                BodyColor = h.ContentStyle?.Color ?? ""
            });
        }
        var missing = new List<WorkspaceCards.ClassBoardLine>();
        var miss = Store.PeekMissingBoard();
        foreach (var m in miss.LiveItems)
        {
            string subject = (m.Subject ?? "").Trim();
            string students = (m.Students ?? "").Trim();
            missing.Add(new WorkspaceCards.ClassBoardLine
            {
                ClassKey = cls, Text = subject + "：" + students,
                Head = subject, Sep = "：", Tail = students,
                Tip = "缺交名单 · " + subject, HasSnapshot = true,
                TitleColor = m.SubjectStyle?.Color ?? "",
                BodyColor = m.ContentStyle?.Color ?? ""
            });
        }

        var duty = new List<WorkspaceCards.ClassBoardLine>();
        string day = TodayDutyDayName();
        var dutyBoard = Store.LoadDuty();
        foreach (var d in dutyBoard.LiveItems.Where(x => x.Day == day || x.Day == "每天")
                                             .OrderBy(x => x.DayOrder()))
        {
            string role = (d.Duty ?? "").Trim();
            string names = (d.Names ?? "").Trim();
            duty.Add(new WorkspaceCards.ClassBoardLine
            {
                ClassKey = cls,
                Text = role + (names.Length > 0 ? " · " + names : ""),
                Head = role, Sep = " · ", Tail = names,
                Tip = d.DayText(), HasSnapshot = true,
                // 值日条目本身没有逐条样式：岗位跟便签标题色、人员跟便签正文色（各自为空 = 跟随主题）
                TitleColor = dutyBoard.TitleStyle?.Color ?? "",
                BodyColor = dutyBoard.ContentStyle?.Color ?? ""
            });
        }

        List<Notification> notices;
        try { notices = Store.LoadNotifications(); }
        catch { notices = new List<Notification>(); }
        var noticeRows = WorkspaceCards.NoticeRows(notices, 3);

        // 自定义便签：教室机也只读本机 settings.json，不同步、不下发（自己是自己记的）
        var customRows = new List<WorkspaceCards.ClassBoardLine>();
        string customMeta = "";
        try
        {
            var customNotes = Store.LoadSettings().CustomNotes ?? new List<CustomNote>();
            customRows = WorkspaceCards.CustomNoteRows(customNotes, 4);
            int customShown = customNotes.Count(x => x.Visible);
            customMeta = customNotes.Count == 0
                ? ""
                : "本机 " + customNotes.Count + " 张"
                  + (customShown == customNotes.Count ? "" : " · 收起 " + (customNotes.Count - customShown));
        }
        catch { }
        string ledger;
        try { ledger = WorkspaceCards.LedgerToday(BoardSyncService.LoadState(), today).Text; }
        catch { ledger = "台账暂时读不到。"; }

        string lessonScope = WorkspaceModuleKeys.NormalizeLessonScope(st.ClassroomLessonScope);
        string scopeNote = "";
        List<AgendaEntry> shownLessons = timeline;
        if (lessonScope == WorkspaceModuleKeys.LessonScopeFocus)
            shownLessons = FocusLessonEntries(timeline, DateTime.Now, out scopeNote);
        var model = new WorkbenchModel
        {
            ClassroomMode = true,
            LessonMeta = lessonScope == WorkspaceModuleKeys.LessonScopeFocus
                ? "当前 " + shownLessons.Count + " 节"
                : timeline.Count + " 节 · 调代 " + changed + " 处",
            Timeline = shownLessons,
            LessonCount = timeline.Count,
            ChangedCount = changed,
            LessonScope = lessonScope,
            LessonScopeNote = scopeNote,
            ClassWorkRows = homework.Concat(missing).ToList(),
            ClassesMeta = cls + " · 作业 " + (hw?.LiveCount ?? 0) + " 条 · 缺交 " + miss.LiveCount + " 条",
            ClassesNote = "取自本机板书便签；点「编辑值日」可改今天的安排。",
            HomeworkRows = homework,
            HomeworkMeta = cls + " · " + homework.Count + " 条",
            MissingRows = missing,
            MissingMeta = cls + " · " + missing.Count + " 条",
            CardTextStyle = st.ClassroomCardTextStyle,
            CardStyles = st.ClassroomCardStyles,
            DutyRows = duty,
            DutyMeta = day + " " + duty.Count + " 条",
            NoticeRows = noticeRows,
            NoticeMeta = notices.Count + " 条",
            CustomNoteRows = customRows,
            CustomNotesMeta = customMeta,
            LedgerText = ledger,
            Modules = WorkspaceModuleKeys.NormalizeClassroom(st.ClassroomWorkspaceModules),
            CardOrder = st.ClassroomCardOrder,
            // 教室机也吃同一个开关（r256）：默认开 = 原来"整行折行"的观感不变
            AutoWrap = st.ClassroomAutoWrap,
            ColumnCount = WorkspaceModuleKeys.NormalizeColumnCount(st.ClassroomColumnCount, 2),
            Columns = ColumnsFrom(st.ClassroomColRatios, st.ClassroomColBases,
                WorkspaceModuleKeys.NormalizeColumnCount(st.ClassroomColumnCount, 2),
                0, 0),
            QuickLaunch = st.QuickLaunchers ?? new List<QuickLaunchItem>()
        };
        try { model.Countdown = WorkspaceCards.CountdownBanner(Store.LoadCountdown(), today, st.SemesterStartMonday); }
        catch { model.Countdown = null; }

        string[] weeks = { "日", "一", "二", "三", "四", "五", "六" };
        string subDate = $"{today:yyyy 年 M 月 d 日} 星期{weeks[(int)today.DayOfWeek]}";
        // ★ r270：展示态页头一行 —— 「八年级(22)班」标题里已经写了，只留日期与「本班现场」
        SetHeaderSubtitle(subDate + " · " + cls + " · 本班现场", subDate + " · 本班现场");
        // 大屏上标题下面那行日期/班级也不要太小，和卡片正文保持同一档视觉
        double subSize = Math.Clamp(
            (st.ClassroomCardTextStyle ?? new WorkbenchTextStyle { SizeLevel = 2, Size = 20 }).ResolveSize(20) * 0.9, 14, 24);
        TxtTodaySubtitle.FontSize = subSize;
        WorkbenchRoot.Render(model);
        // 隐藏的四卡仍按顶栏口径刷新，切回旧视图时不出现过期数据
        RefreshLegacyCards(st, today);
    }

    /// <summary>工作台按钮：日程 / 资料 / 设置开独立窗，其余复用原导航动作，不新写发布逻辑。</summary>
    private void WorkbenchRoot_ActionRequested(object sender, string action)
    {
        try
        {
            // 工作台资料卡的双击 / 右键快捷操作都带 Id 过来，避免只靠文件名找错条目
            if (action.StartsWith("resourceopen|", StringComparison.Ordinal)
                || action.StartsWith("resourcefolder|", StringComparison.Ordinal)
                || action.StartsWith("resourcenote|", StringComparison.Ordinal)
                || action.StartsWith("resourcemove|", StringComparison.Ordinal))
            {
                RunWorkbenchResourceAction(action);
                return;
            }
            if (action == "todo")
            {
                OpenMyTodos();
                return;
            }
            // v0.7 成绩中心：只在本机读写 grades.json（教师机）；r336 起学生 / 游客统一拒绝（与胶囊、浮层同一口径）
            if (action == "grades")
            {
                if (!GradesAccessOn())
                {
                    TxtStatus.Text = QuickActionCatalog.DenyReason(QuickActionCatalog.GradesPage);
                    return;
                }
                ApplyNavGroup(3, true);
                return;
            }
            // v0.6 座位表 / 考勤 / 点评：本机模块，关闭只隐藏入口不删 seat 数据
            if (action == "seat")
            {
                if (!ScheduleCore.Models.BuiltInModules.IsEnabled(Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Seat))
                {
                    TxtStatus.Text = "座位表模块未启用，可在「设置模块 → 模块管理」里打开。";
                    return;
                }
                ApplyNavGroup(2, true);
                return;
            }
            // 主花名册（C1）：教师 / 管理员可用，电教管理员与游客不开放；数据目录 DataDir\roster\roster.json
            if (action == "roster")
            {
                if (!RosterBookWindow.CanAccess)
                {
                    TxtStatus.Text = RosterBookWindow.DenyText;
                    return;
                }
                OpenRosterBook();
                return;
            }
            // v1.7：设置 → 模块管理（所有教师可改，学生账号不开放）
            if (action == "modules")
            {
                var mdlg = new ModuleManagerWindow { Owner = this };
                if (mdlg.ShowDialog() == true)
                {
                    RefreshTodayPage();
                    TxtStatus.Text = "模块开关已保存（本机数据不删除）。";
                }
                return;
            }
            // v1.2 成绩速览卡班级 chips：按账号记住上次看的班，只在任教班里切
            if (action.StartsWith("gradecardclass|", StringComparison.Ordinal))
            {
                if (!ScheduleCore.Models.BuiltInModules.IsEnabled(Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Grades))
                {
                    TxtStatus.Text = "成绩中心模块未启用。";
                    return;
                }
                string picked = action.Length > 15 ? action[15..] : "";
                var allowed = UserSession.SessionClassNames;
                // 账号里的班名可能是「八年级(22)班」，成绩册 ClassKey 是「八年级22班」：
                // 必须用同一套班名归一（SameClass）比对，不能字符串精确 Contains，否则点 chips 必被拒绝。
                if (picked.Length == 0 || (allowed.Count > 0 && !allowed.Any(c => ScheduleCore.Grades.GradeConst.SameClass(c, picked))))
                {
                    TxtStatus.Text = "只能在任教班里切换成绩速览。";
                    return;
                }
                try
                {
                    string who = UserSession.Current?.Username?.Trim() ?? "";
                    if (who.Length == 0) { TxtStatus.Text = "未登录账号，切班不记忆。"; return; }
                    var st = Store.LoadSettings();
                    st.WorkbenchGradeCardClassByUser[who] = picked;
                    Store.SaveSettings(st);
                    RefreshWorkbench(st, DateTime.Today);
                    TxtStatus.Text = $"成绩速览已切到「{picked}」（账号 {who} 下次打开默认也是它）。";
                }
                catch (Exception ex) { TxtStatus.Text = "切班没存上：" + ex.Message; }
                return;
            }
            if (action == "agenda")
            {
                var dlg = new AgendaManagerWindow { Owner = this };
                dlg.ShowDialog();
                RefreshTodayPage();
                return;
            }
            // r234 点行首圆圈切换完成状态：一次性翻转条目标记，周期日程按日期记（当天勾选只代表当天完成）
            if (action.StartsWith("agendatoggle|", StringComparison.Ordinal))
            {
                var parts = action.Split('|');
                string tid = parts.Length > 1 ? parts[1] : "";
                var board = Store.LoadPersonalAgenda();
                var item = board.Items.FirstOrDefault(x => string.Equals(x.Id, tid, StringComparison.Ordinal));
                if (item != null)
                {
                    DateTime day = parts.Length > 2
                        && DateTime.TryParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var dd) ? dd : DateTime.Today;
                    PersonalAgendaService.ToggleDone(item, day, board);
                    Store.SavePersonalAgenda(board);
                    if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
                        TxtStatus.Text = "完成标记没存上：" + Store.LastWriteError;
                    else
                        RefreshTodayPage();
                }
                return;
            }
            // 双击日程项：直接打开那条事项的编辑窗，不用先去「管理日程」里翻。
            if (action == "agendaedit")
            {
                string id = WorkbenchRoot.TakeAgendaEditId();
                var board = Store.LoadPersonalAgenda();
                // 双击的是「今天这一格」：周期 / 跨天日程要把实例日期带过去，
                // 编辑窗才能问「仅这一次 / 整条系列」，而不是直接改母版。
                var occ = PersonalAgendaService.OccurrencesForDate(board, DateTime.Today)
                    .FirstOrDefault(o => string.Equals(o.Item.Id, id, StringComparison.Ordinal));
                var item = occ?.Item ?? board.Items.FirstOrDefault(x => x.Id == id);
                if (item == null) { TxtStatus.Text = "这条日程已经不在了，可能刚被删掉。"; return; }
                new AgendaEditWindow(item, occ?.Date) { Owner = this }.ShowDialog();
                RefreshTodayPage();
                return;
            }
            if (action == "resources")
            {
                var dlg = new ResourceManagerWindow { Owner = this };
                dlg.ShowDialog();
                RefreshTodayPage();
                return;
            }
            if (action == "settings")
            {
                // 教室机的卡片摆法属于电教管理员的本机展示权限，其他账号在大屏上只读
                if (BoardSyncService.IsClassroomMachine
                    && !WorkspacePolicy.CanEditClassroomModules(true, UserSession.Role))
                {
                    TxtStatus.Text = "教室机模块设置只有电教管理员账号可以修改。";
                    return;
                }
                var dlg = new WorkbenchSettingsWindow { Owner = this };
                dlg.ShowDialog();
                RefreshTodayPage();
                return;
            }
            if (action == "quicklaunch")
            {
                var dlg = new QuickLaunchWindow { Owner = this };
                dlg.ShowDialog();
                RefreshTodayPage();
                return;
            }
            // 教室机课程卡：「整天 / 正在上+接下来两节」切换，只改这台机器的展示偏好
            if (action == "lessonscope" && WorkbenchRoot.ClassroomMode)
            {
                var st = Store.LoadSettings();
                st.ClassroomLessonScope = WorkspaceModuleKeys.NormalizeLessonScope(st.ClassroomLessonScope)
                    == WorkspaceModuleKeys.LessonScopeFocus
                        ? WorkspaceModuleKeys.LessonScopeAll
                        : WorkspaceModuleKeys.LessonScopeFocus;
                Store.SaveSettings(st);
                RefreshTodayPage();
                return;
            }
            if (action.StartsWith("status|", StringComparison.Ordinal))
            {
                TxtStatus.Text = action.Substring("status|".Length);
                return;
            }
            // 任教班卡右上「教室机当前内容」：目标是当前选中的那个班。
            // ★ r234：双击行现在带显式班号（"snapshot|班号"）—— 点哪个班就看哪个班，
            //   不再从列表选中态里猜（选中态会被异步刷新打回第一个班）。
            if (action == "snapshot" || action.StartsWith("snapshot|", StringComparison.Ordinal))
            {
                // 教室机没有「看另一间教室的现场」这回事：双击本班作业行直接去内容页维护板书
                if (WorkbenchRoot.ClassroomMode) { ApplyNavGroup(4, true); return; }
                ShowClassroomSnapshot(action.Length > "snapshot|".Length
                    ? action.Substring("snapshot|".Length)
                    : WorkbenchRoot.SelectedClassKey);
                return;
            }
            // 今日值日卡「安排值日」：不是跳到便签管理，而是直接开发布值日安排的窗口 ——
            // 老师在卡上看到今天谁扫地，接着要做的就是改这一条，多跳一页只是多一次点击。
            // ★ r234：点倒计时卡直接进倒计时编辑页（卡片显示的就是本机倒计时便签最近的事件，
            //   老师接着要做的十有八九是改日期 —— 便签管理 Tab 还留在原位，入口没丢）
            if (action == "countdownedit")
            {
                new CountdownEditWindow { Owner = this }.ShowDialog();
                RefreshTodayPage();
                return;
            }
            // 通知公告卡右上「通知公告 ›」：直接开编辑窗，不再绕到便签管理页
            // （r247 已把「内容 → 通知公告」并入编辑窗，那一页现在没有独立 Tab 了，
            //   再跳过去只会落在便签管理上，老师还得再点一次「编辑」）
            if (action == "noticeedit")
            {
                OpenNotificationEditor();
                RefreshTodayPage();
                return;
            }
            // 自定义便签卡右上「编辑便签 ›」：直接开自定义便签编辑窗（新建 / 改字 / 换主题 / 显隐）
            // ★ 不走「便签管理」页：那一页还要再点一次「编辑」，多一跳；卡上写的就是本机这几张便签。
            if (action == "customnoteedit")
            {
                OpenCustomNoteEditor();
                RefreshTodayPage();
                return;
            }
            if (action == "duty")
            {
                PublishDutyFromWorkbench();
                return;
            }
            // 教室机是本班板书的唯一写者：这里直接编辑本机值日便签，不发变更单
            if (action == "dutylocal")
            {
                new DutyEditWindow { Owner = this }.ShowDialog();
                RefreshTodayPage();
                return;
            }
            // 教室机作业公示 / 缺交名单卡头的「编辑 ›」：同上，直接改本机板书再回填大屏
            if (action == "homeworklocal")
            {
                EditHomeworkLocal();
                RefreshTodayPage();
                return;
            }
            if (action == "missinglocal")
            {
                EditMissingLocal();
                RefreshTodayPage();
                return;
            }
            // 双击值日行 = 改这一行那个班的值日，不用再从发布窗里重挑班级
            if (action == "dutyedit")
            {
                PublishDutyFromWorkbench(WorkbenchRoot.SelectedDutyClassKey);
                return;
            }
            // 卡片上的「信息管理 / 便签管理 / 通知公告 / 数据管理 / 用户中心」都是主标签页：
            // 走导航组，顺带点亮二级条
            if (action is "1" or "4" or "5" or "6" or "7")
            {
                int idx = int.Parse(action);
                // 一级导航分组：0 今日 / 1 周课表 / 2 内容 / 3 消息 / 4 设置
                int group = idx switch { 4 or 5 => 4, 6 => 5, 1 or 7 => 7, _ => 7 };
                ApplyNavGroup(group, false);
                if (MainTabs != null) MainTabs.SelectedIndex = idx;
                ApplySubNavHighlight(group);
                return;
            }
            var btn = FindWorkbenchButton(WorkbenchRoot, action);
            if (btn != null) RunNavAction(btn);
        }
        catch (Exception ex)
        {
            MessageBox.Show("操作失败：" + ex.Message, "工作台", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 工作台资料卡的快捷动作：双击打开、右键改备注 / 换目录。
    /// 从卡上带过来的只有 Id，索引现读现查，避免刷新后拿旧对象改错条目。
    /// </summary>
    private void RunWorkbenchResourceAction(string action)
    {
        int bar = action.IndexOf('|');
        if (bar <= 0) return;
        string op = action[..bar], id = action[(bar + 1)..];
        var lib = Store.LoadResourceLibrary();
        var item = lib.Items?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (item == null) { TxtStatus.Text = "这份资料已经不在索引里了。"; return; }

        switch (op)
        {
            case "resourceopen":
                ResourceLibraryService.Open(item);
                TxtStatus.Text = "已打开：" + item.Name;
                return;
            case "resourcefolder":
                ResourceLibraryService.OpenFolder(item);
                TxtStatus.Text = "已打开所在文件夹：" + item.Name;
                return;
            case "resourcenote":
            {
                var dlg = new SimpleNameDialog("编辑备注", item.Note, "给这份资料写个备注") { Owner = this };
                if (dlg.ShowDialog() != true) return;
                item.Note = dlg.EnteredName;
                break;
            }
            case "resourcemove":
            {
                var dlg = new ResourceFolderDialog(ResourceLibraryService.FolderKeys(lib), item.FolderKey)
                { Owner = this };
                if (dlg.ShowDialog() != true) return;
                int moved = ResourceLibraryService.MoveToFolder(lib, new[] { item.Id }, dlg.FolderKey,
                    out var errors);
                if (moved == 0)
                {
                    TxtStatus.Text = errors.Count > 0 ? "移动失败：" + errors[0] : "这份资料已经在那个目录里。";
                    return;
                }
                TxtStatus.Text = "已移动到「" + dlg.FolderKey + "」。";
                break;
            }
            default: return;
        }

        lib.UpdatedAt = DateTime.Now;
        Store.SaveResourceLibrary(lib);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            TxtStatus.Text = "改好了，但保存索引失败：" + Store.LastWriteError;
        RefreshTodayPage();
    }

    /// <summary>
    /// 把本机存的比例串（<c>0.25,0.5,0.25</c>）解析成列宽；空 / 段数不对 / 坏值返回空，
    /// 由 <see cref="WorkbenchView"/> 回该列数的默认比例。
    /// <para>★ 兼容 v1.0.34 及以前只存过三列的 <c>WorkspaceColARatio / WorkspaceColCRatio</c>。</para>
    /// <para>★ r240：<paramref name="basesRaw"/> 是「锁定像素宽」串（<c>0,0,320</c>），0 = 该列没锁；
    /// 段数不对就整串作废（当没锁），绝不让错位的锁定值落到别的列上。</para>
    /// </summary>
    private static WorkbenchColumns ColumnsFrom(string? raw, string? basesRaw, int cols,
        double legacyA, double legacyC)
    {
        var list = new List<double>();
        if (!string.IsNullOrWhiteSpace(raw))
            foreach (var part in raw.Split(','))
                if (double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0)
                    list.Add(v);

        if (list.Count == 0 && cols == 3 && legacyA > 0 && legacyC > 0 && legacyA + legacyC < 0.95)
            list = new List<double> { legacyA, Math.Max(0.12, 1 - legacyA - legacyC), legacyC };

        // 锁定宽必须逐列对齐：0 也是有效占位，不能像比例那样过滤掉
        var bases = new List<double>();
        if (!string.IsNullOrWhiteSpace(basesRaw))
            foreach (var part in basesRaw.Split(','))
                bases.Add(double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double b) && b > 0 ? b : 0);

        return new WorkbenchColumns
        {
            Ratios = list.Count == cols ? list.ToArray() : System.Array.Empty<double>(),
            Bases = bases.Count == cols ? bases.ToArray() : System.Array.Empty<double>()
        };
    }

    /// <summary>
    /// 拖动分隔条 / 锁定列宽后 → 把当前列数下的各列比例与锁定宽度记在本机（教师机 / 教室机分开存）。
    /// </summary>
    private void WorkbenchRoot_SplitRatioChanged(object sender, WorkbenchColumns cols)
    {
        try
        {
            var ratios = cols?.Ratios ?? System.Array.Empty<double>();
            if (ratios.Length < 2) return;
            string text = string.Join(",", ratios
                .Where(v => v > 0 && !double.IsNaN(v) && !double.IsInfinity(v))
                .Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
            if (text.Length == 0) return;

            // r240：锁定宽按列序存，0 = 该列没锁。全是 0 时存空串 —— 让「一列都没锁」
            // 和旧配置一样是空值，回退到老版本也不会读出奇怪的数
            string bases = "";
            var bs = cols?.Bases ?? System.Array.Empty<double>();
            if (bs.Length == ratios.Length && bs.Any(v => v > 0))
                bases = string.Join(",", bs.Select(v =>
                    v > 0 && !double.IsNaN(v) && !double.IsInfinity(v)
                        ? Math.Round(v).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                        : "0"));

            bool classroom = WorkbenchRoot.ClassroomMode;
            var s = Store.LoadSettings();
            string oldRatios = classroom ? s.ClassroomColRatios : s.WorkspaceColRatios;
            string oldBases = classroom ? s.ClassroomColBases : s.WorkspaceColBases;
            if (string.Equals(oldRatios, text, StringComparison.Ordinal)
                && string.Equals(oldBases, bases, StringComparison.Ordinal)) return;

            if (classroom)
            {
                s.ClassroomColRatios = text;
                s.ClassroomColBases = bases;
            }
            else
            {
                s.WorkspaceColRatios = text;
                s.WorkspaceColBases = bases;
            }
            Store.SaveSettings(s);
        }
        catch { /* 记不住比例不影响使用，下次回该列数的默认比例 */ }
    }

    /// <summary>拖动卡片换位置 → 把新的摆放记在本机设置里（教师机 / 教室机各存一份，互不冲掉）。</summary>
    private void WorkbenchRoot_CardLayoutChanged(object sender, string layout)
    {
        try
        {
            var s = Store.LoadSettings();
            if (WorkbenchRoot.ClassroomMode)
            {
                if (string.Equals(s.ClassroomCardOrder, layout, StringComparison.Ordinal)) return;
                s.ClassroomCardOrder = layout;
            }
            else
            {
                if (string.Equals(s.WorkspaceCardOrder, layout, StringComparison.Ordinal)) return;
                s.WorkspaceCardOrder = layout;
            }
            Store.SaveSettings(s);
        }
        catch { /* 记不住摆放不影响使用，下次回默认布局 */ }
    }

    /// <summary>
    /// 「教室机当前内容」：读指定班级的教室机快照并弹只读预览。
    /// <para>★ 读共享盘 / FTP 一律后台跑；快照窗里有关闭旁的「发布信息」，看完能直接发。</para>
    /// </summary>
    private async void ShowClassroomSnapshot(string? classKey)
    {
        string ck = (classKey ?? "").Trim();
        if (ck.Length == 0)
        {
            TxtStatus.Text = "先在「我的任教班」里选一个班，再看它的教室机内容。";
            return;
        }
        try
        {
            TxtStatus.Text = "正在读取 " + ck + " 的教室机内容…";
            var (snap, msg) = await Task.Run(() => BoardSyncService.LoadRemoteSnapshot(ck));
            TxtStatus.Text = msg;
            if (snap == null) return;

            var dlg = new BoardSnapshotViewWindow(snap, TeachingClasses(),
                async key => await Task.Run(() => BoardSyncService.LoadRemoteSnapshot(key))) { Owner = this };
            dlg.ShowDialog();
            if (dlg.PublishRequested)
            {
                // 看完马上发：班级已经带好，不用回去重选
                var send = new BoardSendWindow(new[] { dlg.ClassKey }, null) { Owner = this };
                send.ShowDialog();
                // 发过东西现场就变了：缓存作废，回来重新读一遍（否则还显示发布前的内容）
                ClassBoardProbe.Clear();
                RefreshTodayPage();
            }
        }
        catch (Exception ex) { TxtStatus.Text = "读取教室机内容失败：" + ex.Message; }
    }

    private int _classBoardGen;
    private bool _classBoardBusy;

    /// <summary>
    /// 工作台「今日值日 → 安排值日」：直接弹发布值日安排的窗口。
    /// <para>★ 目标班级 = 值日卡上选中的那个班（没选就班主任班，其次第一个任教班），
    /// 不让老师在发布窗里再挑一次；发完清掉现场缓存并刷新，卡片立刻显示新排班。</para>
    /// </summary>
    private async void PublishDutyFromWorkbench(string? pickedClass = null)
    {
        try
        {
            if (!UserSession.CanPublishInfo) { TxtStatus.Text = UserSession.DenyPublishInfo; return; }
            if (!Store.LoadSettings().BoardSyncEnabled)
            {
                TxtStatus.Text = "同步还没启用：到「信息管理 → 同步设置」勾选「启用同步」并保存后再发布。";
                return;
            }

            string cls = (pickedClass ?? "").Trim();
            if (cls.Length == 0) cls = WorkbenchRoot.SelectedDutyClassKey;
            if (cls.Length == 0)
                cls = UserSession.Current?.HeadClassNames?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? "";
            if (cls.Length == 0) cls = TeachingClasses().FirstOrDefault() ?? "";

            var picked = cls.Length > 0 ? new List<string> { cls } : TeachingClasses();
            if (picked.Count == 0)
            {
                TxtStatus.Text = "还没有任教班级：先在「信息管理 → 任教班级」里加一个班。";
                return;
            }

            bool ok = await PublishForAsync(picked, BoardSyncConsts.EntityDuty, TodayDutyDayName());
            if (!ok) return;
            // 发过值日，教室机现场就变了：缓存作废，重新读一遍（否则卡片还显示发布前的排班）
            ClassBoardProbe.Clear();
            RefreshTodayPage();
        }
        catch (Exception ex) { TxtStatus.Text = "打开值日发布窗失败：" + ex.Message; }
    }

    /// <summary>今天对应的值日星期名（DutyItem.DayNames 的写法：周一…周日）。</summary>
    internal static string TodayDutyDayName()
    {
        int dw = (int)DateTime.Today.DayOfWeek;
        return DutyItem.DayNames[dw == 0 ? 7 : dw];   // DayOfWeek 里周日 = 0，表里排在第 7 位
    }

    /// <summary>
    /// 后台读各班现场（教室机上报的内容快照）。
    /// <para>★ 三条：① 共享盘 / FTP 一律 <c>Task.Run</c>，UI 线程只接结果；
    /// ② 代次守卫：切标签会连触发几次，旧结果晚回来就丢弃，绝不覆盖新界面；
    /// ③ 同一时刻只跑一趟，免得快速切标签排出一串读盘。</para>
    /// </summary>
    private void KickClassBoardProbe(List<string> classes, IReadOnlyDictionary<string, List<int>> periods,
        IReadOnlyDictionary<string, Dictionary<string, int>>? sentByClass = null,
        IReadOnlyDictionary<string, HashSet<string>>? ownSubjects = null)
    {
        if (classes == null || classes.Count == 0) return;
        if (_classBoardBusy) return;
        _classBoardBusy = true;
        int gen = ++_classBoardGen;
        var keys = classes.ToList();

        Task.Run(() =>
        {
            var digests = new List<ClassBoardDigest>();
            try
            {
                foreach (var k in keys) digests.Add(ClassBoardProbe.Get(k));
            }
            catch { /* 读失败的原因已经在每份 digest.Problem 里 */ }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                _classBoardBusy = false;
                if (gen != _classBoardGen) return;
                try
                {
                    if (!IsLoaded) return;
                    if (!ShouldShowWorkbench(Store.LoadSettings())) return;
                    // 任教班卡与今日值日卡吃的是同一份现场：一次读完两处一起换，不各读一遍
                    WorkbenchRoot.SetClassWork(WorkspaceCards.ClassWorkLines(digests, periods, sentByClass, 8, ownSubjects));
                    var dutyRows = WorkspaceCards.DutyLines(digests, 8);
                    WorkbenchRoot.SetDuty(dutyRows, dutyRows.Count + " 个班有值日");
                }
                catch { }
            }));
        });
    }

    private static Button? FindWorkbenchButton(DependencyObject root, string tag)
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button b && string.Equals(b.Tag?.ToString(), tag, StringComparison.Ordinal)) return b;
            var found = FindWorkbenchButton(child, tag);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>今日卡的「需要你处理」自动刷新去抖：台账连变几次只算一次。</summary>
    private DispatcherTimer? _todayTodoTimer;

    /// <summary>
    /// 台账变了 → 300 ms 后<b>只</b>刷那一张卡。
    /// <para>★ 不要退回「整页 RefreshTodayPage」：那里面要 BoardBuilder.Build 全校课表，
    /// 一轮轮询会 SaveState 好几次，连起来足以把 UI 线程占满。</para>
    /// </summary>
    private void BumpTodayTodoCard()
    {
        if (TxtTodayTodoValue == null) return;
        if (_todayTodoTimer == null)
        {
            _todayTodoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _todayTodoTimer.Tick += (_, _) =>
            {
                _todayTodoTimer!.Stop();
                try { if (TxtTodayTodoValue != null) RefreshTodayTodoCard(); } catch { }
            };
        }
        _todayTodoTimer.Stop();
        _todayTodoTimer.Start();
    }

    /// <summary>教室机 / 管理员的四卡视图里，点「需要你处理」的大字同样直达台账待办。</summary>
    private void TxtTodayTodoValue_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => OpenMyTodos();

    private void RefreshTodayTodoCard()
    {
        var c = PendingTodoService.Compute();
        TxtTodayTodoValue.Text = c.Todo > 0 ? $"{c.Todo} 条待办" : "没有待办";
        string role = BoardSyncService.IsClassroomMachine ? "教室机" : "教师机";
        // r157：教师机上多人共用一个账号池，A 老师不该被 B 老师的单顶着走
        if (!BoardSyncService.IsClassroomMachine && PendingTodoService.MineOnlyDefault) role += " · 只算我发的";
        TxtTodayTodoDetail.Text = c.Todo > 0
            ? $"{role}：待裁决 {c.NeedDecision} · 待核对 {c.NeedVerify}"
              + (c.Conflict > 0 ? $" · 冲突 {c.Conflict}" : "")
            : $"{role}收发信息都已办结，托盘角标也会自动清空。"
              + (UserSession.CanPublishInfo ? "要发新内容点「发布内容」。" : "");
        SetTodayPill(PillTodayTodo, TxtTodayTodoPill, c.Todo > 0 ? "需处理" : "正常",
            c.Todo > 0 ? R("DangerBrush") : R("SuccessSoftBrush"),
            c.Todo > 0 ? System.Windows.Media.Brushes.White : R("SuccessBrush"));
    }

    private void RefreshTodayLessonCard(TodayResult board, string cls, bool noSchedule, bool teacherMode = false)
    {
        var rows = board.Rows.Where(r => !r.IsFixed && r.Period > 0 && r.Lessons.Count > 0).ToList();
        int changed = rows.Count(r => r.Lessons.Any(l => l.IsOverridden));
        var now = DateTime.Now.TimeOfDay;
        PeriodRow? focus = null;
        PeriodRow? noTimeFirst = null;
        bool ongoing = false;
        bool anyFutureTimed = false;
        foreach (var r in rows)
        {
            if (!TryParseTime(r.TimeRange, out var start, out var end))
            {
                // r163：时间解析不出来 ≠ 这节课不存在。旧教师表没有作息时，
                // 代课 / 调课那格只有节次没有时间，旧写法直接 continue 让它彻底出局，
                // 于是「下一节」跳到下午八竿子打不着的课。留作兜底。
                if (noTimeFirst == null || r.Period < noTimeFirst.Period) noTimeFirst = r;
                continue;
            }
            if (now >= start && now <= end) { focus = r; ongoing = true; break; }
            if (start > now)
            {
                anyFutureTimed = true;
                if (focus == null) focus = r;
            }
        }
        // 还有带时间的课在未来时，缺时间的节按节次补进候选（节次小的优先）。
        // 若所有带时间的课都过去了（晚上），维持「今日课程已结束」，不把老早的课误报成下一节。
        if (!ongoing && anyFutureTimed && noTimeFirst != null
            && (focus == null || noTimeFirst.Period < focus.Period)) focus = noTimeFirst;

        string value, detail, pill;
        System.Windows.Media.Brush pillBg, pillFg;
        if (string.IsNullOrWhiteSpace(cls))
        {
            value = teacherMode ? "尚未选择教师" : "尚未选择班级";
            detail = teacherMode ? "在顶栏选中自己的姓名后，这里会显示今天的课。" : "在顶栏选中班级后，这里会显示今天的课。";
            pill = teacherMode ? "待选人" : "待选班";
            pillBg = R("PrimarySoftBrush"); pillFg = R("PrimaryBrush");
        }
        else if (noSchedule)
        {
            value = "暂无课表数据";
            detail = "请先导入 / 发布课表。";
            pill = "无课表";
            pillBg = R("PrimarySoftBrush"); pillFg = R("PrimaryBrush");
        }
        else if (board.IsOff)
        {
            value = "今日放假";
            detail = string.IsNullOrWhiteSpace(board.Plan?.Note) ? "校历标记为放假日，不上课。" : board.Plan!.Note;
            pill = "放假";
            pillBg = R("SuccessSoftBrush"); pillFg = R("SuccessBrush");
        }
        else if (rows.Count == 0)
        {
            value = board.IsMakeup ? "补课日暂无数据" : "今天没有课";
            detail = board.IsMakeup ? board.DayTag : "可以放心安排其它事情。";
            pill = "无课";
            pillBg = R("PrimarySoftBrush"); pillFg = R("PrimaryBrush");
        }
        else if (focus == null)
        {
            value = "今日课程已结束";
            detail = $"今日 {rows.Count} 节 · 调代 {changed} 处";
            pill = "已结束";
            pillBg = R("PrimarySoftBrush"); pillFg = R("MutedBrush");
        }
        else
        {
            var lesson = focus.Lessons.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.DisplaySubject))
                         ?? focus.Lessons[0];
            string subject = lesson.OverrideType == "代" ? "代课" : lesson.DisplaySubject;
            value = (ongoing ? "正在上 · " : "下一节 · ") + subject;
            string time = string.IsNullOrWhiteSpace(focus.TimeRange)
                ? focus.PeriodText
                : focus.TimeRange.Replace("-", "–");
            detail = $"{time}" + (string.IsNullOrWhiteSpace(lesson.Teacher) ? "" : " · " + lesson.Teacher)
                     + $"\n今日 {rows.Count} 节 · 调代 {changed} 处";
            pill = board.IsMakeup ? "补课日" : "今日有课";
            pillBg = board.IsMakeup ? R("WarningBrush") : R("PrimaryBrush");
            pillFg = System.Windows.Media.Brushes.White;
        }

        TxtTodayLessonValue.Text = value;
        TxtTodayLessonDetail.Text = detail;
        SetTodayPill(PillTodayLesson, TxtTodayLessonPill, pill, pillBg, pillFg);
    }

    private void RefreshTodayUpdateCard(AppSettings st)
    {
        string raw = (st.LastUpdateCheckInfo ?? "").Trim();
        string value, pill;
        System.Windows.Media.Brush pillBg, pillFg;
        var src = FeedSourceFactory.Create(st);
        if (!st.AutoUpdateEnabled)
        {
            value = "自动更新未开启";
            pill = "未开启";
            pillBg = R("PrimarySoftBrush"); pillFg = R("MutedBrush");
        }
        else if (src == null)
        {
            value = "更新源未配置";
            pill = "待配置";
            pillBg = R("WarningBrush"); pillFg = System.Windows.Media.Brushes.White;
        }
        else if (raw.Contains("失败", StringComparison.Ordinal) || raw.Contains("出错", StringComparison.Ordinal))
        {
            value = "最近检查失败";
            pill = "需排查";
            pillBg = R("DangerBrush"); pillFg = System.Windows.Media.Brushes.White;
        }
        else if (raw.Contains("已是最新", StringComparison.Ordinal))
        {
            value = "课表已是最新";
            pill = "正常";
            pillBg = R("SuccessSoftBrush"); pillFg = R("SuccessBrush");
        }
        else if (raw.Contains("发现新版本", StringComparison.Ordinal))
        {
            value = "发现新版本";
            pill = "待更新";
            pillBg = R("WarningBrush"); pillFg = System.Windows.Media.Brushes.White;
        }
        else
        {
            value = "更新状态待确认";
            pill = "待确认";
            pillBg = R("PrimarySoftBrush"); pillFg = R("PrimaryBrush");
        }

        RefreshTodayUpdateDetail();

        TxtTodayUpdateValue.Text = value;
        SetTodayPill(PillTodayUpdate, TxtTodayUpdatePill, pill, pillBg, pillFg);

        // 远端那两行（数据源 / 设备回执）单独去后台取。★ 绝不在 UI 线程碰共享盘：
        // 共享路径不可达时这一下能把整块控制面板按住几十秒。
        if (UserSession.CanPublish && src != null) KickTodayRemoteProbe(src, st.UpdateIntervalMinutes);
    }

    /// <summary>今日更新卡的两行明细：本地部分立刻出，远端部分只用缓存。</summary>
    private void RefreshTodayUpdateDetail()
    {
        if (TxtTodayUpdateDetail == null) return;
        try
        {
            var st = Store.LoadSettings();
            string raw = (st.LastUpdateCheckInfo ?? "").Trim();
            TxtTodayUpdateDetail.Text =
                $"数据源：{ShortenOneLine(UpdateService.DescribeSource(st), 34)}\n"
                + $"最近检查：{ShortenOneLine(string.IsNullOrEmpty(raw) ? "尚未检查过" : raw, 42)}"
                + TodayRemoteLine();
        }
        catch { }
    }

    /// <summary>「设备回执」那一行的当前文字 —— 永远立即返回，不等网络。</summary>
    private string TodayRemoteLine()
    {
        if (!UserSession.CanPublish) return "";
        if (string.IsNullOrEmpty(_todayRemoteText)) return "\n设备回执：正在读取…";
        return "\n" + _todayRemoteText + (_todayRemoteBusy ? "（刷新中…）" : "");
    }

    /// <summary>
    /// 后台读一次「数据源连不连得上 + 各机回执」。
    /// <para>★ 60 秒缓存 + 失败指数退避（60→120→240→480→600 秒）：共享盘掉了通常不是几十秒能好的，
    /// 不能每切一次今日页就往线程池扔一个等着 SMB 超时的任务。</para>
    /// </summary>
    private void KickTodayRemoteProbe(IFeedSource src, int intervalMinutes)
    {
        if (_todayRemoteBusy)
        {
            // 后台那一轮卡死了（SMB 半开连接可以挂很久）：超过 3 分钟就放弃它，重新发起一轮。
            // 旧线程回来时 token 已经对不上，结果会被丢掉，不会打架。
            if ((DateTime.Now - _todayRemoteStartedAt).TotalSeconds < 180) return;
            _todayRemoteBusy = false;
        }
        if (DateTime.Now < _todayRemoteNextAt) return;

        _todayRemoteBusy = true;
        _todayRemoteStartedAt = DateTime.Now;
        int token = ++_todayRemoteToken;

        _ = Task.Run(() =>
        {
            string text;
            bool ok;
            try
            {
                var manifest = SchedulePackage.ParseManifest(src.ReadManifest());
                string sha = manifest?.DataSha256 ?? "";
                var (sum, _) = UpdateReceiptService.Collect(src, sha, intervalMinutes, persistSeen: false);
                if (!sum.Reachable)
                {
                    ok = false;
                    text = "设备回执：数据源当前不可访问，稍后自动重试";
                }
                else
                {
                    ok = true;
                    text = sum.Total == 0
                        ? "设备回执：暂无上报"
                        : $"设备回执：{sum.Latest} 最新 · {sum.Behind + sum.Failed + sum.Stale} 需关注";
                }
            }
            catch
            {
                // 连不上不弹错、不写状态行：这张卡只负责「现在知不知道」，细节去「更新回执」窗看
                ok = false;
                text = "设备回执：数据源当前不可访问，稍后自动重试";
            }

            void Apply()
            {
                if (token != _todayRemoteToken) return;   // 后来又起过一轮，旧结果丢掉
                _todayRemoteBusy = false;
                _todayRemoteText = text;
                if (ok)
                {
                    _todayRemoteFailStreak = 0;
                    _todayRemoteNextAt = DateTime.Now.AddSeconds(TodayRemoteCacheSeconds);
                }
                else
                {
                    _todayRemoteFailStreak = Math.Min(_todayRemoteFailStreak + 1, 5);
                    int wait = Math.Min(600, TodayRemoteCacheSeconds * (1 << (_todayRemoteFailStreak - 1)));
                    _todayRemoteNextAt = DateTime.Now.AddSeconds(wait);
                }
                if (IsLoaded) RefreshTodayUpdateDetail();
            }

            try
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(new Action(() => { try { Apply(); } catch { } }));
            }
            catch { /* 窗口正在关，没人要这个结果 */ }
        });
    }

    private void RefreshTodayStatusCard(AppSettings st)
    {
        if (PnlTodayStatus != null) PnlTodayStatus.Visibility = Visibility.Visible;
        if (PnlTodayStatusActions != null) PnlTodayStatusActions.Visibility = Visibility.Visible;
        if (PnlTodayClasses != null) PnlTodayClasses.Visibility = Visibility.Collapsed;
        if (PnlTodayClassActions != null) PnlTodayClassActions.Visibility = Visibility.Collapsed;
        if (TxtTodayCard4Title != null) TxtTodayCard4Title.Text = "本机状态";

        bool locked = _locked;
        string layout = st.ScheduleLayout.TopMost ? "课表置顶" : "课表置底";
        string hide = st.NotificationLayout.AutoHideDuringClass ? "通知上课自动隐藏" : "通知常驻";
        string board = !st.DoodleRestoreOnStart ? "黑板默认关闭"
            : st.DoodleStartCollapsed ? "黑板收起启动" : "黑板启动恢复";
        TxtTodayStatusValue.Text = locked ? "展示已锁定" : "展示正常";
        TxtTodayStatusDetail.Text = $"{layout} · {hide}\n{board}"
                                   + (st.BoardSyncEnabled ? " · 同步已启用" : " · 同步未启用");
        SetTodayPill(PillTodayStatus, TxtTodayStatusPill, locked ? "锁定" : "正常",
            locked ? R("WarningBrush") : R("SuccessSoftBrush"),
            locked ? System.Windows.Media.Brushes.White : R("SuccessBrush"));
    }

    /// <summary>
    /// r158：第四张卡「我的班级速览」——我教哪几个班、今天各上第几节、今天给每个班发过几条。
    /// <para>★ 全部读本机数据：任教班 = 账号班 ∪ 本机额外班；节次 = 教师课表（<c>Lesson.Teacher</c>
    /// 存的就是所教班级）；「已发几条」= 本机台账里今天发往该班的变更单（含作业 / 缺交 / 通知）。</para>
    /// <para>★ 这里<b>不判断「必须发」</b>：只把「今天有课却一条都没发」标出来，老师自己决定要不要补；
    /// 没课的班写「今天没课」，不参与待发计数。</para>
    /// </summary>
    /// <summary>r163：班级名比较键。全半角括号 / 空格统一 —— 账号里填的班名和课表里的
    /// 只要括号样式不同就会查不到，老师明明有课却被写成「今天没课」。</summary>
    internal static string BriefClassKey(string? raw) => WorkspaceCards.Brief(raw);

    /// <summary>r163：教师今日课表 → 每个班今天第几节。纯函数，诊断可直接断言班级 / 节次映射。</summary>
    internal static Dictionary<string, List<int>> ClassPeriodMap(TodayResult board)
    {
        var periods = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var row in board.Rows)
        {
            if (row.IsFixed || row.Period <= 0) continue;
            foreach (var l in row.Lessons)
            {
                string cls = BriefClassKey(l.Teacher);
                if (cls.Length == 0) continue;
                if (!periods.TryGetValue(cls, out var ps)) periods[cls] = ps = new List<int>();
                if (!ps.Contains(row.Period)) ps.Add(row.Period);
            }
        }
        return periods;
    }

    private void RefreshTodayClassesCard(TodayResult board, string me)
    {
        if (PnlTodayClasses == null || TxtTodayClassesValue == null || PnlTodayClassRows == null) return;
        PnlTodayClasses.Visibility = Visibility.Visible;
        PnlTodayClassActions.Visibility = Visibility.Visible;
        if (PnlTodayStatus != null) PnlTodayStatus.Visibility = Visibility.Collapsed;
        if (PnlTodayStatusActions != null) PnlTodayStatusActions.Visibility = Visibility.Collapsed;
        if (TxtTodayCard4Title != null) TxtTodayCard4Title.Text = "我的班级速览";
        PnlTodayClassRows.Children.Clear();

        try
        {
            // 今天每班几节（教师视角 Lesson.Teacher 存所教班级；调代课已在上层 board 换算过）
            var periods = ClassPeriodMap(board);

            var classes = TeachingClasses();
            // 账号没填任教班时，从今天的课表反推（老师课表里 Lesson.Teacher 就是他要去的班）——
            // 「我有课却显示还没有任教班级」比不显示更让人困惑。
            if (classes.Count == 0 && periods.Count > 0) classes = periods.Keys.ToList();
            if (classes.Count == 0)
            {
                TxtTodayClassesValue.Text = "还没有任教班级";
                TxtTodayClassesDetail.Text = "在「信息管理 → 任教班级」里加，或让管理员给账号填上任教班；\n"
                                           + "加了之后这里会显示每个班今天的课和发送情况。";
                TxtTodayClassesDetail.Margin = new Thickness(0, 7, 0, 0);
                SetTodayPill(PillTodayStatus, TxtTodayStatusPill, "待设班",
                    R("PrimarySoftBrush"), R("PrimaryBrush"));
                return;
            }

            // 今天发往各班的条数。★ 按实体分开记：作业是硬指标（今天有我的课就该发），
            //   缺交 / 通知 / 值日属于「按需」，只能当附注 —— 发了通知不代表作业发了。
            //   只算发件箱 + 我发的 + 没被撤回的（与今日卡 / 角标同一口径）。
            var sent = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            try
            {
                foreach (var r in BoardSyncService.LoadState().Records)
                {
                    if (r.Direction != BoardSyncConsts.DirOut) continue;
                    if (r.Order.IsRevoke) continue;                       // 撤回的不算「已发」
                    if (r.Order.CreatedAt.Date != DateTime.Today) continue;
                    if (!PendingTodoService.IsMine(r.Order)) continue;    // 与今日卡 / 角标同一口径
                    string ck = (r.Order.ClassKey ?? "").Trim();
                    if (ck.Length == 0) continue;
                    string ent = (r.Order.Entity ?? "").Trim().ToLowerInvariant();
                    if (ent.Length == 0) ent = BoardSyncConsts.EntityHomework;   // 老单没 Entity 字段 → 作业
                    if (!sent.TryGetValue(ck, out var m))
                        sent[ck] = m = new Dictionary<string, int>(StringComparer.Ordinal);
                    m[ent] = (m.TryGetValue(ent, out var n) ? n : 0) + 1;
                }
            }
            catch { /* 台账读不了不影响课表部分 */ }

            int totalPeriods = periods.Values.Sum(v => v.Count);
            int pending = 0;

            var briefs = new List<(string Cls, bool Has, int First, string When, string State,
                                   System.Windows.Media.Brush Fg, bool Pend)>();
            foreach (var cls in classes)
            {
                bool has = periods.TryGetValue(BriefClassKey(cls), out var ps) && ps.Count > 0;
                var by = sent.TryGetValue(cls, out var m) ? m : new Dictionary<string, int>(StringComparer.Ordinal);
                int Cnt(string e) => by.TryGetValue(e, out var v) ? v : 0;

                int hw = Cnt(BoardSyncConsts.EntityHomework);

                bool pend = has && hw == 0;      // 今天有我的课却没发作业 → 待发
                if (pend) pending++;

                string when = has
                    ? "第" + string.Join("·", ps!.Take(5)) + (ps.Count > 5 ? "…" : "") + "节"
                    : "今天没课";

                var (state, tone) = ClassBriefState(has, hw,
                    Cnt(BoardSyncConsts.EntityMissing), Cnt(BoardSyncConsts.EntityNotice), Cnt(BoardSyncConsts.EntityDuty));
                System.Windows.Media.Brush fg = tone switch
                {
                    "success" => R("SuccessBrush"),
                    "warning" => R("WarningBrush"),
                    "danger" => R("DangerBrush"),
                    _ => R("MutedBrush"),
                };

                briefs.Add((cls, has, has ? ps!.Min() : 99, when, state, fg, pend));
            }

            // 待发的排最前（那才是老师要动手的），其次是有课的，最后是今天没课的
            var ordered = briefs
                .OrderBy(b => b.Pend ? 0 : b.Has ? 1 : 2)
                .ThenBy(b => b.First)
                .ThenBy(b => b.Cls, StringComparer.Ordinal)
                .ToList();

            // 每班一行（班级 · 节次 · 状态）。状态单独着色：
            // 红 = 什么都没发，橙 = 发了别的但作业没发，绿 = 作业已发，灰 = 今天没课。
            PnlTodayClassRows.Children.Clear();
            int show = Math.Min(3, ordered.Count);
            foreach (var b in ordered.Take(show))
            {
                var g = new Grid { Margin = new Thickness(0, 0, 0, 3) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new TextBlock
                {
                    Text = b.Cls, FontSize = 12.5, Foreground = R("InkBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = b.Cls,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var when = new TextBlock
                {
                    Text = b.When, FontSize = 12, Foreground = R("MutedBrush"),
                    Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
                };
                var state = new TextBlock
                {
                    Text = b.State, FontSize = 12, Foreground = b.Fg,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(when, 1);
                Grid.SetColumn(state, 2);
                g.Children.Add(name);
                g.Children.Add(when);
                g.Children.Add(state);
                PnlTodayClassRows.Children.Add(g);
            }

            TxtTodayClassesDetail.Text = ordered.Count > show ? $"…还有 {ordered.Count - show} 个班" : "";
            TxtTodayClassesDetail.Margin = new Thickness(0, ordered.Count > show ? 2 : 0, 0, 0);

            TxtTodayClassesValue.Text = totalPeriods > 0
                ? $"共 {classes.Count} 个班 · 今天 {totalPeriods} 节"
                  + (pending > 0 ? $" · 作业待发 {pending}" : " · 作业都发了")
                : $"共 {classes.Count} 个班 · 今天没课";

            if (pending > 0)
                SetTodayPill(PillTodayStatus, TxtTodayStatusPill, "作业待发 " + pending,
                    R("WarningBrush"), System.Windows.Media.Brushes.White);
            else if (totalPeriods == 0)
                SetTodayPill(PillTodayStatus, TxtTodayStatusPill, "今天没课",
                    R("PrimarySoftBrush"), R("PrimaryBrush"));
            else
                SetTodayPill(PillTodayStatus, TxtTodayStatusPill, "作业齐了",
                    R("SuccessSoftBrush"), R("SuccessBrush"));
        }
        catch (Exception ex)
        {
            if (PnlTodayClassRows != null) PnlTodayClassRows.Children.Clear();
            TxtTodayClassesValue.Text = "班级速览暂不可用";
            TxtTodayClassesDetail.Text = ex.Message;
            TxtTodayClassesDetail.Margin = new Thickness(0, 7, 0, 0);
            SetTodayPill(PillTodayStatus, TxtTodayStatusPill, "异常",
                R("WarningBrush"), System.Windows.Media.Brushes.White);
        }
    }

    /// <summary>
    /// 班级速览里「这个班今天发得怎么样」的判定。
    /// <para>★ 作业是硬指标（今天有我的课就该发）；缺交 / 通知 / 值日属于按需，只能当附注。
    /// <b>发了通知不等于作业发了</b> —— 这种情况要显式标成橙色「作业未发（已发通知）」，
    /// 而不是因为「今天发过东西」就算齐了。</para>
    /// <para>抽成纯函数是为了诊断能直接断言，不必造一整份台账数据。</para>
    /// </summary>
    /// <param name="hasClass">今天有没有这个班的课（教师课表里 Lesson.Teacher = 所教班级）</param>
    /// <param name="hw">今天发往该班的作业条数</param>
    /// <param name="missing">今天发往该班的缺交名单条数</param>
    /// <param name="notice">今天发往该班的通知条数</param>
    /// <param name="duty">今天发往该班的值日安排条数</param>
    /// <returns>文案 + 语气（success / warning / danger / muted）</returns>
    internal static (string Text, string Tone) ClassBriefState(bool hasClass, int hw, int missing, int notice, int duty)
    {
        var extra = new List<string>();
        if (missing > 0) extra.Add("缺交");
        if (notice > 0) extra.Add("通知");
        if (duty > 0) extra.Add("值日");
        string extraText = string.Join("·", extra);

        if (!hasClass)
            return (extraText.Length > 0 ? "没课 · 已发" + extraText : "今天没课", "muted");
        if (hw > 0)
            return (extraText.Length > 0 ? $"作业已发（+{extraText}）" : "作业已发", "success");
        if (extraText.Length > 0)
            return ($"作业未发（已发{extraText}）", "warning");   // ← 发了通知 / 缺交，作业仍然没发
        return ("作业未发", "danger");
    }

    private System.Windows.Media.Brush R(string key)
        => TryFindResource(key) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Transparent;

    private static void SetTodayPill(Border pill, TextBlock text, string label,
        System.Windows.Media.Brush bg, System.Windows.Media.Brush fg)
    {
        if (pill == null || text == null) return;
        pill.Background = bg;
        text.Text = label;
        text.Foreground = fg;
    }

    /// <summary>今日卡用：把可能带换行的状态描述压成一行（与「关于」页那个 Shorten 用途不同）。</summary>
    private static string ShortenOneLine(string s, int max)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>
    /// 教室机课程卡的「正在上 + 接下来两节」：按作息时间取最多三节。
    /// <para>★ 没配时间时不猜节次，退回整天并说明；全天已上完时返回空并说明，
    /// 而不是把早上的课又摆回大屏上。</para>
    /// </summary>
    internal static List<AgendaEntry> FocusLessonEntries(List<AgendaEntry> all, DateTime now, out string note)
    {
        note = "";
        if (all == null || all.Count == 0) return new List<AgendaEntry>();
        var parsed = new List<(AgendaEntry Entry, TimeSpan Start, TimeSpan End)>();
        foreach (var e in all)
        {
            // ★ 优先用 TimeRange（真·时间段）；老调用方只填了 Time 也照样认，
            //   TryParseTime 会从展示文案里取出最后一段「HH:MM–HH:MM」。
            string raw = !string.IsNullOrWhiteSpace(e.TimeRange) ? e.TimeRange : (e.Time ?? "");
            if (TryParseTime(raw, out var s, out var end) && s <= end) parsed.Add((e, s, end));
        }
        if (parsed.Count == 0)
        {
            note = "作息没配时间，已显示整天";
            return all.ToList();
        }

        var tod = now.TimeOfDay;
        var ongoing = parsed.FirstOrDefault(x => tod >= x.Start && tod <= x.End);
        if (ongoing.Entry != null)
            return parsed.Skip(parsed.IndexOf(ongoing)).Take(3).Select(x => x.Entry).ToList();

        var future = parsed.Where(x => x.Start > tod).OrderBy(x => x.Start).Take(3).ToList();
        if (future.Count == 0) note = "今天的课已结束";
        return future.Select(x => x.Entry).ToList();
    }

    /// <summary>「HH:MM–HH:MM」，连字符可写成 <c>-</c> / <c>–</c> / <c>—</c>。</summary>
    private static readonly System.Text.RegularExpressions.Regex TimeRangeRx =
        new(@"(?<h1>\d{1,2}):(?<m1>\d{2})\s*[-–—]\s*(?<h2>\d{1,2}):(?<m2>\d{2})",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 从一段文字里取时间段。<para>★ 用正则取「最后一段 HH:MM–HH:MM」，不整串 <c>Split('-')</c>：
    /// 展示文案可能是「第3节 · 10:00–10:45」，按连字符切开后前半段还带着节次，TimeSpan 直接解析失败，
    /// 表现就是「只看当前」悄悄退回整天。</para>
    /// </summary>
    private static bool TryParseTime(string range, out TimeSpan start, out TimeSpan end)
    {
        start = end = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(range)) return false;
        var all = TimeRangeRx.Matches(range);
        if (all.Count == 0) return false;
        var m = all[all.Count - 1];
        if (!int.TryParse(m.Groups["h1"].Value, out int h1)
            || !int.TryParse(m.Groups["m1"].Value, out int m1)
            || !int.TryParse(m.Groups["h2"].Value, out int h2)
            || !int.TryParse(m.Groups["m2"].Value, out int m2))
            return false;
        start = new TimeSpan(h1, m1, 0);
        end = new TimeSpan(h2, m2, 0);
        return true;
    }

    /// <summary>切换一级导航组：更新高亮与二级分段条，可选切到该组默认页。</summary>
    private void ApplyNavGroup(int group, bool selectDefaultTab)
    {
        group = Math.Clamp(group, 0, 7);
        if (group == 2 && !SeatModuleOn()) group = 0;
        if (group == 3 && !GradesAccessOn()) group = 0;
        // r229：顶栏大标题 = 当前一级模块名。原来这行字是侧栏里的「班级公布栏」，
        // 和顶栏重复，挪上来之后侧栏那行删掉了，标题跟着导航一起换。
        // r230：顶栏写「班级公布栏 | 当前标签」，只认一级导航名。
        // 工作台的「某某老师工作台」是页内大标题，由 RefreshTodayPage 算，两者不再互相借用。
        if (TxtPageTitle != null)
            TxtPageTitle.Text = new[] { "工作台", "课程表", "座位表", "成绩中心", "内容", "消息", "外观", "设置" }[group];
        // r255：外观与设置互换 —— 侧栏最后一项固定是「设置」，和菜单习惯一致。
        var buttons = new[] { NavBtnToday, NavBtnWeek, NavBtnSeat, NavBtnGrades, NavBtnContent, NavBtnMessage, NavBtnAppearance, NavBtnSetting };
        var subs = new StackPanel?[] { SubNavToday, SubNavWeek, null, null, SubNavContent, SubNavMessage, SubNavAppearance, SubNavSetting };
        // r229：侧栏底色变成「桌面」以后，选中项再用浅蓝填充会像一块贴纸；
        // 改成白块 —— 和右边的白纸是同一支笔，只是"谁能点"用白块表达。
        var activeBg = System.Windows.Media.Brushes.White;
        var activeFg = TryFindResource("PrimaryDarkBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DarkBlue;
        // ★ r233：侧栏导航坐在「桌面」上（透明透出窗体渐变），桌面配色偏深时文字要跟着翻浅
        var normalFg = TryFindResource("TitleBarInkBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Black;
        for (int i = 0; i < buttons.Length; i++)
        {
            if (buttons[i] == null) continue;
            bool on = i == group;
            buttons[i]!.Background = on ? activeBg : System.Windows.Media.Brushes.Transparent;
            buttons[i]!.Foreground = on ? activeFg : normalFg;
            buttons[i]!.FontWeight = on ? FontWeights.Medium : FontWeights.Normal;
            if (subs[i] != null) subs[i]!.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        if (selectDefaultTab && MainTabs != null)
        {
            // r254：外观组默认落在「界面主题」（索引 10）—— 点开「外观」先看见配色，是要改的东西里最常见的
            // r255：外观/设置对调后顺序变成 { 工作台, 课表, 内容, 消息, 外观, 设置 }
            int[] def = { 9, 0, 15, 16, 5, 6, 10, 2 };
            MainTabs.SelectedIndex = Math.Clamp(def[group], 0, MainTabs.Items.Count - 1);
        }
        // r167：必须在 SelectedIndex 定下来之后再算高亮，否则读到的是上一页
        ApplySubNavHighlight(group);
        // r331：侧栏常驻展开 / 收起只由顶栏图标控制，切页不改侧栏展开状态
    }

    /// <summary>
    /// r167：把二级分段条里「当前页」那一项点亮。
    /// <para>判据直接复用按钮的 Tag —— 它们本来就是 TabControl 的索引（"0"/"2"/"3"/"1"/"7"/"8"），
    /// 所以不用给按钮补 x:Name，也不用维护第二份映射表；"publish" / "help" 不是数字，
    /// 天然落不进选中态：它们是动作，不是页面。</para>
    /// <para>还原用 <c>ClearValue</c> 而不是写回某个颜色 —— 清掉本地值才会回到 Style 的透明/灰字，
    /// 悬浮触发器也才跟着恢复；写回颜色会把 Style 的悬浮态永久压死。</para>
    /// </summary>
    private void ApplySubNavHighlight(int group)
    {
        try
        {
            // 今日组没有二级页：整条收起，内容区直接顶到顶栏下面（不留下一条空槽）
            if (SubNavStrip != null)
                SubNavStrip.Visibility = group is 0 or 2 or 3 ? Visibility.Collapsed : Visibility.Visible;

            // 组内提示：原来只有课程表有一句，且塞在槽里会把槽撑宽，现在挪到槽外
            string hint = group switch
            {
                1 => "拖动课程卡可交换两节课，双击可编辑",
                _ => ""
            };
            if (TxtSubNavHint != null)
            {
                TxtSubNavHint.Text = hint;
                TxtSubNavHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            // r255：外观与设置对调，这里的顺序必须跟 ApplyNavGroup 的 buttons / subs 完全一致
            var segs = new StackPanel?[] { SubNavToday, SubNavWeek, null, null, SubNavContent, SubNavMessage, SubNavAppearance, SubNavSetting };
            if (group < 0 || group >= segs.Length || segs[group] == null) return;

            int idx = MainTabs?.SelectedIndex ?? -1;
            var white = System.Windows.Media.Brushes.White;
            var edge = TryFindResource("LineBrush") as System.Windows.Media.Brush;
            var priDark = TryFindResource("PrimaryDarkBrush") as System.Windows.Media.Brush
                          ?? System.Windows.Media.Brushes.DarkBlue;

            foreach (var child in segs[group]!.Children)
            {
                if (child is not System.Windows.Controls.Button b) continue;
                bool on = b.Tag is string t && int.TryParse(t, out int ti) && ti == idx;
                if (on)
                {
                    b.Background = white;
                    if (edge != null) b.BorderBrush = edge;
                    b.Foreground = priDark;
                    b.FontWeight = FontWeights.Medium;
                }
                else
                {
                    b.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
                    b.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
                    b.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
                    b.ClearValue(System.Windows.Controls.Control.FontWeightProperty);
                }
            }
        }
        catch { /* 导航外观失败不能挡住切页 */ }
    }

    private void NavGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        int group = tag switch
        {
            // ★ r256：外观与设置对调后，这里也必须跟着换 —— 原来 "setting"=>4 / "appearance"=>5，
            //   对调后点「设置」打开的是外观组、点「外观」打开的是设置组，两个页标题正好反过来。
            //   诊断只按页索引验组号，漏了「真的点一下侧栏」这条路径（见 r256 侧栏点击断言）。
            "today" => 0, "week" => 1, "seat" => 2, "grades" => 3,
            "content" => 4, "message" => 5, "appearance" => 6, "setting" => 7, _ => 0
        };
        ApplyNavGroup(group, true);
        if (group == 0) RefreshTodayPage();
    }

    private void NavSub_Click(object sender, RoutedEventArgs e) => RunNavAction(sender);
    private void NavTodayAction_Click(object sender, RoutedEventArgs e) => RunNavAction(sender);

    /// <summary>二级分段条与今日页快捷动作共用：数字 = 切 Tab，字符串 = 复用已有事件处理器。</summary>
    private void RunNavAction(object sender)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        if (int.TryParse(tag, out int idx))
        {
            if (MainTabs != null) MainTabs.SelectedIndex = Math.Clamp(idx, 0, MainTabs.Items.Count - 1);
            return;
        }
        var args = new RoutedEventArgs();
        switch (tag)
        {
            case "week": ApplyNavGroup(1, true); break;
            case "publish": OnQuickOpenPublish(); break;
            case "ledger": OnQuickOpenInfoLedger(); break;
            case "receipts": BtnUpdateReceipts_Click(this, args); break;
            case "checkupdate": BtnUpdateCheck_Click(this, args); break;
            case "pull": BtnInfoPull_Click(this, args); break;
            case "layout": BtnLayout_Click(this, args); break;
            case "backdrop": BtnWpSettings_Click(this, args); break;
            case "help": HelpWindow.ShowHelp(this, HelpTopicForCurrentTab()); break;
        }
    }

    /// <summary>
    /// 帮助的上下文映射：F1 / 「设置 → 帮助」按当前页签落到对应主题，而不是每次回首页。
    /// <para>★ 没有专篇的页面（展示与交互、提醒设置、外观各页）落到「认识界面」——
    /// 宁可从首页多看一眼，也不要指到一篇不相干的文章上。</para>
    /// </summary>
    string HelpTopicForCurrentTab()
    {
        int i = MainTabs?.SelectedIndex ?? 9;
        // 教师机的「今日」是工作台，F1 该落到工作台那篇；教室机 / 管理员仍是四张卡，走「第一次用」
        if (i == 9 && ShouldShowWorkbench(Store.LoadSettings())) return "workbench";
        return i switch
        {
            0 => "schedule",     // 周课程表
            1 => "settings",     // 数据管理（导入课表收在「设置」篇）
            4 => "notes",        // 通知公告（六类便签之一，收在「内容上屏」篇）
            5 => "notes",        // 便签管理
            6 => "ledger",       // 信息管理 / 同步（台账与回执）
            7 => "settings",     // 用户中心（切换账号收在「设置」篇）
            _ => "start"
        };
    }

    /// <summary>把运行信息填进「关于」页（只读，不涉及权限）。</summary>
    private void RefreshAboutTab()
    {
        try
        {
            var info = AppSummary.Build();
            if (TxtAboutVer != null) TxtAboutVer.Text = "v" + info.Version;
            if (TxtAboutInfoVer != null) TxtAboutInfoVer.Text = $"{info.Version}　（64 位）";
            if (TxtAboutInfoRole != null) TxtAboutInfoRole.Text = $"{info.Role}　·　{info.User}";
            if (TxtAboutInfoClasses != null) TxtAboutInfoClasses.Text = info.ClassText;
            if (TxtAboutInfoSource != null) TxtAboutInfoSource.Text = info.SourceText;
            if (TxtAboutInfoSchema != null) TxtAboutInfoSchema.Text = info.SchemaText;
            if (TxtAboutInfoDir != null) TxtAboutInfoDir.Text = info.DataDir;
            if (TxtAboutInfoLastCheck != null) TxtAboutInfoLastCheck.Text = info.LastCheck;
            _aboutCopyText = info.CopyText;
        }
        catch { }
    }

    private string _aboutCopyText = "";

    /// <summary>检查更新：读 Gitee 上的最新发布版本（异步，不卡界面）。</summary>
    private async void BtnAboutCheck_Click(object sender, RoutedEventArgs e)
    {
        if (BtnAboutCheck == null || _aboutDownloading) return;
        BtnAboutCheck.IsEnabled = false;
        ResetAboutDownloadUi();
        string oldText = BtnAboutCheck.Content as string ?? "检查更新";
        BtnAboutCheck.Content = "检查中…";
        if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = "正在连接 Gitee…";

        try
        {
            var (ok, message, info) = await UpdateChecker.CheckAsync();

            if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = message;

            if (!ok || info == null)
            {
                _aboutRelease = null;
                if (BtnAboutDownload != null) BtnAboutDownload.Visibility = Visibility.Collapsed;
                if (PanelAboutNotes != null) PanelAboutNotes.Visibility = Visibility.Collapsed;
                return;
            }

            _aboutRelease = info;

            // 有新版才给「下载最新版」；没有附件时退回发布页
            if (BtnAboutDownload != null)
            {
                bool canDownload = info.IsNewer && !string.IsNullOrWhiteSpace(info.AssetUrl);
                BtnAboutDownload.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
                BtnAboutDownload.Content = string.IsNullOrWhiteSpace(info.AssetName)
                    ? "下载最新版"
                    : "下载 " + Shorten(info.AssetName, 26);
                BtnAboutDownload.ToolTip = canDownload ? info.AssetUrl : null;
            }

            // 发布说明（只在有新版本时展示，避免每台教室机都铺一屏历史说明）
            if (PanelAboutNotes != null && TxtAboutReleaseNotes != null)
            {
                bool showNotes = info.IsNewer && !string.IsNullOrWhiteSpace(info.Body);
                PanelAboutNotes.Visibility = showNotes ? Visibility.Visible : Visibility.Collapsed;
                if (showNotes) TxtAboutReleaseNotes.Text = info.Body.Trim();
            }

            // 纯手动：只有用户主动点「检查更新」才弹升级窗，启动后不再自动打扰。
            // 升级必须由人当场确认 —— 360 的「允许/阻止」弹窗也只有在场才能放行。
            if (info.IsNewer && !App.IsDiagnostic && !_exiting && IsVisible
                && UserSession.CanManageUpdate
                && !string.IsNullOrWhiteSpace(info.AssetUrl))
            {
                var prompt = new UpdatePromptWindow(info) { Owner = this };
                prompt.ShowDialog();
                if (prompt.Result == AppUpdateChoice.Upgrade)
                    await StartAboutDownloadAsync(info, autoInstall: true);
            }
        }
        catch (Exception ex)
        {
            if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            BtnAboutCheck.IsEnabled = true;
            BtnAboutCheck.Content = oldText;
        }
    }

    private static string Shorten(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text.Substring(0, max - 1) + "…";

    private void BtnAboutReleasePage_Click(object sender, RoutedEventArgs e)
        => OpenUrl(UpdateChecker.ReleasePageUrl, "打开 Gitee 发布页");

    /// <summary>下载最新版：程序内下载 + 进度条 + SHA256 校验，完成后给「打开所在文件夹」。</summary>
    // ---------------------------------------------------------------------
    // 软件自身更新（与「数据管理 → 课表自动更新」完全无关）
    // ---------------------------------------------------------------------

    /// <summary>
    /// 下载校验通过后：先在「准备升级」窗里确认并可选模块（默认跟随当前启停；取消不保存），
    /// 再写回设置、生成接棒脚本、正常退出本进程，让脚本完成静默安装与重启。
    /// </summary>
    private async Task TryInstallUpdateAsync(string setupPath, string tag)
    {
        // 免安装版不能自动替换自身：不弹模块选项，直接交给 BeginInstall 返回原来的提示。
        if (!UpdateInstaller.IsInstalledEdition(AppDomain.CurrentDomain.BaseDirectory))
        {
            UpdateInstaller.BeginInstall(setupPath, tag, out string portableMsg);
            TxtStatus.Text = portableMsg;
            return;
        }

        // r349：用「准备升级」窗替代原来的 MessageBox —— 既是安装确认，也让教师顺手选升级后启用的模块。
        var st = Store.LoadSettings();
        var dlg = new UpdateOptionsWindow(tag, st) { Owner = this };
        dlg.ShowDialog();
        if (!dlg.Confirmed)
        {
            TxtStatus.Text = "已取消升级，安装包已保留在下载目录。";
            return;
        }

        // 只把勾选写进本机 settings.json 的 EnabledModules（只隐藏入口，不删数据）；不依赖安装器任务。
        dlg.ApplyTo(st);
        Store.SaveSettings(st);
        AppEvents.RaiseQuickActionsChanged();

        bool started = UpdateInstaller.BeginInstall(setupPath, tag, out string message);
        TxtStatus.Text = message;
        if (!started) return;

        // 给脚本一点时间进入等待循环，本进程再正常退出（走 OnClosing 释放托盘等）
        await Task.Delay(500);
        ExitApp();
    }

    private async void BtnAboutDownload_Click(object sender, RoutedEventArgs e)
    {
        var info = _aboutRelease;
        string url = info?.AssetUrl ?? "";
        if (string.IsNullOrWhiteSpace(url))
        {
            OpenUrl(UpdateChecker.ReleasePageUrl, "打开 Gitee 发布页");
            return;
        }
        if (_aboutDownloading) return;
        await StartAboutDownloadAsync(info!);
    }

    private async Task StartAboutDownloadAsync(UpdateChecker.ReleaseInfo info, bool autoInstall = false)
    {
        _aboutDownloading = true;
        var cts = new CancellationTokenSource();
        _aboutDownloadCts = cts;

        if (BtnAboutDownload != null) BtnAboutDownload.IsEnabled = false;
        if (BtnAboutCheck != null) BtnAboutCheck.IsEnabled = false;
        if (BtnAboutCancelDownload != null) { BtnAboutCancelDownload.IsEnabled = true; BtnAboutCancelDownload.Visibility = Visibility.Visible; }
        if (BtnAboutOpenFolder != null) BtnAboutOpenFolder.Visibility = Visibility.Collapsed;
        if (PanelAboutProgress != null) PanelAboutProgress.Visibility = Visibility.Visible;
        if (BarAboutDownload != null) BarAboutDownload.Value = 0;
        if (TxtAboutPercent != null) TxtAboutPercent.Text = "0%";
        if (TxtAboutProgressLabel != null) TxtAboutProgressLabel.Text = "正在连接 Gitee…";
        if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = "正在下载 " + info.AssetName + "，请勿关闭程序…";
        TxtStatus.Text = "正在下载新版本安装包…";

        // Progress<T> 在 UI 线程创建，回调自动回到 UI 线程，可直接改控件。
        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (BarAboutDownload != null) BarAboutDownload.Value = p.Percent;
            if (TxtAboutPercent != null) TxtAboutPercent.Text = p.Percent.ToString("0") + "%";
            if (TxtAboutProgressLabel != null)
                TxtAboutProgressLabel.Text = p.TotalBytes.HasValue
                    ? "已下载 " + UpdateDownloader.FormatSize(p.BytesRead) + " / " + UpdateDownloader.FormatSize(p.TotalBytes.Value)
                    : "已下载 " + UpdateDownloader.FormatSize(p.BytesRead);
        });

        UpdateDownloadResult result;
        try
        {
            // 哈希计算是同步 CPU 活；整个下载放到线程池，避免占住 UI 线程。
            result = await Task.Run(() => UpdateDownloader.DownloadAsync(
                info.AssetUrl, info.AssetName, info.Tag, progress, cts.Token));
        }
        catch (Exception ex)
        {
            result = new UpdateDownloadResult { Message = "下载失败：" + ex.Message };
        }
        finally
        {
            _aboutDownloading = false;
            _aboutDownloadCts = null;
            cts.Dispose();
            if (BtnAboutCheck != null) BtnAboutCheck.IsEnabled = true;
            if (BtnAboutDownload != null) { BtnAboutDownload.IsEnabled = true; BtnAboutDownload.Content = "重新下载"; }
            if (BtnAboutCancelDownload != null) { BtnAboutCancelDownload.IsEnabled = true; BtnAboutCancelDownload.Visibility = Visibility.Collapsed; }
        }

        if (PanelAboutProgress != null) PanelAboutProgress.Visibility = Visibility.Collapsed;
        if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = result.Message;
        TxtStatus.Text = result.Cancelled ? "已取消下载。" : result.Ok ? "安装包已下载完成。" : "下载失败。";

        if (result.Ok)
        {
            _aboutDownloadedPath = result.FilePath;

            // 自动升级路径：只有 SHA256 校验通过才允许静默安装；拿不到清单时宁可不装。
            if (autoInstall && result.Verified)
            {
                await TryInstallUpdateAsync(result.FilePath, info.Tag);
                return;
            }

            if (BtnAboutOpenFolder != null) BtnAboutOpenFolder.Visibility = Visibility.Visible;
        }
    }

    private void BtnAboutCancelDownload_Click(object sender, RoutedEventArgs e)
    {
        if (!_aboutDownloading) return;
        try
        {
            _aboutDownloadCts?.Cancel();
            if (BtnAboutCancelDownload != null) BtnAboutCancelDownload.IsEnabled = false;
            if (TxtAboutUpdStatus != null) TxtAboutUpdStatus.Text = "正在取消，正在删除未完成的文件…";
        }
        catch { }
    }

    /// <summary>在资源管理器里选中下载好的安装包（一期到此为止，不替用户运行）。</summary>
    private void BtnAboutOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_aboutDownloadedPath)) return;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true,
                Arguments = "/select,\"" + _aboutDownloadedPath + "\""
            };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打不开下载文件夹：" + ex.Message;
        }
    }

    private void BtnAboutCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_aboutCopyText)) RefreshAboutTab();
            System.Windows.Clipboard.SetText(_aboutCopyText);
            if (BtnAboutCopy != null) BtnAboutCopy.Content = "已复制 ✓";
        }
        catch
        {
            if (BtnAboutCopy != null) BtnAboutCopy.Content = "复制失败";
        }
    }

    private void BtnAboutOpenDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + Store.AppDir + "\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打不开数据目录：" + ex.Message;
        }
    }

    /// <summary>用系统默认浏览器打开一个网址（失败只写状态栏，不弹框打断）。</summary>
    private void OpenUrl(string url, string what)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TxtStatus.Text = what + "失败：" + ex.Message;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        try { (SeatPageHost?.Content as SeatPage)?.OnLeaving(); } catch { }
        if (!_exiting)
        {
            e.Cancel = true;
            // r254：贴桌面态不能直接 Hide —— 窗口藏了、贴桌面状态还挂着、任务栏按钮又刚被摘掉，
            // 就成了「程序在跑、屏幕上什么都没有、也点不到」的死局（跟「三条退出路径必须都留着」同一个坑）。
            // Alt+F4 走的是同一条路，所以这条兜底也把它接住了：先退贴桌面（顺带把任务栏按钮还回去），再收进托盘。
            // save:false —— 老师只是想关掉这个窗口，不该把「贴桌面」这个设置本身改掉。
            if (_deskPin != null && _deskPin.IsActive)
            {
                try
                {
                    // r254：只关「这一次」，不动 DeskPinAutoStart。
                    //   · DeskPinEnabled = false —— 否则托盘菜单读 IsActive 显示「关」、设置文件却写着「开」，这就是开关说谎。
                    //   · DeskPinAutoStart 保持原样 —— 它是「这台机器每次开机都贴」的配置，
                    //     关一次窗口不该把它抹掉（否则老师明天开机发现不贴了，还以为坏了）。
                    StopDeskPin(save: true);
                }
                catch { }
            }
            Hide();
            return;
        }
        _tray?.Dispose();
        try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        _schWin?.Close();
        _notifWin?.Close();
        _hwWin?.Close();
        _msWin?.Close();
        _cdWin?.Close();
        _dutyWin?.Close();
        foreach (var kv in _customWins) try { kv.Value.Close(); } catch { }
        _customWins.Clear();
        base.OnClosing(e);
    }

    // ---------- 班级选择（切换到班级课表） ----------

    /// <summary>
    /// 登录账号的所属班级优先：电教管理员 / 班主任 / 科任老师登录后，
    /// 若账号填了班级（<see cref="AppUser.ClassNames"/>），默认把课表切到自己班。
    ///
    /// <para>★ 只在「启动加载 / 切换账号 / 保存账号」这几个时机调用，
    /// <b>不要</b>放进任何刷新流程 —— 否则用户手动切到别的班看课表，一刷新就被拉回去。
    /// 管理员不参与（管理员看全校，切走才是常态）。</para>
    /// </summary>
    /// <returns>是否发生了切换（调用方据此决定要不要再走旧的回退规则）。</returns>
    private bool ApplyOwnClassDefault()
    {
        var u = UserSession.Current;
        // ★ 教室机的班级是机器身份，不是账号身份：切到 S823 也不能把本机的 SelectedClass 带走。
        //   返回 true 表示"已经处理过"，顺便挡住后面那条「用户名=班级名」的旧回退规则。
        if (BoardSyncService.IsClassroomMachine) return true;
        if (u == null || UserSession.IsAdmin) return false;
        if (ClassNames.Count == 0) return false;

        // 账号可能填了多个班（年级组长），取第一个在已导入课表里存在的
        string? own = null;
        foreach (var c in u.ClassNames)
        {
            string t = (c ?? "").Trim();
            if (t.Length > 0 && ClassNames.Contains(t)) { own = t; break; }
        }
        if (own == null) return false;

        var s = Store.LoadSettings();
        bool already = string.Equals(s.SelectedClass, own, StringComparison.Ordinal)
                       && string.Equals(s.ScheduleKind, "Class", StringComparison.OrdinalIgnoreCase)
                       && (CbClass.SelectedItem as string) == own;
        if (already) return true;   // 已经是这个班，算作"已处理"，别再走用户名回退

        s.SelectedClass = own;
        s.ScheduleKind = "Class";
        if (Store.EnablePersistence) Store.SaveSettings(s);

        // 自己改 + 自己发通知，走 _classGuard 抑制 SelectionChanged 的二次保存
        _classGuard = true;
        try { CbClass.SelectedItem = own; }
        finally { _classGuard = false; }

        UpdateModeIndicator();
        ApplyBoardPermissions();
        AppEvents.RaiseScheduleChanged();
        return true;
    }

    /// <summary>
    /// r157：教师 / 科任老师登录后<b>默认看自己的课表</b>，而不是某个班的课表。
    ///
    /// <para>匹配靠姓名：账号用户名和教师个人课表用的是同一个归一化规则，
    /// 所以「张三」这种账号一级就命中；手工建的「张三老师」「八(22)班 班主任 张三」走二三级。</para>
    ///
    /// <para>★ 三种身份<b>不参与</b>：游客、电教管理员（学生账号）、自动登录的教室机
    /// （大屏必须显示本班课表）。<b>管理员本人若也是任课教师则参与</b>（r162）：
    /// 权限照旧是全校权限，但今日页 / 悬浮课表按他本人的课来显示。</para>
    /// <para>★ 与 <see cref="ApplyOwnClassDefault"/> 同一批调用时机，<b>不要</b>放进刷新流程，
    /// 否则老师手动切去看别的课表，一刷新就被拉回来。</para>
    /// </summary>
    /// <returns>是否处在「我的课表」状态（调用方一般不需要，留给诊断用）。</returns>
    /// <param name="manual">
    /// 是不是<b>人主动登录</b>（切换账号 / 保存账号）。教室机上开机自动登录的是电教管理员，
    /// 大屏必须显示本班课表，所以自动登录一律不切；但有人在这台机器上亲手登了自己的账号，
    /// 那就是他想看自己的课，这时允许切过去。
    /// </param>
    private bool ApplyOwnScheduleDefault(bool manual = false)
    {
        var u = UserSession.Current;
        if (u == null) return false;

        bool classroom = BoardSyncService.IsClassroomMachine && !manual;
        string? me = ResolveOwnTeacherName(u, Store.LoadTeacherSchedule(), classroom);
        if (me == null) return false;

        var s = Store.LoadSettings();
        bool already = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase)
                       && string.Equals(s.SelectedTeacher, me, StringComparison.Ordinal);
        if (already) return true;

        s.ScheduleKind = "Teacher";
        s.SelectedTeacher = me;
        // 班级字段照旧留着：作业 / 缺交 / 任教班级都按「账号的班」走，不因为看教师课表而丢。
        if (Store.EnablePersistence) Store.SaveSettings(s);

        _teacherGuard = true;
        try { CbTeacher.Text = me; }
        finally { _teacherGuard = false; }

        UpdateModeIndicator();
        AppEvents.RaiseScheduleChanged();
        return true;
    }

    /// <summary>
    /// r157：教师表比底表旧就地重建。只在启动时调一次（导入 / 自动更新链路自己会重建）。
    /// <para>★ 重建结果为空时<b>绝不写盘</b>：总课表里没填教师名的学校，教师表可能是单独导入的，
    /// 拿空结果覆盖等于把人家的教师表删了。</para>
    /// </summary>
    private void EnsureTeacherScheduleFresh()
    {
        try
        {
            // r163：先把旧教师表缺的作息 / 校历补回去。这步必须在 IsStale 闸门之前 ——
            // 底表的 ImportedAt 取自源文件 mtime，常常比教师表本机生成时间还旧，
            // 光靠「底表更新才重建」永远等不到，代课节就一直没时间。
            Store.UpgradeTeacherScheduleMetadata();

            var source = Store.LoadSchedule();
            var teachers = Store.LoadTeacherSchedule();
            if (!TeacherScheduleMaintenance.IsStale(source, teachers)) return;

            var fresh = TeacherExtractor.Build(source!);
            if (fresh.Classes.Count == 0) return;
            if (Store.EnablePersistence) Store.SaveTeacherSchedule(fresh);
            TxtStatus.Text = (TxtStatus.Text ?? "").TrimEnd()
                + $"　｜　教师个人课表已按最新总课表重建（{fresh.Classes.Count} 位教师）。";
        }
        catch { /* 重建失败不影响启动：教师表旧一点也比打不开强 */ }
    }

    /// <summary>
    /// 「这个账号该不该切到自己的课表」的决策（纯函数，诊断直接断言）。
    /// <para>返回教师表里的姓名；不该切返回 <c>null</c>。</para>
    /// </summary>
    internal static string? ResolveOwnTeacherName(AppUser? u, ScheduleFile? teachers, bool classroomMachine)
    {
        if (u == null) return null;
        // r162：管理员若本人也是任课教师，登录后就该看自己的课表和教师版今日页。
        // 「能不能管全校」与「今天看谁的课表」是两件事；权限仍由 IsAdmin 独占，
        // 这里只是拿账号名去教师表认人 —— 认不出（纯电教管理员）自然返回 null。
        if (string.Equals(u.Role, UserRole.Student, StringComparison.Ordinal)) return null;
        if (classroomMachine) return null;   // 教室机自动登录的大屏必须显示本班课表
        return TeacherScheduleMaintenance.MatchTeacher(u, teachers);
    }

    /// <summary>顶栏「我的课表」：一键回到登录账号本人的教师个人课表。</summary>
    private void BtnMySchedule_Click(object sender, RoutedEventArgs e)
    {
        string? me = ResolveOwnTeacherName(UserSession.Current, Store.LoadTeacherSchedule(), false);
        if (string.IsNullOrWhiteSpace(me))
        {
            TxtStatus.Text = "这个账号在教师课表里找不到本人，不能切到个人课表。";
            return;
        }
        SelectTeacher(me);
        TxtStatus.Text = $"已回到你的个人课表：{me}。要看班级就点顶栏「我的班级」。";
    }

    /// <summary>顶栏「我的班级」：从「我的课表」切回账号自己的班级课表（教师模式下班级下拉是收起的）。</summary>
    private void BtnShowClassCombo_Click(object sender, RoutedEventArgs e)
    {
        // ★ 账号的班主任班优先，其次任教班；都不在课表里才退回当前看的班 / 第一个班。
        string? own = UserSession.Current?.HeadClassNames?
            .FirstOrDefault(c => ClassNames.Contains(c))
            ?? UserSession.SessionClassNames.FirstOrDefault(c => ClassNames.Contains(c));
        string want = own ?? CurrentDisplayClass();
        if (!ClassNames.Contains(want))
            want = ClassNames.Count > 0 ? ClassNames[0] : "";

        var s = Store.LoadSettings();
        s.ScheduleKind = "Class";
        if (!string.IsNullOrEmpty(want)) s.SelectedClass = want;
        if (Store.EnablePersistence) Store.SaveSettings(s);

        _classGuard = true;
        try { if (!string.IsNullOrEmpty(want)) CbClass.SelectedItem = want; }
        finally { _classGuard = false; }

        UpdateModeIndicator();
        ApplyBoardPermissions();
        AppEvents.RaiseScheduleChanged();
        RefreshTodayPage();
        TxtStatus.Text = string.IsNullOrEmpty(want)
            ? "已切回班级课表（还没有导入班级）。"
            : $"已回到班级课表：{want}。要回到自己的课表，点顶栏「我的课表」。";
    }

    private void CbClass_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_classGuard) return;   // 从设置反向同步时跳过，避免递归保存
        // 教室机已经没有班级入口：即便旧代码路径改了隐藏下拉，也不能让它再动全局显示对象。
        if (BoardSyncService.IsClassroomMachine) return;
        var cls = CbClass.SelectedItem as string;
        if (cls != null)
        {
            var s = Store.LoadSettings();
            s.SelectedClass = cls;
            s.ScheduleKind = "Class";
            Store.SaveSettings(s);
            UpdateModeIndicator();
            // 换班之后"能不能改这个班的作业"可能就变了（科任老师只管自己教的班）
            ApplyBoardPermissions();
        }
        AppEvents.RaiseScheduleChanged();
        RefreshTodayPage();
    }

    // ---------- 教师选择（切换到教师个人课表；可输入姓名查询） ----------
    private void RefreshTeacherCombo()
    {
        var sf = Store.LoadTeacherSchedule();
        _allTeachers = sf?.Classes.Select(c => c.ClassName).Where(n => !string.IsNullOrEmpty(n)).ToList()
                       ?? new List<string>();
        var s = Store.LoadSettings();
        bool teacherMode = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
        string cur = (teacherMode && _allTeachers.Contains(s.SelectedTeacher)) ? s.SelectedTeacher : "";
        SetTeacherItems(_allTeachers.ToList(), cur, false);
    }

    private void SetTeacherItems(List<string> items, string text, bool openDrop)
    {
        _teacherGuard = true;
        try
        {
            CbTeacher.ItemsSource = items;
            CbTeacher.Text = text;
        }
        finally { _teacherGuard = false; }
        if (openDrop && items.Count > 0 && CbTeacher.IsFocused) CbTeacher.IsDropDownOpen = true;
        RestoreTeacherCaret(text);
    }

    private void RestoreTeacherCaret(string q)
    {
        var tb = CbTeacher.Template?.FindName("PART_EditableTextBox", CbTeacher) as System.Windows.Controls.TextBox;
        if (tb != null)
        {
            tb.SelectionStart = q?.Length ?? 0;
            tb.SelectionLength = 0;
        }
    }

    private void CbTeacher_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_teacherGuard) return;
        FilterTeachers(true);
        // 换 ItemsSource 会让 ComboBox 自己把弹层收起来，等这一轮布局过完再把它打开，
        // 否则老师边打字边等下拉，看到的还是旧名单。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!CbTeacher.IsFocused || CbTeacher.Items.Count == 0) return;
            if (!CbTeacher.IsDropDownOpen) CbTeacher.IsDropDownOpen = true;
        }));
    }

    private void FilterTeachers(bool openDrop)
    {
        string q = (CbTeacher.Text ?? "").Trim();
        SetTeacherItems(TeacherNameCandidates(_allTeachers, q), q, openDrop);
    }

    /// <summary>教师姓名下拉「边打边筛」的唯一口径：包含匹配、忽略大小写；空输入列全部。</summary>
    internal static List<string> TeacherNameCandidates(IEnumerable<string>? all, string? query)
    {
        var names = (all ?? Enumerable.Empty<string>())
            .Where(n => !string.IsNullOrEmpty(n)).ToList();
        string q = (query ?? "").Trim();
        return q.Length == 0
            ? names
            : names.Where(n => n.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
    }

    private void CbTeacher_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_teacherGuard) return;
        if (CbTeacher.SelectedItem is string name && !string.IsNullOrEmpty(name))
            SelectTeacher(name);
    }

    private void SelectTeacher(string name)
    {
        var s = Store.LoadSettings();
        s.ScheduleKind = "Teacher";
        s.SelectedTeacher = name;
        Store.SaveSettings(s);
        _teacherGuard = true;
        CbTeacher.Text = name;
        _teacherGuard = false;
        UpdateModeIndicator();
        TxtStatus.Text = $"悬浮课表已切换为教师「{name}」的个人课表（双击悬浮课表标题的姓名处可再切换）。";
        AppEvents.RaiseScheduleChanged();
    }

    private void CbTeacher_LostFocus(object sender, RoutedEventArgs e)
    {
        string input = (CbTeacher.Text ?? "").Trim();
        if (input.Length > 0)
        {
            var exact = _allTeachers.FirstOrDefault(n => n.Equals(input, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { SelectTeacher(exact); return; }
        }
        var s = Store.LoadSettings();
        bool teacherMode = string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
        string cur = (teacherMode && _allTeachers.Contains(s.SelectedTeacher)) ? s.SelectedTeacher : "";
        SetTeacherItems(_allTeachers.ToList(), cur, false);
    }

    // ---------- 课表导入后的统一处理（含教师个人课表整理） ----------
    /// <summary>
    /// 导入 / 自动更新 / 手动录入的统一落盘入口。
    /// <para>r129：先把上一条记录里的「手动录入」班级并回来再写盘 —— 自动更新与 Excel 导入
    /// 都只该替换「导入的那一套」，不能把用户手排的课表顺手抹掉。</para>
    /// </summary>
    private void ApplyImportedSchedule(ScheduleFile sf, string importPath, out int teacherCount)
    {
        _manualKept = MergeManualClasses(sf, Store.LoadSchedule());
        if (_manualKept > 0) ScheduleImporter.SortClasses(sf);   // 手动的班也按年级/班号排好，别都堆在末尾
        SaveScheduleAndRefresh(sf, importPath, out teacherCount);
    }

    /// <summary>最近一次导入 / 自动更新里「原样保留的手动录入班」数量（r129，供状态栏文案用）。</summary>
    private int _manualKept;

    /// <summary>状态栏后缀：本次导入保留了几份手动录入的课表。没有就返回空串。</summary>
    private string ManualKeptNote()
        => _manualKept > 0 ? "（另有 " + _manualKept + " 个手动录入的班原样保留）" : "";

    /// <summary>
    /// 把 previous 里的手动录入班级并回 incoming（同名以 incoming 为准）。返回补回的班数。
    /// 纯函数，便于诊断直接断言；真正的逻辑在 <see cref="ScheduleFile.MergeManualFrom"/>。
    /// </summary>
    internal static int MergeManualClasses(ScheduleFile incoming, ScheduleFile? previous)
        => incoming.MergeManualFrom(previous);

    /// <summary>
    /// 写底表 + 重建班级列表 / 教师表 / 数据源标记。删除班级时直接调它（不走合并）。
    /// </summary>
    /// <param name="markExcel">
    /// 是否把主数据源切成 Excel。导入 / 手动录入要切（否则下次启动被二一缓存盖回去）；
    /// 「删除手动班」不该顺手改数据源，传 false。
    /// </param>
    private void SaveScheduleAndRefresh(ScheduleFile sf, string importPath, out int teacherCount, bool markExcel = true)
    {
        Store.SaveSchedule(sf);
        ClassNames.Clear();
        foreach (var c in sf.Classes) ClassNames.Add(c.ClassName);

        var st = Store.LoadSettings();
        st.LastImportPath = importPath;
        // 用户主动用 Excel 定义/覆盖基础课表后，把主数据源切到 Excel，避免下次启动又被 ErYi 缓存覆盖
        if (markExcel) st.ScheduleSource = "Excel";
        if (ClassNames.Count > 0 &&
            (string.IsNullOrEmpty(st.SelectedClass) || !ClassNames.Contains(st.SelectedClass)))
            st.SelectedClass = ClassNames[0];
        Store.SaveSettings(st);

        if (!string.IsNullOrEmpty(st.SelectedClass) && ClassNames.Contains(st.SelectedClass))
            CbClass.SelectedItem = st.SelectedClass;
        else if (ClassNames.Count > 0)
            CbClass.SelectedIndex = 0;

        teacherCount = ExtractTeachers(sf);
        RefreshTeacherCombo();
        UpdateModeIndicator();

        // r136：导入 / 手动录入后自动整理基础数据清单，状态栏给出可见摘要。
        // 删除手动班（markExcel=false）不算导入，不重排清单 —— 否则手工维护的项会被刷掉。
        if (markExcel) AutoOrganizeBaseData(sf);
    }

    /// <summary>
    /// r136：导入后自动整理基础数据。只刷新班级 / 科目 / 教师清单（三态合并保留手动 / 排除项），
    /// 学期名只在空时填建议值；作息节次只在 Bell 还没设过时回填 —— 绝不覆盖用户已设的作息。
    /// </summary>
    private void AutoOrganizeBaseData(ScheduleFile sf)
    {
        try
        {
            var r = BaseDataExtractor.Extract(sf);
            sf.ClassEntries = r.Classes;
            sf.SubjectEntries = r.Subjects;
            sf.TeacherEntries = r.Teachers;
            if (string.IsNullOrWhiteSpace(sf.TermName) && !string.IsNullOrWhiteSpace(r.SuggestedTermName))
                sf.TermName = r.SuggestedTermName;
            if ((sf.Bell == null || sf.Bell.IsEmpty) && (r.BellPeriods.Count > 0 || r.BellFixedSlots.Count > 0)
                && r.Conflicts.Count == 0)   // 有分歧就不自动写，等人在基础数据页裁决
            {
                sf.Bell = new BellSchedule
                {
                    Name = "从课表整理", UpdatedAt = DateTime.Now, UpdatedFrom = "导入自动整理",
                    Periods = r.BellPeriods.OrderBy(x => x.Index).ToList(),
                    FixedSlots = r.BellFixedSlots.OrderBy(x => x.AfterPeriod).ToList()
                };
            }
            Store.SaveSchedule(sf);   // 清单写回底表（上面 SaveSchedule 已写一次，这里补写整理结果）
            TxtStatus.Text = (TxtStatus.Text ?? "").TrimEnd() + "　｜　基础数据已整理："
                + $"班级 {r.Classes.Count(x => x.IsActive)}、科目 {r.Subjects.Count(x => x.IsActive)}、"
                + $"教师 {r.Teachers.Count(x => x.IsActive)}、作息识别 {r.BellPeriods.Count} 节"
                + (r.Conflicts.Count > 0 ? $"，{r.Conflicts.Count} 节时间不一致、未自动写入作息（可在「手动录入基础课表」左栏选一份作息，设为全校作息）" : "")
                + "。";
        }
        catch (Exception ex)
        {
            // 自动整理失败不能影响导入本身，只是没整理而已
            TxtStatus.Text = (TxtStatus.Text ?? "").TrimEnd() + "　｜　基础数据自动整理未完成：" + ex.Message;
        }
    }

    /// <summary>由已导入课表反向整理教师个人课表并保存，返回教师人数。</summary>
    private int ExtractTeachers(ScheduleFile sf)
    {
        try
        {
            var ts = TeacherExtractor.Build(sf);
            if (ts.Classes.Count == 0) return 0;
            Store.SaveTeacherSchedule(ts);
            var s = Store.LoadSettings();
            if (string.IsNullOrEmpty(s.SelectedTeacher) || !ts.Classes.Any(c => c.ClassName == s.SelectedTeacher))
            {
                s.SelectedTeacher = ts.Classes[0].ClassName;
                Store.SaveSettings(s);
            }
            return ts.Classes.Count;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "整理教师个人课表时出错：" + ex.Message;
            return 0;
        }
    }

    /// <summary>把单独导入的教师个人课表合并进教师库（保留已整理的其他教师）。</summary>
    private void MergeTeacherSchedule(ScheduleFile imported)
    {
        var existing = Store.LoadTeacherSchedule() ?? new ScheduleFile();
        foreach (var cs in imported.Classes)
        {
            existing.Classes.RemoveAll(c => c.ClassName == cs.ClassName);
            existing.Classes.Add(cs);
        }
        existing.SourceFile = imported.SourceFile;
        existing.ImportedAt = DateTime.Now;
        Store.SaveTeacherSchedule(existing);
        // r163：单独导入的教师表往往不带作息；合并完立刻从底表补齐，别等下次启动。
        Store.UpgradeTeacherScheduleMetadata();
        RefreshTeacherCombo();
    }

    // ---------- 智能导入课表（自动识别模板 + 预览校正）----------
    // ---------- 下载导入模板（总课表 / 临时总课表 / 单班 / 教师）----------
    private void BtnDownloadTemplates_Click(object sender, RoutedEventArgs e)
    {
        var pick = new ImportTemplatePickWindow { Owner = this };
        if (pick.ShowDialog() != true) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = ImportTemplateWriter.DefaultFileName(pick.Kind),
            Title = "保存" + ImportTemplateWriter.KindLabel(pick.Kind) + "模板"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            ImportTemplateWriter.Write(dlg.FileName, pick.Kind);
            MessageBox.Show("模板已保存：\n" + dlg.FileName +
                "\n\n按模板填好后，用「智能导入课表」选择该文件即可。"
                + "\n\n单双周课程照模板里的示例填：一格写「语文-单|数学-双」，下一行教师写「张老师|李老师」。",
                "已保存", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("生成模板失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnImportSmart_Click(object sender, RoutedEventArgs e)
    {
        // 按钮已被 ApplyPermissions 禁掉，这里是第二道闸：
        // 万一以后有人改成隐藏按钮 / 走快捷键调用，权限判定仍然只认 UserSession。
        if (!UserSession.CanManageData)
        {
            MessageBox.Show(UserSession.DenyManageData, "无权", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Title = "选择课表文件（支持不同学校/系统的模板，可单个或一次多选）",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;

        // .xls 老格式：ClosedXML 不支持，给明确转存指引（本期不引入 OLE2 解析库）
        var badXls = dlg.FileNames.Where(p => string.Equals(System.IO.Path.GetExtension(p), ".xls", StringComparison.OrdinalIgnoreCase)).ToList();
        if (badXls.Count > 0)
        {
            MessageBox.Show("以下文件是老式 .xls 格式，暂不支持：\n" +
                string.Join("\n", badXls.Select(System.IO.Path.GetFileName)) +
                "\n\n请用 Excel 或 WPS 打开后「另存为」→ 选择 .xlsx 格式，再重新导入。",
                "需要转换格式", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        var files = dlg.FileNames.Where(p => !string.Equals(System.IO.Path.GetExtension(p), ".xls", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0) return;

        try
        {
            var cur = Store.LoadSchedule() ?? new ScheduleFile();
            int before = cur.Classes.Count;
            var parsedFiles = new List<string>();
            var overwritten = new List<string>();

            foreach (var path in files)
            {
                var preview = new ImportPreviewWindow(path) { Owner = this };
                if (preview.ShowDialog() != true) continue;

                var sf = preview.Result;
                if (sf == null || sf.Classes.Count == 0) continue;

                parsedFiles.Add(System.IO.Path.GetFileName(path));
                foreach (var c in sf.Classes)
                {
                    if (cur.Classes.Any(x => x.ClassName == c.ClassName)) overwritten.Add(c.ClassName);
                    cur.Classes.RemoveAll(x => x.ClassName == c.ClassName);
                    cur.Classes.Add(c);
                }
            }

            if (parsedFiles.Count == 0)
            {
                TxtStatus.Text = "智能导入已取消，未改动现有课表。";
                return;
            }

            ScheduleImporter.SortClasses(cur);
            cur.SourceFiles = parsedFiles;
            cur.SourceFile = parsedFiles.Count == 1 ? files[0] : $"智能合并自 {parsedFiles.Count} 份：{string.Join("、", parsedFiles)}";
            cur.ImportedAt = DateTime.Now;
            ApplyImportedSchedule(cur, files[0], out int tc);

            int total = cur.Classes.Count;
            int net = total - before;
            var ow = overwritten.Distinct().ToList();
            string mergeInfo = $"共 {total} 个班（原有 {before}、净增 {Math.Max(0, net)}" +
                (ow.Count == 0 ? "、无同名覆盖" :
                 ow.Count <= 5 ? $"、覆盖同名班 {string.Join("、", ow)}" : $"、覆盖同名班 {ow.Count} 个") + "）";
            TxtStatus.Text = $"智能导入完成：{mergeInfo}；已整理 {tc} 位教师的个人课表。"
                + ManualKeptNote()
                + (badXls.Count > 0 ? $"　{badXls.Count} 个 .xls 文件需转存后重导。" : "");
            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "智能导入失败：" + ex.Message;
        }
    }

    // ---------- 二一课表专用导入（合并入口）----------
    /// <summary>
    /// 一个按钮取代原「总课表 / 临时 / 单班 / 教师」四个入口。
    /// 选文件 → 按文件名智能预选类型 → 用户确认 → 分派到对应落盘逻辑。
    /// </summary>
    private void BtnImportEryi_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            Title = "选择二一课表文件（总课表可一次多选七 / 八 / 九年级）",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;

        var files = dlg.FileNames.ToList();
        var badXls = files.Where(p => string.Equals(System.IO.Path.GetExtension(p), ".xls", StringComparison.OrdinalIgnoreCase)).ToList();
        if (badXls.Count > 0)
            MessageBox.Show("以下文件是老式 .xls 格式，暂不支持：\n" +
                string.Join("\n", badXls.Select(System.IO.Path.GetFileName)) +
                "\n\n请用 Excel 或 WPS 打开后「另存为」→ .xlsx 格式，再重新导入。",
                "需要转换格式", MessageBoxButton.OK, MessageBoxImage.Information);
        files = files.Where(p => !string.Equals(System.IO.Path.GetExtension(p), ".xls", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0) return;

        var picker = new EryiImportKindWindow(files) { Owner = this };
        if (picker.ShowDialog() != true) return;

        switch (picker.Kind)
        {
            case EryiImportKind.Base:
                DoImportBase(files.ToArray());
                break;
            case EryiImportKind.Temp:
                // 临时课表是"补丁"且要选生效区间，逐份导入（一般只选一份）
                foreach (var f in files) DoImportTemp(f);
                break;
            case EryiImportKind.Single:
                foreach (var f in files) DoImportSingle(f);
                break;
            case EryiImportKind.Teacher:
                foreach (var f in files) DoImportTeacher(f);
                break;
        }
    }

    // ---------- 校历 / 调休（r133）：周六补周三的课、某天放假 ----------
    private void BtnSchoolCalendar_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanManageData) { MessageBox.Show(UserSession.DenyManageData, "无权", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        new SchoolCalendarWindow { Owner = this }.ShowDialog();
    }

    // ---------- 手动录入基础课表（r121；时间表与科目设置入口 r126 移进录入窗口）----------
    private void BtnManualSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanManageData) { MessageBox.Show(UserSession.DenyManageData, "无权", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

        var tmpl = Store.LoadScheduleTemplates();
        var wnd = new ManualScheduleWindow(Store.LoadSchedule(), tmpl) { Owner = this };
        if (wnd.ShowDialog() != true) return;

        // r129：窗口里点了「删除该班」
        if (!string.IsNullOrWhiteSpace(wnd.DeleteClassName))
        {
            DeleteClassFromSchedule(wnd.DeleteClassName!);
            return;
        }
        if (wnd.Result == null) return;

        // 只替换目标班、其他班原样保留：载入现有 schedule.json，按班名替换或追加。
        var sf = Store.LoadSchedule() ?? new ScheduleFile();
        var edited = wnd.Result;
        int idx = sf.Classes.FindIndex(c => c.ClassName == edited.ClassName);
        bool isNew = idx < 0;
        if (isNew) sf.Classes.Add(edited);
        else sf.Classes[idx] = edited;
        sf.ImportedAt = DateTime.Now;

        // 复用导入链路：写底表 + 重建班级列表 + 整理教师课表 + 切数据源到 Excel + 广播刷新。
        // 手动录入后同样要把数据源切到 Excel，否则下次启动会被二一 JSON 缓存覆盖回去。
        int teacherCount = 0;
        ApplyImportedSchedule(sf, "手动录入", out teacherCount);

        AppEvents.RaiseScheduleChanged();
        TxtStatus.Text = (isNew ? "已新增班级「" : "已更新班级「") + edited.ClassName
            + "」的基础课表（手录版，与导入的课表分开存放、互不覆盖；教师 " + teacherCount + " 人）。";
    }

    /// <summary>
    /// 从底表里删掉一个班（r129）。手动录入的班（含课程设置）永久删除；
    /// 导入的班也允许删，但状态栏会说清"下次自动更新 / 重新导入会回来"。
    /// </summary>
    private void DeleteClassFromSchedule(string className)
    {
        var sf = Store.LoadSchedule() ?? new ScheduleFile();
        var target = sf.Classes.FirstOrDefault(c => string.Equals(c.ClassName, className, StringComparison.Ordinal));
        if (target == null)
        {
            TxtStatus.Text = "「" + className + "」不在课表里，可能已经被删除。";
            return;
        }
        bool manual = target.IsManual;
        sf.Classes.Remove(target);
        sf.ImportedAt = DateTime.Now;

        // ★ 不能走 ApplyImportedSchedule：它会把上一条记录里的手动班原样并回来（等于删不掉）
        SaveScheduleAndRefresh(sf, "删除班级", out _, markExcel: false);

        // 这个班的调代课记录也一并清掉，免得以后同名班复用这些零散调课
        try
        {
            var ovs = Store.LoadOverrides();
            int removed = ovs.RemoveAll(o => string.Equals(o.ClassName, className, StringComparison.Ordinal));
            if (removed > 0) Store.SaveOverrides(ovs);
        }
        catch { }

        AppEvents.RaiseScheduleChanged();
        TxtStatus.Text = manual
            ? "已删除手动录入的班级「" + className + "」（其他班未动）。"
            : "已从课表移除班级「" + className + "」（其他班未动）。它是导入的课表，下次自动更新 / 重新导入 Excel 时会重新出现。";
    }

    // ---------- 二一课表专用导入（四条落盘逻辑，供合并入口分派）----------
    /// <summary>全校总课表：可一次多选七/八/九年级三份，按班合并后写 schedule.json。</summary>
    private void DoImportBase(string[] paths)
    {
        if (paths == null || paths.Length == 0) return;
        try
        {
            // ★ 按班合并，绝不整份替换：七/八/九年级是三个独立文件，
            //   整份替换会导致"最后导入的那个年级把前两个年级全抹掉"（只剩 30 个班）。
            var cur = Store.LoadSchedule() ?? new ScheduleFile();
            int before = cur.Classes.Count;

            int parsed = 0;
            var skipped = new System.Collections.Generic.List<string>();
            var overwritten = new System.Collections.Generic.List<string>();
            var sources = new System.Collections.Generic.List<string>();

            foreach (var path in paths)
            {
                ScheduleFile sf;
                try
                {
                    sf = ScheduleImporter.Import(path);
                }
                catch (Exception ex)
                {
                    skipped.Add($"{System.IO.Path.GetFileName(path)}（{ex.Message}）");
                    continue;
                }
                if (sf.Classes.Count == 0)
                {
                    skipped.Add($"{System.IO.Path.GetFileName(path)}（未识别到班级，可能不是全校总课程表）");
                    continue;
                }

                parsed++;
                sources.Add(System.IO.Path.GetFileName(path));
                foreach (var c in sf.Classes)
                {
                    if (cur.Classes.Any(x => x.ClassName == c.ClassName)) overwritten.Add(c.ClassName);
                    cur.Classes.RemoveAll(x => x.ClassName == c.ClassName);
                    cur.Classes.Add(c);
                }
            }

            if (parsed == 0)
            {
                TxtStatus.Text = "没有导入任何课表：" + string.Join("；", skipped);
                return;
            }

            // 统一按「年级 → 班号」排序：否则多选合并后下拉列表会变成「八、九、七」这种导入顺序
            ScheduleImporter.SortClasses(cur);

            cur.SourceFiles = sources;
            cur.SourceFile = paths.Length == 1
                ? paths[0]
                : $"合并自 {parsed} 份：{string.Join("、", sources)}";
            cur.ImportedAt = DateTime.Now;

            ApplyImportedSchedule(cur, paths[0], out int tc);

            int total = cur.Classes.Count;
            int net = total - before;
            var ow = overwritten.Distinct().ToList();
            string mergeInfo = $"共 {total} 个班（原有 {before}、净增 {Math.Max(0, net)}" +
                (ow.Count == 0 ? "、无同名覆盖" :
                 ow.Count <= 5 ? $"、覆盖同名班 {string.Join("、", ow)}" : $"、覆盖同名班 {ow.Count} 个") + "）";

            string head = parsed == 1
                ? $"已导入总课表：{mergeInfo}"
                : $"已导入 {parsed} 份总课表：{mergeInfo}";
            TxtStatus.Text = $"{head}；已整理 {tc} 位教师的个人课表（顶栏「教师」下拉可输入姓名查询）。"
                + (skipped.Count > 0 ? $"　未处理：{string.Join("；", skipped)}" : "");

            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "导入失败：" + ex.Message;
        }
    }

    // ---------- 临时课表（含 调/代 标记）：只生成覆盖记录，绝不改动基础课表 ----------
    private void DoImportTemp(string path)
    {
        if (string.IsNullOrEmpty(path)) return;

        // 临时课表是“补丁”，必须先有底表；否则打上去也无处可打
        var baseSf = Store.LoadSchedule();
        if (baseSf == null || baseSf.Classes.Count == 0)
        {
            TxtStatus.Text = "请先导入全校总课程表（或在设置中改用二一缓存），再导入临时课表——临时课表只产生调代覆盖，不提供基础课表。";
            return;
        }

        // ★ 问生效区间：临时课表是快照、文件里没有日期，不问就会变成"永久生效"（设计 §4.5.5）
        var picker = new EffectiveRangeWindow(BoardBuilder.ResolveDisplayDate(Store.LoadSettings()),
            "这份临时课表（带 调/代 标记的部分）从哪天到哪天生效？")
        { Owner = this };
        if (picker.ShowDialog() != true) return;

        try
        {
            var (tempOverrides, tempClassNames) =
                ScheduleImporter.ImportTempOverrides(path, picker.From, picker.To);

            // 班级名对不上就挂不上去：先拦掉“选错年级的文件”，再提示个别不相符的班
            var existing = new HashSet<string>(baseSf.Classes.Select(c => c.ClassName));
            if (tempClassNames.Count > 0 && !tempClassNames.Any(n => existing.Contains(n)))
            {
                TxtStatus.Text = $"这份临时课表的班级（如「{tempClassNames[0]}」）与当前基础课表一个都对不上，可能选错了年级的文件。已取消导入，基础课表与调代课均未改动。";
                return;
            }

            var unknown = tempOverrides.Select(o => o.ClassName).Distinct()
                                       .Where(n => !existing.Contains(n))
                                       .OrderBy(n => n).ToList();

            // 临时课表是"整周快照"：同一周同一班，没再标记 调/代 的格子必须还原成底表原课程。
            // 因此先清掉「本区间 + 本份文件涉及的班级」下所有导入来源（temp）的记录，再加入新标记。
            // ★ 只清这份文件里出现的班级：教务有时分年级发（八年级一份、七年级一份），
            //   若不加班级过滤，后导的那份会把先导的那份整周清空。
            // ★ 手工记录（manual）与长期改课（basePatch）一律不动。
            var affected = new HashSet<string>(tempClassNames, StringComparer.Ordinal);
            var list = Store.LoadOverrides();

            bool InScope(LessonOverride x)
                => x.OverlapsRange(picker.From, picker.To)
                   && (affected.Count == 0 || affected.Contains(x.ClassName));

            // ★ 同步策略：本机设置为「覆盖」时，手工调课也一起停用（不删除，可恢复）。
            //   本机导入是人工操作，必须先弹确认 —— 静默清掉老师的手改最容易出事。
            int suspended = 0;
            if (Store.LoadSettings().OverwriteManualOverrides)
            {
                var manuals = list.Where(x => x.Source == "manual" && !x.Suspended && InScope(x)).ToList();
                if (manuals.Count > 0)
                {
                    var ans = MessageBox.Show(
                        $"当前同步策略为「以数据源为准」，这份临时课表会同时停用本机的 {manuals.Count} 条手工调课。\n\n"
                        + "记录不会被删除，可在「恢复被主机停用的本机调课」里复活。\n\n继续导入吗？",
                        "导入临时课表", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                    if (ans != MessageBoxResult.OK) return;

                    foreach (var m in manuals)
                    {
                        m.Suspended = true;
                        m.SuspendedAt = DateTime.Now;
                        m.SuspendedBy = "本机导入临时课表";
                    }
                    suspended = manuals.Count;
                }
            }

            int restored = list.RemoveAll(x => x.Source == "temp" && InScope(x));
            list.AddRange(tempOverrides);
            Store.SaveOverrides(list);

            int tiao = tempOverrides.Count(o => o.Type == "调");
            int dai = tempOverrides.Count(o => o.Type == "代");

            var st = Store.LoadSettings();
            st.LastImportPath = path;
            Store.SaveSettings(st);

            string range = $"{picker.From:M月d日} – {picker.To:M月d日}";
            string revertInfo = restored > 0
                ? $"　另有 {restored} 条此前的调代课在这份临时课表里已不再标记，已还原为底表原课程。"
                : "";
            if (suspended > 0)
                revertInfo += $"　按「以数据源为准」策略，另有 {suspended} 条本机手工调课已停用（可恢复）。";
            if (unknown.Count > 0)
            {
                TxtStatus.Text = $"已导入临时课表：调课 {tiao} 条、代课 {dai} 条，生效期 {range}；基础课表未改动。" + revertInfo +
                                 $"另有 {unknown.Count} 个班级名在基础课表中不存在，这些记录不会生效：" +
                                 string.Join("、", unknown.Take(6)) + (unknown.Count > 6 ? " 等" : "");
            }
            else
            {
                TxtStatus.Text = $"已导入临时课表：调课 {tiao} 条、代课 {dai} 条，生效期 {range}（过期自动失效）。基础课表保持不变。" + revertInfo;
            }
            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "导入临时课表失败：" + ex.Message;
        }
    }

    // ---------- 单个班级课表（单班适用） ----------
    private void DoImportSingle(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var imported = ScheduleImporter.ImportSingleClass(path);

            // ★ 单班课表只替换「该班」这一份，不能把整份底表换掉（否则一台机器上导了单班课表，
            //   其余几十个班就全没了）。已有底表时按班名合并，没有底表时就是新建。
            var cur = Store.LoadSchedule() ?? new ScheduleFile();
            int before = cur.Classes.Count;
            foreach (var c in imported.Classes)
            {
                cur.Classes.RemoveAll(x => x.ClassName == c.ClassName);
                cur.Classes.Add(c);
            }
            cur.SourceFile = imported.SourceFile;
            cur.ImportedAt = DateTime.Now;

            ApplyImportedSchedule(cur, path, out int tcSingle);

            if (ClassNames.Count > 0)
            {
                var st = Store.LoadSettings();
                st.SelectedClass = imported.Classes.Count > 0 ? imported.Classes[0].ClassName : ClassNames[0];
                st.ScheduleKind = "Class";
                Store.SaveSettings(st);
                UpdateModeIndicator();
            }

            string merged = before > 0
                ? $"已合并到现有课表（原有 {before} 个班，现共 {ClassNames.Count} 个班）"
                : "已建立基础课表";
            TxtStatus.Text = $"已导入单个班级课表：{string.Join("、", imported.Classes.Select(c => c.ClassName))}；{merged}；已整理 {tcSingle} 位教师的个人课表。";
            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "导入单个班级课表失败：" + ex.Message;
        }
    }

    // ---------- 单个教师个人课表 ----------
    private void DoImportTeacher(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var sf = ScheduleImporter.ImportTeacherSchedule(path);
            MergeTeacherSchedule(sf);
            if (sf.Classes.Count > 0)
            {
                var st = Store.LoadSettings();
                st.SelectedTeacher = sf.Classes[0].ClassName;
                st.ScheduleKind = "Teacher";
                st.LastImportPath = path;
                Store.SaveSettings(st);
                RefreshTeacherCombo();
                UpdateModeIndicator();
            }

            TxtStatus.Text = $"已导入并切换到教师课表：{string.Join("、", sf.Classes.Select(c => c.ClassName))}。悬浮课表已显示该教师的个人课表（双击标题姓名可切换）。";
            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "导入教师课表失败：" + ex.Message;
        }
    }

    // ---------- 全屏 / 锁定 ----------
    // 展示控制里的「全屏 / 锁定 / 隐藏到托盘」按钮已移除；全屏与锁定改由启动项与快捷键驱动
    // （Ctrl+L 锁定、F11/Esc 切换全屏），这里只保留状态切换逻辑，不再回写按钮文字。
    private void SetFullscreen(bool on)
    {
        _isFull = on;
        if (TitleBarHost != null)
            TitleBarHost.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on)
        {
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            // r229：窗口外框已经是自绘的（WindowStyle=None），回不到 SingleBorderWindow，
            // 否则退出全屏会被系统塞回一条原生标题栏，顶栏变两条。
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
        }
        // r231：全屏也是「贴边」状态，圆角 / 投影要一起收掉
        // ★ 这里必须再跑一次边界夹：从「最大化」直接切全屏时 WindowState 没变，
        //   StateChanged 不会触发，先前压住的 MaxHeight 还挂着，全屏就盖不满屏幕。
        ApplyMaximizedWorkAreaClamp();
        ApplyShellStyle();
    }

    private void ToggleLock()
    {
        _locked = !_locked;
        // r249c：锁定时不再藏鼠标 —— 防误触靠 LockOverlay 拦点击就够了，藏鼠标只会让人以为程序卡死。
        // 编辑态里按 Ctrl+L 手动解锁：清掉挂起标记，沉回编辑态时不再把锁定恢复回来。
        if (!_locked)
        {
            _lockSuspendedByEdit = false;
            // ★ 显式解锁是用户意图，30 秒空闲沉回时不能再替他锁回去。
            //   注意：右下角「解锁并编辑」是先 ToggleLock 再 EnterEdit，那时还不在编辑态，
            //   所以不会误置这个标记 —— 那一路正是要补锁的第二种情况。
            if (_deskPin?.IsEditing == true) _relockSuppressedForThisEdit = true;
        }
        // 编辑态浮起中（锁定被挂起）不要因为切换把覆盖层又显示出来
        bool suspended = _deskPin?.IsEditing == true && _lockSuspendedByEdit;
        LockOverlay.Visibility = (_locked && !suspended) ? Visibility.Visible : Visibility.Collapsed;
        Cursor = System.Windows.Input.Cursors.Arrow;
        // r250：锁定态不给底栏「编辑」按钮（学生点不到编辑入口），解锁后才出现
        UpdateDeskPinActionButton();
    }

    // ---------- 设置 ----------
    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow { Owner = this };
        if (w.ShowDialog() == true)
            AppEvents.RaiseScheduleChanged();   // 开学周等变化后刷新周视图
    }

    // ---------- 清除全部临时调课 ----------
    private void BtnClearOverrides_Click(object sender, RoutedEventArgs e)
    {
        // 三选一（本周 / 指定日期范围 / 全部）。保护 basePatch（长期改课），由 OverrideCleaner 统一负责。
        var dlg = new ClearOverridesWindow { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;

        int removed = OverrideCleaner.Apply(dlg.Result);
        AppEvents.RaiseScheduleChanged();
        TxtStatus.Text = OverrideCleaner.Receipt(dlg.Result, removed);
    }

    /// <summary>恢复被「以数据源为准」策略停用的本机手工调课。</summary>
    private void BtnRestoreSuspended_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SuspendedOverridesWindow { Owner = this };
        dlg.ShowDialog();
        TxtStatus.Text = "已打开「恢复被主机停用的本机调课」。恢复后如需长期生效，请让管理员把同步策略改回「保留本机手工调课」。";
    }

    // ---------- 一键清除全部导入数据（课表 / 教师个人课表 / 调代覆盖） ----------
    private void BtnClearImported_Click(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show(
            "确定要清除全部已导入的数据吗？\n\n将删除：基础课表、教师个人课表、全部调课 / 代课记录（共 3 类导入数据）。\n此操作不可撤销，清除后需重新导入。\n（通知公告、作业公示、布局与提醒设置不会受影响。）",
            "一键清除导入数据", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;

        try
        {
            var dir = ScheduleCore.Services.Store.AppDir;
            int removed = 0;
            void TryDelete(string name)
            {
                var p = System.IO.Path.Combine(dir, name);
                if (System.IO.File.Exists(p)) { System.IO.File.Delete(p); removed++; }
            }
            TryDelete("schedule.json");
            TryDelete("teacher_schedule.json");
            TryDelete("overrides.json");

            // 复位与课表相关的选择，并刷新下拉与悬浮窗
            var st = ScheduleCore.Services.Store.LoadSettings();
            st.SelectedClass = "";
            st.SelectedTeacher = "";
            st.ScheduleKind = "Class";
            ScheduleCore.Services.Store.SaveSettings(st);

            ClassNames.Clear();
            RefreshTeacherCombo();
            UpdateModeIndicator();
            if (CbClass != null) CbClass.SelectedIndex = -1;

            AppEvents.RaiseScheduleChanged();
            TxtStatus.Text = $"已清除导入数据（{removed} 个文件）。请重新导入课表。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "清除导入数据失败：" + ex.Message;
        }
    }

    // ---------- 保存位置（数据包默认目录 / 备份文件夹，r79） ----------

    /// <summary>把两项路径回显到界面；空值显示默认位置的说明文字。</summary>
    private void RefreshSaveDirsUi()
    {
        try
        {
            var s = Store.LoadSettings();
            if (TxtPackDir != null)
                TxtPackDir.Text = string.IsNullOrWhiteSpace(s.PackageSaveDir)
                    ? "（默认：系统默认位置 / 上次用过的文件夹）"
                    : s.PackageSaveDir;
            if (TxtBackupDir != null)
                TxtBackupDir.Text = string.IsNullOrWhiteSpace(s.BackupRootDir)
                    ? Store.DefaultBackupRoot + "（默认）"
                    : s.BackupRootDir;

            if (TxtCoreKeep != null)
            {
                var p = s.BackupPolicy ?? (Store.LoadLightMode().Enabled
                    ? ScheduleCore.Models.BackupPolicy.Classroom
                    : ScheduleCore.Models.BackupPolicy.Teacher);
                bool isLight = Store.LoadLightMode().Enabled;
                if (TxtBackupPolicyMode != null)
                    TxtBackupPolicyMode.Text = $"（{(isLight ? "教室机" : "教师机")}预设 · 可微调）";
                TxtCoreKeep.Text = p.CoreKeepCount.ToString();
                TxtCoreMaxMB.Text = (p.CoreMaxBytes / (1024 * 1024)).ToString();
                TxtSeatKeep.Text = p.SeatKeepCount.ToString();
                TxtSeatMaxMB.Text = (p.SeatMaxBytes / (1024 * 1024)).ToString();
                TxtGradeKeep.Text = p.GradeKeepCount.ToString();
                TxtGradeMaxMB.Text = (p.GradeMaxBytes / (1024 * 1024)).ToString();
                ChkAutoPrune.IsChecked = p.AutoPrune;
            }
        }
        catch { }
    }

    void BackupPolicyField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (TxtCoreKeep == null) return;
        int Get(string box, int fallback, int min, int max)
            => int.TryParse(box.Trim(), out int v) ? Math.Clamp(v, min, max) : fallback;

        var old = Store.LoadSettings().BackupPolicy ?? Store.GetBackupPolicy();
        var p = old.Clone();
        p.CoreKeepCount = Get(TxtCoreKeep.Text, p.CoreKeepCount, 1, 200);
        p.CoreMaxBytes = Math.Max(1, Get(TxtCoreMaxMB.Text, (int)(p.CoreMaxBytes / (1024 * 1024)), 1, 4096)) * 1024L * 1024;
        p.SeatKeepCount = Get(TxtSeatKeep.Text, p.SeatKeepCount, 1, 200);
        p.SeatMaxBytes = Math.Max(1, Get(TxtSeatMaxMB.Text, (int)(p.SeatMaxBytes / (1024 * 1024)), 1, 4096)) * 1024L * 1024;
        p.GradeKeepCount = Get(TxtGradeKeep.Text, p.GradeKeepCount, 1, 20);
        p.GradeMaxBytes = Math.Max(1, Get(TxtGradeMaxMB.Text, (int)(p.GradeMaxBytes / (1024 * 1024)), 1, 4096)) * 1024L * 1024;
        p.AutoPrune = ChkAutoPrune.IsChecked != false;

        var s = Store.LoadSettings();
        s.BackupPolicy = p;
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = "备份策略已保存：超出份数 / 容量的旧自动快照将静默清理，受保护备份不删。";
    }

    void ChkAutoPrune_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        var p = (s.BackupPolicy ?? Store.GetBackupPolicy()).Clone();
        p.AutoPrune = ChkAutoPrune.IsChecked == true;
        s.BackupPolicy = p;
        Store.SaveSettings(s);
        TxtStatus.Text = p.AutoPrune
            ? "已开启自动清理旧自动备份（受保护备份不删）。"
            : "已关闭自动清理，备份将只按手动清理执行。";
    }

    void BtnResetBackupPolicy_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        s.BackupPolicy = null;
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = "备份策略已恢复设备默认预设。";
    }

    /// <summary>统一的选择文件夹对话框（.NET 8 自带的 OpenFolderDialog，比 WinForms 版好看且高 DPI 友好）。</summary>
    private static string? PickFolder(string title, string? initial)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
            if (!string.IsNullOrWhiteSpace(initial) && System.IO.Directory.Exists(initial))
                dlg.InitialDirectory = initial!;
            return dlg.ShowDialog() == true ? dlg.FolderName : null;
        }
        catch { return null; }
    }

    private void BtnPickPackDir_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        string? dir = PickFolder("选择数据包的默认保存文件夹", s.PackageSaveDir);
        if (string.IsNullOrWhiteSpace(dir)) return;

        s.PackageSaveDir = dir!.Trim();
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = "导出数据包时将默认打开：" + s.PackageSaveDir;
    }

    private void BtnResetPackDir_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        s.PackageSaveDir = "";
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = "数据包保存位置已改回默认（跟随系统默认 / 上次用过的文件夹）。";
    }

    private void BtnPickBackupDir_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        string current = Store.BackupRoot;

        string? dir = PickFolder("选择备份文件夹（自动备份都会写到这里）", current);
        if (string.IsNullOrWhiteSpace(dir)) return;

        string target;
        try { target = System.IO.Path.GetFullPath(dir!.Trim()); }
        catch { TxtStatus.Text = "这个路径不对劲：" + dir; return; }

        if (string.Equals(target.TrimEnd('\\'), current.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            TxtStatus.Text = "备份文件夹没有变化。";
            return;
        }

        int moved = MoveBackups(current, target, out string err);
        if (err.Length > 0)
        {
            // 搬不动就整件事不做：宁可保持原状，也不能让「设置指向新目录、旧备份留在原地」
            TxtStatus.Text = "备份文件夹没改成：" + err + "（原备份与设置都没有改动）";
            return;
        }

        s.BackupRootDir = target;
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = moved > 0
            ? $"备份文件夹已改到 {target}，顺手搬过去 {moved} 份旧备份。"
            : $"备份文件夹已改到 {target}。";
    }

    private void BtnResetBackupDir_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        if (string.IsNullOrWhiteSpace(s.BackupRootDir))
        {
            TxtStatus.Text = "备份文件夹已经是默认位置：" + Store.DefaultBackupRoot;
            return;
        }

        string current = Store.BackupRoot;
        string target = Store.DefaultBackupRoot;
        int moved = MoveBackups(current, target, out string err);
        if (err.Length > 0)
        {
            TxtStatus.Text = "没切回默认位置：" + err + "（设置未改动）";
            return;
        }

        s.BackupRootDir = "";
        Store.SaveSettings(s);
        RefreshSaveDirsUi();
        TxtStatus.Text = moved > 0
            ? $"备份文件夹已恢复默认，{moved} 份备份已搬回 {target}。"
            : "备份文件夹已恢复默认：" + target;
    }

    /// <summary>
    /// 把旧备份根目录下的每一份备份搬到新目录，返回搬动份数。
    /// <para>同名的（同一时间戳）跳过不覆盖；跨盘 / 跨共享时 Directory.Move 会失败，
    /// 自动退化成「复制 + 删源」。任何一步出错都连源目录一起保留，并让调用方放弃改设置。</para>
    /// </summary>
    private static int MoveBackups(string from, string to, out string err)
    {
        err = "";
        try
        {
            if (!System.IO.Directory.Exists(from)) return 0;
            if (string.Equals(from.TrimEnd('\\'), to.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return 0;

            System.IO.Directory.CreateDirectory(to);
            int n = 0;
            foreach (var sub in System.IO.Directory.GetDirectories(from))
            {
                string dest = System.IO.Path.Combine(to, System.IO.Path.GetFileName(sub));
                if (System.IO.Directory.Exists(dest)) continue;

                try
                {
                    System.IO.Directory.Move(sub, dest);
                }
                catch
                {
                    CopyFolder(sub, dest);
                    try { System.IO.Directory.Delete(sub, true); } catch { }
                }
                n++;
            }
            return n;
        }
        catch (Exception ex)
        {
            err = ex.Message;
            return 0;
        }
    }

    private static void CopyFolder(string from, string to)
    {
        System.IO.Directory.CreateDirectory(to);
        foreach (var f in System.IO.Directory.GetFiles(from))
            System.IO.File.Copy(f, System.IO.Path.Combine(to, System.IO.Path.GetFileName(f)), true);
        foreach (var d in System.IO.Directory.GetDirectories(from))
            CopyFolder(d, System.IO.Path.Combine(to, System.IO.Path.GetFileName(d)));
    }

    // ---------- 数据包导出 / 导入（离线版多教室机同步） ----------

    private void BtnExportPackage_Click(object sender, RoutedEventArgs e)
    {
        var sf = Store.LoadSchedule();
        if (sf == null || sf.Classes.Count == 0)
        {
            TxtStatus.Text = "当前没有基础课表，无法导出数据包。请先导入全校总课程表（七 / 八 / 九年级三份）。";
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "班级公布栏数据包 (*.cbpack)|*.cbpack",
            DefaultExt = ".cbpack",
            AddExtension = true,
            FileName = $"课表数据_{DateTime.Now:yyyyMMdd_HHmm}.cbpack",
            Title = "导出数据包"
        };
        // r79：默认落在用户指定的目录（「数据管理 → 保存位置」）
        string packDir = Store.LoadSettings().PackageSaveDir;
        if (!string.IsNullOrWhiteSpace(packDir) && System.IO.Directory.Exists(packDir))
            dlg.InitialDirectory = packDir;
        if (dlg.ShowDialog() != true) return;

        bool carrySettings = ChkExportSettings?.IsChecked == true;
        var exportSettings = Store.LoadSettings();
        int revBefore = exportSettings.SettingsPublishRev;
        var r = SchedulePackage.Export(
            dlg.FileName, sf, Store.LoadOverrides(), Store.LoadNotifications(),
            exportSettings, Environment.MachineName,
            userBook: Store.LoadUsers(), includeSettings: carrySettings);

        if (!r.Ok)
        {
            TxtStatus.Text = "导出失败：" + r.Error;
            return;
        }

        // 设置代次自增要落盘，否则下次导出还是同一个代次
        if (carrySettings) Store.SaveSettings(exportSettings);

        // 导出成功就把这次用的目录记下来，下次对话框直接落在这儿（用户手动换了地方也不用再选一遍）
        try
        {
            string usedDir = System.IO.Path.GetDirectoryName(dlg.FileName) ?? "";
            if (usedDir.Length > 0 && !string.Equals(usedDir, packDir, StringComparison.OrdinalIgnoreCase))
            {
                var st = Store.LoadSettings();
                st.PackageSaveDir = usedDir;
                Store.SaveSettings(st);
                RefreshSaveDirsUi();
            }
        }
        catch { }

        bool revBumped = exportSettings.SettingsPublishRev != revBefore;
        TxtStatus.Text = $"已导出数据包：{r.ClassCount} 个班、调代 {r.OverrideCount} 条" +
            (string.IsNullOrEmpty(r.OverrideRange) ? "" : $"（{r.OverrideRange}）") +
            $"、全校通知 {r.NoticeCount} 条；文件 {r.Size / 1024.0:0.#} KB。" +
            (carrySettings
                ? $"携带观感设置（显示 / 同步开关，代次 {exportSettings.SettingsPublishRev}"
                  + (revBumped ? "，内容有变" : "，内容与上次相同，教室机不会重刷") + "）；"
                  + "提醒 / 数据源路径 / 密码 / 布局不进包（提醒请用「下发设置到教室机」）。"
                : "未携带设置。") +
            "本机的手工调课、作业、缺交、布局、密码都不会被打包。";
    }

    private void BtnImportPackage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "班级公布栏数据包 (*.cbpack)|*.cbpack|所有文件 (*.*)|*.*",
            Title = "导入数据包"
        };
        // r79：接收方一般从同一个目录拿包，直接用「保存位置」里设的目录
        string inDir = Store.LoadSettings().PackageSaveDir;
        if (!string.IsNullOrWhiteSpace(inDir) && System.IO.Directory.Exists(inDir))
            dlg.InitialDirectory = inDir;
        if (dlg.ShowDialog() != true) return;

        var pkg = SchedulePackage.Inspect(dlg.FileName);
        if (!pkg.Ok)
        {
            TxtStatus.Text = "数据包无效：" + pkg.Error;
            System.Windows.MessageBox.Show(pkg.Error, "导入数据包",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var m = pkg.Manifest!;
        string msg =
            "数据包内容：\n" +
            $"　打包时间：{m.BuiltAt:yyyy-MM-dd HH:mm}　来源：{(string.IsNullOrWhiteSpace(m.BuiltBy) ? "未标注" : m.BuiltBy)}\n" +
            $"　基础课表：{m.ClassCount} 个班\n" +
            $"　调代课：{m.OverrideCount} 条" +
            (string.IsNullOrEmpty(m.OverrideRange) ? "" : $"（{m.OverrideRange}）") + "\n" +
            $"　全校通知：{m.NoticeCount} 条\n\n" +
            "将覆盖：基础课表、" +
            (m.OverrideAuthoritative
                ? "全部导入来源的调代课（包里没覆盖到的周也会取消、还原成底表原课程）"
                : "该时间段内的调代课") +
            "、全校通知、开学周 / 主题；若包里携带了设置，也会一并覆盖本机的显示 / 提醒 / 更新 / 同步开关。\n" +
            "会保留：本机手工调课、长期改课、本班通知、显示班级、窗口布局、密码、作业、缺交、自定义便签。\n\n" +
            "导入前会自动备份当前数据。确定导入吗？";

        if (System.Windows.MessageBox.Show(msg, "导入数据包",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        var r = SchedulePackage.Apply(pkg);
        if (!r.Ok)
        {
            TxtStatus.Text = "导入失败：" + r.Error;
            System.Windows.MessageBox.Show(r.Error, "导入数据包",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // 复用统一导入后处理：刷新班级下拉、重建教师表、把主数据源标记为 Excel
        ApplyImportedSchedule(pkg.Schedule!, dlg.FileName, out int tc);
        AppEvents.RaiseScheduleChanged();

        var sb = new System.Text.StringBuilder();
        sb.Append($"已导入数据包：{r.ClassCount} 个班；调代新增 {r.OverrideAdded} 条、清理 {r.OverrideRemoved} 条"
                  + (r.AuthoritativeCleared ? "（含未覆盖周已还原的）" : ""));
        if (r.NoticeAdded > 0) sb.Append($"；全校通知 {r.NoticeAdded} 条（本班通知保留 {r.NoticeKept} 条）");
        sb.Append($"；教师表 {tc} 位。");
        if (!string.IsNullOrEmpty(r.BackupDir)) sb.Append("　原数据已备份。");
        if (r.UserCount > 0) sb.Append($"　用户表 {r.UserCount} 个账号已同步。");
        if (r.SettingsApplied) sb.Append($"　包内设置已覆盖本机（{r.SettingsReason}）。");
        foreach (var w in r.Warnings) sb.Append("　⚠ " + w);
        TxtStatus.Text = sb.ToString();

        // 包内可能带了用户表与角色权限：Apply 内部已经重绑过身份，这里把界面刷新一遍。
        // 必须处理"自己被打包踢掉"的情况，否则会带着一个已失效的身份继续跑。
        bool kicked = r.Identity is RebindResult.Removed or RebindResult.Disabled;
        ApplyPermissions();

        if (kicked)
        {
            System.Windows.MessageBox.Show(this,
                "这个数据包把你当前登录的账号"
                + (r.Identity == RebindResult.Disabled ? "停用了" : "删除了")
                + "，因此已退出登录。请用仍然有效的账号重新登录。",
                "身份已失效", MessageBoxButton.OK, MessageBoxImage.Warning);
            BtnSwitchUser_Click(this, new RoutedEventArgs());
        }
    }

    private void BtnBackup_Click(object sender, RoutedEventArgs e)
    {
        var w = new BackupWindow { Owner = this };
        w.ShowDialog();

        if (w.Restored)
        {
            var sf = Store.LoadSchedule();
            ClassNames.Clear();
            if (sf != null) foreach (var c in sf.Classes) ClassNames.Add(c.ClassName);
            RefreshTeacherCombo();
            UpdateModeIndicator();
            AppEvents.RaiseScheduleChanged();
            TxtStatus.Text = "已从备份恢复，界面已刷新。";
        }
    }

    // ---------- 周视图：周起始日 ----------
    // ★ 控件已移到「周课程表」标签的工具栏（「清除本周调课」右边，见 WeekView.xaml），
    //   读写逻辑也在 WeekView 里，这里不再保留副本 —— 两处各有一份会出现
    //   "这页改了、那页还显示旧值"的错觉。


    // ---------- 自动更新（O3：共享文件夹 / U 盘 / FTP 三通道统一） ----------
    /// <summary>周期检查定时器（30 秒一跳，到点才真正去访问数据源）。</summary>
    private DispatcherTimer? _updTimer;

    /// <summary>下一次允许检查的时刻。</summary>
    private DateTime _updNextAt = DateTime.MinValue;

    /// <summary>检查/下载进行中，避免定时器与手动点击撞车。</summary>
    private bool _updBusy;

    /// <summary>
    /// 回执写盘单泵（r160）：写回执要读旧文件 + 写新文件，两次共享盘 I/O。
    /// 数据源不可达时一次就是 SMB 超时级别，所以它必须跑在后台，且同一时刻只许一个 ——
    /// 否则 5 分钟一轮的检查会越积越多，把线程池吃光。
    /// </summary>
    private int _receiptBusy;

    /// <summary>source 目录里"已确认处理过"的指纹（发布成功或确认无变化）。</summary>
    private string _srcFp = "";

    /// <summary>上一次扫描到的指纹，用于「连续两次一致」的防抖。</summary>
    private string _srcFpPending = "";

    /// <summary>自动发布进行中。</summary>
    private bool _pubBusy;

    /// <summary>正在后台探测 source 目录（避免上一轮没回来又发下一轮）。</summary>
    private bool _srcProbeBusy;

    // ---------- 今日页「更新卡」的远端正路（r153） ----------
    /// <summary>
    /// 今日页更新卡上「设备回执」那一行的缓存。
    /// <para>★ 以前（r148~v1.0.18）这张卡是在 UI 线程直接读数据源的：共享路径一旦不可达，
    /// SMB 里的 <c>Directory.Exists</c> / <c>File.Exists</c> 会阻塞十几秒到几分钟，
    /// 整块控制面板跟着假死（点哪都没反应、切页也切不动）。
    /// 现在远端一律后台读，UI 只渲染最后一次结果，绝不为了刷新一行字去等超时。</para>
    /// </summary>
    private int _todayRemoteToken;
    private bool _todayRemoteBusy;
    private string _todayRemoteText = "";
    private DateTime _todayRemoteNextAt = DateTime.MinValue;
    private DateTime _todayRemoteStartedAt = DateTime.MinValue;
    private int _todayRemoteFailStreak;

    /// <summary>后台读成功多久内不重复读（来回切页不用每次都连共享盘）。</summary>
    private const int TodayRemoteCacheSeconds = 60;

    /// <summary>
    /// 上一次因「源目录不可达 / 未填写」写进状态栏的提示。
    /// <para>用来做两件事：① 同一句话每 30 秒重复刷一次会盖掉别的状态；② 恢复时只清自己写的那句，
    /// 不把别人刚写上去的消息（比如"已自动发布…"）误删。</para>
    /// </summary>
    private string _pubSrcWarn = "";

    /// <summary>按当前设置（重新）配置定时器；关闭自动更新或没配数据源则不启动。</summary>
    private void SetupUpdateTimer()
    {
        _updTimer?.Stop();
        _updTimer = null;

        var st = Store.LoadSettings();
        _updNextAt = DateTime.Now.AddSeconds(Math.Max(5, st.UpdateStartupDelaySeconds));

        if (!st.AutoUpdateEnabled) return;
        if (FeedSourceFactory.Create(st) == null) return;

        _updTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        // 源目录扫描每跳都做（不受 _updNextAt 限制）：Excel 放进去最多 60 秒就该自动发布，
        // 不必等「检查远端」那个间隔。检查远端仍按 UpdateIntervalMinutes 走。
        _updTimer.Tick += (_, _) => { TickSourcePublish(); TickUpdate(); };
        _updTimer.Start();

        // 启动后立刻探一次源目录：用户一打开程序就该知道"读不到源目录 / 没填目录"这类问题，
        // 而不是等满 30 秒，甚至一直不知道自动发布其实根本没在跑。
        TickSourcePublish();
    }

    /// <summary>
    /// 发布机专用：监视 source 目录，Excel 一变就自动重新打包上传，不必每次手点「发布到数据源」。
    /// <para>必须「连续两次扫描指纹一致」才动手 —— Excel 保存过程中文件大小/时间会变，
    /// 立刻读会读到半截内容，解析出一堆错的课。</para>
    /// <para>★ 扫描必须在后台线程做：共享目录不可达时 <c>Directory.Exists</c> 会阻塞 10–30 秒，
    /// 跑在 UI 线程上就是整个控制面板假死（用户会以为程序崩了）。</para>
    /// </summary>
    private void TickSourcePublish()
    {
        var st = Store.LoadSettings();
        if (!st.PublishEnabled || !st.AutoPublishOnSourceChange) return;

        if (string.IsNullOrWhiteSpace(st.PublishSourcePath))
        {
            // ★ 以前这里直接 return：开了发布机却没填目录，自动发布永远不动、界面上也一个字没有，
            //   用户只能靠"教室机怎么一直不更新"去反推（2026-11-02 现场）。
            WarnPublishSource("已勾选「本机兼任发布机」，但「发布源目录」是空的 —— 自动发布不会发生。"
                + "请到「数据管理 → 自动更新设置」填好共享目录（或点「共享访问向导…」自动填）。");
            return;
        }

        if (_pubBusy || _srcProbeBusy) return;

        var dir = st.PublishSourcePath;
        _ = ProbeSourceAsync(dir);
    }

    /// <summary>后台探一次源目录（存在性 + 指纹），回来后按 UI 线程继续判断。</summary>
    private async Task ProbeSourceAsync(string dir)
    {
        _srcProbeBusy = true;
        bool exists;
        string fp = "";
        string reason = "";
        try
        {
            // ★ r160：原因也必须在后台算出来。以前是 Directory.Exists（把"共享没了 / 网络不通 /
            //   没权限"全吞成 false）→ 回到 UI 线程再调 ExplainDirUnreachable 列一次目录找异常码，
            //   于是不可达时 UI 线程被**再**卡一次（发布机开着自动发布时每 30 秒一次）。
            //   现在只列一次目录：既判在不在，也顺手拿到真实异常码。
            (exists, fp, reason) = await Task.Run<(bool, string, string)>(() =>
            {
                try
                {
                    Directory.GetFileSystemEntries(dir);
                }
                catch (Exception ex)
                {
                    return (false, "", ExplainDirException(ex));
                }

                try
                {
                    return (true, SourcePublisher.SourceFingerprint(dir), "");
                }
                catch (Exception ex)
                {
                    // 目录能进但读不了文件（权限掉了）——按"不可用"处理，别当成"没有变化"
                    return (false, "", ExplainDirException(ex));
                }
            });
        }
        finally
        {
            _srcProbeBusy = false;
        }

        if (!exists)
        {
            WarnPublishSource($"读不到发布源目录：{dir}\n"
                + reason
                + "自动发布已停摆（Excel 改了也不会传出去）。");
            return;
        }

        ClearPublishSourceWarn();

        if (string.IsNullOrEmpty(fp)) return;

        if (fp == _srcFp) { _srcFpPending = ""; return; }   // 已经处理过的版本

        if (fp != _srcFpPending)
        {
            // 第一次看到：先记下，等下一跳再确认是不是稳定了
            _srcFpPending = fp;
            if (TxtUpdateStatus != null)
                TxtUpdateStatus.Text = $"　⏳ 检测到 source 目录有变化（{DateTime.Now:HH:mm:ss}），等文件写完后自动发布…";
            return;
        }

        _ = AutoPublishAsync(fp);
    }

    /// <summary>
    /// 目录读不到时给出<b>具体原因</b>。
    /// <para>★ <c>Directory.Exists</c> 会把"共享被删了 / 网络不通 / 没权限"全部吞成 false，
    /// 只报"读不到"等于让人去猜。现场最常见的三种（共享被删、凭据失效、445 被拦）处理办法完全不同。</para>
    /// <para>★ r160：本方法只做纯字符串翻译，<b>不再自己列目录</b> —— 异常由后台调用方传进来。
    /// 老版本在这里再列一次目录找错误码，而那一次枚举同样会 SMB 超时，却被 UI 线程调着。</para>
    /// </summary>
    private static string ExplainDirException(Exception ex)
    {
        if (ex is UnauthorizedAccessException || (ex.HResult & 0xFFFF) == 5)
            return "原因是【没有访问权限】：凭据失效、账号密码改了，或者共享权限 / NTFS 权限没给到。\n";
        if (ex is DirectoryNotFoundException || (ex.HResult & 0xFFFF) == 3)
            return "原因是【路径不存在】：共享名写错了，或者办公电脑上那个共享 / 子目录被删掉了。\n"
                 + "在办公电脑上执行 net share 可以看当前真实共享名。\n";

        int code = ex.HResult & 0xFFFF;
        return "原因是" + (code switch
        {
            53 => "【找不到网络路径】：办公电脑关机 / IP 变了 / 445 端口被防火墙拦，或者共享被停掉了。\n",
            67 => "【共享名不存在】：办公电脑上已经没有这个共享，执行 net share 看真实共享名。\n",
            86 or 1326 => "【账号或密码不对】：到「自动更新设置 → 共享访问向导」第 2 步重新存一次凭据。\n",
            1219 => "【凭据冲突】：这台机器已用别的账号连过同一台电脑，先执行 net use \\\\主机 /delete 断开。\n",
            _ => $"【系统返回错误码 {code}】{ex.Message}\n"
        });
    }

    /// <summary>源目录有问题时把话说清楚 —— 自动发布静默停摆是最难查的一类故障。</summary>
    private void WarnPublishSource(string text)
    {
        if (_pubSrcWarn == text) return;     // 同一句话不重复刷
        _pubSrcWarn = text;
        if (TxtStatus != null) TxtStatus.Text = "⚠ " + text.Replace("\n", "　");
        if (TxtUpdateStatus != null) TxtUpdateStatus.Text = "⚠ " + text;
    }

    /// <summary>源目录恢复正常：只清掉自己写的那句，不误删别的状态消息。</summary>
    private void ClearPublishSourceWarn()
    {
        if (_pubSrcWarn.Length == 0) return;
        if (TxtStatus != null && TxtStatus.Text == "⚠ " + _pubSrcWarn.Replace("\n", "　"))
            TxtStatus.Text = "";
        _pubSrcWarn = "";
    }

    /// <summary>把 source 目录重新打包上传，并让本机同步成这一版。</summary>
    private async Task AutoPublishAsync(string fp)
    {
        var st = Store.LoadSettings();
        var src = FeedSourceFactory.Create(st);
        if (src == null) return;

        _pubBusy = true;
        try
        {
            if (TxtUpdateStatus != null)
            {
                SetUpdateTone("⏳ 正在发布", 2);
                TxtUpdateStatus.Text = $"　⏳ 正在自动发布（{DateTime.Now:HH:mm:ss}）…";
            }

            var r = await Task.Run(() => SourcePublisher.Publish(src, st.PublishSourcePath, Environment.MachineName));

            if (!r.Ok)
            {
                // 失败**不记指纹**，下一跳会再试；但必须让人看见，不能静默
                if (TxtUpdateStatus != null)
                {
                    SetUpdateTone("⚠ 自动发布失败", 3);
                    TxtUpdateStatus.Text =
                        $"　⚠ {DateTime.Now:HH:mm} 自动发布失败：{r.Message}\n　下一轮会重试；也可点「发布到数据源」手动排查。";
                }
                return;
            }

            _srcFp = fp;
            _srcFpPending = "";

            if (r.LocalApplied)
            {
                var sch = Store.LoadSchedule();
                if (sch != null) ApplyImportedSchedule(sch, "自动发布同步", out _);
                AppEvents.RaiseScheduleChanged();
            }

            var sb = new System.Text.StringBuilder();
            sb.Append($"{DateTime.Now:HH:mm} 已自动发布：{r.ClassCount} 个班、调代 {r.OverrideCount} 条");
            if (r.Skipped) sb.Append("（内容没变，未重复上传）");
            if (r.LocalApplied) sb.Append("；本机已同步");
            if (r.Warnings.Count > 0) sb.Append("　⚠ " + r.Warnings[0]);

            TxtStatus.Text = sb.ToString();
            RefreshUpdateStatus();
            if (TxtUpdateStatus != null) TxtUpdateStatus.Text += "\n上次自动发布：" + sb;
        }
        catch (Exception ex)
        {
            if (TxtUpdateStatus != null)
                TxtUpdateStatus.Text = $"　⚠ {DateTime.Now:HH:mm} 自动发布出错：{ex.Message}";
        }
        finally
        {
            _pubBusy = false;
        }
    }

    private void TickUpdate()
    {
        if (_updBusy || DateTime.Now < _updNextAt) return;

        var st = Store.LoadSettings();
        if (!st.AutoUpdateEnabled) { _updTimer?.Stop(); return; }

        var src = FeedSourceFactory.Create(st);
        if (src == null) { _updTimer?.Stop(); return; }

        // 先把下次时间推后，避免检查耗时较长时连续触发
        _updNextAt = DateTime.Now.AddMinutes(Math.Clamp(st.UpdateIntervalMinutes, AppSettings.MinUpdateIntervalMinutes, AppSettings.MaxUpdateIntervalMinutes));

        // 后台检查一律走 silent：不弹窗，只在状态行提示
        _ = CheckAndApplyAsync(src, st, silent: true);
    }

    /// <summary>
    /// 设置被「独立下发通道」改过之后给个轻提示。
    /// <para>★ 只在真的应用了设置时才调用：教室屏无人值守，气泡 3 秒自动消失、不阻塞操作；
    /// 同时状态行已经写了文字，即使托盘被系统隐藏也不会漏掉信息。</para>
    /// </summary>
    void ShowAppliedSettingsToast(string msg)
    {
        try
        {
            if (_tray is { Visible: true })
                _tray.ShowBalloonTip(3000, "设置已更新", msg,
                    System.Windows.Forms.ToolTipIcon.Info);
        }
        catch { /* 托盘不可用时静默，状态行已有提示 */ }
    }

    /// <summary>把数据源与上次检查结果回显到「数据管理」页。</summary>
    private void RefreshUpdateStatus()
    {
        if (TxtUpdateStatus == null) return;

        var st = Store.LoadSettings();
        int mins = Math.Clamp(st.UpdateIntervalMinutes, AppSettings.MinUpdateIntervalMinutes, AppSettings.MaxUpdateIntervalMinutes);

        if (!st.AutoUpdateEnabled)
        {
            SetUpdateTone("● 未开启", 0);
            TxtUpdateStatus.Text = $"自动更新：未开启。开启后本机每 {mins} 分钟到数据源查一次，" +
                "只有内容变了才整包替换（不看文件时间戳）。";
            return;
        }

        var src = FeedSourceFactory.Create(st);
        if (src == null)
        {
            // 「开着却没配全」不是正常状态：它和没开是两回事，必须显眼
            SetUpdateTone("⚠ 配置不完整", 3);
            TxtUpdateStatus.Text = "自动更新：已开启，但数据源地址还不完整，请点「自动更新设置…」补全。";
            return;
        }

        string last = string.IsNullOrWhiteSpace(st.LastUpdateCheckInfo) ? "尚未检查过" : st.LastUpdateCheckInfo;
        string applied = string.IsNullOrWhiteSpace(st.LastAppliedAt)
            ? ""
            : $"（本机最后应用到 {st.LastAppliedAt}）";

        string pub = "";
        if (st.PublishEnabled)
        {
            pub = "\n发布机：" + (st.AutoPublishOnSourceChange
                    ? "监视 source 目录，Excel 变化后约 1 分钟自动发布"
                    : "未开启自动发布，需手动点「发布到数据源」")
                + (string.IsNullOrWhiteSpace(st.PublishSourcePath) ? "（未指定源目录）" : "　" + st.PublishSourcePath);
        }

        string settingsInfo = string.IsNullOrWhiteSpace(st.LastAppliedSettingsInfo)
            ? ""
            : "\n设置下发：" + st.LastAppliedSettingsInfo;

        // ★ 老配置里没有 LastUpdateCheckFailed 这个字段（升级前的机器），但 LastUpdateCheckInfo
        //   可能早就写着「检查失败：无法连接…」。只看布尔值会把它显示成绿色的"同步正常"，
        //   内容却在说失败 —— 比不显示更误导。所以再按文案兜一道。
        if (st.LastUpdateCheckFailed || LooksLikeUpdateFailure(st.LastUpdateCheckInfo))
        {
            string when = string.IsNullOrWhiteSpace(st.LastUpdateFailedAt) ? "" : "（" + st.LastUpdateFailedAt + "）";
            SetUpdateTone("⚠ 更新异常" + when, 3);
        }
        else
        {
            SetUpdateTone("✓ 同步正常", 1);
        }

        TxtUpdateStatus.Text =
            $"自动更新：每 {mins} 分钟检查　数据源：{UpdateService.DescribeSource(st)}\n" +
            $"上次：{last}{applied}" + pub + settingsInfo;

        // r148：更新状态一变，今日页那张卡跟着走。RefreshTodayPage 不会再调这里，无递归。
        RefreshTodayPage();
    }

    /// <summary>
    /// 从「上次检查结果」的文字里兜底判一次失败。
    /// <para>★ 只服务升级前的老配置（那时还没有 <see cref="AppSettings.LastUpdateCheckFailed"/>）：
    /// 文字里带失败 / 错误 / 无法 / 连不上 这类词就按异常显示。宁可多红一次，
    /// 也别让「内容说失败、徽标说正常」同时出现在一块卡片上。</para>
    /// </summary>
    private static bool LooksLikeUpdateFailure(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return false;
        return info.Contains("失败") || info.Contains("错误") || info.Contains("无法")
            || info.Contains("连不上") || info.Contains("超时")
            || info.IndexOf("unable", StringComparison.OrdinalIgnoreCase) >= 0
            || info.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
            || info.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 更新状态块的「语气」：0 中性 / 1 正常 / 2 运行中 / 3 失败。
    /// <para>★ 块本身是一个 Border（<c>BdUpdateStatus</c>），失败时底色翻红 + 边框加粗，
    /// 一眼就能在设置页里认出来 —— 这是「更新不正常要显眼提醒」的落点，
    /// 而不是让用户自己去读那一行小字。</para>
    /// </summary>
    private void SetUpdateTone(string badge, int tone)
    {
        if (TxtUpdateBadge == null || BdUpdateStatus == null) return;

        TxtUpdateBadge.Text = badge;

        string soft, line, ink;
        switch (tone)
        {
            case 1: soft = "SuccessSoftBrush"; line = "SuccessBorderBrush"; ink = "SuccessBrush"; break;
            case 2: soft = "WarnSoftBrush"; line = "WarnBorderBrush"; ink = "WarnTextBrush"; break;
            case 3: soft = "DangerSoftBrush"; line = "DangerBorderBrush"; ink = "DangerBrush"; break;
            default: soft = "SurfaceBrush"; line = "LineBrush"; ink = "MutedBrush"; break;
        }

        BdUpdateStatus.Background = TryFindResource(soft) as Brush ?? Brushes.White;
        BdUpdateStatus.BorderBrush = TryFindResource(line) as Brush;
        BdUpdateStatus.BorderThickness = new Thickness(tone == 3 ? 2 : 1);
        TxtUpdateBadge.Foreground = TryFindResource(ink) as Brush ?? Brushes.Gray;
        TxtUpdateBadge.FontWeight = tone == 3 ? FontWeights.Bold : FontWeights.SemiBold;
        if (TxtUpdateStatus != null)
            TxtUpdateStatus.Foreground = tone == 3
                ? TryFindResource("DangerBrush") as Brush ?? Brushes.Black
                : TryFindResource("BodyBrush") as Brush ?? Brushes.Black;
    }

    private void BtnUpdateSettings_Click(object sender, RoutedEventArgs e)
    {
        var w = new UpdateSettingsWindow { Owner = this };
        w.ShowDialog();
        RefreshUpdateStatus();
        SetupUpdateTimer();
    }

    private async void BtnUpdateCheck_Click(object sender, RoutedEventArgs e)
        => await ManualCheckUpdateAsync();

    /// <summary>
    /// 手动检查并应用一次更新。
    /// <para>主界面的「立即检查更新」与悬浮课表的「更新课表」共用这一份逻辑，
    /// 免得两边行为不一致（尤其是"没配数据源时弹设置窗口"这一步）。</para>
    /// </summary>
    private async Task ManualCheckUpdateAsync()
    {
        // r148：第二道闸。按钮已经按权限禁用，这里再拦一次，
        // 防止以后加快捷键 / 从别的入口绕过按钮时把整包悄悄应用了。
        if (!UserSession.CanManageUpdate)
        {
            TxtStatus.Text = UserSession.DenyManageUpdate;
            return;
        }

        var st = Store.LoadSettings();
        var src = FeedSourceFactory.Create(st);
        if (src == null)
        {
            TxtStatus.Text = "还没配置更新数据源。请先填写共享文件夹或 FTP 地址。";
            // 从悬浮窗触发时主窗口可能在托盘里，弹窗会看不见 —— 先把它叫出来
            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                Show();
                WindowState = WindowState.Normal;
            }
            new UpdateSettingsWindow { Owner = this }.ShowDialog();
            RefreshUpdateStatus();
            SetupUpdateTimer();
            return;
        }

        if (_updBusy) { TxtStatus.Text = "上一次检查还没结束，请稍等。"; return; }

        BtnUpdateCheck.IsEnabled = false;
        try
        {
            TxtStatus.Text = $"正在检查（{UpdateService.DescribeSource(st)}）…";
            await CheckAndApplyAsync(src, st, silent: false);
        }
        finally
        {
            // 不能无条件打开：低权限账号走完一次流程后，按钮会自己"长回来"。
            BtnUpdateCheck.IsEnabled = UserSession.CanManageUpdate && !_exiting;
        }
    }

    /// <summary>
    /// 检查 →（按设置决定是否确认）→ 下载 → 校验 → 应用 → 刷新界面。
    /// <para><paramref name="silent"/>=true 用于定时后台检查：<b>绝不弹窗</b>；
    /// 无人值守的教室屏发现新版本必须直接自动应用，否则会"发现却不更新"（需求四修复点）。
    /// 手动点「立即检查更新」时若不勾「应用前确认」也直接应用，勾了才弹确认框。</para>
    /// </summary>
    private async Task CheckAndApplyAsync(IFeedSource src, AppSettings st, bool silent)
    {
        if (_updBusy) return;
        _updBusy = true;

        // 结果要回传给悬浮课的「更新课表」按钮：它点了之后必须知道成功还是失败，
        // 否则用户看到的只是按钮弹回去，不知道到底更新没更新。
        bool ok = true;
        string report = "";
        // r146：回执草稿。每个分支只填自己知道的那几项，finally 里统一写一次 ——
        // 不让「写回执」散落到十条 return 上，更不许它反过来把更新流程搞崩。
        var receipt = new UpdateReceipt
        {
            AppVersion = AppInfo.VersionText,
            State = "checked"
        };
        try
        {
            var chk = await Task.Run(() => UpdateService.Check(src, st));

            receipt.TargetSha = chk.RemoteSha ?? "";
            if (chk.Manifest != null)
            {
                receipt.TargetBuiltAt = chk.Manifest.BuiltAt;
                receipt.TargetRev = chk.Manifest.Rev;
                receipt.TargetBuiltBy = chk.Manifest.BuiltBy ?? "";
                receipt.ClassCount = chk.Manifest.ClassCount;
            }

            // 把"上次检查结果"落盘，重启后状态行仍能看到
            // r232：成败单独记一个布尔值 —— 数据管理页靠它把状态块翻红，别指望解析文案
            var st2 = Store.LoadSettings();
            st2.LastUpdateCheckInfo = chk.Message;
            st2.LastUpdateCheckFailed = !chk.Ok;
            st2.LastUpdateFailedAt = chk.Ok ? "" : DateTime.Now.ToString("MM-dd HH:mm");
            Store.SaveSettings(st2);
            RefreshUpdateStatus();

            if (!silent) TxtStatus.Text = chk.Message;

            if (!chk.Ok)
            {
                ok = false;
                report = chk.Message;
                receipt.State = "failed";
                receipt.ReasonCode = UpdateReceiptService.ReasonCode(chk.Message);
                receipt.ReasonText = UpdateReceiptService.SafeReason(chk.Message);
                return;
            }

            // ★ 独立设置下发通道：只看 PushId，与"课表有没有更新"完全无关。
            //   **必须在课表包应用之后调用**：包内的设置白名单会整套写本机设置，
            //   先下发再应用包 = 下发被包踩掉（r112 现场：提醒改成"关"、教室机回执"已应用"，
            //   实际被包里的旧值改回"开"，教室里照响）。
            //   返回本次真正写入的说明；没写入（没有下发 / 同一 PushId）返回空串，不动状态行。
            async Task<string> ApplyPushAsync()
            {
                var pr = await Task.Run(() => SettingsPushService.ApplyFromManifest(chk.Manifest));
                if (!pr.Applied) return "";
                receipt.SettingsDone = true;
                if (pr.ResetDone) receipt.RevResetDone = true;
                st = Store.LoadSettings();     // 重新取一次，后续流程按新设置走
                // ★ 教师机轮询开关 / 轮询秒数可能刚被下发改掉：立刻刷新，不等重启、不等下个周期。
                //   Tick 每轮都重读开关，所以「开→关」下一轮自然停；这里保证间隔也同步生效。
                BoardSyncNotifier.RefreshPolling();
                ApplyPermissions();
                // ★ r114/r115：下发只写磁盘，界面控件不会自己变。按"真的变了哪一组"精确重载：
                //   提醒 → 提醒设置页；同步开关 / 同步根目录 → 信息管理页。
                //   整页重载会冲掉正在输入的内容，所以不能见谁刷谁。
                //   两组 Reload 内部都会把"就绪"标志置 false，控件事件触发的保存全被拦住，
                //   因此重载绝不会把界面值回写、覆盖刚下发的设置。
                //   IsLoaded 保护：窗口尚未完成加载时跳过，交给 Window_Loaded / InitInfoTab 统一装载。
                if (IsLoaded)
                {
                    if (pr.ReminderTouched) ReloadReminderUi();
                    if (pr.SyncTouched) LoadInfoSettings();
                    // r143 教学日历：校历已经落到 schedule.json、开学日也写进设置了，
                    // 但这只是"磁盘上变了"——大屏 / 悬浮课表 / 周视图都还拿着旧数据。
                    // 统一用 ScheduleChanged 让它们各自重读（和本机改开学日是同一个信号）。
                    if (pr.CalendarTouched)
                    {
                        LoadTitleBarSettings();       // 顶栏「开学日」跟着走
                        AppEvents.RaiseScheduleChanged();
                    }
                }
                RefreshUpdateStatus();
                ShowAppliedSettingsToast(pr.Message);
                return pr.Message;
            }

            if (!chk.HasUpdate)
            {
                // 只有设置、没有课表：这条就是主通道
                string pm = await ApplyPushAsync();
                if (pm.Length > 0)
                {
                    receipt.State = "applied";   // 没换课表，但设置下发真的落地了
                    report = pm;
                    if (!silent) TxtStatus.Text = pm;
                }
                else if (string.IsNullOrEmpty(report))
                {
                    report = chk.Message;
                }
                return;
            }

            var man = chk.Manifest!;
            bool apply;

            if (!st.UpdateConfirmBeforeApply)
            {
                apply = true;              // 全自动：查到就换（"应用前确认"关着）
            }
            else if (silent)
            {
                // 后台无人值守检查：绝不能弹窗等人工，发现新版本直接自动应用。
                // 这是需求四的关键修复——之前这里只是挂个提示 return，教室屏永远等不到人点。
                apply = true;
            }
            else
            {
                string msg =
                    "数据源上有新版本：\n" +
                    $"　打包时间：{man.BuiltAt:yyyy-MM-dd HH:mm}　来源：{(string.IsNullOrWhiteSpace(man.BuiltBy) ? "未标注" : man.BuiltBy)}\n" +
                    $"　基础课表：{man.ClassCount} 个班\n" +
                    $"　调代课：{man.OverrideCount} 条" +
                    (string.IsNullOrEmpty(man.OverrideRange) ? "" : $"（{man.OverrideRange}）") + "\n" +
                    $"　全校通知：{man.NoticeCount} 条\n\n" +
                    "将覆盖：基础课表、该时间段内的调代课、全校通知、开学周 / 主题。\n" +
                    "会保留：本机手工调课、本班通知、显示班级、窗口布局、密码、作业、缺交、自定义便签。\n\n" +
                    "导入前会自动备份。现在更新吗？";
                apply = MessageBox.Show(msg, "发现课表更新",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
            }
            if (!apply)
            {
                string pm = await ApplyPushAsync();   // 课表没换，但设置下发照样要生效
                receipt.ReasonCode = "USER_CANCEL";
                receipt.ReasonText = "用户在确认框里取消了这次课表包更新（设置下发照常）";
                report = "已取消更新（数据源上的新版本没有下载）。" + (pm.Length > 0 ? "　设置下发：" + pm : "");
                if (!silent) TxtStatus.Text = report;
                return;
            }

            var outp = await Task.Run(() => UpdateService.DownloadAndApply(src));
            if (!outp.Ok)
            {
                ok = false;
                receipt.State = "failed";
                receipt.ReasonCode = UpdateReceiptService.ReasonCode(outp.Message);
                receipt.ReasonText = UpdateReceiptService.SafeReason(outp.Message);
                string pm = await ApplyPushAsync();   // 包下载失败不影响设置下发
                if (pm.Length > 0) receipt.State = "partial";
                report = outp.Message + (pm.Length > 0 ? "　设置下发：" + pm : "");
                TxtStatus.Text = report;
                return;
            }

            var ap = outp.Applied!;
            receipt.PackageDone = true;
            receipt.State = "applied";
            receipt.OverrideAdded = ap.OverrideAdded;
            receipt.OverrideRemoved = ap.OverrideRemoved;
            receipt.NoticeAdded = ap.NoticeAdded;
            receipt.UserCount = ap.UserCount;
            receipt.ManualSuspended = ap.ManualSuspended;
            if (ap.ClassCount > 0) receipt.ClassCount = ap.ClassCount;
            var sf = outp.Package!.Schedule;
            if (sf != null)
            {
                ApplyImportedSchedule(sf, "自动更新", out _);   // 刷新班级下拉 + 重建教师表
                AppEvents.RaiseScheduleChanged();
            }

            var sb = new System.Text.StringBuilder();
            sb.Append($"已更新：{ap.ClassCount} 个班；调代新增 {ap.OverrideAdded} 条、按周重整 {ap.OverrideRemoved} 条")
              .Append(ap.OverrideRemoved > 0
                    ? (ap.AuthoritativeCleared
                        ? "（未再标记 调/代 的格子、以及数据源里没有临时课表的周，都已还原为底表原课程）"
                        : "（其中未再标记 调/代 的格子已还原为底表原课程）")
                    : "");
            if (ap.NoticeAdded > 0) sb.Append($"，全校通知 {ap.NoticeAdded} 条（本班通知保留 {ap.NoticeKept} 条）");
            // ★ 停用 ≠ 删除：必须告诉用户"记录还在、能恢复"，否则会以为老师的工作被抹掉了
            if (ap.ManualSuspended > 0)
                sb.Append($"，另有 {ap.ManualSuspended} 条本机手工调课按主机策略已停用（可在「恢复被主机停用的本机调课」里复活）");
            sb.Append("。");
            if (_manualKept > 0) sb.Append("　" + _manualKept + " 个手动录入的班原样保留。");
            if (ap.UserCount > 0) sb.Append($"　用户表 {ap.UserCount} 个账号已同步。");
            if (ap.SettingsApplied)
                sb.Append($"　设置已按代次应用（{ap.SettingsReason}）：显示 / 同步开关已更新（提醒 / 教师机轮询不随包）。");

            // ★ 自动更新是无人值守跑的，不能弹模态框（会在上课时突然挡住屏幕）。
            //   身份被包踢掉时只写状态栏 + 立刻把入口全灰，用户一操作就会发现并看到原因。
            bool kicked = ap.Identity is RebindResult.Removed or RebindResult.Disabled;
            if (kicked)
                sb.Append(ap.Identity == RebindResult.Disabled
                    ? "　⚠ 你的账号已在本版中被停用，已退出登录 —— 请到「用户中心 → 切换账号」用有效账号登录。"
                    : "　⚠ 你的账号已不在本版用户表里，已退出登录 —— 请到「用户中心 → 切换账号」用有效账号登录。");

            foreach (var w in ap.Warnings) sb.Append("　⚠ " + w);

            // ★ 包应用完之后再跑独立下发：管理员手动下发的设置必须最终胜出，
            //   否则包内的观感 / 同步开关会把它踩回去（提醒已退出随包通道，见 r113）。
            string pushMsg = await ApplyPushAsync();
            if (pushMsg.Length > 0) sb.Append("　设置下发已生效：").Append(pushMsg);

            TxtStatus.Text = sb.ToString();
            report = sb.ToString();

            ApplyPermissions();   // 角色 / 角色权限可能随包变了，按钮可用性要跟着刷新
            // ★ r115：随包通道带的是「显示 9 项 + 同步 5 项」（教师机轮询开关不随包）。显示类在教室机没有可看界面，
            //   但同步开关就在「信息管理」页上 —— 不重载同样要退出重登才看到，和独立下发是同一个坑。
            if (IsLoaded && ap.SettingsApplied) LoadInfoSettings();
            RefreshUpdateStatus();
        }
        catch (Exception ex)
        {
            ok = false;
            report = "检查更新出错：" + ex.Message;
            receipt.State = "failed";
            receipt.ReasonCode = UpdateReceiptService.ReasonCode(ex.Message);
            receipt.ReasonText = UpdateReceiptService.SafeReason(ex.Message);
            TxtStatus.Text = report;
        }
        finally
        {
            _updBusy = false;
            // 后台静默检查不发通知：没人看着，弹提示只会打扰上课
            if (!silent && report.Length > 0) AppEvents.RaiseQuickCheckUpdateDone(ok, report);

            // r146：统一写回执。手写 Times 不进这里 —— 所有 return 分支都走这一处。
            // ★ 写失败只留本地，绝不让它把「已经成功的更新」变成失败。
            //
            // ★ r160 血案：这一段以前是**同步**跑的，而它前面全是 await Task.Run（回来就在 UI 上下文），
            //   于是 finally 里的 UpdateReceiptService.Write（= 读自己旧回执拿 Seq + 写新回执，
            //   两次共享盘 I/O）直接压在 UI 线程上。数据源一断，SMB 每次超时 20~60 秒，
            //   而检查失败后 receipt.State=failed 让 due 恒为 true —— 表现就是
            //   「数据源连不上 → 每隔几分钟（检查周期）窗口未响应一分钟」，鼠标点哪都没反应。
            //   现在只把「读设置 / 生成回执字段」留在 UI（纯本地），两次网络 I/O 扔后台，
            //   并且单泵防重入：数据源持续不可达时最多一个后台写任务在等，不会越积越多。
            try
            {
                if (Store.EnablePersistence && System.Threading.Interlocked.CompareExchange(ref _receiptBusy, 1, 0) == 0)
                {
                    var stNow = Store.LoadSettings();
                    receipt.ActorId = BoardSyncService.EnsureActorId();
                    receipt.AppliedSha = stNow.LastAppliedSha ?? "";
                    receipt.AppliedSettingsRev = stNow.AppliedSettingsRev;
                    receipt.AppliedCalendarRev = stNow.AppliedCalendarRev;
                    receipt.LastSettingsPushId = stNow.LastSettingsPushId ?? "";
                    // v0.6 §5.3：回执带上本机绑定班级（权威键 BoardSyncClassKey + 显示名）；只在 UI 侧读本地设置
                    try
                    {
                        var bind = UpdateReceiptService.LocalBinding(stNow);
                        receipt.ClassKey = bind.Key;
                        receipt.ClassName = bind.Name.Length > 0 ? bind.Name : bind.Key;
                    }
                    catch { }

                    var rc = receipt;
                    bool quiet = silent;
                    var feed = src;
                    // 故意不等：界面不为了"报个到"等共享盘；_receiptBusy 保证同时只有一个在写
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            bool due = !quiet                        // 手动点检查：总是写
                                       || rc.State != "checked"      // 有实际落地 / 失败：总是写
                                       || ReceiptHeartbeatDue(feed, rc.ActorId);
                            if (due) UpdateReceiptService.Write(feed, rc);
                        }
                        catch { /* 写不出去就下一轮再试 */ }
                        finally { System.Threading.Interlocked.Exchange(ref _receiptBusy, 0); }
                    });
                }
            }
            catch { /* 数据源不可写时，回执写不出去是「不知道」，不是更新失败 */ }
        }
    }

    /// <summary>心跳节流：没有任何变化的最多每 30 分钟写一次，证明「这台机器还活着」。</summary>
    private static bool ReceiptHeartbeatDue(IFeedSource src, string actorId)
    {
        var last = UpdateReceiptService.LastWrittenAt(src, actorId);
        return !last.HasValue || (DateTime.Now - last.Value).TotalMinutes >= 30;
    }

    /// <summary>
    /// 发布：本机是"发布机"时，从 source 目录的 Excel 重新打包上传；
    /// 否则直接把本机当前数据打包上传（适合教师在自己电脑上临时发一次修正）。
    /// </summary>
    /// <summary>
    /// 「下发设置到教室机」：只把设置推到数据源的 manifest，不重下课表。
    /// <para>为什么单独一条通道：每次课表更新都随包覆盖设置，会把教室机现场调好的显示 / 同步开关冲掉；
    /// 而且发布机的数据源路径常常和教室机不同，随包下发会把教室机的更新通路改死。</para>
    /// </summary>
    private void BtnPushSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanPublish)
        {
            TxtStatus.Text = "只有管理员能下发设置。";
            return;
        }

        var st = Store.LoadSettings();
        var src = FeedSourceFactory.Create(st);
        if (src == null)
        {
            TxtStatus.Text = "还没配置数据源，无法下发设置。请先填写共享文件夹或 FTP 地址。";
            new UpdateSettingsWindow { Owner = this }.ShowDialog();
            RefreshUpdateStatus();
            SetupUpdateTimer();
            return;
        }

        var w = new SettingsPushWindow { Owner = this };
        w.ShowDialog();
        RefreshUpdateStatus();
    }

    /// <summary>
    /// r144：代次维护。不碰任何内容，只清本机记住的高水位，用于「下发了却没反应」的现场。
    /// <para>权限跟「自动更新设置」走（所有角色默认开）：教室机上的电教管理员没有数据管理权，
    /// 但最需要这个工具的就是他。</para>
    /// </summary>
    private void BtnResetRev_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new RevResetWindow { Owner = this };
            dlg.ShowDialog();
            if (!dlg.DidReset) return;

            string brief = dlg.Messages.Count == 0 ? "无改动" : string.Join("；", dlg.Messages.Take(2))
                + (dlg.Messages.Count > 2 ? $" 等 {dlg.Messages.Count} 项" : "");
            TxtStatus.Text = "已重置代次：" + brief;
            RefreshUpdateStatus();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "重置代次失败：" + ex.Message;
        }
    }

    /// <summary>r146：打开发布端的教室机更新回执面板（只读，不改任何数据）。</summary>
    private void BtnUpdateReceipts_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanPublish)
        {
            TxtStatus.Text = UserSession.DenyPublish;
            return;
        }
        try
        {
            new UpdateReceiptWindow { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打不开更新回执：" + ex.Message;
        }
    }

    private async void BtnPublishNow_Click(object sender, RoutedEventArgs e)
    {
        var st = Store.LoadSettings();
        var src = FeedSourceFactory.Create(st);
        if (src == null)
        {
            TxtStatus.Text = "还没配置数据源，无法发布。请先填写共享文件夹或 FTP 地址。";
            new UpdateSettingsWindow { Owner = this }.ShowDialog();
            RefreshUpdateStatus();
            SetupUpdateTimer();
            return;
        }

        bool fromSource = st.PublishEnabled && !string.IsNullOrWhiteSpace(st.PublishSourcePath);

        if (fromSource)
        {
            // 发布前预检：底表缺年级、临时表没带日期这类问题，必须在"传上去"之前摆到人面前
            // ★ r160：Scan 要遍历整个 source 目录并读 Excel —— 源在共享盘上、盘又不可达时
            //   这一步会卡几十秒。以前它直接跑在 UI 线程里（点「发布」后窗口未响应），现在放后台。
            BtnPublishNow.IsEnabled = false;
            TxtStatus.Text = "正在扫描源目录…";
            SourcePublisher.Precheck pre;
            try
            {
                pre = await Task.Run(() => SourcePublisher.Scan(st.PublishSourcePath));
            }
            catch (Exception ex)
            {
                // 源目录在半路上被拔掉 / 权限掉了：后台线程的异常别让它冒到 Dispatcher 上
                TxtStatus.Text = "扫描源目录失败：" + ex.Message;
                MessageBox.Show("扫描源目录失败：\n" + ex.Message, "发布数据包",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            finally
            {
                BtnPublishNow.IsEnabled = true;
            }

            if (!pre.Ok)
            {
                TxtStatus.Text = pre.Message;
                MessageBox.Show(pre.Message, "发布数据包", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string what =
                "将从 Excel 源目录重新打包：\n" + st.PublishSourcePath + "\n\n" +
                pre.Describe() + "\n\n" +
                "发布到：" + UpdateService.DescribeSource(st) + "\n\n" +
                "文件名含「临时」的，按 yyyy-MM-dd 前缀对齐到「所在周」（写周三也算本周）。\n" +
                "临时课表按整周快照处理：这些周内未标记 调/代 的格子会还原为底表原课程。\n" +
                "本次会携带设置白名单（显示 / 提醒 / 更新 / 同步开关）一起下发。\n" +
                "发布成功后，本机数据也会同步成这一版。\n\n" +
                "确定发布吗？";

            if (MessageBox.Show(what, "发布数据包", MessageBoxButton.OKCancel,
                    pre.HasRisk ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
        }
        else
        {
            string what =
                "将把本机当前的课表数据打包上传到：\n" + UpdateService.DescribeSource(st) +
                "\n\n（未开启「发布机模式」，所以不读 source 目录，直接用本机数据）\n\n确定发布吗？";

            if (MessageBox.Show(what, "发布数据包",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
        }

        if (fromSource)
        {
            // ★ r154：源目录可能在共享盘上，Directory.Exists 在不可达时会卡几十秒 —— 后台判
            bool srcOk = await Task.Run(() =>
            {
                try { return Directory.Exists(st.PublishSourcePath); } catch { return false; }
            });
            if (!srcOk)
            {
                TxtStatus.Text = "发布源目录不存在：" + st.PublishSourcePath;
                MessageBox.Show("发布源目录不存在：\n" + st.PublishSourcePath +
                    "\n\n请在「自动更新设置…」里指定存放 Excel 的目录。", "发布数据包",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        BtnPublishNow.IsEnabled = false;
        TxtStatus.Text = "正在打包并发布…";
        try
        {
            if (fromSource)
            {
                var r = await Task.Run(() => SourcePublisher.Publish(src, st.PublishSourcePath, Environment.MachineName));

                // ★ 明确告诉管理员本次设置随包下发到第几代，教室机按代次决定是否应用。
                //   SourcePublisher 在导出成功后已把自增代次落盘，这里读到的就是刚发布出去那份包的代次。
                int carriedRev = Store.LoadSettings().SettingsPublishRev;

                TxtStatus.Text = (r.Skipped ? "数据源上已是最新，未重复上传。" : "") + r.Message
                    + (r.Ok
                        ? (r.Skipped ? $"（观感设置沿用已发布包，代次 {carriedRev}）"
                                     : $"（观感设置随包下发，代次 {carriedRev}；教室机更新到本包后生效）")
                          + " 提醒 / 数据源路径用「下发设置到教室机」单独下发。"
                        : "");

                // 本机同步成功后，界面上的课表 / 调代 / 教师表都得跟着变
                if (r.LocalApplied)
                {
                    var sch = Store.LoadSchedule();
                    if (sch != null) ApplyImportedSchedule(sch, "发布数据包同步", out _);
                    AppEvents.RaiseScheduleChanged();
                }

                // 摘要与"已应用"标记由 SourcePublisher 自己记（RecordReleased），
                // 这里只负责刷新界面和把问题摆出来。

                // 有坑就明确弹出来，别只塞进状态栏
                if (!r.Ok || r.Warnings.Count > 0 || !string.IsNullOrEmpty(r.LocalError))
                {
                    var box = new System.Text.StringBuilder();
                    box.AppendLine(r.Ok ? "发布完成，但有以下问题需要注意：" : "发布失败：");
                    box.AppendLine();
                    foreach (var w in r.Warnings) box.AppendLine("⚠ " + w + "\n");
                    if (!string.IsNullOrEmpty(r.LocalError)) box.AppendLine("⚠ " + r.LocalError);
                    MessageBox.Show(box.ToString().TrimEnd(), "发布数据包",
                        MessageBoxButton.OK, r.Ok ? MessageBoxImage.Warning : MessageBoxImage.Error);
                }
            }
            else
            {
                var (ok, msg) = await Task.Run(() => UpdateService.PublishCurrent(src, Environment.MachineName));
                // 同样带上设置代次，让"发布到数据源"这条路径也一眼看清设置下发到第几代。
                int rev2 = Store.LoadSettings().SettingsPublishRev;
                TxtStatus.Text = msg + (ok
                    ? $"（观感设置随包下发，代次 {rev2}；教室机更新到本包后生效）"
                      + " 提醒 / 数据源路径用「下发设置到教室机」单独下发。"
                    : "");
                if (!ok) MessageBox.Show(msg, "发布数据包", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            BtnPublishNow.IsEnabled = true;
            var st3 = Store.LoadSettings();
            st3.LastUpdateCheckInfo = TxtStatus.Text;
            Store.SaveSettings(st3);
            RefreshUpdateStatus();
        }
    }

    // ---------- 桌面最大化窗口自动隐藏 ----------
    private void ChkMaxHide_Click(object sender, RoutedEventArgs e)
    {
        var s = Store.LoadSettings();
        s.AutoHideOnMaxWindow = ChkMaxHide.IsChecked == true;
        Store.SaveSettings(s);
        CheckMaxWindow(force: true);
        TxtStatus.Text = s.AutoHideOnMaxWindow
            ? "已开启：桌面有窗口最大化时自动隐藏悬浮窗（恢复/关闭后自动重新显示）。"
            : "已关闭最大化窗口自动隐藏。";
    }

    // ---------- 单双周课程显示 ----------

    /// <summary>
    /// 「同时显示单双周」开关。默认关 = 只显示本周要上的那节。
    /// <para>改完立刻重画悬浮课表与桌面背景（走课表变化事件，两边共用一次刷新），
    /// 不用重启就能看出"少了一半灰字"。</para>
    /// </summary>
    private void ChkBothWeeks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.ShowAlternateWeekLessons = ChkBothWeeks.IsChecked == true;
            Store.SaveSettings(s);

            AppEvents.RaiseScheduleChanged();

            TxtStatus.Text = s.ShowAlternateWeekLessons
                ? "已改为同时显示单双周：同一格两门课都会列出来，不是本周的那节显示为灰色。"
                : "已改为只显示本周课程：单双周交替的格子只列本周要上的那节，看起来更简洁。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换单双周显示失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 触屏滚动方式：勾选 = 双指上下划滚动（默认，单指留给拖动换节）；
    /// 取消 = 交回系统做单指滚动（老一体机只报单点触摸时用，代价是手指拖不动课程卡）。
    /// <para>改完立刻生效：存盘 + 通知悬浮课表刷新，<c>ScheduleWindow.Refresh</c> 里会重设
    /// <c>ScrollViewer.PanningMode</c>，不用重启。</para>
    /// </summary>
    private void ChkTwoFinger_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.TwoFingerScroll = ChkTwoFinger.IsChecked == true;
            Store.SaveSettings(s);

            AppEvents.RaiseScheduleChanged();

            TxtStatus.Text = s.TwoFingerScroll
                ? "已启用双指滚动：按住卡片左列「第N节」可直接拖动换课（或按住 0.5 秒浮起再拖），快速划动或双指划动＝滚动课表。"
                : "已改为只认单指滚动：单指快速划动＝滚动课表，按住左列抓手或按住 0.5 秒再拖＝换课（不会响应第二根手指）。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换触屏滚动方式失败：" + ex.Message;
        }
    }

    // ---------- 触摸键盘自动弹出 ----------
    private void ChkTouchKb_Click(object sender, RoutedEventArgs e){
        if (LightModeService.IsManaged(nameof(AppSettings.TouchKeyboardAutoShow))) return;
        var s = Store.LoadSettings();
        s.TouchKeyboardAutoShow = ChkTouchKb.IsChecked == true;
        Store.SaveSettings(s);
        TouchInputBinder.RefreshSetting();

        if (s.TouchKeyboardAutoShow)
        {
            TxtStatus.Text = TouchKeyboard.IsAvailable
                ? "已开启：手指点输入框时会自动弹出触摸键盘。"
                : "已开启，但本机没有找到触摸键盘程序（TabTip / osk），可能需要在系统里启用触摸键盘。";
        }
        else
        {
            TouchKeyboard.Hide();
            TxtStatus.Text = "已关闭触摸键盘自动弹出（仍可从系统任务栏手动调出）。";
        }
    }

    /// <summary>手写悬浮球开关。球是常驻窗口，改完要立即生效，不能让用户重启才知道。</summary>
    private void ChkHandBall_Click(object sender, RoutedEventArgs e)
        => SetHandwritingBall(ChkHandBall.IsChecked == true);

    /// <summary>
    /// 设置手写悬浮球的显示状态（「显示设置」勾选与任务栏右键菜单共用一个入口）。
    /// <para>两边必须走同一段代码：勾选框、托盘勾选、球的可见性三者状态一旦分叉，
    /// 就会出现"菜单里打勾但屏幕上没球"这种谁也说不清的毛病。</para>
    /// </summary>
    private void SetHandwritingBall(bool on)
    {
        if (LightModeService.IsManaged(nameof(AppSettings.ShowHandwritingBall))) return;
        var s = Store.LoadSettings();
        s.ShowHandwritingBall = on;
        Store.SaveSettings(s);

        App.EnsureHandwritingBall();

        if (ChkHandBall != null) ChkHandBall.IsChecked = on;
        UpdateTrayMenuState();

        TxtStatus.Text = on
            ? (BackdropService.IsApplied()
                ? "手写悬浮球已开启，但当前是「桌面背景」模式，取消背景后才会显示在桌面上。"
                : "已显示手写悬浮球：点一下就能手写，按住可以拖到屏幕任意位置。")
            : "已隐藏手写悬浮球（编辑窗里的「✎ 手写输入」按钮仍然可用）。";
    }

    // ---------- r335/r337 课堂浮层：设置页回显 / 热键开关与改键 / 右下把手显示方式三态 ----------

    bool _syncOverlayUi;

    /// <summary>
    /// 把设置里的课堂浮层两项回显到显示设置页（打开设置页、把手右键改显示方式、改键后都调这里）。
    /// 热键状态分三种：已生效 / 已关闭 / 注册失败（原因取 <see cref="ClassroomOverlayHotkey.DiagError"/>）。
    /// </summary>
    internal void SyncOverlaySettingsUi()
    {
        _syncOverlayUi = true;
        try
        {
            var s = Store.LoadSettings();
            string spec = ClassroomOverlayHotkey.Normalize(s.ClassroomOverlayHotkey);
            if (spec.Length == 0) spec = ClassroomOverlayHotkey.DefaultSpec;

            if (ChkOverlayHotkey != null) ChkOverlayHotkey.IsChecked = s.ClassroomOverlayHotkeyEnabled;
            if (TxtOverlayHotkey != null) TxtOverlayHotkey.Text = spec;
            // r337：把手三态（老配置 ShowClassroomHandle 经 EffectiveMode 迁移）
            string hmode = ClassroomOverlayHandle.EffectiveMode(s);
            if (RbOverlayHandleAlways != null) RbOverlayHandleAlways.IsChecked = hmode == ClassroomOverlayHandle.ModeAlways;
            if (RbOverlayHandleExternal != null) RbOverlayHandleExternal.IsChecked = hmode == ClassroomOverlayHandle.ModeExternal;
            if (RbOverlayHandleOff != null) RbOverlayHandleOff.IsChecked = hmode == ClassroomOverlayHandle.ModeOff;
            if (TxtOverlayHotkeyState != null)
            {
                if (!s.ClassroomOverlayHotkeyEnabled)
                    TxtOverlayHotkeyState.Text = "已关闭（右下把手与悬浮课表「座位 / 成绩」仍可用）";
                else if (ClassroomOverlayHotkey.Registered && ClassroomOverlayHotkey.RegisteredSpec == spec)
                    TxtOverlayHotkeyState.Text = "已生效";
                else
                    TxtOverlayHotkeyState.Text = ClassroomOverlayHotkey.DiagError.Length > 0
                        ? ClassroomOverlayHotkey.DiagError : "未注册";
            }
            if (BtnOverlayHotkeyEdit != null) BtnOverlayHotkeyEdit.IsEnabled = s.ClassroomOverlayHotkeyEnabled;
        }
        catch { /* 回显失败不影响保存 */ }
        finally { _syncOverlayUi = false; }
    }

    /// <summary>显示设置 →「课堂浮层热键」开关：保存并立即注册 / 注销。</summary>
    private void ChkOverlayHotkey_Click(object sender, RoutedEventArgs e)
    {
        bool on = ChkOverlayHotkey.IsChecked == true;
        try
        {
            var s = Store.LoadSettings();
            s.ClassroomOverlayHotkeyEnabled = on;
            Store.SaveSettings(s);
        }
        catch { }
        ClassroomOverlayHotkey.Apply();
        SyncOverlaySettingsUi();

        TxtStatus.Text = !on
            ? "已关闭课堂浮层全局热键（右下把手与悬浮课表「座位 / 成绩」胶囊仍可用）。"
            : (ClassroomOverlayHotkey.Registered
                ? $"课堂浮层热键已开启：{ClassroomOverlayHotkey.RegisteredSpec}（再按或 Esc 收起）。"
                : "课堂浮层热键开启失败：" + ClassroomOverlayHotkey.DiagError);
    }

    /// <summary>显示设置 →「改键…」：弹捕获窗，校验冲突后落盘并重新注册。</summary>
    private void BtnOverlayHotkeyEdit_Click(object sender, RoutedEventArgs e)
    {
        string cur = ClassroomOverlayHotkey.Normalize(Store.LoadSettings().ClassroomOverlayHotkey);
        if (cur.Length == 0) cur = ClassroomOverlayHotkey.DefaultSpec;

        var dlg = new ClassroomOverlayHotkeyDialog(cur) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string norm = ClassroomOverlayHotkey.Normalize(dlg.ResultSpec);
        string err = ClassroomOverlayHotkey.ValidateSpec(dlg.ResultSpec);
        if (err.Length > 0)
        {
            TxtStatus.Text = "改键失败：" + err;
            return;
        }

        try
        {
            var s = Store.LoadSettings();
            s.ClassroomOverlayHotkey = norm;
            s.ClassroomOverlayHotkeyEnabled = true;
            Store.SaveSettings(s);
        }
        catch { }

        ClassroomOverlayHotkey.Apply();
        SyncOverlaySettingsUi();
        TxtStatus.Text = ClassroomOverlayHotkey.Registered
            ? $"课堂浮层热键已改为：{ClassroomOverlayHotkey.RegisteredSpec}。"
            : "已保存新热键，但注册失败：" + ClassroomOverlayHotkey.DiagError;
    }

    /// <summary>显示设置 →「右下『课堂』把手」三态单选：保存并立即按新模式显隐（与把手右键菜单同一个设置项）。</summary>
    private void OverlayHandleMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncOverlayUi) return;
        string mode = RbOverlayHandleAlways?.IsChecked == true ? ClassroomOverlayHandle.ModeAlways
            : RbOverlayHandleExternal?.IsChecked == true ? ClassroomOverlayHandle.ModeExternal
            : ClassroomOverlayHandle.ModeOff;
        try
        {
            var s = Store.LoadSettings();
            s.ClassroomHandleMode = mode;
            s.ShowClassroomHandle = mode != ClassroomOverlayHandle.ModeOff;   // 旧字段兼容同步
            Store.SaveSettings(s);
        }
        catch { }
        ClassroomOverlayHandle.Sync();
        SyncOverlaySettingsUi();

        TxtStatus.Text = mode switch
        {
            ClassroomOverlayHandle.ModeAlways => "已设为常驻显示：回到桌面也一直显示「考勤点评」把手，课堂浮层打开时自动让位。",
            ClassroomOverlayHandle.ModeExternal => "已设为仅在打开其它窗口（PPT / 课件等）时显示「考勤点评」把手。",
            _ => "已关闭右下「考勤点评」把手（仍可用 Ctrl+Alt+S 或悬浮课表「座位 / 成绩」呼出）。"
        };
    }

    private void CheckMaxWindow(bool force = false)    {
        try
        {
            bool enabled = Store.LoadSettings().AutoHideOnMaxWindow;
            bool active = enabled && WinDetect.IsMaximizedWindowPresent();
            if (!force && active == _maxActive) return;
            _maxActive = active;

            if (active)
            {
                // 临时隐藏，但不改变用户的“开关意图”
                _schWin?.Hide();
                _notifWin?.Hide();
            }
            else
            {
                if (_schOn) _schWin?.Show();
                if (_notOn) _notifWin?.Show();
            }
        }
        catch { }
    }

    // ---------- 通知 / 公告 ----------
    // ---------- 作业公示 ----------
    private static readonly string[] HwAnchors =
    {
        "TopLeft", "TopCenter", "TopRight",
        "MiddleLeft", "MiddleCenter", "MiddleRight",
        "BottomLeft", "BottomCenter", "BottomRight"
    };

    // ---------- 作业公示（预览 + 弹窗编辑） ----------
    /// <summary>刷新两张预览图：直接用桌面便签同一套渲染，所见即所得。</summary>
    private void ReloadHomework()
    {
        try
        {
            var board = Store.LoadHomework() ?? new HomeworkBoard();
            ImgHwPreview.Source = BackdropRenderer.RenderHomeworkPreview(board, 320, 380);
        }
        catch { }
        UpdateHwWpButton();
    }

    // ==================== 信息管理页 ====================
    // 发布作业 / 缺交 / 通知的入口、任教班级、同步设置都集中在这一个标签页；
    // 消息台账（BoardSyncWindow）只负责查看与裁决，不再堆设置输入框。

    /// <summary>本次发布信息的目标班级（勾选状态只存内存，避免下次启动悄悄发到多个班）。</summary>
    private readonly HashSet<string> _pickedInfoClasses = new(StringComparer.Ordinal);
    private bool _teachingGuard;

    private void InitInfoTab()
    {
        try
        {
            CbTeachingClass.ItemsSource = ClassNames;   // 与顶栏班级下拉共用同一份课表班级
            LoadInfoSettings();
        }
        catch (Exception ex)
        {
            TxtInfoStatus.Text = "信息管理页初始化失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 任教班级 = 账号里的任教班（含班主任班）+ 本机额外加的班。
    /// <para>★ r157：账号那一半是<b>只读派生</b>，绝不写回 <c>BoardSyncExtraClasses</c>：
    /// 换账号自动跟着变，办公室机器不会把离职老师的班越堆越多，退出登录即失效。</para>
    /// </summary>
    private List<string> TeachingClasses()
    {
        var list = new List<string>();
        foreach (var c in AccountTeachingClasses())
            if (!list.Contains(c, StringComparer.Ordinal)) list.Add(c);
        foreach (var c in LocalTeachingClasses())
            if (!list.Contains(c, StringComparer.Ordinal)) list.Add(c);
        return list;
    }

    /// <summary>账号里填的任教班级，且必须是真的导入了课表的班（否则发布时会指向一个不存在的教室）。</summary>
    private List<string> AccountTeachingClasses()
        => UserSession.SessionClassNames
            .Where(c => !string.IsNullOrWhiteSpace(c) && ClassNames.Contains(c))
            .ToList();

    /// <summary>本机自己在「信息管理」里加的班（老版本「额外订阅班级」字段，逗号 / 顿号 / 分号分隔）。</summary>
    private static List<string> LocalTeachingClasses()
    {
        string raw = Store.LoadSettings().BoardSyncExtraClasses ?? "";
        var list = new List<string>();
        foreach (var p in raw.Split(new[] { ',', '，', '、', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string c = p.Trim();
            if (c.Length > 0 && !list.Contains(c, StringComparer.Ordinal)) list.Add(c);
        }
        return list;
    }

    private static void SaveTeachingClasses(IEnumerable<string> list)
    {
        var s = Store.LoadSettings();
        s.BoardSyncExtraClasses = string.Join("、", list);
        Store.SaveSettings(s);
    }

    /// <summary>回显同步设置 + 重建任教班级 chips + 刷新发布权限。</summary>
    private void LoadInfoSettings()
    {
        var s = Store.LoadSettings();
        ChkInfoSyncEnabled.IsChecked = s.BoardSyncEnabled;
        ChkInfoIsClassroom.IsChecked = s.BoardSyncIsClassroom;
        ChkInfoPopup.IsChecked = s.BoardSyncPopupDuringBreak;
        ChkInfoFullScreen.IsChecked = s.BoardSyncFullScreenReminder;
        ChkInfoVoice.IsChecked = s.BoardSyncVoiceReminder;
        ChkInfoAutoApply.IsChecked = s.BoardSyncAutoApply;
        ChkInfoTeacherPolling.IsChecked = s.BoardSyncTeacherPolling;
        TxtInfoRoot.Text = s.BoardSyncRoot ?? "";
        TxtInfoPoll.Text = Math.Max(15, s.BoardSyncPollSeconds).ToString();
        TxtInfoKeepDays.Text = Math.Max(0, s.BoardSyncLedgerKeepDays).ToString();

        // r264 播报打断三件（含本机最近一次静音的审计回显）
        ChkVoiceBar.IsChecked = s.VoiceBarEnabled;
        ChkVoiceMute.IsChecked = s.VoiceMuteAllowsAll;
        TxtVoiceMuteMinutes.Text = Math.Max(0, s.VoiceMuteMinutes).ToString();
        TxtVoiceMuteAudit.Text = string.IsNullOrWhiteSpace(s.LastVoiceMuteAt)
            ? "本机最近一次静音：无"
            : $"本机最近一次静音：{s.LastVoiceMuteAt}　由 {s.LastVoiceMuteBy} 按下（只影响本机出声，不改任何内容）";

        var list = TeachingClasses();
        foreach (var dead in _pickedInfoClasses.Where(x => !list.Contains(x, StringComparer.Ordinal)).ToList())
            _pickedInfoClasses.Remove(dead);
        // 首次进入：优先勾上本机当前显示班级；只有一个任教班时直接勾上，
        // 省掉「点了发布才提示先勾选」这一步；多班时不自动全勾，避免一次误发到多个班。
        if (_pickedInfoClasses.Count == 0)
        {
            string own = (s.SelectedClass ?? "").Trim();
            if (own.Length > 0 && list.Contains(own, StringComparer.Ordinal)) _pickedInfoClasses.Add(own);
            else if (list.Count == 1) _pickedInfoClasses.Add(list[0]);
        }
        RebuildTeachingClassChips();
        TxtTeachingClassHint.Text = ClassNames.Count == 0
            ? "（未导入课表，暂无可选班级）"
            : "选中即加入列表；带「账号」标的是登录账号自带的任教班，换账号会自动跟着变";
        ApplyInfoPermissions();
        _stampInfo = Store.SettingsStamp;   // 记下本次装载对应的设置文件戳（切页时用来判断是否需要重载）
    }

    /// <summary>任教班级 → 一排可勾选、可移除的小标签。账号带来的班带「账号」标、不给删除按钮。</summary>
    private void RebuildTeachingClassChips()
    {
        TeachingClassChips.Children.Clear();
        var list = TeachingClasses();
        var fromAccount = AccountTeachingClasses();
        foreach (var c in list)
        {
            string cls = c;
            bool acct = fromAccount.Contains(cls, StringComparer.Ordinal);
            var chip = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEE, 0xF4, 0xFD)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC7, 0xDC, 0xF7)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10, 4, 6, 4), Margin = new Thickness(0, 0, 8, 8)
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = cls, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                IsChecked = _pickedInfoClasses.Contains(cls),
                ToolTip = "勾上 = 本次发布信息的目标班级（可单选、多选）"
            };
            cb.Checked += (_, _) => _pickedInfoClasses.Add(cls);
            cb.Unchecked += (_, _) => _pickedInfoClasses.Remove(cls);
            row.Children.Add(cb);
            if (acct)
            {
                // 账号带来的班：只读。换账号就跟着变，所以不给「×」——删了也会自己回来，
                // 那个按钮只会让人以为程序没听话。
                row.Children.Add(new TextBlock
                {
                    Text = "账号", FontSize = 11, Margin = new Thickness(8, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3)),
                    ToolTip = "来自登录账号的任教班级；要改请让管理员在「用户管理」里调整，或换账号"
                });
            }
            else
            {
                var rm = new Button
                {
                    Content = "×", Tag = cls, FontSize = 13, Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(8, 0, 0, 0),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderBrush = null, ToolTip = "从任教班级列表里移除"
                };
                rm.Click += RemoveTeachingClass_Click;
                row.Children.Add(rm);
            }
            chip.Child = row;
            TeachingClassChips.Children.Add(chip);
        }
        TxtTeachingClassEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>下拉选中一个班立即加入任教班级列表（不用再点「添加」）。</summary>
    private void CbTeachingClass_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_teachingGuard) return;
        if (CbTeachingClass.SelectedItem is not string cls || string.IsNullOrWhiteSpace(cls)) return;
        _teachingGuard = true;
        try
        {
            // ★ 只把「本机额外加的班」写盘：账号带来的那几班是派生出来的，写进去就等于把
            //   别人的班固化在这台机器上（共用机器一年后会堆满离职老师的班）。
            if (!TeachingClasses().Contains(cls, StringComparer.Ordinal))
            {
                var list = LocalTeachingClasses();
                list.Add(cls);
                SaveTeachingClasses(list);
                _pickedInfoClasses.Add(cls);   // 新加的班默认勾上，省一次点击
                RebuildTeachingClassChips();
                TxtInfoStatus.Text = "已增加任教班级「" + cls + "」，并勾为发布目标。";
            }
            CbTeachingClass.SelectedIndex = -1;
        }
        finally { _teachingGuard = false; }
    }

    private void RemoveTeachingClass_Click(object sender, RoutedEventArgs e)
    {
        string cls = (sender as Button)?.Tag as string ?? "";
        if (cls.Length == 0) return;
        var list = LocalTeachingClasses();   // 账号带来的班不在这里，删不了也不该删
        list.RemoveAll(c => string.Equals(c, cls, StringComparison.Ordinal));
        SaveTeachingClasses(list);
        _pickedInfoClasses.Remove(cls);
        RebuildTeachingClassChips();
        TxtInfoStatus.Text = "已从任教班级移除「" + cls + "」。";
    }

    /// <summary>发布权限只问 UserSession；电教管理员默认发不了，按钮直接禁灰并说明原因。</summary>
    private void ApplyInfoPermissions()
    {
        bool can = UserSession.CanPublishInfo;
        foreach (var b in new[] { BtnInfoPublish, BtnInfoPublishHw, BtnInfoPublishMs, BtnInfoPublishNotice })
        {
            if (b == null) continue;
            b.IsEnabled = can;
            b.ToolTip = can ? "把信息发给勾选的任教班级" : UserSession.DenyPublishInfo;
        }

        var s = Store.LoadSettings();
        bool configured = !(s.UpdateSourceKind ?? "Off").Equals("Off", StringComparison.OrdinalIgnoreCase)
                          || !string.IsNullOrWhiteSpace(s.BoardSyncRoot);
        if (!can)
        {
            TxtInfoHint.Text = "无法发布：" + UserSession.DenyPublishInfo;
            TxtInfoHint.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB0, 0x6A, 0x20));
        }
        else if (!s.BoardSyncEnabled)
        {
            TxtInfoHint.Text = "提示：同步还没启用。展开下面「同步设置（本机）」勾选「启用同步」并保存后才能发布信息。";
            TxtInfoHint.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x70, 0x85));
        }
        else if (!configured)
        {
            TxtInfoHint.Text = "⚠ 还没配置数据源：请在「同步设置」里填摆渡根目录，或到「数据管理 → 自动更新设置」配置共享目录 / FTP。";
            TxtInfoHint.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B));
        }
        else
        {
            TxtInfoHint.Text = "已就绪：勾选任教班级 → 点「发布信息」→ 教室机电教管理员确认后应用；回执可在「消息台账 / 回执」里核对。";
            TxtInfoHint.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x66, 0x3C));
        }
    }

    private void BtnInfoPublish_Click(object sender, RoutedEventArgs e) => OpenInfoPublish(null);

    private void BtnInfoPublishType_Click(object sender, RoutedEventArgs e)
    {
        string tag = (sender as Button)?.Tag as string ?? "";
        string entity = tag switch
        {
            "ms" => BoardSyncConsts.EntityMissing,
            "duty" => BoardSyncConsts.EntityDuty,
            "notice" => BoardSyncConsts.EntityNotice,
            _ => BoardSyncConsts.EntityHomework
        };
        OpenInfoPublish(entity);
    }

    /// <summary>先选班级、再弹信息发布页面；多班时每个班各发一条。</summary>
    private void OpenInfoPublish(string? entity)
    {
        if (!UserSession.CanPublishInfo) { TxtInfoStatus.Text = UserSession.DenyPublishInfo; return; }

        var picked = TeachingClasses().Where(c => _pickedInfoClasses.Contains(c)).ToList();
        if (picked.Count == 0)
        {
            TxtInfoStatus.Text = "请先在「我的任教班级」里勾选要发布的班级（可单选、多选）。";
            return;
        }
        if (!Store.LoadSettings().BoardSyncEnabled)
        {
            TxtInfoStatus.Text = "同步还没启用：请展开「③ 同步设置」勾选「启用同步」并保存后重试。";
            return;
        }
        PublishFor(picked, entity);
    }

    /// <summary>
    /// 弹「新建班级内容变更单」并逐条发出，结果写状态栏。
    /// <para>信息管理页与悬浮课表「📤 发布」快捷按钮共用这一条链，避免两处发送逻辑各写一遍。</para>
    /// </summary>
    private async void PublishFor(List<string> picked, string? entity)
        => await PublishForAsync(picked, entity);

    /// <summary>
    /// 发布链本体。返回「是否至少成功发出一条」——
    /// 工作台发完值日要据此决定要不要清现场缓存、立刻刷新卡片。
    /// </summary>
    private async Task<bool> PublishForAsync(List<string> picked, string? entity, string? presetDay = null)
    {
        try
        {
            var w = new BoardSendWindow(picked, entity, presetDay);
            // 主窗口最小化到托盘时不要挂 Owner：CenterOwner 会把弹窗排到屏幕外 / 被别的窗口盖住
            if (IsVisible) w.Owner = this;
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            if (w.ShowDialog() != true || w.Results.Count == 0) return false;

            // ★ 写共享盘放后台（r154）：盘断了只会让"发布"这一步慢，控制面板照旧能点
            TxtStatus.Text = "正在发布…（界面不卡，写完自动更新）";
            var results = await Task.Run(() =>
            {
                var list = new List<(bool Ok, string Message)>();
                foreach (var o in w.Results)
                {
                    var r = BoardSyncService.Send(o);
                    list.Add((r.Ok, r.Message));
                }
                return list;
            });

            int ok = results.Count(r => r.Ok);
            var errs = results.Where(r => !r.Ok).Select(r => r.Message).ToList();
            string msg = ok > 0
                ? $"✔ 已发布 {ok} 条信息，等待教室机确认。"
                  + (errs.Count > 0 ? "失败 " + errs.Count + " 条：" + string.Join("；", errs) : "")
                : "❌ " + string.Join("；", errs);
            TxtStatus.Text = msg;
            if (TxtInfoStatus != null) TxtInfoStatus.Text = msg;
            // 教师机定时轮询可能被下发关掉：发布成功当场补拉一次回执，
            // 否则「已发布」之后状态一直不动，老师会以为消息丢了。
            if (ok > 0) BoardSyncNotifier.CheckNow();
            return ok > 0;
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "发布失败：" + ex.Message;
            if (TxtInfoStatus != null) TxtInfoStatus.Text = "发布失败：" + ex.Message;
            return false;
        }
    }

    private async void BtnInfoPull_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnInfoPull.IsEnabled = false;
            TxtInfoStatus.Text = "正在检查共享目录…（界面不卡，检查完自动更新）";
            // 列目录 + 读文件是网络 I/O：放后台，绝不让界面跟着等共享盘
            var (report, err) = await Task.Run(() =>
            {
                var r = BoardSyncService.Pull(BoardSyncService.SubscribedClasses());
                return (r.Report, BoardSyncService.LastError);
            });
            TxtInfoStatus.Text = report + (err == null ? "" : "；" + err);
        }
        catch (Exception ex) { TxtInfoStatus.Text = "检查失败：" + ex.Message; }
        finally { BtnInfoPull.IsEnabled = true; }
    }

    private async void BtnInfoSnapshot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string cls = CurrentDisplayClass();
            BtnInfoSnapshot.IsEnabled = false;
            TxtInfoStatus.Text = "正在读取教室机内容…";
            var (snap, msg) = await Task.Run(() => BoardSyncService.LoadRemoteSnapshot(cls));
            TxtInfoStatus.Text = msg;
            if (snap == null) return;
            new BoardSnapshotViewWindow(snap) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { TxtInfoStatus.Text = "读取教室机内容失败：" + ex.Message; }
        finally { BtnInfoSnapshot.IsEnabled = true; }
    }

    /// <summary>消息台账 / 回执：非模态，不禁用其它顶层窗。</summary>
    private void BtnInfoLedger_Click(object sender, RoutedEventArgs e)
    {
        try { new BoardSyncWindow { Owner = this }.Show(); }
        catch (Exception ex) { TxtInfoStatus.Text = "打不开消息台账：" + ex.Message; }
    }

    private async void BtnInfoSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = Store.LoadSettings();
            s.BoardSyncEnabled = ChkInfoSyncEnabled.IsChecked == true;
            s.BoardSyncIsClassroom = ChkInfoIsClassroom.IsChecked == true;
            s.BoardSyncPopupDuringBreak = ChkInfoPopup.IsChecked == true;
            s.BoardSyncFullScreenReminder = ChkInfoFullScreen.IsChecked == true;
            s.BoardSyncVoiceReminder = ChkInfoVoice.IsChecked == true;
            s.BoardSyncAutoApply = ChkInfoAutoApply.IsChecked == true;
            s.BoardSyncTeacherPolling = ChkInfoTeacherPolling.IsChecked == true;
            s.BoardSyncRoot = (TxtInfoRoot.Text ?? "").Trim();
            s.BoardSyncPollSeconds = int.TryParse((TxtInfoPoll.Text ?? "").Trim(), out var n)
                ? Math.Max(15, Math.Min(600, n)) : 60;
            TxtInfoPoll.Text = s.BoardSyncPollSeconds.ToString();

            // 台账保留天数：0 = 全部显示；上限一年，避免手滑填成 99999
            s.BoardSyncLedgerKeepDays = int.TryParse((TxtInfoKeepDays.Text ?? "").Trim(), out var keepDays)
                ? Math.Clamp(keepDays, 0, 365) : 7;
            TxtInfoKeepDays.Text = s.BoardSyncLedgerKeepDays.ToString();

            // r264 播报打断：静音时长 0 = 到下课；上限 720 分钟（12 小时），别让人填出个「静音三天」
            s.VoiceBarEnabled = ChkVoiceBar.IsChecked == true;
            s.VoiceMuteAllowsAll = ChkVoiceMute.IsChecked == true;
            s.VoiceMuteMinutes = int.TryParse((TxtVoiceMuteMinutes.Text ?? "").Trim(), out var muteMin)
                ? Math.Clamp(muteMin, 0, 720) : 0;
            TxtVoiceMuteMinutes.Text = s.VoiceMuteMinutes.ToString();

            Store.SaveSettings(s);
            BoardSyncNotifier.RefreshInterval();

            // 关掉播报条要立刻收回 —— 不能等下一次播报才生效（那正好是「关不掉」的观感）
            if (!s.VoiceBarEnabled) VoiceBar.Close();

            // 发布快照 / 连通性测试都要碰共享盘：后台做，按钮置灰防连点，界面照旧能操作
            BtnInfoSaveSettings.IsEnabled = false;
            TxtInfoStatus.Text = "设置已保存，正在检查数据源…";
            bool classroom = s.BoardSyncIsClassroom && s.BoardSyncEnabled;
            var (ok, msg) = await Task.Run(() => classroom
                ? BoardSyncService.PublishSnapshot(force: true)
                : BoardSyncService.Test());
            TxtInfoStatus.Text = ok ? "设置已保存。" + msg : "设置已保存，但" + msg;
            ApplyInfoPermissions();
        }
        catch (Exception ex) { TxtInfoStatus.Text = "保存设置失败：" + ex.Message; }
        finally { BtnInfoSaveSettings.IsEnabled = true; }
    }

    /// <summary>「＋ 添加 / 编辑作业公示」：内容、文字格式、主题风格都在弹窗里完成。</summary>
    private void BtnEditHw_Click(object sender, RoutedEventArgs e) => EditHomeworkLocal();

    /// <summary>
    /// 编辑本班作业公示：内容页按钮与教室机工作台「作业公示」卡头「编辑 ›」共用这一条路径。
    /// <para>★ 保存成功才刷新大屏 / 壁纸；失败只提示，不把老师的改动吞掉。</para>
    /// </summary>
    private void EditHomeworkLocal()
    {
        // 按钮虽然会被禁灰，但快捷键 / 自动化仍可能触发，这里再兜一次
        string showClass = CurrentDisplayClass();
        if (!BoardSyncService.CanEditLocalBoard(showClass))
        {
            TxtStatus.Text = UserSession.DenyEditBoard(showClass);
            return;
        }
        try
        {
            var cur = Store.LoadHomework() ?? new HomeworkBoard();
            // ★ 只数可见条目：全是墓碑时仍应给一行空行，别把「已删光」误判成「有内容」
            if (cur.LiveCount == 0) cur.Items.Add(new HomeworkItem());   // 首次打开先给一行空行，填完直接确定

            var dlg = new HomeworkEditWindow(cur);
            if (dlg.ShowDialog() != true) return;

            var saved = dlg.BuildBoard();
            Store.SaveHomework(saved);
            string? writeErr = Store.LastWriteError;
            if (writeErr != null)
            {
                TxtStatus.Text = "⚠ 作业公示没有保存：" + writeErr + "（改动只在内存里，请检查账号与磁盘权限后重试）";
                return;
            }

            // ★ 不在保存链里同步重绘壁纸：BackdropService 已订阅 HomeworkChanged 走 1.2s 防抖，
            //   否则每次点确定都要等整图渲染 + PNG 编码 + 设壁纸（一体机上约 1~2 秒）。
            ReloadHomework();
            AppEvents.RaiseHomeworkChanged();
            AppEvents.RaiseBackdropChanged();
            TxtStatus.Text = "作业公示已保存（共 " + saved.LiveCount + " 科）";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打开作业编辑失败：" + ex.Message;
        }
    }

    /// <summary>同步「作业公示 → 桌面背景」按钮状态。</summary>
    private void UpdateHwWpButton()
    {
        if (BtnHwWp == null) return;
        bool on = (Store.LoadSettings().Backdrop ?? new BackdropSettings()).ShowHomework;
        BtnHwWp.Content = on ? "作业→桌面背景：开" : "作业→桌面背景：关";
        BtnHwWp.Background = on
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3))
            : System.Windows.Media.Brushes.White;
        BtnHwWp.Foreground = on ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Black;
    }

    private void BtnHwWp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BackdropService.ToggleHomework(out string msg);
            TxtStatus.Text = msg;
            UpdateHwWpButton();
            UpdateTrayMenuState();
            AppEvents.RaiseBackdropChanged();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换作业桌面背景失败：" + ex.Message;
        }
    }

    // ---------- 快捷键 ----------
    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // r249：贴桌面编辑态下 Esc = 沉回去（不是解锁）。Ctrl+Alt+E/D 是全局热键，
        // 穿透态收不到本地 KeyDown，由 DeskPinService.RegisterHotKey 处理。
        if (e.Key == Key.Escape && _deskPin?.IsEditing == true)
        {
            _deskPin.LeaveEdit();
            e.Handled = true;
        }
        // Ctrl+M：人工打断当前播报（M = mute）；所有登录方式都响应，和悬浮按钮 / 托盘同口径
        // r264：Ctrl+Shift+M 是「静音到下课」。贴桌面 / 无焦点时这两个键由全局热键
        //       VoiceHotkey 接（窗口级 KeyDown 收不到），这里只是热键没注册上时的本地兜底。
        else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.M)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) MuteVoiceNow();
            else StopVoiceNow();
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.L)
        {
            ToggleLock();
            e.Handled = true;
        }
        else if (e.Key == Key.F11)
        {
            // 贴桌面和全屏展示是互斥的两种"占屏"形态：先退贴桌面，再切全屏，
            // 免得老师按了 F11 全屏却被置底钩子压在课件下面。
            if (_deskPin?.IsActive == true) StopDeskPin();
            SetFullscreen(!_isFull);
            e.Handled = true;
        }
        else if (e.Key == Key.F1)
        {
            // 帮助：落在当前页对应的主题上（找不到就回首页）
            HelpWindow.ShowHelp(this, HelpTopicForCurrentTab());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_locked)
            {
                ToggleLock();
                e.Handled = true;
            }
            else if (_isFull)
            {
                SetFullscreen(false);
                e.Handled = true;
            }
        }
    }
}
