using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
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
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextWrapping = System.Windows.TextWrapping;
using Point = System.Windows.Point;

namespace ClassBulletinApp;

public partial class SeatPage
{
    int _expandedCard = -1;
    int _batchRandom;                          // 本批随机抽取人数（手选追加不改它）
    // r329：批量点评勾选（随机抽中本批默认全选；取消勾选 = 统一评价时不给 TA 加分）
    readonly HashSet<string> _batchChecked = new(StringComparer.Ordinal);

    // =====================================================================
    // 右面板分发：点评页（300px 点评面板） / 座位编辑（214px 托盘）
    // =====================================================================
    bool _reviewDrawerOpen;   // 窄屏时点评面板折叠为抽屉，点页头「点评面板」展开
    bool _reviewPanelFolded;
    double _appliedReviewWidth = -1;

    /// <summary>页面宽度变化：点评面板按档位 300→270→240→折叠，抽屉展开时不反复重建；底坞跨折叠阈值时重排一次。</summary>
    void OnPageSizeChanged()
    {
        if (_rendering) return;
        if (DockIsCompact() != _dockCompactApplied)
        {
            RenderAll();
            return;
        }
        if (_mode != "review") return;
        double w = ReviewPanelWidth();
        if (w > 0) _reviewDrawerOpen = false;
        if (Math.Abs(w - _appliedReviewWidth) < 0.5) return;
        _appliedReviewWidth = w;
        RenderRightPanel();
    }

    /// <summary>点评面板宽度随页面宽度让位：≥1180→300，≥1060→270，其余 240；再窄（&lt;880）折叠为抽屉。</summary>
    double ReviewPanelWidth()
    {
        double w = ActualWidth > 10 ? ActualWidth : 1100;
        if (w >= 1180) return 300;
        if (w >= 1060) return 270;
        if (w >= 880) return 240;
        return 0;
    }

    void RenderRightPanel()
    {
        bool show = _mode == "review" || (_mode == "seat" && _editMode);
        if (!show)
        {
            _rightPanel.Visibility = Visibility.Collapsed;
            _rightPanel.Child = null;
            _rightPanel.Width = double.NaN;
            _reviewPanelFolded = false;
            return;
        }
        if (_mode == "review")
        {
            double w = ReviewPanelWidth();
            _appliedReviewWidth = w;
            _reviewPanelFolded = w <= 0 && !_reviewDrawerOpen;
            if (_reviewPanelFolded)
            {
                _rightPanel.Visibility = Visibility.Collapsed;
                _rightPanel.Child = null;
                return;
            }
            _rightPanel.Visibility = Visibility.Visible;
            _rightPanel.Width = w <= 0 ? 260 : w;
            _rightPanel.Child = BuildReviewPanel();
        }
        else
        {
            _reviewPanelFolded = false;
            _rightPanel.Visibility = Visibility.Visible;
            _rightPanel.Width = 214;
            _rightPanel.Child = BuildEditTray();
        }
    }

    /// <summary>记录人胶囊（考勤 / 点评页右上，点击切换本节记录人）。</summary>
    UIElement RecorderChip()
    {
        string name = _recorder.Display;
        string initial = string.IsNullOrWhiteSpace(name) || name == "未指定" ? "师" : name.Substring(0, 1);
        string src = _recorder.Source switch
        {
            "manual" => "手动指定",
            "duty" => "值日",
            "public" => "公共账号",
            _ => "课表自动"
        };
        string sub = string.IsNullOrWhiteSpace(_recorder.Subject) ? src : $"{_recorder.Subject} · {src}";

        var g = new Grid { Margin = new Thickness(6, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var av = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = SeatUi.PrimarySoft,
            Child = SeatUi.Lbl(initial, 11, true, SeatUi.PrimaryDark, TextAlignment.Center)
        };
        Grid.SetColumn(av, 0);
        g.Children.Add(av);
        var tp = new StackPanel { Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        tp.Children.Add(SeatUi.Lbl($"记录人：{name}", 11.5, true, SeatUi.Ink));
        tp.Children.Add(SeatUi.Lbl(sub, 10, false, SeatUi.Muted));
        Grid.SetColumn(tp, 1);
        g.Children.Add(tp);
        var caret = SeatUi.Lbl("▾", 11, false, SeatUi.Hint, margin: new Thickness(4, 0, 0, 0));
        Grid.SetColumn(caret, 2);
        g.Children.Add(caret);

        var b = new Button
        {
            Content = g, Height = 30, Padding = new Thickness(0), Cursor = Cursors.Hand,
            Background = SeatUi.Paper, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            Style = SeatUi.FlatBtnStyle(10), FocusVisualStyle = null,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"本节记录人：{_recorder.Display}（{_recorder.Detail}）\n点击可切换 / 恢复按课表自动（仅当前节次）"
        };
        b.Click += (_, _) => ChangeRecorder();
        return b;
    }

    // =====================================================================
    // 点评面板（点评卡片 / 小组得分）
    // =====================================================================
    Border ReviewPanelFrame(UIElement child) => new()
    {
        Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(13, 12, 13, 10), Child = child
    };

    /// <summary>r348：当前生效的评价方案（标签权重）。</summary>
    ReviewScheme CurReviewScheme => SeatService.ActiveReviewScheme(_settings);

    /// <summary>r348：得分口径说明（按当前评价方案：标签权重优先，未选标签回退默认分）。</summary>
    string ScoreRuleText(string tail)
    {
        var sch = CurReviewScheme;
        int n = (sch.PraiseTagWeights?.Count ?? 0) + (sch.RemindTagWeights?.Count ?? 0);
        string tagPart = n > 0 ? $"按标签权重计分（{n} 个标签已设权重）" : "按默认分计分";
        return $"得分口径：评价方案「{sch.Name}」· {tagPart} · 未选标签 表扬 +{sch.PraiseWeight} / 提醒 {sch.RemindWeight}（选标签按权重 × 倍数 1~10）· {tail}";
    }

    /// <summary>r348：本次点评最终计入分值 = |标签权重（或默认）| × 倍数。</summary>
    int ReviewTotalPoints(string kind, string tag, int mult)
        => Math.Abs(SeatService.ReviewWeight(_settings, kind, tag)) * Math.Clamp(mult, 1, 10);

    /// <summary>r348：点评面板顶部的评价方案切换条（下拉切换 + 设置入口）。</summary>
    UIElement BuildReviewSchemeBar()
    {
        var schemes = _settings.ReviewSchemes;
        if (schemes == null || schemes.Count == 0) SeatService.EnsureActiveReviewScheme(_settings);
        schemes = _settings.ReviewSchemes;
        var bar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lab = SeatUi.Lbl("评价方案", 10.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 6, 0));
        lab.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(lab, 0);
        bar.Children.Add(lab);
        var cmb = new ComboBox
        {
            ItemsSource = schemes.Select(s => s.Name).ToList(),
            SelectedIndex = Math.Max(0, schemes.FindIndex(s => s.Id == _settings.ActiveReviewSchemeId)),
            Height = 26, FontSize = 11.5, VerticalContentAlignment = VerticalAlignment.Center,
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ToolTip = "切换评价方案：标签、标签权重与默认分随方案生效（历史得分按当前方案计分）"
        };
        cmb.SelectionChanged += (_, _) =>
        {
            if (cmb.SelectedIndex < 0 || cmb.SelectedIndex >= _settings.ReviewSchemes.Count) return;
            var pick = _settings.ReviewSchemes[cmb.SelectedIndex];
            if (pick == null || string.Equals(pick.Id, _settings.ActiveReviewSchemeId, StringComparison.Ordinal)) return;
            _settings.ActiveReviewSchemeId = pick.Id;
            SeatService.EnsureActiveReviewScheme(_settings);
            if (!(CurReviewScheme.PraiseTags.Contains(_reviewTag) || CurReviewScheme.RemindTags.Contains(_reviewTag))) _reviewTag = "";
            Save("切换评价方案：" + pick.Name);
            RenderAll();
        };
        Grid.SetColumn(cmb, 1);
        bar.Children.Add(cmb);
        var bSet = SeatUi.BtnKind("设置", 24, "link", 4, 4, 11);
        bSet.VerticalAlignment = VerticalAlignment.Center;
        bSet.ToolTip = "评价方案与标签权重设置";
        bSet.Click += (_, _) => { if (AskReviewSettings()) RenderAll(); };
        Grid.SetColumn(bSet, 2);
        bar.Children.Add(bSet);
        return bar;
    }

    UIElement BuildReviewPanel()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // tabs 分段
        var tabs = new Border { Background = SeatUi.Seg, CornerRadius = new CornerRadius(8), Padding = new Thickness(3), Margin = new Thickness(0, 0, 0, 8) };
        var tg = new Grid();
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button TabBtn(string text, bool on, string key)
        {
            var b = new Button
            {
                Content = text, Height = 25, FontSize = 12, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6),
                FocusVisualStyle = null, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (on)
            {
                b.Background = SeatUi.Paper; b.Foreground = SeatUi.Ink; b.FontWeight = FontWeights.SemiBold;
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x10, 0x10, 0x18, 0x28));
            }
            else
            {
                b.Background = Brushes.Transparent; b.Foreground = SeatUi.Muted;
                b.BorderBrush = Brushes.Transparent;
            }
            b.Click += (_, _) =>
            {
                if (_reviewTab == key) return;
                _reviewTab = key;
                _expandedCard = -1;
                RenderAll();
            };
            return b;
        }
        var t1 = TabBtn("点评卡片", _reviewTab == "cards", "cards");
        t1.Margin = new Thickness(0, 0, 2, 0);
        var t2 = TabBtn("小组得分", _reviewTab == "scores", "scores");
        t2.Margin = new Thickness(0, 0, 2, 0);
        var t3 = TabBtn("个人榜", _reviewTab == "students", "students");
        Grid.SetColumn(t1, 0); Grid.SetColumn(t2, 1); Grid.SetColumn(t3, 2);
        tg.Children.Add(t1); tg.Children.Add(t2); tg.Children.Add(t3);
        tabs.Child = tg;
        Grid.SetRow(tabs, 0);
        root.Children.Add(tabs);

        var schemeBar = BuildReviewSchemeBar();
        Grid.SetRow(schemeBar, 1);
        root.Children.Add(schemeBar);

        var body = new StackPanel();
        body.Children.Add(_reviewTab == "scores" ? BuildGroupScores()
            : _reviewTab == "students" ? BuildStudentScores()
            : BuildReviewCards());
        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body, Margin = new Thickness(0, 0, -4, 0)
        };
        Grid.SetRow(sv, 2);
        root.Children.Add(sv);

        string footText = _reviewTab == "scores"
            ? $"未分组 {_roster.ActiveStudents.Count(s => SeatService.MemberGroupOf(_groups, s.StudentId) == null)} 人（不计入小组排名）· 统计只按分组方案"
            : _reviewTab == "students"
                ? "个人榜含未分组学生 · 同分并列名次 · 撤销的点评不计入"
                : "随机抽人按「本轮不重复」；手选学生不计入本轮已抽。";
        var foot = SeatUi.Lbl(footText, 10.5, false, SeatUi.Hint, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 0));
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        return ReviewPanelFrame(root);
    }

    static Border OrderCircle(int n, bool mini) => mini
        ? new Border
        {
            Width = 17, Height = 17, CornerRadius = new CornerRadius(9), Background = SeatUi.PrimarySoft,
            BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            Child = SeatUi.Lbl(n.ToString(), 9.5, true, SeatUi.PrimaryDark, TextAlignment.Center), VerticalAlignment = VerticalAlignment.Center
        }
        : new Border
        {
            Width = 19, Height = 19, CornerRadius = new CornerRadius(10), Background = SeatUi.Primary,
            Child = SeatUi.Lbl(n.ToString(), 10, true, Brushes.White, TextAlignment.Center), VerticalAlignment = VerticalAlignment.Center
        };

    static Border PlanTag(string text, Brush fg, Brush bg, Brush edge, double fontSize = 10)
        => new()
        {
            Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = fontSize, Foreground = fg, FontFamily = new FontFamily("Microsoft YaHei UI") }
        };

    string StudentSeatMeta(string sid)
    {
        var cell = SeatService.CellOfStudent(_seating, sid);
        if (cell == null) return "未排座";
        var pg = SeatService.PositionGroupOf(_seating, cell.Index);
        string no = cell.Row >= 0 ? SeatNo2(cell).TrimStart('0') : SeatNoText(cell);
        return cell.Row >= 0
            ? $"座号 {no} · {(pg != null ? pg.Name : "未分组")} · 第 {cell.Row + 1} 排"
            : $"座号 {no} · 附加座";
    }

    UIElement BuildReviewCards()
    {
        var host = new StackPanel();
        if (_batch.Count == 0)
        {
            host.Children.Add(SeatUi.Lbl("本批还没有学生：点上方「随机抽人」，或直接在座位表点选已排座学生。",
                11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
            return host;
        }

        int rand = Math.Min(_batchRandom, _batch.Count);
        int hand = _batch.Count - rand;
        string mix = rand > 0 && hand > 0 ? $"随机 {rand} + 手选 {hand}" : rand > 0 ? $"随机 {rand}" : $"手选 {hand}";
        var sum = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        sum.Children.Add(SeatUi.Lbl($"本批 {_batch.Count} 人", 13, true, SeatUi.PrimaryDark));
        sum.Children.Add(SeatUi.Lbl("  " + mix + " · 点其他座位可继续加入", 10.5, false, SeatUi.Hint));
        host.Children.Add(sum);

        // r329：随机抽中多人后统一评价（勾选的人一起记分；取消勾选 = 本次不加分）
        host.Children.Add(BuildBatchReviewCard());

        for (int i = 0; i < _batch.Count; i++)
        {
            string sid = _batch[i];
            var st = _roster.Find(sid);
            string nm = SeatService.DisplayName(_roster, sid);
            var existing = _reviews.Events.Where(e => !e.Revoked && e.StudentId == sid).ToList();

            if (i == _expandedCard)
                host.Children.Add(BuildExpandedCard(i, sid, nm, existing));
            else
                host.Children.Add(BuildCollapsedCard(i, sid, nm));
        }
        return host;
    }

    void ResetBatchCheckedToAll()
    {
        _batchChecked.Clear();
        foreach (var sid in _batch) _batchChecked.Add(sid);
    }

    List<string> BatchCheckedStudents() => _batch.Where(sid => _batchChecked.Contains(sid)).ToList();

    /// <summary>r329：统一评价——给本批「已勾选」的学生各记一条（同标签 / 同补充 / 同分值 / 同批次号）；返回写入人数。</summary>
    int ApplyBatchReview(string kind, int points, string tag, string text)
    {
        if (_session == null) return 0;
        var sids = BatchCheckedStudents();
        if (sids.Count == 0) return 0;
        foreach (var sid in sids)
            SeatService.AddReview(_reviews, _session, sid, kind, tag, text, _recorder, _batchId, _batchSource, points);
        _reviewDraft = "";
        _reviewTag = "";
        _reviewPoints = 1;
        string kindName = kind == "praise" ? "表扬" : "提醒";
        int done = sids.Count;
        // r343：点评完成后自动取消选中（本批清空：不保留蓝色高亮与「本批 N 人」）
        _batch.Clear();
        _batchChecked.Clear();
        _batchRandom = 0;
        _batchId = null;
        _batchSource = "manual";
        _expandedCard = -1;
        int total = ReviewTotalPoints(kind, tag, points);
        Save($"统一点评 {done} 人 · {kindName} {(kind == "praise" ? "+" : "-")}{total} 分（{points} 倍）");
        RenderAll();
        return done;
    }

    CheckBox BatchCheckBox(string sid)
    {
        var cb = new CheckBox
        {
            IsChecked = _batchChecked.Contains(sid), VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 5, 0), FocusVisualStyle = null,
            ToolTip = "勾选 = 统一评价时给 TA 记分；取消勾选 = 本次不加分"
        };
        cb.Click += (_, e) =>
        {
            bool on = cb.IsChecked == true;
            if (on) _batchChecked.Add(sid); else _batchChecked.Remove(sid);
            e.Handled = true;
            RenderAll();
        };
        return cb;
    }

    /// <summary>本批的统一评价卡：勾选的人共用一套 表扬/提醒 + 标签 + 补充 + 分值，一次写入。</summary>
    Border BuildBatchReviewCard()
    {
        var cp = new StackPanel();
        var selected = BatchCheckedStudents();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hl = new StackPanel();
        hl.Children.Add(SeatUi.Lbl("统一评价（勾选的人一起记）", 13.5, true, SeatUi.Ink));
        hl.Children.Add(SeatUi.Lbl("默认全选；谁没答对先在下面取消勾选，再一次记给已选全部", 10.5, false, SeatUi.Muted,
            wrap: TextWrapping.Wrap, margin: new Thickness(0, 2, 0, 0)));
        Grid.SetColumn(hl, 0);
        head.Children.Add(hl);
        var cnt = PlanTag($"已选 {selected.Count} / {_batch.Count} 人", SeatUi.PrimaryDark, SeatUi.PrimarySoft, SeatUi.PrimaryBorder);
        cnt.VerticalAlignment = VerticalAlignment.Top;
        cnt.Margin = new Thickness(6, 1, 0, 0);
        Grid.SetColumn(cnt, 1);
        head.Children.Add(cnt);
        cp.Children.Add(head);

        if (_batch.Count > 1)
        {
            var quick = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
            var bAll = SeatUi.BtnKind("全选", 24, "link", 2, 6, 11.5);
            bAll.Click += (_, _) => { ResetBatchCheckedToAll(); RenderAll(); };
            var bNone = SeatUi.BtnKind("全不选", 24, "link", 2, 6, 11.5);
            bNone.Click += (_, _) => { _batchChecked.Clear(); RenderAll(); };
            quick.Children.Add(bAll); quick.Children.Add(bNone);
            cp.Children.Add(quick);
        }

        // 表扬 / 提醒 切换
        var kindBox = new Border { Background = SeatUi.Seg, CornerRadius = new CornerRadius(7), Padding = new Thickness(2), Margin = new Thickness(0, 7, 0, 0) };
        var kg = new Grid();
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button KindBtn(string text, bool on, string kind, Brush activeFg)
        {
            var b = new Button
            {
                Content = text, Height = 28, FontSize = 13, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6),
                FocusVisualStyle = null, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (on)
            {
                b.Background = SeatUi.Paper; b.Foreground = activeFg; b.FontWeight = FontWeights.SemiBold;
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x10, 0x10, 0x18, 0x28));
            }
            else { b.Background = Brushes.Transparent; b.Foreground = SeatUi.Muted; b.BorderBrush = Brushes.Transparent; }
            b.Click += (_, _) =>
            {
                if (_reviewKind == kind) return;
                _reviewKind = kind;
                _reviewPoints = 1;
                if (!(_reviewKind == "praise" ? SeatService.ActivePraiseTags(_settings) : SeatService.ActiveRemindTags(_settings)).Contains(_reviewTag)) _reviewTag = "";
                RenderAll();
            };
            return b;
        }
        var kp = KindBtn("表扬", _reviewKind == "praise", "praise", SeatUi.Success);
        kp.Margin = new Thickness(0, 0, 2, 0);
        var kr = KindBtn("提醒", _reviewKind == "reminder", "reminder", SeatUi.Warn);
        Grid.SetColumn(kp, 0); Grid.SetColumn(kr, 1);
        kg.Children.Add(kp); kg.Children.Add(kr);
        kindBox.Child = kg;
        cp.Children.Add(kindBox);

        // 快捷标签
        var tagRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var pool = _reviewKind == "praise" ? SeatService.ActivePraiseTags(_settings) : SeatService.ActiveRemindTags(_settings);
        foreach (var t in pool)
        {
            bool on = string.Equals(_reviewTag, t, StringComparison.Ordinal);
            var chip = new Button
            {
                Content = $"{t} {SeatService.SignedScore(SeatService.ReviewWeight(_settings, _reviewKind, t))}", Height = 26, FontSize = 11.5, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 5, 5),
                Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6), FocusVisualStyle = null, BorderThickness = new Thickness(1)
            };
            if (on)
            {
                chip.Background = SeatUi.PrimarySoft; chip.Foreground = SeatUi.PrimaryDark;
                chip.BorderBrush = SeatUi.PrimaryBorder; chip.FontWeight = FontWeights.SemiBold;
            }
            else { chip.Background = SeatUi.Paper; chip.Foreground = SeatUi.Body; chip.BorderBrush = SeatUi.Line; }
            string tag = t;
            chip.Click += (_, _) =>
            {
                _reviewTag = string.Equals(_reviewTag, tag, StringComparison.Ordinal) ? "" : tag;
                _reviewPoints = 1;   // r348：选标签按该标签权重计分（倍数回到 1）
                RenderAll();
            };
            tagRow.Children.Add(chip);
        }
        cp.Children.Add(tagRow);

        // 补充文字（已选全体共用）
        var tb = new TextBox
        {
            Height = 32, FontSize = 12.5, Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            Text = _reviewDraft, Margin = new Thickness(0, 2, 0, 0), ToolTip = "补充一句（可选，已选全体共用）"
        };
        tb.TextChanged += (_, _) => _reviewDraft = tb.Text;
        cp.Children.Add(tb);

        // 分值步进：− [表扬 +N分] ＋（r348：实际分 = 标签权重 × 倍数，倍数 1~10 可调）
        string kindName = _reviewKind == "praise" ? "表扬" : "提醒";
        string sign = _reviewKind == "praise" ? "+" : "-";
        int totalPts = ReviewTotalPoints(_reviewKind, _reviewTag, _reviewPoints);
        int unitW = Math.Abs(SeatService.ReviewWeight(_settings, _reviewKind, _reviewTag));
        string wLabel = _reviewTag.Length > 0 ? $"标签「{_reviewTag}」权重 {SeatService.SignedScore(SeatService.ReviewWeight(_settings, _reviewKind, _reviewTag))}" : $"未选标签默认 {sign}{unitW}";
        var scoreRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
        Button Step(string mark, int delta, string tip)
        {
            var b = new Button
            {
                Content = mark, Width = 34, Height = 36, FontSize = 18, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, FocusVisualStyle = null,
                Background = SeatUi.Paper, BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1),
                Style = SeatUi.FlatBtnStyle(8), ToolTip = tip
            };
            b.Click += (_, _) =>
            {
                _reviewPoints = Math.Clamp(_reviewPoints + delta, 1, 10);
                RenderAll();
            };
            return b;
        }
        var bMinus = Step("−", -1, "倍数减 1（最低 1 倍）");
        var bPlus = Step("＋", 1, "倍数加 1（最高 10 倍）");
        var scoreLabel = new Border
        {
            MinWidth = 62, Height = 36, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 0),
            Background = _reviewKind == "praise" ? SeatUi.SuccessSoft : SeatUi.WarnSoft,
            BorderBrush = _reviewKind == "praise" ? SeatUi.SuccessBorder : SeatUi.WarnBorder,
            BorderThickness = new Thickness(1),
            Child = SeatUi.Lbl($"({sign}{totalPts}分)", 12.5, true,
                _reviewKind == "praise" ? SeatUi.Success : SeatUi.Warn, TextAlignment.Center),
            ToolTip = $"{wLabel} × {_reviewPoints} 倍 = {sign}{totalPts} 分\n用左右 − / ＋ 调整倍数（1~10）；直接点标签按标签权重自动带出分值"
        };
        scoreRow.Children.Add(bMinus); scoreRow.Children.Add(scoreLabel); scoreRow.Children.Add(bPlus);
        var perHint = SeatUi.Lbl(_reviewPoints > 1 ? $"每人 ×{_reviewPoints} 倍" : "每人同分", 10.5, false, SeatUi.Hint, margin: new Thickness(2, 0, 0, 0));
        perHint.VerticalAlignment = VerticalAlignment.Center;
        scoreRow.Children.Add(perHint);
        cp.Children.Add(scoreRow);

        int chosen = selected.Count;
        var save = SeatUi.BtnKind($"记{kindName} {sign}{totalPts} 分（已选 {chosen} 人）", 36, "primary", 8, 8, 13.5);
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        save.Margin = new Thickness(0, 8, 0, 0);
        save.IsEnabled = chosen > 0;
        save.ToolTip = chosen > 0
            ? $"给已勾选的 {chosen} 人各记一条{kindName} {sign}{totalPts} 分（{wLabel} × {_reviewPoints} 倍；同标签 / 同补充）· 记录人 {_recorder.Display}"
            : "先在下面勾选要加分的学生（取消勾选 = 本次不加分）";
        save.Click += (_, _) =>
        {
            // 点击时再读当前状态（补充文字是边打边存的，不能用在建卡时捕获的旧值）
            string k = _reviewKind;
            int pts = _reviewPoints;
            string tagNow = _reviewTag.Trim();
            int tot = ReviewTotalPoints(k, tagNow, pts);
            int n = ApplyBatchReview(k, pts, tagNow, _reviewDraft.Trim());
            if (n > 0) SetStatus($"已给 {n} 人各记一条{(k == "praise" ? "表扬" : "提醒")} {(k == "praise" ? "+" : "-")}{tot} 分");
        };
        cp.Children.Add(save);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF6, 0xFF)), BorderBrush = SeatUi.PrimaryBorder,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 8, 9, 8),
            Margin = new Thickness(0, 0, 0, 8), Child = cp
        };
    }

    Border BuildExpandedCard(int index, string sid, string nm, List<ReviewEvent> existing)
    {
        var cp = new StackPanel();
        // 头：勾选 + 序号 + 姓名/座位信息 + 已有条数 + 收起
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cb = BatchCheckBox(sid);
        Grid.SetColumn(cb, 0);
        head.Children.Add(cb);
        var ord = OrderCircle(index + 1, false);
        Grid.SetColumn(ord, 1);
        head.Children.Add(ord);
        var names = new StackPanel { Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(SeatUi.Lbl(nm, 13.5, true, SeatUi.Ink));
        names.Children.Add(SeatUi.Lbl(StudentSeatMeta(sid), 10.5, false, SeatUi.Muted, margin: new Thickness(0, 1, 0, 0)));
        Grid.SetColumn(names, 2);
        head.Children.Add(names);
        string srcTxt = _batchSource == "random" ? "随机" : "手选";
        var rightHead = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var exist = PlanTag($"{srcTxt} · 已有 {existing.Count} 条", SeatUi.PrimaryDark, SeatUi.PrimarySoft, SeatUi.PrimaryBorder);
        rightHead.Children.Add(exist);
        var bFold = SeatUi.BtnKind("收起", 22, "link", 5, 2, 11);
        bFold.VerticalAlignment = VerticalAlignment.Center;
        bFold.ToolTip = "收起这张逐人点评卡（返回多选统一评价）";
        bFold.Click += (_, _) => { _expandedCard = -1; _reviewTag = ""; _reviewDraft = ""; _reviewPoints = 1; RenderAll(); };
        rightHead.Children.Add(bFold);
        Grid.SetColumn(rightHead, 3);
        head.Children.Add(rightHead);
        cp.Children.Add(head);

        // 表扬 / 提醒 切换
        var kindBox = new Border { Background = SeatUi.Seg, CornerRadius = new CornerRadius(7), Padding = new Thickness(2), Margin = new Thickness(0, 7, 0, 0) };
        var kg = new Grid();
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button KindBtn(string text, bool on, string kind, Brush activeFg)
        {
            var b = new Button
            {
                Content = text, Height = 28, FontSize = 13, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6),
                FocusVisualStyle = null, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (on)
            {
                b.Background = SeatUi.Paper; b.Foreground = activeFg; b.FontWeight = FontWeights.SemiBold;
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x10, 0x10, 0x18, 0x28));
            }
            else { b.Background = Brushes.Transparent; b.Foreground = SeatUi.Muted; b.BorderBrush = Brushes.Transparent; }
            b.Click += (_, _) =>
            {
                if (_reviewKind == kind) return;
                _reviewKind = kind;
                _reviewPoints = 1;
                if (!(_reviewKind == "praise" ? SeatService.ActivePraiseTags(_settings) : SeatService.ActiveRemindTags(_settings)).Contains(_reviewTag)) _reviewTag = "";
                RenderAll();
            };
            return b;
        }
        var kp = KindBtn("表扬", _reviewKind == "praise", "praise", SeatUi.Success);
        kp.Margin = new Thickness(0, 0, 2, 0);
        var kr = KindBtn("提醒", _reviewKind == "reminder", "reminder", SeatUi.Warn);
        Grid.SetColumn(kp, 0); Grid.SetColumn(kr, 1);
        kg.Children.Add(kp); kg.Children.Add(kr);
        kindBox.Child = kg;
        cp.Children.Add(kindBox);

        // 快捷标签
        var tagRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var pool = _reviewKind == "praise" ? SeatService.ActivePraiseTags(_settings) : SeatService.ActiveRemindTags(_settings);
        foreach (var t in pool)
        {
            bool on = string.Equals(_reviewTag, t, StringComparison.Ordinal);
            var chip = new Button
            {
                Content = $"{t} {SeatService.SignedScore(SeatService.ReviewWeight(_settings, _reviewKind, t))}", Height = 26, FontSize = 11.5, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 5, 5),
                Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(6), FocusVisualStyle = null, BorderThickness = new Thickness(1)
            };
            if (on)
            {
                chip.Background = SeatUi.PrimarySoft; chip.Foreground = SeatUi.PrimaryDark;
                chip.BorderBrush = SeatUi.PrimaryBorder; chip.FontWeight = FontWeights.SemiBold;
            }
            else { chip.Background = SeatUi.Paper; chip.Foreground = SeatUi.Body; chip.BorderBrush = SeatUi.Line; }
            string tag = t;
            chip.Click += (_, _) =>
            {
                _reviewTag = string.Equals(_reviewTag, tag, StringComparison.Ordinal) ? "" : tag;
                _reviewPoints = 1;   // r348：选标签按该标签权重计分（倍数回到 1）
                RenderAll();
            };
            tagRow.Children.Add(chip);
        }
        cp.Children.Add(tagRow);

        // 补充文字
        var tb = new TextBox
        {
            Height = 34, FontSize = 12.5, Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            Text = _reviewDraft, Margin = new Thickness(0, 2, 0, 0), ToolTip = "补充一句（可选）"
        };
        tb.TextChanged += (_, _) => _reviewDraft = tb.Text;
        cp.Children.Add(tb);

        // 内联分数步进 + 保存按钮（不另开弹窗，少一步点击）：− [加/扣 N 分] + 记一条表扬/提醒
        // r348：实际分 = 标签权重（未选标签用默认分）× 倍数（_reviewPoints 1~10）
        string kindName = _reviewKind == "praise" ? "表扬" : "提醒";
        int totalPts = ReviewTotalPoints(_reviewKind, _reviewTag, _reviewPoints);
        int unitW = Math.Abs(SeatService.ReviewWeight(_settings, _reviewKind, _reviewTag));
        string wLabel = _reviewTag.Length > 0 ? $"标签「{_reviewTag}」权重 {SeatService.SignedScore(SeatService.ReviewWeight(_settings, _reviewKind, _reviewTag))}" : $"未选标签默认 {(_reviewKind == "praise" ? "+" : "-")}{unitW}";
        var scoreRow = new Grid { Margin = new Thickness(0, 7, 0, 0) };
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        scoreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button Step(string sign, int delta, string tip)
        {
            var b = new Button
            {
                Content = sign, Height = 36, FontSize = 18, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, FocusVisualStyle = null,
                Background = SeatUi.Paper, BorderBrush = SeatUi.GhostBorder, BorderThickness = new Thickness(1),
                Style = SeatUi.FlatBtnStyle(8), ToolTip = tip
            };
            b.Click += (_, _) =>
            {
                _reviewPoints = Math.Clamp(_reviewPoints + delta, 1, 10);
                RenderAll();
            };
            return b;
        }
        var bMinus = Step("−", -1, "倍数减 1（最低 1 倍）");
        var bPlus = Step("＋", 1, "倍数加 1（最高 10 倍）");
        Grid.SetColumn(bMinus, 0); Grid.SetColumn(bPlus, 2);
        scoreRow.Children.Add(bMinus); scoreRow.Children.Add(bPlus);

        var scoreLabel = new Border
        {
            Height = 36, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(8), Padding = new Thickness(4, 0, 4, 0),
            Background = _reviewKind == "praise" ? SeatUi.SuccessSoft : SeatUi.WarnSoft,
            BorderBrush = _reviewKind == "praise" ? SeatUi.SuccessBorder : SeatUi.WarnBorder,
            BorderThickness = new Thickness(1),
            Child = SeatUi.Lbl($"({(_reviewKind == "praise" ? "+" : "-")}{totalPts}分)", 12.5, true,
                _reviewKind == "praise" ? SeatUi.Success : SeatUi.Warn, TextAlignment.Center),
            ToolTip = $"{wLabel} × {_reviewPoints} 倍 = {(_reviewKind == "praise" ? "+" : "-")}{totalPts} 分\n用左右 − / ＋ 调整倍数（1~10）；直接点标签按标签权重自动带出分值"
        };
        Grid.SetColumn(scoreLabel, 1);
        scoreRow.Children.Add(scoreLabel);

        var save = SeatUi.BtnKind($"记一条{kindName} {(_reviewKind == "praise" ? "+" : "-")}{totalPts}分", 36, "primary", 6, 6, 13.5);
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        save.ToolTip = $"记 {nm} 一条{kindName}：{(_reviewKind == "praise" ? "+" : "-")}{totalPts} 分（{wLabel} × {_reviewPoints} 倍）· 记录人 {_recorder.Display}";
        string kind = _reviewKind;
        int points = _reviewPoints;
        save.Click += (_, _) =>
        {
            string tagNow = _reviewTag.Trim();
            int tot = ReviewTotalPoints(kind, tagNow, points);
            SeatService.AddReview(_reviews, _session!, sid, kind, tagNow, _reviewDraft.Trim(),
                _recorder, _batchId, _batchSource, points);
            _reviewDraft = "";
            _reviewTag = "";
            _reviewPoints = 1;
            // r343：点评完成后自动取消选中（本批清空）
            _batch.Clear();
            _batchChecked.Clear();
            _batchRandom = 0;
            _batchId = null;
            _batchSource = "manual";
            _expandedCard = -1;
            Save($"点评 {nm} · {kindName} {(kind == "praise" ? "+" : "-")}{tot} 分");
            RenderAll();
        };
        Grid.SetColumn(save, 3);
        scoreRow.Children.Add(save);
        cp.Children.Add(scoreRow);

        // 该生最近记录
        var recent = existing.OrderByDescending(e => e.CreatedAt).Take(2).ToList();
        if (recent.Count > 0)
        {
            var hist = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
            foreach (var e in recent)
            {
                bool praise = e.Kind == "praise";
                var line = new Grid { Margin = new Thickness(0, 2, 0, 0) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var dot = SeatUi.Dot(praise ? SeatUi.Success : LateDot, 6);
                dot.VerticalAlignment = VerticalAlignment.Top; dot.Margin = new Thickness(0, 4, 0, 0);
                Grid.SetColumn(dot, 0);
                line.Children.Add(dot);
                var body = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
                var l1 = new StackPanel { Orientation = Orientation.Horizontal };
                l1.Children.Add(SeatUi.Lbl(nm, 11.5, true, SeatUi.Ink));
                var tg = PlanTag(praise ? "表扬" : "提醒", praise ? SeatUi.Success : SeatUi.Warn,
                    praise ? SeatUi.SuccessSoft : SeatUi.WarnSoft, praise ? SeatUi.SuccessBorder : SeatUi.WarnBorder, 9.5);
                tg.Margin = new Thickness(4, 0, 4, 0);
                l1.Children.Add(tg);
                string txt = string.Join(" ", new[] { e.Tag, e.Text }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrWhiteSpace(txt))
                    l1.Children.Add(SeatUi.Lbl(txt, 11, false, SeatUi.Body));
                body.Children.Add(l1);
                string who = e.Recorder?.Display ?? _recorder.Display;
                string subj = e.Recorder?.Subject ?? "";
                body.Children.Add(SeatUi.Lbl($"{(string.IsNullOrWhiteSpace(subj) ? who : who + "（" + subj + "）")} · {e.CreatedAt:HH:mm}",
                    10, false, SeatUi.Hint));
                Grid.SetColumn(body, 1);
                line.Children.Add(body);
                hist.Children.Add(line);
            }
            var sep = new Border { Height = 1, Background = SeatUi.Line, Margin = new Thickness(0, 5, 0, 2) };
            cp.Children.Add(sep);
            cp.Children.Add(hist);
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFC, 0xFF)), BorderBrush = SeatUi.PrimaryBorder,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(16, 24, 40), Opacity = 0.05, BlurRadius = 4, ShadowDepth = 1, Direction = 270
            },
            Child = cp
        };
    }

    Border BuildCollapsedCard(int index, string sid, string nm)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cb = BatchCheckBox(sid);
        Grid.SetColumn(cb, 0);
        g.Children.Add(cb);
        var ord = OrderCircle(index + 1, true);
        Grid.SetColumn(ord, 1);
        g.Children.Add(ord);
        var name = SeatUi.Lbl(nm, 12.5, true, SeatUi.Ink, margin: new Thickness(5, 0, 0, 0));
        Grid.SetColumn(name, 2);
        g.Children.Add(name);
        var meta = SeatUi.Lbl(StudentSeatMeta(sid), 10.5, false, SeatUi.Hint, margin: new Thickness(6, 0, 4, 0));
        meta.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(meta, 3);
        g.Children.Add(meta);
        var src = PlanTag(_batchSource == "random" ? "随机" : "手选", SeatUi.Muted, SeatUi.Surface, SeatUi.Line);
        Grid.SetColumn(src, 4);
        g.Children.Add(src);
        bool open = _expandedCard == index;
        var arrow = SeatUi.Lbl(open ? "收起" : "展开", 10.5, false, SeatUi.Primary, margin: new Thickness(5, 0, 0, 0));
        Grid.SetColumn(arrow, 5);
        g.Children.Add(arrow);

        var card = new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Height = 40, Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand, Child = g,
            ToolTip = "点击展开逐人点评卡（勾选框用于统一评价：取消勾选 = 本次不加分）"
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (_expandedCard != index) { _reviewTag = ""; _reviewDraft = ""; _reviewPoints = 1; }
            _expandedCard = _expandedCard == index ? -1 : index;
            RenderAll();
        };
        return card;
    }

    static string RangeLabel(string r) => r switch
    {
        "today" => "今日", "week" => "本周", "all" => "全部", _ => "本节"
    };

    static DateTime SinceForRange(string r) => r switch
    {
        "week" => DateTime.Today.AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7)),
        "all" => DateTime.MinValue,
        _ => DateTime.Today
    };

    /// <summary>r337：小组得分 / 个人榜共用的时间范围分段（本节 / 今日 / 本周 / 全部）。</summary>
    UIElement BuildScoreRangeBar()
    {
        var rangeBar = new Border { Background = SeatUi.Seg, CornerRadius = new CornerRadius(7), Padding = new Thickness(2), Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        var rg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var key in new[] { "session", "today", "week", "all" })
        {
            bool on = _scoreRange == key;
            var b = new Button
            {
                Content = RangeLabel(key), Height = 22, Padding = new Thickness(10, 0, 10, 0), FontSize = 11,
                Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(5), FocusVisualStyle = null, BorderThickness = new Thickness(1)
            };
            if (on)
            {
                b.Background = SeatUi.Paper; b.Foreground = SeatUi.Ink; b.FontWeight = FontWeights.SemiBold;
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x10, 0x10, 0x18, 0x28));
            }
            else { b.Background = Brushes.Transparent; b.Foreground = SeatUi.Muted; b.BorderBrush = Brushes.Transparent; }
            string rk = key;
            b.Click += (_, _) => { if (_scoreRange == rk) return; _scoreRange = rk; RenderAll(); };
            rg.Children.Add(b);
        }
        rangeBar.Child = rg;
        return rangeBar;
    }

    /// <summary>
    /// r337 个人得分排行榜：口径同小组得分（表扬 / 提醒权重 × 分值，撤销不计），含未分组；同分并列名次；
    /// 默认显示前 10 名，可展开全部。
    /// </summary>
    UIElement BuildStudentScores()
    {
        var host = new StackPanel();
        host.Children.Add(BuildScoreRangeBar());
        host.Children.Add(SeatUi.Lbl(ScoreRuleText("含未分组 · 同分并列名次 · 撤销不计入"),
            10.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 0, 0, 6)));

        var students = SeatService.ComputeStudentScores(_roster, _groups, _reviews, _settings, SinceForRange(_scoreRange));
        if (students.Count == 0)
        {
            host.Children.Add(SeatUi.Lbl("还没有学生名单，请先在座位表里导入学生名单。",
                11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
            return host;
        }

        int showN = _studentBoardExpanded ? students.Count : Math.Min(10, students.Count);
        for (int i = 0; i < showN; i++)
        {
            var ss = students[i];
            var rr = new Grid();
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });   // r339：分数单元格固定宽，分数居中显示

            bool top3 = ss.Rank <= 3;
            var num = SeatUi.Lbl(ss.Rank.ToString(), 11.5, top3, top3 ? SeatUi.PrimaryDark : SeatUi.Muted, TextAlignment.Center);
            Grid.SetColumn(num, 0);
            rr.Children.Add(num);

            var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var line1 = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            line1.Children.Add(SeatUi.Lbl(ss.Name, 12.5, true, SeatUi.Ink));
            line1.Children.Add(new Border
            {
                Background = SeatUi.Seg, CornerRadius = new CornerRadius(5), Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = SeatUi.Lbl(ss.GroupName, 10, false, SeatUi.Muted)
            });
            mid.Children.Add(line1);
            mid.Children.Add(SeatUi.Lbl($"表扬 {ss.Praise} · 提醒 {ss.Remind}", 10.5, false, SeatUi.Hint));
            Grid.SetColumn(mid, 1);
            rr.Children.Add(mid);

            var sc = SeatUi.Lbl(ss.Score.ToString(), 19, true, ss.Score >= 0 ? SeatUi.Primary : SeatUi.Danger, TextAlignment.Center);
            sc.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(sc, 2);
            rr.Children.Add(sc);

            host.Children.Add(new Border
            {
                Child = rr, Padding = new Thickness(0, 6, 0, 6), BorderBrush = SeatUi.Line,
                BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent
            });
        }

        // 底部：共 N 人 + 前 10 / 展开全部切换
        var footRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        footRow.Children.Add(SeatUi.Lbl($"共 {students.Count} 人", 10.5, false, SeatUi.Hint, margin: new Thickness(0, 0, 8, 0)));
        if (students.Count > 10)
        {
            var toggle = SeatUi.BtnKind(_studentBoardExpanded ? "只看前 10 名" : $"展开全部 {students.Count} 人", 24, "link", 4, 5, 11);
            toggle.Click += (_, _) => { _studentBoardExpanded = !_studentBoardExpanded; RenderAll(); };
            footRow.Children.Add(toggle);
        }
        host.Children.Add(footRow);
        return host;
    }

    UIElement BuildGroupScores()
    {
        var host = new StackPanel();

        // 方案下拉 + 管理
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lab = SeatUi.Lbl("方案", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 6, 0));
        Grid.SetColumn(lab, 0);
        row.Children.Add(lab);
        var schemes = _groups.Schemes;
        var cmb = new ComboBox
        {
            ItemsSource = schemes.Select(s => s.Name).ToList(),
            SelectedIndex = Math.Max(0, schemes.FindIndex(s => s.Id == _groups.ActiveSchemeId)),
            Height = 28, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center,
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cmb.SelectionChanged += (_, _) =>
        {
            if (cmb.SelectedIndex < 0 || cmb.SelectedIndex >= _groups.Schemes.Count) return;
            string id = _groups.Schemes[cmb.SelectedIndex].Id;
            if (id == _groups.ActiveSchemeId) return;
            _groups.ActiveSchemeId = id;
            Save("切换分组方案");
            RenderAll();
        };
        Grid.SetColumn(cmb, 1);
        row.Children.Add(cmb);
        var bManage = SeatUi.BtnKind("管理", 26, "link", 6, 6, 11.5);
        bManage.Click += (_, _) => OpenMemberGroups();
        Grid.SetColumn(bManage, 2);
        row.Children.Add(bManage);
        host.Children.Add(row);

        host.Children.Add(BuildScoreRangeBar());

        host.Children.Add(SeatUi.Lbl(ScoreRuleText("权重可在「评价方案」或点评设置里改 · 换座不影响分组"),
            10.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 0, 0, 6)));

        var scores = SeatService.ComputeGroupScores(_groups, _reviews, _settings, SinceForRange(_scoreRange));
        if (scores.Count == 0)
        {
            host.Children.Add(SeatUi.Lbl("还没有分组方案，请在「座位 → 调整座位」托盘底部点「转存分组方案」。",
                11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
            return host;
        }
        var sorted = scores.OrderByDescending(s => s.Score).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            var s = sorted[i];
            var rr = new Grid { Margin = new Thickness(0, 0, 0, 0) };
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });   // r339：分数单元格固定宽，分数居中显示
            var num = SeatUi.Lbl((i + 1).ToString(), 11.5, true, i == 0 ? SeatUi.PrimaryDark : SeatUi.Muted, TextAlignment.Center);
            Grid.SetColumn(num, 0);
            rr.Children.Add(num);
            var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            mid.Children.Add(SeatUi.Lbl(s.Name, 12.5, true, SeatUi.Ink));
            mid.Children.Add(SeatUi.Lbl($"表扬 {s.Praise} · 提醒 {s.Remind}", 10.5, false, SeatUi.Hint));
            Grid.SetColumn(mid, 1);
            rr.Children.Add(mid);
            var sc = SeatUi.Lbl(s.Score.ToString(), 19, true, s.Score >= 0 ? SeatUi.Primary : SeatUi.Danger, TextAlignment.Center);
            sc.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(sc, 2);
            rr.Children.Add(sc);
            host.Children.Add(new Border
            {
                Child = rr, Padding = new Thickness(0, 6, 0, 6), BorderBrush = SeatUi.Line,
                BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent
            });
        }
        return host;
    }

    internal void OpenDrawDialogForDiag() => DoRandomDraw();

    void DoRandomDraw()
    {
        // r342：弹窗改为「方式 + 放回 / 不放回」；取消只留右上角 ×
        var req = SeatDrawDialog.Ask(OwnerWin, _settings, _groups, _roster, _seating, _session, _draw);
        if (req == null) return;
        if (req.Mode == "group" && req.Count <= 0) req.Count = 0;
        var pool = SeatR342.PoolOf(_roster, _seating, _groups, _session, _draw, _settings, req.Replace, req.Mode);
        if (pool.Count == 0)
        {
            if (!req.Replace && MessageBox.Show(OwnerWin, "本轮已无可选学生，是否开启新一轮？", "随机抽人",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            { SeatService.ResetRound(_draw); _batch.Clear(); _batchChecked.Clear(); _batchRandom = 0; _batchId = null; Save("重置随机本轮"); RenderAll(); }
            else if (req.Replace)
                SetStatus("当前方式下没有可抽学生（请检查分组方案 / 层次 / 考勤状态）");
            return;
        }
        RunRandomDraw(req);
    }

    /// <summary>
    /// r338：人数确认后的抽人流程。不论当前右栏停在哪一页签（点评卡片 / 小组得分 / 个人榜），
    /// 都先切回「点评卡片」并重绘左区，再播扫卡动效；落位时左区高亮 / 序号 / 姓名与本批名单同时可见。
    /// r342：按方式（全班 / 按小组每组 1 人 / 按层次）+ 放回 / 不放回 + 加权系数抽取。
    /// </summary>
    void RunRandomDraw(int want) => RunRandomDraw(new DrawRequest { Count = want, Mode = "all", Replace = false });

    void RunRandomDraw(DrawRequest req)
    {
        _reviewTab = "cards";
        _studentBoardExpanded = false;

        // 先清掉上一批展示与可能残留的动效（此时尚未抽签，不会提前泄露本次结果）
        _batch.Clear();
        _batchChecked.Clear();
        _batchRandom = 0;
        _batchId = null;
        _batchSource = "manual";
        _expandedCard = -1;
        _reviewKind = "praise";
        _reviewTag = "";
        _reviewDraft = "";
        RenderAll();

        var batch = SeatR342.Draw(_roster, _seating, _groups, _session, _draw, _settings,
            req.Count, _recorder, req.Mode, req.Replace);
        if (batch == null) { SetStatus("没有抽到学生（请检查方式 / 层次 / 本轮进度）"); return; }
        // 抽中结果先挂起：动效扫过姓名卡时页面不显示本批高亮 / 名单 / 已抽灰标，
        // 等色块落在抽中学生姓名卡上时再揭晓（FinishDrawAnimation）。
        _drawPendingIds.Clear();
        _drawPendingIds.AddRange(batch.StudentIds);
        _drawPendingRandom = batch.StudentIds.Count;
        _drawPendingBatchId = batch.BatchId;
        _drawPendingSource = "random";
        Save($"随机抽取 {batch.Count} 人");
        if (!StartDrawAnimation(batch.StudentIds)) FinishDrawAnimation();
    }

    // =====================================================================
    // 随机抽人动效：色块在姓名卡上快速移动并减速，最后落点卡浮起加亮放大
    // =====================================================================
    static void CollectSeatCards(DependencyObject d, Dictionary<string, Button> map)
    {
        if (d is Button b && b.Tag is string tag && tag.StartsWith("cell:", StringComparison.Ordinal)
            && b.ActualWidth > 20 && b.ActualHeight > 20)
            map.TryAdd(tag.Substring(5), b);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            CollectSeatCards(VisualTreeHelper.GetChild(d, i), map);
    }

    bool StartDrawAnimation(List<string> targetIds)
    {
        try
        {
            StopDrawAnimation(keepPending: true);
            _root.UpdateLayout();
            var map = new Dictionary<string, Button>();
            CollectSeatCards(_seatHost, map);
            var cards = _seating.Cells.Where(c => !string.IsNullOrWhiteSpace(c.StudentId) && map.ContainsKey(c.Index))
                                      .Select(c => map[c.Index]).Distinct().ToList();
            var targets = targetIds.Select(id => _seating.Cells.FirstOrDefault(c => c.StudentId == id && map.ContainsKey(c.Index)))
                                   .Where(c => c != null).Select(c => map[c!.Index]).Distinct().ToList();
            if (cards.Count < 2 || targets.Count == 0) return false;

            _drawAnimating = true;
            _drawCards = cards;
            _drawTargets = targets;
            _drawTick = 0;
            var canvas = new Canvas { IsHitTestVisible = false };
            System.Windows.Controls.Panel.SetZIndex(canvas, 99);
            var block = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x55, 0x2E, 0x6F, 0xE5)),
                BorderBrush = SeatUi.Primary, BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(9), IsHitTestVisible = false
            };
            canvas.Children.Add(block);
            _root.Children.Add(canvas);
            _drawOverlay = canvas;
            _drawBlock = block;
            PreviewMouseLeftButtonDown += DrawSkipHandler;

            _drawTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
            _drawTimer.Tick += (_, _) => DrawTick();
            _drawTimer.Start();
            return true;
        }
        catch { StopDrawAnimation(keepPending: true); return false; }
    }

    void DrawSkipHandler(object sender, MouseButtonEventArgs e) => FinishDrawAnimation();

    void DrawTick()
    {
        if (_drawBlock == null || _drawCards.Count == 0) { FinishDrawAnimation(); return; }
        const int sweep = 18;
        int total = sweep + _drawTargets.Count;
        _drawTick++;
        if (_drawTick > total) { FinishDrawAnimation(); return; }
        Button card = _drawTick > sweep ? _drawTargets[_drawTick - sweep - 1]
                                        : _drawCards[Random.Shared.Next(_drawCards.Count)];
        try
        {
            var pt = card.TransformToVisual(_root).Transform(new Point(0, 0));
            Canvas.SetLeft(_drawBlock, pt.X - 3);
            Canvas.SetTop(_drawBlock, pt.Y - 3);
            _drawBlock.Width = card.ActualWidth + 6;
            _drawBlock.Height = card.ActualHeight + 6;
            _drawBlock.Opacity = _drawTick >= total ? 1.0 : 0.35 + 0.5 * (_drawTick / (double)total);
            if (_drawTick >= total)
            {
                // 停在抽中卡上略作停顿，再揭晓结果并浮起加亮
                _drawTimer?.Stop();
                _drawSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
                _drawSettleTimer.Tick += (_, _) =>
                {
                    _drawSettleTimer?.Stop();
                    _drawSettleTimer = null;
                    FinishDrawAnimation();
                };
                _drawSettleTimer.Start();
            }
        }
        catch { FinishDrawAnimation(); }
    }

    void FinishDrawAnimation()
    {
        bool wasActive = _drawAnimating || _drawPendingIds.Count > 0;
        StopDrawAnimation();               // 停表、撤色块层，并把挂起的抽中结果提交到 _batch*
        if (!wasActive) return;
        var landed = _batch.ToList();
        RenderAll();                       // 落位这一刻才揭晓：卡片序号高亮、已抽灰标、右侧名单
        PopDrawTargets(landed);
        if (landed.Count > 0)
        {
            var names = landed.Select(id => SeatService.DisplayName(_roster, id)).ToList();
            string shown = string.Join("、", names.Take(4)) + (names.Count > 4 ? " 等" : "");
            SetStatus($"随机抽取 {landed.Count} 人：{shown} · 已切回「点评卡片」");
        }
    }

    /// <summary>落位后把抽中学生的姓名卡浮起、加亮、略放大，短暂停留后复原。</summary>
    void PopDrawTargets(List<string> studentIds)
    {
        if (studentIds.Count == 0) return;
        var map = new Dictionary<string, Button>();
        CollectSeatCards(_seatHost, map);
        var targets = new List<Button>();
        foreach (string id in studentIds)
        {
            var c = _seating.Cells.FirstOrDefault(x => x.StudentId == id);
            if (c != null && map.TryGetValue(c.Index, out var b) && !targets.Contains(b)) targets.Add(b);
        }
        if (targets.Count == 0) return;
        foreach (var b in targets)
        {
            b.RenderTransformOrigin = new Point(0.5, 0.5);
            b.RenderTransform = new ScaleTransform(1.08, 1.08);
            b.Effect = new DropShadowEffect
            {
                Color = SeatUi.Primary is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x2E, 0x6F, 0xE5),
                BlurRadius = 16, ShadowDepth = 0, Opacity = 0.85
            };
        }
        var hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(520) };
        hold.Tick += (_, _) =>
        {
            hold.Stop();
            foreach (var b in targets) { b.RenderTransform = null; b.Effect = null; }
        };
        hold.Start();
    }

    /// <summary>把挂起的随机抽中结果提交为本批（仅在落位 / 跳过 / 外部重绘时调用）。</summary>
    void CommitPendingDraw()
    {
        if (_drawPendingIds.Count == 0) return;
        _batch.Clear();
        _batch.AddRange(_drawPendingIds);
        _batchChecked.Clear();
        foreach (var sid in _batch) _batchChecked.Add(sid);   // 新一批默认全选
        _expandedCard = -1;
        _batchRandom = _drawPendingRandom;
        _batchId = _drawPendingBatchId;
        _batchSource = _drawPendingSource;
        _drawPendingIds.Clear();
        _drawPendingRandom = 0;
        _drawPendingBatchId = null;
        _drawPendingSource = "manual";
    }

    void StopDrawAnimation(bool keepPending = false)
    {
        _drawTimer?.Stop();
        _drawTimer = null;
        _drawSettleTimer?.Stop();
        _drawSettleTimer = null;
        PreviewMouseLeftButtonDown -= DrawSkipHandler;
        if (_drawOverlay != null)
        {
            try { _root.Children.Remove(_drawOverlay); } catch { }
        }
        _drawOverlay = null;
        _drawBlock = null;
        _drawCards.Clear();
        _drawTargets.Clear();
        _drawAnimating = false;
        if (!keepPending) CommitPendingDraw();
    }

    string ScopeLabel()
    {
        if (_scope.StartsWith("pos:", StringComparison.Ordinal))
        {
            string id = _scope.Substring(4);
            var g = _seating.Grouping.Groups.FirstOrDefault(x => x.Id == id);
            return g != null ? "位置组：" + g.Name : "全班（排除请假 / 缺勤）";
        }
        if (_scope.StartsWith("mem:", StringComparison.Ordinal))
        {
            string id = _scope.Substring(4);
            var g = _groups.Active?.Groups.FirstOrDefault(x => x.Id == id);
            return g != null ? "成员组：" + g.Name : "全班（排除请假 / 缺勤）";
        }
        return "全班（排除请假 / 缺勤）";
    }

    void OpenScopeMenu(FrameworkElement anchor)
    {
        var menu = new ContextMenu();
        void Item(string text, string key)
        {
            var mi = new MenuItem { Header = text, IsCheckable = true, IsChecked = _scope == key };
            mi.Click += (_, _) => { _scope = key; RenderAll(); };
            menu.Items.Add(mi);
        }
        Item("全班（排除请假 / 缺勤）", "all");
        if (_seating.Grouping.Groups.Count > 0) menu.Items.Add(new Separator());
        foreach (var g in _seating.Grouping.Groups) Item("位置组：" + g.Name, "pos:" + g.Id);
        var mem = _groups.Active?.Groups ?? new List<MemberGroup>();
        if (mem.Count > 0) menu.Items.Add(new Separator());
        foreach (var g in mem) Item("成员组：" + g.Name, "mem:" + g.Id);
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.VerticalOffset = -4;
        menu.IsOpen = true;
    }

    // =====================================================================
    // 编辑托盘（未排座学生 + 模板 + 组设置 + 更多工具）
    // =====================================================================
    Border BuildEditTray()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var unseated = UnseatedStudents();

        // 标题 + 数量胶囊
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(SeatUi.Lbl("未排座学生", 13.5, true, SeatUi.Ink));
        title.Children.Add(new Border
        {
            Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(6, 0, 0, 0),
            Child = SeatUi.Lbl(unseated.Count.ToString(), 11, true, SeatUi.PrimaryDark)
        });
        Grid.SetRow(title, 0);
        grid.Children.Add(title);

        var sub = SeatUi.Lbl("从座位拖出回到这里（只清座位，不删学生）", 11.5, false, SeatUi.Hint,
            wrap: TextWrapping.Wrap, margin: new Thickness(0, 6, 0, 0));
        Grid.SetRow(sub, 1);
        grid.Children.Add(sub);

        // 学生列表
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (unseated.Count == 0)
        {
            list.Children.Add(SeatUi.Lbl("全部在读学生都已排座 ✓", 11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap));
            if (!string.IsNullOrEmpty(_pendingStudentId))
                list.Children.Add(SeatUi.Lbl($"待落位：{SeatService.DisplayName(_roster, _pendingStudentId)} → 请点座位格", 11.5, true, SeatUi.Primary, wrap: TextWrapping.Wrap, margin: new Thickness(0, 6, 0, 0)));
        }
        else
        {
            if (!string.IsNullOrEmpty(_pendingStudentId))
            {
                var pr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
                pr.Children.Add(SeatUi.Lbl($"待落位：{SeatService.DisplayName(_roster, _pendingStudentId)}", 11.5, true, SeatUi.Primary));
                var bCancel = SeatUi.BtnKind("取消", 24, "link", 6, 5, 11);
                bCancel.Click += (_, _) => { _pendingStudentId = ""; RenderAll(); SetStatus("已取消待落位"); };
                pr.Children.Add(bCancel);
                list.Children.Add(pr);
            }
            foreach (var st in unseated)
            {
                bool pending = st.StudentId == _pendingStudentId;
                var chipGrid = new Grid();
                chipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                chipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var grip = SeatUi.Lbl("⋮⋮", 12, false, new SolidColorBrush(Color.FromRgb(0xAE, 0xB8, 0xC6)), margin: new Thickness(0, 0, 8, 0));
                Grid.SetColumn(grip, 0);
                chipGrid.Children.Add(grip);
                var tx = new StackPanel();
                tx.Children.Add(SeatUi.Lbl(st.Name, 13, true, SeatUi.Ink));
                tx.Children.Add(SeatUi.Lbl($"{(string.IsNullOrWhiteSpace(st.StudentNo) ? "学号未填" : "学号 " + st.StudentNo)}{(pending ? " · 待落位" : "")}", 11, false, SeatUi.Hint));
                Grid.SetColumn(tx, 1);
                chipGrid.Children.Add(tx);
                var chip = new Border
                {
                    Background = pending ? SeatUi.PrimarySoft : SeatUi.Surface,
                    BorderBrush = pending ? SeatUi.PrimaryBorder : SeatUi.Line, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 8, 9, 8), Margin = new Thickness(0, 0, 0, 7),
                    Cursor = Cursors.Hand, Child = chipGrid,
                    ToolTip = "点击学生 → 再点座位格落位（若已选中座槽则直接落位）"
                };
                string sid = st.StudentId;
                chip.MouseLeftButtonUp += (_, _) => PlaceStudentToSlot(sid);
                list.Children.Add(chip);
            }
        }
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
        Grid.SetRow(sv, 2);
        grid.Children.Add(sv);

        // 底部：模板卡 + 按钮 + 更多
        var foot = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        GroupDims(out int gc, out int gr);
        int per = _seating.Grouping.Groups.Count > 0 ? (_seating.Grouping.Groups[0].Slots.Count) : gc * gr;
        var gcCard = new Border
        {
            Background = SeatUi.Surface, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 8, 9, 8), Margin = new Thickness(0, 0, 0, 9)
        };
        var gcStack = new StackPanel();
        gcStack.Children.Add(SeatUi.Lbl("位置小组模板", 11, false, SeatUi.Muted));
        gcStack.Children.Add(SeatUi.Lbl($"{gc} 列 × {gr} 行 · {per} 人 / 组 · {_seating.Grouping.Groups.Count} 组", 12, true, SeatUi.Ink, margin: new Thickness(0, 3, 0, 0)));
        gcStack.Children.Add(SeatUi.Lbl("空位计入槽位；自定义组被抽走的槽留「未分组」", 10.5, false, SeatUi.Hint, wrap: TextWrapping.Wrap, margin: new Thickness(0, 3, 0, 0)));
        gcCard.Child = gcStack;
        foot.Children.Add(gcCard);

        var bRegroup = SeatUi.BtnKind("按模板重新分组", 30, "soft", 8, 8, 12);
        bRegroup.HorizontalAlignment = HorizontalAlignment.Stretch;
        bRegroup.Click += (_, _) => RegroupByTemplate();
        foot.Children.Add(bRegroup);

        var bGroup = SeatUi.BtnKind("组设置 / 整组对调", 30, "ghost", 8, 8, 12);
        bGroup.HorizontalAlignment = HorizontalAlignment.Stretch;
        bGroup.Margin = new Thickness(0, 8, 0, 0);
        bGroup.Click += (_, _) => OpenGroupMenu(bGroup);
        foot.Children.Add(bGroup);

        // 其余操作（布局与附加座、转存分组方案、新增/移除学生、设固定不抽）统一收进上方「组设置 / 整组对调」菜单，托盘保持设计稿的两按钮布局

        Grid.SetRow(foot, 3);
        grid.Children.Add(foot);

        return new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 13, 12, 12), Child = grid
        };
    }

    void RegroupByTemplate()
    {
        string? mode = SeatDialogs.AskGroupingTemplate(OwnerWin, _seating, out int cc, out int rr);
        if (mode == null) return;
        if (MessageBox.Show(OwnerWin, "覆盖当前位置小组？原自定义位置分组将被替换，可一步撤销；分组方案与考勤 / 点评记录不受影响。",
            "重新分组", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        BackupBeforeOverwrite("重新分组前");
        _seating.Grouping = SeatService.GeneratePositionGroups(_seating, mode, cc, rr);
        _pickedCells.Clear();
        Save("按模板重新分组");
        RenderAll();
        SetStatus("已按模板重新分组 · 可点「撤销」一步回退");
    }

    /// <summary>网格与加座设置（v0.4）：总列数 / 总排数 + 外侧连续加座列 / 加座排 + 点格标注 + 讲台侧加座；改主阵列需确认 + 备份 + 按模板重算位置小组。</summary>
    void OpenLayoutSettings()
    {
        var dlg = new SeatLayoutDialog(_seating) { Owner = OwnerWin };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        var cfg = dlg.Result;
        var probe = SeatService.ApplyLayoutConfig(SeatService.CloneLayout(_seating), cfg.Cols, cfg.Rows, cfg.ExtraLeft, cfg.ExtraRight, cfg.ExtraBottom, cfg.ExtraKeys);
        // 先在副本上研判，再弹确认（不改原对象前先算影响）
        var msg = new List<string>();
        if (probe.MainChanged)
            msg.Add($"主阵列尺寸将由 {SeatService.MainCols(_seating)} × {SeatService.MainRows(_seating)} 变为 {probe.MainCols} × {probe.MainRows}："
                    + $"将按当前模板（{(_seating.Grouping.Mode == "custom" ? $"{_seating.GroupCols}列×{_seating.GroupRows}行" : TemplateName(_seating.Grouping.Mode))}）重算位置小组；");
        if (probe.DroppedExtra > 0)
            msg.Add($"有 {probe.DroppedExtra} 个已标加座落在新加座带之外，将被取消标注；");
        if (probe.RemovedOccupied > 0)
            msg.Add($"有 {probe.RemovedOccupied} 名已排座学生因主阵列缩小或加座取消而未排座（回到「未排座学生」，不删名单）；");
        if (msg.Count > 0)
        {
            if (MessageBox.Show(OwnerWin, "确认应用网格与加座设置？\n\n· " + string.Join("\n· ", msg)
                + "\n\n应用前自动备份，覆盖后可点顶部「撤销」一步回退。", "网格与加座设置",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        BackupBeforeOverwrite("网格与加座设置前");
        // 真正应用到当前对象（重新计算，避免副本状态）
        var res = SeatService.ApplyLayoutConfig(_seating, cfg.Cols, cfg.Rows, cfg.ExtraLeft, cfg.ExtraRight, cfg.ExtraBottom, cfg.ExtraKeys);
        // 讲台侧加座数量：按对话框结果更新 podium zones（保留已坐学生按序号）
        ApplyPodiumZones(cfg.PodiumLeft, cfg.PodiumRight);
        SeatService.SyncExtraZoneCells(_seating);
        _pickedCells.Clear();
        _pendingStudentId = "";
        ResetDragState();
        Save("网格与加座设置");
        RenderAll();
        SetStatus($"已应用 {res.Cols} 列 × {res.Rows} 排 · 主阵列 {res.MainCols} × {res.MainRows} · 网格加座 {res.ExtraMarked} 格"
                  + $"{(res.MainChanged ? "（已按模板重算位置小组）" : "")} · 可点「撤销」");
    }

    void ApplyPodiumZones(int leftCount, int rightCount)
    {
        var zones = _seating.ExtraZones ?? new();
        var oldSid = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var c in _seating.Cells.Where(c => c.Row < 0))
            if (c != null && !string.IsNullOrEmpty(c.Index) && !oldSid.ContainsKey(c.Index))
                oldSid[c.Index] = c.StudentId;
        // 先清掉旧讲台左右区（历史数据可能有多个同锚点区），再各建唯一一个，
        // 否则把 FirstOrDefault 找到的旧区再次 Add 会产生重复 ex:pl:1 / ex:pr:1。
        zones.RemoveAll(z => z.Anchor is "podium-left" or "podium-right");
        if (leftCount > 0)
            zones.Add(new SeatExtraZone
            {
                Id = "pl", Name = "讲台左侧", Anchor = "podium-left",
                Slots = Enumerable.Repeat("1", leftCount).ToList()
            });
        if (rightCount > 0)
            zones.Add(new SeatExtraZone
            {
                Id = "pr", Name = "讲台右侧", Anchor = "podium-right",
                Slots = Enumerable.Repeat("1", rightCount).ToList()
            });
        _seating.ExtraZones = zones;
        // 重建 cells 时旧 ex: 学生按索引保留（被减掉的座槽学生移出座位）；
        // 为避免 Index 冲突（同一 ex:pl:1 分配给不同 zone），此处手工补回：
        SeatService.SyncExtraZoneCells(_seating);
        foreach (var c in _seating.Cells.Where(c => c.Row < 0 && c.Index.StartsWith("ex:", StringComparison.Ordinal)))
        {
            if (oldSid.TryGetValue(c.Index, out var sid) && string.IsNullOrWhiteSpace(c.StudentId))
                c.StudentId = sid;
        }
    }

    void OpenMemberGroups()
    {
        var dlg = new SeatMemberGroupDialog(_groups, _seating, _roster) { Owner = OwnerWin };
        if (dlg.ShowDialog() == true)
        {
            Save("分组方案与组内编号");
            RenderAll();
            SetStatus("分组方案与组内编号已保存 · 座位卡左上角 / 右上角已同步");
        }
        else
        {
            RenderAll();
        }
    }

    void TransferPositionGroupsToMembers()
    {
        var scheme = SeatService.SchemeFromPositionGroups(_seating, $"位置组转存 {DateTime.Now:MM-dd HH:mm}");
        _groups.Schemes.Add(scheme);
        _groups.ActiveSchemeId = scheme.Id;
        Save("新增分组方案");
        RenderAll();
        SetStatus($"已从位置小组转存分组方案「{scheme.Name}」并设为当前");
    }

    void AddStudentPrompt()
    {
        var dlg = new PromptDialog("新增学生", "姓名", "学号（可留空）") { Owner = OwnerWin };
        if (dlg.ShowDialog() != true) return;
        string nm = dlg.Value1.Trim();
        if (nm.Length == 0) return;
        string sid = SeatService.NewId("stu");
        _roster.Students.Add(new SeatStudent
        {
            StudentId = sid, Name = nm, StudentNo = dlg.Value2.Trim(), SeatNo = _roster.Students.Count + 1, Origin = "manual"
        });
        Save("新增学生 " + nm);
        RenderAll();
    }

    void RemovePickedStudent()
    {
        if (_pickedCells.Count == 0) { MessageBox.Show(OwnerWin, "请先点选该学生所在座位。", "彻底移除学生"); return; }
        var sid = SeatService.CellOf(_seating, _pickedCells[0])?.StudentId;
        var st = _roster.Find(sid);
        if (st == null) { MessageBox.Show(OwnerWin, "该座为空位。", "彻底移除学生"); return; }
        if (MessageBox.Show(OwnerWin,
            $"彻底移除「{st.Name}」？历史考勤 / 点评 / 抽人按 studentId 匿名保留统计、不再显示姓名。默认可只标「转出」保留档案。",
            "彻底移除学生", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        BackupBeforeOverwrite("彻底移除学生前");
        SeatService.RemoveStudentCompletely(_roster, sid!);
        foreach (var c in _seating.Cells.Where(c => c.StudentId == sid)) c.StudentId = null;
        _pickedCells.Clear();
        Save("彻底移除学生");
        RenderAll();
    }

    void SwapGroupsFlow()
    {
        if (!SeatDialogs.AskSwap(OwnerWin, _seating, out string aId, out string bId, out bool onlyPeople)) return;
        BackupBeforeOverwrite("整组对调前");
        SeatService.TrySwapPositionGroups(_seating, aId, bId, onlyPeople, out _, apply: true);
        _pickedCells.Clear();
        Save("整组对调");
        RenderAll();
        SetStatus("已整组对调 · 可点「撤销」一步回退");
    }

    void OpenGroupMenu(FrameworkElement? anchor = null)
    {
        var menu = new ContextMenu();
        void Item(string text, Action act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        Item("整组对调…", SwapGroupsFlow);
        Item("按模板重新分组…", RegroupByTemplate);
        menu.Items.Add(new Separator());
        Item("网格与加座设置…", OpenLayoutSettings);
        Item("分组方案与组内编号…", OpenMemberGroups);
        Item("按表格 / 图片位置排座…", OpenChartImport);
        Item("从位置小组转存分组方案", TransferPositionGroupsToMembers);
        menu.Items.Add(new Separator());
        // r347：查看态也可点选学生卡；没选中时菜单直接说明要先点选，不再让人点了才被告知
        Item(PickedStudentIds().Count == 0
                ? "固定不抽：先点选学生卡，再点这里"
                : PickedAllFixed() ? "取消选中座位的「固定不抽」" : "设置选中座位为「固定不抽」", MarkPickedFixed);
        Item("新增学生…", AddStudentPrompt);
        Item("彻底移除选中学生", RemovePickedStudent);
        menu.PlacementTarget = (UIElement?)anchor ?? _pageHeadHost;
        if (anchor != null)
        {
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            menu.VerticalOffset = -4;
        }
        menu.IsOpen = true;
    }

    // =====================================================================
    // 考勤：历史 / 导出
    // =====================================================================
    void ExportCurrentSession()
    {
        if (_session == null) return;
        SaveCsv(SeatService.ExportSessionCsv(_roster, _session), $"考勤_{_date:yyyyMMdd}_第{_period}节.csv");
    }

    void ExportDayAttendance()
    {
        int n = _attendance.Sessions.Count(s => s.Date == SeatService.DateKey(_date));
        if (n == 0) { SetStatus($"{_date:yyyy-MM-dd} 还没有考勤记录，先标记几名学生再导出"); return; }
        SaveCsv(SeatService.ExportDayCsv(_roster, _attendance, _date), $"考勤_{_date:yyyyMMdd}_全天.csv");
        SetStatus($"已导出 {_date:yyyy-MM-dd} 全天 {n} 节考勤");
    }

    void OpenAttendanceHistory() => OpenRecordManager();

    // =====================================================================
    // 设置 / 导入 / 导出 / 对照落位
    // =====================================================================

    /// <summary>按导入的表格 / 图片中的学生姓名位置排座（自动备份；覆盖主阵列 + 识别到的加座格 / 讲台侧加座，不删名单）。</summary>
    void OpenChartImport() => RunChartImport(null, false);

    /// <summary>⑤ 座位表版（导入与排座窗）：预选文件后打开同一按位置排座向导。</summary>
    void OpenChartImportFrom(string path, bool image) => RunChartImport(path, image);

    void RunChartImport(string? preloadPath, bool image)
    {
        var dlg = new SeatChartImportDialog(OwnerWin, _roster, _seating, SeatExchangeDialogs.CanConfigureOcrKeys);
        if (!string.IsNullOrWhiteSpace(preloadPath)) dlg.PreloadFile(preloadPath!, image);
        bool ok = dlg.ShowDialog() == true;
        ApplyChartImportDialog(dlg, ok);
    }

    /// <summary>
    /// 按位置排座向导关闭后的处理：确认写入；若用户没确认，但向导里在云端识别隐私告知选了「不用，改对照落位」，
    /// 则带所选图片直接进入「图片版对照落位」（点座位格 → 从本地名单挑人落位）。
    /// </summary>
    internal void ApplyChartImportDialog(SeatChartImportDialog dlg, bool ok)
    {
        if (!ok || dlg.Result == null || dlg.Result.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(dlg.CompareFallbackImage))
                EnterCompareMode(dlg.CompareFallbackImage!);
            return;
        }
        // 导入向导里选了别班：先切到目标班的座位表（无数据时建空表）；原班数据完整保留
        string curKey = SeatStore.NormClassKey(string.IsNullOrWhiteSpace(_roster.ClassKey) ? _roster.ClassName : _roster.ClassKey);
        string targetKey = SeatStore.NormClassKey(dlg.TargetClassKey);
        if (targetKey.Length > 0 && !string.Equals(targetKey, curKey, StringComparison.Ordinal))
        {
            if (!SeatStore.SwitchClass(targetKey, dlg.TargetClassName, createIfMissing: true))
            {
                MessageBox.Show(OwnerWin, $"无法切换到目标班级「{dlg.TargetClassName}」：本机锁定班级或写盘失败，本次未写入。",
                    "按表格 / 图片位置排座", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _lastBackup = "";
            _pendingStudentId = "";
            _pickedCells.Clear();
            _editMode = false;
            _compareMode = false;
            _reviewDraft = "";
            _expandedCard = -1;
            ReloadFromDisk();
        }
        BackupBeforeOverwrite("按表格/图片位置排座前");
        var newStudents = dlg.NewStudents ?? new List<SeatStudent>();
        // C3：校对确认的新学生先并入座位表名单（取消校对时不会走到这里，名单保持原样）
        foreach (var st in newStudents)
        {
            if (st == null || string.IsNullOrWhiteSpace(st.StudentId)) continue;
            if (_roster.Students.Any(x => string.Equals(x.StudentId, st.StudentId, StringComparison.Ordinal))) continue;
            _roster.Students.Add(st);
        }
        int placed = ApplyChartPlacements(dlg.Result);
        Save(newStudents.Count > 0 ? $"按位置排座 {placed} 人（新建名单 {newStudents.Count} 人）" : $"按位置排座 {placed} 人");
        string wbErr = "";
        int written = newStudents.Count > 0 && dlg.WriteBackMainRoster ? WriteNewSeatStudentsToRosterBook(newStudents, out wbErr) : 0;
        RenderAll();
        string msg = $"按表格/图片位置排座完成：落位 {placed} 人";
        if (newStudents.Count > 0)
        {
            msg += $"，新建名单 {newStudents.Count} 人";
            if (dlg.WriteBackMainRoster)
                msg += written > 0 ? $"（已同步主花名册 {written} 人）"
                    : (wbErr.Length > 0 ? $"（主花名册回写失败：{wbErr}）" : "（主花名册已有，无需新增）");
            else msg += "（未回写主花名册）";
        }
        SetStatus(msg + "（已自动备份，可点「撤销」）");
    }

    /// <summary>C3：把按位置排座新建的座位表学生写回主花名册（按班级对齐；同名同班跳过）。返回实际写入人数。</summary>
    int WriteNewSeatStudentsToRosterBook(List<SeatStudent> newStudents, out string error)
    {
        error = "";
        if (newStudents == null || newStudents.Count == 0) return 0;
        try
        {
            var book = ScheduleCore.Roster.ClassRosterStore.Load();
            string cls = ScheduleCore.Roster.ClassRosterService.NormClass(
                string.IsNullOrWhiteSpace(_roster.ClassKey) ? _roster.ClassName : _roster.ClassKey);
            var inc = new List<ScheduleCore.Roster.RosterIncomingStudent>();
            foreach (var st in newStudents)
            {
                if (st == null || string.IsNullOrWhiteSpace(st.Name)) continue;
                inc.Add(new ScheduleCore.Roster.RosterIncomingStudent
                {
                    StudentId = st.StudentId ?? "", Name = st.Name, StudentNo = st.StudentNo ?? "",
                    ClassKey = cls, Source = ScheduleCore.Roster.RosterConst.SourceSeat
                });
            }
            if (inc.Count == 0) return 0;
            var diff = ScheduleCore.Roster.ClassRosterService.BuildDiff(book, inc,
                ScheduleCore.Roster.RosterConst.SourceSeat, cls.Length > 0 ? cls : null, null);
            var (a, r, u, sk) = ScheduleCore.Roster.ClassRosterService.ApplyDiff(book, diff,
                ScheduleCore.Roster.RosterConst.SourceSeat, false);
            if (a + r + u > 0)
            {
                if (!ScheduleCore.Roster.ClassRosterStore.Save(book, true))
                {
                    error = ScheduleCore.Services.Store.LastWriteError ?? "保存失败";
                    return 0;
                }
            }
            return a + r + u;
        }
        catch (Exception ex) { error = ex.Message; return 0; }
    }

    /// <summary>把向导结果写入座位：先补标需要的加座格，再重排主阵列与识别到的加座带 / 讲台侧加座；一人一座，不删名单。</summary>
    internal int ApplyChartPlacements(IReadOnlyList<SeatChartPlacement> places)
    {
        // 1. 需要补标的加座格先标上并重建座槽（只补标，不改网格尺寸与加座带开关）
        bool markedAny = false;
        foreach (var p in places.Where(p => p.NeedsMark && p.Kind == "band"))
        {
            int gr = p.Row, gc = _seating.ExtraLeftCols + p.Col;
            if (SeatService.IsBandCell(_seating, gr, gc) && !SeatService.IsExtraMarked(_seating, gr, gc)
                && SeatService.SetExtraBandMark(_seating, gr, gc, true, out _))
                markedAny = true;
        }
        if (markedAny) SeatService.SyncExtraZoneCells(_seating);

        // 2. 解析目标座槽（主阵列 / 已标加座带 / 讲台侧加座）
        var targets = new List<(SeatChartPlacement P, SeatCell Cell)>();
        foreach (var p in places)
        {
            SeatCell? cell = null;
            if (p.Kind == "zone")
            {
                var z = (_seating.ExtraZones ?? new()).FirstOrDefault(x => x.Anchor == p.Zone && !string.IsNullOrWhiteSpace(x.Id));
                if (z != null && p.Slot >= 1 && p.Slot <= (z.Slots?.Count ?? 0))
                    cell = SeatService.CellOf(_seating, $"ex:{z.Id}:{p.Slot}");
            }
            else
            {
                int gr = p.Row, gc = _seating.ExtraLeftCols + p.Col;
                if (SeatService.IsMainCell(_seating, gr, gc) || SeatService.IsExtraMarked(_seating, gr, gc))
                    cell = SeatService.CellOf(_seating, SeatService.CellIndex(_seating, gr, gc));
            }
            if (cell != null) targets.Add((p, cell));
        }

        // 3. 主阵列整片重排：先清主阵列旧座位；加座带 / 讲台侧目标槽的旧占用也清掉（学生回未排座，不删名单）
        foreach (var c in _seating.Cells.Where(c => c.Row >= 0 && SeatService.IsMainCell(_seating, c.Row, c.Col)))
            c.StudentId = null;
        foreach (var (p, cell) in targets.Where(t => t.P.Kind != "main"))
            cell.StudentId = null;

        int placed = 0;
        foreach (var (p, cell) in targets)
        {
            // 一人一座：若该生此前在别处（旧加座 / 讲台槽），先清旧位
            foreach (var c in _seating.Cells.Where(c => c.StudentId == p.StudentId)) c.StudentId = null;
            cell.StudentId = p.StudentId;
            placed++;
        }
        return placed;
    }

    internal int DiagApplyChartPlacements(List<SeatChartPlacement> places) => ApplyChartPlacements(places);
    bool AskReviewSettings()
    {
        var dlg = new SeatSettingsDialog(_settings, SeatExchangeDialogs.CanConfigureOcrKeys, _roster) { Owner = OwnerWin };
        if (dlg.ShowDialog() != true) return false;
        // r348：保存设置落盘（原实现只在内存里改 _st，直到下一次保存动作才写盘）
        SeatStore.SaveSettings(_settings);
        return true;
    }

    void OpenImport()
    {
        bool canConfigOcr = SeatExchangeDialogs.CanConfigureOcrKeys;
        var res = SeatExchangeDialogs.AskImport(OwnerWin, _settings, canConfigOcr);
        if (res == null) return;
        ApplyImportResult(res);
    }

    /// <summary>处理「导入与排座」结果；Kind=compare = 在云端识别告知里选「不用，改对照落位」→ 带图进入图片对照落位。</summary>
    internal void ApplyImportResult(SeatImportResult res)
    {
        if (res == null) return;
        if (res.Kind == "compare")
        {
            EnterCompareMode(string.IsNullOrWhiteSpace(res.ImagePath) ? res.FileName : res.ImagePath);
            return;
        }
        if (res.Kind == "chart")
        {
            OpenChartImportFrom(res.FileName, res.ChartIsImage);
            return;
        }
        if (res.Kind == "ocrprefill")
        {
            _prefill = SeatOcrPrefillStore.Load();
            RenderAll();
            SetStatus(_prefill.Items.Count > 0
                ? $"OCR 候选已写入预填层（{_prefill.Items.Count} 条待确认，未写入正式座位）：调整座位时点预填格逐条采纳，或点顶部卡片「全部写入座位」；也可「清空预填」"
                : "本次未写入 OCR 预填候选");
            return;
        }
        if (res.Kind == "roster")
        {
            var (merged, diff) = SeatService.MergeRoster(_roster, res.Students, _roster.ClassName, res.FileName);
            var msg = $"名单合并预览（{res.FileName}）：\n{diff.Summary}\n\n"
                    + string.Join("\n", diff.Items.Take(12).Select(i => $"· {i.Kind} {i.Text} {i.Detail}"))
                    + "\n\n确认写入本机名单？转出学生默认保留档案，可恢复。";
            if (MessageBox.Show(OwnerWin, msg, "名单更新合并预览", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            BackupBeforeOverwrite("名单合并前");
            _roster.Students = merged.Students;
            _roster.Imports = merged.Imports;
            Save("名单合并");
            _pendingStudentId = "";
            _pickedCells.Clear();
            int seatedMain = _seating.Cells.Count(c => c.Row >= 0 && !c.Index.StartsWith("ex:", StringComparison.Ordinal)
                                                       && !string.IsNullOrWhiteSpace(c.StudentId));
            var unseatedNow = UnseatedStudents();
            if (_roster.ActiveStudents.Count > 0 && seatedMain == 0)
            {
                // 导入后直接引导排座：自动一键 or 手动点选
                RenderAll();
                bool auto = MessageBox.Show(OwnerWin,
                    $"名单已导入：在读 {_roster.ActiveStudents.Count} 人。\n\n是否按名单顺序一键排座？\n"
                    + $"（{_seating.Rows} 排 × {_seating.Cols} 列，从第 1 排左到右依次落位；之后可点选交换 / 拖拽两人、两组、两列、两行对调，可一步撤销）\n\n"
                    + "选「否」进入手动排座：右侧点未排座学生 → 再点座位格落位。",
                    "名单已导入 · 下一步排座", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.Yes) == MessageBoxResult.Yes;
                if (auto) AutoArrangeSeats(false);
                else
                {
                    _editMode = true; _compareMode = false; _mode = "seat";
                    RenderAll();
                    SetStatus($"名单已导入 · 未排座 {unseatedNow.Count} 人：点右侧学生 → 再点座位格落位（或点「按名单顺序一键排座」）");
                }
            }
            else if (unseatedNow.Count > 0)
            {
                // 已有座位时只合并名单，不破坏原座位；提示未排座人数并进入编辑便于补给新同学
                _editMode = true; _mode = "seat"; _compareMode = false;
                RenderAll();
                SetStatus($"名单已更新 · 还需为 {unseatedNow.Count} 名未排座学生落位（右侧点学生 → 点座位格）");
            }
            else
            {
                RenderAll();
                SetStatus("名单已更新，全部在读学生均已排座");
            }
        }
        else if (res.Kind == "seatpackage" && res.Package != null)
        {
            // U 盘 .cbseat 与 BoardSync 座位包订单共用同一个 SeatPackageApplier（校验 / 差异 / 备份 / 覆盖）
            // 教室机：本机锁定班级是唯一权威；教师机 / 办公室机：座位包按包内班级落到对应班级分库（必要时先切班）
            bool classroom = BoardSyncService.IsClassroomMachine;
            string locked = BoardSyncService.LockedClassKey();
            string expect = classroom ? locked : "";
            var (okV, errV) = SeatPackageApplier.Validate(res.Package, expect);
            if (!okV)
            {
                MessageBox.Show(OwnerWin, errV, "座位包校验", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!classroom)
            {
                string pkgKey = SeatStore.NormClassKey(!string.IsNullOrWhiteSpace(res.Package.ClassKey) ? res.Package.ClassKey : res.Package.ClassName);
                string curKey = SeatStore.NormClassKey(string.IsNullOrWhiteSpace(_roster.ClassKey) ? _roster.ClassName : _roster.ClassKey);
                if (pkgKey.Length > 0 && !string.Equals(pkgKey, curKey, StringComparison.Ordinal))
                {
                    if (!SeatStore.SwitchClass(pkgKey, res.Package.ClassName, createIfMissing: true))
                    {
                        MessageBox.Show(OwnerWin, $"无法切换到座位包所属班级「{res.Package.ClassName}」：本机锁定班级或写盘失败。",
                            "座位包校验", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    _lastBackup = "";
                    _pendingStudentId = "";
                    _pickedCells.Clear();
                    _editMode = false;
                    _compareMode = false;
                    _reviewDraft = "";
                    _expandedCard = -1;
                    ReloadFromDisk();
                }
            }
            if (!SeatExchangeDialogs.ConfirmSeatPackage(OwnerWin, _roster, _seating, _groups, res.Package, out var diff)) return;
            var (ok, err, appliedDiff, backupName) = SeatPackageApplier.Apply(res.Package, expect, "座位包覆盖前（U 盘）");
            if (!ok)
            {
                MessageBox.Show(OwnerWin, err, "应用座位包", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _lastBackup = backupName;
            SeatOcrPrefillStore.Clear();
            ReloadFromDisk();
            SetStatus($"已应用座位包：{appliedDiff?.Summary ?? diff.Summary} · 可点「撤销」一步回退");
        }
    }

    void OpenCompareMode()
    {
        var dlg = new OpenFileDialog { Title = "选择图片版座位表（仅本机读取，零联网）", Filter = "图片 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg" };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        EnterCompareMode(dlg.FileName);
    }

    /// <summary>带指定图片进入「图片版对照落位」（不弹选图框）：原图只读垫底，点座位格 → 从本地名单挑人落位。</summary>
    internal void EnterCompareMode(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            MessageBox.Show(OwnerWin, "找不到座位表图片：" + (imagePath ?? ""), "图片版对照落位",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _compareImage = imagePath;
        _compareMode = true;
        _editMode = false;
        _mode = "seat";
        _pendingStudentId = "";
        _pickedCells.Clear();
        RenderAll();
        SetStatus("对照落位：点座位格 → 从本地名单挑人落位；识别预填为应急可选项");
    }

    internal bool DiagCompareMode => _compareMode;
    internal string DiagCompareImage => _compareImage ?? "";

    void OpenExportMenu(Button anchor)
    {
        var menu = new ContextMenu();
        void Item(string text, Action act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        Item("导出名单文件（.cbroster，不含成绩）", () =>
        {
            var dlg = new SaveFileDialog { Filter = "名单文件 (*.cbroster)|*.cbroster", FileName = $"名单_{_roster.ClassName}_{DateTime.Today:yyyyMMdd}.cbroster" };
            if (dlg.ShowDialog(OwnerWin) == true)
            {
                var f = SeatService.BuildRosterExchange(_roster, _roster.ClassName);
                if (SeatStore.WriteRosterExchange(dlg.FileName, f)) SetStatus("已导出名单文件：" + dlg.FileName);
            }
        });
        Item("导出座位包（.cbseat，U 盘兜底）", () =>
        {
            var dlg = new SaveFileDialog { Filter = "座位包 (*.cbseat)|*.cbseat", FileName = $"座位包_{_roster.ClassName}_{DateTime.Today:yyyyMMdd}.cbseat" };
            if (dlg.ShowDialog(OwnerWin) == true)
            {
                var p = SeatService.BuildSeatPackage(_roster, _seating, _groups, _roster.ClassName, _roster.ClassKey, EditorSnapshot());
                if (SeatStore.WriteSeatPackage(dlg.FileName, p)) SetStatus("已导出座位包：" + dlg.FileName);
            }
        });
        Item("导出本节考勤 CSV", () => ExportCurrentSession());
        Item("导出全天考勤 CSV", () => ExportDayAttendance());
        Item("导出本周考勤 CSV（自然周）", () => ExportAttendanceRange("week"));
        Item("导出本月考勤 CSV（自然月）", () => ExportAttendanceRange("month"));
        Item("导出自定义日期考勤 CSV…", () => ExportAttendanceRange("custom"));
        Item("导出本周点评 CSV（自然周）", () => ExportReviewsRange("week"));
        Item("导出本月点评 CSV（自然月）", () => ExportReviewsRange("month"));
        Item("导出自定义日期点评 CSV…", () => ExportReviewsRange("custom"));
        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    void SaveCsv(string csv, string fileName)
    {
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = fileName };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, "\uFEFF" + csv, new UTF8Encoding(false));
            SetStatus("已导出：" + dlg.FileName);
        }
        catch (Exception ex) { MessageBox.Show(OwnerWin, "导出失败：" + ex.Message, "导出"); }
    }
}

/// <summary>两字段简单输入弹窗（新增学生）。</summary>
internal class PromptDialog : Window
{
    readonly TextBox _v1 = new() { Height = 30, Padding = new Thickness(8, 4, 8, 4) };
    readonly TextBox _v2 = new() { Height = 30, Padding = new Thickness(8, 4, 8, 4) };
    public string Value1 => _v1.Text;
    public string Value2 => _v2.Text;
    public void SetValue1(string v1, string v2 = "") { _v1.Text = v1; _v2.Text = v2; }

    public PromptDialog(string title, string label1, string? label2 = null)
    {
        SeatUi.SetupWindow(this, title, 380, string.IsNullOrEmpty(label2) ? 215 : 270);
        ResizeMode = ResizeMode.NoResize;
        var p = new StackPanel { Margin = new Thickness(18, 14, 18, 12) };
        p.Children.Add(SeatUi.Lbl(title, 16, true));
        p.Children.Add(SeatUi.Lbl(label1, 12, false, SeatUi.Muted, margin: new Thickness(0, 8, 0, 3)));
        p.Children.Add(_v1);
        if (!string.IsNullOrEmpty(label2))
        {
            p.Children.Add(SeatUi.Lbl(label2, 12, false, SeatUi.Muted, margin: new Thickness(0, 8, 0, 3)));
            p.Children.Add(_v2);
        }
        var ok = SeatUi.Btn("确定", 30, true, 18);
        var cancel = SeatUi.Btn("取消", 30, pad: 18);
        ok.Click += (_, _) => DialogResult = true;
        cancel.Click += (_, _) => DialogResult = false;
        p.Children.Add(SeatUi.DialogFooter(ok, cancel));
        Content = p;
    }
}

/// <summary>点评设置（r348）：评价方案（标签权重 / 默认分）管理、展示与轮播、随机不重复、抽人权重、腾讯云 OCR 配置入口。</summary>
internal class SeatSettingsDialog : Window
{
    sealed class TagRow
    {
        public TextBox Name = new();
        public TextBox Weight = new();
    }

    readonly SeatSettings _st;
    readonly bool _isAdmin;
    readonly SeatRoster? _roster;
    // r348：评价方案在副本上编辑，点「保存设置」才写回 _st（点取消不丢失原方案）
    readonly List<ReviewScheme> _schemes = new();
    string _activeId = "";
    StackPanel? _schemeHost;
    TextBox? _tbSchemePraise;
    TextBox? _tbSchemeRemind;
    readonly List<TagRow> _praiseRows = new();
    readonly List<TagRow> _remindRows = new();
    bool _suppressSchemeChange;

    ReviewScheme CurScheme => _schemes.FirstOrDefault(s => s.Id == _activeId) ?? _schemes[0];

    public SeatSettingsDialog(SeatSettings st, bool isAdmin, SeatRoster? roster = null)
    {
        _st = st; _isAdmin = isAdmin; _roster = roster;
        var act = SeatService.EnsureActiveReviewScheme(_st);
        foreach (var s in _st.ReviewSchemes) _schemes.Add(CloneScheme(s));
        _activeId = act.Id;

        SeatUi.SetupWindow(this, "点评设置", 620, 780);
        ResizeMode = ResizeMode.NoResize;
        Height = Math.Min(800, Math.Max(540, SystemParameters.WorkArea.Height - 40));
        var p = new StackPanel { Margin = new Thickness(18, 14, 18, 12) };
        p.Children.Add(SeatUi.Lbl("点评与展示设置", 16, true));

        // ===== r348：评价方案（标签 + 标签权重 + 默认分，可保存多套切换） =====
        p.Children.Add(SeatUi.Lbl("评价方案（按标签赋权重，可保存多套切换）", 12.5, true, SeatUi.Ink, margin: new Thickness(0, 10, 0, 4)));
        _schemeHost = new StackPanel();
        p.Children.Add(_schemeHost);
        RebuildSchemeArea();
        p.Children.Add(SeatUi.Lbl($"值日班干部岗位关键词（v1 预留）：{_st.DutyCadreKeywords}", 11, false, SeatUi.Hint, margin: new Thickness(0, 10, 0, 0)));

        var cbNoRepeat = new CheckBox { Content = "随机本轮不重复（默认开，可设置允许重复）", IsChecked = _st.RandomNoRepeat, Margin = new Thickness(0, 10, 0, 4), FontSize = 12.5, Cursor = Cursors.Hand };
        var cbCarousel = new CheckBox { Content = "展示窗自动轮播", IsChecked = _st.CarouselSeconds > 0, FontSize = 12.5, Cursor = Cursors.Hand, Margin = new Thickness(0, 6, 0, 4) };
        var tbSeconds = new TextBox { Text = _st.CarouselSeconds.ToString(), Width = 60, Height = 28 };
        var cbLeaderboard = new CheckBox { Content = "展示窗显示小组表扬榜（默认关）", IsChecked = _st.ShowGroupLeaderboard, FontSize = 12.5, Cursor = Cursors.Hand, Margin = new Thickness(0, 6, 0, 4) };
        // r342：抽人加权系数（组内编号倍率 + 个人倍率 + 少抽优先纠偏）
        p.Children.Add(new Border { Height = 1, Background = SeatUi.Line, Margin = new Thickness(0, 10, 0, 8) });
        p.Children.Add(SeatUi.Lbl("展示与抽人", 12.5, true, SeatUi.Ink));
        p.Children.Add(cbNoRepeat);
        p.Children.Add(cbCarousel);
        p.Children.Add(SeatUi.Row(SeatUi.Lbl("轮播秒数", 12), tbSeconds, SeatUi.Lbl("今日全天表扬 · 只展示表扬，提醒不上墙", 11, false, SeatUi.Muted, margin: new Thickness(12, 0, 0, 0))));
        p.Children.Add(cbLeaderboard);

        p.Children.Add(SeatUi.Lbl("抽人权重（1 = 不变；<1 少抽中，>1 多抽中，范围 0.1~10）", 12, true, SeatUi.Ink, margin: new Thickness(0, 8, 0, 0)));
        var tierBoxes = new List<TextBox>();
        var tierRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 2) };
        for (int t = 1; t <= 6; t++)
        {
            string key = t.ToString();
            double cur = _st.DrawTierWeights != null && _st.DrawTierWeights.TryGetValue(key, out double tv) && tv > 0 ? tv : 1.0;
            tierRow.Children.Add(SeatUi.Lbl($"{t}号", 12, false, SeatUi.Muted, margin: new Thickness(t == 1 ? 0 : 8, 0, 4, 0)));
            var tb = new TextBox { Text = cur.ToString("0.##"), Width = 44, Height = 26, FontSize = 12.5 };
            tierRow.Children.Add(tb);
            tierBoxes.Add(tb);
        }
        p.Children.Add(tierRow);
        p.Children.Add(SeatUi.Lbl("组内编号来自「分组方案」（1 号最强）；未分组学生不受层次倍率影响。", 11, false, SeatUi.Hint, margin: new Thickness(0, 2, 0, 4)));
        var cbRebalance = new CheckBox
        {
            Content = "少抽优先：本轮已抽过者权重按 1/(1+已抽次数) 递减（默认开）",
            IsChecked = _st.DrawRebalance, FontSize = 12.5, Cursor = Cursors.Hand, Margin = new Thickness(0, 2, 0, 6)
        };
        p.Children.Add(cbRebalance);
        var bPersonal = SeatUi.Btn("个人倍率…（个别学生更多 / 更少机会）", 28, pad: 10);
        bPersonal.HorizontalAlignment = HorizontalAlignment.Left;
        bPersonal.IsEnabled = _roster != null;
        bPersonal.Click += (_, _) => { if (_roster != null) SeatWeightDialog.Ask(this, _st, _roster); };
        p.Children.Add(bPersonal);

        var cbOcr = new CheckBox
        {
            Content = "启用云端 OCR 识别预填（默认关；仅应急时显式点击才调用）",
            IsChecked = _st.SeatOcrEnabled, FontSize = 12.5, Cursor = Cursors.Hand, Margin = new Thickness(0, 10, 0, 0)
        };
        p.Children.Add(cbOcr);
        var bOcr = SeatUi.Btn(_isAdmin ? "腾讯云 OCR 密钥配置（管理员 / 教师可改）" : "腾讯云 OCR 密钥（只读查看）", 28, pad: 10);
        bool ocrCanEdit = _isAdmin;
        bOcr.Margin = new Thickness(0, 8, 0, 0);
        bOcr.Click += (_, _) => SeatExchangeDialogs.AskOcrKeyConfig(this, ocrCanEdit);
        p.Children.Add(bOcr);

        var ok = SeatUi.Btn("保存设置", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.Click += (_, _) =>
        {
            CollectScheme();
            _st.ReviewSchemes = _schemes;
            _st.ActiveReviewSchemeId = _activeId;
            SeatService.EnsureActiveReviewScheme(_st);   // 规范化方案并同步兼容镜像字段（PraiseWeight / QuickTags）
            _st.RandomNoRepeat = cbNoRepeat.IsChecked == true;
            _st.CarouselSeconds = cbCarousel.IsChecked == true && int.TryParse(tbSeconds.Text, out int sec) ? Math.Max(2, sec) : 0;
            _st.ShowGroupLeaderboard = cbLeaderboard.IsChecked == true;
            _st.SeatOcrEnabled = cbOcr.IsChecked == true;
            var tw = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int t = 1; t <= 6; t++)
            {
                if (!double.TryParse(tierBoxes[t - 1].Text.Trim(), out double v)) continue;
                v = SeatR342.ClampWeight(v);
                if (Math.Abs(v - 1.0) > 1e-9) tw[t.ToString()] = v;
            }
            _st.DrawTierWeights = tw;
            _st.DrawRebalance = cbRebalance.IsChecked == true;
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        // r348：保存按钮固定窗底（方案 / 标签行多时上方滚动，不必滚到底才能保存）
        var footer = SeatUi.DialogFooter(ok, cancel);
        footer.Margin = new Thickness(18, 6, 18, 12);
        var dlgBg = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        footer.Background = dlgBg;
        var dock = new DockPanel { Background = dlgBg };
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = p
        });
        Content = dock;
    }

    static ReviewScheme CloneScheme(ReviewScheme s) => new()
    {
        Id = s.Id, Name = s.Name, PraiseWeight = s.PraiseWeight, RemindWeight = s.RemindWeight,
        PraiseTags = s.PraiseTags.ToList(), RemindTags = s.RemindTags.ToList(),
        PraiseTagWeights = new Dictionary<string, int>(s.PraiseTagWeights, StringComparer.Ordinal),
        RemindTagWeights = new Dictionary<string, int>(s.RemindTagWeights, StringComparer.Ordinal)
    };

    void RebuildSchemeArea()
    {
        if (_schemeHost == null || _schemes.Count == 0) return;
        _schemeHost.Children.Clear();
        _praiseRows.Clear(); _remindRows.Clear();
        _tbSchemePraise = null; _tbSchemeRemind = null;
        var cur = CurScheme;

        // 方案选择行：下拉 + 新建 / 重命名 / 删除
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lab = SeatUi.Lbl("方案", 12, false, SeatUi.Muted, margin: new Thickness(0, 0, 6, 0));
        lab.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(lab, 0); row.Children.Add(lab);
        _suppressSchemeChange = true;
        var cmb = new ComboBox
        {
            ItemsSource = _schemes.Select(s => s.Name).ToList(),
            SelectedIndex = Math.Max(0, _schemes.FindIndex(s => s.Id == _activeId)),
            Height = 28, FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cmb.SelectionChanged += (_, _) =>
        {
            if (_suppressSchemeChange || cmb.SelectedIndex < 0 || cmb.SelectedIndex >= _schemes.Count) return;
            string id = _schemes[cmb.SelectedIndex].Id;
            if (id == _activeId) return;
            CollectScheme();
            _activeId = id;
            RebuildSchemeArea();
        };
        _suppressSchemeChange = false;
        Grid.SetColumn(cmb, 1); row.Children.Add(cmb);
        var bNew = SeatUi.BtnKind("新建", 26, "soft", 8, 6, 11.5);
        bNew.Margin = new Thickness(6, 0, 0, 0);
        bNew.ToolTip = "新建评价方案（复制当前方案的标签与权重，再按需修改）";
        bNew.Click += (_, _) => NewScheme();
        Grid.SetColumn(bNew, 2); row.Children.Add(bNew);
        var bRen = SeatUi.BtnKind("重命名", 26, "link", 4, 6, 11.5);
        bRen.ToolTip = "重命名当前评价方案";
        bRen.Click += (_, _) => RenameScheme();
        Grid.SetColumn(bRen, 3); row.Children.Add(bRen);
        var bDel = SeatUi.BtnKind("删除", 26, "link", 4, 6, 11.5);
        bDel.IsEnabled = _schemes.Count > 1;
        bDel.ToolTip = _schemes.Count > 1 ? "删除当前评价方案（历史点评保留，只删配置）" : "至少保留一套评价方案";
        bDel.Click += (_, _) => DeleteScheme();
        Grid.SetColumn(bDel, 4); row.Children.Add(bDel);
        _schemeHost.Children.Add(row);
        _schemeHost.Children.Add(SeatUi.Lbl(
            "切换方案后：点评面板的标签与权重立即按该方案执行；历史得分按当前方案重算。",
            10.5, false, SeatUi.Hint, wrap: TextWrapping.Wrap, margin: new Thickness(0, 0, 0, 6)));

        // 未选标签时的默认分
        _schemeHost.Children.Add(SeatUi.Lbl("未选标签（或标签未设权重）时的默认分，填 1~10：", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 2, 0, 3)));
        _tbSchemePraise = new TextBox { Text = cur.PraiseWeight.ToString(), Width = 52, Height = 26, FontSize = 12.5, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        _tbSchemeRemind = new TextBox { Text = Math.Abs(cur.RemindWeight).ToString(), Width = 52, Height = 26, FontSize = 12.5, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        _schemeHost.Children.Add(SeatUi.Row(
            SeatUi.Lbl("表扬 +", 12), _tbSchemePraise,
            SeatUi.Lbl("提醒 −", 12, margin: new Thickness(16, 0, 0, 0)), _tbSchemeRemind));

        // 标签与权重
        _schemeHost.Children.Add(SeatUi.Lbl("表扬标签与权重（填 1~10：点该标签记表扬时自动 +该分）", 11.5, true, SeatUi.Success, margin: new Thickness(0, 8, 0, 4)));
        BuildTagEditor(cur.PraiseTags, cur.PraiseTagWeights, _praiseRows, true, cur.PraiseWeight);
        _schemeHost.Children.Add(SeatUi.Lbl("提醒标签与权重（填 1~10：点该标签记提醒时自动 −该分）", 11.5, true, SeatUi.Warn, margin: new Thickness(0, 8, 0, 4)));
        BuildTagEditor(cur.RemindTags, cur.RemindTagWeights, _remindRows, false, cur.RemindWeight);
    }

    void BuildTagEditor(List<string> tags, Dictionary<string, int> weights, List<TagRow> rows, bool praise, int defaultW)
    {
        foreach (var t in tags)
        {
            int w = weights.TryGetValue(t, out int v) && v != 0 ? Math.Abs(v) : Math.Abs(defaultW);
            var tr = new TagRow();
            tr.Name.Text = t;
            tr.Weight.Text = (w == 0 ? 1 : w).ToString();
            rows.Add(tr);
            _schemeHost!.Children.Add(BuildTagRowControl(tr, rows, praise));
        }
        var add = SeatUi.BtnKind(praise ? "＋ 添加表扬标签" : "＋ 添加提醒标签", 26, "soft", 8, 6, 11.5);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(0, 2, 0, 0);
        add.Click += (_, _) =>
        {
            var tr = new TagRow();
            tr.Name.Text = "新标签" + (rows.Count + 1);
            int sw = Math.Abs(praise ? CurScheme.PraiseWeight : CurScheme.RemindWeight);
            tr.Weight.Text = (sw == 0 ? 1 : sw).ToString();
            rows.Add(tr);
            CollectScheme();
            RebuildSchemeArea();
        };
        _schemeHost!.Children.Add(add);
    }

    UIElement BuildTagRowControl(TagRow tr, List<TagRow> rows, bool praise)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tr.Name.Width = 170; tr.Name.Height = 26; tr.Name.FontSize = 12.5; tr.Name.Padding = new Thickness(6, 2, 6, 2);
        tr.Name.VerticalContentAlignment = VerticalAlignment.Center; tr.Name.HorizontalAlignment = HorizontalAlignment.Left;
        tr.Name.ToolTip = praise ? "表扬标签名" : "提醒标签名";
        Grid.SetColumn(tr.Name, 0); g.Children.Add(tr.Name);
        var sign = SeatUi.Lbl(praise ? "+" : "−", 12.5, true, praise ? SeatUi.Success : SeatUi.Warn, margin: new Thickness(6, 0, 4, 0));
        sign.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(sign, 1); g.Children.Add(sign);
        tr.Weight.Width = 46; tr.Weight.Height = 26; tr.Weight.FontSize = 12.5; tr.Weight.TextAlignment = TextAlignment.Center;
        tr.Weight.VerticalContentAlignment = VerticalAlignment.Center;
        tr.Weight.ToolTip = "该标签每条的分值（1~10）";
        Grid.SetColumn(tr.Weight, 2); g.Children.Add(tr.Weight);
        var bDel = SeatUi.BtnKind("×", 24, "link", 2, 6, 13);
        bDel.VerticalAlignment = VerticalAlignment.Center;
        bDel.Margin = new Thickness(6, 0, 0, 0);
        bDel.ToolTip = "删除该标签";
        bDel.Click += (_, _) =>
        {
            rows.Remove(tr);
            CollectScheme();
            RebuildSchemeArea();
        };
        Grid.SetColumn(bDel, 3); g.Children.Add(bDel);
        return g;
    }

    void CollectScheme()
    {
        if (_schemes.Count == 0) return;
        var cur = CurScheme;
        if (_tbSchemePraise != null && int.TryParse(_tbSchemePraise.Text.Trim(), out int pw) && pw >= 0)
            cur.PraiseWeight = Math.Clamp(pw, 0, 10);
        if (_tbSchemeRemind != null && int.TryParse(_tbSchemeRemind.Text.Trim(), out int rw) && rw >= 0)
            cur.RemindWeight = -Math.Clamp(rw, 0, 10);
        CollectTagRows(cur, _praiseRows, true);
        CollectTagRows(cur, _remindRows, false);
    }

    static void CollectTagRows(ReviewScheme cur, List<TagRow> rows, bool praise)
    {
        var tags = new List<string>();
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            string name = (r.Name.Text ?? "").Trim();
            if (name.Length == 0 || tags.Contains(name, StringComparer.Ordinal)) continue;
            int w = int.TryParse((r.Weight.Text ?? "").Trim(), out int v) ? Math.Abs(v) : 1;
            w = Math.Clamp(w == 0 ? 1 : w, 1, 10);
            tags.Add(name);
            map[name] = praise ? w : -w;
        }
        if (praise) { cur.PraiseTags = tags; cur.PraiseTagWeights = map; }
        else { cur.RemindTags = tags; cur.RemindTagWeights = map; }
    }

    void NewScheme()
    {
        CollectScheme();
        var cur = CurScheme;
        var dlg = new PromptDialog("新建评价方案", "方案名称（例如：常规课 / 复习课 / 实验课）") { Owner = this };
        dlg.SetValue1(cur.Name + " 副本");
        if (dlg.ShowDialog() != true) return;
        string name = (dlg.Value1 ?? "").Trim();
        if (name.Length == 0) name = "方案" + (_schemes.Count + 1);
        if (_schemes.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal))) name += " " + (_schemes.Count + 1);
        var copy = CloneScheme(cur);
        copy.Id = "rs_" + Guid.NewGuid().ToString("N")[..8];
        copy.Name = name;
        _schemes.Add(copy);
        _activeId = copy.Id;
        RebuildSchemeArea();
    }

    void RenameScheme()
    {
        CollectScheme();
        var cur = CurScheme;
        var dlg = new PromptDialog("重命名评价方案", "方案名称") { Owner = this };
        dlg.SetValue1(cur.Name);
        if (dlg.ShowDialog() != true) return;
        string name = (dlg.Value1 ?? "").Trim();
        if (name.Length == 0) return;
        cur.Name = name;
        RebuildSchemeArea();
    }

    void DeleteScheme()
    {
        if (_schemes.Count <= 1) return;
        CollectScheme();
        var cur = CurScheme;
        if (MessageBox.Show(this, $"删除评价方案「{cur.Name}」？\n历史点评不会删除，仅移除这套标签与权重配置。", "删除评价方案",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _schemes.Remove(cur);
        _activeId = _schemes[0].Id;
        RebuildSchemeArea();
    }
}
