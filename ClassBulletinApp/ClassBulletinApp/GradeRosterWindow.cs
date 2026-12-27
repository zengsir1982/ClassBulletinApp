using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using ScheduleCore.Seat;
using Border = System.Windows.Controls.Border;
using ComboBox = System.Windows.Controls.ComboBox;
using DataGrid = System.Windows.Controls.DataGrid;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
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
/// 任教班级花名册（v1.0）：一个学生跨年级 / 跨考次只有一条，StableId = 入学届 + 姓名 + 考号。
/// 支持：重建花名册、按班筛选、升学（七年级22班 → 八年级22班，StableId 不变）、查看历次班级归属。
/// 本窗口只改内存里的花名册；由调用方 SaveBook 落盘。
/// </summary>
public class GradeRosterWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x15, 0x80, 0x3D));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));

    readonly GradeBook _book;
    readonly Action _save;
    readonly ComboBox _classFilter = new() { Width = 170 };
    readonly TextBox _search = new() { Width = 190, Height = 28, VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "按姓名 / 考号 / 班级 / 入学届查找，输入即过滤（与班级筛选叠加）" };
    bool _suppressDetail;
    public bool Changed { get; private set; }
    readonly DataGrid _grid = new() { IsReadOnly = true, AutoGenerateColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowHeight = 28, FontSize = 12.5,
        AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)) };
    readonly ComboBox _fromClass = new() { Width = 160 };
    readonly ComboBox _toClass = new() { Width = 160 };
    readonly TextBlock _status = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _detail = new() { FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    static Button Btn(string t, Action onClick, bool primary = false)
    {
        var b = new Button { Content = t, Padding = new Thickness(12, 5, 12, 5), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0),
            Background = primary ? Primary : Brushes.White, Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(1) };
        b.Click += (_, _) => onClick();
        return b;
    }

    public GradeRosterWindow(GradeBook book, Action save)
    {
        _book = book; _save = save;
        Title = "任教班级花名册";
        Width = 840; Height = 660; MinWidth = 700; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        var root = new StackPanel();
        root.Children.Add(Lbl("任教班级花名册", 19, true));
        var tip = Lbl("一名学生跨年级 / 跨考次只有一条（StableId = 入学届 + 姓名 + 考号），七年级升八年级后成长轨迹与辅导备注不断线。", 12, false, Muted);
        tip.Margin = new Thickness(0, 3, 0, 10);
        root.Children.Add(tip);

        // 工具条
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(Btn("重建花名册", Rebuild));
        bar.Children.Add(Btn("匹配校对…", OpenMatchReview));
        bar.Children.Add(Btn("离校清理…", OpenLeftBehind));
        bar.Children.Add(Btn("导出名单文件 (.cbroster)", ExportRosterFile, primary: true));
        bar.Children.Add(Lbl("筛选班级", 12, false, Muted));
        _classFilter.Items.Add("（全部）");
        // 下拉：当前班级 + 曾就读班级（升学后旧年级班级也要能查到，否则会出现「七年级22班没了」的错觉）
        // v1.4 性能：原来对每个班都全量扫一遍花名册（班级数 × 人数），改成一次遍历统计
        var curCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var everSet = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var r in _book.Roster)
        {
            if (r.ClassKey.Length > 0)
                curCount[r.ClassKey] = curCount.TryGetValue(r.ClassKey, out var cc) ? cc + 1 : 1;
            foreach (var p in r.Placements)
            {
                if (p.ClassKey.Length == 0 || p.ClassKey == r.ClassKey) continue;
                if (!everSet.TryGetValue(p.ClassKey, out var hs)) everSet[p.ClassKey] = hs = new HashSet<string>(StringComparer.Ordinal);
                hs.Add(r.StableId);
            }
        }
        var allClasses = curCount.Keys.Concat(everSet.Keys).Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, ScheduleCore.Grades.GradeConst.ClassComparer).ToList();
        foreach (var c in allClasses)
        {
            int cur = curCount.TryGetValue(c, out var n) ? n : 0;
            int ever = everSet.TryGetValue(c, out var hs) ? hs.Count : 0;
            string label = ever > 0 ? $"{c}（现任 {cur} · 曾读 {ever}）" : $"{c}（{cur} 人）";
            _classFilter.Items.Add(new ComboBoxItem { Content = label, Tag = c });
        }
        _classFilter.SelectedIndex = 0;
        _classFilter.SelectionChanged += (_, _) => Refresh();
        _classFilter.Margin = new Thickness(8, 0, 8, 0);
        bar.Children.Add(_classFilter);
        bar.Children.Add(Lbl("查找", 12, false, Muted));
        _search.Margin = new Thickness(6, 0, 0, 0);
        _search.TextChanged += (_, _) => Refresh();
        bar.Children.Add(_search);
        root.Children.Add(bar);

        // 表格
        _grid.Columns.Add(new DataGridTextColumn { Header = "姓名", Binding = new System.Windows.Data.Binding("Name"), Width = 90 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "考号", Binding = new System.Windows.Data.Binding("ExamNo"), Width = 110 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "入学届", Binding = new System.Windows.Data.Binding("EnrollYear"), Width = 70 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "当前年级", Binding = new System.Windows.Data.Binding("Grade"), Width = 80 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "当前班级", Binding = new System.Windows.Data.Binding("ClassKey"), SortMemberPath = "ClassSortKey", Width = 120 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "班级轨迹", Binding = new System.Windows.Data.Binding("PlacementsText"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        // 刷新 ItemsSource 会连带触发 SelectionChanged，抑制它，避免每次刷新重复做全量历史扫描
        _grid.SelectionChanged += (_, _) => { if (!_suppressDetail) ShowDetail(); };
        _grid.Height = 320;
        root.Children.Add(_grid);

        // 升学
        var promo = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 10, 0, 6) };
        var ps = new StackPanel();
        ps.Children.Add(Lbl("升学迁移（同一批学生升年级，StableId 不变）", 13, true));
        var prow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 6) };
        var classes = _book.Roster.Select(r => r.ClassKey).Where(c => c.Length > 0).Distinct().OrderBy(c => c, ScheduleCore.Grades.GradeConst.ClassComparer).ToList();
        foreach (var c in classes) { _fromClass.Items.Add(c); _toClass.Items.Add(c); }
        if (_fromClass.Items.Count > 0) _fromClass.SelectedIndex = 0;
        if (_toClass.Items.Count > 0) _toClass.SelectedIndex = 0;
        prow.Children.Add(Lbl("原班级", 12, false, Muted)); _fromClass.Margin = new Thickness(6, 0, 14, 0); prow.Children.Add(_fromClass);
        prow.Children.Add(Lbl("→ 新班级", 12, false, Muted)); _toClass.Margin = new Thickness(6, 0, 10, 0); prow.Children.Add(_toClass);
        prow.Children.Add(Btn("执行升学", DoPromote, primary: true));
        ps.Children.Add(prow);
        ps.Children.Add(Lbl("例：七年级22班 → 八年级22班。迁移后这批学生的成长轨迹会带着七年级成绩一起显示。", 11.5, false, Muted));
        promo.Child = ps;
        root.Children.Add(promo);

        root.Children.Add(_detail);
        root.Children.Add(_status);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) } };
        Refresh();
    }

    /// <summary>
    /// 导出当前筛选班级的纯身份名单文件（.cbroster，cbbroster/1）：只含 StableId / 姓名 / 考号，
    /// <b>不含任何成绩</b>；供座位表模块「导入与排座」直接读取（教师机 → 教室机 / U 盘兜底）。
    /// </summary>
    void ExportRosterFile()
    {
        string cls = "";
        if (_classFilter.SelectedItem is ComboBoxItem ci && ci.Tag is string tag) cls = tag;
        if (cls.Length == 0)
        {
            var classes = _book.Roster.Select(r => r.ClassKey).Where(c => c.Length > 0)
                .Distinct(StringComparer.Ordinal).OrderBy(c => c, ScheduleCore.Grades.GradeConst.ClassComparer).ToList();
            if (classes.Count == 1) cls = classes[0];
            else
            {
                MessageBox.Show(this, "请先在「筛选班级」里选择一个班，再导出该班名单文件。", "导出名单文件",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        var students = _book.Roster
            .Where(r => r.Active && r.ClassKey == cls && !string.IsNullOrWhiteSpace(r.StableId))
            .OrderBy(r => r.ExamNo, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => new RosterExchangeStudent { StableId = r.StableId, StudentNo = r.ExamNo, Name = r.Name })
            .ToList();
        if (students.Count == 0)
        {
            MessageBox.Show(this, $"「{cls}」在花名册里没有可导出的在读学生。", "导出名单文件",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "名单文件 (*.cbroster)|*.cbroster",
            FileName = $"名单_{cls}_{DateTime.Today:yyyyMMdd}.cbroster"
        };
        if (dlg.ShowDialog(this) != true) return;
        var f = new RosterExchangeFile
        {
            Schema = "cbbroster/1",
            ExportedAt = DateTime.Now,
            Source = "grades",
            ClassName = cls,
            Students = students
        };
        if (SeatStore.WriteRosterExchange(dlg.FileName, f))
        {
            _status.Foreground = OkBrush;
            _status.Text = $"已导出名单文件（只含身份字段、不含成绩）：{students.Count} 人 → {dlg.FileName}";
        }
        else
        {
            _status.Foreground = BadBrush;
            _status.Text = "导出名单文件失败：无法写入目标路径。";
        }
    }

    void Rebuild()
    {
        var r = GradeRoster.Rebuild(_book);
        Changed = true;
        _save();
        Refresh();
        _status.Foreground = OkBrush;
        _status.Text = $"花名册已重建：新建 {r.Created} 人 · 更新 {r.Updated} 处 · 关联学生记录 {r.LinkedStudents} 条"
            + (r.Warnings.Count > 0 ? " · " + string.Join(" ", r.Warnings) : "");
        // v1.2：重建后自动提示「多数已升级、少数滞留」的班（转学 / 离校），让老师定夺
        var left = GradeRoster.FindLeftBehind(_book);
        if (left.Count > 0)
        {
            var summary = string.Join("\n", left.Select(c => $"· {c.ClassKey}：{c.PromotedCount} 人已升到 {c.PromotedTo}，剩 {c.LeftCount} 人"));
            var go = MessageBox.Show(this,
                $"发现 {left.Count} 个班「多数已升级、少数滞留原班」（通常是转学 / 离校）：\n\n{summary}\n\n"
                + "要不要现在清理这些滞留学生？\n（只删花名册，成绩保留；不清理也不影响使用）",
                "离校提示", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (go == MessageBoxResult.Yes) OpenLeftBehind();
        }
    }

    /// <summary>匹配校对（v1.2）：默认自动匹配，错了可部分 / 全部改。</summary>
    void OpenMatchReview()
    {
        var win = new GradeMatchReviewWindow(_book, _save, Refresh) { Owner = this };
        win.ShowDialog();
        if (win.Changed)
        {
            Changed = true;
            Refresh();
            _status.Foreground = OkBrush;
            _status.Text = "匹配已修正，成长轨迹与辅导备注会跟着更新。";
        }
    }

    /// <summary>离校清理（v1.2）：多数已升级、少数滞留（转学），老师自己定保留 / 删除。</summary>
    void OpenLeftBehind()
    {
        var left = GradeRoster.FindLeftBehind(_book);
        if (left.Count == 0)
        {
            _status.Foreground = OkBrush;
            _status.Text = "没有「多数已升级、少数滞留」的班，不用清理。";
            MessageBox.Show(this, "当前没有发现「多数同学已升级、少数同学滞留原班」的情况。\n\n"
                + "这种场景一般是转学 / 离校：如七年级22班 51 人升八年级22班，剩 3 人没升。\n"
                + "等有了会在这里提示，是否清理由你决定（只删花名册，不删成绩）。",
                "离校清理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new GradeLeftBehindWindow(_book, _save, Refresh) { Owner = this };
        win.ShowDialog();
        if (win.Changed)
        {
            Changed = true;
            Refresh();
            _status.Foreground = OkBrush;
            _status.Text = "离校清理已完成（成绩保留，只是不再算在册）。";
        }
    }

    void DoPromote()
    {
        string from = _fromClass.SelectedItem?.ToString() ?? "";
        string to = _toClass.SelectedItem?.ToString() ?? "";
        int willMove = _book.Roster.Count(r => r.ClassKey == from);
        int existAtTo = _book.Roster.Count(r => r.ClassKey == to);
        string msg = $"确认把「{from}」的 {willMove} 人升到「{to}」？\n\n"
            + "· 这批学生的当前班级会改成新班级，StableId 不变，成长轨迹仍带旧年级成绩。\n";
        if (existAtTo > 0)
            msg += $"· ⚠ 目标班「{to}」已有 {existAtTo} 人，迁移后会变成 {existAtTo + willMove} 人。\n"
                 + "  若这批学生本就是升上去的同一批人（原班已不在读），才继续；否则请取消并检查班级。\n";
        msg += "\n用途：新学年同一批学生升年级用。只是想看旧年级花名册请直接筛选，不要执行升学。";
        var answer = MessageBox.Show(this, msg, "确认升学迁移", MessageBoxButton.OKCancel,
            existAtTo > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        int n = GradeRoster.Promote(_book, from, to, out var error);
        if (n == 0) { _status.Foreground = BadBrush; _status.Text = error; return; }
        Changed = true;
        _save();
        Refresh();
        _status.Foreground = OkBrush;
        _status.Text = $"已把 {n} 人从「{from}」升到「{to}」：StableId 不变，已追加班级轨迹，成长轨迹将自动带上旧年级成绩。";
    }

    void Refresh()
    {
        string filter = _classFilter.SelectedIndex > 0
            ? (_classFilter.SelectedItem is ComboBoxItem item ? item.Tag?.ToString() ?? "" : _classFilter.SelectedItem?.ToString() ?? "")
            : "";
        string q = _search.Text.Trim();
        // 筛选口径：当前班级 = 该班 → 也算；曾就读班级（Placements 含该班）→ 也算；再叠加查找关键字
        _suppressDetail = true;
        try
        {
            var list = _book.Roster.Where(r => (filter.Length == 0
                        || r.ClassKey == filter
                        || r.Placements.Any(p => p.ClassKey == filter))
                    && (q.Length == 0 || Matches(r, q)))
                .Select(r => new RosterVm
                {
                    Name = r.Name, ExamNo = r.ExamNo, EnrollYear = r.EnrollYear, Grade = r.Grade, ClassKey = r.ClassKey,
                    PlacementsText = string.Join(" → ", r.Placements.Select(p => p.ClassKey + (p.FromExamTitle.Length > 0 ? "@" + p.FromExamTitle : ""))),
                    Stable = r
                }).OrderBy(r => r.ClassKey, ScheduleCore.Grades.GradeConst.ClassComparer).ThenBy(r => r.ExamNo, StringComparer.Ordinal).ToList();
            _grid.ItemsSource = list;
            _status.Foreground = Muted;
            _status.Text = (filter.Length > 0 ? $"「{filter}」" : "")
                + (q.Length > 0 ? $" 查找「{q}」" : "")
                + $"共 {list.Count} 人（含现任 + 曾就读）";
        }
        finally { _suppressDetail = false; _detail.Text = ""; }
    }

    static bool Matches(RosterStudent r, string q)
    {
        if ((r.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((r.ExamNo ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((r.ClassKey ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((r.EnrollYear ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if ((r.Grade ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return r.Placements.Any(p => (p.ClassKey ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
            || (p.FromExamTitle ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    void ShowDetail()
    {
        if (_grid.SelectedItem is not RosterVm vm) { _detail.Text = ""; return; }
        var r = vm.Stable;
        var exams = GradeRoster.HistoryOf(_book, r.StableId);
        _detail.Text = $"{r.Name} · StableId「{r.StableId}」· 跨考次记录 {exams.Count} 条："
            + (exams.Count == 0 ? "（暂无带成绩的记录）"
               : string.Join("；", exams.Select(x => $"{x.Item1.Title} {x.Item3} {(x.Item2.Name.Length > 0 ? x.Item2.Name : "—")}")));
    }

    class RosterVm
    {
        public string Name { get; set; } = "";
        public string ExamNo { get; set; } = "";
        public string EnrollYear { get; set; } = "";
        public string Grade { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string ClassSortKey => ScheduleCore.Grades.GradeConst.ClassSortKey(ClassKey);
        public string PlacementsText { get; set; } = "";
        public RosterStudent Stable { get; set; } = new();
    }
}
