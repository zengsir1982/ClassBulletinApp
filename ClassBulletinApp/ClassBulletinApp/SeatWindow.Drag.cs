using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Seat;
using Border = System.Windows.Controls.Border;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;
using Thickness = System.Windows.Thickness;
using Point = System.Windows.Point;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontFamily = System.Windows.Media.FontFamily;
using Size = System.Windows.Size;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace ClassBulletinApp;

/// <summary>
/// 座位拖拽调整（v0.7）：两人对调 / 两组对调 / 两列对调 / 两行对调。
/// <para>自研 PreviewMouse 手势 + 覆盖层浮影，不用系统 DoDragDrop —— 与课表拖拽一致，
/// 兼容教室机触摸屏（触摸被系统提升为鼠标事件，DoDragDrop 会吃掉触摸导致“松手即取消”）。
/// 松手后立即写备份（顶栏「撤销」可一步回退）。</para>
/// </summary>
public partial class SeatPage
{
    readonly Dictionary<string, FrameworkElement> _cellHosts = new(StringComparer.Ordinal);
    ScrollViewer? _seatScroll;
    Canvas? _dragCanvas;
    Point _dragStartPt;
    string? _dragTag;          // 起拖 tag：cell:<idx> / col:<n> / row:<n>
    string? _dragHover;        // 当前合法投放目标：cell:<idx> / group:<gid> / col:<n> / row:<n>
    bool _dragArmed, _dragActive;
    Border? _ghost;
    Border? _hoverBox;
    PanningMode _savedPan = PanningMode.None;
    bool _suppressClick;
    // r342：拖动浮起跟手 —— 源卡浮影（按源卡/整组/整列/整排原尺寸复制）随指针平移，源卡变淡
    Rect _liftRect;
    Vector _liftGrab;
    readonly List<FrameworkElement> _liftDimmed = new();

    void SetupSeatDrag()
    {
        PreviewMouseLeftButtonDown += OnSeatDragDown;
        PreviewMouseMove += OnSeatDragMove;
        PreviewMouseLeftButtonUp += OnSeatDragUp;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && (_dragArmed || _dragActive))
            { ResetDragState(); SetStatus("已取消拖拽调整"); e.Handled = true; }
        };
        // ⚠ LostMouseCapture 会从子的 Button（原先持有捕获）冒泡到 _seatHost：
        //   若只判 _dragActive，BeginDrag 里 Mouse.Capture(_seatHost) 这一下就会被误当成「自己失去捕获」，
        //   把 _dragTag/_dragActive 清空，紧接着 DragGhostText(_dragTag) 空引用崩溃（拖拽永远不生效）。
        //   只有「原始来源就是 _seatHost 且当前捕获已不在 _seatHost」才算真正失去捕获。
        _seatHost.LostMouseCapture += (_, e) =>
        {
            if (!_dragActive) return;
            if (!ReferenceEquals(e.OriginalSource, _seatHost)) return;
            if (ReferenceEquals(Mouse.Captured, _seatHost)) return;
            ResetDragState();
            SetStatus("已取消拖拽调整");
        };
    }

    bool DragAllowed => _mode == "seat" && _editMode && !_compareMode && _adjustMode != "pick";

    /// <summary>沿视觉树向上找带 cell:/col:/row: 标签的座位元素，到 _seatHost 为止（不越出座位区）。</summary>
    static FrameworkElement? FindTagged(DependencyObject? d, DependencyObject stopAt)
    {
        var cur = d;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is FrameworkElement fe && fe.Tag is string s
                && (s.StartsWith("cell:", StringComparison.Ordinal)
                    || s.StartsWith("col:", StringComparison.Ordinal)
                    || s.StartsWith("row:", StringComparison.Ordinal)))
                return fe;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }

    bool IsValidDragSource(string tag)
    {
        int mainCols = SeatService.MainCols(_seating), mainRows = SeatService.MainRows(_seating);
        if (tag.StartsWith("col:", StringComparison.Ordinal))
            return _adjustMode == "swapcol" && int.TryParse(tag.Substring(4), out int c) && c >= 0 && c < mainCols;
        if (tag.StartsWith("row:", StringComparison.Ordinal))
            return _adjustMode == "swaprow" && int.TryParse(tag.Substring(4), out int r) && r >= 0 && r < mainRows;
        if (!tag.StartsWith("cell:", StringComparison.Ordinal)) return false;
        string idx = tag.Substring(5);
        var cell = SeatService.CellOf(_seating, idx);
        if (cell == null) return false;
        return _adjustMode switch
        {
            "swap2" => true,
            "swapgroup" => SeatService.PositionGroupOf(_seating, idx) != null,
            "swapcol" or "swaprow" => cell.Row >= 0 && SeatService.IsMainCell(_seating, cell.Row, cell.Col),
            _ => false
        };
    }

    void OnSeatDragDown(object sender, MouseButtonEventArgs e)
    {
        if (!DragAllowed) return;
        // r342：加座空位卡右上角 × 角标只负责取消标注，不在其上起手拖拽
        for (var cur = e.OriginalSource as DependencyObject; cur != null && !ReferenceEquals(cur, _seatHost);
             cur = cur is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            if (cur is FrameworkElement tfe && tfe.Tag is string ts && ts.StartsWith("bandx:", StringComparison.Ordinal)) return;
        var fe = FindTagged(e.OriginalSource as DependencyObject, _seatHost);
        if (fe == null || fe.Tag is not string tag) return;
        if (!IsValidDragSource(tag)) return;
        _dragArmed = true;
        _dragActive = false;
        _dragTag = tag;
        _dragHover = null;
        _dragStartPt = e.GetPosition(_seatHost);
    }

    void OnSeatDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed && !_dragActive) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            bool was = _dragActive;
            ResetDragState();
            if (was) SetStatus("已取消拖拽调整");
            return;
        }
        var pt = e.GetPosition(_seatHost);
        if (!_dragActive)
        {
            if (Math.Abs(pt.X - _dragStartPt.X) < 6 && Math.Abs(pt.Y - _dragStartPt.Y) < 6) return;
            BeginDrag();
        }
        UpdateDrag(pt);
        e.Handled = true;
    }

    void OnSeatDragUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragArmed && !_dragActive) return;
        bool was = _dragActive;
        string? srcTag = _dragTag, hover = _dragHover;
        ResetDragState();
        if (!was) return;
        _suppressClick = true;
        Dispatcher.BeginInvoke(new Action(() => _suppressClick = false),
            System.Windows.Threading.DispatcherPriority.Input);
        e.Handled = true;
        if (hover != null && srcTag != null) ExecuteSeatDrop(srcTag, hover);
        else SetStatus("已取消调整（松在原位或无效目标）");
    }

    void BeginDrag()
    {
        if (!DragAllowed || _dragCanvas == null || _dragTag == null) { ResetDragState(); return; }
        string dragTag = _dragTag;   // 先取本地快照：Mouse.Capture 可能同步触发子按钮的失捕获事件
        _dragActive = true;
        if (_seatScroll != null)
        {
            _savedPan = _seatScroll.PanningMode;
            _seatScroll.PanningMode = PanningMode.None;
        }
        Mouse.Capture(_seatHost, CaptureMode.Element);
        if (!_dragActive || _dragCanvas == null) return;   // 捕获失败被取消：不再画浮影

        var pc = (SeatUi.Primary as SolidColorBrush)?.Color ?? Color.FromRgb(0x2F, 0x6F, 0xED);
        _hoverBox = new Border
        {
            BorderBrush = SeatUi.Primary, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(26, pc.R, pc.G, pc.B)),
            Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        _liftDimmed.Clear();
        _liftRect = Rect.Empty;
        Rect? srcRect = adjustSrcRect(dragTag);
        if (srcRect is Rect sr && sr.Width > 1 && sr.Height > 1)
        {
            // r342：浮起跟手 —— 与课表课程卡拖拽一致的浮影（原尺寸卡面 + 轻微放大 + 投影），源卡同步变淡
            _liftRect = sr;
            _liftGrab = _dragStartPt - sr.TopLeft;
            _ghost = BuildLiftGhost(dragTag, sr);
            DimLiftSources(dragTag, 0.35);
        }
        else
        {
            _ghost = new Border
            {
                Background = SeatUi.Primary, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 4, 9, 4),
                Opacity = 0.88, IsHitTestVisible = false,
                Child = SeatUi.Lbl(DragGhostText(dragTag), 12, true, Brushes.White)
            };
        }
        _dragCanvas.Children.Add(_hoverBox);
        _dragCanvas.Children.Add(_ghost);
        UpdateDrag(_dragStartPt + new Vector(7, 7));
    }

    void UpdateDrag(Point pt)
    {
        if (_ghost == null || _hoverBox == null || _dragCanvas == null) return;
        if (!_liftRect.IsEmpty)
        {
            // 浮影保持抓取点相对位置，跟着指针平移（不偏到右下角）
            Canvas.SetLeft(_ghost, Math.Max(0, pt.X - _liftGrab.X));
            Canvas.SetTop(_ghost, pt.Y - _liftGrab.Y);
        }
        else
        {
            Canvas.SetLeft(_ghost, Math.Max(0, pt.X + 12));
            Canvas.SetTop(_ghost, Math.Max(0, pt.Y + 12));
        }

        var hit = _seatHost.InputHitTest(pt) as DependencyObject;
        var fe = hit == null ? null : FindTagged(hit, _seatHost);
        string? target = null;
        Rect? rect = null;
        if (fe != null && fe.Tag is string tag)
        {
            (target, rect) = ResolveDropTarget(tag);
        }
        _dragHover = target;
        if (rect is Rect rc && rc.Width > 1 && rc.Height > 1)
        {
            Canvas.SetLeft(_hoverBox, rc.X);
            Canvas.SetTop(_hoverBox, rc.Y);
            _hoverBox.Width = rc.Width;
            _hoverBox.Height = rc.Height;
            _hoverBox.Visibility = Visibility.Visible;
        }
        else _hoverBox.Visibility = Visibility.Collapsed;
    }

    (string? Target, Rect? Rect) ResolveDropTarget(string overTag)
    {
        if (_adjustMode == "swap2")
        {
            if (!overTag.StartsWith("cell:", StringComparison.Ordinal)) return (null, null);
            string tidx = overTag.Substring(5);
            if (SeatService.CellOf(_seating, tidx) == null) return (null, null);
            if (_dragTag != null && string.Equals(_dragTag, overTag, StringComparison.Ordinal)) return (null, null);
            return ("cell:" + tidx, RectOfCell(tidx));
        }
        if (_adjustMode == "swapgroup")
        {
            if (!overTag.StartsWith("cell:", StringComparison.Ordinal)) return (null, null);
            if (!TryGroupOfTag(_dragTag, out var ga) || ga == null) return (null, null);
            var gb = SeatService.PositionGroupOf(_seating, overTag.Substring(5));
            if (gb == null || gb.Id == ga.Id) return (null, null);
            return ("group:" + gb.Id, RectOfGroup(gb));
        }
        if (_adjustMode == "swapcol")
        {
            int? sc = ColOfTag(_dragTag), tc = ColOfTag(overTag);
            if (sc == null || tc == null || sc == tc) return (null, null);
            if (tc < 0 || tc >= SeatService.MainCols(_seating)) return (null, null);
            return ("col:" + tc, RectOfColumn(tc.Value));
        }
        if (_adjustMode == "swaprow")
        {
            int? sr = RowOfTag(_dragTag), tr = RowOfTag(overTag);
            if (sr == null || tr == null || sr == tr) return (null, null);
            if (tr < 0 || tr >= SeatService.MainRows(_seating)) return (null, null);
            return ("row:" + tr, RectOfRow(tr.Value));
        }
        return (null, null);
    }

    bool TryGroupOfTag(string? tag, out SeatPositionGroup? group)
    {
        group = null;
        if (tag == null || !tag.StartsWith("cell:", StringComparison.Ordinal)) return false;
        group = SeatService.PositionGroupOf(_seating, tag.Substring(5));
        return group != null;
    }

    int? ColOfTag(string? tag)
    {
        if (tag == null) return null;
        if (tag.StartsWith("col:", StringComparison.Ordinal))
            return int.TryParse(tag.Substring(4), out int c) ? c : null;
        if (tag.StartsWith("cell:", StringComparison.Ordinal))
        {
            var cell = SeatService.CellOf(_seating, tag.Substring(5));
            // 列对调只在主阵列内：把总网格列号换算成主阵列相对列（0 起，扣掉左侧加座列）
            if (cell == null || cell.Row < 0 || !SeatService.IsMainCell(_seating, cell.Row, cell.Col)) return null;
            return cell.Col - _seating.ExtraLeftCols;
        }
        return null;
    }

    int? RowOfTag(string? tag)
    {
        if (tag == null) return null;
        if (tag.StartsWith("row:", StringComparison.Ordinal))
            return int.TryParse(tag.Substring(4), out int r) ? r : null;
        if (tag.StartsWith("cell:", StringComparison.Ordinal))
        {
            var cell = SeatService.CellOf(_seating, tag.Substring(5));
            // 行对调只在主阵列内：主阵列贴顶，相对排号 = 总网格排号
            if (cell == null || cell.Row < 0 || !SeatService.IsMainCell(_seating, cell.Row, cell.Col)) return null;
            return cell.Row;
        }
        return null;
    }

    string DragGhostText(string tag)
    {
        if (tag.StartsWith("cell:", StringComparison.Ordinal))
        {
            string idx = tag.Substring(5);
            if (_adjustMode == "swapgroup")
            {
                var g = SeatService.PositionGroupOf(_seating, idx);
                if (g != null) return $"{g.Name}（整组）";
            }
            if (_adjustMode == "swapcol")
            {
                int? c = ColOfTag(tag);
                if (c != null) return $"第{c + 1}列";
            }
            if (_adjustMode == "swaprow")
            {
                int? r = RowOfTag(tag);
                if (r != null) return $"第{r + 1}排";
            }
            string sid = SeatService.CellOf(_seating, idx)?.StudentId ?? "";
            string name = string.IsNullOrEmpty(sid) ? "空位" : SeatService.DisplayName(_roster, sid);
            return "拖动：" + name;
        }
        if (tag.StartsWith("col:", StringComparison.Ordinal) && int.TryParse(tag.Substring(4), out int col))
            return $"第{col + 1}列";
        if (tag.StartsWith("row:", StringComparison.Ordinal) && int.TryParse(tag.Substring(4), out int row))
            return $"第{row + 1}排";
        return "拖动";
    }

    Rect? RectOfCell(string cellIndex)
    {
        if (!_cellHosts.TryGetValue(cellIndex, out var el) || el.ActualWidth < 1 || el.ActualHeight < 1) return null;
        try
        {
            var p = el.TransformToAncestor(_seatHost).Transform(new Point(0, 0));
            return new Rect(p, new Size(el.ActualWidth, el.ActualHeight));
        }
        catch { return null; }
    }

    Rect? RectOfGroup(SeatPositionGroup g)
    {
        Rect? r = null;
        foreach (string s in SeatService.OrderedGroupSlots(_seating, g))
        {
            var x = RectOfCell(s);
            if (x is Rect rx) r = r == null ? rx : Rect.Union(r.Value, rx);
        }
        return r;
    }

    Rect? RectOfColumn(int col)
    {
        // 主阵列相对列 → 总网格列（扣掉左侧加座列），只取主阵列各排
        int gc = col + _seating.ExtraLeftCols;
        Rect? r = null;
        for (int row = 0; row < SeatService.MainRows(_seating); row++)
        {
            string? idx = SeatService.IndexAt(_seating, row, gc);
            if (idx == null) continue;
            var x = RectOfCell(idx);
            if (x is Rect rx) r = r == null ? rx : Rect.Union(r.Value, rx);
        }
        return r;
    }

    Rect? RectOfRow(int row)
    {
        Rect? r = null;
        for (int col = 0; col < SeatService.MainCols(_seating); col++)
        {
            int gc = col + _seating.ExtraLeftCols;
            string? idx = SeatService.IndexAt(_seating, row, gc);
            if (idx == null) continue;
            var x = RectOfCell(idx);
            if (x is Rect rx) r = r == null ? rx : Rect.Union(r.Value, rx);
        }
        return r;
    }

    string SeatNameAt(string cellIndex)
    {
        string sid = SeatService.CellOf(_seating, cellIndex)?.StudentId ?? "";
        return string.IsNullOrEmpty(sid) ? "空位" : SeatService.DisplayName(_roster, sid);
    }

    string SeatText(string cellIndex)
    {
        var cell = SeatService.CellOf(_seating, cellIndex);
        if (cell == null) return "目标座位";
        if (cell.Row < 0) return "讲台侧加座";
        if (SeatService.IsMainCell(_seating, cell.Row, cell.Col))
            return $"第{cell.Row + 1}排第{cell.Col - _seating.ExtraLeftCols + 1}列";
        return $"第{cell.Row + 1}排第{cell.Col + 1}列（加座）";
    }

    void ExecuteSeatDrop(string srcTag, string target)
    {
        string err;
        switch (_adjustMode)
        {
            case "swap2":
            {
                if (!srcTag.StartsWith("cell:", StringComparison.Ordinal) || !target.StartsWith("cell:", StringComparison.Ordinal)) return;
                string a = srcTag.Substring(5), b = target.Substring(5);
                string nmA = SeatNameAt(a), nmB = SeatNameAt(b), dst = SeatText(b);
                BackupBeforeOverwrite("两人对调前");
                if (!SeatService.SwapCells(_seating, a, b, out err)) { SetStatus(err); return; }
                _pickedCells.Clear(); _pendingStudentId = "";
                Save("两人对调");
                RenderAll();
                SetStatus(nmB == "空位"
                    ? $"已把 {nmA} 挪到 {dst}；原座位空出 · 可点「撤销」"
                    : $"两人对调：{nmA} ↔ {nmB} · 可点「撤销」");
                break;
            }
            case "swapgroup":
            {
                if (!TryGroupOfTag(srcTag, out var ga) || ga == null) return;
                var gb = target.StartsWith("group:", StringComparison.Ordinal)
                    ? _seating.Grouping.Groups.FirstOrDefault(g => g.Id == target.Substring(6))
                    : null;
                if (gb == null || gb.Id == ga.Id) return;
                BackupBeforeOverwrite("整组对调前");
                if (!SeatService.TrySwapPositionGroups(_seating, ga.Id, gb.Id, onlyPeople: false, out err))
                { SetStatus(err); return; }
                _pickedCells.Clear(); _pendingStudentId = "";
                string gNameA = ga.Name, gNameB = gb.Name;
                Save("整组对调");
                RenderAll();
                SetStatus($"整组对调：{gNameA} ↔ {gNameB}（按座槽逐一交换，空位随槽）· 可点「撤销」");
                break;
            }
            case "swapcol":
            {
                int? ca = ColOfTag(srcTag), cb = ColOfTag(target);
                if (ca == null || cb == null) return;
                BackupBeforeOverwrite("两列对调前");
                if (!SeatService.SwapColumns(_seating, ca.Value, cb.Value, out err)) { SetStatus(err); return; }
                _pickedCells.Clear(); _pendingStudentId = "";
                int c1 = ca.Value, c2 = cb.Value;
                Save("两列对调");
                RenderAll();
                SetStatus($"两列对调：第 {c1 + 1} 列 ↔ 第 {c2 + 1} 列（空位随槽、位置小组不变）· 可点「撤销」");
                break;
            }
            case "swaprow":
            {
                int? ra = RowOfTag(srcTag), rb = RowOfTag(target);
                if (ra == null || rb == null) return;
                BackupBeforeOverwrite("两行对调前");
                if (!SeatService.SwapRows(_seating, ra.Value, rb.Value, out err)) { SetStatus(err); return; }
                _pickedCells.Clear(); _pendingStudentId = "";
                int r1 = ra.Value, r2 = rb.Value;
                Save("两行对调");
                RenderAll();
                SetStatus($"两行对调：第 {r1 + 1} 排 ↔ 第 {r2 + 1} 排（空位随槽、位置小组不变）· 可点「撤销」");
                break;
            }
        }
    }

    /// <summary>清理拖拽状态与覆盖层（不写数据）。可在无拖拽时安全重复调用。</summary>
    void ResetDragState()
    {
        _dragArmed = false;
        _dragActive = false;
        _dragTag = null;
        _dragHover = null;
        if (_dragCanvas != null)
        {
            if (_ghost != null) _dragCanvas.Children.Remove(_ghost);
            if (_hoverBox != null) _dragCanvas.Children.Remove(_hoverBox);
        }
        _ghost = null;
        _hoverBox = null;
        _liftRect = Rect.Empty;
        // 源卡恢复原透明度（对象已重建时也没关系）
        for (int i = 0; i < _liftDimmed.Count; i++)
        {
            try { _liftDimmed[i].Opacity = 1; } catch { }
        }
        _liftDimmed.Clear();
        if (_seatScroll != null) _seatScroll.PanningMode = _savedPan;
        if (Mouse.Captured == _seatHost) Mouse.Capture(null);
    }

    // =====================================================================
    // r342 拖动浮影：源卡 / 整组 / 整列 / 整排
    // =====================================================================
    Rect? adjustSrcRect(string tag)
    {
        if (_adjustMode == "swap2" && tag.StartsWith("cell:", StringComparison.Ordinal))
            return RectOfCell(tag.Substring(5));
        if (_adjustMode == "swapgroup")
        {
            if (!TryGroupOfTag(tag, out var g) || g == null) return null;
            return RectOfGroup(g);
        }
        if (_adjustMode == "swapcol")
        {
            int? c = ColOfTag(tag);
            return c == null ? null : RectOfColumn(c.Value);
        }
        if (_adjustMode == "swaprow")
        {
            int? r = RowOfTag(tag);
            return r == null ? null : RectOfRow(r.Value);
        }
        return null;
    }

    /// <summary>按源尺寸生成浮起的「卡片」（两人对调=学生卡面；整组/列/排=蓝色区域 + 标签）。</summary>
    Border BuildLiftGhost(string tag, Rect rect)
    {
        var card = new Border
        {
            Width = rect.Width, Height = rect.Height,
            CornerRadius = new CornerRadius(10),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1.06, 1.06),
            IsHitTestVisible = false,
            Opacity = 0.94,
            Effect = DockShadow(0x40, 22, 6)
        };
        if (_adjustMode == "swap2" && tag.StartsWith("cell:", StringComparison.Ordinal))
        {
            var cell = SeatService.CellOf(_seating, tag.Substring(5));
            string sid = cell?.StudentId ?? "";
            bool has = !string.IsNullOrEmpty(sid);
            string nm = has ? SeatService.DisplayName(_roster, sid) : "空位";
            card.Background = new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
            card.BorderBrush = SeatUi.Primary;
            card.BorderThickness = new Thickness(2);
            card.Child = new TextBlock
            {
                Text = nm,
                FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
                FontSize = Math.Max(12, Math.Min(17, rect.Height * 0.30)),
                FontWeight = FontWeights.SemiBold,
                Foreground = has ? SeatUi.PrimaryDark : SeatUi.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(6, 0, 6, 0)
            };
        }
        else
        {
            var pc = (SeatUi.Primary as SolidColorBrush)?.Color ?? Color.FromRgb(0x2F, 0x6F, 0xED);
            card.Background = new SolidColorBrush(Color.FromArgb(0xE0, pc.R, pc.G, pc.B));
            card.BorderBrush = SeatUi.PrimaryDark;
            card.BorderThickness = new Thickness(1.5);
            card.Child = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 4, 10, 5),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = SeatUi.Lbl(DragGhostText(tag), 13, true, SeatUi.PrimaryDark)
            };
        }
        return card;
    }

    void DimLiftSources(string tag, double opacity)
    {
        void Dim(string idx)
        {
            if (!_cellHosts.TryGetValue(idx, out var el)) return;
            try { el.Opacity = opacity; _liftDimmed.Add(el); } catch { }
        }
        if (_adjustMode == "swap2" && tag.StartsWith("cell:", StringComparison.Ordinal))
        {
            Dim(tag.Substring(5));
        }
        else if (_adjustMode == "swapgroup")
        {
            if (TryGroupOfTag(tag, out var g) && g != null)
                foreach (string s2 in SeatService.OrderedGroupSlots(_seating, g)) Dim(s2);
        }
        else if (_adjustMode == "swapcol")
        {
            int? c = ColOfTag(tag);
            if (c != null)
                for (int row = 0; row < SeatService.MainRows(_seating); row++)
                {
                    string? idx = SeatService.IndexAt(_seating, row, c.Value + _seating.ExtraLeftCols);
                    if (idx != null) Dim(idx);
                }
        }
        else if (_adjustMode == "swaprow")
        {
            int? r = RowOfTag(tag);
            if (r != null)
                for (int col = 0; col < SeatService.MainCols(_seating); col++)
                {
                    string? idx = SeatService.IndexAt(_seating, r.Value, col + _seating.ExtraLeftCols);
                    if (idx != null) Dim(idx);
                }
        }
    }
}
