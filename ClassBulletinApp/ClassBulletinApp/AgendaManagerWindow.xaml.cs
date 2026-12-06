using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 个人日程管理：把零散的自定义事项集中列出，支持新增 / 编辑 / 删除。
/// ★ 只操作 personal_agenda.json，不碰课表、待办、共享目录。
/// </summary>
public partial class AgendaManagerWindow : Window
{
    private sealed class Row
    {
        public AgendaItem Source { get; set; } = new();
        public AgendaOccurrence Occurrence { get; set; } = new();
        public string DateText { get; set; } = "";
        public string TimeText { get; set; } = "";
        public string KindName { get; set; } = "";
        public string KindColor { get; set; } = "#3B82F6";
        public string Title => Source.Title;
        public string Detail { get; set; } = "";

        /// <summary>r234 这一天的实例是否已完成（一次性看条目、周期按日期）。</summary>
        public bool Done => PersonalAgendaService.IsDone(Source, Occurrence.Date);

        /// <summary>行首圆圈底色：完成时填分类色（勾是白的），未完成透明只描边。</summary>
        public string CircleBack => Done ? KindColor : "Transparent";

        // ---- r243 周期日程合并显示 ----
        /// <summary>周期日程的母版合并行：一列代表整条系列，不再按天刷屏。</summary>
        public bool IsPeriodicGroup { get; set; }
        /// <summary>母版行展开后列出的某一天实例（缩进显示，仍可打勾 / 只改这一次）。</summary>
        public bool IsChild { get; set; }
        /// <summary>周期规则文字，占母版行的日期列，如「每周一」「每工作日」。</summary>
        public string RepeatText { get; set; } = "";
        /// <summary>展开按钮上的次数与箭头。</summary>
        public string ExpandText { get; set; } = "";
        /// <summary>子行比母版行缩进一点，视觉上挂在一起。</summary>
        public string RowMargin => IsChild ? "34,6,0,6" : "10,8,10,8";
        /// <summary>母版行不显示「整条完成」圆圈 —— 周期日程的完成按具体某一天记。</summary>
        public Visibility CircleVisibility => IsPeriodicGroup ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ExpandVisibility => IsPeriodicGroup ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>紫色规则徽标只在合并模式的母版行出现。</summary>
        public Visibility CycleBadgeVisibility => IsPeriodicGroup ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>标题旁的小「周期」标签：母版行和未合并模式的每次实例都要有。</summary>
        public bool IsPeriodicInstance { get; set; }
        public Visibility CycleTagVisibility => IsPeriodicGroup || IsPeriodicInstance
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private PersonalAgendaBoard _board = new();
    /// <summary>展开了的周期系列 Id；Reload 时据此决定要不要把实例行插在母版行后面。</summary>
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    /// <summary>诊断模式注入的内存数据（禁止写盘时不能靠 Store 读回造景）。</summary>
    private PersonalAgendaBoard? _diagBoard;

    /// <summary>合并周期日程：同一条系列只占一行，按「下一次发生」排序。取消勾选则每次各占一行、严格按时间。</summary>
    private bool MergePeriodic => ChkMerge.IsChecked == true;

    public AgendaManagerWindow()
    {
        InitializeComponent();
        CbRange.SelectedIndex = 0;
        CbRange.SelectionChanged += (_, _) => Reload();
        Reload();
        GlassChrome.Prepare(this);
    }

    private void ChkMerge_Click(object sender, RoutedEventArgs e) => Reload();

    private void Reload()
    {
        _board = _diagBoard ?? Store.LoadPersonalAgenda();
        if (PersonalAgendaService.EnsureBuiltIns(_board)) Store.SavePersonalAgenda(_board);

        string range = (CbRange.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        DateTime today = DateTime.Today;
        DateTime from, to;
        if (range == "today") { from = today; to = today; }
        else if (range == "week") { from = today; to = today.AddDays(6); }
        else
        {
            var starts = _board.Items.Where(x => PersonalAgendaService.TryStart(x, out var d)).Select(x =>
            {
                PersonalAgendaService.TryStart(x, out var d); return d.Date;
            }).ToList();
            from = starts.Count > 0 ? starts.Min() : today;
            to = starts.Count > 0 ? starts.Max() : today.AddDays(365);
            foreach (var it in _board.Items)
                if (PersonalAgendaService.TryDate(it.RepeatUntil, out var last) && last > to) to = last;
            if (to < today.AddDays(365)) to = today.AddDays(365);
            if ((to - from).TotalDays > 730) from = to.AddDays(-730);   // 周期日程最多展开两年，防止撑爆列表
        }

        var rows = new List<Row>();
        var periodicBuckets = new Dictionary<string, List<Row>>(StringComparer.Ordinal);
        int periodicCount = 0;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var occ in PersonalAgendaService.OccurrencesForDate(_board, day))
            {
                var it = occ.Item;
                bool periodic = !string.Equals(it.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);
                string classes = (it.Classes == null || it.Classes.Count == 0)
                    ? "未关联班级" : "关联 " + string.Join("、", it.Classes);
                var row = new Row
                {
                    Source = it,
                    Occurrence = occ,
                    DateText = day.ToString("M 月 d 日"),
                    TimeText = PersonalAgendaService.TimeText(occ)
                               + (occ.Continuation ? " · 持续中" : ""),
                    KindName = PersonalAgendaService.NameOf(_board, it.Kind),
                    KindColor = PersonalAgendaService.ColorOf(_board, it.Kind),
                    Detail = classes + (periodic ? " · 周期" : "")
                             + (string.IsNullOrWhiteSpace(it.Note) ? "" : " · " + it.Note)
                };
                if (!periodic) { rows.Add(row); continue; }

                // 周期日程按母版 Id 归并：一年 52 次只在内存里展开，列表上先只占一行
                if (!periodicBuckets.TryGetValue(it.Id, out var bucket))
                {
                    bucket = new List<Row>();
                    periodicBuckets[it.Id] = bucket;
                    periodicCount++;
                }
                bucket.Add(row);
            }
        }

        var ordered = new List<Row>();

        if (!MergePeriodic)
        {
            // 不合并：每次发生各占一行，严格按时间排序 —— 顺序与日历一致，代价是周期日程占多行
            foreach (var r in rows.Concat(periodicBuckets.Values.SelectMany(b => b))
                         .OrderBy(x => x.Occurrence.Start)
                         .ThenBy(x => x.Source.Title, StringComparer.Ordinal))
            {
                r.IsPeriodicInstance = r.Source.Repeat != AgendaRepeat.None;
                ordered.Add(r);
            }
        }
        else
        {
            // 合并：整条系列只占一行，**按「下一次发生」定位并排序**，而不是按第一次出现
            var entries = new List<(DateTime Anchor, int Tie, Row Master, List<Row>? Children)>();
            int tie = 0;
            foreach (var r in rows) entries.Add((r.Occurrence.Start, tie++, r, null));

            foreach (var bucket in periodicBuckets.Values)
            {
                var asc = bucket.OrderBy(x => x.Occurrence.Start).ToList();
                // 锚点 = 今天及以后最近的一次；全都过期就取最后一次，避免整条系列排到列表最前面
                var anchorRow = asc.FirstOrDefault(x => x.Occurrence.Start.Date >= today) ?? asc[^1];
                bool future = anchorRow.Occurrence.Start.Date >= today;
                bool open = _expanded.Contains(asc[0].Source.Id);
                entries.Add((anchorRow.Occurrence.Start, tie++, new Row
                {
                    Source = asc[0].Source,
                    Occurrence = anchorRow.Occurrence,
                    DateText = (future ? "下次 " : "最近 ") + anchorRow.Occurrence.Start.ToString("M 月 d 日"),
                    TimeText = PersonalAgendaService.TimeText(anchorRow.Occurrence),
                    KindName = asc[0].KindName,
                    KindColor = asc[0].KindColor,
                    Detail = asc[0].Detail,
                    IsPeriodicGroup = true,
                    RepeatText = RepeatText(asc[0].Source),
                    ExpandText = (open ? "▾ 收起" : "▸ 展开") + " " + asc.Count + " 次"
                }, open ? asc : null));
            }

            foreach (var e in entries.OrderBy(x => x.Anchor).ThenBy(x => x.Tie))
            {
                ordered.Add(e.Master);
                if (e.Children == null) continue;
                foreach (var child in e.Children)
                {
                    child.IsChild = true;
                    ordered.Add(child);
                }
            }
        }

        AgendaList.ItemsSource = ordered;
        TxtCount.Text = "共 " + ordered.Count + " 行"
            + (MergePeriodic && periodicCount > 0 ? "（" + periodicCount + " 条周期已合并）" : "");
        TxtEmpty.Visibility = ordered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaList.Visibility = ordered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>周期规则的人话说明，占母版行的日期列，并作为「周期」徽标的内容。</summary>
    internal static string RepeatText(AgendaItem it)
    {
        string rule = (it.Repeat ?? "").Trim().ToLowerInvariant();
        if (rule == AgendaRepeat.Daily) return "每天";
        if (rule == AgendaRepeat.Weekdays) return "每工作日";
        if (rule == AgendaRepeat.Monthly) return "每月这天";
        if (rule == AgendaRepeat.Weekly)
        {
            string[] cn = { "一", "二", "三", "四", "五", "六", "日" };
            string days = string.Join("、", (it.RepeatWeekdays ?? "")
                .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => int.TryParse(x.Trim(), out int n) && n >= 1 && n <= 7
                    ? "周" + cn[n - 1] : "周" + x.Trim()));
            return "每周 " + (days.Length > 0 ? days : "—");
        }
        if (rule == AgendaRepeat.Custom)
        {
            int n = it.RepeatInterval > 0 ? it.RepeatInterval : 1;
            return "每隔 " + n + (string.Equals(it.RepeatUnit, "week", StringComparison.OrdinalIgnoreCase)
                ? " 周" : " 天");
        }
        return "周期";
    }

    /// <summary>点母版行的「展开 N 次」：只改本机展开状态，不写盘、不改日程数据。</summary>
    private void ToggleExpand(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!_expanded.Add(id)) _expanded.Remove(id);
        Reload();
    }

    private Row? SelectedRow => AgendaList.SelectedItem as Row;

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Row row)
            ToggleExpand(row.Source.Id);
    }

    // ---- 诊断钩子 ----
    /// <summary>注入内存日程板（诊断模式禁止写盘，不能靠 Store 读回造的数据）。</summary>
    internal void DiagSetBoard(PersonalAgendaBoard b) { _diagBoard = b; Reload(); }
    internal IReadOnlyList<object> DiagRows => (AgendaList.ItemsSource as System.Collections.IEnumerable)?
        .Cast<object>().ToList() ?? new List<object>();
    internal int DiagPeriodicGroupCount => DiagRows.Count(x => x is Row r && r.IsPeriodicGroup);
    internal int DiagChildCount => DiagRows.Count(x => x is Row r && r.IsChild);
    internal string DiagFirstGroupBadge => DiagRows.OfType<Row>().FirstOrDefault(r => r.IsPeriodicGroup)?.RepeatText ?? "";
    internal string DiagFirstGroupExpand => DiagRows.OfType<Row>().FirstOrDefault(r => r.IsPeriodicGroup)?.ExpandText ?? "";
    internal bool DiagFirstGroupHasCircle => DiagRows.OfType<Row>()
        .FirstOrDefault(r => r.IsPeriodicGroup)?.CircleVisibility != Visibility.Collapsed;
    internal bool DiagMergeChecked => MergePeriodic;
    internal void DiagSetMerge(bool on) { ChkMerge.IsChecked = on; Reload(); }
    internal IReadOnlyList<string> DiagRowDates => DiagRows.OfType<Row>()
        .Select(r => r.DateText + "|" + r.Title).ToList();
    internal IReadOnlyList<string> DiagRowStarts => DiagRows.OfType<Row>()
        .Where(r => r.IsPeriodicGroup).Select(r => r.DateText).ToList();
    internal void DiagToggleFirstGroup()
    {
        var g = DiagRows.OfType<Row>().FirstOrDefault(r => r.IsPeriodicGroup);
        if (g != null) ToggleExpand(g.Source.Id);
    }
    /// <summary>窄窗验收：按钮排自然宽度 + 窗口宽度。窗口未 Show 时先自己 Measure 一次。</summary>
    internal (double BarWidth, double WindowWidth) DiagButtonBarBounds()
    {
        ButtonBar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return (ButtonBar.DesiredSize.Width, Width > 0 ? Width : MinWidth);
    }
    internal string DiagHintText => ButtonBar.Parent is Grid g
        ? (g.Children.OfType<TextBlock>().Skip(1).FirstOrDefault()?.Text ?? "") : "";

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AgendaEditWindow { Owner = this };
        if (dlg.ShowDialog() == true) Reload();
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e) => EditSelected();

    private void AgendaList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 点在完成圆圈上不进编辑窗（单击圆圈 = 切换完成，双击也只当单击处理过）
        if (e.OriginalSource is DependencyObject d && WithinAgendaCircle(d)) return;
        EditSelected();
    }

    private static bool WithinAgendaCircle(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is System.Windows.FrameworkElement fe && fe.Tag as string == "agenda-circle") return true;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>r234 点行首圆圈切换这一天的完成状态；双击圆圈不算（避免切过去又切回来还顺手开了编辑窗）。</summary>
    private void AgendaCircle_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        if (sender is not System.Windows.FrameworkElement fe) return;
        if (fe.DataContext is not Row row) return;
        PersonalAgendaService.ToggleDone(row.Source, row.Occurrence.Date, _board);
        Store.SavePersonalAgenda(_board);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("完成标记没存上：" + Store.LastWriteError, "个人日程",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        Reload();
    }

    private void AgendaList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Delete) DeleteSelected();
    }

    private void EditSelected()
    {
        var row = SelectedRow;
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        // 母版行 = 整条系列（不带实例日期）；展开的子行 = 那一次（保存时弹窗问范围）
        DateTime? instance = row.IsPeriodicGroup ? null : row.Occurrence.Date;
        var dlg = new AgendaEditWindow(row.Source, instance) { Owner = this };
        if (dlg.ShowDialog() == true) Reload();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        var row = SelectedRow;
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        // 母版行 = 整条系列直接删（不弹范围）；展开的子行 = 周期实例，弹窗问是这次还是整条
        bool periodic = !row.IsPeriodicGroup
                        && !string.Equals(row.Source.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);
        MessageBoxResult scope = periodic
            ? MessageBox.Show("「" + row.Source.Title + "」是周期日程。这次删除应用到哪里？\n\n"
                + "是（默认）= 仅这一次：其他周 / 天照常\n"
                + "否 = 整条系列：所有实例都不再出现\n"
                + "取消 = 不删",
                "个人日程", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes)
            : MessageBox.Show("确定删除「" + row.Source.Title + "」？\n只删本机这条日程，不影响课表。",
                "个人日程", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (scope == MessageBoxResult.Cancel) return;

        if (periodic && scope == MessageBoxResult.Yes)
        {
            string key = row.Occurrence.Date.ToString("yyyy-MM-dd");
            row.Source.ExcludedDates ??= new List<string>();
            if (!row.Source.ExcludedDates.Contains(key)) row.Source.ExcludedDates.Add(key);
        }
        else PersonalAgendaService.RemoveItem(_board, row.Source.Id);
        Store.SavePersonalAgenda(_board);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("删除失败：" + Store.LastWriteError, "个人日程",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        Reload();
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出个人日程",
            Filter = "日程备份 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = "个人日程-" + DateTime.Today.ToString("yyyyMMdd") + ".json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, PersonalAgendaService.ExportJson(_board));
            TxtCount.Text = "已导出 " + (_board.Items?.Count ?? 0) + " 条母版日程（含周期规则）";
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "个人日程", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入个人日程",
            Filter = "日程备份 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        string json;
        try { json = File.ReadAllText(dlg.FileName); }
        catch (Exception ex)
        {
            MessageBox.Show("读文件失败：" + ex.Message, "个人日程", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var answer = MessageBox.Show(
            "是 = 合并导入（同 Id 保留本机，其他追加）\n否 = 覆盖本机全部日程与分类\n取消 = 不导入",
            "个人日程", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        string mode = answer == MessageBoxResult.Yes ? "merge" : "replace";
        if (!PersonalAgendaService.TryImportJson(json, mode, out var merged, out string error))
        {
            MessageBox.Show(error, "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SavePersonalAgenda(merged!);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("保存失败：" + Store.LastWriteError, "个人日程", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        Reload();
        MessageBox.Show("导入完成：现在共 " + (merged!.Items?.Count ?? 0) + " 条母版日程。", "个人日程");
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private static DateTime? ParseDate(string? s)
        => DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : null;

    private static int ParseMinutes(string? s)
        => DateTime.TryParseExact((s ?? "").Trim(), "HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var t) ? t.Hour * 60 + t.Minute : int.MaxValue;
}
