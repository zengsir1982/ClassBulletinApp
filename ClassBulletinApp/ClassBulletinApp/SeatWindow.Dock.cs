using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using Panel = System.Windows.Controls.Panel;
using Grid = System.Windows.Controls.Grid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using Cursors = System.Windows.Input.Cursors;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace ClassBulletinApp;

/// <summary>
/// r338 底部操作坞：状态行（22px）+ 操作行（40px），全部操作按钮集中到窗口下方；
/// 窄屏时次要动作收进「更多 ▾」（向上弹出）；专注模式换成底部居中悬浮操作坞；
/// 课堂浮层嵌入态不重复模式分段 / 专注 / 记录人（由浮层顶栏给）。
/// </summary>
public partial class SeatPage
{
    // r342：底坞去掉浅灰状态行 —— 操作反馈改为自动淡出 toast（浮在底坞上方，不占行高、不挡点击）
    Border? _toastHost;
    TextBlock? _toastTextBlock;
    DispatcherTimer? _toastTimer;
    Grid? _dockWrap;
    string _toastText = "";
    DateTime _toastUntil = DateTime.MinValue;
    const int ToastMs = 2600;

    /// <summary>r342：操作反馈 toast（2.6 秒后自动淡出）。空文本 = 立即收起。</summary>
    void ShowToast(string text)
    {
        if (_overlayHost) return;
        if (string.IsNullOrEmpty(text))
        {
            _toastText = "";
            _toastUntil = DateTime.MinValue;
            _toastTimer?.Stop();
            DetachToast();
            return;
        }
        _toastText = text;
        _toastUntil = DateTime.Now.AddMilliseconds(ToastMs);
        if (_toastHost == null)
        {
            _toastTextBlock = new TextBlock
            {
                FontSize = 12.5, Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 820
            };
            _toastHost = new Border
            {
                Child = _toastTextBlock,
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1F, 0x2A, 0x3A)),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 8, 16, 9),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Effect = DockShadow(0x33, 14, 2)
            };
            _toastHost.SetValue(Panel.ZIndexProperty, 50);
        }
        _toastTextBlock!.Text = _toastText;
        AttachToast();
        if (_toastTimer == null)
        {
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ToastMs + 40) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer!.Stop();
                _toastText = "";
                _toastUntil = DateTime.MinValue;
                DetachToast();
            };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    void AttachToast()
    {
        if (_toastHost == null) return;
        if (_toastHost.Parent is Panel oldP) oldP.Children.Remove(_toastHost);
        if (_dockWrap == null) return;
        bool batchOn = _mode == "seat" && _pickedCells.Count > 0;
        _toastHost.Margin = new Thickness(0, batchOn ? -94 : -46, 0, 0);
        _dockWrap.Children.Add(_toastHost);
    }

    void DetachToast()
    {
        if (_toastHost?.Parent is Panel p) p.Children.Remove(_toastHost);
    }

    /// <summary>窄屏折叠阈值：按当前模式选择，保证 1024×640 主操作仍常显。</summary>
    bool DockIsCompact()
    {
        double w = ActualWidth > 10 ? ActualWidth : 1100;
        if (_overlayHost) return w < 900;
        return _mode switch
        {
            "attendance" => w < 1180,
            "review" => w < 1200,
            _ => _editMode && w < 1100
        };
    }

    static System.Windows.Media.Effects.DropShadowEffect DockShadow(byte opacity = 0x1A, double blur = 16, double depth = 2)
        => new()
        {
            Color = Color.FromRgb(0x10, 0x18, 0x28), Opacity = opacity / 255.0,
            BlurRadius = blur, ShadowDepth = depth, Direction = 270
        };

    static Border DockSep() => new()
    {
        Width = 1, Height = 18, Background = SeatUi.Line,
        Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center
    };

    // =====================================================================
    // 渲染入口（由 RenderPageHead 调用）
    // =====================================================================
    void RenderDock()
    {
        _dockHost.Children.Clear();
        bool compact = DockIsCompact();
        _dockCompactApplied = compact;

        var wrap = new Grid();
        if (_focusChrome && !_overlayHost)
        {
            _focusToggleBtn = null;
            wrap.Children.Add(BuildFocusDock(compact));
        }
        else if (_overlayHost)
        {
            // r340：浮层底坞由外壳承载 —— 左下两键、右下记录人与返回课件；这里只给中间当前模式操作，
            // 同时把「统计 + 当前页操作」交给顶栏右侧。
            _focusToggleBtn = null;
            var mid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            BuildModeActions(mid, new StackPanel(), compact, true);
            _overlayMidActions = mid;
            // r340：浮层顶栏右侧 = 统计信息 → 当前页操作（日期节次/导出 或 点评设置/展示模式）
            var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            var stats = ComposeStats().Panel;
            stats.Margin = new Thickness(0, 0, 10, 0);
            top.Children.Add(stats);
            var acts = BuildModeHeadActions(compact, true);
            if (acts != null)
            {
                top.Children.Add(new Border
                {
                    Width = 1, Height = 18, Background = SeatUi.Line,
                    Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
                });
                top.Children.Add(acts);
            }
            _overlayTopActions = top;
            _overlayChromeSink?.Invoke(_overlayTopActions, mid);
        }
        else
        {
            _focusToggleBtn = null;
            wrap.Children.Add(BuildNormalDock(compact, _overlayHost));
        }

        _dockWrap = wrap;
        // r342：批量条 / toast 浮在底坞正上方（不占内容行高）；r347：查看态选中也出条（只含「固定不抽」）
        bool batchOn2 = _mode == "seat" && _pickedCells.Count > 0;
        if (batchOn2 && BuildBatchBar() is FrameworkElement bb)
        {
            bb.HorizontalAlignment = HorizontalAlignment.Center;
            bb.VerticalAlignment = VerticalAlignment.Top;
            bb.Margin = new Thickness(0, -50, 0, 0);
            wrap.Children.Add(bb);
        }
        // 调整座位批量条：浮在底坞正上方（不占内容行高）；查看态选中时同位置显示「固定不抽」操作条
        bool batchOn = _mode == "seat" && _pickedCells.Count > 0;
        // 批量条出现时给内容区让出底部空间，避免浮条压住最后一行座位卡
        if (_contentHost != null)
            _contentHost.Margin = new Thickness(_focusChrome ? 12 : 14, 0, 12, batchOn ? 58 : 6);
        if (!_overlayHost && _toastHost != null && _toastText.Length > 0 && DateTime.Now < _toastUntil)
            AttachToast();
        else if (_toastHost?.Parent is Panel oldToastPanel)
            oldToastPanel.Children.Remove(_toastHost);
        _dockHost.Children.Add(wrap);
    }

    /// <summary>r340：页头/浮层顶栏右侧的当前模式操作（考勤：日期节次 / 考勤历史 / 导出；点评：点评设置 / 展示模式）。</summary>
    internal StackPanel? BuildModeHeadActions(bool? compactOverride = null, bool overlay = false)
    {
        bool compact = compactOverride ?? HeadIsCompact();
        _headDateBtn = null;
        double h = overlay ? 38 : 30;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        void Add(Button b)
        {
            b.Margin = new Thickness(sp.Children.Count == 0 ? 0 : 6, 0, 0, 0);
            sp.Children.Add(b);
        }
        Button HeadBtn(string text, string kind, string tip)
        {
            var b = SeatUi.BtnKind(text, h, kind, 11, 8, overlay ? 13 : 12);
            b.ToolTip = tip;
            return b;
        }

        if (_mode == "attendance")
        {
            // r342：日期节次始终在页头常显（不再收进「更多」）；<1200 时「更多 ▾」只收考勤历史 / 导出
            var bDate = BuildDateButton(false);
            _headDateBtn = bDate;
            bDate.Height = overlay ? 36 : 32;
            bDate.ToolTip = "切换考勤日期与节次\n记录只存本机，不随数据包下发";
            Add(bDate);
            if (compact)
            {
                var more = HeadBtn("更多 ▾", "ghost", "更多考勤操作（窗口 <1200 折叠于此）");
                more.Click += (_, _) =>
                {
                    var items = new List<(string, Action)>();
                    if (!overlay) items.Add(("记录管理（编辑 / 删除 / 清理超期）…", OpenRecordManager));
                    OpenHeadMenu(more, items.ToArray());
                };
                var bExp0 = HeadBtn("导出 ▾", "ghost", "导出考勤 CSV（本节 / 全天 / 本周 / 本月 / 自定义）");
                bExp0.Click += (_, _) => OpenExportAttendanceMenu(bExp0, below: true);
                Add(bExp0);
                Add(more);
            }
            else
            {
                if (!overlay)
                {
                    var bHist = HeadBtn("记录管理", "ghost", "考勤 / 点评记录管理：编辑、改记录人、删除本节、逻辑删除可恢复、清理超期");
                    bHist.Click += (_, _) => OpenRecordManager();
                    Add(bHist);
                }
                var bExp = HeadBtn("导出 ▾", "ghost", "导出考勤 CSV（本节 / 全天 / 本周 / 本月 / 自定义）");
                bExp.Click += (_, _) => OpenExportAttendanceMenu(bExp, below: true);
                Add(bExp);
            }
        }
        else if (_mode == "review")
        {
            var bExpR = HeadBtn("导出 ▾", "ghost", "导出点评 CSV（本节 / 全天 / 本周 / 本月 / 自定义）");
            bExpR.Click += (_, _) => OpenExportReviewMenu(bExpR, below: true);
            if (compact)
            {
                var more = HeadBtn("更多 ▾", "ghost", "更多点评操作（窗口 <1200 折叠于此）");
                more.Click += (_, _) => OpenHeadMenu(more,
                    ("点评设置…（含抽人权重）", () => { if (AskReviewSettings()) RenderAll(); }),
                    ("展示模式（个人榜 / 小组得分悬浮窗）", () => SeatExchangeDialogs.OpenDisplay(OwnerWin, _roster, _reviews, _settings, this)),
                    ("记录管理（编辑 / 逻辑删除 / 清理超期）…", OpenRecordManager));
                Add(bExpR);
                Add(more);
            }
            else
            {
                var bSet = HeadBtn("点评设置", "ghost", "点评设置：随机人数 / 不重复 / 点评项 / 抽人权重…");
                bSet.Click += (_, _) => { if (AskReviewSettings()) RenderAll(); };
                Add(bSet);
                var bShow = HeadBtn("展示模式", "soft", "展示模式：个人榜 / 小组得分悬浮窗（可置顶，底部带 考勤 / 随机抽人）");
                bShow.Click += (_, _) => SeatExchangeDialogs.OpenDisplay(OwnerWin, _roster, _reviews, _settings, this);
                Add(bShow);
                Add(bExpR);
                var bRec = HeadBtn("记录管理", "ghost", "考勤 / 点评记录管理：编辑、逻辑删除可恢复、清理超期");
                bRec.Click += (_, _) => OpenRecordManager();
                Add(bRec);
            }
        }
        return sp.Children.Count > 0 ? sp : null;
    }

    /// <summary>r340：窗口 &lt;1200 时页头次要控件收进「更多 ▾」。</summary>
    bool HeadIsCompact()
    {
        double w = OwnerWin.ActualWidth;
        if (w < 100) w = ActualWidth > 10 ? ActualWidth + 80 : 1366;
        return w < 1200;
    }

    UIElement BuildNormalDock(bool compact, bool overlay)
    {
        // r342：去掉顶部 22px 浅灰状态行（反馈改走 toast），底坞只剩一行操作；按钮整体放大贴近浮层尺寸
        var dock = new Border
        {
            Background = SeatUi.Paper,
            BorderBrush = SeatUi.CardEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = compact ? new Thickness(10, 5, 10, 6) : new Thickness(13, 6, 13, 7),
            Margin = overlay ? new Thickness(8, 4, 8, 6) : new Thickness(14, 2, 12, 9),
            Effect = DockShadow(0x1A, 16, 2),
            Child = BuildActionRow(compact, overlay)
        };
        return dock;
    }

    /// <summary>专注 / 展示模式：底部居中悬浮操作坞（圆角悬浮 + 退出专注 + 模式分段 + 当前模式操作）。</summary>
    UIElement BuildFocusDock(bool compact)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var ft = new Button
        {
            Content = "‹ 退出专注",
            Height = 38, Padding = new Thickness(14, 0, 14, 0), FontSize = 14, FontWeight = FontWeights.SemiBold,
            Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            Foreground = SeatUi.PrimaryDark, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(8), FocusVisualStyle = null,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "退出专注 / 展示模式（Esc）"
        };
        ft.Click += (_, _) => RequestFocus(false);
        _focusToggleBtn = ft;
        row.Children.Add(ft);
        row.Children.Add(DockSep());
        row.Children.Add(SegBar(
            SegBtn("座位", _mode == "seat", () => SetMode("seat"), 38, 14, 8, 14.5),
            SegBtn("考勤", _mode == "attendance", () => SetMode("attendance"), 38, 14, 8, 14.5),
            SegBtn("点评", _mode == "review", () => SetMode("review"), 38, 14, 8, 14.5)));
        row.Children.Add(DockSep());

        var mid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        BuildModeActions(mid, right, compact: true, overlay: false);
        row.Children.Add(mid);
        if (right.Children.Count > 0)
        {
            row.Children.Add(DockSep());
            row.Children.Add(right);
        }

        return new Border
        {
            Child = row,
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0xD9, 0xE6)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Effect = DockShadow(0x24, 20, 3)
        };
    }

    UIElement BuildActionRow(bool compact, bool overlay)
    {
        var g = new Grid { Height = compact ? 44 : 50 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!overlay)
        {
            // r342：模式分段 / 专注同步放大（窄屏也保持 32 高，不缩成小控件）
            var seg = SegBar(
                SegBtn("座位", _mode == "seat", () => SetMode("seat"), compact ? 32 : 40, compact ? 10 : 16, 8, compact ? 13 : 14.5),
                SegBtn("考勤", _mode == "attendance", () => SetMode("attendance"), compact ? 32 : 40, compact ? 10 : 16, 8, compact ? 13 : 14.5),
                SegBtn("点评", _mode == "review", () => SetMode("review"), compact ? 32 : 40, compact ? 10 : 16, 8, compact ? 13 : 14.5));
            seg.Margin = new Thickness(0, 0, 8, 0);
            left.Children.Add(seg);

            bool focus = _focusChrome;
            var ft = new Button
            {
                Content = focus ? "‹ 退出专注" : "⛶ 专注",
                Height = compact ? 32 : 40, Padding = new Thickness(compact ? 10 : 14, 0, compact ? 10 : 14, 0),
                FontSize = compact ? 13 : 14.5, FontWeight = FontWeights.SemiBold,
                Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
                Foreground = SeatUi.PrimaryDark, Cursor = Cursors.Hand, Style = SeatUi.FlatBtnStyle(8), FocusVisualStyle = null,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = focus ? "退出专注 / 展示模式（Esc）" : "专注 / 展示模式（F11）：收起顶栏与侧栏，只留底部悬浮操作坞"
            };
            ft.Click += (_, _) => RequestFocus(!focus);
            _focusToggleBtn = ft;
            left.Children.Add(ft);
        }
        Grid.SetColumn(left, 0);
        g.Children.Add(left);

        var mid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        BuildModeActions(mid, right, compact, overlay);

        var midHost = new Border
        {
            Child = mid, Margin = new Thickness(overlay ? 0 : 10, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent
        };
        Grid.SetColumn(midHost, 1);
        g.Children.Add(midHost);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    // =====================================================================
    // 各模式操作行
    // =====================================================================
    void BuildModeActions(StackPanel mid, StackPanel right, bool compact, bool overlay)
    {
        Button AddMid(string text, string kind, string tip, double h = 32, double pad = 10, double fs = 12.5, double radius = 8)
        {
            // r342：去掉状态行后按钮整体放大（窄屏 36 高 / 宽屏 42 高，字号 13 / 14）
            if (compact) { h += 4; pad += 1; fs += 0.5; radius = 8; }
            else { h += 10; pad += 3; fs += 1.5; radius = 9; }
            var b = SeatUi.BtnKind(text, h, kind, pad, radius, fs);
            b.Margin = new Thickness(0, 0, compact ? 6 : 7, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            b.ToolTip = tip;
            mid.Children.Add(b);
            return b;
        }
        Button AddRight(string text, string kind, string tip, double h = 32, double pad = 10, double fs = 12.5)
        {
            if (compact) { h += 4; pad += 1; fs += 0.5; }
            else { h += 10; pad += 3; fs += 1.5; }
            var b = SeatUi.BtnKind(text, h, kind, pad, 9, fs);
            b.Margin = new Thickness(6, 0, 0, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            b.ToolTip = tip;
            right.Children.Add(b);
            return b;
        }
        Button AddMore(params (string Text, Action Act)[] items)
        {
            var b = AddRight("更多 ▾", "ghost", "更多操作（窄屏折叠于此）", 32, 9, 12);
            b.Click += (_, _) => OpenDockMenu(b, items);
            return b;
        }

        if (_mode == "seat")
        {
            if (_editMode)
            {
                // 调整方式分段（调整座位激活态 + 两人 / 两组 / 两列 / 两行 / 点选）
                double sh = compact ? 30 : 38, sp = compact ? 8 : 10, sf = compact ? 12 : 13.5;
                var seg = SegBar(
                    SegBtn("调整座位", true, () => { }, sh, sp, 6, sf),
                    SegBtn("两人对调", _adjustMode == "swap2", () => SetAdjustMode("swap2"), sh, sp, 6, sf),
                    SegBtn("两组对调", _adjustMode == "swapgroup", () => SetAdjustMode("swapgroup"), sh, sp, 6, sf),
                    SegBtn("两列对调", _adjustMode == "swapcol", () => SetAdjustMode("swapcol"), sh, sp, 6, sf),
                    SegBtn("两行对调", _adjustMode == "swaprow", () => SetAdjustMode("swaprow"), sh, sp, 6, sf),
                    SegBtn("点选", _adjustMode == "pick", () => SetAdjustMode("pick"), sh, sp, 6, sf));
                seg.Margin = new Thickness(0, 0, 6, 0);
                mid.Children.Add(seg);

                var bUndo = AddMid("撤销", "ghost", "一步撤销上次覆盖（座位 / 加座 / 排座）", 32, 8, 12);
                bUndo.Click += (_, _) => UndoLastBackup();
                if (!compact)
                {
                    var bChart = AddMid("按表格 / 图片排座…", "ghost", "按导入的 Excel / CSV 或图片中姓名的位置一键排座（自动备份）", 32, 9, 12);
                    bChart.Click += (_, _) => OpenChartImport();
                }

                if (compact)
                {
                    AddMore(("按表格 / 图片排座…", OpenChartImport), ("导出座位表（Excel）", ExportSeatSheetDialog));
                }
                else
                {
                    var bExp = AddRight("导出座位表", "ghost", "导出可编辑 / 可打印的座位表（Excel .xlsx）", 32, 9, 12);
                    bExp.Click += (_, _) => ExportSeatSheetDialog();
                }
                var bDone = AddRight("完成调整", "primary", "完成调整并回到查看模式", 34, 13, 12.5);
                bDone.Click += (_, _) => SetEditMode(false);
            }
            else
            {
                var bEdit = AddMid("调整座位", "soft", "调整座位：拖拽对调、点空白格标注加座、拖到空位挪位", 34, 12, 12.5);
                bEdit.Click += (_, _) => SetEditMode(true);

                var bGroup = AddMid("更多设置", "ghost", "位置小组设置：编组方案 / 组设置 / 整组对调…（换座不影响小组归属）");
                bGroup.Click += (_, _) => OpenGroupMenu(bGroup);

                var bMember = AddMid("分组方案", "ghost", "分组方案：按成员编组，换座不影响组内编号");
                bMember.Click += (_, _) => OpenMemberGroups();

                var bImport = AddMid("导入 / 排座", "ghost", "导入名单（.cbroster / .xlsx / .csv）与按名单顺序排座（不含成绩）");
                bImport.Click += (_, _) => OpenImport();

                var bExp = AddMid("导出座位表", "ghost", "导出可编辑 / 可打印的座位表（Excel .xlsx：姓名 / 小组 · 组内编号，含讲台、加座与未排座附注）");
                bExp.Click += (_, _) => ExportSeatSheetDialog();
            }
            return;
        }

        if (_mode == "attendance")
        {
            // r340：考勤日期节次 / 考勤历史 / 导出 已上移页头（浮层则上移顶栏右侧），底坞不再重复
            var bAll = AddMid("全部到齐", "soft", "把本节所有学生标记为出勤", 32, 9, 12);
            bAll.Click += (_, _) => MarkAllPresent();

            mid.Children.Add(BuildPenBox(compact));

            // r342：复制上一节移出「更多」，常显底坞（高频操作）
            var bCopy = AddMid("复制上一节", "ghost", "把上一节的考勤状态复制到本节", 32, 8, 12);
            bCopy.Click += (_, _) => CopyPrevAttendance();

            if (!overlay)
            {
                var chip = RecorderChip();
                if (chip is FrameworkElement cfe)
                {
                    cfe.Margin = new Thickness(6, 0, 2, 0);
                    cfe.VerticalAlignment = VerticalAlignment.Center;
                }
                right.Children.Add(chip);
            }

            if (compact)
            {
                var items = new List<(string, Action)>();
                if (!overlay) items.Add(("记录人…", ChangeRecorder));
                if (items.Count > 0) AddMore(items.ToArray());
            }
            return;
        }

        // ---- 点评 ----
        var pool = SeatService.DrawPoolWithGroups(_roster, _seating, _groups, _session, _draw, _settings, _scope);
        int drawn = _draw.Current?.Drawn.Count ?? 0;

        var bDraw = AddMid($"随机抽人 · {_settings.LastRandomCount} 人", "primary",
            "随机抽取学生点评（可改人数；本轮不重复；确认人数后自动切回「点评卡片」并播抽人动效）", 34, 12, 12.5);
        bDraw.Click += (_, _) => DoRandomDraw();

        string scopeTxt = compact ? $"范围：{ScopeShortLabel()} ▾" : $"范围：{ScopeLabel()} ▾";
        var bScope = AddMid(scopeTxt, "ghost", $"抽取范围：{ScopeLabel()}（点击切换）", 32, compact ? 8 : 10, compact ? 12 : 12.5);
        bScope.Click += (_, _) => OpenScopeMenu(bScope);

        var bProg = AddMid($"本轮进度 {drawn} / {pool.Count}", "ghost", "本轮已抽与当前范围可选人数（点击看说明）", 32, 9, 12);
        bProg.Click += (_, _) => SetStatus($"本轮已抽 {drawn} 人 · 当前范围可选 {pool.Count} 人 · 本轮不重复：{(_settings.RandomNoRepeat ? "开" : "关")}");

        var bReset = AddMid("重置本轮", "ghost", "重置随机本轮（清空本轮已抽，恢复可抽）", 32, 8, 12);
        bReset.Click += (_, _) =>
        {
            SeatService.ResetRound(_draw);
            _batch.Clear(); _batchChecked.Clear(); _batchRandom = 0; _batchId = null; _batchSource = "manual";
            Save("重置随机本轮");
            RenderAll();
        };

        bool narrowDrawer = ReviewPanelWidth() <= 0;
        // r340：点评设置 / 展示模式 已上移页头（浮层则上移顶栏右侧），底坞不再重复
        if (!compact && narrowDrawer)
        {
            var bDrawer = AddRight(_reviewDrawerOpen ? "收起点评面板" : "点评面板",
                _reviewDrawerOpen ? "soft" : "ghost", "窄屏时展开 / 收起点评面板");
            bDrawer.Click += (_, _) => { _reviewDrawerOpen = !_reviewDrawerOpen; RenderAll(); };
        }
        if (!overlay)
        {
            var chip = RecorderChip();
            if (chip is FrameworkElement cfe)
            {
                cfe.Margin = new Thickness(6, 0, 2, 0);
                cfe.VerticalAlignment = VerticalAlignment.Center;
            }
            right.Children.Add(chip);
        }
        if (compact)
        {
            var items = new List<(string, Action)>();
            if (!overlay) items.Add(("记录人…", ChangeRecorder));
            if (narrowDrawer) items.Add((_reviewDrawerOpen ? "收起点评面板" : "点评面板", () => { _reviewDrawerOpen = !_reviewDrawerOpen; RenderAll(); }));
            if (items.Count > 0) AddMore(items.ToArray());
        }
    }

    // =====================================================================
    // 考勤操作行片段（日期节次 / 标记笔 / 导出▾）
    // =====================================================================
    Button BuildDateButton(bool compact)
    {
        string subj = string.IsNullOrWhiteSpace(_session?.Subject) ? "课表未配置" : _session!.Subject;
        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = compact ? new Thickness(8, 0, 8, 0) : new Thickness(11, 0, 11, 0)
        };
        inner.Children.Add(new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = SeatUi.Primary,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
        });
        if (compact)
        {
            inner.Children.Add(SeatUi.Lbl($"{_date.Month} 月 {_date.Day} 日", 12, true, SeatUi.Ink));
            inner.Children.Add(SeatUi.Lbl("·", 12, false, new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC)), margin: new Thickness(5, 0, 5, 0)));
            inner.Children.Add(SeatUi.Lbl($"第 {_period} 节 ▾", 12, false, SeatUi.Ink));
        }
        else
        {
            inner.Children.Add(SeatUi.Lbl($"{_date.Month} 月 {_date.Day} 日 {WeekCn(_date)}", 12.5, true, SeatUi.Ink));
            inner.Children.Add(SeatUi.Lbl("·", 12.5, false, new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC)), margin: new Thickness(6, 0, 6, 0)));
            inner.Children.Add(SeatUi.Lbl($"第 {_period} 节（{subj}）▾", 12.5, false, SeatUi.Ink));
        }
        var b = new Button
        {
            Content = inner, Height = 32, Padding = new Thickness(0), Cursor = Cursors.Hand,
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            Style = SeatUi.FlatBtnStyle(8), FocusVisualStyle = null,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = compact
                ? $"切换考勤日期与节次（{_date.Month} 月 {_date.Day} 日 {WeekCn(_date)} · 第 {_period} 节 {subj}）"
                : "切换考勤日期与节次"
        };
        b.Click += (_, _) => OpenDatePeriodPicker();
        return b;
    }

    Border BuildPenBox(bool compact)
    {
        var pen = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!compact)
            pen.Children.Add(SeatUi.Lbl("标记笔", 11.5, false, SeatUi.Hint, margin: new Thickness(0, 0, 2, 0)));
        pen.Children.Add(PenChip("出勤", "present", SeatUi.Success));
        pen.Children.Add(PenChip("迟到", "late", LateDot));
        pen.Children.Add(PenChip("请假", "leave", SeatUi.Primary));
        pen.Children.Add(PenChip("缺勤", "absent", SeatUi.Danger));
        pen.Children.Add(PenChip("循环", "", SeatUi.Hint));
        return new Border
        {
            Background = SeatUi.Paper, BorderBrush = SeatUi.CardEdge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = compact ? new Thickness(4, 2, 2, 2) : new Thickness(8, 3, 4, 3),
            Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "选一种状态当标记笔，再点学生姓名即标为该状态；「循环」= 每点一次依次切换",
            Child = pen
        };
    }

    void OpenExportAttendanceMenu(Button anchor, bool below = false)
    {
        var items = new[]
        {
            ("本节考勤 CSV（可离线交给班主任）", (Action)ExportCurrentSession),
            ("全天考勤 CSV（当天所有节次，附记录人）", (Action)ExportDayAttendance),
            ("本周考勤 CSV（自然周 周一~周日）", () => ExportAttendanceRange("week")),
            ("本月考勤 CSV（自然月）", () => ExportAttendanceRange("month")),
            ("自定义日期范围考勤 CSV…", () => ExportAttendanceRange("custom"))
        };
        if (below) OpenHeadMenu(anchor, items);
        else OpenDockMenu(anchor, items);
    }

    void OpenExportReviewMenu(Button anchor, bool below = false)
    {
        var items = new[]
        {
            ("本节点评 CSV（今天，已删除的不导出）", (Action)(() => ExportReviewsRange("session"))),
            ("本周点评 CSV（自然周 周一~周日）", () => ExportReviewsRange("week")),
            ("本月点评 CSV（自然月）", () => ExportReviewsRange("month")),
            ("自定义日期范围点评 CSV…", () => ExportReviewsRange("custom"))
        };
        if (below) OpenHeadMenu(anchor, items);
        else OpenDockMenu(anchor, items);
    }

    void OpenDockMenu(Button anchor, params (string Text, Action Act)[] items)
        => OpenMenu(anchor, PlacementMode.Top, items);

    void OpenHeadMenu(Button anchor, params (string Text, Action Act)[] items)
        => OpenMenu(anchor, PlacementMode.Bottom, items);

    void OpenMenu(Button anchor, PlacementMode placement, params (string Text, Action Act)[] items)
    {
        var menu = new ContextMenu
        {
            Placement = placement,
            PlacementTarget = anchor,
            VerticalOffset = placement == PlacementMode.Bottom ? 4 : -4,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
            FontSize = 12.5
        };
        foreach (var (text, act) in items)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    string ScopeShortLabel()
    {
        if (_scope.StartsWith("pos:", StringComparison.Ordinal))
        {
            var g = _seating.Grouping.Groups.FirstOrDefault(x => x.Id == _scope[4..]);
            return g != null ? "位置组：" + g.Name : "全班";
        }
        if (_scope.StartsWith("mem:", StringComparison.Ordinal))
        {
            var g = _groups.Active?.Groups.FirstOrDefault(x => x.Id == _scope[4..]);
            return g != null ? "成员组：" + g.Name : "全班";
        }
        return "全班";
    }

    // =====================================================================
    // 导出座位表（可编辑 / 可打印 .xlsx）
    // =====================================================================
    void ExportSeatSheetDialog()
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出座位表（Excel）",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = SeatSheetExporter.DefaultFileName(_roster.ClassName, DateTime.Now),
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dlg.ShowDialog(OwnerWin) != true) return;
        try
        {
            string summary = SeatSheetExporter.Export(_roster, _seating, _groups, dlg.FileName, DateTime.Now);
            SetStatus(summary + " → " + dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(OwnerWin, "导出座位表失败：" + ex.Message, "导出座位表", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // =====================================================================
    // r338 诊断钩子（--ui-check 用，不写穿真实数据）
    // =====================================================================
    internal bool DiagDockCompact => _dockCompactApplied;
    internal string DiagToastText => _toastText;
    internal double DiagDockHeight => _dockHost.ActualHeight;
    internal bool DiagHasDateHeadButton => _headDateBtn != null;
    Button? _headDateBtn;

    /// <summary>r342 诊断：加座空位卡右上角 × 角标数量。</summary>
    internal int DiagBandBadgeCount
    {
        get
        {
            int n = 0;
            void Walk(DependencyObject d)
            {
                if (d is FrameworkElement fe && fe.Tag is string t && t.StartsWith("bandx:", StringComparison.Ordinal)) n++;
                foreach (object o in System.Windows.LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject c) Walk(c);
            }
            Walk(_seatHost);
            return n;
        }
    }

    internal List<string> DiagDockButtons
    {
        get
        {
            var list = new List<string>();
            void Walk(DependencyObject d)
            {
                if (d is Button b && b.Content is string s && s.Length > 0) list.Add(s);
                foreach (object o in System.Windows.LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject child) Walk(child);
            }
            Walk(_dockHost);
            return list;
        }
    }

    internal bool DiagHasDockButton(string text)
        => DiagDockButtons.Any(x => x.Contains(text, StringComparison.Ordinal));

    /// <summary>r340：页头右侧操作按钮文案（上移控件 / 窄屏折叠用）。</summary>
    internal List<string> DiagHeadActionButtons
    {
        get
        {
            var list = new List<string>();
            void Walk(DependencyObject d)
            {
                if (d is Button b && b.Content is string s && s.Length > 0) list.Add(s);
                foreach (object o in System.Windows.LogicalTreeHelper.GetChildren(d))
                    if (o is DependencyObject child) Walk(child);
            }
            Walk(_pageHeadHost);
            return list;
        }
    }
    internal bool DiagHasHeadAction(string text)
        => DiagHeadActionButtons.Any(x => x.Contains(text, StringComparison.Ordinal));

    internal SeatCornerInfo DiagCellCorners(string cellIndex)
    {
        var cell = SeatService.CellOf(_seating, cellIndex) ?? new SeatCell { Index = cellIndex };
        return CornerInfoOf(cell);
    }

    // r348：所有权重改动都写进当前评价方案的默认分并同步镜像字段
    internal void DiagSetPraiseWeight(int w)
    {
        var sch = SeatService.EnsureActiveReviewScheme(_settings, false);
        sch.PraiseWeight = Math.Abs(w == 0 ? 1 : w);
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
    }
    internal void DiagSetRemindWeight(int w)
    {
        var sch = SeatService.EnsureActiveReviewScheme(_settings, false);
        sch.RemindWeight = -Math.Abs(w == 0 ? 1 : w);
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
    }
    internal void DiagSetWeights(int praise, int remind)
    {
        var sch = SeatService.EnsureActiveReviewScheme(_settings, false);
        sch.PraiseWeight = Math.Abs(praise == 0 ? 1 : praise);
        sch.RemindWeight = -Math.Abs(remind == 0 ? 1 : remind);
        SeatService.EnsureActiveReviewScheme(_settings);
        RenderAll();
    }
    internal (int Praise, int Remind) DiagWeights => (_settings.PraiseWeight, _settings.RemindWeight);
    internal int DiagTrimReviews(int keep)
    {
        if (keep < 0) keep = 0;
        if (_reviews.Events.Count > keep)
        {
            _reviews.Events.RemoveRange(keep, _reviews.Events.Count - keep);
            RenderAll();
        }
        return _reviews.Events.Count;
    }
    internal void DiagClearReviews() { _reviews.Events.Clear(); RenderAll(); }
    internal void DiagSetEditMode(bool on) => SetEditMode(on);
    internal void DiagRunRandomDraw(int count) => RunRandomDraw(count);
    internal string DiagScopeLabel => ScopeLabel();
    internal string DiagExportSeatXlsx(string path)
        => SeatSheetExporter.Export(_roster, _seating, _groups, path, DateTime.Now);

    internal void DiagAddReviewRaw(string cellIndex, string kind, int points)
    {
        string sid = DiagStudentIdOf(cellIndex);
        if (sid.Length == 0 || _session == null) return;
        SeatService.AddReview(_reviews, _session, sid, kind, "", "", _recorder, null, "manual", points);
    }
}
