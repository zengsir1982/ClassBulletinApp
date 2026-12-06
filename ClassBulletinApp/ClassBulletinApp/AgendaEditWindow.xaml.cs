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

/// <summary>个人日程事项编辑窗：完整起止时间 + 周期规则 + 单次/整系列编辑范围。</summary>
public partial class AgendaEditWindow : Window
{
    private readonly AgendaItem? _src;
    private readonly PersonalAgendaBoard _board;
    /// <summary>非空表示从某个周期实例 / 跨天续天双击进来。</summary>
    private readonly DateTime? _instanceDate;

    public AgendaEditWindow(AgendaItem? item = null, DateTime? instanceDate = null)
    {
        _board = Store.LoadPersonalAgenda();
        if (PersonalAgendaService.EnsureBuiltIns(_board)) Store.SavePersonalAgenda(_board);
        _src = item;
        _instanceDate = instanceDate;

        InitializeComponent();
        ReloadCategories();
        FillTimes(CmbStart, allowEmpty: false);
        FillTimes(CmbEnd, allowEmpty: true);
        FillTimeParts();

        var classes = PersonalAgendaService.ClassOptions(
            UserSession.Current, Store.LoadTeacherSchedule(), Store.LoadOverrides());
        foreach (var c in UserSession.SessionClassNames)
            if (!classes.Contains(c, StringComparer.Ordinal)) classes.Add(c);
        foreach (var c in item?.Classes ?? new List<string>())
            if (!classes.Contains(c, StringComparer.Ordinal)) classes.Add(c);
        ClassChecks.ItemsSource = classes;

        if (item != null)
        {
            // 周期实例：控件里放那一次的时间，周期规则仍显示母版的
            DateTime? shownStart = instanceDate != null && PersonalAgendaService.TryStart(item, out var s)
                ? instanceDate.Value.Date.Add(s.TimeOfDay) : (DateTime?)null;
            LoadTimes(item, shownStart);
            TxtTitle.Text = item.Title;
            TxtNote.Text = item.Note;
            // r234 完成勾选只对一次性日程有意义：周期日程按日期在工作台 / 管理窗的圆圈上勾
            bool periodic = IsPeriodic(item);
            ChkDone.Visibility = periodic ? Visibility.Collapsed : Visibility.Visible;
            ChkDone.IsChecked = !periodic && item.Done;
            SelectKind(item.Kind);
            SelectRemind(item.RemindMinutes);
            CheckClasses(item.Classes);
            SelectRepeat(item.Repeat, item.RepeatWeekdays, item.RepeatInterval, item.RepeatUnit, item.RepeatUntil);
            BtnDelete.Visibility = Visibility.Visible;

            // 改动范围不再放在编辑窗里占一整行：保存 / 删除时弹窗确认，默认「仅这一次」
            bool seriesInstance = instanceDate != null && IsPeriodic(item);
            if (seriesInstance)
                TxtTitle.ToolTip = "保存或删除时会问改动范围：默认仅这一次，也可选整条系列。";
        }
        else
        {
            // 默认：现在 → 当天结束（23:59）
            var now = DateTime.Now;
            DpStart.SelectedDate = now.Date;
            SelectTime(CmbStart, now.ToString("HH:mm", CultureInfo.InvariantCulture), allowEmpty: false);
            SyncTimePair(false);
            DpEnd.SelectedDate = now.Date;
            SelectTime(CmbEnd, "23:59", allowEmpty: true);
            SyncTimePair(true);
            CbKind.SelectedIndex = 0;
            SelectRemind(15);
            SelectRepeat(AgendaRepeat.None, "", 1, "day", "");
        }
        Repeat_Changed(this, null!);
        GlassChrome.Prepare(this);
    }

    private static bool IsPeriodic(AgendaItem it)
        => !string.Equals(it.Repeat ?? "", AgendaRepeat.None, StringComparison.OrdinalIgnoreCase);

    private enum EditScope { Once, Series, Cancel }

    /// <summary>
    /// 周期日程保存 / 删除时问改动范围：默认「仅这一次」，可改「整条系列」，也能取消。
    /// <para>★ 诊断模式不弹模态框，直接按默认值走，否则自动化会卡在没人点的确认框上。</para>
    /// </summary>
    private EditScope AskScope(string action)
    {
        if (App.IsDiagnostic) return EditScope.Once;
        var r = MessageBox.Show(
            "「" + (_src?.Title ?? "这条日程") + "」是周期日程。这次" + action + "应用到哪里？\n\n"
            + "是（默认）= 仅这一次：其他周 / 天照常，不受影响\n"
            + "否 = 整条系列：以后每一次都按这次" + action + "\n"
            + "取消 = 不" + action,
            "个人日程", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        return r == MessageBoxResult.Yes ? EditScope.Once
             : r == MessageBoxResult.No ? EditScope.Series : EditScope.Cancel;
    }

    /// <summary>把事项的起止时刻放进控件；shownStart 用于周期实例（那一次的具体日期）。</summary>
    private void LoadTimes(AgendaItem item, DateTime? shownStart)
    {
        if (shownStart == null && PersonalAgendaService.TryStart(item, out var st)) shownStart = st;
        if (shownStart != null)
        {
            DpStart.SelectedDate = shownStart.Value.Date;
            SelectTime(CmbStart, shownStart.Value.ToString("HH:mm", CultureInfo.InvariantCulture), false);
            SyncTimePair(false);
        }
        var end = PersonalAgendaService.TryEnd(item);
        if (end == null)
        {
            DpEnd.SelectedDate = null;
            SelectTime(CmbEnd, "", allowEmpty: true);
            SyncTimePair(true);
        }
        else
        {
            // 老数据只有 HH:mm：若早于开始时刻就当作次日结束
            var e = end.Value;
            if (shownStart != null && e <= shownStart.Value) e = shownStart.Value.AddDays(1);
            DpEnd.SelectedDate = e.Date;
            SelectTime(CmbEnd, e.ToString("HH:mm", CultureInfo.InvariantCulture), true);
            SyncTimePair(true);
        }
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

    private void SelectRepeat(string? repeat, string? weekdays, int interval, string unit, string? until)
    {
        foreach (ComboBoxItem it in CbRepeat.Items)
            if (string.Equals(it.Tag?.ToString(), repeat ?? AgendaRepeat.None, StringComparison.OrdinalIgnoreCase))
            { CbRepeat.SelectedItem = it; break; }
        if (CbRepeat.SelectedIndex < 0) CbRepeat.SelectedIndex = 0;

        foreach (var cb in FindVisualChildren<System.Windows.Controls.CheckBox>(WeeklyPanel))
            cb.IsChecked = (weekdays ?? "").Split(',')
                .Any(x => string.Equals(x.Trim(), cb.Tag?.ToString(), StringComparison.Ordinal));

        TbInterval.Text = (interval > 0 ? interval : 1).ToString(CultureInfo.InvariantCulture);
        foreach (ComboBoxItem it in CbIntervalUnit.Items)
            if (string.Equals(it.Tag?.ToString(), unit ?? "day", StringComparison.OrdinalIgnoreCase))
            { CbIntervalUnit.SelectedItem = it; break; }
        DpUntil.SelectedDate = PersonalAgendaService.TryDate(until, out var d) ? d : (DateTime?)null;
    }

    private void Repeat_Changed(object sender, SelectionChangedEventArgs? e)
    {
        if (WeeklyPanel == null) return;
        string key = (CbRepeat.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? AgendaRepeat.None;
        WeeklyPanel.Visibility = key == AgendaRepeat.Weekly ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = key == AgendaRepeat.Custom ? Visibility.Visible : Visibility.Collapsed;
        // 「周期生效时间」只对周期重复有意义：不重复时它和上面的「结束日期」看起来就是两个日期框，
        // 其实一个管活动多久、一个管重复到哪天 —— 不重复时直接收起来，别让人猜。
        bool periodic = key != AgendaRepeat.None;
        TxtUntilLabel.Visibility = periodic ? Visibility.Visible : Visibility.Collapsed;
        DpUntil.Visibility = periodic ? Visibility.Visible : Visibility.Collapsed;
        if (!periodic) DpUntil.SelectedDate = null;
    }

    // ---------- r234 时间两段式：先小时后分钟 ----------
    // ★ CmbStart / CmbEnd 保留为隐藏的文本真源（保存、读取、↑↓ 步进全走它们的 Text，
    //   原有解析逻辑零改动）；两个可见下拉只负责「点两下选定」，任何变化都写回真源。
    private bool _syncingTime;

    /// <summary>时间下拉：5 分钟一档，文本框可编辑；结束第一项是「不设结束」。</summary>
    private static void FillTimes(WpfComboBox cb, bool allowEmpty)
    {
        cb.Items.Clear();
        if (allowEmpty) cb.Items.Add(AgendaTime.NoEnd);
        for (int m = 0; m < 24 * 60; m += 5)
            cb.Items.Add((m / 60).ToString("00") + ":" + (m % 60).ToString("00"));
    }

    /// <summary>两段式：小时列表（结束档首项「不设结束」）+ 分钟列表（12 项，一屏放下）。</summary>
    private void FillTimeParts()
    {
        FillHours(CbStartHour, allowEmpty: false);
        FillMinutes(CbStartMin);
        FillHours(CbEndHour, allowEmpty: true);
        FillMinutes(CbEndMin);
        CbStartHour.SelectionChanged += TimePart_Changed;
        CbStartMin.SelectionChanged += TimePart_Changed;
        CbEndHour.SelectionChanged += TimePart_Changed;
        CbEndMin.SelectionChanged += TimePart_Changed;
    }

    private static void FillHours(WpfComboBox cb, bool allowEmpty)
    {
        cb.Items.Clear();
        if (allowEmpty) cb.Items.Add(AgendaTime.NoEnd);
        for (int h = 0; h < 24; h++) cb.Items.Add(h.ToString("00"));
    }

    private static void FillMinutes(WpfComboBox cb)
    {
        cb.Items.Clear();
        for (int m = 0; m < 60; m += 5) cb.Items.Add(m.ToString("00"));
    }

    private static void SelectTime(WpfComboBox cb, string? value, bool allowEmpty)
    {
        string v = (value ?? "").Trim();
        cb.Text = v.Length > 0 ? v : allowEmpty ? AgendaTime.NoEnd : "09:00";
    }

    /// <summary>把真源文本回填到两段下拉（初始化 / ↑↓ / 直接输入后都调它）。</summary>
    private void SyncTimePair(bool isEnd)
    {
        _syncingTime = true;
        try
        {
            var cmb = isEnd ? CmbEnd : CmbStart;
            var hour = isEnd ? CbEndHour : CbStartHour;
            var min = isEnd ? CbEndMin : CbStartMin;
            string t = (cmb.Text ?? "").Trim();
            bool noEnd = isEnd && string.Equals(t, AgendaTime.NoEnd, StringComparison.Ordinal);
            if (noEnd)
            {
                hour.SelectedItem = AgendaTime.NoEnd;
                min.IsEnabled = false;
                TxtEndColon.Opacity = 0.35;
                return;
            }
            if (!AgendaTime.TryParse(t, allowEmpty: false, out string v))
                v = t.Length > 0 ? t : "09:00";
            if (v.Length != 5) v = "09:00";
            hour.SelectedItem = v.Substring(0, 2);
            // 分钟可能不在 5 分钟档里（默认结束 23:59、老数据 09:14 这类）：档里没有就直接把文本摆上去，
            // 真源不动 —— 用户点一档或手敲失焦后才会正常化
            string mm = v.Substring(3, 2);
            if (min.Items.Contains(mm)) min.SelectedItem = mm; else min.Text = mm;
            min.IsEnabled = true;
            TxtEndColon.Opacity = 1;
        }
        finally { _syncingTime = false; }
    }

    /// <summary>用户点了时 / 分下拉：拼出 HH:mm 写回真源，再整体刷一遍（顺带处理「不设结束」）。</summary>
    private void TimePart_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTime) return;
        if (sender is not WpfComboBox cb) return;
        bool isEnd = ReferenceEquals(cb, CbEndHour) || ReferenceEquals(cb, CbEndMin);
        var hour = isEnd ? CbEndHour : CbStartHour;
        var min = isEnd ? CbEndMin : CbStartMin;
        var cmb = isEnd ? CmbEnd : CmbStart;

        if (isEnd && string.Equals(hour.SelectedItem as string ?? (hour.Text ?? "").Trim(), AgendaTime.NoEnd, StringComparison.Ordinal))
        {
            cmb.Text = AgendaTime.NoEnd;
            SyncTimePair(true);
            return;
        }
        string h = (hour.SelectedItem as string ?? (hour.Text ?? "").Trim()).Trim();
        string m = (min.SelectedItem as string ?? "").Trim();
        // 只改了一半（比如先点了小时）：另一半从真源里拿，别把没选过的分钟硬写成 00
        if (m.Length == 0) m = AgendaTime.TryParse(cmb.Text, false, out string cur) ? cur.Substring(3, 2) : "00";
        if (h.Length != 2) { SyncTimePair(isEnd); return; }
        cmb.Text = h + ":" + (m.Length == 2 ? m : "00");
        SyncTimePair(isEnd);
    }

    /// <summary>小时下拉里手输完整时间（9:30 / 930 / 15:05）回车或失焦 → 解析落位。</summary>
    private void TimePart_Commit(object sender, RoutedEventArgs e)
    {
        if (_syncingTime) return;
        if (sender is not WpfComboBox cb) return;
        bool isEnd = ReferenceEquals(cb, CbEndHour);
        var cmb = isEnd ? CmbEnd : CmbStart;
        string raw = (cb.Text ?? "").Trim();
        if (raw.Length == 0) return;
        if (isEnd && string.Equals(raw, AgendaTime.NoEnd, StringComparison.Ordinal))
        {
            cmb.Text = AgendaTime.NoEnd;
            SyncTimePair(true);
            return;
        }
        // 完整时刻 → 原样落位；只有小时数 → 保留原分钟
        if (AgendaTime.TryParse(raw, false, out string full))
        {
            cmb.Text = full;
        }
        else if (int.TryParse(raw.TrimEnd(':', '：', '时', '点'), out int h) && h >= 0 && h <= 23)
        {
            string m = AgendaTime.TryParse(cmb.Text, false, out string cur) ? cur.Substring(3, 2) : "00";
            cmb.Text = h.ToString("00") + ":" + m;
        }
        else return;
        SyncTimePair(isEnd);
    }

    /// <summary>分钟下拉手敲非档位分钟（如 59）失焦 → 写回真源分钟；看不懂就回滚显示。</summary>
    private void TimePartMin_Commit(object sender, RoutedEventArgs e)
    {
        if (_syncingTime) return;
        if (sender is not WpfComboBox cb) return;
        bool isEnd = ReferenceEquals(cb, CbEndMin);
        var cmb = isEnd ? CmbEnd : CmbStart;
        string raw = (cb.Text ?? "").Trim();
        if (int.TryParse(raw, out int m) && m >= 0 && m <= 59)
        {
            string h = AgendaTime.TryParse(cmb.Text, false, out string cur) ? cur.Substring(0, 2) : "09";
            cmb.Text = h + ":" + m.ToString("00");
        }
        SyncTimePair(isEnd);   // 合法输入落位 / 非法输入回滚，两条路都刷新显示
    }

    /// <summary>↑↓ 5 分钟微调：读真源、步进、写回（四个下拉共用）。</summary>
    private void TimePart_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not WpfComboBox cb) return;
        int delta = e.Key == Key.Up ? 5 : e.Key == Key.Down ? -5 : 0;
        if (delta == 0) return;
        bool isEnd = ReferenceEquals(cb, CbEndHour) || ReferenceEquals(cb, CbEndMin);
        var cmb = isEnd ? CmbEnd : CmbStart;
        if (isEnd && string.Equals((cmb.Text ?? "").Trim(), AgendaTime.NoEnd, StringComparison.Ordinal))
        {
            e.Handled = true;
            return;
        }
        string next = AgendaTime.Step(cmb.Text, delta);
        if (string.Equals(next, (cmb.Text ?? "").Trim(), StringComparison.Ordinal)) return;
        cmb.Text = next;
        SyncTimePair(isEnd);
        e.Handled = true;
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

    /// <summary>把控件里的值写到条目上；返回 false 时已经弹过提示。</summary>
    private bool ApplyTo(AgendaItem item)
    {
        string title = (TxtTitle.Text ?? "").Trim();
        if (title.Length == 0)
        {
            MessageBox.Show("请填写标题。", "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (DpStart.SelectedDate == null)
        {
            MessageBox.Show("请选择开始日期。", "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!AgendaTime.TryParse(CmbStart.Text, false, out string hhmmStart)
            || !AgendaTime.TryParse(CmbEnd.Text, true, out string hhmmEnd))
        {
            MessageBox.Show("时间填得看不懂。可以写 9:30、0930、9点30 或「下午3:20」。",
                "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        var start = DpStart.SelectedDate.Value.Date
            .AddHours(int.Parse(hhmmStart.Substring(0, 2), CultureInfo.InvariantCulture))
            .AddMinutes(int.Parse(hhmmStart.Substring(3, 2), CultureInfo.InvariantCulture));
        DateTime? end = null;
        if (DpEnd.SelectedDate != null && hhmmEnd.Length > 0)
        {
            end = DpEnd.SelectedDate.Value.Date
                .AddHours(int.Parse(hhmmEnd.Substring(0, 2), CultureInfo.InvariantCulture))
                .AddMinutes(int.Parse(hhmmEnd.Substring(3, 2), CultureInfo.InvariantCulture));
            if (end <= start)
            {
                MessageBox.Show("结束时刻不能早于开始时刻。跨天请把结束日期改到后面。",
                    "个人日程", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        item.Title = title;
        item.Date = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        item.Start = PersonalAgendaService.FormatFull(start);
        item.End = end == null ? "" : PersonalAgendaService.FormatFull(end.Value);
        item.Kind = (CbKind.SelectedItem as AgendaCategory)?.Key ?? AgendaKind.Other;
        item.Note = (TxtNote.Text ?? "").Trim();
        item.Done = ChkDone.IsChecked == true;   // 周期条目时勾选框是隐藏的，写成 false 也无妨（周期按 DoneDates 记）
        item.RemindMinutes = int.TryParse((CbRemind.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int m) ? m : 15;
        item.Classes = FindVisualChildren<System.Windows.Controls.CheckBox>(ClassChecks)
            .Where(cb => cb.IsChecked == true)
            .Select(cb => cb.Content?.ToString() ?? "")
            .Where(s => s.Length > 0).ToList();

        item.Repeat = (CbRepeat.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? AgendaRepeat.None;
        item.RepeatWeekdays = string.Join(",", FindVisualChildren<System.Windows.Controls.CheckBox>(WeeklyPanel)
            .Where(cb => cb.IsChecked == true).Select(cb => cb.Tag?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)));
        int interval = int.TryParse(TbInterval.Text, out int n) && n > 0 ? n : 1;
        item.RepeatInterval = interval;
        item.RepeatUnit = (CbIntervalUnit.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "day";
        // 不重复时顺手清掉历史残留：控件收起来不该留下一个看不见、但还在起作用的旧截止日
        item.RepeatUntil = item.Repeat == AgendaRepeat.None
            ? ""
            : DpUntil.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        return true;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        bool seriesInstance = _src != null && _instanceDate != null && IsPeriodic(_src);
        bool once = false;
        if (seriesInstance)
        {
            var scope = AskScope("保存");
            if (scope == EditScope.Cancel) return;
            once = scope == EditScope.Once;
        }

        // 「仅这一次」：母版不动，只把那天记进排除表，并另存一条一次性日程
        var edited = _src != null ? Clone(_src) : new AgendaItem();
        if (!ApplyTo(edited)) return;

        if (once && _src != null && _instanceDate != null)
        {
            string key = _instanceDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var master = Clone(_src);
            master.ExcludedDates = new List<string>(_src.ExcludedDates ?? new List<string>());
            if (!master.ExcludedDates.Contains(key)) master.ExcludedDates.Add(key);

            edited.Id = "ag" + Guid.NewGuid().ToString("N").Substring(0, 12);
            edited.Date = key;
            edited.Repeat = AgendaRepeat.None;
            edited.RepeatWeekdays = "";
            edited.RepeatUntil = "";
            edited.ExcludedDates = new List<string>();

            PersonalAgendaService.Upsert(_board, master);
            PersonalAgendaService.Upsert(_board, edited);
        }
        else PersonalAgendaService.Upsert(_board, edited);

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
        bool seriesInstance = _instanceDate != null && IsPeriodic(_src);
        bool once = false;
        if (seriesInstance)
        {
            var scope = AskScope("删除");
            if (scope == EditScope.Cancel) return;
            once = scope == EditScope.Once;
        }
        else
        {
            string tip = IsPeriodic(_src) ? "确定删除整条周期日程？所有实例都不会再出现。"
                                          : "确定删除这条日程？";
            if (MessageBox.Show(tip, "个人日程", MessageBoxButton.YesNo, MessageBoxImage.Question)
                != MessageBoxResult.Yes) return;
        }

        if (once && _instanceDate != null)
        {
            string key = _instanceDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var master = Clone(_src);
            master.ExcludedDates = new List<string>(_src.ExcludedDates ?? new List<string>());
            if (!master.ExcludedDates.Contains(key)) master.ExcludedDates.Add(key);
            PersonalAgendaService.Upsert(_board, master);
        }
        else PersonalAgendaService.RemoveItem(_board, _src.Id);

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
        Note = s.Note, RemindMinutes = s.RemindMinutes, CreatedAt = s.CreatedAt,
        Repeat = s.Repeat, RepeatWeekdays = s.RepeatWeekdays,
        RepeatInterval = s.RepeatInterval, RepeatUnit = s.RepeatUnit, RepeatUntil = s.RepeatUntil,
        ExcludedDates = new List<string>(s.ExcludedDates ?? new List<string>()),
        Done = s.Done,
        DoneDates = new List<string>(s.DoneDates ?? new List<string>())
    };

    // ---- 诊断钩子：文案与「周期生效时间」的条件显示 ----
    internal string RepeatLabelText => TxtRepeatLabel.Text ?? "";
    internal string UntilLabelText => TxtUntilLabel.Text ?? "";
    internal bool UntilVisible => DpUntil.Visibility == Visibility.Visible && TxtUntilLabel.Visibility == Visibility.Visible;
    internal void DiagSetRepeat(string key)
    {
        foreach (ComboBoxItem it in CbRepeat.Items)
            if (string.Equals(it.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            { CbRepeat.SelectedItem = it; return; }
    }
    internal void DiagSetUntil(DateTime? date) => DpUntil.SelectedDate = date;
    internal DateTime? DiagUntil => DpUntil.SelectedDate;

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
