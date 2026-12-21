using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using FontFamily = System.Windows.Media.FontFamily;
using Thickness = System.Windows.Thickness;
using Brushes = System.Windows.Media.Brushes;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 离校清理（v1.2）：找出「多数已升级、少数滞留原班」的学生（如七年级22班 51 人升八年级、剩 3 人转学），
/// 让老师自己决定保留还是从花名册移除。**只删花名册条目，不删成绩**。
/// </summary>
public class GradeLeftBehindWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush WarnBrush = new(Color.FromRgb(0xB4, 0x53, 0x09));
    static readonly SolidColorBrush OkBrush = new(Color.FromRgb(0x15, 0x80, 0x3D));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));

    readonly GradeBook _book;
    readonly Action _save;
    readonly Action? _after;
    readonly List<Item> _items = new();
    readonly TextBlock _status = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    public bool Changed { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    static Button Btn(string t, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = t, Padding = new Thickness(14, 6, 14, 6), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0),
            Background = primary ? Primary : Brushes.White, Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Primary : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    class Item
    {
        public RosterStudent Stu = null!;
        public CheckBox Chk = null!;
        public string ClassKey = "";
        public string PromotedTo = "";
    }

    public GradeLeftBehindWindow(GradeBook book, Action save, Action? after = null)
    {
        _book = book; _save = save; _after = after;
        Title = "离校清理（转学 / 滞留学生）";
        Width = 620; Height = 520; MinWidth = 500; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        var root = new StackPanel();
        root.Children.Add(Lbl("离校清理", 18, true));
        var tip = Lbl("这些班多数同学已升到高年级同班号，但还有少数同学留在原班（通常是转学 / 离校）。是否清理由你决定——只删花名册条目，成绩和成绩单都保留。不勾 = 保留。", 12, false, Muted);
        tip.Margin = new Thickness(0, 2, 0, 10);
        root.Children.Add(tip);

        var left = GradeRoster.FindLeftBehind(book);
        if (left.Count == 0)
        {
            root.Children.Add(Lbl("当前没有「多数已升级、少数滞留」的班，不用清理。", 12.5, false, OkBrush));
            root.Children.Add(Btn("关闭", () => Close(), primary: true));
            Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
            return;
        }

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 320 };
        var panel = new StackPanel();
        foreach (var c in left)
        {
            var head = Lbl($"{c.ClassKey}：{c.PromotedCount} 人已升到 {c.PromotedTo}，剩 {c.LeftCount} 人未升（可能转学）", 12.5, true, WarnBrush);
            head.Margin = new Thickness(0, 8, 0, 2);
            panel.Children.Add(head);
            foreach (var s in c.LeftStudents)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 2, 0, 2) };
                var chk = new CheckBox { IsChecked = false, Content = $"{s.Name} · 考号 {s.ExamNo} · 当前 {s.ClassKey}", FontSize = 12.5 };
                row.Children.Add(chk);
                panel.Children.Add(row);
                _items.Add(new Item { Stu = s, Chk = chk, ClassKey = c.ClassKey, PromotedTo = c.PromotedTo });
            }
        }
        scroll.Content = panel;
        root.Children.Add(scroll);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        bar.Children.Add(Btn("全部勾选", () => { foreach (var i in _items) i.Chk.IsChecked = true; }));
        bar.Children.Add(Btn("全部不勾（保留）", () => { foreach (var i in _items) i.Chk.IsChecked = false; }));
        bar.Children.Add(Btn("移除勾选的", DoRemove, primary: true));
        bar.Children.Add(Btn("关闭（保留全部）", () => Close()));
        root.Children.Add(bar);
        root.Children.Add(_status);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
    }

    void DoRemove()
    {
        var sel = _items.Where(i => i.Chk.IsChecked == true).ToList();
        if (sel.Count == 0) { _status.Foreground = BadBrush; _status.Text = "没有勾选任何人。不勾 = 保留。"; return; }
        var ok = MessageBox.Show(this,
            $"确认从花名册移除 {sel.Count} 人？\n\n"
            + string.Join("\n", sel.Take(8).Select(i => $"· {i.Stu.Name}（{i.ClassKey}）"))
            + (sel.Count > 8 ? $"\n…等 {sel.Count} 人" : "")
            + "\n\n只删花名册条目，成绩 / 成绩单都保留。想恢复就重新导入该班成绩表并重建花名册。",
            "离校清理", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (ok != MessageBoxResult.OK) return;
        int n = GradeRoster.RemoveFromRoster(_book, sel.Select(i => i.Stu.StableId), out var err);
        Changed |= n > 0;
        if (n > 0) _save();
        _after?.Invoke();
        _status.Foreground = n > 0 ? OkBrush : BadBrush;
        _status.Text = n > 0
            ? $"已从花名册移除 {n} 人（成绩保留）。"
            : ("没改成：" + err);
        // 移除后关窗，让主窗口刷新
        if (n > 0) Close();
    }
}
