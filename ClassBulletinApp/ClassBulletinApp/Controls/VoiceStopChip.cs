using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
// ★ UseWindowsForms=true → System.Drawing / System.Windows.Forms 进了隐式 using，
//   这些名字不显式指定就 CS0104。
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace ClassBulletinApp.Controls;

/// <summary>
/// 「停止播报」胶囊（r264，r265 放大）：三种尺寸 ——
/// 弹窗卡头 36 高（实心红底白字，大屏上一眼能找到）、主窗状态栏 30 高紧凑版、
/// 通知条 34×34 白底红图标圆钮。单击区不小于整颗控件。
///
/// <para><b>为什么要有它</b>：一次播报可能长达一两分钟（课间把上课期间攒下的变更单一次念完），
/// 而原来的打断入口全在「不显眼的角落」——悬浮课表小按钮、托盘右键、主窗 <c>Ctrl+M</c>。
/// 教室里最常遇到的情形是：正在念，人站在大屏前，全屏裁决窗 / 提醒卡都在眼前，
/// 却没有一处可以按。</para>
///
/// <para><b>三态</b>：在念（实心红「停止播报」）/ 已停止（浅灰「已停止」）/ 静音中（琥珀「静音中」）。
/// 没有播报时整颗自动 <see cref="Visibility"/>=Collapsed，宿主窗口不必自己判断。</para>
///
/// <para><b>手势</b>：单击 = 停这一句；长按 600ms = 静音到下课（静音中单击 = 恢复播报）。
/// ★ 长按后要吃掉后续的「单击」，否则一次长按会先静音、立刻又被当成单击解除。</para>
/// </summary>
internal sealed class VoiceStopChip : Grid
{
    /// <summary>长按判定阈值：600ms。与设置页说明、帮助文档里的数字保持一致。</summary>
    internal const int LongPressMs = 600;

    // r265：原来的 26 高 / 12.5 字在教室大屏上太迷你，且蓝卡上「蓝字透蓝底」几乎看不见。
    //  弹窗里一律实心红底白字；通知条圆钮白底红图标（那条本身是深蓝）。
    private const double PillHeight = 36;
    private const double CompactHeight = 30;
    private const double CircleSize = 34;

    private readonly Border _box;
    private readonly Path _iconBody;
    private readonly Path _iconWave;
    private readonly TextBlock? _label;
    private readonly DispatcherTimer _pressTimer;

    /// <summary>圆形图标版：只画喇叭、不带文字（通知条右端那颗圆钮用）。</summary>
    private readonly bool _circle;

    /// <summary>紧凑胶囊：主窗状态栏专用，30 高，避免播报时把底栏撑高。</summary>
    private readonly bool _compact;

    private double ChipHeight => _circle ? CircleSize : (_compact ? CompactHeight : PillHeight);

    private bool _pressed;
    private bool _longFired;
    private bool _subscribed;

    /// <summary>静音中单击时通知宿主（顶部播报条据此立即收起「静音中」提示）。</summary>
    internal event Action? MuteEnded;

    internal VoiceStopChip() : this(false, false) { }

    internal VoiceStopChip(bool circle) : this(circle, false) { }

    /// <param name="circle">true = 34×34 白底红图标圆钮（贴在深蓝通知条上）。</param>
    /// <param name="compact">true = 30 高紧凑胶囊（主窗状态栏，避免把底栏撑高）。</param>
    internal VoiceStopChip(bool circle, bool compact)
    {
        _circle = circle;
        _compact = !circle && compact;
        Height = ChipHeight;
        MinWidth = circle ? CircleSize : (_compact ? 98 : 116);
        Width = circle ? CircleSize : double.NaN;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;      // 空白处也要接住点击
        SnapsToDevicePixels = true;

        double iconSize = circle ? 17 : (_compact ? 14 : 16);
        _box = new Border
        {
            Height = ChipHeight,
            CornerRadius = new CornerRadius(ChipHeight / 2),
            BorderThickness = new Thickness(circle ? 1 : 0),
            Padding = new Thickness(circle ? 0 : (_compact ? 11 : 14), 0,
                                    circle ? 0 : (_compact ? 11 : 14), 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
        };
        if (!circle)
        {
            // 实心色块压在白卡 / 蓝卡 / 透明状态栏上都要有一点点脱离感
            _box.Effect = new DropShadowEffect
            {
                BlurRadius = 8, ShadowDepth = 1, Opacity = 0.28, Color = Colors.Black
            };
        }

        _iconBody = new Path
        {
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M2,5 L4.6,5 L7.9,2 L7.9,11 L4.6,8 L2,8 Z"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        _iconWave = new Path
        {
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M9.6,4.3 A3.4,3.4 0 0 1 9.6,8.7 M11.6,2.6 A6,6 0 0 1 11.6,10.4"),
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 图标与文字叠在同一个格子里：说话时才画声波，其它状态只画喇叭
        var icon = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            Margin = new Thickness(0, 0, circle ? 0 : (_compact ? 4 : 6), 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.Children.Add(_iconBody);
        icon.Children.Add(_iconWave);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        row.Children.Add(icon);

        if (circle)
        {
            // 圆形版没有文字位：整颗只有喇叭图标（深色通知条上靠白色描线读得出来）
            _box.ToolTip = VoiceMute.Hint;
        }
        else
        {
            _label = new TextBlock
            {
                FontSize = _compact ? 12.5 : 14,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(_label);
        }

        _box.Child = row;
        Children.Add(_box);

        _pressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LongPressMs) };
        _pressTimer.Tick += (_, _) => LongPress();

        Loaded += (_, _) => Subscribe(true);
        Unloaded += (_, _) => { Subscribe(false); StopTimer(); };
        IsVisibleChanged += (_, _) => Refresh();

        MouseLeftButtonDown += OnDown;
        MouseLeftButtonUp += OnUp;
        MouseLeave += (_, _) => { if (!_longFired) CancelPress(); };

        Refresh();
    }

    private void Subscribe(bool on)
    {
        if (on == _subscribed) return;
        _subscribed = on;
        if (on) AppEvents.VoiceStateChanged += Refresh;
        else AppEvents.VoiceStateChanged -= Refresh;
    }

    // ── 手势 ──────────────────────────────────────────────

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsVisible) return;
        e.Handled = true;
        _pressTimer.Stop();
        _longFired = false;
        _pressed = true;
        CaptureMouse();
        ApplyPressVisual();
        _pressTimer.Start();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (IsMouseCaptured) ReleaseMouseCapture();
        StopTimer();

        bool longFired = _longFired;
        _longFired = false;
        _pressed = false;

        if (!longFired) ShortClick();
        Refresh();
    }

    private void LongPress()
    {
        StopTimer();
        if (!_pressed) return;
        _longFired = true;

        if (VoiceSpeaker.IsMuted) return;      // 已经静音了，长按不再叠加
        VoiceMute.MuteNow(out _, out _);
        if (IsMouseCaptured) ReleaseMouseCapture();
        ApplyPressVisual();
        Refresh();
    }

    private void ShortClick()
    {
        if (VoiceSpeaker.IsMuted)
        {
            VoiceMute.End();
            MuteEnded?.Invoke();
        }
        else
        {
            VoiceSpeaker.Stop();
        }
    }

    private void CancelPress()
    {
        _pressed = false;
        StopTimer();
        if (IsMouseCaptured) ReleaseMouseCapture();
        ApplyPressVisual();
    }

    private void StopTimer() => _pressTimer.Stop();

    // ── 外观 ──────────────────────────────────────────────

    /// <summary>三态刷新。没有播报、也没静音 → 整颗收起（宿主不必自己管可见性）。</summary>
    internal void Refresh()
    {
        var cur = VoiceSpeaker.Current;
        bool muted = VoiceSpeaker.IsMuted;

        if (!muted && cur == null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;

        Brush fg, bg, border;
        string text;
        bool waves;

        if (muted)
        {
            // 琥珀实心：在蓝卡 / 白卡 / 深蓝通知条上都能一眼读出「现在是静音态」
            fg = BrushOf("WarnSubTextBrush", "#8A5A12");
            bg = BrushOf("WarnSoftBrush", "#FFF0C9");
            border = BrushOf("WarnBorderBrush", "#E8C677");
            text = "静音中";
            waves = false;
            ToolTip = "单击恢复播报　·　" + VoiceMute.Describe(VoiceSpeaker.MuteUntil);
        }
        else if (cur!.Phase == SpeechPhase.Stopped)
        {
            // 终态刻意低调，但仍给浅灰实心块，免得在蓝卡上灰字透蓝底看不见
            fg = BrushOf("MutedBrush", "#667085");
            bg = BrushOf("BarSurfaceBrush", "#EEF1F6");
            border = BrushOf("LineBrush", "#E1E6EE");
            text = "已停止";
            waves = false;
            ToolTip = "已停止这条播报";
        }
        else if (_circle)
        {
            // 通知条本身是深蓝：白底红图标最跳，也和右边那颗红色「今日换课」徽章区分开
            fg = BrushOf("DangerBrush", "#C0392B");
            bg = BrushOf("", "#FFFFFF");
            border = BrushOf("", "#66FFFFFF");
            text = "";
            waves = true;
            ToolTip = VoiceMute.Hint;
        }
        else
        {
            // ★ r265：实心红底白字。原来「主色字 + 透明底」贴在蓝色提醒卡上等于隐形；
            //   文案也按用户口径写全「停止播报」，不能只写「停止」。
            fg = BrushOf("", "#FFFFFF");
            bg = BrushOf("DangerBrush", "#C0392B");
            border = Brushes.Transparent;
            text = "停止播报";
            waves = true;
            ToolTip = VoiceMute.Hint;
        }

        if (_label != null)
        {
            if (_label.Text != text) _label.Text = text;
            _label.Foreground = fg;
        }
        _iconBody.Fill = fg;
        _iconWave.Stroke = fg;
        _iconWave.Visibility = waves ? Visibility.Visible : Visibility.Collapsed;

        _box.BorderBrush = border;
        _box.Background = bg;
    }

    private void ApplyPressVisual()
    {
        // 实心按钮靠透明度表达按下 / 悬停，不再换底色（换底色在蓝卡上会把按钮"抹掉"）
        _box.Opacity = _pressed ? 0.72 : (IsMouseOver ? 0.9 : 1.0);
    }

    /// <summary>取主题色；主题切换后重新取一次，拿不到就用给定兜底色（诊断模式下没有 Application 资源）。</summary>
    private static Brush BrushOf(string key, string fallbackHex)
    {
        try
        {
            if (key.Length > 0 && Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { }
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(fallbackHex)!;
        }
        catch
        {
            return Brushes.Gray;
        }
    }
}
