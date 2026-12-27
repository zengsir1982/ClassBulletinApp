using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Seat;
using ScheduleCore.Services;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ClassBulletinApp;

/// <summary>
/// 教师机 → 教室机座位包发送（BoardSync 主通道，独立于值日/通知四实体）。
/// <para>永不允许免确认直接写入：订单 AutoApply 恒 false，教室机必须人工确认差异预览并自动备份。</para>
/// </summary>
internal class SeatSendWindow : Window
{
    readonly SeatRoster _roster;
    readonly SeatingLayout _seating;
    readonly MemberGroupsFile _groups;

    public SeatSendWindow(SeatRoster roster, SeatingLayout seating, MemberGroupsFile groups)
    {
        _roster = roster; _seating = seating; _groups = groups;
        SeatUi.SetupWindow(this, "发送座位包到教室机", 540, 430, System.Windows.Application.Current.MainWindow);
        ResizeMode = ResizeMode.NoResize;

        var p = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        p.Children.Add(SeatUi.Lbl("发送座位包到教室机", 16, true));
        p.Children.Add(SeatUi.Lbl("只含名单（身份字段）+ 座位与附加座 + 分组方案；绝不含成绩、考勤、点评或抽人历史。"
            + "教室机必须人工确认差异预览，应用前自动备份、可一步撤销，没有「直接写入」。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 12)));

        var names = ClassKeyService.ScheduleClasses();
        if (names.Count == 0) names = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(_roster.ClassName) && !names.Contains(_roster.ClassName))
            names.Insert(0, _roster.ClassName);
        var cbClass = new ComboBox
        {
            ItemsSource = names,
            IsEditable = true, Height = 32, FontSize = 12.5,
            SelectedItem = names.Contains(_roster.ClassName) ? _roster.ClassName : names.FirstOrDefault()
        };
        p.Children.Add(SeatUi.Lbl("目标班级（按 BoardSync 班级身份校验，防发错班）", 12, false, SeatUi.Muted));
        p.Children.Add(cbClass);

        int seated = _seating.Cells.Count(c => !string.IsNullOrWhiteSpace(c.StudentId));
        p.Children.Add(SeatUi.Card(new StackPanel
        {
            Children =
            {
                SeatUi.Lbl($"名单 {_roster.ActiveStudents.Count} 人 · 已排 {seated} 人 · 位置小组 {_seating.Grouping.Groups.Count} 个", 12.5, true),
                SeatUi.Lbl($"分组方案「{_groups.Active?.Name ?? "无"}」· 附加座区 {_seating.ExtraZones.Count} 个", 11.5, false, SeatUi.Muted, margin: new Thickness(0, 4, 0, 0))
            }
        }, SeatUi.Surface, SeatUi.Line, 8, new Thickness(10), new Thickness(0, 12, 0, 0)));

        var info = SeatUi.Lbl("", 12, false, SeatUi.Primary, wrap: TextWrapping.Wrap, margin: new Thickness(0, 10, 0, 0));
        p.Children.Add(info);

        var ok = SeatUi.Btn("发送到教室机", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.Click += (_, _) =>
        {
            string target = (cbClass.Text ?? "").Trim();
            if (target.Length == 0) { info.Text = "请选择或填写目标班级。"; return; }
            var pkg = SeatService.BuildSeatPackage(_roster, _seating, _groups, target, target,
                UserSession.Current?.Caption ?? "教师机");
            var order = new BoardChangeOrder
            {
                Entity = BoardSyncConsts.EntitySeatPlan,
                Op = BoardSyncConsts.OpUpsert,
                ClassKey = target,
                AutoApply = false,
                NoRemind = false,
                ForceBreakReminder = true,
                Summary = $"座位包 · {target} · 名单 {pkg.Roster.Students.Count} 人 · 待教室机确认",
                ForceText = $"教师机发送了座位包（{target}）：名单 {pkg.Roster.Students.Count} 人，座位 {seated} 席。"
                          + "请电教管理员在收件箱确认差异预览后应用（可撤销）。",
                Fields = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["title"] = "座位包下发 " + target,
                    ["content"] = $"名单 {pkg.Roster.Students.Count} 人 · 已排 {seated} 人 · 位置小组 {_seating.Grouping.Groups.Count} 个"
                },
                SeatPackageJson = SeatPackageApplier.Serialize(pkg)
            };
            var (sendOk, msg, _) = BoardSyncService.Send(order);
            info.Text = msg;
            if (sendOk) MessageBox.Show(this, msg + "\n\n教室机需在收件箱人工确认后才会写入座位。", "发送座位包",
                MessageBoxButton.OK, MessageBoxImage.Information);
        };
        cancel.Click += (_, _) => DialogResult = false;
        var exp = SeatUi.Btn("导出 .cbseat（U 盘兜底）", 32, pad: 14);
        exp.ToolTip = "断网 / 共享盘不可达时的兜底：导出座位包文件，到教室机「导入与排座」里人工确认应用（同一误用应用器）";
        exp.Click += (_, _) =>
        {
            string target = (cbClass.Text ?? "").Trim();
            if (target.Length == 0) { info.Text = "请选择或填写目标班级。"; return; }
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "座位包 (*.cbseat)|*.cbseat",
                FileName = $"座位包_{target}_{DateTime.Now:yyyyMMdd_HHmm}.cbseat"
            };
            if (dlg.ShowDialog(this) != true) return;
            var pkg = SeatService.BuildSeatPackage(_roster, _seating, _groups, target, target,
                UserSession.Current?.Caption ?? "教师机");
            info.Text = SeatStore.WriteSeatPackage(dlg.FileName, pkg)
                ? "已导出座位包：" + dlg.FileName + "（到教室机「导入与排座」人工确认应用）"
                : "导出失败：无法写入目标路径。";
        };
        var footer = SeatUi.DialogFooter(ok, cancel);
        if (footer.Child is StackPanel fp) { exp.Margin = new Thickness(0, 0, 8, 0); fp.Children.Insert(0, exp); }
        p.Children.Add(footer);
        Content = p;
    }
}
