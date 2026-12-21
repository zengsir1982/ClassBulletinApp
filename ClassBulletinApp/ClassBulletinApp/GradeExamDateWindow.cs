using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Grades;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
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
/// 考试时间（v1.2）：
/// <para>· 补录模式（默认）：列出缺日期的考次，逐个补；</para>
/// <para>· 导入前模式（preImport）：只问一个日期，给本次导入的考次用；留空 = 自动识别（标题 / 文件名 / 表内）。</para>
/// 考试时间是成长轨迹时间轴和入学届推算的依据；格式 2026-04-10（有日更准）或 2026-04。
/// 本窗口只改内存里的考次，由调用方 SaveBook 落盘。
/// </summary>
public class GradeExamDateWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush BadBrush = new(Color.FromRgb(0xDC, 0x26, 0x26));

    readonly List<Row> _rows = new();
    readonly bool _preImport;
    readonly TextBox _preBox = new() { Width = 160, FontSize = 13, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock _status = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    public bool Changed { get; private set; }
    /// <summary>导入前模式：用户点「开始导入」时为 false 取消；<see cref="InputDate"/> 为指定日期（空串 = 自动识别）。</summary>
    public bool Cancelled { get; private set; } = true;
    /// <summary>导入前模式用：用户填的日期（空串 = 不指定、自动识别）。</summary>
    public string InputDate { get; private set; } = "";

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

    class Row
    {
        public GradeExam Exam = null!;
        public TextBox Box = null!;
    }

    /// <summary>
    /// 补录模式：只列这些考次（按 Id）里没日期的；onlyExamIds 传 null = 扫全部考次。
    /// 导入前模式（preImport）：只问一个日期，不列考次。
    /// </summary>
    public GradeExamDateWindow(GradeBook book, IEnumerable<string>? onlyExamIds = null, bool preImport = false)
    {
        _preImport = preImport;
        Title = preImport ? "导入成绩表 · 考试时间" : "补考试时间";
        Width = preImport ? 520 : 560; Height = preImport ? 300 : 460; MinWidth = 420; MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
        Padding = new Thickness(20, 14, 20, 14);

        var root = new StackPanel();
        if (preImport)
        {
            root.Children.Add(Lbl("这次导入的考试时间", 18, true));
            var tip = Lbl("考试时间是成长轨迹时间轴和「入学届」推算的依据。表格里本身有日期会优先识别（标题 / 文件名 / 表内单元格）；这里填了就以这里为准。留空 = 自动识别。", 12, false, Muted);
            tip.Margin = new Thickness(0, 2, 0, 12);
            root.Children.Add(tip);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(Lbl("考试时间（可空）", 12.5));
            row.Children.Add(_preBox);
            row.Children.Add(Lbl("格式 2026-04-10 或 2026-04", 11.5, false, Muted));
            root.Children.Add(row);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
            bar.Children.Add(Btn("开始导入", SavePreImport, primary: true));
            bar.Children.Add(Btn("取消", () => { Cancelled = true; Close(); }));
            root.Children.Add(bar);
            root.Children.Add(_status);
            Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
            _preBox.Focus();
            return;
        }

        root.Children.Add(Lbl("补考试时间", 18, true));
        var tip2 = Lbl("这些考次没识别到考试时间（标题 / 文件名 / 表内都没有）。成长轨迹时间轴和「入学届」推算都靠它，请补上。格式：2026-04-10（有日更准）或 2026-04。", 12, false, Muted);
        tip2.Margin = new Thickness(0, 2, 0, 10);
        root.Children.Add(tip2);

        var ids = onlyExamIds?.Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        var list = book.Exams
            .Where(e => string.IsNullOrWhiteSpace(e.Date))
            .Where(e => ids == null || ids.Contains(e.Id))
            .OrderBy(e => e.Title, StringComparer.Ordinal)
            .ToList();

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 260 };
        var panel = new StackPanel();
        foreach (var e in list)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(Lbl(e.Title, 12.5, false, Ink));
            var box = new TextBox { Width = 130, Margin = new Thickness(12, 0, 0, 0), FontSize = 12.5 };
            box.Text = "";
            row.Children.Add(box);
            panel.Children.Add(row);
            _rows.Add(new Row { Exam = e, Box = box });
        }
        scroll.Content = panel;
        root.Children.Add(scroll);

        if (_rows.Count == 0)
            root.Children.Add(Lbl("全部考次都已有考试时间，不用补。", 12.5, false, Muted));

        var bar2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        bar2.Children.Add(Btn("保存", Save, primary: true));
        bar2.Children.Add(Btn("全部跳过", () => { Changed = false; Close(); }));
        root.Children.Add(bar2);
        root.Children.Add(_status);
        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
    }

    void SavePreImport()
    {
        var t = (_preBox.Text ?? "").Trim();
        if (t.Length > 0)
        {
            var d = GradeImporter.ParseExamDate(t);
            if (d.Length == 0)
            {
                _status.Foreground = BadBrush;
                _status.Text = "格式认不出来（请用 2026-04-10 或 2026-04），或留空自动识别。";
                return;
            }
            InputDate = d;
        }
        else InputDate = "";
        Cancelled = false;
        Close();
    }

    void Save()
    {
        int n = 0; var bad = new List<string>();
        foreach (var r in _rows)
        {
            var t = (r.Box.Text ?? "").Trim();
            if (t.Length == 0) continue;
            var d = GradeImporter.ParseExamDate(t);
            if (d.Length == 0) { bad.Add(r.Exam.Title); continue; }
            r.Exam.Date = d;
            n++;
        }
        if (bad.Count > 0)
        {
            _status.Foreground = BadBrush;
            _status.Text = "这些格式认不出来（请用 2026-04-10 或 2026-04）：" + string.Join("、", bad);
            return;
        }
        Changed = n > 0;
        Close();
    }
}
