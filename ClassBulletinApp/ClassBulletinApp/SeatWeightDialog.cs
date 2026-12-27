using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScheduleCore.Seat;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;

namespace ClassBulletinApp;

/// <summary>r342：个人抽人倍率（个别学生更多 / 更少机会；1 = 不变，0.1~10）。</summary>
internal static class SeatWeightDialog
{
    public static bool Ask(Window owner, SeatSettings st, SeatRoster roster)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "个人抽人倍率", 460, 560, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new Grid { Margin = new Thickness(20, 16, 20, 14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new StackPanel();
        head.Children.Add(SeatUi.Lbl("个人抽人倍率", 16, true));
        head.Children.Add(SeatUi.Lbl("倍率 1 = 不变；小于 1 更少抽中（如 0.6），大于 1 更多机会（如 1.5），范围 0.1~10。留空或 1 表示不单独设置。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var list = new StackPanel();
        foreach (var stu in roster.ActiveStudents.OrderBy(s => s.StudentNo, StringComparer.Ordinal))
        {
            double cur = st.DrawStudentWeights != null && st.DrawStudentWeights.TryGetValue(stu.StudentId, out double v) && v > 0 ? v : 1.0;
            var tb = new TextBox { Text = cur.ToString("0.##"), Width = 58, Height = 26, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            boxes[stu.StudentId] = tb;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var nm = SeatUi.Lbl(string.IsNullOrEmpty(stu.StudentNo) ? stu.Name : $"{stu.StudentNo} · {stu.Name}", 12.5, false, SeatUi.Ink);
            nm.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(nm, 0);
            row.Children.Add(nm);
            Grid.SetColumn(tb, 1);
            row.Children.Add(tb);
            list.Children.Add(row);
        }
        if (list.Children.Count == 0) list.Children.Add(SeatUi.Lbl("名单为空。", 12, false, SeatUi.Muted));
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
        Grid.SetRow(sv, 1);
        root.Children.Add(sv);

        var ok = SeatUi.Btn("保存倍率", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        var footer = SeatUi.DialogFooter(ok, cancel);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        ok.Click += (_, _) =>
        {
            var dict = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var kv in boxes)
            {
                if (!double.TryParse(kv.Value.Text.Trim(), out double v)) continue;
                v = SeatR342.ClampWeight(v);
                if (Math.Abs(v - 1.0) > 1e-9) dict[kv.Key] = v;
            }
            st.DrawStudentWeights = dict;
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        w.Content = root;
        return w.ShowDialog() == true;
    }
}
