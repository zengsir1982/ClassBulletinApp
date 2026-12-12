using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Models;
using ScheduleCore.Services;
using Wpf = System.Windows.Controls;

namespace ClassBulletinApp;

/// <summary>
/// 班级信息「全屏裁决窗」：强提醒到达后不自动关闭，电教管理员直接在卡片上
/// 点「另加一条 / 替换原条 / 忽略」；「稍后处理」单独一组、走次级样式，不算裁决。
/// 与课表变化提醒用的 FullScreenReminderWindow 分开，
/// 避免把只读提醒窗改成事务窗口。
/// <para>★ 所有写盘 / 回执都交给 BoardSyncService.Apply()，这里只负责展示、防连点和刷新事件。</para>
/// <para>★ r261 版式：三条带（头部固定 / 主体可滚 / 底栏固定），字段按「标签：值」排成两列。
/// 裁决逻辑一行没动 —— 改版式不要顺手改 DecideAsync。</para>
/// </summary>
public partial class BoardDecisionFullScreenWindow : Window, IGlassSurface
{
    readonly List<BoardForcePrompt> _prompts = new();
    int _index;
    bool _busy;
    ReminderSettings? _style;
    string? _tag;

    /// <summary>诊断 / 截图专用：拿一份假单子把版式排出来（不查台账、也不进裁决链）。</summary>
    BoardChangeOrder? _diagOrder;

    /// <summary>底栏那条固定说明：只在「稍后处理」可用时才有意义。</summary>
    const string LaterHintText = "「稍后处理」不算裁决：不改内容、不通知教师机，这条仍留在待办里，30 分钟内不再全屏提醒。";

    public BoardDecisionFullScreenWindow()
    {
        InitializeComponent();

        // ★ 停止播报小胶囊（r264）：语音在这张卡弹出来之前就开始念了，
        //   这里是最该有「按停」的位置。控件自己是三态的，没在播报时会自动 Collapsed。
        try
        {
            var chip = new Controls.VoiceStopChip();
            ChipHost.Children.Add(chip);
        }
        catch { /* 语音条坏了也不能影响裁决 */ }

        // 与 FullScreenReminderWindow 同样手动铺满：ShowActivated=false + Maximized 会抛异常。
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        UpdateCardWidth();
        SizeChanged += (_, _) => UpdateCardWidth();

        GlassChrome.Prepare(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            _ = DecideAsync(null);   // Esc = 稍后再说，不是裁决
        };

        // 「稍后处理」是真正的按钮，但单独一组、走文字键：
        // 它和「忽略」差得远 —— 忽略是终态要写回执，它只是"还没定主意，先留着"。
        BtnLater.Click += (_, _) => _ = DecideAsync(null);
    }

    /// <summary>
    /// 卡片宽度按屏宽取 68%，夹在 1040~1280 之间。
    /// <para>★ 只靠 MinWidth 的话，1920 的屏上卡片只占一半，像一张小纸片；只靠 MaxWidth 的话，
    /// 一条两行的作业会把卡片缩到内容宽。教室大屏要把「这条要我处理」撑出来。</para>
    /// </summary>
    void UpdateCardWidth()
    {
        if (Card == null) return;
        double screen = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(screen) || screen <= 0) return;
        Card.Width = Math.Clamp(screen * 0.68, 1040, 1280);
    }

    /// <summary>
    /// r258：无条件收起全屏（不裁决、不写回执、不改内容）。
    /// <para>★ 这是兜底出口：窗口无边框铺满 + Topmost，卡住时屏幕上没有别的可点，
    /// 收起后单子仍在台账，右下角小卡会继续提醒。</para>
    /// </summary>
    private void BtnCloseFullScreen_Click(object sender, RoutedEventArgs e)
    {
        try { Close(); } catch { }
    }

    /// <summary>诊断：这扇窗上有没有那个「× 收起」兜底出口。</summary>
    internal bool DiagHasEscapeHatch => BtnCloseFullScreen != null && BtnCloseFullScreen.IsVisible;

    /// <summary>诊断：直接点一次兜底出口（走真实 Click）。</summary>
    internal void DiagClickEscapeHatch()
        => BtnCloseFullScreen?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>诊断：字段表里排出来几行（0 = 走的是整段兜底）。</summary>
    internal int DiagFieldRowCount => FieldsHost?.Children.Count ?? 0;

    /// <summary>诊断：标签列 / 值列各自的字号（验证「值比标签高一档」的层次）。</summary>
    internal (double Label, double Value) DiagFieldFontSizes
    {
        get
        {
            if (FieldsHost?.Children.Count is not > 0) return (0, 0);
            if (FieldsHost.Children[0] is not Grid g || g.Children.Count < 2) return (0, 0);
            double k = (g.Children[0] as TextBlock)?.FontSize ?? 0;
            double v = (g.Children[1] as TextBlock)?.FontSize ?? 0;
            return (k, v);
        }
    }

    /// <summary>诊断：整段兜底（老消息）在用时返回 true。</summary>
    internal bool DiagUsingPlainFallback => TxtTitle?.Visibility == Visibility.Visible;

    /// <summary>
    /// 诊断 / 截图：用一份假单子把新版式排出来。
    /// <para>★ 只走展示：不查台账（FindRecord 查不到会让 RenderCurrent 以为「已被别处处理」直接关窗），
    /// 也不改任何裁决逻辑 —— _diagOrder 非空时那几处判定才放宽。</para>
    /// </summary>
    internal void DiagShowSample(BoardChangeOrder o, string text, string? tag = null,
                                 int totalPrompts = 1, ReminderSettings? style = null)
    {
        _diagOrder = o;
        var list = new List<BoardForcePrompt>
        {
            new() { MsgId = "__diag-sample-0__", Text = text, WaitDecision = true }
        };
        for (int i = 1; i < Math.Max(1, totalPrompts); i++)
            list.Add(new BoardForcePrompt { MsgId = "__diag-sample-" + i + "__", Text = text, WaitDecision = true });
        ShowDecision(list, style, tag ?? "班级信息 · 待裁决");
    }

    /// <summary>诊断 / 截图：把遮罩换成实色 —— 截图工具按位图抓，半透明铺底会拍成一片黑。</summary>
    internal void DiagOpaqueBackdrop()
        => Root.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1B, 0x25, 0x30));

    /// <summary>首次显示一组待裁决强提醒。</summary>
    public void ShowDecision(IEnumerable<BoardForcePrompt> prompts, ReminderSettings? style = null, string? tag = null)
    {
        _style = style;
        _tag = tag;
        _prompts.Clear();
        AddPrompts(prompts);
        _index = 0;
        ApplyStyle();

        if (_prompts.Count == 0) { Close(); return; }
        if (!IsVisible) Show();
        Activate();
        RenderCurrent();
    }

    /// <summary>窗口已经开着又来了新强提醒：追加到队尾，不重开窗口。</summary>
    public void Append(IEnumerable<BoardForcePrompt> prompts)
    {
        int before = _prompts.Count;
        AddPrompts(prompts);
        if (_prompts.Count == before) return;
        if (!IsVisible) Show();
        ApplyStyle();
        RenderCurrent();
    }

    void AddPrompts(IEnumerable<BoardForcePrompt> prompts)
    {
        foreach (var p in prompts ?? Enumerable.Empty<BoardForcePrompt>())
        {
            if (p == null || string.IsNullOrWhiteSpace(p.MsgId) || string.IsNullOrWhiteSpace(p.Text)) continue;
            if (_prompts.Any(x => x.MsgId == p.MsgId)) continue;
            _prompts.Add(p);
        }
    }

    // ───────────────────────── 配色 / 字号 ─────────────────────────

    void ApplyStyle()
    {
        try
        {
            var st = ReminderVisualStyle.From(_style);
            double fs = st.FontScale;

            Card.Background = st.CardBrush;
            Card.BorderBrush = st.BorderBrush;

            // 头部：标签用「字色淡填充」，类型用更淡的一档；分隔线一律字色的淡版
            // 标签是「待裁决」的警示色：浅底上用暖黄（和设计稿一致），深底上退回字色淡填充 ——
            // 一律用 AccentFill 的话，白底上会变成一块灰药丸，看不出「有事要处理」。
            if (st.IsDark)
            {
                TagBorder.Background = st.AccentFill;
                TagBorder.BorderBrush = st.AccentBorder;
                TxtTag.Foreground = st.TextBrush();
            }
            else
            {
                TagBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xF3, 0xCD));
                TagBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xC2, 0x5A));
                TxtTag.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x61, 0x00));
            }
            TxtTag.FontSize = Math.Clamp(18 * fs, 14, 30);

            EntBorder.Background = st.TextBrush(0.10);
            EntBorder.BorderBrush = st.TextBrush(0.22);
            TxtEntity.Foreground = st.TextBrush(0.88);
            TxtEntity.FontSize = Math.Clamp(16 * fs, 12, 26);

            // ★ 顶栏 / 底栏都不画线、不铺底色：它们是这张卡的上半截和下半截，
            //   加一条发丝线或 3% 淡填充都会被看成「卡里又切了一块板 / 一条阴影」（用户实测两次）。
            FootBand.Background = System.Windows.Media.Brushes.Transparent;

            TxtIndex.Foreground = st.TextBrush(0.55);
            TxtIndex.FontSize = Math.Clamp(16 * fs, 12, 24);

            StyleSoftButton(BtnCloseFullScreen, st, Math.Clamp(16 * fs, 12, 24));

            // 元信息：发送人比时间显眼一档，剩下的统一「次要」
            TxtMetaWho.Foreground = st.TextBrush(0.92);
            TxtMetaWho.FontSize = Math.Clamp(18 * fs, 13, 28);
            TxtMetaRole.Foreground = st.TextBrush(0.55);
            TxtMetaRole.FontSize = Math.Clamp(16 * fs, 11, 24);
            TxtMetaTime.Foreground = st.TextBrush(0.55);
            TxtMetaTime.FontSize = Math.Clamp(16 * fs, 11, 24);
            TxtMetaTarget.Foreground = st.TextBrush(0.55);
            TxtMetaTarget.FontSize = Math.Clamp(16 * fs, 11, 24);
            MetaSep1.Background = st.TextBrush(0.16);
            MetaSep2.Background = st.TextBrush(0.16);

            double titleSize = Math.Clamp(36 * fs, 22, 54);
            TxtTitle.Foreground = st.TextBrush();
            TxtTitle.FontSize = titleSize;
            TxtTitle.LineHeight = titleSize * 1.42;

            TxtDetail.Foreground = st.TextBrush(0.55);
            TxtDetail.FontSize = Math.Clamp(16 * fs, 11, 24);

            // 推荐条同理：浅底走「浅蓝 + 主色竖条」（一眼认出这是推荐），深底走字色淡填充
            if (st.IsDark)
            {
                RecBand.Background = st.TextBrush(0.14);
                RecBand.BorderBrush = st.TextBrush(0.60);
                TxtRecMark.Foreground = st.TextBrush(0.95);
                TxtRecSay.Foreground = st.TextBrush(0.88);
            }
            else
            {
                RecBand.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0xEF, 0xF9));
                RecBand.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3));
                TxtRecMark.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x4F, 0xA3));
                TxtRecSay.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x14, 0x3A, 0x7A));
            }
            TxtRecMark.FontSize = Math.Clamp(18 * fs, 12, 26);
            TxtRecSay.FontSize = Math.Clamp(18 * fs, 12, 26);
            TxtRecSay.LineHeight = Math.Clamp(18 * fs, 12, 26) * 1.55;

            BtnLater.Foreground = st.TextBrush(0.55);
            BtnLater.FontSize = Math.Clamp(18 * fs, 12, 26);
            TxtEsc.Foreground = st.TextBrush(0.45);
            TxtEsc.FontSize = Math.Clamp(14 * fs, 10, 20);

            TxtLaterHint.Foreground = st.TextBrush(0.55);
            TxtLaterHint.FontSize = Math.Clamp(15 * fs, 10, 22);
            TxtStatus.Foreground = st.TextBrush(0.62);
            TxtStatus.FontSize = Math.Clamp(15 * fs, 10, 22);

            RebuildProgressDots(st);
            ApplyGlass();
        }
        catch
        {
            // 配色坏了也要能裁决，不让提醒本身失效。
        }
    }

    /// <summary>次级按钮（收起 / 稍后处理）：底色描边都跟字色走，四套提醒配色下都不突兀。</summary>
    static void StyleSoftButton(Wpf.Button b, ReminderVisualStyle st, double fontSize)
    {
        if (b == null) return;
        b.FontSize = fontSize;
        b.Foreground = st.TextBrush(0.72);
        b.Background = st.TextBrush(0.05);
        b.BorderBrush = st.TextBrush(0.26);
    }

    void RebuildProgressDots(ReminderVisualStyle st)
    {
        if (ProgDots == null) return;
        ProgDots.Children.Clear();
        int total = Math.Min(_prompts.Count, 8);       // 再多就不画了，靠「N / M」文字就够
        if (total <= 1) return;                         // 只有一条：文案已经说明白了，点纯噪音
        var dim = st.TextBrush(0.18);
        var on = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        for (int i = 0; i < total; i++)
        {
            ProgDots.Children.Add(new Border
            {
                Width = 24,
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 6, 0),
                Background = i == _index ? on : dim,
            });
        }
    }

    // ───────────────────────── 渲染 ─────────────────────────

    void RenderCurrent()
    {
        // ★ r258：先把「已经被别处处理掉」的条目跳过。
        //   出事路径就是这里：右下角小卡先裁了同一条，大屏还举着它，
        //   之后每一颗键都失败（记录已是终态），而全屏窗没有可见的关闭入口。
        if (_diagOrder == null)
        {
            while (_index < _prompts.Count && !IsStillActionable(_prompts[_index].MsgId)) _index++;
            if (_index >= _prompts.Count) { Close(); return; }
        }

        var p = _prompts[_index];
        TxtTag.Text = string.IsNullOrWhiteSpace(_tag) ? "班级信息 · 待裁决" : _tag!;
        // 只有一条时不摆「第 1 / 1 条」—— 它不提供任何信息，只占地方
        TxtIndex.Text = $"第 {_index + 1} / {_prompts.Count} 条";
        TxtIndex.Visibility = _prompts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SetStatus("");
        TxtLaterHint.Text = LaterHintText;
        TxtLaterHint.Visibility = Visibility.Visible;
        TxtDetail.Text = "请直接在下方选择处理方式。";
        LaterBar.Visibility = Visibility.Visible;
        RecBand.Visibility = Visibility.Collapsed;
        ActionBar.Children.Clear();
        RebuildProgressDots(ReminderVisualStyle.From(_style));

        var rec = BoardSyncService.FindRecord(p.MsgId);
        var o = _diagOrder ?? rec?.Order;
        RenderContent(p, o);
        if (o != null) RenderMeta(o);
        else MetaRow.Visibility = Visibility.Collapsed;

        if (_diagOrder == null && (rec == null || o == null || rec.IsTerminal ||
            rec.Direction != BoardSyncConsts.DirIn || !UserSession.IsStudent))
        {
            LaterBar.Visibility = Visibility.Collapsed;   // 已经不能再延期，就别摆这个入口
            TxtLaterHint.Visibility = Visibility.Collapsed;
            SetStatus("当前身份或记录状态不允许直接裁决，已保留在消息台账里。");
            return;
        }

        // 「另加一条」是推荐项：只有真有这个选项（不是删除类单子）才说。
        bool hasAppend = BoardSyncConsts.DecisionsFor(o.Op)
            .Contains(BoardSyncConsts.DecAppend, StringComparer.Ordinal);
        if (hasAppend)
        {
            TxtRecMark.Text = "★ 推荐";
            TxtRecSay.Text = o.IsWeeklyDuty && o.DutyCellPatch
                // 整周逐格覆盖：说「另加一条」会被当成往值日表里再加一份，说清只动这几格
                ? "「另加一条」只把表里填过的格子写进教室机，没填的格子不动。"
                : "「另加一条」：教室里原来那条留着，另加一条新的，两条都在。";
            RecBand.Visibility = Visibility.Visible;
        }

        foreach (string d in BoardSyncConsts.DecisionsFor(o.Op))
        {
            bool needTarget = !o.IsWeeklyDuty && d is BoardSyncConsts.DecReplace or BoardSyncConsts.DecDelete;
            bool canTarget = !needTarget || BoardSyncService.LocalHasItem(o.Entity, o.ItemId);
            bool rec2 = d == BoardSyncConsts.DecAppend;
            string label = o.IsWeeklyDuty
                ? BoardSyncConsts.WeeklyDecisionName(d, o.DutyCellPatch)
                : BoardSyncConsts.DecisionName(d);
            if (rec2) label = BoardSyncConsts.RecommendedMark + label;
            string tip = !canTarget
                ? "未找到教室机目标条目，请到「信息管理 → 消息台账」现场指定目标。"
                : o.IsWeeklyDuty
                    ? BoardSyncConsts.WeeklyDecisionTip(d, o.DutyCellPatch)
                    : BoardSyncConsts.DecisionTip(d);
            AddButton(label, d, canTarget, tip, primary: rec2);
        }
    }

    /// <summary>
    /// 正文排版：ForceText 的真实格式是「实体名\n标签：值\n标签：值…」（整周值日则是「周一：…」），
    /// 按「：」切成标签列 / 值列。老消息没有 ForceText 会回退成一行 Summary，那种就整段 36 号。
    /// </summary>
    void RenderContent(BoardForcePrompt p, BoardChangeOrder? o)
    {
        var raw = (p.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = raw.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        string entity = "";
        var rows = new List<(string Key, string Value)>();

        // 单行 = 老消息的摘要（没有 ForceText 时回退到 Summary）：整段念，别去猜标签。
        // ★ 不能拿「有冒号就当字段」判：摘要里本来就有「新增 作业公示：语文：…」这种写法，
        //   一刀切下去会排出一行「（空标签）语文：…」，比整段还难看。
        if (lines.Count > 1)
        {
        // 第一行没有「：」且不长 → 它是实体名（ComposeFullText 的第一行就是 EntityName）
        int from = 0;
        if (!lines[0].Contains('：') && !lines[0].Contains(':') && lines[0].Length <= 14)
        {
            entity = lines[0];
            from = 1;
        }
        for (int i = from; i < lines.Count; i++)
        {
            string line = lines[i];
            int cut = line.IndexOfAny(new[] { '：', ':' });
            if (cut > 0 && cut <= 12)
            {
                rows.Add((line[..cut].Trim(), line[(cut + 1)..].Trim()));
            }
            else if (rows.Count > 0)
            {
                // 没有标签的续行（正文里本来就换行）并到上一格，别被拆成两行
                var last = rows[^1];
                rows[^1] = (last.Key, (last.Value + "\n" + line).Trim());
            }
            else
            {
                rows.Add(("", line));
            }
        }
        }

        // 类型标签：实体名 + 操作（新增 / 修改、删除、撤回）
        string ent = entity;
        if (!string.IsNullOrWhiteSpace(ent) && o != null)
            ent = ent + " · " + BoardSyncConsts.OpName(o.Op);
        TxtEntity.Text = ent ?? "";
        EntBorder.Visibility = string.IsNullOrWhiteSpace(ent) ? Visibility.Collapsed : Visibility.Visible;

        FieldsHost.Children.Clear();
        var st = ReminderVisualStyle.From(_style);
        double fs = st.FontScale;

        // 行数多（整周值日十几行）就不摆「第一行最大」的层级：那种单子每行地位一样，
        // 第一行顶到 36 号只会把别人压小，反而更难扫。
        bool flat = rows.Count >= 4;
        double valueSize = Math.Clamp((flat ? 26 : 30) * fs, 16, 44);
        double firstSize = Math.Clamp(36 * fs, 20, 54);

        for (int i = 0; i < rows.Count; i++)
        {
            var (k, v) = rows[i];
            bool first = i == 0 && !flat;
            var g = new Grid { Margin = new Thickness(0, 0, 0, i == rows.Count - 1 ? 0 : 16) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock
            {
                Text = k,
                FontSize = Math.Clamp(17 * fs, 11, 26),
                Foreground = st.TextBrush(0.50),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, first ? 10 : 7, 12, 0),
                TextWrapping = TextWrapping.NoWrap,
                FontWeight = FontWeights.Normal,
            };

            var value = new TextBlock
            {
                Text = v,
                FontSize = first ? firstSize : valueSize,
                FontWeight = first ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = first ? st.TextBrush() : st.TextBrush(0.86),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = (first ? firstSize : valueSize) * (first ? 1.42 : 1.55),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(label, 0);
            Grid.SetColumn(value, 1);
            g.Children.Add(label);
            g.Children.Add(value);
            FieldsHost.Children.Add(g);
        }

        // 一行都没有 → 整段兜底；有行时把整段藏掉，别让同样的话出现两遍
        bool plain = rows.Count == 0;
        TxtTitle.Text = raw;
        TxtTitle.Visibility = plain ? Visibility.Visible : Visibility.Collapsed;
        FieldsHost.Visibility = plain ? Visibility.Collapsed : Visibility.Visible;
        TxtDetail.Margin = plain ? new Thickness(0, 22, 0, 0) : new Thickness(0, 26, 0, 0);
    }

    /// <summary>发送人 / 时间 / 目标条目。没有台账记录（老单 / 手工构造）时整行不显示。</summary>
    void RenderMeta(BoardChangeOrder o)
    {
        string who = (o.Sender ?? "").Trim();
        string role = (o.SenderRole ?? "").Trim();
        if (role is "Teacher" or "teacher") role = "教师";
        else if (role is "Admin" or "admin") role = "管理员";
        else if (role is "Student" or "student") role = "学生";

        TxtMetaWho.Text = string.IsNullOrWhiteSpace(who) ? "未知发送人" : who;
        TxtMetaRole.Text = role;
        TxtMetaRole.Visibility = string.IsNullOrWhiteSpace(role) ? Visibility.Collapsed : Visibility.Visible;

        string when = o.CreatedAt == default(DateTime)
            ? ""
            : o.CreatedAt.ToString("MM-dd HH:mm") + " 发出";
        TxtMetaTime.Text = when;
        TxtMetaTime.Visibility = string.IsNullOrWhiteSpace(when) ? Visibility.Collapsed : Visibility.Visible;
        MetaSep1.Visibility = string.IsNullOrWhiteSpace(when) ? Visibility.Collapsed : Visibility.Visible;

        // 新增 / 删除：把「要动的是哪一条」摆出来，别让人凭记忆猜
        string target = "";
        string t = (o.TargetText ?? "").Trim().Replace("\n", " ");
        if (t.Length > 0 && o.Op is BoardSyncConsts.OpDelete or BoardSyncConsts.OpUpsert)
            target = (o.Op == BoardSyncConsts.OpDelete ? "将删除：" : "将替换：")
                     + (t.Length > 40 ? t[..40] + "…" : t);

        TxtMetaTarget.Text = target;
        TxtMetaTarget.Visibility = string.IsNullOrWhiteSpace(target) ? Visibility.Collapsed : Visibility.Visible;
        MetaSep2.Visibility = string.IsNullOrWhiteSpace(target) ? Visibility.Collapsed : Visibility.Visible;

        MetaRow.Visibility = Visibility.Visible;
    }

    /// <summary>加一颗裁决键。推荐项走实心主色，其余走描边 —— 配色从提醒样式推，四套预设都能看。</summary>
    void AddButton(string label, string? decision, bool enabled, string tip, bool primary)
    {
        var st = ReminderVisualStyle.From(_style);
        double fs = st.FontScale;
        var btn = new Wpf.Button
        {
            Content = label,
            Tag = decision,
            IsEnabled = enabled,
            ToolTip = tip,
            Style = (Style)FindResource("DecisionButtonBase"),
            FontSize = Math.Clamp(21 * fs, 14, 30),
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Medium,
            Padding = new Thickness(28, 14, 28, 14),
            MinWidth = 168,
            Margin = new Thickness(0, 0, 12, 0),
        };
        if (primary)
        {
            btn.Background = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
            btn.BorderBrush = (System.Windows.Media.Brush)FindResource("PrimaryDarkBrush");
            btn.Foreground = System.Windows.Media.Brushes.White;
        }
        else
        {
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = st.TextBrush(0.28);
            btn.Foreground = st.TextBrush(0.92);
        }
        btn.Click += (_, _) => _ = DecideAsync(decision);
        ActionBar.Children.Add(btn);
    }

    void SetActionsEnabled(bool enabled)
    {
        foreach (var child in ActionBar.Children.OfType<Wpf.Button>()) child.IsEnabled = enabled;
    }

    /// <summary>状态行只在有话说的时候出现，别让底栏常年多一行空白。</summary>
    void SetStatus(string text)
    {
        TxtStatus.Text = text ?? "";
        TxtStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>这条收件还值不值得在这扇窗里裁决（已经被别处裁掉 / 撤回 / 找不到 → 不值得）。</summary>
    static bool IsStillActionable(string msgId)
    {
        try
        {
            var r = BoardSyncService.FindRecord(msgId);
            return r != null && !r.IsTerminal;
        }
        catch { return false; }
    }

    async Task DecideAsync(string? decision)
    {
        if (_busy || _index >= _prompts.Count) return;
        _busy = true;
        SetActionsEnabled(false);
        string msgId = _prompts[_index].MsgId;
        SetStatus(decision == null ? "正在记录，稍后处理…" : "正在应用…");

        bool ok = false;
        try
        {
            if (decision == null)
            {
                ok = await Task.Run(() => BoardSyncService.DeferPrompt(msgId));
                if (!ok && !IsStillActionable(msgId))
                {
                    // 不是「不能延期」，而是这条早被别人处理掉了：当作完成，往下走
                    ok = true;
                    SetStatus("这条已经在别处处理过了，跳过。");
                }
                else SetStatus(ok
                    ? "已稍后处理：没做裁决，内容未改动、也没通知教师机；这条仍是待处理，30 分钟内不再全屏提醒，核实完随时来裁决。"
                    : "这条已经不能再延期。");
            }
            else
            {
                var res = await Task.Run(() => BoardSyncService.Apply(msgId, decision));
                ok = res.Ok;
                if (!ok && !IsStillActionable(msgId))
                {
                    ok = true;
                    SetStatus("这条已经在别处处理过了，跳过。");
                }
                else SetStatus(res.Ok ? "✔ " + res.Message : "❌ " + res.Message);
                if (ok && decision is not (BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep))
                    RaiseContentChanged();
            }
        }
        catch (Exception ex)
        {
            SetStatus("处理失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            if (ok)
            {
                // 大屏把这条裁掉了 → 右下角提示卡上的「待确认 N 条」要跟着减。
                // 提示卡自己收不到裁决事件，只能由这里叫醒它按台账重算（减到 0 会自己收起）。
                BoardSyncNotifier.RefreshPopup();
                await Task.Delay(700);
                _index++;
                if (_index >= _prompts.Count) Close(); else RenderCurrent();
            }
            else
            {
                SetActionsEnabled(true);
            }
        }
    }

    static void RaiseContentChanged()
    {
        AppEvents.RaiseDutyChanged();
        AppEvents.RaiseNotificationChanged();
        AppEvents.RaiseBackdropChanged();
    }

    /// <summary>设置页改了透明度 / 配色 / 字号：已经举着的那扇窗要跟着变。</summary>
    public void ApplyGlass(ScheduleCore.Models.AppSettings? settings = null)
        => GlassBrush.Apply(Card, settings);
}
