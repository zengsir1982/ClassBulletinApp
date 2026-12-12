using System;
using System.Collections.Generic;

namespace ScheduleCore.Models;

/// <summary>
/// 教室机「认班变更」回执（r263）：这台机器最近被改成过哪个班、谁改的、走的是哪条闸门。
///
/// <para><b>为什么不塞进 <see cref="UpdateReceipt"/></b>：那份文件每轮检查更新都会整份重写，
/// 改班记录会被下一轮覆盖掉；而「为了保住一条记录去伪造一份带旧字段的更新回执」，
/// 又会让发布端把从未上报过的机器判成「数据异常」（没有目标包摘要）。</para>
///
/// <para>所以走<b>独立的文件</b> <c>status/c-&lt;设备Id&gt;.json</c>：只有真的改过班的机器才有这个文件，
/// 一年也就几台几次，不占空间；而且能保留最近 <see cref="ClassKeyReceiptService.MaxHistory"/> 条历史。</para>
///
/// <para>所有字段都是不可信输入（共享盘 / FTP 谁都能写），读取端必须做类型与长度校验。</para>
/// </summary>
public class ClassKeyReceipt
{
    /// <summary>结构版本，将来加字段时用于兼容。</summary>
    public int Rev { get; set; } = 1;

    /// <summary>本机递增序号（每次改班 +1）。发布端据此识别「恢复了备份」这种倒退。</summary>
    public long Seq { get; set; }

    /// <summary>与班级内容同步共用的稳定设备 Id（<c>BoardSyncService.EnsureActorId()</c>）。</summary>
    public string ActorId { get; set; } = "";

    /// <summary>机器名（换机会变，只做线索，不做主键）。</summary>
    public string DeviceName { get; set; } = "";

    /// <summary>上报时的程序版本（用于发现「教室机程序太旧」）。</summary>
    public string AppVersion { get; set; } = "";

    /// <summary>本机写入时间。只用于显示 —— 教室机墙钟常不准，判断真假不看它。</summary>
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 改班历史，<b>[0] 是最新一条</b>，最多保留 <c>MaxHistory</c> 条。
    /// 复用本机审计用的 <see cref="ClassKeyChangeRecord"/>，这样「本机看到的」和「发布端收到的」是同一份结构。
    /// </summary>
    public List<ClassKeyChangeRecord> History { get; set; } = new();
}
