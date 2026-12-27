using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>工作台模块开关：三档预设 + 逐项微调，核心三件锁死。</summary>
public partial class WorkbenchSettingsWindow : Window
{
    private bool _loading = true;
    private readonly bool _classroom;

    public WorkbenchSettingsWindow()
    {
        InitializeComponent();
        _classroom = WorkspacePolicy.ShouldShowClassroomWorkbench(BoardSyncService.IsClassroomMachine);
        if (_classroom)
        {
            TxtIntro.Text = "教室机班级工作台：课表、作业公示、缺交名单、值日四件始终显示，不能关闭。作业公示与缺交名单已拆成两张独立卡，后排学生一眼就能分清。其余展示项由电教管理员按这台机器的用途挑选。";
            TxtFootNote.Text = "只保存在这台教室机，不下发给别的班。卡片位置直接在工作台上按住标题拖动，边界可以拖宽度。底部快捷方式在「应用快捷方式」里维护；大屏页标题和每张卡的字号 / 底色用下面的「标题格式…」「卡片格式…」调。";
            PresetPanel.Visibility = Visibility.Collapsed;
            ChkTodo.Visibility = ChkAgenda.Visibility = ChkResources.Visibility = ChkAdmin.Visibility = Visibility.Collapsed;
            // 成绩速览只在教师机出现（教室机不显示成绩卡）
            ChkGrades.Visibility = Visibility.Collapsed;
            ChkOnlyMine.Visibility = Visibility.Collapsed;
            ChkQuickLaunch.Visibility = Visibility.Visible;
            bool canEdit = WorkspacePolicy.CanEditClassroomModules(true, UserSession.Role);
            // 教室机大屏也吃这个开关（r256）：默认勾上 = 原来"整行折行"的老观感；
            // 想在一屏里多放几张卡的电教管理员可以取消勾选，退回"一行摘要 + 悬停看全文"。
            // ★ 一开始我是把这张卡在教室机上隐藏的，用户实测后明确要求"教室机也需要换行"，故改为可改。
            //   也不再跟「卡片格式」绑同一道管理员权限：换行只是这台的摆法，谁站在大屏前都能调。
            ChkAutoWrap.Content = "长内容自动换行（信息不被省略号吃掉）";
            TxtWrapHint.Text = "大屏建议保持勾选：后排看得全，不会只剩省略号。取消勾选后每行只显示一行、"
                             + "鼠标停在上面看全文，卡片能矮一些、一屏多放几张。此项只影响这台机器。";
            ChkSchedule.Content = "本班课表（必选）";
            ChkClasses.Content = "本班作业公示 / 缺交名单（必选，两张卡）";
            ChkDuty.Content = "今日值日（必选）";
            ChkSchedule.IsEnabled = ChkClasses.IsEnabled = ChkDuty.IsEnabled = false;
            BtnTitleStyle.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
            BtnCardStyle.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
            BtnCardStyle.Content = "卡片格式…";
            BtnCardStyle.ToolTip = "统一或逐卡调字号（5–96，1 号步进）、加粗、文字颜色和卡片底色；只有电教管理员可改";
            // 列数也属于大屏呈现设置：非电教管理员只能看、不能改
            ColumnPanel.IsEnabled = canEdit;
            RbCol2.Content = "2 列（大屏推荐）";
            RbCol3.Content = "3 列";
        }
        else
        {
            // 管理员工具卡只对管理员出现：别的角色勾了也没卡片，露出来只会让人以为坏了
            ChkAdmin.Visibility = UserSession.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
            RbCol2.Content = "2 列";
            RbCol3.Content = "3 列（默认）";
            // 教师机也能调自己的字号 / 底色：只影响这台机器的显示，不需要额外权限
            BtnCardStyle.Visibility = Visibility.Visible;
            BtnCardStyle.Content = "卡片格式…";
            BtnCardStyle.ToolTip = "统一或逐卡调字号（5–48，1 号步进）、加粗、文字颜色和卡片底色；只改这台教师机";
            // r230：标题格式入口对教师机也开放 —— 页标题「某某老师工作台」的字号能自己调
            BtnTitleStyle.Visibility = Visibility.Visible;
            BtnTitleStyle.ToolTip = "工作台页标题「某某老师工作台」的字号（5–48）/ 加粗；只改这台教师机";
        }
        var st = Store.LoadSettings();
        int cols = WorkspaceModuleKeys.NormalizeColumnCount(
            _classroom ? st.ClassroomColumnCount : st.WorkspaceColumnCount, _classroom ? 2 : 3);
        switch (cols)
        {
            case 1: RbCol1.IsChecked = true; break;
            case 2: RbCol2.IsChecked = true; break;
            case 4: RbCol4.IsChecked = true; break;
            default: RbCol3.IsChecked = true; break;
        }
        ApplyPreset(_classroom
            ? WorkspaceModuleKeys.NormalizeClassroom(st.ClassroomWorkspaceModules)
            : WorkspaceModuleKeys.Normalize(st.WorkspaceModules, st.WorkspacePreset));
        ChkOnlyMine.IsChecked = st.WorkspaceOnlyOwnSubjects;
        // 换行：教师机读 WorkspaceAutoWrap（默认关），教室机读 ClassroomAutoWrap（默认开）
        ChkAutoWrap.IsChecked = _classroom ? st.ClassroomAutoWrap : st.WorkspaceAutoWrap;
        switch (WorkspaceModuleKeys.NormalizePreset(st.WorkspacePreset))
        {
            case WorkspaceModuleKeys.PresetCompact: RbCompact.IsChecked = true; break;
            case WorkspaceModuleKeys.PresetFull: RbFull.IsChecked = true; break;
            default: RbStandard.IsChecked = true; break;
        }
        _loading = false;
        GlassChrome.Prepare(this);
    }

    private string CurrentPreset
        => RbCompact.IsChecked == true ? WorkspaceModuleKeys.PresetCompact
         : RbFull.IsChecked == true ? WorkspaceModuleKeys.PresetFull
         : WorkspaceModuleKeys.PresetStandard;

    private void Preset_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ApplyPreset(WorkspaceModuleKeys.Preset(CurrentPreset));
    }

    private void ApplyPreset(IReadOnlyDictionary<string, bool> d)
    {
        ChkCountdown.IsChecked = Get(d, WorkspaceModuleKeys.Countdown);
        ChkDuty.IsChecked = Get(d, WorkspaceModuleKeys.Duty);
        ChkNotice.IsChecked = Get(d, WorkspaceModuleKeys.Notice);
        ChkCustomNotes.IsChecked = Get(d, WorkspaceModuleKeys.CustomNotes);
        ChkGrades.IsChecked = !_classroom && Get(d, WorkspaceModuleKeys.Grades);
        ChkLedger.IsChecked = Get(d, WorkspaceModuleKeys.Ledger);
        ChkAgenda.IsChecked = Get(d, WorkspaceModuleKeys.Agenda);
        ChkResources.IsChecked = Get(d, WorkspaceModuleKeys.Resources);
        if (_classroom)
        {
            ChkSchedule.IsChecked = ChkClasses.IsChecked = ChkDuty.IsChecked = true;
            ChkQuickLaunch.IsChecked = Get(d, WorkspaceModuleKeys.QuickLaunch);
        }
        // 切预设不该把管理员的这项顺手关掉：预设里它是 false，但老师的勾选更权威
        if (UserSession.IsAdmin) ChkAdmin.IsChecked = Get(d, WorkspaceModuleKeys.Admin);
    }

    private static bool Get(IReadOnlyDictionary<string, bool> d, string key)
        => d.TryGetValue(key, out bool v) && v;

    private Dictionary<string, bool> Collect()
    {
        if (_classroom)
        {
            var cd = WorkspaceModuleKeys.NormalizeClassroom(new Dictionary<string, bool>
            {
                [WorkspaceModuleKeys.Countdown] = ChkCountdown.IsChecked == true,
                [WorkspaceModuleKeys.Notice] = ChkNotice.IsChecked == true,
                [WorkspaceModuleKeys.CustomNotes] = ChkCustomNotes.IsChecked == true,
                [WorkspaceModuleKeys.Ledger] = ChkLedger.IsChecked == true,
                [WorkspaceModuleKeys.QuickLaunch] = ChkQuickLaunch.IsChecked == true
            });
            return cd;
        }
        var d = new Dictionary<string, bool>();
        d[WorkspaceModuleKeys.Countdown] = ChkCountdown.IsChecked == true;
        d[WorkspaceModuleKeys.Duty] = ChkDuty.IsChecked == true;
        d[WorkspaceModuleKeys.Notice] = ChkNotice.IsChecked == true;
        d[WorkspaceModuleKeys.CustomNotes] = ChkCustomNotes.IsChecked == true;
        d[WorkspaceModuleKeys.Grades] = ChkGrades.IsChecked == true;
        d[WorkspaceModuleKeys.Ledger] = ChkLedger.IsChecked == true;
        d[WorkspaceModuleKeys.Agenda] = ChkAgenda.IsChecked == true;
        d[WorkspaceModuleKeys.Resources] = ChkResources.IsChecked == true;
        if (UserSession.IsAdmin) d[WorkspaceModuleKeys.Admin] = ChkAdmin.IsChecked == true;
        foreach (var k in WorkspaceModuleKeys.Core) d[k] = true;
        return d;
    }

    private void BtnTitleStyle_Click(object sender, RoutedEventArgs e)
    {
        // r230：教师机也能改自己的页标题（原来只有教室机大屏标题有这个入口）
        if (_classroom && !WorkspacePolicy.CanEditClassroomModules(true, UserSession.Role)) return;
        new WorkbenchTitleStyleWindow(_classroom) { Owner = this }.ShowDialog();
    }

    private void BtnCardStyle_Click(object sender, RoutedEventArgs e)
    {
        // 教室机的大屏外观只有电教管理员能改；教师机改的是自己这台机器的显示，不设门槛
        if (_classroom && !WorkspacePolicy.CanEditClassroomModules(true, UserSession.Role)) return;
        new WorkbenchCardStyleWindow(_classroom) { Owner = this }.ShowDialog();
    }

    private void BtnModules_Click(object sender, RoutedEventArgs e)
    {
        var win = new ModuleManagerWindow { Owner = this };
        var changed = win.ShowDialog() == true;
        if (changed && !_classroom)
            TxtFootNote.Text = "模块开关已保存；成绩中心、黑板与座位表入口会随启停显隐，本机成绩数据、黑板配置与笔迹、座位表数据始终保留。";
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        // 列数也回默认：教师机 3 列、教室机 2 列（大屏）
        if (_classroom)
        {
            ApplyPreset(WorkspaceModuleKeys.ClassroomPreset());
            RbCol2.IsChecked = true;
            // 换行回默认：教室机默认是"折行"（勾上）
            ChkAutoWrap.IsChecked = true;
            return;
        }
        var d = WorkspaceModuleKeys.Preset(WorkspaceModuleKeys.PresetStandard);
        // 「恢复默认」只恢复卡片，管理员卡保持原样（它不是卡片偏好，是工作方式）
        if (UserSession.IsAdmin && ChkAdmin.IsChecked == true) d[WorkspaceModuleKeys.Admin] = true;
        ApplyPreset(d);
        RbStandard.IsChecked = true;
        RbCol3.IsChecked = true;
        // 换行也回默认（关 = 一行摘要 + 悬停）：它和列数、预设一样属于「摆法」，一并恢复
        ChkAutoWrap.IsChecked = false;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var st = Store.LoadSettings();
        // 1 列 / 2 列 / 3 列 / 4 列：没选中任何一项时按默认档
        int cols = RbCol1.IsChecked == true ? 1
                 : RbCol2.IsChecked == true ? 2
                 : RbCol4.IsChecked == true ? 4
                 : 3;
        if (_classroom)
        {
            // 列数变了就清掉旧比例：2 列的比例拿去分 3 列会算出一堆怪数字
            // r240：锁定宽度同样按列序存，列数一变也必须一起清，否则第 2 列的锁定值会落到第 3 列
            if (WorkspaceModuleKeys.NormalizeColumnCount(st.ClassroomColumnCount, 2) != cols)
            {
                st.ClassroomColRatios = "";
                st.ClassroomColBases = "";
            }
            st.ClassroomColumnCount = cols;
            st.ClassroomWorkspaceModules = Collect();
            st.ClassroomAutoWrap = ChkAutoWrap.IsChecked == true;
        }
        else
        {
            if (WorkspaceModuleKeys.NormalizeColumnCount(st.WorkspaceColumnCount, 3) != cols)
            {
                st.WorkspaceColRatios = "";
                st.WorkspaceColBases = "";
            }
            st.WorkspaceColumnCount = cols;
            st.WorkspacePreset = CurrentPreset;
            st.WorkspaceModules = Collect();
            st.WorkspaceOnlyOwnSubjects = ChkOnlyMine.IsChecked == true;
            st.WorkspaceAutoWrap = ChkAutoWrap.IsChecked == true;
        }
        Store.SaveSettings(st);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // ---- 诊断钩子（--ui-check 用）----
    /// <summary>「长内容自动换行」那张卡是否显示（两种身份都必须显示）。</summary>
    internal bool DiagWrapCardShown => WrapCard.Visibility == Visibility.Visible;

    /// <summary>换行勾选框是否可改（教师机恒 true；教室机跟「卡片格式」同一道权限）。</summary>
    internal bool DiagWrapEnabled => ChkAutoWrap.IsEnabled;

    /// <summary>换行勾选框当前值（教室机默认应勾上 = 整行折行老观感）。</summary>
    internal bool DiagWrapChecked => ChkAutoWrap.IsChecked == true;

    internal string DiagWrapHint => TxtWrapHint.Text ?? "";
}
