using System;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

// 与 WinForms 同名的控件统一指向 WPF 版本
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using PasswordBox = System.Windows.Controls.PasswordBox;
using TextBox = System.Windows.Controls.TextBox;

namespace ClassBulletinApp;

/// <summary>
/// 自动更新设置：数据源（关闭 / 共享文件夹 / FTP）、检查频率、是否发布机。
/// 只读写 <see cref="AppSettings"/>，不做网络动作；"测试连接"才真的去探一次。
/// </summary>
public class UpdateSettingsWindow : Window
{
    readonly ComboBox _kind = new();
    readonly TextBox _folder = new();
    readonly TextBox _ftpUrl = new();
    readonly TextBox _ftpUser = new();
    readonly PasswordBox _ftpPwd = new();
    readonly TextBox _interval = new();
    readonly TextBox _delay = new();
    readonly CheckBox _confirm = new();
    readonly CheckBox _publish = new();
    readonly CheckBox _autoPub = new();
    readonly TextBox _sourceDir = new();
    readonly RadioButton _rbKeep = new();
    readonly RadioButton _rbOverwrite = new();
    readonly StackPanel _policyPanel = new();
    readonly TextBlock _status = new();

    TextBlock _folderLabel = new();
    TextBlock _ftpLabel = new();
    TextBlock _ftpUserLabel = new();
    TextBlock _ftpPwdLabel = new();
    TextBlock _sourceLabel = new();
    TextBlock _autoPubLabel = new();
    TextBlock _policyLabel = new();

    // ---------- r241：共享文件夹的登录凭据 ----------
    // ★ 密码只进 Windows 凭据管理器（SmbCredential），绝不写 settings.json：
    //   那是明文 JSON，会随数据包在机器间流动，落盘等于把共享账号公开。
    // ★ settings.json 里也不存账号名 —— 已存的账号直接从凭据管理器读，
    //   免得出现「配置文件写的账号」和「凭据里的账号」两个真相。
    readonly TextBox _shareUser = new();
    readonly PasswordBox _sharePwd = new();
    readonly TextBlock _shareState = new();
    readonly StackPanel _sharePanel = new();
    bool _shareBusy;

    AppSettings _s = new();

    /// <summary>非管理员打开时的权限提示（默认折叠，按身份显示）。</summary>
    ClassBulletinApp.Controls.HelpBubble _roleNote = new();

    /// <summary>打开窗口时的策略值。判断"是不是刚改成覆盖"用它，而不是用已经会被改写的 _s。</summary>
    bool _openedOverwrite;

    public UpdateSettingsWindow()
    {
        Title = "自动更新设置";
        Width = 760;
        MinHeight = 460;
        // 高度跟着内容走：教室机 / 笔记本的 DPI 与字号不同，写死 Height 容易把底部按钮挤出窗口
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        _s = Store.LoadSettings();

        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };

        // ---------- 顶部：说明 ----------
        var head = new StackPanel();
        // r77：问号并入标题行末（非管理员时该行才多出一个「权限说明」）
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6)
        };
        titleRow.Children.Add(new TextBlock
        {
            Text = "自动更新（共享文件夹 / FTP）",
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });
        // 非管理员（但有自动更新设置权限）打开时的提示：能改本机数据源，但不能动"发布机"身份
        _roleNote.PopupTitle = "权限说明";
        _roleNote.Text = "当前身份不是管理员：可以修改本机的共享文件夹 / FTP / 检查频率等更新来源，"
                 + "但「发布机」身份及其专属项（源目录、自动发布、同步策略）为只读，只有管理员能开关。"
                 + "这样既能防止改了共享文件夹就收不到更新，又不会让教室机误变成发布机往数据源写数据。";
        _roleNote.Visibility = Visibility.Collapsed;
        titleRow.Children.Add(_roleNote);
        head.Children.Add(titleRow);

        System.Windows.Controls.DockPanel.SetDock(head, System.Windows.Controls.Dock.Top);
        root.Children.Add(head);

        // ---------- 底部：按钮 ----------
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        // 向导入口放在最左：它的作用就是"把这张表里跟共享/FTP 有关的几行一次填对"，
        // 用户遇到「发布源目录不存在」时第一反应应该是点它，而不是在这里逐格猜。
        var btnWizard = MakeButton("共享访问向导…", ChromePalette.HexOf(ChromePalette.PrimaryLight, "#E9EFF9"), ChromePalette.HexOf(ChromePalette.PrimaryBorder, "#C2D2E9"));
        btnWizard.ToolTip = "三步走：① 办公电脑开共享并建只读账号　② 本机保存访问凭据并实测　③ 配置 FTP 数据通道。\n"
                          + "做完会自动回填下面的「发布源目录」，并把数据源设为 FTP。";
        var btnTest = MakeButton("测试连接", ChromePalette.HexOf(ChromePalette.PrimaryLight, "#E9EFF9"), ChromePalette.HexOf(ChromePalette.PrimaryBorder, "#C2D2E9"));
        var btnSave = MakeButton("保存", "#E8F6EE", "#7FC99A");
        var btnClose = MakeButton("取消", "#F3F4F6", "#C7CFDA");
        btnWizard.Click += (_, _) =>
        {
            new ShareAccessWizardWindow { Owner = this }.ShowDialog();
            // 向导会直接写 settings.json：这里必须重新读盘 + 重填，否则用户看到的是旧值，
            // 接着点「保存」就把向导刚写好的东西又盖回去了。
            _s = Store.LoadSettings();
            Load();
        };
        btnTest.Click += (_, _) => TestConnection();
        btnSave.Click += (_, _) => SaveAndClose();
        btnClose.Click += (_, _) => Close();
        bar.Children.Add(btnWizard);
        bar.Children.Add(btnTest);
        bar.Children.Add(btnSave);
        bar.Children.Add(btnClose);
        System.Windows.Controls.DockPanel.SetDock(bar, System.Windows.Controls.Dock.Bottom);
        root.Children.Add(bar);

        // ---------- 中间：表单 ----------
        var form = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        for (int i = 0; i < 18; i++)
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int row = 0;
        void AddRow(string label, UIElement ctrl, TextBlock? reuse = null)
        {
            TextBlock lb;
            if (reuse != null)
            {
                lb = reuse;      // 复用字段引用，后面才能按数据源类型显示/隐藏整行
                lb.Text = label;
            }
            else
            {
                lb = new TextBlock { Text = label };
            }
            lb.FontSize = 13;
            lb.Foreground = System.Windows.Media.Brushes.DimGray;
            lb.VerticalAlignment = System.Windows.VerticalAlignment.Center;
            lb.Margin = new Thickness(0, 5, 8, 5);

            Grid.SetRow(lb, row);
            Grid.SetColumn(lb, 0);
            form.Children.Add(lb);

            Grid.SetRow(ctrl, row);
            Grid.SetColumn(ctrl, 1);
            ctrl.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 4));
            form.Children.Add(ctrl);
            row++;
        }

        // 整行占满（用于「共享账号」这一整块：它的内部自己排版，不需要外面再给标签列）
        void AddFullRow(UIElement c)
        {
            Grid.SetRow(c, row);
            Grid.SetColumn(c, 0);
            Grid.SetColumnSpan(c, 2);
            form.Children.Add(c);
            row++;
        }

        _kind.Items.Add(new ComboBoxItem { Content = "关闭（不自动更新）", Tag = "Off" });
        _kind.Items.Add(new ComboBoxItem { Content = "共享文件夹 / U 盘", Tag = "Folder" });
        _kind.Items.Add(new ComboBoxItem { Content = "FTP 服务器", Tag = "Ftp" });
        _kind.SelectionChanged += (_, _) => SyncVisibility();
        AddRow("数据源", _kind);

        _folder.FontSize = 14;
        _folder.Padding = new Thickness(8, 6, 8, 6);
        _folder.ToolTip = @"例如 \\server\课表 或 F:\课表（U 盘）";
        // 路径一改就得重算：既要决定「共享账号」那几行显不显示，也要把账号框刷新成新主机的已存账号
        _folder.TextChanged += (_, _) =>
        {
            SyncVisibility();
            ReloadShareUserForPath();
        };
        AddRow("共享路径", _folder, _folderLabel);

        BuildSharePanel();
        AddFullRow(_sharePanel);

        _ftpUrl.FontSize = 14;
        _ftpUrl.Padding = new Thickness(8, 6, 8, 6);
        _ftpUrl.ToolTip = "例如 ftp://10.0.0.5/schedule/ （末尾带斜杠）";
        AddRow("FTP 地址", _ftpUrl, _ftpLabel);

        _ftpUser.FontSize = 14;
        _ftpUser.Padding = new Thickness(8, 6, 8, 6);
        AddRow("FTP 账号", _ftpUser, _ftpUserLabel);

        _ftpPwd.FontSize = 14;
        _ftpPwd.Padding = new Thickness(8, 6, 8, 6);
        AddRow("FTP 密码", _ftpPwd, _ftpPwdLabel);

        _interval.FontSize = 14;
        _interval.Padding = new Thickness(8, 6, 8, 6);
        _interval.ToolTip = $"检查数据源有没有新包的间隔，{AppSettings.MinUpdateIntervalMinutes}~{AppSettings.MaxUpdateIntervalMinutes} 分钟。\n"
                          + "默认 30。调小只影响\"本机多久去拉一次\"；30 台机器同时设很小会加重共享盘 / FTP 的登录负担。\n"
                          + "发布机改了 Excel 不需要动这里——source 目录变化会自动打包上传（30 秒级）。";
        AddRow("检查间隔（分钟）", _interval);

        _delay.FontSize = 14;
        _delay.Padding = new Thickness(8, 6, 8, 6);
        _delay.ToolTip = "启动后等多少秒再开始第一次检查。30 台机器同开时可错开。";
        AddRow("启动延迟（秒）", _delay);

        _confirm.Content = "发现新版本时先弹窗问我（不勾选则自动应用）";
        _confirm.FontSize = 13;
        AddRow("应用方式", _confirm);

        _publish.Content = "本机兼任「发布机」（把 source 里的 Excel 打包上传）";
        _publish.FontSize = 13;
        _publish.Checked += (_, _) => SyncVisibility();
        _publish.Unchecked += (_, _) => SyncVisibility();
        AddRow("发布机", _publish);

        _sourceDir.FontSize = 14;
        _sourceDir.Padding = new Thickness(8, 6, 8, 6);
        _sourceDir.ToolTip = "存 Excel 的目录。临时课表文件名要以日期开头，如 2026-10-26_临时课表_八年级.xlsx（写周内任意一天都可，会按所在周对齐）\n"
                           + "⚠ 这里要填【文件夹路径】（如 \\\\192.168.40.168\\dfzx\\source 或 D:\\dfzx\\source），\n"
                           + "不要填 FTP 地址 —— FTP 上没有 Excel，Excel 永远留在共享目录里。\n"
                           + "不确定怎么填就点下面「共享访问向导…」，它会自动算好并填进来。";
        // 加「浏览…」：这里填的是 UNC 路径，手敲错一个字符就报"发布源目录不存在"；
        // 而从资源管理器「复制路径」粘过来的串还带双引号（2026-11-02 现场排查过这类）。
        var srcPanel = new Grid();
        srcPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        srcPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_sourceDir, 0);
        srcPanel.Children.Add(_sourceDir);

        var btnBrowse = MakeButton("浏览…", "#F3F4F6", "#C7CFDA");
        btnBrowse.Padding = new Thickness(12, 6, 12, 6);
        btnBrowse.Margin = new Thickness(8, 0, 0, 0);
        btnBrowse.VerticalAlignment = System.Windows.VerticalAlignment.Stretch;
        btnBrowse.ToolTip = "选一个文件夹（也可以是共享目录）。\n要选网络位置时，直接在对话框的地址栏输入 \\\\主机\\共享\\source 回车即可。";
        btnBrowse.Click += (_, _) => BrowseSourceDir();
        Grid.SetColumn(btnBrowse, 1);
        srcPanel.Children.Add(btnBrowse);

        AddRow("发布源目录", srcPanel, _sourceLabel);

        _autoPub.Content = "source 里的 Excel 一变就自动发布（不用每次手点「发布到数据源」）";
        _autoPub.FontSize = 13;
        _autoPub.ToolTip = "每 30 秒扫一次源目录的文件名 / 大小 / 修改时间；连续两次一致才发布，\n避免 Excel 正在保存时读到半截文件。";
        AddRow("自动发布", _autoPub, _autoPubLabel);

        // ---------- 同步策略：是否连本机手工调课一起覆盖 ----------
        _rbKeep.GroupName = "syncPolicy";
        _rbOverwrite.GroupName = "syncPolicy";
        _rbKeep.Content = "保留本机手工调课（默认）";
        _rbKeep.FontSize = 13;
        _rbOverwrite.Content = "以数据源为准：连本机手工调课一起覆盖";
        _rbOverwrite.FontSize = 13;

        var policyPanel = _policyPanel;
        // r77：问号并入「保留本机手工调课」那一行的行末，不再独占一行
        var keepRow = new StackPanel { Orientation = Orientation.Horizontal };
        keepRow.Children.Add(_rbKeep);
        keepRow.Children.Add(new ClassBulletinApp.Controls.HelpBubble
        {
            PopupTitle = "注意事项",
            Text = "选「覆盖」后，各教室机老师自己拖的调课会在下一次同步时被停用"
                 + "（不删除，可在「数据管理 → 恢复被主机停用的本机调课」里复活）。"
                 + "长期改课（basePatch）任何时候都不受影响。\n"
                 + "只在勾了「发布机」的机器上可改；教室机以数据包里的设置为准。",
            Margin = new Thickness(4, 0, 0, 0)
        });
        policyPanel.Children.Add(keepRow);
        policyPanel.Children.Add(_rbOverwrite);
        AddRow("同步策略", policyPanel, _policyLabel);

        _status.Text = "";
        _status.FontSize = 12;
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Foreground = System.Windows.Media.Brushes.Gray;
        _status.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(_status, row);
        Grid.SetColumn(_status, 0);
        Grid.SetColumnSpan(_status, 2);
        form.Children.Add(_status);

        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = form
        });

        Content = root;
        Load();
    
        GlassChrome.Prepare(this);}

    static Button MakeButton(string text, string bg, string border)
    {
        return new Button
        {
            Content = text,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 14,
            Background = HexBrush(bg),
            BorderBrush = HexBrush(border)
        };
    }

    static System.Windows.Media.Brush HexBrush(string hex)
    {
        try
        {
            return new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)!);
        }
        catch { return System.Windows.Media.Brushes.WhiteSmoke; }
    }

    // ══════════════════════════════════════════════════════════════════
    //  r241：共享文件夹的登录凭据
    // ══════════════════════════════════════════════════════════════════

    /// <summary>共享路径 → 凭据 target（主机名/IP）。不是 UNC 或不是 SMB 时返回空串。</summary>
    string ShareHost() => SmbCredential.TargetOf(_folder.Text.Trim().Trim('"'));

    /// <summary>UNC 判定（<c>\\主机\共享</c> 或 <c>//主机/共享</c>）。internal 供诊断断言用。</summary>
    internal static bool LooksUnc(string path)
    {
        var p = (path ?? "").Trim().Trim('"');
        return p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal);
    }

    /// <summary>只有「数据源选了共享文件夹」且「路径是 \\主机\共享」时才谈得上账号密码。</summary>
    bool IsUncFolder() => SelectedKind() == "Folder" && LooksUnc(_folder.Text);

    /// <summary>把「共享账号」那几行搭出来。整块塞进一个 StackPanel，显隐只切一个 Visibility。</summary>
    void BuildSharePanel()
    {
        _sharePanel.Margin = new Thickness(0, 2, 0, 2);
        _sharePanel.Visibility = Visibility.Collapsed;

        _sharePanel.Children.Add(new TextBlock
        {
            Text = "这个共享要账号密码才能进时，在这里填一次。密码存进 Windows 凭据管理器，"
                 + "不写进 settings.json，也不会随「下发设置」跑到别的机器上。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 4, 0, 6)
        });

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBlock MkLabel(string t) => new()
        {
            Text = t,
            FontSize = 13,
            Foreground = System.Windows.Media.Brushes.DimGray,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 8, 4)
        };

        var lbUser = MkLabel("共享账号");
        Grid.SetRow(lbUser, 0); Grid.SetColumn(lbUser, 0); g.Children.Add(lbUser);

        _shareUser.FontSize = 14;
        _shareUser.Padding = new Thickness(8, 6, 8, 6);
        _shareUser.ToolTip = @"共享服务器上的账号，例如 cbpublish。留空两栏 = 用当前 Windows 登录身份访问。";
        Grid.SetRow(_shareUser, 0); Grid.SetColumn(_shareUser, 1); g.Children.Add(_shareUser);

        var lbPwd = MkLabel("共享密码");
        Grid.SetRow(lbPwd, 1); Grid.SetColumn(lbPwd, 0); g.Children.Add(lbPwd);

        _sharePwd.FontSize = 14;
        _sharePwd.Padding = new Thickness(8, 6, 8, 6);
        _sharePwd.ToolTip = "留空 = 不改（沿用本机已存的那个密码）。密码永远不会回显，也读不回界面。";
        Grid.SetRow(_sharePwd, 1); Grid.SetColumn(_sharePwd, 1); g.Children.Add(_sharePwd);

        var btns = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
        var btnSave = MakeButton("测试并保存到本机",
            ChromePalette.HexOf(ChromePalette.PrimaryLight, "#E9EFF9"),
            ChromePalette.HexOf(ChromePalette.PrimaryBorder, "#C2D2E9"));
        btnSave.ToolTip = "先断开这台主机的旧会话，再把账号密码写进 Windows 凭据管理器，最后实测一次目录能不能读、status/ 能不能写。";
        btnSave.Click += (_, _) => SaveShareCredentialAsync(probe: true);

        var btnClear = MakeButton("清除本机凭据", "#F3F4F6", "#C7CFDA");
        btnClear.ToolTip = "把本机保存的这台主机的访问凭据删掉。删了之后需要密码的共享就进不去了。";
        btnClear.Click += (_, _) => ClearShareCredential();

        var btnExport = MakeButton("导出凭据文件…", "#F3F4F6", "#C7CFDA");
        btnExport.ToolTip = "配好一台机器后导出成一个小文件，用 U 盘拷到其余教室机一键导入，不用挨台手输密码。";
        btnExport.Click += (_, _) => ExportShareCredential();

        var btnImport = MakeButton("导入凭据文件…", "#F3F4F6", "#C7CFDA");
        btnImport.ToolTip = "选别的机器导出的 .cbauth 文件，输入导出时设的口令，直接写进本机凭据管理器。";
        btnImport.Click += (_, _) => ImportShareCredential();

        btns.Children.Add(btnSave);
        btns.Children.Add(btnClear);
        btns.Children.Add(btnExport);
        btns.Children.Add(btnImport);
        Grid.SetRow(btns, 2); Grid.SetColumn(btns, 0); Grid.SetColumnSpan(btns, 2); g.Children.Add(btns);

        _shareState.FontSize = 12;
        _shareState.TextWrapping = TextWrapping.Wrap;
        _shareState.LineHeight = 18;
        _shareState.Foreground = System.Windows.Media.Brushes.Gray;
        _shareState.Margin = new Thickness(0, 2, 0, 4);
        Grid.SetRow(_shareState, 3); Grid.SetColumn(_shareState, 0); Grid.SetColumnSpan(_shareState, 2);
        g.Children.Add(_shareState);

        _sharePanel.Children.Add(g);
    }

    /// <summary>
    /// 路径变了就把账号框刷新成「新主机在本机已存的账号」，并清空密码框。
    /// <para>★ 必须清空密码：A 主机填的密码被顺手存到 B 主机上，是这类工具最典型的误操作。</para>
    /// </summary>
    void ReloadShareUserForPath()
    {
        var host = ShareHost();
        _shareUser.Text = host.Length == 0 ? "" : (SmbCredential.ReadUser(host) ?? "");
        _sharePwd.Password = "";
        RefreshShareState();
    }

    void RefreshShareState()
    {
        var host = ShareHost();
        if (host.Length == 0)
        {
            _shareState.Text = "";
            return;
        }

        var saved = SmbCredential.ReadUser(host);
        _shareState.Text = saved == null
            ? $"本机还没有保存 {host} 的访问凭据。共享要密码的话，填好账号密码后点「测试并保存到本机」。"
            : $"本机已保存 {host} 的凭据（账号 {saved}）。只想测试的话，密码框留空直接点「测试并保存到本机」也行。";
    }

    /// <summary>界面上填了、但还没落到凭据管理器的东西。关窗前用它提醒，避免「以为保存了其实没生效」。</summary>
    bool HasPendingCredential()
    {
        var host = ShareHost();
        if (host.Length == 0) return false;

        if ((_sharePwd.Password ?? "").Length > 0) return true;   // 输了密码 = 一定还没落盘

        var typed = _shareUser.Text.Trim();
        var saved = SmbCredential.ReadUser(host);
        return typed.Length > 0 && !string.Equals(typed, saved ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把界面上的账号密码写进本机凭据管理器，可选再实测一次。
    /// <returns>true = 凭据可用（或本来就不需要改、只测了连通性）。</returns>
    /// </summary>
    async System.Threading.Tasks.Task<bool> SaveShareCredentialAsync(bool probe)
    {
        if (_shareBusy) return false;

        var host = ShareHost();
        var unc = _folder.Text.Trim().Trim('"');
        if (host.Length == 0)
        {
            _shareState.Text = "✘ 先把「共享路径」填成 \\\\主机\\共享 的样子。";
            return false;
        }

        var user = _shareUser.Text.Trim();
        var pwd = _sharePwd.Password ?? "";
        var saved = SmbCredential.ReadUser(host);
        bool changed = pwd.Length > 0 || !string.Equals(user, saved ?? "", StringComparison.OrdinalIgnoreCase);

        if (changed)
        {
            if (user.Length == 0)
            {
                _shareState.Text = "✘ 账号不能为空。要改用当前 Windows 身份访问，就把账号密码两栏都清空，再点「清除本机凭据」。";
                return false;
            }
            if (pwd.Length == 0)
            {
                // 不拿新账号去试旧密码：那会得到 1326，然后人以为是账号错了
                _shareState.Text = "✘ 换了账号就要一起填密码。密码框留空的含义是「沿用本机已存的密码」，不会套到新账号上。";
                return false;
            }
        }

        _shareBusy = true;
        _shareState.Text = "正在保存凭据并实测…（共享盘慢的时候要等一会儿，界面不会卡）";
        try
        {
            var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
            {
                // ★ 换身份前必须先断旧会话：凭据管理器里的条目改了，已建立的 SMB 会话仍挂在旧账号上。
                //   不先断，测出来的是旧账号的结果，会让人以为新账号已经配好了。
                SmbCredential.DisconnectHost(host);
                if (changed) SmbCredential.Write(host, user, pwd);
                return probe ? ProbeUpdateShare(unc) : (true, "");
            });

            // 只有真的连通了才清空密码框：没通的话把密码留着，用户改完路径/账号可以直接重试，
            // 不用再敲一遍（凭据其实已经写进去了，他只是还没验证成功）
            if (ok)
            {
                _sharePwd.Password = "";
                _shareUser.Text = SmbCredential.ReadUser(host) ?? user;
                RefreshShareState();
            }

            if (msg.Length > 0) _shareState.Text = (ok ? "✔ " : "✘ ") + msg;
            else if (changed && ok) _shareState.Text = "✔ 已写入本机凭据管理器（账号 " + user + "）。";

            return ok;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // CredWrite 的失败几乎都是权限：普通用户不能写「本机」级凭据的极端情况，或策略禁用凭据存储
            _shareState.Text = "✘ 写不进 Windows 凭据管理器：" + SmbCredential.Explain(ex.NativeErrorCode)
                             + "\n（错误码 " + ex.NativeErrorCode + "）";
            return false;
        }
        catch (Exception ex)
        {
            _shareState.Text = "✘ 保存凭据失败：" + ex.Message;
            return false;
        }
        finally { _shareBusy = false; }
    }

    /// <summary>
    /// 探一次「更新源目录」。不复用 <c>SmbCredential.Probe</c> 的文案（那套是按「放课表 Excel」写的），
    /// 但复用它把「无权限 / 路径不存在 / 网络不通」分开报的能力。
    /// </summary>
    static (bool Ok, string Msg) ProbeUpdateShare(string dir)
    {
        var (ok, msg, _, _) = SmbCredential.Probe(dir);
        if (!ok) return (false, msg);

        var sb = new System.Text.StringBuilder();
        bool hasMan = System.IO.File.Exists(System.IO.Path.Combine(dir, FeedSourceFactory.ManifestName));
        bool hasPkg = System.IO.File.Exists(System.IO.Path.Combine(dir, FeedSourceFactory.PackageName));

        if (hasMan && hasPkg) sb.Append("凭据可用，已读到 manifest.json 与 data.cbpack。");
        else if (hasMan) sb.Append("凭据可用，有 manifest.json 但没看到 data.cbpack（包可能传到一半）。");
        else sb.Append("凭据可用，不过这个目录里还没有 manifest.json（还没人往这里发布过）。");

        // ★ 教室机不只是读：它还要往 status/ 写「已应用」回执。
        //   只读账号在读这一步完全通过，问题要到几小时后「发布机看不到回执」才暴露，所以这里主动测一次写。
        var stDir = System.IO.Path.Combine(dir, FeedSourceFactory.StatusDir);
        if (System.IO.Directory.Exists(stDir))
        {
            try
            {
                var tmp = System.IO.Path.Combine(stDir, "_写入测试_" + Guid.NewGuid().ToString("N")[..6] + ".tmp");
                using (var fs = new System.IO.FileStream(tmp, System.IO.FileMode.CreateNew,
                           System.IO.FileAccess.Write, System.IO.FileShare.None))
                    fs.WriteByte(0x20);
                System.IO.File.Delete(tmp);
                sb.Append("\n回执目录 status/ 可写，这台机器能把「已应用」写回去。");
            }
            catch (UnauthorizedAccessException)
            {
                sb.Append("\n⚠ 回执目录 status/ 写不进去。只读账号会「收得到更新、却永远报不回已应用」——"
                        + "到共享上给这个账号「修改」权限，或者单独放开 status/ 目录。");
            }
            catch (Exception ex)
            {
                sb.Append("\n回执目录 status/ 写入测试失败：" + ex.Message);
            }
        }
        else
        {
            sb.Append("\n还没有 status/ 目录：本机第一次同步后会自己建（账号没有建目录权限的话，回执照样写不出去）。");
        }

        return (true, sb.ToString());
    }

    void ClearShareCredential()
    {
        var host = ShareHost();
        if (host.Length == 0) { _shareState.Text = "✘ 先把「共享路径」填成 \\\\主机\\共享 的样子。"; return; }

        if (SmbCredential.ReadUser(host) == null)
        {
            _shareState.Text = "本机本来就没有 " + host + " 的凭据。";
            _shareUser.Text = "";
            _sharePwd.Password = "";
            return;
        }

        var r = MessageBox.Show(this,
            "要把本机保存的 " + host + " 访问凭据删掉吗？\n\n"
            + "删掉之后，如果这个共享需要密码，本机就再也拉不到更新了（改回用当前 Windows 身份访问）。",
            "删除共享凭据", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (r != MessageBoxResult.OK) return;

        SmbCredential.Delete(host);
        SmbCredential.DisconnectHost(host);
        _shareUser.Text = "";
        _sharePwd.Password = "";
        RefreshShareState();
        _shareState.Text = "已删除本机 " + host + " 的访问凭据。";
    }

    void ExportShareCredential()
    {
        var host = ShareHost();
        if (host.Length == 0) { _shareState.Text = "✘ 先把「共享路径」填成 \\\\主机\\共享 的样子。"; return; }

        var user = _shareUser.Text.Trim();
        var pwd = _sharePwd.Password ?? "";

        // 界面上没填全，就退回「本机已存的那份」——最常用的场景就是配好之后直接导出给别的机器
        if (user.Length == 0 || pwd.Length == 0)
        {
            var saved = SmbCredential.Read(host);
            if (saved == null)
            {
                _shareState.Text = "✘ 本机没有可导出的凭据。先在「共享账号 / 共享密码」里填一次并保存，再来导出。";
                return;
            }
            user = saved.Value.User;
            pwd = saved.Value.Password;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出共享访问凭据",
            FileName = "共享凭据_" + host + ShareCredentialFile.Ext,
            Filter = ShareCredentialFile.SaveFilter,
            DefaultExt = ShareCredentialFile.Ext.TrimStart('.'),
            AddExtension = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var ask = new ShareCredentialPassWindow(
            "给导出文件设个口令",
            "凭据文件里含有 " + host + " 的登录密码（账号 " + user + "），所以要加密。\n"
            + "导入时输同一个口令即可。口令要自己记牢 —— 忘了只能重新导出一份。",
            allowEmpty: true) { Owner = this };
        if (ask.ShowDialog() != true) return;

        var p = new ShareCredentialFile.Payload { Host = host, User = user, Password = pwd };
        var (ok, msg) = ShareCredentialFile.Save(dlg.FileName, p, ask.Passphrase ?? "");
        _shareState.Text = (ok ? "✔ " : "✘ ") + msg;
    }

    void ImportShareCredential()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入共享访问凭据",
            Filter = ShareCredentialFile.OpenFilter,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var ask = new ShareCredentialPassWindow(
            "输入凭据文件的口令",
            "输入当初导出这个文件时设的口令。没设口令的直接点确定。",
            allowEmpty: true) { Owner = this };
        if (ask.ShowDialog() != true) return;

        var (ok, msg, data) = ShareCredentialFile.Load(dlg.FileName, ask.Passphrase ?? "");
        if (!ok || data == null) { _shareState.Text = "✘ " + msg; return; }

        var r = MessageBox.Show(this,
            "这个文件里是：\n\n主机：" + data.Host + "\n账号：" + data.User + "\n导出时间：" + data.CreatedAt
            + "\n\n要把它写进本机的 Windows 凭据管理器吗？（同主机上已存的凭据会被覆盖）",
            "导入共享凭据", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;

        try
        {
            SmbCredential.DisconnectHost(data.Host);
            SmbCredential.Write(data.Host, data.User, data.Password);
        }
        catch (Exception ex)
        {
            _shareState.Text = "✘ 写入本机凭据失败：" + ex.Message;
            return;
        }

        // 当前路径若不是这台主机，只提醒、不替用户改共享名：改主机不改共享名会拼出一个不存在的路径
        var cur = ShareHost();
        _shareUser.Text = data.User;
        _sharePwd.Password = "";
        RefreshShareState();

        var note = "✔ 已导入 " + data.Host + " 的凭据（账号 " + data.User + "）。";
        if (cur.Length > 0 && !string.Equals(cur, data.Host, StringComparison.OrdinalIgnoreCase))
            note += "\n⚠ 注意：现在「共享路径」指向的是 " + cur + "，凭据是按 " + data.Host
                  + " 存的，两者不是同一台机器 —— 路径要不要改由你决定。";

        _shareState.Text = note;
    }

    void Load()
    {
        var kind = (_s.UpdateSourceKind ?? "Off").ToLowerInvariant();
        foreach (ComboBoxItem it in _kind.Items)
        {
            if (string.Equals((string?)it.Tag, kind == "folder" ? "Folder" : kind == "ftp" ? "Ftp" : "Off",
                    StringComparison.OrdinalIgnoreCase))
            {
                _kind.SelectedItem = it;
                break;
            }
        }
        if (_kind.SelectedItem == null) _kind.SelectedIndex = 0;

        _folder.Text = _s.UpdateFolderPath ?? "";
        _ftpUrl.Text = _s.UpdateFtpUrl ?? "";
        _ftpUser.Text = _s.UpdateFtpUser ?? "";
        _ftpPwd.Password = _s.UpdateFtpPassword ?? "";
        _interval.Text = _s.UpdateIntervalMinutes.ToString();
        _delay.Text = _s.UpdateStartupDelaySeconds.ToString();
        _confirm.IsChecked = _s.UpdateConfirmBeforeApply;
        _publish.IsChecked = _s.PublishEnabled;
        _autoPub.IsChecked = _s.AutoPublishOnSourceChange;
        _sourceDir.Text = _s.PublishSourcePath ?? "";

        _openedOverwrite = _s.OverwriteManualOverrides;
        _rbOverwrite.IsChecked = _openedOverwrite;
        _rbKeep.IsChecked = !_openedOverwrite;

        SyncVisibility();
        ApplyRoleRestrictions();
    }

    /// <summary>
    /// 非管理员（但拥有自动更新设置权限）打开时，禁用「发布机」身份及其专属项。
    /// <para>★ 需求三：所有角色都能改本机更新来源（共享文件夹 / FTP），否则教室机改了路径就收不到更新；
    /// 但"发布机"一旦在教室机上被打开，那台机器也会往数据源写数据、影响 30 台机器，所以恒只给管理员。</para>
    /// </summary>
    void ApplyRoleRestrictions()
    {
        if (UserSession.IsAdmin) return;

        _roleNote.Visibility = Visibility.Visible;

        _publish.IsEnabled = false;
        _publish.ToolTip = "只有管理员可以开关「发布机」身份。";

        // 发布机专属项一并禁用，防止切换发布机时误改这些
        _sourceDir.IsEnabled = false;
        _autoPub.IsEnabled = false;
        _rbKeep.IsEnabled = false;
        _rbOverwrite.IsEnabled = false;
    }

    /// <summary>选一个文件夹填进「发布源目录」。</summary>
    async void BrowseSourceDir()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择存课表 Excel 的文件夹（可以是共享目录）",
            Multiselect = false
        };

        // 粘过来的路径常带双引号（资源管理器「复制路径」的默认行为），先剥掉再判存在
        // ★ r160：这里填的往往是 UNC 共享路径，不可达时 Directory.Exists 会卡几十秒；
        //   以前直接在 UI 线程判 —— 点「浏览…」窗口就假死。改到后台判，判不出来就不预设起始目录。
        var cur = _sourceDir.Text.Trim().Trim('"');
        if (cur.Length > 0)
        {
            bool usable = await System.Threading.Tasks.Task.Run(() =>
            {
                try { return System.IO.Directory.Exists(cur); } catch { return false; }
            });
            if (usable) dlg.InitialDirectory = cur;
        }

        if (dlg.ShowDialog(this) != true) return;
        _sourceDir.Text = dlg.FolderName;
    }

    string SelectedKind()
    {
        return _kind.SelectedItem is ComboBoxItem it ? (string?)it.Tag ?? "Off" : "Off";
    }

    void SyncVisibility()
    {
        bool folder = SelectedKind() == "Folder";
        bool ftp = SelectedKind() == "Ftp";

        // 标签也要一起隐藏，否则会留下两行空标签（行高是 Auto，控件隐藏了标签还占位）
        foreach (var c in new FrameworkElement[] { _folder, _folderLabel }) c.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
        foreach (var c in new FrameworkElement[] { _ftpUrl, _ftpLabel, _ftpUser, _ftpUserLabel, _ftpPwd, _ftpPwdLabel })
            c.Visibility = ftp ? Visibility.Visible : Visibility.Collapsed;

        // r241：共享账号那几行只在「共享文件夹 + \\主机\共享」时才出现。
        // 本地盘 / U 盘（F:\课表）没有凭据这回事，露出来只会让人以为填了才生效。
        _sharePanel.Visibility = IsUncFolder() ? Visibility.Visible : Visibility.Collapsed;

        bool pub = _publish.IsChecked == true;
        foreach (var c in new FrameworkElement[] { _sourceDir, _sourceLabel, _autoPub, _autoPubLabel, _policyPanel, _policyLabel })
            c.Visibility = pub ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 落盘。返回 false = 用户在策略确认框里点了取消，调用方应中止。
    /// </summary>
    bool Save(bool confirm = true)
    {
        // ★ 首次把策略切到「覆盖」必须二次确认：这一步会让各教室机老师的手工调课失效，
        //   属于"一次点击影响 30 台机器"的操作，不确认太容易误开。
        bool isPublisher = _publish.IsChecked == true;
        bool wantOverwrite = _rbOverwrite.IsChecked == true;

        if (confirm && isPublisher && wantOverwrite && !_openedOverwrite)
        {
            var r = MessageBox.Show(
                "开启后，各教室机上老师自己拖的调课，会在它们下一次同步时被停用。\n\n"
                + "记录不会被删除，仍可在「数据管理 → 恢复被主机停用的本机调课」里复活；"
                + "长期改课（basePatch）不受影响。\n\n"
                + "确定要开启吗？",
                "确认同步策略", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return false;
        }

        _s.UpdateSourceKind = SelectedKind();
        _s.UpdateFolderPath = _folder.Text.Trim();
        _s.UpdateFtpUrl = _ftpUrl.Text.Trim();
        _s.UpdateFtpUser = _ftpUser.Text.Trim();
        _s.UpdateFtpPassword = _ftpPwd.Password;
        // 与运行期定时器共用同一份区间常量：存下去的值就是真实生效的值，不再"设 3 实际按 5 跑"
        _s.UpdateIntervalMinutes = int.TryParse(_interval.Text.Trim(), out var m)
            ? Math.Clamp(m, AppSettings.MinUpdateIntervalMinutes, AppSettings.MaxUpdateIntervalMinutes)
            : 30;
        _s.UpdateStartupDelaySeconds = int.TryParse(_delay.Text.Trim(), out var d) ? Math.Max(0, Math.Min(600, d)) : 30;
        _s.UpdateConfirmBeforeApply = _confirm.IsChecked == true;
        _s.PublishEnabled = isPublisher;
        _s.AutoPublishOnSourceChange = _autoPub.IsChecked == true;
        // 剥掉双引号：从资源管理器「复制路径」粘过来的串默认带引号，
        // 不剥的话 Directory.Exists 判 false，报的却是"发布源目录不存在"，很难联想到引号上。
        _s.PublishSourcePath = _sourceDir.Text.Trim().Trim('"');

        // ★ 只有发布机才写策略。教室机这份值仅作显示，实际生效的是包里下发的策略，
        //   若这里也写，就会出现"本机设置"和"包策略"两个真相互相覆盖。
        if (isPublisher) _s.OverwriteManualOverrides = wantOverwrite;

        _s.AutoUpdateEnabled = SelectedKind() != "Off";

        // 发布源目录留空时，自动推出一个默认：数据源目录同级的 source
        if (_s.PublishEnabled && string.IsNullOrWhiteSpace(_s.PublishSourcePath))
        {
            if (SelectedKind() == "Folder" && !string.IsNullOrWhiteSpace(_s.UpdateFolderPath))
                _s.PublishSourcePath = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(_s.UpdateFolderPath.TrimEnd('\\', '/')) ?? "",
                    "source");
        }

        Store.SaveSettings(_s);
        _openedOverwrite = _s.OverwriteManualOverrides;
        return true;
    }

    async void SaveAndClose()
    {
        if (!Save()) return;   // 用户在确认框里点了取消

        // ★ r241：填了共享账号/密码却没点「测试并保存到本机」，这一栏其实没生效。
        //   不提醒的话，用户会以为已经配好，然后在"拉不到更新"上折腾半天。
        if (IsUncFolder() && HasPendingCredential())
        {
            var r = MessageBox.Show(this,
                "共享账号 / 密码填了，但还没保存到本机的 Windows 凭据管理器 —— 现在关掉这一栏不会生效。\n\n"
                + "要现在保存吗？（选「否」= 这次不保存，只留设置）",
                "共享凭据还没保存", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.Yes && !await SaveShareCredentialAsync(probe: true)) return;   // 保存失败就别关窗
        }

        DialogResult = true;
        Close();
    }

    bool _testing;

    async void TestConnection()
    {
        if (_testing) return;
        Save(confirm: false);     // 先落盘，保证测试用的是当前填写值（测试连接不必弹策略确认）

        // r241：UNC 共享先单独探一次，把「密码/权限不对」和「路径不存在」分开。
        // FolderFeedSource.Test() 对这两种情况都只说「目录不存在或无权访问」，
        // 现场拿到这句话无从判断是该改密码还是该改共享名。
        string shareNote = "";
        if (IsUncFolder())
        {
            var unc = _folder.Text.Trim().Trim('"');
            _testing = true;
            _status.Text = "正在探测共享目录…（共享盘慢的时候要等一会儿）";
            try
            {
                var pr = await System.Threading.Tasks.Task.Run(() => ProbeUpdateShare(unc));
                if (!pr.Ok) { _status.Text = "✘ " + pr.Msg; return; }
                shareNote = pr.Msg;
            }
            finally { _testing = false; }
        }

        var src = FeedSourceFactory.Create(_s);
        if (src == null)
        {
            _status.Text = "还没选数据源，或地址为空。";
            return;
        }

        // ★ r154：SharePoint / FTP 不通时这一步能卡几十秒，绝不能在 UI 线程等
        _testing = true;
        _status.Text = "正在测试…（共享盘 / FTP 慢的时候要等一会儿，界面不会卡）";
        try
        {
            var s = _s;
            var (ok, msg, checkOk, checkMsg) = await System.Threading.Tasks.Task.Run(() =>
            {
                var res = src.Test();
                string cm = "";
                bool co = false;
                if (res.Ok)
                {
                    var chk = UpdateService.Check(src, s);
                    cm = chk.Message;
                    co = chk.Ok;
                }
                return (res.Ok, res.Message, co, cm);
            });

            _status.Text = (ok ? "✔ " : "✘ ") + msg;
            if (ok && checkMsg.Length > 0) _status.Text += "\n　" + checkMsg;
            if (ok && shareNote.Length > 0) _status.Text += "\n　" + shareNote;
        }
        catch (Exception ex)
        {
            _status.Text = "✘ 测试失败：" + ex.Message;
        }
        finally { _testing = false; }
    }
}
