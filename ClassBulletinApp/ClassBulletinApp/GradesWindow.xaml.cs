using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ScheduleCore.Grades;
using ScheduleCore.Models;
using ScheduleCore.Services;
using WinCombo = System.Windows.Controls.ComboBox;
using WinCheck = System.Windows.Controls.CheckBox;
using WinText = System.Windows.Controls.TextBox;
using WinTextBlock = System.Windows.Controls.TextBlock;
using WinStack = System.Windows.Controls.StackPanel;
using WinOrientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;
using Brushes = System.Windows.Media.Brushes;
using WpfLine = System.Windows.Shapes.Line;
using WpfPolyline = System.Windows.Shapes.Polyline;
using WpfEllipse = System.Windows.Shapes.Ellipse;

namespace ClassBulletinApp;

/// <summary>
/// 成绩中心（v0.7 首版）：总览 / 明细 / 逐题诊断 / 全科对比 + 导入（T5 / T6 / T7）+ 导出（默认脱敏）+ 成绩口径弹窗 + 重新计算。
/// 只在本机读写 grades.json / items/*.json；界面里显示真实姓名（教师本机可见），导出默认脱敏。
/// </summary>
public partial class GradesPage : UserControl
{
    static readonly string[] SubjectOrder = { "语文", "数学", "英语", "物理", "化学", "历史", "道法", "地理", "生物", "体育" };
    /// <summary>单科横向对比「本班在年级排位」口径（本次运行记住选择；默认等级得分，符合学校评价口径）。</summary>
    static string s_compareRankBasis = "等级得分";

    GradeBook _book = null!;
    List<GradeExam> _exams = new();
    GradeExam? _exam;
    bool _loading;
    readonly Dictionary<string, string> _detailMap = new();
    List<DetailRowVm> _detailRows = new();
    List<CompareRowVm> _compareRows = new();
    List<RankClassRowVm> _rankClassRows = new();
    List<RankSubjectRowVm> _rankSubjectRows = new();
    string _detailSortCol = "";
    bool _detailSortDesc;
    readonly HashSet<string> _coachSelected = new();
    int _coachTotal = 0;
    readonly Dictionary<string, ItemScoreMatrix?> _matrixCache = new();
    // 逐题诊断（图 10 / 11）视图状态
    bool _diagHeat;
    bool _heatSuppress;
    string _heatStudentId = "";
    string _heatSetId = "";
    List<HeatStuVm> _heatStudents = new();
    ExamItemSet? _heatSet;
    ExamSheet? _heatSheet;
    ItemScoreMatrix? _heatMatrix;
    ItemStats? _heatClassStats;
    ItemStats? _heatGradeStats;

    // ── 权限（科任老师三开关，§「科任权限」）──────────────────
    // 科任：只看自己的班；SubjectSeeAllSubjects=false 时只看自己任教科；SubjectExportAllDetails=false 时不能导出整班成绩单。
    bool IsSubjectTeacher => UserSession.IsSubjectTeacher;
    string MySubject => UserSession.Subject ?? "";
    bool SeeAllSubjects => _book?.Settings.SubjectSeeAllSubjects ?? true;
    bool CanSeeSubject(string subj) => GradeTotalView.IsTotalSubject(subj)
                                       || !IsSubjectTeacher || SeeAllSubjects || MySubject.Length == 0
                                       || GradeConst.NormSubject(subj) == GradeConst.NormSubject(MySubject);

    /// <summary>总览 / 明细 / 趋势共用的成绩单取数：总分科目走虚拟成绩单，单科走真实成绩单。</summary>
    List<ExamSheet> SheetsOf(string examId, string subject, IEnumerable<string> allowedClasses)
    {
        var exam = _book.Exams.FirstOrDefault(e => e.Id == examId);
        if (exam != null && GradeTotalView.IsTotalSubject(subject))
            return GradeTotalView.VirtualSheets(_book, exam, subject, allowedClasses);
        var allow = allowedClasses.ToHashSet(StringComparer.Ordinal);
        return _book.Sheets.Where(s => s.ExamId == examId && s.Kind == GradeConst.KindSubject
            && s.Subject == subject && allow.Contains(s.ClassKey)).ToList();
    }

    static bool ClassNameMatches(string userCls, string clsKey)
    {
        var a = GradeConst.NormClass(userCls);
        if (a == clsKey) return true;
        var m1 = Regex.Match(a, @"(\d+)班$");
        var m2 = Regex.Match(clsKey, @"(\d+)班$");
        if (!m1.Success || !m2.Success) return false;
        bool aHasGrade = a.StartsWith("七") || a.StartsWith("八") || a.StartsWith("九");
        // 账号只写「22班」时按班号匹配（七22 / 八22 都可能命中）
        return !aHasGrade && m1.Groups[1].Value == m2.Groups[1].Value;
    }

    bool InMyClasses(string cls)
        => !IsSubjectTeacher || UserSession.SessionClassNames.Count == 0
           || UserSession.SessionClassNames.Any(c => ClassNameMatches(c, cls));

    bool CanManage => !IsSubjectTeacher;
    bool CanExportDetails => !IsSubjectTeacher || (_book?.Settings.SubjectExportAllDetails ?? false);

    public GradesPage()
    {
        InitializeComponent();
        DetailFilterCombo.ItemsSource = new[] { "全部", "需关注", "A+", "A", "B+", "B", "C" };
        DetailFilterCombo.SelectedIndex = 0;
        CompareRankBasisCombo.ItemsSource = new[] { "等级得分", "平均分" };
        CompareRankBasisCombo.SelectedItem = s_compareRankBasis;
        if (CompareRankBasisCombo.SelectedIndex < 0) CompareRankBasisCombo.SelectedIndex = 0;
        // v1.2e 性能：先把页面骨架画出来（不再白屏），等首帧渲染完再读成绩册；
        // 成绩册调用走 GradeStore 内存缓存（启动已后台预热），通常几十毫秒内完成。
        // 嵌入主窗口作为侧栏一级页面后，由主窗口切页调用 OnEntered() 触发加载。
        Loaded += (_, _) => { if (!_everEntered) OnEntered(); };
    }

    /// <summary>嵌入主窗口后的 owner（消息框 / 子弹窗都挂在主窗口上）。</summary>
    internal Window OwnerWin => Window.GetWindow(this) ?? System.Windows.Application.Current?.MainWindow
        ?? throw new InvalidOperationException("成绩中心页面尚未挂到主窗口");

    bool _everEntered;
    bool _queued;

    /// <summary>主窗口切到本页时调用：重新读取本机成绩册（保留上次考次选择）。</summary>
    public void OnEntered()
    {
        _everEntered = true;
        if (_queued) return;
        _queued = true;
        Status("正在加载成绩册…");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _queued = false;
            ReloadAll(null);
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>离开本页（主窗口切走 / 关闭）时调用：无未落盘数据（保存均即时写盘）。</summary>
    public void OnLeaving() { }

    // r335 课堂浮层：外壳顶栏显示「当前班级 · 统计科目」，班级 / 科目 / 考次切换后通知外壳重绘顶栏。
    internal string OverlayClassText => SelectedClass;
    internal string OverlaySubjectText => SelectedMainSubject;
    internal event Action? OverlayHeaderChanged;


    // ── 基础工具 ──────────────────────────────────────────────
    static IEnumerable<string> OrderedSubjects(IEnumerable<string> subjects)
    {
        var set = subjects.Distinct().ToList();
        foreach (var s in SubjectOrder) if (set.Contains(s)) yield return s;
        foreach (var s in set.Where(x => !SubjectOrder.Contains(x)).OrderBy(x => x)) yield return s;
    }

    static (int Grade, int No) ClassSort(string c) => GradeConst.ClassSortParts(c);

    List<string> ClassesOf(GradeExam e) => _book.Sheets
        .Where(s => s.ExamId == e.Id && s.Kind == GradeConst.KindSubject)
        .Select(s => s.ClassKey).Distinct()
        .OrderBy(ClassSort).ThenBy(c => c, StringComparer.Ordinal).ToList();

    /// <summary>当前登录身份在本场能看到的班（科任只到自己任教班；其余角色全部）。</summary>
    List<string> VisibleClasses(GradeExam e)
    {
        var all = ClassesOf(e);
        if (IsSubjectTeacher && UserSession.SessionClassNames.Count > 0) all = all.Where(InMyClasses).ToList();
        return all;
    }

    string _itemSubject = "";
    string SelectedClass => ClassCombo.SelectedIndex <= 0 || ClassCombo.SelectedItem == null ? "" : ClassCombo.SelectedItem.ToString() ?? "";
    /// <summary>逐题科目（v1.4：与统计科目合并——统计科目有逐题表时同步同科，否则为空并提示）。</summary>
    string SelectedItemSubject => _itemSubject;
    /// <summary>总览 / 明细 / 逐题诊断 共用的统计科目（MainSubjCombo）。</summary>
    string SelectedMainSubject => MainSubjCombo.SelectedItem as string ?? "";

    void Status(string msg) => TxtStatus.Text = $"{DateTime.Now:HH:mm}  {msg}";

    void SaveBook()
    {
        if (!Store.EnablePersistence)
        {
            Status("游客模式：成绩改动只在本次打开有效（未写盘）");
            return;
        }
        GradeStore.Save(_book);
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError)) Status("没存上：" + Store.LastWriteError);
    }

    void ReloadAll(string? selectExamId)
    {
        try
        {
            _book = GradeStore.Load();
            _matrixCache.Clear();
            _diagHeat = false;
            _loading = true;
            _exams = _book.Exams.OrderByDescending(e => e.Date).ThenBy(e => e.Title).ToList();
            ExamCombo.ItemsSource = _exams;
            var pick = _exams.FirstOrDefault(e => e.Id == selectExamId) ?? _exams.FirstOrDefault(e => e.Id == _exam?.Id) ?? _exams.FirstOrDefault();
            ExamCombo.SelectedItem = pick;
            _exam = pick;
            _loading = false;
            ApplyRoleState();
            RefreshMainSubjCombo();
            RefreshClassCombo();
            RefreshItemCombo();
            RefreshAll();
        }
        catch (Exception ex)
        {
            Status("读取成绩册失败：" + ex.Message);
        }
    }

    /// <summary>按当前账号设置工具栏 / 开关的只读状态（科任：本班全科只读，不新建考次 / 不改口径 / 不改分）。</summary>
    void ApplyRoleState()
    {
        BtnNewExam.IsEnabled = CanManage;
        BtnNewExam.ToolTip = CanManage
            ? "图 09：新建考试（平时小测 / 单元测 / 周测 / 月考 / 期中 / 期末同一窗口；范围与等级线来源可选）"
            : "科任老师帐号只读：不能新建考试（请用班主任 / 管理员帐号）";
        BtnDeleteExam.IsEnabled = CanManage;
        BtnDeleteExam.ToolTip = CanManage
            ? "删除当前考次（会提示并确认；不可恢复，有 grades.bak-1..5 备份）"
            : "科任老师帐号只读：不能删除考次（请用班主任 / 管理员帐号）";
        BtnEditScores.IsEnabled = CanManage;
        BtnEditScores.ToolTip = CanManage
            ? "图 03 · 编辑分数：本班本科原地录入 / 粘贴一列 / 缺考勾选，统一校验后保存（自动备份），保存后重算等级线与合成总分"
            : "科任视角：本班全科只读，不能改分（请用班主任 / 管理员帐号）";
        ChkDetailZero.IsEnabled = CanManage;
        ChkDetailSchool.IsEnabled = CanManage;
        ChkDetailLeague.IsEnabled = CanManage;
        if (_book != null)
        {
            _loading = true;
            ChkDetailZero.IsChecked = _book.Settings.CountZeroAsAttended;
            ChkDetailSchool.IsChecked = _book.Settings.ShowSchoolRank;
            ChkDetailLeague.IsChecked = _book.Settings.ShowLeagueRank;
            _loading = false;
        }
    }

    /// <summary>统计科目下拉（总览 / 明细共用）：本场可见科目 + 有数据的总分 / 总分A / 总分B；默认 科任本科 → 数学 → 第一科。</summary>
    void RefreshMainSubjCombo()
    {
        _loading = true;
        var prev = MainSubjCombo.SelectedItem as string ?? "";
        var subs = _exam == null
            ? new List<string>()
            : OrderedSubjects(_book.Sheets.Where(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject).Select(s => s.Subject))
                .Where(CanSeeSubject).ToList();
        if (_exam != null)
            foreach (var tl in GradeTotalView.AvailableLabels(_book, _exam, VisibleClasses(_exam)))
                if (!subs.Contains(tl)) subs.Add(tl);
        MainSubjCombo.ItemsSource = subs;
        string mine = IsSubjectTeacher ? GradeConst.NormSubject(MySubject) : "";
        if (prev.Length > 0 && subs.Contains(prev)) MainSubjCombo.SelectedItem = prev;
        else if (mine.Length > 0 && subs.Contains(mine)) MainSubjCombo.SelectedItem = mine;
        else if (subs.Contains("数学")) MainSubjCombo.SelectedItem = "数学";
        else if (subs.Count > 0) MainSubjCombo.SelectedIndex = 0;
        _loading = false;
    }

    void MainSubj_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _book == null) return;
        _coachSelected.Clear();
        _diagHeat = false;
        RefreshItemCombo();
        RefreshOverview();
        RefreshDetail();
        RefreshItemDiag();
        ApplyDiagView();
        if (GradeTotalView.IsTotalSubject(SelectedMainSubject))
            Status($"统计科目「{SelectedMainSubject}」：总览 / 明细 / 成长轨迹 / 辅导 / 导出成绩单按总分口径统计；逐题诊断不适用总分（全科对比仍按各科展示）。");
        else if (SelectedMainSubject.Length > 0 && _itemSubject.Length == 0 && _exam != null)
            Status($"「{SelectedMainSubject}」本场没有逐题数据 → 总览 / 明细正常统计，逐题诊断不可用（导入带小题列的「单科逐题表」后可用）。");
        NotifyOverlayHeader();
    }

    /// <summary>r335 课堂浮层：外壳顶栏要在班级 / 统计科目切换后跟着刷新（不抛异常出去）。</summary>
    void NotifyOverlayHeader()
    {
        try { OverlayHeaderChanged?.Invoke(); } catch { }
    }

    void BtnGoCompare_Click(object sender, RoutedEventArgs e) => Tabs.SelectedIndex = 3;
    void BtnGoDetail_Click(object sender, RoutedEventArgs e) => Tabs.SelectedIndex = 1;

    void RefreshClassCombo()
    {
        _loading = true;
        bool restrict = IsSubjectTeacher && UserSession.SessionClassNames.Count > 0;
        var items = new List<string> { restrict ? "全部任教班" : "全年级(汇总)" };
        if (_exam != null) items.AddRange(VisibleClasses(_exam));
        ClassCombo.ItemsSource = items;
        // 登录教师默认落在自己任教的其中一个班（班主任班优先），不再默认看全年级；无任教班 / 管理员 / 游客仍默认汇总
        ClassCombo.SelectedIndex = DefaultClassIndex(items);
        _loading = false;
        if (restrict && items.Count == 1 && _exam != null)
            Status($"科任账号的任教班（{string.Join("、", UserSession.SessionClassNames)}）与本次考试的班级对不上，请联系班主任。");
    }

    /// <summary>班级下拉默认项：任教班（班主任班 → 任教班）在本场可见班里命中的第一个；都没命中回 0（汇总 / 全部任教班）。</summary>
    int DefaultClassIndex(List<string> items)
    {
        if (items.Count <= 1) return 0;
        var prefs = new List<string>();
        var u = UserSession.Current;
        if (u?.HeadClassNames != null) prefs.AddRange(u.HeadClassNames);
        prefs.AddRange(UserSession.SessionClassNames);
        foreach (var p in prefs)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            for (int i = 1; i < items.Count; i++)
                if (ClassNameMatches(p, items[i])) return i;
        }
        return 0;
    }

    /// <summary>v1.4：逐题科目跟随统计科目（合并为一个「统计科目」下拉）。</summary>
    void RefreshItemCombo()
    {
        string main = SelectedMainSubject;
        bool hasItems = _exam != null && main.Length > 0 && CanSeeSubject(main)
            && _book.ItemSets.Any(s => s.ExamId == _exam.Id && string.Equals(s.Subject, main, StringComparison.Ordinal));
        _itemSubject = hasItems ? main : "";
    }

    void RefreshAll()
    {
        RefreshOverview();
        RefreshDetail();
        RefreshItemDiag();
        RefreshCompare();
    }

    // ── 事件 ─────────────────────────────────────────────────
    void ExamCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _exam = ExamCombo.SelectedItem as GradeExam;
        _coachSelected.Clear();
        RefreshMainSubjCombo();
        RefreshClassCombo();
        RefreshItemCombo();
        RefreshAll();
        Status(_exam == null ? "还没有考试：点「＋ 新建考试」（可在里面导入成绩表）开始" : $"当前考次：{_exam.Title}");
        NotifyOverlayHeader();
    }

    void ClassCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _coachSelected.Clear();
        RefreshOverview();
        RefreshDetail();
        RefreshItemDiag();
        RefreshCompare();
        NotifyOverlayHeader();
    }

    void ItemCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _diagHeat = false;
        RefreshItemDiag();
        if (DiagRatePanel != null) ApplyDiagView();
    }

    // ── 总览（图 02 · KPI 卡片化） ─────────────────────────────
    static string ShortTitle(string t)
    {
        var v = (t ?? "").Trim();
        int p = v.IndexOf('（'); if (p > 0) v = v[..p];
        p = v.IndexOf('('); if (p > 0) v = v[..p];
        return v.Length > 8 ? v[..8] : v;
    }

    string TagTextOf(CriticalStudent c) => c.Group == "守线" ? "守线预警" : $"{c.Group} · 临界";
    string GapTextOf(CriticalStudent c) => c.Group == "守线" ? $"超 {c.Gap:0.##}" : $"差 {c.Gap:0.##} 分";

    List<string> ExamOrderIds() => _book.Exams
        .OrderBy(e => string.IsNullOrWhiteSpace(e.Date) ? "9999" : e.Date, StringComparer.Ordinal)
        .ThenBy(e => e.CreatedAt, StringComparer.Ordinal).ThenBy(e => e.Title, StringComparer.Ordinal)
        .Select(e => e.Id).ToList();

    void ShowOverviewEmpty(string msg)
    {
        OvBody.Visibility = Visibility.Collapsed;
        OvEmpty.Visibility = Visibility.Visible;
        TxtOvEmpty.Text = msg;
        BtnOvNewExam.Visibility = CanManage ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshOverview()
    {
        var cvs = TrendCanvas; cvs.Children.Clear();
        BandTargetItems.ItemsSource = null; CritGroupItems.ItemsSource = null;
        TxtTrendNote.Text = ""; TxtOvTotals.Text = ""; TxtTrendHead.Text = ""; TxtTrendSub.Text = "";
        TxtOvTitle.Text = _exam?.Title ?? "";
        if (_exam == null || SelectedMainSubject.Length == 0)
        {
            ShowOverviewEmpty(_exam == null ? "还没有考试：先导入 Excel 成绩表，或新建一场考试后逐项录入 / 粘贴。" : "本场还没有可统计的单科成绩：导入成绩表，或新建考试选科目后出现。");
            return;
        }
        string subj = SelectedMainSubject;
        var cls = SelectedClass;
        var allowed = VisibleClasses(_exam).ToHashSet();
        if (cls.Length > 0 && !allowed.Contains(cls))
        {
            ShowOverviewEmpty("这个班不在当前账号可见范围（科任只看任教班）。");
            Status("这个班不在当前账号可见范围。");
            return;
        }
        var scopeClasses = cls.Length > 0 ? new HashSet<string> { cls } : allowed;
        var sheets = SheetsOf(_exam.Id, subj, scopeClasses).Where(s => allowed.Contains(s.ClassKey)).ToList();
        if (sheets.Count == 0)
        {
            ShowOverviewEmpty($"本场没有「{subj}」的成绩单（或该科不在当前账号可见范围）。");
            return;
        }
        OvEmpty.Visibility = Visibility.Collapsed;
        OvBody.Visibility = Visibility.Visible;
        string scopeLabel = cls.Length > 0 ? cls : (IsSubjectTeacher ? "全部任教班" : "全年级(汇总)");
        bool zeroAs = _book.Settings.CountZeroAsAttended;
        decimal full = sheets.Max(s => s.FullScore);
        int total = 0, attendedCount = 0, top35 = 0, top60 = 0;
        var attended = new List<decimal>();
        var bandCounts = new int[5];
        var bandTargets = new int[5];
        var bandHasTarget = new bool[5];
        decimal margin = sheets.Max(s => s.CriticalMargin);
        foreach (var sh in sheets)
        {
            var ok = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null).ToList();
            total += sh.Rows.Count;
            var att = ok.Where(r => r.Score > 0 || (r.Score == 0 && zeroAs)).Select(r => r.Score!.Value).ToList();
            attended.AddRange(att);
            var cnt = GradeCalculator.CountBands(sh);
            for (int i = 0; i < 5; i++)
            {
                bandCounts[i] += cnt[i];
                if (i < sh.Bands.Count && sh.Bands[i].TargetCount != null)
                {
                    bandHasTarget[i] = true;
                    bandTargets[i] += sh.Bands[i].TargetCount!.Value;
                }
            }
            if (sh.Bands.Count >= 3)
            {
                decimal aLine = sh.Bands[1].MinScore, bpLine = sh.Bands[2].MinScore;
                top35 += att.Count(x => x >= aLine);
                top60 += att.Count(x => x >= bpLine);
            }
        }
        attendedCount = attended.Count;
        double mean = attendedCount > 0 ? attended.Average(x => (double)x) : 0;

        // 标题行
        TxtOvKind.Text = _exam.Kind;
        string lines = sheets.Count == 1
            ? string.Join(" / ", sheets[0].Bands.Select(b => b.BandText))
            : "各班分别划线";
        TxtOvSub.Text = $"{_exam.Date} · 满分 {full:0.##} · {lines} · 应考 {total} / 实考 {attendedCount}";
        TxtOvScope.Text = $"{scopeLabel} · {subj} · {sheets.Count} 份成绩单";

        // KPI 1 均分
        KpiMeanVal.Text = attendedCount > 0 ? mean.ToString("0.0") : "—";
        KpiMeanSub.Text = $"实考 {attendedCount} / {total} 人 · 满分 {full:0.##}";

        // KPI 2 等级达标
        var unmet = new List<string>();
        int targetBands = 0, okBands = 0;
        for (int i = 0; i < 5; i++)
        {
            if (!bandHasTarget[i]) continue;
            targetBands++;
            if (GradeCalculator.IsAchieved(i, bandCounts[i], bandTargets[i])) okBands++;
            else if (i == 4) unmet.Add($"C 超 {bandCounts[i] - bandTargets[i]} 人");
            else unmet.Add($"{GradeConst.BandOrder[i]} 差 {bandTargets[i] - bandCounts[i]} 人");
        }
        KpiBandVal.Text = targetBands > 0 ? $"{okBands} / {targetBands}" : "—";
        KpiBandSub.Text = targetBands == 0 ? "未设目标（可在「等级分与目标…」里设）" : (unmet.Count == 0 ? "全部达标" : string.Join(" · ", unmet));
        KpiBandSub.Foreground = Br(targetBands > 0 && unmet.Count == 0 ? "#15803D" : "#DC2626");

        // KPI 3/4 前 35% 率 / 前 60% 率（等级线口径：A 线以上 / B+ 线以上）
        Kpi35Val.Text = attendedCount > 0 ? $"{top35 * 100.0 / attendedCount:0.0}%" : "—";
        Kpi35Sub.Text = attendedCount > 0 ? $"{top35} 人 · 达 A 线以上（锚点累计前 35%）" : "暂无实考";
        Kpi60Val.Text = attendedCount > 0 ? $"{top60 * 100.0 / attendedCount:0.0}%" : "—";
        Kpi60Sub.Text = attendedCount > 0 ? $"{top60} 人 · 达 B+ 线以上（锚点累计前 60%）" : "暂无实考";

        // 临界
        var allCrit = new List<(GradeStudent Stu, decimal Score, string Band, CriticalStudent C)>();
        foreach (var sh in sheets)
        {
            foreach (var c in GradeCalculator.Critical(sh))
            {
                var stu = _book.Students.FirstOrDefault(s => s.Id == c.StudentId);
                if (stu == null) continue;
                var r = sh.Rows.FirstOrDefault(x => x.StudentId == c.StudentId);
                allCrit.Add((stu, r?.Score ?? c.Score, c.Band, c));
            }
        }
        int critChong = allCrit.Count(c => c.C.Group != "守线");
        KpiCritVal.Text = $"{allCrit.Count} 人";
        KpiCritSub.Text = $"冲级 {critChong} · 守线 {allCrit.Count - critChong}";

        // 历次均分（同班同科；v1.6：本场及以前纳入「同一批学生的历史班级」，升级后走势不断档）
        var order = ExamOrderIds();
        int curExamPos = order.IndexOf(_exam.Id);
        var scopeHistory = GradeProgress.CohortClasses(_book, scopeClasses);
        var series = new List<(string Id, string Title, double Mean, int N, bool Cross)>();
        for (int oi = 0; oi < order.Count; oi++)
        {
            var eid = order[oi];
            // 本场及更早：允许升学前同班号（同一届）；本场之后的考试只看当前班
            var allow = oi <= curExamPos ? scopeHistory : scopeClasses;
            var ss = SheetsOf(eid, subj, allow);
            if (ss.Count == 0) continue;
            var vals = new List<decimal>();
            foreach (var sh in ss)
                vals.AddRange(sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null && (r.Score > 0 || (r.Score == 0 && zeroAs))).Select(r => r.Score!.Value));
            if (vals.Count == 0) continue;
            var ex = _book.Exams.FirstOrDefault(e => e.Id == eid);
            bool cross = ss.Any(s => !scopeClasses.Contains(s.ClassKey));
            series.Add((eid, ex?.Title ?? "", vals.Average(x => (double)x), vals.Count, cross));
        }
        int curIdx = series.FindIndex(x => x.Id == _exam.Id);
        double? prevMean = curIdx > 0 ? series[curIdx - 1].Mean : (double?)null;
        bool prevCross = curIdx > 0 && series[curIdx - 1].Cross;
        string prevTitle = curIdx > 0 ? ShortTitle(series[curIdx - 1].Title) : "";
        if (attendedCount > 0 && prevMean != null)
        {
            double dm = mean - prevMean.Value;
            KpiMeanDelta.Text = $"{(prevCross ? "较升学前" : "较上次")} {(dm >= 0 ? "+" : "")}{dm:0.0} 分";
            KpiMeanDelta.Foreground = Br(dm > 0 ? "#DC2626" : dm < 0 ? "#16A34A" : "#64748B");
        }
        else
        {
            KpiMeanDelta.Text = series.Count <= 1 ? "首次记录" : "";
            KpiMeanDelta.Foreground = Br("#64748B");
        }
        TxtTrendHead.Text = $"{scopeLabel} · 同班同科对比{(scopeHistory.Count > scopeClasses.Count ? "（含升学前同班号）" : "")}";
        int endIdx = curIdx >= 0 ? curIdx : series.Count - 1;
        var shown = series.Take(endIdx + 1).Skip(Math.Max(0, endIdx + 1 - 6)).ToList();
        if (shown.Count == 0)
        {
            TxtTrendSub.Text = "";
            TxtTrendNote.Text = "本场还没有实考均分可画。";
        }
        else
        {
            TxtTrendSub.Text = endIdx + 1 <= 1 ? "首场记录（同班同科只有这一场）" : $"近 {shown.Count} 次同班同科均分（跨满分 / 跨统考与平时只作趋势参考）";
            DrawTrend(shown.Select(x => (x.Id, x.Title, x.Mean, x.N)).ToList(), _exam.Id);
            TxtTrendNote.Text = prevMean != null
                ? $"本次 {mean:0.0} · {(prevCross ? $"升学前（{prevTitle}）" : "上次")} {prevMean:0.0} · Δ {(mean - prevMean.Value >= 0 ? "+" : "")}{mean - prevMean.Value:0.0} 分 · 共 {endIdx + 1} 次同班同科记录（只比同科均分）"
                : "首场同班同科记录：以后有同科考试即自动画趋势";
        }

        // 各等级 vs 目标（横条 + 目标竖线）
        int maxVal = 1;
        for (int i = 0; i < 5; i++) maxVal = Math.Max(maxVal, Math.Max(bandCounts[i], bandHasTarget[i] ? bandTargets[i] : 0));
        const double barW = 228;
        var bandVms = new List<BandTargetVm>();
        for (int i = 0; i < 5; i++)
        {
            bool hasT = bandHasTarget[i];
            bool ok = hasT && GradeCalculator.IsAchieved(i, bandCounts[i], bandTargets[i]);
            bandVms.Add(new BandTargetVm
            {
                Name = GradeConst.BandOrder[i],
                CountText = hasT ? $"{bandCounts[i]} / {bandTargets[i]}" : $"{bandCounts[i]}",
                BarWidth = Math.Max(2, bandCounts[i] / (double)maxVal * barW),
                BarBrush = Br(hasT ? (ok ? "#1D4ED8" : "#F59E0B") : "#93B4E8"),
                TargetVisibility = hasT ? Visibility.Visible : Visibility.Collapsed,
                TargetMargin = new Thickness(hasT ? Math.Max(0, bandTargets[i] / (double)maxVal * barW - 1) : 0, 0, 0, 0),
                StatusText = hasT
                    ? (ok ? (i == 4 ? $"≤{bandTargets[i]} ✓" : $"达标（≥{bandTargets[i]}）")
                          : (i == 4 ? $"超 {bandCounts[i] - bandTargets[i]}（≤{bandTargets[i]}）" : $"差 {bandTargets[i] - bandCounts[i]}（目标 {bandTargets[i]}）"))
                    : "未设目标",
                StatusBrush = Br(hasT ? (ok ? "#15803D" : "#DC2626") : "#64748B")
            });
        }
        BandTargetItems.ItemsSource = bandVms;
        TxtBandHead.Text = $"范围：{scopeLabel} · {(sheets.Count == 1 ? string.Join(" · ", sheets[0].Bands.Select(b => b.BandText)) : "各班按各自等级线汇总人数")}";
        TxtBandNote.Text = $"人数按累计口径（A+～B = 达该线及以上，含上一档；C = 低于 B 线）· 0 分{(zeroAs ? "计入" : "不计入")}实考 · 等级来源：{string.Join("/", sheets.Select(s => string.IsNullOrWhiteSpace(s.BandSource) ? GradeConst.BandSourceDefault : s.BandSource).Distinct())} · 目标来源：{string.Join("/", sheets.Select(s => string.IsNullOrWhiteSpace(s.TargetSource) ? GradeConst.TargetSourceDefault : s.TargetSource).Distinct())}";

        // 临界生四栏卡
        var critGroups = new List<CritGroupVm>();
        string[] gk = { "冲 A+", "冲 A", "冲 B+", "守线" };
        foreach (var g in gk)
        {
            var items = allCrit.Where(x => x.C.Group == g).OrderBy(x => x.C.Gap).ThenByDescending(x => x.Score).ToList();
            string band = g == "守线" ? "" : g[2..];
            string sub;
            if (g == "守线") sub = $"各线刚过线 {margin:0.##} 分内 · 有掉档风险";
            else
            {
                var first = sheets.FirstOrDefault(s => s.Bands.Any(b => b.Name == band));
                decimal line = first != null ? first.Bands.First(b => b.Name == band).MinScore : 0m;
                sub = $"{band} 线 {line:0.##} · 距线 {margin:0.##} 分内";
            }
            string advice;
            if (items.Count == 0) advice = "本场暂无此类临界生。";
            else if (g == "守线") advice = $"守线：这 {items.Count} 人只是刚过线，先稳住基础题、别掉档；守住比冲高更划算。";
            else
            {
                int bi = Array.IndexOf(GradeConst.BandOrder, band);
                int tgt = bandHasTarget[bi] ? bandTargets[bi] : 0;
                advice = tgt > 0
                    ? $"缺口：{band} 目标 {tgt} 人，现 {bandCounts[bi]} 人；这 {items.Count} 人是第一梯队（补上失分题即可跨线）。"
                    : $"{items.Count} 人距 {band} 线 {margin:0.##} 分内，补上失分题即可跨线。";
            }
            critGroups.Add(new CritGroupVm
            {
                Title = g == "守线" ? "守线预警" : $"{g} 临界",
                CountText = $"{items.Count} 人",
                Sub = sub,
                ChipBg = Br(g == "守线" ? "#EDE9FE" : "#FEF3C7"),
                ChipFg = Br(g == "守线" ? "#6D28D9" : "#92400E"),
                Students = items.Take(3).Select(x => new CritMiniVm { Name = x.Stu.Name, ScoreText = $"{x.Score:0.##}", GapText = GapTextOf(x.C) }).ToList(),
                MoreText = items.Count > 3 ? $"… 还有 {items.Count - 3} 人" : "",
                Advice = advice
            });
        }
        CritGroupItems.ItemsSource = critGroups;
        TxtCritHead.Text = $"按等级线自动判定 · 线下 / 线上 {margin:0.##} 分内 · 共 {allCrit.Count} 人";
        TxtCritEmpty.Visibility = allCrit.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtCritEmpty.Text = "本场暂无临界生（或所有学生都不在等级线临界幅度内）。";

        // 合成总分行
        bool showTotals = !IsSubjectTeacher || SeeAllSubjects;
        if (showTotals)
        {
            var totals = _book.Totals.Where(t => t.ExamId == _exam.Id && (cls.Length > 0 ? t.ClassKey == cls : allowed.Contains(t.ClassKey))).ToList();
            var parts = new List<string>();
            foreach (var (nm, sel) in new (string, Func<ExamTotal, decimal?>)[] { ("总分A", t => t.TotalA), ("总分B", t => t.TotalB), ("总分(原始)", t => t.TotalRaw) })
            {
                var vals = totals.Select(sel).Where(v => v != null).Select(v => v!.Value).ToList();
                if (vals.Count > 0) parts.Add($"{nm} 均分 {vals.Average(v => (double)v):0.0}（{vals.Count} 人）");
            }
            if (parts.Count > 0 && _exam.TotalBands != null && _exam.TotalBands.Count > 0)
                parts.Add("总分等级线已导入（" + string.Join("/", _exam.TotalBands.Select(b => b.Name)) + "）");
            TxtOvTotals.Text = parts.Count > 0 ? "合成总分：" + string.Join(" · ", parts) : "合成总分：本场还没有合成（新建考试时勾选「同时生成 总分A / 总分B 合成」或导入带总分的成绩表）";
        }
        else TxtOvTotals.Text = "";

        if (attendedCount == 0)
            Status("本场该科还没有实考成绩：点「明细 → 编辑分数」录入 / 粘贴，或导入 Excel 成绩表");
        else
            Status($"总览：{_exam.Title} · {scopeLabel} · {subj} · 实考 {attendedCount} / {total} · 均分 {mean:0.0} · 临界 {allCrit.Count} 人");
    }

    /// <summary>历次同班同科均分折线（Canvas 手绘：网格 / 折线 / 点 / 当前点胶囊标签 / 横轴考试简称）。</summary>
    void DrawTrend(List<(string Id, string Title, double Mean, int N)> pts, string curId)
    {
        var cv = TrendCanvas; cv.Children.Clear();
        if (pts.Count == 0) return;
        double W = cv.Width, H = cv.Height;
        double left = 38, right = 16, top = 20, bottom = 24;
        double plotW = Math.Max(60, W - left - right), plotH = Math.Max(40, H - top - bottom);
        double minV = pts.Min(p => p.Mean), maxV = pts.Max(p => p.Mean);
        double lo = Math.Max(0, Math.Floor((minV - 4) / 5) * 5), hi = Math.Ceiling((maxV + 4) / 5) * 5;
        if (hi - lo < 10) hi = lo + 10;
        double Y(double v) => top + plotH - (v - lo) / (hi - lo) * plotH;
        double X(int i) => pts.Count == 1 ? left + plotW / 2 : left + plotW * i / (pts.Count - 1);
        for (int k = 0; k <= 3; k++)
        {
            double v = lo + (hi - lo) * k / 3.0, y = Y(v);
            cv.Children.Add(new WpfLine { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = Br("#E5E7EB"), StrokeThickness = 1 });
            var tb = new WinTextBlock { Text = v.ToString("0"), FontSize = 10, Foreground = Br("#94A3B8") };
            Canvas.SetLeft(tb, 2); Canvas.SetTop(tb, y - 7); cv.Children.Add(tb);
        }
        if (pts.Count >= 2)
        {
            var pl = new WpfPolyline { Stroke = Br("#1D4ED8"), StrokeThickness = 2.2 };
            for (int i = 0; i < pts.Count; i++) pl.Points.Add(new Point(X(i), Y(pts[i].Mean)));
            cv.Children.Add(pl);
        }
        for (int i = 0; i < pts.Count; i++)
        {
            bool cur = pts[i].Id == curId;
            double d = cur ? 8 : 6;
            var dot = new WpfEllipse { Width = d, Height = d, Stroke = Br("#1D4ED8"), StrokeThickness = 2, Fill = cur ? Br("#1D4ED8") : System.Windows.Media.Brushes.White };
            Canvas.SetLeft(dot, X(i) - d / 2); Canvas.SetTop(dot, Y(pts[i].Mean) - d / 2); cv.Children.Add(dot);
            var val = new WinTextBlock
            {
                Text = pts[i].Mean.ToString("0.0"), FontSize = cur ? 11.5 : 10,
                FontWeight = cur ? FontWeights.Bold : FontWeights.Normal,
                Foreground = cur ? System.Windows.Media.Brushes.White : Br("#1D4ED8")
            };
            if (cur)
            {
                var chip = new System.Windows.Controls.Border { Background = Br("#1D4ED8"), CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 1, 5, 1), Child = val };
                const double cw = 42;
                double lx = Math.Min(X(i) - cw / 2, left + plotW - cw + 8);
                Canvas.SetLeft(chip, Math.Max(left - 6, lx)); Canvas.SetTop(chip, Math.Max(0, Y(pts[i].Mean) - 27)); cv.Children.Add(chip);
            }
            else
            {
                Canvas.SetLeft(val, Math.Min(X(i) - 14, left + plotW - 28));
                Canvas.SetTop(val, Math.Max(0, Y(pts[i].Mean) - 20));
                cv.Children.Add(val);
            }
            if (cur || pts.Count <= 4 || i % 2 == 0)
            {
                string st = ShortTitle(pts[i].Title);
                var xt = new WinTextBlock
                {
                    Text = st, FontSize = 10, Foreground = cur ? Br("#1D4ED8") : Br("#64748B"),
                    FontWeight = cur ? FontWeights.Bold : FontWeights.Normal
                };
                double tw = Math.Min(90, st.Length * 11 + 4);
                Canvas.SetLeft(xt, Math.Max(left - 14, Math.Min(X(i) - tw / 2, left + plotW - tw + 10)));
                Canvas.SetTop(xt, top + plotH + 6);
                cv.Children.Add(xt);
            }
        }
    }

    // ── 明细（图 03 · 列精修 + 右栏临界生名单 + 辅导清单） ─────────
    void RefreshDetail()
    {
        // 校排 / 联排开关直接控制明细列显隐（原来联排只影响学生详情文本，表格里看不到）
        ColSchoolRank.Visibility = _book?.Settings.ShowSchoolRank == true ? Visibility.Visible : Visibility.Collapsed;
        ColLeagueRank.Visibility = _book?.Settings.ShowLeagueRank == true ? Visibility.Visible : Visibility.Collapsed;
        _detailRows = new List<DetailRowVm>();
        DetailInfo.Text = "在左侧选择一名学生查看各科详情。";
        TxtCoachEmpty.Text = "";
        if (_exam == null || SelectedMainSubject.Length == 0)
        {
            DetailGrid.ItemsSource = null; TxtDetailTitle.Text = "成绩明细"; TxtDetailFooter.Text = "";
            TxtCoachSub.Text = ""; TxtCoachSel.Text = ""; CoachGroupItems.ItemsSource = null;
            TxtCoachEmpty.Visibility = Visibility.Visible; TxtCoachEmpty.Text = "还没有可统计的成绩（先导入成绩表或新建考试）。";
            BtnSaveCoach.Content = "保存辅导清单"; BtnSaveCoach.IsEnabled = false;
            TxtMainScope.Text = "";
            return;
        }
        string subj = SelectedMainSubject;
        var cls = SelectedClass;
        var allowed = VisibleClasses(_exam).ToHashSet();
        if (cls.Length > 0 && !allowed.Contains(cls))
        {
            DetailGrid.ItemsSource = null; TxtDetailFooter.Text = "这个班不在当前账号可见范围。"; Status("这个班不在当前账号可见范围。"); return;
        }
        var scopeClasses = cls.Length > 0 ? new HashSet<string> { cls } : allowed;
        var sheets = SheetsOf(_exam.Id, subj, scopeClasses)
            .Where(s => allowed.Contains(s.ClassKey))
            .OrderBy(s => ClassSort(s.ClassKey)).ToList();
        string scopeLabel = cls.Length > 0 ? cls : (IsSubjectTeacher ? "全部任教班" : "全年级(汇总)");
        bool zeroAs = _book.Settings.CountZeroAsAttended;
        bool canEdit = CanManage;
        var stuMap = _book.Students.ToDictionary(s => s.Id, s => s);
        // v1.7：总分科目用虚拟成绩单提供跨考次「较上次 / 名次进步」与全级校排兜底
        var detailBook = GradeTotalView.IsTotalSubject(subj) ? GradeTotalView.WithVirtualSheets(_book, subj) : _book;
        // v1.4：校排优先用导入表「校」列；没有就按本场该科全年级现算（同分并列）
        var gradeScores = detailBook.Sheets.Where(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && s.Subject == subj)
            .SelectMany(s => s.Rows)
            .Where(r => r.Status == GradeConst.StatusOk && r.Score != null && (r.Score > 0 || (r.Score == 0 && zeroAs)))
            .Select(r => r.Score!.Value).ToList();
        // v1.4：上次成绩 + 上次班排。匹配顺序 StableId → 姓名+考号 → 同班唯一姓名，
        // 八年级考号改流水号时也能对上（原来只按姓名+考号，所以「较上次」全是空的）。
        // v1.6：升级（七→八）后本班在升学前没有同班号成绩单 → 再按同一个学生跨班 / 跨年级找（PrevLookup）。
        var prevLookup = new PrevLookup(detailBook, _exam, subj, zeroAs);

        var rows = new List<DetailRowVm>();
        var critAll = new List<(GradeStudent Stu, decimal Score, string Band, CriticalStudent C)>();
        int totalCnt = 0, attendedCnt = 0;
        foreach (var sh in sheets)
        {
            var okAtt = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null && (r.Score > 0 || (r.Score == 0 && zeroAs))).Select(r => r.Score!.Value).ToList();
            var critMap = GradeCalculator.Critical(sh).GroupBy(c => c.StudentId).ToDictionary(g => g.Key, g => g.First());
            foreach (var r in sh.Rows)
            {
                if (!stuMap.TryGetValue(r.StudentId, out var stu)) continue;
                if (stu.ClassKey != sh.ClassKey) continue;
                totalCnt++;
                bool hasScore = r.Status == GradeConst.StatusOk && r.Score != null;
                bool attended = hasScore && (r.Score > 0 || (r.Score == 0 && zeroAs));
                decimal? sc = hasScore ? r.Score : null;
                string band = hasScore ? GradeCalculator.RowBand(sh, r) : "";
                int rank = 0;
                if (attended) { rank = okAtt.Count(x => x > sc!.Value) + 1; attendedCnt++; }
                critMap.TryGetValue(r.StudentId, out var crit);
                if (attended && crit != null) critAll.Add((stu, sc!.Value, band, crit));
                PrevScoreInfo? prev = null;
                bool hasPrev = hasScore && prevLookup.TryFind(stu, sh.ClassKey, out prev);
                decimal? delta = hasPrev ? sc!.Value - prev!.Score : (decimal?)null;
                int? rankDelta = hasPrev && rank > 0 && prev!.Rank > 0 ? prev.Rank - rank : (int?)null;
                string tagText = crit != null && attended ? TagTextOf(crit) : "";
                string deltaText; System.Windows.Media.Brush deltaBrush;
                if (delta == null) { deltaText = hasScore ? "—" : ""; deltaBrush = Br("#94A3B8"); }
                else if (delta > 0) { deltaText = $"+{delta:0.##} ↑"; deltaBrush = Br("#DC2626"); }
                else if (delta < 0) { deltaText = $"{delta:0.##} ↓"; deltaBrush = Br("#16A34A"); }
                else { deltaText = "持平"; deltaBrush = Br("#94A3B8"); }
                // 名次进步：上次班排 - 本次班排，正数=前进（红），负数=后退（绿）
                string rankDeltaText = ""; System.Windows.Media.Brush rankDeltaBrush = Br("#94A3B8");
                if (rankDelta > 0) { rankDeltaText = $"+{rankDelta} 名 ↑"; rankDeltaBrush = Br("#DC2626"); }
                else if (rankDelta < 0) { rankDeltaText = $"{rankDelta} 名 ↓"; rankDeltaBrush = Br("#16A34A"); }
                else if (rankDelta == 0) { rankDeltaText = "持平"; }
                int? schoolRankValue = attended ? (r.SchoolRank ?? (gradeScores.Count(x => x > sc!.Value) + 1)) : null;
                int? leagueRankValue = attended ? r.LeagueRank : null;
                string schoolText = schoolRankValue?.ToString() ?? "";
                string leagueText = leagueRankValue?.ToString() ?? "";
                string scoreText = hasScore ? sc!.Value.ToString("0.##")
                    : r.Status == GradeConst.StatusAbsent ? "缺考" : r.Status == GradeConst.StatusExempt ? "免考" : "未录";
                rows.Add(new DetailRowVm
                {
                    StudentId = stu.Id, ClassKey = sh.ClassKey, ExamNo = stu.ExamNo, Name = stu.Name.Length > 0 ? stu.Name : "（待重导）",
                    RankText = rank > 0 ? rank.ToString() : "—", SchoolRankText = schoolText, LeagueRankText = leagueText,
                    RankValue = rank > 0 ? rank : null, SchoolRankValue = schoolRankValue, LeagueRankValue = leagueRankValue,
                    RankDeltaText = rankDeltaText, RankDeltaBrush = rankDeltaBrush,
                    RankDeltaValue = rankDelta, DeltaValue = delta,
                    Band = band, BandOrder = BandOrderOf(band), ScoreText = scoreText,
                    ScoreValue = sc, Attended = attended, HasCritical = attended && crit != null,
                    DeltaText = deltaText, DeltaBrush = deltaBrush,
                    TagText = tagText, TagVisibility = tagText.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
                    TagBg = Br(crit != null && crit.Group == "守线" ? "#EDE9FE" : "#FEF3C7"),
                    TagFg = Br(crit != null && crit.Group == "守线" ? "#6D28D9" : "#92400E")
                });
            }
        }
        rows = rows.OrderBy(r => ClassSort(r.ClassKey)).ThenBy(r => r.Attended ? 0 : 1)
            .ThenByDescending(r => r.ScoreValue ?? -1).ThenBy(r => r.ExamNo, StringComparer.Ordinal).ToList();

        // 筛选 + 搜索
        string filter = DetailFilterCombo.SelectedItem as string ?? "全部";
        string search = (DetailSearchBox.Text ?? "").Trim();
        IEnumerable<DetailRowVm> q = rows;
        if (filter == "需关注") q = q.Where(x => x.HasCritical);
        else if (filter == "A+" || filter == "A" || filter == "B+" || filter == "B" || filter == "C") q = q.Where(x => x.Band == filter);
        if (search.Length > 0)
            q = q.Where(x => (x.Name ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
                          || (x.ExamNo ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
                          || GradeConst.MaskExamNo(x.ExamNo).Contains(search, StringComparison.OrdinalIgnoreCase));
        _detailRows = ApplyDetailSort(q);
        DetailGrid.ItemsSource = _detailRows;

        decimal full = sheets.Count > 0 ? sheets.Max(s => s.FullScore) : 0m;
        TxtDetailTitle.Text = $"{_exam.Title} · {subj}";
        TxtMainScope.Text = $"{scopeLabel} · {subj} · 应考 {totalCnt} / 实考 {attendedCnt} · 0 分{(zeroAs ? "计入" : "不计入")}实考 · 满分 {full:0.##}";
        TxtDetailFooter.Text = $"共 {totalCnt} 人 · 实考 {attendedCnt} · 未实考 {totalCnt - attendedCnt} · 可编辑：{(canEdit ? subj + "（点「编辑分数」）" : "科任只读")}"
            + (filter != "全部" || search.Length > 0 ? $" · 当前筛选 {_detailRows.Count} 人" : "")
            + (IsSubjectTeacher ? " · 科任视角：本班全科只读 · 仅本科可写辅导备注" : "")
            + " · 校排：表内「校」列优先，无则按本场该科全年级现算（同分并列）"
            + " · 较上次：同班同科上一次；没有则回溯升学前同一学生（花名册稳定身份 / 升学键）"
            + (_book.Settings.ShowLeagueRank
                ? (rows.Count(x => x.LeagueRankText.Length > 0) > 0 ? " · 联排：表内「联」列" : " · 联排：本场无源数据（列显示「—」）")
                : "");

        // 右栏：临界生名单（四组 + 勾选 + 保存辅导清单）
        decimal margin = sheets.Count > 0 ? sheets.Max(s => s.CriticalMargin) : _book.Settings.CriticalMargin;
        _coachTotal = critAll.Count;
        string[] gk = { "冲 A+", "冲 A", "冲 B+", "守线" };
        var groups = new List<CoachGroupVm>();
        foreach (var g in gk)
        {
            var items = critAll.Where(x => x.C.Group == g).OrderBy(x => x.C.Gap).ThenByDescending(x => x.Score).ToList();
            string band = g == "守线" ? "" : g[2..];
            string sub;
            if (g == "守线") sub = $"各线刚过线 {margin:0.##} 分内 · 有掉档风险";
            else
            {
                var first = sheets.FirstOrDefault(s => s.Bands.Any(b => b.Name == band));
                decimal line = first != null ? first.Bands.First(b => b.Name == band).MinScore : 0m;
                sub = $"{band} 线 {line:0.##} · 距线 {margin:0.##} 分内";
            }
            groups.Add(new CoachGroupVm
            {
                Title = g == "守线" ? "守线预警" : g + " 临界",
                CountText = $"{items.Count} 人", Sub = sub,
                ChipBg = Br(g == "守线" ? "#EDE9FE" : "#FEF3C7"), ChipFg = Br(g == "守线" ? "#6D28D9" : "#92400E"),
                Students = items.Select(x => new CoachPickVm
                {
                    StudentId = x.Stu.Id, ClassKey = x.Stu.ClassKey, ExamNo = x.Stu.ExamNo, Name = x.Stu.Name, Group = g,
                    ScoreText = $"{x.Score:0.##}", GapText = GapTextOf(x.C), TagText = TagTextOf(x.C), Band = x.Band, Score = x.Score,
                    Selected = _coachSelected.Contains(x.Stu.Id)
                }).ToList()
            });
        }
        CoachGroupItems.ItemsSource = groups;
        TxtCoachSub.Text = $"{scopeLabel} · {subj} · 按等级线自动判定 · 线下 / 线上 {margin:0.##} 分内";
        TxtCoachEmpty.Visibility = _coachTotal == 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtCoachEmpty.Text = "本场暂无临界生（或所有学生都不在等级线临界幅度内）。";
        UpdateCoachSel();

        if (sheets.Count == 0)
            Status(IsSubjectTeacher ? "科任账号：本场没有你可看的本科成绩（请班主任先导入，或核对账号的任教班 / 科目）。"
                                    : $"本场没有「{subj}」的成绩：点「明细 → 编辑分数」录入 / 粘贴，或导入 Excel 成绩表");
    }

    void UpdateCoachSel()
    {
        int sel = 0;
        if (CoachGroupItems.ItemsSource is IEnumerable<CoachGroupVm> gs) sel = gs.Sum(g => g.Students.Count(s => s.Selected));
        TxtCoachSel.Text = $"已选 {sel} / {_coachTotal}";
        BtnSaveCoach.Content = sel > 0 ? $"保存辅导清单（{sel} 人）" : "保存辅导清单";
        BtnSaveCoach.IsEnabled = sel > 0;
    }

    void CoachCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WinCheck cb) return;
        if (cb.DataContext is not CoachPickVm vm) return;
        vm.Selected = cb.IsChecked == true;
        if (vm.Selected) _coachSelected.Add(vm.StudentId); else _coachSelected.Remove(vm.StudentId);
        UpdateCoachSel();
    }

    void DetailFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _book == null) return;
        RefreshDetail();
    }

    void DetailSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _book == null) return;
        RefreshDetail();
    }

    void ChkDetailZero_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _book == null) return;
        if (!CanManage)
        {
            _loading = true; ChkDetailZero.IsChecked = _book.Settings.CountZeroAsAttended; _loading = false;
            Status("科任只读：0 分口径只能在「成绩口径…」里由班主任修改");
            return;
        }
        bool v = ChkDetailZero.IsChecked == true;
        if (_book.Settings.CountZeroAsAttended == v) return;
        _book.Settings.CountZeroAsAttended = v;
        try
        {
            foreach (var ex in _book.Exams)
            {
                GradeCalculator.RecalcBands(_book, ex);
                GradeImporter.RecomputeTotals(_book, ex);
            }
            SaveBook();
            RefreshAll();
            Status($"已切换：0 分{(v ? "计入" : "不计入")}实考（与「成绩口径…」同一个开关）→ 已重算等级线 / 目标 / 临界 / 合成总分");
        }
        catch (Exception ex) { Status("切换 0 分口径失败：" + ex.Message); }
    }

    void ChkDetailSchool_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _book == null) return;
        if (!CanManage)
        {
            _loading = true; ChkDetailSchool.IsChecked = _book.Settings.ShowSchoolRank; _loading = false;
            Status("科任只读：显示校排只能在「成绩口径…」里由班主任修改");
            return;
        }
        bool v = ChkDetailSchool.IsChecked == true;
        if (_book.Settings.ShowSchoolRank == v) return;
        _book.Settings.ShowSchoolRank = v;
        SaveBook();
        RefreshDetail(); // 列显隐立即生效
        Status($"显示校排：{(v ? "开" : "关")}（校排 = 导入表「校」列优先，无则按全年级现算，同分并列）");
    }

    void ChkDetailLeague_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _book == null) return;
        if (!CanManage)
        {
            _loading = true; ChkDetailLeague.IsChecked = _book.Settings.ShowLeagueRank; _loading = false;
            Status("科任只读：显示联排只能在「成绩口径…」里由班主任修改");
            return;
        }
        bool v = ChkDetailLeague.IsChecked == true;
        if (_book.Settings.ShowLeagueRank == v) return;
        _book.Settings.ShowLeagueRank = v;
        SaveBook();
        RefreshDetail(); // 让明细表「联排」列立即显隐
        if (DetailGrid.SelectedItem is DetailRowVm vm) ShowStudentDetail(vm.StudentId);
        string leagueNote = v && !_detailRows.Any(x => x.LeagueRankText.Length > 0)
            ? "；本场成绩表没有「联」列数据，联排列会显示「—」（请在源表提供联排名次后重导）" : "";
        Status($"显示联排：{(v ? "开" : "关")}（与「成绩口径…」同一个开关）" + leagueNote);
    }

    // ── 明细表排序（v1.6 修复）────────────────────────────────
    // DataGrid 默认按绑定文本排序：RankText "1" / "10" / "2" 会排成 1、10、2。
    // 这里统一改成按数值（空值 / 「—」永远排最后），姓名按中文，等级按 A+ → C。
    static int? BandOrderOf(string band) => band switch
    {
        "A+" => 1, "A" => 2, "B+" => 3, "B" => 4, "C" => 5, _ => null
    };

    static List<T> SortByNum<T>(IEnumerable<T> src, Func<T, decimal?> key, bool desc)
    {
        var rows = src.ToList();
        return desc
            ? rows.OrderBy(x => key(x).HasValue ? 0 : 1).ThenByDescending(x => key(x) ?? 0m).ToList()
            : rows.OrderBy(x => key(x).HasValue ? 0 : 1).ThenBy(x => key(x) ?? 0m).ToList();
    }

    static List<T> SortByText<T>(IEnumerable<T> src, Func<T, string?> key, bool desc)
    {
        var rows = src.ToList();
        Func<T, string> k = x => key(x) ?? "";
        return desc
            ? rows.OrderBy(x => k(x).Length == 0 ? 1 : 0).ThenByDescending(k, StringComparer.CurrentCulture).ToList()
            : rows.OrderBy(x => k(x).Length == 0 ? 1 : 0).ThenBy(k, StringComparer.CurrentCulture).ToList();
    }

    List<DetailRowVm> ApplyDetailSort(IEnumerable<DetailRowVm> src)
    {
        if (string.IsNullOrEmpty(_detailSortCol)) return src.ToList();
        bool d = _detailSortDesc;
        return _detailSortCol switch
        {
            "班排" => SortByNum(src, r => r.RankValue, d),
            "校排" => SortByNum(src, r => r.SchoolRankValue, d),
            "联排" => SortByNum(src, r => r.LeagueRankValue, d),
            "姓名" => SortByText(src, r => r.Name, d),
            "等级" => SortByNum(src, r => r.BandOrder, d),
            "分数" => SortByNum(src, r => r.ScoreValue, d),
            "较上次" => SortByNum(src, r => r.DeltaValue, d),
            "名次进步" => SortByNum(src, r => r.RankDeltaValue, d),
            _ => src.ToList()
        };
    }

    void DetailGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        string key = (e.Column.Header as string ?? "").Trim();
        if (key.Length == 0 || key == "关注标记" || key == "操作") { e.Handled = true; return; }
        e.Handled = true;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var c in DetailGrid.Columns) c.SortDirection = null;
        _detailSortCol = key;
        _detailSortDesc = dir == ListSortDirection.Descending;
        _detailRows = ApplyDetailSort(_detailRows);
        DetailGrid.ItemsSource = _detailRows;
        e.Column.SortDirection = dir;
    }

    void DetailGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DetailGrid.SelectedItem is DetailRowVm vm && _exam != null) ShowStudentDetail(vm.StudentId);
    }

    void BtnTrajectory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DetailRowVm vm) OpenTrajectory(vm);
    }

    void OpenTrajectory(DetailRowVm row)
    {
        if (_exam == null || SelectedMainSubject.Length == 0) return;
        var stu = _book.Students.FirstOrDefault(s => s.Id == row.StudentId);
        if (stu == null) { MessageBox.Show(OwnerWin, "找不到这名学生（名册可能已变化）。", "成长轨迹", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        // v1.7：同班切换列表 = 明细表当前该班学生，沿用当前筛选 + 排序（未筛选时就是全班按班排/考号顺序）
        var nav = new List<TrajectoryNavItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _detailRows)
        {
            if (r.ClassKey != row.ClassKey || !seen.Add(r.StudentId)) continue;
            bool hasRank = r.RankText.Length > 0 && r.RankText != "—";
            string scorePart = r.Attended && r.ScoreText.Length > 0 ? r.ScoreText + " 分" : r.ScoreText;
            string label = hasRank ? $"{r.Name}（班排 {r.RankText} · {scorePart}）" : $"{r.Name}（{scorePart}）";
            nav.Add(new TrajectoryNavItem { StudentId = r.StudentId, Label = label });
        }
        if (!seen.Contains(row.StudentId))
            nav.Insert(0, new TrajectoryNavItem { StudentId = row.StudentId, Label = row.Name });
        var win = new StudentReportWindow(_book, stu, _exam, SelectedMainSubject, IsSubjectTeacher, MySubject, SeeAllSubjects, SaveBook, nav) { Owner = OwnerWin };
        win.ShowDialog();
        RefreshDetail();   // 备注可能已变
        Status($"成长轨迹：{stu.Name} · {_exam.Title} · {SelectedMainSubject}");
    }

    void BtnSaveCoach_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null || SelectedMainSubject.Length == 0) return;
        if (CoachGroupItems.ItemsSource is not IEnumerable<CoachGroupVm> gs) return;
        var chosen = gs.SelectMany(g => g.Students.Where(s => s.Selected)).ToList();
        if (chosen.Count == 0) return;
        int saved = 0; string firstErr = "";
        foreach (var s in chosen)
        {
            var note = new StudentNote
            {
                StudentId = s.StudentId, StudentName = s.Name, ExamNo = s.ExamNo, ClassKey = s.ClassKey,
                ExamId = _exam.Id, Subject = SelectedMainSubject, Status = "待跟进",
                Text = $"加入辅导清单：{s.TagText}，本次 {s.ScoreText} 分（{s.Band} 等），{s.GapText}（{_exam.Title} · {SelectedMainSubject}）",
                Author = "本机", Source = "辅导清单"
            };
            if (GradeNotes.Save(_book, note, out var err)) saved++;
            else if (firstErr.Length == 0) firstErr = err;
        }
        if (saved > 0)
        {
            SaveBook();
            _coachSelected.Clear();
            RefreshDetail();
            Status($"已把 {saved} 人保存到辅导清单（待跟进）" + (firstErr.Length > 0 ? $" · 另有失败：{firstErr}" : "") + "；可在「辅导清单…」里改状态 / 加跟进 / 导出");
        }
        else if (firstErr.Length > 0)
            MessageBox.Show(OwnerWin, "保存失败：" + firstErr, "保存辅导清单", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    void BtnOpenCoach_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null || _exam == null) { MessageBox.Show(OwnerWin, "先导入成绩表或新建考试。", "辅导清单", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var coachBook = GradeTotalView.IsTotalSubject(SelectedMainSubject)
            ? GradeTotalView.WithVirtualSheets(_book, SelectedMainSubject) : _book;
        var win = new CoachingWindow(coachBook, _exam, SelectedMainSubject, SelectedClass, IsSubjectTeacher, MySubject, SaveBook) { Owner = OwnerWin };
        win.ShowDialog();
        if (win.Changed) { RefreshAll(); Status("辅导清单已更新（仅本机）"); }
    }

    void BtnRoster_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        var win = new GradeRosterWindow(_book, SaveBook) { Owner = OwnerWin };
        win.ShowDialog();
        // v1.4 性能：只是查看 / 筛选花名册时不重算成绩中心五块视图
        if (!win.Changed) return;
        RefreshAll();
        Status("花名册已更新（仅本机）");
    }

    void BtnExchange_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        bool wrote = false;
        var win = new GradeExchangeWindow(_book, UserSession.Current?.Username ?? "", CanManage, id =>
        {
            wrote = true;
            SaveBook();
            ReloadAll(string.IsNullOrEmpty(id) ? _exam?.Id : id);
        }) { Owner = OwnerWin };
        win.ShowDialog();
        Status(wrote ? "已从离线交换包写入本机成绩册" : "离线交换结束：本机成绩未改动");
    }

    void BtnEditScores_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null) { MessageBox.Show(OwnerWin, "先导入成绩表或新建考试。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任视角：本班全科只读，不能改分。\n请用班主任 / 管理员帐号编辑分数。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string subj = SelectedMainSubject;
        if (subj.Length == 0) { MessageBox.Show(OwnerWin, "先在顶部「统计科目」里选一个科目。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (GradeTotalView.IsTotalSubject(subj))
        {
            MessageBox.Show(OwnerWin, $"「{subj}」由单科成绩合成（或随成绩表导入），不能直接改总分分数。\n请切回具体科目修改各科分数，总分会自动重算。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string cls = SelectedClass;
        if (cls.Length == 0) { MessageBox.Show(OwnerWin, "先在顶部「班级」里选一个班（编辑分数按班 × 科保存，全年级汇总不逐项改）。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var sh = _book.Sheets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == cls && s.Subject == subj);
        if (sh == null) { MessageBox.Show(OwnerWin, $"本场没有 {cls} · {subj} 的成绩单。", "编辑分数", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var win = new ScoreEditWindow(_book, _exam, cls, subj, Store.EnablePersistence) { Owner = OwnerWin };
        win.ShowDialog();
        if (win.Saved)
        {
            _coachSelected.Clear();
            RefreshAll();
            Status($"已保存分数（改动 {win.Changed} 行，保存时已自动备份）→ 已重算等级线 / 目标 / 临界 / 合成总分");
        }
    }

    void BtnShare_Click(object sender, RoutedEventArgs e)
    {
        if (ShareMenu == null) return;
        ShareMenu.PlacementTarget = BtnShare;
        ShareMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ShareMenu.IsOpen = true;
    }

    void BtnNewExam_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号只读：不能新建考试。\n请用班主任 / 管理员帐号。", "新建考试", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new ExamEditWindow(_book, SelectedClass, SelectedMainSubject) { Owner = OwnerWin };
        win.ShowDialog();
        if (!win.Created && !win.SettingsChanged) return;
        if (win.SettingsChanged)
        {
            foreach (var ex in _book.Exams) GradeCalculator.RecalcBands(_book, ex);
            GradeCalculator.RecomputeAllItemStats(_book);
        }
        SaveBook();
        ReloadAll(win.Created ? win.ExamId : _exam?.Id);
        if (!win.Created)
        {
            Status("成绩口径已保存并重算（新建考试弹窗里修改的口径）");
            return;
        }
        string msg = win.ResultMessage + (win.Warnings.Count > 0 ? "\n提示：" + string.Join("；", win.Warnings) : "");
        Status(msg.Length > 300 ? msg[..300] + "…" : msg);
        var headText = win.MergedIntoExisting ? "并入已有考次" : "新建考试";
        var tail = win.ResultMessage.StartsWith("已并入") || msg.Contains("成绩表导入：成功")
            ? "\n\n下一步：可在「详情 / 逐题诊断」查看；有需要可到「明细 → 编辑分数」微调。"
            : "\n\n下一步：可再点「＋ 新建考试」导入成绩表（同名考次会并入），或在「明细 → 编辑分数」逐项录入 / 粘贴。";
        MessageBox.Show(OwnerWin, msg + tail, headText, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ── 逐题诊断「加入辅导名单」（图 11 右栏） ─────────────────
    void BtnAddCoach_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null || _heatSet == null || _heatSheet == null || _heatStudentId.Length == 0) return;
        string subj = _heatSet.Subject;
        if (IsSubjectTeacher && MySubject.Length > 0 && !SeeAllSubjects
            && GradeConst.NormSubject(subj) != GradeConst.NormSubject(MySubject))
        {
            MessageBox.Show(OwnerWin, $"科任视角：{subj} 不是你所教的科目，不能写入别科辅导备注。", "加入辅导名单", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var row = _heatSheet.Rows.FirstOrDefault(r => r.StudentId == _heatStudentId);
        var stu = _book.Students.FirstOrDefault(s => s.Id == _heatStudentId);
        if (row == null || stu == null) { MessageBox.Show(OwnerWin, "先在上方下拉里选一位有逐题得分的学生。", "加入辅导名单", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var lossTexts = (LossItems.ItemsSource as IEnumerable<DiagLossVm>)?.Select(l => $"{l.Code} 失 {l.LossText.TrimStart('−')} 分").ToList() ?? new List<string>();
        string detail = lossTexts.Count > 0 ? "Top 失分题：" + string.Join("、", lossTexts) : "暂无失分题（满分或没有逐题矩阵行）";
        var note = new StudentNote
        {
            StudentId = stu.Id, StudentName = stu.Name, ExamNo = stu.ExamNo, ClassKey = stu.ClassKey,
            ExamId = _exam.Id, Subject = subj, Status = "待跟进",
            Text = $"加入辅导名单（逐题热力）：{detail}（{_exam.Title} · {subj}）",
            Author = "本机", Source = "逐题热力"
        };
        if (!GradeNotes.Save(_book, note, out var err)) { MessageBox.Show(OwnerWin, err, "加入辅导名单", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        SaveBook();
        Status($"已把 {stu.Name} 加入辅导清单（待跟进 · 来源=逐题热力）");
        MessageBox.Show(OwnerWin, $"已加入辅导清单（状态：待跟进）。\n备注：{detail}\n可在「明细 → 查看辅导清单 / 全部备注…」里改状态 / 加跟进 / 导出。", "加入辅导名单", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void ShowStudentDetail(string sid)
    {
        if (_exam == null) return;
        var stu = _book.Students.FirstOrDefault(s => s.Id == sid);
        if (stu == null) return;
        var sb = new StringBuilder();
        sb.AppendLine($"{stu.Name}（{stu.ClassKey}）");
        sb.AppendLine($"考号：{stu.ExamNo}");
        sb.AppendLine();
        bool league = _book.Settings.ShowLeagueRank;

        var sheets = _book.Sheets.Where(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && s.ClassKey == stu.ClassKey).ToList();
        foreach (var subj in OrderedSubjects(sheets.Select(s => s.Subject)))
        {
            var sh = sheets.FirstOrDefault(s => s.Subject == subj);
            var r = sh?.Rows.FirstOrDefault(x => x.StudentId == sid);
            if (sh == null || r == null || r.Status != GradeConst.StatusOk || r.Score == null)
            {
                sb.AppendLine($"{subj}：{(r?.Status ?? "未录")}");
                continue;
            }
            string band = GradeCalculator.RowBand(sh, r);
            var bits = new List<string>();
            if (r.ClassRank != null) bits.Add($"班 {r.ClassRank}");
            if (r.SchoolRank != null) bits.Add($"校 {r.SchoolRank}");
            if (league && r.LeagueRank != null) bits.Add($"联排 {r.LeagueRank}");
            sb.AppendLine($"{subj}：{r.Score:0.##}（{band}）  {string.Join(" · ", bits)}");
            var c = GradeCalculator.Critical(sh).FirstOrDefault(x => x.StudentId == sid);
            if (c != null) sb.AppendLine($"    临界：{c.Group}（差 {c.Gap:0.##} 分）");
            if (r.MissingParts != null && r.MissingParts.Count > 0) sb.AppendLine($"    未含：{string.Join("/", r.MissingParts)}");
            // 已补录的题组子题分（只作个人画像；Σ子题 = 组得分 才会存在）
            var itemSet = _book.ItemSets.FirstOrDefault(x => x.ExamId == _exam.Id && x.Subject == subj);
            if (itemSet != null)
            {
                if (!_matrixCache.TryGetValue(itemSet.Id, out var mx)) { mx = GradeStore.LoadMatrix(itemSet.Id); _matrixCache[itemSet.Id] = mx; }
                if (mx?.SubRows != null && mx.SubRows.TryGetValue(sid, out var grpMap))
                    foreach (var g in itemSet.Items.Where(i => i.Type == "ItemGroup"))
                        if (grpMap.TryGetValue(g.Code, out var subVals))
                            sb.AppendLine($"    {g.Code} 子题：{string.Join(" / ", subVals.Select(v => v?.ToString("0.#") ?? "—"))}（Σ {subVals.Sum(v => v ?? 0m):0.##}）");
            }
        }
        sb.AppendLine();
        var t = _book.Totals.FirstOrDefault(x => x.ExamId == _exam.Id && x.StudentId == sid);
        if (t != null)
        {
            string bA = GradeCalculator.TotalBandOf(_exam, GradeConst.CompA, t.TotalA);
            string bB = GradeCalculator.TotalBandOf(_exam, GradeConst.CompB, t.TotalB);
            string bR = GradeCalculator.TotalBandOf(_exam, GradeConst.CompRaw, t.TotalRaw);
            sb.AppendLine($"总分A：{t.TotalA?.ToString("0.#") ?? "—"}{(bA.Length > 0 ? $"（{bA}）" : "")}  班级第 {t.ClassRankA?.ToString() ?? "—"}");
            sb.AppendLine($"总分B：{t.TotalB?.ToString("0.#") ?? "—"}{(bB.Length > 0 ? $"（{bB}）" : "")}  班级第 {t.ClassRankB?.ToString() ?? "—"}");
            sb.AppendLine($"总分（原始）：{t.TotalRaw?.ToString("0.#") ?? "—"}{(bR.Length > 0 ? $"（{bR}）" : "")}  班级第 {t.ClassRankRaw?.ToString() ?? "—"}");
            if (league && t.LeagueRankA != null) sb.AppendLine($"总分A 联排：{t.LeagueRankA}");
            if (t.Partial && t.Missing.Count > 0) sb.AppendLine($"未开/未录科目：{string.Join("、", t.Missing)}");
        }
        else sb.AppendLine("本场还没有合成总分");
        DetailInfo.Text = sb.ToString();
    }

    // ── 逐题诊断（图 10 逐题得分率 / 图 11 临界生 × 小题热力）──────────
    static System.Windows.Media.Brush Br(string hex)
        => (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;

    void ApplyDiagView()
    {
        bool heat = _diagHeat;
        DiagRatePanel.Visibility = heat ? Visibility.Collapsed : Visibility.Visible;
        DiagHeatPanel.Visibility = heat ? Visibility.Visible : Visibility.Collapsed;
    }

    void BtnShowHeat_Click(object sender, RoutedEventArgs e)
    {
        _diagHeat = true;
        ApplyDiagView();
    }

    void BtnBackRate_Click(object sender, RoutedEventArgs e)
    {
        _diagHeat = false;
        ApplyDiagView();
    }

    void BtnKnowledge_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null || SelectedItemSubject.Length == 0)
        {
            MessageBox.Show(OwnerWin, "先在顶部「统计科目」里选一个有逐题表的科目，再给题目加知识点标签。", "知识点标签", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var subj = SelectedItemSubject;
        var set = _book.ItemSets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Subject == subj);
        if (set == null)
        {
            MessageBox.Show(OwnerWin, $"「{subj}」本场没有逐题表，暂无题目可打标签。\n先在「＋ 新建考试」导入带小题列的「单科逐题表」。", "知识点标签", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // 科任只读：标签属于成绩册编辑，和编辑分数 / 等级线同口径（班主任 / 管理员可改）
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号只读：不能修改知识点标签。\n请用班主任 / 电教管理员帐号。", "知识点标签", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new GradeKnowledgeWindow(_exam, set) { Owner = OwnerWin };
        win.ShowDialog();
        if (!win.Changed) return;
        SaveBook();
        RefreshItemDiag();
        Status($"知识点标签已保存（{subj} · {set.Items.Count(i => !string.IsNullOrWhiteSpace(i.KnowledgeTag))} 题已标注）");
    }

    void RefreshItemDiag()
    {
        ItemColLeft.ItemsSource = null; ItemColRight.ItemsSource = null;
        GapItems.ItemsSource = null; ZeroItems.ItemsSource = null;
        TxtGapHead.Text = ""; TxtZeroHead.Text = ""; DiagHint.Text = "";
        TxtCard1P.Text = TxtCard2P.Text = TxtCard3P.Text = "—";
        TxtCard1Sub.Text = TxtCard2Sub.Text = TxtCard3Sub.Text = "—";
        HeatHost.Children.Clear();
        LossItems.ItemsSource = null;
        BtnAddCoach.IsEnabled = false;
        BtnAddCoach.Content = "加入辅导名单（备注写这 5 题）";
        TxtCommonLoss.Text = ""; TxtPersonHead.Text = ""; TxtPersonRate.Text = "—"; TxtPersonSub.Text = "";
        TxtPersonTip.Text = ""; HeatHint.Text = "";
        TxtPersonRateMine.Text = TxtPersonRateClass.Text = TxtPersonRateGrade.Text = "—";
        PersonBarMine.Width = PersonBarClass.Width = PersonBarGrade.Width = 0;
        _heatSuppress = true; HeatStuCombo.ItemsSource = null; _heatSuppress = false;
        KnowledgeItems.ItemsSource = null;
        TxtKnowledgeHead.Text = "知识点掌握（按标签聚合）";
        TxtKnowledgeEmpty.Text = "";
        _heatStudents = new(); _heatSet = null; _heatSheet = null; _heatMatrix = null;
        _heatClassStats = null; _heatGradeStats = null;

        if (_exam == null || SelectedItemSubject.Length == 0)
        {
            DiagHint.Text = _exam == null ? "先新建考试并导入成绩表。"
                : GradeTotalView.IsTotalSubject(SelectedMainSubject)
                    ? $"「{SelectedMainSubject}」是总分口径，不适用逐题诊断（逐题统计按具体小题计算）。\n请把「统计科目」切回某一学科查看逐题诊断；总览 / 明细 / 成长轨迹 / 辅导 / 导出均支持总分口径。"
                    : (SelectedMainSubject.Length > 0
                    ? $"「{SelectedMainSubject}」本场没有逐题数据。\n在「＋ 新建考试」导入带小题列的「单科逐题表」（如数学 29 列）后，这里会出现逐题诊断；其他科目同样处理。"
                    : "本场还没有逐题表。\n导入带小题列的「单科逐题表」（如数学 29 列）后，这里会出现逐题诊断；其他科目同样处理。");
            ApplyDiagView();
            return;
        }
        string subj = SelectedItemSubject;
        var set = _book.ItemSets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Subject == subj);
        if (set == null) { ApplyDiagView(); return; }
        var stats = _book.ItemStats.Where(s => s.ExamId == _exam.Id && s.Subject == subj).ToList();
        var grade = stats.FirstOrDefault(s => s.Scope == "年级");
        var cls = SelectedClass;
        var cs = cls.Length > 0 ? stats.FirstOrDefault(s => s.Scope == "班级" && s.ClassKey == cls) : null;
        _heatSet = set; _heatSheet = null; _heatMatrix = null; _heatClassStats = cs; _heatGradeStats = grade;

        const double maxBar = 106.0;
        static double Bar(double p) => Math.Max(0, Math.Min(100, p)) / 100.0 * maxBar;
        string Fmt1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

        // ── 逐题行（两栏，带知识点标签）──
        var rows = new List<DiagRowVm>();
        for (int i = 0; i < set.Items.Count; i++)
        {
            var def = set.Items[i];
            var g = grade != null && i < grade.Items.Count ? grade.Items[i] : null;
            var c = cs != null && i < cs.Items.Count ? cs.Items[i] : null;
            double? cP = c?.P;
            string delta = c != null && g != null ? $"{(c.P - g.P):+0.0;-0.0;0.0}pp" : "—";
            string tag = GradeKnowledge.NormalizeTagText(def.KnowledgeTag);
            string tip = $"{def.Code}（{def.FullScore:0.#} 分 · {(def.Type == "ItemGroup" ? $"题组×{def.GroupSize}，只出组级" : "题")}）";
            if (tag.Length > 0) tip += $"\n知识点：{tag}";
            if (g != null)
                tip += $"\n年级：均 {g.Mean:0.00} · 得分率 {g.P:0.0}% · 0 分率 {g.ZeroRate:0.0}% · D {(g.D != null ? g.D.Value.ToString("0.0") : "—")} · r {(g.R != null ? g.R.Value.ToString("0.000") : "—")}";
            if (c != null) tip += $"\n{cls}：均 {c.Mean:0.00} · 得分率 {c.P:0.0}% · 0 分率 {c.ZeroRate:0.0}%";
            rows.Add(new DiagRowVm
            {
                Code = def.Code,
                FullText = def.FullScore.ToString("0.#"),
                Tip = tip,
                Tag = tag,
                TagTip = tag.Length > 0 ? "知识点：" + tag : "未打知识点标签（点上方「给题目加知识点标签…」可手填或表格导入）",
                GradeBarWidth = g != null ? Bar(g.P) : 0,
                ClassBarWidth = c != null ? Bar(c.P) : 0,
                ClassPText = c != null ? Fmt1(c.P) : "—",
                DeltaText = delta,
                DText = g?.D != null ? g.D.Value.ToString("0") : "—",
                Low = cP != null && cP.Value < 40.0
            });
        }
        int half = (rows.Count + 1) / 2;
        ItemColLeft.ItemsSource = rows.Take(half).ToList();
        ItemColRight.ItemsSource = rows.Skip(half).ToList();

        // ── 三卡：卷1 / 卷2 / 题组 ──
        var defs = set.Items;
        string PaperOf(ItemDef d, int idx) => !string.IsNullOrWhiteSpace(d.Paper) ? d.Paper : (idx < half ? "卷1" : "卷2");
        var p1 = Enumerable.Range(0, defs.Count).Where(i => PaperOf(defs[i], i) == "卷1").ToList();
        var p2 = Enumerable.Range(0, defs.Count).Where(i => PaperOf(defs[i], i) == "卷2").ToList();
        if (p1.Count == 0) p1 = Enumerable.Range(0, Math.Min(half, defs.Count)).ToList();
        if (p2.Count == 0) p2 = Enumerable.Range(Math.Min(half, defs.Count), Math.Max(0, defs.Count - half)).ToList();

        (double? gP, double? cP, double? delta, double? zero) CardAgg(IReadOnlyList<int> idxs)
        {
            if (idxs.Count == 0) return (null, null, null, null);
            decimal full = 0, gSum = 0, cSum = 0; bool gOk = grade != null, cOk = cs != null;
            double zSum = 0;
            foreach (var i in idxs)
            {
                var def = defs[i];
                full += def.FullScore;
                if (gOk && i < grade!.Items.Count) gSum += (decimal)grade.Items[i].Mean; else gOk = false;
                if (cOk && i < cs!.Items.Count) { cSum += (decimal)cs.Items[i].Mean; zSum += cs.Items[i].ZeroRate * (double)def.FullScore; } else cOk = false;
            }
            if (full <= 0) return (null, null, null, null);
            double? gp = gOk ? (double)gSum / (double)full * 100.0 : null;
            double? cp = cOk ? (double)cSum / (double)full * 100.0 : null;
            double? dd = gp != null && cp != null ? cp - gp : null;
            double? zr = cOk ? zSum / (double)full : null;
            return (gp, cp, dd, zr);
        }
        string PText(double? gp, double? cp)
            => cp != null && gp != null ? $"年级 {Fmt1(gp.Value)}% · 本班 {Fmt1(cp.Value)}%" : cp != null ? $"本班 {Fmt1(cp.Value)}%" : gp != null ? $"年级 {Fmt1(gp.Value)}%" : "—";
        string SubText(double? delta, double? zero)
            => delta != null ? $"Δ {(delta.Value >= 0 ? "+" : "")}{Fmt1(delta.Value)}pp" + (zero != null ? $" · 本班 0 分率 {Fmt1(zero.Value)}%" : "") : "本班未选（选一个班可看本班得分率）";

        void FillCard(int n, IReadOnlyList<int> idxs, string label)
        {
            var (gp, cp, dd, zr) = CardAgg(idxs);
            string range = idxs.Count == 0 ? "" : $"（{defs[idxs[0]].Code}–{defs[idxs[^1]].Code}）";
            decimal full = idxs.Sum(i => defs[i].FullScore);
            string title = $"{label} · {range}{(idxs.Count > 0 && defs[idxs[0]].Type == "ItemGroup" ? " 题组" : $" {idxs.Count} 题")} · {full:0.#} 分";
            var pBlock = n == 1 ? TxtCard1P : n == 2 ? TxtCard2P : TxtCard3P;
            var sBlock = n == 1 ? TxtCard1Sub : n == 2 ? TxtCard2Sub : TxtCard3Sub;
            var tBlock = n == 1 ? TxtCard1Title : n == 2 ? TxtCard2Title : TxtCard3Title;
            tBlock.Text = title;
            pBlock.Text = PText(gp, cp);
            sBlock.Text = SubText(dd, zr);
        }
        FillCard(1, p1, "卷1");
        FillCard(2, p2, "卷2");
        var grpIdx = defs.Select((d, i) => (d, i)).Where(x => x.d.Type == "ItemGroup").Select(x => x.i).ToList();
        if (grpIdx.Count > 0) FillCard(3, grpIdx.Take(1).ToList(), "题组");
        else { TxtCard3Title.Text = "题组"; TxtCard3P.Text = "—"; TxtCard3Sub.Text = "本科没有题组列（如 一.11-15）"; }

        // ── 右栏：临界段该讲哪几题 / 0 分率最高 ──
        decimal fullScore = set.FullScore;
        decimal margin = _book.Settings.CriticalMargin;
        decimal passLine = Math.Round(fullScore * 0.60m, 2);
        int cohortN = grade?.Items.FirstOrDefault(x => x.CohortN > 0)?.CohortN ?? 0;
        TxtGapHead.Text = $"及格线 ±{margin:0.#}（{passLine - margin:0.#}–{passLine + margin:0.#} 分）· 年级 {(cohortN > 0 ? cohortN + " 人" : "样本不足")} · 只比 ≥{passLine:0.#} 分群体低 ≥10pp 的题";

        var gaps = new List<DiagGapVm>();
        if (grade != null)
        {
            var src = grade.Items.Where(x => x.Type != "SubItem" && x.CohortGap != null && x.CohortN > 0).OrderBy(x => x.CohortGap).ToList();
            var pick = src.Where(x => x.CohortGap <= -10.0).Take(5).ToList();
            if (pick.Count == 0) pick = src.Take(4).ToList();
            foreach (var x in pick)
            {
                double cohortP = x.CohortP ?? 0, passedP = cohortP - (x.CohortGap ?? 0);
                gaps.Add(new DiagGapVm
                {
                    Title = $"{x.Code}（{x.Mean:0.#} 分）",
                    GapText = $"{x.CohortGap:0.0}pp",
                    Detail = $"临界段得分率 {cohortP:0.0}% vs ≥{passLine:0.#} 分群体 {passedP:0.0}%（低 {Math.Abs(x.CohortGap ?? 0):0.0}pp）"
                });
            }
        }
        GapItems.ItemsSource = gaps;

        var zeros = grade?.Items.Where(x => x.Type != "SubItem").OrderByDescending(x => x.ZeroRate).Take(4)
            .Select(x => new DiagZeroVm { Code = x.Code, RateText = $"{x.ZeroRate:0.0}%" }).ToList() ?? new List<DiagZeroVm>();
        ZeroItems.ItemsSource = zeros;
        TxtZeroHead.Text = zeros.Count == 0 ? "0 分率最高（全卷）：暂无年级统计" : "0 分率最高（全卷）";

        // ── 知识点掌握（按标签聚合，最薄弱排前）──
        var kn = GradeKnowledge.Aggregate(set, grade, cs);
        if (kn.Count == 0)
        {
            TxtKnowledgeEmpty.Text = "还没有知识点标签：点上方「给题目加知识点标签…」手工填，或从 Excel 表格导入。";
            KnowledgeItems.ItemsSource = null;
        }
        else
        {
            int total = kn.Count;
            var top = kn.Take(10).ToList();
            TxtKnowledgeHead.Text = $"知识点掌握（共 {total} 个标签，按掌握率从低到高{(total > 10 ? "，列最弱 10 个" : "")}）";
            TxtKnowledgeEmpty.Text = cs == null
                ? "未选班级：掌握率按年级口径；顶部选班可看本班与年级差。"
                : "掌握率 = 该标签下各题均分之和 ÷ 满分之和；<60% 标红为薄弱。";
            KnowledgeItems.ItemsSource = top.Select(x =>
            {
                double? mastery = x.Mastery;
                string rate = mastery == null ? "—" : (x.ClassP != null ? "本班 " : "年级 ") + mastery.Value.ToString("0.0") + "%";
                string sub = "题 " + string.Join("、", x.Codes);
                if (x.GradeP != null && x.ClassP != null) sub += $" · 年级 {x.GradeP:0.0}%";
                if (x.DeltaP != null) sub += $" · Δ{(x.DeltaP >= 0 ? "+" : "")}{x.DeltaP:0.0}pp";
                return new KnowledgeVm
                {
                    Title = x.Tag + (x.Weak ? " · 薄弱" : ""),
                    Sub = sub,
                    RateText = rate,
                    TitleBrush = Br(x.Weak ? "#DC2626" : "#0F172A"),
                    RateBrush = Br(x.Weak ? "#DC2626" : "#1D4ED8")
                };
            }).ToList();
        }

        var hint = new StringBuilder();
        if (cs != null && grade != null)
        {
            var weak = cs.Items.Where((x, i) => i < grade.Items.Count && x.Type != "SubItem" && Math.Abs(x.P - grade.Items[i].P) >= 20.0)
                .OrderByDescending(x => x.Type == "SubItem" ? 0 : Math.Abs(x.P - grade.Items[cs.Items.IndexOf(x)].P)).Take(4).ToList();
            hint.AppendLine(weak.Count == 0 ? $"{cls}：与年级差 < 20pp 的题，不出偏弱提示。" : $"{cls} 明显偏弱（|Δ|≥20pp）：" + string.Join("、", weak.Select(x => $"{x.Code}（{x.P - grade.Items[cs.Items.IndexOf(x)].P:+0.0;-0.0}pp）")));
        }
        if (cs == null && cls.Length == 0) hint.AppendLine("顶部「班级」选一个班后，显示本班逐题得分率与临界生 × 小题热力。");
        hint.AppendLine("班级不出区分度 D（n≈50 不稳）；D / r / 临界段只按年级口径；题组只出组级。");
        DiagHint.Text = hint.ToString().TrimEnd();
        Status($"逐题诊断：{subj} · {set.Items.Count} 列 · {set.Source} · 统计 {(grade != null ? grade.UpdatedAt : "未生成")}");

        BuildHeat(set, grade, cs, cls, sh => sh);
        ApplyDiagView();
    }

    // 传一个「取本班成绩单」的小函数，避免把构建热力与刷新入口绑死
    void BuildHeat(ExamItemSet set, ItemStats? grade, ItemStats? cs, string cls, Func<ExamSheet?, ExamSheet?> _)
    {
        HeatHost.Children.Clear();
        TxtCommonLoss.Text = ""; LossItems.ItemsSource = null;
        TxtPersonHead.Text = ""; TxtPersonRate.Text = "—"; TxtPersonSub.Text = ""; TxtPersonTip.Text = "";
        TxtPersonRateMine.Text = TxtPersonRateClass.Text = TxtPersonRateGrade.Text = "—";
        PersonBarMine.Width = PersonBarClass.Width = PersonBarGrade.Width = 0;
        _heatSuppress = true; HeatStuCombo.ItemsSource = null; _heatSuppress = false;
        _heatStudents = new();

        if (_exam == null) return;
        if (cls.Length == 0)
        {
            HeatHost.Children.Add(new TextBlock
            {
                Text = "先在顶部「班级」里选一个班：热力按本班临界生（冲级 + 守线）列出，逐题失分 = 满分 − 得分。",
                Foreground = Br("#64748B"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6)
            });
            return;
        }
        var subj = set.Subject;
        var sh = _book.Sheets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && s.Subject == subj && s.ClassKey == cls);
        if (sh == null)
        {
            HeatHost.Children.Add(new TextBlock { Text = $"本班没有 {subj} 成绩单。", Foreground = Br("#64748B"), FontSize = 12.5, Margin = new Thickness(6) });
            return;
        }
        if (!_matrixCache.TryGetValue(set.Id, out var matrix)) { matrix = GradeStore.LoadMatrix(set.Id); _matrixCache[set.Id] = matrix; }
        if (matrix == null)
        {
            HeatHost.Children.Add(new TextBlock { Text = "逐题矩阵文件不存在（items/<id>.json），请重新导入逐题表。", Foreground = Br("#64748B"), FontSize = 12.5, Margin = new Thickness(6) });
            return;
        }
        _heatSheet = sh; _heatSet = set; _heatMatrix = matrix; _heatGradeStats = grade; _heatClassStats = cs;

        var crit = GradeCalculator.Critical(sh).OrderByDescending(c => c.Score).ThenBy(c => c.StudentId, StringComparer.Ordinal).ToList();
        if (crit.Count == 0)
        {
            HeatHost.Children.Add(new TextBlock
            {
                Text = $"本班当前没有临界生（临界幅度 {sh.CriticalMargin:0.##} 分，等级线见「等级分与目标…」）。",
                Foreground = Br("#64748B"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6)
            });
            return;
        }

        var defs = set.Items;
        double cellW = 34, nameW = 70, typeW = 48, scoreW = 42, rateW = 44, totalW = 46;
        var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Background = Br("#F1F5F9") };
        void AddHead(string t, double w)
        {
            header.Children.Add(new Border
            {
                Width = w, Padding = new Thickness(2, 4, 2, 4),
                Child = new TextBlock { Text = t, FontSize = 10.5, Foreground = Br("#475569"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center }
            });
        }
        AddHead("姓名", nameW); AddHead("类型", typeW); AddHead("分数", scoreW); AddHead("率%", rateW);
        foreach (var d in defs) AddHead(d.Code, cellW);
        AddHead("合计", totalW);
        HeatHost.Children.Add(header);

        var lossByItem = new double[defs.Count];
        var lossCntByItem = new int[defs.Count];
        var scale = new double[defs.Count];
        var data = new List<(HeatStuVm vm, string sid, string name, decimal score, string band, CriticalStudent crit, List<double?> losses, int rank)>();
        var okRows = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null).OrderByDescending(r => r.Score).ToList();
        var rankOf = new Dictionary<string, int>();
        for (int i = 0; i < okRows.Count; i++) rankOf[okRows[i].StudentId] = i + 1;

        foreach (var c in crit)
        {
            var stu = _book.Students.FirstOrDefault(s => s.Id == c.StudentId);
            string name = !string.IsNullOrWhiteSpace(stu?.Name) ? stu!.Name : "（待重导）"; // 旧版同考号覆盖后待重导原表补回姓名
            var row = sh.Rows.FirstOrDefault(r => r.StudentId == c.StudentId);
            decimal score = row?.Score ?? c.Score;
            string band = row != null ? GradeCalculator.RowBand(sh, row) : c.Band;
            matrix.Rows.TryGetValue(c.StudentId, out var arr);
            var losses = new List<double?>();
            for (int i = 0; i < defs.Count; i++)
            {
                decimal? sv = null;
                if (arr != null)
                {
                    int idx = matrix.Items.IndexOf(defs[i].Code);
                    if (idx < 0) idx = i;
                    if (idx < arr.Count) sv = arr[idx];
                }
                if (sv == null) { losses.Add(null); continue; }
                double loss = Math.Max(0, (double)(defs[i].FullScore - sv.Value));
                losses.Add(loss);
                if (loss > 0) { lossByItem[i] += loss; lossCntByItem[i]++; }
            }
            data.Add((new HeatStuVm { Id = c.StudentId, Text = $"{name} · {score:0.#}" }, c.StudentId, name, score, band, c, losses, rankOf.TryGetValue(c.StudentId, out var rk) ? rk : 0));
        }

        // 按列缩放：最重失分格 ≥ 9 → 深色；否则按满分比例给刻度
        for (int i = 0; i < defs.Count; i++) scale[i] = Math.Max(1, (double)defs[i].FullScore);

        static System.Windows.Media.Brush LossBg(double loss)
            => loss <= 2 ? Br("#FDE8D7") : loss <= 4 ? Br("#F8C9A4") : loss <= 8 ? Br("#F09A62") : Br("#D9612B");
        static System.Windows.Media.Brush LossFg(double loss) => loss > 8 ? System.Windows.Media.Brushes.White : Br("#7C2D12");

        foreach (var d in data)
        {
            double total = 0;
            var line = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Background = System.Windows.Media.Brushes.Transparent };
            line.Children.Add(new Border
            {
                Width = nameW, Padding = new Thickness(3, 4, 2, 4),
                Child = new TextBlock { Text = d.name, FontSize = 11.5, Foreground = Br("#0F172A"), TextTrimming = TextTrimming.CharacterEllipsis }
            });
            bool guard = d.crit.Group == "守线";
            line.Children.Add(new Border
            {
                Width = typeW, Padding = new Thickness(2, 4, 2, 4),
                Child = new Border
                {
                    Background = Br(guard ? "#FEF3C7" : "#E0EDFF"), CornerRadius = new CornerRadius(8), Padding = new Thickness(4, 1, 4, 1),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Child = new TextBlock { Text = d.crit.Group, FontSize = 9.5, Foreground = Br(guard ? "#92400E" : "#1D4ED8") }
                }
            });
            line.Children.Add(new Border { Width = scoreW, Child = new TextBlock { Text = $"{d.score:0.#}", FontSize = 11.5, Foreground = Br("#0F172A"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center } });
            line.Children.Add(new Border { Width = rateW, Child = new TextBlock { Text = $"{(sh.FullScore > 0 ? d.score / sh.FullScore * 100 : 0):0.0}", FontSize = 11, Foreground = Br("#475569"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center } });

            for (int i = 0; i < defs.Count; i++)
            {
                double? loss = d.losses[i];
                string txt = loss == null ? "·" : loss.Value <= 0 ? "·" : loss.Value.ToString("0.#");
                System.Windows.Media.Brush bg = loss != null && loss.Value > 0 ? LossBg(loss.Value) : System.Windows.Media.Brushes.Transparent;
                string tip = loss == null
                    ? $"{defs[i].Code}：没有逐题得分（缺考 / 未录）"
                    : $"{defs[i].Code} 满分 {defs[i].FullScore:0.#} · 得 {(defs[i].FullScore - (decimal)loss.Value):0.#} · 失 {loss.Value:0.#}" + (defs[i].Type == "ItemGroup" ? $"（题组×{defs[i].GroupSize}，只出组级）" : "");
                line.Children.Add(new Border
                {
                    Width = cellW, Height = 22, Margin = new Thickness(1, 2, 1, 2), CornerRadius = new CornerRadius(4), Background = bg,
                    ToolTip = tip,
                    Child = new TextBlock { Text = txt, FontSize = 10.5, Foreground = loss != null && loss.Value > 0 ? LossFg(loss.Value) : Br("#94A3B8"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center }
                });
                if (loss != null) total += loss.Value;
            }
            line.Children.Add(new Border { Width = totalW, Child = new TextBlock { Text = total > 0 ? $"−{total:0.#}" : "—", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Br("#DC2626"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center } });

            var rowBorder = new Border
            {
                BorderBrush = Br("#EEF2F7"), BorderThickness = new Thickness(0, 0, 0, 1), Background = System.Windows.Media.Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "点这一行看右侧「个人失分画像」", Child = line
            };
            var vm = d.vm;
            rowBorder.MouseLeftButtonDown += (_, _) =>
            {
                _heatSuppress = true; HeatStuCombo.SelectedItem = vm; _heatSuppress = false;
                _heatStudentId = vm.Id;
                UpdateHeatPerson(vm.Id);
            };
            HeatHost.Children.Add(rowBorder);
        }

        // 共同失分题 Top 3
        var top = Enumerable.Range(0, defs.Count).Where(i => lossCntByItem[i] > 0 && defs[i].Type != "SubItem")
            .OrderByDescending(i => lossByItem[i]).Take(3).ToList();
        TxtCommonLoss.Text = top.Count == 0
            ? "这一组没有可统计的失分题。"
            : "这一组最共同的失分题：" + string.Join(" · ", top.Select(i =>
                $"{defs[i].Code}（{lossCntByItem[i]}/{crit.Count} 人 · 人均 −{(lossCntByItem[i] > 0 ? lossByItem[i] / lossCntByItem[i] : 0):0.0}）"));

        _heatStudents = data.Select(x => x.vm).ToList();
        _heatSuppress = true;
        HeatStuCombo.ItemsSource = _heatStudents;
        var pickVm = _heatStudents.FirstOrDefault(x => x.Id == _heatStudentId) ?? _heatStudents.FirstOrDefault();
        HeatStuCombo.SelectedItem = pickVm;
        _heatSuppress = false;
        if (pickVm != null) { _heatStudentId = pickVm.Id; UpdateHeatPerson(pickVm.Id); }
        HeatHint.Text = "临界生名单取本班临界（冲级 + 守线）；单元格 = 失分（满 − 得），未失分显示 ·；题组列（如 一.11-15）只出组级；0 分与缺考按当前口径显示。";
    }

    void HeatStuCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_heatSuppress) return;
        if (HeatStuCombo.SelectedItem is HeatStuVm vm) { _heatStudentId = vm.Id; UpdateHeatPerson(vm.Id); }
    }

    void UpdateHeatPerson(string sid)
    {
        if (_heatSheet == null || _heatSet == null || _heatMatrix == null) return;
        var sh = _heatSheet; var set = _heatSet; var mx = _heatMatrix;
        var row = sh.Rows.FirstOrDefault(r => r.StudentId == sid);
        var stu = _book.Students.FirstOrDefault(s => s.Id == sid);
        BtnAddCoach.IsEnabled = false;
        if (row == null || stu == null) return;
        decimal score = row.Score ?? 0;
        decimal full = sh.FullScore;
        double rate = full > 0 ? (double)(score / full * 100) : 0;
        var cr = GradeCalculator.Critical(sh).FirstOrDefault(c => c.StudentId == sid);
        var okRows = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null).OrderByDescending(r => r.Score).ToList();
        int rank = okRows.FindIndex(r => r.StudentId == sid) + 1;
        string band = GradeCalculator.RowBand(sh, row);

        TxtPersonHead.Text = $"{(string.IsNullOrWhiteSpace(stu.Name) ? "（待重导）" : stu.Name)}  {score:0.##} 分 · {band} 等"
            + (cr != null ? $" · {cr.Group} 临界（{(cr.Group == "守线" ? "超线" : "差")} {cr.Gap:0.#} 分）" : "");
        TxtPersonRate.Text = $"{rate:0.0}%";
        TxtPersonSub.Text = $"得分率（{score:0.##} / {full:0.##}）· 班排 {(rank > 0 ? rank : "—")} / {okRows.Count}"
            + (cr != null ? $" · {(cr.Group == "守线" ? $"守线 {cr.Gap:0.#} 分（别掉下去）" : $"距线 {cr.Gap:0.#} 分（补上即跨线）")}" : "");

        const double maxBar = 140.0;
        double classRate = _heatClassStats != null && full > 0 && _heatClassStats.Mean > 0
            ? _heatClassStats.Mean / (double)full * 100
            : okRows.Count > 0 ? (double)(okRows.Average(r => (double)r.Score!.Value) / (double)full * 100) : 0;
        double gradeRate = _heatGradeStats != null && full > 0 && _heatGradeStats.Mean > 0
            ? _heatGradeStats.Mean / (double)full * 100
            : classRate;
        PersonBarMine.Width = Math.Max(0, Math.Min(100, rate)) / 100 * maxBar;
        PersonBarClass.Width = Math.Max(0, Math.Min(100, classRate)) / 100 * maxBar;
        PersonBarGrade.Width = Math.Max(0, Math.Min(100, gradeRate)) / 100 * maxBar;
        TxtPersonRateMine.Text = $"{rate:0.0}%";
        TxtPersonRateClass.Text = $"{classRate:0.0}%";
        TxtPersonRateGrade.Text = $"{gradeRate:0.0}%";

        // 失分题 Top 5
        if (!mx.Rows.TryGetValue(sid, out var arr)) { LossItems.ItemsSource = null; TxtPersonTip.Text = "该生没有逐题得分矩阵行。"; BtnAddCoach.IsEnabled = false; return; }
        var grade = _heatGradeStats;
        var losses = new List<(int idx, decimal? sc, double loss)>();
        for (int i = 0; i < set.Items.Count; i++)
        {
            var def = set.Items[i];
            int idx = mx.Items.IndexOf(def.Code);
            if (idx < 0) idx = i;
            decimal? sv = idx < arr.Count ? arr[idx] : null;
            if (sv == null) continue;
            double loss = Math.Max(0, (double)(def.FullScore - sv.Value));
            losses.Add((i, sv, loss));
        }
        var top5 = losses.Where(x => x.loss > 0).OrderByDescending(x => x.loss).ThenBy(x => set.Items[x.idx].Order).Take(5).ToList();
        LossItems.ItemsSource = top5.Select(x =>
        {
            var def = set.Items[x.idx];
            var g = grade != null && x.idx < grade.Items.Count ? grade.Items[x.idx] : null;
            return new DiagLossVm
            {
                Code = def.Code,
                ScoreText = $"{x.sc:0.#} / {def.FullScore:0.#}",
                GradeText = g != null ? $"年级均 {g.Mean:0.0} · P {g.P:0.0}%" : "—",
                LossText = $"−{x.loss:0.#}"
            };
        }).ToList();

        if (top5.Count == 0)
        {
            TxtPersonTip.Text = "这位同学逐题得分没有失分（或没有可统计的失分题）。";
        }
        else
        {
            var t = top5[0];
            var def = set.Items[t.idx];
            var g = grade != null && t.idx < grade.Items.Count ? grade.Items[t.idx] : null;
            string tip = $"{def.Code} 满分 {def.FullScore:0.#} 分，你仅得 {t.sc:0.#}"
                + (g != null ? $"（年级均 {g.Mean:0.0} / 得分率 {g.P:0.0}%）" : "")
                + $"；若多拿 2 分 → +2。";
            if (cr != null)
                tip += cr.Group == "守线"
                    ? $" 当前守线临界（仅超线 {cr.Gap:0.#} 分），先把 {def.Code} 这类失分题稳住。"
                    : $" 当前{cr.Group}，距线 {cr.Gap:0.#} 分 → 补上 Top 失分题即可跨线。";
            TxtPersonTip.Text = tip;
        }
        BtnAddCoach.IsEnabled = true;
        BtnAddCoach.Content = $"加入辅导名单（备注写这 {Math.Min(5, Math.Max(1, top5.Count))} 题）";
    }

    // ── 全科对比 ─────────────────────────────────────────────
    // ── v1.5 等级达标率排位（班级总分榜 + 每科得分明细榜）──────
    void FillRankFilters(List<string> subjects, IEnumerable<string> classes)
    {
        _loading = true;
        string s0 = RankSubjectFilter.SelectedItem as string ?? "（全部）";
        string c0 = RankClassFilter.SelectedItem as string ?? "（全部）";
        RankSubjectFilter.Items.Clear(); RankClassFilter.Items.Clear();
        RankSubjectFilter.Items.Add("（全部）"); RankClassFilter.Items.Add("（全部）");
        foreach (var s in subjects) RankSubjectFilter.Items.Add(s);
        foreach (var c in classes.OrderBy(ClassSort).ThenBy(x => x, StringComparer.Ordinal)) RankClassFilter.Items.Add(c);
        RankSubjectFilter.SelectedItem = RankSubjectFilter.Items.Contains(s0) ? s0 : "（全部）";
        RankClassFilter.SelectedItem = RankClassFilter.Items.Contains(c0) ? c0 : "（全部）";
        _loading = false;
    }

    void RankFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _book == null) return;
        RefreshRanking();
    }

    void BtnRankFilterReset_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        RankSubjectFilter.SelectedIndex = 0; RankClassFilter.SelectedIndex = 0;
        _loading = false;
        RefreshRanking();
    }

    void RefreshRanking()
    {
        _rankClassRows = new List<RankClassRowVm>();
        _rankSubjectRows = new List<RankSubjectRowVm>();
        var classRows = _rankClassRows;
        var subjRows = _rankSubjectRows;
        if (_exam == null) { RankClassGrid.ItemsSource = classRows; RankSubjectGrid.ItemsSource = subjRows; return; }

        var allowed = VisibleClasses(_exam).ToHashSet();
        var sheets = _book.Sheets.Where(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject
                                             && allowed.Contains(s.ClassKey)).ToList();
        var subjects = OrderedSubjects(sheets.Select(s => s.Subject)).Where(CanSeeSubject).ToList();
        bool zeroAs = _book.Settings.CountZeroAsAttended;
        var w = _book.Settings.RankWeights ?? new RankWeights();

        var perSubj = GradeRanking.ComputeSubjects(_book, _exam, allowed, subjects, zeroAs, w);
        var perClass = GradeRanking.ComputeClasses(perSubj);
        FillRankFilters(subjects, perClass.Select(x => x.ClassKey));

        foreach (var c in perClass.OrderBy(x => x.Rank).ThenBy(x => x.ClassKey, GradeConst.ClassComparer))
            classRows.Add(new RankClassRowVm
            {
                Rank = c.Rank, RankCount = c.RankCount, ClassKey = c.ClassKey,
                APlusScore = c.APlusScore, BPlusScore = c.BPlusScore, BScore = c.BScore,
                AvgScore = c.AvgScore, Total = c.Total,
                SubjectCount = perSubj.Count(x => x.ClassKey == c.ClassKey)
            });

        string fs = RankSubjectFilter.SelectedItem as string ?? "（全部）";
        string fc = RankClassFilter.SelectedItem as string ?? "（全部）";
        var shown = perSubj.Where(x => (fs == "（全部）" || x.Subject == fs) && (fc == "（全部）" || x.ClassKey == fc))
            .OrderBy(x => x.Subject, StringComparer.Ordinal).ThenBy(x => x.Rank).ThenBy(x => x.ClassKey, GradeConst.ClassComparer).ToList();
        foreach (var s in shown)
            subjRows.Add(new RankSubjectRowVm
            {
                Subject = s.Subject, ClassKey = s.ClassKey, Rank = s.Rank, RankCount = s.RankCount, Attended = s.Attended,
                APlusCount = s.APlusCount, APlusTarget = s.APlusTarget, APlusRatePct = s.APlusRate * 100m, APlusScore = s.APlusScore,
                BPlusCount = s.BPlusCount, BPlusTarget = s.BPlusTarget, BPlusRatePct = s.BPlusRate * 100m, BPlusScore = s.BPlusScore,
                BCount = s.BCount, BTarget = s.BTarget, BRatePct = s.BRate * 100m, BScore = s.BScore,
                ClassMean = s.ClassMean, GradeMean = s.GradeMean, AvgRatePct = s.AvgRate * 100m, AvgScore = s.AvgScore, Total = s.Total
            });
        TxtRankFilterInfo.Text = $"显示 {shown.Count} / {perSubj.Count} 行"
            + (fs != "（全部）" || fc != "（全部）" ? $"（科目：{fs} · 班级：{fc}）" : "");

        foreach (var c in RankClassGrid.Columns) c.SortDirection = null;
        foreach (var c in RankSubjectGrid.Columns) c.SortDirection = null;
        RankClassGrid.ItemsSource = classRows;
        RankSubjectGrid.ItemsSource = subjRows;
        TxtRankScope.Text = $"权重 A+ {w.APlus:0.##} / B+ {w.BPlus:0.##} / B {w.B:0.##} / 均分 {w.Average:0.##}"
            + $"　·　班级 {perClass.Count} 个 · 科目 {subjects.Count} 科 · 达标率 = 达标人数 ÷ 目标人数（可超 100%，单项封顶）";
        if (perClass.Count == 0)
            Status("达标率排位暂无数据：先导入成绩表 / 等级分数线，或当前账号没有可看的班。");
    }

    void BtnRankWeights_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        if (!CanManage)
        { MessageBox.Show(OwnerWin, "科任老师帐号不能改权重（全局设置），请用班主任 / 管理员帐号。", "达标率权重", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var win = new GradeRankWeightWindow(_book.Settings.RankWeights ??= new RankWeights()) { Owner = OwnerWin };
        win.ShowDialog();
        if (!win.Changed) return;
        SaveBook();
        RefreshRanking();
        var w = _book.Settings.RankWeights;
        Status($"达标率权重已保存：A+ {w.APlus:0.##} / B+ {w.BPlus:0.##} / B {w.B:0.##} / 均分 {w.Average:0.##}（班级总分榜与每科明细已重算）");
    }

    void CompareRankBasis_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _book == null || _exam == null) return;
        string basis = CompareRankBasisCombo.SelectedItem as string ?? "等级得分";
        if (basis == s_compareRankBasis) return;
        s_compareRankBasis = basis;
        RefreshCompare();
        Status($"单科横向对比：本班在年级排位改按「{basis}」排名。");
    }

    void RefreshCompare()
    {
        RefreshRanking();
        _compareRows = new List<CompareRowVm>();
        string basis = CompareRankBasisCombo.SelectedItem as string ?? "等级得分";
        if (basis != "等级得分" && basis != "平均分") basis = "等级得分";
        bool byMean = basis == "平均分";
        ColCompareRank.Header = byMean ? "本班在年级排位（平均分）" : "本班在年级排位（等级得分）";
        TxtCompareRankNote.Text = (byMean
            ? "按本班均分在各班中降序排（同分并列）"
            : "按等级得分（A+/B+/B/均分四项加权，与「每科得分明细」同口径；同分并列）")
            + (GradeTotalView.IsTotalSubject(SelectedMainSubject) ? $" · 全科对比始终按各科展示（当前统计科目：{SelectedMainSubject}）" : "");
        if (_exam == null) { CompareGrid.ItemsSource = _compareRows; return; }
        var cls = SelectedClass;
        var allowed = VisibleClasses(_exam).ToHashSet();
        var sheets = _book.Sheets.Where(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && allowed.Contains(s.ClassKey)).ToList();
        if (cls.Length == 0)
        {
            _compareRows.Add(new CompareRowVm { Subject = "请在上方「班级」里选一个班查看横向对比" });
            CompareGrid.ItemsSource = _compareRows;
            return;
        }
        bool zeroAs = _book.Settings.CountZeroAsAttended;
        var w = _book.Settings.RankWeights ?? new RankWeights();
        var subjects = OrderedSubjects(sheets.Select(s => s.Subject)).Where(CanSeeSubject).ToList();
        var perSubj = GradeRanking.ComputeSubjects(_book, _exam, allowed, subjects, zeroAs, w);

        foreach (var subj in subjects)
        {
            var ss = sheets.Where(s => s.Subject == subj).ToList();
            var mine = ss.FirstOrDefault(s => s.ClassKey == cls);
            if (mine == null) continue;
            var allRows = ss.SelectMany(s => s.Rows).Where(r => r.Status == GradeConst.StatusOk && r.Score != null).ToList();
            var gradeVals = allRows.Where(r => r.Score > 0 || (r.Score == 0 && zeroAs)).Select(r => r.Score!.Value).ToList();
            var myVals = mine.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null && (r.Score > 0 || (r.Score == 0 && zeroAs))).Select(r => r.Score!.Value).ToList();
            if (myVals.Count == 0 || gradeVals.Count == 0) continue;
            double mm = myVals.Average(x => (double)x), gm = gradeVals.Average(x => (double)x);
            // 等级得分 / 达标率：本班取明细行，年级取全级汇总（分子=各班达标人数之和，分母=各班目标之和）
            var my = perSubj.FirstOrDefault(x => x.Subject == subj && x.ClassKey == cls);
            var level = GradeRanking.ComputeSubjectSummary(perSubj, subj);
            if (my == null || level == null) continue;
            // 年级四项得分：全级达标率 × 权重（与班级同样封顶）
            decimal levelScore = GradeRanking.CappedScore(level.APlusRate, w.APlus)
                + GradeRanking.CappedScore(level.BPlusRate, w.BPlus)
                + GradeRanking.CappedScore(level.BRate, w.B)
                + GradeRanking.CappedScore(1m, w.Average); // 年级自身均分率 = 1
            // 本班在年级排位：默认按等级得分（= 每科得分明细榜 Rank，同分并列）；可选按本班均分
            int rank, rankCount;
            if (byMean)
            {
                (rank, rankCount) = GradeRanking.RankByMean(perSubj, subj, cls);
            }
            else
            {
                rank = my.Rank;
                rankCount = my.RankCount;
            }
            _compareRows.Add(new CompareRowVm
            {
                Subject = subj,
                ThisMeanText = mm.ToString("0.00"), ThisMean = (decimal?)mm,
                GradeMeanText = gm.ToString("0.00"), GradeMean = (decimal?)gm,
                DiffText = (mm - gm).ToString("+0.00;-0.00;0.00"), Diff = (decimal?)(mm - gm),
                ThisCountText = myVals.Count.ToString(), ThisCount = myVals.Count,
                GradeCountText = gradeVals.Count.ToString(), GradeCount = gradeVals.Count,
                ThisAPlusText = (my.APlusRate * 100m).ToString("0.0"), ThisAPlus = my.APlusRate * 100m,
                GradeAPlusText = (level.APlusRate * 100m).ToString("0.0"), GradeAPlus = level.APlusRate * 100m,
                ThisBPlusText = (my.BPlusRate * 100m).ToString("0.0"), ThisBPlus = my.BPlusRate * 100m,
                GradeBPlusText = (level.BPlusRate * 100m).ToString("0.0"), GradeBPlus = level.BPlusRate * 100m,
                ThisBText = (my.BRate * 100m).ToString("0.0"), ThisB = my.BRate * 100m,
                GradeBText = (level.BRate * 100m).ToString("0.0"), GradeB = level.BRate * 100m,
                ThisLevelText = my.Total.ToString("0.00"), ThisLevel = my.Total,
                GradeLevelText = levelScore.ToString("0.00"), GradeLevel = levelScore,
                RankText = rank > 0 ? $"{rank} / {rankCount}" : "—", Rank = rank > 0 ? rank : null, RankCount = rankCount
            });
        }
        var totals = !IsSubjectTeacher || SeeAllSubjects
            ? _book.Totals.Where(t => t.ExamId == _exam.Id && allowed.Contains(t.ClassKey)).ToList()
            : new List<ExamTotal>();
        foreach (var (name, sel) in new (string, Func<ExamTotal, decimal?>)[] { ("总分A", t => t.TotalA), ("总分B", t => t.TotalB), ("总分(原始)", t => t.TotalRaw) })
        {
            var my = totals.Where(t => t.ClassKey == cls).Select(sel).Where(v => v != null).Select(v => v!.Value).ToList();
            var all = totals.Select(sel).Where(v => v != null).Select(v => v!.Value).ToList();
            if (my.Count == 0 || all.Count == 0) continue;
            double mm = my.Average(v => (double)v), gm = all.Average(v => (double)v);
            _compareRows.Add(new CompareRowVm
            {
                Subject = name,
                ThisMeanText = mm.ToString("0.0"), ThisMean = (decimal?)mm,
                GradeMeanText = gm.ToString("0.0"), GradeMean = (decimal?)gm,
                DiffText = (mm - gm).ToString("+0.00;-0.00;0.00"), Diff = (decimal?)(mm - gm),
                ThisCountText = my.Count.ToString(), ThisCount = my.Count,
                GradeCountText = all.Count.ToString(), GradeCount = all.Count,
                ThisAPlusText = "—", GradeAPlusText = "—", ThisBPlusText = "—", GradeBPlusText = "—",
                ThisBText = "—", GradeBText = "—", ThisLevelText = "—", GradeLevelText = "—", RankText = "—"
            });
        }
        foreach (var c in CompareGrid.Columns) c.SortDirection = null;
        CompareGrid.ItemsSource = _compareRows;
        Status($"全科对比：{cls} · {_compareRows.Count} 行 · 等级得分 = A+/B+/B/均分四项（达标人数÷目标人数）");
    }

    // ── 班级总分榜 / 每科得分明细榜：自定义排序（班级列按真实序号，其它列按数值）──
    static List<T> SortByClass<T>(IEnumerable<T> src, Func<T, string> key, bool desc)
    {
        var rows = src.ToList();
        return desc
            ? rows.OrderByDescending(key, GradeConst.ClassComparer).ToList()
            : rows.OrderBy(key, GradeConst.ClassComparer).ToList();
    }

    void RankClassGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string key = (e.Column.Header as string ?? "").Trim();
        if (key.Length == 0) return;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        bool desc = dir == ListSortDirection.Descending;
        foreach (var c in RankClassGrid.Columns) c.SortDirection = null;
        var src = _rankClassRows;
        _rankClassRows = key switch
        {
            "排名" => SortByNum(src, r => r.Rank, desc),
            "班级" => SortByClass(src, r => r.ClassKey, desc),
            "A+得分" => SortByNum(src, r => r.APlusScore, desc),
            "B+得分" => SortByNum(src, r => r.BPlusScore, desc),
            "B得分" => SortByNum(src, r => r.BScore, desc),
            "均分得分" => SortByNum(src, r => r.AvgScore, desc),
            "班级总分" => SortByNum(src, r => r.Total, desc),
            "科目数" => SortByNum(src, r => r.SubjectCount, desc),
            _ => src
        };
        RankClassGrid.ItemsSource = _rankClassRows;
        e.Column.SortDirection = dir;
    }

    void RankSubjectGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string key = (e.Column.Header as string ?? "").Trim();
        if (key.Length == 0) return;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        bool desc = dir == ListSortDirection.Descending;
        foreach (var c in RankSubjectGrid.Columns) c.SortDirection = null;
        var src = _rankSubjectRows;
        _rankSubjectRows = key switch
        {
            "科目" => SortByText(src, r => r.Subject, desc),
            "班级" => SortByClass(src, r => r.ClassKey, desc),
            "排名" => SortByNum(src, r => r.Rank, desc),
            "实考" => SortByNum(src, r => r.Attended, desc),
            "A+人数" => SortByNum(src, r => r.APlusCount, desc),
            "A+目标" => SortByNum(src, r => r.APlusTarget, desc),
            "A+达标率%" => SortByNum(src, r => r.APlusRatePct, desc),
            "A+得分" => SortByNum(src, r => r.APlusScore, desc),
            "B+人数" => SortByNum(src, r => r.BPlusCount, desc),
            "B+目标" => SortByNum(src, r => r.BPlusTarget, desc),
            "B+达标率%" => SortByNum(src, r => r.BPlusRatePct, desc),
            "B+得分" => SortByNum(src, r => r.BPlusScore, desc),
            "B人数" => SortByNum(src, r => r.BCount, desc),
            "B目标" => SortByNum(src, r => r.BTarget, desc),
            "B达标率%" => SortByNum(src, r => r.BRatePct, desc),
            "B得分" => SortByNum(src, r => r.BScore, desc),
            "班均分" => SortByNum(src, r => r.ClassMean, desc),
            "级均分" => SortByNum(src, r => r.GradeMean, desc),
            "平均分率%" => SortByNum(src, r => r.AvgRatePct, desc),
            "均分得分" => SortByNum(src, r => r.AvgScore, desc),
            "科目得分" => SortByNum(src, r => r.Total, desc),
            _ => src
        };
        RankSubjectGrid.ItemsSource = _rankSubjectRows;
        e.Column.SortDirection = dir;
    }

    // ── 横向对比表排序（空值 / 「—」永远排最后）────────────────
    void CompareGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string key = (e.Column.Header as string ?? "").Trim();
        Func<CompareRowVm, decimal?>? sel = key switch
        {
            "本班均分" => r => r.ThisMean,
            "年级均分" => r => r.GradeMean,
            "差值" => r => r.Diff,
            "本班实考" => r => r.ThisCount,
            "年级实考" => r => r.GradeCount,
            "本班A+达标率%" => r => r.ThisAPlus,
            "年级A+达标率%" => r => r.GradeAPlus,
            "本班B+达标率%" => r => r.ThisBPlus,
            "年级B+达标率%" => r => r.GradeBPlus,
            "本班B达标率%" => r => r.ThisB,
            "年级B达标率%" => r => r.GradeB,
            "本班等级得分" => r => r.ThisLevel,
            "年级等级得分" => r => r.GradeLevel,
            _ => key.StartsWith("本班在年级排位", StringComparison.Ordinal) ? (r => r.Rank) : null
        };
        if (sel == null) return;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var c in CompareGrid.Columns) c.SortDirection = null;
        _compareRows = SortByNum(_compareRows, sel, dir == ListSortDirection.Descending);
        CompareGrid.ItemsSource = _compareRows;
        e.Column.SortDirection = dir;
    }

    // ── 导入 ─────────────────────────────────────────────────
    /// <summary>补 / 改考试时间（v1.2）：成长轨迹时间轴与入学届推算都靠它。</summary>
    void BtnExamDate_Click(object sender, RoutedEventArgs e)
    {
        if (_book.Exams.Count == 0) { MessageBox.Show(OwnerWin, "还没有考试，先导入成绩表或新建考试。", "考试时间", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        // 全部考次都能补；默认只列没日期的，其余也可在窗口里改（不筛也行，这里给用户选择）
        var missing = _book.Exams.Where(x => string.IsNullOrWhiteSpace(x.Date)).Select(x => x.Id).ToList();
        var win = new GradeExamDateWindow(_book, missing.Count > 0 ? missing : null) { Owner = OwnerWin };
        win.ShowDialog();
        if (win.Changed)
        {
            SaveBook();
            ReloadAll(_exam?.Id);
            Status("考试时间已更新，成长轨迹时间轴会按新时间排。");
        }
    }

    // v1.2f：专门的「导入等级分数线…」入口（预览 + 选考次；各科线 + 总分A / 总分B / 总分等级线）
    void BtnImportBands_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号不能导入等级分数线（会改全班各科等级线），请用班主任 / 管理员帐号，或请班主任导入。", "导入等级分数线", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "选择《等级分数线》工作簿（年级|等级|总分A|总分B|总分|各科）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx" };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        if (!GradeImporter.ReadBandTable(dlg.FileName, out var table, out var err))
        {
            MessageBox.Show(OwnerWin, "这份表读不出来：" + err + "\n\n需要《等级分数线》表：表头有「等级」+ 各科指标（总分A / 总分B / 总分 / 语文 / 数学 …），下面有 A+ / A / B+ / B 四行（可带「平均分」行）。",
                "导入等级分数线", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var win = new GradeBandImportWindow(_book, table, _exam?.Id ?? "", System.IO.Path.GetFileName(dlg.FileName)) { Owner = OwnerWin };
        win.ShowDialog();
        if (!win.Confirmed) return;
        var r = GradeImporter.ImportBands(dlg.FileName, _book, new ImportOptions { BandExamId = win.SelectedExamId });
        if (r.Ok) SaveBook();
        var msg = (r.Ok ? "已导入：" : "未导入：") + r.Message;
        if (r.Warnings.Count > 0) msg += "\n\n" + string.Join("\n", r.Warnings.Select(w => "· " + w));
        MessageBox.Show(OwnerWin, msg, "导入等级分数线", MessageBoxButton.OK, r.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        if (r.Ok) ReloadAll(win.SelectedExamId);
    }

    void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        // v1.2：导入前先问考试时间（可空 = 自动识别标题/文件名/表内）；成长轨迹时间轴靠它
        string? importDate = null;
        var pre = new GradeExamDateWindow(_book, null, preImport: true) { Owner = OwnerWin };
        pre.ShowDialog();
        if (pre.Cancelled) return;
        importDate = pre.InputDate;
        if (importDate == null) return;

        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "选择成绩表（可多选）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", Multiselect = true };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        string? firstExamId = null;
        var log = new StringBuilder();
        int okN = 0, failN = 0;
        foreach (var path in dlg.FileNames)
        {
            var name = Path.GetFileName(path);
            var tpl = GradeImporter.DetectTemplate(path);
            if (IsSubjectTeacher)
            {
                if (tpl is "T6" or "T7" or "T8" or "T9")
                {
                    failN++;
                    log.AppendLine($"[跳过] {name}：科任老师帐号不导整班成绩表 / 等级线 / 起点指标（请班主任导）；科任可导本学科单科逐题表，或在逐题诊断里补录子题分。");
                    continue;
                }
                if (tpl == "T5" && MySubject.Length > 0)
                {
                    var ps = GradeImporter.ProbeItemSheetSubject(path);
                    if (ps.Length > 0 && GradeConst.NormSubject(ps) != GradeConst.NormSubject(MySubject))
                    {
                        failN++;
                        log.AppendLine($"[跳过] {name}：科任老师帐号（任教科：{MySubject}）只能导本学科的单科逐题表（这张是 {ps}）。");
                        continue;
                    }
                }
            }
            if (tpl == "T7")
            {
                var bind = _exam;
                if (bind == null) { failN++; log.AppendLine($"[跳过] {name}：等级分数线表不含考试名，请先选/先导入一场考试再导。"); continue; }
                var r = GradeImporter.Import(path, _book, new ImportOptions { BandExamId = bind.Id, ExamDate = importDate });
                if (r.Ok) okN++; else failN++;
                log.AppendLine((r.Ok ? "[成功] " : "[失败] ") + r.Message);
                foreach (var w in r.Warnings.Take(3)) log.AppendLine("   · " + w);
                continue;
            }
            if (tpl == "T8")
            {
                failN++;
                log.AppendLine($"[跳过] {name}：含「起点指标」——默认不接，不会自动当目标人数导入；要接请点「导入起点目标…」并确认。");
                continue;
            }
            if (tpl == "未知")
            {
                failN++;
                log.AppendLine($"[跳过] {name}：认不出这张表的版式（支持：单科逐题表 / 考生成绩表 / 等级分数线表 / 简明成绩表）。");
                continue;
            }
            var res = GradeImporter.Import(path, _book, new ImportOptions { ExamDate = importDate });
            if (res.Ok) { okN++; if (firstExamId == null) firstExamId = res.ExamId; }
            else failN++;
            log.AppendLine((res.Ok ? "[成功] " : "[失败] ") + res.Message);
            foreach (var w in res.Warnings.Take(3)) log.AppendLine("   · " + w);
        }
        if (okN > 0)
        {
            // v1.2：导入后立刻自动匹配花名册（默认自动，错了可在校对窗口改）
            var rb = GradeRoster.Rebuild(_book);
            var rv = GradeRoster.Review(_book);
            SaveBook();
            log.AppendLine();
            log.AppendLine("── 花名册自动匹配 ──");
            log.AppendLine(rv.SummaryText());
            foreach (var w in rb.Warnings.Take(3)) log.AppendLine("   · " + w);
            if (rv.Suspicious + rv.Unlinked > 0)
                log.AppendLine("   → 有待确认项，请到「花名册… → 匹配校对」人工修正（可部分 / 全部改）");

            // v1.2：考试时间没识别到的，让用户补（成长轨迹时间轴 + 入学届推算都靠它）
            var missingDate = _book.Exams
                .Where(e => string.IsNullOrWhiteSpace(e.Date))
                .Select(e => e.Id).ToList();
            if (missingDate.Count > 0)
            {
                log.AppendLine();
                log.AppendLine($"── 考试时间 ──\n有 {missingDate.Count} 场没识别到考试时间，下面补一下");
                var dw = new GradeExamDateWindow(_book, missingDate) { Owner = OwnerWin };
                dw.ShowDialog();
                if (dw.Changed)
                {
                    SaveBook();
                    log.AppendLine($"已补 {missingDate.Count} 场的考试时间（有日更准，成长轨迹时间轴会按它排）");
                }
            }
        }
        var msg = $"导入完成：成功 {okN} 份 · 失败 {failN} 份\n\n" + log;
        if (msg.Length > 1800) msg = msg[..1800] + "\n…（已截断）";
        MessageBox.Show(OwnerWin, msg, "导入成绩表", MessageBoxButton.OK, failN > 0 && okN == 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        ReloadAll(firstExamId ?? _exam?.Id);
    }

    // ── 起点指标 → 目标人数（默认不接；必须老师明确确认）──────────
    void BtnImportStartTargets_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号不能导入起点目标（会改全部科的目标人数），请用班主任 / 管理员帐号。", "导入起点目标", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_exam == null)
        {
            MessageBox.Show(OwnerWin, "先在顶部「考试」里选好要导入目标的考次。", "导入起点目标", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "选择含「起点指标」的工作簿（如《教师达标统计表》）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx" };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        var examId = _exam.Id;
        var ok = MessageBox.Show(OwnerWin,
            "把《教师达标统计表》的「起点指标」当成本次「目标人数」？\n\n" +
            $"考次：{_exam.Title}\n" +
            "· 只写入各班 A+ / A / B+ / B 的目标人数（按班 × 按科）\n" +
            "· 起点 = 上一次基线人数，不是本次目标；写入后「目标来源」标为「起点指标（起点≠目标）」，重算口径时不会覆盖这些目标\n" +
            "· C 档目标、合成总分（总分A / 总分B / 总分）目标不受影响\n\n" +
            "默认不接——只有你点「是」才会覆盖目标人数。确定导入吗？",
            "起点指标 → 目标人数（默认不接）", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (ok != MessageBoxResult.Yes) return;
        var r = GradeImporter.ImportStartTargets(dlg.FileName, _book, examId);
        if (r.Ok) SaveBook();
        var msg = (r.Ok ? "已导入：" : "未导入：") + r.Message;
        if (r.Warnings.Count > 0) msg += "\n\n" + string.Join("\n", r.Warnings.Select(w => "· " + w));
        MessageBox.Show(OwnerWin, msg, "导入起点目标", MessageBoxButton.OK, r.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        if (r.Ok) ReloadAll(examId);
    }

    // ── 补录题组子题分（v0.7 拍板第 2 条）────────────────────
    void BtnSubScores_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null || SelectedItemSubject.Length == 0)
        {
            MessageBox.Show(OwnerWin, "先在顶部「逐题科目」里选一个有逐题表的科目。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var subj = SelectedItemSubject;
        var set = _book.ItemSets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Subject == subj);
        if (set == null) return;
        var groups = set.Items.Where(i => i.Type == "ItemGroup" && i.GroupSize > 0).OrderBy(i => i.Order).ToList();
        if (groups.Count == 0)
        {
            MessageBox.Show(OwnerWin, $"「{subj}」没有题组列（如 一.11-15），无需补录子题分。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (SelectedClass.Length == 0)
        {
            MessageBox.Show(OwnerWin, "先在顶部「班级」里选一个班，再选学生补录子题分（子题分按学生记）。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var cls = SelectedClass;
        var sh = _book.Sheets.FirstOrDefault(s => s.ExamId == _exam.Id && s.Kind == GradeConst.KindSubject && s.Subject == subj && s.ClassKey == cls);
        var matrix = GradeStore.LoadMatrix(set.Id);
        if (sh == null || matrix == null)
        {
            MessageBox.Show(OwnerWin, "这个班没有该科成绩单，或逐题矩阵文件不存在。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var stuList = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null && matrix.Rows.ContainsKey(r.StudentId))
            .Select(r => _book.Students.FirstOrDefault(x => x.Id == r.StudentId)).Where(x => x != null).Select(x => x!)
            .OrderBy(x => x.ExamNo, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
        if (stuList.Count == 0)
        {
            MessageBox.Show(OwnerWin, "这个班没有可补录的学生（逐题矩阵里没有本班行）。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var win = new Window
        {
            Title = $"补录子题分 · {subj} · {cls}", Owner = OwnerWin, Width = 580, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White,
            FontFamily = FontFamily, Padding = new Thickness(18, 14, 18, 12)
        };
        var root = new WinStack { Orientation = WinOrientation.Vertical };
        WinTextBlock Lbl(string t) => new WinTextBlock { Text = t, Foreground = System.Windows.Media.Brushes.DimGray, FontSize = 12, Margin = new Thickness(0, 6, 0, 2) };
        root.Children.Add(Lbl("学生（本班 · 逐题得分已导入）"));
        var stuCombo = new WinCombo { ItemsSource = stuList.Select(s => $"{s.ExamNo}  {s.Name}").ToList(), Width = 300, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        root.Children.Add(stuCombo);
        root.Children.Add(Lbl("题组列"));
        var grpCombo = new WinCombo { ItemsSource = groups.Select(g => $"{g.Code}（{g.FullScore:0.#} 分 · {g.GroupSize} 题）").ToList(), Width = 300, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, SelectedIndex = 0 };
        root.Children.Add(grpCombo);
        var groupScoreBlock = new WinTextBlock { Margin = new Thickness(0, 8, 0, 2), Foreground = System.Windows.Media.Brushes.Black };
        root.Children.Add(groupScoreBlock);
        var pad = new WrapPanel { Orientation = WinOrientation.Horizontal };
        root.Children.Add(pad);
        root.Children.Add(new WinTextBlock
        {
            Text = "空着不填按 0 记；Σ子题 必须等于组得分才能保存。子题分只作个人失分画像参考，不改组得分、不出题号排名；未补录时只出组级。",
            FontSize = 12, Foreground = System.Windows.Media.Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Width = 520, Margin = new Thickness(0, 8, 0, 0)
        });

        void Rebuild()
        {
            pad.Children.Clear();
            if (stuCombo.SelectedIndex < 0 || grpCombo.SelectedIndex < 0) return;
            var stu = stuList[stuCombo.SelectedIndex];
            var grp = groups[grpCombo.SelectedIndex];
            int idx = matrix.Items.IndexOf(grp.Code);
            decimal? gs = idx >= 0 && idx < matrix.Rows[stu.Id].Count ? matrix.Rows[stu.Id][idx] : null;
            groupScoreBlock.Text = $"{grp.Code} 组得分：{gs?.ToString("0.##") ?? "—"}（满分 {grp.FullScore:0.#}）· 请填 {grp.GroupSize} 个子题分";
            List<decimal?>? pre = null;
            if (matrix.SubRows != null && matrix.SubRows.TryGetValue(stu.Id, out var gm) && gm.TryGetValue(grp.Code, out var pv)) pre = pv;
            for (int i = 0; i < grp.GroupSize; i++)
            {
                var box = new WinStack { Orientation = WinOrientation.Vertical, Margin = new Thickness(0, 0, 8, 0) };
                box.Children.Add(Lbl($"第{i + 1}题"));
                var tb = new WinText { Width = 56, Text = pre != null && i < pre.Count ? (pre[i]?.ToString("0.##") ?? "") : "" };
                box.Children.Add(tb);
                pad.Children.Add(box);
            }
        }
        stuCombo.SelectionChanged += (_, _) => Rebuild();
        grpCombo.SelectionChanged += (_, _) => Rebuild();
        stuCombo.SelectedIndex = 0;
        Rebuild();

        var btns = new WinStack { Orientation = WinOrientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var tplBtn = new Button { Content = "导出表格模板…", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), ToolTip = "导出本班子题分补录模板（考号 / 姓名 + 每个题组每个子题一列），填完可再点「从表格导入…」" };
        var impBtn = new Button { Content = "从表格导入…", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0), ToolTip = "按模板格式一次导入全班子题分：空着=0，Σ子题须=组得分；整组空白=不改原值" };
        var okBtn = new Button { Content = "保存子题分", Width = 100, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new Button { Content = "关闭", Width = 72, Padding = new Thickness(8, 5, 8, 5), IsCancel = true };
        btns.Children.Add(tplBtn); btns.Children.Add(impBtn); btns.Children.Add(okBtn); btns.Children.Add(cancelBtn);
        root.Children.Add(btns);
        win.Content = new Border { Padding = new Thickness(22, 16, 22, 14), Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) } };
        cancelBtn.Click += (_, _) => win.Close();
        okBtn.Click += (_, _) =>
        {
            if (stuCombo.SelectedIndex < 0 || grpCombo.SelectedIndex < 0) return;
            var stu = stuList[stuCombo.SelectedIndex];
            var grp = groups[grpCombo.SelectedIndex];
            var vals = new List<decimal?>();
            foreach (var child in pad.Children)
            {
                if (child is not WinStack stp) continue;
                foreach (var cc in stp.Children)
                {
                    if (cc is not WinText tb) continue;
                    var txt = tb.Text.Trim();
                    if (txt.Length == 0) { vals.Add(null); continue; }
                    if (!decimal.TryParse(txt, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) || d < 0 || d > grp.FullScore)
                    {
                        MessageBox.Show(win, $"「{txt}」不是有效分数（0–{grp.FullScore:0.#}）。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    vals.Add(d);
                }
            }
            if (vals.Count != grp.GroupSize)
            {
                MessageBox.Show(win, "子题数量不对，请关闭后重开窗口。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!GradeCalculator.SetSubScores(_book, set, matrix, stu.Id, grp.Code, vals, out var msg))
            {
                MessageBox.Show(win, msg + "\n\n提示：空着的题按 0 记；必须 Σ子题 = 组得分。", "补录子题分", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (Store.EnablePersistence)
            {
                GradeStore.SaveMatrix(matrix);
                if (!string.IsNullOrWhiteSpace(Store.LastWriteError)) Status("矩阵没存上：" + Store.LastWriteError);
            }
            _matrixCache.Remove(set.Id);
            Status($"已保存 {stu.Name} 的 {grp.Code} 子题分（{string.Join("/", vals.Select(v => v?.ToString("0.##") ?? "—"))}）");
            win.Close();
            RefreshDetail();
        };
        tplBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出子题分补录模板", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                FileName = SafeFileName(_exam.Title) + "_" + subj + "_" + SafeFileName(cls) + "_子题分补录模板.xlsx",
                DefaultExt = ".xlsx", AddExtension = true
            };
            if (dlg.ShowDialog(win) != true) return;
            try
            {
                GradeSubScoreSheet.ExportTemplate(_book, _exam, set, sh, matrix, dlg.FileName);
                string cols = string.Join("、", groups.Select(g => $"{g.Code}-1 … {g.Code}-{g.GroupSize}"));
                MessageBox.Show(win, $"已导出模板：{stuList.Count} 名学生 × {groups.Count} 个题组。\n列名：考号 / 姓名 / {cols}\n\n在 Excel 里只填子题分（空着按 0 记；同一题组 Σ子题 必须 = 组得分；整组空白 = 不改原值），填完点「从表格导入…」。\n文件：{dlg.FileName}",
                    "导出子题分模板", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(win, "导出失败：" + ex.Message, "导出子题分模板", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        impBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "从表格导入子题分", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", Multiselect = false };
            if (dlg.ShowDialog(win) != true) return;
            try
            {
                var r = GradeSubScoreSheet.Import(_book, set, sh, matrix, dlg.FileName);
                if (r.Ok)
                {
                    if (Store.EnablePersistence)
                    {
                        GradeStore.SaveMatrix(matrix);
                        if (!string.IsNullOrWhiteSpace(Store.LastWriteError)) Status("矩阵没存上：" + Store.LastWriteError);
                    }
                    _matrixCache.Remove(set.Id);
                    Rebuild();
                }
                var sb = new StringBuilder();
                sb.AppendLine(r.Ok
                    ? $"已导入：{r.StudentsOk} 名学生 / {r.GroupsOk} 个题组子题分（已写入逐题矩阵）。"
                    : "没有写入任何子题分。");
                if (r.StudentsBlank > 0) sb.AppendLine($"{r.StudentsBlank} 名学生整组空白（视为未填，未改动原值）。");
                if (r.RowsSkipped > 0) sb.AppendLine($"{r.RowsSkipped} 行空白已跳过。");
                if (r.Errors.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"未导入 {r.Errors.Count} 条：");
                    sb.AppendLine(string.Join("\n", r.Errors.Take(10)));
                    if (r.Errors.Count > 10) sb.AppendLine("…（只列前 10 条）");
                }
                MessageBox.Show(win, sb.ToString().TrimEnd(), "表格导入子题分", MessageBoxButton.OK,
                    r.Errors.Count > 0 || !r.Ok ? MessageBoxImage.Warning : MessageBoxImage.Information);
                if (r.Ok)
                {
                    Status($"已从表格导入子题分：{r.StudentsOk} 名学生 / {r.GroupsOk} 个题组（{subj} · {cls}）");
                    RefreshDetail();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(win, "导入失败：" + ex.Message + "\n\n请确认选的是 .xlsx 文件，且表头含「考号 / 姓名」和「题组代码-第几题」列（可先点「导出表格模板…」）。",
                    "表格导入子题分", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        win.ShowDialog();
    }

    // ── 导出 ─────────────────────────────────────────────────
    static string SafeFileName(string s) => string.Join("_", (s ?? "").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>导出格式：true = 个人成绩条；false = 全班总表；null = 两种都出。</summary>
    static bool? AskScoreSlipFormat(string what)
    {
        var r = MessageBox.Show(
            $"{what}要哪种格式？\n\n"
            + "【是】个人成绩条 —— 每个学生记录之间空一行（带剪切虚线），方便打印后切成小条发给学生\n"
            + "【否】全班总表 —— 一整张表（默认，方便自己看）\n"
            + "【取消】两种都要（出两份 / 两张工作表）\n\n"
            + "（不想导出的话，后面选保存路径时点取消即可）",
            "导出格式", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    void BtnExportScore_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null) { MessageBox.Show(OwnerWin, "先导入成绩表。", "导出", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (!CanExportDetails)
        {
            MessageBox.Show(OwnerWin, "当前是科任老师帐号：成绩口径里未开启「科任可导出全班明细」，不能导出整班成绩单。\n可导出本学科逐题统计，或请班主任在「成绩口径…」里开启（如允许）。",
                "导出成绩单", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool? slip = AskScoreSlipFormat("导出成绩单");
        bool wantSlip = slip is true or null;
        bool wantTable = slip is false or null;
        string totalSubj = GradeTotalView.IsTotalSubject(SelectedMainSubject) ? SelectedMainSubject : "";
        string suffix = totalSubj.Length > 0 ? "_" + totalSubj : "";
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "导出成绩单（默认脱敏）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = SafeFileName(_exam.Title) + suffix + (wantSlip && !wantTable ? "_成绩单_成绩条.xlsx" : "_成绩单.xlsx"), DefaultExt = ".xlsx", AddExtension = true };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        try
        {
            var opt = new ExportOptions { TotalSubject = totalSubj.Length > 0 ? totalSubj : null };
            if (SelectedClass.Length > 0) opt.ClassKey = SelectedClass;
            int n = 0;
            if (wantTable)
            {
                opt.ScoreSlip = false;
                n = GradeExporter.ExportScoreSheet(_book, _exam, dlg.FileName, opt);
            }
            if (wantSlip)
            {
                opt.ScoreSlip = true;
                var slipPath = wantTable
                    ? Path.Combine(Path.GetDirectoryName(dlg.FileName) ?? "",
                        SafeFileName(Path.GetFileNameWithoutExtension(dlg.FileName).Replace("_成绩单", "")) + "_成绩单_成绩条.xlsx")
                    : dlg.FileName;
                n = GradeExporter.ExportScoreSheet(_book, _exam, slipPath, opt);
                dlg.FileName = wantTable ? dlg.FileName : slipPath;
            }
            string modeText = slip == true ? "（个人成绩条格式）" : slip == false ? "（全班总表）" : "（总表 + 成绩条两份）";
            string scopeText = totalSubj.Length > 0 ? $" · {totalSubj} 口径" : "";
            Status($"已导出成绩单 {n} 行{scopeText}{modeText} → {dlg.FileName}");
            MessageBox.Show(OwnerWin, $"已导出 {n} 行成绩单{modeText}{scopeText}。\n口径：默认脱敏（可在「成绩口径…」里关闭）。\n文件：{(wantSlip && wantTable ? "同目录 _成绩单.xlsx 与 _成绩单_成绩条.xlsx 两份" : dlg.FileName)}",
                "导出成绩单", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { Status("导出失败：" + ex.Message); MessageBox.Show(OwnerWin, "导出失败：" + ex.Message, "导出成绩单", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    void BtnExportItems_Click(object sender, RoutedEventArgs e)
    {
        if (_exam == null) { MessageBox.Show(OwnerWin, "先导入成绩表。", "导出", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var subj = SelectedItemSubject;
        if (subj.Length == 0 || _book.ItemSets.All(s => s.ExamId != _exam.Id || s.Subject != subj))
        {
            MessageBox.Show(OwnerWin, "本场还没有逐题数据可导出。\n先在「逐题科目」里选一个有逐题表的科目（例如导入了数学逐题表后的「数学」）。", "导出逐题统计", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool? slip = AskScoreSlipFormat("导出逐题统计");
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = "导出逐题统计", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = SafeFileName(_exam.Title) + "_" + subj + (slip == true ? "_逐题成绩条.xlsx" : "_逐题统计.xlsx"), DefaultExt = ".xlsx", AddExtension = true };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        try
        {
            var opt = new ExportOptions();
            if (SelectedClass.Length > 0) opt.ClassKey = SelectedClass;
            opt.ScoreSlip = slip is true or null;
            GradeExporter.ExportItemStats(_book, _exam, subj, dlg.FileName, opt);
            string modeText = slip == true ? "（含个人成绩条）" : slip == false ? "（逐题统计 + 概况）" : "（逐题统计 + 概况 + 个人成绩条）";
            Status($"已导出逐题统计（{subj}{modeText}）→ {dlg.FileName}");
            MessageBox.Show(OwnerWin, $"已导出「{subj}」逐题统计{modeText}：\n· 逐题统计（一行一题：年级 P / 0 分率 / D / r / 临界段，含各班 P 与 0 分率）\n· 概况（年级 + 各班实考 / 均分 / 及格率）"
                + (slip is true or null ? "\n· 个人成绩条（每生一块：姓名/考号 + 各题得分，块间空行可切条）" : "")
                + $"\n文件：{dlg.FileName}", "导出逐题统计", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { Status("导出失败：" + ex.Message); MessageBox.Show(OwnerWin, "导出失败：" + ex.Message, "导出逐题统计", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    // ── 等级分与目标（图 05 独立窗口）──────────────────────────
    void BtnBands_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号不能修改等级分与目标（等级线 / 目标人数 / 临界幅度），请用班主任 / 管理员帐号。",
                "等级分与目标", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_exam == null) { MessageBox.Show(OwnerWin, "先导入成绩表。", "等级分与目标", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var cls = SelectedClass;
        if (cls.Length == 0)
        {
            MessageBox.Show(OwnerWin, "先在顶部「班级」里选一个班（等级线与目标按班按科保存，全年级汇总不单独设线）。",
                "等级分与目标", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var subj = SelectedItemSubject;
        var win = new GradeBandsWindow(_book, _exam, cls, subj.Length > 0 ? subj : null) { Owner = OwnerWin };
        win.ShowDialog();
        if (!win.Saved) return;
        SaveBook();
        RefreshAll();
        Status($"等级分与目标已保存并重算临界生（{cls}）");
    }

    // ── 成绩口径弹窗 ─────────────────────────────────────────
    void BtnCaliber_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManage)
        {
            MessageBox.Show(OwnerWin, "科任老师帐号不能修改成绩口径（0 分口径 / 锚点 / 封顶 / 脱敏 / 科任开关等），请用班主任 / 管理员帐号。",
                "成绩口径", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_book == null) return;
        var st = _book.Settings;
        var win = new Window
        {
            Title = "成绩口径设置", Owner = OwnerWin, Width = 560, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White,
            FontFamily = FontFamily, Padding = new Thickness(18, 14, 18, 12)
        };
        var root = new WinStack { Orientation = WinOrientation.Vertical };
        void Head(string t) { root.Children.Add(new WinTextBlock { Text = t, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 4), Foreground = System.Windows.Media.Brushes.Black }); }
        WinCheck Chk(string t, bool v) { var c = new WinCheck { Content = t, IsChecked = v, Margin = new Thickness(0, 3, 0, 3) }; root.Children.Add(c); return c; }
        WinText Txt(string t, string v, string tip)
        {
            root.Children.Add(new WinTextBlock { Text = tip, FontSize = 12, Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 4, 0, 2) });
            var x = new WinText { Text = v, Width = 180, HorizontalAlignment = System.Windows.HorizontalAlignment.Left }; root.Children.Add(x); return x;
        }

        Head("统计口径");
        var cZero = Chk("0 分计入实考（默认开；关了与学校年级统计表一致）", st.CountZeroAsAttended);
        var cSchool = Chk("显示校排（明细列，与成绩中心勾选框同一个开关）", st.ShowSchoolRank);
        var cLeague = Chk("显示联排（明细 / 导出）", st.ShowLeagueRank);
        var cMaskName = Chk("导出时姓名脱敏（林*满）", st.MaskNameOnExport);
        var cMaskNo = Chk("导出时考号脱敏（5625••07）", st.MaskExamNo);
        var cCaliber = Chk("导出成绩单附一行当前口径", st.ExportCaliberLine);

        Head("科任权限（三开关 · 不按班分别设）");
        var cAll = Chk("科任可看本班全科（横向对比）", st.SubjectSeeAllSubjects);
        var cNotes = Chk("科任可看其他老师的备注", st.SubjectSeeOtherNotes);
        cNotes.ToolTip = "科任老师默认只看自己学科的辅导备注（本科 / 通用恒可见）；打开后也能看其他老师的备注。逐题诊断 / 成长轨迹 / 辅导清单 / 明细右栏均按此过滤。";
        var cExpAll = Chk("科任可导出全班明细", st.SubjectExportAllDetails);
        root.Children.Add(new WinTextBlock
        {
            Text = "说明：三个开关现在都已生效——①「看本班全科（横向对比）」决定科任能否看别科分数与合成总分；②「看其他老师的备注」决定科任能否在逐题诊断「加入辅导名单」、成长轨迹「辅导备注」、明细右栏 / 辅导清单里看到别科备注（默认只看本科 / 通用）；③「导出全班明细」决定科任能否导出整班成绩单。辅导备注只存本机 grades.json，不进数据包、不上传。",
            FontSize = 12, Foreground = System.Windows.Media.Brushes.DimGray,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 2)
        });

        Head("等级与临界");
        var policy = new WinCombo { Width = 340, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4) };
        policy.Items.Add("以导入版本的等级列为准（默认，标注来源）");
        policy.Items.Add("按本机线重算等级");
        policy.SelectedIndex = st.GradeBandPolicy == "Recalc" ? 1 : 0;
        root.Children.Add(new WinTextBlock { Text = "同场 G / 无 G 等级不同时：", FontSize = 12, Foreground = System.Windows.Media.Brushes.DimGray });
        root.Children.Add(policy);
        var tMargin = Txt("临界幅度", st.CriticalMargin.ToString("0.##", CultureInfo.InvariantCulture), "单科临界幅度（分，默认 4）：及格线 / 等级线上下多少分内算临界生");
        var tTotalMargin = Txt("总分临界幅度", st.TotalCriticalMargin.ToString("0.##", CultureInfo.InvariantCulture), "总分临界幅度（分，默认 8）");
        var tAnchors = Txt("目标锚点", string.Join(",", st.CoverAnchors.Take(5).Select(a => a.ToString("0.##", CultureInfo.InvariantCulture))), "等级目标人数锚点（5 档，默认 10,25,25,20,20 → 累计 10/35/60/80%）");
        var tCapBp = Txt("B+ 线封顶", (st.CapBPlus * 100m).ToString("0.##", CultureInfo.InvariantCulture), "B+ 线最多到满分的百分之几（默认 75）");
        var tCapB = Txt("B 线封顶", (st.CapB * 100m).ToString("0.##", CultureInfo.InvariantCulture), "B 线最多到满分的百分之几（默认 60）");

        var btns = new WinStack { Orientation = WinOrientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var okBtn = new Button { Content = "保存并重算", Width = 96, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new Button { Content = "取消", Width = 72, Padding = new Thickness(8, 5, 8, 5), IsCancel = true };
        btns.Children.Add(okBtn); btns.Children.Add(cancelBtn);
        root.Children.Add(btns);
        win.Content = new Border { Padding = new Thickness(22, 16, 22, 14), Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) } };
        cancelBtn.Click += (_, _) => win.Close();
        okBtn.Click += (_, _) =>
        {
            if (!decimal.TryParse(tMargin.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var m1) || m1 < 0 || m1 > 30
                || !decimal.TryParse(tTotalMargin.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var m2) || m2 < 0 || m2 > 60)
            { MessageBox.Show(win, "临界幅度请填 0–30（单科）/ 0–60（总分）的数字。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var parts = tAnchors.Text.Split(new[] { ',', '，', ' ', '/', ';' }, StringSplitOptions.RemoveEmptyEntries);
            var anchors = new decimal[5];
            bool okA = parts.Length == 5;
            for (int i = 0; i < 5 && okA; i++) okA = decimal.TryParse(parts[i], NumberStyles.Number, CultureInfo.InvariantCulture, out anchors[i]) && anchors[i] >= 0 && anchors[i] <= 100;
            if (!okA || anchors.Sum() <= 0 || anchors.Sum() > 100)
            { MessageBox.Show(win, "目标锚点要填 5 个非负数字，合计 ≤ 100（默认 10,25,25,20,20）。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!decimal.TryParse(tCapBp.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var bp) || bp <= 0 || bp >= 100
                || !decimal.TryParse(tCapB.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var b) || b <= 0 || b >= 100 || b > bp)
            { MessageBox.Show(win, "封顶请填百分比（B+ 默认 75、B 默认 60，且 B ≤ B+）。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            st.CountZeroAsAttended = cZero.IsChecked == true;
            st.ShowSchoolRank = cSchool.IsChecked == true;
            st.ShowLeagueRank = cLeague.IsChecked == true;
            st.MaskNameOnExport = cMaskName.IsChecked == true;
            st.MaskExamNo = cMaskNo.IsChecked == true;
            st.ExportCaliberLine = cCaliber.IsChecked == true;
            st.SubjectSeeAllSubjects = cAll.IsChecked == true;
            st.SubjectSeeOtherNotes = cNotes.IsChecked == true;
            st.SubjectExportAllDetails = cExpAll.IsChecked == true;
            st.CriticalMargin = m1; st.TotalCriticalMargin = m2;
            st.CoverAnchors = anchors; st.CapBPlus = bp / 100m; st.CapB = b / 100m;
            st.GradeBandPolicy = policy.SelectedIndex == 1 ? "Recalc" : "ImportedVersion";

            foreach (var ex in _book.Exams) GradeCalculator.RecalcBands(_book, ex);
            GradeCalculator.RecomputeAllItemStats(_book);
            SaveBook();
            win.Close();
            RefreshAll();
            Status("成绩口径已保存并重算（0 分" + (st.CountZeroAsAttended ? "计入" : "不计入") + $"实考 · 临界 {m1:0.##} · 锚点 {string.Join("/", anchors):0.##})");
        };
        win.ShowDialog();
    }

    // ── 重新计算 / 刷新 / 删除考次 ───────────────────────────
    void BtnRecalc_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        try
        {
            foreach (var ex in _book.Exams)
            {
                GradeCalculator.RecalcBands(_book, ex);
                // 若有表内总分（T6 导入），仅补 Partial / Missing；其余班按规则现算
                var classes = _book.Sheets.Where(s => s.ExamId == ex.Id && s.Kind == GradeConst.KindSubject).Select(s => s.ClassKey).Distinct().ToList();
                foreach (var ck in classes)
                {
                    if (_book.Totals.Any(t => t.ExamId == ex.Id && t.ClassKey == ck)) continue;
                    var totals = GradeCalculator.ComputeTotals(_book, ex, ck);
                    _book.Totals.RemoveAll(t => t.ExamId == ex.Id && t.ClassKey == ck);
                    _book.Totals.AddRange(totals);
                }
            }
            GradeCalculator.RecomputeAllItemStats(_book);
            SaveBook();
            RefreshAll();
            Status("已按当前口径重新计算：等级线 / 目标 / 临界 / 合成总分 / 逐题统计");
        }
        catch (Exception ex) { Status("重算失败：" + ex.Message); }
    }

    void BtnRefresh_Click(object sender, RoutedEventArgs e) => ReloadAll(_exam?.Id);

    void BtnDeleteExam_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManage) { MessageBox.Show(OwnerWin, "科任老师帐号不能删除考次，请用班主任 / 管理员帐号。", "删除考次", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (_exam == null) return;
        int n = _book.Sheets.Where(s => s.ExamId == _exam.Id).SelectMany(s => s.Rows).Select(r => r.StudentId).Distinct().Count();
        var r = MessageBox.Show(OwnerWin, $"删除考次「{_exam.Title}」？\n会同时删除本场 {n} 名学生的成绩、总分、逐题矩阵与统计（学生名册保留）。\n删除后不可恢复（有 grades.bak-1..5 备份）。", "删除考次", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            if (Store.EnablePersistence) GradeStore.DeleteExam(_book, _exam.Id);
            else { _book.Sheets.RemoveAll(s => s.ExamId == _exam.Id); _book.Totals.RemoveAll(t => t.ExamId == _exam.Id); _book.ItemSets.Where(s => s.ExamId == _exam.Id).ToList().ForEach(s => _book.ItemSets.Remove(s)); _book.ItemStats.RemoveAll(s => s.ExamId == _exam.Id); _book.Exams.RemoveAll(x => x.Id == _exam.Id); }
            _exam = null;
            ReloadAll(null);
            Status("已删除考次");
        }
        catch (Exception ex) { Status("删除失败：" + ex.Message); }
    }
}

/// <summary>逐题诊断 · 19 列逐题行（图 10）。</summary>
public sealed class DiagRowVm
{
    public string Code { get; init; } = "";
    public string FullText { get; init; } = "";
    public string Tip { get; init; } = "";
    public double GradeBarWidth { get; init; }
    public double ClassBarWidth { get; init; }
    public string ClassPText { get; init; } = "";
    public string DeltaText { get; init; } = "";
    public string DText { get; init; } = "";
    public string Tag { get; init; } = "";
    public string TagTip { get; init; } = "";
    public bool Low { get; init; }
}
/// <summary>逐题诊断 · 右栏知识点掌握一行（按标签聚合）。</summary>
public sealed class KnowledgeVm
{
    public string Title { get; init; } = "";
    public string Sub { get; init; } = "";
    public string RateText { get; init; } = "";
    public System.Windows.Media.Brush TitleBrush { get; init; } = System.Windows.Media.Brushes.Black;
    public System.Windows.Media.Brush RateBrush { get; init; } = System.Windows.Media.Brushes.SteelBlue;
}
/// <summary>逐题诊断 · 临界段该讲哪几题（图 10 右栏）。</summary>
public sealed class DiagGapVm
{
    public string Title { get; init; } = "";
    public string GapText { get; init; } = "";
    public string Detail { get; init; } = "";
}
/// <summary>逐题诊断 · 0 分率最高（图 10 右栏）。</summary>
public sealed class DiagZeroVm
{
    public string Code { get; init; } = "";
    public string RateText { get; init; } = "";
}
/// <summary>逐题诊断 · 个人失分 Top 5（图 11 右栏）。</summary>
public sealed class DiagLossVm
{
    public string Code { get; init; } = "";
    public string ScoreText { get; init; } = "";
    public string GradeText { get; init; } = "";
    public string LossText { get; init; } = "";
}
/// <summary>临界生 × 小题热力 · 学生下拉项（Id 用于定位）。</summary>
public sealed class HeatStuVm
{
    public string Id { get; init; } = "";
    public string Text { get; init; } = "";
    public override string ToString() => Text;
}

/// <summary>图 02 · 等级 vs 目标 横条行（目标竖线 = TargetMargin；无目标时隐藏竖线）。</summary>
public sealed class BandTargetVm
{
    public string Name { get; init; } = "";
    public string CountText { get; init; } = "";
    public double BarWidth { get; init; }
    public System.Windows.Media.Brush BarBrush { get; init; } = System.Windows.Media.Brushes.SteelBlue;
    public Visibility TargetVisibility { get; init; }
    public Thickness TargetMargin { get; init; }
    public string StatusText { get; init; } = "";
    public System.Windows.Media.Brush StatusBrush { get; init; } = System.Windows.Media.Brushes.Gray;
}

/// <summary>图 02 · 临界生四栏卡里的一行学生。</summary>
public sealed class CritMiniVm
{
    public string Name { get; init; } = "";
    public string ScoreText { get; init; } = "";
    public string GapText { get; init; } = "";
}

/// <summary>图 02 · 临界生四栏卡（冲 A+ / 冲 A / 冲 B+ / 守线）。</summary>
public sealed class CritGroupVm
{
    public string Title { get; init; } = "";
    public string CountText { get; init; } = "";
    public string Sub { get; init; } = "";
    public System.Windows.Media.Brush ChipBg { get; init; } = System.Windows.Media.Brushes.Gainsboro;
    public System.Windows.Media.Brush ChipFg { get; init; } = System.Windows.Media.Brushes.Black;
    public List<CritMiniVm> Students { get; init; } = new();
    public string MoreText { get; init; } = "";
    public string Advice { get; init; } = "";
}

/// <summary>图 03 右栏 · 临界生名单里可勾选的一行（勾选 → 保存辅导清单）。</summary>
public sealed class CoachPickVm
{
    public string StudentId { get; init; } = "";
    public string ClassKey { get; init; } = "";
    public string ExamNo { get; init; } = "";
    public string Name { get; init; } = "";
    public string Group { get; init; } = "";
    public string ScoreText { get; init; } = "";
    public string GapText { get; init; } = "";
    public string TagText { get; init; } = "";
    public string Band { get; init; } = "";
    public decimal? Score { get; init; }
    public bool Selected { get; set; }
}

/// <summary>图 03 右栏 · 临界生分组（冲 A+ 临界 / 冲 A 临界 / 冲 B+ 临界 / 守线预警）。</summary>
public sealed class CoachGroupVm
{
    public string Title { get; init; } = "";
    public string CountText { get; init; } = "";
    public string Sub { get; init; } = "";
    public System.Windows.Media.Brush ChipBg { get; init; } = System.Windows.Media.Brushes.Gainsboro;
    public System.Windows.Media.Brush ChipFg { get; init; } = System.Windows.Media.Brushes.Black;
    public List<CoachPickVm> Students { get; init; } = new();
}

/// <summary>v1.6 · 班级总分榜一行（数值列用强类型，点表头才是按数值排序，不会 1→10→2）。</summary>
public sealed class RankClassRowVm
{
    public int Rank { get; init; }
    public int RankCount { get; init; }
    public string RankText => $"{Rank} / {RankCount}";
    public string ClassKey { get; init; } = "";
    public string ClassSortKey => GradeConst.ClassSortKey(ClassKey);
    public decimal APlusScore { get; init; }
    public decimal BPlusScore { get; init; }
    public decimal BScore { get; init; }
    public decimal AvgScore { get; init; }
    public decimal Total { get; init; }
    public int SubjectCount { get; init; }
}

/// <summary>v1.6 · 每科得分明细榜一行（同上，全部数值强类型）。</summary>
public sealed class RankSubjectRowVm
{
    public string Subject { get; init; } = "";
    public string ClassKey { get; init; } = "";
    public string ClassSortKey => GradeConst.ClassSortKey(ClassKey);
    public int Rank { get; init; }
    public int RankCount { get; init; }
    public string RankText => $"{Rank} / {RankCount}";
    public int Attended { get; init; }
    public int APlusCount { get; init; }
    public int APlusTarget { get; init; }
    public decimal APlusRatePct { get; init; }
    public decimal APlusScore { get; init; }
    public int BPlusCount { get; init; }
    public int BPlusTarget { get; init; }
    public decimal BPlusRatePct { get; init; }
    public decimal BPlusScore { get; init; }
    public int BCount { get; init; }
    public int BTarget { get; init; }
    public decimal BRatePct { get; init; }
    public decimal BScore { get; init; }
    public decimal ClassMean { get; init; }
    public decimal GradeMean { get; init; }
    public decimal AvgRatePct { get; init; }
    public decimal AvgScore { get; init; }
    public decimal Total { get; init; }
}

/// <summary>v1.6 · 单科横向对比一行：显示文本与排序键分开（「—」的汇总行排序永远垫底）。</summary>
public sealed class CompareRowVm
{
    public string Subject { get; init; } = "";
    public string ThisMeanText { get; init; } = "";
    public string GradeMeanText { get; init; } = "";
    public string DiffText { get; init; } = "";
    public string ThisCountText { get; init; } = "";
    public string GradeCountText { get; init; } = "";
    public string ThisAPlusText { get; init; } = "";
    public string GradeAPlusText { get; init; } = "";
    public string ThisBPlusText { get; init; } = "";
    public string GradeBPlusText { get; init; } = "";
    public string ThisBText { get; init; } = "";
    public string GradeBText { get; init; } = "";
    public string ThisLevelText { get; init; } = "";
    public string GradeLevelText { get; init; } = "";
    public string RankText { get; init; } = "";
    public decimal? ThisMean { get; init; }
    public decimal? GradeMean { get; init; }
    public decimal? Diff { get; init; }
    public int? ThisCount { get; init; }
    public int? GradeCount { get; init; }
    public decimal? ThisAPlus { get; init; }
    public decimal? GradeAPlus { get; init; }
    public decimal? ThisBPlus { get; init; }
    public decimal? GradeBPlus { get; init; }
    public decimal? ThisB { get; init; }
    public decimal? GradeB { get; init; }
    public decimal? ThisLevel { get; init; }
    public decimal? GradeLevel { get; init; }
    public int? Rank { get; init; }
    public int? RankCount { get; init; }
}

/// <summary>图 03 · 明细表一行（排名 / 姓名 / 等级 / 分数 / 较上次 / 关注标记 / 成长轨迹）。</summary>
public sealed class DetailRowVm
{
    public string StudentId { get; init; } = "";
    public string ClassKey { get; init; } = "";
    public string ExamNo { get; init; } = "";
    public string Name { get; init; } = "";
    public string RankText { get; init; } = "";
    public string SchoolRankText { get; init; } = "";
    public string LeagueRankText { get; init; } = "";
    // 排序键（数值）：界面绑定仍是 *Text，排序走这些属性，避免 "1/10/2" 按首字符排
    public int? RankValue { get; init; }
    public int? SchoolRankValue { get; init; }
    public int? LeagueRankValue { get; init; }
    public int? BandOrder { get; init; }
    public decimal? DeltaValue { get; init; }
    public int? RankDeltaValue { get; init; }
    public string RankDeltaText { get; init; } = "";
    public System.Windows.Media.Brush RankDeltaBrush { get; init; } = System.Windows.Media.Brushes.Gray;
    public string Band { get; init; } = "";
    public string ScoreText { get; init; } = "";
    public decimal? ScoreValue { get; init; }
    public bool Attended { get; init; }
    public bool HasCritical { get; init; }
    public string DeltaText { get; init; } = "";
    public System.Windows.Media.Brush DeltaBrush { get; init; } = System.Windows.Media.Brushes.Gray;
    public string TagText { get; init; } = "";
    public Visibility TagVisibility { get; init; }
    public System.Windows.Media.Brush TagBg { get; init; } = System.Windows.Media.Brushes.Gainsboro;
    public System.Windows.Media.Brush TagFg { get; init; } = System.Windows.Media.Brushes.Black;
}
