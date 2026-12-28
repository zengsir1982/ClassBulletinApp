using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using ScheduleCore.Roster;

namespace ClassBulletinApp;

/// <summary>花名册维护页用的小型输入/选择弹窗（返回 null = 取消）。</summary>
public static class RosterPrompt
{
    public static string? AskText(Window? owner, string title, string caption, string initial = "", string hint = "")
    {
        var w = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        SeatUi.SetupWindow(w, title, 420, 260, owner);
        w.SizeToContent = SizeToContent.Height;
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(SeatUi.Lbl(caption, 13, true, SeatUi.Ink, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 0, 0, 8)));
        if (!string.IsNullOrWhiteSpace(hint))
            root.Children.Add(SeatUi.Lbl(hint, 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 0, 0, 8)));
        var tb = new TextBox
        {
            Text = initial ?? "", Height = 32, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1)
        };
        root.Children.Add(tb);
        string? result = null;
        var ok = SeatUi.BtnKind("确定", 32, "primary", 16);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        ok.Click += (_, _) => { result = (tb.Text ?? "").Trim(); w.DialogResult = true; };
        cancel.Click += (_, _) => { w.DialogResult = false; };
        root.Children.Add(new Border { Margin = new Thickness(0, 14, 0, 0), Child = SeatUi.DialogFooter(ok, cancel) });
        w.Content = root;
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        w.KeyDown += (_, e) => { if (e.Key == Key.Enter) { result = (tb.Text ?? "").Trim(); w.DialogResult = true; } };
        return w.ShowDialog() == true ? result : null;
    }

    /// <summary>可编辑下拉选择：既有候选也能自己输入新值。返回 null = 取消。</summary>
    public static string? AskChoice(Window? owner, string title, string caption, IEnumerable<string> options, string? initial = null, string hint = "")
    {
        var w = new Window { Title = title, Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        SeatUi.SetupWindow(w, title, 440, 260, owner);
        w.SizeToContent = SizeToContent.Height;
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(SeatUi.Lbl(caption, 13, true, SeatUi.Ink, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 0, 0, 8)));
        if (!string.IsNullOrWhiteSpace(hint))
            root.Children.Add(SeatUi.Lbl(hint, 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 0, 0, 8)));
        var cb = new ComboBox
        {
            IsEditable = true, Height = 32, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center,
            ItemsSource = options.Distinct(StringComparer.Ordinal).ToList(), Text = initial ?? "",
            BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1)
        };
        root.Children.Add(cb);
        string? result = null;
        var ok = SeatUi.BtnKind("确定", 32, "primary", 16);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        ok.Click += (_, _) => { result = (cb.Text ?? "").Trim(); w.DialogResult = true; };
        cancel.Click += (_, _) => { w.DialogResult = false; };
        root.Children.Add(new Border { Margin = new Thickness(0, 14, 0, 0), Child = SeatUi.DialogFooter(ok, cancel) });
        w.Content = root;
        w.Loaded += (_, _) => { cb.Focus(); };
        return w.ShowDialog() == true ? result : null;
    }
}

/// <summary>新增一名学生（姓名必填；同名同班拒绝）。</summary>
public class RosterAddStudentWindow : Window
{
    readonly ClassRosterBook _book;
    readonly TextBox _name = new(), _no = new(), _enroll = new(), _gender = new(), _note = new();
    readonly ComboBox _cls = new();
    readonly IList<string>? _allowedClasses;
    readonly TextBlock _err = new() { Foreground = SeatUi.Danger, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    public string AddedName { get; private set; } = "";
    public string AddedClass { get; private set; } = "";

    public RosterAddStudentWindow(ClassRosterBook book, string? defaultClass, Window? owner, IList<string>? allowedClasses = null)
    {
        _book = book;
        _allowedClasses = allowedClasses;
        SeatUi.SetupWindow(this, "新增学生", 440, 470, owner);
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        root.Children.Add(SeatUi.Lbl("新增学生", 16, true));
        root.Children.Add(SeatUi.Lbl("姓名不能为空；同一班级不允许出现同名学生（座位表按姓名识别依赖这一点）。", 11.5, false, SeatUi.Muted,
            TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 12)));

        var classes = (allowedClasses ?? ClassRosterService.Classes(book, false)).ToList();
        if (classes.Count == 0) classes.Add("");
        _cls.ItemsSource = classes;
        _cls.IsEditable = true;
        _cls.Height = 32;
        _cls.Text = ClassRosterService.NormClass(defaultClass);
        _cls.VerticalContentAlignment = VerticalAlignment.Center;

        root.Children.Add(Field("姓名 *", _name, "例：张小明"));
        root.Children.Add(Field("学号 / 考号", _no, "选填；有学号可生成稳定身份，跨模块对齐更准"));
        root.Children.Add(Field("班级", _cls, ""));
        root.Children.Add(Field("入学届", _enroll, "选填，如 2026"));
        root.Children.Add(Field("性别", _gender, "选填"));
        root.Children.Add(Field("备注", _note, "选填"));
        _err.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(_err);

        var ok = SeatUi.BtnKind("新增", 32, "primary", 18);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        ok.Click += (_, _) =>
        {
            string name = (_name.Text ?? "").Trim();
            if (name.Length == 0) { _err.Text = "姓名不能为空"; _name.Focus(); return; }
            string cls = ClassRosterService.NormClass(_cls.Text);
            if (_allowedClasses != null && cls.Length > 0 && !_allowedClasses.Contains(cls))
            { _err.Text = $"「{cls}」不在你的花名册维护范围内，无法新增到该班"; return; }
            var st = ClassRosterService.AddStudent(_book, name, out string error, _no.Text, cls, _gender.Text, _enroll.Text,
                RosterConst.SourceManual, _note.Text);
            if (st == null) { _err.Text = "新增失败：" + error; return; }
            AddedName = st.Name;
            AddedClass = st.ClassKey;
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        root.Children.Add(new Border { Margin = new Thickness(0, 14, 0, 0), Child = SeatUi.DialogFooter(ok, cancel) });
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
        Loaded += (_, _) => _name.Focus();
    }

    StackPanel Field(string label, Control input, string hint)
    {
        var p = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
        p.Children.Add(SeatUi.Lbl(label, 12, true, SeatUi.Body, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 0, 3)));
        if (input is TextBox tb)
        {
            tb.Height = 32; tb.FontSize = 13; tb.VerticalContentAlignment = VerticalAlignment.Center;
            tb.Padding = new Thickness(8, 0, 8, 0); tb.BorderBrush = SeatUi.GhostBorder; tb.BorderThickness = new Thickness(1);
        }
        p.Children.Add(input);
        if (!string.IsNullOrEmpty(hint))
            p.Children.Add(SeatUi.Lbl(hint, 11, false, SeatUi.Hint, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 3, 0, 0)));
        return p;
    }
}

/// <summary>电子表格未知表头勾选：登记为自定义列（默认全选）。返回 null = 取消。</summary>
public class RosterHeaderPickWindow : Window
{
    readonly List<CheckBox> _boxes = new();
    public List<string> Selected { get; private set; } = new();

    public RosterHeaderPickWindow(IList<string> headers, Window? owner)
    {
        SeatUi.SetupWindow(this, "新列登记", 440, 420, owner);
        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("发现表格里有花名册没有的列", 15.5, true));
        head.Children.Add(SeatUi.Lbl($"这 {headers.Count} 列可以登记为花名册的自定义字段（列数据会一起导入）；不勾选的列本次忽略，后续可在「字段管理」里再加。",
            12, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 10)));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = SeatUi.BtnKind("确定", 32, "primary", 18);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        footer.Children.Add(cancel);
        footer.Children.Add(ok);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var list = new StackPanel();
        foreach (var h in headers)
        {
            var cb = new CheckBox { Content = h, IsChecked = true, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 8), Foreground = SeatUi.Ink };
            _boxes.Add(cb);
            list.Children.Add(cb);
        }
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list });

        ok.Click += (_, _) =>
        {
            Selected = headers.Where((h, i) => _boxes[i].IsChecked == true).ToList();
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        Content = root;
    }
}

/// <summary>花名册字段管理：新增 / 改名 / 显隐 / 宽度 / 上下移 / 软删除 / 恢复。</summary>
public class RosterFieldWindow : Window
{
    readonly ClassRosterBook _book;
    readonly StackPanel _list = new();
    readonly TextBlock _status = new() { FontSize = 12, Foreground = SeatUi.Muted, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    public bool Changed { get; private set; }

    public RosterFieldWindow(ClassRosterBook book, Window? owner)
    {
        _book = book;
        SeatUi.SetupWindow(this, "花名册字段管理", 760, 600, owner);
        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };

        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("字段管理", 16, true));
        head.Children.Add(SeatUi.Lbl("内置字段不能删除或改名（可隐藏列、调宽度）；自定义字段最多 " + RosterConst.MaxCustomFields
            + " 个。删除是软删：历史值保留、可随时恢复；姓名列恒显且排最前。", 11.5, false, SeatUi.Muted,
            TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 10)));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var newName = new TextBox { Width = 180, Height = 32, FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1) };
        var newWidth = new TextBox { Width = 58, Height = 32, FontSize = 12.5, Text = "112", VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1), Margin = new Thickness(8, 0, 8, 0), ToolTip = "列宽（像素，40~260）" };
        var addBtn = SeatUi.BtnKind("＋ 新增自定义字段", 32, "primary", 14);
        addRow.Children.Add(SeatUi.Lbl("新字段名", 12, false, SeatUi.Body, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 6, 0)));
        addRow.Children.Add(newName);
        addRow.Children.Add(newWidth);
        addRow.Children.Add(addBtn);
        footer.Children.Add(addRow);
        var closeRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var close = SeatUi.BtnKind("完成", 32, "ghost", 20);
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        closeRow.Children.Add(close);
        closeRow.Children.Add(_status);
        footer.Children.Add(closeRow);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
        Content = root;

        addBtn.Click += (_, _) =>
        {
            double w = 112;
            double.TryParse((newWidth.Text ?? "").Trim(), out w);
            if (w < 40) w = 40; if (w > 260) w = 260;
            var def = ClassRosterService.AddField(_book, newName.Text, out string err, "text", w);
            if (def == null) { SetStatus("新增失败：" + err, true); return; }
            Changed = true;
            newName.Text = "";
            SetStatus($"已登记字段「{def.Name}」");
            Rebuild();
        };

        Rebuild();
    }

    void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.Foreground = error ? SeatUi.Danger : SeatUi.Muted;
    }

    void Rebuild()
    {
        _list.Children.Clear();
        var fields = (_book.Fields ?? new()).OrderBy(f => f.Deleted ? 1 : 0).ThenBy(f => f.Order).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        int idx = 0;
        foreach (var f in fields)
        {
            idx++;
            _list.Children.Add(BuildRow(f, idx));
        }
        if (fields.Count == 0) _list.Children.Add(SeatUi.Lbl("还没有字段", 12.5, false, SeatUi.Muted));
    }

    UIElement BuildRow(RosterFieldDef f, int idx)
    {
        bool deleted = f.Deleted;
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        left.Children.Add(SeatUi.Lbl(idx.ToString("00"), 11, false, SeatUi.Hint, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 8, 0)));

        if (f.BuiltIn)
        {
            left.Children.Add(SeatUi.Lbl(f.Name, 12.5, true, deleted ? SeatUi.Hint : SeatUi.Ink, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 8, 0)));
            left.Children.Add(SeatUi.TagPill("内置", "slate", 10, 5, 2));
        }
        else
        {
            var nameBox = new TextBox
            {
                Text = f.Name, Width = 140, Height = 28, FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(6, 0, 6, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1),
                IsEnabled = !deleted
            };
            nameBox.LostFocus += (_, _) =>
            {
                string nv = (nameBox.Text ?? "").Trim();
                if (nv == f.Name) return;
                if (!ClassRosterService.RenameField(_book, f.Id, nv, out string err)) { SetStatus("改名失败：" + err, true); Rebuild(); return; }
                Changed = true; SetStatus($"字段已改名为「{nv}」"); Rebuild();
            };
            left.Children.Add(nameBox);
            left.Children.Add(new Border { Width = 8 });
            left.Children.Add(SeatUi.TagPill("自定义", "blue", 10, 5, 2));
        }

        left.Children.Add(new Border { Width = 12 });
        left.Children.Add(SeatUi.Lbl("列宽", 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 4, 0)));
        var widthBox = new TextBox
        {
            Text = ((int)Math.Round(f.Width)).ToString(), Width = 48, Height = 28, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(5, 0, 5, 0), BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1), IsEnabled = !deleted
        };
        widthBox.LostFocus += (_, _) =>
        {
            if (!double.TryParse((widthBox.Text ?? "").Trim(), out double w)) { widthBox.Text = ((int)f.Width).ToString(); return; }
            w = Math.Max(40, Math.Min(260, w));
            if (Math.Abs(w - f.Width) < 0.5) { widthBox.Text = ((int)f.Width).ToString(); return; }
            f.Width = w; _book.UpdatedAt = ClassRosterService.Now();
            Changed = true; widthBox.Text = ((int)w).ToString(); SetStatus($"「{f.Name}」列宽已设为 {(int)w}");
        };
        left.Children.Add(widthBox);

        left.Children.Add(new Border { Width = 12 });
        var vis = new CheckBox { Content = "显示", IsChecked = f.Visible && !deleted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !deleted && !(f.BuiltIn && f.Id == RosterConst.FName) };
        vis.Click += (_, _) =>
        {
            bool want = vis.IsChecked == true;
            if (ClassRosterService.SetFieldVisible(_book, f.Id, want)) { Changed = true; SetStatus($"「{f.Name}」已{(want ? "显示" : "隐藏")}"); }
            Rebuild();
        };
        left.Children.Add(vis);

        row.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (deleted)
        {
            var restore = SeatUi.BtnKind("恢复", 28, "soft", 10, 6, 11.5);
            restore.Click += (_, _) => { if (ClassRosterService.RestoreField(_book, f.Id)) { Changed = true; SetStatus($"已恢复字段「{f.Name}」及其历史值"); Rebuild(); } };
            right.Children.Add(restore);
        }
        else
        {
            bool canMove = f.Visible;
            var up = SeatUi.BtnKind("↑", 28, "ghost", 9, 6, 11.5);
            up.IsEnabled = canMove; up.ToolTip = "上移一列";
            up.Click += (_, _) => { if (ClassRosterService.MoveField(_book, f.Id, -1)) { Changed = true; SetStatus($"「{f.Name}」已上移"); Rebuild(); } };
            var down = SeatUi.BtnKind("↓", 28, "ghost", 9, 6, 11.5);
            down.IsEnabled = canMove; down.ToolTip = "下移一列";
            down.Margin = new Thickness(4, 0, 0, 0);
            down.Click += (_, _) => { if (ClassRosterService.MoveField(_book, f.Id, 1)) { Changed = true; SetStatus($"「{f.Name}」已下移"); Rebuild(); } };
            var del = SeatUi.BtnKind("删除", 28, f.BuiltIn ? "ghost" : "danger", 10, 6, 11.5);
            del.Margin = new Thickness(6, 0, 0, 0);
            del.IsEnabled = !f.BuiltIn;
            del.ToolTip = f.BuiltIn ? "内置字段不能删除，只能隐藏" : "软删除：列隐藏、历史值保留在数据里，可随时恢复";
            del.Click += (_, _) =>
            {
                if (!ClassRosterService.SoftDeleteField(_book, f.Id, out string err)) { SetStatus("删除失败：" + err, true); return; }
                Changed = true; SetStatus($"已删除字段「{f.Name}」（历史值保留，可恢复）"); Rebuild();
            };
            right.Children.Add(up); right.Children.Add(down); right.Children.Add(del);
        }

        var card = SeatUi.Card(row, deleted ? SeatUi.Surface : SeatUi.Paper, SeatUi.Line, 7, new Thickness(10, 7, 10, 7));
        if (deleted) card.Opacity = 0.78;
        return card;
    }
}

/// <summary>批量粘贴新增：从 Excel 复制多行多列 → 列映射 → 追加进花名册（同班同名跳过）。</summary>
public class RosterPasteWindow : Window
{
    readonly ClassRosterBook _book;
    readonly TextBox _paste = new();
    readonly CheckBox _header = new() { Content = "第一行是表头（按表头自动匹配列）", IsChecked = true, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox _cls = new();
    readonly StackPanel _mapPanel = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = SeatUi.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly List<ComboBox> _combos = new();
    readonly Button _ok;
    string _mapKey = "";
    readonly IList<string>? _allowedClasses;
    public string ResultMessage { get; private set; } = "";

    static readonly (string Id, string Label)[] BuiltInOpts =
    {
        ("ignore", "忽略此列"), (RosterConst.FName, "姓名 *"), (RosterConst.FStudentNo, "学号 / 考号"),
        (RosterConst.FClass, "班级"), (RosterConst.FEnrollYear, "入学届"), (RosterConst.FGender, "性别"), (RosterConst.FNote, "备注")
    };

    public RosterPasteWindow(ClassRosterBook book, string? defaultClass, Window? owner, IList<string>? allowedClasses = null)
    {
        _book = book;
        _allowedClasses = allowedClasses;
        SeatUi.SetupWindow(this, "批量粘贴新增", 760, 640, owner);

        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("批量粘贴新增", 16, true));
        head.Children.Add(SeatUi.Lbl("在 Excel / WPS 里选中区域复制，粘贴到下面（Tab 分列、换行分行）。确认列对应关系后一次追加进花名册；同班同名自动跳过。",
            11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 8)));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var optRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        optRow.Children.Add(_header);
        optRow.Children.Add(new Border { Width = 16 });
        optRow.Children.Add(SeatUi.Lbl("默认班级", 12, false, SeatUi.Body, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 6, 0)));
        var clsItems = new List<string> { "" };
        clsItems.AddRange(allowedClasses ?? ClassRosterService.Classes(book, false));
        _cls.ItemsSource = clsItems;
        _cls.IsEditable = true;
        _cls.Width = 150; _cls.Height = 30; _cls.FontSize = 12.5; _cls.VerticalContentAlignment = VerticalAlignment.Center;
        _cls.Text = ClassRosterService.NormClass(defaultClass);
        optRow.Children.Add(_cls);
        optRow.Children.Add(SeatUi.Lbl("（列里有「班级」时以列为准；留空则用这里）", 11, false, SeatUi.Hint, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(8, 0, 0, 0)));
        footer.Children.Add(optRow);

        _ok = SeatUi.BtnKind("追加到花名册", 32, "primary", 18);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        _ok.Click += (_, _) => ApplyPaste();
        cancel.Click += (_, _) => DialogResult = false;
        footer.Children.Add(SeatUi.DialogFooter(_ok, cancel));
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var mapCard = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        mapCard.Children.Add(SeatUi.Lbl("列对应关系", 12, true, SeatUi.Body, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 0, 4)));
        mapCard.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _mapPanel });
        mapCard.Children.Add(_hint);
        DockPanel.SetDock(mapCard, Dock.Bottom);
        root.Children.Add(mapCard);

        _paste.AcceptsReturn = true; _paste.AcceptsTab = true; _paste.TextWrapping = TextWrapping.NoWrap;
        _paste.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"); _paste.FontSize = 12.5;
        _paste.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; _paste.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _paste.Padding = new Thickness(8); _paste.BorderBrush = SeatUi.GhostBorder; _paste.BorderThickness = new Thickness(1);
        _paste.TextChanged += (_, _) => RebuildMap();
        _header.Click += (_, _) => { _mapKey = ""; RebuildMap(); };
        root.Children.Add(_paste);

        Content = root;
        Loaded += (_, _) => { _paste.Focus(); RebuildMap(); };
    }

    void RebuildMap()
    {
        var rows = ClassRosterService.SplitPasteRows(_paste.Text);
        bool hasHeader = _header.IsChecked == true;
        if (rows.Count == 0)
        {
            _mapPanel.Children.Clear(); _combos.Clear(); _mapKey = "";
            _hint.Text = "等着你粘贴内容…";
            _ok.IsEnabled = false;
            return;
        }
        int cols = rows.Max(r => r.Length);
        if (!hasHeader && rows.Count == 0) { _ok.IsEnabled = false; return; }
        if (hasHeader && rows.Count < 2) { _hint.Text = "只有表头一行，还没有数据行。"; _ok.IsEnabled = false; }
        var headerCells = hasHeader ? rows[0] : new string[0];
        string key = (hasHeader ? "H|" : "D|") + cols + "|" + string.Join("\t", Enumerable.Range(0, cols).Select(c => c < headerCells.Length ? headerCells[c] : ""));
        if (key == _mapKey) return;   // 数据行变化不影响列映射
        _mapKey = key;

        var custom = ClassRosterService.CustomFields(_book, true);
        _mapPanel.Children.Clear(); _combos.Clear();
        for (int c = 0; c < cols; c++)
        {
            string h = c < headerCells.Length ? (headerCells[c] ?? "").Trim() : "";
            var opts = new List<(string Id, string Label)>(BuiltInOpts);
            foreach (var cf in custom) opts.Add((cf.Id, "自定义：" + cf.Name));
            if (hasHeader && h.Length > 0 && GuessField(h) == "" && !custom.Any(x => x.Name == h))
                opts.Add(("new:" + h, "新建列「" + h + "」"));
            opts.Add(("new:", "新建列…（自定义列名）"));

            var cb = new ComboBox { ItemsSource = opts.Select(o => o.Label).ToList(), Width = 156, Height = 30, FontSize = 12, Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center };
            string preset = GuessField(h);
            if (hasHeader && preset == "" && h.Length > 0)
            {
                if (custom.Any(x => x.Name == h)) preset = custom.First(x => x.Name == h).Id;
                else preset = "new:" + h;
            }
            if (!hasHeader)
            {
                // 无表头时默认「姓名、学号」，但若首列像纯数字学号、次列像姓名则自动对调
                string first = rows.Count > 0 && rows[0].Length > 0 ? (rows[0][0] ?? "").Trim() : "";
                string second = rows.Count > 0 && rows[0].Length > 1 ? (rows[0][1] ?? "").Trim() : "";
                bool noFirst = first.Length > 0 && first.All(ch => char.IsDigit(ch) || ch == '-')
                               && second.Length > 0 && second.Any(char.IsLetter);
                int nameCol = noFirst ? 1 : 0, noCol = noFirst ? 0 : 1;
                preset = c == nameCol ? RosterConst.FName : (c == noCol ? RosterConst.FStudentNo : "ignore");
            }
            if (hasHeader && h.Length == 0) preset = "ignore";
            int pi = opts.FindIndex(o => o.Id == preset);
            if (pi < 0) pi = 0;
            cb.SelectedIndex = pi;
            cb.Tag = (h, opts);
            _combos.Add(cb);

            var cell = new StackPanel { Margin = new Thickness(0, 0, 0, 0) };
            cell.Children.Add(SeatUi.Lbl("第 " + (c + 1) + " 列" + (hasHeader && h.Length > 0 ? " · " + h : ""), 11, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.NoWrap, new Thickness(0, 0, 0, 3)));
            cell.Children.Add(cb);
            _mapPanel.Children.Add(cell);
        }
        _hint.Foreground = SeatUi.Muted;
        _hint.Text = hasHeader
            ? $"共 {rows.Count - 1} 行数据、{cols} 列；请确认每列对应关系（不用的列选「忽略此列」）。"
            : $"共 {rows.Count} 行数据、{cols} 列；无表头时默认第 1 列=姓名、第 2 列=学号，可手工调整。";
        _ok.IsEnabled = rows.Count - (hasHeader ? 1 : 0) > 0;
    }

    static string GuessField(string h)
    {
        string s = (h ?? "").Trim().Replace(" ", "").Replace("　", "");
        if (s.Length == 0) return "";
        if (s is "姓名" or "学生姓名" or "名字" or "学生") return RosterConst.FName;
        if (s is "学号" or "考号" or "编号" or "学籍号" or "座位号") return RosterConst.FStudentNo;
        if (s is "班级" or "班别" or "班号" or "所在班级" or "行政班") return RosterConst.FClass;
        if (s is "入学届" or "届别" or "入学年份" or "入学年") return RosterConst.FEnrollYear;
        if (s == "性别") return RosterConst.FGender;
        if (s is "备注" or "说明" or "情况") return RosterConst.FNote;
        return "";
    }

    void ApplyPaste()
    {
        var rows = ClassRosterService.SplitPasteRows(_paste.Text);
        bool hasHeader = _header.IsChecked == true;
        if (rows.Count == 0) return;
        var fids = new List<string>();
        foreach (var cb in _combos)
        {
            if (cb.Tag is ValueTuple<string, List<(string Id, string Label)>> t && t.Item2 != null && cb.SelectedIndex >= 0 && cb.SelectedIndex < t.Item2.Count)
            {
                string id = t.Item2[cb.SelectedIndex].Id;
                string headerName = t.Item1 ?? "";
                if (id == "new:")
                {
                    string? typed = RosterPrompt.AskText(this, "新建列名", $"给第 {(fids.Count + 1)} 列起个字段名（如「家长联系」）：", headerName);
                    if (string.IsNullOrWhiteSpace(typed)) { return; }
                    id = "new:" + typed.Trim();
                }
                fids.Add(id);
            }
            else fids.Add("ignore");
        }
        if (!fids.Any(x => x == RosterConst.FName))
        {
            _hint.Text = "还没有哪一列对应「姓名」：请至少把一列设为「姓名 *」。";
            _hint.Foreground = SeatUi.Danger;
            return;
        }
        var dataRows = hasHeader ? rows.Skip(1).ToList() : rows;
        if (dataRows.Count == 0) return;
        string cls = ClassRosterService.NormClass(_cls.Text);
        if (_allowedClasses != null && cls.Length > 0 && !_allowedClasses.Contains(cls))
        {
            _hint.Text = $"默认班级「{cls}」不在你的花名册维护范围内，请改用任教班。";
            _hint.Foreground = SeatUi.Danger;
            return;
        }
        int outOfScope = 0;
        if (_allowedClasses != null)
        {
            var allow = new HashSet<string>(_allowedClasses, StringComparer.Ordinal);
            int ci = fids.IndexOf(RosterConst.FClass);
            dataRows = dataRows.Where(r =>
            {
                string rowCls = ci >= 0 && ci < r.Length ? ClassRosterService.NormClass(r[ci]) : cls;
                if (rowCls.Length == 0 || allow.Contains(rowCls)) return true;
                outOfScope++;
                return false;
            }).ToList();
            if (dataRows.Count == 0)
            {
                _hint.Text = $"所有行的班级都不在你的花名册维护范围内（跳过 {outOfScope} 行）。";
                _hint.Foreground = SeatUi.Danger;
                return;
            }
        }
        var (added, updated, skipped, fieldsCreated) = ClassRosterService.ImportPasteRows(_book, dataRows, fids, cls, RosterConst.SourceManual);
        ResultMessage = $"新增 {added} 人" + (updated > 0 ? $"，补全已有学生空字段 {updated} 人（如学号）" : "")
                        + (skipped > 0 ? $"，跳过重复 / 无姓名 {skipped} 行" : "")
                        + (outOfScope > 0 ? $"，跳过范围外 {outOfScope} 行" : "")
                        + (fieldsCreated > 0 ? $"，新建自定义列 {fieldsCreated} 个" : "");
        DialogResult = true;
    }
}

/// <summary>
/// 科任老师 / 班主任选择「进入学生花名册维护」的任教班级子集。
/// 只列出账号任教班；全不选 = 恢复默认（全部任教班），不会锁死自己。
/// </summary>
public class RosterScopeWindow : Window
{
    readonly List<(string ClassKey, CheckBox Box, int Count)> _items = new();
    public List<string> Selected { get; private set; } = new();

    public RosterScopeWindow(ClassRosterBook book, Window? owner = null)
    {
        SeatUi.SetupWindow(this, "选择维护班级", 460, 520, owner);
        var owned = RosterClassScope.OwnedClasses();
        var school = new HashSet<string>(RosterClassScope.SchoolClasses(book), StringComparer.Ordinal);
        var list = owned.Where(school.Contains).ToList();
        foreach (var o in owned) if (!list.Contains(o)) list.Add(o);
        var picked = RosterClassScope.SelectedMaintenanceClasses(book);
        var keep = new HashSet<string>(picked, StringComparer.Ordinal);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in book.Students)
        {
            string c = ClassRosterService.NormClass(s.ClassKey);
            if (c.Length > 0) counts[c] = counts.TryGetValue(c, out int v) ? v + 1 : 1;
        }

        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("选择维护班级", 16, true));
        head.Children.Add(SeatUi.Lbl("仅列出你的任教班级。取消勾选的班不会出现在「学生花名册」里，也不会被同步、批量操作或导出覆盖；设置按账号保存在本机花名册中。",
            11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 10)));
        var linkRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var allBtn = SeatUi.BtnKind("全选", 27, "ghost", 10, 7, 11.5);
        var noneBtn = SeatUi.BtnKind("恢复默认（全部任教班）", 27, "plain", 10, 7, 11.5);
        allBtn.Margin = new Thickness(0, 0, 8, 0);
        allBtn.Click += (_, _) => { foreach (var it in _items) it.Box.IsChecked = true; };
        noneBtn.Click += (_, _) => { foreach (var it in _items) it.Box.IsChecked = false; };
        linkRow.Children.Add(allBtn);
        linkRow.Children.Add(noneBtn);
        head.Children.Add(linkRow);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var ok = SeatUi.BtnKind("保存", 32, "primary", 18);
        var cancel = SeatUi.BtnKind("取消", 32, "ghost", 16);
        ok.Click += (_, _) =>
        {
            Selected = _items.Where(x => x.Box.IsChecked == true).Select(x => x.ClassKey).ToList();
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        var foot = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        foot.Children.Add(SeatUi.DialogFooter(ok, cancel));
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);

        var panel = new StackPanel();
        foreach (var c in list)
        {
            int n = counts.TryGetValue(c, out int v) ? v : 0;
            var box = new CheckBox
            {
                IsChecked = picked.Count == 0 || keep.Contains(c),
                Margin = new Thickness(0, 0, 0, 3),
                Padding = new Thickness(4, 3, 4, 3),
                Cursor = Cursors.Hand,
                FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            var txt = new TextBlock { Text = $"{c}　（{n} 人）", Foreground = SeatUi.Body };
            box.Content = txt;
            _items.Add((c, box, n));
            panel.Children.Add(box);
        }
        if (_items.Count == 0)
            panel.Children.Add(SeatUi.Lbl("当前账号还没有填写任教班级，请让管理员在「用户管理」里补充。", 12, false, SeatUi.Muted,
                TextAlignment.Left, TextWrapping.Wrap));
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel });
        Content = root;
    }
}
