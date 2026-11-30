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

    private ResourceLibrary _lib = new();
    private string? _folderPrefix;

    public ResourceManagerWindow()
    {
        InitializeComponent();
        Reload();
        GlassChrome.Prepare(this);
    }

    private void Reload()
    {
        _lib = Store.LoadResourceLibrary();
        TxtRootPath.Text = ResourceLibraryService.Root;
        BuildTree();
        ApplyFilter();
    }

    private void BuildTree()
    {
        FolderTree.Items.Clear();
        foreach (string key in ResourceLibraryService.FolderKeys(_lib))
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
                    node = new TreeViewItem { Header = parts[i], Tag = prefix };
                    siblings.Add(node);
                }
                parent = node;
            }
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
