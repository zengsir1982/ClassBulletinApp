using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;
// 项目同时引用了 WPF 与 WinForms/System.Drawing（均有同名类型），此处用别名消歧义
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace ClassBulletinApp;

/// <summary>
/// 值日生名单悬浮窗：按「每天 / 周一 … 周日」列出值日安排，自动高亮今天那一行。
/// 风格与设置项完全参照作业 / 缺交便签（主题 + 标题样式 + 内容样式 + 置顶 + 锁定 + 设为背景）。
/// <para>摆放 / 置顶 / 锁定 / 是否显示存在 <see cref="AppSettings.NoteWindows"/> 的 <c>duty</c> 键下。</para>
/// </summary>
public partial class DutyWindow : Window, IGlassSurface
{
    /// <summary>在 <see cref="AppSettings.NoteWindows"/> 里的键名。</summary>
    internal const string PlacementKey = "duty";

    private DutyBoard? _board;
    private DispatcherTimer? _posTimer;
    private DispatcherTimer? _dayTimer;
    private DateTime _renderedDay = DateTime.Today;
    private string _themeKey = "green";
    private bool _loading;
    private bool _recentered;

    /// <summary>是否锁定（锁定后不能移动 / 缩放 / 编辑，防止误操作）。</summary>
    private bool _locked;

    // ---------- WM_NCHITTEST 原生拖动 / 缩放 ----------
    private const int WM_NCHITTEST = 0x84;
    private const int WM_NCLBUTTONDBLCLK = 0xA3;
    private const int HTCLIENT = 1;
    private const int HTCAPTION = 2;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const double RESIZE_MARGIN = 8;

    public DutyWindow()
    {
        InitializeComponent();
        _posTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _posTimer.Tick += (_, _) => { _posTimer.Stop(); SavePlacement(); };

        // 高亮行按「今天」算：跨零点后要换行，30 秒查一次足够
        _dayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _dayTimer.Tick += (_, _) =>
        {
            if (DateTime.Today == _renderedDay) return;
            _renderedDay = DateTime.Today;
            RebuildContent();
        };
    
        GlassChrome.Prepare(this);}

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RestorePlacement();
        Reload();
        UpdateTopButton();
        UpdateBackdropButton();
        UpdateLockButton();
        UpdateHintVisibility();

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            FloatingHelper.ClampToScreen(this);
            RebuildContent();   // 重新显示时"今天"可能已经变了
        };

        AppEvents.DutyChanged += OnDutyChanged;
        AppEvents.NoteLockChanged += UpdateLockButton;   // 编辑窗改了锁定，立刻同步锁头图标
        _dayTimer?.Start();

        if (_recentered) SavePlacement();
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        var src = PresentationSource.FromVisual(this) as HwndSource;
        src?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            if (_locked) { handled = true; return (IntPtr)HTCLIENT; }

            int lp = lParam.ToInt32();
            int sx = (short)(lp & 0xFFFF);
            int sy = (short)((lp >> 16) & 0xFFFF);
            var client = PointFromScreen(new System.Windows.Point(sx, sy));
            double w = ActualWidth, h = ActualHeight;

            bool left = client.X <= RESIZE_MARGIN;
            bool right = client.X >= w - RESIZE_MARGIN;
            bool top = client.Y <= RESIZE_MARGIN;
            bool bottom = client.Y >= h - RESIZE_MARGIN;

            if (top && left) { handled = true; return (IntPtr)HTTOPLEFT; }
            if (top && right) { handled = true; return (IntPtr)HTTOPRIGHT; }
            if (bottom && left) { handled = true; return (IntPtr)HTBOTTOMLEFT; }
            if (bottom && right) { handled = true; return (IntPtr)HTBOTTOMRIGHT; }
            if (left) { handled = true; return (IntPtr)HTLEFT; }
            if (right) { handled = true; return (IntPtr)HTRIGHT; }
            if (top) { handled = true; return (IntPtr)HTTOP; }
            if (bottom) { handled = true; return (IntPtr)HTBOTTOM; }

            var hit = VisualTreeHelper.HitTest(this, client)?.VisualHit;
            while (hit != null)
            {
                if (hit is Button) { handled = true; return (IntPtr)HTCLIENT; }
                hit = VisualTreeHelper.GetParent(hit);
            }
            handled = true;
            return (IntPtr)HTCAPTION;
        }

        if (msg == WM_NCLBUTTONDBLCLK)
        {
            if (_locked) { handled = true; return IntPtr.Zero; }
            handled = true;
            Dispatcher.BeginInvoke(new Action(OpenEditor));
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    // ---------- 位置 / 大小持久化 ----------
    private void RestorePlacement()
    {
        try
        {
            _loading = true;
            var p = Store.LoadSettings().PlacementOf(PlacementKey);
            if (p.Width is double sw && sw >= MinWidth) Width = sw;
            if (p.Height is double sh && sh >= MinHeight) Height = sh;
            Topmost = p.TopMost;

            var area = FloatingHelper.WorkAreaDip(this);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);

            if (p.Left is double l && p.Top is double t && IsUsable(l, t, area))
            {
                Left = l;
                Top = t;
                FloatingHelper.ClampToScreen(this);
            }
            else
            {
                FloatingHelper.CenterOnScreen(this);
                _recentered = true;
            }
        }
        catch { }
        finally { _loading = false; }
    }

    private bool IsUsable(double left, double top, Rect area)
    {
        var r = new Rect(left, top, Width, Height);
        var inter = Rect.Intersect(r, area);
        if (inter.IsEmpty || inter.Width <= 0 || inter.Height <= 0) return false;
        double need = Math.Max(1, r.Width * r.Height) * 0.55;
        return inter.Width * inter.Height >= need;
    }

    private void SavePlacement()
    {
        if (_loading) return;
        // 未显示的窗口 Left/Top 是 NaN：写进设置会让整个 settings.json 序列化失败
        if (!FloatingHelper.IsFiniteRect(this)) return;
        try
        {
            var s = Store.LoadSettings();
            var p = s.PlacementOf(PlacementKey);
            p.Left = Left;
            p.Top = Top;
            p.Width = Width;
            p.Height = Height;
            Store.SaveSettings(s);
        }
        catch { }
    }

    private void Window_LocationChanged(object sender, EventArgs e) => DebounceSavePlacement();

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DebounceSavePlacement();
        UpdateHintVisibility();
    }

    private void UpdateHintVisibility()
    {
        if (TxtHint == null) return;
        TxtHint.Visibility = ActualWidth >= 420 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DebounceSavePlacement()
    {
        if (_loading) return;
        _posTimer?.Stop();
        _posTimer?.Start();
    }

    // ---------- 内容展示 ----------
    private void Reload()
    {
        _board = Store.LoadDuty();
        _themeKey = string.IsNullOrWhiteSpace(_board.Theme) ? "green" : _board.Theme;
        var theme = HomeworkThemes.Find(_themeKey);
        ApplyTheme(theme);

        TxtTitle.Text = _board.DisplayTitle();
        ApplyTitleStyle(_board.TitleStyle, theme);
        UpdateViewButton();
        RebuildContent();
    }

    private void UpdateViewButton()
    {
        if (BtnView == null || _board == null) return;
        BtnView.Content = DutyPresentation.ModeLabel(_board.EffectiveViewMode());
    }

    /// <summary>视图按钮只改展示模式并落盘，方便老师不开编辑窗也能切全周 / 岗位视图。</summary>
    private void BtnView_Click(object sender, RoutedEventArgs e)
    {
        if (_locked || _board == null) return;
        string next = DutyPresentation.NextMode(_board.EffectiveViewMode());
        _board.ViewMode = next;
        _board.OnlyToday = next != DutyViewModes.Week;
        _board.UpdatedAt = DateTime.Now;
        Store.SaveDuty(_board);
        Reload();
        AppEvents.RaiseDutyChanged();
        AppEvents.RaiseBackdropChanged();
    }

    private void ApplyTitleStyle(TextStyle? style, HomeworkTheme t)
    {
        TxtTitle.FontSize = HwTextRender.TitleSize(style);
        TxtTitle.FontWeight = HwTextRender.BoldOr(style, true) ? FontWeights.Bold : FontWeights.Normal;
        TxtTitle.Foreground = ThemeHelper.Brush(
            HwTextRender.ColorOr(style, t.HeaderForeground), Color.FromRgb(0x1B, 0x28, 0x36));
    }

    private void OnDutyChanged()
    {
        Reload();
        UpdateBackdropButton();
    }

    private void ApplyTheme(HomeworkTheme t)
    {
        NoteBorder.Background = ThemeHelper.Brush(t.Background, Color.FromRgb(0xFF, 0xFF, 0xFF));
        NoteBorder.BorderBrush = ThemeHelper.Brush(t.BorderColor, Color.FromRgb(0xD8, 0xDE, 0xE9));
        Header.Background = ThemeHelper.Brush(t.HeaderBackground, Color.FromRgb(0xE9, 0xEF, 0xF9));
        TxtTitle.Foreground = ThemeHelper.Brush(t.HeaderForeground, Color.FromRgb(0x1B, 0x28, 0x36));
        BtnHide.Foreground = ThemeHelper.Brush(t.HeaderForeground, Color.FromRgb(0x1B, 0x28, 0x36));
        TxtHint.Foreground = ThemeHelper.Brush(t.MutedColor, Color.FromRgb(0x5B, 0x64, 0x72));
        GlassBrush.Apply(NoteBorder);
    }

    /// <summary>IGlassSurface：设置变更时由 GlassBrush.RefreshAll 统一刷新底色。</summary>
    public void ApplyGlass(ScheduleCore.Models.AppSettings? settings = null)
        => GlassBrush.Apply(NoteBorder, settings);

    /// <summary>
    /// r238：按展示模式重建条目区。三种模式共用 DutyPresentation 的岗位 / 单元格口径。
    /// 视图只改显示，不动数据，也不触发同步。
    /// </summary>
    private void RebuildContent()
    {
        if (_board == null) return;
        _renderedDay = DateTime.Today;

        var t = HomeworkThemes.Find(_themeKey);
        var fg = ThemeHelper.Brush(t.Foreground, Color.FromRgb(0x33, 0x3B, 0x47));
        var muted = ThemeHelper.Brush(t.MutedColor, Color.FromRgb(0xB0, 0xB6, 0xBF));
        var accent = ThemeHelper.Brush(t.Accent, Color.FromRgb(0x2E, 0x7D, 0x32));
        var line = ThemeHelper.Brush(t.BorderColor, Color.FromRgb(0xD8, 0xDE, 0xE9));

        var cs = _board.ContentStyle;
        double bodySize = HwTextRender.BodySize(cs);
        var bodyBrush = ThemeHelper.Brush(HwTextRender.ColorOr(cs, t.Foreground), Color.FromRgb(0x33, 0x3B, 0x47));
        var bodyWeight = HwTextRender.BoldOr(cs, false) ? FontWeights.Bold : FontWeights.Normal;

        var ds = _board.DayStyle;
        double daySize = HwTextRender.ScaleSize(ds, 12);
        var dayWeight = HwTextRender.BoldOr(ds, true) ? FontWeights.Bold : FontWeights.Normal;
        var dayBrushNormal = ThemeHelper.Brush(HwTextRender.ColorOr(ds, t.MutedColor), Color.FromRgb(0xB0, 0xB6, 0xBF));
        var dayBrushToday = ThemeHelper.Brush(HwTextRender.ColorOr(ds, t.Accent), Color.FromRgb(0x2E, 0x7D, 0x32));

        var dutySt = _board.DutyStyle;
        double dutySize = HwTextRender.ScaleSize(dutySt, 11);
        var dutyWeight = HwTextRender.BoldOr(dutySt, false) ? FontWeights.Bold : FontWeights.Normal;
        var dutyBrush = ThemeHelper.Brush(HwTextRender.ColorOr(dutySt, t.MutedColor), Color.FromRgb(0xB0, 0xB6, 0xBF));

        var roles = DutyPresentation.EffectiveRoles(_board);
        var merged = DutyPresentation.Merge(_board);
        string todayName = BackdropRenderer.WeekDayText(DateTime.Today.DayOfWeek);
        string mode = _board.EffectiveViewMode();

        TextBlock Txt(string text, double size, Brush color, FontWeight weight, Thickness? margin = null) => new()
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Foreground = color,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin ?? new Thickness(0)
        };

        Border Cell(string text, double size, Brush color, FontWeight weight, bool today, bool header)
        {
            var cell = new Border
            {
                Padding = new Thickness(6, 4, 6, 4),
                BorderThickness = new Thickness(0.5),
                BorderBrush = line,
                Background = today ? SoftBrush(accent) : (header ? SoftBrush(dayBrushNormal) : null)
            };
            cell.Child = Txt(string.IsNullOrWhiteSpace(text) ? "—" : text, size,
                string.IsNullOrWhiteSpace(text) ? muted : color, weight);
            return cell;
        }

        FrameworkElement BuildWeekMatrix()
        {
            // r254：5 天 / 7 天由便签自己的设置决定（与编辑矩阵、桌面背景共用同一个列表）
            var days = DutyItem.DaysFor(_board.EffectiveWeekDays);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foreach (var _ in roles) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(76, bodySize * 4.4)) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            foreach (var _ in days) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var corner = Cell("星期", daySize, dayBrushNormal, dayWeight, false, true);
            Grid.SetRow(corner, 0); Grid.SetColumn(corner, 0); grid.Children.Add(corner);
            for (int c = 0; c < roles.Count; c++)
            {
                var h = Cell(roles[c], daySize, dayBrushToday, dayWeight, false, true);
                Grid.SetRow(h, 0); Grid.SetColumn(h, c + 1); grid.Children.Add(h);
            }

            for (int r = 0; r < days.Length; r++)
            {
                string day = days[r];
                bool today = _board.HighlightToday && !string.Equals(day, "每天", StringComparison.Ordinal)
                             && string.Equals(day, todayName, StringComparison.Ordinal);
                var dayCell = Cell(day, daySize, today ? dayBrushToday : dayBrushNormal, dayWeight, today, false);
                Grid.SetRow(dayCell, r + 1); Grid.SetColumn(dayCell, 0); grid.Children.Add(dayCell);

                for (int c = 0; c < roles.Count; c++)
                {
                    string names = DutyPresentation.CellText(merged, day, roles[c]);
                    var cell = Cell(names, bodySize, bodyBrush, bodyWeight, today, false);
                    Grid.SetRow(cell, r + 1); Grid.SetColumn(cell, c + 1); grid.Children.Add(cell);
                }
            }
            return new ScrollViewer
            {
                Content = grid,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        }

        FrameworkElement BuildToday()
        {
            var wrap = new StackPanel();
            var days = DutyPresentation.TodayDays(DateTime.Today, _board.EffectiveWeekDays);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var h1 = Cell("岗位", daySize, dayBrushNormal, dayWeight, false, true);
            var h2 = Cell("值日人员", daySize, dayBrushNormal, dayWeight, false, true);
            Grid.SetRow(h1, 0); Grid.SetColumn(h1, 0); grid.Children.Add(h1);
            Grid.SetRow(h2, 0); Grid.SetColumn(h2, 1); grid.Children.Add(h2);

            int row = 1;
            foreach (string role in roles)
            {
                string names = string.Join("、", days.Select(d => DutyPresentation.CellText(merged, d, role))
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (names.Length == 0) continue;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var rc = Cell(role, daySize, dayBrushToday, dayWeight, false, false);
                var nc = Cell(names, bodySize, bodyBrush, bodyWeight, false, false);
                Grid.SetRow(rc, row); Grid.SetColumn(rc, 0); grid.Children.Add(rc);
                Grid.SetRow(nc, row); Grid.SetColumn(nc, 1); grid.Children.Add(nc);
                row++;
            }

            if (row == 1)
                wrap.Children.Add(Txt("（今天没有值日安排）", 13, muted, FontWeights.Normal));
            else
                wrap.Children.Add(grid);

            // r240：这里原来还挂着一个「本周值日表（点击展开）」的 Expander。
            // 便签本来就小，折叠条既占地方又让人以为「今天」页还藏着东西；
            // 想看整周直接点底部的「视图」切到全周矩阵，一步到位。
            return wrap;
        }

        FrameworkElement BuildRoleView()
        {
            var panel = new StackPanel();
            int shown = 0;
            foreach (string role in roles)
            {
                var lines = new List<string>();
                // 岗位视图也只列当前显示的那几天（5 天视图下周六 / 周日的安排不摆出来）
                foreach (string day in DutyItem.DaysFor(_board.EffectiveWeekDays))
                {
                    string names = DutyPresentation.CellText(merged, day, role);
                    if (!string.IsNullOrWhiteSpace(names)) lines.Add(day + "　" + names);
                }
                if (lines.Count == 0) continue;
                shown++;
                var card = new Border
                {
                    Margin = new Thickness(0, 0, 0, 6),
                    Padding = new Thickness(8, 6, 8, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = SoftBrush(accent),
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    BorderBrush = accent
                };
                var body = new StackPanel();
                body.Children.Add(Txt(role, daySize, dayBrushToday, dayWeight));
                foreach (string lineText in lines)
                    body.Children.Add(Txt(lineText, bodySize, bodyBrush, bodyWeight, new Thickness(0, 2, 0, 0)));
                card.Child = body;
                panel.Children.Add(card);
            }
            if (shown == 0)
                panel.Children.Add(Txt("（暂无值日安排，点「编辑」添加）", 13, muted, FontWeights.Normal));
            return panel;
        }

        ContentPanel.Children.Clear();
        FrameworkElement view = mode == DutyViewModes.Week ? BuildWeekMatrix()
            : mode == DutyViewModes.Role ? BuildRoleView()
            : BuildToday();
        ContentPanel.Children.Add(view);

        ContentPanel.Children.Add(new TextBlock
        {
            Text = "更新于 " + _board.UpdatedAt.ToString("MM-dd HH:mm") + "　·　" + DutyPresentation.ModeLabel(mode),
            FontSize = 11,
            Foreground = muted,
            Margin = new Thickness(0, 6, 0, 0)
        });
    }

    /// <summary>把强调色调成很淡的一层底色（今天那一行的高亮背板）。</summary>
    private static Brush SoftBrush(Brush source)
    {
        if (source is SolidColorBrush sc)
        {
            var c = sc.Color;
            return new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B));
        }
        return Brushes.Transparent;
    }

    // ---------- 编辑对话框 ----------
    private void OpenEditor()
    {
        try
        {
            bool wasTop = Topmost;
            Topmost = false;

            var dlg = new DutyEditWindow { Owner = this };
            dlg.ShowDialog();

            Topmost = wasTop;
            Reload();
            AppEvents.RaiseDutyChanged();
        }
        catch { }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_locked) return;
        OpenEditor();
    }

    // ---------- 置顶 ----------
    private void UpdateTopButton()
    {
        if (BtnTop == null) return;
        bool top = Topmost;
        BtnTop.Content = top ? "已置顶" : "置顶";
        BtnTop.Background = top ? new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xA3)) : Brushes.White;
        BtnTop.Foreground = top ? Brushes.White : Brushes.Black;
    }

    private void BtnTop_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        try
        {
            var s = Store.LoadSettings();
            s.PlacementOf(PlacementKey).TopMost = Topmost;
            Store.SaveSettings(s);
        }
        catch { }
        UpdateTopButton();
    }

    // ---------- 锁定 ----------
    private void UpdateLockButton()
    {
        if (BtnLock == null) return;
        _locked = Store.LoadSettings().PlacementOf(PlacementKey).Locked;
        RefreshLockVisual();
    }

    private void RefreshLockVisual()
    {
        BtnLock.Content = _locked ? "🔒" : "🔓";
        BtnLock.Background = _locked ? new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xA3)) : Brushes.White;
        BtnLock.Foreground = _locked ? Brushes.White : Brushes.Black;
        if (TxtHint != null)
            TxtHint.Text = _locked ? "已锁定" : "拖动·双击编辑";
    }

    private void BtnLock_Click(object sender, RoutedEventArgs e)
    {
        _locked = !_locked;
        try
        {
            var s = Store.LoadSettings();
            s.PlacementOf(PlacementKey).Locked = _locked;
            Store.SaveSettings(s);
        }
        catch { }
        RefreshLockVisual();
    }

    private void BtnHide_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        try
        {
            var s = Store.LoadSettings();
            s.PlacementOf(PlacementKey).Visible = false;
            Store.SaveSettings(s);
        }
        catch { }
    }

    // ---------- 桌面背景 ----------
    private void BtnWp_Click(object sender, RoutedEventArgs e)
    {
        if (!BackdropPin.Pin(BackdropPin.Kind.Duty, this, out string msg))
        {
            System.Windows.MessageBox.Show(msg, "设为背景", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        UpdateBackdropButton();
        AppEvents.RaiseBackdropChanged();

        try
        {
            var s = Store.LoadSettings();
            s.PlacementOf(PlacementKey).Visible = false;
            Store.SaveSettings(s);
        }
        catch { }

        Hide();
    }

    private void BtnPos_Click(object sender, RoutedEventArgs e)
    {
        bool wasTop = Topmost;
        Topmost = false;
        try { new BackdropEditorWindow { Owner = this }.ShowDialog(); }
        catch { }
        finally { Topmost = wasTop; }
        AppEvents.RaiseBackdropChanged();
    }

    private void UpdateBackdropButton()
    {
        if (BtnWp == null) return;
        bool on = false;
        try { on = Store.LoadSettings().Backdrop?.ShowDuty == true; }
        catch { }

        BtnWp.Background = on ? new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xA3)) : Brushes.White;
        BtnWp.Foreground = on ? Brushes.White : Brushes.Black;
        BtnWp.ToolTip = on
            ? "值日生名单已在桌面背景显示；再点一次会按「现在的位置和大小」重新锁定。要取消：布局设置 → 桌面背景 取消勾选它"
            : "按「现在的位置和大小」一键设为桌面背景，并隐藏本便签";
    }

    protected override void OnClosed(EventArgs e)
    {
        SavePlacement();
        AppEvents.DutyChanged -= OnDutyChanged;
        AppEvents.NoteLockChanged -= UpdateLockButton;
        _posTimer?.Stop();
        _dayTimer?.Stop();
        base.OnClosed(e);
    }
}
