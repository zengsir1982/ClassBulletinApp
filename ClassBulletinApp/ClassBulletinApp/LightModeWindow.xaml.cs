using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace ClassBulletinApp;

public partial class LightModeWindow : Window
{
    public bool Saved { get; private set; }

    enum PinPurpose { Verify, Set, ResetToSet }
    PinPurpose _pinPurpose;
    bool _loading = true;
    LightModeProfile _original = new();

    sealed class OptionRow : INotifyPropertyChanged
    {
        public string Key { get; init; } = "";
        public string Title { get; init; } = "";
        public string Desc { get; init; } = "";
        public string Timer { get; init; } = "";
        bool _isOn;
        public bool IsOn
        {
            get => _isOn;
            set
            {
                if (_isOn == value) return;
                _isOn = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
                Owner?.RowChanged();
            }
        }
        public LightModeWindow? Owner { get; init; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public LightModeWindow()
    {
        InitializeComponent();
        _original = LightModeService.Load();
        ItemsOptions.ItemsSource = BuildRows();
        LoadProfile();
        _loading = false;

        if (!LightModeService.IsPinSet())
        {
            _pinPurpose = PinPurpose.Set;
            TxtPinHint.Text = "首次使用轻量模式，请设置 4 位 PIN。";
        }
        else
        {
            _pinPurpose = PinPurpose.Verify;
            TxtPinHint.Text = "请输入 4 位 PIN。";
        }
        PinOverlay.Visibility = Visibility.Visible;
    }

    ObservableCollection<OptionRow> BuildRows()
    {
        var rows = new ObservableCollection<OptionRow>();
        void Add(string key, string title, string desc, string timer)
            => rows.Add(new OptionRow { Key = key, Title = title, Desc = desc, Timer = timer, Owner = this });

        Add(LightModeOptions.NoControlPanel, "不打开控制面板", "启动后只保留托盘和展示层，避免挡住教室屏幕。", "下次启动");
        Add(LightModeOptions.NoFloating, "关闭悬浮层", "不创建悬浮课表、通知条、作业/缺交/事项便签，停掉贴边与渐隐计时器。", "下次启动");
        Add(LightModeOptions.NoShellLayer, "关闭分层外壳", "窗口改为直角、无投影、无光效；避免整窗软件渲染。", "重启生效");
        Add(LightModeOptions.NoGlass, "关闭玻璃特效", "禁用全局玻璃、悬浮窗玻璃与半透明通透度。", "立即 / 重启");
        Add(LightModeOptions.NoHandwriting, "关闭手写悬浮球", "手写按钮仍在编辑窗内可用，但不再常驻一颗球。", "下次启动");
        Add(LightModeOptions.NoTouchKeyboard, "触摸键盘不自动弹出", "触摸一体机按需开启；鼠标点击输入框不受影响。", "立即");
        Add(LightModeOptions.NoMarquee, "关闭通知跑马灯", "发布到达只更新角标，不让文字条在顶部滚动。", "下次刷新");
        Add(LightModeOptions.NoPopup, "发布不弹窗", "教师机发布的信息静默入档，不打断课堂。", "立即");
        Add(LightModeOptions.NoVoice, "发布不语音", "上下课提醒与发布语音分开，本项只管发布语音。", "立即");
        Add(LightModeOptions.PauseOnFullscreen, "前台全屏时静默", "PPT / 白板全屏时暂停重绘、弹窗、语音，退出后合并刷新一次。", "立即");
        Add(LightModeOptions.StaticBackdrop, "静态背景卡片", "无动画、无半透明叠加；内容签名变化才重绘。", "下次重绘");
        Add(LightModeOptions.LowSync, "使用轻量同步间隔", "按下方间隔同步；错峰、退避与抖动始终启用。", "下次同步");
        return rows;
    }

    void LoadProfile()
    {
        ChkEnabled.IsChecked = _original.Enabled;
        TxtModeStatus.Text = _original.Enabled ? "当前：轻量模式" : "当前：完整模式";
        SelectByTag(CmbPreset, string.IsNullOrWhiteSpace(_original.Preset) ? LightModePresets.Safe : _original.Preset);
        SelectByTag(CmbInterval, Math.Clamp(_original.SyncIntervalSeconds, 15, 600).ToString());
        foreach (OptionRow row in ItemsOptions.Items)
            row.IsOn = _original.Option(row.Key);
        UpdateDiff();
    }

    static void SelectByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
    }

    static string? SelectedTag(ComboBox cb) => (cb.SelectedItem as ComboBoxItem)?.Tag as string;

    void RowChanged() { if (!_loading) UpdateDiff(); }

    void UpdateDiff()
    {
        int changes = 0;
        if ((ChkEnabled.IsChecked == true) != _original.Enabled) changes++;
        foreach (OptionRow row in ItemsOptions.Items)
            if (row.IsOn != _original.Option(row.Key)) changes++;
        if (int.TryParse(SelectedTag(CmbInterval), out int sec) && sec != _original.SyncIntervalSeconds) changes++;
        TxtDiff.Text = changes == 0 ? "未修改" : $"有 {changes} 项待应用";
    }

    void ChkEnabled_Click(object sender, RoutedEventArgs e)
    {
        TxtModeStatus.Text = ChkEnabled.IsChecked == true ? "将启用轻量模式" : "将退出轻量模式";
        UpdateDiff();
    }

    void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        string preset = SelectedTag(CmbPreset) ?? LightModePresets.Custom;
        if (preset == LightModePresets.Custom) { UpdateDiff(); return; }

        foreach (OptionRow row in ItemsOptions.Items)
            row.IsOn = preset != LightModePresets.Safe || row.Key != LightModeOptions.NoTouchKeyboard;
        SelectByTag(CmbInterval, preset == LightModePresets.Minimal ? "300" : "60");
        UpdateDiff();
    }

    void BtnPinOk_Click(object sender, RoutedEventArgs e)
    {
        TxtPinError.Text = "";
        if (LightModeService.IsLocked)
        {
            TxtPinError.Text = $"已锁定，请 {LightModeService.LockRemainingSeconds} 秒后再试。";
            return;
        }

        if (_pinPurpose == PinPurpose.Verify)
        {
            if (LightModeService.VerifyPin(PbxPin.Password)) UnlockMain();
            else TxtPinError.Text = LightModeService.IsLocked
                ? "连续错误，已锁定 30 秒。"
                : "PIN 不正确。";
            return;
        }

        if (_pinPurpose == PinPurpose.ResetToSet)
        {
            if (!LightModeService.ResetPinWithAdmin(PbxAdmin.Password))
            {
                TxtPinError.Text = "管理员密码不正确。";
                return;
            }
            PbxAdmin.Visibility = Visibility.Collapsed;
            _pinPurpose = PinPurpose.Set;
            TxtPinHint.Text = "PIN 已清除，请设置新的 4 位 PIN。";
            PbxPin.Clear();
            return;
        }

        if (LightModeService.SetPin(PbxPin.Password)) UnlockMain();
        else TxtPinError.Text = "请输入 4 位数字 PIN。";
    }

    void UnlockMain()
    {
        PinOverlay.Visibility = Visibility.Collapsed;
        PbxPin.Clear();
        PbxAdmin.Clear();
        _original = LightModeService.Load();
        LoadProfile();
    }

    void BtnResetPin_Click(object sender, RoutedEventArgs e)
    {
        if (PinOverlay.Visibility != Visibility.Visible)
        {
            _pinPurpose = PinPurpose.ResetToSet;
            TxtPinHint.Text = "输入管理员密码重置 PIN；重置后请设置新 PIN。";
            PbxAdmin.Visibility = Visibility.Visible;
            PinOverlay.Visibility = Visibility.Visible;
            PbxAdmin.Focus();
        }
    }

    void BtnPinCancel_Click(object sender, RoutedEventArgs e) => Close();

    void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        if (PinOverlay.Visibility == Visibility.Visible) return;

        var next = new LightModeProfile
        {
            SchemaVersion = _original.SchemaVersion,
            PinSalt = _original.PinSalt,
            PinHash = _original.PinHash,
            Enabled = ChkEnabled.IsChecked == true,
            Preset = SelectedTag(CmbPreset) ?? LightModePresets.Custom,
            SyncIntervalSeconds = int.TryParse(SelectedTag(CmbInterval), out int sec) ? sec : 60
        };

        foreach (OptionRow row in ItemsOptions.Items)
            next.SetOption(row.Key, row.IsOn);

        string diff = BuildDiffText(next);
        if (diff.Length > 0 &&
            System.Windows.MessageBox.Show(this, diff + "\n\n确认应用？", "轻量模式", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        LightModeService.Save(next);
        Saved = true;
        Close();
    }

    string BuildDiffText(LightModeProfile next)
    {
        var lines = new System.Collections.Generic.List<string>();
        if (next.Enabled != _original.Enabled) lines.Add(next.Enabled ? "启用轻量模式" : "退出轻量模式");
        int count = 0;
        foreach (OptionRow row in ItemsOptions.Items)
            if (next.Option(row.Key) != _original.Option(row.Key)) count++;
        if (count > 0) lines.Add($"优化项变化 {count} 项");
        if (next.SyncIntervalSeconds != _original.SyncIntervalSeconds)
            lines.Add($"同步间隔 {_original.SyncIntervalSeconds}s → {next.SyncIntervalSeconds}s");
        if (lines.Count == 0) return "";
        if (next.Option(LightModeOptions.NoShellLayer) && !_original.Option(LightModeOptions.NoShellLayer))
            lines.Add("窗口外壳改动需重启程序生效");
        return string.Join("\n", lines);
    }
}
