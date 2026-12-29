using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Cursor = System.Windows.Input.Cursor;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;

namespace ClassBulletinApp;

/// <summary>
/// r344/r345：展示模式 → 个人榜 / 小组得分悬浮窗。
/// r345：新增可拖动的顶栏（标题 + 表扬轮播 + 置顶 + 关闭都在顶栏里），分段缩成「小组 / 个人」，
/// 默认宽缩到 252；四边四角可拖拽调宽高（宽/高记住）；底坞按钮与全部文字按窗口宽度等比缩放（0.8~1.9 倍）。
/// 顶栏图钉置顶（默认开、记住上次）；今日范围，数据变化自动刷新。
/// r346：独立窗口（不再挂在主窗 / 浮层 Owner 下，与右下把手同级）：顶栏含「← 课件 / 轮播 / 置顶 / 最小化 _ / 关闭 ✕」，
/// ✕ 与 _ 都最小化到「考勤点评」把手并把焦点还给课件；底坞改为「考勤 / 点评」，点了进入悬浮座位表对应页面。
/// </summary>
internal sealed class SeatDisplayFloatWindow : Window
{
    static SeatDisplayFloatWindow? _open;
    const double DefaultW = 252, BaseW = 252, MinW = 200, MinH = 190, MaxScale = 1.9, MinScale = 0.8;
    const double MaxW = 720;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    readonly SeatRoster _roster;
    readonly ReviewsFile _reviews;
    readonly SeatSettings _st;
    readonly SeatPage? _page;
    string _tab = "scores";          // scores | students
    bool _pinned;
    string _finger = "";
    double _scale = 1;
    bool _manualHeight;
    IntPtr _prevForeground;

    readonly Grid _topBar;
    readonly TextBlock _titleTb;
    readonly Button _backBtn;
    readonly Button _carouselBtn;
    readonly Border _pinHost;
    readonly Border _pinDot;
    readonly TextBlock _pinGlyph;
    readonly Border _minHost;
    readonly TextBlock _minGlyph;
    readonly Border _closeHost;
    readonly TextBlock _closeGlyph;
    readonly Border _segHost;
    readonly Border[] _tabHosts = new Border[2];
    readonly TextBlock[] _tabTexts = new TextBlock[2];
    readonly TextBlock _meta;
    readonly StackPanel _rows;
    readonly Border _dockHost;
    readonly Button[] _dockBtns = new Button[2];
    readonly TextBlock[] _dockTexts = new TextBlock[2];
    readonly TextBlock[] _dockGlyphs = new TextBlock[2];
    readonly ScrollViewer _scroll;
    DispatcherTimer? _timer;

    double S(double v) => v * _scale;
    double RowH => S(44);
    double RowGap => S(5);

    public static bool IsOpen => _open != null && _open.IsLoaded;

    public static void OpenOrActivate(Window owner, SeatRoster roster, ReviewsFile reviews, SeatSettings st, SeatPage? page, bool offscreen = false)
    {
        // r346：展示窗与座位表悬浮窗（课堂浮层）互斥 —— 打开展示窗先把课堂浮层收起
        try { ClassroomOverlayService.Hide(); } catch { }
        if (IsOpen)
        {
            _open!.Activate();
            _open.Refresh(force: true);
            try { ClassroomOverlayHandle.Sync(); } catch { }
            return;
        }
        var w = new SeatDisplayFloatWindow(owner, roster, reviews, st, page, offscreen);
        _open = w;
        w.Closed += (_, _) =>
        {
            try { w._timer?.Stop(); } catch { }
            if (ReferenceEquals(_open, w)) _open = null;
            try { ClassroomOverlayHandle.Sync(); } catch { }   // r346：展示窗收起 → 右下把手恢复显示
        };
        try { w._prevForeground = GetForegroundWindow(); } catch { }
        w.Show();
        try { ClassroomOverlayHandle.Sync(); } catch { }      // r346：展示窗开着 → 把手让位
    }

    /// <summary>r346：课堂浮层要打开时调用 —— 把展示窗收起（最小化到把手），不还焦点（浮层马上接管前台）。</summary>
    internal static void CloseForOverlay()
    {
        var w = _open;
        if (w == null) return;
        try { w.Close(); } catch { }
    }

    SeatDisplayFloatWindow(Window? owner, SeatRoster roster, ReviewsFile reviews, SeatSettings st, SeatPage? page, bool offscreen = false)
    {
        _roster = roster; _reviews = reviews; _st = st; _page = page;
        // r346：不设 Owner —— 独立顶层窗口（与右下「考勤点评」把手同级）；
        // 挂主窗 / 课堂浮层 Owner 会随它们一起隐藏，就没法「独立常驻 / 最小化到把手」了。
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Title = "展示模式";
        _pinned = _st.DisplayPinned;
        Topmost = _pinned;

        // 初始宽高（r345：记忆上次手动拖出的宽 / 高）
        var wa0 = SystemParameters.WorkArea;
        double w0 = _st.DisplayFloatWidth > 0 ? _st.DisplayFloatWidth : DefaultW;
        Width = Math.Clamp(w0, MinW, Math.Max(MinW, Math.Min(MaxW, wa0.Width - 8)));
        _manualHeight = _st.DisplayFloatHeight > 0;
        Height = _manualHeight ? Math.Clamp(_st.DisplayFloatHeight, MinH, Math.Max(MinH, wa0.Height - 8)) : 420;
        _scale = Math.Clamp(Width / BaseW, MinScale, MaxScale);
        Topmost = _pinned;

        // ===== 外壳：wrap（内容 + 拖拽热区） → outer（白底圆角卡片） → root（顶栏 / 分段 / 元信息 / 榜单 / 底坞）=====
        var wrap = new Grid();
        var outer = new Border
        {
            Margin = new Thickness(10),
            Background = Brushes.White,
            CornerRadius = new CornerRadius(16),
            BorderBrush = SeatUi.CardEdge,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x10, 0x18, 0x28), Opacity = 0.14, BlurRadius = 26, ShadowDepth = 4, Direction = 270
            }
        };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 0 顶栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 1 分段
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 2 元信息
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3 榜单
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 4 底坞
        outer.Child = root;
        wrap.Children.Add(outer);

        // ===== r346 顶栏：标题（按住可拖动）+ ← 课件 + 轮播 + 置顶 📌 + 最小化 _ + 关闭 ✕ =====
        _topBar = new Grid { Height = S(32), Margin = new Thickness(S(4), S(4), S(4), 0), Background = Brushes.Transparent };
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _topBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 1) return;
            try { DragMove(); } catch { }
            _st.DisplayFloatLeft = Left; _st.DisplayFloatTop = Top;
            try { SeatStore.SaveSettings(_st); } catch { }
        };
        _titleTb = new TextBlock
        {
            Text = "展示模式", FontSize = S(12), FontWeight = FontWeights.SemiBold, Foreground = SeatUi.Muted,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(S(8), 0, 0, 0),
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        Grid.SetColumn(_titleTb, 0);
        _topBar.Children.Add(_titleTb);

        // 「← 课件」：返回课件 = 最小化到「考勤点评」把手，并把焦点还给刚才的课件窗口
        _backBtn = new Button
        {
            Content = "← 课件", FontSize = S(10.5), Padding = new Thickness(S(4), S(1), S(2), S(1)), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Foreground = SeatUi.Muted, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            Style = SeatUi.FlatBtnStyle(5), FocusVisualStyle = null,
            ToolTip = "返回课件：最小化到「考勤点评」把手，并把焦点还给课件"
        };
        _backBtn.Click += (_, _) => MinimizeToHandle();
        Grid.SetColumn(_backBtn, 2);
        _topBar.Children.Add(_backBtn);

        _carouselBtn = new Button
        {
            Content = "轮播", FontSize = S(10.5), Padding = new Thickness(S(4), S(1), S(2), S(1)), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Foreground = SeatUi.Primary, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            Style = SeatUi.FlatBtnStyle(5), FocusVisualStyle = null,
            ToolTip = "另开「今日表扬轮播」展示窗（只展示表扬，按点评设置秒数轮播）"
        };
        _carouselBtn.Click += (_, _) => { try { SeatExchangeDialogs.OpenPraiseCarousel(Owner ?? this, _roster, _reviews, _st); } catch { } };
        Grid.SetColumn(_carouselBtn, 3);
        _topBar.Children.Add(_carouselBtn);

        // 置顶图钉（顶栏内、最小化左侧）
        _pinDot = new Border
        {
            Width = S(8), Height = S(8), CornerRadius = new CornerRadius(S(4)), Background = SeatUi.Hint,
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, S(3), S(2), 0), IsHitTestVisible = false
        };
        _pinGlyph = new TextBlock
        {
            Text = "📌", FontSize = S(12), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Emoji")
        };
        _pinHost = new Border
        {
            Width = S(26), Height = S(26), CornerRadius = new CornerRadius(S(7)), Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, Child = new Grid { Children = { _pinGlyph, _pinDot } },
            ToolTip = "置顶：窗口始终显示在最前（再点一下取消；会记住选择）"
        };
        _pinHost.MouseLeftButtonDown += (_, e) => { e.Handled = true; TogglePin(); };
        Grid.SetColumn(_pinHost, 4);
        _topBar.Children.Add(_pinHost);

        // 最小化（r346：在 ✕ 前；最小化到「考勤点评」把手，不丢悬浮窗设置）
        _minGlyph = new TextBlock
        {
            Text = "−", FontSize = S(13), Foreground = SeatUi.Muted, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Segoe UI Symbol")
        };
        _minHost = new Border
        {
            Width = S(26), Height = S(26), CornerRadius = new CornerRadius(S(7)), Background = Brushes.Transparent,
            Cursor = Cursors.Hand, ToolTip = "最小化到「考勤点评」把手（回到课件）", VerticalAlignment = VerticalAlignment.Center, Child = _minGlyph
        };
        _minHost.MouseEnter += (_, _) => _minHost.Background = SeatUi.Surface;
        _minHost.MouseLeave += (_, _) => _minHost.Background = Brushes.Transparent;
        _minHost.MouseLeftButtonDown += (_, e) => { e.Handled = true; MinimizeToHandle(); };
        Grid.SetColumn(_minHost, 5);
        _topBar.Children.Add(_minHost);

        _closeGlyph = new TextBlock
        {
            Text = "✕", FontSize = S(11), Foreground = SeatUi.Muted, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Segoe UI Symbol")
        };
        _closeHost = new Border
        {
            Width = S(26), Height = S(26), CornerRadius = new CornerRadius(S(7)), Background = Brushes.Transparent,
            Cursor = Cursors.Hand, ToolTip = "关闭悬浮窗（最小化到「考勤点评」把手）", VerticalAlignment = VerticalAlignment.Center, Child = _closeGlyph
        };
        _closeHost.MouseEnter += (_, _) => _closeHost.Background = SeatUi.Surface;
        _closeHost.MouseLeave += (_, _) => _closeHost.Background = Brushes.Transparent;
        _closeHost.MouseLeftButtonDown += (_, e) => { e.Handled = true; MinimizeToHandle(); };
        Grid.SetColumn(_closeHost, 6);
        _topBar.Children.Add(_closeHost);
        Grid.SetRow(_topBar, 0);
        root.Children.Add(_topBar);

        // ===== 分段：小组 / 个人 =====
        _segHost = new Border
        {
            Height = S(30), Margin = new Thickness(S(8), S(3), S(8), 0), Background = SeatUi.Seg,
            CornerRadius = new CornerRadius(S(9)), Padding = new Thickness(S(3))
        };
        var segGrid = new Grid();
        segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _segHost.Child = segGrid;
        string[] keys = { "scores", "students" };
        string[] labels = { "小组", "个人" };
        for (int i = 0; i < 2; i++)
        {
            int idx = i;
            var tb = new TextBlock
            {
                Text = labels[i], FontSize = S(12.5), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, S(5), 0, S(5)), FontFamily = new FontFamily("Microsoft YaHei UI")
            };
            var host = new Border { Child = tb, CornerRadius = new CornerRadius(S(7)), Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = "dtab:" + keys[i] };
            host.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (_tab == keys[idx]) return;
                _tab = keys[idx];
                Refresh(force: true);
            };
            _tabHosts[i] = host;
            _tabTexts[i] = tb;
            Grid.SetColumn(host, i);
            segGrid.Children.Add(host);
        }
        Grid.SetRow(_segHost, 1);
        root.Children.Add(_segHost);

        // ===== 元信息 =====
        _meta = new TextBlock
        {
            FontSize = S(10.5), Foreground = SeatUi.Hint, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Height = S(16),
            Margin = new Thickness(S(6), S(1), S(6), S(1)), FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        Grid.SetRow(_meta, 2);
        root.Children.Add(_meta);

        // ===== 榜单 =====
        _rows = new StackPanel { Margin = new Thickness(S(4), S(2), S(4), S(4)) };
        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rows,
            Focusable = false
        };
        Grid.SetRow(_scroll, 3);
        root.Children.Add(_scroll);

        // ===== 底坞：考勤 / 随机抽人（按钮与字号随窗口宽度缩放）=====
        _dockHost = new Border
        {
            Margin = new Thickness(S(6), S(4), S(6), S(8)),
            Padding = new Thickness(S(6)),
            CornerRadius = new CornerRadius(S(12)),
            Background = new SolidColorBrush(Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF)),
            BorderBrush = SeatUi.CardEdge,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { Color = Color.FromRgb(0x10, 0x18, 0x28), Opacity = 0.10, BlurRadius = 16, ShadowDepth = 2, Direction = 270 }
        };
        var dockRow = new Grid();
        dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bAtt = FloatDockBtn(0, "考勤", "✔", true, "进入悬浮座位表「考勤」页面（展示窗最小化到把手）");
        bAtt.Click += (_, _) => { try { if (_page != null) _page.FloatGotoAttendance(); else ClassroomOverlayService.Show(ClassroomOverlayService.TabAttendance); } catch { } };
        Grid.SetColumn(bAtt, 0);
        dockRow.Children.Add(bAtt);
        var bRev = FloatDockBtn(1, "点评", "💬", false, "进入悬浮座位表「点评」页面（展示窗最小化到把手）");
        bRev.Click += (_, _) => { try { if (_page != null) _page.FloatOpenReview(); else ClassroomOverlayService.Show(ClassroomOverlayService.TabReview); } catch { } };
        Grid.SetColumn(bRev, 1);
        dockRow.Children.Add(bRev);
        _dockHost.Child = dockRow;
        Grid.SetRow(_dockHost, 4);
        root.Children.Add(_dockHost);

        // ===== 四边 + 四角拖拽调宽高 =====
        AddResizeZone(wrap, 1, HorizontalAlignment.Left, VerticalAlignment.Stretch, 7, double.NaN, Cursors.SizeWE, new Thickness(5, 16, 0, 16));
        AddResizeZone(wrap, 2, HorizontalAlignment.Right, VerticalAlignment.Stretch, 7, double.NaN, Cursors.SizeWE, new Thickness(0, 16, 5, 16));
        AddResizeZone(wrap, 4, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 7, Cursors.SizeNS, new Thickness(16, 5, 16, 0));
        AddResizeZone(wrap, 8, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 7, Cursors.SizeNS, new Thickness(16, 0, 16, 5));
        AddResizeZone(wrap, 5, HorizontalAlignment.Left, VerticalAlignment.Top, 14, 14, Cursors.SizeNWSE, new Thickness(3, 3, 0, 0));
        AddResizeZone(wrap, 6, HorizontalAlignment.Right, VerticalAlignment.Top, 14, 14, Cursors.SizeNESW, new Thickness(0, 3, 3, 0));
        AddResizeZone(wrap, 9, HorizontalAlignment.Left, VerticalAlignment.Bottom, 14, 14, Cursors.SizeNESW, new Thickness(3, 0, 0, 3));
        AddResizeZone(wrap, 10, HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14, Cursors.SizeNWSE, new Thickness(0, 0, 3, 3));

        Content = wrap;

        // 初始位置：记住的位置 → 否则右上（贴工作区右侧）
        var wa = SystemParameters.WorkArea;
        bool hasPos = _st.DisplayFloatLeft > 1 && _st.DisplayFloatTop > 1;
        double l = hasPos ? _st.DisplayFloatLeft : wa.Right - Width - 6;
        double t = hasPos ? _st.DisplayFloatTop : wa.Top + 48;
        Left = Math.Min(Math.Max(wa.Left, l), Math.Max(wa.Left, wa.Right - Width));
        Top = Math.Min(Math.Max(wa.Top, t), Math.Max(wa.Top, wa.Bottom - Height));
        if (offscreen) { ShowActivated = false; Left = -4000; Top = -4000; } // 诊断：不真出现在屏幕上

        Loaded += (_, _) => { Refresh(force: true); EnsureTimer(); };
        Activated += (_, _) => Refresh(force: false);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { MinimizeToHandle(); e.Handled = true; } };
    }

    /// <summary>r346：最小化到右下「考勤点评」把手 —— 关窗（释放引用、把手恢复显示）并把焦点还给课件。</summary>
    void MinimizeToHandle()
    {
        IntPtr fg = _prevForeground;
        try { Close(); } catch { }
        try { if (fg != IntPtr.Zero) SetForegroundWindow(fg); } catch { }
    }

    Button FloatDockBtn(int idx, string text, string glyph, bool soft, string tip)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var gl = new TextBlock
        {
            Text = glyph, FontSize = S(13), Margin = new Thickness(0, 0, S(5), 0), VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI Emoji")
        };
        var tx = new TextBlock
        {
            Text = text, FontSize = S(13.5), FontWeight = FontWeights.SemiBold, Foreground = soft ? SeatUi.PrimaryDark : SeatUi.Body,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        sp.Children.Add(gl);
        sp.Children.Add(tx);
        _dockGlyphs[idx] = gl;
        _dockTexts[idx] = tx;
        var b = new Button
        {
            Content = sp, Height = S(38), Padding = new Thickness(0), Cursor = Cursors.Hand, FocusVisualStyle = null,
            Background = soft ? SeatUi.PrimarySoft : Brushes.White,
            BorderBrush = soft ? SeatUi.PrimaryBorder : SeatUi.CardEdge,
            BorderThickness = new Thickness(1),
            Style = SeatUi.FlatBtnStyle(9), ToolTip = tip,
            Margin = idx == 1 ? new Thickness(S(6), 0, 0, 0) : new Thickness(0)
        };
        _dockBtns[idx] = b;
        return b;
    }

    // ===== r345：拖边调宽高（用屏幕坐标换算 DIP，窗口移动/缩放时不抖）=====
    void AddResizeZone(Grid wrap, int flags, HorizontalAlignment ha, VerticalAlignment va, double w, double h, Cursor cur, Thickness margin)
    {
        var zone = new Border
        {
            Width = w, Height = h, Background = Brushes.Transparent, Cursor = cur,
            HorizontalAlignment = ha, VerticalAlignment = va, Margin = margin
        };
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
            start = ScreenPos(e); bL = Left; bT = Top; bW = ActualWidth; bH = ActualHeight;
            zone.CaptureMouse(); e.Handled = true;
        };
        zone.MouseMove += (_, e) =>
        {
            if (start == null) return;
            var p = ScreenPos(e);
            ResizeTo(flags, bL, bT, bW, bH, p.X - start.Value.X, p.Y - start.Value.Y);
        };
        zone.MouseLeftButtonUp += (_, e) =>
        {
            if (start == null) return;
            start = null; zone.ReleaseMouseCapture(); e.Handled = true;
            OnResizeDone();
        };
        zone.LostMouseCapture += (_, _) => { if (start != null) { start = null; OnResizeDone(); } };
        wrap.Children.Add(zone);
    }

    void ResizeTo(int flags, double bL, double bT, double bW, double bH, double dx, double dy)
    {
        var wa = SystemParameters.WorkArea;
        double nl = bL, nt = bT, nw = bW, nh = bH;
        if ((flags & 1) != 0) { nw = Math.Clamp(bW - dx, MinW, Math.Max(MinW, Math.Min(MaxW, bL + bW - wa.Left))); nl = bL + (bW - nw); }
        if ((flags & 2) != 0) nw = Math.Clamp(bW + dx, MinW, Math.Max(MinW, Math.Min(MaxW, wa.Right - bL)));
        if ((flags & 4) != 0) { nh = Math.Clamp(bH - dy, MinH, Math.Max(MinH, bT + bH - wa.Top)); nt = bT + (bH - nh); }
        if ((flags & 8) != 0) nh = Math.Clamp(bH + dy, MinH, Math.Max(MinH, wa.Bottom - bT));
        if ((flags & 12) != 0) _manualHeight = true;   // 拖了上/下边（含角）→ 记住手动高度；只拖左右边时高度仍随内容
        Left = nl; Top = nt; Width = nw; Height = nh;
    }

    void OnResizeDone()
    {
        _scale = Math.Clamp(Width / BaseW, MinScale, MaxScale);
        ApplyFonts();
        _st.DisplayFloatWidth = Math.Round(Width, 1);
        _st.DisplayFloatHeight = _manualHeight ? Math.Round(Height, 1) : 0;
        _st.DisplayFloatLeft = Left; _st.DisplayFloatTop = Top;
        try { SeatStore.SaveSettings(_st); } catch { }
        Refresh(force: true);
    }

    /// <summary>r345：按当前宽度缩放顶栏 / 分段 / 元信息 / 底坞的字号与控件尺寸（榜单行在 BuildRows 里按同一比例生成）。</summary>
    void ApplyFonts()
    {
        _topBar.Height = S(32);
        _topBar.Margin = new Thickness(S(4), S(4), S(4), 0);
        _titleTb.FontSize = S(12); _titleTb.Margin = new Thickness(S(8), 0, 0, 0);
        _backBtn.FontSize = S(10.5); _backBtn.Padding = new Thickness(S(4), S(1), S(2), S(1));
        _carouselBtn.FontSize = S(10.5); _carouselBtn.Padding = new Thickness(S(4), S(1), S(2), S(1));
        _pinHost.Width = _pinHost.Height = S(26); _pinHost.CornerRadius = new CornerRadius(S(7));
        _pinGlyph.FontSize = S(12);
        _pinDot.Width = _pinDot.Height = S(8); _pinDot.CornerRadius = new CornerRadius(S(4)); _pinDot.Margin = new Thickness(0, S(3), S(2), 0);
        _minHost.Width = _minHost.Height = S(26); _minHost.CornerRadius = new CornerRadius(S(7));
        _minGlyph.FontSize = S(13);
        _closeHost.Width = _closeHost.Height = S(26); _closeHost.CornerRadius = new CornerRadius(S(7));
        _closeGlyph.FontSize = S(11);
        _segHost.Height = S(30); _segHost.Margin = new Thickness(S(8), S(3), S(8), 0);
        _segHost.CornerRadius = new CornerRadius(S(9)); _segHost.Padding = new Thickness(S(3));
        for (int i = 0; i < 2; i++)
        {
            _tabTexts[i].FontSize = S(12.5); _tabTexts[i].Margin = new Thickness(0, S(5), 0, S(5));
            _tabHosts[i].CornerRadius = new CornerRadius(S(7));
        }
        _meta.FontSize = S(10.5); _meta.Height = S(16); _meta.Margin = new Thickness(S(6), S(1), S(6), S(1));
        _rows.Margin = new Thickness(S(4), S(2), S(4), S(4));
        _dockHost.Margin = new Thickness(S(6), S(4), S(6), S(8)); _dockHost.Padding = new Thickness(S(6));
        _dockHost.CornerRadius = new CornerRadius(S(12));
        for (int i = 0; i < 2; i++)
        {
            _dockBtns[i].Height = S(38);
            _dockBtns[i].Margin = i == 1 ? new Thickness(S(6), 0, 0, 0) : new Thickness(0);
            _dockTexts[i].FontSize = S(13.5);
            _dockGlyphs[i].FontSize = S(13); _dockGlyphs[i].Margin = new Thickness(0, 0, S(5), 0);
        }
    }

    void TogglePin()
    {
        _pinned = !_pinned;
        _st.DisplayPinned = _pinned;
        Topmost = _pinned;
        UpdatePinVisual();
        try { SeatStore.SaveSettings(_st); } catch { }
    }

    void UpdatePinVisual()
    {
        _pinHost.Background = _pinned ? SeatUi.PrimarySoft : Brushes.Transparent;
        _pinHost.BorderBrush = _pinned ? SeatUi.PrimaryBorder : Brushes.Transparent;
        _pinGlyph.Opacity = _pinned ? 1.0 : 0.42;
        _pinDot.Background = _pinned ? SeatUi.Primary : SeatUi.Hint;
        _pinDot.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
        _pinHost.ToolTip = _pinned
            ? "已置顶：窗口始终显示在最前（再点一下取消；会记住选择）"
            : "置顶：窗口始终显示在最前（点一下置顶；会记住选择）";
    }

    void EnsureTimer()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _timer.Tick += (_, _) => Refresh(force: false);
        _timer.Start();
    }

    string ComputeFinger()
    {
        var evs = _reviews.Events;
        long lastTicks = 0;
        int live = 0, revoked = 0;
        for (int i = 0; i < evs.Count; i++)
        {
            var e = evs[i];
            if (e.Revoked) revoked++; else live++;
            long t = e.CreatedAt.Ticks;
            if (t > lastTicks) lastTicks = t;
        }
        // r348：指纹含当前评价方案与标签权重（只改标签权重时展示窗也要刷新）
        var sch = SeatService.ActiveReviewScheme(_st);
        string tagSig = string.Join(",", (sch.PraiseTagWeights ?? new Dictionary<string, int>()).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + "=" + kv.Value)
            .Concat((sch.RemindTagWeights ?? new Dictionary<string, int>()).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value)));
        return $"{_tab}|{evs.Count}|{live}|{revoked}|{lastTicks}|{_st.PraiseWeight}|{_st.RemindWeight}|{_st.ActiveReviewSchemeId}|{tagSig}|{_roster.ActiveStudents.Count}";
    }

    /// <summary>数据有变化（或强制）时重建榜单并自适应窗口高度。</summary>
    public void Refresh(bool force)
    {
        string fp = ComputeFinger();
        if (!force && fp == _finger) return;
        _finger = fp;
        BuildRows();
        UpdatePinVisual();
    }

    void BuildRows()
    {
        _rows.Children.Clear();
        for (int i = 0; i < _tabHosts.Length; i++)
        {
            bool on = _tab == (i == 0 ? "scores" : "students");
            _tabHosts[i].Background = on ? Brushes.White : Brushes.Transparent;
            _tabHosts[i].Effect = on ? new DropShadowEffect { Color = Colors.Black, Opacity = 0.10, BlurRadius = 4, ShadowDepth = 1, Direction = 270 } : null;
            _tabTexts[i].FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
            _tabTexts[i].Foreground = on ? SeatUi.Ink : SeatUi.Body;
        }

        var groups = SeatStore.LoadMemberGroups();
        var today = DateTime.Today;
        var now = DateTime.Now.ToString("HH:mm");
        int liveToday = _reviews.Events.Count(e => !e.Revoked && e.CreatedAt.Date == today);

        if (_tab == "scores")
        {
            var list = SeatService.ComputeGroupScores(groups, _reviews, _st, today);
            _meta.Text = $"今日 · 已记 {liveToday} 条 · {now} 更新";
            if (list.Count == 0)
                _rows.Children.Add(EmptyHint("还没有分组方案，先在座位表「分组方案」里编好小组。"));
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                _rows.Children.Add(ScoreRow(i + 1, g.Name, $"表扬 {g.Praise} · 提醒 {g.Remind}", g.Score));
            }
            FitWindow(list.Count);
            return;
        }

        var stu = SeatService.ComputeStudentScores(_roster, groups, _reviews, _st, today);
        _meta.Text = $"今日 · 共 {stu.Count} 人 · {now} 更新";
        if (stu.Count == 0)
            _rows.Children.Add(EmptyHint("名单为空，先在「导入 / 排座」里导入学生名单。"));
        for (int i = 0; i < stu.Count; i++)
        {
            var s = stu[i];
            _rows.Children.Add(ScoreRow(s.Rank, string.IsNullOrWhiteSpace(s.Name) ? "（未命名）" : s.Name,
                $"{s.GroupName} · 表扬 {s.Praise} 提醒 {s.Remind}", s.Score));
        }
        FitWindow(stu.Count);
    }

    UIElement EmptyHint(string text) => new Border
    {
        Padding = new Thickness(S(8), S(10), S(8), S(10)),
        Child = new TextBlock { Text = text, FontSize = S(12), Foreground = SeatUi.Muted, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Microsoft YaHei UI") }
    };

    void FitWindow(int rowCount)
    {
        // 固定区（含缩放）：外框上下 20 + 边框 2 + 顶栏(32+4) + 分段(30+3) + 元信息(16+2) + 底坞(4+2+12+38+8)
        double chrome = 20 + 2 + (S(32) + S(4)) + (S(30) + S(3)) + (S(16) + 2 * S(1)) + (S(38) + S(24) + 2);
        var wa = SystemParameters.WorkArea;
        if (!_manualHeight)
        {
            double maxList = Math.Max(S(40), wa.Height - 30 - chrome);
            double listH = rowCount <= 0 ? S(56) : rowCount * (RowH + RowGap) + S(6);
            double h = chrome + Math.Min(listH, maxList);
            Height = Math.Clamp(h, MinH, Math.Max(MinH, wa.Height - 20));
        }
        if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
    }

    /// <summary>一行榜单：名次圆标 + 姓名/副行 + 分数（自动列，永不截断）。</summary>
    Border ScoreRow(int rank, string name, string sub, int score)
    {
        Color[] medal = { Color.FromRgb(0xF0, 0xA9, 0x2B), Color.FromRgb(0x8E, 0x9F, 0xB5), Color.FromRgb(0xC9, 0x8A, 0x5B) };
        Brush bg = Brushes.Transparent, edge = Brushes.Transparent;
        if (rank >= 1 && rank <= 3)
        {
            bg = rank == 1 ? new SolidColorBrush(Color.FromRgb(0xFF, 0xF8, 0xEC))
                : rank == 2 ? new SolidColorBrush(Color.FromRgb(0xF5, 0xF8, 0xFB))
                : new SolidColorBrush(Color.FromRgb(0xFC, 0xF6, 0xF2));
            edge = rank == 1 ? new SolidColorBrush(Color.FromRgb(0xF4, 0xDF, 0xB8))
                : rank == 2 ? new SolidColorBrush(Color.FromRgb(0xE3, 0xEA, 0xF2))
                : new SolidColorBrush(Color.FromRgb(0xEE, 0xDF, 0xD3));
        }
        var row = new Border
        {
            Height = RowH, CornerRadius = new CornerRadius(S(9)), Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1),
            Padding = new Thickness(S(8), 0, S(9), 0), Margin = new Thickness(0, 0, 0, RowGap)
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(S(24)) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 名次
        var badge = new Border
        {
            Width = S(24), Height = S(24), CornerRadius = new CornerRadius(S(12)), VerticalAlignment = VerticalAlignment.Center,
            Background = rank >= 1 && rank <= 3 ? new SolidColorBrush(medal[rank - 1]) : SeatUi.Seg,
            Child = new TextBlock
            {
                Text = rank.ToString(), FontSize = S(11.5), FontWeight = FontWeights.Bold,
                Foreground = rank >= 1 && rank <= 3 ? Brushes.White : SeatUi.Muted,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Microsoft YaHei UI")
            }
        };
        Grid.SetColumn(badge, 0);
        g.Children.Add(badge);

        // 姓名 + 副行（只截姓名）
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(S(6), 0, S(4), 0) };
        who.Children.Add(new TextBlock
        {
            Text = name, FontSize = S(13), FontWeight = FontWeights.SemiBold, Foreground = SeatUi.Ink,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        });
        who.Children.Add(new TextBlock
        {
            Text = sub, FontSize = S(10.5), Foreground = SeatUi.Hint,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, S(1), 0, 0),
            FontFamily = new FontFamily("Microsoft YaHei UI")
        });
        Grid.SetColumn(who, 1);
        g.Children.Add(who);

        // 分数（自动列、不换行、不截断）
        var sign = score > 0 ? "+" : "";
        var scText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
            TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Microsoft YaHei UI"),
            Margin = new Thickness(S(5), 0, 0, 0)
        };
        scText.Inlines.Add(new System.Windows.Documents.Run(sign + score.ToString())
        {
            FontSize = S(19), FontWeight = FontWeights.Bold,
            Foreground = score > 0 ? SeatUi.Primary : score < 0 ? SeatUi.Danger : SeatUi.Muted
        });
        scText.Inlines.Add(new System.Windows.Documents.Run("分")
        {
            FontSize = S(10), FontWeight = FontWeights.SemiBold, Foreground = SeatUi.Hint
        });
        Grid.SetColumn(scText, 2);
        g.Children.Add(scText);

        row.Child = g;
        return row;
    }

    // ===== r344/r345 诊断钩子 =====
    /// <summary>--shot 样张：按页签构造悬浮窗（无宿主主窗、不置顶，避免压在别的窗口上）；可指定宽高看缩放。</summary>
    internal static Window DiagShot(string tab, SeatRoster roster, ReviewsFile reviews, SeatSettings st, double width = 0, double height = 0)
    {
        if (width > 0) { st.DisplayFloatWidth = width; st.DisplayFloatHeight = height; }
        var w = new SeatDisplayFloatWindow(null, roster, reviews, st, null, offscreen: true);
        w.Topmost = false;
        w._tab = tab == "students" ? "students" : "scores";
        return w;
    }
    internal static void DiagOpen(Window owner, SeatRoster roster, ReviewsFile reviews, SeatSettings st, SeatPage? page)
        => OpenOrActivate(owner, roster, reviews, st, page, offscreen: true);
    internal static SeatDisplayFloatWindow? DiagInstance => _open;
    internal bool DiagPinned => _pinned;
    internal string DiagTab => _tab;
    internal double DiagScale => _scale;
    internal bool DiagManualHeight => _manualHeight;
    internal double DiagDockFont => _dockTexts[1].FontSize;
    internal double DiagDockBtnHeight => _dockBtns[1].Height;
    internal string DiagTabLabels => _tabTexts[0].Text + "/" + _tabTexts[1].Text;
    internal bool DiagHasTopBarPinAndClose => _topBar.Children.Contains(_pinHost) && _topBar.Children.Contains(_minHost)
        && _topBar.Children.Contains(_closeHost) && _topBar.Children.Contains(_backBtn) && _topBar.Children.Contains(_carouselBtn);
    /// <summary>r346：最小化按钮列号应紧挨在关闭按钮之前。</summary>
    internal bool DiagMinBeforeCloseCol => Grid.GetColumn(_minHost) + 1 == Grid.GetColumn(_closeHost);
    internal string DiagDockLabels => _dockTexts[0].Text + "/" + _dockTexts[1].Text;
    internal int DiagRowCount => _rows.Children.OfType<Border>().Count(b => b.Child is Grid);
    internal int DiagDockButtonCount => _dockHost.Child is Grid g ? g.Children.OfType<Button>().Count() : 0;
    internal void DiagSelectTab(string tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        Refresh(force: true);
    }
    internal void DiagTogglePin() => TogglePin();
    /// <summary>r346：模拟点顶栏最小化（应关窗并回把手）。</summary>
    internal void DiagClickMinimize() => MinimizeToHandle();
    /// <summary>r346：模拟点底坞按钮（0 考勤 / 1 点评）。</summary>
    internal void DiagClickDock(int i)
    {
        if (i < 0 || i >= _dockBtns.Length) return;
        _dockBtns[i].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }
    /// <summary>诊断：模拟手动拖边改宽高（记宽高 + 重算字号 + 重排行），不移动窗口位置。</summary>
    internal void DiagSetSize(double width, double height)
    {
        Width = Math.Clamp(width, MinW, MaxW);
        Height = Math.Max(MinH, height);
        _manualHeight = true;
        OnResizeDone();
    }
    /// <summary>每行分数完整显示（不被截断）且右缘落在窗内、行宽正常。返回空串=通过，否则为原因。</summary>
    internal string DiagRowsIssue()
    {
        UpdateLayout();
        int n = 0;
        foreach (var row in _rows.Children.OfType<Border>())
        {
            if (row.Child is not Grid g) continue;
            n++;
            if (g.Children.Count < 3 || g.Children[2] is not TextBlock sc) return $"第{n}行无分数列";
            double need = sc.DesiredSize.Width - sc.Margin.Left - sc.Margin.Right; // DesiredSize 含外边距
            if (sc.ActualWidth < 16 || sc.ActualWidth + 0.5 < need)
                return $"第{n}行分数被截断 aw={sc.ActualWidth:0.#} 需要={need:0.#}";
            var p = sc.TranslatePoint(new System.Windows.Point(sc.ActualWidth, 0), this);
            if (p.X > Width - 4) return $"第{n}行分数越界 x={p.X:0.#} W={Width:0.#}";
            if (row.ActualWidth < Math.Max(80, Width - 80)) return $"第{n}行行宽异常 {row.ActualWidth:0.#} / 窗宽 {Width:0.#}";
        }
        return "";
    }
    internal bool DiagRowsFit() => DiagRowsIssue().Length == 0;
}

/// <summary>r346：展示悬浮窗底坞两个入口在座位页一侧的落点（进入悬浮座位表对应页面，展示窗自动让位）。</summary>
public partial class SeatPage
{
    /// <summary>悬浮窗「考勤」：进入悬浮座位表（课堂浮层）的考勤页面。</summary>
    internal void FloatGotoAttendance()
    {
        try { ClassroomOverlayService.Show(ClassroomOverlayService.TabAttendance); } catch { }
    }

    /// <summary>悬浮窗「点评」：进入悬浮座位表（课堂浮层）的点评页面。</summary>
    internal void FloatOpenReview()
    {
        try { ClassroomOverlayService.Show(ClassroomOverlayService.TabReview); } catch { }
    }
}
