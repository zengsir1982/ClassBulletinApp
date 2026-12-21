using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using FontFamily = System.Windows.Media.FontFamily;
using Thickness = System.Windows.Thickness;
using Brushes = System.Windows.Media.Brushes;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 导入等级分数线（v1.2f · T7）：
/// <para>把《等级分数线》表（年级 | 等级 | 总分A | 总分B | 总分 | 各科）绑到一场考试：</para>
/// <para>· 各学科等级线 → 写入该科每份成绩单（A+ / A / B+ / B，C 档按 ≤B 处理，保留原目标人数）；</para>
/// <para>· 总分A / 总分B / 总分 → 写入考次的「合成总分等级线」（明细里每条总分显示等级）。</para>
/// 先预览再确认；本窗口只读不写盘，由调用方调 GradeImporter.ImportBands + SaveBook。
/// </summary>
public class GradeBandImportWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush Warn = new(Color.FromRgb(0xB4, 0x53, 0x09));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));
    static readonly SolidColorBrush SoftBg = new(Color.FromRgb(0xF1, 0xF5, 0xF9));

    readonly GradeBook _book;
    readonly BandTableInfo _table;
    readonly ComboBox _examBox = new() { MinWidth = 380, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 0) };
    readonly TextBlock _gradeWarn = new() { FontSize = 12, Foreground = Warn, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock _status = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    readonly List<GradeExam> _exams;

    /// <summary>用户点了「确认导入」为 true。</summary>
    public bool Confirmed { get; private set; }
    /// <summary>确认时选中的考次 Id。</summary>
    public string SelectedExamId { get; private set; } = "";

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    static Button Btn(string t, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = t, Padding = new Thickness(14, 6, 14, 6), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0),
            Background = primary ? Primary : Brushes.White, Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    static string LineText(string name, decimal[] v)
        => $"{name}：A+ ≥ {v[0]:0.##} · A ≥ {v[1]:0.##} · B+ ≥ {v[2]:0.##} · B ≥ {v[3]:0.##}";

    public GradeBandImportWindow(GradeBook book, BandTableInfo table, string currentExamId, string fileName)
    {
        _book = book;
        _table = table;
        Title = "导入等级分数线";
        Width = 640; Height = 620; MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        _exams = book.Exams
            .OrderByDescending(e => e.Date)
            .ThenBy(e => e.Title, StringComparer.Ordinal)
            .ToList();

        var root = new StackPanel();
        root.Children.Add(Lbl("导入等级分数线", 18, true));
        var tip = Lbl("把《等级分数线》表绑到一场考试：各学科等级线写入该科每份成绩单（A+ / A / B+ / B，C 档按 ≤B 处理，保留原目标人数）；" +
                      "总分A / 总分B / 总分 写入该场考试的合成总分等级线（明细里每条总分显示等级）。", 12, false, Muted);
        tip.Margin = new Thickness(0, 2, 0, 10);
        root.Children.Add(tip);

        // 文件 + 表内年级
        var infoRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        infoRow.Children.Add(Lbl("文件：" + fileName, 12.5, true));
        if (_table.Grade.Length > 0)
        {
            var g = Lbl("　表内年级：" + _table.Grade, 12.5, true, Primary);
            infoRow.Children.Add(g);
        }
        root.Children.Add(infoRow);

        // 绑定考次
        var examRow = new StackPanel { Orientation = Orientation.Horizontal };
        examRow.Children.Add(Lbl("绑定到考次", 12.5, true));
        var examLabels = _exams.Select(e => string.IsNullOrWhiteSpace(e.Date) ? e.Title : $"{e.Title}（{e.Date}）").ToList();
        _examBox.ItemsSource = examLabels;
        examRow.Children.Add(new Border { Margin = new Thickness(10, 0, 0, 0), Child = _examBox });
        root.Children.Add(examRow);
        root.Children.Add(_gradeWarn);

        // 默认考次：优先表内年级能对上的（标题 / 成绩单班级含该年级）→ 当前考次 → 第一场
        int defIdx = -1;
        if (_table.Grade.Length > 0)
            defIdx = _exams.FindIndex(e => e.Title.Contains(_table.Grade, StringComparison.Ordinal));
        if (defIdx < 0 && currentExamId.Length > 0)
            defIdx = _exams.FindIndex(e => e.Id == currentExamId);
        if (defIdx < 0 && _exams.Count > 0) defIdx = 0;
        if (defIdx >= 0) _examBox.SelectedIndex = defIdx;

        _examBox.SelectionChanged += (_, _) => UpdateGradeWarn();
        UpdateGradeWarn();

        // 预览：总分线 + 各科线
        root.Children.Add(Lbl("将要写入的等级线（预览）", 12.5, true, Ink).WithMargin(0, 14, 0, 6));
        var preview = new StackPanel();
        int nExamSheets = 0;
        var exam = SelectedExam();
        if (exam != null) nExamSheets = book.Sheets.Count(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject);

        foreach (var key in new[] { "总分A", "总分B", "总分" })
        {
            if (!_table.Lines.TryGetValue(key, out var v)) continue;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            row.Children.Add(Lbl(LineText(key, v), 12, false, Ink));
            row.Children.Add(Lbl("　→ 合成总分等级线", 11.5, false, Primary));
            preview.Children.Add(row);
        }
        foreach (var kv in _table.Lines.Where(x => !BandTableInfo.IsTotalKey(x.Key)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            int cnt = exam == null ? 0 : book.Sheets.Count(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.Subject == kv.Key);
            row.Children.Add(Lbl(LineText(kv.Key, kv.Value), 12, false, cnt > 0 ? Ink : Muted));
            row.Children.Add(Lbl(cnt > 0 ? $"　→ 本场 {cnt} 份成绩单生效" : "　→ 本场没有该科成绩单，将跳过", 11.5, false, cnt > 0 ? Primary : Muted));
            preview.Children.Add(row);
        }
        if (_table.Avg.Count > 0)
        {
            var avgBits = _table.Lines.Keys.Where(k => _table.Avg.ContainsKey(k))
                .Select(k => $"{k} {_table.Avg[k]:0.##}").ToList();
            if (avgBits.Count > 0)
                preview.Children.Add(Lbl("表内平均分（仅对照）：" + string.Join(" · ", avgBits), 11.5, false, Muted).WithMargin(0, 4, 0, 0));
        }
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 260,
            Content = new Border { Background = SoftBg, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Child = preview }
        };
        root.Children.Add(scroll);

        if (_exams.Count == 0)
            root.Children.Add(Lbl("还没有任何考次：请先「导入成绩表…」或「＋ 新建考试」，再来导入等级分数线。", 12.5, false, BadBrush).WithMargin(0, 8, 0, 0));

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        bar.Children.Add(Btn("确认导入", Confirm, primary: true));
        bar.Children.Add(Btn("取消", () => { Confirmed = false; Close(); }));
        root.Children.Add(bar);
        root.Children.Add(_status);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
    }

    GradeExam? SelectedExam()
    {
        int i = _examBox.SelectedIndex;
        return i >= 0 && i < _exams.Count ? _exams[i] : null;
    }

    void UpdateGradeWarn()
    {
        var exam = SelectedExam();
        if (exam == null) { _gradeWarn.Text = ""; return; }
        if (_table.Grade.Length > 0 && !exam.Title.Contains(_table.Grade, StringComparison.Ordinal))
            _gradeWarn.Text = $"⚠ 表内年级是「{_table.Grade}」，所选考次标题里没有这个年级 —— 可能不是同一场考试，请确认绑对（仍可继续导入）。";
        else _gradeWarn.Text = "";
    }

    void Confirm()
    {
        var exam = SelectedExam();
        if (exam == null)
        {
            _status.Foreground = BadBrush;
            _status.Text = "请先选一场要绑定的考次。";
            return;
        }
        SelectedExamId = exam.Id;
        Confirmed = true;
        Close();
    }
}

internal static class BandWindowExt
{
    public static TextBlock WithMargin(this TextBlock tb, double l, double t, double r, double b)
    {
        tb.Margin = new Thickness(l, t, r, b);
        return tb;
    }
}
