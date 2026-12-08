using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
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
/// </summary>
public partial class BoardDecisionFullScreenWindow : Window, IGlassSurface
{
    readonly List<BoardForcePrompt> _prompts = new();
    int _index;
    bool _busy;
    ReminderSettings? _style;
    string? _tag;

    public BoardDecisionFullScreenWindow()
    {
        InitializeComponent();

        // 与 FullScreenReminderWindow 同样手动铺满：ShowActivated=false + Maximized 会抛异常。
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        GlassChrome.Prepare(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            _ = DecideAsync(null);   // Esc = 稍后再说，不是裁决
        };

        // 「稍后处理」是真正的按钮（恢复 r241 前的可见性），但单独一组、走次级样式：
        // 它和「忽略」差得远 —— 忽略是终态要写回执，它只是"还没定主意，先留着"。
        BtnLater.Click += (_, _) => _ = DecideAsync(null);
    }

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

    void ApplyStyle()
    {
        try
        {
            var st = ReminderVisualStyle.From(_style);
            Card.Background = st.CardBrush;
            Card.BorderBrush = st.BorderBrush;
            TxtTitle.Foreground = st.TextBrush();
            TxtDetail.Foreground = st.TextBrush(0.82);
            TxtIndex.Foreground = st.TextBrush(0.55);
            TxtStatus.Foreground = st.TextBrush(0.82);
            TagBorder.Background = st.AccentFill;
            TagBorder.BorderBrush = st.AccentBorder;
            TxtTag.Foreground = st.TextBrush();

            double fs = st.FontScale;
            TxtTitle.FontSize = Math.Clamp(42 * fs, 28, 64);
            TxtDetail.FontSize = Math.Clamp(20 * fs, 14, 32);
            TxtTag.FontSize = Math.Clamp(22 * fs, 16, 34);
            TxtIndex.FontSize = Math.Clamp(16 * fs, 12, 24);
            TxtStatus.FontSize = Math.Clamp(16 * fs, 12, 24);
            TxtLaterHint.FontSize = Math.Clamp(16 * fs, 12, 24);
            BtnLater.FontSize = Math.Clamp(16 * fs, 12, 24);
            ApplyGlass();
        }
        catch
        {
            // 配色坏了也要能裁决，不让提醒本身失效。
        }
    }

    void RenderCurrent()
    {
        if (_index >= _prompts.Count) { Close(); return; }

        var p = _prompts[_index];
        TxtTag.Text = string.IsNullOrWhiteSpace(_tag) ? "班级信息 · 等待处理" : _tag!;
        TxtTitle.Text = p.Text;
        TxtDetail.Text = "请直接在下方选择处理方式。";
        TxtIndex.Text = $"第 {_index + 1} / {_prompts.Count} 条";
        TxtStatus.Text = "";
        LaterBar.Visibility = Visibility.Visible;
        ActionBar.Children.Clear();

        var rec = BoardSyncService.FindRecord(p.MsgId);
        var o = rec?.Order;
        if (rec == null || o == null || rec.IsTerminal ||
            rec.Direction != BoardSyncConsts.DirIn || !UserSession.IsStudent)
        {
            LaterBar.Visibility = Visibility.Collapsed;   // 已经不能再延期，就别摆这个入口
            TxtStatus.Text = "当前身份或记录状态不允许直接裁决，已保留在消息台账里。";
            return;
        }

        // 「另加一条」是推荐项：只有真有这个选项（不是删除类单子）才说。
        bool hasAppend = BoardSyncConsts.DecisionsFor(o.Op)
            .Contains(BoardSyncConsts.DecAppend, StringComparer.Ordinal);
        if (hasAppend)
            TxtDetail.Text = o.IsWeeklyDuty && o.DutyCellPatch
                // 整周逐格覆盖：说「另加一条」会被当成往值日表里再加一份，说清只动这几格
                ? "请直接在下方选择处理方式。★ 是推荐项：只把表里填过的格子写进教室机，没填的格子不动。"
                : "请直接在下方选择处理方式。★ 是推荐项：教室里原来那条留着，另加一条新的，两条都在。";
        TxtDetail.Text += "\n拿不准就选下面「稍后处理」——它不算裁决，消息仍然留着。";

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
            AddButton(label, d, canTarget, tip);
        }
    }

    void AddButton(string label, string? decision, bool enabled, string tip)
    {
        var btn = new Wpf.Button
        {
            Content = label,
            Tag = decision,
            IsEnabled = enabled,
            ToolTip = tip,
            FontSize = 18,
            Padding = new Thickness(18, 10, 18, 10),
            Margin = new Thickness(0, 0, 12, 0),
            MinWidth = 148,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            Background = decision == BoardSyncConsts.DecAppend
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xF1, 0xFF))
                : System.Windows.Media.Brushes.White
        };
        btn.Click += (_, _) => _ = DecideAsync(decision);
        ActionBar.Children.Add(btn);
    }

    void SetActionsEnabled(bool enabled)
    {
        foreach (var child in ActionBar.Children.OfType<Wpf.Button>()) child.IsEnabled = enabled;
    }

    async Task DecideAsync(string? decision)
    {
        if (_busy || _index >= _prompts.Count) return;
        _busy = true;
        SetActionsEnabled(false);
        string msgId = _prompts[_index].MsgId;
        TxtStatus.Text = decision == null ? "正在记录，稍后处理…" : "正在应用…";

        bool ok = false;
        try
        {
            if (decision == null)
            {
                ok = await Task.Run(() => BoardSyncService.DeferPrompt(msgId));
                TxtStatus.Text = ok
                    ? "已稍后处理：没做裁决，内容未改动、也没通知教师机；这条仍是待处理，30 分钟内不再全屏提醒，核实完随时来裁决。"
                    : "这条已经不能再延期。";
            }
            else
            {
                var res = await Task.Run(() => BoardSyncService.Apply(msgId, decision));
                ok = res.Ok;
                TxtStatus.Text = res.Ok ? "✔ " + res.Message : "❌ " + res.Message;
                if (res.Ok && decision is not (BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep))
                    RaiseContentChanged();
            }
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "处理失败：" + ex.Message;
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

    public void ApplyGlass(ScheduleCore.Models.AppSettings? settings = null)
        => GlassBrush.Apply(Card, settings);
}
