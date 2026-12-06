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
        AgendaList.SelectionChanged += (_, _) => UpdateDeleteButton();
        Reload();
        GlassChrome.Prepare(this);
    }

    private void ChkMerge_Click(object sender, RoutedEventArgs e) => Reload();

    /// <summary>搜索关键字（标题 / 备注 / 班级 / 分类），空串表示不筛选。</summary>
    private string Query => (TxtSearch.Text ?? "").Trim();

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtSearchHint != null)
            TxtSearchHint.Visibility = string.IsNullOrEmpty(TxtSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (AgendaList == null) return;   // XAML 解析阶段就会触发一次，此时列表还没建好
        Reload();
    }

    private void TxtSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        TxtSearch.Text = "";
    }

    /// <summary>一条日程是否命中关键字。分类名、关联班级也参与匹配，「找上周那条教研」才找得回来。</summary>
    private bool Matches(AgendaItem it, string q)
    {
        if (q.Length == 0) return true;
        static bool Has(string? s, string q)
            => !string.IsNullOrEmpty(s) && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        if (Has(it.Title, q) || Has(it.Note, q)) return true;
        if (Has(PersonalAgendaService.NameOf(_board, it.Kind), q)) return true;
        foreach (var c in it.Classes ?? new List<string>())
            if (Has(c, q)) return true;
        return false;
    }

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
        string q = Query;
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var occ in PersonalAgendaService.OccurrencesForDate(_board, day))
            {
                var it = occ.Item;
                if (!Matches(it, q)) continue;   // 搜索：按条目匹配，周期日程整条命中或整条不命中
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
            + (MergePeriodic && periodicCount > 0 ? "（" + periodicCount + " 条周期已合并）" : "")
            + (q.Length > 0 ? " · 匹配「" + q + "」" : "");
        TxtEmpty.Text = q.Length > 0
            ? "没有匹配「" + q + "」的日程，换个关键字或清空搜索框。"
            : "还没有自定义日程，点下面的「新增」加一条。";
        TxtEmpty.Visibility = ordered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaList.Visibility = ordered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateDeleteButton();
    }

    /// <summary>删除按钮跟着选中条数变文字 —— 一条时是「删除」，多条时明确写出「批量删除 3 条」。</summary>
    private void UpdateDeleteButton()
    {
        if (BtnDelete == null) return;
        int n = SelectedRows.Count;
        BtnDelete.Content = n > 1 ? "批量删除 " + n + " 条" : "删除";
        BtnDelete.IsEnabled = n > 0;
        if (BtnSelectAll != null) BtnSelectAll.IsEnabled = n < AgendaList.Items.Count;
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

    /// <summary>当前选中的全部行（Ctrl / Shift 多选）；删除、批量删除都只认这个集合。</summary>
    private List<Row> SelectedRows => AgendaList.SelectedItems.OfType<Row>().ToList();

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

    // ---- 诊断钩子：搜索 / 多选 / 批量删除 ----
    internal string DiagSearchText => TxtSearch.Text ?? "";
    internal void DiagSetSearch(string q)
    {
        TxtSearch.Text = q ?? "";
        Reload();
    }
    internal int DiagRowCount => DiagRows.Count;
    internal string DiagCountText => TxtCount.Text;
    internal bool DiagSearchHintVisible => TxtSearchHint.Visibility == Visibility.Visible;
    internal void DiagSelectAllRows()
    {
        AgendaList.SelectAll();
        UpdateDeleteButton();
    }
    internal string DiagDeleteButtonText => BtnDelete.Content?.ToString() ?? "";
    internal bool DiagDeleteEnabled => BtnDelete.IsEnabled;
    /// <summary>批量删除的确认文案（不弹框，供断言核对「否 = 不删」这类语义）。</summary>
    internal string DiagDeleteSummary()
    {
        var rows = SelectedRows;
        return rows.Count == 0 ? "" : DescribePlan(BuildDeletePlan(rows));
    }
    /// <summary>不弹框直接按当前选择执行删除（诊断用；生产入口一定有确认框）。</summary>
    internal (int Whole, int Days) DiagDeleteSelectedQuiet()
    {
        var plan = BuildDeletePlan(SelectedRows);
        ApplyPlan(plan);
        Reload();
        return (plan.Whole.Count, plan.DayCount);
    }
    /// <summary>走完整的删除流程（含确认框），配合 DiagConfirm 验证「点否 = 不删」。</summary>
    internal void DiagDeleteSelected() => DeleteSelected();
    internal void DiagSelectOnly(int index)
    {
        AgendaList.SelectedItems.Clear();
        if (index >= 0 && index < AgendaList.Items.Count) AgendaList.SelectedItems.Add(AgendaList.Items[index]);
        UpdateDeleteButton();
    }
    internal void DiagSelectRange(int from, int to)
    {
        AgendaList.SelectedItems.Clear();
        for (int i = Math.Max(0, from); i <= to && i < AgendaList.Items.Count; i++)
            AgendaList.SelectedItems.Add(AgendaList.Items[i]);
        UpdateDeleteButton();
    }
    internal int DiagBoardItemCount => _board.Items?.Count ?? 0;
    internal IReadOnlyList<string> DiagBoardTitles
        => (_board.Items ?? new List<AgendaItem>()).Select(x => x.Title ?? "").ToList();
    internal int DiagSelectedCount => AgendaList.SelectedItems.Count;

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
            Warn("完成标记没存上：" + Store.LastWriteError, MessageBoxImage.Error);
            return;
        }
        Reload();
    }

    private void AgendaList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Delete) { DeleteSelected(); e.Handled = true; return; }
        // Ctrl+A 全选：多选删除全靠它一次挑完
        if (e.Key == System.Windows.Input.Key.A
            && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
        {
            AgendaList.SelectAll();
            UpdateDeleteButton();
            e.Handled = true;
        }
    }

    private void EditSelected()
    {
        var row = SelectedRow ?? SelectedRows.FirstOrDefault();
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        // 母版行 = 整条系列（不带实例日期）；展开的子行 = 那一次（保存时弹窗问范围）
        DateTime? instance = row.IsPeriodicGroup ? null : row.Occurrence.Date;
        var dlg = new AgendaEditWindow(row.Source, instance) { Owner = this };
        if (dlg.ShowDialog() == true) Reload();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        AgendaList.SelectAll();
        UpdateDeleteButton();
    }

    /// <summary>一次删除的“账”：整条删掉哪些母版、周期里只挖掉哪几天。</summary>
    private sealed class DeletePlan
    {
        public List<AgendaItem> Whole { get; } = new();
        public Dictionary<string, List<string>> Dates { get; } = new(StringComparer.Ordinal);
        /// <summary>去掉重复源（母版行 + 它的子行同时选中时，母版赢）。</summary>
        public int DayCount => Dates.Values.Sum(v => v.Count);
        public int Total => Whole.Count + DayCount;
        public bool IsEmpty => Total == 0;
    }

    /// <summary>
    /// 把选中的行翻译成删除计划：
    /// 母版行 / 一次性日程 = 整条删；周期日程的某一天 = 只挖掉那一天（写 ExcludedDates）。
    /// </summary>
    private static DeletePlan BuildDeletePlan(IEnumerable<Row> rows)
    {
        var plan = new DeletePlan();
        var wholeIds = new HashSet<string>(StringComparer.Ordinal);
        var picked = new List<Row>();
        foreach (var row in rows)
        {
            bool periodicInstance = !row.IsPeriodicGroup
                && !string.Equals(row.Source.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);
            if (!periodicInstance)
            {
                if (wholeIds.Add(row.Source.Id)) plan.Whole.Add(row.Source);
                continue;
            }
            picked.Add(row);
        }
        // 整条已删的系列，它的单日记录就没有意义了，省得列表里出现一堆无用日期
        foreach (var row in picked)
        {
            if (wholeIds.Contains(row.Source.Id)) continue;
            if (!plan.Dates.TryGetValue(row.Source.Id, out var days))
                plan.Dates[row.Source.Id] = days = new List<string>();
            string key = row.Occurrence.Date.ToString("yyyy-MM-dd");
            if (!days.Contains(key)) days.Add(key);
        }
        return plan;
    }

    /// <summary>批量删除的确认文案：把「整条删几条 / 只删几天」说清楚，不让人盲点。</summary>
    private static string DescribePlan(DeletePlan plan)
    {
        var lines = new List<string> { "将删除选中的 " + plan.Total + " 条：" };
        if (plan.Whole.Count > 0)
            lines.Add("· 整条删除 " + plan.Whole.Count + " 条（一次性日程 / 周期母版）");
        if (plan.DayCount > 0)
            lines.Add("· 周期日程里只删 " + plan.DayCount + " 天（其他日期照常）");
        lines.Add("");
        lines.Add("只改本机个人日程，不影响课表。确定继续？");
        if (plan.DayCount > 0)
            lines.Add("（要整条删掉某条周期日程，请取消后选中它的母版行，或用「编辑」里删除整条）");
        return string.Join("\n", lines);
    }

    private void ApplyPlan(DeletePlan plan)
    {
        foreach (var item in plan.Whole) PersonalAgendaService.RemoveItem(_board, item.Id);
        foreach (var kv in plan.Dates)
        {
            var item = _board.Items.FirstOrDefault(x => x.Id == kv.Key);
            if (item == null) continue;
            item.ExcludedDates ??= new List<string>();
            foreach (string day in kv.Value)
                if (!item.ExcludedDates.Contains(day)) item.ExcludedDates.Add(day);
        }
        Store.SavePersonalAgenda(_board);
    }

    private void DeleteSelected()
    {
        var rows = SelectedRows;
        if (rows.Count == 0) { MessageBox.Show("请先选一条日程（Ctrl / Shift 可多选）。", "个人日程"); return; }

        if (rows.Count == 1) { DeleteOne(rows[0]); return; }

        // 多选：先汇总成一份计划，只问一次
        var plan = BuildDeletePlan(rows);
        if (plan.IsEmpty) return;
        if (Confirm(DescribePlan(plan), MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        CommitDelete(plan);
    }

    /// <summary>
    /// 确认框的唯一出口。诊断（--ui-check）没法点按钮，靠 <see cref="DiagConfirm"/> 注入
    /// 「用户点了什么」，这样「点否不删」这种语义才测得出来。
    /// </summary>
    private MessageBoxResult Confirm(string text, MessageBoxButton buttons, MessageBoxResult def)
        => DiagConfirm != null ? DiagConfirm(text) : MessageBox.Show(text, "个人日程", buttons,
            MessageBoxImage.Question, def);

    internal Func<string, MessageBoxResult>? DiagConfirm;

    /// <summary>单条删除：一次性 / 母版行问一次；周期实例问「这一次还是整条系列」。</summary>
    private void DeleteOne(Row row)
    {
        bool periodicInstance = !row.IsPeriodicGroup
            && !string.Equals(row.Source.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);

        if (periodicInstance)
        {
            var scope = Confirm("「" + row.Source.Title + "」是周期日程。这次删除应用到哪里？\n\n"
                + "是（默认）= 仅这一次：其他周 / 天照常\n"
                + "否 = 整条系列：所有日期都不再出现\n"
                + "取消 = 不删",
                MessageBoxButton.YesNoCancel, MessageBoxResult.Yes);
            // ★ 只认 Yes / No，其余（取消、右上角关闭）一律不删
            if (scope == MessageBoxResult.Yes)
            {
                var plan = new DeletePlan();
                plan.Dates[row.Source.Id] = new List<string> { row.Occurrence.Date.ToString("yyyy-MM-dd") };
                CommitDelete(plan);
            }
            else if (scope == MessageBoxResult.No)
            {
                var plan = new DeletePlan();
                plan.Whole.Add(row.Source);
                CommitDelete(plan);
            }
            return;
        }

        string ask = row.IsPeriodicGroup
            ? "确定删除整条周期日程「" + row.Source.Title + "」？\n这条系列的所有日期都不再出现，只改本机。"
            : "确定删除「" + row.Source.Title + "」？\n只删本机这条日程，不影响课表。";
        // ★ 老代码这里只判了 Cancel，YesNo 里点「否」= No 也会往下删 —— 就是这个 bug
        if (Confirm(ask, MessageBoxButton.YesNo, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var single = new DeletePlan();
        single.Whole.Add(row.Source);
        CommitDelete(single);
    }

    /// <summary>落盘 + 报错 + 刷新。删除动作只有这一个出口。</summary>
    private void CommitDelete(DeletePlan plan)
    {
        ApplyPlan(plan);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            Warn("删除失败：" + Store.LastWriteError, MessageBoxImage.Error);
            return;
        }
        Reload();
    }

    /// <summary>
    /// 出错提示的唯一出口。诊断（--ui-check）里 EnablePersistence=false 会让「保存失败」必然出现，
    /// 真弹 MessageBox 会把自动化整轮卡死（用户看到的就是诊断一直不结束）——诊断下只记进 DiagErrors。
    /// </summary>
    internal List<string>? DiagErrors;
    private void Warn(string text, MessageBoxImage icon = MessageBoxImage.Warning)
    {
        if (DiagErrors != null) { DiagErrors.Add(text); return; }
        MessageBox.Show(text, "个人日程", MessageBoxButton.OK, icon);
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
