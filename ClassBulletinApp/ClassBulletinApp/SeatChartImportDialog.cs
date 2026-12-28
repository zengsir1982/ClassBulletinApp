using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClosedXML.Excel;
using Microsoft.Win32;
using ScheduleCore.Roster;
using ScheduleCore.Seat;
using Border = System.Windows.Controls.Border;
using Brush = System.Windows.Media.Brush;
using CheckBox = System.Windows.Controls.CheckBox;
using Cursors = System.Windows.Input.Cursors;
using Grid = System.Windows.Controls.Grid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace ClassBulletinApp;

/// <summary>按导入表格 / 图片中的姓名位置排座：一条落位记录。</summary>
internal sealed class SeatChartPlacement
{
    public string StudentId { get; set; } = "";
    public string RawText { get; set; } = "";
    public string Level { get; set; } = "high";
    /// <summary>主阵列相对行：主阵列 0..mainRows-1；底排加座带从 mainRows 继续。</summary>
    public int Row { get; set; }
    /// <summary>主阵列相对列：主阵列 0..mainCols-1；右加座带从 mainCols 继续，左加座带为负数。</summary>
    public int Col { get; set; }
    /// <summary>main = 主阵列 / band = 加座带 / zone = 讲台侧加座。</summary>
    public string Kind { get; set; } = "main";
    /// <summary>Kind=zone 时：podium-left / podium-right。</summary>
    public string Zone { get; set; } = "";
    /// <summary>Kind=zone 时：槽号（1 起，离讲台最近为 1）。</summary>
    public int Slot { get; set; }
    /// <summary>Kind=band 时：该格当前未标加座，写入前需要自动补标。</summary>
    public bool NeedsMark { get; set; }
}

/// <summary>源表 / 图片原始识别结果：网格命中（排/列）与讲台侧命中分开保存，便于按选项重算。</summary>
internal sealed class SeatChartRaw
{
    public List<(int R, int C, SeatChartPlacement P)> Grid { get; } = new();
    public List<SeatChartPlacement> PodiumSides { get; } = new();
}

/// <summary>
/// 三步向导：选源（Excel/CSV 座位表或图片） → 按单元格行列 / OCR 坐标聚类映射主阵列 → 预览后一键写入。
/// 只作候选落位与预览，真正写入由调用方先备份、且只覆盖主阵列、不动加座带与名单。
/// </summary>
internal sealed class SeatChartImportDialog : Window
{
    readonly SeatRoster _roster;
    readonly SeatingLayout _seating;
    readonly bool _canConfigOcr;
    readonly TextBlock _summary = SeatUi.Lbl("请选择座位表文件（Excel / CSV，或含姓名的座位照片）。", 12, false, SeatUi.Body, wrap: TextWrapping.Wrap);
    readonly TextBlock _ocrState = SeatUi.Lbl("", 11.5, false, SeatUi.Muted, margin: new Thickness(12, 0, 0, 0));
    readonly WrapPanel _unmatched = new();
    readonly TextBlock _previewHint = SeatUi.Lbl("", 11, false, SeatUi.Hint, margin: new Thickness(0, 0, 0, 4));
    readonly WrapPanel _zonePreview = new() { Margin = new Thickness(0, 0, 0, 6) };
    readonly Grid _preview = new();
    readonly CheckBox _compress = new CheckBox
    {
        Content = "压缩空白行 / 列（把过道收掉，推荐）", IsChecked = true,
        FontSize = 12, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center
    };
    readonly CheckBox _flipV = new CheckBox
    {
        Content = "上下翻转（源表讲台在下方 / 第一排在下）", IsChecked = false,
        FontSize = 12, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center
    };
    readonly CheckBox _flipH = new CheckBox
    {
        Content = "左右翻转（列序镜像）", IsChecked = false,
        FontSize = 12, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center
    };
    readonly TextBlock _autoNote = SeatUi.Lbl("", 11.5, false, SeatUi.Warn);
    readonly CheckBox _autoMark = new CheckBox
    {
        Content = "自动补标所需加座格", IsChecked = false,
        FontSize = 12, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "识别到落在已开启加座带上、但还没标加座的姓名时，写入时一并把它们标为加座（默认关；只补标，不改网格尺寸与加座带开关）"
    };
    readonly TextBox _colOffset = new TextBox { Text = "0", Width = 42, Height = 28, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBox _rowOffset = new TextBox { Text = "0", Width = 42, Height = 28, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
    readonly Button _apply;

    string? _filePath;
    SeatChartRaw _raw = new();
    List<SeatChartPlacement> _all = new();
    List<SeatChartPlacement> _valid = new();
    List<SeatChartPlacement> _mainValid = new();
    List<SeatChartPlacement> _bandValid = new();
    List<SeatChartPlacement> _zoneValid = new();
    List<SeatChartPlacement> _bandPendingMark = new();   // 未标加座且本次不补标（仅提示）
    List<SeatChartPlacement> _outOfGrid = new();
    List<SeatChartPlacement> _zoneOverflow = new();
    bool _suppressFlipEvents;
    SeatRoster _viewRoster;                       // 预览用名单视图（现有 + 本次待新建；不动 _roster 本体）
    List<SeatStudent> _newStudents = new();
    bool _writeBackMain = true;
    (string Path, bool Image)? _pendingPreload;

    public List<SeatChartPlacement>? Result { get; private set; }
    /// <summary>C3：按位置识别时新建的座位表学生（调用方确认写入后才并入名单）。</summary>
    public List<SeatStudent> NewStudents => _newStudents;
    /// <summary>C3：是否把新建学生同步写回主花名册（默认勾选）。</summary>
    public bool WriteBackMainRoster => _writeBackMain;

    public SeatChartImportDialog(Window? owner, SeatRoster roster, SeatingLayout seating, bool canConfigOcr)
    {
        _roster = roster;
        _viewRoster = roster;
        _seating = seating;
        _canConfigOcr = canConfigOcr;
        SeatUi.SetupWindow(this, "按表格 / 图片位置排座", 820, 640, owner);
        MinWidth = 680; MinHeight = 520;
        ResizeMode = ResizeMode.CanResize;

        var root = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 标题
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 选源
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 选项
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 方向
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 摘要
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 预览
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底部

        var title = new StackPanel();
        title.Children.Add(SeatUi.Lbl("按表格 / 图片位置排座", 17, true, SeatUi.Ink));
        title.Children.Add(SeatUi.Lbl("读取表格单元格或图片中的学生姓名位置，映射到当前主阵列并预览；同时识别已开启的加座带与讲台侧加座。写入前自动备份，只填座、不删名单。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        Grid.SetRow(title, 0);
        root.Children.Add(title);

        var bExcel = SeatUi.BtnKind("① 选 Excel / CSV 座位表…", 32, "primary", 12, 10, 12.5);
        bExcel.Click += (_, _) => PickFile(false);
        var bImage = SeatUi.BtnKind("② 选座位表图片（OCR）…", 32, "ghost", 12, 10, 12.5);
        bImage.Click += (_, _) => PickFile(true);
        var srcRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        srcRow.Children.Add(bExcel); srcRow.Children.Add(bImage);
        Grid.SetRow(srcRow, 1);
        root.Children.Add(srcRow);

        var opts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        opts.Children.Add(_compress);
        opts.Children.Add(SeatUi.Lbl("列偏移", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 0, 4, 0)));
        opts.Children.Add(_colOffset);
        opts.Children.Add(SeatUi.Lbl("行偏移", 11.5, false, SeatUi.Muted, margin: new Thickness(12, 0, 4, 0)));
        opts.Children.Add(_rowOffset);
        opts.Children.Add(_ocrState);
        _compress.Checked += (_, _) => Rebuild();
        _compress.Unchecked += (_, _) => Rebuild();
        _colOffset.TextChanged += (_, _) => Rebuild();
        _rowOffset.TextChanged += (_, _) => Rebuild();
        Grid.SetRow(opts, 2);
        root.Children.Add(opts);

        // r329：自动提示较长，用 WrapPanel 让它在选项挤不下时整段折到下一行，不被右边缘裁掉
        var dirRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        _autoNote.VerticalAlignment = VerticalAlignment.Center;
        dirRow.Children.Add(_flipV);
        dirRow.Children.Add(_flipH);
        dirRow.Children.Add(_autoMark);
        dirRow.Children.Add(_autoNote);
        _flipV.Checked += (_, _) => { if (!_suppressFlipEvents) { _autoNote.Text = ""; Rebuild(); } };
        _flipV.Unchecked += (_, _) => { if (!_suppressFlipEvents) { _autoNote.Text = ""; Rebuild(); } };
        _flipH.Checked += (_, _) => { if (!_suppressFlipEvents) Rebuild(); };
        _flipH.Unchecked += (_, _) => { if (!_suppressFlipEvents) Rebuild(); };
        _autoMark.Checked += (_, _) => { if (!_suppressFlipEvents) Rebuild(); };
        _autoMark.Unchecked += (_, _) => { if (!_suppressFlipEvents) Rebuild(); };
        Grid.SetRow(dirRow, 3);
        root.Children.Add(dirRow);

        var summaryBox = new Border
        {
            Background = SeatUi.PrimarySoft, BorderBrush = SeatUi.PrimaryBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 8)
        };
        var sumStack = new StackPanel();
        sumStack.Children.Add(_summary);
        sumStack.Children.Add(_unmatched);
        summaryBox.Child = sumStack;
        Grid.SetRow(summaryBox, 4);
        root.Children.Add(summaryBox);

        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = SeatUi.Surface, Margin = new Thickness(0, 0, 0, 8)
        };
        var previewWrap = new StackPanel { Margin = new Thickness(10, 10, 10, 10) };
        previewWrap.Children.Add(_previewHint);
        previewWrap.Children.Add(_zonePreview);
        previewWrap.Children.Add(_preview);
        sv.Content = previewWrap;
        Grid.SetRow(sv, 5);
        root.Children.Add(sv);

        _apply = SeatUi.Btn("写入座位（自动备份）", 34, true, 18);
        _apply.IsEnabled = false;
        _apply.Click += (_, _) =>
        {
            Result = _valid;
            DialogResult = true;
        };
        var cancel = SeatUi.Btn("取消", 34, pad: 18);
        cancel.Click += (_, _) => DialogResult = false;
        var footer = SeatUi.DialogFooter(_apply, cancel);
        Grid.SetRow(footer, 6);
        root.Children.Add(footer);

        Content = root;
        RefreshOcrState();
        Loaded += (_, _) =>
        {
            if (_pendingPreload is { } p)
            {
                _pendingPreload = null;
                LoadFileWithReview(p.Path, p.Image);
            }
        };
    }

    /// <summary>由「导入与排座 → ⑤ 座位表版」预先指定文件：窗口显示后自动读取 + 名单校对。</summary>
    internal void PreloadFile(string path, bool image) => _pendingPreload = (path, image);

    internal void DiagLoadCsv(string path)
    {
        _filePath = path;
        LoadHits(ParseTableRaw(path, _roster));
    }
    internal void DiagSetFlip(bool vertical, bool horizontal)
    {
        _suppressFlipEvents = true;
        _flipV.IsChecked = vertical;
        _flipH.IsChecked = horizontal;
        _suppressFlipEvents = false;
        _autoNote.Text = "";
        Rebuild();
    }
    internal void DiagSetCompress(bool on)
    {
        _suppressFlipEvents = true;
        _compress.IsChecked = on;
        _suppressFlipEvents = false;
        Rebuild();
    }
    internal void DiagSetAutoMark(bool on)
    {
        _suppressFlipEvents = true;
        _autoMark.IsChecked = on;
        _suppressFlipEvents = false;
        Rebuild();
    }
    internal bool DiagFlipV => _flipV.IsChecked == true;
    internal bool DiagFlipH => _flipH.IsChecked == true;
    internal bool DiagAutoMark => _autoMark.IsChecked == true;
    internal string DiagAutoNote => _autoNote.Text;
    internal string DiagSummaryText => _summary.Text;
    internal List<SeatChartPlacement> DiagPlacements => _valid;
    internal int DiagPendingMarkCount => _bandPendingMark.Count;
    internal int DiagPreviewCellCount => _preview.Children.Count;
    internal int DiagZonePreviewCount => _zonePreview.Children.Count;

    void RefreshOcrState()
    {
        var cfg = SeatOcrConfigStore.Load();
        bool has = !string.IsNullOrWhiteSpace(cfg.SecretId) && !string.IsNullOrWhiteSpace(cfg.SecretKey);
        _ocrState.Text = "云端 OCR 密钥：" + (has ? "已配置" : "未配置（图片识别不可用，可用 Excel / CSV）");
        _ocrState.Foreground = has ? SeatUi.Success : SeatUi.Warn;
    }

    void PickFile(bool image)
    {
        var dlg = new OpenFileDialog
        {
            Title = image ? "选择座位表图片" : "选择 Excel / CSV 座位表",
            Filter = image ? "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"
                           : "座位表 (*.xlsx;*.xlsm;*.csv)|*.xlsx;*.xlsm;*.csv|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        _filePath = dlg.FileName;
        LoadFileWithReview(_filePath, image);
    }

    // =====================================================================
    // C3：按位置识别 → 名单校对（无名单自动以座位表姓名建册；已有名单先校对再合并）→ 预览排座
    // =====================================================================

    void ShowEmpty(string message)
    {
        _raw = new SeatChartRaw();
        _all.Clear(); _valid.Clear(); _mainValid.Clear(); _bandValid.Clear(); _zoneValid.Clear();
        _bandPendingMark.Clear(); _outOfGrid.Clear(); _zoneOverflow.Clear();
        _viewRoster = _roster;
        _newStudents = new();
        _preview.Children.Clear(); _preview.ColumnDefinitions.Clear(); _preview.RowDefinitions.Clear();
        _zonePreview.Children.Clear(); _unmatched.Children.Clear(); _previewHint.Text = "";
        _zonePreview.Visibility = Visibility.Collapsed;
        _summary.Text = message;
        _apply.IsEnabled = false;
    }

    void LoadFileWithReview(string path, bool image)
    {
        try
        {
            List<SeatChartNameHit> hits;
            if (image)
            {
                hits = ReadImageHits(path, out string ierr);
                if (hits.Count == 0)
                {
                    ShowEmpty(ierr.Length > 0 ? ierr : "图片里没有识别到可用的姓名（可改用 Excel / CSV 座位表）。");
                    return;
                }
            }
            else
            {
                hits = ReadTableHits(path);
                if (hits.Count == 0)
                {
                    ShowEmpty("表格里没有找到可作为姓名的单元格内容（请确认选的是座位表，姓名单元格为 2~4 个汉字）。");
                    return;
                }
            }

            var main = ClassRosterStore.Load();
            string cls = ClassRosterService.NormClass(string.IsNullOrWhiteSpace(_roster.ClassKey) ? _roster.ClassName : _roster.ClassKey);
            var decisions = SeatChartRosterBootstrap.BuildDecisions(hits, _roster, main, cls);
            if (decisions.Count == 0)
            {
                ShowEmpty("识别到的内容里没有有效姓名。");
                return;
            }
            var review = new SeatChartRosterReviewWindow(decisions, _roster, image ? RosterConst.SourceOcr : RosterConst.SourceExcel, main, cls, this);
            if (review.ShowDialog() != true)
            {
                // 取消校对：不改名单、保留当前窗口状态
                return;
            }

            _newStudents = review.ResultNewStudents ?? new();
            _writeBackMain = review.WriteBackMain;
            var view = new SeatRoster { Schema = _roster.Schema, ClassName = _roster.ClassName, ClassKey = _roster.ClassKey };
            view.Students.AddRange(_roster.Students);
            foreach (var st in _newStudents)
                if (!view.Students.Any(x => string.Equals(x.StudentId, st.StudentId, StringComparison.Ordinal)))
                    view.Students.Add(st);
            _viewRoster = view;

            var raw = new SeatChartRaw();
            foreach (var d in review.ResultDecisions)
            {
                if (d.IsIgnore || string.IsNullOrEmpty(d.StudentId)) continue;
                var p = new SeatChartPlacement
                {
                    StudentId = d.StudentId, RawText = d.RawText,
                    Level = d.FinalLevel == "mid" ? "mid" : "high"
                };
                if (d.IsZone)
                {
                    p.Kind = "zone"; p.Zone = d.Zone; p.Slot = d.Slot;
                    raw.PodiumSides.Add(p);
                }
                else
                {
                    p.Kind = "main";
                    raw.Grid.Add((d.R, d.C, p));
                }
            }
            if (raw.Grid.Count == 0 && raw.PodiumSides.Count == 0)
            {
                ShowEmpty("校对后没有可导入的学生（全部忽略或姓名无效）。");
                return;
            }
            LoadHits(raw);
        }
        catch (Exception ex)
        {
            ShowEmpty("读取失败：" + ex.Message);
        }
    }

    /// <summary>表格：读出所有像姓名的单元格（不先按名单过滤）；「讲台」同一行左右两侧归入讲台侧加座。</summary>
    static List<SeatChartNameHit> ReadTableHits(string path)
    {
        var grid = ReadGrid(path);
        int poolR = -1, poolC = -1;
        for (int r = 0; r < grid.Count && poolR < 0; r++)
            for (int c = 0; c < grid[r].Length; c++)
            {
                string t = (grid[r][c] ?? "").Trim();
                if (t.Length >= 2 && t.Length <= 6 && t.Contains("讲台", StringComparison.Ordinal)) { poolR = r; poolC = c; break; }
            }
        var raw = new List<SeatChartNameHit>();
        var left = new List<(int Dist, SeatChartNameHit H)>();
        var right = new List<(int Dist, SeatChartNameHit H)>();
        for (int r = 0; r < grid.Count; r++)
            for (int c = 0; c < grid[r].Length; c++)
            {
                string text = (grid[r][c] ?? "").Trim();
                if (!SeatChartRosterBootstrap.IsNameCandidate(text)) continue;
                var h = new SeatChartNameHit { RawText = text, R = r, C = c };
                if (poolR >= 0 && r == poolR)
                {
                    h.IsZone = true;
                    if (c < poolC) { h.Zone = "podium-left"; left.Add((poolC - c, h)); }
                    else if (c > poolC) { h.Zone = "podium-right"; right.Add((c - poolC, h)); }
                    continue;
                }
                raw.Add(h);
            }
        int slot = 1;
        foreach (var (_, h) in left.OrderBy(x => x.Dist).ThenBy(x => x.H.RawText, StringComparer.Ordinal))
        { h.Slot = slot++; raw.Add(h); }
        slot = 1;
        foreach (var (_, h) in right.OrderBy(x => x.Dist).ThenBy(x => x.H.RawText, StringComparer.Ordinal))
        { h.Slot = slot++; raw.Add(h); }
        return raw;
    }

    /// <summary>图片：OCR 识别出像姓名的文本行（不先按名单过滤），同名去重取置信度最高；讲台同行左右归入讲台侧加座。</summary>
    List<SeatChartNameHit> ReadImageHits(string path, out string error)
    {
        error = "";
        var cfg = SeatOcrConfigStore.Load();
        if (string.IsNullOrWhiteSpace(cfg.SecretId) || string.IsNullOrWhiteSpace(cfg.SecretKey))
        {
            if (!_canConfigOcr) SeatExchangeDialogs.AskOcrKeyConfig(this, false);
            cfg = SeatOcrConfigStore.Load();
        }
        if (string.IsNullOrWhiteSpace(cfg.SecretId) || string.IsNullOrWhiteSpace(cfg.SecretKey))
        {
            error = "未配置腾讯云 OCR 密钥，图片识别暂不可用；可改用 Excel / CSV 座位表。";
            MessageBox.Show(this, "未配置腾讯云 OCR 密钥，图片识别暂不可用。\n可先用 Excel / CSV 座位表按位置排座，或改用「名单点选落位」。",
                "按图片位置排座", MessageBoxButton.OK, MessageBoxImage.Information);
            return new();
        }
        if (!SeatExchangeDialogs.AskOcrConsent(this)) { error = "未同意云端识别隐私告知，已取消。"; return new(); }
        var provider = new TencentSeatOcrProvider();
        var detected = Task.Run(() => provider.RecognizeAsync(path, cfg.SecretId, cfg.SecretKey, cfg.Region)).GetAwaiter().GetResult();
        var candidates = detected
            .Where(c => SeatChartRosterBootstrap.IsNameCandidate(c.Text))
            .GroupBy(c => SeatImporter.NormalizeName(c.Text), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.Confidence).First())
            .ToList();
        if (candidates.Count == 0)
        {
            error = "图片里没有识别到像姓名的文本（请确认是清晰座位表照片，或改用 Excel / CSV）。";
            return new();
        }
        var podium = detected.FirstOrDefault(d => (d.Text ?? "").Trim().Contains("讲台", StringComparison.Ordinal));
        var hits = new List<SeatChartNameHit>();
        var gridCands = new List<SeatOcrCandidate>();
        var left = new List<(double Dist, SeatChartNameHit H)>();
        var right = new List<(double Dist, SeatChartNameHit H)>();
        double tolY = 0;
        if (podium != null)
        {
            var ys = candidates.Select(c => c.Y).OrderBy(v => v).ToList();
            var gaps = new List<double>();
            for (int i = 1; i < ys.Count; i++) { double g = ys[i] - ys[i - 1]; if (g > 4) gaps.Add(g); }
            gaps.Sort();
            tolY = gaps.Count > 0 ? Math.Max(18, gaps[gaps.Count / 2] * 0.6) : 1e9;
        }
        foreach (var c in candidates)
        {
            var h = new SeatChartNameHit { RawText = (c.Text ?? "").Trim() };
            if (podium != null && Math.Abs(c.Y - podium.Y) <= tolY && Math.Abs(c.X - podium.X) > 1)
            {
                h.IsZone = true;
                if (c.X < podium.X) { h.Zone = "podium-left"; left.Add((podium.X - c.X, h)); }
                else { h.Zone = "podium-right"; right.Add((c.X - podium.X, h)); }
            }
            else gridCands.Add(c);
        }
        if (gridCands.Count > 0)
        {
            var rowOf = ClusterRank(gridCands.Select(c => c.Y).ToList());
            var colOf = ClusterRank(gridCands.Select(c => c.X).ToList());
            for (int i = 0; i < gridCands.Count; i++)
                hits.Add(new SeatChartNameHit { RawText = (gridCands[i].Text ?? "").Trim(), R = rowOf[i], C = colOf[i] });
        }
        int slot = 1;
        foreach (var (_, h) in left.OrderBy(x => x.Dist)) { h.Slot = slot++; hits.Add(h); }
        slot = 1;
        foreach (var (_, h) in right.OrderBy(x => x.Dist)) { h.Slot = slot++; hits.Add(h); }
        return hits;
    }

    /// <summary>读入原始命中后：自动判断讲台方向，再按当前选项重算映射与预览。</summary>
    void LoadHits(SeatChartRaw raw)
    {
        _raw = raw;
        _autoNote.Text = "";
        bool autoV = false;
        if (raw.Grid.Count > 0)
        {
            int mainRows = SeatService.MainRows(_seating), mainCols = SeatService.MainCols(_seating);
            bool comp = _compress.IsChecked == true;
            int dc = ParseInt(_colOffset.Text), dr = ParseInt(_rowOffset.Text);
            var normal = MapByGrid(raw.Grid, comp, dc, dr, false, false);
            int n0 = normal.Count(p => p.Row >= 0 && p.Row < mainRows && p.Col >= 0 && p.Col < mainCols);
            var flippedV = MapByGrid(raw.Grid, comp, dc, dr, true, false);
            int n1 = flippedV.Count(p => p.Row >= 0 && p.Row < mainRows && p.Col >= 0 && p.Col < mainCols);
            bool rowOverflow = normal.Any(p => p.Row >= mainRows || p.Row < 0);
            // 源表排数超出主阵列且翻转不减少落位：按「源表讲台在下」自动翻转，并明确提示可手动取消
            if (rowOverflow && n1 >= n0)
            {
                autoV = true;
                _autoNote.Text = "源表排数多于主阵列，已按讲台在下方自动上下翻转（可手动取消）";
            }
        }
        _suppressFlipEvents = true;
        _flipV.IsChecked = autoV;
        _flipH.IsChecked = false;
        _suppressFlipEvents = false;
        Rebuild();
    }

    static List<string[]> ReadGrid(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".csv")
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch { text = File.ReadAllText(path, Encoding.Default); }
            return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(l => l.TrimStart('\uFEFF').Split(',')).ToList();
        }
        using var wb = new XLWorkbook(path);
        var ws = wb.Worksheets.FirstOrDefault() ?? throw new Exception("Excel 无工作表");
        var used = ws.RangeUsed() ?? throw new Exception("Excel 为空");
        return used.Rows().Select(r => r.Cells().Select(c => c.GetString().Trim()).ToArray()).ToList();
    }

    /// <summary>Excel / CSV：按单元格行列读取，匹配在读名单；同一「讲台」行左右两侧的姓名归入讲台侧加座。</summary>
    internal static SeatChartRaw ParseTableRaw(string path, SeatRoster roster)
    {
        var grid = ReadGrid(path);
        int poolR = -1, poolC = -1;
        for (int r = 0; r < grid.Count && poolR < 0; r++)
            for (int c = 0; c < grid[r].Length; c++)
            {
                string t = (grid[r][c] ?? "").Trim();
                if (t.Length >= 2 && t.Length <= 6 && t.Contains("讲台", StringComparison.Ordinal)) { poolR = r; poolC = c; break; }
            }
        var raw = new SeatChartRaw();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var left = new List<(int Dist, SeatChartPlacement P)>();
        var right = new List<(int Dist, SeatChartPlacement P)>();
        for (int r = 0; r < grid.Count; r++)
            for (int c = 0; c < grid[r].Length; c++)
            {
                string text = (grid[r][c] ?? "").Trim();
                if (text.Length < 2 || text.Length > 8) continue;
                if (text.Contains("姓名") || text.Contains("学号") || text.Contains("班级") || text.Contains("讲台")) continue;
                var m = SeatImporter.MatchStudent(text, roster.ActiveStudents);
                if (m.Student == null || m.Level == "none" || !usedIds.Add(m.Student.StudentId)) continue;
                var p = new SeatChartPlacement { StudentId = m.Student.StudentId, RawText = text, Level = m.Level };
                if (poolR >= 0 && r == poolR)
                {
                    p.Kind = "zone";
                    if (c < poolC) { p.Zone = "podium-left"; left.Add((poolC - c, p)); }
                    else if (c > poolC) { p.Zone = "podium-right"; right.Add((c - poolC, p)); }
                    continue;
                }
                p.Kind = "main";
                raw.Grid.Add((r, c, p));
            }
        // 离讲台最近的排 1 号槽
        int slot = 1;
        foreach (var (_, p) in left.OrderBy(x => x.Dist).ThenBy(x => x.P.RawText, StringComparer.Ordinal))
        { p.Slot = slot++; raw.PodiumSides.Add(p); }
        slot = 1;
        foreach (var (_, p) in right.OrderBy(x => x.Dist).ThenBy(x => x.P.RawText, StringComparer.Ordinal))
        { p.Slot = slot++; raw.PodiumSides.Add(p); }
        return raw;
    }

    static string SwapZone(string zone) => zone == "podium-left" ? "podium-right" : zone == "podium-right" ? "podium-left" : zone;

    /// <summary>纯解析：Excel / CSV 单元格姓名 → 主阵列 / 加座带坐标 + 讲台侧加座（诊断也可直接调用，不弹文件框）。</summary>
    internal static List<SeatChartPlacement> ParseTable(string path, SeatRoster roster,
        bool compress = true, int dc = 0, int dr = 0, bool flipV = false, bool flipH = false)
    {
        var raw = ParseTableRaw(path, roster);
        var list = MapByGrid(raw.Grid, compress, dc, dr, flipV, flipH);
        foreach (var p in raw.PodiumSides)
            list.Add(new SeatChartPlacement
            {
                StudentId = p.StudentId, RawText = p.RawText, Level = p.Level,
                Kind = "zone", Zone = flipH ? SwapZone(p.Zone) : p.Zone, Slot = p.Slot
            });
        return list;
    }

    /// <summary>图片：OCR 识别后按 Y / X 聚类；「讲台」同一行的左右姓名归入讲台侧加座。</summary>
    SeatChartRaw ReadImageRaw(string path)
    {
        var cfg = SeatOcrConfigStore.Load();
        if (string.IsNullOrWhiteSpace(cfg.SecretId) || string.IsNullOrWhiteSpace(cfg.SecretKey))
        {
            if (!_canConfigOcr) SeatExchangeDialogs.AskOcrKeyConfig(this, false);
            cfg = SeatOcrConfigStore.Load();
        }
        if (string.IsNullOrWhiteSpace(cfg.SecretId) || string.IsNullOrWhiteSpace(cfg.SecretKey))
        {
            MessageBox.Show(this, "未配置腾讯云 OCR 密钥，图片识别暂不可用。\n可先用 Excel / CSV 座位表按位置排座，或改用「名单点选落位」。",
                "按图片位置排座", MessageBoxButton.OK, MessageBoxImage.Information);
            return new();
        }
        if (!SeatExchangeDialogs.AskOcrConsent(this)) return new();
        var provider = new TencentSeatOcrProvider();
        var detected = Task.Run(() => provider.RecognizeAsync(path, cfg.SecretId, cfg.SecretKey, cfg.Region)).GetAwaiter().GetResult();
        var matched = SeatOcrConfigStore.MatchToRoster(detected, _roster)
            .Where(c => c.Student != null && !(c.Text ?? "").Contains("讲台"))
            .GroupBy(c => c.Student!.StudentId).Select(g => g.First()).ToList();
        if (matched.Count == 0) return new();
        var podium = detected.FirstOrDefault(d => (d.Text ?? "").Trim().Contains("讲台"));
        var raw = new SeatChartRaw();
        var gridMatched = new List<SeatOcrCandidate>();
        var left = new List<(double Dist, SeatChartPlacement P)>();
        var right = new List<(double Dist, SeatChartPlacement P)>();
        double tolY = 0;
        if (podium != null)
        {
            var ys = matched.Select(c => c.Y).OrderBy(v => v).ToList();
            var gaps = new List<double>();
            for (int i = 1; i < ys.Count; i++) { double g = ys[i] - ys[i - 1]; if (g > 4) gaps.Add(g); }
            gaps.Sort();
            tolY = gaps.Count > 0 ? Math.Max(18, gaps[gaps.Count / 2] * 0.6) : 1e9;
        }
        foreach (var c in matched)
        {
            var p = new SeatChartPlacement { StudentId = c.Student!.StudentId, RawText = c.Text, Level = c.Level };
            if (podium != null && Math.Abs(c.Y - podium.Y) <= tolY && Math.Abs(c.X - podium.X) > 1)
            {
                p.Kind = "zone";
                if (c.X < podium.X) { p.Zone = "podium-left"; left.Add((podium.X - c.X, p)); }
                else { p.Zone = "podium-right"; right.Add((c.X - podium.X, p)); }
            }
            else { p.Kind = "main"; gridMatched.Add(c); }
        }
        if (gridMatched.Count > 0)
        {
            var rowOf = ClusterRank(gridMatched.Select(c => c.Y).ToList());
            var colOf = ClusterRank(gridMatched.Select(c => c.X).ToList());
            for (int i = 0; i < gridMatched.Count; i++)
            {
                var c = gridMatched[i];
                raw.Grid.Add((rowOf[i], colOf[i], new SeatChartPlacement
                {
                    StudentId = c.Student!.StudentId, RawText = c.Text, Level = c.Level, Kind = "main"
                }));
            }
        }
        int slot = 1;
        foreach (var (_, p) in left.OrderBy(x => x.Dist)) { p.Slot = slot++; raw.PodiumSides.Add(p); }
        slot = 1;
        foreach (var (_, p) in right.OrderBy(x => x.Dist)) { p.Slot = slot++; raw.PodiumSides.Add(p); }
        return raw;
    }

    static int ParseInt(string s) => int.TryParse(s, out int v) ? v : 0;

    static List<int> ClusterRank(List<double> values)
    {
        int n = values.Count;
        var order = Enumerable.Range(0, n).OrderBy(i => values[i]).ToArray();
        var gaps = new List<double>();
        for (int i = 1; i < n; i++)
        {
            double g = values[order[i]] - values[order[i - 1]];
            if (g > 0.5) gaps.Add(g);
        }
        gaps.Sort();
        double tol = gaps.Count > 0 ? Math.Max(4.0, gaps[gaps.Count / 2] * 0.55) : 1e9;
        var rank = new int[n];
        int cur = 0;
        rank[order[0]] = 0;
        for (int i = 1; i < n; i++)
        {
            if (values[order[i]] - values[order[i - 1]] > tol) cur++;
            rank[order[i]] = cur;
        }
        return rank.ToList();
    }

    static List<SeatChartPlacement> MapByGrid(List<(int R, int C, SeatChartPlacement P)> hits,
        bool compress, int dc, int dr, bool flipV = false, bool flipH = false)
    {
        if (hits.Count == 0) return new();
        dc = Math.Clamp(dc, -5, 5); dr = Math.Clamp(dr, -5, 5);
        var rows = hits.Select(h => h.R).Distinct().OrderBy(x => x).ToList();
        var cols = hits.Select(h => h.C).Distinct().OrderBy(x => x).ToList();
        int minR = rows[0], minC = cols[0];
        int spanR = compress ? rows.Count - 1 : rows[^1] - minR;
        int spanC = compress ? cols.Count - 1 : cols[^1] - minC;
        foreach (var h in hits)
        {
            int r = compress ? rows.IndexOf(h.R) : h.R - minR;
            int c = compress ? cols.IndexOf(h.C) : h.C - minC;
            if (flipV) r = spanR - r;
            if (flipH) c = spanC - c;
            h.P.Row = r + dr;
            h.P.Col = c + dc;
        }
        return hits.Select(h => h.P).ToList();
    }

    SeatExtraZone? PodiumZone(string anchor)
        => (_seating.ExtraZones ?? new()).FirstOrDefault(z => z.Anchor == anchor && !string.IsNullOrWhiteSpace(z.Id));
    int PodiumCapacity(string anchor) => PodiumZone(anchor)?.Slots?.Count ?? 0;

    void Rebuild()
    {
        bool comp = _compress.IsChecked == true;
        int dc = ParseInt(_colOffset.Text), dr = ParseInt(_rowOffset.Text);
        bool flipV = _flipV.IsChecked == true, flipH = _flipH.IsChecked == true;
        var mapped = MapByGrid(_raw.Grid, comp, dc, dr, flipV, flipH);
        var zones = _raw.PodiumSides.Select(p => new SeatChartPlacement
        {
            StudentId = p.StudentId, RawText = p.RawText, Level = p.Level,
            Kind = "zone", Zone = flipH ? SwapZone(p.Zone) : p.Zone, Slot = p.Slot
        }).ToList();
        _all = mapped.Concat(zones).ToList();

        _mainValid.Clear(); _bandValid.Clear(); _zoneValid.Clear(); _bandPendingMark.Clear(); _outOfGrid.Clear(); _zoneOverflow.Clear();
        var bandProposals = new Dictionary<(int, int), SeatChartPlacement>();
        foreach (var p in _all)
        {
            p.NeedsMark = false;
            if (p.Kind == "zone")
            {
                if (p.Slot >= 1 && p.Slot <= PodiumCapacity(p.Zone)) _zoneValid.Add(p);
                else _zoneOverflow.Add(p);
                continue;
            }
            int gr = p.Row, gc = _seating.ExtraLeftCols + p.Col;
            if (SeatService.IsMainCell(_seating, gr, gc))
            {
                p.Kind = "main";
                _mainValid.Add(p);
                continue;
            }
            if (SeatService.IsBandCell(_seating, gr, gc))
            {
                p.Kind = "band";
                bandProposals[(gr, gc)] = p;
                if (SeatService.IsExtraMarked(_seating, gr, gc)) _bandValid.Add(p);
                else _bandPendingMark.Add(p);
                continue;
            }
            p.Kind = "out";
            _outOfGrid.Add(p);
        }
        bool autoMark = _autoMark.IsChecked == true;
        if (autoMark)
            foreach (var p in _bandPendingMark) p.NeedsMark = true;
        // 一人一座去重：主阵列 → 已标加座带 → 讲台侧 →（补标）待标加座带
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<SeatChartPlacement> Take(IEnumerable<SeatChartPlacement> src) => src.Where(p => seen.Add(p.StudentId)).ToList();
        _mainValid = Take(_mainValid);
        _bandValid = Take(_bandValid);
        _zoneValid = Take(_zoneValid);
        var autoBand = autoMark ? Take(_bandPendingMark) : new List<SeatChartPlacement>();
        _bandPendingMark = autoMark ? new List<SeatChartPlacement>() : _bandPendingMark.Where(p => !seen.Contains(p.StudentId)).ToList();
        _valid = _mainValid.Concat(_bandValid).Concat(autoBand).Concat(_zoneValid).ToList();

        int mainRows = SeatService.MainRows(_seating), mainCols = SeatService.MainCols(_seating);
        _preview.Children.Clear();
        _preview.ColumnDefinitions.Clear();
        _preview.RowDefinitions.Clear();
        _zonePreview.Children.Clear();
        _unmatched.Children.Clear();
        _previewHint.Text = "";

        if (_all.Count == 0)
        {
            _summary.Text = "请选择座位表文件（Excel / CSV，或含姓名的座位照片）。";
            _zonePreview.Visibility = Visibility.Collapsed;
            _apply.IsEnabled = false;
            return;
        }
        string s = $"识别 {_all.Count} 处姓名 · 命中在读名单 {_all.Select(p => p.StudentId).Distinct().Count()} 人"
                 + $" · 主阵列 {_mainValid.Count}"
                 + $" · 加座带 {_bandValid.Count + autoBand.Count}" + (autoBand.Count > 0 ? $"（自动补标 {autoBand.Count} 格）" : "")
                 + $" · 讲台侧 {_zoneValid.Count}";
        if (_bandPendingMark.Count > 0) s += $" · 待补标加座 {_bandPendingMark.Count}（勾选「自动补标所需加座格」可写入）";
        if (_zoneOverflow.Count > 0) s += $" · 讲台侧超出槽位 {_zoneOverflow.Count}";
        if (_outOfGrid.Count > 0) s += $" · 超出总网格 {_outOfGrid.Count}";
        s += $"（主阵列 {mainCols} 列 × {mainRows} 排，总网格 {_seating.Cols} × {_seating.Rows}）";
        s += flipV ? " · 已上下翻转" : "";
        s += flipH ? " · 已左右翻转" : "";
        _summary.Text = s;

        var notes = new List<string>();
        notes.AddRange(_bandPendingMark.Select(p => SeatRosterName(p.StudentId) + "（加座格未标）"));
        notes.AddRange(_zoneOverflow.Select(p => SeatRosterName(p.StudentId) + "（讲台侧槽位不足）"));
        notes.AddRange(_outOfGrid.Select(p => SeatRosterName(p.StudentId) + "（超出总网格）"));
        if (notes.Count > 0)
        {
            _unmatched.Children.Add(SeatUi.Lbl("未写入：" + string.Join("、", notes.Take(24)) + (notes.Count > 24 ? " …" : ""),
                10.5, false, SeatUi.Warn, wrap: TextWrapping.Wrap, margin: new Thickness(0, 3, 0, 0)));
        }
        _apply.IsEnabled = _valid.Count > 0;

        int totalCols = _seating.Cols, totalRows = _seating.Rows;
        int el = _seating.ExtraLeftCols;
        _previewHint.Text = $"预览：主阵列 {mainCols} 列 × {mainRows} 排（讲台在上，第 1 排在最上）"
            + ((totalCols != mainCols || totalRows != mainRows) ? $"；含加座带后总网格 {totalCols} 列 × {totalRows} 排" : "");
        RenderZonePreview(zones);

        _preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        for (int c = 0; c < totalCols; c++) _preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        _preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        for (int r = 0; r < totalRows; r++) _preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        for (int c = 0; c < totalCols; c++)
        {
            string lbl = c < el ? "左加" : c >= el + mainCols ? "右加" : (c - el + 1).ToString();
            var h = SeatUi.Lbl(lbl, 10, false, SeatUi.Muted, TextAlignment.Center);
            Grid.SetRow(h, 0); Grid.SetColumn(h, c + 1);
            _preview.Children.Add(h);
        }
        for (int r = 0; r < totalRows; r++)
        {
            string lbl = r >= mainRows ? "底加" : (r + 1).ToString();
            var h = SeatUi.Lbl(lbl, 10, false, SeatUi.Muted, TextAlignment.Center);
            Grid.SetRow(h, r + 1); Grid.SetColumn(h, 0);
            _preview.Children.Add(h);
        }
        var mainLookup = _valid.Where(p => p.Kind == "main")
            .GroupBy(p => (p.Row, el + p.Col)).ToDictionary(g => g.Key, g => g.First());
        for (int r = 0; r < totalRows; r++)
            for (int c = 0; c < totalCols; c++)
            {
                bool isMain = SeatService.IsMainCell(_seating, r, c);
                bool marked = SeatService.IsExtraMarked(_seating, r, c);
                SeatChartPlacement? p = null;
                bool isProp = false;
                if (isMain) mainLookup.TryGetValue((r, c), out p);
                else if (bandProposals.TryGetValue((r, c), out var bp)) { p = bp; isProp = true; }
                if (!isMain && !marked && !isProp)
                {
                    var blank = new Border
                    {
                        Margin = new Thickness(2), CornerRadius = new CornerRadius(7), Background = SeatUi.Paper,
                        BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1), Opacity = 0.4,
                        ToolTip = "加座带（未标加座）"
                    };
                    Grid.SetRow(blank, r + 1); Grid.SetColumn(blank, c + 1);
                    _preview.Children.Add(blank);
                    continue;
                }
                bool has = p != null;
                bool pendingMark = has && !isMain && isProp && !marked;
                bool willAutoMark = pendingMark && autoMark;
                Brush bg, edge;
                if (has)
                {
                    bool good = p!.Level == "high";
                    bg = good && (isMain || marked) ? SeatUi.SuccessSoft : SeatUi.WarnSoft;
                    edge = good && (isMain || marked) ? SeatUi.SuccessBorder : SeatUi.WarnBorder;
                }
                else { bg = SeatUi.Paper; edge = SeatUi.Line; }
                string? tip = isMain
                    ? (has ? p!.RawText : null)
                    : marked
                        ? (has ? "加座带（已标加座）：" + p!.RawText : "加座带（已标空位）")
                        : (has ? (willAutoMark ? "加座带（未标，将自动补标并写入）：" + p!.RawText : "加座带（未标，需勾选自动补标）") : null);
                var cell = new Border
                {
                    Margin = new Thickness(2), CornerRadius = new CornerRadius(7),
                    Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1),
                    Padding = new Thickness(4, 2, 4, 2), ToolTip = tip
                };
                var t = new TextBlock
                {
                    Text = has ? SeatRosterName(p!.StudentId) + (pendingMark && !willAutoMark ? "?" : "") : "",
                    FontSize = 12, FontWeight = has ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = has ? SeatUi.Ink : SeatUi.Hint,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                cell.Child = t;
                Grid.SetRow(cell, r + 1); Grid.SetColumn(cell, c + 1);
                _preview.Children.Add(cell);
            }
    }

    void RenderZonePreview(List<SeatChartPlacement> zones)
    {
        _zonePreview.Children.Clear();
        bool any = false;
        foreach (var (anchor, title) in new[] { ("podium-left", "讲台左侧加座"), ("podium-right", "讲台右侧加座") })
        {
            int cap = PodiumCapacity(anchor);
            var props = zones.Where(p => p.Zone == anchor).OrderBy(p => p.Slot).ToList();
            if (cap == 0 && props.Count == 0) continue;
            any = true;
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 4), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(SeatUi.Lbl(title + (cap > 0 ? $"（{Math.Min(props.Count, cap)}/{cap}）" : "（未开启）"), 11.5, true, SeatUi.Body, margin: new Thickness(0, 0, 6, 0)));
            int n = Math.Max(cap, props.Count);
            for (int i = 0; i < n; i++)
            {
                int slot = i + 1;
                var p = props.FirstOrDefault(x => x.Slot == slot);
                bool overflow = p != null && slot > cap;
                string txt = p != null ? $"{slot}·{SeatRosterName(p.StudentId)}" : $"{slot}·空位";
                var chip = new Border
                {
                    Background = overflow ? SeatUi.WarnSoft : p != null ? SeatUi.SuccessSoft : SeatUi.Paper,
                    BorderBrush = overflow ? SeatUi.WarnBorder : p != null ? SeatUi.SuccessBorder : SeatUi.Line,
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 3, 7, 3),
                    Margin = new Thickness(0, 0, 5, 0),
                    Child = new TextBlock { Text = txt, FontSize = 11, Foreground = p != null ? SeatUi.Ink : SeatUi.Hint }
                };
                sp.Children.Add(chip);
            }
            _zonePreview.Children.Add(sp);
        }
        _zonePreview.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    string SeatRosterName(string sid)
        => _viewRoster.Find(sid)?.Name ?? _roster.Find(sid)?.Name ?? sid;
}
