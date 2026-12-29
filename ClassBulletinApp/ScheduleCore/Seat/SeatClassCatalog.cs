using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Grades;
using ScheduleCore.Roster;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>座位表可选班级（页头切换 / 导入向导选目标班级共用）。</summary>
public sealed class SeatClassOption
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>本机已有该班座位表数据（classes\&lt;班级&gt;\ 有 roster/seating）；否则选中后需新建空座位表。</summary>
    public bool HasData { get; set; }
    public bool IsCurrent { get; set; }
}

/// <summary>
/// 座位表班级目录：本机已有座位数据的班级 ∪（管理员全校班级；其他人任教班，无任教班时退回全校目录）
/// ∪ 当前班 / 指定班。班级键一律归一（八年级(22)班 → 八年级22班），显示名优先取课表里的原始班名。
/// </summary>
public static class SeatClassCatalog
{
    /// <summary>是否允许切换 / 换班导入（教室机已锁定本机班级时为 false）。</summary>
    public static bool SwitchAllowed => SeatStore.SwitchAllowed;

    public static List<SeatClassOption> Options(string? currentKey = null, string? currentName = null, string? includeKey = null)
    {
        var result = new List<SeatClassOption>();
        var map = new Dictionary<string, SeatClassOption>(StringComparer.Ordinal);

        void Add(string? rawKey, string? hintName = null, bool hasData = false)
        {
            string key = SeatStore.NormClassKey(rawKey);
            if (key.Length == 0) return;
            if (map.TryGetValue(key, out var ex))
            {
                if (hasData) ex.HasData = true;
                if (string.IsNullOrWhiteSpace(ex.Name) || ex.Name == ex.Key)
                    ex.Name = DisplayNameFor(key, hintName);
                return;
            }
            var o = new SeatClassOption { Key = key, Name = DisplayNameFor(key, hintName), HasData = hasData };
            map[key] = o; result.Add(o);
        }

        foreach (var c in SeatStore.ListClasses()) Add(c.ClassKey, c.ClassName, true);

        try
        {
            var book = ClassRosterStore.Load();
            var school = RosterClassScope.SchoolClasses(book);
            List<string> allowed;
            if (UserSession.IsAdmin) allowed = school;
            else
            {
                var owned = RosterClassScope.OwnedClasses();
                allowed = owned.Count > 0 ? school.Where(owned.Contains).ToList() : school;
            }
            foreach (var k in allowed) Add(k);
        }
        catch { }

        Add(currentKey, currentName);
        Add(includeKey);
        string curKey = SeatStore.NormClassKey(currentKey);
        if (curKey.Length > 0 && map.TryGetValue(curKey, out var cur)) cur.IsCurrent = true;

        return result.OrderBy(o => o.Key, GradeConst.ClassComparer).ThenBy(o => o.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>显示名：优先课表里的原始班名（如「八年级(22)班」），其次传入的已存班名，最后归一班级键。</summary>
    public static string DisplayNameFor(string? classKey, string? hintName = null)
    {
        string key = SeatStore.NormClassKey(classKey);
        if (key.Length == 0) return (hintName ?? "").Trim();
        try
        {
            var sf = Store.LoadSchedule();
            if (sf?.Classes != null)
                foreach (var c in sf.Classes)
                {
                    string nm = (c?.ClassName ?? "").Trim();
                    if (nm.Length > 0 && string.Equals(SeatStore.NormClassKey(nm), key, StringComparison.Ordinal))
                        return nm;
                }
        }
        catch { }
        string h = (hintName ?? "").Trim();
        return h.Length > 0 ? h : key;
    }
}
