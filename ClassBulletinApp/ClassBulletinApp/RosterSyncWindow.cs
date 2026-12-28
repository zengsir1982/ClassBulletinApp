using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Roster;

namespace ClassBulletinApp;

/// <summary>来源同步预览：先看差异（新增 / 改名 / 补全 / 同名冲突 / 疑似转出），确认后才写入主花名册。</summary>
public class RosterSyncWindow : Window
{
    public bool MarkLeftAsLeft { get; private set; }
    readonly CheckBox _markLeft = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };

    sealed class SyncRow
    {
        public string KindLabel { get; set; } = "";
        public string Name { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string StudentNo { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Candidates { get; set; } = "";
    }

    static string KindLabel(string kind) => kind switch
    {
        "new" => "＋ 新增",
        "rename" => "改名",
        "update" => "补全 / 更新",
        "conflict" => "！同名冲突",
        "left" => "？疑似转出",
        "restore" => "恢复在册",
        _ => kind
    };

    static int KindRank(string kind) => kind switch
    {
        "conflict" => 0, "new" => 1, "restore" => 2, "rename" => 3, "update" => 4, "left" => 5, _ => 6
    };

    public RosterSyncWindow(Window? owner, RosterSyncDiff diff, string source, bool allowMarkLeft, string note = "")
    {
        SeatUi.SetupWindow(this, "同步预览 · " + RosterConst.SourceLabel(source), 1040, 680, owner);
        MarkLeftAsLeft = false;

        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 14) };

        // ---------- 头部 ----------
        var head = new StackPanel();
        var titleRow = new DockPanel();
        var title = SeatUi.Lbl("同步预览 · " + RosterConst.SourceLabel(source), 17, true);
        DockPanel.SetDock(title, Dock.Left);
        titleRow.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(note))
        {
            var noteLbl = SeatUi.Lbl(note, 11.5, false, SeatUi.Muted);
            noteLbl.HorizontalAlignment = HorizontalAlignment.Right;
            titleRow.Children.Add(noteLbl);
        }
        head.Children.Add(titleRow);
        head.Children.Add(SeatUi.Lbl("以下差异只是预览，尚未写入；点「应用同步」后才会保存（写入前自动备份，可用花名册页「撤销上次修改」回退）。只补空字段，不覆盖手工已填的内容。",
            11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 4, 0, 8)));

        var pills = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        void Pill(string text, string key)
        {
            var p = SeatUi.TagPill(text, key, 11.5, 8, 3);
            p.Margin = new Thickness(0, 0, 6, 4);
            pills.Children.Add(p);
        }
        Pill("新增 " + diff.Added, "green");
        Pill("改名 " + diff.Renamed, "blue");
        Pill("补全 / 更新 " + diff.Updated, "blue");
        Pill("同名冲突 " + diff.Conflict, diff.Conflict > 0 ? "rose" : "slate");
        Pill("疑似转出 " + diff.LeftPending, diff.LeftPending > 0 ? "amber" : "slate");
        Pill("未变化 " + diff.Unchanged, "slate");
        head.Children.Add(pills);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        // ---------- 底部 ----------
        var foot = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var optRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var leftHelp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (diff.LeftPending > 0)
        {
            if (allowMarkLeft)
            {
                _markLeft.Content = $"把本次来源未出现的 {diff.LeftPending} 名学生标为「已转出」";
                _markLeft.ToolTip = "默认不勾选：疑似转出只提示、不改状态（可能只是来源表不完整）。勾选后这些学生状态改为已转出，档案与历史仍保留，可再改回在册。";
                leftHelp.Children.Add(_markLeft);
            }
            else
            {
                leftHelp.Children.Add(SeatUi.Lbl("疑似转出只提示、不改状态；要批量标记请先在左侧选定具体班级再同步。", 11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap));
            }
        }
        if (diff.Conflict > 0)
        {
            var warn = SeatUi.Lbl($"有 {diff.Conflict} 条同名冲突（跨班 / 多条同名），不会自动合并、也不会写入；请先到花名册里核对或改名后重新同步。",
                11.5, false, SeatUi.Danger, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, diff.LeftPending > 0 ? 4 : 0, 0, 0));
            leftHelp.Children.Add(warn);
        }
        optRow.Children.Add(leftHelp);
        foot.Children.Add(optRow);

        bool hasWrites = diff.Added + diff.Renamed + diff.Updated > 0;
        var ok = SeatUi.BtnKind("应用同步", 34, "primary", 22);
        var cancel = SeatUi.BtnKind("取消", 34, "ghost", 18);
        ok.IsEnabled = hasWrites;
        if (!hasWrites)
        {
            var noneLbl = SeatUi.Lbl(diff.Conflict > 0 ? "没有可自动写入的变化（冲突需先人工处理）" : "没有需要写入的变化",
                11.5, false, SeatUi.Muted, TextAlignment.Left, TextWrapping.Wrap, new Thickness(0, 6, 0, 0));
            foot.Children.Add(noneLbl);
        }
        ok.Click += (_, _) => { MarkLeftAsLeft = _markLeft.IsChecked == true; DialogResult = true; };
        cancel.Click += (_, _) => DialogResult = false;
        foot.Children.Add(SeatUi.DialogFooter(ok, cancel));
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);

        // ---------- 差异表 ----------
        var grid = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserSortColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, RowHeight = 30, FontSize = 12.5,
            Background = SeatUi.Paper, BorderBrush = SeatUi.Line, BorderThickness = new Thickness(1),
            HorizontalGridLinesBrush = SeatUi.Line, AlternatingRowBackground = SeatUi.Surface,
            EnableRowVirtualization = true
        };
        void Col(string header, string path, double width, bool star = false)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new System.Windows.Data.Binding(path),
                Width = star ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
                ElementStyle = new Style(typeof(TextBlock))
                {
                    Setters =
                    {
                        new Setter(TextBlock.PaddingProperty, new Thickness(6, 0, 6, 0)),
                        new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center),
                        new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis)
                    }
                }
            });
        }
        Col("变化", nameof(SyncRow.KindLabel), 96);
        Col("姓名", nameof(SyncRow.Name), 88);
        Col("班级", nameof(SyncRow.ClassKey), 108);
        Col("学号", nameof(SyncRow.StudentNo), 88);
        Col("说明", nameof(SyncRow.Detail), 0, star: true);
        Col("冲突候选（StudentId）", nameof(SyncRow.Candidates), 180);
        grid.ItemsSource = diff.Items
            .OrderBy(i => KindRank(i.Kind))
            .Select(i => new SyncRow
            {
                KindLabel = KindLabel(i.Kind), Name = i.Name, ClassKey = i.ClassKey, StudentNo = i.StudentNo,
                Detail = i.Detail, Candidates = string.Join("；", i.Candidates ?? new List<string>())
            }).ToList();
        root.Children.Add(grid);
        Content = root;
    }
}
