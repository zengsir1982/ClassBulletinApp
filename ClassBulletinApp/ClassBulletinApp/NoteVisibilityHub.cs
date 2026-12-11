using System;

namespace ClassBulletinApp;

/// <summary>可显示 / 隐藏的便签种类。</summary>
public enum NoteKind
{
    Homework,
    Missing,
    Countdown,
    Duty,
    Notice,
    CustomNote
}

/// <summary>
/// 便签编辑窗与主窗之间的显隐桥。
/// <para>★ 为什么要有它：编辑窗可以从悬浮便签、控制面板、工作台等多个入口打开，
/// 它们不该各自去抓 <c>Application.Current.MainWindow</c>（诊断里还有未 Show 的主窗）。
/// 主窗在构造时把「查状态 / 切状态」两个委托挂进来，编辑窗只认这两个动作。</para>
/// <para>★ 主窗不常驻时（例如单元诊断只建了编辑窗），<see cref="IsVisible"/> 返回 false、
/// <see cref="ToggleNote"/> 什么也不做，不会抛异常。</para>
/// </summary>
public static class NoteVisibilityHub
{
    internal static Func<NoteKind, string?, bool>? Query;
    internal static Func<NoteKind, string?, bool>? Toggle;

    /// <summary>任意一处切换成功后广播，打开着的编辑窗据此刷新按钮文案。</summary>
    public static event Action<NoteKind, string?, bool>? Changed;

    /// <summary>当前是否显示。没有主窗时按「未显示」处理。</summary>
    public static bool IsVisible(NoteKind kind, string? id = null)
        => Query?.Invoke(kind, id) ?? false;

    /// <summary>切一次显隐，返回切换后的状态；没有主窗时返回 false 且不做事。</summary>
    public static bool ToggleNote(NoteKind kind, string? id = null)
    {
        if (Toggle == null) return false;
        bool now = Toggle(kind, id);
        Changed?.Invoke(kind, id, now);
        return now;
    }
}
