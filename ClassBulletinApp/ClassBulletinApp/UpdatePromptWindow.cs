using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

// 项目注入了 System.Drawing 全局 using，Brush / Color / Brushes 会与 WPF 的同名类型冲突。
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;
using HAlign = System.Windows.HorizontalAlignment;
using WpfApplication = System.Windows.Application;

namespace ClassBulletinApp;

/// <summary>更新提示窗的三种选择。</summary>
public enum AppUpdateChoice
{
    /// <summary>稍后再说：本次不升级，下次检查到仍会提示。</summary>
    Later,

    /// <summary>立即升级：下载、校验、静默安装、自动重启。</summary>
    Upgrade,

    /// <summary>不再提醒此版本：写入设置，同一个 tag 不再弹窗。</summary>
    NeverForThisVersion
}

/// <summary>
/// 发现新版本时的提示窗。纯代码构建，与其他纯代码窗口风格一致；
/// 诊断模式由调用方跳过，不在这里判断，免得自动化流程卡在模态框上。
/// </summary>
public class UpdatePromptWindow : Window
{
    private readonly UpdateChecker.ReleaseInfo _info;

    /// <summary>用户的选择；直接关窗按「稍后再说」处理。</summary>
    public AppUpdateChoice Result { get; private set; } = AppUpdateChoice.Later;

    public UpdatePromptWindow(UpdateChecker.ReleaseInfo info)
    {
        _info = info;
        Title = "发现新版本";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        root.Children.Add(new TextBlock
        {
            Text = "发现新版本",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = Ink,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var badge = new Border
        {
            Background = Soft,
            BorderBrush = SoftBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 14)
        };
        badge.Child = new TextBlock
        {
            Text = $"当前 v{AppInfo.VersionText}　→　{info.Tag}"
                 + (string.IsNullOrWhiteSpace(info.AssetName) ? "" : $"　·　{info.AssetName}"),
            FontSize = 13.5,
            Foreground = Ink,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(badge);

        string notes = CleanNotes(info.Body);
        if (notes.Length > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "本次更新",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Ink,
                Margin = new Thickness(0, 0, 0, 6)
            });
            root.Children.Add(new Border
            {
                Background = Card,
                BorderBrush = Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                MaxHeight = 190,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = notes,
                        FontSize = 12.5,
                        Foreground = Body,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 19
                    }
                }
            });
        }

        root.Children.Add(new TextBlock
        {
            Text = "升级流程：下载 → 校验 → 程序自动退出 → 静默安装 → 自动重新打开。"
                 + "\n期间请勿关机。若 360 等安全软件弹出「有程序试图修改系统运行的重要文件」，"
                 + "默认按钮是「阻止」，请点按钮右侧下拉箭头选「允许」，并勾选「不再提醒」以免每次升级都拦。"
                 + "\n安装过程中屏幕会短暂空白，请确认此刻无人正在使用大屏。",
            FontSize = 12.5,
            Foreground = Body,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 14, 0, 0)
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HAlign.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(MakeButton("不再提醒此版本", false, 0, () => Choose(AppUpdateChoice.NeverForThisVersion)));
        buttons.Children.Add(MakeButton("稍后再说", false, 8, () => Choose(AppUpdateChoice.Later)));
        buttons.Children.Add(MakeButton("立即升级", true, 8, () => Choose(AppUpdateChoice.Upgrade)));
        root.Children.Add(buttons);

        Content = root;
        try { GlassChrome.Prepare(this); } catch { }
    }

    private void Choose(AppUpdateChoice choice)
    {
        Result = choice;
        DialogResult = true;
        Close();
    }

    private static Button MakeButton(string text, bool primary, double leftMargin, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(16, 8, 16, 8),
            FontSize = 13.5,
            Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(leftMargin, 0, 0, 0),
            Background = primary ? Primary : Soft,
            Foreground = primary ? MediaBrushes.White : Ink,
            BorderBrush = primary ? Primary : SoftBorder,
            BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static string CleanNotes(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        string s = markdown.Replace("\r\n", "\n").Replace("**", "").Replace("`", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"^#{1,6}\s*", "", System.Text.RegularExpressions.RegexOptions.Multiline);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"^\s*[-*+]\s+", "· ", System.Text.RegularExpressions.RegexOptions.Multiline);
        if (s.Length > 700) s = s.Substring(0, 700) + "…";
        return s.Trim();
    }

    private static readonly MediaBrush Ink = Res("InkBrush", MediaColor.FromRgb(0x1B, 0x28, 0x36));
    private static readonly MediaBrush Body = Res("BodyBrush", MediaColor.FromRgb(0x37, 0x41, 0x51));
    private static readonly MediaBrush Line = Res("LineBrush", MediaColor.FromRgb(0xE1, 0xE7, 0xF0));
    private static readonly MediaBrush Card = Res("CardBrush", MediaBrushes.White);
    private static readonly MediaBrush Soft = Res("PrimarySoftBrush", MediaColor.FromRgb(0xEF, 0xF5, 0xFF));
    private static readonly MediaBrush SoftBorder = Res("PrimarySoftBorderBrush", MediaColor.FromRgb(0xC6, 0xD9, 0xF5));
    private static readonly MediaBrush Primary = Res("PrimaryBrush", MediaColor.FromRgb(0x1D, 0x4E, 0xD8));

    private static MediaBrush Res(string key, MediaColor fallback)
    {
        try
        {
            if (WpfApplication.Current != null && WpfApplication.Current.Resources[key] is MediaBrush b) return b;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    private static MediaBrush Res(string key, MediaBrush fallback)
    {
        try
        {
            if (WpfApplication.Current != null && WpfApplication.Current.Resources[key] is MediaBrush b) return b;
        }
        catch { }
        return fallback;
    }
}
