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

    /// <summary>移动目录时允许挑 1～2 层结构目录当父级；导入资料仍要求至少 3 层。</summary>
    readonly bool _allowAnyDepth;

    public ResourceFolderDialog(IEnumerable<string>? existing, string? current = null, bool allowAnyDepth = false)
    {
        InitializeComponent();
        _allowAnyDepth = allowAnyDepth;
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
        if (Valid(s)) Confirm();
    }

    private void TxtFolder_TextChanged(object sender, TextChangedEventArgs e) => UpdateOk();

    private bool Valid(string? key) => _allowAnyDepth
        ? ResourceLibraryService.TryFolderKey(key, out _)
        : ResourceLibraryService.TryFolderSegments(key, out _);

    private void UpdateOk()
    {
        if (BtnOk == null || TxtHint == null) return;
        bool ok = Valid(TxtFolder.Text);
        BtnOk.IsEnabled = ok;
        TxtHint.Text = ok || (TxtFolder.Text ?? "").Trim().Length == 0
            ? ""
            : _allowAnyDepth
                ? "目录键用 | 分隔层级，例如 数学|九年级|上学期"
                : "至少写到第 3 层才能放资料：学科|年级|学期（|单元|子目录…），例如 数学|九年级|上学期";
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        string key = (TxtFolder.Text ?? "").Trim();
        if (!Valid(key))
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
