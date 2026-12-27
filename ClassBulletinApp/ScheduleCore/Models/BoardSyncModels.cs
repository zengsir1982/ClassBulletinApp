using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace ScheduleCore.Models;

/// <summary>
/// 班级内容同步（二期）的常量与状态名。
///
/// <para>★ 红线：这里的一切都走共享根目录下的 <c>board/</c> 子目录，
/// 与发布链根目录的 <c>manifest.json</c> / <c>data.cbpack</c> 完全隔离；
/// 主包 <c>SchedulePackage</c> 也永远不打包作业 / 缺交 / 本班通知。</para>
///
/// <para>★ 无锁共享目录/FTP 的唯一写规则：<b>每台设备只新建自己独占的文件，从不改写别人的文件</b>。
/// 撤回不是「改原消息」，而是再发一条 <c>revoke</c> 新消息；回执也只新建，不覆盖。</para>
/// </summary>
public static class BoardSyncConsts
{
    public const string Root = "board";
    public const string Messages = "messages";
    public const string Receipts = "receipts";
    public const string Snapshots = "snapshots";
    /// <summary>归档桶：只写不读（读端永远不 LIST 它们），用来把旧文件挪出活跃目录。</summary>
    public const string ArchiveMessages = "messages-archive";
    public const string ArchiveReceipts = "receipts-archive";
    public const string StateFile = "board_sync.json";
    public const int Rev = 1;

    public const string EntityHomework = "homework";
    public const string EntityMissing = "missing";
    public const string EntityNotice = "notice";

    /// <summary>
    /// 值日生安排。与作业 / 缺交完全同一套逻辑（一条 = 某一天的某个岗位 + 值日生），
    /// 只是字段换成 星期 / 值日内容 / 值日生。
    /// </summary>
    public const string EntityDuty = "duty";

    /// <summary>
    /// 座位包独立订单（v0.7）：整包覆盖 roster / seating / member_groups，
    /// 永不免确认直接写入，不放宽自动落地白名单。
    /// </summary>
    public const string EntitySeatPlan = "seatplan";

    public const string OpUpsert = "upsert";
    public const string OpDelete = "delete";
    public const string OpRevoke = "revoke";

    public const string DecReplace = "replace";
    public const string DecAppend = "append";
    public const string DecIgnore = "ignore";
    public const string DecDelete = "delete";
    public const string DecKeep = "keep";

    public const string StSent = "已发出";
    public const string StDelivered = "已送达";
    public const string StSeen = "已阅";
    public const string StApplied = "已应用";
    public const string StVerified = "已核对";
    public const string StIgnored = "已忽略";
    public const string StExpired = "已过期";
    public const string StConflict = "冲突";
    public const string StRetry = "待重试";
    public const string StRevoked = "已撤回";

    public const string RcDelivered = "delivered";
    public const string RcSeen = "seen";
    public const string RcIgnored = "ignored";
    public const string RcApplied = "applied";
    public const string RcConflict = "conflict";
    public const string RcVerified = "verified";

    /// <summary>教室机现场撤回了这次替换 / 删除，原文已还原。教师机见到它把台账标成「已撤回」。</summary>
    public const string RcRestored = "restored";

    public const string DirOut = "out";
    public const string DirIn = "in";

    /// <summary>教师机看到的状态顺序（用于核对视图排序）。</summary>
    public static readonly string[] StatusOrder =
    {
        StSent, StDelivered, StSeen, StApplied, StVerified, StConflict, StIgnored, StExpired, StRetry, StRevoked
    };

    public static string EntityName(string? entity) => entity switch
    {
        EntityHomework => "作业公示",
        EntityMissing => "缺交名单",
        EntityNotice => "本班通知",
        EntityDuty => "值日安排",
        EntitySeatPlan => "座位表",
        _ => entity ?? "?"
    };

    /// <summary>四种内容类型的固定顺序（界面下拉 / 卡片 / 预览统一用这一份，别各处硬编码）。</summary>
    public static readonly string[] AllEntities =
        { EntityHomework, EntityMissing, EntityDuty, EntityNotice };

    public static string OpName(string? op) => op switch
    {
        OpUpsert => "新增 / 修改",
        OpDelete => "删除",
        OpRevoke => "撤回",
        _ => op ?? "?"
    };

    /// <summary>
    /// 裁决按钮文案（给「要做选择的人」看）。
    /// ★ 括号里说的是<b>结果</b>，不是机制：教室机上原来那条还在不在。
    ///   两条并列时必须成对写 —— 只有一边带括号，读的人得自己推另一半，那才是难懂的根源。
    /// </summary>
    public static string DecisionName(string? d) => d switch
    {
        DecReplace => "替换原条（原条删掉）",
        DecAppend => "另加一条（原条保留）",
        DecIgnore => "忽略",
        DecDelete => "删掉原条",
        DecKeep => "保持不动",
        _ => d ?? "?"
    };

    /// <summary>
    /// 同一裁决的短形式（给已经发生的事做记录：列表行、状态条、回执）。
    /// 列表一行里塞括号说明会把摘要挤没，所以这里不带括号。
    /// </summary>
    public static string DecisionShort(string? d) => d switch
    {
        DecReplace => "替换原条",
        DecAppend => "另加一条",
        DecIgnore => "忽略",
        DecDelete => "删掉原条",
        DecKeep => "保持不动",
        _ => d ?? "?"
    };

    /// <summary>推荐项的按钮加这个前缀，比「（推荐）」省 3 个字，识别度还更高。</summary>
    public const string RecommendedMark = "★ ";

    /// <summary>裁决按钮的悬停说明：一句话讲清点下去教室机会变成什么样。</summary>
    public static string DecisionTip(string? d) => d switch
    {
        DecAppend => "推荐：教室里原来那条不动，另加一条新的，两条都留着，不会丢内容。",
        DecReplace => "用这条盖掉教室里原来那条，原条会被删掉（可在台账里撤回）。",
        DecIgnore => "不采用这条内容，并回执告知教师机，这条消息到此结束。",
        DecDelete => "把教室里那条删掉。",
        DecKeep => "什么都不动，这条消息保持在待处理里。",
        _ => ""
    };

    /// <summary>删除类变更单只能二选一，不能「增加」出一条已删的东西。</summary>
    public static string[] DecisionsFor(string? op)
        => op == OpDelete ? new[] { DecDelete, DecKeep } : new[] { DecAppend, DecReplace, DecIgnore };

    /// <summary>字段键 → 中文标签（回执 / 详情排版统一用这一处，别在界面里硬编码）。</summary>
    public static string FieldLabel(string key) => key switch
    {
        "subject" => "科目",
        "content" => "内容",
        "students" => "缺交学生",
        "title" => "标题",
        "day" => "星期",
        "duty" => "值日内容",
        "names" => "值日生",
        "bold" => "加粗",
        "color" => "颜色",
        "sizeLevel" => "字号档位",
        "pinned" => "置顶",
        "due" => "截止日期",
        _ => key
    };

    /// <summary>
    /// 把字段字典排成给人看的多行文本：一行一个字段、中文标签、空值显示「（空）」。
    /// 原来拼接成一长串 subject：xxx　content：xxx 是回执难读的主因。
    /// </summary>
    public static string FormatFields(IDictionary<string, string>? fields, string indent = "")
    {
        if (fields == null || fields.Count == 0) return indent + "（无内容）";
        // 内容字段优先、格式字段靠后，读的人先看到「改了什么」
        var order = new[] { "subject", "day", "students", "title", "content", "duty", "names",
                            "due", "bold", "color", "sizeLevel", "pinned" };
        var keys = fields.Keys
            .OrderBy(k => { int i = Array.IndexOf(order, k); return i < 0 ? 99 : i; })
            .ThenBy(k => k, StringComparer.Ordinal);
        return string.Join("\n", keys.Select(k =>
        {
            string v = fields[k] ?? "";
            if (k == "bold" || k == "pinned") v = v == "true" ? "是" : "否";
            if (v.Length == 0) v = "（空）";
            return indent + FieldLabel(k) + "：" + v;
        }));
    }

    /// <summary>给列表 / 下拉用的一行摘要，长文本截断。</summary>
    public static string Brief(IDictionary<string, string>? fields)
    {
        if (fields == null || fields.Count == 0) return "（空条目）";
        // 值日的第一段是「星期」（它占了作业里「科目」的位置）
        string main = fields.TryGetValue("subject", out var s) ? s ?? ""
                    : fields.TryGetValue("day", out var d) ? d ?? "" : "";
        string body = fields.TryGetValue("content", out var c) ? c ?? ""
                    : fields.TryGetValue("students", out var st) ? st ?? ""
                    : fields.TryGetValue("title", out var t) ? t ?? ""
                    : fields.TryGetValue("duty", out var du) ? du ?? "" : "";
        // 值日生名单跟在内容后面一段：「周一：扫地、拖地｜张三、李四」
        if (fields.TryGetValue("names", out var nm) && !string.IsNullOrWhiteSpace(nm))
        {
            string names = nm.Replace('\n', ' ').Replace('\r', ' ').Trim();
            body = body.Trim().Length > 0 ? body.Trim() + "｜" + names : names;
        }
        body = body.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (body.Length > 42) body = body[..42] + "…";
        return string.IsNullOrWhiteSpace(main) ? body : main + "：" + body;
    }

    /// <summary>「一次安排一周」在变更单里的固定星期标签（占 Fields["day"]，让老版也能读懂这是一条值日单）。</summary>
    public const string WeekDayTag = "整周";

    /// <summary>一周逐日摘要（单行，进 Fields["names"]，参与核对）。</summary>
    public static string WeekRowsBrief(System.Collections.Generic.IEnumerable<BoardDutyRow>? rows)
    {
        var list = (rows ?? Array.Empty<BoardDutyRow>()).ToList();
        if (list.Count == 0) return "（空周表）";
        return string.Join("；", list.Select(r =>
        {
            string body = ((r.Duty ?? "").Trim() + "｜" + (r.Names ?? "").Trim()).Trim('｜');
            return (r.Day ?? "").Trim() + (body.Length > 0 ? "：" + body : "");
        }));
    }

    /// <summary>一周逐日明细（多行，只给人看，不参与核对）。</summary>
    public static string WeekRowsText(System.Collections.Generic.IEnumerable<BoardDutyRow>? rows)
    {
        var list = (rows ?? Array.Empty<BoardDutyRow>()).ToList();
        if (list.Count == 0) return "（空周表）";
        return string.Join("\n", list.Select(r =>
            (r.Day ?? "").Trim() + "　" + (r.Duty ?? "").Trim() + "｜" + (r.Names ?? "").Trim()));
    }

    /// <summary>
    /// 逐格补丁的易读排版：按星期归并，一天一行 —— 「周一：扫地 张三；拖地 李四」。
    /// <para>★ 与 <see cref="WeekRowsText"/> 的区别：那个一格一行（矩阵下会有二三十行，全屏卡片塞不下），
    /// 这个按天归并后最多八九行，专供全屏提醒卡片。两者都只给人看，不进字段快照。</para>
    /// </summary>
    public static string WeekPatchText(System.Collections.Generic.IEnumerable<BoardDutyRow>? rows)
    {
        var list = (rows ?? Array.Empty<BoardDutyRow>()).ToList();
        if (list.Count == 0) return "（空周表）";
        var sb = new StringBuilder();
        foreach (var g in list.GroupBy(r => (r.Day ?? "").Trim(), StringComparer.Ordinal))
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(g.Key).Append('：');
            bool first = true;
            foreach (var r in g)
            {
                if (!first) sb.Append('；');
                first = false;
                string duty = (r.Duty ?? "").Trim();
                string names = (r.Names ?? "").Trim();
                if (duty.Length > 0) sb.Append(duty).Append(' ');
                // 「-」= 清空那一格，念「-」没人看得懂，写成「（清空）」
                sb.Append(names == "-" ? "（清空）" : names);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 周安排的字段快照：仍用 day/duty/names 三个键，让台账、回执、核对、摘要都能走老排版，
    /// 逐日明细放在 <c>names</c> 里（<see cref="WeekRowsBrief"/>）。
    /// </summary>
    public static System.Collections.Generic.Dictionary<string, string> WeekFields(
        System.Collections.Generic.IEnumerable<BoardDutyRow> rows)
    {
        var list = rows.ToList();
        // 从 r242 起 WeekRows 的一行 = 一个「格子」而不是「一天」（矩阵下同一天可以有好几个岗位），
        // 所以这里按 day 去重算天数，否则「共 3 天」会变成「共 9 格」的谎话。
        int days = list.Select(r => (r.Day ?? "").Trim()).Distinct(StringComparer.Ordinal).Count();
        return new System.Collections.Generic.Dictionary<string, string>
        {
            ["day"] = WeekDayTag,
            ["duty"] = "共 " + days + " 天",
            ["names"] = WeekRowsBrief(list)
        };
    }

    /// <summary>周安排在教室机裁决栏里的按钮文字（普通「另加一条 / 替换原条」会让人以为只改一天）。</summary>
    public static string WeeklyDecisionName(string? d, bool cellPatch = false) => d switch
    {
        // 逐格覆盖：只动表里写到的格子，所以不能说「追加整周（原表保留）」——
        // 电教管理员看到「追加」会担心教室里多出一整周重复值日，其实一格都不会多。
        DecAppend when cellPatch => "按格子写入（其余不动）",
        DecAppend => "追加整周（原表保留）",
        DecReplace => "整表换成这周（原表删掉）",
        DecIgnore => "忽略",
        _ => DecisionName(d)
    };

    /// <summary>
    /// 整周裁决的摘要用短标签（列表行 / 状态条）。
    /// <para>★ 与 <see cref="WeeklyDecisionName"/> 一样分两套：按钮上带结果说明，摘要里只留动词 ——
    /// 一行里再塞括号会把「谁发的、改了什么」全挤没。</para>
    /// </summary>
    public static string WeeklyDecisionShort(string? d, bool cellPatch) => d switch
    {
        DecAppend when cellPatch => "按格写入",
        DecReplace when cellPatch => "整表换掉",
        DecAppend => "追加整周",
        DecReplace => "整表换新",
        _ => DecisionShort(d)
    };

    /// <summary>整周裁决的悬停说明：说清这次到底动教室机的哪些格子。</summary>
    public static string WeeklyDecisionTip(string? d, bool cellPatch) => d switch
    {
        DecAppend when cellPatch =>
            "推荐：只把表里填了人名的格子写进教室机值日表，填「-」的清空，没填的格子一概不动；" +
            "整张值日表会先存档，随时可以整周撤回。",
        DecReplace when cellPatch =>
            "把教室机整张值日表换成发布的那几格（其余格子会被清空）；旧表完整存档，可整周撤回。",
        _ => DecisionTip(d)
    };

    /// <summary>
    /// 把「字段 → 样式」排成人话，一行一个字段：<c>科目样式：加粗 · 特大 · 红色</c>。
    /// 界面 / 回执共用这一处，别在窗里自己拼。
    /// </summary>
    public static string FormatStyles(IDictionary<string, BoardTextStyle>? styles, string indent = "")
    {
        if (styles == null || styles.Count == 0) return "";
        var order = new[] { "subject", "day", "students", "duty", "names", "title", "content" };
        return string.Join("\n", styles.Keys
            .OrderBy(k => { int i = Array.IndexOf(order, k); return i < 0 ? 99 : i; })
            .ThenBy(k => k, StringComparer.Ordinal)
            .Select(k => indent + FieldLabel(k) + "样式：" + (styles[k]?.Caption ?? "")));
    }
}

/// <summary>
/// 一条字段的富文本样式（加粗 / 颜色 / 字号档位），变更单与教室机快照共用。
///
/// <para>★ 按「字段名 → 样式」存：作业 = subject / content；缺交 = subject / students。
/// <b>缺少某个键 = 沿用教室机该字段现在的样式</b>，绝不悄悄把用户自己调过的格式压回默认。</para>
///
/// <para>★ 为什么不再用平铺的 bold / color / sizeLevel：那三个键只够描述「内容」一套格式，
/// 而作业的科目名和正文是分别可调的（<c>SubjectStyle</c> / <c>ContentStyle</c>），
/// 旧格式传到教室机必然丢一半。</para>
/// </summary>
public class BoardTextStyle
{
    public bool Bold { get; set; }
    public string Color { get; set; } = "";
    public int SizeLevel { get; set; } = HwTextStyle.ExtraLargeLevel;

    public static BoardTextStyle From(TextStyle? s) => s == null
        ? new BoardTextStyle()
        : new BoardTextStyle { Bold = s.Bold, Color = s.Color ?? "", SizeLevel = s.SizeLevel };

    public TextStyle ToTextStyle() => new()
    {
        Bold = Bold,
        Color = Color ?? "",
        SizeLevel = Math.Clamp(SizeLevel, 0, HwTextStyle.Sizes.Length - 1)
    };

    public bool SameAs(BoardTextStyle? o)
        => o != null && o.Bold == Bold && (o.Color ?? "") == (Color ?? "") && o.SizeLevel == SizeLevel;

    [JsonIgnore]
    public string LevelName
        => HwTextStyle.LevelNames[Math.Clamp(SizeLevel, 0, HwTextStyle.LevelNames.Length - 1)];

    /// <summary>给人看的短描述，如「加粗 · 特大 · 红色」。</summary>
    [JsonIgnore]
    public string Caption => (Bold ? "加粗 · " : "") + LevelName + " · " + HwTextStyle.ColorName(Color);
}

/// <summary>确定性 Id / 签名工具。两端独立算出同一个值，绝不能用随机 Guid 当条目 Id。</summary>
public static class BoardSyncIds
{
    public static string Hash(string raw)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw ?? "")))
                  .ToLowerInvariant();

    public static string New(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N")[..12];

    // ---------------- 文件名契约（seq + 定长尾部 guid，见《同步协议改造_决策记录》） ----------------

    /// <summary>14 位定长时间戳：字典序即时间序，用于文件名前缀与水位比较。</summary>
    public static string Seq(DateTime at)
        => (at.Year < 2000 ? DateTime.Now : at).ToString("yyyyMMddHHmmss");

    /// <summary>从 <c>m-&lt;guid12&gt;</c> / <c>rc-&lt;guid12&gt;</c> 这类 Id 里取尾部 12 位。</summary>
    public static string Guid12Of(string? id)
    {
        string s = (id ?? "").Trim();
        int i = s.LastIndexOf('-');
        if (i >= 0 && s.Length - i - 1 == 12) return s[(i + 1)..];
        return s.Length >= 12 ? s[^12..] : Hash(s)[..12];
    }

    /// <summary>
    /// 消息文件名：<c>m-&lt;seq14&gt;-&lt;actorId&gt;-&lt;msgGuid12&gt;.json</c>。
    /// <para>★ actorId 允许含 '-'，所以只做「定长前缀 + 定长尾部」解析，中间段不切分。</para>
    /// </summary>
    public static string MessageFileName(string actorId, string msgId, DateTime at)
        => "m-" + Seq(at) + "-" + (actorId ?? "") + "-" + Guid12Of(msgId) + ".json";

    /// <summary>
    /// 回执文件名：<c>r-&lt;seq14&gt;-&lt;actorId&gt;-&lt;msgGuid12&gt;-&lt;rcGuid12&gt;.json</c>。
    /// <para>★ 回执自己的 guid 放最后、被回执的消息 guid 放它前面：两侧都能定长取，中间 actorId 不参与解析。</para>
    /// </summary>
    public static string ReceiptFileName(string actorId, string msgId, string receiptId, DateTime at)
        => "r-" + Seq(at) + "-" + (actorId ?? "") + "-" + Guid12Of(msgId) + "-" + Guid12Of(receiptId) + ".json";

    /// <summary>前缀是不是 14 位数字 + '-'（新格式的判定，旧文件一律不满足）。</summary>
    static bool HasSeqPrefix(string name, out string seq)
    {
        seq = "";
        if (name.Length < 16) return false;
        for (int i = 0; i < 14; i++) if (!char.IsDigit(name[i])) return false;
        if (name[14] != '-') return false;
        seq = name[..14];
        return true;
    }

    /// <summary>
    /// 解析消息文件名。返回 true = 认得出是消息（含旧格式），<paramref name="seq"/> 为空表示无序号。
    /// <para>旧格式 <c>m-&lt;actorId&gt;-m-&lt;guid&gt;.json</c> 的末尾 12 位仍是 guid，
    /// 所以「尾部定长」这一招对新旧都成立，只有 seq 拿不到。</para>
    /// </summary>
    public static bool TryParseMessageName(string name, out string seq, out string msgId)
    {
        seq = ""; msgId = "";
        if (string.IsNullOrEmpty(name)) return false;
        if (!name.StartsWith("m-", StringComparison.Ordinal)) return false;
        if (!name.EndsWith(".json", StringComparison.Ordinal)) return false;

        string body = name[2..^5];                 // 去掉 "m-" 与 ".json"
        if (body.Length < 12) return false;

        string tail = body[^12..];
        if (tail.Any(c => !Uri.IsHexDigit(c))) return false;
        msgId = "m-" + tail;

        // 新格式：seq 在 "m-" 之后；旧格式第一位就不是数字，seq 留空
        HasSeqPrefix(body, out seq);
        return true;
    }

    /// <summary>
    /// 解析回执文件名。只认新格式；旧格式 <c>r-&lt;actorId&gt;-m-&lt;msgGuid&gt;-&lt;decision&gt;.json</c>
    /// 末尾是 decision 不是 guid，无法定长解析 → 返回 false（调用方计入 legacy，跳过不读）。
    /// </summary>
    public static bool TryParseReceiptName(string name, out string seq, out string msgId, out string receiptId)
    {
        seq = ""; msgId = ""; receiptId = "";
        if (string.IsNullOrEmpty(name)) return false;
        if (!name.StartsWith("r-", StringComparison.Ordinal)) return false;
        if (!name.EndsWith(".json", StringComparison.Ordinal)) return false;

        string body = name[2..^5];
        if (!HasSeqPrefix(body, out seq)) return false;       // 旧格式回执：直接放弃
        // body = seq14 '-' actorId '-' msg12 '-' rc12  → 最短 14+1+0+1+12+1+12 = 41
        if (body.Length < 41) return false;

        string rc = body[^12..];
        if (rc.Any(c => !Uri.IsHexDigit(c))) return false;
        if (body[^13] != '-') return false;

        string msg = body[^25..^13];
        if (msg.Any(c => !Uri.IsHexDigit(c))) return false;
        if (body[^26] != '-') return false;

        receiptId = "rc-" + rc;
        msgId = "m-" + msg;
        return true;
    }

    /// <summary>班级目录名只用 ASCII：中文班名在 GBK FTP 上会乱码。</summary>
    public static string ClassFolder(string classKey) => "c-" + Hash(classKey ?? "")[..12];

    /// <summary>「增加」派生的新 Id：同一变更单在任何机器上重放都得到同一 Id（幂等）。</summary>
    public static string DerivedItemId(string? parent, string msgId)
        => (string.IsNullOrWhiteSpace(parent) ? "new" : parent) + "#" + Hash(msgId)[..8];

    /// <summary>
    /// 条目当前值的签名（base 校验用）。字段顺序固定，避免字典枚举顺序造成假漂移。
    /// <para>★ 样式也进签名：只改颜色 / 字号、文字一字不动，也必须算「变过」，
    /// 否则教师机会以为教室机没动过，直接覆盖掉对方调好的格式。</para>
    /// </summary>
    public static string Signature(string entity, string itemId, IDictionary<string, string>? fields,
                                   IDictionary<string, BoardTextStyle>? styles = null)
    {
        var sb = new StringBuilder();
        sb.Append(entity).Append('|').Append(itemId).Append('|');
        if (fields != null)
        {
            foreach (var k in fields.Keys.OrderBy(k => k, StringComparer.Ordinal))
                sb.Append(k).Append('=').Append(fields[k] ?? "").Append(';');
        }
        if (styles != null && styles.Count > 0)
        {
            sb.Append("|fmt|");
            foreach (var k in styles.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                var st = styles[k] ?? new BoardTextStyle();
                sb.Append(k).Append(':').Append(st.Bold ? '1' : '0').Append(',')
                  .Append(st.SizeLevel).Append(',').Append(st.Color ?? "").Append(';');
            }
        }
        return Hash(sb.ToString())[..16];
    }
}

/// <summary>
/// 结构化变更单：教师机只发「改哪一条、改成什么」，绝不发整张作业表。
/// 教室机是本机数据的唯一写者，按条目 Id 应用。
/// </summary>
/// <summary>
/// 「一次安排一周」里的一天：星期 / 值日内容 / 值日生。
/// <para>★ 一周表格里<b>空行会跳过</b>，只有填了内容或名单的行才进变更单 —— 老师常常只安排周一到周五。</para>
/// </summary>
public class BoardDutyRow
{
    public string Day { get; set; } = "";
    public string Duty { get; set; } = "";
    /// <summary>
    /// 这一格的值日生。
    /// <para>★ 逐格覆盖模式（<see cref="BoardChangeOrder.DutyCellPatch"/>）下：
    /// 有人名 = 覆盖该格；<c>-</c> = 清空该格。留空的格子根本不会进 <c>WeekRows</c>，即「不动」。</para>
    /// </summary>
    public string Names { get; set; } = "";
}

public class BoardChangeOrder
{
    public int Rev { get; set; } = BoardSyncConsts.Rev;
    public string MsgId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string ClassFolder { get; set; } = "";

    public string Entity { get; set; } = BoardSyncConsts.EntityHomework;
    public string Op { get; set; } = BoardSyncConsts.OpUpsert;

    /// <summary>目标条目稳定 Id；新增时可空（教室机派生）。</summary>
    public string ItemId { get; set; } = "";

    /// <summary>教师机看到的条目当前值签名；教室机应用前比对，不一致 = base 漂移。</summary>
    public string BaseSignature { get; set; } = "";

    /// <summary>字段快照：作业 = subject/content；缺交 = subject/students；通知 = title/content/pinned。</summary>
    public Dictionary<string, string> Fields { get; set; } = new();

    /// <summary>
    /// 字段级富文本样式（字段名 → 加粗 / 颜色 / 字号）。
    /// <para>作业 = subject / content；缺交 = subject / students；通知没有样式。
    /// <b>缺键 = 沿用教室机该字段现有样式</b>，空字典 = 老变更单，行为与升级前完全一致。</para>
    /// </summary>
    public Dictionary<string, BoardTextStyle> Styles { get; set; } = new();

    /// <summary>
    /// 「一次安排一周」的逐日内容。空 = 普通单条值日安排（老行为一点不变）。
    /// <para>★ 一周只用<b>一张</b>变更单：教室机只裁决一次、台账只有一条、撤回也是整周一起撤。
    /// 按天拆成 7 条会让电教管理员连点 7 次，且没法整周一起撤回。</para>
    /// </summary>
    public List<BoardDutyRow> WeekRows { get; set; } = new();

    /// <summary>
    /// 整周值日按<b>格子覆盖</b>，而不是「整表替换 / 追加」。
    /// <para>★ 语义：<c>WeekRows</c> 里出现的 (星期, 岗位) 才动，没出现的格子一概不碰；
    /// 有人名 = 覆盖，<c>-</c> = 清空。这样重发同一份表是幂等的，不会像「追加」那样把
    /// 同一格的人名越堆越多（"张三" + 重发"李四" → "张三、李四"）。</para>
    /// <para>★ 老教室机反序列化时忽略这个字段 → 退回老的「追加」行为，不崩、不丢数据。</para>
    /// </summary>
    public bool DutyCellPatch { get; set; }

    /// <summary>
    /// 教师机指定「直接增加」：教室机收到本班通知后自动按「增加」落地并回执，
    /// <b>不需要电教管理员在收件箱里点确认</b>。
    /// <para>★ 只对「本班通知 + 新增」「整周值日 + 逐格覆盖」有效；替换 / 删除仍必须人工裁决 ——
    /// 自动落地的都只是新增或逐格覆盖，不整表抹掉教室机原有内容，所以不违反「教室机本地修改」这条铁律。</para>
    /// <para>★ 教室机仍可用 <c>AppSettings.BoardSyncAutoApply</c> 整体关掉这个能力；
    /// 关掉后这类单会退回普通收件箱，绝不丢消息。</para>
    /// </summary>
    public bool AutoApply { get; set; }

    /// <summary>
    /// 本班通知的截止时间（null = 长期有效）。发布时由老师选「今天 / 3 天后 / 1 周后 / 1 月后 / 长期」。
    /// <para>★ 教室机落地时原样写进 <c>Notification.DueAt</c>，<b>按这份绝对时间判断到期</b>，
    /// 不再按天换算 —— 否则教师机今天发、教室机三天后才拉到，会一收到就快过期。</para>
    /// </summary>
    public DateTime? DueAt { get; set; }

    /// <summary>
    /// 教师机指定「覆盖同标题的旧通知」：教室机落地时，把同班范围内标题相同且仍在显示的旧通知打墓碑，
    /// 再写入新的这条。
    /// <para>★ 由发布老师逐条决定，<b>默认 false</b> —— 勾错的代价是「上周还没过期的重要通知被静默顶掉」，
    /// 比「多一条重复」严重得多。</para>
    /// <para>★ 只对通知生效；置顶的旧通知不覆盖（老师置顶 = 这条要留着）。</para>
    /// </summary>
    public bool OverwriteSame { get; set; }

    public string Sender { get; set; } = "";
    public string SenderRole { get; set; } = "";
    public string SenderSubject { get; set; } = "";
    public string ValidDay { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? RevokeOf { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>教师机选中目标条目时，教室机那条内容的原文（给人看，回执里显示「替换了什么」）。</summary>
    public string TargetText { get; set; } = "";

    /// <summary>目标是否来自教室机内容快照（false = 本机条目 / 人工指定，base 校验要区别对待）。</summary>
    public bool FromSnapshot { get; set; }

    /// <summary>
    /// 发送方要求「课间全屏提醒」：教室机在非上课时间用整屏大字卡片强提示一次，
    /// 让全班当场注意到（普通变更单只弹右下角小卡片）。
    /// <para>只是<b>请求</b>：教室机还要满足三个条件才会真的全屏 —— 本机允许全屏提醒、
    /// 当前是课间 / 放学后、由教室机默认身份（电教管理员）接收。上课时间绝不打断课堂。</para>
    /// </summary>
    public bool ForceBreakReminder { get; set; }

    /// <summary>
    /// 发送方要求这条全屏强提醒<b>停留等待电教管理员直接裁决</b>（另加一条 / 替换原条 / 忽略），
    /// 不再按 15 秒自动关闭。
    /// <para>★ 默认 false：老消息与未勾选的强提醒仍走原「课表变化全屏窗」，行为不变。</para>
    /// <para>★ 只在 <see cref="ForceBreakReminder"/> 为 true 时有意义；与 AutoApply / NoRemind 互斥。</para>
    /// <para>★ 老客户端反序列化时忽略这个新字段，不会崩。</para>
    /// </summary>
    public bool WaitDecision { get; set; }

    /// <summary>
    /// 发送方明确允许<b>上课期间</b>也弹提示卡 / 全屏提醒（特殊情况才用）。
    /// <para>★ 默认 false：老单没有这个字段，教室机上课期间照旧静默入档，行为不变。</para>
    /// <para>发布窗「提醒时机」下拉选「上课也提醒」时写入，且必须由老师二次确认；
    /// 只在 <see cref="ForceBreakReminder"/> 也为 true 时才有实际效果（即确属强提醒）。</para>
    /// </summary>
    public bool AllowDuringClass { get; set; }

    /// <summary>
    /// 发送方要求这条单<b>不弹任何提醒</b>（既不提示卡也不全屏），只静默入档。
    /// <para>★ 默认 false 保证老单照旧弹提示卡；发布窗「提醒时机」选「不提醒」时写入。</para>
    /// </summary>
    public bool NoRemind { get; set; }

    /// <summary>
    /// 课间全屏提醒要显示的<b>完整正文</b>（含标题、正文以及本次新增的字段，例如截止日期）。
    /// <para>★ 与 <see cref="Summary"/> 分开：Summary 是台账里的一行摘要（「新增 作业公示：语文：…」），
    /// 直接拿来全屏念 / 显示会丢掉后半段内容。发布窗不再让老师另填「提醒内容」，
    /// 而是把「这次发出去的完整内容」自动放这里。</para>
    /// <para>★ 老变更单没有这个字段，反序列化后为空串；教室机收集全屏文本时回退到 <see cref="Summary"/>，
    /// 历史消息不会突然变成空白卡片。</para>
    /// </summary>
    public string ForceText { get; set; } = "";

    /// <summary>
    /// 语音播报文本（空 = 不播报）。教师机在发布窗勾「🔊 语音提醒」后填入，
    /// 教室机收到这条变更单时用系统语音朗读一遍（讲台离得远也听得见）。
    /// </summary>
    public string VoiceText { get; set; } = "";

    /// <summary>
    /// 语音播报时机：true = 收到就播（上课时间也播，紧急通知用）；
    /// false = 课间 / 放学后才播（默认，上课时间先排队，绝不打断课堂）。
    /// </summary>
    public bool VoiceImmediate { get; set; }

    [JsonIgnore] public bool IsDelete => Op == BoardSyncConsts.OpDelete;
    [JsonIgnore] public bool IsRevoke => Op == BoardSyncConsts.OpRevoke;
    /// <summary>座位包独立订单（整包覆盖，必须人工确认）。</summary>
    public string SeatPackageJson { get; set; } = "";

    /// <summary>是不是「一次安排一周」的整周值日单。</summary>
    [JsonIgnore] public bool IsWeeklyDuty => Entity == BoardSyncConsts.EntityDuty && WeekRows.Count > 0;
    [JsonIgnore] public bool IsSeatPlan => Entity == BoardSyncConsts.EntitySeatPlan;
    [JsonIgnore] public string FileName => BoardSyncIds.MessageFileName(ActorId, MsgId, CreatedAt);
    [JsonIgnore] public string DisplayFields => BoardSyncConsts.FormatFields(Fields);
}

/// <summary>
/// 全屏强提醒提示项：从 LastPullForce 里取代裸字符串，带 MsgId 才能直接裁决。
/// <para>只活在内存中，不进台账 JSON、不进共享目录。</para>
/// </summary>
public sealed class BoardForcePrompt
{
    public string MsgId { get; set; } = "";
    public string Text { get; set; } = "";
    public bool AllowDuringClass { get; set; }
    public bool WaitDecision { get; set; }
}

/// <summary>
/// 回执：教室机应用（或忽略）后只新建一份，绝不改写。
/// 「已阅」不是「已改好」的凭证 —— 只有 applied / verified 才代表条目真的落地。
/// </summary>
public class BoardReceipt
{
    public int Rev { get; set; } = BoardSyncConsts.Rev;
    public string ReceiptId { get; set; } = "";
    public string MsgId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string ClassFolder { get; set; } = "";
    public string State { get; set; } = BoardSyncConsts.RcSeen;

    /// <summary>电教管理员的裁决：replace / append / ignore；删除类 delete / keep。</summary>
    public string Decision { get; set; } = "";
    public string DecisionId { get; set; } = "";

    /// <summary>应用后本机数据版本（写盘回读的 JSON 哈希），供教师机核对。</summary>
    public string DataVersion { get; set; } = "";
    public string AppliedItemId { get; set; } = "";

    /// <summary>「一次安排一周」落地的所有条目 Id（撤回整周替换时要把这几条一起软删除）。</summary>
    public List<string> AppliedItemIds { get; set; } = new();

    /// <summary>整周「替换」前的整张值日便签 JSON（可一键还原整周；单条替换仍用 ArchivedSnapshot）。</summary>
    public string ArchivedBoard { get; set; } = "";

    public Dictionary<string, string> AppliedFields { get; set; } = new();

    /// <summary>应用后各字段的真实样式（教室机落地的格式，教师机据此确认「格式也传过去了」）。</summary>
    public Dictionary<string, BoardTextStyle> AppliedStyles { get; set; } = new();

    /// <summary>「替换」时存档被覆盖版本的全文，随时可人工撤回。</summary>
    public string ArchivedSnapshot { get; set; } = "";

    /// <summary>被覆盖版本的字段化副本（给人看，不用去读一坨 JSON）。</summary>
    public Dictionary<string, string> ArchivedFields { get; set; } = new();

    /// <summary>被覆盖版本各字段的样式（还原时会按整条存档回到教室机，这里只是给人看）。</summary>
    public Dictionary<string, BoardTextStyle> ArchivedStyles { get; set; } = new();

    /// <summary>被替换 / 被删除的目标条目原文（来自变更单 TargetText）。</summary>
    public string TargetText { get; set; } = "";

    /// <summary>做出裁决的账号（maker-checker 留痕）。</summary>
    public string DecisionBy { get; set; } = "";

    /// <summary>处理说明：一行人话，说明替换了什么、有没有 base 漂移。</summary>
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore] public string FileName => BoardSyncIds.ReceiptFileName(ActorId, MsgId, ReceiptId, CreatedAt);
}

/// <summary>本机消息台账里的一条（同一 MsgId 只有一条，靠 MsgId 幂等）。</summary>
public class BoardMessageRecord
{
    public string MsgId { get; set; } = "";
    public string Direction { get; set; } = BoardSyncConsts.DirIn;
    public string Status { get; set; } = BoardSyncConsts.StSent;
    public BoardChangeOrder Order { get; set; } = new();
    public bool Seen { get; set; }
    public string Decision { get; set; } = "";
    public string DecisionId { get; set; } = "";
    public string DataVersion { get; set; } = "";
    public string AppliedItemId { get; set; } = "";
    public List<string> AppliedItemIds { get; set; } = new();
    public string ArchivedBoard { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 上一次在全屏弹窗里选择「稍后处理」的时间。只是防抖，不是裁决。
    /// <para>非终态：记录仍是已送达 / 未处理，以后仍可正式裁决。</para>
    /// </summary>
    public DateTime? LastPromptAt { get; set; }

    // ---- 回执明细（教师机核对视图排版用，全部由回执带回，不猜、不重新拼） ----
    public Dictionary<string, string> AppliedFields { get; set; } = new();
    public Dictionary<string, BoardTextStyle> AppliedStyles { get; set; } = new();
    public Dictionary<string, string> ArchivedFields { get; set; } = new();
    public Dictionary<string, BoardTextStyle> ArchivedStyles { get; set; } = new();
    public string ArchivedSnapshot { get; set; } = "";
    public string TargetText { get; set; } = "";
    public string DecisionBy { get; set; } = "";
    public string ReceiptTime { get; set; } = "";

    /// <summary>已处理过的回执 Id，防止重复 / 迟到回执把状态倒退。</summary>
    public List<string> ReceiptIds { get; set; } = new();

    [JsonIgnore] public bool IsTerminal => Status is BoardSyncConsts.StVerified
        or BoardSyncConsts.StIgnored or BoardSyncConsts.StExpired
        or BoardSyncConsts.StRevoked or BoardSyncConsts.StConflict;
}

/// <summary>本机台账（存 Store.AppDir\board_sync.json），不进主数据包。</summary>
public class BoardSyncState
{
    public int Rev { get; set; } = BoardSyncConsts.Rev;
    public string ActorId { get; set; } = "";
    public List<BoardMessageRecord> Records { get; set; } = new();

    /// <summary>
    /// 每个班级目录的读取水位（14 位 seq）：只推进到「本轮列目录里出现过的最大 seq」，
    /// 不推进到「已读」。未知文件无论如何都会被读，所以推过它也不会丢消息。
    /// <para>★ 现在的作用是给「将来修剪台账」留安全网：修剪条件必须是
    /// 「seq &lt; 水位」且文件已不在目录里，否则老文件会因 MsgId 被 prune 而复活、重弹一次提醒。</para>
    /// </summary>
    public Dictionary<string, string> Watermarks { get; set; } = new();

    /// <summary>上一次执行「旧文件归档」的时间（教师机才有意义）；用来限频，避免每轮都去搬。</summary>
    public DateTime LastArchiveAt { get; set; }
}

/// <summary>
/// 一轮拉取的可观测指标（每轮重算，进 Pull 报告）。
/// <para>★ 判断「要不要给目录分学期 / 要不要上 manifest」的唯一依据是 <see cref="ListMs"/> 与
/// <see cref="ReadMs"/> 的比值，不是感觉。</para>
/// </summary>
public sealed class BoardPullStats
{
    public int Classes { get; set; }
    public int ListCalls { get; set; }
    public long ListMs { get; set; }
    public int NameCount { get; set; }
    /// <summary>实际下载的消息文件数（0 = 纯增量，本轮没有新消息）。</summary>
    public int MsgRead { get; set; }
    /// <summary>实际下载的回执文件数（教室机不发单时应恒为 0）。</summary>
    public int RcRead { get; set; }
    public int ReadCount => MsgRead + RcRead;
    public long ReadMs { get; set; }
    /// <summary>因已入账跳过（零下载）。</summary>
    public int SkipKnown { get; set; }
    /// <summary>因与自己无关跳过（零下载）：别人的回执、解析不出的名字。</summary>
    public int SkipNoNeed { get; set; }
    /// <summary>整桶跳过（零 LIST）：不需要读回执的班级。</summary>
    public int SkipClass { get; set; }
    /// <summary>旧格式 / 无法解析：消息的旧文件名仍能用，这里主要指旧格式回执。</summary>
    public int Legacy { get; set; }
    public long TotalMs { get; set; }

    public void Reset() { Classes = ListCalls = NameCount = MsgRead = RcRead = SkipKnown = SkipNoNeed = SkipClass = Legacy = 0; ListMs = ReadMs = TotalMs = 0; }

    public string Brief => $"班级 {Classes}，列目录 {ListCalls} 次/{ListMs}ms，"
                         + $"文件名 {NameCount}，下载 {ReadCount} 个（消息 {MsgRead} / 回执 {RcRead}）/{ReadMs}ms，"
                         + $"跳过 {SkipKnown + SkipNoNeed}（已入账 {SkipKnown} / 无关 {SkipNoNeed}），"
                         + $"整桶跳过 {SkipClass}，旧格式 {Legacy}，整轮 {TotalMs}ms";
}

/// <summary>教室机内容快照里的一条：稳定 Id + 字段 + 当前值签名。</summary>
public class BoardSnapshotItem
{
    public string Entity { get; set; } = BoardSyncConsts.EntityHomework;
    public string Id { get; set; } = "";
    public Dictionary<string, string> Fields { get; set; } = new();

    /// <summary>该条目各字段当前的样式（教师机选目标条目时带出，避免把人家的格式改掉）。</summary>
    public Dictionary<string, BoardTextStyle> Styles { get; set; } = new();
    public string Signature { get; set; } = "";

    /// <summary>classroom = 教室机快照；local = 教师机本机回退条目（教室机上不一定存在）。</summary>
    [JsonIgnore] public string Source { get; set; } = "classroom";
    [JsonIgnore] public string Brief => BoardSyncConsts.Brief(Fields);
    [JsonIgnore] public string Display => "〔" + BoardSyncConsts.EntityName(Entity) + "〕" + Brief;
    [JsonIgnore] public string SourceTag => Source == "classroom" ? "教室机" : "本机";
}

/// <summary>
/// 教室机把「本机现在有什么」发布到 <c>board/&lt;班级&gt;/snapshots/</c>，
/// 教师机据此选目标条目并带出 base 签名 —— 没有这一步，目标条目必然为空，
/// 「替换」就会退化成「新增」。
///
/// <para>★ 文件名固定为 <c>s-&lt;actorId&gt;.json</c>：每台设备只覆盖自己独占的那一份，
/// 绝不改写别人的文件；读端取 IsClassroom=true 且 CreatedAt 最新的一份。</para>
/// </summary>
public class BoardSnapshot
{
    public int Rev { get; set; } = BoardSyncConsts.Rev;
    public string ClassKey { get; set; } = "";
    public string ClassFolder { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public bool IsClassroom { get; set; } = true;

    /// <summary>本机内容指纹，没变就不重复写快照（避免每轮轮询刷文件）。</summary>
    public string ContentVersion { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public List<BoardSnapshotItem> Items { get; set; } = new();

    [JsonIgnore] public string FileName => "s-" + ActorId + ".json";

    // 方法本来就不会被序列化，别对它加 JsonIgnore（CS0592）
    public IEnumerable<BoardSnapshotItem> For(string entity)
        => (Items ?? new List<BoardSnapshotItem>()).Where(x => x.Entity == entity);
}
