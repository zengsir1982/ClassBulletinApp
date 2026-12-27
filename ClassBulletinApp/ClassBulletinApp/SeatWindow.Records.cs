using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Seat;
using ScheduleCore.Services;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using TextWrapping = System.Windows.TextWrapping;
using DatePicker = System.Windows.Controls.DatePicker;

namespace ClassBulletinApp;

/// <summary>
/// r342：考勤 / 点评记录管理（编辑、改记录人、逻辑删除可恢复、物理清理超期）、
/// 按范围导出（本节 / 全天 / 本周 / 本月 / 自定义）与一学期保留提醒。
/// </summary>
public partial class SeatPage
{
    // r343：记录管理窗的跨重绘勾选状态（节次 / 学生 / 点评）
    readonly HashSet<string> _recSelSessions = new(StringComparer.Ordinal);
    readonly HashSet<string> _recSelStudents = new(StringComparer.Ordinal);
    readonly HashSet<string> _recSelReviews = new(StringComparer.Ordinal);
    static readonly IComparer<string> RecNameComparer = TeacherExtractor.ZhComparer();

    // =====================================================================
    // 范围导出
    // =====================================================================
    void ExportAttendanceRange(string range)
    {
        if (range == "session") { ExportCurrentSession(); return; }
        if (range == "day") { ExportDayAttendance(); return; }
        if (range == "custom")
        {
            var dr = SeatDateRangeDialog.Ask(OwnerWin, DateTime.Today.AddDays(-6), DateTime.Today, "导出自定义日期范围的考勤记录");
            if (dr == null) return;
            ExportAttendanceRangeCore(dr.Value.From, dr.Value.To, $"自定义_{dr.Value.From:yyyyMMdd}-{dr.Value.To:yyyyMMdd}");
            return;
        }
        var (from, to) = SeatR342.RangeOf(range, DateTime.Today);
        ExportAttendanceRangeCore(from, to, range == "week" ? $"本周_{from:MMdd}-{to:MMdd}" : $"本月_{to:yyyyMM}");
    }

    void ExportAttendanceRangeCore(DateTime from, DateTime to, string label)
    {
        int n = _attendance.Sessions.Count(s => DateTime.TryParse(s.Date, out var d) && d.Date >= from.Date && d.Date <= to.Date);
        if (n == 0) { SetStatus($"{from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 还没有考勤记录"); return; }
        SaveCsv(SeatR342.ExportAttendanceRangeCsv(_roster, _attendance, from, to), $"考勤_{label}_{DateTime.Today:yyyyMMdd}.csv");
        SetStatus($"已导出 {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 共 {n} 节考勤（每生每节一行）");
    }

    void ExportReviewsRange(string range)
    {
        if (range == "custom")
        {
            var dr = SeatDateRangeDialog.Ask(OwnerWin, DateTime.Today.AddDays(-6), DateTime.Today, "导出自定义日期范围的点评记录");
            if (dr == null) return;
            ExportReviewsRangeCore(dr.Value.From, dr.Value.To, $"自定义_{dr.Value.From:yyyyMMdd}-{dr.Value.To:yyyyMMdd}");
            return;
        }
        var (from, to) = SeatR342.RangeOf(range, DateTime.Today);
        ExportReviewsRangeCore(from, to, range == "week" ? $"本周_{from:MMdd}-{to:MMdd}" : $"本月_{to:yyyyMM}");
    }

    void ExportReviewsRangeCore(DateTime from, DateTime to, string label)
    {
        var sem = Store.LoadSettings().SemesterStartMonday;
        int n = _reviews.Events.Count(e => !e.Revoked && e.CreatedAt.Date >= from.Date && e.CreatedAt.Date <= to.Date);
        if (n == 0) { SetStatus($"{from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 还没有点评记录"); return; }
        SaveCsv(SeatR342.ExportReviewsRangeCsv(_roster, _reviews, from, to, _schedule, _overrides, sem), $"点评_{label}_{DateTime.Today:yyyyMMdd}.csv");
        SetStatus($"已导出 {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} 共 {n} 条点评（已删除的不导出）");
    }

    // =====================================================================
    // 一学期保留提醒 / 清理
    // =====================================================================
    DateTime SemesterCutoffNow() => SeatR342.SemesterCutoff(Store.LoadSettings().SemesterStartMonday);
    internal bool DiagRecordManagerAutoClose;
    internal string DiagRecordManagerError = "";
    internal List<(string Name, string Status)> DiagRecAttRows = new();
    internal void OpenRecordManagerForDiag() => OpenRecordManager();

    internal int DiagOverdueCount => SeatR342.OverdueSessions(_attendance, SemesterCutoffNow()).Count
                                     + SeatR342.OverdueReviews(_reviews, SemesterCutoffNow()).Count;

    /// <summary>进入页面时若存在早于学期界的记录，用 toast 提醒导出后清理（不阻塞操作）。</summary>
    void NotifyOverdueRecords()
    {
        try
        {
            var cutoff = SemesterCutoffNow();
            int na = SeatR342.OverdueSessions(_attendance, cutoff).Count;
            int nr = SeatR342.OverdueReviews(_reviews, cutoff).Count;
            if (na + nr == 0) return;
            ShowToast($"有 {na} 节考勤、{nr} 条点评早于本学期起（{cutoff:yyyy-MM-dd}）：请导出备份后在页头「记录管理」清理超期记录");
        }
        catch { }
    }

    /// <summary>物理清理学期界之前的考勤 / 点评 / 抽人轮次（须先确认已导出备份）。返回 (节数, 条数)。</summary>
    int CleanupOverdueRecords(Window owner)
    {
        var cutoff = SemesterCutoffNow();
        int na = SeatR342.OverdueSessions(_attendance, cutoff).Count;
        int nr = SeatR342.OverdueReviews(_reviews, cutoff).Count;
        if (na + nr == 0)
        {
            MessageBox.Show(owner, $"没有早于 {cutoff:yyyy-MM-dd}（本学期起 / 未设置学期时为 140 天前）的考勤或点评记录。", "清理超期记录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }
        var r = MessageBox.Show(owner,
            $"将物理删除 {cutoff:yyyy-MM-dd} 之前的记录：\n· 考勤 {na} 节\n· 点评 {nr} 条（含已逻辑删除的）\n\n清理后不可恢复！请先确认已用页头「导出 ▾」导出备份。是否继续清理？",
            "清理超期记录（物理删除）", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return 0;
        int doneA = SeatR342.PurgeAttendanceBefore(_attendance, cutoff);
        int doneR = SeatR342.PurgeReviewsBefore(_reviews, cutoff);
        SeatR342.PurgeDrawBefore(_draw, cutoff);
        ResolveSessionAndRecorder();
        Save("清理超期记录");
        return doneA * 10000 + doneR;
    }

    // =====================================================================
    // 记录管理窗口（考勤 / 点评两个页签）
    // =====================================================================
    // r345：记录管理筛选状态（只在当前窗口内有效，每次打开都从「全部」开始）
    internal sealed class RecFilterState
    {
        public string AttRange = "all";           // all | today | week | month | custom
        public DateTime? AttFrom, AttTo;
        public bool AttOnlyAbn;                   // 只看有异常（迟到/请假/缺勤）的节
        public string AttKeyword = "";            // 搜索：科目 / 记录人 / 日期
        public string AttStudentId = "";          // 按学生找有异常的节
        public string AttStuKeyword = "";         // 右侧学生：姓名 / 学号
        public bool AttStuOnlyNon;                // 右侧学生：只看非出勤
        public string RevKind = "all";            // all | praise | reminder
        public bool RevDeleted;                   // 显示已删除
        public string RevRange = "all";
        public DateTime? RevFrom, RevTo;
        public string RevKeyword = "";            // 搜索：学生 / 标签 / 内容 / 记录人
        public string RevRecorder = "";           // 记录人
        public bool AnyAtt => AttRange != "all" || AttOnlyAbn || AttKeyword.Trim().Length > 0 || AttStudentId.Length > 0 || AttStuKeyword.Trim().Length > 0 || AttStuOnlyNon;
        public bool AnyRev => RevKind != "all" || RevDeleted || RevRange != "all" || RevKeyword.Trim().Length > 0 || RevRecorder.Length > 0;
        public void ResetAtt() { AttRange = "all"; AttFrom = AttTo = null; AttOnlyAbn = false; AttKeyword = ""; AttStudentId = ""; AttStuKeyword = ""; AttStuOnlyNon = false; }
        public void ResetRev() { RevKind = "all"; RevDeleted = false; RevRange = "all"; RevFrom = RevTo = null; RevKeyword = ""; RevRecorder = ""; }
    }

    internal Action? DiagRecFilterProbe;
    internal Action? DiagRecRebuild;
    internal Action<string>? DiagRecSetTab;
    internal RecFilterState? DiagRecFilter;
    internal int DiagRecAttSessions;
    internal int DiagRecRevCount;
    internal AttendanceFile DiagAttendance => _attendance;
    internal ReviewsFile DiagReviews => _reviews;

    void OpenRecordManager()
    {
        var w = new Window
        {
            Title = "记录管理", Width = 960, Height = 660, MinWidth = 780, MinHeight = 540, Owner = OwnerWin,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = SeatUi.Surface,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"), ResizeMode = ResizeMode.CanResize
        };
        var root = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string tab = "att";              // att | rev
        string selKey = "";              // 选中的考勤节次
        var flt = new RecFilterState();
        _recSelSessions.Clear();
        _recSelStudents.Clear();
        _recSelReviews.Clear();

        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("记录管理", 18, true, SeatUi.Ink));
        var cutoff = SemesterCutoffNow();
        head.Children.Add(SeatUi.Lbl(
            $"考勤与点评记录只存本机。点评删除为逻辑删除（可恢复）；一学期前的记录（本学期起 {cutoff:yyyy-MM-dd}）请导出备份后清理（物理删除）。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(tabRow);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var body = new Grid();
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // footer
        var foot = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var footHint = SeatUi.Lbl("", 11, false, SeatUi.Hint);
        footHint.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(footHint, 0);
        foot.Children.Add(footHint);
        var bClean = SeatUi.Btn("清理超期记录…", 32, pad: 14);
        bClean.Margin = new Thickness(0, 0, 8, 0);
        bClean.Click += (_, _) =>
        {
            int code = CleanupOverdueRecords(w);
            if (code > 0) { footHint.Text = "已清理超期记录（物理删除，不可恢复）"; Rebuild(); }
        };
        Grid.SetColumn(bClean, 1);
        foot.Children.Add(bClean);
        var bClose = SeatUi.Btn("关闭", 32, true, 20);
        bClose.Click += (_, _) => w.Close();
        Grid.SetColumn(bClose, 2);
        foot.Children.Add(bClose);
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        void RebuildTabs()
        {
            tabRow.Children.Clear();
            foreach (var (key, label) in new[] { ("att", $"考勤记录（{_attendance.Sessions.Count} 节）"), ("rev", $"点评记录（{_reviews.Events.Count(e => !e.Revoked)} 条有效）") })
            {
                string k = key;
                bool on = tab == k;
                var b = new Button
                {
                    Content = label, Height = 34, Padding = new Thickness(16, 0, 16, 0), FontSize = 13.5,
                    FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, Cursor = Cursors.Hand, FocusVisualStyle = null,
                    Style = SeatUi.FlatBtnStyle(8), Margin = new Thickness(0, 0, 8, 0),
                    Background = on ? SeatUi.PrimarySoft : SeatUi.Paper, Foreground = on ? SeatUi.PrimaryDark : SeatUi.Body,
                    BorderBrush = on ? SeatUi.PrimaryBorder : SeatUi.Line, BorderThickness = new Thickness(1)
                };
                b.Click += (_, _) => { tab = k; Rebuild(); };
                tabRow.Children.Add(b);
            }
        }

        void Rebuild()
        {
            RebuildTabs();
            body.Children.Clear();
            if (tab == "att") body.Children.Add(BuildAttendanceTab(w, () => selKey, k => { selKey = k; }, Rebuild, flt));
            else body.Children.Add(BuildReviewTab(w, Rebuild, flt));
            int oa = SeatR342.OverdueSessions(_attendance, SemesterCutoffNow()).Count;
            int orv = SeatR342.OverdueReviews(_reviews, SemesterCutoffNow()).Count;
            footHint.Text = oa + orv > 0
                ? $"有 {oa} 节考勤、{orv} 条点评早于本学期起（{SemesterCutoffNow():yyyy-MM-dd}）：请先导出备份，再清理"
                : "没有超过一学期的记录";
        }

        DiagRecFilter = flt;
        DiagRecRebuild = () => Rebuild();
        DiagRecSetTab = k => { tab = k; Rebuild(); };

        w.Closed += (_, _) => { try { RenderAll(); } catch { } };
        w.Content = root;
        Rebuild();
        if (DiagRecordManagerAutoClose)
        {
            // 诊断：自动构建两个页签（含筛选脚本）后关闭，不阻塞无人值守检查
            w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -3000; w.Top = -3000;
            w.Loaded += (_, _) => w.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    tab = "rev"; flt.RevDeleted = true; Rebuild();
                    tab = "att"; flt.RevDeleted = false; Rebuild();
                    DiagRecFilterProbe?.Invoke();
                }
                catch (Exception ex) { DiagRecordManagerError = ex.ToString(); }
                finally { try { w.Close(); } catch { } }
            }), DispatcherPriority.Background);
        }
        w.ShowDialog();
    }

    static int AttRank(string status) => status switch { "late" => 1, "leave" => 2, "absent" => 3, _ => 0 };

    /// <summary>r345：筛选 chip（时间 / 点评类型）。</summary>
    static Button FilterChip(string text, bool on, double height = 26, double fontSize = 11.5)
    {
        return new Button
        {
            Content = text, Height = height, Padding = new Thickness(9, 0, 9, 0), FontSize = fontSize, Margin = new Thickness(0, 0, 5, 0),
            Cursor = Cursors.Hand, FocusVisualStyle = null, Style = SeatUi.FlatBtnStyle(6),
            FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
            Background = on ? SeatUi.PrimarySoft : SeatUi.Paper,
            Foreground = on ? SeatUi.PrimaryDark : SeatUi.Body,
            BorderBrush = on ? SeatUi.PrimaryBorder : SeatUi.Line, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>r345：时间筛选（全部 / 今天 / 本周 / 本月 / 自定义…），考勤与点评共用。</summary>
    StackPanel BuildTimeChips(Window w, string range, DateTime? cf, DateTime? ct, Action<string, DateTime?, DateTime?> apply, Action rebuild)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(SeatUi.Lbl("时间：", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 3, 0)));
        foreach (var (key, label) in new[] { ("all", "全部"), ("today", "今天"), ("week", "本周"), ("month", "本月") })
        {
            string k = key;
            var b = FilterChip(label, range == k);
            b.Click += (_, _) => { if (range == k) return; apply(k, null, null); rebuild(); };
            sp.Children.Add(b);
        }
        bool customOn = range == "custom";
        string customLabel = customOn && cf.HasValue && ct.HasValue
            ? (cf.Value.Year == ct.Value.Year ? $"{cf.Value:MM-dd}~{ct.Value:MM-dd}" : $"{cf.Value:yyyy-MM-dd}~{ct.Value:yyyy-MM-dd}")
            : "自定义…";
        var bCustom = FilterChip(customLabel, customOn);
        bCustom.ToolTip = "自定义起止日期（含当天）";
        bCustom.Click += (_, _) =>
        {
            var r = SeatDateRangeDialog.Ask(w, cf ?? DateTime.Today.AddDays(-6), ct ?? DateTime.Today, "筛选时间范围", "确定");
            if (r == null) return;
            apply("custom", r.Value.From, r.Value.To);
            rebuild();
        };
        sp.Children.Add(bCustom);
        return sp;
    }

    UIElement BuildAttFilterStrip(Window w, RecFilterState f, Action rebuild, Action renderBody)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };

        // 时间
        var chips = BuildTimeChips(w, f.AttRange, f.AttFrom, f.AttTo, (r, a, b) => { f.AttRange = r; f.AttFrom = a; f.AttTo = b; }, rebuild);
        chips.Margin = new Thickness(0, 0, 10, 4);
        wrap.Children.Add(chips);

        // 只看有异常
        var cbAbn = new CheckBox
        {
            Content = "只看有异常", IsChecked = f.AttOnlyAbn, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 4), Cursor = Cursors.Hand, ToolTip = "只看含 迟到 / 请假 / 缺勤 的节"
        };
        cbAbn.Click += (_, _) => { f.AttOnlyAbn = cbAbn.IsChecked == true; rebuild(); };
        wrap.Children.Add(cbAbn);

        // 按学生找有异常的节（+ 该生在当前时间范围内的 请假 / 迟到 / 缺勤 次数）
        var stuWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 4) };
        stuWrap.Children.Add(SeatUi.Lbl("学生：", 11.5, false, SeatUi.Muted));
        var stuSorted = _roster.ActiveStudents
            .Where(s => !string.IsNullOrWhiteSpace(s.StudentId))
            .OrderBy(s => s.Name ?? "", RecNameComparer).ThenBy(s => s.StudentNo ?? "", StringComparer.Ordinal).ToList();
        var cbStu = new ComboBox
        {
            Height = 26, FontSize = 11.5, MinWidth = 100, MaxWidth = 150, VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "按学生找有异常的节（迟到 / 请假 / 缺勤）；右侧次数按当前时间筛选统计"
        };
        cbStu.Items.Add("全部学生");
        int selIdx = 0;
        for (int i = 0; i < stuSorted.Count; i++)
        {
            var s0 = stuSorted[i];
            cbStu.Items.Add((string.IsNullOrWhiteSpace(s0.StudentNo) ? "" : s0.StudentNo + " ") + s0.Name);
            if (s0.StudentId == f.AttStudentId) selIdx = i + 1;
        }
        cbStu.SelectedIndex = selIdx;
        cbStu.SelectionChanged += (_, _) =>
        {
            int i = cbStu.SelectedIndex;
            string id = i <= 0 || i - 1 >= stuSorted.Count ? "" : stuSorted[i - 1].StudentId;
            if (id == f.AttStudentId) return;
            f.AttStudentId = id;
            rebuild();
        };
        stuWrap.Children.Add(cbStu);
        if (f.AttStudentId.Length > 0)
        {
            var tl = SeatRecordFilters.StudentAbnormalTally(_attendance.Sessions, f.AttStudentId, f.AttRange, f.AttFrom, f.AttTo);
            string nm = SeatService.DisplayName(_roster, f.AttStudentId);
            var tally = SeatUi.Lbl($"{nm}：请假 {tl.Leave} · 迟到 {tl.Late} · 缺勤 {tl.Absent}", 11.5, true, SeatUi.PrimaryDark, margin: new Thickness(7, 0, 0, 0));
            tally.ToolTip = "统计范围＝当前时间筛选内的全部节次";
            stuWrap.Children.Add(tally);
        }
        wrap.Children.Add(stuWrap);

        // 搜索（科目 / 记录人 / 日期）
        var searchWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 4) };
        searchWrap.Children.Add(SeatUi.Lbl("搜索：", 11.5, false, SeatUi.Muted));
        var tbKey = new TextBox
        {
            Width = 122, Height = 26, FontSize = 11.5, Text = f.AttKeyword, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 2, 5, 2), ToolTip = "匹配 科目 / 记录人 / 日期（如 数学、张老师、12-26）"
        };
        var cnt = SeatUi.Lbl("", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 0, 4));
        cnt.VerticalAlignment = VerticalAlignment.Center;
        void UpdateCount()
        {
            int shown = SeatRecordFilters.AttendanceSessions(_attendance.Sessions, f).Count;
            cnt.Text = $"筛选后 {shown} 节 / 共 {_attendance.Sessions.Count} 节";
            cnt.Foreground = f.AnyAtt ? SeatUi.PrimaryDark : SeatUi.Muted;
        }
        tbKey.TextChanged += (_, _) =>
        {
            f.AttKeyword = tbKey.Text;
            renderBody();
            UpdateCount();
        };
        searchWrap.Children.Add(tbKey);
        wrap.Children.Add(searchWrap);

        var bClear = SeatUi.Btn("清空筛选", 26, pad: 10);
        bClear.FontSize = 11.5; bClear.Margin = new Thickness(0, 0, 10, 4);
        bClear.IsEnabled = f.AnyAtt;
        bClear.ToolTip = "清空本页的 时间 / 只看有异常 / 学生 / 搜索 / 右侧学生筛选";
        bClear.Click += (_, _) => { f.ResetAtt(); _recSelStudents.Clear(); rebuild(); };
        wrap.Children.Add(bClear);

        UpdateCount();
        wrap.Children.Add(cnt);
        return wrap;
    }

    UIElement BuildAttendanceTab(Window w, Func<string> getSel, Action<string> setSel, Action rebuild, RecFilterState f)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var host = new Grid();
        Grid.SetRow(host, 1);
        root.Children.Add(host);

        void RenderBody()
        {
            host.Children.Clear();
            host.Children.Add(BuildAttBody(w, getSel, setSel, rebuild, f));
        }
        var strip = (FrameworkElement)BuildAttFilterStrip(w, f, rebuild, RenderBody);
        Grid.SetRow(strip, 0);
        root.Children.Add(strip);
        RenderBody();
        return root;
    }

    UIElement BuildAttBody(Window w, Func<string> getSel, Action<string> setSel, Action rebuild, RecFilterState f)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ================= 左：节次列表（可勾选多节批量删除） =================
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var leftBar = new Grid { Margin = new Thickness(0, 0, 8, 6) };
        leftBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var leftInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
        leftInfo.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(leftInfo, 0);
        leftBar.Children.Add(leftInfo);
        var bSelAll = SeatUi.Btn("全选", 26, pad: 9);
        bSelAll.FontSize = 11.5;
        bSelAll.Margin = new Thickness(0, 0, 5, 0);
        bSelAll.ToolTip = "只勾选当前筛选出的节次";
        Grid.SetColumn(bSelAll, 1);
        leftBar.Children.Add(bSelAll);
        var bDelSel = SeatUi.Btn("删除选中", 26, pad: 9);
        bDelSel.FontSize = 11.5;
        bDelSel.Foreground = SeatUi.Danger;
        bDelSel.BorderBrush = SeatUi.DangerBorder;
        Grid.SetColumn(bDelSel, 2);
        leftBar.Children.Add(bDelSel);
        Grid.SetRow(leftBar, 0);
        leftGrid.Children.Add(leftBar);

        var sessions = SeatRecordFilters.AttendanceSessions(_attendance.Sessions, f);
        DiagRecAttSessions = sessions.Count;
        string sel = getSel();
        if (sessions.Count > 0 && sessions.All(s => s.SessionKey != sel)) sel = sessions[0].SessionKey;
        // 只保留仍存在的节次勾选（被筛选隐藏的节次自动取消勾选，防止误删）
        _recSelSessions.RemoveWhere(k => sessions.All(s => s.SessionKey != k));

        var list = new StackPanel();
        if (sessions.Count == 0)
            list.Children.Add(SeatUi.Lbl(_attendance.Sessions.Count == 0 ? "还没有任何考勤记录。" : "当前筛选下没有考勤节次 —— 点上方「清空筛选」看全部。",
                12, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
        foreach (var s0 in sessions)
        {
            var s = s0;
            int cp = 0, cl = 0, cv = 0, ca = 0;
            foreach (var st in _roster.ActiveStudents)
            {
                string stt = s.Records.TryGetValue(st.StudentId, out var r) ? r.Status : "present";
                switch (stt) { case "late": cl++; break; case "leave": cv++; break; case "absent": ca++; break; default: cp++; break; }
            }
            bool cur = s.SessionKey == sel;
            var cardRow = new Grid();
            cardRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var chk = new CheckBox
            {
                IsChecked = _recSelSessions.Contains(s.SessionKey), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0), Cursor = Cursors.Hand, FocusVisualStyle = null,
                ToolTip = "勾选本节后可用上方「删除选中」批量删除"
            };
            chk.Click += (_, _) =>
            {
                if (chk.IsChecked == true) _recSelSessions.Add(s.SessionKey); else _recSelSessions.Remove(s.SessionKey);
                RefreshLeftSel();
            };
            Grid.SetColumn(chk, 0);
            cardRow.Children.Add(chk);
            var left = new StackPanel();
            left.Children.Add(SeatUi.Lbl($"{s.Date} · 第 {s.Period} 节{(string.IsNullOrWhiteSpace(s.Subject) ? "" : "（" + s.Subject + "）")}", 12.5, true, SeatUi.Ink));
            left.Children.Add(SeatUi.Lbl($"出勤 {cp} · 迟到 {cl} · 请假 {cv} · 缺勤 {ca}", 10.5, false, SeatUi.Muted, margin: new Thickness(0, 2, 0, 0)));
            left.Children.Add(SeatUi.Lbl($"记录人：{s.CurrentRecorder.Display}", 10.5, false, SeatUi.Muted, margin: new Thickness(0, 1, 0, 0)));
            Grid.SetColumn(left, 1);
            cardRow.Children.Add(left);
            var card = new Border
            {
                Background = cur ? SeatUi.PrimarySoft : SeatUi.Paper, BorderBrush = cur ? SeatUi.PrimaryBorder : SeatUi.Line,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 8, 7), Cursor = Cursors.Hand, Child = cardRow,
                Tag = "rec-session:" + s.SessionKey
            };
            string sk = s.SessionKey;
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (getSel() == sk) return;
                setSel(sk);
                _recSelStudents.Clear();
                rebuild();
            };
            list.Children.Add(card);
        }
        var lsv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
        Grid.SetRow(lsv, 1);
        leftGrid.Children.Add(lsv);
        Grid.SetColumn(leftGrid, 0);
        grid.Children.Add(leftGrid);

        void RefreshLeftSel()
        {
            int n = _recSelSessions.Count;
            leftInfo.Text = n > 0 ? $"已选 {n} 节" : $"列出 {sessions.Count} 节";
            bDelSel.IsEnabled = n > 0;
            bSelAll.Content = n == sessions.Count && sessions.Count > 0 ? "取消全选" : "全选";
        }
        bSelAll.Click += (_, _) =>
        {
            bool all = sessions.Count > 0 && sessions.All(s => _recSelSessions.Contains(s.SessionKey));
            if (all) _recSelSessions.Clear();
            else foreach (var s in sessions) _recSelSessions.Add(s.SessionKey);
            rebuild();
        };
        bDelSel.Click += (_, _) =>
        {
            var keys = _recSelSessions.ToList();
            if (keys.Count == 0) return;
            if (MessageBox.Show(w, $"删除选中的 {keys.Count} 节考勤记录？\n\n删除后不可「撤销」一步回退（数据备份仍保留），建议先导出。", "批量删除考勤记录",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (var k in keys)
            {
                var ss = _attendance.Sessions.FirstOrDefault(x => x.SessionKey == k);
                if (ss != null) _attendance.Sessions.Remove(ss);
            }
            if (keys.Contains(SeatService.DateKey(_date) + "|" + _period)) ResolveSessionAndRecorder();
            _recSelSessions.Clear();
            _recSelStudents.Clear();
            setSel("");
            Save($"批量删除考勤记录 {keys.Count} 节");
            rebuild();
        };

        // ================= 右：选中节次详情（全部学生 + 批量编辑） =================
        var rightGrid = new Grid { Margin = new Thickness(2, 0, 0, 0) };
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var selS = sessions.FirstOrDefault(s => s.SessionKey == sel);
        if (selS == null)
        {
            var emptyHint = SeatUi.Lbl(sessions.Count == 0 && _attendance.Sessions.Count > 0
                ? "当前筛选下没有考勤节次。"
                : "左侧选择一节考勤记录后，可逐生修改状态、批量设为、批量清除记录、改记录人或删除本节。",
                12, false, SeatUi.Muted, wrap: TextWrapping.Wrap);
            Grid.SetRow(emptyHint, 0);
            rightGrid.Children.Add(emptyHint);
            Grid.SetColumn(rightGrid, 1);
            grid.Children.Add(rightGrid);
            RefreshLeftSel();
            return grid;
        }

        var sess = selS;
        var headRow = new Grid();
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleSp = new StackPanel();
        titleSp.Children.Add(SeatUi.Lbl($"{sess.Date} · 第 {sess.Period} 节{(string.IsNullOrWhiteSpace(sess.Subject) ? "" : "（" + sess.Subject + "）")}", 14, true, SeatUi.Ink));
        titleSp.Children.Add(SeatUi.Lbl($"记录人：{sess.CurrentRecorder.Display}（{sess.CurrentRecorder.Detail}） · 课表任课老师：{sess.RecorderDefault.TimetableTeacher}", 11, false, SeatUi.Muted, margin: new Thickness(0, 2, 0, 0)));
        Grid.SetColumn(titleSp, 0);
        headRow.Children.Add(titleSp);
        var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var bRec = SeatUi.Btn("改记录人…", 28, pad: 10);
        bRec.Margin = new Thickness(0, 0, 6, 0);
        bRec.Click += (_, _) =>
        {
            var (teachers, avs) = RecorderCandidates();
            string ctx = $"{sess.Date} 第 {sess.Period} 节 · {sess.Subject} · 课表任课老师：{sess.RecorderDefault.TimetableTeacher}";
            var r = SeatDialogs.AskRecorder(w, sess.CurrentRecorder, ctx, teachers, avs);
            if (r == null) return;
            sess.RecorderManual = r.Source == "manual" ? r : null;
            Save("改考勤记录人");
            rebuild();
        };
        acts.Children.Add(bRec);
        var bDel = SeatUi.Btn("删除本节", 28, pad: 10);
        bDel.Foreground = SeatUi.Danger;
        bDel.BorderBrush = SeatUi.DangerBorder;
        bDel.Click += (_, _) =>
        {
            if (MessageBox.Show(w, $"删除 {sess.Date} 第 {sess.Period} 节的考勤记录？\n删除后不可「撤销」一步回退（数据备份仍保留），建议先导出。", "删除考勤记录",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            _attendance.Sessions.Remove(sess);
            ResolveSessionAndRecorder();
            _recSelStudents.Clear();
            setSel("");
            Save("删除考勤记录");
            rebuild();
        };
        acts.Children.Add(bDel);
        Grid.SetColumn(acts, 1);
        headRow.Children.Add(acts);
        Grid.SetRow(headRow, 0);
        rightGrid.Children.Add(headRow);

        // 批量编辑工具条
        var bulk = new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 8, 0, 6)
        };
        var bulkSp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bulk.Child = bulkSp;
        var stuInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
        stuInfo.VerticalAlignment = VerticalAlignment.Center;
        stuInfo.Margin = new Thickness(0, 0, 8, 0);
        bulkSp.Children.Add(stuInfo);
        var bAllStu = SeatUi.Btn("全选学生", 26, pad: 9);
        bAllStu.FontSize = 11.5; bAllStu.Margin = new Thickness(0, 0, 4, 0);
        bAllStu.ToolTip = "只勾选当前列出的学生（受「筛学生」与「只看非出勤」限制）";
        bulkSp.Children.Add(bAllStu);
        var bNoneStu = SeatUi.Btn("清空", 26, pad: 9);
        bNoneStu.FontSize = 11.5; bNoneStu.Margin = new Thickness(0, 0, 10, 0);
        bulkSp.Children.Add(bNoneStu);
        bulkSp.Children.Add(SeatUi.Lbl("批量设为：", 11.5, false, SeatUi.Body, margin: new Thickness(0, 0, 4, 0)));
        var bBulk = new List<Button>();
        foreach (var (key, label) in new[] { ("present", "出勤"), ("late", "迟到"), ("leave", "请假"), ("absent", "缺勤") })
        {
            string k = key;
            var b = SeatUi.Btn(label, 26, pad: 10);
            b.FontSize = 11.5; b.Margin = new Thickness(0, 0, 4, 0);
            b.Click += (_, _) =>
            {
                var ids = _recSelStudents.ToList();
                if (ids.Count == 0) return;
                foreach (var id in ids)
                    SeatService.SetAttendanceStatus(_attendance, sess, id, k, sess.CurrentRecorder, "记录管理中批量修改");
                Save($"批量设为{label} {ids.Count} 人");
                rebuild();
            };
            bulkSp.Children.Add(b);
            bBulk.Add(b);
        }
        var bClearRec = SeatUi.Btn("清除所选记录", 26, pad: 10);
        bClearRec.FontSize = 11.5;
        bClearRec.Foreground = SeatUi.Danger;
        bClearRec.BorderBrush = SeatUi.DangerBorder;
        bClearRec.ToolTip = "删除所选学生的本节考勤记录（回到未记录状态；导出与展示仍按出勤）";
        bClearRec.Margin = new Thickness(6, 0, 0, 0);
        bClearRec.Click += (_, _) =>
        {
            var ids = _recSelStudents.ToList();
            if (ids.Count == 0) return;
            if (MessageBox.Show(w, $"删除所选 {ids.Count} 名学生的本节考勤记录（回到未记录状态）？\n已手改的修订历史也会一并删除。", "清除所选记录",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (var id in ids) sess.Records.Remove(id);
            _recSelStudents.Clear();
            Save($"清除考勤记录 {ids.Count} 人");
            rebuild();
        };
        bulkSp.Children.Add(bClearRec);
        Grid.SetRow(bulk, 1);
        rightGrid.Children.Add(bulk);

        // r345：右侧学生筛选（姓名 / 学号 + 只看非出勤）
        var stuBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        stuBar.Children.Add(SeatUi.Lbl("筛学生：", 11.5, false, SeatUi.Muted));
        var tbStu = new TextBox
        {
            Width = 128, Height = 26, FontSize = 11.5, Text = f.AttStuKeyword, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 2, 5, 2), ToolTip = "按 姓名 / 学号 筛选下方学生"
        };
        var cbNon = new CheckBox
        {
            Content = "只看非出勤", IsChecked = f.AttStuOnlyNon, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), Cursor = Cursors.Hand
        };
        var stuListInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Hint, margin: new Thickness(10, 0, 0, 0));
        stuBar.Children.Add(tbStu);
        stuBar.Children.Add(cbNon);
        stuBar.Children.Add(stuListInfo);
        Grid.SetRow(stuBar, 2);
        rightGrid.Children.Add(stuBar);

        // 学生行（非出勤在前；出勤学生按姓名拼音排序排在后面；受右侧学生筛选限制）
        var rows = new StackPanel();
        var ordered = new List<SeatStudent>();
        int nonPresentShown = 0;
        bool guard = false;

        void RefreshStuSel()
        {
            int n = _recSelStudents.Count(k => ordered.Any(st => st.StudentId == k));
            stuInfo.Text = n > 0 ? $"已选 {n} 人" : $"共 {ordered.Count} 人";
            bAllStu.Content = n == ordered.Count && ordered.Count > 0 ? "取消全选" : "全选学生";
            foreach (var b in bBulk) b.IsEnabled = n > 0;
            bClearRec.IsEnabled = n > 0;
            stuListInfo.Text = ordered.Count == 0 ? "" : (nonPresentShown > 0 ? $"非出勤 {nonPresentShown} 人 · 共 {ordered.Count} 人" : $"共 {ordered.Count} 人");
        }

        void AddSection(string text)
        {
            rows.Children.Add(SeatUi.Lbl(text, 11, false, SeatUi.Hint, margin: new Thickness(2, rows.Children.Count == 0 ? 0 : 8, 0, 4)));
        }

        void RenderStuList()
        {
            string kw = (f.AttStuKeyword ?? "").Trim();
            ordered = _roster.ActiveStudents
                .Where(st =>
                {
                    string status = sess.Records.TryGetValue(st.StudentId, out var rr) ? rr.Status : "present";
                    if (f.AttStuOnlyNon && AttRank(status) == 0) return false;
                    if (kw.Length > 0)
                    {
                        string hay = (st.Name ?? "") + " " + (st.StudentNo ?? "") + " " + st.StudentId;
                        if (hay.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) return false;
                    }
                    return true;
                })
                .OrderBy(st => AttRank(sess.Records.TryGetValue(st.StudentId, out var r1) ? r1.Status : "present"))
                .ThenBy(st => st.Name ?? "", RecNameComparer)
                .ThenBy(st => st.StudentNo ?? "", StringComparer.Ordinal)
                .ToList();
            _recSelStudents.RemoveWhere(id => ordered.All(st => st.StudentId != id));
            DiagRecAttRows = ordered.Select(st => (st.Name ?? "", sess.Records.TryGetValue(st.StudentId, out var r9) ? r9.Status : "present")).ToList();
            nonPresentShown = ordered.Count(st => AttRank(sess.Records.TryGetValue(st.StudentId, out var r0) ? r0.Status : "present") != 0);
            rows.Children.Clear();
            bool sectionAdded = false;
            guard = false;
            foreach (var st in ordered)
            {
                string sid = st.StudentId;
                string curStatus = sess.Records.TryGetValue(sid, out var rec) ? rec.Status : "present";
                int rank = AttRank(curStatus);
                if (rank == 0 && !sectionAdded)
                {
                    AddSection(nonPresentShown > 0
                        ? $"出勤学生（{ordered.Count - nonPresentShown} 人，按姓名拼音排序）"
                        : $"全部出勤（{ordered.Count} 人，按姓名拼音排序）");
                    sectionAdded = true;
                }
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
                var chk = new CheckBox
                {
                    IsChecked = _recSelStudents.Contains(sid), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, FocusVisualStyle = null
                };
                chk.Click += (_, _) =>
                {
                    if (chk.IsChecked == true) _recSelStudents.Add(sid); else _recSelStudents.Remove(sid);
                    RefreshStuSel();
                };
                Grid.SetColumn(chk, 0);
                row.Children.Add(chk);
                var nm = SeatUi.Lbl(string.IsNullOrEmpty(st.StudentNo) ? st.Name : $"{st.StudentNo} · {st.Name}", 12.5, false, rank == 0 ? SeatUi.Ink : SeatUi.PrimaryDark);
                nm.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(nm, 1);
                row.Children.Add(nm);
                var cb = new ComboBox { Height = 26, FontSize = 12.5 };
                foreach (var t in new[] { "出勤", "迟到", "请假", "缺勤" }) cb.Items.Add(t);
                cb.SelectedIndex = curStatus switch { "late" => 1, "leave" => 2, "absent" => 3, _ => 0 };
                cb.SelectionChanged += (_, _) =>
                {
                    if (!guard) return; // r345：构建期（guard=false）不响应；建好后 guard=true 才真正保存修改
                    string ns = cb.SelectedIndex switch { 1 => "late", 2 => "leave", 3 => "absent", _ => "present" };
                    if (ns == curStatus) return;
                    SeatService.SetAttendanceStatus(_attendance, sess, sid, ns, sess.CurrentRecorder, "记录管理中修改");
                    Save("修改考勤记录");
                    w.Dispatcher.BeginInvoke(new Action(rebuild), DispatcherPriority.Background);
                };
                Grid.SetColumn(cb, 2);
                row.Children.Add(cb);
                int revs = sess.Records.TryGetValue(sid, out var r2) ? r2.Revisions.Count : 0;
                var tag = SeatUi.Lbl(revs > 1 ? $"手改 {revs - 1} 次" : "", 10.5, false, SeatUi.Hint);
                tag.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(tag, 3);
                row.Children.Add(tag);
                var wrap2 = new Border { Child = row, Padding = new Thickness(8, 5, 8, 5), CornerRadius = new CornerRadius(7), Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 2) };
                rows.Children.Add(wrap2);
            }
            guard = true;
            if (ordered.Count == 0)
                rows.Children.Add(SeatUi.Lbl(_roster.ActiveStudents.Count == 0 ? "名单为空。" : "没有符合条件的学生 —— 清空「筛学生」或取消「只看非出勤」看全部。",
                    12, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(4, 8, 0, 0)));
            RefreshStuSel();
        }

        tbStu.TextChanged += (_, _) => { f.AttStuKeyword = tbStu.Text; RenderStuList(); };
        cbNon.Click += (_, _) => { f.AttStuOnlyNon = cbNon.IsChecked == true; RenderStuList(); };

        bAllStu.Click += (_, _) =>
        {
            int n = _recSelStudents.Count(k => ordered.Any(st => st.StudentId == k));
            bool all = ordered.Count > 0 && n == ordered.Count;
            if (all) _recSelStudents.Clear();
            else foreach (var st in ordered) _recSelStudents.Add(st.StudentId);
            rebuild();
        };
        bNoneStu.Click += (_, _) => { _recSelStudents.Clear(); rebuild(); };

        var rsv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = rows, Padding = new Thickness(0, 0, 8, 0)
        };
        Grid.SetRow(rsv, 3);
        rightGrid.Children.Add(rsv);
        Grid.SetColumn(rightGrid, 1);
        grid.Children.Add(rightGrid);
        RenderStuList();
        RefreshLeftSel();
        return grid;
    }

    UIElement BuildReviewTab(Window w, Action rebuild, RecFilterState f)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 类型 + 已删除 + 计数
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 时间 + 记录人 + 搜索
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var host = new Grid();
        Grid.SetRow(host, 2);
        root.Children.Add(host);

        // ===== 第 1 行：类型 / 显示已删除 / 清空筛选 / 计数 =====
        var row1 = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (key, label) in new[] { ("all", "全部"), ("praise", "表扬"), ("reminder", "提醒") })
        {
            string k = key;
            var b = FilterChip(label, f.RevKind == k, 28, 12);
            b.Padding = new Thickness(12, 0, 12, 0);
            b.Click += (_, _) => { if (f.RevKind == k) return; f.RevKind = k; rebuild(); };
            row1.Children.Add(b);
        }
        var cbDel = new CheckBox
        {
            Content = "显示已删除（逻辑删除，可恢复）", IsChecked = f.RevDeleted, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 0), Cursor = Cursors.Hand
        };
        cbDel.Click += (_, _) => { f.RevDeleted = cbDel.IsChecked == true; rebuild(); };
        row1.Children.Add(cbDel);
        var bClear = SeatUi.Btn("清空筛选", 26, pad: 10);
        bClear.FontSize = 11.5; bClear.Margin = new Thickness(0, 0, 10, 0);
        bClear.IsEnabled = f.AnyRev;
        bClear.ToolTip = "清空本页的 类型 / 显示已删除 / 时间 / 记录人 / 搜索";
        bClear.Click += (_, _) => { f.ResetRev(); rebuild(); };
        row1.Children.Add(bClear);
        var revCnt = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
        revCnt.VerticalAlignment = VerticalAlignment.Center;
        row1.Children.Add(revCnt);
        Grid.SetRow(row1, 0);
        root.Children.Add(row1);

        // ===== 第 2 行：时间 + 记录人 + 搜索 =====
        var row2 = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var chips = BuildTimeChips(w, f.RevRange, f.RevFrom, f.RevTo, (r, a, b) => { f.RevRange = r; f.RevFrom = a; f.RevTo = b; }, rebuild);
        chips.Margin = new Thickness(0, 0, 10, 4);
        row2.Children.Add(chips);

        var recWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 4) };
        recWrap.Children.Add(SeatUi.Lbl("记录人：", 11.5, false, SeatUi.Muted));
        var recorders = SeatRecordFilters.Recorders(_reviews.Events);
        var cbRec = new ComboBox
        {
            Height = 26, FontSize = 11.5, MinWidth = 96, MaxWidth = 150, VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "按记录人筛选点评"
        };
        cbRec.Items.Add("全部记录人");
        int recIdx = 0;
        for (int i = 0; i < recorders.Count; i++)
        {
            cbRec.Items.Add(recorders[i]);
            if (recorders[i] == f.RevRecorder) recIdx = i + 1;
        }
        cbRec.SelectedIndex = recIdx;
        cbRec.SelectionChanged += (_, _) =>
        {
            string r = cbRec.SelectedIndex <= 0 || cbRec.SelectedIndex - 1 >= recorders.Count ? "" : recorders[cbRec.SelectedIndex - 1];
            if (r == f.RevRecorder) return;
            f.RevRecorder = r;
            rebuild();
        };
        recWrap.Children.Add(cbRec);
        row2.Children.Add(recWrap);

        var searchWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
        searchWrap.Children.Add(SeatUi.Lbl("搜索：", 11.5, false, SeatUi.Muted));
        var tbKey = new TextBox
        {
            Width = 158, Height = 26, FontSize = 11.5, Text = f.RevKeyword, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 2, 5, 2), ToolTip = "匹配 学生姓名 / 标签 / 内容 / 记录人"
        };
        tbKey.TextChanged += (_, _) => { f.RevKeyword = tbKey.Text; RenderList(); };
        searchWrap.Children.Add(tbKey);
        row2.Children.Add(searchWrap);
        Grid.SetRow(row2, 1);
        root.Children.Add(row2);

        List<ReviewEvent> evs = new();
        void RenderList()
        {
            evs = SeatRecordFilters.ReviewEvents(_reviews.Events, f, _roster);
            DiagRecRevCount = evs.Count;
            _recSelReviews.RemoveWhere(id => evs.All(e => e.Id != id));
            revCnt.Text = $"筛选后 {evs.Count} 条 / 共 {_reviews.Events.Count} 条";
            revCnt.Foreground = f.AnyRev ? SeatUi.PrimaryDark : SeatUi.Muted;

            var pane = new Grid();
            pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            pane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // r343：批量删除（逻辑）/ 批量恢复（只作用于筛选后可见的勾选）
            var bulkBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var revInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
            revInfo.VerticalAlignment = VerticalAlignment.Center;
            revInfo.Margin = new Thickness(0, 0, 8, 0);
            bulkBar.Children.Add(revInfo);
            var bRevAll = SeatUi.Btn("全选", 26, pad: 9);
            bRevAll.FontSize = 11.5; bRevAll.Margin = new Thickness(0, 0, 4, 0);
            bRevAll.ToolTip = "只勾选当前筛选出的点评";
            bulkBar.Children.Add(bRevAll);
            var bRevNone = SeatUi.Btn("清空", 26, pad: 9);
            bRevNone.FontSize = 11.5; bRevNone.Margin = new Thickness(0, 0, 10, 0);
            bulkBar.Children.Add(bRevNone);
            var bRevDel = SeatUi.Btn("批量删除（逻辑，可恢复）", 26, pad: 10);
            bRevDel.FontSize = 11.5; bRevDel.Margin = new Thickness(0, 0, 4, 0);
            bRevDel.Foreground = SeatUi.Danger; bRevDel.BorderBrush = SeatUi.DangerBorder;
            bulkBar.Children.Add(bRevDel);
            var bRevRestore = SeatUi.Btn("批量恢复", 26, pad: 10);
            bRevRestore.FontSize = 11.5;
            bulkBar.Children.Add(bRevRestore);
            Grid.SetRow(bulkBar, 0);
            pane.Children.Add(bulkBar);

            void RefreshRevSel()
            {
                int n = _recSelReviews.Count;
                revInfo.Text = n > 0 ? $"已选 {n} 条" : $"列出 {evs.Count} 条";
                var picked = evs.Where(e => _recSelReviews.Contains(e.Id)).ToList();
                bRevAll.Content = evs.Count > 0 && evs.All(e => _recSelReviews.Contains(e.Id)) ? "取消全选" : "全选";
                bRevDel.IsEnabled = picked.Any(e => !e.Revoked);
                bRevRestore.IsEnabled = picked.Any(e => e.Revoked);
            }
            bRevAll.Click += (_, _) =>
            {
                bool all = evs.Count > 0 && evs.All(e => _recSelReviews.Contains(e.Id));
                if (all) _recSelReviews.Clear();
                else foreach (var e in evs) _recSelReviews.Add(e.Id);
                rebuild();
            };
            bRevNone.Click += (_, _) => { _recSelReviews.Clear(); rebuild(); };
            bRevDel.Click += (_, _) =>
            {
                var ids = evs.Where(e => !e.Revoked && _recSelReviews.Contains(e.Id)).Select(e => e.Id).ToList();
                if (ids.Count == 0) return;
                if (MessageBox.Show(w, $"批量删除选中的 {ids.Count} 条点评？\n逻辑删除（可勾选「显示已删除」后恢复），不再计入得分与展示。", "批量删除点评记录",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                foreach (var id in ids) SeatService.RevokeReview(_reviews, id, _recorder.Display);
                _recSelReviews.Clear();
                Save($"批量删除点评 {ids.Count} 条（逻辑删除，可恢复）");
                rebuild();
            };
            bRevRestore.Click += (_, _) =>
            {
                var targets = evs.Where(e => e.Revoked && _recSelReviews.Contains(e.Id)).ToList();
                if (targets.Count == 0) return;
                foreach (var e in targets) { e.Revoked = false; e.RevokedAt = null; e.RevokedBy = null; }
                _recSelReviews.Clear();
                Save($"批量恢复点评 {targets.Count} 条");
                rebuild();
            };

            var list = new StackPanel();
            if (evs.Count == 0)
                list.Children.Add(SeatUi.Lbl(_reviews.Events.Count == 0 ? "还没有任何点评记录。" : "当前筛选下没有点评记录 —— 可点「清空筛选」看全部。", 12, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
            foreach (var e in evs)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var evId = e.Id;
                var chk = new CheckBox
                {
                    IsChecked = _recSelReviews.Contains(evId), VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 9, 0), Cursor = Cursors.Hand, FocusVisualStyle = null
                };
                chk.Click += (_, _) =>
                {
                    if (chk.IsChecked == true) _recSelReviews.Add(evId); else _recSelReviews.Remove(evId);
                    RefreshRevSel();
                };
                Grid.SetColumn(chk, 0);
                row.Children.Add(chk);
                var txt = new StackPanel();
                string kindTxt = e.Kind == "praise" ? "表扬" : "提醒";
                string line1 = $"{e.CreatedAt:yyyy-MM-dd HH:mm} · {SeatService.DisplayName(_roster, e.StudentId)} · {kindTxt} {(e.Points > 0 ? e.Points.ToString() : "1")} 分"
                               + (e.Tag.Length > 0 ? " · " + e.Tag : "") + (e.Revoked ? " · 已删除" : "");
                txt.Children.Add(SeatUi.Lbl(line1, 12.5, e.Revoked ? false : true, e.Revoked ? SeatUi.Hint : SeatUi.Ink));
                txt.Children.Add(SeatUi.Lbl((e.Text.Length > 0 ? e.Text : "（无内容）") + $" · 记录人：{e.Recorder.Display}" + (e.Revoked && !string.IsNullOrEmpty(e.RevokedBy) ? $" · 删除人：{e.RevokedBy}" : ""),
                    10.5, false, SeatUi.Muted, margin: new Thickness(0, 2, 0, 0)));
                Grid.SetColumn(txt, 1);
                row.Children.Add(txt);
                var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var eLocal = e;
                if (!eLocal.Revoked)
                {
                    var bEdit = SeatUi.Btn("编辑", 26, pad: 10);
                    bEdit.Margin = new Thickness(0, 0, 5, 0);
                    bEdit.Click += (_, _) =>
                    {
                        if (SeatReviewEditDialog.Ask(w, eLocal))
                        {
                            Save("编辑点评记录");
                            rebuild();
                        }
                    };
                    btns.Children.Add(bEdit);
                    var bDelRow = SeatUi.Btn("删除", 26, pad: 10);
                    bDelRow.Foreground = SeatUi.Danger;
                    bDelRow.BorderBrush = SeatUi.DangerBorder;
                    bDelRow.ToolTip = "逻辑删除：保留记录，可勾选「显示已删除」后恢复";
                    bDelRow.Click += (_, _) =>
                    {
                        if (MessageBox.Show(w, $"删除 {SeatService.DisplayName(_roster, eLocal.StudentId)} 的这条{kindTxt}点评？\n逻辑删除（可恢复），该条不再计入得分与展示。", "删除点评记录",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                        SeatService.RevokeReview(_reviews, eLocal.Id, _recorder.Display);
                        Save("删除点评记录（逻辑删除，可恢复）");
                        rebuild();
                    };
                    btns.Children.Add(bDelRow);
                }
                else
                {
                    var bUndo = SeatUi.Btn("恢复", 26, pad: 10);
                    bUndo.ToolTip = "恢复该条点评（重新计入得分与展示）";
                    bUndo.Click += (_, _) =>
                    {
                        eLocal.Revoked = false; eLocal.RevokedAt = null; eLocal.RevokedBy = null;
                        Save("恢复点评记录");
                        rebuild();
                    };
                    btns.Children.Add(bUndo);
                }
                Grid.SetColumn(btns, 2);
                row.Children.Add(btns);
                list.Children.Add(new Border
                {
                    Child = row, Background = e.Revoked ? SeatUi.Surface : SeatUi.Paper,
                    BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(11, 8, 11, 8), Opacity = e.Revoked ? 0.72 : 1.0
                });
            }
            var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
            Grid.SetRow(sv, 1);
            pane.Children.Add(sv);

            host.Children.Clear();
            host.Children.Add(pane);
            RefreshRevSel();
        }
        RenderList();
        return root;
    }
}

/// <summary>r345：记录管理筛选的纯逻辑（可脱离界面断言）。</summary>
internal static class SeatRecordFilters
{
    static (DateTime? From, DateTime? To) RangeOf(string range, DateTime? cf, DateTime? ct)
    {
        if (range == "all") return (null, null);
        if (range == "custom") return (cf?.Date, ct?.Date);
        var r = SeatR342.RangeOf(range, DateTime.Today);
        return (r.From.Date, r.To.Date);
    }

    static DateTime? ParseDate(string? s)
        => DateTime.TryParse(s ?? "", out var d) ? d.Date : (DateTime?)null;

    public static bool IsAbnStatus(string? st) => st is "late" or "leave" or "absent";

    /// <summary>考勤节次筛选：时间范围 + 只看有异常 + 按学生异常 + 关键词（科目 / 记录人 / 日期 / 节次键）。</summary>
    public static List<AttendanceSession> AttendanceSessions(IEnumerable<AttendanceSession> all, SeatPage.RecFilterState f)
    {
        var (from, to) = RangeOf(f.AttRange, f.AttFrom, f.AttTo);
        string kw = (f.AttKeyword ?? "").Trim();
        return all.Where(s =>
            {
                if (from.HasValue || to.HasValue)
                {
                    var d = ParseDate(s.Date);
                    if (!d.HasValue) return false;
                    if (from.HasValue && d.Value < from.Value) return false;
                    if (to.HasValue && d.Value > to.Value) return false;
                }
                if (f.AttOnlyAbn && !s.Records.Values.Any(r => IsAbnStatus(r.Status))) return false;
                if (f.AttStudentId.Length > 0
                    && (!s.Records.TryGetValue(f.AttStudentId, out var rr) || !IsAbnStatus(rr.Status))) return false;
                if (kw.Length > 0)
                {
                    bool hit = (s.Subject ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (s.CurrentRecorder.Display ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (s.Date ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (s.SessionKey ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hit) return false;
                }
                return true;
            })
            .OrderByDescending(s => s.Date, StringComparer.Ordinal).ThenByDescending(s => s.Period).ToList();
    }

    /// <summary>某学生在时间范围内的 迟到 / 请假 / 缺勤 次数（用于「查某学生本学期请了几次假」）。</summary>
    public static (int Late, int Leave, int Absent) StudentAbnormalTally(IEnumerable<AttendanceSession> all, string studentId, string range, DateTime? cf, DateTime? ct)
    {
        int late = 0, leave = 0, absent = 0;
        if (string.IsNullOrEmpty(studentId)) return (0, 0, 0);
        var (from, to) = RangeOf(range, cf, ct);
        foreach (var s in all)
        {
            if (from.HasValue || to.HasValue)
            {
                var d = ParseDate(s.Date);
                if (!d.HasValue) continue;
                if (from.HasValue && d.Value < from.Value) continue;
                if (to.HasValue && d.Value > to.Value) continue;
            }
            if (!s.Records.TryGetValue(studentId, out var r)) continue;
            switch (r.Status) { case "late": late++; break; case "leave": leave++; break; case "absent": absent++; break; }
        }
        return (late, leave, absent);
    }

    /// <summary>点评筛选：类型 + 显示已删除 + 时间范围 + 记录人 + 关键词（学生姓名 / 标签 / 内容 / 记录人）。</summary>
    public static List<ReviewEvent> ReviewEvents(IEnumerable<ReviewEvent> all, SeatPage.RecFilterState f, SeatRoster roster)
    {
        var (from, to) = RangeOf(f.RevRange, f.RevFrom, f.RevTo);
        string kw = (f.RevKeyword ?? "").Trim();
        return all.Where(e =>
            {
                if (f.RevKind != "all" && e.Kind != f.RevKind) return false;
                if (!f.RevDeleted && e.Revoked) return false;
                var d = e.CreatedAt.Date;
                if (from.HasValue && d < from.Value) return false;
                if (to.HasValue && d > to.Value) return false;
                if (f.RevRecorder.Length > 0 && (e.Recorder?.Display ?? "") != f.RevRecorder) return false;
                if (kw.Length > 0)
                {
                    string stu = SeatService.DisplayName(roster, e.StudentId);
                    bool hit = stu.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (e.Tag ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (e.Text ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                               || (e.Recorder?.Display ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hit) return false;
                }
                return true;
            })
            .OrderByDescending(e => e.CreatedAt).ToList();
    }

    /// <summary>点评里出现过的记录人（去重、按名称排序）。</summary>
    public static List<string> Recorders(IEnumerable<ReviewEvent> all)
        => all.Select(e => e.Recorder?.Display ?? "").Where(x => x.Length > 0).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
}

/// <summary>r342：自定义日期范围弹窗（导出用）。</summary>
internal static class SeatDateRangeDialog
{
    public static (DateTime From, DateTime To)? Ask(Window owner, DateTime from, DateTime to, string title, string okText = "导出")
    {
        var w = new Window();
        SeatUi.SetupWindow(w, title, 420, 250, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var p = new StackPanel { Margin = new Thickness(20, 14, 20, 12) };
        p.Children.Add(SeatUi.Lbl(title, 15, true));
        var dpFrom = new DatePicker { SelectedDate = from.Date, Height = 30, Margin = new Thickness(0, 10, 0, 6) };
        var dpTo = new DatePicker { SelectedDate = to.Date, Height = 30, Margin = new Thickness(0, 0, 0, 6) };
        p.Children.Add(SeatUi.Lbl("开始日期", 11.5, false, SeatUi.Muted));
        p.Children.Add(dpFrom);
        p.Children.Add(SeatUi.Lbl("结束日期（含当天）", 11.5, false, SeatUi.Muted));
        p.Children.Add(dpTo);
        var err = SeatUi.Lbl("", 11, false, SeatUi.Danger);
        p.Children.Add(err);
        var ok = SeatUi.Btn(okText, 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        var res = false;
        ok.Click += (_, _) =>
        {
            if (dpFrom.SelectedDate == null || dpTo.SelectedDate == null) { err.Text = "请选择开始与结束日期"; return; }
            if (dpFrom.SelectedDate.Value.Date > dpTo.SelectedDate.Value.Date) { err.Text = "开始日期不能晚于结束日期"; return; }
            res = true; w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        p.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = p;
        if (w.ShowDialog() != true || !res || dpFrom.SelectedDate == null || dpTo.SelectedDate == null) return null;
        return (dpFrom.SelectedDate.Value.Date, dpTo.SelectedDate.Value.Date);
    }
}

/// <summary>r342：编辑点评记录（类型 / 分值 / 标签 / 内容）。</summary>
internal static class SeatReviewEditDialog
{
    public static bool Ask(Window owner, ReviewEvent e)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "编辑点评记录", 440, 380, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var p = new StackPanel { Margin = new Thickness(20, 14, 20, 12) };
        p.Children.Add(SeatUi.Lbl("编辑点评记录", 15, true));
        var cbKind = new ComboBox { Height = 28, FontSize = 12.5, Margin = new Thickness(0, 8, 0, 6) };
        cbKind.Items.Add("表扬"); cbKind.Items.Add("提醒");
        cbKind.SelectedIndex = e.Kind == "reminder" ? 1 : 0;
        p.Children.Add(SeatUi.Lbl("类型", 11.5, false, SeatUi.Muted));
        p.Children.Add(cbKind);
        var tbPoints = new TextBox { Text = Math.Max(1, e.Points).ToString(), Height = 28, Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        p.Children.Add(SeatUi.Lbl("分值（1~10）", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 6, 0, 0)));
        p.Children.Add(tbPoints);
        var tbTag = new TextBox { Text = e.Tag, Height = 28, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(SeatUi.Lbl("标签", 11.5, false, SeatUi.Muted));
        p.Children.Add(tbTag);
        var tbText = new TextBox { Text = e.Text, Height = 28, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(SeatUi.Lbl("内容", 11.5, false, SeatUi.Muted));
        p.Children.Add(tbText);
        var ok = SeatUi.Btn("保存修改", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.Click += (_, _) =>
        {
            e.Kind = cbKind.SelectedIndex == 1 ? "reminder" : "praise";
            e.Points = int.TryParse(tbPoints.Text.Trim(), out int pts) ? Math.Clamp(pts, 1, 10) : 1;
            e.Tag = tbTag.Text.Trim();
            e.Text = tbText.Text.Trim();
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        p.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = p;
        return w.ShowDialog() == true;
    }
}
