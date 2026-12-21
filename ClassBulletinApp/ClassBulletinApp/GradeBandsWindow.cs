using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using ScheduleCore.Models;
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
using Brushes = System.Windows.Media.Brushes;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;

namespace ClassBulletinApp;

/// <summary>
/// 图 05 · 等级分与目标（独立窗口，v0.8）。
/// <para>按「考次 × 班级 × 科目」编辑五条等级线与五档目标人数：手填下限 / 目标、按实考×锚点套用目标预设、
/// 封顶校验（B+ ≤ 75% 满分、B ≤ 60% 满分）、实时临界预览；「保存并重算临界生」写回成绩单
/// （BandSource=手填、目标改过则 TargetSource=手填，重算不覆盖），由调用方保存成绩册并刷新。</para>
/// </summary>
public class GradeBandsWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush WarnBg = new(Color.FromRgb(0xFE, 0xF3, 0xC7));
    static readonly SolidColorBrush WarnBorder = new(Color.FromRgb(0xFD, 0xBA, 0x74));
    static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x15, 0x80, 0x3D));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));

    readonly GradeBook _book;
    readonly GradeExam _exam;
    readonly string _classKey;
    readonly List<ExamSheet> _sheets;
    ExamSheet _sheet;

    readonly ComboBox _subjCombo = new() { Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox _marginBox = new() { Width = 56, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox[] _lineBoxes = new TextBox[4];
    readonly TextBlock[] _cLineBlocks = new TextBlock[5];
    readonly TextBlock[] _bandTexts = new TextBlock[5];
    readonly TextBox[] _targetBoxes = new TextBox[5];
    readonly TextBlock[] _countCells = new TextBlock[5];
    readonly TextBlock[] _achCells = new TextBlock[5];
    readonly TextBlock _presetText = new() { FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _capCheck = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock _previewTitle = new() { FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = Ink };
    readonly TextBlock _previewDetail = new() { FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0x41, 0x0B)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), LineHeight = 19 };
    readonly TextBlock _previewRule = new() { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x85, 0x5B, 0x12)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
    readonly CheckBox _chkMarginDefault = new() { Content = "同时保存为默认临界幅度（新建考试沿用）", FontSize = 12.5, Margin = new Thickness(0, 12, 0, 0) };

    /// <summary>关闭时是否为「保存并重算临界生」（调用方据此写盘并刷新）。</summary>
    public bool Saved { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, System.Windows.Media.Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center
    };

    public GradeBandsWindow(GradeBook book, GradeExam exam, string classKey, string? initialSubject = null)
    {
        _book = book;
        _exam = exam;
        _classKey = classKey;
        _sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == classKey)
            .OrderBy(s => Array.IndexOf(new[] { "语文", "数学", "英语", "物理", "化学", "历史", "道法", "地理", "生物", "体育" }, s.Subject))
            .ThenBy(s => s.Subject).ToList();
        _sheet = _sheets.FirstOrDefault(s => s.Subject == initialSubject) ?? _sheets.FirstOrDefault() ?? new ExamSheet();

        Title = "等级分与目标";
        Width = 960; Height = 660; MinWidth = 880; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 16, 20, 14);

        var root = new StackPanel { Orientation = Orientation.Vertical };

        // ── 页头 ──
        root.Children.Add(Lbl("等级分与目标", 18, true));
        var total = _sheet.Rows.Count(r => r.Status == GradeConst.StatusOk || r.Status == GradeConst.StatusAbsent);
        int actual = _sheet.Rows.Count(r => r.Status == GradeConst.StatusOk && (r.Score > 0 || (r.Score == 0 && book.Settings.CountZeroAsAttended)));
        root.Children.Add(Lbl($"{classKey} · {_sheet.Subject} · {exam.Title}（{exam.Date}）· 应考 {total} / 实考 {actual}", 12, false, Muted));

        // ── 顶条：科目 / 等级方案 / 满分 / 临界幅度 ──
        var top = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int tc = 0;
        void AddTop(UIElement el) { Grid.SetColumn(el, tc++); top.Children.Add(el); }

        var lblSubj = Lbl("科目", 12.5, false, Muted); lblSubj.Margin = new Thickness(0, 0, 6, 0); AddTop(lblSubj);
        _subjCombo.ItemsSource = _sheets.Select(s => s.Subject).ToList();
        _subjCombo.SelectedItem = _sheet.Subject; _subjCombo.Margin = new Thickness(0, 0, 18, 0);
        AddTop(_subjCombo);

        var lblPlan = Lbl("等级方案", 12.5, false, Muted); lblPlan.Margin = new Thickness(0, 0, 6, 0); AddTop(lblPlan);
        var plan = new ComboBox { Width = 200, Margin = new Thickness(0, 0, 18, 0) };
        plan.Items.Add("A+ / A / B+ / B / C 五等");
        plan.SelectedIndex = 0;
        AddTop(plan);

        var lblFull = Lbl("满分", 12.5, false, Muted); lblFull.Margin = new Thickness(0, 0, 6, 0); AddTop(lblFull);
        var fullBox = new TextBox { Width = 56, Text = _sheet.FullScore.ToString("0.##", CultureInfo.InvariantCulture), IsReadOnly = true, Background = Soft, Margin = new Thickness(0, 0, 6, 0) };
        AddTop(fullBox);
        var lblPt = Lbl("分", 12.5, false, Muted); lblPt.Margin = new Thickness(0, 0, 18, 0); AddTop(lblPt);

        var lblMargin = Lbl("临界幅度", 12.5, false, Muted); lblMargin.Margin = new Thickness(0, 0, 6, 0); AddTop(lblMargin);
        _marginBox.Margin = new Thickness(0, 0, 6, 0);
        _marginBox.TextChanged += (_, _) => UpdatePreview();
        AddTop(_marginBox);
        AddTop(Lbl("分", 12.5, false, Muted));

        root.Children.Add(top);

        // ── 等级线 / 目标表 ──
        var table = new Border { BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 12, 0, 0), Background = Brushes.White };
        var tg = new Grid();
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r <= 5; r++) tg.RowDefinitions.Add(new RowDefinition { Height = r == 0 ? new GridLength(34) : new GridLength(40) });

        void Cell(int row, int col, UIElement el, bool header = false)
        {
            var b = new Border
            {
                BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 0, 8, 0),
                Background = header ? Soft : Brushes.Transparent
            };
            b.Child = el;
            Grid.SetRow(b, row); Grid.SetColumn(b, col);
            if (row == 5) b.BorderThickness = new Thickness(0);
            tg.Children.Add(b);
        }
        Cell(0, 0, Lbl("等级", 12, false, Muted), true);
        Cell(0, 1, Lbl("等级分下限", 12, false, Muted), true);
        Cell(0, 2, Lbl("表内分档", 12, false, Muted), true);
        Cell(0, 3, Lbl("目标人数（≥线）", 12, false, Muted), true);
        Cell(0, 4, Lbl("当前实有（≥线）", 12, false, Muted), true);
        Cell(0, 5, Lbl("达标情况", 12, false, Muted), true);

        for (int i = 0; i < 5; i++)
        {
            string name = GradeConst.BandOrder[i];
            var nameBlock = Lbl(name, 13, true, name == "C" ? new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)) : Primary);
            Cell(i + 1, 0, nameBlock);

            if (i < 4)
            {
                var tb = new TextBox { Width = 72, HorizontalAlignment = HorizontalAlignment.Left };
                tb.TextChanged += (_, _) => UpdatePreview();
                _lineBoxes[i] = tb;
                Cell(i + 1, 1, tb);
            }
            else
            {
                _cLineBlocks[i] = Lbl("—", 12.5);
                Cell(i + 1, 1, _cLineBlocks[i]);
            }

            _bandTexts[i] = Lbl("—", 12, false, Muted);
            Cell(i + 1, 2, _bandTexts[i]);

            var tt = new TextBox { Width = 64, HorizontalAlignment = HorizontalAlignment.Left };
            tt.TextChanged += (_, _) => UpdatePreview();
            _targetBoxes[i] = tt;
            Cell(i + 1, 3, tt);

            _countCells[i] = Lbl("—", 13, true);
            Cell(i + 1, 4, _countCells[i]);

            _achCells[i] = Lbl("—", 12.5);
            Cell(i + 1, 5, _achCells[i]);
        }
        table.Child = tg;
        root.Children.Add(table);

        // 目标人数预设
        var presetRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var lblPreset = Lbl("目标人数预设", 12.5, true); lblPreset.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(lblPreset, 0); presetRow.Children.Add(lblPreset);
        var applyBtn = new Button { Content = "按实考 × 锚点套用", Padding = new Thickness(10, 4, 10, 4), Cursor = System.Windows.Input.Cursors.Hand };
        applyBtn.Click += (_, _) => ApplyPresetTargets();
        Grid.SetColumn(applyBtn, 1); presetRow.Children.Add(applyBtn);
        Grid.SetColumn(_presetText, 2); _presetText.Margin = new Thickness(12, 0, 0, 0); presetRow.Children.Add(_presetText);
        root.Children.Add(presetRow);

        // 划线校验
        root.Children.Add(_capCheck);

        // 实时预览条
        var previewBox = new Border
        {
            Background = WarnBg, BorderBrush = WarnBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 12, 0, 0)
        };
        var pv = new StackPanel();
        pv.Children.Add(_previewTitle);
        pv.Children.Add(_previewDetail);
        pv.Children.Add(_previewRule);
        previewBox.Child = pv;
        root.Children.Add(previewBox);

        _chkMarginDefault.ToolTip = "只改本机默认临界幅度；等级分线本身不沿用：每次考试重新读取 / 重新切分，历史考试保留当时快照，不追溯。";
        root.Children.Add(_chkMarginDefault);

        // 底部说明 + 按钮
        var foot = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var note = Lbl("等级分线与目标只保存在本机成绩册，随成绩册备份（自动保留最近 5 份），不进数据包、不上传、不下发教室机。\n" +
            "人数按累计口径：A+～B 的「实有 / 目标」= 达到该等级线及以上的人数（含上一档，例：A+ 4 人、≥A 线 17 人时 A 记 17 人，不扣 A+）；C = 低于 B 线人数（目标为上限）。\n" +
            "保存后本班该科立即按新线重算等级 / 达标 / 临界生；历史考试保留当时快照，不追溯。", 11.5, false, Muted);
        note.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(note, 0); foot.Children.Add(note);
        var cancel = new Button { Content = "取消", Width = 72, Padding = new Thickness(8, 5, 8, 5), IsCancel = true, Margin = new Thickness(12, 0, 8, 0) };
        cancel.Click += (_, _) => Close();
        Grid.SetColumn(cancel, 1); foot.Children.Add(cancel);
        var save = new Button
        {
            Content = "保存并重算临界生", Padding = new Thickness(14, 6, 14, 6), Background = Primary, Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand
        };
        save.Click += (_, _) => SaveAndClose();
        Grid.SetColumn(save, 2); foot.Children.Add(save);
        root.Children.Add(foot);

        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) } };

        _subjCombo.SelectionChanged += (_, _) =>
        {
            if (_subjCombo.SelectedItem is not string subj) return;
            var ns = _sheets.FirstOrDefault(s => s.Subject == subj);
            if (ns == null) return;
            _sheet = ns;
            LoadSheet();
        };
        LoadSheet();
    }

    void LoadSheet()
    {
        if (_sheet == null) return;
        _marginBox.Text = _sheet.CriticalMargin.ToString("0.##", CultureInfo.InvariantCulture);
        var bands = _sheet.Bands;
        for (int i = 0; i < 4; i++)
        {
            decimal v = i < bands.Count ? bands[i].MinScore : 0;
            _lineBoxes[i].Text = v.ToString("0.##", CultureInfo.InvariantCulture);
        }
        for (int i = 0; i < 5; i++)
        {
            int? t = i < bands.Count ? bands[i].TargetCount : null;
            _targetBoxes[i].Text = t?.ToString(CultureInfo.InvariantCulture) ?? "";
            _bandTexts[i].Text = i < bands.Count && !string.IsNullOrWhiteSpace(bands[i].BandText) ? bands[i].BandText : "—";
        }
        _chkMarginDefault.IsChecked = false;
        _chkMarginDefault.Content = $"同时保存为默认临界幅度（新建考试沿用，当前默认 {_book.Settings.CriticalMargin:0.##} 分）";
        UpdatePreview();
    }

    bool TryRead(out decimal[] lines, out int?[] targets, out decimal margin, out string parseError)
    {
        lines = new decimal[4];
        targets = new int?[5];
        margin = 0;
        parseError = "";
        if (!decimal.TryParse(_marginBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out margin))
        {
            parseError = "临界幅度请填数字（0–60）。";
            return false;
        }
        for (int i = 0; i < 4; i++)
            if (!decimal.TryParse(_lineBoxes[i].Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out lines[i]))
            {
                parseError = $"{GradeConst.BandOrder[i]} 等级分下限请填数字。";
                return false;
            }
        for (int i = 0; i < 5; i++)
        {
            var t = _targetBoxes[i].Text.Trim();
            if (t.Length == 0) { targets[i] = null; continue; }
            if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < 0)
            {
                parseError = $"{GradeConst.BandOrder[i]} 目标人数请填非负整数（或留空）。";
                return false;
            }
            targets[i] = n;
        }
        return true;
    }

    void UpdatePreview()
    {
        if (_sheet == null) return;
        if (!TryRead(out var lines, out var targets, out var margin, out var err))
        {
            SetPreviewError(err);
            return;
        }
        GradeCalculator.PreviewBands(_sheet, lines, margin, targets, out var counts, out var crit, out err);
        if (err.Length > 0)
        {
            SetPreviewError(err);
            return;
        }

        // 实有 / 达标
        for (int i = 0; i < 5; i++)
        {
            _countCells[i].Text = counts[i].ToString();
            int? t = targets[i];
            if (t == null)
            {
                _achCells[i].Text = "未设目标";
                _achCells[i].Foreground = Muted;
            }
            else if (GradeCalculator.IsAchieved(i, counts[i], t.Value))
            {
                _achCells[i].Text = i == 4 ? "✓ 未超上限" : "✓ 达标";
                _achCells[i].Foreground = OkBrush;
            }
            else
            {
                _achCells[i].Text = i == 4 ? $"超 {counts[i] - t.Value} 人" : $"差 {t.Value - counts[i]} 人";
                _achCells[i].Foreground = BadBrush;
            }
        }
        _cLineBlocks[4].Text = lines[3] >= 1m ? $"≤ {lines[3] - 1m:0.##}" : "—（低于 B 线）";

        // 封顶校验
        var st = _book.Settings;
        decimal capP = Math.Round(_sheet.FullScore * st.CapBPlus * 4m, MidpointRounding.AwayFromZero) / 4m;
        decimal capB = Math.Round(_sheet.FullScore * st.CapB * 4m, MidpointRounding.AwayFromZero) / 4m;
        bool okP = lines[2] <= capP, okB = lines[3] <= capB;
        _capCheck.Inlines.Clear();
        _capCheck.Inlines.Add(new System.Windows.Documents.Run("划线校验  ") { Foreground = Muted });
        _capCheck.Inlines.Add(new System.Windows.Documents.Run($"B+ {lines[2]:0.##} ≤ {capP:0.##}（满分 {_sheet.FullScore:0.##} × {st.CapBPlus * 100:0.#}%）{(okP ? " ✓" : " ✗ 超过封顶，保存时按封顶值")}") { Foreground = okP ? OkBrush : BadBrush, FontWeight = FontWeights.SemiBold });
        _capCheck.Inlines.Add(new System.Windows.Documents.Run("   ·   ") { Foreground = Muted });
        _capCheck.Inlines.Add(new System.Windows.Documents.Run($"B {lines[3]:0.##} ≤ {capB:0.##}（满分 {_sheet.FullScore:0.##} × {st.CapB * 100:0.#}%）{(okB ? " ✓" : " ✗ 超过封顶，保存时按封顶值")}") { Foreground = okB ? OkBrush : BadBrush, FontWeight = FontWeights.SemiBold });
        _capCheck.Inlines.Add(new System.Windows.Documents.Run("   · 封顶：B+ 不超过满分 75%、B 不超过满分 60%") { Foreground = Muted });

        // 预览条
        int guard = crit.Count(c => c.Group == "守线");
        int rush = crit.Count - guard;
        _previewTitle.Text = $"保存后立即重算 · 临界生共 {crit.Count} 人（临界幅度 {margin:0.##} 分，以当前 5 条等级线为界；冲级 {rush} · 守线 {guard}）";
        _previewTitle.Foreground = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
        var groups = crit.GroupBy(c => c.Group).OrderBy(g => g.Key == "守线" ? 99 : GradeConst.BandOrder.Reverse().ToList().FindIndex(x => g.Key.Contains(x)))
            .Select(g => $"{g.Key} 临界 {g.Count()} 人")
            .ToList();
        _previewDetail.Text = groups.Count == 0 ? "按当前线没有临界生（临界幅度为 0 或没有学生落在线上下 d 分内）。" : string.Join(" · ", groups);
        _previewRule.Text = $"线 下 d 分内（含线上）→ 冲上一级；刚过线 d 分内 → 守线预警；只按等级分线推算，不引入额外「目标分」。";
        _previewRule.Visibility = Visibility.Visible;

        // 预设说明
        var st2 = _book.Settings;
        var actual = _sheet.Rows.Count(r => r.Status == GradeConst.StatusOk && (r.Score > 0 || (r.Score == 0 && st2.CountZeroAsAttended)));
        var presetCounts = GradeCalculator.TargetCounts(actual, st2.CoverAnchors);
        _presetText.Text = $"{actual} 人 × {string.Join(" / ", st2.CoverAnchors.Take(5).Select(a => a.ToString("0.##", CultureInfo.InvariantCulture)))}% → "
                         + $"≥线 {string.Join(" / ", presetCounts.Take(4).Select(x => x.ToString()))} 人，C ≤{presetCounts[4]} 人（A+～B 为累计口径，含上一档）· 表格导入请用成绩中心「导入起点目标…」";
    }

    void SetPreviewError(string err)
    {
        for (int i = 0; i < 5; i++)
        {
            _countCells[i].Text = "—";
            _achCells[i].Text = "—";
            _achCells[i].Foreground = Muted;
        }
        _previewTitle.Text = "输入有误：" + err;
        _previewTitle.Foreground = BadBrush;
        _previewDetail.Text = "";
        _previewRule.Visibility = Visibility.Collapsed;
        _capCheck.Inlines.Clear();
        _capCheck.Inlines.Add(new System.Windows.Documents.Run("划线校验：输入有误，暂不能校验。") { Foreground = Muted });
    }

    void ApplyPresetTargets()
    {
        if (_sheet == null) return;
        var st = _book.Settings;
        int actual = _sheet.Rows.Count(r => r.Status == GradeConst.StatusOk && (r.Score > 0 || (r.Score == 0 && st.CountZeroAsAttended)));
        var counts = GradeCalculator.TargetCounts(actual, st.CoverAnchors);
        for (int i = 0; i < 5; i++) _targetBoxes[i].Text = counts[i].ToString();
        UpdatePreview();
    }

    void SaveAndClose()
    {
        if (_sheet == null) return;
        if (!TryRead(out var lines, out var targets, out var margin, out var err))
        {
            MessageBox.Show(this, err, "等级分与目标", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var warnings = GradeCalculator.SetManualBands(_book, _sheet, lines, targets, margin, out var bandsChanged, out var targetsChanged, out var error);
        if (error.Length > 0)
        {
            MessageBox.Show(this, error, "等级分与目标", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_chkMarginDefault.IsChecked == true) _book.Settings.CriticalMargin = margin;
        Saved = true;
        if (warnings.Count > 0)
            MessageBox.Show(this, string.Join("\n", warnings) + "\n\n已按封顶值保存并重算临界生。", "等级分与目标（封顶校验）", MessageBoxButton.OK, MessageBoxImage.Information);
        Close();
    }
}
