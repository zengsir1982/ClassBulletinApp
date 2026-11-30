using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 选一个资料目录。左边不用文件浏览器、也不用敲一大堆竖线：
/// 已有目录直接点，新目录在输入框里写一次就记住（导入/移动共用这套目录键）。
/// </summary>
public partial class ResourceFolderDialog : Window
{
    /// <summary>确认后的目录键。</summary>
    public string FolderKey { get; private set; } = "";

    public ResourceFolderDialog(IEnumerable<string>? existing, string? current = null)
    {
        InitializeComponent();
        var list = existing == null ? new List<string>() : new List<string>(existing);
        FolderList.ItemsSource = list;
        TxtFolder.Text = (current ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(current) && list.Contains(current!))
            FolderList.SelectedItem = current;
        UpdateOk();
        GlassChrome.Prepare(this);
    }

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FolderList.SelectedItem is string s) TxtFolder.Text = s;
    }

    private void FolderList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FolderList.SelectedItem is not string s) return;
        TxtFolder.Text = s;
        if (ResourceLibraryService.TryFolderSegments(s, out _)) Confirm();
    }

    private void TxtFolder_TextChanged(object sender, TextChangedEventArgs e) => UpdateOk();

    private void UpdateOk()
    {
        if (BtnOk == null || TxtHint == null) return;
        bool ok = ResourceLibraryService.TryFolderSegments(TxtFolder.Text, out _);
        BtnOk.IsEnabled = ok;
        TxtHint.Text = ok || (TxtFolder.Text ?? "").Trim().Length == 0
            ? ""
            : "格式要写成：学科|年级|学期（|单元），例如 数学|九年级|上学期";
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        string key = (TxtFolder.Text ?? "").Trim();
        if (!ResourceLibraryService.TryFolderSegments(key, out _))
        {
            TxtHint.Text = "目录格式不对，请再检查一下。";
            return;
        }
        Confirm();
    }

    private void Confirm()
    {
        FolderKey = (TxtFolder.Text ?? "").Trim();
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
