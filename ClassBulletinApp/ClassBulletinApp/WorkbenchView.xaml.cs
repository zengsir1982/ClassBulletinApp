using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
// 项目同时引用 WPF 与 WinForms，这里明确取 WPF 的 UserControl
using UserControl = System.Windows.Controls.UserControl;
// 拖放相关同名类型在 WinForms 里也有，显式取 WPF 的
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using DataObject = System.Windows.DataObject;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;

namespace ClassBulletinApp;

/// <summary>工作台三列的宽度比例（A = 第一列，C = 第三列；中间那列 = 1 − A − C）。</summary>
public sealed class WorkbenchColumns
{
    /// <summary>每列占的星号比例，长度 = 当前列数。空 = 用该列数的默认比例。</summary>
    public double[] Ratios { get; set; } = System.Array.Empty<double>();

    /// <summary>
    /// 每列锁定的像素宽度，长度 = 当前列数；0 = 该列不锁、仍按 <see cref="Ratios"/> 的比例分。
    /// <para>★ 锁住的列在 Grid 里是 Pixel 宽度：窗口变宽它不动，多出来的宽度全归按比例分的那些列。
    /// 这正是「倒计时内容固定，多出来的宽度让给中间列」的落点。</para>
    /// </summary>
    public double[] Bases { get; set; } = System.Array.Empty<double>();

    /// <summary>第 i 列锁定的像素宽；没锁 / 越界返回 0。</summary>
    public double BaseOf(int i)
        => Bases != null && i >= 0 && i < Bases.Length && Bases[i] > 0 ? Bases[i] : 0;

    /// <summary>这一列是否被锁。</summary>
    public bool IsLocked(int i) => BaseOf(i) > 0;

    /// <summary>兼容旧调用：三列时的第一列比例。</summary>
    public double A => Ratios.Length > 0 ? Ratios[0] : 0.25;

    /// <summary>兼容旧调用：三列时的最后一列比例。</summary>
    public double C => Ratios.Length > 0 ? Ratios[^1] : 0.25;
}

/// <summary>工作台一屏要显示的全部内容。由 MainWindow 按既有口径算好后交进来。</summary>
/// <summary>
/// 「跟随便签」时给工作台行用的包装：把便签那一行自己的颜色带过来。
/// <para>★ 只在卡片选了「跟随便签」时才包一层；其余卡片仍走原来的 ClassBoardLine / 字符串，
/// 老外观和选择行为一字不变。</para>
/// </summary>
public sealed class WbStyledLine
{
    /// <summary>不分段时整行的文字（分段时留空，避免同一行写两遍）。</summary>
    public string Text { get; init; } = "";

    /// <summary>第一段（便签的「科目 / 岗位 / 标题」那一截）。空 = 不分段。</summary>
    public string Head { get; init; } = "";
    /// <summary>两段之间的分隔符（"：" / " · "）。</summary>
    public string Sep { get; init; } = "";
    /// <summary>第二段（便签的「内容 / 人员」那一截）。</summary>
    public string Tail { get; init; } = "";

    public string ClassKey { get; init; } = "";
    public bool HasClass => !string.IsNullOrWhiteSpace(ClassKey);
    public string? TipOrNull => string.IsNullOrWhiteSpace(Tip) ? null : Tip;
    public string Tip { get; init; } = "";

    /// <summary>不分段时的整行颜色。</summary>
    public System.Windows.Media.Brush Foreground { get; init; } = System.Windows.Media.Brushes.Black;
    /// <summary>第一段颜色（便签标题色）；没设就是主题色。</summary>
    public System.Windows.Media.Brush HeadForeground { get; init; } = System.Windows.Media.Brushes.Black;
    /// <summary>第二段颜色（便签正文色）；没设就是主题色。</summary>
    public System.Windows.Media.Brush TailForeground { get; init; } = System.Windows.Media.Brushes.Black;

    public System.Windows.FontWeight Weight { get; init; } = System.Windows.FontWeights.Normal;
}

public sealed class WorkbenchModel
{
    public string LessonMeta { get; set; } = "";
    public List<AgendaEntry> Timeline { get; set; } = new();
    public int LessonCount { get; set; }
    public int ChangedCount { get; set; }

    /// <summary>教室机课程卡显示范围：all = 整天；focus = 正在上 + 接下来两节。</summary>
    public string LessonScope { get; set; } = WorkspaceModuleKeys.LessonScopeAll;

    /// <summary>范围切换的说明 / 兜底提示（例如作息没配时间时显示整天）。</summary>
    public string LessonScopeNote { get; set; } = "";

    public string TodoValue { get; set; } = "";
    public string TodoDetail { get; set; } = "";
    public bool TodoUrgent { get; set; }

    /// <summary>我的任教班：一行一个班，含今天的节次与作业 / 缺交情况（取自教室机快照）。</summary>
    public List<WorkspaceCards.ClassBoardLine> ClassWorkRows { get; set; } = new();
    public string ClassesMeta { get; set; } = "";
    public string ClassesNote { get; set; } = "";

    /// <summary>教室机「作业公示」独立卡：一行一条作业。</summary>
    public List<WorkspaceCards.ClassBoardLine> HomeworkRows { get; set; } = new();
    public string HomeworkMeta { get; set; } = "";

    /// <summary>教室机「缺交名单」独立卡：一行一科缺交。</summary>
    public List<WorkspaceCards.ClassBoardLine> MissingRows { get; set; } = new();
    public string MissingMeta { get; set; } = "";

    /// <summary>卡片正文的默认格式（精确磅值）；null = 教师机 12.5 / 教室机 20 号（r232）。</summary>
    public WorkbenchTextStyle? CardTextStyle { get; set; }

    /// <summary>逐张卡片的样式覆盖；没有键的卡跟随 <see cref="CardTextStyle"/>。</summary>
    public Dictionary<string, WorkbenchCardStyle>? CardStyles { get; set; }

    /// <summary>通知公告各行（标题 + 内容摘要）；颜色直接挂在行上，不再另配一张「行文字 → 颜色」的表。</summary>
    public List<WorkspaceCards.ClassBoardLine> NoticeRows { get; set; } = new();

    /// <summary>
    /// 自定义便签卡：一行一张本机便签（标题 + 内容摘要，桌面收起的行尾标「已收起」）。
    /// <para>★ 只读本机 settings.json 里的 <c>CustomNotes</c>，不走同步、不碰共享目录：
    /// 自定义便签本来就是"自己记的"，同步出去反而会把别人的便签贴到教室大屏上。</para>
    /// </summary>
    public List<WorkspaceCards.ClassBoardLine> CustomNoteRows { get; set; } = new();

    /// <summary>自定义便签卡的右上角计数（「本机 3 张 · 收起 1」）。</summary>
    public string CustomNotesMeta { get; set; } = "";

    /// <summary>今日值日：一行一个班，只列今天有值日的班。</summary>
    public List<WorkspaceCards.ClassBoardLine> DutyRows { get; set; } = new();
    public string DutyMeta { get; set; } = "";

    /// <summary>管理员专属卡：全校规模 + 两个入口。非空才显示（模块开关打开时才有内容）。</summary>
    public List<string> AdminRows { get; set; } = new();
    public string AdminMeta { get; set; } = "";

    /// <summary>
    /// 成绩速览卡（图 01 · v0.8）：本机成绩册最近一场考试的摘要（均分 / 前 60% 率 / 临界生 / 五档达标徽章）。
    /// <para>★ 由 MainWindow 调 <c>WorkspaceCards.GradeCard(...)</c> 只读算好传进来；null = 没加载 / 教室机，整卡隐藏。
    /// 非 null 但 <see cref="WorkspaceCards.GradeCardInfo.HasData"/> 为 false → 卡里显示空态「还没有成绩记录 …」。</para>
    /// </summary>
    public WorkspaceCards.GradeCardInfo? GradeCard { get; set; }

    /// <summary>顶部倒计时横幅；null = 没有未过期的事件，整块不出现。</summary>
    public WorkspaceCards.CountdownLead? Countdown { get; set; }

    public string NoticeMeta { get; set; } = "";

    public string LedgerText { get; set; } = "";

    public List<AgendaEntry> Agenda { get; set; } = new();
    /// <summary>资料卡最近文件：带 Id，双击 / 右键菜单才能定位到索引里的那一条。</summary>
    public List<ResourceItem> RecentResources { get; set; } = new();
    public int ResourceCount { get; set; }

    public IReadOnlyDictionary<string, bool> Modules { get; set; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>各列宽度比例；长度应与 <see cref="ColumnCount"/> 一致，空 = 用默认比例。</summary>
    public WorkbenchColumns Columns { get; set; } = new();

    /// <summary>卡片列数（1–4）。教师机默认 3、教室机默认 2，由 MainWindow 按本机设置传进来。</summary>
    public int ColumnCount { get; set; } = 3;

    /// <summary>卡片摆放（列间用 | 分隔，列内用 , 分隔模块键）。空串 = 该列数的默认布局。</summary>
    public string CardOrder { get; set; } = "";

    /// <summary>教室机班级工作台模式：改卡名与动作口径，并在底部显示常用软件快捷栏。</summary>
    public bool ClassroomMode { get; set; }

    /// <summary>
    /// 卡片里的长内容是否换行（来自本机设置的 <c>WorkspaceAutoWrap</c>）。
    /// <para>★ 只作用于教师机那三套行模板；教室机大屏走 <c>ClassroomRowTemplate</c>，
    /// 本来就换行，不看这项 —— 后排学生看省略号等于没写。</para>
    /// </summary>
    public bool AutoWrap { get; set; }

    /// <summary>教室机底部快捷方式（与悬浮课表共用 QuickLaunchers 配置）。</summary>
    public List<QuickLaunchItem> QuickLaunch { get; set; } = new();
}

/// <summary>
/// 教师工作台视图。只负责呈现与转发按钮，所有数据由 MainWindow 按既有口径算好后传进来 —
/// 严禁在这里另算课表或直连共享目录（跨周调代课漏显示就是口径分叉造成的）。
/// </summary>
public partial class WorkbenchView : UserControl
{
    /// <summary>当前渲染的是教室机班级工作台还是教师个人工作台。</summary>
    public bool ClassroomMode { get; private set; }

    /// <summary>
    /// 行文字是否换行（r255「长内容自动换行」开关）。三个教师机行模板都用它决定
    /// <c>TextWrapping</c>；默认 <c>NoWrap</c> = 以前的样子（一行摘要 + 悬停看全文）。
    /// <para>★ 之所以做成依赖属性而不是换模板：换模板要复制三份 DataTemplate，
    /// 还要跟着「跟随便签」那条换模板的路一起改，容易漏。</para>
    /// </summary>
    public static readonly DependencyProperty RowTextWrappingProperty = DependencyProperty.Register(
        nameof(RowTextWrapping), typeof(TextWrapping), typeof(WorkbenchView),
        new PropertyMetadata(TextWrapping.NoWrap));

    /// <summary>行文字是否省略号收尾；换行时必须是 <c>None</c>，否则最后一行还会被切掉。</summary>
    public static readonly DependencyProperty RowTextTrimmingProperty = DependencyProperty.Register(
        nameof(RowTextTrimming), typeof(TextTrimming), typeof(WorkbenchView),
        new PropertyMetadata(TextTrimming.CharacterEllipsis));

    public TextWrapping RowTextWrapping
    {
        get => (TextWrapping)GetValue(RowTextWrappingProperty);
        set => SetValue(RowTextWrappingProperty, value);
    }

    public TextTrimming RowTextTrimming
    {
        get => (TextTrimming)GetValue(RowTextTrimmingProperty);
        set => SetValue(RowTextTrimmingProperty, value);
    }

    /// <summary>
    /// ★ 工作台真正有卡片的模块键。设置里出现的每一个可选模块都必须在这里有一张卡，
    /// 否则老师勾了开关却什么也不显示（v1.0.31 的「值日与倒计时」就是这个毛病）。
    /// 诊断 r197 会把 <see cref="WorkspaceModuleKeys.Optional"/> 与它逐项对齐。
    /// <para>★ 后两项是教室机专用的「作业公示 / 缺交名单」：教师机不显示，但卡片要参与拖放与布局归一。</para>
    /// </summary>
    public static readonly string[] Supported =
    {
        WorkspaceModuleKeys.Schedule, WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Classes,
        WorkspaceModuleKeys.Countdown, WorkspaceModuleKeys.Duty, WorkspaceModuleKeys.Notice,
        WorkspaceModuleKeys.CustomNotes,
        WorkspaceModuleKeys.Grades,
        WorkspaceModuleKeys.Ledger,
        WorkspaceModuleKeys.Agenda, WorkspaceModuleKeys.Resources, WorkspaceModuleKeys.Admin,
        WorkspaceModuleKeys.ClassroomHomework, WorkspaceModuleKeys.ClassroomMissing
    };

    public event EventHandler<string>? ActionRequested;

    /// <summary>拖动分隔条结束：把新的三列比例交出去记在本机设置里。</summary>
    public event EventHandler<WorkbenchColumns>? SplitRatioChanged;

    /// <summary>拖动卡片换位置后：把新的摆放交出去记在本机设置里。</summary>
    public event EventHandler<string>? CardLayoutChanged;

    /// <summary>默认摆放（3 列、教师机）：第一列要处理的、第二列班级和自己、第三列按时看的。</summary>
    public static string DefaultLayout => DefaultLayoutFor(3, false);

    /// <summary>
    /// 某个列数的默认摆放。
    /// <para>★ 2 列是教室机大屏的默认档：左边放本班作业 / 缺交 / 值日（学生最常看的），
    /// 右边放课表 / 倒计时 / 通知 / 台账。3 列沿用教师机原布局。</para>
    /// <para>列数变化时不会走这里 —— 用户选了「按顺序平铺后平均分列」，
    /// 这里只在<b>首次</b>进入某个列数（本机还没有摆放存档）时用。</para>
    /// </summary>
    public static string DefaultLayoutFor(int cols, bool classroom)
    {
        cols = WorkspaceModuleKeys.NormalizeColumnCount(cols, classroom ? 2 : 3);
        var t = WorkspaceModuleKeys.Todo;
        var n = WorkspaceModuleKeys.Notice;
        var l = WorkspaceModuleKeys.Ledger;
        var a = WorkspaceModuleKeys.Admin;
        var c = WorkspaceModuleKeys.Classes;
        var h = WorkspaceModuleKeys.ClassroomHomework;
        var m = WorkspaceModuleKeys.ClassroomMissing;
        var d = WorkspaceModuleKeys.Duty;
        var ag = WorkspaceModuleKeys.Agenda;
        var r = WorkspaceModuleKeys.Resources;
        var cd = WorkspaceModuleKeys.Countdown;
        var sc = WorkspaceModuleKeys.Schedule;
        // 自定义便签默认贴着「通知公告」：都是"贴在板上的字"，老师找它们时也是往同一处看
        var cn = WorkspaceModuleKeys.CustomNotes;
        // 成绩速览（教师机专属，v0.8）：紧跟任教班卡，看完班级顺手看最近一次考试
        var gd = WorkspaceModuleKeys.Grades;

        string[][] grid = classroom
            ? cols switch
            {
                1 => new[] { new[] { h, m, d, sc, cd, n, cn, l } },
                2 => new[] { new[] { h, m, d }, new[] { sc, cd, n, cn, l } },
                4 => new[] { new[] { h, m }, new[] { d, n }, new[] { sc, cd, cn }, new[] { l } },
                _ => new[] { new[] { n, cn, l }, new[] { h, m, d }, new[] { cd, sc } }
            }
            : cols switch
            {
                1 => new[] { new[] { t, n, cn, l, a, c, gd, d, ag, r, cd, sc } },
                2 => new[] { new[] { t, n, cn, l, a }, new[] { c, gd, d, ag, r, cd, sc } },
                4 => new[] { new[] { t, n }, new[] { cn, l, a }, new[] { c, gd, d, ag, r }, new[] { cd, sc } },
                _ => new[] { new[] { t, n, cn, l, a }, new[] { h, m, c, gd, d, ag, r }, new[] { cd, sc } }
            };
        return string.Join("|", grid.Select(col => string.Join(",", col)));
    }

    /// <summary>拖放用的数据格式（只在进程内用，不落盘）。</summary>
    const string CardFormat = "ClassBulletin.WorkbenchCard";

    public WorkbenchView()
    {
        InitializeComponent();
        // 教室机正文颜色/粗细的默认值：跟随主题，未设置时不改变现有外观
        Resources["WbContentBrush"] = TryBrush("BodyBrush", System.Windows.Media.Brushes.Black);
        Resources["WbStrongBrush"] = TryBrush("InkBrush", System.Windows.Media.Brushes.Black);
        Resources["WbContentWeight"] = FontWeights.Normal;
        InitCards();
    }

    /// <summary>任教班卡里当前选中的班（「教室机当前内容」按钮拿它当目标）。</summary>
    public string SelectedClassKey
    {
        get
        {
            if (ClassWorkList.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass) return row.ClassKey;
            return _fallbackClassKey;
        }
    }

    /// <summary>今日值日卡里当前选中的班（「安排值日」按钮拿它当目标）。</summary>
    public string SelectedDutyClassKey
    {
        get
        {
            if (DutyItems.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass) return row.ClassKey;
            return _dutyClassKey;
        }
    }

    public void Render(WorkbenchModel m)
    {
        // v1.7：成绩中心模块关闭时隐藏工作台快捷按钮（成绩速览卡在主窗口取数入口同步阻断）
        BtnGradesShortcut.Visibility = ScheduleCore.Models.BuiltInModules.IsEnabled(
            Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Grades)
            ? Visibility.Visible : Visibility.Collapsed;
        BtnSeatShortcut.Visibility = ScheduleCore.Models.BuiltInModules.IsEnabled(
            Store.LoadSettings(), ScheduleCore.Models.BuiltInModules.Seat)
            ? Visibility.Visible : Visibility.Collapsed;
        // 学生花名册（core 常驻，不随模块开关）：只在教师 / 管理员工作台、非教室大屏、且当前角色有权限时出现
        BtnRosterShortcut.Visibility = (!m.ClassroomMode && RosterBookWindow.CanAccess)
            ? Visibility.Visible : Visibility.Collapsed;
        TxtLessonMeta.Text = m.LessonMeta;
        string scope = WorkspaceModuleKeys.NormalizeLessonScope(m.LessonScope);
        BtnLessonScope.Content = scope == WorkspaceModuleKeys.LessonScopeFocus ? "看整天" : "只看当前";
        TimelineItems.ItemsSource = m.Timeline;
        TimelineItems.Visibility = m.Timeline.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        TxtLessonEmpty.Text = scope == WorkspaceModuleKeys.LessonScopeFocus && m.LessonCount > 0
            ? "当前没有正在上或接下来的课。"
            : "今天没有课。";
        TxtLessonEmpty.Visibility = m.Timeline.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 第三列只有四分之一宽：这行字一长就断成两行，看着比不写还乱。
        // 整周安排顶部就有「周课程表」按钮，不用在卡里再叮嘱一遍。
        string foot = m.LessonCount == 0
            ? "今天没有我的课。"
            : "共 " + m.LessonCount + " 节" + (m.ChangedCount > 0 ? " · 调代 " + m.ChangedCount + " 处" : "");
        if (scope == WorkspaceModuleKeys.LessonScopeFocus) foot += " · 当前 " + m.Timeline.Count + " 节";
        if (!string.IsNullOrWhiteSpace(m.LessonScopeNote)) foot += " · " + m.LessonScopeNote;
        TxtLessonFoot.Text = foot;

        TxtTodoValue.Text = m.TodoValue;
        // ★ 「3 条待办」用 20 号大字（数字要跳出来），但「没有待办」是一句话，
        //   同一个 20 号挂着就比同卡其他行大出一圈，看着像标题走错了地方 —— 没待办时退回正文档。
        TxtTodoValue.SetResourceReference(TextBlock.FontSizeProperty,
            m.TodoUrgent ? "WbTodoSize" : "WbBodySize");
        TxtTodoDetail.Text = m.TodoDetail;
        TxtTodoPill.Text = m.TodoUrgent ? "需处理" : "正常";
        TxtTodoPill.Foreground = m.TodoUrgent
            ? System.Windows.Media.Brushes.Coral
            : TryBrush("SuccessBrush", System.Windows.Media.Brushes.SeaGreen);

        TxtClassesMeta.Text = m.ClassesMeta;
        TxtClassesNote.Text = m.ClassesNote;
        TxtClassesNote.Visibility = string.IsNullOrWhiteSpace(m.ClassesNote) ? Visibility.Collapsed : Visibility.Visible;
        SetClassWork(m.ClassWorkRows, m.ClassesMeta, m.ClassesNote);
        SetClassroomList(HomeworkItems, TxtHomeworkEmpty, TxtHomeworkMeta, m.HomeworkRows, m.HomeworkMeta,
            "本班今天还没有作业公示。");
        SetClassroomList(MissingItems, TxtMissingEmpty, TxtMissingMeta, m.MissingRows, m.MissingMeta,
            "本班今天没有缺交记录。");

        SetDuty(m.DutyRows, m.DutyMeta);

        SetRows(AdminItems, null, m.AdminRows);
        TxtAdminMeta.Text = m.AdminMeta;

        ApplyCountdown(m.Countdown);

        SetRows(NoticeItems, TxtNoticeEmpty, m.NoticeRows);
        TxtNoticeMeta.Text = m.NoticeMeta;

        SetRows(CustomNoteItems, TxtCustomNoteEmpty, m.CustomNoteRows);
        TxtCustomNoteMeta.Text = m.CustomNotesMeta;

        TxtLedgerValue.Text = m.LedgerText;

        AgendaItems.ItemsSource = m.Agenda;
        TxtAgendaMeta.Text = "今天 " + m.Agenda.Count + " 项";
        TxtAgendaEmpty.Visibility = m.Agenda.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgendaItems.Visibility = m.Agenda.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        var files = m.RecentResources.Take(3).ToList();
        string keepRes = (ResourceItems.SelectedItem as ResourceItem)?.Id ?? _resourceId;
        ResourceItems.ItemsSource = files;
        _resourceId = files.FirstOrDefault(x => string.Equals(x.Id, keepRes, StringComparison.Ordinal))?.Id ?? "";
        if (_resourceId.Length > 0)
            ResourceItems.SelectedItem = files.FirstOrDefault(x => string.Equals(x.Id, _resourceId, StringComparison.Ordinal));
        TxtResourceMeta.Text = "本机 " + m.ResourceCount + " 份";
        TxtResourceEmpty.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResourceItems.Visibility = files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        TxtGradeTargetDetail.Text = "";
        ApplyGradesCard(m.GradeCard);
        ApplyClassroomChrome(m);
        ApplyNoteColors(m);
        ApplyModules(m.Modules);
        SetColumnCount(m.ColumnCount, m.CardOrder);
        ApplyColumns(m.Columns ?? new WorkbenchColumns());
    }

    /// <summary>成绩速览卡是否拿到了数据源（null = 没加载 → 整卡不占位；空对象 = 显示空态）。</summary>
    private bool _gradeCardPresent;

    /// <summary>
    /// 填成绩速览卡（图 01）。★ 只负责把 MainWindow 算好的 <see cref="WorkspaceCards.GradeCardInfo"/> 写进控件；
    /// 不在这里读成绩册 / 算统计，口径全在 <c>WorkspaceCards.GradeCard</c> 一处。
    /// </summary>
    private void ApplyGradesCard(WorkspaceCards.GradeCardInfo? info)
    {
        _gradeCardPresent = info != null;
        bool has = info != null && info.HasData;
        GradeBody.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        TxtGradeEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        // v1.2 班级 chips：任教多班才出现，点谁看谁（ActionRequested → MainWindow 记住并刷新）
        GradeClassChips.Items.Clear();
        if (has && info!.AvailableClasses != null && info.AvailableClasses.Count > 1)
        {
            var accent = TryFindResource("TitleBarAccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.SteelBlue;
            var soft = TryFindResource("PrimarySoftBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.AliceBlue;
            var muted = TryFindResource("MutedBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
            foreach (var c in info.AvailableClasses)
            {
                bool on = string.Equals(c, info.SelectedClass, StringComparison.Ordinal);
                var b = new System.Windows.Controls.Button
                {
                    Content = c,
                    Margin = new System.Windows.Thickness(0, 0, 6, 4),
                    Padding = new System.Windows.Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Tag = c,
                    Background = on ? soft : System.Windows.Media.Brushes.Transparent,
                    Foreground = on ? accent : muted,
                    BorderBrush = on ? accent : muted,
                    BorderThickness = new System.Windows.Thickness(1)
                };
                b.Click += GradeChip_Click;
                b.ToolTip = $"看「{c}」的成绩速览";
                GradeClassChips.Items.Add(b);
            }
            GradeClassChips.Visibility = Visibility.Visible;
        }
        else GradeClassChips.Visibility = Visibility.Collapsed;
        if (!has) return;

        TxtGradeHead.Text = info!.HeadTitle;
        TxtGradeSub.Text = info.SubLine;
        TxtGradeMean.Text = info.Mean;
        TxtGradeTop60.Text = info.Top60;
        TxtGradeCrit.Text = info.Critical;
        TxtGradeCritSub.Text = info.CriticalSub;
        TxtGradeCritSub.Visibility = string.IsNullOrWhiteSpace(info.CriticalSub) ? Visibility.Collapsed : Visibility.Visible;
        TxtGradeTarget.Text = info.TargetSummary;
        TxtGradeTargetDetail.Text = info.TargetDetail;
        TxtGradeTargetDetail.ToolTip = string.IsNullOrWhiteSpace(info.TargetDetail) ? null : info.TargetDetail;
        GradeBadges.ItemsSource = info.Badges;
    }

    /// <summary>点班级 chips：通知 MainWindow 记住这个班并刷新整卡。</summary>
    private void GradeChip_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string cls && cls.Length > 0)
            ActionRequested?.Invoke(this, "gradecardclass|" + cls);
    }

    /// <summary>空态那行「还没有成绩记录 · 录入第一次考试 ›」：点一下直接打开成绩中心。</summary>
    private void GradeEmpty_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ActionRequested?.Invoke(this, "grades");

    /// <summary>
    /// 长内容是否换行：开 → 行文字铺开、不省略；关 → 一行摘要 + 省略号（悬停仍能看全文）。
    /// <para>★ 两个属性一起改：只关省略号不换行，最后一行会被裁成半行且没有「…」提示。</para>
    /// </summary>
    private void ApplyRowWrap(bool wrap)
    {
        RowTextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        RowTextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
    }

    /// <summary>
    /// r269：贴桌面展示态整行收起快捷动作（发布内容 / 消息台账 / 周课程表 / 设置模块 / 检查更新）。
    /// <para>★ 那一态窗口是<b>点击穿透</b>的，按钮本来就点不到，留着只白占约 40 DIP；
    /// 收掉之后卡片区在 1080p@150% 上能多出一成高度。浮起编辑（Ctrl+Alt+E）一律还原 ——
    /// 发布、台账这些动作都在那一态做。</para>
    /// </summary>
    public void ShowQuickActions(bool show)
    {
        if (QuickActionsBar == null) return;
        QuickActionsBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 教室机与教师机共用一套卡片和拖动布局，只把「谁的工作台」这层文案 / 动作换掉。
    /// ★ 两套文案都要显式写：同一个控件在切账号时会从教室模式切回教师模式。
    /// </summary>
    private void ApplyClassroomChrome(WorkbenchModel m)
    {
        ClassroomMode = m.ClassroomMode;
        ApplyRowWrap(m.AutoWrap);
        ApplyWorkbenchDisplay(m.ClassroomMode, m.CardTextStyle);
        ApplyCardStyles(m.CardStyles, m.CardTextStyle);
        // 教室机行允许换行，后排看到完整内容；教师机仍是一行摘要 + 悬停
        HomeworkItems.ItemTemplate = m.ClassroomMode ? (DataTemplate)Resources["ClassroomRowTemplate"] : (DataTemplate)Resources["ClassBoardRowTemplate"];
        MissingItems.ItemTemplate = m.ClassroomMode ? (DataTemplate)Resources["ClassroomRowTemplate"] : (DataTemplate)Resources["ClassBoardRowTemplate"];
        DutyItems.ItemTemplate = m.ClassroomMode ? (DataTemplate)Resources["ClassroomRowTemplate"] : (DataTemplate)Resources["ClassBoardRowTemplate"];
        // 通知公告也走「带 Text / Tip 的行」：一行里写着「置顶 · 标题：内容摘要 · 日期」，
        // 不再只有标题（只有标题时便签的正文色永远没机会出现）
        NoticeItems.ItemTemplate = m.ClassroomMode ? (DataTemplate)Resources["ClassroomRowTemplate"] : (DataTemplate)Resources["ClassBoardRowTemplate"];
        // 自定义便签与通知同口径：大屏允许换行（后排看全），教师机一行摘要 + 悬停看全文
        CustomNoteItems.ItemTemplate = m.ClassroomMode ? (DataTemplate)Resources["ClassroomRowTemplate"] : (DataTemplate)Resources["ClassBoardRowTemplate"];
        // 大屏上「本班今日课程」+ 数量 + 切换按钮挤不进一行：数量已经写在卡片底部，这里让位
        TxtLessonMeta.Visibility = m.ClassroomMode ? Visibility.Collapsed : Visibility.Visible;
        if (m.ClassroomMode)
        {
            TxtCardClassesTitle.Text = "本班作业公示 / 缺交名单";
            TxtCardScheduleTitle.Text = "本班今日课程";
            BtnLessonScope.Visibility = Visibility.Visible;
            TxtClassesEmpty.Text = "本班还没有作业公示或缺交名单。";
            TxtHomeworkEmpty.Text = "本班今天还没有作业公示。";
            TxtMissingEmpty.Text = "本班今天没有缺交记录。";
            BtnClassSnapshot.Visibility = Visibility.Collapsed;
            BtnClassManage.Visibility = Visibility.Collapsed;
            BtnPublishAction.Visibility = Visibility.Collapsed;
            // 作业公示 / 缺交名单：教室机就是板书唯一写者，两张卡各给一个编辑入口
            BtnHomeworkEdit.Visibility = Visibility.Visible;
            BtnMissingEdit.Visibility = Visibility.Visible;
            BtnDutyAction.Content = "编辑值日 ›";
            BtnDutyAction.Tag = "dutylocal";
            BtnDutyAction.ToolTip = "打开本机值日便签编辑窗，改的就是本班今天的安排";
            QuickItems.ItemsSource = m.QuickLaunch ?? new List<QuickLaunchItem>();
            QuickBar.Visibility = (m.Modules?.TryGetValue(WorkspaceModuleKeys.QuickLaunch, out bool qlOn) == true && qlOn)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            TxtCardClassesTitle.Text = "我的任教班";
            TxtCardScheduleTitle.Text = "今日我的课";
            BtnLessonScope.Visibility = Visibility.Collapsed;
            TxtClassesEmpty.Text = "还没有任教班级，在「信息管理 → 任教班级」里加。";
            TxtHomeworkEmpty.Text = "本班今天还没有作业公示。";
            TxtMissingEmpty.Text = "本班今天没有缺交记录。";
            BtnClassSnapshot.Visibility = Visibility.Visible;
            BtnClassManage.Visibility = Visibility.Visible;
            BtnPublishAction.Visibility = Visibility.Visible;
            // 两张教室机专用卡在教师机上是隐藏的，编辑按钮跟着收起来
            BtnHomeworkEdit.Visibility = Visibility.Collapsed;
            BtnMissingEdit.Visibility = Visibility.Collapsed;
            BtnDutyAction.Content = "安排值日 ›";
            BtnDutyAction.Tag = "duty";
            BtnDutyAction.ToolTip = "直接打开发布值日安排的窗口，发给上面选中的班（没选就发班主任班）";
            QuickBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>当前生效的「卡片正文」磅值（诊断 / 预览用）。</summary>
    internal double DiagBodyFontSize => (double)Resources["WbRowSize"];

    internal double DiagLinkFontSize => (double)Resources["WbLinkSize"];
    internal double DiagActionFontSize => (double)Resources["WbActionFontSize"];
    internal double DiagActionPadTop => ((Thickness)Resources["WbActionPadding"]).Top;

    /// <summary>某张卡自己覆盖的正文磅值（没覆盖返回 0）。</summary>
    internal double DiagCardFontSize(string key)
        => _cards.TryGetValue(key, out var card) && card.Resources.Contains("WbRowSize")
            ? (double)card.Resources["WbRowSize"] : 0;

    /// <summary>某张卡当前解析到的背景色（用于验「底色」是否真的落到卡上）。</summary>
    internal string DiagCardBackground(string key)
        => _cards.TryGetValue(key, out var card) && card.Background is System.Windows.Media.SolidColorBrush b
            ? b.Color.ToString() : "";

    /// <summary>
    /// 工作台文字 / 尺寸：按「卡片正文」磅值换算倍率，卡片标题、行距跟着放大。
    /// <para>★ 按钮只按<b>一半</b>的幅度放大并封顶：正文 42 号时按钮若也跟到 40 号，
    /// 一屏全是按钮、内容反而被挤掉，后排看到的是按钮不是作业。</para>
    /// <para>★ 教师机也走这里（默认 12.5 号 = 倍率 1），切账号不会把大屏尺寸带到教师工作台。</para>
    /// </summary>
    private void ApplyWorkbenchDisplay(bool classroom, WorkbenchTextStyle? style)
    {
        // 基准 = 教师工作台正文 12.5 号；教室机默认 20 号就是 1.6 倍
        // ★ r231：下限原来写死 10 号，教师机（默认 12.5）怎么调都停在第 10 号 ——
        //   「卡片格式」里滑杆能拖到 5、这里又被夹回 10，看起来就是「教师机调不小、教室机行」。
        //   教室机之所以看着正常，是因为逐卡覆盖抄的是 ApplyCardStyles 那条路（那边一直夹 MinSize）。
        const double baseBody = 12.5;
        double body = Math.Clamp(style?.ResolveSize(classroom ? 20 : baseBody)
                                 ?? (classroom ? 20 : baseBody), WorkbenchTextStyle.MinSize, 96);
        double k = body / baseBody;
        // 按钮：放大时半速、封顶（WbLinkSize ≤ 18、WbActionFontSize ≤ 20）；
        // r231 缩小时按原比例一起缩 —— 半速只对「放大」有意义，若缩小也半速，
        // 正文 5 号时按钮还是 8.4 号，按钮反而比内容抢眼。
        double kb = k < 1 ? k : 1 + (k - 1) * 0.5;
        // 内边距：跟着放大，但倍率封顶 2.4 —— 96 号字配 107 像素的内边距，一张卡只能放一行
        double kp = Math.Min(k, 2.4);

        Resources["WbTitleSize"] = Math.Min(12 * k, body * 0.95);
        Resources["WbMetaSize"] = Math.Min(12 * k, body * 0.95);
        Resources["WbLinkSize"] = Math.Min(12 * kb, 18);
        Resources["WbActionFontSize"] = Math.Min(13 * kb, 20);
        Resources["WbRowSize"] = body;
        Resources["WbBodySize"] = Math.Min(13 * k, body * 1.1);
        Resources["WbStrongSize"] = Math.Min(14 * k, body * 1.2);
        // r231：小字的下限从 9 降到 6 —— 正文真调到 5 号时，提示字号别再比正文还大
        Resources["WbSmallSize"] = Math.Max(6, Math.Min(11 * k, body * 0.85));
        Resources["WbHintSize"] = Math.Max(6, Math.Min(11.5 * k, body * 0.9));
        Resources["WbTodoSize"] = Math.Min(20 * k, body * 1.8);
        Resources["WbCountdownNameSize"] = Math.Min(17 * k, body * 1.4);
        // 天数再大也得给左边的事件名留位置：封顶 72 号，否则右列只剩一个数字
        Resources["WbCountdownNumberSize"] = Math.Min(38 * k, 72);
        Resources["WbCountdownUnitSize"] = Math.Min(13 * k, body * 1.1);
        // r269：「距离 …」「第 N 周 · 星期几」比其它提示再小一档（0.75× 正文，原来 0.9×）——
        //   倒计时卡经常只占半列，这一行放不下就折成两行，把事件名挤下去。
        Resources["WbCountdownWhenSize"] = Math.Max(6, Math.Min(9.5 * k, body * 0.75));

        Resources["WbCardPadding"] = new Thickness(14 * kp, 11 * kp, 14 * kp, 11 * kp);
        Resources["WbCardPaddingSchedule"] = new Thickness(14 * kp, 12 * kp, 14 * kp, 12 * kp);
        // 教室机按钮压到「半速 + 封顶」：字号 17–19、内边距 15×9 左右，比正文小一圈
        Resources["WbLinkPadding"] = classroom
            ? new Thickness(Math.Min(4 * kb, 6), Math.Min(2 * kb, 3), Math.Min(4 * kb, 6), Math.Min(2 * kb, 3))
            : new Thickness(4, 0, 4, 0);
        Resources["WbActionPadding"] = classroom
            ? new Thickness(12 * kb, Math.Min(8 * kb, 10), 12 * kb, Math.Min(8 * kb, 10))
            : new Thickness(12, 8, 12, 8);
        Resources["WbQuickPadding"] = classroom
            ? new Thickness(Math.Min(12 * kb, 15), Math.Min(5 * kb, 7), Math.Min(12 * kb, 15), Math.Min(5 * kb, 7))
            : new Thickness(12, 5, 12, 5);
        Resources["WbRowMargin"] = new Thickness(0, 0, 0, 5 * kp);
        Resources["WbLessonPadding"] = new Thickness(9 * kp, 8 * kp, 9 * kp, 8 * kp);
        Resources["WbLessonMargin"] = new Thickness(0, 0, 0, 7 * kp);

        // 正文颜色 / 粗细：教师机现在也能设（默认跟随主题，不改现有外观）
        System.Windows.Media.Brush brush = TryBrush("BodyBrush", System.Windows.Media.Brushes.Black);
        System.Windows.Media.Brush strongBrush = TryBrush("InkBrush", System.Windows.Media.Brushes.Black);
        if (!string.IsNullOrWhiteSpace(style?.Color) && TryColor(style!.Color, out var custom))
        {
            brush = custom;
            strongBrush = custom;
        }
        Resources["WbContentBrush"] = brush;
        Resources["WbStrongBrush"] = strongBrush;
        Resources["WbContentWeight"] = style?.Bold == true ? FontWeights.Bold : FontWeights.Normal;
    }

    /// <summary>
    /// 逐张卡片的覆盖：把字号 / 颜色写进这张卡自己的 <c>Resources</c>，
    /// 卡里的 DynamicResource 会就近解析到它，别的卡完全不受影响。
    /// <para>★ 每次渲染先清干净再写：卡片从「自定义」改回「跟随默认」时，
    /// 残留的局部资源会让它继续显示旧字号，怎么改都没反应。</para>
    /// </summary>
    private void ApplyCardStyles(Dictionary<string, WorkbenchCardStyle>? styles, WorkbenchTextStyle? global = null)
    {
        foreach (var kv in _cards)
        {
            var card = kv.Value;
            foreach (string key in CardFontKeys) card.Resources.Remove(key);
            foreach (string key in CardBrushKeys) card.Resources.Remove(key);
            card.Resources.Remove("WbContentWeight");
            card.Resources.Remove("WarnTextBrush");
            card.Resources.Remove("WarnSubTextBrush");
            card.Resources.Remove("DangerBrush");

            // 底色优先级：这张卡自己设的 > 「全部卡片（默认）」设的 > 倒计时琥珀底 > 主题
            // r230：原来只有单卡能设底色，改一次要逐张点；现在默认也能设，单卡仍可覆盖。
            WorkbenchCardStyle? s = null;
            styles?.TryGetValue(kv.Key, out s);

            string wantBg = s != null && !string.IsNullOrWhiteSpace(s.Background)
                ? s.Background
                : global?.Background ?? "";

            if (!string.IsNullOrWhiteSpace(wantBg) && TryColor(wantBg, out var bgBrush))
                card.Background = bgBrush;
            else if (kv.Key == WorkspaceModuleKeys.Countdown)
                card.SetResourceReference(Border.BackgroundProperty, "WarnSoftBrush");
            else
                card.ClearValue(Border.BackgroundProperty);

            if (s == null) continue;

            double size = s.Size > 0 ? Math.Clamp(s.Size, WorkbenchTextStyle.MinSize, 96) : 0;
            if (size > 0)
            {
                card.Resources["WbRowSize"] = size;
                card.Resources["WbBodySize"] = Math.Min(size * 1.05, size + 3);
                card.Resources["WbStrongSize"] = Math.Min(size * 1.12, size + 5);
                // r231：小字下限从 9/8/10 统一降到 6/6/7，否则正文调到 5 号时提示和按钮反而更大
                card.Resources["WbTitleSize"] = Math.Max(6, size * 0.95);
                card.Resources["WbMetaSize"] = Math.Max(6, size * 0.95);
                card.Resources["WbSmallSize"] = Math.Max(6, size * 0.85);
                card.Resources["WbHintSize"] = Math.Max(6, size * 0.9);
                // 卡内文字链同样只到 18 号：一张卡里按钮比正文更抢眼，就本末倒置了
                card.Resources["WbLinkSize"] = Math.Min(Math.Max(7, size * 0.9), 18);
                // r269：倒计时卡的两个大字跟着卡片字号走（与全局 ApplyWorkbenchDisplay 同一套比例）。
                //   以前这三个键不在 CardFontKeys 里，逐卡拖字号只有「距离 / 第 N 周」在动，
                //   事件名 17 和天数 38 原地不动 —— 看起来就是「这张卡调不了字号」。
                card.Resources["WbCountdownNameSize"] = Math.Min(size * 1.36, size * 1.4);
                card.Resources["WbCountdownNumberSize"] = Math.Min(size * 3.04, 72);
                card.Resources["WbCountdownUnitSize"] = Math.Max(6, Math.Min(size * 1.04, size * 1.1));
                card.Resources["WbTodoSize"] = Math.Min(size * 1.6, size * 1.8);
                card.Resources["WbCountdownWhenSize"] = Math.Max(6, size * 0.75);
            }

            // r269：倒计时卡还能单独设「事件名」「天数」两个字号（0 = 跟卡片）。
            //   放在 size 判断之外：老师经常只想压这两个大字，其它文字一个都不想动。
            if (kv.Key == WorkspaceModuleKeys.Countdown)
            {
                if (s.CountdownNameSize > 0)
                    card.Resources["WbCountdownNameSize"] =
                        Math.Clamp(s.CountdownNameSize, WorkbenchTextStyle.MinSize, 96);
                if (s.CountdownNumberSize > 0)
                    card.Resources["WbCountdownNumberSize"] =
                        Math.Clamp(s.CountdownNumberSize, WorkbenchTextStyle.MinSize, 96);
            }

            if (!string.IsNullOrWhiteSpace(s.Color) && TryColor(s.Color, out var ink))
            {
                card.Resources["WbContentBrush"] = ink;
                card.Resources["WbStrongBrush"] = ink;
                card.Resources["BodyBrush"] = ink;
                card.Resources["InkBrush"] = ink;
                card.Resources["MutedBrush"] = ink;
                card.Resources["HintBrush"] = ink;
                if (kv.Key == WorkspaceModuleKeys.Countdown)
                {
                    card.Resources["WarnTextBrush"] = ink;
                    card.Resources["WarnSubTextBrush"] = ink;
                    card.Resources["DangerBrush"] = ink;
                }
            }

            card.Resources["WbContentWeight"] = s.Bold ? FontWeights.Bold : FontWeights.Normal;

        }
    }

    /// <summary>
    /// 「跟随便签」：把这张卡各行原本便签的颜色套到对应行上。
    /// <para>★ 便签没设颜色（空串）就沿用主题色 —— 和便签自己的「跟随主题」规则一致，
    /// 不会出现一堆默认黑字硬塞进彩色卡里。多行卡取第一条便签的颜色作卡头标题色。</para>
    /// </summary>
    private void ApplyNoteColors(WorkbenchModel m)
    {
        var rowTpl = (DataTemplate)Resources[m.ClassroomMode ? "ClassroomRowTemplate" : "ClassBoardRowTemplate"];
        var noteTpl = (DataTemplate)Resources["WorkbenchNoteRowTemplate"];

        // 通知公告现在也是 ClassBoardLine（标题 + 内容摘要 + 日期），和其它三张卡走完全一样的口径：
        //   ① 有分段（Head/Sep/Tail）→ 科目/岗位/标题用标题色，内容/人员用正文色；
        //   ② 没分段 → 整行一个颜色（正文色，空则标题色）。
        ApplyOne(WorkspaceModuleKeys.Notice, NoticeItems, rowTpl);
        ApplyOne(WorkspaceModuleKeys.CustomNotes, CustomNoteItems, rowTpl);
        ApplyOne(WorkspaceModuleKeys.ClassroomHomework, HomeworkItems, rowTpl);
        ApplyOne(WorkspaceModuleKeys.ClassroomMissing, MissingItems, rowTpl);
        ApplyOne(WorkspaceModuleKeys.Duty, DutyItems, rowTpl);

        void ApplyOne(string key, System.Windows.Controls.ItemsControl host, DataTemplate defaultTpl)
        {
            bool inherit = m.CardStyles != null
                && m.CardStyles.TryGetValue(key, out var st)
                && string.Equals(st.ColorMode, "note", StringComparison.OrdinalIgnoreCase);
            if (!inherit)
            {
                host.ItemTemplate = defaultTpl;
                return;
            }

            var wrapped = new List<WbStyledLine>();
            foreach (var row in host.ItemsSource ?? Array.Empty<object>())
            {
                string text = "", tip = "", cls = "", color = "";
                string head = "", sep = "", tail = "", headColor = "", tailColor = "";
                if (row is WorkspaceCards.ClassBoardLine line)
                {
                    text = line.Text; tip = line.Tip; cls = line.ClassKey;
                    color = string.IsNullOrWhiteSpace(line.BodyColor) ? line.TitleColor : line.BodyColor;
                    if (line.HasSplit)
                    {
                        head = line.Head; sep = line.Sep; tail = line.Tail;
                        headColor = line.TitleColor; tailColor = line.BodyColor;
                        text = "";      // 分段了就别把整行再写一遍
                    }
                }
                else
                {
                    // 兼容：还有卡把纯字符串塞进来（管理员工具卡就是这么做的）
                    text = row?.ToString() ?? "";
                }

                wrapped.Add(new WbStyledLine
                {
                    Text = text, Head = head, Sep = sep, Tail = tail,
                    Tip = tip, ClassKey = cls,
                    Foreground = NoteBrush(color, "WbContentBrush"),
                    HeadForeground = NoteBrush(headColor, "WbContentBrush"),
                    TailForeground = NoteBrush(tailColor, "WbContentBrush")
                });
            }
            host.ItemTemplate = noteTpl;
            host.ItemsSource = wrapped;

            // ★ 只让「行」跟随便签，卡头标题不参与：这几张卡的标题一律跟随主题（MutedBrush）。
            //   以前这里会把 MutedBrush 改成第一条便签的标题色，于是整张卡的标题跟着便签变色 ——
            //   标题是卡片的身份标签（「作业公示」「今天值日」），它变来变去反而让人认不出是哪张卡。
            //   注意：这里不能「清空」MutedBrush，只能不管它 —— ApplyCardStyles 每次渲染开头会先把
            //   卡内的 MutedBrush 移除，这里再写一个 theme 色反而会把「单卡文字颜色」盖掉。
        }
    }

    /// <summary>#RRGGBB → 画刷；空串 / 坏颜色 → 主题画刷（绝不把字画成透明）。</summary>
    static System.Windows.Media.Brush NoteBrush(string? hex, string themeKey)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
                return new System.Windows.Media.SolidColorBrush(c);
            }
            catch { /* 坏颜色串退回主题色 */ }
        }
        return System.Windows.Application.Current?.TryFindResource(themeKey) as System.Windows.Media.Brush
               ?? System.Windows.Media.Brushes.Black;
    }

    /// <summary>卡片局部要覆盖的动态资源键（字号 8 个 + 文字色 6 个）。</summary>
    private static readonly string[] CardFontKeys =
    {
        "WbRowSize", "WbBodySize", "WbStrongSize", "WbTitleSize",
        "WbMetaSize", "WbSmallSize", "WbHintSize", "WbLinkSize",
        // r269：倒计时卡的两个大字 + 「天」单位 + 待办大数字，以前不在这张清单里，
        //   逐卡拖字号只把「距离 / 第 N 周」压小，事件名（17）和天数（38）纹丝不动 ——
        //   老师看起来就是「这张卡的字号调不了」。
        "WbCountdownNameSize", "WbCountdownNumberSize", "WbCountdownUnitSize", "WbTodoSize",
        // r269：「距离 …」「第 N 周」两行小字也单列一档（比其它提示小），必须一起清、一起接
        "WbCountdownWhenSize"
    };

    private static readonly string[] CardBrushKeys =
    {
        "WbContentBrush", "WbStrongBrush", "BodyBrush", "InkBrush", "MutedBrush", "HintBrush"
    };

    /// <summary>把 #RRGGBB 解析成画刷；坏串返回 false（不能因为存了个坏颜色就让字看不见）。</summary>
    private static bool TryColor(string? hex, out System.Windows.Media.Brush brush)
    {
        brush = System.Windows.Media.Brushes.Black;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            brush = new System.Windows.Media.SolidColorBrush(c);
            return true;
        }
        catch { return false; }
    }

    private void QuickLaunch_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not QuickLaunchItem item || string.IsNullOrWhiteSpace(item.Path)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = item.Path,
                UseShellExecute = true,
                WorkingDirectory = item.IsFolder ? item.Path : System.IO.Path.GetDirectoryName(item.Path) ?? ""
            });
        }
        catch (Exception ex) { ActionRequested?.Invoke(this, "status|快捷方式打不开：" + ex.Message); }
    }

    /// <summary>
    /// 任教班的行。★ 异步读完教室机快照后由 MainWindow 回填（读共享盘不能在 UI 线程做），
    /// 也用于首屏渲染缓存里的旧数据。
    /// </summary>
    public void SetClassWork(List<WorkspaceCards.ClassBoardLine>? rows, string? meta = null, string? note = null)
    {
        var list = (rows ?? new List<WorkspaceCards.ClassBoardLine>()).ToList();
        // 刷新会重绑 ItemsSource，选中项要自己保住 —— 否则每次刷新都跳回第一个班，
        // 老师刚选中某个班想看现场，一刷新指针就跑了
        string keep = (ClassWorkList.SelectedItem as WorkspaceCards.ClassBoardLine)?.ClassKey ?? _fallbackClassKey;

        ClassWorkList.ItemsSource = list;
        ClassWorkList.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        TxtClassesEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (meta != null) TxtClassesMeta.Text = meta;
        if (note != null)
        {
            TxtClassesNote.Text = note;
            TxtClassesNote.Visibility = string.IsNullOrWhiteSpace(note) ? Visibility.Collapsed : Visibility.Visible;
        }

        var hit = list.FirstOrDefault(x => x.HasClass && string.Equals(x.ClassKey, keep, StringComparison.Ordinal))
                  ?? list.FirstOrDefault(x => x.HasClass);
        _fallbackClassKey = hit?.ClassKey ?? "";
        ClassWorkList.SelectedItem = hit;
    }

    /// <summary>教室机两张独立卡（作业公示 / 缺交名单）的通用绑定：空列表时只留一句说明。</summary>
    private static void SetClassroomList(System.Windows.Controls.ListBox list, TextBlock empty, TextBlock meta,
        List<WorkspaceCards.ClassBoardLine>? rows, string? metaText, string emptyText)
    {
        var data = rows ?? new List<WorkspaceCards.ClassBoardLine>();
        list.ItemsSource = data;
        list.Visibility = data.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        empty.Text = emptyText;
        empty.Visibility = data.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (metaText != null) meta.Text = metaText;
    }

    /// <summary>今日值日的行。刷新时保住选中项：老师刚选中一个班准备安排值日，一刷新指针不能跑。</summary>
    public void SetDuty(List<WorkspaceCards.ClassBoardLine>? rows, string? meta = null)
    {
        var list = rows ?? new List<WorkspaceCards.ClassBoardLine>();
        string keep = (DutyItems.SelectedItem as WorkspaceCards.ClassBoardLine)?.ClassKey ?? _dutyClassKey;

        DutyItems.ItemsSource = list;
        DutyItems.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        TxtDutyEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (meta != null) TxtDutyMeta.Text = meta;

        var hit = list.FirstOrDefault(x => x.HasClass && string.Equals(x.ClassKey, keep, StringComparison.Ordinal))
                  ?? list.FirstOrDefault(x => x.HasClass);
        _dutyClassKey = hit?.ClassKey ?? "";
        DutyItems.SelectedItem = hit;
    }

    private string _fallbackClassKey = "";
    private string _dutyClassKey = "";

    private void DutyItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 「跟随便签」会把行包成 WbStyledLine，选择行为不能因此失效
        if (DutyItems.SelectedItem is WbStyledLine styled && styled.HasClass)
            _dutyClassKey = styled.ClassKey;
        else if (DutyItems.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass)
            _dutyClassKey = row.ClassKey;
    }

    /// <summary>按模块开关切每张卡。★ 表驱动：新增卡片只要加进 <see cref="Supported"/> 和这张表。</summary>
    private void ApplyModules(IReadOnlyDictionary<string, bool> modules)
    {
        var map = new Dictionary<string, UIElement>(StringComparer.Ordinal)
        {
            [WorkspaceModuleKeys.Schedule] = CardSchedule,
            [WorkspaceModuleKeys.Todo] = CardTodo,
            [WorkspaceModuleKeys.Classes] = CardClasses,
            [WorkspaceModuleKeys.ClassroomHomework] = CardHomework,
            [WorkspaceModuleKeys.ClassroomMissing] = CardMissing,
            [WorkspaceModuleKeys.Countdown] = CardCountdown,
            [WorkspaceModuleKeys.Duty] = CardDuty,
            [WorkspaceModuleKeys.Notice] = CardNotice,
            [WorkspaceModuleKeys.CustomNotes] = CardCustomNotes,
            [WorkspaceModuleKeys.Grades] = CardGrades,
            [WorkspaceModuleKeys.Ledger] = CardLedger,
            [WorkspaceModuleKeys.Agenda] = CardAgenda,
            [WorkspaceModuleKeys.Resources] = CardResources,
            [WorkspaceModuleKeys.Admin] = CardAdmin
        };

        foreach (var kv in map)
        {
            bool on = modules != null && modules.TryGetValue(kv.Key, out bool v) && v;
            // 倒计时开关开着但没有未过期的事件时也不占位：空横幅比没有横幅更让人困惑
            if (on && kv.Key == WorkspaceModuleKeys.Countdown) on = _hasCountdown;
            // 管理员卡：开关开着但没算出行（非管理员账号）也不显示
            if (on && kv.Key == WorkspaceModuleKeys.Admin) on = AdminItems.Items.Count > 0;
            // 自定义便签卡同理：一张便签都没建过就别占一列（开关是给「以后会建」的老师留的）
            if (on && kv.Key == WorkspaceModuleKeys.CustomNotes) on = CustomNoteItems.Items.Count > 0;
            // 成绩速览：教师机专属（教室机不出现）；没拿到成绩册（null）时整卡不占位，
            // 拿到了但还没导入成绩 → 留在卡里显示空态「还没有成绩记录 · 录入第一次考试 ›」
            if (on && kv.Key == WorkspaceModuleKeys.Grades) on = !ClassroomMode && _gradeCardPresent;
            kv.Value.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        // 列里有没有可见卡片，决定这一列还占不占宽度 —— 卡片可以拖来拖去，
        // 所以每列摆着哪些卡只能现算，不能再按模块键硬编码。
        UpdateColumnFlags();
    }

    /// <summary>
    /// 按列的「有没有卡可见」重算列宽与两条分隔条。
    /// <para>★ 拖过卡片之后，某列可能整列都是关掉的卡，也可能本来空的列被拖进了一张 —— 必须现算。</para>
    /// </summary>
    private void UpdateColumnFlags()
    {
        static bool AnyOn(Panel p) => p.Children.OfType<Border>().Any(b => b.Visibility == Visibility.Visible);
        for (int i = 0; i < _panels.Length; i++)
            _colOn[i] = i < _columnCount && AnyOn(_panels[i]);

        // 只有相邻两列都在、并且这一对都在当前列数内，中间的拖动条才有意义
        for (int i = 0; i < _splitters.Length; i++)
            _splitters[i].Visibility = i + 1 < _columnCount && _colOn[i] && _colOn[i + 1]
                ? Visibility.Visible : Visibility.Collapsed;
        ApplyColumns(_columns);
    }

    private bool _hasCountdown;
    private readonly bool[] _colOn = { true, true, true, true };

    // ---------------- 卡片拖动换位置 ----------------
    // 为什么用 OLE 拖放（DragDrop.DoDragDrop）而不是自己跟鼠标画影子：
    // 拖到别的列、跨过 ScrollViewer 边界时仍然能得到 DragOver / Drop，
    // 松手前还能用系统光标表示「这里能放」。插入位置的提示用 Adorner 画一条线，
    // 不插占位控件 —— 插占位会让整列卡片在拖动过程中来回跳。

    /// <summary>模块键 → 卡片。★ 卡片能在各列之间搬家，所在地只能现查，不能按模块键写死。</summary>
    private readonly Dictionary<string, Border> _cards = new(StringComparer.Ordinal);
    private readonly Dictionary<Border, string> _keyOf = new();

    /// <summary>四个列面板与三条分隔条（第 4 列默认隐藏，列数 = 4 才出现）。</summary>
    private Panel[] _panels = System.Array.Empty<Panel>();
    private GridSplitter[] _splitters = System.Array.Empty<GridSplitter>();

    /// <summary>当前列数；0 = 还没按设置铺过列。</summary>
    private int _columnCount;

    /// <summary>
    /// 窗口窄到装不下「锁定宽度之和」时临时为 true：锁定列降级成比例，免得 Pixel 列把内容顶出去。
    /// <para>纯显示层降级，不动 <see cref="WorkbenchColumns.Bases"/>、不写盘，宽度回来就自动恢复。</para>
    /// </summary>
    private bool _squeezeBases;

    /// <summary>
    /// r250：贴桌面折叠外壳时临时把「锁定宽度」列也按比例铺满。
    /// <para>★ 为什么需要：<see cref="_squeezeBases"/> 只处理"窗口太窄装不下锁定宽度"，
    /// 没有对称的"窗口变宽"分支 —— 折叠侧栏多出 104px 时，Pixel 列不会吸收，右侧会留一条空白。
    /// 这里同样只降级显示层、不动 <see cref="WorkbenchColumns.Bases"/>、不写盘，退出折叠即恢复。</para>
    /// </summary>
    private bool _relaxBases;

    /// <summary>r250：折叠 / 还原外壳时由主窗调用，强制按比例铺满或恢复用户锁定的列宽。</summary>
    internal void SetRelaxBases(bool on)
    {
        if (_relaxBases == on) return;
        _relaxBases = on;
        if (_columnCount > 0) ApplyColumns(_columns);
    }

    private void InitCards()
    {
        _panels = new Panel[] { ColAPanel, ColBPanel, ColCPanel, ColDPanel };
        _splitters = new GridSplitter[] { SplitterA, SplitterC, SplitterD };

        void Add(string key, Border card)
        {
            _cards[key] = card;
            _keyOf[card] = key;
        }

        Add(WorkspaceModuleKeys.Todo, CardTodo);
        Add(WorkspaceModuleKeys.Notice, CardNotice);
        Add(WorkspaceModuleKeys.CustomNotes, CardCustomNotes);
        Add(WorkspaceModuleKeys.Grades, CardGrades);
        Add(WorkspaceModuleKeys.Ledger, CardLedger);
        Add(WorkspaceModuleKeys.Admin, CardAdmin);
        Add(WorkspaceModuleKeys.Classes, CardClasses);
        Add(WorkspaceModuleKeys.ClassroomHomework, CardHomework);
        Add(WorkspaceModuleKeys.ClassroomMissing, CardMissing);
        Add(WorkspaceModuleKeys.Duty, CardDuty);
        Add(WorkspaceModuleKeys.Agenda, CardAgenda);
        Add(WorkspaceModuleKeys.Resources, CardResources);
        Add(WorkspaceModuleKeys.Countdown, CardCountdown);
        Add(WorkspaceModuleKeys.Schedule, CardSchedule);

        foreach (var card in _keyOf.Keys)
        {
            card.AllowDrop = true;
            card.MouseLeftButtonDown += Card_MouseLeftButtonDown;
            card.MouseMove += Card_MouseMove;
            card.MouseLeftButtonUp += Card_MouseLeftButtonUp;
            card.LostMouseCapture += Card_LostMouseCapture;
            card.DragOver += Card_DragOver;
            card.Drop += Card_Drop;
            card.DragLeave += (_, _) => HideDropLine();
            AttachCardWidthMenu(card);
        }

        // 窗口被拉窄到装不下锁定宽度时降级成比例（r240），宽度回来自动恢复
        LayoutGrid.SizeChanged += (_, e) => CheckSqueeze(e.NewSize.Width);

        // 列的空白处也能接：拖到某列最后一张卡下面 = 放到这一列末尾
        foreach (var panel in _panels)
        {
            panel.AllowDrop = true;
            panel.DragOver += Panel_DragOver;
            panel.Drop += Panel_Drop;
            panel.DragLeave += (_, _) => HideDropLine();
        }

        NormalizeCardMargins();
    }

    private Border? _dragCard;
    private Point _dragStart;
    private bool _dragging;

    /// <summary>
    /// 这次按下能不能当成「拖卡片」：从按到的那一点往上走到卡片本身，
    /// 中途只要经过按钮 / 列表项 / 输入框 / 滚动条就说明那是它们在用鼠标，不能抢。
    /// <para>★ 比只看 OriginalSource 的类型稳：列表项即使自己没标记 Handled，
    /// 也不该因为「按在班级那一行上」就把整张卡拖走。</para>
    /// </summary>
    private static bool CanStartDrag(DependencyObject? node, Border card)
    {
        while (node != null && !ReferenceEquals(node, card))
        {
            switch (node)
            {
                case System.Windows.Controls.Primitives.ButtonBase:
                case System.Windows.Controls.Primitives.TextBoxBase:
                case System.Windows.Controls.ListBoxItem:
                case System.Windows.Controls.Primitives.ScrollBar:
                case System.Windows.Controls.Primitives.Thumb:
                    return false;
            }
            node = ParentOf(node);
        }
        return ReferenceEquals(node, card);
    }

    /// <summary>视觉树 / 内容元素两种父级都要认：命中的可能是一个 Run，不是 Visual。</summary>
    private static DependencyObject? ParentOf(DependencyObject node)
    {
        if (node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
            return System.Windows.Media.VisualTreeHelper.GetParent(node);
        return node is System.Windows.FrameworkContentElement fce ? fce.Parent : null;
    }

    private void Card_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Border card || !_keyOf.ContainsKey(card)) return;
        if (!CanStartDrag(e.OriginalSource as DependencyObject, card)) return;
        _dragCard = card;
        _dragStart = e.GetPosition(this);
        _dragging = false;
        card.CaptureMouse();
    }

    private void Card_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragCard == null || _dragging) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { EndDrag(); return; }
        var p = e.GetPosition(this);
        // 手抖 7 像素内算点击（点倒计时卡要能进倒计时编辑页），超过才算拖
        if (Math.Abs(p.X - _dragStart.X) < 7 && Math.Abs(p.Y - _dragStart.Y) < 7) return;

        _dragging = true;
        try
        {
            _dragCard.ReleaseMouseCapture();
            DragDrop.DoDragDrop(_dragCard, new DataObject(CardFormat, _keyOf[_dragCard]),
                DragDropEffects.Move);
        }
        catch { /* 拖放失败不影响点击 */ }
        finally
        {
            HideDropLine();
            EndDrag();
        }
    }

    private void Card_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_dragging) EndDrag();
    }

    private void Card_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 失焦 / 别的控件抢走捕获时把状态清掉；拖放中途（_dragging）要留着，DragDrop 还要用它取键
        if (!_dragging) _dragCard = null;
    }

    private void EndDrag()
    {
        if (_dragCard != null && _dragCard.IsMouseCaptured) _dragCard.ReleaseMouseCapture();
        _dragCard = null;
        _dragging = false;
        HideDropLine();
    }

    private void Card_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(CardFormat) || sender is not Border card) return;
        e.Effects = DragDropEffects.Move;
        e.Handled = true;                       // 别让列的空白逻辑再判一次
        bool after = e.GetPosition(card).Y > card.ActualHeight / 2;
        ShowDropLine(card, after);
    }

    private void Card_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(CardFormat) || sender is not Border target) return;
        e.Handled = true;
        e.Effects = DragDropEffects.Move;
        HideDropLine();
        if (!_cards.TryGetValue(e.Data.GetData(CardFormat) as string ?? "", out var src)) return;
        if (ReferenceEquals(src, target)) return;
        if (System.Windows.Media.VisualTreeHelper.GetParent(target) is not Panel panel) return;
        bool after = e.GetPosition(target).Y > target.ActualHeight / 2;
        MoveCard(src, panel, panel.Children.IndexOf(target) + (after ? 1 : 0));
    }

    /// <summary>列的空白处：一律放到这一列最后。</summary>
    private void Panel_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(CardFormat)) return;
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        HideDropLine();
    }

    private void Panel_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(CardFormat) || sender is not Panel panel) return;
        e.Handled = true;
        e.Effects = DragDropEffects.Move;
        HideDropLine();
        if (!_cards.TryGetValue(e.Data.GetData(CardFormat) as string ?? "", out var src)) return;
        int last = panel.Children.Count - 1;
        if (ReferenceEquals(System.Windows.Media.VisualTreeHelper.GetParent(src), panel)
            && panel.Children.IndexOf(src) == last) return;
        MoveCard(src, panel, panel.Children.Count);
    }

    /// <summary>把卡片插到目标列的第 index 位，然后重排边距、记住新摆放。</summary>
    private void MoveCard(Border card, Panel target, int index)
    {
        if (System.Windows.Media.VisualTreeHelper.GetParent(card) is not Panel from) return;
        int old = from.Children.IndexOf(card);
        // 同一列里往后挪：先摘掉自己会让后面的索引整体前移一位
        if (ReferenceEquals(from, target) && old >= 0 && old < index) index--;
        from.Children.Remove(card);
        index = Math.Max(0, Math.Min(index, target.Children.Count));
        target.Children.Insert(index, card);

        NormalizeCardMargins();
        UpdateColumnFlags();
        CardLayoutChanged?.Invoke(this, CurrentLayout());
    }

    /// <summary>卡片之间的间距统一由这里给：拖完换到别的列，最后一张不该还顶着 10 像素空白。</summary>
    private void NormalizeCardMargins()
    {
        foreach (var panel in _panels)
        {
            var cards = panel.Children.OfType<Border>().ToList();
            for (int i = 0; i < cards.Count; i++)
                cards[i].Margin = new Thickness(0, 0, 0, i == cards.Count - 1 ? 0 : 10);
        }
    }

    /// <summary>当前摆放（给设置存档用）。只写认识的卡片、只写可见列，认不出的忽略。</summary>
    private string CurrentLayout()
    {
        static string One(Panel p, IReadOnlyDictionary<Border, string> map)
            => string.Join(",", p.Children.OfType<Border>()
                .Select(b => map.TryGetValue(b, out var k) ? k : "")
                .Where(k => k.Length > 0));
        return string.Join("|", _panels.Take(_columnCount).Select(p => One(p, _keyOf)));
    }

    /// <summary>
    /// 把存档的卡片摆放归一：只留认识的键、重复的丢掉、按当前列数补齐，配置里没提到的卡回到默认列末尾。
    /// <para>★ 纯函数（不碰界面），诊断直接断言；界面拿到结果照着重排。</para>
    /// <para>★ 存档段数多于列数（例如 3 列改 2 列）时，多出来的段<b>接到最后一列</b>，顺序不丢；
    /// 少于列数就补空段，再由默认列补齐。所以老配置绝不会让某张卡凭空消失。</para>
    /// </summary>
    /// <returns>各列的键序列（列内用逗号连好，和存档格式一致），长度 = <paramref name="cols"/>。</returns>
    public static string[] NormalizeLayout(string? layout, IReadOnlyCollection<string>? knownKeys = null,
                                           int cols = 3, bool classroom = false)
    {
        int n = WorkspaceModuleKeys.NormalizeColumnCount(cols, classroom ? 2 : 3);
        var known = new HashSet<string>(knownKeys ?? (IReadOnlyCollection<string>)Supported, StringComparer.Ordinal);
        string raw = string.IsNullOrWhiteSpace(layout) ? DefaultLayoutFor(n, classroom) : layout.Trim();
        var segs = raw.Split('|');
        var res = Enumerable.Range(0, n).Select(_ => new List<string>()).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int c = 0; c < segs.Length; c++)
        {
            // 段数比列数多：全部并进最后一列，保持原来的先后次序
            int target = Math.Min(c, n - 1);
            foreach (var part in segs[c].Split(','))
            {
                string key = part.Trim();
                if (key.Length == 0 || !known.Contains(key) || !seen.Add(key)) continue;
                res[target].Add(key);
            }
        }

        // 缺的卡回它在该模式「三列布局」里的归属列；归属列超出当前列数就放最后一列
        var baseGrid = DefaultLayoutFor(3, classroom).Split('|');
        for (int c = 0; c < baseGrid.Length; c++)
        {
            int target = Math.Min(c, n - 1);
            foreach (var key in baseGrid[c].Split(','))
            {
                string k = key.Trim();
                if (k.Length == 0 || !known.Contains(k) || !seen.Add(k)) continue;
                res[target].Add(k);
            }
        }
        return res.Select(x => string.Join(",", x)).ToArray();
    }

    /// <summary>把一组卡片按顺序平均切成 <paramref name="cols"/> 列（切换列数时用）。</summary>
    private string EvenLayout(IReadOnlyList<Border> flat, int cols)
    {
        int n = WorkspaceModuleKeys.NormalizeColumnCount(cols, 3);
        var parts = Enumerable.Range(0, n).Select(_ => new List<string>()).ToArray();
        int baseCount = flat.Count / n, extra = flat.Count % n, index = 0;
        for (int c = 0; c < n; c++)
        {
            int take = baseCount + (c < extra ? 1 : 0);
            for (int i = 0; i < take && index < flat.Count; i++, index++)
                if (_keyOf.TryGetValue(flat[index], out var key)) parts[c].Add(key);
        }
        return string.Join("|", parts.Select(p => string.Join(",", p)));
    }

    /// <summary>当前所有列里的卡片（按列 → 列内顺序平铺），切列数时用它保序。</summary>
    private List<Border> FlattenCards()
    {
        var flat = new List<Border>();
        foreach (var p in _panels) flat.AddRange(p.Children.OfType<Border>());
        return flat;
    }

    /// <summary>
    /// 按存档与当前列数重排卡片。坏配置（乱写的键 / 少一列 / 重复）一律降级：认识的照排，
    /// 剩下的回默认列末尾 —— 宁可摆得和上次不一样，也不能让某张卡凭空消失。
    /// </summary>
    private void ApplyCardOrder(string? layout)
    {
        // 诊断 / 独立调用可能还没走过 Render：先按默认列数把列定义铺好，否则 0 列无处放卡
        if (_columnCount <= 0) RebuildColumnLayout(ClassroomMode ? 2 : 3);

        var want = NormalizeLayout(layout, _cards.Keys.ToList(), _columnCount, ClassroomMode);
        var panels = _panels;
        var orders = new List<Border>[_columnCount];
        bool same = true;
        for (int c = 0; c < _columnCount; c++)
        {
            orders[c] = want[c].Split(',')
                .Where(k => k.Length > 0 && _cards.ContainsKey(k))
                .Select(k => _cards[k]).ToList();
            if (!panels[c].Children.OfType<Border>().SequenceEqual(orders[c])) same = false;
        }
        // 已经一样就别动：每次刷新都 Clear + Add 会把焦点和列表选中状态一起冲掉
        if (!same)
        {
            // ★ 必须先把所有列（含当前隐藏的）摘干净再往新列里加：卡片跨列搬家时，
            //   直接往目标列 Add 会报「元素已经是另一个元素的子元素」。
            foreach (var panel in panels) panel.Children.Clear();
            for (int c = 0; c < _columnCount; c++)
                foreach (var card in orders[c]) panels[c].Children.Add(card);
        }
        NormalizeCardMargins();
        UpdateColumnFlags();
    }

    // ---- 插入位置的那条线：用 Adorner 画，不往列里插占位控件 ----
    private CardInsertAdorner? _dropLine;
    private Border? _dropLineHost;
    private bool _dropLineAfter;

    private void ShowDropLine(Border card, bool after)
    {
        if (ReferenceEquals(_dropLineHost, card) && _dropLineAfter == after && _dropLine != null) return;
        HideDropLine();
        var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(card);
        if (layer == null) return;
        _dropLine = new CardInsertAdorner(card, after)
        {
            Brush = TryBrush("PrimaryBrush", System.Windows.Media.Brushes.SteelBlue)
        };
        layer.Add(_dropLine);
        _dropLineHost = card;
        _dropLineAfter = after;
    }

    private void HideDropLine()
    {
        if (_dropLine == null) return;
        try { System.Windows.Documents.AdornerLayer.GetAdornerLayer(_dropLine.AdornedElement)?.Remove(_dropLine); }
        catch { }
        _dropLine = null;
        _dropLineHost = null;
    }

    // ---- 诊断钩子（--ui-check 用）：拖放手势没法脚本化，但「拖完怎么摆、怎么存档」必须能验 ----
    /// <summary>通知卡第一行当前的数据对象：验「跟随便签」有没有真的换成带颜色的行。</summary>
    internal object? DiagNoticeFirstItem => NoticeItems.ItemsSource?.Cast<object>().FirstOrDefault();
    internal bool DiagNoticeUsesStyledTemplate => ReferenceEquals(NoticeItems.ItemTemplate, Resources["WorkbenchNoteRowTemplate"]);

    /// <summary>行文字是否换行（诊断用：验「长内容自动换行」真的传到了视图）。</summary>
    internal bool DiagRowWrap => RowTextWrapping == TextWrapping.Wrap;

    /// <summary>行文字是否还用省略号收尾（换行时必须为 false）。</summary>
    internal bool DiagRowTrimmed => RowTextTrimming != TextTrimming.None;

    /// <summary>某张卡是否在自己的 Resources 里覆盖了某个画刷键（诊断用：验「卡头标题有没有被改色」）。</summary>
    internal bool DiagCardHasBrushOverride(string key, string resourceKey)
        => _cards.TryGetValue(key, out var card) && card.Resources.Contains(resourceKey);

    /// <summary>任一卡片的第一行数据对象（诊断用）：验「科目 / 岗位 / 内容」有没有各自带上颜色。</summary>
    internal object? DiagNoteFirstItem(string key)
    {
        System.Windows.Controls.ItemsControl? host = key switch
        {
            WorkspaceModuleKeys.ClassroomHomework => HomeworkItems,
            WorkspaceModuleKeys.ClassroomMissing => MissingItems,
            WorkspaceModuleKeys.Duty => DutyItems,
            WorkspaceModuleKeys.Notice => NoticeItems,
            WorkspaceModuleKeys.CustomNotes => CustomNoteItems,
            _ => null
        };
        return host?.ItemsSource?.Cast<object>().FirstOrDefault();
    }
    internal string DiagLayout => CurrentLayout();
    internal void DiagApplyOrder(string? layout) => ApplyCardOrder(layout);
    internal void DiagMoveCard(string key, int column, int index)
    {
        if (!_cards.TryGetValue(key, out var card)) return;
        if (column < 0 || column >= _columnCount) return;
        MoveCard(card, _panels[column], index);
    }
    internal bool DiagQuickBarVisible => QuickBar.Visibility == Visibility.Visible;
    internal string DiagClassesTitle => TxtCardClassesTitle.Text;
    internal bool DiagHomeworkVisible => CardHomework.Visibility == Visibility.Visible;
    /// <summary>任意一张卡当前是不是露着的（诊断用：验「开关开了但没内容 → 不占位」）。</summary>
    internal bool DiagCardVisible(string key)
        => _cards.TryGetValue(key, out var card) && card.Visibility == Visibility.Visible;
    internal bool DiagMissingVisible => CardMissing.Visibility == Visibility.Visible;
    internal bool DiagHomeworkEditVisible => BtnHomeworkEdit.Visibility == Visibility.Visible;
    internal bool DiagMissingEditVisible => BtnMissingEdit.Visibility == Visibility.Visible;
    internal int DiagHomeworkCount => HomeworkItems.Items.Count;
    internal int DiagMissingCount => MissingItems.Items.Count;
    internal double DiagRowFontSize => (double)Resources["WbRowSize"];
    internal double DiagCardTitleFontSize => (double)Resources["WbTitleSize"];
    internal string DiagContentWeight => Resources["WbContentWeight"]?.ToString() ?? "";

    /// <summary>
    /// r269：倒计时卡这两个字号 —— 优先取<b>这张卡</b>自己的资源（逐卡覆盖），没设过就回落视图级（跟卡片）。
    /// ★ 不去读 TxtCdNumber.FontSize：DynamicResource 在离屏视图里要等布局才解析，
    ///   诊断拿它做断言会时对时错；这里断的是「绑定到哪个尺寸」，XAML 那边一直是 DynamicResource。
    /// </summary>
    internal double DiagCountdownNameSize
        => CardCountdown.Resources.Contains("WbCountdownNameSize")
            ? (double)CardCountdown.Resources["WbCountdownNameSize"]
            : (double)Resources["WbCountdownNameSize"];

    internal double DiagCountdownNumberSize
        => CardCountdown.Resources.Contains("WbCountdownNumberSize")
            ? (double)CardCountdown.Resources["WbCountdownNumberSize"]
            : (double)Resources["WbCountdownNumberSize"];

    /// <summary>r269：倒计时卡「距离 …」「第 N 周」两行小字的字号（口径同上：逐卡优先，回落视图级）。</summary>
    internal double DiagCountdownWhenSize
        => CardCountdown.Resources.Contains("WbCountdownWhenSize")
            ? (double)CardCountdown.Resources["WbCountdownWhenSize"]
            : (double)Resources["WbCountdownWhenSize"];

    /// <summary>r269：贴桌面展示态那一行快捷动作是不是还露着。</summary>
    internal bool DiagQuickActionsVisible => QuickActionsBar.Visibility == Visibility.Visible;
    internal string DiagContentColor
        => (Resources["WbContentBrush"] as System.Windows.Media.SolidColorBrush)?.Color.ToString() ?? "";
    internal string DiagLessonScopeButton => BtnLessonScope.Content.ToString() ?? "";
    internal bool DiagLessonScopeVisible => BtnLessonScope.Visibility == Visibility.Visible;

    internal int DiagVisibleColumns => Enumerable.Range(0, _columnCount).Count(i => _colOn[i]);

    /// <summary>当前生效的列数（1–4）。</summary>
    internal int DiagColumnCount => _columnCount;

    /// <summary>诊断（r240）：各列 ColumnDefinition 的宽度，<c>p320</c> = 锁定 320 像素，<c>s0.5</c> = 星号 0.5。</summary>
    internal string DiagColumnWidths => string.Join(",", Enumerable.Range(0, _columnCount).Select(i =>
    {
        if (i * 2 >= LayoutGrid.ColumnDefinitions.Count) return "?";
        var w = LayoutGrid.ColumnDefinitions[i * 2].Width;
        if (w.IsAbsolute) return "p" + (int)Math.Round(w.Value);
        if (w.IsStar) return "s" + Math.Round(w.Value, 3)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        return "0";
    }));

    /// <summary>诊断（r240）：走真实的「右键锁定 / 恢复比例」同一条路径。</summary>
    internal void DiagSetColumnBase(int col, double px) => SetColumnBase(col, px);

    /// <summary>诊断（r240）：第 i 条分隔条现在能不能拖（0 = 列0|列1，1 = 列1|列2，2 = 列2|列3）。</summary>
    internal bool DiagSplitterEnabled(int i)
        => _splitters != null && i >= 0 && i < _splitters.Length && _splitters[i].IsEnabled;

    /// <summary>诊断（r240）：当前各列的锁定像素宽，0 = 没锁。</summary>
    internal string DiagBases => string.Join(",", Enumerable.Range(0, _columnCount)
        .Select(i => ((int)Math.Round(_columns.BaseOf(i))).ToString()));

    /// <summary>各列里的卡片键，用 | 分隔（诊断「切列数不丢卡」用）。</summary>
    internal string DiagCardKeys => string.Join("|", _panels.Take(_columnCount)
        .Select(p => string.Join(",", p.Children.OfType<Border>()
            .Select(b => _keyOf.TryGetValue(b, out var k) ? k : "").Where(k => k.Length > 0))));

    /// <summary>诊断用：走与真实双击同一条路径，验「双击取到 Id」这件事本身。</summary>
    internal string DiagAgendaDoubleClick(int index)
    {
        if (index < 0 || index >= AgendaItems.Items.Count) return "";
        var row = AgendaItems.Items[index] as AgendaEntry;
        if (row == null) return "";
        // 造一个带着那一行 DataContext 的命中元素，走的和真实双击完全同一个入口
        var hit = new TextBlock { DataContext = row };
        if (!TryEditAgenda(hit)) return "";
        return TakeAgendaEditId();
    }

    internal string DiagResourceDoubleClick(int index)
    {
        if (index < 0 || index >= ResourceItems.Items.Count) return "";
        var row = ResourceItems.Items[index] as ResourceItem;
        if (row == null || !TryOpenResource(new TextBlock { DataContext = row })) return "";
        return _resourceId;
    }

    /// <summary>顶部倒计时横幅：一条最近的事件 + 大号剩余天数。</summary>
    private void ApplyCountdown(WorkspaceCards.CountdownLead? lead)
    {
        _hasCountdown = lead != null;
        if (lead == null) return;
        TxtCdWhen.Text = lead.WhenText;
        TxtCdName.Text = lead.Name;
        TxtCdWeek.Text = lead.WeekText;
        TxtCdNumber.Text = lead.Number;
        TxtCdUnit.Text = lead.Unit;
        TxtCdMore.Text = lead.MoreCount > 0 ? "还有 " + lead.MoreCount + " 个" : "";
        // 备注不占版面：卡片上再挤一行就更啰嗦了，鼠标停一下再看
        CardCountdown.ToolTip = lead.NoteTip == null
            ? "点一下进倒计时编辑页"
            : lead.NoteTip + "\n（点一下进倒计时编辑页）";
    }

    /// <summary>r234：点倒计时卡直接进倒计时编辑页（原来跳便签管理，还要再找一层入口）。</summary>
    private void Countdown_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ActionRequested?.Invoke(this, "countdownedit");

    private void ClassWorkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClassWorkList.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass)
            _fallbackClassKey = row.ClassKey;
    }

    /// <summary>双击某一行 = 看这个班教室里现在是什么（和点「教室机当前内容」同一个动作）。
    /// ★ r234：班号直接取<b>双击命中的那一行</b>，不再依赖 SelectedItem ——
    ///   命中行和选中行可能错位（异步刷新重建列表会把选中打回第一个班），
    ///   「点哪个班都弹出第一个班」就是这么来的。</summary>
    private void ClassWorkList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        string ck = DataContextOf(e.OriginalSource as DependencyObject) is WorkspaceCards.ClassBoardLine row
                    && row.HasClass
            ? row.ClassKey
            : SelectedClassKey;
        if (ck.Length == 0) return;
        ActionRequested?.Invoke(this, "snapshot|" + ck);
    }

    /// <summary>双击值日行 = 直接打开发布窗改这个班的值日（不挑班、不预选错班）。</summary>
    private void DutyItems_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        string ck = SelectedDutyClassKey;
        if (ck.Length == 0) return;
        ActionRequested?.Invoke(this, "dutyedit");
    }

    /// <summary>
    /// 日程双击：走 Preview 而不是 MouseDoubleClick —— ListBoxItem 会先处理按下，
    /// 卡片本身又挂了拖动捕获；在 Preview 里按 ClickCount 判一次最稳，拿命中的行自己的 DataContext，
    /// 不依赖 SelectedItem 是否已经被列表设好。
    /// </summary>
    private void AgendaItems_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Preview 是隧道事件，列表先于圆圈收到 —— 点在圆圈上时放行，让圆圈自己的处理接管（单击切换 / 双击不误开编辑窗）
        if (WithinAgendaCircle(e.OriginalSource as DependencyObject)) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || e.ClickCount < 2) return;
        if (TryEditAgenda(e.OriginalSource as DependencyObject)) e.Handled = true;  // 别让卡片拖动手势接走
    }

    /// <summary>命中点是否落在完成圆圈里：整个数据模板里只有行首 Border 带 agenda-circle 标记，往上找它就够了。</summary>
    private static bool WithinAgendaCircle(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is FrameworkElement fe && fe.Tag as string == "agenda-circle") return true;
            node = ParentOf(node);
        }
        return false;
    }

    /// <summary>r234 点行首圆圈切换完成状态；双击圆圈不算（ClickCount=1 才生效，避免一下切过去又切回来）。</summary>
    private void AgendaCircle_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        if (sender is FrameworkElement fe && fe.DataContext is AgendaEntry row
            && !string.IsNullOrWhiteSpace(row.ItemId))
            ActionRequested?.Invoke(this, "agendatoggle|" + row.ItemId + "|" + row.InstanceDate);
    }

    /// <summary>双击命中的那一行 → 记住 Id 并转发编辑动作。诊断也从这里进，保证验的是真路径。</summary>
    private long _agendaHandledTick, _resourceHandledTick;

    private bool TryEditAgenda(DependencyObject? node)
    {
        if (DataContextOf(node) is not AgendaEntry row) return false;
        if (string.IsNullOrWhiteSpace(row.ItemId)) return false;
        AgendaItems.SelectedItem = row;
        _agendaEditId = row.ItemId;
        _agendaHandledTick = Environment.TickCount64;
        ActionRequested?.Invoke(this, "agendaedit");
        return true;
    }

    /// <summary>兜底：某些主题 / 触摸笔下 MouseDoubleClick 仍能收到，这时照同一口径处理。</summary>
    private void AgendaItems_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Preview 刚处理过就别再开一次编辑窗（有的主题仍会补发 MouseDoubleClick）
        if (Environment.TickCount64 - _agendaHandledTick < 600) return;
        if (AgendaItems.SelectedItem is not AgendaEntry row) return;
        if (string.IsNullOrWhiteSpace(row.ItemId)) return;
        _agendaEditId = row.ItemId;
        ActionRequested?.Invoke(this, "agendaedit");
    }

    /// <summary>沿着视觉 / 逻辑树往上找最近的数据项，命中 TextBlock / Run 也能拿到那一行。</summary>
    private static object? DataContextOf(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is FrameworkElement fe && fe.DataContext != null) return fe.DataContext;
            if (node is System.Windows.FrameworkContentElement fce && fce.DataContext != null) return fce.DataContext;
            node = ParentOf(node);
        }
        return null;
    }

    private void TodoValue_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ActionRequested?.Invoke(this, "todo");

    // ---- 资料卡：双击打开 + 右键快捷操作 ----

    private void ResourceItems_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || e.ClickCount < 2) return;
        if (TryOpenResource(e.OriginalSource as DependencyObject)) e.Handled = true;
    }

    private bool TryOpenResource(DependencyObject? node)
    {
        if (DataContextOf(node) is not ResourceItem row) return false;
        ResourceItems.SelectedItem = row;
        _resourceId = row.Id;
        _resourceHandledTick = Environment.TickCount64;
        ActionRequested?.Invoke(this, "resourceopen|" + row.Id);
        return true;
    }

    private void ResourceItems_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Environment.TickCount64 - _resourceHandledTick < 600) return;
        var row = ResourceItems.SelectedItem as ResourceItem;
        if (row == null) return;
        _resourceId = row.Id;
        ActionRequested?.Invoke(this, "resourceopen|" + row.Id);
    }

    private void ResourceItems_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(ResourceItems, (DependencyObject)e.OriginalSource) as ListBoxItem;
        if (item == null || item.DataContext is not ResourceItem row) { e.Handled = true; return; }
        ResourceItems.SelectedItem = row;
        _resourceId = row.Id;
    }

    private void ResourceMenuOpen_Click(object sender, RoutedEventArgs e) => ResourceAction("resourceopen");

    private void ResourceMenuFolder_Click(object sender, RoutedEventArgs e) => ResourceAction("resourcefolder");

    private void ResourceMenuNote_Click(object sender, RoutedEventArgs e) => ResourceAction("resourcenote");

    private void ResourceMenuMove_Click(object sender, RoutedEventArgs e) => ResourceAction("resourcemove");

    private void ResourceMenuManage_Click(object sender, RoutedEventArgs e)
        => ActionRequested?.Invoke(this, "resources");

    private void ResourceAction(string op)
    {
        string id = (ResourceItems.SelectedItem as ResourceItem)?.Id ?? _resourceId;
        if (id.Length == 0) return;
        ActionRequested?.Invoke(this, op + "|" + id);
    }

    private string _resourceId = "";

    /// <summary>待编辑的日程 Id（由 MainWindow 取走；一次性，取完即清）。</summary>
    public string TakeAgendaEditId()
    {
        string id = _agendaEditId ?? "";
        _agendaEditId = null;
        return id;
    }
    private string? _agendaEditId;

    private WorkbenchColumns _columns = new();

    /// <summary>某个列数的默认列宽比例：1 列占满；2 列等分；3 列 1:2:1；4 列等分。</summary>
    private static double[] DefaultRatios(int cols) => cols switch
    {
        1 => new[] { 1.0 },
        2 => new[] { 0.5, 0.5 },
        4 => new[] { 0.25, 0.25, 0.25, 0.25 },
        _ => new[] { 0.25, 0.5, 0.25 }
    };

    /// <summary>
    /// 比例清洗：长度不对 / NaN / 负数 / 手改配置 → 回该列数的默认比例；
    /// 合法的按总和归一，免得四列各写 0.4 把整行撑出屏幕。
    /// </summary>
    private static double[] CleanRatios(double[]? raw, int cols)
    {
        var def = DefaultRatios(cols);
        if (raw == null || raw.Length != cols) return def;
        var r = new double[cols];
        for (int i = 0; i < cols; i++)
            r[i] = double.IsNaN(raw[i]) || double.IsInfinity(raw[i]) || raw[i] < 0.08 ? def[i] : raw[i];
        double sum = r.Sum();
        if (sum <= 0) return def;
        for (int i = 0; i < cols; i++) r[i] /= sum;
        return r;
    }

    /// <summary>某列数下的最小列宽（和 <see cref="RebuildColumnLayout"/> 里设的 MinWidth 同一口径）。</summary>
    private static double MinColumnWidth(int cols) => cols switch
    {
        1 => 320,
        2 => 240,
        3 => 200,
        _ => 150
    };

    /// <summary>
    /// 锁定宽清洗：长度不对 / NaN / 非正数一律当「没锁」。
    /// <para>★ 夹到 <see cref="MinColumnWidth"/> 以上 —— Grid 的 MinWidth 会把更小的值顶开，
    /// 存 120 却显示 200 等于骗自己，不如当场就存成 200。</para>
    /// </summary>
    private static double[] CleanBases(double[]? raw, int cols)
    {
        var b = new double[cols];
        if (raw == null || raw.Length != cols) return b;
        double min = MinColumnWidth(cols);
        for (int i = 0; i < cols; i++)
        {
            double v = raw[i];
            if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0) continue;
            b[i] = Math.Max(min, Math.Round(v));
        }
        return b;
    }

    /// <summary>
    /// 按列数重建 Grid 的列定义，并给四个面板 / 三条分隔条排好位次。
    /// <para>★ 列定义必须重建：XAML 里写死的五列（三列 + 两条分隔）应付不了 1 / 2 / 4 列。</para>
    /// </summary>
    private void RebuildColumnLayout(int cols)
    {
        int n = WorkspaceModuleKeys.NormalizeColumnCount(cols, ClassroomMode ? 2 : 3);
        LayoutGrid.ColumnDefinitions.Clear();
        double minWidth = MinColumnWidth(n);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) LayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            LayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = minWidth });
        }
        for (int i = 0; i < _panels.Length; i++)
        {
            Grid.SetColumn(_panels[i], i * 2);
            _panels[i].Visibility = i < n ? Visibility.Visible : Visibility.Collapsed;
            // 左右留白只在可见位置上算：首列左 0、末列右 0，中间列两边各 4
            _panels[i].Margin = i == 0 ? new Thickness(0, 0, 4, 0)
                : i == n - 1 ? new Thickness(4, 0, 0, 0)
                : new Thickness(4, 0, 4, 0);
        }
        for (int i = 0; i < _splitters.Length; i++)
        {
            Grid.SetColumn(_splitters[i], i * 2 + 1);
            _splitters[i].Visibility = i + 1 < n ? Visibility.Visible : Visibility.Collapsed;
        }
        _columnCount = n;
    }

    /// <summary>
    /// 应用卡片列数。首次（<c>_columnCount == 0</c>）按存档摆放；
    /// 之后列数变了就<b>按顺序平铺后平均分列</b>（用户定的口径），并把新摆放交给调用方存档。
    /// </summary>
    private void SetColumnCount(int cols, string? cardOrder)
    {
        int n = WorkspaceModuleKeys.NormalizeColumnCount(cols, ClassroomMode ? 2 : 3);
        if (_columnCount == 0)
        {
            RebuildColumnLayout(n);
            ApplyCardOrder(cardOrder);
            return;
        }
        if (_columnCount == n)
        {
            // 列数没变：照存档重排（模块开关变化后卡片可见性会变，位置仍要按存档来）
            ApplyCardOrder(cardOrder);
            return;
        }

        var flat = FlattenCards();
        RebuildColumnLayout(n);
        ApplyCardOrder(EvenLayout(flat, n));
        // 切列数把卡片重新分过列：新摆放必须存下来，否则重启后按旧段数归一还会再乱一次
        CardLayoutChanged?.Invoke(this, CurrentLayout());
    }

    /// <summary>
    /// 按列数分配列宽；只有「这一列确实有卡」才占宽度，避免留出能拖空白的缝。
    /// <para>★ r240：锁过的列（<see cref="WorkbenchColumns.Bases"/> &gt; 0）在 Grid 里写成 Pixel ——
    /// 窗口变宽它不动，多出来的宽度由其余按比例分的列吃掉。整列都锁死时没有 Star 列，
    /// 余量自然留白，不猜「该给谁」。窗口窄到装不下锁定宽度时临时降级成比例
    /// （<see cref="_squeezeBases"/>），宽度回来后自动恢复，不碰存档。</para>
    /// </summary>
    private void ApplyColumns(WorkbenchColumns wanted)
    {
        if (_columnCount <= 0) return;
        var r = CleanRatios(wanted?.Ratios, _columnCount);
        var bs = CleanBases(wanted?.Bases, _columnCount);
        _columns = new WorkbenchColumns { Ratios = r, Bases = bs };

        double sum = 0;
        // 挤压降级（太窄）与折叠放宽（r250，变宽）都会让「锁定宽度」暂时失效，统一按比例分
        bool forceRatio = _squeezeBases || _relaxBases;
        for (int i = 0; i < _columnCount; i++)
            if (_colOn[i] && !(bs[i] > 0 && !forceRatio)) sum += r[i];

        for (int i = 0; i < _columnCount; i++)
        {
            var def = LayoutGrid.ColumnDefinitions[i * 2];
            if (!_colOn[i]) { def.Width = new GridLength(0); continue; }
            if (bs[i] > 0 && !forceRatio)
            {
                def.Width = new GridLength(bs[i], GridUnitType.Pixel);
                continue;
            }
            // 没锁 / 挤压降级 / 折叠放宽：按比例分；sum 为 0 只可能是「全锁了又刚好降级」，此时等分兜底
            def.Width = new GridLength(sum > 0 ? r[i] / sum : 1, GridUnitType.Star);
        }
        UpdateSplitterLockState();
    }

    // ---------------- 卡片右键：锁定本列宽度（r240） ----------------

    /// <summary>
    /// 给每张卡挂「锁定本列宽度」右键菜单。
    /// <para>★ 入口放在卡片上而不是分隔条上：老师的注意力在卡片，不会去右键一条 8px 的缝。
    /// 锁的是<b>列</b>不是卡片 —— 同一列几张卡右键出来的是同一件事，文案也写「本列」。</para>
    /// <para>用原生 <see cref="System.Windows.Controls.ContextMenu"/> 继承：右键落在资料管理的列表里时，
    /// 它自己那份菜单会先命中，不会被这里抢走。</para>
    /// </summary>
    private void AttachCardWidthMenu(Border card)
    {
        var miLock = new System.Windows.Controls.MenuItem
        {
            Header = "锁定本列宽度",
            IsCheckable = true,
            ToolTip = "锁住后这一列不再跟着窗口变宽，多出来的宽度让给其他列"
        };
        var miRatio = new System.Windows.Controls.MenuItem
        {
            Header = "恢复本列比例",
            ToolTip = "取消锁定，回到按比例分配"
        };

        var menu = new System.Windows.Controls.ContextMenu();
        menu.Items.Add(miLock);
        menu.Items.Add(miRatio);
        card.ContextMenu = menu;

        // 卡片能在列之间搬家，所以列号只能现查它的父面板
        int ColumnOf()
        {
            int i = _panels == null ? -1 : Array.IndexOf(_panels, card.Parent as Panel);
            return i >= 0 && i < _columnCount ? i : -1;
        }

        menu.Opened += (_, _) =>
        {
            int col = ColumnOf();
            bool locked = col >= 0 && _columns.IsLocked(col);
            miLock.IsChecked = locked;
            miLock.IsEnabled = col >= 0 && _colOn[col];
            miRatio.IsEnabled = locked;
        };

        miLock.Click += (_, _) =>
        {
            int col = ColumnOf();
            if (col < 0) return;
            if (_columns.IsLocked(col)) SetColumnBase(col, 0);
            else SetColumnBase(col, _panels[col].ActualWidth);
        };

        miRatio.Click += (_, _) =>
        {
            int col = ColumnOf();
            if (col >= 0) SetColumnBase(col, 0);
        };
    }

    /// <summary>把第 <paramref name="col"/> 列锁到 <paramref name="px"/> 像素（0 = 解锁），立刻生效并存档。</summary>
    private void SetColumnBase(int col, double px)
    {
        if (col < 0 || col >= _columnCount) return;
        var bases = new double[_columnCount];
        for (int i = 0; i < _columnCount; i++) bases[i] = _columns.BaseOf(i);
        bases[col] = px > 0 ? Math.Round(px) : 0;

        _columns = new WorkbenchColumns { Ratios = _columns.Ratios, Bases = bases };
        _squeezeBases = false;   // 先按真实宽度排一次，SizeChanged 会再校正要不要降级
        ApplyColumns(_columns);
        SplitRatioChanged?.Invoke(this, _columns);
    }

    /// <summary>
    /// 牵涉已锁列的拖动条一律置灰：拖了也不会生效，不如当场说明白。
    /// <para>★ <c>IsEnabled=false</c> 对 GridSplitter 的默认模板不改变外观，置灰得自己压 Opacity。</para>
    /// </summary>
    private void UpdateSplitterLockState()
    {
        if (_splitters == null) return;
        for (int i = 0; i < _splitters.Length; i++)
        {
            var sp = _splitters[i];
            if (sp == null) continue;
            bool live = i + 1 < _columnCount && _colOn[i] && _colOn[i + 1];
            // r250：折叠放宽时锁定同样不生效，分隔条要跟着可用（否则看着能拖却拖不动）
            bool lockedTouch = live && !(_squeezeBases || _relaxBases)
                && (_columns.IsLocked(i) || _columns.IsLocked(i + 1));
            sp.IsEnabled = live && !lockedTouch;
            sp.Opacity = lockedTouch ? 0.35 : 1.0;
            sp.Cursor = lockedTouch
                ? System.Windows.Input.Cursors.Arrow
                : System.Windows.Input.Cursors.SizeWE;
            sp.ToolTip = lockedTouch ? "这一列已锁定宽度，右键卡片可解锁" : "拖动调整两列宽度";
        }
    }

    /// <summary>
    /// 窗口窄到装不下「锁定宽度之和」时，把锁定列临时降级成比例，避免 Pixel 列硬撑把内容挤出边界。
    /// <para>只改显示，不动 <see cref="WorkbenchColumns.Bases"/>、也不写盘；宽度回来后自动恢复。</para>
    /// </summary>
    private void CheckSqueeze(double totalWidth)
    {
        if (_columnCount <= 0 || totalWidth <= 0) return;
        double need = 0;
        int n = 0;
        for (int i = 0; i < _columnCount; i++)
        {
            if (!_colOn[i]) continue;
            n++;
            need += _columns.BaseOf(i);
        }
        if (n > 1) need += (n - 1) * 8;      // 列间那几条 8px 分隔条
        bool squeeze = need > 0 && totalWidth < need;
        if (squeeze == _squeezeBases) return;
        _squeezeBases = squeeze;
        ApplyColumns(_columns);
    }

    private void SplitterA_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => PushColumns();

    private void SplitterC_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => PushColumns();

    private void SplitterD_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => PushColumns();

    /// <summary>拖完按实际像素反算比例：四舍五入到千分位，避免每次微抖都写盘。</summary>
    private void PushColumns()
    {
        if (_columnCount <= 0) return;
        double total = 0;
        for (int i = 0; i < _columnCount; i++) if (_colOn[i]) total += _panels[i].ActualWidth;
        if (total <= 0) return;
        var r = new double[_columnCount];
        for (int i = 0; i < _columnCount; i++)
            r[i] = _colOn[i] ? Math.Round(_panels[i].ActualWidth / total, 3) : 0;
        if (r.Count(x => x > 0) < 2) return;   // 只有一列有卡时没有「比例」可言
        // ★ 锁定列不参与拖动（分隔条已置灰），它的 Base 要原样带过去，不能被这次反算冲掉
        _columns = new WorkbenchColumns { Ratios = r, Bases = _columns.Bases };
        SplitRatioChanged?.Invoke(this, _columns);
    }

    private static void SetRows<T>(ItemsControl list, TextBlock? empty, List<T> rows)
    {
        list.ItemsSource = rows;
        list.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (empty != null) empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static System.Windows.Media.Brush TryBrush(string key, System.Windows.Media.Brush fallback)
        => System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush ?? fallback;

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        string tag = (sender as Button)?.Tag?.ToString() ?? "";
        if (tag.Length > 0) ActionRequested?.Invoke(this, tag);
    }
}

/// <summary>
/// 拖卡片时画在目标卡上沿 / 下沿的一条线，表示「松手就插在这儿」。
/// <para>★ 用 Adorner 而不是往列里插一个占位 Border：占位会真的参与布局，
/// 拖动过程中整列卡片会跟着上下跳，反而看不清要放哪。</para>
/// </summary>
internal sealed class CardInsertAdorner : System.Windows.Documents.Adorner
{
    private readonly bool _after;

    public System.Windows.Media.Brush Brush { get; init; } = System.Windows.Media.Brushes.SteelBlue;

    public CardInsertAdorner(UIElement adorned, bool after) : base(adorned)
    {
        _after = after;
        IsHitTestVisible = false;   // 线不能挡住后面的拖放命中
    }

    protected override void OnRender(System.Windows.Media.DrawingContext dc)
    {
        double w = AdornedElement.RenderSize.Width;
        if (w < 8) return;
        double y = _after ? AdornedElement.RenderSize.Height : 0;
        dc.DrawRoundedRectangle(Brush, null, new Rect(2, y - 1.5, w - 4, 3), 1.5, 1.5);
    }
}
