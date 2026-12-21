using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>编辑分数（v0.9）：校验 + 写回成绩行；保存后统一按口径重算等级线 / 目标 / 临界 / 合成总分。</summary>
public static class GradeEditor
{
    public static bool Validate(decimal? score, bool absent, decimal fullScore, out string error)
    {
        error = "";
        if (fullScore <= 0) { error = "满分必须大于 0。"; return false; }
        if (absent) return true;
        if (score == null) return true; // 清空 = 未录
        if (score.Value < 0 || score.Value > fullScore)
        {
            error = $"分数要在 0–{fullScore:0.##} 之间（当前 {score.Value:0.##}）。";
            return false;
        }
        if (decimal.Round(score.Value, 2) != score.Value)
        {
            error = "分数最多保留两位小数。";
            return false;
        }
        return true;
    }

    /// <summary>改一条成绩（不改盘、不重算）。absent=true 记缺考；score=null 且非缺考记未录。</summary>
    public static bool SetScore(GradeBook book, ExamSheet sh, string studentId, decimal? score, bool absent, out string error)
    {
        error = "";
        if (sh == null) { error = "成绩单为空。"; return false; }
        if (sh.Kind != GradeConst.KindSubject) { error = "只能编辑单科成绩单（合成总分自动重算）。"; return false; }
        if (book.Students.All(s => s.Id != studentId)) { error = "找不到这名学生（名册里没有）。"; return false; }
        if (!Validate(score, absent, sh.FullScore, out error)) return false;

        var row = sh.Rows.FirstOrDefault(r => r.StudentId == studentId);
        if (row == null)
        {
            row = new ScoreRow { StudentId = studentId, Status = GradeConst.StatusEmpty };
            sh.Rows.Add(row);
        }
        if (absent)
        {
            row.Score = null;
            row.Status = GradeConst.StatusAbsent;
        }
        else if (score == null)
        {
            row.Score = null;
            row.Status = GradeConst.StatusEmpty;
        }
        else
        {
            row.Score = score.Value;
            row.Status = GradeConst.StatusOk;
        }
        row.BandFromSource = null;
        row.BandVersion = "";
        sh.Edited = true;
        sh.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        return true;
    }

    /// <summary>编辑保存后统一重算：默认等级线 / 目标（手填线与导入目标保留）、合成总分。</summary>
    public static void AfterScoreChange(GradeBook book, GradeExam exam)
    {
        GradeCalculator.RecalcBands(book, exam);
        GradeImporter.RecomputeTotals(book, exam);
    }

    /// <summary>批量改分：全部先校验，任何一条不合法则一条都不写（保持原值）。</summary>
    public static bool BatchSet(GradeBook book, ExamSheet sh, IEnumerable<(string StudentId, decimal? Score, bool Absent)> items,
        out string error, out int changed)
    {
        error = ""; changed = 0;
        var list = items.ToList();
        foreach (var it in list)
        {
            if (!Validate(it.Score, it.Absent, sh.FullScore, out var e))
            {
                error = e;
                return false;
            }
            if (book.Students.All(s => s.Id != it.StudentId))
            {
                error = "要改分数的学生不在名册里。";
                return false;
            }
        }
        foreach (var it in list)
        {
            var row = sh.Rows.FirstOrDefault(r => r.StudentId == it.StudentId);
            decimal? oldScore = row?.Score;
            string oldStatus = row?.Status ?? GradeConst.StatusEmpty;
            if (!SetScore(book, sh, it.StudentId, it.Score, it.Absent, out var e))
            {
                error = e;
                return false;
            }
            row = sh.Rows.First(r => r.StudentId == it.StudentId);
            if (oldScore != row.Score || oldStatus != row.Status) changed++;
        }
        return true;
    }
}
