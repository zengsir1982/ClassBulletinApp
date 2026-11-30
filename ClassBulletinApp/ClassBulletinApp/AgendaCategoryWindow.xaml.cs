using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;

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

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
