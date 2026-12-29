using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using ScheduleCore.Models;
using ScheduleCore.Seat;
using ScheduleCore.Services;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using Cursors = System.Windows.Input.Cursors;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace ClassBulletinApp;

/// <summary>
/// 座位表 / 考勤 / 点评主窗口（UI 严格按《座位表考勤_UI设计图_v0.6》重做：
/// 顶栏 + 左导航 + 白色纸页 + 分段模式条 + 座位卡 + 右侧点评面板 / 编辑托盘）。
/// <para>3 段模式条：座位 / 考勤 / 点评；记录人自动取课表当节老师，手改仅当前节次；
/// 随机是点评页按钮（默认 1 人、± 调整），直接点选学生同样可点评且不消耗随机轮次。</para>
/// </summary>
public partial class SeatPage : UserControl
{
    readonly SeatRoster _roster;
    readonly SeatingLayout _seating;
    readonly AttendanceFile _attendance;
    readonly ReviewsFile _reviews;
    readonly DrawFile _draw;
    readonly MemberGroupsFile _groups;
    readonly SeatSettings _settings;
    ScheduleFile? _schedule;
    List<LessonOverride> _overrides = new();
    AttendanceSession? _session;
    SeatRecorder _recorder = new();
    SeatOcrPrefillFile _prefill = new();   // OCR 预填候选层（未写入 seating.json）

    string _adjustMode = "swap2";          // pick | swap2 | swapgroup | swapcol | swaprow
    string _mode = "seat";                 // seat | attendance | review
    bool _editMode;                        // 座位模式下的编辑开关
    bool _compareMode;                     // 图片版对照落位（主路径）
    string _reviewTab = "cards";           // cards | scores | students
    bool _studentBoardExpanded;            // r337：个人榜是否展开全部（默认只显示前 10）
    string _scoreRange = "session";        // session | today | week | all
    string _scope = "all";                 // all | pos:<id> | mem:<id>
    DateTime _date = DateTime.Today;
    int _period = 1;
    string? _lastBackup;                   // 一步撤销
    string? _compareImage;
    DateTime _lastSavedAt = DateTime.Now;
    string _statusText = "";

    // 点评卡片草稿（重绘右侧面板时保留正在输入的内容）
    string _reviewKind = "praise";
    string _reviewTag = "";
    string _reviewDraft = "";
    int _reviewPoints = 1;                   // 内联分数步进：1~10 分，表扬 + / 提醒 -
    string _attPen = "present";              // 考勤标记笔：present/late/leave/absent，""=循环切换
    DispatcherTimer? _drawTimer;             // 随机抽人动效
    DispatcherTimer? _drawSettleTimer;       // 落点短暂停顿后再揭晓
    Canvas? _drawOverlay;
    Border? _drawBlock;
    List<Button> _drawCards = new();
    List<Button> _drawTargets = new();
    int _drawTick;
    bool _drawAnimating;
    // 随机抽人先动效、落位时才揭晓：动效期间抽中结果先挂起，不提前显示姓名 / 高亮 / 已抽灰标
    readonly List<string> _drawPendingIds = new();
    int _drawPendingRandom;
    string? _drawPendingBatchId;
    string _drawPendingSource = "manual";

    readonly List<string> _batch = new();        // 点评模式本批学生（按点选 / 抽取顺序）
    string? _batchId;
    string _batchSource = "manual";
    readonly List<string> _pickedCells = new();  // 编辑 / 对照落位选中座槽
    string _pendingStudentId = "";               // 调整座位：先点未排座学生，再点座槽落位（双向操作）

    Grid _root = new();
    Border _seatHost = new();
    Border _rightPanel = new();
    TextBlock _status = SeatUi.Lbl("", 12, false, SeatUi.Muted);
    bool _rendering;

    // 版面宿主（BuildChrome 建一次，RenderAll 局部重绘）
    Grid _pageHeadHost = new();
    Grid _contentHost = new();
    Grid _dockHost = new();                // r338：底部操作坞（状态行 + 操作行 / 专注悬浮坞 / 浮层嵌入态）
    Button? _focusToggleBtn;               // 当前「专注 / 退出专注」按钮（诊断读取文案用）
    bool _focusChrome;                     // r3xx（D）：专注 / 展示模式（主窗收起顶栏侧栏）
    bool _overlayHost;                     // r335：嵌在课堂浮层里（顶栏由浮层外壳给，自己不出页头）
    bool _dockCompactApplied;              // r338：操作行是否处于窄屏折叠态（「更多 ▾」）
    Action<UIElement?, UIElement>? _overlayChromeSink;  // r340：把浮层顶栏右侧与底坞中间操作交给外壳承载
    StackPanel? _overlayTopActions;                     // r340：浮层顶栏右侧（统计之后的当前页操作）
    StackPanel? _overlayMidActions;                     // r340：浮层底坞中间操作

    public SeatPage()
    {
        _roster = SeatStore.LoadRoster();
        _seating = SeatStore.LoadSeatingOrDefault();
        _attendance = SeatStore.LoadAttendance();
        _reviews = SeatStore.LoadReviews();
        _draw = SeatStore.LoadDraw();
        _groups = SeatService.EnsureDefaultScheme(SeatStore.LoadMemberGroups());
        _settings = SeatStore.LoadSettings();
        _prefill = SeatOcrPrefillStore.Load();
        SeatService.SyncExtraZoneCells(_seating);

        string? cls = Store.LoadSettings().SelectedClass;
        if (string.IsNullOrWhiteSpace(cls)) cls = BoardSyncService.LockedClassKey();
        _roster.ClassName = string.IsNullOrWhiteSpace(_roster.ClassName) ? cls ?? "" : _roster.ClassName;
        if (string.IsNullOrWhiteSpace(_roster.ClassKey) && !string.IsNullOrWhiteSpace(_roster.ClassName))
            _roster.ClassKey = SeatStore.NormClassKey(_roster.ClassName);
        _schedule = Store.LoadSchedule();
        _overrides = Store.LoadOverrides();
        _period = GuessPeriod();
        _lastSavedAt = _seating.UpdatedAt;

        Focusable = true;
        BuildPage();
        SizeChanged += (_, _) => OnPageSizeChanged();
        SetupSeatDrag();
        ResolveSessionAndRecorder();
        RenderAll();
        Loaded += (_, _) => CheckPendingSeatOrders();
    }

    /// <summary>嵌入主窗口后的 owner（消息框 / 子弹窗都挂在主窗口上，不再自带顶栏与侧栏）。</summary>
    internal Window OwnerWin => Window.GetWindow(this) ?? System.Windows.Application.Current?.MainWindow
        ?? throw new InvalidOperationException("座位表页面尚未挂到主窗口");

    /// <summary>主窗口切到本页时调用（待确认座位包等）。</summary>
    public void OnEntered()
    {
        try { CheckPendingSeatOrders(); } catch { }
        try { NotifyOverdueRecords(); } catch { }
    }

    // =====================================================================
    // 诊断钩子（--ui-check 用，不写穿真实数据）
    // =====================================================================
    internal string DiagFocusToggleText
    {
        get
        {
            // r338：专注按钮移到底部操作坞；课堂浮层嵌入态由浮层外壳给（不重复），返回空串
            if (_overlayHost) return "";
            if (_focusToggleBtn?.Content is string s) return s;
            return "";
        }
    }
    internal string DiagAttPen { get => _attPen; set { _attPen = value; RenderAll(); } }
    internal int DiagReviewPoints { get => _reviewPoints; set { _reviewPoints = Math.Clamp(value, 1, 10); RenderAll(); } }
    internal string DiagReviewKind { get => _reviewKind; set { _reviewKind = value; _reviewPoints = 1; RenderAll(); } }
    // r348：评价方案 / 标签权重诊断钩子（--ui-check 用）
    internal string DiagActiveReviewSchemeName => SeatService.ActiveReviewScheme(_settings).Name;
    internal int DiagReviewSchemeCount => _settings.ReviewSchemes?.Count ?? 0;
    internal int DiagReviewWeight(string kind, string tag) => SeatService.ReviewWeight(_settings, kind, tag);
    internal string DiagReviewTag
    {
        get => _reviewTag;
        set { _reviewTag = value ?? ""; _reviewPoints = 1; RenderAll(); }
    }
    internal int DiagReviewTotalPoints => ReviewTotalPoints(_reviewKind, _reviewTag, _reviewPoints);
    internal int DiagSetReviewTagWeight(string kind, string tag, int weight)
    {
        bool praise = kind != "reminder";
        string t = (tag ?? "").Trim();
        var sch = SeatService.EnsureActiveReviewScheme(_settings, false);
        if (t.Length > 0)
        {
            var tags = praise ? sch.PraiseTags : sch.RemindTags;
            if (!tags.Contains(t, StringComparer.Ordinal)) tags.Add(t);
            int w = Math.Clamp(Math.Abs(weight == 0 ? 1 : weight), 1, 10);
            if (praise) sch.PraiseTagWeights[t] = w; else sch.RemindTagWeights[t] = -w;
        }
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
        return SeatService.ReviewWeight(_settings, kind, t);
    }
    internal void DiagAddReviewScheme(string name, int praiseWeight, int remindWeight, bool activate)
    {
        SeatService.EnsureActiveReviewScheme(_settings, false);
        string nm = string.IsNullOrWhiteSpace(name) ? "新方案" : name.Trim();
        var sch = new ReviewScheme
        {
            Id = "rs_" + Guid.NewGuid().ToString("N")[..8], Name = nm,
            PraiseWeight = Math.Clamp(Math.Abs(praiseWeight == 0 ? 1 : praiseWeight), 1, 10),
            RemindWeight = -Math.Clamp(Math.Abs(remindWeight == 0 ? 1 : remindWeight), 1, 10)
        };
        _settings.ReviewSchemes.Add(sch);
        if (activate) _settings.ActiveReviewSchemeId = sch.Id;
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
    }
    internal bool DiagUseReviewScheme(string name)
    {
        var hit = _settings.ReviewSchemes?.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (hit == null) return false;
        _settings.ActiveReviewSchemeId = hit.Id;
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
        return true;
    }
    internal int DiagStudentScoreOf(string studentId, bool allTime = true)
    {
        var board = SeatService.ComputeStudentScores(_roster, _groups, _reviews, _settings, allTime ? null : (DateTime?)DateTime.Today);
        return board.FirstOrDefault(x => x.StudentId == studentId)?.Score ?? 0;
    }
    internal List<string> DiagFixedNotDrawn => _seating.FixedNotDrawn;
    internal SeatRoster DiagRoster => _roster;
    internal SeatingLayout DiagSeating => _seating;
    internal string DiagStudentNameOf(string cellIndex) => SeatService.DisplayName(_roster, DiagStudentIdOf(cellIndex));
    internal (List<string> Teachers, List<string> AvAdmins) DiagRecorderCandidates => RecorderCandidates();
    internal List<string> DiagFirstOccupiedSeats => _seating.Cells
        .Where(c => !string.IsNullOrWhiteSpace(c.StudentId)).Take(4).Select(c => c.Index).ToList();
    internal void DiagSetMode(string mode) => SetMode(mode);
    internal string DiagReviewTab => _reviewTab;
    internal bool DiagStudentBoardExpanded => _studentBoardExpanded;
    /// <summary>r337：诊断 / 截图切到右侧点评面板指定页签（cards / scores / students）。</summary>
    internal void DiagSetReviewTab(string tab)
    {
        if (tab != "cards" && tab != "scores" && tab != "students") return;
        _reviewTab = tab;
        if (tab != "students") _studentBoardExpanded = false;
        RenderAll();
    }
    internal void DiagEnterReview(string tab = "cards") { SetMode("review"); DiagSetReviewTab(tab); }
    internal void DiagToggleStudentBoardExpand() { _studentBoardExpanded = !_studentBoardExpanded; RenderAll(); }
    internal void DiagSetStatus(string t) => SetStatus(t);
    internal void DiagPickCell(string idx) { _pickedCells.Clear(); if (idx.Length > 0) _pickedCells.Add(idx); RenderAll(); }
    /// <summary>r339：页头右侧统计文本（与「座位表 · 班级」同一行，统计已从底坞状态行移来）。</summary>
    internal string DiagHeadStatsText
    {
        get
        {
            string s = "";
            void Walk(DependencyObject d)
            {
                if (d is TextBlock tb) s += tb.Text;
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            if (_pageHeadHost.Children.Count > 0 && _pageHeadHost.Children[0] is Grid strip && strip.Children.Count > 1
                && strip.Children[1] is DependencyObject stats) Walk(stats);
            return s;
        }
    }
    /// <summary>r339：底部状态栏当前显示的浅灰状态文案。</summary>
    internal string DiagStatusText => _statusText ?? "";
    /// <summary>r340：页头统计后小问号的悬停说明。</summary>
    internal string DiagHeadStatsTip
    {
        get
        {
            if (_pageHeadHost.Children.Count == 0 || _pageHeadHost.Children[0] is not Grid strip || strip.Children.Count < 2
                || strip.Children[1] is not DependencyObject stats) return "";
            string tip = "";
            void Walk(DependencyObject d)
            {
                if (d is Border b && b.ToolTip is string s) tip += s;
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            Walk(stats);
            return tip;
        }
    }
    internal void DiagMarkPickedFixed() => MarkPickedFixed();
    internal void DiagClickCell(string idx) => OnCellClick(idx);
    internal string DiagAttStatusOf(string cellIndex)
    {
        string sid = SeatService.CellOf(_seating, cellIndex)?.StudentId ?? "";
        return sid.Length > 0 && _session != null && _session.Records.TryGetValue(sid, out var r) ? r.Status : "";
    }
    internal string DiagStudentIdOf(string cellIndex) => SeatService.CellOf(_seating, cellIndex)?.StudentId ?? "";
    internal int DiagAddReviewFor(string cellIndex, int points)
    {
        string sid = DiagStudentIdOf(cellIndex);
        int before = _reviews.Events.Count;
        SeatService.AddReview(_reviews, _session!, sid, _reviewKind, "", "", _recorder, _batchId, _batchSource, points);
        return _reviews.Events.Count > before ? _reviews.Events[^1].Points : -1;
    }
    internal string DiagExportDayCsv() => SeatService.ExportDayCsv(_roster, _attendance, _date);
    internal static string DiagAttendanceBgRgb => $"{LateBg.Color.R:X2}{LateBg.Color.G:X2}{LateBg.Color.B:X2}/"
                                                 + $"{LeaveBg.Color.R:X2}{LeaveBg.Color.G:X2}{LeaveBg.Color.B:X2}/"
                                                 + $"{AbsentBg.Color.R:X2}{AbsentBg.Color.G:X2}{AbsentBg.Color.B:X2}";
    internal bool DiagDrawAnimating => _drawAnimating;
    internal int DiagBatchCount => _batch.Count;
    internal int DiagBatchCheckedCount => _batchChecked.Count;
    internal int DiagExpandedCard => _expandedCard;
    internal void DiagExpandCard(int index) { _expandedCard = index; RenderAll(); }
    internal int DiagReviewEventCount => _reviews.Events.Count;
    internal List<string> DiagBatchStudentIds => _batch.ToList();
    internal void DiagSetBatchCheckedAt(int index, bool on)
    {
        if (index < 0 || index >= _batch.Count) return;
        string sid = _batch[index];
        if (on) _batchChecked.Add(sid); else _batchChecked.Remove(sid);
        RenderAll();
    }
    internal int DiagApplyBatchReview(string kind, int points, string tag = "", string text = "")
        => ApplyBatchReview(kind, points, tag, text);
    internal List<string> DiagReviewStudentIdsByTag(string tag, int points)
        => _reviews.Events.Where(e => !e.Revoked && e.Tag == tag && e.Points == points).Select(e => e.StudentId).ToList();
    internal int DiagPendingDrawCount => _drawPendingIds.Count;
    internal void DiagStartDrawAnimation(params string[] ids)
    {
        // 模拟真实「随机抽人」：先清旧展示，再挂起结果并启动动效；落位前 _batch 应保持为空
        RenderAll();
        _drawPendingIds.Clear();
        _drawPendingIds.AddRange(ids);
        _drawPendingRandom = ids.Length;
        _drawPendingBatchId = null;
        _drawPendingSource = "random";
        if (!StartDrawAnimation(ids.ToList())) FinishDrawAnimation();
    }
    internal void DiagFinishDrawAnimation() => FinishDrawAnimation();
    internal void DiagDuplicatePodiumZones()
    {
        _seating.ExtraZones ??= new();
        _seating.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左侧", Anchor = "podium-left", Slots = new() { "1" } });
        _seating.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左侧", Anchor = "podium-left", Slots = new() { "1" } });
        SeatService.SyncExtraZoneCells(_seating);
    }
    internal void DiagApplyPodiumZones(int leftCount, int rightCount)
    {
        ApplyPodiumZones(leftCount, rightCount);
        SeatService.SyncExtraZoneCells(_seating);
    }
    internal int DiagExtraZoneCount(string anchor) => _seating.ExtraZones.Count(z => z.Anchor == anchor);
    internal int DiagDuplicateCellIndexCount => _seating.Cells
        .GroupBy(c => c.Index, StringComparer.Ordinal).Count(g => g.Count() > 1);

    /// <summary>离开本页 / 主窗口关闭时调用：清理拖拽态并保存本机数据。</summary>
    public void OnLeaving()
    {
        try { ResetDragState(); } catch { }
        try { StopDrawAnimation(); } catch { }
        try { SaveAll(); } catch { }
    }

    static int GuessPeriod()
    {
        int h = DateTime.Now.Hour, m = DateTime.Now.Minute;
        int t = h * 60 + m;
        if (t < 8 * 60) return 1;
        if (t < 9 * 60 + 40) return 1;
        if (t < 10 * 60 + 35) return 2;
        if (t < 11 * 60 + 30) return 3;
        if (t < 14 * 60 + 30) return 4;
        if (t < 15 * 60 + 25) return 5;
        if (t < 16 * 60 + 20) return 6;
        if (t < 17 * 60 + 15) return 7;
        return 7;
    }

    static string WeekCn(DateTime d) => d.DayOfWeek switch
    {
        DayOfWeek.Monday => "周一", DayOfWeek.Tuesday => "周二", DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四", DayOfWeek.Friday => "周五", DayOfWeek.Saturday => "周六", _ => "周日"
    };

    static string RoleChipText()
    {
        try
        {
            var u = UserSession.Current;
            if (u == null) return "公共账号 · 电教管理员";
            string name = string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName;
            string role = u.Role switch
            {
                UserRole.Admin => "管理员", UserRole.Teacher => "教师", UserRole.Student => "学生", _ => "公共账号"
            };
            return $"{name} · {role}";
        }
        catch { return "公共账号 · 电教管理员"; }
    }

    /// <summary>公共账号改名单 / 座位不拦截，但写编辑人快照留痕（v0.6 §8）。</summary>
    string EditorSnapshot()
    {
        try
        {
            var u = UserSession.Current;
            return u?.DisplayName ?? "本机用户";
        }
        catch { return "本机用户"; }
    }

    public void SaveAll()
    {
        _seating.UpdatedAt = DateTime.Now;
        _seating.EditorName = EditorSnapshot();
        SeatStore.SaveRoster(_roster);
        SeatStore.SaveSeating(_seating);
        SeatStore.SaveAttendance(_attendance);
        SeatStore.SaveReviews(_reviews);
        SeatStore.SaveDraw(_draw);
        SeatStore.SaveMemberGroups(_groups);
        SeatStore.SaveSettings(_settings);
        _lastSavedAt = DateTime.Now;
    }

    void Save(string what)
    {
        SaveAll();
        SetStatus($"已保存：{what}　{DateTime.Now:HH:mm:ss}");
    }

    void SetStatus(string text)
    {
        // r342：状态行已隐藏 —— 反馈改为底坞上方自动淡出的 toast（_statusText 仍保存最近一条供诊断）
        _statusText = text ?? "";
        if (_status != null) _status.Text = _statusText;
        ShowToast(_statusText);
    }

    void ResolveSessionAndRecorder()
    {
        var auto = SeatService.ResolveRecorder(_date, _period, _roster.ClassName, _schedule, _overrides,
            Store.LoadSettings().SemesterStartMonday);
        _session = SeatService.GetOrCreateSession(_attendance, _date, _period, auto);
        if (_session.RecorderDefault.Name != auto.Name || _session.RecorderDefault.TimetableTeacher != auto.TimetableTeacher)
        {
            _session.RecorderDefault = auto;
            _session.Subject = auto.Subject;
            _session.TimetableTeacher = auto.TimetableTeacher;
        }
        _recorder = _session.CurrentRecorder;
    }

    void SetMode(string mode)
    {
        ResetDragState();
        _mode = mode;
        if (mode != "seat") { _editMode = false; _compareMode = false; _pendingStudentId = ""; _pickedCells.Clear(); }
        _statusText = "";
        ShowToast("");
        ResolveSessionAndRecorder();
        RenderAll();
        OverlayModeChanged?.Invoke();      // 嵌在课堂浮层里时让外壳顶栏同步分段高亮
    }

    /// <summary>进入 / 退出座位编辑模式；进入时强制切回座位模式、默认两人对调并清掉待落位学生。</summary>
    void SetEditMode(bool on)
    {
        _editMode = on;
        _pendingStudentId = "";
        ResetDragState();
        if (!on) _pickedCells.Clear();   // r347：完成调整 / 退出编辑时清掉选中（查看态的选中留给「固定不抽」用）
        if (on)
        {
            _compareMode = false;
            _mode = "seat";
            _adjustMode = "swap2";
        }
        _statusText = on
            ? "调整座位 · 默认「两人对调」：拖一名学生到另一座位松手即对调（拖到空位=挪位）；底坞可切 两组 / 两列 / 两行 / 点选"
            : "";
        ShowToast(_statusText);
        ResolveSessionAndRecorder();
        RenderAll();
    }

    /// <summary>切换拖拽调整模式（点选 / 两人 / 两组 / 两列 / 两行）。</summary>
    void SetAdjustMode(string mode)
    {
        if (string.Equals(_adjustMode, mode, StringComparison.Ordinal)) return;
        ResetDragState();
        _adjustMode = mode;
        _pendingStudentId = "";
        _pickedCells.Clear();
        _statusText = mode switch
        {
            "pick" => "调整方式：点选交换（点座槽后用底坞上方的批量条操作，不拖拽）",
            "swap2" => "调整方式：两人对调 —— 拖动一名学生到另一座位松手；拖到空位=挪到空位",
            "swapgroup" => "调整方式：两组对调 —— 把位置小组当卡片拖到另一组松手（默认按座槽逐一交换）",
            "swapcol" => "调整方式：两列对调 —— 拖列把手或列内任意格到另一列松手",
            _ => "调整方式：两行对调 —— 拖行把手或行内任意格到另一排松手"
        };
        ShowToast(_statusText);
        _reviewTag = "";
        RenderAll();
    }

    List<SeatStudent> ActiveSeatedIds(out HashSet<string> seated, bool mainOnly = false)
    {
        seated = new HashSet<string>(
            _seating.Cells.Where(c => !string.IsNullOrWhiteSpace(c.StudentId) && (!mainOnly || (c.Row >= 0 && !c.Index.StartsWith("ex:", StringComparison.Ordinal))))
                          .Select(c => c.StudentId!), StringComparer.Ordinal);
        return _roster.ActiveStudents;
    }

    List<SeatStudent> UnseatedStudents() => ActiveSeatedIds(out var seated).Where(x => !seated.Contains(x.StudentId)).ToList();

    /// <summary>按名单顺序一键排座（清空主阵列后从第 1 排左到右依次落位；附加座区不动；可一步撤销）。</summary>
    void AutoArrangeSeats(bool confirm)
    {
        var active = _roster.ActiveStudents.Where(s => !string.IsNullOrWhiteSpace(s.StudentId)).ToList();
        if (active.Count == 0)
        {
            MessageBox.Show(OwnerWin, "名单里还没有在读学生，请先点「导入名单」。", "按名单顺序排座",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (confirm && MessageBox.Show(OwnerWin,
            $"按名单顺序一键排座？\n\n将清空主阵列（{SeatService.MainRows(_seating)} 排 × {SeatService.MainCols(_seating)} 列 = {SeatService.MainRows(_seating) * SeatService.MainCols(_seating)} 槽）现有座位，"
            + $"把 {active.Count} 名在读学生按花名册顺序从第 1 排左到右依次落位；加座带已标格与讲台侧加座保持不变。\n\n"
            + "排完可继续点选交换 / 拖拽对调，也可点顶部「撤销」一步回退。",
            "按名单顺序一键排座", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.Yes) != MessageBoxResult.Yes) return;

        BackupBeforeOverwrite("按名单顺序排座前");
        var (placed, unplaced) = SeatService.AutoArrangeByRosterOrder(_roster, _seating);
        _pickedCells.Clear();
        _pendingStudentId = "";
        if (_prefill.Items.Count > 0) { _prefill.Items.Clear(); PersistPrefill(); }
        _editMode = true;
        _compareMode = false;
        _mode = "seat";
        Save("按名单顺序一键排座");
        RenderAll();
        SetStatus(unplaced > 0
            ? $"已按名单顺序排座 {placed} 人；主阵列放不下 {unplaced} 人，可加附加座区或手动调整"
            : $"已按名单顺序排座 {placed} 人 · 可拖拽两人 / 两组 / 两列 / 两行对调，或「撤销上次覆盖」");
    }

    /// <summary>把学生放到选中座槽（或设为待落位，等下一击座槽）。一人一座：自动清掉原座位。</summary>
    void PlaceStudentToSlot(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid)) return;
        if (_pendingStudentId == sid && _pickedCells.Count == 0) { _pendingStudentId = ""; RenderAll(); SetStatus("已取消待落位"); return; }
        if (_pickedCells.Count == 0)
        {
            _pendingStudentId = sid;
            RenderAll();
            SetStatus($"已选「{SeatService.DisplayName(_roster, sid)}」：请点一个座位格落位（再次点该学生可取消）");
            return;
        }
        string target = _pickedCells[0];
        var targetCell = SeatService.CellOf(_seating, target);
        string nm = SeatService.DisplayName(_roster, sid);
        BackupBeforeOverwrite("调整座位落位前");
        foreach (var c in _seating.Cells.Where(c => string.Equals(c.StudentId, sid, StringComparison.Ordinal)))
            c.StudentId = null;
        SeatService.SetCellStudent(_seating, target, sid);
        RemovePrefillAtCell(target);
        _pickedCells.Clear();
        _pendingStudentId = "";
        Save("调整座位落位");
        RenderAll();
        SetStatus($"已把 {nm} 放到 {SeatNoText(targetCell ?? new SeatCell { Index = target })}");
    }

    /// <summary>点座槽时若有待落位学生，直接落位；返回是否已处理。</summary>
    bool TryCommitPendingAt(string cellIndex)
    {
        if (string.IsNullOrEmpty(_pendingStudentId)) return false;
        string sid = _pendingStudentId;
        _pendingStudentId = "";
        _pickedCells.Clear();
        _pickedCells.Add(cellIndex);
        PlaceStudentToSlot(sid);
        return true;
    }

    /// <summary>记录人点选候选：本班课表任课老师 + 用户表里「电教管理员」（Role=student）账号，零新增身份。</summary>
    (List<string> Teachers, List<string> AvAdmins) RecorderCandidates()
    {
        string clsName = _roster.ClassName ?? "";
        var teachers = new List<string>();
        var cls = _schedule?.Classes.FirstOrDefault(c =>
            string.Equals(c.ClassName, clsName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.ClassName.Replace(ClassSchedule.ManualSuffix, "").Replace(ClassSchedule.LegacyManualSuffix, "").Trim(),
                             clsName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (cls?.Data != null)
            foreach (var byPeriod in cls.Data.Values)
                foreach (var list in byPeriod.Values)
                    foreach (var l in list)
                        if (!string.IsNullOrWhiteSpace(l.Teacher)) teachers.Add(l.Teacher.Trim());
        teachers = teachers.Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();

        var avs = new List<string>();
        try
        {
            foreach (var u in Store.LoadUsers().Users)
            {
                if (!string.Equals(u.Role, UserRole.Student, StringComparison.OrdinalIgnoreCase)) continue;
                bool mine = u.ClassNames.Count == 0 || u.ClassNames.Any(c => string.Equals(c, clsName, StringComparison.OrdinalIgnoreCase));
                if (!mine && clsName.Length > 0) continue;
                string label = string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName.Trim();
                if (label.Length > 0) avs.Add(label);
            }
        }
        catch { }
        return (teachers, avs.Distinct(StringComparer.Ordinal).ToList());
    }

    void ChangeRecorder()
    {
        string ctx = $"{_date:yyyy-MM-dd} 第 {_period} 节 · {_session?.Subject ?? ""} · 课表任课老师：{_session?.RecorderDefault.TimetableTeacher ?? ""}";
        var (teachers, avs) = RecorderCandidates();
        var r = SeatDialogs.AskRecorder(OwnerWin, _recorder, ctx, teachers, avs);
        if (r == null) return;
        if (r.Source == "manual") SeatService.SetManualRecorder(_attendance, _date, _period, r);
        else if (_session != null) _session.RecorderManual = null;
        ResolveSessionAndRecorder();
        Save("本节记录人");
        RenderAll();
        SetStatus($"本节记录人已切换为：{_recorder.Display}");
    }

    void BackupBeforeOverwrite(string reason)
    {
        _lastBackup = SeatStore.Backup(reason);
        if (!string.IsNullOrWhiteSpace(_lastBackup))
            SeatStore.ProtectedBackupNames.Add(_lastBackup);
    }

    void UndoLastBackup()
    {
        if (string.IsNullOrWhiteSpace(_lastBackup))
        { MessageBox.Show(OwnerWin, "本次会话还没有可撤销的座位覆盖。", "一步撤销"); return; }
        if (MessageBox.Show(OwnerWin, $"撤销到备份 {_lastBackup}？将恢复覆盖前的名单、座位与分组（考勤 / 点评 / 抽人历史本就不动）。",
            "一步撤销", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!SeatStore.Restore(_lastBackup))
        { MessageBox.Show(OwnerWin, "撤销失败：备份文件已不存在。", "一步撤销"); return; }
        ReloadFromDisk();
        SeatStore.ProtectedBackupNames.Remove(_lastBackup);
        _lastBackup = null;
        SetStatus("已一步撤销到覆盖前状态");
    }

    internal void ReloadFromDisk()
    {
        var r = SeatStore.LoadRoster(); var s = SeatStore.LoadSeatingOrDefault();
        var a = SeatStore.LoadAttendance(); var v = SeatStore.LoadReviews();
        var d = SeatStore.LoadDraw(); var g = SeatService.EnsureDefaultScheme(SeatStore.LoadMemberGroups());
        _roster.Students = r.Students; _roster.ClassName = r.ClassName; _roster.ClassKey = r.ClassKey; _roster.Imports = r.Imports;
        _seating.Cols = s.Cols; _seating.Rows = s.Rows; _seating.Cells = s.Cells;
        _seating.ExtraLeftCols = s.ExtraLeftCols; _seating.ExtraRightCols = s.ExtraRightCols; _seating.ExtraBottomRows = s.ExtraBottomRows;
        _seating.ExtraSeats = s.ExtraSeats?.ToList() ?? new();
        _seating.GroupCols = s.GroupCols; _seating.GroupRows = s.GroupRows;
        _seating.ExtraZones = s.ExtraZones; _seating.Grouping = s.Grouping; _seating.FixedNotDrawn = s.FixedNotDrawn;
        SeatService.EnsureLayoutV4(_seating);
        _attendance.Sessions = a.Sessions; _reviews.Events = v.Events; _draw.Rounds = d.Rounds;
        _groups.Schemes = g.Schemes; _groups.ActiveSchemeId = g.ActiveSchemeId;
        _prefill = SeatOcrPrefillStore.Load();
        _batch.Clear(); _batchChecked.Clear(); _pickedCells.Clear(); _pendingStudentId = "";
        _expandedCard = -1;
        _reviewTag = ""; _reviewDraft = "";
        ResetDragState();
        ResolveSessionAndRecorder();
        RenderAll();
    }

    /// <summary>教室机打开座位表时，若有待确认的教师机座位包订单，弹差异预览由电教管理员裁决（无免确认直接写入）。</summary>
    void CheckPendingSeatOrders()
    {
        // 诊断（--ui-check / --shot）里不弹确认窗：无人值守跑测试 / 截图，模态弹窗会卡住整条流水线
        if (ClassroomOverlayHandle.DiagnosticOff) return;
        try
        {
            var pending = BoardSyncService.PendingDecisionRecords()
                .Where(r => r.Order.IsSeatPlan && r.Direction == BoardSyncConsts.DirIn).ToList();
            foreach (var rec in pending)
            {
                var pkg = SeatPackageApplier.Deserialize(rec.Order.SeatPackageJson);
                if (pkg == null) continue;
                if (!SeatExchangeDialogs.ConfirmSeatPackage(OwnerWin, _roster, _seating, _groups, pkg, out _)) continue;
                var (ok, msg, _) = BoardSyncService.Apply(rec.MsgId, BoardSyncConsts.DecReplace);
                if (ok)
                {
                    _lastBackup = SeatStore.BackupNames().FirstOrDefault() ?? _lastBackup;
                    ReloadFromDisk();
                    SetStatus(msg + " · 可点「撤销上次覆盖」或收件箱撤回");
                }
                else MessageBox.Show(OwnerWin, msg, "应用座位包", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch { }
    }

    // =====================================================================
    // 页面外壳（方案 A）：不再自带顶栏 / 侧栏 / 窗口按钮 —— 由主窗口侧栏一级页面承载
    // 仅保留：页头（标题 + 副标题 + 动作按钮）+ 模式条 + 内容区（座位区 | 右侧面板）
    // =====================================================================
    void BuildPage()
    {
        _root = new Grid { Background = Brushes.Transparent };
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // r338：页头缩成 34px 纯信息行（标题 + 班级 + ⓘ 提示），全部操作按钮移到底部操作坞。
        _pageHeadHost = new Grid { Margin = new Thickness(14, 8, 12, 2) };
        Grid.SetRow(_pageHeadHost, 0);
        _root.Children.Add(_pageHeadHost);

        _contentHost = new Grid { Margin = new Thickness(14, 0, 12, 6) };
        _contentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _contentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _seatHost = new Border { Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Stretch };
        Grid.SetColumn(_seatHost, 0);
        _contentHost.Children.Add(_seatHost);

        _rightPanel = new Border
        {
            Background = Brushes.Transparent, Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(_rightPanel, 1);
        _contentHost.Children.Add(_rightPanel);

        Grid.SetRow(_contentHost, 1);
        _root.Children.Add(_contentHost);

        // r338：底部操作坞（状态行 + 操作行 / 批量条浮层 / 专注悬浮坞 / 浮层嵌入态均在此重建）
        _dockHost = new Grid();
        Grid.SetRow(_dockHost, 2);
        _root.Children.Add(_dockHost);
        Content = _root;
    }

    /// <summary>r3xx（D）：主窗进入 / 退出专注模式时调用 —— r338 起改为底部悬浮操作坞，页头仅标题一行。</summary>
    public void SetFocusChrome(bool on)
    {
        if (_focusChrome == on) return;
        _focusChrome = on;
        _pageHeadHost.Margin = on ? new Thickness(12, 8, 12, 4) : new Thickness(14, 8, 12, 2);
        _contentHost.Margin = on ? new Thickness(12, 0, 12, 6) : new Thickness(14, 0, 12, 6);
        RenderAll();
    }

    internal bool DiagFocusChrome => _focusChrome;

    // =====================================================================
    // r335 课堂浮层嵌入态：外壳给顶栏（班级 / 四段 / 记录人 / 返回课件），本页只管内容
    // =====================================================================
    internal bool OverlayHosted => _overlayHost;
    internal string OverlayMode => _mode;
    internal string OverlayClassText => string.IsNullOrWhiteSpace(_roster.ClassName) ? "未选班级" : _roster.ClassName!;
    internal string OverlayRecorderText => "记录人：" + _recorder.Display;
    internal string OverlayLessonText
    {
        get
        {
            string subj = _session?.Subject ?? "";
            return subj.Length > 0 ? $"第 {_period} 节 · {subj}" : $"第 {_period} 节";
        }
    }

    /// <summary>模式被页面自己改了（如点评页按钮）时通知外壳同步顶栏分段。</summary>
    internal event Action? OverlayModeChanged;

    internal void SetOverlayHost(bool on)
    {
        if (_overlayHost == on) return;
        _overlayHost = on;
        if (on) _focusChrome = false;
        RenderAll();
    }

    /// <summary>外壳顶栏点分段时调用：切到 seat / attendance / review。</summary>
    internal void OverlaySetMode(string mode)
    {
        if (mode != "seat" && mode != "attendance" && mode != "review") return;
        if (string.Equals(_mode, mode, StringComparison.Ordinal)) return;
        SetMode(mode);
    }

    /// <summary>外壳顶栏点「记录人」时调用：复用现有选择窗（仅当前节次）。</summary>
    internal void OverlayAskRecorder() => ChangeRecorder();

    /// <summary>r340：外壳接管浮层顶栏右侧（统计+当前页操作）与底坞中间操作。</summary>
    internal void SetOverlayChromeSink(Action<UIElement?, UIElement>? sink)
    {
        _overlayChromeSink = sink;
        if (sink != null && _overlayHost) RenderDock();
    }

    internal int DiagPageHeadChildCount => _pageHeadHost.Children.Count;

    internal List<string> DiagListButtons(StackPanel? sp)
    {
        var list = new List<string>();
        if (sp == null) return list;
        void Walk(DependencyObject d)
        {
            if (d is Button b && b.Content is string s && s.Length > 0) list.Add(s);
            foreach (object o in LogicalTreeHelper.GetChildren(d))
                if (o is DependencyObject c) Walk(c);
        }
        Walk(sp);
        return list;
    }
    internal List<string> DiagOverlayTopButtons => DiagListButtons(_overlayTopActions);
    internal List<string> DiagOverlayMidButtons => DiagListButtons(_overlayMidActions);
    internal UIElement? OverlayTopActions => _overlayTopActions;
    internal UIElement? OverlayMidActions => _overlayMidActions;

    // =====================================================================
    // 局部重绘入口
    // =====================================================================
    void RenderAll()
    {
        if (_rendering) return;
        StopDrawAnimation();
        _rendering = true;
        try
        {
            RenderPageHead();
            RenderSeats();
            RenderRightPanel();
        }
        finally { _rendering = false; }
    }

    static Border SegBar(params UIElement[] items)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is FrameworkElement fe && i < items.Length - 1) fe.Margin = new Thickness(0, 0, 2, 0);
            sp.Children.Add(items[i]);
        }
        return new Border
        {
            Background = SeatUi.Seg, CornerRadius = new CornerRadius(9), Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center, Child = sp
        };
    }

    static Button SegBtn(string text, bool on, Action click, double h = 28, double pad = 14, double radius = 7, double fontSize = 13)
    {
        var b = new Button
        {
            Content = text, Height = h, Padding = new Thickness(pad, 0, pad, 0), FontSize = fontSize,
            Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(radius), FocusVisualStyle = null,
            BorderThickness = new Thickness(1)
        };
        if (on)
        {
            b.Background = SeatUi.Paper; b.Foreground = SeatUi.Ink; b.FontWeight = FontWeights.SemiBold;
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x12, 0x10, 0x18, 0x28));
        }
        else
        {
            b.Background = Brushes.Transparent; b.Foreground = SeatUi.Muted; b.FontWeight = FontWeights.Normal;
            b.BorderBrush = Brushes.Transparent;
        }
        b.Click += (_, _) => click();
        return b;
    }

    string ModeHintText()
    {
        if (_mode == "seat")
        {
            if (_editMode)
                return "拖动座位交换 · 拖到空位=挪位 · 加座带空白格点「＋」标注加座（右键取消）· 底坞可切 两人 / 两组 / 两列 / 两行";
            if (_compareMode)
                return "图片版对照落位：点座位格 → 从本地名单挑人落位";
            return "左上角表扬加权分 · 右上角提醒加权分（0 留空）· 左下角分组方案 · 右下角组内编号（1号最强）· 点学生卡可选中并设「固定不抽」（随机抽人跳过）· 排座 / 对调点底坞「调整座位」";
        }
        if (_mode == "attendance")
            return "先选标记笔（出勤 / 迟到 / 请假 / 缺勤），再点学生姓名即标为该状态；点「循环」可恢复逐点切换 · 点底坞记录人可改（仅当前节次）";
        return "点座位选人自动回「点评卡片」；左上表扬 / 右上提醒 / 左下小组 / 右下编号；随机抽人不重复，落位后自动切回点评卡片";
    }

    void RequestFocus(bool on)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.SetFocusMode(on);
        else { _focusChrome = on; RenderAll(); }
    }

    // =====================================================================
    // 按班级分库：页头班级切换（每班独立名单 / 座位 / 考勤 / 点评 / 抽人 / 分组）
    // =====================================================================

    /// <summary>页头班级名：平时可点开班级菜单切换；教室机锁定班级时只显示不可切。</summary>
    UIElement BuildClassSwitchControl(string cls)
    {
        if (!SeatClassCatalog.SwitchAllowed)
        {
            var locked = SeatUi.Lbl(cls, 12.5, false, SeatUi.Muted);
            locked.ToolTip = "本机为教室机并已锁定班级：座位表跟随本机锁定班级，不可切换";
            return locked;
        }
        var btn = new Button
        {
            Content = cls + " ▾", FontSize = 12.5, FontWeight = FontWeights.Normal, Foreground = SeatUi.Muted,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(5, 1, 5, 1),
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "切换座位表班级：每个班独立保存名单 / 座位 / 考勤 / 点评 / 抽人 / 分组，本机已有的班可随时切回"
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            ShowClassSwitchMenu(btn);
        };
        return btn;
    }

    void ShowClassSwitchMenu(Button anchor)
    {
        string curKey = SeatStore.NormClassKey(SeatStore.ActiveClassKey);
        string curName = string.IsNullOrWhiteSpace(_roster.ClassName) ? curKey : _roster.ClassName;
        var opts = SeatClassCatalog.Options(string.IsNullOrWhiteSpace(curKey) ? curName : curKey, curName);
        var menu = new ContextMenu
        {
            PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            StaysOpen = false
        };
        foreach (var o in opts)
        {
            bool isCur = string.Equals(o.Key, curKey, StringComparison.Ordinal);
            var mi = new MenuItem
            {
                Header = isCur ? $"{o.Name}（当前）" : (o.HasData ? o.Name : $"{o.Name}（新建空座位表）"),
                IsEnabled = !isCur,
                FontSize = 12.5
            };
            mi.Click += (_, _) => { SwitchToClass(o.Key, o.Name, askIfMissing: true); };
            menu.Items.Add(mi);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "没有可切换的班级", IsEnabled = false });
        menu.IsOpen = true;
    }

    /// <summary>
    /// 切换座位表班级：只移动当前班指针（目标班没有数据时经确认后建空座位表），原班数据完整保留。
    /// 切换后整页重载为目标班的名单 / 座位 / 考勤 / 点评 / 抽人 / 分组。
    /// </summary>
    internal bool SwitchToClass(string key, string? name = null, bool askIfMissing = true)
    {
        string wantKey = SeatStore.NormClassKey(key);
        string curKey = SeatStore.NormClassKey(SeatStore.ActiveClassKey);
        if (wantKey.Length == 0) return false;
        if (string.Equals(wantKey, curKey, StringComparison.Ordinal))
        {
            SetStatus($"当前已是「{_roster.ClassName}」座位表");
            return false;
        }
        if (!SeatClassCatalog.SwitchAllowed)
        {
            if (!askIfMissing)
                return false;
            MessageBox.Show(OwnerWin, "本机为教室机并已锁定班级：座位表跟随本机锁定班级，不能切换到其他班级。", "切换座位表班级",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        string wantName = SeatClassCatalog.DisplayNameFor(wantKey, name);
        bool hasData = SeatStore.HasClassData(wantKey);
        if (!hasData && askIfMissing)
        {
            string curName = string.IsNullOrWhiteSpace(_roster.ClassName) ? curKey : _roster.ClassName;
            var ans = MessageBox.Show(OwnerWin,
                $"本机还没有「{wantName}」的座位表数据。\n\n将新建该班的空座位表并切换过去（名单为空，可随后导入该班名单或座位表）。\n当前「{curName}」的数据会完整保留，可随时切回来。",
                "切换座位表班级", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (ans != MessageBoxResult.OK) return false;
        }
        if (!SeatStore.SwitchClass(wantKey, wantName, createIfMissing: true))
        {
            if (!askIfMissing) return false;
            MessageBox.Show(OwnerWin, "切换班级失败：本机锁定班级或写盘失败。", "切换座位表班级",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        _lastBackup = "";
        _pendingStudentId = "";
        _pickedCells.Clear();
        _editMode = false;
        _compareMode = false;
        _reviewDraft = "";
        _expandedCard = -1;
        ReloadFromDisk();
        SetStatus($"已切换到「{_roster.ClassName}」座位表：每班名单 / 座位 / 考勤 / 点评独立保存，原班数据保留");
        return true;
    }

    internal bool DiagClassSwitchAllowed => SeatClassCatalog.SwitchAllowed;
    internal string DiagClassLabel => string.IsNullOrWhiteSpace(_roster.ClassName) ? "未选班级" : _roster.ClassName;
    internal string DiagActiveClassKey => SeatStore.ActiveClassKey;
    internal string DiagClassSwitchButtonText
    {
        get
        {
            string found = "";
            void Walk(DependencyObject d)
            {
                if (d is Button b && b.Content is string s && s.EndsWith("▾", StringComparison.Ordinal)) found = s;
                foreach (object o in LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            foreach (var c in _pageHeadHost.Children)
                if (c is DependencyObject dd) Walk(dd);
            return found;
        }
    }
    internal bool DiagSwitchClassTo(string key) => SwitchToClass(key, null, askIfMissing: false);
    internal List<string> DiagClassOptions() => SeatClassCatalog.Options(SeatStore.ActiveClassKey, _roster.ClassName)
        .Select(o => o.Key).ToList();

    /// <summary>r338：页头只留「标题 + 班级 + ⓘ 模式提示」一行（34px）；所有操作按钮在底部操作坞（RenderDock）。</summary>
    void RenderPageHead()
    {
        _pageHeadHost.Children.Clear();
        if (_overlayHost)
        {
            // r335 课堂浮层嵌入态：标题 / 四段 / 记录人 / 操作由浮层顶栏给，本页不再出页头；
            // 底部操作坞只保留状态行 + 当前模式操作（不重复分段 / 专注 / 记录人）。
            _focusToggleBtn = null;
            _pageHeadHost.Margin = new Thickness(0);
            RenderDock();
            return;
        }
        _pageHeadHost.Margin = _focusChrome ? new Thickness(12, 8, 12, 4) : new Thickness(14, 8, 12, 2);

        var strip = new Grid { Height = 32 };
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // r340：考勤/点评当前页操作紧跟统计

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(SeatUi.Lbl("座位表", 15, true, SeatUi.Ink));
        left.Children.Add(new Border
        {
            Width = 1, Height = 14, Background = new SolidColorBrush(Color.FromRgb(0xE1, 0xE6, 0xEE)),
            Margin = new Thickness(10, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center
        });
        string cls = string.IsNullOrWhiteSpace(_roster.ClassName) ? "未选班级" : _roster.ClassName;
        left.Children.Add(BuildClassSwitchControl(cls));
        var infoTb = SeatUi.Lbl("i", 10.5, true, new SolidColorBrush(Color.FromRgb(0x98, 0xA2, 0xB3)), TextAlignment.Center);
        infoTb.VerticalAlignment = VerticalAlignment.Center;
        left.Children.Add(new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD5, 0xDD, 0xE8)), BorderThickness = new Thickness(1),
            Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, ToolTip = ModeHintText(), Child = infoTb
        });
        Grid.SetColumn(left, 0);
        strip.Children.Add(left);
        // r339：统计文案（原底坞按钮上方「已排座 … 无座位」一段）移到页头与标题同一行、右对齐；
        // 灰色「已选中 N 个座槽…」等状态消息留在底部状态栏。
        var stats = BuildHeadStats();
        Grid.SetColumn(stats, 1);
        strip.Children.Add(stats);
        // r340：考勤日期节次 / 考勤历史 / 导出，点评设置 / 展示模式 上移到页头最右；<1200 收进「更多 ▾」
        if (BuildModeHeadActions() is UIElement actions)
        {
            Grid.SetColumn(actions, 2);
            strip.Children.Add(actions);
        }
        _pageHeadHost.Children.Add(strip);

        RenderDock();
    }
}
