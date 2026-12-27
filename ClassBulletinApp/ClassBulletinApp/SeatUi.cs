using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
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
using ComboBox = System.Windows.Controls.ComboBox;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using CheckBox = System.Windows.Controls.CheckBox;
using ListBox = System.Windows.Controls.ListBox;
using TextWrapping = System.Windows.TextWrapping;

namespace ClassBulletinApp;

/// <summary>座位表模块 WPF 共用样式与控件工厂（严格对齐《座位表考勤_UI设计图_v0.6》设计 token）。</summary>
internal static class SeatUi
{
    static SolidColorBrush Hex(uint rgb) => new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    public static readonly SolidColorBrush Desk = Hex(0xE4E9EE);
    public static readonly SolidColorBrush Ink = Hex(0x1B2836);
    public static readonly SolidColorBrush Body = Hex(0x475467);
    public static readonly SolidColorBrush Muted = Hex(0x667085);
    public static readonly SolidColorBrush Hint = Hex(0x98A2B3);
    public static readonly SolidColorBrush Line = Hex(0xE1E6EE);
    public static readonly SolidColorBrush Paper = Hex(0xFFFFFF);
    public static readonly SolidColorBrush Surface = Hex(0xF4F7FA);
    public static readonly SolidColorBrush CardEdge = Hex(0xDCE3ED);
    public static readonly SolidColorBrush Bar = Hex(0xF1F4F9);
    public static readonly SolidColorBrush Seg = Hex(0xE9EEF3);
    public static readonly SolidColorBrush Hover = Hex(0xEDF1F7);
    public static readonly SolidColorBrush Primary = Hex(0x1E4FA3);
    public static readonly SolidColorBrush PrimaryDark = Hex(0x143A7A);
    public static readonly SolidColorBrush PrimarySoft = Hex(0xE9EFF9);
    public static readonly SolidColorBrush PrimaryBorder = Hex(0xC2D2E9);
    public static readonly SolidColorBrush Success = Hex(0x2E7D4F);
    public static readonly SolidColorBrush SuccessSoft = Hex(0xE8F3EC);
    public static readonly SolidColorBrush SuccessBorder = Hex(0xB7D6C4);
    public static readonly SolidColorBrush Warn = Hex(0xB45309);
    public static readonly SolidColorBrush WarnSoft = Hex(0xFFF6E5);
    public static readonly SolidColorBrush WarnBorder = Hex(0xF0DCB0);
    public static readonly SolidColorBrush Danger = Hex(0xC0392B);
    public static readonly SolidColorBrush DangerSoft = Hex(0xFDE8E8);
    public static readonly SolidColorBrush DangerBorder = Hex(0xE0A0A0);
    public static readonly SolidColorBrush GroupTint = Hex(0xF7F9FC);
    public static readonly SolidColorBrush GhostBorder = Hex(0xC7CFDA);
    public static readonly SolidColorBrush SegmentHover = Hex(0xEDF1F7);

    public static readonly SolidColorBrush[] GroupColors =
    {
        Hex(0x1E4FA3), Hex(0x246E70), Hex(0xB45309), Hex(0x2E7D4F),
        Hex(0x6B46C1), Hex(0x9D174D), Hex(0x475467), Hex(0xB8552A),
        Hex(0x1E4FA3), Hex(0x246E70), Hex(0x9D174D), Hex(0x2E7D4F)
    };

    public static SolidColorBrush ColorOf(string? key)
    {
        int idx = key switch
        {
            "teal" => 1, "amber" => 2, "orange" => 2, "violet" => 4, "rose" => 5,
            "pink" => 5, "blue" => 0, "green" => 3, "lime" => 3, "slate" => 6,
            "cyan" => 1, "coral" => 7,
            _ => 0
        };
        return GroupColors[idx % GroupColors.Length];
    }

    /// <summary>小组标签三色（前景 / 淡底 / 描边），对齐设计稿 .grp-tag。</summary>
    public static (SolidColorBrush Fg, SolidColorBrush Bg, SolidColorBrush Border) TagColors(string? key)
        => key switch
        {
            "teal" or "cyan" => (Hex(0x246E70), Hex(0xE6F3F3), Hex(0xB9DCDC)),
            "amber" or "orange" => (Hex(0xB45309), Hex(0xFFF6E5), Hex(0xF0DCB0)),
            "green" or "lime" => (Hex(0x2E7D4F), Hex(0xE8F3EC), Hex(0xB7D6C4)),
            "violet" => (Hex(0x6B46C1), Hex(0xF1ECFB), Hex(0xD5C7F0)),
            "rose" or "pink" => (Hex(0x9D174D), Hex(0xFCEEF4), Hex(0xEFC6D8)),
            "slate" => (Hex(0x475467), Hex(0xEEF1F5), Hex(0xD7DEE8)),
            "coral" => (Hex(0xB8552A), Hex(0xFDF0EA), Hex(0xF0CBB8)),
            _ => (Hex(0x143A7A), Hex(0xE9EFF9), Hex(0xC2D2E9))
        };

    public static TextBlock Lbl(string text, double size = 12.5, bool bold = false, Brush? fg = null,
        TextAlignment align = TextAlignment.Left, TextWrapping wrap = TextWrapping.NoWrap, Thickness? margin = null)
        => new()
        {
            Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = fg ?? Ink, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = align, TextWrapping = wrap,
            Margin = margin ?? new Thickness(0),
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI")
        };

    public static TextBlock Glyph(string glyph, double size, Brush? fg = null, Thickness? margin = null)
        => new()
        {
            Text = glyph, FontSize = size, Foreground = fg ?? Body,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = margin ?? new Thickness(0),
            IsHitTestVisible = false
        };

    static readonly Dictionary<double, Style> BtnStyles = new();

    /// <summary>扁平圆角按钮样式（覆盖系统默认灰框模板）：圆角、带底/描边，可随时改 Background。</summary>
    public static Style FlatBtnStyle(double radius = 8)
    {
        lock (BtnStyles)
        {
            if (BtnStyles.TryGetValue(radius, out var cached)) return cached;
            var style = new Style(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border), "bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            bd.SetValue(Border.SnapsToDevicePixelsProperty, true);
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(System.Windows.Controls.Control.HorizontalContentAlignmentProperty));
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(System.Windows.Controls.Control.VerticalContentAlignmentProperty));
            bd.AppendChild(cp);
            var tpl = new System.Windows.Controls.ControlTemplate(typeof(Button)) { VisualTree = bd };
            style.Setters.Add(new Setter(System.Windows.Controls.Control.TemplateProperty, tpl));
            var dis = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            dis.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            style.Triggers.Add(dis);
            BtnStyles[radius] = style;
            return style;
        }
    }

    /// <summary>按语义给按钮上色：primary / soft / ghost / plain / link / danger。</summary>
    public static void SetKind(Button b, string kind)
    {
        switch (kind)
        {
            case "primary":
                b.Background = Primary; b.Foreground = Brushes.White; b.BorderBrush = Primary; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.SemiBold; break;
            case "soft":
                b.Background = PrimarySoft; b.Foreground = PrimaryDark; b.BorderBrush = PrimaryBorder; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.SemiBold; break;
            case "ghost":
                b.Background = Paper; b.Foreground = Ink; b.BorderBrush = GhostBorder; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.Normal; break;
            case "plain":
                b.Background = Paper; b.Foreground = Ink; b.BorderBrush = Line; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.Normal; break;
            case "danger":
                b.Background = DangerSoft; b.Foreground = Danger; b.BorderBrush = DangerBorder; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.SemiBold; break;
            case "link":
                b.Background = Brushes.Transparent; b.Foreground = Primary; b.BorderBrush = Brushes.Transparent; b.BorderThickness = new Thickness(0);
                b.FontWeight = FontWeights.SemiBold; break;
            default:
                b.Background = Paper; b.Foreground = Ink; b.BorderBrush = Line; b.BorderThickness = new Thickness(1);
                b.FontWeight = FontWeights.Normal; break;
        }
    }

    public static Button BtnKind(string text, double height = 30, string kind = "ghost", double pad = 12, double radius = 8, double fontSize = 12.5)
    {
        var b = new Button
        {
            Content = text, Height = height, Padding = new Thickness(pad, 0, pad, 0),
            FontSize = fontSize, Cursor = Cursors.Hand,
            Style = FlatBtnStyle(radius), FocusVisualStyle = null,
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI")
        };
        SetKind(b, kind);
        return b;
    }

    public static Button Btn(string text, double height = 30, bool primary = false, double pad = 12)
        => BtnKind(text, height, primary ? "primary" : "ghost", pad);

    public static Border Card(UIElement child, Brush? bg = null, Brush? edge = null, double radius = 8,
        Thickness? pad = null, Thickness? margin = null)
        => new()
        {
            Child = child,
            Background = bg ?? Paper,
            BorderBrush = edge ?? Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = pad ?? new Thickness(12),
            Margin = margin ?? new Thickness(0)
        };

    public static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var it in items) p.Children.Add(it);
        return p;
    }

    public static Border TagPill(string text, string? colorKey, double fontSize = 9.5, double padX = 4, double padY = 1)
    {
        var (fg, bg, edge) = TagColors(colorKey);
        return new Border
        {
            Background = bg, BorderBrush = edge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(padX, padY, padX, padY),
            Child = new TextBlock
            {
                Text = text, FontSize = fontSize, FontWeight = FontWeights.SemiBold, Foreground = fg,
                FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"),
                LineHeight = fontSize + 2
            },
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false
        };
    }

    /// <summary>彩色小圆点（图例 / 状态计数用）。</summary>
    public static Border Dot(Brush color, double size = 7) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
        Background = color, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    /// <summary>胶囊按钮（点评快捷标签、筛选 chip）。</summary>
    public static Button Chip(string text, bool on, double fontSize = 10.5)
    {
        var b = new Button
        {
            Content = text, Height = 24, Padding = new Thickness(8, 0, 8, 0), FontSize = fontSize,
            Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand, Style = FlatBtnStyle(5), FocusVisualStyle = null
        };
        if (on) { b.Background = PrimarySoft; b.Foreground = PrimaryDark; b.BorderBrush = PrimaryBorder; b.BorderThickness = new Thickness(1); b.FontWeight = FontWeights.SemiBold; }
        else { b.Background = Paper; b.Foreground = Body; b.BorderBrush = Line; b.BorderThickness = new Thickness(1); }
        return b;
    }

    public static void SetupWindow(Window w, string title, double width, double height, Window? owner = null)
    {
        w.Title = title;
        w.Width = width;
        w.Height = height;
        w.MinWidth = Math.Min(width, 640);
        w.MinHeight = Math.Min(height, 420);
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        w.Owner = owner;
        w.Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
        w.FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
    }

    /// <summary>虚线圆角框（空位 / 附加座区 / 空白托盘），用 Rectangle.StrokeDashArray 还原设计稿 dashed 边。</summary>
    public static Grid DashedBox(UIElement child, Brush stroke, Brush? fill = null, double radius = 9,
        double thickness = 1, double dash = 3, double gap = 2.5)
    {
        var g = new Grid();
        if (fill != null) g.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(radius) });
        g.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Stroke = stroke, StrokeThickness = thickness,
            StrokeDashArray = new DoubleCollection { dash, gap },
            RadiusX = radius, RadiusY = radius, IsHitTestVisible = false,
            SnapsToDevicePixels = true
        });
        g.Children.Add(child);
        return g;
    }

    public static Border DialogFooter(Button ok, Button? cancel = null)
    {
        var p = Row(ok);
        if (cancel != null) { cancel.Margin = new Thickness(0, 0, 8, 0); p.Children.Insert(0, cancel); }
        p.HorizontalAlignment = HorizontalAlignment.Right;
        return new Border
        {
            Child = p, Background = Brushes.Transparent,
            Padding = new Thickness(0, 12, 0, 0), Margin = new Thickness(0, 6, 0, 0),
            BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0)
        };
    }

    public static ComboBox Combo(params string[] items)
        => new()
        {
            ItemsSource = items, SelectedIndex = 0, Height = 30, MinWidth = 110,
            VerticalContentAlignment = VerticalAlignment.Center, FontSize = 12.5,
            Background = Paper, BorderBrush = GhostBorder,
            Cursor = Cursors.Hand
        };
}
