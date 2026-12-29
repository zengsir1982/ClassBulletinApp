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
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using ListBox = System.Windows.Controls.ListBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextWrapping = System.Windows.TextWrapping;

namespace ClassBulletinApp;

/// <summary>r329（方案 A）：「本节记录人」弹窗句柄：供 AskRecorder 与 --ui-check 共用（不弹模态框也能验）。</summary>
internal sealed class RecorderDialogHandle
{
    public Window Window { get; set; } = null!;
    public ScrollViewer SectionsScroll { get; set; } = null!;
    public TextBox CustomBox { get; set; } = null!;
    public Button UseCustomBtn { get; set; } = null!;
    public SeatRecorder? Result { get; set; }
    public bool Modal { get; set; }
}

/// <summary>座位表基础弹窗：人数、记录人、点评、名单挑人、分组模板、整组对调、附加座。</summary>
internal static class SeatDialogs
{
    /// <summary>随机抽几人：默认 1 人，左右 − / ＋、快捷 2/3/4/6，上限为本轮剩余人数。</summary>
    public static int? AskCount(Window owner, int current, int remaining)
    {
        if (remaining <= 0)
        {
            MessageBox.Show(owner, "本轮已无可选学生，请先「重置本轮」或调整范围 / 考勤状态。", "随机抽人",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        var w = new Window();
        SeatUi.SetupWindow(w, "随机抽几人？", 420, 320, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 14) };
        root.Children.Add(SeatUi.Lbl("随机抽几人？", 17, true));
        root.Children.Add(SeatUi.Lbl($"本轮剩余 {remaining} 人可选（请假 / 缺勤、固定不抽与本轮已抽不参与）",
            12, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 14)));

        int value = Math.Max(1, Math.Min(current, remaining));
        var ok = SeatUi.Btn("开始抽取", 34, true, 22);
        var cancel = SeatUi.Btn("取消", 34, pad: 18);
        var num = SeatUi.Lbl(value.ToString(), 40, true, SeatUi.Primary, TextAlignment.Center);
        var minus = SeatUi.Btn("−", 40, pad: 16); minus.FontSize = 20;
        var plus = SeatUi.Btn("＋", 40, pad: 16); plus.FontSize = 20;
        var numBox = new Border
        {
            Child = num, Width = 96, Height = 48, Background = SeatUi.PrimarySoft,
            BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        var stepper = SeatUi.Row(minus, numBox, plus);
        stepper.HorizontalAlignment = HorizontalAlignment.Center;
        root.Children.Add(stepper);

        var quick = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        foreach (int q in new[] { 2, 3, 4, 6 })
        {
            var b = SeatUi.Btn($"{q} 人", 26, pad: 10);
            b.Margin = new Thickness(4, 0, 4, 0);
            b.Tag = q;
            b.Click += (_, _) => { value = Math.Min(q, remaining); num.Text = value.ToString(); Refresh(); };
            quick.Children.Add(b);
        }
        root.Children.Add(quick);

        void Refresh()
        {
            num.Text = value.ToString();
            minus.IsEnabled = value > 1;
            plus.IsEnabled = value < remaining;
            ok.IsEnabled = value >= 1 && value <= remaining;
        }
        minus.Click += (_, _) => { if (value > 1) { value--; Refresh(); } };
        plus.Click += (_, _) => { if (value < remaining) { value++; Refresh(); } };

        int? result = null;
        ok.Click += (_, _) => { result = value; w.DialogResult = true; };
        cancel.Click += (_, _) => { w.DialogResult = false; };
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        Refresh();
        return w.ShowDialog() == true ? result : null;
    }

    /// <summary>记录人切换：默认课表当节老师；手改只对当前 日期 + 节次 生效。</summary>
    /// <summary>
    /// 本节记录人：大屏点选候选（按课表 / 本班其他任课老师 / 电教管理员），单击即生效；
    /// 底部常显「自己输入名字」一行（键盘输入 + 使用这个名字），候选区可滚动、窗口高度随内容自适应。
    /// </summary>
    public static SeatRecorder? AskRecorder(Window owner, SeatRecorder current, string context,
        IReadOnlyList<string>? teachers = null, IReadOnlyList<string>? avAdmins = null)
    {
        var dlg = BuildRecorderDialog(owner, current, context, teachers, avAdmins);
        dlg.Modal = true;
        return dlg.Window.ShowDialog() == true ? dlg.Result : null;
    }

    /// <summary>构造「本节记录人」弹窗（不弹模态框，供 AskRecorder 与诊断共用）。</summary>
    internal static RecorderDialogHandle BuildRecorderDialog(Window? owner, SeatRecorder current, string context,
        IReadOnlyList<string>? teachers = null, IReadOnlyList<string>? avAdmins = null)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "本节记录人", 520, 440, owner);
        w.ResizeMode = ResizeMode.NoResize;
        w.SizeToContent = SizeToContent.Height;   // r329（方案 A）：高度随内容自适应
        w.MinHeight = 0;
        var handle = new RecorderDialogHandle { Window = w };
        var root = new StackPanel { Margin = new Thickness(20, 14, 20, 12) };
        root.Children.Add(SeatUi.Lbl("本节记录人 · 点一下即切换", 17, true));
        root.Children.Add(SeatUi.Lbl(context, 11.5, false, SeatUi.Muted, margin: new Thickness(0, 4, 0, 10)));

        // 候选区放进滚动容器：任课老师 / 电教管理员再多也不顶掉底部输入行与取消按钮
        var sections = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 268, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = sections, Margin = new Thickness(0, 0, -4, 0), Focusable = false
        };
        root.Children.Add(scroll);

        string timetable = current.TimetableTeacher;
        void Pick(string name, string source, string detail)
        {
            handle.Result = new SeatRecorder
            {
                Name = name, Source = source, TimetableTeacher = timetable, Detail = detail
            };
            if (handle.Modal) w.DialogResult = true;
        }
        Button Chip(string text, string sub, Action act, bool primary = false)
        {
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(SeatUi.Lbl(text, 13.5, true, primary ? SeatUi.PrimaryDark : SeatUi.Ink));
            if (sub.Length > 0) sp.Children.Add(SeatUi.Lbl(sub, 10.5, false, SeatUi.Muted, margin: new Thickness(0, 1, 0, 0)));
            var b = new Button
            {
                Content = sp, Height = 42, MinWidth = 118, Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 8, 8), Cursor = Cursors.Hand, FocusVisualStyle = null,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = primary ? SeatUi.PrimarySoft : SeatUi.Paper,
                BorderBrush = primary ? SeatUi.PrimaryBorder : SeatUi.GhostBorder, BorderThickness = new Thickness(1),
                Style = SeatUi.FlatBtnStyle(9)
            };
            b.Click += (_, _) => act();
            return b;
        }

        void Section(string title, Action<WrapPanel> fill)
        {
            sections.Children.Add(SeatUi.Lbl(title, 12, true, SeatUi.Muted, margin: new Thickness(0, 6, 0, 5)));
            var wp = new WrapPanel();
            fill(wp);
            if (wp.Children.Count > 0) sections.Children.Add(wp);
        }

        Section("按课表", wp =>
        {
            if (!string.IsNullOrWhiteSpace(timetable))
                wp.Children.Add(Chip(timetable + " 老师", "恢复课表自动", () => Pick(timetable, "timetable", "按课表当节老师"), true));
            else wp.Children.Add(SeatUi.Lbl("本课表未配置任课老师，可从下面点选。", 11.5, false, SeatUi.Hint));
        });

        var otherTeachers = (teachers ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t) && !string.Equals(t.Trim(), timetable, StringComparison.Ordinal))
            .Select(t => t.Trim()).Distinct(StringComparer.Ordinal).ToList();
        Section("本班其他任课老师", wp =>
        {
            foreach (var t in otherTeachers)
                wp.Children.Add(Chip(t, "本节记录人", () => Pick(t, "manual", "本节点选任课老师")));
        });

        var avs = (avAdmins ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
            .Distinct(StringComparer.Ordinal).ToList();
        Section("电教管理员", wp =>
        {
            foreach (var t in avs)
                wp.Children.Add(Chip(t, "电教管理员", () => Pick(t, "manual", "本节点选电教管理员")));
        });

        // 方案 A：自定义输入常显（不再折叠），想临时指定名单外的人直接打字回车 / 点按钮
        root.Children.Add(new Border { Height = 1, Background = SeatUi.Line, Margin = new Thickness(0, 2, 0, 8) });
        var customRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var customLab = SeatUi.Lbl("自己输入名字：", 12.5, true, SeatUi.Body);
        customLab.VerticalAlignment = VerticalAlignment.Center;
        customRow.Children.Add(customLab);
        var txt = new TextBox
        {
            Text = current.Source == "manual" ? current.Name : "", Width = 214, Height = 32,
            Padding = new Thickness(8, 4, 8, 4), FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC7, 0xCF, 0xDA)),
            ToolTip = "名单外 / 临时记录人：输入姓名后回车，或点右侧「使用这个名字」"
        };
        customRow.Children.Add(txt);
        var bUse = SeatUi.Btn("使用这个名字", 32, true, 12);
        bUse.Margin = new Thickness(8, 0, 0, 0);
        bUse.ToolTip = "把输入的姓名作为本节记录人（仅当前日期 + 节次生效）";
        void UseCustom()
        {
            string name = txt.Text.Trim();
            if (name.Length == 0)
            {
                MessageBox.Show(w, "请先填写姓名，或点上方候选。", "本节记录人", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Pick(name, "manual", "自己输入姓名（本节手动指定）");
        }
        bUse.Click += (_, _) => UseCustom();
        txt.KeyDown += (_, e) => { if (e.Key == Key.Enter) { UseCustom(); e.Handled = true; } };
        customRow.Children.Add(bUse);
        root.Children.Add(customRow);

        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        cancel.Margin = new Thickness(0, 10, 0, 0);
        cancel.Click += (_, _) => { if (handle.Modal) w.DialogResult = false; else w.Close(); };
        root.Children.Add(cancel);
        w.Content = root;
        handle.SectionsScroll = scroll;
        handle.CustomBox = txt;
        handle.UseCustomBtn = bUse;
        return handle;
    }

    /// <summary>单条点评卡：表扬 / 提醒切换 + 快捷标签 + 一句补充（≤60 字）。</summary>
    public static (string Kind, string Tag, string Text)? AskReview(Window owner, string studentName,
        SeatSettings st, string initialKind = "praise", string initialTag = "", string initialText = "")
    {
        var w = new Window();
        SeatUi.SetupWindow(w, $"点评 · {studentName}", 500, 440, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl($"课堂表现点评 · {studentName}", 16, true));
        root.Children.Add(SeatUi.Lbl("表扬与提醒都会留痕；默认只展示表扬，提醒不上墙。", 12, false, SeatUi.Muted, margin: new Thickness(0, 4, 0, 12)));

        var rbPraise = new RadioButton { Content = "表扬（+1）", IsChecked = initialKind != "reminder", FontSize = 13, Margin = new Thickness(0, 0, 16, 0), Cursor = Cursors.Hand };
        var rbRemind = new RadioButton { Content = "提醒", IsChecked = initialKind == "reminder", FontSize = 13, Cursor = Cursors.Hand };
        root.Children.Add(SeatUi.Row(rbPraise, rbRemind));

        var tags = new WrapPanel { Margin = new Thickness(0, 10, 0, 8) };
        var txtTag = new TextBox { Height = 28, Width = 160, Padding = new Thickness(6, 3, 6, 3), FontSize = 12 };
        var activeTag = initialTag;
        void BuildTags()
        {
            tags.Children.Clear();
            bool isPraise = rbPraise.IsChecked == true;
            // r348：标签与权重取当前评价方案；标签按钮带出该标签权重
            var sch = SeatService.ActiveReviewScheme(st);
            var pool = isPraise ? SeatService.ActivePraiseTags(st) : SeatService.ActiveRemindTags(st);
            rbPraise.Content = $"表扬（{SeatService.SignedScore(sch.PraiseWeight)}）";
            rbRemind.Content = $"提醒（{SeatService.SignedScore(sch.RemindWeight)}）";
            foreach (var t in pool)
            {
                int w = SeatService.ReviewWeight(st, isPraise ? "praise" : "reminder", t);
                var b = SeatUi.Btn($"{t} {SeatService.SignedScore(w)}", 26, pad: 9);
                b.Margin = new Thickness(0, 0, 6, 6);
                b.Tag = t;
                b.Click += (_, _) => { activeTag = t; txtTag.Text = t; };
                tags.Children.Add(b);
            }
        }
        rbPraise.Checked += (_, _) => BuildTags();
        rbRemind.Checked += (_, _) => BuildTags();
        BuildTags();
        txtTag.Text = activeTag;
        root.Children.Add(tags);
        root.Children.Add(SeatUi.Row(SeatUi.Lbl("标签", 12, false, SeatUi.Muted, margin: new Thickness(0, 0, 8, 0)),
            txtTag, SeatUi.Lbl("可自填", 11, false, SeatUi.Hint, margin: new Thickness(8, 0, 0, 0))));

        var txtText = new TextBox
        {
            Height = 62, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Text = initialText, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(8, 6, 8, 6),
            FontSize = 12.5, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC7, 0xCF, 0xDA))
        };
        root.Children.Add(SeatUi.Lbl("一句补充（≤60 字）", 12, false, SeatUi.Muted, margin: new Thickness(0, 10, 0, 4)));
        root.Children.Add(txtText);

        var ok = SeatUi.Btn("记一条", 32, true, 20);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        (string, string, string)? result = null;
        ok.Click += (_, _) =>
        {
            result = (rbPraise.IsChecked == true ? "praise" : "reminder",
                txtTag.Text.Trim(), txtText.Text.Trim().Length > 60 ? txtText.Text.Trim()[..60] : txtText.Text.Trim());
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true ? result : null;
    }

    /// <summary>从名单挑人落位（图片版对照落位主路径 / 调整座位）。</summary>
    public static string? AskStudent(Window owner, SeatRoster roster, string title = "从名单挑人落位", string hint = "")
    {
        var w = new Window();
        SeatUi.SetupWindow(w, title, 420, 550, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 12) };
        root.Children.Add(SeatUi.Lbl(title, 16, true));
        if (hint.Length > 0) root.Children.Add(SeatUi.Lbl(hint, 11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        var search = new TextBox { Height = 30, Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(8, 4, 8, 4), FontSize = 12.5 };
        var list = new ListBox { Height = 280, FontSize = 13 };
        var all = roster.ActiveStudents.OrderBy(s => s.SeatNo).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
        var view = new List<SeatStudent>();
        void Fill()
        {
            string q = search.Text.Trim();
            view = all.Where(s => q.Length == 0 || s.Name.Contains(q) || s.StudentNo.Contains(q)).ToList();
            list.ItemsSource = view.Select(s => $"{s.StudentNo}  {s.Name}").ToList();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }
        search.TextChanged += (_, _) => Fill();
        Fill();
        string? result = null;
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= view.Count) return;
            result = view[list.SelectedIndex].StudentId;
            w.DialogResult = true;
        };
        root.Children.Add(search);
        root.Children.Add(list);
        var ok = SeatUi.Btn("落位到该座", 32, true, 16);
        var cancel = SeatUi.Btn("取消", 32, pad: 16);
        ok.Click += (_, _) =>
        {
            // 按列表索引取学生，绝不按姓名反查（同名 / 空格名会串人）
            if (list.SelectedIndex < 0 || list.SelectedIndex >= view.Count) return;
            result = view[list.SelectedIndex].StudentId;
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true ? result : null;
    }

    /// <summary>位置小组模板选择（含 2×4 余排明示与覆盖确认）。</summary>
    public static string? AskGroupingTemplate(Window owner, SeatingLayout layout, out int customCols, out int customRows)
    {
        customCols = 2; customRows = 3;
        var w = new Window();
        SeatUi.SetupWindow(w, "按模板重新分组", 520, 470, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("按模板重新分组（位置小组）", 16, true));
        root.Children.Add(SeatUi.Lbl("空位计入小组槽位；覆盖后原自定义位置分组将被替换（可一步撤销）。分组方案与考勤 / 点评记录不受影响。",
            12, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 10)));

        string chosen = "grid2x3";
        var rb1 = new RadioButton { Content = "2 列 × 3 行（6 槽 / 组，默认，整齐 8 组）", IsChecked = true, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 4), Cursor = Cursors.Hand };
        var rb2 = new RadioButton { Content = "2 列 × 4 行（8 槽 / 组；余 2 排自动成 4 个 2×2 的 4 槽组）", FontSize = 12.5, Margin = new Thickness(0, 4, 0, 4), Cursor = Cursors.Hand };
        var rb3 = new RadioButton { Content = "4 列 × 2 行（8 槽 / 组，整齐 6 组排满 48 槽，8 人组推荐）", FontSize = 12.5, Margin = new Thickness(0, 4, 0, 4), Cursor = Cursors.Hand };
        var rb4 = new RadioButton { Content = "自定义行列：", FontSize = 12.5, Margin = new Thickness(0, 4, 0, 4), Cursor = Cursors.Hand };
        var tbCol = new TextBox { Text = "2", Width = 48, Height = 26, Margin = new Thickness(10, 0, 4, 0), TextAlignment = TextAlignment.Center };
        var tbRow = new TextBox { Text = "3", Width = 48, Height = 26, Margin = new Thickness(4, 0, 4, 0), TextAlignment = TextAlignment.Center };
        var preview = SeatUi.Lbl("", 12, false, SeatUi.Primary, wrap: TextWrapping.Wrap, margin: new Thickness(0, 12, 0, 0));

        void UpdatePreview()
        {
            string mode = rb1.IsChecked == true ? "grid2x3" : rb2.IsChecked == true ? "grid2x4" : rb3.IsChecked == true ? "grid4x2" : "custom";
            if (!int.TryParse(tbCol.Text, out int cc)) cc = 2;
            if (!int.TryParse(tbRow.Text, out int rr)) rr = 3;
            var g = SeatService.GeneratePositionGroups(layout, mode, cc, rr);
            preview.Text = $"预计 {g.Groups.Count} 个位置小组：" + string.Join("、", g.Groups.Select(x => $"{x.Name} {x.Slots.Count}槽"));
        }
        foreach (var rb in new[] { rb1, rb2, rb3, rb4 }) rb.Checked += (_, _) => UpdatePreview();
        tbCol.TextChanged += (_, _) => UpdatePreview();
        tbRow.TextChanged += (_, _) => UpdatePreview();
        root.Children.Add(rb1); root.Children.Add(rb2); root.Children.Add(rb3);
        root.Children.Add(SeatUi.Row(rb4, tbCol, SeatUi.Lbl("列 ×", 12), tbRow, SeatUi.Lbl("行", 12)));
        root.Children.Add(preview);
        UpdatePreview();

        var ok = SeatUi.Btn("确认覆盖分组", 32, true, 16);
        var cancel = SeatUi.Btn("取消", 32, pad: 16);
        string? result = null;
        int ccOut = 2, rrOut = 3;
        ok.Click += (_, _) =>
        {
            chosen = rb1.IsChecked == true ? "grid2x3" : rb2.IsChecked == true ? "grid2x4" : rb3.IsChecked == true ? "grid4x2" : "custom";
            if (chosen == "custom")
            {
                if (!int.TryParse(tbCol.Text, out ccOut) || ccOut < 1) ccOut = 2;
                if (!int.TryParse(tbRow.Text, out rrOut) || rrOut < 1) rrOut = 3;
            }
            result = chosen;
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        if (w.ShowDialog() != true) return null;
        customCols = ccOut; customRows = rrOut;
        return result;
    }

    /// <summary>整组对调：两种口径 + 逐格预览。</summary>
    public static bool AskSwap(Window owner, SeatingLayout layout, out string aId, out string bId, out bool onlyPeople)
    {
        aId = bId = ""; onlyPeople = false;
        var groups = layout.Grouping.Groups;
        if (groups.Count < 2) { MessageBox.Show(owner, "至少需要两个位置小组才能对调。", "整组对调"); return false; }
        var w = new Window();
        SeatUi.SetupWindow(w, "整组对调 · 预览", 620, 490, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("整组对调", 16, true));
        var cbA = SeatUi.Combo(); cbA.ItemsSource = groups.Select(g => g.Name).ToList(); cbA.SelectedIndex = 0;
        var cbB = SeatUi.Combo(); cbB.ItemsSource = groups.Select(g => g.Name).ToList(); cbB.SelectedIndex = 1;
        var swapRow = SeatUi.Row(SeatUi.Lbl("组 A", 12.5, true, margin: new Thickness(0, 0, 8, 0)), cbA,
            SeatUi.Lbl("与", 12.5, margin: new Thickness(14, 0, 14, 0)),
            SeatUi.Lbl("组 B", 12.5, true, margin: new Thickness(0, 0, 8, 0)), cbB);
        swapRow.Margin = new Thickness(0, 10, 0, 10);
        root.Children.Add(swapRow);

        var rbSlots = new RadioButton { Content = "按座槽逐一交换（默认：空位随座槽一起走）", IsChecked = true, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 4), Cursor = Cursors.Hand };
        var rbPeople = new RadioButton { Content = "只调人不调空位（各自空位保持原位，仅实到人数相同时可用）", FontSize = 12.5, Margin = new Thickness(0, 2, 0, 8), Cursor = Cursors.Hand };
        root.Children.Add(rbSlots); root.Children.Add(rbPeople);

        var preview = new TextBox
        {
            IsReadOnly = true, Height = 170, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 0),
            Background = SeatUi.Surface, BorderBrush = SeatUi.Line, Padding = new Thickness(8, 6, 8, 6)
        };
        root.Children.Add(preview);

        string err = "";
        void Refresh()
        {
            var ga = groups[Math.Max(0, cbA.SelectedIndex)];
            var gb = groups[Math.Max(0, cbB.SelectedIndex)];
            bool ok = SeatService.TrySwapPositionGroups(layout, ga.Id, gb.Id, rbPeople.IsChecked == true, out err, apply: false);
            rbPeople.IsEnabled = true;
            if (!ok)
            {
                preview.Text = "不可执行：" + err;
                return;
            }
            var sa = SeatService.OrderedGroupSlots(layout, ga);
            var sb = SeatService.OrderedGroupSlots(layout, gb);
            var lines = new List<string>();
            for (int i = 0; i < Math.Max(sa.Count, sb.Count); i++)
            {
                string? va = i < sa.Count ? SeatService.CellOf(layout, sa[i])?.StudentId : null;
                string? vb = i < sb.Count ? SeatService.CellOf(layout, sb[i])?.StudentId : null;
                string ca = i < sa.Count ? sa[i] : "—";
                string cb = i < sb.Count ? sb[i] : "—";
                lines.Add($"{ca}[{va ?? "空位"}]  ⇄  {cb}[{vb ?? "空位"}]");
            }
            preview.Text = string.Join(Environment.NewLine, lines);
        }
        cbA.SelectionChanged += (_, _) => Refresh();
        cbB.SelectionChanged += (_, _) => Refresh();
        rbSlots.Checked += (_, _) => Refresh();
        rbPeople.Checked += (_, _) => Refresh();
        Refresh();

        var okBtn = SeatUi.Btn("执行对调", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        string resA = "", resB = ""; bool resOnly = false;
        okBtn.Click += (_, _) =>
        {
            var ga = groups[Math.Max(0, cbA.SelectedIndex)];
            var gb = groups[Math.Max(0, cbB.SelectedIndex)];
            if (!SeatService.TrySwapPositionGroups(layout, ga.Id, gb.Id, rbPeople.IsChecked == true, out err, apply: false))
            { MessageBox.Show(w, err, "整组对调", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            resA = ga.Id; resB = gb.Id; resOnly = rbPeople.IsChecked == true;
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(okBtn, cancel));
        w.Content = root;
        if (w.ShowDialog() != true) return false;
        aId = resA; bId = resB; onlyPeople = resOnly;
        return true;
    }

    /// <summary>附加座区设置：预设讲台左/右、靠墙左/右、后排加座，默认全部关闭。</summary>
    public static List<SeatExtraZone> AskExtraZones(Window owner, List<SeatExtraZone> current)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "布局与特殊座位", 520, 480, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("附加座区（主阵列 8 列 × 6 排不变）", 16, true));
        root.Children.Add(SeatUi.Lbl("讲台左右、靠墙、后排加座等零星座位放独立命名座区；默认全部关闭。附加座不进位置小组模板与整组对调，但考勤 / 点评 / 随机按学生统一参与。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 12)));

        var presets = new[]
        {
            ("pl", "讲台左侧", "podium-left"), ("pr", "讲台右侧", "podium-right"),
            ("ml", "主阵列左侧靠墙", "main-left"), ("mr", "主阵列右侧靠墙", "main-right"),
            ("br", "后排加座", "back-row")
        };
        var rows = new List<(CheckBox On, TextBox Count, TextBox Name, string Id, string Anchor)>();
        foreach (var (id, name, anchor) in presets)
        {
            var old = current.FirstOrDefault(z => z.Id == id);
            var cb = new CheckBox { Content = name, IsChecked = old != null, FontSize = 12.5, Width = 150, Cursor = Cursors.Hand };
            var cnt = new TextBox { Text = old?.Slots.Count.ToString() ?? "2", Width = 46, Height = 26, TextAlignment = TextAlignment.Center };
            var nm = new TextBox { Text = old?.Name ?? name, Width = 140, Height = 26, Padding = new Thickness(5, 3, 5, 3), FontSize = 12 };
            var zRow = SeatUi.Row(cb, SeatUi.Lbl("座位", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 6, 0)),
                cnt, SeatUi.Lbl("名称", 11.5, false, SeatUi.Muted, margin: new Thickness(12, 0, 6, 0)), nm);
            zRow.Margin = new Thickness(0, 4, 0, 4);
            root.Children.Add(zRow);
            rows.Add((cb, cnt, nm, id, anchor));
        }

        var ok = SeatUi.Btn("保存附加座区", 32, true, 16);
        var cancel = SeatUi.Btn("取消", 32, pad: 16);
        var result = new List<SeatExtraZone>();
        ok.Click += (_, _) =>
        {
            result.Clear();
            foreach (var r in rows)
            {
                if (r.On.IsChecked != true) continue;
                if (!int.TryParse(r.Count.Text, out int n) || n < 1 || n > 12)
                { MessageBox.Show(w, "附加座数量须在 1~12 之间。", "布局与特殊座位"); return; }
                result.Add(new SeatExtraZone
                {
                    Id = r.Id, Name = string.IsNullOrWhiteSpace(r.Name.Text) ? r.On.Content.ToString()! : r.Name.Text.Trim(),
                    Anchor = r.Anchor, Slots = Enumerable.Repeat("1", n).ToList()
                });
            }
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true ? result : current;
    }
}
