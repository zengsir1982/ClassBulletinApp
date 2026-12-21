using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using Thickness = System.Windows.Thickness;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;

namespace ClassBulletinApp;

/// <summary>
/// 达标率排位权重设置（v1.5）：A+ / B+ / B / 平均分 四项。
/// 只改内存里的 RankWeights，点「保存」时 Changed=true，由调用方保存成绩册并重算排位。
/// </summary>
public class GradeRankWeightWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));

    readonly RankWeights _w;
    readonly TextBox[] _boxes = new TextBox[4];
    public bool Changed { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, TextWrapping = TextWrapping.Wrap
    };

    public GradeRankWeightWindow(RankWeights weights)
    {
        _w = weights;
        Title = "达标率排位权重";
        Width = 540; SizeToContent = SizeToContent.Height; MaxHeight = 720; MinWidth = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        var root = new StackPanel();
        root.Children.Add(Lbl("达标率排位权重", 19, true));
        var tip = Lbl("各项得分 = 权重 × 达标率，达标率 = 达标人数 ÷ 目标人数（可超 100%，超了按满分封顶）。班级总分 = 各科四项得分累加。", 12, false, Muted);
        tip.Margin = new Thickness(0, 4, 0, 12);
        root.Children.Add(tip);

        var card = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14)
        };
        var cp = new StackPanel();
        var vals = _w.Values();
        string[] hints =
        {
            "A+ 达标率 = 达到 A+ 线及以上人数 ÷ A+ 目标人数；得分 = 权重 × 达标率（默认 10 分）",
            "B+ 达标率 = 达到 B+ 线及以上人数 ÷ B+ 目标人数；得分 = 权重 × 达标率（默认 20 分）",
            "B 达标率 = 达到 B 线及以上人数 ÷ B 目标人数；得分 = 权重 × 达标率（默认 10 分）",
            "平均分率 = 本班均分 ÷ 全年级均分（>1 按 1 算）；得分 = 权重 × 平均分率（默认 10 分）"
        };
        for (int i = 0; i < 4; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            row.Children.Add(Lbl(RankWeights.Names[i] + "权重", 12.5, true));
            _boxes[i] = new TextBox
            {
                Text = vals[i].ToString("0.##", CultureInfo.InvariantCulture), Width = 90, Height = 28,
                Margin = new Thickness(10, 0, 10, 0), Padding = new Thickness(6, 3, 6, 3),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            row.Children.Add(_boxes[i]);
            row.Children.Add(Lbl("分", 12, false, Muted));
            cp.Children.Add(row);
            var h = Lbl(hints[i], 11.5, false, Muted);
            h.Margin = new Thickness(0, -6, 0, 10);
            cp.Children.Add(h);
        }
        card.Child = cp;
        root.Children.Add(card);

        var note = Lbl("例：某班该科 A+ 目标 5 人实达 3 人（60%）、B+ 目标 15 人实达 16 人（107%，封顶 100%）、B 目标 20 人实达 18 人（90%）→ 得分 10×0.6 + 20×1 + 10×0.9 = 35 分（再加均分得分）。", 11.5, false, Muted);
        note.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(note);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var bCancel = new Button { Content = "取消", Width = 76, Height = 30, Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand };
        bCancel.Click += (_, _) => { Changed = false; Close(); };
        var bSave = new Button
        {
            Content = "保存", Width = 90, Height = 30, Cursor = Cursors.Hand,
            Background = Primary, Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        bSave.Click += (_, _) =>
        {
            var parsed = new decimal[4];
            for (int i = 0; i < 4; i++)
            {
                if (!decimal.TryParse(_boxes[i].Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out parsed[i]) || parsed[i] < 0 || parsed[i] > 1000)
                {
                    MessageBox.Show(this, $"{RankWeights.Names[i]}权重请填 0 ~ 1000 的数字。", "达标率权重", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            string err = _w.ValidateError(out _);
            if (err.Length > 0) { MessageBox.Show(this, err, "达标率权重", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            _w.Apply(parsed);
            Changed = true;
            Close();
        };
        btns.Children.Add(bCancel);
        btns.Children.Add(bSave);
        root.Children.Add(btns);

        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
    }
}
