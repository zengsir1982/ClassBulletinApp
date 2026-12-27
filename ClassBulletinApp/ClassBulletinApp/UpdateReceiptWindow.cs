using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Wpf = System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 发布机看「各教室机更新课表回执」的面板。
///
/// <para>不复用 <see cref="BoardSyncWindow"/> 的六态台账：那套是「一条内容有没有被谁确认」，
/// 这里是「一台机器停在哪个包」，混在一起会把人绕晕。</para>
///
/// <para>只读远端 status/ 目录；设备别名存在发布机本地（不随包下发）。</para>
/// </summary>
public class UpdateReceiptWindow : Window
{
    readonly IFeedSource? _src;
    string _currentSha;
    readonly int _intervalMinutes;
    readonly Wpf.ListBox _list = new();
    readonly Wpf.StackPanel _detail = new();
    readonly Wpf.TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    readonly Wpf.TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    // ★ 详情每次重建：不能把同一对控件反复 Add 到新的 StackPanel（WPF 会报「已是别的元素的逻辑子元素」）
    Wpf.TextBox _aliasBox = new();
    Wpf.Button _aliasSave = new();

    List<UpdateReceiptService.DeviceStatus> _devices = new();
    List<UpdateReceiptService.DeviceStatus> _visible = new();
    Wpf.CheckBox _showArchived = new();

    /// <summary>
    /// r263：认班变更回执（status/c-*.json）。只有真的改过班的机器才有，
    /// 一般 0~十几份，所以单独一遍读取不会把打开这个窗口变慢。
    /// </summary>
    List<ClassKeyReceiptService.DeviceEntry> _ckList = new();
    Dictionary<string, ClassKeyReceiptService.DeviceEntry> _ckByActor = new();
    bool _ckReachable = true;
    int _ckBad;

    static readonly Color Ink = Color.FromRgb(0x23, 0x3A, 0x52);
    static readonly Color Muted = Color.FromRgb(0x77, 0x88, 0x9A);
    static readonly Color Green = Color.FromRgb(0x1F, 0x7A, 0x45);
    static readonly Color Amber = Color.FromRgb(0xB0, 0x76, 0x20);
    static readonly Color Red = Color.FromRgb(0xC0, 0x39, 0x2B);
    static readonly Color Blue = Color.FromRgb(0x1F, 0x55, 0xA8);

    /// <summary>诊断用计数与判定序列（只读）。</summary>
    public int DiagRowCount => _list.Items.Count;
    public string DiagStates => string.Join(",", _devices.Select(d => d.Code));
    public string DiagNames => string.Join(",", _devices.Select(d => d.Name));
    public string DiagSummaryText => _summary.Text;
    public string DiagDetailText => _detailText;

    /// <summary>诊断用：认班回执的台数与第一行摘要。</summary>
    public int DiagClassKeyCount => _ckList.Count;
    public string DiagClassKeyText => string.Join(" | ", _ckList.Select(e => e.Name + "：" + e.OneLine()));
    string _detailText = "";

    /// <summary>
    /// ★ r153：构造只搭壳，<b>不碰数据源</b>。以前这里同步读 manifest + 扫 status/，
    /// 共享盘不可达时点开这个窗口要等几十秒（任务管理器里的"未响应"）。
    /// 现在先显示「正在读取…」，窗口起来后再后台读。
    /// </summary>
    public UpdateReceiptWindow(IFeedSource? feed = null, string? currentSha = null, int? intervalMinutes = null)
    {
        var st = Store.LoadSettings();
        _src = feed ?? FeedSourceFactory.Create(st);
        _currentSha = currentSha ?? "";
        _intervalMinutes = intervalMinutes ?? st.UpdateIntervalMinutes;

        Title = "📡 更新回执 · 各教室机课表更新状态";
        Width = 1040;
        Height = 700;
        MinWidth = 860;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF4, 0xF9));

        BuildUi();
        if (_src == null) ShowEmptyState();
        else
        {
            _summary.Text = "正在读取设备回执…";
            _status.Text = "正在读取数据源里的 status/ 目录；共享盘 / FTP 不可达时这一步可能要等十几秒，窗口不会卡死。";
            Loaded += (_, _) => RefreshAsync();
        }
        GlassChrome.Prepare(this);
    }

    void ShowEmptyState()
    {
        _devices = new List<UpdateReceiptService.DeviceStatus>();
        _visible = new List<UpdateReceiptService.DeviceStatus>();
        _ckList = new List<ClassKeyReceiptService.DeviceEntry>();
        _ckByActor = new Dictionary<string, ClassKeyReceiptService.DeviceEntry>();
        _list.Items.Clear();
        _summary.Text = "未配置更新数据源 —— 没有可读取的回执。";
        _status.Text = "回执不进数据包、不改代次；每台教室机在更新数据源根目录的 status/ 下写自己那份。";
        _detail.Children.Clear();
        _detailText = "";
    }

    public void Refresh() => RefreshAsync();

    bool _busy;

    /// <summary>后台读一次；按钮「立即刷新」与窗口首次显示都走这里。界面全程可点。</summary>
    public async void RefreshAsync()
    {
        if (_src == null) { ShowEmptyState(); return; }
        if (_busy) return;
        _busy = true;

        var src = _src;
        string seed = _currentSha;
        int interval = _intervalMinutes;
        _summary.Text = "正在读取设备回执…";
        _status.Text = "正在读取数据源里的 status/ 目录；共享盘 / FTP 不可达时可能要等十几秒，窗口不会卡死。";

        try
        {
            var (sha, sum, devs, ck) = await Task.Run(() =>
            {
                string s = seed;
                if (string.IsNullOrWhiteSpace(s))
                    s = SchedulePackage.ParseManifest(src.ReadManifest())?.DataSha256 ?? "";
                var r = UpdateReceiptService.Collect(src, s, interval);
                var c = ClassKeyReceiptService.Collect(src);   // r263：只读 c-* 那几份
                return (s, r.Summary, r.Devices, c);
            });
            _currentSha = sha;
            Render(sum, devs, ck);
        }
        catch (Exception ex)
        {
            _devices = new List<UpdateReceiptService.DeviceStatus>();
            _visible = new List<UpdateReceiptService.DeviceStatus>();
            _ckList = new List<ClassKeyReceiptService.DeviceEntry>();
            _ckByActor = new Dictionary<string, ClassKeyReceiptService.DeviceEntry>();
            _list.Items.Clear();
            _summary.Text = "读取回执失败 —— 现在拿不到各机状态。";
            _status.Text = "读取失败：" + UpdateReceiptService.SafeReason(ex.Message);
            _detail.Children.Clear();
            _detailText = "";
        }
        finally { _busy = false; }
    }

    /// <summary>
    /// 同步读一次。<b>只给诊断 / 截图用</b>（那里的"数据源"是本机临时目录，不会阻塞）。
    /// 正常界面路径一律走 <see cref="RefreshAsync"/>。
    /// </summary>
    public void RefreshSync()
    {
        if (_src == null) { ShowEmptyState(); return; }
        try
        {
            if (string.IsNullOrWhiteSpace(_currentSha))
                _currentSha = SchedulePackage.ParseManifest(_src.ReadManifest())?.DataSha256 ?? "";
            var result = UpdateReceiptService.Collect(_src, _currentSha, _intervalMinutes);
            var ck = ClassKeyReceiptService.Collect(_src);
            Render(result.Summary, result.Devices, ck);
        }
        catch (Exception ex)
        {
            _devices = new List<UpdateReceiptService.DeviceStatus>();
            _visible = new List<UpdateReceiptService.DeviceStatus>();
            _ckList = new List<ClassKeyReceiptService.DeviceEntry>();
            _ckByActor = new Dictionary<string, ClassKeyReceiptService.DeviceEntry>();
            _list.Items.Clear();
            _summary.Text = "读取回执失败 —— 现在拿不到各机状态。";
            _status.Text = "读取失败：" + UpdateReceiptService.SafeReason(ex.Message);
            _detail.Children.Clear();
            _detailText = "";
        }
    }

    void Render(UpdateReceiptService.Summary sum, List<UpdateReceiptService.DeviceStatus> devs,
                (List<ClassKeyReceiptService.DeviceEntry> Items, bool Reachable, int Bad) ck)
    {
        _devices = devs;
        _ckList = ck.Items ?? new List<ClassKeyReceiptService.DeviceEntry>();
        _ckReachable = ck.Reachable;
        _ckBad = ck.Bad;
        _ckByActor = new Dictionary<string, ClassKeyReceiptService.DeviceEntry>(StringComparer.Ordinal);
        foreach (var e in _ckList) _ckByActor[e.ActorId] = e;

        // 默认隐藏已归档机；勾「显示已归档」才显示
        string keepActor = (_list.SelectedIndex >= 0 && _list.SelectedIndex < _visible.Count)
            ? _visible[_list.SelectedIndex].ActorId : "";
        _visible = devs.Where(d => _showArchived.IsChecked == true || !d.Archived).ToList();
        _list.Items.Clear();
        foreach (var d in _visible) _list.Items.Add(BuildRow(d));

        if (!sum.Reachable)
        {
            // 「连不上」不是「一台都没上报」：色也不该是正常色
            _summary.Text = "读不到数据源的 status/ 目录 —— 现在不知道各机状态。";
            _status.Text = $"数据源：{_src!.Describe}　｜　连不上（网络 / 共享名 / 权限 / FTP 设置）。"
                + "注意：这既不代表「都已更新」，也不代表「都没更新」，是「不知道」。";
        }
        else
        {
            _summary.Text = $"共 {sum.Total} 台　✅ 最新 {sum.Latest}　⏳ 版本落后 {sum.Behind}　" +
                            $"⚠ 失败/异常 {sum.Failed}　💤 失联 {sum.Stale}"
                            + (sum.Archived > 0 ? $"　🗄 已归档 {sum.Archived} 台（不计入分母）" : "")
                            + $"　🏫 已上线班级 {sum.OnlineClasses} / {sum.KnownClasses}"
                            + (_ckList.Count > 0 ? $"　🔄 改过班 {_ckList.Count} 台" : "");
            _status.Text = $"数据源：{_src!.Describe}　当前包摘要：{(string.IsNullOrWhiteSpace(_currentSha) ? "未发布基线" : _currentSha[..Math.Min(12, _currentSha.Length)] + "…")}" +
                           "　｜　「最新」是回执里的包摘要和当前包一致；「失联」只代表超过两个检查周期没上报，不等于没更新。";

            // r263：认班回执与更新回执是两份文件，可能出现「改了班但没有更新回执」的机器
            int ckOnly = _ckList.Count(e => devs.All(d => !string.Equals(d.ActorId, e.ActorId, StringComparison.Ordinal)));
            if (ckOnly > 0)
                _status.Text += $"　｜　另有 {ckOnly} 台只有改班回执、没有更新回执（没开自动检查更新，或更新回执被删）。";
            if (_ckBad > 0)
                _status.Text += $"　｜　{_ckBad} 份认班回执无法解析，已忽略。";
            if (_ckBad == 0 && !_ckReachable)
                _status.Text += "　｜　认班回执目录这次没读到。";
        }

        if (_diagPinActor.Length == 0 || !SelectActorNow(_diagPinActor))
        {
            if (keepActor.Length > 0 && SelectActorNow(keepActor)) { }
            else if (_list.Items.Count > 0) _list.SelectedIndex = 0;
            else { _detail.Children.Clear(); _detailText = ""; }
        }
    }

    void BuildUi()
    {
        var root = new Wpf.Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new Wpf.RowDefinition { Height = GridLength.Auto });   // 0 顶栏
        root.RowDefinitions.Add(new Wpf.RowDefinition { Height = GridLength.Auto });   // 1 汇总
        root.RowDefinitions.Add(new Wpf.RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2 主体
        root.RowDefinitions.Add(new Wpf.RowDefinition { Height = GridLength.Auto });   // 3 状态栏
        Content = root;

        // ---- 顶栏 ----
        var head = new Wpf.StackPanel { Orientation = Wpf.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new Wpf.TextBlock
        {
            Text = "更新回执", FontSize = 20, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Ink), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0)
        });
        var btnRefresh = new Wpf.Button
        {
            Content = "↻ 立即刷新", Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 10, 0), ToolTip = "重新读取数据源根目录下 status/ 里的回执"
        };
        btnRefresh.Click += (_, _) => Refresh();
        head.Children.Add(btnRefresh);
        _showArchived.Content = "显示已归档";
        _showArchived.VerticalAlignment = VerticalAlignment.Center;
        _showArchived.Margin = new Thickness(0, 0, 12, 0);
        _showArchived.ToolTip = "已归档机默认隐藏且不计入「共 X 台 / 已上线班级」分母；有新回执会自动复活";
        _showArchived.Checked += (_, _) => ApplyFilter();
        _showArchived.Unchecked += (_, _) => ApplyFilter();
        head.Children.Add(_showArchived);
        var btnClose = new Wpf.Button
        {
            Content = "关闭", Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        btnClose.Click += (_, _) => Close();
        head.Children.Add(btnClose);
        Wpf.Grid.SetRow(head, 0);
        root.Children.Add(head);

        // ---- 汇总条 ----
        var sumBorder = new Wpf.Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF4, 0xFD)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD6, 0xE4, 0xF7)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 10),
            Child = _summary
        };
        _summary.FontSize = 13;
        _summary.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x55, 0x88));
        Wpf.Grid.SetRow(sumBorder, 1);
        root.Children.Add(sumBorder);

        // ---- 主体：左设备列表 / 右详情 ----
        var body = new Wpf.Grid { Margin = new Thickness(0, 0, 0, 8) };
        body.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(430) });
        body.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(12) });
        body.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new Wpf.RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _list.Background = Brushes.Transparent;
        _list.BorderThickness = new Thickness(0);
        // ★ 行内容必须撑满列表宽度：默认 HorizontalContentAlignment=Left 时
        //   StackPanel 拿到的是无限宽 —— TextWrapping 形同虚设，长句会被右边界直接切掉。
        _list.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
        _list.SelectionChanged += (_, _) => ShowDetail();
        Wpf.Grid.SetColumn(_list, 0);
        body.Children.Add(_list);

        var detailBorder = new Wpf.Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE7, 0xF0)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8)
        };
        var scroll = new Wpf.ScrollViewer { VerticalScrollBarVisibility = Wpf.ScrollBarVisibility.Auto };
        _detail.Margin = new Thickness(16);
        scroll.Content = _detail;
        detailBorder.Child = scroll;
        Wpf.Grid.SetColumn(detailBorder, 2);
        body.Children.Add(detailBorder);
        Wpf.Grid.SetRow(body, 2);
        root.Children.Add(body);

        // ---- 状态栏 ----
        _status.FontSize = 12;
        _status.Foreground = new SolidColorBrush(Muted);
        Wpf.Grid.SetRow(_status, 3);
        root.Children.Add(_status);
    }

    Wpf.Border BuildRow(UpdateReceiptService.DeviceStatus d)
    {
        Color tone = d.Code switch
        {
            "latest" => Green,
            "behind" => Amber,
            "stale" => Muted,
            _ => Red
        };

        // ★ 显式限宽：ListBoxItem 默认 Left 对齐时，行面板量到的是「无限宽」，
        //   TextWrapping 不生效、长句被右边界切掉；左栏宽度固定 430，这里给个安全上限。
        var sp = new Wpf.StackPanel { Margin = new Thickness(2, 4, 2, 4), MaxWidth = 384 };
        var line1 = new Wpf.Grid();
        line1.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line1.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = GridLength.Auto });
        line1.Children.Add(new Wpf.TextBlock
        {
            Text = d.Name, FontSize = 14, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Ink), TextTrimming = TextTrimming.CharacterEllipsis
        });
        var badge = new Wpf.Border
        {
            Background = new SolidColorBrush(tone), CornerRadius = new CornerRadius(9),
            Padding = new Thickness(9, 2, 9, 2), VerticalAlignment = VerticalAlignment.Center
        };
        badge.Child = new Wpf.TextBlock { Text = d.Archived ? "已归档" : d.Label, FontSize = 11.5, Foreground = Brushes.White };
        if (d.Archived) badge.Background = new SolidColorBrush(Muted);
        Wpf.Grid.SetColumn(badge, 1);
        line1.Children.Add(badge);
        sp.Children.Add(line1);

        sp.Children.Add(new Wpf.TextBlock
        {
            Text = d.Detail, FontSize = 12, Foreground = new SolidColorBrush(Muted),
            Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap
        });
        sp.Children.Add(new Wpf.TextBlock
        {
            Text = "绑定班级：" + (d.ClassName.Length > 0 ? d.ClassName : "（未上报班级）"),
            FontSize = 12, Foreground = new SolidColorBrush(d.ClassName.Length > 0 ? Blue : Muted),
            Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(d.Reason))
            sp.Children.Add(new Wpf.TextBlock
            {
                Text = "⚠ " + d.Reason, FontSize = 12, Foreground = new SolidColorBrush(Red),
                Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap
            });

        // r263：这台机被人改过班 —— 与其埋在详情里，不如在列表上就直接标出来
        if (_ckByActor.TryGetValue(d.ActorId, out var ckEntry))
            sp.Children.Add(new Wpf.TextBlock
            {
                Text = (ckEntry.Recent ? "🔄 刚改过本班：" : "🔄 改过本班：") + ckEntry.OneLine(),
                FontSize = 12, Foreground = new SolidColorBrush(ckEntry.Recent ? Amber : Blue),
                Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap
            });

        return new Wpf.Border
        {
            Child = sp, Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE7, 0xF0)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6)
        };
    }

    void ShowDetail()
    {
        _detail.Children.Clear();
        if (_list.SelectedItem is not Wpf.Border selectedRow || _list.SelectedIndex < 0 ||
            _list.SelectedIndex >= _visible.Count)
        {
            _detailText = "";
            return;
        }
        var d = _visible[_list.SelectedIndex];
        var r = d.Receipt;

        _detail.Children.Add(new Wpf.TextBlock
        {
            Text = "设备详情", FontSize = 17, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Ink), Margin = new Thickness(0, 0, 0, 12)
        });

        // 别名编辑（只存在发布机本地，不随包下发）
        var aliasRow = new Wpf.StackPanel { Orientation = Wpf.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        aliasRow.Children.Add(new Wpf.TextBlock
        {
            Text = "教室别名", FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0), Foreground = new SolidColorBrush(Ink)
        });
        _aliasBox = new Wpf.TextBox
        {
            Text = d.Alias ?? "", FontSize = 13, Height = 28, Width = 190,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _aliasSave = new Wpf.Button
        {
            Content = "保存别名", Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        _aliasSave.Click += (_, _) => SaveAliasNow();
        aliasRow.Children.Add(_aliasBox);
        aliasRow.Children.Add(_aliasSave);
        _detail.Children.Add(aliasRow);

        var fields = new List<(string, string)>
        {
            ("当前判定", d.Label + " —— " + d.Detail),
            ("设备 Id", d.ActorId),
            ("机器名", r?.DeviceName ?? "（未上报）"),
            ("绑定班级", d.ClassName.Length > 0
                ? d.ClassName + (d.ClassKey.Length > 0 && d.ClassKey != d.ClassName ? "（" + d.ClassKey + "）" : "")
                : "（未上报班级）"),
        };
        if (r != null)
        {
            fields.AddRange(new[]
            {
                ("回执序号", "Seq " + r.Seq + "　·　" + r.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss")),
                ("目标包", (r.TargetBuiltAt == default ? "未知" : r.TargetBuiltAt.ToString("yyyy-MM-dd HH:mm"))
                           + "　代次 " + r.TargetRev + "　" + (string.IsNullOrWhiteSpace(r.TargetBuiltBy) ? "未标注来源" : r.TargetBuiltBy)),
                ("目标摘要", string.IsNullOrWhiteSpace(r.TargetSha) ? "（空）" : r.TargetSha),
                ("结果", r.State + (r.PackageDone ? " · 整包已应用" : " · 本轮未换包")
                         + (r.SettingsDone ? " · 设置已下发" : "")
                         + (r.RevResetDone ? " · 代次已重置" : "")),
                ("本机摘要", string.IsNullOrWhiteSpace(r.AppliedSha) ? "（空）" : r.AppliedSha),
                ("读写数", $"班级 {r.ClassCount}　调代 +{r.OverrideAdded}/~{r.OverrideRemoved}　" +
                           $"通知 {r.NoticeAdded}　用户 {r.UserCount}　停用手工调课 {r.ManualSuspended}"),
                ("代次读数", $"设置 {r.AppliedSettingsRev}　日历 {r.AppliedCalendarRev}　推送凭据 {r.LastSettingsPushId}"),
                ("程序版本", r.AppVersion),
            });
            if (!string.IsNullOrWhiteSpace(r.ReasonCode) || !string.IsNullOrWhiteSpace(r.ReasonText))
                fields.Add(("原因", r.ReasonCode + "　" + r.ReasonText));
        }

        var tbl = new Wpf.Grid { Margin = new Thickness(0, 0, 0, 8) };
        tbl.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(84) });
        tbl.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int row = 0;
        foreach (var (k, v) in fields)
        {
            tbl.RowDefinitions.Add(new Wpf.RowDefinition { Height = GridLength.Auto });
            var key = new Wpf.TextBlock
            {
                Text = k, FontSize = 12.5, Foreground = new SolidColorBrush(Muted),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, 7)
            };
            var val = new Wpf.TextBlock
            {
                Text = v, FontSize = 12.5, Foreground = new SolidColorBrush(Ink),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7)
            };
            Wpf.Grid.SetRow(key, row); Wpf.Grid.SetColumn(key, 0);
            Wpf.Grid.SetRow(val, row); Wpf.Grid.SetColumn(val, 1);
            tbl.Children.Add(key); tbl.Children.Add(val);
            row++;
        }
        _detail.Children.Add(tbl);

        _detailText = string.Join("\n", fields.Select(f => f.Item1 + "=" + f.Item2));

        AppendArchiveSection(d);

        // r263：认班变更历史（只有改过班的机器才有）
        if (_ckByActor.TryGetValue(d.ActorId, out var ck)) AppendClassKeySection(ck);
    }

    /// <summary>
    /// 失联教室机归档 / 取消归档：仅管理员可操作、二次确认并留痕；不删除远端回执文件。
    /// 归档机从统计分母排除，一有新回执即自动复活。
    /// </summary>
    void AppendArchiveSection(UpdateReceiptService.DeviceStatus d)
    {
        _detail.Children.Add(new Wpf.TextBlock
        {
            Text = "失联归档（仅隐藏，不删回执文件）", FontSize = 14, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Ink), Margin = new Thickness(0, 10, 0, 6)
        });
        if (d.Archived)
        {
            _detail.Children.Add(new Wpf.TextBlock
            {
                Text = $"已归档于 {d.ArchivedAt:yyyy-MM-dd HH:mm}　操作人：{d.ArchivedBy}"
                     + (string.IsNullOrWhiteSpace(d.ArchiveNote) ? "" : "　备注：" + d.ArchiveNote)
                     + "\n该机的新回执一到会自动取消归档复活。",
                FontSize = 12.5, Foreground = new SolidColorBrush(Muted),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            });
            var undo = new Wpf.Button
            {
                Content = "取消归档（恢复显示）", Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            undo.IsEnabled = UserSession.IsAdmin;
            undo.ToolTip = undo.IsEnabled ? "从归档中恢复，重新计入统计分母" : "仅管理员可取消归档";
            undo.Click += (_, _) =>
            {
                if (!UpdateReceiptService.Unarchive(d.ActorId))
                    MessageBox.Show(this, "取消归档失败（本机不允许写盘）。", "取消归档", MessageBoxButton.OK, MessageBoxImage.Warning);
                Refresh();
            };
            _detail.Children.Add(undo);
            return;
        }

        _detail.Children.Add(new Wpf.TextBlock
        {
            Text = d.Code == "stale"
                ? "这台机器已失联（超过两个检查周期没上报）。可归档隐藏（不删除回执文件）。"
                : "这台机器当前并非失联；一般只归档确认不再使用的旧机（换机后的旧 ActorId）。",
            FontSize = 12.5, Foreground = new SolidColorBrush(Muted),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });
        var archive = new Wpf.Button
        {
            Content = "归档此机（仅本机隐藏）", Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        archive.IsEnabled = UserSession.IsAdmin;
        archive.ToolTip = archive.IsEnabled
            ? "仅管理员可归档；二次确认后仅在本机记忽略标记，不删 status/u-*.json；该机有新回执自动复活"
            : "仅管理员可归档失联教室机";
        archive.Click += (_, _) =>
        {
            string who = UserSession.Current?.DisplayName ?? "管理员";
            string note = "管理员归档：" + who;
            var r = d.Receipt;
            string msg = $"确认归档「{d.Name}」？\n\n"
                       + $"设备 Id：{d.ActorId}\n"
                       + $"绑定班级：{(d.ClassName.Length > 0 ? d.ClassName : "（未上报班级）")}\n"
                       + $"当前判定：{d.Label}　{d.Detail}\n\n"
                       + "仅在本机记忽略标记并留痕（操作人：当前管理员）；不删除共享盘 / FTP 上的回执文件，"
                       + "也不改变该机状态；该机一旦有新回执会自动取消归档复活。";
            if (MessageBox.Show(this, msg, "归档失联教室机", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!UpdateReceiptService.Archive(d.ActorId, r?.Seq ?? 0, r?.ReceiptId ?? "", who, note))
            {
                MessageBox.Show(this, "归档失败（本机不允许写盘）。", "归档教室机", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Refresh();
        };
        _detail.Children.Add(archive);
    }

    void ApplyFilter()
    {
        string keep = (_list.SelectedIndex >= 0 && _list.SelectedIndex < _visible.Count)
            ? _visible[_list.SelectedIndex].ActorId : "";
        _visible = _devices.Where(d => _showArchived.IsChecked == true || !d.Archived).ToList();
        _list.Items.Clear();
        foreach (var d in _visible) _list.Items.Add(BuildRow(d));
        if (!SelectActorNow(keep) && _list.Items.Count > 0) _list.SelectedIndex = 0;
        else if (_list.Items.Count == 0) { _detail.Children.Clear(); _detailText = ""; }
    }

    /// <summary>
    /// 详情里的「最近认班变更」一节。<b>不管是谁、走哪条闸门改的，都在这张表里</b> ——
    /// 管理者只关心「这台机被谁动过、从哪班到哪班」，不关心内部是 ability 还是 timed。
    /// </summary>
    void AppendClassKeySection(ClassKeyReceiptService.DeviceEntry e)
    {
        var r = e.Receipt;
        var head = new Wpf.TextBlock
        {
            Text = "最近认班变更（本机所属班级）", FontSize = 14, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Ink), Margin = new Thickness(0, 10, 0, 6)
        };
        _detail.Children.Add(head);

        _detail.Children.Add(new Wpf.TextBlock
        {
            Text = $"回执序号 Seq {r.Seq}　写入 {r.CreatedAt:yyyy-MM-dd HH:mm:ss}"
                 + (string.IsNullOrWhiteSpace(r.AppVersion) ? "" : "　版本 " + r.AppVersion)
                 + $"　共 {r.History.Count} 条记录（最多留 {ClassKeyReceiptService.MaxHistory} 条）",
            FontSize = 12, Foreground = new SolidColorBrush(Muted),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });

        var tbl = new Wpf.Grid { Margin = new Thickness(0, 0, 0, 6) };
        tbl.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(52) });
        tbl.ColumnDefinitions.Add(new Wpf.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int row = 0;

        void AddRow(string k, string v, Color tone, bool bold)
        {
            tbl.RowDefinitions.Add(new Wpf.RowDefinition { Height = GridLength.Auto });
            var key = new Wpf.TextBlock
            {
                Text = k, FontSize = 12.5, Foreground = new SolidColorBrush(Muted),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, 4)
            };
            var val = new Wpf.TextBlock
            {
                Text = v, FontSize = 12.5, Foreground = new SolidColorBrush(tone),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4)
            };
            Wpf.Grid.SetRow(key, row); Wpf.Grid.SetColumn(key, 0);
            Wpf.Grid.SetRow(val, row); Wpf.Grid.SetColumn(val, 1);
            tbl.Children.Add(key); tbl.Children.Add(val);
            row++;
        }

        int idx = 0;
        foreach (var h in r.History)
        {
            string from = string.IsNullOrWhiteSpace(h.From) ? "未认班" : h.From;
            // ① 谁在什么时候改的 ② 从哪班到哪班；两行分开排 —— 挤一行会被列宽切掉
            AddRow(idx == 0 ? "最新" : "#" + (idx + 1),
                   (h.At ?? "") + $"　{from} → {h.To}",
                   idx == 0 ? Ink : Muted, idx == 0);
            AddRow("", $"{h.By}（{h.Role}）　走的是：{SourceDisplay(h.Source)}　"
                     + (h.ClearedBoard ? "清空了旧班板报" : "旧班板报保留"), Muted, false);
            idx++;
        }
        _detail.Children.Add(tbl);

        _detailText += "\n-- 认班变更 --\n"
            + string.Join("\n", r.History.Select(h => $"{h.At} {h.From}->{h.To} by {h.By} via {h.Source}"));
    }

    /// <summary>把内部路径名翻成人话（ability / timed / once / open）。</summary>
    static string SourceDisplay(string? source) => (source ?? "").Trim().ToLowerInvariant() switch
    {
        "ability" => "角色权限",
        "timed" => "限时授权",
        "once" => "一次性授权",
        "open" => "长期授权",
        "" => "（未记录）",
        _ => source!
    };

    void SaveAliasNow()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _visible.Count) return;
        var d = _visible[_list.SelectedIndex];
        if (!UpdateReceiptService.SaveAlias(d.ActorId, _aliasBox.Text))
        {
            MessageBox.Show(this, "别名没能保存（本机不允许写盘）。", "保存别名",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Refresh();
        int idx = _visible.FindIndex(x => x.ActorId == d.ActorId);
        if (idx >= 0) _list.SelectedIndex = idx;
    }

    // ---- 诊断钩子（r153：改走同步版，诊断上下文没有消息泵，异步刷新会让断言读到旧列表） ----
    public void DiagRefresh() => RefreshSync();
    public void DiagSelect(int index)
    {
        if (index >= 0 && index < _list.Items.Count) _list.SelectedIndex = index;
    }

    /// <summary>诊断 / 截图用：按设备 Id 选中那一行（列表顺序会随判定变化，不能按序号挑）。</summary>
    public bool DiagSelectActor(string actorId)
    {
        // ★ 要记住：截图时窗口一 Show 就会触发 Loaded → RefreshAsync → Render，
        //   那里会无条件把选中项重置成第 0 行。不钉住的话，截图永远拍到第一行。
        _diagPinActor = actorId ?? "";
        return SelectActorNow(actorId);
    }

    string _diagPinActor = "";

    bool SelectActorNow(string? actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId)) return false;
        int i = _visible.FindIndex(d => string.Equals(d.ActorId, actorId, StringComparison.Ordinal));
        if (i < 0) return false;
        DiagSelect(i);
        return true;
    }
    public bool DiagSetAlias(string actorId, string alias)
    {
        bool ok = UpdateReceiptService.SaveAlias(actorId, alias);
        RefreshSync();
        return ok;
    }
}
