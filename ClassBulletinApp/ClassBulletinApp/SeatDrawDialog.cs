using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using ToolTip = System.Windows.Controls.ToolTip;

namespace ClassBulletinApp;

/// <summary>r342：随机抽人弹窗结果（方式 + 人数 + 放回 / 不放回）。</summary>
internal sealed class DrawRequest
{
    public int Count { get; set; } = 1;
    public string Mode { get; set; } = "all";
    public bool Replace { get; set; }
}

/// <summary>
/// r342/r345：随机抽人弹窗 —— 方式三段（全班 / 按小组每组 1 人 / 按层次选组内编号）+ 人数 + 两个按钮「放回随机」「不放回随机」，取消只留右上角 ×。
/// r345：① 三个方式页面的说明文字全部收进标题右侧的小问号（悬停看详细说明）；
///       ② 窗口高度随内容自适应（SizeToContent=Height，最高不超过工作区），主体区可滚动 —— 修复按层次页「放回随机 / 不放回随机」被裁切；
///       ③ 分段与底部两按钮改等分列，随窗口宽度伸缩。
/// </summary>
internal static class SeatDrawDialog
{
    internal static bool DiagSmoke;
    internal static string DiagError = "";

    public static DrawRequest? Ask(Window owner, SeatSettings st, MemberGroupsFile groups, SeatRoster roster,
        SeatingLayout seating, AttendanceSession? session, DrawFile draw)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "随机抽人", 500, 380, owner);
        w.ResizeMode = ResizeMode.NoResize;
        w.SizeToContent = SizeToContent.Height;
        w.MinWidth = 420; w.MaxWidth = 720; w.MinHeight = 300;
        w.MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 60);

        var root = new Grid { Margin = new Thickness(22, 16, 22, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                        // 标题
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                        // 抽取方式
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });  // 主体（可滚动）
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                        // 底部按钮

        // ===== 标题 + 小问号（原各页说明文字全部收进 ? 的悬停提示）=====
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(SeatUi.Lbl("随机抽人", 17, true));
        var helpTip = new TextBlock
        {
            Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, LineHeight = 19,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        var helpHost = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = SeatUi.Seg, BorderBrush = SeatUi.Line,
            BorderThickness = new Thickness(1), Cursor = Cursors.Help, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "?", FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = SeatUi.Muted,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Microsoft YaHei UI")
            },
            ToolTip = new ToolTip { Content = helpTip, Padding = new Thickness(10, 8, 10, 8), Background = SeatUi.Paper, BorderBrush = SeatUi.Line },
            Tag = "draw-help"
        };
        Grid.SetColumn(helpHost, 1);
        titleRow.Children.Add(helpHost);
        Grid.SetRow(titleRow, 0);
        root.Children.Add(titleRow);

        string mode = st.DrawMode is "group" or "tier" ? st.DrawMode : "all";
        bool hasScheme = SeatService.EnsureDefaultScheme(groups).Active?.Groups.Any(g => g.StudentIds.Count > 0) == true;
        int picked = Math.Max(1, st.LastRandomCount);

        // ---- 方式三段（等分列，随窗口宽度伸缩）----
        var segWrap = new StackPanel { Margin = new Thickness(0, 8, 0, 6) };
        segWrap.Children.Add(SeatUi.Lbl("抽取方式", 11, false, SeatUi.Hint, margin: new Thickness(2, 0, 0, 4)));
        var seg = new Border { Background = SeatUi.Seg, CornerRadius = new CornerRadius(9), Padding = new Thickness(3) };
        var segRow = new Grid();
        for (int i = 0; i < 3; i++) segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seg.Child = segRow;
        segWrap.Children.Add(seg);
        Grid.SetRow(segWrap, 1);
        root.Children.Add(segWrap);

        // ---- 方式说明 / 层次选择 ----
        var modeExtra = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };

        // 层次编号开关（按层次时显示）；r343/r349：每次打开按层次默认不选中任何组内编号，
        // 让老师自己勾选；不沿用上次保存的 DrawTiers，避免上次号全抽过时一开就误报「本轮已全部抽过」。
        var tierOn = new HashSet<int>();
        string effMode = mode;
        DrawRequest? result = null;
        var countHint = SeatUi.Lbl("", 11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 0, 0, 2));
        var bReplace = SeatUi.Btn("放回随机", 42, pad: 20);
        var bNoReplace = SeatUi.Btn("不放回随机", 42, true, 20);
        var tierRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        void RebuildTierChips()
        {
            tierRow.Children.Clear();
            for (int t = 1; t <= 6; t++)
            {
                int tn = t;
                bool on = tierOn.Contains(tn);
                var b = new Button
                {
                    Content = $"{tn}号", Height = 32, MinWidth = 50, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 6, 0),
                    FontSize = 12.5, FontWeight = FontWeights.SemiBold, Cursor = Cursors.Hand, FocusVisualStyle = null,
                    Style = SeatUi.FlatBtnStyle(8),
                    Background = on ? SeatUi.PrimarySoft : SeatUi.Paper,
                    Foreground = on ? SeatUi.PrimaryDark : SeatUi.Body,
                    BorderBrush = on ? SeatUi.Primary : SeatUi.CardEdge, BorderThickness = new Thickness(1)
                };
                b.Click += (_, _) =>
                {
                    if (tierOn.Contains(tn)) tierOn.Remove(tn); else tierOn.Add(tn);
                    Refresh();
                };
                tierRow.Children.Add(b);
            }
        }

        // ---- 人数步进 ----
        var countRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 8) };
        var num = SeatUi.Lbl(picked.ToString(), 34, true, SeatUi.Primary, TextAlignment.Center);
        var minus = SeatUi.Btn("−", 38, pad: 15); minus.FontSize = 19;
        var plus = SeatUi.Btn("＋", 38, pad: 15); plus.FontSize = 19;
        var numBox = new Border
        {
            Child = num, Width = 88, Height = 46, Background = SeatUi.PrimarySoft,
            BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9)
        };
        countRow.Children.Add(new TextBlock { Text = "抽取人数", FontSize = 12, Foreground = SeatUi.Body, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        countRow.Children.Add(minus);
        countRow.Children.Add(numBox);
        countRow.Children.Add(plus);

        // ---- 主体（可滚动）----
        var body = new StackPanel();
        body.Children.Add(modeExtra);
        body.Children.Add(countRow);
        body.Children.Add(countHint);
        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        // ---- 底部：两个抽取按钮（等分列，取消已去掉，用右上角 ×）----
        bReplace.FontSize = 14; bNoReplace.FontSize = 14;
        bReplace.HorizontalAlignment = HorizontalAlignment.Stretch; bNoReplace.HorizontalAlignment = HorizontalAlignment.Stretch;
        bReplace.MinWidth = 0; bNoReplace.MinWidth = 0;
        bNoReplace.Margin = new Thickness(10, 0, 0, 0);
        var footer = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(bReplace, 0); footer.Children.Add(bReplace);
        Grid.SetColumn(bNoReplace, 1); footer.Children.Add(bNoReplace);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        void Refresh()
        {
            // r349：先把当前勾选的组内编号同步给设置，再计算候选池。
            // 原实现在 Refresh 末尾才写回 st.DrawTiers，勾选单个号后的第一次刷新仍按旧
            // （通常为空）编号算池子 → 误报「本轮已全部抽过」、禁用「不放回随机」，
            // 即使点了「重置本轮」也一样，必须再点一次别的号或重开窗才恢复。
            st.DrawTiers = tierOn.OrderBy(x => x).ToList();

            // 分段按钮（三列等分）
            segRow.Children.Clear();
            int segIdx = 0;
            foreach (var (key, label, tip) in new[]
            {
                ("all", "全班", "全班（排除请假 / 缺勤），抽所选人数"),
                ("group", "按小组", "按当前分组方案每组抽 1 人"),
                ("tier", "按层次", "按分组方案的组内编号（1 号最强）抽取")
            })
            {
                string k = key;
                bool on = effMode == k;
                var b = new Button
                {
                    Content = label, Height = 36, Padding = new Thickness(8, 0, 8, 0), FontSize = 13.5, MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, Cursor = Cursors.Hand, FocusVisualStyle = null,
                    Style = SeatUi.FlatBtnStyle(7), ToolTip = tip,
                    Background = on ? SeatUi.Paper : Brushes.Transparent,
                    Foreground = on ? SeatUi.Ink : SeatUi.Body,
                    BorderThickness = new Thickness(0)
                };
                b.Click += (_, _) =>
                {
                    if (k == "group" && !hasScheme) return;
                    effMode = k;
                    st.DrawMode = k;
                    Refresh();
                };
                b.IsEnabled = k != "group" || hasScheme;
                Grid.SetColumn(b, segIdx++);
                segRow.Children.Add(b);
            }

            modeExtra.Children.Clear();
            var bReplaceNow = SeatR342.PoolOf(roster, seating, groups, session, draw, st, true, effMode);
            var bNoRepNow = SeatR342.PoolOf(roster, seating, groups, session, draw, st, false, effMode);
            string schemeName = SeatService.EnsureDefaultScheme(groups).Active?.Name ?? "分组方案";
            if (effMode == "group")
            {
                int gc = SeatR342.Buckets(roster, seating, groups, session, draw, st, false, "group").Count;
                countRow.Visibility = Visibility.Collapsed;
                countHint.Visibility = Visibility.Visible;
                countHint.Text = $"每小组抽 1 人 · 当前可抽 {gc} 组";
            }
            else if (effMode == "tier")
            {
                countRow.Visibility = Visibility.Visible;
                countHint.Visibility = Visibility.Visible;
                modeExtra.Children.Add(SeatUi.Lbl("参与抽取的组内编号（可多选）", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 0, 4)));
                RebuildTierChips();
                modeExtra.Children.Add(tierRow);
                if (tierOn.Count == 0) modeExtra.Children.Add(SeatUi.Lbl("尚未勾选任何组内编号 —— 勾选后才能抽取。", 11.5, false, SeatUi.Danger));
            }
            else
            {
                countRow.Visibility = Visibility.Visible;
                countHint.Visibility = Visibility.Visible;
            }

            // 小问号：当前方式 + 放回/不放回 + 权重 + 少抽优先（原来散在页面上的说明文字全收在这里）
            string modeDesc = effMode switch
            {
                "group" => $"按小组：按「{schemeName}」的每个小组各抽 1 人，组内按加权随机。",
                "tier" => "按层次：只在所选的组内编号（按当前分组方案，1 号为组内最强）里抽取。",
                _ => "全班：已排座、未请假 / 缺勤、非固定不抽的学生参与。"
            };
            string wNow = SeatR342.HasWeights(st)
                ? "加权系数：已启用（" + WeightSummary(st, groups) + "；在「点评设置 → 抽人权重」修改）。"
                : "加权系数：均为 1（可在「点评设置 → 抽人权重」调 1号/2号… 与个人倍率；号小少抽、号大多抽）。";
            string rb = st.DrawRebalance
                ? "少抽优先：开（本轮已抽过者权重按 1/(1+已抽次数) 递减）。"
                : "少抽优先：关（只按设定倍率）。";
            helpTip.Text = modeDesc + "\n放回随机：本轮已抽过的学生仍可能再被抽中；不放回随机：本轮已抽过的学生本轮不再抽中。\n" + wNow + "\n" + rb;

            int maxForNoRepeat = bNoRepNow.Count;
            if (effMode == "group")
            {
                bReplace.IsEnabled = bReplaceNow.Count > 0;
                bNoReplace.IsEnabled = bNoRepNow.Count > 0;
            }
            else
            {
                picked = Math.Max(1, Math.Min(picked, Math.Max(1, bReplaceNow.Count)));
                num.Text = picked.ToString();
                minus.IsEnabled = picked > 1;
                plus.IsEnabled = picked < bReplaceNow.Count;
                bReplace.IsEnabled = bReplaceNow.Count > 0;
                bNoReplace.IsEnabled = bNoRepNow.Count > 0 && picked <= maxForNoRepeat;
                if (effMode == "tier" && tierOn.Count == 0)
                    countHint.Text = "请先勾选组内编号（可多选）。";
                else if (bReplaceNow.Count == 0)
                    countHint.Text = effMode == "tier"
                        ? "所选组内编号下没有可抽学生（请改选其他编号，或检查分组方案 / 排座 / 考勤 / 固定不抽）。"
                        : "当前方式下没有可抽学生（请检查分组方案 / 排座 / 考勤 / 固定不抽）。";
                else if (bNoRepNow.Count == 0)
                    countHint.Text = "本轮已全部抽过：可选「放回随机」，或回底坞点「重置本轮」。";
                else if (effMode == "tier" && bNoRepNow.Count < picked)
                    countHint.Text = $"当前层次可抽 {bNoRepNow.Count} 人，请减少人数或切到「放回随机」。";
                else
                    countHint.Text = $"当前方式可选 {bReplaceNow.Count} 人（放回） / {bNoRepNow.Count} 人（不放回，本轮未抽过）";
            }
        }

        minus.Click += (_, _) => { if (picked > 1) { picked--; Refresh(); } };
        plus.Click += (_, _) => { picked++; Refresh(); };
        bReplace.Click += (_, _) =>
        {
            result = new DrawRequest { Count = effMode == "group" ? 0 : picked, Mode = effMode, Replace = true };
            w.DialogResult = true;
        };
        bNoReplace.Click += (_, _) =>
        {
            result = new DrawRequest { Count = effMode == "group" ? 0 : picked, Mode = effMode, Replace = false };
            w.DialogResult = true;
        };

        w.Content = root;
        Refresh();
        if (DiagSmoke)
        {
            // 诊断：切换全部方式（全班 / 按小组 / 按层次）各重绘一次，并核对底部两个按钮在窄 / 宽窗口下都完整可见，不真正抽取
            w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -3000; w.Top = -3000;
            w.Loaded += (_, _) => w.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    void Settle()
                    {
                        w.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.Render);
                        w.UpdateLayout();
                    }
                    void CheckFit(string tag)
                    {
                        Settle();
                        var cr = (FrameworkElement)w.Content;
                        double cw = cr.ActualWidth, ch = cr.ActualHeight;
                        if (helpTip.Text.Length < 20) DiagError += $"[{tag}] 小问号说明为空；";
                        foreach (var (btn, nm) in new[] { (bReplace, "放回随机"), (bNoReplace, "不放回随机") })
                        {
                            if (btn.ActualWidth < 60 || btn.ActualHeight < 30)
                            {
                                DiagError += $"[{tag}] {nm} 尺寸异常 {btn.ActualWidth:0}x{btn.ActualHeight:0}；";
                                continue;
                            }
                            var pt = btn.TranslatePoint(new System.Windows.Point(btn.ActualWidth, btn.ActualHeight), cr);
                            if (pt.Y > ch + 0.5 || pt.X > cw + 0.5)
                                DiagError += $"[{tag}] {nm} 被窗口裁切：右下 {pt.X:0},{pt.Y:0} / 内容 {cw:0}x{ch:0}；";
                        }
                    }
                    int mi = 0;
                    foreach (var b in segRow.Children.OfType<Button>().ToList())
                    {
                        b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        CheckFit("方式" + (++mi));
                    }
                    // r349 回归：按层次首次勾选一个编号，池子必须立刻按新编号重算，
                    // 不能因 st.DrawTiers 滞后而误报「本轮已全部抽过」/ 禁用「不放回随机」。
                    // 取一个本轮仍有未抽学生的编号，避免夹具本轮进度造成假失败。
                    int? tierPick = SeatR342.PoolOf(roster, seating, groups, session, draw, st, false, "all")
                        .Select(id => SeatService.TierOf(groups, id))
                        .Where(t => t >= 1 && t <= 6).Cast<int?>().FirstOrDefault();
                    if (tierPick.HasValue)
                    {
                        var chip = tierRow.Children.OfType<Button>()
                            .FirstOrDefault(x => string.Equals(x.Content?.ToString(), tierPick.Value + "号", StringComparison.Ordinal));
                        if (chip == null) DiagError += "[r349] 未找到层次编号按钮；";
                        else
                        {
                            chip.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            CheckFit("层次单选");
                            if (!st.DrawTiers.Contains(tierPick.Value))
                                DiagError += "[r349] 勾选后 st.DrawTiers 未同步；";
                            if (countHint.Text.Contains("本轮已全部抽过"))
                                DiagError += "[r349] 勾选单个号后误报本轮已全部抽过：" + countHint.Text + "；";
                            if (!bNoReplace.IsEnabled || !bReplace.IsEnabled)
                                DiagError += "[r349] 勾选有效层次编号后抽取按钮仍禁用（不放回=" + bNoReplace.IsEnabled + "）；";
                        }
                    }
                    else DiagError += "[r349] 诊断夹具缺少可抽的层次编号学生，回归断言未执行；";
                    // 宽 / 窄各量一次：内容控件随窗口宽度伸缩、不被裁切
                    w.Width = 420; CheckFit("窄420");
                    w.Width = 700; CheckFit("宽700");
                    w.Width = 500; Refresh();
                }
                catch (Exception ex) { DiagError = ex.ToString(); }
                finally { try { w.Close(); } catch { } }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
        return w.ShowDialog() == true ? result : null;
    }

    static string WeightSummary(SeatSettings st, MemberGroupsFile groups)
    {
        var parts = new List<string>();
        if (st.DrawTierWeights != null)
            foreach (var kv in st.DrawTierWeights.OrderBy(k => k.Key, StringComparer.Ordinal))
                if (kv.Value > 0 && Math.Abs(kv.Value - 1.0) > 1e-9) parts.Add($"{kv.Key}号 ×{kv.Value:0.##}");
        if (st.DrawStudentWeights != null)
        {
            int n = st.DrawStudentWeights.Count(kv => kv.Value > 0 && Math.Abs(kv.Value - 1.0) > 1e-9);
            if (n > 0) parts.Add($"个人倍率 {n} 人");
        }
        return parts.Count == 0 ? "无" : string.Join("，", parts);
    }
}
