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

    public WorkbenchSettingsWindow()
    {
        InitializeComponent();
        // 管理员工具卡只对管理员出现：别的角色勾了也没卡片，露出来只会让人以为坏了
        ChkAdmin.Visibility = UserSession.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        var st = Store.LoadSettings();
        ApplyPreset(WorkspaceModuleKeys.Normalize(st.WorkspaceModules, st.WorkspacePreset));
        ChkOnlyMine.IsChecked = st.WorkspaceOnlyOwnSubjects;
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
        ChkLedger.IsChecked = Get(d, WorkspaceModuleKeys.Ledger);
        ChkAgenda.IsChecked = Get(d, WorkspaceModuleKeys.Agenda);
        ChkResources.IsChecked = Get(d, WorkspaceModuleKeys.Resources);
        // 切预设不该把管理员的这项顺手关掉：预设里它是 false，但老师的勾选更权威
        if (UserSession.IsAdmin) ChkAdmin.IsChecked = Get(d, WorkspaceModuleKeys.Admin);
    }

    private static bool Get(IReadOnlyDictionary<string, bool> d, string key)
        => d.TryGetValue(key, out bool v) && v;

    private Dictionary<string, bool> Collect()
    {
        var d = new Dictionary<string, bool>();
        d[WorkspaceModuleKeys.Countdown] = ChkCountdown.IsChecked == true;
        d[WorkspaceModuleKeys.Duty] = ChkDuty.IsChecked == true;
        d[WorkspaceModuleKeys.Notice] = ChkNotice.IsChecked == true;
        d[WorkspaceModuleKeys.Ledger] = ChkLedger.IsChecked == true;
        d[WorkspaceModuleKeys.Agenda] = ChkAgenda.IsChecked == true;
        d[WorkspaceModuleKeys.Resources] = ChkResources.IsChecked == true;
        if (UserSession.IsAdmin) d[WorkspaceModuleKeys.Admin] = ChkAdmin.IsChecked == true;
        foreach (var k in WorkspaceModuleKeys.Core) d[k] = true;
        return d;
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        var d = WorkspaceModuleKeys.Preset(WorkspaceModuleKeys.PresetStandard);
        // 「恢复默认」只恢复卡片，管理员卡保持原样（它不是卡片偏好，是工作方式）
        if (UserSession.IsAdmin && ChkAdmin.IsChecked == true) d[WorkspaceModuleKeys.Admin] = true;
        ApplyPreset(d);
        RbStandard.IsChecked = true;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var st = Store.LoadSettings();
        st.WorkspacePreset = CurrentPreset;
        st.WorkspaceModules = Collect();
        st.WorkspaceOnlyOwnSubjects = ChkOnlyMine.IsChecked == true;
        Store.SaveSettings(st);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
