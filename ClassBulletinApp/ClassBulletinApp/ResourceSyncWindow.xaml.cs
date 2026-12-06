using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ScheduleCore.Models;

namespace ClassBulletinApp;

/// <summary>
/// 「与磁盘核对」：把扫描出的差异摆给人看，勾哪条应用哪条。
/// <para>★ 这里只做「目录表 / 索引」这一侧的改动，**永远不删磁盘上的任何东西** ——
/// 删除文件只能走资料管理窗里显式的「删除文件」，删除文件夹只在「删除目录」里发生。</para>
/// </summary>
public partial class ResourceSyncWindow : Window
{
    readonly ResourceSyncDiff _diff;

    public bool ApplyAddFolders => ChkAddFolders.IsChecked == true;
    public bool ApplyCollectFiles => ChkCollectFiles.IsChecked == true;
    public bool ApplyForgetFolders => ChkForgetFolders.IsChecked == true;
    public bool ApplyDropMissing => ChkDropMissing.IsChecked == true;

    public ResourceSyncWindow(ResourceSyncDiff diff)
    {
        InitializeComponent();
        _diff = diff ?? new ResourceSyncDiff();

        // 默认只勾「安全的、纯新增的」两条：把新文件夹登记进来。其余三条要人自己看一眼再勾。
        ChkAddFolders.IsChecked = _diff.NewFolders.Count > 0;
        ChkAddFolders.IsEnabled = _diff.NewFolders.Count > 0;
        ChkAddFolders.Content = "把 " + _diff.NewFolders.Count + " 个新文件夹加入目录树（只登记目录，不动文件）";

        ChkCollectFiles.IsChecked = false;
        ChkCollectFiles.IsEnabled = _diff.NewFiles.Count > 0;
        ChkCollectFiles.Content = "一键收编 " + _diff.NewFiles.Count + " 份硬盘上多出来的文件（按原文件名导入）";

        ChkForgetFolders.IsChecked = false;
        ChkForgetFolders.IsEnabled = _diff.GoneFolders.Count > 0;
        ChkForgetFolders.Content = "忘掉 " + _diff.GoneFolders.Count + " 个硬盘上已不存在的目录（只删目录表，不动资料）";

        ChkDropMissing.IsChecked = false;
        ChkDropMissing.IsEnabled = _diff.MissingFiles.Count > 0;
        ChkDropMissing.Content = "把 " + _diff.MissingFiles.Count + " 份「副本已丢失」的资料移出索引（不删文件）";

        TxtDetail.Text = BuildDetail(_diff);
        TxtHint.Text = "扫描结果只反映此刻的硬盘；应用完会重新扫一遍。";
        UpdateApplyState();
        GlassChrome.Prepare(this);
    }

    private static string BuildDetail(ResourceSyncDiff d)
    {
        var lines = new List<string>();
        void Section(string title, IEnumerable<string> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            lines.Add("【" + title + "】共 " + list.Count + " 项");
            lines.AddRange(list.Take(40).Select(x => "  " + x));
            if (list.Count > 40) lines.Add("  ……（还有 " + (list.Count - 40) + " 项未列出）");
            lines.Add("");
        }

        Section("硬盘上有、目录树里没有的文件夹", d.NewFolders.Select(x => x.Replace("|", " / ")));
        Section("硬盘上有、资料库里没有的文件", d.NewFiles.Select(ShortPath));
        Section("目录树里有、硬盘上已不存在的目录", d.GoneFolders.Select(x => x.Replace("|", " / ")));
        Section("登记过、但副本已丢失的资料",
            d.MissingFiles.Select(x => x.Name + "（" + (x.FolderKey ?? "").Replace("|", " / ") + "）"));
        return lines.Count == 0 ? "磁盘与资料库一致，没有差异。" : string.Join(Environment.NewLine, lines);
    }

    /// <summary>把绝对路径缩成「相对资料根目录」的样子，一行看得完。</summary>
    private static string ShortPath(string full)
    {
        try
        {
            string root = ScheduleCore.Services.ResourceLibraryService.Root;
            if (!string.IsNullOrWhiteSpace(root) && full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return full.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
        }
        catch { }
        return full;
    }

    private void UpdateApplyState()
    {
        if (BtnApply == null) return;
        BtnApply.IsEnabled = ApplyAddFolders || ApplyCollectFiles || ApplyForgetFolders || ApplyDropMissing;
    }

    private void ChkAny_Click(object sender, RoutedEventArgs e) => UpdateApplyState();

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    /// <summary>诊断用：不点按钮也能拿到勾选状态与差异详情。</summary>
    internal string DiagDetailText => TxtDetail.Text;
    internal bool DiagApplyEnabled => BtnApply.IsEnabled;
    internal void DiagSetChoices(bool addFolders, bool collectFiles, bool forgetFolders, bool dropMissing)
    {
        ChkAddFolders.IsChecked = addFolders;
        ChkCollectFiles.IsChecked = collectFiles;
        ChkForgetFolders.IsChecked = forgetFolders;
        ChkDropMissing.IsChecked = dropMissing;
        UpdateApplyState();
    }
}
