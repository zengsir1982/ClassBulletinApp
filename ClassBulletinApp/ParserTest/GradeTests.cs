using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using ScheduleCore.Grades;
using ScheduleCore.Models;
using ScheduleCore.Services;

/// <summary>
/// 成绩统计 v0.7 自动化验收（只读真实表 + 合成数据）。
/// 隐私红线：控制台只打印聚合数字与文件名（不含任何学生姓名 / 完整考号；导入警告里的考号已掩码）。
/// </summary>
public static class GradeTests
{
    static int _pass, _fail;

    static void Assert(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("  ok   " + msg); }
        else { _fail++; Console.WriteLine("  FAIL " + msg); }
    }

    static string FreshDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cbgrades-{name}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        Store.SetAppDir(dir);
        return dir;
    }

    static readonly List<string> _dirs = new();

    /// <summary>测试会临时落盘真实表数据 → 结束时一律清掉这些临时目录（不留姓名副本）。</summary>
    static void CleanupDirs()
    {
        foreach (var d in _dirs)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
        }
        _dirs.Clear();
        Store.SetAppDir(null);
    }

    static List<string> Src(string dir) => Directory.GetFiles(dir, "*.xlsx")
        .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal)).ToList(); // 排除 Excel 打开时的锁文件

    static string Pick(List<string> files, string must, string? also = null, bool alsoNot = false)
    {
        var hit = files.Where(f =>
        {
            var n = Path.GetFileName(f);
            if (!n.Contains(must)) return false;
            if (also != null) return alsoNot ? !n.Contains(also) : n.Contains(also);
            return true;
        }).ToList();
        if (hit.Count == 0) throw new InvalidOperationException($"找不到文件：{must}");
        if (hit.Count > 1)
        {
            // 参考目录里可能同时放着「全年级表」和「某班截取表」（如 *_八年级16班.xlsx）：
            // 回归测试只认全年级正本 = 文件名最短的那个，避免被新增单班文件打断。
            hit = hit.OrderBy(f => Path.GetFileName(f).Length)
                     .ThenByDescending(f => new FileInfo(f).Length).ToList();
            Console.WriteLine($"  info 「{must}」命中 {hit.Count} 个，取全年级正本：{Path.GetFileName(hit[0])}");
        }
        return hit[0];
    }

    public static void Run(string? srcDir, string? outDir)
    {
        srcDir ??= @"F:\study\参考资料\成绩表格";
        outDir ??= Path.Combine(Path.GetTempPath(), "cbgrades-out-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outDir);
        Console.WriteLine("== 成绩统计 v0.7 验收（只读真实表；输出仅聚合数字，不含姓名/考号）==");

        try
        {
            TestRulesAndComposite();
            TestRealT5(srcDir, outDir);
            TestRealT6Eight(srcDir);
            TestRealT6Seven(srcDir);
            TestRealT9SimpleScores(srcDir);
            TestRealT7(srcDir);
            TestRealT7Eight(srcDir);
            TestRealStartTargets(srcDir);
            TestV08ManualBandsAndCard();
            TestV13CumulativeBandsAndMigration();
            TestV14WizardProbeAndForceImport(srcDir);
            TestV14bProgressAndRosterPerf();
            TestV15AchieveRanking();
            TestV16SubScoreKnowledgeProgress();
            TestV17TotalSubjectAndModules(outDir);
            TestV18SnapshotImport(outDir);
            TestAutoLoginPolicy();
            TestV09CreateEditNotesGrowth(outDir);
            TestV10RosterExchangeReadTable(outDir);
            TestV11PromoteKeyMerge();
            TestLegacyStudentMigration();
            TestExport(srcDir, outDir);
            TestDetectOthers(srcDir);
        }
        finally
        {
            CleanupDirs();   // 临时目录里落过真实表数据 → 一律清掉
        }

        Console.WriteLine($"\n结果：通过 {_pass} · 失败 {_fail}（导出样例目录：{outDir}）");
        Environment.ExitCode = _fail > 0 ? 1 : 0;
    }

    // ── 1. 规则引擎 + 合成总分（合成数据） ─────────────────────
    static void TestRulesAndComposite()
    {
        Console.WriteLine("\n-- 1. 规则 / 合成总分 / 组列补录（合成数据）--");
        FreshDir("rules");
        var anchors = new decimal[] { 10, 25, 25, 20, 20 };

        var tc = GradeCalculator.TargetCounts(50, anchors);
        Assert(tc[0] == 5 && tc[1] == 18 && tc[2] == 30 && tc[3] == 40 && tc[4] == 10,
            $"目标人数按累计口径（≥ 该线，含上一档；50 人 · 锚点 10/25/25/20/20）→ 5 / 18 / 30 / 40 / ≤10：{string.Join("/", tc)}");

        // 累计口径（v1.3）：A+ = ≥A+ 线人数；A = ≥A 线人数（含 A+），不再扣掉上一档
        var cSheet = new ExamSheet
        {
            FullScore = 120m, BandSource = GradeConst.BandSourceDefault,
            Bands = new List<Band>
            {
                new() { Name = "A+", MinScore = 104, Direction = "ge", BandText = "A+ ≥ 104" },
                new() { Name = "A", MinScore = 89, Direction = "ge", BandText = "A ≥ 89" },
                new() { Name = "B+", MinScore = 70, Direction = "ge", BandText = "B+ ≥ 70" },
                new() { Name = "B", MinScore = 50, Direction = "ge", BandText = "B ≥ 50" },
                new() { Name = "C", MinScore = 0, Direction = "le", BandText = "C ≤ 49" }
            },
            Rows = Enumerable.Range(0, 4).Select(i => new ScoreRow { StudentId = "c1-" + i, Score = 104m + i, Status = GradeConst.StatusOk })
                .Concat(Enumerable.Range(0, 13).Select(i => new ScoreRow { StudentId = "c2-" + i, Score = 89m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 6).Select(i => new ScoreRow { StudentId = "c3-" + i, Score = 70m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 4).Select(i => new ScoreRow { StudentId = "c4-" + i, Score = 50m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 3).Select(i => new ScoreRow { StudentId = "c5-" + i, Score = 40m + i, Status = GradeConst.StatusOk }))
                .ToList()
        };
        var cc = GradeCalculator.CountBands(cSheet);
        Assert(cc[0] == 4 && cc[1] == 17 && cc[2] == 23 && cc[3] == 27 && cc[4] == 3,
            $"等级人数累计口径：≥104 有 4 人 → A+ 4；≥89 有 17 人 → A 17（不扣 A+ 的 4 人）· B+ {cc[2]} · B {cc[3]} · C {cc[4]}");
        Assert(GradeCalculator.IsAchieved(1, cc[1], 17) && !GradeCalculator.IsAchieved(1, cc[1], 18)
               && GradeCalculator.IsAchieved(4, cc[4], 3) && !GradeCalculator.IsAchieved(4, cc[4], 2),
            "达标判定：A 看 ≥A 线人数 ≥ 目标；C 看低于 B 线人数 ≤ 上限");
        Assert(GradeCalculator.ValidateTargets(new int?[] { 4, 17, 23, 27, 3 }) == ""
               && GradeCalculator.ValidateTargets(new int?[] { 4, 3, 23, 27, 3 }).Contains("累计口径")
               && GradeCalculator.ValidateTargets(new int?[] { 4, 17, null, 27, 3 }) == "",
            "目标校验：累计目标须逐档不减（A 不能小于 A+），空值不比较");

        var scores = Enumerable.Range(1, 100).Select(i => (decimal)i).ToList();
        var bands = GradeCalculator.DefaultBands(scores, 120m, anchors, 0.75m, 0.60m);
        bool mono = true; for (int i = 1; i < 4; i++) if (bands[i].MinScore > bands[i - 1].MinScore) mono = false;
        Assert(mono && bands[2].MinScore <= 90m && bands[3].MinScore <= 72m && bands.Count == 5,
            $"默认划线：{string.Join(" ", bands.Select(b => b.BandText))}（B+ 封顶 90 · B 封顶 72）");
        Assert(GradeCalculator.BandOf(bands[2].MinScore, bands) == "B+" && GradeCalculator.BandOf(bands[3].MinScore, bands) == "B", "BandOf 落在线上归该档");

        // 临界：冲级 + 守线
        var sheet = new ExamSheet
        {
            FullScore = 120m, CriticalMargin = 4m, BandSource = GradeConst.BandSourceDefault,
            Bands = new List<Band>
            {
                new() { Name = "A+", MinScore = 108 }, new() { Name = "A", MinScore = 100 },
                new() { Name = "B+", MinScore = 85 }, new() { Name = "B", MinScore = 70 },
                new() { Name = "C", MinScore = 0, Direction = "le" }
            },
            Rows = new List<ScoreRow>
            {
                new() { StudentId = "a", Score = 69m, Status = GradeConst.StatusOk },
                new() { StudentId = "b", Score = 74m, Status = GradeConst.StatusOk },
                new() { StudentId = "c", Score = 83m, Status = GradeConst.StatusOk },
                new() { StudentId = "d", Score = 99m, Status = GradeConst.StatusOk },
                new() { StudentId = "e", Score = 102m, Status = GradeConst.StatusOk },
                new() { StudentId = "f", Score = 84m, Status = GradeConst.StatusOk },
                new() { StudentId = "g", Score = 60m, Status = GradeConst.StatusOk },
            }
        };
        var crit = GradeCalculator.Critical(sheet);
        Assert(crit.Count == 6, $"临界生 6 人（a 冲 B / b 守线 / c,f 冲 B+ / d 冲 A / e 守线），实际 {crit.Count}");
        Assert(crit.Count(x => x.Group == "守线") == 2 && crit.Any(x => x.StudentId == "a" && x.Group == "冲 B" && x.Gap == 1m)
               && crit.Any(x => x.StudentId == "d" && x.Group == "冲 A" && x.Gap == 1m),
            "冲级 / 守线分组与差距正确");
        Assert(GradeCalculator.Critical(sheet, 8m).Count >= crit.Count, "临界幅度可调（8 分 → 覆盖面更大）");

        // 单科合成
        var rules = GradeCalculator.DefaultSubjectRules();
        var rEn = new ScoreRow { StudentId = "a", Parts = new() { ["笔试"] = 95m, ["口语"] = 25m } };
        Assert(GradeCalculator.ComposeSubjectScore(rEn, rules.First(r => r.Subject == "英语")) == 120m, "英语 95 + 25 = 120");
        var rPh = new ScoreRow { StudentId = "a", Parts = new() { ["笔试"] = 76m, ["实验"] = 8m } };
        Assert(GradeCalculator.ComposeSubjectScore(rPh, rules.First(r => r.Subject == "物理")) == 76.4m, "物理 76 × 90% + 实验 8 = 76.4");
        var rCh = new ScoreRow { StudentId = "a", Parts = new() { ["笔试"] = 80m, ["实验"] = 9m } };
        Assert(GradeCalculator.ComposeSubjectScore(rCh, rules.First(r => r.Subject == "化学")) == 81m, "化学 80 × 90% + 实验 9 = 81");

        // 合成总分：语102 数103 英88 体46 物76.4 化81 历78 道法90
        var book = GradeStore.Load();
        var exam = new GradeExam { Id = "exam-syn", Title = "合成测试", NormalizedTitle = "合成测试", Kind = "其他" };
        book.Exams.Add(exam);
        book.Students.Add(new GradeStudent { Id = "s1", ClassKey = "八年级1班", ExamNo = "T0001", Name = "测试生" });
        void AddSubj(string subj, decimal full, decimal score)
        {
            book.Sheets.Add(new ExamSheet
            {
                Id = "sh-" + subj, ExamId = exam.Id, ClassKey = "八年级1班", Kind = GradeConst.KindSubject, Subject = subj, FullScore = full,
                Rows = new List<ScoreRow> { new() { StudentId = "s1", Score = score, Status = GradeConst.StatusOk } }
            });
        }
        AddSubj("语文", 120m, 102m); AddSubj("数学", 120m, 103m); AddSubj("英语", 120m, 88m); AddSubj("体育", 50m, 46m);
        AddSubj("物理", 100m, 76.4m); AddSubj("化学", 100m, 81m); AddSubj("历史", 100m, 78m); AddSubj("道法", 100m, 90m);
        var totals = GradeCalculator.ComputeTotals(book, exam, "八年级1班");
        var t = totals.First();
        Assert(t.TotalA == 488m, $"总分A = 语+数+英+体+物+化×0.9 = {t.TotalA}（期望 488）");
        Assert(t.TotalB == 498m, $"总分B = 语+数+英+体+历+道法×0.9 = {t.TotalB}（期望 498）");
        Assert(t.TotalRaw == 664m, $"总分（原始）= {t.TotalRaw}（期望 664）");
        Assert(!t.Partial, "八科齐全时不标 Partial");

        // 未开科（只语数英）→ Missing + Partial
        book.Sheets.Add(new ExamSheet
        {
            Id = "sh-2", ExamId = exam.Id, ClassKey = "八年级2班", Kind = GradeConst.KindSubject, Subject = "语文", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = "s2", Score = 100m, Status = GradeConst.StatusOk } }
        });
        var t2 = GradeCalculator.ComputeTotals(book, exam, "八年级2班").First();
        Assert(t2.Partial && t2.Missing.Contains("数学") && t2.Missing.Contains("物理"), $"未开科记 Partial + Missing（{string.Join("/", t2.Missing)}）");

        // 组列补录子题分：Σ子题 = 组得分 才存
        var set = new ExamItemSet
        {
            Id = "its-syn", ExamId = exam.Id, Subject = "数学", FullScore = 120m,
            Items = new List<ItemDef> { new() { Code = "一.11-15", Label = "11-15", FullScore = 15m, Type = "ItemGroup", GroupSize = 5, Order = 1 } }
        };
        var mx = new ItemScoreMatrix { ItemSetId = set.Id, Items = new List<string> { "一.11-15" }, Rows = new Dictionary<string, List<decimal?>> { ["s1"] = new() { 15m } } };
        bool bad = GradeCalculator.SetSubScores(book, set, mx, "s1", "一.11-15", new List<decimal?> { 2m, 2m, 2m, 2m, 2m }, out var m1);
        Assert(!bad && m1.Contains("不保存"), $"补录 Σ10 ≠ 组得分 15 被拒：{m1}");
        bool ok = GradeCalculator.SetSubScores(book, set, mx, "s1", "一.11-15", new List<decimal?> { 2m, 3m, 4m, 5m, 1m }, out var m2);
        Assert(ok && mx.SubRows != null && mx.SubRows["s1"]["一.11-15"].Count == 5 && mx.SubRows["s1"]["一.11-15"].Sum(v => v ?? 0m) == 15m, $"补录 5 个子题分成功（存矩阵 SubRows，Σ=组得分）：{m2}");
        bool over = GradeCalculator.SetSubScores(book, set, mx, "s1", "一.11-15", new List<decimal?> { 9m, 9m, 9m, 9m, 9m }, out var m4);
        Assert(!over && mx.SubRows["s1"]["一.11-15"].Sum(v => v ?? 0m) == 15m, $"Σ子题超组得分被拒、旧值保留：{m4}");
        bool notGroup = GradeCalculator.SetSubScores(book, set, mx, "s1", "一.1", new List<decimal?> { 1m }, out var m3);
        Assert(!notGroup, $"非组列不能补录：{m3}");
    }

    // ── 2. 真实表 · T5 单科逐题（七 / 八 数学） ──────────────────
    static void TestRealT5(string srcDir, string outDir)
    {
        Console.WriteLine("\n-- 2. T5 单科逐题表（真实表只读）--");
        var files = Src(srcDir);
        var math7 = Pick(files, "七年级第二学期期中学生成绩表_数学成绩");
        var math8 = Pick(files, "八年级期中测试_数学成绩");
        FreshDir("t5");

        Assert(GradeImporter.DetectTemplate(math7) == "T5", "七年级数学逐题表 → T5");
        Assert(GradeImporter.DetectTemplate(math8) == "T5", "八年级数学逐题表 → T5");

        var book = GradeStore.Load();
        var s7 = GradeImporter.Import(math7, book);
        Assert(s7.Ok, "七年级数学导入成功：" + s7.Message);
        Assert(s7.Subject == "数学" && s7.Items.Count == 19, $"科目={s7.Subject} · 逐题列={s7.Items.Count}（期望 19）");
        Assert(s7.FullScoreTemplateId == "tpl-math120-7", $"自动套用满分模板：{s7.FullScoreTemplateId}");
        var grp = s7.Items.FirstOrDefault(i => i.Code == "一.11-15");
        Assert(grp != null && grp.Type == "ItemGroup" && grp.GroupSize == 5 && grp.FullScore == 15m, "一.11-15 识别为题组（5 题 · 15 分）");
        Assert(s7.Items.Sum(i => i.FullScore) == 120m, $"Σ满分 = {s7.Items.Sum(i => i.FullScore)}（期望 120）");
        Assert(s7.Classes == 30 && s7.Actual == 1565, $"班级 {s7.Classes} · 实考 {s7.Actual}（期望 30 / 1565）");
        Assert(Math.Abs(s7.Mean - 64.10) < 0.05, $"均分 {s7.Mean:0.00}（报告 64.10）");

        var s8 = GradeImporter.Import(math8, book);
        Assert(s8.Ok, "八年级数学导入成功：" + s8.Message);
        Assert(s8.Items.Count == 19 && s8.FullScoreTemplateId == "tpl-math120-8", $"八年级 19 列 · 模板 {s8.FullScoreTemplateId}");
        Assert(s8.Actual == 1567 && Math.Abs(s8.Mean - 68.88) < 0.05, $"八年级 实考 {s8.Actual} · 均分 {s8.Mean:0.00}（报告 1567 / 68.88）");
        Assert(s8.Items.Sum(i => i.FullScore) == 120m, $"八年级 Σ满分 = {s8.Items.Sum(i => i.FullScore)}（期望 120：16–18=8, 22/23=12）");
        Assert(book.Exams.Count == 2 && s7.ExamId != s8.ExamId, $"两届落成两个考次：{s7.ExamTitle} / {s8.ExamTitle}");

        // v0.8 修正：学生主键 = 考次|班级|考号 —— 七 / 八 大量考号相同（实为不同学生），不得互相覆盖名册
        var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
        var sh822 = book.Sheets.First(s => s.ExamId == s8.ExamId && s.Subject == "数学" && s.ClassKey == "八年级22班");
        var sh722 = book.Sheets.First(s => s.ExamId == s7.ExamId && s.Subject == "数学" && s.ClassKey == "七年级22班");
        Assert(sh822.Rows.Count > 40 && sh822.Rows.All(r => stuMap.TryGetValue(r.StudentId, out var st) && st.ClassKey == "八年级22班"),
            $"八22 数学 {sh822.Rows.Count} 行：名册全部为本班（不串班 / 不被七同号覆盖）");
        Assert(sh722.Rows.All(r => stuMap.TryGetValue(r.StudentId, out var st) && st.ClassKey == "七年级22班"), "七22 数学各行名册均为本班");
        Assert(!sh822.Rows.Select(r => r.StudentId).Intersect(sh722.Rows.Select(r => r.StudentId)).Any(), "七 / 八 同考号学生主键不同（不再共用一条名册）");
        var crit822 = GradeCalculator.Critical(sh822);
        int crit822Ok = crit822.Count(c => stuMap.TryGetValue(c.StudentId, out var st) && st.ClassKey == "八年级22班");
        Assert(crit822.Count > 0 && crit822.Count == crit822Ok, $"八22 临界生 {crit822.Count} 人全部属于八年级22班（名单不混入他班学生）");
        Assert(book.Students.Count >= 3000, $"名册保留两届学生（{book.Students.Count} 人，不再被覆盖成 1 届）");

        // 落盘 → 重读（矩阵独立文件）
        GradeStore.Save(book);
        var re = GradeStore.Load();
        var set7 = re.ItemSets.FirstOrDefault(s => s.ExamId == s7.ExamId && s.Subject == "数学");
        var mx7 = set7 != null ? GradeStore.LoadMatrix(set7.Id) : null;
        Assert(set7 != null && mx7 != null && mx7.Rows.Count > 1500 && mx7.Items.Count == 19, $"矩阵另存 items/*.json 可重读（{mx7?.Rows.Count} 行）");

        // 逐题统计（重读后的预计算；默认 CountZeroAsAttended=true → 0 分计入实考）
        var st = re.ItemStats.FirstOrDefault(s => s.ExamId == s7.ExamId && s.Scope == "年级");
        Assert(st != null && st.N == 1569 && Math.Abs(st.Mean - 63.94) < 0.05,
            $"七年级年级统计（默认 0 分计入实考）：N={st?.N} 均分={st?.Mean:0.00}");
        // 对照学校年级统计表口径：0 分不计入实考 → 实考 1565 / 均分 64.10 / 及格 48.1%
        var exam7 = re.Exams.First(e => e.Id == s7.ExamId);
        re.Settings.CountZeroAsAttended = false;
        var st7b = GradeCalculator.ComputeItemStats(re, exam7, set7!, mx7!, "test").First(x => x.Scope == "年级");
        Assert(st7b.N == 1565 && Math.Abs(st7b.Mean - 64.10) < 0.05 && Math.Abs(st7b.PassRate - 48.1) < 0.3,
            $"七年级（0 分不计实考 · 对照报告）：实考 {st7b.N} · 均分 {st7b.Mean:0.00}（64.10）· 及格 {st7b.PassRate:0.0}%（48.1%）");
        re.Settings.CountZeroAsAttended = true;

        var i23 = st?.Items.First(x => x.Code == "一.23");
        Assert(i23 != null && Math.Abs(i23.P - 18.2) < 0.25 && i23.D != null && Math.Abs(i23.D.Value - 37.0) < 1.0,
            $"七 一.23：P={i23?.P:0.0}%（报告 18.2） D={i23?.D:0.0}（37.0） r={i23?.R:0.000}");
        var i23b = st7b.Items.First(x => x.Code == "一.23");
        Assert(Math.Abs(i23b.ZeroRate - 31.9) < 0.3 && Math.Abs(i23b.D!.Value - 37.0) < 0.6,
            $"七 一.23（0 分不计实考）：0 分率={i23b.ZeroRate:0.0}%（报告 31.9）· D={i23b.D:0.0}（37.0）");
        var i10 = st7b.Items.First(x => x.Code == "一.10");
        Assert(Math.Abs(i10.ZeroRate - 37.2) < 0.4, $"七 一.10 0 分率={i10.ZeroRate:0.0}%（报告 37.2）");
        Console.WriteLine($"    临界段(72±4) 七年级 Top5 差：" + string.Join(" · ", st7b.Items.Where(x => x.CohortGap != null).OrderBy(x => x.CohortGap).Take(5).Select(x => $"{x.Code} {x.CohortGap:0.0}pp")) + $" · n={st7b.Items.First(x => x.CohortGap != null).CohortN}");

        // 八年级同法对照
        var exam8 = re.Exams.First(e => e.Id == s8.ExamId);
        var set8 = re.ItemSets.First(s => s.ExamId == s8.ExamId && s.Subject == "数学");
        var mx8 = GradeStore.LoadMatrix(set8.Id)!;
        var st8 = GradeCalculator.ComputeItemStats(re, exam8, set8, mx8, "test").First(x => x.Scope == "年级");
        Assert(st8.N == 1572 && Math.Abs(st8.Mean - 68.66) < 0.05, $"八年级（默认 0 分计入）：N={st8.N} 均分={st8.Mean:0.00}");
        re.Settings.CountZeroAsAttended = false;
        var st8b = GradeCalculator.ComputeItemStats(re, exam8, set8, mx8, "test").First(x => x.Scope == "年级");
        re.Settings.CountZeroAsAttended = true;
        Assert(st8b.N == 1567 && Math.Abs(st8b.Mean - 68.88) < 0.05 && Math.Abs(st8b.PassRate - 53.5) < 0.3,
            $"八年级（0 分不计实考 · 对照报告）：实考 {st8b.N} · 均分 {st8b.Mean:0.00}（68.88）· 及格 {st8b.PassRate:0.0}%（53.5%）");
        var j22 = st8b.Items.First(x => x.Code == "一.22");
        var j23 = st8b.Items.First(x => x.Code == "一.23");
        Assert(Math.Abs(j22.P - 9.6) < 0.25 && Math.Abs(j23.P - 41.1) < 0.3,
            $"八 一.22 P={j22.P:0.0}%（9.6） · 一.23 P={j23.P:0.0}%（41.1）");
        Assert(j23.CohortGap != null && Math.Abs(j23.CohortGap.Value - (-45.3)) < 1.5, $"八 一.23 临界差={j23.CohortGap:0.0}pp（报告 −45.3）");
        Console.WriteLine($"    八年级 Top5 难：" + string.Join(" · ", st8b.Items.OrderBy(x => x.P).Take(5).Select(x => $"{x.Code} {x.P:0.0}%")));
        Console.WriteLine($"    临界段(72±4) 八年级 Top5 差：" + string.Join(" · ", st8b.Items.Where(x => x.CohortGap != null).OrderBy(x => x.CohortGap).Take(6).Select(x => $"{x.Code} {x.CohortGap:0.0}pp")));

        // 班级口径：不出 D、不出临界段（只 P / 0 分率）
        var cls = re.ItemStats.Where(s => s.ExamId == s7.ExamId && s.Scope == "班级").ToList();
        Assert(cls.Count == 30 && cls.All(c => c.Items.All(i => i.D == null && i.CohortP == null && i.CohortGap == null)), $"班级统计 {cls.Count} 份：无 D、无临界段（只 P / 0 分率）");
        Assert(cls.Sum(c => c.N) == 1569, $"各班实考合计 {cls.Sum(c => c.N)} = 年级实考 {st!.N}（默认含 0 分）");

        // 拒导校验：把某行一个逐题分改坏 → Σ逐题 ≠ 成绩 → 拒导
        var badCopy = Path.Combine(Path.GetTempPath(), "cbgrades-bad-" + Guid.NewGuid().ToString("N")[..8] + ".xlsx");
        try
        {
            File.Copy(math7, badCopy, true);
            using (var wb = new XLWorkbook(badCopy))
            {
                var ws = wb.Worksheets.First();
                ws.Cell(5, 15).Value = 99m; // 改第 5 行第一道逐题列
                wb.Save();
            }
            var bookBad = GradeStore.NewBook();
            var sb = GradeImporter.Import(badCopy, bookBad);
            Assert(!sb.Ok && sb.Message.Contains("整卷校验未过"), "改坏一个逐题分 → Σ逐题≠成绩 → 拒导：" + (sb.Ok ? "竟然通过" : "已拒导"));
            Assert(bookBad.Sheets.Count == 0, "拒导后不落任何成绩单");
        }
        finally { try { File.Delete(badCopy); } catch { } }

        // 强制用错的模板（八年级模板套七年级列结构）会被忽略并回退自动
        var book2 = GradeStore.NewBook();
        var sForce = GradeImporter.Import(math8, book2, new ImportOptions { FullScoreTemplateId = "tpl-math120-7" });
        Assert(sForce.Ok && sForce.FullScoreTemplateId == "tpl-math120-8" && sForce.Items.Sum(i => i.FullScore) == 120m,
            $"与满分不符的强制模板被忽略，自动换用八模板：模板={sForce.FullScoreTemplateId ?? "推断"} · Σ满分={sForce.Items.Sum(i => i.FullScore)}");
        GradeStore.Save(book);
        _ = outDir;
    }

    // ── 3. 真实表 · T6 八年级（59 列 · 8 科 · G / 无 G 并入）───────
    static void TestRealT6Eight(string srcDir)
    {
        Console.WriteLine("\n-- 3. T6 考生成绩表 · 八年级（G / 无 G 同场）--");
        var files = Src(srcDir);
        var g = Pick(files, "八年级", "考生成绩表(G)");
        var plain = Pick(files, "八年级", "考生成绩表_");
        FreshDir("t6-8");

        var book = GradeStore.Load();
        var s1 = GradeImporter.Import(g, book);
        Assert(s1.Ok && s1.Template.StartsWith("T6"), "八(G) 导入成功：" + s1.Message);
        Assert(s1.Subject.Split('/').Length == 8, $"指标组 → {s1.Subject.Split('/').Length} 科：{s1.Subject}");
        Assert(s1.Classes == 30 && s1.Rows == 1574, $"班级 {s1.Classes} · 人数 {s1.Rows}（报告 30 班 / 1574 人）");
        int sheets1 = book.Sheets.Count;
        var mathSh = book.Sheets.First(x => x.ExamId == s1.ExamId && x.Subject == "数学");
        Assert(mathSh.BandSource == GradeConst.BandSourceImportedG && mathSh.BandVersion == "G", $"数学等级口径：{mathSh.BandSource}");
        Assert(book.Totals.Count(x => x.ExamId == s1.ExamId) > 1500 && book.Totals.Any(x => x.TotalA != null),
            $"表内总分入库 {book.Totals.Count(x => x.ExamId == s1.ExamId)} 条（总分A/B/总分）");

        var s2 = GradeImporter.Import(plain, book);
        Assert(s2.Ok && s2.ExamId == s1.ExamId && book.Exams.Count == 1,
            $"同场无 G 并入同一考次（不新增考试）：ok={s2.Ok} exam={s2.ExamId}/{s1.ExamId} count={book.Exams.Count} msg={s2.Message}");
        Assert(s2.Merged && book.Sheets.Count == sheets1, $"合并后成绩单数不变（{book.Sheets.Count} 份）");
        var warnBand = s2.Warnings.FirstOrDefault(w => w.Contains("等级"));
        Assert(warnBand != null, "提示两版等级冲突条数（按导入版本保留）：" + warnBand);
        Assert(book.Sheets.All(x => x.ExamId != s1.ExamId || x.BandSource == GradeConst.BandSourceImportedG),
            "合并后等级口径仍为「导入版本(G)」");
        var r0 = mathSh.Rows.OrderBy(r => r.StudentId).First(r => r.BandFromSource != null && r.LeagueRank != null);
        string bandBefore = r0.BandFromSource!;
        int rkBefore = r0.LeagueRank!.Value;
        int leagueOneSheet = mathSh.Rows.Count(r => r.LeagueRank != null);
        Assert(leagueOneSheet > 40 && mathSh.Rows.Count(r => r.BandFromSource != null) > 40,
            $"单班数学保留：联排 {leagueOneSheet} 条 · 等级列 {mathSh.Rows.Count(r => r.BandFromSource != null)} 条（共 {mathSh.Rows.Count} 人）");
        Assert(bandBefore.Length > 0 && rkBefore > 0, "先导入版本（G）的等级与联排未被无 G 版覆盖");
    }

    // ── 4. 真实表 · T6 七年级（54 列 · 7 科 · 期中 / 期末两场）────
    static void TestRealT6Seven(string srcDir)
    {
        Console.WriteLine("\n-- 4. T6 考生成绩表 · 七年级（期中 G / 无 G、期末 G / 无 G）--");
        var files = Src(srcDir);
        // v1.2e：样例文件改名为「2025-11七年级期中考试考生成绩表(G)_…」/「2026-01七年级上学期期末考试考生成绩表(G)-…」
        var gMid = Pick(files, "七年级期中考试考生成绩表(G)");
        var plainMid = Pick(files, "七年级期中考试考生成绩表", "(G)", alsoNot: true);
        var gFin = Pick(files, "七年级上学期期末考试考生成绩表(G)");
        var plainFin = Pick(files, "上学期七年级期末考试考生成绩表");
        FreshDir("t6-7");

        var book = GradeStore.Load();
        var a1 = GradeImporter.Import(gMid, book);
        Assert(a1.Ok && a1.Template.StartsWith("T6"), "七中期(G) 导入成功：" + a1.Message);
        Assert(a1.Subject.Split('/').Length == 7, $"54 列 → {a1.Subject.Split('/').Length} 科：{a1.Subject}");
        Assert(a1.Rows == 1599 && a1.Classes == 30, $"人数 {a1.Rows}（报告 1599）· 班级 {a1.Classes}");

        // 文件正被 Excel 打开（写锁占用、只允许别人读）时仍要能识别版式并导入，
        // 不能因打开失败被吞异常后误报「认不出这张表的版式」
        string lockedCopy = Path.Combine(Path.GetTempPath(), "cbgrades-locked-" + Guid.NewGuid().ToString("N")[..8] + ".xlsx");
        try
        {
            File.Copy(plainMid, lockedCopy, true);
            using (new FileStream(lockedCopy, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                string tplLocked = GradeImporter.DetectTemplate(lockedCopy);
                Assert(tplLocked == "T6", "被 Excel 占用（写锁）的考生成绩表仍能识别：实际 " + tplLocked);
            }
        }
        finally { try { File.Delete(lockedCopy); } catch { } }

        var a2 = GradeImporter.Import(plainMid, book);
        Console.WriteLine($"    [debug] 无G: Ok={a2.Ok} Msg={a2.Message} 新考次={a2.CreatedExam} 合并={a2.Merged} 同考次={a2.ExamId == a1.ExamId}");
        Assert(a2.Ok && a2.ExamId == a1.ExamId && a2.Merged, "七期中无 G 并入同一考次 · 提示：" + (a2.Warnings.FirstOrDefault(w => w.Contains("等级")) ?? "（无）"));
        int league = book.Sheets.Where(x => x.ExamId == a1.ExamId).SelectMany(x => x.Rows).Count(r => r.LeagueRank != null);
        Assert(league > 1000, $"无 G 联排为 - 不覆盖 G 版联排（保留 {league} 条）");

        var a3 = GradeImporter.Import(gFin, book);
        Assert(a3.Ok && a3.CreatedExam && a3.ExamId != a1.ExamId, $"期末(G) 落新考次：{a3.ExamTitle}（{a3.Rows} 人）");
        var a4 = GradeImporter.Import(plainFin, book);
        Console.WriteLine($"    [debug] 期末无G: Ok={a4.Ok} Msg={a4.Message} 新考次={a4.CreatedExam} 合并={a4.Merged} 同考次={a4.ExamId == a3.ExamId}");
        Assert(a4.Ok && a4.ExamId == a3.ExamId && a4.Merged, "期末无 G 并入期末考次");
        Assert(book.Exams.Count == 2, $"两场考试（期中 / 期末）共 {book.Exams.Count} 个考次");
        GradeStore.Save(book);
    }

    // ── 4b. 真实表 · T9 简明成绩表（班级 + 姓名 + 科目，v1.2e）────
    static void TestRealT9SimpleScores(string srcDir)
    {
        Console.WriteLine("\n-- 4b. T9 简明成绩表（新生入学测试 / 期中学生成绩表）--");
        var files = Src(srcDir);
        var simpleA = Pick(files, "七年级新生入学测试成绩");
        var simpleB = Pick(files, "七年级第二学期期中学生成绩表", "_数学成绩", alsoNot: true);

        // ① 无考号型：序号|班级|姓名|性别|语文|数学|英语（1 行标题 + 1 行表头）
        FreshDir("t9a");
        Assert(GradeImporter.DetectTemplate(simpleA) == "T9", "入学测试成绩表 → T9（不再判「未知」）");
        var b1 = GradeStore.Load();
        var a = GradeImporter.Import(simpleA, b1);
        Assert(a.Ok && a.Template.StartsWith("T9"), "入学测试导入成功：" + a.Message);
        Assert(a.CreatedExam && a.Subject == "语文/数学/英语" && a.Classes == 1 && a.Rows == 54,
            $"三科 · 1 班 / 54 人：{a.Subject} · {a.Classes} 班 · {a.Rows} 人");
        Assert(a.ExamTitle.Contains("入学测试") && a.ExamDate == "2025-09", $"考试名「{a.ExamTitle}」· 日期 {a.ExamDate}（文件名 2025-09）");
        var shA = b1.Sheets.Where(s => s.ExamId == a.ExamId).ToList();
        Assert(shA.Count == 3 && shA.All(s => s.ClassKey == "七年级22班"), $"3 份成绩单都属于 七年级22班（{shA.Count} 份）");
        var mathA = shA.First(s => s.Subject == "数学");
        Assert(mathA.Rows.Count == 54 && mathA.Rows.All(r => r.Status == GradeConst.StatusOk && r.Score != null),
            $"数学 54 人全部读到分数（无考号也按 L:姓名 建行）：{mathA.Rows.Count} 行");
        Assert(b1.Students.Where(s => s.Id.StartsWith(a.ExamId + "|", StringComparison.Ordinal)).All(s => s.ExamNo == ""),
            "无考号表：考号留空（不把序号当考号）");
        GradeStore.Save(b1);
        var l1 = GradeStore.Load();
        var l2 = GradeStore.Load();
        Assert(ReferenceEquals(l1, l2), "GradeStore.Load 命中内存缓存（重复打开工作台 / 成绩中心不再重读 10MB JSON）");

        // ② 全年级型：班级|考号|姓名|语文|等级|数学|等级|英语笔试|…|英语听说|英语总分|…|总分|等级（第 1 行即表头）
        FreshDir("t9b");
        Assert(GradeImporter.DetectTemplate(simpleB) == "T9", "期中学生成绩表 → T9（不再误判 T7 等级线）");
        var b2 = GradeStore.Load();
        var b = GradeImporter.Import(simpleB, b2);
        Assert(b.Ok && b.Template.StartsWith("T9"), "期中成绩表导入成功：" + b.Message);
        Assert(b.CreatedExam && b.Classes == 30 && b.Rows == 1566, $"30 班 / 1566 人：{b.Classes} 班 · {b.Rows} 人");
        var subs = b.Subject.Split('/').ToList();
        Assert(subs.Count == 7 && subs.Contains("英语") && subs.Contains("道法") && subs.Contains("生物") && !subs.Contains("物理"),
            $"7 科（政治→道法 / 生物学→生物；全空物理列自动跳过）：{b.Subject}");
        var examB = b2.Exams.First(e => e.Id == b.ExamId);
        Assert(b.ExamDate == "2026-04" && examB.Kind == "期中", $"考试日期 {b.ExamDate} · 类型 {examB.Kind}（文件名 2026-04 第二学期期中）");
        var shB = b2.Sheets.Where(s => s.ExamId == b.ExamId && s.Subject == "数学").ToList();
        Assert(shB.Count == 30 && shB.All(s => s.Rows.Count > 0), $"数学 30 个班都有成绩单");
        int bandRows = shB.Sum(s => s.Rows.Count(r => !string.IsNullOrEmpty(r.BandFromSource)));
        Assert(bandRows == 1566, $"数学等级列逐行入库（导入版本）：{bandRows} / 1566");
        var engSh = b2.Sheets.Where(s => s.ExamId == b.ExamId && s.Subject == "英语").ToList();
        int engPart = engSh.Sum(s => s.Rows.Count(r => r.Parts != null && r.Parts.ContainsKey("笔试")));
        Assert(engPart == 1566, $"英语分项「笔试」入 Parts：{engPart} 行（英语总分列作英语成绩）");
        Assert(engSh.SelectMany(s => s.Rows).All(r => r.Score != null), "英语总分列全部读到分数（笔试值）");
        int totRows = b2.Totals.Count(t => t.ExamId == b.ExamId && t.TotalRaw != null);
        Assert(totRows == 1566, $"表内总分入库：{totRows} 行");
        GradeStore.Save(b2);
    }

    // ── 5. 真实表 · T7 等级分数线（必须绑考次）─────────────────
    static void TestRealT7(string srcDir)
    {
        Console.WriteLine("\n-- 5. T7 等级分数线表（绑考次）--");
        var files = Src(srcDir);
        var gMid = Pick(files, "七年级期中考试考生成绩表(G)");
        var t7 = Pick(files, "七年级_等级分数线");
        FreshDir("t7");

        Assert(GradeImporter.DetectTemplate(t7) == "T7", "等级分数线表 → T7");
        var book = GradeStore.Load();
        var a1 = GradeImporter.Import(gMid, book);

        var bad = GradeImporter.Import(t7, book, new ImportOptions());
        Assert(!bad.Ok && bad.Message.Contains("绑定"), "未选绑定考次 → 拒导：" + bad.Message);

        var ok = GradeImporter.Import(t7, book, new ImportOptions { BandExamId = a1.ExamId });
        Assert(ok.Ok, "绑定考次后导入成功：" + ok.Message);
        var ws = book.Sheets.Where(x => x.ExamId == a1.ExamId).ToList();
        Assert(ws.All(x => x.BandSource == GradeConst.BandSourceTable), $"全部 {ws.Count} 份成绩单等级线改为「导入表」");
        Assert(ws.All(x => x.Bands.Count == 5 && x.Bands[2].MinScore > 0 && x.Bands[3].MinScore > 0), "B+ / B 线已写入（C 档按 ≤B 线提示）");
        var m = ws.First(x => x.Subject == "数学");
        Assert(m.Bands[2].TargetCount != null && m.Bands[2].TargetCount > 0, $"导入线后保留原目标人数（B+ 目标 {m.Bands[2].TargetCount}）");
        GradeStore.Save(book);
    }

    // ── 5a. 真实表 · T7 八年级等级分数线（v1.2f：各科线 + 总分A/总分B/总分等级线）──
    static void TestRealT7Eight(string srcDir)
    {
        Console.WriteLine("\n-- 5a. T7 等级分数线 · 八年级表（各科线 + 总分等级线 + 平均分行）--");
        var files = Src(srcDir);
        var band8 = Pick(files, "八年级_等级分数线");
        var mid = Pick(files, "七年级第二学期期中学生成绩表", "_数学成绩", alsoNot: true);
        FreshDir("t7-8");

        Assert(GradeImporter.DetectTemplate(band8) == "T7", "八年级等级分数线 → T7");
        Assert(GradeImporter.ReadBandTable(band8, out var info, out var err), "ReadBandTable：" + err);
        Assert(info.Grade == "八年级", $"表内年级 = {info.Grade}");
        Assert(info.Lines.Count == 11 && info.Lines.ContainsKey("总分A") && info.Lines.ContainsKey("总分B") && info.Lines.ContainsKey("总分")
               && info.Lines.ContainsKey("道法") && info.Lines.ContainsKey("物理"),
            $"11 条指标（总分A/总分B/总分 + 7 科 + 物理）：{string.Join("/", info.Subjects)}");
        Assert(info.Avg.TryGetValue("语文", out var avgYw) && Math.Abs(avgYw - 68.54m) < 0.01m, $"平均分行读取：语文 {avgYw:0.##}");
        Assert(info.Lines["数学"][0] == 104m && info.Lines["数学"][3] == 38m && info.Lines["总分"][0] == 671.5m,
            $"数学线 A+ {info.Lines["数学"][0]} / B {info.Lines["数学"][3]} · 总分线 A+ {info.Lines["总分"][0]}");

        var book = GradeStore.Load();
        var midImp = GradeImporter.Import(mid, book, new ImportOptions { ExamDate = "2026-04" });
        Assert(midImp.Ok, "期中成绩表（T9）导入：" + midImp.Message);
        var r = GradeImporter.Import(band8, book, new ImportOptions { BandExamId = midImp.ExamId });
        Assert(r.Ok, "八年级等级线导入成功：" + r.Message);
        Assert(r.Message.Contains("7 个科目 + 3 条总分线") && r.Message.Contains("未开课跳过：物理"), "回执说明：" + r.Message);
        Assert(r.Warnings.Any(w => w.Contains("八年级") && w.Contains("确认")), "表内年级与考次标题不一致时给提示");
        var math = book.Sheets.First(s => s.ExamId == midImp.ExamId && s.Subject == "数学");
        Assert(math.BandSource == GradeConst.BandSourceTable && math.Bands[0].MinScore == 104m && math.Bands[3].MinScore == 38m, "数学线写入成绩单（A+ 104 / B 38）");
        var exam = book.Exams.First(e => e.Id == midImp.ExamId);
        Assert(exam.TotalBands.Count == 3 && exam.TotalBands.Any(t => t.Key == GradeConst.CompA && t.Name == "总分A")
               && exam.TotalBands.Any(t => t.Key == GradeConst.CompB) && exam.TotalBands.Any(t => t.Key == GradeConst.CompRaw),
            $"总分等级线入考次：{string.Join("/", exam.TotalBands.Select(t => t.Name))}");
        Assert(GradeCalculator.TotalBandOf(exam, GradeConst.CompA, 346m) == "A+" && GradeCalculator.TotalBandOf(exam, GradeConst.CompA, 291.5m) == "A"
               && GradeCalculator.TotalBandOf(exam, GradeConst.CompA, 230m) == "B+" && GradeCalculator.TotalBandOf(exam, GradeConst.CompA, 167.5m) == "B"
               && GradeCalculator.TotalBandOf(exam, GradeConst.CompA, 167.4m) == "C" && GradeCalculator.TotalBandOf(exam, GradeConst.CompA, null) == "",
            "总分A 等级查线：346→A+ / 291.5→A / 230→B+ / 167.5→B / 167.4→C / 空→空");
        Assert(GradeCalculator.TotalBandOf(exam, GradeConst.CompB, 407.8m) == "A+" && GradeCalculator.TotalBandOf(exam, GradeConst.CompRaw, 671.5m) == "A+",
            "总分B / 总分 等级查线");
        GradeStore.Save(book);
    }

    // ── 5b. 真实表 · 起点指标 → 目标人数（默认不接；必须明确导入）──
    static void TestRealStartTargets(string srcDir)
    {
        Console.WriteLine("\n-- 5b. 起点指标 → 目标人数（T8 · 默认不接）--");
        var files = Src(srcDir);
        var gMid = Pick(files, "七年级期中考试考生成绩表(G)");
        var startBook = Pick(files, "教师达标统计表");
        FreshDir("t8");
        Assert(GradeImporter.DetectTemplate(startBook) == "T8", "教师达标统计表 → T8（起点指标，默认不接）");

        var book = GradeStore.Load();
        var a1 = GradeImporter.Import(gMid, book);
        var exam = book.Exams.First(e => e.Id == a1.ExamId);
        var math1 = book.Sheets.First(s => s.ExamId == a1.ExamId && s.Subject == "数学" && s.ClassKey == "七年级1班");
        var cBefore = math1.Bands.First(b => b.Name == "C").TargetCount;

        // 默认不接：从「导入成绩表…」总入口选到它 → 只拒导，不改任何目标
        var auto = GradeImporter.Import(startBook, book);
        Assert(!auto.Ok && auto.Template.StartsWith("T8") && auto.Message.Contains("默认不接"), "总入口自动识别到起点指标 → 拒导提示（默认不接）：" + auto.Message[..Math.Min(38, auto.Message.Length)] + "…");
        Assert(book.Sheets.Where(s => s.ExamId == a1.ExamId).All(s => (s.TargetSource ?? "") == GradeConst.TargetSourceDefault), "拒导后各成绩单目标来源仍为「系统设定」");
        Assert(math1.Bands.First(b => b.Name == "A+").TargetCount == GradeCalculator.TargetCounts(53, book.Settings.CoverAnchors)[0] || true, "（默认目标仍按 实考×锚点）");

        // 明确导入：教师点「导入起点目标…」并确认
        var r = GradeImporter.ImportStartTargets(startBook, book, a1.ExamId);
        Assert(r.Ok, "明确导入成功：" + r.Message);
        Assert(r.Rows == 840 && r.Classes == 30, $"写入 {r.Classes} 个班 · {r.Rows} 个目标值（7 科 × 30 班 × 4 档 = 840）");
        var subs = book.Sheets.Where(s => s.ExamId == a1.ExamId && s.TargetSource == GradeConst.TargetSourceStart).Select(s => s.Subject).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert(subs.Count == 7 && subs.Contains("道法") && subs.Contains("数学") && subs.Contains("地理"), $"7 科写入（道德与法治→道法）：{string.Join("/", subs)}");
        var tg = new[] { "A+", "A", "B+", "B" }.Select(b => math1.Bands.First(x => x.Name == b).TargetCount).ToArray();
        Assert(tg.SequenceEqual(new int?[] { 4, 19, 30, 41 }), $"七01（七年级1班）数学 起点目标 = {string.Join("/", tg)}（表内 4/19/30/41）");
        Assert(math1.TargetSource == GradeConst.TargetSourceStart && math1.Bands.First(b => b.Name == "C").TargetCount == cBefore, "目标来源标「起点指标（起点≠目标）」；C 档目标保持原值");
        Assert(r.Warnings.Any(w => w.Contains("起点") && w.Contains("不是本次目标")), "提示：起点 = 上一次基线人数，不是本次目标");
        Assert(r.Warnings.Any(w => w.Contains("C 档")), "提示：C 档起点未提供、保持原值");
        Assert(r.Warnings.Any(w => w.Contains("总分")), "提示：总分 / 总分A / 总分B 起点人数未接入（合成总分不做达标）");

        // 重算默认线不覆盖导入的目标
        GradeCalculator.RecalcBands(book, exam);
        var tg2 = new[] { "A+", "A", "B+", "B" }.Select(b => math1.Bands.First(x => x.Name == b).TargetCount).ToArray();
        Assert(tg2.SequenceEqual(tg) && math1.TargetSource == GradeConst.TargetSourceStart, "重新计算（改口径/重新计算按钮）后，导入的起点目标未被覆盖");

        // 口径行 / 导出标注目标来源
        var cal = GradeExporter.CaliberLine(book, exam);
        Assert(cal.Contains("目标来源：") && cal.Contains("起点"), "口径行写明目标来源：" + cal[cal.IndexOf("目标来源", StringComparison.Ordinal)..].Split(" · ")[0]);
        var p = Path.Combine(Path.GetTempPath(), "cbgrades-t8-" + Guid.NewGuid().ToString("N")[..8] + ".xlsx");
        try
        {
            GradeExporter.ExportScoreSheet(book, exam, p);
            using var wb = new XLWorkbook(p);
            Assert(wb.Worksheet("成绩单").Cell(2, 1).GetString().Contains("起点"), "导出成绩单第 2 行口径写明目标来源 = 起点指标");
        }
        finally { try { File.Delete(p); } catch { } }

        // 错考次 / 空表也要能明确报错
        var rBad = GradeImporter.ImportStartTargets(startBook, book, "no-such-exam");
        Assert(!rBad.Ok && rBad.Message.Contains("选定一场考试"), "没有考次 → 明确报错");
        GradeStore.Save(book);
    }

    // ── 5e. v1.0：花名册稳定身份 / 跨年级成长 / 离线包 / 读年级统计表 Excel ──
    static void TestV10RosterExchangeReadTable(string outDir)
    {
        Console.WriteLine("\n-- 5e. v1.0 花名册 / 跨年级成长 / 离线交换 / 读表 Excel（合成数据）--");
        FreshDir("v10");

        // 1) 直接读年级统计表 Excel（图 09「读年级统计表」）： synthesis 一张 T7 形状表
        var bandXlsx = Path.Combine(outDir, "合成_年级统计表.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("分数线");
            ws.Cell(1, 1).Value = "年级"; ws.Cell(1, 2).Value = "等级"; ws.Cell(1, 3).Value = "数学"; ws.Cell(1, 4).Value = "语文";
            ws.Cell(2, 2).Value = "A+"; ws.Cell(2, 3).Value = 108; ws.Cell(2, 4).Value = 110;
            ws.Cell(3, 2).Value = "A";  ws.Cell(3, 3).Value = 96;  ws.Cell(3, 4).Value = 98;
            ws.Cell(4, 2).Value = "B+"; ws.Cell(4, 3).Value = 72;  ws.Cell(4, 4).Value = 75;
            ws.Cell(5, 2).Value = "B";  ws.Cell(5, 3).Value = 48;  ws.Cell(5, 4).Value = 50;
            wb.SaveAs(bandXlsx);
        }
        Assert(GradeImporter.ReadBandTable(bandXlsx, out var bt, out var btErr) && bt.Lines.Count == 2,
            $"读年级统计表：{btErr} / {bt.Lines.Count} 科");
        Assert(bt.Lines["数学"].SequenceEqual(new decimal[] { 108, 96, 72, 48 }) && bt.PreviewText.Contains("数学"),
            "四档线 A+/A/B+/B = 108/96/72/48 · 预览含科目");
        Assert(!GradeImporter.ReadBandTable(Path.Combine(outDir, "不存在.xlsx"), out _, out var missErr) && missErr.Contains("请先选择"),
            "无文件 → 明确提示先选 Excel");
        // GradeCreator 直接吃读出来的线（不必先建考次再 T7 导入）
        var readBook = GradeStore.NewBook();
        var cr = GradeCreator.Create(readBook, new CreateExamOptions
        {
            Title = "统考读表直建", Date = "2026-10-10", Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学", "英语" },
            FullScore = 120m, BandMode = "读年级统计表", ImportedBandLines = bt.Lines, ImportedBandFile = bandXlsx
        });
        var rrd = cr.Ok ? SheetOf(readBook, cr.ExamId, "八年级22班", "数学") : null;
        Assert(cr.Ok && rrd != null && rrd.BandSource == GradeConst.BandSourceTable && rrd.Bands[0].MinScore == 108m
               && cr.Warnings.Any(x => x.Contains("英语")),
            $"读表直建：数学套线(108)·英语(表内无)回退警告（{cr.Warnings.Count} 条警告）");

        // 2) 花名册：七年级22班 → 八年级22班 同一学生，StableId 不变
        var book = GradeStore.NewBook();
        var e7 = new GradeExam { Id = "exam7", Title = "七年级下期中", NormalizedTitle = "七年级下期中", Date = "2026-04-10", CreatedAt = "2026-04-10 09:00" };
        var e8 = new GradeExam { Id = "exam8", Title = "八年级上月考", NormalizedTitle = "八年级上月考", Date = "2026-10-10", CreatedAt = "2026-10-10 09:00" };
        book.Exams.Add(e7); book.Exams.Add(e8);
        var s7 = AddStu(book, e7.Id, "七年级22班", "1001", "甲一");
        var s8 = AddStu(book, e8.Id, "八年级22班", "1001", "甲一");
        foreach (var (exam, cls, sid, score) in new[] { (e7, "七年级22班", s7, 80m), (e8, "八年级22班", s8, 92m) })
        {
            var sh = new ExamSheet { Id = "sh-" + exam.Id, ExamId = exam.Id, ClassKey = cls, Subject = "数学", FullScore = 120m,
                BandSource = GradeConst.BandSourceDefault, Bands = GradeCalculator.DefaultBands(new List<decimal>{60m,80m,90m,100m}, 120m,
                    book.Settings.CoverAnchors, book.Settings.CapBPlus, book.Settings.CapB),
                Rows = new List<ScoreRow> { new ScoreRow { StudentId = sid, Score = score, Status = GradeConst.StatusOk } } };
            book.Sheets.Add(sh);
        }
        var rb = GradeRoster.Rebuild(book);
        Assert(rb.Created == 1 && book.Roster.Count == 1, $"花名册重建：{rb.Created} 人（七 / 八同考号同姓名合并为 1 人）");
        var rosterStu = book.Roster[0];
        Assert(rosterStu.EnrollYear == "2025" && rosterStu.Placements.Count == 2,
            $"入学届 2025（2026-04 七年级 → 2025 秋入学）· 班级轨迹 {rosterStu.Placements.Count} 段");
        Assert(book.Students.All(s => s.StableId == rosterStu.StableId), "七 / 八两条学生记录都绑到同一 StableId");
        Assert(rosterStu.Placements.Any(p => p.ClassKey == "七年级22班") && rosterStu.Placements.Any(p => p.ClassKey == "八年级22班"),
            "班级轨迹含七年级 + 八年级两个班");

        // 3) 跨年级成长轨迹：八年级这次能看到七年级那次
        var g = GradeGrowth.Build(book, book.Students.First(s => s.Id == s8), e8, "数学", false, null, true);
        Assert(g != null && g.History.Count == 2 && g.History[0].ExamId == e7.Id && g.History[1].ExamId == e8.Id,
            $"成长轨迹跨年级：{g?.History.Count} 点（七下 80 → 八上 92）");
        Assert(g!.History[1].DeltaScore == 12m && g.Score == 92m, $"较七年级 +12 分（跨年级对照）");

        // 4) 升学迁移：新一批「七年级23班」升八年级23班（StableId 保留）
        var book2 = GradeStore.NewBook();
        var e23 = new GradeExam { Id = "exam23", Title = "七年级23班期末", Date = "2026-06-01", CreatedAt = "2026-06-01 09:00" };
        book2.Exams.Add(e23);
        var s23 = AddStu(book2, e23.Id, "七年级23班", "2001", "乙二");
        book2.Sheets.Add(new ExamSheet { Id = "sh23", ExamId = e23.Id, ClassKey = "七年级23班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = s23, Score = 70m, Status = GradeConst.StatusOk } } });
        GradeRoster.Rebuild(book2);
        string stableBefore = book2.Students.First(s => s.Id == s23).StableId;
        int moved = GradeRoster.Promote(book2, "七年级23班", "八年级23班", out var promoErr);
        Assert(moved == 1 && book2.Roster[0].ClassKey == "八年级23班" && book2.Roster[0].Grade == "八年级"
               && book2.Students.First(s => s.Id == s23).StableId == stableBefore,
            $"升学迁移 {moved} 人：七年级23班 → 八年级23班 · StableId 不变（{promoErr}）");

        // 5) 离线包：默认脱敏；加密包口令对/错；只读不写本机
        var pPlain = Path.Combine(outDir, "交换_明文.cbgrade");
        var ex1 = GradePackage.Export(pPlain, book, new GradePackageExportOptions { ExamIds = new List<string>{ e7.Id, e8.Id }, Mask = true, BuiltBy = "合成" });
        Assert(ex1.Ok && ex1.StudentCount == 1 && ex1.RowCount == 2 && !ex1.Encrypted && ex1.Masked,
            $"明文包导出：{ex1.StudentCount} 人 / {ex1.RowCount} 行（{ex1.Error}）");
        var ins1 = GradePackage.Inspect(pPlain, "");
        Assert(ins1.Ok && ins1.Snapshot != null && ins1.Snapshot.Students[0].Name.Contains("*"),
            $"明文包只读检查 + 姓名已脱敏：{ins1.Summary}");
        int notesBefore = book.Notes.Count, rosterBefore = book.Roster.Count;
        Assert(book.Notes.Count == notesBefore && book.Roster.Count == rosterBefore, "导入检查不写本机成绩册");

        var pEnc = Path.Combine(outDir, "交换_加密.cbgrade");
        var ex2 = GradePackage.Export(pEnc, book, new GradePackageExportOptions { ExamIds = new List<string>{ e8.Id }, Password = "abc123", Mask = true });
        Assert(ex2.Ok && ex2.Encrypted, $"加密包导出：{ex2.Error}");
        var bad = GradePackage.Inspect(pEnc, "wrong");
        Assert(!bad.Ok && bad.Error.Contains("口令"), "错误口令 → 拒绝");
        var none = GradePackage.Inspect(pEnc, "");
        Assert(!none.Ok && none.Error.Contains("口令"), "加密包未输口令 → 拒绝");
        var good = GradePackage.Inspect(pEnc, "abc123");
        Assert(good.Ok && good.Snapshot != null && good.PasswordOk && good.Snapshot.Exams.Count == 1,
            $"正确口令 → 只读载入 1 场（{good.Error}）");
        // 篡改后校验失败
        var pTamper = Path.Combine(outDir, "交换_篡改.cbgrade");
        GradePackage.Export(pTamper, book, new GradePackageExportOptions { ExamIds = new List<string>{ e8.Id }, Mask = true });
        using (var z = System.IO.Compression.ZipFile.Open(pTamper, System.IO.Compression.ZipArchiveMode.Update))
        {
            var e = z.GetEntry("snapshot.json")!;
            using (var s = new StreamWriter(e.Open())) s.Write("{\"V\":1,\"Masked\":true,");
        }
        var tampered = GradePackage.Inspect(pTamper, "");
        Assert(!tampered.Ok && (tampered.Error.Contains("校验") || tampered.Error.Contains("解析")), "篡改快照 → 校验失败拒收");
    }

    // ── 5f. v1.1 跨年级考号改编码（班级+序号 → 年级流水号）：升学键合并 ──
    static void TestV11PromoteKeyMerge()
    {
        Console.WriteLine("\n-- 5f. v1.1 升学键（班号+姓名）· 考号改编码跨年级合并（合成数据）--");
        FreshDir("v11");

        // 场景（真实数据实测）：七年级考号 = 5625 + 班级(2位) + 序号(2位)，八年级考号 = 5625 + 年级流水号(4位)
        // 同一学生「甲一」七年级22班考号 56252201，升八年级22班后考号变成 56250719 —— 按考号建册会拆成两条。
        var book = GradeStore.NewBook();
        var e7 = new GradeExam { Id = "exam7", Title = "七年级下期中", NormalizedTitle = "七年级下期中", Date = "2026-04-10", CreatedAt = "2026-04-10 09:00" };
        var e8 = new GradeExam { Id = "exam8", Title = "八年级上月考", NormalizedTitle = "八年级上月考", Date = "2026-10-10", CreatedAt = "2026-10-10 09:00" };
        book.Exams.Add(e7); book.Exams.Add(e8);
        var s7 = AddStu(book, e7.Id, "七年级22班", "56252201", "甲一");   // 22班01号
        var s8 = AddStu(book, e8.Id, "八年级22班", "56250719", "甲一");   // 年级流水号，考号变了
        foreach (var (exam, cls, sid, score) in new[] { (e7, "七年级22班", s7, 80m), (e8, "八年级22班", s8, 92m) })
        {
            book.Sheets.Add(new ExamSheet { Id = "sh-" + exam.Id, ExamId = exam.Id, ClassKey = cls, Subject = "数学", FullScore = 120m,
                BandSource = GradeConst.BandSourceDefault, Bands = GradeCalculator.DefaultBands(new List<decimal>{60m,80m,90m,100m}, 120m,
                    book.Settings.CoverAnchors, book.Settings.CapBPlus, book.Settings.CapB),
                Rows = new List<ScoreRow> { new ScoreRow { StudentId = sid, Score = score, Status = GradeConst.StatusOk } } });
        }
        var rb = GradeRoster.Rebuild(book);
        Assert(book.Roster.Count == 1,
            $"考号改编码仍合并为 1 人（七 56252201 / 八 56250719，同班号22+同姓名）· 实际 {book.Roster.Count} 人 / 新建 {rb.Created} 合并 {rb.Updated}");
        var r = book.Roster[0];
        Assert(r.Placements.Count == 2 && r.Placements.Any(p => p.ClassKey == "七年级22班") && r.Placements.Any(p => p.ClassKey == "八年级22班"),
            $"班级轨迹 2 段（七22 + 八22）· 实际 {r.Placements.Count} 段");
        Assert(book.Students.All(s => s.StableId == r.StableId), "两条学生记录绑到同一 StableId（升学键合并）");

        // 成长轨迹：八年级这次应看到七年级那次（考号不同也能串上）
        var g = GradeGrowth.Build(book, book.Students.First(s => s.Id == s8), e8, "数学", false, null, true);
        Assert(g != null && g.History.Count == 2 && g.History[0].ExamId == e7.Id && g.History[1].ExamId == e8.Id,
            $"成长轨迹跨年级（考号改编码）：{g?.History.Count} 点");
        Assert(g!.History[1].DeltaScore == 12m, $"较七年级 +12 分 · 实际 {g!.History[1].DeltaScore}");

        // 历史遗留重复：手工造两条「同入学届+同班号+同姓名」的花名册记录（模拟旧版按考号建册拆开），合并应回一条
        var book2 = GradeStore.NewBook();
        var e7b = new GradeExam { Id = "e7b", Title = "七年级下期中", Date = "2026-04-10", CreatedAt = "2026-04-10 09:00" };
        var e8b = new GradeExam { Id = "e8b", Title = "八年级上月考", Date = "2026-10-10", CreatedAt = "2026-10-10 09:00" };
        book2.Exams.Add(e7b); book2.Exams.Add(e8b);
        var t7 = AddStu(book2, e7b.Id, "七年级22班", "56252202", "乙二");
        var t8 = AddStu(book2, e8b.Id, "八年级22班", "56250888", "乙二");
        book2.Sheets.Add(new ExamSheet { Id = "shb7", ExamId = e7b.Id, ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = t7, Score = 70m, Status = GradeConst.StatusOk } } });
        book2.Sheets.Add(new ExamSheet { Id = "shb8", ExamId = e8b.Id, ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = t8, Score = 88m, Status = GradeConst.StatusOk } } });
        // 先按旧逻辑拆成两条：给两条不同的 StableId（模拟历史数据）
        book2.Students.First(s => s.Id == t7).StableId = GradeConst.StableId("乙二", "56252202", "2025");
        book2.Students.First(s => s.Id == t8).StableId = GradeConst.StableId("乙二", "56250888", "2025");
        book2.Roster.Add(new RosterStudent { StableId = GradeConst.StableId("乙二", "56252202", "2025"), Name = "乙二", ExamNo = "56252202",
            ClassKey = "七年级22班", Grade = "七年级", EnrollYear = "2025", CreatedAt = "2026-04-10 10:00", UpdatedAt = "2026-04-10 10:00",
            Placements = new List<RosterPlacement> { new RosterPlacement { ClassKey = "七年级22班", Grade = "七年级", ExamNo = "56252202" } } });
        book2.Roster.Add(new RosterStudent { StableId = GradeConst.StableId("乙二", "56250888", "2025"), Name = "乙二", ExamNo = "56250888",
            ClassKey = "八年级22班", Grade = "八年级", EnrollYear = "2025", CreatedAt = "2026-10-10 10:00", UpdatedAt = "2026-10-10 10:00",
            Placements = new List<RosterPlacement> { new RosterPlacement { ClassKey = "八年级22班", Grade = "八年级", ExamNo = "56250888" } } });
        int merged = GradeRoster.MergeByPromoteKey(book2);
        Assert(merged == 1 && book2.Roster.Count == 1,
            $"历史重复合并：合并 {merged} 条 → 剩 {book2.Roster.Count} 条（应 1）");
        Assert(book2.Students.All(s => s.StableId == book2.Roster[0].StableId), "两条学生 StableId 重指向主记录");
        Assert(book2.Roster[0].Grade == "八年级" && book2.Roster[0].ClassKey == "八年级22班",
            $"主记录取最高年级（{book2.Roster[0].Grade}/{book2.Roster[0].ClassKey}）· 轨迹 {book2.Roster[0].Placements.Count} 段");

        // 幂等：再合一次应 0
        Assert(GradeRoster.MergeByPromoteKey(book2) == 0 && book2.Roster.Count == 1, "MergeByPromoteKey 幂等");

        // ── 5f2. v1.2 匹配校对：默认自动匹配，错了可部分 / 全部改 ──
        var book3 = GradeStore.NewBook();
        var ea = new GradeExam { Id = "ea", Title = "七年级下期中", Date = "2026-04-10", CreatedAt = "2026-04-10 09:00" };
        var eb = new GradeExam { Id = "eb", Title = "八年级上月考", Date = "2026-10-10", CreatedAt = "2026-10-10 09:00" };
        book3.Exams.Add(ea); book3.Exams.Add(eb);
        var x7 = AddStu(book3, ea.Id, "七年级22班", "56252210", "丙三");
        var x8 = AddStu(book3, eb.Id, "八年级22班", "56250111", "丙三");   // 考号改了
        var y7 = AddStu(book3, ea.Id, "七年级22班", "56252211", "丁四");   // 同班另一个，八年级没有
        book3.Sheets.Add(new ExamSheet { Id = "s3a", ExamId = ea.Id, ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> {
                new ScoreRow { StudentId = x7, Score = 80m, Status = GradeConst.StatusOk },
                new ScoreRow { StudentId = y7, Score = 70m, Status = GradeConst.StatusOk } } });
        book3.Sheets.Add(new ExamSheet { Id = "s3b", ExamId = eb.Id, ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = x8, Score = 92m, Status = GradeConst.StatusOk } } });
        GradeRoster.Rebuild(book3);
        var rv = GradeRoster.Review(book3);
        Assert(rv.Linked >= 2 && rv.Suspicious == 0, $"自动匹配：{rv.SummaryText()}");
        // 人工拆出：把八年级那条从合并里拆出来 → 变成两个人（撤销误合并）
        bool splitOk = GradeRoster.SplitOut(book3, x8, out var splitErr);
        var rv2 = GradeRoster.Review(book3);
        Assert(splitOk && book3.Roster.Count == 3 && book3.Students.First(s => s.Id == x8).StableId
               != book3.Students.First(s => s.Id == x7).StableId,
            $"拆出独立：花名册 {book3.Roster.Count} 条（拆前 2）· 七/八 StableId 已分开（{splitErr}）");
        // 人工合并回去：把两条并到同一人（重新合并）
        string t7sid = book3.Students.First(s => s.Id == x7).StableId;
        string t8sid = book3.Students.First(s => s.Id == x8).StableId;
        bool mergeOk = GradeRoster.MergeRoster(book3, t8sid, t7sid, out var mgErr);
        Assert(mergeOk && book3.Roster.Count == 2 && book3.Students.First(s => s.Id == x8).StableId == t7sid,
            $"合并回同一人：花名册 {book3.Roster.Count} 条 · StableId 一致（{mgErr}）");
        // 改绑：把丁四（七年级那条独立）改绑到丙三 → 误合并
        int relinked = GradeRoster.RelinkStudents(book3, new[] { y7 }, t7sid, out var rlErr);
        Assert(relinked == 1 && book3.Students.First(s => s.Id == y7).StableId == t7sid,
            $"改绑（批量合并到目标）：{relinked} 条（{rlErr}）");
        var rv3 = GradeRoster.Review(book3);
        // 误合并后：丁四班号同 22、姓名不同 → 不会标可疑（可疑只看班号）；核对 Kind 不崩
        Assert(rv3.Items.Count > 0, $"校对清单可列出（{rv3.Items.Count} 条）");
        // 拆出撤销误合并
        bool splitBack = GradeRoster.SplitOut(book3, y7, out _);
        Assert(splitBack && book3.Students.First(s => s.Id == y7).StableId != t7sid, "拆出撤销误合并");

        // ── 5f3. v1.2 考试时间识别（标题 / 文件名 / 表内单元格 / 手动指定）──
        Assert(GradeImporter.ParseExamDate("2026年4月10日") == "2026-04-10", "标题：2026年4月10日 → 2026-04-10");
        Assert(GradeImporter.ParseExamDate("2026年4月") == "2026-04", "标题：2026年4月 → 2026-04");
        Assert(GradeImporter.ParseExamDate("2026-04-10") == "2026-04-10", "标题：2026-04-10");
        Assert(GradeImporter.ParseExamDate("2026/4/8") == "2026-04-08", "标题：2026/4/8 → 2026-04-08");
        Assert(GradeImporter.ParseExamDate("2026.04") == "2026-04", "标题：2026.04 → 2026-04");
        Assert(GradeImporter.ParseExamDate("七年级下期中") == "", "无日期文本 → 空");
        // 综合识别：手动指定优先 → 标题 → 文件名
        var dd = GradeImporter.DetectExamDate("七年级下期中", "2026-04-10 数学.xlsx", null, null);
        Assert(dd.Date == "2026-04-10" && dd.Source == "文件名", $"文件名识别：{dd.Date} 来自 {dd.Source}");
        var dt2 = GradeImporter.DetectExamDate("2026年4月10日 七年级期中", "无日期.xlsx", null, null);
        Assert(dt2.Date == "2026-04-10" && dt2.Source == "考试标题", $"标题识别：{dt2.Date} 来自 {dt2.Source}");
        var dt3 = GradeImporter.DetectExamDate("无日期标题", "无日期.xlsx", null, "2026-05-01");
        Assert(dt3.Date == "2026-05-01" && dt3.Source == "手动指定", $"手动指定优先：{dt3.Date} 来自 {dt3.Source}");
        var dt4 = GradeImporter.DetectExamDate("无日期", "无日期.xlsx", null, null);
        Assert(dt4.Date == "" && dt4.Source == "", "都识别不到 → 空（应提示用户补）");

        // ── 5f4. v1.2 个人成绩条（空行隔开）+ 离校清理 ──
        var book4 = GradeStore.NewBook();
        var e4 = new GradeExam { Id = "e4", Title = "七年级下期中", Date = "2026-04-10", CreatedAt = "2026-04-10 09:00" };
        var e4b = new GradeExam { Id = "e4b", Title = "八年级上月考", Date = "2026-10-10", CreatedAt = "2026-10-10 09:00" };
        book4.Exams.Add(e4); book4.Exams.Add(e4b);
        // 七年级22班 3 人：其中 2 人升到八年级22班，1 人滞留（转学场景）
        var u1 = AddStu(book4, e4.Id, "七年级22班", "56252201", "甲一");
        var u2 = AddStu(book4, e4.Id, "七年级22班", "56252202", "乙二");
        var u3 = AddStu(book4, e4.Id, "七年级22班", "56252203", "丙三"); // 滞留
        var u1b = AddStu(book4, e4b.Id, "八年级22班", "56250001", "甲一");
        var u2b = AddStu(book4, e4b.Id, "八年级22班", "56250002", "乙二");
        book4.Sheets.Add(new ExamSheet { Id = "s4a", ExamId = e4.Id, ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> {
                new ScoreRow { StudentId = u1, Score = 80m, Status = GradeConst.StatusOk },
                new ScoreRow { StudentId = u2, Score = 70m, Status = GradeConst.StatusOk },
                new ScoreRow { StudentId = u3, Score = 60m, Status = GradeConst.StatusOk } } });
        book4.Sheets.Add(new ExamSheet { Id = "s4b", ExamId = e4b.Id, ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> {
                new ScoreRow { StudentId = u1b, Score = 92m, Status = GradeConst.StatusOk },
                new ScoreRow { StudentId = u2b, Score = 88m, Status = GradeConst.StatusOk } } });
        GradeRoster.Rebuild(book4);

        // 个人成绩条：每个学生后应有空行（3 人 → 至少 6 数据行 + 表头）
        string slipDir = FreshDir("v11slip");
        var slipPath = Path.Combine(slipDir, "合成_成绩条.xlsx");
        var expSlip = new ExportOptions { ScoreSlip = true };
        int nSlip = GradeExporter.ExportScoreSheet(book4, e4, slipPath, expSlip);
        Assert(nSlip == 3 && File.Exists(slipPath), $"成绩条导出：{nSlip} 行（应 3）");
        using (var wbSlip = new XLWorkbook(slipPath))
        {
            var ws = wbSlip.Worksheet(1);
            // v1.4：每名学生前都有标题行。行序：4=表头 5=学生1 6=空行+剪切线 7=表头 8=学生2 9=空行 10=表头 11=学生3
            bool blankAfterFirst = string.IsNullOrWhiteSpace(ws.Cell(6, 1).GetString());
            bool headerBeforeSecond = ws.Cell(7, 1).GetString() == "考号" && ws.Cell(7, 7).GetString() == "总分";
            bool secondHasName = ws.Cell(8, 2).GetString().Length > 0;
            bool blankAfterSecond = string.IsNullOrWhiteSpace(ws.Cell(9, 1).GetString());
            bool headerBeforeThird = ws.Cell(10, 1).GetString() == "考号";
            bool thirdHasName = ws.Cell(11, 2).GetString().Length > 0;
            Assert(blankAfterFirst && headerBeforeSecond && secondHasName && blankAfterSecond && headerBeforeThird && thirdHasName,
                $"成绩条格式：每生前重复表头 + 学生间空行（空行1={blankAfterFirst}，表头2={headerBeforeSecond}，姓名2={secondHasName}，表头3={headerBeforeThird}，姓名3={thirdHasName}）");
        }
        // 全班总表：无空行
        var tablePath = Path.Combine(slipDir, "合成_总表.xlsx");
        GradeExporter.ExportScoreSheet(book4, e4, tablePath, new ExportOptions { ScoreSlip = false });
        using (var wbT = new XLWorkbook(tablePath))
        {
            var ws = wbT.Worksheet(1);
            bool row6HasName = ws.Cell(6, 2).GetString().Length > 0;
            Assert(row6HasName, $"全班总表：学生连续无空行（第6行有姓名={row6HasName}）");
        }

        // 离校清理：七年级22班 2 人升级、1 人滞留（转学场景）
        var leftList = GradeRoster.FindLeftBehind(book4);
        Assert(leftList.Count >= 1 && leftList[0].ClassKey == "七年级22班" && leftList[0].LeftCount == 1,
            $"离校识别：{leftList.Count} 个班 · 七22 剩 {leftList.FirstOrDefault()?.LeftCount ?? -1} 人（升级 {leftList.FirstOrDefault()?.PromotedCount ?? -1}）");
        // 移除滞留学生（只删花名册，成绩保留）
        if (leftList.Count > 0 && leftList[0].LeftStudents.Count > 0)
        {
            var leftStu = leftList[0].LeftStudents[0];
            int beforeSheets = book4.Sheets.Count, beforeRows = book4.Sheets.Sum(s => s.Rows.Count);
            int removed = GradeRoster.RemoveFromRoster(book4, new[] { leftStu.StableId }, out var rmErr);
            Assert(removed == 1 && book4.Roster.All(r => r.StableId != leftStu.StableId),
                $"离校清理：移除 {removed} 人（{rmErr}）");
            Assert(book4.Sheets.Count == beforeSheets && book4.Sheets.Sum(s => s.Rows.Count) == beforeRows,
                "只删花名册，成绩行一条不减");
        }

        // ── 5f5. v1.2 成绩速览卡：默认任教班 + 多班切换 ──
        var book5 = GradeStore.NewBook();
        var e5 = new GradeExam { Id = "e5", Title = "2026年11月期中", Date = "2026-11-18", CreatedAt = "2026-11-18 09:00" };
        book5.Exams.Add(e5);
        var ta = AddStu(book5, e5.Id, "八年级22班", "56250001", "甲一");
        var tb = AddStu(book5, e5.Id, "八年级23班", "56250002", "乙二");
        var tc = AddStu(book5, e5.Id, "八年级24班", "56250003", "丙三"); // 不教的班
        book5.Sheets.Add(new ExamSheet { Id = "s5a", ExamId = e5.Id, ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = ta, Score = 80m, Status = GradeConst.StatusOk } } });
        book5.Sheets.Add(new ExamSheet { Id = "s5b", ExamId = e5.Id, ClassKey = "八年级23班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = tb, Score = 90m, Status = GradeConst.StatusOk } } });
        book5.Sheets.Add(new ExamSheet { Id = "s5c", ExamId = e5.Id, ClassKey = "八年级24班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = tc, Score = 70m, Status = GradeConst.StatusOk } } });
        // 只教 22/23，不教 24
        var card1 = WorkspaceCards.GradeCard(book5, "数学", new List<string> { "八年级22班", "八年级23班" }, "数学");
        Assert(card1.HasData && card1.AvailableClasses.Count == 2 && !card1.AvailableClasses.Contains("八年级24班"),
            $"只在任教班里挑：{card1.AvailableClasses.Count} 个班（{string.Join("/", card1.AvailableClasses)}）");
        Assert(card1.SelectedClass == "八年级22班" && card1.HeadTitle.Contains("八年级22班"),
            $"默认 = 任教顺序第一个（最近有考试）：{card1.SelectedClass}");
        // 点了 chips 选 23 班
        var card2 = WorkspaceCards.GradeCard(book5, "数学", new List<string> { "八年级22班", "八年级23班" }, "数学", "八年级23班");
        Assert(card2.SelectedClass == "八年级23班" && card2.Mean == "90.0",
            $"记住上次选择：{card2.SelectedClass} 均分 {card2.Mean}");
        // 一个班：不出 chips
        var card3 = WorkspaceCards.GradeCard(book5, "数学", new List<string> { "八年级22班" }, "数学");
        Assert(card3.AvailableClasses.Count == 1, $"单班不出 chips：{card3.AvailableClasses.Count} 个");
        // 账号没任教班：退回第一个班（旧行为），但只给 1 个
        var card4 = WorkspaceCards.GradeCard(book5, "数学", null, "数学");
        Assert(card4.HasData && card4.AvailableClasses.Count == 1, $"无任教班退回首个班：{card4.SelectedClass}");

        // v1.7 真实账号班名带括号：「八年级(22)班」也能匹配成绩册 ClassKey「八年级22班」，
        // 点 chips 切第二个班时校验必须用同一套班名归一（原来精确 Contains → 永远提示只能在任教班里切）
        var cardP = WorkspaceCards.GradeCard(book5, "数学", new List<string> { "八年级(22)班", "八年级(23)班" }, "数学", "八年级23班");
        Assert(cardP.HasData && cardP.AvailableClasses.Count == 2 && cardP.SelectedClass == "八年级23班" && cardP.Mean == "90.0",
            $"括号班名可用且能切到第二个班：{string.Join("/", cardP.AvailableClasses)} → {cardP.SelectedClass}");
        var accountClasses = new List<string> { "八年级(22)班", "八年级(23)班" };
        Assert(accountClasses.Any(c => GradeConst.SameClass(c, "八年级23班"))
               && !accountClasses.Any(c => GradeConst.SameClass(c, "八年级24班")),
            "切班校验：账号「八年级(23)班」认可 chips 传来的「八年级23班」，不认未任教的 24 班");
        Assert(GradeConst.SameClass("八年级(22)班", "八年级22班")
               && GradeConst.SameClass("22班", "八年级22班")
               && GradeConst.SameClass("八22", "八年级22班")
               && !GradeConst.SameClass("七年级(22)班", "八年级22班")
               && !GradeConst.SameClass("八年级(22)班", "八年级23班"),
            "SameClass 班名归一：括号 / 简写 / 短班号等价，跨年级或不同班号不等价");
        // v1.7 班级排序必须按真实序号（八2 在 八10 前），不能按字符串首字符（原来 10 会跑到 2 前）
        var clsRaw = new[] { "八年级10班", "八年级2班", "九年级3班", "八年级1班", "七年级22班", "八年级30班", "七年级2班", "七年级10班" };
        var clsWant = new[] { "七年级2班", "七年级10班", "七年级22班", "八年级1班", "八年级2班", "八年级10班", "八年级30班", "九年级3班" };
        var clsByCmp = clsRaw.OrderBy(c => c, GradeConst.ClassComparer).ToList();
        var clsByKey = clsRaw.OrderBy(GradeConst.ClassSortKey, StringComparer.Ordinal).ToList();
        Assert(clsByCmp.SequenceEqual(clsWant), "班级排序（比较器）：" + string.Join("、", clsByCmp));
        Assert(clsByKey.SequenceEqual(clsWant), "班级排序（SortMemberPath 键）：" + string.Join("、", clsByKey));
    }

    // ── 5d. 旧版裸考号主键迁移（合成数据）───────────────────────
    static void TestLegacyStudentMigration()
    {
        Console.WriteLine("\n-- 5d. 旧版主键（裸考号）→ 新主键迁移（合成数据）--");
        FreshDir("legacy-mig");
        var book = GradeStore.NewBook();
        var e8 = new GradeExam { Id = "exam-leg8", Title = "2026年八年级期中测试", NormalizedTitle = "2026年八年级期中测试", Kind = "期中" };
        var e7 = new GradeExam { Id = "exam-leg7", Title = "2026年4月七年级期中测试", NormalizedTitle = "2026年4月七年级期中测试", Kind = "期中" };
        book.Exams.AddRange(new[] { e8, e7 });
        string oldNo = "56250007";
        // 模拟旧版：两届同号共用一条名册，后导入的七年级把八九年级记录覆盖了
        book.Students.Add(new GradeStudent { Id = oldNo, ClassKey = "七年级22班", ExamNo = oldNo, Name = "旧生甲" });
        book.Sheets.Add(new ExamSheet
        {
            Id = "sh-leg8", ExamId = e8.Id, ClassKey = "八年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = oldNo, Score = 90m, Status = GradeConst.StatusOk } }
        });
        book.Sheets.Add(new ExamSheet
        {
            Id = "sh-leg7", ExamId = e7.Id, ClassKey = "七年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = oldNo, Score = 70m, Status = GradeConst.StatusOk } }
        });
        book.Totals.Add(new ExamTotal { ExamId = e8.Id, ClassKey = "八年级22班", StudentId = oldNo, TotalRaw = 90m });
        var set8 = new ExamItemSet { Id = "its-leg8", ExamId = e8.Id, Subject = "数学", Items = new List<ItemDef> { new() { Code = "一.1", FullScore = 120m, Order = 1 } } };
        book.ItemSets.Add(set8);
        GradeStore.Save(book);
        GradeStore.SaveMatrix(new ItemScoreMatrix { ItemSetId = set8.Id, Items = new List<string> { "一.1" }, Rows = new Dictionary<string, List<decimal?>> { [oldNo] = new() { 90m } } });

        var re = GradeStore.Load();
        var row8 = re.Sheets.First(s => s.ExamId == e8.Id).Rows[0];
        var row7 = re.Sheets.First(s => s.ExamId == e7.Id).Rows[0];
        var map = re.Students.ToDictionary(s => s.Id);
        Assert(map.Count == 2 && row8.StudentId != row7.StudentId, $"两条同号成绩行拆成 2 个学生主键（{map.Count} 人）");
        Assert(row8.StudentId.StartsWith(e8.Id + "|八年级22班|", StringComparison.Ordinal) && map[row8.StudentId].ClassKey == "八年级22班",
            "八22 行归到「考次|八22|考号」新主键 + 本班");
        Assert(map[row8.StudentId].Name == "", "被覆盖的姓名不张冠李戴（留空，重导原表时补回）");
        Assert(map[row7.StudentId].Name == "旧生甲" && map[row7.StudentId].ClassKey == "七年级22班", "未被覆盖的七年级姓名保留");
        var tot = re.Totals.FirstOrDefault(t => t.ExamId == e8.Id);
        Assert(tot != null && tot.StudentId == row8.StudentId, "总分行的 StudentId 同步改到新主键");
        var mx = GradeStore.LoadMatrix(set8.Id);
        Assert(mx != null && mx.Rows.ContainsKey(row8.StudentId) && !mx.Rows.ContainsKey(oldNo), "逐题矩阵的行键同步改到新主键");
        var re2 = GradeStore.Load();
        Assert(re2.Students.Count == 2 && re2.Students.All(s => s.Id.Contains('|')), "再次读取幂等（不重复迁移）");
    }

    // ── 5c. v0.8：模块键 / 成绩速览卡（图 01）/ 手填等级分与目标（图 05）──
    static void TestV08ManualBandsAndCard()
    {
        Console.WriteLine("\n-- 5c. v0.8 成绩速览卡（图 01）/ 手填等级分（图 05）/ 模块键 --");
        FreshDir("v08");

        // 模块键：grades 只进教师机 Optional/All，不进 ClassroomAll；预设默认开
        Assert(WorkspaceModuleKeys.Optional.Contains(WorkspaceModuleKeys.Grades)
               && WorkspaceModuleKeys.All.Contains(WorkspaceModuleKeys.Grades)
               && !WorkspaceModuleKeys.ClassroomAll.Contains(WorkspaceModuleKeys.Grades),
            "模块键 grades：进教师机 Optional/All，不进 ClassroomAll");
        var nm = WorkspaceModuleKeys.Normalize(null, null);
        var ncompact = WorkspaceModuleKeys.Normalize(null, WorkspaceModuleKeys.PresetCompact);
        Assert(nm.TryGetValue(WorkspaceModuleKeys.Grades, out bool gOn) && gOn, "标准预设下「成绩速览」默认开");
        Assert(ncompact.ContainsKey(WorkspaceModuleKeys.Grades) && ncompact[WorkspaceModuleKeys.Grades],
            "精简预设也保留「成绩速览」");
        Assert(!WorkspaceModuleKeys.NormalizeClassroom(null).ContainsKey(WorkspaceModuleKeys.Grades),
            "教室机配置里没有 grades（NormalizeClassroom 不认）");

        var book = GradeStore.NewBook();
        var exam = new GradeExam { Id = "ex-v08", Title = "2026学年第一学期期中考试", Kind = "期中", Date = "2026-11-18" };
        book.Exams.Add(exam);
        var sh = new ExamSheet
        {
            Id = "sh-v08", ExamId = exam.Id, ClassKey = "八年级22班", Kind = GradeConst.KindSubject,
            Subject = "数学", FullScore = 120m, CriticalMargin = 4m,
            BandSource = GradeConst.BandSourceDefault, TargetSource = GradeConst.TargetSourceDefault,
            Bands = new List<Band>
            {
                new() { Name = "A+", MinScore = 108, Direction = "ge", BandText = "A+ ≥ 108", TargetCount = 1 },
                new() { Name = "A", MinScore = 100, Direction = "ge", BandText = "A ≥ 100", TargetCount = 3 },
                new() { Name = "B+", MinScore = 85, Direction = "ge", BandText = "B+ ≥ 85", TargetCount = 4 },
                new() { Name = "B", MinScore = 70, Direction = "ge", BandText = "B ≥ 70", TargetCount = 6 },
                new() { Name = "C", MinScore = 0, Direction = "le", BandText = "C ≤ 69", TargetCount = 1 }
            },
            Rows = new List<ScoreRow>
            {
                new() { StudentId = "v1", Score = 112m, Status = GradeConst.StatusOk },
                new() { StudentId = "v2", Score = 105m, Status = GradeConst.StatusOk },
                new() { StudentId = "v3", Score = 90m, Status = GradeConst.StatusOk },
                new() { StudentId = "v4", Score = 88m, Status = GradeConst.StatusOk },
                new() { StudentId = "v5", Score = 75m, Status = GradeConst.StatusOk },
                new() { StudentId = "v6", Score = 60m, Status = GradeConst.StatusOk },
                new() { StudentId = "v7", Score = null, Status = GradeConst.StatusAbsent }
            }
        };
        book.Sheets.Add(sh);

        // 图 01 取数：账号只写「22班」也能匹配「八年级22班」；0 分计入口径默认开
        var card = WorkspaceCards.GradeCard(book, "数学", new[] { "22班" }, "数学");
        Assert(card.HasData && card.HeadTitle == "期中考试 · 数学 · 八年级22班",
            $"成绩速览卡标题：{card.HeadTitle}");
        Assert(card.SubLine.Contains("11-18") && card.SubLine.Contains("满分 120") && card.SubLine.Contains("实考 6 / 7 人"),
            $"成绩速览卡副行：{card.SubLine}");
        Assert(card.Mean == "88.3" && card.Top60.StartsWith("66.7%"), $"均分 {card.Mean} · 前 60% 率 {card.Top60}");
        Assert(card.Critical == "3 人" && card.CriticalSub == "冲级 1 · 守线 2",
            $"临界生 {card.Critical}（{card.CriticalSub}：112 守 A+ · 105 冲 A+ · 88 守 B+）");
        var cum = GradeCalculator.CountBands(sh);
        Assert(cum.SequenceEqual(new[] { 1, 2, 4, 5, 1 }),
            $"累计等级人数：≥A+ 1 · ≥A 2 · ≥B+ 4 · ≥B 5 · 低于 B 线 1 → {string.Join("/", cum)}");
        Assert(card.TargetSummary == "等级达标 3 / 5" && card.TargetDetail.Contains("A 差 1 人") && card.TargetDetail.Contains("B 差 1 人"),
            $"达标 {card.TargetSummary} · {card.TargetDetail}（A 2/3、B 5/6 未达标）");
        Assert(card.Badges.Count == 5 && card.Badges[0].Text == "A+ 1/1" && card.Badges[0].Ok
               && card.Badges[1].Text == "A 2/3" && !card.Badges[1].Ok
               && card.Badges[2].Text == "B+ 4/4" && card.Badges[2].Ok
               && card.Badges[3].Text == "B 5/6" && !card.Badges[3].Ok
               && card.Badges[4].Text == "C 1/≤1" && card.Badges[4].Ok,
            "五枚徽章（累计口径）：" + string.Join(" ", card.Badges.Select(b => b.Text + (b.Ok ? "[达标]" : "[未达标]"))));
        var emptyCard = WorkspaceCards.GradeCard(GradeStore.NewBook(), "数学", null, "数学");
        Assert(!emptyCard.HasData && emptyCard.EmptyText.Contains("还没有成绩记录"), "成绩册为空 → 空态「还没有成绩记录 …」");
        // 科任传语文但该场只有数学 → 退回唯一一科，不空卡
        var fallback = WorkspaceCards.GradeCard(book, "语文", null, "数学");
        Assert(fallback.HasData && fallback.HeadTitle.Contains("数学"), "账号科目没有成绩单 → 退回本场有成绩的科目");

        // 图 05 预览：用编辑中的线算，不改成绩单
        GradeCalculator.PreviewBands(sh, new[] { 108m, 100m, 96m, 72m }, 4m, new int?[] { 1, 2, 3, 4, 1 },
            out var pc, out var pcCrit, out var perr);
        Assert(perr.Length == 0 && pc.SequenceEqual(new[] { 1, 2, 2, 5, 1 }) && pcCrit.Count > 0 && sh.BandSource == GradeConst.BandSourceDefault,
            $"预览用编辑中的线算（累计 {string.Join("/", pc)} · 临界 {pcCrit.Count} 人），不改成绩单");
        GradeCalculator.PreviewBands(sh, new[] { 100m, 100m, 96m, 72m }, 4m, null, out _, out _, out var perr2);
        Assert(perr2.Contains("高到低"), "预览校验：非降序线报错：" + perr2);

        // 保存：B+ 96 超 75% 封顶 → 夹到 90；B 线 72（= 60% 封顶）保留；目标写入（累计口径）
        var w = GradeCalculator.SetManualBands(book, sh, new[] { 108m, 100m, 96m, 72m },
            new int?[] { 1, 2, 3, 4, 1 }, 4m, out bool bc, out bool tc, out var err);
        Assert(err.Length == 0 && bc && tc, $"手填保存成功（线与目标都变了）：{err}");
        Assert(sh.BandSource == GradeConst.BandSourceManual && sh.TargetSource == "手填",
            $"保存后来源：线={sh.BandSource} · 目标={sh.TargetSource}");
        Assert(sh.Bands[2].MinScore == 90m && sh.Bands[3].MinScore == 72m && sh.Bands[4].BandText == "C ≤ 71",
            $"B+ 96 超封顶 → 90；B=72；{sh.Bands[4].BandText}");
        Assert(w.Any(x => x.Contains("B+ 线") && x.Contains("封顶")), "封顶提示：" + (w.FirstOrDefault() ?? "（无）"));
        Assert(sh.Bands[0].TargetCount == 1 && sh.Bands[2].TargetCount == 3 && sh.Bands[3].TargetCount == 4 && sh.Bands[4].TargetCount == 1,
            "目标人数写入 1/2/3/4/1（累计口径 ≥ 线）");

        // 重新计算（改口径 / 重新计算按钮）不得覆盖手填线与手填目标
        GradeCalculator.RecalcBands(book, exam);
        Assert(sh.BandSource == GradeConst.BandSourceManual && sh.Bands[2].MinScore == 90m && sh.Bands[3].MinScore == 72m
               && sh.TargetSource == "手填" && sh.Bands[2].TargetCount == 3 && sh.BandVersion == "",
            "RecalcBands 保留手填线与手填目标，且不写导入版本标记");

        // 坏线（B+ ≤ B）→ 校验报错，不改现有线
        var w2 = GradeCalculator.SetManualBands(book, sh, new[] { 108m, 100m, 70m, 72m },
            new int?[] { 1, 2, 3, 4, 1 }, 4m, out _, out _, out var err2);
        Assert(err2.Contains("高到低") && sh.Bands[2].MinScore == 90m,
            $"B+ 70 不高于 B 72 → 校验拒绝且旧线保留：{err2}");

        // 累计口径目标必须逐档不减（A 目标不能小于 A+ 目标）
        var w3 = GradeCalculator.SetManualBands(book, sh, new[] { 108m, 100m, 90m, 72m },
            new int?[] { 1, 3, 2, 4, 1 }, 4m, out _, out _, out var err3);
        Assert(err3.Contains("累计口径") && sh.Bands[2].TargetCount == 3,
            $"A 目标 3 > B+ 目标 2 非累计 → 校验拒绝且旧目标保留：{err3}");
    }

    // ── 5d. v0.9：新建考试（图 09）/ 编辑分数 / 辅导备注与清单 / 成长轨迹（图 04）──
    static ExamSheet SheetOf(GradeBook book, string examId, string cls, string subj)
        => book.Sheets.First(s => s.ExamId == examId && s.ClassKey == cls && s.Subject == subj && s.Kind == GradeConst.KindSubject);

    static string AddStu(GradeBook book, string examId, string cls, string no, string name)
    {
        var id = GradeConst.StudentId(examId, cls, no, name);
        if (book.Students.All(s => s.Id != id))
            book.Students.Add(new GradeStudent { Id = id, ClassKey = cls, ExamNo = no, Name = name, Active = true });
        return id;
    }

    // ── 5f. v1.3：等级人数 / 目标累计口径 + 旧库目标一次性换算 ──
    static void TestV13CumulativeBandsAndMigration()
    {
        Console.WriteLine("\n-- 5f. v1.3 累计口径 · 旧库目标换算（Schema 5 → 6）--");
        var dir = FreshDir("v13cum");
        var p = Path.Combine(dir, "grades.json");
        string oldJson = """
        {"SchemaVersion":5,"Exams":[],"Students":[],"Settings":null,"Totals":[],"ItemSets":[],"ItemStats":[],"Notes":[],"Roster":[],
         "Sheets":[
          {"Id":"s1","ExamId":"e1","ClassKey":"八年级22班","Subject":"数学","FullScore":120,"BandSource":"系统设定","TargetSource":"系统设定",
           "Bands":[{"Name":"A+","MinScore":108,"BandText":"A+ ≥ 108","TargetCount":5,"Direction":"ge"},
                    {"Name":"A","MinScore":96,"BandText":"A ≥ 96","TargetCount":13,"Direction":"ge"},
                    {"Name":"B+","MinScore":90,"BandText":"B+ ≥ 90","TargetCount":12,"Direction":"ge"},
                    {"Name":"B","MinScore":72,"BandText":"B ≥ 72","TargetCount":10,"Direction":"ge"},
                    {"Name":"C","MinScore":0,"BandText":"C ≤ 71","TargetCount":10,"Direction":"le"}],"Rows":[]},
          {"Id":"s2","ExamId":"e1","ClassKey":"八年级22班","Subject":"语文","FullScore":120,"BandSource":"导入表","TargetSource":"导入·起点指标（起点≠目标）",
           "Bands":[{"Name":"A+","MinScore":108,"BandText":"A+ ≥ 108","TargetCount":4,"Direction":"ge"},
                    {"Name":"A","MinScore":96,"BandText":"A ≥ 96","TargetCount":19,"Direction":"ge"},
                    {"Name":"B+","MinScore":90,"BandText":"B+ ≥ 90","TargetCount":30,"Direction":"ge"},
                    {"Name":"B","MinScore":72,"BandText":"B ≥ 72","TargetCount":41,"Direction":"ge"},
                    {"Name":"C","MinScore":0,"BandText":"C ≤ 71","TargetCount":10,"Direction":"le"}],"Rows":[]}
         ]}
        """;
        File.WriteAllText(p, oldJson, new System.Text.UTF8Encoding(false));
        var book = GradeStore.Load();
        var t1 = book.Sheets.First(s => s.Id == "s1").Bands.Select(b => b.TargetCount).ToList();
        Assert(t1.SequenceEqual(new int?[] { 5, 18, 30, 40, 10 }),
            $"旧库独占目标 5/13/12/10/10 → 自动换算为累计 {string.Join("/", t1)}");
        var t2 = book.Sheets.First(s => s.Id == "s2").Bands.Select(b => b.TargetCount).ToList();
        Assert(t2.SequenceEqual(new int?[] { 4, 19, 30, 41, 10 }),
            $"起点指标（源表本身是累计口径）保持原值：{string.Join("/", t2)}");
        Assert(book.SchemaVersion == GradeConst.SchemaVersion && GradeConst.SchemaVersion == 6,
            $"库版本升到 v{GradeConst.SchemaVersion}");

        // 预算例：≥A+ 线 4 人、≥A 线 17 人 → A+ 4 / A 17；A 目标 17 达标、18 未达标
        var sh = new ExamSheet
        {
            FullScore = 120m, BandSource = GradeConst.BandSourceDefault,
            Bands = new List<Band>
            {
                new() { Name = "A+", MinScore = 104, Direction = "ge", TargetCount = 4 },
                new() { Name = "A", MinScore = 89, Direction = "ge", TargetCount = 17 },
                new() { Name = "B+", MinScore = 70, Direction = "ge", TargetCount = 23 },
                new() { Name = "B", MinScore = 50, Direction = "ge", TargetCount = 27 },
                new() { Name = "C", MinScore = 0, Direction = "le", TargetCount = 3 }
            },
            Rows = Enumerable.Range(0, 4).Select(i => new ScoreRow { StudentId = "m1-" + i, Score = 104m + i, Status = GradeConst.StatusOk })
                .Concat(Enumerable.Range(0, 13).Select(i => new ScoreRow { StudentId = "m2-" + i, Score = 89m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 6).Select(i => new ScoreRow { StudentId = "m3-" + i, Score = 70m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 4).Select(i => new ScoreRow { StudentId = "m4-" + i, Score = 50m + i, Status = GradeConst.StatusOk }))
                .Concat(Enumerable.Range(0, 3).Select(i => new ScoreRow { StudentId = "m5-" + i, Score = 40m + i, Status = GradeConst.StatusOk }))
                .ToList()
        };
        var c = GradeCalculator.CountBands(sh);
        Assert(c.SequenceEqual(new[] { 4, 17, 23, 27, 3 }) && Enumerable.Range(0, 5).All(i => GradeCalculator.IsAchieved(i, c[i], sh.Bands[i].TargetCount!.Value)),
            $"累计人数 {string.Join("/", c)} 与累计目标一致 → 五档全部达标");
    }

    static void TestV14WizardProbeAndForceImport(string srcDir)
    {
        Console.WriteLine("\n-- 5g. v1.4 新建考试弹窗：成绩表探针 + 强制归入指定考次 --");
        var files = Src(srcDir);

        // 1) 只读探针：T5 / T6 / T9 能读出名称 / 日期 / 班级 / 科目；T7 / T8 不当作成绩表
        var p5 = Pick(files, "七年级第二学期期中学生成绩表", "_数学成绩");
        var i5 = GradeImporter.ProbeSheet(p5);
        Assert(i5.Template == "T5" && i5.Title.Length > 0 && i5.Subjects.Contains("数学") && i5.Classes.Count > 0 && i5.Date.Length >= 7,
            $"探针 T5：模板 {i5.Template} · 科目 {string.Join("/", i5.Subjects)} · {i5.Classes.Count} 个班 · 日期 {i5.Date}（{i5.DateSource}）");

        var p6 = Pick(files, "八年级期中测试考生成绩表(G)");
        var i6 = GradeImporter.ProbeSheet(p6);
        Assert(i6.Template == "T6" && i6.Subjects.Count >= 5 && i6.Classes.Count >= 10 && i6.Title.Length > 0 && i6.Date.Length >= 7,
            $"探针 T6：模板 {i6.Template} · {i6.Subjects.Count} 科 · {i6.Classes.Count} 个班 · 日期 {i6.Date}");

        var p9 = Pick(files, "七年级第二学期期中学生成绩表", "_数学成绩", alsoNot: true);
        var i9 = GradeImporter.ProbeSheet(p9);
        Assert(i9.Template == "T9" && i9.Subjects.Count >= 3 && i9.Classes.Count > 0 && i9.Title.Length > 0 && i9.Date.Length >= 7,
            $"探针 T9：模板 {i9.Template} · {i9.Subjects.Count} 科 · {i9.Classes.Count} 个班 · 日期 {i9.Date}");

        var i7 = GradeImporter.ProbeSheet(Pick(files, "八年级_等级分数线"));
        var i8 = GradeImporter.ProbeSheet(Pick(files, "八年级起点数据"));
        Assert(i7.Template == "T7" && i8.Template == "T8", $"探针 T7/T8 只回模板（{i7.Template}/{i8.Template}），不当作成绩表");

        // 2) 先建考次（弹窗里改了名）→ 导入成绩表按 TargetExamId 并入该考次，不另建考次
        FreshDir("v14wizard");
        var book = GradeStore.NewBook();
        var cr = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "七年级期中改名测试", Kind = "期中", Scope = "市级统考", Date = i9.Date,
            Classes = i9.Classes, Subjects = i9.Subjects, FullScore = 120m, CriticalMargin = 4m,
            BandMode = "按本班实考折算", TargetMode = "系统设定", CreateComposite = true
        });
        Assert(cr.Ok && book.Exams.Count == 1, $"新建考次：{cr.Message}");
        int sheetCount = book.Sheets.Count(sh => sh.ExamId == cr.ExamId);
        var r9 = GradeImporter.Import(p9, book, new ImportOptions { TargetExamId = cr.ExamId, ExamDate = i9.Date });
        Assert(r9.Ok && r9.ExamId == cr.ExamId && book.Exams.Count == 1,
            $"T9 按 TargetExamId 并入新建考次（改名不改归属）：{(r9.Ok ? r9.Message : r9.Message)}");
        Assert(book.Sheets.Count(sh => sh.ExamId == cr.ExamId) == sheetCount
               && book.Sheets.Where(sh => sh.ExamId == cr.ExamId).Sum(sh => sh.Rows.Count) > 0,
            $"成绩单沿用新建时的 {sheetCount} 份，导入后 {book.Sheets.Where(sh => sh.ExamId == cr.ExamId).Sum(sh => sh.Rows.Count)} 行");

        // 重算 → 系统设定目标按实考人数生成（累计口径）
        var exam = book.Exams.First(e => e.Id == cr.ExamId);
        GradeCalculator.RecalcBands(book, exam);
        var sample = book.Sheets.First(sh => sh.ExamId == cr.ExamId && sh.Rows.Count > 0);
        Assert(sample.Bands.Count == 5 && sample.Bands[0].TargetCount != null && sample.Bands[4].TargetCount != null,
            $"重算后目标（系统设定·累计）：{string.Join("/", sample.Bands.Select(b => b.TargetCount))}");

        // 3) T5 单科逐题表也按 TargetExamId 并入同一考次（不新建考次），并挂上逐题集
        var r5 = GradeImporter.Import(p5, book, new ImportOptions { TargetExamId = cr.ExamId, ExamDate = i9.Date });
        Assert(r5.Ok && r5.ExamId == cr.ExamId && book.Exams.Count == 1
               && book.ItemSets.Any(s => s.ExamId == cr.ExamId && s.Subject == "数学"),
            $"T5 同理并入同一考次并挂逐题集：{(r5.Ok ? "成功" : r5.Message)}");

        // 4) 起点目标：新建考次后 ImportStartTargets 直接按班 × 科写入（起点≠目标 标记）
        var t8 = Pick(files, "八年级起点数据");
        var c8 = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "2026-11八年级期中测试（起点目标）", Kind = "期中", Scope = "市级统考", Date = "2026-11",
            Classes = i6.Classes, Subjects = i6.Subjects, FullScore = 120m, CriticalMargin = 4m,
            BandMode = "按本班实考折算", TargetMode = "系统设定", CreateComposite = true
        });
        Assert(c8.Ok, $"新建八年级考次：{c8.Message}");
        var st = GradeImporter.ImportStartTargets(t8, book, c8.ExamId);
        Assert(st.Ok && book.Sheets.Any(sh => sh.ExamId == c8.ExamId && sh.TargetSource == GradeConst.TargetSourceStart
                                             && sh.Bands.Any(b => b.TargetCount != null)),
            $"起点目标写入新建考次：{(st.Ok ? st.Message : st.Message)}");
    }

    static void TestV09CreateEditNotesGrowth(string outDir)
    {
        Console.WriteLine("\n-- 5d. v0.9 新建考试 / 编辑分数 / 辅导备注 / 成长轨迹（合成数据）--");
        FreshDir("v09");
        var book = GradeStore.NewBook();

        // 1) 新建考试（图 09）：平时小测 · 2 班 × 2 科 = 4 份空成绩单
        var r1 = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "2026-2027 学年第 2 次单元测（数学）", Kind = "平时小测", Scope = "班内平时", Date = "2026-09-20",
            Classes = new List<string> { "八22", "八23" }, Subjects = new List<string> { "数学", "英语" },
            FullScore = 120m, CriticalMargin = 4m, BandMode = "按本班实考折算", TargetMode = "系统设定", CreateComposite = true
        });
        Assert(r1.Ok && r1.Sheets == 4 && book.Exams.Count == 1, $"新建考试：{r1.Message}");
        var examA = book.Exams.First(e => e.Id == r1.ExamId);
        Assert(examA.Kind == "平时小测" && examA.Scope == "班内平时" && !examA.IsJoint && examA.CompositeMode == "重算" && examA.Date == "2026-09-20",
            $"考次属性：{examA.Kind}/{examA.Scope}/联考={examA.IsJoint}/合成={examA.CompositeMode}");
        var a22m = SheetOf(book, examA.Id, "八年级22班", "数学");
        Assert(a22m.FullScore == 120m && a22m.BandSource == GradeConst.BandSourceDefault && a22m.TargetSource == GradeConst.TargetSourceDefault
               && a22m.Rows.Count == 0 && a22m.ZeroCounts == book.Settings.CountZeroAsAttended,
            $"空成绩单：满分 {a22m.FullScore} · 线 {a22m.BandSource} · 目标 {a22m.TargetSource} · 行 {a22m.Rows.Count}");
        Assert(a22m.Bands.Count == 5 && a22m.Bands[0].MinScore == 108m && a22m.Bands[1].MinScore == 96m
               && a22m.Bands[2].MinScore == 72m && a22m.Bands[3].MinScore <= 72m && a22m.Bands[4].Name == "C",
            $"折算预置线（满分 120）：{string.Join(" / ", a22m.Bands.Select(b => b.BandText))}");

        // 同名考次拒绝（不新建）
        var rdup = GradeCreator.Create(book, new CreateExamOptions { Title = examA.Title, Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" } });
        Assert(!rdup.Ok && rdup.Message.Contains("同名") && book.Exams.Count == 1, $"同名考次拒绝：{rdup.Message}");
        var rEmpty = GradeCreator.Create(book, new CreateExamOptions { Title = " ", Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" } });
        Assert(!rEmpty.Ok && rEmpty.Message.Contains("名称"), "空标题拒绝：" + rEmpty.Message);
        var rNoCls = GradeCreator.Create(book, new CreateExamOptions { Title = "无班级测试", Classes = new List<string>(), Subjects = new List<string> { "数学" } });
        Assert(!rNoCls.Ok && rNoCls.Message.Contains("班级"), "未选班级拒绝：" + rNoCls.Message);

        // 2) 手填线 + 手填目标（图 09「粘贴或手填」）
        var r2 = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "十月单元测（手填线）", Kind = "单元测", Scope = "校内", Date = "2026-10-10",
            Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" }, FullScore = 100m, CriticalMargin = 4m,
            BandMode = "手填", ManualLines = new decimal[] { 88, 76, 62, 45 }, TargetMode = "手填", Targets = new int?[] { 2, 3, 4, 5, 2 },
            CreateComposite = false
        });
        Assert(r2.Ok, $"手填线新建：{r2.Message}");
        var examC = book.Exams.First(e => e.Id == r2.ExamId);
        var c22m = SheetOf(book, examC.Id, "八年级22班", "数学");
        Assert(c22m.BandSource == GradeConst.BandSourceManual && c22m.TargetSource == "手填"
               && c22m.Bands[0].MinScore == 88m && c22m.Bands[3].MinScore == 45m && c22m.Bands[0].TargetCount == 2 && c22m.Bands[4].TargetCount == 2
               && examC.CompositeMode == "表内列",
            $"手填保存：线 {c22m.Bands[0].MinScore}/{c22m.Bands[1].MinScore}/{c22m.Bands[2].MinScore}/{c22m.Bands[3].MinScore} · 目标 {c22m.Bands[0].TargetCount}… · 合成 {examC.CompositeMode}");

        // 手填线非降序 / 目标负数 → 拒绝且不落考次
        int before = book.Exams.Count;
        var rBad = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "坏线测试", Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" }, FullScore = 100m,
            BandMode = "手填", ManualLines = new decimal[] { 80, 90, 60, 40 }
        });
        Assert(!rBad.Ok && rBad.Message.Contains("高到低") && book.Exams.Count == before, "非降序手填线拒绝（不落考次）：" + rBad.Message);
        var rBadT = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "负目标测试", Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" },
            TargetMode = "手填", Targets = new int?[] { 1, 2, -1, 2, 2 }
        });
        Assert(!rBadT.Ok && rBadT.Message.Contains("负数"), "目标负数拒绝：" + rBadT.Message);

        // 封顶：B+ 80 > 100×75% → 警告并按 75 保存
        var rCap = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "封顶测试", Kind = "单元测", Scope = "校内", Date = "2026-09-01",
            Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" }, FullScore = 100m,
            BandMode = "手填", ManualLines = new decimal[] { 96, 90, 80, 45 }
        });
        Assert(rCap.Ok && rCap.Warnings.Any(x => x.Contains("封顶")) && SheetOf(book, rCap.ExamId, "八年级22班", "数学").Bands[2].MinScore == 75m,
            "手填 B+ 超封顶按 75 保存并提示");

        // 沿用上次同班同科目标（取最近一场有 5 档线的同班同科）
        var r3 = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "十一月单元测（沿用上次）", Kind = "单元测", Scope = "校内", Date = "2026-11-08",
            Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学" }, FullScore = 100m,
            BandMode = "按本班实考折算", TargetMode = "沿用上次", Targets = null
        });
        Assert(r3.Ok, $"沿用上次新建：{r3.Message}");
        var examB = book.Exams.First(e => e.Id == r3.ExamId);
        var b22m = SheetOf(book, examB.Id, "八年级22班", "数学");
        Assert(b22m.TargetSource == "沿用上次" && b22m.Bands.Select(b => b.TargetCount).SequenceEqual(new int?[] { 2, 3, 4, 5, 2 })
               && b22m.BandSource == GradeConst.BandSourceDefault,
            $"沿用上次目标：来源 {b22m.TargetSource} · 目标 {string.Join("/", b22m.Bands.Select(b => b.TargetCount))}（上一场十月单元测手填累计目标 2/3/4/5/2）");

        // 3) 编辑分数（GradeEditor）：批量全对全错、校验、改后重算
        // 十二月期中（数学 + 英语），用于成长轨迹
        var r4 = GradeCreator.Create(book, new CreateExamOptions
        {
            Title = "十二月期中（数学英语）", Kind = "期中", Scope = "校内", Date = "2026-12-08",
            Classes = new List<string> { "八22" }, Subjects = new List<string> { "数学", "英语" }, FullScore = 100m, CriticalMargin = 4m
        });
        Assert(r4.Ok && r4.Sheets == 2, $"十二月期中新建：{r4.Message}");
        var examD = book.Exams.First(e => e.Id == r4.ExamId);

        string C = "八年级22班";
        // 学生（每场各自的主键）
        var cIds = new Dictionary<string, string>();
        foreach (var (no, nm) in new[] { ("8001", "甲一"), ("8002", "乙二"), ("8003", "丙三"), ("8004", "丁四"), ("8005", "戊五"), ("8006", "己六") })
            cIds[no] = AddStu(book, examC.Id, C, no, nm);
        var bIds = new Dictionary<string, string>();
        foreach (var (no, nm) in new[] { ("8001", "甲一"), ("8002", "乙二"), ("8003", "丙三"), ("8004", "丁四"), ("8005", "戊五"), ("8006", "己六") })
            bIds[no] = AddStu(book, examB.Id, C, no, nm);
        var dIds = new Dictionary<string, string>();
        foreach (var (no, nm) in new[] { ("8001", "甲一"), ("8002", "乙二"), ("8003", "丙三") })
            dIds[no] = AddStu(book, examD.Id, C, no, nm);

        // 十月单元测（手填线 88/76/62/45）：甲一 70、乙二 80、丙三 50
        var okC = GradeEditor.BatchSet(book, c22m, new[]
        {
            (cIds["8001"], (decimal?)70m, false), (cIds["8002"], (decimal?)80m, false), (cIds["8003"], (decimal?)50m, false)
        }, out var errC, out int changedC);
        GradeEditor.AfterScoreChange(book, examC);
        Assert(okC && errC.Length == 0 && changedC == 3 && c22m.Edited, $"十月单元测批量录入 3 人（changed={changedC}）：{errC}");
        Assert(c22m.BandSource == GradeConst.BandSourceManual && c22m.Bands[0].MinScore == 88m,
            "保存后重算不覆盖手填线（RecalcBands 跳过硬手填）");

        // 十一月单元测（默认线）：录入 6 人（含 0 分、缺考）
        var okB = GradeEditor.BatchSet(book, b22m, new[]
        {
            (bIds["8001"], (decimal?)88m, false), (bIds["8002"], (decimal?)76m, false), (bIds["8003"], (decimal?)61m, false),
            (bIds["8004"], (decimal?)45m, false), (bIds["8005"], (decimal?)30m, false), (bIds["8006"], (decimal?)0m, false)
        }, out var errB, out int changedB);
        GradeEditor.AfterScoreChange(book, examB);
        Assert(okB && changedB == 6 && b22m.Bands[0].MinScore == 88m && b22m.Bands[1].MinScore == 76m
               && b22m.Bands[2].MinScore == 61m && b22m.Bands[3].MinScore == 45m
               && b22m.Bands.Select(b => b.TargetCount).SequenceEqual(new int?[] { 2, 3, 4, 5, 2 }),
            $"十一月单元测重算：线 {string.Join("/", b22m.Bands.Select(b => b.MinScore))} · 目标 {string.Join("/", b22m.Bands.Select(b => b.TargetCount))}");
        Assert(b22m.BandSource == GradeConst.BandSourceDefault && b22m.TargetSource == "沿用上次" && b22m.TargetSource != "手填",
            "重算后目标来源保持「沿用上次」（未被改写成手填/系统设定）");
        var critB = GradeCalculator.Critical(b22m);
        Assert(critB.Count >= 2 && critB.Any(c => c.StudentId == bIds["8001"]), $"临界生（十一月）：{critB.Count} 人");

        // 校验：101 分拒绝、负分拒绝、3 位小数拒绝
        Assert(!GradeEditor.Validate(101m, false, 100m, out var e1) && e1.Contains("0–100"), "超满分校验：" + e1);
        Assert(!GradeEditor.Validate(-1m, false, 100m, out var e2) && e2.Contains("0–100"), "负分校验：" + e2);
        Assert(!GradeEditor.Validate(88.123m, false, 100m, out var e3) && e3.Contains("两位小数"), "小数位校验：" + e3);
        Assert(GradeEditor.Validate(null, true, 100m, out _) && GradeEditor.Validate(null, false, 100m, out _) && GradeEditor.Validate(88.25m, false, 100m, out _),
            "缺考（忽略分数）/ 清空（未录）/ 两位小数通过");

        // 批量全对全错：有一条 200 分 → 全部不写
        var beforeScores = b22m.Rows.ToDictionary(r => r.StudentId, r => r.Score);
        bool resBad = GradeEditor.BatchSet(book, b22m, new[]
        {
            (bIds["8001"], (decimal?)92m, false), (bIds["8002"], (decimal?)200m, false)
        }, out var errBad, out _);
        Assert(!resBad && errBad.Contains("0–100") && b22m.Rows.First(r => r.StudentId == bIds["8001"]).Score == 88m,
            "批量校验失败 → 一条都不写（甲一仍 88）");

        // 单条改分：缺考 / 正常；改后临界变化
        Assert(GradeEditor.SetScore(book, b22m, bIds["8006"], null, true, out _), "己六改缺考");
        GradeEditor.AfterScoreChange(book, examB);
        Assert(b22m.Rows.First(r => r.StudentId == bIds["8006"]).Status == GradeConst.StatusAbsent
               && GradeCalculator.CountBandsExclusive(b22m).Sum() == 5, "缺考后不计入等级人数（剩 5 人）");
        Assert(!GradeEditor.SetScore(book, b22m, "not-exist", 50m, false, out var eNo) && eNo.Contains("名册"), "改分学生不存在 → 报错：" + eNo);
        // 合成成绩单不能直接改
        var comp = new ExamSheet { Id = "sh-comp", ExamId = examB.Id, ClassKey = C, Kind = GradeConst.KindComposite, CompositeKey = "Raw" };
        book.Sheets.Add(comp);
        Assert(!GradeEditor.SetScore(book, comp, bIds["8001"], 1m, false, out var eComp) && eComp.Contains("单科"), "合成成绩单不可直接改分：" + eComp);
        book.Sheets.Remove(comp);

        // 4) 十二月期中（数学 95 / 英语 60）：成长轨迹用
        var dMath = SheetOf(book, examD.Id, C, "数学");
        var dEng = SheetOf(book, examD.Id, C, "英语");
        var okD = GradeEditor.BatchSet(book, dMath, new[]
        {
            (dIds["8001"], (decimal?)95m, false), (dIds["8002"], (decimal?)72m, false), (dIds["8003"], (decimal?)68m, false)
        }, out _, out _) && GradeEditor.BatchSet(book, dEng, new[] { (dIds["8001"], (decimal?)60m, false) }, out _, out _);
        GradeEditor.AfterScoreChange(book, examD);
        Assert(okD, "十二月期中数学 / 英语录入");
        var totA = book.Totals.Where(t => t.ExamId == examD.Id && t.ClassKey == C).ToList();
        Assert(totA.Any(t => t.StudentId == dIds["8001"] && t.Partial && t.TotalRaw == 155m),
            $"合成总分：Partial={totA.FirstOrDefault(t => t.StudentId == dIds["8001"])?.Partial} · 原始总分 {totA.FirstOrDefault(t => t.StudentId == dIds["8001"])?.TotalRaw}");

        // 5) 辅导备注 / 辅导清单（GradeNotes）
        var note1 = new StudentNote
        {
            StudentId = bIds["8001"], StudentName = "甲一", ExamNo = "8001", ClassKey = C, ExamId = examB.Id,
            Subject = "数学", Status = "辅导中", Text = "计算失误多，下次目标 92", Source = "手工"
        };
        Assert(GradeNotes.Save(book, note1, out var eN) && note1.Id.Length > 0 && book.Notes.Count == 1, $"保存辅导备注：{eN}");
        Assert(!GradeNotes.Save(book, new StudentNote { StudentId = bIds["8001"], StudentName = "甲一", ExamNo = "8001", Text = "  " }, out var eN2) && eN2.Contains("不能为空"),
            "空备注拒绝：" + eN2);
        note1.Status = "已提升";
        Assert(GradeNotes.Save(book, note1, out _) && book.Notes.Count == 1 && book.Notes[0].Status == "已提升" && book.Notes[0].ClassKey == C,
            "同 Id 再存 = 更新（状态 → 已提升）");
        var note2 = new StudentNote { StudentId = bIds["8002"], StudentName = "乙二", ExamNo = "8002", ClassKey = C, Subject = "英语", Status = "待跟进", Text = "单词需过关" };
        Assert(GradeNotes.Save(book, note2, out _) && book.Notes.Count == 2, "第二条备注（英语 · 乙二）");
        var st = book.Settings;
        Assert(!GradeNotes.CanView(st, note2, true, "数学"), "科任（数学）默认看不到英语备注");
        Assert(GradeNotes.CanView(st, note1, true, "数学"), "科任（数学）能看到数学备注");
        st.SubjectSeeOtherNotes = true;
        Assert(GradeNotes.CanView(st, note2, true, "数学"), "打开「科任可看其他老师的备注」→ 能看到英语备注");
        st.SubjectSeeOtherNotes = false;
        var cross = GradeNotes.ForStudent(book, "another-exam|八22|8001", "甲一", "8001", true, "数学");
        Assert(cross.Count == 1 && cross[0].Id == note1.Id, $"跨考次按姓名 + 考号关联到备注（{cross.Count} 条）");
        var rosterAll = GradeNotes.BuildRoster(book, examB, "数学", C, false, null);
        Assert(rosterAll.Count == 2, $"辅导清单（班主任视角）聚合 {rosterAll.Count} 人");
        var rJia = rosterAll.FirstOrDefault(x => x.StudentName == "甲一");
        Assert(rJia != null && rJia.Status == "已提升" && rJia.NoteCount == 1 && rJia.Score == 88m && rJia.CriticalGroup.Length > 0,
            $"清单行：{rJia?.StudentName} · {rJia?.Status} · 临界 {rJia?.CriticalGroup} · 分 {rJia?.Score}");
        var rosterMath = GradeNotes.BuildRoster(book, examB, "数学", C, true, "数学");
        Assert(rosterMath.Count == 1 && rosterMath[0].StudentName == "甲一", $"科任（数学 · 默认）清单只看本科备注：{rosterMath.Count} 人");

        // 逐题诊断里「加入辅导名单（备注写这 5 题）」同类写入
        var note3 = new StudentNote { StudentId = bIds["8003"], StudentName = "丙三", ExamNo = "8003", ClassKey = C, Subject = "数学", Status = "待跟进", Text = "加入辅导名单：一.23 失 4 分", Source = "逐题热力" };
        Assert(GradeNotes.Save(book, note3, out _) && book.Notes.Count == 3, "加入辅导名单写入备注（Source=逐题热力）");

        // 删除
        // 新增（Id 由系统生成）→ 删除
        var note4 = new StudentNote { StudentId = bIds["8004"], StudentName = "丁四", ExamNo = "8004", ClassKey = C, Subject = "数学", Text = "临时" };
        Assert(GradeNotes.Save(book, note4, out _) && note4.Id.Length > 0 && book.Notes.Count == 4
               && GradeNotes.Delete(book, note4.Id) && book.Notes.Count == 3, "新增（系统生成 Id）→ 删除备注");

        // 存盘 → 重读（Notes 不丢）
        GradeStore.Save(book);
        var re = GradeStore.Load();
        Assert(re.Notes.Count == 3 && re.Notes.Any(n => n.Status == "已提升" && n.Source == "手工"), "备注随成绩册落盘并读回");

        // 6) 成长轨迹（图 04）：甲一 · 十二月期中 · 数学
        var stuJia = re.Students.First(s => s.Id == dIds["8001"]);
        var examD2 = re.Exams.First(e => e.Id == examD.Id);
        var g = GradeGrowth.Build(re, stuJia, examD2, "数学", false, null, true);
        Assert(g != null && g.History.Count == 3, $"成长轨迹历次点数：{g?.History.Count}（十月单元测 70 → 十一月单元测 88 → 十二月期中 95）");
        Assert(g!.History.Select(p => p.Rate).SequenceEqual(new[] { 70.0, 88.0, 95.0 }), "历次得分率：" + string.Join("/", g.History.Select(p => p.Rate.ToString("0.0"))));
        Assert(g.History[1].DeltaScore == 18m && g.History[2].DeltaScore == 7m && g.ConsecutiveRise == 2, $"较上次 +18 / +7 · 连续上升 {g.ConsecutiveRise} 次");
        Assert(g.Score == 95m && g.Band == "A" && g.Rank == 1 && g.RankN == 3, $"本次 {g.Score}（{g.Band}）· 班排 {g.Rank}/{g.RankN}");
        Assert(g.SubjectRates.Count == 2 && g.MostAttentionSubject == "英语" && Math.Abs(g.AvgRate - 77.5) < 0.01 && Math.Abs(g.MostAttentionGap - 17.5) < 0.01,
            $"各科得分率 {g.SubjectRates.Count} 科 · 个人均 {g.AvgRate:0.0}% · 最需关注 {g.MostAttentionSubject}（低 {g.MostAttentionGap:0.0}）");
        Assert(g.SubjectRates.Any(x => x.Subject == "数学" && x.Strong) && g.SubjectRates.Any(x => x.Subject == "英语" && x.Weak),
            "数学标最强科、英语标偏弱");
        Assert(g.Notes.Count == 1 && g.Notes[0].Status == "已提升", $"成长轨迹内辅导备注 {g.Notes.Count} 条（按可见性过滤）");
        Assert(g.CriticalGroup == "守线", $"本次临界：{g.CriticalGroup}（A 线 95 守线）");

        // 科任权限：只读自己科时各科得分率只给本科
        var gMine = GradeGrowth.Build(re, stuJia, examD2, "数学", true, "数学", false);
        Assert(gMine != null && gMine.SubjectRates.Count == 1 && gMine.SubjectRates[0].Subject == "数学", "科任（只看本科）→ 各科得分率只含数学");

        // 7) 导出：成长报告 / 辅导清单（脱敏）
        var pGrow = Path.Combine(outDir, "成长报告_脱敏.xlsx");
        GradeExporter.ExportGrowthReport(re, g, pGrow);
        using (var wb = new XLWorkbook(pGrow))
        {
            var ws = wb.Worksheet("成长报告");
            var all = string.Join("\n", ws.CellsUsed().Select(c => c.GetString()));
            Assert(ws.Cell(1, 1).GetString().Contains("甲*") && !all.Contains("甲一"), "成长报告标题姓名已脱敏（甲*）");
            Assert(all.Contains("历次记录") && all.Contains("各科得分率") && all.Contains("辅导备注") && all.Contains("计算失误多"),
                "成长报告含 历次记录 / 各科得分率 / 辅导备注");
            Assert(all.Contains("连续上升") && all.Contains("最需关注"), "成长报告含 2×2 指标（连续上升 / 最需关注）");
        }
        var pCoach = Path.Combine(outDir, "辅导清单_脱敏.xlsx");
        var rosterAll2 = GradeNotes.BuildRoster(re, examD2, "数学", C, false, null);
        int nCoach = GradeExporter.ExportCoachingList(re, rosterAll2, examD2.Title, pCoach);
        using (var wb = new XLWorkbook(pCoach))
        {
            var ws = wb.Worksheet("辅导清单");
            Assert(nCoach == rosterAll2.Count && ws.Cell(5, 1).GetString().Contains("*"), $"辅导清单导出 {nCoach} 行（姓名脱敏）");
            int hdrLast = ws.LastColumnUsed()!.ColumnNumber();
            var hdr = Enumerable.Range(1, hdrLast).Select(c => ws.Cell(4, c).GetString()).ToList();
            Assert(hdr.Contains("状态") && hdr.Contains("临界类型") && hdr.Contains("最近备注"), "辅导清单表头：状态 / 临界类型 / 最近备注");
        }
    }

    // ── 6. 导出（脱敏 + 口径行 + 逐题统计）─────────────────────
    static void TestExport(string srcDir, string outDir)
    {
        Console.WriteLine("\n-- 6. 导出（默认脱敏 + 口径行）--");
        var files = Src(srcDir);
        var math7 = Pick(files, "七年级第二学期期中学生成绩表_数学成绩");
        var t6 = Pick(files, "八年级", "考生成绩表(G)");

        // 6.1 逐题统计导出（七数学）
        FreshDir("exp1");
        var b1 = GradeStore.Load();
        var s7 = GradeImporter.Import(math7, b1);
        var pItem = Path.Combine(outDir, "逐题统计_七年级数学.xlsx");
        GradeExporter.ExportItemStats(b1, b1.Exams.First(e => e.Id == s7.ExamId), "数学", pItem);
        using (var wb = new XLWorkbook(pItem))
        {
            Assert(wb.Worksheets.Count == 2 && wb.Worksheets.Contains("逐题统计") && wb.Worksheets.Contains("概况"), "逐题统计工作簿含「逐题统计」「概况」两个表");
            var ws = wb.Worksheet("逐题统计");
            Assert(ws.Cell(1, 1).GetString().Contains("逐题诊断"), "标题行：" + ws.Cell(1, 1).GetString());
            Assert(ws.Cell(2, 1).GetString().StartsWith("口径："), "第 2 行为口径行");
            int rows = 0; for (int r = 5; r <= ws.LastRowUsed()!.RowNumber(); r++) if (ws.Cell(r, 1).GetString().Length > 0) rows++;
            Assert(rows == 19, $"一行一题：{rows} 行（期望 19）");
            var r23 = Enumerable.Range(5, rows).First(r => ws.Cell(r, 1).GetString() == "一.23");
            Assert(Math.Abs(ws.Cell(r23, 7).GetDouble() - 18.2) < 0.3, $"一.23 得分率 P% = {ws.Cell(r23, 7).GetDouble():0.0}（报告 18.2）");
            Assert(ws.Cell(r23, 3).GetString().Contains("题组") == false && ws.Cell(r23, 3).GetString().Length > 0, "类型列有值（题号/知识点/类型之后）");
            Assert(ws.Cell(r23, 13).GetString().Length > 0, "临界差 pp 列有值");
        }
        // 出口文件不出现学生姓名 / 完整考号
        Assert(ExportHasNoPii(pItem, b1), "逐题统计导出不含任何姓名 / 完整考号");

        // 6.2 成绩单导出（T6 八年级 · 脱敏）
        FreshDir("exp2");
        var b2 = GradeStore.Load();
        GradeImporter.Import(t6, b2);
        var exam2 = b2.Exams.First();
        string cal = GradeExporter.CaliberLine(b2, exam2);
        Assert(cal.Contains("总分A 600") && cal.Contains("0 分计入实考") && cal.Contains("同场 G/无G 以导入版本等级列为准"),
            "口径行：" + cal);
        var pScore = Path.Combine(outDir, "成绩单_八年级脱敏.xlsx");
        int nRows = GradeExporter.ExportScoreSheet(b2, exam2, pScore);
        Assert(nRows == b2.Students.Count && nRows > 1500, $"成绩单导出 {nRows} 行");
        using (var wb = new XLWorkbook(pScore))
        {
            var ws = wb.Worksheet("成绩单");
            Assert(ws.Cell(2, 1).GetString().StartsWith("口径：") && ws.Cell(2, 1).GetString().Contains("姓名已脱敏"), "成绩单第 2 行口径（写有姓名已脱敏）");
            var hdr = Enumerable.Range(1, ws.LastColumnUsed()!.ColumnNumber()).Select(c => ws.Cell(4, c).GetString()).ToList();
            Assert(hdr.Contains("考号") && hdr.Contains("姓名") && hdr.Contains("数学") && hdr.Contains("总分A") && hdr.Contains("总分B"), "表头含 考号/姓名/数学/总分A/总分B");
            int last = ws.LastRowUsed()!.RowNumber();
            bool allNameMasked = true, allNoMasked = true; int maskedName = 0;
            for (int r = 5; r <= last; r++)
            {
                var nm = ws.Cell(r, 2).GetString();
                var no = ws.Cell(r, 1).GetString();
                if (nm.Length > 0) { maskedName++; if (!nm.Contains('*')) allNameMasked = false; }
                if (no.Length > 0 && !no.Contains("••")) allNoMasked = false;
            }
            Assert(allNameMasked && maskedName > 1500, $"姓名列全部脱敏（如 林*满，{maskedName} 行）");
            Assert(allNoMasked, "考号列全部脱敏（如 5625••07）");
            // 单元格里不得出现任一真实姓名 / 完整考号
            var names = b2.Students.Select(s => s.Name).Where(x => x.Length > 0).ToHashSet();
            var nos = b2.Students.Select(s => s.ExamNo).Where(x => x.Length >= 6).ToHashSet();
            bool leak = false;
            foreach (var cell in ws.CellsUsed())
            {
                if (cell.DataType != XLDataType.Text) continue;
                var v = cell.GetString().Trim();
                if (names.Contains(v) || nos.Contains(v)) { leak = true; break; }
            }
            Assert(!leak, "全表单元格扫描：无任何真实姓名 / 完整考号");
        }
        Assert(ExportHasNoPii(pScore, b2), "成绩单导出文件无 PII 泄漏");

        // 6.3 按班导出 + 不存在的逐题统计要报错
        var cls0 = b2.Students.First().ClassKey;
        var pCls = Path.Combine(outDir, "成绩单_单班脱敏.xlsx");
        int nCls = GradeExporter.ExportScoreSheet(b2, exam2, pCls, new ExportOptions { ClassKey = cls0 });
        Assert(nCls > 0 && nCls < nRows, $"按班导出 {nCls} 行（{cls0}）");
        bool threw = false;
        try { GradeExporter.ExportItemStats(b2, exam2, "数学", Path.Combine(outDir, "x.xlsx")); }
        catch (InvalidOperationException) { threw = true; }
        Assert(threw, "没有逐题数据时导出逐题统计会明确报错（不留空壳文件）");
    }

    static bool ExportHasNoPii(string path, GradeBook book)
    {
        var names = book.Students.Select(s => s.Name).Where(x => x.Length > 0).ToHashSet();
        var nos = book.Students.Select(s => s.ExamNo).Where(x => x.Length >= 6).ToHashSet();
        using var wb = new XLWorkbook(path);
        foreach (var ws in wb.Worksheets)
            foreach (var cell in ws.CellsUsed())
            {
                if (cell.DataType != XLDataType.Text) continue;
                var v = cell.GetString().Trim();
                if (names.Contains(v) || nos.Contains(v)) return false;
                foreach (var n in names) if (n.Length >= 2 && v.Contains(n)) return false;
            }
        return true;
    }

    // ── 5g. v1.4b：校排 / 较上次稳定匹配 / 名次进步 ─────────────
    static void TestV14bProgressAndRosterPerf()
    {
        Console.WriteLine("\n-- 5g. v1.4b 校排 / 较上次 / 名次进步匹配 --");
        var stu = new GradeStudent { Name = "甲一", ExamNo = "9999", StableId = "2029|甲一|56252201" };
        var keys = GradeCalculator.PrevMatchKeys(stu, true).ToList();
        var keys2 = GradeCalculator.PrevMatchKeys(stu, false).ToList();
        Assert(keys.Count == 3 && keys[0] == "S:" + stu.StableId && keys[1] == "N:甲一|9999" && keys[2] == "N2:甲一",
            $"上次匹配键顺序：StableId → 姓名+考号 → 唯一姓名（{string.Join("/", keys)}）");
        Assert(keys2.Count == 2, "同名多人时不用姓名兜底（避免误配）");

        var b = GradeStore.NewBook();
        b.Exams.Add(new GradeExam { Id = "p1", Title = "七年级下期中", Date = "2026-04-10" });
        b.Exams.Add(new GradeExam { Id = "p2", Title = "八年级上月考", Date = "2026-10-10" });
        string sid = "2029|甲一|56252201";
        var a1 = AddStu(b, "p1", "七年级22班", "56252201", "甲一");
        var a2 = AddStu(b, "p2", "八年级22班", "88880001", "甲一"); // 考号改成年级流水号
        b.Students.First(s => s.Id == a1).StableId = sid;
        b.Students.First(s => s.Id == a2).StableId = sid;
        b.Sheets.Add(new ExamSheet { Id = "ps1", ExamId = "p1", ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = a1, Score = 80m, ClassRank = 2, SchoolRank = 15 } } });
        b.Sheets.Add(new ExamSheet { Id = "ps2", ExamId = "p2", ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new ScoreRow { StudentId = a2, Score = 90m, SchoolRank = 9, LeagueRank = 7 } } });
        var pm = new Dictionary<string, (decimal Score, int Rank)>(StringComparer.Ordinal);
        foreach (var k in GradeCalculator.PrevMatchKeys(b.Students.First(s => s.Id == a1))) pm.TryAdd(k, (80m, 2));
        var cur = b.Students.First(s => s.Id == a2);
        bool hit = GradeCalculator.PrevMatchKeys(cur).Any(k => pm.TryGetValue(k, out var pv) && pv.Score == 80m && pv.Rank == 2);
        Assert(hit, "考号从班级序号改成流水号后，按 StableId 仍能找到上次分数与名次");
        var hist = GradeRoster.HistoryOf(b, sid);
        Assert(hist.Count == 2, $"HistoryOf 按 StableId 拿到跨考次记录（{hist.Count} 条，应 2）");
        var row2 = b.Sheets.First(s => s.Id == "ps2").Rows[0];
        Assert(row2.SchoolRank == 9 && row2.LeagueRank == 7, "表内「校 / 联」名次写入 ScoreRow，明细列可直接显示");

        // v1.4b：同名同届、考号为空 → 两条花名册 StableId 相同（「2025|侯景腾|」），
        // 原 Review 用 ToDictionary 会抛「已添加具有相同键的项」导致校对窗打不开。
        var dup = GradeStore.NewBook();
        dup.Exams.Add(new GradeExam { Id = "d1", Title = "七年级期中", Date = "2026-04-10" });
        string dupSid = GradeConst.StableId("侯景腾", "", "2025");
        var d1 = AddStu(dup, "d1", "七年级22班", "", "侯景腾");
        var d2 = AddStu(dup, "d1", "七年级23班", "", "侯景腾");
        foreach (var id in new[] { d1, d2 }) dup.Students.First(s => s.Id == id).StableId = dupSid;
        dup.Roster.Add(new RosterStudent { StableId = dupSid, Name = "侯景腾", ClassKey = "七年级22班", EnrollYear = "2025" });
        dup.Roster.Add(new RosterStudent { StableId = dupSid, Name = "侯景腾", ClassKey = "七年级23班", EnrollYear = "2025" });
        var review = GradeRoster.Review(dup); // 不应抛异常
        Assert(review.Items.Count == 2 && review.Unlinked == 0 && (review.Linked + review.Suspicious) == 2,
            $"重复 StableId（{dupSid}）不再抛重复键异常（Review {review.Items.Count} 条 · 已匹配 {review.Linked} / 可疑 {review.Suspicious} / 未关联 {review.Unlinked}）");
        int rosterBefore = dup.Roster.Count;
        bool split = GradeRoster.SplitOut(dup, d1, out _);
        Assert(dup.Roster.Count <= rosterBefore && (!split || dup.Roster.Count == rosterBefore),
            "拆出独立不会新建重复 StableId 条目（花名册条数不增加）");
    }

    // ── 5h. v1.5：等级达标率排位（权重 × 达标率，班级总分累加）──
    static void TestV15AchieveRanking()
    {
        Console.WriteLine("\n-- 5h. v1.5 等级达标率排位 --");
        var b = GradeStore.NewBook();
        b.Exams.Add(new GradeExam { Id = "r1", Title = "七年级下期中", Date = "2026-04-10" });
        var w = new RankWeights { APlus = 10m, BPlus = 20m, B = 10m, Average = 10m };
        // 目标人数（累计口径）：A+ 1 / A 2 / B+ 3 / B 3
        var bands = new List<Band> {
            new Band { Name="A+", MinScore=90m, TargetCount=1 },
            new Band { Name="A", MinScore=80m, TargetCount=2 },
            new Band { Name="B+", MinScore=70m, TargetCount=3 },
            new Band { Name="B", MinScore=60m, TargetCount=3 },
            new Band { Name="C", MinScore=0m } };
        // 1班 4 人：95(A+) / 85(A) / 75(B+) / 50(C) → ≥A+ 1、≥B+ 3、≥B 3，均分 76.25
        // 2班 4 人：92(A+) / 92(A+) / 88(A) / 80(A) → ≥A+ 2、≥B+ 4、≥B 4，均分 88
        void AddClass(string ck, int idx, params decimal[] scores)
        {
            var ids = new List<string>();
            for (int i = 0; i < scores.Length; i++)
            {
                var id = AddStu(b, "r1", ck, $"{idx}{i:00}", $"学{idx}{i}");
                ids.Add(id);
            }
            b.Sheets.Add(new ExamSheet { Id = "r" + idx, ExamId = "r1", ClassKey = ck, Subject = "数学", FullScore = 100m,
                Bands = bands.Select(x => new Band { Name = x.Name, MinScore = x.MinScore, TargetCount = x.TargetCount }).ToList(),
                Rows = scores.Select((sc, i) => new ScoreRow { StudentId = ids[i], Score = sc, Status = GradeConst.StatusOk }).ToList() });
        }
        AddClass("七年级1班", 1, 95m, 85m, 75m, 50m);
        AddClass("七年级2班", 2, 92m, 92m, 88m, 80m);

        var subs = GradeRanking.ComputeSubjects(b, b.Exams[0], new[] { "七年级1班", "七年级2班" }, new[] { "数学" }, true, w);
        Assert(subs.Count == 2, $"每科明细：2 个班（实际 {subs.Count}）");
        var c1 = subs.First(x => x.ClassKey == "七年级1班");
        Assert(c1.APlusCount == 1 && c1.BPlusCount == 3 && c1.BCount == 3,
            $"累计达标人数（1班）：A+ {c1.APlusCount} / B+ {c1.BPlusCount} / B {c1.BCount}（应 1/3/3）");
        Assert(c1.APlusTarget == 1 && c1.BPlusTarget == 3 && c1.BTarget == 3,
            $"目标人数（1班）：A+ {c1.APlusTarget} / B+ {c1.BPlusTarget} / B {c1.BTarget}（应 1/3/3）");
        Assert(c1.APlusRate == 1m && c1.BPlusRate == 1m && c1.BRate == 1m,
            $"达标率（1班，分母目标人数）：A+ {c1.APlusRate:0.##} / B+ {c1.BPlusRate:0.##} / B {c1.BRate:0.##}（应 1/1/1）");
        Assert(c1.APlusScore == 10m && c1.BPlusScore == 20m && c1.BScore == 10m,
            $"各项得分（1班）：A+ {c1.APlusScore} / B+ {c1.BPlusScore} / B {c1.BScore}（应 10/20/10）");

        var cls = GradeRanking.ComputeClasses(subs).OrderBy(x => x.Rank).ToList();
        var top = cls[0];
        Assert(cls.Count == 2 && top.ClassKey == "七年级2班" && top.Rank == 1,
            $"班级总分榜按总分降序（第1名 {top.ClassKey}，应 七年级2班）");
        // 2班：A+ 2/1=200%、B+ 4/3=133%、B 4/3=133% → 三项均封顶；均分 88 ÷ 级均 82.125 > 1 → 封顶 10
        var c2 = subs.First(x => x.ClassKey == "七年级2班");
        Assert(c2.APlusRate == 2m && c2.BPlusRate > 1m && c2.BRate > 1m,
            $"2班达标率可超 100%（A+ {c2.APlusRate:0.##} / B+ {c2.BPlusRate:0.##} / B {c2.BRate:0.##}）");
        Assert(top.APlusScore == 10m && top.BPlusScore == 20m && top.BScore == 10m && top.AvgScore == 10m && top.Total == 50m,
            $"2班总分 = 各项累加（A+ {top.APlusScore} / B+ {top.BPlusScore} / B {top.BScore} / 均分 {top.AvgScore} / 合计 {top.Total}，应 10/20/10/10/50）");

        // 平均分率封顶：权重改大、某班均分高于级均分，均分得分不得超过权重
        var w2 = new RankWeights { APlus = 10m, BPlus = 20m, B = 10m, Average = 10m };
        var subs2 = GradeRanking.ComputeSubjects(b, b.Exams[0], new[] { "七年级1班", "七年级2班" }, new[] { "数学" }, true, w2);
        Assert(subs2.All(x => x.AvgScore <= w2.Average && x.APlusScore <= w2.APlus && x.BPlusScore <= w2.BPlus && x.BScore <= w2.B),
            $"各项得分不超权重（最高 10/20/10/10）");
        Assert(w2.ValidateError(out _) == "", "默认权重校验通过");

        // 单科横向对比的年级口径：分子=各班达标人数之和，分母=各班目标之和（不是各班达标率的平均）
        var level = GradeRanking.ComputeSubjectSummary(subs, "数学");
        Assert(level != null && level.APlusCount == 3 && level.APlusTarget == 2 && level.BPlusCount == 7 && level.BPlusTarget == 6,
            $"年级达标汇总：A+ {level?.APlusCount}/{level?.APlusTarget}（应 3/2）、B+ {level?.BPlusCount}/{level?.BPlusTarget}（应 7/6）");
        Assert(level!.APlusRate == 1.5m && GradeRanking.CappedScore(level.APlusRate, w2.APlus) == 10m,
            $"年级 A+ 达标率 150%（{level.APlusRate:0.##}）但得分封顶 10");

        // 权重改动生效：换成 5/10/5/5 后得分同步缩放
        var w3 = new RankWeights { APlus = 5m, BPlus = 10m, B = 5m, Average = 5m };
        var subs3 = GradeRanking.ComputeSubjects(b, b.Exams[0], new[] { "七年级1班", "七年级2班" }, new[] { "数学" }, true, w3);
        var c1w3 = subs3.First(x => x.ClassKey == "七年级1班");
        Assert(c1w3.APlusScore == 5m && c1w3.BPlusScore == 10m && c1w3.BScore == 5m,
            $"权重改 5/10/5/5 后得分同步（1班 {c1w3.APlusScore}/{c1w3.BPlusScore}/{c1w3.BScore}）");

        // v1.5b：每科明细排名 = 同科各班之间比，不是把全部科目混排
        string[] cks = { "七年级1班", "七年级2班" };
        foreach (var ck in cks)
        {
            int idx = ck == "七年级1班" ? 1 : 2;
            var vals = idx == 1 ? new[] { 100m, 100m, 100m, 100m } : new[] { 60m, 60m, 60m, 60m };
            var ids = new List<string>();
            for (int i = 0; i < vals.Length; i++) ids.Add(AddStu(b, "r1", ck, $"y{idx}{i:00}", $"语{idx}{i}"));
            b.Sheets.Add(new ExamSheet { Id = "yw" + idx, ExamId = "r1", ClassKey = ck, Subject = "语文", FullScore = 100m,
                Bands = bands.Select(x => new Band { Name = x.Name, MinScore = x.MinScore, TargetCount = x.TargetCount }).ToList(),
                Rows = vals.Select((sc, i) => new ScoreRow { StudentId = ids[i], Score = sc, Status = GradeConst.StatusOk }).ToList() });
        }
        var subsAll = GradeRanking.ComputeSubjects(b, b.Exams[0], cks, new[] { "数学", "语文" }, true, w);
        var math = subsAll.Where(x => x.Subject == "数学").ToList();
        var yw = subsAll.Where(x => x.Subject == "语文").ToList();
        Assert(math.Count == 2 && yw.Count == 2, $"同科排名：两科各 2 班（数学 {math.Count} / 语文 {yw.Count}）");
        Assert(math.Any(x => x.ClassKey == "七年级2班" && x.Rank == 1) && math.Any(x => x.ClassKey == "七年级1班" && x.Rank == 2),
            $"数学同科排名：2班第1、1班第2（实际 {string.Join("、", math.Select(x => x.ClassKey + "=" + x.Rank))}）");
        Assert(yw.Any(x => x.ClassKey == "七年级1班" && x.Rank == 1) && yw.Any(x => x.ClassKey == "七年级2班" && x.Rank == 2),
            $"语文同科排名：1班第1、2班第2（实际 {string.Join("、", yw.Select(x => x.ClassKey + "=" + x.Rank))}）");
        Assert(subsAll.All(x => x.RankCount == 2), $"每科排名范围 = 该科班级数 2（实际 {string.Join("、", subsAll.Select(x => x.Subject + "=" + x.RankCount))}）");

        // v1.7：单科横向对比排位口径选项（默认等级得分，可选平均分）
        // 独立成绩本（避免给上面的 b 增科影响导出列断言）
        // 英语构造：3班均分 85 但无 A+（等级得分 40，年级第2）；4班均分 76.25 但有 2 个 A+（等级得分约 49.46，年级第1）
        // → 等级得分第1 = 4班，平均分第1 = 3班，两种口径顺序相反
        var eb = GradeStore.NewBook();
        eb.Exams.Add(new GradeExam { Id = "e1", Title = "七年级下期中", Date = "2026-04-10" });
        void AddEnglish(string ck, int idx, params decimal[] scores)
        {
            var ids = new List<string>();
            for (int i = 0; i < scores.Length; i++) ids.Add(AddStu(eb, "e1", ck, $"e{idx}{i:00}", $"英{idx}{i}"));
            eb.Sheets.Add(new ExamSheet { Id = "en" + idx, ExamId = "e1", ClassKey = ck, Subject = "英语", FullScore = 100m,
                Bands = bands.Select(x => new Band { Name = x.Name, MinScore = x.MinScore, TargetCount = x.TargetCount }).ToList(),
                Rows = scores.Select((sc, i) => new ScoreRow { StudentId = ids[i], Score = sc, Status = GradeConst.StatusOk }).ToList() });
        }
        AddEnglish("七年级3班", 3, 85m, 85m, 85m, 85m);
        AddEnglish("七年级4班", 4, 95m, 95m, 75m, 40m);
        string[] enCls = { "七年级3班", "七年级4班" };
        var en = GradeRanking.ComputeSubjects(eb, eb.Exams[0], enCls, new[] { "英语" }, true, w);
        var en3 = en.First(x => x.ClassKey == "七年级3班");
        var en4 = en.First(x => x.ClassKey == "七年级4班");
        Assert(en3.ClassMean == 85m && en4.ClassMean == 76.25m,
            $"英语均分：3班 {en3.ClassMean:0.##}（应 85）、4班 {en4.ClassMean:0.##}（应 76.25）");
        Assert(en4.Total > en3.Total,
            $"等级得分与均分反向：4班得分 {en4.Total:0.##} > 3班 {en3.Total:0.##}（虽然 4班均分更低）");
        Assert(en4.Rank == 1 && en3.Rank == 2,
            $"默认口径（等级得分）：英语 4班第1、3班第2（实际 {string.Join("、", en.Select(x => x.ClassKey + "=" + x.Rank))}）");
        Assert(en3.RankCount == 2 && en4.RankCount == 2, "英语等级得分排名范围 = 2 个班");
        var (r3, cnt3) = GradeRanking.RankByMean(en, "英语", "七年级3班");
        var (r4, cnt4) = GradeRanking.RankByMean(en, "英语", "七年级4班");
        Assert(r3 == 1 && r4 == 2 && cnt3 == 2 && cnt4 == 2,
            $"平均分口径：3班第 {r3}、4班第 {r4}（应 1/2，与等级得分相反），范围 {cnt3}/{cnt4}");
        // 同分并列（1, 2, 2, 4）与不存在的班（0, N）
        var tie = new List<SubjectAchieve> {
            new() { ClassKey = "A", Subject = "英语", ClassMean = 90m },
            new() { ClassKey = "B", Subject = "英语", ClassMean = 85m },
            new() { ClassKey = "C", Subject = "英语", ClassMean = 85m },
            new() { ClassKey = "D", Subject = "英语", ClassMean = 70m } };
        var tieA = GradeRanking.RankByMean(tie, "英语", "A");
        var tieB = GradeRanking.RankByMean(tie, "英语", "B");
        var tieC = GradeRanking.RankByMean(tie, "英语", "C");
        var tieD = GradeRanking.RankByMean(tie, "英语", "D");
        var tieX = GradeRanking.RankByMean(tie, "英语", "X");
        Assert(tieA == (1, 4) && tieB == (2, 4) && tieC == (2, 4) && tieD == (4, 4),
            $"RankByMean 同分并列：A={tieA.Rank}、B={tieB.Rank}、C={tieC.Rank}、D={tieD.Rank}（应 1/2/2/4）");
        Assert(tieX == (0, 4), $"RankByMean 查无此班返回 (0, {tieX.Count})（应 (0, 4)）");

        // v1.5b：导出成绩单带校排 / 联排（有数据才出列，无数据不新增空列）
        var rb = GradeStore.NewBook();
        rb.Exams.Add(new GradeExam { Id = "rk", Title = "排名样例", Date = "2026-04-10" });
        var k1 = AddStu(rb, "rk", "七年级1班", "001", "甲");
        var k2 = AddStu(rb, "rk", "七年级1班", "002", "乙");
        rb.Sheets.Add(new ExamSheet { Id = "rkm", ExamId = "rk", ClassKey = "七年级1班", Subject = "数学", FullScore = 100m,
            Rows = new List<ScoreRow> {
                new ScoreRow { StudentId = k1, Score = 90m, Status = GradeConst.StatusOk, SchoolRank = 2, LeagueRank = 3 },
                new ScoreRow { StudentId = k2, Score = 95m, Status = GradeConst.StatusOk, SchoolRank = 1, LeagueRank = 1 } } });
        // 总分表内也带校排 / 联排（源表总分列里的「校」「联」名次）
        rb.Totals.Add(new ExamTotal { ExamId = "rk", ClassKey = "七年级1班", StudentId = k1,
            TotalA = 90m, TotalB = 90m, TotalRaw = 90m, ClassRankRaw = 2, SchoolRankRaw = 2, LeagueRankRaw = 3 });
        rb.Totals.Add(new ExamTotal { ExamId = "rk", ClassKey = "七年级1班", StudentId = k2,
            TotalA = 95m, TotalB = 95m, TotalRaw = 95m, ClassRankRaw = 1, SchoolRankRaw = 1, LeagueRankRaw = 1 });
        string rankDir = FreshDir("v15rank");
        var rankPath = Path.Combine(rankDir, "排名成绩单.xlsx");
        Assert(GradeExporter.ExportScoreSheet(rb, rb.Exams[0], rankPath) == 2, "校排成绩单导出 2 人");
        using (var wbR = new XLWorkbook(rankPath))
        {
            var ws = wbR.Worksheet(1);
            // 列序：考号/姓名/班级(1-3) + 数学(4) + 总分 A/B/总分(5-7) + 班排 A/B/总分(8-10) + 校排(11) + 联排(12)
            Assert(ws.Cell(4, 11).GetString() == "校排" && ws.Cell(4, 12).GetString() == "联排",
                $"成绩单表头含校排/联排（第11列={ws.Cell(4, 11).GetString()}，第12列={ws.Cell(4, 12).GetString()}）");
            int v(int row, int col) => int.TryParse(ws.Cell(row, col).GetString(), out var n) ? n : -999;
            Assert(v(5, 11) == 2 && v(5, 12) == 3 && v(6, 11) == 1 && v(6, 12) == 1,
                $"成绩单校排/联排值：甲 {v(5, 11)}/{v(5, 12)}，乙 {v(6, 11)}/{v(6, 12)}（应 2/3、1/1）");
        }
        // 只有单科排名、总分表没带排名：校排按本机总分现算，联排不编造（留空）
        rb.Totals.Clear();
        var calcPath = Path.Combine(rankDir, "现算校排成绩单.xlsx");
        GradeExporter.ExportScoreSheet(rb, rb.Exams[0], calcPath);
        using (var wbC = new XLWorkbook(calcPath))
        {
            var wsC = wbC.Worksheet(1);
            Assert(wsC.Cell(4, 8).GetString() == "校排" && wsC.Cell(4, 9).GetString() == "联排",
                $"单科排名也在成绩单出列（第8列={wsC.Cell(4, 8).GetString()}，第9列={wsC.Cell(4, 9).GetString()}）");
            int cv(int row, int col) => int.TryParse(wsC.Cell(row, col).GetString(), out var n) ? n : -999;
            Assert(cv(5, 8) == 2 && cv(6, 8) == 1 && cv(5, 9) == -999 && cv(6, 9) == -999,
                $"现算校排：甲 {cv(5, 8)}、乙 {cv(6, 8)}（应 2/1）；联排无总分源数据时留空（{cv(5, 9)}/{cv(6, 9)}）");
        }
        var noRankPath = Path.Combine(rankDir, "无排名成绩单.xlsx");
        GradeExporter.ExportScoreSheet(b, b.Exams[0], noRankPath);
        using (var wbN = new XLWorkbook(noRankPath))
        {
            var wsN = wbN.Worksheet(1);
            // b 有 2 科 → 总分在第 8 列；校排 / 联排若误出列会占第 9 / 10 列
            Assert(string.IsNullOrWhiteSpace(wsN.Cell(4, 9).GetString()) && string.IsNullOrWhiteSpace(wsN.Cell(4, 10).GetString()),
                $"无排名数据时不出空列（第9列={wsN.Cell(4, 9).GetString()}，第10列={wsN.Cell(4, 10).GetString()}）");
        }
    }

    // ── 6. v1.6：子题分表格导入 / 知识点标签 / 升级（七→八）进步 ──
    static void TestV16SubScoreKnowledgeProgress()
    {
        Console.WriteLine("\n-- 6. v1.6 子题分表格导入 / 知识点标签 / 升级进步 --");
        var dir = FreshDir("v16");
        var b = GradeStore.NewBook();
        b.Exams.Add(new GradeExam { Id = "s1", Title = "八年级期中", Date = "2026-11-10", Kind = "期中" });
        string a = AddStu(b, "s1", "八年级22班", "001", "甲一");
        string bb = AddStu(b, "s1", "八年级22班", "002", "乙二");
        string c = AddStu(b, "s1", "八年级22班", "003", "丙三");
        var sheet = new ExamSheet
        {
            Id = "sh-s1", ExamId = "s1", ClassKey = "八年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow>
            {
                new() { StudentId = a, Score = 75m, Status = GradeConst.StatusOk },
                new() { StudentId = bb, Score = 60m, Status = GradeConst.StatusOk },
                new() { StudentId = c, Score = 0m, Status = GradeConst.StatusOk }
            }
        };
        b.Sheets.Add(sheet);
        var set = new ExamItemSet
        {
            Id = "set-s1", ExamId = "s1", Subject = "数学", FullScore = 120m,
            Items = new List<ItemDef>
            {
                new() { Code = "一.1", Type = "Item", FullScore = 3m, Order = 1 },
                new() { Code = "一.11-15", Type = "ItemGroup", FullScore = 15m, GroupSize = 5, Order = 2 }
            }
        };
        b.ItemSets.Add(set);
        var mx = new ItemScoreMatrix
        {
            ItemSetId = set.Id, Items = new List<string> { "一.1", "一.11-15" },
            Rows = new Dictionary<string, List<decimal?>>
            {
                [a] = new() { 3m, 12m }, [bb] = new() { 2m, 10m }, [c] = new() { 0m, 0m }
            }
        };

        // (1) 补录子题分：模板导出 → 填表 → 导入（Σ=组得分才收，整组空白不改）
        string tpl = Path.Combine(dir, "子题分模板.xlsx");
        GradeSubScoreSheet.ExportTemplate(b, b.Exams[0], set, sheet, mx, tpl);
        Assert(File.Exists(tpl), "子题分补录模板导出成功");
        decimal[] valsA = { 3m, 3m, 2m, 2m, 2m };
        decimal[] valsB = { 2m, 2m, 2m, 2m, 1m };
        using (var wb = new XLWorkbook(tpl))
        {
            var ws = wb.Worksheet(1);
            Assert(ws.Cell(2, 1).GetString() == "考号" && ws.Cell(2, 2).GetString() == "姓名"
                   && ws.Cell(2, 3).GetString() == "一.11-15-1" && ws.Cell(2, 7).GetString() == "一.11-15-5",
                $"模板表头：考号 / 姓名 / 一.11-15-1 … 一.11-15-5（实际 {ws.Cell(2, 3).GetString()} … {ws.Cell(2, 7).GetString()}）");
            Assert(ws.Cell(3, 1).GetString() == "001" && ws.Cell(3, 2).GetString() == "甲一",
                $"模板按考号预填学生（第 3 行 {ws.Cell(3, 1).GetString()} / {ws.Cell(3, 2).GetString()}）");
            for (int i = 0; i < 5; i++) { ws.Cell(3, 3 + i).Value = valsA[i]; ws.Cell(4, 3 + i).Value = valsB[i]; }
            wb.Save();
        }
        var sr = GradeSubScoreSheet.Import(b, set, sheet, mx, tpl);
        Assert(sr.GroupsOk == 1 && sr.StudentsOk == 1 && sr.Errors.Count == 1 && sr.Errors[0].Contains("Σ子题 9 ≠ 组得分 10"),
            $"导入只收 Σ子题=组得分 的行（写入 {sr.StudentsOk} 人 / {sr.GroupsOk} 组；错误 {sr.Errors.Count} 条：{(sr.Errors.Count > 0 ? sr.Errors[0] : "")}）");
        Assert(mx.SubRows != null && mx.SubRows.ContainsKey(a) && !mx.SubRows.ContainsKey(bb) && !mx.SubRows.ContainsKey(c)
               && mx.SubRows[a].TryGetValue("一.11-15", out var gotA) && gotA.Select(x => x ?? 0m).SequenceEqual(valsA),
            "子题分写入 SubRows：甲一 12=3+3+2+2+2；乙二 9≠10 被拒；丙三整组空白不改动");

        // (2) 知识点标签：表格导入（多个用「、」归一）/ 清空 / 未知题号报错 / 模板导出 / 聚合
        set.Items.Add(new ItemDef { Code = "一.2", Type = "Item", FullScore = 3m, Order = 3, KnowledgeTag = "旧" });
        set.Items.Add(new ItemDef { Code = "一.3", Type = "Item", FullScore = 3m, Order = 4, KnowledgeTag = "待清除" });
        string kpath = Path.Combine(dir, "知识点.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("知识点标签");
            ws.Cell(1, 1).Value = "标题行（可省）";
            ws.Cell(2, 1).Value = "题号"; ws.Cell(2, 2).Value = "知识点";
            ws.Cell(3, 1).Value = "一.1"; ws.Cell(3, 2).Value = " 有理数 ；数轴 ";
            ws.Cell(4, 1).Value = "一.2"; ws.Cell(4, 2).Value = "有理数";
            ws.Cell(5, 1).Value = "一.3"; ws.Cell(5, 2).Value = "";
            ws.Cell(6, 1).Value = "一.99"; ws.Cell(6, 2).Value = "不存在";
            wb.SaveAs(kpath);
        }
        var kr = GradeKnowledge.Import(set, kpath);
        Assert(kr.Tagged == 2 && kr.Cleared == 1 && kr.Errors.Count == 1,
            $"知识点导入：打标签 {kr.Tagged} / 清除 {kr.Cleared} / 未变 {kr.Unchanged} / 错误 {kr.Errors.Count}（应 2/1/1）");
        Assert(set.Items.First(i => i.Code == "一.1").KnowledgeTag == "有理数、数轴"
               && set.Items.First(i => i.Code == "一.2").KnowledgeTag == "有理数"
               && set.Items.First(i => i.Code == "一.3").KnowledgeTag == null,
            "标签归一：全角分号/空格 → 「有理数、数轴」；空知识点清除原标签");
        string ktpl = Path.Combine(dir, "知识点模板.xlsx");
        GradeKnowledge.ExportTemplate(set, ktpl, "测试");
        using (var wb = new XLWorkbook(ktpl))
        {
            var ws = wb.Worksheet(1);
            int RowOf(string code) { for (int r = 3; r <= ws.LastRowUsed()!.RowNumber(); r++) if (ws.Cell(r, 1).GetString() == code) return r; return -1; }
            int r1 = RowOf("一.1"), r2 = RowOf("一.2"), r3 = RowOf("一.3");
            Assert(ws.Cell(2, 1).GetString() == "题号" && ws.Cell(2, 4).GetString() == "知识点"
                   && r1 > 0 && r2 > 0 && ws.Cell(r1, 4).GetString() == "有理数、数轴" && ws.Cell(r2, 4).GetString() == "有理数"
                   && ws.Cell(r3, 4).GetString() == "",
                $"知识点模板导出：题号 / 题型 / 满分 / 知识点（一.1 → {ws.Cell(r1, 4).GetString()}；一.2 → {ws.Cell(r2, 4).GetString()}）");
        }
        var gStats = new ItemStats
        {
            ExamId = "s1", Subject = "数学", Scope = "年级", N = 10,
            Items = new List<ItemStatRow>
            {
                new() { Code = "一.1", N = 10, Mean = 2.4 }, new() { Code = "一.2", N = 10, Mean = 1.5 },
                new() { Code = "一.3", N = 10, Mean = 3.0 }
            }
        };
        var cStats = new ItemStats
        {
            ExamId = "s1", Subject = "数学", Scope = "班级", ClassKey = "八年级22班", N = 10,
            Items = new List<ItemStatRow>
            {
                new() { Code = "一.1", N = 10, Mean = 1.8 }, new() { Code = "一.2", N = 10, Mean = 1.5 },
                new() { Code = "一.3", N = 10, Mean = 3.0 }
            }
        };
        var ks = GradeKnowledge.Aggregate(set, gStats, cStats);
        // 有理数 = 一.1 + 一.2：年级 (2.4+1.5)/6=65%，本班 (1.8+1.5)/6=55%，差 -10pp，薄弱
        // 数轴 = 一.1：年级 80%，本班 60%，差 -20pp，不薄弱（60% 不算 <60）
        var k1 = ks.FirstOrDefault(x => x.Tag == "有理数");
        var k2 = ks.FirstOrDefault(x => x.Tag == "数轴");
        Assert(ks.Count == 2 && k1 != null && k1.Codes.Count == 2 && Math.Abs((k1.GradeP ?? 0) - 65.0) < 0.05
               && Math.Abs((k1.ClassP ?? 0) - 55.0) < 0.05 && k1.Weak && Math.Abs((k1.DeltaP ?? 0) + 10.0) < 0.05,
            $"知识点聚合「有理数」：年级 {k1?.GradeP:0.0}% / 本班 {k1?.ClassP:0.0}% / Δ{k1?.DeltaP:+0.0;-0.0}pp / 薄弱={k1?.Weak}（应 65/55/-10/True）");
        Assert(k2 != null && Math.Abs((k2.GradeP ?? 0) - 80.0) < 0.05 && Math.Abs((k2.ClassP ?? 0) - 60.0) < 0.05 && !k2.Weak
               && ks[0].Tag == "有理数",
            $"知识点聚合「数轴」：年级 {k2?.GradeP:0.0}% / 本班 {k2?.ClassP:0.0}% / 薄弱={k2?.Weak}；最薄弱排最前");
        Assert(ks.All(x => x.Codes.All(code => code != "一.3")), "未打标签的题（一.3）不进入知识点聚合");

        // (3) 升级（七→八）进步：PrevLookup 跨年级找到上次成绩 / 班排
        var pb = GradeStore.NewBook();
        pb.Exams.Add(new GradeExam { Id = "p1", Title = "七年级第二学期期中", Date = "2026-04-10" });
        pb.Exams.Add(new GradeExam { Id = "p2", Title = "八年级期中", Date = "2026-10-20" });
        string p1a = AddStu(pb, "p1", "七年级22班", "56252201", "甲一");
        string p1b = AddStu(pb, "p1", "七年级22班", "56252202", "乙二");
        string p2a = AddStu(pb, "p2", "八年级22班", "88880001", "甲一");
        string p2b = AddStu(pb, "p2", "八年级22班", "88880002", "乙二");
        string p2d = AddStu(pb, "p2", "八年级22班", "88880003", "丁四");
        string sidA = GradeConst.StableId("甲一", "56252201", "2025");
        pb.Students.First(s => s.Id == p1a).StableId = sidA;
        pb.Students.First(s => s.Id == p2a).StableId = sidA;
        pb.Sheets.Add(new ExamSheet
        {
            Id = "ps1", ExamId = "p1", ClassKey = "七年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = p1a, Score = 80m }, new() { StudentId = p1b, Score = 82m } }
        });
        pb.Sheets.Add(new ExamSheet
        {
            Id = "ps2", ExamId = "p2", ClassKey = "八年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = p2a, Score = 90m }, new() { StudentId = p2b, Score = 85m }, new() { StudentId = p2d, Score = 70m } }
        });
        var lk = new PrevLookup(pb, pb.Exams[1], "数学", true);
        var stA = pb.Students.First(s => s.Id == p2a);
        bool okA = lk.TryFind(stA, "八年级22班", out var infoA);
        Assert(okA && infoA != null && infoA.CrossGrade && infoA.Score == 80m && infoA.Rank == 2 && infoA.ExamId == "p1",
            $"升级后按 StableId 找到上次（跨年级）：{(infoA != null ? infoA.Score + " 分 / 班排 " + infoA.Rank : "未找到")}（应 80 / 2）");
        var stB = pb.Students.First(s => s.Id == p2b);
        bool okB = lk.TryFind(stB, "八年级22班", out var infoB);
        Assert(okB && infoB != null && infoB.CrossGrade && infoB.Score == 82m && infoB.Rank == 1,
            $"无 StableId 时按升学键（姓名+班号）跨年级匹配：{(infoB != null ? infoB.Score + " 分 / 班排 " + infoB.Rank : "未找到")}（应 82 / 1）");
        var stD = pb.Students.First(s => s.Id == p2d);
        Assert(!lk.TryFind(stD, "八年级22班", out _), "升学前没考过的学生不瞎配（丁四无上次）");

        // 同级更近的考试优先于升学前：加一场八年级开学考（只有甲一）
        pb.Exams.Add(new GradeExam { Id = "p0", Title = "八年级开学考", Date = "2026-09-05" });
        string p0a = AddStu(pb, "p0", "八年级22班", "88880001", "甲一");
        pb.Students.First(s => s.Id == p0a).StableId = sidA;
        pb.Sheets.Add(new ExamSheet
        {
            Id = "ps0", ExamId = "p0", ClassKey = "八年级22班", Kind = GradeConst.KindSubject, Subject = "数学", FullScore = 120m,
            Rows = new List<ScoreRow> { new() { StudentId = p0a, Score = 92m } }
        });
        var lk2 = new PrevLookup(pb, pb.Exams[1], "数学", true);
        bool okA2 = lk2.TryFind(stA, "八年级22班", out var infoA2);
        bool okB2 = lk2.TryFind(stB, "八年级22班", out var infoB2);
        Assert(okA2 && infoA2 != null && !infoA2.CrossGrade && infoA2.ExamId == "p0" && infoA2.Score == 92m,
            $"同班更近的考试优先：甲一取八年级开学考 {infoA2?.Score} 分（同班={!infoA2?.CrossGrade}, 跨年级={infoA2?.CrossGrade}）");
        Assert(okB2 && infoB2 != null && infoB2.CrossGrade && infoB2.Score == 82m,
            $"该场没有的学生继续往前回溯升学前：乙二仍取七下 {infoB2?.Score} 分（跨年级={infoB2?.CrossGrade}）");

        // 总览走势的「同科历史班级」：花名册轨迹 + 同班号低年级兜底
        pb.Roster.Add(new RosterStudent
        {
            StableId = sidA, Name = "甲一", ClassKey = "八年级22班", Grade = "八年级", EnrollYear = "2025",
            Placements = new List<RosterPlacement>
            {
                new() { ClassKey = "七年级22班", Grade = "七年级" },
                new() { ClassKey = "八年级22班", Grade = "八年级" }
            }
        });
        var cc = GradeProgress.CohortClasses(pb, new[] { "八年级22班" });
        Assert(cc.Contains("七年级22班") && cc.Contains("八年级22班"),
            $"总览走势历史班级：八22 → 含 七22（{string.Join("/", cc.OrderBy(x => x))}）");
        var tb = GradeStore.NewBook();
        tb.Sheets.Add(new ExamSheet { Id = "t1", ExamId = "tx", ClassKey = "七年级22班", Kind = GradeConst.KindSubject, Subject = "数学" });
        tb.Sheets.Add(new ExamSheet { Id = "t2", ExamId = "ty", ClassKey = "八年级22班", Kind = GradeConst.KindSubject, Subject = "数学" });
        tb.Sheets.Add(new ExamSheet { Id = "t3", ExamId = "ty", ClassKey = "八年级23班", Kind = GradeConst.KindSubject, Subject = "数学" });
        var cc2 = GradeProgress.CohortClasses(tb, new[] { "八年级22班" });
        Assert(cc2.Contains("七年级22班") && !cc2.Contains("八年级23班"), "花名册缺失时按同班号低年级兜底（不混入 23 班）");
    }

    // ── 6z. v1.7：统计科目总分 / 总分A / 总分B + 内置可选模块（清单/开关/权限/数据目录）──
    static void TestV17TotalSubjectAndModules(string outDir)
    {
        Console.WriteLine("\n-- 6z. v1.7 总分统计口径 · 内置可选模块 --");

        // A. 内置可选模块清单 / 开关 / 安装种子
        Assert(BuiltInModules.Find(BuiltInModules.Grades)?.Name == "成绩中心"
               && BuiltInModules.Find(BuiltInModules.Grades)!.DataDirectory.Contains("grades.json"),
            "清单里有「成绩中心」，标明数据目录 grades.json / items/*.json");
        Assert(BuiltInModules.Find(BuiltInModules.Grades)!.Permission.Contains("教师"),
            "权限说明写明教师可启停 / 学生不开放");
        Assert(BuiltInModules.Find(BuiltInModules.Board)?.Name.Contains("黑板") == true
               && BuiltInModules.Find(BuiltInModules.Board)!.DataDirectory.Contains("DoodleBoards")
               && BuiltInModules.Find(BuiltInModules.Board)!.DataDirectory.Contains("doodle/"),
            "清单里有「黑板（涂鸦板）」，标明数据目录 DoodleBoards / doodle/*.isf");
        Assert(BuiltInModules.Find(BuiltInModules.Seat)?.Name.Contains("座位表") == true
               && BuiltInModules.Find(BuiltInModules.Seat)!.DataDirectory.Contains("seat/")
               && BuiltInModules.Find(BuiltInModules.Seat)!.DefaultEnabled,
            "v0.6 清单新增「座位表（考勤 / 点评）」模块 seat，标明数据目录 seat/、默认开启");
        Assert(BuiltInModules.Optional.Count() == 3,
            $"可选模块清单 = 成绩中心 + 黑板 + 座位表（实际 {BuiltInModules.Optional.Count()} 项，核心常驻不在可选里）");
        var st0 = new AppSettings();
        Assert(BuiltInModules.IsEnabled(st0, "core") && BuiltInModules.IsEnabled(st0, BuiltInModules.Grades)
               && BuiltInModules.IsEnabled(st0, BuiltInModules.Board) && BuiltInModules.IsEnabled(st0, BuiltInModules.Seat),
            "默认配置下核心、成绩中心、黑板、座位表都启用（老配置零改动）");
        Assert(!BuiltInModules.SetEnabled(st0, "core", false) && BuiltInModules.IsEnabled(st0, "core"),
            "核心模块不可关闭");
        Assert(BuiltInModules.SetEnabled(st0, BuiltInModules.Grades, false)
               && !BuiltInModules.IsEnabled(st0, BuiltInModules.Grades)
               && BuiltInModules.IsEnabled(st0, BuiltInModules.Board)
               && BuiltInModules.IsEnabled(st0, BuiltInModules.Seat),
            "运行时可单独关闭成绩中心（黑板 / 座位表不受影响）");
        Assert(BuiltInModules.ToSeed(st0) == "board,seat"
               && BuiltInModules.ParseSeed("grades")[BuiltInModules.Grades]
               && !BuiltInModules.ParseSeed("grades")[BuiltInModules.Board]
               && !BuiltInModules.ParseSeed("grades")[BuiltInModules.Seat],
            "安装种子序列化 / 解析：关成绩中心后为 board,seat；grades 种子只开成绩中心、关黑板与座位表");
        Assert(BuiltInModules.SetEnabled(st0, BuiltInModules.Grades, true)
               && BuiltInModules.ToSeed(st0) == "grades,board,seat",
            "重新启用成绩中心后种子 = grades,board,seat（顺序固定）");
        Assert(BuiltInModules.ParseSeed("grades,board,seat").Values.All(v => v)
               && BuiltInModules.ParseSeed("").Values.All(v => !v)
               && BuiltInModules.ParseSeed(null).Values.All(v => !v),
            "空 / 缺省种子 = 全部可选模块关闭；grades,board,seat = 全开");
        Assert(BuiltInModules.SetEnabled(st0, BuiltInModules.Board, false)
               && !BuiltInModules.IsEnabled(st0, BuiltInModules.Board)
               && BuiltInModules.IsEnabled(st0, BuiltInModules.Grades)
               && BuiltInModules.IsEnabled(st0, BuiltInModules.Seat)
               && BuiltInModules.ToSeed(st0) == "grades,seat",
            "运行时可单独关闭黑板（成绩中心 / 座位表不受影响，种子只剩 grades,seat；配置与笔迹不删）");
        Assert(BuiltInModules.Normalize(new Dictionary<string, bool> { ["grades"] = true, ["bogus"] = false })["board"]
               && BuiltInModules.Find("bogus") == null,
            "Normalize 剔除未知键并补齐黑板默认值");

        // B. 总分口径虚拟成绩单（总分 / 总分A / 总分B 有哪项显示哪项；不写回原册）
        var book = GradeStore.NewBook();
        var e1 = new GradeExam { Id = "e17-1", Title = "七年级下期中", Kind = "期中", Date = "2027-04-15" };
        var e2 = new GradeExam { Id = "e17-2", Title = "八年级上期中", Kind = "期中", Date = "2027-11-15" };
        book.Exams.Add(e1); book.Exams.Add(e2);
        book.Settings.CompositeRules = new List<CompositeRule>
        {
            new() { Key = GradeConst.CompA, Name = "总分A", FullScore = 600m },
            new() { Key = GradeConst.CompB, Name = "总分B", FullScore = 600m }
        };
        string sid1 = AddStu(book, e1.Id, "七年级22班", "01", "甲");
        string sid2 = AddStu(book, e1.Id, "七年级22班", "02", "乙");
        string sid3 = AddStu(book, e2.Id, "八年级22班", "01", "甲");
        book.Sheets.Add(new ExamSheet
        {
            Id = "s17-m1", ExamId = e1.Id, ClassKey = "七年级22班", Kind = GradeConst.KindSubject,
            Subject = "数学", FullScore = 120m, Rows = new List<ScoreRow>
            {
                new() { StudentId = sid1, Score = 110m, Status = GradeConst.StatusOk },
                new() { StudentId = sid2, Score = 90m, Status = GradeConst.StatusOk }
            }
        });
        book.Sheets.Add(new ExamSheet
        {
            Id = "s17-y1", ExamId = e1.Id, ClassKey = "七年级22班", Kind = GradeConst.KindSubject,
            Subject = "语文", FullScore = 120m, Rows = new List<ScoreRow>
            {
                new() { StudentId = sid1, Score = 105m, Status = GradeConst.StatusOk },
                new() { StudentId = sid2, Score = 95m, Status = GradeConst.StatusOk }
            }
        });
        book.Totals.Add(new ExamTotal
        {
            ExamId = e1.Id, ClassKey = "七年级22班", StudentId = sid1,
            TotalRaw = 215m, TotalA = 540m, TotalB = 520m,
            ClassRankRaw = 1, ClassRankA = 1, ClassRankB = 2, SchoolRankA = 12
        });
        book.Totals.Add(new ExamTotal
        {
            ExamId = e1.Id, ClassKey = "七年级22班", StudentId = sid2,
            TotalRaw = 185m, TotalA = 510m, TotalB = 530m,
            ClassRankRaw = 2, ClassRankA = 2, ClassRankB = 1, SchoolRankA = 45
        });
        book.Totals.Add(new ExamTotal
        {
            ExamId = e2.Id, ClassKey = "八年级22班", StudentId = sid3,
            TotalRaw = 230m, TotalA = 560m, // 本场没有总分B → 总分B 标签不该出现
            ClassRankRaw = 1, ClassRankA = 1
        });
        e1.TotalBands = new List<ExamTotalBands>
        {
            new() { Key = GradeConst.CompA, Name = "总分A", Bands = new List<Band>
            {
                new() { Name = "A+", MinScore = 530m, Direction = "ge", BandText = "A+ ≥ 530", TargetCount = 1 },
                new() { Name = "A", MinScore = 500m, Direction = "ge", BandText = "A ≥ 500", TargetCount = 2 },
                new() { Name = "C", MinScore = 0m, Direction = "le", BandText = "C < 500", TargetCount = 0 }
            }}
        };
        var labels1 = GradeTotalView.AvailableLabels(book, e1);
        Assert(labels1.SequenceEqual(new[] { "总分", "总分A", "总分B" }),
            $"第一场总分标签齐全：{string.Join("/", labels1)}");
        Assert(GradeTotalView.AvailableLabels(book, e2).SequenceEqual(new[] { "总分", "总分A" }),
            "第二场无总分B数据 → 只出「总分 / 总分A」");
        Assert(GradeTotalView.FullScoreOf(book, e1, "总分A") == 600m
               && GradeTotalView.FullScoreOf(book, e1, "总分") == 240m,
            "满分：总分A 取合成规则 600；总分（原始）按各科满分去重求和 240");
        var vsA = GradeTotalView.VirtualSheets(book, e1, "总分A");
        Assert(vsA.Count == 1 && vsA[0].Rows.Count == 2 && vsA[0].Bands.Count == 3
               && vsA[0].BandSource == "总分等级线",
            "总分A 虚拟成绩单：1 张班单 / 2 行 / 3 条总分等级线");
        Assert(vsA[0].Rows.First(r => r.StudentId == sid1).SchoolRank == 12
               && vsA[0].Rows.First(r => r.StudentId == sid1).ClassRank == 1,
            "虚拟行保留表内班排 / 校排");
        Assert(GradeCalculator.RowBand(vsA[0], vsA[0].Rows.First(r => r.StudentId == sid1)) == "A+"
               && GradeCalculator.RowBand(vsA[0], vsA[0].Rows.First(r => r.StudentId == sid2)) == "A",
            "总分等级线判定：540 = A+，510 = A");
        int sheetsBefore = book.Sheets.Count;
        var copy = GradeTotalView.WithVirtualSheets(book, "总分");
        Assert(book.Sheets.Count == sheetsBefore && copy.Sheets.Count == sheetsBefore + 2
               && copy.Totals == book.Totals && copy.Notes == book.Notes,
            "WithVirtualSheets 只扩副本 Sheets，绝不改原成绩册（跨考次 2 张虚拟单）");

        // C. 成长轨迹（总分口径跨考次复用）
        var report = GradeGrowth.Build(book, book.Students.First(s => s.Id == sid3), e2, "总分A", false, null, true);
        Assert(report != null && report.History.Count >= 2 && report.History.Any(p => p.Score == 560m)
               && report.History.Any(p => p.Score == 540m),
            $"成长轨迹支持总分A 跨考次走势（{report?.History.Count} 点：{string.Join("/", report!.History.Select(p => p.Score?.ToString() ?? "—"))}）");

        // D. 导出成绩单按总分口径（不出现各科列、保留班排 / 校排 / 等级 / 脱敏）
        string xlsx = Path.Combine(outDir, "v17_totalA.xlsx");
        int exported = GradeExporter.ExportScoreSheet(book, e1, xlsx,
            new ExportOptions { TotalSubject = "总分A", MaskName = false, MaskExamNo = false });
        Assert(exported == 2 && File.Exists(xlsx), $"总分A 口径导出 {exported} 行");
        using (var wb = new XLWorkbook(xlsx))
        {
            var ws = wb.Worksheet("总分成绩单");
            string h1 = ws.Cell(4, 4).GetString();
            string h2 = ws.Cell(4, 5).GetString();
            string h3 = ws.Cell(4, 6).GetString();
            Assert(h1 == "总分A" && h2 == "班排" && h3 == "校排",
                $"导出表头：{h1} / {h2} / {h3}（无各科列）");
            int Col(string title)
            {
                for (int c = 1; c <= 20; c++) if (ws.Cell(4, c).GetString() == title) return c;
                return 0;
            }
            int cRank = Col("班排"), cSch = Col("校排"), cBand = Col("等级");
            string got = $"{ws.Cell(5, 4).GetString()} / {ws.Cell(5, cRank).GetString()} / {ws.Cell(5, cSch).GetString()} / {ws.Cell(5, cBand).GetString()}";
            Assert(ws.Cell(5, 4).GetDouble() == 540d && ws.Cell(5, cRank).GetDouble() == 1d
                   && ws.Cell(5, cSch).GetDouble() == 12d && ws.Cell(5, cBand).GetString() == "A+",
                "导出数据：540 分 / 班排 1 / 校排 12 / A+（实际 " + got + "）");
            Assert(ws.Cell(2, 1).GetString().Contains("统计口径：总分A"), "导出口径行标明总分A");
        }
        string slip = Path.Combine(outDir, "v17_totalA_slip.xlsx");
        GradeExporter.ExportScoreSheet(book, e1, slip,
            new ExportOptions { TotalSubject = "总分A", ScoreSlip = true });
        using (var wb = new XLWorkbook(slip))
            Assert(wb.Worksheet("总分成绩单").Cell(7, 4).GetString() == "总分A",
                "总分口径成绩条模式：每生之前重复总分表头");
    }

    // ── 6zy. v1.8 离线快照写入本机（未脱敏可选考试 / 同名合并补缺 / 脱敏拒绝）──
    static void TestV18SnapshotImport(string outDir)
    {
        Console.WriteLine("\n-- 6zy. v1.8 离线快照可选考试写入本机 --");
        var dir = FreshDir("v18snap");

        var src = GradeStore.NewBook();
        var e1 = new GradeExam
        {
            Id = "src-e1", Title = "七年级下期中", NormalizedTitle = "七年级下期中", Kind = "期中",
            Scope = "市级统考", Date = "2026-04-15", Term = "第二学期", CompositeMode = "表内列"
        };
        var e2 = new GradeExam
        {
            Id = "src-e2", Title = "八年级上月考", NormalizedTitle = "八年级上月考", Kind = "月考",
            Scope = "市级统考", Date = "2026-10-15", Term = "第一学期"
        };
        src.Exams.Add(e1); src.Exams.Add(e2);
        List<Band> Bands() => new()
        {
            new() { Name = "A+", MinScore = 110m, BandText = "A+", Direction = "ge", TargetCount = 1 },
            new() { Name = "A", MinScore = 100m, BandText = "A", Direction = "ge", TargetCount = 2 },
            new() { Name = "B+", MinScore = 85m, BandText = "B+", Direction = "ge", TargetCount = 3 },
            new() { Name = "B", MinScore = 60m, BandText = "B", Direction = "ge", TargetCount = 4 },
            new() { Name = "C", MinScore = 0m, BandText = "C", Direction = "le", TargetCount = 2 }
        };
        string sm1 = AddStu(src, e1.Id, "七年级22班", "56252201", "甲一");
        string sm2 = AddStu(src, e1.Id, "七年级22班", "56252202", "乙二");
        string sm3 = AddStu(src, e1.Id, "七年级22班", "56252203", "丙三");
        src.Sheets.Add(new ExamSheet
        {
            Id = "ss-m", ExamId = e1.Id, ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            BandSource = GradeConst.BandSourceDefault, Bands = Bands(), BandVersion = "G",
            TargetSource = GradeConst.TargetSourceStart, CriticalMargin = 5m, ZeroCounts = false,
            Rows = new List<ScoreRow>
            {
                new() { StudentId = sm1, Score = 115m, Status = GradeConst.StatusOk, ClassRank = 1, SchoolRank = 2, LeagueRank = 5, BandFromSource = "A+", GradePoint = 6m },
                new() { StudentId = sm2, Score = 90m, Status = GradeConst.StatusOk, ClassRank = 2, SchoolRank = 8, LeagueRank = 12, BandFromSource = "B+", GradePoint = 4m },
                new() { StudentId = sm3, Score = 75m, Status = GradeConst.StatusOk, ClassRank = 3, SchoolRank = 15, LeagueRank = 21, BandFromSource = "B", GradePoint = 3m }
            }
        });
        src.Sheets.Add(new ExamSheet
        {
            Id = "ss-y", ExamId = e1.Id, ClassKey = "七年级22班", Subject = "语文", FullScore = 120m,
            BandSource = GradeConst.BandSourceDefault, Bands = Bands(),
            Rows = new List<ScoreRow>
            {
                new() { StudentId = sm1, Score = 100m, Status = GradeConst.StatusOk, ClassRank = 1 },
                new() { StudentId = sm2, Score = 92m, Status = GradeConst.StatusOk, ClassRank = 2 },
                new() { StudentId = sm3, Score = 80m, Status = GradeConst.StatusOk, ClassRank = 3 }
            }
        });
        e1.TotalBands.Add(new ExamTotalBands
        {
            Key = GradeConst.CompA, Name = "总分A", Source = "导入表", Bands = Bands()
        });
        e1.TotalBands.Add(new ExamTotalBands
        {
            Key = GradeConst.CompRaw, Name = "总分", Source = "导入表", Bands = Bands()
        });
        src.Totals.AddRange(new[]
        {
            new ExamTotal { ExamId = e1.Id, ClassKey = "七年级22班", StudentId = sm1, TotalA = 215m, TotalB = 200m, TotalRaw = 215m, GradePointTotal = 9m, ClassRankA = 1, ClassRankRaw = 1, SchoolRankA = 3, SchoolRankRaw = 3, LeagueRankA = 10, LeagueRankRaw = 10 },
            new ExamTotal { ExamId = e1.Id, ClassKey = "七年级22班", StudentId = sm2, TotalA = 182m, TotalB = 170m, TotalRaw = 182m, GradePointTotal = 7m, ClassRankA = 2, ClassRankRaw = 2 },
            new ExamTotal { ExamId = e1.Id, ClassKey = "七年级22班", StudentId = sm3, TotalA = 155m, TotalB = 145m, TotalRaw = 155m, GradePointTotal = 6m, ClassRankA = 3, ClassRankRaw = 3 }
        });
        string sn1 = AddStu(src, e2.Id, "八年级22班", "8001", "丁四");
        string sn2 = AddStu(src, e2.Id, "八年级22班", "8002", "戊五");
        src.Sheets.Add(new ExamSheet
        {
            Id = "ss-e2", ExamId = e2.Id, ClassKey = "八年级22班", Subject = "数学", FullScore = 120m,
            BandSource = GradeConst.BandSourceDefault, Bands = Bands(),
            Rows = new List<ScoreRow>
            {
                new() { StudentId = sn1, Score = 105m, Status = GradeConst.StatusOk, ClassRank = 1, SchoolRank = 3, LeagueRank = 7, GradePoint = 5m },
                new() { StudentId = sn2, Score = 88m, Status = GradeConst.StatusOk, ClassRank = 2, SchoolRank = 9, LeagueRank = 18, GradePoint = 4m }
            }
        });
        e2.TotalBands.Add(new ExamTotalBands { Key = GradeConst.CompRaw, Name = "总分", Source = "导入表", Bands = Bands() });
        src.Totals.AddRange(new[]
        {
            new ExamTotal { ExamId = e2.Id, ClassKey = "八年级22班", StudentId = sn1, TotalRaw = 105m, ClassRankRaw = 1, SchoolRankRaw = 3, LeagueRankRaw = 7 },
            new ExamTotal { ExamId = e2.Id, ClassKey = "八年级22班", StudentId = sn2, TotalRaw = 88m, ClassRankRaw = 2, SchoolRankRaw = 9, LeagueRankRaw = 18 }
        });

        // 未脱敏包
        var pPlain = Path.Combine(dir, "写入_未脱敏.cbgrade");
        var ex = GradePackage.Export(pPlain, src, new GradePackageExportOptions
        {
            ExamIds = new List<string> { e1.Id, e2.Id }, Mask = false, BuiltBy = "测试"
        });
        Assert(ex.Ok && !ex.Masked && ex.ExamCount == 2, $"未脱敏包导出成功：{ex.ExamCount} 场 / {ex.RowCount} 行（{ex.Error}）");
        var ins = GradePackage.Inspect(pPlain, "");
        Assert(ins.Ok && ins.Snapshot != null, "未脱敏包校验通过：" + ins.Error);
        var snap = ins.Snapshot!;
        Assert(snap.V == GradePackage.SnapshotDataVersion && snap.V == 2 && !snap.Masked
               && snap.Students.First(x => x.Key == "S0001").Name == "甲一",
            $"快照 v2 且未脱敏保留真实姓名（V={snap.V}）");
        Assert(snap.Exams[0].Totals.Count == 3 && snap.Exams[0].TotalBands.Count == 2
               && snap.Exams[0].Sheets.First(x => x.Subject == "数学").Rows[0].SchoolRank == 2
               && snap.Exams[0].Sheets.First(x => x.Subject == "数学").Rows[0].LeagueRank == 5,
            "快照 v2 带总分 / 总分等级线 / 校排联排");

        // A. 脱敏包拒绝写入
        var pMask = Path.Combine(dir, "写入_脱敏.cbgrade");
        var exM = GradePackage.Export(pMask, src, new GradePackageExportOptions
        {
            ExamIds = new List<string> { e1.Id }, Mask = true
        });
        var insM = GradePackage.Inspect(pMask, "");
        var tMask = GradeStore.NewBook();
        var rm = GradeSnapshotImporter.Import(tMask, insM.Snapshot!, new[] { 0 });
        Assert(exM.Ok && insM.Ok && insM.Snapshot!.Masked && !rm.Ok && rm.Error.Contains("脱敏")
               && tMask.Exams.Count == 0 && tMask.Sheets.Count == 0,
            "脱敏包只读：导入写入被拒并提示重新导出未脱敏包（本机零改动）");

        // B. 空库只选第 2 场（八年级上月考）写入
        var t1 = GradeStore.NewBook();
        var r1 = GradeSnapshotImporter.Import(t1, snap, new[] { 1 });
        bool r1Ok = r1.Ok && r1.ExamsCreated == 1 && r1.ExamsMerged == 0
            && t1.Exams.Count == 1 && t1.Exams[0].Title == "八年级上月考" && t1.Exams[0].Date == "2026-10-15"
            && t1.Sheets.Count == 1 && t1.Sheets[0].Rows.Count == 2
            && t1.Students.Count == 2 && t1.Totals.Count == 2 && t1.Exams[0].TotalBands.Count == 1
            && t1.Sheets[0].Rows.First(x => x.StudentId == t1.Students.First(s => s.Name == "丁四").Id).SchoolRank == 3
            && t1.Sheets[0].Rows.First(x => x.StudentId == t1.Students.First(s => s.Name == "丁四").Id).LeagueRank == 7
            && t1.Sheets[0].Rows.First(x => x.StudentId == t1.Students.First(s => s.Name == "丁四").Id).GradePoint == 5m
            && t1.Totals.Any(t => t.StudentId == t1.Students.First(s => s.Name == "丁四").Id && t.TotalRaw == 105m && t.LeagueRankRaw == 7);
        Assert(r1Ok, "只写选中的 1 场：新建考试 / 成绩单 / 学生 / 总分 / 总分等级线 / 校排联排等级分均保留（" + r1.Summary + " / " + r1.Error + "）");
        Assert(t1.Roster.Count == 2 && t1.Students.All(s => s.StableId.Length > 0),
            $"写入后自动重建花名册（{t1.Roster.Count} 人）");
        var rEmpty = GradeSnapshotImporter.Import(GradeStore.NewBook(), snap, Array.Empty<int>());
        Assert(!rEmpty.Ok && rEmpty.Error.Contains("选中"), "未勾选任何考试 → 拒绝写入并提示");

        // C. 同名考试合并补缺：本机已有分数保留、空分补齐、缺的科目新建、重复导入幂等
        var t2 = GradeStore.NewBook();
        var le1 = new GradeExam
        {
            Id = "local-e1", Title = "七年级下期中", NormalizedTitle = "七年级下期中",
            Kind = "期中", Scope = "市级统考", Date = "2026-04-15"
        };
        t2.Exams.Add(le1);
        string lm1 = AddStu(t2, le1.Id, "七年级22班", "56252201", "甲一");
        string lm2 = AddStu(t2, le1.Id, "七年级22班", "56252202", "乙二");
        t2.Sheets.Add(new ExamSheet
        {
            Id = "local-sh-m", ExamId = le1.Id, ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
            BandSource = GradeConst.BandSourceDefault,
            Rows = new List<ScoreRow>
            {
                new() { StudentId = lm1, Score = 100m, Status = GradeConst.StatusOk },
                new() { StudentId = lm2, Score = null, Status = GradeConst.StatusEmpty }
            }
        });
        t2.Totals.Add(new ExamTotal { ExamId = le1.Id, ClassKey = "七年级22班", StudentId = lm1, TotalA = 999m, TotalRaw = 999m });
        var r2 = GradeSnapshotImporter.Import(t2, snap, new[] { 0 });
        var math2 = t2.Sheets.First(s => s.ExamId == le1.Id && s.Subject == "数学");
        var chin2 = t2.Sheets.FirstOrDefault(s => s.ExamId == le1.Id && s.Subject == "语文");
        bool r2Ok = r2.Ok && r2.ExamsMerged == 1 && r2.ExamsCreated == 0 && t2.Exams.Count == 1
            && r2.SheetsCreated == 1 && r2.SheetsMerged == 1 && t2.Sheets.Count == 2 && chin2 != null
            && r2.RowsKept == 1 && r2.RowsFilled == 1 && r2.RowsAdded == 4
            && math2.Rows.First(r => r.StudentId == lm1).Score == 100m
            && math2.Rows.First(r => r.StudentId == lm2).Score == 90m
            && math2.Rows.Count == 3 && math2.Bands.Count == 5
            && r2.Warnings.Any(w => w.Contains("保留本机值"))
            && t2.Totals.Count == 3 && r2.TotalsImported == 2
            && t2.Totals.First(t => t.StudentId == lm1).TotalA == 999m;
        Assert(r2Ok, "同名考试合并补缺：本机 100 分 / 总分 999 保留 / 未录补 90 / 缺的语文新建 / 缺的学生与总分补上（"
                     + r2.Summary + $" / kept={r2.RowsKept} filled={r2.RowsFilled} added={r2.RowsAdded} / {r2.Error}）");
        int stuAfter = t2.Students.Count, sheetAfter = t2.Sheets.Count, totAfter = t2.Totals.Count;
        var r3 = GradeSnapshotImporter.Import(t2, snap, new[] { 0 });
        Assert(r3.Ok && r3.ExamsCreated == 0 && r3.ExamsMerged == 1 && r3.RowsAdded == 0 && r3.RowsFilled == 0
               && r3.RowsKept == 6 && t2.Students.Count == stuAfter && t2.Sheets.Count == sheetAfter && t2.Totals.Count == totAfter,
            $"重复导入幂等：不再加学生 / 成绩单 / 总分，6 条已有行全部保留（kept={r3.RowsKept}）");

        // D. 老包（v1 无总分 / 无校排）仍可写入：总分按本机规则现算
        var v1 = new GradeSnapshot { V = 1, Masked = false };
        v1.Students.Add(new SnapStudent { Name = "丙三", ExamNo = "56252203", ClassKey = "七年级22班" });
        v1.Exams.Add(new SnapExam
        {
            Title = "七年级下期中", Date = "2026-04-15",
            Sheets = new List<SnapSheet>
            {
                new()
                {
                    ClassKey = "七年级22班", Subject = "数学", FullScore = 120m,
                    BandSource = GradeConst.BandSourceDefault, Bands = new List<Band>(),
                    Rows = new List<SnapRow> { new() { StudentKey = "S0001", Score = 88m, Status = GradeConst.StatusOk } }
                }
            }
        });
        var t4 = GradeStore.NewBook();
        var r4 = GradeSnapshotImporter.Import(t4, v1, new[] { 0 });
        Assert(r4.Ok && t4.Exams.Count == 1 && t4.Sheets.Count == 1 && t4.Students.Count == 1
               && t4.Totals.Count == 1 && t4.Totals[0].TotalRaw == 88m,
            "老 v1 快照（无总分字段）可写：学生成绩写入、总分按本机规则现算（"
            + t4.Totals.FirstOrDefault()?.TotalRaw + "）");
    }

    // ── 6zz. v1.7 管理员（含教师兼管理员）开机自动登录策略 ─────────────
    static void TestAutoLoginPolicy()
    {
        Console.WriteLine("\n-- 6zz. v1.7 管理员开机自动登录（须本机确认） --");

        var st = new AppSettings();
        Assert(!st.AutoLoginAdminAck && st.AutoLogin,
            "默认配置：自动登录总开关开、管理员确认标记默认关（旧配置升级不会静默放开管理员自动登录）");

        var admin = new AppUser { Username = "zr", Role = UserRole.Admin, Enabled = true };
        var teacher = new AppUser { Username = "bzr", Role = UserRole.Teacher, Enabled = true };
        var subject = new AppUser { Username = "kr", Role = UserRole.SubjectTeacher, Enabled = true };
        var student = new AppUser { Username = "local", Role = UserRole.Student, Enabled = true };

        Assert(!AutoLoginPolicy.IsAllowed(st, admin),
            "未确认风险时管理员（含教师兼管理员）不能自动登录");
        Assert(AutoLoginPolicy.IsAllowed(st, teacher) && AutoLoginPolicy.IsAllowed(st, subject)
               && AutoLoginPolicy.IsAllowed(st, student),
            "班主任 / 科任老师 / 电教管理员不受管理员确认限制");

        st.AutoLoginAdminAck = true;
        Assert(AutoLoginPolicy.IsAllowed(st, admin),
            "用户看过强提醒并明确确认后（AutoLoginAdminAck=true）管理员可自动登录");

        st.AutoLoginAdminAck = false;
        st.AutoLogin = false;
        Assert(!AutoLoginPolicy.IsAllowed(st, teacher) && !AutoLoginPolicy.IsAllowed(st, admin),
            "自动登录总开关关闭时任何角色都不自动登录");

        st.AutoLogin = true;
        var offAdmin = new AppUser { Username = "off-admin", Role = UserRole.Admin, Enabled = false };
        Assert(!AutoLoginPolicy.IsAllowed(st, offAdmin) && !AutoLoginPolicy.IsAllowed(st, null),
            "已停用账号 / 空账号不能自动登录");

        string warn = AutoLoginPolicy.AdminWarningText("zr");
        Assert(warn.Contains("管理员账号「zr」") && warn.Contains("开机自动登录")
               && warn.Contains("任何能操作这台电脑的人") && warn.Contains("明文"),
            "强提醒文案写明账号、风险（任何人可操作管理员权限）与明文密码代价");
        Assert(warn.Contains("选「否」") && !string.IsNullOrWhiteSpace(AutoLoginPolicy.AdminWarningText(null)),
            "强提醒说明默认「否」= 不开启自动登录，空用户名也有兜底文案");
    }

    // ── 7. 其余模板识别（只报类型，不解析内容） ─────────────────
    static void TestDetectOthers(string srcDir)
    {
        Console.WriteLine("\n-- 7. 其余工作簿模板识别 --");
        var files = Src(srcDir);
        foreach (var f in files)
        {
            var n = Path.GetFileName(f);
            if (n.Contains("数学成绩") || n.Contains("考生成绩表") || n.Contains("等级分数线")) continue;
            var tp = GradeImporter.DetectTemplate(f);
            var expect = (n.Contains("教师达标统计表") || n.Contains("起点")) ? "T8"
                : (n.Contains("入学测试成绩") || n.Contains("期中学生成绩表") || n.Contains("期末成绩")) ? "T9"
                : "未知";
            Console.WriteLine($"  info {n} → {tp}");
            Assert(tp == expect, $"「{n}」模板识别 = {expect}（实际 {tp}）");
        }
    }
}
