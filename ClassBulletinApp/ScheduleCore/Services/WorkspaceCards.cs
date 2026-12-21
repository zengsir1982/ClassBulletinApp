using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Grades;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 工作台卡片的取数与文案。★ 全是纯函数：不读盘、不起界面、不写任何东西。
/// <para>放在 Service 里的原因有两个：一是诊断能直接断言（不用起窗口），
/// 二是避免界面里各写一套「这行字怎么拼」，改文案只改一处。</para>
/// </summary>
public static class WorkspaceCards
{
    /// <summary>
    /// 这一条值日算不算「今天」：空 / 「每天」/ 今天对应的星期 都算。
    /// <para>★ 值日便签（本机）和教室机快照里的「星期」字段共用这一个判据，
    /// 免得两处各写一套，改了一天两处不一致。</para>
    /// </summary>
    public static bool IsTodayDuty(string? day, DateTime date)
    {
        string d = (day ?? "").Trim();
        if (d.Length == 0 || d == "每天") return true;
        string today = "周" + new[] { "日", "一", "二", "三", "四", "五", "六" }[(int)date.DayOfWeek];
        return string.Equals(d, today, StringComparison.Ordinal);
    }

    /// <summary>
    /// 班名比较用的规范化键：去空白、全角括号转半角。
    /// <para>★ 课表里的班名与账号 / 同步里的班名常有一两个空格或全角括号的差别，
    /// 全项目只认这一个规则（界面里的 <c>MainWindow.BriefClassKey</c> 直接转调这里）。</para>
    /// </summary>
    public static string Brief(string? raw)
        => (raw ?? "").Trim().Replace("（", "(").Replace("）", ")").Replace(" ", "").Replace("　", "");

    /// <summary>工作台行上的一行：一行摘要 + 悬停详情。</summary>
    public sealed class ClassBoardLine
    {
        public string ClassKey { get; init; } = "";
        public string Text { get; init; } = "";
        public string Tip { get; init; } = "";

        /// <summary>这一行是不是真的读到了教室机现场（false = 只有原因说明）。</summary>
        public bool HasSnapshot { get; init; }

        /// <summary>给 ToolTip 用：没有详情时返回 null，WPF 就不会弹空框。</summary>
        public string? TipOrNull => string.IsNullOrWhiteSpace(Tip) ? null : Tip;

        /// <summary>
        /// 来自原便签「标题 / 科目名」的颜色（#RRGGBB），空 = 便签跟随主题。
        /// <para>★ 只有卡片设置了「跟随便签」才会用；工作台默认外观完全不受这两项影响。</para>
        /// </summary>
        public string TitleColor { get; init; } = "";

        /// <summary>来自原便签「内容 / 名单」的颜色（#RRGGBB），空 = 便签跟随主题。</summary>
        public string BodyColor { get; init; } = "";

        /// <summary>
        /// 「跟随便签」用的<b>第一段</b>文字：便签的「科目 / 岗位」那一截（<c>数学</c> / <c>纪律</c>）。
        /// <para>★ 为什么另开字段而不是解析 <see cref="Text"/>：一行里「科目」和「内容」各自跟便签的
        /// 标题色 / 正文色，靠 <c>Split("：")</c> 猜分隔符迟早猜错（内容里本身就有冒号）。
        /// 空 = 这一行不分段，整行一个颜色（与老行为一致）。</para>
        /// </summary>
        public string Head { get; init; } = "";

        /// <summary>第一段与第二段之间的分隔符（<c>：</c> / <c> · </c>）。空 = 不分段。</summary>
        public string Sep { get; init; } = "";

        /// <summary>「跟随便签」用的<b>第二段</b>文字：便签的「内容 / 名单」那一截。</summary>
        public string Tail { get; init; } = "";

        /// <summary>有没有可以双色渲染的分段。</summary>
        public bool HasSplit => Head.Length > 0 && Tail.Length > 0;

        /// <summary>
        /// 纯字符串模板（<c>{Binding}</c>）拿到它时显示整行 —— 让「通知公告」这类卡
        /// 既能用纯文字模板、也能用带颜色的模板，不用准备两套数据。
        /// </summary>
        public override string ToString() => Text;

        /// <summary>班名（给「教室机当前内容」按钮当目标用；占位行是空串）。</summary>
        public bool HasClass => !string.IsNullOrWhiteSpace(ClassKey);
    }

    /// <summary>
    /// 「我的任教班」卡上的行：班名 + 今天第几节 + 作业几科 / 缺交几条。
    /// <para>★ 作业与缺交并进任教班卡（不再单独一张）：两件事都是<b>任教班级</b>的事项，
    /// 老师要「看这个班现在板上有啥 → 顺手发一条」，在同一张卡里才连得起来。</para>
    /// <para>★ 数据只认教室机上报的快照（<see cref="ClassBoardDigest"/>）。台账只用来兜一句
    /// 「今天已发但教室机还没上报」——不能拿它冒充板上内容。</para>
    /// <para>★ <paramref name="ownSubjects"/> 非空 = 只看自己任教科目的作业 / 缺交
    /// （按班给科目集合，见 <see cref="OwnSubjects"/>）；null = 各科都看。</para>
    /// </summary>
    public static List<ClassBoardLine> ClassWorkLines(IEnumerable<ClassBoardDigest>? digests,
        IReadOnlyDictionary<string, List<int>>? periods,
        IReadOnlyDictionary<string, Dictionary<string, int>>? sentByClass = null,
        int max = 8,
        IReadOnlyDictionary<string, HashSet<string>>? ownSubjects = null)
    {
        var list = (digests ?? Enumerable.Empty<ClassBoardDigest>())
            .Where(d => d != null && !string.IsNullOrWhiteSpace(d.ClassKey))
            .ToList();

        // 今天要去的排最前，其次有现场的，最后才是没上报的
        bool HasLesson(ClassBoardDigest d) => periods != null && periods.ContainsKey(Brief(d.ClassKey));
        var ordered = list
            .OrderByDescending(d => HasLesson(d) && d.HasSnapshot)
            .ThenByDescending(d => d.HasSnapshot)
            .ThenByDescending(d => HasLesson(d))
            .ThenBy(d => d.ClassKey, StringComparer.CurrentCulture)
            .ToList();

        var rows = new List<ClassBoardLine>();
        foreach (var d in ordered)
        {
            string when = LessonText(d.ClassKey, periods);
            if (!string.IsNullOrWhiteSpace(d.Problem))
            {
                rows.Add(new ClassBoardLine
                {
                    ClassKey = d.ClassKey,
                    Text = d.ClassKey + " · " + when + " · " + ShortProblem(d.Problem),
                    Tip = d.ClassKey + "\n" + d.Problem,
                    HasSnapshot = false
                });
                continue;
            }

            var mine = SubjectsFor(ownSubjects, d.ClassKey);
            var homework = mine == null ? d.Homework : KeepMine(d.Homework, mine);
            var missing = mine == null ? d.Missing : KeepMine(d.Missing, mine);

            // ★ 过滤后为空要分清两种情况：板上压根没发（作业未发），
            //   和「发了，但不是我教的科目」—— 后者写成「作业未发」会让老师以为教室机坏了。
            string hw = homework.Count == 0
                ? (d.Homework.Count == 0 ? "作业未发" : "无我的作业")
                : "作业 " + SubjectCount(homework) + " 科";
            string ms = missing.Count == 0
                ? (d.Missing.Count == 0 ? "无缺交" : "无我的缺交")
                : "缺交 " + missing.Count + " 条";
            rows.Add(new ClassBoardLine
            {
                ClassKey = d.ClassKey,
                Text = d.ClassKey + " · " + when + " · " + hw + " · " + ms,
                Tip = BuildClassWorkTip(d, mine),
                HasSnapshot = true,
                // 一张卡一行汇总了多个班的多条便签：取第一条便签的颜色作代表，
                // 为空就是那条便签本身跟随主题，这里也跟随主题。
                TitleColor = d.HomeworkColors.FirstOrDefault()?.Title ?? "",
                BodyColor = d.HomeworkColors.FirstOrDefault()?.Body ?? ""
            });
        }

        if (max > 0 && rows.Count > max)
        {
            int cut = rows.Count - max;
            rows = rows.Take(max).ToList();
            rows.Add(new ClassBoardLine
            {
                ClassKey = "",
                Text = "…还有 " + cut + " 个班（点「信息管理」看全部）"
            });
        }
        return rows;
    }

    /// <summary>
    /// 「今日值日」卡上的行：班名 + 今天的岗位与姓名。
    /// <para>★ 只看今天：`每天` 和今天对应的星期都算，别的星期不算 ——
    /// 值日卡是班主任<b>今天</b>要盯的事，把明天的排班混进来等于白看。</para>
    /// <para>今天没排值日的班不出行（一排「今天没值日」比不显示更占地方）。</para>
    /// </summary>
    public static List<ClassBoardLine> DutyLines(IEnumerable<ClassBoardDigest>? digests, int max = 8)
    {
        var rows = new List<ClassBoardLine>();
        foreach (var d in digests ?? Enumerable.Empty<ClassBoardDigest>())
        {
            if (d == null || string.IsNullOrWhiteSpace(d.ClassKey)) continue;
            if (!d.HasSnapshot || d.Duty.Count == 0) continue;
            rows.Add(new ClassBoardLine
            {
                ClassKey = d.ClassKey,
                Text = d.ClassKey + " · " + string.Join("；", d.Duty.Take(3)),
                Tip = d.ClassKey + "\n今日值日：" + string.Join("；", d.Duty)
                      + "\n现场：" + (string.IsNullOrWhiteSpace(d.DeviceName) ? "教室机" : d.DeviceName)
                      + " " + d.SnapshotAt.ToString("HH:mm") + " 上报",
                HasSnapshot = true,
                TitleColor = d.DutyColors.FirstOrDefault()?.Title ?? "",
                BodyColor = d.DutyColors.FirstOrDefault()?.Body ?? ""
            });
        }
        if (max > 0 && rows.Count > max) rows = rows.Take(max).ToList();
        return rows;
    }

    /// <summary>
    /// 某位老师在教师课表里「教哪些班的哪些科目」：键 = 规范化班名，值 = 归一后的科目集合。
    /// <para>★ 只认教师课表（<c>ClassSchedule.ClassName</c> = 教师姓名，
    /// <c>Lesson.Teacher</c> 存所教班级 —— 见 <see cref="TeacherExtractor"/>）。
    /// 同一份课表里一个班可能有多门课，所以返回的是集合而不是单个科目。</para>
    /// <para>★ 纯函数，诊断可以直接喂一份假课表断言；查不到这个人就返回空字典（调用方决定是否回退）。</para>
    /// </summary>
    public static Dictionary<string, HashSet<string>> OwnSubjects(ScheduleFile? teacherSchedule, string? teacherName)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        string me = Brief(teacherName);
        if (me.Length == 0 || teacherSchedule?.Classes == null) return map;

        foreach (var cs in teacherSchedule.Classes)
        {
            if (cs == null || !string.Equals(Brief(cs.ClassName), me, StringComparison.Ordinal)) continue;
            foreach (var day in cs.Data?.Values ?? Enumerable.Empty<Dictionary<int, List<Lesson>>>())
            {
                foreach (var lessons in day?.Values ?? Enumerable.Empty<List<Lesson>>())
                {
                    foreach (var l in lessons ?? new List<Lesson>())
                    {
                        string subject = BoardIds.NormalizeSubject(l?.Subject);
                        string cls = Brief(l?.Teacher);
                        if (subject.Length == 0 || cls.Length == 0) continue;
                        if (!map.TryGetValue(cls, out var set))
                            map[cls] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(subject);
                    }
                }
            }
        }
        return map;
    }

    /// <summary>
    /// 给每个班一份「同一个科目」的映射：账号上只填了一门课的科任老师（教师表里查不到人）用它兜底。
    /// </summary>
    public static Dictionary<string, HashSet<string>> SameSubject(
        IEnumerable<string>? classKeys, string? subject)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        string subj = BoardIds.NormalizeSubject(subject);
        if (subj.Length == 0) return map;
        foreach (var c in classKeys ?? Enumerable.Empty<string>())
        {
            string key = Brief(c);
            if (key.Length > 0) map[key] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { subj };
        }
        return map;
    }

    /// <summary>取这一行的「我的科目」集合；没配 / 这个班我没课 → null（= 不过滤）。</summary>
    static HashSet<string>? SubjectsFor(IReadOnlyDictionary<string, HashSet<string>>? own, string? classKey)
    {
        if (own == null) return null;
        string key = Brief(classKey);
        if (key.Length == 0 || !own.TryGetValue(key, out var set) || set == null || set.Count == 0) return null;
        return set;
    }

    /// <summary>只留下我教的那几科。没写科目的条目一律留着：看不出来是谁的，就不能当成别人的藏起来。</summary>
    static List<string> KeepMine(List<string> items, HashSet<string> mine)
    {
        var kept = new List<string>();
        foreach (var x in items)
        {
            string subj = SubjectOf(x);
            if (subj.Length == 0 || mine.Contains(BoardIds.NormalizeSubject(subj))) kept.Add(x);
        }
        return kept;
    }

    /// <summary>「科目 · 内容」里的科目；没有分隔符就当没有科目。</summary>
    static string SubjectOf(string? item)
    {
        string s = (item ?? "").Trim();
        int i = s.IndexOf('·');
        return i <= 0 ? "" : s[..i].Trim();
    }

    /// <summary>今天第几节；今天没课返回「今天没课」。</summary>
    static string LessonText(string? classKey, IReadOnlyDictionary<string, List<int>>? periods)
    {
        string key = Brief(classKey);
        if (periods == null || key.Length == 0 || !periods.TryGetValue(key, out var ps) || ps.Count == 0)
            return "今天没课";
        return "第" + string.Join("·", ps.Take(4)) + (ps.Count > 4 ? "…" : "") + "节";
    }

    /// <summary>
    /// 班里读不到现场时的短说明：卡上一行放不下「请先在教室机启用同步并点一次发布内容」那种长句，
    /// 只在第一个冒号/句号前截断，完整原因留给悬停提示。
    /// </summary>
    static string ShortProblem(string? problem)
    {
        string s = (problem ?? "").Trim();
        int i = s.IndexOfAny(new[] { '：', ':', '。', '；', ';' });
        if (i > 0) s = s[..i];
        return s.Length > 18 ? s[..18] + "…" : s;
    }

    /// <summary>作业「几科」：按科目去重；没有科目字段时退化成条数。</summary>
    static int SubjectCount(List<string> homework)
    {
        var subjects = homework
            .Select(x => x.Contains('·') ? x[..x.IndexOf('·')].Trim() : "")
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        return subjects > 0 ? subjects : homework.Count;
    }

    static string BuildClassWorkTip(ClassBoardDigest d, HashSet<string>? mine)
    {
        var homework = mine == null ? d.Homework : KeepMine(d.Homework, mine);
        var missing = mine == null ? d.Missing : KeepMine(d.Missing, mine);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(homework.Count > 0
            ? "作业：" + string.Join("；", homework.Take(8))
            : d.Homework.Count == 0 ? "作业：还没发布" : "作业：我教的科目还没发");
        sb.AppendLine(missing.Count > 0
            ? "缺交：" + string.Join("；", missing.Take(8))
            : d.Missing.Count == 0 ? "缺交：没有记录" : "缺交：我教的科目没有记录");
        if (mine != null)
            sb.Append("只看我的科目：").AppendLine(string.Join("、", mine.OrderBy(x => x, StringComparer.CurrentCulture)));
        sb.Append("现场：")
          .Append(string.IsNullOrWhiteSpace(d.DeviceName) ? "教室机" : d.DeviceName)
          .Append(' ')
          .Append(d.SnapshotAt.Date == DateTime.Today
              ? d.SnapshotAt.ToString("HH:mm")
              : d.SnapshotAt.ToString("MM-dd HH:mm"))
          .Append(" 上报");
        return sb.ToString();
    }

    /// <summary>
    /// 工作台顶部倒计时横幅：取<b>最近一个还没过期</b>的事件。
    /// <para>★ 过期的不显示（已过去的天数摆在最显眼的位置只会误导人），
    /// 全部过期 / 没设日期时返回 null，横幅整块不出现。</para>
    /// </summary>
    public static CountdownLead? CountdownBanner(CountdownBoard? board, DateTime today, string? semesterStart = null)
    {
        var live = (board?.Items ?? new List<CountdownItem>())
            .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Name) && x.Target() != null)
            .Where(x => x.DaysLeft() >= 0)
            .OrderBy(x => x.DaysLeft())
            .ThenBy(x => x.Name, StringComparer.CurrentCulture)
            .ToList();
        if (live.Count == 0) return null;

        var first = live[0];
        int days = first.DaysLeft();
        var target = first.Target() ?? today;
        // ★ r234：左上是「距离 日期」、左下是「第 N 周 · 星期几」（星期从上一行挪下来）——
        //   事件名夹在中间，上下对称；第几周按开学日算，老师不用心算这事在第几教学周。
        string[] weeks = { "日", "一", "二", "三", "四", "五", "六" };
        string dateText = (target.Year == today.Year ? "" : target.Year + "年")
                          + target.Month + "月" + target.Day + "日";
        string weekText = (semesterStart ?? "").Trim().Length > 0
            ? (WeekHelper.WeekLabel(target, semesterStart) ?? "").Trim()
            : "";
        if (weekText.Length > 0) weekText += " · 星期" + weeks[(int)target.DayOfWeek];
        else weekText = "星期" + weeks[(int)target.DayOfWeek];
        return new CountdownLead
        {
            Name = first.Name.Trim(),
            IsToday = days == 0,
            Number = days == 0 ? "今天" : days.ToString(),
            Unit = days == 0 ? "" : "天",
            WhenText = "距离 " + dateText,
            WeekText = weekText,
            Note = (first.Note ?? "").Trim(),
            MoreCount = live.Count - 1
        };
    }

    /// <summary>倒计时横幅的展示数据。</summary>
    public sealed class CountdownLead
    {
        public string Name { get; init; } = "";

        /// <summary>左上角那一句：「距离 12月20日」（r234 起星期挪到下面一行）。</summary>
        public string WhenText { get; init; } = "";

        /// <summary>左下角那一句：「第 17 周 · 星期日」（r234 对称布局的新增行）。</summary>
        public string WeekText { get; init; } = "";

        public string Number { get; init; } = "";
        public string Unit { get; init; } = "";
        public string Note { get; init; } = "";
        public int MoreCount { get; init; }
        public bool IsToday { get; init; }

        /// <summary>给 ToolTip 用：没有备注时返回 null，不弹空框。</summary>
        public string? NoteTip => string.IsNullOrWhiteSpace(Note) ? null : Note;
    }

    /// <summary>
    /// 自定义便签卡：一行一张便签（标题 + 内容摘要），最近改过的排前面，最多 max 行。
    ///
    /// <para><b>★ 为什么这里只列「有内容的」便签：</b>工作台一行只有一行高，新建但还没写字的便签
    /// 列出来就是一条光秃秃的「自定义便签」，看着比不列还乱。标题与内容都空的不上榜。</para>
    /// <para><b>★ 已收起（桌面不显示）的便签照样上榜，只是行尾标一句「已收起」：</b>
    /// 工作台是「我有哪些便签」的总览，收起只是不浮在桌面上，不等于删掉；
    /// 不标出来的话老师会以为便签丢了，跑去编辑窗找半天。</para>
    /// </summary>
    public static List<ClassBoardLine> CustomNoteRows(IEnumerable<CustomNote>? list, int max = 4)
    {
        var rows = (list ?? Enumerable.Empty<CustomNote>())
            .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Id))
            .Where(x => !(string.IsNullOrWhiteSpace(x.Title) && string.IsNullOrWhiteSpace(x.Content)))
            .OrderByDescending(x => x.UpdatedAt)
            .Take(max > 0 ? max : int.MaxValue)
            .Select(x =>
            {
                string title = (x.Title ?? "").Trim();
                if (title.Length == 0) title = "（无标题）";
                string body = OneLine(x.Content, 40);
                // ★「已收起」写在标题前面，不写在行尾：行是单行 + 省略号裁掉的，挂在尾巴上
                //   一有正文就永远看不见（与通知的「置顶 · 」同一口径，一眼就知道这条的状态）。
                string head = x.Visible ? title : "已收起 · " + title;
                string text = head + (body.Length > 0 ? "：" + body : "");
                return new ClassBoardLine
                {
                    Text = text,
                    Tip = title + (x.Visible ? "" : "（桌面已收起，内容还在）") + "\n"
                          + (string.IsNullOrWhiteSpace(x.Content) ? "（没有内容）" : x.Content.Trim()),
                    Head = head,
                    Sep = body.Length > 0 ? "：" : "",
                    Tail = body,
                    TitleColor = (x.TitleStyle?.Color ?? "").Trim(),
                    BodyColor = (x.ContentStyle?.Color ?? "").Trim()
                };
            })
            .ToList();
        return rows;
    }

    /// <summary>通知：置顶优先，其次按时间倒序，最多 max 行。
    ///
    /// <para><b>★ 一行里带上内容摘要，不只是标题：</b>以前这一行只有「标题 · 日期」，结果卡片选了
    /// 「跟随便签」以后，便签的<b>正文色</b>永远没机会出现 —— 整张卡看着全跟了标题色，
    /// 老师以为「内容颜色没生效」。现在写成「标题：内容摘要 · 日期」，标题段用标题色、
    /// 内容段用正文色，两种颜色都在。</para>
    /// </summary>
    public static List<ClassBoardLine> NoticeRows(IEnumerable<Notification>? list, int max = 3)
    {
        var rows = (list ?? Enumerable.Empty<Notification>())
            .Where(x => x != null && x.IsLive)
            .OrderByDescending(x => x.Pinned)
            .ThenByDescending(x => x.CreatedAt)
            .Take(max > 0 ? max : int.MaxValue)
            .Select(x =>
            {
                string title = (x.Title ?? "").Trim();
                if (title.Length == 0) title = "（无标题）";
                string prefix = x.Pinned ? "置顶 · " : "";
                string body = OneLine(x.Content, 40);
                string date = x.CreatedAt.ToString("MM-dd");
                string head = prefix + title;
                string text = head + (body.Length > 0 ? "：" + body : "") + " · " + date;
                return new ClassBoardLine
                {
                    Text = text,
                    Tip = title + "（" + x.CreatedAt.ToString("yyyy-MM-dd HH:mm") + "）\n"
                          + (string.IsNullOrWhiteSpace(x.Content) ? "（没有内容）" : x.Content.Trim()),
                    Head = head,
                    Sep = body.Length > 0 ? "：" : " · ",
                    Tail = body.Length > 0 ? body + " · " + date : date,
                    TitleColor = (x.TitleStyle?.Color ?? "").Trim(),
                    BodyColor = (x.ContentStyle?.Color ?? "").Trim()
                };
            })
            .ToList();
        return rows;
    }

    /// <summary>
    /// 把一段可能带换行 / 多空格的正文压成一行（工作台的行只有一行高，换行会被直接截掉），
    /// 超过 <paramref name="max"/> 个字加省略号（全角三连点由 ToolTip 补全原文）。
    /// </summary>
    static string OneLine(string? raw, int max)
    {
        string s = (raw ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        if (max > 0 && s.Length > max) s = s.Substring(0, max).TrimEnd() + "…";
        return s;
    }

    /// <summary>台账摘要：今天发出多少条、收到多少条（撤回的不算已发）。</summary>
    public static (int Sent, int Received, string Text) LedgerToday(BoardSyncState? state, DateTime date)
    {
        int sent = 0, received = 0;
        foreach (var r in state?.Records ?? new List<BoardMessageRecord>())
        {
            if (r?.Order == null) continue;
            bool today = r.Order.CreatedAt.Date == date.Date;
            if (!today) continue;
            if (string.Equals(r.Direction, BoardSyncConsts.DirOut, StringComparison.OrdinalIgnoreCase))
            {
                if (r.Order.IsRevoke) continue;
                if (!PendingTodoService.IsMine(r.Order)) continue;
                sent++;
            }
            else received++;
        }
        string text = sent == 0 && received == 0 ? "今天还没有收发记录"
            : "今天发出 " + sent + " 条 · 收到 " + received + " 条";
        return (sent, received, text);
    }

    // ───────────── 工作台「成绩速览」卡（图 01 · v0.8） ─────────────

    /// <summary>成绩速览卡上五档徽章的一枚：<c>A+ 4/5</c>（有目标）或 <c>A+ 4</c>（未设目标）。</summary>
    public sealed class GradeBadge
    {
        public string Text { get; init; } = "";
        /// <summary>达标（累计口径：A+~B 为 达到该线及以上人数 ≥ 目标；C 为 低于 B 线人数 ≤ 上限）。</summary>
        public bool Ok { get; init; }
    }

    /// <summary>工作台「成绩速览」卡的全部文案（纯数据，由 <see cref="GradeCard"/> 只读算出）。</summary>
    public sealed class GradeCardInfo
    {
        public bool HasData { get; init; }
        public string HeadTitle { get; init; } = "";   // 期中考试 · 数学 · 八年级22班
        public string SubLine { get; init; } = "";     // 11-18 · 满分 120 · 实考 52 / 52 人
        public string Mean { get; init; } = "";        // 63.9
        public string Top35 { get; init; } = "";       // 25.0%（13 人）
        public string Top60 { get; init; } = "";       // 50.0%（26 人）
        public string Critical { get; init; } = "";    // 11 人
        public string CriticalSub { get; init; } = ""; // 冲级 10 · 守线 1
        public string TargetSummary { get; init; } = ""; // 等级达标 2 / 5
        public string TargetDetail { get; init; } = "";  // A+ 差 1 · A 差 4 · C 超 5（人数均为累计口径）
        public List<GradeBadge> Badges { get; init; } = new();
        public string EmptyText { get; init; } = "还没有成绩记录 · 录入第一次考试 ›";

        // ── v1.2 多班切换 ──────────────────────────────────
        /// <summary>本次可用的任教班（按账号任教顺序），>1 时卡上出 chips 切换。</summary>
        public List<string> AvailableClasses { get; init; } = new();
        /// <summary>当前显示的是哪个班（= <see cref="HeadTitle"/> 里那个）。</summary>
        public string SelectedClass { get; init; } = "";
    }

    static bool ClassMatches(string? userCls, string clsKey)
    {
        var a = GradeConst.NormClass(userCls);
        if (a.Length == 0) return false;
        if (string.Equals(a, clsKey, StringComparison.OrdinalIgnoreCase)) return true;
        static string No(string s)
        {
            int i = s.LastIndexOf('班');
            if (i <= 0) return "";
            var sb = new System.Text.StringBuilder();
            for (int j = i - 1; j >= 0 && char.IsDigit(s[j]); j--) sb.Insert(0, s[j]);
            return sb.ToString();
        }
        string na = No(a), nb = No(clsKey);
        if (na.Length == 0 || nb.Length == 0 || na != nb) return false;
        // 账号只写「22班」时按班号匹配（七22 / 八22 都可能命中）；带年级前缀的按全名比
        return !(a.StartsWith("七") || a.StartsWith("八") || a.StartsWith("九"));
    }

    static string ShortExamTitle(GradeExam exam)
    {
        string t = exam.Title ?? "";
        if (t.Contains("期中")) return "期中考试";
        if (t.Contains("期末")) return "期末考试";
        if (t.Contains("月考")) return "月考";
        if (t.Contains("中考")) return "中考";
        return string.IsNullOrWhiteSpace(exam.Kind) ? "最近考试" : exam.Kind;
    }

    /// <summary>
    /// 成绩速览卡取数（图 01 · 只读不写盘、纯函数）。
    /// <para>★ 班级（v1.2）：<b>只在任教班里挑</b>——可用班 = 全库有成绩的任教班（跨考试汇总，跨年级老师也能在 chips 里切）；
    /// 默认 = <paramref name="selectedClass"/>（点过 chips 记的），没有就取任教顺序第一个有数据的班（=「最近有考试的任教班」优先）；
    /// 账号没有任何任教班时才退回全库第一个班。绝不给任教老师显示别人班。</para>
    /// <para>★ 选中某班后，取<b>该班自己最近一场</b>有成绩的考试（跨年级老师七 / 八考次不同，各看各的）。
    /// 科任默认本科，其余默认数学（没有数学取第一科）。</para>
    /// </summary>
    public static GradeCardInfo GradeCard(GradeBook? book, string? teacherSubject = null,
        IEnumerable<string>? teacherClasses = null, string? preferSubject = "数学", string? selectedClass = null)
    {
        var empty = new GradeCardInfo();
        if (book == null || book.Exams.Count == 0 || book.Sheets.Count == 0) return empty;
        var exams = book.Exams.OrderByDescending(e => e.Date ?? "").ThenByDescending(e => e.CreatedAt ?? "").ToList();
        var classes = (teacherClasses ?? Array.Empty<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        string pref = GradeConst.NormSubject(teacherSubject);
        if (pref.Length == 0) pref = GradeConst.NormSubject(preferSubject);
        string want = GradeConst.NormClass(selectedClass);

        // ── 全库可用班（只限任教班）：按账号任教顺序；再按「最近有考试」把有数据的排稳定 ──
        var allSheets = book.Sheets.Where(s => s.Kind == GradeConst.KindSubject && s.Rows.Count > 0).ToList();
        var available = new List<string>();
        if (classes.Count > 0)
        {
            foreach (var c in classes)
            {
                foreach (var s in allSheets)
                {
                    if (GradeConst.NormClass(c) == s.ClassKey || ClassMatches(c, s.ClassKey))
                    {
                        if (!available.Contains(s.ClassKey, StringComparer.Ordinal)) available.Add(s.ClassKey);
                        break;
                    }
                }
            }
            if (available.Count == 0) return empty; // 教的班在成绩册里一个都没有
        }
        else
        {
            // 账号没填任教班（管理员）：退回全库第一个班
            var any = allSheets.OrderBy(s => s.ClassKey, StringComparer.Ordinal).FirstOrDefault();
            if (any == null) return empty;
            available.Add(any.ClassKey);
        }

        // 选中班：点过的 → 任教顺序第一个有数据的（= 最近有考试的任教班，按账号顺序稳定）
        string pick = want.Length > 0 && available.Contains(want, StringComparer.Ordinal) ? want : available[0];

        // 只看「选中班自己」的考试，从新到旧找第一场有该班数据的
        foreach (var exam in exams)
        {
            var sheets = allSheets.Where(s => s.ExamId == exam.Id).ToList();
            if (sheets.Count == 0) continue;

            string subj = "";
            if (pref.Length > 0 && sheets.Any(s => s.Subject == pref)) subj = pref;
            else if (sheets.Any(s => s.Subject == "数学")) subj = "数学";
            else subj = sheets[0].Subject;
            var cand = sheets.Where(s => s.Subject == subj).ToList();

            var sh = cand.FirstOrDefault(s => s.ClassKey == pick);
            if (sh == null) continue; // 这场没有选中班 → 看更早的场次

            bool zeroAs = book.Settings.CountZeroAsAttended;
            var okRows = sh.Rows.Where(r => r.Status == GradeConst.StatusOk && r.Score != null).ToList();
            var attended = okRows.Where(r => r.Score > 0 || (r.Score == 0 && zeroAs)).Select(r => r.Score!.Value).ToList();
            int total = sh.Rows.Count(r => r.Status == GradeConst.StatusOk || r.Status == GradeConst.StatusAbsent);
            if (attended.Count == 0) continue;
            int n = attended.Count;
            double mean = attended.Average(x => (double)x);
            var cnt = GradeCalculator.CountBands(sh);   // 累计口径：cnt[i] = 达第 i 档线及以上人数（C = 低于 B 线）
            double top35 = cnt[1] * 100.0 / n;          // ≥ A 线
            double top60 = cnt[2] * 100.0 / n;          // ≥ B+ 线

            var crit = GradeCalculator.Critical(sh);
            int guard = crit.Count(c => c.Group == "守线");
            int rush = crit.Count - guard;

            var badges = new List<GradeBadge>();
            int withTarget = 0, met = 0;
            var unmet = new List<string>();
            for (int i = 0; i < 5 && i < sh.Bands.Count; i++)
            {
                var b = sh.Bands[i];
                if (b.TargetCount == null)
                {
                    badges.Add(new GradeBadge { Text = $"{b.Name} {cnt[i]}", Ok = false });
                    continue;
                }
                withTarget++;
                int t = b.TargetCount.Value;
                bool ok = GradeCalculator.IsAchieved(i, cnt[i], t);
                if (ok) met++;
                else unmet.Add(i == 4 ? $"C 超 {cnt[i] - t} 人" : $"{b.Name} 差 {t - cnt[i]} 人");
                badges.Add(new GradeBadge { Text = i == 4 ? $"{b.Name} {cnt[i]}/≤{t}" : $"{b.Name} {cnt[i]}/{t}", Ok = ok });
            }

            string date = (exam.Date ?? "").Trim();
            if (date.Length >= 10) date = date.Substring(5, 5); // 2026-11-18 → 11-18

            return new GradeCardInfo
            {
                HasData = true,
                HeadTitle = $"{ShortExamTitle(exam)} · {subj} · {sh.ClassKey}",
                SubLine = $"{(date.Length > 0 ? date + " · " : "")}满分 {sh.FullScore:0.#} · 实考 {n} / {total} 人",
                Mean = mean.ToString("0.0"),
                Top35 = $"{top35:0.0}%（{cnt[1]} 人）",
                Top60 = $"{top60:0.0}%（{cnt[2]} 人）",
                Critical = $"{crit.Count} 人",
                CriticalSub = $"冲级 {rush} · 守线 {guard}",
                TargetSummary = withTarget == 0 ? "未设目标" : $"等级达标 {met} / {withTarget}",
                TargetDetail = withTarget == 0 ? "在「等级分与目标…」里可手填" : (unmet.Count == 0 ? "五档目标全部达标" : string.Join(" · ", unmet)),
                Badges = badges,
                AvailableClasses = available,
                SelectedClass = sh.ClassKey
            };
        }
        return empty;
    }

}
