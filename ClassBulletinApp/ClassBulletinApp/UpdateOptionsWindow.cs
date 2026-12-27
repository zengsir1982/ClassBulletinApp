using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Models;

// 项目注入了 System.Drawing 全局 using，Brush / Color / Brushes 会与 WPF 的同名类型冲突。
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;
using HAlign = System.Windows.HorizontalAlignment;
using WpfApplication = System.Windows.Application;
// 项目注入了 System.Windows.Forms 全局 using，CheckBox 与 WinForms 同名会歧义。
using CheckBox = System.Windows.Controls.CheckBox;

namespace ClassBulletinApp;

/// <summary>
/// r349：在线更新「安装前选项」窗。静默升级开始前让教师选本次升级后要启用的可选模块，
/// 默认跟随当前「模块管理」的启停；点取消 / 关窗 = 不升级也不改设置。
/// 确认后由调用方把 <see cref="Chosen"/> 写进 settings.json 的 EnabledModules（只隐藏入口，不删数据）。
/// </summary>
public class UpdateOptionsWindow : Window
{
    private readonly Dictionary<string, CheckBox> _boxes = new(StringComparer.OrdinalIgnoreCase);
    private bool _done;

    /// <summary>用户是否点了「确认升级」（取消 / 关窗为 false）。</summary>
    public bool Confirmed { get; private set; }

    /// <summary>确认后的可选模块选择（仅 grades / board / seat；未确认时为 null）。</summary>
    public IReadOnlyDictionary<string, bool>? Chosen { get; private set; }

    public UpdateOptionsWindow(string tag, AppSettings current)
    {
        Title = "准备升级";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        root.Children.Add(new TextBlock
        {
            Text = "准备升级",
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
            Margin = new Thickness(0, 0, 0, 12)
        };
        badge.Child = new TextBlock
        {
            Text = $"当前 v{AppInfo.VersionText}　→　{tag}",
            FontSize = 13.5,
            Foreground = Ink,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(badge);

        root.Children.Add(new TextBlock
        {
            Text = "安装包已下载并校验通过。将自动安装新版本，期间程序会退出，安装完成后自动重新打开。"
                 + "请勿关机；如安全软件弹出提示，请选择允许。",
            FontSize = 12.5,
            Foreground = Body,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        root.Children.Add(new TextBlock
        {
            Text = "升级后启用的模块",
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = Ink,
            Margin = new Thickness(0, 0, 0, 4)
        });
        root.Children.Add(new TextBlock
        {
            Text = "默认跟随当前设置。取消勾选只是隐藏入口，不删除任何数据；升级后仍可在「设置 → 模块管理」里随时打开。",
            FontSize = 12,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var cardPanel = new StackPanel();
        foreach (var def in BuiltInModules.All)
        {
            if (def.Core)
            {
                // 核心模块常驻：灰显一行，说明为什么不能取消
                cardPanel.Children.Add(new CheckBox
                {
                    IsChecked = true,
                    IsEnabled = false,
                    Content = new TextBlock
                    {
                        Text = def.Name + "（随程序常驻，不可关闭）",
                        FontSize = 13,
                        Foreground = Muted
                    },
                    Margin = new Thickness(0, 7, 0, 7)
                });
                continue;
            }

            var nameBlock = new TextBlock
            {
                Text = def.Name,
                FontSize = 13.5,
                Foreground = Ink
            };
            var descBlock = new TextBlock
            {
                Text = ShortDesc(def.Id),
                FontSize = 12,
                Foreground = Muted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
            var content = new StackPanel();
            content.Children.Add(nameBlock);
            content.Children.Add(descBlock);

            var box = new CheckBox
            {
                IsChecked = BuiltInModules.IsEnabled(current, def.Id),
                Content = content,
                Margin = new Thickness(0, 7, 0, 7),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _boxes[def.Id] = box;
            cardPanel.Children.Add(box);
        }

        root.Children.Add(new Border
        {
            Background = Card,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 5, 12, 5),
            Child = cardPanel
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HAlign.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(MakeButton("取消升级", false, 0, Cancel));
        buttons.Children.Add(MakeButton("确认并安装", true, 8, Confirm));
        root.Children.Add(buttons);

        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel();
            }
        };
        try { GlassChrome.Prepare(this); } catch { }
    }

    /// <summary>该可选模块当前是否勾选；核心模块恒为 true。</summary>
    public bool IsModuleChecked(string id)
    {
        if (_boxes.TryGetValue(id, out var box)) return box.IsChecked == true;
        return BuiltInModules.Find(id)?.Core == true;
    }

    /// <summary>该模块是否可切换（核心模块 / 未知 ID 不可切换）。</summary>
    public bool IsModuleToggleable(string id) => _boxes.ContainsKey(id);

    /// <summary>设置勾选状态（仅可选模块；供诊断与内部复用）。</summary>
    public void SetModuleChecked(string id, bool on)
    {
        if (_boxes.TryGetValue(id, out var box)) box.IsChecked = on;
    }

    /// <summary>确认并关闭：落定 <see cref="Chosen"/>，由调用方写入设置。</summary>
    public void Confirm()
    {
        if (_done) return;
        _done = true;
        var res = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _boxes) res[kv.Key] = kv.Value.IsChecked == true;
        Chosen = res;
        Confirmed = true;
        Close();
    }

    /// <summary>取消 / 关窗：不保存任何选择。</summary>
    public void Cancel()
    {
        if (_done) return;
        _done = true;
        Confirmed = false;
        Chosen = null;
        Close();
    }

    /// <summary>把已确认的选择写进设置对象（只改可选模块，核心不受影响）。未确认时什么都不做。</summary>
    public void ApplyTo(AppSettings st)
    {
        if (st == null || Chosen == null) return;
        foreach (var kv in Chosen) BuiltInModules.SetEnabled(st, kv.Key, kv.Value);
    }

    private static string ShortDesc(string id) => id switch
    {
        BuiltInModules.Grades => "成绩录入 / 导入 / 总览统计 / 排位 / 成长轨迹 / 导出",
        BuiltInModules.Board => "便签 / 作业公示 / 手写 / 多板管理",
        BuiltInModules.Seat => "名单排座 / 随机抽人 / 座位包下发",
        _ => ""
    };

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

    private static readonly MediaBrush Ink = Res("InkBrush", MediaColor.FromRgb(0x1B, 0x28, 0x36));
    private static readonly MediaBrush Body = Res("BodyBrush", MediaColor.FromRgb(0x37, 0x41, 0x51));
    private static readonly MediaBrush Muted = Res("MutedBrush", MediaColor.FromRgb(0x66, 0x70, 0x85));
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
