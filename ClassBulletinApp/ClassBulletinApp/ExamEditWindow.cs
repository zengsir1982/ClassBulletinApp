using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using ScheduleCore.Grades;
using Border = System.Windows.Controls.Border;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using Thickness = System.Windows.Thickness;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 图 09 · 新建考试（v1.4）：统考与平时测试同一个窗口；一次把「建考次 + 导成绩表 + 等级线 + 起点目标 + 口径」全部搞定。
/// <para>· 导入成绩表…（可多选 T5 / T6 / T9）：表内有考试名称 / 日期 / 班级 / 科目 → 自动回填，均可修改；
/// 创建时先建考次，再把成绩按所选名称并入该场（TargetExamId），并自动跑花名册匹配。</para>
/// <para>· 班级 / 科目改为下拉多选（勾选 + 全选 / 清空 + 添加其他）。</para>
/// <para>· 等级分数线三选一：导入等级分数线（原读年级统计表）· 粘贴或手填 · 按本班实考折算。</para>
/// <para>· 起点目标四选一：系统设定 · 沿用上次同班同科 · 表格导入（起点指标）· 粘贴或手填。</para>
/// <para>· 成绩口径：卡片内显示当前口径摘要，点「修改口径…」打开口径窗口（保存后由成绩中心统一重算）。</para>
/// </summary>
public class ExamEditWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush Bad = new(Color.FromRgb(0xB9, 0x1C, 0x1C));
    static readonly SolidColorBrush HintBg = new(Color.FromRgb(0xEF, 0xF6, 0xFF));

    static readonly string[] CommonSubjects = { "语文", "数学", "英语", "物理", "化学", "历史", "道法", "地理", "生物", "体育" };

    readonly GradeBook _book;
    readonly string _initialClass;
    readonly string _initialSubject;
    bool _loading = true;

    readonly TextBox _title = new() { Width = 300 };
    readonly ComboBox _kind = new() { Width = 108 };
    readonly ComboBox _scope = new() { Width = 108 };
    readonly TextBox _date = new() { Width = 122 };
    readonly Button _btnPickImport = new()
    {
        Content = "导入成绩表…", Padding = new Thickness(12, 5, 12, 5), Cursor = Cursors.Hand,
        Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
        BorderThickness = new Thickness(1), Foreground = Ink, Margin = new Thickness(0, 0, 10, 0)
    };
    readonly Button _btnClearImport = new()
    {
        Content = "清除", Padding = new Thickness(9, 5, 9, 5), Cursor = Cursors.Hand,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8)),
        Visibility = Visibility.Collapsed
    };
    readonly TextBlock _importText = new() { FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly List<string> _importFiles = new();
    string _importGrade = "";

    readonly CheckListDropdown _classDrop = new(GradeConst.NormClass, "其他班名（如 八24 / 七年级24班）后回车");
    readonly CheckListDropdown _subjDrop = new(GradeConst.NormSubject, "其他科目（如 信息 / 道法）后回车");

    readonly TextBox _full = new() { Width = 64, Text = "120" };
    readonly TextBox _margin = new() { Width = 52 };

    readonly RadioButton _rbTable = new() { Content = "导入等级分数线", GroupName = "bandmode", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top };
    readonly RadioButton _rbManual = new() { Content = "粘贴或手填", GroupName = "bandmode", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top };
    readonly RadioButton _rbProv = new() { Content = "按本班实考折算", GroupName = "bandmode", FontSize = 12.5, IsChecked = true, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBox[] _mLines = { new() { Width = 52 }, new() { Width = 52 }, new() { Width = 52 }, new() { Width = 52 } };
    readonly TextBox _mPaste = new() { Width = 190 };
    readonly StackPanel _manualPanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBox _bandFile = new() { Width = 300, IsReadOnly = true, Background = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _bandTableText = new() { FontSize = 11.5, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly StackPanel _tablePanel = new() { Orientation = Orientation.Vertical, Margin = new Thickness(0, 8, 0, 0) };
    readonly Dictionary<string, decimal[]> _tableLines = new();
    string _tableFile = "";
    readonly TextBlock _provText = new() { FontSize = 12, Foreground = Ink, Margin = new Thickness(0, 8, 0, 2), TextWrapping = TextWrapping.Wrap };

    readonly RadioButton _rbTgtDef = new() { Content = "系统设定（实考 × 锚点，锚点可改）", GroupName = "targetmode", FontSize = 12.5, IsChecked = true, VerticalAlignment = VerticalAlignment.Top };
    readonly RadioButton _rbTgtLast = new() { Content = "沿用上次同班同科", GroupName = "targetmode", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top };
    readonly RadioButton _rbTgtTable = new() { Content = "表格导入（起点指标）", GroupName = "targetmode", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top };
    readonly RadioButton _rbTgtManual = new() { Content = "粘贴或手填", GroupName = "targetmode", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBox[] _tgt = { new() { Width = 46 }, new() { Width = 46 }, new() { Width = 46 }, new() { Width = 46 }, new() { Width = 46 } };
    readonly TextBox _tPaste = new() { Width = 180 };
    readonly StackPanel _manualTargetPanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
    readonly StackPanel _targetTablePanel = new() { Orientation = Orientation.Vertical, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    readonly TextBox _targetFile = new() { Width = 300, IsReadOnly = true, Background = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _targetTableText = new() { FontSize = 11.5, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    string _targetTableFile = "";

    readonly TextBlock _caliberText = new() { FontSize = 11.5, Foreground = Ink, TextWrapping = TextWrapping.Wrap, LineHeight = 18, VerticalAlignment = VerticalAlignment.Center };
    readonly Button _btnCaliber = new()
    {
        Content = "修改口径…", Padding = new Thickness(12, 5, 12, 5), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
        Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(1), Foreground = Ink
    };

    readonly CheckBox _chkComposite = new() { Content = "同时生成 总分A / 总分B 合成（按计分规则）", FontSize = 12.5, IsChecked = true };
    readonly CheckBox _chkReadLines = new() { Content = "本场也导入等级分数线（平时测试一般不勾；统考 / 联考用）", FontSize = 12.5 };
    readonly TextBlock _err = new() { FontSize = 12, Foreground = Bad, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    readonly Button _okBtn = new()
    {
        Content = "创建考试", Padding = new Thickness(18, 7, 18, 7), Background = Primary, Foreground = Brushes.White,
        BorderThickness = new Thickness(0), Cursor = Cursors.Hand
    };

    public bool Created { get; private set; }
    /// <summary>导入时按同名并入已有考次（没有新建考次）。</summary>
    public bool MergedIntoExisting { get; private set; }
    /// <summary>窗口里点「修改口径…」并保存过（调用方需保存并重算）。</summary>
    public bool SettingsChanged { get; private set; }
    public string ExamId { get; private set; } = "";
    public string ResultMessage { get; private set; } = "";
    public List<string> Warnings { get; private set; } = new();

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center
    };

    static (int Grade, int No) ClassSort(string c)
    {
        var m = Regex.Match(c, @"^(七|八|九)年级(\d+)班$");
        if (m.Success) return (m.Groups[1].Value == "七" ? 1 : m.Groups[1].Value == "八" ? 2 : 3, int.Parse(m.Groups[2].Value));
        return (9, 0);
    }

    static decimal Q(decimal full, decimal ratio) => Math.Round(full * ratio * 4m, MidpointRounding.AwayFromZero) / 4m;

    static (decimal aplus, decimal a, decimal bp, decimal b) ProvisionalLines(decimal full)
    {
        decimal ap = Q(full, 0.90m), a = Q(full, 0.80m), bp = Q(full, 0.60m), b = Q(full, 0.40m);
        bp = Math.Min(bp, Q(full, 0.75m));
        b = Math.Min(b, Q(full, 0.60m));
        return (ap, a, bp, b);
    }

    static Grid HeadRow(string title, string hint)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(Lbl(title, 13, true));
        var h = new TextBlock { Text = hint, FontSize = 11.5, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 1, 0, 0), TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(h, 1);
        g.Children.Add(h);
        return g;
    }

    static Border MakeOptionCard(RadioButton rb, string desc)
    {
        var sp = new StackPanel();
        rb.FontWeight = FontWeights.SemiBold;
        sp.Children.Add(rb);
        sp.Children.Add(new TextBlock { Text = desc, FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 4, 4, 2) });
        return new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 9, 8, 9), Margin = new Thickness(0, 0, 8, 8), Child = sp
        };
    }

    public ExamEditWindow(GradeBook book, string? initialClass = null, string? initialSubject = null)
    {
        _book = book;
        _initialClass = initialClass ?? "";
        _initialSubject = initialSubject ?? "";

        Title = "新建考试";
        Width = 920; SizeToContent = SizeToContent.Height; MaxHeight = 800;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        var root = new StackPanel { Orientation = Orientation.Vertical };
        root.Children.Add(Lbl("新建考试", 18, true));
        root.Children.Add(new TextBlock
        {
            Text = "统考与平时测试同一个窗口 · 可在里面直接导入成绩表、设等级分数线 / 起点目标 / 成绩口径",
            FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap
        });

        // ═══ 卡片 ① 考试信息（名称 / 类型 / 范围 / 日期 + 导入成绩表）═══
        var infoCard = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 12, 0, 0) };
        var infoStack = new StackPanel();
        infoStack.Children.Add(HeadRow("考试信息", "导入成绩表时：表内有考试名称 / 日期的会自动填入，均可修改"));

        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        void Add1(string label, FrameworkElement el, double gap = 14)
        {
            var l = Lbl(label, 12, false, Muted); l.Margin = new Thickness(0, 0, 6, 0); row1.Children.Add(l);
            el.Margin = new Thickness(0, 0, gap, 0); row1.Children.Add(el);
        }
        _title.ToolTip = "例如：2026-04 七年级第二学期期中（或点下方「导入成绩表…」自动填入）";
        _title.Height = 28; _title.Padding = new Thickness(6, 3, 6, 3); _title.VerticalContentAlignment = VerticalAlignment.Center;
        Add1("名称", _title, 12);
        _kind.ItemsSource = GradeCreator.KindOptions.ToList();
        _kind.SelectedItem = "平时小测";
        _kind.Height = 28;
        Add1("类型", _kind, 12);
        _scope.ItemsSource = GradeCreator.ScopeOptions.ToList();
        _scope.SelectedItem = "班内平时";
        _scope.Height = 28;
        Add1("范围", _scope, 12);
        _date.Text = DateTime.Now.ToString("yyyy-MM-dd");
        _date.Height = 28; _date.Padding = new Thickness(6, 3, 6, 3); _date.VerticalContentAlignment = VerticalAlignment.Center;
        _date.ToolTip = "考试日期：2026-04-10 或 2026-04；成长轨迹时间轴与入学届推算都靠它";
        Add1("日期", _date, 0);
        infoStack.Children.Add(row1);

        var rowImp = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
        DockPanel.SetDock(_btnPickImport, Dock.Left);
        rowImp.Children.Add(_btnPickImport);
        DockPanel.SetDock(_btnClearImport, Dock.Left);
        rowImp.Children.Add(_btnClearImport);
        _importText.Text = "未选成绩表：只建空成绩单（之后可逐项录入）；点左边按钮可一次选多份（单科逐题表 / 考生成绩表 / 简明成绩表）";
        rowImp.Children.Add(_importText);
        infoStack.Children.Add(rowImp);
        infoCard.Child = infoStack;
        root.Children.Add(infoCard);

        _btnPickImport.Click += (_, _) => PickScoreFiles();
        _btnClearImport.Click += (_, _) => ClearImportFiles();

        // ═══ 卡片 ② 班级与科目（下拉多选 + 全选）═══
        var clsCard = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 10, 0, 0) };
        var clsStack = new StackPanel();
        clsStack.Children.Add(HeadRow("班级与科目", "下拉勾选（可多选 · 全选 / 清空）；导入成绩表时按表格自动勾选，也可在列表底部添加其他"));
        var rowCS = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var lCls = Lbl("班级", 12, false, Muted); lCls.Margin = new Thickness(0, 0, 8, 0); rowCS.Children.Add(lCls);
        _classDrop.Root.Margin = new Thickness(0, 0, 24, 0);
        rowCS.Children.Add(_classDrop.Root);
        var lSub = Lbl("科目", 12, false, Muted); lSub.Margin = new Thickness(0, 0, 8, 0); rowCS.Children.Add(lSub);
        rowCS.Children.Add(_subjDrop.Root);
        clsStack.Children.Add(rowCS);
        clsCard.Child = clsStack;
        root.Children.Add(clsCard);

        _classDrop.Changed += () => { if (!_loading) UpdateOkText(); };
        _subjDrop.Changed += () => { if (!_loading) UpdateOkText(); };

        // ═══ 行 3：满分 / 临界幅度 ═══
        var row3 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 2) };
        var lf = Lbl("满分", 12, false, Muted); lf.Margin = new Thickness(0, 0, 6, 0); row3.Children.Add(lf);
        _full.Height = 28; _full.Padding = new Thickness(6, 3, 6, 3); _full.VerticalContentAlignment = VerticalAlignment.Center;
        _full.Margin = new Thickness(0, 0, 18, 0);
        row3.Children.Add(_full);
        var lm = Lbl("临界幅度", 12, false, Muted); lm.Margin = new Thickness(0, 0, 6, 0); row3.Children.Add(lm);
        _margin.Text = _book.Settings.CriticalMargin.ToString("0.##", CultureInfo.InvariantCulture);
        _margin.Height = 28; _margin.Padding = new Thickness(6, 3, 6, 3); _margin.VerticalContentAlignment = VerticalAlignment.Center;
        _margin.Margin = new Thickness(0, 0, 6, 0);
        row3.Children.Add(_margin);
        row3.Children.Add(Lbl("分（线下 / 线上多少分内算临界生）", 11.5, false, Muted));
        root.Children.Add(row3);
        _full.TextChanged += (_, _) => UpdatePreview();
        _full.LostFocus += (_, _) => UpdatePreview();

        // ═══ 卡片 ③ 等级分数线 ═══
        var bandCard = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 10, 0, 0) };
        var bandStack = new StackPanel();
        bandStack.Children.Add(HeadRow("等级分数线", "五等固定 A+ / A / B+ / B / C · 每场每科一套"));
        var bandCards = new UniformGrid { Rows = 1, Columns = 3, Margin = new Thickness(0, 10, 0, 0) };
        bandCards.Children.Add(MakeOptionCard(_rbTable, "统考 / 联考(G) 用 · 选择《等级分数线》或《年级统计表》Excel（含「等级」列 + 各科指标），自动取 4 条线 + 总分等级线"));
        bandCards.Children.Add(MakeOptionCard(_rbManual, "学校只发等级线、不发统计表时用 · 下方填 4 条线或粘贴"));
        bandCards.Children.Add(MakeOptionCard(_rbProv, "平时测试默认 · 录入分数后按实考分布重算（Q90 / Q80 / Q60 / Q40，B+ ≤ 75%、B ≤ 60%）"));
        bandStack.Children.Add(bandCards);

        // 手填面板
        for (int i = 0; i < 4; i++)
        {
            var l = Lbl(GradeConst.BandOrder[i] + " ≥", 12, false, Muted); l.Margin = new Thickness(i == 0 ? 0 : 10, 0, 4, 0);
            _manualPanel.Children.Add(l);
            _manualPanel.Children.Add(_mLines[i]);
        }
        var fillBtn = new Button { Content = "填入", Padding = new Thickness(9, 2, 9, 2), Margin = new Thickness(10, 0, 6, 0), Cursor = Cursors.Hand };
        fillBtn.Click += (_, _) => FillManualLines(_mPaste.Text);
        _manualPanel.Children.Add(_mPaste);
        _manualPanel.Children.Add(fillBtn);
        _manualPanel.Children.Add(Lbl("← 粘贴 4 个线（空格 / 逗号分隔）再点填入", 11, false, Muted));
        _manualPanel.Visibility = Visibility.Collapsed;
        bandStack.Children.Add(_manualPanel);

        // 导入等级分数线：直接选 Excel，复用 T7 的只读解析（同一张表，不必先建考次再导入）
        var fileRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var lblBandFile = Lbl("等级线文件", 12, false, Muted); lblBandFile.Margin = new Thickness(0, 0, 8, 0); fileRow.Children.Add(lblBandFile);
        var pickBtn = new Button
        {
            Content = "选择 Excel…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand
        };
        pickBtn.Click += (_, _) => PickBandTable();
        fileRow.Children.Add(pickBtn);
        fileRow.Children.Add(_bandFile);
        _tablePanel.Children.Add(fileRow);
        _tablePanel.Children.Add(_bandTableText);
        _tablePanel.Visibility = Visibility.Collapsed;
        bandStack.Children.Add(_tablePanel);

        _provText.Text = ProvisionalText();
        bandStack.Children.Add(_provText);
        var bandNote = Lbl("折算后打「班内折算 / 系统设定」标记；与统考线不互比等级，只比得分率；封顶规则照常校验：B+ ≤ 75%、B ≤ 60%。", 11, false, Muted);
        bandNote.TextWrapping = TextWrapping.Wrap; bandNote.Margin = new Thickness(0, 0, 0, 2);
        bandStack.Children.Add(bandNote);
        bandCard.Child = bandStack;
        root.Children.Add(bandCard);

        _rbTable.Checked += (_, _) => BandModeChanged();
        _rbManual.Checked += (_, _) => BandModeChanged();
        _rbProv.Checked += (_, _) => BandModeChanged();

        // ═══ 卡片 ④ 起点目标（原目标人数）═══
        var tgtCard = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 10, 0, 0) };
        var tgtStack = new StackPanel();
        tgtStack.Children.Add(HeadRow("起点目标", "默认系统设定；也可表格导入（起点指标）/ 沿用上次 / 粘贴或手填（锚点可在下方「成绩口径」里改）"));
        var tgtCards = new UniformGrid { Rows = 2, Columns = 2, Margin = new Thickness(0, 10, 0, 0) };
        tgtCards.Children.Add(MakeOptionCard(_rbTgtDef, "实考 × 10 / 25 / 25 / 20 / 20% → 5 / 12 / 12 / 10 / ≤10（按实考人数取整）"));
        tgtCards.Children.Add(MakeOptionCard(_rbTgtLast, "取最近一场同班同科的目标人数（上次已达标会提示）"));
        tgtCards.Children.Add(MakeOptionCard(_rbTgtTable, "从《教师达标统计表》/《起点数据》读 A+ / A / B+ / B 起点当目标；标「起点指标（起点≠目标）」"));
        tgtCards.Children.Add(MakeOptionCard(_rbTgtManual, "可粘贴 5 个目标（A+ / A / B+ / B / C ≤）或留空不设目标"));
        tgtStack.Children.Add(tgtCards);
        for (int i = 0; i < 5; i++)
        {
            var l = Lbl(i == 4 ? "C ≤" : GradeConst.BandOrder[i] + " ≥", 12, false, Muted); l.Margin = new Thickness(i == 0 ? 0 : 10, 0, 4, 0);
            _manualTargetPanel.Children.Add(l);
            _manualTargetPanel.Children.Add(_tgt[i]);
        }
        var fillTgt = new Button { Content = "填入", Padding = new Thickness(9, 2, 9, 2), Margin = new Thickness(10, 0, 6, 0), Cursor = Cursors.Hand };
        fillTgt.Click += (_, _) => FillTargets(_tPaste.Text);
        _manualTargetPanel.Children.Add(_tPaste);
        _manualTargetPanel.Children.Add(fillTgt);
        _manualTargetPanel.Children.Add(Lbl("← 粘贴 5 个目标（不设留空不填）", 11, false, Muted));
        _manualTargetPanel.Visibility = Visibility.Collapsed;
        tgtStack.Children.Add(_manualTargetPanel);

        // 表格导入（起点指标）面板
        var tgtFileRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var lblTgtFile = Lbl("起点指标表", 12, false, Muted); lblTgtFile.Margin = new Thickness(0, 0, 8, 0); tgtFileRow.Children.Add(lblTgtFile);
        var pickTgtBtn = new Button { Content = "选择 Excel…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand };
        pickTgtBtn.Click += (_, _) => PickTargetTable();
        tgtFileRow.Children.Add(pickTgtBtn);
        tgtFileRow.Children.Add(_targetFile);
        var tgtFileWrap = new StackPanel { Orientation = Orientation.Vertical };
        tgtFileWrap.Children.Add(tgtFileRow);
        tgtFileWrap.Children.Add(_targetTableText);
        _targetTablePanel.Children.Add(tgtFileWrap);
        _targetTableText.Text = "选一份含「起点指标」矩阵的表（A+起点 / A起点 / B+起点 / B起点）；创建后只把 A+ / A / B+ / B 的起点人数写成目标人数。";
        tgtStack.Children.Add(_targetTablePanel);

        tgtCard.Child = tgtStack;
        root.Children.Add(tgtCard);
        _rbTgtDef.Checked += (_, _) => TargetModeChanged();
        _rbTgtLast.Checked += (_, _) => TargetModeChanged();
        _rbTgtTable.Checked += (_, _) => TargetModeChanged();
        _rbTgtManual.Checked += (_, _) => TargetModeChanged();

        // ═══ 卡片 ⑤ 成绩口径 ═══
        var calCard = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 10, 0, 0) };
        var calStack = new StackPanel();
        calStack.Children.Add(HeadRow("成绩口径", "0 分口径 / 锚点 / 封顶 / 脱敏 / 科任权限（全局，对本机全部考次生效）"));
        var calGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        calGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        calGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _caliberText.Text = CaliberSummary();
        calGrid.Children.Add(_caliberText);
        Grid.SetColumn(_btnCaliber, 1);
        _btnCaliber.Margin = new Thickness(12, 0, 0, 0);
        calGrid.Children.Add(_btnCaliber);
        calStack.Children.Add(calGrid);
        calCard.Child = calStack;
        root.Children.Add(calCard);

        _btnCaliber.Click += (_, _) =>
        {
            var w = new GradeCaliberWindow(_book) { Owner = this };
            w.ShowDialog();
            if (w.Changed)
            {
                SettingsChanged = true;
                _caliberText.Text = CaliberSummary();
                _margin.Text = _book.Settings.CriticalMargin.ToString("0.##", CultureInfo.InvariantCulture);
                UpdatePreview();
            }
        };

        // ── 选项 ──
        _chkComposite.Margin = new Thickness(0, 12, 0, 2);
        root.Children.Add(_chkComposite);
        var compNote = Lbl("本期八年级未开化学、体育 → 自动标注「不含化学 / 体育」；总分A / 总分B 取表内合成列或按已开科目重算，可在「成绩口径」里改。", 11, false, Muted);
        compNote.TextWrapping = TextWrapping.Wrap; compNote.Margin = new Thickness(22, 0, 0, 6);
        root.Children.Add(compNote);
        _chkReadLines.Click += (_, _) =>
        {
            if (_loading) return;
            _loading = true;
            if (_chkReadLines.IsChecked == true) _rbTable.IsChecked = true;
            else if (_rbTable.IsChecked == true) _rbProv.IsChecked = true;
            _loading = false;
            BandModeChanged();
        };
        root.Children.Add(_chkReadLines);

        // ── 提示条 ──
        var hintBar = new Border { Background = HintBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 10, 0, 0) };
        var hint = new StackPanel { Orientation = Orientation.Horizontal };
        hint.Children.Add(Lbl("平时测试与统考分开归档", 12, true, Primary));
        var hint2 = new TextBlock
        {
            Text = " 不参与校排名 / 联排对比；只进「历次得分率走势」与「临界生 → 辅导名单」；统考与平时测试之间只比得分率，不比等级与目标达标；本机每场考试各自保存，不上传。",
            FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 680
        };
        hint.Children.Add(hint2);
        hintBar.Child = hint;
        root.Children.Add(hintBar);

        root.Children.Add(_err);

        // ── 底部按钮 ──
        var foot = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var footNote = Lbl("创建后：每班 × 每科 一份成绩单；导入成绩表时自动填名称 / 日期 / 班级 / 科目，创建时一并导入并跑花名册匹配。", 11, false, Muted);
        footNote.TextWrapping = TextWrapping.Wrap; footNote.Margin = new Thickness(0, 0, 12, 0);
        foot.Children.Add(footNote);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);
        var cancel = new Button { Content = "取消", Width = 78, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 10, 0), IsCancel = true, Cursor = Cursors.Hand };
        cancel.Click += (_, _) => Close();
        btns.Children.Add(cancel);
        _okBtn.Click += (_, _) => OnCreate();
        btns.Children.Add(_okBtn);
        foot.Children.Add(btns);
        root.Children.Add(foot);

        Content = new Border
        {
            Padding = new Thickness(24, 18, 24, 18),
            Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) }
        };

        // ── 初始班级 / 科目下拉 ──
        var classes = _book.Students.Select(s => s.ClassKey).Where(c => c.Length > 0).Distinct()
            .OrderBy(ClassSort).ThenBy(c => c, StringComparer.Ordinal).ToList();
        if (classes.Count == 0 && _initialClass.Length > 0) classes.Add(GradeConst.NormClass(_initialClass));
        var initCls = _initialClass.Length > 0 && classes.Contains(GradeConst.NormClass(_initialClass))
            ? new List<string> { GradeConst.NormClass(_initialClass) }
            : classes.Take(1).ToList();
        _classDrop.SetOptions(classes, initCls);

        var subs = _book.Sheets.Select(s => s.Subject).Where(x => x.Length > 0).Select(GradeConst.NormSubject).Distinct()
            .OrderBy(SubjOrder).ThenBy(x => x, StringComparer.Ordinal).ToList();
        if (subs.Count == 0) subs = new List<string> { "语文", "数学", "英语" };
        if (_initialSubject.Length > 0 && !subs.Contains(GradeConst.NormSubject(_initialSubject))) subs.Add(GradeConst.NormSubject(_initialSubject));
        var initSub = _initialSubject.Length > 0 && subs.Contains(GradeConst.NormSubject(_initialSubject))
            ? new List<string> { GradeConst.NormSubject(_initialSubject) }
            : subs.Take(1).ToList();
        _subjDrop.SetOptions(subs, initSub);

        var (ap, a, bp, b) = ProvisionalLines(120m);
        _mLines[0].Text = ap.ToString("0.##", CultureInfo.InvariantCulture);
        _mLines[1].Text = a.ToString("0.##", CultureInfo.InvariantCulture);
        _mLines[2].Text = bp.ToString("0.##", CultureInfo.InvariantCulture);
        _mLines[3].Text = b.ToString("0.##", CultureInfo.InvariantCulture);

        _loading = false;
        UpdateOkText();
        UpdatePreview();
        Loaded += (_, _) => _title.Focus();
    }

    static int SubjOrder(string s) => Array.IndexOf(CommonSubjects, s) is int i && i >= 0 ? i : 99;

    string CaliberSummary()
    {
        var s = _book.Settings;
        return $"0 分{(s.CountZeroAsAttended ? "计入" : "不计入")}实考 · 临界 {s.CriticalMargin:0.##}（总分 {s.TotalCriticalMargin:0.##}） · 锚点 "
            + string.Join("/", s.CoverAnchors.Take(5).Select(x => x.ToString("0.##", CultureInfo.InvariantCulture))) + "% · "
            + $"B+ ≤ {s.CapBPlus * 100m:0.##}% · B ≤ {s.CapB * 100m:0.##}% · 导出脱敏：姓名{(s.MaskNameOnExport ? "开" : "关")} / 考号{(s.MaskExamNo ? "开" : "关")} · "
            + $"科任：看全科{(s.SubjectSeeAllSubjects ? "开" : "关")} · 看别科备注{(s.SubjectSeeOtherNotes ? "开" : "关")} · 导全班{(s.SubjectExportAllDetails ? "开" : "关")}";
    }

    // ── 导入成绩表（弹窗内）────────────────────────────────────
    void PickScoreFiles()
    {
        _err.Text = "";
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择成绩表（可多选：单科逐题表 / 考生成绩表 / 简明成绩表）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", Multiselect = true, CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var notes = new List<string>();
        var accepted = new List<SheetProbeInfo>();
        foreach (var path in dlg.FileNames)
        {
            var name = Path.GetFileName(path);
            var tpl = GradeImporter.DetectTemplate(path);
            if (tpl == "T7") { notes.Add($"{name}：这是《等级分数线》表 → 请用下方「等级分数线 → 导入等级分数线」选择"); continue; }
            if (tpl == "T8") { notes.Add($"{name}：含「起点指标」→ 请用下方「起点目标 → 表格导入（起点指标）」选择"); continue; }
            if (tpl == "未知") { notes.Add($"{name}：认不出表版式（支持：单科逐题表 / 考生成绩表 / 简明成绩表）"); continue; }
            var info = GradeImporter.ProbeSheet(path);
            if (info.Template is not ("T5" or "T6" or "T9"))
            {
                notes.Add($"{name}：{(info.Warnings.Count > 0 ? string.Join("；", info.Warnings) : "读不出成绩表信息")}");
                continue;
            }
            info.FileName = name;
            accepted.Add(info);
        }
        if (accepted.Count == 0)
        {
            _err.Text = notes.Count > 0 ? "没有可导入的成绩表：" + string.Join("；", notes) : "没有选择文件。";
            return;
        }

        _importFiles.Clear();
        foreach (var info in accepted)
        {
            var full = dlg.FileNames.FirstOrDefault(f => Path.GetFileName(f) == info.FileName);
            if (full != null) _importFiles.Add(full);
        }

        // 自动回填：名称 / 日期 / 类型 / 范围
        var first = accepted[0];
        if (first.Title.Length > 0) _title.Text = first.Title;
        if (first.Date.Length > 0) _date.Text = first.Date;
        _importGrade = GradeOf(first.Title);
        if (_importGrade.Length == 0) _importGrade = GradeOf(first.FileName);
        AutoKindScope(first.Title, first.FileName);

        // 自动勾选：班级 / 科目（表内出现的班与科）
        var detCls = accepted.SelectMany(i => i.Classes).Where(c => c.Length > 0).Distinct().ToList();
        if (detCls.Count > 0)
        {
            var opts = _book.Students.Select(s => s.ClassKey).Where(c => c.Length > 0).Concat(detCls).Distinct()
                .OrderBy(ClassSort).ThenBy(c => c, StringComparer.Ordinal).ToList();
            _classDrop.SetOptions(opts, detCls);
        }
        var detSub = accepted.SelectMany(i => i.Subjects).Where(s => s.Length > 0).Distinct().OrderBy(SubjOrder).ToList();
        if (detSub.Count > 0)
        {
            var opts = _book.Sheets.Select(s => s.Subject).Where(s => s.Length > 0).Select(GradeConst.NormSubject).Concat(detSub).Distinct()
                .OrderBy(SubjOrder).ThenBy(s => s, StringComparer.Ordinal).ToList();
            _subjDrop.SetOptions(opts, detSub);
        }

        var parts = accepted.Select(i => $"{i.FileName}（{TplLabel(i.Template)}{(i.Subjects.Count > 0 ? " · " + string.Join("/", i.Subjects) : "")}{(i.Classes.Count > 0 ? " · " + i.Classes.Count + " 个班" : "")}）");
        _importText.Text = $"已选 {accepted.Count} 份：" + string.Join("、", parts)
            + "。已按表格自动填入名称 / 日期 / 班级 / 科目，均可修改；创建时一并导入并自动匹配花名册。";
        _importText.Foreground = Ink;
        _btnClearImport.Visibility = Visibility.Visible;
        if (notes.Count > 0) _err.Text = "部分文件未选：" + string.Join("；", notes);
        UpdateOkText();
    }

    static string GradeOf(string text)
    {
        foreach (var g in new[] { "七年级", "八年级", "九年级" })
            if ((text ?? "").Contains(g)) return g;
        return "";
    }

    void ClearImportFiles()
    {
        _importFiles.Clear();
        _importGrade = "";
        _importText.Text = "未选成绩表：只建空成绩单（之后可逐项录入）；点左边按钮可一次选多份（单科逐题表 / 考生成绩表 / 简明成绩表）";
        _importText.Foreground = Muted;
        _btnClearImport.Visibility = Visibility.Collapsed;
        _err.Text = "";
        UpdateOkText();
    }

    static string TplLabel(string tpl) => tpl switch { "T5" => "单科逐题表", "T6" => "考生成绩表", "T9" => "简明成绩表", _ => tpl };

    void AutoKindScope(string title, string fileName)
    {
        string kind = title.Contains("期中") ? "期中" : title.Contains("期末") ? "期末" : title.Contains("月考") ? "月考"
            : title.Contains("单元") ? "单元测" : title.Contains("周测") ? "周测" : title.Contains("平时") ? "平时小测" : "";
        if (kind.Length > 0 && GradeCreator.KindOptions.Contains(kind)) _kind.SelectedItem = kind;
        bool joint = Regex.IsMatch(fileName, @"[（(]G[)）]") || Regex.IsMatch(title, @"[（(]G[)）]");
        if (joint) _scope.SelectedItem = "联考";
    }

    void UpdateOkText()
    {
        int n = _subjDrop.Selected.Count;
        int c = _classDrop.Selected.Count;
        string prefix = _importFiles.Count > 0 ? "创建并导入" : "创建考试";
        _okBtn.Content = prefix + (c > 0 && n > 0 ? $"（{c} 班 × {n} 科）" : $"（{n} 科）");
    }

    // ── 等级分数线模式 ─────────────────────────────────────────
    void BandModeChanged()
    {
        if (_loading) return;
        _manualPanel.Visibility = _rbManual.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _tablePanel.Visibility = _rbTable.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _provText.Visibility = _rbProv.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _loading = true;
        _chkReadLines.IsChecked = _rbTable.IsChecked == true;
        _loading = false;
        if (_rbProv.IsChecked == true) UpdatePreview();
    }

    /// <summary>导入等级分数线：直接用 T7 的只读解析读四条线（+ 总分线），不必先建考次再导入。</summary>
    void PickBandTable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择《等级分数线》/《年级统计表》Excel（含「等级」列 + 各科指标列）",
            Filter = "Excel 工作簿 (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!GradeImporter.ReadBandTable(dlg.FileName, out var info, out var err))
        {
            _tableLines.Clear(); _tableFile = "";
            _bandFile.Text = "";
            _bandTableText.Text = "读取失败：" + err;
            _err.Text = err;
            return;
        }
        _tableLines.Clear();
        foreach (var kv in info.Lines) _tableLines[kv.Key] = (decimal[])kv.Value.Clone();
        _tableFile = dlg.FileName;
        _bandFile.Text = Path.GetFileName(dlg.FileName);
        _bandTableText.Text = $"已读出 {info.Lines.Count} 个指标等级线：{info.PreviewText}。"
            + "创建时按所选科目逐科套用（4 条线 + 总分A / 总分B / 总分等级线）；表内没有的科目回退折算线并提示。";
        _err.Text = "";
    }

    // ── 起点目标模式 ───────────────────────────────────────────
    void TargetModeChanged()
    {
        if (_loading) return;
        _manualTargetPanel.Visibility = _rbTgtManual.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _targetTablePanel.Visibility = _rbTgtTable.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    void PickTargetTable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择含「起点指标」的工作簿（如《教师达标统计表》/《起点数据》）",
            Filter = "Excel 工作簿 (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;
        if (GradeImporter.DetectTemplate(dlg.FileName) != "T8")
        {
            _targetTableFile = "";
            _targetFile.Text = "";
            _targetTableText.Text = "读取失败：这张表里没有「起点指标」矩阵（需要 A+起点 / A起点 / B+起点 / B起点 表头 + 逐班行），请确认选的是《教师达标统计表》/《起点数据》。";
            return;
        }
        _targetTableFile = dlg.FileName;
        _targetFile.Text = Path.GetFileName(dlg.FileName);
        _targetTableText.Text = "已选《起点指标》表：创建后只把 A+ / A / B+ / B 的起点人数写成本次目标人数（C 目标保留系统设定），"
            + "目标来源标「起点指标（起点≠目标）」，之后重算不会覆盖这些目标。";
        _err.Text = "";
    }

    void UpdatePreview()
    {
        if (_rbProv.IsChecked == true || _provText.Visibility == Visibility.Visible)
            _provText.Text = ProvisionalText();
    }

    string ProvisionalText()
    {
        if (!decimal.TryParse(_full.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var full) || full <= 0 || full > 1000)
            return "满分请填 1–1000 的数字（折算线随满分变化）。";
        var (ap, a, bp, b) = ProvisionalLines(full);
        string c = b >= 1m ? $"C ≤ {b - 1m:0.##}" : "C ≤ 其他";
        return $"折算预置线（满分 {full:0.##}）：A+ ≥ {ap:0.##} · A ≥ {a:0.##} · B+ ≥ {bp:0.##} · B ≥ {b:0.##} · {c}（录入分数后按实考分布重算）";
    }

    void FillManualLines(string text)
    {
        var parts = Regex.Split(text ?? "", @"[\s,，、/;]+").Where(x => x.Length > 0).ToList();
        if (parts.Count < 4) { _err.Text = "手填等级线需要 4 个数字：A+ / A / B+ / B（空格或逗号分隔）。"; return; }
        for (int i = 0; i < 4; i++) _mLines[i].Text = parts[i];
        _err.Text = "";
    }

    void FillTargets(string text)
    {
        var parts = Regex.Split(text ?? "", @"[\s,，、/;]+").Where(x => x.Length > 0).ToList();
        if (parts.Count == 0 || parts.Count > 5) { _err.Text = "目标人数需要 5 个值（A+ / A / B+ / B / C ≤；不设留空）。"; return; }
        for (int i = 0; i < 5; i++) _tgt[i].Text = i < parts.Count ? parts[i] : "";
        _err.Text = "";
    }

    // ── 创建 / 导入 ───────────────────────────────────────────
    (int Ok, int Fail, string Log, List<string> Warnings) ImportInto(string examId, string date)
    {
        int okN = 0, failN = 0;
        var log = new List<string>();
        var warns = new List<string>();
        foreach (var path in _importFiles)
        {
            var name = Path.GetFileName(path);
            try
            {
                var r = GradeImporter.Import(path, _book, new ImportOptions { TargetExamId = examId, ExamDate = date });
                if (r.Ok) okN++; else failN++;
                log.Add((r.Ok ? "[成功] " : "[失败] ") + r.Message);
                foreach (var w in r.Warnings.Take(3)) warns.Add(w);
            }
            catch (Exception ex)
            {
                failN++;
                log.Add($"[失败] {name}：{ex.Message}");
            }
        }
        return (okN, failN, string.Join("\n", log), warns);
    }

    void RosterAutoMatch(List<string> warns, List<string> msgs)
    {
        var rb = GradeRoster.Rebuild(_book);
        var rv = GradeRoster.Review(_book);
        msgs.Add("花名册自动匹配：" + rv.SummaryText().Replace("\r", "").Replace("\n", "；"));
        foreach (var w in rb.Warnings.Take(3)) warns.Add(w);
        if (rv.Suspicious + rv.Unlinked > 0)
            warns.Add($"花名册有 {rv.Suspicious + rv.Unlinked} 个待确认项（可疑 / 未关联），可到「花名册… → 匹配校对」人工修正");
    }

    void OnCreate()
    {
        _err.Text = "";
        string title = _title.Text.Trim();
        if (title.Length == 0) { _err.Text = "请填写考试名称（或点「导入成绩表…」自动填入）。"; _title.Focus(); return; }
        if (_importFiles.Count > 0 && _importGrade.Length > 0 && !title.Contains(_importGrade))
        {
            _err.Text = $"所选成绩表是「{_importGrade}」的，考试名称里请保留「{_importGrade}」字样（班级名靠它补年级前缀，否则对不上班）。";
            _title.Focus();
            return;
        }
        var cls = _classDrop.Selected.ToList();
        if (cls.Count == 0) { _err.Text = "至少选一个班级（点「班级」下拉勾选，或点全选）。"; return; }
        var subs = _subjDrop.Selected.ToList();
        if (subs.Count == 0) { _err.Text = "至少选一个科目（点「科目」下拉勾选，或点全选）。"; return; }
        if (!decimal.TryParse(_full.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var full) || full <= 0 || full > 1000)
        { _err.Text = "满分请填 1–1000 的数字。"; _full.Focus(); return; }
        if (!decimal.TryParse(_margin.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var margin) || margin < 0 || margin > 60)
        { _err.Text = "临界幅度请填 0–60 的数字（默认 4）。"; _margin.Focus(); return; }
        string date = _date.Text.Trim();
        if (!Regex.IsMatch(date, @"^\d{4}-\d{2}(-\d{2})?$")) { _err.Text = "日期请按 2026-12-08（或 2026-12）格式填写。"; _date.Focus(); return; }
        string scope = _scope.SelectedItem as string ?? "班内平时";

        // 先校验各卡片选项，再动数据
        var o = new CreateExamOptions
        {
            Title = title,
            Kind = _kind.SelectedItem as string ?? "平时小测",
            Scope = scope,
            Date = date,
            Classes = cls,
            Subjects = subs,
            FullScore = full,
            CriticalMargin = margin,
            CreateComposite = _chkComposite.IsChecked == true,
            TargetMode = _rbTgtManual.IsChecked == true ? "手填" : (_rbTgtLast.IsChecked == true ? "沿用上次" : "系统设定")
        };
        if (_rbManual.IsChecked == true)
        {
            var lines = new decimal[4];
            for (int i = 0; i < 4; i++)
                if (!decimal.TryParse(_mLines[i].Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out lines[i]))
                { _err.Text = $"{GradeConst.BandOrder[i]} 线请填数字（0–{full:0.##}）。"; _mLines[i].Focus(); return; }
            o.BandMode = "手填";
            o.ManualLines = lines;
        }
        else if (_rbTable.IsChecked == true)
        {
            if (_tableLines.Count == 0 || _tableFile.Length == 0)
            {
                _err.Text = "选了「导入等级分数线」，请先点「选择 Excel…」读出等级线（也可改选「按本班实考折算」）。";
                return;
            }
            o.BandMode = "读年级统计表";
            o.ImportedBandLines = new Dictionary<string, decimal[]>(_tableLines, StringComparer.Ordinal);
            o.ImportedBandFile = _tableFile;
        }
        else o.BandMode = "按本班实考折算";

        if (o.TargetMode == "手填")
        {
            var tg = new int?[5];
            for (int i = 0; i < 5; i++)
            {
                string t = _tgt[i].Text.Trim();
                if (t.Length == 0) { tg[i] = null; continue; }
                if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 0)
                { _err.Text = $"{(i == 4 ? "C ≤" : GradeConst.BandOrder[i])} 目标人数请填非负整数（不设可留空）。"; _tgt[i].Focus(); return; }
                tg[i] = v;
            }
            o.Targets = tg;
        }
        bool wantTargetTable = _rbTgtTable.IsChecked == true;
        if (wantTargetTable && (_targetTableFile.Length == 0 || !File.Exists(_targetTableFile)))
        {
            _err.Text = "选了「表格导入（起点指标）」，请先点「选择 Excel…」选好含起点指标的表格（或改选其他目标方式）。";
            return;
        }

        // 同名考次 + 选了成绩表 → 把成绩并入已有考次（保留给已有考次追加导表的能力）
        var norm = GradeConst.NormExamTitle(title);
        var existing = _book.Exams.FirstOrDefault(e => e.NormalizedTitle == norm);
        if (existing != null)
        {
            if (_importFiles.Count == 0)
            {
                _err.Text = $"已存在同名考次「{existing.Title}」：换个名称，或点「导入成绩表…」把成绩并入该场（仍会用这里的日期）。";
                _title.Focus();
                return;
            }
            var (okM, failM, logM, wM) = ImportInto(existing.Id, date);
            var msgsM = new List<string>
            {
                $"已并入已有考次「{existing.Title}」：成绩表成功 {okM} 份 · 失败 {failM} 份",
                logM
            };
            if (okM > 0)
            {
                GradeCalculator.RecalcBands(_book, existing);
                GradeCalculator.RecomputeAllItemStats(_book);
                RosterAutoMatch(wM, msgsM);
            }
            Created = true;
            MergedIntoExisting = true;
            ExamId = existing.Id;
            ResultMessage = string.Join("\n", msgsM.Where(x => x.Length > 0));
            Warnings = wM.Distinct().ToList();
            Close();
            return;
        }

        var res = GradeCreator.Create(_book, o);
        if (!res.Ok) { _err.Text = res.Message; return; }
        var exam = _book.Exams.First(e => e.Id == res.ExamId);
        var msgs = new List<string> { res.Message };
        var warnsAll = new List<string>(res.Warnings);

        // 等级分数线：Create 已套各科 4 条线；这里补 总分A / 总分B / 总分 的等级线（并保持目标人数不变）
        if (_rbTable.IsChecked == true && _tableFile.Length > 0)
        {
            var br = GradeImporter.ImportBands(_tableFile, _book, new ImportOptions { BandExamId = res.ExamId });
            if (br.Ok) msgs.Add(br.Message);
            else warnsAll.Add("等级分数线里的总分线未套上：" + br.Message);
        }

        // 导入成绩表 → 重算（导入表 / 手填线不重算，已有目标保留）→ 花名册自动匹配
        if (_importFiles.Count > 0)
        {
            var (okN, failN, log, w) = ImportInto(res.ExamId, date);
            msgs.Add($"成绩表导入：成功 {okN} 份 · 失败 {failN} 份");
            if (log.Length > 0) msgs.Add(log);
            warnsAll.AddRange(w);
            GradeCalculator.RecalcBands(_book, exam);
            GradeCalculator.RecomputeAllItemStats(_book);
            if (okN > 0 && _rbTable.IsChecked == true && (o.TargetMode == "系统设定" || wantTargetTable))
            {
                // 「导入表」的线 RecalcBands 不重算，目标也不会补：这里按实考 × 锚点补系统目标（起点目标模式随后会覆盖 A+~B）
                foreach (var sh in _book.Sheets.Where(x => x.ExamId == exam.Id && x.Kind == GradeConst.KindSubject && x.BandSource == GradeConst.BandSourceTable))
                {
                    var actual = sh.Rows.Count(r => r.Status == GradeConst.StatusOk && r.Score != null && (r.Score > 0 || (r.Score == 0 && _book.Settings.CountZeroAsAttended)));
                    var tg = GradeCalculator.TargetCounts(actual, _book.Settings.CoverAnchors);
                    for (int i = 0; i < 5 && i < sh.Bands.Count; i++) sh.Bands[i].TargetCount = tg[i];
                    sh.TargetSource = GradeConst.TargetSourceDefault;
                }
            }
            if (okN > 0) RosterAutoMatch(warnsAll, msgs);
        }

        // 起点目标（起点指标）→ 覆盖 A+ / A / B+ / B 目标人数
        if (wantTargetTable)
        {
            var sr = GradeImporter.ImportStartTargets(_targetTableFile, _book, res.ExamId);
            if (sr.Ok) { msgs.Add(sr.Message); warnsAll.AddRange(sr.Warnings); }
            else warnsAll.Add("起点目标未导入：" + sr.Message);
        }

        Created = true;
        MergedIntoExisting = false;
        ExamId = res.ExamId;
        ResultMessage = string.Join("\n", msgs.Where(x => x.Length > 0));
        Warnings = warnsAll.Distinct().ToList();
        Close();
    }
}

/// <summary>
/// 下拉多选（勾选框列表）：按钮显示已选摘要，点开弹层可勾选 / 全选 / 清空，底部可添加其他名称。
/// </summary>
public sealed class CheckListDropdown
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush BorderBrush = new(Color.FromRgb(0xCB, 0xD5, 0xE1));

    readonly Func<string, string> _norm;
    readonly Button _btn = new()
    {
        Width = 280, Height = 30, Padding = new Thickness(8, 4, 8, 4), Background = Brushes.White,
        BorderBrush = BorderBrush, BorderThickness = new Thickness(1), Foreground = Ink,
        HorizontalContentAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand, FontSize = 12.5
    };
    readonly Popup _popup = new() { Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true };
    readonly StackPanel _list = new() { Orientation = Orientation.Vertical };
    readonly List<(CheckBox Box, string Key)> _items = new();
    readonly List<string> _options = new();
    bool _suppress;

    public FrameworkElement Root => _btn;
    public event Action? Changed;

    public CheckListDropdown(Func<string, string> norm, string addHint)
    {
        _norm = norm;
        _btn.Click += (_, _) => _popup.IsOpen = !_popup.IsOpen;

        var panel = new StackPanel { Orientation = Orientation.Vertical, Width = 268 };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(new TextBlock { Text = "勾选（可多选）", FontSize = 11.5, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        var allBtn = LinkBtn("全选");
        var noneBtn = LinkBtn("清空");
        noneBtn.Margin = new Thickness(8, 0, 0, 0);
        right.Children.Add(allBtn);
        right.Children.Add(noneBtn);
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        panel.Children.Add(head);
        panel.Children.Add(new ScrollViewer
        {
            Content = _list, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 2, 4)
        });

        var addRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var addBtn = new Button { Content = "添加", Padding = new Thickness(9, 3, 9, 3), Cursor = Cursors.Hand, Margin = new Thickness(6, 0, 0, 0) };
        var addBox = new TextBox { Height = 26, Padding = new Thickness(5, 2, 5, 2), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = addHint };
        DockPanel.SetDock(addBtn, Dock.Right);
        addRow.Children.Add(addBtn);
        addRow.Children.Add(addBox);
        panel.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 6, 0, 0), Child = addRow });

        void AddFromBox()
        {
            var k = _norm(addBox.Text ?? "");
            if (k.Length == 0) return;
            AddOption(k, true);
            addBox.Text = "";
            addBox.Focus();
        }
        addBtn.Click += (_, _) => AddFromBox();
        addBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { AddFromBox(); e.Handled = true; } };
        allBtn.Click += (_, _) => { _suppress = true; foreach (var it in _items) it.Box.IsChecked = true; _suppress = false; RefreshButton(); Changed?.Invoke(); };
        noneBtn.Click += (_, _) => { _suppress = true; foreach (var it in _items) it.Box.IsChecked = false; _suppress = false; RefreshButton(); Changed?.Invoke(); };

        _popup.Child = new Border
        {
            Background = Brushes.White, BorderBrush = BorderBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 0, 10, 10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.18 },
            Child = panel
        };
        _popup.PlacementTarget = _btn;
        RefreshButton();
    }

    static Button LinkBtn(string t) => new()
    {
        Content = t, Padding = new Thickness(4, 1, 4, 1), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8)), Cursor = Cursors.Hand, FontSize = 11.5
    };

    public IReadOnlyList<string> Selected => _items.Where(i => i.Box.IsChecked == true).Select(i => i.Key).ToList();

    public void SetOptions(IEnumerable<string> options, IEnumerable<string>? selected)
    {
        var selSet = selected == null ? null : new HashSet<string>(selected.Select(_norm));
        var keep = Selected.ToHashSet();
        _suppress = true;
        _options.Clear();
        _items.Clear();
        _list.Children.Clear();
        foreach (var o in options.Select(_norm).Where(x => x.Length > 0).Distinct())
        {
            bool check = selSet != null ? selSet.Contains(o) : keep.Contains(o);
            AddBoxInternal(o, check);
        }
        _suppress = false;
        RefreshButton();
        Changed?.Invoke();
    }

    public void AddOption(string raw, bool select)
    {
        var k = _norm(raw ?? "");
        if (k.Length == 0) return;
        var exist = _items.FirstOrDefault(i => i.Key == k);
        if (exist.Box != null)
        {
            if (select) exist.Box.IsChecked = true;
        }
        else
        {
            AddBoxInternal(k, select);
        }
        RefreshButton();
        Changed?.Invoke();
    }

    void AddBoxInternal(string key, bool isChecked)
    {
        _options.Add(key);
        var cb = new CheckBox
        {
            Content = key, Tag = key, IsChecked = isChecked, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 3),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        cb.Click += (_, _) => { if (_suppress) return; RefreshButton(); Changed?.Invoke(); };
        _list.Children.Add(cb);
        _items.Add((cb, key));
    }

    void RefreshButton()
    {
        var sel = Selected;
        string txt = sel.Count == 0 ? "（未选）"
            : sel.Count <= 3 ? string.Join("、", sel)
            : string.Join("、", sel.Take(3)) + $" 等 {sel.Count} 个";
        _btn.Content = txt + "   ▾";
        _btn.ToolTip = sel.Count == 0 ? "点开勾选（支持全选 / 清空）；列表底部可添加其他名称" : "已选：" + string.Join("、", sel);
    }
}
