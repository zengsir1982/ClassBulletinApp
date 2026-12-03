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
    }

    private PersonalAgendaBoard _board = new();

    public AgendaManagerWindow()
    {
        InitializeComponent();
        CbRange.SelectedIndex = 0;
        CbRange.SelectionChanged += (_, _) => Reload();
        Reload();
        GlassChrome.Prepare(this);
    }

    private void Reload()
    {
        _board = Store.LoadPersonalAgenda();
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
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var occ in PersonalAgendaService.OccurrencesForDate(_board, day))
            {
                var it = occ.Item;
                string classes = (it.Classes == null || it.Classes.Count == 0)
                    ? "未关联班级" : "关联 " + string.Join("、", it.Classes);
                string repeat = string.IsNullOrWhiteSpace(it.Repeat)
                                || it.Repeat == AgendaRepeat.None ? "" : " · 周期";
                rows.Add(new Row
                {
                    Source = it,
                    Occurrence = occ,
                    DateText = day.ToString("M 月 d 日"),
                    TimeText = PersonalAgendaService.TimeText(occ)
                               + (occ.Continuation ? " · 持续中" : ""),
                    KindName = PersonalAgendaService.NameOf(_board, it.Kind),
                    KindColor = PersonalAgendaService.ColorOf(_board, it.Kind),
                    Detail = classes + repeat
                             + (string.IsNullOrWhiteSpace(it.Note) ? "" : " · " + it.Note)
                });
            }
        }

        var ordered = rows.OrderBy(r => r.Occurrence.Start).ThenBy(r => r.Source.Title, StringComparer.Ordinal).ToList();
        AgendaList.ItemsSource = ordered;
        TxtCount.Text = "共 " + ordered.Count + " 条"
            + (range == "all" ? "（周期事项展开到未来一年）" : "");
        TxtEmpty.Visibility = ordered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaList.Visibility = ordered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Row? SelectedRow => AgendaList.SelectedItem as Row;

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
        var dlg = new AgendaEditWindow(row.Source, row.Occurrence.Date) { Owner = this };
        if (dlg.ShowDialog() == true) Reload();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        var row = SelectedRow;
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        bool periodic = !string.Equals(row.Source.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);
        MessageBoxResult scope = periodic
            ? MessageBox.Show("「" + row.Source.Title + "」是周期日程。\n\n"
                + "是 = 只删这一次（其他周 / 天照常）\n"
                + "否 = 删除整条系列\n取消 = 不删",
                "个人日程", MessageBoxButton.YesNoCancel, MessageBoxImage.Question)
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
