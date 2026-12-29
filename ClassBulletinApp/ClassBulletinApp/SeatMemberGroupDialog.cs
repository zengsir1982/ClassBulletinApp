using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using TextWrapping = System.Windows.TextWrapping;
using ComboBox = System.Windows.Controls.ComboBox;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Grid = System.Windows.Controls.Grid;
using DragEventArgs = System.Windows.DragEventArgs;
using Point = System.Windows.Point;
using DataObject = System.Windows.DataObject;
using DragDropEffects = System.Windows.DragDropEffects;
using DragDrop = System.Windows.DragDrop;

namespace ClassBulletinApp;

/// <summary>
/// 分组方案 · 组内编号（分层）管理：方案下拉 / 新建 / 从位置小组转存；8 组卡片，
/// 成员行 1号…N号 带拖拽把手（拖到本组其他行=调序，拖到别组卡片/成员行=入组并按位置编号，拖到未分组托盘=移出）；
/// 「＋添加成员」从未分组名单挑人；未分组托盘 chips 可拖入组。取消还原，完成并应用写回。
/// </summary>
internal sealed class SeatMemberGroupDialog : Window
{
    const string DragFormat = "ClassBulletin.SeatMember";
    const string DropRow = "row", DropCard = "card", DropTray = "tray", DropChip = "chip";
    /// <summary>r334：小组名称上限（座位卡左上角角标只放得下 5 个字）。</summary>
    internal const int GroupNameMaxLength = 5;

    readonly MemberGroupsFile _target;
    readonly SeatingLayout _seating;
    readonly SeatRoster _roster;

    // 工作副本：取消时还原 _target
    string _activeId;
    List<MemberGroupScheme> _schemes;
    readonly List<MemberGroupScheme> _origSnapshot = new();
    string _origActiveId;

    ComboBox _cmbScheme = new();
    Grid _cardsGrid = new();
    StackPanel _trayChips = new();
    TextBlock _trayCount = SeatUi.Lbl("", 12, true, SeatUi.Ink);
    TextBlock _footInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
    Grid _previewHost = new();
    Button? _btnRenameScheme;
    Button? _btnDeleteScheme;
    bool _loading;

    // r333/r346：拖动反馈 —— 自研鼠标手势（同座位表）：整张姓名卡片浮起跟手 + 源卡淡出 + 落点高亮 / 插入线
    Canvas? _dragLayer;
    FrameworkElement? _dragSource;
    Border? _dragGhost;
    FrameworkElement? _dropHover;
    Brush? _dropHoverBg;
    Brush? _dropHoverBorder;
    System.Windows.Media.Effects.Effect? _dropHoverEffect;
    bool _dragArmed, _dragActive, _dragNoCapture;
    Point _dragStartPt;
    Vector _dragGrab;
    DropTarget? _dropTarget;
    int _dropInsert = -1;
    Border? _insertLine;
    string _dragSid = "";
    string _dragKind = "";
    int _dragRowIndex = -1;
    Border? _trayBorder;

    MemberGroupScheme? Active => _schemes.FirstOrDefault(s => s.Id == _activeId) ?? _schemes.FirstOrDefault();

    public SeatMemberGroupDialog(MemberGroupsFile groups, SeatingLayout seating, SeatRoster roster)
    {
        _target = groups;
        _seating = seating;
        _roster = roster;
        SeatService.EnsureDefaultScheme(groups);
        _schemes = groups.Schemes.Select(CloneScheme).ToList();
        _activeId = groups.ActiveSchemeId;
        if (_schemes.All(s => s.Id != _activeId) && _schemes.Count > 0) _activeId = _schemes[0].Id;
        _origSnapshot.AddRange(CloneSchemes(groups.Schemes));
        _origActiveId = groups.ActiveSchemeId;

        SeatUi.SetupWindow(this, "分组方案 · 组内编号", 1120, 760);
        MinWidth = 820;
        MinHeight = 560;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;

        // r333/r346：包一层 shell，拖动时把浮起的整张姓名卡片画在最上层（不参与命中，不挤布局）
        var shell = new Grid();
        shell.Children.Add(BuildBody());
        _dragLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        shell.Children.Add(_dragLayer);
        PreviewMouseLeftButtonDown += OnLiftMouseDown;
        PreviewMouseMove += OnLiftMouseMove;
        PreviewMouseLeftButtonUp += OnLiftMouseUp;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && (_dragArmed || _dragActive)) { EndDragVisual(); e.Handled = true; }
        };
        Content = shell;
        RenderAll();
    }

    static MemberGroupScheme CloneScheme(MemberGroupScheme s) => new()
    {
        Id = s.Id, Name = s.Name, CreatedFrom = s.CreatedFrom,
        Groups = s.Groups.Select(g => new MemberGroup
        {
            Id = g.Id, Name = g.Name, ColorKey = g.ColorKey, StudentIds = g.StudentIds.ToList()
        }).ToList()
    };

    static List<MemberGroupScheme> CloneSchemes(IEnumerable<MemberGroupScheme> src)
        => src.Select(CloneScheme).ToList();

    // =====================================================================
    // 布局
    // =====================================================================
    Grid BuildBody()
    {
        var root = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 标题
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 方案条
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 蓝色说明
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 组卡
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 托盘
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });              // 底栏

        // 标题
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        head.Children.Add(new Border
        {
            Width = 8, Height = 20, CornerRadius = new CornerRadius(2), Background = SeatUi.Primary,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
        });
        head.Children.Add(SeatUi.Lbl("分组方案 · 组内编号（分层）", 18, true, SeatUi.Ink));
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // 方案条
        var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lblScheme = SeatUi.Lbl("方案", 12.5, false, SeatUi.Muted);
        lblScheme.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(lblScheme, 0);
        bar.Children.Add(lblScheme);

        _cmbScheme = SeatUi.Combo();
        // SeatUi.Combo 默认带空 ItemsSource；不清掉会让后续 Items.Clear/Add 抛「ItemsSource 正在使用」
        _cmbScheme.ItemsSource = null;
        _cmbScheme.Width = 240;
        _cmbScheme.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            if (_cmbScheme.SelectedItem is ComboBoxItem it && it.Tag is string id)
            {
                _activeId = id;
                RenderAll();
            }
        };
        Grid.SetColumn(_cmbScheme, 1);
        bar.Children.Add(_cmbScheme);

        // r332：重命名 / 删除当前方案（工作副本，点「完成并应用」保存；取消关闭还原）
        _btnRenameScheme = SeatUi.BtnKind("重命名…", 30, "ghost", 10, 8, 12);
        _btnRenameScheme.Margin = new Thickness(6, 0, 0, 0);
        _btnRenameScheme.ToolTip = "修改当前方案名称（点「完成并应用」后保存）";
        _btnRenameScheme.Click += (_, _) => RenameScheme();

        _btnDeleteScheme = SeatUi.BtnKind("删除方案", 30, "danger", 10, 8, 12);
        _btnDeleteScheme.Margin = new Thickness(6, 0, 0, 0);
        _btnDeleteScheme.Click += (_, _) => DeleteActiveScheme(confirm: true);
        ToolTipService.SetShowOnDisabled(_btnDeleteScheme, true);

        var bFromPos = SeatUi.BtnKind("从位置小组转存…", 30, "ghost", 12, 8, 12.5);
        bFromPos.Margin = new Thickness(6, 0, 0, 0);
        bFromPos.Click += (_, _) => AddScheme(SchemeKind.FromPosition);

        var bNew = SeatUi.BtnKind("新建方案…", 30, "ghost", 12, 8, 12.5);
        bNew.Margin = new Thickness(6, 0, 0, 0);
        bNew.Click += (_, _) => AddScheme(SchemeKind.New);
        bNew.Visibility = Visibility.Collapsed;
        // 一个水平 StackPanel 并排按钮，避免同一列叠放、更避免同一控件挂两次父级
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        btns.Children.Add(_btnRenameScheme);
        btns.Children.Add(_btnDeleteScheme);
        btns.Children.Add(bFromPos);
        btns.Children.Add(bNew);
        Grid.SetColumn(btns, 2);
        bar.Children.Add(btns);

        var barHint = SeatUi.Lbl("座位表右上角的号取自此处的组内顺序", 11.5, false, SeatUi.Hint, TextAlignment.Right);
        barHint.Margin = new Thickness(8, 0, 0, 0);
        barHint.TextTrimming = TextTrimming.CharacterEllipsis;
        barHint.ToolTip = "座位表右上角的号取自此处的组内顺序";
        Grid.SetColumn(barHint, 3);
        bar.Children.Add(barHint);

        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        // 蓝色说明条 + 座位卡预览
        var infoBorder = new Border
        {
            Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 12, 10), Margin = new Thickness(0, 0, 0, 12)
        };
        var infoGrid = new Grid();
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var infoText = new StackPanel();
        infoText.Children.Add(SeatUi.Lbl("组内编号即分层号：每组按学习能力从强到弱排 1号 → N号（1号最强）；拖动调整顺序，编号随之改写；换座不影响编号。",
            12.5, true, SeatUi.PrimaryDark, wrap: TextWrapping.Wrap));
        infoText.Children.Add(SeatUi.Lbl("未分组学生右上角留空，左上角灰标「未分组」；拖进任一小组后立刻获得组内编号；点小组标题可改序号、起组名。",
            11, false, SeatUi.Body, margin: new Thickness(0, 4, 0, 0), wrap: TextWrapping.Wrap));
        Grid.SetColumn(infoText, 0);
        infoGrid.Children.Add(infoText);

        var prevWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        prevWrap.Children.Add(SeatUi.Lbl("座位卡效果", 11, false, SeatUi.Muted, margin: new Thickness(0, 0, 8, 0)));
        _previewHost = new Grid();
        prevWrap.Children.Add(_previewHost);
        Grid.SetColumn(prevWrap, 1);
        infoGrid.Children.Add(prevWrap);
        infoBorder.Child = infoGrid;
        Grid.SetRow(infoBorder, 2);
        root.Children.Add(infoBorder);

        // 组卡（4 列栅格，可滚动）
        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _cardsGrid, Padding = new Thickness(0, 0, 6, 0)
        };
        Grid.SetRow(sv, 3);
        root.Children.Add(sv);

        // 未分组托盘
        var tray = new Border
        {
            Background = SeatUi.Surface, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 10, 0, 0),
            Tag = new DropTarget(DropTray, "", -1)
        };
        _trayBorder = tray;
        var trayGrid = new Grid();
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _trayCount = SeatUi.Lbl("未分组", 12.5, true, SeatUi.Ink);
        _trayCount.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_trayCount, 0);
        trayGrid.Children.Add(_trayCount);

        _trayChips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var chipWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        chipWrap.Children.Add(_trayChips);
        Grid.SetColumn(chipWrap, 1);
        trayGrid.Children.Add(chipWrap);

        var trayHint = SeatUi.Lbl("拖到上方小组卡片即入组（自动排成该组编号）；未分组时右上角留空", 11, false, SeatUi.Hint, TextAlignment.Right);
        Grid.SetColumn(trayHint, 2);
        trayGrid.Children.Add(trayHint);
        tray.Child = trayGrid;
        Grid.SetRow(tray, 4);
        root.Children.Add(tray);

        // 底栏
        var foot = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _footInfo = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
        Grid.SetColumn(_footInfo, 0);
        foot.Children.Add(_footInfo);

        var bCancel = SeatUi.BtnKind("取消", 34, "ghost", 20, 8, 13);
        var bOk = SeatUi.BtnKind("完成并应用", 34, "primary", 20, 8, 13);
        bCancel.Click += (_, _) => { DialogResult = false; Close(); };
        bOk.Click += (_, _) =>
        {
            SyncWorkToTarget();
            DialogResult = true;
        };
        var btnsRight = new StackPanel { Orientation = Orientation.Horizontal };
        bCancel.Margin = new Thickness(0, 0, 8, 0);
        btnsRight.Children.Add(bCancel);
        btnsRight.Children.Add(bOk);
        Grid.SetColumn(btnsRight, 1);
        foot.Children.Add(btnsRight);
        Grid.SetRow(foot, 5);
        root.Children.Add(foot);

        Closing += (_, _) =>
        {
            // 未点「完成并应用」直接关闭窗口：还原为打开前内容
            if (DialogResult != true)
            {
                _target.Schemes = _origSnapshot;
                _target.ActiveSchemeId = _origActiveId;
            }
        };
        return root;
    }

    // =====================================================================
    // 渲染
    // =====================================================================
    void RenderAll()
    {
        _loading = true;
        try
        {
            _cmbScheme.Items.Clear();
            foreach (var s in _schemes)
                _cmbScheme.Items.Add(new ComboBoxItem { Content = s.Name, Tag = s.Id });
            var sel = _schemes.FirstOrDefault(s => s.Id == _activeId);
            _cmbScheme.SelectedIndex = sel != null ? _schemes.IndexOf(sel) : 0;
        }
        finally { _loading = false; }

        RenderCards();
        RenderTray();
        RenderPreview();
        RenderFooter();
        UpdateSchemeActions();
    }

    /// <summary>r332：方案操作按钮状态（只剩一个方案时禁止删除；至少保留一个方案）。</summary>
    void UpdateSchemeActions()
    {
        if (_btnRenameScheme != null) _btnRenameScheme.IsEnabled = _schemes.Count > 0;
        if (_btnDeleteScheme != null)
        {
            bool canDelete = _schemes.Count > 1;
            _btnDeleteScheme.IsEnabled = canDelete;
            _btnDeleteScheme.ToolTip = canDelete
                ? "删除当前方案（点「完成并应用」前取消窗口可还原）"
                : "至少保留一个分组方案，不能删除";
        }
    }

    void RenderCards()
    {
        _cardsGrid.Children.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardsGrid.RowDefinitions.Clear();
        var active = Active;
        if (active == null) return;
        const int cols = 4;
        for (int i = 0; i < cols; i++)
            _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int groupsCount = active.Groups.Count;
        int rowsCount = Math.Max(1, (groupsCount + cols - 1) / cols);
        for (int i = 0; i < rowsCount; i++)
            _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < groupsCount; i++)
        {
            var card = BuildGroupCard(active, active.Groups[i], i);
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            _cardsGrid.Children.Add(card);
        }
    }

    Border BuildGroupCard(MemberGroupScheme scheme, MemberGroup g, int index)
    {
        var stack = new StackPanel();
        var head = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        // r334：col0 让给「序号徽标 + 名称胶囊」，右侧提示在窄卡时自动省略而不是把名称挤掉
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // r334：小组标题 =（自定义名时）序号徽标 + 名称胶囊；整块可点，弹出修改序号 / 名称
        bool customName = !IsDefaultGroupName(g.Name, index);
        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (customName)
        {
            var (badgeFg, _, _) = SeatUi.TagColors(g.ColorKey);
            tagRow.Children.Add(new Border
            {
                Background = badgeFg, CornerRadius = new CornerRadius(5), Height = 20, MinWidth = 30,
                Padding = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0), IsHitTestVisible = false,
                Child = SeatUi.Lbl($"{index + 1}组", 10.5, true, Brushes.White, TextAlignment.Center)
            });
        }
        var tag = SeatUi.TagPill($"{g.Name} {g.StudentIds.Count} 人", g.ColorKey, 10.5, 6, 2);
        tagRow.Children.Add(tag);
        var tagBtn = new Button
        {
            Content = tagRow, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, FocusVisualStyle = null, Style = SeatUi.FlatBtnStyle(6),
            ToolTip = "点击修改小组序号 / 命名（如 火箭组）"
        };
        tagBtn.Click += (_, _) => EditGroup(g);
        var (_, _, tagEdge) = SeatUi.TagColors(g.ColorKey);
        tagBtn.MouseEnter += (_, _) => tag.BorderBrush = SeatUi.Primary;
        tagBtn.MouseLeave += (_, _) => tag.BorderBrush = tagEdge;
        Grid.SetColumn(tagBtn, 0);
        head.Children.Add(tagBtn);

        var right = SeatUi.Lbl("1号最强↓", 10, false, SeatUi.Hint, TextAlignment.Right);
        right.TextTrimming = TextTrimming.CharacterEllipsis;
        right.ToolTip = "组内从上到下按 1号…N号 排列，1号最强";
        Grid.SetColumn(right, 1);
        head.Children.Add(right);
        stack.Children.Add(head);

        for (int i = 0; i < g.StudentIds.Count; i++)
            stack.Children.Add(BuildMemberRow(g, g.StudentIds[i], i));

        var addBtn = new Button
        {
            Height = 28, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(7), FocusVisualStyle = null,
            Background = Brushes.Transparent, BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1),
            Foreground = SeatUi.Muted, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0),
            Content = "＋ 添加成员"
        };
        addBtn.Click += (_, _) => OpenAddMemberMenu(addBtn, g);
        stack.Children.Add(addBtn);

        var card = new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 10, 10, 10), Margin = new Thickness(4, 4, 4, 4),
            Child = stack
        };
        card.Tag = new DropTarget(DropCard, g.Id, -1);
        return card;
    }

    sealed record DropTarget(string Kind, string GroupId, int Index, string Sid = "");

    Border BuildMemberRow(MemberGroup g, string sid, int index)
    {
        var row = new Border
        {
            Background = SeatUi.GroupTint, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(4, 3, 5, 3), Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.SizeAll
        };
        row.Tag = new DropTarget(DropRow, g.Id, index, sid);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var no = new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left, Child = SeatUi.Lbl($"{index + 1}号", 10.5, true, SeatUi.PrimaryDark)
        };
        Grid.SetColumn(no, 0);
        grid.Children.Add(no);

        string nm = _roster.Find(sid)?.Name ?? sid;
        var nameLbl = SeatUi.Lbl(nm, 12.5, false, SeatUi.Ink);
        Grid.SetColumn(nameLbl, 1);
        grid.Children.Add(nameLbl);

        var handle = SeatUi.Lbl("≡", 15, true, SeatUi.Hint);
        handle.Cursor = Cursors.SizeAll;
        handle.ToolTip = "拖拽调整顺序 / 拖到其他小组改组 / 拖到未分组托盘移出";
        handle.Margin = new Thickness(6, 0, 2, 0);
        Grid.SetColumn(handle, 2);
        grid.Children.Add(handle);

        row.Child = grid;
        row.ToolTip = "按住拖动：整张姓名卡片浮起跟手移动，可移到其他小组 / 本组任意位置 / 未分组；右键也可移组";

        // 右键：移出小组 / 移到最前 / 移到最后
        row.ContextMenu = BuildRowMenu(g, sid);
        return row;
    }

    ContextMenu BuildRowMenu(MemberGroup g, string sid)
    {
        var menu = new ContextMenu();
        void Item(string text, Action act, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        Item("移到本组最前（1号）", () => MoveMember(sid, g.Id, 0));
        Item("移到本组最后", () => MoveMember(sid, g.Id, g.StudentIds.Count));
        menu.Items.Add(new Separator());
        Item("移出到未分组", () => MoveMember(sid, null, -1));
        // 移到其他小组子菜单
        var moveTo = new MenuItem { Header = "移到其他小组" };
        var active = Active;
        if (active != null)
            foreach (var other in active.Groups.Where(x => x.Id != g.Id))
            {
                var mi = new MenuItem { Header = GroupLabel(other) };
                string oid = other.Id;
                mi.Click += (_, _) => MoveMember(sid, oid, -1);
                moveTo.Items.Add(mi);
            }
        menu.Items.Add(moveTo);
        return menu;
    }

    void RenderTray()
    {
        _trayChips.Children.Clear();
        var active = Active;
        var grouped = new HashSet<string>(active?.Groups.SelectMany(g => g.StudentIds) ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        var ungrouped = _roster.ActiveStudents.Where(s => !string.IsNullOrWhiteSpace(s.StudentId) && !grouped.Contains(s.StudentId)).ToList();
        _trayCount.Text = $"未分组 {ungrouped.Count} 人";
        if (ungrouped.Count == 0)
        {
            _trayChips.Children.Add(SeatUi.Lbl("（全部学生都已入组）", 11.5, false, SeatUi.Hint));
            return;
        }
        foreach (var st in ungrouped)
        {
            string sid = st.StudentId;
            var chip = new Border
            {
                Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand, Child = SeatUi.Lbl(st.Name, 12, false, SeatUi.Ink),
                Tag = new DropTarget(DropChip, "", -1, sid),
                ToolTip = "按住拖动：姓名卡片浮起跟手，拖到小组卡片或成员行即入组；也可点击后选小组入组"
            };
            chip.MouseLeftButtonUp += (_, _) =>
            {
                var menu = new ContextMenu();
                var activeNow = Active;
                if (activeNow != null)
                    foreach (var g in activeNow.Groups)
                    {
                        var mi = new MenuItem { Header = $"加入「{GroupLabel(g)}」" };
                        string gid = g.Id;
                        mi.Click += (_, _) => MoveMember(sid, gid, -1);
                        menu.Items.Add(mi);
                    }
                menu.PlacementTarget = chip;
                menu.IsOpen = true;
            };
            _trayChips.Children.Add(chip);
        }
    }

    void RenderPreview()
    {
        _previewHost.Children.Clear();
        var active = Active;
        MemberGroup? g = active?.Groups.FirstOrDefault(x => x.StudentIds.Count > 0) ?? active?.Groups.FirstOrDefault();
        string groupName = g?.Name ?? "1组";
        string? sid = g?.StudentIds.FirstOrDefault();
        string name = sid != null ? _roster.Find(sid)?.Name ?? "姓名" : "姓名";
        int tier = sid != null && g != null ? g.StudentIds.IndexOf(sid) + 1 : 0;
        _previewHost.Children.Add(BuildPreviewCard(groupName, g?.ColorKey, tier, name));
    }

    Border BuildPreviewCard(string groupName, string? colorKey, int tier, string name)
    {
        var card = new Border
        {
            Width = 120, Height = 54, Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8)
        };
        var grid = new Grid();
        var (fg, bg, edge) = SeatUi.TagColors(colorKey);
        var gTag = new Border
        {
            Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0, 4, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 3, 0, 0), Child = SeatUi.Lbl(groupName, 8.5, true, fg)
        };
        grid.Children.Add(gTag);
        if (tier > 0)
        {
            var t = SeatUi.Lbl($"{tier}号", 8.5, true, SeatUi.PrimaryDark, TextAlignment.Right, margin: new Thickness(0, 4, 5, 0));
            t.HorizontalAlignment = HorizontalAlignment.Right; t.VerticalAlignment = VerticalAlignment.Top;
            grid.Children.Add(t);
        }
        var nm = SeatUi.Lbl(name, 13, true, SeatUi.Ink, TextAlignment.Center);
        nm.VerticalAlignment = VerticalAlignment.Center;
        nm.HorizontalAlignment = HorizontalAlignment.Center;
        nm.Margin = new Thickness(0, 4, 0, 0);
        grid.Children.Add(nm);
        card.Child = grid;
        return card;
    }

    void RenderFooter()
    {
        var active = Active;
        int total = active?.Groups.Sum(g => g.StudentIds.Count) ?? 0;
        _footInfo.Text = $"调整成员或顺序后点「完成并应用」保存并刷新座位卡 · 当前方案：{active?.Name ?? ""} · {active?.Groups.Count ?? 0} 组 / {total} 人";
    }

    // =====================================================================
    // 方案操作
    // =====================================================================
    enum SchemeKind { New, FromPosition }

    void AddScheme(SchemeKind kind)
    {
        string defaultName = kind == SchemeKind.FromPosition
            ? $"位置组转存 {DateTime.Now:MM-dd HH:mm}"
            : $"新方案 {_schemes.Count + 1}";
        var dlg = new PromptDialog("新建分组方案", "方案名称", "备注（可留空）") { Owner = this };
        // 预填默认名：复用 PromptDialog 的输入框
        dlg.SetValue1(defaultName, kind == SchemeKind.FromPosition ? "按当前位置小组转存" : "");
        if (dlg.ShowDialog() != true) return;
        string name = dlg.Value1.Trim();
        if (name.Length == 0) name = defaultName;

        MemberGroupScheme scheme;
        if (kind == SchemeKind.FromPosition)
        {
            scheme = SeatService.SchemeFromPositionGroups(_seating, name);
        }
        else
        {
            scheme = new MemberGroupScheme { Id = SeatService.NewId("mg"), Name = name, CreatedFrom = "手动新建" };
            string[] keys = { "pri", "teal", "amber", "violet", "rose", "slate", "green", "coral" };
            for (int i = 0; i < 8; i++)
                scheme.Groups.Add(new MemberGroup { Id = SeatService.NewId("g"), Name = $"{i + 1}组", ColorKey = keys[i % keys.Length] });
        }
        _schemes.Add(scheme);
        _activeId = scheme.Id;
        RenderAll();
    }

    // ---------------------------------------------------------------------
    // r332：重命名 / 删除当前方案（与成员编辑一样先改工作副本，点「完成并应用」保存；取消关闭还原）
    // ---------------------------------------------------------------------
    string? RenameValidationError(string rawName)
    {
        var active = Active;
        if (active == null) return "当前没有可改名的方案。";
        string name = rawName.Trim();
        if (name.Length == 0) return "方案名称不能为空。";
        if (_schemes.Any(s => s.Id != active.Id && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            return $"已有同名方案「{name}」，请换一个名称。";
        return null;
    }

    bool TryRenameScheme(string rawName)
    {
        var active = Active;
        if (active == null || RenameValidationError(rawName) != null) return false;
        string name = rawName.Trim();
        if (string.Equals(active.Name, name, StringComparison.Ordinal)) return true;
        active.Name = name;
        SyncWorkToTarget();
        RenderAll();
        return true;
    }

    void RenameScheme()
    {
        var active = Active;
        if (active == null) return;
        var dlg = new PromptDialog("重命名分组方案", "方案名称") { Owner = this };
        dlg.SetValue1(active.Name);
        if (dlg.ShowDialog() != true) return;
        string raw = dlg.Value1;
        string? err = RenameValidationError(raw);
        if (err != null)
        {
            MessageBox.Show(this, err, "重命名分组方案", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        TryRenameScheme(raw);
    }

    bool DeleteActiveScheme(bool confirm)
    {
        var active = Active;
        if (active == null || _schemes.Count <= 1) return false;
        int idx = _schemes.IndexOf(active);
        if (idx < 0) return false;
        if (confirm)
        {
            int total = active.Groups.Sum(g => g.StudentIds.Count);
            var r = MessageBox.Show(this,
                $"确定删除分组方案「{active.Name}」吗？\n该方案的 {active.Groups.Count} 个小组 / {total} 人的分组与组内编号会一起移除；\n点「完成并应用」前直接取消窗口仍可还原。",
                "删除分组方案", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return false;
        }
        _schemes.RemoveAt(idx);
        _activeId = _schemes[Math.Min(idx, _schemes.Count - 1)].Id;
        SyncWorkToTarget();
        RenderAll();
        return true;
    }

    // ---------------------------------------------------------------------
    // r334：修改小组序号 / 命名（序号 = 小组在方案中的次序；名称 = 座位卡左上角与各处显示的小组名）
    // ---------------------------------------------------------------------
    static bool IsDefaultGroupName(string? name, int index)
        => string.Equals((name ?? "").Trim(), $"{index + 1}组", StringComparison.Ordinal);

    /// <summary>菜单等处的小组显示名：默认名只显示「N组」，自定义名显示「N组·火箭组」。</summary>
    string GroupLabel(MemberGroup g)
    {
        var active = Active;
        int idx = active?.Groups.IndexOf(g) ?? -1;
        return idx < 0 || IsDefaultGroupName(g.Name, idx) ? g.Name : $"{idx + 1}组·{g.Name}";
    }

    string? GroupEditError(MemberGroup g, string rawNo, string rawName)
    {
        var active = Active;
        if (active == null || !active.Groups.Contains(g)) return "找不到要修改的小组。";
        if (!int.TryParse((rawNo ?? "").Trim(), out int no) || no < 1 || no > active.Groups.Count)
            return $"小组序号需为 1 到 {active.Groups.Count} 之间的整数。";
        string name = (rawName ?? "").Trim();
        if (name.Length == 0) return "小组名称不能为空。";
        if (name.Length > GroupNameMaxLength) return $"小组名称最多 {GroupNameMaxLength} 个字（座位卡角标放得下）。";
        if (active.Groups.Any(x => !ReferenceEquals(x, g)
                && string.Equals((x.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)))
            return $"已有同名小组「{name}」，请换一个名称。";
        return null;
    }

    /// <summary>修改小组序号 / 名称：改序号即移动到对应次序；默认名「N组」随新序号自动改写，自定义名保持不变。</summary>
    bool TryEditGroup(MemberGroup g, string rawNo, string rawName)
    {
        if (GroupEditError(g, rawNo, rawName) != null) return false;
        var active = Active!;
        int no = int.Parse(rawNo.Trim());
        string name = rawName.Trim();
        int oldIdx = active.Groups.IndexOf(g);
        var wasDefault = new Dictionary<MemberGroup, bool>();
        for (int i = 0; i < active.Groups.Count; i++)
            wasDefault[active.Groups[i]] = IsDefaultGroupName(active.Groups[i].Name, i);
        bool nameChanged = !string.Equals(name, (g.Name ?? "").Trim(), StringComparison.Ordinal);
        g.Name = name;
        active.Groups.RemoveAt(oldIdx);
        active.Groups.Insert(Math.Max(0, Math.Min(no - 1, active.Groups.Count)), g);
        for (int i = 0; i < active.Groups.Count; i++)
        {
            var x = active.Groups[i];
            if (wasDefault.TryGetValue(x, out bool def) && def && !(ReferenceEquals(x, g) && nameChanged))
                x.Name = $"{i + 1}组";
        }
        SyncWorkToTarget();
        RenderAll();
        return true;
    }

    void EditGroup(MemberGroup g)
    {
        var active = Active;
        if (active == null) return;
        int n = active.Groups.Count;
        string no = (active.Groups.IndexOf(g) + 1).ToString();
        string nm = g.Name ?? "";
        while (true)
        {
            var dlg = new PromptDialog("修改小组序号 / 名称", $"小组序号（1 到 {n}）", $"小组名称（如 火箭组，最多 {GroupNameMaxLength} 个字）") { Owner = this };
            dlg.SetValue1(no, nm);
            if (dlg.ShowDialog() != true) return;
            no = dlg.Value1; nm = dlg.Value2;
            string? err = GroupEditError(g, no, nm);
            if (err == null) { TryEditGroup(g, no, nm); return; }
            MessageBox.Show(this, err, "修改小组序号 / 名称", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // 诊断钩子（--ui-check / 截图）：不改真实数据（调用方传隔离副本）
    internal int DiagSchemeCount => _schemes.Count;
    internal string DiagActiveSchemeName => Active?.Name ?? "";
    internal string[] DiagSchemeNames => _schemes.Select(s => s.Name).ToArray();
    internal bool DiagRenameButtonEnabled => _btnRenameScheme?.IsEnabled == true;
    internal bool DiagDeleteButtonEnabled => _btnDeleteScheme?.IsEnabled == true;
    internal bool DiagRenameScheme(string rawName) => TryRenameScheme(rawName);
    internal bool DiagDeleteActiveScheme() => DeleteActiveScheme(confirm: false);
    internal void DiagCommitToTarget() => SyncWorkToTarget();
    internal string[] DiagGroupIds => Active?.Groups.Select(g => g.Id).ToArray() ?? Array.Empty<string>();
    internal string[] DiagGroupMemberIds(string groupId)
        => Active?.Groups.FirstOrDefault(g => g.Id == groupId)?.StudentIds.ToArray() ?? Array.Empty<string>();
    internal void DiagMoveMember(string sid, string? groupId, int index) => MoveMember(sid, groupId, index);
    // r334：小组序号 / 命名诊断
    internal string[] DiagGroupNames => Active?.Groups.Select(g => g.Name).ToArray() ?? Array.Empty<string>();
    internal string DiagGroupNameOf(string groupId)
        => Active?.Groups.FirstOrDefault(g => g.Id == groupId)?.Name ?? "";
    internal string? DiagGroupEditError(string groupId, string rawNo, string rawName)
    {
        var g = Active?.Groups.FirstOrDefault(x => x.Id == groupId);
        return g == null ? "找不到小组" : GroupEditError(g, rawNo, rawName);
    }
    internal bool DiagEditGroup(string groupId, string rawNo, string rawName)
    {
        var g = Active?.Groups.FirstOrDefault(x => x.Id == groupId);
        return g != null && TryEditGroup(g, rawNo, rawName);
    }
    /// <summary>小组卡标题实际渲染文字：默认名 = 「1组 2 人」；自定义名 = 「1组|火箭组 2 人」（序号徽标 + 名称胶囊）。</summary>
    internal string DiagGroupHeaderText(string groupId)
    {
        var card = _cardsGrid.Children.OfType<Border>()
            .FirstOrDefault(c => c.Tag is DropTarget t && t.Kind == DropCard && t.GroupId == groupId);
        if (card?.Child is not StackPanel stack || stack.Children.Count == 0 || stack.Children[0] is not Grid head
            || head.Children.Count == 0 || head.Children[0] is not Button btn || btn.Content is not StackPanel row)
            return "";
        var parts = new List<string>();
        foreach (var c in row.Children)
        {
            if (c is Border b && b.Child is TextBlock t1) parts.Add(t1.Text);
        }
        return string.Join("|", parts);
    }
    internal string[] DiagRowMenuGroups(string groupId)
    {
        var active = Active;
        if (active == null) return Array.Empty<string>();
        return active.Groups.Where(x => x.Id != groupId).Select(x => x.Id).ToArray();
    }
    /// <summary>拖动视觉自检：整张姓名卡片浮起（按源卡尺寸）/ 源卡淡出 / 落点高亮 / 清理（不进入真实鼠标循环）。</summary>
    internal bool DiagDragFeedbackSmoke(string sid, string groupId)
    {
        try { UpdateLayout(); } catch { }   // 刚重建的成员行要等一次布局才有 ActualWidth
        var row = FindRowElement(sid, groupId);
        var card = _cardsGrid.Children.OfType<Border>().FirstOrDefault(c => c.Tag is DropTarget t && t.Kind == DropCard && t.GroupId == groupId);
        if (row == null || card == null || _dragLayer == null)
        {
            DiagDragSmokeDetail = $"find row={(row != null)} card={(card != null)} layer={(_dragLayer != null)}";
            return false;
        }
        _dragSid = sid; _dragKind = DropRow; _dragRowIndex = RowIndexOf(sid, groupId);
        _dragSource = row;
        _dragStartPt = new Point(20, 20);
        bool lifted = BeginLiftDrag(capture: false);
        bool ghost = lifted && _dragGhost != null && _dragLayer.Children.Contains(_dragGhost)
                     && Math.Abs(_dragGhost.Width - row.ActualWidth) < 0.6
                     && Math.Abs(_dragGhost.Height - row.ActualHeight) < 0.6;
        bool dim = Math.Abs(row.Opacity - 0.35) < 0.01;
        SetDropHover(card);
        bool hover = ReferenceEquals(_dropHover, card) && _dropHoverBg != null;
        double rowW = row.ActualWidth, rowH = row.ActualHeight, gW = _dragGhost?.Width ?? -1, gH = _dragGhost?.Height ?? -1;
        EndDragVisual();
        bool clean = _dragGhost == null && _dropHover == null && Math.Abs(row.Opacity - 1) < 0.01 && _dragLayer.Children.Count == 0;
        DiagDragSmokeDetail = $"lifted={lifted} ghost={ghost} dim={dim} hover={hover} clean={clean} row={rowW:0.#}x{rowH:0.#} ghostSize={gW:0.#}x{gH:0.#} op={row.Opacity:0.##}";
        return ghost && dim && hover && clean;
    }

    internal static string DiagDragSmokeDetail = "";

    /// <summary>诊断：模拟「整卡浮起 → 悬停目标成员行（上半 / 下半）→ 松手落位」，走真实投放链路（落点解析 + 插入序号）。</summary>
    internal bool DiagLiftDropOnRow(string sid, string targetGroupId, int targetRowIndex, bool after)
    {
        try { UpdateLayout(); } catch { }
        var srcRow = FindRowElement(sid, null);
        var tgtRow = FindRowElementAt(targetGroupId, targetRowIndex);
        if (srcRow == null || tgtRow == null || _dragLayer == null) return false;
        _dragSid = sid; _dragKind = DropRow; _dragRowIndex = RowIndexOf(sid, null);
        _dragSource = srcRow;
        _dragStartPt = new Point(20, 20);
        if (!BeginLiftDrag(capture: false)) return false;
        Point p;
        try
        {
            var rp = tgtRow.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
            p = new Point(rp.X + tgtRow.ActualWidth * 0.5, rp.Y + tgtRow.ActualHeight * (after ? 0.82 : 0.18));
        }
        catch { EndDragVisual(); return false; }
        UpdateLiftDrag(p);
        var target = _dropTarget; int insert = _dropInsert;
        EndDragVisual();
        if (target == null || target.Kind != DropRow) return false;
        ApplyLiftDrop(sid, target, insert);
        return true;
    }

    /// <summary>诊断截图（--shot membergroupsdrag）：摆出「整卡浮起悬停在别组小组卡上」的拖动中态（不走真实鼠标循环）。</summary>
    internal void DiagShowDragForShot()
    {
        try { UpdateLayout(); } catch { }
        var active = Active;
        if (active == null || _dragLayer == null) return;
        var srcGroup = active.Groups.FirstOrDefault(g => g.StudentIds.Count > 0);
        if (srcGroup == null) return;
        string sid = srcGroup.StudentIds[Math.Min(1, srcGroup.StudentIds.Count - 1)];   // 第 2 人：浮卡带「2号」徽标
        var srcRow = FindRowElement(sid, srcGroup.Id);
        var tgtCard = _cardsGrid.Children.OfType<Border>()
            .FirstOrDefault(c => c.Tag is DropTarget t && t.Kind == DropCard && t.GroupId != srcGroup.Id);
        if (srcRow == null || tgtCard == null) return;
        _dragSid = sid; _dragKind = DropRow; _dragRowIndex = RowIndexOf(sid, srcGroup.Id);
        _dragSource = srcRow;
        try
        {
            var sr = srcRow.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
            _dragStartPt = new Point(sr.X + Math.Min(30, srcRow.ActualWidth * 0.25), sr.Y + srcRow.ActualHeight * 0.5);
        }
        catch { _dragStartPt = new Point(20, 20); }
        if (!BeginLiftDrag(capture: false)) return;
        try
        {
            var rp = tgtCard.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
            // 指针停在目标组标题行下缘（命中小组卡 → 整组高亮），浮卡原位跟手 → 露出目标组标题与首行
            var p = new Point(rp.X + tgtCard.ActualWidth * 0.64, rp.Y + 30);
            UpdateLiftDrag(p);
        }
        catch { }
    }

    Border? FindRowElement(string sid, string? groupId)
    {
        Border? found = null;
        void Walk(DependencyObject d)
        {
            if (found != null) return;
            if (d is Border b && b.Tag is DropTarget t && t.Kind == DropRow && t.Sid == sid
                && (groupId == null || t.GroupId == groupId)) { found = b; return; }
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n && found == null; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(_cardsGrid);
        return found;
    }

    Border? FindRowElementAt(string groupId, int index)
    {
        Border? found = null;
        void Walk(DependencyObject d)
        {
            if (found != null) return;
            if (d is Border b && b.Tag is DropTarget t && t.Kind == DropRow && t.GroupId == groupId && t.Index == index) { found = b; return; }
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n && found == null; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(_cardsGrid);
        return found;
    }

    int RowIndexOf(string sid, string? groupId)
        => Active?.Groups.FirstOrDefault(g => (groupId == null || g.Id == groupId) && g.StudentIds.Contains(sid)) is { } g
            ? g.StudentIds.IndexOf(sid) : -1;

    // =====================================================================
    // r346：整卡浮起拖拽（自研鼠标手势 + 浮卡跟手；不用 OLE DoDragDrop，触摸屏也顺）
    // =====================================================================
    static DropTarget? FindDropTargetAt(DependencyObject? d, out FrameworkElement? host)
    {
        host = null;
        var cur = d;
        while (cur != null)
        {
            if (cur is FrameworkElement fe && fe.Tag is DropTarget t) { host = fe; return t; }
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    void OnLiftMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_loading || _dragActive) return;
        if (e.OriginalSource is not DependencyObject src) return;
        var dt = FindDropTargetAt(src, out var host);
        if (dt == null || host == null) return;
        if (dt.Kind != DropRow && dt.Kind != DropChip) return;
        if (string.IsNullOrWhiteSpace(dt.Sid)) return;
        _dragArmed = true;
        _dragActive = false;
        _dragSource = host;
        _dragSid = dt.Sid;
        _dragKind = dt.Kind;
        _dragRowIndex = dt.Kind == DropRow ? dt.Index : -1;
        _dropTarget = null;
        _dropInsert = -1;
        try { _dragStartPt = e.GetPosition(_dragLayer); } catch { _dragStartPt = new Point(20, 20); }
    }

    void OnLiftMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragNoCapture) return;
        if (!_dragArmed && !_dragActive) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_dragActive) EndDragVisual();
            else ResetDragArmed();
            return;
        }
        Point pt;
        try { pt = e.GetPosition(_dragLayer); } catch { return; }
        if (!_dragActive)
        {
            if (Math.Abs(pt.X - _dragStartPt.X) < 5 && Math.Abs(pt.Y - _dragStartPt.Y) < 5) return;
            if (!BeginLiftDrag()) { ResetDragArmed(); return; }
        }
        UpdateLiftDrag(pt);
        e.Handled = true;
    }

    void OnLiftMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragNoCapture) return;
        if (!_dragArmed && !_dragActive) return;
        if (!_dragActive)
        {
            // 只是普通点击（未拖动）：照常交给 chip 的点击菜单等
            ResetDragArmed();
            return;
        }
        e.Handled = true;
        var target = _dropTarget;
        int insert = _dropInsert;
        string sid = _dragSid;
        EndDragVisual();
        if (target != null && sid.Length > 0) ApplyLiftDrop(sid, target, insert);
    }

    void ResetDragArmed()
    {
        _dragArmed = false;
        _dragSource = null;
        _dragSid = "";
        _dragKind = "";
        _dragRowIndex = -1;
    }

    bool BeginLiftDrag(bool capture = true)
    {
        if (_dragLayer == null || _dragSource == null) return false;
        Rect rect;
        try
        {
            var p0 = _dragSource.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
            rect = new Rect(p0, new System.Windows.Size(_dragSource.ActualWidth, _dragSource.ActualHeight));
        }
        catch { return false; }
        if (rect.Width < 4 || rect.Height < 4) return false;
        _dragActive = true;
        _dragArmed = false;
        _dragNoCapture = !capture;
        _dragGrab = _dragStartPt - new Point(rect.X, rect.Y);
        _dragSource.Opacity = 0.35;
        _dragGhost = BuildLiftGhost(rect);
        _dragLayer.Children.Add(_dragGhost);
        _insertLine = new Border
        {
            Height = 3, Background = SeatUi.Primary, CornerRadius = new CornerRadius(1.5),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        _dragLayer.Children.Add(_insertLine);
        if (capture)
        {
            try { Mouse.Capture(this, CaptureMode.SubTree); } catch { }
            Cursor = Cursors.SizeAll;
        }
        UpdateLiftDrag(_dragStartPt);
        return true;
    }

    /// <summary>浮起的整张姓名卡片：按源卡尺寸复制（白底主色描边 + 轻微放大 + 投影），内容为组内号 + 姓名 + ≡。</summary>
    Border BuildLiftGhost(Rect rect)
    {
        string nm = _roster.Find(_dragSid)?.Name ?? _dragSid;
        double fs = _dragKind == DropRow ? 13.5 : 12.5;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 5, 0), IsHitTestVisible = false
        };
        if (_dragKind == DropRow && _dragRowIndex >= 0)
        {
            row.Children.Add(new Border
            {
                Background = SeatUi.Paper, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0), IsHitTestVisible = false,
                Child = SeatUi.Lbl($"{_dragRowIndex + 1}号", 10.5, true, SeatUi.PrimaryDark)
            });
        }
        row.Children.Add(new TextBlock
        {
            Text = nm, FontSize = fs, FontWeight = FontWeights.Bold, Foreground = SeatUi.PrimaryDark,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
        });
        row.Children.Add(SeatUi.Lbl("≡", 14, true, SeatUi.Hint, margin: new Thickness(8, 0, 2, 0)));
        return new Border
        {
            Width = rect.Width, Height = rect.Height,
            Background = new SolidColorBrush(Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF)),
            BorderBrush = SeatUi.Primary, BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(9),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1.06, 1.06),
            Opacity = 0.97, IsHitTestVisible = false,
            Child = row,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = SeatUi.Primary is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x2E, 0x6F, 0xE5),
                BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = 0.42
            }
        };
    }

    void UpdateLiftDrag(Point pt)
    {
        if (_dragGhost == null || _dragLayer == null) return;
        double gw = _dragGhost.Width > 0 ? _dragGhost.Width : _dragGhost.DesiredSize.Width;
        double gh = _dragGhost.Height > 0 ? _dragGhost.Height : _dragGhost.DesiredSize.Height;
        double left = pt.X - _dragGrab.X, top = pt.Y - _dragGrab.Y;
        if (_dragLayer.ActualWidth > 0) left = Math.Max(-gw * 0.25, Math.Min(left, _dragLayer.ActualWidth - gw * 0.75));
        if (_dragLayer.ActualHeight > 0) top = Math.Max(-gh * 0.25, Math.Min(top, _dragLayer.ActualHeight - gh * 0.75));
        Canvas.SetLeft(_dragGhost, left);
        Canvas.SetTop(_dragGhost, top);

        // 命中落点：成员行（上半=插到该行前 / 下半=插到该行后）、小组卡（追加到组尾）、未分组托盘（移出）
        DropTarget? target = null; FrameworkElement? host = null; int insert = -1;
        try
        {
            var hit = InputHitTest(pt) as DependencyObject;
            if (hit != null) target = FindDropTargetAt(hit, out host);
        }
        catch { }
        if (target != null)
        {
            if (target.Kind == DropChip)
            {
                target = _trayBorder?.Tag as DropTarget ?? new DropTarget(DropTray, "", -1);
                host = _trayBorder;
            }
            if (target.Kind == DropRow && host != null)
            {
                double rel = 0.5;
                try
                {
                    var rp = host.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
                    if (host.ActualHeight > 1) rel = Math.Clamp((pt.Y - rp.Y) / host.ActualHeight, 0, 1);
                }
                catch { }
                insert = Math.Max(0, target.Index + (rel > 0.55 ? 1 : 0));
            }
        }
        else host = null;
        _dropTarget = target;
        _dropInsert = insert;
        if (target != null && host is Border hb) SetDropHover(hb); else ClearDropHover();
        if (_insertLine != null)
        {
            if (target != null && target.Kind == DropRow && host is Border rb)
            {
                try
                {
                    var rp = rb.TransformToVisual(_dragLayer).Transform(new Point(0, 0));
                    Canvas.SetLeft(_insertLine, rp.X - 2);
                    Canvas.SetTop(_insertLine, insert > target.Index ? rp.Y + rb.ActualHeight - 1.5 : rp.Y - 1.5);
                    _insertLine.Width = Math.Max(4, rb.ActualWidth + 4);
                    _insertLine.Visibility = Visibility.Visible;
                }
                catch { _insertLine.Visibility = Visibility.Collapsed; }
            }
            else _insertLine.Visibility = Visibility.Collapsed;
        }
    }

    void EndDragVisual()
    {
        if (_dragSource != null)
        {
            try { _dragSource.Opacity = 1; } catch { }
        }
        ResetDragArmed();
        _dragActive = false;
        _dragNoCapture = false;
        _dropTarget = null;
        _dropInsert = -1;
        if (_dragGhost != null)
        {
            try { _dragLayer?.Children.Remove(_dragGhost); } catch { }
            _dragGhost = null;
        }
        if (_insertLine != null)
        {
            try { _dragLayer?.Children.Remove(_insertLine); } catch { }
            _insertLine = null;
        }
        ClearDropHover();
        try { if (ReferenceEquals(Mouse.Captured, this)) Mouse.Capture(null); } catch { }
        try { Cursor = null; } catch { }
    }

    /// <summary>拖动经过可落点（成员行 / 小组卡 / 未分组托盘）时高亮描边 + 主色光晕。</summary>
    void SetDropHover(FrameworkElement el)
    {
        if (ReferenceEquals(_dropHover, el) || el is not Border b) return;
        ClearDropHover();
        _dropHover = b;
        _dropHoverBg = b.Background;
        _dropHoverBorder = b.BorderBrush;
        _dropHoverEffect = b.Effect;
        b.Background = SeatUi.PrimarySoft;
        b.BorderBrush = SeatUi.Primary;
        b.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = SeatUi.Primary is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x2E, 0x6F, 0xE5),
            BlurRadius = 12, ShadowDepth = 0, Opacity = 0.55
        };
    }

    void ClearDropHover()
    {
        if (_dropHover == null) return;
        try
        {
            if (_dropHover is Border b)
            {
                b.Background = _dropHoverBg;
                b.BorderBrush = _dropHoverBorder;
                b.Effect = _dropHoverEffect;
            }
        }
        catch { }
        _dropHover = null;
        _dropHoverBg = null;
        _dropHoverBorder = null;
        _dropHoverEffect = null;
    }

    // =====================================================================
    // 拖拽投放与成员移动
    // =====================================================================
    void ApplyLiftDrop(string sid, DropTarget target, int insert)
    {
        var active = Active;
        if (active == null || string.IsNullOrWhiteSpace(sid)) return;
        if (target.Kind == DropTray) { MoveMember(sid, null, -1); return; }
        if (target.Kind == DropCard) { MoveMember(sid, target.GroupId, -1); return; }
        if (target.Kind != DropRow) return;
        var srcGroup = active.Groups.FirstOrDefault(g => g.StudentIds.Contains(sid));
        int curIdx = srcGroup?.StudentIds.IndexOf(sid) ?? -1;
        int idx = insert >= 0 ? insert : target.Index;
        if (srcGroup != null && srcGroup.Id == target.GroupId)
        {
            if (idx == curIdx || idx == curIdx + 1) return;   // 原地松手：不变
            if (curIdx >= 0 && curIdx < idx) idx--;
        }
        MoveMember(sid, target.GroupId, idx);
    }

    /// <summary>把学生移到指定小组（null=移出到未分组）的指定位置（-1=末尾）。</summary>
    void MoveMember(string sid, string? groupId, int index)
    {
        var active = Active;
        if (active == null || string.IsNullOrWhiteSpace(sid)) return;
        foreach (var g in active.Groups)
            g.StudentIds.RemoveAll(x => string.Equals(x, sid, StringComparison.Ordinal));
        if (groupId != null)
        {
            var g = active.Groups.FirstOrDefault(x => x.Id == groupId);
            if (g != null)
            {
                if (index < 0 || index > g.StudentIds.Count) index = g.StudentIds.Count;
                g.StudentIds.Insert(index, sid);
            }
        }
        RenderCards();
        RenderTray();
        RenderPreview();
        RenderFooter();
        SyncWorkToTarget();
    }

    /// <summary>把工作副本同步到 _target（供实时座位卡/退出取消还原时对照；最终以「完成并应用」为准）。</summary>
    void SyncWorkToTarget()
    {
        _target.Schemes = _schemes;
        _target.ActiveSchemeId = _activeId;
        // 同步后原始快照仍需保留打开前状态（_origSnapshot 不变），取消时还原
    }

    void OpenAddMemberMenu(Button anchor, MemberGroup g)
    {
        var active = Active;
        if (active == null) return;
        var grouped = new HashSet<string>(active.Groups.SelectMany(x => x.StudentIds), StringComparer.Ordinal);
        var ungrouped = _roster.ActiveStudents.Where(s => !string.IsNullOrWhiteSpace(s.StudentId) && !grouped.Contains(s.StudentId)).ToList();
        var menu = new ContextMenu();
        if (ungrouped.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "（暂无未分组学生，先从其他组拖出）", IsEnabled = false });
        }
        else foreach (var st in ungrouped)
        {
            var mi = new MenuItem { Header = $"{st.Name} → 排为 {g.StudentIds.Count + 1}号" };
            string sid = st.StudentId;
            mi.Click += (_, _) => MoveMember(sid, g.Id, -1);
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }
}
