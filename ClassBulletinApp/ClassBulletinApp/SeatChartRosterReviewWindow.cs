using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Roster;
using ScheduleCore.Seat;
using Brushes = System.Windows.Media.Brushes;

namespace ClassBulletinApp;

/// <summary>
/// 按表格 / 图片位置排座 · 名单校对：
/// 没有名单时按座位表姓名自动生成名单；已有名单时逐条校对（采用现有 / 沿用主花名册 / 新建 / 忽略）。
/// 确认后才把学生并入座位表名单并按位置排座；不会在取消时改动任何名单。
/// </summary>
internal sealed class SeatChartRosterReviewWindow : Window
{
    sealed class RowVm
    {
        public SeatChartNameDecision D = new();
        public Grid Root = null!;
        public ComboBox Combo = null!;
        public TextBox NameBox = null!;
        public TextBox NoBox = null!;
        public TextBlock Note = null!;
        public bool Loading;
        public int Index;
    }

    readonly List<SeatChartNameDecision> _decisions;
    readonly SeatRoster _seatRoster;
    readonly string _origin;
    readonly List<RowVm> _rows = new();
    readonly TextBlock _summary = SeatUi.Lbl("", 12, true, SeatUi.PrimaryDark, TextAlignment.Left, TextWrapping.Wrap);
    readonly TextBlock _subtitle = SeatUi.Lbl("", 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap);
    readonly CheckBox _writeBack = new() { Content = "排座后把新建学生同步写回主花名册（推荐）", IsChecked = true, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };

    public List<SeatChartNameDecision> ResultDecisions { get; private set; } = new();
    public List<SeatStudent> ResultNewStudents { get; private set; } = new();
    public bool WriteBackMain { get; private set; }

    static string NormKey(string? s) => ClassRosterService.NormalizeName(s);

    public SeatChartRosterReviewWindow(IList<SeatChartNameDecision> decisions, SeatRoster seatRoster, string origin,
        ClassRosterBook? mainBook, string? classKey, Window? owner)
    {
        _decisions = decisions.ToList();
        _seatRoster = seatRoster;
        _origin = string.IsNullOrWhiteSpace(origin) ? RosterConst.SourceExcel : origin;

        SeatUi.SetupWindow(this, "按表格 / 图片位置排座 · 名单校对", 1000, 660, owner);
        MinWidth = 880; MinHeight = 480;

        var root = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------- 头部 ----------
        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("名单校对", 17, true));
        int seatActive = seatRoster?.ActiveStudents.Count ?? 0;
        string cls = ClassRosterService.NormClass(string.IsNullOrWhiteSpace(classKey)
            ? (string.IsNullOrWhiteSpace(seatRoster?.ClassKey) ? seatRoster?.ClassName : seatRoster?.ClassKey)
            : classKey);
        string s = seatActive == 0
            ? $"当前没有名单：识别到 {_decisions.Count} 个姓名，确认后将按座位表里的姓名自动生成名单，并按位置自动排座。"
            : $"当前座位表已有 {seatActive} 名在册学生：识别到 {_decisions.Count} 个姓名，请逐条核对学生姓名与处理方式。";
        if (!string.IsNullOrEmpty(cls)) s += $"（班级：{cls}）";
        if ((mainBook?.Students.Count ?? 0) == 0) s += " 主花名册为空：新建学生可一并写入主花名册。";
        _subtitle.Text = s;
        head.Children.Add(_subtitle);
        var sumCard = new Border
        {
            Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 8, 0, 8)
        };
        var sumStack = new StackPanel();
        sumStack.Children.Add(_summary);
        var hint = SeatUi.Lbl("同一姓名重复出现默认只保留第一处；「疑似」表示座位表里有姓名相近的现有学生（如不是同一人请改为新建）。修改姓名后不再沿用主花名册身份。",
            11, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 3, 0, 0));
        sumStack.Children.Add(hint);
        sumCard.Child = sumStack;
        head.Children.Add(sumCard);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // ---------- 表头 ----------
        var colHead = BuildColumns(out _);
        colHead.Margin = new Thickness(10, 0, 10, 4);
        colHead.Children.Add(HeadCell("#", 0, TextAlignment.Center));
        colHead.Children.Add(HeadCell("识别文本", 1));
        colHead.Children.Add(HeadCell("处理方式", 2));
        colHead.Children.Add(HeadCell("姓名", 3));
        colHead.Children.Add(HeadCell("学号", 4));
        colHead.Children.Add(HeadCell("说明", 5));
        Grid.SetRow(colHead, 1);
        root.Children.Add(colHead);

        // ---------- 行列表 ----------
        var listPanel = new StackPanel();
        int idx = 0;
        foreach (var d in _decisions)
        {
            idx++;
            listPanel.Children.Add(BuildRow(d, idx));
        }
        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1), Padding = new Thickness(0)
        };
        sv.Content = listPanel;
        Grid.SetRow(sv, 2);
        root.Children.Add(sv);

        // ---------- 底部 ----------
        var foot = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _writeBack.Margin = new Thickness(0, 0, 0, 2);
        foot.Children.Add(_writeBack);
        foot.Children.Add(SeatUi.Lbl("主花名册是成绩中心、座位表与按位置排座共用的权威名单；关闭则只写入座位表名单（之后可在「学生花名册」里同步）。",
            11, false, SeatUi.Hint, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 0, 0, 4)));
        var ok = SeatUi.BtnKind("写入名单并排座", 34, "primary", 20);
        var cancel = SeatUi.BtnKind("取消", 34, "ghost", 18);
        ok.Click += (_, _) =>
        {
            var fresh = SeatChartRosterBootstrap.FinalizeDecisions(_decisions, _seatRoster, _origin, out var warns);
            ResultDecisions = _decisions;
            ResultNewStudents = fresh;
            WriteBackMain = _writeBack.IsChecked == true && fresh.Count > 0;
            if (warns.Count > 0)
                MessageBox.Show(this, string.Join("\n", warns.Take(12)) + (warns.Count > 12 ? $" …（共 {warns.Count} 条）" : ""),
                    "名单校对", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        foot.Children.Add(SeatUi.DialogFooter(ok, cancel));
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        Content = root;
        foreach (var r in _rows) UpdateRowVisual(r);
        UpdateSummary();
    }

    Grid BuildColumns(out int count)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        count = g.ColumnDefinitions.Count;
        return g;
    }

    static TextBlock HeadCell(string text, int col, TextAlignment align = TextAlignment.Left)
    {
        var t = SeatUi.Lbl(text, 11, true, SeatUi.Muted, align, TextWrapping.NoWrap, new Thickness(6, 0, 6, 0));
        Grid.SetColumn(t, col);
        return t;
    }

    Grid BuildRow(SeatChartNameDecision d, int index)
    {
        var vm = new RowVm { D = d, Index = index };
        var g = new Grid { Margin = new Thickness(0, 0, 0, 0), ToolTip = (d.IsZone ? (d.Zone == "podium-left" ? "讲台左侧加座" : "讲台右侧加座") + $" 第 {d.Slot} 位" : $"第 {d.R + 1} 排 · 第 {d.C + 1} 列") };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Background = index % 2 == 0 ? SeatUi.Paper : SeatUi.Surface;

        var idxLbl = SeatUi.Lbl(index.ToString(), 11.5, false, SeatUi.Hint, TextAlignment.Center);
        Grid.SetColumn(idxLbl, 0); g.Children.Add(idxLbl);

        var rawLbl = SeatUi.Lbl(d.RawText, 12.5, true, SeatUi.Ink, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(6, 0, 6, 0));
        rawLbl.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rawLbl, 1); g.Children.Add(rawLbl);

        // 处理方式
        var combo = new ComboBox { Height = 28, FontSize = 12, Margin = new Thickness(4, 4, 4, 4), VerticalContentAlignment = VerticalAlignment.Center };
        var itemNew = new ComboBoxItem { Content = d.FromMainId.Length > 0 ? "沿用主花名册" : "新建学生", Tag = "new", FontSize = 12 };
        var itemUse = new ComboBoxItem
        {
            Content = string.IsNullOrEmpty(d.UseId) ? "采用现有（无匹配）" : (d.UseLevel == "mid" ? "疑似现有：" : "采用现有：") + d.UseName,
            Tag = "use", IsEnabled = !string.IsNullOrEmpty(d.UseId), FontSize = 12
        };
        var itemIgnore = new ComboBoxItem { Content = "忽略", Tag = "ignore", FontSize = 12 };
        combo.Items.Add(itemNew); combo.Items.Add(itemUse); combo.Items.Add(itemIgnore);
        combo.SelectedIndex = d.Action == "use" ? 1 : d.Action == "ignore" ? 2 : 0;
        Grid.SetColumn(combo, 2); g.Children.Add(combo);

        // 姓名 / 学号
        var nameBox = new TextBox
        {
            Height = 28, FontSize = 12.5, Margin = new Thickness(4, 4, 4, 4), VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 0, 6, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1), Text = d.Name
        };
        Grid.SetColumn(nameBox, 3); g.Children.Add(nameBox);
        var noBox = new TextBox
        {
            Height = 28, FontSize = 12.5, Margin = new Thickness(4, 4, 4, 4), VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 0, 6, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1), Text = d.StudentNo
        };
        Grid.SetColumn(noBox, 4); g.Children.Add(noBox);

        var noteLbl = SeatUi.Lbl("", 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(6, 0, 6, 0));
        noteLbl.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(noteLbl, 5); g.Children.Add(noteLbl);

        vm.Root = g; vm.Combo = combo; vm.NameBox = nameBox; vm.NoBox = noBox; vm.Note = noteLbl;
        _rows.Add(vm);

        combo.SelectionChanged += (_, _) =>
        {
            if (vm.Loading) return;
            string act = (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "new";
            ApplyAction(vm, act);
        };
        nameBox.TextChanged += (_, _) =>
        {
            if (vm.Loading || !vm.D.IsNew) return;
            vm.D.Name = (nameBox.Text ?? "").Trim();
            if (vm.D.FromMainId.Length > 0 && NormKey(vm.D.Name) != NormKey(vm.D.MainName))
                vm.D.FromMainId = "";
            UpdateRowNote(vm);
            UpdateSummary();
        };
        noBox.TextChanged += (_, _) =>
        {
            if (vm.Loading || !vm.D.IsNew) return;
            vm.D.StudentNo = (noBox.Text ?? "").Trim();
            UpdateRowNote(vm);
        };
        return g;
    }

    void ApplyAction(RowVm r, string action)
    {
        var d = r.D;
        d.Action = action;
        r.Loading = true;
        try
        {
            if (action == "new")
            {
                if (string.IsNullOrWhiteSpace(d.Name)) d.Name = d.RawText;
                if (string.IsNullOrWhiteSpace(d.Note) || d.Note == "不导入") d.Note = d.FromMainId.Length > 0 ? "沿用主花名册身份" : "新建学生";
                r.NameBox.Text = d.Name;
                r.NoBox.Text = d.StudentNo;
            }
            else if (action == "use")
            {
                r.NameBox.Text = d.UseName;
                r.NoBox.Text = d.UseNo ?? "";
            }
            else
            {
                r.NameBox.Text = d.RawText;
                r.NoBox.Text = "";
            }
        }
        finally { r.Loading = false; }
        UpdateRowVisual(r);
        UpdateSummary();
    }

    void UpdateRowVisual(RowVm r)
    {
        var d = r.D;
        bool editable = d.IsNew;
        r.NameBox.IsReadOnly = !editable;
        r.NoBox.IsReadOnly = !editable;
        r.NameBox.Background = editable ? SeatUi.Paper : SeatUi.Surface;
        r.NoBox.Background = editable ? SeatUi.Paper : SeatUi.Surface;
        r.Root.Opacity = d.IsIgnore ? 0.45 : 1.0;
        UpdateRowNote(r);
    }

    void UpdateRowNote(RowVm r)
    {
        var d = r.D;
        if (d.IsIgnore)
        {
            r.Note.Text = string.IsNullOrWhiteSpace(d.Note) ? "不导入" : d.Note;
            r.Note.Foreground = SeatUi.Hint;
            return;
        }
        if (d.IsUse)
        {
            r.Note.Text = d.UseLevel == "mid"
                ? $"姓氏/字形相近的现有学生「{d.UseName}」，如不是同一人请改为新建"
                : $"采用现有学生「{d.UseName}」（{d.UseId}）";
            r.Note.Foreground = d.UseLevel == "mid" ? SeatUi.Warn : SeatUi.Muted;
            return;
        }
        string name = (d.Name ?? "").Trim();
        if (name.Length == 0)
        {
            r.Note.Text = "姓名不能为空，保存时会忽略";
            r.Note.Foreground = SeatUi.Danger;
            return;
        }
        if (d.FromMainId.Length > 0)
        {
            r.Note.Text = $"沿用主花名册身份（{d.FromMainId}）";
            r.Note.Foreground = SeatUi.Success;
        }
        else
        {
            r.Note.Text = string.IsNullOrWhiteSpace(d.Note) ? "新建学生（弱身份，之后可补学号）" : d.Note;
            r.Note.Foreground = d.Note.Contains("相近") || d.Note.Contains("其他班级") ? SeatUi.Warn : SeatUi.Muted;
        }
    }

    void UpdateSummary()
    {
        int useHigh = _decisions.Count(d => d.Action == "use" && d.UseLevel != "mid" && !string.IsNullOrEmpty(d.UseId));
        int useMid = _decisions.Count(d => d.Action == "use" && d.UseLevel == "mid");
        int keep = _decisions.Count(d => d.Action == "new" && d.FromMainId.Length > 0);
        int fresh = _decisions.Count(d => d.Action == "new" && d.FromMainId.Length == 0);
        int ign = _decisions.Count(d => d.Action == "ignore");
        _summary.Text = $"识别到 {_decisions.Count} 个姓名：采用现有 {useHigh + useMid}（其中疑似 {useMid}）· 沿用主花名册 {keep} · 新建 {fresh} · 忽略 {ign}";
    }
}
