using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>辅导清单聚合行（按学生；v0.9）。</summary>
public class CoachingRow
{
    public string StudentId { get; set; } = "";
    public string StudentName { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string ClassSortKey => GradeConst.ClassSortKey(ClassKey);
    public string ExamNo { get; set; } = "";
    /// <summary>最近一条备注的状态。</summary>
    public string Status { get; set; } = "待跟进";
    public int NoteCount { get; set; }
    public string LatestText { get; set; } = "";
    public string LatestSubject { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    /// <summary>当前考次本科临界类型（冲 A+ / 守线…；无则空）。</summary>
    public string CriticalGroup { get; set; } = "";
    public decimal? Score { get; set; }
    public string Band { get; set; } = "";
    public decimal? Gap { get; set; }
    public StudentNote? Latest { get; set; }
}

/// <summary>
/// 辅导备注 / 辅导清单（v0.9）：只读写本机成绩册，按学生聚合（姓名 + 考号 关联跨考次）。
/// 可见性：科任老师默认只看本科备注；成绩口径打开 SubjectSeeOtherNotes 后可看别科备注。
/// </summary>
public static class GradeNotes
{
    public static string NewId() => GradeStore.NewtonId("note");

    /// <summary>科任可见性：本科 / 通用备注恒可见；别科备注仅当 SubjectSeeAllSubjects? 不——只看 SubjectSeeOtherNotes 开关。</summary>
    public static bool CanView(GradeSettings st, StudentNote n, bool isSubjectTeacher, string? mySubject)
    {
        if (!isSubjectTeacher) return true;
        if (st.SubjectSeeOtherNotes) return true;
        string mine = GradeConst.NormSubject(mySubject ?? "");
        string theirs = GradeConst.NormSubject(n.Subject ?? "");
        return mine.Length == 0 || theirs.Length == 0 || mine == theirs;
    }

    /// <summary>某学生的全部可见备注（跨考次：StableId / StudentId 相同，或 姓名 + 考号 相同）。</summary>
    public static List<StudentNote> ForStudent(GradeBook book, string studentId, string? studentName, string? examNo,
        bool isSubjectTeacher, string? mySubject, string? stableId = null)
    {
        var st = book.Settings ?? new GradeSettings();
        string sid = stableId ?? book.Students.FirstOrDefault(s => s.Id == studentId)?.StableId ?? "";
        return book.Notes
            .Where(n => (sid.Length > 0 && n.StableId == sid)
                        || n.StudentId == studentId
                        || GradeConst.SameStudent(n.StudentName, n.ExamNo, studentName, examNo))
            .Where(n => CanView(st, n, isSubjectTeacher, mySubject))
            .OrderByDescending(n => n.UpdatedAt, StringComparer.Ordinal)
            .ThenByDescending(n => n.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>新增或更新一条备注（Id 为空 = 新增）。成功后返回 Id。</summary>
    public static bool Save(GradeBook book, StudentNote note, out string error)
    {
        error = "";
        if (book == null) { error = "成绩册为空"; return false; }
        var text = (note.Text ?? "").Trim();
        if (text.Length == 0) { error = "备注内容不能为空。"; return false; }
        if (text.Length > 2000) { error = "备注最多 2000 字，请精简。"; return false; }
        var status = (note.Status ?? "").Trim();
        if (!GradeConst.NoteStatuses.Contains(status)) status = "待跟进";
        var stu = book.Students.FirstOrDefault(s => s.Id == note.StudentId);
        // 允许传入的是跨考次匹配到的旧 StudentId：只要能按姓名 + 考号对上一位学生
        if (stu == null && !string.IsNullOrWhiteSpace(note.StudentName))
            stu = book.Students.FirstOrDefault(s => s.Name == note.StudentName && s.ExamNo == note.ExamNo);
        if (stu == null && book.Students.Count > 0 && !string.IsNullOrWhiteSpace(note.StudentId))
        { error = "找不到这名学生（可能已被删除考次）。"; return false; }
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        StudentNote target;
        if (string.IsNullOrWhiteSpace(note.Id))
        {
            note.Id = NewId();
            target = note;
            book.Notes.Add(target);
        }
        else
        {
            target = book.Notes.FirstOrDefault(n => n.Id == note.Id);
            if (target == null) { note.Id = NewId(); target = note; book.Notes.Add(target); }
        }
        target.StudentId = note.StudentId;
        target.StudentName = string.IsNullOrWhiteSpace(note.StudentName) ? (stu?.Name ?? "") : note.StudentName.Trim();
        target.ExamNo = string.IsNullOrWhiteSpace(note.ExamNo) ? (stu?.ExamNo ?? "") : note.ExamNo.Trim();
        target.StableId = string.IsNullOrWhiteSpace(note.StableId) ? (stu?.StableId ?? "") : note.StableId.Trim();
        target.ClassKey = string.IsNullOrWhiteSpace(note.ClassKey) ? (stu?.ClassKey ?? "") : note.ClassKey.Trim();
        target.ExamId = note.ExamId ?? "";
        target.Subject = GradeConst.NormSubject(note.Subject ?? "");
        target.Status = status;
        target.Text = text;
        target.Author = string.IsNullOrWhiteSpace(note.Author) ? "本机" : note.Author.Trim();
        target.Source = string.IsNullOrWhiteSpace(note.Source) ? "手工" : note.Source.Trim();
        target.UpdatedAt = now;
        return true;
    }

    public static bool Delete(GradeBook book, string id)
    {
        var n = book.Notes.FirstOrDefault(x => x.Id == id);
        if (n == null) return false;
        book.Notes.Remove(n);
        return true;
    }

    public static string StatusOf(GradeBook book, string studentId, string? name, string? examNo)
    {
        var n = book.Notes.Where(x => x.StudentId == studentId || GradeConst.SameStudent(x.StudentName, x.ExamNo, name, examNo))
            .OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).FirstOrDefault();
        return n?.Status ?? "";
    }

    /// <summary>辅导清单：按学生聚合（状态 = 最近一条；临界类型取选定考次 / 科目）。</summary>
    public static List<CoachingRow> BuildRoster(GradeBook book, GradeExam? exam, string subject, string? classKey,
        bool isSubjectTeacher, string? mySubject)
    {
        var st = book.Settings ?? new GradeSettings();
        var visible = book.Notes.Where(n => CanView(st, n, isSubjectTeacher, mySubject)).ToList();
        if (visible.Count == 0) return new List<CoachingRow>();

        // 当前考次 / 科目的临界映射（按 姓名 + 考号）
        var critMap = new List<(string Name, string ExamNo, CriticalStudent C, string ClassKey, decimal? Score, string Band)>();
        if (exam != null)
        {
            var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
                && (subject.Length == 0 || s.Subject == subject)
                && (classKey == null || classKey.Length == 0 || s.ClassKey == classKey)).ToList();
            var stuMap = book.Students.ToDictionary(s => s.Id, s => s);
            foreach (var sh in sheets)
            {
                var crit = GradeCalculator.Critical(sh).GroupBy(c => c.StudentId).ToDictionary(g => g.Key, g => g.First());
                foreach (var kv in crit)
                {
                    if (!stuMap.TryGetValue(kv.Key, out var stu)) continue;
                    if (classKey != null && classKey.Length > 0 && stu.ClassKey != classKey) continue;
                    var row = sh.Rows.FirstOrDefault(r => r.StudentId == kv.Key);
                    critMap.Add((stu.Name, stu.ExamNo, kv.Value, stu.ClassKey, row?.Score, kv.Value.Band));
                }
            }
        }

        var groups = visible.GroupBy(n => n.ExamNo.Length > 0 ? n.ExamNo + "|" + n.StudentName : n.StudentId);
        var rows = new List<CoachingRow>();
        foreach (var g in groups)
        {
            var ordered = g.OrderByDescending(n => n.UpdatedAt, StringComparer.Ordinal).ThenByDescending(n => n.Id, StringComparer.Ordinal).ToList();
            var latest = ordered[0];
            if (classKey != null && classKey.Length > 0 && latest.ClassKey != classKey) continue;
            var row = new CoachingRow
            {
                StudentId = latest.StudentId,
                StudentName = latest.StudentName,
                ClassKey = latest.ClassKey,
                ExamNo = latest.ExamNo,
                Status = latest.Status,
                NoteCount = ordered.Count,
                LatestText = latest.Text,
                LatestSubject = latest.Subject,
                UpdatedAt = latest.UpdatedAt,
                Latest = latest
            };
            var hit = critMap.FirstOrDefault(x => x.Name == row.StudentName && x.ExamNo == row.ExamNo);
            if (hit.C != null)
            {
                row.CriticalGroup = hit.C.Group;
                row.Score = hit.Score;
                row.Band = hit.Band;
                row.Gap = hit.C.Gap;
            }
            rows.Add(row);
        }
        return rows.OrderBy(r => StatusOrder(r.Status))
            .ThenBy(r => r.ClassKey, GradeConst.ClassComparer)
            .ThenBy(r => r.ExamNo, StringComparer.Ordinal)
            .ThenBy(r => r.StudentName, StringComparer.Ordinal).ToList();
    }

    static int StatusOrder(string s) => Array.IndexOf(GradeConst.NoteStatuses, s) is int i && i >= 0 ? i : 9;
}
