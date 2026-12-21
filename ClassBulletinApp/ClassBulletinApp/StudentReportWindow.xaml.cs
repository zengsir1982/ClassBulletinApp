using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using ScheduleCore.Grades;

namespace ClassBulletinApp;

/// <summary>
/// 图 04 · 学生成长轨迹（v0.9）：历次成绩走势折线（本人 vs 班均）+ 各科得分率横条 + 2×2 指标 + 历次记录 + 辅导备注。
/// 数据来自 GradeGrowth（跨考次按姓名 + 考号关联）；备注按科任权限过滤（SubjectSeeOtherNotes）；只读写本机成绩册。
/// </summary>
public partial class StudentReportWindow : Window
{
    readonly GradeBook _book;
    readonly GradeStudent _stu;
    readonly GradeExam _exam;
    readonly string _subject;
    readonly bool _isSubj;
    readonly string _mySub;
    readonly bool _seeAll;
    readonly Action? _saveBook;
    GrowthReport? _rep;
    string _noteId = "";

    static SolidColorBrush Br(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    public StudentReportWindow(GradeBook book, GradeStudent stu, GradeExam exam, string subject,
        bool isSubjectTeacher, string? mySubject, bool seeAllSubjects, Action? saveBook = null)
    {
        _book = book; _stu = stu; _exam = exam; _subject = GradeConst.NormSubject(subject);
        _isSubj = isSubjectTeacher; _mySub = mySubject ?? ""; _seeAll = seeAllSubjects; _saveBook = saveBook;
        InitializeComponent();
        NoteStatusCombo.ItemsSource = GradeConst.NoteStatuses;
        _rep = GradeGrowth.Build(book, stu, exam, _subject, isSubjectTeacher, _mySub, seeAllSubjects);
        Render();
    }

    static string ShortTitle(string t)
    {
        var v = (t ?? "").Trim();
        int p = v.IndexOf('（');
        if (p > 0) v = v[..p];
        p = v.IndexOf('(');
        if (p > 0) v = v[..p];
        return v.Length > 8 ? v[..8] : v;
    }

    static string CritText(GrowthReport r)
    {
        if (r.CriticalGroup.Length == 0) return "";
        if (r.CriticalGroup.StartsWith("冲 ", StringComparison.Ordinal))
        {
            var band = r.CriticalGroup[2..];
            return $"{r.CriticalGroup} · 距 {band} 线 {r.CriticalGap:0.##} 分";
        }
        return $"{r.Band} {r.CriticalGroup} · 超线 {r.CriticalGap:0.##} 分";
    }

    void Render()
    {
        if (_rep == null)
        {
            TxtName.Text = _stu.Name;
            TxtSubLine.Text = "没有可展示的成长轨迹（本场该科没有成绩单）。";
            return;
        }
        var r = _rep;
        TxtInitial.Text = string.IsNullOrWhiteSpace(r.Name) ? "?" : r.Name[..1];
        TxtName.Text = r.Name.Length > 0 ? r.Name : "（待重导）";
        TxtExamNo.Text = "考号 " + GradeConst.MaskExamNo(r.ExamNo) + "（脱敏）";
        TxtClass.Text = r.ClassKey;
        bool hasCrit = r.CriticalGroup.Length > 0;
        CritChip.Visibility = hasCrit ? Visibility.Visible : Visibility.Collapsed;
        TxtCrit.Text = CritText(r);

        // 副行：考试 · 科目 分数（等级）· 班内第 N 名（较上次 ↑/↓）· 连续 N 次上升
        string sub = $"{r.ExamTitle} · {r.Subject} " + (r.Score != null ? $"{r.Score:0.##} 分（{r.Band} 等）" : "未录 / 缺考");
        if (r.Rank > 0) sub += $" · 班内第 {r.Rank} 名（{r.RankN} 人中）";
        if (r.PrevRank != null && r.Rank > 0)
        {
            int d = r.PrevRank.Value - r.Rank;
            sub += d > 0 ? $" · 较上次 ↑ {d}" : d < 0 ? $" · 较上次 ↓ {-d}" : " · 较上次持平";
        }
        if (r.ConsecutiveRise > 0) sub += $" · 连续 {r.ConsecutiveRise} 次上升";
        TxtSubLine.Text = sub;

        // 2×2 指标
        TileScoreTitle.Text = $"本次{r.Subject}";
        TxtTileScoreVal.Text = r.Score != null ? $"{r.Score:0.##} 分 · {r.Band} 等" : "未录 / 缺考";
        TxtTileScoreSub.Text = hasCrit ? CritText(r) : (r.Rank > 0 ? $"满分 {r.FullScore:0.##} · 班排 {r.Rank} / {r.RankN}" : $"满分 {r.FullScore:0.##}");

        if (r.DeltaScore != null)
        {
            TxtTileDeltaVal.Text = $"{(r.DeltaScore > 0 ? "+" : "")}{r.DeltaScore:0.##} 分 {(r.DeltaScore > 0 ? "↑" : r.DeltaScore < 0 ? "↓" : "")}";
            TxtTileDeltaVal.Foreground = r.DeltaScore > 0 ? Br("#DC2626") : r.DeltaScore < 0 ? Br("#16A34A") : Br("#0F172A");
            TxtTileDeltaSub.Text = r.PrevRank != null && r.Rank > 0 ? $"名次 {r.PrevRank} → {r.Rank}" : $"上次 {r.PrevScore:0.##} 分";
        }
        else
        {
            TxtTileDeltaVal.Text = "—";
            TxtTileDeltaVal.Foreground = Br("#0F172A");
            TxtTileDeltaSub.Text = r.History.Count <= 1 ? "首次记录" : "上次缺考 / 未录";
        }
        TxtTileDeltaSub.Foreground = Br("#64748B");

        TxtTileBandVal.Text = r.BandChange.Length > 0 ? r.BandChange : (r.Band.Length > 0 ? $"保持 {r.Band} 等" : "—");
        TxtTileBandVal.Foreground = r.BandChange.Length > 0 ? Br("#1D4ED8") : Br("#0F172A");
        TxtTileBandSub.Text = r.ConsecutiveRise > 0 ? $"连续 {r.ConsecutiveRise} 次上升" : (r.DeltaScore != null ? "本次未延续上升" : "—");

        TxtTileWeakVal.Text = r.MostAttentionSubject.Length > 0 ? $"{r.MostAttentionSubject} {r.MostAttentionRate:0.0}%" : "—";
        TxtTileWeakSub.Text = r.MostAttentionSubject.Length > 0 ? $"低于个人均分 {r.MostAttentionGap:0.0} 分（个人均 {r.AvgRate:0.0}%）" : "—";
        TxtTileWeakSub.Foreground = r.MostAttentionSubject.Length > 0 && r.MostAttentionGap >= 10 ? Br("#D97706") : Br("#64748B");

        // 历次走势
        TxtHistoryNote.Text = "得分率（原始分 ÷ 满分，跨满分 / 跨统考与平时可比）";
        DrawChart();

        // 各科得分率
        TxtSubjHead.Text = $"{_exam.Title} · {r.SubjectRates.Count} 科横向对比（只读）· 个人平均 {r.AvgRate:0.0}%";
        var items = new List<SubjRateVm>();
        foreach (var s in r.SubjectRates)
        {
            bool cur = s.Subject == r.Subject;
            var brush = s.Weak ? Br("#D97706") : (cur ? Br("#1D4ED8") : Br("#6B8FD8"));
            string label = s.Subject + (cur ? (_isSubj ? "（我教）" : "（本次）") : "");
            items.Add(new SubjRateVm
            {
                Subject = label, RateText = $"{s.Rate:0.0}%",
                BarWidth = Math.Max(2, Math.Min(100, s.Rate)) / 100.0 * 296,
                BarBrush = brush, LabelWeight = cur ? FontWeights.Bold : FontWeights.Normal
            });
        }
        SubjRateItems.ItemsSource = items;
        TxtSubjTip.Text = BuildSubjectTip(r);

        // 历次记录（最近在上）
        TxtHistHead.Text = $"{r.Subject} · 满分 {r.FullScore:0.##}";
        HistoryItems.ItemsSource = r.History.AsEnumerable().Reverse().Select(p => new HistRowVm
        {
            ExamTitle = p.ExamTitle,
            ScoreText = p.Score != null ? $"{p.Score:0.##}" : "—",
            Band = p.Band.Length > 0 ? p.Band : "—",
            RankText = p.Rank != null ? $"第 {p.Rank} 名" : "—"
        }).ToList();

        // 辅导备注
        var latest = r.Notes.FirstOrDefault();
        NoteBox.Text = latest?.Text ?? "";
        NoteStatusCombo.SelectedItem = latest != null && GradeConst.NoteStatuses.Contains(latest.Status) ? latest.Status : "待跟进";
        _noteId = latest != null && latest.StudentId == _stu.Id ? latest.Id : "";
        TxtNoteState.Text = NoteStateText(r);
    }

    static string BuildSubjectTip(GrowthReport r)
    {
        if (r.SubjectRates.Count == 0) return "本场没有可对比的各科成绩（或科任只读自己这一科）。";
        var weak = r.SubjectRates.Where(x => x.Weak).OrderBy(x => x.Rate).ToList();
        string tail = "";
        if (r.CriticalGroup.Length > 0)
            tail = r.CriticalGroup == "守线" ? "→ 守线预警：先稳住基础题，别让已上线科目掉档。" : $"→ 推 {r.CriticalGroup}：先抓薄弱科的基础题即可跨线。";
        if (weak.Count > 0)
        {
            string more = r.MostAttentionGap >= 10
                ? $"低于个人平均 {r.AvgRate:0.0}% 约 10 个百分点以上"
                : $"低于个人平均 {r.AvgRate:0.0}%";
            return $"偏科提示：{string.Join("、", weak.Select(w => $"{w.Subject} {w.Rate:0.0}%"))} {more}；{r.BestSubject} {r.BestRate:0.0}% 为最强科。" + tail;
        }
        return $"各科较均衡：个人平均得分率 {r.AvgRate:0.0}%，最强科 {r.BestSubject} {r.BestRate:0.0}%。" + tail;
    }

    string NoteStateText(GrowthReport r)
    {
        if (r.Notes.Count == 0) return "状态：暂无备注 · 保存后加入辅导清单（默认「待跟进」）";
        var l = r.Notes[0];
        string hidden = _isSubj && !(_book.Settings.SubjectSeeOtherNotes) ? "（科任视角：仅展示本科 / 通用备注）" : "";
        return $"状态：{l.Status} · 已跟进 {r.Notes.Count} 次 · 最近 {l.UpdatedAt}（来源：{l.Source}）{hidden}";
    }

    void AddChild(UIElement el, double left, double top)
    {
        Canvas.SetLeft(el, left);
        Canvas.SetTop(el, top);
        ChartCanvas.Children.Add(el);
    }

    void DrawChart()
    {
        ChartCanvas.Children.Clear();
        if (_rep == null) return;
        var pts = _rep.History;
        if (pts.Count == 0)
        {
            AddChild(new TextBlock { Text = "还没有历次记录（这是第一次有成绩）。", FontSize = 12, Foreground = Br("#64748B") }, 12, 60);
            TxtChartFoot.Text = "";
            return;
        }
        double W = ChartCanvas.Width, H = ChartCanvas.Height;
        double left = 40, right = 18, top = 22, bottom = 26;
        double plotW = Math.Max(60, W - left - right), plotH = Math.Max(40, H - top - bottom);
        var rates = pts.Select(p => p.Rate).ToList();
        var cr = pts.Select(p => p.ClassRate).ToList();
        double minAll = rates.Concat(cr).DefaultIfEmpty(0).Min();
        double maxAll = rates.Concat(cr).DefaultIfEmpty(100).Max();
        double yMin = Math.Max(0, Math.Floor((minAll - 5) / 10) * 10);
        double yMax = Math.Min(100, Math.Ceiling((maxAll + 5) / 10) * 10);
        if (yMax - yMin < 20) yMax = Math.Min(100, yMin + 20);
        if (yMax <= yMin) { yMin = 0; yMax = 100; }
        double Y(double r) => top + plotH - (r - yMin) / (yMax - yMin) * plotH;
        double X(int i) => pts.Count == 1 ? left + plotW / 2 : left + plotW * i / (pts.Count - 1);

        for (int k = 0; k <= 4; k++)
        {
            double v = yMin + (yMax - yMin) * k / 4.0;
            double y = Y(v);
            ChartCanvas.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = Br("#E5E7EB"), StrokeThickness = 1 });
            AddChild(new TextBlock { Text = $"{v:0}%", FontSize = 10, Foreground = Br("#94A3B8") }, 2, y - 7);
        }

        // 班均（灰虚线）
        if (pts.Count >= 2)
        {
            var pc = new Polyline { Stroke = Br("#94A3B8"), StrokeThickness = 1.3, StrokeDashArray = new DoubleCollection { 4, 3 } };
            for (int i = 0; i < pts.Count; i++) pc.Points.Add(new Point(X(i), Y(cr[i])));
            ChartCanvas.Children.Add(pc);
        }
        else
        {
            var ed0 = new Ellipse { Width = 6, Height = 6, Stroke = Br("#94A3B8"), StrokeThickness = 1.3, Fill = Brushes.White };
            AddChild(ed0, X(0) - 3, Y(cr[0]) - 3);
        }

        // 本人（蓝线）
        if (pts.Count >= 2)
        {
            var pl = new Polyline { Stroke = Br("#1D4ED8"), StrokeThickness = 2.4 };
            for (int i = 0; i < pts.Count; i++) pl.Points.Add(new Point(X(i), Y(rates[i])));
            ChartCanvas.Children.Add(pl);
        }
        for (int i = 0; i < pts.Count; i++)
        {
            bool cur = i == pts.Count - 1;
            double d = cur ? 9 : 7;
            var dot = new Ellipse { Width = d, Height = d, Stroke = Br("#1D4ED8"), StrokeThickness = 2, Fill = cur ? Br("#1D4ED8") : Brushes.White };
            AddChild(dot, X(i) - d / 2, Y(rates[i]) - d / 2);

            string valText = rates[i].ToString("0.0");
            double lx = X(i) - 16;
            double ly = Math.Max(0, Y(rates[i]) - 24);
            if (cur)
            {
                var val = new TextBlock { Text = valText, FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
                var chip = new Border { Background = Br("#1D4ED8"), CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 1, 6, 1), Child = val };
                double cw = 44;
                lx = Math.Min(X(i) - cw / 2, left + plotW - cw + 12);
                ly = Math.Max(0, Y(rates[i]) - 27);
                AddChild(chip, lx, ly);
            }
            else
            {
                var val = new TextBlock { Text = valText, FontSize = 10.5, Foreground = Br("#1D4ED8") };
                lx = Math.Min(X(i) - 14, left + plotW - 28);
                AddChild(val, lx, ly);
            }

            string st = ShortTitle(pts[i].ExamTitle);
            var xt = new TextBlock { Text = st, FontSize = 10.5, Foreground = cur ? Br("#1D4ED8") : Br("#64748B"), FontWeight = cur ? FontWeights.Bold : FontWeights.Normal };
            double tw = Math.Min(96, st.Length * 12 + 4);
            double tx = pts.Count == 1 ? X(i) - tw / 2 : Math.Max(left - 16, Math.Min(X(i) - tw / 2, left + plotW - tw + 14));
            AddChild(xt, tx, top + plotH + 6);
        }

        var last = pts[^1];
        TxtChartFoot.Text = $"本次班均 {last.ClassRate:0.0}% · 共 {pts.Count} 次记录 · 折线按得分率（原始分 ÷ 满分）绘制，统考与平时测试之间只比得分率、不比等级";
    }

    void BtnSaveNote_Click(object sender, RoutedEventArgs e)
    {
        if (_rep == null) return;
        string text = NoteBox.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "备注内容不能为空（可写一句下次目标或课堂观察）。", "辅导备注", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string status = NoteStatusCombo.SelectedItem as string ?? "待跟进";
        var note = new StudentNote
        {
            Id = _noteId, StudentId = _stu.Id, StudentName = _stu.Name, ExamNo = _stu.ExamNo, ClassKey = _stu.ClassKey,
            ExamId = _exam.Id, Subject = _subject, Status = status, Text = text, Author = "本机", Source = "成长轨迹"
        };
        if (!GradeNotes.Save(_book, note, out var err))
        {
            MessageBox.Show(this, err, "辅导备注", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _noteId = note.Id;
        _saveBook?.Invoke();
        _rep.Notes = GradeNotes.ForStudent(_book, _stu.Id, _stu.Name, _stu.ExamNo, _isSubj, _mySub);
        TxtNoteState.Text = NoteStateText(_rep);
        MessageBox.Show(this, $"已保存辅导备注（状态：{note.Status}）。\n已跟进 {_rep.Notes.Count} 次 · 仅本机可见（按科任权限过滤）。", "辅导备注", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>去掉 Windows 非法文件名字符（脱敏姓名里的 * 必须去掉，否则保存被系统拒收）。</summary>
    static string SafeFileName(string s)
    {
        var cleaned = string.Join("", (s ?? "").Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        return cleaned.Length == 0 ? "成长报告" : cleaned;
    }

    void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_rep == null) return;
        // 默认文件名里的脱敏姓名会带 *（如 林*满），* 是 Windows 非法文件名字符 → 点保存没反应 / 存不上
        var defaultName = SafeFileName(
            $"{GradeConst.MaskName(_rep.Name)}_{_rep.Subject}_成长轨迹_{DateTime.Now:yyyyMMdd}");
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出成长报告（默认脱敏）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = defaultName, DefaultExt = ".xlsx", AddExtension = true
        };
        try
        {
            if (dlg.ShowDialog(this) != true) return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存对话框打不开：" + ex.Message, "导出成长报告", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var outPath = SafeFileName(System.IO.Path.GetFileNameWithoutExtension(dlg.FileName)) + ".xlsx";
        outPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dlg.FileName) ?? "", outPath);
        try
        {
            _rep.Notes = GradeNotes.ForStudent(_book, _stu.Id, _stu.Name, _stu.ExamNo, _isSubj, _mySub);
            GradeExporter.ExportGrowthReport(_book, _rep, outPath);
            MessageBox.Show(this, $"已导出成长报告：\n· 历次记录 / 各科得分率 / 2×2 指标 / 辅导备注（{_rep.Notes.Count} 条）\n· 默认脱敏（姓名 / 考号）\n文件：{outPath}", "导出成长报告", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出成长报告", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}

public sealed class SubjRateVm
{
    public string Subject { get; init; } = "";
    public string RateText { get; init; } = "";
    public double BarWidth { get; init; }
    public System.Windows.Media.Brush BarBrush { get; init; } = Brushes.SteelBlue;
    public System.Windows.FontWeight LabelWeight { get; init; } = FontWeights.Normal;
}

public sealed class HistRowVm
{
    public string ExamTitle { get; init; } = "";
    public string ScoreText { get; init; } = "";
    public string Band { get; init; } = "";
    public string RankText { get; init; } = "";
}
