using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace ClassBulletinApp;

/// <summary>播报来源（会话里带着，方便界面显示「谁在说话」与诊断断言）。</summary>
public static class VoiceSource
{
    /// <summary>班级内容变更单（教室机收到老师下发的内容）。</summary>
    public const string Board = "board";
    /// <summary>上下课 / 放学提醒。</summary>
    public const string Reminder = "reminder";
    /// <summary>课表变化提醒。</summary>
    public const string Schedule = "schedule";
    /// <summary>设置页「试听语音」。</summary>
    public const string Preview = "preview";
    /// <summary>静音提示（不是真的在念，只是让播报条显示「静音中」）。</summary>
    public const string Mute = "mute";
}

/// <summary>一次播报会话的阶段。</summary>
public enum SpeechPhase
{
    /// <summary>正在朗读。</summary>
    Speaking = 0,
    /// <summary>被用户主动打断（播报条短暂显示「已停止」，然后淡出）。</summary>
    Stopped = 1,
    /// <summary>静音中（本来要念、但被静音挡住；播报条短暂提示「静音中」）。</summary>
    Muted = 2,
}

/// <summary>
/// 一次播报会话。SAPI 的异步朗读没有可靠的「念完了」回调，
/// 所以这里用「轮询 <c>SpVoice.Status.RunningState</c> + 按字数估时兜底」两层判断收尾。
/// </summary>
public sealed class SpeechSession
{
    /// <summary>自增 Id：连续播报时界面靠它区分「换了一句」还是「同一条在刷新」。</summary>
    public int Id { get; init; }

    /// <summary>这一句的完整文本（变更单是多条用「；」拼接，ItemCount 记录条数）。</summary>
    public string Text { get; init; } = "";

    /// <summary>来源，见 <see cref="VoiceSource"/>。</summary>
    public string Source { get; init; } = VoiceSource.Reminder;

    /// <summary>这句话里包含几条内容（变更单多条拼成一句时 > 1）。</summary>
    public int ItemCount { get; init; } = 1;

    /// <summary>开始时间（本地时间）。</summary>
    public DateTime StartedAt { get; init; } = DateTime.Now;

    /// <summary>阶段。</summary>
    public SpeechPhase Phase { get; internal set; } = SpeechPhase.Speaking;

    /// <summary>静音到什么时候（仅 <see cref="SpeechPhase.Muted"/> 的提示会话有值）。</summary>
    public DateTime? MuteUntil { get; init; }

    /// <summary>这条会话是不是「已经不在念了」（停止 / 静音提示），界面据此决定显示什么。</summary>
    public bool IsEnded => Phase != SpeechPhase.Speaking;
}

/// <summary>
/// 系统语音播报（Windows SAPI / SpVoice）。直接走 COM，不额外引入 NuGet 包。
/// 播报为异步，不会阻塞界面；任何失败都静默忽略，绝不影响提醒弹窗。
/// <para>★ 播报有明确的「会话」概念：开始念、被停下、静音、自然念完都会广播
/// <see cref="AppEvents.VoiceStateChanged"/>，全局播报条与各弹窗上的小喇叭据此同步状态。</para>
/// </summary>
public static class VoiceSpeaker
{
    // SVSFlagsAsync = 1（异步播报）。抢占不再依赖 SVSFPurgeBeforeSpeak 的引擎行为，
    // 而是在每次 Speak 前显式调用 Stop()（同步 purge），保证「新播报一定打断上一条」。
    private const int SpeakFlags = 1;

    // SVSFPurgeBeforeSpeak = 2：同步清空当前队列并立即停声。
    private const int PurgeFlag = 2;

    // SpVoice.Status.RunningState：SRSEDone = 1，SRSEIsSpeaking = 2。
    private const int RunStateSpeaking = 2;

    /// <summary>补丁轮询间隔：250ms 足够跟手，又不会把 COM 读状态压得太紧。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>刚发出 Speak 之后的宽限期：异步引擎还没真正开始念，别误判成「已念完」。</summary>
    private static readonly TimeSpan StartGrace = TimeSpan.FromMilliseconds(1200);

    /// <summary>「已停止」/「静音中」这类瞬态会话在内部保留多久（界面自己会先淡出）。</summary>
    private static readonly TimeSpan TransientHold = TimeSpan.FromMilliseconds(1500);

    /// <summary>按字数估时的系数：中文约 4.5 字/秒，再乘 1.6 留足余量。</summary>
    private const double CharsPerSecond = 4.5;
    private const double EstimateFactor = 1.6;
    private const double EstimateSlackSeconds = 2.5;

    private static object? _voice;
    private static readonly object Gate = new();

    /// <summary>诊断用：记录 Stop() 被调用次数；不发声，用来断言各入口确实接上了停止。</summary>
    internal static int DiagStopCalls;

    /// <summary>诊断用：记录 Speak() 真正走到 SAPI 前的次数，用来断言抑制期间没有朗读。</summary>
    internal static int DiagSpeakCalls;

    /// <summary>诊断用：静音期间被挡掉的播报次数。</summary>
    internal static int DiagMutedSkips;

    /// <summary>诊断用：建立过多少次播报会话（自然念完 / 被停止都会 +1）。</summary>
    internal static int DiagSessionsStarted;

    /// <summary>诊断用：轮询里「状态读取失败、退化成按字数收尾」的次数。</summary>
    internal static int DiagStatusFallback;

    /// <summary>诊断用：置 true 时 Speak() 只做抢占、不调用 SAPI 发声。</summary>
    internal static bool DiagSuppressSpeak;

    /// <summary>打开消息台账窗口期间 > 0：Speak 只停不念，窗口关掉后自然恢复。</summary>
    private static int _suppressDepth;

    // ── 会话状态 ──────────────────────────────────────────
    private static SpeechSession? _session;
    private static int _nextId;
    private static DateTime _capAt;       // 这一句最晚念到这个时刻（字数估时兜底）
    private static DateTime _clearAt;     // 瞬态会话（已停止 / 静音）什么时候清掉
    private static DateTime _graceUntil;  // 宽限期结束时刻
    private static DateTime? _muteUntil;  // 静音到什么时候；null = 没静音
    private static string? _muteBy;       // 谁按的静音（审计用）
    private static DispatcherTimer? _watch;

    /// <summary>
    /// 进入「只显示不朗读」模式（打开消息台账窗口时）。可嵌套，和 <see cref="ExitSuppression"/> 配对。
    /// 进入瞬间先停掉当前这一句，之后新播报也会被拦住。
    /// </summary>
    public static void EnterSuppression()
    {
        lock (Gate) { _suppressDepth++; }
        Stop();
    }

    /// <summary>退出一次抑制；多次调用不会把计数压成负数。</summary>
    public static void ExitSuppression()
    {
        lock (Gate) { if (_suppressDepth > 0) _suppressDepth--; }
    }

    /// <summary>当前是否处于「只显示不朗读」模式。</summary>
    public static bool IsSuppressed
    {
        get { lock (Gate) return _suppressDepth > 0; }
    }

    /// <summary>当前播报会话（没有会话时为 null）。界面只读，不要在外部改。</summary>
    public static SpeechSession? Current
    {
        get { lock (Gate) return _session; }
    }

    /// <summary>当前是否处于「静音」状态（到时间会自动失效）。</summary>
    public static bool IsMuted
    {
        get
        {
            lock (Gate)
            {
                if (_muteUntil == null) return false;
                if (DateTime.Now < _muteUntil.Value) return true;
                _muteUntil = null;   // 到点了，顺手清掉
                _muteBy = null;
                return false;
            }
        }
    }

    /// <summary>静音截止时间（未静音时为 null）。</summary>
    public static DateTime? MuteUntil
    {
        get { lock (Gate) return IsMuted ? _muteUntil : null; }
    }

    /// <summary>最后一个按下静音的人 / 原因（审计显示用）。</summary>
    public static string? MuteBy
    {
        get { lock (Gate) return IsMuted ? _muteBy : null; }
    }

    /// <summary>按字数估算这句话要念多久（秒）。全项目共用一套系数，别各写一份。</summary>
    public static double EstimateSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int n = text.Count(c => !char.IsWhiteSpace(c));
        return n / CharsPerSecond * EstimateFactor + EstimateSlackSeconds;
    }

    private static object? GetVoice()
    {
        if (_voice != null) return _voice;
        lock (Gate)
        {
            if (_voice != null) return _voice;
            try
            {
                var t = Type.GetTypeFromProgID("SAPI.SpVoice");
                if (t == null) return null;
                _voice = Activator.CreateInstance(t);
            }
            catch { _voice = null; }
            return _voice;
        }
    }

    /// <summary>枚举系统已安装的语音（如「Microsoft Huihui Desktop」）。</summary>
    public static List<string> GetInstalledVoices()
    {
        var list = new List<string>();
        try
        {
            dynamic? sp = GetVoice();
            if (sp == null) return list;
            dynamic tokens = sp.GetVoices(string.Empty, string.Empty);
            int count = (int)tokens.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic tok = tokens.Item(i);
                    string desc = (string)tok.GetDescription();
                    if (!string.IsNullOrWhiteSpace(desc) && !list.Contains(desc)) list.Add(desc);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 异步朗读一段文本。voiceName 为空时自动优先选择中文语音（避免默认英文语音读中文）。
    /// <para><paramref name="source"/> 只影响会话标记与界面提示，传默认值即可。</para>
    /// </summary>
    public static void Speak(string text, string? voiceName, int rate, int volume, string source = VoiceSource.Reminder)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // r164：新播报先确定性抢占上一条（同步 purge），再发新的。
        // 原来靠 flag 2 让 SAPI「顺手清队列」，不同引擎版本行为不一致；现在显式停一次。
        // ★ 这里是「静默抢占」：不广播「已停止」，否则连续播报时播报条会闪一下旧状态。
        StopSilent();

        if (IsSuppressed) return;
        // ★ 静音闸要在「诊断不发声」那一闸之前：诊断要能验「静音真的挡得住」，
        //   而 DiagSuppressSpeak 会把任何一次 Speak 都变成静默 return，验不到这一层。
        if (IsMuted) { DiagMutedSkips++; return; }

        DiagSpeakCalls++;               // 抑制判定在前：诊断静音时也计数，能断言「没被拦住」
        if (DiagSuppressSpeak) return;

        try
        {
            dynamic? sp = GetVoice();
            if (sp == null) return;
            sp.Rate = Math.Clamp(rate, -10, 10);
            sp.Volume = Math.Clamp(volume, 0, 100);

            string target = voiceName ?? "";
            if (string.IsNullOrWhiteSpace(target)) target = PickChineseVoice(sp);

            if (!string.IsNullOrWhiteSpace(target))
            {
                try
                {
                    dynamic tokens = sp.GetVoices(string.Empty, string.Empty);
                    int count = (int)tokens.Count;
                    for (int i = 0; i < count; i++)
                    {
                        dynamic tok = tokens.Item(i);
                        if (string.Equals((string)tok.GetDescription(), target, StringComparison.OrdinalIgnoreCase))
                        {
                            sp.Voice = tok;
                            break;
                        }
                    }
                }
                catch { }
            }

            sp.Speak(text, SpeakFlags);
            StartSession(text, source);
        }
        catch
        {
            // 语音合成不可用（未安装中文语音 / SAPI 被禁用）时静默跳过
        }
    }

    /// <summary>在系统语音里挑一个中文语音（简体优先），没有则返回空串用系统默认。</summary>
    private static string PickChineseVoice(dynamic sp)
    {
        try
        {
            dynamic tokens = sp.GetVoices(string.Empty, string.Empty);
            int count = (int)tokens.Count;
            for (int i = 0; i < count; i++)
            {
                string d = (string)tokens.Item(i).GetDescription() ?? "";
                if (d.IndexOf("Simplified", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    d.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0)
                    return d;
            }
            for (int i = 0; i < count; i++)
            {
                string d = (string)tokens.Item(i).GetDescription() ?? "";
                if (d.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.IndexOf("中文", StringComparison.OrdinalIgnoreCase) >= 0)
                    return d;
            }
        }
        catch { }
        return "";
    }

    /// <summary>
    /// 立即停止当前播报（同步 purge，不等 SAPI 异步队列慢慢执行）。
    /// <para>用户主动打断（播报条 / 小喇叭 / 热键 / 托盘菜单）都走这里：
    /// 会话转成「已停止」，广播一次状态，界面上短暂显示「已停止」再淡出。</para>
    /// </summary>
    public static void Stop()
    {
        DiagStopCalls++;
        Purge();

        bool changed = false;
        lock (Gate)
        {
            if (_session != null && _session.Phase == SpeechPhase.Speaking)
            {
                _session.Phase = SpeechPhase.Stopped;
                _capAt = DateTime.Now;
                _clearAt = DateTime.Now + TransientHold;
                changed = true;
            }
        }
        if (changed) { EnsureWatch(); RaiseState(); }
    }

    /// <summary>只清声、不广播（新播报抢占上一条时用，避免播报条闪一下旧状态）。</summary>
    private static void StopSilent()
    {
        // ★ 仍然计数：诊断的「新播报必须先抢占上一条」断言就是数这个数。
        //   计数代表「真的下去停了一次」，与「要不要广播状态」是两件事。
        DiagStopCalls++;
        Purge();
        lock (Gate)
        {
            if (_session != null && _session.Phase == SpeechPhase.Speaking) _session = null;
        }
    }

    private static void Purge()
    {
        try
        {
            dynamic? sp = GetVoice();
            // 只用 SVSFPurgeBeforeSpeak(2)，不再带 Async(1)：
            // 以前带 1 会把「清空」也排进异步队列，调用返回时声音可能还没停。
            sp?.Speak(string.Empty, PurgeFlag);
        }
        catch { }
    }

    /// <summary>
    /// 静音（长按小喇叭 / Ctrl+Shift+M）：先停当前这一句，再挡住后续播报。
    /// <para>静音期间只是不念，弹窗与通知条照常显示 —— 信息不丢，只是不出声。</para>
    /// </summary>
    /// <param name="duration">静音时长；传 null 表示用默认 30 分钟。</param>
    /// <param name="by">谁静音的（审计文案，如「本机教室机账号」）。</param>
    public static void Mute(TimeSpan? duration, string? by = null)
    {
        DiagStopCalls++;
        Purge();

        var until = DateTime.Now + (duration ?? TimeSpan.FromMinutes(30));
        lock (Gate)
        {
            _muteUntil = until;
            _muteBy = by;
            _session = new SpeechSession
            {
                Id = ++_nextId,
                Text = "",
                Source = VoiceSource.Mute,
                ItemCount = 0,
                StartedAt = DateTime.Now,
                Phase = SpeechPhase.Muted,
                MuteUntil = until,
            };
            _clearAt = DateTime.Now + TransientHold;
            _capAt = DateTime.Now;
        }
        EnsureWatch();
        RaiseState();
    }

    /// <summary>解除静音（手动点「恢复播报」）。</summary>
    public static void Unmute()
    {
        bool had;
        lock (Gate)
        {
            had = _muteUntil != null;
            _muteUntil = null;
            _muteBy = null;
            if (_session != null && _session.Phase == SpeechPhase.Muted) _session = null;
        }
        if (had) RaiseState();
    }

    // ── 会话生命周期 ──────────────────────────────────────

    /// <summary>
    /// 诊断专用：建一条会话但<b>不发声</b>（不调用 SAPI）。
    /// <para>★ 为什么不直接用 <c>DiagSuppressSpeak=true</c> 跑 <see cref="Speak"/>：
    /// 那个开关在会话建立之前就 return 了，跑出来的正是「没有会话」这一种情况，
    /// 断言不了播报条 / 停止钮挂在会话上的行为。</para>
    /// </summary>
    internal static void DiagStartSession(string text, string source = VoiceSource.Board)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (Gate)
        {
            if (_session != null && _session.Phase == SpeechPhase.Speaking) _session = null;
        }
        StartSession(text, source);
    }

    /// <summary>诊断专用：把静音标记直接清掉（不广播），用于在两个用例之间复位。</summary>
    internal static void DiagReset()
    {
        lock (Gate)
        {
            _session = null;
            _muteUntil = null;
            _muteBy = null;
            _suppressDepth = 0;
        }
    }

    private static void StartSession(string text, string source)
    {
        int items = text.Count(c => c == '；') + 1;
        lock (Gate)
        {
            _session = new SpeechSession
            {
                Id = ++_nextId,
                Text = text,
                Source = source,
                ItemCount = items,
                StartedAt = DateTime.Now,
                Phase = SpeechPhase.Speaking,
            };
            _graceUntil = DateTime.Now + StartGrace;
            _capAt = DateTime.Now + TimeSpan.FromSeconds(EstimateSeconds(text));
        }
        DiagSessionsStarted++;
        EnsureWatch();
        RaiseState();
    }

    private static void EndSession()
    {
        lock (Gate)
        {
            if (_session == null) return;
            _session = null;
        }
        RaiseState();
    }

    /// <summary>把状态变化广播出去；后台线程发起时切回 UI 线程，界面可以直接改控件。</summary>
    private static void RaiseState()
    {
        try
        {
            // ★ 必须写全 System.Windows.Application：本项目同时引用了 WinForms，
            // 直接写 Application 会在 System.Windows.Forms.Application 之间产生歧义（CS0104）。
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d != null && !d.CheckAccess())
            {
                d.BeginInvoke(new Action(() => AppEvents.RaiseVoiceStateChanged()));
                return;
            }
        }
        catch { }
        AppEvents.RaiseVoiceStateChanged();
    }

    /// <summary>确保 250ms 轮询在跑（必须在有 Dispatcher 的时候才能建）。</summary>
    private static void EnsureWatch()
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null) return;
        if (!d.CheckAccess()) { d.BeginInvoke(new Action(EnsureWatch)); return; }

        if (_watch == null)
        {
            _watch = new DispatcherTimer(DispatcherPriority.Background, d) { Interval = PollInterval };
            _watch.Tick += (_, _) => OnWatchTick();
        }
        if (!_watch.IsEnabled) _watch.Start();
    }

    private static void OnWatchTick()
    {
        SpeechSession? s;
        DateTime capAt, clearAt, grace;
        lock (Gate)
        {
            s = _session;
            capAt = _capAt;
            clearAt = _clearAt;
            grace = _graceUntil;
        }

        if (s == null) { _watch?.Stop(); return; }

        var now = DateTime.Now;

        // 瞬态会话（已停止 / 静音提示）到点就清掉，让播报条彻底消失
        if (s.Phase != SpeechPhase.Speaking)
        {
            if (now >= clearAt) EndSession();
            return;
        }

        // 正在念：先看引擎自己说念完了没有；读不到状态就退回按字数估时
        bool statusOk = false, engineSpeaking = false;
        try
        {
            dynamic? sp = GetVoice();
            if (sp != null)
            {
                engineSpeaking = (int)sp.Status.RunningState == RunStateSpeaking;
                statusOk = true;
            }
        }
        catch { }

        if (!statusOk) DiagStatusFallback++;

        bool done = statusOk
            ? (!engineSpeaking && now >= grace)     // 宽限期内不认「已念完」，防止异步还没起步
            : (now >= capAt);                        // 读不到状态：只能靠估时兜底

        if (done || now >= capAt) EndSession();
    }
}
