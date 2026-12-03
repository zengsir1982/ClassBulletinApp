using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 工作台页标题的格式设置。<b>两台机器共用同一个窗口、同一套控件</b>，只有取值范围和默认值不同：
/// <list type="bullet">
/// <item><b>教室机</b>：改「某班工作台」，5–96 号，默认 24 号黑色加粗（r232 起，原来是 56 号跟随主题）。</item>
/// <item><b>教师机</b>：改「某某老师工作台」，5–48 号，默认 20 号常规 —— 笔记本上 48 号已经顶满一屏。</item>
/// </list>
/// <para>★ r231：原来教室机走档位选择器（13/18/24…88，且自带颜色按钮），教师机走精确滑杆，
/// 两台机器的界面和说法都不一样。现在统一成「滑杆 + 号数 + −1/+1 + 加粗 + 文字颜色」一条，
/// 教室机的取值也从档位改成精确磅值（见 <see cref="AppSettings.ClassroomTitleStyle"/> 的注释）。</para>
/// <para>★ 两台机器分开存：老师在自己笔记本上把标题调到 14 号，不该把教室大屏也调小。只改本机，不进数据包。</para>
/// </summary>
public sealed class WorkbenchTitleStyleWindow : Window
{
    private readonly bool _classroom;

    /// <summary>编辑期副本，点「保存」才写回设置。</summary>
    private readonly WorkbenchTextStyle _exact = new();

    private readonly TextBlock _preview = new();
    private Slider? _slider;
    private TextBlock? _sizeText;
    private System.Windows.Controls.CheckBox? _chkBold;
    private readonly List<(Border Box, string Hex)> _swatches = new();

    private double MaxSize => _classroom ? 96 : 48;
    private double DefaultSize => _classroom ? 24 : 20;
    private bool DefaultBold => _classroom;

    /// <param name="classroom">true = 教室机大屏标题；false = 教师机工作台标题。</param>
    public WorkbenchTitleStyleWindow(bool classroom = true)
    {
        _classroom = classroom;

        var src = classroom
            ? Store.LoadSettings().ClassroomTitleStyle
            : Store.LoadSettings().WorkspaceTitleStyle;
        _exact.CopyWorkFrom(src ?? DefaultStyle());
        // 老配置只有档位（sizeLevel）没有 size：换算成磅值，滑杆才有东西可停
        if (_exact.Size <= 0) _exact.Size = _exact.ResolveSize(DefaultSize);
        _exact.Size = Math.Clamp(_exact.Size, WorkbenchTextStyle.MinSize, MaxSize);

        Title = classroom ? "教室大屏标题格式" : "工作台标题格式";
        Width = 660;
        // 高度跟着内容走：写死高度总有一种模式底下留一大片空白
        SizeToContent = SizeToContent.Height;
        MinWidth = 560;
        MinHeight = 200;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = TryBrush("BarSurfaceBrush", Brushes.White);

        var root = new Grid { Margin = new Thickness(16) };
        for (int i = 0; i < 5; i++)
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var intro = new TextBlock
        {
            Text = classroom
                ? "只影响教室机「某班工作台」的页标题（5–96 号）。默认 24 号黑色加粗；"
                  + "调完立即在本机保存，不随数据包下发。"
                : "只影响这台电脑工作台页的标题（「某某老师工作台」，5–48 号）。默认 20 号常规；"
                  + "和教室大屏分开存，互不影响。",
            FontSize = 12,
            Foreground = TryBrush("MutedBrush", Brushes.Gray),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        var previewCard = new Border
        {
            Background = TryBrush("CardBrush", Brushes.White),
            BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var previewLabel = new TextBlock
        {
            Text = "预览",
            FontSize = 12,
            Foreground = TryBrush("MutedBrush", Brushes.Gray)
        };
        _preview.Text = classroom ? "七年级(1)班工作台" : "孙静老师工作台";
        _preview.TextTrimming = TextTrimming.CharacterEllipsis;
        _preview.TextWrapping = TextWrapping.NoWrap;
        var previewDock = new DockPanel();
        DockPanel.SetDock(previewLabel, Dock.Top);
        previewDock.Children.Add(previewLabel);
        previewDock.Children.Add(_preview);
        previewCard.Child = previewDock;
        Grid.SetRow(previewCard, 1);
        root.Children.Add(previewCard);

        var sizeCard = MakeBarCard();
        sizeCard.Child = BuildSizeBar();
        Grid.SetRow(sizeCard, 2);
        root.Children.Add(sizeCard);

        var colorCard = MakeBarCard();
        colorCard.Child = BuildColorBar();
        Grid.SetRow(colorCard, 3);
        root.Children.Add(colorCard);

        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 2, 0, 0) };
        var restore = new Button
        {
            Content = classroom ? "恢复默认（24 号黑色加粗）" : "恢复默认（20 号常规）",
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 13
        };
        restore.Click += (_, _) =>
        {
            _exact.CopyWorkFrom(DefaultStyle());
            PushToBar();
            ApplyPreview();
        };
        DockPanel.SetDock(restore, Dock.Left);
        buttons.Children.Add(restore);

        var save = new Button
        {
            Content = "保存",
            Padding = new Thickness(20, 6, 20, 6),
            FontSize = 13,
            Margin = new Thickness(8, 0, 0, 0)
        };
        save.Click += (_, _) =>
        {
            var st = Store.LoadSettings();
            var copy = _exact.Clone();
            // 存精确磅值以后就把档位清掉，免得两份值打架时以档位为准
            copy.SizeLevel = 0;
            if (classroom) st.ClassroomTitleStyle = copy;
            else st.WorkspaceTitleStyle = copy;
            Store.SaveSettings(st);
            DialogResult = true;
            Close();
        };
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(save);

        var cancel = new Button
        {
            Content = "取消",
            Padding = new Thickness(16, 6, 16, 6),
            FontSize = 13,
            Margin = new Thickness(8, 0, 0, 0)
        };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);

        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            PushToBar();
            ApplyPreview();
        };
    }

    /// <summary>一行工具条的白卡外壳（和卡片格式窗同一套观感）。</summary>
    private Border MakeBarCard() => new()
    {
        Background = TryBrush("CardBrush", Brushes.White),
        BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(10, 8, 10, 8),
        Margin = new Thickness(0, 0, 0, 10)
    };

    /// <summary>字号行：字号 −1 滑杆 +1 号数 加粗。两台机器完全一样，只有范围不同。</summary>
    private UIElement BuildSizeBar()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 标签
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 滑杆
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 号数
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // −1 +1
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 加粗

        var label = new TextBlock
        {
            Text = "字号",
            FontSize = 13,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        // 不吸附刻度：5~96 每个整数都能落，12.5 这种历史半档值也不会被顶成 12/13
        _slider = new Slider
        {
            Minimum = WorkbenchTextStyle.MinSize,
            Maximum = MaxSize,
            SmallChange = 1,
            LargeChange = 5,
            IsSnapToTickEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _slider.ValueChanged += (_, _) =>
        {
            if (_sizeText == null) return;
            double v = Math.Round(_slider!.Value);
            _exact.Size = v;
            _sizeText.Text = v + " 号";
            ApplyPreview();
        };
        Grid.SetColumn(_slider, 1);
        grid.Children.Add(_slider);

        _sizeText = new TextBlock
        {
            Text = DefaultSize + " 号",
            Width = 60,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_sizeText, 2);
        grid.Children.Add(_sizeText);

        var down = new Button { Content = "−1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13, Margin = new Thickness(0, 0, 6, 0) };
        down.Click += (_, _) => Nudge(-1);
        Grid.SetColumn(down, 3);
        grid.Children.Add(down);

        var up = new Button { Content = "+1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13, Margin = new Thickness(0, 0, 10, 0) };
        up.Click += (_, _) => Nudge(+1);
        Grid.SetColumn(up, 4);
        grid.Children.Add(up);

        _chkBold = new System.Windows.Controls.CheckBox
        {
            Content = "加粗",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 4, 0)
        };
        _chkBold.Checked += (_, _) => { _exact.Bold = true; ApplyPreview(); };
        _chkBold.Unchecked += (_, _) => { _exact.Bold = false; ApplyPreview(); };
        Grid.SetColumn(_chkBold, 5);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_chkBold);

        return grid;
    }

    /// <summary>颜色行：一排色块 + 「跟随主题」。空串 = 跟随主题色。</summary>
    private UIElement BuildColorBar()
    {
        var row = new DockPanel { LastChildFill = true };
        var label = new TextBlock
        {
            Text = "文字颜色",
            FontSize = 13,
            Width = 60,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryBrush("BodyBrush", Brushes.Black)
        };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);

        var wrap = new WrapPanel();
        foreach (var c in EditorStyleOptions.Colors())
        {
            var box = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = c.Name,
                Background = ParseBrush(c.Value, Brushes.Black),
                BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
                BorderThickness = new Thickness(1)
            };
            string hex = c.Value;
            box.MouseLeftButtonUp += (_, _) => { _exact.Color = hex; SyncSwatches(); ApplyPreview(); };
            _swatches.Add((box, hex));
            wrap.Children.Add(box);
        }

        var theme = new Button
        {
            Content = "跟随主题",
            FontSize = 12,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(2, 0, 0, 6)
        };
        theme.Click += (_, _) => { _exact.Color = ""; SyncSwatches(); ApplyPreview(); };
        wrap.Children.Add(theme);

        row.Children.Add(wrap);
        return row;
    }

    private void SyncSwatches()
    {
        string cur = (_exact.Color ?? "").Trim();
        foreach (var (box, hex) in _swatches)
        {
            bool on = string.Equals(hex, cur, StringComparison.OrdinalIgnoreCase);
            box.BorderThickness = new Thickness(on ? 2 : 1);
            box.BorderBrush = on
                ? TryBrush("PrimaryBrush", Brushes.RoyalBlue)
                : TryBrush("LineBrush", Brushes.LightGray);
        }
    }

    private void Nudge(double delta)
    {
        if (_slider == null) return;
        _slider.Value = Math.Clamp(Math.Round(_slider.Value) + delta,
            WorkbenchTextStyle.MinSize, _slider.Maximum);
    }

    /// <summary>把 _exact 灌进滑杆 / 号数框 / 加粗框（不触发回写）。</summary>
    private void PushToBar()
    {
        if (_slider == null) return;
        double v = Math.Clamp(_exact.Size > 0 ? _exact.Size : DefaultSize,
            WorkbenchTextStyle.MinSize, _slider.Maximum);
        _slider.Value = v;
        if (_sizeText != null) _sizeText.Text = Math.Round(v) + " 号";
        if (_chkBold != null) _chkBold.IsChecked = _exact.Bold;
        SyncSwatches();
    }

    /// <summary>默认值：教室机 24 号黑色加粗（r232），教师机 20 号常规（= 页标题样式 FsPage 原值）。</summary>
    internal static WorkbenchTextStyle DefaultStyle() => new() { Size = 24, Bold = true, Color = "#000000" };

    /// <summary>教师机默认 20 号常规。</summary>
    internal static WorkbenchTextStyle WorkspaceDefault() => new() { Size = 20, Bold = false, Color = "" };

    private void ApplyPreview()
    {
        double size = _exact.Size > 0 ? _exact.Size : DefaultSize;
        _preview.FontSize = Math.Clamp(size, WorkbenchTextStyle.MinSize, MaxSize);
        _preview.FontWeight = _exact.Bold ? FontWeights.Bold : FontWeights.Normal;
        if (string.IsNullOrWhiteSpace(_exact.Color))
        {
            _preview.ClearValue(TextBlock.ForegroundProperty);
            return;
        }
        try
        {
            _preview.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_exact.Color));
        }
        catch
        {
            _preview.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private static SolidColorBrush ParseBrush(string? hex, Brush fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch { }
        return fallback as SolidColorBrush ?? Brushes.Black;
    }

    private static Brush TryBrush(string key, Brush fallback)
        => System.Windows.Application.Current?.TryFindResource(key) as Brush ?? fallback;
}
