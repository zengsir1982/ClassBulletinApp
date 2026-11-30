using System;
using System.Collections.Generic;
using System.Globalization;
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
        public string DateText { get; set; } = "";
        public string TimeText { get; set; } = "";
        public string KindName { get; set; } = "";
        public string KindColor { get; set; } = "#3B82F6";
        public string Title => Source.Title;
        public string Detail { get; set; } = "";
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
        var rows = new List<Row>();
        foreach (var it in _board.Items ?? new List<AgendaItem>())
        {
            var date = ParseDate(it.Date);
            if (date == null) continue;
            if (range == "today" && date.Value.Date != today) continue;
            if (range == "week" && (date.Value.Date < today || date.Value.Date >= today.AddDays(7))) continue;

            string time = string.IsNullOrWhiteSpace(it.End) ? it.Start : it.Start + "–" + it.End;
            string classes = (it.Classes == null || it.Classes.Count == 0)
                ? ""
                : "关联 " + string.Join("、", it.Classes);
            string detail = (classes.Length == 0 ? "未关联班级" : classes)
                            + (string.IsNullOrWhiteSpace(it.Note) ? "" : " · " + it.Note);
            rows.Add(new Row
            {
                Source = it,
                DateText = date.Value.ToString("M 月 d 日"),
                TimeText = string.IsNullOrWhiteSpace(time) ? "未定时间" : time,
                KindName = PersonalAgendaService.NameOf(_board, it.Kind),
                KindColor = PersonalAgendaService.ColorOf(_board, it.Kind),
                Detail = detail
            });
        }

        var ordered = rows
            .OrderBy(r => ParseDate(r.Source.Date))
            .ThenBy(r => ParseMinutes(r.Source.Start))
            .ThenBy(r => r.Source.Title, StringComparer.Ordinal)
            .ToList();
        AgendaList.ItemsSource = ordered;
        TxtCount.Text = "共 " + ordered.Count + " 条";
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
        => EditSelected();

    private void AgendaList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Delete) DeleteSelected();
    }

    private void EditSelected()
    {
        var row = SelectedRow;
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        var dlg = new AgendaEditWindow(row.Source) { Owner = this };
        if (dlg.ShowDialog() == true) Reload();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    private void DeleteSelected()
    {
        var row = SelectedRow;
        if (row == null) { MessageBox.Show("请先选一条日程。", "个人日程"); return; }
        if (MessageBox.Show("确定删除「" + row.Source.Title + "」？\n只删本机这条日程，不影响课表。",
                "个人日程", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        PersonalAgendaService.RemoveItem(_board, row.Source.Id);
        Store.SavePersonalAgenda(_board);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("删除失败：" + Store.LastWriteError, "个人日程",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        Reload();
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
