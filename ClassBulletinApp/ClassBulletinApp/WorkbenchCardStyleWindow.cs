using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
// 项目同时引用 WinForms（托盘），ListBox / CheckBox 同名，这里明确指向 WPF 控件
using ListBox = System.Windows.Controls.ListBox;
using CheckBox = System.Windows.Controls.CheckBox;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 工作台卡片格式：<b>教师机与教室机各一套</b>。
/// <para>左边选「全部卡片（默认）」或某一张卡，右边调字号（5–96，1 号步进）、加粗、
/// 文字颜色、<b>卡片底色</b>。改一张卡就只影响那一张，别的卡仍跟随默认。</para>
/// <para>★ 字号用精确磅值（不再受 13/18/24/32… 八档限制）：老师想 26 号就是 26 号。
/// 存进 <see cref="AppSettings.WorkspaceCardTextStyle"/> / <c>ClassroomCardTextStyle</c>
/// 与两张逐卡字典，只在本机生效，不随数据包下发。</para>
/// </summary>
public sealed class WorkbenchCardStyleWindow : Window
{
    /// <summary>卡片清单：键 → 标题 → 出现范围（B 两边都有 / C 只在教室机 / T 只在教师机）。</summary>
    private static readonly (string Key, string Title, char Scope)[] CardTable =
    {
        (WorkspaceModuleKeys.Todo, "需要你处理", 'B'),
        (WorkspaceModuleKeys.ClassroomHomework, "作业公示", 'C'),
        (WorkspaceModuleKeys.ClassroomMissing, "缺交名单", 'C'),
        (WorkspaceModuleKeys.Classes, "我的任教班", 'T'),
        (WorkspaceModuleKeys.Schedule, "课程表", 'B'),
        (WorkspaceModuleKeys.Duty, "今日值日", 'B'),
        (WorkspaceModuleKeys.Notice, "通知公告", 'B'),
        (WorkspaceModuleKeys.CustomNotes, "自定义便签", 'B'),
        (WorkspaceModuleKeys.Grades, "成绩速览", 'T'),
        (WorkspaceModuleKeys.Ledger, "消息台账", 'B'),
        (WorkspaceModuleKeys.Countdown, "倒计时", 'B'),
        (WorkspaceModuleKeys.Agenda, "个人日程", 'T'),
        (WorkspaceModuleKeys.Resources, "资料管理", 'T'),
        (WorkspaceModuleKeys.Admin, "管理员工具", 'T')
    };

    /// <summary>底色预设：浅色系为主，压在深色主题上也不至于看不清字。</summary>
    private static readonly (string Name, string Hex)[] BackgroundPresets =
    {
        ("白色", "#FFFFFF"),
        ("浅灰", "#F4F6F9"),
        ("浅蓝", "#EAF2FF"),
        ("浅绿", "#EAF7EE"),
        ("浅黄", "#FFF7E6"),
        ("浅粉", "#FDECEF"),
        ("浅紫", "#F1ECFF"),
        ("深蓝灰", "#2B3440")
    };

    /// <summary>「跟随便签」只对这几张卡有意义：它们的每一行都来自一条带颜色的便签。</summary>
    private static readonly HashSet<string> NoteInheritKeys = new(StringComparer.Ordinal)
    {
        WorkspaceModuleKeys.Notice,
        WorkspaceModuleKeys.CustomNotes,
        WorkspaceModuleKeys.ClassroomHomework,
        WorkspaceModuleKeys.ClassroomMissing,
        WorkspaceModuleKeys.Duty
    };

    private readonly bool _classroom;
    private readonly WorkbenchTextStyle _global = new();
    private readonly Dictionary<string, WorkbenchCardStyle> _cards = new(StringComparer.Ordinal);
    private readonly List<CardStyleItem> _items = new();

    private readonly ListBox _list = new();
    private readonly TextBlock _head = new();
    private readonly CheckBox _chkFollow = new();
    private readonly Slider _slider = new();
    private readonly TextBlock _sizeText = new();
    private readonly TextBlock _sizeHint = new();
    private readonly TextBlock _inkNoteHint = new();
    private readonly CheckBox _chkBold = new();
    private readonly Border _previewCard = new();
    private readonly TextBlock _pvTitle = new();
    private readonly TextBlock _pvMeta = new();
    private readonly List<TextBlock> _pvRows = new();

    // r269：倒计时卡专属的两个字号（事件名 / 天数），0 = 跟卡片字号走
    private readonly Slider _cdNameSlider = new();
    private readonly Slider _cdNumSlider = new();
    private readonly TextBlock _cdNameText = new();
    private readonly TextBlock _cdNumText = new();
    private readonly StackPanel _cdPanel = new();

    private SwatchPicker? _inkPicker;
    private SwatchPicker? _bgPicker;
    private CardStyleItem? _current;
    private bool _sync;

    public WorkbenchCardStyleWindow() : this(false) { }

    public WorkbenchCardStyleWindow(bool classroom)
    {
        _classroom = classroom;
        var src = Store.LoadSettings();
        var global = classroom ? src.ClassroomCardTextStyle : src.WorkspaceCardTextStyle;
        _global.CopyWorkFrom(global ?? new WorkbenchTextStyle());
        if (_global.Size <= 0 && _global.SizeLevel <= 0) _global.Size = DefaultSize;
        foreach (var kv in (classroom ? src.ClassroomCardStyles : src.WorkspaceCardStyles) ?? new())
            if (kv.Value != null) _cards[kv.Key] = kv.Value.Clone();

        Title = classroom ? "教室机工作台卡片格式" : "我的工作台卡片格式";
        Width = 960;
        Height = 700;
        MinWidth = 780;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = TryBrush("BarSurfaceBrush", Brushes.White);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var intro = new TextBlock
        {
            Text = classroom
                ? "左边选一张卡，右边只改这一张：字号（5–96，可 1 号微调）、加粗、文字颜色、卡片底色。"
                  + "文字颜色旁的「跟随便签」会让每行用自己那条便签的标题 / 科目 / 内容颜色。"
                  + "没单独设过的卡跟随「全部卡片（默认）」。只影响这台教室机，不改教师机和数据包。"
                : "左边选一张卡，右边只改这一张：字号（5–48，可 1 号微调）、加粗、文字颜色、卡片底色。"
                  + "文字颜色旁的「跟随便签」会让每行用自己那条便签的颜色。"
                  + "没单独设过的卡跟随「全部卡片（默认）」，默认 12.5 号和原来一模一样。",
            FontSize = 12,
            Foreground = TryBrush("MutedBrush", Brushes.Gray),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(212) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _list.BorderThickness = new Thickness(0);
        _list.Background = TryBrush("CardBrush", Brushes.White);
        _list.DisplayMemberPath = "Display";
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is CardStyleItem item) Select(item);
        };
        var listHost = new Border
        {
            Background = TryBrush("CardBrush", Brushes.White),
            BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 0, 12, 0),
            Child = _list
        };
        Grid.SetColumn(listHost, 0);
        body.Children.Add(listHost);

        var right = BuildRightPanel();
        Grid.SetColumn(right, 1);
        body.Children.Add(right);

        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 16, 0, 0) };
        var restore = new Button { Content = "全部恢复默认", Padding = new Thickness(12, 6, 12, 6), FontSize = 13 };
        restore.Click += (_, _) => RestoreDefaults();
        DockPanel.SetDock(restore, Dock.Left);
        buttons.Children.Add(restore);

        var save = new Button { Content = "保存", Padding = new Thickness(20, 6, 20, 6), FontSize = 13, Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) => SaveAndClose();
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(save);

        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 6, 16, 6), FontSize = 13, Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);

        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        Content = root;

        BuildItems();
        Loaded += (_, _) =>
        {
            // 截图 / 诊断会先选好某张卡再 Show：已经选过就别抢回「全部卡片」
            if (_list.SelectedIndex < 0) _list.SelectedIndex = 0;
            UpdatePreview();
        };
    }

    /// <summary>教室机默认 20 号黑色（r232 起，原为 24 号跟随主题），教师机默认 12.5 号（和原来一致）。</summary>
    private double DefaultSize => _classroom ? 20 : 12.5;

    // r230：下限从 12 放到 5。老师会拿它当"小字备注"，卡在 12 号反而挡路。
    private double MinSize => WorkbenchTextStyle.MinSize;
    private double MaxSize => _classroom ? 96 : 48;

    // ---------------- 右侧面板 ----------------

    private UIElement BuildRightPanel()
    {
        var panel = new StackPanel { Margin = new Thickness(2, 0, 0, 0) };

        _head.FontSize = 15;
        _head.FontWeight = FontWeights.SemiBold;
        _head.Foreground = TryBrush("InkBrush", Brushes.Black);
        _head.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(_head);

        _chkFollow.Content = "跟随默认（这张卡不单独设置）";
        _chkFollow.FontSize = 13;
        _chkFollow.Margin = new Thickness(0, 0, 0, 12);
        _chkFollow.Checked += (_, _) => SetFollow(true);
        _chkFollow.Unchecked += (_, _) => SetFollow(false);
        panel.Children.Add(_chkFollow);

        // 字号：滑杆 1 号步进 + 左右各一个微调按钮（鼠标好按，不用瞄滑杆）
        var sizeRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 6) };
        var sizeLabel = new TextBlock
        {
            Text = "字号", Width = 64, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryBrush("BodyBrush", Brushes.Black)
        };
        DockPanel.SetDock(sizeLabel, Dock.Left);
        sizeRow.Children.Add(sizeLabel);

        var down = new Button { Content = "−1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13 };
        down.Click += (_, _) => NudgeSize(-1);
        DockPanel.SetDock(down, Dock.Left);
        sizeRow.Children.Add(down);

        _sizeText.FontSize = 13;
        _sizeText.MinWidth = 56;
        _sizeText.TextAlignment = TextAlignment.Center;
        _sizeText.VerticalAlignment = VerticalAlignment.Center;
        _sizeText.FontWeight = FontWeights.SemiBold;
        _sizeText.Foreground = TryBrush("InkBrush", Brushes.Black);
        DockPanel.SetDock(_sizeText, Dock.Left);
        sizeRow.Children.Add(_sizeText);

        var up = new Button { Content = "+1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13, Margin = new Thickness(0, 0, 12, 0) };
        up.Click += (_, _) => NudgeSize(+1);
        DockPanel.SetDock(up, Dock.Left);
        sizeRow.Children.Add(up);

        _slider.Minimum = MinSize;
        _slider.Maximum = MaxSize;
        _slider.TickFrequency = 1;
        // ★ 不吸附刻度：教师机默认 12.5 号，吸附会把它顶成 12 或 13，一打开就和实际字号不一致
        _slider.IsSnapToTickEnabled = false;
        _slider.SmallChange = 1;
        _slider.LargeChange = 4;
        // DockPanel 里不给宽度会缩成一条竖线（Slider 的 DesiredSize 是 0）
        _slider.Width = 300;
        _slider.Height = 24;
        _slider.VerticalAlignment = VerticalAlignment.Center;
        _slider.IsMoveToPointEnabled = true;
        _slider.ValueChanged += (_, _) => OnSizeChanged();
        DockPanel.SetDock(_slider, Dock.Right);
        sizeRow.Children.Add(_slider);
        panel.Children.Add(sizeRow);

        _sizeHint.Text = _classroom
            ? "5–96 号，拖动或点 −1/+1 都能改；卡片标题会跟着一起放大，按钮只放大一半。"
            : "5–48 号；拖动或点 −1/+1 都能改，相邻一级就是 1 号。";
        _sizeHint.FontSize = 11.5;
        _sizeHint.Foreground = TryBrush("HintBrush", Brushes.Gray);
        _sizeHint.TextWrapping = TextWrapping.Wrap;
        _sizeHint.Margin = new Thickness(64, 0, 0, 12);
        panel.Children.Add(_sizeHint);

        // r269：倒计时卡专属 —— 「事件名」「天数」两个大字单独设。
        // ★ 这两处本来就比正文大一大截（默认 17 / 38），只压正文根本压不动它们；
        //   便签那边早就是「事件文字 / 剩余天数」两套独立格式，工作台卡片补上同一套口径。
        UIElement CdRow(string label, Slider slider, TextBlock value, bool isNumber)
        {
            var row = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 6) };
            var lb = new TextBlock
            {
                Text = label, Width = 64, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                Foreground = TryBrush("BodyBrush", Brushes.Black)
            };
            DockPanel.SetDock(lb, Dock.Left);
            row.Children.Add(lb);

            var dn = new Button { Content = "−1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13 };
            dn.Click += (_, _) => slider.Value = Math.Max(0, Math.Round(slider.Value) - 1);
            DockPanel.SetDock(dn, Dock.Left);
            row.Children.Add(dn);

            value.FontSize = 13;
            value.MinWidth = 64;
            value.TextAlignment = TextAlignment.Center;
            value.VerticalAlignment = VerticalAlignment.Center;
            value.FontWeight = FontWeights.SemiBold;
            value.Foreground = TryBrush("InkBrush", Brushes.Black);
            DockPanel.SetDock(value, Dock.Left);
            row.Children.Add(value);

            var up = new Button { Content = "+1", Padding = new Thickness(10, 4, 10, 4), FontSize = 13, Margin = new Thickness(0, 0, 12, 0) };
            up.Click += (_, _) => slider.Value = Math.Min(slider.Maximum, Math.Round(slider.Value) + 1);
            DockPanel.SetDock(up, Dock.Left);
            row.Children.Add(up);

            slider.Minimum = 0;
            slider.Maximum = MaxSize;
            slider.TickFrequency = 1;
            slider.IsSnapToTickEnabled = false;
            slider.SmallChange = 1;
            slider.LargeChange = 4;
            slider.Width = 240;
            slider.Height = 24;
            slider.VerticalAlignment = VerticalAlignment.Center;
            slider.IsMoveToPointEnabled = true;
            slider.ValueChanged += (_, _) => OnCdSizeChanged(isNumber);
            DockPanel.SetDock(slider, Dock.Right);
            row.Children.Add(slider);
            return row;
        }

        _cdPanel.Children.Add(CdRow("事件名", _cdNameSlider, _cdNameText, false));
        _cdPanel.Children.Add(CdRow("天数", _cdNumSlider, _cdNumText, true));
        var cdHint = new TextBlock
        {
            Text = "倒计时卡专用：0 = 跟上面的「字号」走；单独设了只影响这两处，别的文字不动。"
                   + "便签里的「事件文字 / 剩余天数」是另一套设置，两边互不影响。",
            FontSize = 11.5,
            Foreground = TryBrush("HintBrush", Brushes.Gray),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(64, 0, 0, 14)
        };
        _cdPanel.Children.Add(cdHint);
        _cdPanel.Visibility = Visibility.Collapsed;
        panel.Children.Add(_cdPanel);

        _chkBold.Content = "文字加粗";
        _chkBold.FontSize = 13;
        _chkBold.Margin = new Thickness(0, 0, 0, 12);
        _chkBold.Checked += (_, _) => OnFormatChanged();
        _chkBold.Unchecked += (_, _) => OnFormatChanged();
        panel.Children.Add(_chkBold);

        var inkOptions = EditorStyleOptions.Colors()
            .Select(c => (Name: c.Name, Hex: c.Value))
            .ToList();
        // 「跟随便签」只在文字颜色这一排给（卡片底色没有"跟随"的概念）
        panel.Children.Add(BuildSwatchRow("文字颜色", inkOptions, OnInkPicked, out _inkPicker, allowNote: true));

        _inkNoteHint.Text = "";
        _inkNoteHint.FontSize = 11.5;
        _inkNoteHint.Foreground = TryBrush("HintBrush", Brushes.Gray);
        _inkNoteHint.TextWrapping = TextWrapping.Wrap;
        _inkNoteHint.Margin = new Thickness(64, -4, 0, 10);
        _inkNoteHint.Visibility = Visibility.Collapsed;
        panel.Children.Add(_inkNoteHint);

        var bgOptions = BackgroundPresets.ToList();
        panel.Children.Add(BuildSwatchRow("卡片底色", bgOptions, OnBackgroundPicked, out _bgPicker, allowNote: false));

        // 预览：拿「作业公示」举例，标题 + 条数 + 三行正文，颜色和字号所见即所得
        _previewCard.BorderBrush = TryBrush("LineBrush", Brushes.LightGray);
        _previewCard.BorderThickness = new Thickness(1);
        _previewCard.CornerRadius = new CornerRadius(10);
        _previewCard.Padding = new Thickness(14, 11, 14, 11);
        _previewCard.Margin = new Thickness(0, 4, 0, 0);

        var previewStack = new StackPanel();
        _pvTitle.Text = "作业公示";
        _pvMeta.Text = "今天 · 3 条";
        _pvMeta.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        var headRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(_pvTitle, Dock.Left);
        headRow.Children.Add(_pvTitle);
        headRow.Children.Add(_pvMeta);
        previewStack.Children.Add(headRow);

        foreach (string text in new[]
                 {
                     "语文：背诵课文第 3 段",
                     "数学：练习册 P32–P35",
                     "缺交名单 · 英语：王小明、李小红"
                 })
        {
            var row = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            _pvRows.Add(row);
            previewStack.Children.Add(row);
        }
        _previewCard.Child = previewStack;

        var previewHost = new Border
        {
            Background = TryBrush("SurfaceBrush", Brushes.WhiteSmoke),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Child = _previewCard
        };
        panel.Children.Add(previewHost);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel
        };
    }

    /// <summary>一行色块：预设色 + 「更多颜色…」（系统取色器）+ 「跟随主题」。
    /// <para><paramref name="allowNote"/> = true 的行额外给一个写着「跟随便签」的按钮式色块 ——
    /// 老实现把它做成一个没有任何文字的黑色方块，只有 ToolTip 说明，用户根本找不到这个功能。</para></summary>
    private UIElement BuildSwatchRow(string label, IReadOnlyList<(string Name, string Hex)> options,
        Action<string> onPick, out SwatchPicker picker, bool allowNote = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = true };
        var title = new TextBlock
        {
            Text = label, Width = 64, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryBrush("BodyBrush", Brushes.Black)
        };
        DockPanel.SetDock(title, Dock.Left);
        row.Children.Add(title);

        picker = new SwatchPicker(options, onPick, allowNote);
        row.Children.Add(picker);
        return row;
    }

    /// <summary>色块托盘：点一下就把十六进制串交给回调，选中项加粗描边。</summary>
    private sealed class SwatchPicker : WrapPanel
    {
        private readonly List<(Border Box, string Value)> _boxes = new();
        private readonly Action<string> _onPick;
        private Border? _noteChip;
        private TextBlock? _noteChipText;
        private string _value = "";

        private static readonly SolidColorBrush Accent = new(Color.FromRgb(0x1E, 0x4F, 0xA3));

        public SwatchPicker(IReadOnlyList<(string Name, string Hex)> options, Action<string> onPick,
            bool allowNote)
        {
            _onPick = onPick;
            foreach (var opt in options)
            {
                var box = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(5),
                    Margin = new Thickness(0, 0, 6, 6),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = opt.Name,
                    Background = Parse(opt.Hex),
                    BorderBrush = TryBrushStatic("LineBrush", Brushes.LightGray),
                    BorderThickness = new Thickness(1)
                };
                string hex = opt.Hex;
                box.MouseLeftButtonUp += (_, _) => Pick(hex);
                _boxes.Add((box, hex));
                Children.Add(box);
            }

            if (allowNote)
            {
                // 「跟随便签」不是一种颜色，而是一个取色来源。做成带文字的按钮式色块，
                // 高度和普通色块对齐（22），一眼能看出这是一个开关而不是某个深色。
                _noteChipText = new TextBlock
                {
                    Text = "↳ 跟随便签",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9))
                };
                _noteChip = new Border
                {
                    Height = 22,
                    CornerRadius = new CornerRadius(5),
                    Margin = new Thickness(0, 0, 6, 6),
                    Padding = new Thickness(7, 0, 7, 0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "跟随便签：这一行用自己那条便签的标题 / 科目 / 内容颜色（便签没设颜色就跟主题）",
                    Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF0, 0xFF)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0xB5, 0xFD)),
                    BorderThickness = new Thickness(1),
                    Child = _noteChipText
                };
                _noteChip.MouseLeftButtonUp += (_, _) => Pick(InheritNoteColor);
                _boxes.Add((_noteChip, InheritNoteColor));
                Children.Add(_noteChip);
            }

            var more = new Button
            {
                Content = "更多…", FontSize = 12, Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(2, 0, 6, 6)
            };
            more.Click += (_, _) =>
            {
                if (EditorStyleOptions.TryPickColor(_value, out var hex)) Pick(hex);
            };
            Children.Add(more);

            var theme = new Button
            {
                Content = "跟随主题", FontSize = 12, Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 0, 6)
            };
            theme.Click += (_, _) => Pick("");
            Children.Add(theme);
        }

        /// <summary>这张卡是否支持「跟随便签」：只有每行内容本身带颜色的卡才有意义。</summary>
        public void SetNoteAllowed(bool on)
        {
            if (_noteChip == null) return;
            _noteChip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        public bool NoteAllowed => _noteChip?.Visibility == Visibility.Visible;

        public void SetValue(string? hex)
        {
            _value = (hex ?? "").Trim();
            foreach (var (box, value) in _boxes)
            {
                bool on = string.Equals(value, _value, StringComparison.OrdinalIgnoreCase);
                box.BorderThickness = new Thickness(on ? 2 : 1);
                box.BorderBrush = on ? Accent : TryBrushStatic("LineBrush", Brushes.LightGray);
                // 「跟随便签」选中时整块变色，和普通色块只加描边区分开
                if (box == _noteChip)
                {
                    box.Background = on
                        ? new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED))
                        : new SolidColorBrush(Color.FromRgb(0xF3, 0xF0, 0xFF));
                    if (_noteChipText != null)
                        _noteChipText.Foreground = on
                            ? Brushes.White
                            : new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9));
                }
            }
        }

        private void Pick(string hex)
        {
            _value = hex ?? "";
            SetValue(_value);
            _onPick(_value);
        }

        private static System.Windows.Media.Brush Parse(string? hex)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex))
                    return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
            }
            catch { /* 坏颜色值当"跟随主题"处理 */ }
            // 空值 = 跟随主题：色块用主题墨色示意，留个透明块会让人以为这一格坏了
            return TryBrushStatic("InkBrush", Brushes.Black);
        }

        private static System.Windows.Media.Brush TryBrushStatic(string key, System.Windows.Media.Brush fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush ?? fallback;
    }

    // ---------------- 状态与联动 ----------------

    private void BuildItems()
    {
        _items.Clear();
        _items.Add(new CardStyleItem { Key = "", IsGlobal = true, Title = "全部卡片（默认）" });
        foreach (var (key, title, scope) in CardTable)
        {
            // 教室机专用卡（作业公示 / 缺交名单）不出现在教师机清单里，反之亦然
            if (scope == 'C' && !_classroom) continue;
            if (scope == 'T' && _classroom) continue;
            _items.Add(new CardStyleItem { Key = key, IsGlobal = false, Title = title });
        }
        RefreshList();
        _list.ItemsSource = _items;
    }

    private void RefreshList()
    {
        foreach (var item in _items)
        {
            if (item.IsGlobal)
            {
                item.Display = item.Title + " · " + ShowSize(_global.ResolveSize(DefaultSize)) + " 号";
                continue;
            }
            bool custom = _cards.TryGetValue(item.Key, out var s) && s != null;
            string tail = custom
                ? ShowSize(s!.ResolveSize(_global.ResolveSize(DefaultSize))) + " 号"
                  + (string.IsNullOrWhiteSpace(s.Background) ? "" : " · 自定义底色")
                : "跟随默认";
            item.Display = item.Title + " · " + tail;
        }
    }

    private static string ShowSize(double v)
        => Math.Abs(v - Math.Round(v)) < 0.05 ? Math.Round(v).ToString("0") : v.ToString("0.#");

    private void Select(CardStyleItem item)
    {
        _current = item;
        bool isCard = !item.IsGlobal;
        _chkFollow.Visibility = isCard ? Visibility.Visible : Visibility.Collapsed;
        _head.Text = item.IsGlobal ? "全部卡片（默认）" : item.Title;
        SyncControls();
    }

    /// <summary>把当前卡（或默认）的值灌进右侧控件。★ 全程 <c>_sync</c> 守卫，不然赋值会反写回去。</summary>
    private void SyncControls()
    {
        if (_current == null) return;
        bool custom = !_current.IsGlobal && _cards.ContainsKey(_current.Key);
        var style = _current.IsGlobal
            ? _global
            : custom ? _cards[_current.Key] : _global;

        _sync = true;
        try
        {
            _chkFollow.IsChecked = !_current.IsGlobal && !custom;
            _chkBold.IsChecked = style.Bold;
            _slider.Value = Math.Clamp(style.ResolveSize(DefaultSize), MinSize, MaxSize);
            _sizeText.Text = ShowSize(_slider.Value) + " 号";

            // r269：只在「倒计时」这张卡上露出来；值 0 = 跟卡片
            bool isCd = !_current.IsGlobal
                        && string.Equals(_current.Key, WorkspaceModuleKeys.Countdown, StringComparison.Ordinal);
            _cdPanel.Visibility = isCd ? Visibility.Visible : Visibility.Collapsed;
            var cardStyle = style as WorkbenchCardStyle;
            _cdNameSlider.Value = Math.Clamp(cardStyle?.CountdownNameSize ?? 0, 0, MaxSize);
            _cdNumSlider.Value = Math.Clamp(cardStyle?.CountdownNumberSize ?? 0, 0, MaxSize);
            _cdNameText.Text = _cdNameSlider.Value <= 0 ? "跟卡片" : ShowSize(_cdNameSlider.Value) + " 号";
            _cdNumText.Text = _cdNumSlider.Value <= 0 ? "跟卡片" : ShowSize(_cdNumSlider.Value) + " 号";
        }
        finally { _sync = false; }

        bool noteOk = !_current.IsGlobal && NoteInheritKeys.Contains(_current.Key);
        _inkPicker?.SetNoteAllowed(noteOk);
        _inkNoteHint.Text = _current.IsGlobal
            ? "「跟随便签」只能逐卡设置：先在左边选一张卡，再来开这个选项。"
            : "这张卡每行内容没有独立的便签颜色，「跟随便签」只在 通知公告 / 作业公示 / 缺交名单 / 今日值日 这四张卡上有效。";
        _inkNoteHint.Visibility = noteOk ? Visibility.Collapsed : Visibility.Visible;

        _inkPicker?.SetValue(style is WorkbenchCardStyle card
                              && string.Equals(card.ColorMode, "note", StringComparison.OrdinalIgnoreCase)
                                  ? InheritNoteColor : style.Color);
        // r230：底色提到基类了，「全部卡片（默认）」也要能回显自己设的底色
        _bgPicker?.SetValue(style.Background);
        UpdatePreview();
    }

    /// <summary>当前要写的样式对象；卡片选了「跟随默认」时返回 null（不写）。</summary>
    private WorkbenchTextStyle? Target()
    {
        if (_current == null) return null;
        if (_current.IsGlobal) return _global;
        if (_cards.TryGetValue(_current.Key, out var s)) return s;
        // 还在「跟随默认」却动了控件：说明用户就是想单独设这张卡，自动取消跟随，
        // 而不是把改动吃掉（吃掉的话滑块动、卡片不变，看着像坏了）
        if (_chkFollow.IsChecked == true)
        {
            _sync = true;
            try { _chkFollow.IsChecked = false; }
            finally { _sync = false; }
        }
        // 从默认值拷贝一份完整覆盖，之后四项都跟着这张卡走
        var copy = new WorkbenchCardStyle
        {
            Size = _global.ResolveSize(DefaultSize),
            SizeLevel = _global.SizeLevel,
            Bold = _global.Bold,
            Color = _global.Color
            // 全局样式没有 ColorMode；新卡默认跟随主题，和升级前一致
        };
        _cards[_current.Key] = copy;
        return copy;
    }

    private void OnSizeChanged()
    {
        if (_sync) return;
        // 拖动给的是连续值，统一收敛成整号（1 号步进）
        double v = Math.Round(_slider.Value);
        if (Math.Abs(v - _slider.Value) > 0.001)
        {
            _sync = true;
            try { _slider.Value = v; }
            finally { _sync = false; }
        }
        _sizeText.Text = ShowSize(v) + " 号";
        if (Target() is { } t) t.Size = v;
        AfterEdit();
    }

    private void NudgeSize(int delta)
    {
        _slider.Value = Math.Clamp(Math.Round(_slider.Value) + delta, MinSize, MaxSize);
    }

    /// <summary>倒计时卡的「事件名 / 天数」字号；0 = 跟卡片（不写进覆盖里）。</summary>
    private void OnCdSizeChanged(bool isNumber)
    {
        if (_sync) return;
        var slider = isNumber ? _cdNumSlider : _cdNameSlider;
        var text = isNumber ? _cdNumText : _cdNameText;

        double v = Math.Round(slider.Value);
        if (Math.Abs(v - slider.Value) > 0.001)
        {
            _sync = true;
            try { slider.Value = v; }
            finally { _sync = false; }
        }
        text.Text = v <= 0 ? "跟卡片" : ShowSize(v) + " 号";

        // ★ 必须落到单卡覆盖上：只有卡片样式才有这两个字段，
        //   「全部卡片（默认）」那行不显示本组控件，走不到这里。
        if (Target() is WorkbenchCardStyle card)
        {
            if (isNumber) card.CountdownNumberSize = v;
            else card.CountdownNameSize = v;
        }
        AfterEdit();
    }

    private void OnFormatChanged()
    {
        if (_sync) return;
        if (Target() is { } t) t.Bold = _chkBold.IsChecked == true;
        AfterEdit();
    }

    /// <summary>色块托盘里「跟随便签」这一格用哨兵值，和真正的 #RRGGBB 区分开。</summary>
    private const string InheritNoteColor = "@note";

    private void OnInkPicked(string hex)
    {
        if (Target() is { } t)
        {
            if (string.Equals(hex, InheritNoteColor, StringComparison.Ordinal))
            {
                // 继承模式：Color 留空，避免两处颜色互相打架；老存档没有 ColorMode，空串仍是「跟随主题」
                if (t is WorkbenchCardStyle card) card.ColorMode = "note";
                t.Color = "";
            }
            else
            {
                if (t is WorkbenchCardStyle card2)
                    card2.ColorMode = string.IsNullOrWhiteSpace(hex) ? "theme" : "solid";
                t.Color = hex ?? "";
            }
        }
        AfterEdit();
    }

    private void OnBackgroundPicked(string hex)
    {
        // r230：Target() 可能是「全部卡片（默认）」的 WorkbenchTextStyle，也可能是单卡；
        // 底色现在两支都有，统一按基类写。
        // ★ 颜色那一排有「跟随便签」，底色这一排没有：万一串进来也绝不能把哨兵写进 Background。
        if (string.Equals(hex, InheritNoteColor, StringComparison.Ordinal)) return;
        if (Target() is { } t) t.Background = hex ?? "";
        AfterEdit();
    }

    private void SetFollow(bool follow)
    {
        if (_sync || _current == null || _current.IsGlobal) return;
        if (follow) _cards.Remove(_current.Key);
        else Target();   // 取消「跟随默认」→ 以当前默认值建一份覆盖，界面上不会突然跳档
        SyncControls();
        RefreshList();
    }

    private void AfterEdit()
    {
        RefreshList();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_current == null) return;
        bool custom = !_current.IsGlobal && _cards.TryGetValue(_current.Key, out var c) && c != null;
        var style = _current.IsGlobal ? _global : custom ? _cards[_current.Key] : _global;
        double body = Math.Clamp(style.ResolveSize(DefaultSize), 10, 96);
        double k = Math.Max(0.8, body / 12.5);

        _previewCard.Padding = new Thickness(14 * Math.Min(k, 2.4), 11 * Math.Min(k, 2.4),
            14 * Math.Min(k, 2.4), 11 * Math.Min(k, 2.4));
        _pvTitle.FontSize = Math.Min(12 * k, body * 0.95);
        _pvMeta.FontSize = Math.Min(12 * k, body * 0.95);

        var ink = TryBrush("BodyBrush", Brushes.Black);
        if (!string.IsNullOrWhiteSpace(style.Color)) ink = ParseBrush(style.Color, ink);
        var titleInk = string.IsNullOrWhiteSpace(style.Color) ? TryBrush("MutedBrush", Brushes.Gray) : ink;
        _pvTitle.Foreground = titleInk;
        _pvMeta.Foreground = titleInk;

        foreach (var row in _pvRows)
        {
            row.FontSize = body;
            row.FontWeight = style.Bold ? FontWeights.Bold : FontWeights.Normal;
            row.Foreground = ink;
            row.Margin = new Thickness(0, 0, 0, Math.Min(5 * k, 12));
        }

        var bg = TryBrush("CardBrush", Brushes.White);
        if (custom && !string.IsNullOrWhiteSpace(_cards[_current.Key].Background))
            bg = ParseBrush(_cards[_current.Key].Background, bg);
        _previewCard.Background = bg;
    }

    private void RestoreDefaults()
    {
        _global.CopyWorkFrom(new WorkbenchTextStyle { Size = DefaultSize });
        _cards.Clear();
        SyncControls();
        RefreshList();
    }

    private void SaveAndClose()
    {
        var st = Store.LoadSettings();
        if (_classroom)
        {
            st.ClassroomCardTextStyle = _global.Clone();
            st.ClassroomCardStyles = _cards.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        }
        else
        {
            st.WorkspaceCardTextStyle = _global.Clone();
            st.WorkspaceCardStyles = _cards.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        }
        Store.SaveSettings(st);
        // 诊断（--ui-check）里窗口没 ShowDialog 过，直接赋 DialogResult 会抛
        // InvalidOperationException；保存本身已经落盘，这里不该把整条检查带崩。
        try { DialogResult = true; }
        catch (InvalidOperationException) { }
        Close();
    }

    // ---------------- 诊断（--ui-check）用 ----------------

    /// <summary>切到某张卡（空串 = 全部卡片默认）。</summary>
    internal void DiagSelect(string key)
    {
        var hit = _items.FirstOrDefault(i => string.Equals(i.Key, key ?? "", StringComparison.Ordinal));
        if (hit == null) throw new InvalidOperationException("卡片清单里没有：" + key);
        _list.SelectedItem = hit;
        Select(hit);
    }

    internal void DiagSetSize(double size)
    {
        _slider.Value = Math.Clamp(size, MinSize, MaxSize);
    }

    internal void DiagSetFollow(bool follow) => _chkFollow.IsChecked = follow;
    internal void DiagSetInk(string hex) => _inkPicker!.SetValue(hex);

    internal void DiagSetInkValue(string hex)
    {
        _inkPicker!.SetValue(hex);
        OnInkPicked(hex);
    }

    internal void DiagSetBackgroundValue(string hex)
    {
        _bgPicker!.SetValue(hex);
        OnBackgroundPicked(hex);
    }

    internal void DiagSave() => SaveAndClose();

    internal WorkbenchTextStyle DiagGlobal => _global;
    internal WorkbenchCardStyle? DiagCard(string key) => _cards.TryGetValue(key, out var s) ? s : null;
    internal double DiagSliderValue => _slider.Value;
    internal int DiagCardItemCount => _items.Count(i => !i.IsGlobal);

    /// <summary>「跟随便签」这一格在当前卡上是否可见（老实现是个没有文字的黑色方块，等同于不可见）。</summary>
    internal bool DiagNoteChipVisible => _inkPicker?.NoteAllowed == true;
    internal string DiagNoteChipLabel => _inkPicker == null ? "" : "跟随便签";
    internal string DiagNoteHintText => _inkNoteHint.Visibility == Visibility.Visible ? _inkNoteHint.Text : "";

    // ---------------- 小工具 ----------------

    private static System.Windows.Media.Brush ParseBrush(string hex, System.Windows.Media.Brush fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        }
        catch { /* 存了坏颜色串时退回主题色，不能让整张卡的字看不见 */ }
        return fallback;
    }

    private static System.Windows.Media.Brush TryBrush(string key, System.Windows.Media.Brush fallback)
        => System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush ?? fallback;

    /// <summary>左侧清单项：显示「卡片名 · 24 号 / 跟随默认」。</summary>
    private sealed class CardStyleItem : INotifyPropertyChanged
    {
        private string _display = "";
        public string Key { get; init; } = "";
        public bool IsGlobal { get; init; }
        public string Title { get; init; } = "";

        public string Display
        {
            get => _display;
            set
            {
                if (string.Equals(_display, value, StringComparison.Ordinal)) return;
                _display = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
