using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClassBulletinApp.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
// 项目同时引用了 WPF 与 WinForms（均有同名类型），此处用别名消歧义
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using TextBox = System.Windows.Controls.TextBox;

namespace ClassBulletinApp;

/// <summary>
/// r239 值日安排编辑框：左岗位栏（列表末尾「+ 添加」+ 双击原位改名 + 拖动排序 + 右键菜单）
/// 与右岗位矩阵（岗位横向、星期纵向）。
/// <para>改动先在内存里编辑，点「确定」才落盘；同格旧条目合并时保留第一条 Id，其余打墓碑。</para>
/// </summary>
public partial class DutyEditWindow : Window
{
    private const string KeySep = "\u001f";

    private readonly DutyBoard _draft;
    private readonly List<DutyItem> _originalItems;
    private readonly List<DutyItem> _tombstones = new();
    private readonly List<DutyMatrixEntry> _merged;
    private readonly Dictionary<string, DutyRole> _roleIds = new(StringComparer.Ordinal);
    private readonly ObservableCollection<RoleItem> _roleRows = new();
    private readonly ObservableCollection<MatrixRow> _rows = new();
    private readonly RoleItem _addRow = new() { Name = "+ 添加", IsAddRow = true };

    private RoleItem? _editingRole;
    private string _editingOriginalName = "";
    private RoleItem? _dragRole;
    private Point _dragStart;
    private bool _dragging;

    /// <summary>诊断用的矩阵表格别名；老断言仍叫 GridItems，实际是岗位矩阵。</summary>
    internal DataGrid GridItems => GridMatrix;

    /// <summary>r239 诊断：岗位行数（含末尾的「+ 添加」）。</summary>
    internal int RoleRowCount => _roleRows.Count;
    internal int RoleCount => RoleNames.Count();
    internal bool LastRowIsAdd => _roleRows.Count > 0 && ReferenceEquals(_roleRows[_roleRows.Count - 1], _addRow);

    /// <summary>r254 诊断：周表此刻摆了几行（5 天 = 6 行，7 天 = 8 行）。</summary>
    internal int WeekRowCount => _rows.Count;

    /// <summary>r254 诊断：矩阵下方那句「周末安排还在」的提示，此刻是否露着 / 说了什么。</summary>
    internal bool WeekDaysHintVisible => TxtWeekDaysHint != null && TxtWeekDaysHint.Visibility == Visibility.Visible;
    internal string WeekDaysHintText => TxtWeekDaysHint?.Text ?? "";

    /// <summary>r254 诊断：读一格的内容（当天那行不在视图里时返回空串，正好用来验「确实藏起来了」）。</summary>
    internal string WeekCellText(string day, string role)
        => _rows.FirstOrDefault(r => string.Equals(r.Day, day, StringComparison.Ordinal))
                ?.Cells.FirstOrDefault(c => string.Equals(c.Role, role, StringComparison.Ordinal))
                ?.Names ?? "";

    /// <summary>r254 诊断：往草稿里塞一条安排（只在内存里，不落盘），用来造「周末还有数据」的场景。</summary>
    internal void DiagSeedDuty(string day, string role, string names)
    {
        // 岗位列表里没有这一列就先补上（跟真人「先加岗位、再填格子」一个顺序），否则矩阵里没这列
        if (!_roleRows.Any(r => !r.IsAddRow && string.Equals(r.Name, role, StringComparison.Ordinal)))
            AddRoleCore(role);
        _draft.Items.Add(new DutyItem { Day = day, Duty = role, Names = names });
        _merged.Clear();
        _merged.AddRange(DutyPresentation.Merge(_draft));
        RebuildMatrix();
        UpdateWeekDaysHint();
    }

    /// <summary>r254 诊断：像真人一样拨「5 天 / 7 天」下拉（走真实的 SelectionChanged）。</summary>
    internal void DiagSelectWeekDays(int days)
    {
        foreach (var item in CbWeekDays.Items)
        {
            if (item is global::System.Windows.Controls.ComboBoxItem ci && (ci.Tag as string) == days.ToString())
            {
                CbWeekDays.SelectedItem = ci;
                return;
            }
        }
    }

    private string _theme = "green";
    private bool _loading;

    /// <summary>r254：给「5 天 / 7 天」下拉灌初值时压住 SelectionChanged，别触发重建矩阵。</summary>
    private bool _loadingWeekDays;

    /// <summary>r69 沿用：全窗一条字体工具条，按焦点切换作用对象。</summary>
    private FocusStyleBinder? _binder;

    private sealed class MatrixRow
    {
        public string Day { get; init; } = "";
        public ObservableCollection<MatrixCell> Cells { get; } = new();
    }

    private sealed class MatrixCell : INotifyPropertyChanged
    {
        private string _names = "";
        public string Role { get; set; } = "";
        public string Names
        {
            get => _names;
            set { if (_names == value) return; _names = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Names))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>岗位栏的一行。IsAddRow=true 是列表末尾的固定「+ 添加」。</summary>
    private sealed class RoleItem : INotifyPropertyChanged
    {
        private string _name = "";
        private bool _isEditing;

        public bool IsAddRow { get; init; }
        public bool IsNew { get; set; }
        public string Name
        {
            get => _name;
            set { if (_name == value) return; _name = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name))); }
        }
        public bool IsEditing
        {
            get => _isEditing;
            set { if (_isEditing == value) return; _isEditing = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEditing))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class ThemeOption
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public SolidColorBrush Background { get; init; } = Brushes.White;
    }

    /// <summary>主题下拉右边那枚「显示 / 隐藏便签」按钮的桥，窗口关掉时自己摘事件。</summary>
    private NoteVisibilityButtonBinder? _visibleBinder;

    public DutyEditWindow()
    {
        InitializeComponent();

        _visibleBinder = new NoteVisibilityButtonBinder(BtnToggleVisible, NoteKind.Duty);

        _draft = Clone(Store.LoadDuty());
        _originalItems = (_draft.Items ?? new List<DutyItem>()).ToList();
        _tombstones.AddRange(_originalItems.Where(x => x.Deleted));
        _merged = DutyPresentation.Merge(_draft);

        _loading = true;
        CbTheme.ItemsSource = HomeworkThemes.Presets
            .Select(t => new ThemeOption
            {
                Key = t.Key,
                Name = t.Name,
                Background = ThemeHelper.Brush(t.Background, Colors.White)
            })
            .ToList();

        TxtTitle.Text = _draft.Title ?? "";
        // 留空时预览也得有字：显示按当前展示模式算出来的默认标题，别让老师对着空白猜
        TxtTitle.TextChanged += (_, _) => RefreshPreviewTitle();
        RefreshPreviewTitle();
        ChkHighlight.IsChecked = _draft.HighlightToday;
        ChkLocked.IsChecked = NoteLock.Load(DutyWindow.PlacementKey);
        _theme = string.IsNullOrWhiteSpace(_draft.Theme) ? "green" : _draft.Theme;
        CbTheme.SelectedIndex = HomeworkThemes.IndexOf(_theme);

        _draft.TitleStyle ??= new TextStyle { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel };
        _draft.ContentStyle ??= new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel };
        _draft.DayStyle ??= new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel };
        _draft.DutyStyle ??= new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel };

        foreach (var r in _draft.Roles ?? new List<DutyRole>())
        {
            string name = DutyPresentation.RoleName(r.Name);
            if (name.Length == 0) continue;
            if (!_roleIds.ContainsKey(name)) _roleIds[name] = r.Clone();
            AddRoleCore(name);
        }
        foreach (string name in DutyPresentation.EffectiveRoles(_draft))
            if (FindRole(name) == null) AddRoleCore(name);

        _roleRows.Add(_addRow);

        foreach (string preset in DutyPresentation.PresetNames)
        {
            var mi = new MenuItem { Header = preset, Tag = preset };
            mi.Click += PresetMenuItem_Click;
            MiPresets.Items.Add(mi);
        }

        var mode = _draft.EffectiveViewMode();
        foreach (string m in new[] { DutyViewModes.TodayFold, DutyViewModes.Week, DutyViewModes.Role })
        {
            var item = new global::System.Windows.Controls.ComboBoxItem
            {
                Content = DutyPresentation.ModeLabel(m),
                Tag = m
            };
            CbViewMode.Items.Add(item);
            if (m == mode) CbViewMode.SelectedItem = item;
        }

        // r254：周表显示几天（5 = 工作日，7 = 含周末）。老数据 0 一律按 7 显示。
        _loadingWeekDays = true;
        int weekDays = _draft.EffectiveWeekDays;
        foreach (global::System.Windows.Controls.ComboBoxItem ci in CbWeekDays.Items)
        {
            if ((ci.Tag as string) == weekDays.ToString()) { CbWeekDays.SelectedItem = ci; break; }
        }
        if (CbWeekDays.SelectedItem == null && CbWeekDays.Items.Count > 1)
            CbWeekDays.SelectedIndex = 1;
        _loadingWeekDays = false;

        LbRoles.ItemsSource = _roleRows;
        RebuildMatrix();

        _binder = new FocusStyleBinder(this, PickStyle);
        _binder.Bind(TxtTitle, () => _draft.TitleStyle, "卡片标题");
        _binder.Bind(GridMatrix, ResolveGridStyle);
        GridMatrix.CurrentCellChanged += (_, __) =>
        {
            if (GridMatrix.IsKeyboardFocusWithin)
            {
                var (st, name) = ResolveGridStyle();
                _binder.Activate(st, name);
            }
        };

        _loading = false;
        GlassChrome.Prepare(this);
    }

    /// <summary>星期列 → DayStyle，姓名格 → ContentStyle；岗位名的格式在双击改名时激活。</summary>
    private (TextStyle? Style, string Name) ResolveGridStyle()
    {
        var cell = GridMatrix.CurrentCell;
        int idx = cell.Column == null ? -1 : GridMatrix.Columns.IndexOf(cell.Column);
        return idx == 0 ? (_draft.DayStyle, "星期") : (_draft.ContentStyle, "值日人员");
    }

    /// <summary>
    /// 深拷贝一份草稿：取消时直接丢弃，磁盘上的数据一点没动。
    /// <para>★ 身份字段和岗位 / 展示元数据都要拷，否则保存一次就把 Id 或班级岗位洗掉。</para>
    /// </summary>
    private static DutyBoard Clone(DutyBoard b) => new()
    {
        ClassKey = b.ClassKey,
        SchemaRev = b.SchemaRev,
        Title = b.Title,
        TitleStyle = (b.TitleStyle ?? new TextStyle { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
        ContentStyle = (b.ContentStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
        DayStyle = (b.DayStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
        DutyStyle = (b.DutyStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
        Theme = b.Theme,
        HighlightToday = b.HighlightToday,
        OnlyToday = b.OnlyToday,
        Roles = (b.Roles ?? new List<DutyRole>()).Select(x => x.Clone()).ToList(),
        ViewMode = b.ViewMode ?? "",
        WeekDays = b.WeekDays,
        UpdatedAt = b.UpdatedAt,
        Items = (b.Items ?? new List<DutyItem>())
            .Select(x => new DutyItem
            {
                Id = x.Id, Deleted = x.Deleted, Origin = x.Origin, Parent = x.Parent,
                FieldHlc = new Dictionary<string, string>(x.FieldHlc ?? new()),
                Day = x.Day, Duty = x.Duty, Names = x.Names
            })
            .ToList()
    };

    // ---------- 岗位数据 ----------
    private IEnumerable<string> RoleNames => _roleRows.Where(r => !r.IsAddRow).Select(r => r.Name);
    private List<string> RoleNameList() => RoleNames.ToList();
    private RoleItem? FindRole(string name)
        => _roleRows.FirstOrDefault(r => !r.IsAddRow && string.Equals(r.Name, name, StringComparison.Ordinal));
    private RoleItem? SelectedRole => LbRoles.SelectedItem as RoleItem;

    private RoleItem AddRoleCore(string name)
    {
        name = DutyPresentation.RoleName(name);
        var item = new RoleItem { Name = name };
        int at = _roleRows.Contains(_addRow) ? _roleRows.IndexOf(_addRow) : _roleRows.Count;
        _roleRows.Insert(at, item);
        return item;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            var nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private RoleItem? RoleAtPoint(Point p)
    {
        var hit = VisualTreeHelper.HitTest(LbRoles, p)?.VisualHit;
        while (hit != null)
        {
            if (hit is ListBoxItem li) return LbRoles.ItemContainerGenerator.ItemFromContainer(li) as RoleItem;
            hit = VisualTreeHelper.GetParent(hit);
        }
        return SelectedRole;
    }

    private void FocusRoleEditBox(RoleItem item)
    {
        LbRoles.SelectedItem = item;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var container = LbRoles.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
            var box = FindVisualChild<TextBox>(container);
            if (box == null) return;
            box.Focus();
            box.SelectAll();
        }), DispatcherPriority.Input);
    }

    /// <summary>
    /// 预览标题：老师填了就用填的；留空则显示「按当前展示模式自动生成」的那一个，
    /// 和便签 / 桌面背景实际显示的字一致（今天值日 / 值日安排表）。
    /// </summary>
    private void RefreshPreviewTitle()
    {
        string t = (TxtTitle.Text ?? "").Trim();
        if (t.Length > 0) { PreviewTitle.Text = t; return; }
        PreviewTitle.Text = _draft.EffectiveViewMode() == DutyViewModes.TodayFold
            ? DutyBoard.TodayDutyTitle
            : DutyBoard.AllDutyTitle;
    }

    private void BeginEdit(RoleItem item)
    {
        if (item.IsAddRow) { BeginAdd(); return; }
        if (_editingRole != null && !ReferenceEquals(_editingRole, item)) CommitRoleEdit(_editingRole);
        _editingRole = item;
        _editingOriginalName = item.Name;
        item.IsEditing = true;
        _binder?.Activate(_draft.DutyStyle, "岗位名");
        FocusRoleEditBox(item);
    }

    private void BeginAdd()
    {
        if (_editingRole != null) CommitRoleEdit(_editingRole);
        var item = new RoleItem { Name = "", IsNew = true };
        int at = _roleRows.Contains(_addRow) ? _roleRows.IndexOf(_addRow) : _roleRows.Count;
        _roleRows.Insert(at, item);
        _editingRole = item;
        _editingOriginalName = "";
        item.IsEditing = true;
        _binder?.Activate(_draft.DutyStyle, "岗位名");
        FocusRoleEditBox(item);
    }

    private void CancelEdit(RoleItem item, bool rebuild)
    {
        if (!item.IsEditing) return;
        item.Name = item.IsNew ? "" : _editingOriginalName;
        item.IsEditing = false;
        if (item.IsNew) _roleRows.Remove(item);
        if (ReferenceEquals(_editingRole, item)) _editingRole = null;
        if (rebuild) RebuildMatrix();
    }

    private void CommitRoleEdit(RoleItem item)
    {
        if (!item.IsEditing) return;
        string newName = DutyPresentation.RoleName(item.Name);
        if (newName.Length == 0) { CancelEdit(item, true); return; }

        var duplicate = _roleRows.FirstOrDefault(r =>
            !r.IsAddRow && !ReferenceEquals(r, item) && string.Equals(r.Name, newName, StringComparison.Ordinal));
        if (duplicate != null)
        {
            MessageBox.Show(this, "已经有同名的岗位了：", "值日安排", MessageBoxButton.OK, MessageBoxImage.Warning);
            CancelEdit(item, true);
            return;
        }

        bool wasNew = item.IsNew;
        string oldName = _editingOriginalName;
        var map = CollectCurrentCells();

        if (wasNew)
        {
            _roleIds[newName] = new DutyRole { Id = Guid.NewGuid().ToString("N"), Name = newName };
            item.IsNew = false;
        }
        else if (!string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            if (_roleIds.TryGetValue(oldName, out var role))
            {
                _roleIds.Remove(oldName);
                role.Name = newName;
                if (string.IsNullOrWhiteSpace(role.Id)) role.Id = Guid.NewGuid().ToString("N");
                _roleIds[newName] = role;
            }
            foreach (string key in map.Keys.Where(k => k.EndsWith(KeySep + oldName, StringComparison.Ordinal)).ToList())
                map[key.Replace(KeySep + oldName, KeySep + newName, StringComparison.Ordinal)] = map[key];
        }

        item.Name = newName;
        item.IsEditing = false;
        if (ReferenceEquals(_editingRole, item)) _editingRole = null;

        if (wasNew) RebuildMatrix(); else RebuildMatrixFromMap(map);
        LbRoles.SelectedItem = item;
    }

    private void DeleteRole(RoleItem? item)
    {
        if (item == null || item.IsAddRow) return;
        if (ReferenceEquals(_editingRole, item)) CancelEdit(item, false);
        var ask = MessageBox.Show(this, "删除岗位「" + item.Name + "」会清掉所有星期这一列的人名（条目会留墓碑）。确定吗？",
            "值日安排", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        _roleIds.Remove(item.Name);
        _roleRows.Remove(item);
        RebuildMatrix();
    }

    private void MoveRole(RoleItem? item, int delta)
    {
        if (item == null || item.IsAddRow) return;
        int idx = _roleRows.IndexOf(item);
        int to = idx + delta;
        if (idx < 0 || to < 0 || to >= _roleRows.Count - 1) return; // 不能越过「+ 添加」
        _roleRows.Move(idx, to);
        RebuildMatrix();
        LbRoles.SelectedItem = item;
    }

    // ---------- 列表交互：双击 / 右键 / 拖动 ----------
    /// <summary>单击「+ 添加」也直接进入原位输入，符合截图里的列表交互直觉。</summary>
    private void LbRoles_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var item = RoleAtPoint(e.GetPosition(LbRoles));
        if (item?.IsAddRow == true && !(_editingRole?.IsNew == true)) BeginAdd();
    }

    private void LbRoles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = RoleAtPoint(e.GetPosition(LbRoles)) ?? SelectedRole;
        if (item == null || item.IsEditing) return;
        if (item.IsAddRow)
        {
            // 单击已经进入新增输入框了，双击不要反复插入 / 撤销
            if (!(_editingRole?.IsNew == true)) BeginAdd();
        }
        else BeginEdit(item);
        e.Handled = true;
    }

    private void LbRoles_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2 && SelectedRole is { IsAddRow: false } r) { BeginEdit(r); e.Handled = true; }
        else if (e.Key == Key.Delete && SelectedRole is { IsAddRow: false } d) { DeleteRole(d); e.Handled = true; }
    }

    private void RoleTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not RoleItem item) return;
        if (e.Key == Key.Enter) { CommitRoleEdit(item); e.Handled = true; }
        else if (e.Key == Key.Escape) { CancelEdit(item, true); e.Handled = true; }
    }

    private void RoleTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box && box.DataContext is RoleItem item) CommitRoleEdit(item);
    }

    private void LbRoles_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        _dragRole = null;
        if (e.OriginalSource is TextBox) return;      // 正在原位改名，不启动拖动
        var item = RoleAtPoint(e.GetPosition(LbRoles));
        if (item == null || item.IsAddRow || item.IsEditing) return;
        _dragRole = item;
        _dragStart = e.GetPosition(LbRoles);
    }

    private void LbRoles_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragRole == null || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(LbRoles);
        if (Math.Abs(now.X - _dragStart.X) + Math.Abs(now.Y - _dragStart.Y) < 5) return;
        var item = _dragRole;
        _dragRole = null;
        _dragging = true;
        DragDrop.DoDragDrop(LbRoles, item, DragDropEffects.Move);
        _dragging = false;
    }

    private void LbRoles_DragOver(object sender, DragEventArgs e)
    {
        if (!_dragging) { e.Effects = DragDropEffects.None; return; }
        var target = RoleAtPoint(e.GetPosition(LbRoles));
        e.Effects = target != null && !target.IsAddRow ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void LbRoles_Drop(object sender, DragEventArgs e)
    {
        _dragging = false;
        if (e.Data.GetData(typeof(RoleItem)) is not RoleItem source || source.IsAddRow) return;
        var target = RoleAtPoint(e.GetPosition(LbRoles));
        if (target == null || target.IsAddRow || ReferenceEquals(source, target)) return;
        int from = _roleRows.IndexOf(source);
        int to = _roleRows.IndexOf(target);
        if (from < 0 || to < 0 || to >= _roleRows.Count - 1) return;
        _roleRows.Move(from, to);
        RebuildMatrix();
        LbRoles.SelectedItem = source;
        e.Handled = true;
    }

    private void MenuAdd_Click(object sender, RoutedEventArgs e) => BeginAdd();

    private void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRole is { IsAddRow: false } r) BeginEdit(r);
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e) => DeleteRole(SelectedRole);

    private void MenuLeft_Click(object sender, RoutedEventArgs e) => MoveRole(SelectedRole, -1);

    private void MenuRight_Click(object sender, RoutedEventArgs e) => MoveRole(SelectedRole, 1);

    private void PresetMenuItem_Click(object sender, RoutedEventArgs e)
    {
        string preset = (sender as MenuItem)?.Tag as string ?? "";
        bool added = false;
        foreach (string name in DutyPresentation.FromPreset(preset))
        {
            string role = DutyPresentation.RoleName(name);
            if (role.Length == 0 || FindRole(role) != null) continue;
            AddRoleCore(role);
            added = true;
        }
        if (added) RebuildMatrix();
    }

    // ---------- 矩阵 ----------
    private Dictionary<string, string> CollectCurrentCells()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in _rows)
            foreach (var cell in row.Cells)
                map[row.Day + KeySep + cell.Role] = (cell.Names ?? "").Trim();
        return map;
    }

    /// <summary>周表行：一天一行，含「每天」。</summary>
    private void CbWeekDays_SelectionChanged(object sender, global::System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loadingWeekDays || _loading) return;
        int days = (CbWeekDays.SelectedItem as global::System.Windows.Controls.ComboBoxItem)?.Tag as string == "5" ? 5 : 7;
        if (_draft.EffectiveWeekDays == days) return;
        _draft.WeekDays = days;
        StashHiddenTypedCells();   // 必须在 RebuildMatrix 之前：那几行马上就要被丢掉了
        RebuildMatrix();
        UpdateWeekDaysHint();
    }

    /// <summary>
    /// 把「马上就要看不见的那几天」里已经敲进去的人名收进 <c>_merged</c>。
    /// <para>★ 不收这一步会丢东西：切到 5 天后矩阵只重建 6 行，周末两行连同里面的文字一起消失；
    /// 再切回 7 天时那些格子只能从 <c>_merged</c> 取原文，刚敲的字就白敲了。</para>
    /// <para>收进 _merged 还有个好处 —— 保存时按 (星期, 岗位) 找得到它，不会被当成「旧条目」打墓碑。</para>
    /// </summary>
    private void StashHiddenTypedCells()
    {
        var visible = new HashSet<string>(DutyItem.DaysFor(_draft.EffectiveWeekDays), StringComparer.Ordinal);
        foreach (var kv in CollectCurrentCells())
        {
            int cut = kv.Key.IndexOf(KeySep, StringComparison.Ordinal);
            if (cut < 0) continue;
            string day = kv.Key[..cut];
            string role = kv.Key[(cut + KeySep.Length)..];
            if (visible.Contains(day)) continue;

            var entry = _merged.FirstOrDefault(x => x.Day == day && x.Role == role);
            if (entry == null) _merged.Add(new DutyMatrixEntry { Day = day, Role = role, Names = kv.Value });
            else entry.Names = kv.Value;
        }
    }

    /// <summary>当前界面上选的周表天数。</summary>
    private int SelectedWeekDays
        => (CbWeekDays.SelectedItem as global::System.Windows.Controls.ComboBoxItem)?.Tag as string == "5" ? 5 : 7;

    /// <summary>
    /// 5 天视图下如果周六 / 周日还有安排，明确说一句「没删，切过去就能改」。
    /// <para>★ 不说这一句，老师切到 5 天看见周末那两行没了，第一反应是"我排的值日丢了"。</para>
    /// <para>条数从 _merged 数（不是从界面行数）：周末那两行此刻本来就不在界面上，
    /// 而且刚敲进去还没保存的也会被 StashHiddenTypedCells 收进来，数它才准。</para>
    /// </summary>
    private void UpdateWeekDaysHint()
    {
        if (TxtWeekDaysHint == null) return;
        if (SelectedWeekDays != 5)
        {
            TxtWeekDaysHint.Visibility = Visibility.Collapsed;
            return;
        }

        int total = _merged.Count(x =>
            (string.Equals(x.Day, "周六", StringComparison.Ordinal) || string.Equals(x.Day, "周日", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(x.Names));

        TxtWeekDaysHint.Text = total > 0
            ? "本班还有 " + total + " 条周末（周六 / 周日）安排，5 天视图里不显示。切到「7 天（含周末）」就能看和改 —— 数据一直留着，没有删。"
            : "当前是 5 天视图：只排「每天 + 周一至周五」。周末要排的话切到「7 天（含周末）」。";
        TxtWeekDaysHint.Visibility = Visibility.Visible;
    }

    private void RebuildMatrix()
    {
        var current = _rows.Count > 0 ? CollectCurrentCells() : new Dictionary<string, string>(StringComparer.Ordinal);
        var names = RoleNameList();

        _rows.Clear();
        GridMatrix.Columns.Clear();
        GridMatrix.Columns.Add(new DataGridTextColumn
        {
            Header = "星期",
            Binding = new System.Windows.Data.Binding(nameof(MatrixRow.Day)) { Mode = System.Windows.Data.BindingMode.OneWay },
            IsReadOnly = true,
            Width = new DataGridLength(88)
        });

        for (int i = 0; i < names.Count; i++)
        {
            string role = names[i];
            GridMatrix.Columns.Add(new DataGridTextColumn
            {
                Header = role,
                Binding = new System.Windows.Data.Binding($"Cells[{i}].Names")
                {
                    Mode = System.Windows.Data.BindingMode.TwoWay,
                    UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
                },
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
        }

        // r254：按「5 天 / 7 天」摆行；让这一处与便签、壁纸共用同一个列表，避免三处口径不一致
        foreach (string day in DutyItem.DaysFor(_draft.EffectiveWeekDays))
        {
            var row = new MatrixRow { Day = day };
            foreach (string role in names)
            {
                string key = day + KeySep + role;
                string cellText = current.TryGetValue(key, out var typed) ? typed : DutyPresentation.CellText(_merged, day, role);
                row.Cells.Add(new MatrixCell { Role = role, Names = cellText });
            }
            _rows.Add(row);
        }

        GridMatrix.ItemsSource = _rows;
    }

    private void RebuildMatrixFromMap(Dictionary<string, string> map)
    {
        var names = RoleNameList();
        GridMatrix.Columns.Clear();
        GridMatrix.Columns.Add(new DataGridTextColumn
        {
            Header = "星期",
            Binding = new System.Windows.Data.Binding(nameof(MatrixRow.Day)) { Mode = System.Windows.Data.BindingMode.OneWay },
            IsReadOnly = true,
            Width = new DataGridLength(88)
        });
        for (int i = 0; i < names.Count; i++)
        {
            string role = names[i];
            GridMatrix.Columns.Add(new DataGridTextColumn
            {
                Header = role,
                Binding = new System.Windows.Data.Binding($"Cells[{i}].Names")
                {
                    Mode = System.Windows.Data.BindingMode.TwoWay,
                    UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
                },
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
        }
        foreach (var row in _rows)
        {
            for (int i = 0; i < row.Cells.Count && i < names.Count; i++)
            {
                var cell = row.Cells[i];
                cell.Role = names[i];
                string key = row.Day + KeySep + cell.Role;
                cell.Names = map.TryGetValue(key, out var v) ? v : "";
            }
        }
        GridMatrix.ItemsSource = null;
        GridMatrix.ItemsSource = _rows;
    }

    private void BtnFillWeek_Click(object sender, RoutedEventArgs e)
    {
        var fixedRow = _rows.FirstOrDefault(r => r.Day == "每天");
        if (fixedRow == null) return;
        int filled = 0;
        foreach (var fixedCell in fixedRow.Cells)
        {
            string names = (fixedCell.Names ?? "").Trim();
            if (names.Length == 0) continue;
            foreach (var row in _rows)
            {
                if (row.Day == "每天" || row.Day == "周六" || row.Day == "周日") continue;
                var cell = row.Cells.FirstOrDefault(c => c.Role == fixedCell.Role);
                if (cell != null && string.IsNullOrWhiteSpace(cell.Names)) { cell.Names = names; filled++; }
            }
        }
        if (filled == 0) MessageBox.Show("没有需要补的空格（可能「每天」那行还没填，或周一到周五都已有内容）。", "值日安排");
    }

    // ---------- 原有事件 ----------
    private void CbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CbTheme.SelectedItem is ThemeOption opt) _theme = opt.Key;
    }

    private void Style_Changed(object? sender, EventArgs e)
    {
        // 预览由 TextStylePicker 自己负责；保留钩子便于将来扩展
    }

    // ---------- 保存 ----------
    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_editingRole != null) CommitRoleEdit(_editingRole);

            GridMatrix.CommitEdit(DataGridEditingUnit.Cell, true);
            GridMatrix.CommitEdit(DataGridEditingUnit.Row, true);

            var live = new List<DutyItem>();
            var used = new HashSet<DutyItem>();

            foreach (var row in _rows)
            {
                foreach (var cell in row.Cells)
                {
                    string names = (cell.Names ?? "").Trim();
                    if (names.Length == 0) continue;

                    var entry = _merged.FirstOrDefault(x => x.Day == row.Day && x.Role == cell.Role);
                    if (entry?.Primary != null)
                    {
                        var primary = entry.Primary;
                        primary.Day = row.Day;
                        primary.Duty = cell.Role;
                        primary.Names = names;
                        primary.Deleted = false;
                        entry.Names = names;
                        live.Add(primary);
                        used.Add(primary);

                        foreach (var dup in entry.Duplicates)
                        {
                            dup.Deleted = true;
                            dup.Names = "";
                            used.Add(dup);
                            if (!_tombstones.Contains(dup)) _tombstones.Add(dup);
                        }
                    }
                    else
                    {
                        var item = new DutyItem { Day = row.Day, Duty = cell.Role, Names = names };
                        live.Add(item);
                        used.Add(item);
                    }
                }
            }

            // 没被任何单元格采用的旧条目（删岗位 / 清空 / 改星期）一律打墓碑，不物理删
            // ★ r254：5 天视图下矩阵里根本没有周六 / 周日那几行，这些条目当然不在 used 里 ——
            //   不能顺手当「被删掉」打墓碑，否则老师切到 5 天保存一次，周末安排就真没了，
            //   跟界面上那句「数据一直留着」直接打架。只处理「本来该显示却没被采用」的那些天。
            var visibleDays = new HashSet<string>(DutyItem.DaysFor(SelectedWeekDays), StringComparer.Ordinal);
            foreach (var old in _originalItems)
            {
                if (used.Contains(old)) continue;
                string oldDay = string.IsNullOrWhiteSpace(old.Day) ? "周一" : old.Day.Trim();
                if (!visibleDays.Contains(oldDay)) continue;
                old.Deleted = true;
                old.Names = "";
                if (!_tombstones.Contains(old)) _tombstones.Add(old);
            }

            var roles = new List<DutyRole>();
            foreach (string name in RoleNames)
            {
                if (!_roleIds.TryGetValue(name, out var r))
                    r = new DutyRole { Id = Guid.NewGuid().ToString("N"), Name = name };
                else
                    r.Name = name;
                roles.Add(r.Clone());
            }

            string viewMode = (CbViewMode.SelectedItem as global::System.Windows.Controls.ComboBoxItem)?.Tag as string
                              ?? DutyViewModes.TodayFold;
            if (!DutyViewModes.IsValid(viewMode)) viewMode = DutyViewModes.TodayFold;

            var board = new DutyBoard
            {
                ClassKey = _draft.ClassKey,
                SchemaRev = _draft.SchemaRev,
                Title = (TxtTitle.Text ?? "").Trim(),
                TitleStyle = (_draft.TitleStyle ?? new TextStyle { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
                ContentStyle = (_draft.ContentStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
                DayStyle = (_draft.DayStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
                DutyStyle = (_draft.DutyStyle ?? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }).Clone(),
                Theme = _theme,
                HighlightToday = ChkHighlight.IsChecked == true,
                OnlyToday = viewMode != DutyViewModes.Week,
                Roles = roles,
                ViewMode = viewMode,
                // r254：周表 5 天 / 7 天只影响「显示几天」，数据一条不删
                WeekDays = SelectedWeekDays,
                Items = live.Concat(_tombstones).Distinct().ToList(),
                UpdatedAt = DateTime.Now
            };

            Store.SaveDuty(board);
            NoteLock.Save(DutyWindow.PlacementKey, ChkLocked.IsChecked == true);
            if (Store.LastWriteError != null)
            {
                MessageBox.Show("保存值日安排失败：" + Store.LastWriteError +
                                "\n\n改动没有写进磁盘，关掉重开会回到原来的名单。",
                    "值日安排", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (Store.LoadSettings().Backdrop?.ShowDuty == true)
                BackdropService.Apply(silent: true, out _);

            AppEvents.RaiseDutyChanged();
            AppEvents.RaiseBackdropChanged();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存值日安排失败：" + ex.Message, "值日安排", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>手写输入兜底入口（悬浮球被隐藏时用）：识别结果插回最后点过的输入框。</summary>
    private void BtnHand_Click(object sender, RoutedEventArgs e) => HandwritingService.Open(this);
}
