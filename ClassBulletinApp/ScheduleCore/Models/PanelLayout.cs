namespace ScheduleCore.Models;

/// <summary>
/// 悬浮显示面板的布局与外观设置（课表窗 / 通知窗共用）。
/// Anchor：Left 左 / Right 右 / Top 上 / Bottom 下 / Center 居中。
/// </summary>
public class PanelLayout
{
    /// <summary>屏幕锚点位置（仅在没有自由坐标时作为回退；同时决定自动隐藏往哪条屏幕边滑出）。</summary>
    public string Anchor { get; set; } = "Right";

    /// <summary>
    /// 自由摆放的左上角 X（逻辑像素，可直接由鼠标拖动窗口写入）。
    /// 为 null 表示还没有拖动过，此时按 Anchor 贴边定位。
    /// </summary>
    public double? Left { get; set; }

    /// <summary>自由摆放的左上角 Y（逻辑像素）。</summary>
    public double? Top { get; set; }

    /// <summary>窗口逻辑宽度（像素）。&gt;0 时即为窗口宽度；&lt;=0 时回退整屏宽（宽度滑块 = 唯一决定因素）。</summary>
    public double Width { get; set; } = 400;

    /// <summary>窗口逻辑高度（像素）。</summary>
    public double Height { get; set; } = 720;

    /// <summary>整体不透明度 0.2~1.0（用于“自动隐藏”/普通置顶显示的基础透明度）。</summary>
    public double Opacity { get; set; } = 1.0;

    /// <summary>
    /// “置顶显示 / 常驻显示”时的窗口不透明度，1.0 = 完全不透明（默认）。
    /// <para>需要看底层内容时可在设置页手动调低（0.2~1.0）；旧版默认 0.55，升级时一次性改为 1.0。</para>
    /// </summary>
    public double OverlayOpacity { get; set; } = 1.0;

    /// <summary>是否置顶显示（默认 false：悬浮窗置于普通层级；点击「置顶」后才置顶）。</summary>
    public bool TopMost { get; set; }

    /// <summary>是否锁定（锁定后不能移动 / 缩放，仅课表悬浮窗使用；便签的锁定单独存于各自模型）。</summary>
    public bool Locked { get; set; }

    /// <summary>是否鼠标穿透（点击落到底层窗口，纯展示）。与 AutoHide 互斥。</summary>
    public bool ClickThrough { get; set; } = false;

    /// <summary>
    /// 鼠标移到面板上时自动把它变透明（默认开，仅通知条使用），鼠标离开恢复到
    /// <see cref="OverlayOpacity"/> / <see cref="Opacity"/>。
    /// <para>★ 判定必须靠全局光标轮询（GetCursorPos），不能靠 MouseEnter：
    /// 常驻显示默认是「鼠标穿透」，窗口本身收不到任何鼠标消息，MouseEnter 永远不会触发。</para>
    /// <para>★ 为什么需要它：常驻显示的通知条始终压在屏幕最上层，鼠标移过去时把它让开，
    /// 才能看清 / 操作底下的内容；离开又恢复，不必手动开关。</para>
    /// </summary>
    public bool HoverFade { get; set; }

    /// <summary>是否自动靠边隐藏（鼠标靠近屏幕边缘时滑出，离开后缩回）。与 ClickThrough 互斥。</summary>
    public bool AutoHide { get; set; } = false;

    /// <summary>上课时间自动隐藏：上课期间自动缩到屏幕边沿，只有把鼠标/触摸移到屏幕边沿才滑出（不影响上课用屏）。与 ClickThrough 互斥。</summary>
    public bool AutoHideDuringClass { get; set; } = false;

    /// <summary>
    /// 自动隐藏缩回后仍露在屏幕边沿的像素数。
    /// 0 = 完全移出屏幕（默认，最干净），大于 0 时保留一条可点击的细边。
    /// </summary>
    public double EdgePeek { get; set; }

    /// <summary>
    /// 屏幕边沿感应宽度（像素）：鼠标 / 触摸进入屏幕对应边沿这一范围内即滑出。
    /// 与 EdgePeek 相互独立，EdgePeek = 0 时也能被感应到。
    /// </summary>
    public double EdgeTrigger { get; set; } = 6;

    /// <summary>
    /// 历史字段（保留以兼容旧存档）。宽度现已完全由 Width 决定（Width&lt;=0 即整屏宽），
    /// 本字段不再参与宽度计算——否则旧存档里的 true 会强制整屏宽、让宽度滑块失效。
    /// </summary>
    public bool FullWidth { get; set; } = false;

    /// <summary>
    /// 顶部 / 底部通知条的水平位置（仅对 Top / Bottom 锚点有效）：
    /// Left 居左 / Center 居中（默认）/ Right 居右。宽度为 Width，Width&lt;=0 时回退整屏宽。
    /// </summary>
    public string HAnchor { get; set; } = "Center";

    /// <summary>通知字幕字号。
    /// <para>r259 起默认 28 → 24：24 在 1080p 的跑马灯视口里一行能多放下几个字，
    /// 老机器那份存在 settings.json 里的 28 由 <c>Store.UpgradeNotificationFontSizeDefault</c> 一次性迁过来。</para></summary>
    public double FontSize { get; set; } = 24;

    /// <summary>通知字幕字体（留空 = 系统默认微软雅黑）。</summary>
    public string FontFamily { get; set; } = "";

    /// <summary>通知字幕文字颜色（#RRGGBB，留空 = 白色）。</summary>
    public string TextColor { get; set; } = "";

    /// <summary>通知条背景色（#RRGGBB，留空 = 跟随界面主题的深色）。</summary>
    public string BarColor { get; set; } = "";

    /// <summary>
    /// 通知条<b>底色</b>不透明度 0.2~1.0（1.0 = 实色）。
    /// <para>★ 与 <see cref="Opacity"/> / <see cref="OverlayOpacity"/> 的区别：那两个是整窗透明度
    /// （<c>Window.Opacity</c>），一调连字一起变淡；本字段只把条子底色的 alpha 调低，
    /// <b>文字永远保持不透明</b>。和「提醒设置 → 弹出提醒卡」的 <c>PopupOpacity</c> 同一个口径
    /// （那边注释写的就是「只把卡片底色调淡，文字保持清晰」）。</para>
    /// <para>★ 为什么必须是独立字段而不是复用 Opacity：穿透态下 HoverFader 拿 Opacity 当基准值做
    /// HoldEnd 动画，把它调低会让"移上去让开"整个失效；而且整窗淡化时文字一起糊，正是要修的问题。</para>
    /// </summary>
    public double BarBgOpacity { get; set; } = 1.0;

    /// <summary>通知字幕滚动速度（像素/秒）。</summary>
    public double MarqueeSpeed { get; set; } = 120;

    /// <summary>
    /// 通知条左侧徽章：当天没有换课时，是否用最近的倒计时事件填空（r131）。
    /// <para>★ 只控制倒计时这一档；当天有换课时红色换课徽章始终显示，不受本开关影响
    /// ——换课是"今天就要执行的动作"，关掉倒计时不能把它一起关掉。</para>
    /// <para>默认 true（旧存档缺字段时按 true 反序列化），但徽章还要求本机有未过期倒计时事件才显示。</para>
    /// </summary>
    public bool ShowCountdownBadge { get; set; } = true;

    /// <summary>
    /// 通知编辑窗左列（编辑区）占总宽的比例，0 = 没拖过、用默认布局（右列固定 360）。
    /// <para>★ 只认 [0.40, 0.74]：越界说明是脏数据、或窗口被夹到很窄 —— 宁可回默认，
    /// 也不能把左列压成一条缝，那个窗里左列才是主工作区。</para>
    /// <para>★ 落在 <c>PanelLayout</c>（不是 AppSettings）是为了跟通知条观感放一起，
    /// 它本来就是这个窗口的"外观记忆"承载体。</para>
    /// </summary>
    public double EditSplitRatio { get; set; }

    /// <summary>是否已由用户拖动过（有自由坐标）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasFreePosition => Left.HasValue && Top.HasValue;
}
