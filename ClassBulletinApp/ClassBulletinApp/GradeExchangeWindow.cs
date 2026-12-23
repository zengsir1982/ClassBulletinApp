using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ScheduleCore.Grades;
using Border = System.Windows.Controls.Border;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using DataGrid = System.Windows.Controls.DataGrid;
using PasswordBox = System.Windows.Controls.PasswordBox;
using TabControl = System.Windows.Controls.TabControl;
using TabItem = System.Windows.Controls.TabItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using FontFamily = System.Windows.Media.FontFamily;
using Thickness = System.Windows.Thickness;
using Brushes = System.Windows.Media.Brushes;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 阶段 C · 多机离线交换（快照 + 口令）：
/// 「导出」选考次 / 班级、设口令、默认脱敏 → 写 .cbgrade；
/// 「导入」选包 + 输口令 → 校验后可只读核对；未脱敏包可勾选某几场考试写入本机
/// （同名考试合并补缺，保留本机已有分数；v1.8）。
/// </summary>
public class GradeExchangeWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush Soft = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush WarnBg = new(Color.FromRgb(0xFE, 0xF3, 0xC7));
    static readonly SolidColorBrush WarnFg = new(Color.FromRgb(0x78, 0x35, 0x0F));
    static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x15, 0x80, 0x3D));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));

    readonly GradeBook _book;
    string _builtBy;
    readonly bool _canWrite;
    readonly Action<string>? _onWritten;

    // 导出
    readonly StackPanel _examChecks = new() { Orientation = Orientation.Vertical };
    readonly ComboBox _classCombo = new() { Width = 170 };
    readonly PasswordBox _pwd = new() { Width = 180 };
    readonly CheckBox _chkMask = new() { Content = "导出前脱敏姓名 / 考号（默认勾选，强烈建议；脱敏包只能核对，不能写入对方本机）", IsChecked = true, FontSize = 12.5 };
    readonly TextBlock _expStatus = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };

    // 导入
    readonly TextBox _impFile = new() { Width = 360, IsReadOnly = true };
    readonly PasswordBox _impPwd = new() { Width = 180 };
    readonly TextBlock _impSummary = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _impStatus = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    readonly DataGrid _impGrid = new() { IsReadOnly = true, AutoGenerateColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
        GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowHeight = 26, FontSize = 12.5,
        AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)) };
    readonly StackPanel _impWriteHost = new() { Orientation = Orientation.Vertical };
    readonly TextBlock _impWriteStatus = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly List<(int Index, CheckBox Box)> _impExamChecks = new();
    GradeSnapshot? _impSnap;
    string _impPath = "";

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    static Button Btn(string t, Action onClick, Brush? bg = null, bool primary = false)
    {
        var b = new Button
        {
            Content = t, Padding = new Thickness(12, 5, 12, 5), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0),
            Background = bg ?? (primary ? Primary : Brushes.White),
            Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    static Border Card(UIElement child, Brush? bg = null)
        => new() { Background = bg ?? Soft, BorderBrush = Line, BorderThickness = new Thickness(1),
                   CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 12), Child = child };

    public GradeExchangeWindow(GradeBook book, string builtBy = "", bool canWrite = true, Action<string>? onWritten = null)
    {
        _book = book;
        _builtBy = builtBy ?? "";
        _canWrite = canWrite;
        _onWritten = onWritten;
        Title = "分享导出与导入（离线交换 · 可核对，未脱敏包可写入本机）";
        Width = 940; Height = 740; MinWidth = 780; MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        var root = new StackPanel();
        root.Children.Add(Lbl("分享导出与导入", 19, true));
        var tip = Lbl("离线交换 · 快照 + 口令：导出 .cbgrade 给对方核对；未脱敏包可在「导入」页勾选某几场考试写入本机（同名考试合并补缺，保留本机已有分数，不联网）。", 12, false, Muted);
        tip.Margin = new Thickness(0, 2, 0, 10);
        root.Children.Add(tip);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "导出快照", Content = BuildExport() });
        tabs.Items.Add(new TabItem { Header = "导入核对 / 写入", Content = BuildImport() });
        root.Children.Add(tabs);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };

        BuildExamChecks();
    }

    UIElement BuildExport()
    {
        var sp = new StackPanel();
        var note = Lbl("选要打包的考次（默认全选）· 设口令后快照会被加密；对方需同一口令才能打开。要对方能写入本机，请取消勾选「导出前脱敏」。", 12, false, Muted);
        note.Margin = new Thickness(0, 4, 0, 8);
        sp.Children.Add(note);

        var examCard = Card(_examChecks);
        examCard.Margin = new Thickness(0, 0, 0, 10);
        sp.Children.Add(examCard);

        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        row1.Children.Add(Lbl("只导某班", 12, false, Muted));
        _classCombo.Items.Add("（全部班级）");
        foreach (var c in _book.Sheets.Select(s => s.ClassKey).Distinct().OrderBy(c => c, ScheduleCore.Grades.GradeConst.ClassComparer))
            _classCombo.Items.Add(c);
        _classCombo.SelectedIndex = 0;
        _classCombo.Margin = new Thickness(8, 0, 18, 0);
        row1.Children.Add(_classCombo);
        row1.Children.Add(Lbl("口令", 12, false, Muted));
        _pwd.Margin = new Thickness(8, 0, 8, 0);
        row1.Children.Add(_pwd);
        row1.Children.Add(Lbl("（留空 = 不加密，任何人可打开）", 11.5, false, Muted));
        sp.Children.Add(row1);

        _chkMask.Margin = new Thickness(0, 0, 0, 8);
        sp.Children.Add(_chkMask);

        var warn = new Border { Background = WarnBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 8) };
        warn.Child = Lbl("★ 交换包含分数与姓名，请用 U 盘 / 当面拷贝传递；不建议放进公开群。口令只是防外人误开，不是加密等级的数据保护。", 11.5, false, WarnFg);
        sp.Children.Add(warn);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 6) };
        btns.Children.Add(Btn("导出 .cbgrade…", DoExport, primary: true));
        sp.Children.Add(btns);
        sp.Children.Add(_expStatus);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    UIElement BuildImport()
    {
        var sp = new StackPanel();
        var note = Lbl("选择对方给的 .cbgrade，输入口令（若加密）→ 点「检查并载入」。可只读核对查看；未脱敏包可在下方勾选某几场考试写入本机成绩册。", 12, false, Muted);
        note.Margin = new Thickness(0, 4, 0, 8);
        sp.Children.Add(note);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        row.Children.Add(Btn("选择文件…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "选择成绩离线包", Filter = "成绩离线包 (*.cbgrade)|*.cbgrade|所有文件 (*.*)|*.*", CheckFileExists = true };
            if (dlg.ShowDialog() == true)
            {
                _impPath = dlg.FileName; _impFile.Text = Path.GetFileName(_impPath); _impStatus.Text = "";
                _impSnap = null; _impSummary.Text = ""; _impGrid.ItemsSource = null; ClearWritePanel();
            }
        }));
        _impFile.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(_impFile);
        sp.Children.Add(row);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        row2.Children.Add(Lbl("口令", 12, false, Muted));
        _impPwd.Margin = new Thickness(8, 0, 8, 0);
        row2.Children.Add(_impPwd);
        row2.Children.Add(Btn("检查并载入 →", DoInspect, primary: true));
        sp.Children.Add(row2);

        sp.Children.Add(_impSummary);
        _impSummary.Margin = new Thickness(0, 4, 0, 4);
        sp.Children.Add(_impStatus);

        _impWriteHost.Margin = new Thickness(0, 8, 0, 0);
        sp.Children.Add(_impWriteHost);

        _impGrid.Columns.Add(new DataGridTextColumn { Header = "考试", Binding = new System.Windows.Data.Binding("Title"), Width = 190 });
        _impGrid.Columns.Add(new DataGridTextColumn { Header = "班级", Binding = new System.Windows.Data.Binding("ClassKey"), SortMemberPath = "ClassSortKey", Width = 130 });
        _impGrid.Columns.Add(new DataGridTextColumn { Header = "科目", Binding = new System.Windows.Data.Binding("Subject"), Width = 70 });
        _impGrid.Columns.Add(new DataGridTextColumn { Header = "人数", Binding = new System.Windows.Data.Binding("Count"), Width = 60 });
        _impGrid.Columns.Add(new DataGridTextColumn { Header = "均分", Binding = new System.Windows.Data.Binding("Mean") { StringFormat = "0.0", TargetNullValue = "—" }, SortMemberPath = "Mean", Width = 70 });
        _impGrid.Columns.Add(new DataGridTextColumn { Header = "等级口径", Binding = new System.Windows.Data.Binding("BandSource"), Width = 110 });
        _impGrid.Height = 230; _impGrid.Margin = new Thickness(0, 8, 0, 0);
        sp.Children.Add(_impGrid);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    void BuildExamChecks()
    {
        foreach (var e in _book.Exams.OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
                     .ThenBy(e => e.Title, StringComparer.Ordinal))
        {
            var cb = new CheckBox { Content = $"{e.Title}{(string.IsNullOrWhiteSpace(e.Date) ? "" : "（" + e.Date + "）")}",
                IsChecked = true, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 2), Tag = e.Id };
            _examChecks.Children.Add(cb);
        }
        if (_examChecks.Children.Count == 0)
            _examChecks.Children.Add(Lbl("（本机还没有考次，先导入或新建考试）", 12, false, Muted));
    }

    void DoExport()
    {
        _expStatus.Foreground = Muted;
        var ids = _examChecks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => c.Tag?.ToString() ?? "").Where(x => x.Length > 0).ToList();
        if (ids.Count == 0) { _expStatus.Foreground = BadBrush; _expStatus.Text = "请至少选一场考试。"; return; }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存成绩离线包", FileName = $"成绩快照_{DateTime.Now:yyyyMMdd_HHmm}.cbgrade",
            Filter = "成绩离线包 (*.cbgrade)|*.cbgrade", AddExtension = true
        };
        if (dlg.ShowDialog() != true) return;
        string cls = _classCombo.SelectedIndex > 0 ? _classCombo.SelectedItem?.ToString() ?? "" : "";
        var opt = new GradePackageExportOptions
        {
            ExamIds = ids, ClassKey = cls, BuiltBy = _builtBy,
            Password = _pwd.Password ?? "", Mask = _chkMask.IsChecked == true
        };
        var r = GradePackage.Export(dlg.FileName, _book, opt);
        if (!r.Ok) { _expStatus.Foreground = BadBrush; _expStatus.Text = r.Error; return; }
        _expStatus.Foreground = OkBrush;
        _expStatus.Text = $"已导出：{Path.GetFileName(dlg.FileName)} · {r.ExamCount} 场 / {r.StudentCount} 人 / {r.RowCount} 条分数"
            + (r.Encrypted ? " · 已口令加密" : " · 未加密")
            + (r.Masked ? " · 已脱敏" : " · ⚠ 未脱敏（含真实姓名）")
            + $" · {r.Size / 1024} KB。把文件交给对方即可，本机成绩没有任何改动。";
    }

    void DoInspect()
    {
        _impStatus.Foreground = Muted;
        if (_impPath.Length == 0) { _impStatus.Foreground = BadBrush; _impStatus.Text = "请先选择离线包文件。"; return; }
        var r = GradePackage.Inspect(_impPath, _impPwd.Password ?? "");
        if (!r.Ok)
        {
            _impStatus.Foreground = BadBrush; _impStatus.Text = r.Error; _impSummary.Text = "";
            _impGrid.ItemsSource = null; _impSnap = null; ClearWritePanel(); return;
        }
        _impSummary.Text = r.Summary;
        _impSnap = r.Snapshot;
        _impStatus.Foreground = OkBrush;
        _impStatus.Text = r.Snapshot!.Masked
            ? "校验通过（SHA-256 完好）· 已脱敏，仅核对查看（不能写入本机）。"
            : "校验通过（SHA-256 完好）· 已载入，尚未写入本机成绩册。";
        var rows = new List<PreviewRow>();
        foreach (var e in r.Snapshot!.Exams)
            foreach (var sh in e.Sheets)
            {
                var scores = sh.Rows.Where(x => x.Score.HasValue).Select(x => x.Score!.Value).ToList();
                rows.Add(new PreviewRow
                {
                    Title = e.Title, ClassKey = sh.ClassKey, Subject = sh.Subject, Count = scores.Count,
                    Mean = scores.Count > 0 ? (double?)scores.Average() : null,
                    BandSource = string.IsNullOrWhiteSpace(sh.BandSource) ? "—" : sh.BandSource
                });
            }
        _impGrid.ItemsSource = rows;
        BuildWritePanel(r.Snapshot!);
    }

    void ClearWritePanel()
    {
        _impWriteHost.Children.Clear();
        _impExamChecks.Clear();
        _impWriteStatus.Text = "";
    }

    /// <summary>载入快照后按「能否写入 / 是否脱敏」展示写入区（未脱敏 + 有写权限才出勾选清单）。</summary>
    void BuildWritePanel(GradeSnapshot snap)
    {
        ClearWritePanel();
        if (!_canWrite)
        {
            var deny = Lbl("当前账号为科任老师（只读）：可以核对查看快照，不能写入本机成绩册；需要写入请用班主任 / 管理员账号。", 12, false, Muted);
            deny.Margin = new Thickness(0, 2, 0, 2);
            _impWriteHost.Children.Add(deny);
            return;
        }
        if (snap.Masked)
        {
            var warn = new Border
            {
                Background = WarnBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 2, 0, 2),
                Child = Lbl("此快照已脱敏（姓名 / 考号为打码值）：只能核对查看，不能写入本机。需要写入请让导出方取消「导出前脱敏」后重新导出。", 12, false, WarnFg)
            };
            _impWriteHost.Children.Add(warn);
            return;
        }
        var card = new StackPanel();
        card.Children.Add(Lbl("写入本机成绩册（可选某几场）", 13.5, true));
        var hint = Lbl("取消勾选不需要写入的考试。同名考试按「合并补缺」处理：保留本机已有分数与班级 / 科目，只补本机缺的学生与成绩；本机没有的考试整场新建（含等级线 / 总分）。", 11.5, false, Muted);
        hint.Margin = new Thickness(0, 2, 0, 4);
        card.Children.Add(hint);
        for (int i = 0; i < snap.Exams.Count; i++)
        {
            var e = snap.Exams[i];
            int rowCount = e.Sheets.Sum(sh => sh.Rows.Count);
            string label = $"{e.Title}{(string.IsNullOrWhiteSpace(e.Date) ? "" : "（" + e.Date + "）")} · {e.Sheets.Count} 张成绩单 / {rowCount} 条分数";
            var cb = new CheckBox { Content = label, IsChecked = true, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 2) };
            _impExamChecks.Add((i, cb));
            card.Children.Add(cb);
        }
        if (snap.Exams.Count == 0)
            card.Children.Add(Lbl("快照里没有考试数据，没什么可写入的。", 12, false, Muted));
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var btnWrite = Btn("写入本机选中考试…", DoWriteSelected, primary: true);
        btnWrite.IsEnabled = snap.Exams.Count > 0;
        btns.Children.Add(btnWrite);
        btns.Children.Add(Btn("全选", () => { foreach (var x in _impExamChecks) x.Box.IsChecked = true; }));
        btns.Children.Add(Btn("全不选", () => { foreach (var x in _impExamChecks) x.Box.IsChecked = false; }));
        card.Children.Add(btns);
        card.Children.Add(_impWriteStatus);
        var box = Card(card);
        box.Margin = new Thickness(0, 2, 0, 6);
        _impWriteHost.Children.Add(box);
    }

    void DoWriteSelected()
    {
        _impWriteStatus.Foreground = BadBrush;
        if (!_canWrite) { _impWriteStatus.Text = "当前账号为只读（科任老师），不能写入本机成绩册。"; return; }
        if (_impSnap == null) { _impWriteStatus.Text = "请先检查并载入离线包。"; return; }
        var idx = _impExamChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Index).ToList();
        if (idx.Count == 0) { _impWriteStatus.Text = "请至少勾选一场要写入的考试。"; return; }
        var lines = idx.Select(i =>
        {
            var e = _impSnap.Exams[i];
            return $"· {e.Title}{(string.IsNullOrWhiteSpace(e.Date) ? "" : "（" + e.Date + "）")}";
        }).ToList();
        var confirm = MessageBox.Show(this,
            $"将把以下 {idx.Count} 场考试写入本机成绩册：\n" + string.Join("\n", lines)
            + "\n\n同名考试按「合并补缺」处理：保留本机已有分数，只补本机缺的学生 / 成绩；本机没有的考试将新建。\n是否继续？",
            "写入本机成绩册", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            _impWriteStatus.Foreground = Muted;
            _impWriteStatus.Text = "已取消写入，本机成绩未改动。";
            return;
        }
        var r = GradeSnapshotImporter.Import(_book, _impSnap, idx);
        if (!r.Ok) { _impWriteStatus.Text = r.Error; return; }
        try
        {
            if (_onWritten != null) _onWritten(r.WrittenExamIds.FirstOrDefault() ?? "");
            else GradeStore.Save(_book);
        }
        catch (Exception ex)
        {
            _impWriteStatus.Foreground = BadBrush;
            _impWriteStatus.Text = "数据已写入内存，但保存 / 刷新失败：" + ex.Message;
            return;
        }
        _impWriteStatus.Foreground = OkBrush;
        var msg = r.Summary + "，已保存。";
        if (r.Warnings.Count > 0)
            msg += "\n" + string.Join("\n", r.Warnings.Take(4).Select(w => "· " + w))
                   + (r.Warnings.Count > 4 ? $"\n…等共 {r.Warnings.Count} 条提示" : "");
        _impWriteStatus.Text = msg;
    }

    class PreviewRow
    {
        public string Title { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string ClassSortKey => ScheduleCore.Grades.GradeConst.ClassSortKey(ClassKey);
        public string Subject { get; set; } = "";
        public int Count { get; set; }
        public double? Mean { get; set; }
        public string BandSource { get; set; } = "";
    }
}
