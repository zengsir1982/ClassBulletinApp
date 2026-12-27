using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using ScheduleCore.Grades;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// v1.7：内置可选模块管理（"把成绩中心当插件管起来"）。
/// 清单来自 <see cref="BuiltInModules"/>；所有教师账号均可启停，学生账号不开放；
/// 关闭模块只改 <see cref="AppSettings.EnabledModules"/>，不删除 grades.json 等数据。
/// </summary>
public partial class ModuleManagerWindow : Window
{
    class RowVm : INotifyPropertyChanged
    {
        public BuiltInModule Def { get; init; } = null!;
        public string Name => Def.Name;
        public string Description => Def.Description;
        public string Badge => Def.Core ? "核心 · 常驻" : "可选模块";
        public string PermissionLine => "权限：" + Def.Permission;
        public string DataLine => "数据：" + Def.DataDirectory;
        public bool CanToggle => !Def.Core;
        public string ToggleTip => Def.Core ? "核心模块不能关闭" : "关闭只隐藏入口、不删除本机数据";
        bool _enabled;
        public bool Enabled
        {
            get => _enabled;
            set { if (_enabled == value) return; _enabled = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<RowVm> _rows = new();

    public ModuleManagerWindow()
    {
        InitializeComponent();
        if (string.Equals(UserSession.Role, UserRole.Student, StringComparison.OrdinalIgnoreCase))
        {
            TxtHint.Text = "学生账号不开放模块管理。";
            ModuleList.IsEnabled = false;
        }
        var st = Store.LoadSettings();
        foreach (var def in BuiltInModules.All)
            _rows.Add(new RowVm { Def = def, Enabled = BuiltInModules.IsEnabled(st, def.Id) });
        ModuleList.ItemsSource = _rows;
        TxtDataDir.Text = "本机数据目录：" + Store.AppDir
            + "（关闭成绩中心 / 黑板 / 座位表只隐藏入口并跳过预热与启动恢复，grades.json、items、doodle 笔迹与 seat 名单 / 座位 / 考勤点评数据原样保留，重新启用即可继续使用）";
        TxtHint.Text = "启停立即作用于本机；关闭后回到工作台即可看到入口隐藏。安装时可在安装器 / 部署脚本里预选。";
    }

    void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.Equals(UserSession.Role, UserRole.Student, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "学生账号不能修改模块开关。", "模块管理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var st = Store.LoadSettings();
        foreach (var row in _rows.Where(r => r.CanToggle))
            BuiltInModules.SetEnabled(st, row.Def.Id, row.Enabled);
        Store.SaveSettings(st);
        // 通知已打开的窗口按新开关显隐入口（主窗口收起已开黑板 / 重建托盘；悬浮课表刷新「黑板」胶囊）
        AppEvents.RaiseQuickActionsChanged();
        DialogResult = true;
        Close();
    }
}
