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
    public double A { get; set; } = 0.25;
    public double C { get; set; } = 0.25;
}

/// <summary>工作台一屏要显示的全部内容。由 MainWindow 按既有口径算好后交进来。</summary>
public sealed class WorkbenchModel
{
    public string LessonMeta { get; set; } = "";
    public List<AgendaEntry> Timeline { get; set; } = new();
    public int LessonCount { get; set; }
    public int ChangedCount { get; set; }

    public string TodoValue { get; set; } = "";
    public string TodoDetail { get; set; } = "";
    public bool TodoUrgent { get; set; }

    /// <summary>我的任教班：一行一个班，含今天的节次与作业 / 缺交情况（取自教室机快照）。</summary>
    public List<WorkspaceCards.ClassBoardLine> ClassWorkRows { get; set; } = new();
    public string ClassesMeta { get; set; } = "";
    public string ClassesNote { get; set; } = "";

    /// <summary>今日值日：一行一个班，只列今天有值日的班。</summary>
    public List<WorkspaceCards.ClassBoardLine> DutyRows { get; set; } = new();
    public string DutyMeta { get; set; } = "";

    /// <summary>管理员专属卡：全校规模 + 两个入口。非空才显示（模块开关打开时才有内容）。</summary>
    public List<string> AdminRows { get; set; } = new();
    public string AdminMeta { get; set; } = "";

    /// <summary>顶部倒计时横幅；null = 没有未过期的事件，整块不出现。</summary>
    public WorkspaceCards.CountdownLead? Countdown { get; set; }

    public List<string> NoticeRows { get; set; } = new();
    public string NoticeMeta { get; set; } = "";

    public string LedgerText { get; set; } = "";

    public List<AgendaEntry> Agenda { get; set; } = new();
    /// <summary>资料卡最近文件：带 Id，双击 / 右键菜单才能定位到索引里的那一条。</summary>
    public List<ResourceItem> RecentResources { get; set; } = new();
    public int ResourceCount { get; set; }

    public IReadOnlyDictionary<string, bool> Modules { get; set; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>三列宽度比例，默认 1 : 2 : 1。</summary>
    public WorkbenchColumns Columns { get; set; } = new();

    /// <summary>卡片摆放（三列用 | 分隔，列内用 , 分隔模块键）。空串 = 默认布局。</summary>
    public string CardOrder { get; set; } = "";
}

/// <summary>
/// 教师工作台视图。只负责呈现与转发按钮，所有数据由 MainWindow 按既有口径算好后传进来 —
/// 严禁在这里另算课表或直连共享目录（跨周调代课漏显示就是口径分叉造成的）。
/// </summary>
public partial class WorkbenchView : UserControl
{
    /// <summary>
    /// ★ 工作台真正有卡片的模块键。设置里出现的每一个可选模块都必须在这里有一张卡，
    /// 否则老师勾了开关却什么也不显示（v1.0.31 的「值日与倒计时」就是这个毛病）。
    /// 诊断 r197 会把 <see cref="WorkspaceModuleKeys.Optional"/> 与它逐项对齐。
    /// </summary>
    public static readonly string[] Supported =
    {
        WorkspaceModuleKeys.Schedule, WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Classes,
        WorkspaceModuleKeys.Countdown, WorkspaceModuleKeys.Duty,
        WorkspaceModuleKeys.Notice, WorkspaceModuleKeys.Ledger,
        WorkspaceModuleKeys.Agenda, WorkspaceModuleKeys.Resources, WorkspaceModuleKeys.Admin
    };

    public event EventHandler<string>? ActionRequested;

    /// <summary>拖动分隔条结束：把新的三列比例交出去记在本机设置里。</summary>
    public event EventHandler<WorkbenchColumns>? SplitRatioChanged;

    /// <summary>拖动卡片换位置后：把新的摆放交出去记在本机设置里。</summary>
    public event EventHandler<string>? CardLayoutChanged;

    /// <summary>默认摆放：第一列要处理的、第二列班级和自己、第三列按时看的。</summary>
    public static string DefaultLayout =>
        string.Join("|",
            string.Join(",", WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Notice,
                              WorkspaceModuleKeys.Ledger, WorkspaceModuleKeys.Admin),
            string.Join(",", WorkspaceModuleKeys.Classes, WorkspaceModuleKeys.Duty,
                              WorkspaceModuleKeys.Agenda, WorkspaceModuleKeys.Resources),
            string.Join(",", WorkspaceModuleKeys.Countdown, WorkspaceModuleKeys.Schedule));

    /// <summary>拖放用的数据格式（只在进程内用，不落盘）。</summary>
    const string CardFormat = "ClassBulletin.WorkbenchCard";

    public WorkbenchView()
    {
        InitializeComponent();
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
        TxtLessonMeta.Text = m.LessonMeta;
        TimelineItems.ItemsSource = m.Timeline;
        TimelineItems.Visibility = m.Timeline.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        TxtLessonEmpty.Visibility = m.Timeline.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 第三列只有四分之一宽：这行字一长就断成两行，看着比不写还乱。
        // 整周安排顶部就有「周课程表」按钮，不用在卡里再叮嘱一遍。
        TxtLessonFoot.Text = m.LessonCount == 0
            ? "今天没有我的课。"
            : "共 " + m.LessonCount + " 节" + (m.ChangedCount > 0 ? " · 调代 " + m.ChangedCount + " 处" : "");

        TxtTodoValue.Text = m.TodoValue;
        TxtTodoDetail.Text = m.TodoDetail;
        TxtTodoPill.Text = m.TodoUrgent ? "需处理" : "正常";
        TxtTodoPill.Foreground = m.TodoUrgent
            ? System.Windows.Media.Brushes.Coral
            : TryBrush("SuccessBrush", System.Windows.Media.Brushes.SeaGreen);

        TxtClassesMeta.Text = m.ClassesMeta;
        TxtClassesNote.Text = m.ClassesNote;
        TxtClassesNote.Visibility = string.IsNullOrWhiteSpace(m.ClassesNote) ? Visibility.Collapsed : Visibility.Visible;
        SetClassWork(m.ClassWorkRows, m.ClassesMeta, m.ClassesNote);

        SetDuty(m.DutyRows, m.DutyMeta);

        SetRows(AdminItems, null, m.AdminRows);
        TxtAdminMeta.Text = m.AdminMeta;

        ApplyCountdown(m.Countdown);

        SetRows(NoticeItems, TxtNoticeEmpty, m.NoticeRows);
        TxtNoticeMeta.Text = m.NoticeMeta;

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

        ApplyModules(m.Modules);
        ApplyColumns(m.Columns ?? new WorkbenchColumns());
        ApplyCardOrder(m.CardOrder);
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
        if (DutyItems.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass)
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
            [WorkspaceModuleKeys.Countdown] = CardCountdown,
            [WorkspaceModuleKeys.Duty] = CardDuty,
            [WorkspaceModuleKeys.Notice] = CardNotice,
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
        _colAOn = AnyOn(ColAPanel);
        _colBOn = AnyOn(ColBPanel);
        _colCOn = AnyOn(ColCPanel);

        // 只有相邻两列都在，中间的拖动条才有意义；中间列整列关掉时也不留能拖空白的缝
        SplitterA.Visibility = _colAOn && _colBOn ? Visibility.Visible : Visibility.Collapsed;
        SplitterC.Visibility = _colCOn && _colBOn ? Visibility.Visible : Visibility.Collapsed;
        ApplyColumns(_columns);
    }

    private bool _hasCountdown;
    private bool _colAOn = true, _colBOn = true, _colCOn = true;

    // ---------------- 卡片拖动换位置 ----------------
    // 为什么用 OLE 拖放（DragDrop.DoDragDrop）而不是自己跟鼠标画影子：
    // 拖到别的列、跨过 ScrollViewer 边界时仍然能得到 DragOver / Drop，
    // 松手前还能用系统光标表示「这里能放」。插入位置的提示用 Adorner 画一条线，
    // 不插占位控件 —— 插占位会让整列卡片在拖动过程中来回跳。

    /// <summary>模块键 → 卡片。★ 卡片能在三列之间搬家，所在地只能现查，不能按模块键写死。</summary>
    private readonly Dictionary<string, Border> _cards = new(StringComparer.Ordinal);
    private readonly Dictionary<Border, string> _keyOf = new();

    private void InitCards()
    {
        void Add(string key, Border card)
        {
            _cards[key] = card;
            _keyOf[card] = key;
        }

        Add(WorkspaceModuleKeys.Todo, CardTodo);
        Add(WorkspaceModuleKeys.Notice, CardNotice);
        Add(WorkspaceModuleKeys.Ledger, CardLedger);
        Add(WorkspaceModuleKeys.Admin, CardAdmin);
        Add(WorkspaceModuleKeys.Classes, CardClasses);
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
        }

        // 列的空白处也能接：拖到某列最后一张卡下面 = 放到这一列末尾
        foreach (var panel in new Panel[] { ColAPanel, ColBPanel, ColCPanel })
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
        // 手抖 7 像素内算点击（点倒计时卡要能跳便签管理），超过才算拖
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
        foreach (var panel in new Panel[] { ColAPanel, ColBPanel, ColCPanel })
        {
            var cards = panel.Children.OfType<Border>().ToList();
            for (int i = 0; i < cards.Count; i++)
                cards[i].Margin = new Thickness(0, 0, 0, i == cards.Count - 1 ? 0 : 10);
        }
    }

    /// <summary>当前摆放（给设置存档用）。只写认识的卡片，认不出的忽略。</summary>
    private string CurrentLayout()
    {
        static string One(Panel p, IReadOnlyDictionary<Border, string> map)
            => string.Join(",", p.Children.OfType<Border>()
                .Select(b => map.TryGetValue(b, out var k) ? k : "")
                .Where(k => k.Length > 0));
        return One(ColAPanel, _keyOf) + "|" + One(ColBPanel, _keyOf) + "|" + One(ColCPanel, _keyOf);
    }

    /// <summary>这一列的默认成员（配置里没提到的卡片回到这里，升级新增的卡不会消失）。</summary>
    private static string[] DefaultColumnOf(int col) => col switch
    {
        0 => new[] { WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Notice,
                     WorkspaceModuleKeys.Ledger, WorkspaceModuleKeys.Admin },
        1 => new[] { WorkspaceModuleKeys.Classes, WorkspaceModuleKeys.Duty,
                     WorkspaceModuleKeys.Agenda, WorkspaceModuleKeys.Resources },
        _ => new[] { WorkspaceModuleKeys.Countdown, WorkspaceModuleKeys.Schedule }
    };

    /// <summary>
    /// 把存档的卡片摆放归一：只留认识的键、重复的丢掉、三列补齐，配置里没提到的卡回到默认列末尾。
    /// <para>★ 纯函数（不碰界面），诊断 r206 直接断言；界面拿到结果照着重排。
    /// 之所以这么保守：老配置里少一两张新卡是常态，绝不能因此让卡片凭空消失。</para>
    /// </summary>
    /// <returns>三列各自的键序列（列内用逗号连好，和存档格式一致）。</returns>
    public static string[] NormalizeLayout(string? layout, IReadOnlyCollection<string>? knownKeys = null)
    {
        var known = new HashSet<string>(knownKeys ?? (IReadOnlyCollection<string>)Supported, StringComparer.Ordinal);
        string raw = string.IsNullOrWhiteSpace(layout) ? DefaultLayout : layout.Trim();
        var cols = raw.Split('|');
        var res = new List<string>[] { new(), new(), new() };
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int c = 0; c < 3 && c < cols.Length; c++)
        {
            foreach (var part in cols[c].Split(','))
            {
                string key = part.Trim();
                if (key.Length == 0 || !known.Contains(key) || !seen.Add(key)) continue;
                res[c].Add(key);
            }
        }
        for (int c = 0; c < 3; c++)
        {
            foreach (var key in DefaultColumnOf(c))
                if (known.Contains(key) && !seen.Contains(key) && seen.Add(key)) res[c].Add(key);
        }
        return new[] { string.Join(",", res[0]), string.Join(",", res[1]), string.Join(",", res[2]) };
    }

    /// <summary>
    /// 按存档重排卡片。坏配置（乱写的键 / 少一列 / 重复）一律降级：认识的照排，
    /// 剩下的回默认列末尾 —— 宁可摆得和上次不一样，也不能让某张卡凭空消失。
    /// </summary>
    private void ApplyCardOrder(string? layout)
    {
        var want = NormalizeLayout(layout, _cards.Keys.ToList());
        var panels = new[] { (Panel)ColAPanel, ColBPanel, ColCPanel };
        var orders = new List<Border>[3];
        bool same = true;
        for (int c = 0; c < 3; c++)
        {
            orders[c] = want[c].Split(',')
                .Where(k => k.Length > 0 && _cards.ContainsKey(k))
                .Select(k => _cards[k]).ToList();
            if (!panels[c].Children.OfType<Border>().SequenceEqual(orders[c])) same = false;
        }
        // 已经一样就别动：每次刷新都 Clear + Add 会把焦点和列表选中状态一起冲掉
        if (!same)
        {
            // ★ 必须先把三列全部摘干净再往新列里加：卡片跨列搬家时，
            //   直接往目标列 Add 会报「元素已经是另一个元素的子元素」。
            foreach (var panel in panels) panel.Children.Clear();
            for (int c = 0; c < 3; c++)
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
    internal string DiagLayout => CurrentLayout();
    internal void DiagApplyOrder(string? layout) => ApplyCardOrder(layout);
    internal void DiagMoveCard(string key, int column, int index)
    {
        if (!_cards.TryGetValue(key, out var card)) return;
        MoveCard(card, column switch { 0 => (Panel)ColAPanel, 1 => ColBPanel, _ => ColCPanel }, index);
    }
    internal int DiagVisibleColumns
        => (_colAOn ? 1 : 0) + (_colBOn ? 1 : 0) + (_colCOn ? 1 : 0);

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
        TxtCdNumber.Text = lead.Number;
        TxtCdUnit.Text = lead.Unit;
        TxtCdMore.Text = lead.MoreCount > 0 ? "还有 " + lead.MoreCount + " 个" : "";
        // 备注不占版面：卡片上再挤一行就更啰嗦了，鼠标停一下再看
        CardCountdown.ToolTip = lead.NoteTip == null
            ? "点一下去便签管理改日期"
            : lead.NoteTip + "\n（点一下去便签管理改日期）";
    }

    private void Countdown_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ActionRequested?.Invoke(this, "5");

    private void ClassWorkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClassWorkList.SelectedItem is WorkspaceCards.ClassBoardLine row && row.HasClass)
            _fallbackClassKey = row.ClassKey;
    }

    /// <summary>双击某一行 = 看这个班教室里现在是什么（和点「教室机当前内容」同一个动作）。</summary>
    private void ClassWorkList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SelectedClassKey.Length == 0) return;
        ActionRequested?.Invoke(this, "snapshot");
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
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || e.ClickCount < 2) return;
        if (TryEditAgenda(e.OriginalSource as DependencyObject)) e.Handled = true;  // 别让卡片拖动手势接走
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

    /// <summary>
    /// 三列宽度。默认 1 : 2 : 1；两侧各夹在 12%–40%，且两侧加起来不超过 76%（中间至少留 24%）。
    /// 坏值（0 / NaN / 手改配置）一律回默认 25% / 25%，绝不把某一列压成 0。
    /// </summary>
    private void ApplyColumns(WorkbenchColumns wanted)
    {
        double a = Clamp(wanted.A, 0.25);
        double c = Clamp(wanted.C, 0.25);

        // 两侧都往大里拖会挤死中间列：按比例一起缩，谁也别独占
        if (a + c > 0.76)
        {
            double k = 0.76 / (a + c);
            a *= k;
            c *= k;
        }
        _columns = new WorkbenchColumns { A = a, C = c };

        if (!_colAOn && !_colBOn && !_colCOn) return;
        if (!_colBOn)
        {
            // 中间列整列关掉：A、C 按原比例分满，免得中间留一片空白
            double sum = a + c;
            double wa = sum <= 0 ? 0.5 : a / sum;
            ColA.Width = new GridLength(_colAOn ? wa : 0, GridUnitType.Star);
            ColB.Width = new GridLength(0);
            ColC.Width = new GridLength(_colCOn ? 1 - wa : 0, GridUnitType.Star);
            return;
        }

        ColA.Width = new GridLength(_colAOn ? a : 0, GridUnitType.Star);
        ColC.Width = new GridLength(_colCOn ? c : 0, GridUnitType.Star);
        ColB.Width = new GridLength(Math.Max(0.24, 1 - (_colAOn ? a : 0) - (_colCOn ? c : 0)),
            GridUnitType.Star);
    }

    private static double Clamp(double v, double fallback)
        => double.IsNaN(v) || double.IsInfinity(v) || v < 0.12 || v > 0.4 ? fallback : v;

    private void SplitterA_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => PushColumns();

    private void SplitterC_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        => PushColumns();

    /// <summary>拖完按实际像素反算比例：四舍五入到千分位，避免每次微抖都写盘。</summary>
    private void PushColumns()
    {
        double total = ColA.ActualWidth + ColB.ActualWidth + ColC.ActualWidth;
        if (total <= 0) return;
        double a = Math.Round(ColA.ActualWidth / total, 3);
        double c = Math.Round(ColC.ActualWidth / total, 3);
        if (a < 0.12 || a > 0.4 || c < 0.12 || c > 0.4 || a + c > 0.76) return;
        _columns = new WorkbenchColumns { A = a, C = c };
        SplitRatioChanged?.Invoke(this, _columns);
    }

    private static void SetRows(ItemsControl list, TextBlock? empty, List<string> rows)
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
