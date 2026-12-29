using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using FontWeights = System.Windows.FontWeights;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using TextWrapping = System.Windows.TextWrapping;
using Point = System.Windows.Point;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ClassBulletinApp;

public partial class SeatPage
{
    static readonly SolidColorBrush EmptyStroke = new(Color.FromRgb(0xC7, 0xCF, 0xDA));
    static readonly SolidColorBrush PaleInk = new(Color.FromRgb(0xA3, 0xAD, 0xBB));
    static readonly SolidColorBrush LateDot = new(Color.FromRgb(0xD9, 0x77, 0x06));
    // 迟到 / 请假 / 缺勤卡底比旧版略深一档，教室大屏与出勤的白底一眼分开
    static readonly SolidColorBrush LateBg = new(Color.FromRgb(0xFF, 0xE9, 0xC2));
    static readonly SolidColorBrush LateEdge = new(Color.FromRgb(0xE2, 0xB8, 0x6A));
    static readonly SolidColorBrush LeaveBg = new(Color.FromRgb(0xDC, 0xE8, 0xFA));
    static readonly SolidColorBrush LeaveEdge = new(Color.FromRgb(0x9D, 0xBA, 0xE0));
    static readonly SolidColorBrush AbsentBg = new(Color.FromRgb(0xFA, 0xD8, 0xD4));
    static readonly SolidColorBrush AbsentEdge = new(Color.FromRgb(0xE2, 0x97, 0x8F));
    static readonly SolidColorBrush DrawnBg = new(Color.FromRgb(0xEE, 0xF1, 0xF5));
    static readonly SolidColorBrush DrawnEdge = new(Color.FromRgb(0xDC, 0xE1, 0xE8));
    static readonly SolidColorBrush MemberTagBg = new(Color.FromRgb(0xEE, 0xF1, 0xF5));
    static readonly SolidColorBrush MemberTagEdge = new(Color.FromRgb(0xD7, 0xDE, 0xE8));

    Grid? _layoutGrid;
    bool _gridRowHead, _gridColHead;
    int _gridOffC, _gridOffR;
    double _estCellW = 92, _estCellH = 58;

    void RenderSeats()
    {
        _cellHosts.Clear();
        _seatHost.Child = BuildSeatContent();
    }

    UIElement BuildSeatContent()
    {
        _cellHosts.Clear();
        _layoutGrid = null;
        _seatScroll = null;

        var card = new Border
        {
            Background = SeatUi.Surface, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12)
        };
        var root = new Grid();
        int row = 0;
        int AddRow(UIElement el, bool star = false)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(el, row);
            root.Children.Add(el);
            return row++;
        }

        // r338：模式工具栏 / 状态条 / 编辑批量条全部移到底部操作坞（SeatWindow.Dock.cs），
        // 座位卡区域只保留：讲台行 + 提示卡 + 总网格，把高度让给姓名卡。
        // ---- 讲台行（讲台 + 左右侧加座同款白卡，与讲台同一水平线）----
        var front = BuildFrontRow();
        front.Margin = new Thickness(0, 0, 0, 10);
        AddRow(front);

        // ---- 座位区：提示卡 + 总网格（主阵列 + 加座带，可滚动）----
        var area = new Grid();
        area.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        area.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var special = new StackPanel();
        if (_compareMode && !string.IsNullOrWhiteSpace(_compareImage)) special.Children.Add(BuildCompareCard());
        if (_prefill.Items.Count > 0) special.Children.Add(BuildPrefillCard());
        if (!_compareMode) AddGuideCard(special);
        if (special.Children.Count > 0)
        {
            special.Margin = new Thickness(0, 0, 0, 10);
            Grid.SetRow(special, 0);
            area.Children.Add(special);
        }

        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            PanningMode = PanningMode.None, Focusable = false, CanContentScroll = false,
            HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top
        };
        _seatScroll = sv;
        _layoutGrid = BuildMainGrid();
        sv.Content = _layoutGrid;
        sv.SizeChanged += (_, _) => { try { FitMainGrid(); } catch { } };
        Grid.SetRow(sv, 1);
        area.Children.Add(sv);
        AddRow(area, star: true);

        card.Child = root;
        var outer = new Grid();
        outer.Children.Add(card);
        _dragCanvas = new Canvas { IsHitTestVisible = false };
        outer.Children.Add(_dragCanvas);
        Dispatcher.BeginInvoke(new Action(() => { try { FitMainGrid(); } catch { } }),
            System.Windows.Threading.DispatcherPriority.Loaded);
        return outer;
    }

    /// <summary>把总网格尺寸适配到可视区域：优先撑满；小于座位卡最小尺寸（约 78×48 + 间隙）时出滚动条。</summary>
    void FitMainGrid()
    {
        if (_layoutGrid == null || _seatScroll == null) return;
        var sv = _seatScroll;
        double vw = sv.ViewportWidth > 10 ? sv.ViewportWidth : sv.ActualWidth;
        double vh = sv.ViewportHeight > 10 ? sv.ViewportHeight : sv.ActualHeight;
        if (vw <= 10) return;
        if (vh <= 10) vh = 520;
        double minW = _gridOffC + _seating.Cols * 86.0;
        double minH = _gridOffR + _seating.Rows * 56.0;
        double w = Math.Max(minW, Math.Floor(vw - 2));
        double h = Math.Max(minH, Math.Floor(vh - 2));
        _layoutGrid.Width = w;
        _layoutGrid.Height = h;
        double cw = (w - _gridOffC) / Math.Max(1, _seating.Cols) - 8;
        double ch = (h - _gridOffR) / Math.Max(1, _seating.Rows) - 8;
        if (Math.Abs(cw - _estCellW) > 6 || Math.Abs(ch - _estCellH) > 6)
        {
            _estCellW = cw; _estCellH = ch;
            if (!_rendering)
                Dispatcher.BeginInvoke(new Action(() => { try { RenderSeats(); } catch { } }),
                    System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    // =====================================================================
    // 讲台行：讲台 250×34 + 讲台左 / 右侧加座（同款白卡，与讲台同一水平线）
    // =====================================================================
    Grid BuildFrontRow()
    {
        var host = new Grid { MinHeight = 52 };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var podium = new Border
        {
            Width = 250, Height = 34, CornerRadius = new CornerRadius(8), Background = SeatUi.Paper,
            BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(16, 24, 40), Opacity = 0.04, BlurRadius = 3, ShadowDepth = 1, Direction = 270
            },
            Child = SeatUi.Lbl("讲　台", 13, true, SeatUi.PrimaryDark, TextAlignment.Center)
        };
        Grid.SetColumn(podium, 1);
        host.Children.Add(podium);

        var pzLeft = _seating.ExtraZones.Where(z => z.Anchor == "podium-left").ToList();
        var pzRight = _seating.ExtraZones.Where(z => z.Anchor == "podium-right").ToList();

        if (pzLeft.Count > 0)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
            };
            foreach (var z in pzLeft)
            {
                foreach (string idx in SeatService.ExtraZoneSlots(z))
                {
                    var cell = SeatService.CellOf(_seating, idx) ?? new SeatCell { Index = idx, Row = -1, Col = -1, Zone = z.Id };
                    var tile = CellTile(cell);
                    tile.Width = 88; tile.Height = 50; tile.Margin = new Thickness(6, 0, 0, 0);
                    tile.ToolTip = $"讲台左侧加座 · {SeatNoText(cell)}";
                    _cellHosts[idx] = tile;
                    sp.Children.Add(tile);
                }
            }
            Grid.SetColumn(sp, 0);
            host.Children.Add(sp);
        }
        if (pzRight.Count > 0)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
            };
            foreach (var z in pzRight)
            {
                foreach (string idx in SeatService.ExtraZoneSlots(z))
                {
                    var cell = SeatService.CellOf(_seating, idx) ?? new SeatCell { Index = idx, Row = -1, Col = -1, Zone = z.Id };
                    var tile = CellTile(cell);
                    tile.Width = 88; tile.Height = 50; tile.Margin = new Thickness(0, 0, 6, 0);
                    tile.ToolTip = $"讲台右侧加座 · {SeatNoText(cell)}";
                    _cellHosts[idx] = tile;
                    sp.Children.Add(tile);
                }
            }
            // 右侧加座后紧跟「↑ 学生面向讲台」
            var note = SeatUi.Lbl("↑ 学生面向讲台", 11.5, false, SeatUi.Hint, TextAlignment.Left);
            note.VerticalAlignment = VerticalAlignment.Center;
            note.Margin = new Thickness(2, 0, 0, 0);
            sp.Children.Add(note);
            Grid.SetColumn(sp, 2);
            host.Children.Add(sp);
            return host;
        }
        var note2 = SeatUi.Lbl("↑ 学生面向讲台", 11.5, false, SeatUi.Hint, TextAlignment.Right);
        note2.VerticalAlignment = VerticalAlignment.Center;
        note2.HorizontalAlignment = HorizontalAlignment.Right;
        note2.Margin = new Thickness(0, 0, 2, 0);
        Grid.SetColumn(note2, 2);
        host.Children.Add(note2);
        return host;
    }

    // =====================================================================
    // 总网格（Cols × Rows）：主阵列（位置小组 4/7 间距）+ 外侧连续加座带
    // 加座带已标格 = 同款座位卡；未标格：查看态完全空白，编辑态淡「＋」可点标注
    // =====================================================================
    Grid BuildMainGrid()
    {
        _gridColHead = _mode == "seat" && _editMode && !_compareMode && _adjustMode == "swapcol";
        _gridRowHead = _mode == "seat" && _editMode && !_compareMode && _adjustMode == "swaprow";
        _gridOffC = _gridRowHead ? 1 : 0;
        _gridOffR = _gridColHead ? 1 : 0;

        var grid = new Grid();
        if (_gridRowHead) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        for (int c = 0; c < _seating.Cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (_gridColHead) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
        for (int r = 0; r < _seating.Rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        int mainCols = SeatService.MainCols(_seating), mainRows = SeatService.MainRows(_seating);
        int el = _seating.ExtraLeftCols;

        if (_gridColHead)
            for (int mc = 0; mc < mainCols; mc++)
            {
                var h = MakeDragHandle($"第{mc + 1}列", $"col:{mc}");
                h.Margin = new Thickness(mc == 0 ? 0 : 4, 0, 4, 4);
                Grid.SetRow(h, 0); Grid.SetColumn(h, el + mc + _gridOffC);
                grid.Children.Add(h);
            }
        if (_gridRowHead)
            for (int mr = 0; mr < mainRows; mr++)
            {
                var h = MakeDragHandle($"第{mr + 1}排", $"row:{mr}");
                h.Margin = new Thickness(0, mr == 0 ? 0 : 4, 6, 4);
                Grid.SetRow(h, mr + _gridOffR); Grid.SetColumn(h, 0);
                grid.Children.Add(h);
            }

        bool SamePg(int r1, int c1, int r2, int c2)
        {
            if (!SeatService.IsMainCell(_seating, r1, c1) || !SeatService.IsMainCell(_seating, r2, c2)) return false;
            if (!_gridColHead && !_gridRowHead && _seating.Grouping.Groups.Count == 0) return false;
            var a = SeatService.PositionGroupOf(_seating, SeatService.CellIndex(_seating, r1, c1));
            var b = SeatService.PositionGroupOf(_seating, SeatService.CellIndex(_seating, r2, c2));
            return a != null && b != null && a.Id == b.Id;
        }
        Thickness Gap(int r, int c, int dr, int dc)
        {
            int r2 = r + dr, c2 = c + dc;
            if (r2 < 0 || r2 >= _seating.Rows || c2 < 0 || c2 >= _seating.Cols) return new Thickness(0);
            bool band1 = SeatService.IsBandCell(_seating, r, c), band2 = SeatService.IsBandCell(_seating, r2, c2);
            double g = band1 || band2 ? (band1 && band2 ? 8 : 10) : (SamePg(r, c, r2, c2) ? 4 : 7);
            return new Thickness(g);
        }

        for (int r = 0; r < _seating.Rows; r++)
        {
            for (int c = 0; c < _seating.Cols; c++)
            {
                UIElement elm;
                string? idx = SeatService.IndexAt(_seating, r, c);
                if (idx != null)
                {
                    var cell = SeatService.CellOf(_seating, idx) ?? new SeatCell { Index = idx, Row = r, Col = c };
                    var tile = CellTile(cell);
                    _cellHosts[idx] = tile;
                    elm = tile;
                }
                else
                {
                    // 加座带未标注格：查看态完全空白（不占号、不参与考勤/点评/抽人）；编辑态淡「＋」
                    elm = BuildBandBlankCell(r, c);
                }
                Grid.SetRow((FrameworkElement)elm, r + _gridOffR);
                Grid.SetColumn((FrameworkElement)elm, c + _gridOffC);
                if (elm is FrameworkElement fe)
                {
                    var left = Gap(r, c, 0, -1); var top = Gap(r, c, -1, 0);
                    var right = Gap(r, c, 0, 1); var bottom = Gap(r, c, 1, 0);
                    fe.Margin = new Thickness(c == 0 ? 0 : left.Left, r == 0 ? 0 : top.Top, c == _seating.Cols - 1 ? 0 : right.Left, r == _seating.Rows - 1 ? 0 : bottom.Top);
                }
                grid.Children.Add(elm);
            }
        }
        return grid;
    }

    /// <summary>加座带未标注格：查看态空（透明不命中）；编辑态淡「＋」按钮，点一下标注为加座。</summary>
    UIElement BuildBandBlankCell(int r, int c)
    {
        if (!(_mode == "seat" && _editMode && !_compareMode))
            return new Border { Background = Brushes.Transparent, IsHitTestVisible = false };
        var plus = new TextBlock
        {
            Text = "＋", FontSize = 14, FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(Color.FromRgb(0xD3, 0xDA, 0xE5)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        var btn = new Button
        {
            Content = plus, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            Cursor = Cursors.Hand, FocusVisualStyle = null, Tag = $"band:{r},{c}",
            Style = SeatUi.FlatBtnStyle(10), ToolTip = $"第 {r + 1} 排第 {c + 1} 列 · 点此标注为加座（当前未标注，留空）"
        };
        btn.Click += (_, _) => OnBandBlankClick(r, c);
        return btn;
    }

    void OnBandBlankClick(int r, int c)
    {
        if (!(_mode == "seat" && _editMode && !_compareMode)) return;
        if (!SeatService.SetExtraBandMark(_seating, r, c, true, out string msg)) { SetStatus(msg); return; }
        Save("标注加座");
        RenderAll();
        SetStatus(msg + " · 可点「撤销」或右键该格取消标注");
        _ = msg;
    }

    // r342 诊断：标注 / 取消加座（走真实保存与重绘路径，便于断言 × 角标）
    internal (bool Ok, string Msg) DiagMarkBand(int r, int c, bool on)
    {
        if (!SeatService.SetExtraBandMark(_seating, r, c, on, out string msg)) return (false, msg);
        Save(on ? "标注加座" : "取消加座标注");
        RenderAll();
        return (true, msg);
    }

    internal void DiagUnmarkBandByCell(string cellIndex)
    {
        var cell = SeatService.CellOf(_seating, cellIndex);
        if (cell != null) TryUnmarkBandAt(cell);
    }

    void TryUnmarkBandAt(SeatCell cell)
    {
        if (!(_mode == "seat" && _editMode && !_compareMode)) return;
        if (cell.Row < 0 || !SeatService.IsBandCell(_seating, cell.Row, cell.Col)) return;
        if (!SeatService.SetExtraBandMark(_seating, cell.Row, cell.Col, false, out string msg)) { SetStatus(msg); return; }
        Save("取消加座标注");
        RenderAll();
        SetStatus(msg);
    }

    static Border MakeDragHandle(string text, string tag) => new()
    {
        Tag = tag, Cursor = Cursors.SizeAll,
        Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6), Padding = new Thickness(4, 2, 4, 2),
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        Child = SeatUi.Lbl(text, 11, true, SeatUi.PrimaryDark, TextAlignment.Center)
    };

    // =====================================================================
    // 座位卡（主阵列 / 加座带已标格 / 讲台侧加座 统一同款）
    // 左上 = 分组方案（未分组灰标）；右上 = 组内分层编号「N号」（1 号最强）
    // 姓名自适应：Viewbox 等比不换行不截断；单行需 <13.5px 且行高足够时折两行；ToolTip 全名
    // =====================================================================
    static Border SmallTag(string text, Brush fg, Brush bg, Brush edge, double fontSize = 9.5, double padX = 4, double padY = 1)
        => new()
        {
            Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(padX, padY, padX, padY),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = text, FontSize = fontSize, FontWeight = FontWeights.SemiBold, Foreground = fg,
                FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
                LineHeight = fontSize + 1.5
            }
        };

    static Border OrderBadge(int n, bool mini)
        => new()
        {
            Width = mini ? 17 : 19, Height = mini ? 17 : 19, CornerRadius = new CornerRadius(9),
            Background = mini ? SeatUi.PrimarySoft : SeatUi.Primary,
            BorderBrush = mini ? SeatUi.PrimaryBorder : Brushes.Transparent, BorderThickness = new Thickness(mini ? 1 : 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = SeatUi.Lbl(n.ToString(), mini ? 9.5 : 10, true, mini ? SeatUi.PrimaryDark : Brushes.White, TextAlignment.Center)
        };

    static readonly FontFamily NameFont = new("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

    static double MeasureNameWidth(string text, double fontSize, FontWeight weight)
    {
        try
        {
            var tf = new Typeface(NameFont, FontStyles.Normal, weight, FontStretches.Normal);
            var ft = new FormattedText(text ?? "", CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight, tf, fontSize,
                Brushes.Black, 1.0);
            return ft.WidthIncludingTrailingWhitespace;
        }
        catch { return (text ?? "").Length * fontSize; }
    }

    /// <summary>姓名自适应：按座位格尺寸分档 + 必要时折两行；Viewbox 等比缩小保证不截断。</summary>
    UIElement BuildNameElement(string name, Brush fg, double cellW, double cellH)
    {
        double availW = Math.Max(26, cellW - 16);
        double availH = Math.Max(16, cellH - 34);
        double w16 = Math.Max(1, MeasureNameWidth(name, 16, FontWeights.SemiBold));
        double eff = availW / w16 * 16;
        if (eff < 13.5 && availH >= 30 && name.Length >= 3)
        {
            int cut = (name.Length + 1) / 2;
            string a = name[..cut], b = name[cut..];
            double w2 = Math.Max(MeasureNameWidth(a, 14.5, FontWeights.SemiBold), MeasureNameWidth(b, 14.5, FontWeights.SemiBold));
            if (w2 > 0 && availW / w2 * 14.5 >= 10.5)
            {
                var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
                double lineMax = Math.Min(20, Math.Max(13, availH / 2 - 0.5));
                foreach (var line in new[] { a, b })
                {
                    sp.Children.Add(new Viewbox
                    {
                        Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                        MaxHeight = lineMax, MaxWidth = availW, HorizontalAlignment = HorizontalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = line, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = fg,
                            FontFamily = NameFont, TextWrapping = TextWrapping.NoWrap
                        }
                    });
                }
                return sp;
            }
        }
        double baseSize = cellW >= 112 && cellH >= 64 ? 16 : cellW >= 96 && cellH >= 56 ? 15 : 14;
        return new Viewbox
        {
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            MaxHeight = 22, MaxWidth = Math.Max(availW + 8, 30),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 1, 0), IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = name, FontSize = baseSize, FontWeight = FontWeights.SemiBold, Foreground = fg,
                FontFamily = NameFont, TextWrapping = TextWrapping.NoWrap
            }
        };
    }

    /// <summary>
    /// r346：点评界面本批选中 / 抽中学生的「大字姓名」——姓名自适应撑满卡片 90% 区域
    /// （Viewbox 等比双向缩放，两字名占满宽度、单字名占满高度），后排也能看清；
    /// 四角小标签与顶部状态位让位给姓名（完整语义仍在卡片 ToolTip）。
    /// </summary>
    UIElement BuildBigNameElement(string name, Brush fg, double cellW, double cellH)
    {
        double boxW = Math.Max(12, cellW * 0.9);
        double boxH = Math.Max(12, cellH * 0.9);
        return new Viewbox
        {
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both,
            MaxWidth = boxW, MaxHeight = boxH,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, Tag = "bigname",
            Child = new TextBlock
            {
                Text = name, FontSize = 64, FontWeight = FontWeights.Bold, Foreground = fg,
                FontFamily = NameFont, TextWrapping = TextWrapping.NoWrap
            }
        };
    }

    // =====================================================================
    // r338 姓名卡四角槽位模型：
    //   左上 = 表扬加权分「表扬 +N」 / 右上 = 提醒加权分「提醒 -N」（0 留空）
    //   左下 = 分组方案胶囊（未分组灰） / 右下 = 组内编号「N号」（未分组留空）
    //   顶部居中 = 状态位（只显示一个：编辑选中 ✓ ＞ 本批序号 ＞ 已抽 ＞ 预填 ＞ 固定）
    // =====================================================================
    internal sealed class SeatCornerInfo
    {
        public string TopLeft = "", TopRight = "", BottomLeft = "", BottomRight = "", Status = "";
        public string GroupColorKey = "";
        public bool FixedNoDraw;   // r347：固定不抽（随机抽人跳过）
    }

    SeatCornerInfo CornerInfoOf(SeatCell cell)
    {
        string sid = cell.StudentId ?? "";
        bool hasPerson = false;
        var pre = string.IsNullOrEmpty(sid) ? PrefillOfCell(cell.Index) : null;
        SeatStudent? preSt = pre == null ? null : _roster.Find(pre.StudentId);
        if (!string.IsNullOrEmpty(sid))
        {
            var st = _roster.Find(sid);
            hasPerson = st != null && !st.Removed;
        }
        else if (preSt != null && !preSt.Removed) hasPerson = true;
        string lookSid = string.IsNullOrEmpty(sid) ? (preSt?.StudentId ?? "") : sid;
        var mg = string.IsNullOrEmpty(lookSid) ? null : SeatService.MemberGroupOf(_groups, lookSid);
        int tier = hasPerson && !string.IsNullOrEmpty(lookSid) ? SeatService.TierOf(_groups, lookSid) : 0;

        var info = new SeatCornerInfo();
        if (hasPerson && !string.IsNullOrEmpty(lookSid))
        {
            var (pScore, rScore) = SeatService.StudentReviewWeights(_reviews, lookSid, _settings);
            if (pScore != 0) info.TopLeft = $"表扬 {SeatService.SignedScore(pScore)}";
            if (rScore != 0) info.TopRight = $"提醒 {SeatService.SignedScore(rScore)}";
            info.BottomLeft = mg != null && !string.IsNullOrWhiteSpace(mg.Name) ? mg.Name.Trim() : "未分组";
            info.GroupColorKey = mg?.ColorKey ?? "";
            if (tier > 0) info.BottomRight = tier + "号";
        }

        bool selected = _pickedCells.Contains(cell.Index);
        bool preHere = string.IsNullOrEmpty(sid) && pre != null;
        bool drawnThisRound = _mode == "review" && !string.IsNullOrEmpty(sid)
                              && _draw.Current?.Drawn.Any(d => d.StudentId == sid) == true;
        int batchNo = _mode == "review" && !string.IsNullOrEmpty(sid) ? _batch.IndexOf(sid) + 1 : 0;
        bool fixedNoDraw = !string.IsNullOrEmpty(sid) && _seating.FixedNotDrawn.Contains(sid, StringComparer.Ordinal);
        info.FixedNoDraw = fixedNoDraw;
        if (selected && (_editMode || !fixedNoDraw)) info.Status = "✓";   // r347：查看态选中也给 ✓（已固定者保留「不抽」角标）
        else if (batchNo > 0) info.Status = batchNo.ToString();
        else if (drawnThisRound) info.Status = "已抽";
        else if (preHere) info.Status = "预填";
        else if (fixedNoDraw) info.Status = "不抽";
        return info;
    }

    Button CellTile(SeatCell cell)
    {
        string sid = cell.StudentId ?? "";
        var st = _roster.Find(sid);
        string name = st == null || st.Removed ? "" : st.Name;
        // OCR 预填候选（仅空格显示）：琥珀底 + 顶部「预填」状态位，未写入正式座位
        var pre = string.IsNullOrEmpty(sid) ? PrefillOfCell(cell.Index) : null;
        string preName = pre == null ? "" : SafeStudentName(pre.StudentId);
        if (pre != null && name.Length == 0) name = preName;
        bool hasPerson = name.Length > 0;
        bool podium = cell.Row < 0;
        bool bandCell = cell.Row >= 0 && SeatService.IsBandCell(_seating, cell.Row, cell.Col);
        var ci = CornerInfoOf(cell);
        int batchNo = _mode == "review" && !string.IsNullOrEmpty(sid) ? _batch.IndexOf(sid) + 1 : 0;
        string attStatus = _session != null && _session.Records.TryGetValue(sid, out var rec) ? rec.Status : "present";
        bool drawnThisRound = _mode == "review" && !string.IsNullOrEmpty(sid)
                              && _draw.Current?.Drawn.Any(d => d.StudentId == sid) == true;
        bool selected = _pickedCells.Contains(cell.Index);
        string seatLabel = SeatNoText(cell);
        string fullTip = string.IsNullOrEmpty(sid)
            ? $"{seatLabel} · 空位"
            : $"{seatLabel} · {name}"
              + (ci.BottomLeft.Length > 0 ? $" · {ci.BottomLeft}{(ci.BottomRight.Length > 0 ? " " + ci.BottomRight : "")}" : " · 未分组")
              + (ci.TopLeft.Length > 0 ? $" · {ci.TopLeft}" : "")
              + (ci.TopRight.Length > 0 ? $" · {ci.TopRight}" : "")
              + (ci.FixedNoDraw ? " · 固定不抽（随机抽人跳过）" : "");

        var btn = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(10), FocusVisualStyle = null,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Tag = "cell:" + cell.Index
        };

        if (!hasPerson)
        {
            // 空位：虚线圆角框 + 「＋ 空位」（主阵列 / 加座已标格 / 讲台侧 同一风格）
            var ep = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 4)
            };
            double plusSize = podium ? 12 : 14;
            ep.Children.Add(new TextBlock
            {
                Text = "＋", FontSize = plusSize, Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0xBE, 0xCC)),
                HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Microsoft YaHei UI")
            });
            ep.Children.Add(SeatUi.Lbl("空位", podium ? 10 : 11.5, false, SeatUi.Hint, TextAlignment.Center));
            btn.Content = SeatUi.DashedBox(ep, EmptyStroke, null, 10);
            btn.ToolTip = pre != null ? $"{seatLabel} · OCR 预填候选：{preName}" : fullTip;
        }
        else
        {
            Brush bg = SeatUi.Paper, edge = SeatUi.CardEdge, nameFg = SeatUi.Ink;
            double bw = 1;
            bool dashed = false;
            if (pre != null) { bg = SeatUi.WarnSoft; edge = SeatUi.WarnBorder; dashed = true; nameFg = SeatUi.Warn; }
            if (_mode == "seat")
            {
                if (selected) { bg = SeatUi.PrimarySoft; edge = SeatUi.Primary; bw = 1.5; nameFg = SeatUi.PrimaryDark; dashed = false; }
            }
            else if (_mode == "attendance")
            {
                switch (attStatus)
                {
                    case "late": bg = LateBg; edge = LateEdge; break;
                    case "leave": bg = LeaveBg; edge = LeaveEdge; break;
                    case "absent": bg = AbsentBg; edge = AbsentEdge; break;
                }
            }
            else if (_mode == "review")
            {
                // r338：左区与右栏页签解耦 —— 不论右栏停在点评卡片 / 小组得分 / 个人榜，左区同样显示本批高亮与本轮已抽
                if (batchNo > 0) { bg = SeatUi.PrimarySoft; edge = SeatUi.Primary; bw = 1.5; nameFg = SeatUi.PrimaryDark; dashed = false; }
                else if (drawnThisRound) { bg = DrawnBg; edge = DrawnEdge; dashed = true; nameFg = SeatUi.Muted; }
            }
            if (selected && _mode != "seat") { bg = SeatUi.PrimarySoft; edge = SeatUi.Primary; bw = 1.5; dashed = false; }
            // r346：点评界面本批选中 / 抽中的学生 → 姓名放大自适应撑满卡片 90% 空间（四角小标签让位给大字姓名）
            bool bigName = _mode == "review" && batchNo > 0;
            if (bigName) bw = 2;

            double cellW = podium ? 88 : _estCellW;
            double cellH = podium ? 50 : _estCellH;
            var inner = bigName
                ? new Grid { Margin = new Thickness(Math.Round(cellW * 0.05), Math.Round(cellH * 0.05), Math.Round(cellW * 0.05), Math.Round(cellH * 0.05)) }
                : new Grid { Margin = new Thickness(8, 8, 6, 6) };
            var corners = new Grid { Margin = new Thickness(4, 3, 4, 3), IsHitTestVisible = false };

            UIElement nameEl = bigName
                ? BuildBigNameElement(name, nameFg, cellW, cellH)
                : BuildNameElement(name, nameFg, cellW, cellH);

            if (_mode == "attendance")
            {
                var (txt, fg, stbg, stedge) = attStatus switch
                {
                    "late" => ("迟到", SeatUi.Warn, SeatUi.WarnSoft, SeatUi.WarnBorder),
                    "leave" => ("请假", SeatUi.PrimaryDark, SeatUi.PrimarySoft, SeatUi.PrimaryBorder),
                    "absent" => ("缺勤", SeatUi.Danger, SeatUi.DangerSoft, SeatUi.DangerBorder),
                    _ => ("✓ 出勤", SeatUi.Success, Brushes.Transparent, Brushes.Transparent)
                };
                var statBorder = new Border
                {
                    Background = stbg, BorderBrush = stedge, BorderThickness = new Thickness(stedge == Brushes.Transparent ? 0 : 1),
                    CornerRadius = new CornerRadius(7), Padding = attStatus == "present" ? new Thickness(1, 1, 2, 1) : new Thickness(5, 1, 5, 1),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = txt, FontSize = cellW >= 96 ? 10 : 9, FontWeight = attStatus == "present" ? FontWeights.Normal : FontWeights.SemiBold,
                        Foreground = fg, FontFamily = new FontFamily("Microsoft YaHei UI")
                    }
                };
                var center = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                center.Children.Add(nameEl);
                center.Children.Add(new Border { Child = statBorder, Margin = new Thickness(0, 2, 0, 0) });
                inner.Children.Add(center);
            }
            else
            {
                inner.Children.Add(nameEl);
            }

            double tagSize = cellW >= 104 ? 9 : cellW >= 92 ? 8.5 : cellW >= 82 ? 8 : 7.5;
            double tagPadX = cellW >= 100 ? 4 : 3;
            double tierSize = Math.Min(9.5, tagSize + 1);
            double innerW = Math.Max(30, cellW - 14);

            // r338：四角（左上表扬分 / 右上提醒分）与顶部居中状态位同排 —— 卡片变窄时逐级让位，
            // 保证「表扬 +5」「提醒 -1」与状态徽标不重叠：① 去掉空格「表扬+5」② 只留带符号数字「+5 / -1」
            // ③ 缩小字号 / 内边距（完整语义仍在卡片 ToolTip 与状态行口径里）。
            string tlText = ci.TopLeft, trText = ci.TopRight;
            bool hasStatus = ci.Status.Length > 0;
            bool statusIsBadge = hasStatus && (ci.Status == "✓" || int.TryParse(ci.Status, out _));
            double badgeD = cellW >= 100 ? 19 : cellW >= 88 ? 17 : 15;
            double TagBoxW(string t) => t.Length == 0 ? 0 : Math.Ceiling(MeasureNameWidth(t, tagSize, FontWeights.SemiBold)) + tagPadX * 2 + 2;
            double StatusBoxW() => !hasStatus ? 0 : statusIsBadge ? badgeD : TagBoxW(ci.Status);
            bool needFit = (tlText.Length > 0 || trText.Length > 0) && (hasStatus || (tlText.Length > 0 && trText.Length > 0));
            if (needFit)
            {
                for (int stage = 0; stage < 5; stage++)
                {
                    double lw = TagBoxW(tlText), rw = TagBoxW(trText), sw = StatusBoxW();
                    double need = lw > 0 && rw > 0 ? lw + rw + (hasStatus ? sw + 6 : 0)
                                : lw > 0 ? 2 * (lw + 3) + sw
                                : 2 * (rw + 3) + sw;
                    if (need <= innerW) break;
                    if (stage == 0)
                    {
                        tlText = tlText.Replace(" ", "");
                        trText = trText.Replace(" ", "");
                    }
                    else if (stage == 1)
                    {
                        tagSize = Math.Max(7, tagSize - 1);
                        tagPadX = 2;
                        tierSize = Math.Min(9.5, tagSize + 1);
                    }
                    else if (stage == 2)
                    {
                        tagSize = Math.Max(6.5, tagSize - 0.5);
                        tagPadX = 2;
                        tierSize = Math.Min(9.5, tagSize + 1);
                    }
                    else if (stage == 3)
                    {
                        static string SignedOnly(string label)
                        {
                            int k = label.IndexOfAny(new[] { '+', '-' });
                            return k >= 0 ? label[k..].Replace(" ", "") : label.Replace(" ", "");
                        }
                        tlText = SignedOnly(ci.TopLeft);
                        trText = SignedOnly(ci.TopRight);
                    }
                    else
                    {
                        tagSize = Math.Max(6, tagSize - 0.5);
                        tagPadX = 2;
                    }
                }
            }

            // 左上：表扬加权分（0 留空）
            if (tlText.Length > 0)
            {
                var pTag = SmallTag(tlText, SeatUi.Success, SeatUi.SuccessSoft, SeatUi.SuccessBorder, tagSize, tagPadX, 1);
                pTag.HorizontalAlignment = HorizontalAlignment.Left;
                pTag.VerticalAlignment = VerticalAlignment.Top;
                pTag.ToolTip = ci.TopLeft;
                corners.Children.Add(pTag);
            }
            // 右上：提醒加权分（0 留空）
            if (trText.Length > 0)
            {
                var rTag = SmallTag(trText, SeatUi.Warn, SeatUi.WarnSoft, SeatUi.WarnBorder, tagSize, tagPadX, 1);
                rTag.HorizontalAlignment = HorizontalAlignment.Right;
                rTag.VerticalAlignment = VerticalAlignment.Top;
                rTag.ToolTip = ci.TopRight;
                corners.Children.Add(rTag);
            }
            // 左下：分组方案胶囊（沿用组色；未分组灰胶囊）
            if (ci.BottomLeft.Length > 0)
            {
                string gTxt = ci.BottomLeft.Length > 4 ? ci.BottomLeft[..4] + "…" : ci.BottomLeft;
                Border gTag;
                if (ci.GroupColorKey.Length > 0)
                {
                    var (gfg, gbg, gedge) = SeatUi.TagColors(ci.GroupColorKey);
                    gTag = SmallTag(gTxt, gfg, gbg, gedge, tagSize, tagPadX, 1);
                    gTag.ToolTip = ci.BottomLeft;
                }
                else gTag = SmallTag(gTxt, SeatUi.Muted, MemberTagBg, MemberTagEdge, tagSize, tagPadX, 1);
                gTag.HorizontalAlignment = HorizontalAlignment.Left;
                gTag.VerticalAlignment = VerticalAlignment.Bottom;
                corners.Children.Add(gTag);
            }
            // 右下：分组方案内编号「N号」（未分组留空）
            if (ci.BottomRight.Length > 0)
            {
                var tierTb = new TextBlock
                {
                    Text = ci.BottomRight, FontSize = tierSize, FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x7C, 0x8B, 0xA1)),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 1, 0), FontFamily = new FontFamily("Microsoft YaHei UI"),
                    IsHitTestVisible = false
                };
                corners.Children.Add(tierTb);
            }
            // 顶部居中状态位：只显示一个（编辑选中 ✓ ＞ 本批序号 ＞ 已抽 ＞ 预填 ＞ 固定）
            if (ci.Status.Length > 0)
            {
                UIElement badge;
                if (ci.Status == "✓")
                {
                    badge = new Border
                    {
                        Width = badgeD, Height = badgeD, CornerRadius = new CornerRadius(badgeD / 2), Background = SeatUi.Primary,
                        Child = SeatUi.Lbl("✓", badgeD >= 17 ? 10 : 8.5, true, Brushes.White, TextAlignment.Center)
                    };
                }
                else if (int.TryParse(ci.Status, out int bn) && bn > 0)
                {
                    badge = new Border
                    {
                        Width = badgeD, Height = badgeD, CornerRadius = new CornerRadius(badgeD / 2), Background = SeatUi.Primary,
                        IsHitTestVisible = false,
                        Child = SeatUi.Lbl(bn.ToString(), badgeD >= 19 ? 10 : badgeD >= 17 ? 9.5 : 8.5, true, Brushes.White, TextAlignment.Center)
                    };
                }
                else if (ci.Status == "已抽")
                    badge = SmallTag("已抽", SeatUi.Hint, new SolidColorBrush(Color.FromRgb(0xF7, 0xF8, 0xFA)),
                        new SolidColorBrush(Color.FromRgb(0xDC, 0xE1, 0xE8)), tagSize, tagPadX, 1);
                else if (ci.Status == "预填")
                    badge = SmallTag("预填", SeatUi.Warn, SeatUi.WarnSoft, SeatUi.WarnBorder, tagSize, tagPadX, 1);
                else
                {
                    badge = SmallTag("不抽", SeatUi.PrimaryDark, SeatUi.PrimarySoft, SeatUi.PrimaryBorder, tagSize, tagPadX, 1);
                    if (badge is FrameworkElement fbn) fbn.ToolTip = "固定不抽：随机抽人时自动跳过该学生（再点选卡片可取消）";
                }
                if (badge is FrameworkElement bfe)
                {
                    bfe.HorizontalAlignment = HorizontalAlignment.Center;
                    bfe.VerticalAlignment = VerticalAlignment.Top;
                    bfe.Margin = new Thickness(0, 0, 0, 0);
                    bfe.IsHitTestVisible = false;
                }
                corners.Children.Add(badge);
            }

            var layers = new Grid();
            layers.Children.Add(inner);
            if (!bigName) layers.Children.Add(corners);
            UIElement visual = dashed
                ? SeatUi.DashedBox(layers, edge, bg, 10, 1, 3.5, 2.5)
                : new Border { Background = bg, BorderBrush = edge, BorderThickness = new Thickness(bw), CornerRadius = new CornerRadius(10), Child = layers };
            btn.Content = visual;
            btn.ToolTip = pre != null
                ? $"{seatLabel} · OCR 预填候选：{preName}（调整座位时点此格采纳，或点卡片「全部写入座位」）"
                : fullTip;
        }

        // 加座带已标格（无论空位/有学生）：编辑态右键取消标注；空位可直接取消
        bool bandEmpty = bandCell && _mode == "seat" && _editMode && !_compareMode && string.IsNullOrEmpty(cell.StudentId);
        if (bandCell && _mode == "seat" && _editMode && !_compareMode)
        {
            string tipBase = btn.ToolTip as string ?? fullTip;
            if (!tipBase.Contains("右键取消加座标注", StringComparison.Ordinal))
                btn.ToolTip = tipBase + (bandEmpty
                    ? "（点右上角 × 或右键取消加座标注；触屏也可长按 0.6 秒）"
                    : "（右键取消加座标注）");
            btn.MouseRightButtonUp += (_, e) =>
            {
                if (!string.IsNullOrEmpty(sid))
                { SetStatus("该加座已有学生，请先移出学生再取消加座标注"); e.Handled = true; return; }
                TryUnmarkBandAt(cell);
                e.Handled = true;
            };
        }

        // r342：已标加座空位卡右上角 × 角标（触屏无键鼠时取消标注的主路径；28px 触控区）
        if (bandEmpty)
        {
            btn.Content = WrapWithUnmarkBadge(btn, cell);
            // 触屏兜底：长按 0.6 秒取消标注（移动超过 8px 或提前松手取消长按）
            btn.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 1) StartBandLongPress(cell, e.GetPosition(_seatHost));
            };
            btn.PreviewMouseMove += (_, e) =>
            {
                if (_longPressCell.Length == 0) return;
                var p = e.GetPosition(_seatHost);
                if (Math.Abs(p.X - _longPressOrigin.X) > 8 || Math.Abs(p.Y - _longPressOrigin.Y) > 8) CancelBandLongPress();
            };
            btn.PreviewMouseLeftButtonUp += (_, _) => CancelBandLongPress();
            btn.LostMouseCapture += (_, _) => CancelBandLongPress();
        }

        btn.Click += (_, _) => OnCellClick(cell.Index);
        return btn;
    }

    // ---- r342 触屏取消加座标注：× 角标 + 长按兜底 ----
    DispatcherTimer? _longPressTimer;
    string _longPressCell = "";
    Point _longPressOrigin;
    string _suppressClickCell = "";

    /// <summary>加座空位卡右上角 × 角标：18px 圆点 + 28px 触控热区，点击即取消该格加座标注。</summary>
    UIElement WrapWithUnmarkBadge(Button card, SeatCell cell)
    {
        var baseVisual = card.Content as UIElement;
        card.Content = null;
        var xDot = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = SeatUi.Danger,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "×", Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0), FontFamily = new FontFamily("Microsoft YaHei UI")
            }
        };
        var xHit = new Button
        {
            Content = xDot, Width = 28, Height = 28, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Style = SeatUi.FlatBtnStyle(14),
            FocusVisualStyle = null, Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -2, -2, 0), Tag = "bandx:" + cell.Index,
            ToolTip = "取消加座标注（用鼠标右键 / 触屏长按也可以）"
        };
        xHit.PreviewMouseLeftButtonDown += (_, _) => CancelBandLongPress();
        xHit.Click += (_, e) =>
        {
            e.Handled = true;
            TryUnmarkBandAt(cell);
        };
        var host = new Grid();
        if (baseVisual != null) host.Children.Add(baseVisual);
        host.Children.Add(xHit);
        return host;
    }

    void StartBandLongPress(SeatCell cell, Point origin)
    {
        CancelBandLongPress();
        _longPressOrigin = origin;
        _longPressCell = cell.Index;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_longPressCell != cell.Index) return;
            _longPressCell = "";
            _suppressClickCell = cell.Index;
            TryUnmarkBandAt(cell);
        };
        _longPressTimer = t;
        t.Start();
    }

    void CancelBandLongPress()
    {
        _longPressTimer?.Stop();
        _longPressTimer = null;
        _longPressCell = "";
    }

    // =====================================================================
    // 考勤标记笔（r338：工具栏已移到底部操作坞，见 SeatWindow.Dock.cs）
    // =====================================================================
    Button PenChip(string text, string status, Brush dot)
    {
        bool active = _attPen == status;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!active) sp.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = dot, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        sp.Children.Add(SeatUi.Lbl(text, 12, active, active ? dot : SeatUi.Body));
        var b = new Button
        {
            Height = 26, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 2, 0),
            Cursor = Cursors.Hand, FocusVisualStyle = null, Style = SeatUi.FlatBtnStyle(6),
            Background = active ? SeatUi.PrimarySoft : Brushes.Transparent,
            BorderBrush = active ? SeatUi.PrimaryBorder : Brushes.Transparent, BorderThickness = new Thickness(1),
            Content = sp,
            ToolTip = status.Length == 0 ? "每点一次学生，按 出勤→迟到→请假→缺勤 循环" : $"选「{text}」为标记笔，再点学生即标为{text}"
        };
        b.Click += (_, _) => { _attPen = status; RenderAll(); };
        return b;
    }

    // =====================================================================
    // 顶部提示卡（对照图 / OCR 预填 / 新手引导）
    // =====================================================================
    UIElement BuildCompareCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(SeatUi.Lbl("图片版对照落位（主路径 · 原图只读垫底，零联网零密钥）：点下方座位格 → 从本地名单挑人落位",
            12, true, SeatUi.Primary));
        try
        {
            sp.Children.Add(new Image
            {
                Source = new BitmapImage(new Uri(_compareImage!)),
                Stretch = Stretch.Uniform, MaxHeight = 200, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }
        catch { }
        return SeatUi.Card(sp, SeatUi.Surface, SeatUi.PrimaryBorder, 10, new Thickness(12), new Thickness(0, 0, 0, 10));
    }

    UIElement BuildPrefillCard()
    {
        var pre = new StackPanel();
        pre.Children.Add(SeatUi.Lbl($"OCR 预填候选 {_prefill.Items.Count} 条待确认（未写入座位）", 13, true, SeatUi.Ink));
        var names = string.Join("、", _prefill.Items.Take(5).Select(p =>
            $"{SeatNoText(SeatService.CellOf(_seating, p.CellIndex) ?? new SeatCell { Index = p.CellIndex })} {SafeStudentName(p.StudentId)}"));
        pre.Children.Add(SeatUi.Lbl($"{names}{(_prefill.Items.Count > 5 ? " …" : "")}。"
            + "这是候选层：调整座位时点预填格可逐条采纳，或点「全部写入座位」一次确认（自动备份，可撤销）。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 3, 0, 8)));
        var preRow = new StackPanel { Orientation = Orientation.Horizontal };
        var bAll = SeatUi.Btn("全部写入座位", 30, true, 12);
        var bClear = SeatUi.Btn("清空预填", 30, pad: 12);
        bAll.Margin = new Thickness(0, 0, 8, 0);
        bAll.Click += (_, _) => AcceptAllPrefill();
        bClear.Click += (_, _) => ClearPrefill();
        preRow.Children.Add(bAll); preRow.Children.Add(bClear);
        pre.Children.Add(preRow);
        return SeatUi.Card(pre, SeatUi.WarnSoft, SeatUi.WarnBorder, 10, new Thickness(12), new Thickness(0, 0, 0, 10));
    }

    void AddGuideCard(StackPanel host)
    {
        int activeTotal = _roster.ActiveStudents.Count;
        int seatedMain = _seating.Cells.Count(c => c.Row >= 0 && !c.Index.StartsWith("ex:", StringComparison.Ordinal)
                                                   && !string.IsNullOrWhiteSpace(c.StudentId));
        if (activeTotal == 0)
        {
            var guide = new StackPanel();
            guide.Children.Add(SeatUi.Lbl("还没有名单，所以座位表是空的。", 13.5, true, SeatUi.Ink));
            guide.Children.Add(SeatUi.Lbl("点「导入与排座」选择 .cbroster / .xlsx / .csv 名单文件（只含姓名与学号，不含成绩）；"
                + "导入后可以按名单顺序一键排座，或进入调整座位手动落位。", 11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 3, 0, 8)));
            var b = SeatUi.Btn("导入名单…", 30, true, 14);
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.Click += (_, _) => OpenImport();
            guide.Children.Add(b);
            host.Children.Add(SeatUi.Card(guide, SeatUi.PrimarySoft, SeatUi.PrimaryBorder, 10, new Thickness(12), new Thickness(0, 0, 0, 10)));
        }
        else if (seatedMain == 0)
        {
            var guide = new StackPanel();
            guide.Children.Add(SeatUi.Lbl($"已导入名单 {activeTotal} 人，还没排座位。", 13.5, true, SeatUi.Ink));
            guide.Children.Add(SeatUi.Lbl("下一步：① 点「按名单顺序一键排座」自动从第 1 排左到右落位；"
                + "或 ② 点「调整座位」手动排：先点右侧未排座学生 → 再点座位格（也可先点座槽再点学生）。"
                + "排好后点「完成调整」，之后还能拖拽两人 / 两组 / 两列 / 两行对调。", 11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 3, 0, 8)));
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var bAuto = SeatUi.Btn("按名单顺序一键排座", 30, true, 14);
            var bEdit = SeatUi.Btn("进入调整座位", 30, pad: 14);
            var bImport = SeatUi.Btn("重新导入名单…", 30, pad: 14);
            bAuto.Margin = new Thickness(0, 0, 8, 0);
            bEdit.Margin = new Thickness(0, 0, 8, 0);
            bAuto.Click += (_, _) => AutoArrangeSeats(true);
            bEdit.Click += (_, _) => SetEditMode(true);
            bImport.Click += (_, _) => OpenImport();
            row.Children.Add(bAuto); row.Children.Add(bEdit); row.Children.Add(bImport);
            guide.Children.Add(row);
            host.Children.Add(SeatUi.Card(guide, SeatUi.PrimarySoft, SeatUi.PrimaryBorder, 10, new Thickness(12), new Thickness(0, 0, 0, 10)));
        }
    }

    // =====================================================================
    // 编辑批量条 + 状态条
    // =====================================================================
    UIElement BuildBatchBar()
    {
        var bar = new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11), Padding = new Thickness(13, 7, 12, 7), Margin = new Thickness(0, 10, 0, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(16, 24, 40), Opacity = 0.09, BlurRadius = 12, ShadowDepth = 3, Direction = 270
            }
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(SeatUi.Lbl($"已选 {_pickedCells.Count} 个座位", 13.5, true, SeatUi.PrimaryDark));
        left.Children.Add(new Border { Width = 1, Height = 20, Background = SeatUi.Line, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });

        Button Add(string text, Action act, string kind = "ghost", bool enabled = true, string tip = "")
        {
            var b = SeatUi.BtnKind(text, 34, kind, 11, 8, 13);
            b.Margin = new Thickness(0, 0, 6, 0);
            b.IsEnabled = enabled;
            if (tip.Length > 0) b.ToolTip = tip;
            b.Click += (_, _) => act();
            left.Children.Add(b);
            return b;
        }
        bool allFixed = PickedAllFixed();
        string fixedLabel = allFixed ? "取消固定不抽" : "设为固定不抽";
        string fixedTip = allFixed
            ? "取消后这几位恢复参与随机抽人"
            : "随机抽人（点评页底坞「随机抽人」）时自动跳过这几位学生";
        if (_editMode)
        {
            Add("交换位置", SwapPickedCells, "ghost", _pickedCells.Count == 2);
            Add("移出座位", ClearPickedSeats);
            Add("整组对调…", SwapPickedGroups, "ghost", PickedGroupIds().Count == 2);
            Add(fixedLabel, MarkPickedFixed, "soft", true, fixedTip);
            if (_pickedCells.Any(i => { var cc = SeatService.CellOf(_seating, i); return cc != null && cc.Row >= 0 && SeatService.IsBandCell(_seating, cc.Row, cc.Col); }))
                Add("取消加座标注", UnmarkPickedBand, "ghost");
        }
        else
        {
            // r347：查看态选中 → 只给「固定不抽」这一件事（交换 / 移出等排座操作去「调整座位」）
            Add(fixedLabel, MarkPickedFixed, "primary", true, fixedTip);
            left.Children.Add(SeatUi.Lbl(allFixed ? "取消后恢复参与随机抽人" : "随机抽人时自动跳过这几位", 11.5, false, SeatUi.Muted));
        }

        Grid.SetColumn(left, 0);
        g.Children.Add(left);
        var cancel = SeatUi.BtnKind("取消选择", 34, "link", 8, 8, 13);
        cancel.Click += (_, _) => { _pickedCells.Clear(); RenderAll(); };
        Grid.SetColumn(cancel, 1);
        g.Children.Add(cancel);
        bar.Child = g;
        return bar;
    }

    List<string> PickedGroupIds()
        => _pickedCells.Select(i => SeatService.PositionGroupOf(_seating, i)?.Id)
            .Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).Distinct(StringComparer.Ordinal).ToList();

    void SwapPickedCells()
    {
        if (_pickedCells.Count != 2) { MessageBox.Show(OwnerWin, "请点选正好两个座位。", "交换位置"); return; }
        string a = _pickedCells[0], b = _pickedCells[1];
        string nmA = SeatNameAt(a), nmB = SeatNameAt(b);
        BackupBeforeOverwrite("两座交换前");
        if (!SeatService.SwapCells(_seating, a, b, out string err)) { SetStatus(err); return; }
        _pickedCells.Clear();
        Save("两座交换");
        RenderAll();
        SetStatus($"已交换：{nmA} ↔ {nmB} · 可点「撤销」一步回退");
    }

    void ClearPickedSeats()
    {
        if (_pickedCells.Count == 0) return;
        var names = _pickedCells.Select(i => SeatNameAt(i)).Where(n => n != "空位").ToList();
        if (names.Count == 0) { _pickedCells.Clear(); RenderAll(); return; }
        if (MessageBox.Show(OwnerWin, $"把 {string.Join("、", names)} 移出座位？只清座位、不删学生；可一步撤销。", "移出座位",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        BackupBeforeOverwrite("移出座位前");
        foreach (var idx in _pickedCells) SeatService.SetCellStudent(_seating, idx, null);
        _pickedCells.Clear();
        Save("移出座位");
        RenderAll();
        SetStatus($"已移出 {names.Count} 人到「未排座学生」· 可点「撤销」一步回退");
    }

    void SwapPickedGroups()
    {
        var gids = PickedGroupIds();
        if (gids.Count != 2) { MessageBox.Show(OwnerWin, "请选中分属两个不同位置小组的座位（或用「更多设置 → 组设置 / 整组对调」）。", "整组对调"); return; }
        string err;
        BackupBeforeOverwrite("整组对调前");
        if (!SeatService.TrySwapPositionGroups(_seating, gids[0], gids[1], onlyPeople: false, out err)) { SetStatus(err); return; }
        _pickedCells.Clear();
        Save("整组对调");
        RenderAll();
        SetStatus("已整组对调（按座槽逐一交换，空位随槽）· 可点「撤销」一步回退");
    }

    void UnmarkPickedBand()
    {
        var band = _pickedCells.Select(i => SeatService.CellOf(_seating, i))
            .Where(c => c != null && c.Row >= 0 && SeatService.IsBandCell(_seating, c.Row, c.Col)).ToList();
        if (band.Count == 0) { SetStatus("请先选中加座带里的格（空白格在编辑态点「＋」即可标注）"); return; }
        int done = 0, skipped = 0;
        foreach (var c in band)
        {
            if (SeatService.SetExtraBandMark(_seating, c!.Row, c.Col, false, out string msg)) done++;
            else { skipped++; SetStatus(msg); }
            _ = skipped;
        }
        _pickedCells.Clear();
        if (done > 0) { Save("取消加座标注"); RenderAll(); SetStatus($"已取消 {done} 个加座标注（格子留空，不再占座）"); }
    }

    /// <summary>选中座位上的学生是否全部已在固定不抽名单（决定切换按钮显示「设」还是「取消」）。</summary>
    bool PickedAllFixed()
    {
        var sids = PickedStudentIds();
        return sids.Count > 0 && sids.All(s => _seating.FixedNotDrawn.Contains(s));
    }

    List<string> PickedStudentIds()
        => _pickedCells.Select(i => SeatService.CellOf(_seating, i)?.StudentId ?? "")
                       .Where(s => s.Length > 0).Distinct().ToList();

    /// <summary>固定不抽可切换：全已固定时取消，否则设为固定不抽。</summary>
    void MarkPickedFixed()
    {
        var sids = PickedStudentIds();
        if (sids.Count == 0) { SetStatus("请先点选带学生的座位（点一下学生卡即可选中），再设固定不抽"); return; }
        bool cancel = PickedAllFixed();
        int n = 0;
        foreach (var sid in sids)
        {
            if (cancel)
            {
                if (_seating.FixedNotDrawn.Remove(sid)) n++;
            }
            else if (!_seating.FixedNotDrawn.Contains(sid)) { _seating.FixedNotDrawn.Add(sid); n++; }
        }
        _pickedCells.Clear();
        Save(cancel ? "取消固定不抽" : "固定不抽名单");
        RenderAll();
        SetStatus(cancel
            ? $"已取消 {n} 人的固定不抽（恢复参与随机抽人）"
            : n > 0 ? $"已把 {n} 人设为固定不抽（随机抽人跳过）" : "选中座位的学生都已是固定不抽");
    }

    /// <summary>r339：按模式生成统计段 + 默认状态文案（原底坞状态行左侧；正常态移到页头与标题同一行，嵌入态仍留在状态行）。</summary>
    (StackPanel Panel, string RightDefault) ComposeStats()
    {
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        void AddText(string text, bool bold = false, Brush? fg = null)
            => left.Children.Add(SeatUi.Lbl(text, 11.5, bold, fg ?? SeatUi.Body));
        void AddDot(Brush color, string text, int count, bool boldNum = true)
        {
            left.Children.Add(SeatUi.Dot(color, 6));
            left.Children.Add(SeatUi.Lbl(text + " ", 11.5, false, SeatUi.Body, margin: new Thickness(4, 0, 0, 0)));
            left.Children.Add(SeatUi.Lbl(count.ToString(), 11.5, boldNum, SeatUi.Ink, margin: new Thickness(0, 0, 8, 0)));
        }
        // r340：统计后括号说明改为小问号，悬停看全文，让页头右侧腾出控件空间
        void AddQuestion(string tip)
        {
            left.Children.Add(new Border
            {
                Width = 15, Height = 15, CornerRadius = new CornerRadius(7.5),
                Background = new SolidColorBrush(Color.FromRgb(0xF4, 0xF7, 0xFB)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xB9, 0xC6, 0xD8)), BorderThickness = new Thickness(1),
                Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = tip, Child = SeatUi.Lbl("?", 10, true, SeatUi.PrimaryDark, TextAlignment.Center)
            });
        }

        int mainSlots = SeatService.MainCols(_seating) * SeatService.MainRows(_seating);
        int seatedMain = _seating.Cells.Count(c => c.Row >= 0 && SeatService.IsMainCell(_seating, c.Row, c.Col) && !string.IsNullOrWhiteSpace(c.StudentId));
        int bandSlots = _seating.ExtraSeats?.Count ?? 0;
        int seatedBand = _seating.Cells.Count(c => c.Row >= 0 && SeatService.IsBandCell(_seating, c.Row, c.Col) && !string.IsNullOrWhiteSpace(c.StudentId));
        int podiumSlots = _seating.ExtraZones.Where(z => z.Anchor is "podium-left" or "podium-right").Sum(z => z.Slots.Count);
        int seatedPodium = _seating.Cells.Count(c => c.Row < 0 && !string.IsNullOrWhiteSpace(c.StudentId));
        int unseated = UnseatedStudents().Count;
        int emptyMain = mainSlots - seatedMain;

        string rightDefault;
        if (_mode == "seat")
        {
            AddText("已排座 ", false); AddText($"{seatedMain + seatedBand + seatedPodium} / {mainSlots + bandSlots + podiumSlots}", true);
            AddText("　主阵列 ", false); AddText($"{seatedMain} / {mainSlots}", true);
            AddText(" · 网格加座 ", false); AddText($"{seatedBand} / {bandSlots}", true);
            if (podiumSlots > 0) { AddText(" · 讲台侧 ", false); AddText($"{seatedPodium} / {podiumSlots}", true); }
            AddText(" · 未排 ", false); AddText(unseated.ToString(), true); AddText(" 人 · 空位 ", false);
            AddText(emptyMain.ToString(), true);
            AddQuestion("虚线 = 空位，空白格 = 无座位");
            GroupDims(out int gc, out int gr);
            rightDefault = $"网格 {_seating.Cols} 列 × {_seating.Rows} 排 · 位置小组 {gc} 列 × {gr} 行 · 组内编号 1号~{_groups.Active?.Groups.Select(g2 => g2.StudentIds.Count).DefaultIfEmpty(0).Max() ?? 0}号"
                           + (_seating.FixedNotDrawn.Count > 0 ? $" · 固定不抽 {_seating.FixedNotDrawn.Count} 人" : "");
        }
        else if (_mode == "attendance")
        {
            int cPresent = 0, cLate = 0, cLeave = 0, cAbsent = 0;
            foreach (var st in _roster.ActiveStudents)
            {
                string s2 = _session != null && _session.Records.TryGetValue(st.StudentId, out var r) ? r.Status : "present";
                switch (s2) { case "late": cLate++; break; case "leave": cLeave++; break; case "absent": cAbsent++; break; default: cPresent++; break; }
            }
            AddDot(SeatUi.Success, "出勤", cPresent);
            AddDot(LateDot, "迟到", cLate);
            AddDot(SeatUi.Primary, "请假", cLeave);
            AddDot(SeatUi.Danger, "缺勤", cAbsent);
            AddText("· 已排 ", false); AddText((seatedMain + seatedBand + seatedPodium).ToString(), true);
            AddText(" 人 · 未排 ", false); AddText(unseated.ToString(), true); AddText(" 人", false);
            rightDefault = "记录只存本机，不随数据包下发";
        }
        else if (_reviewTab == "students")
        {
            AddText("个人榜按 ", false); AddText("累计得分", true);
            AddText(" 排名 · 同分并列 · 含未分组 · 换座 / 换组不影响得分", false);
            rightDefault = "个人得分口径与小组得分一致";
        }
        else if (_reviewTab == "scores")
        {
            AddText("座位卡 ", false); AddText("左上表扬分 · 右上提醒分 · 左下小组 · 右下编号", true);
            AddText(" · 换座不影响编号", false);
            var act = _groups.Active;
            int people = act?.Groups.Sum(g2 => g2.StudentIds.Count) ?? 0;
            rightDefault = act == null ? "尚未选择分组方案" : $"当前统计方案：{act.Name}（{act.Groups.Count} 组 · {people} 人）";
        }
        else
        {
            int cPra = _reviews.Events.Count(e => !e.Revoked && e.Kind == "praise");
            int cRem = _reviews.Events.Count(e => !e.Revoked && e.Kind == "reminder");
            AddDot(SeatUi.Success, "表扬", cPra);
            AddDot(LateDot, "提醒", cRem);
            AddText("· 本批 ", false); AddText(_batch.Count.ToString(), true);
            AddText(" 人", false);
            AddQuestion("顶部居中序号 1/2/3 为点评顺序 · 灰底「已抽」为本轮此前抽过");
            rightDefault = $"左上表扬 + / 右上提醒 - / 左下小组 / 右下编号 · 已自动保存 {_lastSavedAt:HH:mm}";
        }
        return (left, rightDefault);
    }

    /// <summary>r339：底部操作坞的状态栏（高 22px，浅灰状态消息）。正常态左侧统计已移到页头与标题同一行（此处只显示「已选中 N 个座槽…」等状态）；嵌入态仍在状态行并排显示统计。</summary>
    UIElement BuildStatusBar(bool includeStats)
    {
        var (left, rightDefault) = ComposeStats();
        var g = new Grid { Height = 22 };
        g.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = includeStats ? GridLength.Auto : new GridLength(1, GridUnitType.Star)
        });
        if (includeStats) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string show = string.IsNullOrEmpty(_statusText) ? rightDefault : _statusText;
        _status = SeatUi.Lbl(show, 11.5, false, SeatUi.Hint, includeStats ? TextAlignment.Right : TextAlignment.Left);
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.ToolTip = _statusText.Length > 0 ? _statusText : rightDefault;
        if (includeStats)
        {
            Grid.SetColumn(left, 0);
            g.Children.Add(left);
            _status.Margin = new Thickness(12, 0, 0, 0);
            _status.MaxWidth = 460;
            Grid.SetColumn(_status, 1);
        }
        g.Children.Add(_status);
        return g;
    }

    /// <summary>r339：页头统计（与「座位表 · 班级」同一行，右对齐）。</summary>
    UIElement BuildHeadStats()
    {
        var stats = ComposeStats().Panel;
        stats.HorizontalAlignment = HorizontalAlignment.Right;
        stats.VerticalAlignment = VerticalAlignment.Center;
        stats.Margin = new Thickness(12, 0, 4, 0);
        return stats;
    }

    /// <summary>从位置小组槽位反推「每组几列 × 几行」（按主阵列步长与偏移），用于模板摘要。</summary>
    void GroupDims(out int gc, out int gr)
    {
        gc = _seating.GroupCols > 0 ? _seating.GroupCols : 2;
        gr = _seating.GroupRows > 0 ? _seating.GroupRows : 3;
        var g = _seating.Grouping.Groups.FirstOrDefault();
        if (g == null || g.Slots.Count == 0) return;
        int cols = Math.Max(1, _seating.Cols);
        var idx = g.Slots.Select(s => int.TryParse(s, out int n) ? n : -1).Where(n => n >= 0).ToList();
        if (idx.Count == 0) return;
        int c0 = idx.Min() % cols, c1 = idx.Max() % cols;
        int r0 = idx.Min() / cols, r1 = idx.Max() / cols;
        gc = Math.Max(1, c1 - c0 + 1);
        gr = Math.Max(1, r1 - r0 + 1);
    }

    static string TemplateName(string mode) => mode switch
    {
        "grid2x4" => "2列×4行", "grid4x2" => "4列×2行", "custom" => "自定义", _ => "2列×3行"
    };

    // =====================================================================
    // 辅助
    // =====================================================================
    static Brush MgColor(MemberGroup? g) => g == null ? SeatUi.Muted : SeatUi.ColorOf(g.ColorKey);

    string SeatNo2(SeatCell cell)
        => cell.Row >= 0 ? (cell.Row * Math.Max(1, _seating.Cols) + cell.Col + 1).ToString("00") : "";

    string ExtraShortLabel(SeatCell cell)
    {
        var z = _seating.ExtraZones.FirstOrDefault(x => x.Id == cell.Zone);
        int n = cell.Index.Contains(':') && int.TryParse(cell.Index.Split(':').Last(), out int k) ? k : 1;
        string prefix = z?.Anchor switch
        {
            "podium-left" => "台左",
            "podium-right" => "台右",
            _ => "附"
        };
        return $"{prefix}{n}";
    }

    string SeatNoText(SeatCell cell)
    {
        if (cell.Row >= 0) return (cell.Row * Math.Max(1, _seating.Cols) + cell.Col + 1).ToString();
        var z = _seating.ExtraZones.FirstOrDefault(x => x.Id == cell.Zone);
        int n = cell.Index.Contains(':') && int.TryParse(cell.Index.Split(':').Last(), out int k) ? k : 1;
        string zname = z?.Anchor switch { "podium-left" => "讲台左侧加座", "podium-right" => "讲台右侧加座", _ => z?.Name ?? "加座" };
        return $"{zname}{n}";
    }

    void OnCellClick(string cellIndex)
    {
        if (_suppressClick) return;
        if (_suppressClickCell.Length > 0)
        {
            bool same = _suppressClickCell == cellIndex;
            _suppressClickCell = "";
            if (same) return;
        }
        var cell = SeatService.CellOf(_seating, cellIndex);
        if (cell == null) return;
        string sid = cell.StudentId ?? "";

        if (_compareMode)
        {
            string? picked = SeatDialogs.AskStudent(OwnerWin, _roster, "对照落位 · 从名单挑人",
                $"当前座位：{SeatNoText(cell)}。名单点选落位是主路径，零联网零密钥；不会自动新建学生。");
            if (string.IsNullOrEmpty(picked)) return;
            // 若该学生已在别处，先清旧位（一人一座）
            foreach (var c in _seating.Cells.Where(c => c.StudentId == picked)) c.StudentId = null;
            cell.StudentId = picked;
            Save("对照落位 " + SeatService.DisplayName(_roster, picked));
            RenderAll();
            return;
        }

        if (_mode == "seat")
        {
            // OCR 预填候选格：调整座位时点一下即采纳；查看态给提示
            var pre = string.IsNullOrEmpty(sid) && string.IsNullOrEmpty(_pendingStudentId)
                      && cell.Row >= 0 && SeatService.IsMainCell(_seating, cell.Row, cell.Col) ? PrefillOfCell(cellIndex) : null;
            if (pre != null)
            {
                if (_editMode) { AcceptPrefillAt(cell); return; }
                SetStatus($"这是 OCR 预填候选「{SafeStudentName(pre.StudentId)}」：点底坞「调整座位」后可点此格采纳，或点卡片「全部写入座位」");
                return;
            }
            // r347：查看态也能点选「带学生的座位」（选中后可设「固定不抽」或恢复参与抽人）；空位仍回「调整座位」再操作
            if (!_editMode && string.IsNullOrEmpty(sid))
            {
                SetStatus("空位：点底坞「调整座位」后可排座 / 选座对调；点带姓名的座位卡即可选中并设「固定不抽」");
                return;
            }
            // 先点学生再点座槽：直接落位（调整座位时）
            if (!string.IsNullOrEmpty(_pendingStudentId) && TryCommitPendingAt(cellIndex)) return;
            if (_pickedCells.Contains(cellIndex)) _pickedCells.Remove(cellIndex);
            else _pickedCells.Add(cellIndex);
            // r347：改 RenderAll —— 原来只 RenderSeats，底坞上方的「选中操作条」要等下一次整页重绘才出现（时而看不到）
            RenderAll();
            if (_pickedCells.Count == 0)
            {
                SetStatus(_editMode ? "已取消选中座槽" : "已取消选中");
                return;
            }
            if (_editMode)
            {
                SetStatus($"已选中 {_pickedCells.Count} 个座槽：{string.Join("、", _pickedCells.Select(i => SeatNoText(SeatService.CellOf(_seating, i) ?? new SeatCell { Index = i })).Take(8))}"
                          + "；拖拽可直接对调，或点底部条操作 / 右侧未排座学生落位");
            }
            else
            {
                SetStatus($"已选 {_pickedCells.Count} 个座位：{string.Join("、", _pickedCells.Select(SeatNameAt).Take(8))}（再点卡片可取消选中）");
            }
            return;
        }

        if (string.IsNullOrEmpty(sid)) { SetStatus("该座为空位，请到「座位 → 调整座位」排座"); return; }

        if (_mode == "attendance")
        {
            string next = _attPen.Length > 0 ? _attPen : attStatusNext(_session, sid);
            SeatService.SetAttendanceStatus(_attendance, _session!, sid, next, _recorder);
            Save($"考勤 {SeatService.DisplayName(_roster, sid)} → {SeatService.StatusText(next)}");
            RenderAll();
            return;
        }

        if (_mode == "review")
        {
            if (_batch.Contains(sid)) { _batch.Remove(sid); _batchChecked.Remove(sid); _batchRandom = Math.Min(_batchRandom, _batch.Count); }
            else { _batch.Add(sid); _batchChecked.Add(sid); if (_batchSource == "random") { _batchId = null; _batchSource = "manual"; } }
            if (_batch.Count == 0) { _batchId = null; _batchSource = "manual"; _batchRandom = 0; _batchChecked.Clear(); }
            _expandedCard = -1;
            // D3：点评模式下手动点座位选人也自动切回「点评卡片」页签（在榜单页签点人就是为了点评）
            bool switched = _reviewTab != "cards";
            if (switched) { _reviewTab = "cards"; _studentBoardExpanded = false; }
            RenderAll();
            SetStatus($"本批 {_batch.Count} 人（直接点选不消耗随机轮次{(switched ? " · 已切回点评卡片" : "")}）");
        }
    }

    static string attStatusNext(AttendanceSession? s, string sid)
    {
        string cur = s != null && s.Records.TryGetValue(sid, out var r) ? r.Status : "present";
        return cur switch { "present" => "late", "late" => "leave", "leave" => "absent", _ => "present" };
    }

    // =====================================================================
    // OCR 预填候选层（候选态，未写入 seating.json）
    // =====================================================================
    SeatOcrPrefillItem? PrefillOfCell(string cellIndex)
        => _prefill.Items.FirstOrDefault(p => string.Equals(p.CellIndex, cellIndex, StringComparison.Ordinal)
                                              && !string.IsNullOrWhiteSpace(p.StudentId));

    string SafeStudentName(string? sid)
    {
        var st = string.IsNullOrWhiteSpace(sid) ? null : _roster.Find(sid);
        return st == null || st.Removed ? "（名单无）" : st.Name;
    }

    void RemovePrefillAtCell(string cellIndex)
    {
        int n = _prefill.Items.RemoveAll(p => string.Equals(p.CellIndex, cellIndex, StringComparison.Ordinal));
        if (n <= 0) return;
        PersistPrefill();
    }

    void PersistPrefill()
    {
        if (_prefill.Items.Count == 0) SeatOcrPrefillStore.Clear();
        else SeatOcrPrefillStore.Save(_prefill);
    }

    /// <summary>调整座位态点击某个预填格：采纳该候选（自动清学生旧位、写备份、移出预填队列）。</summary>
    void AcceptPrefillAt(SeatCell cell)
    {
        var pre = PrefillOfCell(cell.Index);
        if (pre == null) return;
        var st = _roster.Find(pre.StudentId);
        if (st == null || st.Removed)
        {
            RemovePrefillAtCell(cell.Index);
            RenderAll();
            SetStatus("该预填候选的学生不在名单中，已移出预填队列");
            return;
        }
        BackupBeforeOverwrite("采纳 OCR 预填前");
        foreach (var c in _seating.Cells.Where(c => string.Equals(c.StudentId, pre.StudentId, StringComparison.Ordinal)))
            c.StudentId = null;
        SeatService.SetCellStudent(_seating, cell.Index, pre.StudentId);
        RemovePrefillAtCell(cell.Index);
        Save($"采纳 OCR 预填：{st.Name}");
        RenderAll();
        SetStatus($"已采纳 OCR 预填：{st.Name} → {SeatNoText(cell)}（剩余 {_prefill.Items.Count} 条待确认）· 可点「撤销」");
    }

    /// <summary>把全部预填候选写入座位（只填空格；学生已在别处先清旧位；跳过冲突；自动备份）。</summary>
    void AcceptAllPrefill()
    {
        if (_prefill.Items.Count == 0) return;
        if (MessageBox.Show(OwnerWin,
            $"把 OCR 预填候选 {_prefill.Items.Count} 条写入座位表？\n\n"
            + "· 只填入当前为空的座位格；目标格已有学生的条目会跳过；\n"
            + "· 候选学生若已在别处座位，会先清掉旧位（一人一座）；\n"
            + "· 写入前自动备份，可点底坞「撤销」一步回退。",
            "确认写入 OCR 预填", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.Yes) != MessageBoxResult.Yes) return;

        BackupBeforeOverwrite("确认 OCR 预填前");
        int applied = 0, skipped = 0;
        foreach (var pre in _prefill.Items.ToList())
        {
            var st = _roster.Find(pre.StudentId);
            if (st == null || st.Removed) { skipped++; continue; }
            var target = SeatService.CellOf(_seating, pre.CellIndex);
            if (target != null && !string.IsNullOrWhiteSpace(target.StudentId)) { skipped++; continue; }
            foreach (var c in _seating.Cells.Where(c => string.Equals(c.StudentId, pre.StudentId, StringComparison.Ordinal)))
                c.StudentId = null;
            SeatService.SetCellStudent(_seating, pre.CellIndex, pre.StudentId);
            applied++;
        }
        _prefill.Items.Clear();
        PersistPrefill();
        _pickedCells.Clear();
        _pendingStudentId = "";
        Save("确认写入 OCR 预填");
        RenderAll();
        SetStatus($"OCR 预填已写入 {applied} 格" + (skipped > 0 ? $"；{skipped} 条跳过（学生不在名单或目标格已有学生）" : "")
                  + " · 可点「撤销」");
    }

    void ClearPrefill()
    {
        if (_prefill.Items.Count == 0) return;
        if (MessageBox.Show(OwnerWin, $"清空 {_prefill.Items.Count} 条 OCR 预填候选？座位表本身不会改动。", "清空预填",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _prefill.Items.Clear();
        PersistPrefill();
        RenderAll();
        SetStatus("已清空 OCR 预填候选（座位表未改动）");
    }

    // =====================================================================
    // 考勤工具条动作
    // =====================================================================
    void MarkAllPresent()
    {
        int changed = 0;
        foreach (var st in _roster.ActiveStudents)
        {
            string cur = _session != null && _session.Records.TryGetValue(st.StudentId, out var r) ? r.Status : "present";
            if (cur == "present") continue;
            SeatService.SetAttendanceStatus(_attendance, _session!, st.StudentId, "present", _recorder, "全部到齐");
            changed++;
        }
        if (changed == 0) { SetStatus("本节已全部为出勤"); return; }
        Save($"全部到齐（{changed} 人改为出勤）");
        RenderAll();
        SetStatus($"已把 {changed} 人标为出勤");
    }

    void CopyPrevAttendance()
    {
        var prev = _attendance.Sessions.Where(s => s.Date == SeatService.DateKey(_date) && s.Period < _period)
            .OrderByDescending(s => s.Period).FirstOrDefault();
        if (prev == null || prev.Records.Count == 0)
        {
            var anyPrev = _attendance.Sessions.Where(s => string.CompareOrdinal(s.Date + "|" + s.Period.ToString("00"), SeatService.DateKey(_date) + "|" + _period.ToString("00")) < 0)
                .OrderByDescending(s => s.Date).ThenByDescending(s => s.Period).FirstOrDefault();
            if (anyPrev == null || anyPrev.Records.Count == 0) { MessageBox.Show(OwnerWin, "之前没有考勤记录可复制。", "复制上一节"); return; }
            prev = anyPrev;
        }
        if (MessageBox.Show(OwnerWin, $"把 {prev.Date} 第 {prev.Period} 节的考勤状态复制到本节（{_date:yyyy-MM-dd} 第 {_period} 节）？",
            "复制上一节", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes) return;
        foreach (var kv in prev.Records)
            SeatService.SetAttendanceStatus(_attendance, _session!, kv.Key, kv.Value.Status, _recorder, "复制上一节");
        Save("复制上一节考勤");
        RenderAll();
        SetStatus($"已复制 {prev.Date} 第 {prev.Period} 节考勤状态");
    }

    void OpenDatePeriodPicker()
    {
        var dlg = new Window
        {
            Title = "切换考勤日期 / 节次", Width = 360, Height = 330, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = OwnerWin, Background = SeatUi.Paper,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI")
        };
        var sp = new StackPanel { Margin = new Thickness(18, 14, 18, 12) };
        sp.Children.Add(SeatUi.Lbl("考勤日期与节次", 16, true, SeatUi.Ink));
        var dp = new DatePicker { SelectedDate = _date, Height = 30, Margin = new Thickness(0, 12, 0, 0) };
        var cb = new ComboBox { Height = 30, Margin = new Thickness(0, 10, 0, 0), FontSize = 12.5 };
        for (int i = 1; i <= 8; i++) cb.Items.Add($"第 {i} 节");
        cb.SelectedIndex = Math.Max(0, Math.Min(7, _period - 1));
        sp.Children.Add(SeatUi.Lbl("日期", 11.5, false, SeatUi.Muted));
        sp.Children.Add(dp);
        sp.Children.Add(SeatUi.Lbl("节次", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 8, 0, 0)));
        sp.Children.Add(cb);
        var ok = SeatUi.Btn("切换", 30, true, 16);
        var cancel = SeatUi.Btn("取消", 30, pad: 16);
        ok.Click += (_, _) => dlg.DialogResult = true;
        cancel.Click += (_, _) => dlg.DialogResult = false;
        sp.Children.Add(SeatUi.DialogFooter(ok, cancel));
        dlg.Content = sp;
        if (dlg.ShowDialog() != true) return;
        if (dp.SelectedDate.HasValue) _date = dp.SelectedDate.Value.Date;
        _period = cb.SelectedIndex + 1;
        ResolveSessionAndRecorder();
        _statusText = "";
        RenderAll();
        SetStatus($"已切换到 {_date:yyyy-MM-dd} 第 {_period} 节 · 记录人：{_recorder.Display}");
    }

    // =====================================================================
    // r346 诊断：点评界面本批大字姓名（选中 / 抽中学生）
    // =====================================================================
    static Viewbox? FindBigNameViewbox(DependencyObject d)
    {
        if (d is Viewbox v && string.Equals(v.Tag as string, "bigname", StringComparison.Ordinal)) return v;
        int n = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < n; i++)
        {
            var r = FindBigNameViewbox(VisualTreeHelper.GetChild(d, i));
            if (r != null) return r;
        }
        return null;
    }

    /// <summary>
    /// 诊断：某学生座位卡的大字姓名信息。返回 "big:卡WxH:大字WxH:宽比:高比"（本批选中 / 抽中）、
    /// "small:卡WxH"（普通卡片）、"nocell" / "nobtn"（找不到卡）。
    /// </summary>
    internal string DiagBigNameInfo(string sid)
    {
        if (string.IsNullOrEmpty(sid)) return "none";
        var cell = _seating.Cells.FirstOrDefault(x => string.Equals(x.StudentId, sid, StringComparison.Ordinal));
        if (cell == null) return "nocell";
        Button? btn = null;
        void Walk(DependencyObject d)
        {
            if (btn != null) return;
            if (d is Button b && b.Tag is string tg && string.Equals(tg, "cell:" + cell.Index, StringComparison.Ordinal)) { btn = b; return; }
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n && btn == null; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(_seatHost);
        if (btn == null) return "nobtn";
        btn.UpdateLayout();
        var vb = FindBigNameViewbox(btn);
        if (vb == null)
            return string.Create(CultureInfo.InvariantCulture, $"small:{btn.ActualWidth:0.#}x{btn.ActualHeight:0.#}");
        double cw = btn.ActualWidth, ch = btn.ActualHeight;
        double rw = cw > 0 ? vb.ActualWidth / cw : 0, rh = ch > 0 ? vb.ActualHeight / ch : 0;
        return string.Create(CultureInfo.InvariantCulture,
            $"big:{cw:0.#}x{ch:0.#}:{vb.ActualWidth:0.#}x{vb.ActualHeight:0.#}:{rw:0.###}:{rh:0.###}");
    }
}
