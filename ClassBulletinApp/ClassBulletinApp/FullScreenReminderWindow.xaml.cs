using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Models;

namespace ClassBulletinApp;

/// <summary>
/// 课表变化 / 班级信息「全屏提示」窗：整屏压暗 + 左对齐大字卡片，
/// <c>seconds</c> 秒后自动关闭，点任意处也能关。
/// <para>r285 版式重排：参照全屏裁决窗拆成「头部 / 主体 / 底栏」三条带，
/// 详情按「；」拆成变更条目（左时段 + 右内容），引导语单独成条；解析失败回退整段原文，信息不丢。</para>
/// <para>与 <see cref="ReminderPopup"/>（顶部小窗）二选一，由「提醒设置 → 课表变化提醒」决定。</para>
/// <para>★ 用 <c>ShowActivated=False</c>：教室屏上弹提醒不该把焦点从正在用的软件里抢走。</para>
/// </summary>
public partial class FullScreenReminderWindow : Window, IGlassSurface
{
    private DispatcherTimer? _closeTimer;

    public FullScreenReminderWindow()
    {
        InitializeComponent();

        // 全屏：WPF 不允许「ShowActivated=false + WindowState=Maximized」同时出现（会抛异常关闭窗口），
        // 所以这里手动按主屏尺寸铺满，效果一样（含任务栏区域）。
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        GlassChrome.Prepare(this);
    }

    // ---------- 详情拆条（纯逻辑，诊断可单独断言） ----------

    /// <summary>一条变更：左边的时段/范围标签 + 右边的变更内容。</summary>
    internal sealed class ChangeRow
    {
        public string Key { get; init; } = "";
        public string Value { get; init; } = "";
    }

    /// <summary>一条详情拆条后的结果：变更行 + 引导语（可能为空）。</summary>
    internal sealed class ParsedDetail
    {
        public List<ChangeRow> Rows { get; } = new();
        public string Guide { get; set; } = "";
        public string Meta { get; set; } = "";
        /// <summary>变更行不足 2 行时不拆条，用整段原文显示（一条变更拆成条反而更乱）。</summary>
        public bool ShouldSplit => Rows.Count >= 2;
    }

    /// <summary>
    /// 把 "第3节 数学 → 英语；第5节 体育 → 数学\n请…确认后应用。" 拆成两条变更 + 一句引导。
    /// <para>★ 只认 informativeness 高的条目：含「→ / 改为 / 调整 / 新增 / 换」等变更词才拆；
    /// 拆不出 2 条以上的自由文本一律回退原文，绝不为排版丢信息。</para>
    /// <para>末句「请…确认 / 请…注意 / 请…查看」等引导语单独摘出，放到左侧竖条里。</para>
    /// </summary>
    internal static ParsedDetail ParseDetail(string? detail)
    {
        var result = new ParsedDetail();
        if (string.IsNullOrWhiteSpace(detail)) return result;

        // 按换行切开：末行常是「请…」引导语
        var lines = detail!.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var pieces = new List<string>();
        foreach (var line in lines)
        {
            // 一段里可能有多条，用「；/ ;」再切；末尾的「等 N 处」不是独立条目，粘回上一条
            var segs = line.Split(new[] { '；', ';' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (segs.Count == 0) continue;
            if (segs[segs.Count - 1].StartsWith("等 ", StringComparison.Ordinal) && pieces.Count > 0)
                pieces[pieces.Count - 1] += "　" + segs[segs.Count - 1];
            else
                pieces.AddRange(segs);
        }

        foreach (var piece in pieces)
        {
            // 引导语：以「请 / 请电教 / 请老师」开头，或明显是收尾说明
            if (IsGuide(piece)) { result.Guide = piece; continue; }
            // 元信息：教师机发来 / 来自 xxx（不进变更列表）
            if (piece.StartsWith("教师机发来", StringComparison.Ordinal) ||
                piece.StartsWith("来自", StringComparison.Ordinal))
            { result.Meta = piece; continue; }

            var row = SplitRow(piece);
            if (row != null) result.Rows.Add(row);
        }

        // 拆条失败：把原文留在 Guide 之前的位置由调用方显示 TxtDetail
        return result;
    }

    private static bool IsGuide(string s)
        => s.StartsWith("请", StringComparison.Ordinal) ||
           s.StartsWith("麻烦", StringComparison.Ordinal) ||
           s.StartsWith("注意", StringComparison.Ordinal);

    private static ChangeRow? SplitRow(string piece)
    {
        // 必须含变更信号才拆；纯陈述句（「今天下午开会」）不拆条
        bool informative = piece.Contains("→", StringComparison.Ordinal) ||
                           piece.Contains("⇒", StringComparison.Ordinal) ||
                           piece.Contains("改为", StringComparison.Ordinal) ||
                           piece.Contains("调整", StringComparison.Ordinal) ||
                           piece.Contains("新增", StringComparison.Ordinal) ||
                           piece.Contains("换成", StringComparison.Ordinal) ||
                           piece.Contains("改上", StringComparison.Ordinal);
        if (!informative) return null;

        string key, value;
        // 优先用箭头/「改为」做切点，把前面的时段当标签
        int arrow = piece.IndexOf("→", StringComparison.Ordinal);
        if (arrow < 0) arrow = piece.IndexOf("⇒", StringComparison.Ordinal);
        if (arrow >= 0)
        {
            // "第3节 数学 → 英语" → 标签「第3节」值「数学 → 英语」
            var head = piece.Substring(0, arrow).Trim();
            var sp = head.LastIndexOf(' ');
            if (sp > 0 && sp < head.Length - 1)
            {
                key = head.Substring(0, sp).Trim();
                value = head.Substring(sp + 1).Trim() + " → " + piece.Substring(arrow + 1).Trim();
            }
            else { key = ""; value = piece; }
        }
        else
        {
            // "第7节 新增 音乐" → 标签「第7节」值「新增 音乐」
            var sp = piece.IndexOf(' ');
            if (sp > 0 && sp < piece.Length - 1)
            {
                key = piece.Substring(0, sp).Trim();
                value = piece.Substring(sp + 1).Trim();
            }
            else { key = ""; value = piece; }
        }
        return new ChangeRow { Key = key, Value = value };
    }

    // ---------- 显示 ----------

    /// <summary>显示提示；重复调用会重置自动关闭的倒计时。</summary>
    /// <param name="style">外观来源（与顶部小窗共用同一套风格）；null = 经典白。</param>
    /// <param name="tag">头部那枚小标签的文字；空 = 沿用「课表有变化」。</param>
    public void ShowReminder(string title, string detail, int seconds, ReminderSettings? style = null, string? tag = null)
    {
        ApplyStyle(style);

        TxtTag.Text = string.IsNullOrWhiteSpace(tag) ? "课表有变化" : tag!;
        TxtTitle.Text = title ?? "";

        // 详情拆条：能拆出 ≥2 条变更就走结构化排版，否则回退整段原文（一条变更拆条更乱）
        var parsed = ParseDetail(detail);
        ChangeHost.Children.Clear();
        if (parsed.ShouldSplit)
        {
            TxtDetail.Visibility = Visibility.Collapsed;
            foreach (var row in parsed.Rows)
                ChangeHost.Children.Add(BuildChangeRow(row));
        }
        else
        {
            ChangeHost.Children.Clear();
            TxtDetail.Text = detail ?? "";
            TxtDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        }

        // 元信息行：拆出来的「教师机发来…」放这里，没有就收起
        if (!string.IsNullOrWhiteSpace(parsed.Meta))
        {
            TxtMetaWho.Text = parsed.Meta;
            TxtMetaTime.Visibility = Visibility.Collapsed;
            MetaSep1.Visibility = Visibility.Collapsed;
            MetaRow.Visibility = Visibility.Visible;
        }
        else MetaRow.Visibility = Visibility.Collapsed;

        // 引导语单独成条
        if (!string.IsNullOrWhiteSpace(parsed.Guide))
        {
            TxtGuide.Text = parsed.Guide;
            GuideBand.Visibility = Visibility.Visible;
        }
        else GuideBand.Visibility = Visibility.Collapsed;

        // 数量标签：拆条成功时显示「N 条变更」，让用户一眼知道有多少事
        if (parsed.ShouldSplit)
        {
            TxtCount.Text = $"{parsed.Rows.Count} 条变更";
            CountBorder.Visibility = Visibility.Visible;
        }
        else CountBorder.Visibility = Visibility.Collapsed;

        sec = Math.Max(1, seconds);
        TxtCountdown.Text = $"{sec} 秒后自动关闭";
        TxtHint.Text = "点击任意位置立即关闭";

        if (!IsVisible) Show();
        Activate();   // 需要能收到点击；ShowActivated=False 时只有这里会短暂置前

        _closeTimer?.Stop();
        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(sec) };
        _closeTimer.Tick += (_, _) => { _closeTimer?.Stop(); Hide(); };
        _closeTimer.Start();
    }

    private int sec = 15;

    /// <summary>生成一条变更：左侧细标签列 + 右侧大字号内容，左侧蓝色竖条。</summary>
    private Border BuildChangeRow(ChangeRow row)
    {
        var band = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFD)),
            BorderBrush = _accent, BorderThickness = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(18, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10)
        };
        var sp = new StackPanel();
        if (!string.IsNullOrWhiteSpace(row.Key))
        {
            sp.Children.Add(new TextBlock
            {
                Text = row.Key, FontSize = _keySize, Foreground = _mutedBrush, Margin = new Thickness(0, 0, 0, 4)
            });
        }
        sp.Children.Add(new TextBlock
        {
            Text = row.Value, FontSize = _valueSize, FontWeight = FontWeights.SemiBold,
            Foreground = _textBrush, TextWrapping = TextWrapping.Wrap
        });
        band.Child = sp;
        return band;
    }

    // 由 ApplyStyle 填好，BuildChangeRow 直接用（保证四套预设配色一致）
    private System.Windows.Media.Brush _accent = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x1E, 0x4F, 0xA3));
    private System.Windows.Media.Brush _textBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x1B, 0x28, 0x36));
    private System.Windows.Media.Brush _mutedBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x66, 0x70, 0x85));
    private double _keySize = 17, _valueSize = 25;

    /// <summary>
    /// 套用「提醒设置 → 外观风格」：底色（含不透明度）、文字色、字号倍数。
    /// <para>⚠ 与顶部小窗必须走同一个 <see cref="ReminderVisualStyle"/>。</para>
    /// </summary>
    private void ApplyStyle(ReminderSettings? r)
    {
        try
        {
            var st = ReminderVisualStyle.From(r);

            Card.Background = st.CardBrush;
            Card.BorderBrush = st.BorderBrush;

            _textBrush = st.TextBrush();
            _mutedBrush = st.TextBrush(0.68);
            _accent = st.AccentBorder;

            TxtTitle.Foreground = _textBrush;
            TxtDetail.Foreground = st.TextBrush(0.82);
            TxtCountdown.Foreground = st.TextBrush(0.62);
            TxtHint.Foreground = st.TextBrush(0.55);
            TxtMetaWho.Foreground = _textBrush;
            TxtMetaTime.Foreground = _mutedBrush;
            TxtGuide.Foreground = _textBrush;
            GuideBand.Background = st.AccentFill;
            GuideBand.BorderBrush = st.AccentBorder;
            TagBorder.Background = st.AccentFill;
            TagBorder.BorderBrush = st.AccentBorder;
            TxtTag.Foreground = _textBrush;

            double fs = st.FontScale;
            TxtTitle.FontSize = Math.Clamp(46 * fs, 30, 72);
            TxtDetail.FontSize = Math.Clamp(24 * fs, 16, 40);
            TxtTag.FontSize = Math.Clamp(19 * fs, 15, 32);
            TxtGuide.FontSize = Math.Clamp(18 * fs, 14, 30);
            TxtCount.FontSize = Math.Clamp(16 * fs, 13, 26);
            _keySize = Math.Clamp(17 * fs, 13, 28);
            _valueSize = Math.Clamp(25 * fs, 18, 40);
            ApplyGlass();
        }
        catch
        {
            // 配色出问题也要把提示弹出来，不能让提醒本身失效
        }
    }

    /// <summary>IGlassSurface：全屏遮罩 Root 不动，只让中间卡片变玻璃。</summary>
    public void ApplyGlass(ScheduleCore.Models.AppSettings? settings = null)
        => GlassBrush.Apply(Card, settings);

    private void Root_Click(object sender, MouseButtonEventArgs e)
    {
        // 人主动点掉提醒 = 同时打断语音；自动关闭（_closeTimer）不走这里，
        // 不截断还没念完的长通知。
        VoiceSpeaker.Stop();
        _closeTimer?.Stop();
        Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closeTimer?.Stop();
        base.OnClosed(e);
    }
}
