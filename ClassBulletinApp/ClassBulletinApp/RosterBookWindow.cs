using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Microsoft.Win32;
using ScheduleCore.Grades;
using ScheduleCore.Roster;
using ScheduleCore.Seat;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 主花名册维护页（跨模块唯一权威学生名单）：
/// DataDir\roster\roster.json，按 StableId 与成绩中心 / 座位表对齐；
/// 支持电子表格导入、成绩中心 / 座位表来源同步、批量粘贴新增、字段管理、批量编辑、软删 / 恢复、导出与撤销。
/// 每次写入自动轮转备份，可用「撤销上次修改」一键回退。
/// </summary>
public class RosterBookWindow : Window
{
    // ================= 权限 =================
    public static bool CanAccess => !UserSession.IsStudent && !UserSession.IsGuest;

    public static string DenyText => UserSession.IsGuest
        ? "游客模式不开放学生花名册，请先登录教师 / 管理员账号。"
        : UserSession.IsStudent
            ? "电教管理员账号不开放学生花名册。"
            : "当前账号不开放学生花名册。";

    public static string ModuleDenyText => "学生花名册不开放。";

    // ================= 状态 =================
    ClassRosterBook _book;
    readonly Action? _onChanged;
    string _statusFilter = RosterConst.StatusActive;
    string _classFilter = "";
    string _keyword = "";
    string _sortField = "";
    ListSortDirection _sortDir = ListSortDirection.Ascending;
    readonly List<RosterFilter> _filters = new();
    readonly Border _filterBar;
    readonly WrapPanel _filterChips = new();
    readonly ComboBox _filterField = new();
    readonly ComboBox _filterOp = new();
    readonly TextBox _filterValue = new();
    readonly Button _filterBtn;
    readonly HashSet<string> _collapsedGrades = new(StringComparer.Ordinal);
    bool _building;
    bool _committing;
    List<RosterRow> _rows = new();
    readonly Dictionary<RosterRow, int> _rowOrder = new();   // 稳定排序用：同值行保持原有相对顺序

    readonly StackPanel _statusList = new();
    readonly StackPanel _classList = new();
    readonly TextBlock _classHeadText = new()
    {
        Text = "班级", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = SeatUi.Muted,
        TextAlignment = TextAlignment.Left, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center
    };
    readonly Button _scopeLink = new()
    {
        Content = "选择维护班级…", FontSize = 10.5, Foreground = SeatUi.Primary, Cursor = Cursors.Hand,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FocusVisualStyle = null
    };
    readonly DataGrid _grid = new();
    readonly Border _batchBar;
    readonly TextBlock _batchText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = SeatUi.PrimaryDark, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    readonly TextBlock _statusText = new() { FontSize = 12, Foreground = SeatUi.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _footText = new() { FontSize = 11.5, Foreground = SeatUi.Hint, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _statsText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = SeatUi.PrimaryDark, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBox _search = new();

    static bool IsAdmin => UserSession.IsAdmin;

    /// <summary>筛选字段下拉项（WPF 绑定需要属性，不能用 ValueTuple 字段）。</summary>
    sealed class FilterFieldOption
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public override string ToString() => Name;
    }

    /// <summary>结构化筛选条件：字段 + 运算符 + 值。</summary>
    sealed class RosterFilter
    {
        public string FieldId = RosterConst.FStudentNo;
        public string Op = "contains";
        public string Value = "";
    }

    /// <summary>表格行包装：索引器绑定到当前可见字段，写入走 <see cref="CommitCell"/>。</summary>
    public sealed class RosterRow : INotifyPropertyChanged
    {
        readonly RosterBookWindow _host;
        public ClassRosterStudent S { get; }
        bool _selected;

        public RosterRow(RosterBookWindow host, ClassRosterStudent s) { _host = host; S = s; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
                _host.OnRowSelectionChanged();
            }
        }

        public void SetSelectedSilent(bool value) => _selected = value;

        public string this[string fieldId]
        {
            get => _host.CellValue(S, fieldId);
            set => _host.CommitCell(this, fieldId, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        public void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    // ================= 构造 =================
    public RosterBookWindow(Window? owner = null, Action? onChanged = null, string? initialClassKey = null)
    {
        _onChanged = onChanged;
        _book = LoadOrInitBook(out string initNote);
        if (!string.IsNullOrWhiteSpace(initialClassKey)) _classFilter = ClassRosterService.NormClass(initialClassKey);

        SeatUi.SetupWindow(this, "学生花名册", 1220, 790, owner);
        MinWidth = 1000; MinHeight = 620;

        var root = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ---------- 页头 ----------
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(_statsText, Dock.Right);
        header.Children.Add(_statsText);
        var titleStack = new StackPanel();
        titleStack.Children.Add(SeatUi.Lbl("学生花名册", 19, true));
        titleStack.Children.Add(SeatUi.Lbl("跨模块唯一权威名单：成绩中心、座位表、按位置排座都从这里取名字与班级。双击单元格可直接修改，改完自动保存并备份；删除默认转出（保留档案与历史）。",
            11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 3, 0, 0)));
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // ---------- 主体：左筛选 + 右表格 ----------
        var body = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(188) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // 左侧筛选：新增按钮先 Dock.Bottom，列表容器最后加入以占满剩余空间，避免被列表挤出 0 尺寸
        var side = new DockPanel();
        var addBtn = SeatUi.BtnKind("＋ 新增学生", 34, "soft", 14);
        addBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        addBtn.Margin = new Thickness(0, 10, 0, 0);
        addBtn.Click += (_, _) => AddStudent();
        DockPanel.SetDock(addBtn, Dock.Bottom);
        side.Children.Add(addBtn);

        var sideContent = new DockPanel();
        var statusHead = SeatUi.Lbl("在册状态", 11.5, true, SeatUi.Muted, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 0, 6));
        DockPanel.SetDock(statusHead, Dock.Top);
        sideContent.Children.Add(statusHead);
        DockPanel.SetDock(_statusList, Dock.Top);
        sideContent.Children.Add(_statusList);
        _classHeadText.Margin = new Thickness(0, 12, 0, 3);
        DockPanel.SetDock(_classHeadText, Dock.Top);
        sideContent.Children.Add(_classHeadText);
        _scopeLink.HorizontalAlignment = HorizontalAlignment.Left;
        _scopeLink.Margin = new Thickness(0, 0, 0, 6);
        _scopeLink.Click += (_, _) => OpenScopeWindow();
        DockPanel.SetDock(_scopeLink, Dock.Top);
        sideContent.Children.Add(_scopeLink);
        var classScroll = new ScrollViewer
        {
            MinHeight = 0,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _classList
        };
        sideContent.Children.Add(classScroll);   // 最后加入 = 占满剩余高度并可滚动
        side.Children.Add(sideContent);
        var sideCard = SeatUi.Card(side, SeatUi.Paper, SeatUi.Line, 9, new Thickness(10, 10, 10, 10));
        Grid.SetColumn(sideCard, 0);
        body.Children.Add(sideCard);

        // 右侧主区
        var main = new DockPanel();

        // 工具条
        var toolWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        Button Tool(string text, string kind, Action click, string tip = "")
        {
            var b = SeatUi.BtnKind(text, 32, kind, 12, 8, 12.5);
            b.Margin = new Thickness(0, 0, 6, 6);
            if (tip.Length > 0) b.ToolTip = tip;
            b.Click += (_, _) => click();
            toolWrap.Children.Add(b);
            return b;
        }
        Tool("从电子表格导入…", "primary", SyncFromExcel, "读入 .xlsx / .xlsm / .csv / .cbroster，先预览差异再写入花名册");
        Tool("从成绩中心同步…", "soft", SyncFromGrades, "读取本机 grades.json 的花名册，只补空、不覆盖手工值");
        Tool("从座位表同步…", "soft", SyncFromSeat, "读取本机 seat\\roster.json 的在册名单");
        Tool("批量粘贴新增…", "ghost", OpenPaste, "从 Excel 复制多行多列一次追加，自动按表头匹配列");
        Tool("字段管理…", "ghost", OpenFields, "新增 / 改名 / 显隐 / 宽度 / 排序 / 软删除自定义列");
        Tool("导出 Excel", "ghost", ExportExcel, "按当前班级筛选导出可见字段（冻结表头）");
        Tool("导出名单", "ghost", ExportExchange, "导出 .cbroster 名单交换文件，可直接给座位表 / 成绩中心用");
        Tool("撤销上次修改…", "ghost", UndoLast, "从最近一份自动备份恢复（当前内容会先另存为备份）");
        _filterBtn = Tool("筛选…", "ghost", ToggleFilterBar, "按任意字段（含自定义列）设置包含 / 等于 / 为空等条件，多条件叠加");
        var searchLbl = SeatUi.Lbl("搜索", 12, false, SeatUi.Body, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(4, 0, 6, 0));
        toolWrap.Children.Add(searchLbl);
        _search.Width = 168; _search.Height = 30; _search.FontSize = 12.5; _search.VerticalContentAlignment = VerticalAlignment.Center;
        _search.Padding = new Thickness(8, 0, 8, 0); _search.BorderBrush = SeatUi.GhostBorder; _search.BorderThickness = new Thickness(1);
        _search.Margin = new Thickness(0, 0, 0, 6);
        _search.ToolTip = "按姓名 / 学号 / 班级 / 入学届 / 备注 / 自定义字段内容筛选，输入即过滤";
        _search.TextChanged += (_, _) => { _keyword = _search.Text ?? ""; RefreshGrid(); };
        toolWrap.Children.Add(_search);
        DockPanel.SetDock(toolWrap, Dock.Top);
        main.Children.Add(toolWrap);

        // 结构化筛选条（默认收起，点工具条「筛选…」展开）
        var filterContent = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        var filterRow = new WrapPanel();
        _filterField.Height = 28; _filterField.Width = 148; _filterField.FontSize = 12;
        _filterField.VerticalContentAlignment = VerticalAlignment.Center;
        _filterOp.ItemsSource = new[] { "包含", "等于", "不包含", "为空", "不为空" };
        _filterOp.SelectedIndex = 0;
        _filterOp.Height = 28; _filterOp.Width = 84; _filterOp.FontSize = 12;
        _filterOp.VerticalContentAlignment = VerticalAlignment.Center;
        _filterValue.Height = 28; _filterValue.Width = 148; _filterValue.FontSize = 12;
        _filterValue.VerticalContentAlignment = VerticalAlignment.Center;
        _filterValue.Padding = new Thickness(6, 0, 6, 0);
        _filterValue.BorderBrush = SeatUi.GhostBorder; _filterValue.BorderThickness = new Thickness(1);
        _filterValue.ToolTip = "输入要筛选的内容；选「为空 / 不为空」时不需要填";
        _filterOp.SelectionChanged += (_, _) =>
        {
            string op = _filterOp.SelectedItem as string ?? "包含";
            _filterValue.IsEnabled = op is not ("为空" or "不为空");
        };
        var addCond = SeatUi.BtnKind("＋ 添加条件", 28, "soft", 10, 7, 11.5);
        var clearCond = SeatUi.BtnKind("清空条件", 28, "plain", 10, 7, 11.5);
        addCond.Margin = new Thickness(6, 0, 0, 0);
        clearCond.Margin = new Thickness(6, 0, 0, 0);
        addCond.Click += (_, _) => AddFilterCondition();
        clearCond.Click += (_, _) => { _filters.Clear(); RebuildFilterChips(); RefreshGrid(); };
        filterRow.Children.Add(SeatUi.Lbl("筛选", 12, true, SeatUi.PrimaryDark, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 8, 0)));
        filterRow.Children.Add(_filterField);
        filterRow.Children.Add(new Border { Width = 6 });
        filterRow.Children.Add(_filterOp);
        filterRow.Children.Add(new Border { Width = 6 });
        filterRow.Children.Add(_filterValue);
        filterRow.Children.Add(addCond);
        filterRow.Children.Add(clearCond);
        filterContent.Children.Add(filterRow);
        var chipsRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var chipsHint = SeatUi.Lbl("条件之间为「且」关系；点条件上的 × 可单独移除。点列头可按任意列排序，再点切换升 / 降序。",
            11, false, SeatUi.Hint, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 10, 0));
        chipsHint.TextTrimming = TextTrimming.CharacterEllipsis;
        DockPanel.SetDock(chipsHint, Dock.Right);
        chipsRow.Children.Add(chipsHint);
        chipsRow.Children.Add(_filterChips);
        filterContent.Children.Add(chipsRow);
        _filterBar = SeatUi.Card(filterContent, SeatUi.Surface, SeatUi.Line, 8, new Thickness(0, 0, 0, 0), new Thickness(0, 0, 0, 8));
        _filterBar.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_filterBar, Dock.Top);
        main.Children.Add(_filterBar);

        // 批量操作条
        var batchPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        batchPanel.Children.Add(_batchText);
        Button Batch(string text, string kind, Action click, string tip = "")
        {
            var b = SeatUi.BtnKind(text, 28, kind, 10, 7, 12);
            b.Margin = new Thickness(0, 0, 6, 0);
            if (tip.Length > 0) b.ToolTip = tip;
            b.Click += (_, _) => click();
            batchPanel.Children.Add(b);
            return b;
        }
        Batch("改班级…", "ghost", BatchSetClass);
        Batch("改状态…", "ghost", BatchSetStatus);
        Batch("批量填字段…", "ghost", BatchSetExtra);
        Batch("转出", "ghost", BatchLeft, "把选中的学生标为「已转出」（软删：档案、成绩、考勤、点评历史全保留，可随时改回在册）");
        Batch("彻底移除…", "danger", BatchHardRemove, "从主花名册删除选中条目（不删除成绩 / 考勤 / 点评历史；操作前自动备份）");
        Batch("清空选择", "plain", ClearSelection);
        _batchBar = SeatUi.Card(batchPanel, SeatUi.PrimarySoft, SeatUi.PrimaryBorder, 8, new Thickness(10, 6, 10, 6), new Thickness(0, 0, 0, 8));
        _batchBar.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_batchBar, Dock.Top);
        main.Children.Add(_batchBar);

        // 底部状态栏
        var foot = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(_footText, Dock.Right);
        foot.Children.Add(_footText);
        foot.Children.Add(_statusText);
        DockPanel.SetDock(foot, Dock.Bottom);
        main.Children.Add(foot);

        // 表格
        _grid.AutoGenerateColumns = false;
        _grid.CanUserAddRows = false;
        _grid.CanUserDeleteRows = false;
        _grid.CanUserSortColumns = true;
        _grid.Sorting += Grid_Sorting;
        _grid.CanUserReorderColumns = false;
        _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        _grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        _grid.RowHeight = 32;
        _grid.FontSize = 12.5;
        _grid.Background = SeatUi.Paper;
        _grid.BorderBrush = SeatUi.Line;
        _grid.BorderThickness = new Thickness(1);
        _grid.HorizontalGridLinesBrush = SeatUi.Line;
        _grid.AlternatingRowBackground = SeatUi.Surface;
        _grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        _grid.SelectionMode = DataGridSelectionMode.Extended;
        _grid.EnableRowVirtualization = true;
        _grid.PreparingCellForEdit += (_, e) => { if (e.EditingElement is TextBox tb) tb.SelectAll(); };
        main.Children.Add(_grid);
        Grid.SetColumn(main, 2);
        body.Children.Add(main);

        Content = root;

        RebuildSidebar();
        RefreshGrid();
        if (initNote.Length > 0) SetStatus(initNote);
    }

    // ================= 初始化 / 加载 =================
    static ClassRosterBook LoadOrInitBook(out string note)
    {
        note = "";
        bool exists = File.Exists(ClassRosterStore.RosterPath);
        var book = ClassRosterStore.Load();
        if (exists) return book;
        try
        {
            var gb = GradeStore.Load();
            if (gb.Roster != null && gb.Roster.Count > 0)
            {
                var (a, u, s) = ClassRosterService.MigrateFromGrades(book, gb);
                ClassRosterStore.Save(book, backup: false);
                if (a + u > 0) note = $"首次使用：已从成绩中心花名册迁移 {a + u} 人" + (s > 0 ? $"（跳过冲突 {s} 条）" : "");
                return book;
            }
            ClassRosterStore.Save(book, backup: false);
        }
        catch (Exception ex)
        {
            note = "初始化花名册失败（不影响已有成绩 / 座位表数据）：" + ex.Message;
        }
        return book;
    }

    // ================= 权限范围 =================
    static HashSet<string> OwnedClasses() => RosterClassScope.OwnedClasses();

    static bool SameClass(string? a, string? b)
        => string.Equals(ClassRosterService.NormClass(a), ClassRosterService.NormClass(b), StringComparison.Ordinal);

    List<string> AllowedClasses() => RosterClassScope.VisibleClasses(_book);

    bool GuardScope()
    {
        if (IsAdmin) return true;
        if (OwnedClasses().Count == 0)
        {
            MessageBox.Show(this, "当前账号（" + UserSession.Caption + "）还没有填写任教班级，无法同步或维护花名册。\n请让管理员在「用户管理」里填写任教班级后再试。",
                "学生花名册", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    // ================= 左侧筛选 =================
    Button SideBtn(string text, int count, bool on, Action click)
    {
        var b = new Button
        {
            Height = 31, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(0, 0, 0, 3), Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(7), FocusVisualStyle = null,
            FontSize = 12.5, FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI")
        };
        if (on)
        {
            b.Background = SeatUi.PrimarySoft; b.BorderBrush = SeatUi.PrimaryBorder; b.BorderThickness = new Thickness(1);
        }
        else
        {
            b.Background = SeatUi.Paper; b.BorderBrush = Brushes.Transparent; b.BorderThickness = new Thickness(1);
        }
        var g = new DockPanel();
        var t = new TextBlock { Text = text, Foreground = on ? SeatUi.PrimaryDark : SeatUi.Body, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var c = new TextBlock { Text = count.ToString(), Foreground = on ? SeatUi.Primary : SeatUi.Hint, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(c, Dock.Right);
        g.Children.Add(c);
        g.Children.Add(t);
        b.Content = g;
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>当前维护范围内的学生（非空班且不在范围内的学生不进入本页统计与操作）。</summary>
    IEnumerable<ClassRosterStudent> ScopeForCounts(bool includeClassFilter = true)
    {
        var allowed = new HashSet<string>(AllowedClasses(), StringComparer.Ordinal);
        IEnumerable<ClassRosterStudent> q = _book.Students
            .Where(s => allowed.Contains(ClassRosterService.NormClass(s.ClassKey)));
        if (includeClassFilter && _classFilter.Length > 0) q = q.Where(s => SameClass(s.ClassKey, _classFilter));
        return q;
    }

    void RebuildSidebar()
    {
        var allowed = AllowedClasses();
        if (_classFilter.Length > 0 && !allowed.Contains(_classFilter)) _classFilter = "";

        var owned = OwnedClasses();
        _classHeadText.Text = IsAdmin
            ? $"班级（全校 {allowed.Count} 个）"
            : $"班级（维护 {allowed.Count} / 任教 {owned.Count}）";
        _scopeLink.Visibility = IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        _scopeLink.ToolTip = "从任教班里勾选需要进入花名册维护的班级";

        _statusList.Children.Clear();
        var scoped = ScopeForCounts().ToList();
        void Status(string label, string filter)
        {
            int n = filter.Length == 0 ? scoped.Count : scoped.Count(s => string.Equals(s.Status, filter, StringComparison.OrdinalIgnoreCase));
            _statusList.Children.Add(SideBtn(label, n, _statusFilter == filter, () =>
            {
                if (_statusFilter == filter) return;
                _statusFilter = filter; RebuildSidebar(); RefreshGrid();
            }));
        }
        Status("在册", RosterConst.StatusActive);
        Status("待校对", RosterConst.StatusPending);
        Status("已转出", RosterConst.StatusLeft);
        Status("全部", "");

        _classList.Children.Clear();
        string allLabel = IsAdmin ? "全部班级" : "全部维护班";
        int CountIn(string? cls)
        {
            string st = _statusFilter;
            return _book.Students.Count(s =>
            {
                if (cls != null && !SameClass(s.ClassKey, cls)) return false;
                if (!IsAdmin && !allowed.Contains(ClassRosterService.NormClass(s.ClassKey))) return false;
                return st.Length == 0 || string.Equals(s.Status, st, StringComparison.OrdinalIgnoreCase);
            });
        }
        _classList.Children.Add(SideBtn(allLabel, CountIn(null), _classFilter.Length == 0, () =>
        {
            if (_classFilter.Length == 0) return;
            _classFilter = ""; RebuildSidebar(); RefreshGrid();
        }));

        foreach (var group in RosterClassScope.GroupByGrade(allowed))
        {
            string grade = group.Grade;
            bool collapsed = _collapsedGrades.Contains(grade);
            var hdr = new Button
            {
                Height = 25, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(4, 0, 6, 0), Margin = new Thickness(0, 5, 0, 2),
                Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6), FocusVisualStyle = null,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = SeatUi.Muted
            };
            var hg = new DockPanel();
            var cnt = new TextBlock { Text = $"{group.Classes.Count} 班", FontSize = 10, Foreground = SeatUi.Hint, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(cnt, Dock.Right);
            hg.Children.Add(cnt);
            hg.Children.Add(new TextBlock { Text = (collapsed ? "▸ " : "▾ ") + grade, VerticalAlignment = VerticalAlignment.Center });
            hdr.Content = hg;
            hdr.Click += (_, _) =>
            {
                if (!_collapsedGrades.Add(grade)) _collapsedGrades.Remove(grade);
                RebuildSidebar();
            };
            _classList.Children.Add(hdr);
            if (collapsed) continue;
            foreach (var c in group.Classes)
            {
                string key = c;
                var it = SideBtn(c, CountIn(key), _classFilter == key, () =>
                {
                    if (_classFilter == key) return;
                    _classFilter = key; RebuildSidebar(); RefreshGrid();
                });
                it.Margin = new Thickness(10, 0, 0, 2);
                _classList.Children.Add(it);
            }
        }
    }

    void UpdateFoot()
    {
        var range = ScopeForCounts(false).ToList();
        _statsText.Text = $"在册 {range.Count(s => s.Status == RosterConst.StatusActive)}"
                          + $" · 待校对 {range.Count(s => s.Status == RosterConst.StatusPending)}"
                          + $" · 已转出 {range.Count(s => s.Status == RosterConst.StatusLeft)}"
                          + $" · 自定义列 {ClassRosterService.CustomFields(_book, false).Count} 个";
        var log = _book.SyncLogs.LastOrDefault();
        string logText = log == null ? "尚未做过来源同步" : $"最近同步：{log.At} · {RosterConst.SourceLabel(log.Kind)}（新增 {log.Added} / 改名 {log.Renamed} / 更新 {log.Updated}）";
        _footText.Text = $"当前显示 {_rows.Count} 人 · {(IsAdmin ? "全校" : "维护范围")}共 {range.Count} 人 · {logText}";
    }

    // ================= 表格 =================
    void RefreshGrid()
    {
        _building = true;
        try
        {
            var prev = _rows.Where(r => r.Selected).Select(r => r.S.StudentId).ToHashSet(StringComparer.Ordinal);
            var allowed = new HashSet<string>(AllowedClasses(), StringComparer.Ordinal);
            IEnumerable<ClassRosterStudent> q = ClassRosterService.Query(_book, _classFilter, _statusFilter, _keyword);
            if (!IsAdmin) q = q.Where(s => allowed.Contains(ClassRosterService.NormClass(s.ClassKey)));
            foreach (var f in _filters) q = q.Where(s => MatchFilter(s, f));
            _rows = q.Select(s => new RosterRow(this, s)).ToList();
            _rowOrder.Clear();
            for (int i = 0; i < _rows.Count; i++) _rowOrder[_rows[i]] = i;
            if (prev.Count > 0)
                foreach (var r in _rows) if (prev.Contains(r.S.StudentId)) r.SetSelectedSilent(true);
            BuildColumns();
            // 用 ListCollectionView + CustomSort 排序：只刷新视图顺序，不重设 ItemsSource，
            // 这样列头排序箭头、滚动位置和选中行都不会在每次点击列头时被清掉。
            _grid.ItemsSource = new ListCollectionView(_rows);
            ApplySort();
        }
        finally { _building = false; }
        UpdateBatchBar();
        UpdateFoot();
    }

    void BuildColumns()
    {
        _grid.Columns.Clear();
        var cb = new FrameworkElementFactory(typeof(CheckBox));
        cb.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(RosterRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        cb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "选", Width = 38,
            CellTemplate = new DataTemplate { VisualTree = cb }
        });

        var cellStyle = new Style(typeof(TextBlock));
        cellStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(6, 0, 6, 0)));
        cellStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        cellStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        var editStyle = new Style(typeof(TextBox));
        editStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 0, 4, 0)));
        editStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        editStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));

        foreach (var f in ClassRosterService.AllVisibleFields(_book))
        {
            string fid = f.Id;
            var col = new DataGridTextColumn
            {
                Header = fid == RosterConst.FName ? f.Name + " *" : f.Name,
                Binding = new Binding("[" + fid + "]") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
                SortMemberPath = fid,
                Width = new DataGridLength(Math.Max(48, f.Width)),
                ElementStyle = cellStyle,
                EditingElementStyle = editStyle
            };
            if (_sortField == fid) col.SortDirection = _sortDir;
            _grid.Columns.Add(col);
        }
    }

    internal string CellValue(ClassRosterStudent s, string fieldId)
        => RosterSources.CellText(_book, s, fieldId, labelStatus: true);

    static string NormalizeStatus(string v) => (v ?? "").Trim().ToLowerInvariant() switch
    {
        "在册" or "active" => RosterConst.StatusActive,
        "已转出" or "转出" or "left" => RosterConst.StatusLeft,
        "待校对" or "pending" => RosterConst.StatusPending,
        _ => ""
    };

    static string NormalizeSource(string v) => (v ?? "").Trim().ToLowerInvariant() switch
    {
        "手工" or "manual" => RosterConst.SourceManual,
        "电子表格" or "excel" => RosterConst.SourceExcel,
        "成绩中心" or "grades" => RosterConst.SourceGrades,
        "座位表" or "seat" => RosterConst.SourceSeat,
        "图片识别" or "ocr" => RosterConst.SourceOcr,
        _ => ""
    };

    // ================= 排序 / 结构化筛选 =================
    void ToggleFilterBar()
    {
        bool show = _filterBar.Visibility != Visibility.Visible;
        _filterBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) RebuildFilterFieldOptions();
        UpdateFilterButton();
    }

    void UpdateFilterButton()
    {
        _filterBtn.Content = _filters.Count > 0 ? $"筛选 ({_filters.Count})" : "筛选…";
    }

    void RebuildFilterFieldOptions()
    {
        var fields = ClassRosterService.AllVisibleFields(_book);
        string prev = _filterField.SelectedItem is FilterFieldOption old ? old.Id : "";
        _filterField.ItemsSource = fields.Select(f => new FilterFieldOption { Id = f.Id, Name = f.Name }).ToList();
        int idx = fields.FindIndex(f => f.Id == prev);
        _filterField.SelectedIndex = idx >= 0 ? idx : 0;
    }

    void AddFilterCondition()
    {
        var sel = _filterField.SelectedItem as FilterFieldOption;
        string fid = sel?.Id ?? RosterConst.FStudentNo;
        string label = sel?.Name ?? fid;
        string op = _filterOp.SelectedItem as string ?? "包含";
        if (op is not ("为空" or "不为空") && string.IsNullOrWhiteSpace(_filterValue.Text))
        {
            SetStatus("请先填写筛选内容，或把条件改为「为空 / 不为空」", true);
            _filterValue.Focus();
            return;
        }
        _filters.Add(new RosterFilter { FieldId = fid, Op = op, Value = (_filterValue.Text ?? "").Trim() });
        _filterValue.Text = "";
        RebuildFilterChips();
        RefreshGrid();
        SetStatus($"已添加筛选条件：{label} {op}" + (_filters[^1].Value.Length > 0 ? $"「{_filters[^1].Value}」" : ""));
    }

    void RebuildFilterChips()
    {
        _filterChips.Children.Clear();
        foreach (var f in _filters.ToList())
        {
            string label = ClassRosterService.FieldLabel(_book, f.FieldId);
            string text = f.Op is "为空" or "不为空"
                ? $"{label} {f.Op}"
                : $"{label} {f.Op}「{f.Value}」";
            var chip = SeatUi.TagPill(text, "blue", 11, 8, 3);
            chip.Margin = new Thickness(0, 0, 6, 4);
            chip.Cursor = Cursors.Hand;
            chip.ToolTip = "点此移除该筛选条件";
            chip.MouseLeftButtonUp += (_, _) => { _filters.Remove(f); RebuildFilterChips(); RefreshGrid(); };
            _filterChips.Children.Add(chip);
        }
        UpdateFilterButton();
    }

    bool MatchFilter(ClassRosterStudent s, RosterFilter f)
    {
        string text = RosterSources.CellText(_book, s, f.FieldId, true) ?? "";
        return f.Op switch
        {
            "为空" => string.IsNullOrWhiteSpace(text),
            "不为空" => !string.IsNullOrWhiteSpace(text),
            "等于" => string.Equals(text.Trim(), f.Value.Trim(), StringComparison.OrdinalIgnoreCase),
            "不包含" => text.IndexOf(f.Value, StringComparison.OrdinalIgnoreCase) < 0,
            _ => text.IndexOf(f.Value, StringComparison.OrdinalIgnoreCase) >= 0
        };
    }

    /// <summary>DataGrid 列头排序：e.Handled=true 接管后由 <see cref="ApplySort"/> 通过视图刷新顺序。</summary>
    void Grid_Sorting(object? sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string fid = e.Column.SortMemberPath ?? "";
        if (fid.Length == 0) return;
        bool sameField = string.Equals(_sortField, fid, StringComparison.Ordinal);
        // 自己记升降序状态，不依赖列头 SortDirection（后者在视图变化时可能被 DataGrid 重置）
        _sortDir = sameField && _sortDir == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _sortField = fid;
        ApplySortDirections();
        ApplySort();
    }

    void ApplySortDirections()
    {
        foreach (var c in _grid.Columns) c.SortDirection = null;
        var col = _grid.Columns.FirstOrDefault(c => c.SortMemberPath == _sortField);
        if (col != null) col.SortDirection = _sortDir;
    }

    void ApplySort()
    {
        if (_grid.ItemsSource is not ListCollectionView view) return;
        if (_sortField.Length == 0) { view.CustomSort = null; return; }
        int dir = _sortDir == ListSortDirection.Ascending ? 1 : -1;
        string key = _sortField;
        view.CustomSort = Comparer<RosterRow>.Create((a, b) =>
        {
            int c = dir * CompareCell(key, a.S, b.S);
            if (c != 0) return c;
            // 稳定排序：同值行保持列表原有相对顺序，来回切升降序不会打乱并列行
            return _rowOrder.TryGetValue(a, out int ia) && _rowOrder.TryGetValue(b, out int ib)
                ? ia.CompareTo(ib) : 0;
        });
    }

    int CompareCell(string fieldId, ClassRosterStudent a, ClassRosterStudent b)
    {
        string x = RosterSources.CellText(_book, a, fieldId, false) ?? "";
        string y = RosterSources.CellText(_book, b, fieldId, false) ?? "";
        if (fieldId == RosterConst.FClass)
            return GradeConst.ClassComparer.Compare(x, y);
        if (fieldId is RosterConst.FStudentNo or RosterConst.FEnrollYear
            && double.TryParse(x, out double nx) && double.TryParse(y, out double ny))
            return nx.CompareTo(ny);
        return StringComparer.CurrentCultureIgnoreCase.Compare(x, y);
    }

    // ================= 诊断探针（只操作内存，不写盘） =================
    internal void DiagOpenFilterBar()
    {
        _filterBar.Visibility = Visibility.Visible;
        RebuildFilterFieldOptions();
        UpdateFilterButton();
    }

    internal void DiagAddFilter(string fieldId, string op, string value)
    {
        DiagOpenFilterBar();
        var opt = (_filterField.ItemsSource as IEnumerable<FilterFieldOption>)
            ?.FirstOrDefault(x => x.Id == fieldId);
        if (opt != null) _filterField.SelectedItem = opt;
        _filterOp.SelectedItem = op;
        _filterValue.Text = value;
        AddFilterCondition();
    }

    internal void DiagSortBy(string fieldId, ListSortDirection dir)
    {
        _sortField = fieldId;
        _sortDir = dir;
        ApplySortDirections();
        ApplySort();
    }

    /// <summary>模拟真实点击列头（走 DataGrid.Sorting 事件），返回界面上实际呈现的顺序。</summary>
    internal List<string> DiagClickSortHeader(string fieldId)
    {
        var col = _grid.Columns.FirstOrDefault(c => c.SortMemberPath == fieldId)
                  ?? throw new InvalidOperationException("找不到列：" + fieldId);
        Grid_Sorting(_grid, new DataGridSortingEventArgs(col));
        return DiagGridViewNames();
    }

    /// <summary>界面上实际呈现的顺序（视图排序后的顺序，不是底层 _rows）。</summary>
    internal List<string> DiagGridViewNames()
        => (_grid.ItemsSource as System.Collections.IEnumerable)?.Cast<RosterRow>().Select(r => r.S.Name).ToList()
           ?? new List<string>();

    internal List<string> DiagVisibleNames() => _rows.Select(r => r.S.Name).ToList();

    internal void DiagClearFilters()
    {
        _filters.Clear();
        RebuildFilterChips();
        RefreshGrid();
    }

    internal void CommitCell(RosterRow row, string fieldId, string? value)
    {
        if (_building || _committing) return;
        _committing = true;
        try
        {
            var s = row.S;
            string old = RosterSources.CellText(_book, s, fieldId, true);
            string nv = (value ?? "").Trim();
            if (old == nv) return;
            string apply = nv;
            if (fieldId == RosterConst.FStatus)
            {
                apply = NormalizeStatus(nv);
                if (apply.Length == 0) { RejectCell(row, "在册状态只能填：在册 / 待校对 / 已转出"); return; }
            }
            else if (fieldId == RosterConst.FSource)
            {
                apply = NormalizeSource(nv);
                if (apply.Length == 0) { RejectCell(row, "来源只能填：手工 / 电子表格 / 成绩中心 / 座位表 / 图片识别"); return; }
            }
            else if (fieldId == RosterConst.FClass)
            {
                string target = ClassRosterService.NormClass(nv);
                if (!IsAdmin && !AllowedClasses().Contains(target))
                { RejectCell(row, $"「{target}」不在你的花名册维护范围内，改班被拒绝"); return; }
                if (_book.Students.Any(x => x.StudentId != s.StudentId
                        && SameClass(x.ClassKey, target)
                        && ClassRosterService.NormalizeName(x.Name) == ClassRosterService.NormalizeName(s.Name)))
                { RejectCell(row, $"目标班级已有同名学生「{s.Name}」，改班被拒绝"); return; }
            }
            else if (fieldId == RosterConst.FName)
            {
                if (nv.Length == 0) { RejectCell(row, "姓名不能为空"); return; }
                if (_book.Students.Any(x => x.StudentId != s.StudentId
                        && SameClass(x.ClassKey, s.ClassKey)
                        && ClassRosterService.NormalizeName(x.Name) == ClassRosterService.NormalizeName(nv)))
                { RejectCell(row, $"同班已有同名学生「{nv}」，改名被拒绝"); return; }
            }

            bool ok = ClassRosterService.SetFieldValue(_book, s, fieldId, apply);
            if (!ok) { RejectCell(row, "值没有变化或不可修改"); return; }
            SaveBook();
            SetStatus($"已修改「{ClassRosterService.FieldLabel(_book, fieldId)}」");
            bool structural = fieldId is RosterConst.FName or RosterConst.FClass or RosterConst.FStatus;
            if (structural)
            {
                Dispatcher.BeginInvoke(new Action(() => RefreshAll()));
            }
            else
            {
                row.RaiseAll();
                UpdateFoot();
            }
        }
        finally { _committing = false; }
    }

    void RejectCell(RosterRow row, string msg)
    {
        SetStatus(msg, error: true);
        Dispatcher.BeginInvoke(new Action(() => row.RaiseAll()));
    }

    internal void OnRowSelectionChanged()
    {
        if (_building) return;
        UpdateBatchBar();
    }

    void UpdateBatchBar()
    {
        int n = _rows.Count(r => r.Selected);
        _batchBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        _batchText.Text = $"已选 {n} 人";
    }

    List<string> SelectedIds() => _rows.Where(r => r.Selected).Select(r => r.S.StudentId).Distinct(StringComparer.Ordinal).ToList();

    void ClearSelection()
    {
        _building = true;
        foreach (var r in _rows) { r.SetSelectedSilent(false); r.Raise(nameof(RosterRow.Selected)); }
        _building = false;
        UpdateBatchBar();
    }

    void RefreshAll()
    {
        RebuildSidebar();
        RefreshGrid();
    }

    void SetStatus(string text, bool error = false)
    {
        _statusText.Text = text;
        _statusText.Foreground = error ? SeatUi.Danger : SeatUi.Muted;
        _statusText.ToolTip = text;
    }

    void SaveBook()
    {
        if (ClassRosterStore.Save(_book, backup: true))
        {
            _onChanged?.Invoke();
            return;
        }
        string err = Store.LastWriteError ?? "";
        SetStatus("保存失败：" + (err.Length > 0 ? err : "当前模式禁止写盘"), true);
    }

    // ================= 新增 / 字段 / 粘贴 / 撤销 =================
    void AddStudent()
    {
        var w = new RosterAddStudentWindow(_book, _classFilter, this, AllowedClasses());
        if (w.ShowDialog() != true) return;
        SaveBook();
        RefreshAll();
        SetStatus($"已新增学生「{w.AddedName}」");
    }

    void OpenScopeWindow()
    {
        if (IsAdmin) return;
        var w = new RosterScopeWindow(_book, this);
        if (w.ShowDialog() != true) return;
        RosterClassScope.SetMaintenanceClasses(_book, w.Selected);
        SaveBook();
        RefreshAll();
        int pick = RosterClassScope.SelectedMaintenanceClasses(_book).Count;
        int owned = OwnedClasses().Count;
        SetStatus(pick == 0
            ? $"已恢复默认：维护全部任教班（{owned} 个）"
            : $"已保存维护班级：{pick} / {owned} 个任教班");
    }

    void OpenFields()
    {
        var w = new RosterFieldWindow(_book, this);
        w.ShowDialog();
        if (!w.Changed) return;
        SaveBook();
        RefreshAll();
        SetStatus("字段设置已保存");
    }

    void OpenPaste()
    {
        var w = new RosterPasteWindow(_book, _classFilter, this, AllowedClasses());
        if (w.ShowDialog() != true) return;
        SaveBook();
        RefreshAll();
        SetStatus(w.ResultMessage);
    }

    void UndoLast()
    {
        var files = ClassRosterStore.BackupFiles();
        if (files.Count == 0)
        {
            SetStatus("还没有可用的自动备份（修改过一次后才会产生备份）", true);
            return;
        }
        string first = Path.GetFileName(files[0]);
        if (MessageBox.Show(this, $"从最近一份自动备份（{first}）恢复花名册？\n当前内容会先另存为备份，这一步本身也能再撤销回来。",
                "撤销上次修改", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!ClassRosterStore.RestoreLatestBackup(out string err))
        {
            SetStatus("撤销失败：" + err, true);
            MessageBox.Show(this, "撤销失败：" + err, "学生花名册", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _book = ClassRosterStore.Load();
        RefreshAll();
        SetStatus($"已恢复到上一份备份（{first}）");
        _onChanged?.Invoke();
    }

    // ================= 批量操作 =================
    void BatchSetClass()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        var opts = AllowedClasses();
        string? cls = RosterPrompt.AskChoice(this, "批量改班级", $"把选中的 {ids.Count} 名学生改到哪个班？", opts,
            _classFilter, IsAdmin ? "可直接输入新班级名（如「七年级3班」）；班级格式会自动归一。" : "只能改到当前花名册维护范围内的班级。");
        if (string.IsNullOrWhiteSpace(cls)) return;
        string norm = ClassRosterService.NormClass(cls);
        if (norm.Length == 0) { SetStatus("班级名不能为空", true); return; }
        if (!IsAdmin && !opts.Contains(norm)) { SetStatus($"「{norm}」不在你的花名册维护范围内，改班被拒绝", true); return; }
        int n = ClassRosterService.BatchSetClass(_book, ids, norm);
        if (n == 0) { SetStatus("没有学生被改动（可能已经是该班）", true); return; }
        SaveBook();
        RefreshAll();
        SetStatus($"已把 {n} 名学生改到「{norm}」");
    }

    void BatchSetStatus()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        string? pick = RosterPrompt.AskChoice(this, "批量改状态", $"把选中的 {ids.Count} 名学生的在册状态改为：", new[] { "在册", "待校对", "已转出" }, "在册");
        if (string.IsNullOrWhiteSpace(pick)) return;
        string st = NormalizeStatus(pick);
        if (st.Length == 0) { SetStatus("在册状态只能选：在册 / 待校对 / 已转出", true); return; }
        int n = ClassRosterService.BatchSetStatus(_book, ids, st);
        if (n == 0) { SetStatus("没有学生的状态发生变化", true); return; }
        SaveBook();
        RefreshAll();
        SetStatus($"已把 {n} 名学生的状态改为「{RosterConst.StatusLabel(st)}」");
    }

    void BatchSetExtra()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        var fields = ClassRosterService.AllVisibleFields(_book).Where(f => f.Id != RosterConst.FName).ToList();
        if (fields.Count == 0) { SetStatus("没有可填写的字段", true); return; }
        var labels = fields.Select(f => f.Name).ToList();
        string? label = RosterPrompt.AskChoice(this, "批量填字段", $"把选中的 {ids.Count} 名学生的哪个字段统一修改？", labels, labels[0], "先选字段，下一步再填值；值留空确定 = 清空该字段。");
        if (label == null) return;
        var f = fields.FirstOrDefault(x => x.Name == label);
        if (f == null) { SetStatus("请从下拉列表里选择已有字段", true); return; }
        string? val = RosterPrompt.AskText(this, "批量填字段 · " + f.Name, $"把 {ids.Count} 名学生的「{f.Name}」统一填为：", "", "留空确定 = 清空该字段");
        if (val == null) return;
        int n = ClassRosterService.BatchSetExtra(_book, ids, f.Id, val);
        if (n == 0) { SetStatus("没有学生的值发生变化", true); return; }
        SaveBook();
        RefreshAll();
        SetStatus($"已批量更新 {n} 名学生的「{f.Name}」");
    }

    void BatchLeft()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        if (MessageBox.Show(this, $"把选中的 {ids.Count} 名学生标为「已转出」？\n档案、成绩、考勤、点评历史全部保留，可随时把状态改回在册。",
                "转出学生", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        int n = ClassRosterService.BatchRemoveSoft(_book, ids);
        if (n == 0) { SetStatus("没有学生被改动", true); return; }
        SaveBook();
        RefreshAll();
        SetStatus($"已将 {n} 名学生标为已转出（档案保留）");
    }

    void BatchHardRemove()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        if (MessageBox.Show(this, $"彻底从主花名册移除选中的 {ids.Count} 名学生？\n\n· 只删除花名册里的条目；成绩中心 / 座位表考勤点评的历史记录不删除\n· 操作前会自动备份，可用「撤销上次修改」恢复\n· 如果只是转学 / 转班，建议改用「转出」保留档案",
                "彻底移除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        int n = ClassRosterService.BatchRemoveHard(_book, ids);
        if (n == 0) { SetStatus("没有学生被移除", true); return; }
        SaveBook();
        RefreshAll();
        SetStatus($"已从花名册彻底移除 {n} 人（历史记录未删除）");
    }

    // ================= 导出 =================
    void ExportExchange()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "名单交换文件 (*.cbroster)|*.cbroster",
            FileName = $"花名册_{(_classFilter.Length > 0 ? _classFilter : "全部")}_{DateTime.Today:yyyyMMdd}.cbroster"
        };
        if (dlg.ShowDialog(this) != true) return;
        var file = RosterSources.BuildExchangeFile(_book, _classFilter);
        if (!SeatStore.WriteRosterExchange(dlg.FileName, file))
        {
            SetStatus("导出名单失败：无法写入目标文件", true);
            return;
        }
        SetStatus($"已导出名单 {file.Students.Count} 人 → {Path.GetFileName(dlg.FileName)}");
    }

    void ExportExcel()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"花名册_{(_classFilter.Length > 0 ? _classFilter : "全部")}_{DateTime.Today:yyyyMMdd}.xlsx"
        };
        if (dlg.ShowDialog(this) != true) return;
        bool onlyActive = _statusFilter == RosterConst.StatusActive || _statusFilter.Length == 0;
        if (!RosterSources.ExportExcel(_book, _classFilter, dlg.FileName, out string err, onlyActive))
        {
            SetStatus(err.Length > 0 ? err : "导出 Excel 失败", true);
            MessageBox.Show(this, err.Length > 0 ? err : "导出 Excel 失败", "导出 Excel", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus("已导出 Excel → " + Path.GetFileName(dlg.FileName));
    }

    // ================= 来源同步 =================
    /// <summary>当前视图限定的班级集合；管理员「全部班级」时为 null（不限）。</summary>
    HashSet<string>? SyncViewScope()
    {
        if (_classFilter.Length > 0) return new HashSet<string>(StringComparer.Ordinal) { _classFilter };
        if (IsAdmin) return null;
        return AllowedClasses().ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>来源表格缺班级列时使用的默认班级。</summary>
    string DefaultClassForSync()
    {
        if (_classFilter.Length > 0) return _classFilter;
        if (!IsAdmin)
        {
            var allowed = AllowedClasses();
            if (allowed.Count == 1) return allowed[0];
        }
        return "";
    }

    List<RosterIncomingStudent> ScopeIncoming(List<RosterIncomingStudent> incoming, HashSet<string>? viewScope)
    {
        if (viewScope == null) return incoming;
        return incoming.Where(x =>
        {
            string c = ClassRosterService.NormClass(x.ClassKey);
            return c.Length == 0 || viewScope.Contains(c);
        }).ToList();
    }

    void ShowSyncPreview(List<RosterIncomingStudent> incoming, string source, string note, bool fieldsMutated)
    {
        var viewScope = SyncViewScope();
        // 「疑似转出」只在限定范围内比对：管理员全校视图下收敛到本次来源涉及的班级，
        // 防止来源只含部分班时把其他班学生整批标成已转出。
        var leftScope = viewScope ?? incoming.Select(x => ClassRosterService.NormClass(x.ClassKey))
            .Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        var diff = ClassRosterService.BuildDiff(_book, incoming, source, null, null, leftScope);
        if (viewScope != null)
        {
            int removed = diff.Items.RemoveAll(i => i.Kind == "left" && !viewScope.Contains(ClassRosterService.NormClass(i.ClassKey)));
            diff.LeftPending = Math.Max(0, diff.LeftPending - removed);
        }
        bool allowMarkLeft = diff.LeftPending > 0;
        var w = new RosterSyncWindow(this, diff, source, allowMarkLeft, note);
        if (w.ShowDialog() != true)
        {
            // 取消：撤销导入前在内存里新登记的未知列（未写盘）
            if (fieldsMutated) _book = ClassRosterStore.Load();
            return;
        }
        var (a, r, u, s) = ClassRosterService.ApplyDiff(_book, diff, source, w.MarkLeftAsLeft);
        SaveBook();
        RefreshAll();
        string msg = $"同步完成：新增 {a} / 改名 {r} / 更新 {u}";
        if (s > 0) msg += $" / 跳过冲突 {s}";
        if (w.MarkLeftAsLeft && diff.LeftPending > 0) msg += $" / 标记转出 {diff.LeftPending}";
        SetStatus(msg);
    }

    void SyncFromExcel()
    {
        if (!GuardScope()) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择学生名单电子表格",
            Filter = "电子表格 (*.xlsx;*.xlsm;*.csv)|*.xlsx;*.xlsm;*.csv|名单交换文件 (*.cbroster)|*.cbroster"
        };
        if (dlg.ShowDialog(this) != true) return;
        string path = dlg.FileName;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string scope = DefaultClassForSync();
        var viewScope = SyncViewScope();
        var incoming = new List<RosterIncomingStudent>();
        string source = RosterConst.SourceExcel;
        string note;
        bool fieldsMutated = false;

        if (ext == ".cbroster")
        {
            incoming = RosterSources.FromExchangeFile(path, out string ferr);
            if (ferr.Length > 0)
            {
                MessageBox.Show(this, ferr, "导入名单", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            note = $"{Path.GetFileName(path)}（名单交换文件，{incoming.Count} 人）";
        }
        else
        {
            var sheet = RosterSources.ParseSheet(path, scope);
            if (sheet.Error.Length > 0 || sheet.Rows.Count == 0)
            {
                MessageBox.Show(this, sheet.Error.Length > 0 ? sheet.Error : "表格里没有识别到学生姓名。",
                    "导入电子表格", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var selected = sheet.UnknownHeaders;
            if (sheet.UnknownHeaders.Count > 0)
            {
                var pick = new RosterHeaderPickWindow(sheet.UnknownHeaders, this);
                if (pick.ShowDialog() != true) return;
                selected = pick.Selected;
            }
            if (selected.Count > 0)
            {
                int created = RosterSources.MaterializeExtraFields(_book, sheet, selected);
                fieldsMutated = created > 0;
            }
            if (selected.Count < sheet.UnknownHeaders.Count)
            {
                var keep = new HashSet<string>(selected, StringComparer.Ordinal);
                foreach (var row in sheet.Rows)
                    foreach (var k in row.Extra.Keys.ToList())
                        if (k.StartsWith("new:", StringComparison.Ordinal) && !keep.Contains(k[4..])) row.Extra.Remove(k);
            }
            incoming = sheet.Rows;
            note = $"{Path.GetFileName(path)} · 识别 {sheet.Rows.Count} 行" + (sheet.HasHeader ? "" : "（无表头：首列姓名、次列学号）")
                   + (selected.Count > 0 ? $" · 新登记 {selected.Count} 列" : "");
        }

        incoming = ScopeIncoming(incoming, viewScope);
        if (incoming.Count == 0)
        {
            if (fieldsMutated) _book = ClassRosterStore.Load();
            MessageBox.Show(this, scope.Length > 0 ? $"来源里没有「{scope}」班的学生。" : "来源里没有可同步的学生。",
                "导入电子表格", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShowSyncPreview(incoming, source, note, fieldsMutated);
    }

    void SyncFromGrades()
    {
        if (!GuardScope()) return;
        GradeBook gb;
        try { gb = GradeStore.Load(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读取成绩中心花名册失败：" + ex.Message, "从成绩中心同步", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (gb.Roster == null || gb.Roster.Count == 0)
        {
            MessageBox.Show(this, "成绩中心里还没有花名册数据。\n先在「成绩中心」导入成绩或重建花名册后，再回来同步。",
                "从成绩中心同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string scope = DefaultClassForSync();
        var incoming = ScopeIncoming(RosterSources.FromGradeBook(gb, scope), SyncViewScope());
        if (incoming.Count == 0)
        {
            MessageBox.Show(this, scope.Length > 0 ? $"成绩中心花名册里没有「{scope}」班的在册学生。" : "成绩中心花名册里没有可同步的在册学生。",
                "从成绩中心同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShowSyncPreview(incoming, RosterConst.SourceGrades, $"成绩中心花名册（在册 {incoming.Count} 人）", false);
    }

    void SyncFromSeat()
    {
        if (!GuardScope()) return;
        SeatRoster seat;
        try { seat = SeatStore.LoadRoster(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "读取座位表名单失败：" + ex.Message, "从座位表同步", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var incoming = RosterSources.FromSeatRoster(seat);
        if (incoming.Count == 0)
        {
            MessageBox.Show(this, "座位表里还没有名单（或名单为空）。\n先打开座位表导入名单并保存后，再回来同步。",
                "从座位表同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string scope = ClassRosterService.NormClass(string.IsNullOrWhiteSpace(seat.ClassKey) ? seat.ClassName : seat.ClassKey);
        if (!IsAdmin && scope.Length > 0 && !AllowedClasses().Contains(scope))
        {
            MessageBox.Show(this, $"座位表当前班级是「{scope}」，不在你的花名册维护范围内，无法同步。",
                "从座位表同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string clsName = string.IsNullOrWhiteSpace(seat.ClassName) ? scope : seat.ClassName;
        ShowSyncPreview(incoming, RosterConst.SourceSeat, $"座位表「{clsName}」（在册 {incoming.Count} 人）", false);
    }
}
