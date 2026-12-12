using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Models;

namespace ClassBulletinApp;

/// <summary>
/// 上下课提醒 / 课表变化提示共用的置顶小窗：不抢焦点、数秒后自动消失。
/// <para>位置与大小可在「提醒设置」里按所见即所得拖动调整，结果存 <see cref="ReminderSettings"/>，
/// 每次显示都按存档还原（<see cref="ReminderSettings.PopupScale"/> 同时决定宽度与字号）。</para>
/// </summary>
public partial class ReminderPopup : Window, IGlassSurface
{
    /// <summary>缩放 1 时的窗口宽度。</summary>
    private const double BaseWidth = 430;

    /// <summary>缩放 1 时的卡片宽度（= 窗口宽度 - 两侧各 10 的外边距）。</summary>
    private const double CardWidth = 410;

    private const double MinScale = 0.6;
    private const double MaxScale = 2.0;

    private DispatcherTimer? _closeTimer;

    /// <summary>当前生效的缩放比例。</summary>
    private double _scale = 1;

    /// <summary>当前生效的配色 / 字号倍数（由「提醒设置 → 外观风格」决定，与全屏提示共用）。</summary>
    private ReminderVisualStyle _style = ReminderVisualStyle.From(null);

    /// <summary>非空 = 正在「调整位置与大小」模式。</summary>
    private ReminderSettings? _layout;
    private Action<ReminderSettings>? _onLayoutSaved;

    /// <summary>卡头右侧的「停止播报」小胶囊（r264）：整窗穿透时它是唯一可点的东西。</summary>
    private Controls.VoiceStopChip? _chip;

    // 右边缘拖拽
    private bool _gripDragging;
    private double _gripStartWidth;
    private double _gripStartX;

    public ReminderPopup() : this(false) { 
        GlassChrome.Prepare(this);}

    /// <param name="interactive">
    /// true = 用于「调整位置与大小」：可拖动、可拖右边框、按钮可点。
    /// false = 正常提醒：整窗鼠标穿透，不抢焦点。
    /// </param>
    public ReminderPopup(bool interactive)
    {
        InitializeComponent();

        ShowActivated = interactive;

        // ★ r264：原来这里是 IsHitTestVisible = interactive（正常提醒整窗不可命中）。
        //   现在卡头放了一颗「停止播报」小胶囊，整窗不可命中会把它一起打死。
        //   改成整窗可命中 + 局部白名单穿透（见 ApplyClickThrough），
        //   鼠标落在这张卡的其它地方照样穿到底下的窗口，老师的手感与改造前一致。
        IsHitTestVisible = true;

        try
        {
            _chip = new Controls.VoiceStopChip();
            ChipHost.Children.Add(_chip);
        }
        catch { }

        MinWidth = BaseWidth * MinScale;
        MaxWidth = BaseWidth * MaxScale;
    
        GlassChrome.Prepare(this);}

    /// <summary>
    /// 按当前模式重设穿透：正常提醒 = 只有小胶囊可点、其余穿透；
    /// 调整位置与大小 = 整窗可点（要拖窗口、拖边框、点保存）。
    /// <para>★ 必须在窗口已经 Show 过（有 hwnd）之后调用 —— 这套穿透是挂在
    /// <c>WM_NCHITTEST</c> 上的，没有句柄等于没挂。</para>
    /// </summary>
    private void ApplyClickThrough()
    {
        try
        {
            if (_layout != null) FloatingHelper.SetClickThrough(this, false);
            else if (_chip != null) FloatingHelper.SetClickThrough(this, true, _chip);
            else FloatingHelper.SetClickThrough(this, true);
        }
        catch { }
    }

    // ---------- 对外接口 ----------

    /// <summary>显示一条提醒（正常模式）。</summary>
    public void ShowReminder(string title, string detail, int seconds, ReminderSettings? layout = null)
    {
        TxtTitle.Text = title;
        TxtDetail.Text = detail;
        EditBar.Visibility = Visibility.Collapsed;
        GripRight.Visibility = Visibility.Collapsed;

        ApplyLayout(layout);
        Show();
        ApplyClickThrough();

        // ★ r264：卡自己 3 秒后就会消失，但声音可能还在念（一次变更单能念一两分钟）——
        //   所以「停播」这件事不能只靠窗口上那颗小胶囊：窗口一没了就没有任何可点物。
        //   这里刻意不自动停播（自然念完是对的），只是把「卡消失」和「声音还在」这对错位，
        //   交给顶部播报条 / 热键 / 托盘菜单继续兜住。
        _closeTimer?.Stop();
        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(3, seconds)) };
        _closeTimer.Tick += (_, _) => { _closeTimer?.Stop(); Hide(); };
        _closeTimer.Start();
    }

    /// <summary>
    /// 进入「调整位置与大小」：窗口直接摆在当前存档的位置，用户拖动移动、拖右边框改大小，
    /// 保存后回调新布局（调用方负责落盘）。窗口关闭后本实例不再复用。
    /// </summary>
    public void BeginLayoutEdit(ReminderSettings src, Action<ReminderSettings> onSaved)
    {
        _layout = src;
        _onLayoutSaved = onSaved;

        // 用真实提醒的示例文案，改大小的时候看到的就是实际效果
        TxtTitle.Text = "课表已更新";
        TxtDetail.Text = "第3节 数学 → 英语；第5节 体育 → 数学";
        EditBar.Visibility = Visibility.Visible;
        GripRight.Visibility = Visibility.Visible;

        ApplyLayout(src);
        ApplyEditBarColors();

        Loaded += (_, _) =>
        {
            try { Card.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3)); } catch { }
            PlaceBySettings(src);
            Activate();
            Focus();
            ApplyClickThrough();          // 调整模式下整窗可点（不再白名单穿透）
        };

        if (!IsVisible) Show();
        ApplyClickThrough();
    }

    /// <summary>
    /// 调整模式下的提示条配色。原来写死成「半透明白底 + 白字」，只适合深色卡；
    /// 现在底色可选白色，白字会看不见，所以按当前风格取中性色，保存按钮固定蓝底白字。
    /// </summary>
    private void ApplyEditBarColors()
    {
        try
        {
            EditBar.Background = _style.AccentFill;
            EditBar.BorderBrush = _style.AccentBorder;
            TxtEditHint.Foreground = _style.TextBrush(0.9);

            BtnCancelLayout.Background = _style.AccentFill;
            BtnCancelLayout.BorderBrush = _style.AccentBorder;
            BtnCancelLayout.Foreground = _style.TextBrush(0.95);

            var blue = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3));
            BtnSaveLayout.Background = blue;
            BtnSaveLayout.BorderBrush = blue;
            BtnSaveLayout.Foreground = System.Windows.Media.Brushes.White;
        }
        catch { }
    }

    // ---------- 位置 / 大小 ----------

    /// <summary>按设置套用缩放并还原位置（位置等布局完成后再放，避免高度还没测算出来）。</summary>
    private void ApplyLayout(ReminderSettings? r)
    {
        double s = r != null && r.PopupScale > 0 ? r.PopupScale : 1;
        _style = ReminderVisualStyle.From(r);
        ApplyScale(s);
        ApplyColors();
        Dispatcher.BeginInvoke(new Action(() => PlaceBySettings(r)), DispatcherPriority.Loaded);
    }

    /// <summary>套用配色：底色（含不透明度）、描边、标题与详情文字。</summary>
    private void ApplyColors()
    {
        try
        {
            Card.Background = _style.CardBrush;
            Card.BorderBrush = _style.BorderBrush;
            TxtTitle.Foreground = _style.TextBrush();
            TxtDetail.Foreground = _style.TextBrush(0.82);
            ApplyGlass();
        }
        catch { }
    }

    /// <summary>IGlassSurface：CardBrush 原有的 PopupOpacity alpha 会被完整保留。</summary>
    public void ApplyGlass(ScheduleCore.Models.AppSettings? settings = null)
        => GlassBrush.Apply(Card, settings);

    private void ApplyScale(double scale)
    {
        try
        {
            _scale = Math.Clamp(scale, MinScale, MaxScale);

            // 窗口用 SizeToContent=WidthAndHeight：改卡片宽度就等于改窗口大小，字号同步等比放大
            Card.Width = CardWidth * _scale;
            Card.Margin = new Thickness(10 * _scale);
            Card.Padding = new Thickness(20 * _scale, 14 * _scale, 20 * _scale, 14 * _scale);
            Card.CornerRadius = new CornerRadius(16 * _scale);

            // 字号 = 基础字号 × 位置大小缩放 × 外观字号倍数（两件事互不干扰）
            double fs = _style.FontScale;
            TxtTitle.FontSize = 24 * _scale * fs;
            TxtDetail.FontSize = 15 * _scale * fs;
            TxtDetail.Margin = new Thickness(0, 6 * _scale, 0, 0);
        }
        catch { }
    }

    /// <summary>
    /// 把窗口摆到设置里的位置；没存过就落屏幕右下角（与班级信息提示卡一致，不挡屏幕中央的课表）。
    /// 老师手动拖过的位置（PopupLeft / PopupTop 有值）照旧尊重，不强行搬走。
    /// </summary>
    private void PlaceBySettings(ReminderSettings? r)
    {
        try
        {
            var wa = FloatingHelper.WorkAreaDip(this);
            double w = ActualWidth > 0 ? ActualWidth : BaseWidth;
            double h = ActualHeight > 0 ? ActualHeight : 90 * _scale;

            var (left, top) = DefaultOrSavedPos(r, wa, w, h);
            var rect = FloatingHelper.ClampRectDip(this, new Rect(left, top, w, h));
            Left = rect.X;
            Top = rect.Y;
        }
        catch { }
    }

    // ---------- 调整模式：拖动移动 / 拖右边框改大小 ----------

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_layout == null) return;

        // 落在按钮 / 小胶囊上就交给它们，别把点击吞成拖动
        var node = e.OriginalSource as DependencyObject;
        while (node != null)
        {
            if (node is Button || node is Controls.VoiceStopChip) return;
            node = VisualTreeHelper.GetParent(node);
        }

        try { DragMove(); } catch { }
        e.Handled = true;
    }

    private void Grip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_layout == null) return;
        _gripDragging = true;
        _gripStartWidth = Card.Width > 0 ? Card.Width : Card.ActualWidth;
        _gripStartX = e.GetPosition(this).X;
        try { GripRight.CaptureMouse(); } catch { }
        e.Handled = true;
    }

    private void Grip_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_gripDragging) return;
        double dx = e.GetPosition(this).X - _gripStartX;
        if (Math.Abs(dx) < 0.5) return;
        ApplyScale((_gripStartWidth + dx) / CardWidth);
    }

    private void Grip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_gripDragging) return;
        _gripDragging = false;
        try { GripRight.ReleaseMouseCapture(); } catch { }
        e.Handled = true;
    }

    // ---------- 保存 / 取消 ----------

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_layout == null) return;
        if (e.Key == Key.Enter) { e.Handled = true; CommitLayout(); }
        else if (e.Key == Key.Escape) { e.Handled = true; CancelLayout(); }
    }

    private void BtnSaveLayout_Click(object sender, RoutedEventArgs e) => CommitLayout();

    private void BtnCancelLayout_Click(object sender, RoutedEventArgs e) => CancelLayout();

    private void CommitLayout()
    {
        var target = _layout;
        var cb = _onLayoutSaved;
        if (target == null) return;

        double w = Card.ActualWidth > 1 ? Card.ActualWidth : CardWidth * _scale;
        target.PopupScale = Math.Round(Math.Clamp(w / CardWidth, MinScale, MaxScale), 2);
        target.PopupLeft = Math.Round(Left, 1);
        target.PopupTop = Math.Round(Top, 1);

        EndLayoutEdit();
        try { cb?.Invoke(target); } catch { }
    }

    private void CancelLayout() => EndLayoutEdit();

    // ---------- 自动化自测用（--shot remindlayoutsave） ----------

    /// <summary>诊断用：直接把缩放设成指定值，等价于用户把右边缘拖到该大小。</summary>
    internal void DiagApplyScale(double scale) => ApplyScale(scale);

    /// <summary>诊断用：等价于点「保存」。</summary>
    internal void DiagCommit() => CommitLayout();

    /// <summary>
    /// 提醒小窗的落点口径：存过坐标就用自定义的（老机器不强行搬），
    /// 没存过就摆右下角，与班级信息提示卡一致。实际定位与诊断断言共用这一份。
    /// </summary>
    internal static (double Left, double Top) DefaultOrSavedPos(ReminderSettings? r, Rect wa, double w, double h)
        => (r?.PopupLeft is double l ? l : wa.Right - w - 18,
            r?.PopupTop is double t ? t : wa.Bottom - h - 18);

    private void EndLayoutEdit()
    {
        _layout = null;
        _onLayoutSaved = null;
        try { Close(); } catch { }
    }
}
