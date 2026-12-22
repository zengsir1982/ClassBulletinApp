using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using Border = System.Windows.Controls.Border;
using CheckBox = System.Windows.Controls.CheckBox;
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
/// 花名册匹配校对（v1.2）：导入成绩表后默认自动匹配，匹配错了可部分 / 全部人工修改。
/// <para>列出每条学生记录（考次级）当前绑定的花名册条目，标出「可疑误合并 / 未关联 / 新建」待确认项；</para>
/// <para>支持：把所选记录合并到指定花名册条目、从花名册拆出独立、批量合并。本窗口只改内存，由调用方 SaveBook 落盘。</para>
/// </summary>
public class GradeMatchReviewWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x15, 0x80, 0x3D));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));
    static readonly SolidColorBrush WarnBrush = new(Color.FromRgb(0xB4, 0x53, 0x09));

    readonly GradeBook _book;
    readonly Action _save;
    readonly Action? _after;
    readonly ComboBox _kindFilter = new() { Width = 150 };
    readonly TextBox _search = new() { Width = 190, Height = 28, VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "按姓名 / 考号 / 班级 / 考次 / 说明查找，输入即过滤" };
    GradeRoster.MatchReview? _reviewCache; // v1.4：切换筛选 / 输入查找不重复全量 Review
    readonly ComboBox _target = new() { Width = 220 };
    readonly TextBox _targetSearch = new() { Width = 160, Height = 26, VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "在目标名单里按姓名 / 班级 / 考号查找，输入即过滤" };
    readonly DataGrid _grid = new()
    {
        IsReadOnly = true, AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Extended,
        HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        RowHeight = 28, FontSize = 12.5,
        AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC))
    };
    readonly TextBlock _status = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly CheckBox _chkOnlyName = new() { Content = "只看待确认", IsChecked = true, FontSize = 12, Margin = new Thickness(0, 0, 12, 0),
        ToolTip = "勾选时只看可疑 / 未关联 / 孤立，优先于左侧筛选下拉；取消后按下拉筛选" };

    public bool Changed { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    static Button Btn(string t, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = t, Padding = new Thickness(12, 5, 12, 5), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0),
            Background = primary ? Primary : Brushes.White, Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    public GradeMatchReviewWindow(GradeBook book, Action save, Action? after = null)
    {
        _book = book; _save = save; _after = after;
        Title = "花名册匹配校对";
        Width = 980; Height = 640; MinWidth = 780; MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        var root = new StackPanel();
        root.Children.Add(Lbl("花名册匹配校对", 19, true));
        var tip = Lbl("导入成绩表时默认自动匹配（StableId / 升学键=班号+姓名）。匹配错了可以在这里部分或全部改：选中记录「合并到」某人、或「拆出独立」。改完全自动落到成长轨迹与辅导备注。", 12, false, Muted);
        tip.Margin = new Thickness(0, 2, 0, 10);
        root.Children.Add(tip);

        // 筛选条
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(Lbl("筛选", 12, false, Muted));
        foreach (var k in new[] { "待确认（默认）", "可疑误合并", "未关联", "孤立条目", "自动匹配", "全部" })
            _kindFilter.Items.Add(k);
        _kindFilter.SelectedIndex = 0;
        _kindFilter.SelectionChanged += (_, _) => Refresh();
        _kindFilter.Margin = new Thickness(8, 0, 12, 0);
        bar.Children.Add(_kindFilter);
        bar.Children.Add(Btn("刷新", () => Refresh(true)));
        _chkOnlyName.Checked += (_, _) => Refresh();
        _chkOnlyName.Unchecked += (_, _) => Refresh();
        bar.Children.Add(_chkOnlyName);
        bar.Children.Add(Lbl("查找", 12, false, Muted));
        _search.Margin = new Thickness(6, 0, 0, 0);
        _search.TextChanged += (_, _) => Refresh();
        bar.Children.Add(_search);
        root.Children.Add(bar);

        // 表格
        _grid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new System.Windows.Data.Binding("KindText"), Width = 90 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "考次", Binding = new System.Windows.Data.Binding("ExamTitle"), Width = 140 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "班级", Binding = new System.Windows.Data.Binding("ClassKey"), SortMemberPath = "ClassSortKey", Width = 110 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "姓名", Binding = new System.Windows.Data.Binding("Name"), Width = 80 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "考号", Binding = new System.Windows.Data.Binding("ExamNo"), Width = 100 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "当前绑定", Binding = new System.Windows.Data.Binding("RosterClass"), Width = 110 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "说明", Binding = new System.Windows.Data.Binding("Reason"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _grid.Height = 330;
        root.Children.Add(_grid);

        // 操作条
        var act = new Border
        {
            Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 10, 0, 6)
        };
        var ap = new StackPanel();
        ap.Children.Add(Lbl("人工修正（先在上面选中一条或多条记录）", 13, true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 6) };
        row.Children.Add(Lbl("目标花名册", 12, false, Muted));
        _target.Margin = new Thickness(6, 0, 8, 0);
        row.Children.Add(_target);
        _targetSearch.Margin = new Thickness(0, 0, 12, 0);
        _targetSearch.TextChanged += (_, _) => RefreshTargets();
        row.Children.Add(_targetSearch);
        row.Children.Add(Btn("合并所选到目标", DoMergeTo, primary: true));
        row.Children.Add(Btn("拆出独立", DoSplitOut));
        row.Children.Add(Btn("撤销误合并（并回同一个人）", DoMergeRoster));
        ap.Children.Add(row);
        var tip2 = Lbl("合并：把选中的成绩记录都算作「目标」这个人（解决一人被拆成多条）。拆出：从当前绑定里分出来单独算一个人（解决同名误合并）。目标花名册下拉里是全部在册学生，选错了就先别点。", 11.5, false, Muted);
        tip2.Margin = new Thickness(0, 0, 0, 4);
        ap.Children.Add(tip2);
        act.Child = ap;
        root.Children.Add(act);

        root.Children.Add(_status);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };

        RefreshTargets();
        Refresh(true);
    }

    void RefreshTargets()
    {
        string q = _targetSearch.Text.Trim();
        string prev = SelectedTargetStableId();
        _target.Items.Clear();
        _target.Items.Add("（选目标：在册学生）");
        foreach (var r in _book.Roster
            .Where(r => q.Length == 0
                || (r.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.ClassKey ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (r.ExamNo ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.ClassKey, ScheduleCore.Grades.GradeConst.ClassComparer).ThenBy(r => r.Name, StringComparer.Ordinal))
            _target.Items.Add(new ComboBoxItem { Content = $"{r.Name} · {r.ClassKey} · {r.ExamNo}", Tag = r.StableId });
        // 过滤后尽量保留原选中项（仍在列表里），否则回到提示行
        int idx = 0;
        if (prev.Length > 0)
            for (int i = 1; i < _target.Items.Count; i++)
                if (_target.Items[i] is ComboBoxItem it && string.Equals(it.Tag?.ToString(), prev, StringComparison.Ordinal)) { idx = i; break; }
        _target.SelectedIndex = idx;
    }

    string SelectedTargetStableId()
        => _target.SelectedItem is ComboBoxItem item ? item.Tag?.ToString() ?? "" : "";

    void Refresh(bool rebuild = false)
    {
        // v1.4 性能：Review 是全量扫描，只在打开 / 数据改动 / 点「刷新」时做；筛选与查找直接复用结果
        if (rebuild || _reviewCache == null) _reviewCache = GradeRoster.Review(_book);
        var rv = _reviewCache;
        string kindFilter = _kindFilter.SelectedIndex switch
        {
            0 => "pending",
            1 => "suspicious",
            2 => "unlinked",
            3 => "orphan",
            4 => "linked",
            _ => "all"
        };
        bool onlyPending = _chkOnlyName.IsChecked == true;
        string q = _search.Text.Trim();
        var items = rv.Items.Where(i =>
        {
            bool kindOk = onlyPending
                ? i.Kind is "suspicious" or "unlinked" or "orphan"
                : kindFilter switch
                {
                    "pending" => i.Kind is "suspicious" or "unlinked" or "orphan",
                    "all" => true,
                    _ => i.Kind == kindFilter
                };
            return kindOk && (q.Length == 0 || Matches(i, q));
        }).Select(i => new MatchVm
        {
            KindText = i.Kind switch
            {
                "suspicious" => "可疑",
                "unlinked" => "未关联",
                "orphan" => "孤立",
                "new" => "新建",
                _ => "已匹配"
            },
            ExamTitle = i.ExamTitle, ClassKey = i.ClassKey, Name = i.Name, ExamNo = i.ExamNo,
            RosterClass = i.RosterClass, Reason = i.Reason, Stable = i
        }).OrderBy(i => i.KindText, StringComparer.Ordinal).ThenBy(i => i.ClassKey, ScheduleCore.Grades.GradeConst.ClassComparer).ToList();
        _grid.ItemsSource = items;
        _status.Foreground = (rv.Suspicious + rv.Unlinked) > 0 ? WarnBrush : OkBrush;
        _status.Text = rv.SummaryText() + $"　·　当前筛选 {items.Count} 条"
            + ((rv.Suspicious + rv.Unlinked) > 0 ? "　·　有待确认项，建议逐条看说明后修正" : "　·　全部匹配正常，无需修改");
    }

    static bool Matches(GradeRoster.MatchItem i, string q)
    {
        foreach (var s in new[] { i.Name, i.ExamNo, i.ClassKey, i.ExamTitle, i.RosterClass, i.Reason })
            if ((s ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    List<MatchVm> Selected() => _grid.SelectedItems.OfType<MatchVm>().ToList();

    void DoMergeTo()
    {
        var sel = Selected();
        if (sel.Count == 0) { _status.Foreground = BadBrush; _status.Text = "请先在表格里选中要合并的成绩记录。"; return; }
        string target = SelectedTargetStableId();
        if (target.Length == 0) { _status.Foreground = BadBrush; _status.Text = "请先在「目标花名册」里选一个人。"; return; }
        // 只能合并学生记录（有 StudentId 的），孤立条目走 MergeRoster
        var ids = sel.Where(x => x.Stable.StudentId.Length > 0).Select(x => x.Stable.StudentId).ToList();
        if (ids.Count == 0) { _status.Foreground = BadBrush; _status.Text = "选中的都是孤立花名册条目，请用「撤销误合并」把它们并到目标。"; return; }
        var targetName = _book.Roster.FirstOrDefault(r => r.StableId == target)?.Name ?? "";
        var ok = MessageBox.Show(this,
            $"确认把 {ids.Count} 条成绩记录合并到「{targetName}」？\n\n合并后这些成绩都算到这个人头上，成长轨迹与辅导备注会跟着走。选错了可以再拆出。",
            "合并到目标", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        int n = GradeRoster.RelinkStudents(_book, ids, target, out var err);
        Changed |= n > 0;
        _save();
        RefreshTargets();
        Refresh(true);
        _status.Foreground = n > 0 ? OkBrush : BadBrush;
        _status.Text = n > 0
            ? $"已把 {n} 条成绩记录合并到「{targetName}」。"
            : ("没改成：" + err);
        _after?.Invoke();
    }

    void DoSplitOut()
    {
        var sel = Selected().Where(x => x.Stable.StudentId.Length > 0).ToList();
        if (sel.Count == 0) { _status.Foreground = BadBrush; _status.Text = "请先在表格里选中要拆出的成绩记录。"; return; }
        var ok = MessageBox.Show(this,
            $"确认把 {sel.Count} 条成绩记录从当前绑定里拆出，各自独立成一个人？\n\n用于撤销「同名误合并」——这两条其实不是同一人。",
            "拆出独立", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        int n = 0;
        foreach (var x in sel)
            if (GradeRoster.SplitOut(_book, x.Stable.StudentId, out _)) n++;
        Changed |= n > 0;
        _save();
        RefreshTargets();
        Refresh(true);
        _status.Foreground = n > 0 ? OkBrush : BadBrush;
        _status.Text = n > 0 ? $"已拆出 {n} 条为独立学生。" : "没改成。";
        _after?.Invoke();
    }

    void DoMergeRoster()
    {
        var sel = Selected();
        if (sel.Count < 2) { _status.Foreground = BadBrush; _status.Text = "选中两条及以上的条目（或成绩记录），把它们并成同一人。"; return; }
        string target = SelectedTargetStableId();
        if (target.Length == 0) { _status.Foreground = BadBrush; _status.Text = "请先在「目标花名册」里选并入的目标。"; return; }
        // 收集这些记录所属的 StableId（成绩记录 → 它的 StableId；孤立条目 → 自身）
        var sids = sel.Select(x => x.Stable.StudentId.Length > 0 ? x.Stable.StableId : x.Stable.StableId)
            .Where(s => s.Length > 0 && s != target).Distinct(StringComparer.Ordinal).ToList();
        if (sids.Count == 0) { _status.Foreground = BadBrush; _status.Text = "选中的条目都已是目标，无需合并。"; return; }
        var ok = MessageBox.Show(this,
            $"确认把 {sids.Count} 条花名册条目并到目标（含其全部成绩记录）？\n\n用于「同一人被拆成多条」的撤销。",
            "并回同一人", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        int n = 0;
        foreach (var sid in sids)
            if (GradeRoster.MergeRoster(_book, sid, target, out _)) n++;
        Changed |= n > 0;
        _save();
        RefreshTargets();
        Refresh(true);
        _status.Foreground = n > 0 ? OkBrush : BadBrush;
        _status.Text = n > 0 ? $"已并回 {n} 条花名册条目。" : "没改成。";
        _after?.Invoke();
    }

    class MatchVm
    {
        public string KindText { get; set; } = "";
        public string ExamTitle { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string ClassSortKey => ScheduleCore.Grades.GradeConst.ClassSortKey(ClassKey);
        public string Name { get; set; } = "";
        public string ExamNo { get; set; } = "";
        public string RosterClass { get; set; } = "";
        public string Reason { get; set; } = "";
        public GradeRoster.MatchItem Stable { get; set; } = new();
    }
}
