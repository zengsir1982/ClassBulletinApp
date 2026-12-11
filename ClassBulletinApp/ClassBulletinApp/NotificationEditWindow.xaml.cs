using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ClassBulletinApp.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

// 项目同时引用了 WPF 与 WinForms/System.Drawing（均有同名类型），此处用别名消歧义
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColors = System.Windows.Media.Colors;

namespace ClassBulletinApp;

public partial class NotificationEditWindow : Window
{
    private readonly ObservableCollection<Notification> _items = new();

    /// <summary>当前清单筛选：all / live / deleted / expired。</summary>
    private string _filter = "all";

    // ---------- 悬浮通知条外观（从原「通知公告」页搬进来，字段仍只有 PanelLayout 一处） ----------
    private sealed class BarColorOption
    {
        public string Name { get; init; } = "";
        public string Hex { get; init; } = "";
        public System.Windows.Media.Brush Swatch { get; init; } = WpfBrushes.Transparent;
    }

    /// <summary>
    /// 条子字号三档（r248）：原来的「字体」下拉和 A− / A+ 微调都撤掉，合成一个「条子字号」下拉。
    /// <para>★ 字体不再是可选项：全项目实际只用微软雅黑，留着下拉只会让老师以为改了字体就能变。
    /// 老配置里的 FontFamily 字段原样保留、不覆盖，免得把用户已经存下的选择冲掉。</para>
    /// </summary>
    private sealed class BarSizeOption
    {
        public string Name { get; init; } = "";
        public int Size { get; init; }
        /// <summary>★ 必须重写：ComboBox 没设 DisplayMemberPath，默认会打出类名（界面上显示 "ClassBulletir"）。</summary>
        public override string ToString() => Name;
    }

    private static List<BarSizeOption> BarSizePresets() => new()
    {
        new() { Name = "小 24", Size = 24 },
        new() { Name = "标准 28", Size = 28 },
        new() { Name = "大 32", Size = 32 }
    };

    /// <summary>不在三档里的旧值（比如老配置里的 40）追加成「当前 40」，绝不能悄悄改成 28。</summary>
    private static BarSizeOption EnsureBarSize(List<BarSizeOption> list, int size)
    {
        var hit = list.FirstOrDefault(x => x.Size == size);
        if (hit != null) return hit;
        var opt = new BarSizeOption { Name = "当前 " + size, Size = size };
        list.Add(opt);
        return opt;
    }

    /// <summary>条子字体不再提供下拉；留一个字段承接 settings.json 里的旧值，预览照样按它显示。</summary>
    private const string DefaultBarFont = "Microsoft YaHei UI";
    private string _barFont = DefaultBarFont;

    private static BarColorOption BarOption(string name, string hex) => new()
    {
        Name = name,
        Hex = hex,
        Swatch = ThemeHelper.Brush(hex, WpfColors.Gray)
    };

    private static List<BarColorOption> BarTextColors() => new()
    {
        BarOption("白色", "#FFFFFF"), BarOption("米白", "#FFF8E7"), BarOption("亮黄", "#FFE9A8"),
        BarOption("金黄", "#FFD54F"), BarOption("天蓝", "#CFE6FF"), BarOption("薄荷", "#C9F7E8"),
        BarOption("浅灰", "#D8DEE9"), BarOption("深灰", "#2B2F36"), BarOption("纯黑", "#000000")
    };

    private static List<BarColorOption> BarBackgrounds() => new()
    {
        new() { Name = "跟随主题", Hex = "", Swatch = ThemeHelper.Brush("#8A94A6", WpfColors.Gray) },
        BarOption("深蓝", "#1B3A66"), BarOption("藏青", "#12294A"), BarOption("钢蓝", "#2C4A6E"),
        BarOption("墨绿", "#10403B"), BarOption("深灰", "#2B2F36"), BarOption("酒红", "#5B1F2A"),
        BarOption("浅色", "#F1F4F9"), BarOption("淡蓝", "#DCEBFF"), BarOption("纯白", "#FFFFFF")
    };

    private static BarColorOption EnsureBarColor(List<BarColorOption> list, string? hex)
    {
        var v = (hex ?? "").Trim();
        var hit = list.FirstOrDefault(x => string.Equals(x.Hex, v, StringComparison.OrdinalIgnoreCase));
        if (hit != null) return hit;
        var opt = BarOption(string.IsNullOrEmpty(v) ? "跟随主题" : "自定义 " + v.ToUpperInvariant(), v);
        list.Add(opt);
        return opt;
    }

    private bool _barReady;
    private int _barSize = 28;
    private string _barTextHex = "";
    private string _barBgHex = "";

    /// <summary>r72 焦点跟随：全窗只有一条工具条，把标题 / 内容输入框映射到各自的草稿样式。</summary>
    private FocusStyleBinder? _binder;

    // 编辑区的「当前草稿样式」：列表是多条通知，输入框一次只编辑一条。
    // 用独立对象而不是直接改列表项，老师改了格式但没点「添加 / 更新」时不会悄悄写进别的条目。
    private TextStyle _draftTitle = NewDefaultTitleStyle();
    private TextStyle _draftContent = NewDefaultContentStyle();

    /// <summary>默认档（标准 = 档位 0）配合渲染端的基准字号换算，外观与加功能之前完全一致。</summary>
    private static TextStyle NewDefaultTitleStyle() => new() { Bold = true, SizeLevel = 0 };
    private static TextStyle NewDefaultContentStyle() => new() { SizeLevel = 0 };

    /// <summary>输入区有未落盘的改动（关窗时要提示，别让老师改了半天点 X 就没了）。</summary>
    private bool _dirty;
    private bool _closingConfirmed;

    /// <summary>便签外观里那枚「显示 / 隐藏便签」按钮的桥，窗口关掉时自己摘事件。</summary>
    private NoteVisibilityButtonBinder? _visibleBinder;

    public NotificationEditWindow()
    {
        InitializeComponent();
        _visibleBinder = new NoteVisibilityButtonBinder(BtnToggleVisible, NoteKind.Notice);
        ClampToWorkArea();
        Lst.ItemsSource = _items;
        DtpDue.SelectedDate = DateTime.Today;   // 默认有效期为当天
        Reload();
        ApplyScopePermission();
        BuildAppearance();   // 便签外观色点：必须在 InitializeComponent 之后，ThemeChips 才存在
        BuildBarStyle();     // 通知条外观：与原内容页共用 PanelLayout，不新增字段
        ApplySplitRatio();   // r248：拖过的那次比例，下次开窗照旧
        ApplyRetentionHint();
        RefreshFilterVisual();
        Lst.SelectionChanged += (_, _) => UpdateActionButtons();
        _dirty = false;      // 构造期回填下拉 / 日期会触发 Draft_Changed，全部归零

        // 委托取「当前草稿」：切换条目 / 重置草稿后工具条自动指向新对象，不用重绑。
        _binder = new FocusStyleBinder(this, PickStyle);
        _binder.Bind(TxtTitle, () => _draftTitle, "通知标题");
        _binder.Bind(TxtContent, () => _draftContent, "通知正文");
        // 置灰态也绑定本窗的默认档位：工具条控件出厂显示的是「27 特大」，
        // 不先 Attach 一次，老师点输入框时会看到字号从 27 突然跳到 19，以为格式被改小了。
        PickStyle.Attach(_draftTitle, "通知标题");
        PickStyle.Deactivate();
        ApplyFormatToEditor();
    
        GlassChrome.Prepare(this);}

    /// <summary>
    /// 窗口默认 960×930，但那是 DIP：125% 缩放的下，物理高度 1162 会把 1104 的工作区顶穿，
    /// 底部的便签外观那一行直接落在屏幕外。按工作区夹一次，别让用户自己去拉。
    /// </summary>
    private void ClampToWorkArea()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            if (wa.Width > 200 && wa.Height > 200)
            {
                Width = Math.Max(MinWidth, Math.Min(Width, wa.Width - 40));
                Height = Math.Max(MinHeight, Math.Min(Height, wa.Height - 40));
            }
        }
        catch { }
    }

    /// <summary>输入区任何一处改动都算「未保存」：标题 / 内容 / 全校 / 截止日期。</summary>
    private void Draft_Changed(object sender, RoutedEventArgs e)
    {
        if (_dirty) return;
        _dirty = true;
    }

    /// <summary>关窗提示：改动没落盘就点 X 会直接丢，先问一句。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        bool hasText = !string.IsNullOrWhiteSpace(TxtTitle.Text) || !string.IsNullOrWhiteSpace(TxtContent.Text);
        if (!_closingConfirmed && _dirty && hasText)
        {
            var r = System.Windows.MessageBox.Show(
                "输入框里的内容还没保存。\r\n点「添加通知」新增、或选中一条后点「更新选中」才会存盘。\r\n\r\n确定放弃并关闭吗？",
                "还没保存", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) { e.Cancel = true; return; }
            _closingConfirmed = true;
        }
        base.OnClosing(e);
    }

    // ---------- 诊断钩子（--ui-check 用，同程序集可见） ----------
    internal FocusStyleBinder? DiagBinder => _binder;
    internal System.Windows.Controls.TextBox DiagTitleBox => TxtTitle;
    internal System.Windows.Controls.TextBox DiagContentBox => TxtContent;
    internal TextStyle DiagTitleStyle => _draftTitle;
    internal TextStyle DiagContentStyle => _draftContent;
    internal ClassBulletinApp.Controls.TextStylePicker DiagPicker => PickStyle;
    internal void DiagLoadDraft(Notification? n) => LoadDraftFrom(n);
    internal string DiagFilter => _filter;
    internal string DiagDeleteButtonText => BtnDelete.Content as string ?? "";
    /// <summary>诊断：清单的选择模式（必须是 Extended，批量撤下靠它）。</summary>
    internal System.Windows.Controls.SelectionMode DiagListSelectionMode => Lst.SelectionMode;
    internal double DiagBarPreviewOpacity => NotifBarPreview.Opacity;

    /// <summary>诊断：还有没有「未保存的改动」（关窗提示的判据之一）。</summary>
    internal bool DiagDirty => _dirty;

    /// <summary>诊断：走真实按钮 —— 「添加通知」。</summary>
    internal void DiagClickAdd() => BtnAdd_Click(this, new RoutedEventArgs());

    /// <summary>诊断：走真实按钮 —— 「更新选中」（需要先在列表里选中一条）。</summary>
    internal void DiagClickUpdate() => BtnUpdate_Click(this, new RoutedEventArgs());

    /// <summary>诊断：预览卡<b>底色</b>的不透明度（0~1，从 Background 的 alpha 反算）。</summary>
    internal double DiagBarPreviewBgAlpha
        => NotifBarPreview.Background is System.Windows.Media.SolidColorBrush sb ? sb.Color.A / 255.0 : 1.0;

    /// <summary>诊断：把「底色不透明度」滑块拖到指定百分比（走真实 Slider，连落盘一起验）。</summary>
    internal double DiagDragBarOpacity(double pct)
    {
        SlBarOpacity.Value = pct;
        return DiagBarPreviewBgAlpha;
    }

    /// <summary>诊断：把一条内存通知塞进列表并选中，检查底部按钮文案切换，不落盘。</summary>
    internal string DiagButtonTextFor(Notification n)
    {
        _items.Add(n);
        Lst.SelectedItem = n;
        UpdateActionButtons();
        return BtnDelete.Content as string ?? "";
    }
    internal string DiagBarPreviewText => NotifBarPreviewText.Text;

    /// <summary>诊断：选中列表第 i 行并载入草稿（-1 = 取消选中）。截图用来核对
    /// 「选中已撤下项时按钮变重新上架」以及草稿框里真的填了这条通知。</summary>
    internal void DiagSelectRow(int i)
    {
        Lst.SelectedIndex = i;
        if (i >= 0 && Lst.SelectedItem is Notification n)
        {
            TxtTitle.Text = n.Title;
            TxtContent.Text = n.Content;
            ChkSchool.IsChecked = n.Scope == "school";
            DtpDue.SelectedDate = n.DueAt?.Date;
            LoadDraftFrom(n);
        }
        UpdateActionButtons();
    }
    internal void DiagPickFilter(string key)
    {
        var btn = key switch
        {
            "live" => BtnFilterLive,
            "deleted" => BtnFilterDeleted,
            "expired" => BtnFilterExpired,
            _ => BtnFilterAll
        };
        Filter_Click(btn, new RoutedEventArgs());
    }

    /// <summary>把某条通知的样式载入草稿（老数据 / 同步落地的数据没有样式对象 → 用默认外观）。</summary>
    private void LoadDraftFrom(Notification? n)
    {
        _draftTitle = n?.TitleStyle?.Clone() ?? NewDefaultTitleStyle();
        _draftContent = n?.ContentStyle?.Clone() ?? NewDefaultContentStyle();
        // 换了条目：作用对象变了，先置灰，等老师点下一个输入框再激活（不悄悄回退到标题）
        _binder?.Deactivate();
        ApplyFormatToEditor();
    }

    /// <summary>把当前草稿样式即时应用到两个输入框（所见即所得）；颜色只在工具条预览里显示。</summary>
    private void ApplyFormatToEditor()
    {
        if (TxtTitle == null) return;
        TxtTitle.FontWeight = _draftTitle.Bold ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        TxtTitle.FontSize = Math.Max(10, HwTextRender.ScaleSize(_draftTitle, 15) - 1);
        TxtContent.FontWeight = _draftContent.Bold ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
        TxtContent.FontSize = Math.Max(10, HwTextRender.ScaleSize(_draftContent, 14) - 1);
    }

    private void Style_Changed(object? sender, EventArgs e) => ApplyFormatToEditor();

    /// <summary>
    /// 按当前身份决定能否勾「全校通知」。
    /// <para>无 <see cref="UserSession.CanSendSchoolNotice"/> 权限时禁用勾选框并给出原因；
    /// 已存在的全校通知仍显示为勾选（只读），避免误降级。</para>
    /// </summary>
    private void ApplyScopePermission()
    {
        bool canSchool = UserSession.CanSendSchoolNotice;
        ChkSchool.IsEnabled = canSchool;
        ChkSchool.ToolTip = canSchool ? null : UserSession.DenySendSchoolNotice;

        // r248：「彻底删除」是管理员动作（admin-only）—— 它抹数据、不可恢复，
        // 和「撤下」（打墓碑、随时能恢复）不是一回事，普通老师看到它就只会误点。
        BtnPurge.Visibility = UserSession.CanManageUsers ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 分栏比例记忆：拖过一次就按记住的比例还原，0 = 从没拖过，保持默认（右列固定 360）。
    /// <para>★ 只认 [0.40, 0.74]：越界要么是脏数据、要么是窗口被夹得太窄。宁可回默认布局，
    /// 也不能把左列（主工作区）压成一条缝。</para>
    /// </summary>
    private void ApplySplitRatio()
    {
        try
        {
            double r = Store.LoadSettings().NotificationLayout?.EditSplitRatio ?? 0;
            if (r < 0.40 || r > 0.74) return;
            ColLeft.Width = new GridLength(r, GridUnitType.Star);
            ColRight.Width = new GridLength(1 - r, GridUnitType.Star);
        }
        catch { }
    }

    private void Split_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        try
        {
            double l = ColLeft.ActualWidth, r = ColRight.ActualWidth;
            if (l + r < 200) return;                       // 还没布局完，别记脏数据
            double ratio = Math.Clamp(l / (l + r), 0.40, 0.74);
            var s = Store.LoadSettings();
            s.NotificationLayout ??= new PanelLayout();
            s.NotificationLayout!.EditSplitRatio = Math.Round(ratio, 4);
            Store.SaveSettings(s);
        }
        catch { }
    }

    /// <summary>
    /// 底部提示里的「撤下后保留多久」跟着本机实际口径走：写死 15 天会和管理员下发过的
    /// 保留期/「永不自动删」对不上，老师就会照着错的说明理解。
    /// </summary>
    private void ApplyRetentionHint()
    {
        try
        {
            int keep = Math.Clamp(Store.LoadSettings().NoticeTombstoneKeepDays, 0, 3650);
            TxtListHint.Text = "Ctrl / Shift 多选可批量撤下或批量重新上架；撤下只打墓碑，"
                + (keep <= 0 ? "数据一直保留" : $"数据保留 {keep} 天")
                + "（可在「已撤下」里恢复" + (keep <= 0 ? "" : "，到期后自动彻底删除") + "）。"
                + "改动要点按钮才存盘，直接关窗会提示。";
        }
        catch { }
    }

    /// <summary>
    /// 计算最终范围：无权限时新增=本班、编辑=保留原范围（不降级、不越权升全校）。
    /// </summary>
    private bool EffectiveSchoolScope(bool existingIsSchool)
    {
        if (UserSession.CanSendSchoolNotice) return ChkSchool.IsChecked == true;
        return existingIsSchool;
    }

    // ---------- 便签外观（r79d 主题 / r144 字号）：并进「文字格式」那一行，不另起一行 ----------
    //
    // 形态与 HomeworkEditWindow 的「主题风格」一致：ComboBox + 色块/名称项。
    // 字号分两层，别混：左边那条 TextStylePicker 管「当前这一条通知」的字号档位（随内容走），
    // 右边这个「字号」下拉管「整块便签」的缩放倍率（本机偏好，存 NoticeNoteScale）。
    // r144：原来这两项都在「便签管理 → 风格…」那个独立窗里，用户嫌重复（编辑窗已有风格）→ 合并进来，独立窗删除。

    /// <summary>主题下拉项：色块画刷预先解析好，XAML 里只做 Fill 绑定。</summary>
    private sealed class ThemeOption
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public System.Windows.Media.Brush Background { get; init; } = WpfBrushes.White;
    }

    /// <summary>待落盘的便签主题键（跟 settings.json 的 NoticeNoteTheme 同步）。</summary>
    private string _noteTheme = "blue";

    /// <summary>整块便签的字号倍率（跟 settings.json 的 NoticeNoteScale 同步）。</summary>
    private double _noteScale = 1.0;

    /// <summary>构造期填下拉时别把「回填选中项」当成老师改了设置，否则打开窗口就写一次盘。</summary>
    private bool _appearanceLoading;

    /// <summary>构造期调用：读出当前主题与字号并填充两个下拉。</summary>
    private void BuildAppearance()
    {
        try
        {
            var s = Store.LoadSettings();
            _noteTheme = NormalizeTheme(s.NoticeNoteTheme);
            _noteScale = NormalizeScale(s.NoticeNoteScale);
        }
        catch
        {
            _noteTheme = "blue";
            _noteScale = 1.0;
        }

        _appearanceLoading = true;
        try
        {
            CbNoteTheme.ItemsSource = HomeworkThemes.Presets
                .Select(t => new ThemeOption
                {
                    Key = t.Key,
                    Name = t.Name,
                    Background = ThemeHelper.Brush(t.Background, WpfColors.White)
                })
                .ToList();
            CbNoteTheme.SelectedIndex = HomeworkThemes.IndexOf(_noteTheme);
            CbNoteScale.SelectedIndex = ScaleIndex(_noteScale);
        }
        finally { _appearanceLoading = false; }
    }

    /// <summary>
    /// 字号倍率归一化：只认三档（0.9 / 1 / 1.15）。
    /// <para>★ 老数据里可能是别的值（甚至 0，表示"从没设过"），一律折到最接近的那一档，
    /// 免得下拉显示空白。真正写回磁盘时用折好的值，别把无意义的小数留在设置里。</para>
    /// </summary>
    private static double NormalizeScale(double v)
    {
        if (v <= 0.01) return 1.0;
        if (v < 0.95) return 0.9;
        if (v > 1.07) return 1.15;
        return 1.0;
    }

    private static int ScaleIndex(double scale)
        => scale < 0.95 ? 0 : scale > 1.07 ? 2 : 1;

    private void CbNoteScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_appearanceLoading || CbNoteScale.SelectedItem is not ComboBoxItem item) return;
        if (!double.TryParse(item.Tag?.ToString(), out double v)) return;
        if (Math.Abs(_noteScale - v) < 0.0001) return;
        _noteScale = v;
        CommitAppearance();
    }

    /// <summary>未知键一律回落到「清新蓝」（与 NoticeWindow.LoadStyle 的口径一致）。</summary>
    private static string NormalizeTheme(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "blue";
        string k = key.Trim();
        foreach (var t in HomeworkThemes.Presets)
            if (string.Equals(t.Key, k, StringComparison.OrdinalIgnoreCase)) return t.Key;
        return "blue";
    }

    private void CbNoteTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_appearanceLoading || CbNoteTheme.SelectedItem is not ThemeOption opt) return;
        if (string.Equals(_noteTheme, opt.Key, StringComparison.OrdinalIgnoreCase)) return;
        _noteTheme = opt.Key;
        CommitAppearance();
    }

    /// <summary>
    /// 立即落盘并让背后那块真便签重绘。
    /// <para>本窗没有「取消」按钮（只有「关闭」），所以按显示设置页的规矩做「逐项落盘」。</para>
    /// <para>r144：主题与字号一起写。两者现在是同一组外观，谁也不许"只写自己那项"——
    /// 那样另一个下拉刚改的值会被打开窗口时的旧值悄悄冲掉（原来分两处就踩过这个坑）。</para>
    /// </summary>
    private void CommitAppearance()
    {
        try
        {
            var s = Store.LoadSettings();
            s.NoticeNoteTheme = _noteTheme;
            s.NoticeNoteScale = _noteScale;
            if (Store.EnablePersistence) Store.SaveSettings(s);

            // 让已经打开的通知公告便签立刻重绘（所见即所得）。
            // ★ 不能只刷 Owner：从「便签管理 → 通知公告 → 编辑…」进来时 Owner 是主窗不是便签，
            // 那块便签明明显示着却不会变，老师会以为没生效。
            RefreshOpenNotices();
        }
        catch { }
    }

    /// <summary>把当前所有已开的通知公告便签重读风格并重绘。</summary>
    private static void RefreshOpenNotices()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;
        foreach (Window w in app.Windows)
        {
            if (w is not NoticeWindow nw) continue;
            try { nw.Reload(); } catch { }
        }
    }

    // ---------- 便签主题诊断钩子（--ui-check 用） ----------
    // 走真实的 ComboBox.SelectedIndex，连 SelectionChanged 一起验，不绕过 UI 直接调私有方法。
    internal int DiagThemeItemCount => CbNoteTheme?.Items.Count ?? 0;
    internal string DiagNoteTheme => _noteTheme;
    internal void DiagPickTheme(string key) => CbNoteTheme.SelectedIndex = HomeworkThemes.IndexOf(key);

    /// <summary>字号下拉当前映射到的倍率（走真实 ComboBox 选中，不绕过 UI）。</summary>
    internal double DiagPickScale(int index)
    {
        CbNoteScale.SelectedIndex = index;
        return _noteScale;
    }

    /// <summary>字号下拉的档位数与当前项（1 = 标准）。</summary>
    internal (int Count, int Selected) DiagScaleState => (CbNoteScale?.Items.Count ?? 0, CbNoteScale?.SelectedIndex ?? -1);

    /// <summary>
    /// 窗口的顶层行数：标题 / 文字格式条 / 表单+预览+清单 / 提示 / 按钮 = 5 行。
    /// <para>r248 由 4 变 5：清单从左边栏搬到预览卡下方，单列排布（原来清单和表单分两列，
    /// 正文在 290px 窄栏里被压成两行）；文字格式条单独立一行，不随表单滚动。</para>
    /// </summary>
    internal int DiagRowCount => RootGrid.RowDefinitions.Count;

    /// <summary>
    /// r248：主题 / 便签字号搬进「便签外观」独立卡片，不再和文字格式工具条同容器。
    /// 断言反过来用：两者必须<b>不在</b>同一容器里，防止有人又把它塞回工具条那一行。
    /// 未 Show 的窗口可视树为空，只能走逻辑树。
    /// </summary>
    internal bool DiagThemeOwnCard
    {
        get
        {
            var bar = System.Windows.LogicalTreeHelper.GetParent(PickStyle);
            var wrap = System.Windows.LogicalTreeHelper.GetParent(CbNoteTheme);
            var grand = wrap is System.Windows.DependencyObject d
                ? System.Windows.LogicalTreeHelper.GetParent(d) : null;
            return bar != null && grand != null && !ReferenceEquals(bar, grand);
        }
    }

    private void Reload()
    {
        _items.Clear();
        var all = Store.LoadNotificationsAll();
        var src = _filter switch
        {
            "live" => all.Where(x => x.IsLive),
            // 已撤下里也包含「已清理」的过期项：它们是软标记，必须留一个能重新上架的入口
            "deleted" => all.Where(x => x.Deleted),
            "expired" => all.Where(x => x.IsExpired && !x.Purged),
            _ => all.Where(x => !x.Purged)
        };
        foreach (var n in src
                     .OrderBy(x => x.Purged)
                     .ThenBy(x => x.Deleted)
                     .ThenByDescending(x => x.Pinned)
                     .ThenBy(x => x.DueAt ?? DateTime.MaxValue)
                     .ThenByDescending(x => x.CreatedAt))
            _items.Add(n);
        UpdateActionButtons();
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        _filter = (sender as Button)?.Tag as string ?? "all";
        ChkShowDeleted.IsChecked = _filter is "all" or "deleted";
        RefreshFilterVisual();
        Reload();
    }

    /// <summary>
    /// 胶囊分段条的选中态：白块 + Ink 字 + 半粗，其余透明。
    /// <para>★ 原来这一块根本没做，四个筛选看着一模一样，老师不知道当前在哪个视图里。</para>
    /// </summary>
    private void RefreshFilterVisual()
    {
        foreach (var b in new[] { BtnFilterAll, BtnFilterLive, BtnFilterDeleted, BtnFilterExpired })
        {
            bool on = string.Equals(b.Tag as string, _filter, StringComparison.OrdinalIgnoreCase);
            b.Background = on ? WpfBrushes.White : WpfBrushes.Transparent;
            b.Foreground = on
                ? (TryFindResource("InkBrush") as System.Windows.Media.Brush ?? WpfBrushes.Black)
                : (TryFindResource("MutedBrush") as System.Windows.Media.Brush ?? WpfBrushes.Gray);
            b.FontWeight = on ? System.Windows.FontWeights.SemiBold : System.Windows.FontWeights.Normal;
        }
    }

    /// <summary>
    /// 按当前选中项刷新「撤下选中 / 重新上架」的文案、配色与可用性。
    /// <para>★ 支持多选（Ctrl / Shift）：全选可撤下的 → 批量撤下；全选已撤下 / 已过期的 → 批量重新上架；
    /// 两种混在一起时不猜，直接禁用并说明原因（猜错了会把刚撤下的又放回去）。</para>
    /// </summary>
    private void UpdateActionButtons()
    {
        var sel = Lst.SelectedItems.Cast<Notification>().ToList();
        bool allRevive = sel.Count > 0 && sel.All(x => x.Deleted || x.IsExpired);
        bool mixed = sel.Count > 0 && !allRevive && sel.Any(x => x.Deleted || x.IsExpired);

        BtnDelete.Content = sel.Count == 0 ? "撤下选中"
            : allRevive ? (sel.Count > 1 ? $"重新上架（{sel.Count}）" : "重新上架")
            : (sel.Count > 1 ? $"撤下选中（{sel.Count}）" : "撤下选中");

        BtnDelete.Background = allRevive
            ? WpfBrushes.White
            : ThemeHelper.Brush("#FDECEA", WpfColors.White);
        BtnDelete.BorderBrush = allRevive
            ? (TryFindResource("InputBorderBrush") as System.Windows.Media.Brush ?? WpfBrushes.LightGray)
            : ThemeHelper.Brush("#F5B7B1", WpfColors.LightGray);
        BtnDelete.Foreground = allRevive
            ? (TryFindResource("PrimaryBrush") as System.Windows.Media.Brush ?? WpfBrushes.Black)
            : (TryFindResource("DangerBrush") as System.Windows.Media.Brush ?? WpfBrushes.DarkRed);
        BtnDelete.ToolTip = mixed
            ? "选中的条目里既有显示的也有已撤下的，请分开处理"
            : allRevive
                ? "把选中的通知恢复回来；其中已过期的会自动延长 7 天"
                : sel.Count > 1
                    ? $"撤下选中的 {sel.Count} 条通知：打墓碑、数据保留，可在「已撤下」里恢复"
                    : "撤下这条通知：打墓碑、数据保留，可在「已撤下」里恢复";

        // 「更新选中」只认一条：一次改一条是刻意的，多选时把内容刷到哪一条都说不清（点了会给提示）
        BtnUpdate.ToolTip = sel.Count == 1 ? "把输入框里的内容写回选中的那一条"
            : sel.Count == 0 ? "先在清单里选中一条通知" : "只能更新一条，请只选中一条";

        // 彻底删除（admin）：门槛固定为「已撤下 且 已过期」。
        // ★ 为什么还要「已撤下」：还在显示中的通知被一键抹掉，等于替老师做了决定；
        //   而「已过期但没撤下」的还可能被延期继续用，也不能删。
        if (BtnPurge.Visibility == Visibility.Visible)
        {
            var purgeable = sel.Where(x => x.Deleted && x.IsExpired).ToList();
            BtnPurge.IsEnabled = purgeable.Count > 0;
            BtnPurge.Content = purgeable.Count > 1 ? $"彻底删除（{purgeable.Count}）…" : "彻底删除…";
            BtnPurge.ToolTip = purgeable.Count > 0
                ? $"从数据里抹掉选中的 {purgeable.Count} 条「已撤下 + 已过期」公告，并记入永不复活名单。不可恢复。"
                : "只在「已撤下 + 已过期」的条目上生效：先撤下，过期后才能彻底删除";
        }
    }

    /// <summary>
    /// 把界面上的条目 patch 回全量列表（含墓碑）再保存。
    /// <para>★ 绝不能直接 <c>SaveNotifications(_items)</c>：_items 只装当前显示的那部分，
    /// 直接保存会把墓碑整批冲掉，等于又退回物理删除。</para>
    /// </summary>
    private void Persist()
    {
        var all = Store.LoadNotificationsAll();
        var byId = new Dictionary<string, Notification>();
        foreach (var x in all) byId[x.Id] = x;
        foreach (var n in _items)
        {
            if (byId.TryGetValue(n.Id, out var target))
            {
                target.Title = n.Title;
                target.Content = n.Content;
                target.Scope = n.Scope;
                target.Pinned = n.Pinned;
                target.DueAt = n.DueAt;
                // r72：标题 / 正文的文字格式也要 patch 回全量，否则「更新选中」后样式悄悄丢失
                target.TitleStyle = n.TitleStyle?.Clone();
                target.ContentStyle = n.ContentStyle?.Clone();
            }
            else all.Add(n);
        }
        Store.SaveNotifications(all);
        if (Store.LastWriteError != null)
            System.Windows.MessageBox.Show(Store.LastWriteError, "没有保存", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>日历选中的日期 → 绝对截止时间（当天 23:59；留空 = 长期 → null）。</summary>
    private DateTime? SelectedDueAt()
        => DtpDue.SelectedDate is DateTime d ? d.Date.AddHours(23).AddMinutes(59) : null;

    private void ChkShowDeleted_Click(object sender, RoutedEventArgs e)
    {
        _filter = ChkShowDeleted.IsChecked == true ? "all" : "live";
        Reload();
    }

    private void Lst_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Lst.SelectedItem is Notification n)
        {
            TxtTitle.Text = n.Title;
            TxtContent.Text = n.Content;
            ChkSchool.IsChecked = n.Scope == "school";
            DtpDue.SelectedDate = n.DueAt?.Date;   // null（长期有效）会让日历留空
            LoadDraftFrom(n);                      // 格式条切到这条通知自己的样式
            // 输入框现在和库里那条一模一样 → 不算「未保存的改动」，否则只看一眼再关窗也会被拦
            _dirty = false;
        }
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var title = TxtTitle.Text.Trim();
        var content = TxtContent.Text.Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(content)) return;
        var n = new Notification
        {
            Title = title,
            Content = content,
            CreatedAt = DateTime.Now,
            Scope = EffectiveSchoolScope(false) ? "school" : "local",
            DueAt = SelectedDueAt(),
            TitleStyle = _draftTitle.Clone(),
            ContentStyle = _draftContent.Clone()
        };
        _items.Insert(0, n);
        Persist();
        TxtTitle.Text = "";
        TxtContent.Text = "";
        ChkSchool.IsChecked = false;
        LoadDraftFrom(null);                    // 新条目从默认外观重新开始，别把上一条的格式串过来
        _dirty = false;                         // 清空输入框会触发 Draft_Changed，存盘后显式归零
        Reload();
        AppEvents.RaiseNotificationChanged();
    }

    private void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (Lst.SelectedItems.Count > 1)
        {
            System.Windows.MessageBox.Show("「更新选中」一次只能改一条通知，请只选中一条。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Lst.SelectedItem is not Notification n)
        {
            System.Windows.MessageBox.Show("请先在列表中选中要更新的通知。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool reviving = n.Deleted;
        n.Title = TxtTitle.Text.Trim();
        n.Content = TxtContent.Text.Trim();
        n.Scope = EffectiveSchoolScope(n.Scope == "school") ? "school" : "local";
        n.DueAt = SelectedDueAt();
        n.TitleStyle = _draftTitle.Clone();
        n.ContentStyle = _draftContent.Clone();
        // 对一条「已撤下」的项点更新，就是把它恢复回来
        if (reviving)
        {
            n.Deleted = false;
            n.DeletedAt = null;
            n.Purged = false;
        }
        Persist();
        Reload();
        Lst.Items.Refresh();
        AppEvents.RaiseNotificationChanged();
        // ★ 存过就干净了：不清这个标记，关窗时就会提示「还有内容没保存」，
        //   用户会以为没存上，反而不敢退出（r255 修）。
        //   放在 Reload() 之后：Reload 回填输入框会再次触发 Draft_Changed。
        _dirty = false;
    }

    /// <summary>
    /// 彻底删除（admin-only）：抹掉数据 + 记入「永不复活」白名单。
    /// <para>★ 门槛写死在服务里（<c>Deleted &amp;&amp; IsExpired</c>），界面这边只是顺着提示，
    /// 不让按钮变成"顺手删掉别人通知"的入口。</para>
    /// </summary>
    private void BtnPurge_Click(object sender, RoutedEventArgs e)
    {
        if (!UserSession.CanManageUsers)
        {
            System.Windows.MessageBox.Show("「彻底删除」只能由管理员执行。", "权限不足",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var sel = Lst.SelectedItems.Cast<Notification>().ToList();
        var targets = sel.Where(x => x.Deleted && x.IsExpired).ToList();
        if (targets.Count == 0)
        {
            System.Windows.MessageBox.Show(
                "「彻底删除」只对「已撤下 + 已过期」的公告生效。\r\n"
                + "还在显示中的、或已过期但没撤下的，请先用「撤下选中」处理。",
                "没有可删除的条目", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var r = System.Windows.MessageBox.Show(
            $"将从数据里彻底删除 {targets.Count} 条公告：\r\n"
            + "· 删除后无法恢复，也不会再从别的教室机同步回来；\r\n"
            + "· 只影响本机数据，不影响已发布的数据包。\r\n\r\n确定继续吗？",
            "彻底删除（不可恢复）", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (r != MessageBoxResult.OK) return;

        int n = NotificationCleanupService.DropManually(targets.Select(x => x.Id));
        Reload();
        Lst.UnselectAll();
        System.Windows.MessageBox.Show(
            n > 0 ? $"已彻底删除 {n} 条公告。" : "没有删除任何条目。",
            "彻底删除", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 「撤下选中 / 重新上架」：支持多选批量。
    /// <para>★ 两态互斥：选中的全是可撤下的 → 批量打墓碑；全是已撤下 / 已过期的 → 批量恢复
    /// （过期项顺延 7 天）。混着选直接拒绝 —— 猜错了会把刚撤下的又放回去。</para>
    /// </summary>
    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var picked = Lst.SelectedItems.Cast<Notification>().ToList();
        if (picked.Count == 0)
        {
            System.Windows.MessageBox.Show("请先在列表中选中要处理的通知（Ctrl / Shift 可多选）。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var all = Store.LoadNotificationsAll();
        var targets = new List<Notification>();
        foreach (var p in picked)
        {
            var hit = all.FirstOrDefault(x => x.Id == p.Id);
            if (hit != null) targets.Add(hit);
        }
        if (targets.Count == 0) return;

        bool allRevive = targets.All(x => x.Deleted || x.IsExpired);
        if (!allRevive && targets.Any(x => x.Deleted || x.IsExpired))
        {
            System.Windows.MessageBox.Show(
                "选中的条目里既有显示中的、也有已撤下或已过期的。\r\n请分开选：一次只做撤下、或只做重新上架。",
                "请分开选择", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (allRevive)
        {
            int expiredCount = targets.Count(x => x.IsExpired);
            var r = System.Windows.MessageBox.Show(
                $"将重新上架 {targets.Count} 条通知"
                + (expiredCount > 0 ? $"（其中 {expiredCount} 条已过期，会自动把截止日期延长 7 天）" : "") + "。\r\n确定继续吗？",
                "重新上架", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;

            foreach (var t in targets)
            {
                bool wasExpired = t.IsExpired;
                t.Deleted = false;
                t.DeletedAt = null;
                t.Purged = false;
                if (wasExpired && !t.Pinned)
                    t.DueAt = DateTime.Today.AddDays(7).AddHours(23).AddMinutes(59);
            }
        }
        else
        {
            string first = string.IsNullOrEmpty(targets[0].Title) ? targets[0].Content : targets[0].Title;
            var r = System.Windows.MessageBox.Show(
                targets.Count == 1
                    ? $"确定撤下通知「{first}」吗？\r\n撤下后不再显示在通知公告便签和跑马灯上，但数据保留，可在「已撤下」里恢复。"
                    : $"确定撤下选中的 {targets.Count} 条通知吗？\r\n撤下后不再显示在便签和跑马灯上，数据保留，可在「已撤下」里恢复。",
                "撤下通知", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;

            foreach (var t in targets)
            {
                // 打墓碑而不是移除：物理删除会让晚到的旧变更单把它重新加回来
                t.Deleted = true;
                t.DeletedAt = DateTime.Now;
            }
        }

        Store.SaveNotifications(all);
        TxtTitle.Text = "";
        TxtContent.Text = "";
        ChkSchool.IsChecked = false;
        LoadDraftFrom(null);
        _dirty = false;          // 上面清空输入框会触发 Draft_Changed，这里显式归零
        Reload();
        AppEvents.RaiseNotificationChanged();
    }

    // r248：界面上的「清理已过期」入口撤掉（用户确认它实质就是撤下）。
    // 但 Purged 字段和判据必须留着 —— 老数据里已经被清理过的项仍带 Purged=true，
    // 一旦判据删掉，它们会整批「复活」进「全部 / 已过期」，所以下面 PurgeExpired 只留给诊断用。
    /// <summary>
    /// 把「过期且没清理过」的通知标成已清理，返回处理条数。不弹框：按钮与诊断共用同一段逻辑，
    /// 免得测试走的是另一条路径。
    /// </summary>
    internal int PurgeExpired()
    {
        var all = Store.LoadNotificationsAll();
        var expired = all.Where(x => x.IsExpired && !x.Purged).ToList();
        if (expired.Count == 0) return 0;
        foreach (var n in expired)
        {
            n.Deleted = true;
            n.DeletedAt ??= DateTime.Now;
            n.Purged = true;
        }
        Store.SaveNotifications(all);
        return expired.Count;
    }

    /// <summary>诊断：清一次过期并刷新列表（截图 / 断言用，不落真实数据 —— 只在数据副本上跑）。</summary>
    internal int DiagPurgeExpired()
    {
        int n = PurgeExpired();
        Reload();
        return n;
    }

    // ---------- 悬浮通知条外观：只读写 PanelLayout，不新增第二套字段 ----------
    private void BuildBarStyle()
    {
        var nl = Store.LoadSettings().NotificationLayout ?? new PanelLayout();
        _barReady = false;
        try
        {
            _barFont = string.IsNullOrWhiteSpace(nl.FontFamily) ? DefaultBarFont : nl.FontFamily!.Trim();

            _barSize = Math.Clamp((int)Math.Round(nl.FontSize <= 0 ? 28 : nl.FontSize), 12, 96);
            var sizes = BarSizePresets();
            CbBarSize.ItemsSource = sizes;
            CbBarSize.SelectedItem = EnsureBarSize(sizes, _barSize);

            var texts = BarTextColors();
            _barTextHex = string.IsNullOrWhiteSpace(nl.TextColor) ? "" : nl.TextColor!.Trim();
            CbBarTextColor.ItemsSource = texts;
            CbBarTextColor.SelectedItem = EnsureBarColor(texts, string.IsNullOrEmpty(_barTextHex) ? "#FFFFFF" : _barTextHex);

            var bgs = BarBackgrounds();
            _barBgHex = nl.BarColor ?? "";
            CbBarBg.ItemsSource = bgs;
            CbBarBg.SelectedItem = EnsureBarColor(bgs, _barBgHex);

            // 底色不透明度（只作用在 Bar 的底色 alpha 上，文字永远不透明）
            double pct = Math.Clamp((nl.BarBgOpacity <= 0 ? 1.0 : nl.BarBgOpacity) * 100, 20, 100);
            SlBarOpacity.Value = pct;
            TxtBarOpacity.Text = Math.Round(pct) + "%";
        }
        finally
        {
            _barReady = true;
            ApplyBarPreview();
        }
    }

    private void ApplyBarPreview()
    {
        try
        {
            NotifBarPreviewText.FontFamily = new System.Windows.Media.FontFamily(_barFont);
            NotifBarPreviewText.FontSize = Math.Clamp(_barSize, 12, 120);
            NotifBarPreviewText.Foreground = string.IsNullOrEmpty(_barTextHex)
                ? WpfBrushes.White
                : ThemeHelper.Brush(_barTextHex!, WpfColors.White);

            var bg = CbBarBg.SelectedItem as BarColorOption;
            if (bg == null || string.IsNullOrEmpty(bg.Hex))
                NotifBarPreview.SetResourceReference(Border.BackgroundProperty, "PrimaryDarkBrush");
            else
                NotifBarPreview.Background = ThemeHelper.Brush(bg.Hex!,
                    System.Windows.Media.Color.FromRgb(0x1B, 0x3A, 0x66));

            // ★ 只改底色的 alpha，不用 Border.Opacity —— 后者会把预览文字一起调淡，
            //   正是用户反馈的「调透明度字体也跟着透明」。这里与真实通知条（Bar.Background）
            //   走同一口径：取底色当前色，换上算好的 alpha。
            if (NotifBarPreview.Background is System.Windows.Media.SolidColorBrush sb)
            {
                byte a = (byte)Math.Round(255 * Math.Clamp(SlBarOpacity.Value / 100.0, 0.2, 1.0));
                var c = sb.Color;
                if (c.A != a)
                {
                    var brush = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromArgb(a, c.R, c.G, c.B));
                    brush.Freeze();
                    NotifBarPreview.Background = brush;
                }
            }
        }
        catch { }
    }

    private void SaveBarStyle()
    {
        if (!_barReady) return;
        try
        {
            var s = Store.LoadSettings();
            s.NotificationLayout ??= new PanelLayout();
            var nl = s.NotificationLayout!;
            // 字体不再由本窗决定：保留 settings.json 里的原值，不写 FontFamily
            nl.FontSize = _barSize;
            nl.TextColor = _barTextHex;
            nl.BarColor = (CbBarBg.SelectedItem as BarColorOption)?.Hex ?? "";
            // 只落底色不透明度；整窗透明度（Opacity / OverlayOpacity）留给「显示设置 → 通知条」，
            // 那两个值还兼着穿透态 HoverFader 的基准，编辑窗不该顺手改掉。
            nl.BarBgOpacity = Math.Clamp(SlBarOpacity.Value / 100.0, 0.2, 1.0);
            Store.SaveSettings(s);
            ApplyBarPreview();
            AppEvents.RaiseLayoutChanged();
        }
        catch { }
    }

    private void BarStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_barReady) return;
        if (sender == CbBarTextColor)
            _barTextHex = (CbBarTextColor.SelectedItem as BarColorOption)?.Hex ?? "";
        if (sender == CbBarBg)
            _barBgHex = (CbBarBg.SelectedItem as BarColorOption)?.Hex ?? "";
        SaveBarStyle();
    }

    /// <summary>「条子字号」三档（老配置里的自定义值会以「当前 NN」出现）。</summary>
    private void CbBarSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_barReady) return;
        if (CbBarSize.SelectedItem is not BarSizeOption opt) return;
        if (opt.Size == _barSize) return;
        _barSize = opt.Size;
        SaveBarStyle();
    }

    /// <summary>文字色「调色…」：跟底色那条一样的口径 —— 把自定义颜色塞进列表再选中。</summary>
    private void BtnBarTextPick_Click(object sender, RoutedEventArgs e)
    {
        var cur = CbBarTextColor.SelectedItem as BarColorOption;
        if (!EditorStyleOptions.TryPickColor(cur?.Hex, out string hex)) return;
        var list = CbBarTextColor.ItemsSource as List<BarColorOption> ?? BarTextColors();
        var opt = EnsureBarColor(list, hex);
        _barReady = false;
        try
        {
            CbBarTextColor.ItemsSource = null;
            CbBarTextColor.ItemsSource = list;
            CbBarTextColor.SelectedItem = opt;
        }
        finally { _barReady = true; }
        _barTextHex = hex;
        SaveBarStyle();
    }

    private void SlBarOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // XAML 解析期 Slider 先于旁边的 TextBlock 建好，此时写文本会空引用
        if (TxtBarOpacity == null) return;
        TxtBarOpacity.Text = Math.Round(SlBarOpacity.Value) + "%";
        if (_barReady) SaveBarStyle();
    }

    private void BtnBarBgPick_Click(object sender, RoutedEventArgs e)
    {
        var cur = CbBarBg.SelectedItem as BarColorOption;
        if (!EditorStyleOptions.TryPickColor(cur?.Hex, out string hex)) return;
        var list = CbBarBg.ItemsSource as List<BarColorOption> ?? BarBackgrounds();
        var opt = EnsureBarColor(list, hex);
        _barReady = false;
        try
        {
            CbBarBg.ItemsSource = null;
            CbBarBg.ItemsSource = list;
            CbBarBg.SelectedItem = opt;
        }
        finally { _barReady = true; }
        _barBgHex = hex;
        SaveBarStyle();
    }

}
