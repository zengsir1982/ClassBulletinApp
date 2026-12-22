using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using ScheduleCore.Grades;
using Border = System.Windows.Controls.Border;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using Thickness = System.Windows.Thickness;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Binding = System.Windows.Data.Binding;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 辅导清单窗口（v0.9）：按学生聚合备注（GradeNotes.BuildRoster）——最近状态、临界类型、本次分数、备注条数、最近备注。
/// 可改状态下拉 / 追加跟进 / 删除最近一条 / 导出（默认脱敏）。可见性：科任默认只看本科备注，SubjectSeeOtherNotes 开后全看。
/// </summary>
public class CoachingWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush Bad = new(Color.FromRgb(0xB9, 0x1C, 0x1C));

    readonly GradeBook _book;
    readonly GradeExam? _exam;
    readonly string _subject;
    readonly string _classKey;
    readonly bool _isSubj;
    readonly string _mySub;
    readonly Action? _save;

    readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)), RowBackground = Brushes.White,
        AlternatingRowBackground = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), Background = Brushes.White,
        RowHeight = 26, FontSize = 12.5, SelectionMode = DataGridSelectionMode.Single
    };
    readonly TextBlock _sub = new() { FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 8) };
    readonly ComboBox _filter = new() { Width = 110 };
    readonly TextBlock _selInfo = new() { FontSize = 12, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
    readonly ComboBox _status = new() { Width = 104 };
    readonly TextBox _noteBox = new() { Height = 48, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6, 4, 6, 4), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly Button _btnSaveFollow = new() { Content = "保存跟进", Padding = new Thickness(12, 5, 12, 5), Background = Primary, Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
    readonly Button _btnDelete = new() { Content = "删除最近一条", Padding = new Thickness(10, 5, 10, 5), Cursor = System.Windows.Input.Cursors.Hand };
    readonly TextBlock _editorHint = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    List<CoachingRow> _rows = new();

    public bool Changed { get; private set; }

    public CoachingWindow(GradeBook book, GradeExam? exam, string subject, string? classKey,
        bool isSubjectTeacher, string? mySubject, Action? saveBook = null)
    {
        _book = book; _exam = exam; _subject = GradeConst.NormSubject(subject ?? ""); _classKey = classKey ?? "";
        _isSubj = isSubjectTeacher; _mySub = mySubject ?? ""; _save = saveBook;

        Title = "辅导清单";
        Width = 960; Height = 660; MinWidth = 820; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(18, 14, 18, 12);

        var root = new DockPanel();

        var head = new StackPanel();
        DockPanel.SetDock(head, System.Windows.Controls.Dock.Top);
        var titleRow = new DockPanel();
        titleRow.Children.Add(new TextBlock { Text = "辅导清单", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Ink });
        var headBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(headBtns, System.Windows.Controls.Dock.Right);
        var btnExport = new Button { Content = "导出清单…", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), Cursor = System.Windows.Input.Cursors.Hand };
        btnExport.Click += (_, _) => Export();
        var btnClose = new Button { Content = "关闭", Padding = new Thickness(10, 4, 10, 4), Cursor = System.Windows.Input.Cursors.Hand };
        btnClose.Click += (_, _) => Close();
        headBtns.Children.Add(btnExport); headBtns.Children.Add(btnClose);
        titleRow.Children.Add(headBtns);
        head.Children.Add(titleRow);
        head.Children.Add(_sub);

        // 筛选
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        bar.Children.Add(new TextBlock { Text = "状态", FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _filter.ItemsSource = new[] { "全部状态" }.Concat(GradeConst.NoteStatuses).ToList();
        _filter.SelectedIndex = 0;
        _filter.SelectionChanged += (_, _) => { if (IsLoaded) Bind(); };
        _filter.Margin = new Thickness(0, 0, 14, 0);
        bar.Children.Add(_filter);
        bar.Children.Add(new TextBlock
        {
            Text = "每名学生一行（跨考次按姓名 + 考号聚合）· 状态 = 最近一条备注 · 只存本机、不上传 · 科任默认只看本科备注（成绩口径可开「看其他老师备注」）",
            FontSize = 11.5, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        });
        head.Children.Add(bar);
        root.Children.Add(head);

        // 列
        _grid.Columns.Add(new DataGridTextColumn { Header = "姓名", Binding = new Binding("StudentName"), Width = 84 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "班级", Binding = new Binding("ClassKey"), SortMemberPath = "ClassSortKey", Width = 92 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "状态", Binding = new Binding("Status"), Width = 62 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "临界类型", Binding = new Binding("CriticalGroup"), Width = 68 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "本次分数", Binding = new Binding("Score") { StringFormat = "0.##" }, Width = 62 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "等级", Binding = new Binding("Band"), Width = 40 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "备注数", Binding = new Binding("NoteCount"), Width = 48 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "最近备注", Binding = new Binding("LatestText"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "最近更新", Binding = new Binding("UpdatedAt"), Width = 104 });
        _grid.SelectionChanged += (_, _) => OnSelect();

        // 底部编辑区
        var editor = new Border { Background = Soft, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(editor, System.Windows.Controls.Dock.Bottom);
        var edStack = new StackPanel();
        edStack.Children.Add(_selInfo);
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        row1.Children.Add(new TextBlock { Text = "状态", FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _status.ItemsSource = GradeConst.NoteStatuses.ToList();
        _status.SelectedIndex = 0;
        _status.Margin = new Thickness(0, 0, 10, 0);
        row1.Children.Add(_status);
        _btnSaveFollow.Margin = new Thickness(0, 0, 8, 0);
        _btnSaveFollow.Click += (_, _) => SaveFollow();
        row1.Children.Add(_btnSaveFollow);
        _btnDelete.Click += (_, _) => DeleteLatest();
        row1.Children.Add(_btnDelete);
        edStack.Children.Add(row1);
        edStack.Children.Add(_noteBox);
        edStack.Children.Add(_editorHint);
        editor.Child = edStack;
        root.Children.Add(editor);

        root.Children.Add(_grid);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
        Loaded += (_, _) => { Reload(); OnSelect(); };
    }

    void Reload()
    {
        _rows = GradeNotes.BuildRoster(_book, _exam, _subject, _classKey.Length > 0 ? _classKey : null, _isSubj, _mySub);
        Bind();
        string scope = _exam != null ? _exam.Title : "全部考次";
        string cls = _classKey.Length > 0 ? _classKey : "全部班级";
        string subj = _subject.Length > 0 ? _subject : "全部科目";
        _sub.Text = $"{scope} · {cls} · {subj} · 共 {_rows.Count} 人（当前显示 {_grid.ItemsSource?.Cast<object>().Count() ?? 0} 人）"
            + (_rows.Count == 0 ? " · 还没有辅导备注：在「明细」右栏勾选临界生保存，或在「成长轨迹」里保存备注" : "");
    }

    void Bind()
    {
        string f = _filter.SelectedItem as string ?? "全部状态";
        var shown = f == "全部状态" ? _rows : _rows.Where(r => r.Status == f).ToList();
        _grid.ItemsSource = shown;
        if (shown.Count > 0 && _grid.SelectedItem == null) _grid.SelectedIndex = 0;
    }

    CoachingRow? Sel => _grid.SelectedItem as CoachingRow;

    void OnSelect()
    {
        var r = Sel;
        if (r == null)
        {
            _selInfo.Text = "在上表选一名学生，可改状态 / 追加一条跟进记录。";
            _noteBox.IsEnabled = false; _status.IsEnabled = false; _btnSaveFollow.IsEnabled = false; _btnDelete.IsEnabled = false;
            _noteBox.Text = "";
            _editorHint.Text = "";
            return;
        }
        _noteBox.IsEnabled = true; _status.IsEnabled = true; _btnSaveFollow.IsEnabled = true; _btnDelete.IsEnabled = r.Latest != null;
        _selInfo.Text = $"{r.StudentName}（{r.ClassKey}）· 当前状态 {r.Status} · 已跟进 {r.NoteCount} 次"
            + (r.CriticalGroup.Length > 0 ? $" · {r.CriticalGroup}" : "")
            + (r.Score != null ? $" · 本次 {r.Score:0.##}（{r.Band}）" : "")
            + $" · 最近 {r.UpdatedAt}（{r.Latest?.Source ?? "—"}）";
        var st = GradeConst.NoteStatuses.Contains(r.Status) ? r.Status : "待跟进";
        _status.SelectedItem = st;
        if (_noteBox.Text.Trim().Length == 0 && r.Latest != null && r.Latest.Text.Length > 0)
            _noteBox.Text = "";
        _editorHint.Text = "「保存跟进」会把上面内容作为一条新备注追加（Source=辅导清单），状态按左侧下拉更新；「删除最近一条」只删该生最近一条备注。仅本机可见。";
    }

    void SaveFollow()
    {
        var r = Sel;
        if (r == null) return;
        string text = _noteBox.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "请填写跟进内容（写下这次辅导 / 下次目标）。", "辅导清单", MessageBoxButton.OK, MessageBoxImage.Information);
            _noteBox.Focus(); return;
        }
        var note = new StudentNote
        {
            StudentId = r.Latest?.StudentId ?? r.StudentId,
            StudentName = r.StudentName, ExamNo = r.ExamNo, ClassKey = r.ClassKey,
            ExamId = r.Latest?.ExamId ?? _exam?.Id ?? "",
            Subject = _subject.Length > 0 ? _subject : (r.Latest?.Subject ?? ""),
            Status = _status.SelectedItem as string ?? "待跟进", Text = text, Author = "本机", Source = "辅导清单"
        };
        if (!GradeNotes.Save(_book, note, out var err))
        {
            MessageBox.Show(this, err, "辅导清单", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Changed = true;
        _save?.Invoke();
        _noteBox.Text = "";
        Reload();
    }

    void DeleteLatest()
    {
        var r = Sel;
        if (r?.Latest == null) return;
        var ans = MessageBox.Show(this, $"删除 {r.StudentName} 最近一条备注？\n「{r.Latest.UpdatedAt} · {r.Latest.Status} · {(r.Latest.Text.Length > 36 ? r.Latest.Text[..36] + "…" : r.Latest.Text)}」\n只删这一条（其余备注保留）。", "辅导清单", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (ans != MessageBoxResult.Yes) return;
        if (!GradeNotes.Delete(_book, r.Latest.Id)) return;
        Changed = true;
        _save?.Invoke();
        Reload();
    }

    void Export()
    {
        var rows = (_grid.ItemsSource as IEnumerable<CoachingRow>)?.ToList() ?? new List<CoachingRow>();
        if (rows.Count == 0) { MessageBox.Show(this, "当前清单为空，没有可导出的内容。", "导出辅导清单", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var raw = $"辅导清单_{(_exam?.Title ?? "全部考次")}_{DateTime.Now:yyyyMMdd}";
        var safe = string.Join("", raw.Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (safe.Length == 0) safe = "辅导清单";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出辅导清单（默认脱敏）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = safe, DefaultExt = ".xlsx", AddExtension = true
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            string title = (_exam?.Title ?? "全部考次") + (_subject.Length > 0 ? " · " + _subject : "") + (_classKey.Length > 0 ? " · " + _classKey : "");
            int n = GradeExporter.ExportCoachingList(_book, rows, title, dlg.FileName);
            MessageBox.Show(this, $"已导出辅导清单 {n} 行（默认脱敏）。\n文件：{dlg.FileName}", "导出辅导清单", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出辅导清单", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
