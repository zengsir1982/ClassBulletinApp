using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ScheduleCore.Services;
using System.Windows.Media;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace ClassBulletinApp;

/// <summary>
/// r335 课堂浮层右下贴边把手（A 方案）。
/// <para><b>拖动</b>：与 <see cref="HandwritingBallWindow"/> 同一套路 —— 不用 <c>DragMove()</c>
/// （它会吞掉 MouseUp，导致「点一下」永远触发不了），自己记起点与位移，抬起时位移小于阈值算点击、否则算拖动。</para>
/// <para><b>不抢焦点</b>：<c>WS_EX_NOACTIVATE</c> + 只设 <c>ShowActivated=False</c> 不够 —— 鼠标点在窗口上
/// 仍会把它激活，PPT 的放映窗口就失去焦点。与手写球一样在 <c>OnSourceInitialized</c> 里补扩展样式，
/// 同时加 <c>WS_EX_TOOLWINDOW</c> 不进 Alt+Tab。</para>
/// </summary>
public partial class ClassroomOverlayHandleWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    /// <summary>位移超过这个值（物理像素）才算拖动，否则算点击。</summary>
    private const double DragThreshold = 7;

    Point _downScreen;
    double _startLeft, _startTop;
    double _dpi = 1.0;
    bool _dragging;
    bool _positioned;

    public ClassroomOverlayHandleWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_positioned) InitializeForForeground(IntPtr.Zero);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            IntPtr ex = GetWindowLongPtr(h, GWL_EXSTYLE);
            SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(ex.ToInt64() | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        }
        catch { /* 设不上仍能用，只是点它会抢焦点 */ }
    }

    /// <summary>
    /// 首次创建时定位：有存档用存档（夹回工作区），否则放到 <paramref name="fg"/> 所在屏的右下贴边。
    /// 工作区换算用前台窗口自己的句柄 —— 课件在第二块屏时把手也落在第二块屏。
    /// </summary>
    internal void InitializeForForeground(IntPtr fg)
    {
        _positioned = true;
        Rect wa = ClassroomOverlayLayout.WorkAreaDipOf(fg);

        Rect target;
        double? sl = null, st = null;
        try
        {
            var s = Store.LoadSettings();
            sl = s.OverlayHandleLeft;
            st = s.OverlayHandleTop;
        }
        catch { }

        if (sl is double l && st is double t)
            target = ClassroomOverlayHandle.ClampPosition(l, t, wa);
        else
            target = ClassroomOverlayHandle.ComputeDefaultPosition(wa);

        Left = target.X;
        Top = target.Y;
        ApplySideShape(ClassroomOverlayHandle.DockedRight(Left, wa));
    }

    /// <summary>贴右边 → 圆角在左、没右边框；贴左边 → 圆角在右、没左边框。</summary>
    void ApplySideShape(bool dockRight)
    {
        if (dockRight)
        {
            Body.CornerRadius = new CornerRadius(12, 0, 0, 12);
            Body.BorderThickness = new Thickness(1, 1, 0, 1);
        }
        else
        {
            Body.CornerRadius = new CornerRadius(0, 12, 12, 0);
            Body.BorderThickness = new Thickness(0, 1, 1, 1);
        }
    }

    // ---------- 拖动 / 点击 ----------

    void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try
        {
            _dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (_dpi <= 0) _dpi = 1.0;
        }
        catch { _dpi = 1.0; }

        _downScreen = PointToScreen(e.GetPosition(this));
        _startLeft = Left;
        _startTop = Top;
        _dragging = false;

        Body.Opacity = 1.0;
        Root.CaptureMouse();
        e.Handled = true;
    }

    void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (!Root.IsMouseCaptured) return;

        // 窗口在动，鼠标相对窗口的位置会反向变化；两者相加仍是真实的鼠标屏幕坐标
        var now = PointToScreen(e.GetPosition(this));
        double dx = now.X - _downScreen.X;
        double dy = now.Y - _downScreen.Y;

        if (!_dragging && (Math.Abs(dx) > DragThreshold || Math.Abs(dy) > DragThreshold))
            _dragging = true;
        if (!_dragging) return;

        Left = _startLeft + dx / _dpi;
        Top = _startTop + dy / _dpi;
    }

    void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
        e.Handled = true;

        if (_dragging)
        {
            _dragging = false;
            SnapAndSave();
            return;
        }

        // r340：没拖动 = 点一下：呼出 / 收起课堂浮层，默认直接进点评
        try { ClassroomOverlayService.Toggle(ClassroomOverlayService.TabReview); } catch { }
    }

    /// <summary>松手：贴到最近一侧、按贴边方向换圆角、把位置记进设置。</summary>
    void SnapAndSave()
    {
        try
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            Rect wa = ClassroomOverlayLayout.WorkAreaDipOf(h);
            Rect snap = ClassroomOverlayHandle.SnapToSide(Left, Top, wa);
            Left = snap.X;
            Top = snap.Y;
            ApplySideShape(ClassroomOverlayHandle.DockedRight(Left, wa));
            SavePosition();
        }
        catch { }
    }

    void SavePosition()
    {
        try
        {
            if (!FloatingHelper.IsFiniteRect(this)) return;
            var s = Store.LoadSettings();
            s.OverlayHandleLeft = Left;
            s.OverlayHandleTop = Top;
            Store.SaveSettings(s);
        }
        catch { /* 存不上只影响下次位置 */ }
    }

    void Root_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        try { Body.Opacity = 1.0; } catch { }
    }

    void Root_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        try { if (!_dragging) Body.Opacity = 0.72; } catch { }
    }

    // ---------- 右键菜单 ----------

    void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        try { ClassroomOverlayService.Toggle(""); } catch { }
    }

    /// <summary>右键菜单打开时按当前设置刷新三项勾选（r337 三态）。</summary>
    void Menu_Opened(object sender, RoutedEventArgs e)
    {
        try
        {
            string mode = ClassroomOverlayHandle.EffectiveMode(Store.LoadSettings());
            if (MenuModeAlways != null) MenuModeAlways.IsChecked = mode == ClassroomOverlayHandle.ModeAlways;
            if (MenuModeExternal != null) MenuModeExternal.IsChecked = mode == ClassroomOverlayHandle.ModeExternal;
            if (MenuModeOff != null) MenuModeOff.IsChecked = mode == ClassroomOverlayHandle.ModeOff;
        }
        catch { }
    }

    void SetHandleMode(string mode)
    {
        try
        {
            var s = Store.LoadSettings();
            s.ClassroomHandleMode = mode;
            s.ShowClassroomHandle = mode != ClassroomOverlayHandle.ModeOff;   // 旧字段兼容同步
            Store.SaveSettings(s);
        }
        catch { }
        ClassroomOverlayHandle.Sync();                  // 立刻按新模式显隐（关闭时这里直接隐藏自己）
        ClassroomOverlayService.RaiseSettingsChanged(); // 主窗显示设置里的单选跟着换
    }

    void MenuModeAlways_Click(object sender, RoutedEventArgs e) => SetHandleMode(ClassroomOverlayHandle.ModeAlways);
    void MenuModeExternal_Click(object sender, RoutedEventArgs e) => SetHandleMode(ClassroomOverlayHandle.ModeExternal);
    void MenuModeOff_Click(object sender, RoutedEventArgs e) => SetHandleMode(ClassroomOverlayHandle.ModeOff);

    void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        try { AppEvents.RaiseQuickOpenSettings(); } catch { }
    }
}
