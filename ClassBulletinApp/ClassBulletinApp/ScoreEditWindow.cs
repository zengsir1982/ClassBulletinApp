using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Grades;
using Border = System.Windows.Controls.Border;
using CheckBox = System.Windows.Controls.CheckBox;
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
/// 编辑分数弹窗（v0.9 · 图 03 明细「编辑分数」）：本班本科成绩原地录入 / 粘贴一列 / 缺考勾选。
/// <para>Enter 下移 · ↑↓ 移动 · Ctrl+V 从 Excel 粘一列（多行自动铺开）· 统一校验（0–满分、最多两位小数；一条不合法整批不写）
/// → 保存时自动备份（grades.bak-1..5）→ 重算等级线 / 目标 / 临界 / 合成总分。</para>
/// </summary>
public class ScoreEditWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush WarnBg = new(Color.FromRgb(0xFE, 0xF3, 0xC7));
    static readonly SolidColorBrush WarnFg = new(Color.FromRgb(0x78, 0x35, 0x0F));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));

    class RowEdit
    {
        public string StudentId = "";
        public string ExamNo = "";
        public string Name = "";
        public TextBox Box = null!;
        public CheckBox Absent = null!;
        public TextBlock State = null!;
    }

    readonly GradeBook _book;
    readonly GradeExam _exam;
    readonly string _classKey;
    readonly string _subject;
    readonly ExamSheet _sheet;
    readonly bool _persist;
    readonly List<RowEdit> _rows = new();
    readonly TextBlock _count = new() { FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };

    public bool Saved { get; private set; }
    public int Changed { get; private set; }

    public ScoreEditWindow(GradeBook book, GradeExam exam, string classKey, string subject, bool persist)
    {
        _book = book; _exam = exam; _classKey = classKey; _subject = GradeConst.NormSubject(subject); _persist = persist;
        _sheet = book.Sheets.First(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == classKey && s.Subject == _subject);

        Title = "编辑分数";
        Width = 640; Height = 660; MinWidth = 560; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(18, 14, 18, 12);

        var root = new DockPanel();

        // ── 头部 ──
        var head = new StackPanel();
        DockPanel.SetDock(head, System.Windows.Controls.Dock.Top);
        head.Children.Add(new TextBlock { Text = "编辑分数", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Ink });
        int entered0 = _sheet.Rows.Count(r => r.Status == GradeConst.StatusOk && r.Score != null);
        int total0 = _sheet.Rows.Count;
        head.Children.Add(new TextBlock
        {
            Text = $"正在编辑：{exam.Title} · {_subject} · {classKey} · 已录 {entered0} / {total0} · 满分 {_sheet.FullScore:0.##}",
            FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 3, 0, 6)
        });
        var warn = new Border { Background = WarnBg, CornerRadius = new CornerRadius(7), Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(0, 0, 0, 8) };
        warn.Child = new TextBlock
        {
            Text = "正在编辑：保存时自动备份（grades.bak-1..5）· 校验：0–满分、最多两位小数 · Enter 下移 / ↑↓ 移动 / Ctrl+V 从 Excel 粘贴一列 · 勾「缺考」忽略分数（清空 = 未录）· 保存后自动重算等级线 / 目标 / 临界 / 合成总分",
            FontSize = 11.5, Foreground = WarnFg, TextWrapping = TextWrapping.Wrap, LineHeight = 18
        };
        head.Children.Add(warn);
        root.Children.Add(head);

        // ── 底部按钮 ──
        var foot = new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0), Margin = new Thickness(0, 8, 0, 0) };
        var footDock = new DockPanel();
        footDock.Children.Add(_count);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, System.Windows.Controls.Dock.Right);
        var cancel = new Button { Content = "取消", Width = 72, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), IsCancel = true, Cursor = Cursors.Hand };
        cancel.Click += (_, _) => Close();
        var save = new Button { Content = "保存", Width = 88, Padding = new Thickness(8, 5, 8, 5), Background = Primary, Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
        save.Click += (_, _) => OnSave();
        btns.Children.Add(cancel); btns.Children.Add(save);
        footDock.Children.Add(btns);
        foot.Child = footDock;
        DockPanel.SetDock(foot, System.Windows.Controls.Dock.Bottom);
        root.Children.Add(foot);

        // ── 名单表 ──
        var body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 2, 0, 0) };
        var list = new StackPanel();
        list.Children.Add(HeaderRow("考号", "姓名", "分数", "缺考", "状态"));

        // 本场本班名册：该科成绩行 ∪ 同场同班其他科出现的学生 ∪ 本场名册里还没出成绩的学生。
        // ★ 学生主键带考次（GradeConst.StudentId）：只能取本场前缀的名单，不能把别的考次同班学生
        //   也列进来，否则同一学生会出现 3 行（每次考试一行），保存时还会把旧考次主键写进本场成绩单。
        var ids = _sheet.Rows.Select(r => r.StudentId).ToList();
        ids.AddRange(book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == classKey)
            .SelectMany(s => s.Rows.Select(r => r.StudentId)));
        string examPrefix = exam.Id + "|";
        var roster = book.Students.Where(s => s.ClassKey == classKey && s.Id.StartsWith(examPrefix, StringComparison.Ordinal)).ToList();
        // 新建考试还没有本场名册：从本班历史名册按「考号 + 姓名」去重，克隆一份本场主键，便于逐项录入 / 粘贴
        if (roster.Count == 0 && ids.Count == 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var candidates = book.Students
                .Where(s => s.ClassKey == classKey)
                .OrderBy(s => string.IsNullOrWhiteSpace(s.Name) ? 1 : 0)
                .ThenBy(s => s.ExamNo, StringComparer.Ordinal)
                .ThenBy(s => s.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var s in candidates)
            {
                string key = (s.ExamNo ?? "").Trim() + "|" + (s.Name ?? "").Trim();
                if (key == "|" || !seen.Add(key)) continue;
                var ns = new GradeStudent
                {
                    Id = GradeConst.StudentId(exam.Id, classKey, s.ExamNo, s.Name),
                    ClassKey = classKey, ExamNo = s.ExamNo, Name = s.Name, Active = true
                };
                if (book.Students.All(x => x.Id != ns.Id)) { book.Students.Add(ns); roster.Add(ns); }
            }
        }
        var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
        var students = ids.Concat(roster.Select(s => s.Id)).Distinct().Where(stuMap.ContainsKey).Select(id => stuMap[id])
            .OrderBy(s => s.ExamNo, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();

        foreach (var stu in students)
        {
            var row = _sheet.Rows.FirstOrDefault(r => r.StudentId == stu.Id);
            bool absent = row?.Status == GradeConst.StatusAbsent;
            string text = row != null && row.Status == GradeConst.StatusOk && row.Score != null
                ? row.Score.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";
            var ed = new RowEdit { StudentId = stu.Id, ExamNo = stu.ExamNo, Name = stu.Name };
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            var no = new TextBlock { Text = GradeConst.MaskExamNo(stu.ExamNo), FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            var nm = new TextBlock { Text = stu.Name.Length > 0 ? stu.Name : "（待重导）", FontSize = 12.5, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(no, 0); Grid.SetColumn(nm, 1);
            var box = new TextBox { Width = 72, Height = 25, Text = text, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 2, 4, 2), VerticalContentAlignment = VerticalAlignment.Center };
            Grid.SetColumn(box, 2);
            var cb = new CheckBox { Content = "缺考", IsChecked = absent, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            Grid.SetColumn(cb, 3);
            var st = new TextBlock { FontSize = 11.5, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(st, 4);
            g.Children.Add(no); g.Children.Add(nm); g.Children.Add(box); g.Children.Add(cb); g.Children.Add(st);
            ed.Box = box; ed.Absent = cb; ed.State = st;
            _rows.Add(ed);

            int idx = _rows.Count - 1;
            box.Tag = idx;
            box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { FocusBox(idx + 1); e.Handled = true; }
                else if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None) { FocusBox(idx + 1); e.Handled = true; }
                else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None) { FocusBox(idx - 1); e.Handled = true; }
                else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) e.Handled = PasteColumn(idx);
            };
            box.TextChanged += (_, _) => { if (cb.IsChecked != true) UpdateState(ed); UpdateCount(); };
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) { box.Text = ""; box.IsEnabled = false; }
                else box.IsEnabled = true;
                UpdateState(ed);
                UpdateCount();
            };
            if (absent) box.IsEnabled = false;
            UpdateState(ed);
            var sep = new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)) };
            list.Children.Add(g);
            list.Children.Add(sep);
        }
        if (_rows.Count == 0)
            list.Children.Add(new TextBlock { Text = "这个班在本场还没有学生名册：先导入一次成绩表（或从其他科成绩单带出学生）。", FontSize = 12.5, Foreground = Muted, Margin = new Thickness(0, 14, 0, 0) });
        body.Content = list;
        root.Children.Add(body);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
        UpdateCount();
        Loaded += (_, _) => { if (_rows.Count > 0) { _rows[0].Box.Focus(); _rows[0].Box.SelectAll(); } };
    }

    Grid HeaderRow(string c1, string c2, string c3, string c4, string c5)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        string[] hs = { c1, c2, c3, c4, c5 };
        for (int i = 0; i < hs.Length; i++)
        {
            var t = new TextBlock { Text = hs[i], FontSize = 11.5, Foreground = Muted, FontWeight = FontWeights.SemiBold };
            Grid.SetColumn(t, i); g.Children.Add(t);
        }
        return g;
    }

    void UpdateState(RowEdit ed)
    {
        bool absent = ed.Absent.IsChecked == true;
        string txt = ed.Box.Text.Trim();
        if (absent) { ed.State.Text = "缺考"; ed.State.Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09)); return; }
        if (txt.Length == 0) { ed.State.Text = "未录"; ed.State.Foreground = Muted; return; }
        if (decimal.TryParse(txt, NumberStyles.Number, CultureInfo.InvariantCulture, out var v))
        {
            if (v < 0 || v > _sheet.FullScore) { ed.State.Text = $"超出 0–{_sheet.FullScore:0.##}"; ed.State.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)); return; }
            if (decimal.Round(v, 2) != v) { ed.State.Text = "最多两位小数"; ed.State.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)); return; }
            ed.State.Text = "正常"; ed.State.Foreground = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
        }
        else { ed.State.Text = "不是数字"; ed.State.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)); }
    }

    void UpdateCount()
    {
        int entered = _rows.Count(r => r.Absent.IsChecked != true && r.Box.Text.Trim().Length > 0);
        int absent = _rows.Count(r => r.Absent.IsChecked == true);
        _count.Text = $"已录 {entered} / {_rows.Count} 人 · 缺考 {absent} 人";
    }

    void FocusBox(int idx)
    {
        if (idx < 0 || idx >= _rows.Count) return;
        _rows[idx].Box.Focus(); _rows[idx].Box.SelectAll();
    }

    /// <summary>从 Excel 粘贴一列：多行 → 从当前行往下铺；单值 / 无换行 → 交给 TextBox 默认粘贴。返回是否已处理。</summary>
    bool PasteColumn(int startIdx)
    {
        string text = "";
        try { if (System.Windows.Clipboard.ContainsText()) text = System.Windows.Clipboard.GetText() ?? ""; } catch { return false; }
        if (text.Length == 0) return false;
        if (!text.Contains('\n') && !text.Contains('\r') && !text.Contains('\t')) return false;
        var cells = Regex.Split(text.TrimEnd('\r', '\n'), "\r\n|\n|\r|\t").Select(x => x.Trim()).ToList();
        // 单行多列（横向）时只取第一列？成绩单粘贴一般是一列：多行；若单行含 tab 取首个值放进当前格更符合直觉
        if (cells.Count == 1) { cells = new List<string> { cells[0] }; }
        for (int i = 0; i < cells.Count && startIdx + i < _rows.Count; i++)
        {
            var ed = _rows[startIdx + i];
            string cell = cells[i];
            if (cell == "缺考") { ed.Absent.IsChecked = true; ed.Box.IsEnabled = false; ed.Box.Text = ""; continue; }
            if (cell == "未录" || cell == "—" || cell == "-") { ed.Absent.IsChecked = false; ed.Box.IsEnabled = true; ed.Box.Text = ""; continue; }
            ed.Absent.IsChecked = false; ed.Box.IsEnabled = true;
            ed.Box.Text = cell;
        }
        UpdateCount();
        FocusBox(Math.Min(startIdx + cells.Count, _rows.Count - 1));
        return true;
    }

    void OnSave()
    {
        if (_rows.Count == 0) { Close(); return; }
        var items = new List<(string StudentId, decimal? Score, bool Absent)>();
        for (int i = 0; i < _rows.Count; i++)
        {
            var ed = _rows[i];
            bool absent = ed.Absent.IsChecked == true;
            string txt = ed.Box.Text.Trim();
            if (absent) { items.Add((ed.StudentId, null, true)); continue; }
            if (txt.Length == 0) { items.Add((ed.StudentId, null, false)); continue; }
            if (!decimal.TryParse(txt, NumberStyles.Number, CultureInfo.InvariantCulture, out var v))
            {
                MessageBox.Show(this, $"第 {i + 1} 行（{ed.Name}）的分数不是数字：「{txt}」。\n修正后再保存（本次不会写入任何一行）。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Warning);
                FocusBox(i); return;
            }
            if (!GradeEditor.Validate(v, false, _sheet.FullScore, out var verr))
            {
                MessageBox.Show(this, $"第 {i + 1} 行（{ed.Name}）：{verr}\n修正后再保存（本次不会写入任何一行）。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Warning);
                FocusBox(i); return;
            }
            items.Add((ed.StudentId, v, false));
        }

        if (!GradeEditor.BatchSet(_book, _sheet, items, out var err, out int changed))
        {
            MessageBox.Show(this, "保存失败：" + err + "\n（本次不会写入任何一行）", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try { GradeEditor.AfterScoreChange(_book, _exam); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "已写回分数，但重算时出错：" + ex.Message, "编辑分数", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (_persist)
        {
            try { GradeStore.Save(_book); }
            catch (Exception ex) { MessageBox.Show(this, "分数已改在内存里，但写盘失败：" + ex.Message, "编辑分数", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        Changed = changed;
        Saved = true;
        Close();
    }
}
