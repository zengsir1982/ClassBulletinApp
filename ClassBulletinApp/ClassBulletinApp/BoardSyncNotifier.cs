using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using System.Windows.Threading;
using Wpf = System.Windows.Controls;
using ScheduleCore.Models;
using ScheduleCore.Services;
using ClassBulletinApp.Controls;

namespace ClassBulletinApp;

/// <summary>
/// 教室机轮询摆渡目录 + 课间提示。
/// <para>★ 上课期间只静默入档，绝不打断课堂；课间 / 放学后合并成一张提示卡。</para>
/// <para>★ 教师机不弹窗（它收到的是回执，不是新变更单）；应用仍须电教管理员在信息管理器里点确认。</para>
/// <para>★ <b>所有共享盘 / FTP 操作都在后台线程</b>：轮询与快照写各占一个线程池线程，
/// 共享盘卡住时只有那一轮变慢，界面照旧能点、能拖、能切页。早先这些都跑在
/// DispatcherTimer 的 UI 线程上 —— 那正是「操作有时候卡顿」的根因。</para>
/// </summary>
public static class BoardSyncNotifier
{
    static DispatcherTimer? _timer;
    static DispatcherTimer? _phaseTimer;
    static DispatcherTimer? _snapshotTimer;
    static BoardSyncPopup? _popup;
    static FullScreenReminderWindow? _full;
    static BoardDecisionFullScreenWindow? _decisionFull;

    /// <summary>轮询防重入：上一轮还没回来就不再发起新的（定时器到点也不排队）。</summary>
    static int _ticking;
    static int _failStreak;

    /// <summary>快照发布防重入：内容连续改几次只写一次。</summary>
    static int _snapping;

    /// <summary>
    /// 上课时间收到、但发送方要求「课间播」的语音提醒文本。
    /// <para>先排队，下一轮轮询发现已下课再一起念 —— 绝不为了念一条作业把课堂打断。</para>
    /// </summary>
    static readonly List<string> _pendingVoice = new();

    public static void Start()
    {
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = Interval() };
            _timer.Tick += (_, _) => Tick();   // 定时轮：会被「教师机轮询」开关拦住

            // 轻量模式用 ActorId 做一次错峰：避免 390 台开机后同一秒登录 FTP。
            int phase = 0;
            if (LightModeService.IsActive)
            {
                int total = Math.Max(1, (int)Interval().TotalSeconds);
                phase = Math.Abs(BoardSyncService.EnsureActorId().GetHashCode()) % total;
            }
            if (phase > 0)
            {
                _phaseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(phase) };
                _phaseTimer.Tick += (_, _) =>
                {
                    _phaseTimer?.Stop();
                    _timer.Start();
                };
                _phaseTimer.Start();
            }
            else _timer.Start();
        }
        HookContentChanged();
    }

    /// <summary>
    /// 教室机本地改了作业 / 缺交 / 通知后，1.2s 防抖刷新内容快照，
    /// 让教师机尽快看到「那边现在有什么」。绝不在这里重绘壁纸、绝不碰课表事件。
    /// </summary>
    static void HookContentChanged()
    {
        if (_snapshotTimer != null) return;
        _snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _snapshotTimer.Tick += (_, _) =>
        {
            _snapshotTimer!.Stop();
            if (!BoardSyncService.IsEnabled || !BoardSyncService.IsClassroomMachine) return;
            if (Interlocked.CompareExchange(ref _snapping, 1, 0) != 0) return;
            // 写共享盘放到后台：保存完作业那一下绝不能卡在 UI 线程等网络
            Task.Run(() =>
            {
                try { BoardSyncService.PublishSnapshot(force: true); }
                catch (Exception ex) { Debug.WriteLine("[BoardSync snapshot] " + ex.Message); }
                finally { Interlocked.Exchange(ref _snapping, 0); }
            });
        };
        void Bump()
        {
            if (_snapshotTimer == null) return;
            _snapshotTimer.Stop();
            _snapshotTimer.Start();
        }
        AppEvents.HomeworkChanged += Bump;
        AppEvents.MissingChanged += Bump;
        AppEvents.NotificationChanged += Bump;
    }

    static TimeSpan Interval()
        => TimeSpan.FromSeconds(LightModeService.EffectiveSyncSeconds());

    static void ResetBackoff()
    {
        if (!LightModeService.IsActive || _failStreak == 0) return;
        _failStreak = 0;
        if (_timer != null) _timer.Interval = Interval();
    }

    static void Backoff()
    {
        if (!LightModeService.IsActive) return;
        _failStreak = Math.Min(4, _failStreak + 1);
        int sec = Math.Min(300, (int)Interval().TotalSeconds * (1 << _failStreak));
        if (_timer != null) _timer.Interval = TimeSpan.FromSeconds(sec);
    }

    /// <summary>设置里改了轮询秒数后立刻生效，不用重启。</summary>
    public static void RefreshInterval()
    {
        if (_timer == null) { Start(); return; }
        _failStreak = 0;
        _timer.Interval = Interval();
    }

    /// <summary>
    /// 下发设置落地后的即时生效入口。轮询开关本身在每轮 Tick 时重读，不用重建定时器；
    /// 但间隔可能同时被改，仍要刷一次。留在主线程调用，不碰网络。
    /// </summary>
    public static void RefreshPolling() => RefreshInterval();

    /// <summary>手动「立即检查」：任何角色、任何开关状态下都放行。</summary>
    public static void CheckNow() => Tick(manual: true);

    /// <summary>
    /// 这一轮要不要真去拉。抽成纯函数，诊断可以直接测策略，不必真的连 FTP。
    /// <para>★ 角色锚点用 <see cref="BoardSyncService.IsClassroomMachine"/>（显式勾选 / 学生身份），
    /// 不用「当前登录的是不是老师」：教师机上临时用学生账号登录，不该把这台机器变成教室机而绕过开关。</para>
    /// <para>★ 判不准时宁可照旧轮询——漏掉教室机的消息远比多一次登录严重。</para>
    /// </summary>
    internal static bool ShouldPull(bool manual)
    {
        if (manual) return true;                        // 「立即检查」是人工意图，永远尊重
        if (!BoardSyncService.IsEnabled) return false;  // 未启用 / 未配数据源：完全不碰共享盘
        if (BoardSyncService.IsClassroomMachine) return true;
        return Store.LoadSettings().BoardSyncTeacherPolling;
    }

    /// <summary>诊断用：被开关拦下的自动轮次数（进程内累计）。</summary>
    internal static int DiagAutoSkipped;

    /// <summary>发起一轮轮询：立刻返回，真正的网络 I/O 在后台线程跑。</summary>
    static void Tick(bool manual = false)
    {
        try
        {
            if (!ShouldPull(manual)) { DiagAutoSkipped++; return; }
            if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0) return;

            Task.Run(() =>
            {
                try
                {
                    var (added, _, _) = BoardSyncService.Pull(BoardSyncService.SubscribedClasses());
                    var forces = BoardSyncService.LastPullForce.ToList();   // 后台线程上取快照
                    var forcesClass = BoardSyncService.LastPullForceDuringClass.ToList();
                    int silent = BoardSyncService.LastPullSilent;
                    var voices = BoardSyncService.LastPullVoice.ToList();
                    int autoApplied = BoardSyncService.LastPullAutoApplied;
                    // ★ 即使没有新消息也要回到 UI 线程：上课时间排队的那几句语音，
                    //   要靠「下课后的第一轮轮询」念出来（added=0 时同样要跑 OnPulled）。
                    Dispatch(() => { ResetBackoff(); OnPulled(added, forces, voices, autoApplied, forcesClass, silent); });
                }
                catch (Exception ex)
                {
                    // 轮询失败绝不能让托盘程序崩掉；轻量模式按 2 倍退避，避免失败风暴
                    Debug.WriteLine("[BoardSync] " + ex.Message);
                    if (LightModeService.IsActive) Dispatch(Backoff);
                }
                finally { Interlocked.Exchange(ref _ticking, 0); }
            });
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _ticking, 0);
            Debug.WriteLine("[BoardSync] " + ex.Message);
        }
    }

    static void Dispatch(Action a)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;
        try { app.Dispatcher.BeginInvoke(a); } catch { /* 正在退出 */ }
    }

    /// <summary>
    /// 裁决 / 撤回之后让右下角提示卡按台账重算一次（会把已处理掉的条数减掉，减到 0 就自己收起）。
    /// <para>★ 由「全屏裁决窗」和「消息台账」在成功之后调：这两处是唯一能把收件变终态的地方，
    /// 提示卡自己收不到通知，只能这样被叫醒。</para>
    /// </summary>
    internal static void RefreshPopup()
        => Dispatch(() =>
        {
            var p = _popup;
            if (p != null && p.IsVisible) p.Refresh();
        });

    /// <summary>
    /// 回到 UI 线程后再决定弹什么 / 念什么：上课时间不弹窗、不念「课间播」的语音，只入档。
    /// <para>语音与弹窗是两条独立的路：教室机可能关掉了弹提示卡，但仍希望把通知念出来。</para>
    /// </summary>
    static void OnPulled(int added, List<BoardForcePrompt> forces,
                         List<(string Text, bool Immediate)> voices, int autoApplied = 0,
                         List<BoardForcePrompt>? forcesDuringClass = null, int silent = 0)
    {
        try
        {
            var s = LightModeService.Effective(Store.LoadSettings());
            bool teachingBusy = LightModeService.ShouldPauseUiOnFullscreen() && TeachingBusyService.IsBusy;

            // 自动增加是在后台轮询里直接写盘的（没走台账窗口），这里回 UI 线程补发内容 Changed：
            // 通知条 / 桌面背景 / 教室机快照才会立刻跟上，而不是等到下次手动刷新。
            // 前台全屏时改为入队，退出全屏后由 MainWindow 合并刷新一次。
            if (autoApplied > 0 && UserSession.IsStudent)
            {
                if (teachingBusy) TeachingBusyService.RequestRefresh();
                else
                {
                    AppEvents.RaiseNotificationChanged();
                    AppEvents.RaiseBackdropChanged();
                }
            }

            // r276：上课判定跟显示 / 提醒同一口径 —— 教室机认本机锁定班级（不是遗留的 SelectedClass），
            // 教师视图沿用 SelectedClass（IsClassTimeNow 要的是班级名，不是教师名）。
            // 上课时间静默入档；周末 / 无课表时 IsClassTimeNow 返回 false，按课间处理。
            var (remTeacher, remName) = BoardSyncService.CurrentReminderTarget(s);
            string classForBell = remTeacher ? (s.SelectedClass ?? "") : remName;
            bool inClass = WeekHelper.IsClassTimeNow(Store.LoadSchedule(), classForBell);

            // ① 语音播报（只有教室机念；教师机收到的是回执，不吵）
            if (UserSession.IsStudent && s.BoardSyncVoiceReminder)
            {
                var speak = new List<string>();
                foreach (var (text, immediate) in voices)
                {
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (!teachingBusy && (immediate || !inClass)) speak.Add(text);
                    else
                    {
                        // 上课 / 前台全屏先排队，空闲再念；最多留 6 条，免得连上一天攒成一长串
                        _pendingVoice.Add(text);
                        if (_pendingVoice.Count > 6) _pendingVoice.RemoveAt(0);
                    }
                }
                if (!inClass && !teachingBusy && _pendingVoice.Count > 0)
                {
                    speak.AddRange(_pendingVoice);
                    _pendingVoice.Clear();
                }
                if (speak.Count > 0) SpeakNow(string.Join("；", speak), s);
            }
            else if (!s.BoardSyncVoiceReminder)
            {
                _pendingVoice.Clear();      // 关了语音就把排队的丢掉，别等再打开时念一堆陈年旧事
            }

            // ② 弹窗（可整体关闭；教师机不弹；前台教学软件全屏时一律静默）
            if (teachingBusy || !s.BoardSyncPopupDuringBreak) return;
            if (!UserSession.IsStudent) return;

            // 上课期间默认静默；只有发送方明确勾了「上课也提醒」的强提醒才放行。
            // 老单没有这个标记 → forcesClass 为空 → 行为和原来完全一样。
            var allow = forcesDuringClass ?? new List<BoardForcePrompt>();
            bool duringClassAlert = inClass && allow.Count > 0;
            if (inClass && !duringClassAlert) return;

            // 发送方要求「强提醒」→ 先整屏大字提示一次（比右下角小卡片显眼得多）。
            // 上课期间只显示明确放行的那几条，别把课间排队的单一起端上课堂。
            var shownForces = inClass ? allow : forces;
            bool decisionFull = false;
            if (shownForces.Count > 0 && s.BoardSyncFullScreenReminder)
                decisionFull = ShowFullScreen(shownForces, s);

            // ★ r258：全屏裁决窗在屏幕上时不再弹右下角小卡。
            //   两个窗同时出现是「一条单问两遍」：老师在其中一个裁了，另一个还挂着同一条，
            //   再点就永远失败（记录已是终态）—— 大屏收不掉、小窗也收不掉，只能重启。
            //   没裁完就退出全屏时，由 OnDecisionFullScreenClosed() 补弹小卡。
            if (decisionFull) return;

            // 「不提醒」的单只静默入档，不进右下角合并卡片；剩下的待确认条数由卡片按台账现算。
            int visibleAdded = Math.Max(0, added - Math.Max(0, silent));
            if (visibleAdded <= 0 && autoApplied <= 0) return;
            ShowPopup(autoApplied);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[BoardSync popup] " + ex.Message);
        }
    }

    /// <summary>
    /// 弹（或叫醒）右下角提示卡；台账里已经没有待裁决收件时不弹 —— 白弹一张只会打扰。
    /// </summary>
    static void ShowPopup(int autoApplied = 0)
    {
        if (_popup != null && _popup.IsVisible) { _popup.Bump(autoApplied); return; }
        var popup = new BoardSyncPopup();
        if (!popup.Bump(autoApplied)) return;
        popup.Closed += (_, _) => { if (ReferenceEquals(_popup, popup)) _popup = null; };
        _popup = popup;
        popup.Show();          // 非模态，不会像 ShowDialog 那样禁用其它顶层窗口
    }

    /// <summary>全屏裁决窗当前是否占着屏幕（它 Topmost + 无边框，挡在所有窗前面）。</summary>
    internal static bool HasDecisionFullScreen => _decisionFull != null && _decisionFull.IsVisible;

    /// <summary>
    /// 从消息台账那边进来时把全屏裁决让开。
    /// <para>★ 全屏裁决窗是 Topmost + 无边框铺满，不放它走的话台账、管理器全在它底下，
    /// 用户会以为「快捷键失效了」。让开不等于裁决：单子还在，收起后小卡会继续提醒。</para>
    /// </summary>
    internal static void CloseDecisionFullScreen()
    {
        try
        {
            var w = _decisionFull;
            if (w == null) { return; }
            w.Close();
        }
        catch (Exception ex) { Debug.WriteLine("[BoardSync fullscreen close] " + ex.Message); }
    }

    /// <summary>
    /// 全屏裁决窗收起之后：还有没裁的单就回到右下角小卡（用户拍板的口径 —— 全屏里点了
    /// 「稍后处理」或者干脆退出全屏，小窗才出现）。
    /// </summary>
    internal static void OnDecisionFullScreenClosed()
    {
        Dispatch(() =>
        {
            try
            {
                if (HasDecisionFullScreen) return;                 // 又开起来了一张，别抢
                if (!UserSession.IsStudent) return;
                var s = LightModeService.Effective(Store.LoadSettings());
                if (!s.BoardSyncPopupDuringBreak) return;
                // 前台教学软件全屏时不打扰（和普通弹窗同一条口径）
                if (LightModeService.ShouldPauseUiOnFullscreen() && TeachingBusyService.IsBusy) return;
                if (BoardSyncService.PendingDecisionRecords() is not { Count: > 0 }) return;
                ShowPopup();
            }
            catch (Exception ex) { Debug.WriteLine("[BoardSync popup after fullscreen] " + ex.Message); }
        });
    }

    /// <summary>用系统语音念一句。音色 / 语速 / 音量沿用「提醒设置」；任何失败都静默（绝不挡住弹窗）。</summary>
    static void SpeakNow(string text, AppSettings s)
    {
        try
        {
            var r = s.Reminder ?? new ReminderSettings();
            VoiceSpeaker.Speak(text, r.VoiceName, r.VoiceRate, r.VoiceVolume, VoiceSource.Board);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[BoardSync voice] " + ex.Message);
        }
    }

    /// <summary>
    /// 课间全屏提醒分流：带 WaitDecision 的新单走专用裁决窗；老单仍走原「课表变化提醒」窗。
    /// </summary>
    /// <returns>true = 屏幕上留下了需要人处理的裁决窗（调用方据此不再弹右下角小卡）。</returns>
    static bool ShowFullScreen(List<BoardForcePrompt> forces, AppSettings s)
    {
        bool decisionShown = false;
        try
        {
            var wait = forces.Where(p => p.WaitDecision).ToList();
            var legacy = forces.Where(p => !p.WaitDecision).Select(p => p.Text).ToList();

            if (wait.Count > 0) decisionShown = ShowDecision(wait, s);
            if (legacy.Count > 0) ShowLegacyFullScreen(legacy, s);
        }
        catch (Exception ex)
        {
            _full = null;           // 窗被关掉 / 出错就重造一个，别让强提醒从此失效
            _decisionFull = null;
            Debug.WriteLine("[BoardSync fullscreen] " + ex.Message);
        }
        return decisionShown;
    }

    /// <summary>新单：打开 / 追加专用全屏裁决窗，不自动关闭。</summary>
    static bool ShowDecision(List<BoardForcePrompt> prompts, AppSettings s)
    {
        if (!UserSession.IsStudent) return false;
        if (_decisionFull == null)
        {
            _decisionFull = new BoardDecisionFullScreenWindow();
            _decisionFull.Closed += (_, _) =>
            {
                _decisionFull = null;
                // 收起后如果还有没裁的单，交回右下角小卡（否则老师再也看不到它）
                OnDecisionFullScreenClosed();
            };
        }
        var win = _decisionFull;
        if (win == null) return false;
        if (win.IsVisible) win.Append(prompts);
        else win.ShowDecision(prompts, s.Reminder, "班级信息 · 等待处理");
        // ShowDecision 在一条可显示的提示都没有时会立刻 Close()，那时的不能算「留在屏幕上」
        return _decisionFull != null && _decisionFull.IsVisible;
    }

    /// <summary>老单：复用「课表变化提醒」的整屏窗与外观，15 秒自动关闭。</summary>
    static void ShowLegacyFullScreen(List<string> forces, AppSettings s)
    {
        if (_full == null)
        {
            _full = new FullScreenReminderWindow();
            _full.Closed += (_, _) => _full = null;
        }

        string title = forces.Count == 1
            ? forces[0]
            : $"有 {forces.Count} 条信息需要全班注意";
        string detail = forces.Count == 1
            ? "教师机发来一条需要当场提醒的信息，请电教管理员在信息管理器里确认后应用。"
            : "分别是：" + string.Join("；", forces.Take(3))
              + (forces.Count > 3 ? $"……（共 {forces.Count} 条）" : "")
              + "\n请电教管理员在信息管理器里逐条确认后应用。";

        int sec = Math.Clamp(s.Reminder?.ChangeSeconds ?? 15, 5, 60);
        _full.ShowReminder(title, detail, sec, s.Reminder, "班级信息");
    }
}

/// <summary>
/// 课间提示卡：右下角、置顶，<b>一次处理一条</b>（最早到的那条），三个裁决按钮直接摆在卡上。
/// <para>★ 为什么不再只是「打开信息管理器 + 稍后处理」：老师真正要做的事是裁决，每次都得先点开台账、
/// 再在一排记录里找到那一行，等于把最简单的一步藏起来了。卡片上就地办完，才对得起「提示卡」三个字。</para>
/// <para>★ 为什么一次只显示一条：这是四百来像素宽的小卡，塞三条进去每条只剩一行摘要，
/// 反而看不清到底改的是什么。裁完自动跳下一条，标题右侧的条数徽标跟着减。</para>
/// <para>★ 按钮不写死三个：按 <see cref="BoardSyncConsts.DecisionsFor"/> 生成 ——
/// 新增 / 修改类是「另加一条 / 替换原条 / 忽略」，删除类只有「删掉原条 / 保持不动」。</para>
/// </summary>
public class BoardSyncPopup : Window
{
    static readonly System.Windows.Media.Brush InkBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x33, 0x55));
    static readonly System.Windows.Media.Brush BodyBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x54, 0x67));
    static readonly System.Windows.Media.Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x62, 0x48));
    static readonly System.Windows.Media.Brush LinkBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x4D, 0x8F));
    static readonly System.Windows.Media.Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0xA3, 0x40, 0x0B));
    static readonly System.Windows.Media.Brush PrimaryFill = new SolidColorBrush(Color.FromRgb(0x1E, 0x4D, 0x8F));
    static readonly System.Windows.Media.Brush SoftEdge = new SolidColorBrush(Color.FromRgb(0xE0, 0xC4, 0x8A));

    /// <summary>标题右侧「N 条待确认」徽标。</summary>
    readonly Wpf.TextBlock _badgeText = new() { FontSize = 12, Foreground = LinkBrush };
    readonly Wpf.Border _badge;

    readonly Wpf.TextBlock _summary = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = BodyBrush };
    readonly Wpf.TextBlock _hint = new() { FontSize = 12, Foreground = LinkBrush, Cursor = System.Windows.Input.Cursors.Hand };
    readonly Wpf.TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    readonly Wpf.WrapPanel _actions = new();

    /// <summary>每个按钮「本来能不能点」（替换原条在本地找不到目标时就是不能）—— 裁决期间统一禁用，之后按原值还原。</summary>
    readonly List<(Wpf.Button Btn, bool Can)> _buttonState = new();

    /// <summary>累计「已自动增加、无需确认」的条数，只用于收尾文案；待裁决数一律按台账现算。</summary>
    int _autoCount;
    bool _busy;

    public BoardSyncPopup()
    {
        Title = "班级内容变更单";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB));

        var work = SystemParameters.WorkArea;
        Left = Math.Max(0, work.Right - Width - 18);
        Top = Math.Max(0, work.Bottom - 280);

        _badge = new Wpf.Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xF1, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xBF, 0xE8)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 1, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Child = _badgeText
        };

        var root = new Wpf.StackPanel { Margin = new Thickness(16, 14, 16, 16) };

        // ---- 标题行：标题 / 条数徽标 / 右上角收起 ----
        var head = new Wpf.DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 10) };

        // ★ 「稍后处理」不再占一个按钮位：它本来就不是裁决（大屏裁决窗里也是单独一组、
        //   走次级样式），并到 × 上更诚实 —— 点 × = 先不管，内容一个字都不改。
        var close = new Wpf.TextBlock
        {
            Text = "×", FontSize = 16, Cursor = System.Windows.Input.Cursors.Hand,
            Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            ToolTip = "先不管：收起这张卡，不做裁决、内容不改。下次有新变更单还会提醒。"
        };
        close.MouseLeftButtonUp += (_, _) => Close();
        Wpf.DockPanel.SetDock(close, Wpf.Dock.Right);
        head.Children.Add(close);

        // ★ 停止播报小胶囊（r264）：摆在 × 的左边。播报常常在卡片弹出来之前就开始了，
        //   老师看着卡上的「收到班级内容变更单」，耳边还在念 —— 必须就地能按停，
        //   不能要求他先去悬浮课表上找那个没人认识的小喇叭。
        var stopVoice = new VoiceStopChip
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        Wpf.DockPanel.SetDock(stopVoice, Wpf.Dock.Right);
        head.Children.Add(stopVoice);

        Wpf.DockPanel.SetDock(_badge, Wpf.Dock.Right);
        head.Children.Add(_badge);

        head.Children.Add(new Wpf.TextBlock
        {
            Text = "📨 收到班级内容变更单", FontSize = 17, FontWeight = FontWeights.Bold,
            Foreground = InkBrush, VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(head);

        // ---- 当前这一条的摘要：整块可点，进信息管理器看全部 ----
        var quote = new Wpf.Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF3, 0xD6)),
            BorderBrush = SoftEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "点这条打开信息管理器，逐条查看、指定目标或撤回",
            Child = _summary
        };
        quote.MouseLeftButtonUp += (_, _) => OpenLedger();
        root.Children.Add(quote);

        _hint.Text = "点这条看全部 ›";
        _hint.Margin = new Thickness(0, 0, 0, 12);
        _hint.MouseLeftButtonUp += (_, _) => OpenLedger();
        root.Children.Add(_hint);

        root.Children.Add(_actions);

        _status.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(_status);

        Content = root;

        GlassChrome.Prepare(this);
    }

    /// <summary>打开信息管理器（台账已接管后续处理，这张卡收起来）。</summary>
    void OpenLedger()
    {
        try { new BoardSyncWindow().Show(); } catch { /* 打不开也别把卡片卡死在这儿 */ }
        Close();
    }

    /// <summary>
    /// 新到一批变更单：只累计「已自动增加、无需确认」的条数，<b>待确认数按台账现算</b>。
    /// <para>★ 为什么不再用「累计收到 − 累计自动增加」：全屏裁决窗、消息台账、下一轮轮询都能
    /// 把单子裁掉，递减入口根本收不全，累计值迟早和真实台账对不上（用户看到的正是
    /// 「大屏上已经裁过了，小窗还写着 3 条待确认」）。</para>
    /// </summary>
    /// <returns>true = 还有内容要显示；false = 已经没有待办，不必弹这张卡。</returns>
    public bool Bump(int autoApplied = 0)
    {
        _autoCount += Math.Max(0, autoApplied);
        return Refresh();
    }

    /// <summary>
    /// 按台账重算并重绘，返回是否还有内容可显示。
    /// 裁决 / 撤回之后外部会主动调一次 —— 否则裁完小窗还挂着旧数字。
    /// </summary>
    public bool Refresh()
    {
        if (_busy) return true;   // 正在裁决：等它自己回来刷，别中途把当前这条换掉

        List<BoardMessageRecord> list;
        try { list = BoardSyncService.PendingDecisionRecords(); }
        catch { list = new List<BoardMessageRecord>(); }   // 台账正在写 / 损坏：宁可空着也别崩

        if (list.Count == 0)
        {
            if (_autoCount > 0)
            {
                // 全自动落地、本来就不需要确认：给个收尾说明，别让老师以为漏了单
                _badgeText.Text = $"已自动增加 {_autoCount} 条";
                _summary.Text = "这几条教室机已按发送方指定自动增加，无需确认，内容已落地。";
                _hint.Text = "点这条打开信息管理器，核对或撤回 ›";
                _hint.Visibility = Visibility.Visible;
                _actions.Children.Clear();
                _buttonState.Clear();
                _status.Visibility = Visibility.Collapsed;
                return true;
            }
            // 已经全部裁完：卡片留着只会让人以为还有事没做
            if (IsVisible) Close();
            return false;
        }

        var rec = list[0];
        var o = rec.Order;

        _badgeText.Text = $"{list.Count} 条待确认";
        _summary.Text = string.IsNullOrWhiteSpace(o.Summary) ? "（这条没有摘要，点开看详情）" : o.Summary;
        _hint.Text = list.Count > 1 ? "点这条看全部 ›" : "点这条看详情 ›";
        _hint.Visibility = Visibility.Visible;
        _status.Visibility = Visibility.Collapsed;
        BuildActions(rec);
        return true;
    }

    /// <summary>
    /// 按这条变更单的类型生成裁决按钮。
    /// <para>★ 文案用 <c>DecisionShort</c>（「另加一条」）而不是 <c>DecisionName</c>（「另加一条（原条保留）」）：
    /// 小卡只有一行按钮的位置，括号说明塞不进；完整说明放进 ToolTip。
    /// 大屏裁决窗仍用长文案，那边空间足够、也离眼睛更远。</para>
    /// <para>★ 整周值日走 <c>WeeklyDecision*</c>：逐格覆盖时说「另加一条」会被当成往值日表再加一份。</para>
    /// </summary>
    void BuildActions(BoardMessageRecord rec)
    {
        _actions.Children.Clear();
        _buttonState.Clear();

        var o = rec.Order;
        foreach (string d in BoardSyncConsts.DecisionsFor(o.Op))
        {
            bool needTarget = !o.IsWeeklyDuty
                && d is BoardSyncConsts.DecReplace or BoardSyncConsts.DecDelete;
            bool canTarget = !needTarget || BoardSyncService.LocalHasItem(o.Entity, o.ItemId);

            string label = o.IsWeeklyDuty
                ? BoardSyncConsts.WeeklyDecisionShort(d, o.DutyCellPatch)
                : BoardSyncConsts.DecisionShort(d);
            if (d == BoardSyncConsts.DecAppend) label = BoardSyncConsts.RecommendedMark + label;
            bool primary = d == BoardSyncConsts.DecAppend;

            string tip = canTarget
                ? (o.IsWeeklyDuty
                    ? BoardSyncConsts.WeeklyDecisionTip(d, o.DutyCellPatch)
                    : BoardSyncConsts.DecisionTip(d))
                : "教室里找不到要对上的原条目，请点上面的摘要进「信息管理器」现场指定目标。";

            var btn = new Wpf.Button
            {
                Content = label,
                Tag = d,
                IsEnabled = canTarget,
                FontSize = 14,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 92,
                Background = primary ? PrimaryFill : Brushes.White,
                Foreground = primary ? Brushes.White : InkBrush,
                BorderBrush = primary ? PrimaryFill : SoftEdge,
                FontWeight = primary ? FontWeights.Bold : FontWeights.Normal,
                ToolTip = tip
            };
            string decision = d;
            btn.Click += (_, _) => _ = DecideAsync(rec.MsgId, decision);

            _actions.Children.Add(btn);
            _buttonState.Add((btn, canTarget));
        }
    }

    void SetActionsEnabled(bool on)
    {
        foreach (var (btn, can) in _buttonState) btn.IsEnabled = on && can;
    }

    /// <summary>
    /// 就地裁决这一条：写盘 / 排回执都在后台线程，成功就重新读台账（自动跳到下一条或收尾）。
    /// <para>★ 失败时 <b>不</b> 重绘：把 <see cref="_status"/> 里的报错留在卡上，重绘会把它抹掉。</para>
    /// </summary>
    async Task DecideAsync(string msgId, string decision)
    {
        if (_busy) return;
        _busy = true;
        SetActionsEnabled(false);
        _status.Foreground = MutedBrush;
        _status.Text = "正在应用…";
        _status.Visibility = Visibility.Visible;

        bool ok = false;
        try
        {
            var res = await Task.Run(() => BoardSyncService.Apply(msgId, decision));
            ok = res.Ok;
            if (ok)
            {
                _status.Visibility = Visibility.Collapsed;
                // 与消息台账 / 全屏裁决窗同口径：只有真改了内容的裁决才广播给界面
                if (decision is not (BoardSyncConsts.DecIgnore or BoardSyncConsts.DecKeep))
                {
                    AppEvents.RaiseDutyChanged();
                    AppEvents.RaiseNotificationChanged();
                    AppEvents.RaiseBackdropChanged();
                }
            }
            else
            {
                _status.Foreground = WarnBrush;
                _status.Text = "❌ " + res.Message;
            }
        }
        catch (Exception ex)
        {
            _status.Foreground = WarnBrush;
            _status.Text = "处理失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            if (ok) Refresh(); else SetActionsEnabled(true);
        }
    }
}
