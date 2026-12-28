using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ClassBulletinApp;

/// <summary>
/// 界面控件「被吃掉 / 被裁切」自动体检（诊断用）。
///
/// <para>检查项：① 可见的文字或交互控件实际尺寸为 0；② 不换行也不省略的 TextBlock 文字宽度
/// 超出可用宽度（文字被截断）；③ 可见交互控件 / 文字超出最近的裁剪容器边界（被父容器裁掉）。</para>
///
/// <para>ScrollViewer / DataGrid 内部由滚动和列裁剪负责，跳过；测前先把窗口 Show 到屏幕外并
/// UpdateLayout，使 WPF 完成真实的测量与排列。</para>
/// </summary>
internal static class UiLayoutAudit
{
    public static List<string> Inspect(Window window, string tag)
    {
        var issues = new List<string>();
        try
        {
            window.UpdateLayout();
            Walk(window, tag, issues);
        }
        catch (Exception ex)
        {
            issues.Add(tag + ": 体检异常 " + ex.Message);
        }
        return issues;
    }

    static string Describe(DependencyObject o)
    {
        if (o is TextBlock t && !string.IsNullOrWhiteSpace(t.Text))
            return $"TextBlock「{Short(t.Text)}」";
        if (o is Button b) return $"Button「{Short(TextOf(b.Content))}」";
        if (o is CheckBox c) return $"CheckBox「{Short(TextOf(c.Content))}」";
        if (o is ComboBox cb) return $"ComboBox「{Short(cb.Text)}」";
        if (o is TextBox tb) return $"TextBox「{Short(tb.Text)}」";
        return o.GetType().Name;
    }

    static string TextOf(object? content)
        => content is string s ? s
        : content is TextBlock t ? t.Text ?? ""
        : content is FrameworkElement fe && fe.Tag is string tag ? tag : "";

    static string Short(string s)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 26 ? s[..26] + "…" : s;
    }

    static bool IsContent(FrameworkElement fe)
        => (fe is TextBlock t && !string.IsNullOrWhiteSpace(t.Text))
           || fe is Button || fe is CheckBox || fe is ComboBox || fe is TextBox;

    static bool InScrollOrGrid(DependencyObject o)
    {
        for (var p = VisualTreeHelper.GetParent(o); p != null; p = VisualTreeHelper.GetParent(p))
            if (p is ScrollViewer || p is DataGrid) return true;
        return false;
    }

    static FrameworkElement? ClippingAncestor(DependencyObject o)
    {
        for (var p = VisualTreeHelper.GetParent(o); p != null; p = VisualTreeHelper.GetParent(p))
            if (p is FrameworkElement fe && fe.ClipToBounds) return fe;
        return null;
    }

    static void Walk(DependencyObject parent, string tag, List<string> issues)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement visible && visible.Visibility == Visibility.Visible)
            {
                FrameworkElement fe = visible;
                if (IsContent(fe))
                {
                    string desc = Describe(fe);
                    if (fe.ActualWidth < 1 || fe.ActualHeight < 1)
                        issues.Add($"{tag}: 控件被吃掉(0尺寸) {desc}");
                    else if (child is TextBlock tb && tb.TextTrimming == TextTrimming.None
                        && tb.TextWrapping == TextWrapping.NoWrap
                        && tb.DesiredSize.Width - tb.Margin.Left - tb.Margin.Right > tb.ActualWidth + 2)
                        issues.Add($"{tag}: 文字被截断 {desc} 需 {tb.DesiredSize.Width - tb.Margin.Left - tb.Margin.Right:F0}px / 实得 {tb.ActualWidth:F0}px");

                    if (!InScrollOrGrid(fe) && fe.ActualWidth >= 1 && fe.ActualHeight >= 1)
                    {
                        var clip = ClippingAncestor(fe);
                        if (clip != null && clip.ActualWidth >= 1 && clip.ActualHeight >= 1)
                        {
                            try
                            {
                                var rect = new Rect(new System.Windows.Point(0, 0), new System.Windows.Size(fe.ActualWidth, fe.ActualHeight));
                                var transformed = fe.TransformToVisual(clip).TransformBounds(rect);
                                var bounds = new Rect(0, 0, clip.ActualWidth, clip.ActualHeight);
                                if (transformed.Right > bounds.Right + 2 || transformed.Bottom > bounds.Bottom + 2
                                    || transformed.Left < bounds.Left - 2 || transformed.Top < bounds.Top - 2)
                                    issues.Add($"{tag}: 控件超出裁剪容器 {desc} ({transformed.X:F0},{transformed.Y:F0},{transformed.Width:F0}×{transformed.Height:F0}) / 容器 {bounds.Width:F0}×{bounds.Height:F0}");
                            }
                            catch (InvalidOperationException) { }
                        }
                    }
                }
                Walk(child, tag, issues);
            }
        }
    }
}
