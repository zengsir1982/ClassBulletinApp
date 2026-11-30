using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 把「以班级为单位的调课 / 代课记录」换算到某位教师的个人课表上，
/// 使教师个人周课表与悬浮课表也能反映临时课表的最新安排
/// （班级层面的调代记录优先于由总课表整理出来的原始教师课表）。
///
/// 换算规则（对目标教师的每一格）：
///   ① 该格对应的班级被「调空」            → 教师这节课消失
///   ② 该格换成了别的任课教师（代课）       → 教师这节课消失
///   ③ 该格仍是本人任教，但科目/地点有变化  → 采用临时课表的科目与地点
///   ④ 临时课表中出现了「任课教师=本人」但该格原本不在其个人课表里的记录 → 追加为新增的课
/// 生成的是以「教师名|星期|节次」为键的覆盖集合，可直接喂给 WeekBuilder / BoardBuilder，
/// 从而同时获得调课/代课徽章。原始存储的数据不会被修改。
/// </summary>
public static class TeacherOverrideApplier
{
    /// <summary>生成某位教师个人课表应当套用的覆盖集合。</summary>
    /// <param name="teacherSchedule">教师个人课表（Lesson.Teacher 存的是所教班级）。</param>
    /// <param name="teacherName">教师姓名。</param>
    /// <param name="classOverrides">以班级为单位的调课/代课记录（含临时课表导入与手动调课）。</param>
    public static List<LessonOverride> BuildTeacherOverrides(
        ScheduleFile? teacherSchedule, string? teacherName, IEnumerable<LessonOverride>? classOverrides)
    {
        var result = new List<LessonOverride>();
        if (string.IsNullOrWhiteSpace(teacherName) || teacherSchedule == null) return result;

        var all = (classOverrides ?? Enumerable.Empty<LessonOverride>())
                  .Where(o => o != null && !string.IsNullOrEmpty(o.ClassName))
                  .ToList();
        if (all.Count == 0) return result;   // 无任何调代数据：教师课表保持原样

        var mine = teacherSchedule.Classes.FirstOrDefault(c => c.ClassName == teacherName);
        if (mine == null) return result;

        // 教师原课：(星期, 节次) -> 该格的所有课时（单双周交替时可能有多条）
        var slots = new Dictionary<(int Day, int Period), List<Lesson>>();
        foreach (var day in mine.Data)
            foreach (var slot in day.Value)
                foreach (var l in slot.Value)
                {
                    var key = (day.Key, slot.Key);
                    if (!slots.TryGetValue(key, out var list))
                    {
                        list = new List<Lesson>();
                        slots[key] = list;
                    }
                    list.Add(l);
                }

        // ★ 按「班级|星期|节次」建索引，再在每格内按「生效区间」分组，每组取 UpdatedAt 最新一条。
        //   绝不能把同一格压成一条：同一格"本周一条 + 下周一条"是两条独立记录，压掉任何一条
        //   都会让那一周的调代课在教师个人视图里消失（班级视图按日期逐日过滤故不受影响，
        //   表现就是"班级课表有、个人悬浮课表/周课表没有"）。o.Key 带生效起始日，可区分不同周。
        var ovByCell = all
            .GroupBy(o => o.CellKey, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(o => o.Key, StringComparer.Ordinal)   // Key 含生效起始日 → 区分不同周
                      .Select(gg => gg.OrderBy(o => o.UpdatedAt).Last())
                      .ToList(),
                StringComparer.Ordinal);

        // ---- ① ② ③：逐格、逐生效区间按班级层面的记录修正 ----
        // ★ 同一个(星期,节次)在"本周"和"下周"可能各有班级层面的一条记录，两者内容不同。
        //   必须按区间各算一份衍生覆盖，并各自继承该区间的 ValidFrom/ValidTo；
        //   这样 OverrideExpander.MapForDate 按日期展开时，每天都能取到当周的那份。
        foreach (var kv in slots)
        {
            int dayIdx = kv.Key.Day, period = kv.Key.Period;
            var lessons = kv.Value;
            if (lessons.Count == 0) continue;

            // 该格上、本教师所教各班命中的所有班级层面记录，按生效区间分桶。
            // 桶键用 ValidFrom~ValidTo（无区间视为长期桶），与 MakeOverride 继承的区间一致。
            var byRange = new Dictionary<string, List<LessonOverride>>(StringComparer.Ordinal);
            foreach (var l in lessons)
            {
                string cls = (l.Teacher ?? "").Trim();   // 教师视角：Teacher 字段实为所教班级
                if (cls.Length == 0
                    || !ovByCell.TryGetValue($"{cls}|{dayIdx}|{period}", out var list)) continue;
                foreach (var ov in list)
                {
                    string rk = RangeKey(ov);
                    if (!byRange.TryGetValue(rk, out var bucket))
                    {
                        bucket = new List<LessonOverride>();
                        byRange[rk] = bucket;
                    }
                    bucket.Add(ov);
                }
            }

            foreach (var rangeKv in byRange)
            {
                var rangeOvs = rangeKv.Value;
                var srcOv = rangeOvs.FirstOrDefault();
                var kept = new List<(Lesson Lesson, string Type)>();

                foreach (var l in lessons)
                {
                    string cls = (l.Teacher ?? "").Trim();
                    // 该班在本区间是否命中班级层面记录
                    var ov = rangeOvs.FirstOrDefault(o =>
                        string.Equals(o.ClassName, cls, StringComparison.Ordinal));
                    if (cls.Length == 0 || ov == null)
                    {
                        kept.Add((l, ""));
                        continue;
                    }

                    // ① 调空：教师少一节课
                    if (ov.IsEmpty) continue;

                    // ② 换成别的教师任课：代课，本人这节取消
                    if (!string.IsNullOrWhiteSpace(ov.Teacher) && !SameTeacher(ov.Teacher, teacherName!)) continue;

                    // ③ 仍是本人任课：采用临时课表的科目 / 地点
                    string type = string.IsNullOrWhiteSpace(ov.Type) ? "调" : ov.Type;
                    kept.Add((new Lesson
                    {
                        Period = period,
                        Week = l.Week,
                        TimeRange = l.TimeRange,
                        Subject = string.IsNullOrWhiteSpace(ov.Subject) ? l.Subject : ov.Subject,
                        Teacher = cls,
                        Location = string.IsNullOrWhiteSpace(ov.Location) ? l.Location : ov.Location
                    }, type));
                }

                if (kept.Count == 0)
                {
                    result.Add(MakeOverride(teacherName!, dayIdx, period, "", "", "", "调", true, srcOv));
                }
                else if (kept.Count == 1)
                {
                    var k = kept[0];
                    result.Add(MakeOverride(teacherName!, dayIdx, period, k.Lesson.Subject,
                        k.Lesson.Teacher, k.Lesson.Location, string.IsNullOrEmpty(k.Type) ? "调" : k.Type, false, srcOv));
                }
                // 同一格同一区间有多个班/多门课的复杂情形：不下覆盖，保留整理结果，避免丢数据
            }
        }

        // ---- ④ 临时课表里新增给这位教师的课 ----
        foreach (var ov in all)
        {
            if (ov.IsEmpty) continue;
            if (string.IsNullOrWhiteSpace(ov.Teacher) || !SameTeacher(ov.Teacher, teacherName!)) continue;

            string range = RangeKey(ov);
            // ★ ① 已把这一格的原课调空 / 换成别人时，位置其实空出来了：
            //   "原课调走 + 同一节去另一个班代课"必须让代课顶上，不能只显示「已调空」。
            //   旧写法只查原始 slots 有没有别的班，误以为格子还被占着，把代课整条丢掉（r209）。
            bool freed = result.Any(o => o.DayIdx == ov.DayIdx && o.Period == ov.Period
                                         && o.IsEmpty && RangeKey(o) == range);
            bool slotBusy = !freed
                            && slots.TryGetValue((ov.DayIdx, ov.Period), out var existing)
                            && existing != null && existing.Count > 0
                            && existing.All(l => !string.Equals((l.Teacher ?? "").Trim(), ov.ClassName, StringComparison.Ordinal));
            // 该格已被别的班占用（无法在同一格里同时表达两个班）时跳过，避免冲掉原有记录
            if (slotBusy) continue;

            // 同格同区间已有覆盖：① 生成的「调空」让位给真要上的代课；其余视为已知，跳过。
            // ★ 不同周的同一格仍是两条独立记录（r181），因此这里必须比生效区间。
            var dup = result.FirstOrDefault(o => o.DayIdx == ov.DayIdx && o.Period == ov.Period
                                                 && RangeKey(o) == range);
            if (dup != null)
            {
                if (!dup.IsEmpty) continue;
                result.Remove(dup);
            }

            string type = string.IsNullOrWhiteSpace(ov.Type) ? "调" : ov.Type;
            result.Add(MakeOverride(teacherName!, ov.DayIdx, ov.Period, ov.Subject, ov.ClassName, ov.Location, type, false, ov));
        }

        return result
            .GroupBy(o => o.Key, StringComparer.Ordinal)
            .Select(g => g.Last())
            .OrderBy(o => o.DayIdx).ThenBy(o => o.Period)
            .ToList();
    }

    private static LessonOverride MakeOverride(string teacherName, int dayIdx, int period,
        string subject, string className, string location, string type, bool isEmpty,
        LessonOverride? src = null)
        => new LessonOverride
        {
            ClassName = teacherName,
            DayIdx = dayIdx,
            Period = period,
            Subject = subject,
            Teacher = className,      // 教师视角：这里填所教班级
            Location = location,
            Type = type,
            IsEmpty = isEmpty,
            // ★ 继承来源记录的生效区间，否则衍生的教师覆盖会变成"永久生效"
            ValidFrom = src?.ValidFrom,
            ValidTo = src?.ValidTo,
            // 视图层派生数据，不落盘，避免与 classes 的原始记录混淆
            Source = "teacher-view",
            UpdatedAt = DateTime.Now
        };

    /// <summary>
    /// 生效区间标识：用于把同一格上的多条班级记录按"哪一周"分桶。
    /// 无区间的旧记录归到空标识桶（它们长期有效，彼此视为同一区间）。
    /// </summary>
    private static string RangeKey(LessonOverride o)
        => o.HasRange ? $"{o.ValidFrom!.Value:yyyy-MM-dd}~{o.ValidTo!.Value:yyyy-MM-dd}" : "";

    /// <summary>教师名比对：忽略空白与全半角括号后的残留差异。</summary>
    private static bool SameTeacher(string a, string b)
        => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.Ordinal);
}
