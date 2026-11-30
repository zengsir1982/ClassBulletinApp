using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Models;
using ScheduleCore.Services;
// 项目同时引用 WPF 与 WinForms，ComboBox 必须明确取 WPF 的实现
using WpfComboBox = System.Windows.Controls.ComboBox;

namespace ClassBulletinApp;

/// <summary>个人日程事项编辑窗。分类下拉由分类表驱动，支持在这里直接打开分类管理。</summary>
public partial class AgendaEditWindow : Window
{
    private readonly AgendaItem? _src;
    private readonly PersonalAgendaBoard _board;

    public AgendaEditWindow(AgendaItem? item = null)
    {
        _board = Store.LoadPersonalAgenda();
        if (PersonalAgendaService.EnsureBuiltIns(_board)) Store.SavePersonalAgenda(_board);
        _src = item;

        InitializeComponent();
        ReloadCategories();
        FillTimes(CmbStart, allowEmpty: false);
        FillTimes(CmbEnd, allowEmpty: true);

        // 关联班级 = 账号任教班 + 当前教师的代课班 + 会话临时班。
        // ★ 代课班常常不在账号 ClassNames 里，但老师确实要给那个班留日程。
        var classes = PersonalAgendaService.ClassOptions(
            UserSession.Current, Store.LoadTeacherSchedule(), Store.LoadOverrides());
        foreach (var c in UserSession.SessionClassNames)
            if (!classes.Contains(c, StringComparer.Ordinal)) classes.Add(c);
        foreach (var c in item?.Classes ?? new List<string>())
            if (!classes.Contains(c, StringComparer.Ordinal)) classes.Add(c);
        ClassChecks.ItemsSource = classes;

        if (item != null)
        {
            DpDate.SelectedDate = ParseDate(item.Date);
            SelectTime(CmbStart, item.Start, allowEmpty: false);
            SelectTime(CmbEnd, item.End, allowEmpty: true);
            TxtTitle.Text = item.Title;
            TxtNote.Text = item.Note;
            SelectKind(item.Kind);
            SelectRemind(item.RemindMinutes);
            CheckClasses(item.Classes);
            BtnDelete.Visibility = Visibility.Visible;
        }
        else
        {
            DpDate.SelectedDate = DateTime.Today;
            SelectTime(CmbStart, "09:00", allowEmpty: false);
            SelectTime(CmbEnd, "", allowEmpty: true);
            CbKind.SelectedIndex = 0;
            SelectRemind(15);
        }
        GlassChrome.Prepare(this);
    }

    private void ReloadCategories()
    {
        string? keep = (CbKind.SelectedItem as AgendaCategory)?.Key ?? _src?.Kind;
        var cats = _board.Categories.OrderBy(c => c.Sort).ToList();
        CbKind.ItemsSource = cats;
        if (!string.IsNullOrWhiteSpace(keep))
        {
            int idx = cats.FindIndex(c => c.Key == keep);
            CbKind.SelectedIndex = idx >= 0 ? idx : 0;
        }
        else CbKind.SelectedIndex = 0;
    }

    private void SelectKind(string? key)
    {
        var cats = CbKind.ItemsSource as List<AgendaCategory> ?? new List<AgendaCategory>();
        int idx = cats.FindIndex(c => c.Key == key);
        CbKind.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void SelectRemind(int minutes)
    {
        foreach (ComboBoxItem it in CbRemind.Items)
            if (string.Equals(it.Tag?.ToString(), minutes.ToString(CultureInfo.InvariantCulture)))
            { CbRemind.SelectedItem = it; return; }
        CbRemind.SelectedIndex = 2;
    }

    /// <summary>
    /// 时间下拉：5 分钟一档便于挑，但文本框可编辑 —— 老师更愿意直接敲 9:30。
    /// 结束时间第一项是「不设结束」。
    /// </summary>
    private static void FillTimes(WpfComboBox cb, bool allowEmpty)
    {
        cb.Items.Clear();
        if (allowEmpty) cb.Items.Add(AgendaTime.NoEnd);
        for (int m = 0; m < 24 * 60; m += 5)
            cb.Items.Add((m / 60).ToString("00") + ":" + (m % 60).ToString("00"));
    }

    /// <summary>放进已有值。旧数据里的非 5 分钟时间原样显示，不因为打开一次就改掉。</summary>
    private static void SelectTime(WpfComboBox cb, string? value, bool allowEmpty)
    {
        string v = (value ?? "").Trim();
        cb.Text = v.Length > 0 ? v : allowEmpty ? AgendaTime.NoEnd : "09:00";
    }

    /// <summary>↑↓ 键按 5 分钟微调；「不设结束」不参与微调，免得一按就冒出个时间。</summary>
    private void TimeBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not WpfComboBox cb) return;
        int delta = e.Key == Key.Up ? 5 : e.Key == Key.Down ? -5 : 0;
        if (delta == 0) return;
        if (ReferenceEquals(cb, CmbEnd) &&
            string.Equals((cb.Text ?? "").Trim(), AgendaTime.NoEnd, StringComparison.Ordinal))
        {
            e.Handled = true;
            return;
        }
        string next = AgendaTime.Step(cb.Text, delta);
        if (string.Equals(next, (cb.Text ?? "").Trim(), StringComparison.Ordinal)) return;
        cb.Text = next;
        // 光标放到末尾，继续按 ↑↓ 不会从头跳；模板还没生成时就不用管光标了
        if (cb.Template?.FindName("PART_EditableTextBox", cb) is System.Windows.Controls.TextBox editor)
            editor.CaretIndex = next.Length;
        e.Handled = true;
    }

    /// <summary>离开输入框时把「930」「9点30」统一成 09:30；认不出来就原样留着，等点保存再提示。</summary>
    private void TimeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfComboBox cb) return;
        bool allowEmpty = ReferenceEquals(cb, CmbEnd);
        if (!AgendaTime.TryParse(cb.Text, allowEmpty, out string t)) return;
        cb.Text = t.Length == 0 ? AgendaTime.NoEnd : t;
    }

    private void CheckClasses(IEnumerable<string>? selected)
    {
        var set = new HashSet<string>(selected ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        foreach (var cb in FindVisualChildren<System.Windows.Controls.CheckBox>(ClassChecks))
            cb.IsChecked = set.Contains(cb.Content?.ToString() ?? "");
    }

    private void BtnManageCategories_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AgendaCategoryWindow { Owner = this };
        dlg.ShowDialog();
        _board.Categories = Store.LoadPersonalAgenda().Categories;
        ReloadCategories();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string title = (TxtTitle.Text ?? "").Trim();
        if (title.Length == 0) { MessageBox.Show("请填写标题。", "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (DpDate.SelectedDate == null) { MessageBox.Show("请选择日期。", "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

        string start, end;
        bool startOk = AgendaTime.TryParse(CmbStart.Text, allowEmpty: false, out start);
        bool endOk = AgendaTime.TryParse(CmbEnd.Text, allowEmpty: true, out end);
        if (!startOk || !endOk)
        {
            MessageBox.Show("时间填得看不懂。可以直接写 9:30、0930、9点30 或「下午3:20」；结束时间可以留「不设结束」。",
                "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        CmbStart.Text = start;
        CmbEnd.Text = end.Length == 0 ? AgendaTime.NoEnd : end;
        int startMin = AgendaTime.Minutes(start), endMin = AgendaTime.Minutes(end);
        if (startMin >= 0 && endMin >= 0 && endMin < startMin)
        {
            MessageBox.Show("结束时间不能早于开始时间。", "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var item = _src != null ? Clone(_src) : new AgendaItem();
        item.Title = title;
        item.Date = DpDate.SelectedDate.Value.ToString("yyyy-MM-dd");
        item.Start = start;
        item.End = end;
        item.Kind = (CbKind.SelectedItem as AgendaCategory)?.Key ?? AgendaKind.Other;
        item.Note = (TxtNote.Text ?? "").Trim();
        item.RemindMinutes = int.TryParse((CbRemind.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int m) ? m : 15;
        item.Classes = FindVisualChildren<System.Windows.Controls.CheckBox>(ClassChecks)
            .Where(cb => cb.IsChecked == true)
            .Select(cb => cb.Content?.ToString() ?? "")
            .Where(s => s.Length > 0).ToList();

        PersonalAgendaService.Upsert(_board, item);
        Store.SavePersonalAgenda(_board);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("保存失败：" + Store.LastWriteError, "个人日程", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        DialogResult = true;
        Close();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_src == null) return;
        if (MessageBox.Show("确定删除这条日程？", "个人日程", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        PersonalAgendaService.RemoveItem(_board, _src.Id);
        Store.SavePersonalAgenda(_board);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static AgendaItem Clone(AgendaItem s) => new()
    {
        Id = s.Id, Title = s.Title, Date = s.Date, Start = s.Start, End = s.End,
        Kind = s.Kind, Classes = new List<string>(s.Classes ?? new List<string>()),
        Note = s.Note, RemindMinutes = s.RemindMinutes, CreatedAt = s.CreatedAt
    };

    private static DateTime? ParseDate(string? s)
        => DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : null;

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var sub in FindVisualChildren<T>(child)) yield return sub;
        }
    }
}
