using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
// 本文件同时看得见 WPF / WinForms / System.Drawing，拖放相关的同名类型必须明确指到 WPF 那一套
using DragDropEffects = System.Windows.DragDropEffects;
using DataFormats = System.Windows.DataFormats;

namespace ClassBulletinApp;

/// <summary>
/// 日程分类管理：内置四类锁死，自定义可增删改；删除时事项迁到「其他」。
/// 列表最后一行是「添加自定义分类」占位行，选中它以后下方主按钮变成「保存添加」——
/// 这样新增和编辑共用一套输入区，不用记「上面那行是新增、下面那行是改名」。
/// </summary>
public partial class AgendaCategoryWindow : Window
{
    private sealed class CategoryRow
    {
        public AgendaCategory? Source { get; set; }
        /// <summary>末尾占位行：Source 为空，选中即进入添加模式。</summary>
        public bool IsAdd => Source == null;
        public string Name => Source?.Name ?? "添加自定义分类";
        public string Color => Source?.Color ?? "";
        public string TagText => IsAdd ? "点选后在下方填写名称" : (Source!.BuiltIn ? "内置 · 不可删" : "自定义");
    }

    private sealed class ColorOption
    {
        public string Name { get; set; } = "";
        public string Hex { get; set; } = "";
    }

    private static readonly ColorOption[] Colors =
    {
        new() { Name = "蓝", Hex = "#3B82F6" },
        new() { Name = "青", Hex = "#14B8A6" },
        new() { Name = "琥珀", Hex = "#F59E0B" },
        new() { Name = "紫", Hex = "#8B5CF6" },
        new() { Name = "绿", Hex = "#22C55E" },
        new() { Name = "红", Hex = "#EF4444" },
        new() { Name = "灰", Hex = "#64748B" }
    };

    private PersonalAgendaBoard _board = new();

    public AgendaCategoryWindow()
    {
        InitializeComponent();
        CbColor.ItemsSource = Colors;
        CbColor.SelectedIndex = 0;
        Reload();
        GlassChrome.Prepare(this);
    }

    private void Reload(string? selectKey = null)
    {
        _board = Store.LoadPersonalAgenda();
        if (PersonalAgendaService.EnsureBuiltIns(_board)) Store.SavePersonalAgenda(_board);
        var rows = _board.Categories.OrderBy(c => c.Sort)
            .Select(c => new CategoryRow { Source = c }).ToList();
        rows.Add(new CategoryRow());   // 末尾固定一行新增入口
        CategoryList.ItemsSource = rows;
        if (selectKey != null)
        {
            int idx = rows.FindIndex(r => r.Source != null && r.Source.Key == selectKey);
            if (idx >= 0) CategoryList.SelectedIndex = idx;
        }
        if (CategoryList.SelectedIndex < 0) CategoryList.SelectedIndex = 0;
    }

    /// <summary>
    /// 只把内存里的 _board 重画到列表，不再从磁盘读一遍。
    /// ★ 拖拽排序后必须走这里：诊断模式禁止写盘，Reload 会把刚挪好的顺序读回旧值。
    /// </summary>
    private void BindRows(string? selectKey)
    {
        var rows = _board.Categories.OrderBy(c => c.Sort)
            .Select(c => new CategoryRow { Source = c }).ToList();
        rows.Add(new CategoryRow());
        CategoryList.ItemsSource = rows;
        int idx = selectKey == null ? -1
            : rows.FindIndex(r => r.Source != null && r.Source.Key == selectKey);
        CategoryList.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private CategoryRow? Current => CategoryList.SelectedItem as CategoryRow;

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = Current;
        if (row == null) return;

        if (row.IsAdd)
        {
            TxtName.Text = "";
            BtnSave.Content = "保存添加";
            BtnDelete.Visibility = Visibility.Collapsed;
            CbColor.SelectedIndex = 0;
            TxtHint.Text = "填写分类名称、选好颜色，点「保存添加」就会多一个自定义分类；不想加了就选回上面任意一类。";
            TxtName.Focus();
            return;
        }

        BtnSave.Content = "保存修改";
        BtnDelete.Visibility = Visibility.Visible;
        BtnDelete.IsEnabled = !row.Source!.BuiltIn;
        TxtName.Text = row.Source.Name;
        int idx = Array.FindIndex(Colors, c => string.Equals(c.Hex, row.Source.Color, StringComparison.OrdinalIgnoreCase));
        CbColor.SelectedIndex = idx >= 0 ? idx : 0;
        TxtHint.Text = row.Source.BuiltIn
            ? "内置分类可以改名和换色，但不能删除——「其他」是删除自定义分类时的兜底归处。"
            : "自定义分类删除后，使用它的日程会迁到「其他」，不会被删除。";
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var row = Current;
        if (row == null) return;

        string name = (TxtName.Text ?? "").Trim();
        if (name.Length == 0)
        {
            TxtHint.Text = row.IsAdd ? "请先填写分类名称，再点「保存添加」。" : "名称不能为空。";
            TxtName.Focus();
            return;
        }
        string color = (CbColor.SelectedItem as ColorOption)?.Hex ?? "#3B82F6";

        if (row.IsAdd)
        {
            var added = PersonalAgendaService.AddCategory(_board, name, color);
            if (added == null) { TxtHint.Text = "名称重复，换一个。"; return; }
            Store.SavePersonalAgenda(_board);
            Reload(added.Key);
            TxtHint.Text = "已新增分类「" + added.Name + "」。";
            return;
        }

        string key = row.Source!.Key;
        if (!PersonalAgendaService.RenameCategory(_board, key, name))
        {
            TxtHint.Text = "名称重复或分类不存在。";
            return;
        }
        row.Source.Color = color;
        Store.SavePersonalAgenda(_board);
        Reload(key);
        TxtHint.Text = "已保存。";
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteCurrent();

    private void DeleteCurrent()
    {
        var row = Current;
        if (row == null) return;
        if (row.IsAdd) { TxtHint.Text = "这一行是新增入口，不是分类。"; return; }

        var cat = row.Source!;
        if (cat.BuiltIn) { TxtHint.Text = "内置分类不能删除——「其他」是删除自定义分类时的兜底归处。"; return; }

        var result = MessageBox.Show(
            "确定删除分类「" + cat.Name + "」？\n其中的日程会迁到「其他」，不会被删除。",
            "分类管理", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        int moved = PersonalAgendaService.RemoveCategory(_board, cat.Key, out string error);
        if (moved < 0) { TxtHint.Text = error; return; }
        Store.SavePersonalAgenda(_board);
        Reload();
        TxtHint.Text = "已删除分类" + (moved > 0 ? "，" + moved + " 条日程已迁到「其他」。" : "。");
    }

    // ---------------- 拖拽排序 ----------------

    private System.Windows.Point _dragStart;
    private string? _dragKey;
    private bool _dragging;
    private int _dropIndex = -1;

    private void CategoryList_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _dragKey = null;
        _dropIndex = -1;
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        if (CategoryList.SelectedItem is not CategoryRow row || row.IsAdd) return;
        _dragStart = e.GetPosition(CategoryList);
        _dragKey = row.Source!.Key;
    }

    private void CategoryList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragKey == null || _dragging) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { _dragKey = null; return; }
        System.Windows.Point at = e.GetPosition(CategoryList);
        if (Math.Abs(at.X - _dragStart.X) < 5 && Math.Abs(at.Y - _dragStart.Y) < 5) return;

        _dragging = true;
        string key = _dragKey;
        try { DragDrop.DoDragDrop(CategoryList, key, DragDropEffects.Move); }
        finally
        {
            _dragging = false;
            _dragKey = null;
            _dropIndex = -1;
            DropLine.Visibility = Visibility.Collapsed;
        }
    }

    private void CategoryList_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (_dragKey == null || !e.Data.GetDataPresent(DataFormats.StringFormat)) return;

        string key = (string)e.Data.GetData(DataFormats.StringFormat);
        var cats = _board.Categories.OrderBy(c => c.Sort).ToList();
        int from = cats.FindIndex(c => c.Key == key);
        if (from < 0) return;
        int builtin = cats.Count(c => c.BuiltIn);
        int target = TargetIndexAt(e.GetPosition(CategoryList).Y);
        if (target < 0) return;

        // 内置四类与自定义分类各自成组：组内可排，不能把自定义拖到内置前面
        if (cats[from].BuiltIn ? target >= builtin : target < builtin) return;

        _dropIndex = target;
        e.Effects = DragDropEffects.Move;
        if (CategoryList.ItemContainerGenerator.ContainerFromIndex(Math.Min(target, CategoryList.Items.Count - 1))
            is ListBoxItem item)
        {
            Rect r = item.TransformToVisual(CategoryList).TransformBounds(
                new Rect(0, 0, item.ActualWidth, item.ActualHeight));
            DropLine.Margin = new Thickness(6, Math.Max(0, r.Top - 1), 6, 0);
            DropLine.Visibility = Visibility.Visible;
        }
    }

    private void CategoryList_Drop(object sender, System.Windows.DragEventArgs e)
    {
        DropLine.Visibility = Visibility.Collapsed;
        if (e.Effects != DragDropEffects.Move || !e.Data.GetDataPresent(DataFormats.StringFormat)) return;
        string key = (string)e.Data.GetData(DataFormats.StringFormat);
        if (_dropIndex >= 0) MoveCategory(key, _dropIndex);
        _dropIndex = -1;
    }

    private int TargetIndexAt(double y)
    {
        for (int i = 0; i < CategoryList.Items.Count; i++)
        {
            if (CategoryList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item) continue;
            Rect r = item.TransformToVisual(CategoryList).TransformBounds(
                new Rect(0, 0, item.ActualWidth, item.ActualHeight));
            if (y < r.Top + r.Height / 2) return i;
        }
        return CategoryList.Items.Count - 1;   // 末尾新增入口之前
    }

    private void CategoryList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Alt) return;
        if (e.Key != System.Windows.Input.Key.Up && e.Key != System.Windows.Input.Key.Down) return;
        if (CategoryList.SelectedItem is not CategoryRow row || row.IsAdd) return;
        var cats = _board.Categories.OrderBy(c => c.Sort).ToList();
        int i = cats.FindIndex(c => c.Key == row.Source!.Key);
        int to = i + (e.Key == System.Windows.Input.Key.Up ? -1 : 1);
        if (MoveCategory(cats[i].Key, to)) e.Handled = true;
    }

    /// <summary>唯一改顺序的入口：拖拽落下、Alt+↑↓、诊断都走这里。</summary>
    private bool MoveCategory(string key, int targetIndex)
    {
        var cats = _board.Categories.OrderBy(c => c.Sort).ToList();
        int from = cats.FindIndex(c => c.Key == key);
        if (from < 0) return false;
        int builtin = cats.Count(c => c.BuiltIn);
        int to = Math.Clamp(targetIndex, 0, cats.Count - 1);
        // 组内排序：内置不能掉进自定义区，自定义也不能挤进内置区
        if (cats[from].BuiltIn ? to >= builtin : to < builtin) return false;

        var moving = cats[from];
        cats.RemoveAt(from);
        cats.Insert(Math.Clamp(to, 0, cats.Count), moving);
        for (int i = 0; i < cats.Count; i++) cats[i].Sort = i * 10;
        Store.SavePersonalAgenda(_board);
        BindRows(moving.Key);
        TxtHint.Text = "已调整分类顺序。";
        return true;
    }

    /// <summary>诊断用：按当前可见顺序挪一格。</summary>
    internal bool DiagMoveCategory(string key, int delta)
    {
        var cats = _board.Categories.OrderBy(c => c.Sort).ToList();
        int i = cats.FindIndex(c => c.Key == key);
        return i >= 0 && MoveCategory(key, i + delta);
    }
    /// <summary>诊断用：当前保存顺序。</summary>
    internal string DiagCategoryOrder
        => string.Join(",", _board.Categories.OrderBy(c => c.Sort).Select(c => c.Key));

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
