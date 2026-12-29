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
    /// <summary>解析已按布局算好落位坐标（R = 主阵列 / 加座带排行，C = 主阵列相对列）；不再走压缩与自动翻转。</summary>
    public bool PreMapped { get; set; }
    /// <summary>PreMapped 来自图片 OCR（提示文案与表格区分）。</summary>
    public bool PreMappedFromImage { get; set; }
}

/// <summary>
/// 三步向导：选源（Excel/CSV 座位表或图片） → 按单元格行列 / OCR 坐标聚类映射主阵列 → 预览后一键写入。
/// 只作候选落位与预览，真正写入由调用方先备份、且只覆盖主阵列、不动加座带与名单。
/// </summary>
internal sealed class SeatChartImportDialog : Window
{
    SeatRoster _roster;
    SeatingLayout _seating;
    readonly SeatRoster _initialRoster;
    readonly SeatingLayout _initialSeating;
    readonly bool _canConfigOcr;
    string _initialKey = "";
    string _initialName = "";
    string _targetKey = "";
    string _targetName = "";
    readonly List<SeatClassOption> _classOptions = new();
    readonly ComboBox _classCombo = new() { Width = 190, Height = 30, FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _targetNote = SeatUi.Lbl("", 11.5, false, SeatUi.Muted);
    bool _suppressClassEvents;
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
    /// <summary>图片 OCR 时用户在隐私告知里选了「不用，改对照落位」：本窗已关闭，调用方应带这张图片进入图片对照落位。</summary>
    internal string? CompareFallbackImage { get; private set; }
    /// <summary>C3：按位置识别时新建的座位表学生（调用方确认写入后才并入名单）。</summary>
    public List<SeatStudent> NewStudents => _newStudents;
    /// <summary>C3：是否把新建学生同步写回主花名册（默认勾选）。</summary>
    public bool WriteBackMainRoster => _writeBackMain;
    /// <summary>导入目标班级（归一班级键，如「七年级1班」）；默认当前座位表班级。</summary>
    public string TargetClassKey => _targetKey;
    public string TargetClassName => _targetName;
    public bool TargetIsOtherClass => !string.Equals(_targetKey, _initialKey, StringComparison.Ordinal);

    public SeatChartImportDialog(Window? owner, SeatRoster roster, SeatingLayout seating, bool canConfigOcr)
    {
        _roster = roster;
        _viewRoster = roster;
        _seating = seating;
        _initialRoster = roster;
        _initialSeating = seating;
        _initialKey = SeatStore.NormClassKey(string.IsNullOrWhiteSpace(roster.ClassKey) ? roster.ClassName : roster.ClassKey);
        _initialName = string.IsNullOrWhiteSpace(roster.ClassName) ? _initialKey : roster.ClassName.Trim();
        _targetKey = _initialKey;
        _targetName = _initialName;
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
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 6)));
        var targetRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        targetRow.Children.Add(SeatUi.Lbl("目标班级", 12, true, SeatUi.Body, margin: new Thickness(0, 0, 8, 0)));
        _classCombo.SelectionChanged += (_, _) => OnClassComboChanged();
        _classCombo.ToolTip = "这份座位表是哪个班的：按该班名单核对姓名并写入该班座位表；每个班的数据独立保存";
        targetRow.Children.Add(_classCombo);
        _targetNote.VerticalAlignment = VerticalAlignment.Center;
        _targetNote.Margin = new Thickness(10, 0, 0, 0);
        targetRow.Children.Add(_targetNote);
        title.Children.Add(targetRow);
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
        ReloadClassOptions();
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

    // =====================================================================
    // 目标班级：导入别班座位表时先选班（核对名单 / 映射布局 / 写入都按目标班）
    // =====================================================================

    void ReloadClassOptions()
    {
        _suppressClassEvents = true;
        try
        {
            _classOptions.Clear();
            var all = SeatClassCatalog.Options(_initialKey, _initialName, _targetKey);
            bool onlyCurrent = !SeatClassCatalog.SwitchAllowed || _initialKey.Length == 0;
            if (onlyCurrent)
                all = all.Where(o => _initialKey.Length > 0 && string.Equals(o.Key, _initialKey, StringComparison.Ordinal)).ToList();
            _classOptions.AddRange(all);
            _classCombo.Items.Clear();
            int sel = 0;
            for (int i = 0; i < _classOptions.Count; i++)
            {
                var o = _classOptions[i];
                string label = string.Equals(o.Key, _initialKey, StringComparison.Ordinal) ? o.Name + "（当前）" : o.Name;
                _classCombo.Items.Add(label);
                if (string.Equals(o.Key, _targetKey, StringComparison.Ordinal)) sel = i;
            }
            if (_classOptions.Count > 0) _classCombo.SelectedIndex = sel;
            else
            {
                _classCombo.Items.Add("（当前未选班级）");
                _classCombo.SelectedIndex = 0;
            }
            _classCombo.IsEnabled = SeatClassCatalog.SwitchAllowed && _classOptions.Count > 1;
        }
        finally { _suppressClassEvents = false; }
        UpdateTargetNote();
    }

    void OnClassComboChanged()
    {
        if (_suppressClassEvents) return;
        int i = _classCombo.SelectedIndex;
        if (i < 0 || i >= _classOptions.Count) return;
        var opt = _classOptions[i];
        if (string.Equals(opt.Key, _targetKey, StringComparison.Ordinal)) return;
        ApplyTargetClass(opt);
    }

    void ApplyTargetClass(SeatClassOption opt)
    {
        _targetKey = opt.Key;
        _targetName = opt.Name;
        bool isCurrent = string.Equals(_targetKey, _initialKey, StringComparison.Ordinal);
        _roster = isCurrent ? _initialRoster : SeatStore.LoadRosterOrDefault(_targetKey, _targetName);
        _seating = isCurrent ? _initialSeating : SeatStore.LoadSeatingOrDefault(_targetKey);
        _filePath = null;
        UpdateTargetNote();
        ShowEmpty(isCurrent
            ? "请选择座位表文件（Excel / CSV，或含姓名的座位照片）。"
            : $"目标班级「{_targetName}」：请选择该班的座位表文件（Excel / CSV，或含姓名的座位照片）。");
    }

    void UpdateTargetNote()
    {
        bool isCurrent = string.Equals(_targetKey, _initialKey, StringComparison.Ordinal);
        if (isCurrent)
        {
            _targetNote.Text = _targetName.Length > 0 ? $"写入当前座位表班级「{_targetName}」" : "写入当前座位表";
            _targetNote.Foreground = SeatUi.Muted;
        }
        else if (!SeatClassCatalog.SwitchAllowed)
        {
            _targetNote.Text = "本机锁定班级，不能切换到其他班";
            _targetNote.Foreground = SeatUi.Warn;
        }
        else if (SeatStore.HasClassData(_targetKey))
        {
            _targetNote.Text = $"将切换到「{_targetName}」并写入该班座位表（原班数据保留）";
            _targetNote.Foreground = SeatUi.Warn;
        }
        else
        {
            _targetNote.Text = $"将新建「{_targetName}」空座位表并写入（原班数据保留）";
            _targetNote.Foreground = SeatUi.Warn;
        }
    }

    internal string DiagTargetNote => _targetNote.Text;
    internal int DiagTargetRosterCount => _roster.Students.Count;
    internal string DiagTargetRosterClassKey => _roster.ClassKey;
    internal bool DiagTargetComboEnabled => _classCombo.IsEnabled;
    internal int DiagTargetOptionCount => _classOptions.Count;

    /// <summary>诊断：选择导入目标班级（与下拉框同一套上下文切换，不落盘）。</summary>
    internal void DiagSetTargetClass(string clsKey)
    {
        string key = SeatStore.NormClassKey(clsKey);
        var opt = _classOptions.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal));
        if (opt == null)
        {
            opt = new SeatClassOption { Key = key, Name = SeatClassCatalog.DisplayNameFor(key, clsKey), HasData = SeatStore.HasClassData(key) };
            _classOptions.Add(opt);
            _classCombo.Items.Add(opt.Name);
        }
        if (string.Equals(opt.Key, _targetKey, StringComparison.Ordinal)) return;
        _suppressClassEvents = true;
        try { _classCombo.SelectedIndex = _classOptions.IndexOf(opt); }
        finally { _suppressClassEvents = false; }
        ApplyTargetClass(opt);
    }

    internal void DiagLoadCsv(string path)
    {
        _filePath = path;
        LoadHits(ParseTableRaw(path, _roster));
    }

    /// <summary>诊断：按当前布局加载 Excel / CSV 座位表（与真实"按表格位置排座"同一套表格解析，不弹校对窗）。</summary>
    internal void DiagLoadTable(string path)
    {
        _filePath = path;
        LoadHits(ParseTableRaw(path, _roster, _seating));
    }

    /// <summary>
    /// 诊断：用给定 OCR 候选直接走「图片位置排座」的映射 → 落位预览（不联网、不弹校对窗；
    /// 与 LoadFileWithReview 图片分支同一套 SeatChartOcrMapper.Map + raw 构造）。
    /// </summary>
    internal void DiagLoadOcr(IReadOnlyList<SeatOcrCandidate> detected)
    {
        var hits = SeatChartOcrMapper.Map(detected, _seating);
        if (hits.Count == 0)
        {
            ShowEmpty("图片里没有识别到像姓名的文本（请确认是清晰座位表照片，或改用 Excel / CSV）。");
            return;
        }
        var raw = new SeatChartRaw { PreMapped = true, PreMappedFromImage = true };
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in hits)
        {
            var m = SeatImporter.MatchStudent(h.RawText, _roster.ActiveStudents);
            if (m.Student == null || m.Level == "none" || !usedIds.Add(m.Student.StudentId)) continue;
            var p = new SeatChartPlacement { StudentId = m.Student.StudentId, RawText = h.RawText, Level = m.Level };
            if (h.IsZone)
            {
                p.Kind = "zone"; p.Zone = h.Zone; p.Slot = h.Slot;
                raw.PodiumSides.Add(p);
            }
            else
            {
                p.Kind = "main"; p.Row = h.R; p.Col = h.C;
                raw.Grid.Add((h.R, h.C, p));
            }
        }
        if (raw.Grid.Count == 0 && raw.PodiumSides.Count == 0)
        {
            ShowEmpty("识别到的姓名都没有命中在读名单。");
            return;
        }
        LoadHits(raw);
    }

    /// <summary>在图片 OCR 隐私告知里选「不用，改对照落位」：记下待对照的图片并关闭本窗（调用方带图进入对照落位）。</summary>
    void DeclineToCompare(string path)
    {
        CompareFallbackImage = path;
        try
        {
            if (IsLoaded) DialogResult = false;
            else Close();
        }
        catch { try { Close(); } catch { } }
    }

    /// <summary>诊断：模拟图片 OCR 隐私告知里点「不用，改对照落位」（与真实分支同一套状态变化）。</summary>
    internal void DiagDeclineToCompare(string path) => DeclineToCompare(path);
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
    /// <summary>诊断：模拟点「写入座位（自动备份）」的确认结果（不走模态 ShowDialog）。</summary>
    internal bool DiagAcceptResult()
    {
        if (_valid == null || _valid.Count == 0) return false;
        Result = _valid;
        return true;
    }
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
        _compress.IsEnabled = _flipV.IsEnabled = true;
        _flipH.IsEnabled = true;
        _autoNote.Text = "";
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
                if (CompareFallbackImage != null) return;     // 已选择「不用，改对照落位」：本窗已关闭，交给调用方
                if (hits.Count == 0)
                {
                    ShowEmpty(ierr.Length > 0 ? ierr : "图片里没有识别到可用的姓名（可改用 Excel / CSV 座位表）。");
                    return;
                }
            }
            else
            {
                hits = SeatChartTableReader.ReadHits(path, _seating);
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

            var raw = new SeatChartRaw { PreMapped = true, PreMappedFromImage = image };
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

    /// <summary>
    /// 图片：OCR 识别出像姓名的文本行（不先按名单过滤），映射交给 <see cref="SeatChartOcrMapper"/>：
    /// 文本框中心 + 框高定容差、倾斜纠偏、补空列 / 空排、对齐主阵列 / 加座带 / 讲台侧加座。
    /// </summary>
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
        if (!SeatExchangeDialogs.AskOcrConsent(this)) { error = "未同意云端识别隐私告知，已取消。"; DeclineToCompare(path); return new(); }
        var provider = new TencentSeatOcrProvider();
        var detected = Task.Run(() => provider.RecognizeAsync(path, cfg.SecretId, cfg.SecretKey, cfg.Region)).GetAwaiter().GetResult();
        var hits = SeatChartOcrMapper.Map(detected, _seating);
        if (hits.Count == 0)
        {
            error = "图片里没有识别到像姓名的文本（请确认是清晰座位表照片，或改用 Excel / CSV）。";
            return new();
        }
        return hits;
    }

    /// <summary>读入原始命中后：自动判断讲台方向，再按当前选项重算映射与预览。</summary>
    void LoadHits(SeatChartRaw raw)
    {
        _raw = raw;
        _autoNote.Text = "";
        bool autoV = false;
        if (!raw.PreMapped && raw.Grid.Count > 0)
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
        // 表格 / 图片（PreMapped）：已按讲台方向与布局对齐，压缩 / 翻转开关不再适用，禁用避免误操作
        _compress.IsEnabled = _flipV.IsEnabled = _flipH.IsEnabled = !raw.PreMapped;
        if (raw.PreMapped) _autoNote.Text = raw.PreMappedFromImage
            ? "已按图片内讲台位置与当前座位布局自动对齐排 / 列"
            : "已按表格内讲台方向与当前座位布局自动对齐排 / 列";
        Rebuild();
    }

    /// <summary>
    /// Excel / CSV：按单元格读出姓名并匹配在读名单（姓名清洗见 SeatChartRosterBootstrap.ExtractName）。
    /// seating 非空时由 SeatChartTableReader 按讲台方向与布局直接算好落位坐标（PreMapped：R = 主阵列 / 加座带排行，C = 主阵列相对列），
    /// 不再走空白行压缩与自动翻转；seating 为空时保留原始行列（供 CSV 诊断 / 老路径压缩翻转）。
    /// </summary>
    internal static SeatChartRaw ParseTableRaw(string path, SeatRoster roster, SeatingLayout? seating = null)
    {
        var raw = new SeatChartRaw { PreMapped = seating != null };
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in SeatChartTableReader.ReadHits(path, seating))
        {
            var m = SeatImporter.MatchStudent(h.RawText, roster.ActiveStudents);
            if (m.Student == null || m.Level == "none" || !usedIds.Add(m.Student.StudentId)) continue;
            var p = new SeatChartPlacement { StudentId = m.Student.StudentId, RawText = h.RawText, Level = m.Level };
            if (h.IsZone)
            {
                p.Kind = "zone"; p.Zone = h.Zone; p.Slot = h.Slot;
                raw.PodiumSides.Add(p);
            }
            else
            {
                p.Kind = "main"; p.Row = h.R; p.Col = h.C;
                raw.Grid.Add((h.R, h.C, p));
            }
        }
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

    static int ParseInt(string s) => int.TryParse(s, out int v) ? v : 0;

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
        List<SeatChartPlacement> mapped;
        if (_raw.PreMapped)
        {
            // 表格解析已给出最终落位坐标：不做空白压缩 / 偏移 / 翻转
            if (flipH) flipH = false;
            if (flipV) flipV = false;
            foreach (var h in _raw.Grid) { h.P.Row = h.R; h.P.Col = h.C; }
            mapped = _raw.Grid.Select(h => h.P).ToList();
        }
        else mapped = MapByGrid(_raw.Grid, comp, dc, dr, flipV, flipH);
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
        s += _raw.PreMapped ? (_raw.PreMappedFromImage ? " · 已按图片讲台位置自动对齐" : " · 已按表格讲台方向自动对齐") : "";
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
