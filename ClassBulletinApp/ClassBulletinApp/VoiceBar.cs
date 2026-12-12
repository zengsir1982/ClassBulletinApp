using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScheduleCore.Services;
// ★ UseWindowsForms=true → System.Drawing / System.Windows.Forms 进了隐式 using。
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace ClassBulletinApp;

/// <summary>
/// 全局播报条的控制器：订阅播报会话状态，决定「这条该不该出现」。
///
/// <para><b>为什么需要它</b>：三个在屏弹窗（全屏裁决窗 / 提醒卡 / 变更单小卡）都在播报开始之后
/// 才出现，而它们自己 3~15 秒就收起了；声音却可能还在念 —— 那一刻屏幕上没有任何可点物，
/// 老师只能等它念完。播报条是「会话还在，就总有一处能按停」的那一处。</para>
///
/// <para><b>r266 起真正全局</b>：只要有播报会话（或静音态）就固定在屏幕顶部居中，
/// <b>贴桌面沉底、全屏裁决窗在屏都不再让位</b>。它自己是一个独立 Topmost 窗、不走鼠标穿透，
/// 也不依赖通知条是否显示 / 是否自动隐藏 —— 这就是老师眼前唯一确定的按停入口。</para>
/// </summary>
internal static class VoiceBar
{
    private static VoiceBarWindow? _win;
    private static DispatcherTimer? _watch;

    /// <summary>诊断用：累计淡入次数（连续播报应该只淡入一次，换文本不动画）。</summary>
    internal static int DiagFadeIn;

    /// <summary>诊断 / 截图用：无视设置、无视「裁决窗在屏」强行显示。</summary>
    internal static bool DiagForceShow;

    /// <summary>
    /// 诊断用：假装全屏裁决窗此刻占着屏幕。r266 起播报条不再让位，
    /// 这个开关保留下来专门验「裁决窗在屏也照样全局可见」这条契约。
    /// </summary>
    internal static bool DiagAssumeDecisionFullScreen;

    /// <summary>
    /// 诊断用：播报条「此刻应不应该在屏」。
    /// <para>★ 不用 <c>IsVisible</c>：淡出是 200ms 动画，动画跑完才真正 Hide()，
    /// 诊断若读 IsVisible 会在「已经决定让位」之后仍读到 true。</para>
    /// </summary>
    internal static bool DiagShowing => _win is { ShouldShow: true };

    /// <summary>诊断 / 截图用：把播报条窗口本体交出去（<c>--shot voicebar</c> 要拍它）。</summary>
    internal static Window? DiagWindow => _win;

    /// <summary>是否启用（设置里的「播报时显示顶部播报条」）。</summary>
    internal static bool Enabled
    {
        get
        {
            if (DiagForceShow) return true;
            try { return Store.LoadSettings().VoiceBarEnabled; }
            catch { return true; }
        }
    }

    /// <summary>启动时挂一次。任何一次播报状态变化都会走到 <see cref="Sync"/>。</summary>
    internal static void Attach()
    {
        AppEvents.VoiceStateChanged -= Sync;
        AppEvents.VoiceStateChanged += Sync;
        Sync();
    }

    /// <summary>
    /// 按当前状态决定显示 / 隐藏。
    /// <para>★ 这个函数会被状态事件和 400ms 轮询同时调用，必须幂等 ——
    /// 刷新文本不等于重播入场动画，否则一句长播报会不停闪。</para>
    /// </summary>
    internal static void Sync()
    {
        try
        {
            if (!Enabled) { Close(); return; }

            var cur = VoiceSpeaker.Current;
            if (cur == null) { _win?.FadeOut(); StopWatch(); return; }

            // ★ r266「真正全局」：贴桌面沉底 / 全屏裁决窗在屏都不再让位。
            //   播报条是独立 Topmost 窗、不走穿透、不依赖通知条是否在屏 —— 老师眼前永远有这一处能按。
            //   旧的两条让位分支（DeskPinService.Current.IsActive / BoardSyncNotifier.HasDecisionFullScreen）
            //   正是"贴桌面时找不到按钮"的根因，用户已明确要求去掉。

            _win ??= new VoiceBarWindow();
            _win.Apply(cur);
            StartWatch();
        }
        catch { }
    }

    /// <summary>直接收起（退出 / 关掉设置项时用）。</summary>
    internal static void Close()
    {
        try { _win?.FadeOut(); } catch { }
        StopWatch();
    }

    /// <summary>
    /// 400ms 轻轮询：裁决窗可能在播报中途弹出 / 收起，贴桌面也可能中途开关，
    /// 这两件事都不产生播报状态事件 —— 只靠事件会一直停在错误的形态上。
    /// </summary>
    private static void StartWatch()
    {
        if (Application.Current?.Dispatcher is not { } d) return;
        if (_watch == null)
        {
            _watch = new DispatcherTimer(DispatcherPriority.Background, d)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _watch.Tick += (_, _) => Sync();
        }
        if (!_watch.IsEnabled) _watch.Start();
    }

    private static void StopWatch() => _watch?.Stop();
}

/// <summary>
/// 顶部居中的「正在播报」胶囊：r266 放大到 300×60、圆角 30（r264 是 196×38，教室大屏上太不起眼）。
/// <para>单击 = 停这一句；长按 600ms = 静音到下课；静音中单击 = 恢复播报。</para>
/// <para>★ 用的是 <c>ShowActivated=false</c> + <c>WS_EX_NOACTIVATE</c>：
/// 播报是背景事件，绝不能把老师正在打字 / 正在放映的窗口抢走焦点。</para>
/// </summary>
internal sealed class VoiceBarWindow : Window
{
    private const double BarWidth = 300;
    private const double BarHeight = 60;

    /// <summary>「已停止」在屏停留时间：给一眼确认，再淡出。</summary>
    private static readonly TimeSpan StoppedHold = TimeSpan.FromMilliseconds(1200);

    /// <summary>「静音中」停留时间。</summary>
    private static readonly TimeSpan MutedHold = TimeSpan.FromMilliseconds(1500);

    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const int GWL_EXSTYLE = -20;

    private readonly Border _shell;
    private readonly Path _iconBody;
    private readonly Path _iconWave;
    private readonly TextBlock _text;
    private readonly Border _divider;
    private readonly Border _actionBg;
    private readonly TextBlock _action;
    private readonly TranslateTransform _shift = new(0, -6);

    private readonly DispatcherTimer _pressTimer;
    private readonly DispatcherTimer _holdTimer;

    private bool _visibleShown;
    private bool _pressed;
    private bool _longFired;

    /// <summary>诊断用：是否处于「应显示」状态（淡入已发、尚未淡出）。</summary>
    internal bool ShouldShow => _visibleShown;

    internal VoiceBarWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Manual;
        Width = BarWidth;
        Height = BarHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Cursor = Cursors.Hand;

        _iconBody = new Path
        {
            Width = 24,
            Height = 24,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M2,5 L4.6,5 L7.9,2 L7.9,11 L4.6,8 L2,8 Z"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _iconWave = new Path
        {
            Width = 24,
            Height = 24,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M9.6,4.3 A3.4,3.4 0 0 1 9.6,8.7 M11.6,2.6 A6,6 0 0 1 11.6,10.4"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var icon = new Grid
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.Children.Add(_iconBody);
        icon.Children.Add(_iconWave);

        _text = new TextBlock
        {
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };

        _divider = new Border
        {
            Width = 1,
            Height = 24,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _action = new TextBlock
        {
            FontSize = 15.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        // r266：右侧落点不再只是红字，给它一块实心红包，教室大屏上一眼就知道按哪儿
        _actionBg = new Border
        {
            Height = 38,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _action,
        };

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(_divider);
        right.Children.Add(_actionBg);

        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0) };
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(icon);
        row.Children.Add(right);
        row.Children.Add(_text);

        _shell = new Border
        {
            Width = BarWidth,
            Height = BarHeight,
            CornerRadius = new CornerRadius(BarHeight / 2),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 0, 16, 0),
            Child = row,
            // ★ 大屏上那条白胶囊贴在亮色课件上会糊掉：给一层轻投影把它浮出来
            Effect = new DropShadowEffect
            {
                BlurRadius = 14, ShadowDepth = 2, Opacity = 0.32, Color = Colors.Black
            },
        };
        _shell.RenderTransform = _shift;

        var root = new Grid();
        root.Children.Add(_shell);
        Content = root;

        SourceInitialized += (_, _) =>
        {
            try
            {
                var h = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong32(h, GWL_EXSTYLE);
                SetWindowLong32(h, GWL_EXSTYLE,
                    (int)(ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
            }
            catch { }
        };

        _pressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Controls.VoiceStopChip.LongPressMs) };
        _pressTimer.Tick += (_, _) => LongPress();

        _holdTimer = new DispatcherTimer();
        _holdTimer.Tick += (_, _) => { _holdTimer.Stop(); FadeOut(); };

        MouseLeftButtonDown += OnDown;
        MouseLeftButtonUp += OnUp;
        MouseLeave += (_, _) => { if (!_longFired) CancelPress(); };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr h, int idx);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr h, int idx, int value);

    // ---------- 显示 / 隐藏 ----------

    /// <summary>按会话刷新内容。已经在屏时只换字，不重播入场动画。</summary>
    internal void Apply(SpeechSession s)
    {
        Brush fg, actionBgBrush;
        string text, action;
        bool waves;

        switch (s.Phase)
        {
            case SpeechPhase.Muted:
                fg = BrushOf("WarnSubTextBrush", "#B07620");
                actionBgBrush = BrushOf("WarnSubTextBrush", "#B07620");
                text = "静音中";
                action = "恢复播报";
                waves = false;
                break;
            case SpeechPhase.Stopped:
                fg = BrushOf("MutedBrush", "#667085");
                actionBgBrush = Brushes.Transparent;
                text = "已停止";
                action = "";
                waves = false;
                break;
            default:
                fg = BrushOf("PrimaryBrush", "#1E4FA3");
                // ★ r266：右侧落点做成实心红按钮「停止播报」，教室大屏一眼能看到按哪儿
                actionBgBrush = BrushOf("DangerBrush", "#C0392B");
                text = s.ItemCount > 1 ? $"正在播报 · {s.ItemCount} 条" : "正在播报";
                action = "停止播报";
                waves = true;
                break;
        }

        _text.Text = text;
        _action.Text = action;
        _action.Visibility = string.IsNullOrEmpty(action) ? Visibility.Collapsed : Visibility.Visible;
        _actionBg.Visibility = _action.Visibility;
        _divider.Visibility = _action.Visibility;
        _actionBg.Background = actionBgBrush;

        _text.Foreground = fg;
        _action.Foreground = Brushes.White;
        _iconBody.Fill = fg;
        _iconWave.Stroke = fg;
        _iconWave.Visibility = waves ? Visibility.Visible : Visibility.Collapsed;

        _shell.Background = s.Phase == SpeechPhase.Muted
            ? BrushOf("WarnSoftBrush", "#FFF6E5")
            : BrushOf("CardBrush", "#FFFFFF");
        _shell.BorderBrush = s.Phase == SpeechPhase.Muted
            ? BrushOf("WarnBorderBrush", "#F0DCB0")
            : BrushOf("LineBrush", "#E1E6EE");

        ToolTip = s.Phase == SpeechPhase.Muted
            ? "单击恢复播报"
            : (s.Phase == SpeechPhase.Stopped ? "已停止这条播报" : VoiceMute.Hint);

        if (!_visibleShown) FadeIn();
        else if (s.Phase == SpeechPhase.Muted) HoldThenFade(MutedHold);
        else if (s.Phase == SpeechPhase.Stopped) HoldThenFade(StoppedHold);
        else _holdTimer.Stop();     // 正在念：一直挂着，念完由会话自己收尾
    }

    internal void FadeIn()
    {
        try
        {
            PlaceTopCenter();
            Opacity = 0;
            _shift.Y = -6;
            // ★ r266：全屏裁决窗与本条同为 Topmost，按 Z 序先后可能把它压在下面。
            //   每次出场重钉一次 Topmost，保证「真正全局」不是空话。
            try { Topmost = false; Topmost = true; } catch { }
            Show();
            _visibleShown = true;
            VoiceBar.DiagFadeIn++;

            var dur = new Duration(TimeSpan.FromMilliseconds(150));
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            _shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, dur)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
        catch { }
    }

    internal void FadeOut()
    {
        if (!_visibleShown) return;
        try
        {
            _visibleShown = false;
            _holdTimer.Stop();

            var dur = new Duration(TimeSpan.FromMilliseconds(200));
            var fade = new DoubleAnimation(Opacity, 0, dur);
            fade.Completed += (_, _) =>
            {
                // ★ 必须回头看一眼「这期间是不是又被叫回来了」：淡出是 200ms 动画，
                //   裁决窗恰好在这 200ms 内收起（或热键让播报重新开始）时，
                //   不判断就会把刚 Show() 出来的窗口又 Hide() 掉 —— 表现是「条子闪一下没了」。
                if (_visibleShown) return;
                try { Hide(); Opacity = 1; } catch { }
            };
            BeginAnimation(OpacityProperty, fade);
        }
        catch
        {
            try { Hide(); } catch { }
        }
    }

    private void HoldThenFade(TimeSpan hold)
    {
        _holdTimer.Stop();
        _holdTimer.Interval = hold;
        _holdTimer.Start();
    }

    /// <summary>顶部居中：按窗口所在屏的工作区（逻辑像素）算，并在屏宽不够时收进屏幕。</summary>
    private void PlaceTopCenter()
    {
        try
        {
            var a = FloatingHelper.WorkAreaDip(this);
            double left = a.Left + Math.Max(0, (a.Width - Width) / 2);
            double top = a.Top + 12;
            var r = FloatingHelper.ClampRectDip(this, new Rect(left, top, Width, Height));
            Left = r.X;
            Top = r.Y;
        }
        catch { }
    }

    // ---------- 手势 ----------

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (!_visibleShown) return;
        e.Handled = true;
        _pressTimer.Stop();
        _longFired = false;
        _pressed = true;
        CaptureMouse();
        _shell.Opacity = 0.75;
        _pressTimer.Start();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (IsMouseCaptured) ReleaseMouseCapture();
        _pressTimer.Stop();

        bool longFired = _longFired;
        _longFired = false;
        _pressed = false;
        _shell.Opacity = 1;

        if (longFired) return;

        if (VoiceSpeaker.IsMuted) VoiceMute.End();
        else VoiceSpeaker.Stop();
        VoiceBar.Sync();
    }

    private void LongPress()
    {
        _pressTimer.Stop();
        if (!_pressed) return;
        _longFired = true;
        if (!VoiceSpeaker.IsMuted) VoiceMute.MuteNow(out _, out _);
        if (IsMouseCaptured) ReleaseMouseCapture();
        _shell.Opacity = 1;
        VoiceBar.Sync();
    }

    private void CancelPress()
    {
        _pressed = false;
        _pressTimer.Stop();
        if (IsMouseCaptured) ReleaseMouseCapture();
        _shell.Opacity = 1;
    }

    /// <summary>取主题色；拿不到就用兜底色（诊断模式 / 资源还没加载时也不能崩）。</summary>
    private static Brush BrushOf(string key, string fallbackHex)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { }
        try { return (Brush)new BrushConverter().ConvertFromString(fallbackHex)!; }
        catch { return Brushes.Gray; }
    }
}
