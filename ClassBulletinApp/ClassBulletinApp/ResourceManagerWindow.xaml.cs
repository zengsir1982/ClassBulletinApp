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

    public ResourceManagerWindow()
    {
        InitializeComponent();
        Reload();
        GlassChrome.Prepare(this);
    }

    private void Reload()
    {
        _lib = Store.LoadResourceLibrary();
        // 老索引没有目录注册表：从资料反推一次并写回，空目录 / 拖动顺序才有地方存。
        if (ResourceLibraryService.EnsureFolders(_lib)) Store.SaveResourceLibrary(_lib);
        TxtRootPath.Text = ResourceLibraryService.Root;
        BuildTree();
        ApplyFilter();
    }

    private void BuildTree()
    {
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
                    node.PreviewMouseLeftButtonDown += FolderNode_PreviewDown;
                    node.MouseMove += FolderNode_MouseMove;
                    node.DragOver += FolderNode_DragOver;
                    node.Drop += FolderNode_Drop;
                    node.ContextMenu = BuildFolderMenu(prefix);
                    siblings.Add(node);
                }
                parent = node;
            }
        }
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

        void Add(string header, RoutedEventHandler handler)
        {
            var item = new MenuItem { Header = header };
            if (itemStyle != null) item.Style = itemStyle;
            item.Click += handler;
            menu.Items.Add(item);
        }
        Add("新建子目录…", (_, _) => CreateFolderUnder(key));
        Add("新建同级目录…", (_, _) => CreateSiblingFolder(key));
        Add("重命名…", (_, _) => RenameFolderNode(key));
        Add("删除目录…", (_, _) => DeleteFolderNode(key));
        menu.Items.Add(new Separator());
        Add("移动到…", (_, _) => MoveFolderNode(key));
        return menu;
    }

    private void CreateFolderUnder(string parentKey)
    {
        var dlg = new SimpleNameDialog("新建子目录", "", "写下这一层的目录名") { Owner = this };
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

    private void DeleteFolderNode(string key)
    {
        ResourceLibraryService.CountFolderContents(_lib, key, out int files, out int children);
        if (files > 0 || children > 0)
        {
            MessageBox.Show("「" + FolderName(key) + "」下面还有 " + files + " 份资料、" + children
                + " 个子目录。请先移走它们，再删除这个目录。", "删除目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var ask = MessageBox.Show("确定删除空目录「" + FolderName(key) + "」？\n只删这个目录本身，不动资料。",
            "删除目录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (ask != MessageBoxResult.Yes) return;
        if (!ResourceLibraryService.DeleteFolder(_lib, key, out string error, out _, out _))
        {
            MessageBox.Show(error, "删除目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Store.SaveResourceLibrary(_lib);
        Reload();
    }

    private void MoveFolderNode(string key)
    {
        var keys = ResourceLibraryService.CollectFolderKeys(_lib);
        var dlg = new ResourceFolderDialog(keys.Where(k =>
                !string.Equals(k, key, StringComparison.OrdinalIgnoreCase)
                && !k.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase)),
            ParentKeyOf(key), allowAnyDepth: true) { Owner = this };
        dlg.Title = "移动目录到…";
        if (dlg.ShowDialog() != true) return;
        ConfirmMoveFolder(key, dlg.FolderKey);
    }

    private static string? ParentKeyOf(string key)
    {
        int p = key.LastIndexOf('|');
        return p < 0 ? null : key[..p];
    }

    private void ConfirmMoveFolder(string fromKey, string toParentKey)
    {
        ResourceLibraryService.CountFolderContents(_lib, fromKey, out int files, out int children);
        string what = "「" + FolderName(fromKey) + "」" + (files > 0 ? "和里面的 " + files + " 份资料" : "")
            + (children > 0 ? "、" + children + " 个子目录" : "");
        var ask = MessageBox.Show("把 " + what + " 移到「" + FolderName(toParentKey) + "」下面？\n"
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
    }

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
            foreach (var up in parents) up.IsExpanded = true;
            node.IsSelected = true;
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
            node.IsExpanded = expanded;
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

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _folderPrefix = (e.NewValue as TreeViewItem)?.Tag?.ToString();
        // 点中完整目录（学科|年级|学期[|单元]）时直接作为导入目标，省得再手输一遍。
        if (ResourceLibraryService.TryFolderSegments(_folderPrefix, out _))
            TxtFolderKey.Text = _folderPrefix;
        ApplyFilter();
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
        if (!ResourceLibraryService.TryFolderSegments(folderKey, out _))
        {
            MessageBox.Show("目录格式：学科|年级|学期|单元（单元可省略）。\n例如：数学|九年级|上学期|第一单元",
                "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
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
        if (!string.IsNullOrWhiteSpace(Store.LastWriteError))
            MessageBox.Show("导入完成但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else if (errors.Count > 0 || skipped.Count > 0)
        {
            var lines = new List<string> { "成功导入 " + added + " 份。" };
            if (skipped.Count > 0)
            {
                lines.Add("已跳过 " + skipped.Count + " 份之前导入过的文件：");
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

    /// <summary>整文件夹导入：含所有子文件夹，子目录名追加到导入目录键后面，一一对应建目录。</summary>
    private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
    {
        string folderKey = (TxtFolderKey.Text ?? "").Trim();
        if (!ResourceLibraryService.TryFolderSegments(folderKey, out _))
        {
            MessageBox.Show("请先选好导入目录（点「浏览…」或点左侧目录树）。\n目录至少写到第 3 层：学科|年级|学期",
                "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要导入的文件夹（子文件夹会一起导入）",
            Multiselect = false
        };
        if (dlg.ShowDialog() != true) return;

        List<string> all;
        try { all = Directory.EnumerateFiles(dlg.FolderName, "*", SearchOption.AllDirectories).ToList(); }
        catch (Exception ex)
        {
            MessageBox.Show("读文件夹失败：" + ex.Message, "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (all.Count == 0)
        {
            MessageBox.Show("这个文件夹里没有文件。", "导入文件夹", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (all.Count > 200 &&
            MessageBox.Show("将要导入 " + all.Count + " 份文件，每份都会复制一个本机副本，可能要等一会儿。继续？",
                "导入文件夹", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        var tags = (TxtTags.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

        // 按相对子目录分堆：直接在根下的进 folderKey 本身，子文件夹的进 folderKey|子目录…
        var groups = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        var errors = new List<string>();
        string root = dlg.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var file in all)
        {
            string relDir = Path.GetDirectoryName(Path.GetRelativePath(root, file)) ?? "";
            string key = folderKey;
            if (relDir.Length > 0)
            {
                var segs = relDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Where(s => s.Length > 0).ToList();
                if (segs.Count > 0 && !ResourceLibraryService.TryFolderKey(folderKey + "|" + string.Join("|", segs), out _))
                {
                    errors.Add(relDir + "\\：子文件夹名含非法字符或层级太深，这堆文件没导入");
                    continue;
                }
                key = folderKey + "|" + string.Join("|", segs);
            }
            if (!groups.TryGetValue(key, out var bucket)) groups[key] = bucket = new List<string>();
            bucket.Add(file);
        }

        // 先把会用到的新目录注册进注册表（空目录下次打开还在）
        foreach (string key in groups.Keys)
        {
            if ((_lib.Folders ?? new List<string>()).Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)))
                continue;
            try { Directory.CreateDirectory(ResourceLibraryService.FolderPath(key)); _lib.Folders ??= new List<string>(); _lib.Folders.Add(key); }
            catch { }   // 建不出来也没关系，Import 里还会再建一次
        }

        int added = 0;
        var skipped = new List<string>();
        foreach (var (key, files) in groups)
        {
            added += ResourceLibraryService.Import(_lib, files, key, tags, "",
                out var groupErrors, out var groupSkipped);
            errors.AddRange(groupErrors);
            skipped.AddRange(groupSkipped);
        }
        if (added > 0) Store.SaveResourceLibrary(_lib);
        Reload();

        var lines = new List<string> { "成功导入 " + added + " 份。" };
        if (skipped.Count > 0) lines.Add("已跳过 " + skipped.Count + " 份之前导入过的文件。");
        if (errors.Count > 0)
        {
            lines.Add("失败 / 未导入 " + errors.Count + " 条：");
            lines.AddRange(errors.Take(6));
            if (errors.Count > 6) lines.Add("……");
        }
        MessageBox.Show(string.Join("\n", lines),
            "导入文件夹", MessageBoxButton.OK,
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
            MessageBox.Show("副本已删除，但保存索引失败：" + Store.LastWriteError, "资料管理",
                MessageBoxButton.OK, MessageBoxImage.Error);
        else if (errors.Count > 0)
            MessageBox.Show("已删除 " + n + " 份，有 " + errors.Count + " 份没删掉（仍在索引里）：\n"
                + string.Join("\n", errors.Take(6)), "资料管理", MessageBoxButton.OK, MessageBoxImage.Warning);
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
