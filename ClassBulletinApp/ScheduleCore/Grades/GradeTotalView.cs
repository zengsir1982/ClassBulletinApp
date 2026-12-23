using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Grades;

/// <summary>
/// v1.7：统计科目里的「总分 / 总分A / 总分B」虚拟成绩单。
/// <para>成绩册总分存在 <see cref="ExamTotal"/>（由单科合成或导入），没有对应的 <see cref="ExamSheet"/>；
/// 本类按总分标签与总分等级线生成虚拟单科成绩单，让总览 / 明细 / 临界生 / 成长轨迹 / 辅导复用同一套统计口径。</para>
/// <para>虚拟成绩单只存在于内存，不写回 GradeBook，不会污染真实单科成绩单。</para>
/// </summary>
public static class GradeTotalView
{
    public const string LabelRaw = "总分";
    public const string LabelA = "总分A";
    public const string LabelB = "总分B";
    /// <summary>统计科目下拉里的显示顺序（用户口径：总分、总分A、总分B）。</summary>
    public static readonly string[] Labels = { LabelRaw, LabelA, LabelB };

    public static bool IsTotalSubject(string? subj)
        => subj == LabelRaw || subj == LabelA || subj == LabelB;

    public static string KeyOf(string subj)
        => subj == LabelA ? GradeConst.CompA : subj == LabelB ? GradeConst.CompB : GradeConst.CompRaw;

    public static decimal? ScoreOf(ExamTotal t, string subj)
        => subj == LabelA ? t.TotalA : subj == LabelB ? t.TotalB : t.TotalRaw;

    public static int? ClassRankOf(ExamTotal t, string subj)
        => subj == LabelA ? t.ClassRankA : subj == LabelB ? t.ClassRankB : t.ClassRankRaw;

    public static int? SchoolRankOf(ExamTotal t, string subj)
        => subj == LabelA ? t.SchoolRankA : subj == LabelB ? t.SchoolRankB : t.SchoolRankRaw;

    public static int? LeagueRankOf(ExamTotal t, string subj)
        => subj == LabelA ? t.LeagueRankA : subj == LabelB ? t.LeagueRankB : t.LeagueRankRaw;

    /// <summary>本场（可选限定可见班）实际有分的总分标签；没有总分数据时下拉不出现这些项。</summary>
    public static List<string> AvailableLabels(GradeBook book, GradeExam exam, IEnumerable<string>? allowedClasses = null)
    {
        if (book == null || exam == null) return new List<string>();
        var allow = allowedClasses?.ToHashSet(StringComparer.Ordinal);
        var rows = book.Totals.Where(t => t.ExamId == exam.Id
            && (allow == null || allow.Contains(t.ClassKey))).ToList();
        return Labels.Where(l => rows.Any(t => ScoreOf(t, l) != null)).ToList();
    }

    /// <summary>指定考次 / 总分标签的满分：优先合成规则的 FullScore（总分A/B 默认 600），
    /// 总分（原始）取该考次可见班各科满分之和；用于得分率折线，不参与排名。</summary>
    public static decimal FullScoreOf(GradeBook book, GradeExam exam, string subj, IEnumerable<string>? classes = null)
    {
        string key = KeyOf(subj);
        var rule = book.Settings.CompositeRules?.FirstOrDefault(r => r.Key == key);
        if (rule != null && rule.FullScore > 0) return rule.FullScore;
        if (key != GradeConst.CompRaw) return 600m;
        var allow = classes?.ToHashSet(StringComparer.Ordinal);
        var sheets = book.Sheets.Where(s => s.ExamId == exam.Id && s.Kind == GradeConst.KindSubject
            && (allow == null || allow.Contains(s.ClassKey))).ToList();
        if (sheets.Count == 0) return 0m;
        return sheets.GroupBy(s => s.ClassKey, StringComparer.Ordinal)
            .Max(g => g.GroupBy(s => s.Subject, StringComparer.Ordinal).Sum(sg => sg.First().FullScore));
    }

    /// <summary>按总分标签生成虚拟成绩单（每个有总分数据的班一张）。</summary>
    public static List<ExamSheet> VirtualSheets(GradeBook book, GradeExam exam, string subj,
        IEnumerable<string>? onlyClasses = null)
    {
        var res = new List<ExamSheet>();
        if (book == null || exam == null || !IsTotalSubject(subj)) return res;
        string key = KeyOf(subj);
        var allow = onlyClasses?.ToHashSet(StringComparer.Ordinal);
        var bands = exam.TotalBands?.FirstOrDefault(b => b.Key == key)?.Bands ?? new List<Band>();
        decimal full = FullScoreOf(book, exam, subj, allow);
        decimal margin = book.Settings.CriticalMargin > 0 ? book.Settings.CriticalMargin : 4m;
        var grouped = book.Totals.Where(t => t.ExamId == exam.Id
                && (allow == null || allow.Contains(t.ClassKey)))
            .GroupBy(t => t.ClassKey, StringComparer.Ordinal)
            .OrderBy(g => g.Key, GradeConst.ClassComparer);
        foreach (var g in grouped)
        {
            var rows = new List<ScoreRow>();
            foreach (var t in g)
            {
                var sc = ScoreOf(t, subj);
                if (sc == null) continue;
                rows.Add(new ScoreRow
                {
                    StudentId = t.StudentId, Score = sc, Status = GradeConst.StatusOk,
                    ClassRank = ClassRankOf(t, subj), SchoolRank = SchoolRankOf(t, subj),
                    LeagueRank = LeagueRankOf(t, subj)
                });
            }
            if (rows.Count == 0) continue;
            res.Add(new ExamSheet
            {
                Id = $"__total|{exam.Id}|{key}|{g.Key}",
                ExamId = exam.Id, ClassKey = g.Key, Kind = GradeConst.KindSubject,
                CompositeKey = key, Subject = subj, FullScore = full,
                Bands = bands.Select(b => new Band { Name = b.Name, MinScore = b.MinScore, BandText = b.BandText,
                    TargetCount = b.TargetCount, Direction = b.Direction }).ToList(),
                BandSource = "总分等级线", TargetSource = "总分目标",
                CriticalMargin = margin, ZeroCounts = book.Settings.CountZeroAsAttended,
                Rows = rows
            });
        }
        return res;
    }

    /// <summary>返回一份带虚拟总分成绩单的成绩册副本（供成长轨迹跨考次复用，绝不改原 book）。</summary>
    public static GradeBook WithVirtualSheets(GradeBook book, string subj)
    {
        if (book == null || !IsTotalSubject(subj)) return book;
        var extra = new List<ExamSheet>();
        foreach (var exam in book.Exams)
            extra.AddRange(VirtualSheets(book, exam, subj));
        var copy = new GradeBook
        {
            SchemaVersion = book.SchemaVersion,
            Students = book.Students, Exams = book.Exams, Sheets = book.Sheets.Concat(extra).ToList(),
            Totals = book.Totals, Settings = book.Settings, FullScoreTemplates = book.FullScoreTemplates,
            ItemSets = book.ItemSets, ItemStats = book.ItemStats, Notes = book.Notes,
            Roster = book.Roster, LastImportNote = book.LastImportNote
        };
        return copy;
    }
}
