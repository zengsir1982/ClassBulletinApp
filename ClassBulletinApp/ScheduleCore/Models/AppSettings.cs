namespace ScheduleCore.Models;

public class AppSettings
{
    public string SelectedClass { get; set; } = "";
    /// <summary>
    /// 工作台「成绩速览」卡上次看的班级（v1.2 多班切换）——<b>按账号分开</b>（一人一账号）。
    /// <para>键 = 登录账号用户名，值 = 该账号上次点的班。空 = 还没选过，取「最近有考试的任教班」。</para>
    /// <para>★ 与 <see cref="SelectedClass"/>（顶栏显示对象）刻意分开：成绩卡只想看哪班，不影响课表 / 公布栏。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, string> WorkbenchGradeCardClassByUser
    {
        get => _gradeCardClassByUser;
        set => _gradeCardClassByUser = value ?? new();
    }
    private System.Collections.Generic.Dictionary<string, string> _gradeCardClassByUser = new(System.StringComparer.OrdinalIgnoreCase);
    /// <summary>旧版单值字段（v1.2c 之前）；只为反序列化兼容保留，读取时迁到按账号字典，不再写回。</summary>
    public string WorkbenchGradeCardClass { get; set; } = "";
    public string LastImportPath { get; set; } = "";

    /// <summary>
    /// 导出数据包时默认打开的文件夹（空 = 不指定，交给系统 / 上次用过的位置）。
    /// <para>导出成功后会把实际目录记到这里，下次打开导出对话框直接落在这儿。</para>
    /// </summary>
    public string PackageSaveDir { get; set; } = "";

    /// <summary>
    /// 自动备份的根目录（空 = 程序目录下的 <c>backup</c>）。
    /// <para>可以不填绝对路径指向 D 盘或共享盘 —— 程序装在 C 盘、数据想留别处时用得上。
    /// 换目录时旧备份会被搬过去（见 MainWindow.BtnPickBackupDir_Click）。</para>
    /// </summary>
    public string BackupRootDir { get; set; } = "";

    /// <summary>
    /// 备份容量治理策略（null = 按教室机 / 教师机设备预设）。
    /// <para>P0：份数 + 总字节双上限、座位去重、成绩压缩；手动 / 恢复前 / 撤销引用备份始终受保护。</para>
    /// </summary>
    public BackupPolicy? BackupPolicy { get; set; }


    /// <summary>登录用户名（默认 admin）。当 Username 与某个班级名一致时，启动后默认显示该班课表。</summary>
    public string Username { get; set; } = "admin";

    /// <summary>登录密码（默认 000 三位数字，明文字符串存储，仅用于教室展示软件的简易保护）。</summary>
    public string Password { get; set; } = "000";

    /// <summary>电子邮箱（用于「忘记密码」时找回 / 重置，可留空）。</summary>
    public string Email { get; set; } = "";

    /// <summary>手机号码（用于「忘记密码」时找回 / 重置，可留空）。</summary>
    public string Phone { get; set; } = "";

    /// <summary>密保问题（用户中心设置，用于「忘记密码」验证身份；空表示未设置）。</summary>
    public string SecurityQuestion { get; set; } = "";

    /// <summary>密保答案（与 SecurityQuestion 对应，明文存储，仅用于本地找回）。</summary>
    public string SecurityAnswer { get; set; } = "";

    // r8：已删除 LastClearedMonday（"每周一自动清零调代课"的标记）。
    // 调代课改由 LessonOverride.ValidFrom/ValidTo 生效区间自然过期，旧 settings.json
    // 里残留的该字段会被 System.Text.Json 自动忽略，下次保存即消失。


    /// <summary>上次成功登录的用户名（用于登录界面默认记住，下次只需输入密码）。</summary>
    public string LastUsername { get; set; } = "";

    /// <summary>
    /// 是否记住登录账号（下次在登录界面预填用户名）。默认开。
    /// <para>与「记住密码」「自动登录」彼此独立：用户可以只记账号不记密码。</para>
    /// </summary>
    public bool RememberUsername { get; set; } = true;

    /// <summary>
    /// 是否记住登录密码（下次在登录界面预填密码）。默认开（与旧版"记住账号密码"行为一致）。
    /// <para>★ 密码明文保存在本机 settings.json，仅作教室机的简易保护；
    /// 公用电脑建议关闭。关闭时会清空已保存的密码（<see cref="AutoLoginPassword"/>）。</para>
    /// </summary>
    public bool RememberPassword { get; set; } = true;

    /// <summary>
    /// 开机时自动登录（跳过登录界面，默认开）。
    /// <para>需要同时「记住密码」才有凭据；普通身份直接生效，管理员账号还须本机确认过风险
    /// （<see cref="AutoLoginAdminAck"/> = true）才真正自动登录。</para>
    /// <para>关闭后下次启动会回到登录界面，可换账号或改用「游客体验」。</para>
    /// </summary>
    public bool AutoLogin { get; set; } = true;

    /// <summary>
    /// 管理员账号开机自动登录的本机确认标记（v1.7）。
    /// <para>★ 只有用户在登录窗或用户中心看到强提醒并明确选择「是」后才置 true；
    /// 旧配置 / 数据包都不带这个字段（默认 false），因此升级不会让管理员悄悄变成自动登录。</para>
    /// </summary>
    public bool AutoLoginAdminAck { get; set; }

    /// <summary>
    /// 自动登录用的账号名。可以是班主任 / 科任老师 / 电教管理员（学生），
    /// 也可以是管理员（须先在本机确认风险，见 <see cref="AutoLoginAdminAck"/>）。
    /// <para>管理员默认仍不自动登录：教室机如果自动进入管理员，等于"谁坐到电脑前谁是管理员"；
    /// 教师兼管理员本人独占的电脑可由用户自行确认开启。</para>
    /// </summary>
    public string AutoLoginUser { get; set; } = "";

    /// <summary>
    /// 自动登录账号的密码（明文）。
    /// <para>为什么这里存明文：自动登录必须在<b>无人输入</b>的情况下完成，哈希没法反推。
    /// 只有用户勾选「记住密码」的账号会存在这里；管理员账号自动登录同样需要本机风险确认。</para>
    /// </summary>
    public string AutoLoginPassword { get; set; } = "";

    /// <summary>
    /// 课表「显示日」模式：
    /// "Today" = 自动显示今天（默认，调休时改选其他日需切到 Fixed）；
    /// "Fixed" = 固定显示 FixedDisplayDate 这一天（用于调休上课：选某工作日显示其课表）。
    /// </summary>
    public string DisplayDateMode { get; set; } = "Today";

    /// <summary>Fixed 模式下显示的日期 (yyyy-MM-dd)。</summary>
    public string FixedDisplayDate { get; set; } = "";

    /// <summary>
    /// 开学第一周星期一的日期 (yyyy-MM-dd)。留空则回退到 ISO 周奇偶性估算。
    /// 用于把单双周与学校实际教学周对齐。
    /// </summary>
    public string SemesterStartMonday { get; set; } = "";

    /// <summary>
    /// r136：已由人确认过的学期 / 课表版本名称。导入表标题只能给建议值（存 ScheduleFile.TermName），
    /// 与这里比对，不一致就在概览横幅提示「待确认」，避免把机器猜的名字当事实。
    /// </summary>
    public string TermNameConfirmed { get; set; } = "";

    /// <summary>
    /// 一周从星期几开始（0=周日、1=周一 … 6=周六）。默认 <b>周一</b>（r284 拍板）：
    /// 国内习惯周一是工作日第一天。只影响"周视图的列顺序"与"本周是哪 7 天"，
    /// 不影响课表格子的 DayIdx（0=周一..6=周日，数据层永远按周一编号）。
    /// <para>老机器由 <c>Store.UpgradeWeekStartDayDefault</c> 一次性迁移（仅当还停在旧默认 0 时）。</para>
    /// </summary>
    public int WeekStartDay { get; set; } = 1;   // DayOfWeek.Monday

    /// <summary>是否开机自启（写入当前用户 Run 注册表）。</summary>
    public bool AutoStart { get; set; }

    /// <summary>启动时直接进入全屏展示模式。</summary>
    public bool LaunchFullscreen { get; set; }

    /// <summary>启动即进入防误触锁定模式（需配合 LaunchFullscreen 或单独生效）。</summary>
    public bool LaunchLocked { get; set; }

    /// <summary>
    /// 登录后是否把控制面板主窗口打开。
    /// <para><b>默认 <c>false</c>（不打开）</b>：教室机开机就是要那块牌子，控制面板弹出来反而挡住。</para>
    /// <para>★ 安全兜底在 <c>App.OnStartup</c>：如果一个悬浮窗都不会自动显示，仍然把控制面板打开，
    /// 否则用户会看到「点了图标什么也没发生」。</para>
    /// </summary>
    public bool ShowPanelOnStart { get; set; }

    /// <summary>启动后是否自动弹出课表悬浮窗。</summary>
    public bool AutoShowSchedule { get; set; } = true;

    /// <summary>
    /// 启动后是否自动弹出通知悬浮窗（顶部跑马灯通知条）。<b>默认开</b>：
    /// 与「置顶常驻 + 鼠标穿透 + 悬停变透明 + 上课时间自动隐藏」配套，开机即常驻又不挡课堂。
    /// <para>老配置由 <c>Store.UpgradeNotificationShowDefaults</c> 一次性升级；用户手动关掉不会被打回。</para>
    /// </summary>
    public bool AutoShowNotification { get; set; } = true;

    /// <summary>启动后是否自动弹出作业公示悬浮窗（首次安装默认关闭，仅显示悬浮课表与控制面板）。</summary>
    public bool AutoShowHomework { get; set; }

    /// <summary>作业公示便签固定摆放的左上角 X（为空表示未设置，首次弹出时自动定位）。</summary>
    public double? HwWinLeft { get; set; }

    /// <summary>作业公示便签固定摆放的左上角 Y。</summary>
    public double? HwWinTop { get; set; }

    /// <summary>作业公示便签的宽度（为空表示用默认宽度）。</summary>
    public double? HwWinWidth { get; set; }

    /// <summary>作业公示便签的高度。</summary>
    public double? HwWinHeight { get; set; }

    /// <summary>作业公示便签是否置顶显示（默认置于普通层级，仅在点击「置顶」后才置顶）。</summary>
    public bool HwWinTopMost { get; set; }

    /// <summary>启动后是否自动弹出缺交作业名单便签（首次安装默认关闭，仅显示悬浮课表与控制面板）。</summary>
    public bool AutoShowMissing { get; set; }

    /// <summary>
    /// 启动后是否自动弹出「事项列表」便签（通知 / 公告的便签形态）。
    /// <para>★ 默认 <c>true</c>：它才是通知的完整清单，跑马灯只滚最新两条摘要。
    /// 老配置没有这个字段，反序列化后取字段初始值 → 升级后自动出现，符合「通知改便签」的意图。</para>
    /// </summary>
    public bool AutoShowNotice { get; set; } = true;

    /// <summary>
    /// 通知公告便签的配色预设（对应 <c>HomeworkThemes.Presets</c> 的 Key，如 blue / classic / dark）。
    /// <para>r79：原来这个便签的颜色在代码里写死成「清新蓝」，用户没得挑。存在本机设置里、
    /// 不进数据包 —— 同一条通知在不同教室机上可以用各自的便签样式。</para>
    /// </summary>
    public string NoticeNoteTheme { get; set; } = "blue";

    /// <summary>
    /// 通知公告便签的正文字号倍率：0.9 = 小、1.0 = 标准、1.15 = 大。
    /// <para>只缩放便签里「没单独设过字号」的标题/正文，逐条设过格式的仍以格式为准。</para>
    /// </summary>
    public double NoticeNoteScale { get; set; } = 1.0;

    /// <summary>
    /// 通知墓碑（已撤下 / 已过期）保留天数，默认 15，0 = 永不自动物理删除。
    /// <para>★ 从「撤下时间」(<see cref="Notification.DeletedAt"/>) 起算，不是从截止时间起算 ——
    /// 按截止时间算的话，一条过期半年的老数据一上线就被判"到点可删"，等于绕过人工确认。</para>
    /// <para>★ 删除时会同步把 id 写进 <c>notifications_dropped.json</c>，那份白名单才是"永不复活"的
    /// 真正保险：光删数据没用，任何一台晚到的旧变更单都能把它加回来。</para>
    /// </summary>
    public int NoticeTombstoneKeepDays { get; set; } = 15;

    /// <summary>
    /// 管理员下发的一刀切清理口径（yyyy-MM-dd，留空 = 不清理）：
    /// 截止时间早于这一天的通知在教室机上直接删除并记入 dropped 白名单。
    /// <para>只由「设置下发」写入，随 PackageSettings.NoticeCleanupIncluded 一起下发。</para>
    /// </summary>
    public string NoticePurgeBefore { get; set; } = "";

    // ---------- 贴桌面（DeskPin，r249）----------
    // ★ 这一组只改窗口层级 / 扩展样式 / 矩形，不进入同步包、不下发到教室机：
    //   它会改变本机窗口能否被点到，属于"现场展示方式"，不是教学内容。

    /// <summary>是否处于「贴桌面」形态。</summary>
    public bool DeskPinEnabled { get; set; }

    /// <summary>程序启动即进入贴桌面（教室机开机自启用）。</summary>
    public bool DeskPinAutoStart { get; set; }

    /// <summary>教室机是否已经就「要不要贴桌面」问过一次。
    /// <para>问过之后无论同意 / 拒绝都置 true，以后开机不再打扰；办公室机永远不问（默认关）。
    /// 用户仍可随时从托盘菜单或「显示设置 → 贴桌面」手动开关。</para></summary>
    public bool DeskPinAsked { get; set; }

    /// <summary>层级：<c>aboveIcons</c> = 图标之上（置底常驻，本版唯一实现）；belowIcons 预留给第二期。</summary>
    public string DeskPinLayer { get; set; } = "aboveIcons";

    /// <summary>覆盖范围：<c>workArea</c> = 工作区让出任务栏，<c>primary</c> = 只铺主屏。</summary>
    public string DeskPinArea { get; set; } = "workArea";

    /// <summary>自动测量桌面图标区并让出空白（办公室机友好；教室机可关掉整屏铺）。</summary>
    public bool DeskPinAvoidIcons { get; set; } = true;

    /// <summary>
    /// 图标避让宽度的手动覆盖值（DIP）。0 = 自动测量桌面图标真实右边界；
    /// &gt; 0 = 直接用这个值（自动测量不准 / 第三方桌面软件改了图标布局时用）。
    /// </summary>
    public double DeskPinIconReserveDip { get; set; }


    /// <summary>进入贴桌面时顺带开启防误触锁定。</summary>
    public bool DeskPinLockOnEnter { get; set; } = true;

    /// <summary>
    /// 从「解锁态」浮起编辑、30 秒无操作沉回时，是否自动重新上锁。
    /// <para>★ 只管解锁态那一路：本来就是锁定挂起的编辑，沉回时本来就恢复锁定。</para>
    /// <para>★ 三态：<see cref="DeskPinRelockOnIdleSet"/> 为 false 时按机型默认（教室机开、办公室机关），
    /// 与 <c>DeskPinCollapseChrome</c> 同一套约定。</para>
    /// </summary>
    public bool DeskPinRelockOnIdle { get; set; }

    /// <summary>用户是否在设置页动过「沉回时自动锁定」（false = 按机型默认）。</summary>
    public bool DeskPinRelockOnIdleSet { get; set; }

    /// <summary>
    /// 锁定态下右下角入口的解锁方式（二选一，用户拍板：默认长按进度环，确认条默认关）。
    /// <list type="bullet">
    /// <item><c>"hold"</c>——按住约 1 秒，按钮外圈转一圈进度环，满了直接解锁并浮起编辑；轻点不动作，只让环涨一点再退回（当作「要按住」的提示）。</item>
    /// <item><c>"confirm"</c>——点一下在按钮上方弹确认条「解锁并进入编辑？[解锁][取消]」，再点「解锁」。</item>
    /// </list>
    /// 空值/未知值一律按 <c>"hold"</c> 处理（老用户的 settings.json 里没有这个键）。
    /// </summary>
    public string DeskPinUnlockMode { get; set; } = "hold";

    /// <summary>
    /// r258：贴桌面「操作坞」离窗口右边缘的距离（DIP）。null = 默认 12。
    /// <para>★ 操作坞 = 右下角那枚铅笔/挂锁按钮 + 套着它的解锁进度环 + 按钮上方的确认条
    /// + 编辑态的「锁定并沉回」胶囊。它们共用一个锚点，拖其中一个，四个一起走。</para>
    /// <para>★ 为什么记「离右/下边缘」而不是绝对坐标：窗口进贴桌面会铺满工作区，
    /// 换分辨率 / 改缩放后仍然是同一个角，不会跑到屏幕外。</para>
    /// </summary>
    public double? DeskPinDockRight { get; set; }

    /// <summary>贴桌面「操作坞」离窗口下边缘的距离（DIP）。null = 默认 12。</summary>
    public double? DeskPinDockBottom { get; set; }

    /// <summary>Win+D / 显示桌面之后自动把窗口恢复到桌面底层。</summary>
    public bool DeskPinRestoreOnShowDesktop { get; set; } = true;

    /// <summary>贴桌面时鼠标穿透（点得到桌面图标）。</summary>
    public bool DeskPinPassthrough { get; set; } = true;

    /// <summary>
    /// 贴桌面时收起外壳（侧栏 / 顶栏 / 二级条 / 底栏），只留顶部一条 24px：班名 · 提示 · 编辑/退出。
    /// <para>★ 与 <see cref="DeskPinCollapseChromeSet"/> 配对用：本字段单独为 false 时可能是"用户没动过"，
    /// 也可能是"用户明确关掉"，所以另存一个"动过没有"的标记。</para>
    /// </summary>
    public bool DeskPinCollapseChrome { get; set; }

    /// <summary>
    /// 用户是否在设置里动过「贴桌面收起外壳」。false = 按机型默认：
    /// <b>教室机开、其他机关</b>（教室机显示的是班级工作台，侧栏对它没用；教师机的侧栏是主入口）。
    /// </summary>
    public bool DeskPinCollapseChromeSet { get; set; }

    /// <summary>
    /// r3xx（C）：主导航侧栏默认是 56px 图标窄栏；true = 钉住展开（152px 浮层保持打开）。
    /// <para>★ 默认 false：不占常态空间；悬停可临时展开，松手自动收起。</para>
    /// </summary>
    public bool NavRailPinned { get; set; }

    /// <summary>
    /// r270：贴桌面展示态把顶栏整条让给「通知公告」跑马灯（最新两条 + 另有 N 条）。
    /// <para>关掉就退回旧形态：顶栏仍是「身份名 | 当前标签」，页面顶部由页头自己交代。</para>
    /// <para>★ 默认开：展示态那一态的顶栏本来只剩一条空白，空着不如播最新通知。</para>
    /// </summary>
    public bool DeskPinTopAnnounce { get; set; } = true;

    /// <summary>
    /// r270：顶栏公告字幕的字号。0 = 自动（按顶栏高度 0.55 倍算，40 高 → 约 22 号）。
    /// <para>★ 手设值再大也会按 0.62 倍高度压回：那条带子只有 40 高，24 号字再加行距就顶到边了。</para>
    /// </summary>
    public int DeskPinAnnounceFontSize { get; set; }

    /// <summary>
    /// r270：顶栏公告字幕的文字色（#RRGGBB）。空 = 跟顶栏墨色（<c>TitleBarInkBrush</c>），换主题会自动跟着走。
    /// <para>★ 只在设了值时才写本地值，否则动态资源一断，换主题那条公告就不跟着变了。</para>
    /// </summary>
    public string DeskPinAnnounceColor { get; set; } = "";

    /// <summary>缺交作业名单便签固定摆放的左上角 X（为空表示未设置，首次弹出时自动定位）。</summary>
    public double? MsWinLeft { get; set; }

    /// <summary>缺交作业名单便签固定摆放的左上角 Y。</summary>
    public double? MsWinTop { get; set; }

    /// <summary>缺交作业名单便签的宽度。</summary>
    public double? MsWinWidth { get; set; }

    /// <summary>缺交作业名单便签的高度。</summary>
    public double? MsWinHeight { get; set; }

    /// <summary>缺交作业名单便签是否置顶显示（默认置于普通层级）。</summary>
    public bool MsWinTopMost { get; set; }

    /// <summary>启动后是否自动弹出教师个人课表悬浮窗。</summary>
    public bool AutoShowTeacher { get; set; }

    /// <summary>
    /// 桌面有窗口最大化时，自动隐藏课表与通知悬浮窗，避免遮挡正在使用的程序（不影响操作）。
    /// 仅在“最大化窗口存在”时隐藏；窗口恢复/关闭后自动重新显示。
    /// </summary>
    public bool AutoHideOnMaxWindow { get; set; }

    /// <summary>
    /// 触摸屏：手指点输入框时自动弹出系统触摸键盘（默认开）。
    /// <para>教室一体机通常没有实体键盘，没有这一项就只能看见光标闪。</para>
    /// <para>只在 <b>触摸</b> 触发时弹出，鼠标点击不弹，避免接着鼠标办公时被键盘挡住。</para>
    /// <para>关闭后仍可手动点托盘/设置里的「触摸键盘」按钮调出。</para>
    /// </summary>
    public bool TouchKeyboardAutoShow { get; set; } = true;

    /// <summary>
    /// 是否显示「手写输入」悬浮球（<b>默认关</b>）。
    /// <para><b>为什么默认关：</b>球是常驻在屏幕上的一个小圆，对用鼠标的教室机是干扰；
    /// 而且不是每台教室机都装了手写识别组件。需要的人从「显示设置」勾一下、
    /// 或任务栏图标右键菜单里打开，位置会被记住。</para>
    /// <para><b>为什么要有悬浮球：</b>手写按钮原本只加在作业 / 缺交两个编辑窗里，倒计时、值日、
    /// 通知、用户中心这些有输入框的地方都没有入口。与其给每个窗口各加一颗按钮
    /// （漏一个就是一句「这里为什么不能手写」），不如给一个全局常驻的小球，一次做好处处可用。</para>
    /// <para>球可以在屏幕上拖动、位置会记住；点一下弹出手写面板，写完点候选字直接插回
    /// 「最后一次点过的输入框」。设为桌面背景时自动隐藏。</para>
    /// </summary>
    public bool ShowHandwritingBall { get; set; } = false;

    /// <summary>手写悬浮球左上角 X（DIP 屏幕坐标）。为空 = 用默认位置（主屏右下角）。</summary>
    public double? HandBallLeft { get; set; }

    /// <summary>手写悬浮球左上角 Y（DIP 屏幕坐标）。</summary>
    public double? HandBallTop { get; set; }

    // ── r335 课堂浮层（课堂模式座位表 / 成绩中心，盖在 PPT 上） ─────────────────────

    /// <summary>
    /// 课堂浮层的全局热键（默认 <c>Ctrl+Alt+S</c>）。存规范串，如 <c>Ctrl+Alt+S</c> / <c>Ctrl+Shift+F9</c>。
    /// <para>★ 与播报打断 <c>Ctrl+M</c> / <c>Ctrl+Shift+M</c>、贴桌面 <c>Ctrl+Alt+E/D</c> 分开，改键时会校验冲突。</para>
    /// </summary>
    public string ClassroomOverlayHotkey { get; set; } = "Ctrl+Alt+S";

    /// <summary>是否启用课堂浮层的全局热键（默认开）。关掉后还有右下把手与悬浮课表「座位 / 成绩」胶囊。</summary>
    public bool ClassroomOverlayHotkeyEnabled { get; set; } = true;

    /// <summary>r336 旧开关（保留兼容）：是否显示右下贴边的「课堂」把手。新配置请读写 <see cref="ClassroomHandleMode"/>。</summary>
    public bool ShowClassroomHandle { get; set; } = true;

    /// <summary>
    /// r337 右下「课堂」把手显示方式：<c>always</c>（默认，常驻）/ <c>external</c>（仅打开其它窗口时显示）/ <c>off</c>（关闭）。
    /// <para>空串 = 老配置没写过该键：读取时按 <see cref="ShowClassroomHandle"/> 迁移（false → off，true → always）。</para>
    /// </summary>
    public string ClassroomHandleMode { get; set; } = "";

    /// <summary>课堂浮层把手左上角 X（DIP 屏幕坐标）。为空 = 默认位置（工作区右下贴边、底距 104）。</summary>
    public double? OverlayHandleLeft { get; set; }

    /// <summary>课堂浮层把手左上角 Y（DIP 屏幕坐标）。</summary>
    public double? OverlayHandleTop { get; set; }

    /// <summary>课堂浮层上次停留的段：seat / attendance / review / grades（热键与把手唤出时用）。</summary>
    public string ClassroomOverlayLastTab { get; set; } = "attendance";

    /// <summary>当前选中的教师（用于教师个人课表）。</summary>
    public string SelectedTeacher { get; set; } = "";

    /// <summary>
    /// 悬浮课表当前显示的对象类型：
    /// "Class" = 显示某个班级的课表（默认）；
    /// "Teacher" = 显示某位教师的个人课表。
    /// 悬浮课表标题双击、控制面板顶栏的班级 / 教师下拉都会更新此值。
    /// </summary>
    public string ScheduleKind { get; set; } = "Class";

    /// <summary>
    /// 课表数据源：
    /// "ErYi" = 从二一排课抓包落盘的 JSON 缓存读取（默认，主通道）；
    /// "Excel" = 走现有 ScheduleImporter 手动 Excel 导入（兜底）。
    /// 任一档失败都会在启动逻辑里回退到另一档，避免展示空白。
    /// </summary>
    public string ScheduleSource { get; set; } = "ErYi";

    /// <summary>二一缓存目录（project-list / grade-tree-* / class-lectures-* / substitute-list-* 所在目录）。
    /// 留空则默认使用 AppData 下的 "eryi" 子目录。</summary>
    public string ErYiDataDir { get; set; } = "";

    /// <summary>二一实时拉取的登录态 Cookie（仅 FetchLive 用）。默认空 = 关闭实时拉取，走缓存/Excel。</summary>
    public string ErYiCookie { get; set; } = "";

    /// <summary>二一排课 API 基址（默认 https://paike.21cnjy.com/query）。</summary>
    public string ErYiBaseUrl { get; set; } = "https://paike.21cnjy.com/query";

    /// <summary>应用作业公示栏壁纸前系统原有壁纸路径，用于「清除」时恢复。</summary>
    public string SavedWallpaper { get; set; } = "";

    /// <summary>上下课提醒设置（课前 / 上课 / 下课 / 放学弹窗提示）。</summary>
    public ReminderSettings Reminder { get; set; } = new();

    /// <summary>桌面背面（当天课表 / 作业公示合成壁纸）设置。</summary>
    public BackdropSettings Backdrop { get; set; } = new();

    /// <summary>
    /// 已提示过「升级说明」的程序版本（如 <c>1.0.2.0</c>）。与当前版本不同则启动时提示一次，
    /// 提示后写入当前版本，同版本不再打扰。空 = 从未提示过。
    /// </summary>
    public string UpgradeNoticeShownFor { get; set; } = "";

    /// <summary>
    /// 【已停用，保留仅为兼容旧设置文件】上次自动检查「程序自身新版本」的时间。
    /// 自动检查已取消，改为纯手动「关于 → 检查更新」；新版本不再写这个字段。
    /// </summary>
    public string LastAppUpdateCheckAt { get; set; } = "";

    /// <summary>
    /// 【已停用，保留仅为兼容旧设置文件】旧版「不再提醒此版本」记录的 Release tag。
    /// 提示窗已取消该按钮，且只由手动检查触发，新版本不再写这个字段。
    /// </summary>
    public string AppUpdateNoticeShownFor { get; set; } = "";

    /// <summary>
    /// 旧调课记录被自动归入"各自所在周"的时间（yyyy-MM-dd HH:mm）。空 = 从未发生迁移。
    /// 用于升级提示里说明"你原来的调课记录已经被限定到具体某几天"。
    /// </summary>
    public string OverridesMigratedAt { get; set; } = "";

    /// <summary>
    /// 「课表变化提醒」默认值的升级代次：0 = 还没升过；1 = 已按"全屏大字 / 15 秒 / 语音关"升过；
    /// 2 = 再把语音改回默认开。
    /// <para>只用来保证每次调整只做一次 —— 否则用户手动改回小窗后，下次启动又被打回全屏。</para>
    /// </summary>
    public int ReminderDefaultsRev { get; set; }

    /// <summary>
    /// 「悬浮课表 / 通知条常驻显示透明度」默认值升级代次：0 = 还没升过；1 = 已把旧默认 0.55 改为不透明。
    /// 只用来保证这次调整只生效一次，用户之后手动调低不会被打回。
    /// </summary>
    public int OverlayOpacityDefaultsRev { get; set; }

    /// <summary>
    /// 「通知条默认置顶常驻 + 鼠标穿透 + 悬停变透明」升级代次：
    /// 0 = 还没升过；1 = 已把老配置的通知条一次性改成这套默认。
    /// <para>★ 与 <see cref="OverlayOpacityDefaultsRev"/> 分开记：那个只动透明度，
    /// 这个动的是「置顶 / 穿透 / 悬停淡出」三件行为，各升各的，互不干扰。</para>
    /// </summary>
    public int NotificationOverlayRev { get; set; }

    /// <summary>
    /// 「通知条开机默认显示 + 上课时间自动隐藏」升级代次：0 = 未升过；1 = 已把老配置一次性改成这套默认。
    /// <para>★ 与 <see cref="NotificationOverlayRev"/> 分开记：那个只动「置顶 / 穿透 / 悬停淡出」，
    /// 这个动的是「开机自动显示」与「上课自动隐藏」，各升各的，互不干扰。</para>
    /// </summary>
    public int NotificationShowDefaultsRev { get; set; }

    /// <summary>
    /// 「通知条字号默认 28 → 24」升级代次：0 = 未升过；1 = 已把还停在老默认 28 的机器改成 24。
    /// <para>★ 只动「还停在 28」的机器：调成别的数字说明是老师的真实选择，不碰。</para>
    /// </summary>
    public int NotificationFontSizeRev { get; set; }

    /// <summary>
    /// 「作业 / 缺交条目稳定 Id」落盘迁移代次：0 = 未做过；1 = 已备份并把带 Id 的数据写回磁盘。
    /// <para>★ 读盘时始终会在内存里补齐确定性 Id（两端同数据必然得到同一 Id），
    /// 所以这个代次只用来控制「显式落盘迁移 + 迁移前自动备份」不要重复做。</para>
    /// </summary>
    public int BoardMigrationRev { get; set; }

    /// <summary>界面主题配色方案名称（见 ThemeManager 预设）。</summary>
    public string Theme { get; set; } = "ClassicBlue";

    /// <summary>
    /// 全局玻璃底色效果是否开启。<b>默认关闭</b>：教室一体机 / 远程会话零额外开销，
    /// 老用户升级后界面一个像素都不变，想要的人自己去「布局与显示设置」打开。
    /// </summary>
    public bool GlassEnabled { get; set; }

    /// <summary>
    /// 玻璃通透度（0~65，0 = 完全实色即现状，65 = 最透，默认 45）。
    /// <para>★ 只改悬浮窗根 Border 底色的 alpha，<b>文字与按钮始终 100% 不透明</b>；
    /// 与 <see cref="PanelLayout.Opacity"/> / <c>OverlayOpacity</c> 的「整窗透明度」是两回事，互不干扰。</para>
    /// </summary>
    public double GlassOpacity { get; set; } = 45;

    /// <summary>玻璃默认值升级代次：0 = 未升级；1 = 已规范过通透度越界值。</summary>
    public int GlassDefaultsRev { get; set; }

    /// <summary>
    /// r74：<b>悬浮窗</b>（悬浮课表 / 各便签 / 通知条 …，即所有 <c>IGlassSurface</c>）是否用玻璃。
    /// <para>与普通窗口的 <see cref="GlassAllWindows"/> <b>分开开关、分开通透度</b>：
    /// 便签只占一小块，透一点好看；主窗内容多，往往想更实。总闸仍是 <see cref="GlassEnabled"/>。</para>
    /// <para>老 settings.json 没有这个字段，反序列化会保留这里的 true，不需要 Rev 迁移。</para>
    /// </summary>
    public bool GlassFloatEnabled { get; set; } = true;

    /// <summary>
    /// r74：<b>普通窗口</b>（主窗 / 设置 / 编辑窗 / 向导 …，即 <c>GlassChrome</c> 接管的分层窗）的玻璃通透度。
    /// <para>0~65，0 = 完全实色；与悬浮窗的 <see cref="GlassOpacity"/> 完全独立。
    /// 首次升级由 <c>Store.UpgradeGlassSplit</c> 把老的通透度复制过来，老用户观感不变。</para>
    /// </summary>
    public double GlassChromeOpacity { get; set; } = 45;

    /// <summary>
    /// r74「悬浮窗 / 普通窗口通透度拆分」迁移代次：0 = 未迁移；1 = 已把老的
    /// <see cref="GlassOpacity"/> 复制到 <see cref="GlassChromeOpacity"/>。
    /// </summary>
    public int GlassSplitRev { get; set; }

    /// <summary>
    /// r73：普通窗口（主窗 / 设置 / 编辑 / 向导等）是否也走系统级毛玻璃。
    /// <para>默认开 —— 打开 <see cref="GlassEnabled"/> 总闸后就是「真·全局玻璃」。
    /// 老 settings.json 没有这个字段，反序列化会保留这里的 true，不需要 Rev 迁移；
    /// 觉得卡或远程桌面效果不对，可在「布局与显示设置」里单独关掉，不影响悬浮窗。</para>
    /// </summary>
    public bool GlassAllWindows { get; set; } = true;

    /// <summary>
    /// r73：普通窗口用哪种玻璃实现：auto（按系统版本自动）/ acrylic / mica / frosted（磨砂面板回退）。
    /// <para>auto 在 Win11 22H2+ 走 DWM 亚克力、Win10 1809+ 走 AcrylicBlurBehind、更老的系统自动磨砂。</para>
    /// </summary>
    public string GlassBackdropMode { get; set; } = "auto";

    /// <summary>悬浮课表底部的常用软件 / 文件夹快捷入口。</summary>
    public System.Collections.Generic.List<QuickLaunchItem> QuickLaunchers { get; set; } = new();

    /// <summary>常用快捷是否仅显示图标（不显示文字，更节省空间）。</summary>
    public bool QlIconOnly { get; set; }

    /// <summary>常用快捷图标大小（逻辑像素，16~48）。</summary>
    public double QlIconSize { get; set; } = 28;

    /// <summary>
    /// 悬浮课表底部内置快捷（作业 / 缺交 / 便签 / 倒计时 / 值日 / 设置）胶囊的字号（逻辑像素）。
    /// <para>0 = 自动：跟着悬浮课表宽度挑档（窄窗收小，宽窗放大），见 QuickActionStyle。</para>
    /// <para><b>六个胶囊共用这一个值</b>：它们是一整排，大小不一致会一眼看出「后加的三个没跟上」。</para>
    /// </summary>
    public double QaBuiltinFontSize { get; set; }

    /// <summary>
    /// 内置快捷胶囊「显示哪几个」的配置，<b>按角色分别保存</b>：键 = 角色（admin / teacher / subject / student），
    /// 值 = 动作键（hw / missing / note / countdown / duty / settings / info / publish / week）→ 是否显示。
    /// <para>某角色没有条目 = 用该角色的出厂默认（电教管理员：作业 / 缺交 / 便签 / 倒数 / 值日 / 信息；
    /// 老师与管理员：发布 / 便签 / 周课 / 倒数 / 设置 / 信息）。</para>
    /// <para>★ 按角色分开存：同一台机器上电教管理员和班主任都会登录，
    /// 老师把「作业」关掉不该让第二天的电教管理员也找不到它。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<string, bool>>
        QaVisibleByRole { get; set; } = new();

    /// <summary>
    /// 消息台账的显示保留天数（默认 7 天，0 = 永久全部显示）。
    /// <para>★ 只决定台账窗口「默认显示哪一段」：记录不会自动删除，未处理的收件箱也永远显示。
    /// 真要删除必须人工点台账里的「清除台账…」（见 BoardSyncService.ClearLedger）。</para>
    /// </summary>
    public int BoardSyncLedgerKeepDays { get; set; } = 7;

    /// <summary>
    /// 悬浮课表 / 桌面背景是否把单双周里「不是本周」的那节课也一起显示（灰色弱化）。
    /// <para><b>默认 false = 只显示本周实际要上的课。</b>同一格单双周两门课时，旧行为是把两周的课
    /// 上下都列出来、非本周那节显示成灰色 —— 信息全，但一屏里一半是灰字，看着乱。
    /// 只有真的需要「下周还是这门吗」时才去勾选。</para>
    /// <para>只影响显示，不影响调代课、上课提醒、变化检测（那些仍按完整数据算）。</para>
    /// </summary>
    public bool ShowAlternateWeekLessons { get; set; }

    /// <summary>
    /// 悬浮课表的触屏滚动方式：true = 双指上下划动滚动（默认），false = 单指拖动滚动。
    /// <para><b>为什么默认双指：</b>单指被「拖动卡片交换两节课」占用了。只要
    /// <c>ScrollViewer.PanningMode</c> 不是 None，触摸一按下就被它捕获并标记为已处理，
    /// WPF 不再把触摸提升成鼠标事件 —— 手指永远拖不动课程卡。改成双指后单指彻底交还给
    /// 拖动 / 长按 / 点击，双指滚动自己实现。</para>
    /// <para><b>为什么要留开关：</b>老式一体机（红外交互框、早期电阻屏）可能只上报单点触摸，
    /// 双指根本没有第二根手指，那就只能切回单指滚动 —— 代价是手指无法拖动换节（鼠标可以）。</para>
    /// </summary>
    public bool TwoFingerScroll { get; set; } = true;

    /// <summary>
    /// 上一次在悬浮课表点「更新课表」是否失败。
    /// <para>失败原因不放在按钮上（按钮始终是「更新课表」，随时可以重试），而是由悬浮课表状态栏
    /// 用红字滚动提示；红字一直留到下一次更新成功（或数据已被自动更新刷新）才消失。
    /// 存在设置里，所以关掉再打开悬浮课表也还看得见。</para>
    /// </summary>
    public bool QaUpdateFailed { get; set; }

    /// <summary>「更新课表」失败的那次时刻（yyyy-MM-dd HH:mm:ss），用于判断之后是否已经更新成功。</summary>
    public string QaUpdateFailedAt { get; set; } = "";

    /// <summary>上一次「更新课表」失败的原因（单行文本），状态栏红字提示用；成功时清空。</summary>
    public string QaUpdateFailedMessage { get; set; } = "";

    /// <summary>
    /// 悬浮课表日期右侧的实时时钟显示方式：0 = 不显示，1 = 时:分，2 = 时:分:秒。默认不显示。
    /// <para>时钟每秒刷新，字号比日期小一号、颜色略淡，与日期同一行右对齐，不额外占高度。</para>
    /// </summary>
    public int ScheduleClockMode { get; set; }

    /// <summary>
    /// 各便签悬浮窗的位置 / 大小 / 置顶 / 锁定，键 = <c>countdown</c>（倒计时）/ <c>duty</c>（值日生）。
    /// <para>用字典而不是逐个加字段：以后再加便签只需新增一个键，AppSettings 不会越来越长。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, NoteWindowPlacement> NoteWindows { get; set; } = new();

    /// <summary>
    /// 桌面涂鸦板（可多块）的配置：位置 / 尺寸 / 主题 / 用途 / 手动便签。
    /// <para>★ 只存本机，绝不进班级同步包 —— 板上是老师随手写的东西，
    /// 跟「通知 / 作业」那种正式发布内容不是一回事。</para>
    /// <para>手写笔迹不在这里，按板 Id 单独存 ISF 文件（见 DoodleBoardService.InkPath）。</para>
    /// </summary>
    public System.Collections.Generic.List<DoodleBoardConfig> DoodleBoards { get; set; } = new();

    /// <summary>取某个便签窗口的摆放设置；没有就补一个默认对象（由调用方决定何时保存）。</summary>
    public NoteWindowPlacement PlacementOf(string key)
    {
        NoteWindows ??= new System.Collections.Generic.Dictionary<string, NoteWindowPlacement>();
        if (!NoteWindows.TryGetValue(key, out var p) || p == null)
        {
            p = new NoteWindowPlacement();
            NoteWindows[key] = p;
        }
        return p;
    }

    /// <summary>作业公示便签是否被锁定（锁定后不能移动 / 缩放 / 编辑，防误操作）。</summary>
    public bool HwWinLocked { get; set; }

    /// <summary>缺交作业名单便签是否被锁定。</summary>
    public bool MsWinLocked { get; set; }

    /// <summary>用户自建的自定义便签（教师寄语、通知等自由内容），可同时存在多张。</summary>
    public System.Collections.Generic.List<CustomNote> CustomNotes { get; set; } = new();

    /// <summary>课表悬浮窗布局（位置 / 大小 / 透明度 / 置顶 / 穿透 / 靠边）。</summary>
    public PanelLayout ScheduleLayout { get; set; } = new()
    {
        Anchor = "Right",
        Width = 420,
        Height = 760,
        Opacity = 0.96,
        OverlayOpacity = 1.0,
        TopMost = false,
        ClickThrough = false,
        AutoHide = false,
        AutoHideDuringClass = false
    };

    /// <summary>
    /// 悬浮课表是否处于「板书模式」（左边多一块手写区）。
    /// <para>★ 只记开关与手写区宽度，不记日期 —— 每次打开都从今天开始写，
    /// 昨天写了什么交给日期翻页去看。</para>
    /// </summary>
    public bool ScheduleHandMode { get; set; }

    /// <summary>手写区宽度（DIP）；null = 用默认 420。</summary>
    public double? ScheduleHandWidth { get; set; }

    /// <summary>
    /// 板书书写区底色档位（r145）：paper / white / cream / mint / sky / green / slate。
    /// <para>★ 本机观感，不进数据包、不下发：教室机的灯和屏幕各不相同，底色纯看现场。</para>
    /// </summary>
    public string ScheduleHandTheme { get; set; } = "paper";

    /// <summary>
    /// 板书笔色（#RRGGBB）。空 = 跟着底色档位的默认笔色走。
    /// <para>存它是因为老师往往固定用一支笔（红笔批注 / 白笔写深色板），
    /// 每次启动都回到黑色等于每次都要重选一遍。</para>
    /// </summary>
    public string ScheduleHandPenColor { get; set; } = "";

    /// <summary>
    /// 启动时是否自动打开上次没关的黑板。
    /// <para>默认 true（保持老行为）。关掉之后每次启动黑板都是关的，
    /// 要在控制面板「显示设置 → 黑板」里点一下「黑板：开」才出来 —— 给「平时不用黑板」的班用。</para>
    /// </summary>
    public bool DoodleRestoreOnStart { get; set; } = true;

    /// <summary>
    /// 启动时把黑板先收成一条板名条（不铺开占地方）。
    /// <para>只影响启动那一瞬间；用户点「展开」后照常记进各自的板配置。</para>
    /// </summary>
    public bool DoodleStartCollapsed { get; set; }

    /// <summary>
    /// 通知悬浮窗布局（顶部 / 底部字幕条）。
    /// <para>★ 出厂默认是<b>置顶常驻 + 鼠标穿透 + 鼠标移上去变透明 + 上课时间自动隐藏</b>：
    /// 通知条本来就是纯展示，常驻最前让全班随时看得见，穿透让下面的课件照常点，
    /// 老师把鼠标移过去时它自己让开（透明），上课期间自动缩到边沿、下课再回来。
    /// 老配置由 <c>Store.UpgradeNotificationOverlayDefaults</c> 与
    /// <c>Store.UpgradeNotificationShowDefaults</c> 分两次一次性升级（各记各的代次）。</para>
    /// </summary>
    public PanelLayout NotificationLayout { get; set; } = new()
    {
        Anchor = "Top",
        Width = 980,
        Height = 60,
        Opacity = 0.96,
        OverlayOpacity = 1.0,
        TopMost = true,
        ClickThrough = true,
        HoverFade = true,
        AutoHide = false,
        AutoHideDuringClass = true,
        FullWidth = false,
        HAnchor = "Center",
        FontSize = 24,
        MarqueeSpeed = 120
    };

    // ==================== 自动更新（离线版分发） ====================

    /// <summary>是否启用"定时检查数据包更新"。</summary>
    public bool AutoUpdateEnabled { get; set; }

    /// <summary>
    /// 数据源类型：<c>"Off"</c> / <c>"Folder"</c>（共享文件夹或 U 盘）/ <c>"Ftp"</c>。
    /// </summary>
    public string UpdateSourceKind { get; set; } = "Off";

    /// <summary>共享文件夹路径，如 <c>\\server\课表</c> 或 <c>F:\课表</c>（U 盘）。</summary>
    public string UpdateFolderPath { get; set; } = "";

    /// <summary>FTP 根地址，如 <c>ftp://10.0.0.5/schedule/</c>（末尾带斜杠）。</summary>
    public string UpdateFtpUrl { get; set; } = "";
    public string UpdateFtpUser { get; set; } = "";
    public string UpdateFtpPassword { get; set; } = "";

    /// <summary>
    /// 检查间隔的合法下限（分钟）。设置界面、运行期定时器、状态行文案**必须共用这一份**，
    /// 否则会出现"设置窗写 3、实际按 5 跑"这种静默改写（r9 修过一次，别再写成两处字面量）。
    /// </summary>
    public const int MinUpdateIntervalMinutes = 5;

    /// <summary>检查间隔的合法上限（分钟）。</summary>
    public const int MaxUpdateIntervalMinutes = 720;

    // ==================== 班级内容同步（二期：结构化变更单摆渡） ====================

    /// <summary>是否启用「办公室教师机 ⇄ 教室机」班级内容同步。默认关，老配置升级后行为不变。</summary>
    public bool BoardSyncEnabled { get; set; }

    /// <summary>
    /// 摆渡根目录。留空 = 跟随上面的自动更新数据源（共享目录 / FTP 根）。
    /// 想和发布包分开放时，可单独填另一个 UNC 路径或 ftp:// 地址。
    /// </summary>
    public string BoardSyncRoot { get; set; } = "";

    /// <summary>
    /// 本机唯一设备标识：消息 / 回执文件名都带它，保证「每台设备只写自己独占的文件」。
    /// 首次启用时生成一次并落盘；两端各自独立，绝不相同。
    /// </summary>
    public string BoardSyncActorId { get; set; } = "";

    /// <summary>轮询摆渡目录的间隔（秒）。默认 60，下限 15，避免给共享盘/FTP 造成登录压力。</summary>
    public int BoardSyncPollSeconds { get; set; } = 60;

    /// <summary>
    /// 教师机是否参与<b>定时</b>轮询摆渡目录（默认开，保持现状）。
    /// <para>★ 只影响教师机：教室机恒轮询，与本项无关。教师机跑定时 Pull 只是为了收回执推进状态，
    /// 几百台规模下这笔 FTP 登录开销很大。关掉后仍可手动拉取——发布成功后的本机检查、
    /// 「信息管理 → 立即检查」、台账窗口的刷新都不受本项限制，消息照发、回执照收。</para>
    /// <para>★ 这是可下发的运维开关（随包通道不带，只走独立下发通道），便于灰度与回滚。</para>
    /// </summary>
    public bool BoardSyncTeacherPolling { get; set; } = true;

    /// <summary>有新变更单时在课间弹提示窗；上课期间静默入档，绝不打断课堂。</summary>
    public bool BoardSyncPopupDuringBreak { get; set; } = true;

    /// <summary>
    /// 允许「课间全屏提醒」：教师机发布时可以勾选「让全班当场注意到」，
    /// 教室机收到这种变更单后，在课间 / 放学后弹一次整屏大字卡片（上课时间绝不打断课堂）。
    /// <para>默认开 —— 发不发由发送方逐条决定；教室机这边只是想整体关掉强提醒时才关。</para>
    /// </summary>
    public bool BoardSyncFullScreenReminder { get; set; } = true;

    /// <summary>
    /// 教室机收到「带语音提醒」的变更单后是否朗读（音色 / 语速 / 音量沿用「提醒设置」里那套）。
    /// <para>默认开 —— 发不发由发送方逐条决定（发布窗里的「🔊 语音提醒」），
    /// 教室机只想整体静音时才关这个开关。</para>
    /// <para>★ 与 <see cref="ReminderSettings.VoiceEnabled"/> 分开：上下课提醒的语音开关
    /// 不该顺手决定班级信息要不要念出来，否则「关了上下课语音 → 通知也不念」很难查。</para>
    /// </summary>
    public bool BoardSyncVoiceReminder { get; set; } = true;

    // ================= 播报打断（r264） =================
    // ★ 一次播报可能长达一两分钟（课间把上课期间攒下的变更单一次念完），而旧的打断入口
    //   全在「不显眼的角落」（悬浮课表小按钮 / 托盘右键 / 主窗 Ctrl+M）。
    //   这一组控制「播报时能不能就地按停」，以及静音的时长与权限。

    /// <summary>
    /// 播报时在屏幕顶部居中显示一条「正在播报」小条，点它立刻停声、长按静音到下课。
    /// <para>默认开。关掉后仍可用托盘「停止播报」/ <c>Ctrl+M</c> 打断，只是不再有就地入口。</para>
    /// </summary>
    public bool VoiceBarEnabled { get; set; } = true;

    /// <summary>
    /// 允许本机按「静音到下课」（长按播报条 / 小喇叭 / <c>Ctrl+Shift+M</c>）。
    /// <para>★ 默认允许：静音只是本机不出声，内容仍在弹窗与通知条上看得见，不丢信息。
    /// 管理员不希望教室机自行静音时，随下发关掉即可 —— 关掉后长按等同单击（只停这一句）。</para>
    /// </summary>
    public bool VoiceMuteAllowsAll { get; set; } = true;

    /// <summary>
    /// 静音时长（分钟）。0 = 到本节课下课（没有课或已放学时退回 30 分钟）。
    /// </summary>
    public int VoiceMuteMinutes { get; set; }

    /// <summary>最后一次静音是谁按的（本机审计，界面只读；空 = 从未静音）。</summary>
    public string LastVoiceMuteBy { get; set; } = "";

    /// <summary>最后一次静音的时间（<c>yyyy-MM-dd HH:mm</c>，本机时区）。</summary>
    public string LastVoiceMuteAt { get; set; } = "";

    /// <summary>
    /// 教室机是否允许「教师机指定直接增加」的本班通知自动落地（默认允许）。
    /// <para>★ 只是教室机侧的总开关：关掉之后这类变更单<b>不丢</b>，退回普通收件箱由电教管理员裁决。
    /// 教师机发布窗里的勾选只是「请求」，最终听这台机器的。自动增加永远只是新增一条，
    /// 不覆盖 / 不删除教室机原有内容，所以不会抹掉教室机本地改过的东西。</para>
    /// </summary>
    public bool BoardSyncAutoApply { get; set; } = true;

    /// <summary>
    /// 「我的任教班级」（逗号 / 顿号分隔）：在「信息管理」页从下拉里逐个增加，
    /// 形成本机自己的班级列表；既作为订阅范围，也作为发布信息时的可勾选目标。
    /// <para>★ 兼容旧值：老版本这个字段叫「额外订阅班级」，存的也是逗号分隔班级名，
    /// 升级后直接当成任教班级列表显示，不需要迁移、也不会丢订阅。</para>
    /// </summary>
    public string BoardSyncExtraClasses { get; set; } = "";

    /// <summary>
    /// 教室机「本机所属班级」：订阅目录、本机板报数据归属、快照 ClassKey 的唯一真相。
    /// <para>★ 与账号无关：切换账号只改变操作权限，不改变这台机器属于哪个班；也不随数据包 / 设置下发，
    /// 只由本机部署脚本（写配置.ps1）写入。</para>
    /// <para>老机器首次升级时用当时的 <see cref="SelectedClass"/> 初始化一次；
    /// <see cref="BoardSyncClassKeyRev"/> 保证只迁一次，之后不再被下拉值覆盖。</para>
    /// </summary>
    public string BoardSyncClassKey { get; set; } = "";

    /// <summary><see cref="BoardSyncClassKey"/> 的迁移代次：0 = 未迁移，1 = 已初始化本机锁定班级。</summary>
    public int BoardSyncClassKeyRev { get; set; }

    /// <summary>
    /// 教室机「周课表是否跟随用户显式选择的班级」（r277）。
    /// <para>默认 false = 周课表恒显示本机锁定班级，这是既定口径；只有用户通过悬浮课表 /
    /// 课卡双击真正切了班，切换入口才把它置 true，此时周课表跟着 <see cref="SelectedClass"/>
    /// 走，跟悬浮课表保持一致。</para>
    /// <para>★ 只管「这张课表现在看谁」，不改 <see cref="BoardSyncClassKey"/> ——
    /// 订阅、快照、回执、本机板报归属仍一律认锁定班级，不受本标记影响。</para>
    /// </summary>
    public bool ClassroomFollowSelectedClass { get; set; }

    // ================= 本机认班授权（r263） =================
    // ★ 这一整组只由发布端「下发设置」写入，本机界面只读；判定见 ClassKeyService.Evaluate。
    //   为什么授权要单独一组、不塞进 RolePolicy：角色策略是"哪类人有资格"，同一份 users.json
    //   全校共用；而"这台机器现在准不准改"是每机一份、还会到期收回，两者缺一不可。

    /// <summary>
    /// 本机「改订阅班级」的授权形态：<c>off</c>（默认，只认角色能力）/
    /// <c>timed</c>（限时窗口，到 <see cref="ClassKeyAuthUntil"/> 自动收回）/
    /// <c>once</c>（一次性，改过一次即作废）/ <c>open</c>（长期有效，直到管理员再下发收回）。
    /// </summary>
    public string ClassKeyAuthMode { get; set; } = "off";

    /// <summary>限时窗口截止时刻（<c>yyyy-MM-dd HH:mm</c>，本机时区）；空 = 没设期限。</summary>
    public string ClassKeyAuthUntil { get; set; } = "";

    /// <summary>授权允许的角色（逗号分隔：admin/teacher/student）。空 = 一个都不放。</summary>
    public string ClassKeyAuthRoles { get; set; } = "";

    /// <summary>授权允许改成哪些班（逗号分隔）。空 = 不限（仍受「课表里存在的班」约束）。</summary>
    public string ClassKeyAuthClasses { get; set; } = "";

    /// <summary>授权代次（下发覆盖计数）：只用于界面显示"这次授权是哪一次下发的"。</summary>
    public int ClassKeyAuthRev { get; set; }

    /// <summary>一次性授权已被用掉的时刻（空 = 还能用）。</summary>
    public string ClassKeyAuthUsedAt { get; set; } = "";

    /// <summary>
    /// 改班时默认清空本机板报数据（发布端策略）。本机改班窗里仍可临时改成「保留」。
    /// </summary>
    public bool ClassKeyChangeClearBoard { get; set; } = true;

    /// <summary>最近的本机改班记录（最多 10 条，新的在前；纯本机，不随包下发）。</summary>
    public List<ClassKeyChangeRecord> ClassKeyChangeHistory { get; set; } = new();

    /// <summary>
    /// 「作业公示 / 缺交名单」默认字号升级代次：1 = 把仍是「标准」档的标题 / 科目 / 内容 / 名单
    /// 一次性升到「特大」（后排也能看清）。只跑一次，之后用户手动调回标准不会被打回。
    /// </summary>
    public int BoardFontDefaultsRev { get; set; }

    /// <summary>
    /// 工作台字体默认值升级代次：1 = 班级工作台（教室机）标题改成 24 号黑色加粗、
    /// 卡片正文改成 20 号黑色。<b>只迁移「还是老默认值」的机器</b>，用户自己调过的字号 / 颜色一律保留。
    /// <para>★ 与 <see cref="BoardFontDefaultsRev"/> 是同一个坑：settings.json 里已经存着
    /// <c>56 / 24 / 颜色空</c>，只改模型默认值对已装机器一个字节都不生效。</para>
    /// </summary>
    public int WorkbenchFontDefaultsRev { get; set; }

    /// <summary>
    /// r284 一周起始日升级代次（1 = 一次性迁移 0→1，周日改周一）。
    /// <para><b>只迁移还停在旧默认 0 的机器</b>：用户手动设过 1~6 的一律保留。</para>
    /// <para>写盘不可用时不记代次，避免「Rev 说迁完了、磁盘还是旧值」的老坑。</para>
    /// </summary>
    public int WeekStartDayRev { get; set; }

    /// <summary>
    /// 本机是否是「教室机」：教室机会把本机作业 / 缺交 / 本班通知的当前内容发布成快照，
    /// 供教师机新建变更单时选目标条目。用 student（电教管理员）身份登录时自动视为教室机，
    /// 此开关用于身份与机器不对应的场合（以及诊断）。默认 false = 教师机，不发布快照。
    /// </summary>
    public bool BoardSyncIsClassroom { get; set; }

    /// <summary>
    /// 检查间隔（分钟），默认 30。合法区间 <see cref="MinUpdateIntervalMinutes"/>~<see cref="MaxUpdateIntervalMinutes"/>，
    /// 越界值在 <c>Store.LoadSettings</c> 里自动归一。
    /// <para>注意：数据新鲜度主要由发布侧的自动发布保证，调小它只影响"本机多久去拉一次"，
    /// 30 台机器同时设成 1~2 分钟会给共享盘/FTP 带来不必要的登录压力。</para>
    /// </summary>
    public int UpdateIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// 发现新版本时是否先弹窗确认（false = 静默自动应用）。
    /// <para>★ 默认 <c>false</c>：教室屏是无人值守的，后台检查发现新版本必须直接应用，
    /// 否则会"发现却不更新"（见 <see cref="MainWindow"/> 的 silent 分支修复）。
    /// 想让人确认时再打开这项即可（仅影响手动点「立即检查更新」，后台永远自动应用）。</para>
    /// </summary>
    public bool UpdateConfirmBeforeApply { get; set; } = false;

    /// <summary>启动后延迟多少秒开始第一次检查（错开 30 台同时拉取）。</summary>
    public int UpdateStartupDelaySeconds { get; set; } = 30;

    /// <summary>本机是否兼任"发布机"（把 source 目录里的 Excel 解析后生成数据包上传到 publish）。</summary>
    public bool PublishEnabled { get; set; }

    /// <summary>发布源目录（存 Excel 的地方），默认与 UpdateFolderPath 同级的 source 子目录。</summary>
    public string PublishSourcePath { get; set; } = "";

    /// <summary>
    /// 发布机是否监视 source 目录：里面的 Excel 一变（含文件名、大小、最后写入时间）
    /// 就自动重新打包上传，不必每次手动点「发布到数据源」。默认开。
    /// </summary>
    public bool AutoPublishOnSourceChange { get; set; } = true;

    /// <summary>
    /// 同步策略：是否连<b>本机手工调课</b>一起覆盖。默认 <c>false</c>（保留）。
    /// <para>打开后，教室机上老师自己拖的调课会在下一次同步时被<b>停用</b>（不是删除），
    /// 可由管理员在「恢复被主机停用的本机调课」里复活。</para>
    /// <para>★ 这个值只在勾了「发布机」的机器上可编辑，且<b>实际生效的是包里的值</b>
    /// （<c>manifest.OverrideIncludeManual</c>）；本机这份只是发布时决定往包里写什么。</para>
    /// <para>长期改课（basePatch）任何时候都不受影响。</para>
    /// </summary>
    public bool OverwriteManualOverrides { get; set; }

    /// <summary>
    /// 内容版本号（写进 <c>manifest.Rev</c>）。
    /// <para>★ 存在的唯一理由：策略开关变了但 Excel 没变时，文件摘要不变 → 各机会认为
    /// "已是最新" → 策略永远下发不下去。这时 Rev 自增，摘要随之变化，强制各机重新 Apply。</para>
    /// </summary>
    public int PackageRev { get; set; }

    /// <summary>
    /// 最近一次收到的数据包所声明的同步策略（教室机只读）。
    /// <para>null = 还没收到过带策略的包（旧版本）→ 按「保留手工调课」显示。</para>
    /// <para>★ 教室机上真正生效的是这个值，不是 <see cref="OverwriteManualOverrides"/>
    /// （后者只在发布机上可编辑，表示"我要往包里写什么"）。</para>
    /// </summary>
    public bool? PackageOverwriteManual { get; set; }

    /// <summary>上一次成功应用的数据包 SHA-256（用于判断"是否已是最新"）。</summary>
    public string LastAppliedSha { get; set; } = "";

    /// <summary>上一次成功应用的时间（yyyy-MM-dd HH:mm）。</summary>
    public string LastAppliedAt { get; set; } = "";

    /// <summary>上一次检查的结果描述（显示在数据管理页，便于排查）。</summary>
    public string LastUpdateCheckInfo { get; set; } = "";

    /// <summary>
    /// 上一次检查更新是否<b>失败</b>（true = 报错 / 连不上 / 包坏了）。
    /// <para>★ r232：数据管理页按它把「更新状态」整块翻成红色告警。
    /// 光看 <see cref="LastUpdateCheckInfo"/> 的文字判断不可靠（改文案就漏判），
    /// 判定结果单独存一个布尔值。</para>
    /// <para>★ 每次检查都会重写：成功即回落 false，不会一直挂着旧故障。</para>
    /// </summary>
    public bool LastUpdateCheckFailed { get; set; }

    /// <summary>上一次检查失败的时间（MM-dd HH:mm）；成功时清空。</summary>
    public string LastUpdateFailedAt { get; set; } = "";

    /// <summary>
    /// 本机已应用过的「数据包设置代次」（0 = 从未应用过任何设置包）。
    /// <para>★ 只由<see cref="ScheduleCore.Services.SchedulePackage"/>在按代次应用设置时写入：
    /// 包里的 SettingsRev 比它大才覆盖，否则保留本机手工调整。手动导入走"一律覆盖"时同步到包代次。</para>
    /// <para>与 <see cref="PackageRev"/> 无关：后者只在课表策略变化时自增，无法反映"只改了设置"的情形。</para>
    /// </summary>
    public int AppliedSettingsRev { get; set; }

    /// <summary>
    /// 发布端「设置代次」计数器：每次带设置导出数据包时自增，写进包的 meta.SettingsRev。
    /// <para>教室机据此判断要不要应用设置（见 <see cref="AppliedSettingsRev"/>），
    /// 与 <see cref="PackageRev"/> 各自独立——课表没变、只改了设置时也要能下发。</para>
    /// </summary>
    public int SettingsPublishRev { get; set; }

    /// <summary>
    /// 上次随包发布时那份「观感设置」的内容指纹（SHA-256，十六进制）。
    /// <para>★ 代次只在<b>内容真的变了</b>时才 +1：内容没变就沿用旧代次，教室机判定"代次未提升"直接跳过，
    /// 不会被每次课表发布反复重刷设置。空 = 从没发布过，首次必升。</para>
    /// </summary>
    public string SettingsPublishFingerprint { get; set; } = "";

    /// <summary>
    /// 独立下发通道已应用的推送凭据（<see cref="SchedulePackage.PackageManifest.SettingsPushId"/>）。
    /// <para>管理员每点一次「下发设置」都会生成新的 PushId；教室机只要发现与本机不同就应用。
    /// <b>不看代次大小</b>，所以历史代次虚高（如本机 236、包 33）也不会让下发失效。</para>
    /// </summary>
    public string LastSettingsPushId { get; set; } = "";

    /// <summary>最近一次独立下发应用的回执（数据管理页可见，便于回溯是哪一版改了什么）。</summary>
    public string LastAppliedSettingsInfo { get; set; } = "";

    /// <summary>
    /// 已经执行过的「重置代次」指令令牌（<see cref="SchedulePackage.PackageManifest.RevResetId"/>）。
    /// <para>★ 为什么要令牌：重置指令会一直留在 manifest 里（这样离线的教室机上线后也能补执行），
    /// 但同一台机器只能执行一次 —— 否则每次轮询都把 <see cref="AppliedSettingsRev"/> 清零，
    /// 教室机本地调整的设置会被下发值无休止地覆盖。</para>
    /// </summary>
    public string LastRevResetId { get; set; } = "";

    // ── 教学日历（校历 + 开学日）的代次（r143）──────────────────────────────
    // 为什么单独一套代次：校历会随两种途径到教室机 —— ① 整包（schedule.json 里那份）
    // ② 「下发设置」里的「教学日历」组。如果共用一个计数器，任何一方写入都会把另一方判成"旧"，
    // 结果就是「刚下发的调休被随后一版课表包冲回去」。所以给日历自己一套高水位。

    /// <summary>
    /// 本机已应用过的「教学日历代次」（0 = 从未应用）。
    /// <para>整包只在 <c>meta.CalendarRev &gt; 此值</c> 时才用自己的校历覆盖本机；
    /// 独立下发则要求 <c>ps.CalendarRev &gt;= 此值</c>（同代次重发也算，便于纠正现场）。</para>
    /// </summary>
    public int AppliedCalendarRev { get; set; }

    /// <summary>发布端「教学日历代次」计数器：内容真的变了才 +1（同 <see cref="SettingsPublishRev"/>）。</summary>
    public int CalendarPublishRev { get; set; }

    /// <summary>
    /// 上次导出/下发时那份「教学日历」的内容指纹（开学日 + 全部校历规则）。
    /// <para>★ 内容没变就沿用旧代次 —— 否则每次发课表都会把代次推高，
    /// 管理员刚下发的调休会被下一版课表包按"代次更高"冲掉。</para>
    /// </summary>
    public string CalendarPublishFingerprint { get; set; } = "";

    /// <summary>
    /// 访问 Gitee 仓库所需的口令（可留空）。仅在仓库为<b>私有</b>时用于「检查软件更新」；
    /// 仓库设为公开后就不需要了。只存本机 settings.json，绝不随数据包下发。
    /// </summary>
    public string GiteeToken { get; set; } = "";

    /// <summary>
    /// 任务栏图标右键菜单里的项目（可自定义文字、顺序、取舍）。
    /// <para>★ 空列表 = 从未配置过 → 用 <see cref="TrayCommands.Defaults"/> 的内置三项。
    /// 一旦用户在「任务栏菜单…」里保存过，就以这里的顺序为准。</para>
    /// </summary>
    public System.Collections.Generic.List<TrayMenuItem> TrayMenuItems { get; set; } = new();

    /// <summary>
    /// 教师工作台的模块开关。键定义见 <see cref="WorkspaceModuleKeys"/>。
    /// <para>★ 核心三件（我的课 / 待办 / 任教班）由 Service 在代码里强制为真，
    /// 配置里即使被人手改成 false 也不生效 —— 这三件漏看会直接造成教学事故。</para>
    /// <para>★ 本字段不进 SchedulePackage 设置白名单：工作台是教师机的呈现方式，不下发到教室机。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, bool> WorkspaceModules { get; set; } = new();

    /// <summary>
    /// v1.7：内置可选模块（"插件化"）开关，键见 <see cref="BuiltInModules"/>。
    /// <para>空字典 = 全部按 <see cref="BuiltInModules"/> 清单默认值启用（老配置 / 绿色版零改动）。
    /// 安装器复选框与部署脚本会写显式值；运行时在「设置 → 模块管理」里启停也写这里。</para>
    /// <para>★ 关闭只隐藏入口 / 跳过预热，不删成绩等数据；学生账号不可改。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, bool> EnabledModules { get; set; } = new();

    /// <summary>
    /// 教室机班级工作台的模块开关。和教师机分开存：一台机器切换身份后，
    /// 老师自己的卡片摆法不能被大屏的展示配置冲掉。仅电教管理员账号可改。
    /// </summary>
    public System.Collections.Generic.Dictionary<string, bool> ClassroomWorkspaceModules { get; set; } = new();

    /// <summary>
    /// 教室机「某班工作台」页标题的外观。默认 24 号黑色加粗，颜色为空 = 跟随主题。
    /// <para>只有电教管理员账号能在教室机改；教师机标题不受影响。</para>
    /// <para>★ r231：类型从 <see cref="TextStyle"/> 换成 <see cref="WorkbenchTextStyle"/>，
    /// 这样两台机器的标题都按<b>精确磅值</b>存，共用同一个「滑杆 + 号数 + 加粗 + 颜色」的窗口。
    /// 老配置里只有 <c>sizeLevel</c>（大屏档位下标 5 = 56 号），
    /// <see cref="WorkbenchTextStyle.ResolveSize"/> 会在 size 为 0 时回退到档位，所以观感不变。</para>
    /// <para>★ r232：默认从 56 号跟随主题改成 <b>24 号黑色加粗</b>（黑色写死 #000000 ——
    /// 颜色为空等于跟随主题，在大屏上会被主题色染掉，看不出「黑」）。老机器由
    /// <c>Store.UpgradeWorkbenchFontDefaults</c> 一次性迁移，用户自己调过的值不动。</para>
    /// </summary>
    public WorkbenchTextStyle ClassroomTitleStyle { get; set; } = new() { Size = 24, Bold = true, Color = "#000000" };
    /// <summary>
    /// 教师机工作台页标题（「某某老师工作台」）的字号：默认 20 号，精确值，最小 5。
    /// <para>r230：教师机原来这行是写死的页标题样式，没得调。现在和教室机分开存 ——
    /// 教室机那套是 24 号黑色加粗（大屏口径，<see cref="ClassroomTitleStyle"/>），两台机器互不影响。</para>
    /// </summary>
    public WorkbenchTextStyle WorkspaceTitleStyle { get; set; } = new() { Size = 20 };

    /// <summary>
    /// 窗口外壳风格：<c>standard</c> 直角纯白 / <c>glass</c> 圆角玻璃 / <c>glow</c> 玻璃 + 动态光效。
    /// <para>★ 只影响「控制面板」这一个主窗和悬浮课表这类自绘窗，弹窗仍是系统原生白条。</para>
    /// <para>★ 只存本机：教室机与教师机各记各的，不进数据包。</para>
    /// </summary>
    public string WindowShellStyle { get; set; } = WindowShellStyles.Glass;

    /// <summary>窗口圆角，4–18；最大化时自动按 0 处理（Windows 的规矩，四角切平）。</summary>
    public double ShellCornerRadius { get; set; } = 14;

    /// <summary>动态光效强度 0–100。0 等于玻璃档，不必来回切风格。</summary>
    public int ShellGlowStrength { get; set; } = 46;

    /// <summary>
    /// 是否启用「圆角玻璃外壳」。<b>默认关闭</b>。
    /// <para>★ 开 = 窗口走 <c>AllowsTransparency=true</c>（分层窗口），才有圆角 + 自绘投影，
    /// 代价是整窗转软件渲染；老机器 / 投屏 / 远程桌面会明显发钝。</para>
    /// <para>★ 关 = 直角无投影窗口，顶栏和侧栏同色（一整块「桌面」，白纸压在上面），
    /// 和 r230 观感一致。</para>
    /// <para>★ <b>必须重启程序生效</b>：<c>AllowsTransparency</c> 只能在窗口句柄创建前设一次，
    /// 运行时改不了，所以这里只存值、不实时切。</para>
    /// </summary>
    public bool ShellLayered { get; set; }

    // ---------- r232 自定义表面配色（桌面 / 设置卡片） ----------

    /// <summary>
    /// 桌面底色（顶栏 / 侧栏 / 窗口底）：<c>#RRGGBB</c>，<b>空 = 用主题内置的 DeskBrush</b>。
    /// <para>★ 与「配色方案」正交：方案管主色（按钮 / 强调），这两项管大面积底。
    /// 两者互不覆盖 —— 换配色方案不会把自定义底色洗掉，反之亦然。</para>
    /// </summary>
    public string DeskColor { get; set; } = "";

    /// <summary>桌面底色的渐变第二色；空 = 纯色（只用 <see cref="DeskColor"/>）。</summary>
    public string DeskColor2 { get; set; } = "";

    /// <summary>桌面渐变方向（度）：90 = 上到下，0 = 左到右，45 = 左上到右下。</summary>
    public double DeskGradientAngle { get; set; } = 90;

    /// <summary>设置卡片（GroupCard）底色；空 = 用主题内置的 CardBrush。</summary>
    public string CardColor { get; set; } = "";

    /// <summary>设置卡片底色的渐变第二色；空 = 纯色。</summary>
    public string CardColor2 { get; set; } = "";

    /// <summary>设置卡片渐变方向（度）。</summary>
    public double CardGradientAngle { get; set; } = 90;


    /// <summary>
    /// 教室机工作台<b>卡片正文</b>的大屏外观：默认 20 号黑色（不加粗），颜色可选。
    /// <para>★ 只影响卡片里的内容文字（作业 / 缺交 / 值日 / 通知 / 课程），
    /// 卡片标题会跟着同比例放大、按钮只放大一半（封顶），保证后排看得清又不至于按钮比字还大。
    /// 颜色为空 = 跟随主题；只有电教管理员能在教室机改。</para>
    /// <para>★ r232：默认从 24 号跟随主题改成 <b>20 号黑色</b>。老机器由
    /// <c>Store.UpgradeWorkbenchFontDefaults</c> 一次性迁移，用户自己调过的值不动。</para>
    /// </summary>
    public WorkbenchTextStyle ClassroomCardTextStyle { get; set; } = new() { SizeLevel = 2, Size = 20, Color = "#000000" };

    /// <summary>
    /// 教师机工作台卡片正文的默认外观：默认 12.5 号（和加这个功能之前一模一样）。
    /// <para>★ 与教室机分开存：教室机大屏调到 30 号，不该把老师自己笔记本上的字号也顶大。</para>
    /// </summary>
    public WorkbenchTextStyle WorkspaceCardTextStyle { get; set; } = new() { Size = 12.5 };

    /// <summary>
    /// 教师机工作台「逐张卡片」的样式覆盖，键见 <see cref="WorkspaceModuleKeys"/>。
    /// <para>★ 没有键 = 跟随 <see cref="WorkspaceCardTextStyle"/>；有键就按那一张卡自己的字号 / 加粗 / 文字色 / 底色走。</para>
    /// </summary>
    public System.Collections.Generic.Dictionary<string, WorkbenchCardStyle> WorkspaceCardStyles
    {
        get => _workspaceCardStyles;
        set => _workspaceCardStyles = value ?? new();
    }

    private System.Collections.Generic.Dictionary<string, WorkbenchCardStyle> _workspaceCardStyles = new();

    /// <summary>教室机工作台「逐张卡片」的样式覆盖，与教师机各存一份、互不影响。</summary>
    public System.Collections.Generic.Dictionary<string, WorkbenchCardStyle> ClassroomCardStyles
    {
        get => _classroomCardStyles;
        set => _classroomCardStyles = value ?? new();
    }

    private System.Collections.Generic.Dictionary<string, WorkbenchCardStyle> _classroomCardStyles = new();

    /// <summary>
    /// 教室机工作台自己的卡片摆放。和教师机的 <see cref="WorkspaceCardOrder"/> 分开存：
    /// 教室机多了「作业公示 / 缺交名单」两张卡、少了个人卡片，共用一份摆法会互相拆台。
    /// </summary>
    public string ClassroomCardOrder { get; set; } = "";

    /// <summary>
    /// 教师机工作台的卡片列数，默认 3 列（1–4，坏值由 <see cref="WorkspaceModuleKeys.NormalizeColumnCount"/> 收敛）。
    /// </summary>
    public int WorkspaceColumnCount { get; set; } = 3;

    /// <summary>
    /// 教室机班级工作台的卡片列数，默认 <b>2 列</b>：大屏上两列能把字放大到后排看得清，
    /// 三列会把每张卡压窄、正文只能缩回去。1–4 可选，只在本机生效。
    /// </summary>
    public int ClassroomColumnCount { get; set; } = 2;

    /// <summary>
    /// 教师机各列宽度比例，逗号分隔，列数与 <see cref="WorkspaceColumnCount"/> 一致。
    /// <para>★ 空串 = 用该列数的默认比例。旧版只存过三列的 <see cref="WorkspaceColARatio"/> /
    /// <see cref="WorkspaceColCRatio"/>，读取时作为兼容回退。</para>
    /// </summary>
    public string WorkspaceColRatios { get; set; } = "";

    /// <summary>
    /// 教师机各列的「锁定像素宽」，逗号分隔，0 = 该列不锁、仍按 <see cref="WorkspaceColRatios"/> 的比例走。
    /// <para>★ 锁定来自「工作台卡片右键 → 锁定本列宽度」：锁住的列不再随窗口变宽而放大，
    /// 多出来的宽度全给其余按比例分的列。空串 = 一列都没锁（和旧版行为完全一致）。</para>
    /// </summary>
    public string WorkspaceColBases { get; set; } = "";

    /// <summary>教室机各列宽度比例，格式同 <see cref="WorkspaceColRatios"/>；空串 = 等分。</summary>
    public string ClassroomColRatios { get; set; } = "";

    /// <summary>教室机各列的锁定像素宽，格式同 <see cref="WorkspaceColBases"/>；空串 = 一列都没锁。</summary>
    public string ClassroomColBases { get; set; } = "";

    /// <summary>
    /// 教室机工作台课程卡显示范围：all = 整天；focus = 正在上 + 接下来两节（最多三节）。
    /// <para>出厂保持 all；教室机要 focus 由部署脚本单独写（r284 拍板只改脚本、不改内置值）。</para>
    /// <para>坏值由 <see cref="WorkspaceModuleKeys.NormalizeLessonScope"/> 收敛到 all。</para>
    /// </summary>
    public string ClassroomLessonScope { get; set; } = WorkspaceModuleKeys.LessonScopeAll;

    /// <summary>工作台预设档位。坏值一律回退 standard，见 <see cref="WorkspaceModuleKeys.NormalizePreset"/>。</summary>
    public string WorkspacePreset { get; set; } = WorkspaceModuleKeys.PresetStandard;

    /// <summary>
    /// 【旧字段】v1.0.35 以前只存三列的左右比例，默认 1/4；现在由 <see cref="WorkspaceColRatios"/> 取代，
    /// 只在旧配置没有新字段时作为三列比例的兼容回退，不再写入。
    /// </summary>
    public double WorkspaceColARatio { get; set; } = 0.25;

    /// <summary>【旧字段】v1.0.35 以前三列中最后一列的比例，见 <see cref="WorkspaceColARatio"/>。</summary>
    public double WorkspaceColCRatio { get; set; } = 0.25;

    /// <summary>
    /// 卡片摆放顺序：三列之间用 <c>|</c> 分隔，列内用 <c>,</c> 分隔模块键（见 <see cref="WorkspaceModuleKeys"/>）。
    /// <para>★ 空串 = 默认布局。拖动卡片换位置时写入本机；坏键 / 未知键由界面忽略，
    /// 升级新增的卡片会回落到它默认那一列的末尾，不会因为老配置而消失。</para>
    /// <para>★ 同样不进数据包：这是每位老师自己的摆法，不是全校口径。</para>
    /// </summary>
    public string WorkspaceCardOrder { get; set; } = "";

    /// <summary>
    /// 「我的任教班」卡里的作业 / 缺交是否只显示<b>自己教的科目</b>。
    /// <para>★ 默认关：一眼看全班各科是多数任课老师的习惯；兼多个班、或班里别的科目与自己无关时
    /// 才需要把噪声关掉。科目来源是教师课表里本人任教的科目（按班各算），
    /// 教师课表查不到本人时退回账号上填的「任课科目」。</para>
    /// </summary>
    public bool WorkspaceOnlyOwnSubjects { get; set; }

    /// <summary>
    /// 工作台卡片里的长内容是否<b>自动换行</b>（教师机，r255）。
    /// <para>★ 默认关：一行摘要 + 鼠标停在上面看全文，卡片叠起来能少滚一屏 —— 这是原来的行为，
    /// 老用户升级后界面不会突然变高。开着时每行走 <c>Wrap</c>、去省略号，
    /// 不用悬停也能把通知 / 值日 / 作业的内容看全。</para>
    /// <para>★ 只影响这台机器；教室机大屏本来就走另一套「大屏行」（始终换行），不看这一项。</para>
    /// </summary>
    public bool WorkspaceAutoWrap { get; set; }

    /// <summary>
    /// 教室机大屏卡片里的长内容是否<b>自动换行</b>（r256）。
    /// <para>★ 默认 <c>true</c>：大屏后排看不清省略号，一直是"整行折行"的老观感，
    /// 升级后教室机不会有任何变化。想在一屏里多放几张卡的电教管理员可以关掉，
    /// 关掉后走"一行摘要 + 悬停看全文"，和教师机未勾选时一致。</para>
    /// </summary>
    public bool ClassroomAutoWrap { get; set; } = true;

    /// <summary>
    /// 资料副本根目录。空串 = 默认位置（数据目录下的 resources）；
    /// 老师可改到自己的教学资料文件夹，**不进数据包、不下发教室机**。
    /// </summary>
    public string ResourceRootPath { get; set; } = "";

    /// <summary>
    /// 资料管理窗左侧目录树的宽度（拖动中间分隔条后记住）。
    /// <para>0 或超出范围 = 用默认 230；窗口最小宽度下也不会挤掉右侧列表（下限 150、上限 520 在界面上卡）。</para>
    /// </summary>
    public double ResourcePaneWidth { get; set; }
}

/// <summary>工作台模块键与预设。核心三件锁死，其余可关。</summary>
public static class WorkspaceModuleKeys
{
    public const string Schedule = "schedule";
    public const string Todo = "todo";
    public const string Classes = "classes";

    /// <summary>顶部倒计时横幅（独立于值日，只管「距离某某还有几天」）。</summary>
    public const string Countdown = "countdown";

    /// <summary>
    /// 今日值日：按任教班读教室机上报的今日值日安排（岗位 + 姓名）。
    /// <para>★ 从「班级现场」里拆出来的：值日是<b>班主任</b>每天要看的东西，
    /// 作业公示 / 缺交名单是<b>任课老师</b>要发的东西，两类人关心的事不该挤在一张卡里。</para>
    /// </summary>
    public const string Duty = "duty";

    public const string Notice = "notice";

    /// <summary>
    /// 成绩速览卡（教师机）：最近一次考试的均分 / 达标 / 前 35%·60% 率 / 临界生。
    /// <para>★ 只进教师机（<see cref="Optional"/>/<see cref="All"/>），不进 <see cref="ClassroomAll"/>；
    /// 数据取自本机成绩册（只读），没导入过成绩时卡片显示空态。</para>
    /// </summary>
    public const string Grades = "grades";

    /// <summary>
    /// 自定义便签卡：把老师自己建的那几张便签摊在工作台上（r254）。
    /// <para>★ 和「通知公告」分开：通知是<b>发给别人</b>的、有有效期、会同步到教室机；
    /// 自定义便签是<b>自己记的</b>、只在本机、想撤就撤。两者语义不同，不该挤同一张卡。</para>
    /// <para>一张便签都没有时这张卡不出场（与倒计时 / 管理员卡同口径），免得空占一列。</para>
    /// </summary>
    public const string CustomNotes = "customnotes";
    public const string Ledger = "ledger";
    public const string Agenda = "agenda";
    public const string Resources = "resources";

    /// <summary>
    /// 管理员专属卡片：全校课表 / 账号 / 数据入口。
    /// <para>★ 只有管理员账号能看到这个开关；管理员兼课时主业是教师，工作台照教师那套走，
    /// 但「顺手管一下全校」的入口可以自己决定要不要摆在首页。</para>
    /// </summary>
    public const string Admin = "admin";

    /// <summary>
    /// 旧键：v1.0.31 的「作业与缺交」。作业 / 缺交已经并进「我的任教班」卡片，
    /// 没有独立开关了 —— 保留常量只为让老配置能被识别（不迁移到任何地方）。
    /// </summary>
    public const string LegacyHomework = "homework";

    /// <summary>旧键：未发布版本的「班级现场」（作业 / 缺交 / 值日三合一）。值日部分迁到 <see cref="Duty"/>。</summary>
    public const string LegacyClassBoard = "classboard";

    public const string PresetCompact = "compact";
    public const string PresetStandard = "standard";
    public const string PresetFull = "full";

    public static readonly string[] Core = { Schedule, Todo, Classes };
    public static readonly string[] Optional = { Countdown, Duty, Notice, CustomNotes, Grades, Ledger, Agenda, Resources, Admin };
    public static readonly string[] All =
        { Schedule, Todo, Classes, Countdown, Duty, Notice, CustomNotes, Grades, Ledger, Agenda, Resources, Admin };

    /// <summary>教室机底部常用软件快捷栏（复用悬浮课表同一份 QuickLaunchers 配置）。</summary>
    public const string QuickLaunch = "quicklaunch";

    /// <summary>
    /// 教室机「作业公示」独立卡。★ 不和教师机的「我的任教班」共用键：
    /// 教师卡是按班汇总，教室机只有本班，拆成两张卡后后排学生一眼就能分清作业和缺交。
    /// </summary>
    public const string ClassroomHomework = "classhw";

    /// <summary>教室机「缺交名单」独立卡。</summary>
    public const string ClassroomMissing = "classmiss";

    /// <summary>
    /// 教室机工作台可选的卡片：本班展示用，不含个人日程 / 资料 / 待办 / 管理员卡。
    /// <para>★ 作业公示与缺交名单是两张独立卡（<see cref="ClassroomHomework"/> / <see cref="ClassroomMissing"/>），
    /// 不再使用教师机的「我的任教班」（Classes）。</para>
    /// </summary>
    public static readonly string[] ClassroomAll =
        { Schedule, ClassroomHomework, ClassroomMissing, Duty, Countdown, Notice, CustomNotes, Ledger, QuickLaunch };

    /// <summary>教室机课程卡：整天 / 只看正在上和接下来两节。</summary>
    public const string LessonScopeAll = "all";
    public const string LessonScopeFocus = "focus";
    public static string NormalizeLessonScope(string? scope)
        => string.Equals(scope, LessonScopeFocus, System.StringComparison.OrdinalIgnoreCase)
            ? LessonScopeFocus : LessonScopeAll;

    /// <summary>工作台卡片列数下限 / 上限。</summary>
    public const int MinColumnCount = 1;
    public const int MaxColumnCount = 4;

    /// <summary>
    /// 列数收敛到 1–4；<paramref name="fallback"/> 用于 0 / 负数 / 手改配置这种坏值。
    /// <para>★ 教师机默认 3、教室机默认 2，由调用方把自己的默认值传进来。</para>
    /// </summary>
    public static int NormalizeColumnCount(int cols, int fallback)
        => cols < MinColumnCount || cols > MaxColumnCount ? fallback : cols;

    /// <summary>教室机默认全开；核心（课表 / 作业公示 / 缺交名单 / 值日）强制为真。</summary>
    public static System.Collections.Generic.Dictionary<string, bool> ClassroomPreset()
    {
        var d = new System.Collections.Generic.Dictionary<string, bool>();
        foreach (var k in ClassroomAll) d[k] = true;
        return d;
    }

    public static System.Collections.Generic.Dictionary<string, bool> NormalizeClassroom(
        System.Collections.Generic.Dictionary<string, bool>? custom)
    {
        var d = ClassroomPreset();
        if (custom != null)
            foreach (var k in ClassroomAll)
                if (custom.TryGetValue(k, out bool v)) d[k] = v;
        // 漏看会造成教学事故的四件永远开：课表、作业公示、缺交名单、值日
        d[Schedule] = true;
        d[ClassroomHomework] = true;
        d[ClassroomMissing] = true;
        d[Duty] = true;
        return d;
    }

    public static string NormalizePreset(string? preset)
        => string.Equals(preset, PresetCompact, StringComparison.OrdinalIgnoreCase) ? PresetCompact
         : string.Equals(preset, PresetFull, StringComparison.OrdinalIgnoreCase) ? PresetFull
         : PresetStandard;

    public static bool IsCore(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        foreach (var k in Core)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>档位默认值。compact 只留核心 + 倒计时 + 日程；full 全开；管理员卡始终要手动勾。</summary>
    public static System.Collections.Generic.Dictionary<string, bool> Preset(string? preset)
    {
        string p = NormalizePreset(preset);
        var d = new System.Collections.Generic.Dictionary<string, bool>();
        foreach (var k in All) d[k] = true;
        if (p == PresetCompact)
        {
            d[Duty] = false; d[Notice] = false; d[CustomNotes] = false;
            d[Ledger] = false; d[Resources] = false;
        }
        // ★ 管理员卡不进任何预设：全校入口摆不摆在首页，只有管理员本人能决定
        d[Admin] = false;        foreach (var k in Core) d[k] = true;
        return d;
    }

    /// <summary>
    /// 把用户配置归一：缺失的键按档位补，核心三件强制为真，未知键忽略。
    /// <para>★ 旧键迁移：<c>homework</c>（作业与缺交）已经并进「我的任教班」，无处可迁；
    /// <c>classboard</c>（班级现场三合一）拆成「今日值日」，开过就继续开。
    /// 配置里已经有 <c>duty</c> 就以后者为准（老师在新界面调过）。</para>
    /// </summary>
    public static System.Collections.Generic.Dictionary<string, bool> Normalize(
        System.Collections.Generic.Dictionary<string, bool>? custom, string? preset)
    {
        var d = Preset(preset);
        if (custom != null)
        {
            foreach (var k in Optional)
                if (custom.TryGetValue(k, out bool v)) d[k] = v;

            if (!custom.ContainsKey(Duty)
                && custom.TryGetValue(LegacyClassBoard, out bool legCb) && legCb)
                d[Duty] = true;
        }
        foreach (var k in Core) d[k] = true;
        return d;
    }
}

/// <summary>任务栏右键菜单里的一项。</summary>
public class TrayMenuItem
{
    /// <summary>显示文字；留空则用该命令的默认文字。</summary>
    public string Text { get; set; } = "";

    /// <summary>命令标识，取值见 <see cref="TrayCommands"/>。</summary>
    public string Command { get; set; } = "";

    public TrayMenuItem Clone() => new() { Text = Text, Command = Command };
}

/// <summary>
/// 任务栏右键菜单可用的命令清单。
/// <para>★ 菜单项只存"命令标识"，不存代码 / 路径：教室机之间会同步设置，
/// 存可执行路径等于给了别人一个远程执行入口。</para>
/// </summary>
public static class TrayCommands
{
    public const string Separator = "separator";
    public const string Panel = "panel";
    public const string UserCenter = "user";
    public const string LightMode = "light_mode";
    public const string BackdropSettings = "backdrop_settings";
    public const string DoodleRoot = "doodle_root";
    public const string ToggleSchedule = "toggle_schedule";
    public const string ToggleNotice = "toggle_notice";
    public const string ToggleHomework = "toggle_homework";
    public const string ToggleMissing = "toggle_missing";
    public const string BackdropSchedule = "backdrop_schedule";
    public const string BackdropHomework = "backdrop_homework";
    public const string BackdropMissing = "backdrop_missing";
    public const string BackdropOff = "backdrop_off";
    public const string ToggleHandBall = "toggle_handball";
    // r240：停止播报 / 退出从「固定项」改成普通可配置项 —— 顺序完全交给用户排，
    // 程序只在一条「退出」都排不出来时兜底补一条（见 MainWindow.RebuildTrayMenu）。
    public const string StopVoice = "stop_voice";
    public const string Exit = "exit";
    // r249b：贴桌面进默认菜单 —— 教师机 / 办公室机也要能随手开关，不再只在贴桌面态才补退出项。
    // 处于贴桌面态时 MainWindow 仍会在顶部无条件补一条「退出贴桌面」，双保险。
    public const string DeskPin = "desk_pin";
    // r249c：编辑态浮起 / 沉回（等价 Ctrl+Alt+E，热键被占用时的托盘兜底）
    public const string DeskPinEdit = "desk_pin_edit";
    // r249c：防误触锁定 / 解锁（等价 Ctrl+L）
    public const string ToggleLock = "toggle_lock";

    /// <summary>一条命令的默认文字与说明。</summary>
    public sealed class Def
    {
        public string Id = "";
        public string Label = "";
        public string Hint = "";
    }

    public static readonly Def[] All =
    {
        new() { Id = Panel,            Label = "打开控制面板", Hint = "显示主窗口" },
        new() { Id = LightMode,        Label = "轻量模式设置", Hint = "打开轻量模式窗：开启轻量并勾选要接管的项" },
        new() { Id = BackdropSettings, Label = "桌面背景设置", Hint = "打开「布局设置 › 桌面背景」，配置画到壁纸上的内容" },
        new() { Id = DeskPin,          Label = "贴桌面：开 / 关", Hint = "把控制面板压到桌面底层（课件一开就盖住它），再点一次退出" },
        new() { Id = DeskPinEdit,      Label = "浮起编辑 / 沉回", Hint = "贴桌面态下把窗口临时浮起来编辑，再点一次沉回桌面底层（等价 Ctrl+Alt+E）" },
        new() { Id = ToggleLock,       Label = "锁定 / 解锁", Hint = "切换防误触锁定（等价 Ctrl+L）；锁定时鼠标仍可见，只是点击被拦" },
        new() { Id = StopVoice,        Label = "停止播报",     Hint = "立即停止正在朗读的语音（不关提醒窗，也不改语音开关）" },
        new() { Id = Exit,             Label = "退出",         Hint = "完全退出程序（含所有悬浮窗）" },
        new() { Id = Separator,        Label = "—— 分隔线 ——", Hint = "只显示一条横线" },
        new() { Id = UserCenter,       Label = "用户中心",     Hint = "显示主窗口并切到「用户中心」标签" },
        new() { Id = DoodleRoot,       Label = "涂鸦板 ▸",     Hint = "展开成子菜单，列出已创建的黑板（新建 / 管理与显示设置里同一套）" },
        new() { Id = ToggleSchedule,   Label = "课表悬浮",     Hint = "开 / 关课表悬浮窗（勾选表示当前已开）" },
        new() { Id = ToggleNotice,     Label = "通知悬浮",     Hint = "开 / 关顶部通知跑马灯" },
        new() { Id = ToggleHomework,   Label = "作业悬浮",     Hint = "开 / 关作业公示便签" },
        new() { Id = ToggleMissing,    Label = "缺交悬浮",     Hint = "开 / 关缺交名单便签" },
        new() { Id = BackdropSchedule, Label = "当天课表 → 桌面背景", Hint = "把当天课表画到桌面壁纸上" },
        new() { Id = BackdropHomework, Label = "作业公示 → 桌面背景", Hint = "把作业公示画到桌面壁纸上" },
        new() { Id = BackdropMissing,  Label = "缺交名单 → 桌面背景", Hint = "把缺交名单画到桌面壁纸上" },
        new() { Id = BackdropOff,      Label = "取消桌面背景", Hint = "撤掉画在壁纸上的内容，并把它们恢复成悬浮窗" },
        new() { Id = ToggleHandBall,   Label = "手写悬浮球",   Hint = "开 / 关屏幕上的手写小圆（勾选表示当前已开）" }
    };

    public static Def? Find(string? id)
    {
        string key = (id ?? "").Trim();
        foreach (var d in All)
            if (string.Equals(d.Id, key, System.StringComparison.OrdinalIgnoreCase)) return d;
        return null;
    }

    public static bool IsValid(string? id) => Find(id) != null;

    public static string LabelOf(string? id) => Find(id)?.Label ?? "（未知命令）";

    public static string HintOf(string? id) => Find(id)?.Hint ?? "";

    /// <summary>
    /// 内置默认菜单（用户没配过时用它）：
    /// 打开控制面板 / 轻量模式设置 / 桌面背景设置 / 贴桌面：开 / 关 ── 停止播报 / 退出。
    /// <para>r249b：贴桌面移进默认 —— 默认状态仍是关的，但教师机 / 办公室机右键托盘就能随手开，
    /// 不必先钻进「布局与显示设置」。涂鸦板、用户中心、手写悬浮球仍不进默认。</para>
    /// </summary>
    public static System.Collections.Generic.List<TrayMenuItem> Defaults() => new()
    {
        new TrayMenuItem { Command = Panel },
        new TrayMenuItem { Command = LightMode },
        new TrayMenuItem { Command = BackdropSettings },
        new TrayMenuItem { Command = DeskPin },
        new TrayMenuItem { Command = DeskPinEdit },
        new TrayMenuItem { Command = ToggleLock },
        new TrayMenuItem { Command = Separator },
        new TrayMenuItem { Command = StopVoice },
        new TrayMenuItem { Command = Exit }
    };

    /// <summary>
    /// v1.0.36 及以前的内置默认：打开控制面板 / 用户中心 / 分隔线 / 手写悬浮球 / 退出。
    /// <para>★ 只用来回答一个问题：这份存档是「从没动过的默认」还是「用户自己排过」。
    /// 判据是命令序列逐项相同、且每一项都没改过显示文字 —— 改过名字就是他本人的意思，一律不算默认。</para>
    /// </summary>
    public static bool IsLegacyDefault(System.Collections.Generic.List<TrayMenuItem>? items)
    {
        if (items == null || items.Count != 5) return false;
        var seq = new[] { Panel, UserCenter, Separator, ToggleHandBall, Exit };
        for (int i = 0; i < seq.Length; i++)
        {
            if (!string.Equals((items[i].Command ?? "").Trim(), seq[i],
                    System.StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(items[i].Text)) return false;
        }
        return true;
    }

    /// <summary>
    /// r240 ~ r248 那版内置默认（面板 / 轻量模式 / 桌面背景 ── 停止播报 / 退出，6 项，无改名）。
    /// <para>★ r249b 把「贴桌面」加进默认菜单后，这类"从没动过"的存档也要自动升级，
    /// 否则老用户右键托盘永远看不到新入口。判据同 IsLegacyDefault：序列逐项相同且都没改过文字。</para>
    /// </summary>
    public static bool IsPreviousDefault(System.Collections.Generic.List<TrayMenuItem>? items)
    {
        if (items == null || items.Count != 6) return false;
        var seq = new[] { Panel, LightMode, BackdropSettings, Separator, StopVoice, Exit };
        for (int i = 0; i < seq.Length; i++)
        {
            if (!string.Equals((items[i].Command ?? "").Trim(), seq[i],
                    System.StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(items[i].Text)) return false;
        }
        return true;
    }

    /// <summary>
    /// r249b 那版默认（面板 / 轻量 / 桌面背景 / 贴桌面 ── 停止播报 / 退出，7 项无改名）。
    /// <para>r249c 往默认菜单加了「浮起编辑」「锁定 / 解锁」两条，这批"从没动过"的存档也要升级。</para>
    /// </summary>
    public static bool IsR249bDefault(System.Collections.Generic.List<TrayMenuItem>? items)
    {
        if (items == null || items.Count != 7) return false;
        var seq = new[] { Panel, LightMode, BackdropSettings, DeskPin, Separator, StopVoice, Exit };
        for (int i = 0; i < seq.Length; i++)
        {
            if (!string.Equals((items[i].Command ?? "").Trim(), seq[i],
                    System.StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(items[i].Text)) return false;
        }
        return true;
    }
}

/// <summary>悬浮课表底部的常用软件 / 文件夹快捷入口项。</summary>
public class QuickLaunchItem
{
    /// <summary>显示名称（留空则自动取文件 / 文件夹名）。</summary>
    public string Name { get; set; } = "";

    /// <summary>可执行文件(.exe/.bat/.lnk)或文件夹的完整路径。</summary>
    public string Path { get; set; } = "";

    /// <summary>true = 文件夹（用资源管理器打开）；false = 程序 / 文件（直接打开）。</summary>
    public bool IsFolder { get; set; }
}

/// <summary>
/// 本机改班审计记录（r263）。<b>只在本机</b>，不随数据包 / 设置下发。
/// <para>为什么必须留：改班是本机唯一会"把整屏内容换成另一个班"的操作，
/// 事后要能回答"谁在什么时候把八22 改成了八23"，否则串台了只能靠猜。</para>
/// </summary>
public class ClassKeyChangeRecord
{
    /// <summary>发生时刻（yyyy-MM-dd HH:mm:ss）。</summary>
    public string At { get; set; } = "";

    /// <summary>操作人（账号显示名 + 用户名）。</summary>
    public string By { get; set; } = "";

    /// <summary>操作时的角色（管理员 / 班主任 / 电教管理员 / 科任老师）。</summary>
    public string Role { get; set; } = "";

    /// <summary>改之前的班级。</summary>
    public string From { get; set; } = "";

    /// <summary>改之后的班级。</summary>
    public string To { get; set; } = "";

    /// <summary>是否清空了本机旧班的板报数据（作业 / 缺交 / 通知）。</summary>
    public bool ClearedBoard { get; set; }

    /// <summary>走的是哪条路径：ability（角色能力）/ timed / once / open（本机授权）。</summary>
    public string Source { get; set; } = "";
}
