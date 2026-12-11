using System;
using System.Windows.Controls;

namespace ClassBulletinApp;

/// <summary>
/// 把编辑窗里那枚「显示 / 隐藏便签」按钮接到 <see cref="NoteVisibilityHub"/>：
/// 点一下切显隐，别处切换时按钮文案跟着变，窗口关掉自动摘掉静态事件。
/// </summary>
internal sealed class NoteVisibilityButtonBinder
{
    private readonly Button _btn;
    private readonly NoteKind _kind;
    private readonly Func<string?> _idProvider;

    public NoteVisibilityButtonBinder(Button btn, NoteKind kind, Func<string?>? idProvider = null)
    {
        _btn = btn;
        _kind = kind;
        _idProvider = idProvider ?? (() => null);

        _btn.Click += OnClick;
        NoteVisibilityHub.Changed += OnChanged;
        _btn.Unloaded += OnUnloaded;

        Refresh();
    }

    /// <summary>按当前状态刷新文案；自定义便签切换便签后要主动调一次。</summary>
    public void Refresh()
    {
        bool visible = NoteVisibilityHub.IsVisible(_kind, _idProvider());
        _btn.Content = visible ? "隐藏便签" : "显示便签";
        _btn.ToolTip = visible
            ? "把这张便签从桌面收起（内容保留，随时可以再显示）"
            : "把这张便签显示到桌面";
    }

    private void OnClick(object sender, System.Windows.RoutedEventArgs e)
    {
        NoteVisibilityHub.ToggleNote(_kind, _idProvider());
        Refresh();
    }

    private void OnChanged(NoteKind kind, string? id, bool visible)
    {
        if (kind == _kind) Refresh();
    }

    private void OnUnloaded(object sender, System.Windows.RoutedEventArgs e)
    {
        _btn.Click -= OnClick;
        NoteVisibilityHub.Changed -= OnChanged;
        _btn.Unloaded -= OnUnloaded;
    }
}
