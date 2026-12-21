using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using ScheduleCore.Grades;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using FontWeights = System.Windows.FontWeights;
using Thickness = System.Windows.Thickness;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;

namespace ClassBulletinApp;

/// <summary>
/// 成绩口径设置（v1.4 从成绩中心工具栏抽成独立窗口，新入口在「新建考试」弹窗的「成绩口径」卡片里）。
/// 只改内存里的 _book.Settings（点「保存」时 Changed=true），由调用方负责重算与落盘。
/// </summary>
public class GradeCaliberWindow : Window
{
    static readonly SolidColorBrush Ink = new(Color.FromRgb(0x0F, 0x17, 0x2A));
    static readonly SolidColorBrush Muted = new(Color.FromRgb(0x64, 0x74, 0x8B));
    static readonly SolidColorBrush Bad = new(Color.FromRgb(0xB9, 0x1C, 0x1C));

    readonly GradeBook _book;
    public bool Changed { get; private set; }

    static TextBlock Lbl(string t, double size = 12.5, bool bold = false, Brush? fg = null) => new()
    {
        Text = t, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = fg ?? Ink, TextWrapping = TextWrapping.Wrap
    };

    public GradeCaliberWindow(GradeBook book)
    {
        _book = book;
        var st = book.Settings;

        Title = "成绩口径设置";
        Width = 600; SizeToContent = SizeToContent.Height; MaxHeight = 760;
        MinWidth = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");

        var root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 4, 0) };
        root.Children.Add(Lbl("成绩口径设置", 18, true));
        root.Children.Add(new TextBlock
        {
            Text = "这些开关是全局口径（对本机全部考次生效）· 保存后由成绩中心统一重算并落盘",
            FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6)
        });

        void Head(string t) => root.Children.Add(new TextBlock
        {
            Text = t, FontWeight = FontWeights.Bold, FontSize = 13.5, Foreground = Ink,
            Margin = new Thickness(0, 14, 0, 6)
        });
        CheckBox Chk(string t, bool v, string? tip = null)
        {
            var c = new CheckBox { Content = t, IsChecked = v, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 4) };
            if (tip != null) c.ToolTip = tip;
            root.Children.Add(c);
            return c;
        }
        TextBox Txt(string label, string v, string tip)
        {
            root.Children.Add(new TextBlock
            {
                Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ink,
                Margin = new Thickness(0, 10, 0, 2)
            });
            root.Children.Add(new TextBlock { Text = tip, FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            var x = new TextBox
            {
                Text = v, Width = 220, Height = 28, Padding = new Thickness(6, 3, 6, 3),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center
            };
            root.Children.Add(x);
            return x;
        }

        // ── 统计口径 ──
        Head("统计口径");
        var cZero = Chk("0 分计入实考（默认开；关了与学校年级统计表一致）", st.CountZeroAsAttended);
        var cSchool = Chk("显示校排（明细列，与成绩中心勾选框同一个开关）", st.ShowSchoolRank);
        var cLeague = Chk("显示联排（明细 / 导出）", st.ShowLeagueRank);
        var cMaskName = Chk("导出时姓名脱敏（林*满）", st.MaskNameOnExport);
        var cMaskNo = Chk("导出时考号脱敏（5625••07）", st.MaskExamNo);
        var cCaliber = Chk("导出成绩单附一行当前口径", st.ExportCaliberLine);

        // ── 科任权限 ──
        Head("科任权限（三开关 · 不按班分别设）");
        var cAll = Chk("科任可看本班全科（横向对比）", st.SubjectSeeAllSubjects);
        var cNotes = Chk("科任可看其他老师的备注", st.SubjectSeeOtherNotes,
            "科任老师默认只看自己学科的辅导备注（本科 / 通用恒可见）；打开后也能看其他老师的备注。逐题诊断 / 成长轨迹 / 辅导清单 / 明细右栏均按此过滤。");
        var cExpAll = Chk("科任可导出全班明细", st.SubjectExportAllDetails);
        root.Children.Add(new TextBlock
        {
            Text = "说明：①「看本班全科（横向对比）」决定科任能否看别科分数与合成总分；②「看其他老师的备注」决定科任能否在逐题诊断「加入辅导名单」、成长轨迹「辅导备注」、明细右栏 / 辅导清单里看到别科备注（默认只看本科 / 通用）；③「导出全班明细」决定科任能否导出整班成绩单。辅导备注只存本机 grades.json，不进数据包、不上传。",
            FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, LineHeight = 19, Margin = new Thickness(0, 6, 0, 2)
        });

        // ── 等级与临界 ──
        Head("等级与临界");
        root.Children.Add(new TextBlock { Text = "同场 G / 无 G 等级不同时：", FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 0, 0, 4) });
        var policy = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left, Height = 28 };
        policy.Items.Add("以导入版本的等级列为准（默认，标注来源）");
        policy.Items.Add("按本机线重算等级");
        policy.SelectedIndex = st.GradeBandPolicy == "Recalc" ? 1 : 0;
        root.Children.Add(policy);
        var tMargin = Txt("临界幅度（单科）", st.CriticalMargin.ToString("0.##", CultureInfo.InvariantCulture), "单科临界幅度（分，默认 4）：及格线 / 等级线上下多少分内算临界生");
        var tTotalMargin = Txt("总分临界幅度", st.TotalCriticalMargin.ToString("0.##", CultureInfo.InvariantCulture), "总分临界幅度（分，默认 8）");
        var tAnchors = Txt("目标锚点（5 档）", string.Join(",", st.CoverAnchors.Take(5).Select(a => a.ToString("0.##", CultureInfo.InvariantCulture))),
            "等级目标人数锚点（5 档，默认 10,25,25,20,20 → 累计 10/35/60/80%；按累计口径换算各班目标）");
        var tCapBp = Txt("B+ 线封顶（%）", (st.CapBPlus * 100m).ToString("0.##", CultureInfo.InvariantCulture), "B+ 线最多到满分的百分之几（默认 75）");
        var tCapB = Txt("B 线封顶（%）", (st.CapB * 100m).ToString("0.##", CultureInfo.InvariantCulture), "B 线最多到满分的百分之几（默认 60）");

        root.Children.Add(new TextBlock
        {
            Text = "", FontSize = 12, Foreground = Bad, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
        });

        // ── 底部按钮 ──
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancelBtn = new Button { Content = "取消", Width = 78, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 10, 0), IsCancel = true, Cursor = System.Windows.Input.Cursors.Hand };
        var okBtn = new Button
        {
            Content = "保存口径", Width = 104, Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8)), Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand
        };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);
        root.Children.Add(btns);

        cancelBtn.Click += (_, _) => Close();
        okBtn.Click += (_, _) =>
        {
            if (!decimal.TryParse(tMargin.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var m1) || m1 < 0 || m1 > 30
                || !decimal.TryParse(tTotalMargin.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var m2) || m2 < 0 || m2 > 60)
            {
                MessageBox.Show(this, "临界幅度请填 0–30（单科）/ 0–60（总分）的数字。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var parts = tAnchors.Text.Split(new[] { ',', '，', ' ', '/', ';' }, StringSplitOptions.RemoveEmptyEntries);
            var anchors = new decimal[5];
            bool okA = parts.Length == 5;
            for (int i = 0; i < 5 && okA; i++)
                okA = decimal.TryParse(parts[i], NumberStyles.Number, CultureInfo.InvariantCulture, out anchors[i]) && anchors[i] >= 0 && anchors[i] <= 100;
            if (!okA || anchors.Sum() <= 0 || anchors.Sum() > 100)
            {
                MessageBox.Show(this, "目标锚点要填 5 个非负数字，合计 ≤ 100（默认 10,25,25,20,20）。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!decimal.TryParse(tCapBp.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var bp) || bp <= 0 || bp >= 100
                || !decimal.TryParse(tCapB.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var b) || b <= 0 || b >= 100 || b > bp)
            {
                MessageBox.Show(this, "封顶请填百分比（B+ 默认 75、B 默认 60，且 B ≤ B+）。", "成绩口径", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            st.CountZeroAsAttended = cZero.IsChecked == true;
            st.ShowSchoolRank = cSchool.IsChecked == true;
            st.ShowLeagueRank = cLeague.IsChecked == true;
            st.MaskNameOnExport = cMaskName.IsChecked == true;
            st.MaskExamNo = cMaskNo.IsChecked == true;
            st.ExportCaliberLine = cCaliber.IsChecked == true;
            st.SubjectSeeAllSubjects = cAll.IsChecked == true;
            st.SubjectSeeOtherNotes = cNotes.IsChecked == true;
            st.SubjectExportAllDetails = cExpAll.IsChecked == true;
            st.CriticalMargin = m1; st.TotalCriticalMargin = m2;
            st.CoverAnchors = anchors; st.CapBPlus = bp / 100m; st.CapB = b / 100m;
            st.GradeBandPolicy = policy.SelectedIndex == 1 ? "Recalc" : "ImportedVersion";
            Changed = true;
            Close();
        };

        Content = new Border
        {
            Padding = new Thickness(22, 16, 22, 16),
            Child = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
    }
}
