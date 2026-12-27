using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Border = System.Windows.Controls.Border;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using FontWeights = System.Windows.FontWeights;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;
using Thickness = System.Windows.Thickness;

namespace ClassBulletinApp;

/// <summary>
/// r335「课堂浮层热键」改键小窗：按下新组合键即捕获，含解析与冲突校验（和 <c>--ui-check</c> 同一套
/// <see cref="ClassroomOverlayHotkey.ValidateSpec"/>）。纯代码搭界面（无 XAML），窗口小、按钮少，不值得单开 xaml。
/// <para>只认「含 Ctrl 或 Alt」的组合；单按修饰键只是等在原地，Esc = 取消。</para>
/// </summary>
public sealed class ClassroomOverlayHotkeyDialog : Window
{
    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x1B, 0x28, 0x36));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85));
    static readonly Brush Danger = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B));
    static readonly Brush Primary = new SolidColorBrush(Color.FromRgb(0x1E, 0x4F, 0xA3));

    readonly TextBlock _preview;
    readonly TextBlock _error;
    readonly Button _save;
    string _candidate = "";

    /// <summary>确认后的规范串（点「保存」才有意义）。</summary>
    internal string ResultSpec => _candidate;

    public ClassroomOverlayHotkeyDialog(string currentSpec)
    {
        Title = "课堂浮层热键";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0xF7, 0xF9, 0xFC));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        PreviewKeyDown += OnCaptureKey;

        var root = new StackPanel { Margin = new Thickness(20, 18, 20, 16) };

        root.Children.Add(new TextBlock
        {
            Text = "按下新的组合键", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ink
        });
        root.Children.Add(new TextBlock
        {
            Text = "必须含 Ctrl 或 Alt（例如 Ctrl+Alt+S、Ctrl+Shift+F9）；不能与播报打断（Ctrl+M）、贴桌面（Ctrl+Alt+E / D）重复。",
            FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10)
        });

        var box = new Border
        {
            Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xC2, 0xD2, 0xE9)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12)
        };
        _preview = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(currentSpec) ? ClassroomOverlayHotkey.DefaultSpec : currentSpec,
            FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Primary, HorizontalAlignment = HorizontalAlignment.Center
        };
        box.Child = _preview;
        root.Children.Add(box);

        _error = new TextBlock
        {
            Text = "", FontSize = 12, Foreground = Danger, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0),
            MinHeight = 18
        };
        root.Children.Add(_error);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)
        };

        Button MakeBtn(string text, bool primary, Action click)
        {
            var b = new Button
            {
                Content = text, Height = 32, Padding = new Thickness(16, 0, 16, 0), FontSize = 12.5,
                Margin = new Thickness(8, 0, 0, 0), Cursor = Cursors.Hand,
                Background = primary ? Primary : Brushes.White,
                Foreground = primary ? Brushes.White : Ink,
                BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xC7, 0xCF, 0xDA)),
                BorderThickness = new Thickness(1),
            };
            b.Click += (_, _) => click();
            return b;
        }

        var reset = MakeBtn("恢复默认", false, () =>
        {
            TryAccept(ClassroomOverlayHotkey.DefaultSpec);
        });
        var cancel = MakeBtn("取消", false, () => { DialogResult = false; });
        _save = MakeBtn("保存", true, () => { if (_candidate.Length > 0) DialogResult = true; });
        row.Children.Add(reset);
        row.Children.Add(cancel);
        row.Children.Add(_save);
        root.Children.Add(row);

        Content = root;
        Loaded += (_, _) =>
        {
            // 初始：当前值（假设当前存的就是合法的；不合法则报错并停用保存）
            TryAccept(currentSpec, quietIfSame: true);
        };
    }

    /// <summary>把候选串过一遍校验并更新界面；返回是否通过。</summary>
    bool TryAccept(string? raw, bool quietIfSame = false)
    {
        string err = ClassroomOverlayHotkey.ValidateSpec(raw);
        if (err.Length > 0)
        {
            _candidate = "";
            _save.IsEnabled = false;
            _error.Text = quietIfSame ? "" : err;
            return false;
        }
        string norm = ClassroomOverlayHotkey.Normalize(raw);
        _candidate = norm;
        _preview.Text = norm;
        _error.Text = "";
        _save.IsEnabled = true;
        return true;
    }

    void OnCaptureKey(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        // 修饰键自身：先不改结果，等主键按下
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }
        if (key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            return;
        }

        e.Handled = true;
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Windows) != 0)
        {
            _candidate = "";
            _save.IsEnabled = false;
            _error.Text = "不支持 Win 键组合（多数被系统占用）。";
            return;
        }
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            _candidate = "";
            _save.IsEnabled = false;
            _error.Text = "热键至少要含 Ctrl 或 Alt（单 Shift 或单键容易误触）。";
            return;
        }

        string? spec = ClassroomOverlayHotkey.SpecFromKey(key, mods);
        if (spec == null)
        {
            _candidate = "";
            _save.IsEnabled = false;
            _error.Text = "这个键不支持：请用字母 / 数字 / F1–F24 作主键。";
            return;
        }
        string err = ClassroomOverlayHotkey.ValidateSpec(spec);
        if (err.Length > 0)
        {
            _candidate = "";
            _save.IsEnabled = false;
            _error.Text = err;
            _preview.Text = ClassroomOverlayHotkey.Normalize(spec) is { Length: > 0 } n ? n : spec;
            return;
        }
        TryAccept(spec);
    }
}
