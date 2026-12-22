using System;
using System.Collections.Generic;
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
/// 题目知识点标签（v1.6）：逐题填写知识点（可多个，用「、」隔开），支持 Excel 表格导入 / 导出模板。
/// 只改内存里 <see cref="ExamItemSet"/> 的 <see cref="ItemDef.KnowledgeTag"/>；点「保存」时 Changed=true，
/// 由成绩中心保存成绩册并刷新逐题诊断。取消 / 关闭窗口时还原原标签（不留下半截改动）。
/// </summary>
public class GradeKnowledgeWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Primary = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    static readonly SolidColorBrush Line = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    static readonly SolidColorBrush HeadBg = new(Color.FromRgb(0xF1, 0xF5, 0xF9));

    readonly GradeExam _exam;
    readonly ExamItemSet _set;
    readonly List<string?> _origTags;
    readonly TextBox[] _boxes;
    public bool Changed { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, TextWrapping = TextWrapping.Wrap
    };

    void ApplyTextsToSet()
    {
        for (int i = 0; i < _set.Items.Count; i++)
        {
            string tag = GradeKnowledge.NormalizeTagText((i < _boxes.Length ? _boxes[i].Text : null));
            _set.Items[i].KnowledgeTag = tag.Length == 0 ? null : tag;
        }
    }

    void RestoreTags()
    {
        for (int i = 0; i < _set.Items.Count && i < _origTags.Count; i++) _set.Items[i].KnowledgeTag = _origTags[i];
    }

    public GradeKnowledgeWindow(GradeExam exam, ExamItemSet set)
    {
        _exam = exam;
        _set = set;
        _origTags = set.Items.Select(i => i.KnowledgeTag).ToList();
        _boxes = new TextBox[set.Items.Count];

        Title = $"知识点标签 · {set.Subject}";
        Width = 660; SizeToContent = SizeToContent.Height; MaxHeight = 760; MinWidth = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        var root = new StackPanel();
        root.Children.Add(Lbl($"知识点标签 · {exam.Title} · {set.Subject}（{set.Items.Count} 列）", 17, true));
        var tip = Lbl("给每道题填知识点：可填多个，用「、」隔开（如「二次函数、顶点式」）；题组列（如 一.11-15）标签作用于整组。"
                      + "支持表格导入：表头只要认得「题号」「知识点」两列即可；题号留空行会跳过，知识点留空 = 清除该题标签。",
            12, false, Muted);
        tip.Margin = new Thickness(0, 4, 0, 10);
        root.Children.Add(tip);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var bImport = new Button { Content = "从表格导入…", Height = 28, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand };
        var bExport = new Button { Content = "导出标签表（模板）…", Height = 28, Padding = new Thickness(10, 0, 10, 0), Cursor = Cursors.Hand };
        tools.Children.Add(bImport);
        tools.Children.Add(bExport);
        root.Children.Add(tools);

        // 表头
        Grid HeadRow(string a, string b, string c, string d, bool header)
        {
            var g = new Grid { Background = header ? HeadBg : Brushes.Transparent, Margin = new Thickness(0, 0, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            void Put(int col, string t, bool bold)
            {
                var tb = new TextBlock { Text = t, FontSize = 12, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Foreground = bold ? Ink : Brushes.Black, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
                Grid.SetColumn(tb, col);
                g.Children.Add(tb);
            }
            Put(0, a, header); Put(1, b, header); Put(2, c, header); Put(3, d, header);
            g.Margin = header ? new Thickness(0, 0, 0, 2) : new Thickness(0, 1, 0, 1);
            g.Height = header ? 26 : 30;
            return g;
        }

        var listPanel = new StackPanel();
        listPanel.Children.Add(HeadRow("题号", "题型", "满分", "知识点（多个用「、」隔开）", true));
        for (int i = 0; i < set.Items.Count; i++)
        {
            var def = set.Items[i];
            var row = HeadRow(def.Code, def.Type == "ItemGroup" ? $"题组×{def.GroupSize}" : "题", def.FullScore.ToString("0.#"), "", false);
            var box = new TextBox
            {
                Text = def.KnowledgeTag ?? "", Height = 26, Padding = new Thickness(5, 2, 5, 2),
                VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12.5
            };
            Grid.SetColumn(box, 3);
            row.Children.Add(box);
            _boxes[i] = box;
            listPanel.Children.Add(row);
        }
        var scroll = new ScrollViewer
        {
            Content = listPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 420, Padding = new Thickness(0, 0, 8, 0)
        };
        var listCard = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10, 12, 10), Child = scroll
        };
        root.Children.Add(listCard);

        var note = Lbl("保存后可在「逐题诊断」右栏看到按知识点聚合的掌握率与薄弱知识点；标注了知识点的题也会带进「导出逐题统计」。表格导入一次可导整科（题号按当前逐题表的题号匹配）。", 11.5, false, Muted);
        note.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(note);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var bCancel = new Button { Content = "取消", Width = 76, Height = 30, Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand };
        var bSave = new Button { Content = "保存", Width = 90, Height = 30, Cursor = Cursors.Hand, Background = Primary, Foreground = Brushes.White, BorderThickness = new Thickness(0) };
        btns.Children.Add(bCancel);
        btns.Children.Add(bSave);
        root.Children.Add(btns);

        bImport.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "导入知识点标签表", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx" };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var r = GradeKnowledge.Import(_set, dlg.FileName);
                for (int i = 0; i < _set.Items.Count; i++) _boxes[i].Text = _set.Items[i].KnowledgeTag ?? "";
                string head = r.Changed
                    ? $"已导入：{r.Tagged} 题打标签、{r.Cleared} 题清除、{r.Unchanged} 题未变（还有 {r.RowsSkipped} 行空白已跳过）。"
                    : "表格里没有需要改动的知识点标签。";
                string msg = head + (r.Errors.Count > 0 ? $"\n\n以下 {r.Errors.Count} 行未导入：\n" + string.Join("\n", r.Errors.Take(10)) + (r.Errors.Count > 10 ? "\n…" : "") : "");
                MessageBox.Show(this, msg, "知识点标签", MessageBoxButton.OK, r.Errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导入失败：" + ex.Message, "知识点标签", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        bExport.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出知识点标签表（模板）", Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                FileName = $"{SafeName(exam.Title)}_{set.Subject}_知识点标签表.xlsx", DefaultExt = ".xlsx", AddExtension = true
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                ApplyTextsToSet();
                GradeKnowledge.ExportTemplate(_set, dlg.FileName, $"{exam.Title} · {set.Subject} · 知识点标签");
                MessageBox.Show(this, $"已导出 {set.Items.Count} 列（题号 / 题型 / 满分 / 知识点）。\n可在表里填好「知识点」列后，再点「从表格导入…」。\n文件：{dlg.FileName}",
                    "知识点标签", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导出失败：" + ex.Message, "知识点标签", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        bCancel.Click += (_, _) => { Changed = false; RestoreTags(); Close(); };
        bSave.Click += (_, _) =>
        {
            int changed = 0;
            for (int i = 0; i < _set.Items.Count; i++)
            {
                string tag = GradeKnowledge.NormalizeTagText(_boxes[i].Text);
                string? newTag = tag.Length == 0 ? null : tag;
                if (_set.Items[i].KnowledgeTag != newTag) changed++;
                _set.Items[i].KnowledgeTag = newTag;
            }
            if (changed > 0) _set.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            Changed = changed > 0;
            Close();
        };

        Content = new Border { Padding = new Thickness(22, 16, 22, 16), Child = root };
    }

    static string SafeName(string s)
        => string.Join("_", (s ?? "").Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
}
