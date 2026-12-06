using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>本机资料管理窗：目录筛选 + 搜索 + 导入副本 + 打开 + 索引维护。</summary>
public partial class ResourceManagerWindow : Window
{
    private sealed class FileRow
    {
        public ResourceItem Source { get; set; } = new();
        public string Name => Source.Name;
        public string Ext => Source.Ext.ToUpperInvariant();
        public string Detail => Source.FolderKey + " · "
            + (Source.SizeBytes / 1024.0).ToString("0.#") + " KB"
            + " · " + Source.ImportedAt.ToString("MM-dd") + " 导入"
            + (string.IsNullOrWhiteSpace(Source.Note) ? "" : " · " + Source.Note);
    }

    const string FolderFormat = "ClassBulletin.ResourceFolder";

    private ResourceLibrary _lib = new();
    private string? _folderPrefix;
    private TreeViewItem? _dragFolderNode;
    private System.Windows.Point _folderDragStart;
    private bool _folderDragging;

    // ---- 目录树多选 / 展开态记忆 ----
    // 需求：一次选中多个目录做移动 / 删除；增删改名之后别把整棵树折叠回去。
    private readonly List<string> _folderSelection = new();
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);
    private string? _selAnchor;
    private bool _syncingFolderSelection;

    public ResourceManagerWindow()
    {
        InitializeComponent();
        RestoreFolderPaneWidth();
        // 树本身也挂一个右键菜单：右键点在树下面的空白处 = 对整个资料库操作（管顶层目录 / 新建顶层目录）
        FolderTree.ContextMenu = BuildTopFolderMenu();
        Reload();
        GlassChrome.Prepare(this);
        // 打开窗口时静默和硬盘核一次：有差异只在目录框底部提示，不弹框、不改任何东西。
        // 放到 Loaded 之后再扫 —— 资料放在网盘 / 共享盘时扫盘可能要一会儿，窗口得先出来。
        Loaded += (_, _) =>
        {
            if (App.IsDiagnostic) return;
            Dispatcher.BeginInvoke(new Action(AutoCheckDisk), System.Windows.Threading.DispatcherPriority.Background);
        };
    }

    // ---- 与硬盘核对（手动「核对」按钮 + 打开时静默提示）----

    private ResourceSyncDiff? _lastDiff;

    /// <summary>诊断时置 true：所有提示只记账不弹框，免得把自动化卡死。</summary>
    internal bool DiagSilent;
    internal readonly List<string> DiagMessages = new();

    private void Notify(string text, string title, MessageBoxImage icon = MessageBoxImage.Information)
    {
        if (DiagSilent) { DiagMessages.Add(text); return; }
        MessageBox.Show(text, title, MessageBoxButton.OK, icon);
    }

    /// <summary>打开窗口时静默核一次：只更新提示条，不弹框、不改任何东西。</summary>
    private void AutoCheckDisk()
    {
        try
        {
            _lastDiff = ResourceLibraryService.ScanDisk(_lib);
            ShowDiffHint(_lastDiff);
        }
        catch { /* 扫描失败不该拦住窗口打开 */ }
    }

    /// <summary>把差异写进目录框底部那一行；没差异就收起来。</summary>
    private void ShowDiffHint(ResourceSyncDiff? diff)
    {
        if (PanFolderDiff == null) return;
        bool any = diff != null && !diff.IsEmpty;
        PanFolderDiff.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any || diff == null) return;

        var parts = new List<string>();
        if (diff.NewFolders.Count > 0) parts.Add("新增 " + diff.NewFolders.Count + " 个文件夹");
        if (diff.NewFiles.Count > 0) parts.Add(diff.NewFiles.Count + " 份新文件");
        if (diff.GoneFolders.Count > 0) parts.Add("少了 " + diff.GoneFolders.Count + " 个目录");
        if (diff.MissingFiles.Count > 0) parts.Add(diff.MissingFiles.Count + " 份副本丢失");
        TxtFolderDiff.Text = "硬盘和资料库不一致：" + string.Join("、", parts) + "。";

        BtnCollectFiles.Visibility = diff.NewFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnCollectFiles.Content = "一键收编 " + diff.NewFiles.Count + " 份";
    }

    /// <summary>「核对」按钮：重新扫一遍，有差异就开对话框，勾哪条改哪条。</summary>
    private void BtnRefreshFolders_Click(object sender, RoutedEventArgs e)
    {
        ResourceSyncDiff diff;
        try { diff = ResourceLibraryService.ScanDisk(_lib); }
        catch (Exception ex)
        {
            Notify("扫描资料目录失败：" + ex.Message, "与硬盘核对", MessageBoxImage.Error);
            return;
        }
        _lastDiff = diff;
        if (diff.IsEmpty)
        {
            ShowDiffHint(diff);
            Notify("核对完成：目录树和资料索引都跟硬盘一致。", "与硬盘核对");
            return;
        }
        var dlg = new ResourceSyncWindow(diff) { Owner = this };
        if (dlg.ShowDialog() != true) { ShowDiffHint(diff); return; }
        ApplySyncChoice(diff, dlg);
    }

    /// <summary>按用户勾选的项应用差异。★ 不勾的一律不动，任何情况下都不删硬盘上的东西。</summary>
    private void ApplySyncChoice(ResourceSyncDiff diff, ResourceSyncWindow dlg)
    {
        var lines = new List<string>();
        int changed = 0;
        if (dlg.ApplyAddFolders && diff.NewFolders.Count > 0)
        {
            int n = ResourceLibraryService.AdoptDiskFolders(_lib, diff.NewFolders);
            changed += n;
            lines.Add("把 " + n + " 个新文件夹加入目录树。");
        }
        if (dlg.ApplyCollectFiles && diff.NewFiles.Count > 0)
        {
            int added = ResourceLibraryService.AdoptDiskFiles(_lib, diff.NewFiles, out var errors, out var skipped);
            changed += added;
            lines.Add("收编 " + added + " 份文件（只登记，不复制）"
                      + (skipped.Count > 0 ? "，跳过 " + skipped.Count + " 份已登记过的" : "") + "。");
            if (errors.Count > 0)
            {
                lines.Add("有 " + errors.Count + " 份没收进来：");
                lines.AddRange(errors.Take(4));
            }
        }
        if (dlg.ApplyForgetFolders && diff.GoneFolders.Count > 0)
        {
            int n = ResourceLibraryService.ForgetFolders(_lib, diff.GoneFolders);
            changed += n;
            lines.Add("从目录树里移除 " + n + " 个硬盘上已不存在的目录（资料没动）。");
        }
        if (dlg.ApplyDropMissing && diff.MissingFiles.Count > 0)
        {
            int n = ResourceLibraryService.RemoveIndexMany(_lib, diff.MissingFiles.Select(x => x.Id),
                alsoDeleteFile: false, out _);
            changed += n;
            lines.Add("把 " + n + " 份「副本已丢失」的资料移出索引。");
        }
        if (changed > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        AutoCheckDisk();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            Notify("已处理，但保存索引失败：" + Store.LastWriteError, "与硬盘核对", MessageBoxImage.Error);
            return;
        }
        Notify(lines.Count == 0 ? "没有勾选任何一项，什么都没改。" : string.Join("\n", lines), "与硬盘核对");
    }

    /// <summary>「一键收编」：把硬盘上多出来的文件登记进资料库（不复制、不动硬盘）。</summary>
    private void BtnCollectFiles_Click(object sender, RoutedEventArgs e)
    {
        var diff = _lastDiff ?? ResourceLibraryService.ScanDisk(_lib);
        if (diff.NewFiles.Count == 0) { AutoCheckDisk(); return; }
        if (!DiagSilent
            && MessageBox.Show("把硬盘上多出来的 " + diff.NewFiles.Count + " 份文件按它们在资料目录里的位置登记进来？\n\n"
                + "只登记索引，不复制、不移动硬盘上的文件；标签先留空，之后可以补。",
                "一键收编", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
               != MessageBoxResult.Yes) return;

        int added = ResourceLibraryService.AdoptDiskFiles(_lib, diff.NewFiles, out var errors, out var skipped);
        if (added > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        AutoCheckDisk();

        var lines = new List<string> { "已收编 " + added + " 份文件。"
            + (skipped.Count > 0 ? "跳过 " + skipped.Count + " 份已登记过的。" : "") };
        if (errors.Count > 0)
        {
            lines.Add("有 " + errors.Count + " 份没收进来：");
            lines.AddRange(errors.Take(6));
        }
        Notify(string.Join("\n", lines), "一键收编", errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ---- 诊断钩子 ----
    internal void DiagCheckDisk() { _lastDiff = ResourceLibraryService.ScanDisk(_lib); ShowDiffHint(_lastDiff); }
    internal bool DiagDiffHintVisible => PanFolderDiff != null && PanFolderDiff.Visibility == Visibility.Visible;
    internal string DiagDiffHintText => TxtFolderDiff.Text ?? "";
    internal bool DiagCollectButtonVisible => BtnCollectFiles != null && BtnCollectFiles.Visibility == Visibility.Visible;
    internal ResourceSyncDiff? DiagLastDiff => _lastDiff;

    const double DefaultFolderPaneWidth = 230;
    const double MinFolderPaneWidth = 150;
    const double MaxFolderPaneWidth = 520;

    /// <summary>恢复上次拖出来的目录框宽度；没设过 / 坏值（含 NaN）一律回默认 230。</summary>
    private void RestoreFolderPaneWidth()
    {
        double w = DefaultFolderPaneWidth;
        try { w = NormalizePaneWidth(Store.LoadSettings().ResourcePaneWidth); }
        catch { /* 设置读不出来不该拦住窗口打开 */ }
        if (ColFolderPane != null) ColFolderPane.Width = new GridLength(w);
    }

    /// <summary>把存档里的宽度收进可用区间：0 / NaN / 离谱值都回默认，不让窗口一开就畸形。</summary>
    internal static double NormalizePaneWidth(double w)
        => double.IsNaN(w) || double.IsInfinity(w) || w < MinFolderPaneWidth || w > MaxFolderPaneWidth
            ? DefaultFolderPaneWidth : w;

    /// <summary>截图 / 诊断用：确认分隔条在、能拖。</summary>
    internal double DiagFolderPaneWidth => ColFolderPane?.Width.Value ?? 0;
    internal bool DiagHasFolderSplitter
        => FolderSplitter != null && ColFolderPane != null && ColFolderPane.MinWidth > 0 && ColFolderPane.MaxWidth > ColFolderPane.MinWidth;

    /// <summary>拖完分隔条顺手记住宽度。差值小于 2 像素不写盘，免得每次开窗都存一遍。</summary>
    private void FolderSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (ColFolderPane == null) return;
        double w = ColFolderPane.ActualWidth;
        if (double.IsNaN(w) || w < MinFolderPaneWidth) w = MinFolderPaneWidth;
        if (w > MaxFolderPaneWidth) w = MaxFolderPaneWidth;
        try
        {
            var st = Store.LoadSettings();
            if (Math.Abs(st.ResourcePaneWidth - w) < 2) return;
            st.ResourcePaneWidth = w;
            Store.SaveSettings(st);
        }
        catch { /* 存不下只是下次回到默认宽度，不影响本次使用 */ }
    }

    private void Reload()
    {
        _lib = Store.LoadResourceLibrary();
        // 老索引没有目录注册表：从资料反推一次并写回，空目录 / 拖动顺序才有地方存。
        if (ResourceLibraryService.EnsureFolders(_lib)) Store.SaveResourceLibrary(_lib);
        TxtRootPath.Text = ResourceLibraryService.Root;
        // 目录可能已经被删掉 / 改名：先剔掉幽灵选中，免得批量操作打在不存在的目录上
        var alive = new HashSet<string>(ResourceLibraryService.CollectFolderKeys(_lib), StringComparer.OrdinalIgnoreCase);
        _folderSelection.RemoveAll(k => !alive.Contains(k));
        BuildTree();
        ApplyFilter();
        ApplyFolderSelectionVisual();
    }

    private void BuildTree()
    {
        // ★ 重建前先把「哪些目录是展开的」记下来，重建后照原样展开。
        //   以前每次改名 / 新建 / 移动都把整棵树折回第一层，想接着改第二层还得再点开一次。
        foreach (var node in AllTreeItems(FolderTree.Items))
        {
            string k = node.Tag?.ToString() ?? "";
            if (k.Length == 0) continue;
            if (node.IsExpanded) _expandedKeys.Add(k); else _expandedKeys.Remove(k);
        }
        FolderTree.Items.Clear();
        // 用注册表顺序（含空目录、任意深度），不再只从资料键反推
        foreach (string key in ResourceLibraryService.CollectFolderKeys(_lib))
        {
            var parts = key.Split('|');
            TreeViewItem? parent = null;
            string prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                prefix = i == 0 ? parts[i] : prefix + "|" + parts[i];
                // 同一学科 / 年级下的多条资料要挂到同一个节点，不能每个 key 都新建一个根节点
                var siblings = parent == null ? FolderTree.Items : parent.Items;
                var node = siblings.OfType<TreeViewItem>()
                    .FirstOrDefault(x => string.Equals(x.Tag?.ToString(), prefix, StringComparison.OrdinalIgnoreCase));
                if (node == null)
                {
                    node = new TreeViewItem { Header = parts[i], Tag = prefix, AllowDrop = true };
                    // 悬停就告诉人这一层能不能直接放资料，免得点「导入文件」才被拦
                    node.ToolTip = ResourceLibraryService.AllowsFiles(_lib, prefix)
                        ? "这一层可以直接放资料"
                          + (ResourceLibraryService.HasFolderRule(_lib, prefix) ? "（手动打开的）" : "")
                        : "这一层只装子目录；右键勾「本层可放资料」就能直接放";
                    node.PreviewMouseLeftButtonDown += FolderNode_PreviewDown;
                    node.PreviewMouseRightButtonDown += FolderNode_PreviewRightDown;
                    node.MouseMove += FolderNode_MouseMove;
                    node.DragOver += FolderNode_DragOver;
                    node.Drop += FolderNode_Drop;
                    node.ContextMenu = BuildFolderMenu(prefix);
                    siblings.Add(node);
                }
                parent = node;
            }
        }

        // 恢复展开态：新建 / 改名 / 移动之后树不该塌回去，让人能接着往下操作
        foreach (var node in AllTreeItems(FolderTree.Items))
            if (_expandedKeys.Contains(node.Tag?.ToString() ?? "")) node.IsExpanded = true;
    }

    private static string FolderName(string? key)
    {
        string[] seg = ResourceLibraryService.TryFolderKey(key, out var s) ? s : Array.Empty<string>();
        return seg.Length == 0 ? "（目录）" : seg[^1];
    }

    private ContextMenu BuildFolderMenu(string key)
    {
        var menu = new ContextMenu();
        if (TryFindResource("AppContextMenuStyle") is Style menuStyle) menu.Style = menuStyle;
        Style? itemStyle = TryFindResource("AppMenuItemStyle") as Style;

        void Add(string header, RoutedEventHandler handler, string? tip = null)
        {
            var item = new MenuItem { Header = header };
            if (itemStyle != null) item.Style = itemStyle;
            if (!string.IsNullOrEmpty(tip)) item.ToolTip = tip;
            item.Click += handler;
            menu.Items.Add(item);
        }

        // 右键点在一批已选中的目录上 = 对这一批操作；否则只对它自己
        var targets = TargetsFor(key);
        bool many = targets.Count > 1;

        Add("在资源管理器中打开", (_, _) => OpenFolderInExplorer(key),
            "直接打开这个目录对应的物理文件夹（还没有就建出来）");
        menu.Items.Add(new Separator());
        if (!many)
        {
            Add("新建子目录…", (_, _) => CreateFolderUnder(key));
            Add("新建同级目录…", (_, _) => CreateSiblingFolder(key));
            Add("重命名…", (_, _) => RenameFolderNode(key));
        }
        else
        {
            Add("（已选中 " + targets.Count + " 个目录，批量操作用下面两项）", (_, _) => { });
        }
        Add(many ? "删除这 " + targets.Count + " 个目录…" : "删除目录…", (_, _) => DeleteFolderNodes(targets),
            "连里面的空子目录一起删；只要还有资料就拦住");
        Add(many ? "把这 " + targets.Count + " 个目录移动到…" : "移动到…", (_, _) => MoveFolderNodes(targets));
        // 深层的子目录也能「升」成一个顶层目录：班主任工作原来挂在综合资料下面，后来要独立出来
        if (many)
            Add("把这 " + targets.Count + " 个提升为顶层目录…", (_, _) => ConfirmMoveFolders(targets, null));
        else if ((key ?? "").Contains('|'))
            Add("提升为顶层目录…", (_, _) => ConfirmMoveFolder(key, null));

        if (!many)
        {
            // 「本层可放资料」：目录的一个属性，不是全局规则。
            // 勾上 = 这一层直接装文件；不勾 = 这一层只装子目录（默认 1–2 层就是不勾）。
            menu.Items.Add(new Separator());
            var allow = new MenuItem
            {
                Header = "本层可放资料",
                IsCheckable = true,
                IsChecked = ResourceLibraryService.AllowsFiles(_lib, key),
                ToolTip = "勾上：这一层可以直接放资料（例如「综合资料」这种一层就够的顶层目录）\n"
                        + "不勾：这一层只装子目录（教学资料的习惯：科目 / 年级 / 学期，往下才放）"
            };
            if (itemStyle != null) allow.Style = itemStyle;
            allow.Click += (_, _) => ToggleAllowFiles(key, allow.IsChecked);
            menu.Items.Add(allow);
        }
        return menu;
    }

    /// <summary>树空白处的右键菜单：对整个资料库的动作，跟「点某个目录」那套区分开。</summary>
    private ContextMenu BuildTopFolderMenu()
    {
        var menu = new ContextMenu();
        if (TryFindResource("AppContextMenuStyle") is Style menuStyle) menu.Style = menuStyle;
        Style? itemStyle = TryFindResource("AppMenuItemStyle") as Style;

        void Add(string header, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = header };
            if (itemStyle != null) item.Style = itemStyle;
            item.Click += handler;
            menu.Items.Add(item);
        }

        Add("管理顶层目录…", (_, _) => OpenTopManager());
        Add("新建顶层目录…", (_, _) => CreateFolderUnder(null));
        menu.Items.Add(new Separator());
        Add("展开全部", (_, _) => BtnExpandAll_Click(null, new RoutedEventArgs()));
        Add("折叠全部", (_, _) => BtnCollapseAll_Click(null, new RoutedEventArgs()));
        return menu;
    }

    private void BtnManageTop_Click(object sender, RoutedEventArgs e) => OpenTopManager();

    /// <summary>
    /// 打开「管理顶层目录」。它是共用同一个 <see cref="_lib"/> 的：合并 / 删除改完，这里重新加载一次就行。
    /// <para>★ 合并会把源目录整个并走，如果当时正看着那个目录，列表会变空 —— 所以选中项没了就把过滤清掉。</para>
    /// </summary>
    private void OpenTopManager()
    {
        var dlg = new TopFolderManagerWindow(_lib) { Owner = this };
        dlg.ShowDialog();
        if (!dlg.Changed) return;
        string? was = _folderPrefix;
        Reload();
        if (string.IsNullOrEmpty(was)) return;
        var alive = new HashSet<string>(ResourceLibraryService.CollectFolderKeys(_lib), StringComparer.OrdinalIgnoreCase);
        if (alive.Contains(was)) return;
        _folderPrefix = "";
        _folderSelection.Clear();
        TxtFolderKey.Text = "";
        UpdateFolderTargetHint();
        ApplyFilter();
    }

    /// <summary>当前右键菜单该作用在哪些目录上：点在选中批里 = 整批，点在别处 = 它自己。</summary>
    private List<string> TargetsFor(string key)
        => _folderSelection.Count > 1
           && _folderSelection.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            ? new List<string>(_folderSelection)
            : new List<string> { key };

    /// <summary>按目录键打开物理文件夹；目录只在注册表里没落盘时先建出来。</summary>
    private void OpenFolderInExplorer(string key)
    {
        try { ResourceLibraryService.OpenFolderByKey(key); }
        catch (Exception ex)
        {
            MessageBox.Show("打不开这个文件夹：" + ex.Message, "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>切换某一层的「本层可放资料」，落盘并刷新提示。</summary>
    private void ToggleAllowFiles(string key, bool on)
    {
        if (!ResourceLibraryService.SetAllowsFiles(_lib, key, on, out string error))
        {
            MessageBox.Show(error, "本层可放资料", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        SelectFolder(key);
        UpdateFolderTargetHint();
    }

    private void BtnAllowHere_Click(object sender, RoutedEventArgs e)
    {
        string key = (TxtFolderKey.Text ?? "").Trim();
        if (!ResourceLibraryService.TryFolderKey(key, out _)) return;
        ToggleAllowFiles(key, true);
    }

    /// <summary>导入目标不能放资料时，在导入区就地提示（不逼用户回右键菜单里找）。</summary>
    private void UpdateFolderTargetHint()
    {
        if (PanFolderWarn == null) return;
        string key = (TxtFolderKey.Text ?? "").Trim();
        bool ok = key.Length == 0 || ResourceLibraryService.AllowsFiles(_lib, key);
        PanFolderWarn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        if (!ok)
            TxtFolderWarn.Text = "「" + FolderName(key) + "」现在只装子目录，不能直接放资料。"
                + "点左边「本层可放资料」给它打开，或者换一个更深的目录。";
    }

    private void CreateFolderUnder(string? parentKey)
    {
        var dlg = new SimpleNameDialog(parentKey == null ? "新建顶层目录" : "新建子目录", "",
            parentKey == null ? "写一个大类名，例如「教学资料」" : "写下这一层的目录名") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!ResourceLibraryService.CreateSubfolder(_lib, parentKey, dlg.EnteredName,
                out string newKey, out string error))
        {
            MessageBox.Show(error, "新建子目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        SelectFolder(newKey);
    }

    /// <summary>在选中目录的同层再建一个目录；顶级节点（parentKey=null）就建一个新的顶级目录。</summary>
    private void CreateSiblingFolder(string key)
    {
        var dlg = new SimpleNameDialog("新建同级目录", "", "写下目录名，建在「" + FolderName(key) + "」旁边") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!ResourceLibraryService.CreateSubfolder(_lib, ParentKeyOf(key), dlg.EnteredName,
                out string newKey, out string error))
        {
            MessageBox.Show(error, "新建同级目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        SelectFolder(newKey);
    }

    /// <summary>只改这一层的目录名，里面的资料和子目录原地不动。</summary>
    private void RenameFolderNode(string key)
    {
        var dlg = new SimpleNameDialog("目录改名", FolderName(key),
            "改这一层的名字，里面的资料和子目录不动") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!ResourceLibraryService.RenameFolder(_lib, key, dlg.EnteredName,
                out string newKey, out string error))
        {
            MessageBox.Show(error, "目录改名", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        SelectFolder(newKey);
    }

    /// <summary>
    /// 删目录（可一次删多个）。空子目录一起删；只要哪个目录里还有资料，就把它挑出来不删、并说清原因。
    /// </summary>
    private void DeleteFolderNodes(List<string> keys)
    {
        // 先算清楚会发生什么：能删的、因为还有资料删不了的
        var deletable = new List<string>();
        var blocked = new List<string>();
        foreach (string k in keys.OrderBy(x => x.Count(c => c == '|')))
        {
            ResourceLibraryService.CountFolderContents(_lib, k, out int files, out int children);
            if (files > 0) blocked.Add("「" + k.Replace("|", " / ") + "」里还有 " + files + " 份资料");
            else deletable.Add(k);
        }
        if (deletable.Count == 0)
        {
            MessageBox.Show("这些目录里还有资料，不能直接删：\n" + string.Join("\n", blocked.Take(8))
                + "\n\n先把资料移走或删掉，再删目录。", "删除目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string what = deletable.Count == 1
            ? "删除目录「" + deletable[0].Replace("|", " / ") + "」"
            : "删除这 " + deletable.Count + " 个目录";
        var ask = MessageBox.Show(what + "？\n里面没有资料，连空子目录和磁盘上的空文件夹一起删掉。此操作不可撤销。"
            + (blocked.Count > 0 ? "\n\n另有 " + blocked.Count + " 个目录还有资料，这次不动它们。" : ""),
            "删除目录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (ask != MessageBoxResult.Yes) return;

        int done = ResourceLibraryService.DeleteFolders(_lib, deletable, out var failed);
        if (done > 0) Store.SaveResourceLibrary(_lib);
        _folderSelection.RemoveAll(k => !ResourceLibraryService.CollectFolderKeys(_lib)
            .Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase)));
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("目录已删，但保存索引失败：" + Store.LastWriteError, "删除目录",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var lines = new List<string> { "已删除 " + done + " 个目录。" };
        if (blocked.Count > 0) { lines.Add("没动（里面还有资料）："); lines.AddRange(blocked.Take(6)); }
        if (failed.Count > 0) { lines.Add("没删成："); lines.AddRange(failed.Take(6)); }
        MessageBox.Show(string.Join("\n", lines), "删除目录", MessageBoxButton.OK,
            blocked.Count + failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    /// <summary>把一个或多个目录移动到同一个父目录下（候选里已经排除了它们自己和自己的子孙）。</summary>
    private void MoveFolderNodes(List<string> keys)
    {
        var candidates = ResourceLibraryService.CollectFolderKeys(_lib)
            .Where(k => !keys.Any(s => ResourceLibraryService.IsSameOrUnder(k, s)))
            .ToList();
        var dlg = new ResourceFolderDialog(candidates, "") { Owner = this };
        dlg.Title = keys.Count > 1 ? "把这 " + keys.Count + " 个目录移动到…" : "移动目录到…";
        if (dlg.ShowDialog() != true) return;
        ConfirmMoveFolders(keys, dlg.FolderKey);
    }

    private void ConfirmMoveFolders(List<string> keys, string? toParentKey)
    {
        int files = 0;
        foreach (string k in keys) { ResourceLibraryService.CountFolderContents(_lib, k, out int f, out _); files += f; }
        string what = keys.Count == 1
            ? "「" + keys[0].Replace("|", " / ") + "」"
            : "这 " + keys.Count + " 个目录";
        string where = string.IsNullOrEmpty(toParentKey)
            ? "资料库根目录（变成顶层目录）"
            : "「" + toParentKey.Replace("|", " / ") + "」下面";
        var ask = MessageBox.Show("把" + what + (files > 0 ? "（含 " + files + " 份资料）" : "") + "移到" + where + "？\n"
            + "物理副本和索引会一起搬，挪不动的资料会留在原处并列出原因。", "移动目录",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (ask != MessageBoxResult.Yes) return;

        int done = ResourceLibraryService.MoveFolders(_lib, keys, toParentKey, out int movedFiles, out var errors);
        if (done > 0) Store.SaveResourceLibrary(_lib);
        // 选中跟着搬到新键上（搬失败的不存在了，Reload 会剔掉）
        string parentKey = (toParentKey ?? "").Trim();
        _folderSelection.Clear();
        foreach (string k in keys)
        {
            string last = k.Split('|')[^1];
            _folderSelection.Add(parentKey.Length == 0 ? last : parentKey + "|" + last);
        }
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("目录已移动，但保存索引失败：" + Store.LastWriteError, "移动目录",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var lines = new List<string>
        {
            done > 0 ? "已移动 " + done + " 个目录，跟着搬了 " + movedFiles + " 份资料。" : "没有目录被移动。"
        };
        if (errors.Count > 0) { lines.Add("没搬成 " + errors.Count + " 个："); lines.AddRange(errors.Take(6)); }
        MessageBox.Show(string.Join("\n", lines), "移动目录", MessageBoxButton.OK,
            errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private static string? ParentKeyOf(string key)
    {
        int p = key.LastIndexOf('|');
        return p < 0 ? null : key[..p];
    }

    private void ConfirmMoveFolder(string fromKey, string? toParentKey)
    {
        ResourceLibraryService.CountFolderContents(_lib, fromKey, out int files, out int children);
        string what = "「" + FolderName(fromKey) + "」" + (files > 0 ? "和里面的 " + files + " 份资料" : "")
            + (children > 0 ? "、" + children + " 个子目录" : "");
        string where = string.IsNullOrEmpty(toParentKey) ? "资料库根目录（变成一个顶层目录）" : "「" + FolderName(toParentKey) + "」下面";
        var ask = MessageBox.Show("把 " + what + " 移到" + where + "？\n"
            + "物理副本和索引会一起搬，挪不动的资料会留在原处并列出原因。", "移动目录",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (ask != MessageBoxResult.Yes) return;

        if (!ResourceLibraryService.MoveFolder(_lib, fromKey, toParentKey, out string error, out int moved))
        {
            MessageBox.Show(string.IsNullOrWhiteSpace(error) ? "这个目录挪不动。" : error,
                "移动目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            Reload();
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("目录已移动，但保存索引失败：" + Store.LastWriteError,
                "移动目录", MessageBoxButton.OK, MessageBoxImage.Error);
        else if (!string.IsNullOrWhiteSpace(error))
            MessageBox.Show(error, "移动目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        else
            MessageBox.Show("已移动目录，跟着搬了 " + moved + " 份资料。", "移动目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- 目录树拖动：中间落到节点里成为子目录，上下边缘只调同级顺序 ----

    private void FolderNode_PreviewDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || sender is not TreeViewItem node) return;
        _dragFolderNode = node;
        _folderDragStart = e.GetPosition(FolderTree);
        _folderDragging = false;

        // ★ 多选：Ctrl 点加一个 / 减一个，Shift 点选一段；不按修饰键就是单选。
        //   WPF 的 TreeView 只认单条选中，所以这里自己维护集合 + 手动把 IsSelected 摆好。
        string key = node.Tag?.ToString() ?? "";
        if (key.Length == 0) return;
        // 点的是左边那个展开三角：只该展开 / 折叠，不该顺带把文件列表和导入目录也切换过去
        if (IsInsideExpander(e.OriginalSource as DependencyObject)) return;
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) != 0)
        {
            if (!_folderSelection.Remove(key)) _folderSelection.Add(key);
            _selAnchor = key;
            ApplyFolderSelectionVisual();
            FollowFolder(key);
            e.Handled = true;          // 别让 TreeView 把其他选中项清掉
        }
        else if ((mods & ModifierKeys.Shift) != 0 && !string.IsNullOrEmpty(_selAnchor))
        {
            var order = AllTreeItems(FolderTree.Items).Select(x => x.Tag?.ToString() ?? "")
                .Where(k => k.Length > 0).ToList();
            int a = order.FindIndex(k => string.Equals(k, _selAnchor, StringComparison.OrdinalIgnoreCase));
            int b = order.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (a < 0 || b < 0) return;
            _folderSelection.Clear();
            for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) _folderSelection.Add(order[i]);
            ApplyFolderSelectionVisual();
            FollowFolder(key);
            e.Handled = true;
        }
        else
        {
            _folderSelection.Clear();
            _folderSelection.Add(key);
            _selAnchor = key;
            ApplyFolderSelectionVisual();
            // ★ 这里必须自己更新列表：ApplyFolderSelectionVisual 把这一条 IsSelected 置真时
            //   被 _syncingFolderSelection 挡掉了选中变化事件，而 WPF 那边「已经选中」也不会再发一次，
            //   不主动跟一下就会「点了没反应」（文件列表和导入目录框都不动）。
            FollowFolder(key);
        }
    }

    /// <summary>当前这次点击是不是落在 TreeViewItem 的展开三角上（那个 ToggleButton 名叫 Expander）。</summary>
    private static bool IsInsideExpander(DependencyObject? node)
    {
        while (node != null && node is not TreeViewItem)
        {
            if (node is System.Windows.Controls.Primitives.ToggleButton tb && tb.Name == "Expander") return true;
            DependencyObject? parent = null;
            try { parent = System.Windows.Media.VisualTreeHelper.GetParent(node); } catch { }
            parent ??= (node as FrameworkElement)?.Parent;
            node = parent;
        }
        return false;
    }

    /// <summary>把「当前看哪个目录」这件事统一到一处：过滤前缀 + 导入目录框 + 提示行 + 列表。</summary>
    private void FollowFolder(string key)
    {
        _folderPrefix = key;
        if (!string.IsNullOrWhiteSpace(key)) TxtFolderKey.Text = key;
        UpdateFolderTargetHint();
        ApplyFilter();
    }

    /// <summary>右键：点在没选中的目录上就改为只选它（否则菜单里的「删除这 N 个」会误伤别处），并重建菜单。</summary>
    private void FolderNode_PreviewRightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not TreeViewItem node) return;
        string key = node.Tag?.ToString() ?? "";
        if (key.Length == 0) return;
        if (!_folderSelection.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
        {
            _syncingFolderSelection = true;
            _folderSelection.Clear();
            _folderSelection.Add(key);
            _selAnchor = key;
            try { ApplyFolderSelectionVisual(); } finally { _syncingFolderSelection = false; }
            _folderPrefix = key;
            UpdateFolderTargetHint();
            ApplyFilter();
        }
        node.ContextMenu = BuildFolderMenu(key);   // 菜单标题要按当前选中数量生成
    }

    /// <summary>把多选状态画到树上：选中的那几条 IsSelected=true，其余 false。</summary>
    private void ApplyFolderSelectionVisual()
    {
        bool before = _syncingFolderSelection;
        _syncingFolderSelection = true;
        try
        {
            foreach (var node in AllTreeItems(FolderTree.Items))
            {
                string k = node.Tag?.ToString() ?? "";
                bool on = _folderSelection.Any(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase));
                if (node.IsSelected != on) node.IsSelected = on;
            }
        }
        finally { _syncingFolderSelection = before; }
    }

    /// <summary>诊断用：当前选中的目录数 / 选中集合。</summary>
    internal int DiagFolderSelectionCount => _folderSelection.Count;
    internal IReadOnlyList<string> DiagFolderSelection => _folderSelection;
    internal void DiagSelectFolders(params string[] keys)
    {
        _folderSelection.Clear();
        _folderSelection.AddRange(keys);
        _selAnchor = keys.Length > 0 ? keys[^1] : null;
        ApplyFolderSelectionVisual();
    }
    internal int DiagMenuTargetsFor(string key) => TargetsFor(key).Count;
    internal void DiagSetLibrary(ResourceLibrary lib)
    {
        _lib = lib;
        BuildTree();
        ApplyFilter();
    }
    internal void DiagRebuildTree() => BuildTree();
    internal bool DiagExpandFolder(string key)
    {
        foreach (var node in AllTreeItems(FolderTree.Items))
            if (string.Equals(node.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            {
                node.IsExpanded = true;
                return true;
            }
        return false;
    }
    internal bool DiagIsExpanded(string key)
        => AllTreeItems(FolderTree.Items)
            .FirstOrDefault(n => string.Equals(n.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            ?.IsExpanded == true;

    /// <summary>诊断用：像用户点了某个目录一样走一遍真实选中路径（会触发 SelectedItemChanged）。</summary>
    internal bool DiagClickFolder(string key)
    {
        foreach (var node in AllTreeItems(FolderTree.Items))
        {
            if (!string.Equals(node.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase)) continue;
            _syncingFolderSelection = false;
            node.IsSelected = true;
            return true;
        }
        return false;
    }
    internal string DiagFolderPrefix => _folderPrefix ?? "";
    internal string DiagImportTarget => TxtFolderKey.Text ?? "";
    internal int DiagFileRowCount => FileList.Items.Count;

    private void FolderNode_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragFolderNode == null || _folderDragging) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { _dragFolderNode = null; return; }
        var p = e.GetPosition(FolderTree);
        if (Math.Abs(p.X - _folderDragStart.X) < 7 && Math.Abs(p.Y - _folderDragStart.Y) < 7) return;
        _folderDragging = true;
        try
        {
            string key = _dragFolderNode.Tag?.ToString() ?? "";
            System.Windows.DragDrop.DoDragDrop(_dragFolderNode,
                new System.Windows.DataObject(FolderFormat, key), System.Windows.DragDropEffects.Move);
        }
        catch { }
        finally { _dragFolderNode = null; _folderDragging = false; }
    }

    private static bool IsSelfOrChild(string source, string target)
        => string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
           || target.StartsWith(source + "|", StringComparison.OrdinalIgnoreCase);

    private void FolderNode_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(FolderFormat) || sender is not TreeViewItem target) return;
        string source = e.Data.GetData(FolderFormat)?.ToString() ?? "";
        string targetKey = target.Tag?.ToString() ?? "";
        if (IsSelfOrChild(source, targetKey)) { e.Effects = System.Windows.DragDropEffects.None; return; }
        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;
    }

    private void FolderNode_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(FolderFormat) || sender is not TreeViewItem target) return;
        e.Handled = true;
        string source = e.Data.GetData(FolderFormat)?.ToString() ?? "";
        string targetKey = target.Tag?.ToString() ?? "";
        if (IsSelfOrChild(source, targetKey)) return;

        double y = e.GetPosition(target).Y;
        double h = Math.Max(1, target.ActualHeight);
        if (y < h * 0.25 || y > h * 0.75)
        {
            // 同级排序：只改注册表顺序，不弹确认、不碰磁盘
            var list = ResourceLibraryService.ReorderFolderKeys(
                ResourceLibraryService.CollectFolderKeys(_lib), source, targetKey, y > h * 0.75);
            if (list.SequenceEqual(_lib.Folders ?? new List<string>(), StringComparer.OrdinalIgnoreCase)) return;
            _lib.Folders = list;
            _lib.UpdatedAt = DateTime.Now;
            Store.SaveResourceLibrary(_lib);
            string keep = _folderPrefix ?? "";
            Reload();
            if (keep.Length > 0) SelectFolder(keep);
            return;
        }
        ConfirmMoveFolder(source, targetKey);
    }

    private void SelectFolder(string key)
    {
        foreach (var node in AllTreeItems(FolderTree.Items))
        {
            if (!string.Equals(node.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase)) continue;
            var parents = new List<TreeViewItem>();
            DependencyObject? p = node;
            while ((p = System.Windows.Media.VisualTreeHelper.GetParent(p) as DependencyObject
                        ?? (p as FrameworkElement)?.Parent) != null)
                if (p is TreeViewItem up) parents.Add(up);
            foreach (var up in parents)
            {
                up.IsExpanded = true;
                // 展开过的父级要记下来，否则下一次 Reload 又把它折回去
                string uk = up.Tag?.ToString() ?? "";
                if (uk.Length > 0) _expandedKeys.Add(uk);
            }
            _folderSelection.Clear();
            _folderSelection.Add(key);
            _selAnchor = key;
            _folderPrefix = key;
            ApplyFolderSelectionVisual();
            UpdateFolderTargetHint();
            ApplyFilter();
            node.BringIntoView();
            return;
        }
    }

    private void BtnExpandAll_Click(object sender, RoutedEventArgs e) => SetTreeExpanded(true);

    private void BtnCollapseAll_Click(object sender, RoutedEventArgs e) => SetTreeExpanded(false);

    /// <summary>一键展开 / 折叠整棵树（含每一层子目录），不用一层一层点三角。</summary>
    private void SetTreeExpanded(bool expanded)
    {
        foreach (var node in AllTreeItems(FolderTree.Items))
        {
            node.IsExpanded = expanded;
            // 记进展开态：否则下一次 Reload（改名 / 新建 / 移动）又全部收起
            string k = node.Tag?.ToString() ?? "";
            if (k.Length == 0) continue;
            if (expanded) _expandedKeys.Add(k); else _expandedKeys.Remove(k);
        }
    }

    private static IEnumerable<TreeViewItem> AllTreeItems(ItemCollection items)
    {
        foreach (var obj in items)
        {
            if (obj is not TreeViewItem node) continue;
            yield return node;
            foreach (var child in AllTreeItems(node.Items))
                yield return child;
        }
    }

    /// <summary>截图造景用：一键展开并选中第一行，让底部快捷按钮处于可用态。</summary>
    internal void DiagExpandAll() => SetTreeExpanded(true);

    internal void DiagSelectFirstFile()
    {
        if (FileList.Items.Count > 0) FileList.SelectedIndex = 0;
    }

    // ---- 诊断钩子：「本层可放资料」与导入目标提示 ----
    internal bool DiagAllowsFiles(string key) => ResourceLibraryService.AllowsFiles(_lib, key);
    internal void DiagSelectTarget(string key)
    {
        TxtFolderKey.Text = key ?? "";
        UpdateFolderTargetHint();
    }
    internal bool DiagFolderWarnVisible => PanFolderWarn.Visibility == Visibility.Visible;
    internal string DiagFolderWarnText => TxtFolderWarn.Text ?? "";
    internal void DiagReload() => Reload();

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 多选时我们自己摆 IsSelected，别让这个事件把过滤前缀改来改去
        if (_syncingFolderSelection) return;
        string? key = (e.NewValue as TreeViewItem)?.Tag?.ToString();
        // 键盘上下移动、或代码里换选中项：多选集合跟着收敛到当前这一条
        if (!string.IsNullOrEmpty(key)
            && !_folderSelection.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
        {
            _folderSelection.Clear();
            _folderSelection.Add(key);
            _selAnchor = key;
        }
        _folderPrefix = key;
        // 点中哪个目录就填哪个（不管它能不能放资料）—— 能不能放由提示行 + 一键开关解决，
        // 不再像旧版那样默默不填，让人以为点了没反应。
        FollowFolder(key ?? "");
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        // 下拉的 SelectedIndex 写在 XAML 里，解析阶段就会触发一次，此时 FileList 还没建好
        if (FileList == null) return;
        ApplyFilter();
    }

    private void BtnClearFilter_Click(object sender, RoutedEventArgs e)
    {
        _folderPrefix = null;
        if (FolderTree.SelectedItem is TreeViewItem node) node.IsSelected = false;
        CbType.SelectedIndex = 0;
        CbTime.SelectedIndex = 0;
        CbSort.SelectedIndex = 0;
        TxtSearch.Text = "";
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        int days = int.TryParse((CbTime.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int d) ? d : 0;
        var list = ResourceLibraryService.Query(_lib, TxtSearch.Text, _folderPrefix,
                (CbType.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
                (CbSort.SelectedItem as ComboBoxItem)?.Tag?.ToString(), days)
            .Select(x => new FileRow { Source = x }).ToList();
        FileList.ItemsSource = list;
        TxtCount.Text = "共 " + list.Count + " 份 / 本机 " + (_lib.Items?.Count ?? 0) + " 份";
        UpdateSelectionUi();
    }

    private ResourceItem? Selected => (FileList.SelectedItem as FileRow)?.Source;

    /// <summary>当前选中的全部资料（Ctrl / Shift 多选）。批量操作只认这个集合。</summary>
    private List<ResourceItem> SelectedItems
        => FileList.SelectedItems.OfType<FileRow>().Select(x => x.Source).ToList();

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionUi();

    private void UpdateSelectionUi()
    {
        if (TxtSelected == null) return;
        int n = FileList.SelectedItems.Count;
        TxtSelected.Text = n == 0
            ? "未选择资料（Ctrl / Shift 可多选）"
            : "已选 " + n + " 份（Ctrl / Shift 可多选）";
        BtnOpenFile.IsEnabled = n > 0;
        BtnOpenFolder.IsEnabled = n > 0;
        BtnMove.IsEnabled = n > 0;
        BtnTags.IsEnabled = n > 0;
        BtnRemoveMany.IsEnabled = n > 0;
        BtnDeleteMany.IsEnabled = n > 0;
        BtnSelectAll.IsEnabled = n < FileList.Items.Count;
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        FileList.SelectAll();
        UpdateSelectionUi();
    }

    private void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(FileList, (DependencyObject)e.OriginalSource) as ListBoxItem;
        if (item == null) { e.Handled = true; return; }   // 空白处右键不出菜单
        // 右键已选中的行时保留整批选中（批量操作就靠这个）；右键未选中的行才改为只选它
        if (!item.IsSelected)
        {
            FileList.SelectedItems.Clear();
            item.IsSelected = true;
        }
        UpdateSelectionUi();
    }

    private void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(FileList, (DependencyObject)e.OriginalSource) as ListBoxItem;
        if (item == null) return;
        if (!item.IsSelected)
        {
            FileList.SelectedItems.Clear();
            item.IsSelected = true;
        }
        OpenSelected();
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        string folderKey = (TxtFolderKey.Text ?? "").Trim();
        if (!ResourceLibraryService.TryFolderKey(folderKey, out _))
        {
            MessageBox.Show("请先选导入目录：点左侧目录树，或点「浏览…」挑一个。", "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!ResourceLibraryService.AllowsFiles(_lib, folderKey))
        {
            var ask = MessageBox.Show("「" + FolderName(folderKey) + "」设成只装子目录，不能直接放资料。\n\n"
                + "是（默认）= 给这一层打开「本层可放资料」，然后继续导入\n"
                + "否 = 先不导入，我换一个目录",
                "导入文件", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (ask != MessageBoxResult.Yes) return;
            ResourceLibraryService.SetAllowsFiles(_lib, folderKey, true, out _);
            Store.SaveResourceLibrary(_lib);
            UpdateFolderTargetHint();
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要导入的资料（可多选）",
            Multiselect = true,
            Filter = "常用资料|*.ppt;*.pptx;*.doc;*.docx;*.pdf;*.xls;*.xlsx;*.txt|所有文件|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var tags = (TxtTags.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        int added = ResourceLibraryService.Import(_lib, dlg.FileNames, folderKey, tags, "",
            out var errors, out var skipped);
        if (added > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        // 导入后把列表切到刚导入的那个目录：否则「共 N 份」里看不到新文件，以为没导进来
        if (added > 0)
        {
            _folderPrefix = folderKey;
            SelectFolder(folderKey);
            ApplyFilter();
        }
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("导入完成但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else if (errors.Count > 0 || skipped.Count > 0)
        {
            var lines = new List<string> { "成功导入 " + added + " 份。" };
            if (skipped.Count > 0)
            {
                lines.Add("同一目录里已有内容完全一样的一份，已跳过 " + skipped.Count + " 份：");
                lines.AddRange(skipped.Take(6));
            }
            if (errors.Count > 0)
            {
                lines.Add("失败 " + errors.Count + " 份：");
                lines.AddRange(errors.Take(6));
            }
            MessageBox.Show(string.Join("\n", lines), "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
            MessageBox.Show("已导入 " + added + " 份副本。", "资料管理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e) => OpenSelected();

    /// <summary>导入目录不再手敲竖线：弹已有目录清单挑一个，或在框里写一次新目录。</summary>
    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ResourceFolderDialog(ResourceLibraryService.FolderKeys(_lib), (TxtFolderKey.Text ?? "").Trim())
        { Owner = this };
        dlg.Title = "选择导入目录";
        if (dlg.ShowDialog() != true) return;
        TxtFolderKey.Text = dlg.FolderKey;
    }

    /// <summary>
    /// 整文件夹导入：<b>以选中的文件夹本身为根</b>，一次把目录树建出来（含空文件夹），文件按原位置落进去。
    /// <para>· 没选目标目录 = 用这个文件夹名新建一个顶层目录；选了目录 = 放在它下面；</para>
    /// <para>· ★ 文件夹里哪一层直接放着文件，就自动为那一层打开「本层可放资料」——
    /// 规则跟着现实走，不会因为默认「1–2 层只装子目录」把一整棵现成的树卡在门外。</para>
    /// </summary>
    private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要导入的文件夹（子文件夹、空文件夹会一起导入）",
            Multiselect = false
        };
        if (dlg.ShowDialog() != true) return;

        string srcRoot = dlg.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(srcRoot);
        if (string.IsNullOrWhiteSpace(leaf) || !ResourceLibraryService.TryFolderKey(leaf, out _))
        {
            MessageBox.Show("文件夹名「" + leaf + "」不能直接当目录名（含 \\ / : * ? \" < > | 或为空）。\n请先给文件夹改个名字。",
                "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 根键：选了目录就放它下面，没选就当新的一个顶层目录
        string baseKey = (TxtFolderKey.Text ?? "").Trim();
        string rootKey;
        if (baseKey.Length == 0) rootKey = leaf;
        else if (ResourceLibraryService.TryFolderKey(baseKey, out _)) rootKey = baseKey + "|" + leaf;
        else
        {
            MessageBox.Show("当前选中的导入目录无效，请重新点一下左侧目录树。", "导入文件夹",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!ResourceLibraryService.TryFolderKey(rootKey, out _))
        {
            MessageBox.Show("层级太深（最多 " + ResourceLibraryService.MaxFolderDepth + " 层），这一支放不进来。",
                "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        List<string> allFiles, allDirs;
        try
        {
            allFiles = Directory.EnumerateFiles(srcRoot, "*", SearchOption.AllDirectories).ToList();
            allDirs = Directory.EnumerateDirectories(srcRoot, "*", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex)
        {
            MessageBox.Show("读文件夹失败：" + ex.Message, "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (allFiles.Count == 0 && allDirs.Count == 0)
        {
            MessageBox.Show("这个文件夹是空的。", "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (allFiles.Count > 200 &&
            MessageBox.Show("将要导入 " + allFiles.Count + " 份文件，每份都会复制一个本机副本，可能要等一会儿。继续？",
                "导入文件夹", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        var tags = (TxtTags.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var errors = new List<string>();

        // 1) 目录树：子目录（含空目录）逐个换成一层的键
        var folderKeys = new List<string> { rootKey };
        foreach (var dir in allDirs)
        {
            string rel = Path.GetRelativePath(srcRoot, dir);
            string key = rootKey + "|" + string.Join("|",
                rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries));
            if (!ResourceLibraryService.TryFolderKey(key, out _))
            {
                errors.Add(rel + "：层级太深或名字含非法字符，这一支没导入");
                continue;
            }
            folderKeys.Add(key);
        }
        var distinctFolders = folderKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 2) 文件按所在子目录分堆：直接在根下的进 rootKey 本身
        var groups = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in allFiles)
        {
            string relDir = Path.GetDirectoryName(Path.GetRelativePath(srcRoot, file)) ?? "";
            string key = rootKey;
            if (relDir.Length > 0)
            {
                var segs = relDir.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                key = rootKey + "|" + string.Join("|", segs);
            }
            if (!ResourceLibraryService.TryFolderKey(key, out _))
            {
                errors.Add(relDir + "\\：层级太深，这堆文件没导入");
                continue;
            }
            if (!groups.TryGetValue(key, out var bucket)) groups[key] = bucket = new List<string>();
            bucket.Add(file);
        }

        // 3) 建目录（空目录也要建出来、登记进去，下次打开还在）
        _lib.Folders ??= new List<string>();
        foreach (string key in distinctFolders)
        {
            try { Directory.CreateDirectory(ResourceLibraryService.FolderPath(key)); } catch { /* Import 里还会再建一次 */ }
            if (!_lib.Folders.Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)))
                _lib.Folders.Add(key);
        }

        // 4) 真正会装文件的层，自动打开「本层可放资料」
        var autoOpened = new List<string>();
        foreach (string key in groups.Keys)
            if (!ResourceLibraryService.AllowsFiles(_lib, key)
                && ResourceLibraryService.SetAllowsFiles(_lib, key, true, out _))
                autoOpened.Add(key);

        int added = 0;
        var skipped = new List<string>();
        foreach (var (key, files) in groups)
        {
            added += ResourceLibraryService.Import(_lib, files, key, tags, "",
                out var groupErrors, out var groupSkipped);
            errors.AddRange(groupErrors);
            skipped.AddRange(groupSkipped);
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
        // ★ 列表是按「当前选中的目录」过滤的：Reload 会把树重建、选中态丢掉，却留着旧的过滤前缀，
        //   于是刚导进来的东西根本不在列表里（用户以为文件没导入）。这里直接把过滤切到导入的根目录。
        _folderPrefix = rootKey;
        SelectFolder(rootKey);
        ApplyFilter();

        var lines = new List<string>
        {
            "源文件夹里 " + allFiles.Count + " 份文件，实际导入 " + added + " 份；"
            + "建了 " + distinctFolders.Count + " 个目录（含空文件夹）。"
        };
        if (autoOpened.Count > 0)
        {
            lines.Add("其中 " + autoOpened.Count + " 个目录原本直接放着文件，已自动给它们打开「本层可放资料」。");
            if (autoOpened.Count <= 3) lines.AddRange(autoOpened.Select(k => "　· " + k.Replace("|", " / ")));
        }
        if (skipped.Count > 0)
            lines.Add("跳过 " + skipped.Count + " 份：同一目录里已经有内容完全一样的一份。");
        if (errors.Count > 0)
        {
            lines.Add("有 " + errors.Count + " 处没导入：");
            lines.AddRange(errors.Take(6));
            if (errors.Count > 6) lines.Add("……");
        }
        MessageBox.Show(string.Join("\n", lines), "导入文件夹", MessageBoxButton.OK,
            errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void OpenSelected()
    {
        var item = Selected;
        if (item == null) { MessageBox.Show("请先选一份资料。", "资料管理"); return; }
        try { ResourceLibraryService.Open(item); }
        catch (Exception ex) { MessageBox.Show("打开失败：" + ex.Message, "资料管理", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null) { MessageBox.Show("请先选一份资料。", "资料管理"); return; }
        try { ResourceLibraryService.OpenFolder(item); }
        catch (Exception ex) { MessageBox.Show("打开文件夹失败：" + ex.Message, "资料管理", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void BtnEditNote_Click(object sender, RoutedEventArgs e)
    {
        var item = Selected;
        if (item == null) { MessageBox.Show("请先选一份资料。", "资料管理"); return; }
        var dlg = new SimpleNameDialog("编辑备注", item.Note, "给这份资料写个备注，例如用在哪个班");
        if (dlg.ShowDialog() != true) return;
        item.Note = dlg.EnteredName;
        _lib.UpdatedAt = DateTime.Now;
        Store.SaveResourceLibrary(_lib);
        ApplyFilter();
    }

    private void BtnMove_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        if (items.Count == 0) { MessageBox.Show("请先选资料（Ctrl / Shift 可多选）。", "资料管理"); return; }

        var dlg = new ResourceFolderDialog(ResourceLibraryService.FolderKeys(_lib),
            items.Count == 1 ? items[0].FolderKey : null) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        int moved = ResourceLibraryService.MoveToFolder(_lib, items.Select(x => x.Id), dlg.FolderKey,
            out var errors);
        if (moved > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("文件已移动，但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else if (errors.Count > 0)
            MessageBox.Show("已移动 " + moved + " 份，失败 " + errors.Count + " 份：\n"
                + string.Join("\n", errors.Take(6)), "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (moved == 0)
            MessageBox.Show("选中的资料已经在这个目录里。", "资料管理");
        else
            MessageBox.Show("已移动 " + moved + " 份到「" + dlg.FolderKey + "」。", "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnTags_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        if (items.Count == 0) { MessageBox.Show("请先选资料（Ctrl / Shift 可多选）。", "资料管理"); return; }

        string current = string.Join(",", items[0].Tags ?? new List<string>());
        var dlg = new SimpleNameDialog("更改标签", current, "标签用逗号分隔；留空表示清除标签");
        if (dlg.ShowDialog() != true) return;

        var tags = (dlg.EnteredName ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        int n = ResourceLibraryService.SetTags(_lib, items.Select(x => x.Id), tags);
        if (n > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("标签已改，但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else
            MessageBox.Show(tags.Count == 0 ? "已清除 " + n + " 份资料的标签。" : "已更新 " + n + " 份资料的标签。",
                "资料管理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRemove_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        if (items.Count == 0) { MessageBox.Show("请先选资料（Ctrl / Shift 可多选）。", "资料管理"); return; }
        string ask = items.Count == 1
            ? "把「" + items[0].Name + "」移出索引？\n物理副本会保留，可在「打开所在文件夹」里找到。"
            : "把选中的 " + items.Count + " 份资料移出索引？\n物理副本都会保留。";
        if (MessageBox.Show(ask, "资料管理", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        int n = ResourceLibraryService.RemoveIndexMany(_lib, items.Select(x => x.Id), alsoDeleteFile: false,
            out var errors);
        if (n > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("已移出索引，但保存失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else if (errors.Count > 0)
            MessageBox.Show(string.Join("\n", errors.Take(6)), "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void BtnDeleteFile_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        if (items.Count == 0) { MessageBox.Show("请先选资料（Ctrl / Shift 可多选）。", "资料管理"); return; }
        string ask = items.Count == 1
            ? "将删除本机副本「" + items[0].Name + "」，并移出索引。\n原始文件不受影响。此操作不可撤销，确定继续？"
            : "将删除选中的 " + items.Count + " 份本机副本，并移出索引。\n原始文件不受影响，此操作不可撤销，确定继续？";
        if (MessageBox.Show(ask, "删除文件", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;

        int n = ResourceLibraryService.RemoveIndexMany(_lib, items.Select(x => x.Id), alsoDeleteFile: true,
            out var errors);
        if (n > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
        {
            MessageBox.Show("副本已删除，但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (errors.Count == 0) return;

        // 有几份物理删除失败（只读 / 被占用 / 没权限）。别让人卡在这里：
        // 把确切原因摊开，并给一条「只移出索引、文件留在硬盘」的退路。
        string detail = string.Join("\n", errors.Take(6)) + (errors.Count > 6 ? "\n……" : "");
        var askFallback = MessageBox.Show("已删除 " + n + " 份，有 " + errors.Count + " 份没能从硬盘上删掉（仍在索引里）：\n\n"
            + detail
            + "\n\n要不要把这 " + errors.Count + " 份只从索引里移出？\n"
            + "（硬盘上的副本保留，你可以过后手动删；选「否」则什么都不动）",
            "删除文件", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (askFallback != MessageBoxResult.Yes) return;

        var stillThere = _lib.Items.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var failedIds = items.Where(x => stillThere.Contains(x.Id)).Select(x => x.Id).ToList();
        int k = ResourceLibraryService.RemoveIndexMany(_lib, failedIds, alsoDeleteFile: false, out _);
        if (k > 0) Store.SaveResourceLibrary(_lib);
        Reload();
        MessageBox.Show("已把 " + k + " 份移出索引；副本仍在资料目录里。", "删除文件",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnChangeRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择资料保存文件夹（请选空文件夹）",
            Multiselect = false,
            InitialDirectory = ResourceLibraryService.Root
        };
        if (dlg.ShowDialog() != true) return;

        int count = _lib.Items?.Count ?? 0;
        string ask = count > 0
            ? "把资料保存位置改到：\n" + dlg.FolderName + "\n\n现有 " + count + " 份资料会一起搬过去，原位置的文件会删除。"
            : "把资料保存位置改到：\n" + dlg.FolderName + "？";
        if (MessageBox.Show(ask, "资料保存位置", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;

        if (!ResourceLibraryService.ChangeRoot(_lib, dlg.FolderName, out string error, out int moved))
        {
            MessageBox.Show(error, "资料保存位置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Reload();
        MessageBox.Show("已切换到新位置，搬过去 " + moved + " 份。", "资料保存位置",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnResetRoot_Click(object sender, RoutedEventArgs e)
    {
        if (string.Equals(ResourceLibraryService.Root, ResourceLibraryService.DefaultRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("现在用的就是默认位置。", "资料保存位置");
            return;
        }
        if (MessageBox.Show("恢复默认位置？\n现有资料会搬回默认文件夹。", "资料保存位置",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        if (!ResourceLibraryService.ChangeRoot(_lib, null, out string error, out int moved))
        {
            MessageBox.Show(error, "资料保存位置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Reload();
        MessageBox.Show("已恢复默认位置，搬回 " + moved + " 份。", "资料保存位置",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
