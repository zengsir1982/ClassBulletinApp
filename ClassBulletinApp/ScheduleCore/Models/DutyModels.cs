using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ScheduleCore.Models;

/// <summary>
/// 值日展示模式（r238 岗位矩阵）。<br/>
/// 模式只影响显示，不动条目、不产生变更单字段。老数据 ViewMode 为空时按 OnlyToday 兼容。
/// </summary>
public static class DutyViewModes
{
    /// <summary>只显示今天：岗位 / 值日人员两列的小表（默认）。</summary>
    public const string TodayFold = "TodayFold";

    /// <summary>岗位横向、星期纵向的全周矩阵。</summary>
    public const string Week = "Week";

    /// <summary>按岗位分组的岗位视图。</summary>
    public const string Role = "Role";

    public static bool IsValid(string? mode) => mode is TodayFold or Week or Role;
}

/// <summary>
/// 班级自己的岗位定义。一个班一份（跟着 <see cref="DutyBoard.ClassKey"/>），预设只是复制起点。
/// </summary>
public sealed class DutyRole
{
    /// <summary>岗位稳定标识；改名不影响 Id。</summary>
    public string Id { get; set; } = "";

    /// <summary>岗位显示名（矩阵表头）。</summary>
    public string Name { get; set; } = "";

    public DutyRole Clone() => new() { Id = Id, Name = Name };
}

/// <summary>
/// 值日生名单便签：按岗位 × 星期矩阵列出值日安排，默认高亮「今天」。
/// 风格与作业/缺交便签一致（主题 + 标题样式 + 内容样式），可悬浮、可设为桌面背景。
/// </summary>
public class DutyBoard
{
    /// <summary>所属班级键（按班分片同步用）。老数据为空，与作业 / 缺交的行为完全一致。</summary>
    public string ClassKey { get; set; } = "";

    /// <summary>存储格式代次：0 = 无 Id 的老格式；1 = 已带稳定 Id / 墓碑。</summary>
    public int SchemaRev { get; set; }

    /// <summary>可见条目（排除软删除墓碑）。渲染 / 统计一律用这个，别直接遍历 Items。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<DutyItem> LiveItems => (Items ?? new List<DutyItem>()).Where(x => !x.Deleted);

    /// <summary>可见条目数。<b>必须 JsonIgnore</b>：计算值写进 JSON 会变成「看起来能改、其实读盘又算回去」的假字段。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int LiveCount => (Items ?? new List<DutyItem>()).Count(x => !x.Deleted);

    /// <summary>用户自定义标题；空 = 按展示模式给默认标题（今天 / 整周）。</summary>
    public string Title { get; set; } = "";

    /// <summary>标题样式：字号 / 颜色 / 加粗；空 = 主题标题色 + 加粗 + 标准档。</summary>
    // r69：新建字段默认「特大 + 默认墨色」（与作业公示一致）。JSON 里带 sizeLevel 的老数据
    // 反序列化时会覆盖这些默认值，所以老设置一条不动。
    public TextStyle TitleStyle { get; set; } = new() { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel };

    /// <summary>内容样式（值日生姓名）。</summary>
    public TextStyle ContentStyle { get; set; } = new() { SizeLevel = HwTextStyle.ExtraLargeLevel };

    /// <summary>星期列样式（「周一」等）；基准 12 号按档位等比缩放，加粗 + 主题弱色（今天那一行仍自动改用强调色）。</summary>
    public TextStyle DayStyle { get; set; } = new() { SizeLevel = HwTextStyle.ExtraLargeLevel };

    /// <summary>值日内容样式（「扫地、拖地」等第二行小字）；基准 11 号按档位等比缩放 + 主题弱色。</summary>
    public TextStyle DutyStyle { get; set; } = new() { SizeLevel = HwTextStyle.ExtraLargeLevel };

    /// <summary>值日安排（按星期顺序显示）。</summary>
    public List<DutyItem> Items { get; set; } = new();

    /// <summary>便签主题风格标识（见 HomeworkThemes.Presets）。</summary>
    public string Theme { get; set; } = "green";

    /// <summary>是否高亮今天是星期几那一条（一眼看到今天谁值日）。</summary>
    public bool HighlightToday { get; set; } = true;

    /// <summary>
    /// 只显示今天那一份值日名单（便签与桌面背景同时生效）。
    /// <para>★ 「今天」的判据只有 <see cref="ScheduleCore.Services.WorkspaceCards.IsTodayDuty"/> 一处：
    /// 空 / 「每天」都算今天，与教室机快照里的「星期」字段完全同一套口径。</para>
    /// </summary>
    public bool OnlyToday { get; set; }

    /// <summary>
    /// r238：班级自己的岗位表。<br/>
    /// 预设只是起点，选完复制到本班；这里为空时从条目的 <see cref="DutyItem.Duty"/> 推导。
    /// </summary>
    public List<DutyRole> Roles { get; set; } = new();

    /// <summary>
    /// r238：展示模式（<see cref="DutyViewModes"/>）。<br/>
    /// 空值留给老数据：按 <see cref="OnlyToday"/> 兼容。新模式只影响显示，不写变更单字段。
    /// </summary>
    public string ViewMode { get; set; } = DutyViewModes.TodayFold;

    /// <summary>
    /// r254：周表显示几天。<c>0</c> = 老数据 / 未设置，按 <see cref="EffectiveWeekDays"/> 落到 7 天（原行为）。
    /// <para>★ 5 天只影响「显示」，条目一条都不删：切回 7 天，周六 / 周日的安排原样还在。
    /// 之所以默认 7 而不是 5 —— 老班级可能真的排了周末值日，一升级就看不见会被当成数据丢了。</para>
    /// </summary>
    public int WeekDays { get; set; }

    /// <summary>实际显示天数：只认 5 / 7，其余（含 0）一律 7。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveWeekDays => WeekDays == 5 ? 5 : 7;

    /// <summary>把界面上「5 天 / 7 天」的勾选换算成存档值。</summary>
    public void SetWeekDays(bool workdaysOnly) => WeekDays = workdaysOnly ? 5 : 7;

    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 便签 / 桌面背景上真正显示的标题：用户填了就用用户的；
    /// 留空时按模式给默认值（只看今天 =「今天值日」，看整周 / 岗位视图 =「值日安排表」）。
    /// </summary>
    public string DisplayTitle()
    {
        string t = (Title ?? "").Trim();
        if (t.Length > 0) return t;
        // 只有「今日主表」算当天；全周矩阵和岗位视图展示的都是整周安排
        return EffectiveViewMode() == DutyViewModes.TodayFold ? TodayDutyTitle : AllDutyTitle;
    }

    /// <summary>
    /// 真正生效的展示模式：新板默认「只显示今天」；<br/>
    /// 老数据没写 ViewMode 时继续听 OnlyToday，不把老师原来的「看整周」偷偷改掉。
    /// </summary>
    public string EffectiveViewMode()
        => DutyViewModes.IsValid(ViewMode)
            ? ViewMode
            : (OnlyToday ? DutyViewModes.TodayFold : DutyViewModes.Week);

    /// <summary>整周安排的默认标题（全周矩阵 / 岗位视图都用它）。</summary>
    public const string AllDutyTitle = "值日安排表";

    /// <summary>只看今天时的默认标题。</summary>
    public const string TodayDutyTitle = "今天值日";

    /// <summary>
    /// v1.0.36 及以前写进 <c>duty.json</c> 的默认标题。读盘时见到它必须清掉 ——
    /// 否则 <see cref="Title"/> 永远非空，标题就再也不会跟着模式变了。
    /// </summary>
    public const string LegacyDefaultTitle = "值日生名单";

    /// <summary>
    /// 按「周一…周日」排序，「每天」排在最前。
    /// <para>★ 只列可见条目：软删除的墓碑留在 Items 里只为让远端的旧指令找得到它，
    /// 绝不能再出现在便签 / 桌面背景 / 内容快照里。</para>
    /// </summary>
    public List<DutyItem> SortedItems()
        => LiveItems
            .OrderBy(x => x.DayOrder())
            .ThenBy(x => x.Duty, StringComparer.CurrentCulture)
            .ToList();
}

/// <summary>
/// 某一天的值日安排。
/// <para>★ 继承 <see cref="BoardItemBase"/>：值日安排现在也能以「结构化变更单」发布
/// （与作业公示同一套逻辑），远端指令必须能指到唯一一条，否则只能整表覆盖、
/// 教室机本地改的东西会被抹掉。几个身份字段对老 JSON 全是可缺省的，老数据行为不变。</para>
/// </summary>
public class DutyItem : BoardItemBase, INotifyPropertyChanged
{
    /// <summary>星期名称固定顺序；「每天」用于每天都一样的固定岗位。</summary>
    public static readonly string[] DayNames = { "每天", "周一", "周二", "周三", "周四", "周五", "周六", "周日" };

    /// <summary>
    /// r254：周表要摆哪几行 —— 5 天只摆「每天 + 周一~周五」，7 天摆满。
    /// <para>★ 编辑矩阵、便签、桌面背景三处必须共用这一个列表：某一处漏改，老师就会看到
    /// 「编辑窗里改不到周六，壁纸上却印着周六」这种自相矛盾的画面。</para>
    /// </summary>
    public static string[] DaysFor(int weekDays)
        => weekDays == 5
            ? new[] { "每天", "周一", "周二", "周三", "周四", "周五" }
            : DayNames;

    private string _day = "周一";
    private string _duty = "";
    private string _names = "";

    /// <summary>星期（每天 / 周一 … 周日）。</summary>
    public string Day { get => _day; set => Set(ref _day, value); }

    /// <summary>值日内容（如「扫地、拖地」，可留空只写人名）。</summary>
    public string Duty { get => _duty; set => Set(ref _duty, value); }

    /// <summary>值日生姓名（每行一个或用逗号 / 顿号分隔）。</summary>
    public string Names { get => _names; set => Set(ref _names, value); }

    /// <summary>排序权重：「每天」= 0，周一 = 1 … 周日 = 7；未知值排最后。</summary>
    public int DayOrder()
    {
        int i = Array.IndexOf(DayNames, (Day ?? "").Trim());
        return i < 0 ? 99 : i;
    }

    /// <summary>显示用星期名（未知值原样返回，空值按周一）。</summary>
    public string DayText() => string.IsNullOrWhiteSpace(Day) ? "周一" : Day.Trim();

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
