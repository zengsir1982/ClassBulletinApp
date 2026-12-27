using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ScheduleCore.Models;
using ScheduleCore.Seat;

namespace ScheduleCore.Services;

/// <summary>
/// 班级内容同步（二期）核心服务：结构化变更单 + 六态状态机 + 人点确认 + 按条目 Id 应用 + 回执核对。
///
/// <para>★ 单向发布链（manifest/data.cbpack、SchedulePackage）与本服务零耦合；
/// 本服务只读写作业 / 缺交 / 本班通知三份本机 JSON，绝不调用 RaiseScheduleChanged()。</para>
///
/// <para>★ 教室机是本机数据的<b>唯一写者</b>：教师机只写共享目录里的新文件，
/// 教室机按条目 Id 应用，替换用软删除 + 全文存档，增加用确定性派生 Id，
/// 删除写墓碑；已删条目（墓碑）拒绝任何字段改写（TOMBSTONE_GUARD）。</para>
///
/// <para>★ 本机数据一共四类：作业公示 / 缺交名单 / 值日安排 / 本班通知。
/// 值日安排与作业公示走的是<b>同一条</b>链路（同样的 Id、墓碑、存档、撤回），只是字段不同 ——
/// 加第四类时最容易漏的是快照与 LocalHasItem，漏了就会表现为「替换悄悄变成新增」。</para>
///
/// <para>★ 写盘一律经 Store 的原子写且检查 LastWriteError；失败绝不回「已保存」。
/// 壁纸重绘由 BackdropService 的 1.2s 防抖订阅负责，这里<b>不</b>同步 Apply()。</para>
/// </summary>
public static class BoardSyncService
{
    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static string? _volatileActorId;

    /// <summary>最近一次明确的错误（坏文件 / 写盘失败 / 未配置数据源）。</summary>
    public static string? LastError { get; private set; }

    /// <summary>最近一轮拉取的可观测指标（列目录耗时 / 下载数 / 跳过数）。</summary>
    public static BoardPullStats LastStats { get; private set; } = new();

    static string StatePath => Path.Combine(Store.AppDir, BoardSyncConsts.StateFile);

    public static bool IsEnabled => Store.LoadSettings().BoardSyncEnabled && GetTransport() != null;

    public static IBoardTransport? GetTransport() => BoardTransportFactory.Create(Store.LoadSettings());

    /// <summary>本机唯一设备标识：落盘一次；游客 / 诊断禁止写盘时至少保证本次进程内稳定。</summary>
    public static string EnsureActorId()
    {
        var s = Store.LoadSettings();
        if (!string.IsNullOrWhiteSpace(s.BoardSyncActorId)) return s.BoardSyncActorId;
        if (_volatileActorId != null) return _volatileActorId;

        string id = "a-" + BoardSyncIds.Hash(
            Environment.MachineName + "|" + Guid.NewGuid().ToString("N"))[..10];
        s.BoardSyncActorId = id;
        Store.SaveSettings(s);
        _volatileActorId = id;
        return id;
    }

    /// <summary>坏台账绝不静默当空表：直接抛 InvalidDataException，由界面 / 诊断大声报出来。</summary>
    public static BoardSyncState LoadState()
    {
        if (!File.Exists(StatePath)) return FreshState();
        string text = File.ReadAllText(StatePath);
        if (string.IsNullOrWhiteSpace(text)) return FreshState();
        try
        {
            var st = JsonSerializer.Deserialize<BoardSyncState>(text, Opt) ?? FreshState();
            st.Records ??= new List<BoardMessageRecord>();
            foreach (var r in st.Records) r.ReceiptIds ??= new List<string>();
            if (string.IsNullOrWhiteSpace(st.ActorId)) st.ActorId = EnsureActorId();
            return st;
        }
        catch (JsonException ex)
        {
            LastError = "本机同步台账损坏：" + ex.Message;
            throw new InvalidDataException("board_sync.json 损坏，已停止同步以免丢消息：" + ex.Message, ex);
        }
    }

    static BoardSyncState FreshState() => new() { ActorId = EnsureActorId() };

    /// <summary>
    /// 台账写盘成功通知（r147）。角标 / 今日页 / 落地页都靠它刷新。
    /// <para>★ 在锁内触发，订阅者只许 <c>Dispatcher.BeginInvoke</c> 转 UI 线程，别在回调里再碰台账。</para>
    /// </summary>
    public static event Action? LedgerChanged;

    static void RaiseLedgerChanged()
    {
        try { LedgerChanged?.Invoke(); }
        catch { /* UI 订阅者出错不能反过来让台账保存失败 */ }
    }

    public static bool SaveState(BoardSyncState st)
    {
        if (!Store.WriteJsonAtomic(StatePath, st))
        {
            LastError = Store.LastWriteError ?? "同步台账写盘失败";
            return false;
        }
        LastError = null;
        RaiseLedgerChanged();
        return true;
    }

    public static (bool Ok, string Message) Test()
    {
        var t = GetTransport();
        if (t == null) return (false, "未配置数据源（请先在「自动更新 / 数据源」里设置共享目录或 FTP）。");
        return t.Test();
    }

    // ---------------- 发送端（教师机） ----------------

    /// <summary>
    /// 发送一条结构化变更单。draft 里 MsgId / ActorId / FileName 由本服务补齐；
    /// 同一 draft 重发会得到新 MsgId，重复读同一文件则由 MsgId 幂等挡住。
    /// </summary>
    public static (bool Ok, string Message, BoardChangeOrder? Order) Send(
        BoardChangeOrder draft, bool bypassRole = false)
    {
        // 台账「读→改→写」与后台轮询共用一把锁：轮询正在落账时发送，两边都不能丢记录
        (bool Ok, string Message, BoardChangeOrder? Order) res;
        IBoardTransport? t;
        BoardChangeOrder? order;
        lock (_stateGate) { res = SendCore(draft, bypassRole, out t, out order); }
        if (!res.Ok || t == null || order == null) return res;

        // ★ 网络写在锁外（r154）：共享盘断了只会让"这次发送"变慢，不会连带冻住所有要碰台账的地方
        //   —— 尤其是打开台账窗时自动打的「已阅」，那一下原来会因为等锁而整窗未响应。
        try
        {
            // WriteNew 返回 false = 同名文件已存在（极少见，等价于「已经发过」），按幂等成功处理
            t.WriteNew(order.ClassFolder, BoardSyncConsts.Messages, order.FileName,
                       JsonSerializer.Serialize(order, Opt));
            return res;
        }
        catch (Exception ex)
        {
            // 共享盘断连：本机台账保留，明确标「待重试」，绝不假装已发出
            string note = "共享目录写入失败：" + ex.Message;
            lock (_stateGate)
            {
                var st2 = LoadState();
                var rec2 = st2.Records.FirstOrDefault(r => r.MsgId == order.MsgId);
                if (rec2 != null && rec2.Status == BoardSyncConsts.StSent)
                {
                    rec2.Status = BoardSyncConsts.StRetry;
                    rec2.Note = note;
                    rec2.UpdatedAt = DateTime.Now;
                    SaveState(st2);
                }
            }
            LastError = note;
            return (false, "变更单已存本机但没写进共享目录（待重试）：" + ex.Message, order);
        }
    }

    static (bool Ok, string Message, BoardChangeOrder? Order) SendCore(
        BoardChangeOrder draft, bool bypassRole, out IBoardTransport? transport, out BoardChangeOrder? order)
    {
        transport = null;
        order = null;
        LastError = null;
        if (!Store.EnablePersistence)
            return (false, "游客模式不写盘，变更单没有发出。请先登录。", null);
        // ★ 发布权限在这里兜最后一次：界面按钮会被禁灰，但快捷键 / 自动化仍可能绕过。
        //   电教管理员默认没有发布权限（他负责在教室机确认应用，不能自己发自己批）。
        //   bypassRole 只给「撤回」这种收尾动作与离线诊断用，不是新的发布入口。
        if (!bypassRole && !UserSession.CanPublishInfo)
            return (false, UserSession.DenyPublishInfo, null);

        var t = GetTransport();
        if (t == null) return (false, "未配置数据源，变更单没有发出。", null);

        var st = LoadState();
        var o = draft;
        o.Rev = BoardSyncConsts.Rev;
        if (o.IsSeatPlan)
        {
            // 座位包是整表替换：永不允许免确认直接写入，也不塞进自动落地白名单
            o.AutoApply = false;
            o.Op = BoardSyncConsts.OpUpsert;
            if (string.IsNullOrWhiteSpace(o.ClassKey))
                return (false, "座位包订单缺少目标班级（ClassKey），未发出。", null);
            var seatPkg = SeatPackageApplier.Deserialize(o.SeatPackageJson);
            var (seatOk, seatErr) = SeatPackageApplier.Validate(seatPkg, o.ClassKey);
            if (seatPkg == null || !string.Equals(seatPkg.Schema, "cbseat/1", StringComparison.OrdinalIgnoreCase)
                || seatPkg.Roster == null || seatPkg.Roster.Students == null || seatPkg.Roster.Students.Count == 0
                || seatPkg.Seating == null || seatPkg.MemberGroups == null)
                return (false, "座位包内容无效（需要 cbseat/1 且名单非空），未发出。", null);
            if (!seatOk)
                return (false, seatErr + " 未发出。", null);
        }
        o.MsgId = BoardSyncIds.New("m");
        o.ActorId = st.ActorId;
        o.ClassFolder = BoardSyncIds.ClassFolder(o.ClassKey);
        if (string.IsNullOrWhiteSpace(o.ValidDay)) o.ValidDay = DateTime.Today.ToString("yyyy-MM-dd");
        o.CreatedAt = DateTime.Now;
        if (string.IsNullOrWhiteSpace(o.Summary))
            o.Summary = BoardSyncConsts.EntityName(o.Entity) + " · " + BoardSyncConsts.OpName(o.Op);

        var rec = new BoardMessageRecord
        {
            MsgId = o.MsgId,
            Direction = BoardSyncConsts.DirOut,
            Status = BoardSyncConsts.StSent,
            Order = o,
            UpdatedAt = DateTime.Now
        };
        st.Records.Add(rec);
        if (!SaveState(st)) return (false, LastError ?? "台账写盘失败，变更单没有发出。", null);

        transport = t;
        order = o;
        return (true, "已发出：" + o.Summary, o);
    }

    /// <summary>撤回只发一条新的 revoke 消息，绝不改写原消息文件。</summary>
    public static (bool Ok, string Message) Revoke(string msgId)
    {
        // ★ 撤回 = 又一次「发送」，网络必须在锁外（r154）。
        //   以前它在锁里直接调 Send()，锁会被 SMB 一起按住，界面跟着一起冻。
        BoardChangeOrder? draft = null;
        string? err = null;
        bool already = false;

        lock (_stateGate)
        {
            var st = LoadState();
            var rec = st.Records.FirstOrDefault(r => r.MsgId == msgId && r.Direction == BoardSyncConsts.DirOut);
            if (rec == null) err = "找不到这条已发出的变更单。";
            else if (rec.Status == BoardSyncConsts.StRevoked) already = true;
            else
            {
                draft = new BoardChangeOrder
                {
                    ClassKey = rec.Order.ClassKey,
                    Entity = rec.Order.Entity,
                    Op = BoardSyncConsts.OpRevoke,
                    ItemId = rec.Order.ItemId,
                    RevokeOf = msgId,
                    Sender = rec.Order.Sender,
                    SenderRole = rec.Order.SenderRole,
                    SenderSubject = rec.Order.SenderSubject,
                    Summary = "撤回：" + rec.Order.Summary
                };
            }
        }

        if (already) return (true, "这条变更单已经撤回过。");
        if (err != null) return (false, err);

        var res = Send(draft!, bypassRole: true);   // 撤回是收尾动作，不是新发布；不受角色发布权限影响
        if (!res.Ok) return (false, res.Message);

        lock (_stateGate)
        {
            var st2 = LoadState();
            var rec2 = st2.Records.FirstOrDefault(r => r.MsgId == msgId);
            if (rec2 != null)
            {
                rec2.Status = BoardSyncConsts.StRevoked;
                rec2.Note = "教师机已撤回（教室机若已应用，需人工核对）";
                rec2.UpdatedAt = DateTime.Now;
                SaveState(st2);
            }
        }
        return (true, "已发出撤回通知。教室机尚未应用的会自动标记「已撤回」。");
    }

    // ---------------- 轮询（后台线程执行，绝不占 UI 线程） ----------------

    /// <summary>
    /// 本机台账的「读 → 改 → 写」互斥。轮询在后台线程跑，界面上的「已阅 / 应用」同时在改，
    /// 没有这把锁就会互相覆盖 —— 一次 1 秒的共享盘轮询足以把用户刚点下的「已阅」冲回「已送达」。
    /// <para>★ 锁内只做内存操作 + 一次本地写盘，<b>绝不</b>在锁里访问共享盘。
    /// 回执一律走 <see cref="QueueReceipt"/>，由后台泵补发（r154）。</para>
    /// </summary>
    static readonly object _stateGate = new();

    /// <summary>
    /// 回执写盘队列（r154）。
    /// <para>★ 以前「已阅 / 应用 / 还原」都是在 <c>_stateGate</c> 锁里直接往共享盘写回执的。
    /// 盘一断，SMB 要卡二三十秒，而 UI 线程只要碰台账（打开台账窗、点一条消息、裁决）
    /// 就得等这把锁 —— 表现就是「点开消息台账 / 生成账号时窗口未响应」。
    /// 现在锁内只落本机台账，回执交给一个后台泵顺序补发。</para>
    /// <para>★ 单泵不并发：共享盘挂住时后面的回执排队（一个都不丢），恢复后按顺序写完；
    /// 绝不一个回执开一个线程。写失败只是「下轮再补」，本机状态早已落盘。</para>
    /// </summary>
    static readonly ConcurrentQueue<BoardReceipt> _receiptQueue = new();
    static int _receiptPump;

    static void QueueReceipt(BoardReceipt rp)
    {
        if (rp == null) return;
        // 长时间断网 + 用户点了一堆消息：只留最近 200 条，别让队列无限长
        while (_receiptQueue.Count >= 200) _receiptQueue.TryDequeue(out _);
        _receiptQueue.Enqueue(rp);
        StartReceiptPump(0);
    }

    static void StartReceiptPump(int delayMs)
    {
        if (Interlocked.CompareExchange(ref _receiptPump, 1, 0) != 0) return;
        Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
                while (_receiptQueue.TryPeek(out var x))
                {
                    // 写失败 = 盘多半断了：把它留在队列里，别一条条丢光
                    if (!WriteReceipt(null, x)) return;
                    _receiptQueue.TryDequeue(out _);
                }
            }
            catch { /* 泵本身不能死 */ }
            finally
            {
                Interlocked.Exchange(ref _receiptPump, 0);
                if (!_receiptQueue.IsEmpty) StartReceiptPump(30_000);   // 还有积压：30 秒后再试
            }
        });
    }

    /// <summary>
    /// 同步把积压的回执写完（写失败就留着）。轮询开头调一次：
    /// 教师机这一轮要读的就是这些回执，先写出去再读，六态闭环才不会慢一拍。
    /// </summary>
    static void DrainReceiptsNow()
    {
        while (_receiptQueue.TryPeek(out var x))
        {
            if (!WriteReceipt(null, x)) return;
            _receiptQueue.TryDequeue(out _);
        }
    }

    /// <summary>诊断用：后台还没写出去的回执条数（生产路径不读它）。</summary>
    public static int PendingReceipts => _receiptQueue.Count;

    /// <summary>
    /// 诊断用：等回执队列写完（最多 <paramref name="timeoutMs"/>）。
    /// 生产路径不调用 —— 界面上看到「已阅」就够了，回执晚几秒写上去无所谓。
    /// </summary>
    public static bool FlushReceipts(int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            if (_receiptQueue.IsEmpty && Volatile.Read(ref _receiptPump) == 0) return true;
            Thread.Sleep(25);
        }
        return _receiptQueue.IsEmpty && Volatile.Read(ref _receiptPump) == 0;
    }

    /// <summary>同一时刻只允许一轮轮询：定时器与手动「立即检查」不会叠着跑。</summary>
    static int _pulling;

    /// <summary>上一轮轮询里「发送方要求课间全屏提醒」的提示项（没有就是空表）。</summary>
    public static List<BoardForcePrompt> LastPullForce { get; private set; } = new();

    /// <summary>
    /// 上一轮轮询里「发送方明确允许上课期间提醒」的强提醒提示项（没有就是空表）。
    /// <para>教室机默认上课期间静默；只有这一表非空才放行上课期间的提示卡 / 全屏。</para>
    /// </summary>
    public static List<BoardForcePrompt> LastPullForceDuringClass { get; private set; } = new();

    /// <summary>
    /// 上一轮轮询里「发送方要求不提醒」的条数（只静默入档，不弹提示卡）。
    /// </summary>
    public static int LastPullSilent { get; private set; }

    /// <summary>
    /// 上一轮轮询里「发送方要求语音播报」的文本（没有就是空表）。
    /// <para>Immediate=true 表示「收到就播」（上课也播），false 表示课间才播。
    /// 与 <see cref="LastPullForce"/> 一样只在轮询线程写、由界面线程读，所以下一轮开头就清空。</para>
    /// </summary>
    public static List<(string Text, bool Immediate)> LastPullVoice { get; private set; } = new();

    /// <summary>
    /// 上一轮轮询里「教室机按教师机指定自动增加」的条数（收件提示卡据此把「待确认」条数算对）。
    /// <para>与 LastPullForce / LastPullVoice 一样：后台线程写、界面线程读，下一轮开头清空。</para>
    /// </summary>
    public static int LastPullAutoApplied { get; private set; }

    /// <summary>「稍后处理」后同一个全屏提示的静默期（分钟）。只是防抖，不是裁决。</summary>
    const int PromptSuppressMinutes = 30;

    static bool RecentlyPrompted(BoardMessageRecord rec)
        => rec.LastPromptAt.HasValue
           && DateTime.Now - rec.LastPromptAt.Value < TimeSpan.FromMinutes(PromptSuppressMinutes);

    /// <summary>
    /// 一次轮询：列目录（快路径）→ 只处理没见过的 MsgId → 写「已送达」回执 → 读回执推进状态。
    /// <para>★ 全程网络 I/O，<b>必须</b>在后台线程调用。早先它跑在 DispatcherTimer 的 UI 线程里，
    /// 共享盘慢一次整个界面就冻住 —— 那是「操作有时候卡顿」的主因。</para>
    /// </summary>
    public static (int Added, int Bad, string Report) Pull(IEnumerable<string> classKeys)
    {
        LastError = null;
        if (Interlocked.CompareExchange(ref _pulling, 1, 0) != 0)
            return (0, 0, "上一轮检查还没结束，本次已跳过。");
        try { return PullCore(classKeys); }
        finally { Interlocked.Exchange(ref _pulling, 0); }
    }

    static (int Added, int Bad, string Report) PullCore(IEnumerable<string> classKeys)
    {
        LastPullForce = new List<BoardForcePrompt>();
        LastPullForceDuringClass = new List<BoardForcePrompt>();
        LastPullSilent = 0;
        LastPullVoice = new List<(string Text, bool Immediate)>();
        LastPullAutoApplied = 0;
        var keys = (classKeys ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k))
                                                       .Distinct(StringComparer.Ordinal).ToArray();
        var t = GetTransport();
        if (t == null) return (0, 0, "未配置数据源，跳过轮询。");

        // r154：先把积压的回执写出去（「已阅 / 已应用 / 已撤回」都是排队的），
        // 教师机这一轮读的就是它们 —— 否则六态闭环会慢一拍。
        DrainReceiptsNow();

        var known = LoadState();          // 只当快照用：判 ActorId / 已知 MsgId，真正落账在锁内重读
        int bad = 0;
        var notes = new List<string>();
        var incoming = new List<(string Cf, BoardChangeOrder Order)>();

        var stats = new BoardPullStats { Classes = keys.Length };
        var swTotal = Stopwatch.StartNew();
        // ★ 判重集合每轮建一次：原来是每个文件都 known.Records.Any(...)，台账一多就是 O(n²)
        var knownIds = new HashSet<string>(known.Records.Select(r => r.MsgId), StringComparer.Ordinal);
        var maxSeq = new Dictionary<string, string>(StringComparer.Ordinal);

        // ① 纯网络阶段：列目录 + 只读「台账里没有的」消息文件，不碰本机台账
        //    ★ 关键改动：判重从「读完再判」挪到「读之前判」。文件名里就带着 MsgId，
        //      已入账的文件连下载都不做 —— 稳态下每轮只有 LIST，没有一次下载。
        foreach (var ck in keys)
        {
            string cf = BoardSyncIds.ClassFolder(ck);
            var swList = Stopwatch.StartNew();
            var names = SafeList(t, cf, BoardSyncConsts.Messages, notes);
            swList.Stop();
            stats.ListCalls++;
            stats.ListMs += swList.ElapsedMilliseconds;
            stats.NameCount += names.Count;

            foreach (var name in names)
            {
                if (!BoardSyncIds.TryParseMessageName(name, out string seq, out string msgId))
                {
                    if (name.StartsWith("m-", StringComparison.Ordinal) &&
                        name.EndsWith(".json", StringComparison.Ordinal))
                        stats.Legacy++;            // 认不出：不计坏文件、不下载，下轮照旧
                    continue;
                }

                if (seq.Length > 0 &&
                    (!maxSeq.TryGetValue(cf, out string? cur) || string.CompareOrdinal(seq, cur) > 0))
                    maxSeq[cf] = seq;

                if (knownIds.Contains(msgId)) { stats.SkipKnown++; continue; }   // ★ 读之前就跳过

                var swRead = Stopwatch.StartNew();
                string? text = SafeRead(t, cf, BoardSyncConsts.Messages, name, notes);
                swRead.Stop();
                if (text == null) continue;
                stats.MsgRead++;
                stats.ReadMs += swRead.ElapsedMilliseconds;

                BoardChangeOrder o;
                try
                {
                    o = JsonSerializer.Deserialize<BoardChangeOrder>(text, Opt)
                        ?? throw new JsonException("消息内容为空");
                    if (o.Rev != BoardSyncConsts.Rev)
                        throw new InvalidDataException("不认识的 Rev=" + o.Rev);
                    if (string.IsNullOrWhiteSpace(o.MsgId))
                        throw new InvalidDataException("缺少 MsgId");
                }
                catch (Exception ex)
                {
                    bad++;
                    notes.Add("坏文件 " + name + "：" + ex.Message);
                    LastError = string.Join("；", notes);
                    continue;      // 大声失败但绝不让它拖垮整轮轮询
                }

                // ★ 教室机兜底：正常流程只订阅本班目录，读不到别班单；这里只处理
                //   手工放错目录 / 老版本残留 / 迁移期异常文件，绝不写进本机台账。
                if (!OrderMatchesThisMachine(o.ClassKey))
                {
                    notes.Add("已拒收班级不匹配的变更单 " + name + "（" + (o.ClassKey ?? "空") + "）");
                    continue;
                }

                if (o.ActorId == known.ActorId) continue;   // 自己发的，不当收件
                if (!knownIds.Add(o.MsgId)) continue;       // 文件名与内容不一致时兜底幂等
                incoming.Add((cf, o));
            }
        }

        // ② 台账阶段：锁内重读一次最新台账再落账，避免和界面操作互相覆盖
        int added = 0;
        var receipts = new List<BoardReceipt>();
        var autoIds = new List<string>();
        // 「直接增加」只是教师机的请求：教室机可以用 BoardSyncAutoApply 整体关掉，
        // 关掉后这类单退回普通收件箱，绝不丢消息。教师机 / 游客一律不自动应用。
        bool allowAuto = IsClassroomMachine && Store.LoadSettings().BoardSyncAutoApply;
        lock (_stateGate)
        {
            var st = LoadState();
            foreach (var (cf, o) in incoming)
            {
                if (st.Records.Any(r => r.MsgId == o.MsgId)) continue;   // 锁内再判一次
                var rec = new BoardMessageRecord
                {
                    MsgId = o.MsgId,
                    Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StDelivered,
                    Order = o,
                    UpdatedAt = DateTime.Now
                };
                st.Records.Add(rec);
                added++;
                if (o.ForceBreakReminder)
                {
                    // 新单带 ForceText = 本次发出的完整内容（标题 + 正文 + 新增字段）；
                    // 老单没有这个字段，回退到 Summary，保证历史变更单的全屏提醒不丢字、不空白。
                    string forceText = !string.IsNullOrWhiteSpace(o.ForceText)
                        ? o.ForceText.Trim() : o.Summary;
                    if (!string.IsNullOrWhiteSpace(forceText))
                    {
                        // 自动增加 / 不提醒 / 30 分钟内刚「稍后处理」过的单，不进裁决队列。
                        bool wait = o.WaitDecision && !o.AutoApply && !o.NoRemind && !RecentlyPrompted(rec);
                        var prompt = new BoardForcePrompt
                        {
                            MsgId = o.MsgId,
                            Text = forceText,
                            AllowDuringClass = o.AllowDuringClass,
                            WaitDecision = wait
                        };
                        LastPullForce.Add(prompt);
                        // 「上课也提醒」只放行明确勾了的单；老单这个字段为 false，照旧课间才弹。
                        if (o.AllowDuringClass) LastPullForceDuringClass.Add(prompt);
                    }
                }
                if (o.NoRemind) LastPullSilent++;
                if (!string.IsNullOrWhiteSpace(o.VoiceText))
                    LastPullVoice.Add((o.VoiceText.Trim(), o.VoiceImmediate));

                // 自动落地只放行两类，且都不整表抹掉教室机原有内容：
                //   ① 本班通知 + 新增（新增一条，原通知不动）
                //   ② 整周值日 + 逐格覆盖（只覆盖表里写到的格子）
                // 替换 / 删除 / 老的「整周追加」/ 撤回一律仍要人工裁决。
                bool autoNotice = o.Entity == BoardSyncConsts.EntityNotice
                                  && o.Op == BoardSyncConsts.OpUpsert && !o.IsWeeklyDuty;
                bool autoDutyCells = o.Entity == BoardSyncConsts.EntityDuty
                                     && o.Op == BoardSyncConsts.OpUpsert
                                     && o.IsWeeklyDuty && o.DutyCellPatch;
                if (allowAuto && o.AutoApply && !o.IsRevoke && (autoNotice || autoDutyCells))
                    autoIds.Add(o.MsgId);

                if (o.IsRevoke && !string.IsNullOrWhiteSpace(o.RevokeOf))
                {
                    var target = st.Records.FirstOrDefault(r => r.MsgId == o.RevokeOf);
                    if (target != null && !target.IsTerminal)
                    {
                        target.Status = BoardSyncConsts.StRevoked;
                        target.Note = "教师机已撤回";
                        target.UpdatedAt = DateTime.Now;
                    }
                    else if (target != null)
                    {
                        target.Note = "教师机已撤回，但本机已经应用过，请人工核对";
                        target.UpdatedAt = DateTime.Now;
                    }
                }

                receipts.Add(new BoardReceipt
                {
                    ReceiptId = BoardSyncIds.New("rc"),
                    MsgId = o.MsgId,
                    ActorId = st.ActorId,
                    ClassFolder = cf,
                    State = BoardSyncConsts.RcDelivered,
                    DecisionId = "delivered",
                    Note = "教室机已收到变更单"
                });
            }

            ApplyRevokes(st);
            ExpireOld(st);       // 日期过期与回执无关，先结算一次
            AdvanceWatermarks(st, maxSeq);
            SaveState(st);
        }

        // ③ 网络阶段：给新收下的变更单写「已送达」回执（台账已经先落盘，回执失败下轮可重试）
        foreach (var rc in receipts)
        {
            try { WriteReceipt(t, rc); }
            catch (Exception ex) { notes.Add("回执写入失败：" + ex.Message); }
        }

        // ④ 读回执（网络）→ ⑤ 锁内推进状态（本机）
        var (rcs, rcNotes) = ReadReceiptFiles(t, keys, known, stats);
        notes.AddRange(rcNotes);
        int updated;
        lock (_stateGate)
        {
            var st2 = LoadState();
            updated = ApplyReceipts(st2, rcs);
            ExpireOld(st2);
            SaveState(st2);
        }

        // ⑥ 教师机指定「直接增加」的通知：教室机自己按「增加」落地并回执。
        //    放在锁外逐条走 Apply()（它自己会拿 _stateGate），网络也在锁外，不会把轮询卡住；
        //    ApplyCore 里的 auto 守卫保证它绝不会覆盖人工裁决 / 已终结 / 已撤回的记录。
        if (autoIds.Count > 0)
        {
            foreach (string id in autoIds)
            {
                var res = Apply(id, BoardSyncConsts.DecAppend, bypassRole: true, auto: true);
                if (res.Ok) LastPullAutoApplied++;
                else notes.Add("自动增加跳过：" + res.Message);
            }
        }

        // 教室机每轮顺手刷新「本机现在有什么」快照，教师机据此选目标条目。
        // 失败只记进报告，绝不拖垮轮询；教师机 / 游客不发布。
        if (IsClassroomMachine)
        {
            try
            {
                var snap = PublishSnapshot();
                if (!snap.Ok) notes.Add("快照：" + snap.Message);
            }
            catch (Exception ex) { notes.Add("快照异常：" + ex.Message); }
        }

        // 教师机：顺带把「终结超 14 天的回执 / 上学期以前的消息」搬进归档桶。
        // 按小时限频、每轮最多 10 个，留在后台慢慢消化，绝不跟正常收发抢连接。
        if (!IsClassroomMachine)
        {
            try
            {
                var (movedFiles, archiveMsg) = ArchiveOld(10);
                if (movedFiles > 0) notes.Add(archiveMsg);
            }
            catch (Exception ex) { notes.Add("归档异常：" + ex.Message); }
        }

        swTotal.Stop();
        stats.TotalMs = swTotal.ElapsedMilliseconds;
        LastStats = stats;

        string report = $"新消息 {added} 条，回执推进 {updated} 条，坏文件 {bad} 个；{stats.Brief}";
        if (notes.Count > 0) report += "；" + string.Join("；", notes.Take(6));
        return (added, bad, report);
    }

    /// <summary>水位只增不减：推进到「本轮列目录里出现过的最大 seq」。</summary>
    static void AdvanceWatermarks(BoardSyncState st, Dictionary<string, string> maxSeq)
    {
        if (maxSeq == null || maxSeq.Count == 0) return;
        st.Watermarks ??= new Dictionary<string, string>();
        foreach (var kv in maxSeq)
        {
            if (!st.Watermarks.TryGetValue(kv.Key, out string? old) ||
                string.CompareOrdinal(kv.Value, old) > 0)
                st.Watermarks[kv.Key] = kv.Value;
        }
    }

    // ---------------- 旧文件归档（只搬不丢） ----------------

    /// <summary>回执要「终结 + 冷却这么多天」才归档：放假 / 断网可能让一条单拖很久。</summary>
    const int ReceiptArchiveDays = 14;
    /// <summary>归档动作本身的限频（小时）：一学期才需要跑几次，没必要每轮都去扫目录。</summary>
    const int ArchiveEveryHours = 6;

    /// <summary>
    /// 把「确定没用了」的旧文件搬进归档桶（<c>messages-archive/</c>、<c>receipts-archive/</c>），
    /// 让活跃目录不再随学期无限长大 —— 这是 LIST 体积（也就是带宽）的唯一根治手段。
    ///
    /// <para>★ 只有教师机能判断「哪些单已经终结」，所以只有它执行；教室机一律 0。
    /// ★ 回执：所属消息<b>已终结</b>且创建超过 14 天。只按时间删会把在途单的回执删掉，
    ///   那不是少一条历史，而是六态闭环断链（界面永远挂着「已发出」）。
    /// ★ 消息：seq 早于本学期第一周；没配校历就退回「120 天前」。
    /// ★ 顺序永远是「读 → 写归档桶 → 删原件」，写归档失败就保留原件。FTP 没有 rename
    ///   （FtpWebRequest 不支持 RNFR/RNTO），一个文件最多 3 次往返，所以按 <paramref name="maxFiles"/> 限量，
    ///   留在后台几轮慢慢搬，不跟正常的收发抢连接。
    /// </summary>
    public static (int Moved, string Message) ArchiveOld(int maxFiles = 10, bool force = false)
    {
        if (IsClassroomMachine) return (0, "教室机不归档（终结判定只存在于教师机台账）。");
        var t = GetTransport();
        if (t == null) return (0, "未配置数据源，跳过归档。");
        maxFiles = Math.Clamp(maxFiles, 1, 200);

        BoardSyncState st;
        lock (_stateGate) st = LoadState();
        if (!force && st.LastArchiveAt.Year > 2000 &&
            (DateTime.Now - st.LastArchiveAt).TotalHours < ArchiveEveryHours)
            return (0, "归档未到期。");

        // ① 可以归档的回执：属于「已终结 + 超过 14 天」的出向单
        var cutoff = DateTime.Now.AddDays(-ReceiptArchiveDays);
        var rcMsg = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in st.Records)
        {
            if (r.Direction != BoardSyncConsts.DirOut || !r.IsTerminal || r.Order == null) continue;
            DateTime at = r.Order.CreatedAt.Year > 2000 ? r.Order.CreatedAt : r.UpdatedAt;
            if (at >= cutoff) continue;
            rcMsg.Add(BoardSyncIds.Guid12Of(r.MsgId));
        }

        // ② 可以归档的消息：早于本学期第一周（没校历就 120 天前）
        string seqCut = MessageArchiveSeqCutoff();
        var notes = new List<string>();
        int moved = 0, failed = 0;

        foreach (var ck in SubscribedClasses())
        {
            if (moved >= maxFiles) break;
            string cf = BoardSyncIds.ClassFolder(ck);

            if (rcMsg.Count > 0)
            {
                foreach (var name in SafeList(t, cf, BoardSyncConsts.Receipts, notes))
                {
                    if (moved >= maxFiles) break;
                    if (!BoardSyncIds.TryParseReceiptName(name, out _, out string msgId, out _)) continue;
                    if (!rcMsg.Contains(BoardSyncIds.Guid12Of(msgId))) continue;
                    if (MoveToArchive(t, cf, BoardSyncConsts.Receipts, BoardSyncConsts.ArchiveReceipts, name))
                        moved++;
                    else failed++;
                }
            }

            foreach (var name in SafeList(t, cf, BoardSyncConsts.Messages, notes))
            {
                if (moved >= maxFiles) break;
                if (!BoardSyncIds.TryParseMessageName(name, out string seq, out _)) continue;
                if (seq.Length != 14 || string.CompareOrdinal(seq, seqCut) >= 0) continue;
                if (MoveToArchive(t, cf, BoardSyncConsts.Messages, BoardSyncConsts.ArchiveMessages, name))
                    moved++;
                else failed++;
            }
        }

        lock (_stateGate)
        {
            var st2 = LoadState();
            st2.LastArchiveAt = DateTime.Now;
            SaveState(st2);
        }

        string msg = $"归档 {moved} 个文件（失败 {failed}），消息基线 {seqCut[..8]}，回执涉及 {rcMsg.Count} 条已终结单";
        if (notes.Count > 0) msg += "；" + string.Join("；", notes.Take(3));
        return (moved, msg);
    }

    /// <summary>消息归档的分界线：本学期第一周的 0 点；没有校历就退回 120 天前。</summary>
    static string MessageArchiveSeqCutoff()
    {
        string raw = (Store.LoadSettings().SemesterStartMonday ?? "").Trim();
        if (DateTime.TryParse(raw, out DateTime d) && d.Year > 2000) return BoardSyncIds.Seq(d);
        return BoardSyncIds.Seq(DateTime.Today.AddDays(-120));
    }

    /// <summary>搬一个文件：读得到才写归档桶，写成功（或归档里已有）才删原件。</summary>
    static bool MoveToArchive(IBoardTransport t, string cf, string from, string to, string name)
    {
        try
        {
            string? text = t.Read(cf, from, name);
            if (text == null) return false;          // 读不到就别动它，留到下轮
            t.WriteNew(cf, to, name, text);          // 返回 false = 归档里已有同名，等同成功
            return t.Delete(cf, from, name);         // 只有确认写过去了才删
        }
        catch (Exception ex)
        {
            LastError = "归档失败 " + name + "：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 教师机 / 教室机共用：只读「与自己有关」的回执（纯网络，不碰台账）。
    /// <para>★ 判定同样挪到读之前：文件名里带着「被回执的消息 guid」与「回执自己的 guid」，
    /// 于是别人发的单的回执、本机已处理过的回执，都连下载都不做。
    /// 教室机没有出向记录 → 整个回执目录一次都不下载。</para>
    /// </summary>
    static (List<BoardReceipt> Items, List<string> Notes) ReadReceiptFiles(
        IBoardTransport t, string[] keys, BoardSyncState known, BoardPullStats stats)
    {
        var items = new List<BoardReceipt>();
        var notes = new List<string>();

        var outMsg = new HashSet<string>(
            known.Records.Where(r => r.Direction == BoardSyncConsts.DirOut).Select(r => r.MsgId),
            StringComparer.Ordinal);
        var doneRc = new HashSet<string>(
            known.Records.SelectMany(r => r.ReceiptIds ?? new List<string>()), StringComparer.Ordinal);

        // ★ 跳过一：自己一张单都没发过（教室机、或从不发布的机器）→ 回执对我没有任何信息量，
        //   这个桶一次都不 LIST。90 台教室机靠这一句把整次列目录省掉。
        if (outMsg.Count == 0) return (items, notes);

        // ★ 跳过二：按班判断 —— 只有「这个班还有未终结的出向记录（已发出 / 已送达 / 已阅）」
        //   才需要读这个班的回执。单都核对完了，回执目录对我就是空转。
        //   300 台教师机的大部分班订阅靠这一句省掉，比上面那条的收益更大。
        var pendingClass = new HashSet<string>(
            known.Records.Where(r => r.Direction == BoardSyncConsts.DirOut
                                     && !r.IsTerminal
                                     && r.Order != null
                                     && !string.IsNullOrWhiteSpace(r.Order.ClassFolder))
                         .Select(r => r.Order!.ClassFolder),
            StringComparer.Ordinal);

        foreach (var ck in keys)
        {
            string cf = BoardSyncIds.ClassFolder(ck);
            if (!pendingClass.Contains(cf)) { stats.SkipClass++; continue; }
            var swList = Stopwatch.StartNew();
            var names = SafeList(t, cf, BoardSyncConsts.Receipts, notes);
            swList.Stop();
            stats.ListCalls++;
            stats.ListMs += swList.ElapsedMilliseconds;
            stats.NameCount += names.Count;

            foreach (var name in names)
            {
                if (!BoardSyncIds.TryParseReceiptName(name, out _, out string msgId, out string receiptId))
                {
                    if (name.StartsWith("r-", StringComparison.Ordinal) &&
                        name.EndsWith(".json", StringComparison.Ordinal))
                        stats.Legacy++;        // 旧格式回执：末尾是 decision 不是 guid，跳过不读
                    continue;
                }
                if (!outMsg.Contains(msgId)) { stats.SkipNoNeed++; continue; }    // 别人的单，与我无关
                if (doneRc.Contains(receiptId)) { stats.SkipKnown++; continue; }  // 已处理过

                var swRead = Stopwatch.StartNew();
                string? text = SafeRead(t, cf, BoardSyncConsts.Receipts, name, notes);
                swRead.Stop();
                if (text == null) continue;
                stats.RcRead++;
                stats.ReadMs += swRead.ElapsedMilliseconds;

                try
                {
                    var rp = JsonSerializer.Deserialize<BoardReceipt>(text, Opt)
                             ?? throw new JsonException("回执内容为空");
                    if (string.IsNullOrWhiteSpace(rp.ReceiptId) || string.IsNullOrWhiteSpace(rp.MsgId))
                        throw new InvalidDataException("回执缺少 ReceiptId / MsgId");
                    doneRc.Add(rp.ReceiptId);
                    items.Add(rp);
                }
                catch (Exception ex)
                {
                    notes.Add("坏回执 " + name + "：" + ex.Message);
                    LastError = "坏回执：" + name;
                }
            }
        }
        return (items, notes);
    }

    /// <summary>把读到的回执按 ReceiptId 幂等推进到本机台账（锁内调用，只做内存操作）。</summary>
    static int ApplyReceipts(BoardSyncState st, List<BoardReceipt> items)
    {
        int updated = 0;
        // ★ 回执文件的枚举顺序不可控：同一批里 restored（已撤回）可能排在 applied 前面，
        //   后到的 applied 会把状态重新算成「已核对」，撤回就白撤了。
        //   这里显式把 restored 放到最后处理 —— 撤回是终局，必须压过任何历史回执。
        foreach (var rp in items.OrderBy(x => x.State == BoardSyncConsts.RcRestored ? 1 : 0))
        {
            var rec = st.Records.FirstOrDefault(r => r.MsgId == rp.MsgId);
            if (rec == null) continue;                               // 回执比消息先到：下轮再读
            // ★ 只有「自己发出去的单」才接受回执。教室机台账里同一个 MsgId 还有一条入向记录，
            //   不挡的话，别的教室机点了「已应用」，本机记录也会被推成已应用 —— 390 台规模下的串状态。
            if (rec.Direction != BoardSyncConsts.DirOut) continue;
            if (rec.ReceiptIds.Contains(rp.ReceiptId, StringComparer.Ordinal)) continue;
            rec.ReceiptIds.Add(rp.ReceiptId);

            // 已撤回是终局：迟到 / 乱序的 delivered / seen / applied / ignored / conflict
            // 都不能把它打回「已核对」或「已应用」。
            if (rec.Status == BoardSyncConsts.StRevoked && rp.State != BoardSyncConsts.RcRestored)
            {
                rec.UpdatedAt = DateTime.Now;
                continue;
            }

            switch (rp.State)
            {
                case BoardSyncConsts.RcDelivered:
                    Advance(rec, BoardSyncConsts.StDelivered); break;
                case BoardSyncConsts.RcSeen:
                    rec.Seen = true;
                    Advance(rec, BoardSyncConsts.StSeen); break;
                case BoardSyncConsts.RcIgnored:
                    rec.Decision = rp.Decision;
                    rec.DecisionId = rp.DecisionId;
                    rec.Note = rp.Note;
                    CopyReceiptDetail(rec, rp);
                    rec.Status = BoardSyncConsts.StIgnored; break;
                case BoardSyncConsts.RcConflict:
                    rec.Status = BoardSyncConsts.StConflict;
                    rec.Note = rp.Note;
                    CopyReceiptDetail(rec, rp); break;
                    case BoardSyncConsts.RcApplied:
                        rec.Decision = rp.Decision;
                        rec.DecisionId = rp.DecisionId;
                        rec.DataVersion = rp.DataVersion;
                        rec.AppliedItemId = rp.AppliedItemId;
                        rec.Note = rp.Note;
                        CopyReceiptDetail(rec, rp);
                        rec.Status = BoardSyncConsts.StApplied;
                        Verify(rec, rp);          // 有 dataVersion + 快照一致 → 已核对，否则冲突
                        break;

                    // 教室机现场撤回了这次替换 / 删除：教师机台账落成「已撤回」，
                    // 不能让一条已经还原的消息继续显示「已应用」——那会让人以为改动还在。
                    case BoardSyncConsts.RcRestored:
                        rec.Status = BoardSyncConsts.StRevoked;
                        rec.Note = string.IsNullOrWhiteSpace(rp.Note)
                            ? "教室机已撤回这次变更，原文已还原。" : rp.Note;
                        CopyReceiptDetail(rec, rp);
                        break;
            }
            rec.UpdatedAt = DateTime.Now;
            updated++;
        }
        return updated;
    }

    /// <summary>回执明细原样带进本机台账，供核对视图排版；不从变更单猜，也不重新拼。</summary>
    static void CopyReceiptDetail(BoardMessageRecord rec, BoardReceipt rp)
    {
        rec.AppliedFields = rp.AppliedFields == null
            ? new Dictionary<string, string>() : new Dictionary<string, string>(rp.AppliedFields);
        rec.AppliedStyles = rp.AppliedStyles == null
            ? new Dictionary<string, BoardTextStyle>() : new Dictionary<string, BoardTextStyle>(rp.AppliedStyles);
        rec.ArchivedFields = rp.ArchivedFields == null
            ? new Dictionary<string, string>() : new Dictionary<string, string>(rp.ArchivedFields);
        rec.ArchivedStyles = rp.ArchivedStyles == null
            ? new Dictionary<string, BoardTextStyle>() : new Dictionary<string, BoardTextStyle>(rp.ArchivedStyles);
        rec.ArchivedSnapshot = rp.ArchivedSnapshot ?? "";
        // ★ 整周替换的两个凭证必须原样带回：撤回要靠整表存档还原、要靠落地 Id 列表撤掉新行。
        //   留空等于把「还能不能再撤回」的证据擦掉（r58 撤回回执踩过同一个坑）。
        rec.ArchivedBoard = rp.ArchivedBoard ?? "";
        rec.AppliedItemIds = rp.AppliedItemIds == null
            ? new List<string>() : new List<string>(rp.AppliedItemIds);
        rec.TargetText = rp.TargetText ?? "";
        rec.DecisionBy = rp.DecisionBy ?? "";
        rec.ReceiptTime = rp.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>统一结算撤回：原消息可能和撤回消息在同一轮到达，顺序不保证。</summary>
    static void ApplyRevokes(BoardSyncState st)
    {
        foreach (var rv in st.Records
                 .Where(r => r.Order.IsRevoke && !string.IsNullOrWhiteSpace(r.Order.RevokeOf))
                 .ToList())
        {
            var target = st.Records.FirstOrDefault(r => r.MsgId == rv.Order.RevokeOf);
            if (target == null || target.Status == BoardSyncConsts.StRevoked) continue;
            if (!target.IsTerminal)
            {
                target.Status = BoardSyncConsts.StRevoked;
                target.Note = "教师机已撤回";
            }
            else
            {
                target.Note = "教师机已撤回，但本机已经应用过，请人工核对";
            }
            target.UpdatedAt = DateTime.Now;
        }
    }

    /// <summary>状态只允许按状态机顺序前进，迟到回执不能把「已核对」打回「已送达」。</summary>
    static void Advance(BoardMessageRecord rec, string next)
    {
        int a = Array.IndexOf(BoardSyncConsts.StatusOrder, rec.Status);
        int b = Array.IndexOf(BoardSyncConsts.StatusOrder, next);
        if (b >= a) rec.Status = next;
    }

    /// <summary>核对：回执里的应用后快照必须与变更单一致，且带 dataVersion，才算「已核对」。</summary>
    static void Verify(BoardMessageRecord rec, BoardReceipt rp)
    {
        var o = rec.Order;
        if (o.IsRevoke) return;
        // 「忽略 / 保留」是旁支终态：本来就没写盘、没有 dataVersion，不参与内容核对，
        // 也不能被下面的「缺 dataVersion」误判成冲突。
        if (rp.Decision is BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep) return;
        if (string.IsNullOrWhiteSpace(rp.DataVersion))
        {
            rec.Status = BoardSyncConsts.StConflict;
            rec.Note = "回执缺 dataVersion，无法核对";
            return;
        }
        foreach (var kv in o.Fields)
        {
            if (kv.Key is "bold" or "color" or "sizeLevel" or "pinned") continue;  // 格式字段不参与内容核对
            string want = (kv.Value ?? "").Trim();
            string got = rp.AppliedFields.TryGetValue(kv.Key, out var v) ? (v ?? "").Trim() : "";
            if (!string.Equals(want, got, StringComparison.Ordinal))
            {
                rec.Status = BoardSyncConsts.StConflict;
                rec.Note = $"核对不一致：{kv.Key} 期望「{want}」实际「{got}」";
                return;
            }
        }
        rec.Status = BoardSyncConsts.StVerified;
        // 别把回执里那句人话覆盖成纯技术串：核对结论追加在后面，排版时两段都看得到
        rec.Note = (string.IsNullOrWhiteSpace(rp.Note) ? "" : rp.Note + " ") +
                   "✔ 已核对：教室机落地内容与变更单一致（dataVersion=" + rp.DataVersion + "）。";
    }

    static void ExpireOld(BoardSyncState st)
    {
        string today = DateTime.Today.ToString("yyyy-MM-dd");
        foreach (var r in st.Records)
        {
            if (r.Direction != BoardSyncConsts.DirIn || r.IsTerminal) continue;
            if (string.IsNullOrWhiteSpace(r.Order.ValidDay)) continue;
            if (string.CompareOrdinal(r.Order.ValidDay, today) < 0)
            {
                r.Status = BoardSyncConsts.StExpired;
                r.Note = "变更单已过期（validDay=" + r.Order.ValidDay + "）";
            }
        }
    }

    /// <summary>打开消息 = 「已阅」。已阅不等于已改好，只有应用回执才会推进到已应用 / 已核对。</summary>
    public static (bool Ok, string Message) MarkSeen(string msgId)
    {
        BoardReceipt? rp;
        (bool Ok, string Message) res;
        lock (_stateGate) { res = MarkSeenCore(msgId, out rp); }
        // ★ 回执在锁外、后台写（r154）：打开台账时这一下原来要等共享盘，盘断了窗口直接「未响应」
        QueueReceipt(rp!);
        return res;
    }

    static (bool Ok, string Message) MarkSeenCore(string msgId, out BoardReceipt? pending)
    {
        pending = null;
        var st = LoadState();
        var rec = st.Records.FirstOrDefault(r => r.MsgId == msgId);
        if (rec == null) return (false, "找不到这条消息。");
        if (rec.Seen) return (true, "已阅（重复打开不重复发回执）。");

        rec.Seen = true;
        Advance(rec, BoardSyncConsts.StSeen);
        rec.UpdatedAt = DateTime.Now;
        SaveState(st);

        pending = new BoardReceipt
        {
            ReceiptId = BoardSyncIds.New("rc"),
            MsgId = msgId,
            ActorId = st.ActorId,
            ClassFolder = rec.Order.ClassFolder,
            State = BoardSyncConsts.RcSeen,
            DecisionId = "seen",
            Note = "电教管理员已打开查看"
        };
        return (true, "已标记已阅，并回执教师机。");
    }

    static bool WriteReceipt(IBoardTransport? t, BoardReceipt rp)
    {
        t ??= GetTransport();
        if (t == null) return false;
        try
        {
            if (t.WriteNew(rp.ClassFolder, BoardSyncConsts.Receipts, rp.FileName,
                           JsonSerializer.Serialize(rp, Opt)))
                return true;

            // ★ r254：WriteNew 的语义是「已存在就返回 false」，而队列把 false 当成「写失败」留在原地重试。
            //   一旦某条回执「其实已经写进去了，但客户端判失败」（连接中途断 / 回包丢了 / 超时但服务端已落盘），
            //   它就会在这同一条上每 30 秒重试一次，把后面排队的回执全堵死 —— 直到被 200 条上限挤掉。
            //   现场表现是「回执莫名其妙不再更新」，而且界面上一点线索都没有。
            //   所以这里补一次确认：文件已经在那儿了就算写成功，直接出队。
            if (t.Read(rp.ClassFolder, BoardSyncConsts.Receipts, rp.FileName) != null)
                return true;

            LastError = "回执写入被拒（文件既没写进也不存在，下轮补发）：" + rp.FileName;
            return false;
        }
        catch (Exception ex)
        {
            // 回执写失败不能让本机应用回滚（数据已经落盘），下轮轮询会补发
            LastError = "回执写入失败（下轮补发）：" + ex.Message;
            return false;
        }
    }

    /// <summary>列目录 / 读文件失败时明确记入报告并让本轮继续，绝不因一段断连拖垮整个轮询。</summary>
    static IReadOnlyList<string> SafeList(IBoardTransport t, string cf, string bucket, List<string> notes)
    {
        try { return t.List(cf, bucket); }
        catch (Exception ex)
        {
            string msg = "列目录失败 " + cf + "/" + bucket + "：" + ex.Message;
            notes.Add(msg);
            LastError = msg;
            return Array.Empty<string>();
        }
    }

    static string? SafeRead(IBoardTransport t, string cf, string bucket, string name, List<string> notes)
    {
        try { return t.Read(cf, bucket, name); }
        catch (Exception ex)
        {
            string msg = "读取失败 " + name + "：" + ex.Message;
            notes.Add(msg);
            LastError = msg;
            return null;
        }
    }

    // ---------------- 接收端（教室机）应用 ----------------

    /// <summary>只读取出台账里的一条记录，给全屏裁决窗显示当前可选按钮用。</summary>
    public static BoardMessageRecord? FindRecord(string msgId)
    {
        if (string.IsNullOrWhiteSpace(msgId)) return null;
        lock (_stateGate)
        {
            return LoadState().Records.FirstOrDefault(r => r.MsgId == msgId);
        }
    }

    /// <summary>
    /// 点「稍后处理」：<b>非终态延期</b>，不写裁决、不发回执、不改本机内容。
    /// <para>只记 LastPromptAt 做 30 分钟防抖，记录仍是已送达 / 未处理，以后仍可正式裁决。</para>
    /// <para>★ 和「忽略」完全两回事：忽略是终态（写回执告知教师机这条作废），
    /// 稍后处理只是「还没定主意、先留着」。台账与全屏窗都走这一个入口。</para>
    /// </summary>
    /// <param name="where">写进备注的来源，便于日后回看是在哪个界面延期的。</param>
    public static bool DeferPrompt(string msgId, string where = "全屏弹窗")
    {
        if (string.IsNullOrWhiteSpace(msgId)) return false;
        lock (_stateGate)
        {
            var st = LoadState();
            var rec = st.Records.FirstOrDefault(r => r.MsgId == msgId);
            if (rec == null || rec.Direction != BoardSyncConsts.DirIn || rec.IsTerminal) return false;
            rec.LastPromptAt = DateTime.Now;
            string note = $"{where}：已选择稍后处理（未裁决，内容未改动）。";
            // 连点几次只留第一条备注，别把台账备注刷成一串重复行
            if (!rec.Note.Contains("已选择稍后处理"))
                rec.Note = string.IsNullOrWhiteSpace(rec.Note) ? note : rec.Note + "\n" + note;
            SaveState(st);
            return true;
        }
    }

    /// <summary>
    /// 电教管理员裁决并应用。bypassRole 只给 --sync-check 诊断用：
    /// 正常运行必须由教室机默认身份（电教管理员）单人应用。
    /// <para>targetItemId / targetBaseSignature：教师机没拿到教室机快照时，
    /// 由电教管理员在教室机现场指定要替换 / 删除的本机条目及其当前值签名。</para>
    /// </summary>
    public static (bool Ok, string Message, BoardReceipt? Receipt) Apply(
        string msgId, string decision, bool bypassRole = false,
        string? targetItemId = null, string? targetBaseSignature = null, bool auto = false)
    {
        // 应用要改「台账 + 本机作业/缺交文件」，全程独占台账：后台轮询此刻只等，不会插进来写。
        // ★ 回执不在锁里写（r154）：盘断了等 SMB 的会变成裁决按钮，而不是共享盘。
        (bool Ok, string Message, BoardReceipt? Receipt) res;
        BoardReceipt? pending;
        lock (_stateGate)
        {
            res = ApplyCore(msgId, decision, bypassRole, targetItemId, targetBaseSignature, auto, out pending);
        }
        QueueReceipt(pending!);
        return res;
    }

    static (bool Ok, string Message, BoardReceipt? Receipt) ApplyCore(
        string msgId, string decision, bool bypassRole,
        string? targetItemId, string? targetBaseSignature, bool auto,
        out BoardReceipt? pending)
    {
        pending = null;
        LastError = null;
        var st = LoadState();
        var rec = st.Records.FirstOrDefault(r => r.MsgId == msgId);
        if (rec == null) return (false, "找不到这条变更单。", null);
        // ★ 最后一道兜底：即使旧台账里残留别班单，也绝不允许写进本机单份板报数据。
        //   正常流程在 PullCore 入档前已经拒收；这里防的是手工导入 / 迁移期遗留。
        if (!OrderMatchesThisMachine(rec.Order.ClassKey))
            return (false, "这条变更单属于「" + (rec.Order.ClassKey ?? "空") +
                           "」，不是本机锁定的「" + LockedClassKey() + "」，未应用。", null);
        // 自动增加只认「还没处理过的新收件」，绝不覆盖人工裁决 / 已终结 / 已撤回的单
        if (auto)
        {
            if (decision != BoardSyncConsts.DecAppend)
                return (false, "自动应用只允许「增加」。", null);
            if (rec.Direction != BoardSyncConsts.DirIn || rec.IsTerminal ||
                !string.IsNullOrWhiteSpace(rec.Decision) ||
                rec.Status is not (BoardSyncConsts.StDelivered or BoardSyncConsts.StSeen))
                return (false, "这条已经有裁决或已终结，跳过自动增加。", null);
            if (rec.Status == BoardSyncConsts.StRevoked)
                return (false, "教师机已撤回这条，不再自动应用。", null);
        }
        if (!bypassRole && !UserSession.IsStudent)
            return (false, "只有电教管理员（教室机）能应用变更单；教师机只能发送与核对。", null);
        if (!BoardSyncConsts.DecisionsFor(rec.Order.Op).Contains(decision, StringComparer.Ordinal))
            return (false, "这个操作不支持裁决「" + decision + "」。", null);
        if (rec.Order.IsRevoke)
            return (false, "撤回通知不需要应用。", null);
        if (rec.Order.IsSeatPlan)
        {
            if (auto) return (false, "座位包整表替换必须人工确认，不允许自动落地。", null);
            if (decision == BoardSyncConsts.DecAppend)
                return (false, "座位包只允许「整包覆盖（替换原座位）」或「忽略」，不能追加。", null);
        }

        string decisionId = BoardSyncIds.Hash(msgId + "|" + decision)[..10];
        if (rec.DecisionId == decisionId && rec.IsTerminal)
            return (true, "这条变更单已经按同一裁决处理过（幂等跳过）。", null);

        var o = rec.Order;
        if (!string.IsNullOrWhiteSpace(o.ValidDay) &&
            string.CompareOrdinal(o.ValidDay, DateTime.Today.ToString("yyyy-MM-dd")) < 0)
        {
            rec.Status = BoardSyncConsts.StExpired;
            SaveState(st);
            return (false, "变更单已过期，未应用。", null);
        }

        // 教师机没拿到教室机快照时 ItemId 可能为空（这正是「替换变新增」的根因）。
        // 教室机可现场指定一条本机条目；没指定且本机也没有该 Id 时，替换 / 删除必须拒绝，
        // 绝不能悄悄走新增分支。
        string targetId = string.IsNullOrWhiteSpace(targetItemId) ? o.ItemId : targetItemId.Trim();
        string baseSig = targetBaseSignature ?? o.BaseSignature;
        bool manualTarget = !string.Equals(targetId, o.ItemId, StringComparison.Ordinal);
        // 整周「替换」的对象是整张值日表，没有单一目标条目 —— 这条守卫对它不适用。
        if (!o.IsWeeklyDuty && !o.IsSeatPlan &&
            decision is BoardSyncConsts.DecReplace or BoardSyncConsts.DecDelete &&
            !LocalHasItem(o.Entity, targetId))
        {
            string why = string.IsNullOrWhiteSpace(targetId) ? "（变更单没带目标 Id）" : "（" + targetId + "）";
            return (false, "教室里找不到要" +
                           (decision == BoardSyncConsts.DecReplace ? "替换" : "删除") +
                           "的目标条目" + why + "。点该裁决时可从本机现有条目里指定一条；" +
                           "若本来就是要新增一条，请改选「增加」。", null);
        }

        bool drift = false;
        string archived = "";
        var archivedFields = new Dictionary<string, string>();
        var archivedStyles = new Dictionary<string, BoardTextStyle>();
        string appliedId = "";
        var appliedItemIds = new List<string>();
        string archivedBoard = "";      // 整周替换前的整张值日便签 JSON
        string dataVersion = "";
        var appliedFields = new Dictionary<string, string>(o.Fields);
        var appliedStyles = new Dictionary<string, BoardTextStyle>();

        if (decision is not (BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep))
        {
            switch (o.Entity)
            {
                case BoardSyncConsts.EntityHomework:
                {
                    var board = Store.LoadHomework() ?? new HomeworkBoard();
                    board.Items ??= new List<HomeworkItem>();
                    var found = board.Items.FirstOrDefault(x => x.Id == targetId);
                    if (found != null && found.Deleted)
                        return (false, "目标条目已是墓碑，拒绝改写（TOMBSTONE_GUARD）。", null);

                    drift = found != null && !string.IsNullOrWhiteSpace(baseSig) &&
                            BoardSyncIds.Signature(o.Entity, targetId, FieldsOf(found), StylesOf(found)) != baseSig;

                    if (decision is BoardSyncConsts.DecDelete or BoardSyncConsts.DecReplace)
                    {
                        if (found == null)
                            return (false, "本机找不到目标作业条目，未改动；请指定目标或改选「增加」。", null);
                        archived = JsonSerializer.Serialize(found, Opt);
                        archivedFields = FieldsOf(found);
                        archivedStyles = StylesOf(found);
                        found.Deleted = true;         // 软删除，被覆盖版本全文进回执存档，可撤回
                        if (decision == BoardSyncConsts.DecDelete) appliedId = found.Id;
                    }
                    if (decision != BoardSyncConsts.DecDelete)
                    {
                        appliedId = BoardSyncIds.DerivedItemId(targetId, o.MsgId);
                        if (!board.Items.Any(x => x.Id == appliedId && !x.Deleted))
                        {
                            var it = new HomeworkItem
                            {
                                Id = appliedId, Parent = targetId, Origin = "remote", Deleted = false
                            };
                            // 发布窗不再下发字体格式（Styles 恒为空）：
                            // 「替换」沿用被覆盖条目的现有样式，别把教室机自己调好的字号 / 颜色压回默认；
                            // 「新增」没有 found，就用 new HomeworkItem() 的出厂值（特大 + 默认墨色）。
                            // 老变更单仍带 Styles 时按原逻辑整块覆盖，历史数据行为不变。
                            if (found != null && (o.Styles == null || o.Styles.Count == 0))
                                InheritHomeworkStyle(it, found);
                            FillHomework(it, o.Fields, o.Styles);
                            board.Items.Add(it);
                        }
                    }
                    Store.SaveHomework(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError, null);
                    dataVersion = DataVersion(Store.LoadHomework());
                    var after = (Store.LoadHomework()?.Items ?? new List<HomeworkItem>())
                                .FirstOrDefault(x => x.Id == appliedId);
                    appliedFields = after != null ? FieldsOf(after) : new Dictionary<string, string>(o.Fields);
                    appliedStyles = after != null ? StylesOf(after) : new Dictionary<string, BoardTextStyle>();
                    break;
                }

                case BoardSyncConsts.EntityMissing:
                {
                    var board = Store.LoadMissingBoard() ?? new MissingBoard();
                    board.Items ??= new List<MissingHomeworkItem>();
                    var found = board.Items.FirstOrDefault(x => x.Id == targetId);
                    if (found != null && found.Deleted)
                        return (false, "目标条目已是墓碑，拒绝改写（TOMBSTONE_GUARD）。", null);

                    drift = found != null && !string.IsNullOrWhiteSpace(baseSig) &&
                            BoardSyncIds.Signature(o.Entity, targetId, FieldsOf(found), StylesOf(found)) != baseSig;

                    if (decision is BoardSyncConsts.DecDelete or BoardSyncConsts.DecReplace)
                    {
                        if (found == null)
                            return (false, "本机找不到目标缺交条目，未改动；请指定目标或改选「增加」。", null);
                        archived = JsonSerializer.Serialize(found, Opt);
                        archivedFields = FieldsOf(found);
                        archivedStyles = StylesOf(found);
                        found.Deleted = true;
                        if (decision == BoardSyncConsts.DecDelete) appliedId = found.Id;
                    }
                    if (decision != BoardSyncConsts.DecDelete)
                    {
                        appliedId = BoardSyncIds.DerivedItemId(targetId, o.MsgId);
                        if (!board.Items.Any(x => x.Id == appliedId && !x.Deleted))
                        {
                            var it = new MissingHomeworkItem
                            {
                                Id = appliedId, Parent = targetId, Origin = "remote", Deleted = false
                            };
                            if (found != null && (o.Styles == null || o.Styles.Count == 0))
                                InheritMissingStyle(it, found);   // 替换沿用教室机旧样式
                            FillMissing(it, o.Fields, o.Styles);
                            board.Items.Add(it);
                        }
                    }
                    Store.SaveMissingBoard(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError, null);
                    dataVersion = DataVersion(Store.LoadMissingBoard());
                    var after = (Store.LoadMissingBoard()?.Items ?? new List<MissingHomeworkItem>())
                                .FirstOrDefault(x => x.Id == appliedId);
                    appliedFields = after != null ? FieldsOf(after) : new Dictionary<string, string>(o.Fields);
                    appliedStyles = after != null ? StylesOf(after) : new Dictionary<string, BoardTextStyle>();
                    break;
                }

                case BoardSyncConsts.EntityNotice:
                {
                    // ★ 必须用全量（含墓碑）：拿过滤后的列表写回会把墓碑整批丢掉，等于又变回物理删除，
                    //   一条已撤回的通知就会在下一次拉取时被重新加回来。
                    var list = Store.LoadNotificationsAll();
                    var found = list.FirstOrDefault(x => x.Id == targetId && !x.Deleted);
                    drift = found != null && !string.IsNullOrWhiteSpace(baseSig) &&
                            BoardSyncIds.Signature(o.Entity, targetId, FieldsOf(found)) != baseSig;

                    if (decision is BoardSyncConsts.DecDelete or BoardSyncConsts.DecReplace)
                    {
                        if (found == null)
                            return (false, "本机找不到目标通知，未改动；请指定目标或改选「增加」。", null);
                        archived = JsonSerializer.Serialize(found, Opt);
                        archivedFields = FieldsOf(found);
                        // 打墓碑而不是移除：物理删除会让晚到的旧指令把它「复活」
                        found.Deleted = true;
                        found.DeletedAt = DateTime.Now;
                        if (decision == BoardSyncConsts.DecDelete) appliedId = found.Id;
                    }
                    if (decision != BoardSyncConsts.DecDelete)
                    {
                        appliedId = BoardSyncIds.DerivedItemId(targetId, o.MsgId);
                        // 命中墓碑也算「已经有了」—— 这正是「已撤回的通知不会被复活」的关键
                        // ★ 已被管理员「彻底删除」的 id 更要拦住：数据都抹了，晚到的指令不许再加回来
                        if (!list.Any(x => x.Id == appliedId)
                            && !NotificationCleanupService.IsDropped(appliedId))
                        {
                            // 「覆盖同标题」由发布老师逐条决定；置顶的旧通知不覆盖
                            if (o.OverwriteSame)
                            {
                                string newTitle = (Get(o.Fields, "title") ?? "").Trim();
                                if (newTitle.Length > 0)
                                {
                                    foreach (var old in list.Where(x => !x.Deleted && !x.Pinned
                                                 && x.Scope == "local"
                                                 && (x.Title ?? "").Trim() == newTitle).ToList())
                                    {
                                        old.Deleted = true;
                                        old.DeletedAt = DateTime.Now;
                                    }
                                }
                            }
                            var added = new Notification
                            {
                                Id = appliedId,
                                Title = Get(o.Fields, "title"),
                                Content = Get(o.Fields, "content"),
                                Pinned = Get(o.Fields, "pinned") == "true",
                                Scope = "local",          // 本班通知绝不进主数据包
                                CreatedAt = DateTime.Now,
                                DueAt = o.DueAt                // 绝对时间点，不按天换算
                            };
                            // ★ 原有通知已有内容 → 沿用它的字体格式（含教室机本地调过的字号）；
                            //   原来为空 / 全新添加 → 默认特大加粗，照顾教室后排。
                            EnsureNoticeBigStyle(added, found);
                            list.Add(added);
                        }
                    }
                    Store.SaveNotifications(list);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError, null);
                    dataVersion = DataVersion(Store.LoadNotifications());
                    var after = Store.LoadNotificationsAll()
                                     .FirstOrDefault(x => x.Id == appliedId && !x.Deleted);
                    appliedFields = after != null ? FieldsOf(after)
                        : new Dictionary<string, string>(o.Fields);
                    break;
                }

                case BoardSyncConsts.EntityDuty when o.IsWeeklyDuty:
                {
                    // 一次安排一周：一条变更单落地 N 条值日条目，各自用确定性派生 Id
                    // （同一张单在两台机器上算出的 Id 必然一致，教室机本地改过的也能按 Id 对上）。
                    var board = Store.LoadDuty();
                    board.Items ??= new List<DutyItem>();
                    bool hadDutyContent = board.LiveCount > 0;   // 打墓碑前先记：原来有没有内容

                    if (decision == BoardSyncConsts.DecReplace)
                    {
                        // 整表存档：把替换前的整张值日便签（含墓碑）原样留下来，撤回时整表还原。
                        archivedBoard = JsonSerializer.Serialize(board, Opt);
                        archived = "WEEKLY_BOARD";   // 非空标记：让「撤回这次替换」按钮出现
                        archivedFields = new Dictionary<string, string>
                        {
                            ["day"] = BoardSyncConsts.WeekDayTag,
                            ["duty"] = "原值日表 " + board.LiveCount + " 条",
                            ["names"] = BoardSyncConsts.WeekRowsBrief(
                                board.LiveItems.Select(x => new BoardDutyRow
                                { Day = x.Day, Duty = x.Duty, Names = x.Names }))
                        };
                        foreach (var x in board.Items)
                            if (!x.Deleted) x.Deleted = true;   // 软删除，物理删会让晚到的旧指令把它复活
                    }

                    // 逐格覆盖（教师机用矩阵表发的值日）：只动表里出现的 (星期, 岗位)。
                    // 有人名 = 覆盖、"-" = 清空、没出现的格子一概不碰。
                    // 先整表存档，撤回时整表还原（和「整表替换」共用同一条还原通道）。
                    bool cellPatch = o.DutyCellPatch && decision == BoardSyncConsts.DecAppend;
                    if (cellPatch)
                    {
                        archivedBoard = JsonSerializer.Serialize(board, Opt);
                        archived = "WEEKLY_CELL";   // 非空标记：让「撤回」按钮出现
                        archivedFields = new Dictionary<string, string>
                        {
                            ["day"] = BoardSyncConsts.WeekDayTag,
                            ["duty"] = "原值日表 " + board.LiveCount + " 条",
                            ["names"] = BoardSyncConsts.WeekRowsBrief(
                                board.LiveItems.Select(x => new BoardDutyRow
                                { Day = x.Day, Duty = x.Duty, Names = x.Names }))
                        };
                    }

                    var landed = new List<BoardDutyRow>();

                    if (cellPatch)
                    {
                        foreach (var r in o.WeekRows)
                        {
                            string day = NormalizeDutyDay(r.Day);
                            string role = (r.Duty ?? "").Trim();
                            string names = (r.Names ?? "").Trim();
                            if (role.Length == 0) continue;

                            // ★ 按 (星期, 岗位) 找现有条目，而不是按 Id：老整周单的 Id 里带着
                            //   行号和 msgId，重发一次就换一个 Id，按 Id 找必然找不到 → 越堆越多。
                            var cell = board.Items.Where(x => !x.Deleted
                                        && string.Equals((x.Day ?? "").Trim(), day, StringComparison.Ordinal)
                                        && string.Equals((x.Duty ?? "").Trim(), role, StringComparison.Ordinal))
                                          .ToList();

                            if (names == "-")
                            {
                                // 清空这一格：打墓碑，物理删会让晚到的旧指令把它复活
                                foreach (var x in cell) x.Deleted = true;
                                // ★ 清空的格子也要进 landed：核对是拿「变更单字段」逐字比「落地后快照」，
                                // 少这一格会让天数 / 摘要都对不上，整单被判成「核对不一致」。
                                landed.Add(new BoardDutyRow { Day = day, Duty = role, Names = "-" });
                                continue;
                            }
                            if (names.Length == 0) continue;

                            if (cell.Count > 0)
                            {
                                var keep = cell[0];
                                keep.Names = names;
                                // 同一格的历史重复项合并掉，否则便签里会继续显示「张三、李四」
                                foreach (var dup in cell.Skip(1)) dup.Deleted = true;
                                appliedItemIds.Add(keep.Id);
                                if (appliedId.Length == 0) appliedId = keep.Id;
                                // 用 day / role（而不是 keep.Day）回填：核对是逐字比字符串，
                                // 老条目里若带空格就会被判成不一致。
                                landed.Add(new BoardDutyRow { Day = day, Duty = role, Names = names });
                            }
                            else
                            {
                                string id = BoardSyncIds.DerivedItemId("dutycell-" + day + "-" + role, o.MsgId);
                                var it = new DutyItem
                                { Id = id, Parent = "", Origin = "remote", Deleted = false };
                                FillDuty(it, new Dictionary<string, string>
                                { ["day"] = day, ["duty"] = role, ["names"] = names });
                                board.Items.Add(it);
                                appliedItemIds.Add(id);
                                if (appliedId.Length == 0) appliedId = id;
                                landed.Add(new BoardDutyRow { Day = day, Duty = role, Names = names });
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < o.WeekRows.Count; i++)
                        {
                        var r = o.WeekRows[i];
                        string id = BoardSyncIds.DerivedItemId("week-" + (r.Day ?? "") + "-" + i, o.MsgId);
                        var it = board.Items.FirstOrDefault(x => x.Id == id && !x.Deleted);
                        if (it == null)
                        {
                            it = new DutyItem
                            {
                                Id = id, Parent = "", Origin = "remote", Deleted = false,
                                Day = r.Day ?? "", Duty = r.Duty ?? "", Names = r.Names ?? ""
                            };
                            // 星期只认 DayNames：手写一个「星期一」会让这一条在便签里排到最后
                            FillDuty(it, new Dictionary<string, string>
                            { ["day"] = r.Day ?? "", ["duty"] = r.Duty ?? "", ["names"] = r.Names ?? "" });
                            board.Items.Add(it);
                        }
                        appliedItemIds.Add(id);
                        if (appliedId.Length == 0) appliedId = id;
                        landed.Add(new BoardDutyRow
                        { Day = it.Day ?? "", Duty = it.Duty ?? "", Names = it.Names ?? "" });
                        }
                    }

                    // ★ 原来为空 / 全新添加 → 整板默认特大加粗；已有内容 → 保留原格式
                    EnsureDutyBigStyle(board, hadDutyContent);
                    Store.SaveDuty(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError, null);
                    dataVersion = DataVersion(Store.LoadDuty());
                    // 核对走老通道：把落地后的整周表重新折成 day/duty/names 三个字段
                    appliedFields = BoardSyncConsts.WeekFields(landed);
                    appliedStyles = new Dictionary<string, BoardTextStyle>();
                    break;
                }

                case BoardSyncConsts.EntityDuty:
                {
                    // LoadDuty 永不返回 null（没文件时给一个空白板），所以这里不写 ?? 兜底
                    var board = Store.LoadDuty();
                    board.Items ??= new List<DutyItem>();
                    bool hadDutyContent = board.LiveCount > 0;   // 打墓碑前先记：原来有没有内容
                    var found = board.Items.FirstOrDefault(x => x.Id == targetId);
                    if (found != null && found.Deleted)
                        return (false, "目标条目已是墓碑，拒绝改写（TOMBSTONE_GUARD）。", null);

                    drift = found != null && !string.IsNullOrWhiteSpace(baseSig) &&
                            BoardSyncIds.Signature(o.Entity, targetId, FieldsOf(found), StylesOf(found)) != baseSig;

                    if (decision is BoardSyncConsts.DecDelete or BoardSyncConsts.DecReplace)
                    {
                        if (found == null)
                            return (false, "本机找不到目标值日条目，未改动；请指定目标或改选「增加」。", null);
                        archived = JsonSerializer.Serialize(found, Opt);
                        archivedFields = FieldsOf(found);
                        archivedStyles = StylesOf(found);
                        found.Deleted = true;
                        if (decision == BoardSyncConsts.DecDelete) appliedId = found.Id;
                    }
                    if (decision != BoardSyncConsts.DecDelete)
                    {
                        appliedId = BoardSyncIds.DerivedItemId(targetId, o.MsgId);
                        if (!board.Items.Any(x => x.Id == appliedId && !x.Deleted))
                        {
                            var it = new DutyItem
                            {
                                Id = appliedId, Parent = targetId, Origin = "remote", Deleted = false
                            };
                            FillDuty(it, o.Fields);
                            board.Items.Add(it);
                        }
                    }
                    // ★ 原来为空 / 全新添加 → 整板默认特大加粗；已有内容 → 保留原格式
                    EnsureDutyBigStyle(board, hadDutyContent);
                    Store.SaveDuty(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError, null);
                    dataVersion = DataVersion(Store.LoadDuty());
                    var after = (Store.LoadDuty().Items ?? new List<DutyItem>())
                                .FirstOrDefault(x => x.Id == appliedId);
                    appliedFields = after != null ? FieldsOf(after) : new Dictionary<string, string>(o.Fields);
                    appliedStyles = new Dictionary<string, BoardTextStyle>();   // 值日不带字段级样式
                    break;
                }

                case BoardSyncConsts.EntitySeatPlan:
                {
                    var pkg = SeatPackageApplier.Deserialize(o.SeatPackageJson);
                    var (ok, err, diff, backup) = SeatPackageApplier.Apply(pkg, LockedClassKey(),
                        "座位包订单 " + o.MsgId + "（" + o.Sender + "）");
                    if (!ok) return (false, err, null);
                    // 备份名进回执存档，教室机可由此一步撤销（RestoreArchived）
                    archived = backup;
                    appliedId = "seat-" + o.MsgId;
                    appliedFields = new Dictionary<string, string>(o.Fields)
                    {
                        ["seat"] = diff?.Summary ?? "座位包已应用"
                    };
                    dataVersion = SeatStore.LoadRoster().Students.Count + ":" + SeatStore.LoadSeating().Cells.Count;
                    break;
                }

                default:
                    return (false, "不认识的内容类型：" + o.Entity, null);
            }
        }
        bool ignored = decision is BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep;
        if (decision == BoardSyncConsts.DecDelete) appliedFields = new Dictionary<string, string>();

        // 处理说明写成一句人话：说清「从什么改成什么」「原文存到哪了」「有没有本地改动」。
        string oldText = !string.IsNullOrWhiteSpace(o.TargetText)
            ? o.TargetText
            : archivedFields.Count > 0 ? BoardSyncConsts.Brief(archivedFields) : "（原文未记录）";
        string newText = BoardSyncConsts.Brief(o.Fields);
        // 逐格覆盖的「写了几格、清了几格」：只说「N 格」会把清空也算成写入，看起来像多写了内容
        int cellCleared = o.WeekRows.Count(r => (r.Names ?? "").Trim() == "-");
        int cellWritten = o.WeekRows.Count - cellCleared;
        string cellStat = cellCleared > 0
            ? cellWritten + " 格写入、" + cellCleared + " 格清空"
            : cellWritten + " 格写入";
        string note = decision switch
        {
            BoardSyncConsts.DecReplace when o.IsWeeklyDuty =>
                "已把教室机值日表整表换成这一周（" + o.WeekRows.Count + " 天）；原表已完整存档，可按底部「撤回」整周还原。",
            // 逐格覆盖：只有表里写到的格子会动，没写到的保持原样
            BoardSyncConsts.DecAppend when o.IsWeeklyDuty && o.DutyCellPatch && auto =>
                "⚡ 教师机指定「直接写入」：教室机已按格子写入值日表（" + cellStat
                + "，无需电教管理员确认）；表里没写到的格子保持原样，可撤回整表还原。",
            BoardSyncConsts.DecAppend when o.IsWeeklyDuty && o.DutyCellPatch =>
                "已按格子写入教室机值日表（" + cellStat
                + "）；表里没写到的格子保持原样，可按底部「撤回」整表还原。",
            BoardSyncConsts.DecAppend when o.IsWeeklyDuty =>
                "已把这一周 " + o.WeekRows.Count + " 天追加到教室机值日表；原有条目全部保留。",
            BoardSyncConsts.DecAppend when auto =>
                "⚡ 教师机指定「直接增加」：教室机已自动新增一条通知（无需电教管理员确认），原有通知全部保留。",
            BoardSyncConsts.DecReplace =>
                $"已替换：「{oldText}」→「{newText}」。原条目已移入存档（软删除），可按存档人工撤回。",
            BoardSyncConsts.DecAppend =>
                "已新增一条：" + newText + "；教室机原有内容全部保留。" +
                (!string.IsNullOrWhiteSpace(targetId) && !LocalHasItem(o.Entity, targetId)
                    ? "（变更单带的目标在教室里已不存在，按纯新增处理）" : ""),
            BoardSyncConsts.DecDelete =>
                "已删除：「" + oldText + "」（写墓碑，不做物理删除）。",
            BoardSyncConsts.DecIgnore => "按裁决忽略，本机数据未改动。",
            BoardSyncConsts.DecKeep => "按裁决保留不改，本机数据未改动。",
            _ => "已处理。"
        };
        if (manualTarget) note += " 目标由电教管理员在教室机现场指定。";
        // 富文本说清楚：老师最想确认的就是「我调的加粗 / 红色 / 特大有没有传过去」
        string styleText = BoardSyncConsts.FormatStyles(o.Styles).Replace("\n", "；");
        if (styleText.Length > 0 && !ignored) note += " 格式：" + styleText + "。";
        if (drift) note += " ⚠ base 有漂移：教室机本地内容在发出后改过，已按裁决执行。";
        else if (!ignored) note += " base 一致。";

        string decisionBy = auto ? "教室机自动增加"
                                 : UserSession.Current?.Username ?? "电教管理员";
        var rp = new BoardReceipt
        {
            ReceiptId = BoardSyncIds.New("rc"),
            MsgId = msgId,
            ActorId = st.ActorId,
            ClassFolder = o.ClassFolder,
            State = ignored ? BoardSyncConsts.RcIgnored : BoardSyncConsts.RcApplied,
            Decision = decision,
            DecisionId = decisionId,
            DataVersion = dataVersion,
            AppliedItemId = appliedId,
            AppliedItemIds = new List<string>(appliedItemIds),
            ArchivedBoard = archivedBoard,
            AppliedFields = appliedFields,
            AppliedStyles = appliedStyles,
            ArchivedSnapshot = archived,
            ArchivedFields = archivedFields,
            ArchivedStyles = archivedStyles,
            TargetText = oldText,
            DecisionBy = decisionBy,
            Note = note,
            CreatedAt = DateTime.Now
        };
        pending = rp;   // ★ 锁内不写共享盘：交给 Apply() 在锁外排队补发（r154）

        rec.Decision = decision;
        rec.DecisionId = decisionId;
        rec.DataVersion = dataVersion;
        rec.AppliedItemId = appliedId;
        rec.Note = rp.Note;
        CopyReceiptDetail(rec, rp);   // 教室机本机台账也留一份完整回执明细
        rec.Status = ignored ? BoardSyncConsts.StIgnored : BoardSyncConsts.StApplied;
        rec.ReceiptIds.Add(rp.ReceiptId);
        rec.UpdatedAt = DateTime.Now;
        Verify(rec, rp);      // 教室机本机也推进到「已核对」
        SaveState(st);

        return (true, "已按「" + BoardSyncConsts.DecisionShort(decision) + "」应用" +
                      (drift ? "（检测到 base 漂移）" : "") + "，回执已写。", rp);
    }

    // ---------------- 撤回：把「替换 / 删除」的存档原文还原回本机 ----------------

    /// <summary>
    /// 教室机现场撤回一次「替换 / 删除」：按回执里的整条存档原文还原，并把这次变更新增的那条软删除。
    ///
    /// <para>★ 只用 <see cref="BoardReceipt.ArchivedSnapshot"/>，绝不靠字段重新拼一条 ——
    /// 重新拼会丢掉 Id / 格式 / 墓碑标记，还原出来的就是一条「长得像」的新条目。</para>
    /// <para>★ 还原后写一份 <c>restored</c> 回执：教师机台账会变成「已撤回」并看到原因，
    /// 不给「悄悄改回去了但没人知道」留口子。</para>
    /// </summary>
    public static (bool Ok, string Message) RestoreArchived(string msgId, bool bypassRole = false)
    {
        (bool Ok, string Message) res;
        BoardReceipt? pending;
        lock (_stateGate) { res = RestoreArchivedCore(msgId, bypassRole, out pending); }
        QueueReceipt(pending!);   // ★ 锁外后台写回执（r154）
        return res;
    }

    static (bool Ok, string Message) RestoreArchivedCore(string msgId, bool bypassRole, out BoardReceipt? pending)
    {
        pending = null;
        LastError = null;
        var st = LoadState();
        var rec = st.Records.FirstOrDefault(r => r.MsgId == msgId);
        if (rec == null) return (false, "找不到这条变更单。");
        if (!bypassRole && !UserSession.IsStudent)
            return (false, "只有电教管理员（教室机）能还原教室机的本机数据。");
        // 幂等判定必须在「有没有存档」之前：撤回回执会把台账里的存档字段重写一遍，
        // 先判存档的话第二次点撤回会被误报成「没有存档，无法还原」。
        if (rec.Status == BoardSyncConsts.StRevoked)
            return (true, "这条已经撤回过了（幂等跳过），本机数据没有再改动。");
        if (string.IsNullOrWhiteSpace(rec.ArchivedSnapshot))
            return (false, "这条变更单没有存档原文（只有「替换 / 删除」才存档），无法还原。");

        var o = rec.Order;
        string appliedId = rec.AppliedItemId;
        string restoredId = "";
        var restoredFields = new Dictionary<string, string>();

        try
        {
            if (o.IsWeeklyDuty)
            {
                // 整周替换的存档是「整张值日便签」，不是某一条 —— 必须整表还原，
                // 按单条 DutyItem 解析只会得到一条长得像却不完整的数据。
                if (string.IsNullOrWhiteSpace(rec.ArchivedBoard))
                    return (false, "整周存档缺失（只有「整表换成这一周」才存档），无法还原。");
                var oldBoard = JsonSerializer.Deserialize<DutyBoard>(rec.ArchivedBoard, Opt)
                               ?? throw new InvalidDataException("存档内容为空");
                oldBoard.Items ??= new List<DutyItem>();

                // 应用之后教室机本地新增的条目要留着：整表还原不该抹掉别人刚加的值日
                var nowBoard = Store.LoadDuty();
                foreach (var x in nowBoard.Items ?? new List<DutyItem>())
                {
                    if (oldBoard.Items.Any(y => string.Equals(y.Id, x.Id, StringComparison.Ordinal))) continue;
                    if (rec.AppliedItemIds.Any(id => string.Equals(id, x.Id, StringComparison.Ordinal))) continue;
                    oldBoard.Items.Add(x);
                }

                Store.SaveDuty(oldBoard);
                if (Store.LastWriteError != null) return (false, Store.LastWriteError);
                var restoredRows = oldBoard.LiveItems.Select(x => new BoardDutyRow
                { Day = x.Day, Duty = x.Duty, Names = x.Names }).ToList();
                restoredId = restoredRows.Count > 0 ? "week-restored" : "";
                restoredFields = BoardSyncConsts.WeekFields(restoredRows);
            }
            else if (o.Entity == BoardSyncConsts.EntitySeatPlan)
            {
                string bk = rec.ArchivedSnapshot;
                if (!SeatStore.Restore(bk))
                    return (false, "座位包备份「" + bk + "」已不存在，无法撤销。");
                restoredId = "seat-restored";
                restoredFields = new Dictionary<string, string> { ["seat"] = "已撤销到备份 " + bk };
            }
            else
            switch (o.Entity)
            {
                case BoardSyncConsts.EntityHomework:
                {
                    var old = JsonSerializer.Deserialize<HomeworkItem>(rec.ArchivedSnapshot, Opt);
                    if (old == null) return (false, "存档原文无法解析，未改动。");
                    var board = Store.LoadHomework() ?? new HomeworkBoard();
                    board.Items ??= new List<HomeworkItem>();

                    // 撤掉这次替换出来的那条（软删除：物理删掉会让晚到的旧指令把它「复活」）
                    var made = board.Items.FirstOrDefault(x => x.Id == appliedId && !x.Deleted);
                    if (made != null && appliedId != old.Id) made.Deleted = true;

                    var back = board.Items.FirstOrDefault(x => x.Id == old.Id);
                    if (back == null)
                    {
                        old.Deleted = false;
                        board.Items.Add(old);
                    }
                    else
                    {
                        back.Deleted = false;
                        back.Subject = old.Subject;
                        back.Content = old.Content;
                        back.SubjectStyle = old.SubjectStyle;
                        back.ContentStyle = old.ContentStyle;
                    }
                    Store.SaveHomework(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError);

                    restoredId = old.Id;
                    var now = (Store.LoadHomework()?.Items ?? new List<HomeworkItem>())
                              .FirstOrDefault(x => x.Id == restoredId);
                    restoredFields = now != null ? FieldsOf(now) : FieldsOf(old);
                    break;
                }

                case BoardSyncConsts.EntityMissing:
                {
                    var old = JsonSerializer.Deserialize<MissingHomeworkItem>(rec.ArchivedSnapshot, Opt);
                    if (old == null) return (false, "存档原文无法解析，未改动。");
                    var board = Store.LoadMissingBoard() ?? new MissingBoard();
                    board.Items ??= new List<MissingHomeworkItem>();

                    var made = board.Items.FirstOrDefault(x => x.Id == appliedId && !x.Deleted);
                    if (made != null && appliedId != old.Id) made.Deleted = true;

                    var back = board.Items.FirstOrDefault(x => x.Id == old.Id);
                    if (back == null)
                    {
                        old.Deleted = false;
                        board.Items.Add(old);
                    }
                    else
                    {
                        back.Deleted = false;
                        back.Subject = old.Subject;
                        back.Students = old.Students;
                        back.SubjectStyle = old.SubjectStyle;
                        back.ContentStyle = old.ContentStyle;
                    }
                    Store.SaveMissingBoard(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError);

                    restoredId = old.Id;
                    var now = (Store.LoadMissingBoard()?.Items ?? new List<MissingHomeworkItem>())
                              .FirstOrDefault(x => x.Id == restoredId);
                    restoredFields = now != null ? FieldsOf(now) : FieldsOf(old);
                    break;
                }

                case BoardSyncConsts.EntityNotice:
                {
                    var old = JsonSerializer.Deserialize<Notification>(rec.ArchivedSnapshot, Opt);
                    if (old == null) return (false, "存档原文无法解析，未改动。");
                    var list = Store.LoadNotificationsAll();

                    // 撤掉这次替换 / 覆盖出来的那条（软删除，和值日一致）
                    if (!string.IsNullOrWhiteSpace(appliedId) && appliedId != old.Id)
                    {
                        var made = list.FirstOrDefault(x => x.Id == appliedId && !x.Deleted);
                        if (made != null) { made.Deleted = true; made.DeletedAt = DateTime.Now; }
                    }
                    // 存档原文可能已经在列表里（只是被打了墓碑）：复活它，而不是再插一条重复的
                    var back = list.FirstOrDefault(x => x.Id == old.Id);
                    if (back == null)
                    {
                        // 撤销裁决是用户明确要求的恢复动作：若这条曾被「彻底删除」，把 id 从白名单里摘掉，
                        // 否则它活着、名字却还躺在"永不复活"名单上，下次同 id 就再也插不进来。
                        NotificationCleanupService.Revive(old.Id);
                        old.Deleted = false;
                        old.DeletedAt = null;
                        list.Add(old);
                    }
                    else
                    {
                        back.Deleted = false;
                        back.DeletedAt = null;
                        back.Title = old.Title;
                        back.Content = old.Content;
                        back.Pinned = old.Pinned;
                        back.DueAt = old.DueAt;
                    }

                    Store.SaveNotifications(list);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError);

                    restoredId = old.Id;
                    restoredFields = FieldsOf(old);
                    break;
                }

                case BoardSyncConsts.EntityDuty:
                {
                    var old = JsonSerializer.Deserialize<DutyItem>(rec.ArchivedSnapshot, Opt);
                    if (old == null) return (false, "存档原文无法解析，未改动。");
                    var board = Store.LoadDuty();
                    board.Items ??= new List<DutyItem>();

                    // 撤掉这次替换出来的那条（软删除：物理删掉会让晚到的旧指令把它「复活」）
                    var made = board.Items.FirstOrDefault(x => x.Id == appliedId && !x.Deleted);
                    if (made != null && appliedId != old.Id) made.Deleted = true;

                    var back = board.Items.FirstOrDefault(x => x.Id == old.Id);
                    if (back == null)
                    {
                        old.Deleted = false;
                        board.Items.Add(old);
                    }
                    else
                    {
                        back.Deleted = false;
                        back.Day = old.Day;
                        back.Duty = old.Duty;
                        back.Names = old.Names;
                    }
                    Store.SaveDuty(board);
                    if (Store.LastWriteError != null) return (false, Store.LastWriteError);

                    restoredId = old.Id;
                    var now = (Store.LoadDuty().Items ?? new List<DutyItem>())
                              .FirstOrDefault(x => x.Id == restoredId);
                    restoredFields = now != null ? FieldsOf(now) : FieldsOf(old);
                    break;
                }

                default:
                    return (false, "不认识的内容类型：" + o.Entity);
            }
        }
        catch (Exception ex)
        {
            LastError = "还原失败：" + ex.Message;
            return (false, LastError);
        }

        string note = o.IsWeeklyDuty
            // 逐格覆盖与整表替换共用同一条还原通道，但说法要分开：一格一格写的，不能说成「整表换成这周」
            ? (o.DutyCellPatch
                ? "已撤回这次整周写入，教室机值日表已整表还原（" + BoardSyncConsts.Brief(restoredFields) + "）。"
                : "已撤回这次整周替换，教室机值日表已整表还原（" + BoardSyncConsts.Brief(restoredFields) + "）。")
            : "已撤回这次" +
              (rec.Decision == BoardSyncConsts.DecDelete ? "删除" : "替换") +
              "，原文已还原到教室机（「" + BoardSyncConsts.Brief(restoredFields) + "」）。";

        var rp = new BoardReceipt
        {
            ReceiptId = BoardSyncIds.New("rc"),
            MsgId = msgId,
            ActorId = st.ActorId,
            ClassFolder = o.ClassFolder,
            State = BoardSyncConsts.RcRestored,
            Decision = "restore",
            // 与 apply 回执的 decisionId 必须不同，否则回执文件名撞车
            DecisionId = BoardSyncIds.Hash(msgId + "|restore")[..10],
            AppliedItemId = restoredId,
            AppliedItemIds = new List<string>(rec.AppliedItemIds),
            AppliedFields = restoredFields,
            // 整周存档与单条存档都要原样带回：CopyReceiptDetail 会用这份回执覆盖台账明细，
            // 留空等于把「还能不能再还原」的凭证擦掉。
            ArchivedSnapshot = rec.ArchivedSnapshot,
            ArchivedBoard = rec.ArchivedBoard,
            ArchivedFields = rec.ArchivedFields,
            ArchivedStyles = rec.ArchivedStyles,
            TargetText = rec.TargetText,
            DecisionBy = UserSession.Current?.Username ?? "电教管理员",
            Note = note,
            CreatedAt = DateTime.Now
        };
        pending = rp;   // ★ 锁内不写共享盘（r154）

        rec.Status = BoardSyncConsts.StRevoked;
        rec.Note = note;
        rec.AppliedItemId = restoredId;
        rec.ReceiptIds.Add(rp.ReceiptId);
        rec.UpdatedAt = DateTime.Now;
        CopyReceiptDetail(rec, rp);
        SaveState(st);

        return (true, note + "教师机会在下一轮检查时看到「已撤回」回执。");
    }

    // ---------------- 字段快照 / 签名 / 版本 ----------------

    static string Get(IDictionary<string, string> f, string k)
        => f.TryGetValue(k, out var v) ? v ?? "" : "";

    public static Dictionary<string, string> FieldsOf(HomeworkItem x) => new()
    {
        ["subject"] = x.Subject ?? "", ["content"] = x.Content ?? ""
    };

    public static Dictionary<string, string> FieldsOf(MissingHomeworkItem x) => new()
    {
        ["subject"] = x.Subject ?? "", ["students"] = x.Students ?? ""
    };

    /// <summary>作业条目的字段级样式：科目名与正文各自一套（不再是「内容一套」）。</summary>
    public static Dictionary<string, BoardTextStyle> StylesOf(HomeworkItem x) => new()
    {
        ["subject"] = BoardTextStyle.From(x.SubjectStyle),
        ["content"] = BoardTextStyle.From(x.ContentStyle)
    };

    /// <summary>缺交条目的字段级样式：科目名与缺交名单各自一套。</summary>
    public static Dictionary<string, BoardTextStyle> StylesOf(MissingHomeworkItem x) => new()
    {
        ["subject"] = BoardTextStyle.From(x.SubjectStyle),
        ["students"] = BoardTextStyle.From(x.ContentStyle)
    };

    public static Dictionary<string, string> FieldsOf(Notification x) => new()
    {
        ["title"] = x.Title ?? "", ["content"] = x.Content ?? "",
        ["pinned"] = x.Pinned ? "true" : "false",
        ["due"] = x.DueAt is DateTime d ? d.ToString("yyyy-MM-dd HH:mm") : ""
    };

    /// <summary>值日条目的字段：星期 / 值日内容 / 值日生。</summary>
    public static Dictionary<string, string> FieldsOf(DutyItem x) => new()
    {
        ["day"] = x.Day ?? "", ["duty"] = x.Duty ?? "", ["names"] = x.Names ?? ""
    };

    /// <summary>
    /// 值日<b>没有</b>字段级样式：字体 / 颜色 / 字号是整张值日便签一套
    /// （<c>DutyBoard.DayStyle</c> / <c>DutyStyle</c> / <c>ContentStyle</c>），
    /// 不跟着单条走 —— 同一张表里一行红一行黑并不好看，而且远端逐条覆盖会让整表慢慢花掉。
    /// <para>所以值日的签名只含文字：改了格式不算「教室机本地变过」，也不会被远端改格式。</para>
    /// </summary>
    public static Dictionary<string, BoardTextStyle> StylesOf(DutyItem x) => new();

    public static string SignatureOf(string entity, string itemId, object? item) => item switch
    {
        HomeworkItem h => BoardSyncIds.Signature(entity, itemId, FieldsOf(h), StylesOf(h)),
        MissingHomeworkItem m => BoardSyncIds.Signature(entity, itemId, FieldsOf(m), StylesOf(m)),
        DutyItem d => BoardSyncIds.Signature(entity, itemId, FieldsOf(d)),
        Notification n => BoardSyncIds.Signature(entity, itemId, FieldsOf(n)),
        _ => ""
    };

    /// <summary>
    /// 「替换」时把被覆盖条目的字体样式原样带过来。
    /// <para>★ 教室机本地调过的字号 / 颜色属于本地数据，教师机无权覆盖 —— 这是消息链的铁律。
    /// 发布窗删掉格式条后 Styles 恒为空，若不继承，替换一次就会把人家调好的格式悄悄压回默认。</para>
    /// <para>★ 用值拷贝而不是直接赋同一个 TextStyle 引用：旧条目已软删并全文存档，
    /// 共享引用会让后续编辑顺着引用改到存档对象上。</para>
    /// </summary>
    static TextStyle CopyStyle(TextStyle? s) => s == null
        ? new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }
        : new TextStyle { Bold = s.Bold, Color = s.Color ?? "", SizeLevel = s.SizeLevel };

    static void InheritHomeworkStyle(HomeworkItem target, HomeworkItem source)
    {
        target.SubjectStyle = CopyStyle(source.SubjectStyle);
        target.ContentStyle = CopyStyle(source.ContentStyle);
        target.Bold = source.Bold;
        target.Color = source.Color;
        target.SizeLevel = source.SizeLevel;
    }

    static void InheritMissingStyle(MissingHomeworkItem target, MissingHomeworkItem source)
    {
        target.SubjectStyle = CopyStyle(source.SubjectStyle);
        target.ContentStyle = CopyStyle(source.ContentStyle);
        target.Bold = source.Bold;
        target.Color = source.Color;
        target.SizeLevel = source.SizeLevel;
    }

    /// <summary>新建便签的默认字体：特大 + 加粗（教室后排要看得清，与作业公示一致）。</summary>
    static TextStyle NewBigStyle() => new() { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel };

    /// <summary>
    /// 通知 / 值日便签「原有内容沿用原格式，原来为空则默认特大加粗」。
    /// <para>★ 样式只写本机对象，绝不塞进 <c>BoardChangeOrder.Styles</c>：通知样式按 r71 约定只在本机生效。</para>
    /// </summary>
    public static void EnsureNoticeBigStyle(Notification n, Notification? source)
    {
        n.TitleStyle = source?.TitleStyle != null ? CopyStyle(source.TitleStyle) : NewBigStyle();
        n.ContentStyle = source?.ContentStyle != null ? CopyStyle(source.ContentStyle) : NewBigStyle();
    }

    /// <summary>值日便签原来一条都没有 → 整板样式设特大加粗；已有内容 → 原样保留（老师可能自己调过）。</summary>
    public static void EnsureDutyBigStyle(DutyBoard board, bool hadContent)
    {
        if (hadContent) return;
        board.TitleStyle = NewBigStyle();
        board.ContentStyle = NewBigStyle();
        board.DayStyle = NewBigStyle();
        board.DutyStyle = NewBigStyle();
    }

    /// <summary>
    /// 把变更单的字段 / 样式落到条目上。
    /// <para>★ 有结构化样式就整块替换；没有（老变更单 / 通知）才退回平铺的 bold / color / sizeLevel。
    /// 两边都没有时保持条目现有样式 —— 绝不把教室机调好的格式悄悄压回默认。</para>
    /// </summary>
    static void FillHomework(HomeworkItem it, Dictionary<string, string> f,
                             Dictionary<string, BoardTextStyle>? styles = null)
    {
        it.Subject = Get(f, "subject");
        it.Content = Get(f, "content");

        if (styles != null && styles.TryGetValue("subject", out var ss) && ss != null)
            it.SubjectStyle = ss.ToTextStyle();
        if (styles != null && styles.TryGetValue("content", out var cs) && cs != null)
            it.ContentStyle = cs.ToTextStyle();
        else if (styles == null || styles.Count == 0)
        {
            // 老变更单：只有内容一套平铺格式
            string legacy = Get(f, "color");
            if (legacy.Length > 0) it.Color = legacy;   // 空值不许抹掉继承来的老格式
            if (bool.TryParse(Get(f, "bold"), out var b)) it.Bold = b;
            if (int.TryParse(Get(f, "sizeLevel"), out var n)) it.SizeLevel = n;
        }
    }

    static void FillMissing(MissingHomeworkItem it, Dictionary<string, string> f,
                            Dictionary<string, BoardTextStyle>? styles = null)
    {
        it.Subject = Get(f, "subject");
        it.Students = Get(f, "students");

        if (styles != null && styles.TryGetValue("subject", out var ss) && ss != null)
            it.SubjectStyle = ss.ToTextStyle();
        if (styles != null && styles.TryGetValue("students", out var cs) && cs != null)
            it.ContentStyle = cs.ToTextStyle();
        else if (styles == null || styles.Count == 0)
        {
            string legacy = Get(f, "color");
            if (legacy.Length > 0) it.Color = legacy;   // 空值不许抹掉继承来的老格式
            if (bool.TryParse(Get(f, "bold"), out var b)) it.Bold = b;
            if (int.TryParse(Get(f, "sizeLevel"), out var n)) it.SizeLevel = n;
        }
    }

    /// <summary>
    /// 把变更单的字段落到值日条目上（值日没有字段级样式，格式由便签统一设置）。
    /// <para>★ 星期只接受 <see cref="DutyItem.DayNames"/> 里的值（「每天 / 周一…周日」）：
    /// 手写一个「星期一」会让这一条在便签里排到最后（DayOrder 认不出来），
    /// 表面上是「发出去了但教室机看不到」。</para>
    /// </summary>
    /// <summary>
    /// 星期归一：只认 <see cref="DutyItem.DayNames"/>，其余（含空、手写的「星期一」）一律按周一。
    /// 与 <c>FillDuty</c> 同一口径 —— 手写「星期一」会让这一条在便签里排到最后。
    /// </summary>
    static string NormalizeDutyDay(string? d)
    {
        string s = (d ?? "").Trim();
        return Array.IndexOf(DutyItem.DayNames, s) >= 0 ? s : "周一";
    }

    static void FillDuty(DutyItem it, Dictionary<string, string> f)
    {
        string day = Get(f, "day").Trim();
        if (Array.IndexOf(DutyItem.DayNames, day) >= 0) it.Day = day;
        else if (day.Length == 0) it.Day = "周一";
        it.Duty = Get(f, "duty");
        it.Names = Get(f, "names");
    }

    static string DataVersion(object? board)
        => BoardSyncIds.Hash(JsonSerializer.Serialize(board ?? new object(), Opt))[..16];

    // ---------------- 教室机内容快照（教师机选目标条目的依据） ----------------

    /// <summary>上次发布出去的内容指纹：内容没变就不重复写文件，避免每轮轮询刷共享盘。</summary>
    static string? _lastSnapshotVersion;

    /// <summary>快照写盘互斥：轮询尾、内容变化防抖、用户点保存可能同时触发，不许叠着写同一个文件。</summary>
    static readonly object _snapGate = new();

    /// <summary>本机是否作为教室机发布快照：显式设置，或用电教管理员身份登录。</summary>
    public static bool IsClassroomMachine
        => Store.LoadSettings().BoardSyncIsClassroom || UserSession.IsStudent;

    /// <summary>
    /// 教室机的本机锁定班级。订阅、快照、变更单校验都认这个值，绝不再读顶栏下拉 / `SelectedClass` / 账号班级。
    /// <para>诊断可以传显式 classKey；正常运行这里为空就表示"还没认班"，宁可不订阅也不猜。</para>
    /// </summary>
    public static string LockedClassKey(ScheduleCore.Models.AppSettings? s = null)
        => ((s ?? Store.LoadSettings()).BoardSyncClassKey ?? "").Trim();

    /// <summary>
    /// 「按哪个对象取课表」的唯一出口 —— 提醒、上下课、上课判定和显示口径必须一致。
    /// <para>教师视图：取 SelectedTeacher（教师机行为原样）；教室机：取本机锁定班级
    /// <see cref="LockedClassKey"/>，绝不读顶栏下拉 / SelectedClass / 账号班级；
    /// 普通班级视图：才取 SelectedClass。</para>
    /// <para>★ 教室机还没认班（锁定值为空）就返回空名字，调用方应当「不提醒」而不是猜一个班 ——
    /// 拿别的班课表来提醒，正是八22班却弹九15班化学那种串班提示的根因。</para>
    /// <para>★ 身份判定用 <c>s.BoardSyncIsClassroom || UserSession.IsStudent</c>（与
    /// <see cref="IsClassroomMachine"/> 同口径），不是「当前账号是不是老师」。</para>
    /// </summary>
    public static (bool Teacher, string Name) CurrentReminderTarget(
        ScheduleCore.Models.AppSettings? s = null)
    {
        s ??= Store.LoadSettings();
        if (string.Equals(s.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase))
            return (true, (s.SelectedTeacher ?? "").Trim());
        if (s.BoardSyncIsClassroom || UserSession.IsStudent)
            return (false, LockedClassKey(s));
        return (false, (s.SelectedClass ?? "").Trim());
    }

    /// <summary>
    /// 变更单是否属于这台教室机。教师机不做这道校验（它按任教班订阅多班）。
    /// </summary>
    public static bool OrderMatchesThisMachine(string? classKey)
    {
        if (!IsClassroomMachine) return true;
        string locked = LockedClassKey();
        if (locked.Length == 0) return false;
        return string.Equals((classKey ?? "").Trim(), locked, StringComparison.Ordinal);
    }

    /// <summary>
    /// 教室机本机的「电教管理员通道」：账号本身没有班级（local / Student）时，
    /// 仍允许改这台机器锁定的本班内容。教师账号切到别的班不能靠这条通道越权。
    /// </summary>
    static bool IsLocalClassroomOperator()
    {
        var u = UserSession.Current;
        if (u == null) return false;                 // 游客不写盘
        if (UserSession.IsAdmin) return true;
        return UserSession.IsStudent ||
               string.Equals(u.Username, Store.LocalUserName, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsLockedOwnClass(string? className)
        => !string.IsNullOrWhiteSpace(className)
           && OrderMatchesThisMachine(className);

    /// <summary>
    /// 本机板报（作业 / 缺交）编辑权限：账号权限优先，教室机电教管理员对锁定班级开白名单。
    /// <para>★ r280：白名单必须过「作业/缺交」能力闸 —— 管理员关掉该角色权限后，白名单不能继续放行。</para>
    /// </summary>
    public static bool CanEditLocalBoard(string? className)
        => UserSession.CanEditBoardFor(className)
           || (IsClassroomMachine && IsLockedOwnClass(className)
               && UserSession.HasEditBoardCapability && IsLocalClassroomOperator());

    /// <summary>
    /// 本机周课表编辑权限：账号权限优先，教室机电教管理员对锁定班级开白名单。
    /// <para>★ r280：白名单必须过「改课表」能力闸 —— 管理员把电教管理员的该权限关掉后，
    /// 周课表必须与悬浮课表一样拒绝（此前白名单绕过了能力开关，周课表仍能调代课）。</para>
    /// </summary>
    public static bool CanEditLocalClass(string? className)
        => UserSession.CanEditClass(className)
           || (IsClassroomMachine && IsLockedOwnClass(className)
               && UserSession.HasEditScheduleCapability && IsLocalClassroomOperator());

    /// <summary>白名单不生效时的统一提示（沿用 UserSession 的权限文案，避免两套口径）。</summary>
    public static string DenyEditLocalClass(string? className)
        => UserSession.DenyEditClass(className);

    /// <summary>
    /// 把本机四类内容（作业 / 缺交 / 值日 / 本班通知）收成一份快照。
    /// 只读，不写盘；actorId 由调用方给，避免只读场景触发 EnsureActorId 的落盘副作用。
    /// </summary>
    public static BoardSnapshot BuildLocalSnapshot(string classKey, string? actorId = null)
    {
        var snap = new BoardSnapshot
        {
            ClassKey = classKey,
            ClassFolder = BoardSyncIds.ClassFolder(classKey),
            ActorId = actorId ?? Store.LoadSettings().BoardSyncActorId ?? "unknown",
            DeviceName = Environment.MachineName,
            IsClassroom = true,
            CreatedAt = DateTime.Now
        };

        foreach (var x in Store.LoadHomework()?.LiveItems ?? Enumerable.Empty<HomeworkItem>())
        {
            var f = FieldsOf(x);
            var stl = StylesOf(x);
            snap.Items.Add(new BoardSnapshotItem
            {
                Entity = BoardSyncConsts.EntityHomework, Id = x.Id, Fields = f, Styles = stl,
                Signature = BoardSyncIds.Signature(BoardSyncConsts.EntityHomework, x.Id, f, stl)
            });
        }
        foreach (var x in Store.LoadMissingBoard()?.LiveItems ?? Enumerable.Empty<MissingHomeworkItem>())
        {
            var f = FieldsOf(x);
            var stl = StylesOf(x);
            snap.Items.Add(new BoardSnapshotItem
            {
                Entity = BoardSyncConsts.EntityMissing, Id = x.Id, Fields = f, Styles = stl,
                Signature = BoardSyncIds.Signature(BoardSyncConsts.EntityMissing, x.Id, f, stl)
            });
        }
        foreach (var x in Store.LoadDuty().LiveItems)
        {
            var f = FieldsOf(x);
            var stl = StylesOf(x);
            snap.Items.Add(new BoardSnapshotItem
            {
                Entity = BoardSyncConsts.EntityDuty, Id = x.Id, Fields = f, Styles = stl,
                Signature = BoardSyncIds.Signature(BoardSyncConsts.EntityDuty, x.Id, f, stl)
            });
        }
        foreach (var x in Store.LoadNotifications().Where(n => n.Scope != "school"))
        {
            var f = FieldsOf(x);
            snap.Items.Add(new BoardSnapshotItem
            {
                Entity = BoardSyncConsts.EntityNotice, Id = x.Id, Fields = f,
                Signature = BoardSyncIds.Signature(BoardSyncConsts.EntityNotice, x.Id, f)
            });
        }
        snap.ContentVersion = BoardSyncIds.Hash(JsonSerializer.Serialize(snap.Items, Opt))[..16];
        return snap;
    }

    /// <summary>教室机把「本机现在有什么」发布到共享目录，教师机据此选目标条目。</summary>
    public static (bool Ok, string Message) PublishSnapshot(bool force = false, string? classKey = null)
    {
        // 同一时刻只发一份：另一路正在写就先跳过（下一轮/下次变化还会再来），绝不排队等共享盘
        if (!Monitor.TryEnter(_snapGate)) return (true, "上一份快照还在发布，本次跳过。");
        try { return PublishSnapshotCore(force, classKey); }
        finally { Monitor.Exit(_snapGate); }
    }

    static (bool Ok, string Message) PublishSnapshotCore(bool force, string? classKey)
    {
        if (!Store.EnablePersistence) return (false, "游客模式不发布内容快照。");
        var t = GetTransport();
        if (t == null || !IsEnabled) return (false, "未启用同步或没配数据源，跳过快照发布。");

        var settings = Store.LoadSettings();
        string ck = classKey != null ? classKey.Trim()
                  : IsClassroomMachine ? LockedClassKey(settings)
                  : (settings.SelectedClass ?? "").Trim();
        if (ck.Length == 0) return (false, "这台机器还没有锁定班级，跳过快照发布（请运行写配置.ps1）。");

        BoardSnapshot snap;
        try { snap = BuildLocalSnapshot(ck, EnsureActorId()); }
        catch (Exception ex)
        {
            LastError = "读取本机内容失败：" + ex.Message;
            return (false, LastError);
        }

        if (!force && _lastSnapshotVersion == snap.ContentVersion)
            return (true, "内容未变化，沿用已有快照。");

        try
        {
            bool ok = t.WriteOwn(snap.ClassFolder, BoardSyncConsts.Snapshots, snap.FileName,
                                 JsonSerializer.Serialize(snap, Opt));
            if (!ok)
            {
                LastError = "快照写入失败（目标文件被占用）。";
                return (false, LastError);
            }
        }
        catch (Exception ex)
        {
            LastError = "快照写入失败：" + ex.Message;
            return (false, LastError);
        }
        _lastSnapshotVersion = snap.ContentVersion;
        LastError = null;
        return (true, $"已发布 {snap.Items.Count} 条内容快照。");
    }

    /// <summary>
    /// 教师机读取最新一份教室机快照。没有快照时必须明确告诉用户，
    /// 绝不能悄悄退化成「目标条目为空」（那样「替换」会变成「新增」）。
    /// </summary>
    public static (BoardSnapshot? Snapshot, string Message) LoadRemoteSnapshot(string classKey)
    {
        var t = GetTransport();
        if (t == null) return (null, "没配摆渡目录，读不到教室机内容。");
        if (string.IsNullOrWhiteSpace(classKey)) return (null, "请先填目标班级。");

        string cf = BoardSyncIds.ClassFolder(classKey.Trim());
        string myId = Store.LoadSettings().BoardSyncActorId ?? "";
        var problems = new List<string>();
        BoardSnapshot? best = null;

        foreach (var name in SafeList(t, cf, BoardSyncConsts.Snapshots, problems))
        {
            if (!name.StartsWith("s-", StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal)) continue;
            string? text = SafeRead(t, cf, BoardSyncConsts.Snapshots, name, problems);
            if (text == null) continue;
            try
            {
                var snap = JsonSerializer.Deserialize<BoardSnapshot>(text, Opt)
                           ?? throw new JsonException("快照内容为空");
                if (snap.Rev != BoardSyncConsts.Rev)
                    throw new InvalidDataException("不认识的 Rev=" + snap.Rev);
                if (!snap.IsClassroom) continue;
                if (myId.Length > 0 && snap.ActorId == myId) continue;
                if (best == null || snap.CreatedAt > best.CreatedAt) best = snap;
            }
            catch (Exception ex)
            {
                // FTP 覆盖写可能在正好读取时给半截 JSON：大声报出来，绝不静默当空表
                problems.Add("坏快照 " + name + "：" + ex.Message);
            }
        }
        if (problems.Count > 0) LastError = string.Join("；", problems);
        if (best == null)
            return (null, "还没收到教室机的内容快照：请先在教室机启用同步并点一次「↻ 立即检查」" +
                          "（或等一次轮询）。这期间只能新增；若要点「替换」，教室机会让你现场指定目标条目。");

        double age = (DateTime.Now - best.CreatedAt).TotalMinutes;
        string msg = $"教室机 {best.DeviceName} · {best.CreatedAt:MM-dd HH:mm} · {best.Items.Count} 条" +
                     (age > 10 ? $"（距今约 {age:0} 分钟，可能不是最新）" : "（刚刚同步）");
        return (best, msg);
    }

    /// <summary>教室机裁决时给管理员挑目标用：列本机当前已有的同类条目。</summary>
    public static List<BoardSnapshotItem> LocalItemsForTarget(string entity, string classKey)
        => BuildLocalSnapshot(classKey).For(entity).ToList();

    /// <summary>界面判断「变更单自带的目标 Id 在教室里是否真的存在」。</summary>
    public static bool LocalHasItem(string entity, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        try
        {
            return entity switch
            {
                // 墓碑也算「存在」，让 case 里的 TOMBSTONE_GUARD 给出准确拒绝原因
                BoardSyncConsts.EntityHomework =>
                    Store.LoadHomework()?.Items.Any(x => x.Id == id) ?? false,
                BoardSyncConsts.EntityMissing =>
                    Store.LoadMissingBoard()?.Items.Any(x => x.Id == id) ?? false,
                BoardSyncConsts.EntityNotice =>
                    Store.LoadNotifications().Any(x => x.Id == id),
                BoardSyncConsts.EntityDuty =>
                    Store.LoadDuty().Items.Any(x => x.Id == id),
                _ => false
            };
        }
        catch { return false; }
    }

    // ---------------- 界面取数 ----------------

    public static List<BoardMessageRecord> Outbox(BoardSyncState? st = null)
        => (st ?? LoadState()).Records
           .Where(r => r.Direction == BoardSyncConsts.DirOut)
           .OrderByDescending(r => r.Order.CreatedAt).ToList();

    public static List<BoardMessageRecord> Inbox(BoardSyncState? st = null)
        => (st ?? LoadState()).Records
           .Where(r => r.Direction == BoardSyncConsts.DirIn && !r.Order.IsRevoke)
           .OrderByDescending(r => r.Order.CreatedAt).ToList();

    /// <summary>
    /// 本机订阅的班级。
    /// <para>★ 教室机只认本机锁定字段 <see cref="AppSettings.BoardSyncClassKey"/>：不看下拉
    /// <c>SelectedClass</c>、不看额外班级、不看账号班级。这样换账号 / 误改显示都不会把别班单子拉进来。</para>
    /// <para>教师机仍是「本机选中班 + 任教班列表」，上限 12 个班，逻辑不变。</para>
    /// </summary>
    public static string[] SubscribedClasses()
    {
        var s = Store.LoadSettings();
        if (IsClassroomMachine)
        {
            string locked = LockedClassKey(s);
            return locked.Length == 0 ? Array.Empty<string>() : new[] { locked };
        }

        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(s.SelectedClass)) list.Add(s.SelectedClass.Trim());
        string extra = s.BoardSyncExtraClasses ?? "";
        foreach (var p in extra.Split(new[] { ',', '，', '、', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (!string.IsNullOrWhiteSpace(p)) list.Add(p.Trim());

        foreach (var c in UserSession.SessionClassNames)
        {
            string v = (c ?? "").Trim();
            if (v.Length > 0 && !list.Contains(v, StringComparer.Ordinal)) list.Add(v);
            if (list.Count >= 12) break;
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    // ---------------- 台账保留期 / 清除 ----------------

    /// <summary>一条台账记录的「关键时刻」：取最后更新时间与发出时间里较晚的那个。</summary>
    static DateTime Stamp(BoardMessageRecord r)
        => r.UpdatedAt > r.Order.CreatedAt ? r.UpdatedAt : r.Order.CreatedAt;

    /// <summary>
    /// 按保留天数过滤台账列表（0 = 不过滤，全部显示）。
    /// <para>★ 未处理的收件箱永远显示：7 天前收到但还没裁决的变更单如果被「有效期」藏起来，
    /// 电教管理员就再也找不到它了 —— 那等于静默丢消息。</para>
    /// </summary>
    public static List<BoardMessageRecord> FilterByKeepDays(IEnumerable<BoardMessageRecord> src, int days)
    {
        var list = (src ?? Enumerable.Empty<BoardMessageRecord>()).ToList();
        if (days <= 0) return list;
        var cutoff = DateTime.Now.AddDays(-days);
        return list.Where(r => Stamp(r) >= cutoff
                            || (r.Direction == BoardSyncConsts.DirIn && !r.IsTerminal)).ToList();
    }

    /// <summary>本机台账里「已终结 / 未处理」各有多少条（清除对话框用）。</summary>
    public static (int Total, int Terminal, int Pending) LedgerCounts(BoardSyncState? st = null)
    {
        var recs = (st ?? LoadState()).Records;
        int terminal = recs.Count(r => r.IsTerminal);
        return (recs.Count, terminal, recs.Count - terminal);
    }

    /// <summary>
    /// 右下角提示卡要显示的「还压在教室里等人裁决」的条数。
    /// <para>★ 直接复用 r147 / r215 定下的待办口径（收件待裁决 + 冲突，撤回单不算），
    /// 不另起一套判断 —— 否则提示卡的数字和托盘角标、工作台「需要你处理」会对不上。</para>
    /// <para>★ 为什么每次现算而不是让提示卡自己减 1：裁决可能来自全屏裁决窗、消息台账、
    /// 甚至下一轮轮询，递减入口根本收不全；累计值迟早对不上真实台账。现算永远对。</para>
    /// </summary>
    public static int PendingDecisionCount(BoardSyncState? st = null)
        => PendingTodoService.Compute(st, classroomSide: true).Todo;

    /// <summary>
    /// 待裁决的收件清单，<b>最早的排在前面</b> —— 右下角提示卡一次只显示一条，先处理压得最久的。
    /// <para>★ 口径与 <see cref="PendingDecisionCount"/> 完全同源（都走
    /// <see cref="PendingTodoService.IsTodo"/>）：撤回单不算、冲突要算、已裁决的不算。
    /// 两处若各写一套，卡片上的「还有 N 条」和实际能点到的条数立刻对不上。</para>
    /// <para>★ 游客模式（不写盘）返回空：那种状态下裁决根本落不了地，给个能点的按钮等于挖坑。</para>
    /// </summary>
    public static List<BoardMessageRecord> PendingDecisionRecords(BoardSyncState? st = null)
    {
        if (!Store.EnablePersistence) return new List<BoardMessageRecord>();
        List<BoardMessageRecord> recs;
        try { recs = (st ?? LoadState()).Records; }
        catch { return new List<BoardMessageRecord>(); }   // 台账坏了就当没有，绝不让提示卡崩掉

        return recs
            .Where(r => r?.Order != null && PendingTodoService.IsTodo(r, classroomSide: true))
            .OrderBy(r => r.Order.CreatedAt)
            .ThenBy(r => r.MsgId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 按「当前筛选出来的这些记录」清除（r169，台账里「清除筛选结果」用）。
    /// <para>权限与 <see cref="ClearLedger"/> 一致：电教管理员只能看，不能清。</para>
    /// <para>★ 未处理的收件一律跳过：那是教室机还没裁决的变更单，清掉之后教师机仍显示「已发出」，
    /// 而本机不再提醒 —— 等于静默丢消息。跳过的条数会在返回文案里说明。</para>
    /// <para>★ 清前同样备份 <c>board_sync.json.bak</c>，备份失败就不清。</para>
    /// </summary>
    public static (bool Ok, string Message) ClearLedgerRecords(IEnumerable<string>? msgIds)
    {
        if (UserSession.IsStudent)
            return (false, "电教管理员只能查看台账，不能清除（请用班主任 / 科任 / 管理员账号）。");
        if (!Store.EnablePersistence)
            return (false, "游客模式不写盘，台账没有清除。请先登录。");

        var ids = new HashSet<string>(
            (msgIds ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)),
            StringComparer.Ordinal);
        if (ids.Count == 0) return (true, "当前筛选下没有可清除的记录。");

        lock (_stateGate)
        {
            BoardSyncState st;
            try { st = LoadState(); }
            catch (Exception ex) { return (false, "台账读取失败：" + ex.Message); }

            int hit = st.Records.Count(r => ids.Contains(r.MsgId));
            // 未处理 + 收件 = 教室机还没裁决的变更单，绝不清
            int n = st.Records.RemoveAll(r => ids.Contains(r.MsgId)
                                           && !(r.Direction == BoardSyncConsts.DirIn && !r.IsTerminal));
            int kept = hit - n;
            if (n == 0)
                return (true, kept > 0
                    ? $"没有清除任何记录：选中的 {kept} 条都是未处理的变更单（要先裁决，不能清）。"
                    : "台账里已经找不到这些记录（可能刚被别的窗口清掉了）。");

            try
            {
                if (File.Exists(StatePath)) File.Copy(StatePath, StatePath + ".bak", true);
            }
            catch (Exception ex)
            {
                return (false, "备份台账失败，已放弃清除：" + ex.Message);
            }

            if (!SaveState(st))
                return (false, "清除后台账写盘失败：" + (Store.LastWriteError ?? "未知原因"));

            return (true, $"已清除 {n} 条记录"
                + (kept > 0 ? $"（另有 {kept} 条未处理的变更单保留，需先在收件箱裁决）" : "")
                + $"（清前已备份为 board_sync.json.bak），剩余 {st.Records.Count} 条。");
        }
    }

    /// <summary>
    /// 人工清除台账（唯一会真的删记录的地方，绝不自动执行）。
    /// <para>权限：班主任 / 科任 / 管理员可清；电教管理员（教室机开机身份）只能看 ——
    /// 他误清会把待处理的消息一起清掉，而教师机那边的发送箱还留着，两边就对不上了。</para>
    /// <para>★ 清前先备份成 <c>board_sync.json.bak</c>：撤回替换靠的是记录里的存档，
    /// 清掉就真的找不回来了。</para>
    /// </summary>
    public static (bool Ok, string Message) ClearLedger(bool all)
    {
        if (UserSession.IsStudent)
            return (false, "电教管理员只能查看台账，不能清除（请用班主任 / 科任 / 管理员账号）。");
        if (!Store.EnablePersistence)
            return (false, "游客模式不写盘，台账没有清除。请先登录。");

        lock (_stateGate)
        {
            BoardSyncState st;
            try { st = LoadState(); }
            catch (Exception ex) { return (false, "台账读取失败：" + ex.Message); }

            // ★「全部清空」必须真的把记录从集合里移除。原来这里只写了 `n = before`（拿总数当
            //   已清条数），却漏掉 Clear()，结果 SaveState 把原封不动的列表写回磁盘 —— 界面提示
            //   「已清除 N 条」，刷新后列表一条没少。两个分支都要在计数之后真正改 st.Records。
            int n;
            if (all)
            {
                n = st.Records.Count;
                st.Records.Clear();
            }
            else
            {
                n = st.Records.RemoveAll(r => r.IsTerminal);
            }
            if (n == 0) return (true, "没有可清除的记录：未处理的变更单不会被清除。");

            try
            {
                if (File.Exists(StatePath)) File.Copy(StatePath, StatePath + ".bak", true);
            }
            catch (Exception ex)
            {
                // 备份失败就不清：没有退路的删除比留着旧记录危险得多
                return (false, "备份台账失败，已放弃清除：" + ex.Message);
            }

            if (!SaveState(st))
                return (false, "清除后台账写盘失败：" + (Store.LastWriteError ?? "未知原因"));

            return (true, $"已清除 {n} 条记录（清前已备份为 board_sync.json.bak），剩余 {st.Records.Count} 条。");
        }
    }
}
