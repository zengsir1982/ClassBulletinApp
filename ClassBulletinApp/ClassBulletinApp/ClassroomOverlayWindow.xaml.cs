using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Models;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontWeights = System.Windows.FontWeights;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBlock = System.Windows.Controls.TextBlock;
using Thickness = System.Windows.Thickness;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace ClassBulletinApp;

/// <summary>
/// r335 课堂浮层外壳：90% 圆角、置顶、盖在 PPT 上；顶栏「班级 · 节次 / 四段 / 记录人 / ← 返回课件」；
/// 内容宿主复用主窗的 <see cref="SeatPage"/>（座位表 / 考勤 / 点评）与 <see cref="GradesPage"/>（成绩中心）。
/// <para><b>为什么自持页面实例</b>：主窗那两个页面是把同一个 <c>UserControl</c> 直接塞进侧栏宿主，
/// 搬来搬去会触发 Loaded 重入、状态也难保；浮层自己建实例、隐藏不销毁，进出时各调一次 OnEntered / OnLeaving。
/// 两边靠磁盘数据一致（本机单用户），失败/旧数据由「进入即重载」兜底。</para>
/// <para><b>Esc</b>：在窗口 PreviewKeyDown 统一接（子控件里按 Esc 也会先到窗口）。</para>
/// <para><b>还焦点</b>：打开前记下前台窗口句柄，收起时 SetForegroundWindow 还回去（失败静默）。</para>
/// </summary>
public partial class ClassroomOverlayWindow : Window
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x1B, 0x28, 0x36));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x66, 0x70, 0x85));
    static readonly SolidColorBrush SelBorder = new(Color.FromRgb(0xDC, 0xE3, 0xED));
    static readonly SolidColorBrush PrimaryDark = new(Color.FromRgb(0x14, 0x3A, 0x7A));

    readonly Dictionary<string, Button> _seg = new(StringComparer.Ordinal);
    readonly List<Border> _resizeZones = new();
    SeatPage? _seat;
    GradesPage? _grades;
    string _tab = ClassroomOverlayService.TabAttendance;
    IntPtr _prevForeground;
    bool _allowClose;
    // r346：全屏 / 90% 占位与拖边缩放（取消全屏回到进入全屏前的矩形，默认即 90% 居中）
    bool _fullScreen;
    Rect _normalBounds;

    public ClassroomOverlayWindow()
    {
        InitializeComponent();
        BuildSegments();
        BuildResizeZones();
        _normalBounds = new Rect(0, 0, Width, Height);
        // 主窗关 / 应用退出时直接关掉，不拦
        Application.Current!.SessionEnding += (_, _) => _allowClose = true;
    }

    /// <summary>r346：诊断：当前是否全屏态。</summary>
    internal bool DiagFullScreen => _fullScreen;

    /// <summary>r346：诊断：当前窗口矩形（DIP）。</summary>
    internal Rect DiagBounds => CurrentBounds;

    /// <summary>r346：诊断：全屏按钮文案。</summary>
    internal string DiagFullBtnText => BtnFullScreen.Content as string ?? "";

    /// <summary>r346：诊断：四边四角 8 个拖拽热区是否已挂好。</summary>
    internal bool DiagResizeZonesReady => _resizeZones.Count == 8;

    Rect CurrentBounds => new(Left, Top,
        ActualWidth > 0 ? ActualWidth : Width,
        ActualHeight > 0 ? ActualHeight : Height);

    /// <summary>当前停留的页签：seat / attendance / review / grades。</summary>
    internal string CurrentTab => _tab;

    /// <summary>诊断：座位页是否处于嵌入态（页头已被外壳接管）。</summary>
    internal bool DiagSeatHosted => _seat?.OverlayHosted == true;

    /// <summary>诊断：当前宿主里是不是成绩页。</summary>
    internal bool DiagGradesHosted => BodyHost.Content is GradesPage;

    /// <summary>诊断：内部座位页实例（断言嵌入态 / 模式用）。</summary>
    internal SeatPage? DiagSeatPage => _seat;

    /// <summary>诊断：内部成绩页实例。</summary>
    internal GradesPage? DiagGradesPage => _grades;

    /// <summary>r336：顶栏某一段当前是否显示（学生 / 游客的成绩段应被隐藏）。</summary>
    internal bool DiagSegmentVisible(string tab)
        => _seg.TryGetValue(tab, out var b) && b.Visibility == Visibility.Visible;

    /// <summary>r336：本机当前身份能不能看成绩段 —— 与胶囊 / 主窗 / 浮层入口共用同一处判定。</summary>
    static bool GradesAllowed() => QuickActionCatalog.IsAllowed(QuickActionCatalog.GradesPage);

    /// <summary>r340：按当前页决定顶栏右侧与底坞左右两侧的显隐（成绩态只留返回课件）。</summary>
    void ApplyOverlayChrome()
    {
        bool isGrades = _tab == ClassroomOverlayService.TabGrades;
        SegHostBox.Visibility = isGrades ? Visibility.Collapsed : Visibility.Visible;
        OverlayActionsHost.Visibility = isGrades ? Visibility.Collapsed : Visibility.Visible;
        BtnRecorder.Visibility = !isGrades ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>诊断：底坞两键是否在左下、记录人/返回是否在右下。</summary>
    internal bool DiagChromeLayoutOk
        => SegHostBox.Parent is Grid g && g.RowDefinitions.Count == 0
           && Grid.GetColumn(SegHostBox) == 0 && Grid.GetColumn(OverlayActionsHost) == 1
           && Grid.GetColumn(BtnRecorder.Parent as UIElement ?? BtnRecorder) == 2;

    /// <summary>诊断：顶栏右侧统计与操作文案（按钮 + 文本）。</summary>
    internal string DiagTopRightText
    {
        get
        {
            string s = "";
            void Walk(DependencyObject d)
            {
                if (d is TextBlock tb) s += tb.Text;
                if (d is Button b) s += b.Content is string bs ? bs : "";
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            Walk(TopRightHost);
            return s;
        }
    }

    /// <summary>诊断：顶栏右侧按钮文案列表。</summary>
    internal List<string> DiagTopRightButtons
    {
        get
        {
            var list = new List<string>();
            void Walk(DependencyObject d)
            {
                if (d is Button b && b.Content is string s && s.Length > 0) list.Add(s);
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            Walk(TopRightHost);
            return list;
        }
    }

    /// <summary>诊断：底坞中间操作按钮文案列表。</summary>
    internal List<string> DiagBottomActions
    {
        get
        {
            var list = new List<string>();
            void Walk(DependencyObject d)
            {
                if (d is Button b && b.Content is string s && s.Length > 0) list.Add(s);
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            Walk(OverlayActionsHost);
            return list;
        }
    }

    /// <summary>诊断 / 截图：切到点评段并显示右侧「个人榜」页签。</summary>
    internal void DiagSelectStudentBoard()
    {
        try
        {
            if (_tab != ClassroomOverlayService.TabReview) SelectTab(ClassroomOverlayService.TabReview);
            _seat?.DiagSetReviewTab("students");
        }
        catch { }
    }

    /// <summary>诊断：--shot overlayreview 用 —— 造 3 名「随机抽中」的点评批次，让点评页有内容可看。</summary>
    internal void DiagPrepareReviewShot()
    {
        try
        {
            if (_seat == null) return;
            _seat.DiagEnterReview("cards");   // r338：确保右栏停在点评卡片（左区与页签解耦后截图要看到本批高亮 + 卡片）
            var ids = _seat.DiagFirstOccupiedSeats.Take(3).Select(_seat.DiagStudentIdOf).Where(x => x.Length > 0).ToList();
            if (ids.Count >= 3)
            {
                _seat.DiagStartDrawAnimation(ids[0], ids[1], ids[2]);
                _seat.DiagFinishDrawAnimation();
            }
        }
        catch { }
    }

    /// <summary>诊断：把窗口摆到屏幕外再打开（--ui-check 用，不遮住用户正在看的窗口）。</summary>
    internal void DiagOpen(string tab)
    {
        _allowClose = true;      // 诊断不拦关闭
        WindowStartupLocation = WindowStartupLocation.Manual;
        _fullScreen = false;
        ApplyFullScreenChrome(false);
        Left = -4000; Top = -4000; Width = 1280; Height = 720;
        _normalBounds = new Rect(-4000, -4000, 1280, 720);
        SelectTab(tab);
        Show();
        UpdateLayout();
    }

    /// <summary>诊断 / --shot：只把页签装好、不自己定位（由截图管线决定位置与尺寸）。</summary>
    internal void PrepareShot(string tab)
    {
        _allowClose = true;
        SelectTab(tab);
    }

    /// <summary>立刻销毁（诊断 / 退出用），不触发还焦点与关闭拦截。</summary>
    internal void ForceClose()
    {
        _allowClose = true;
        try { Close(); } catch { }
    }

    // =====================================================================
    // r346：全屏 / 取消全屏 + 四边四角拖拽改大小
    // =====================================================================

    void BtnFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    internal void DiagToggleFullScreen() => ToggleFullScreen();

    /// <summary>诊断：模拟拖边缩放（与鼠标拖拽同一套几何：<see cref="ClassroomOverlayLayout.ResizeBounds"/>）。</summary>
    internal void DiagResizeBy(int flags, double dx, double dy)
    {
        if (_fullScreen) return;
        var b = CurrentBounds;
        var nb = ClassroomOverlayLayout.ResizeBounds(b, flags, dx, dy, WorkAreaOfThis());
        Left = nb.X; Top = nb.Y; Width = nb.Width; Height = nb.Height;
        _normalBounds = nb;
    }

    Rect WorkAreaOfThis() => ClassroomOverlayLayout.WorkAreaDipOf(new WindowInteropHelper(this).Handle);

    void ToggleFullScreen()
    {
        if (_fullScreen) ExitFullScreen();
        else EnterFullScreen();
    }

    void EnterFullScreen()
    {
        if (_fullScreen) return;
        var scr = ClassroomOverlayLayout.ScreenBoundsDipOf(new WindowInteropHelper(this).Handle);
        _normalBounds = CurrentBounds;
        _fullScreen = true;
        ApplyFullScreenChrome(true);
        if (ClassroomOverlayHandle.DiagnosticOff)
        {
            // 诊断时仍留在屏幕外，只改尺寸（避免 --ui-check 期间真全屏闪一下）
            Width = scr.Width; Height = scr.Height;
            Left = -3200; Top = -3000;
        }
        else
        {
            Left = scr.X; Top = scr.Y; Width = scr.Width; Height = scr.Height;
        }
    }

    void ExitFullScreen()
    {
        if (!_fullScreen) return;
        _fullScreen = false;
        ApplyFullScreenChrome(false);
        var wa = WorkAreaOfThis();
        var r = ClassroomOverlayLayout.ClampToWorkArea(_normalBounds, wa);
        if (ClassroomOverlayHandle.DiagnosticOff && Left <= -1000)
        {
            Width = r.Width; Height = r.Height;
            Left = -3200; Top = -3000;
        }
        else
        {
            Left = r.X; Top = r.Y; Width = r.Width; Height = r.Height;
        }
    }

    /// <summary>全屏态：去掉 14px 透明边与外圆角（铺满整屏）、停用拖边热区；恢复时还原并更新按钮文案。</summary>
    void ApplyFullScreenChrome(bool on)
    {
        Card.Margin = on ? new Thickness(0) : new Thickness(14);
        Card.CornerRadius = on ? new CornerRadius(0) : new CornerRadius(16);
        TopBar.CornerRadius = on ? new CornerRadius(0) : new CornerRadius(15, 15, 0, 0);
        BottomBar.CornerRadius = on ? new CornerRadius(0) : new CornerRadius(0, 0, 15, 15);
        foreach (var z in _resizeZones) z.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        BtnFullScreen.Content = on ? "⤢ 取消全屏" : "⛶ 全屏";
        BtnFullScreen.ToolTip = on
            ? "取消全屏：回到全屏前的窗口大小（默认 90% 居中占位）"
            : "全屏：铺满整块屏幕（再点一下取消全屏，回到 90% 占位）";
    }

    void BuildResizeZones()
    {
        _resizeZones.Clear();
        AddResizeZone(1, HorizontalAlignment.Left, VerticalAlignment.Stretch, 9, double.NaN, Cursors.SizeWE, new Thickness(0, 18, 0, 18));
        AddResizeZone(2, HorizontalAlignment.Right, VerticalAlignment.Stretch, 9, double.NaN, Cursors.SizeWE, new Thickness(0, 18, 0, 18));
        AddResizeZone(4, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 9, Cursors.SizeNS, new Thickness(18, 0, 18, 0));
        AddResizeZone(8, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 9, Cursors.SizeNS, new Thickness(18, 0, 18, 0));
        AddResizeZone(5, HorizontalAlignment.Left, VerticalAlignment.Top, 18, 18, Cursors.SizeNWSE, new Thickness(0));
        AddResizeZone(6, HorizontalAlignment.Right, VerticalAlignment.Top, 18, 18, Cursors.SizeNESW, new Thickness(0));
        AddResizeZone(9, HorizontalAlignment.Left, VerticalAlignment.Bottom, 18, 18, Cursors.SizeNESW, new Thickness(0));
        AddResizeZone(10, HorizontalAlignment.Right, VerticalAlignment.Bottom, 18, 18, Cursors.SizeNWSE, new Thickness(0));
    }

    void AddResizeZone(int flags, HorizontalAlignment ha, VerticalAlignment va, double w, double h, System.Windows.Input.Cursor cur, Thickness margin)
    {
        var zone = new Border
        {
            Width = w, Height = h, Background = Brushes.Transparent, Cursor = cur,
            HorizontalAlignment = ha, VerticalAlignment = va, Margin = margin
        };
        _resizeZones.Add(zone);
        RootGrid.Children.Add(zone);
        System.Windows.Point? start = null;
        double bL = 0, bT = 0, bW = 0, bH = 0;
        System.Windows.Point ScreenPos(MouseEventArgs e)
        {
            var p = PointToScreen(e.GetPosition(this));
            var dpi = VisualTreeHelper.GetDpi(this);
            return new System.Windows.Point(p.X / dpi.DpiScaleX, p.Y / dpi.DpiScaleY);
        }
        zone.MouseLeftButtonDown += (_, e) =>
        {
            if (_fullScreen) return;
            start = ScreenPos(e); bL = Left; bT = Top; bW = ActualWidth; bH = ActualHeight;
            zone.CaptureMouse(); e.Handled = true;
        };
        zone.MouseMove += (_, e) =>
        {
            if (start == null) return;
            var p = ScreenPos(e);
            var nb = ClassroomOverlayLayout.ResizeBounds(new Rect(bL, bT, bW, bH), flags, p.X - start.Value.X, p.Y - start.Value.Y, WorkAreaOfThis());
            Left = nb.X; Top = nb.Y; Width = nb.Width; Height = nb.Height;
        };
        zone.MouseLeftButtonUp += (_, e) =>
        {
            if (start == null) return;
            start = null; zone.ReleaseMouseCapture(); e.Handled = true;
            _normalBounds = CurrentBounds;
        };
        zone.LostMouseCapture += (_, _) => { if (start != null) { start = null; _normalBounds = CurrentBounds; } };
    }

    // =====================================================================
    // 打开 / 切换 / 收起
    // =====================================================================

    /// <summary>由 <see cref="ClassroomOverlayService"/> 调用：定位到课件所在屏、装入页签、显示并激活。</summary>
    internal string OpenOn(string tab)
    {
        try
        {
            bool wasHidden = !IsVisible;
            if (wasHidden) _prevForeground = GetForegroundWindow();

            // 课件所在屏（前台窗口那块）；前台是桌面 / 自己时退回主屏
            IntPtr screenRef = _prevForeground;
            var kind = ClassroomOverlayHandle.ClassifyForeground(screenRef);
            if (kind != OverlayForegroundKind.External) screenRef = IntPtr.Zero;

            WindowStartupLocation = WindowStartupLocation.Manual;
            if (wasHidden)
            {
                // r346：每次新呼出回到 90% 居中（非全屏）；已开着切段时保留用户拖出的矩形 / 全屏态
                var wa = ClassroomOverlayLayout.WorkAreaDipOf(screenRef);
                var r = ClassroomOverlayLayout.ComputeBounds(wa);
                _fullScreen = false;
                _normalBounds = r;
                ApplyFullScreenChrome(false);
                Left = r.X; Top = r.Y; Width = r.Width; Height = r.Height;
                // 诊断（--ui-check）时摆到屏幕外跑：断言看的是状态，不该在用户眼前闪一下置顶浮层
                if (ClassroomOverlayHandle.DiagnosticOff) { Left = -3200; Top = -3000; }
            }

            SelectTab(tab);

            if (!IsVisible) Show();
            Activate();
            try { Focus(); } catch { }
            return "";
        }
        catch (Exception ex)
        {
            return "打开课堂浮层失败：" + ex.Message;
        }
    }

    /// <summary>切到某一段（不显示 / 定位窗口，只换宿主内容与顶栏）。</summary>
    internal void SelectTab(string tab)
    {
        string t = (tab ?? "").Trim().ToLowerInvariant();
        // r340：浮层两键只切考勤 / 点评；旧「座位表」分段并入考勤；成绩仅从悬浮课表胶囊进入
        if (t == ClassroomOverlayService.TabSeat) t = ClassroomOverlayService.TabAttendance;
        if (t != ClassroomOverlayService.TabGrades && t != ClassroomOverlayService.TabAttendance
            && t != ClassroomOverlayService.TabReview)
            t = ClassroomOverlayService.TabAttendance;

        // r336：学生（含电教管理员）/ 游客 / 模块关闭时成绩不可用 —— 即使被点名切到 grades 也退回考勤
        if (t == ClassroomOverlayService.TabGrades && !GradesAllowed())
            t = ClassroomOverlayService.TabAttendance;

        if (t == ClassroomOverlayService.TabGrades)
        {
            EnsureGrades();
            _tab = ClassroomOverlayService.TabGrades;
            BodyHost.Content = _grades;
            try { _grades!.OnEntered(); } catch { }
        }
        else
        {
            EnsureSeat();
            _tab = t;
            BodyHost.Content = _seat;
            try { _seat!.OverlaySetMode(t); } catch { }
        }

        // 从成绩切回座位家族时，若 SeatPage 模式未变（如仍是 review），RenderDock 不会重跑，
        // 这里主动把顶栏右侧与底坞中间重新挂一次，避免残留成绩态的顶栏文字。
        if (_seat != null && _tab != ClassroomOverlayService.TabGrades)
            ApplySeatChrome(_seat.OverlayTopActions, _seat.OverlayMidActions);
        ApplyOverlayChrome();
        PaintSegments();
        RefreshHeader();
    }

    void ApplySeatChrome(UIElement? top, UIElement? mid)
    {
        TopRightHost.Children.Clear();
        if (top != null) TopRightHost.Children.Add(top);
        if (mid != null) OverlayActionsHost.Content = mid;
    }

    void EnsureSeat()
    {
        if (_seat != null) return;
        _seat = new SeatPage();
        _seat.SetOverlayHost(true);
        _seat.SetOverlayChromeSink(ApplySeatChrome);
        _seat.OverlayModeChanged += () =>
        {
            if (_tab == ClassroomOverlayService.TabGrades) return;
            try { if (_seat != null) _tab = _seat.OverlayMode; } catch { }
            ApplyOverlayChrome();
            PaintSegments();
            RefreshHeader();
        };
    }

    void EnsureGrades()
    {
        if (_grades != null) return;
        _grades = new GradesPage();
        _grades.OverlayHeaderChanged += () =>
        {
            if (_tab == ClassroomOverlayService.TabGrades) RefreshHeader();
        };
    }

    /// <summary>收起：当前页面 OnLeaving（保存）→ 隐藏 → 还焦点给刚才的课件窗口。</summary>
    internal void HideOverlay()
    {
        if (!IsVisible) return;
        try
        {
            if (_tab == ClassroomOverlayService.TabGrades) _grades?.OnLeaving();
            else _seat?.OnLeaving();
        }
        catch { }
        Hide();

        try
        {
            if (_prevForeground != IntPtr.Zero) SetForegroundWindow(_prevForeground);
        }
        catch { }
        _prevForeground = IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // 没有系统关闭按钮；Alt+F4 也只当「收起」，下次还要能再呼出来
            e.Cancel = true;
            ClassroomOverlayService.Hide();
            return;
        }
        base.OnClosing(e);
    }

    // =====================================================================
    // 顶栏
    // =====================================================================

    void BuildSegments()
    {
        SegHost.Children.Clear();
        _seg.Clear();
        // r340：只保留 考勤 / 点评 两键，摆到浮层左下角（大按钮 44px 高、15px 字）
        foreach (var (key, label) in new[]
                 {
                     (ClassroomOverlayService.TabAttendance, "考勤"),
                     (ClassroomOverlayService.TabReview, "点评")
                 })
        {
            string k = key;
            var b = new Button
            {
                Content = label, Height = 44, Padding = new Thickness(20, 0, 20, 0), FontSize = 15,
                Cursor = Cursors.Hand, BorderThickness = new Thickness(1), FocusVisualStyle = null,
                Margin = new Thickness(2, 0, 2, 0),
                Style = (Style)FindResource("OvFlatBtn")
            };
            b.Click += (_, _) => OnSegmentClick(k);
            _seg[k] = b;
            SegHost.Children.Add(b);
        }
    }

    void OnSegmentClick(string tab)
    {
        if (string.Equals(_tab, tab, StringComparison.Ordinal)) return;   // 已经停在这一段
        if (string.Equals(tab, ClassroomOverlayService.TabGrades, StringComparison.Ordinal) && !GradesAllowed()) return;
        SelectTab(tab);
        ClassroomOverlayService.RememberTab(_tab);
    }

    void PaintSegments()
    {
        foreach (var kv in _seg)
        {
            bool on = string.Equals(kv.Key, _tab, StringComparison.Ordinal);
            var b = kv.Value;
            if (on)
            {
                b.Background = Brushes.White;
                b.Foreground = Ink;
                b.FontWeight = FontWeights.SemiBold;
                b.BorderBrush = SelBorder;
            }
            else
            {
                b.Background = Brushes.Transparent;
                b.Foreground = Muted;
                b.FontWeight = FontWeights.Normal;
                b.BorderBrush = Brushes.Transparent;
            }
        }
    }

    void RefreshHeader()
    {
        try
        {
            if (_tab == ClassroomOverlayService.TabGrades && _grades != null)
            {
                string cls = _grades.OverlayClassText;
                TxtClass.Text = string.IsNullOrWhiteSpace(cls) ? "成绩中心" : cls;
                string subj = _grades.OverlaySubjectText;
                TxtLesson.Text = string.IsNullOrWhiteSpace(subj) ? "" : "成绩中心 · " + subj;
                TxtLesson.Visibility = Visibility.Visible;
                TopRightHost.Children.Clear();
                TopRightHost.Children.Add(new TextBlock
                {
                    Text = "只存本机 · 学生 / 游客不可见", FontSize = 12, Foreground = Muted,
                    VerticalAlignment = VerticalAlignment.Center
                });
                ApplyOverlayChrome();
                return;
            }
            if (_seat == null) return;

            TxtClass.Text = _seat.OverlayClassText;
            TxtLesson.Text = _seat.OverlayLessonText;
            TxtLesson.Visibility = Visibility.Visible;
            BtnRecorder.Content = _seat.OverlayRecorderText + " ▾";
            ApplyOverlayChrome();
        }
        catch { /* 顶栏刷新失败不影响页面本身 */ }
    }

    void BtnRecorder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _seat?.OverlayAskRecorder();
            RefreshHeader();
        }
        catch { }
    }

    void BtnBack_Click(object sender, RoutedEventArgs e) => ClassroomOverlayService.Hide();

    void Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 暗底只负责拦截误触：点了不关闭、不穿透
        e.Handled = true;
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        // 弹窗 / 下拉展开时让它们自己先处理 Esc（这里只看原始来源是否还在本窗内）
        e.Handled = true;
        ClassroomOverlayService.Hide();
    }
}
