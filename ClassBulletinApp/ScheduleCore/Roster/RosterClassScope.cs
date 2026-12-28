using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Grades;
using ScheduleCore.Services;

namespace ScheduleCore.Roster;

/// <summary>
/// 学生花名册的「班级目录 + 维护范围」唯一判定入口。
///
/// <para><b>班级目录</b>以课表 <c>Store.LoadSchedule().Classes</c> 为全校权威来源，并上花名册中
/// 已出现过的班级（防止课表未收录但有档案的班丢失）；空班照样列出，方便直接新增学生。</para>
///
/// <para><b>维护范围</b>按角色分层：管理员看全校；班主任 / 科任老师的上限是账号任教班
/// （<see cref="UserSession.SessionClassNames"/>），并可在上限内按账号勾选子集，
/// 勾选存本机 <c>roster.json</c> 的 <see cref="ClassRosterBook.MaintenanceScopes"/>，
/// 未勾过 = 全部任教班。</para>
/// </summary>
public static class RosterClassScope
{
    /// <summary>全校班级目录 = 课表班级 ∪ 花名册已有班级，归一后按年级 / 班号排序。</summary>
    public static List<string> SchoolClasses(ClassRosterBook? book)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var sf = Store.LoadSchedule();
            if (sf?.Classes != null)
                foreach (var c in sf.Classes)
                {
                    string n = ClassRosterService.NormClass(c?.ClassName);
                    if (n.Length > 0) set.Add(n);
                }
        }
        catch
        {
            // 课表读取失败时退回花名册已有班级，不影响花名册打开
        }
        if (book != null)
            foreach (var c in ClassRosterService.Classes(book, false))
                set.Add(c);
        return Sort(set);
    }

    /// <summary>当前账号的任教班上限（会话临时班也算）。</summary>
    public static HashSet<string> OwnedClasses()
        => UserSession.SessionClassNames
            .Select(ClassRosterService.NormClass)
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>维护范围配置的账号键；未登录返回空串（不写入）。</summary>
    public static string ScopeKey()
        => UserSession.Current == null ? "" : "u:" + (UserSession.Current.Username ?? "");

    /// <summary>某账号勾选的维护班；空列表 = 未设置（默认全部任教班）。</summary>
    public static List<string> SelectedMaintenanceClasses(ClassRosterBook? book, string? scopeKey = null)
    {
        string key = scopeKey ?? ScopeKey();
        if (book?.MaintenanceScopes == null || key.Length == 0) return new List<string>();
        if (!book.MaintenanceScopes.TryGetValue(key, out var list) || list == null) return new List<string>();
        return Sort(list.Select(ClassRosterService.NormClass).Where(x => x.Length > 0));
    }

    /// <summary>保存某账号勾选的维护班；空列表会移除该项（恢复全部任教班）。</summary>
    public static void SetMaintenanceClasses(ClassRosterBook book, IEnumerable<string>? classes, string? scopeKey = null)
    {
        string key = scopeKey ?? ScopeKey();
        if (key.Length == 0) return;
        book.MaintenanceScopes ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var norm = Sort((classes ?? Enumerable.Empty<string>())
            .Select(ClassRosterService.NormClass).Where(x => x.Length > 0));
        if (norm.Count == 0) book.MaintenanceScopes.Remove(key);
        else book.MaintenanceScopes[key] = norm;
    }

    /// <summary>当前账号在花名册页可见 / 可维护的班级目录。</summary>
    public static List<string> VisibleClasses(ClassRosterBook? book)
    {
        if (UserSession.IsAdmin) return SchoolClasses(book);
        var school = new HashSet<string>(SchoolClasses(book), StringComparer.Ordinal);
        var owned = OwnedClasses();
        // 优先用课表目录中的任教班；会话临时班即使课表未收录也保留，避免临时授权失效
        var list = owned.Where(school.Contains).ToList();
        foreach (var o in owned) if (!list.Contains(o)) list.Add(o);
        var picked = SelectedMaintenanceClasses(book);
        if (picked.Count > 0)
        {
            var keep = new HashSet<string>(picked, StringComparer.Ordinal);
            list = list.Where(keep.Contains).ToList();
        }
        return Sort(list);
    }

    /// <summary>年级分组键：七年级 / 八年级 / 九年级 / 其他。</summary>
    public static string GradeOf(string? className)
    {
        string c = ClassRosterService.NormClass(className);
        foreach (var g in new[] { "七年级", "八年级", "九年级" })
            if (c.StartsWith(g, StringComparison.Ordinal)) return g;
        return "其他年级";
    }

    /// <summary>按固定年级顺序排列的分组列表（只含非空组）。</summary>
    public static List<(string Grade, List<string> Classes)> GroupByGrade(IEnumerable<string> classes)
    {
        var result = new List<(string, List<string>)>();
        foreach (var g in new[] { "七年级", "八年级", "九年级", "其他年级" })
        {
            var list = Sort(classes.Where(c => GradeOf(c) == g));
            if (list.Count > 0) result.Add((g, list));
        }
        return result;
    }

    static List<string> Sort(IEnumerable<string> classes)
        => classes.Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, GradeConst.ClassComparer)
            .ThenBy(c => c, StringComparer.Ordinal)
            .ToList();
}
