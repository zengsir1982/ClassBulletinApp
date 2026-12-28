using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 座位表名单导入：.cbroster（主格式）/ xlsx / csv + 图片版对照落位的候选匹配辅助。
/// <para>只读身份字段（StableId / 学号 / 姓名），绝不读成绩、绝不写外部文件。</para>
/// </summary>
public static class SeatImporter
{
    public static List<RosterExchangeStudent> Import(string path, out string error)
    {
        error = "";
        try
        {
            if (!File.Exists(path)) { error = "文件不存在"; return new(); }
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".cbroster" or ".json")
            {
                var f = SeatStore.ReadRosterExchange(path);
                if (f == null) { error = "名单文件格式不符（需要 cbbroster/1）"; return new(); }
                return f.Students.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
            }
            if (ext == ".csv") return ImportCsv(path, out error);
            if (ext is ".xlsx" or ".xlsm") return ImportXlsx(path, out error);
            error = "支持 .cbroster / .xlsx / .csv（图片版请用「对照落位」）";
            return new();
        }
        catch (Exception ex) { error = "读取失败：" + ex.Message; return new(); }
    }

    static (int No, int Name) FindHeader(string[] cells)
    {
        int no = -1, name = -1;
        for (int i = 0; i < cells.Length; i++)
        {
            string h = (cells[i] ?? "").Trim().Replace(" ", "");
            if (name < 0 && (h.Contains("姓名") || h.Contains("学生姓名") || h == "名字")) name = i;
            else if (no < 0 && (h.Contains("学号") || h.Contains("考号") || h.Contains("编号"))) no = i;
        }
        if (name < 0)
        {
            // 无表头时按常见的「学号在前、姓名在后」猜测：取文本最长非数字列
            for (int i = 0; i < cells.Length; i++)
            {
                string v = (cells[i] ?? "").Trim();
                if (v.Length >= 2 && v.Length <= 6 && v.All(c => char.IsLetter(c) || char.IsHighSurrogate(c) || c == '·'))
                { name = i; break; }
            }
            if (name < 0) name = Math.Min(1, cells.Length - 1);
        }
        return (no, name);
    }

    static List<RosterExchangeStudent> ImportCsv(string path, out string error)
    {
        error = "";
        string text;
        try { text = File.ReadAllText(path, Encoding.UTF8); }
        catch { text = File.ReadAllText(path, Encoding.Default); }
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        var rows = lines.Select(l => l.TrimStart('\uFEFF').Split(',')).ToList();
        if (rows.Count == 0) { error = "CSV 为空"; return new(); }
        var (no, name) = FindHeader(rows[0]);
        bool hasHeader = name >= 0 && name < rows[0].Length && rows[0][name].Contains("姓名");
        var res = new List<RosterExchangeStudent>();
        foreach (var r in rows.Skip(hasHeader ? 1 : 0))
        {
            string nm = name < r.Length ? r[name].Trim().Trim('"') : "";
            if (nm.Length == 0 || nm.Contains("姓名")) continue;
            string num = no >= 0 && no < r.Length ? r[no].Trim().Trim('"') : "";
            res.Add(new RosterExchangeStudent { StableId = num.Length > 0 ? num : "nm:" + nm, StudentNo = num, Name = nm });
        }
        return res;
    }

    static List<RosterExchangeStudent> ImportXlsx(string path, out string error)
    {
        error = "";
        using var wb = ExcelFile.OpenRead(path);
        var ws = wb.Worksheets.FirstOrDefault();
        if (ws == null) { error = "Excel 无工作表"; return new(); }
        var used = ws.RangeUsed();
        if (used == null) { error = "Excel 为空"; return new(); }
        var rows = used.Rows().Select(r => r.Cells().Select(c => c.GetString().Trim()).ToArray()).ToList();
        if (rows.Count == 0) { error = "Excel 为空"; return new(); }
        var (no, name) = FindHeader(rows[0]);
        bool hasHeader = name >= 0 && name < rows[0].Length
            && (rows[0][name].Contains("姓名") || rows[0][name].Contains("名字"));
        var res = new List<RosterExchangeStudent>();
        foreach (var r in rows.Skip(hasHeader ? 1 : 0))
        {
            string nm = name < r.Length ? r[name].Trim() : "";
            if (nm.Length == 0 || nm.Contains("姓名")) continue;
            string num = no >= 0 && no < r.Length ? r[no].Trim() : "";
            res.Add(new RosterExchangeStudent { StableId = num.Length > 0 ? num : "nm:" + nm, StudentNo = num, Name = nm });
        }
        return res;
    }

    /// <summary>
    /// 名单一对一模糊匹配（图片版对照落位 / OCR 候选提示用）。
    /// 返回置信度档位：high（精确/去空格完全一致）、mid（编辑距离 ≤1 或包含）、low（编辑距离 ≤2 / 首字母）；不自动新建学生。
    /// </summary>
    public static (SeatStudent? Student, string Level, double Score) MatchStudent(string raw, IEnumerable<SeatStudent> roster)
    {
        string s = NormalizeName(raw);
        if (s.Length == 0) return (null, "none", 0);
        SeatStudent? best = null;
        int bestDist = int.MaxValue;
        string bestLevel = "none";
        foreach (var st in roster.Where(x => x.IsActive))
        {
            string cand = NormalizeName(st.Name);
            if (cand.Length == 0) continue;
            if (s == cand) return (st, "high", 1.0);
            int d = EditDistance(s, cand);
            string level = d <= 1 && Math.Min(s.Length, cand.Length) >= 2 ? "mid"
                         : d <= 2 && Math.Min(s.Length, cand.Length) >= 3 ? "low"
                         : (s.Length >= 2 && (cand.Contains(s) || s.Contains(cand))) ? "low" : "";
            if (level.Length == 0) continue;
            if (d < bestDist || (d == bestDist && best == null))
            {
                best = st; bestDist = d; bestLevel = level;
            }
        }
        if (best == null) return (null, "none", 0);
        double score = bestLevel == "mid" ? Math.Max(0.65, 1.0 - bestDist * 0.2) : 0.5;
        return (best, bestLevel, score);
    }

    public static string NormalizeName(string? s)
        => new string((s ?? "").Where(c => !char.IsWhiteSpace(c) && c != '·' && c != '•').ToArray());

    static int EditDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) dp[i, 0] = i;
        for (int j = 0; j <= m; j++) dp[0, j] = j;
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
                dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                                    dp[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return dp[n, m];
    }
}
