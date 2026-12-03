using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
// ★ UseWindowsForms=true → System.Drawing / System.Windows.Forms 进了隐式 using，
//   这几个名字不显式指定就 CS0104。
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace ClassBulletinApp.Controls;

/// <summary>
/// r232：一行「底色选择器」——预设色块 + 自定义取色 + 渐变（第二色 + 方向）+ 实时预览。
/// <para>做得轻是因为它只服务设置页两处（桌面配色 / 设置卡片底色），
/// 犯不上为它开一个窗口；控件本体是纯代码拼的，XAML 那边只占一行 &lt;Grid x:Name="…"/&gt; 的坑。</para>
/// <para>★ 选完立刻写盘 + 立刻重刷界面（<c>_changed</c>），没有「保存」按钮 ——
/// 与同一张卡片里的配色方案 / 玻璃底色保持同一种手感。</para>
/// </summary>
internal sealed class ColorPairPicker
{
    /// <summary>适合当「大面积底」的候选色，和文字色那套预设（红蓝绿…）是两回事。</summary>
    private static readonly (string Hex, string Name)[] SurfacePresets =
    {
        ("#FFFFFF", "纯白"),
        ("#F7F8FA", "雾白"),
        ("#F1F4F9", "浅灰蓝"),
        ("#E9EEF6", "灰蓝"),
        ("#E4E9EE", "冷灰"),
        ("#DDE7F3", "淡蓝"),
        ("#E8F3EC", "淡绿"),
        ("#FFF6E5", "淡琥珀"),
        ("#FDE8E8", "淡红"),
        ("#EFEAF7", "淡紫"),
        ("#E5F2F1", "淡青"),
        ("#2B3648", "深墨"),
    };

    private readonly Action<string, string, double> _changed;
    private string _c1;
    private string _c2;
    private double _angle;

    private readonly List<(Border Box, string Hex)> _sw1 = new();
    private readonly List<(Border Box, string Hex)> _sw2 = new();
    private Border? _preview;
    private Grid? _row2;
    /// <summary>同步（回填）期间不能回调 _changed —— ComboBox 选中项回填会触发 SelectionChanged，
    /// 勾选框回填会触发 Checked/Unchecked，两者都会把「初始化」误当成「用户改了」写一次盘。</summary>
    private bool _syncing;
    private System.Windows.Controls.CheckBox? _chkGradient;
    private ComboBox? _cbAngle;

    /// <summary>控件本体，直接塞进设置页的 StackPanel。</summary>
    public FrameworkElement Root { get; }

    /// <param name="label">左侧标签，如「桌面配色」。</param>
    /// <param name="c1">第一色（空 = 跟随主题）。</param>
    /// <param name="c2">第二色（空 = 纯色）。</param>
    /// <param name="angle">渐变方向（度）。</param>
    /// <param name="changed">用户改完即回调 (第一色, 第二色, 角度)。</param>
    public ColorPairPicker(string label, string? c1, string? c2, double angle, Action<string, string, double> changed)
    {
        _changed = changed;
        _c1 = (c1 ?? "").Trim();
        _c2 = (c2 ?? "").Trim();
        _angle = angle <= 0 ? 90 : angle;

        var root = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        Root = root;

        // ① 标签 + 预设色块 + 自定义 + 预览
        var row1 = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row1.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            Width = 76,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TryBrush("BodyBrush", Brushes.Gray)
        });

        foreach (var (hex, name) in SurfacePresets)
        {
            var box = MakeSwatch(hex, name);
            box.MouseLeftButtonUp += (_, _) => { _c1 = hex; Sync(); Raise(); };
            _sw1.Add((box, hex));
            row1.Children.Add(box);
        }

        var custom = new Button
        {
            Content = "自定义…",
            FontSize = 12,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        custom.Click += (_, _) =>
        {
            if (!EditorStyleOptions.TryPickColor(_c1, out string hex)) return;
            _c1 = hex;
            Sync();
            Raise();
        };
        row1.Children.Add(custom);

        _preview = new Border
        {
            Width = 56,
            Height = 22,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "预览：这就是设置卡片 / 桌面的实际底色"
        };
        row1.Children.Add(_preview);
        root.Children.Add(row1);

        // ② 渐变开关 + 第二色 + 方向（默认收起）
        var row2Host = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        root.Children.Add(row2Host);

        _chkGradient = new System.Windows.Controls.CheckBox
        {
            Content = "渐变",
            FontSize = 13,
            Margin = new Thickness(76, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsChecked = _c2.Length > 0,
            ToolTip = "勾上以后由两个颜色渐变；不勾就是单色"
        };
        _chkGradient.Checked += (_, _) => { if (_c2.Length == 0) _c2 = "#FFFFFF"; Sync(); Raise(); };
        _chkGradient.Unchecked += (_, _) => { _c2 = ""; Sync(); Raise(); };
        row2Host.Children.Add(_chkGradient);

        _row2 = new Grid { VerticalAlignment = VerticalAlignment.Center };
        row2Host.Children.Add(_row2);

        var inner = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        inner.Children.Add(new TextBlock
        {
            Text = "第二色",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Foreground = TryBrush("MutedBrush", Brushes.Gray)
        });

        foreach (var (hex, name) in SurfacePresets)
        {
            var box = MakeSwatch(hex, name);
            box.MouseLeftButtonUp += (_, _) => { _c2 = hex; Sync(); Raise(); };
            _sw2.Add((box, hex));
            inner.Children.Add(box);
        }

        var custom2 = new Button
        {
            Content = "自定义…",
            FontSize = 12,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        custom2.Click += (_, _) =>
        {
            if (!EditorStyleOptions.TryPickColor(_c2, out string hex)) return;
            _c2 = hex;
            Sync();
            Raise();
        };
        inner.Children.Add(custom2);

        _cbAngle = new ComboBox { Width = 118, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _cbAngle.Items.Add(new ComboBoxItem { Content = "上 → 下", Tag = 90.0 });
        _cbAngle.Items.Add(new ComboBoxItem { Content = "左 → 右", Tag = 0.0 });
        _cbAngle.Items.Add(new ComboBoxItem { Content = "左上 → 右下", Tag = 45.0 });
        _cbAngle.SelectionChanged += (_, _) =>
        {
            if (_cbAngle.SelectedItem is ComboBoxItem it && it.Tag is double deg)
            {
                _angle = deg;
                Sync();
                Raise();
            }
        };
        inner.Children.Add(_cbAngle);

        _row2.Children.Add(inner);

        Sync();
    }

    /// <summary>外部改设置后回填（诊断 / 恢复默认用）。</summary>
    public void SetValue(string? c1, string? c2, double angle)
    {
        _c1 = (c1 ?? "").Trim();
        _c2 = (c2 ?? "").Trim();
        _angle = angle <= 0 ? 90 : angle;
        Sync();
    }

    private Border MakeSwatch(string hex, string name)
    {
        var box = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = name + "  " + hex,
            Background = new SolidColorBrush(PaletteOverrides.Parse(hex, Colors.White)),
            BorderBrush = TryBrush("LineBrush", Brushes.LightGray),
            BorderThickness = new Thickness(1)
        };
        return box;
    }

    /// <summary>把当前三值刷到色块高亮 / 预览 / 第二行可见性上。</summary>
    private void Sync()
    {
        _syncing = true;
        try
        {
            SyncCore();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncCore()
    {
        foreach (var (box, hex) in _sw1) Mark(box, hex, _c1);
        foreach (var (box, hex) in _sw2) Mark(box, hex, _c2);

        if (_preview != null)
            _preview.Background = PaletteOverrides.Make(_c1, _c2, _angle)
                                  ?? TryBrush("CardBrush", Brushes.White);

        if (_row2 != null)
        {
            bool grad = _c2.Length > 0;
            _row2.Visibility = grad ? Visibility.Visible : Visibility.Collapsed;
            if (_chkGradient != null && _chkGradient.IsChecked != grad) _chkGradient.IsChecked = grad;
        }

        if (_cbAngle != null)
        {
            foreach (var o in _cbAngle.Items)
                if (o is ComboBoxItem it && it.Tag is double deg && Math.Abs(deg - _angle) < 0.01)
                {
                    if (!ReferenceEquals(_cbAngle.SelectedItem, it)) _cbAngle.SelectedItem = it;
                    break;
                }
        }
    }

    private void Mark(Border box, string hex, string current)
    {
        bool on = string.Equals(hex, current, StringComparison.OrdinalIgnoreCase);
        box.BorderThickness = new Thickness(on ? 2 : 1);
        box.BorderBrush = on ? TryBrush("PrimaryBrush", Brushes.RoyalBlue) : TryBrush("LineBrush", Brushes.LightGray);
    }

    private void Raise()
    {
        if (_syncing) return;
        _changed?.Invoke(_c1, _c2, _angle);
    }

    private static Brush TryBrush(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;
}
