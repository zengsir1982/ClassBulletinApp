using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Models;
using ScheduleCore.Seat;
using ScheduleCore.Services;

using Border = System.Windows.Controls.Border;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace ClassBulletinApp;

/// <summary>
/// 备份与恢复：容量总览 + 分类清单 + 静默自动清理说明 + 手动清理二次确认。
/// 分类卡遍历 <see cref="BackupRegistry"/> 生成，未来独立插件注册后自动纳入。
/// </summary>
public class BackupWindow : Window
{
    readonly TextBlock _totalText = new();
    readonly TextBlock _overText = new();
    readonly StackPanel _bar = new();
    readonly StackPanel _legend = new();
    readonly StackPanel _cards = new();
    readonly TextBlock _status = new();

    BackupEntry? _selected;

    /// <summary>本次会话是否执行过恢复（供调用方决定要不要刷新界面）。</summary>
    public bool Restored { get; private set; }

    /// <summary>诊断钩子：容量总览文案。</summary>
    public string DiagTotalText => _totalText.Text;
    /// <summary>诊断钩子：分类卡数量。</summary>
    public int DiagCategoryCount => _cards.Children.OfType<Border>().Count();
    /// <summary>诊断钩子：分类摘要（名称|体积|上限）。</summary>
    public string DiagCategories => string.Join(";", BackupRegistry.Categories()
        .Select(c => $"{c.OwnerId}:{c.Count}/{BackupPolicy.FormatBytes(c.Bytes)}/{BackupPolicy.FormatBytes(c.MaxBytes)}"));

    public BackupWindow()
    {
        Title = "备份与恢复";
        Width = 1020;
        Height = 620;
        MinWidth = 820;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;

        var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = "数据备份",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        var policy = Store.GetBackupPolicy();
        header.Children.Add(new TextBlock
        {
            Text = $"当前：{(Store.LoadLightMode().Enabled ? "教室机（轻量）" : "教师机")}　策略：份数 + 容量双上限 · "
                 + (policy.AutoPrune ? "自动清理已开启" : "自动清理已关闭"),
            FontSize = 11.5,
            Foreground = Brushes.Gray
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var usage = BuildUsage();
        DockPanel.SetDock(usage, Dock.Top);
        root.Children.Add(usage);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 10) };
        bar.Children.Add(MakeButton("立即备份一份", "#E9EFF9", "#C2D2E9", BtnNow_Click));
        bar.Children.Add(MakeButton("清理旧自动备份", "#FFF6E5", "#F0DCB0", BtnClean_Click));
        bar.Children.Add(MakeButton("恢复到选中备份", "#FDF3E0", "#E8C48A", BtnRestore_Click));
        bar.Children.Add(MakeButton("打开备份文件夹", "#F3F4F6", "#C7CFDA", BtnOpen_Click));
        bar.Children.Add(new TextBlock { Width = 1 });
        bar.Children.Add(MakeButton("关闭", "#F3F4F6", "#C7CFDA", (_, _) => Close()));
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        _status.FontSize = 11.5;
        _status.Foreground = Brushes.Gray;
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(_status);

        var foot = new TextBlock
        {
            Text = "自动清理只删除超出份数 / 容量上限的旧自动快照；手动备份、恢复前存档、一步撤销与座位包回执引用的备份始终受保护。",
            FontSize = 11,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 8, 0, 0)
        };
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Content = _cards;
        root.Children.Add(scroll);

        Content = root;
        Reload();
        GlassChrome.Prepare(this);
    }

    static readonly Color[] CategoryColors =
    {
        Color.FromRgb(0x1E, 0x4F, 0xA3),
        Color.FromRgb(0x2E, 0x7D, 0x4F),
        Color.FromRgb(0xB4, 0x53, 0x09),
        Color.FromRgb(0x6D, 0x28, 0xA1),
        Color.FromRgb(0x0E, 0x74, 0x99),
    };

    Border BuildUsage()
    {
        var box = new Border
        {
            Background = HexBrush("#F4F7FA"),
            BorderBrush = HexBrush("#E1E6EE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10)
        };
        var sp = new StackPanel();

        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        _totalText.FontSize = 12.5;
        _totalText.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(_totalText);
        _overText.FontSize = 11.5;
        _overText.FontWeight = FontWeights.Bold;
        _overText.Margin = new Thickness(12, 0, 0, 0);
        _overText.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(_overText);
        sp.Children.Add(top);

        _bar.Height = 14;
        _bar.Orientation = Orientation.Horizontal;
        sp.Children.Add(_bar);

        _legend.Orientation = Orientation.Horizontal;
        _legend.Margin = new Thickness(0, 7, 0, 0);
        sp.Children.Add(_legend);

        box.Child = sp;
        return box;
    }

    static Button MakeButton(string text, string bg, string border, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(13, 7, 13, 7),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 12.5,
            Background = HexBrush(bg),
            BorderBrush = HexBrush(border)
        };
        b.Click += click;
        return b;
    }

    static SolidColorBrush HexBrush(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            return new SolidColorBrush(c);
        }
        catch { return Brushes.WhiteSmoke; }
    }

    void Reload()
    {
        var cats = BackupRegistry.Categories();
        long total = cats.Sum(c => c.Bytes);
        long max = cats.Sum(c => c.MaxBytes);

        _totalText.Text = $"当前总占用 {BackupPolicy.FormatBytes(total)} / 合计上限 {BackupPolicy.FormatBytes(max)}";
        long over = total - max;
        if (over > 0)
        {
            _overText.Text = $"超出 {BackupPolicy.FormatBytes(over)} · 建议清理旧自动备份";
            _overText.Foreground = HexBrush("#C0392B");
        }
        else
        {
            _overText.Text = "容量正常";
            _overText.Foreground = HexBrush("#2E7D4F");
        }

        _bar.Children.Clear();
        _legend.Children.Clear();
        for (int i = 0; i < cats.Count; i++)
        {
            var c = cats[i];
            var color = new SolidColorBrush(CategoryColors[i % CategoryColors.Length]);
            double pct = total > 0 ? Math.Max(0.8, c.Bytes * 100.0 / Math.Max(total, max)) : 0;
            _bar.Children.Add(new Border { Width = pct * 8.6, Background = color });
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
            legend.Children.Add(new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(2),
                Background = color, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center
            });
            legend.Children.Add(new TextBlock
            {
                Text = $"{c.DisplayName} {BackupPolicy.FormatBytes(c.Bytes)} / {c.Count} 份",
                FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center
            });
            _legend.Children.Add(legend);
        }

        _cards.Children.Clear();
        foreach (var c in cats)
            _cards.Children.Add(BuildCard(c, CategoryColors[cats.IndexOf(c) % CategoryColors.Length]));

        if (_status.Text.Length == 0)
            _status.Text = cats.Count == 0
                ? "还没有任何备份。导入一次数据包或点「立即备份一份」就会产生。"
                : $"共 {cats.Sum(c => c.Count)} 份备份，按分类展示最近 3 份；选中任意一份可恢复。";
    }

    Border BuildCard(BackupCategory c, Color color)
    {
        var card = new Border
        {
            Background = Brushes.White,
            BorderBrush = HexBrush("#E1E6EE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(12, 8, 12, 8)
        };
        var sp = new StackPanel();

        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = c.DisplayName, FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 10, 0) });
        title.Children.Add(new TextBlock { Text = c.Description, FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(title, 0);

        var quota = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        bool over = c.Bytes > c.MaxBytes;
        quota.Children.Add(new TextBlock
        {
            Text = $"{BackupPolicy.FormatBytes(c.Bytes)} / {BackupPolicy.FormatBytes(c.MaxBytes)} · {c.Count} 份",
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = HexBrush(over ? "#C0392B" : "#2E7D4F")
        });
        var qbar = new Border
        {
            Width = 84, Height = 7, CornerRadius = new CornerRadius(4),
            Background = HexBrush("#E7ECF3"), Margin = new Thickness(8, 0, 0, 0)
        };
        double ratio = c.MaxBytes > 0 ? Math.Min(1.0, c.Bytes * 1.0 / c.MaxBytes) : 0;
        qbar.Child = new Border
        {
            Width = ratio * 84, Height = 7, CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = HexBrush(over ? "#C0392B" : "#2E7D4F")
        };
        quota.Children.Add(qbar);
        Grid.SetColumn(quota, 3);
        head.Children.Add(title);
        head.Children.Add(quota);
        sp.Children.Add(head);

        if (c.Entries.Count == 0)
        {
            sp.Children.Add(new TextBlock
            {
                Text = "暂无备份",
                FontSize = 11.5,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 2)
            });
        }
        foreach (var e in c.Entries.Take(3))
        {
            var row = new Border
            {
                Padding = new Thickness(4, 3, 4, 3),
                BorderBrush = HexBrush("#EEF1F6"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = e
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });

            g.Children.Add(new TextBlock { Text = e.DisplayTime, FontSize = 11.5, FontWeight = FontWeights.Bold });
            var why = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(e.Reason) ? "(自动存档)" : e.Reason,
                FontSize = 11.5, Foreground = HexBrush("#475467"),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 6, 0)
            };
            Grid.SetColumn(why, 1);
            g.Children.Add(why);

            var tag = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 0, 8, 0),
                Background = HexBrush(e.Protected ? "#E9EFF9" : e.Tag == "gzip" ? "#FFF6E5" : "#F2F4F7"),
                BorderBrush = HexBrush(e.Protected ? "#C2D2E9" : e.Tag == "gzip" ? "#F0DCB0" : "#E0E5EC"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = e.Protected ? "受保护" : e.Tag,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = HexBrush(e.Protected ? "#143A7A" : e.Tag == "gzip" ? "#B45309" : "#667085")
                }
            };
            Grid.SetColumn(tag, 2);
            g.Children.Add(tag);
            g.Children.Add(new TextBlock { Text = "", Width = 0 });
            Grid.SetColumn(g.Children[^1], 3);
            var sz = new TextBlock
            {
                Text = e.SizeText, FontSize = 11, Foreground = Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(sz, 4);
            g.Children.Add(sz);

            row.Child = g;
            row.MouseLeftButtonUp += (_, _) =>
            {
                _selected = e;
                _status.Text = $"已选中：{c.DisplayName} · {e.DisplayTime} · {e.SizeText}　（点「恢复到选中备份」回滚）";
            };
            sp.Children.Add(row);
        }

        if (c.Entries.Count > 3)
            sp.Children.Add(new TextBlock
            {
                Text = $"… 其余 {c.Entries.Count - 3} 份（超出上限的旧自动快照会被静默清理）",
                FontSize = 10.5, Foreground = Brushes.Gray, Margin = new Thickness(4, 4, 0, 0)
            });

        card.Child = sp;
        return card;
    }

    void BtnNow_Click(object sender, RoutedEventArgs e)
    {
        string dir = Store.BackupNow("手动备份", protect: true);
        _status.Text = string.IsNullOrEmpty(dir)
            ? "没有任何可备份的核心数据（当前还没有课表 / 调代 / 通知）。"
            : "已备份到：" + dir;
        Reload();
    }

    void BtnClean_Click(object sender, RoutedEventArgs e)
    {
        var cats = BackupRegistry.Categories();
        int deletable = cats.Sum(c => c.Entries.Count(x => !x.Protected)) - cats.Count;
        if (deletable <= 0)
        {
            _status.Text = "没有可清理的旧自动备份（每类至少保留最新 1 份，受保护备份不清理）。";
            return;
        }
        var dlg = new CleanConfirmWindow();
        if (dlg.ShowDialog() == true)
        {
            var r = BackupRegistry.CleanOldAuto();
            _status.Text = r.Deleted > 0
                ? $"已清理 {r.Deleted} 份旧自动备份，释放 {BackupPolicy.FormatBytes(r.FreedBytes)}。"
                : "没有超出上限的旧自动备份可清理。";
            Reload();
        }
    }

    void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null)
        {
            _status.Text = "请先在分类列表里选中一份备份。";
            return;
        }
        var cat = BackupRegistry.Categories().FirstOrDefault(c => c.Entries.Any(x => ReferenceEquals(x, _selected)));
        if (cat == null || cat.OwnerId == "grades")
        {
            _status.Text = "成绩滚动备份为单文件存档，请从成绩中心导入恢复。";
            return;
        }

        var ok = MessageBox.Show(
            $"确定把当前数据恢复成这份备份吗？\n\n" +
            $"分类：{cat.DisplayName}\n" +
            $"备份时间：{_selected.DisplayTime}　体积：{_selected.SizeText}\n" +
            (string.IsNullOrWhiteSpace(_selected.Reason) ? "" : $"说明：{_selected.Reason}\n") +
            "\n恢复前会先把当前状态另存一份（受保护），操作可逆。",
            "恢复备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (ok != MessageBoxResult.OK) return;

        bool success;
        string message;
        if (cat.OwnerId == "seat")
        {
            success = SeatStore.Restore(_selected.Name);
            message = success ? $"已恢复座位备份 {_selected.Name}。" : "座位恢复失败：备份文件不存在。";
        }
        else
        {
            (success, message) = Store.RestoreBackup(_selected.Dir);
        }
        _status.Text = message;
        if (success) Restored = true;
        Reload();
    }

    void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Directory.Exists(Store.BackupRoot)) Directory.CreateDirectory(Store.BackupRoot);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Store.BackupRoot,
                UseShellExecute = true
            });
        }
        catch (Exception ex) { _status.Text = "打开文件夹失败：" + ex.Message; }
    }
}

/// <summary>清理旧自动备份二次确认窗口：显示将删份数、释放空间与保留规则。</summary>
sealed class CleanConfirmWindow : Window
{
    public CleanConfirmWindow()
    {
        Title = "清理旧自动备份";
        Width = 560;
        Height = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var cats = BackupRegistry.Categories();
        var rows = new List<(string Name, int Delete, long Bytes)>();
        long sumBytes = 0; int sumCount = 0;
        foreach (var c in cats)
        {
            var deletable = c.Entries.Skip(1).Where(e => !e.Protected).ToList();
            // 估算超出份数 / 容量的删除量
            int n = Math.Max(0, c.Count - c.KeepCount);
            long bytes = deletable.Take(Math.Max(n, c.Bytes > c.MaxBytes ? deletable.Count : 0)).Sum(e => e.SizeBytes);
            if (n > 0 || bytes > 0)
            {
                rows.Add((c.DisplayName, n, bytes));
                sumCount += n; sumBytes += bytes;
            }
        }
        long remaining = cats.Sum(c => c.Bytes) - sumBytes;

        var root = new DockPanel { Margin = new Thickness(16) };
        var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foot.Margin = new Thickness(0, 12, 0, 0);
        var cancel = BackupWindowStyles.Button("取消", "#F3F4F6", "#C7CFDA");
        cancel.Click += (_, _) => DialogResult = false;
        var ok = BackupWindowStyles.Button("确认清理", "#1E4FA3", "#1E4FA3", Brushes.White);
        ok.IsDefault = true;
        ok.Click += (_, _) => DialogResult = true;
        foot.Children.Add(cancel);
        foot.Children.Add(ok);
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = $"将清理 {sumCount} 份旧自动快照，预计释放 {BackupPolicy.FormatBytes(sumBytes)}",
            FontSize = 17, FontWeight = FontWeights.Bold, Foreground = BackupWindowStyles.Hex("#C0392B"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        body.Children.Add(new TextBlock
        {
            Text = $"清理后约 {BackupPolicy.FormatBytes(Math.Max(0, remaining))}，只影响超出份数 / 容量上限的旧自动快照。",
            FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 12)
        });

        var list = new Border
        {
            BorderBrush = BackupWindowStyles.Hex("#E1E6EE"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6)
        };
        var lp = new StackPanel();
        foreach (var r in rows)
        {
            var g = new Grid { Height = 27 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = r.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold });
            var v = new TextBlock
            {
                Text = $"{r.Delete} 份 · 释放 {BackupPolicy.FormatBytes(r.Bytes)}",
                FontSize = 11.5, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            lp.Children.Add(g);
        }
        list.Child = lp;
        body.Children.Add(list);

        var keep = new Border
        {
            Background = BackupWindowStyles.Hex("#E8F3EC"),
            BorderBrush = BackupWindowStyles.Hex("#B7D6C4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 12, 0, 0)
        };
        var kp = new StackPanel();
        kp.Children.Add(new TextBlock
        {
            Text = "以下内容不会清理", FontSize = 12, FontWeight = FontWeights.Bold,
            Foreground = BackupWindowStyles.Hex("#2E7D4F"), Margin = new Thickness(0, 0, 0, 4)
        });
        kp.Children.Add(new TextBlock
        {
            Text = "• 每个分类最新的 1 份自动快照\n"
                 + "• 全部「手动备份」及「恢复备份前自动存档」\n"
                 + "• 座位一步撤销、座位包撤销回执引用的备份",
            FontSize = 11.5, Foreground = BackupWindowStyles.Hex("#475467"), LineHeight = 20
        });
        keep.Child = kp;
        body.Children.Add(keep);

        root.Children.Add(body);
        Content = root;
        GlassChrome.Prepare(this);
    }
}

static class BackupWindowStyles
{
    public static SolidColorBrush Hex(string s) => BackupWindowHex(s);
    static SolidColorBrush BackupWindowHex(string s)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); }
        catch { return Brushes.WhiteSmoke; }
    }
    public static Button Button(string text, string bg, string border, Brush? fg = null)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(13, 7, 13, 7),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 12.5,
            Background = Hex(bg),
            BorderBrush = Hex(border)
        };
        if (fg != null) b.Foreground = fg;
        return b;
    }
}
