using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// 轻量模式接管项在普通设置页的只读灰化。
/// 自定义模板不会响应 IsEnabled 的视觉变化，所以必须自己压 Opacity 并给出提示。
/// </summary>
public static class LightModeUi
{
    public const string ManagedHint = "轻量模式已接管此项。请在「轻量模式 → 优化项」中修改。";

    public static void ApplyLock(FrameworkElement? element, string propertyName)
    {
        if (element == null) return;
        bool locked = LightModeService.IsManaged(propertyName);
        element.IsEnabled = !locked;
        element.Opacity = locked ? 0.5 : 1.0;
        if (locked)
        {
            string? old = element.ToolTip as string;
            element.ToolTip = string.IsNullOrWhiteSpace(old) ? ManagedHint : old + "\n" + ManagedHint;
        }
    }

    public static void ApplyLocks(params (FrameworkElement? Element, string Property)[] items)
    {
        foreach (var item in items) ApplyLock(item.Element, item.Property);
    }
}
