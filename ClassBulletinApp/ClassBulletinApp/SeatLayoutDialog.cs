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
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using TextWrapping = System.Windows.TextWrapping;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ClassBulletinApp;

/// <summary>网格与加座设置结果。</summary>
internal sealed class SeatLayoutConfig
{
    public int Cols { get; set; } = 8;
    public int Rows { get; set; } = 6;
    public int ExtraLeft { get; set; }
    public int ExtraRight { get; set; }
    public int ExtraBottom { get; set; }
    public List<string> ExtraKeys { get; set; } = new();
    public int PodiumLeft { get; set; }
    public int PodiumRight { get; set; }
}

/// <summary>
/// 「网格与加座设置」弹窗（v0.4）：总列数 6~10 / 总排数 6~8；加座列只允许最外侧连续选（左若干列 + 右若干列、底部若干排），
/// 保证主阵列永远是完整矩形、位置小组不断；点格标注加座（加座带未标注格留空）；讲台侧加座独立于网格（0~2 座）。
/// </summary>
internal sealed class SeatLayoutDialog : Window
{
    readonly SeatingLayout _layout;
    int _cols, _rows, _el, _er, _eb, _pl, _pr;
    readonly HashSet<string> _keys;
    readonly Grid _gridHost = new() { Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock _summary = new();
    readonly TextBlock _hint = new();
    readonly List<Action> _refreshers = new();

    public SeatLayoutConfig? Result { get; private set; }

    public SeatLayoutDialog(SeatingLayout layout)
    {
        _layout = layout;
        int mainCols = SeatService.MainCols(layout), mainRows = SeatService.MainRows(layout);
        _cols = Math.Clamp(layout.Cols, SeatService.MinCols, SeatService.MaxCols);
        _rows = Math.Clamp(layout.Rows, SeatService.MinRows, SeatService.MaxRows);
        _el = layout.ExtraLeftCols; _er = layout.ExtraRightCols; _eb = layout.ExtraBottomRows;
        int plCount = layout.ExtraZones.Where(z => z.Anchor == "podium-left").Sum(z => z.Slots.Count);
        int prCount = layout.ExtraZones.Where(z => z.Anchor == "podium-right").Sum(z => z.Slots.Count);
        _pl = Math.Clamp(plCount, 0, 2); _pr = Math.Clamp(prCount, 0, 2);
        _keys = new HashSet<string>(SeatService.SanitizeExtraSeats(_cols, _rows, _el, _er, _eb, layout.ExtraSeats), StringComparer.Ordinal);

        SeatUi.SetupWindow(this, "网格与加座设置", 720, 700);
        ResizeMode = ResizeMode.NoResize;
        Background = SeatUi.Paper;
        var root = new Grid { Margin = new Thickness(20, 16, 20, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("网格与加座设置", 18, true, SeatUi.Ink));
        head.Children.Add(SeatUi.Lbl($"当前主阵列 {mainCols} 列 × {mainRows} 排、{layout.Grouping.Groups.Count} 个位置小组。总列数 6~10、总排数 6~8；"
            + "加座列只允许从最外侧连续选（左侧若干列 + 右侧若干列、底部若干排），主阵列始终是中间完整矩形。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var body = new StackPanel();

        // ---- 总列数 / 总排数 ----
        var steppers = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        steppers.Children.Add(Stepper("总列数", 6, 10, () => _cols, v => _cols = v, 48));
        steppers.Children.Add(Stepper("总排数", 6, 8, () => _rows, v => _rows = v, 48));
        body.Children.Add(steppers);

        // ---- 加座列 / 加座排（外侧连续）----
        var bandRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        bandRow.Children.Add(Stepper("左侧加座列", 0, 4, () => _el, v => _el = v, 36));
        bandRow.Children.Add(Stepper("右侧加座列", 0, 4, () => _er, v => _er = v, 36));
        bandRow.Children.Add(Stepper("底部加座排", 0, 3, () => _eb, v => _eb = v, 36));
        body.Children.Add(bandRow);

        // ---- 讲台侧加座（独立于网格）----
        var podiumRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        podiumRow.Children.Add(Stepper("讲台左侧加座", 0, 2, () => _pl, v => _pl = v, 36));
        podiumRow.Children.Add(Stepper("讲台右侧加座", 0, 2, () => _pr, v => _pr = v, 36));
        body.Children.Add(podiumRow);

        _hint.TextWrapping = TextWrapping.Wrap;
        _hint.FontSize = 11.5;
        _hint.Foreground = SeatUi.Muted;
        _hint.Margin = new Thickness(0, 2, 0, 0);
        body.Children.Add(_hint);

        body.Children.Add(_gridHost);
        _summary.FontSize = 11.5;
        _summary.Foreground = SeatUi.PrimaryDark;
        _summary.FontWeight = FontWeights.SemiBold;
        _summary.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(_summary);

        var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        legend.Children.Add(LegendChip(SeatUi.PrimarySoft, SeatUi.PrimaryBorder, "主阵列（位置小组）"));
        legend.Children.Add(LegendChip(SeatUi.WarnSoft, SeatUi.WarnBorder, "已标加座"));
        legend.Children.Add(LegendChip(Brushes.White, SeatUi.CardEdge, "加座带未标 = 留空（编辑态淡「＋」可点标注）"));
        body.Children.Add(legend);

        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body, Margin = new Thickness(0, 2, 0, 0)
        };
        Grid.SetRow(sv, 1);
        root.Children.Add(sv);

        var ok = SeatUi.Btn("保存并应用", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.Click += (_, _) =>
        {
            Normalize();
            Result = new SeatLayoutConfig
            {
                Cols = _cols, Rows = _rows, ExtraLeft = _el, ExtraRight = _er, ExtraBottom = _eb,
                ExtraKeys = _keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), PodiumLeft = _pl, PodiumRight = _pr
            };
            DialogResult = true;
        };
        cancel.Click += (_, _) => DialogResult = false;
        var footer = SeatUi.DialogFooter(ok, cancel);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        RebuildGrid();
    }

    UIElement LegendChip(Brush bg, Brush edge, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 2) };
        sp.Children.Add(new Border { Width = 12, Height = 12, Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
        sp.Children.Add(SeatUi.Lbl(text, 10.5, false, SeatUi.Muted));
        return sp;
    }

    void Normalize()
    {
        _cols = Math.Clamp(_cols, SeatService.MinCols, SeatService.MaxCols);
        _rows = Math.Clamp(_rows, SeatService.MinRows, SeatService.MaxRows);
        _el = Math.Max(0, _el); _er = Math.Max(0, _er); _eb = Math.Max(0, _eb);
        while (_el + _er > _cols - 2) { if (_er > 0) _er--; else _el--; }
        if (_eb > _rows - 2) _eb = Math.Max(0, _rows - 2);
        _pl = Math.Clamp(_pl, 0, 2); _pr = Math.Clamp(_pr, 0, 2);
        var keep = SeatService.SanitizeExtraSeats(_cols, _rows, _el, _er, _eb, _keys);
        _keys.Clear();
        foreach (var k in keep) _keys.Add(k);
    }

    void Changed()
    {
        Normalize();
        foreach (var r in _refreshers) r();
        RebuildGrid();
    }

    UIElement Stepper(string label, int min, int max, Func<int> get, Action<int> set, double pillWidth)
    {
        var val = SeatUi.Lbl(get().ToString(), 13, true, SeatUi.Ink, TextAlignment.Center);
        Button Mk(string text, Action act, bool enabled)
        {
            var b = new Button
            {
                Content = text, Width = 26, Height = 26, FontSize = 14, Cursor = Cursors.Hand, FocusVisualStyle = null,
                Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
                Style = SeatUi.FlatBtnStyle(6), IsEnabled = enabled, Padding = new Thickness(0)
            };
            b.Click += (_, _) => { act(); Changed(); };
            return b;
        }
        var box = new Border
        {
            Width = pillWidth, Height = 26, Background = SeatUi.Surface, BorderBrush = SeatUi.CardEdge,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = val, VerticalAlignment = VerticalAlignment.Center
        };
        var minus = Mk("−", () => set(Math.Max(min, get() - 1)), get() > min);
        var plus = Mk("＋", () => set(Math.Min(max, get() + 1)), get() < max);
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 6) };
        sp.Children.Add(SeatUi.Lbl(label, 11.5, false, SeatUi.Body, margin: new Thickness(0, 0, 6, 0)));
        sp.Children.Add(minus);
        sp.Children.Add(box);
        sp.Children.Add(plus);
        _refreshers.Add(() =>
        {
            val.Text = get().ToString();
            minus.IsEnabled = get() > min; plus.IsEnabled = get() < max;
            if (sp.Children.Count >= 4)
            {
                var b1 = sp.Children[1] as Button; var b2 = sp.Children[3] as Button;
                _ = b1; _ = b2;
            }
        });
        return sp;
    }

    void RebuildGrid()
    {
        Normalize();
        _gridHost.Children.Clear();
        _gridHost.ColumnDefinitions.Clear();
        _gridHost.RowDefinitions.Clear();
        _gridHost.HorizontalAlignment = HorizontalAlignment.Left;

        int mainCols = _cols - _el - _er, mainRows = _rows - _eb;
        var probe = new SeatingLayout { Schema = 4, Cols = _cols, Rows = _rows, ExtraLeftCols = _el, ExtraRightCols = _er, ExtraBottomRows = _eb };
        _hint.Text = $"主阵列 = {mainCols} 列 × {mainRows} 排（{mainCols * mainRows} 槽）· 加座带 = 左 {_el} 列 + 右 {_er} 列 + 底 {_eb} 排。"
            + "点加座带里的格子：标为加座 / 取消标注；未标注的格留空（查看态不显示、不占座号、不参与考勤 / 点评 / 抽人）。"
            + "讲台侧加座独立于网格，在讲台同一水平线两侧。";

        const double cellW = 42, cellH = 30;
        _gridHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        for (int c = 0; c < _cols; c++) _gridHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cellW) });
        _gridHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
        for (int r = 0; r < _rows; r++) _gridHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cellH) });

        // 列号表头
        for (int c = 0; c < _cols; c++)
        {
            bool bandCol = c < _el || c >= _cols - _er;
            var h = SeatUi.Lbl((c + 1).ToString(), 10, bandCol, bandCol ? SeatUi.Warn : SeatUi.Muted, TextAlignment.Center);
            h.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(h, 0); Grid.SetColumn(h, c + 1);
            _gridHost.Children.Add(h);
        }
        for (int r = 0; r < _rows; r++)
        {
            bool bandRow = r >= _rows - _eb;
            var h = SeatUi.Lbl((r + 1).ToString(), 10, bandRow, bandRow ? SeatUi.Warn : SeatUi.Muted, TextAlignment.Center);
            h.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(h, r + 1); Grid.SetColumn(h, 0);
            _gridHost.Children.Add(h);

            for (int c = 0; c < _cols; c++)
            {
                bool main = SeatService.IsMainCell(probe, r, c);
                bool band = SeatService.IsBandCell(probe, r, c);
                bool marked = band && _keys.Contains(SeatService.BandKey(r, c));
                Border b;
                if (main)
                {
                    b = new Border
                    {
                        Margin = new Thickness(1.5), Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder,
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                        Child = SeatUi.Lbl("主", 10, false, SeatUi.PrimaryDark, TextAlignment.Center),
                        ToolTip = $"主阵列 · 总第 {r + 1} 排第 {c + 1} 列（位置小组槽位）"
                    };
                }
                else if (marked)
                {
                    var btn = new Button
                    {
                        Margin = new Thickness(1.5), Background = SeatUi.WarnSoft, BorderBrush = SeatUi.WarnBorder,
                        BorderThickness = new Thickness(1), Cursor = Cursors.Hand, FocusVisualStyle = null, Padding = new Thickness(0),
                        Style = SeatUi.FlatBtnStyle(5), Content = SeatUi.Lbl("加座", 10, true, SeatUi.Warn, TextAlignment.Center),
                        ToolTip = $"已标加座 · 第 {r + 1} 排第 {c + 1} 列（点一下取消标注）"
                    };
                    btn.Click += (_, _) => { _keys.Remove(SeatService.BandKey(r, c)); Changed(); };
                    b = new Border { Child = btn, Margin = new Thickness(0), Background = Brushes.Transparent };
                }
                else
                {
                    var btn = new Button
                    {
                        Margin = new Thickness(1.5), Background = Brushes.White, BorderBrush = SeatUi.CardEdge,
                        BorderThickness = new Thickness(1), Cursor = Cursors.Hand, FocusVisualStyle = null, Padding = new Thickness(0),
                        Style = SeatUi.FlatBtnStyle(5), Content = SeatUi.Lbl("＋", 11, false, new SolidColorBrush(Color.FromRgb(0xC0, 0xC9, 0xD6)), TextAlignment.Center),
                        ToolTip = $"加座带未标格 · 第 {r + 1} 排第 {c + 1} 列（点一下标注为加座）"
                    };
                    btn.Click += (_, _) => { _keys.Add(SeatService.BandKey(r, c)); Changed(); };
                    b = new Border { Child = btn, Margin = new Thickness(0), Background = Brushes.Transparent };
                }
                // 重新包一层浅橙底前先断开 b 与按钮的逻辑父子关系，否则 WPF 报「已是另一个元素的逻辑子元素」
                Border host;
                if (band && !marked)
                {
                    var inner = b.Child;
                    b.Child = null;
                    host = new Border
                    {
                        Margin = new Thickness(1), Background = new SolidColorBrush(Color.FromArgb(0x18, 0xF5, 0x9E, 0x0B)),
                        BorderBrush = SeatUi.WarnBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                        Child = inner, Opacity = 1
                    };
                }
                else host = b;
                if (host != b) { Grid.SetRow(host, r + 1); Grid.SetColumn(host, c + 1); _gridHost.Children.Add(host); }
                else { Grid.SetRow(b, r + 1); Grid.SetColumn(b, c + 1); _gridHost.Children.Add(b); }
            }
        }
        _summary.Text = $"合计座位：主阵列 {mainCols * mainRows} 槽 · 网格已标加座 {_keys.Count} 格 · 讲台侧加座 {_pl + _pr} 席（左 {_pl} + 右 {_pr}）"
            + $" · 可坐 {mainCols * mainRows + _keys.Count + _pl + _pr} 人";
    }
}
