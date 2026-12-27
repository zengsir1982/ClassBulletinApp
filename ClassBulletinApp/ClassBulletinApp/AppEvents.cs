using ScheduleCore.Models;

namespace ClassBulletinApp;

/// <summary>
/// 跨窗口的轻量事件总线：课表数据变化、布局设置变化时通知所有悬浮窗刷新。
/// </summary>
public static class AppEvents
{
    /// <summary>课表 / 班级 / 调课发生变化。</summary>
    public static event Action? ScheduleChanged;

    /// <summary>
    /// 布局或外观设置发生变化（位置 / 大小 / 透明度 / 置顶 / 穿透 / 靠边）。
    /// 参数为「内存中正在编辑、尚未落盘的布局」：传入对应布局对象可实现拖动滑块时实时预览；
    /// 传 null 时各悬浮窗回落到从磁盘重新读取（如点击「保存并应用」后）。
    /// </summary>
    public static event Action<PanelLayout?, PanelLayout?>? LayoutChanged;

    /// <summary>通知 / 公告数据发生变化。</summary>
    public static event Action? NotificationChanged;

    /// <summary>作业公示（各科作业）数据发生变化。</summary>
    public static event Action? HomeworkChanged;

    /// <summary>缺交作业名单（独立便签）数据发生变化。</summary>
    public static event Action? MissingChanged;

    /// <summary>
    /// 自定义便签（用户自建便签）发生变化。
    /// 参数为变化的便签 Id；传 null 表示「任意 / 全部」（如新增或删除便签时通知列表刷新）。
    /// </summary>
    public static event Action<string?>? CustomNoteChanged;

    /// <summary>倒计时便签数据 / 主题 / 字体样式发生变化。</summary>
    public static event Action? CountdownChanged;

    /// <summary>值日生名单便签数据 / 主题 / 字体样式发生变化。</summary>
    public static event Action? DutyChanged;

    /// <summary>「桌面背面」（当天课表 / 作业公示壁纸）开关或内容发生变化。</summary>
    public static event Action? BackdropChanged;

    /// <summary>
    /// 「取消桌面背景」后请主窗口把当初隐藏掉的悬浮窗放回来。
    /// <para>参数为清单，元素形如 <c>Schedule</c> / <c>Homework</c> / <c>Missing</c> / <c>note:&lt;Id&gt;</c>。</para>
    /// <para>★ 用事件而不是直接操作窗口：取消背景的入口可能在布局窗口 / 托盘菜单里，
    /// 窗口实例归主窗口所有，直接持有会引入空引用与循环依赖。</para>
    /// </summary>
    public static event Action<string[]>? RestoreFloating;

    /// <summary>「取消桌面背景」完成（成功与否, 一句话结果）。</summary>
    public static event Action<bool, string>? BackdropOffDone;

    /// <summary>提醒弹幕：把一段文案临时推送到通知条滚动显示（text, 显示秒数）。</summary>
    public static event Action<string, int>? ReminderDanmaku;

    /// <summary>
    /// 语音播报状态变了（开始念 / 被停止 / 进入静音 / 静音解除 / 自然念完）。
    /// <para>★ 播报可能由后台定时器发起（课表变化比对、上下课提醒），也可能由主窗按钮发起；
    /// 全局播报条、悬浮小喇叭、各弹窗上的停止钮都靠这个事件同步，不要各自持有窗口引用。</para>
    /// </summary>
    public static event Action? VoiceStateChanged;

    /// <summary>
    /// 课表内容有变化：悬浮课表在状态栏用红字挂一段时间（summary, 保留分钟数）。
    /// <para>★ 用事件而不是直接操作窗口：变化可能由后台定时比对发现（<c>ScheduleChangeWatcher</c>），
    /// 那时悬浮课表未必存在（关闭 / 诊断模式），直接持有引用会空引用。</para>
    /// </summary>
    public static event Action<string, int>? ScheduleFlash;

    /// <summary>
    /// 悬浮课表底部「作业公示」快捷按钮被点击 —— 由主窗口负责打开（并保证置顶、落在屏幕内）。
    /// <para>用事件而不是直接调用 MainWindow：悬浮窗不一定由主窗口创建
    /// （诊断模式 <c>--shot schedulewin</c> 会单独 new 一个），直接持有引用会引入空引用与循环依赖。</para>
    /// </summary>
    public static event Action? QuickOpenHomework;

    /// <summary>悬浮课表底部「缺交」快捷按钮被点击。</summary>
    public static event Action? QuickOpenMissing;

    /// <summary>悬浮课表底部「便签」快捷按钮被点击（显示并置前自定义便签；一张都没有时新建一张）。</summary>
    public static event Action? QuickOpenCustomNote;

    /// <summary>悬浮课表底部「倒计时」快捷按钮被点击。</summary>
    public static event Action? QuickOpenCountdown;

    /// <summary>悬浮课表底部「值日」快捷按钮被点击。</summary>
    public static event Action? QuickOpenDuty;

    /// <summary>悬浮课表底部「设置」快捷按钮被点击（打开控制面板并切到「显示设置」页）。</summary>
    public static event Action? QuickOpenSettings;

    /// <summary>悬浮课表底部「周课」快捷按钮被点击（打开控制面板并切到「周课程表」页）。</summary>
    public static event Action? QuickOpenWeek;

    /// <summary>悬浮课表底部「发布」快捷按钮被点击（直接弹出「新建班级内容变更单」窗口）。</summary>
    public static event Action? QuickOpenPublish;

    /// <summary>悬浮课表底部「信息」快捷按钮被点击（直接打开消息台账 / 回执窗口）。</summary>
    public static event Action? QuickOpenInfoLedger;

    /// <summary>悬浮课表底部「通知」快捷按钮被点击（切换「通知公告便签」的显示 / 隐藏）。</summary>
    public static event Action? QuickOpenNotice;

    /// <summary>悬浮课表底部「黑板」快捷按钮被点击（切换全部涂鸦板的显示 / 收起）。</summary>
    public static event Action? QuickOpenBoard;

    /// <summary>
    /// 悬浮课表底部「座位」胶囊被点击（r335 课堂浮层）：呼出课堂浮层并停在座位表（上次用的子模式优先，默认考勤）。
    /// <para>与全局热键 / 右下把手走同一个 <c>ClassroomOverlayService</c>；主窗收到后只做权限与模块复核再转交。</para>
    /// </summary>
    public static event Action? QuickOpenSeatPage;

    /// <summary>悬浮课表底部「成绩」胶囊被点击（r335 课堂浮层）：呼出同一个浮层并切到成绩中心。</summary>
    public static event Action? QuickOpenGradesPage;

    /// <summary>
    /// 悬浮课表请求三个「开关型」快捷（板书 / 通知 / 黑板）的当前状态，用来把按钮高亮成开 / 关。
    /// <para>主窗收到后回 <see cref="QuickToolsStateChanged"/>。诊断模式单独 new 悬浮窗时无人应答，
    /// 悬浮窗保持默认（全关）即可，不会报错。</para>
    /// </summary>
    public static event Action? QuickToolsStateQuery;

    /// <summary>主窗广播通知便签 / 黑板的当前开关状态（板书由悬浮课表自己读 <c>_handMode</c>）。</summary>
    public static event Action<bool, bool>? QuickToolsStateChanged;

    /// <summary>
    /// 内置快捷的显示配置变了（「管理 → 应用快捷方式 → 内置快捷」里勾选）。
    /// <para>悬浮课表据此立即重排，不必重启；本事件与课表数据无关，绝不触发刷新 / 重绘壁纸。</para>
    /// </summary>
    public static event Action? QuickActionsChanged;

    /// <summary>悬浮课表底部「更新课表」快捷按钮被点击（检查并应用数据源更新）。</summary>
    public static event Action? QuickCheckUpdate;

    /// <summary>
    /// 「更新课表」执行完毕（成功与否, 一句话结果）。
    /// <para>悬浮窗据此把按钮从「⏳ 更新中…」恢复，并短暂显示结果 —— 手动更新必须给出明确反馈，
    /// 否则用户不知道是没更新到还是点了没反应。</para>
    /// </summary>
    public static event Action<bool, string>? QuickCheckUpdateDone;

    /// <summary>
    /// 手写悬浮球的显示状态变了（勾选框 / 球上的右键「隐藏」两边要同步）。
    /// <para>球是常驻窗口，用户在球上右键隐藏后，控制面板里的勾选不能还亮着。</para>
    /// </summary>
    /// <summary>
    /// 某个便签的「锁定」被编辑窗改了。悬浮窗据此重读设置并刷新锁头图标 / 提示文字，
    /// 免得「勾了锁定却要重启才生效」。
    /// </summary>
    public static event Action? NoteLockChanged;

    public static event Action? HandwritingBallChanged;

    /// <summary>
    /// 通知所有窗口「课表变了」。
    /// <para><b>逐个订阅者隔离调用：</b>多播委托一次性 <c>Invoke()</c> 时，任何一个订阅者
    /// 抛异常都会让排在它后面的窗口全部收不到通知，表现就是「盘上保存成功了、界面却不动」，
    /// 而且没有任何报错。这里一个窗口坏掉不再连累其它窗口。</para>
    /// </summary>
    public static void RaiseScheduleChanged()
    {
        var handlers = ScheduleChanged;
        if (handlers == null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { d.DynamicInvoke(); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClassBulletinApp] refresh FAIL {d.Method.DeclaringType?.Name}.{d.Method.Name}: {ex}");
            }
        }
    }
    /// <summary>
    /// 与 <see cref="RaiseScheduleChanged"/> 同样的「逐订阅者异常隔离」。
    /// <para>★ 同步链里一次变更会连着触发通知 / 作业 / 缺交 / 壁纸四个事件，
    /// 任何一个订阅者抛异常都不能把后面的窗口（尤其是桌面背景重绘）挡掉 ——
    /// 否则就是「数据明明写盘了，界面和壁纸却都不动」。</para>
    /// </summary>
    static void RaiseIsolated(Action? handlers, string name)
    {
        if (handlers == null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { d.DynamicInvoke(); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ClassBulletinApp] {name} FAIL {d.Method.DeclaringType?.Name}.{d.Method.Name}: {ex}");
            }
        }
    }

    public static void RaiseLayoutChanged(PanelLayout? schedule = null, PanelLayout? notification = null)
        => LayoutChanged?.Invoke(schedule, notification);
    public static void RaiseNotificationChanged() => RaiseIsolated(NotificationChanged, nameof(NotificationChanged));
    public static void RaiseHomeworkChanged() => RaiseIsolated(HomeworkChanged, nameof(HomeworkChanged));
    public static void RaiseMissingChanged() => RaiseIsolated(MissingChanged, nameof(MissingChanged));
    public static void RaiseCustomNoteChanged(string? id = null) => CustomNoteChanged?.Invoke(id);
    public static void RaiseCountdownChanged() => CountdownChanged?.Invoke();
    public static void RaiseDutyChanged() => DutyChanged?.Invoke();
    public static void RaiseBackdropChanged() => RaiseIsolated(BackdropChanged, nameof(BackdropChanged));
    public static void RaiseRestoreFloating(string[] tokens) => RestoreFloating?.Invoke(tokens);
    public static void RaiseBackdropOffDone(bool ok, string message) => BackdropOffDone?.Invoke(ok, message);
    public static void RaiseReminderDanmaku(string text, int seconds) => ReminderDanmaku?.Invoke(text, seconds);
    public static void RaiseVoiceStateChanged() => RaiseIsolated(VoiceStateChanged, nameof(VoiceStateChanged));
    public static void RaiseScheduleFlash(string summary, int minutes) => ScheduleFlash?.Invoke(summary, minutes);

    public static void RaiseQuickOpenHomework() => QuickOpenHomework?.Invoke();
    public static void RaiseQuickOpenMissing() => QuickOpenMissing?.Invoke();
    public static void RaiseQuickOpenCustomNote() => QuickOpenCustomNote?.Invoke();
    public static void RaiseQuickOpenCountdown() => QuickOpenCountdown?.Invoke();
    public static void RaiseQuickOpenDuty() => QuickOpenDuty?.Invoke();
    public static void RaiseQuickOpenSettings() => QuickOpenSettings?.Invoke();
    public static void RaiseQuickOpenWeek() => QuickOpenWeek?.Invoke();
    public static void RaiseQuickOpenPublish() => QuickOpenPublish?.Invoke();
    public static void RaiseQuickOpenInfoLedger() => QuickOpenInfoLedger?.Invoke();
    public static void RaiseQuickOpenNotice() => QuickOpenNotice?.Invoke();
    public static void RaiseQuickOpenBoard() => QuickOpenBoard?.Invoke();
    public static void RaiseQuickOpenSeatPage() => QuickOpenSeatPage?.Invoke();
    public static void RaiseQuickOpenGradesPage() => QuickOpenGradesPage?.Invoke();
    public static void RaiseQuickToolsStateQuery() => QuickToolsStateQuery?.Invoke();
    public static void RaiseQuickToolsStateChanged(bool noticeOn, bool boardOn)
        => QuickToolsStateChanged?.Invoke(noticeOn, boardOn);
    public static void RaiseQuickActionsChanged() => QuickActionsChanged?.Invoke();
    public static void RaiseQuickCheckUpdate() => QuickCheckUpdate?.Invoke();
    public static void RaiseQuickCheckUpdateDone(bool ok, string message)
        => QuickCheckUpdateDone?.Invoke(ok, message);

    public static void RaiseNoteLockChanged() => RaiseIsolated(NoteLockChanged, nameof(NoteLockChanged));
    public static void RaiseHandwritingBallChanged() => HandwritingBallChanged?.Invoke();
}
