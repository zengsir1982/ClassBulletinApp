using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
using HAlign = System.Windows.HorizontalAlignment;
using VAlign = System.Windows.VerticalAlignment;
// 全局 using 同时带进了 WinForms，TextBox / CheckBox 会二义（CS0104），这里显式指到 WPF
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;

namespace ClassBulletinApp;

/// <summary>
/// r142：作息时间表编辑弹窗（从已删除的「课表基础数据维护 → 作息时间」页搬来）。
/// <para>手动录入课表左栏「作息时间」行右边的编辑图标打开它，只编辑<b>当前选中的那一份</b>，
/// 不再有左边那列模板列表 —— 换模板在下拉里换，编辑只针对手上这份，操作路径更短。</para>
/// <para>★ 两层作息的边界在这里说清楚：<br/>
/// 「保存模板」只影响手动录入用的模子（本机 schedule_templates.json，不进数据包）；<br/>
/// 「保存并设为全校作息」则额外写进 <see cref="ScheduleFile.Bell"/> —— 大屏 / 周视图 / 上下课提醒
/// 读的都是那一份，并且随数据包下发到教室机。</para>
/// </summary>
internal class PeriodTemplateDialog : Window
{
    readonly PeriodTemplate _tpl;
    readonly PeriodTemplate _working;
    readonly TextBox _tbName = new();
    readonly TextBox _tbSheet = new();
    readonly TextBlock _hint = new();
    readonly CheckBox _chkDefault = new();
    readonly bool _canManageData;
    readonly Button _bSchool;

    // ---- r281：从课表 / Excel 提取作息时间 ----
    readonly StackPanel _reviewList = new();
    readonly TextBlock _reviewSummary = new();
    readonly TextBlock _sourceInfo = new();
    readonly Button _bFill = new();
    readonly Button _bUndo = new();
    readonly List<BellPeriodVote> _votes = new();
    string? _sheetSnapshot;               // 填入前的文本框快照；null = 没有可撤销的填入
    string _sourceLabel = "";

    /// <summary>诊断用：不弹模态框、直接走「保存并设为全校作息」的同一条路径。</summary>
    internal bool DiagCanApplyToSchool => _bSchool.IsEnabled;

    internal void DiagCommitToSchool() => Commit(toSchool: true);

    /// <summary>诊断：直接喂一份内存课表走「读取来源」的同一条路径（不弹文件框、不写盘）。</summary>
    internal void DiagLoadSource(string label, ScheduleFile? sf) => LoadSource(label, sf);

    /// <summary>诊断：从 Excel 文件走真实导入路径（只读内存，不写 Store）。</summary>
    internal void DiagLoadExcel(string path) => LoadExcel(path);

    /// <summary>诊断：核对列表逐行「节次|时间|多数票|少数票」，以 ; 分隔。</summary>
    internal string DiagReviewRows => string.Join(";", _votes.Select(v =>
        $"{v.Index}|{v.TimeRange}|{v.Votes}|{v.MinorityVotes}"));

    internal string DiagReviewText => _reviewSummary.Text;
    internal string DiagSourceInfo => _sourceInfo.Text;
    internal string DiagSheet => _tbSheet.Text ?? "";
    internal bool DiagCanFill => _bFill.IsEnabled;
    internal bool DiagCanUndo => _bUndo.IsEnabled;
    internal void DiagFill() => FillVotes();
    internal void DiagUndo() => UndoFill();

    /// <summary>true = 用户点了「保存并设为全校作息」，调用方据此提示（Bell 已在弹窗内写好）。</summary>
    public bool AppliedToSchool { get; private set; }

    /// <summary>true = 勾了「设为新录课表的默认作息」，调用方负责把同列表里其它项的 IsDefault 清掉。</summary>
    public bool MakeDefault => _chkDefault.IsChecked == true;

    public PeriodTemplateDialog(PeriodTemplate tpl, bool canManageData)
    {
        _tpl = tpl ?? throw new ArgumentNullException(nameof(tpl));
        _canManageData = canManageData;

        // 在副本上改：用户点「取消」时原对象一个字段都不该被动过
        _working = new PeriodTemplate
        {
            Name = tpl.Name, IsBuiltIn = tpl.IsBuiltIn, IsDefault = tpl.IsDefault
        };
        ScheduleSheetText.ParseScheduleSheet(ScheduleSheetText.FormatScheduleSheet(tpl), _working);

        Title = "作息时间";
        Width = 940;
        Height = 660;
        MinWidth = 820;
        MinHeight = 540;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new Grid { Margin = new Thickness(18, 16, 18, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 名称 ----
        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new TextBlock { Text = "名称", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4),
            Foreground = Res("MutedBrush", System.Windows.Media.Brushes.Gray) });
        _tbName.Text = tpl.Name;
        _tbName.FontSize = 14;
        _tbName.Padding = new Thickness(6, 5, 6, 5);
        head.Children.Add(_tbName);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // ---- 说明 ----
        var tip = new TextBlock
        {
            Text = "一行一条：节次写「第1节 08:10-08:55」，公共时间写「大课间 |09:50-10:10|」。"
                 + "公共时间不占节次序号，前后顺序就是它在课表里的位置。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 8)
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetRow(tip, 1);
        root.Children.Add(tip);

        // ---- 从课表获取时间（r281）：三个来源并列，选中只做内存提取，点「填入」才改文本框 ----
        var srcBar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        srcBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        srcBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var srcLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VAlign.Center };
        srcLeft.Children.Add(new TextBlock
        {
            Text = "从课表获取时间：", FontSize = 12.5, VerticalAlignment = VAlign.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        srcLeft.Children.Add(Small("当前课表", () => LoadSource("当前课表", Store.LoadSchedule())));
        srcLeft.Children.Add(Small("教师课表", () => LoadSource("教师课表", Store.LoadTeacherSchedule())));
        srcLeft.Children.Add(Small("选择 Excel 文件…", LoadExcelDialog));
        _sourceInfo.FontSize = 11.5;
        _sourceInfo.VerticalAlignment = VAlign.Center;
        _sourceInfo.Margin = new Thickness(10, 0, 0, 0);
        _sourceInfo.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        srcLeft.Children.Add(_sourceInfo);
        Grid.SetColumn(srcLeft, 0);
        srcBar.Children.Add(srcLeft);

        var srcRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VAlign.Center };
        _bFill.Content = "提取并填入";
        _bFill.FontSize = 12;
        _bFill.Padding = new Thickness(10, 5, 10, 5);
        _bFill.SetResourceReference(StyleProperty, "AppGhostButton");
        _bFill.IsEnabled = false;
        _bFill.Click += (_, _) => FillVotes();
        _bUndo.Content = "撤销本次填入";
        _bUndo.FontSize = 12;
        _bUndo.Padding = new Thickness(10, 5, 10, 5);
        _bUndo.Margin = new Thickness(6, 0, 0, 0);
        _bUndo.SetResourceReference(StyleProperty, "AppGhostButton");
        _bUndo.IsEnabled = false;
        _bUndo.Click += (_, _) => UndoFill();
        srcRight.Children.Add(_bFill);
        srcRight.Children.Add(_bUndo);
        Grid.SetColumn(srcRight, 1);
        srcBar.Children.Add(srcRight);
        Grid.SetRow(srcBar, 2);
        root.Children.Add(srcBar);

        // ---- 正文：左边原编辑框，右边「提取核对」列表 ----
        var main = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });

        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var acts = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        acts.Children.Add(Small("添加节次", () => InsertLine(period: true)));
        acts.Children.Add(Small("删除节次", () => DeleteLine(period: true)));
        acts.Children.Add(Small("添加公共时间", () => InsertLine(period: false)));
        acts.Children.Add(Small("删除公共时间", () => DeleteLine(period: false)));
        Grid.SetRow(acts, 0);
        left.Children.Add(acts);

        _tbSheet.Text = ScheduleSheetText.FormatScheduleSheet(tpl);
        _tbSheet.FontSize = 13.5;
        _tbSheet.AcceptsReturn = true;
        _tbSheet.TextWrapping = TextWrapping.NoWrap;
        _tbSheet.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _tbSheet.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _tbSheet.VerticalContentAlignment = VAlign.Top;
        _tbSheet.Padding = new Thickness(8);
        _tbSheet.FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI");
        var sheetBox = new Border
        {
            BorderBrush = Res("LineBrush", System.Windows.Media.Brushes.LightGray),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Child = _tbSheet
        };
        Grid.SetRow(sheetBox, 1);
        left.Children.Add(sheetBox);
        Grid.SetColumn(left, 0);
        main.Children.Add(left);

        var review = new Border
        {
            BorderBrush = Res("LineBrush", System.Windows.Media.Brushes.LightGray),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(10, 0, 0, 0)
        };
        var rp = new Grid();
        rp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rp.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rp.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var reviewHead = new TextBlock
        {
            Text = "提取核对", FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        };
        Grid.SetRow(reviewHead, 0);
        rp.Children.Add(reviewHead);

        _reviewSummary.FontSize = 11.5;
        _reviewSummary.TextWrapping = TextWrapping.Wrap;
        _reviewSummary.Margin = new Thickness(0, 0, 0, 6);
        _reviewSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetRow(_reviewSummary, 1);
        rp.Children.Add(_reviewSummary);

        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        sv.Content = _reviewList;
        Grid.SetRow(sv, 2);
        rp.Children.Add(sv);

        var reviewNote = new TextBlock
        {
            Text = "少数写法只提示、不自动覆盖；填入只替换节次行的时间，公共时间与名称保持原样。",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        };
        reviewNote.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetRow(reviewNote, 3);
        rp.Children.Add(reviewNote);

        review.Child = rp;
        Grid.SetColumn(review, 1);
        main.Children.Add(review);
        Grid.SetRow(main, 3);
        root.Children.Add(main);

        // ---- 提示 + 默认项 ----
        var foot = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        _hint.Text = "把光标放在某行开头点「添加」= 插在这一行前面；放在行尾点「添加」= 插在这一行后面。";
        _hint.FontSize = 11.5;
        _hint.TextWrapping = TextWrapping.Wrap;
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        foot.Children.Add(_hint);

        _chkDefault.Content = "设为新录课表的默认作息";
        _chkDefault.FontSize = 12.5;
        _chkDefault.IsChecked = tpl.IsDefault;
        _chkDefault.Margin = new Thickness(0, 8, 0, 0);
        foot.Children.Add(_chkDefault);
        Grid.SetRow(foot, 4);
        root.Children.Add(foot);

        // ---- 底栏 ----
        var bar = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var note = new TextBlock
        {
            Text = "「保存模板」只改这台机器的录入用作息；要让大屏 / 提醒也按它走，用右边那个按钮。",
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VAlign.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetColumn(note, 0);
        bar.Children.Add(note);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HAlign.Right };
        var bCancel = Ghost("取消");
        bCancel.IsCancel = true;
        bCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var bSave = Ghost("保存模板");
        bSave.IsDefault = true;
        bSave.Click += (_, _) => Commit(toSchool: false);

        var bSchool = new Button
        {
            Content = "保存并设为全校作息", FontSize = 13, Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(8, 0, 0, 0), MinHeight = 32,
            IsEnabled = _canManageData,
            ToolTip = _canManageData
                ? "写进当前课表的作息：大屏、周视图、上下课提醒都按它显示；教室机要等下次发布 / 同步才生效"
                : UserSession.DenyManageData
        };
        _bSchool = bSchool;
        bSchool.SetResourceReference(StyleProperty, "AppPrimaryButton");
        bSchool.Click += (_, _) => Commit(toSchool: true);

        btns.Children.Add(bCancel);
        btns.Children.Add(bSave);
        btns.Children.Add(bSchool);
        Grid.SetColumn(btns, 1);
        bar.Children.Add(btns);
        Grid.SetRow(bar, 5);
        root.Children.Add(bar);

        Content = root;

        _tbSheet.Focus();
        _tbSheet.CaretIndex = 0;
    }

    // ---------- 从课表 / Excel 提取（r281） ----------

    /// <summary>点来源按钮：只做内存提取并刷新右侧核对列表，绝不动文本框以外的磁盘数据。</summary>
    void LoadSource(string label, ScheduleFile? sf)
    {
        try
        {
            var votes = BaseDataExtractor.SuggestBellVotes(sf);
            SetVotes(label, votes, sf);
        }
        catch (Exception ex)
        {
            _votes.Clear();
            RenderVotes();
            _bFill.IsEnabled = false;
            _sourceInfo.Text = "读取失败：" + ex.Message;
        }
    }

    void LoadExcelDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要提取时间的课表 Excel",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|Excel 97-2003 (*.xls)|*.xls|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true) LoadExcel(dlg.FileName);
    }

    void LoadExcel(string path)
    {
        string file = Path.GetFileName(path);
        ScheduleFile? sf = null;
        // 按总课表先试；单个教师课表的版式不同，解析不到课节时再按教师课表读一次
        try { sf = ScheduleImporter.Import(path); } catch { }
        bool teacher = sf == null || TotalLessons(sf) == 0;
        if (teacher)
            try { sf = ScheduleImporter.ImportTeacherSchedule(path); } catch { }
        if (sf == null)
        {
            _votes.Clear();
            RenderVotes();
            _bFill.IsEnabled = false;
            _sourceInfo.Text = "读取失败：这个文件解析不出课表";
            return;
        }
        LoadSource((teacher ? "Excel（教师）：" : "Excel：") + file, sf);
    }

    void SetVotes(string label, List<BellPeriodVote> votes, ScheduleFile? sf)
    {
        _votes.Clear();
        _votes.AddRange(votes);
        _sourceLabel = label;
        int contested = _votes.Count(x => x.Contested);
        _sourceInfo.Text = $"已读取：{label}（{TotalLessons(sf)} 节课）";
        _reviewSummary.Text = _votes.Count == 0
            ? "这份课表没有可提取的节次时间"
            : $"共 {_votes.Count} 节，{contested} 节有分歧";
        _reviewSummary.Foreground = contested > 0
            ? Res("WarningBrush", System.Windows.Media.Brushes.DarkOrange)
            : Res("MutedBrush", System.Windows.Media.Brushes.Gray);
        RenderVotes();
        _bFill.IsEnabled = _votes.Count > 0;
        _hint.Text = _votes.Count == 0
            ? "这份课表没有可提取的节次时间，文本框没有改动。"
            : "右侧是按多数写法推荐的时间；点「提取并填入」只会替换节次行的时间，填入前可随时撤销。";
    }

    static int TotalLessons(ScheduleFile? sf)
    {
        if (sf?.Classes == null) return 0;
        int n = 0;
        foreach (var cs in sf.Classes)
            if (cs.Data != null)
                foreach (var day in cs.Data)
                    if (day.Value != null)
                        foreach (var slot in day.Value)
                            if (slot.Value != null) n += slot.Value.Count;
        return n;
    }

    void RenderVotes()
    {
        _reviewList.Children.Clear();
        foreach (var v in _votes)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new TextBlock
            {
                Text = v.Label + "  " + (v.TimeRange.Length > 0 ? v.TimeRange : "—"),
                FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VAlign.Center
            };
            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            var right = new TextBlock
            {
                Text = v.VoteText, FontSize = 11, Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VAlign.Center,
                Foreground = v.Contested
                    ? Res("WarningBrush", System.Windows.Media.Brushes.DarkOrange)
                    : Res("MutedBrush", System.Windows.Media.Brushes.Gray)
            };
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
            _reviewList.Children.Add(row);
        }
    }

    /// <summary>把推荐时间填进文本框：只动节次行的时间片段，公共时间行 / 名称 / 其它文字原样保留。</summary>
    void FillVotes()
    {
        if (_votes.Count == 0) return;
        string current = _tbSheet.Text ?? "";
        if (_sheetSnapshot == null) _sheetSnapshot = current;

        var byIndex = _votes.ToDictionary(v => v.Index);
        var lines = ScheduleSheetText.SplitSheetLines(current);
        int filled = 0, contested = 0;
        // 时间片段：既认真实 HH:MM-HH:MM，也认插入新行时的 HH:MM-HH:MM 占位符
        var timeRe = new Regex(@"(\d{1,2}:\d{2}\s*[-~至]\s*\d{1,2}:\d{2}|HH:MM\s*(?:[-~至]\s*HH:MM)?)");

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (line.Contains('|')) continue;                       // 公共时间行不动
            var pm = Regex.Match(line, @"第\s*(\d+)\s*节");
            if (!pm.Success || !int.TryParse(pm.Groups[1].Value, out int idx)) continue;
            if (!byIndex.TryGetValue(idx, out var v) || v.TimeRange.Length == 0) continue;

            string rest = line.Substring(pm.Length);
            var tm = timeRe.Match(rest);
            lines[i] = tm.Success
                ? line.Substring(0, pm.Length) + rest.Substring(0, tm.Index) + v.TimeRange + rest.Substring(tm.Index + tm.Length)
                : line.TrimEnd() + " " + v.TimeRange;
            filled++;
            if (v.Contested) contested++;
        }

        _tbSheet.Text = string.Join("\n", lines);
        _bUndo.IsEnabled = true;
        _hint.Text = $"已从「{_sourceLabel}」填入 {filled} 节时间"
                      + (contested > 0 ? $"（其中 {contested} 节有少数写法，请核对右侧）" : "")
                      + "；只改了文本框，点「撤销本次填入」可回到填入前。";
    }

    void UndoFill()
    {
        if (_sheetSnapshot == null) return;
        _tbSheet.Text = _sheetSnapshot;
        _sheetSnapshot = null;
        _bUndo.IsEnabled = false;
        _hint.Text = "已撤销本次填入，文本框回到填入前的内容。";
    }

    /// <summary>
    /// r281 诊断探针：多数值填入 / 并列稳定 / 占位符过滤 / 空课表 / Excel 只读 / 撤销。
    /// <para>全程内存 + 临时 xlsx，不 Show、不写 Store；RESULT=OK 表示通过。</para>
    /// </summary>
    internal static string DiagBellExtractProbe()
    {
        var sb = new System.Text.StringBuilder();
        void Say(string key, string val) => sb.AppendLine(key + "=" + val);
        void Need(bool ok, string why)
        {
            if (!ok) throw new Exception(why + " :: " + sb.ToString().Replace("\n", " "));
        }

        static ScheduleFile MakeSf(int classes, int days, int periods, Func<int, int, int, string> pick)
        {
            var sf = new ScheduleFile();
            for (int c = 0; c < classes; c++)
            {
                var cs = new ClassSchedule { ClassName = "八（" + (c + 1) + "）班" };
                for (int d = 0; d < days; d++)
                {
                    var daySlots = new Dictionary<int, List<Lesson>>();
                    for (int p = 1; p <= periods; p++)
                        daySlots[p] = new List<Lesson> { new Lesson { Subject = "语文", TimeRange = pick(c, d, p) } };
                    cs.Data[d] = daySlots;
                }
                sf.Classes.Add(cs);
            }
            return sf;
        }

        string sheet = "第1节 07:50-08:30\n大课间 |09:50-10:10|\n第2节 HH:MM-HH:MM\n第3节 10:00-10:40";
        var tpl = new PeriodTemplate { Name = "探针" };
        ScheduleSheetText.ParseScheduleSheet(sheet, tpl);
        var dlg = new PeriodTemplateDialog(tpl, canManageData: true);

        // ① 多数填入：第1节 2:1 分歧；第2节占位符被过滤；第3节全占位符不出结果
        var sf1 = MakeSf(3, 1, 3, (c, d, p) =>
            p == 1 ? (c < 2 ? "08:00-08:40" : "08:00-08:45") :
            p == 2 ? (c == 0 ? "HH:MM-HH:MM" : "09:10-09:50") : "HH:MM-HH:MM");
        dlg.DiagLoadSource("探针课表", sf1);
        Say("voteRows", dlg.DiagReviewRows);
        Need(dlg.DiagReviewRows.Contains("1|08:00-08:40|2|1"), "多数票 / 少数票不对");
        Need(dlg.DiagReviewRows.Contains("2|09:10-09:50|2|0"), "HH:MM 占位符没被过滤");
        Need(!dlg.DiagReviewRows.Contains("|3|"), "全占位符的节次不该出结果");
        Need(dlg.DiagReviewText.Contains("1 节有分歧"), "分歧节数不对：" + dlg.DiagReviewText);
        Need(dlg.DiagSourceInfo.Contains("探针课表"), "来源文案不对");
        Need(!dlg.AppliedToSchool, "提取阶段不该写盘");
        dlg.DiagFill();
        string filled = dlg.DiagSheet;
        Say("filled", filled.Replace("\n", "/"));
        Need(filled.Contains("第1节 08:00-08:40") && filled.Contains("第2节 09:10-09:50"), "填入没生效");
        Need(filled.Contains("大课间 |09:50-10:10|") && filled.Contains("第3节 10:00-10:40"), "公共时间 / 其它节次被改坏了");
        Need(dlg.DiagCanUndo, "撤销按钮没亮");
        dlg.DiagUndo();
        Need(dlg.DiagSheet == sheet, "撤销没回到填入前");

        // ② 并列取字典序较小者，重复提取结果一致
        var sf2 = MakeSf(2, 1, 1, (c, d, p) => c == 0 ? "08:00-08:40" : "07:00-07:40");
        dlg.DiagLoadSource("并列", sf2);
        string tie = dlg.DiagReviewRows;
        Say("tie", tie);
        Need(tie == "1|07:00-07:40|1|1", "并列口径不对");
        dlg.DiagLoadSource("并列", sf2);
        Need(dlg.DiagReviewRows == tie, "并列结果不稳定");

        // ③ 空课表：不覆盖文本框、填入按钮保持禁用
        dlg.DiagLoadSource("空课表", new ScheduleFile());
        Say("empty", dlg.DiagReviewRows + "/" + dlg.DiagCanFill);
        Need(dlg.DiagReviewRows.Length == 0 && !dlg.DiagCanFill && dlg.DiagSheet == sheet,
            "空课表不该覆盖文本框");

        // ④ Excel 来源只读：只解析内存、不写 schedule.json、不改文本框
        string dataDir = Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "";
        string dir = string.IsNullOrWhiteSpace(dataDir) ? Path.GetTempPath() : dataDir;
        string xlsx = Path.Combine(dir, "cb_r281_probe_" + Guid.NewGuid().ToString("N") + ".xlsx");
        string sched = Path.Combine(dir, "schedule.json");
        string before = File.Exists(sched) ? File.ReadAllText(sched) : "<none>";
        try
        {
            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("七年级总课表");
                ws.Cell(2, 1).Value = "班名";
                ws.Cell(2, 2).Value = "星期一(1)";
                ws.Cell(2, 4).Value = "星期一(2)";
                ws.Cell(3, 2).Value = "第1节 08:00-08:40";
                ws.Cell(3, 4).Value = "第1节 08:00-08:40";
                ws.Cell(4, 1).Value = "八（1）班";
                ws.Cell(4, 2).Value = "语文｜张老师";
                ws.Cell(4, 4).Value = "数学｜李老师";
                wb.SaveAs(xlsx);
            }
            dlg.DiagLoadExcel(xlsx);
            Say("excelRows", dlg.DiagReviewRows);
            Need(dlg.DiagReviewRows.Contains("1|08:00-08:40|"), "Excel 来源没提取到时间");
            string after = File.Exists(sched) ? File.ReadAllText(sched) : "<none>";
            Need(after == before, "读取 Excel 写穿了 schedule.json");
            Need(dlg.DiagSheet == sheet, "读取 Excel 就改了文本框");
        }
        finally
        {
            try { File.Delete(xlsx); } catch { }
        }

        sb.AppendLine("RESULT=OK");
        return sb.ToString();
    }

    // ---------- 保存 ----------

    void Commit(bool toSchool)
    {
        string name = (_tbName.Text ?? "").Trim();
        if (name.Length == 0)
        {
            _hint.Text = "名称不能为空。";
            _tbName.Focus();
            return;
        }

        var parsed = new PeriodTemplate();
        ScheduleSheetText.ParseScheduleSheet(_tbSheet.Text, parsed);
        if (parsed.Periods.Count == 0)
        {
            _hint.Text = "至少要有一个节次（形如「第1节 08:10-08:55」）。";
            _tbSheet.Focus();
            return;
        }
        var filled = parsed.Periods.Where(x => !string.IsNullOrWhiteSpace(x.TimeRange)
                                               && !x.TimeRange.Contains("HH:MM")).ToList();
        if (toSchool && filled.Count == 0)
        {
            _hint.Text = "还没填任何节次时间（HH:MM-HH:MM 是占位符），不能设为全校作息。";
            _tbSheet.Focus();
            return;
        }

        // 回写原对象：手录窗口下拉里就是同一个实例，改完立刻看到新名字 / 新节次
        _tpl.Name = name;
        _tpl.Periods = parsed.Periods;
        _tpl.FixedSlots = parsed.FixedSlots;

        if (toSchool) WriteBell(_tpl, filled);
        AppliedToSchool = toSchool;
        // 诊断会在没 Show 过的实例上直接调，这时设 DialogResult 会抛；真实路径 IsLoaded 必为 true
        if (IsLoaded) DialogResult = true;
        Close();
    }

    /// <summary>
    /// 写进当前课表的 Bell。只改磁盘上的 Bell 这一块，不动课表本身；
    /// 写完要抛 <see cref="AppEvents.RaiseScheduleChanged"/>，否则大屏会停在旧时间上（r135 的坑）。
    /// </summary>
    void WriteBell(PeriodTemplate p, List<PeriodTime> filled)
    {
        var bell = new BellSchedule
        {
            Name = p.Name,
            UpdatedAt = DateTime.Now,
            UpdatedFrom = UserSession.Current?.Username ?? Environment.MachineName,
            Periods = filled.Select(x => new PeriodTime { Index = x.Index, TimeRange = x.TimeRange }).ToList(),
            FixedSlots = p.FixedSlots.Select(x => new FixedSlot
            {
                Name = x.Name, AfterPeriod = x.AfterPeriod, TimeRange = x.TimeRange
            }).ToList()
        };
        try
        {
            var disk = Store.LoadSchedule() ?? new ScheduleFile();
            disk.Bell = bell;
            Store.SaveSchedule(disk);
            AppEvents.RaiseScheduleChanged();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("作息没能写进课表：" + ex.Message, "写入失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- 行编辑（光标位置规则沿用 r135） ----------

    int CaretLineIndex(out bool atStart)
    {
        string text = _tbSheet.Text ?? "";
        int caret = Math.Min(Math.Max(0, _tbSheet.CaretIndex), text.Length);
        int line = 0, lineStart = 0;
        for (int i = 0; i < caret; i++) if (text[i] == '\n') { line++; lineStart = i + 1; }
        atStart = caret - lineStart <= 0;
        return line;
    }

    void InsertLine(bool period)
    {
        var lines = ScheduleSheetText.SplitSheetLines(_tbSheet.Text);
        int line = CaretLineIndex(out bool atStart);
        int at = lines.Count == 0 ? 0 : Math.Min(lines.Count, Math.Max(0, atStart ? line : line + 1));
        lines.Insert(at, period
            ? "第1节 " + ScheduleSheetText.TimePh
            : "大课间 |" + ScheduleSheetText.TimePh + "|");
        if (period) ScheduleSheetText.RenumberPeriodLines(lines);
        ApplyLines(lines, at, selectTime: true);
        _hint.Text = period
            ? "已插入一个节次（序号自动重排），时间已选中，直接输入即可。"
            : "已插入一条公共时间，时间已选中，直接输入即可；名称可改成 眼保健操 / 午休 / 升旗 等。";
    }

    void DeleteLine(bool period)
    {
        var lines = ScheduleSheetText.SplitSheetLines(_tbSheet.Text);
        if (lines.Count == 0) return;
        int line = CaretLineIndex(out _);
        if (line < 0 || line >= lines.Count) return;

        bool isPublic = lines[line].Contains('|');
        if (isPublic == period)
        {
            _hint.Text = period
                ? "光标所在行是公共时间，要删它请点「删除公共时间」。"
                : "光标所在行是节次，要删它请点「删除节次」。";
            return;
        }
        if (period && lines.Count(l => l.Trim().Length > 0 && !l.Contains('|')) <= 1)
        {
            _hint.Text = "至少要保留一个节次。";
            return;
        }

        string what = lines[line].Trim();
        lines.RemoveAt(line);
        if (period) ScheduleSheetText.RenumberPeriodLines(lines);
        ApplyLines(lines, Math.Min(line, Math.Max(0, lines.Count - 1)), selectTime: false);
        _hint.Text = "已删除：" + what;
    }

    void ApplyLines(List<string> lines, int caretLine, bool selectTime)
    {
        string text = string.Join("\n", lines);
        _tbSheet.Text = text;
        int start = 0;
        for (int i = 0; i < caretLine && i < lines.Count; i++) start += lines[i].Length + 1;
        _tbSheet.Focus();
        int ti = caretLine >= 0 && caretLine < lines.Count
            ? lines[caretLine].IndexOf(ScheduleSheetText.TimePh, StringComparison.Ordinal) : -1;
        if (selectTime && ti >= 0)
        {
            _tbSheet.SelectionStart = start + ti;
            _tbSheet.SelectionLength = ScheduleSheetText.TimePh.Length;
        }
        else
        {
            _tbSheet.SelectionStart = Math.Min(_tbSheet.Text.Length, start);
            _tbSheet.SelectionLength = 0;
        }
    }

    static Button Small(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text, FontSize = 12, Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 6, 0)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    static Button Ghost(string text)
    {
        var b = new Button
        {
            Content = text, FontSize = 13, Padding = new Thickness(14, 7, 14, 7),
            MinHeight = 32, Margin = new Thickness(0, 0, 8, 0)
        };
        b.SetResourceReference(StyleProperty, "AppGhostButton");
        return b;
    }

    internal static System.Windows.Media.Brush Res(string key, System.Windows.Media.Brush fallback)
        => System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush ?? fallback;
}

/// <summary>
/// r142：常用科目库编辑弹窗（从已删除的基础数据维护「科目」页搬来）。
/// <para>一行一科：<c>科目</c> 或 <c>科目|教师|地点</c>，教师与地点可留空。
/// 改完只影响「从科目库导入」时带出来的候选，不动任何已保存的课表。</para>
/// </summary>
internal class SubjectLibraryDialog : Window
{
    readonly SubjectLibrary _lib;
    readonly TextBox _tbName = new();
    readonly TextBox _tbBody = new();
    readonly TextBlock _hint = new();
    readonly CheckBox _chkDefault = new();

    public bool MakeDefault => _chkDefault.IsChecked == true;

    public SubjectLibraryDialog(SubjectLibrary lib)
    {
        _lib = lib ?? throw new ArgumentNullException(nameof(lib));

        Title = "常用科目库";
        Width = 520;
        Height = 580;
        MinWidth = 420;
        MinHeight = 420;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new Grid { Margin = new Thickness(18, 16, 18, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new TextBlock
        {
            Text = "名称", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4),
            Foreground = PeriodTemplateDialog.Res("MutedBrush", System.Windows.Media.Brushes.Gray)
        });
        _tbName.Text = lib.Name;
        _tbName.FontSize = 14;
        _tbName.Padding = new Thickness(6, 5, 6, 5);
        head.Children.Add(_tbName);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var tip = new TextBlock
        {
            Text = "一行一科：只写科目名即可；想连教师 / 地点一起带出来，写成「语文|张老师|601」。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 8)
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetRow(tip, 1);
        root.Children.Add(tip);

        _tbBody.Text = string.Join("\n", lib.Items.Select(i =>
            string.IsNullOrWhiteSpace(i.Teacher) && string.IsNullOrWhiteSpace(i.Location)
                ? i.Subject
                : i.Subject + "|" + i.Teacher + "|" + i.Location));
        _tbBody.FontSize = 13.5;
        _tbBody.AcceptsReturn = true;
        _tbBody.TextWrapping = TextWrapping.Wrap;
        _tbBody.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _tbBody.VerticalContentAlignment = VAlign.Top;
        _tbBody.Padding = new Thickness(8);
        var box = new Border
        {
            BorderBrush = PeriodTemplateDialog.Res("LineBrush", System.Windows.Media.Brushes.LightGray),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Child = _tbBody, Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(box, 2);
        root.Children.Add(box);

        var foot = new StackPanel();
        _hint.Text = "改完点「保存」立即生效；「从科目库导入」会按这份清单带出任课安排。";
        _hint.FontSize = 11.5;
        _hint.TextWrapping = TextWrapping.Wrap;
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        foot.Children.Add(_hint);
        _chkDefault.Content = "设为默认科目库";
        _chkDefault.FontSize = 12.5;
        _chkDefault.IsChecked = lib.IsDefault;
        _chkDefault.Margin = new Thickness(0, 8, 0, 0);
        foot.Children.Add(_chkDefault);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HAlign.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var bCancel = new Button { Content = "取消", FontSize = 13, Padding = new Thickness(14, 7, 14, 7), MinHeight = 32, IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        bCancel.SetResourceReference(StyleProperty, "AppGhostButton");
        bCancel.Click += (_, _) => { DialogResult = false; Close(); };

        var bSave = new Button { Content = "保存", FontSize = 13, Padding = new Thickness(16, 7, 16, 7), MinHeight = 32, IsDefault = true };
        bSave.SetResourceReference(StyleProperty, "AppPrimaryButton");
        bSave.Click += (_, _) => Commit();

        row.Children.Add(bCancel);
        row.Children.Add(bSave);
        Grid.SetRow(row, 4);
        root.Children.Add(row);

        Content = root;
        _tbBody.Focus();
    }

    void Commit()
    {
        string name = (_tbName.Text ?? "").Trim();
        if (name.Length == 0)
        {
            _hint.Text = "名称不能为空。";
            _tbName.Focus();
            return;
        }
        var items = ParseBody(_tbBody.Text);
        if (items.Count == 0)
        {
            _hint.Text = "至少填一个科目。";
            _tbBody.Focus();
            return;
        }
        _lib.Name = name;
        _lib.Items = items;
        if (IsLoaded) DialogResult = true;
        Close();
    }

    /// <summary>一行一科：<c>科目</c> / <c>科目|教师</c> / <c>科目|教师|地点</c>。</summary>
    internal static List<SubjectItem> ParseBody(string? text)
    {
        var list = new List<SubjectItem>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('|');
            string subject = parts[0].Trim();
            if (subject.Length == 0) continue;
            list.Add(new SubjectItem
            {
                Subject = subject,
                Teacher = parts.Length > 1 ? parts[1].Trim() : "",
                Location = parts.Length > 2 ? parts[2].Trim() : ""
            });
        }
        return list;
    }
}
