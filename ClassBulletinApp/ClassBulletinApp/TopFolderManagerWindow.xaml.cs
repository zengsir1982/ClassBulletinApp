using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 「管理顶层目录」：把资料库最外面那一层大类集中在一张表里管 —— 排序、改名、切换「本层可放资料」、
/// 删除（有内容一律拦下）、以及把两个顶层目录合并成一个。
/// <para>三条护栏：</para>
/// <list type="number">
/// <item><b>数量软上限</b>：建议 4–8 个，超了只提示，永远不禁用「新建」。</item>
/// <item><b>有内容不能直接删</b>：里面还有资料（含子目录里的）就拒绝，只给两条出路 —— 合并，或到目录树里逐份处理。</item>
/// <item><b>规则永远显式显示</b>：每一行都写着「可放资料 / 只装子目录」，不藏在右键菜单里。</item>
/// </list>
/// </summary>
public partial class TopFolderManagerWindow : Window
{
    /// <summary>一行 = 一个顶层目录。控件直接绑这些只读属性，改完统一 Rebuild 重置 ItemsSource。</summary>
    private sealed class Row
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public string Detail { get; init; } = "";
        public string RuleText { get; init; } = "";
        public MediaBrush RuleBack { get; init; } = MediaBrushes.Transparent;
        public MediaBrush RuleEdge { get; init; } = MediaBrushes.Transparent;
        public MediaBrush RuleInk { get; init; } = MediaBrushes.Black;
        public bool AllowsFiles { get; init; }
        public int FileCount { get; init; }
        public int ChildCount { get; init; }
        public bool HasExplicitRule { get; init; }
    }

    private readonly ResourceLibrary _lib;
    private List<Row> _rows = new();

    /// <summary>有没有真正改动过（调用方据此决定要不要重新加载目录树）。</summary>
    public bool Changed { get; private set; }

    /// <summary>诊断时置 true：所有确认框默认「是」、提示只记账不弹框，免得把自动化卡死。</summary>
    internal bool DiagSilent;
    internal readonly List<string> DiagMessages = new();

    public TopFolderManagerWindow(ResourceLibrary lib)
    {
        InitializeComponent();
        _lib = lib ?? new ResourceLibrary();
        Rebuild();
        GlassChrome.Prepare(this);
    }

    // ---------------- 刷新 ----------------

    private MediaBrush Res(string key, MediaBrush fallback)
        => TryFindResource(key) as MediaBrush ?? fallback;

    private void Rebuild(string? keepKey = null)
    {
        keepKey ??= SelectedKey();
        var infos = ResourceLibraryService.TopFolders(_lib);
        _rows = infos.Select(x => new Row
        {
            Key = x.Key,
            Name = x.Name,
            Detail = Describe(x),
            RuleText = x.AllowsFiles ? "可放资料" : "只装子目录",
            RuleBack = x.AllowsFiles ? Res("PrimarySoftBrush", MediaBrushes.AliceBlue) : Res("BarSurfaceBrush", MediaBrushes.WhiteSmoke),
            RuleEdge = x.AllowsFiles ? Res("PrimarySoftBorderBrush", MediaBrushes.SteelBlue) : Res("LineBrush", MediaBrushes.Gainsboro),
            RuleInk = x.AllowsFiles ? Res("PrimaryBrush", MediaBrushes.SteelBlue) : Res("MutedBrush", MediaBrushes.Gray),
            AllowsFiles = x.AllowsFiles,
            FileCount = x.FileCount,
            ChildCount = x.ChildCount,
            HasExplicitRule = x.HasExplicitRule
        }).ToList();

        FolderList.ItemsSource = null;
        FolderList.ItemsSource = _rows;
        FolderList.SelectedIndex = _rows.Count == 0 ? -1
            : Math.Max(0, _rows.FindIndex(x => string.Equals(x.Key, keepKey, StringComparison.OrdinalIgnoreCase)));

        // 数量：只建议、不拦
        var advice = ResourceLibraryService.TopFolderAdvice(_rows.Count);
        TxtCount.Text = advice.Text;
        TxtCount.Foreground = advice.Warn
            ? Res("WarnTextBrush", MediaBrushes.DarkOrange)
            : Res("BodyBrush", MediaBrushes.DimGray);

        RefreshMergeCombos();
        UpdateButtons();
        UpdateNote();
    }

    private static string Describe(ResourceLibraryService.TopFolderInfo x)
    {
        var parts = new List<string>
        {
            x.FileCount > 0 ? x.FileCount + " 份资料" : "没有资料",
            x.ChildCount > 0 ? x.ChildCount + " 个子目录" : "没有子目录"
        };
        string rule = x.HasExplicitRule ? "规则手动设过" : "规则按默认";
        return string.Join(" · ", parts) + " · " + rule;
    }

    private Row? Selected => FolderList.SelectedItem as Row;
    private string? SelectedKey() => Selected?.Key;

    private void UpdateButtons()
    {
        bool has = Selected != null;
        foreach (var b in new[] { BtnUp, BtnDown, BtnRename, BtnRule, BtnDelete })
            if (b != null) b.IsEnabled = has;
        if (BtnRule != null && has)
            BtnRule.Content = Selected!.AllowsFiles ? "改成只装子目录" : "改成可放资料";
        if (BtnUp != null && has)
            BtnUp.IsEnabled = IndexOf(Selected!.Key) > 0;
        if (BtnDown != null && has)
            BtnDown.IsEnabled = IndexOf(Selected!.Key) < _rows.Count - 1;
    }

    private int IndexOf(string? key)
        => string.IsNullOrEmpty(key) ? -1
           : _rows.FindIndex(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>说明行：选中项的规则是怎么来的、删不删得掉；没有选中就说合计。</summary>
    private void UpdateNote()
    {
        if (TxtNote == null) return;
        var sel = Selected;
        if (sel == null)
        {
            TxtNote.Text = _rows.Count == 0
                ? "还没有顶层目录。点左下「新建顶层目录…」建第一个。"
                : "选一个目录，可以在下面排序、改名、切换规则或删除。";
            return;
        }
        string rule = sel.AllowsFiles
            ? "这一层可以直接放资料" + (sel.HasExplicitRule ? "（你手动开过）" : "")
            : "这一层只装子目录" + (sel.HasExplicitRule ? "（你手动关过）" : "（默认，第 3 层起才放资料）");
        bool canDelete = ResourceLibraryService.CanDeleteTopFolder(_lib, sel.Key, out _, out _, out _);
        string tail = canDelete
            ? "· 里面没资料，可以直接删"
            : "· 里面有资料，删不掉：先合并到别的顶层目录，或到目录树里逐份处理";
        TxtNote.Text = "「" + sel.Name + "」" + rule + " " + tail;
    }

    // ---------------- 合并下拉 ----------------

    private void RefreshMergeCombos()
    {
        if (CbMergeFrom == null || CbMergeInto == null) return;
        string? keepFrom = (CbMergeFrom.SelectedItem as Row)?.Key;
        string? keepInto = (CbMergeInto.SelectedItem as Row)?.Key;

        CbMergeFrom.ItemsSource = null;
        CbMergeInto.ItemsSource = null;
        CbMergeFrom.ItemsSource = _rows;
        CbMergeInto.ItemsSource = _rows;
        CbMergeFrom.DisplayMemberPath = nameof(Row.Name);
        CbMergeInto.DisplayMemberPath = nameof(Row.Name);

        if (_rows.Count == 0) { UpdateMergeButton(); return; }
        int fi = string.IsNullOrEmpty(keepFrom) ? 0 : IndexOf(keepFrom);
        if (fi < 0) fi = 0;
        int ti = string.IsNullOrEmpty(keepInto) ? (fi == 0 ? 1 : 0) : IndexOf(keepInto);
        if (ti < 0 || ti == fi) ti = fi == 0 ? Math.Min(1, _rows.Count - 1) : 0;
        CbMergeFrom.SelectedIndex = fi;
        CbMergeInto.SelectedIndex = ti;
        UpdateMergeButton();
    }

    private void UpdateMergeButton()
    {
        if (BtnMerge == null) return;
        string? from = (CbMergeFrom?.SelectedItem as Row)?.Key;
        string? into = (CbMergeInto?.SelectedItem as Row)?.Key;
        BtnMerge.IsEnabled = !string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(into)
                             && !string.Equals(from, into, StringComparison.OrdinalIgnoreCase);
    }

    private void MergeChoice_Changed(object sender, SelectionChangedEventArgs e) => UpdateMergeButton();

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        UpdateNote();
    }

    // ---------------- 动作 ----------------

    private void Save()
    {
        Changed = true;
        Store.SaveResourceLibrary(_lib);
    }

    private void Notify(string text, string title, MessageBoxImage icon = MessageBoxImage.Information)
    {
        if (DiagSilent) { DiagMessages.Add(text); return; }
        MessageBox.Show(text, title, MessageBoxButton.OK, icon);
    }

    private bool Confirm(string text, string title)
    {
        if (DiagSilent) { DiagMessages.Add(text); return true; }
        return MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void BtnUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void BtnDown_Click(object sender, RoutedEventArgs e) => Move(+1);

    private void Move(int delta)
    {
        var sel = Selected;
        if (sel == null || _lib.Folders == null) return;
        int i = IndexOf(sel.Key);
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _rows.Count) return;
        _lib.Folders = ResourceLibraryService.ReorderFolderKeys(_lib.Folders, sel.Key, _rows[j].Key, after: delta > 0);
        // 顶层目录之间没有父子关系，ReorderFolderKeys 会把整棵子树一起挪，正好就是要的效果
        Save();
        Rebuild(sel.Key);
    }

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel == null) return;
        var dlg = new SimpleNameDialog("顶层目录改名", sel.Name,
            "改这一层的名字，里面的资料和子目录不动") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!ResourceLibraryService.RenameFolder(_lib, sel.Key, dlg.EnteredName, out string newKey, out string error))
        {
            Notify(error, "顶层目录改名", MessageBoxImage.Warning);
            return;
        }
        Save();
        Rebuild(newKey);
        Notify("已改名为「" + newKey + "」。", "顶层目录改名");
    }

    private void BtnRule_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel == null) return;
        if (!ResourceLibraryService.SetAllowsFiles(_lib, sel.Key, !sel.AllowsFiles, out string error))
        {
            Notify(error, "本层可放资料", MessageBoxImage.Warning);
            return;
        }
        Save();
        Rebuild(sel.Key);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel == null) return;
        DeleteTop(sel.Key);
    }

    /// <summary>删一个顶层目录：有资料一律拦；只剩空子目录要再问一次。</summary>
    private void DeleteTop(string key)
    {
        if (!ResourceLibraryService.CanDeleteTopFolder(_lib, key, out string reason, out _, out int children))
        {
            TxtNote.Text = reason.Replace("\n", " ");
            Notify(reason, "删不掉", MessageBoxImage.Warning);
            return;
        }
        string ask = children > 0
            ? "「" + key + "」里没有资料，但有 " + children + " 个空子目录，会一起删掉。确定吗？"
            : "确定删掉空的顶层目录「" + key + "」吗？";
        if (!Confirm(ask, "删除顶层目录")) return;
        if (!ResourceLibraryService.DeleteFolder(_lib, key, out string error, out _, out _,
                removeEmptyChildren: true))
        {
            Notify(error, "删除顶层目录", MessageBoxImage.Warning);
            return;
        }
        Save();
        Rebuild();
        Notify("已删掉「" + key + "」。", "删除顶层目录");
    }

    private void BtnMerge_Click(object sender, RoutedEventArgs e)
    {
        string? from = (CbMergeFrom.SelectedItem as Row)?.Key;
        string? into = (CbMergeInto.SelectedItem as Row)?.Key;
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(into)) return;
        Merge(from, into);
    }

    /// <summary>合并：先把会影响什么说清楚，再动手。</summary>
    private void Merge(string from, string into)
    {
        if (string.Equals(from, into, StringComparison.OrdinalIgnoreCase))
        {
            Notify("这两个是同一个目录，不能合并。", "合并顶层目录", MessageBoxImage.Warning);
            return;
        }
        var src = ResourceLibraryService.TopFolders(_lib)
            .FirstOrDefault(x => string.Equals(x.Key, from, StringComparison.OrdinalIgnoreCase));
        if (src == null) { Notify("要合并的目录已经不在了。", "合并顶层目录", MessageBoxImage.Warning); return; }

        string ask = "把「" + from + "」合并进「" + into + "」？\n\n"
                     + "· " + src.FileCount + " 份资料、 " + src.ChildCount + " 个子目录会并到「" + into + "」这一层\n"
                     + "· 同名子目录并进同一个，同名文件自动加序号，一份不丢\n"
                     + "· 「" + from + "」这个名字会消失（这个动作不好撤回，建议先备份 library.json）";
        if (!Confirm(ask, "合并顶层目录")) return;

        var r = ResourceLibraryService.MergeTopFolder(_lib, from, into);
        if (!r.Ok)
        {
            Notify(r.Error, "合并顶层目录", MessageBoxImage.Warning);
            return;
        }
        Save();
        Rebuild(into);

        var lines = new List<string>
        {
            "已把「" + from + "」合并进「" + into + "」：搬了 " + r.MovedFiles + " 份资料、"
            + r.Folders + " 个子目录。"
        };
        if (r.Renamed > 0) lines.Add("其中 " + r.Renamed + " 份目标里已有同名文件，自动加了序号。");
        if (r.OpenedRule) lines.Add("「" + into + "」原来只装子目录，因为合并后这一层直接有资料了，已自动给它勾上「本层可放资料」。");
        if (r.Warnings.Count > 0)
        {
            lines.Add("有 " + r.Warnings.Count + " 处要留意：");
            lines.AddRange(r.Warnings.Take(5).Select(x => "· " + x));
        }
        string text = string.Join("\n", lines);
        TxtNote.Text = text.Replace("\n", " ");
        Notify(text, "合并顶层目录");
    }

    private void BtnNew_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SimpleNameDialog("新建顶层目录", "", "写一个大类名，例如「教学资料」") { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (!ResourceLibraryService.CreateSubfolder(_lib, null, dlg.EnteredName, out string newKey, out string error))
        {
            Notify(error, "新建顶层目录", MessageBoxImage.Warning);
            return;
        }
        Save();
        Rebuild(newKey);
        var advice = ResourceLibraryService.TopFolderAdvice(_rows.Count);
        TxtNote.Text = "已新建「" + newKey + "」。" + advice.Text + "（这是建议，不影响继续新建）";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------- 诊断钩子 ----------------

    internal int DiagRowCount => _rows.Count;

    internal string DiagRowText(int i)
        => i < 0 || i >= _rows.Count ? ""
           : _rows[i].Name + "｜" + _rows[i].Detail + "｜" + _rows[i].RuleText;

    internal string DiagCountText => TxtCount.Text;
    internal string DiagNote => TxtNote.Text;
    internal bool DiagMergeEnabled => BtnMerge.IsEnabled;
    internal string DiagRuleButtonText => BtnRule.Content as string ?? "";

    internal void DiagSelect(string key)
    {
        FolderList.SelectedIndex = IndexOf(key);
        UpdateButtons();
        UpdateNote();
    }

    internal void DiagSetMerge(string from, string into)
    {
        CbMergeFrom.SelectedIndex = IndexOf(from);
        CbMergeInto.SelectedIndex = IndexOf(into);
        UpdateMergeButton();
    }

    internal void DiagMerge(string from, string into)
    {
        DiagSetMerge(from, into);
        Merge(from, into);
    }

    internal void DiagDelete(string key) => DeleteTop(key);
    internal void DiagToggleRule(string key)
    {
        DiagSelect(key);
        var sel = Selected;
        if (sel == null) return;
        ResourceLibraryService.SetAllowsFiles(_lib, sel.Key, !sel.AllowsFiles, out _);
        Save();
        Rebuild(key);
    }
}
