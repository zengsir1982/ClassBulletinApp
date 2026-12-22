using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 某个任教班「板上现在是什么」的摘要：作业公示 / 缺交名单 / 今天值日。
/// <para>★ 数据只认<b>教室机上报的内容快照</b>（<c>board/&lt;班&gt;/snapshots</c>），
/// 绝不读本机的 homework.json / duty.json —— 那三份文件是按「本机当前配置班级」存的一份，
/// 拿它当任教班现场，等于把别班的内容显示成你的。</para>
/// </summary>
/// <summary>一条便签的标题色 / 正文色（#RRGGBB，空 = 跟随主题）。纯字符串，核心层不碰 WPF。</summary>
public sealed class NoteStyleColor
{
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
}

public sealed class ClassBoardDigest
{
    public string ClassKey { get; init; } = "";

    /// <summary>是否读到了教室机快照。false 时 <see cref="Problem"/> 一定不为空。</summary>
    public bool HasSnapshot { get; init; }

    /// <summary>快照生成时间（教室机写文件的时间）。</summary>
    public DateTime SnapshotAt { get; init; }

    /// <summary>上报这台快照的教室机名，便于老师判断是哪间教室。</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>读不到快照的原因（未启用同步 / 教室机没上报 / 读取失败），空表示正常。</summary>
    public string Problem { get; init; } = "";

    /// <summary>作业公示：「科目 · 内容」。</summary>
    public List<string> Homework { get; init; } = new();

    /// <summary>缺交名单：「科目 · 学生」。</summary>
    public List<string> Missing { get; init; } = new();

    /// <summary>今天的值日：「岗位 · 姓名」（「每天」的岗位也算今天）。</summary>
    public List<string> Duty { get; init; } = new();

    /// <summary>与 <see cref="Homework"/> 一一对应的便签颜色（工作台卡片「跟随便签」用）。</summary>
    public List<NoteStyleColor> HomeworkColors { get; init; } = new();
    /// <summary>与 <see cref="Missing"/> 一一对应的便签颜色。</summary>
    public List<NoteStyleColor> MissingColors { get; init; } = new();
    /// <summary>与 <see cref="Duty"/> 一一对应的便签颜色。</summary>
    public List<NoteStyleColor> DutyColors { get; init; } = new();
}

/// <summary>
/// 按班读教室机快照（内容同步的 <c>snapshots</c> 目录），带内存缓存。
/// <para>★ 这个操作要过共享盘 / FTP，<b>绝不能挂在 UI 线程的刷新链上</b>：
/// 调用方必须在后台线程跑，界面先用 <see cref="Peek"/> 拿缓存顶着。</para>
/// <para>★ 缓存按班记 TTL（默认 90 秒）：老师在「今日」页来回切标签不该每次都去读盘，
/// 但也不能一直显示十分钟前的现场。过期后再读，读失败也用上次的好数据兜着。</para>
/// </summary>
public static class ClassBoardProbe
{
    /// <summary>缓存存活秒数。太小会反复读共享盘，太大则现场会滞后。</summary>
    public const int DefaultMaxAgeSeconds = 90;

    static readonly object Gate = new();
    static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// 诊断注入：替换「读教室机快照」这一步（<c>--qa-check</c> 用来模拟远程读卡住，验 Peek 不被锁住）。
    /// 正式运行恒为 <c>null</c>，走 <see cref="BoardSyncService.LoadRemoteSnapshot"/>。
    /// </summary>
    public static Func<string, (BoardSnapshot? Snapshot, string Message)>? RemoteReaderForDiag { get; set; }

    sealed class CacheEntry
    {
        public ClassBoardDigest Digest = new();
        public DateTime FetchedAt;
    }

    /// <summary>只查缓存，不读盘。界面第一次渲染用它，没有就返回 null（显示「正在读取」）。</summary>
    public static ClassBoardDigest? Peek(string? classKey)
    {
        string ck = (classKey ?? "").Trim();
        if (ck.Length == 0) return null;
        lock (Gate) return Cache.TryGetValue(ck, out var hit) ? hit.Digest : null;
    }

    /// <summary>
    /// 取某个班的现场摘要：缓存新鲜就直接返回，否则读一次教室机快照。
    /// <para>★ 请在后台线程调用；不会抛异常，读不到的原因写在 <see cref="ClassBoardDigest.Problem"/>。</para>
    /// </summary>
    public static ClassBoardDigest Get(string? classKey, int maxAgeSeconds = DefaultMaxAgeSeconds,
        DateTime? today = null)
    {
        string ck = (classKey ?? "").Trim();
        if (ck.Length == 0)
            return new ClassBoardDigest { Problem = "没有班级" };

        var now = DateTime.Now;
        lock (Gate)
        {
            if (Cache.TryGetValue(ck, out var hit) &&
                (now - hit.FetchedAt).TotalSeconds < Math.Max(1, maxAgeSeconds))
                return hit.Digest;
        }

        // ★ 共享盘 / FTP 的读取绝不能在锁里做：后台探测一旦卡在不可达数据源上（每请求 8~20 秒超时），
        //   UI 线程刷新工作台会调 Peek() 拿缓存，若等同一把锁就会一起冻结到超时结束 ——
        //   这正是「点登录后十几秒才出控制面板」（FTP 在家连不上学校时必现、关掉 FTP 就正常）的根因。
        //   锁只留给内存里的缓存读写（微秒级），I/O 在锁外跑，界面永远拿上次缓存先渲染。
        ClassBoardDigest digest;
        try
        {
            var reader = RemoteReaderForDiag;
            if (reader == null && !BoardSyncService.IsEnabled)
            {
                digest = new ClassBoardDigest { ClassKey = ck, Problem = "这台机器没有启用内容同步" };
            }
            else
            {
                var (snap, msg) = reader != null ? reader(ck) : BoardSyncService.LoadRemoteSnapshot(ck);
                digest = snap != null
                    ? Parse(snap, ck, today ?? DateTime.Today)
                    : new ClassBoardDigest
                    {
                        ClassKey = ck,
                        Problem = string.IsNullOrWhiteSpace(msg) ? "教室机还没有上报现场" : msg.Trim()
                    };
            }
        }
        catch (Exception ex)
        {
            digest = new ClassBoardDigest { ClassKey = ck, Problem = "读取失败：" + ex.Message };
        }

        lock (Gate)
        {
            Cache[ck] = new CacheEntry { Digest = digest, FetchedAt = DateTime.Now };
        }
        return digest;
    }

    /// <summary>清缓存（改完内容 / 诊断用）。</summary>
    public static void Clear()
    {
        lock (Gate) Cache.Clear();
    }

    /// <summary>
    /// 把一份快照解析成摘要。★ 纯函数：诊断可以喂一份假快照直接断言，不碰共享盘。
    /// </summary>
    public static ClassBoardDigest Parse(BoardSnapshot? snap, string classKey, DateTime date)
    {
        string ck = (classKey ?? "").Trim();
        if (snap == null)
            return new ClassBoardDigest { ClassKey = ck, Problem = "教室机还没有上报现场" };

        var homework = new List<string>();
        var homeworkColors = new List<NoteStyleColor>();
        foreach (var it in snap.For(BoardSyncConsts.EntityHomework))
        {
            string subject = Field(it, "subject");
            string content = Field(it, "content");
            if (subject.Length == 0 && content.Length == 0) continue;
            homework.Add(subject.Length == 0 ? content : subject + " · " + content);
            homeworkColors.Add(new NoteStyleColor
            { Title = StyleColor(it, "subject"), Body = StyleColor(it, "content") });
        }

        var missing = new List<string>();
        var missingColors = new List<NoteStyleColor>();
        foreach (var it in snap.For(BoardSyncConsts.EntityMissing))
        {
            string subject = Field(it, "subject");
            string students = Field(it, "students");
            if (subject.Length == 0 && students.Length == 0) continue;
            missing.Add(subject.Length == 0 ? students : subject + " · " + students);
            missingColors.Add(new NoteStyleColor
            { Title = StyleColor(it, "subject"), Body = StyleColor(it, "students") });
        }

        var duty = new List<string>();
        var dutyColors = new List<NoteStyleColor>();
        foreach (var it in snap.For(BoardSyncConsts.EntityDuty))
        {
            if (!WorkspaceCards.IsTodayDuty(Field(it, "day"), date)) continue;
            string what = Field(it, "duty");
            string names = Field(it, "names");
            if (what.Length == 0 && names.Length == 0) continue;
            duty.Add(names.Length == 0 ? (what.Length == 0 ? "值日" : what)
                                       : what.Length == 0 ? names : what + " · " + names);
            dutyColors.Add(new NoteStyleColor
            { Title = StyleColor(it, "duty"), Body = StyleColor(it, "names") });
        }

        return new ClassBoardDigest
        {
            ClassKey = ck,
            HasSnapshot = true,
            SnapshotAt = snap.CreatedAt,
            DeviceName = (snap.DeviceName ?? "").Trim(),
            Homework = homework,
            Missing = missing,
            Duty = duty,
            HomeworkColors = homeworkColors,
            MissingColors = missingColors,
            DutyColors = dutyColors
        };
    }

    static string Field(BoardSnapshotItem? it, string key)
        => it?.Fields != null && it.Fields.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";

    /// <summary>便签某个字段的颜色；没设色 / 老快照没有 Styles 都返回空串（= 跟随主题）。</summary>
    static string StyleColor(BoardSnapshotItem it, string key)
        => it.Styles != null && it.Styles.TryGetValue(key, out var s) ? (s?.Color ?? "").Trim() : "";
}
