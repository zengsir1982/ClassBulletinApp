using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ScheduleCore.Models;
using ScheduleCore.Seat;
using ScheduleCore.Services;

/// <summary>座位表核心规则断言（--seat-check）；只在临时数据目录运行，绝不写穿真机。</summary>
public static class SeatTests
{
    static int _pass, _fail;

    static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine("  OK  " + name); }
        else { _fail++; Console.WriteLine("  FAIL " + name); }
    }

    public static void Run()
    {
        _pass = _fail = 0;
        Console.WriteLine("=== 座位表核心规则断言 ===");

        // 1. 默认布局：8x6=48 槽，8 个 2x3 位置小组
        var layout = SeatService.CreateDefaultLayout();
        Check(layout.Cells.Count == 48, "默认主阵列 48 槽");
        Check(layout.Grouping.Groups.Count == 8 && layout.Grouping.Groups.All(g => g.Slots.Count == 6),
            "默认 8 个 2列×3行 位置小组");

        // 2. 2x4 余排规则：前 4 排 4 个 8 槽组 + 余 2 排 4 个 4 槽组
        var g24 = SeatService.GeneratePositionGroups(layout, "grid2x4");
        Check(g24.Groups.Count == 8 && g24.Groups.Take(4).All(g => g.Slots.Count == 8)
              && g24.Groups.Skip(4).All(g => g.Slots.Count == 4), "2×4 模板余 2 排自动成 4 个 4 槽组");
        Check(g24.Groups.SelectMany(g => g.Slots).Distinct().Count() == 48, "2×4 模板覆盖全部 48 槽无重复");

        // 3. 4x2：整齐 6 组排满 48 槽
        var g42 = SeatService.GeneratePositionGroups(layout, "grid4x2");
        Check(g42.Groups.Count == 6 && g42.Groups.All(g => g.Slots.Count == 8), "4×2 模板整齐 6 个 8 槽组");

        // 4. 整组对调：按座槽逐一交换 vs 只调人不调空位
        var s1 = SeatService.CreateDefaultLayout();
        var aSlots = SeatService.OrderedGroupSlots(s1, s1.Grouping.Groups[0]);
        var bSlots = SeatService.OrderedGroupSlots(s1, s1.Grouping.Groups[1]);
        string[] av = { "A0", null!, "A2", "A3", "A4", "A5" };
        string[] bv = { "B0", "B1", "B2", null!, "B4", "B5" };
        for (int i = 0; i < 6; i++)
        {
            SeatService.SetCellStudent(s1, aSlots[i], av[i]);
            SeatService.SetCellStudent(s1, bSlots[i], bv[i]);
        }
        string err = "";
        SeatService.SetCellStudent(s1, bSlots[5], null);   // B 组少 1 人 → 两组实到人数不同
        Check(!SeatService.TrySwapPositionGroups(s1, "pg1", "pg2", true, out err, apply: false)
              && err.Contains("实到人数不同"), "只调人不调空位：两组实到人数不同时拒绝");
        SeatService.SetCellStudent(s1, bSlots[5], "B5");
        Check(SeatService.TrySwapPositionGroups(s1, "pg1", "pg2", false, out err, apply: true),
            "按座槽逐一交换执行成功");
        Check(SeatService.CellOf(s1, bSlots[0])?.StudentId == "A0" && SeatService.CellOf(s1, aSlots[3])?.StudentId == null,
            "按座槽交换：空位随座槽一起走");
        Check(SeatService.CellOf(s1, aSlots[1])?.StudentId == "B1" && SeatService.CellOf(s1, aSlots[5])?.StudentId == "B5",
            "按座槽交换逐格对应正确");

        // 只调人不调空位：两组均 4 人，空位分布不同（v0.6 §2.4 口径）
        var s2 = SeatService.CreateDefaultLayout();
        string[] av2 = { "A0", null!, "A2", "A3", "A4", null! };
        string[] bv2 = { "B0", "B1", null!, null!, "B4", "B5" };
        for (int i = 0; i < 6; i++)
        {
            SeatService.SetCellStudent(s2, aSlots[i], av2[i]);
            SeatService.SetCellStudent(s2, bSlots[i], bv2[i]);
        }
        Check(SeatService.TrySwapPositionGroups(s2, "pg1", "pg2", true, out err, apply: true),
            "只调人不调空位：实到人数相同可执行");
        Check(SeatService.CellOf(s2, aSlots[1])?.StudentId == null && SeatService.CellOf(s2, aSlots[5])?.StudentId == null
              && SeatService.CellOf(s2, bSlots[2])?.StudentId == null && SeatService.CellOf(s2, bSlots[3])?.StudentId == null,
            "只调人不调空位：两组空位位置保持不动");
        Check(SeatService.CellOf(s2, aSlots[0])?.StudentId == "B0" && SeatService.CellOf(s2, aSlots[2])?.StudentId == "B1"
              && SeatService.CellOf(s2, aSlots[3])?.StudentId == "B4" && SeatService.CellOf(s2, aSlots[4])?.StudentId == "B5"
              && SeatService.CellOf(s2, bSlots[0])?.StudentId == "A0" && SeatService.CellOf(s2, bSlots[1])?.StudentId == "A2"
              && SeatService.CellOf(s2, bSlots[4])?.StudentId == "A3" && SeatService.CellOf(s2, bSlots[5])?.StudentId == "A4",
            "只调人不调空位：对组学生依次填入本组有人槽");

        // 5. 附加座区：不进位置小组，但同步 cells
        var s3 = SeatService.CreateDefaultLayout();
        s3.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1" } });
        s3.ExtraZones.Add(new SeatExtraZone { Id = "pr", Name = "讲台右", Anchor = "podium-right", Slots = new() { "1" } });
        SeatService.SyncExtraZoneCells(s3);
        Check(s3.Cells.Count == 50 && SeatService.CellOf(s3, "ex:pl:1") != null, "附加座 2 席同步进 cells");
        Check(s3.Grouping.Groups.SelectMany(g => g.Slots).All(x => !x.StartsWith("ex:")), "附加座不进位置小组");

        // 6. 名单合并：StableId 主键对齐
        var roster = new SeatRoster { ClassName = "八年级(22)班" };
        roster.Students.Add(new SeatStudent { StudentId = "S01", Name = "张三", StudentNo = "01" });
        roster.Students.Add(new SeatStudent { StudentId = "S02", Name = "李四", StudentNo = "02" });
        var incoming = new[]
        {
            new RosterExchangeStudent { StableId = "S01", Name = "张三", StudentNo = "01" },
            new RosterExchangeStudent { StableId = "S02", Name = "李四改", StudentNo = "02" },
            new RosterExchangeStudent { StableId = "S03", Name = "王五", StudentNo = "03" }
        };
        var (merged, diff) = SeatService.MergeRoster(roster, incoming, "八年级(22)班", "名单.cbroster");
        Check(diff.Added == 1 && diff.Renamed == 1 && diff.Left == 0 && diff.Unchanged == 1,
            $"名单合并差异：{diff.Summary}");
        Check(merged.Students.Count == 3 && merged.Find("S02")?.Name == "李四改", "StableId 对齐改名不串号");
        var (merged2, diff2) = SeatService.MergeRoster(merged, incoming.Take(2), "八年级(22)班", "第二次");
        Check(diff2.Left == 1 && merged2.Find("S03")?.Status == "left", "转出学生保留档案");

        // 7. 座位包：差异预览 + 只覆盖三类数据
        var groups = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        groups.Active!.Groups[0].StudentIds = new() { "S01" };
        SeatService.SetCellStudent(s3, "0", "S01");
        var pkg = SeatService.BuildSeatPackage(merged, s3, groups, "八年级(22)班", "八年级(22)班", "教务");
        pkg.Roster.Students.First(x => x.StudentId == "S02").Name = "李四新";
        var curRoster = new SeatRoster { Students = new() { new SeatStudent { StudentId = "S01", Name = "张三" } } };
        var curSeating = SeatService.CreateDefaultLayout();
        var curGroups = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        var pdiff = SeatService.DiffSeatPackage(curRoster, curSeating, curGroups, pkg);
        Check(pdiff.Added == 2 && pdiff.Renamed == 0 && pdiff.SeatChanged == 1, $"座位包差异：{pdiff.Summary}");
        var att = new AttendanceFile();
        SeatService.ApplySeatPackage(curRoster, curSeating, curGroups, pkg);
        Check(curRoster.Students.Count == 3 && curSeating.Cells.First(c => c.Index == "0").StudentId == "S01",
            "座位包只覆盖 roster / seating / member_groups");
        Check(att.Sessions.Count == 0, "座位包应用器不触碰历史考勤文件");

        // 7.5 按名单顺序一键排座（导入后主流程）
        var ar = new SeatRoster { ClassName = "八年级(22)班" };
        ar.Students.Add(new SeatStudent { StudentId = "A01", Name = "甲", StudentNo = "01" });
        ar.Students.Add(new SeatStudent { StudentId = "A02", Name = "乙", StudentNo = "02" });
        ar.Students.Add(new SeatStudent { StudentId = "A03", Name = "丙", StudentNo = "03" });
        ar.Students.Add(new SeatStudent { StudentId = "A04", Name = "丁", StudentNo = "04", Status = "left" });
        var al = SeatService.CreateDefaultLayout();
        al.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1" } });
        SeatService.SyncExtraZoneCells(al);
        SeatService.SetCellStudent(al, "ex:pl:1", "A03");
        SeatService.SetCellStudent(al, "9", "A01");        // 旧座位应被清空
        var (aPlaced, aUnplaced) = SeatService.AutoArrangeByRosterOrder(ar, al);
        Check(aPlaced == 2 && aUnplaced == 0 && SeatService.StudentAt(al, 0, 0) == "A01"
              && SeatService.StudentAt(al, 0, 1) == "A02" && SeatService.StudentAt(al, 1, 1) == null
              && SeatService.CellOf(al, "ex:pl:1")?.StudentId == "A03",
            "按名单顺序一键排座：主阵列从第 1 排左到右依次落位，清旧主座、保留附加座与转出档案");

        // 7.6 拖拽对调数据层：两人对调 / 挪空位 / 两列 / 两行（位置小组跟座槽不动、附加座不动）
        var dl = SeatService.CreateDefaultLayout();
        SeatService.SetCellStudent(dl, "0", "P1");
        SeatService.SetCellStudent(dl, "1", "P2");
        Check(SeatService.SwapCells(dl, "0", "1", out err)
              && SeatService.CellOf(dl, "0")?.StudentId == "P2" && SeatService.CellOf(dl, "1")?.StudentId == "P1",
            "两人对调：两格学生互换");
        Check(SeatService.SwapCells(dl, "0", "2", out err)
              && SeatService.CellOf(dl, "0")?.StudentId == null && SeatService.CellOf(dl, "2")?.StudentId == "P2",
            "两人对调：拖到空位=挪到空位，原格空出");
        Check(!SeatService.SwapCells(dl, "3", "4", out _) && !SeatService.SwapCells(dl, "0", "0", out _),
            "两人对调：两格都空 / 同一格不执行");

        var colLay = SeatService.CreateDefaultLayout();
        colLay.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1" } });
        SeatService.SyncExtraZoneCells(colLay);
        SeatService.SetCellStudent(colLay, "0", "C01"); SeatService.SetCellStudent(colLay, "8", "C02");
        SeatService.SetCellStudent(colLay, "1", "C03"); SeatService.SetCellStudent(colLay, "9", "C04");
        SeatService.SetCellStudent(colLay, "ex:pl:1", "C99");
        string pgColBefore = string.Join(",", colLay.Grouping.Groups[0].Slots);
        Check(SeatService.SwapColumns(colLay, 0, 1, out err), "两列对调执行成功");
        Check(SeatService.CellOf(colLay, "0")?.StudentId == "C03" && SeatService.CellOf(colLay, "8")?.StudentId == "C04"
              && SeatService.CellOf(colLay, "1")?.StudentId == "C01" && SeatService.CellOf(colLay, "9")?.StudentId == "C02",
            "两列对调：整列逐槽交换");
        Check(SeatService.CellOf(colLay, "ex:pl:1")?.StudentId == "C99", "两列对调：附加座区不参与");
        Check(string.Join(",", colLay.Grouping.Groups[0].Slots) == pgColBefore, "两列对调：位置小组跟座槽不变（只换人）");
        Check(!SeatService.SwapColumns(colLay, 0, 0, out _) && !SeatService.SwapColumns(colLay, 0, 9, out _),
            "两列对调：相同列 / 越界拒绝");

        var rowLay = SeatService.CreateDefaultLayout();
        SeatService.SetCellStudent(rowLay, "0", "R01"); SeatService.SetCellStudent(rowLay, "7", "R02");
        SeatService.SetCellStudent(rowLay, "8", "R03"); SeatService.SetCellStudent(rowLay, "15", "R04");
        string pgRowBefore = string.Join(",", rowLay.Grouping.Groups[0].Slots);
        Check(SeatService.SwapRows(rowLay, 0, 1, out err), "两行对调执行成功");
        Check(SeatService.CellOf(rowLay, "0")?.StudentId == "R03" && SeatService.CellOf(rowLay, "7")?.StudentId == "R04"
              && SeatService.CellOf(rowLay, "8")?.StudentId == "R01" && SeatService.CellOf(rowLay, "15")?.StudentId == "R02",
            "两行对调：整排逐槽交换");
        Check(string.Join(",", rowLay.Grouping.Groups[0].Slots) == pgRowBefore, "两行对调：位置小组跟座槽不变");
        Check(!SeatService.SwapRows(rowLay, 1, 1, out _) && !SeatService.SwapRows(rowLay, 0, 99, out _),
            "两行对调：相同排 / 越界拒绝");

        // 7.7 OCR 预填候选层：按坐标估算格位，只输出候选（不写 seating.json），同格冲突取最近空槽
        var ocrRoster = new SeatRoster();
        ocrRoster.Students.Add(new SeatStudent { StudentId = "O1", Name = "王甲" });
        ocrRoster.Students.Add(new SeatStudent { StudentId = "O2", Name = "李乙" });
        ocrRoster.Students.Add(new SeatStudent { StudentId = "O3", Name = "张丙" });
        var ocrCand = new List<SeatOcrCandidate>
        {
            new() { Text = "王甲", X = 10, Y = 10, Confidence = 0.9, Student = ocrRoster.Students[0], Level = "high" },
            new() { Text = "李乙", X = 500, Y = 10, Confidence = 0.9, Student = ocrRoster.Students[1], Level = "high" },
            new() { Text = "张丙", X = 10, Y = 400, Confidence = 0.6, Student = ocrRoster.Students[2], Level = "mid" },
        };
        var ocrMapped = SeatOcrConfigStore.BuildPrefill(ocrCand, 6, 8);
        Check(ocrMapped.Count == 3 && ocrMapped.Select(m => m.CellIndex).Distinct().Count() == 3,
            "OCR 预填映射：3 条候选各占不同格");
        Check(ocrMapped.First(m => m.StudentId == "O1").CellIndex == "0"
              && ocrMapped.First(m => m.StudentId == "O2").CellIndex == "7"
              && ocrMapped.First(m => m.StudentId == "O3").CellIndex == "40",
            "OCR 预填映射：按相对坐标映射到第 1/6 排、第 1/8 列");
        var ocrDup = new List<SeatOcrCandidate>
        {
            new() { Text = "王甲", X = 10, Y = 10, Student = ocrRoster.Students[0], Level = "high" },
            new() { Text = "李乙", X = 10, Y = 10, Student = ocrRoster.Students[1], Level = "high" },
        };
        var ocrMapped2 = SeatOcrConfigStore.BuildPrefill(ocrDup, 6, 8);
        Check(ocrMapped2.Count == 2 && ocrMapped2.Select(m => m.CellIndex).Distinct().Count() == 2,
            "OCR 预填映射：同格冲突自动取最近空槽");

        // 8. 记录人：课表当节老师 + 当日调代课 + 手改仅本节
        var sf = new ScheduleFile();
        var cls = new ClassSchedule { ClassName = "八年级(22)班" };
        cls.Data[0] = new Dictionary<int, List<Lesson>>
        {
            [1] = new() { new Lesson { Period = 1, Subject = "数学", Teacher = "李老师", Week = 0 } }
        };
        sf.Classes.Add(cls);
        var mon = new DateTime(2026, 12, 21);   // 周一
        var rec = SeatService.ResolveRecorder(mon, 1, "八年级(22)班", sf, null);
        Check(rec.Name == "李老师" && rec.Source == "timetable", "默认记录人取课表当节老师");
        var ov = new LessonOverride
        {
            ClassName = "八年级(22)班", DayIdx = 0, Period = 1, Teacher = "王老师",
            ValidFrom = new DateOnly(2026, 12, 21), ValidTo = new DateOnly(2026, 12, 21), Type = "代"
        };
        var rec2 = SeatService.ResolveRecorder(mon, 1, "八年级(22)班", sf, new[] { ov });
        Check(rec2.Name == "王老师", "当日调代课覆盖记录人");
        Check(SeatService.ResolveRecorder(mon.AddDays(7), 1, "八年级(22)班", sf, new[] { ov }).Name == "李老师",
            "调代课过期后回归原任课老师");
        var af = new AttendanceFile();
        SeatService.SetManualRecorder(af, mon, 1, new SeatRecorder { Name = "张老师", Source = "manual" });
        Check(af.Find(SeatService.SessionKey(mon, 1))?.CurrentRecorder.Name == "张老师"
              && af.Find(SeatService.SessionKey(mon, 2)) == null, "手改记录人只对当前节次生效");

        // 9. 考勤修订 + 点评 + 小组得分
        var sess = SeatService.GetOrCreateSession(af, mon, 1, rec2);
        SeatService.SetAttendanceStatus(af, sess, "S01", "leave", rec2, "病假");
        SeatService.SetAttendanceStatus(af, sess, "S01", "present", rec2, "销假");
        Check(sess.Records["S01"].Revisions.Count == 2 && sess.Records["S01"].Status == "present",
            "考勤修改写修订留痕");

        var rvf = new ReviewsFile();
        SeatService.AddReview(rvf, sess, "S01", "praise", "主动发言", "", rec2, null, "manual");
        SeatService.AddReview(rvf, sess, "S01", "reminder", "走神", "", rec2, null, "manual");
        var st = SeatStore.LoadSettings();
        var scores = SeatService.ComputeGroupScores(groups, rvf, st);
        Check(scores.First().Score == 0 && scores.First().Praise == 1 && scores.First().Remind == 1,
            "小组点评得分默认 表扬+1/提醒-1");
        st.RemindWeight = 0;
        // r348：默认分存于当前评价方案（旧字段 RemindWeight 为镜像）；直接改旧字段不再影响计分，改方案默认分
        SeatService.EnsureActiveReviewScheme(st, false).RemindWeight = 0;
        Check(SeatService.ComputeGroupScores(groups, rvf, st).First().Score == 1, "提醒权重可设为 0");
        Check(SeatService.TodayPraise(rvf, DateTime.Today, st).Count == 1, "展示默认只取今日表扬");

        // 10. 随机池：排除请假/缺勤/固定不抽/本轮已抽
        var r = new SeatRoster();
        for (int i = 1; i <= 10; i++) r.Students.Add(new SeatStudent { StudentId = $"S{i:00}", Name = $"学生{i}" });
        var l = SeatService.CreateDefaultLayout();
        for (int i = 0; i < 10; i++) SeatService.SetCellStudent(l, SeatService.MainCellIndex(i / 8, i % 8), $"S{i + 1:00}");
        l.FixedNotDrawn.Add("S10");
        var s = SeatService.GetOrCreateSession(af, mon, 1, rec2);
        SeatService.SetAttendanceStatus(af, s, "S09", "absent", rec2);
        var df = new DrawFile();
        var pool = SeatService.DrawPoolWithGroups(r, l, groups, s, df, st);
        Check(pool.Count == 8 && !pool.Contains("S09") && !pool.Contains("S10"),
            "随机池排除请假/缺勤与固定不抽");
        var batch = SeatService.DrawBatch(r, l, groups, s, df, st, 3, rec2, "all", new Random(42));
        Check(batch != null && batch.StudentIds.Count == 3 && batch.Recorder.Name == rec2.Name,
            "随机抽 3 人并记记录人快照");
        Check(SeatService.DrawPoolWithGroups(r, l, groups, s, df, st).Count == 5,
            "默认本轮不重复：已抽 3 人移出池");
        SeatService.ResetRound(df);
        Check(SeatService.DrawPoolWithGroups(r, l, groups, s, df, st).Count == 8, "重置本轮恢复全部可选");

        // 11. 导出 CSV 列头
        string csv = SeatService.ExportSessionCsv(r, s);
        Check(csv.StartsWith("学号,姓名,状态,记录人,课表任课老师,是否手改"), "本节考勤导出列完整");
        string dayCsv = SeatService.ExportDayCsv(r, af, mon);
        Check(dayCsv.StartsWith("学号,姓名,第 ") && dayCsv.Contains("本节记录人"), "全天考勤导出列完整");
        string rcsv = SeatService.ExportReviewsCsv(r, rvf);
        Check(rcsv.StartsWith("学号,姓名,点评类型,标签,内容,记录人,课表任课老师,是否手改,时间"), "点评汇总导出列完整");

        // 12. SeatStore 持久化 + 备份/撤销（隔离临时目录）
        string temp = Path.Combine(Path.GetTempPath(), "cb-seat-test-" + Guid.NewGuid().ToString("N"));
        bool oldPersist = Store.EnablePersistence;
        try
        {
            Store.SetAppDir(temp);
            Store.EnablePersistence = true;
            Store.SuppressWrites = false;
            var sr = new SeatRoster { ClassName = "八年级(22)班" };
            sr.Students.Add(new SeatStudent { StudentId = "S01", Name = "张三" });
            Check(SeatStore.SaveRoster(sr) && SeatStore.LoadRoster().Students.Count == 1, "SeatStore 原子写与回读");
            string bk = SeatStore.Backup("测试备份");
            Check(bk.Length > 0 && SeatStore.BackupNames().Contains(bk), "SeatStore 备份轮转");
            sr.Students.Clear();
            SeatStore.SaveRoster(sr);
            Check(SeatStore.Restore(bk) && SeatStore.LoadRoster().Students.Count == 1, "SeatStore 一键撤销恢复");
            sr = SeatStore.LoadRoster();   // 撤销恢复后的磁盘版本（内存里的 sr 之前被清空过）
            var pack = SeatService.BuildSeatPackage(sr, l, groups, "八年级(22)班", "八年级(22)班", "测试");
            string pkPath = Path.Combine(temp, "test.cbseat");
            Check(SeatStore.WriteSeatPackage(pkPath, pack) && SeatStore.ReadSeatPackage(pkPath)?.Schema == "cbseat/1",
                ".cbseat 座位包读写与 schema 校验");

            // 13. v0.6 §5：座位包应用器（校验 / 差异 / 自动备份 / 撤销）+ 回执绑定班级 / 归档复活
            var att0 = SeatStore.LoadAttendance();
            var rev0 = SeatStore.LoadReviews();
            var pack2 = SeatService.BuildSeatPackage(sr, l, groups, "八年级(22)班", "八年级(22)班", "测试");
            pack2.Roster.Students.Add(new SeatStudent { StudentId = "S02", Name = "李四", StudentNo = "02" });
            var (okAp, errAp, diffAp, bkAp) = SeatPackageApplier.Apply(pack2, "八年级(22)班", "测试座位包");
            Check(okAp && bkAp.Length > 0 && diffAp != null && SeatStore.LoadRoster().Students.Count == 2,
                "座位包应用器校验 + 差异 + 自动备份后覆盖三类数据");
            var att1 = SeatStore.LoadAttendance();
            var rev1 = SeatStore.LoadReviews();
            SeatStore.SaveAttendance(att0); SeatStore.SaveReviews(rev0);
            Check(att1.Sessions.Count == 0 && rev1.Events.Count == 0, "座位包应用器不触碰考勤 / 点评历史");
            Check(SeatPackageApplier.Undo(bkAp) && SeatStore.LoadRoster().Students.Count == 1,
                "座位包应用器一键撤销恢复覆盖前状态");
            var (okBad, errBad, _, _) = SeatPackageApplier.Apply(pack2, "九年级(01)班", "错班测试");
            Check(!okBad && errBad.Contains("不是本机锁定的"), "座位包应用器拒绝班级身份不符的包");

            // 回执增强：绑定班级 + 已上线班级 + 归档 / 自动复活
            string feedDir = Path.Combine(temp, "feedsrc");
            Directory.CreateDirectory(feedDir);
            var feed = new FolderFeedSource(feedDir);
            var stW = Store.LoadSettings();
            stW.BoardSyncClassKey = "八年级22班";
            stW.SelectedClass = "八年级(22)班";
            Store.SaveSettings(stW);
            var rc = new UpdateReceipt { ActorId = "actorA1", TargetSha = "SHA1", State = "checked" };
            UpdateReceiptService.Write(feed, rc);
            Check(rc.ClassKey == "八年级22班" && rc.ClassName.Length > 0,
                "回执写入自动带本机绑定班级（ClassKey + ClassName）");
            var (sumA, devsA) = UpdateReceiptService.Collect(feed, "SHA1", 30, persistSeen: false);
            Check(sumA.Total == 1 && devsA.Count == 1 && devsA[0].ClassKey == "八年级22班"
                  && sumA.OnlineClasses == 1 && sumA.KnownClasses >= 1,
                "回执读取展示绑定班级并统计已上线班级 X / Y");
            Check(UpdateReceiptService.Archive("actorA1", devsA[0].Receipt!.Seq, devsA[0].Receipt!.ReceiptId, "管理员", "旧机"),
                "失联教室机归档只写发布端本地标记");
            var (sumB, devsB) = UpdateReceiptService.Collect(feed, "SHA1", 30, persistSeen: false);
            Check(sumB.Total == 0 && sumB.Archived == 1 && sumB.OnlineClasses == 0 && devsB[0].Archived,
                "归档机从统计分母排除且列表标记已归档");
            var rc2 = new UpdateReceipt { ActorId = "actorA1", TargetSha = "SHA1", State = "checked" };
            UpdateReceiptService.Write(feed, rc2);
            var (sumC, devsC) = UpdateReceiptService.Collect(feed, "SHA1", 30, persistSeen: true);
            Check(sumC.Archived == 0 && sumC.Total == 1 && !devsC[0].Archived
                  && UpdateReceiptService.LoadArchives().Entries.Count == 0,
                "归档机一到新回执自动取消归档复活");
        }
        finally
        {
            Store.EnablePersistence = oldPersist;
            Store.SetAppDir(null);
            try { Directory.Delete(temp, true); } catch { }
        }

        // 13b. 座位表按班级分库：旧单库自动迁移（留原样副本）+ 班级切换互不串 + 教室机锁定班级
        string tempCls = Path.Combine(Path.GetTempPath(), "cb-seat-class-" + Guid.NewGuid().ToString("N"));
        string tempLock = Path.Combine(Path.GetTempPath(), "cb-seat-lock-" + Guid.NewGuid().ToString("N"));
        bool oldPersistCls = Store.EnablePersistence;
        try
        {
            string seatRoot = Path.Combine(tempCls, "seat");
            Directory.CreateDirectory(seatRoot);
            var legacyRoster = new SeatRoster { ClassName = "八年级(22)班" };
            legacyRoster.Students.Add(new SeatStudent { StudentId = "S01", Name = "张三" });
            legacyRoster.Students.Add(new SeatStudent { StudentId = "S02", Name = "李四" });
            var jopt = new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            File.WriteAllText(Path.Combine(seatRoot, "roster.json"), System.Text.Json.JsonSerializer.Serialize(legacyRoster, jopt));
            File.WriteAllText(Path.Combine(seatRoot, "attendance.json"), "{}");
            string oldBk = Path.Combine(seatRoot, "backups", "20260101-000000-000");
            Directory.CreateDirectory(oldBk);
            File.WriteAllText(Path.Combine(oldBk, "_reason.txt"), "旧备份");

            Store.SetAppDir(tempCls);
            Store.EnablePersistence = true;
            Store.SuppressWrites = false;
            SeatStore.ResetClassCache();

            var migrated = SeatStore.LoadRoster();
            Check(SeatStore.ActiveClassKey == "八年级22班" && migrated.Students.Count == 2
                  && migrated.ClassKey == "八年级22班" && migrated.ClassName == "八年级(22)班",
                "旧单库自动迁移：当前班=八年级22班，原名单 2 人保留并补班级键");
            string clsDir = SeatStore.ClassDirOf("八年级22班");
            Check(File.Exists(Path.Combine(clsDir, "roster.json")) && !File.Exists(Path.Combine(seatRoot, "roster.json"))
                  && !File.Exists(Path.Combine(seatRoot, "attendance.json")),
                "迁移后 7 份数据移到 seat\\classes\\八年级22班\\，根目录旧文件已移走");
            Check(Directory.GetDirectories(seatRoot, "legacy-before-class-*").Length == 1
                  && File.Exists(Path.Combine(seatRoot, "active_class.json")),
                "迁移前留旧根目录原样副本，并写入 active_class.json 当前班指针");
            Check(Directory.Exists(Path.Combine(clsDir, "backups", "20260101-000000-000"))
                  && SeatStore.BackupNames().Contains("20260101-000000-000"),
                "旧根目录 backups 一并迁入班级目录（旧备份仍可撤销）");

            var lay = SeatService.CreateDefaultLayout();
            SeatService.SetCellStudent(lay, SeatService.MainCellIndex(0, 0), "S01");
            Check(SeatStore.SaveSeating(lay), "八年级22班 保存座位布局");
            Check(SeatStore.SwitchClass("七年级1班", "七年级(1)班", createIfMissing: true)
                  && SeatStore.ActiveClassKey == "七年级1班",
                "切到 七年级1班：只移指针并建空座位表目录");
            var emptyR = SeatStore.LoadRoster();
            Check(emptyR.Students.Count == 0 && emptyR.ClassKey == "七年级1班" && emptyR.ClassName == "七年级(1)班",
                "新班初始名单为空且带班级键/名");
            var r71 = SeatStore.LoadRoster();
            r71.Students.Add(new SeatStudent { StudentId = "T01", Name = "王五" });
            Check(SeatStore.SaveRoster(r71) && SeatStore.LoadRoster().Students.Count == 1
                  && SeatStore.LoadSeating().Cells.All(c => c.StudentId == null),
                "七年级1班 名单/座位与 八年级22班 隔离（初始座位空）");
            var lCls = SeatStore.ListClasses();
            Check(lCls.Count == 2 && lCls.Any(x => x.ClassKey == "八年级22班" && x.ClassName == "八年级(22)班")
                  && lCls.Any(x => x.ClassKey == "七年级1班"),
                "本机班级目录列出两个班及各自显示名");
            var catOpts = SeatClassCatalog.Options("八年级22班", "八年级(22)班");
            Check(catOpts.Any(o => o.Key == "八年级22班" && o.HasData && o.IsCurrent)
                  && catOpts.Any(o => o.Key == "七年级1班" && o.HasData),
                "班级目录合并本机已有班级并标出当前班");
            Check(SeatStore.SwitchClass("八年级22班", "八年级(22)班") && SeatStore.LoadRoster().Students.Count == 2
                  && SeatStore.LoadSeating().Cells.Any(c => c.StudentId == "S01")
                  && SeatStore.LoadRoster().Students.All(s => s.StudentId != "T01"),
                "切回 八年级22班：原名单与座位原样保留，不串入 七年级1班 学生");
            Check(SeatStore.SwitchClass("七年级1班") && SeatStore.LoadRoster().Students.Count == 1
                  && SeatStore.LoadRoster().Students[0].Name == "王五",
                "再切到 七年级1班：各自数据互不影响");
            SeatStore.SwitchClass("八年级22班", "八年级(22)班");
            string bkA = SeatStore.Backup("迁移后备份");
            Check(bkA.Length > 0 && File.Exists(Path.Combine(clsDir, "backups", bkA, "roster.json"))
                  && !Directory.Exists(Path.Combine(SeatStore.ClassDirOf("七年级1班"), "backups", bkA)),
                "备份只落在当前班目录（不写到其他班）");

            // 教室机锁定班级：只能看锁定班，拒绝切到其他班
            Directory.CreateDirectory(Path.Combine(tempLock, "seat"));
            Store.SetAppDir(tempLock);
            Store.EnablePersistence = true;
            Store.SuppressWrites = false;
            var stC = Store.LoadSettings();
            stC.BoardSyncIsClassroom = true;
            stC.BoardSyncClassKey = "九年级5班";
            stC.SelectedClass = "七年级(1)班";
            Store.SaveSettings(stC);
            SeatStore.ResetClassCache();
            Check(SeatStore.IsClassroomLocked && !SeatStore.SwitchAllowed
                  && SeatStore.ActiveClassKey == "九年级5班",
                "教室机锁定班级：当前座位表班级恒取锁定班（不被 SelectedClass 带偏）");
            Check(!SeatStore.SwitchClass("七年级1班", "七年级(1)班", createIfMissing: true)
                  && SeatStore.ActiveClassKey == "九年级5班",
                "教室机锁定班级：拒绝切到其他班");
            Check(SeatStore.SwitchClass("九年级5班", null, createIfMissing: true) && SeatStore.HasClassData("九年级5班"),
                "教室机可确保锁定班自身数据目录存在");
        }
        finally
        {
            Store.EnablePersistence = oldPersistCls;
            Store.SetAppDir(null);
            SeatStore.ResetClassCache();
            try { Directory.Delete(tempCls, true); } catch { }
            try { Directory.Delete(tempLock, true); } catch { }
        }

        // 14. v0.4 总网格 + 外侧加座带 + 讲台侧独立加座（schema 4）
        var oldV3 = new SeatingLayout
        {
            Schema = 3, Cols = 8, Rows = 6,
            ExtraZones = new List<SeatExtraZone>
            {
                new() { Id = "pl", Name = "讲台左侧", Anchor = "podium-left", Slots = new() { "1" } },
                new() { Id = "pr", Name = "讲台右侧", Anchor = "podium-right", Slots = new() { "1" } },
                new() { Id = "ml", Name = "左侧加座", Anchor = "main-left", Slots = new() { "1" } },
                new() { Id = "mr", Name = "右侧加座", Anchor = "main-right", Slots = new() { "1", "1" } },
                new() { Id = "br", Name = "后排加座", Anchor = "back-row", Slots = new() { "1" } }
            }
        };
        for (int rr = 0; rr < 6; rr++)
            for (int cc = 0; cc < 8; cc++)
                oldV3.Cells.Add(new SeatCell { Index = SeatService.MainCellIndex(rr, cc), Row = rr, Col = cc, StudentId = rr == 0 && cc == 0 ? "S00" : null });
        oldV3.Cells.Add(new SeatCell { Index = "ex:pl:1", Row = -1, Col = -1, Zone = "pl", StudentId = "SPL" });
        oldV3.Cells.Add(new SeatCell { Index = "ex:pr:1", Row = -1, Col = -1, Zone = "pr", StudentId = "SPR" });
        oldV3.Cells.Add(new SeatCell { Index = "ex:ml:1", Row = -1, Col = -1, Zone = "ml", StudentId = "SML" });
        oldV3.Cells.Add(new SeatCell { Index = "ex:mr:2", Row = -1, Col = -1, Zone = "mr", StudentId = "SMR" });
        oldV3.Cells.Add(new SeatCell { Index = "ex:br:1", Row = -1, Col = -1, Zone = "br", StudentId = "SBR" });
        oldV3.Grouping = new SeatGrouping { Mode = "grid2x3", CountEmptyAsSlot = true };
        for (int gg = 0; gg < 8; gg++)
            oldV3.Grouping.Groups.Add(new SeatPositionGroup
            {
                Id = "pg" + (gg + 1), Name = (gg + 1) + "组", ColorKey = "pri",
                Slots = Enumerable.Range(0, 6).Select(k => SeatService.MainCellIndex((gg / 4) * 3 + k / 2, (gg % 4) * 2 + k % 2)).ToList()
            });
        var v4 = SeatService.EnsureLayoutV4(oldV3);
        Check(v4.Schema == 4 && v4.Cols == 10 && v4.Rows == 7 && v4.ExtraLeftCols == 1 && v4.ExtraRightCols == 1 && v4.ExtraBottomRows == 1,
            "旧 schema 3 迁移：8×6 + 左右后排各 1 → 总网格 10×7、主阵列 8×6");
        Check(SeatService.MainCols(v4) == 8 && SeatService.MainRows(v4) == 6, "迁移后主阵列仍为 8 列 × 6 排");
        Check(SeatService.CellOf(v4, SeatService.CellIndex(v4, 0, 1))?.StudentId == "S00",
            "迁移后旧主阵列学生保留于新坐标（左侧加座列偏移 +1）");
        Check(SeatService.IsExtraMarked(v4, 0, 0) && SeatService.CellOf(v4, SeatService.CellIndex(v4, 0, 0))?.StudentId == "SML",
            "main-left 迁到左外侧加座列第 1 排且保留学生");
        Check(SeatService.IsExtraMarked(v4, 0, 9) && SeatService.IsExtraMarked(v4, 1, 9)
              && SeatService.CellOf(v4, SeatService.CellIndex(v4, 1, 9))?.StudentId == "SMR",
            "main-right 自上而下迁到右外侧加座列并保留第 2 格学生");
        Check(SeatService.IsExtraMarked(v4, 6, 1) && SeatService.CellOf(v4, SeatService.CellIndex(v4, 6, 1))?.StudentId == "SBR",
            "back-row 从左往右迁到最后一排（对齐主阵列列）并保留学生");
        Check(v4.ExtraZones.Count == 2 && SeatService.CellOf(v4, "ex:pl:1")?.StudentId == "SPL"
              && SeatService.CellOf(v4, "ex:pr:1")?.StudentId == "SPR",
            "讲台左/右侧加座保留独立附加区与已坐学生");
        Check(v4.Grouping.Groups.SelectMany(g => g.Slots).Distinct().Count() == 48
              && v4.Grouping.Groups.All(g => g.Slots.All(x => int.TryParse(x, out _))),
            "迁移后位置小组槽位重映射到新总网格索引、数量不变");

        // 15. 加座带标注 / 取消标注：空白格可标；有学生拒绝取消；主阵列格不可标注
        var bandLay = SeatService.CreateDefaultLayout(10, 7);
        SeatService.ApplyLayoutConfig(bandLay, 10, 7, 1, 1, 1, Array.Empty<string>());
        Check(bandLay.ExtraLeftCols == 1 && bandLay.ExtraRightCols == 1 && bandLay.ExtraBottomRows == 1
              && SeatService.MainCols(bandLay) == 8 && SeatService.MainRows(bandLay) == 6,
            "默认 8×6 扩成 10×7 + 左右下加座带：主阵列不变");
        string msg = "";
        Check(SeatService.SetExtraBandMark(bandLay, 0, 0, true, out msg) && SeatService.IsExtraMarked(bandLay, 0, 0)
              && SeatService.CellOf(bandLay, SeatService.CellIndex(bandLay, 0, 0)) != null,
            "加座带空白格可标注为加座并生成座槽");
        Check(!SeatService.SetExtraBandMark(bandLay, 0, 1, true, out msg) && msg.Contains("不在加座带"),
            "主阵列格不允许标注为加座");
        SeatService.SetCellStudent(bandLay, SeatService.CellIndex(bandLay, 0, 0), "BX");
        Check(!SeatService.SetExtraBandMark(bandLay, 0, 0, false, out msg) && msg.Contains("还有学生"),
            "加座格有学生时拒绝取消标注");
        SeatService.SetCellStudent(bandLay, SeatService.CellIndex(bandLay, 0, 0), null);
        Check(SeatService.SetExtraBandMark(bandLay, 0, 0, false, out msg) && !SeatService.IsExtraMarked(bandLay, 0, 0)
              && SeatService.CellOf(bandLay, SeatService.CellIndex(bandLay, 0, 0)) == null,
            "清空学生后可取消标注并移除座槽");

        // 16. ApplyLayoutConfig：同主阵列改加座带（槽位重映射）；主阵列变化（重算位置小组 + 移除座位计数）
        var cfgLay = SeatService.CreateDefaultLayout(10, 7);
        SeatService.ApplyLayoutConfig(cfgLay, 10, 7, 1, 1, 1, Array.Empty<string>());
        SeatService.SetExtraBandMark(cfgLay, 0, 0, true, out _);
        SeatService.SetExtraBandMark(cfgLay, 0, 9, true, out _);
        SeatService.SetCellStudent(cfgLay, SeatService.CellIndex(cfgLay, 0, 0), "EB");
        SeatService.SetCellStudent(cfgLay, SeatService.CellIndex(cfgLay, 0, 9), "RB");
        SeatService.SetCellStudent(cfgLay, SeatService.CellIndex(cfgLay, 5, 1 + 7), "M58");
        var beforeSlots = cfgLay.Grouping.Groups.SelectMany(g => g.Slots).ToList();
        var res1 = SeatService.ApplyLayoutConfig(cfgLay, 9, 7, 1, 0, 1, new[] { "0,0" });
        Check(!res1.MainChanged && res1.MainCols == 8 && res1.MainRows == 6 && res1.DroppedExtra == 1 && res1.RemovedOccupied == 1,
            "同主阵列缩右加座带：右带已标格计数为丢弃、其上无学生仅掉标注");
        Check(SeatService.IsExtraMarked(cfgLay, 0, 0) && SeatService.CellOf(cfgLay, SeatService.CellIndex(cfgLay, 0, 0))?.StudentId == "EB"
              && SeatService.CellOfStudent(cfgLay, "RB") == null,
            "同主阵列改加座带：保留的加座及学生按原坐标保留，被移除加座上的学生回未排座");
        Check(cfgLay.Grouping.Groups.SelectMany(g => g.Slots).Count() == 48,
            "同主阵列改加座带：位置小组 48 槽重映射数量不变（" + res1.Cols + "×" + res1.Rows + "）");
        Check(cfgLay.Grouping.Groups.SelectMany(g => g.Slots).All(s => int.TryParse(s, out _) && int.Parse(s) % cfgLay.Cols >= 0),
            "重映射后的槽位按新总列数解析");
        var res2 = SeatService.ApplyLayoutConfig(cfgLay, 7, 6, 0, 0, 0, Array.Empty<string>());
        Check(res2.MainChanged && res2.MainCols == 7 && res2.MainRows == 6 && res2.RemovedOccupied >= 1,
            "主阵列缩小：MainChanged 且超出主阵列的已坐学生计入 RemovedOccupied");
        Check(cfgLay.Grouping.Groups.Count > 0 && cfgLay.Grouping.Groups.SelectMany(g => g.Slots).Distinct().Count()
              == SeatService.MainCols(cfgLay) * SeatService.MainRows(cfgLay),
            "主阵列变化后按当前模板重算位置小组、覆盖新主阵列全部槽");
        Check(SeatService.CellOfStudent(cfgLay, "M58") == null && SeatService.CellOfStudent(cfgLay, "EB") == null,
            "缩小后失去座位的加座 / 主阵列学生回到未排座（不删名单）");

        // 17. 分组方案组内分层编号 TierOf / SetGroupMembers
        var mgFile = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        var mAct = mgFile.Active!;
        string g1 = mAct.Groups[0].Id, g2 = mAct.Groups[1].Id;
        SeatService.SetGroupMembers(mgFile, g1, new[] { "A", "B", "C" });
        SeatService.SetGroupMembers(mgFile, g2, new[] { "D", "E" });
        Check(SeatService.TierOf(mgFile, "A") == 1 && SeatService.TierOf(mgFile, "C") == 3 && SeatService.TierOf(mgFile, "D") == 1
              && SeatService.TierOf(mgFile, "ZZ") == 0,
            "组内编号按 StudentIds 顺序 1 号起；未分组返回 0");
        SeatService.SetGroupMembers(mgFile, g2, new[] { "E", "A", "D" });
        Check(SeatService.TierOf(mgFile, "E") == 1 && SeatService.TierOf(mgFile, "A") == 2
              && SeatService.MemberGroupOf(mgFile, "A")?.Id == g2 && SeatService.MemberGroupOf(mgFile, "B")?.Id == g1,
            "改组 / 调序后编号随之改写，且自动从原组移出重复学生");
        var grpScheme = SeatService.SchemeFromPositionGroups(cfgLay, "转存测试");
        Check(grpScheme.Groups.Count == cfgLay.Grouping.Groups.Count && grpScheme.Groups.Count > 0,
            "从位置小组转存分组方案方案：组数一致");

        // 18. 重复讲台侧附加座区 / 重复 cells 索引不再抛重复键，且重建后座槽唯一
        var dupZones = SeatService.CreateDefaultLayout();
        dupZones.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1" } });
        dupZones.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1" } });
        dupZones.Cells.Add(new SeatCell { Index = "ex:pl:1", Row = -1, Col = -1, StudentId = "DUP1" });
        dupZones.Cells.Add(new SeatCell { Index = "ex:pl:1", Row = -1, Col = -1, StudentId = "DUP1" });
        SeatService.SyncExtraZoneCells(dupZones);
        Check(dupZones.Cells.Select(c => c.Index).Distinct(StringComparer.Ordinal).Count() == dupZones.Cells.Count
              && dupZones.Cells.Count(c => c.Index == "ex:pl:1") == 1,
            "重复讲台侧座区 / 重复 cells 索引：重建不抛重复键，座槽唯一");

        // 19. r337 个人得分排行榜：口径同小组得分 / 并列名次 / 含未分组 / 撤销与离校不计 / 范围与权重
        var r337Roster = new SeatRoster();
        r337Roster.Students.Add(new SeatStudent { StudentId = "S1", Name = "张三", Status = "active" });
        r337Roster.Students.Add(new SeatStudent { StudentId = "S2", Name = "李四", Status = "active" });
        r337Roster.Students.Add(new SeatStudent { StudentId = "S3", Name = "王五", Status = "active" });
        r337Roster.Students.Add(new SeatStudent { StudentId = "S4", Name = "赵六", Status = "left" });
        r337Roster.Students.Add(new SeatStudent { StudentId = "S5", Name = "钱七", Status = "active", Removed = true });
        var r337Groups = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        string r337Gid = r337Groups.Active!.Groups[0].Id;
        r337Groups.Active.Groups[0].Name = "火箭组";
        SeatService.SetGroupMembers(r337Groups, r337Gid, new[] { "S1", "S2" });
        var r337Rev = new ReviewsFile();
        ReviewEvent E(string id, string sid, string kind, int pts, bool revoked = false, int day = 0) => new()
        {
            Id = id, StudentId = sid, Kind = kind, Points = pts, Revoked = revoked,
            CreatedAt = DateTime.Today.AddDays(day).AddHours(10)
        };
        r337Rev.Events.Add(E("p1", "S1", "praise", 1));
        r337Rev.Events.Add(E("p2", "S1", "reminder", 1));
        r337Rev.Events.Add(E("p3", "S2", "praise", 1));
        r337Rev.Events.Add(E("p4", "S2", "praise", 1));
        r337Rev.Events.Add(E("p5", "S3", "praise", 2));
        r337Rev.Events.Add(E("p6", "S3", "praise", 10, revoked: true));
        r337Rev.Events.Add(E("p7", "S4", "praise", 20));
        r337Rev.Events.Add(E("p8", "S1", "praise", 5, day: -1));
        var r337Set = new SeatSettings();
        var r337Board = SeatService.ComputeStudentScores(r337Roster, r337Groups, r337Rev, r337Set, DateTime.Today);
        Check(r337Board.Count == 3, "个人榜只含在读未移除学生（含未分组）");
        Check(r337Board[0].StudentId == "S2" && r337Board[0].Score == 2 && r337Board[0].Praise == 2 && r337Board[0].Rank == 1
              && r337Board[1].StudentId == "S3" && r337Board[1].Score == 2 && r337Board[1].Rank == 1
              && r337Board[2].StudentId == "S1" && r337Board[2].Score == 0 && r337Board[2].Rank == 3,
            "个人榜同分并列 1,1,3；同分时表扬多者在前");
        Check(r337Board[0].GroupName == "火箭组" && r337Board[1].GroupName == "未分组",
            "个人榜显示成员组名，未分组标「未分组」");
        var r337All = SeatService.ComputeStudentScores(r337Roster, r337Groups, r337Rev, r337Set, null);
        Check(r337All[0].StudentId == "S1" && r337All[0].Score == 5, "个人榜不传 since 时计入全部历史（昨天 +5）");
        var sw = new SeatSettings { PraiseWeight = 2, RemindWeight = -3 };
        var r337W = SeatService.ComputeStudentScores(r337Roster, r337Groups, r337Rev, sw, DateTime.Today);
        Check(r337W.First(x => x.StudentId == "S1").Score == -1 && r337W.First(x => x.StudentId == "S2").Score == 4,
            "个人榜按表扬 / 提醒权重 × 每条分值计分");
        var r337GroupScores = SeatService.ComputeGroupScores(r337Groups, r337Rev, r337Set, DateTime.Today);
        Check(r337GroupScores.First(x => x.GroupId == r337Gid).Score == r337Board.Where(x => x.GroupName == "火箭组").Sum(x => x.Score),
            "小组成员个人分之和等于小组分");
        Check(SeatService.ComputeStudentScores(new SeatRoster(), r337Groups, r337Rev, r337Set, DateTime.Today).Count == 0,
            "空名单个人榜返回空");

        // 20. r338 四角加权分口径 + 导出座位表 xlsx（ClosedXML 读回校验）
        var w1 = SeatService.StudentReviewWeights(r337Rev, "S1", r337Set);
        Check(w1.PraiseScore == 6 && w1.RemindScore == -1, "r338 称赞加权分 = Σ权重×分值（S1 表扬 1+5=6、提醒 -1）");
        var w2 = SeatService.StudentReviewWeights(r337Rev, "S1", sw);
        Check(w2.PraiseScore == 12 && w2.RemindScore == -3, "r338 加权分随设置权重变化（2 / -3 → 12 / -3）");
        var w3 = SeatService.StudentReviewWeights(r337Rev, "S3", r337Set);
        Check(w3.PraiseScore == 2 && w3.RemindScore == 0, "r338 已撤销点评不计入加权分");
        var w4 = SeatService.StudentReviewWeights(r337Rev, "S4", r337Set);
        Check(w4.PraiseScore == 20 && w4.RemindScore == 0, "r338 加权分统计全部历史（含离校学生）");
        Check(SeatService.SignedScore(6) == "+6" && SeatService.SignedScore(-3) == "-3"
              && SeatService.SignedScore(0) == "0" && SeatService.SignedScore(-1) == "-1",
            "r338 SignedScore：正分带 + 号、负分原样、0 为 0（界面 0 留空）");
        string _dfn = SeatSheetExporter.DefaultFileName("初一(3)班", new DateTime(2026, 12, 25));
        string _dfn2 = SeatSheetExporter.DefaultFileName("", new DateTime(2026, 1, 2));
        Check(_dfn == "座位表_初一(3)班_20261225.xlsx" && _dfn2 == "座位表_班级_20260102.xlsx",
            $"r338 导出座位表默认文件名：座位表_班级_yyyyMMdd.xlsx（实际 {_dfn} / {_dfn2}）");

        var xRoster = new SeatRoster { ClassName = "初一(3)班" };
        foreach (var (sid, nm) in new[] { ("S1", "张三"), ("S2", "李四"), ("S3", "王五"), ("S5", "钱七"), ("S6", "周九"), ("S7", "吴十"), ("S4", "孙八") })
            xRoster.Students.Add(new SeatStudent { StudentId = sid, Name = nm, Status = "active" });
        var xGroups = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
        xGroups.Active!.Groups[0].Name = "火箭组";
        xGroups.Active.Groups[1].Name = "星火组";
        SeatService.SetGroupMembers(xGroups, xGroups.Active.Groups[0].Id, new[] { "S1", "S2" });
        SeatService.SetGroupMembers(xGroups, xGroups.Active.Groups[1].Id, new[] { "S3" });

        var xLay = SeatService.CreateDefaultLayout();   // 8 列 × 6 排
        xLay.Cols = 8; xLay.Rows = 7; xLay.ExtraLeftCols = 1; xLay.ExtraBottomRows = 1; xLay.ExtraSeats = new();
        SeatService.RebuildCells(xLay);                 // 主阵列 7 列 × 6 排；左侧 + 底部为加座带
        string markMsg = "";
        Check(SeatService.SetExtraBandMark(xLay, 0, 0, true, out markMsg), "r338 测试布局：标注加座带 (0,0) 成功");
        Check(SeatService.SetExtraBandMark(xLay, 6, 2, true, out markMsg), "r339 测试布局：标注底排加座带 (6,2) 成功（空位）");
        xLay.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1", "2" } });
        xLay.ExtraZones.Add(new SeatExtraZone { Id = "pr", Name = "讲台右", Anchor = "podium-right", Slots = new() { "1" } });
        SeatService.SyncExtraZoneCells(xLay);           // 讲台左侧 2 位（第 2 位空）+ 讲台右侧 1 位
        SeatService.SetCellStudent(xLay, SeatService.CellIndex(xLay, 0, 1), "S1");  // (0,1) 主阵列第 1 排
        SeatService.SetCellStudent(xLay, SeatService.CellIndex(xLay, 0, 2), "S2");
        SeatService.SetCellStudent(xLay, SeatService.CellIndex(xLay, 1, 1), "S3");
        SeatService.SetCellStudent(xLay, SeatService.CellIndex(xLay, 0, 0), "S5");  // 加座带 (0,0)
        SeatService.SetCellStudent(xLay, "ex:pl:1", "S6");                          // 讲台左侧第 1 位
        SeatService.SetCellStudent(xLay, "ex:pr:1", "S7");                          // 讲台右侧第 1 位
        Check(SeatService.MainCols(xLay) == 7 && SeatService.MainRows(xLay) == 6
              && SeatService.IsBandCell(xLay, 0, 0) && !SeatService.IsMainCell(xLay, 0, 0),
            "r338 测试布局：主阵列 7×6 + 左侧/底部加座带判定正确");

        string xlsx = Path.Combine(Path.GetTempPath(), "seat_r338_" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            string summary = SeatSheetExporter.Export(xRoster, xLay, xGroups, xlsx, new DateTime(2026, 12, 25, 9, 30, 0));
            Check(File.Exists(xlsx) && new FileInfo(xlsx).Length > 0, "r338 导出座位表：xlsx 文件落盘非空");
            Check(summary == "已导出座位表：主阵列 7×6 · 已排 3 人 · 空位 39 · 加座带 2 格 · 讲台侧 2 人",
                "r339 导出摘要：主阵列 7×6 · 已排 3 人 · 空位 39 · 加座带 2 格 · 讲台侧 2 人（" + summary + "）");
            using (var wb = new ClosedXML.Excel.XLWorkbook(xlsx))
            {
                Check(wb.Worksheets.Contains(SeatSheetExporter.SheetName), "r338 xlsx 工作表名为「座位表」");
                var ws = wb.Worksheet(SeatSheetExporter.SheetName);
                var vals = ws.CellsUsed().Select(c => c.GetString() ?? "").Where(s => s.Length > 0).ToList();
                string all = string.Join("\n", vals);
                Check(ws.Cell(1, 1).GetString() == "初一(3)班 · 座位表", "r338 xlsx 标题行含班级名");
                Check(ws.Cell(2, 1).GetString().Contains("导出时间 2026-12-25 09:30")
                      && ws.Cell(2, 1).GetString().Contains("主阵列 7 × 6"),
                    "r338 xlsx 副标题含导出时间与主阵列说明");
                // ---- 讲台行（第 3 行）：总列 = 8，讲台合并正中第 4、5 格；左加座第 1 位贴讲台占第 3 列、第 2 位第 2 列；右加座第 6 列 ----
                Check(ws.Cell(3, 4).GetString() == "讲　台", "r340 xlsx 讲台行：讲台只占正中第 3 行第 4、5 列（合并 4..5）");
                Check(ws.Cell(3, 3).GetString().Contains("周九") && ws.Cell(3, 3).GetString().Contains("未分组"),
                    "r340 xlsx 讲台左侧加座第 1 位「周九」紧贴讲台左侧（第 3 列）");
                Check(ws.Cell(3, 2).GetString() == "空位",
                    "r340 xlsx 讲台左侧加座第 2 位空位放在第 2 列（从讲台往左排）");
                Check(ws.Cell(3, 6).GetString().Contains("吴十") && ws.Cell(3, 6).GetString().Contains("未分组"),
                    "r340 xlsx 讲台右侧加座第 1 位「吴十」紧贴讲台右侧（第 6 列）");
                Check(ws.Cell(3, 1).GetString() == "" && ws.Cell(3, 7).GetString() == "" && ws.Cell(3, 8).GetString() == ""
                      && ws.Cell(3, 1).Style.Fill.BackgroundColor.Color == ClosedXML.Excel.XLColor.FromHtml("#FAFBFD").Color,
                    "r340 xlsx 讲台行两侧未占用格留浅灰空白，不补扩展列");
                // ---- 总网格（第 4..10 行）：列位不平移，c=0..7 输出到第 1..8 列 ----
                // r=0 → row4：加座带 (0,0) 钱七在 outCol=1；主阵列 (0,1) 张三 outCol=2；(0,2) 李四 outCol=3
                Check(ws.Cell(4, 1).GetString().Contains("钱七") && ws.Cell(4, 1).GetString().Contains("未分组"),
                    "r340 xlsx 加座带 (0,0) 学生「钱七」原位显示在总网格第 1 排最左格（不再移到表格下方）");
                Check(ws.Cell(4, 1).Style.Fill.BackgroundColor.Color == ClosedXML.Excel.XLColor.FromHtml("#FFF8EA").Color,
                    "r340 xlsx 加座带已标注格浅黄底");
                Check(ws.Cell(4, 2).GetString().Contains("张三") && ws.Cell(4, 2).GetString().Contains("火箭组 · 1号"),
                    "r340 xlsx 主阵列格：姓名 + 成员组名 · 组内编号");
                Check(ws.Cell(4, 3).GetString().Contains("李四") && ws.Cell(4, 3).GetString().Contains("火箭组 · 2号"),
                    "r340 xlsx 同行第 2 人编号 2 号");
                Check(ws.Cell(5, 2).GetString().Contains("王五") && ws.Cell(5, 2).GetString().Contains("星火组 · 1号"),
                    "r340 xlsx 第 2 排学生带组名与编号");
                Check(ws.Cell(4, 4).GetString() == "空位", "r340 xlsx 主阵列空位格标「空位」");
                // 加座带未标注格：占位空格，不填文字（r=1,c=0 → row5 col1；底排 r=6,c=1 → row10 col2）
                Check(ws.Cell(5, 1).GetString() == "" && ws.Cell(10, 2).GetString() == ""
                      && ws.Cell(5, 1).Style.Fill.BackgroundColor.Color == ClosedXML.Excel.XLColor.FromHtml("#FAFBFD").Color,
                    "r340 xlsx 加座带未标注格原位留浅灰空白格占位（不占座、不填文字）");
                Check(ws.Cell(10, 3).GetString() == "空位"
                      && ws.Cell(10, 3).Style.Fill.BackgroundColor.Color == ClosedXML.Excel.XLColor.FromHtml("#FFF8EA").Color,
                    "r340 xlsx 底排加座带已标注空格原位标「空位」浅黄底（(6,2) → 第 10 行第 3 列）");
                Check(!all.Contains("加座带（已标注") && !all.Contains("讲台左侧加座（2 位）")
                      && !all.Contains("讲台左侧加座 第 2 位"),
                    "r339 xlsx 不再另设「加座带 / 讲台侧加座」独立分节");
                Check(vals.Any(s => s.Contains("未排座学生（1 人）：孙八")), "r338 xlsx 附注：未排座学生名单");
                Check(vals.Any(s => s.Contains("未排座学生：0 人")) == false, "r338 xlsx 附注不重复输出两套未排座口径");
                Check(vals.Any(s => s.Contains("加座带图例")) && vals.Any(s => s.Contains("讲台侧加座图例")),
                    "r339 xlsx 附注保留加座带 / 讲台侧加座图例");
                Check(all.Contains("1号最强") || vals.Any(s => s.Contains("组内编号")), "r338 xlsx 口径说明行存在");
            }
        }
        finally
        {
            try { if (File.Exists(xlsx)) File.Delete(xlsx); } catch { }
        }

        // ---------- 按表格位置排座：真实座位表（原表 / 导入表 / 本机导出）姓名清洗 + 位置映射 ----------
        foreach (var (raw, exp, label) in new (string, string, string)[]
        {
            ("※侯景腾1", "侯景腾", "组长标记 ※ + 尾部编号"),
            ("林昊6,", "林昊", "尾部编号 + 逗号"),
            ("吴圣烯6", "吴圣烯", "尾部编号"),
            ("黄梓乐\n1组 · 7号", "黄梓乐", "导出多行单元格取第一行姓名"),
            ("董彦进\r\n4组 · 7号", "董彦进", "导出多行（CRLF）"),
            (" 潘彤彤1 ", "潘彤彤", "两侧空白 + 编号"),
            ("1. 张三", "张三", "行首序号"),
            ("张三（1号）", "张三", "尾部括号编号（全角）"),
            ("张三(2)", "张三", "尾部括号编号（半角）"),
            ("赵一", "赵一", "两字姓名保留"),
            ("李欢琪", "李欢琪", "无编号姓名保留"),
            ("讲台", "", "讲台过滤"),
            ("讲　台", "", "全角空格讲台过滤"),
            ("第二组", "", "组标签过滤"),
            ("第一组                   第五组", "", "两组标签同格过滤"),
            ("后门", "", "后门过滤"),
            ("前门", "", "前门过滤"),
            ("八年级22班座位表", "", "标题过滤"),
            ("八年级(22)班 · 座位表", "", "导出标题过滤"),
            ("导出时间 2026-12-28 08:39　·　总网格 8 列 × 7 排（主阵列 8 × 6）", "", "导出副标题过滤"),
            ("附注", "", "附注过滤"),
            ("未排座学生：0 人（全部在读学生均已排座）", "", "附注行过滤"),
            ("加座带图例：浅黄格 = 已标加座格", "", "图例行过滤"),
            ("张小明 李四", "", "一格两人不当作单个姓名"),
            ("20260101", "", "纯数字过滤"),
        })
            Check(SeatChartRosterBootstrap.ExtractName(raw) == exp,
                $"表格姓名清洗：{label}「{raw.Replace("\r", "").Replace("\n", "↵")}」→「{exp}」");

        // 测试布局：主阵列 8×6 + 底排加座带 1 排 + 讲台左右侧加座各 2 位
        var chartLay = SeatService.CreateDefaultLayout();
        chartLay.Cols = 8; chartLay.Rows = 7; chartLay.ExtraLeftCols = 0; chartLay.ExtraRightCols = 0;
        chartLay.ExtraBottomRows = 1; chartLay.ExtraSeats = new();
        SeatService.RebuildCells(chartLay);
        chartLay.ExtraZones.Add(new SeatExtraZone { Id = "pl", Name = "讲台左", Anchor = "podium-left", Slots = new() { "1", "2" } });
        chartLay.ExtraZones.Add(new SeatExtraZone { Id = "pr", Name = "讲台右", Anchor = "podium-right", Slots = new() { "1", "2" } });
        SeatService.SyncExtraZoneCells(chartLay);
        Check(SeatService.MainCols(chartLay) == 8 && SeatService.MainRows(chartLay) == 6
              && SeatService.IsBandCell(chartLay, 6, 3) && SeatService.IsMainCell(chartLay, 0, 0),
            "表格解析测试布局：主阵列 8×6 + 底排加座带 + 讲台左右侧加座");

        string[] sur = "赵钱孙李周吴郑王冯陈褚卫蒋沈韩杨朱秦尤许何吕施张孔曹严华金魏陶姜戚谢邹喻柏水窦章云苏潘葛奚范彭郎鲁韦昌马".ToCharArray().Select(ch => ch.ToString()).ToArray();
        string Nm(int i) => sur[i] + "明";     // 52 个互不相同且不含表头关键词的两字姓名
        SeatChartNameHit? HitAt(List<SeatChartNameHit> hs, int r, int c) => hs.FirstOrDefault(h => !h.IsZone && h.R == r && h.C == c);
        SeatChartNameHit? ZoneAt(List<SeatChartNameHit> hs, string zone, int slot) => hs.FirstOrDefault(h => h.IsZone && h.Zone == zone && h.Slot == slot);
        bool MainAll(List<SeatChartNameHit> hs)
        {
            for (int r = 0; r < 6; r++)
                for (int c = 0; c < 8; c++)
                {
                    var h = HitAt(hs, r, c);
                    if (h == null || h.RawText != Nm(r * 8 + c)) return false;
                }
            return true;
        }

        // 夹具 1：本机导出版式（标题 / 副标题合并行、讲台在上「讲　台」合并、姓名↵N组 · N号、底排加座带、附注图例行）
        string fxExport = Path.Combine(Path.GetTempPath(), "seat_chart_export_" + Guid.NewGuid().ToString("N") + ".xlsx");
        // 夹具 2：导入表版式（8 列纯网格、讲台在下居中合并、讲台行左右两侧各 1 人、第一排单座）
        string fxImport = Path.Combine(Path.GetTempPath(), "seat_chart_import_" + Guid.NewGuid().ToString("N") + ".xlsx");
        // 夹具 3：老师原表版式（12 列含过道列、座位跨高低两行、※ 组长标记 + 组内编号、讲台在下、组标签 / 前后门 / 备注）
        string fxRaw = Path.Combine(Path.GetTempPath(), "seat_chart_raw_" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("座位表");
                ws.Cell(1, 1).Value = "八年级(22)班 · 座位表";
                ws.Range(1, 1, 1, 8).Merge();
                ws.Cell(2, 1).Value = "导出时间 2026-12-28 08:39　·　总网格 8 列 × 7 排（主阵列 8 × 6）　·　讲台在上方，学生面向讲台（↑）";
                ws.Range(2, 1, 2, 8).Merge();
                ws.Cell(3, 3).Value = Nm(50) + "\n1组 · 7号";
                ws.Cell(3, 4).Value = "讲　台";
                ws.Range(3, 4, 3, 5).Merge();
                ws.Cell(3, 6).Value = Nm(51) + "\n4组 · 7号";
                for (int rr = 0; rr < 6; rr++)
                    for (int cc = 0; cc < 8; cc++)
                        ws.Cell(4 + rr, cc + 1).Value = Nm(rr * 8 + cc) + "\n" + (cc + 1) + "组 · " + (rr + 1) + "号";
                ws.Cell(10, 4).Value = Nm(48) + "\n6组 · 7号";
                ws.Cell(10, 6).Value = Nm(49) + "\n2组 · 7号";
                ws.Cell(12, 1).Value = "附注";
                ws.Range(12, 1, 12, 8).Merge();
                ws.Cell(13, 1).Value = "未排座学生：0 人（全部在读学生均已排座）";
                ws.Range(13, 1, 13, 8).Merge();
                ws.Cell(14, 1).Value = "加座带图例：浅黄格 = 已标加座格；未标加座格为空位不占号";
                ws.Range(14, 1, 14, 8).Merge();
                wb.SaveAs(fxExport);
            }
            var h1 = SeatChartTableReader.ReadHits(fxExport, chartLay);
            Check(h1.Count == 52 && MainAll(h1),
                $"本机导出版式座位表：48 主阵列逐格落位正确（共识别 {h1.Count} 处姓名）");
            Check(HitAt(h1, 6, 3)?.RawText == Nm(48) && HitAt(h1, 6, 5)?.RawText == Nm(49),
                "本机导出版式座位表：底排加座带 (6,3) / (6,5) 落位正确");
            Check(ZoneAt(h1, "podium-left", 1)?.RawText == Nm(50) && ZoneAt(h1, "podium-right", 1)?.RawText == Nm(51),
                "本机导出版式座位表：讲台左侧 / 右侧各 1 人落位正确");
            Check(!h1.Any(h => h.RawText.Contains("附注") || h.RawText.Contains("图例") || h.RawText.Contains("未排座") || h.RawText.Contains("座位表")),
                "本机导出版式座位表：标题 / 附注 / 图例不混入姓名");

            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("Sheet1");
                ws.Cell(1, 4).Value = Nm(48);                       // 第一排单座（离讲台最远）
                for (int rr = 2; rr <= 7; rr++)
                {
                    int rowIdx = 7 - rr;                            // 讲台在下：源表底排 = 靠讲台第 1 排
                    for (int cc = 0; cc < 8; cc++)
                    {
                        string txt = Nm(rowIdx * 8 + cc);
                        if (rr == 3 && cc == 1) txt = "※" + txt + "1";
                        else if (rr == 4 && cc == 7) txt = txt + "6,";
                        else if (rr == 6 && cc == 4) { }
                        else txt = txt + (cc + 1);
                        ws.Cell(rr, cc + 1).Value = txt;
                    }
                }
                ws.Cell(8, 2).Value = Nm(50);
                ws.Cell(8, 4).Value = "讲台";
                ws.Range(8, 4, 8, 5).Merge();
                ws.Cell(8, 7).Value = Nm(51);
                wb.SaveAs(fxImport);
            }
            var h2 = SeatChartTableReader.ReadHits(fxImport, chartLay);
            Check(h2.Count == 51 && MainAll(h2),
                $"导入表版式（讲台在下）：自动上下翻转后 48 主阵列逐格落位正确（共识别 {h2.Count} 处姓名）");
            Check(HitAt(h2, 6, 3)?.RawText == Nm(48), "导入表版式：第一排单座落到底排加座带 (6,3)");
            Check(ZoneAt(h2, "podium-left", 1)?.RawText == Nm(50) && ZoneAt(h2, "podium-right", 1)?.RawText == Nm(51),
                "导入表版式：讲台行左右两侧姓名归讲台侧加座");
            Check(!h2.Any(x => x.IsZone && x.Zone != "podium-left" && x.Zone != "podium-right"),
                "导入表版式：讲台只归为 podium-left / podium-right");

            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("Sheet1");
                int[] seatCols = { 1, 2, 4, 5, 7, 8, 10, 11 };      // 0-based，12 列里 A/D/G/J 为过道 / 标签列
                ws.Cell(1, 1).Value = "八年级22班座位表";
                ws.Row(1).Height = 22;
                ws.Row(2).Height = 6;
                ws.Cell(3, 1).Value = "后门";
                ws.Cell(16, 1).Value = "前门";
                ws.Cell(10, 1).Value = "第二组";
                ws.Cell(10, 4).Value = "第四组";
                ws.Cell(10, 7).Value = "第六组";
                ws.Cell(10, 10).Value = "第八组";
                ws.Cell(18, 3).Value = "第一组";
                ws.Cell(18, 5).Value = "第三组                   第五组";
                ws.Cell(17, 12).Value = "第七组";
                ws.Cell(20, 6).Value = "讲台";
                ws.Cell(21, 2).Value = "备注：带※为组长，姓名后数字为组内编号";
                for (int k = 0; k < 6; k++)
                {
                    int big = 3 + 2 * k, tiny = 4 + 2 * k;
                    ws.Row(big).Height = 40;
                    ws.Row(tiny).Height = 6;
                    for (int j = 0; j < 8; j++)
                    {
                        string name = Nm((5 - k) * 8 + j);          // 讲台在下：表顶那排 = 第 6 排
                        int col1 = seatCols[j] + 1;
                        if (k % 2 == 0)
                        {
                            ws.Cell(big, col1).Value = "※" + name + "1";
                            ws.Range(big, col1, tiny, col1).Merge();
                        }
                        else
                        {
                            ws.Cell(tiny, col1).Value = j == 7 ? name + "6," : name + (j % 6 + 1);
                        }
                    }
                }
                for (int c = 1; c <= 12; c++)
                    ws.Column(c).Width = (c == 1 || c == 4 || c == 7 || c == 10) ? 4 : 10;
                wb.SaveAs(fxRaw);
            }
            var h3 = SeatChartTableReader.ReadHits(fxRaw, chartLay);
            Check(h3.Count == 48 && MainAll(h3) && !h3.Any(x => x.IsZone),
                $"原表版式（12 列含过道、高低两行合并、※ + 编号、讲台在下）：48 人逐格落位正确（共识别 {h3.Count} 处姓名）");
            Check(!h3.Any(x => x.RawText.Contains("组") || x.RawText.Contains("门") || x.RawText.Contains("讲台")
                               || x.RawText.Contains("备注") || x.RawText.Contains("座位表")),
                "原表版式：讲台 / 组标签 / 前后门 / 备注 / 标题不混入姓名");
        }
        finally
        {
            try { if (File.Exists(fxExport)) File.Delete(fxExport); } catch { }
            try { if (File.Exists(fxImport)) File.Delete(fxImport); } catch { }
            try { if (File.Exists(fxRaw)) File.Delete(fxRaw); } catch { }
        }

        Check(SeatChartRosterBootstrap.ExtractName("1组") == "" && SeatChartRosterBootstrap.ExtractName("张三1组") == "张三",
            "表格姓名清洗：纯组编号 / 姓名后组编号");

        // ---------- 按图片位置排座（OCR）：中心坐标 + 框高容差 / 倾斜纠偏 / 补空列 / 对齐布局 ----------
        {
            string Nx(int i) => (i < 52 ? "甲" : "乙") + sur[i % sur.Length];   // 最多 104 个互不相同的两字姓名
            SeatOcrCandidate Oc(string text, double x, double y, double w = 84, double h = 36, double conf = 0.95)
                => new() { Text = text, X = x, Y = y, W = w, H = h, Confidence = conf };
            var rnd = new Random(20261228);
            double J() => rnd.Next(-5, 6);
            bool MainGrid(List<SeatChartNameHit> hs, bool flippedV = false)
            {
                for (int rr = 0; rr < 6; rr++)
                    for (int cc = 0; cc < 8; cc++)
                    {
                        var h = HitAt(hs, flippedV ? 5 - rr : rr, cc);
                        if (h == null || h.RawText != Nx(rr * 8 + cc)) return false;
                    }
                return true;
            }

            // A）摆正截图：讲台在上、抖动 ±5px、长短 / 装饰文字（※ + 编号 / 逗号 / 多行 / 括号编号）、
            //    底排加座带 2 人、讲台同行左右各 1 人、组标签 / 备注 / 后门等干扰文字
            var ocrA = new List<SeatOcrCandidate>();
            for (int rr = 0; rr < 6; rr++)
                for (int cc = 0; cc < 8; cc++)
                {
                    int i = rr * 8 + cc;
                    string txt = i switch
                    {
                        5 => "※" + Nx(i) + "1",
                        12 => Nx(i) + "6,",
                        20 => Nx(i) + "\n1组 · 7号",
                        33 => Nx(i) + "（2号）",
                        _ => Nx(i)
                    };
                    ocrA.Add(Oc(txt, 140 + cc * 110 + J(), 120 + rr * 75 + J()));
                }
            ocrA.Add(Oc(Nx(48), 140 + 3 * 110 + J(), 120 + 6 * 75 + J()));
            ocrA.Add(Oc(Nx(49), 140 + 5 * 110 + J(), 120 + 6 * 75 + J()));
            ocrA.Add(Oc("讲台", 525, 60, 160, 36));
            ocrA.Add(Oc(Nx(50), 380, 62));
            ocrA.Add(Oc(Nx(51), 680, 57));
            ocrA.Add(Oc("1组", 380, 640));
            ocrA.Add(Oc("第一组", 300, 690));
            ocrA.Add(Oc("备注：带※为组长", 500, 720));
            ocrA.Add(Oc("讲台", 525, 60, 160, 36));
            ocrA.Add(Oc("后门", 80, 640));
            var mA = SeatChartOcrMapper.Map(ocrA, chartLay);
            Check(mA.Count == 52 && MainGrid(mA),
                $"OCR 图片版：抖动截图 48 主阵列逐格落位正确（含装饰文字清洗；共 {mA.Count} 处）");
            Check(HitAt(mA, 6, 3)?.RawText == Nx(48) && HitAt(mA, 6, 5)?.RawText == Nx(49),
                "OCR 图片版：底排加座带 (6,3) / (6,5) 落位正确");
            Check(ZoneAt(mA, "podium-left", 1)?.RawText == Nx(50) && ZoneAt(mA, "podium-right", 1)?.RawText == Nx(51),
                "OCR 图片版：讲台同行左右姓名归讲台侧加座");
            Check(!mA.Any(h => h.RawText.Contains("组") || h.RawText.Contains("备注") || h.RawText.Contains("后门")
                               || h.RawText.Contains("讲台")),
                "OCR 图片版：组标签 / 编号 / 备注 / 后门不混入姓名");

            // B）整列空位（图片里完全空白）：补空列，其后各列不错位
            var ocrB = new List<SeatOcrCandidate>();
            for (int rr = 0; rr < 6; rr++)
                for (int cc = 0; cc < 8; cc++)
                {
                    if (cc == 2) continue;
                    ocrB.Add(Oc(Nx(rr * 8 + cc), 140 + cc * 110 + J(), 120 + rr * 75 + J()));
                }
            var mB = SeatChartOcrMapper.Map(ocrB, chartLay);
            Check(mB.Count == 42 && mB.All(h => !h.IsZone && h.C != 2)
                  && HitAt(mB, 0, 0)?.RawText == Nx(0) && HitAt(mB, 0, 3)?.RawText == Nx(3)
                  && HitAt(mB, 5, 1)?.RawText == Nx(41) && HitAt(mB, 5, 3)?.RawText == Nx(43),
                $"OCR 图片版：整列空位自动补空列、其后各列不错位（{mB.Count} 人）");

            // C）带左加座列的布局：9 视觉列（左 1 为加座带）按主阵列左边界对齐，左加座列 C = -1
            var ocrLeftLay = SeatService.CreateDefaultLayout();
            ocrLeftLay.Cols = 9; ocrLeftLay.Rows = 6; ocrLeftLay.ExtraLeftCols = 1; ocrLeftLay.ExtraRightCols = 0;
            ocrLeftLay.ExtraBottomRows = 0; ocrLeftLay.ExtraSeats = new();
            SeatService.RebuildCells(ocrLeftLay);
            SeatService.SyncExtraZoneCells(ocrLeftLay);
            var ocrC = new List<SeatOcrCandidate>();
            for (int rr = 0; rr < 6; rr++)
                for (int k = 0; k < 9; k++)
                    ocrC.Add(Oc(Nx(rr * 9 + k), 100 + k * 100 + J(), 100 + rr * 70 + J()));
            var mC = SeatChartOcrMapper.Map(ocrC, ocrLeftLay);
            bool leftOk = SeatService.MainCols(ocrLeftLay) == 8 && mC.Count == 54;
            for (int rr = 0; rr < 6 && leftOk; rr++)
            {
                var band = mC.FirstOrDefault(h => !h.IsZone && h.R == rr && h.C == -1);
                if (band == null || band.RawText != Nx(rr * 9)) { leftOk = false; break; }
                for (int cc = 0; cc < 8; cc++)
                {
                    var h = HitAt(mC, rr, cc);
                    if (h == null || h.RawText != Nx(rr * 9 + cc + 1)) { leftOk = false; break; }
                }
            }
            Check(leftOk, $"OCR 图片版：带左加座列时按视觉列对齐（左加座 C=-1、主阵列不错位；{mC.Count} 处）");

            // D）拍照倾斜 2.5° + 讲台在下：先纠偏再按讲台方向翻转
            double cxD = 525, cyD = 300;
            void Rot(double deg, ref double x, ref double y)
            {
                double a = deg * Math.PI / 180.0, co = Math.Cos(a), si = Math.Sin(a);
                double dx = x - cxD, dy = y - cyD;
                x = cxD + dx * co + dy * si;
                y = cyD - dx * si + dy * co;
            }
            var ocrD = new List<SeatOcrCandidate>();
            for (int rr = 0; rr < 6; rr++)
                for (int cc = 0; cc < 8; cc++)
                {
                    double x = 140 + cc * 110 + J(), y = 120 + rr * 75 + J();
                    Rot(2.5, ref x, ref y);
                    ocrD.Add(Oc(Nx(rr * 8 + cc), x, y));
                }
            double pxD = 525, pyD = 560;
            Rot(2.5, ref pxD, ref pyD);
            ocrD.Add(Oc("讲台", pxD, pyD, 160, 36));
            var mD = SeatChartOcrMapper.Map(ocrD, chartLay);
            Check(mD.Count == 48 && MainGrid(mD, flippedV: true),
                $"OCR 图片版：拍照倾斜 2.5° + 讲台在下自动纠偏并翻转（共 {mD.Count} 处）");

            // E）无布局（默认 8×6）：按默认主阵列映射并补空列
            var mE = SeatChartOcrMapper.Map(new List<SeatOcrCandidate>
            {
                Oc("甲赵", 100, 100), Oc("甲钱", 100, 170),
                Oc("甲孙", 200, 100), Oc("甲李", 300, 100), Oc("甲周", 500, 100),
            }, null);
            Check(mE.Count == 5 && HitAt(mE, 0, 0)?.RawText == "甲赵" && HitAt(mE, 0, 1)?.RawText == "甲孙"
                  && HitAt(mE, 0, 2)?.RawText == "甲李" && HitAt(mE, 0, 4)?.RawText == "甲周"
                  && HitAt(mE, 1, 0)?.RawText == "甲钱",
                "OCR 图片版：无布局时按默认 8×6 主阵列映射并补空列");

            // F）同一列被抖动拆成两簇（470 / 515，间距大于容差但明显小于列距）：自动并回，不挤占后续列
            var ocrF = new List<SeatOcrCandidate>();
            for (int rr = 0; rr < 6; rr++)
                for (int cc = 0; cc < 8; cc++)
                {
                    double x = cc == 3 ? 515 - (rr % 2) * 45 : 140 + cc * 110;
                    ocrF.Add(Oc(Nx(rr * 8 + cc), x + J() * 0.5, 120 + rr * 75 + J()));
                }
            var mF = SeatChartOcrMapper.Map(ocrF, chartLay);
            Check(mF.Count == 48 && MainGrid(mF),
                $"OCR 图片版：同列被抖动拆成两簇时自动并回、后续列不错位（共 {mF.Count} 处）");
        }

        // 21. r348 评价方案：按标签权重计分 + 多方案保存切换
        {
            var rs = new SeatSettings();
            var rsch = SeatService.EnsureActiveReviewScheme(rs);
            Check(rs.ReviewSchemes.Count == 1 && rsch.Name == "默认方案"
                  && rsch.PraiseTags.SequenceEqual(rs.QuickPraiseTags) && rs.PraiseWeight == 1 && rs.RemindWeight == -1,
                "r348 评价方案：无方案时由旧字段迁出「默认方案」，旧标签 / 权重同步镜像");

            // 给「主动发言」+2、「说话」-3 设权重
            rsch.PraiseTagWeights["主动发言"] = 2;
            rsch.RemindTagWeights["说话"] = -3;
            SeatService.EnsureActiveReviewScheme(rs);
            Check(SeatService.ReviewWeight(rs, "praise", "主动发言") == 2
                  && SeatService.ReviewWeight(rs, "praise", "思路清晰") == 1
                  && SeatService.ReviewWeight(rs, "praise", "") == 1
                  && SeatService.ReviewWeight(rs, "reminder", "说话") == -3
                  && SeatService.ReviewWeight(rs, "reminder", "走神") == -1,
                "r348 标签权重：命中标签按标签权重，未命中标签 / 未选标签回退方案默认分");

            var rv = new ReviewsFile();
            ReviewEvent E2(string id, string sid, string kind, string tag, int pts, bool revoked = false) => new()
            {
                Id = id, StudentId = sid, Kind = kind, Tag = tag, Points = pts, Revoked = revoked,
                CreatedAt = DateTime.Today.AddHours(9)
            };
            rv.Events.Add(E2("a1", "T1", "praise", "主动发言", 1));       // +2
            rv.Events.Add(E2("a2", "T1", "praise", "思路清晰", 1));       // +1
            rv.Events.Add(E2("a3", "T1", "praise", "主动发言", 2));       // +4（2 × 2 倍）
            rv.Events.Add(E2("a4", "T1", "reminder", "说话", 1));         // -3
            rv.Events.Add(E2("a5", "T1", "reminder", "走神", 1));         // -1
            rv.Events.Add(E2("a6", "T1", "praise", "主动发言", 1, revoked: true));
            Check(SeatService.ReviewScore(rs, rv.Events[0]) == 2 && SeatService.ReviewScore(rs, rv.Events[2]) == 4
                  && SeatService.ReviewScore(rs, rv.Events[3]) == -3,
                "r348 单条计分：标签权重 × 分值倍数（主动发言 +2、2 倍 +4、说话 -3）");
            var tRoster = new SeatRoster();
            tRoster.Students.Add(new SeatStudent { StudentId = "T1", Name = "甲", Status = "active" });
            var tGroups = SeatService.EnsureDefaultScheme(new MemberGroupsFile());
            string tGid = tGroups.Active!.Groups[0].Id;
            SeatService.SetGroupMembers(tGroups, tGid, new[] { "T1" });
            var tBoard = SeatService.ComputeStudentScores(tRoster, tGroups, rv, rs, null);
            Check(tBoard.Count == 1 && tBoard[0].Score == 3,
                $"r348 个人榜按标签权重汇总（应 = 3，实际 {tBoard.FirstOrDefault()?.Score}）");
            var gs = SeatService.ComputeGroupScores(tGroups, rv, rs, null);
            Check(gs.First(g => g.GroupId == tGid).Score == tBoard[0].Score,
                "r348 小组得分与个人分之和一致");
            var tw = SeatService.StudentReviewWeights(rv, "T1", rs);
            Check(tw.PraiseScore == 7 && tw.RemindScore == -4,
                $"r348 四角加权分同口径（表扬 +7 / 提醒 -4，实际 {tw.PraiseScore}/{tw.RemindScore}）");

            // 多方案：新建「复习课」（默认 3 / -2，标签权重不同）并切换
            rs.ReviewSchemes.Add(new ReviewScheme
            {
                Id = "rs_review", Name = "复习课", PraiseWeight = 3, RemindWeight = -2,
                PraiseTags = new List<string> { "主动发言", "抢答" },
                RemindTags = new List<string> { "说话" },
                PraiseTagWeights = new Dictionary<string, int> { ["抢答"] = 4 },
                RemindTagWeights = new Dictionary<string, int> { ["说话"] = -5 }
            });
            rs.ActiveReviewSchemeId = "rs_review";
            SeatService.EnsureActiveReviewScheme(rs);
            Check(rs.PraiseWeight == 3 && rs.RemindWeight == -2 && rs.QuickPraiseTags.Contains("抢答")
                  && SeatService.ReviewWeight(rs, "praise", "抢答") == 4
                  && SeatService.ReviewWeight(rs, "praise", "主动发言") == 3
                  && SeatService.ReviewWeight(rs, "reminder", "说话") == -5
                  && SeatService.ReviewWeight(rs, "reminder", "走神") == -2,
                "r348 切换评价方案：标签、标签权重、默认分立即按新方案生效并镜像旧字段");
            var tBoard2 = SeatService.ComputeStudentScores(tRoster, tGroups, rv, rs, null);
            // 主动发言（1+2 倍）×3 = 9；思路清晰未设权重 ×3 = 3；说话 -5；走神 -2 → 5
            Check(tBoard2[0].Score == 5, $"r348 切换方案后历史得分按新方案重算（应 = 5，实际 {tBoard2[0].Score}）");

            // 归一化：负号纠正（表扬正 / 提醒负）、权重表缺标签自动补、权重 0 清除、Id 补齐
            var dirty = new SeatSettings
            {
                ReviewSchemes = new List<ReviewScheme>
                {
                    new()
                    {
                        Id = "", Name = "  手改  ", PraiseWeight = -2, RemindWeight = 4,
                        PraiseTags = new List<string> { " 认真 ", "认真", "" },
                        RemindTags = new List<string> { "迟到" },
                        PraiseTagWeights = new Dictionary<string, int> { ["认真"] = -5, ["草稿"] = 3, ["零"] = 0 },
                        RemindTagWeights = new Dictionary<string, int> { ["迟到"] = 6 }
                    }
                }
            };
            var nd = SeatStore.Normalize(dirty);
            var nsch = nd.ReviewSchemes[0];
            Check(nd.ReviewSchemes.Count == 1 && nd.ActiveReviewSchemeId == nsch.Id && nsch.Id.Length > 0
                  && nsch.Name == "手改" && nsch.PraiseWeight == 2 && nsch.RemindWeight == -4,
                "r348 Normalize：方案 Id / 名称 / 默认分符号规范化");
            Check(nsch.PraiseTags.SequenceEqual(new[] { "认真", "草稿" }) && nsch.PraiseTagWeights["认真"] == 5
                  && nsch.PraiseTagWeights["草稿"] == 3 && !nsch.PraiseTagWeights.ContainsKey("零")
                  && nsch.RemindTagWeights["迟到"] == -6,
                "r348 Normalize：标签去重去空白、权重表缺的标签补进标签池、权重符号按类型纠正、0 权重清除");
        }

        Console.WriteLine($"=== 座位表断言：{_pass} 通过 / {_fail} 失败 ===");
        if (_fail > 0) Environment.ExitCode = 1;
    }
}
