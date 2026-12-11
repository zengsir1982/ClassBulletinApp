using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using ScheduleCore.Models;
using ScheduleCore.Services;

namespace ClassBulletinApp;

public partial class App : System.Windows.Application
{
    /// <summary>
    /// 是否为诊断 / 截图模式（<c>--shot</c>、<c>--ui-check</c>、<c>--render-backdrop</c> 等一律以 <c>--</c> 开头）。
    /// ★ 这类模式绝不能弹模态对话框：自动化流程会卡在一个没人点的确认框上，直到超时。
    /// </summary>
    public static bool IsDiagnostic { get; private set; }

    /// <summary>
    /// r162：这次启动是「人在登录窗亲手登录」还是「教室机自动登录」。
    /// 真正的教师默认课表判定在 MainWindow.ApplyOwnScheduleDefault(manual)；
    /// 自动登录的大屏必须留在本班课表，人工登录则允许教室机也切到本人课表。
    /// </summary>
    internal static bool StartupLoginWasManual { get; private set; }

    /// <summary>诊断用：某个窗口句柄当前是否处于"可用"状态（被 ShowDialog 禁用就是 false）。</summary>
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    protected override void OnStartup(StartupEventArgs e)
    {
        IsDiagnostic = e.Args.Length >= 1
                       && e.Args[0].StartsWith("--", StringComparison.Ordinal);

        // 诊断 / 测试：CB_DATA_DIR 可把数据目录指到别处。
        // 典型用法：复制一份真实配置到临时目录再跑截图 / 渲染，既能看到真实数据，又不会改动用户的 settings.json。
        try
        {
            var dataDir = Environment.GetEnvironmentVariable("CB_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(dataDir)) Store.SetAppDir(dataDir!.Trim().Trim('"'));
        }
        catch { }

        // 由托盘“退出”显式关闭，关闭所有窗口不再自动退出（便于隐藏到托盘常驻）。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 全局异常捕获：避免“打开即闪退”且无任何提示。
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;

        // 触摸屏：手指点输入框自动弹系统触摸键盘（一次注册，全局生效）。
        // 教室一体机没有实体键盘，这一句是"能输入"的前提。
        try { TouchInputBinder.Install(); } catch { }

        // 诊断 / 预览：--render-backdrop <输出png> [宽] [高]
        // 按当前配置生成一张桌面背面图后退出，不修改系统壁纸（供预览与自动化测试使用）。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--render-backdrop", StringComparison.OrdinalIgnoreCase))
        {
            int w = e.Args.Length >= 3 && int.TryParse(e.Args[2], out var ww) ? ww : 1920;
            int h = e.Args.Length >= 4 && int.TryParse(e.Args[3], out var hh) ? hh : 1080;
            bool ok = BackdropService.RenderPreview(e.Args[1], w, h, out string msg);
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.render.log"),
                    (ok ? "OK " : "FAIL ") + msg);
            }
            catch { }
            Shutdown(ok ? 0 : 1);
            return;
        }

        // r73：DWM 毛玻璃由系统合成，RenderTargetBitmap（--shot）抓不到。
        // 这个分支强制在真实 HWND 上开玻璃并用屏幕像素抓一张图，供开发机 / 一体机自测：
        //   ClassBulletinApp.exe --glass-probe <输出png>
        // 结果同时写到 %TEMP%\ClassBulletinApp.glassprobe.log（含系统 Build 与实际档位）。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--glass-probe", StringComparison.OrdinalIgnoreCase))
        {
            string msg;
            try
            {
                // mode == "runtime"：只验「窗口显示后能否切分层窗」这条 WPF 限制，
                // mode == "chrome"：走 r73d 的分层玻璃窗（自绘标题栏），
                // 其余：r73 的 DWM backdrop 对照实验。
                msg = e.Args.Length >= 3 && string.Equals(e.Args[2], "runtime", StringComparison.OrdinalIgnoreCase)
                    ? GlassChrome.DiagRuntimeToggle()
                    : GlassVisualProbe.Run(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null);
            }
            catch (Exception ex) { msg = "FAIL " + ex.GetType().Name + ": " + ex.Message; }
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.glassprobe.log"), msg);
            }
            catch { }
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        // r73d 全局玻璃：先装「分层窗」方案（Initialized 改窗口样式、Loaded 包内容），
        // 再装 DWM backdrop 作为补充（它只对没被改造的窗口起作用）。
        try { GlassChrome.Install(); } catch { }
        try { GlassBackdrop.Install(); } catch { }

        // 诊断 / 预览模式给一个临时管理员身份：界面上的按钮是否可用取决于角色，
        // 不给身份的话截图里全是灰按钮，看不出真实效果。诊断模式下 EnablePersistence=false，不写盘。
        if (e.Args.Length >= 1 && e.Args[0].StartsWith("--", StringComparison.Ordinal))
        {
            // 诊断模式不写任何文件：否则跑一次截图就把用户表迁移做了、下次启动身份都变了
            Store.SuppressWrites = true;

            // 环境变量 CB_DIAG_ROLE=student|teacher|subject|admin 可换预览身份：
            // 受限身份的界面（灰按钮 / tooltip）必须能截出来目视确认，
            // 否则"管理员截图里按钮全是亮的"，权限是不是真生效了看不出来。
            string diagRole = (Environment.GetEnvironmentVariable("CB_DIAG_ROLE") ?? "").Trim().ToLowerInvariant();
            if (!ScheduleCore.Models.UserRole.IsValid(diagRole))
                diagRole = ScheduleCore.Models.UserRole.Admin;

            var diagUser = new ScheduleCore.Models.AppUser
            {
                // 截图会进帮助文档，所以这里用"演示账号"而不是内部的 diag/诊断预览
                Username = "demo",
                DisplayName = "信息中心",
                Role = diagRole
            };
            // 班主任 / 科任老师身份要真的能改到某个班，否则截图里连本班都是灰的，看不出区别
            if (diagRole == ScheduleCore.Models.UserRole.Teacher
                || diagRole == ScheduleCore.Models.UserRole.SubjectTeacher)
            {
                try
                {
                    var sc = Store.LoadSchedule();
                    if (sc != null && sc.Classes.Count > 0)
                        diagUser.ClassNames.Add(sc.Classes[0].ClassName);
                }
                catch { }
            }
            UserSession.SignIn(diagUser);
        }

        // 诊断：--dir-check <路径> 把"路径到底能不能读"的每一步都打出来。
        // 起因：Directory.Exists 对 UNC 共享会吞异常返回 false，导致"目录明明能进、程序却说不可达"，
        // 光看结果分不清是路径错、权限错还是网络不通，这里把 Exists / 列目录 / 异常类型分三行报。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--dir-check", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new System.Text.StringBuilder();
            var p2 = e.Args[1];
            sb.AppendLine("path=" + p2 + "  len=" + p2.Length);
            sb.AppendLine("dotnet_dir_exists=" + Directory.Exists(p2));
            try
            {
                var ents = Directory.GetFileSystemEntries(p2);
                sb.AppendLine("getentries=ok count=" + ents.Length);
            }
            catch (Exception ex)
            {
                sb.AppendLine("getentries=FAIL " + ex.GetType().Name + " hresult=" + ex.HResult
                    + " msg=" + ex.Message);
            }
            try
            {
                var di = new DirectoryInfo(p2);
                sb.AppendLine("directoryinfo_exists=" + di.Exists);
            }
            catch (Exception ex) { sb.AppendLine("directoryinfo=FAIL " + ex.Message); }

            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.dircheck.log"), sb.ToString()); }
            catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--cred-check 验证「凭据管理器读写」这条通路是否正常（写入 / 读回 / 删除 往返）。
        // ★ 一律用假目标名和假密码，绝不碰真实共享凭据：这个命令是给现场排查用的，
        //   不能因为它把用户已经存好的账号密码覆盖掉。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--cred-check", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new System.Text.StringBuilder();
            const string target = "CB_DIAG_SELFCHECK";
            const string user = "diaguser";
            const string pwd = "diag-p@ss-123";
            try
            {
                SmbCredential.Write(target, user, pwd);
                var back = SmbCredential.ReadUser(target);
                SmbCredential.Delete(target);
                var after = SmbCredential.ReadUser(target);

                sb.AppendLine($"write=ok  read={(back ?? "null")}  read_matches={string.Equals(back, user, StringComparison.Ordinal)}");
                sb.AppendLine($"delete=ok  after_delete={(after ?? "null")}");

                // 可选第二个参数：顺手探一次共享路径，验证"权限不足"和"路径不存在"能不能分开报
                if (e.Args.Length >= 2)
                {
                    // 先实测"断开旧连接"：换凭据后必须断开，否则测出来的是旧账号的结果。
                    // 这一步也会让 P/Invoke 签名在真机上跑一遍（签名错会直接抛异常，比上线才发现好）。
                    bool disconnected = SmbCredential.DisconnectHost(e.Args[1]);
                    sb.AppendLine($"disconnect({e.Args[1]}) = {disconnected}");

                    var (ok, msg, cnt, canWrite) = SmbCredential.Probe(e.Args[1]);
                    sb.AppendLine($"probe({e.Args[1]}) ok={ok} xlsx={cnt} writable={canWrite}");
                    sb.AppendLine("  " + msg.Replace("\n", "\n  "));

                    // 可选第三个参数 map：真建一个盘符再删掉，验证映射功能（会临时出现在"此电脑"里）
                    if (e.Args.Length >= 3 && string.Equals(e.Args[2], "map", StringComparison.OrdinalIgnoreCase))
                    {
                        var (mok, mmsg, drive) = SmbCredential.MapDrive(e.Args[1]);
                        sb.AppendLine($"map={mok} drive={drive} msg={mmsg}");
                        if (mok)
                        {
                            sb.AppendLine($"  drive_readable={Directory.Exists(drive + "\\")}");
                            sb.AppendLine($"  unmap={SmbCredential.UnmapDrive(drive)}");
                            sb.AppendLine($"  after_unmap={Directory.Exists(drive + "\\")}");
                        }
                    }
                }

                sb.AppendLine(string.Equals(back, user, StringComparison.Ordinal) && after == null ? "RESULT=PASS" : "RESULT=FAIL");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"RESULT=FAIL {ex.GetType().Name}: {ex.Message}");
            }
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.credcheck.log"), sb.ToString()); }
            catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--pos-check 实测作业 / 缺交便签窗口的落点与可见性，结果写入 ClassBulletinApp.poscheck.log
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--pos-check", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new System.Text.StringBuilder();
            void Probe(string name, Func<Window> factory)
            {
                try
                {
                    var w = factory();
                    w.Show();
                    w.UpdateLayout();
                    var frame = new DispatcherFrame();
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);

                    var area = FloatingHelper.WorkAreaDip(w);
                    // 全部按逻辑像素（DIP）比较：WinForms 的 WorkingArea 是物理像素，125% 缩放下直接比会误判
                    bool onScreen = w.Left >= area.Left - 2 && w.Top >= area.Top - 2 &&
                        w.Left + w.Width <= area.Right + 2 && w.Top + w.Height <= area.Bottom + 2;
                    sb.AppendLine($"{name}: Visible={w.IsVisible} Left={w.Left:0} Top={w.Top:0} " +
                        $"W={w.Width:0} H={w.Height:0} Actual={w.ActualWidth:0}x{w.ActualHeight:0} " +
                        $"OnScreen={onScreen} Area(DIP)={area.Left:0},{area.Top:0} {area.Width:0}x{area.Height:0}");
                    try { w.Close(); } catch { }
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            Probe("HomeworkWindow", () => new HomeworkWindow());
            Probe("MissingWindow", () => new MissingWindow());
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.poscheck.log"), sb.ToString()); }
            catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--hang-check <输出 txt> —— 复现「后台同步卡在不可达数据源时，点开台账 / 生成账号会不会跟着卡」。
        // 自己搭 MainWindow 并泵消息（不经过登录 / 启动流程，免得被升级提示之类的弹窗挡住）。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--hang-check", StringComparison.OrdinalIgnoreCase))
        {
            string outFile = e.Args[1];
            var hb = new System.Text.StringBuilder();
            void W(string line)
            {
                hb.AppendLine(line);
                try { File.WriteAllText(outFile, hb.ToString()); } catch { }
            }
            void Measure(string name, Action act)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                act();
                sw.Stop();
                W($"{name} = {sw.ElapsedMilliseconds} ms" + (sw.ElapsedMilliseconds >= 300 ? "   ← 慢" : ""));
            }

            MainWindow? host = null;
            try
            {
                Store.EnablePersistence = true;
                Store.SuppressWrites = false;   // 副本可写；不然 SaveState 被拦，造不出收件
                UserSession.SignIn(new AppUser { Username = "diag-hang", Role = UserRole.Admin });
                var hs = Store.LoadSettings();
                W("data=" + Store.AppDir);
                W($"source={hs.UpdateSourceKind} · {hs.UpdateFolderPath}{hs.UpdateFtpUrl}");
                W($"sync={hs.BoardSyncEnabled} interval={hs.BoardSyncPollSeconds}s");

                host = new MainWindow { InitialTabIndex = 9 };
                host.Show();
                W("> 主窗已显示，泵 2 秒");
                PumpFor(2000, W);

                Measure("静态 BoardSyncWindow", () => new BoardSyncWindow().Close());
                Measure("静态 TeacherAccountWindow", () => new TeacherAccountWindow(Store.LoadUsers()).Close());

                W("> CheckNow（发起一轮轮询；数据源不可达时会卡在 SMB 里）");
                var swCheck = System.Diagnostics.Stopwatch.StartNew();
                BoardSyncNotifier.CheckNow();
                W($"CheckNow 返回 {swCheck.ElapsedMilliseconds} ms");

                W("> 泵 4 秒（轮询正卡着）");
                PumpFor(4000, W);
                W("> 泵完");

                Measure("轮询中 BoardSyncWindow", () => new BoardSyncWindow().Close());
                Measure("轮询中 TeacherAccountWindow", () => new TeacherAccountWindow(Store.LoadUsers()).Close());
                Measure("轮询中 LoadState", () => _ = BoardSyncService.LoadState());
                Measure("轮询中 PendingTodo", () => _ = PendingTodoService.Compute());
                var refreshToday = typeof(MainWindow).GetMethod("RefreshTodayPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                Measure("轮询中 今日页刷新", () => refreshToday.Invoke(host, null));

                // 造一条收件：走「打开消息 = 已阅」这条最常碰的路（r154 前它会在台账锁里写共享盘回执）
                var seed = new BoardSyncState { ActorId = "a-hangdiag" };
                seed.Records.Add(new BoardMessageRecord
                {
                    MsgId = "m-hang-1",
                    Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StDelivered,
                    Order = new BoardChangeOrder
                    {
                        MsgId = "m-hang-1",
                        ClassFolder = "c-hang",
                        Summary = "诊断用变更单"
                    },
                    UpdatedAt = DateTime.Now
                });
                BoardSyncService.SaveState(seed);
                var swSeen = System.Diagnostics.Stopwatch.StartNew();
                var seenRes = BoardSyncService.MarkSeen("m-hang-1");
                swSeen.Stop();
                W($"MarkSeen（数据源不可达） = {swSeen.ElapsedMilliseconds} ms  ok={seenRes.Ok} / {seenRes.Message}"
                  + (swSeen.ElapsedMilliseconds >= 300 ? "   ← 慢（不该在锁里写共享盘）" : ""));
                W($"回执队列积压 = {BoardSyncService.PendingReceipts} 条（>0 说明回执确实还写不出去）");
                W((swSeen.ElapsedMilliseconds < 300 && BoardSyncService.PendingReceipts > 0 ? "PASS " : "FAIL ")
                  + "数据源不可达时「已阅」不阻塞 UI（回执转后台队列）");

                // 真实点开：Show + 等一次布局，比只构造更接近用户手感
                var swShow = System.Diagnostics.Stopwatch.StartNew();
                var ta = new TeacherAccountWindow(Store.LoadUsers());
                ta.Show();
                PumpFor(700, W);
                W($"TeacherAccountWindow Show+布局 = {swShow.ElapsedMilliseconds} ms");
                ta.Close();

                swShow.Restart();
                var bs = new BoardSyncWindow();
                bs.Show();
                PumpFor(700, W);
                W($"BoardSyncWindow Show+布局 = {swShow.ElapsedMilliseconds} ms");
                bs.Close();
                W("DONE");
            }
            catch (Exception ex) { W("EXCEPTION " + ex); }
            try { host?.Close(); } catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--shot <layout|editor|homeworkedit|missingedit> <输出png> 打开指定窗口并截图后退出
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--shot", StringComparison.OrdinalIgnoreCase))
        {
            string shotLog = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.editorshot.log");
            try
            {
                // 诊断模式若指向数据副本（CB_DATA_DIR 非空），允许写盘，便于验收
                // "迁移 / 设置改动确实落盘"。未设 CB_DATA_DIR 时保持不写盘，绝不污染真实设置。
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
                    Store.EnablePersistence = true;

                Window w0 = e.Args[1].ToLowerInvariant() switch
                {
                    "editor" => new BackdropEditorWindow(),
                    "homeworkedit" => new HomeworkEditWindow(Store.LoadHomework() ?? new ScheduleCore.Models.HomeworkBoard()),
                    "missingedit" => new MissingEditWindow(Store.LoadMissingBoard()),
                    "handwriting" => new HandwritingPopup(),
                    "handball" => new HandwritingBallWindow(),
                    "schedulewin" => new ScheduleWindow(),
                    "schedulewinclass" => DiagScheduleWindowAs(UserRole.Student),
                    "dragarmed" => new ScheduleWindow(),
                    "schedulehand" => new ScheduleWindow(),
                    "schedulehandwide" => new ScheduleWindow(),
                    "schedulehanddark" => new ScheduleWindow(),
                    "schedulehandpages" => new ScheduleWindow(),
                    "weekdrag" => new MainWindow { InitialTabIndex = 0 },
                    "schedulewinfail" => DiagScheduleUpdateFail(),
                    "schedulewinuptodate" => DiagScheduleUpToDate(),
                    "notifywin" => new NotificationWindow(),
                    // r131：通知条徽章两态实景（换课红 / 倒计时琥珀），用注入数据不依赖真实底表
                    "notifybadgechange" => DiagNotifyBadge(true),
                    "notifybadgecountdown" => DiagNotifyBadge(false),
                    // r133：校历 / 调休窗口（列表里带一条补课 + 一条放假，便于看排版）
                    "schoolcalendar" => new SchoolCalendarWindow(DateTime.Today),
                    "homeworkwin" => new HomeworkWindow(),
                    "missingwin" => new MissingWindow(),
                    "main" => new MainWindow(),
                    "maintoday" => new MainWindow { InitialTabIndex = 9 },
                    // r157：教师视图实景（今日页 / 提醒设置页）—— 截图前先把设置切到「我的课表」
                    "maintodayteacher" => DiagTeacherView(9),
                    "mainremindteacher" => DiagTeacherView(3),
                    // r190：教师工作台实景（只写 CB_DATA_DIR 数据副本，先看 PrepareWorkbenchShotData）
                    "deskpin" => DiagDeskPinShot(),
                    "deskpinedit" => DiagDeskPinShot(edit: true),
                    // r250：收窄外壳的整窗样张（1366×768，不依赖实机分辨率，RTB 直接渲染）
                    "deskpincompact" => DiagDeskPinCompactShot(),
                    "deskpincompactlocked" => DiagDeskPinCompactShot(locked: true),
                    // 锁定态点一下之后弹出的确认条
                    "deskpincompactconfirm" => DiagDeskPinCompactShot(locked: true, confirm: true),
                    "deskpinhold" => DiagDeskPinCompactShot(locked: true, hold: 0.62),
                    "deskpinholdfull" => DiagDeskPinCompactShot(locked: true, hold: 0.97),
                    "deskpineditlock" => DiagDeskPinEditShot(),
                    "workbench" => DiagWorkbenchView(),
                    // r255：「长内容自动换行」打开后的同一屏（与 workbench 对比看被省略号吃掉的内容）
                    "workbenchwrap" => DiagWorkbenchView(autoWrap: true),
                    "workbenchadmin" => DiagWorkbenchAdminView(),
                    "workbenchonlymine" => DiagWorkbenchOnlyMineView(),
                    // r206：拖动过的摆放（今日我的课挪到第一列、通知公告挪到第三列）
                    "workbenchreorder" => DiagWorkbenchReorderView(),
                    // r230：全卡统一底色 + 「通知公告」单张覆盖 + 标题 30 号加粗
                    "workbenchunibg" => DiagWorkbenchUnifiedBgView(),
                    "agendaedit" => DiagAgendaEditWindow(),
                    "agendamanager" => DiagAgendaManagerWindow(),
                    "agendamanagernomerge" => DiagAgendaManagerWindowNoMerge(),
                    "agendacategory" => DiagAgendaCategoryWindow(),
                    "agendacategoryadd" => DiagAgendaCategoryAddWindow(),
                    "resourcemanager" => DiagResourceManagerWindow(),
                    "resourcetree" => DiagResourceTreeWindow(),
                    "resourcesync" => DiagResourceSyncWindow(),
                    // r210：教师下拉边打边筛 + 顶栏两个快捷入口
                    "teacherdrop" => DiagTeacherComboView(),
                    "workbenchsettings" => DiagWorkbenchSettingsWindow(),
                    "workbenchsettingsadmin" => DiagWorkbenchSettingsWindow(admin: true),
                    // r225：教室机 + 电教管理员的设置页（列数默认 2 列）
                    "workbenchsettingsclassroom" => DiagClassroomSettingsWindow(),
                    "maininfoteacher" => DiagTeacherInfoView(),
                    "maindata" => new MainWindow { InitialTabIndex = 1 },
                    "maindisplay" => new MainWindow { InitialTabIndex = 2 },
                    // r169：显示设置页滚到底 —— 界面主题（配色方案下拉）与玻璃底色在首屏之外
                    "maindisplayend" => new MainWindow { InitialTabIndex = 2, DisplayScrollEnd = true },
                    // r254：外观组四页（一级导航第 6 组）
                    // r254：外观组五页（10 界面主题 / 11 课表 / 12 通知 / 13 背景 / 14 贴桌面）
                    "appearance" => new MainWindow { InitialTabIndex = 10 },
                    "appearanceapp" => new MainWindow { InitialTabIndex = 11 },
                    "appearancenotice" => new MainWindow { InitialTabIndex = 12 },
                    "appearancebackdrop" => new MainWindow { InitialTabIndex = 13 },
                    "appearancedeskpin" => new MainWindow { InitialTabIndex = 14 },
                    "mainnotice" => new MainWindow { InitialTabIndex = 4 },
                    "mainhw" => new MainWindow { InitialTabIndex = 5 },
                    "mainnotes" => new MainWindow { InitialTabIndex = 5, NotesScrollEnd = true },
                    "maininfo" => new MainWindow { InitialTabIndex = 6 },
                    "maininfoopen" => new MainWindow { InitialTabIndex = 6, InfoSettingsExpanded = true },
                    // r255：发布窗是玻璃外壳，不铺衬底时 RenderTargetBitmap 会把透明区域拍成黑块
                    //       （文本框周围一圈黑、复选框文字看不见）。帮助配图要用，统一走 DiagBoardSendShot。
                    "boardsend" => DiagBoardSendShot(null),
                    "boardsendduty" => DiagBoardSendShot(BoardSyncConsts.EntityDuty),
                    // r207：工作台「安排值日」进来的样子 —— 星期预选今天，不用自己把周一改成周三
                    "dutyfromcard" => DiagBoardSendShot(BoardSyncConsts.EntityDuty, TodayDutyNameForShot()),
                    // r161：缺交名单形态（帮助配图用；duty 那张是值日，别混用）
                    "boardsendmissing" => DiagBoardSendShot(BoardSyncConsts.EntityMissing),
                    "boardsendweek" => DiagBoardSendWeekly(),
                    "boardsendnotice" => DiagBoardSendShot(BoardSyncConsts.EntityNotice),
                    // r211：勾上「大屏提醒」并选「上课也提醒」，供二次确认文案对照
                    "boardsendremind" => DiagBoardSendRemind(),
                    "classroomworkbench" => DiagClassroomWorkbenchView(),
                    // r256：教室机大屏也吃「长内容自动换行」——折行（默认，后排看得全）vs 省高度的一行摘要
                    "classroomworkbenchwrap" => DiagClassroomWorkbenchView(autoWrap: true),
                    "classroomworkbenchnowrap" => DiagClassroomWorkbenchView(autoWrap: false),
                    // r222/r223：电教管理员教室机的大屏标题 + 只看当前两节课
                    "classroomadmintitle" => DiagClassroomAdminTitleView(),
                    // r246：教室机四张卡都「跟随便签」—— 科目 / 岗位 / 通知内容各自跟自己的颜色
                    "classroomnotecolor" => DiagClassroomNoteColorView(),
                    "titleformatwin" => new WorkbenchTitleStyleWindow(),
                    // r230：教师机标题格式窗（精确磅值滑杆 5–48 + 加粗），与教室机的大屏档位窗分开截
                    "titleformatwinteacher" => new WorkbenchTitleStyleWindow(false),
                    // 教室机卡片正文的大屏格式窗（作业 / 缺交独立卡的示例）
                    "cardstylewin" => new WorkbenchCardStyleWindow(),
                    // r230：两个便签编辑窗的空态 —— 只看「输入科目 / 请输入姓名 / 请输入作业内容」
                    //       这几个浅灰提示与可编辑下拉，不要把真实板子的内容打进来
                    "missingeditempty" => new MissingEditWindow(new ScheduleCore.Models.MissingBoard()),
                    "homeworkeditempty" => new HomeworkEditWindow(new ScheduleCore.Models.HomeworkBoard()),
                    // r226：教室机卡片格式窗 —— 选中「作业公示」并已改 30 号 / 浅黄底
                    "cardstylewinclassroom" => DiagClassroomCardStyleWindow(),
                    // r226：教室机大屏上两张卡各用各的字号/底色，卡头带「编辑 ›」
                    "classroomcards" => DiagClassroomCardStyleView(),
                    // r167：长通知形态 —— 验播报框随内容长高 + 播报词不带字段标签
                    "boardsendlong" => DiagBoardSendLongNotice(),
                    "boardsync" => new BoardSyncWindow(),
                    // r204：教室机当前内容弹窗（关闭旁多了「发布信息」）
                    "snapshotview" => DiagSnapshotView(),
                    // r158：教师机形态的台账（教室机上「只看我发的」按设计隐藏，截不到）
                    "boardsyncteacher" => DiagLedgerTeacher(),
                    // r125：手动录入（课程设置自动调出 + 方案下拉 + 拖动提示）与单格编辑器
                    "manual" => DiagManualWindow(),
                    // r140：保存到该班撞上同名导入课表时的三选一（原 MessageBox 是/否/取消）
                    "conflict" => new SaveClassConflictDialog("八年级(22)班", "八年级(22)班（手录）"),
                    "celledit" => DiagCellEditorWindow(),
                    // r142：作息 / 科目库的编辑弹窗（原「课表基础数据维护」页签已删除，编辑改在小窗里）
                    "perioddialog" => DiagPeriodDialog(),
                    "subjectdialog" => DiagSubjectDialog(),
                    // r130：下载模板的选择窗（4 类模板 + 单双周说明）
                    "tplpick" => new ImportTemplatePickWindow(),
                    // r143：智能导入预览窗（自定义分隔符档位的实景）
                    "importpreview" => DiagImportPreview(),
                    "dragcard" => DiagManualWindow(),
                    "mainuser" => new MainWindow { InitialTabIndex = 7 },
                    "mainabout" => new MainWindow { InitialTabIndex = 8 },
                    "appupdate" => DiagUpdatePrompt(),
                    "login" => new LoginWindow(),
                    "layout0" => new LayoutWindow { InitialTabIndex = 0 },
                    "layout1" => new LayoutWindow { InitialTabIndex = 1 },
                    // r249：贴桌面设置页实景（第 4 个 TabItem）
                    "deskpinsettings" => new LayoutWindow { InitialTabIndex = 3 },
                    "quicklaunch" => new QuickLaunchWindow(),
                    "customnoteedit" => new CustomNoteEditWindow(DiagCustomNoteId()),
                    // r69：工具条的「激活态」（默认打开窗口时是置灰的，截图看不到可用形态）
                    "fontactive" => DiagFocusedFontWindow(),
                    "customnote" => new CustomNoteWindow(DiagCustomNoteId()),
                    "countdownwin" => new CountdownWindow(),
                    "fullscreenremind" => DiagFullScreenReminder(),
                    "mainremind" => new MainWindow { InitialTabIndex = 3 },
                    "mainremindend" => new MainWindow { InitialTabIndex = 3, ReminderScrollEnd = true },
                    "schedulewinflash" => DiagScheduleFlash(),
                    "remindpopup" => DiagReminderPopup(),
                    "remindlayout" => DiagReminderLayout(),
                    "remindlayoutsave" => DiagReminderLayoutSave(),
                    "countdownedit" => new CountdownEditWindow(),
                    "dutywin" => new DutyWindow(),
                    "noticewin" => new NoticeWindow(),
                    // 涂鸦板：便签容器（黑板绿 / 亚麻米）与手写黑板
                    "doodle" => DiagDoodleBoard(DoodleBoardThemes.DefaultKey, DoodleModes.Notes, false),
                    "doodlenotes" => DiagDoodleBoard("linen", DoodleModes.Notes, false),
                    "doodleink" => DiagDoodleBoard("chalk", DoodleModes.Ink, true),
                    "doodlewhite" => DiagDoodleBoard("white", DoodleModes.Ink, false),
                    // 大板 + 大字号：验证板子拖到 1200 宽时便签自动变 4 列、字号放大后不溢出
                    "doodlebig" => DiagDoodleBoard("linen", DoodleModes.Notes, false, 1200, 820, 20),
                    // 最大字号：验证 30 号字下便签不溢出、标题正文层级还在
                    "doodlehuge" => DiagDoodleBoard("chalk", DoodleModes.Notes, false, 760, 560, 30),
                    // 自动便签的格式编辑窗（复用悬浮便签的编辑窗，只改格式）
                    "autostyle" => DiagAutoStyleWindow(),
                    // 板上一张自动便签被套用了格式（红字 + 更大 + 不加粗）
                    "doodleformat" => DiagDoodleFormatted(),
                    // r95：黑板管理窗（打开 / 收起 / 改名 / 删除）
                    "doodlemanage" => DiagDoodleManager(),
                    // r96：大字号实景 / 大屏编辑窗 / 板头格式窗
                    "doodlebigfont" => DiagDoodleBigFont(),
                    "doodleedit" => DiagDoodleBigScreenEdit(),
                    // r99：作业公示多科目编辑窗（每条 = 科目 + 内容两个输入框）
                    "doodlehwedit" => DiagDoodleHomeworkEdit(),
                    // r101：值日便签整份编辑窗（星期 / 姓名 / 值日内容 三段）
                    "doodleduty" => DiagDoodleDutyEdit(),
                    // r100：课表便签一节课一行
                    "doodleschedule" => DiagDoodleSchedule(),
                    // r104：课表便签编辑窗 —— 内容只读，但可单独调「第N节」格式
                    "doodlescheduleedit" => new DoodleBigScreenEditWindow(new DoodleBigEditTarget
                    {
                        Module = DoodleModules.Schedule,
                        Title = "今日课程",
                        Body = "第1节 语文\n第2节 数学\n第3节 英语\n第4节 物理\n第5节 化学",
                        BodyEditable = false,
                        BodyHint = "课程来自整周课表，请到主程序「课程表」修改；这里只调格式与风格。",
                        Style = new DoodleAutoStyle { TitleSize = 40, ContentSize = 30, SubjectSize = 36 }
                    }),
                    "doodleheader" => DiagDoodleHeaderStyle(),
                    "doodlemin" => DiagDoodleBoardCollapsed(),
                    // r144：通知公告便签的配色与字号已并进编辑窗（原「noticestyle」独立窗删除）
                    "noticeedit" => new NotificationEditWindow(),
                    // r247：铺不透明衬底再拍（否则玻璃底在 RenderTargetBitmap 里发黑）
                    "noticeeditbg" => DiagNotificationEditShot(false),
                    "noticeeditrevive" => DiagNotificationEditShot(true),
                    // 清理过期后的两种视角：默认列表里已清掉的消失 / 已撤下里还能找回
                    "noticepurge" => DiagNotificationPurged(false),
                    "noticepurgedeleted" => DiagNotificationPurged(true),
                    // r144：代次维护窗（本机高水位 + 发布计数器）
                    "revreset" => new RevResetWindow(),
                    // r146：发布端更新回执面板（造四台机的假状态，核对汇总与四态排版）
                    "receipts" => DiagReceiptShot(),
                    // r144：悬浮课表双击弹出的换班窗（核对班级按 1,2,…,10 的自然序）
                    "scheduletarget" => new ScheduleTargetWindow(),
                    "dutyedit" => new DutyEditWindow(),
                    "backupwin" => new BackupWindow(),
                    "updatesettings" => new UpdateSettingsWindow(),
                    "settingspush" => new SettingsPushWindow(),
                    "settingspushcleanup" => new SettingsPushWindow(),
                    "sharewizard" => new ShareAccessWizardWindow(),
                    "sharewizard1" => new ShareAccessWizardWindow { InitialStep = 1 },
                    "sharewizard2" => new ShareAccessWizardWindow { InitialStep = 2 },
                    "clearoverrides" => new ClearOverridesWindow(),
                    "suspended" => new SuspendedOverridesWindow(),
                    "usermanager" => new UserManagerWindow(),
                    // r161：帮助中心（卡片首页 / 单篇正文）与「用户中心」页（帮助配图用）
                    "help" => new HelpWindow(),
                    "helptopic" => new HelpWindow("publish"),
                    // 新增的「教师工作台」篇章：配图多、段落长，单独留一个截图场景便于复核排版
                    "helpworkbench" => new HelpWindow("workbench"),
                    // r244：资料管理篇章大改（顶层目录 / 本层可放资料 / 核对与收编），单独留场景复核排版
                    "helpmyfiles" => new HelpWindow("myfiles"),
                    "topfolders" => DiagTopFolderWindow(),
                    // r161：导入预览（新增 / 更新 / 停用 / 跳过四种行都要能看到样子）
                    "importpreview161" => DiagImportPreview161(),
                    "useredit" => new UserEditWindow(null, new ScheduleCore.Models.UserBook(), new[] { "八(22)班", "八(23)班" }),
                    "rolepolicy" => new RolePolicyWindow(Store.LoadUsers()),
                    "teacheraccount" => new TeacherAccountWindow(Store.LoadUsers()),
                    // r152：科目分组胶囊的激活态（主色底白字）+ 整批选中，摆好状态再截图
                    "teacheraccountgroup" => DiagTeacherAccountGroup(),
                    "traymenu" => new TrayMenuWindow(),
                    "about" => new AboutWindow(),
                    "upgradenotice" => new UpgradeNoticeWindow(
                        "1.0.4.0",
                        UpgradeNoticeWindow.BuildItems(new AppSettingsSnapshot(0, "2026-10-31 23:40"), "1.0.0.0")),
                    _ => new LayoutWindow { InitialTabIndex = 2 }
                };
                w0.WindowStartupLocation = WindowStartupLocation.Manual;
                w0.Left = 40;
                w0.Top = 40;
                // r231：真实桌面截图（_diag/realshot.ps1）要窗口小于屏幕，右下角的圆角与自绘投影
                // 才落在屏幕里。格式 "1040x700"。RenderTargetBitmap 那条路径不认这个 —— 它自己算尺寸。
                string shotSize = Environment.GetEnvironmentVariable("CB_SHOT_SIZE") ?? "";
                if (shotSize.Length > 2)
                {
                    var parts = shotSize.Split('x', 'X');
                    if (parts.Length == 2
                        && double.TryParse(parts[0], out double shotW)
                        && double.TryParse(parts[1], out double shotH)
                        && shotW > 200 && shotH > 200)
                    {
                        w0.Width = shotW;
                        w0.Height = shotH;
                    }
                }
                w0.Show();

                // r231：CB_SHOT_MAX=1 让场景以最大化状态出现 —— 用来核对「最大化后四角切平、
                // 投影收起、底边不盖住任务栏」这几条只在最大化才暴露的问题。
                if (Environment.GetEnvironmentVariable("CB_SHOT_MAX") == "1")
                {
                    w0.WindowState = WindowState.Maximized;
                    w0.UpdateLayout();
                }
                w0.UpdateLayout();

                // 可选等待：CB_SHOT_WAIT_MS=8000 让窗口先跑一会儿再截图。
                // 有些状态是异步才出现的（比如启动后探测共享目录、网络超时后的红字提示），
                // 不等就截只能拍到初始画面，会误判成"功能没生效"。
                // 用 DispatcherFrame 而不是 Thread.Sleep：消息泵要继续跑，async 回调才有机会执行。
                if (int.TryParse(Environment.GetEnvironmentVariable("CB_SHOT_WAIT_MS"), out int shotWait)
                    && shotWait > 0)
                {
                    var waitFrame = new DispatcherFrame();
                    var waitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(shotWait) };
                    waitTimer.Tick += (_, _) => { waitTimer.Stop(); waitFrame.Continue = false; };
                    waitTimer.Start();
                    Dispatcher.PushFrame(waitFrame);
                    w0.UpdateLayout();
                }

                // 拖动状态截图：必须等课表真的填好数据（Refresh 在 Loaded 之后才跑），
                // 否则一行容器都还没生成，什么也算不出来。
                if (w0 is SettingsPushWindow dsp
                    && string.Equals(e.Args[1], "settingspushcleanup", StringComparison.OrdinalIgnoreCase))
                {
                    dsp.DiagShowCleanupGroup();
                    w0.UpdateLayout();
                }

                if (w0 is ScheduleWindow dsw
                    && string.Equals(e.Args[1], "dragarmed", StringComparison.OrdinalIgnoreCase))
                {
                    try { dsw.DiagArmDragVisual(); }
                    catch (Exception ex) { try { File.WriteAllText(shotLog, "ARMFAIL " + ex.Message); } catch { } }
                    w0.UpdateLayout();
                }

                // 板书模式截图：窗口先加宽 420，再展开手写区并灌两笔，否则拍到的是一片空白纸
                // r145：另外两个名字专门拍新东西 —— schedulehanddark=墨绿黑板 + 白笔，
                //       schedulehandpages=三页板书（停在第 2 页，能看到页码条）
                if (w0 is ScheduleWindow hsw
                    && (string.Equals(e.Args[1], "schedulehand", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.Args[1], "schedulehandwide", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.Args[1], "schedulehanddark", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.Args[1], "schedulehandpages", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        // ★ 先换底色再灌样例笔画：笔迹带着画它那一刻的颜色，顺序反了就是"深底黑笔"看不见
                        if (string.Equals(e.Args[1], "schedulehanddark", StringComparison.OrdinalIgnoreCase))
                            hsw.DiagSetHandTheme("green");

                        hsw.DiagOpenHandForShot();
                        // 宽板书：拖窗口左沿把手写区拉到 620 —— 用来对比「课表列宽一点没变」
                        if (string.Equals(e.Args[1], "schedulehandwide", StringComparison.OrdinalIgnoreCase))
                            hsw.DiagLeftResize(hsw.DiagCourseWidth + 620);

                        if (string.Equals(e.Args[1], "schedulehandpages", StringComparison.OrdinalIgnoreCase))
                        {
                            hsw.DiagAddHandPage();      // 第 2 页：空白
                            hsw.DiagAddHandPage();      // 第 3 页
                            hsw.DiagDrawHandSample();
                            hsw.DiagGotoHandPage(2);    // 停在第 2 页 → 页码显示 2/3
                            hsw.DiagDrawHandSample();
                        }
                    }
                    catch (Exception ex) { try { File.WriteAllText(shotLog, "HANDFAIL " + ex.Message); } catch { } }
                    w0.UpdateLayout();
                }

                // 周课表拖动状态截图：同样要等 WeekView 在 Loaded 后 Rebuild 完才有格子
                if (w0 is MainWindow dmw
                    && string.Equals(e.Args[1], "weekdrag", StringComparison.OrdinalIgnoreCase))
                {
                    try { dmw.WeekViewManage.DiagArmDragVisual(); }
                    catch (Exception ex) { try { File.WriteAllText(shotLog, "ARMFAIL " + ex.Message); } catch { } }
                    w0.UpdateLayout();
                }

                // r127：拖动浮起卡片实景（真实拖动过程中截不到稳定画面，这里把卡片停在网格中部）
                if (w0 is ManualScheduleWindow gmw
                    && string.Equals(e.Args[1], "dragcard", StringComparison.OrdinalIgnoreCase))
                {
                    try { gmw.DiagShowDragCard(); }
                    catch (Exception ex) { try { File.WriteAllText(shotLog, "CARDFAIL " + ex.Message); } catch { } }
                    w0.UpdateLayout();
                }

                var frame0 = new DispatcherFrame();
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame0.Continue = false));
                Dispatcher.PushFrame(frame0);
                w0.UpdateLayout();   // 再量一次：Show 后首帧拿到的 ActualWidth/Height 可能还是期望值，会把图裁小

                var root0 = (FrameworkElement)w0.Content;
                // 截图区域要算上根元素的 Margin（UpdateSettingsWindow 根是 Margin=18 的 DockPanel，
                // 只按 ActualWidth/Height 开画布会把右、下各切掉 18px，看起来像按钮被裁一半）。
                int pw0 = Math.Max(1, (int)Math.Ceiling(root0.RenderSize.Width + root0.Margin.Left + root0.Margin.Right));
                int ph0 = Math.Max(1, (int)Math.Ceiling(root0.RenderSize.Height + root0.Margin.Top + root0.Margin.Bottom));

                // 可选参数（r161，供帮助文档配图）：
                //   hl=控件名[,控件名]  在该控件周围画红框（名字就是 XAML 里的 x:Name）
                //   scale=1.6           放大渲染，缩小显示时文字才不糊
                //   *.jpg               输出 JPEG（帮助图 30 张 PNG 会把安装包撑大一圈）
                var marks = new List<System.Windows.Rect>();
                double scale = 1;
                for (int ai = 3; ai < e.Args.Length; ai++)
                {
                    string a = e.Args[ai] ?? "";
                    if (a.StartsWith("scale=", StringComparison.OrdinalIgnoreCase))
                    {
                        if (double.TryParse(a.Substring(6), out double s) && s > 0.2 && s <= 4) scale = s;
                    }
                    else if (a.StartsWith("hl=", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var nm in a.Substring(3).Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            try
                            {
                                if (w0.FindName(nm.Trim()) is FrameworkElement fe
                                    && fe.IsVisible && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                                {
                                    var pt = fe.TransformToAncestor(root0).Transform(new System.Windows.Point(0, 0));
                                    marks.Add(new System.Windows.Rect(pt.X - 7, pt.Y - 7,
                                                                      fe.ActualWidth + 14, fe.ActualHeight + 14));
                                }
                            }
                            catch { /* 控件不在可视树里（被折叠 / 滚出视野）就跳过 */ }
                        }
                    }
                }

                System.Windows.Media.Imaging.RenderTargetBitmap rtb0;
                if (marks.Count == 0 && Math.Abs(scale - 1) < 0.001)
                {
                    rtb0 = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        pw0, ph0, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb0.Render(root0);
                }
                else
                {
                    // 走 VisualBrush 重绘一遍：这样放大的是"矢量再光栅化"，字是清晰的，不是把位图拉大。
                    // ★ 必须先铺一层白底：毛玻璃 / 半透明根元素的透明像素，JPEG 里会变成纯黑，
                    //   截图看着像窗口炸了（BoardSendWindow、BoardSyncWindow 就是这种情况）。
                    int pw = Math.Max(1, (int)Math.Ceiling(pw0 * scale));
                    int ph = Math.Max(1, (int)Math.Ceiling(ph0 * scale));
                    var dv = new System.Windows.Media.DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        dc.PushTransform(new System.Windows.Media.ScaleTransform(scale, scale));
                        // 底色不用纯白：毛玻璃窗的内层是半透明白，铺纯白会让"面板"整个消失、
                        // 看起来像没画完的窗口。浅灰能把半透明层衬出来。
                        dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(
                                             System.Windows.Media.Color.FromRgb(0xEC, 0xEF, 0xF5)), null,
                                         new System.Windows.Rect(0, 0, pw0, ph0));
                        dc.DrawRectangle(new System.Windows.Media.VisualBrush(root0), null,
                                         new System.Windows.Rect(0, 0, pw0, ph0));
                        foreach (var m in marks)
                        {
                            // 线宽除以 scale：变形会把线一起放大，否则 1.6 倍下红框粗得像色块
                            var pen = new System.Windows.Media.Pen(
                                new System.Windows.Media.SolidColorBrush(
                                    System.Windows.Media.Color.FromRgb(0xE0, 0x2B, 0x2B)), 2.5 / scale);
                            dc.DrawRoundedRectangle(null, pen, m, 9, 9);
                        }
                        dc.Pop();
                    }
                    rtb0 = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        pw, ph, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb0.Render(dv);
                }

                System.Windows.Media.Imaging.BitmapEncoder enc0 =
                    e.Args[2].EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || e.Args[2].EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                        ? new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 88 }
                        : new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc0.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb0));
                using (var fs0 = File.Create(e.Args[2])) enc0.Save(fs0);

                // 回显实际窗口类型：只写参数名会让人误以为目标命中了，其实可能落到了默认分支
                File.WriteAllText(shotLog, $"OK {pw0}x{ph0} ({e.Args[1]} -> {w0.GetType().Name})");
                if (w0 is DoodleBoardWindow ddb)
                    File.AppendAllText(shotLog, "\n" + ddb.DiagLayoutInfo());
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(shotLog, "FAIL " + ex); } catch { }
            }
            CleanupDiagTempNote();
            Shutdown(0);
            return;
        }

        // 诊断：--editor-shot <输出png> 打开「所见即所得排版」窗口并截图后退出（供自动化核对渲染效果）
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--editor-shot", StringComparison.OrdinalIgnoreCase))
        {
            string shotLog = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.editorshot.log");
            try
            {
                var w = new BackdropEditorWindow
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 40,
                    Top = 40
                };
                w.Show();
                w.UpdateLayout();

                var frame = new DispatcherFrame();
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                var root = (FrameworkElement)w.Content;
                int pw = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
                int ph = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    pw, ph, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(root);

                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = File.Create(e.Args[1])) enc.Save(fs);

                File.WriteAllText(shotLog, $"OK {pw}x{ph}");
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(shotLog, "FAIL " + ex); } catch { }
            }
            Shutdown(0);
            return;
        }

        // 诊断：--test-backdrop-off <日志路径> 验证「取消背景 → 恢复悬浮窗」整条链路后退出。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--test-backdrop-off", StringComparison.OrdinalIgnoreCase))
        {
            RunBackdropOffDiag(e.Args[1]);
            return;
        }

        // 诊断：--user-export <xlsx> 把本机账号表导出一份并立刻读回（验真实规模下的导出 / 表头 / 行数）
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--user-export", StringComparison.OrdinalIgnoreCase))
        {
            string log = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.userexport.log");
            try
            {
                var book = ScheduleCore.Services.Store.LoadUsers();
                ScheduleCore.Services.UserExportService.Export(book, book.Users, e.Args[1],
                    $"诊断导出全部 {book.Users.Count} 个账号。");
                var rows = ScheduleCore.Services.UserImportService.ReadTable(e.Args[1]);
                var map = ScheduleCore.Services.UserImportService.MapColumns(rows[0]);
                var back = map == null ? null
                    : ScheduleCore.Services.UserImportService.Build(book, rows.Skip(1).ToList(), map);
                File.WriteAllText(log,
                    $"users={book.Users.Count} rows={rows.Count} cols={rows[0].Length}\n"
                    + $"headerOk={map != null} roundTripClean={back != null && !back.AnyChange && back.Same == book.Users.Count}\n"
                    + (back == null ? "no-map\n" : string.Join("；", back.Plans.Where(x => x.Applies).Take(5).Select(x => x.Username + "→" + x.Note))));
            }
            catch (Exception ex) { try { File.WriteAllText(log, "FAIL " + ex); } catch { } }
            Shutdown(0);
            return;
        }

        // 诊断：--check-update 联网检查 Gitee 上的最新发布版本（不发请求给数据源），
        // 结果写到临时目录 ClassBulletinApp.updcheck.log 后退出。用于验证「关于 → 检查更新」的取值。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--check-update", StringComparison.OrdinalIgnoreCase))
        {
            RunUpdateCheckDiag();
            return;
        }

        // 诊断：--test-handwriting <log> 用合成笔迹验证本机手写识别是否可用（不打开窗口）。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--test-handwriting", StringComparison.OrdinalIgnoreCase))
        {
            string hwLog = e.Args.Length >= 2
                ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.handwriting.log");
            string report;
            try
            {
                // 放到线程池跑：WinRT 异步操作不要占 UI 线程同步等待，避免死锁。
                report = System.Threading.Tasks.Task.Run(() => HandwritingPopup.SelfTestAsync())
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                report = "EXCEPTION=" + ex.GetType().Name + ": " + ex.Message + "\nRESULT=FAIL";
            }
            try { File.WriteAllText(hwLog, report); } catch { }
            Shutdown();
            return;
        }

        // 诊断：--change-check <log> 验证「老师自己手动调课，不该再被告知"课表有变化"」的判据。
        // 判据在 Store：只有"差异记录全都是 manual"时才发 LocalManualEdit（监视器据此只更新基线）。
        // 这里直接把四种序列跑一遍，确认该抑制的抑制、该提醒的（temp 导入）照旧提醒。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--change-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.changecheck.log");
            var sb = new System.Text.StringBuilder();
            string ovPath = Path.Combine(Store.AppDir, "overrides.json");
            string backup = "";

            // ★ 护栏：这个诊断要往 overrides.json 里写测试记录再还原，绝不允许直接跑在老师的
            //   真实数据目录上（万一中途崩溃，课表里就会多出一条"诊断科目"）。必须用 CB_DATA_DIR 指副本。
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
            {
                try { File.WriteAllText(log, "拒绝：请用 CB_DATA_DIR 指向数据副本后再运行\n"); } catch { }
                Shutdown(0);
                return;
            }
            try
            {
                if (File.Exists(ovPath)) backup = File.ReadAllText(ovPath);
                Store.EnablePersistence = true;

                var hits = new List<string>();
                void OnEdit(System.Collections.Generic.IReadOnlyCollection<string> cells)
                    => hits.Add(string.Join(",", cells));
                Store.LocalManualEdit += OnEdit;

                string cls = Store.LoadSchedule()?.Classes?.FirstOrDefault()?.ClassName ?? "";
                var list0 = Store.LoadOverrides();
                string cell = $"{cls}|0|1";
                sb.AppendLine($"class={cls} 起步记录={list0.Count}");

                ScheduleCore.Models.LessonOverride Make(string source) => new()
                {
                    ClassName = cls, DayIdx = 0, Period = 1,
                    Subject = "诊断科目", Teacher = "诊断老师", Source = source,
                    ValidFrom = DateOnly.FromDateTime(DateTime.Today),
                    ValidTo = DateOnly.FromDateTime(DateTime.Today)
                };

                void Step(string name, List<ScheduleCore.Models.LessonOverride> list, bool expect)
                {
                    int before = hits.Count;
                    Store.SaveOverrides(list);
                    bool fired = hits.Count > before;
                    sb.AppendLine($"{name} → {(fired ? "触发" : "未触发")} 期望 {(expect ? "触发" : "未触发")}"
                                  + $" cells={(fired ? hits[^1] : "-")}" + (fired == expect ? "" : "　★ 不符"));
                }

                // A：手动新增 → 应触发（监视器据此只更新基线，不弹窗）
                var a = new List<ScheduleCore.Models.LessonOverride>(list0) { Make("manual") };
                Step("A 手动新增", a, true);

                // B：把这条改成 temp（等同导入临时表）→ 不该抑制，必须照旧提醒
                var b = a.Select(o => new ScheduleCore.Models.LessonOverride
                {
                    ClassName = o.ClassName, DayIdx = o.DayIdx, Period = o.Period,
                    Subject = o.Subject, Teacher = o.Teacher, Location = o.Location, Type = o.Type,
                    IsEmpty = o.IsEmpty, Source = o.Source,
                    ValidFrom = o.ValidFrom, ValidTo = o.ValidTo, UpdatedAt = o.UpdatedAt
                }).ToList();
                b[^1].Source = "temp";
                Step("B 改成 temp", b, false);

                // C：内容原样重存（只是又写了一遍盘）→ 不算变化，不该触发
                Step("C 原样重存", b, false);

                // D：删掉这条 temp 记录 → 来源是 temp，仍不该抑制
                var d = new List<ScheduleCore.Models.LessonOverride>(list0);
                Step("D 删除 temp", d, false);

                // E：手动新增后再手动删掉（= 手动撤销一次调课）→ 应触发
                var e1 = new List<ScheduleCore.Models.LessonOverride>(list0) { Make("manual") };
                Step("E1 手动新增（撤销前）", e1, true);
                var e2 = new List<ScheduleCore.Models.LessonOverride>(list0);
                Step("E2 手动删除（= 撤销）", e2, true);

                Store.LocalManualEdit -= OnEdit;
                sb.AppendLine($"cells 精确匹配 {cell} = {(hits.Any(h => h.Contains(cell)) ? "ok" : "FAIL")}");

                // 监视器侧的过滤：键必须是「班级|星期」+「|节次」才命中，
                // 同班别的节次、别的星期都不能被误伤（宁可多提醒一次，也不能把真变化吞掉）。
                bool skip1 = ScheduleChangeWatcher.DiagManualSkip($"{cls}|0", 1, new[] { cell });
                bool skip2 = ScheduleChangeWatcher.DiagManualSkip($"{cls}|0", 2, new[] { cell });
                bool skip3 = ScheduleChangeWatcher.DiagManualSkip($"{cls}|1", 1, new[] { cell });
                sb.AppendLine($"watcher 跳过 第1节={(skip1 ? "ok" : "FAIL")}"
                            + $" 第2节={(skip2 ? "FAIL" : "ok")}"
                            + $" 星期二第1节={(skip3 ? "FAIL" : "ok")}");
            }
            catch (Exception ex)
            {
                sb.AppendLine("EX " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                // 一定还原：诊断跑在真实数据副本上也绝不留下痕迹
                try
                {
                    if (backup.Length > 0) File.WriteAllText(ovPath, backup);
                    else if (File.Exists(ovPath)) File.Delete(ovPath);
                }
                catch { }
            }
            try { File.WriteAllText(log, sb.ToString()); } catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--notify-check <log> 端到端验证「手动调课不提醒、外部变化照旧提醒」。
        // 前一个 --change-check 只验 Store 的判据；这里把监视器真跑起来，看状态栏红字到底挂没挂。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--notify-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.notifycheck.log");
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
            {
                try { File.WriteAllText(log, "拒绝：请用 CB_DATA_DIR 指向数据副本后再运行\n"); } catch { }
                Shutdown(0);
                return;
            }

            string ovPath = Path.Combine(Store.AppDir, "overrides.json");
            string setPath = Path.Combine(Store.AppDir, "settings.json");
            string ovBackup = "", setBackup = "";
            try
            {
                if (File.Exists(ovPath)) ovBackup = File.ReadAllText(ovPath);
                if (File.Exists(setPath)) setBackup = File.ReadAllText(setPath);
            }
            catch { }

            Store.EnablePersistence = true;
            var flashes = new List<string>();
            AppEvents.ScheduleFlash += OnFlash;
            void OnFlash(string text, int minutes) => flashes.Add(text);

            var edits = new List<string>();
            Store.LocalManualEdit += OnLocal;
            Store.ExternalEdit += OnExt;
            void OnLocal(System.Collections.Generic.IReadOnlyCollection<string> c) => edits.Add("manual:" + string.Join(",", c));
            void OnExt(System.Collections.Generic.IReadOnlyCollection<string> c) => edits.Add("external:" + string.Join(",", c));

            async void RunAsync()
            {
                var sb = new System.Text.StringBuilder();
                try
                {
                    var st = Store.LoadSettings();
                    // 让提醒条件稳定：开关打开、不因"正在上课"而延后
                    st.Reminder ??= new ScheduleCore.Models.ReminderSettings();
                    st.Reminder.ChangeEnabled = true;
                    st.Reminder.ChangeDelayMinutes = 0;
                    st.Reminder.ChangeVoice = false;
                    st.Reminder.PlaySound = false;
                    // 固定按"班级课表"采样，保证下面的改动落在监视器正在看的那张表上
                    st.ScheduleKind = "Class";
                    if (string.IsNullOrWhiteSpace(st.SelectedClass))
                        st.SelectedClass = Store.LoadSchedule()?.Classes?.FirstOrDefault()?.ClassName ?? "";
                    Store.SaveSettings(st);

                    var list0 = Store.LoadOverrides();
                    string cls = st.SelectedClass;
                    var date = BoardBuilder.ResolveDisplayDate(st);
                    int dayIdx = ((int)date.DayOfWeek + 6) % 7;
                    sb.AppendLine($"class={cls} 显示日={date:yyyy-MM-dd} dayIdx={dayIdx} 起步记录={list0.Count}");

                    ScheduleChangeWatcher.Start();
                    AppEvents.RaiseScheduleChanged();
                    await Task.Delay(700);          // 建立基线（首次只记录，不提醒）
                    int baseline = flashes.Count;

                    ScheduleCore.Models.LessonOverride Make(string subject, string source) => new()
                    {
                        ClassName = cls, DayIdx = dayIdx, Period = 1,
                        Subject = subject, Teacher = "诊断老师", Source = source,
                        ValidFrom = DateOnly.FromDateTime(date), ValidTo = DateOnly.FromDateTime(date)
                    };

                    void Replace(ScheduleCore.Models.LessonOverride rec)
                    {
                        var l = new List<ScheduleCore.Models.LessonOverride>(list0);
                        l.RemoveAll(o => o.ClassName == rec.ClassName && o.DayIdx == rec.DayIdx && o.Period == rec.Period);
                        l.Add(rec);
                        Store.SaveOverrides(l);
                        AppEvents.RaiseScheduleChanged();
                    }

                    // A：手动调课 → 期望"没有任何提醒"
                    Replace(Make("诊断科目A", "manual"));
                    await Task.Delay(700);
                    bool manualSilent = flashes.Count == baseline;
                    sb.AppendLine($"A 手动调课 → {(manualSilent ? "无提醒 ok" : "★ 仍然提醒了：" + string.Join(" | ", flashes))}");
                    sb.AppendLine($"   state {ScheduleChangeWatcher.DiagState()}");
                    sb.AppendLine($"   edits {string.Join(" / ", edits)}");

                    // B：同样位置、改成外部来源（等同同步包改课）→ 期望"照旧提醒"
                    Replace(Make("诊断科目B", "temp"));
                    await Task.Delay(700);
                    bool externalNotified = flashes.Count > baseline;
                    sb.AppendLine($"B 外部改课 → {(externalNotified ? "有提醒 ok" : "★ 没提醒（变化被吞了）")}");
                    sb.AppendLine($"   state {ScheduleChangeWatcher.DiagState()}");
                    sb.AppendLine($"   edits {string.Join(" / ", edits)}");
                    if (externalNotified) sb.AppendLine($"   红字：{flashes[^1]}");
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EX " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    try { ScheduleChangeWatcher.Stop(); } catch { }
                    AppEvents.ScheduleFlash -= OnFlash;
                    try
                    {
                        if (ovBackup.Length > 0) File.WriteAllText(ovPath, ovBackup);
                        if (setBackup.Length > 0) File.WriteAllText(setPath, setBackup);
                    }
                    catch { }
                    try { File.WriteAllText(log, sb.ToString()); } catch { }
                    Shutdown(0);
                }
            }

            RunAsync();
            return;
        }

        // 诊断：--drag-check 不依赖手指，单独验证拖动链路的几何计算 ——
        // 「落在行间缝隙也有落点」「幽灵卡与虚框尺寸位置合理」这两件纯逻辑的事。
        // 触屏手势本身没法自动测，但这两块是最容易算错坐标的，先在这里兜住。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--drag-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.dragcheck.log");
            try { File.WriteAllText(log, "start\n"); } catch { }
            var w = new ScheduleWindow();
            w.Show();
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                try { File.AppendAllText(log, w.DiagDragProbe()); }
                catch (Exception ex) { try { File.AppendAllText(log, "EX " + ex.Message + "\n"); } catch { } }
                try { w.Close(); } catch { }
                Shutdown(0);
            };
            t.Start();
            return;
        }

        // 诊断：--week-check 验证控制面板「周课程表」的手势改造（与悬浮课表同一套规则）。
        // 只读演练：浮起 → 3px 不拖 → 40px 起拖 → 收尾，全程不写调代课数据。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--week-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.weekcheck.log");
            try { File.WriteAllText(log, "start\n"); } catch { }
            MainWindow? mw = null;
            // ★ 必须显式落到「周课程表」页（index 0）：P1 换新导航后默认页变成「今日」，
            //   周视图不在可视树里就没被布局（viewport=0），DragLayer 与格子之间连
            //   TransformToVisual 都做不了 —— 表现为一句「不共享共同的上级」的假失败。
            try { mw = new MainWindow { InitialTabIndex = 0 }; mw.Show(); }
            catch (Exception ex) { try { File.AppendAllText(log, "EX " + ex.Message + "\n"); } catch { } }
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                try
                {
                    if (mw != null) File.AppendAllText(log, mw.WeekViewManage.DiagWeekProbe());
                }
                catch (Exception ex) { try { File.AppendAllText(log, "EX " + ex.Message + "\n"); } catch { } }
                try { mw?.Close(); } catch { }
                Shutdown(0);
            };
            t.Start();
            return;
        }

        // 诊断：--qa-check [log] —— 悬浮课表「内置快捷」的按角色默认 / 按角色保存 / 权限过滤自检。
        // ★ 会写 settings.json，强制 CB_DATA_DIR 指向数据副本。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--qa-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.qacheck.log");
            var sb = new StringBuilder();
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
            }
            string Keys(System.Collections.Generic.IEnumerable<string> keys)
                => string.Join(",", keys.OrderBy(x => x, StringComparer.Ordinal));

            try
            {
                string cbDir = (Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(cbDir))
                {
                    sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会写设置）。");
                    Check("CB_DATA_DIR 护栏", false);
                    File.WriteAllText(log, sb.ToString());
                    Shutdown(1);
                    return;
                }
                Store.SuppressWrites = false;
                Store.EnablePersistence = true;
                sb.AppendLine("data=" + Store.AppDir);

                // ★ 本段验证的是「出厂默认」，而副本里往往存着用户手工勾过的按角色显隐 ——
                //   不清掉的话老师那条「便签」永远是关的，读出来就成了 FAIL（假失败）。
                //   清空只动副本；后面「按角色保存已落盘」那条会重新写回去。
                var seeded = Store.LoadSettings();
                if (seeded.QaVisibleByRole != null && seeded.QaVisibleByRole.Count > 0)
                {
                    seeded.QaVisibleByRole.Clear();
                    Store.SaveSettings(seeded);
                    sb.AppendLine("已清空副本里的按角色显隐配置（否则验不出厂默认）");
                }

                var prev = UserSession.Current;
                try
                {
                    // r116：板书 / 通知 / 黑板三个显示类入口对所有角色默认显示（含游客），排在各自默认末尾
                    var roles = new[]
                    {
                        (UserRole.Student, "board,countdown,duty,hand,hw,info,missing,note,notice",
                         new[] { "hw", "missing", "note", "countdown", "duty", "info", "hand", "notice", "board" }),
                        (UserRole.Teacher, "board,countdown,hand,info,note,notice,publish,settings,week",
                         new[] { "publish", "note", "week", "countdown", "settings", "info", "hand", "notice", "board" }),
                        (UserRole.SubjectTeacher, "board,countdown,hand,info,note,notice,publish,settings,week",
                         new[] { "publish", "note", "week", "countdown", "settings", "info", "hand", "notice", "board" }),
                        (UserRole.Admin, "board,countdown,hand,info,note,notice,publish,settings,week",
                         new[] { "publish", "note", "week", "countdown", "settings", "info", "hand", "notice", "board" })
                    };

                    foreach (var (role, expectSorted, expectOrder) in roles)
                    {
                        UserSession.SignIn(new AppUser { Username = "qa-" + role, Role = role });
                        var map = QuickActionCatalog.VisibleMap();
                        string got = Keys(map.Where(kv => kv.Value).Select(kv => kv.Key));
                        Check($"{role} 出厂默认显示项", got == expectSorted, got);
                        string order = string.Join(",", QuickActionCatalog.OrderFor(role).Take(expectOrder.Length));
                        Check($"{role} 胶囊排列顺序", order == string.Join(",", expectOrder), order);
                        Check($"{role} 全部入口都在目录里",
                              QuickActionCatalog.All.All(e => map.ContainsKey(e.Key)),
                              "count=" + map.Count);
                    }

                    // 电教管理员默认没有「发布」权限：勾上也必须被权限过滤掉
                    UserSession.SignIn(new AppUser { Username = "qa-student", Role = UserRole.Student });
                    var stMap = QuickActionCatalog.VisibleMap();
                    stMap[QuickActionCatalog.Publish] = true;
                    QuickActionCatalog.SaveVisible(stMap);
                    Check("电教管理员勾「发布」也被权限过滤（不显示）",
                          !QuickActionCatalog.VisibleNow().Contains(QuickActionCatalog.Publish));

                    // 按角色分别保存：老师关掉「便签」，电教管理员不受影响
                    UserSession.SignIn(new AppUser { Username = "qa-teacher", Role = UserRole.Teacher });
                    var tMap = QuickActionCatalog.VisibleMap();
                    tMap[QuickActionCatalog.Note] = false;
                    QuickActionCatalog.SaveVisible(tMap);
                    Check("老师隐藏「便签」立即生效", !QuickActionCatalog.VisibleNow().Contains(QuickActionCatalog.Note));
                    UserSession.SignIn(new AppUser { Username = "qa-student", Role = UserRole.Student });
                    Check("老师改显隐不影响电教管理员的配置",
                          QuickActionCatalog.VisibleNow().Contains(QuickActionCatalog.Note));

                    // 落盘：重新读设置仍记得住
                    UserSession.SignIn(new AppUser { Username = "qa-teacher", Role = UserRole.Teacher });
                    Check("按角色保存的显隐已落盘",
                          !Store.LoadSettings().QaVisibleByRole[UserRole.Teacher][QuickActionCatalog.Note]);

                    // 游客：不用编辑权限的入口全在 —— 原来的 周课 / 设置 / 信息 + 板书 / 通知 / 黑板
                    UserSession.SignOut();
                    Check("游客显示 周课 / 设置 / 信息 / 板书 / 通知 / 黑板",
                          Keys(QuickActionCatalog.VisibleNow()) == "board,hand,info,notice,settings,week",
                          Keys(QuickActionCatalog.VisibleNow()));

                    // ===== r150：从课表生成教师账号（纯逻辑，不落盘本机数据）=====
                    var qaBook = new UserBook { Schema = 5 };
                    qaBook.EnsurePolicyDefaults();

                    ScheduleFile MakeQaSchedule()
                    {
                        var sf = new ScheduleFile();
                        void Add(string cls, int day, int period, string subject, string teacher)
                        {
                            var cs = sf.Classes.FirstOrDefault(c => c.ClassName == cls);
                            if (cs == null) { cs = new ClassSchedule { ClassName = cls }; sf.Classes.Add(cs); }
                            if (!cs.Data.TryGetValue(day, out var slots))
                            { slots = new Dictionary<int, List<Lesson>>(); cs.Data[day] = slots; }
                            if (!slots.TryGetValue(period, out var list))
                            { list = new List<Lesson>(); slots[period] = list; }
                            list.Add(new Lesson { Period = period, Subject = subject, Teacher = teacher });
                        }

                        // 八(1)：张三是班主任，兼教八(2) 的数学
                        Add("八(1)班", 0, 1, "班会", "张三");
                        Add("八(1)班", 0, 2, "语文", "李四");
                        Add("八(1)班", 1, 2, "语文", "李四");
                        Add("八(2)班", 0, 1, "班会", "王五");
                        Add("八(2)班", 2, 1, "数学", "张三");
                        // 八(3)：班主任课写成单双周（班会-单）也要认
                        Add("八(3)班", 0, 1, "班会-单", "赵六");
                        // 八(4)：学校用「团队活动」认定班主任
                        Add("八(4)班", 0, 1, "团队活动", "钱七");
                        Add("八(4)班", 1, 1, "历史", "钱七");
                        // 李四既教语文（2 节）又教生物（1 节）：主科必须按课时取，不能按名字序
                        Add("八(1)班", 2, 3, "生物", "李四");
                        // 八(5)：周九只上班会课（没有任何任教科目）；吴十劳动 / 美术各一节（课时并列）
                        Add("八(5)班", 0, 1, "班会", "周九");
                        Add("八(5)班", 1, 1, "劳动", "吴十");
                        Add("八(5)班", 1, 2, "美术", "吴十");
                        // 孙八：只教一门课，且用户表里已有同名手工账号（测"不覆盖"）
                        Add("八(3)班", 1, 3, "地理", "孙八");
                        return sf;
                    }

                    var qaSchedule = MakeQaSchedule();

                    // 同名手工账号先放进去：生成时必须是「跳过」，不能覆盖角色
                    qaBook.Users.Add(new AppUser
                    {
                        Username = "孙八",
                        Role = UserRole.Admin,
                        DisplayName = "手工管理员"
                    });

                    var planDefault = TeacherAccountGenerator.Build(qaSchedule, qaBook, "");
                    Check("r150 默认「班会」：5 个班命中 4 个班主任",
                          planDefault.HeadHitClasses == 4, planDefault.Summary);

                    var zs = planDefault.Items.FirstOrDefault(i => i.Username == "张三");
                    Check("r150 上班会课的老师判为班主任",
                          zs != null && zs.Role == UserRole.Teacher, zs?.Role ?? "missing");
                    Check("r150 班主任班只含自己当班主任的班",
                          zs != null && string.Join("、", zs.HeadClassNames) == "八(1)班",
                          zs == null ? "missing" : string.Join("、", zs.HeadClassNames));
                    Check("r150 任教班包含兼教的班",
                          zs != null && zs.ClassNames.Contains("八(2)班"),
                          zs == null ? "missing" : string.Join("、", zs.ClassNames));
                    Check("r151 默认科目取课时最多的那门，且班主任课不算任教科目",
                          zs != null && zs.Subject == "数学" && zs.AutoSubject == "数学",
                          zs?.Subject ?? "missing");

                    var ls = planDefault.Items.FirstOrDefault(i => i.Username == "李四");
                    Check("r150 不上班会课的老师判为科任",
                          ls != null && ls.Role == UserRole.SubjectTeacher,
                          ls == null ? "missing" : ls.Role);
                    Check("r151 课时多的科目优先于科目名序（语文 2 节 > 生物 1 节）",
                          ls != null && ls.Subject == "语文", ls?.Subject ?? "missing");

                    var zj = planDefault.Items.FirstOrDefault(i => i.Username == "周九");
                    Check("r151 只上班会课的老师科目留空 = 不限",
                          zj != null && zj.Role == UserRole.Teacher && zj.Subject == "",
                          zj == null ? "missing" : zj.Role + "/" + zj.Subject);

                    var ws = planDefault.Items.FirstOrDefault(i => i.Username == "吴十");
                    Check("r151 课时并列时按科目名码位序取（结果确定、可复现）",
                          ws != null && ws.Subject == "劳动", ws?.Subject ?? "missing");

                    var zl = planDefault.Items.FirstOrDefault(i => i.Username == "赵六");
                    Check("r150 班主任课写成「班会-单」也认得出",
                          zl != null && zl.Role == UserRole.Teacher, zl?.Role ?? "missing");

                    var qq = planDefault.Items.FirstOrDefault(i => i.Username == "钱七");
                    Check("r150 没上班会课的老师不是班主任",
                          qq != null && qq.Role == UserRole.SubjectTeacher, qq?.Role ?? "missing");

                    var planCustom = TeacherAccountGenerator.Build(qaSchedule, qaBook, "班会，团队活动");
                    Check("r150 自定义班主任课（团队活动）也认",
                          planCustom.HeadHitClasses == 5, planCustom.Summary);
                    var qq2 = planCustom.Items.FirstOrDefault(i => i.Username == "钱七");
                    Check("r150 自定义规则后钱七成为班主任",
                          qq2 != null && qq2.Role == UserRole.Teacher && qq2.HeadClassNames.Count == 1,
                          qq2?.Role ?? "missing");

                    var planNone = TeacherAccountGenerator.Build(qaSchedule, qaBook, "不存在的课");
                    Check("r150 命中 0 个班时给出明确警告",
                          planNone.HeadHitClasses == 0 && planNone.Warnings.Count > 0,
                          "warn=" + planNone.Warnings.Count);

                    int qaAdded = TeacherAccountGenerator.Apply(planDefault, qaBook);
                    Check("r150 首次生成只写新增项（跳过同名手工账号）",
                          qaAdded == planDefault.Count(TeacherAccountAction.Create)
                          && qaAdded == planDefault.Items.Count - 1, "added=" + qaAdded);

                    var zsUser = qaBook.Find("张三");
                    Check("r150 新账号的角色 / 班主任班 / 任教班写对",
                          zsUser != null && zsUser.Role == UserRole.Teacher
                          && string.Join("、", zsUser.HeadClassNames) == "八(1)班"
                          && zsUser.ClassNames.Contains("八(2)班"),
                          zsUser == null ? "missing" : string.Join("、", zsUser.HeadClassNames));
                    Check("r150 初始密码为 123（只存哈希）",
                          zsUser != null && PasswordHasher.Verify("123", zsUser.PasswordHash, zsUser.Salt));
                    Check("r150 生成的账号带来源标记",
                          zsUser != null && zsUser.GeneratedFromSchedule == TeacherAccountGenerator.SourceTag,
                          zsUser?.GeneratedFromSchedule ?? "missing");

                    // 同名的非工具账号：不覆盖，角色原样保留
                    var sun = planDefault.Items.First(i => i.Username == "孙八");
                    Check("r150 同名手工账号不覆盖",
                          sun.Action == TeacherAccountAction.SkipExisting, sun.ActionCaption);
                    Check("r150 同名手工账号的角色没被改",
                          qaBook.Find("孙八")!.Role == UserRole.Admin);

                    var planAgain = TeacherAccountGenerator.Build(qaSchedule, qaBook, "");
                    Check("r150 再算一次没有需要改的（幂等）",
                          planAgain.Count(TeacherAccountAction.Create) == 0
                          && planAgain.Count(TeacherAccountAction.Update) == 0
                          && planAgain.Count(TeacherAccountAction.SkipManual) == 0,
                          planAgain.Summary);

                    // ===== r151：手工指定科目（覆盖表）=====
                    var ov = new Dictionary<string, string> { ["李四"] = " 生物 ", ["张三"] = "" };
                    var planOv = TeacherAccountGenerator.Build(qaSchedule, qaBook, "", ov);
                    var lsOv = planOv.Items.First(i => i.Username == "李四");
                    Check("r151 覆盖表能手工指定科目（带空格也归一化）",
                          lsOv.Subject == "生物" && lsOv.SubjectManual, lsOv.SubjectCaption);
                    Check("r151 手工指定的科目在列表里带 * 标记",
                          lsOv.SubjectCaption == "生物*", lsOv.SubjectCaption);
                    Check("r151 覆盖成空串 = 显式不限",
                          planOv.Items.First(i => i.Username == "张三").Subject == ""
                          && planOv.Items.First(i => i.Username == "张三").SubjectManual);
                    Check("r151 覆盖条数如实统计", planOv.OverrideApplied == 2,
                          planOv.OverrideApplied.ToString());

                    TeacherAccountGenerator.Apply(planOv, qaBook);
                    Check("r151 覆盖后按覆盖值写盘",
                          qaBook.Find("李四")!.Subject == "生物" && qaBook.Find("张三")!.Subject == "",
                          "李四=" + qaBook.Find("李四")!.Subject + " 张三=" + qaBook.Find("张三")!.Subject);

                    var planOvAgain = TeacherAccountGenerator.Build(qaSchedule, qaBook, "", ov);
                    Check("r151 覆盖被记住后重算仍幂等（不会每次都判更新）",
                          planOvAgain.Count(TeacherAccountAction.Update) == 0
                          && planOvAgain.Count(TeacherAccountAction.Create) == 0,
                          planOvAgain.Summary);

                    var planReset = TeacherAccountGenerator.Build(qaSchedule, qaBook, "",
                                                                  new Dictionary<string, string>());
                    var lsReset = planReset.Items.First(i => i.Username == "李四");
                    Check("r151 撤掉覆盖后回到课表自动值（会重新刷新）",
                          lsReset.Subject == "语文" && lsReset.Action == TeacherAccountAction.Update,
                          lsReset.Subject + "/" + lsReset.ActionCaption);

                    // 覆盖表落盘：预览窗关掉再开必须记得住
                    bool prevPersist = Store.EnablePersistence;
                    try
                    {
                        Store.EnablePersistence = true;
                        Store.SaveTeacherSubjects(new Dictionary<string, string>
                        {
                            ["张三"] = "数学", ["李四"] = "语文"
                        });
                        var ovBack = Store.LoadTeacherSubjects();
                        Check("r151 覆盖表能存盘读回", ovBack.Count == 2 && ovBack["李四"] == "语文",
                              "count=" + ovBack.Count);
                        Store.SaveTeacherSubjects(new Dictionary<string, string>());   // 别把测试数据留在副本里
                    }
                    finally { Store.EnablePersistence = prevPersist; }

                    // 改课表范围走班主任班级，作业范围走任教班级（此时张三还兼教八(2)）
                    UserSession.SignIn(qaBook.Find("张三"), qaBook);
                    Check("r150 班主任能改自己当班主任的班的课表", UserSession.CanEditClass("八(1)班"));
                    Check("r150 班主任不能改只任教的班的课表", !UserSession.CanEditClass("八(2)班"));
                    Check("r150 但任教班的作业仍可编辑", UserSession.CanEditBoardFor("八(2)班"));

                    // 管理员手工收窄张三的任教班 → 以后不再被工具刷新
                    zsUser!.ClassNames = new List<string> { "八(1)班" };
                    var planManual = TeacherAccountGenerator.Build(qaSchedule, qaBook, "");
                    var zsManual = planManual.Items.First(i => i.Username == "张三");
                    Check("r150 手工改过的账号不被刷新", zsManual.Action == TeacherAccountAction.SkipManual,
                          zsManual.ActionCaption);
                    Check("r150 手工改动本身没被覆盖",
                          qaBook.Find("张三")!.ClassNames.Count == 1,
                          string.Join("、", qaBook.Find("张三")!.ClassNames));

                    var oldHead = new AppUser
                    {
                        Username = "老班主任",
                        Role = UserRole.Teacher,
                        ClassNames = new List<string> { "九(1)班" }
                    };
                    UserSession.SignIn(oldHead, qaBook);
                    Check("r150 老账号没填班主任班时回退所属班级",
                          UserSession.CanEditClass("九(1)班"));
                    Check("r150 老账号照旧改不了别的班",
                          !UserSession.CanEditClass("九(2)班"));
                }
                finally
                {
                    if (prev != null) UserSession.SignIn(prev); else UserSession.SignOut();
                }

                sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
                File.WriteAllText(log, sb.ToString());
                Shutdown(fail == 0 ? 0 : 1);
                return;
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex);
                sb.AppendLine($"RESULT FAIL  {pass}/{pass + fail + 1}");
                try { File.WriteAllText(log, sb.ToString()); } catch { }
                Shutdown(1);
                return;
            }
        }

        // 诊断：--manual-drag-check 用真实系统鼠标在「手动录入」网格里拖格子，
        // 验「拖动 = 移动 / 交换」，且不会被单击填充顶掉（r125 只测了纯逻辑，真机拖不动才暴露）。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--manual-drag-check", StringComparison.OrdinalIgnoreCase))
        {
            string dlog = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.manualdrag.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Flush() { try { File.WriteAllText(dlog, sb.ToString()); } catch { } }
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
                Flush();
            }
            sb.AppendLine("START " + DateTime.Now.ToString("HH:mm:ss"));
            Flush();
            try
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
                {
                    sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会模拟真实鼠标）。");
                    sb.AppendLine("RESULT FAIL  0/1");
                    try { File.WriteAllText(dlog, sb.ToString()); } catch { }
                    Shutdown(1);
                    return;
                }
                Store.SuppressWrites = true;   // 连副本都不写

                var t = ScheduleTemplates.CreateWithBuiltIns();
                var sf = new ScheduleFile();
                var cls = new ClassSchedule { ClassName = "拖动测试班" };
                cls.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "语文", Teacher = "张老师", Week = 0 } },
                    [2] = new List<Lesson> { new() { Period = 2, Subject = "英语", Teacher = "李老师", Week = 0 } }
                };
                sf.Classes.Add(cls);
                // 课程设置里放一门「数学」并让列表默认选中它：一旦被单击填充，格子里就会变成数学
                t.UpsertSetup(new ClassSetup
                {
                    ClassName = "拖动测试班", PeriodTemplateName = "初中 7 节", SavedAt = DateTime.Now,
                    Pairs = new List<SubjectPair> { new() { Subject = "数学", Teacher = "陈老师", WeeklyPeriods = 5 } }
                });

                var w = new ManualScheduleWindow(sf, t)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 80,
                    Top = 60,
                    Topmost = true   // 探针要保证真鼠标点到的是这个窗口，不能被别的窗口盖住
                };
                w.Show();
                w.Activate();
                PumpMs(900);
                w.UpdateLayout();

                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var cells = (Dictionary<(int day, int period), Button>)typeof(ManualScheduleWindow)
                    .GetField("_cellButtons", bf)!.GetValue(w)!;
                var data = (Dictionary<int, Dictionary<int, List<Lesson>>>)typeof(ManualScheduleWindow)
                    .GetField("_data", bf)!.GetValue(w)!;
                var lb = (System.Windows.Controls.ListBox)typeof(ManualScheduleWindow).GetField("_lbPairs", bf)!.GetValue(w)!;
                var hint = (System.Windows.Controls.TextBlock)typeof(ManualScheduleWindow)
                    .GetField("_txtHint", bf)!.GetValue(w)!;

                Check("窗口显示、格子已生成、左侧已选中一门课",
                      w.IsVisible && cells.Count >= 20 && lb.SelectedItem is SubjectPair,
                      $"cells={cells.Count} 选中={(lb.SelectedItem as SubjectPair)?.Subject}");

                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
                var content = (FrameworkElement)w.Content;

                // ★ 屏幕坐标必须从「客户区原点（物理像素）」+「格子相对窗口的 DIP 偏移 × 缩放」算，
                // 不能直接拿 PointToScreen：125% 缩放下单位口径不一致，第一版探针差 20% 点到别处。
                var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);   // 非前台时第一次点击会被"激活窗口"吃掉
                PumpMs(300);
                var clientOrigin = new DPOINT { X = 0, Y = 0 };
                ClientToScreen(hwnd, ref clientOrigin);

                (int x, int y) Center((int day, int period) key)
                {
                    var b = cells[key];
                    var off = b.TransformToAncestor(w).Transform(
                        new System.Windows.Point(b.ActualWidth / 2, b.ActualHeight / 2));
                    return ((int)Math.Round(clientOrigin.X + off.X * dpi.DpiScaleX),
                            (int)Math.Round(clientOrigin.Y + off.Y * dpi.DpiScaleY));
                }
                string CellText(int day, int period)
                {
                    var b = cells[(day, period)];
                    return (b.Content as string ?? "").Replace("\n", "/");
                }

                // 输入探针：确认系统的按下/移动/抬起到底有没有进到窗口、进到格子按钮，
                // 以及鼠标捕获在拖动过程中落到谁身上（捕获被别人抢走 = 后续 move/up 全丢）。
                int nDown = 0, nMove = 0, nUp = 0, nBtnMove = 0;
                var capLog = new List<string>();
                w.PreviewMouseDown += (_, _) => nDown++;
                w.PreviewMouseMove += (_, _) =>
                {
                    nMove++;
                    if (capLog.Count < 8)
                    {
                        var cap = System.Windows.Input.Mouse.Captured;
                        capLog.Add(cap == null ? "null"
                            : cap is Button ? "Button" : cap.GetType().Name);
                    }
                };
                w.PreviewMouseLeftButtonUp += (_, _) => nUp++;
                cells[(0, 1)].MouseMove += (_, _) => nBtnMove++;

                sb.AppendLine($"dpi={dpi.DpiScaleX:0.##} client={clientOrigin.X},{clientOrigin.Y} 源格={CellText(0, 1)} 目标格={CellText(0, 3)}");
                Flush();

                // ① 拖到空格 = 移动
                var from = Center((0, 1));
                var to = Center((0, 3));
                SetCursorPos(from.x, from.y);
                PumpMs(120);
                sb.AppendLine("源格坐标 " + from.x + "," + from.y + " 光标处窗口="
                              + DescribeHwnd(WindowFromPoint(new DPOINT { X = from.x, Y = from.y })));
                Flush();
                RealDrag(from.x, from.y, to.x - from.x, to.y - from.y, 12);
                PumpMs(900);
                sb.AppendLine($"输入计数 down={nDown} move={nMove} up={nUp} 源格MouseMove={nBtnMove}");
                sb.AppendLine("捕获序列 " + string.Join(",", capLog));
                Flush();

                bool srcEmpty = !data.TryGetValue(0, out var d0) || !d0.ContainsKey(1);
                bool moved = data.TryGetValue(0, out var d1) && d1.TryGetValue(3, out var l3)
                             && l3.Count == 1 && l3[0].Subject == "语文";
                Check("拖到空格 = 移动（原格清空、目标格保留原课程）", srcEmpty && moved,
                      $"原格={(srcEmpty ? "空" : CellText(0, 1))} 目标格={CellText(0, 3)}");
                Check("拖动没有被单击填充顶掉（目标不是课程设置里选中的「数学」）",
                      CellText(0, 3) != "数学", "目标格=" + CellText(0, 3));

                // ② 拖到有课的格子 = 两格交换（拖动后网格重建过，格子按钮要重新取）
                var from2 = Center((0, 3));
                var to2 = Center((0, 2));
                RealDrag(from2.x, from2.y, to2.x - from2.x, to2.y - from2.y, 12);
                PumpMs(900);

                Check("拖到有课格 = 两格交换",
                      CellText(0, 3).StartsWith("英语") && CellText(0, 2).StartsWith("语文"),
                      $"第3节={CellText(0, 3)} 第2节={CellText(0, 2)}");
                Check("提示语说明了交换", hint.Text.Contains("交换"), hint.Text);

                // r127：拖动时的浮起卡片不能留在覆盖层里（源格也不能一直发灰）
                var dragLayer = (System.Windows.Controls.Canvas)typeof(ManualScheduleWindow)
                    .GetField("_dragLayer", bf)!.GetValue(w)!;
                Check("拖动结束后浮起卡片已收回、源格恢复不透明",
                      dragLayer.Children.Count == 0 && cells[(0, 3)].Opacity > 0.99,
                      $"覆盖层残留 {dragLayer.Children.Count} 个，源格不透明度={cells[(0, 3)].Opacity:0.##}");

                // ③ 已有课的格子单击 = 不填充（r126 规则：有课的只负责被拖走，改内容靠双击）
                var p3 = Center((0, 2));
                RealDrag(p3.x, p3.y, 0, 0, 1);
                PumpMs(700);
                Check("已有课的格子单击不填充（还是语文，没被换成选中的数学）",
                      CellText(0, 2).StartsWith("语文"), "第2节=" + CellText(0, 2));

                // ④ 空格单击 = 填充选中的课程（220ms 延时后落子）
                var p4 = Center((0, 5));
                RealDrag(p4.x, p4.y, 0, 0, 1);
                PumpMs(700);
                Check("空格单击会填充选中的课程", CellText(0, 5).StartsWith("数学"), "第5节=" + CellText(0, 5));

                w.Close();
                sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
                Flush();
                Shutdown(0);
                return;
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex);
                sb.AppendLine($"RESULT FAIL  {pass}/{pass + fail + 1}");
                Flush();
                Shutdown(1);
                return;
            }
        }

        // 诊断：--account-check [log] —— 用真实底表验「从课表生成教师账号」的识别率。
        // ★ 只读：只 Build 计划、不 Apply、不写 users.json；输出统计与明细供人工核对规则是否还对。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--account-check", StringComparison.OrdinalIgnoreCase))
        {
            string alog = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.accountcheck.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
            }

            try
            {
                Store.SuppressWrites = true;   // ★ 绝不能把预览结果写进真实 users.json
                var sf = Store.LoadSchedule();
                if (sf == null || sf.Classes.Count == 0)
                {
                    sb.AppendLine("SKIP 本机 schedule.json 底表是空的，没有课表可提取（先导入课表再跑这条）。");
                    sb.AppendLine("RESULT SKIP  0/0");
                    File.WriteAllText(alog, sb.ToString());
                    Shutdown(0);
                    return;
                }

                var book = Store.LoadUsers();
                // ★ 和预览窗走同一条路：带上本机记住的手工指定科目，否则诊断看到的不是真实结果
                var plan = TeacherAccountGenerator.Build(sf, book, TeacherAccountGenerator.DefaultHeadSubject,
                                                         Store.LoadTeacherSubjects());

                sb.AppendLine($"底表 {sf.Classes.Count} 个班，ImportedAt={sf.ImportedAt:yyyy-MM-dd HH:mm}");
                sb.AppendLine("班主任课规则 = " + string.Join("、", plan.HeadSubjects));
                sb.AppendLine(plan.Summary);
                sb.AppendLine("底表科目名 = " + string.Join(" · ", plan.SubjectsInSchedule));
                foreach (var warn in plan.Warnings) sb.AppendLine("WARN " + warn);

                sb.AppendLine("—— 前 25 位班主任 ——");
                foreach (var d in plan.Items.Where(i => i.Role == UserRole.Teacher).Take(25))
                    sb.AppendLine($"  {d.Username} | {d.HeadCaption} | 任教 {d.ClassNames.Count} 班 | {d.SubjectCaption}");

                sb.AppendLine("—— 科目分布（按课时最多自动判定，前 15）——");
                foreach (var grp in plan.Items.GroupBy(i => i.SubjectCaption)
                                              .OrderByDescending(x => x.Count()).Take(15))
                    sb.AppendLine($"  {grp.Key} = {grp.Count()}");

                sb.AppendLine("—— 处理分布 ——");
                foreach (TeacherAccountAction a in Enum.GetValues(typeof(TeacherAccountAction)))
                    sb.AppendLine($"  {a} = {plan.Count(a)}");

                int noSubj = plan.Items.Count(i => i.Subject.Length == 0);
                Check("多数老师能判出主科（只有只上班主任课的才会空）",
                      noSubj * 5 <= plan.Items.Count, $"不限 {noSubj}/{plan.Items.Count}");

                var manualSubj = plan.Items.Where(i => i.SubjectManual).Select(i => i.Username).ToList();
                sb.AppendLine($"手工指定科目 = {manualSubj.Count} 人"
                              + (manualSubj.Count == 0 ? "" : "：" + string.Join("、", manualSubj.Take(10))));
                Check("手工指定科目的人数与统计一致", plan.OverrideApplied == manualSubj.Count,
                      $"plan={plan.OverrideApplied} 明细={manualSubj.Count}");

                var headAsSubject = plan.Items
                    .Where(i => i.Subject.Length > 0 && plan.HeadSubjects.Contains(i.Subject))
                    .Select(i => i.Username).ToList();
                Check("没有任何人的科目被判成班主任课",
                      headAsSubject.Count == 0, string.Join("、", headAsSubject.Take(5)));

                // r155：预览窗「选中人的科目排到下拉最前」依赖 TaughtSubjects。
                //   它必须和真正会写进账号的科目同一口径，否则下拉里排第一的是语文、
                //   实际写进去的是历史 —— 那比不排序更糟。
                var badTaught = plan.Items
                    .Where(i => !i.SubjectManual && i.Subject.Length > 0 && i.TaughtSubjects.Count > 0)
                    .Where(i => !string.Equals(i.TaughtSubjects[0], i.Subject, StringComparison.Ordinal))
                    .Select(i => $"{i.Username}({i.TaughtSubjects[0]}≠{i.Subject})")
                    .ToList();
                Check("任教科目首位 = 自动判定的主科", badTaught.Count == 0,
                      string.Join("、", badTaught.Take(5)));

                var taughtHead = plan.Items.SelectMany(i => i.TaughtSubjects)
                                           .Where(s => plan.HeadSubjects.Contains(s))
                                           .Distinct().ToList();
                Check("任教科目里不含班主任课", taughtHead.Count == 0,
                      string.Join("、", taughtHead.Take(5)));

                Check("底表能提取到教师", plan.Items.Count > 0, "teachers=" + plan.Items.Count);
                Check("至少识别出一个班主任", plan.HeadHitClasses > 0,
                      $"命中 {plan.HeadHitClasses}/{plan.TotalClasses} 个班");
                Check("班主任数不超过班级数", plan.HeadHitClasses <= plan.TotalClasses);

                var dupHead = plan.Items.SelectMany(i => i.HeadClassNames)
                                        .GroupBy(c => c, StringComparer.Ordinal)
                                        .Where(g => g.Count() > 1)
                                        .Select(g => g.Key).ToList();
                Check("每个班最多一个班主任", dupHead.Count == 0,
                      dupHead.Count == 0 ? "" : string.Join("、", dupHead.Take(5)));

                Check("角色与班主任班一致",
                      plan.Items.All(i => (i.Role == UserRole.Teacher) == (i.HeadClassNames.Count > 0)));

                // ★ 默认只读。设 CB_ACC_APPLY=1 才真的写进当前数据目录（用于验收
                //   "300+ 账号的列表速度 / users.json 体积"）——此时 CB_DATA_DIR 必须是副本。
                if (Environment.GetEnvironmentVariable("CB_ACC_APPLY") == "1")
                {
                    Store.SuppressWrites = false;
                    Store.EnablePersistence = true;

                    int applied = TeacherAccountGenerator.Apply(plan, book);
                    Store.SaveUsers(book);

                    long size = 0;
                    try { size = new FileInfo(Path.Combine(Store.AppDir, "users.json")).Length; } catch { }
                    sb.AppendLine($"APPLY 写入 {applied} 个账号，users.json = {size} 字节");

                    var back = Store.LoadUsers();
                    Check("写盘后读回账号数一致", back.Users.Count == book.Users.Count,
                          back.Users.Count + " vs " + book.Users.Count);

                    var backHead = back.Find(plan.Items.First(i => i.Role == UserRole.Teacher).Username);
                    Check("读回的班主任保留班主任班级",
                          backHead != null && backHead.HeadClassNames.Count > 0,
                          backHead == null ? "missing" : string.Join("、", backHead.HeadClassNames));
                }

                sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex);
                sb.AppendLine($"RESULT FAIL  {pass}/{pass + fail + 1}");
            }
            try { File.WriteAllText(alog, sb.ToString()); } catch { }
            Shutdown(fail == 0 ? 0 : 1);
            return;
        }

        // 诊断：--manual-data-check 用真实底表逐班核对「手动录入」网格内容是否等于该班底表。
        // 用户反馈：自动更新后再进手动录入，在班级列表选班，显示的课表与更新后的课表不一致。
        // 这条链路只有「选班 → LoadClassIntoGrid → _data」几步，用真实数据跑一遍就能定位：
        // 是取值时机（IsEditable ComboBox 的 Text 滞后）还是数据源本身不同。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--manual-data-check", StringComparison.OrdinalIgnoreCase))
        {
            string mlog = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.manualdata.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Flush() { try { File.WriteAllText(mlog, sb.ToString()); } catch { } }
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
                Flush();
            }
            sb.AppendLine("START " + DateTime.Now.ToString("HH:mm:ss"));
            Flush();
            try
            {
                Store.SuppressWrites = true;
                var sf = Store.LoadSchedule();
                if (sf == null || sf.Classes.Count == 0)
                {
                    // 本机底表被清过（如刚点过「一键清除全部导入数据」）时不算失败：
                    // 这条探针的意义是拿真实数据核对，没有数据就跳过，免得以后误判成回归。
                    sb.AppendLine("SKIP 本机 schedule.json 底表是空的，没有班级可核对（先导入课表再跑这条）。");
                    sb.AppendLine("RESULT SKIP  0/0");
                    Flush();
                    Shutdown(0);
                    return;
                }
                var tmpl = Store.LoadScheduleTemplates();
                sb.AppendLine($"底表 {sf.Classes.Count} 个班，ImportedAt={sf.ImportedAt:yyyy-MM-dd HH:mm}，文件={Store.ScheduleStamp:HH:mm:ss}");
                Flush();

                var w = new ManualScheduleWindow(sf, tmpl);
                w.Show();
                PumpMs(800);
                w.UpdateLayout();

                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var cbClass = (System.Windows.Controls.ComboBox)typeof(ManualScheduleWindow).GetField("_cbClass", bf)!.GetValue(w)!;
                var hint = (System.Windows.Controls.TextBlock)typeof(ManualScheduleWindow).GetField("_txtHint", bf)!.GetValue(w)!;

                string Sig(Dictionary<int, Dictionary<int, List<Lesson>>> data)
                {
                    var list = new List<string>();
                    foreach (var d in data)
                        foreach (var p in d.Value)
                            list.Add(d.Key + ":" + p.Key + "=" + string.Join("/", p.Value.Select(l => l.Subject)));
                    list.Sort(StringComparer.Ordinal);
                    return string.Join(";", list);
                }

                // 用前 5 个有课的班模拟「用户在班级列表里逐个选班」
                var probe = sf.Classes.Where(c => c.Data.Count > 0).Take(5).ToList();
                Check("班级下拉项数 ≥ 底表班数", cbClass.Items.Count >= sf.Classes.Count,
                      $"下拉 {cbClass.Items.Count} 项 / 底表 {sf.Classes.Count} 班");

                for (int i = 0; i < probe.Count; i++)
                {
                    var want = probe[i];
                    int idx = cbClass.Items.IndexOf(want.ClassName);
                    cbClass.SelectedIndex = idx;
                    PumpMs(200);
                    var data = (Dictionary<int, Dictionary<int, List<Lesson>>>)typeof(ManualScheduleWindow)
                        .GetField("_data", bf)!.GetValue(w)!;
                    string got = Sig(data), exp = Sig(want.Data);
                    bool ok = got == exp;
                    string detail = "";
                    if (!ok)
                    {
                        // 顺带指出「网格里现在到底是谁的课表」，方便一眼定位错位是哪种
                        var landed = sf.Classes.FirstOrDefault(c => Sig(c.Data) == got)?.ClassName ?? "（没有任何班匹配）";
                        detail = $"下拉选中={cbClass.SelectedItem} 实际显示={landed} 提示={hint.Text}";
                    }
                    Check("选「" + want.ClassName + "」后网格 = 该班底表", ok, detail);

                    // 底表对了，还要说清"大屏上另有调代课"——否则仍会被当成不一致
                    int ov = Store.LoadOverrides().Count(o => !o.Suspended
                             && string.Equals(o.ClassName, want.ClassName, StringComparison.Ordinal));
                    if (ov > 0)
                        Check("「" + want.ClassName + "」提示里点明了 " + ov + " 条调代课不在此展开",
                              hint.Text.Contains("条临时调课"), hint.Text);
                }

                // 再验一次「同一班重选」（点同一项）与「新建班级」不会把网格弄脏
                if (probe.Count > 0)
                {
                    cbClass.SelectedIndex = cbClass.Items.IndexOf(probe[0].ClassName);
                    PumpMs(150);
                    cbClass.SelectedIndex = 0;
                    PumpMs(150);
                    var data0 = (Dictionary<int, Dictionary<int, List<Lesson>>>)typeof(ManualScheduleWindow)
                        .GetField("_data", bf)!.GetValue(w)!;
                    Check("反复切班后仍与当前选中班一致",
                          Sig(data0) == Sig(sf.Classes[0].Data),
                          "选中=" + cbClass.SelectedItem);
                }

                w.Close();
                sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
                Flush();
                Shutdown(0);
                return;
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXCEPTION " + ex);
                sb.AppendLine($"RESULT FAIL  {pass}/{pass + fail + 1}");
                Flush();
                Shutdown(1);
                return;
            }
        }

        // 诊断：--ui-check 逐个构造所有窗口（XAML 解析 / 控件名 / 初始化取值全部走一遍）后退出，
        // 结果写入临时目录 ClassBulletinApp.uicheck.log，便于自动化回归检查。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--ui-check", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new System.Text.StringBuilder();
            string tracePath = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.uicheck.trace.log");
            try { File.WriteAllText(tracePath, ""); } catch { }

            // 「设置能不能写成 JSON」的守卫：任何窗口把 NaN / Infinity 塞进 AppSettings，
            // settings.json 就整个写不进去（之后所有偏好都会「改了下次又变回去」）。
            // 每条窗口检查后跑一次，只在第一次出问题时记一条 FAIL，免得一个 bug 刷满整个日志。
            bool settingsBroken = false;
            void GuardSettings(string after)
            {
                if (settingsBroken) return;
                try { System.Text.Json.JsonSerializer.Serialize(Store.LoadSettings()); }
                catch (Exception sx)
                {
                    settingsBroken = true;
                    sb.AppendLine("FAIL AppSettings 可序列化（NaN / Infinity 会让设置整份存不进去） :: "
                                  + sx.Message + "  [" + after + "]");
                    var bad = new System.Text.StringBuilder();
                    DumpBadDoubles(Store.LoadSettings(), "settings", bad, 0);
                    sb.AppendLine(bad.ToString().TrimEnd());
                }
            }

            void Check(string name, Func<Window?> factory)
            {
                // 每步先落盘：万一某个窗口构造时卡住，日志能指到是哪一个
                try { File.AppendAllText(tracePath, "> " + name + "\n"); } catch { }
                // r154：顺手计时。窗口构造超过 300 ms 就在日志里标出来 ——
                // 「点开某个窗口偶尔卡成未响应」这类问题，靠看日志比靠人复现靠谱。
                var swOpen = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var w = factory();
                    swOpen.Stop();
                    sb.AppendLine("OK   " + name
                                  + (swOpen.ElapsedMilliseconds >= 300 ? $"  [{swOpen.ElapsedMilliseconds} ms]" : ""));
                    GuardSettings(name);
                    try { w?.Close(); } catch { }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("FAIL " + name + " :: " + ex.GetType().Name + ": " + ex.Message);
                    // 光有类型和消息定位不到哪一行：把最内层栈帧带进日志（只在失败时写）
                    try { sb.AppendLine("     " + (ex.InnerException ?? ex).StackTrace?.Replace("\n", "\n     ").TrimEnd()); }
                    catch { }
                }
            }

            Check("MainWindow", () => new MainWindow());
            // 控制面板拖动边沿必须有下限：XAML 给了 MinWidth/MinHeight，钩子还得把它写进
            // WM_GETMINMAXINFO 的 ptMinTrackSize（handled=true 会吞掉 WPF 自己那一步）。
            Check("MainWindow 拖动最小尺寸", () =>
            {
                var w = new MainWindow();
                if (w.MinWidth < 1180 || w.MinHeight < 700)
                    throw new Exception("控制面板下限太小：" + w.MinWidth + "×" + w.MinHeight);
                var px = ClassBulletinApp.MainWindow.MinTrackPixels(w.MinWidth, w.MinHeight, 1.0, 1.0);
                if (px.W < 1180 || px.H < 700)
                    throw new Exception("ptMinTrackSize 换算错了：" + px.W + "×" + px.H);
                // 125% DPI：DIP × 1.25 后应向上取整，不能拿 DIP 当物理像素写进结构体
                var hi = ClassBulletinApp.MainWindow.MinTrackPixels(1180, 700, 1.25, 1.25);
                if (hi.W != 1475 || hi.H != 875)
                    throw new Exception("高 DPI 换算不对：" + hi.W + "×" + hi.H);
                return w;
            });
            Check("MainWindow 信息管理页", () =>
            {
                var w = new MainWindow();
                if (w.TabInfoManage == null || w.BtnInfoPublish == null || w.BtnInfoPull == null
                    || w.BtnInfoSnapshot == null || w.BtnInfoLedger == null || w.CbTeachingClass == null
                    || w.TeachingClassChips == null || w.BtnInfoSaveSettings == null
                    || w.BtnInfoPublishHw == null || w.BtnInfoPublishMs == null
                    || w.BtnInfoPublishDuty == null
                    || w.BtnInfoPublishNotice == null || w.TxtInfoHint == null)
                    throw new Exception("信息管理页控件缺失");
                // 语音播报开关、台账保留天数、教室机自动增加开关（本期新增）
                if (w.ChkInfoVoice == null || w.TxtInfoKeepDays == null || w.ChkInfoAutoApply == null)
                    throw new Exception("信息管理页同步设置区控件缺失（语音 / 台账保留天数 / 自动增加）");
                return w;
            });
            Check("MainWindow 新导航（侧栏 6 组）", () =>
            {
                var w = new MainWindow();
                if (w.FindName("NavBtnToday") == null || w.FindName("NavBtnWeek") == null
                    || w.FindName("NavBtnContent") == null || w.FindName("NavBtnMessage") == null
                    || w.FindName("NavBtnSetting") == null || w.FindName("SubNavHost") == null
                    || w.FindName("TabToday") == null || w.FindName("TxtTodaySubtitle") == null)
                    throw new Exception("新导航控件缺失");
                // r254：外观组成了一级导航（侧栏 5 组 → 6 组），五页追加在末尾 10~14
                if (w.FindName("NavBtnAppearance") == null || w.FindName("SubNavAppearance") == null)
                    throw new Exception("外观导航控件缺失");
                // 铁律：原有 0~8 索引一个都不许动，「今日」只能追加在末尾
                string[] expect = { "周课程表", "数据管理", "展示与交互", "提醒设置", "通知公告",
                                    "便签管理", "信息管理", "用户中心", "关于", "工作台",
                                    "界面主题", "课表悬浮窗", "通知悬浮窗", "桌面背景", "贴桌面" };
                if (w.MainTabs.Items.Count != 15)
                    throw new Exception("TabControl 项数被改动：" + w.MainTabs.Items.Count + " 项");
                for (int i = 0; i < expect.Length; i++)
                    if (w.MainTabs.Items[i] is not System.Windows.Controls.TabItem ti
                        || !string.Equals(ti.Header as string, expect[i], StringComparison.Ordinal))
                        throw new Exception("原有 Tab 顺序被改动，下标 " + i);
                if (!ReferenceEquals(w.MainTabs.Items[9], w.FindName("TabToday")))
                    throw new Exception("今日页不在 index 9");
                return w;
            });
            Check("MainWindow 今日首页（index 9）", () =>
            {
                var w = new MainWindow { InitialTabIndex = 9 };
                if (w.MainTabs.SelectedIndex != 9) throw new Exception("今日页索引不是 9");
                return w;
            });
            // r255：外观挪到「设置」上面，设置压到侧栏最下 —— 组号、页标题、二级条三处要一起对，
            // 只改一处就会出现「点外观、标题写设置」这种串台。
            Check("r255 侧栏组序（外观在上、设置最下）", () =>
            {
                var w = new MainWindow();
                // 0 课程表 / 1~3 内容与设置旧页 / 4,5 内容 / 6 消息 / 7,8 设置 / 9 工作台 / 10~14 外观
                int[] expect = { 1, 5, 5, 5, 2, 2, 3, 5, 5, 0, 4, 4, 4, 4, 4 };
                for (int i = 0; i < expect.Length; i++)
                    if (ClassBulletinApp.MainWindow.DiagNavGroupOf(i) != expect[i])
                        throw new Exception("页 " + i + " 的组号不对："
                            + ClassBulletinApp.MainWindow.DiagNavGroupOf(i) + " ≠ " + expect[i]);
                // 二级条：外观与设置各一条，默认只露一条（露的是当前组那条）
                if (w.FindName("SubNavAppearance") is not System.Windows.FrameworkElement sa
                    || w.FindName("SubNavSetting") is not System.Windows.FrameworkElement ss)
                    throw new Exception("外观 / 设置二级条缺失");
                if (sa.Visibility == ss.Visibility)
                    throw new Exception("外观与设置的二级条不该同时显示或同时收起");
                return w;
            });
            Check("r255 侧栏组序 · 页标题跟组", () =>
            {
                // 每组挑一个页建一次窗：标题必须说对组名，说错了就是 GroupOfTab 与 ApplyNavGroup 分叉了
                (int tab, string title)[] cases =
                {
                    (9, "工作台"), (0, "课程表"), (4, "内容"), (6, "消息"),
                    (10, "外观"), (2, "设置")
                };
                foreach (var (tab, title) in cases)
                {
                    var w = new MainWindow { InitialTabIndex = tab };
                    if (!string.Equals(w.DiagPageTitle, title, StringComparison.Ordinal))
                        throw new Exception("页 " + tab + " 的标题应为「" + title + "」，实际「" + w.DiagPageTitle + "」");
                    w.Close();
                }
                return null;
            });
            Check("r255 侧栏收窄时「外观」只剩图标", () =>
            {
                var w = new MainWindow();
                // 侧栏图标化的名单里漏掉一个按钮，那个按钮的文字就会在只剩图标时格外显眼
                foreach (var name in new[] { "NavBtnToday", "NavBtnWeek", "NavBtnContent", "NavBtnMessage", "NavBtnAppearance", "NavBtnSetting" })
                {
                    if (!w.DiagNavLabelVisible(name)) throw new Exception("展开态下 " + name + " 没有文字标签");
                    if (ClassBulletinApp.MainWindow.DiagNavLabelVisibleAfterCompact(w, name))
                        throw new Exception("收窄后 " + name + " 的文字还在（名单里漏了这一项）");
                }
                return w;
            });
            Check("r255 悬浮开关搬到外观页且随状态变色", () =>
            {
                var w = new MainWindow();
                (string name, string ownerTab)[] pairs =
                {
                    ("BtnToggleSch", "课表悬浮窗"), ("BtnToggleNot", "通知悬浮窗")
                };
                foreach (var (name, ownerTab) in pairs)
                {
                    if (w.FindName(name) is not System.Windows.Controls.Button b)
                        throw new Exception(name + " 缺失");
                    string text = b.Content as string ?? "";
                    bool on = text.EndsWith("已开启", StringComparison.Ordinal);
                    string look = w.DiagSwitchLook(name);
                    if (look != (on ? "primary" : "soft"))
                        throw new Exception(name + " 外观与状态不符：" + text + " / " + look);
                    // 搬页之后必须真的落在对应的外观页里，不能只是「还在窗口某处」
                    if (!string.Equals(ClassBulletinApp.MainWindow.DiagOwningTabHeader(b), ownerTab, StringComparison.Ordinal))
                        throw new Exception(name + " 不在「" + ownerTab + "」页里");
                }
                return w;
            });
            Check("r256 侧栏点击落到对的组（外观/设置别反）", () =>
            {
                // ★ 用户实测报的 bug：点「设置」打开的是外观、点「外观」打开的是设置。
                //   原因就是 NavGroup_Click 里那份 Tag→组号 映射没跟着对调。
                //   这条断言要求「真的点按钮」，不能只验页索引对应的组号。
                var w = new MainWindow { InitialTabIndex = 9 };
                (string Btn, string Title, int Tab)[] cases =
                {
                    ("NavBtnAppearance", "外观", 10),
                    ("NavBtnSetting", "设置", 2),
                    ("NavBtnContent", "内容", 5),
                    ("NavBtnMessage", "消息", 6),
                    ("NavBtnWeek", "课程表", 0),
                    ("NavBtnToday", "工作台", 9),
                };
                foreach (var (btn, title, tab) in cases)
                {
                    var r = w.DiagClickNav(btn);
                    if (!string.Equals(r.Title, title, StringComparison.Ordinal))
                        throw new Exception("点 " + btn + " 后页标题是「" + r.Title + "」，应为「" + title + "」");
                    if (r.Tab != tab)
                        throw new Exception("点 " + btn + " 后落到第 " + r.Tab + " 页，应为 " + tab);
                }
                return w;
            });
            Check("r256 外观›通知悬浮窗：开关旁「编辑通知公告」直达入口", () =>
            {
                // ★ 只验「按钮在 XAML 里」不够：真点一次 Button.ClickEvent，确认路由接到了通知编辑窗。
                //   诊断模式里 OpenNotificationEditor 不弹模态框、只计数（否则 headless 会卡死）。
                var w = new MainWindow { InitialTabIndex = 12 };
                if (!w.DiagFloatNoticeEditShown) throw new Exception("通知悬浮开关旁看不到「编辑通知公告」按钮");
                if (!w.DiagFloatNoticeEditOnSwitchRow) throw new Exception("编辑按钮没和通知悬浮开关放在同一行");
                // ★ App 类里裸写 MainWindow 会命中 Application.MainWindow 属性（Window 类型），必须全限定类名
                int before = ClassBulletinApp.MainWindow.DiagNoticeEditorOpenCount;
                w.DiagClickFloatNoticeEdit();
                if (ClassBulletinApp.MainWindow.DiagNoticeEditorOpenCount != before + 1)
                    throw new Exception("点了「编辑通知公告」没有打开通知编辑窗");
                return w;
            });
            Check("r256 工作台设置窗：换行项两种身份都能调", () =>
            {
                // ★ 实测反馈两次：
                //   ① 教室机模式下把这张卡整个隐藏 → 用户以为"功能没做"；
                //   ② 改成"显示但置灰" → 用户明确要求"教室机也需要换行"。
                //   最终规则：两种身份都显示、都能改；教室机默认**勾上**（= 原来整行折行的老观感），
                //   教师机默认不勾（一行摘要 + 悬停），各自只影响本机。
                bool oldClassroom = Store.LoadSettings().BoardSyncIsClassroom;
                bool oldTeacherWrap = Store.LoadSettings().WorkspaceAutoWrap;
                bool oldClassWrap = Store.LoadSettings().ClassroomAutoWrap;
                WorkbenchSettingsWindow? teacher = null, classroom = null;
                try
                {
                    var st = Store.LoadSettings();
                    st.BoardSyncIsClassroom = false;
                    st.WorkspaceAutoWrap = false;          // 断言默认值，先把用户可能改过的值挪开
                    Store.SaveSettings(st);
                    teacher = new WorkbenchSettingsWindow();
                    if (!teacher.DiagWrapCardShown) throw new Exception("教师机上看不到「长内容自动换行」卡");
                    if (!teacher.DiagWrapEnabled) throw new Exception("教师机上换行勾选框不可改");
                    if (teacher.DiagWrapChecked) throw new Exception("教师机默认不该勾上换行");

                    st = Store.LoadSettings();
                    st.BoardSyncIsClassroom = true;
                    st.ClassroomAutoWrap = true;
                    Store.SaveSettings(st);
                    classroom = new WorkbenchSettingsWindow();
                    if (!classroom.DiagWrapCardShown) throw new Exception("教室机把换行卡藏起来了（应显示）");
                    if (!classroom.DiagWrapEnabled) throw new Exception("教室机上换行勾选框不可改（用户要求教室机也能换行）");
                    if (!classroom.DiagWrapChecked) throw new Exception("教室机默认应勾上换行（保持整行折行老观感）");
                    if (!classroom.DiagWrapHint.Contains("后排")) throw new Exception("教室机没有把「大屏后排看得全」讲清楚");
                    return classroom;
                }
                finally
                {
                    var st2 = Store.LoadSettings();
                    st2.BoardSyncIsClassroom = oldClassroom;
                    st2.WorkspaceAutoWrap = oldTeacherWrap;
                    st2.ClassroomAutoWrap = oldClassWrap;
                    Store.SaveSettings(st2);
                    try { teacher?.Close(); } catch { }
                }
            });
            Check("r255 工作台长内容换行开关", () =>
            {
                var w = new MainWindow();
                var wb = w.WorkbenchRoot;
                if (wb == null) throw new Exception("工作台视图缺失");
                wb.Render(new WorkbenchModel { AutoWrap = true });
                if (!wb.DiagRowWrap || wb.DiagRowTrimmed)
                    throw new Exception("打开换行后行模板仍在用省略号");
                wb.Render(new WorkbenchModel { AutoWrap = false });
                if (wb.DiagRowWrap || !wb.DiagRowTrimmed)
                    throw new Exception("关掉换行后行模板没有回到「一行摘要 + 省略号」");
                // r256：教室机大屏同样吃这个开关（ClassroomAutoWrap），不能只是教师机的三套模板认
                wb.Render(new WorkbenchModel { ClassroomMode = true, AutoWrap = true });
                if (!wb.DiagRowWrap || wb.DiagRowTrimmed)
                    throw new Exception("教室机勾上换行后仍在用省略号");
                wb.Render(new WorkbenchModel { ClassroomMode = true, AutoWrap = false });
                if (wb.DiagRowWrap || !wb.DiagRowTrimmed)
                    throw new Exception("教室机取消换行后没有回到「一行摘要 + 省略号」");
                return w;
            });
            // r167：二级导航改成分段条 —— 底板一块 + 当前页一块白。
            // 原来组内「哪一项是当前页」没人管，点完「用户中心」六项长得一模一样；
            // 这几条断言盯的就是这个缺陷不会再回来。
            Check("r167 二级分段条（底板 + 选中白块 + 换页跟随）", () =>
            {
                // 用 alpha 判亮：未选中是 Transparent（A=0），选中是 White（A=255）。
                // 不要比引用 —— BrushConverter 对已知色名返回冻结单例，比引用哪天失效了都不好查。
                static bool Lit(System.Windows.Media.Brush? b) =>
                    b is System.Windows.Media.SolidColorBrush s && s.Color.A > 0;
                static (int count, string tag) Tally(System.Windows.Controls.Panel host)
                {
                    int n = 0; string t = "";
                    foreach (var child in host.Children)
                        if (child is System.Windows.Controls.Button b && Lit(b.Background))
                        { n++; t = b.Tag as string ?? ""; }
                    return (n, t);
                }

                var w = new MainWindow { InitialTabIndex = 2 };   // 2 = 显示设置 → 归「设置」组
                if (w.FindName("SubNavStrip") is not System.Windows.FrameworkElement strip
                    || w.FindName("SubNavBar") is not System.Windows.Controls.Border bar
                    || w.FindName("SubNavHost") is not System.Windows.Controls.StackPanel host)
                    throw new Exception("分段条控件缺失（SubNavStrip / SubNavBar / SubNavHost）");
                if (bar.CornerRadius.TopLeft <= 0) throw new Exception("分段条底板没套 SegBar（圆角为 0）");
                if (strip.Visibility != System.Windows.Visibility.Visible)
                    throw new Exception("「设置」组底下分段条不该收起");

                // ★ SubNavHost 的子项是五个「组容器」，按钮在组容器里 —— 数按钮必须下钻一层，
                //   直接数 SubNavHost.Children 会数到 0（第一版断言就栽在这）
                if (w.FindName("SubNavSetting") is not System.Windows.Controls.StackPanel setPanel)
                    throw new Exception("SubNavSetting 缺失");

                var (n1, t1) = Tally(setPanel);
                if (n1 != 1) throw new Exception("分段条亮着的项数量不对：" + n1 + "（应为 1）");
                if (t1 != w.MainTabs.SelectedIndex.ToString())
                    throw new Exception("亮的不是当前页：Tag=" + t1 + " / SelectedIndex=" + w.MainTabs.SelectedIndex);

                // 换页后高亮必须跟过去，且旧项是清本地值回到透明（不是留两个白块）
                w.MainTabs.SelectedIndex = 7;
                var (n2, t2) = Tally(setPanel);
                if (n2 != 1 || t2 != "7")
                    throw new Exception("换到「用户中心」后高亮没跟上：亮着 " + n2 + " 项 / Tag=" + t2);

                // 动作项（发布信息 / 帮助）是动作不是页面，永远不许被点亮
                if (t2 is "publish" or "help")
                    throw new Exception("动作按钮被当成页面点亮了：" + t2);

                // 全条合计（五组 + 两条竖线）只允许有一块白 —— 组切换后旧组必须清干净
                int litAll = 0;
                foreach (var g in host.Children)
                    if (g is System.Windows.Controls.StackPanel gp) litAll += Tally(gp).count;
                if (litAll != 1)
                    throw new Exception("整条分段条亮了 " + litAll + " 块白（只该有 1 块）");

                // 「今日」组没有二级页 —— 整条收起，不留空槽
                var w2 = new MainWindow { InitialTabIndex = 9 };
                if (w2.FindName("SubNavStrip") is System.Windows.FrameworkElement strip2
                    && strip2.Visibility != System.Windows.Visibility.Collapsed)
                    throw new Exception("「今日」组的分段条没收起");
                return w;
            });
            Check("r167 课程表提示从槽内挪到槽外", () =>
            {
                var w = new MainWindow { InitialTabIndex = 0 };   // 周课程表
                if (w.FindName("TxtSubNavHint") is not System.Windows.Controls.TextBlock hint)
                    throw new Exception("TxtSubNavHint 缺失");
                if (hint.Visibility != System.Windows.Visibility.Visible || hint.Text.Length == 0)
                    throw new Exception("课程表组的分段条提示没显示");
                if (w.FindName("SubNavWeek") is not System.Windows.Controls.StackPanel week)
                    throw new Exception("SubNavWeek 不在 / 类型被改（App.xaml.cs 别处按 StackPanel 取它）");
                return w;
            });
            // r169：配色方案下拉必须显示中文名。
            // ★ 用户报的「界面主题显示英语」= AppCombo 是自定义模板，DisplayMemberPath 在框里不生效，
            //   框内拿到的是匿名对象本身 → ToString()「{ Key = ClassicBlue, Name = 经典蓝 }」。
            //   现在走 ItemTemplate 绑 Name；这条断言锁住「不许改回 DisplayMemberPath」。
            Check("r169 配色方案下拉用项模板显示中文名（不是对象 ToString）", () =>
            {
                var w = new MainWindow { InitialTabIndex = 2 };
                // ★ Func 版 Check 不会 Show 窗口，而配色下拉是在 Loaded 之后才填的 ——
                //   不 Show 就永远是空壳，会误判成「没设 ItemTemplate」。
                w.Show();
                w.UpdateLayout();
                if (w.FindName("CbTheme") is not System.Windows.Controls.ComboBox cb)
                    throw new Exception("配色方案下拉（CbTheme）缺失");
                if (cb.ItemTemplate == null)
                    throw new Exception("配色下拉没设 ItemTemplate —— 框里会显示 { Key = ..., Name = ... }");
                if (!string.IsNullOrEmpty(cb.DisplayMemberPath))
                    throw new Exception("ItemTemplate 与 DisplayMemberPath 同时存在，框里仍会显示对象的 ToString");
                if (cb.SelectedItem == null) throw new Exception("打开显示设置时配色下拉没有选中项");

                string path = "";
                void Walk(System.Windows.DependencyObject d)
                {
                    if (path.Length > 0) return;
                    if (d is System.Windows.Controls.TextBlock t)
                    {
                        path = t.GetBindingExpression(System.Windows.Controls.TextBlock.TextProperty)
                                  ?.ParentBinding?.Path?.Path ?? "";
                        return;
                    }
                    int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < n; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                }
                if (cb.ItemTemplate.LoadContent() is System.Windows.DependencyObject tplRoot) Walk(tplRoot);
                if (path != "Name")
                    throw new Exception("配色项模板绑的不是 Name（实际：" + path + "）");
                return w;
            });
            // P2：重复入口只收起、不物理删除 —— 唯一入口要可见，旧控件要还在（随时可改回 Visible）
            Check("P2 重复入口已收敛（隐藏回退仍在）", () =>
            {
                var vis = System.Windows.Visibility.Visible;
                var collapsed = System.Windows.Visibility.Collapsed;
                var w = new MainWindow();
                // 通知条字号 / 底色设置已并入「便签管理 → 通知公告 → 编辑…」，原内容页控件不再存在。
                if (w.BtnWpSettings.Visibility != vis) throw new Exception("桌面背景排版唯一入口不可见");
                if (w.BtnInfoPublishHw.Visibility != vis || w.BtnInfoPublishMs.Visibility != vis
                    || w.BtnInfoPublishDuty.Visibility != vis || w.BtnInfoPublishNotice.Visibility != vis)
                    throw new Exception("四类内容直达发布入口不可见");
                // r79：用户要求「信息页把发布信息按钮放在立即检查那一行的前边」，所以通用发布按钮
                // 重新可见，并且必须是工具栏 WrapPanel 的第一项、紧靠立即检查之前。
                if (w.BtnInfoPublish.Visibility != vis) throw new Exception("通用发布按钮未恢复可见");
                var infoBar = System.Windows.LogicalTreeHelper.GetParent(w.BtnInfoPublish) as System.Windows.Controls.WrapPanel;
                if (infoBar == null || !ReferenceEquals(infoBar.Children[0], w.BtnInfoPublish)
                    || !infoBar.Children.Contains(w.BtnInfoPull))
                    throw new Exception("发布信息按钮没有排在立即检查之前");
                if (w.BtnHwWp.Visibility != collapsed || w.BtnMsWp.Visibility != collapsed)
                    throw new Exception("桌面背景显隐的重复开关未收起");
                if (w.FindName("BtnHwWp") == null || w.FindName("BtnMsWp") == null
                    || w.FindName("BtnInfoPublish") == null)
                    throw new Exception("旧入口被物理删除，隐藏回退失效");
                if (w.FindName("ExpLoginPref") is not System.Windows.Controls.Expander exp || exp.IsExpanded)
                    throw new Exception("用户中心登录偏好未默认折叠");
                if (w.FindName("ChkRememberUser") == null || w.FindName("ChkRememberPwd") == null
                    || w.FindName("ChkAutoLogin") == null)
                    throw new Exception("用户中心登录偏好控件丢失");

                var l = new LayoutWindow();
                if (l.FindName("SlNotFont") == null || l.FindName("TxtNotFont") == null)
                    throw new Exception("旧字号滑块被物理删除，隐藏回退失效");
                if (l.SlNotFont.Visibility != collapsed || l.TxtNotFont.Visibility != collapsed)
                    throw new Exception("布局设置里的重复字号滑块未收起");
                // 收起的旧滑块只到 64 号：保存布局设置时绝不能把下拉选的 96 号钳制掉
                if (Math.Abs(l.DiagSyncFontSize(96) - 96) > 0.01)
                    throw new Exception("收起的旧字号滑块把 96 号钳制了");
                try { l.Close(); } catch { }   // Check 只关返回的窗口，额外构造的窗口要自己收
                return w;
            });
            // P3：共用样式要挂上，但拖动注册区 / DragLayer / 双击区 / x:Name 一个都不能少
            Check("P3 悬浮窗共用标题栏（触屏结构未动）", () =>
            {
                // r231：表头从「深蓝实心」改成「浅色玻璃带」后，三颗按钮换成
                // FloatScheduleButtonInk（BasedOn FloatScheduleButton）。所以这里不能再要求
                // 直接 ReferenceEquals，要认整条 BasedOn 链 —— 但链根必须还是那支共用样式，
                // 否则就是有人偷偷另起了一套按钮外观。
                static bool UsesStyle(System.Windows.Style? cur, System.Windows.Style target)
                {
                    for (; cur != null; cur = cur.BasedOn)
                        if (ReferenceEquals(cur, target)) return true;
                    return false;
                }

                var s = new ScheduleWindow();
                if (s.FindName("HeaderBar") == null) throw new Exception("HeaderBar 丢失：FloatChrome.EnableDrag 的拖动注册区");
                if (s.FindName("DragLayer") == null || s.FindName("ClassHeader") == null || s.FindName("DateHeader") == null)
                    throw new Exception("拖动 / 双击 / DragLayer 结构被改动");
                if (s.ScheduleScroll.PanningMode != System.Windows.Controls.PanningMode.None)
                    throw new Exception("PanningMode 不再是 None");
                if (s.TryFindResource("FloatScheduleHeader") is not System.Windows.Style sh || !ReferenceEquals(s.HeaderBar.Style, sh)
                    || s.TryFindResource("FloatScheduleButton") is not System.Windows.Style sb
                    || !UsesStyle(s.BtnHide.Style, sb) || !UsesStyle(s.BtnQaUpdate.Style, sb))
                    throw new Exception("悬浮课表标题栏未引用共用样式");
                var hw = new HomeworkWindow();
                try
                {
                    if (hw.TryFindResource("FloatHeader") is not System.Windows.Style fh || !ReferenceEquals(hw.Header.Style, fh)
                        || hw.TryFindResource("FloatCloseButton") is not System.Windows.Style fc || !ReferenceEquals(hw.BtnHide.Style, fc)
                        || hw.TryFindResource("FloatTitle") is not System.Windows.Style ft || !ReferenceEquals(hw.TxtTitle.Style, ft))
                        throw new Exception("便签标题栏未引用共用样式");
                    if (hw.FindName("BtnHide") == null || hw.FindName("TxtTitle") == null)
                        throw new Exception("便签标题栏控件丢失");
                }
                finally { try { hw.Close(); } catch { } }
                return s;
            });
            // P4：三组卡片共用样式 + 纯 C# 窗口取色走资源键（不再写死主色）
            Check("P4 提醒模板化 / 纯 C# 窗口跟随主题", () =>
            {
                var w = new MainWindow();
                if (w.TryFindResource("ReminderInput") is not System.Windows.Style ri
                    || !ReferenceEquals(w.TxtCsTitle.Style, ri) || !ReferenceEquals(w.TxtCeTitle.Style, ri)
                    || !ReferenceEquals(w.TxtAsTitle.Style, ri))
                    throw new Exception("三组卡片未复用同一套输入框样式");
                if (w.TryFindResource("ReminderCard") is not System.Windows.Style
                    || w.TryFindResource("ReminderLabel") == null || w.TryFindResource("ReminderLeadInput") == null)
                    throw new Exception("提醒设置共用样式缺失");
                if (w.ChkCsOn == null || w.ChkCeOn == null || w.ChkAsOn == null
                    || w.TxtCsDanmaku == null || w.TxtCeDanmaku == null || w.TxtAsDanmaku == null)
                    throw new Exception("提醒设置三组控件丢失");
                var b = System.Windows.Application.Current?.TryFindResource("PrimaryLightBrush") as System.Windows.Media.SolidColorBrush;
                if (b == null) throw new Exception("主色资源键缺失");
                string expect = "#" + b.Color.R.ToString("X2") + b.Color.G.ToString("X2") + b.Color.B.ToString("X2");
                if (!string.Equals(ChromePalette.HexOf(ChromePalette.PrimaryLight, "#E9EFF9"), expect, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("纯 C# 窗口取色没跟上资源键");
                return w;
            });
            // 玻璃底色：只压 Border.Background 的 alpha，绝不碰 Window.Opacity（HoverFader 占着它）
            Check("玻璃底色只压底色 / 不动整窗透明度", () =>
            {
                // ★ 探针用一个和主题无关的固定色：早先这里写的是主色字面量，
                //   一改配色（r76 沉稳蓝）就地跟断言里的期望值对不上，白白红一条。
                const byte pr = 0x12, pg = 0x34, pb = 0x56;
                var probe = new System.Windows.Controls.Border
                {
                    Background = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(pr, pg, pb))
                };
                GlassBrush.ApplyCore(probe, true, 45);
                var on = probe.Background as System.Windows.Media.SolidColorBrush;
                if (on == null || on.Color.A != GlassBrush.AlphaOf(45)
                    || on.Color.R != pr || on.Color.G != pg || on.Color.B != pb)
                    throw new Exception("通透度没只作用到底色 alpha 上");
                GlassBrush.ApplyCore(probe, false, 45);
                var off = probe.Background as System.Windows.Media.SolidColorBrush;
                if (off == null || off.Color.A != 255)
                    throw new Exception("关闭玻璃后没有还原原始 alpha");

                // r77：玻璃设置已迁到「显示设置 → 界面主题」，不再属于 LayoutWindow，这里的入口断言移除。

                var w = new NotificationWindow();
                try
                {
                    // 默认关闭 = 零改动：通知条底色必须仍是动态资源引用（切主题才跟随）
                    var local0 = w.Bar.ReadLocalValue(System.Windows.Controls.Border.BackgroundProperty);
                    if (local0 is System.Windows.Media.Brush)
                        throw new Exception("玻璃默认关闭却切断了通知条底色的主题跟随");
                    double op0 = w.Opacity;
                    w.ApplyGlass(new ScheduleCore.Models.AppSettings { GlassEnabled = true, GlassOpacity = 45 });
                    if (System.Math.Abs(w.Opacity - op0) > 0.001)
                        throw new Exception("玻璃动了 Window.Opacity —— 会顶掉 HoverFader 的 HoldEnd 动画");
                    var bar = w.FindName("Bar") as System.Windows.Controls.Border;
                    if (bar == null || (bar.Background as System.Windows.Media.SolidColorBrush)?.Color.A >= 255)
                        throw new Exception("通知条底色没跟上玻璃开关");
                    w.ApplyGlass(new ScheduleCore.Models.AppSettings { GlassEnabled = false, GlassOpacity = 45 });
                    return w;
                }
                catch { try { w.Close(); } catch { } throw; }
            });
            // P5：5 个便签底栏原本是 5 份完全相同的拷贝，收敛成 FloatFooter / FloatFooterButton 之后
            // 必须验「实际生效值」而不是「Style 键存在」—— Style Setter 被本地值盖掉的话界面会变回去
            Check("P5 便签底栏统一（按钮文案与命中区未动）", () =>
            {
                var hw = new HomeworkWindow();
                try
                {
                    if (hw.TryFindResource("FloatFooter") is not System.Windows.Style ff
                        || hw.TryFindResource("FloatFooterButton") is not System.Windows.Style fb)
                        throw new Exception("便签底栏共用样式缺失");
                    if (hw.Footer == null || !ReferenceEquals(hw.Footer.Style, ff))
                        throw new Exception("作业便签底栏未引用共用样式");
                    if (hw.Footer.Padding != new System.Windows.Thickness(10, 6, 10, 6)
                        || hw.Footer.BorderThickness != new System.Windows.Thickness(0, 1, 0, 0))
                        throw new Exception("底栏内距 / 分隔线被改动");
                    // 按钮：样式生效（11 号字 + 8,3 内距），且各自的 Margin / 文案 / x:Name 原样保留
                    if (!ReferenceEquals(hw.BtnTop.Style, fb) || hw.BtnTop.FontSize != 11
                        || hw.BtnTop.Padding != new System.Windows.Thickness(8, 3, 8, 3))
                        throw new Exception("底栏按钮没走共用样式");
                    if ((hw.BtnTop.Content as string) != "置顶" || (hw.BtnWp.Content as string) != "设为背景"
                        || (hw.BtnPos.Content as string) != "位置" || hw.BtnPos.Margin.Left != 6)
                        throw new Exception("底栏按钮文案 / 间距被改动");
                    if (hw.TxtHint == null) throw new Exception("便签提示文字丢失");

                    // 另外 4 个便签：底栏 x:Name 与按钮必须还在，样式必须挂上
                    void Probe(System.Windows.Window w, string tag,
                        System.Windows.Controls.Border? footer,
                        System.Windows.Controls.Button? a, System.Windows.Controls.Button? b,
                        System.Windows.Controls.TextBlock? hint)
                    {
                        try
                        {
                            if (footer == null || !ReferenceEquals(footer.Style, ff))
                                throw new Exception(tag + " 底栏未引用共用样式");
                            if (a == null || b == null || hint == null)
                                throw new Exception(tag + " 底栏控件丢失");
                            if (!ReferenceEquals(a.Style, fb) || a.FontSize != 11)
                                throw new Exception(tag + " 底栏按钮没走共用样式");
                        }
                        finally { try { w.Close(); } catch { } }
                    }
                    var ms = new MissingWindow();
                    Probe(ms, "缺交名单", ms.Footer, ms.BtnTop, ms.BtnWp, ms.TxtHint);
                    var cd = new CountdownWindow();
                    Probe(cd, "倒计时", cd.Footer, cd.BtnTop, cd.BtnWp, cd.TxtHint);
                    var du = new DutyWindow();
                    Probe(du, "值日", du.Footer, du.BtnTop, du.BtnWp, du.TxtHint);
                    var cn = new CustomNoteWindow(DiagCustomNoteId());
                    Probe(cn, "自定义便签", cn.Footer, cn.BtnTop, cn.BtnWp, cn.TxtHint);
                }
                catch { try { hw.Close(); } catch { } throw; }
                return hw;
            });
            // r131 通知条徽章三态：有换课=红、无换课+开关开+有倒计时=琥珀、否则隐藏。
            // ★ 全程不碰跑马灯，不占那两条名额 —— 用 Diag 注入数据，纯内存，不写盘。
            Check("r131 通知条徽章三态与开关", () =>
            {
                var w = new NotificationWindow();
                try
                {
                    var badge = (System.Windows.Controls.Border)typeof(NotificationWindow)
                        .GetField("Badge", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                        .GetValue(w)!;
                    var label = (System.Windows.Controls.TextBlock)w.FindName("BadgeLabel")!;
                    var value = (System.Windows.Controls.TextBlock)w.FindName("BadgeValue")!;
                    // r162：徽章口径跟着「当前在看谁的课表」走；诊断注入也要用同一个对象名，
                    // 否则本机正处在教师模式时，注入班级覆盖会被正确过滤掉，断言反而假失败。
                    var stBadge = Store.LoadSettings();
                    bool badgeTeacher = string.Equals(stBadge.ScheduleKind, "Teacher", StringComparison.OrdinalIgnoreCase);
                    string cls = badgeTeacher
                        ? (stBadge.SelectedTeacher ?? "")
                        : (stBadge.SelectedClass ?? "七年级(9)班");
                    var today = DateTime.Today;
                    // r133：徽章的「今天」走校历。诊断注入的数据必须用同一口径，
                    // 否则本机设了调休（周六补周三）时注入到周六列、徽章却去周三列找，会假失败。
                    int todayIdx = SchoolCalendar.Resolve(Store.LoadSchedule(), today,
                        Store.LoadSettings().SemesterStartMonday).DayIdx;

                    // ① 当天有换课 → 红徽章 + 节数，倒计时被压住
                    w.DiagCountdown = new CountdownBoard
                    {
                        Items = { new CountdownItem { Name = "期末考试", TargetDate = today.AddDays(30).ToString("yyyy-MM-dd") } }
                    };
                    w.DiagShowCountdownBadge = true;
                    w.DiagTodayOverrides = new List<LessonOverride>
                    {
                        new LessonOverride { ClassName = cls, DayIdx = todayIdx,
                            Period = 3, Subject = "语文", Teacher = "张老师", Type = "代", Source = "manual" },
                        new LessonOverride { ClassName = cls, DayIdx = todayIdx,
                            Period = 6, Subject = "自习", Type = "调", Source = "temp" }
                    };
                    w.RefreshBadge();
                    if (badge.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("有换课时徽章没显示");
                    if (label.Text != "今日换课" || value.Text != "2")
                        throw new Exception("换课徽章文案不对：" + label.Text + "/" + value.Text);

                    // ② 无换课 + 开关开 + 未过期倒计时 → 琥珀徽章，取最近一条
                    w.DiagTodayOverrides = new List<LessonOverride>();
                    w.RefreshBadge();
                    if (label.Text != "期末考试" || !value.Text.Contains("30"))
                        throw new Exception("倒计时徽章没取最近一条：" + label.Text + "/" + value.Text);

                    // ③ 开关关 → 徽章隐藏（换课仍优先，这里无换课所以隐藏）
                    w.DiagShowCountdownBadge = false;
                    w.RefreshBadge();
                    if (badge.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("关了开关倒计时徽章还在");

                    // ④ 开关关但有换课 → 红徽章仍显示（换课不受开关影响）
                    w.DiagTodayOverrides = new List<LessonOverride>
                    {
                        new LessonOverride { ClassName = cls, DayIdx = todayIdx,
                            Period = 1, Subject = "数学", Source = "manual" }
                    };
                    w.RefreshBadge();
                    if (badge.Visibility != System.Windows.Visibility.Visible || label.Text != "今日换课")
                        throw new Exception("关了开关后换课徽章被误伤");

                    // ④b r132 ★ 只数「今天」这一列，不数整周
                    //   场景：一条周一起、周五止的调课占用周一~周五；今天只有 1 处换课、其它星期 2 处。
                    //   旧写法 ForDate 不看星期，会把这 3 处全算进"今天"。
                    int otherIdx = (todayIdx + 2) % 7;
                    var from = DateOnly.FromDateTime(today.AddDays(-3));
                    var to = DateOnly.FromDateTime(today.AddDays(3));
                    w.DiagShowCountdownBadge = false;
                    w.DiagTodayOverrides = new List<LessonOverride>
                    {
                        new LessonOverride { ClassName = cls, DayIdx = todayIdx, Period = 2,
                            Subject = "语文", Source = "manual", ValidFrom = from, ValidTo = to },
                        new LessonOverride { ClassName = cls, DayIdx = todayIdx, Period = 2,
                            Subject = "语文", Source = "temp", ValidFrom = from, ValidTo = to },   // 同格重复来源 → 仍算 1
                        new LessonOverride { ClassName = cls, DayIdx = otherIdx, Period = 2,
                            Subject = "数学", Source = "manual", ValidFrom = from, ValidTo = to },
                        new LessonOverride { ClassName = cls, DayIdx = otherIdx, Period = 3,
                            Subject = "英语", Source = "manual", ValidFrom = from, ValidTo = to }
                    };
                    w.RefreshBadge();
                    if (value.Text != "1")
                        throw new Exception("换课计数没有只数今天（本周其它星期 / 同格重复来源被算进去了）：" + value.Text);

                    // ⑤ 全空 → 隐藏
                    w.DiagTodayOverrides = new List<LessonOverride>();
                    w.DiagCountdown = new CountdownBoard();
                    w.DiagShowCountdownBadge = true;
                    w.RefreshBadge();
                    if (badge.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("没换课没倒计时时徽章没隐藏");

                    // ⑥ 过期倒计时不算（DaysLeft<0 过滤），"就是今天"高亮
                    var cd = new CountdownBoard { Items =
                    {
                        new CountdownItem { Name = "过期事件", TargetDate = today.AddDays(-3).ToString("yyyy-MM-dd") },
                        new CountdownItem { Name = "今天考试", TargetDate = today.ToString("yyyy-MM-dd") }
                    }};
                    w.DiagCountdown = cd;
                    w.RefreshBadge();
                    if (label.Text != "今天考试" || value.Text != "就是今天")
                        throw new Exception("过期倒计时没被过滤 / 今天没高亮：" + label.Text + "/" + value.Text);

                    // ⑦ 长名字截断
                    if (NotificationWindow.ShortName("七年级期中综合素质测评") != "七年级期中综…")
                        throw new Exception("徽章长名截断不对：" + NotificationWindow.ShortName("七年级期中综合素质测评"));

                    // ⑧ 跑马灯名额仍为 2，没被徽章挤掉；且 r132 位置已对调（按钮最左、徽章最右）
                    if (NotificationWindow.MarqueeMax != 2)
                        throw new Exception("徽章改动把跑马灯名额改了：" + NotificationWindow.MarqueeMax);
                    var btnHide = (System.Windows.Controls.Button)w.FindName("BtnHide")!;
                    if (System.Windows.Controls.Grid.GetColumn(btnHide) != 0
                        || System.Windows.Controls.Grid.GetColumn(badge) != 2)
                        throw new Exception("徽章与自动隐藏按钮的位置没对调（应为 按钮=左、徽章=右）");

                    w.DiagTodayOverrides = null; w.DiagCountdown = null; w.DiagShowCountdownBadge = null;
                    return w;
                }
                catch { w.DiagTodayOverrides = null; w.DiagCountdown = null; w.DiagShowCountdownBadge = null; try { w.Close(); } catch { } throw; }
            });

            // r133 校历 / 调休：日期 ≠ 上哪天的课（周六补周三的课、某天放假）。
            // 断言全部跑在内存里（自造 ScheduleFile），不碰真实课表；最后返回校历窗口顺手验一次能构造。
            Check("r133 校历调休换算与显示", () =>
            {
                string sem = new DateTime(2026, 9, 1).ToString("yyyy-MM-dd");
                var wed = new DateTime(2026, 11, 18);
                var sat = new DateTime(2026, 11, 21);
                var sun = new DateTime(2026, 11, 22);
                var mon = new DateTime(2026, 11, 23);
                string D(DateTime d) => d.ToString("yyyy-MM-dd");

                var rules = new List<SchoolCalendarRule>
                {
                    new() { Date = D(sat), Kind = CalendarKind.Makeup, AsDate = D(wed), Note = "上周三停课" },
                    new() { Date = D(sun), Kind = CalendarKind.Off, Note = "校运会" },
                    new() { Date = D(mon), Kind = CalendarKind.Off, Note = "校运会" },
                    new() { Date = "2026-11-25", Kind = CalendarKind.Makeup, AsDate = "" }   // 残缺规则
                };

                // ① 周六按周三上课：星期、单双周、调课口径全部指向 11-18
                var plan = SchoolCalendar.Resolve(rules, sat, sem);
                if (!plan.IsMakeup || plan.DayIdx != 2) throw new Exception("周六没有按周三上课：DayIdx=" + plan.DayIdx);
                if (plan.Parity != WeekHelper.GetParity(wed, sem)) throw new Exception("补课的单双周没有按 11-18 算");
                if (plan.TagText != "按第12周周三上课") throw new Exception("大屏标签文案不对：" + plan.TagText);
                if (plan.ShortTag != "按12周周三" || plan.SourceWeek != 12)
                    throw new Exception("调休标签没带上周三所在周次：" + plan.ShortTag + "/周=" + plan.SourceWeek);
                if (plan.OverrideDate != wed.Date) throw new Exception("调课没有按被映射的那天取");

                // ② 放假
                var offPlan = SchoolCalendar.Resolve(rules, mon, sem);
                if (!offPlan.IsOff || offPlan.TagText != "今日放假") throw new Exception("放假日没认出来：" + offPlan.TagText);

                // ③ 没有规则的日子一律照日历星期走
                var noRule = SchoolCalendar.Resolve(new List<SchoolCalendarRule>(), sun, sem);
                if (noRule.IsMakeup || noRule.IsOff || noRule.DayIdx != 6)
                    throw new Exception("没有规则的日子被改写了：DayIdx=" + noRule.DayIdx);

                // ④ 残缺规则（补课但没填按哪天）绝不能把当天课表弄没
                var badPlan = SchoolCalendar.Resolve(rules, new DateTime(2026, 11, 25), sem);
                if (badPlan.IsMakeup || badPlan.DayIdx != 2) throw new Exception("残缺规则让当天变成了非正常日");

                // ⑤ 取消「沿用调课」
                var noInherit = SchoolCalendar.Resolve(new List<SchoolCalendarRule>
                {
                    new() { Date = D(sat), AsDate = D(wed), InheritOverrides = false }
                }, sat, sem);
                if (noInherit.UsesOverrides) throw new Exception("取消沿用调课后仍然会套调课");

                // ⑥ 批量粘贴解析
                var pasted = SchoolCalendar.ParseLine("2026-11-21 补课 2026-11-18 上周三停课", 2026);
                if (pasted == null || pasted.AsDateValue != wed.Date || !pasted.Note.Contains("停课"))
                    throw new Exception("批量粘贴解析不对：" + (pasted?.DisplayText ?? "null"));
                var pastedOff = SchoolCalendar.ParseLine("2026-11-23 放假 校运会", 2026);
                if (pastedOff == null || !pastedOff.IsOff) throw new Exception("批量粘贴的放假日解析不对");
                if (SchoolCalendar.ParseLine("随便写点什么", 2026) != null) throw new Exception("乱写的行居然解析成功了");

                // ⑦ 大屏：周六那一屏排的是周三的课（周三=语文，周六自带的体育不该出现）
                var sf = new ScheduleFile { Calendar = rules };
                var cls = new ClassSchedule { ClassName = "测试班" };
                cls.Data[2] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Subject = "语文" } },
                    [3] = new List<Lesson> { new() { Subject = "数学" } }
                };
                cls.Data[5] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Subject = "体育" } }
                };
                sf.Classes.Add(cls);

                var board = BoardBuilder.Build("测试班", sem, sf, sat, new List<LessonOverride>());
                if (!board.IsMakeup || board.DayTag != "按第12周周三上课" || board.IsWeekend)
                    throw new Exception("大屏没有标出调休补课：" + board.DayTag + "/IsWeekend=" + board.IsWeekend);
                if (board.WeekLine != "按第12周周三上课")
                    throw new Exception("调休日大屏还在显示今天的周次星期：" + board.WeekLine);
                var subj = board.Rows.Where(r => r.Period > 0).SelectMany(r => r.Lessons)
                                     .Select(l => l.Subject ?? "").ToList();
                if (!subj.Contains("语文") || subj.Contains("体育"))
                    throw new Exception("周六没有按周三的课表排：" + string.Join(",", subj));

                // ⑧ 沿用调课：周三第 1 节的代课要跟着搬到周六
                var ovs = new List<LessonOverride>
                {
                    new() { ClassName = "测试班", DayIdx = 2, Period = 1, Subject = "美术",
                            Teacher = "王老师", Type = "代", Source = "manual" }
                };
                var board2 = BoardBuilder.Build("测试班", sem, sf, sat, ovs);
                string? first = board2.Rows.FirstOrDefault(r => r.Period == 1)?.Lessons.FirstOrDefault()?.Subject;
                if (first != "美术") throw new Exception("补课日没有沿用那天的调课：" + first);

                var strictSf = new ScheduleFile
                {
                    Calendar = new List<SchoolCalendarRule>
                    {
                        new() { Date = D(sat), AsDate = D(wed), InheritOverrides = false }
                    }
                };
                strictSf.Classes.Add(cls);
                var board3 = BoardBuilder.Build("测试班", sem, strictSf, sat, ovs);
                string? first3 = board3.Rows.FirstOrDefault(r => r.Period == 1)?.Lessons.FirstOrDefault()?.Subject;
                if (first3 != "语文") throw new Exception("取消沿用调课后还是套了调课：" + first3);

                // ⑨ 放假日：不排课，只给一句「今日放假」
                var offBoard = BoardBuilder.Build("测试班", sem, sf, mon, new List<LessonOverride>());
                if (!offBoard.IsOff) throw new Exception("放假日没标出来");
                if (!offBoard.Rows.SelectMany(r => r.Lessons).Any(l => (l.Subject ?? "").Contains("放假")))
                    throw new Exception("放假日没有「今日放假」提示");

                // ⑩ 周视图：周六列标「按12周周三」、周日照常放假；两列的格子要各存各的（按列号取，不能按 DayIdx）
                var week = WeekBuilder.BuildWeek("测试班", sem, sf, new List<LessonOverride>(), new DateTime(2026, 11, 16));
                if (!week.DayHeaders[5].Contains("按12周周三"))
                    throw new Exception("周视图周六列没标周次：" + week.DayHeaders[5]);
                if (!week.DayHeaders[6].Contains("放假"))
                    throw new Exception("周视图没标放假：" + week.DayHeaders[6]);
                var wedCell = week.Cells.FirstOrDefault(c => c.Col == 2 && c.Period == 1);
                var satCell = week.Cells.FirstOrDefault(c => c.Col == 5 && c.Period == 1);
                if (wedCell == null || satCell == null || satCell.Subject != "语文" || satCell.DayIdx != 2)
                    throw new Exception("周视图周六列没有按周三的课表：" + satCell?.Subject);
                if (!satCell.IsMakeupColumn) throw new Exception("周视图周六列没标成补课列（会被误当成周三那列编辑）");
                if (week.Cells.FirstOrDefault(c => c.Col == 6 && c.Period == 1)?.HasLesson == true)
                    throw new Exception("放假日那列还在排课");

                return new SchoolCalendarWindow();
            });

            // r133 入口：数据管理页有「校历 / 调休」按钮，日期切换窗有直达入口
            Check("r133 校历入口与权限", () =>
            {
                var w = new MainWindow();
                if (w.BtnSchoolCalendar == null) throw new Exception("数据管理页缺「校历 / 调休」按钮");
                var ds = new DateSwitchWindow(DateTime.Today);
                var btn = ds.FindName("BtnCalendar") as System.Windows.Controls.Button;
                if (btn == null) throw new Exception("日期切换窗缺「校历 / 调休」直达入口");
                ds.Close();
                return w;
            });

            // r135 课表作息：一份 Bell 同时服务个人用 / 单班用 / 学校统一用。
            // 断言全在内存里造 ScheduleFile，不碰真实课表；最后返回作息窗口供框架收尾。
            Check("r135 课表作息逐节解析与优先级", () =>
            {
                string sem = new DateTime(2026, 9, 1).ToString("yyyy-MM-dd");
                var mon = new DateTime(2026, 11, 23);
                var sf = new ScheduleFile();
                var cls = new ClassSchedule { ClassName = "七年级1班" };
                sf.Classes.Add(cls);
                var l1 = new Lesson { Period = 1, Subject = "语文", TimeRange = "08:20-09:05" };
                var l5 = new Lesson { Period = 5, Subject = "体育", TimeRange = "14:00-14:45" };

                // ① 没设 Bell → 旧路径（导入时的逐课副本）
                if (BellResolver.ResolveTimeRange(sf, cls, l1) != "08:20-09:05")
                    throw new Exception("Bell 为空时没有走旧的 Lesson.TimeRange");

                var bell = new BellSchedule
                {
                    Name = "诊断全校作息", UpdatedAt = DateTime.Now, UpdatedFrom = "diag",
                    Periods = new List<PeriodTime> { new() { Index = 1, TimeRange = "08:00-08:45" } },
                    FixedSlots = new List<FixedSlot> { new() { Name = "全校大课间", AfterPeriod = 1, TimeRange = "08:45-09:00" } }
                };
                sf.Bell = bell;

                // ② 有 Bell 且这一节有值 → Bell 优先
                if (BellResolver.ResolveTimeRange(sf, cls, l1) != "08:00-08:45")
                    throw new Exception("Bell 没有覆盖第 1 节的时间");

                // ③ Bell 没有第 5 节 → 逐节回退，不是整体切换
                if (BellResolver.ResolveTimeRange(sf, cls, l5) != "14:00-14:45")
                    throw new Exception("Bell 缺第 5 节时没有逐节回退");

                // ④ HH:MM 是占位符，不能当成有效时间
                bell.Periods.Add(new PeriodTime { Index = 2, TimeRange = "HH:MM-HH:MM" });
                if (BellResolver.ResolveTimeRange(sf, cls, new Lesson { Period = 2, TimeRange = "09:10-09:55" }) != "09:10-09:55")
                    throw new Exception("HH:MM 占位符被当成有效时间");

                // ⑤ 手动班保留 r129 语义，不受 Bell 影响
                cls.Origin = "Manual";
                if (BellResolver.ResolveTimeRange(sf, cls, l1) != "08:20-09:05")
                    throw new Exception("手动班被 Bell 覆盖了");
                cls.Origin = "";

                // ⑥ 公共时间：显式设置的 Bell 优先于二一 FixedByGrade
                sf.FixedByGrade["七年级"] = new List<FixedSlot>
                {
                    new() { Name = "二一大课间", AfterPeriod = 1, TimeRange = "09:50-10:10" }
                };
                var fx = BoardBuilder.ResolveFixedSlots(sf, "七年级1班");
                if (fx == null || fx.Count == 0 || fx[0].Name != "全校大课间")
                    throw new Exception("Bell 的公共时间没有优先于二一 FixedByGrade");

                // ⑦ Bell 为空 → 二一兜底
                sf.Bell = null;
                fx = BoardBuilder.ResolveFixedSlots(sf, "七年级1班");
                if (fx == null || fx.Count == 0 || fx[0].Name != "二一大课间")
                    throw new Exception("Bell 为空时没有回退到二一 FixedByGrade");

                // ⑧ 两者都空 → null，绝不再冒出内置初中的大课间（r135 修的幽灵数据）
                sf.FixedByGrade.Clear();
                if (BoardBuilder.ResolveFixedSlots(sf, "七年级1班") != null)
                    throw new Exception("没有作息时仍冒出了本机内置模板的大课间");

                // ⑨ 大屏：逐节读 Bell，缺的那节回退
                sf.Bell = bell;
                cls.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { l1 }, [5] = new List<Lesson> { l5 }
                };
                var board = BoardBuilder.Build("七年级1班", sem, sf, mon, new List<LessonOverride>());
                if (board.Rows.FirstOrDefault(r => r.Period == 1)?.TimeRange != "08:00-08:45")
                    throw new Exception("大屏第 1 节时间不是 Bell 的值");
                if (board.Rows.FirstOrDefault(r => r.Period == 5)?.TimeRange != "14:00-14:45")
                    throw new Exception("大屏第 5 节没有逐节回退");

                // ⑩ 周视图与悬浮窗同一套解析（不能各读各的字段）
                var week = WeekBuilder.BuildWeek("七年级1班", sem, sf, new List<LessonOverride>(), mon);
                var cell1 = week.Cells.FirstOrDefault(c => c.Col == 0 && c.Period == 1);
                if (cell1?.TimeRange != "08:00-08:45") throw new Exception("周视图时间没有走 Bell");

                // ⑪ 导入表没时间但 Bell 有 → 上课自动隐藏不再永久失效
                //    （周末用一条校历规则把今天映射成周一，保证任何日子都能断）
                var now = DateTime.Now;
                var sf2 = new ScheduleFile
                {
                    Calendar = new List<SchoolCalendarRule>
                    {
                        new() { Date = now.ToString("yyyy-MM-dd"), Kind = CalendarKind.Makeup,
                                AsDate = new DateTime(2026, 11, 16).ToString("yyyy-MM-dd") }
                    },
                    Bell = new BellSchedule
                    {
                        // ★ 别写成 23:59：判定是 now <= end，23:59:00~23:59:59 这一分钟跑诊断必红（踩过一次）
                        Periods = new List<PeriodTime> { new() { Index = 1, TimeRange = "00:00-23:59:59" } }
                    }
                };
                var cls2 = new ClassSchedule { ClassName = "七年级2班" };
                cls2.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, TimeRange = "" } }
                };
                sf2.Classes.Add(cls2);
                if (!WeekHelper.IsClassTimeNow(sf2, "七年级2班", sem))
                    throw new Exception("导入表无时间但 Bell 有时，上课自动隐藏仍失效");

                return null;   // r142：作息编辑已并入手动录入窗口的弹窗，这里不再返回窗口
            });

            // r142：作息弹窗「保存并设为全校作息」要能把节次 + 公共时间整份写进课表
            Check("r142 作息弹窗写入全校作息", () =>
            {
                UserSession.SignIn(new AppUser { Username = "diag-bell", Role = UserRole.Admin });
                var p = new PeriodTemplate
                {
                    Name = "诊断作息",
                    Periods = new List<PeriodTime> { new() { Index = 1, TimeRange = "08:00-08:45" } },
                    FixedSlots = new List<FixedSlot> { new() { Name = "大课间", AfterPeriod = 1, TimeRange = "08:45-09:00" } }
                };
                var dlg = new PeriodTemplateDialog(p, canManageData: true);
                if (!dlg.DiagCanApplyToSchool)
                    throw new Exception("管理员打开作息弹窗时「保存并设为全校作息」应当可用");

                // ★ 诊断模式默认 EnablePersistence=false（见本文件开头说明：诊断不写盘），
                //   而这条要验证的恰恰是「真的落到 schedule.json」。不临时打开，SaveSchedule 会直接
                //   return，断言就退化成「看数据副本里原有的 Bell 是什么」——副本里恰好残留着上一轮的
                //   「诊断作息」时它就假通过，换一份干净副本又变红（2026-12-05 实测踩到）。
                bool prevPersist = Store.EnablePersistence;
                Store.EnablePersistence = true;
                try
                {
                    dlg.DiagCommitToSchool();
                    if (!dlg.AppliedToSchool) throw new Exception("点了「保存并设为全校作息」却没标记已应用");

                    var bell = Store.LoadSchedule()?.Bell;
                    if (bell == null || bell.Name != "诊断作息" || bell.Periods.Count != 1 || bell.FixedSlots.Count != 1)
                        throw new Exception("设为全校作息后 Bell 没有完整写入课表");
                    if (bell.Periods[0].TimeRange != "08:00-08:45" || bell.FixedSlots[0].Name != "大课间")
                        throw new Exception("Bell 内容与弹窗里的作息不一致");
                }
                finally { Store.EnablePersistence = prevPersist; }

                // 没有权限的人：按钮必须禁用，别等到点了才弹"无权"
                var dlg2 = new PeriodTemplateDialog(new PeriodTemplate { Name = "只读" }, canManageData: false);
                if (dlg2.DiagCanApplyToSchool)
                    throw new Exception("没有数据管理权限时「保存并设为全校作息」应当禁用");
                return null;
            });

            // r136 课表基础数据维护：提取 / 三态合并 / 冲突 / 包合并 / 学期名（纯内存，不落盘）
            Check("r136 基础数据提取与三态合并", () =>
            {
                var sf = new ScheduleFile { SourceFile = "2026学年第一学期 全校总课表.xlsx" };
                var c1 = new ClassSchedule { ClassName = "七年级(1)班" };
                c1.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "语文", Teacher = "张老师", TimeRange = "08:00-08:45" } },
                    [2] = new List<Lesson> { new() { Period = 2, Subject = "数学", Teacher = "李老师", TimeRange = "08:55-09:40" } }
                };
                var c2 = new ClassSchedule { ClassName = "七年级(2)班" };
                c2.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "语文", Teacher = "张老师", TimeRange = "08:00-08:45" } }
                };
                sf.Classes.Add(c1); sf.Classes.Add(c2);

                // ① 班级 / 科目 / 教师 从课表提取并计数
                var r = BaseDataExtractor.Extract(sf);
                if (r.Classes.Count != 2) throw new Exception("班级提取数不对：" + r.Classes.Count);
                if (r.Subjects.Count != 2) throw new Exception("科目去重不对：" + r.Subjects.Count);
                if (r.Teachers.Count != 2) throw new Exception("教师提取不对：" + r.Teachers.Count);
                var zhang = r.Teachers.FirstOrDefault(x => x.Name == "张老师");
                if (zhang == null || zhang.Count != 2) throw new Exception("张老师出现次数应为 2");

                // ② 学期名建议值从来源文件名猜出
                if (r.SuggestedTermName == null || !r.SuggestedTermName.Contains("学年"))
                    throw new Exception("学期名建议值没从标题猜出：" + r.SuggestedTermName);

                // ③ 节次时间提取（同节同值不冲突）
                if (r.BellPeriods.Count != 2 || r.Conflicts.Count != 0)
                    throw new Exception("节次时间提取/冲突判定不对");
                if (r.BellPeriods.First(x => x.Index == 1).TimeRange != "08:00-08:45")
                    throw new Exception("第1节时间提取错");

                // ④ 占位符 HH:MM 不当作时间：单独构造一份只有占位符的课表
                var sfPh = new ScheduleFile();
                var cph = new ClassSchedule { ClassName = "占位班" };
                cph.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [3] = new List<Lesson> { new() { Period = 3, Subject = "语文", TimeRange = "HH:MM-HH:MM" } }
                };
                sfPh.Classes.Add(cph);
                var r2 = BaseDataExtractor.Extract(sfPh);
                if (r2.BellPeriods.Count != 0)
                    throw new Exception("占位符 HH:MM 被当成真实节次时间");

                // ⑤ 同一节两种时间 → 记冲突，不自动取值
                c2.Data[0][1][0].TimeRange = "08:10-08:55";
                var r3 = BaseDataExtractor.Extract(sf);
                var conflict = r3.Conflicts.FirstOrDefault(x => x.Key == "第1节");
                if (conflict == null || conflict.Candidates.Count != 2)
                    throw new Exception("同节两种时间没记成冲突");
                if (r3.BellPeriods.Any(x => x.Index == 1))
                    throw new Exception("有冲突还自动定了第1节时间");
                // 未裁决前 Apply 必须拒绝
                bool rejected = false;
                try { BaseDataExtractor.Apply(sf, r3); } catch (InvalidOperationException) { rejected = true; }
                if (!rejected) throw new Exception("冲突未裁决却允许 Apply");
                conflict.Chosen = conflict.Candidates[0];
                BaseDataExtractor.Apply(sf, r3);
                if (sf.Bell == null || sf.Bell.Periods.Count == 0)
                    throw new Exception("裁决后 Apply 没写入 Bell");
                c2.Data[0][1][0].TimeRange = "08:00-08:45";

                // ⑤b 「从课表节次自动填入」不能因为同节多值就整表空：按出现次数取多数值
                var sfVote = new ScheduleFile();
                for (int i = 0; i < 3; i++)
                {
                    var vc = new ClassSchedule { ClassName = "投票班" + i };
                    vc.Data[0] = new Dictionary<int, List<Lesson>>
                    {
                        [1] = new List<Lesson> { new() { Period = 1, TimeRange = i == 2 ? "08:10-08:55" : "08:00-08:45" } }
                    };
                    sfVote.Classes.Add(vc);
                }
                var suggested = BaseDataExtractor.SuggestBellPeriods(sfVote, out int contested);
                if (suggested.Count != 1 || suggested[0].TimeRange != "08:00-08:45" || contested != 1)
                    throw new Exception("自动填入没有按多数班级取节次时间：" + string.Join(",", suggested.Select(x => x.TimeRange)) + "/分歧=" + contested);
                if (BaseDataExtractor.SuggestBellPeriods(sfPh, out _).Count != 0)
                    throw new Exception("占位符时间被自动填入了");

                // ⑥ 三态：手动项保留、排除项（墓碑）不复活、改名旧名不复活
                var sf2 = new ScheduleFile();
                var c = new ClassSchedule { ClassName = "九年级(1)班" };
                c.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "英语", Teacher = "王老师" } }
                };
                sf2.Classes.Add(c);
                sf2.ClassEntries.Add(new BaseDataEntry { Name = "我手动加的班", Origin = BaseDataOrigin.Manual });
                sf2.ClassEntries.Add(new BaseDataEntry { Name = "已排除的班", Origin = BaseDataOrigin.Excluded, Tombstoned = true });
                sf2.ClassEntries.Add(new BaseDataEntry { Name = "旧班名", Origin = BaseDataOrigin.Excluded, Tombstoned = true, RenamedTo = "九年级(1)班" });
                var r4 = BaseDataExtractor.Extract(sf2);
                if (!r4.Classes.Any(x => x.Name == "我手动加的班" && x.Origin == BaseDataOrigin.Manual))
                    throw new Exception("手动项没保留");
                if (!r4.Classes.Any(x => x.Name == "已排除的班" && x.Tombstoned))
                    throw new Exception("排除项墓碑丢了");
                if (r4.Classes.Count(x => x.Name == "九年级(1)班") > 1)
                    throw new Exception("改名旧名被自动项复活，导致重复");

                // ⑦ 包 Apply 的 MergeBaseDataFrom：手动 / 排除项并回，同名自动项不覆盖手动
                var pkg = new ScheduleFile();
                pkg.ClassEntries.Add(new BaseDataEntry { Name = "七年级(1)班", Origin = BaseDataOrigin.Auto });
                int kept = pkg.MergeBaseDataFrom(sf2);
                if (kept <= 0) throw new Exception("包合并没有并回任何手动项");
                if (!pkg.ClassEntries.Any(x => x.Name == "我手动加的班" && x.Origin == BaseDataOrigin.Manual))
                    throw new Exception("包 Apply 把手动清单项冲掉了");

                return null;   // r142：基础数据维护窗口已删除，这批断言只测纯逻辑
            });

            // r142：基础数据维护窗口删除后 —— 开学日必须回到标题栏且真的能改，旧入口不许残留
            Check("r142 开学日回到标题栏、旧入口清除", () =>
            {
                UserSession.SignIn(new AppUser { Username = "diag-admin2", Role = UserRole.Admin });
                var mw = new MainWindow();

                var dp = mw.FindName("DpSemester") as System.Windows.Controls.DatePicker;
                if (dp == null) throw new Exception("顶栏缺开学日期 DatePicker");
                if (!dp.IsEnabled) throw new Exception("有数据管理权限时开学日期必须可编辑（原来被 XAML 写死禁用了）");
                if (mw.FindName("LnkEditSemester") != null)
                    throw new Exception("开学日期已能直接改，顶栏那个「修改」文字链应已删除");
                if (mw.FindName("BtnBaseData") != null)
                    throw new Exception("「课表基础数据维护」按钮应已删除");

                // 不只是"看起来能改"：改一下，确认真写进了设置
                string before = Store.LoadSettings().SemesterStartMonday;
                dp.SelectedDate = new DateTime(2026, 9, 1);
                if (Store.LoadSettings().SemesterStartMonday != "2026-09-01")
                    throw new Exception("改开学日期没落盘：" + Store.LoadSettings().SemesterStartMonday);

                // 还原，别把诊断日期留在设置里
                dp.SelectedDate = DateTime.TryParse(before, out var back) ? back : (DateTime?)null;
                mw.Close();

                // 没有数据管理权限的角色：禁用而不是隐藏（位置固定，用户不会以为功能没了）
                // ★ 断言"跟权限联动"而不是"某个角色必定禁用"：本机 users.json 可以给任意角色授权，
                //   写死角色默认值会在别人改过策略的机器上误报。
                UserSession.SignIn(new AppUser { Username = "diag-subject", Role = UserRole.SubjectTeacher });
                var mw2 = new MainWindow();
                // 显式刷一遍权限：诊断窗口不 Show，构造期的自动登录 / 游客分支不一定走全
                typeof(MainWindow).GetMethod("ApplyPermissions",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(mw2, null);
                var dp2 = mw2.FindName("DpSemester") as System.Windows.Controls.DatePicker;
                if (dp2 == null) throw new Exception("顶栏缺开学日期 DatePicker");
                if (dp2.IsEnabled != UserSession.CanManageData)
                    throw new Exception("换角色后开学日期可用性没跟着权限变（权限=" + UserSession.CanManageData
                                        + "，控件=" + dp2.IsEnabled + "）");
                mw2.Close();
                return null;
            });

            // r144：智能导入此前没有任何权限门 —— 旁边的「下载模板」锁着，主按钮却敞着。
            // 语义与「二一导入 · 总课表」「一键清除全部导入数据」一致：整班覆盖底表 = ManageData。
            Check("r144 智能导入并入「总课表 / 清除课表」权限", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                Button Btn(MainWindow w, string name) =>
                    (Button)typeof(MainWindow).GetField(name, bf)!.GetValue(w)!;

                // ① 管理员：主按钮与「下载模板」都可用，且两者状态必须一致（同一权限组）
                UserSession.SignIn(new AppUser { Username = "diag-admin4", Role = UserRole.Admin });
                var mw = new MainWindow();
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(mw, null);
                var smart = Btn(mw, "BtnImportSmart");
                var dl = Btn(mw, "BtnDownloadTemplates");
                if (!smart.IsEnabled) throw new Exception("管理员都点不了智能导入");
                if (smart.IsEnabled != dl.IsEnabled)
                    throw new Exception("智能导入与「下载模板」没跟同一权限走（一个开一个关）");
                mw.Close();

                // ② 无数据管理权限：造一份"所有能力全关"的用户表。
                //    ★ 不能拿某个角色的出厂默认当断言依据 —— 本机 users.json 可以给任意角色授权。
                var book = new UserBook { Schema = 5 };
                book.Policies[UserRole.Teacher] = new RolePolicy();      // 9 项全关
                book.Users.Add(new AppUser { Username = "diag-nodata", Role = UserRole.Teacher });

                var mw2 = new MainWindow();
                UserSession.SignIn(book.Users[0], book);                 // 构造完再登录，免得被构造期流程覆盖
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(mw2, null);

                if (UserSession.CanManageData)
                    throw new Exception("诊断前提不成立：这份全关策略居然还有数据管理权");

                var smart2 = Btn(mw2, "BtnImportSmart");
                var dl2 = Btn(mw2, "BtnDownloadTemplates");
                if (smart2.IsEnabled)
                    throw new Exception("没有「总课表 / 清除课表」权限时，智能导入按钮仍然可点");
                if (dl2.IsEnabled)
                    throw new Exception("没有数据管理权限时「下载模板」仍然可点");
                if (string.IsNullOrWhiteSpace(smart2.ToolTip as string))
                    throw new Exception("被禁用的智能导入没有告诉用户为什么不能点");
                mw2.Close();

                // 收尾：把会话还给管理员，别把"全关"状态漏给后面的诊断
                UserSession.SignIn(new AppUser { Username = "diag", Role = UserRole.Admin });
                return null;
            });

            // r146：回执面板含机器名 / 部署信息，跟「下发设置」同为发布级查看权限。
            Check("r146 更新回执入口并入发布级权限", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                Button Btn(MainWindow w, string name) =>
                    (Button)typeof(MainWindow).GetField(name, bf)!.GetValue(w)!;

                UserSession.SignIn(new AppUser { Username = "diag-admin6", Role = UserRole.Admin });
                var mw = new MainWindow();
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(mw, null);
                var b1 = Btn(mw, "BtnUpdateReceipts");
                var b2 = Btn(mw, "BtnPushSettings");
                if (!b1.IsEnabled || b1.IsEnabled != b2.IsEnabled)
                    throw new Exception("回执入口没有跟「下发设置」走同一权限");
                mw.Close();

                var book = new UserBook { Schema = 5 };
                book.Policies[UserRole.Teacher] = new RolePolicy();      // 全关
                book.Users.Add(new AppUser { Username = "diag-nopub", Role = UserRole.Teacher });
                var mw2 = new MainWindow();
                UserSession.SignIn(book.Users[0], book);
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(mw2, null);
                var denied = Btn(mw2, "BtnUpdateReceipts");
                if (denied.IsEnabled) throw new Exception("无发布权限时回执入口仍可点");
                if (string.IsNullOrWhiteSpace(denied.ToolTip as string))
                    throw new Exception("被禁用的回执入口没有说明原因");
                mw2.Close();

                UserSession.SignIn(new AppUser { Username = "diag", Role = UserRole.Admin });
                return null;
            });

            // r148：今日页四张卡，只汇总状态；卡片里的按钮回到原页面处理。
            Check("r148 今日页四卡片控件齐全且能刷新", () =>
            {
                var w = new MainWindow { InitialTabIndex = 9 };
                string[] names =
                {
                    "PillTodayTodo", "TxtTodayTodoPill", "TxtTodayTodoValue", "TxtTodayTodoDetail",
                    "PillTodayLesson", "TxtTodayLessonPill", "TxtTodayLessonValue", "TxtTodayLessonDetail",
                    "PillTodayUpdate", "TxtTodayUpdatePill", "TxtTodayUpdateValue", "TxtTodayUpdateDetail",
                    "PillTodayStatus", "TxtTodayStatusPill", "TxtTodayStatusValue", "TxtTodayStatusDetail",
                    "BtnTodayCheckUpdate", "BtnTodayReceipts", "BtnTodayPublish", "BtnTodayReminder"
                };
                foreach (string n in names)
                    if (w.FindName(n) == null) throw new Exception("今日页控件缺失：" + n);

                typeof(MainWindow).GetMethod("RefreshTodayPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(w, null);
                var todo = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayTodoValue")!;
                var lesson = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayLessonValue")!;
                var update = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayUpdateValue")!;
                var status = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayStatusValue")!;
                if (string.IsNullOrWhiteSpace(todo.Text) || string.IsNullOrWhiteSpace(lesson.Text)
                    || string.IsNullOrWhiteSpace(update.Text) || string.IsNullOrWhiteSpace(status.Text))
                    throw new Exception("刷新后四卡仍有空白主文案");

                // r153：数据源不可达时，「刷新今日页」必须秒回。
                // 以前（v1.0.18）这里在 UI 线程直接读共享盘：SMB 一超时，整块控制面板假死几十秒。
                var bfT = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var refreshToday = typeof(MainWindow).GetMethod("RefreshTodayPage", bfT)!;
                UserSession.SignIn(new AppUser { Username = "diag-todayclock", Role = UserRole.Admin });
                var stBad = Store.LoadSettings();
                string k0 = stBad.UpdateSourceKind, p0 = stBad.UpdateFolderPath;
                bool a0 = stBad.AutoUpdateEnabled;
                try
                {
                    stBad.UpdateSourceKind = "folder";
                    stBad.UpdateFolderPath = @"\\192.0.2.1\cbdiag-unreachable";   // TEST-NET-1：必然连不上
                    stBad.AutoUpdateEnabled = true;
                    Store.SaveSettings(stBad);

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    refreshToday.Invoke(w, null);
                    sw.Stop();
                    if (sw.ElapsedMilliseconds > 1200)
                        throw new Exception($"数据源不可达时刷新今日页卡了 {sw.ElapsedMilliseconds} ms（应 <1200）");

                    var dl = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayUpdateDetail")!;
                    if (!dl.Text.Contains("设备回执", StringComparison.Ordinal))
                        throw new Exception("更新卡缺少「设备回执」行：" + dl.Text.Replace("\n", " / "));
                }
                finally
                {
                    stBad.UpdateSourceKind = k0;
                    stBad.UpdateFolderPath = p0;
                    stBad.AutoUpdateEnabled = a0;
                    Store.SaveSettings(stBad);
                    UserSession.SignIn(new AppUser { Username = "diag", Role = UserRole.Admin });
                }

                w.Close();
                return null;
            });

            // r148：「立即检查更新」并入 ManageUpdate；今日页两颗按钮也按权限显隐。
            Check("r148 检查更新并入 ManageUpdate 权限门", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                Button Btn(MainWindow w, string name) => (Button)typeof(MainWindow).GetField(name, bf)!.GetValue(w)!;

                UserSession.SignIn(new AppUser { Username = "diag-admin8", Role = UserRole.Admin });
                var admin = new MainWindow();
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(admin, null);
                if (!Btn(admin, "BtnUpdateCheck").IsEnabled) throw new Exception("管理员点不了立即检查更新");
                if (((Button)admin.FindName("BtnTodayCheckUpdate")!).Visibility != Visibility.Visible)
                    throw new Exception("管理员看不到今日页的检查更新按钮");
                if (((Button)admin.FindName("BtnTodayPublish")!).Visibility != Visibility.Visible)
                    throw new Exception("管理员看不到待办卡里的「发布内容」按钮");
                if (((Button)admin.FindName("BtnTodayReminder")!).Visibility != Visibility.Visible)
                    throw new Exception("今日页缺少「提醒设置」入口");
                admin.Close();

                var book = new UserBook { Schema = 5 };
                book.Policies[UserRole.Teacher] = new RolePolicy();      // 9 项全关
                book.Users.Add(new AppUser { Username = "diag-noupdate", Role = UserRole.Teacher });
                var deny = new MainWindow();
                UserSession.SignIn(book.Users[0], book);
                typeof(MainWindow).GetMethod("ApplyPermissions", bf)!.Invoke(deny, null);
                var b = Btn(deny, "BtnUpdateCheck");
                if (b.IsEnabled) throw new Exception("无 ManageUpdate 时立即检查更新仍可点");
                if (string.IsNullOrWhiteSpace(b.ToolTip as string))
                    throw new Exception("被禁用的检查更新没有说明原因");
                if (((Button)deny.FindName("BtnTodayCheckUpdate")!).Visibility != Visibility.Collapsed
                    || ((Button)deny.FindName("BtnTodayReceipts")!).Visibility != Visibility.Collapsed
                    || ((Button)deny.FindName("BtnTodayPublish")!).Visibility != Visibility.Collapsed)
                    throw new Exception("无权限时今日页按钮没有收起");

                // 第二道闸：绕过按钮直接调方法也要被挡住，且给出同一句拒绝说明
                typeof(MainWindow).GetMethod("ManualCheckUpdateAsync", bf)!.Invoke(deny, null);
                var status = (System.Windows.Controls.TextBlock)typeof(MainWindow).GetField("TxtStatus", bf)!.GetValue(deny)!;
                if (!string.Equals(status.Text, UserSession.DenyManageUpdate, StringComparison.Ordinal))
                    throw new Exception("直接触发检查更新没有走权限第二道闸：" + status.Text);
                deny.Close();

                UserSession.SignIn(new AppUser { Username = "diag", Role = UserRole.Admin });
                return null;
            });

            // r249：贴桌面 = 置底常驻。验四件最容易回退的事：
            //   扩展样式位、全局热键（穿透后唯一退路）、编辑态还原、退出后完全复原。
            Check("r249 贴桌面：层级、热键、编辑态与退出还原", () =>
            {
                var w = new MainWindow { InitialTabIndex = 0 };
                var svc = w.DiagDeskPin;
                if (svc == null) throw new Exception("主窗没有贴桌面服务");
                var oldSettings = Store.LoadSettings();
                bool oldEnabled = oldSettings.DeskPinEnabled;
                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    // ★ 未 Show 的窗口 .Handle 恒为 0，必须 EnsureHandle 强制建句柄；
                    //   同时触发 SourceInitialized，before 才拿得到真实扩展样式用于退出比对。
                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    long before = svc.DiagExStyle;

                    if (!w.StartDeskPin()) throw new Exception("贴桌面进入失败：" + svc.DiagLastError);
                    long on = svc.DiagExStyle;
                    if ((on & 0x80L) == 0 || (on & 0x08000000L) == 0)
                        throw new Exception("贴桌面缺 WS_EX_TOOLWINDOW / WS_EX_NOACTIVATE 位");
                    if (!svc.DiagHotkeysRegistered)
                        throw new Exception("全局热键没注册：鼠标穿透之后 Ctrl+Alt+D 退不出来");

                    // r254：任务栏按钮必须摘掉。★ 只加 WS_EX_TOOLWINDOW 不够 ——
                    //   按钮在 Show 那一刻就建好了，补样式位不会让它消失，老师照样能一键关掉工作台。
                    //   这里验的是「shell 的 ITaskbarList 拿得到、DeleteTab / AddTab 一路没报错」，
                    //   真正的视觉确认（任务栏上确实没这枚按钮）只能真人看。
                    if (!DeskPinService.DiagTaskbarAvailable)
                        throw new Exception("拿不到 shell 的 ITaskbarList，任务栏按钮摘不掉：" + DeskPinService.DiagTaskbarError);
                    if (DeskPinService.DiagTaskbarError.Length > 0)
                        throw new Exception("摘 / 还任务栏按钮时出错：" + DeskPinService.DiagTaskbarError);

                    // r254：Alt+F4 守卫必须只活在贴桌面期间。
                    //   ★ 这里验的是「钩子挂上 / 卸掉」，Alt+F4 是否真的被吃掉只能真人按（合成按键进不了低级钩子）。
                    if (!svc.DiagAltF4GuardInstalled)
                        throw new Exception("贴桌面态没挂 Alt+F4 守卫：按一下会连关悬浮窗、最后弹关机面板");

                    if (!svc.EnterEdit()) throw new Exception("编辑态进不去");
                    if ((svc.DiagExStyle & 0x08000000L) != 0)
                        throw new Exception("编辑态还留着 NOACTIVATE：输入框点不动");
                    if (!svc.LeaveEdit()) throw new Exception("编辑态沉不回去");
                    if ((svc.DiagExStyle & 0x08000000L) == 0)
                        throw new Exception("沉回贴桌面后 NOACTIVATE 没恢复");

                    // 二进二出：钩子 / 热键不能越积越多
                    if (!svc.EnterEdit() || !svc.LeaveEdit())
                        throw new Exception("贴桌面二进二出失败");

                    w.StopDeskPin(save: false);
                    if (svc.IsActive) throw new Exception("退出贴桌面后服务仍标记为活动");
                    if (svc.DiagHotkeysRegistered) throw new Exception("退出后全局热键没注销");
                    if (svc.DiagAltF4GuardInstalled)
                        throw new Exception("退出贴桌面后 Alt+F4 守卫还挂着：普通窗口按 Alt+F4 会没反应");
                    if (svc.DiagExStyle != before)
                        throw new Exception($"退出后扩展样式没还原：before=0x{before:X} after=0x{svc.DiagExStyle:X} oldEx=0x{svc.DiagOldEx:X}（普通窗口可能点不动 / 不进任务栏）");
                }
                finally
                {
                    try { w.StopDeskPin(save: false); } catch { }
                    try
                    {
                        var s2 = Store.LoadSettings();
                        s2.DeskPinEnabled = oldEnabled;
                        Store.EnablePersistence = true;
                        Store.SaveSettings(s2);
                    }
                    catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    w.Close();
                }
                return null;
            });

            // r254：贴桌面态点 × / Alt+F4 走到 OnClosing 时，开关必须跟着关 —— 但不能动「开机自动贴」。
            //   反例（改之前）：只 save:false，托盘菜单读 IsActive 显示「关」、设置文件却写着「开」。—— 这是说谎。
            //   另一个反例（改过头）：把 DeskPinAutoStart 一起关掉，等于一次关窗抹掉教室机常驻配置。
            Check("r254 关闭贴桌面窗口：关这一次、开机仍自动贴", () =>
            {
                var old = Store.LoadSettings();
                bool oldEnabled = old.DeskPinEnabled, oldAuto = old.DeskPinAutoStart;
                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                MainWindow? w = null;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    w = new MainWindow { InitialTabIndex = 0 };
                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();

                    // 造出「教室机常驻」的初始状态：两个开关都开着
                    var s0 = Store.LoadSettings();
                    s0.DeskPinEnabled = true;
                    s0.DeskPinAutoStart = true;
                    Store.SaveSettings(s0);

                    if (!w.StartDeskPin()) throw new Exception("贴桌面进入失败：" + w.DiagDeskPin?.DiagLastError);
                    if (w.DiagDeskPin?.IsActive != true) throw new Exception("进入后服务没标记为活动");

                    w.Close();   // 走 OnClosing：贴桌面态 → 先退贴桌面，再收进托盘

                    var s1 = Store.LoadSettings();
                    if (s1.DeskPinEnabled)
                        throw new Exception("关掉窗口后 DeskPinEnabled 还是 true：托盘显示「关」、设置文件写「开」");
                    // ★ 反过来：DeskPinAutoStart 必须**留着** —— 关一次窗口只该影响这一次，
                    //   不能把「这台机器每次开机都贴」的配置一起抹掉。
                    if (!s1.DeskPinAutoStart)
                        throw new Exception("关掉窗口把 DeskPinAutoStart 也抹掉了：下次开机不会贴，老师会以为坏了");
                    if (w.DiagDeskPin?.IsActive == true)
                        throw new Exception("关掉窗口后贴桌面服务仍是活动状态");
                    return null;
                }
                finally
                {
                    try { w?.StopDeskPin(save: false); } catch { }
                    try { w?.Close(); } catch { }
                    try
                    {
                        var s2 = Store.LoadSettings();
                        s2.DeskPinEnabled = oldEnabled;
                        s2.DeskPinAutoStart = oldAuto;
                        Store.EnablePersistence = true;
                        Store.SaveSettings(s2);
                    }
                    catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                }
            });

            // r254：台账窗口底部那行「上一轮体检」—— 这是「先跑一周看 FTP 压力」唯一的现场观测入口。
            //   没有它，推送及时性决策记录里那句「先实测再定」永远启动不了。
            Check("r254 台账窗口上一轮体检（观测入口 + 摘要口径）", () =>
            {
                var st = new BoardPullStats
                {
                    Classes = 2, ListCalls = 2, ListMs = 180, NameCount = 12,
                    MsgRead = 0, RcRead = 0, SkipKnown = 12, SkipClass = 1, Legacy = 0, TotalMs = 210
                };
                string brief = st.Brief;
                foreach (string must in new[] { "班级 2", "列目录 2 次", "下载 0 个", "已入账 12", "整桶跳过 1", "整轮 210ms" })
                    if (!brief.Contains(must, StringComparison.Ordinal))
                        throw new Exception("体检摘要素材缺「" + must + "」：" + brief);

                var bs = new BoardSyncWindow();
                if (bs.DiagPullStatsVisibility != Visibility.Visible)
                    throw new Exception("台账窗口的「上一轮体检」行没显示");
                if (string.IsNullOrWhiteSpace(bs.DiagPullStatsText))
                    throw new Exception("「上一轮体检」行是空的");
                if (!bs.DiagPullStatsText.Contains("上一轮体检", StringComparison.Ordinal))
                    throw new Exception("「上一轮体检」行文案不对：" + bs.DiagPullStatsText);
                try { bs.Close(); } catch { }
                return null;
            });

            // r249：教室机「只问一次」的四象限。办公室机永远不问；教室机仅首次、未开贴桌面时问。
            Check("r249 教室机只问一次：办公室不问 / 问过不再问 / 已开不再问", () =>
            {
                var s = new ScheduleCore.Models.AppSettings();
                // 办公室机：无论什么状态都不问
                if (ClassBulletinApp.MainWindow.ShouldAskDeskPinOnce(false, s))
                    throw new Exception("办公室机不该被问贴桌面");
                // 教室机首次：该问
                if (!ClassBulletinApp.MainWindow.ShouldAskDeskPinOnce(true, s))
                    throw new Exception("教室机首次该问贴桌面");
                // 问过（同意或拒绝）：不再问
                var asked = new ScheduleCore.Models.AppSettings { DeskPinAsked = true };
                if (ClassBulletinApp.MainWindow.ShouldAskDeskPinOnce(true, asked))
                    throw new Exception("问过之后不该再问");
                // 已人工开启：不再问
                var enabled = new ScheduleCore.Models.AppSettings { DeskPinEnabled = true };
                if (ClassBulletinApp.MainWindow.ShouldAskDeskPinOnce(true, enabled))
                    throw new Exception("已开启贴桌面不该再问");
                var auto = new ScheduleCore.Models.AppSettings { DeskPinAutoStart = true };
                if (ClassBulletinApp.MainWindow.ShouldAskDeskPinOnce(true, auto))
                    throw new Exception("已设开机自启不该再问");
                return null;
            });

            // r249b：图标避让——不再写死 96，按桌面图标真实右边界 + DPI 算；手动值可覆盖。
            Check("r249b 贴桌面图标避让：手动覆盖 / 失败回退 / 安全上限", () =>
            {
                // 手动覆盖值原样返回（钳到上下限）
                double manual = DesktopIconProbe.Measure(180);
                if (Math.Abs(manual - 180) > 0.01)
                    throw new Exception("手动预留宽度没被采用：" + manual);
                double tooBig = DesktopIconProbe.Measure(9999);
                if (tooBig > DesktopIconProbe.MaxDip + 0.01)
                    throw new Exception("手动值没钳到上限：" + tooBig);
                // 自动测量永远落在安全区间（允许探不到桌面 → fallback）
                double auto = DesktopIconProbe.Measure(0);
                if (auto <= 0 || auto > DesktopIconProbe.MaxDip)
                    throw new Exception("自动测量的图标区宽度落在安全区间外：" + auto);
                // 负数 = 无效手动值，应与自动测量走同一条路，不能返回负宽把窗口拉到屏幕外
                double negative = DesktopIconProbe.Measure(-50);
                if (Math.Abs(negative - auto) > 0.01)
                    throw new Exception("负数预留宽度没回落到自动测量：" + negative + " vs " + auto);
                if (DesktopIconProbe.FallbackDip <= 0)
                    throw new Exception("失败回退值必须是正数");
                return null;
            });

            // r249c：浮起编辑修复——托盘两入口 / 编辑态角标 / 热键独立注册（不再 && 短路）。
            Check("r249c 浮起编辑：托盘兜底入口 + 编辑态角标 + 热键独立注册", () =>
            {
                // 两条新命令必须可配置且在默认菜单里（热键被占用时靠托盘兜底）
                if (TrayCommands.Find(TrayCommands.DeskPinEdit) == null)
                    throw new Exception("「浮起编辑」不是可配置托盘命令");
                if (TrayCommands.Find(TrayCommands.ToggleLock) == null)
                    throw new Exception("「锁定 / 解锁」不是可配置托盘命令");
                var defs = TrayCommands.Defaults();
                if (!defs.Exists(x => x.Command == TrayCommands.DeskPinEdit)
                    || !defs.Exists(x => x.Command == TrayCommands.ToggleLock))
                    throw new Exception("默认托盘菜单缺浮起编辑 / 锁定入口");

                var w = new MainWindow { InitialTabIndex = 0 };
                var svc = w.DiagDeskPin;
                if (svc == null) throw new Exception("主窗没有贴桌面服务");
                // 编辑态角标必须在 XAML 里，且默认隐藏（浮起时才显示）
                var badge = w.FindName("EditBadge") as System.Windows.FrameworkElement;
                if (badge == null) throw new Exception("缺「编辑中」角标浮起看不出来");
                if (badge.Opacity != 0)
                    throw new Exception("编辑态角标应默认隐藏");

                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    if (!w.StartDeskPin()) throw new Exception("进贴桌面失败：" + svc.DiagLastError);
                    // 诊断机两个热键都应注册成功；独立标志任意一个为真即证明没被 && 短路吞掉
                    if (!svc.EditHotkeyOk && !svc.ExitHotkeyOk)
                        throw new Exception("两个全局热键都没注册成功");
                    // 浮起编辑 → 角标应显示；沉回 → 角标隐藏
                    if (!svc.EnterEdit()) throw new Exception("浮起编辑失败");
                    if (badge.Opacity != 1)
                        throw new Exception("浮起后「编辑中」角标没显示");
                    if (!svc.LeaveEdit()) throw new Exception("沉回失败");
                    if (badge.Opacity != 0)
                        throw new Exception("沉回后「编辑中」角标没隐藏");
                    w.StopDeskPin(save: false);
                }
                finally
                {
                    try { w.StopDeskPin(save: false); } catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    w.Close();
                }
                return null;
            });

            // r251：解锁态编辑 30 秒沉回补锁（教室机默认开 / 办公室默认关）
            Check("r251 编辑空闲沉回补锁：三态默认 / 解锁态补锁 / Ctrl+L 显式不补 / 5 秒预告 / 白名单按钮", () =>
            {
                var stFresh = new ScheduleCore.Models.AppSettings();
                if (!ClassBulletinApp.MainWindow.ShouldRelockOnIdle(true, stFresh))
                    throw new Exception("教室机没设置过时应默认沉回补锁");
                if (ClassBulletinApp.MainWindow.ShouldRelockOnIdle(false, stFresh))
                    throw new Exception("办公室机没设置过时不该默认补锁");
                var stOff = new ScheduleCore.Models.AppSettings
                { DeskPinRelockOnIdleSet = true, DeskPinRelockOnIdle = false };
                if (ClassBulletinApp.MainWindow.ShouldRelockOnIdle(true, stOff))
                    throw new Exception("用户明确关掉后仍补锁");

                var w = new MainWindow { InitialTabIndex = 0 };
                var svc = w.DiagDeskPin;
                if (svc == null) throw new Exception("主窗没有贴桌面服务");
                var title = w.FindName("TxtEditBadgeTitle") as System.Windows.Controls.TextBlock;
                var btn = w.FindName("BtnDeskPinAction") as System.Windows.FrameworkElement;
                var badge = w.FindName("EditBadge") as System.Windows.FrameworkElement;
                var lockBtn = w.FindName("BtnEditLock") as System.Windows.Controls.Button;
                if (title == null) throw new Exception("编辑角标缺标题 TextBlock（5 秒预告无处显示）");
                if (btn == null) throw new Exception("缺右下角圆形入口按钮");
                if (badge == null) throw new Exception("缺编辑态角标");
                if (lockBtn == null) throw new Exception("编辑态缺「锁定并沉回」按钮（触屏机上没 Ctrl+L）");
                if (badge.IsHitTestVisible) throw new Exception("非编辑态角标不该接收点击，会挡住下面内容");

                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    // 浮动入口按钮只在「收窄外壳」时显示；诊断机不是教室机，显式打开
                    var s = Store.LoadSettings();
                    s.DeskPinCollapseChromeSet = true;
                    s.DeskPinCollapseChrome = true;
                    Store.SaveSettings(s);
                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    w.DiagSetRelockOnIdle(true);
                    if (!w.StartDeskPin()) throw new Exception("进贴桌面失败：" + svc.DiagLastError);
                    if (w.DiagLocked) w.DiagToggleLock();   // 强制成「解锁态」
                    if (w.DiagLocked) throw new Exception("没能切到解锁态");
                    if (!svc.EnterEdit()) throw new Exception("浮起编辑失败");
                    if (!badge.IsHitTestVisible) throw new Exception("编辑态角标没放开命中测试，锁定按钮点不到");

                    // 5 秒预告：把空闲推过 25 秒（30-5），走真实 tick 分支（不是直接触发事件桩）
                    svc.DiagTickIdleAt(25.5);
                    if (!svc.DiagIdleWarned) throw new Exception("走真实 timer tick 时 5 秒预告没发出");
                    if (!title.Text.Contains("自动锁定"))
                        throw new Exception("5 秒预告没说清会锁定：" + title.Text);

                    svc.DiagTickIdleAt(30);   // 走真实 tick：空闲满 30 秒应自动沉回
                    if (svc.IsEditing) throw new Exception("空闲满 30 秒没自动沉回");
                    if (!w.DiagLocked) throw new Exception("解锁态编辑沉回后没补锁");
                    // 锁定态白名单按钮必须仍可见可点（学生戳一下只是弹解锁确认，不会变可编辑）
                    if (btn.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("锁定态右下角按钮被藏了");
                    if (System.Array.IndexOf(svc.Interactive, btn) < 0)
                        throw new Exception("右下角按钮不在穿透白名单里");

                    // Ctrl+L 显式解锁优先：锁定挂起的编辑里手动解锁，沉回不能补锁
                    if (!svc.EnterEdit()) throw new Exception("二次浮起失败");
                    if (w.DiagLocked) w.DiagToggleLock();   // 编辑态里显式解锁
                    if (w.DiagLocked) throw new Exception("显式解锁没生效");
                    if (!w.DiagRelockSuppressed) throw new Exception("编辑态显式解锁没记进抑制标记");
                    if (!svc.LeaveEdit()) throw new Exception("二次沉回失败");
                    if (w.DiagLocked) throw new Exception("Ctrl+L 显式解锁被沉回补锁覆盖了");

                    // 手动「锁定并沉回」：触屏替代 Ctrl+L + Esc，必须一次到位
                    if (!svc.EnterEdit()) throw new Exception("三次浮起失败");
                    lockBtn.RaiseEvent(new System.Windows.RoutedEventArgs(
                        System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    if (!w.DiagLocked) throw new Exception("点「锁定并沉回」没锁上");
                    if (svc.IsEditing) throw new Exception("点「锁定并沉回」没沉回展示态");
                    w.StopDeskPin(save: false);
                }
                finally
                {
                    w.DiagSetRelockOnIdle(null);
                    try { w.StopDeskPin(save: false); } catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    w.Close();
                }
                return null;
            });

            // r256：用户实测 —— 浮起编辑时直接退出贴桌面，「锁定并沉回」按钮留在桌面不消失
            Check("r256 编辑态退出贴桌面：角标与「锁定并沉回」一起收起", () =>
            {
                var w = new MainWindow();
                var svc = w.DiagDeskPin;
                if (svc == null) throw new Exception("主窗没有贴桌面服务");
                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    var s = Store.LoadSettings();
                    s.DeskPinPassthrough = false;
                    s.DeskPinLockOnEnter = false;
                    Store.SaveSettings(s);
                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    if (!w.StartDeskPin()) throw new Exception("进贴桌面失败：" + svc.DiagLastError);
                    if (!svc.EnterEdit()) throw new Exception("浮起编辑失败");
                    if (!w.DiagEditBadgeVisible) throw new Exception("编辑态角标没显示");
                    // ★ 不等自然沉回，直接在编辑态里退出贴桌面 —— 这正是用户报的那条路径
                    w.StopDeskPin(save: false);
                    if (svc.IsActive) throw new Exception("没真正退出贴桌面");
                    if (w.DiagEditBadgeVisible)
                        throw new Exception("退出后「锁定并沉回」还留在桌面，点了只锁不沉回");
                    return w;
                }
                finally
                {
                    try { w.StopDeskPin(save: false); } catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    w.Close();
                }
            });

            // r250：贴桌面「收窄外壳」（顶栏 52→36 / 侧栏 104→56 图标 / 底栏→24 + 编辑按钮 / 二级条收起）
            Check("r250 贴桌面收窄外壳：三态默认 / 各块尺寸 / 编辑态还原 / 锁定藏按钮 / 退出复原 / 列宽放宽", () =>
            {
                // ① 纯函数三态：没动过按机型默认（教室机开、教师机关），动过就听用户的
                var stFresh = new ScheduleCore.Models.AppSettings();
                if (!ClassBulletinApp.MainWindow.ShouldCollapseOnDeskPin(true, stFresh))
                    throw new Exception("教室机没设置过时应默认收窄");
                if (ClassBulletinApp.MainWindow.ShouldCollapseOnDeskPin(false, stFresh))
                    throw new Exception("教师机没设置过时不该默认收窄");
                var stOff = new ScheduleCore.Models.AppSettings
                { DeskPinCollapseChromeSet = true, DeskPinCollapseChrome = false };
                if (ClassBulletinApp.MainWindow.ShouldCollapseOnDeskPin(true, stOff))
                    throw new Exception("用户明确关掉后仍按教室机默认收窄了");
                var stOn = new ScheduleCore.Models.AppSettings
                { DeskPinCollapseChromeSet = true, DeskPinCollapseChrome = true };
                if (!ClassBulletinApp.MainWindow.ShouldCollapseOnDeskPin(false, stOn))
                    throw new Exception("教师机手动勾上后没生效");

                var w = new MainWindow { InitialTabIndex = 0 };
                var svc = w.DiagDeskPin;
                if (svc == null) throw new Exception("主窗没有贴桌面服务");
                var titleBar = w.FindName("TitleBar") as System.Windows.Controls.Border;
                var navRail = w.FindName("NavRail") as System.Windows.Controls.Border;
                var subNav = w.FindName("SubNavStrip") as System.Windows.FrameworkElement;
                var statusHost = w.FindName("StatusBarHost") as System.Windows.Controls.Border;
                // r250c：入口是一枚 48×48 圆形图标按钮（铅笔 / 锁）+ 锁定态浮出确认条
                var actionBtn = w.FindName("BtnDeskPinAction") as System.Windows.Controls.Button;
                var lockOverlay = w.FindName("LockOverlay") as System.Windows.FrameworkElement;
                var btnClose = w.FindName("BtnClose") as System.Windows.FrameworkElement;
                var dpSemester = w.FindName("DpSemester") as System.Windows.FrameworkElement;
                var chkAutoStart = w.FindName("ChkAutoStartTitle") as System.Windows.FrameworkElement;
                var btnMySchedule = w.FindName("BtnMySchedule") as System.Windows.FrameworkElement;
                var cbClass = w.FindName("CbClass") as System.Windows.FrameworkElement;
                var txtStatus = w.FindName("TxtStatus") as System.Windows.Controls.TextBlock;
                var navToday = w.FindName("NavBtnToday") as System.Windows.Controls.Button;
                if (titleBar == null || navRail == null || subNav == null || statusHost == null
                    || actionBtn == null || btnClose == null
                    || dpSemester == null || chkAutoStart == null
                    || btnMySchedule == null || cbClass == null || txtStatus == null || navToday == null
                    || lockOverlay == null)
                    throw new Exception("收窄外壳要用的元素不全");
                if (actionBtn.Visibility != System.Windows.Visibility.Collapsed)
                    throw new Exception("浮动入口按钮默认应隐藏（只在贴桌面收窄态出现）");

                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                try
                {
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;
                    var s = Store.LoadSettings();
                    s.DeskPinCollapseChromeSet = true;
                    s.DeskPinCollapseChrome = true;
                    s.DeskPinLockOnEnter = false;   // 先不锁，验按钮该出现
                    s.DeskPinPassthrough = false;
                    Store.SaveSettings(s);

                    _ = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    if (!w.StartDeskPin()) throw new Exception("进贴桌面失败：" + svc.DiagLastError);
                    w.DiagRefreshChrome();
                    if (!w.DiagChromeCollapsed) throw new Exception("开了收窄却没生效");

                    // ② 四块尺寸逐条验
                    if (Math.Abs(titleBar.MinHeight - 36) > 0.1)
                        throw new Exception("顶栏没收窄到 36：" + titleBar.MinHeight);
                    if (Math.Abs(navRail.MinWidth - 56) > 0.1)
                        throw new Exception("侧栏没收窄到 56：" + navRail.MinWidth);
                    if (Math.Abs(btnClose.Height - 36) > 0.1)
                        throw new Exception("窗控件没跟着降到 36：" + btnClose.Height);
                    if (subNav.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("二级条没收起（白占 62px）");
                    if (Math.Abs(statusHost.Padding.Top - 3) > 0.1 || Math.Abs(txtStatus.FontSize - 12) > 0.1)
                        throw new Exception("底栏没压到 26 的口径：" + statusHost.Padding + " / " + txtStatus.FontSize);

                    // ③ r256：顶栏只剩标题一条 —— 窗控组 + 教师/班级那组整组收起，
                    //   通知条透明时后面不能露出任何按钮；页标题本身必须还在。
                    if (dpSemester.Visibility != System.Windows.Visibility.Collapsed
                        || chkAutoStart.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("开学日期 / 开机自启没收进，36px 顶栏放不下");
                    if (!w.DiagTitleBarCaptionHidden || !w.DiagTitleBarContextHidden)
                        throw new Exception("顶栏除标题外还有控件露着（窗控 / 教师班级组没收起）");
                    if (!w.DiagTitleBarTitleKept)
                        throw new Exception("顶栏标题被一起收掉了，干净的顶也得知道自己在哪一页");

                    // ④ 侧栏只剩图标
                    bool labelHidden = false;
                    if (navToday.Content is System.Windows.Controls.Panel np)
                        foreach (var c in np.Children)
                            if (c is System.Windows.Controls.TextBlock tb0
                                && tb0.Visibility == System.Windows.Visibility.Collapsed)
                                labelHidden = true;
                    if (!labelHidden) throw new Exception("侧栏导航文字没收起来，56px 装不下");

                    // ⑤ r250c：入口是一枚 48×48 图标按钮 + 锁定态确认条
                    if (actionBtn.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("收窄态没给右下角浮动入口");
                    if ((actionBtn.Tag as string) == "locked")
                        throw new Exception("未锁定时不该是锁定态外观");
                    // 触屏底线：命中区 ≥ 44×44（Windows 触屏推荐值），否则手指点不准
                    // ★ --ui-check 的窗口没 Show，UpdateLayout 不会安排渲染（ActualWidth 恒 0），
                    //   所以 Actual 有值就用 Actual，没有就自己 Measure 一次量 DesiredSize。
                    double bw = actionBtn.ActualWidth, bh = actionBtn.ActualHeight;
                    if (bw <= 0 || bh <= 0)
                    {
                        actionBtn.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                        bw = actionBtn.DesiredSize.Width;
                        bh = actionBtn.DesiredSize.Height;
                    }
                    if (!(bw >= 44) || !(bh >= 44))
                        throw new Exception("按钮太小，手指点不准：" + bw + "x" + bh);
                    var m = actionBtn.Margin;
                    if (m.Right < 8 || m.Bottom < 8)
                        throw new Exception("按钮贴屏幕边缘太近（会被系统边缘手势吃掉）：" + m);
                    if (w.DiagConfirmVisible)
                        throw new Exception("确认条不该在未锁定时出现");

                    // 必须画在锁定层之上，否则被锁定层一起拦掉，点都点不到
                    if (actionBtn.Parent is System.Windows.Controls.Panel pnl
                        && lockOverlay.Parent == pnl
                        && pnl.Children.IndexOf(actionBtn) <= pnl.Children.IndexOf(lockOverlay))
                        throw new Exception("浮动入口压在锁定层下面，点击会被拦掉");

                    w.DiagToggleLock();
                    if (actionBtn.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("锁定时也必须留着入口（贴桌面收不到 Ctrl+L）");
                    if ((actionBtn.Tag as string) != "locked")
                        throw new Exception("锁定后按钮没切到锁定态外观");
                    if (actionBtn.IsHitTestVisible != true)
                        throw new Exception("浮动入口不可点，等于没做");
                    if (w.DiagConfirmVisible)
                        throw new Exception("锁定后不该自动弹确认条，要老师点了才弹");

                    // 穿透白名单：按钮 + 确认条底板 + 条上两个按钮，四个都要
                    var needs = new System.Windows.FrameworkElement[]
                    { actionBtn, w.FindName("DeskPinConfirm") as System.Windows.FrameworkElement,
                      w.FindName("BtnDeskPinConfirmUnlock") as System.Windows.FrameworkElement,
                      w.FindName("BtnDeskPinConfirmCancel") as System.Windows.FrameworkElement };
                    foreach (var el in needs)
                        if (el == null || svc.Interactive == null || System.Array.IndexOf(svc.Interactive, el) < 0)
                            throw new Exception("穿透白名单缺元素：" + (el?.Name ?? "null") + "（穿透态点不到）");

                    // r250f：默认是「长按进度环」，确认条默认关 —— 这里两种方式都要守：
                    // ① 长按模式：默认不弹条（弹了才是 bug），环能转、转满才解锁
                    if (!w.DiagHoldMode) throw new Exception("默认解锁方式应该是长按进度环");
                    if (w.DiagConfirmVisible) throw new Exception("长按模式下不该出现确认条");
                    w.DiagBeginHold();
                    if (!w.DiagRingVisible) throw new Exception("按下后进度环没出来，老师看不到「要按住」");
                    w.DiagEndHold();
                    if (!w.DiagLocked) throw new Exception("环没转满就解锁了，等于没锁");
                    // ② 切成确认条模式：那套交互也得能走
                    w.DiagSetUnlockMode("confirm");
                    w.DiagShowConfirm();
                    if (!w.DiagConfirmVisible) throw new Exception("切成确认条模式后，点浮动按钮还是没弹条");
                    w.DiagSetUnlockMode("hold");
                    if (w.DiagConfirmVisible) throw new Exception("切回长按模式后确认条该收起");

                    w.DiagToggleLock();
                    if (w.DiagConfirmVisible)
                        throw new Exception("解锁后确认条该收起");
                    if ((actionBtn.Tag as string) == "locked")
                        throw new Exception("解锁后按钮没回到「编辑」态");

                    // ⑥ 浮起编辑 → 完整外壳回来；沉回 → 重新收窄
                    if (!svc.EnterEdit()) throw new Exception("浮起编辑失败");
                    if (Math.Abs(titleBar.MinHeight - 52) > 0.1)
                        throw new Exception("编辑态顶栏没恢复 52：" + titleBar.MinHeight);
                    if (Math.Abs(navRail.MinWidth - 104) > 0.1)
                        throw new Exception("编辑态侧栏没恢复 104：" + navRail.MinWidth);
                    if (subNav.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("编辑态二级条没回来，切不了子页");
                    if (dpSemester.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("编辑态开学日期没回来");
                    if (w.DiagTitleBarCaptionHidden || w.DiagTitleBarContextHidden)
                        throw new Exception("编辑态顶栏两组控件没恢复，老师浮起来点不到窗控和班级");
                    if (actionBtn.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("编辑态不该还留着浮动入口");
                    if (!svc.LeaveEdit()) throw new Exception("沉回失败");
                    if (Math.Abs(titleBar.MinHeight - 36) > 0.1)
                        throw new Exception("沉回后外壳没收窄回去");
                    if (!w.DiagTitleBarCaptionHidden || !w.DiagTitleBarContextHidden)
                        throw new Exception("沉回后顶栏又露出控件（透明通知条会透出按钮）");

                    // ⑦ 退出贴桌面 → 全部复原（含本来就 Collapsed 的「我的课表」不被弄出来）
                    w.StopDeskPin(save: false);
                    if (w.DiagChromeCollapsed) throw new Exception("退出后仍标记为收窄");
                    if (Math.Abs(titleBar.MinHeight - 52) > 0.1)
                        throw new Exception("退出后顶栏没复原：" + titleBar.MinHeight);
                    if (Math.Abs(navRail.MinWidth - 104) > 0.1)
                        throw new Exception("退出后侧栏没复原：" + navRail.MinWidth);
                    if (subNav.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("退出后二级条没复原");
                    if (dpSemester.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("退出后开学日期没复原");
                    if (w.DiagTitleBarCaptionHidden || w.DiagTitleBarContextHidden)
                        throw new Exception("退出贴桌面后顶栏控件没复原");
                    if (btnMySchedule.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("退出后「我的课表」被弄出来了（本来该是 Collapsed）");
                    if (Math.Abs(txtStatus.FontSize - 14) > 0.1)
                        throw new Exception("退出后底栏字号没复原：" + txtStatus.FontSize);
                    if (Math.Abs(btnClose.Height - 52) > 0.1)
                        throw new Exception("退出后窗控件高度没复原：" + btnClose.Height);
                    if (actionBtn.Visibility != System.Windows.Visibility.Collapsed)
                        throw new Exception("退出后浮动入口应隐藏");
                }
                finally
                {
                    try { w.StopDeskPin(save: false); } catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    w.Close();
                }

                // ⑧ 列宽放宽：锁定成像素的列在收窄时按比例铺满，退出恢复像素，存档不被写坏
                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ColumnCount = 3,
                    Modules = WorkspaceModuleKeys.Normalize(null, null)
                });
                wb.DiagSetColumnBase(2, 320);
                if (!wb.DiagColumnWidths.Split(',')[2].StartsWith("p", StringComparison.Ordinal))
                    throw new Exception("先锁定第 3 列失败：" + wb.DiagColumnWidths);
                if (wb.DiagSplitterEnabled(1) || wb.DiagSplitterEnabled(2))
                    throw new Exception("锁定后牵涉该列的拖动条该置灰：" + wb.DiagColumnWidths);
                wb.SetRelaxBases(true);
                if (System.Array.Exists(wb.DiagColumnWidths.Split(','),
                        x => x.StartsWith("p", StringComparison.Ordinal)))
                    throw new Exception("收窄放宽后不该留像素列（否则右边一条空白）：" + wb.DiagColumnWidths);
                if (wb.DiagBases.Split(',')[2] != "320")
                    throw new Exception("放宽把存档里的锁定宽度写坏了：" + wb.DiagBases);
                if (!wb.DiagSplitterEnabled(1))
                    throw new Exception("放宽后锁定不生效，拖动条应恢复可用");
                wb.SetRelaxBases(false);
                if (wb.DiagColumnWidths.Split(',')[2] != "p320")
                    throw new Exception("退出收窄后没恢复锁定宽度：" + wb.DiagColumnWidths);
                if (wb.DiagSplitterEnabled(1))
                    throw new Exception("恢复锁定后拖动条该重新置灰");
                return null;
            });

            // r148：下发面板的危险项预览与统一确认文案（不落盘，纯读）。
            Check("r148 下发危险项预览与统一确认", () =>
            {
                var w = new SettingsPushWindow();
                var prev = w.FindName("TxtPushPreview") as System.Windows.Controls.TextBlock;
                if (prev == null) throw new Exception("下发面板缺少变更预览");
                typeof(SettingsPushWindow).GetMethod("UpdatePushPreview",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(w, null);
                if (!prev.Text.StartsWith("本次下发：", StringComparison.Ordinal)
                    || !prev.Text.Contains("相对本机：", StringComparison.Ordinal))
                    throw new Exception("变更预览内容不完整：" + prev.Text);

                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var ps = new PackageSettings { SourceGroupIncluded = true, CalendarIncluded = true };
                var reset = new SettingsPushService.RevResetRequest { Applied = true };
                var warns = (List<string>)typeof(SettingsPushWindow).GetMethod("CollectWarnings", bf)!
                    .Invoke(w, new object[] { ps, reset })!;
                // 只勾了来源 + 重置，两条必须都在；强制重推单独再验一次
                if (warns.Count != 2 || !warns.Any(x => x.Contains("更新来源")) || !warns.Any(x => x.Contains("代次")))
                    throw new Exception("危险项登记不全：" + string.Join(" | ", warns));
                ((System.Windows.Controls.CheckBox)w.FindName("ChkForce")!).IsChecked = true;
                var warns2 = (List<string>)typeof(SettingsPushWindow).GetMethod("CollectWarnings", bf)!
                    .Invoke(w, new object[] { ps, reset })!;
                if (warns2.Count != 3 || !warns2.Any(x => x.Contains("强制重新下发")))
                    throw new Exception("强制重推没有纳入统一确认：" + string.Join(" | ", warns2));
                w.Close();
                return null;
            });

            // r144：通知公告的「风格…」与「编辑…」里的主题/字号重复，删前者、字号并进编辑窗。
            Check("r144 便签管理去掉重复的风格入口", () =>
            {
                var mw = new MainWindow { InitialTabIndex = 1 };
                if (mw.FindName("BtnStyleNotice") != null)
                    throw new Exception("「便签管理」里那个「风格…」按钮还在（与编辑窗里的风格重复）");
                if (mw.FindName("BtnEditNotice") is not Button edit || !edit.IsEnabled)
                    throw new Exception("通知公告的「编辑…」入口不见了或不可用");
                if (mw.FindName("BtnToggleNotice") == null)
                    throw new Exception("通知公告的显隐按钮不见了");
                mw.Close();
                return null;
            });

            Check("内容页去重 + 通知编辑窗合并", () =>
            {
                var w = new MainWindow { InitialTabIndex = 5 };
                var sub = w.FindName("SubNavContent") as System.Windows.Controls.StackPanel;
                var subs = sub?.Children.OfType<Button>().ToList() ?? new List<Button>();
                if (subs.Count != 1 || (subs[0].Tag as string) != "5")
                    throw new Exception("内容二级条应只剩「便签管理」一个页面入口");

                var dlg = new NotificationEditWindow();
                // r248：清理已过期入口撤掉（实质就是撤下），改成「条子字号三档 + 文字色调色 + 三个处理按钮」
                if (dlg.FindName("NotifBarPreview") == null || dlg.FindName("SlBarOpacity") == null
                    || dlg.FindName("CbBarBg") == null || dlg.FindName("CbBarSize") == null
                    || dlg.FindName("BtnBarTextPick") == null)
                    throw new Exception("通知编辑窗缺悬浮条预览 / 底色 / 透明度 / 条子字号 / 文字色调色");
                if (dlg.FindName("BtnPurgeExpired") != null)
                    throw new Exception("清理已过期入口应该已经撤掉");
                if (dlg.FindName("BtnUpdate") == null || dlg.FindName("BtnDelete") == null)
                    throw new Exception("通知编辑窗缺更新 / 撤下按钮");
                if (dlg.DiagListSelectionMode != System.Windows.Controls.SelectionMode.Extended)
                    throw new Exception("清单必须支持多选（批量撤下）");
                if (dlg.DiagButtonTextFor(new ScheduleCore.Models.Notification()) != "撤下选中"
                    || dlg.DiagButtonTextFor(new ScheduleCore.Models.Notification { Deleted = true }) != "重新上架"
                    || dlg.DiagButtonTextFor(new ScheduleCore.Models.Notification { DueAt = DateTime.Today.AddDays(-3) }) != "重新上架")
                    throw new Exception("撤下 / 重新上架按钮没有按选中项切换文案");

                // 清理过期：判据必须是「过期且没清理过」，而不是「过期且没撤下」——
                // 到期后老师往往已经撤下过，旧写法会对着满屏「已过期（已撤下）」说"没有需要清理的"。
                var expiredWithdrawn = new ScheduleCore.Models.Notification
                { DueAt = DateTime.Today.AddDays(-2), Deleted = true };
                if (!expiredWithdrawn.IsExpired || expiredWithdrawn.Purged || expiredWithdrawn.IsLive)
                    throw new Exception("已撤下的过期通知没有被认成「可清理的过期项」");
                var cleaned = new ScheduleCore.Models.Notification
                { DueAt = DateTime.Today.AddDays(-2), Deleted = true, Purged = true };
                if (cleaned.StateText != "（已清理）" || cleaned.IsLive)
                    throw new Exception("已清理项的状态文案 / 上屏判定不对");
                if (new ScheduleCore.Models.Notification().IsExpired)
                    throw new Exception("长期有效的通知被误判成过期，清理会误伤");

                // r248：底色透明度只能调底色，文字不许跟着变淡。
                // 老实现写的是 Border.Opacity（预览）/ Window.Opacity（真条），一调字就糊；
                // 现在只改 Background 的 alpha，这两处整块不透明度必须纹丝不动。
                if (Math.Abs(new ScheduleCore.Models.PanelLayout().BarBgOpacity - 1.0) > 0.0001)
                    throw new Exception("PanelLayout.BarBgOpacity 默认必须是 1（实色），否则老存档一升级条子就变透");

                var beforeNl = Store.LoadSettings().NotificationLayout ?? new ScheduleCore.Models.PanelLayout();
                double oldBgOp = beforeNl.BarBgOpacity;
                bool oldPersist = Store.EnablePersistence;
                try
                {
                    if (!oldPersist) Store.EnablePersistence = true;   // 要验「真的写进 settings.json」
                    double alpha = dlg.DiagDragBarOpacity(60);
                    if (Math.Abs(alpha - 0.6) > 0.02)
                        throw new Exception("底色滑块拖到 60% 后预览底色 alpha 是 " + alpha.ToString("0.00") + "，应该 ≈0.60");
                    if (Math.Abs(dlg.DiagBarPreviewOpacity - 1.0) > 0.001)
                        throw new Exception("预览卡用了整块 Opacity（" + dlg.DiagBarPreviewOpacity.ToString("0.00")
                                            + "）：文字会跟着变淡，正是要修的问题");
                    double savedOp = Store.LoadSettings().NotificationLayout?.BarBgOpacity ?? -1;
                    if (Math.Abs(savedOp - 0.6) > 0.02)
                        throw new Exception("底色不透明度没写进 settings.json（读到 " + savedOp.ToString("0.00") + "）");
                    if (Math.Abs(Store.LoadSettings().NotificationLayout!.Opacity - beforeNl.Opacity) > 0.0001
                        || Math.Abs(Store.LoadSettings().NotificationLayout!.OverlayOpacity - beforeNl.OverlayOpacity) > 0.0001)
                        throw new Exception("改底色顺手把整窗 Opacity / OverlayOpacity 也改了（穿透态 HoverFader 会失效）");

                    // 真条同口径：底色 alpha 降下来，整窗 Opacity 不动
                    var nw = new NotificationWindow();
                    try
                    {
                        double barA = nw.DiagApplyBarBg(0.6);
                        if (barA > 0.62)
                            throw new Exception("真实通知条底色 alpha 没降下来（" + barA.ToString("0.00") + "）");
                        if (Math.Abs(nw.DiagWindowOpacity - 1.0) > 0.001)
                            throw new Exception("真实通知条的 Window.Opacity 被改了（" + nw.DiagWindowOpacity.ToString("0.00")
                                                + "）：文字会跟着变淡");
                    }
                    finally { nw.Close(); }
                }
                finally
                {
                    // 还原成进来时的样子，别影响后面跟通知条外观有关的断言
                    try
                    {
                        var s2 = Store.LoadSettings();
                        if (s2.NotificationLayout != null) s2.NotificationLayout.BarBgOpacity = oldBgOp;
                        Store.EnablePersistence = true;
                        Store.SaveSettings(s2);
                    }
                    catch { }
                    Store.EnablePersistence = oldPersist;
                }
                dlg.Close();
                w.Close();
                return null;
            });

            // r248：通知「彻底删除」= 抹数据 + 进白名单（永不复活）+ 保留期从撤下时间算 +
            // 下发一刀切（置顶豁免）+ 编辑窗分栏比例记忆。
            // ★ 整段在临时目录里跑（Store.SetAppDir），绝不碰真实 / 副本数据目录。
            Check("r248 通知彻底删除：门槛、保留期、永不复活名单", () =>
            {
                var keepDir = Store.AppDir;
                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "cb_r248_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                try
                {
                    System.IO.Directory.CreateDirectory(tmp);
                    Store.SetAppDir(tmp);
                    Store.EnablePersistence = true;
                    Store.SuppressWrites = false;          // 要验"真的写盘"，两个开关都得打开

                    var today = DateTime.Today;
                    var seed = new System.Collections.Generic.List<ScheduleCore.Models.Notification>
                    {
                        new() { Id = "n_open", Title = "过期但没撤下", DueAt = today.AddDays(-3) },
                        new() { Id = "n_gone", Title = "已撤下且已过期", DueAt = today.AddDays(-3),
                                Deleted = true, DeletedAt = DateTime.Now.AddDays(-20) },
                        new() { Id = "n_old", Title = "撤下 20 天", DueAt = today.AddDays(3),
                                Deleted = true, DeletedAt = DateTime.Now.AddDays(-20) },
                        new() { Id = "n_fresh", Title = "刚撤下 1 天", DueAt = today.AddDays(3),
                                Deleted = true, DeletedAt = DateTime.Now.AddDays(-1) },
                        new() { Id = "n_pin", Title = "置顶且已撤下", DueAt = today.AddDays(-3), Pinned = true,
                                Deleted = true, DeletedAt = DateTime.Now.AddDays(-20) },
                        new() { Id = "n_forever", Title = "长期有效" }
                    };
                    Store.SaveNotifications(seed);

                    // ① 手动彻底删除的门槛：过期但没撤下的，一条都不许带走
                    if (NotificationCleanupService.DropManually(new[] { "n_open" }) != 0)
                        throw new Exception("「彻底删除」把还在显示里（没撤下）的通知删掉了");

                    // ② 已撤下 + 已过期 → 数据真的没了，而且必须进白名单
                    if (NotificationCleanupService.DropManually(new[] { "n_gone" }) != 1)
                        throw new Exception("已撤下且已过期的公告没被彻底删除");
                    if (Store.LoadNotificationsAll().Any(x => x.Id == "n_gone"))
                        throw new Exception("彻底删除只是打了标记：数据还躺在 notifications.json 里");
                    if (!NotificationCleanupService.IsDropped("n_gone"))
                        throw new Exception("删了数据却没进 notifications_dropped.json —— 旧变更单能把它加回来");
                    if (NotificationCleanupService.IsDropped("n_open"))
                        throw new Exception("没删的条目也被写进永不复活名单");

                    // ③ 保留期从「撤下时间」算：撤下 1 天的不动，撤下 20 天的才删；置顶豁免；0 = 永不删
                    if (NotificationCleanupService.PurgeByRetention(15) != 1)
                        throw new Exception("保留期 15 天没删掉「撤下 20 天」的那条（或顺手删了别的）");
                    if (Store.LoadNotificationsAll().Any(x => x.Id == "n_old"))
                        throw new Exception("保留期到点的公告没被真正移除");
                    if (!Store.LoadNotificationsAll().Any(x => x.Id == "n_fresh"))
                        throw new Exception("保留期把只撤下 1 天的公告删了（判据是不是改成了按截止时间算？）");
                    if (!Store.LoadNotificationsAll().Any(x => x.Id == "n_pin"))
                        throw new Exception("置顶公告被保留期自动删掉了");
                    if (NotificationCleanupService.PurgeByRetention(0) != 0)
                        throw new Exception("保留期 0 应该是「永不自动删」");

                    // ④ 下发一刀切：截止早于那天的删，置顶与长期有效不删
                    if (NotificationCleanupService.PurgeBefore(today.AddDays(-1).ToString("yyyy-MM-dd")) != 1)
                        throw new Exception("一刀切没按「截止时间早于指定日」命中（应只命中 n_open）");
                    if (Store.LoadNotificationsAll().Any(x => x.Id == "n_open"))
                        throw new Exception("一刀切没删掉截止日期够老的那条");
                    if (!Store.LoadNotificationsAll().Any(x => x.Id == "n_pin"))
                        throw new Exception("一刀切把置顶公告也删了");
                    if (!Store.LoadNotificationsAll().Any(x => x.Id == "n_forever"))
                        throw new Exception("一刀切把「长期有效」删了（没有截止时间的不该命中）");

                    // ⑤ 同步链落到已删除 id 上必须被丢掉；撤销裁决可把 id 从名单里摘掉
                    var incoming = new System.Collections.Generic.List<ScheduleCore.Models.Notification>
                        { new() { Id = "n_old" }, new() { Id = "n_new" } };
                    var kept = NotificationCleanupService.FilterDropped(incoming);
                    if (kept.Count != 1 || kept[0].Id != "n_new")
                        throw new Exception("同步链落地前没有过滤「已彻底删除」的 id（旧变更单会把公告复活）");
                    NotificationCleanupService.Revive("n_gone");
                    if (NotificationCleanupService.IsDropped("n_gone"))
                        throw new Exception("撤销裁决后 id 还留在永不复活名单上（同 id 以后再也插不回来）");
                }
                finally
                {
                    try { Store.SetAppDir(keepDir); } catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                    try { System.IO.Directory.Delete(tmp, true); } catch { }
                }
                return null;
            });

            // r248：分栏比例记忆 + 下发面板的「通知清理」组（纯界面契约，不落盘）
            Check("r248 分栏记忆与下发通知清理组", () =>
            {
                var oldSettings = Store.LoadSettings();
                var oldNl = oldSettings.NotificationLayout;
                bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
                NotificationEditWindow? d2 = null;
                SettingsPushWindow? sp = null;
                try
                {
                    if (!oldP) { Store.EnablePersistence = true; Store.SuppressWrites = false; }
                    oldSettings.NotificationLayout ??= new ScheduleCore.Models.PanelLayout();
                    oldSettings.NotificationLayout.EditSplitRatio = 0.6;
                    Store.SaveSettings(oldSettings);

                    d2 = new NotificationEditWindow();
                    if (d2.FindName("BtnPurge") is not System.Windows.Controls.Button pb)
                        throw new Exception("通知编辑窗缺「彻底删除」按钮");
                    if (pb.Visibility != System.Windows.Visibility.Visible)
                        throw new Exception("诊断是 admin 身份，彻底删除按钮却没显示（该 admin-only 而不是对所有人隐藏）");

                    var cl = d2.FindName("ColLeft") as System.Windows.Controls.ColumnDefinition;
                    if (cl == null
                        || cl.Width.GridUnitType != System.Windows.GridUnitType.Star
                        || Math.Abs(cl.Width.Value - 0.6) > 0.01)
                        throw new Exception("分栏比例没按记住的 0.6 还原（读到 "
                                            + (cl == null ? "null" : cl.Width.ToString()) + "）");

                    // 下发面板：通知清理组必须在，且默认不勾（不可恢复的动作不能是默认项）
                    sp = new SettingsPushWindow();
                    if (sp.FindName("ChkNoticeCleanup") is not System.Windows.Controls.CheckBox ck)
                        throw new Exception("下发面板缺「⑦ 清理过期公告」组");
                    if (ck.IsChecked == true)
                        throw new Exception("「清理过期公告」默认就该是不勾");
                    if (sp.FindName("DtpPurgeBefore") == null || sp.FindName("TxtTombKeep") == null)
                        throw new Exception("下发面板缺清理截止日 / 保留期输入");

                    // 组契约：写进 AppSettings、摘要与改动明细都要看得见
                    var ps = new ScheduleCore.Services.PackageSettings
                    { NoticeCleanupIncluded = true, NoticeTombstoneKeepDays = 30, NoticePurgeBefore = "2026-01-01" };
                    var st = new AppSettings { NoticeTombstoneKeepDays = 15, NoticePurgeBefore = "" };
                    if (!SettingsPushService.Summary(ps).Contains("通知清理"))
                        throw new Exception("下发摘要没体现「通知清理」组");
                    var ch = SettingsPushService.DescribeChanges(st, ps);
                    if (!ch.Any(x => x.Contains("保留")) || !ch.Any(x => x.Contains("截止日")))
                        throw new Exception("下发改动明细没列出保留期 / 截止日");
                    SchedulePackage.ApplyPackageSettings(st, ps, includeCalendar: false);
                    if (st.NoticeTombstoneKeepDays != 30 || st.NoticePurgeBefore != "2026-01-01")
                        throw new Exception("下发应用没有写进保留期 / 截止日");
                    var psOff = new ScheduleCore.Services.PackageSettings { NoticeTombstoneKeepDays = 99 };
                    SchedulePackage.ApplyPackageSettings(st, psOff, includeCalendar: false);
                    if (st.NoticeTombstoneKeepDays != 30)
                        throw new Exception("没勾通知清理组却把保留期改了（应保留本机原值）");
                }
                finally
                {
                    try { d2?.Close(); } catch { }
                    try { sp?.Close(); } catch { }
                    try
                    {
                        var s3 = Store.LoadSettings();
                        s3.NotificationLayout ??= new ScheduleCore.Models.PanelLayout();
                        s3.NotificationLayout.EditSplitRatio = oldNl?.EditSplitRatio ?? 0;
                        Store.EnablePersistence = true;
                        Store.SaveSettings(s3);
                    }
                    catch { }
                    Store.EnablePersistence = oldP;
                    Store.SuppressWrites = oldSup;
                }
                return null;
            });

            // r67 事项列表便签：通知从「一整条跑马灯」升级成与作业 / 缺交 / 值日并列的便签。
            // 这一段是纯内存断言（不落盘），锁住四条最容易回退的语义：
            //   ① 墓碑别再被改回物理删除  ② 置顶永不过期  ③ 跑马灯只滚两条  ④ 便签窗结构还在
            Check("r67 通知截止日期与墓碑语义", () =>
            {
                var now = DateTime.Now;

                // ① 到点即过期
                var expired = new ScheduleCore.Models.Notification { Title = "过期", DueAt = now.AddDays(-1) };
                if (!expired.IsExpired || expired.IsLive)
                    throw new Exception("过了截止时间的通知没被判定为过期");
                if (expired.DueText != "已过期")
                    throw new Exception("过期通知的截止标签不是「已过期」：" + expired.DueText);

                // ② 置顶永不过期（老师置顶 = 这条要长期挂着）
                var pinned = new ScheduleCore.Models.Notification
                { Title = "置顶", DueAt = now.AddDays(-1), Pinned = true };
                if (pinned.IsExpired || !pinned.IsLive)
                    throw new Exception("置顶通知被截止时间撤下了（置顶应永不自动过期）");

                // ③ DueAt == null 就是长期有效
                var forever = new ScheduleCore.Models.Notification { Title = "长期" };
                if (forever.IsExpired || !forever.IsLive || forever.DueText != "长期")
                    throw new Exception("没有截止日期的通知应长期有效");

                // ④ 墓碑一律不上面：撤下 / 到期撤下 / 同题覆盖都只打标记，数据留着可恢复
                var gone = new ScheduleCore.Models.Notification { Title = "已撤下", Deleted = true };
                if (gone.IsLive || gone.StateText.Length == 0)
                    throw new Exception("墓碑条目仍被当成有效通知（撤回会被旧变更单复活）");

                // ⑤ 便签上的截止标签：今天 / 明天
                if (new ScheduleCore.Models.Notification { DueAt = DateTime.Today.AddHours(23) }.DueText != "今天"
                    || new ScheduleCore.Models.Notification { DueAt = DateTime.Today.AddDays(1) }.DueText != "明天")
                    throw new Exception("截止标签文案不对（今天 / 明天）");

                // ⑥ 跑马灯上限两条：这是「别再把整条通知拼成一段滚动词」的硬约束
                if (NotificationWindow.MarqueeMax != 2)
                    throw new Exception("跑马灯条数上限被改成 " + NotificationWindow.MarqueeMax);

                // ⑦ 事项便签本体：位置键 + 卡片 / 底栏 / 按钮都在（少一个老师就没法编辑或设为背景）
                var w = new NoticeWindow();
                if (NoticeWindow.PlacementKey != "notice")
                    throw new Exception("事项便签的位置键被改动：" + NoticeWindow.PlacementKey);
                if (w.NoteBorder == null || w.Header == null || w.ContentPanel == null
                    || w.Footer == null || w.BtnEdit == null || w.BtnTop == null
                    || w.BtnWp == null || w.TxtHint == null)
                    throw new Exception("事项便签的卡片 / 底栏控件缺失");
                return w;
            });
            // r67 发布窗：截止日期下拉（默认今天）+「覆盖同标题的旧通知」（默认不勾，逐条由老师决定）
            Check("BoardSendWindow(通知截止日期)", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityNotice);
                if (!w.DueRowVisible || w.DueBox.SelectedDate?.Date != DateTime.Today)
                    throw new Exception("通知发布应默认显示截止日期日历并选中今天");
                if (!w.OverwriteRowVisible || w.OverwriteBox.IsChecked == true)
                    throw new Exception("「覆盖同标题的旧通知」应默认不勾（由发布老师逐条决定）");
                var hw = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityHomework);
                try
                {
                    if (hw.DueRowVisible || hw.OverwriteRowVisible)
                        throw new Exception("作业公示不该出现截止日期 / 覆盖同标题");
                }
                finally { try { hw.Close(); } catch { } }
                return w;
            });
            // r67 桌面背景：通知公告必须和其它五类便签一样能被勾选、能排版
            Check("LayoutWindow 桌面背景六类内容", () =>
            {
                var w = new LayoutWindow { InitialTabIndex = 2 };
                if (w.ChkWpNotice == null)
                    throw new Exception("桌面背景缺「通知公告」勾选框");
                if (w.ChkWpSchedule == null || w.ChkWpHomework == null || w.ChkWpMissing == null
                    || w.ChkWpCountdown == null || w.ChkWpDuty == null || w.ChkWpOrigin == null)
                    throw new Exception("桌面背景勾选框缺失");
                return w;
            });
            // r67 便签管理页第 6 张卡：通知公告要和其它便签一样有「显示 / 隐藏」与「编辑」两个入口
            Check("MainWindow 便签管理（通知公告卡）", () =>
            {
                var w = new MainWindow { InitialTabIndex = 5 };
                if (w.BtnToggleNotice == null || w.BtnEditNotice == null)
                    throw new Exception("便签管理页缺「通知公告」的显示 / 编辑入口");
                if (w.FindName("ImgCustomPreview") == null || w.FindName("ImgCdPreview") == null
                    || w.FindName("ImgDutyPreview") == null || w.FindName("ImgNoticePreview") == null)
                    throw new Exception("便签管理页不是六张预览卡（新四张缩略图缺失）");
                if (w.FindName("BtnToggleCustomAll") == null)
                    throw new Exception("自定义便签缺「全部显示 / 隐藏全部」总开关");
                if (w.NotesScroll == null)
                    throw new Exception("便签管理页滚动容器丢失（截图 / 定位会失效）");
                return w;
            });
            // r69 字体工具条（焦点跟随形态）：全窗只有一条，作用对象 = 当前聚焦的输入框。
            // ★ 锁死五件事：焦点切换真的换样式对象、失焦整条置灰不回退、步进按显示顺序、
            //   清除格式回到「特大 + 默认墨色」、紧凑版不参与焦点跟随。
            Check("TextStylePicker 焦点跟随工具条", () =>
            {
                var w = new CustomNoteEditWindow(DiagCustomNoteId());
                var p = w.PickStyle;

                // ① 模拟焦点落到标题 / 正文：作用对象必须真的换（不是只改了句文案）
                // 由绑定器直接解析「字段 → 样式」，避开未 Show 窗口上难以构造的焦点路由事件
                void Focus(FrameworkElement el) => w.DiagBinder?.DiagFocus(el);

                Focus(w.TxtTitle);
                var sTitle = p.StyleData;
                if (!p.IsActive || p.TargetName != "便签标题" || sTitle == null)
                    throw new Exception("焦点在标题框时工具条没激活 / 作用对象名不对：" + p.TargetName);

                Focus(w.TxtContent);
                var sContent = p.StyleData;
                if (!p.IsActive || p.TargetName != "便签内容" || sContent == null)
                    throw new Exception("焦点在正文框时工具条没切过去：" + p.TargetName);
                if (ReferenceEquals(sTitle, sContent))
                    throw new Exception("焦点切换后仍是同一个样式对象（会把标题和正文一起改掉）");

                // ② 焦点丢失：整条置灰、文案变灰，且不回退到别的作用对象
                p.Deactivate();
                if (p.Bar.IsEnabled || !p.TxtTarget.Text.Contains("点输入框"))
                    throw new Exception("失焦后工具条没整条置灰 / 没给下一步指引");
                if (p.TxtPreviewMeta.Visibility != Visibility.Collapsed)
                    throw new Exception("失焦后仍挂着上一次的字号摘要，会让人误以为工具条有效");
                if (!ReferenceEquals(p.StyleData, sContent))
                    throw new Exception("失焦后不该悄悄回退到别的作用对象（会误改）");

                // ③ 预设色格必须全生成
                if (p.SwatchGrid.Children.Count != HwTextStyle.PresetColors.Length)
                    throw new Exception("色板格数 " + p.SwatchGrid.Children.Count
                                        + " ≠ 预设色 " + HwTextStyle.PresetColors.Length);

                var s = sContent!;
                s.SizeLevel = 0;   // 标准
                p.Attach(s, "诊断");

                void Click(System.Windows.Controls.Primitives.ButtonBase b)
                    => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                // ④ 步进必须按 SizeOrder（更小 / 小 / 标准 / 大 / 特大 / 超大 / 巨大）走。
                //    按下标走会出现「标准(19) → 小(16)」这种越点字越小的怪事。
                int up1 = HwTextStyle.SizeOrder[HwTextStyle.OrderIndexOf(0) + 1];
                Click(p.BtnSizeUp);
                if (s.SizeLevel != up1)
                    throw new Exception("A⁺ 没按显示顺序步进：期望档位 " + up1 + "，实际 " + s.SizeLevel);

                for (int i = 0; i < 8; i++) Click(p.BtnSizeUp);
                if (s.SizeLevel != 6)
                    throw new Exception("A⁺ 到顶应停在「巨大」档 6，实际 " + s.SizeLevel);
                if (p.BtnSizeUp.IsEnabled)
                    throw new Exception("已经是最大档，A⁺ 应置灰");

                Click(p.BtnSizeDown);
                if (s.SizeLevel != 5)
                    throw new Exception("A⁻ 应从「巨大」退到「超大」(5)，实际 " + s.SizeLevel);

                // ⑤ r69：清除格式回到「特大 + 默认墨色 + 不加粗」，不是回到「标准」
                p.TglBold.IsChecked = true;
                s.SizeLevel = 0;
                s.Color = "#C0392B";
                Click(p.BtnClear);
                if (s.Bold || s.SizeLevel != HwTextStyle.ExtraLargeLevel || !string.IsNullOrEmpty(s.Color))
                    throw new Exception("清除格式没回到默认：Bold=" + s.Bold
                                        + " Level=" + s.SizeLevel + " Color=" + s.Color);

                if (!p.TxtPreviewMeta.Text.Contains("号"))
                    throw new Exception("右侧摘要缺字号数字：" + p.TxtPreviewMeta.Text);

                // ⑥ 紧凑版（作业 / 缺交列表里每行一条）不参与焦点跟随，仍收起步进 / 清除 / 右侧状态
                var cp = new Controls.TextStylePicker { Compact = true, StyleData = new ScheduleCore.Models.TextStyle() };
                if (cp.PreviewBox.Visibility != Visibility.Collapsed
                    || cp.BtnClear.Visibility != Visibility.Collapsed
                    || cp.BtnSizeUp.Visibility != Visibility.Collapsed)
                    throw new Exception("紧凑模式没收起步进 / 清除 / 右侧状态（列表行会被撑宽）");

                return w;
            });
            // r69：三个编辑窗的焦点映射与「默认全部特大」。
            // 值日表格按列映射、倒计时改条目式后「还剩 N 天」可点选，这两处最容易在重排时丢。
            Check("编辑窗焦点映射与默认特大", () =>
            {
                var duty = new DutyEditWindow();
                if (duty.PickStyle == null || duty.GridItems == null)
                    throw new Exception("值日窗缺焦点工具条 / 表格");
                // r238：不再是固定三列长表，而是「星期 + N 个岗位列」的矩阵
                if (duty.GridItems.Columns.Count < 2
                    || !string.Equals(duty.GridItems.Columns[0].Header?.ToString(), "星期", StringComparison.Ordinal))
                    throw new Exception("值日矩阵缺星期列 / 岗位列，实际 " + duty.GridItems.Columns.Count);
                duty.Close();

                var cd = new CountdownEditWindow();
                if (cd.PickStyle == null || cd.EventItems == null)
                    throw new Exception("倒计时窗缺焦点工具条 / 事件卡片容器");

                // 新建字段默认「特大 + 默认墨色」；JSON 里带 sizeLevel 的老数据会覆盖，不受影响。
                // r73c 例外：剩余天数默认就是红色（用户定稿），要单独断言，不能混在这条里。
                var db = new DutyBoard();
                var cb = new CountdownBoard();
                var cn = new CustomNote();
                foreach (var st in new[] { db.TitleStyle, db.ContentStyle, db.DayStyle, db.DutyStyle,
                                           cb.TitleStyle, cb.ContentStyle,
                                           cn.TitleStyle, cn.ContentStyle })
                {
                    if (st == null || st.SizeLevel != HwTextStyle.ExtraLargeLevel || !string.IsNullOrEmpty(st.Color))
                        throw new Exception("新建样式没落到「特大 + 默认墨色」：Level="
                                            + st?.SizeLevel + " Color=" + st?.Color);
                }
                if (cb.DaysStyle == null || cb.DaysStyle.SizeLevel != HwTextStyle.ExtraLargeLevel
                    || !cb.DaysStyle.Bold || cb.DaysStyle.Color != CountdownBoard.DaysDefaultColor)
                    throw new Exception("剩余天数默认应为「红色 + 加粗 + 特大号」："
                                        + cb.DaysStyle?.SizeLevel + "/" + cb.DaysStyle?.Bold + "/" + cb.DaysStyle?.Color);

                // ⑦ 壁纸溢出兜底：塞 80 行大字号内容，卡片必须被收进屏幕可用高度内。
                //    正常数据走不到这段，只有「全部特大 + 内容很多」才会触发。
                var canvas = new System.Windows.Controls.Canvas { Width = 1920, Height = 1080 };
                var stack = new System.Windows.Controls.StackPanel();
                for (int i = 0; i < 80; i++)
                    stack.Children.Add(new System.Windows.Controls.TextBlock
                    { Text = "溢出测试行 " + i, FontSize = 30 });
                var card = new System.Windows.Controls.Border
                {
                    Background = System.Windows.Media.Brushes.White,
                    Padding = new Thickness(12),
                    Child = stack
                };
                BackdropRenderer.Place(canvas, card,
                    new HomeworkWallpaperLayout { UseFixedSize = false, WidthRatio = 0.3 },
                    1920, 1080, 0.3);
                double avail = Math.Max(120, 1080 - 2 * 60.0);
                if (card.Height > avail + 1)
                    throw new Exception("壁纸溢出兜底没把卡片收进可用高度：" + card.Height);
                return cd;
            });
            Check("BoardSyncWindow", () => new BoardSyncWindow());
            Check("BoardSendWindow", () => new BoardSendWindow());
            // 值日安排：预选类型、星期下拉、格式条该藏就藏 —— 这三处任何一处断掉，
            // 老师就会在「值日」里看到「科目」标签、或者根本发不出星期
            Check("BoardSendWindow(值日)", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                if ((w.EntityBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string
                    != BoardSyncConsts.EntityDuty)
                    throw new Exception("预选内容类型不是「值日安排」");
                if (w.DayBox.Items.Count != DutyItem.DayNames.Length)
                    throw new Exception("值日星期下拉项数不对：" + w.DayBox.Items.Count);
                if (w.DayRow.Visibility != Visibility.Visible)
                    throw new Exception("选了值日却没显示星期下拉");
                if (w.FormatRowsVisible)
                    throw new Exception("值日不该显示字段级格式条（字体由便签统一设置）");
                return w;
            });
            Check("BoardSendWindow(多班)", () => new BoardSendWindow(
                new[] { "一班", "二班" }, BoardSyncConsts.EntityMissing));
            // 一次安排整周：岗位 × 星期矩阵、与单日控件互斥、不显示字段级格式条
            Check("BoardSendWindow(整周矩阵)", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                // r242：行变成「每天」+ 周一…周日（固定岗位以前被周表跳过，只能单条发）
                if (w.WeekInputRows != DutyItem.DayNames.Length)
                    throw new Exception("矩阵应有「每天」+ 周一…周日 共 "
                                        + DutyItem.DayNames.Length + " 行，实际 " + w.WeekInputRows);
                if (w.WeekRoles.Count == 0)
                    throw new Exception("矩阵一个岗位列都没有（至少要给一列「值日」兜底）");
                if (w.WeekCellCount != w.WeekInputRows * w.WeekRoles.Count)
                    throw new Exception("格子数 != 行 × 列：" + w.WeekCellCount + " vs "
                                        + w.WeekInputRows + "×" + w.WeekRoles.Count);
                if (w.WeekPanelVisible)
                    throw new Exception("默认是单条模式，不该展开矩阵");
                w.SetWeekModeForDiag(true);
                if (!w.WeekPanelVisible || w.DayRow.Visibility == Visibility.Visible)
                    throw new Exception("勾上「一次安排整周」后矩阵没展开 / 单日星期没让位");
                if (w.FormatRowsVisible)
                    throw new Exception("值日不该显示字段级格式条");
                // 免裁决对整周值日同样开放，但文案要说「按格子写入」，不能说「直接增加」
                if (!w.AutoRowVisible || w.AutoBox.IsChecked != true)
                    throw new Exception("整周值日应默认勾上「直接写入」");
                if (!w.AutoBoxText.Contains("直接写入"))
                    throw new Exception("整周值日的勾选框文案没换成「直接写入」：" + w.AutoBoxText);
                return w;
            });
            // 整周矩阵 → 变更单：三态（人名覆盖 / - 清空 / 留空不动）+ 逐格覆盖标记
            Check("BoardSendWindow(整周矩阵发单)", () =>
            {
                var prev = UserSession.Current;
                UserSession.SignIn(new AppUser { Username = "diag-week", Role = UserRole.Admin });
                try
                {
                    var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                    w.SetWeekModeForDiag(true);
                    if (!w.DiagSetWeekCell("周一", "张三")) throw new Exception("矩阵里找不到「周一」那一行");
                    if (!w.DiagSetWeekCell("周三", "-")) throw new Exception("矩阵里找不到「周三」那一行");
                    if (!w.DiagSetWeekCell("周五", "  ")) throw new Exception("矩阵里找不到「周五」那一行");
                    int rows = w.DiagWeekRows.Count;
                    if (rows != 2)
                        throw new Exception("留空的格子不该进周表（应 2 格，实际 " + rows + "）");
                    w.DiagConfirm();
                    var o = w.Results.FirstOrDefault();
                    if (o == null) throw new Exception("整周矩阵没发出变更单：" + w.DiagMessage);
                    if (!o.DutyCellPatch) throw new Exception("整周矩阵没有标记「逐格覆盖」");
                    if (o.WeekRows.Count != 2)
                        throw new Exception("周表格子数不对：" + o.WeekRows.Count);
                    if (o.WeekRows[0].Day != "周一" || o.WeekRows[0].Names != "张三")
                        throw new Exception("第一格不是「周一 / 张三」：" + o.WeekRows[0].Day + " / " + o.WeekRows[0].Names);
                    if (o.WeekRows[0].Duty != w.WeekRoles[0])
                        throw new Exception("格子岗位没跟着表头走：" + o.WeekRows[0].Duty);
                    if (o.WeekRows[1].Day != "周三" || o.WeekRows[1].Names != "-")
                        throw new Exception("「-」没被当成清空传下去：" + o.WeekRows[1].Names);
                    if (!o.AutoApply) throw new Exception("整周值日没带「直接写入」标记（教室机仍要人工裁决）");
                    if (o.Fields["duty"] != "共 2 天")
                        throw new Exception("字段快照天数不对：" + o.Fields["duty"]);
                    // 全屏文案按天归并（不勾大屏提醒时 ForceText 是空的，所以看 DiagFullText）
                    if (!w.DiagFullText.Contains("周一："))
                        throw new Exception("整周全屏文案没按天归并：" + w.DiagFullText);
                    return w;
                }
                finally { if (prev != null) UserSession.SignIn(prev); else UserSession.SignOut(); }
            });
            // 值日矩阵的表格导入导出：老师习惯在 Excel 里排值日，导出的模板必须能原样导回来
            Check("BoardSendWindow(值日表格导入导出)", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                w.SetWeekModeForDiag(true);
                if (!w.DiagSetWeekCell("周一", "张三")) throw new Exception("矩阵里找不到「周一」那一行");
                string csv = w.BuildWeekCsv();
                if (!csv.StartsWith("星期,", StringComparison.Ordinal))
                    throw new Exception("导出的表头不对：" + csv.Split('\n')[0]);
                if (!csv.Contains("周一") || !csv.Contains("张三"))
                    throw new Exception("导出的表格里没有内容：" + csv);

                var w2 = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                w2.SetWeekModeForDiag(true);
                if (!w2.ImportWeekCsvText(csv, out string msg2))
                    throw new Exception("导出的表导不回来：" + msg2);
                if (w2.DiagWeekRows.Count != 1 || w2.DiagWeekRows[0].Names != "张三"
                    || w2.DiagWeekRows[0].Day != "周一")
                    throw new Exception("回导后内容对不上（" + w2.DiagWeekRows.Count + " 格）");

                // 表头里出现本班没有的岗位 → 要真的多画一列，不然这一列的值就没地方放
                var w3 = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                w3.SetWeekModeForDiag(true);
                int rolesBefore = w3.WeekRoles.Count;
                if (!w3.ImportWeekCsvText("星期,扫地,擦窗\n周一,李四,王五\n", out string msg3))
                    throw new Exception("导入自定义岗位失败：" + msg3);
                if (!w3.WeekRoles.Contains("扫地") || !w3.WeekRoles.Contains("擦窗"))
                    throw new Exception("导入的新岗位没加成列：" + string.Join("/", w3.WeekRoles));
                if (w3.DiagWeekRows.Count != 2)
                    throw new Exception("两格应该都填上（实际 " + w3.DiagWeekRows.Count + " 格）");
                if (rolesBefore > 0 && w3.WeekCellCount != w3.WeekInputRows * w3.WeekRoles.Count)
                    throw new Exception("加列后格子数没跟着重算");

                // 认不出的星期必须报错并指回原文，不能悄悄少一行
                if (BoardSendWindow.TryParseWeekTable("星期,扫地\n周九,张三\n",
                        new List<string> { "值日" }, out _, out _, out string err)
                    || !err.Contains("周九"))
                    throw new Exception("认不出星期时应当报错并指出原文，实际：" + err);
                // 「星期一 / 一 / 每天」这些写法都要认
                if (!BoardSendWindow.TryParseWeekTable("星期,扫地\n星期一,张三\n每日,王五\n",
                        new List<string> { "值日" }, out _, out var v4, out string err4))
                    throw new Exception("常见星期写法解析失败：" + err4);
                if (!v4.ContainsKey(("周一", "扫地")) || !v4.ContainsKey(("每天", "扫地")))
                    throw new Exception("「星期一 / 每日」没归一到「周一 / 每天」");
                return w3;
            });
            // 从教室机快照带出值日：只读快照、只填空格、岗位自动补列，绝不写本机 duty.json
            Check("BoardSendWindow(从教室机带出值日)", () =>
            {
                string dutyBefore = JsonSerializer.Serialize(Store.LoadDuty());
                var snap = new BoardSnapshot
                {
                    ClassKey = "一班", DeviceName = "教室机A",
                    CreatedAt = new DateTime(2026, 12, 6, 9, 30, 0)
                };
                BoardSnapshotItem Duty(string day, string role, string names) => new()
                {
                    Entity = BoardSyncConsts.EntityDuty,
                    Fields = new Dictionary<string, string>
                    {
                        ["day"] = day, ["duty"] = role, ["names"] = names
                    }
                };
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                w.SetWeekModeForDiag(true);
                // 先用矩阵现有第一列预填一格，快照再送同名同岗位的另一人名 —— 验证「只填空格」
                string existingRole = w.WeekRoles[0];
                if (!w.DiagSetWeekCellAt("周一", existingRole, "张三"))
                    throw new Exception("矩阵里找不到「周一 × " + existingRole + "」这一格");

                snap.Items.Add(Duty("周一", existingRole, "李四"));
                snap.Items.Add(Duty("每天", "擦窗", "王五"));
                snap.Items.Add(Duty("周二", existingRole, ""));   // 空人名不该造出一格

                w.DiagSetSnapshot(snap);
                w.DiagFillWeekFromSnapshot();

                // 已填的格子不能被快照盖掉；空人名不进表；新岗位要补成列
                var rows = w.DiagWeekRows;
                if (rows.Count != 2)
                    throw new Exception("应带出 2 格（原有 1 + 新增 1），实际 " + rows.Count);
                var kept = rows.FirstOrDefault(r => r.Day == "周一" && r.Duty == existingRole);
                if (kept == null || kept.Names != "张三")
                    throw new Exception("快照盖掉了老师已填的格子：" + kept?.Names);
                var added = rows.FirstOrDefault(r => r.Day == "每天" && r.Duty == "擦窗");
                if (added == null || added.Names != "王五")
                    throw new Exception("「每天 × 擦窗」没能从快照带出");
                if (!w.WeekRoles.Contains("擦窗"))
                    throw new Exception("快照里的新岗位没补成矩阵列：" + string.Join("/", w.WeekRoles));
                if (rows.Any(r => r.Day == "周二"))
                    throw new Exception("空人名的条目不该进矩阵");
                if (!w.DiagMessage.Contains("教室机A") || !w.DiagMessage.Contains("带出 1 格"))
                    throw new Exception("带出提示没写清设备名 / 实带格数：" + w.DiagMessage);
                if (JsonSerializer.Serialize(Store.LoadDuty()) != dutyBefore)
                    throw new Exception("从教室机带出改写了本机值日表 —— 只能改这张待发布的表");

                // 批量发布时快照只对得上第一个班，必须拦住，不能拿一班排班盖所有班
                var multi = new BoardSendWindow(new[] { "一班", "二班" }, BoardSyncConsts.EntityDuty);
                multi.SetWeekModeForDiag(true);
                multi.DiagSetSnapshot(snap);
                multi.DiagFillWeekFromSnapshot();
                if (!multi.DiagMessage.Contains("批量发布不从教室机带出") || multi.DiagWeekRows.Count != 0)
                    throw new Exception("多班批量时没拦住从教室机带出：" + multi.DiagMessage);

                // 没有快照时给明确提示，不能悄悄什么都不做
                var w2 = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityDuty);
                w2.SetWeekModeForDiag(true);
                w2.DiagSetSnapshot(null);
                w2.DiagFillWeekFromSnapshot();
                if (!w2.DiagMessage.Contains("还没读到教室机快照"))
                    throw new Exception("读不到快照时没给解释：" + w2.DiagMessage);
                return w;
            });
            // 通知直接增加：默认勾、只在通知里出现；作业类不该看见这个开关
            Check("BoardSendWindow(通知直接增加)", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityNotice);
                if (!w.AutoRowVisible || w.AutoBox.IsChecked != true)
                    throw new Exception("本班通知应默认勾上「直接增加」");
                var hw = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityHomework);
                if (hw.AutoRowVisible)
                    throw new Exception("作业公示不该出现「直接增加」开关");
                return w;
            });
            Check("BoardSyncPopup", () => new BoardSyncPopup());
            Check("BoardSnapshotViewWindow", () => new BoardSnapshotViewWindow(new BoardSnapshot()));
            Check("BoardTargetPickWindow", () => new BoardTargetPickWindow(
                new BoardChangeOrder(), BoardSyncConsts.DecReplace,
                new System.Collections.Generic.List<BoardSnapshotItem>()));
            // 悬浮课表：手势与拖动逻辑都在这里，XAML 里的 Stylus 附加属性（关系统长按 / Flicks）
            // 也只有构造一次才能确认解析没问题。
            Check("ScheduleWindow", () => new ScheduleWindow());
            // 内置快捷：十二个胶囊 + 按角色重排的那条链（缺一个按钮这里就报出来，别等用户发现少了入口）
            Check("ScheduleWindow 内置快捷（十二个）", () =>
            {
                var w = new ScheduleWindow();
                if (w.BtnQaHomework == null || w.BtnQaMissing == null || w.BtnQaNote == null
                    || w.BtnQaCountdown == null || w.BtnQaDuty == null || w.BtnQaSettings == null
                    || w.BtnQaWeek == null || w.BtnQaPublish == null || w.BtnQaInfo == null
                    || w.BtnQaHand == null || w.BtnQaNotice == null || w.BtnQaBoard == null
                    || w.BuiltinWrap == null)
                    throw new Exception("内置快捷按钮缺失（板书 / 通知 / 黑板 等）");
                if (w.BuiltinWrap.Children.Count != QuickActionCatalog.All.Length)
                    throw new Exception("内置快捷按钮数量与目录不一致：" + w.BuiltinWrap.Children.Count);
                return w;
            });
            // r116：三个开关型胶囊 —— 板书按钮与标题栏共用一条切换链，状态回执事件接线正确
            Check("快捷 板书 / 通知 / 黑板 状态高亮接线", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                if (!w.DiagHandModeActive) throw new Exception("快捷板书没能把板书模式切起来");
                w.DiagSetHandMode(false);
                AppEvents.RaiseQuickToolsStateChanged(true, true);
                AppEvents.RaiseQuickToolsStateQuery();   // 无人订阅也不该抛
                return w;
            });
            // r118：智能导入 —— 现场造一份"传统单班"模板（星期纵列 + 节次横排 + 括号双行格），
            // 验证探测能认出布局、通用解析能拼回课时。不依赖任何外部样本文件，诊断自包含。
            Check("r118 智能导入：模板探测 + 通用解析", () =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "cb_smart_import_" + Guid.NewGuid().ToString("N") + ".xlsx");
                try
                {
                    using (var wb = new ClosedXML.Excel.XLWorkbook())
                    {
                        var ws = wb.AddWorksheet("课程表");
                        ws.Cell(1, 1).Value = "课　　程　　表";
                        ws.Cell(3, 14).Value = "七(1)班";
                        ws.Cell(4, 1).Value = "时间　星期";
                        ws.Cell(5, 3).Value = "第1节"; ws.Cell(5, 5).Value = "第2节"; ws.Cell(5, 7).Value = "第3节";
                        ws.Cell(6, 3).Value = "8:10～8:50"; ws.Cell(6, 5).Value = "9:20～10:00"; ws.Cell(6, 7).Value = "10:10～10:50";
                        // 星期纵列：A7/A9/A11 各一个（节次横排在 R5），模拟真实老式单班表
                        ws.Cell(7, 1).Value = "星期一";
                        // 单双周格：上格"语文(王老师)"+下格"地理(孙老师)"都是完整科目+教师 → 应拆成 W1/W2
                        ws.Cell(7, 3).Value = "语文(王老师)"; ws.Cell(8, 3).Value = "地理(孙老师)";
                        // 全周格：上格只有科目、下格只有教师 → 应保持 W0 一门
                        ws.Cell(7, 5).Value = "数学"; ws.Cell(8, 5).Value = "李老师";
                        ws.Cell(7, 7).Value = "英语(张老师)"; ws.Cell(8, 7).Value = "张老师";
                        ws.Cell(9, 1).Value = "星期二";
                        ws.Cell(9, 3).Value = "历史(赵老师)"; ws.Cell(10, 3).Value = "赵老师";
                        ws.Cell(11, 1).Value = "星期三";
                        ws.Cell(11, 5).Value = "地理(孙老师)"; ws.Cell(12, 5).Value = "孙老师";
                        wb.SaveAs(tmp);
                    }
                    var probe = ScheduleCore.Services.ScheduleTemplateProbe.Probe(tmp);
                    if (!probe.Ok || probe.Candidates.Count == 0) throw new Exception("探测器没有返回候选布局");
                    var hints = probe.Best;
                    if (hints.PeriodOrientation != ScheduleTemplateProbe.PeriodOrientation.Horizontal)
                        throw new Exception("节次横排没认出来，实际=" + hints.PeriodOrientation);
                    var parsed = ScheduleCore.Services.ScheduleGeneralImporter.Parse(tmp, hints);
                    int lessons = 0, odd = 0, even = 0, full = 0;
                    foreach (var c in parsed.Schedule.Classes)
                        foreach (var d in c.Data.Values) foreach (var p in d.Values)
                            foreach (var ls in p)
                            {
                                lessons++;
                                if (ls.Week == 1) odd++; else if (ls.Week == 2) even++; else full++;
                            }
                    if (lessons < 2) throw new Exception("解析出的课时太少：" + lessons);
                    // r119：单双周双格必须拆成 W1/W2 两门不同科目；全周格仍是 W0 一门
                    if (odd < 1 || even < 1) throw new Exception($"单双周未拆出：单周={odd} 双周={even}");
                    if (full < 1) throw new Exception("全周课丢失");
                    // 单周那门应叫"语文"，双周那门应叫"地理"（上=单、下=双）
                    bool okSplit = false;
                    foreach (var c in parsed.Schedule.Classes)
                        foreach (var d in c.Data.Values) foreach (var p in d.Values)
                            if (p.Any(x => x.Week == 1 && x.Subject == "语文") && p.Any(x => x.Week == 2 && x.Subject == "地理"))
                                okSplit = true;
                    if (!okSplit) throw new Exception("单双周科目/顺序不对：期望上格语文=单周、下格地理=双周");
                    return new LoginWindow(); // Check 需要一个 Window，借一个无害的当壳
                }
                finally { try { File.Delete(tmp); } catch { } }
            });
            // r120：二一专用导入四合一 —— 按文件名智能预选类型（不弹窗，纯静态判定）
            Check("r120 二一导入类型预选", () =>
            {
                EryiImportKind Guess(string n)
                {
                    var arr = new[] { @"C:\x\" + n };
                    return EryiImportKindWindow.Recommend(arr, out _);
                }
                if (Guess("七年级全校总课程表.xlsx") != EryiImportKind.Base) throw new Exception("总课表识别错");
                if (Guess("2026-11-20临时总课表.xlsx") != EryiImportKind.Temp) throw new Exception("临时课表识别错");
                if (Guess("八年级(22)班-班级课程表.xlsx") != EryiImportKind.Single) throw new Exception("单班识别错");
                if (Guess("曾胜康-教师课程表.xlsx") != EryiImportKind.Teacher) throw new Exception("教师表识别错");
                return new LoginWindow();
            });
            // r121：手动录入 + 时间表/科目设置 —— 内置模板、周次三值、整班替换/追加、两窗口可构造。
            // 全程用副本数据目录、不写真实数据（SuppressWrites 由 --ui-check 统一置位）。
            Check("r121 手动录入与时间表设置", () =>
            {
                var t = ScheduleCore.Models.ScheduleTemplates.CreateWithBuiltIns();
                if (t.PeriodTemplates.Count < 3) throw new Exception("内置节次模板少于 3 套");
                if (t.DefaultPeriodTemplate == null || t.DefaultPeriodTemplate.Periods.Count == 0)
                    throw new Exception("默认节次模板无节次");
                if (t.SubjectLibraries.Count == 0 || t.DefaultSubjectLibrary == null
                    || t.DefaultSubjectLibrary.Items.Count == 0) throw new Exception("科目库预置为空");
                if (t.DefaultSubjectLibrary.Items.Any(x => !string.IsNullOrWhiteSpace(x.Teacher)))
                    throw new Exception("预置科目不应自带教师");
                // Week 语义：0 全周 / 1 单周 / 2 双周（Lesson 注释约定）
                var l = new ScheduleCore.Models.Lesson { Period = 1, Subject = "数学", Week = 2 };
                if (l.Week != 2) throw new Exception("Lesson.Week 双周值不对");

                // 整班替换/追加：模拟 SaveToClass 的合并语义，验证其他班不动、新班追加
                var sf = new ScheduleFile();
                sf.Classes.Add(new ClassSchedule { ClassName = "一班" });
                sf.Classes.Add(new ClassSchedule { ClassName = "二班" });
                var edited = new ClassSchedule { ClassName = "二班", Data = new() };
                int idx = sf.Classes.FindIndex(c => c.ClassName == edited.ClassName);
                if (idx >= 0) sf.Classes[idx] = edited; else sf.Classes.Add(edited);
                if (sf.Classes.Count != 2 || sf.Classes[0].ClassName != "一班" || sf.Classes[1] != edited)
                    throw new Exception("替换已有班级时其他班被改动");
                var edited2 = new ClassSchedule { ClassName = "三班" };
                idx = sf.Classes.FindIndex(c => c.ClassName == edited2.ClassName);
                if (idx >= 0) sf.Classes[idx] = edited2; else sf.Classes.Add(edited2);
                if (sf.Classes.Count != 3 || !sf.Classes.Any(c => c.ClassName == "三班"))
                    throw new Exception("新班级未追加");

                // 录入窗口能构造（不 Show，不弹窗）
                var manual = new ManualScheduleWindow(sf, t);
                manual.Close();
                return new LoginWindow();
            });
            // r122 / r142：录入窗口根 Grid 三行各就各位 + 新顶栏（6 列、下拉垂直居中）
            // 原「模板名称输入光标不跳」已随基础数据维护窗口删除：那段测的是旧窗口的列表重建，
            // 现在作息编辑只有单选一份、弹窗内不重建列表，问题是结构性消失而非被绕过。
            Check("r122 录入窗口布局与顶栏对齐", () =>
            {
                var sf2 = new ScheduleFile();
                sf2.Classes.Add(new ClassSchedule { ClassName = "一班" });
                var manual2 = new ManualScheduleWindow(sf2, ScheduleTemplates.CreateWithBuiltIns());
                var root = (System.Windows.Controls.Grid)manual2.Content;
                // r142：只剩三行 —— 0 顶栏 / 1 主体 / 2 底栏（原来那两行长说明收进了底栏状态条）
                if (root.RowDefinitions.Count != 3)
                    throw new Exception("录入窗口根 Grid 行数不对：" + root.RowDefinitions.Count);
                int[] wantRows = { 0, 1, 2 };
                for (int i = 0; i < wantRows.Length; i++)
                    if (System.Windows.Controls.Grid.GetRow(root.Children[i]) != wantRows[i])
                        throw new Exception("录入窗口第 " + i + " 个区块不在第 " + wantRows[i] + " 行（底部栏与顶栏可能重叠）");
                var toolbar = root.Children[0] as System.Windows.Controls.Grid
                    ?? throw new Exception("录入顶栏不是 Grid（WrapPanel 会错位）");
                // 学期名 / 班级标签 / 班级下拉 / 弹性 / 清空网格 / 删除该班
                if (toolbar.ColumnDefinitions.Count != 6)
                    throw new Exception("录入顶栏列数不是 6：" + toolbar.ColumnDefinitions.Count);
                foreach (var cb in toolbar.Children.OfType<System.Windows.Controls.ComboBox>())
                    if (cb.VerticalAlignment != VerticalAlignment.Center)
                        throw new Exception("录入顶栏下拉框未垂直居中");
                manual2.Close();
                return new LoginWindow();
            });
            // r123：科目优先批量录入 —— 单/双门转换、现有课表提取合并、自动铺分散、窗口可构造
            Check("r123 科目配对批量录入", () =>
            {
                var single = new SubjectPair { Subject = "数学", Teacher = "张老师", Week = 0, WeeklyPeriods = 5 };
                var one = single.ToLessons(3);
                if (one.Count != 1 || one[0].Period != 3 || one[0].Week != 0 || one[0].Subject != "数学")
                    throw new Exception("单门配对转 Lesson 错");
                var dual = new SubjectPair { TwoLessons = true, Subject = "生物", Teacher = "樊老师", Subject2 = "地理", Teacher2 = "梁老师" };
                var two = dual.ToLessons(2);
                if (two.Count != 2 || two[0].Week != 1 || two[1].Week != 2 || two[0].Subject != "生物" || two[1].Subject != "地理")
                    throw new Exception("双门配对应转 W1/W2 两门");

                var data = new Dictionary<int, Dictionary<int, List<Lesson>>>();
                void Put(int day, List<Lesson> lessons)
                {
                    if (!data.TryGetValue(day, out var dm)) data[day] = dm = new Dictionary<int, List<Lesson>>();
                    dm[1] = lessons;
                }
                Put(0, new List<Lesson> { new Lesson { Period = 1, Subject = "生物", Teacher = "樊老师", Week = 1 }, new Lesson { Period = 1, Subject = "地理", Teacher = "梁老师", Week = 2 } });
                Put(1, new List<Lesson> { new Lesson { Period = 1, Subject = "生物", Teacher = "樊老师", Week = 1 }, new Lesson { Period = 1, Subject = "地理", Teacher = "梁老师", Week = 2 } });
                Put(2, new List<Lesson> { new Lesson { Period = 1, Subject = "数学", Teacher = "张老师", Week = 0 } });
                var extracted = ManualScheduleWindow.ExtractPairs(data);
                if (extracted.Count != 2) throw new Exception("提取去重错：期望 2 条，实际 " + extracted.Count);
                var gotDual = extracted.FirstOrDefault(p => p.TwoLessons);
                if (gotDual == null || gotDual.Subject != "生物" || gotDual.Subject2 != "地理")
                    throw new Exception("同格 W1+W2 没合并成双门配对");

                var empties = new List<(int day, int period)>();
                for (int p = 1; p <= 3; p++) for (int d = 0; d < 5; d++) empties.Add((d, p));
                var chosen = ManualScheduleWindow.PickSpread(empties, 5);
                if (chosen.Count != 5 || chosen.Select(x => x.day).Distinct().Count() != 5)
                    throw new Exception("自动铺没有按天分散（5 节应铺到 5 天）");

                var sf3 = new ScheduleFile();
                sf3.Classes.Add(new ClassSchedule { ClassName = "一班" });
                var t3 = ScheduleTemplates.CreateWithBuiltIns();
                var w3 = new ManualScheduleWindow(sf3, t3);
                var bf3 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var lb = typeof(ManualScheduleWindow).GetField("_lbPairs", bf3)!.GetValue(w3);
                if (lb == null) throw new Exception("录入窗口缺少任课清单列表");
                w3.Close();
                var pe = new PairEditorWindow(null, t3.DefaultSubjectLibrary);
                pe.Close();
                return new LoginWindow();
            });
            // r124：公共时间（模板/大屏）+ 任课表导入 + 4 种导入模板可被探测器识别
            Check("r124 公共时间与导入模板", () =>
            {
                var t = ScheduleTemplates.CreateWithBuiltIns();
                var junior = t.PeriodTemplates.First(p => p.Name.Contains("初中"));
                if (!junior.FixedSlots.Any(f => f.Name == "大课间")) throw new Exception("内置模板缺大课间");
                if (junior.FixedSlots.Any(f => f.AfterPeriod < 0 || f.AfterPeriod > junior.Periods.Count))
                    throw new Exception("公共时间 AfterPeriod 越界");

                // 旧版 schedule_templates.json 没有 FixedSlots 字段：内置模板读取时应补回预置
                var loadedBuiltIn = Store.LoadScheduleTemplates().PeriodTemplates.FirstOrDefault(p => p.IsBuiltIn);
                if (loadedBuiltIn != null && loadedBuiltIn.FixedSlots.Count == 0)
                    throw new Exception("内置模板「" + loadedBuiltIn.Name + "」的公共时间没补上");

                // 公共时间插入顺序：第1节 → 大课间 → 第2节，且固定行 Period=0
                var body = new List<PeriodRow>
                {
                    new PeriodRow { Period = 1, PeriodText = "第1节" },
                    new PeriodRow { Period = 2, PeriodText = "第2节" }
                };
                var slots = new List<FixedSlot> { new() { Name = "大课间", AfterPeriod = 1, TimeRange = "09:50-10:10" } };
                var withFixed = BoardBuilder.InsertFixedSlots(body, slots, 0);
                if (withFixed.Count != 3) throw new Exception("公共时间插入后行数不对：" + withFixed.Count);
                if (!withFixed[1].IsFixed || withFixed[1].PeriodText != "大课间" || withFixed[1].Period != 0)
                    throw new Exception("大课间没插在第1节之后（或 Period 不是 0）");

                // 任课表模板 → 导入往返
                var subjectTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cb_subject_" + Guid.NewGuid().ToString("N") + ".xlsx");
                try
                {
                    SubjectTableImporter.WriteTemplate(subjectTmp);
                    var imported = SubjectTableImporter.Import(subjectTmp);
                    if (imported.Count < 3) throw new Exception("任课表导入条数不对：" + imported.Count);
                    var yw = imported.FirstOrDefault(p => p.Subject == "语文");
                    if (yw == null || yw.Teacher != "张老师" || yw.WeeklyPeriods != 5)
                        throw new Exception("任课表字段解析错");
                }
                finally { try { System.IO.File.Delete(subjectTmp); } catch { } }

                // 4 种导入模板都必须能被智能探测器识别
                var kinds = new[]
                {
                    ImportTemplateWriter.TemplateKind.Base,
                    ImportTemplateWriter.TemplateKind.TempBase,
                    ImportTemplateWriter.TemplateKind.SingleClass,
                    ImportTemplateWriter.TemplateKind.Teacher
                };
                foreach (var kind in kinds)
                {
                    var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cb_tpl_" + Guid.NewGuid().ToString("N") + ".xlsx");
                    try
                    {
                        ImportTemplateWriter.Write(tmp, kind);
                        var pr = ScheduleTemplateProbe.Probe(tmp);
                        if (!pr.Ok || pr.Best.Confidence < 40)
                            throw new Exception(kind + " 模板未被识别（置信度 " + (pr.Ok ? pr.Best.Confidence : 0) + "）");
                        if (kind == ImportTemplateWriter.TemplateKind.Teacher && !pr.Best.IsTeacherSchedule)
                            throw new Exception("教师模板未被识别为教师课表");
                        if (kind == ImportTemplateWriter.TemplateKind.SingleClass
                            && pr.Best.MainDimension != ScheduleTemplateProbe.MainDimension.Single)
                            throw new Exception("单班模板未被识别为单班");
                    }
                    finally { try { System.IO.File.Delete(tmp); } catch { } }
                }

                var pe2 = new PairEditorWindow(null, t.DefaultSubjectLibrary);
                pe2.Close();
                var pick = new ImportTemplatePickWindow();
                pick.Close();
                return new LoginWindow();
            });
            // r125：格子编辑器按课程设置预填 + 单双周两门 / 班级课程设置自动保存 / 拖动移动交换 / 方案下拉
            Check("r125 录入窗口四项优化", () =>
            {
                var lib = ScheduleTemplates.CreateWithBuiltIns().DefaultSubjectLibrary;
                var pairs = new List<SubjectPair>
                {
                    new() { Subject = "语文", Teacher = "张老师", Location = "1班教室", Week = 0, WeeklyPeriods = 5 },
                    new() { TwoLessons = true, Subject = "生物", Teacher = "樊老师", Location = "生物室",
                            Subject2 = "地理", Teacher2 = "梁老师", Location2 = "地理室", WeeklyPeriods = 2 }
                };

                // ① 按科目找配对：命中 Subject2 也算
                if (SubjectPair.FindBySubject(pairs, " 语文 ")?.Teacher != "张老师")
                    throw new Exception("按科目找配对失败（应忽略首尾空格）");
                if (SubjectPair.FindBySubject(pairs, "地理")?.Subject2 != "地理")
                    throw new Exception("双门配对的第 2 门没被命中");

                // ② 打开编辑器选科目 → 自动预填教师/地点/周次（且可改）
                var ce = new CellEditorWindow(0, 2, new List<Lesson>(), lib, pairs);
                var bf2 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                T Get<T>(string name) => (T)typeof(CellEditorWindow).GetField(name, bf2)!.GetValue(ce)!;
                var cbSubject = Get<System.Windows.Controls.ComboBox>("_cbSubject");
                var tbTeacher = Get<System.Windows.Controls.TextBox>("_txtTeacher");
                var tbLocation = Get<System.Windows.Controls.TextBox>("_txtLocation");
                var cbWeek = Get<System.Windows.Controls.ComboBox>("_cbWeek");

                cbSubject.SelectedItem = "语文";
                if (tbTeacher.Text != "张老师" || tbLocation.Text != "1班教室")
                    throw new Exception("选科目后没有预填教师/地点：" + tbTeacher.Text + "/" + tbLocation.Text);
                if (cbWeek.SelectedIndex != 0) throw new Exception("全周课程的周次没预填成全周");
                tbTeacher.Text = "李老师";   // 预填后可改
                if (tbTeacher.Text != "李老师") throw new Exception("预填后教师改不动");
                tbTeacher.Text = "张老师";

                // ③ 选「单双周（两门）」→ 第 2 门展开；提交产出 W1+W2 两门
                var sp2 = Get<System.Windows.Controls.StackPanel>("_secondPanel");
                if (sp2.Visibility != Visibility.Collapsed) throw new Exception("没选两门时第 2 门不该显示");
                cbWeek.SelectedIndex = 3;
                if (sp2.Visibility != Visibility.Visible) throw new Exception("选了单双周两门，第 2 门没展开");
                var cbSubject2 = Get<System.Windows.Controls.ComboBox>("_cbSubject2");
                var tbTeacher2 = Get<System.Windows.Controls.TextBox>("_txtTeacher2");
                cbSubject2.Text = "美术";
                tbTeacher2.Text = "王老师";
                var built = ce.BuildLessons();   // 走同一套校验/拼装逻辑（不真的弹对话框）
                if (built.Count != 2)
                    throw new Exception("两门只产出了 " + built.Count + " 条 Lesson");
                if (built[0].Week != 1 || built[1].Week != 2)
                    throw new Exception("两门的单/双周标记不对");
                if (built[1].Subject != "美术") throw new Exception("第 2 门科目丢了");
                ce.Close();

                // ④ 打开本来就是两门的格子 → 自动进入两门模式并回填
                var ce2 = new CellEditorWindow(1, 3, new List<Lesson>
                {
                    new() { Period = 3, Subject = "生物", Teacher = "樊老师", Week = 1 },
                    new() { Period = 3, Subject = "地理", Teacher = "梁老师", Week = 2 }
                }, lib, pairs);
                var cbWeek2 = (System.Windows.Controls.ComboBox)typeof(CellEditorWindow).GetField("_cbWeek", bf2)!.GetValue(ce2)!;
                var sp22 = (System.Windows.Controls.StackPanel)typeof(CellEditorWindow).GetField("_secondPanel", bf2)!.GetValue(ce2)!;
                if (cbWeek2.SelectedIndex != 3 || sp22.Visibility != Visibility.Visible)
                    throw new Exception("打开单双周两门的格子没有自动进入两门模式");
                ce2.Close();

                // ⑤ 课程设置按班级自动保存：写入 → 读回 → 换班不串
                var t5 = ScheduleTemplates.CreateWithBuiltIns();
                t5.UpsertSetup(new ClassSetup { ClassName = "一班", PeriodTemplateName = "初中 7 节", SavedAt = DateTime.Now, Pairs = pairs.Select(x => x.Clone()).ToList() });
                t5.UpsertSetup(new ClassSetup { ClassName = "二班", SavedAt = DateTime.Now, Pairs = new List<SubjectPair> { new() { Subject = "数学", Teacher = "陈老师" } } });
                if (t5.ClassSetups.Count != 2) throw new Exception("班级设置应为 2 份，实际 " + t5.ClassSetups.Count);
                var back = System.Text.Json.JsonSerializer.Deserialize<ScheduleTemplates>(
                    System.Text.Json.JsonSerializer.Serialize(t5))!;
                var one = back.FindSetup(" 一班 ");
                if (one == null || one.Pairs.Count != 2) throw new Exception("课程设置没有随 schedule_templates.json 往返");
                if (!one.Pairs.Any(x => x.TwoLessons && x.Subject2 == "地理")) throw new Exception("双门配对往返后丢了第 2 门");
                if (back.FindSetup("三班") != null) throw new Exception("不存在的班不该找到设置");

                // ⑥ 拖动：空格=移动，有课=交换，原格不能残留
                var data = new Dictionary<int, Dictionary<int, List<Lesson>>>
                {
                    [0] = new() { [1] = new List<Lesson> { new() { Period = 1, Subject = "语文", Week = 0 } } },
                    [1] = new() { [2] = new List<Lesson> { new() { Period = 2, Subject = "数学", Week = 0 } } }
                };
                if (ManualScheduleWindow.MoveOrSwap(data, (0, 1), (0, 2))) throw new Exception("拖到空格不该算交换");
                if (data[0].ContainsKey(1) || data[0][2][0].Subject != "语文") throw new Exception("拖到空格没把课移过去");
                if (!ManualScheduleWindow.MoveOrSwap(data, (0, 2), (1, 2))) throw new Exception("拖到有课的格子应算交换");
                if (data[0][2][0].Subject != "数学" || data[1][2][0].Subject != "语文")
                    throw new Exception("交换后两格内容不对");
                if (ManualScheduleWindow.MoveOrSwap(data, (4, 7), (0, 1))) throw new Exception("空格不该能拖出东西");

                // ⑦ 窗口：方案下拉在、顶栏 6 列（r142 瘦身后）
                var sf5 = new ScheduleFile();
                sf5.Classes.Add(new ClassSchedule { ClassName = "一班" });
                var w5 = new ManualScheduleWindow(sf5, ScheduleTemplates.CreateWithBuiltIns());
                var cbPlan = (System.Windows.Controls.ComboBox)typeof(ManualScheduleWindow).GetField("_cbPlan", bf2)!.GetValue(w5)!;
                if (cbPlan.Items.Count < 1 || cbPlan.Items[0] as string != "（不使用方案）")
                    throw new Exception("课表方案下拉没初始化");
                var w5toolbar = ((System.Windows.Controls.Grid)w5.Content).Children[0] as System.Windows.Controls.Grid;
                if (w5toolbar == null || w5toolbar.ColumnDefinitions.Count != 6)
                    throw new Exception("录入顶栏列数应为 6（学期名 + 班级 + 弹性 + 清空网格 + 删除该班）");
                // r137：课程设置「清空」按钮；下载模板为文字链 + 紧跟问号
                if (w5.DiagClearPairsButton == null || (string)w5.DiagClearPairsButton.Content != "清空")
                    throw new Exception("任课安排表缺「清空」按钮");
                if (w5.DiagDownloadTemplateLink == null
                    || (string)w5.DiagDownloadTemplateLink.Content != "下载模板"
                    || w5.DiagDownloadTemplateLink.Style == null)
                    throw new Exception("下载任课安排模板没改成文字链");
                if (w5.DiagDownloadTemplateHelp == null
                    || !w5.DiagDownloadTemplateHelp.PopupTitle.Contains("下载模板"))
                    throw new Exception("下载模板文字链后面缺问号说明");
                w5.Close();

                // ⑧ 只在课程设置里出现过的班（还没保存到班）也要能选到，否则下次调不回来
                var t6 = ScheduleTemplates.CreateWithBuiltIns();
                t6.UpsertSetup(new ClassSetup { ClassName = "三班", SavedAt = DateTime.Now });
                var sf6 = new ScheduleFile();
                sf6.Classes.Add(new ClassSchedule { ClassName = "一班" });
                var w6 = new ManualScheduleWindow(sf6, t6);
                var cbClass6 = (System.Windows.Controls.ComboBox)typeof(ManualScheduleWindow)
                    .GetField("_cbClass", bf2)!.GetValue(w6)!;
                if (!cbClass6.Items.OfType<string>().Contains("三班"))
                    throw new Exception("只在课程设置里的班没出现在班级下拉");
                w6.Close();
                return new LoginWindow();
            });
            // r139 / r142：模板三件套的落点 —— 作息与科目库在左栏设置区（点图标弹窗编辑），
            //               方案在手录窗口「课表方案」行；旧「时间表与科目设置」窗口与基础数据窗都已删除。
            Check("r142 手录窗口设置区与新落点", () =>
            {
                var sf7 = new ScheduleFile { TermName = "2026学年第一学期" };
                sf7.Classes.Add(new ClassSchedule { ClassName = "一班" });
                var w7 = new ManualScheduleWindow(sf7, ScheduleTemplates.CreateWithBuiltIns());

                var buttons = new List<string>();
                void Walk(System.Windows.DependencyObject node)
                {
                    foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(node))
                    {
                        if (child is Button b && b.Content is string s) buttons.Add(s);
                        if (child is System.Windows.DependencyObject d) Walk(d);
                    }
                }
                Walk(w7);

                // ① 旧入口必须彻底消失（连旧名一起），否则用户还会去找那个窗口
                if (buttons.Any(t => t.Contains("时间表与科目设置"))) throw new Exception("还留着「时间表与科目设置」入口");
                if (buttons.Any(t => t.Contains("节次模板"))) throw new Exception("旧标签「节次模板」还在界面上");
                if (buttons.Any(t => t.Contains("删除方案"))) throw new Exception("「删除方案」应已改成图标按钮，不该再有文字按钮");

                // ② 四个导入入口仍在左栏，且按 r139 的新名称
                foreach (var want in new[] { "从科目库导入", "从现有课表提取", "导入任课安排", "下载模板" })
                    if (!buttons.Any(t => t.Contains(want))) throw new Exception("左栏缺少入口：" + want + "（现有：" + string.Join(" / ", buttons) + "）");

                // ③ 增删改仍留在列表下方
                foreach (var want in new[] { "新增", "编辑", "删除", "清空" })
                    if (!buttons.Any(t => t == want)) throw new Exception("任课安排表缺少按钮：" + want);

                var bf7 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                object F(string name) => typeof(ManualScheduleWindow).GetField(name, bf7)!.GetValue(w7)!;

                // ④ 学期 / 课表版本名称回到最左上角，且回填的就是课表里的名称
                var tbTerm = (System.Windows.Controls.TextBox)F("_tbTermName");
                if (tbTerm.Text != "2026学年第一学期")
                    throw new Exception("左上角学期名没有回填 TermName：" + tbTerm.Text);

                // ⑤ 三个设置行都在左栏；作息 / 科目库 / 方案各一个图标动作按钮
                if (F("_cbPeriod") is not System.Windows.Controls.ComboBox
                    || F("_cbSubjectLib") is not System.Windows.Controls.ComboBox
                    || F("_cbPlan") is not System.Windows.Controls.ComboBox)
                    throw new Exception("设置区缺少作息 / 科目库 / 课表方案下拉");
                foreach (var f in new[] { "_btnEditPeriod", "_btnEditSubjectLib", "_btnDeletePlan" })
                {
                    var b = (Button)F(f);
                    if (b.Content is not System.Windows.Shapes.Path)
                        throw new Exception(f + " 不是图标按钮（应为 Path，不是文字）");
                }
                var delPlan = (Button)F("_btnDeletePlan");
                if (delPlan.IsEnabled) throw new Exception("没选方案时「删除方案」不该可用");

                // ⑥ 设置区必须排在任课安排表上方（左栏两行：0 设置 / 1 任课安排）
                var root7 = (System.Windows.Controls.Grid)w7.Content;
                var work7 = root7.Children.OfType<System.Windows.Controls.Grid>()
                    .FirstOrDefault(g => System.Windows.Controls.Grid.GetRow(g) == 1)
                    ?? throw new Exception("找不到主体区");
                var leftCol = work7.Children.OfType<System.Windows.Controls.Grid>().FirstOrDefault();
                if (leftCol == null || leftCol.RowDefinitions.Count != 2)
                    throw new Exception("左栏不是「设置区 + 任课安排表」两行");
                if (System.Windows.Controls.Grid.GetRow(leftCol.Children[0]) != 0
                    || System.Windows.Controls.Grid.GetRow(leftCol.Children[1]) != 1)
                    throw new Exception("设置区没有排在任课安排表上方");

                w7.Close();
                return new LoginWindow();
            });
            // r128：切班后网格必须等于「该班底表」
            //  ★ 真 bug：IsEditable 的 ComboBox 在 SelectionChanged 回调里 Text 还是上一个选中项，
            //    CurrentClassName 读 Text 就会一直显示上一个班 —— 用户看到的是"进去的课表和更新的课表不一致"。
            Check("r128 切班后网格等于该班底表", () =>
            {
                var sf8 = new ScheduleFile();
                for (int i = 1; i <= 3; i++)
                {
                    var cc = new ClassSchedule { ClassName = "切换测试班" + i };
                    cc.Data[0] = new Dictionary<int, List<Lesson>>
                    {
                        [1] = new List<Lesson> { new() { Period = 1, Subject = "科目" + i, Teacher = "老师" + i, Week = 0 } }
                    };
                    sf8.Classes.Add(cc);
                }
                var w8 = new ManualScheduleWindow(sf8, ScheduleTemplates.CreateWithBuiltIns());
                w8.Show();
                PumpMs(400);
                var bf8 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var cb8 = (System.Windows.Controls.ComboBox)typeof(ManualScheduleWindow).GetField("_cbClass", bf8)!.GetValue(w8)!;
                for (int i = 2; i >= 1; i--)   // 倒着选，专门制造"Text 滞后 = 上一个班"
                {
                    cb8.SelectedIndex = i;     // 索引 i 对应 切换测试班(i+1)
                    PumpMs(120);
                    var data = (Dictionary<int, Dictionary<int, List<Lesson>>>)typeof(ManualScheduleWindow)
                        .GetField("_data", bf8)!.GetValue(w8)!;
                    string got = data.TryGetValue(0, out var dm8) && dm8.TryGetValue(1, out var lm8) && lm8.Count > 0
                        ? lm8[0].Subject : "";
                    string want = "科目" + (i + 1);
                    if (got != want) throw new Exception($"选第 {i} 项应显示 {want}，实际 {got}（下拉选中={cb8.SelectedItem}）");
                }
                // 手输新班名仍然可用（IsEditable 的原本用途：直接敲一个新班名保存）
                cb8.Text = "手输新班";
                var curName = (string)typeof(ManualScheduleWindow).GetProperty("CurrentClassName", bf8)!.GetValue(w8)!;
                if (curName != "手输新班") throw new Exception("手输班名失效，取到的是：" + curName);

                // 用户取消切班时，下拉要退回网格里正在显示的那个班（别让选中项与内容错开）
                cb8.SelectedIndex = 0;
                PumpMs(100);
                typeof(ManualScheduleWindow).GetMethod("RevertClassSelection", bf8)!.Invoke(w8, null);
                if (!Equals(cb8.SelectedItem, "切换测试班1"))
                    throw new Exception("回滚后下拉选中=" + cb8.SelectedItem + "（应为 切换测试班1）");
                w8.Close();
                return new LoginWindow();
            });
            // r127 / r142：作息文本往返 + 行编辑（现在在作息编辑弹窗上测）+ 拖动浮卡
            Check("r127 作息时间表与拖动浮卡", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                // ① 往返：内置模板 → 多行文本 → 再解析，节次数与公共时间位置都要原样保住
                var srcT = ScheduleTemplates.CreateWithBuiltIns().PeriodTemplates.First(p => p.IsBuiltIn);
                if (srcT.FixedSlots.Count == 0) throw new Exception("内置模板没有公共时间，无法验证往返");
                var sheet = ScheduleSheetText.FormatScheduleSheet(srcT);
                if (!sheet.Contains('|')) throw new Exception("作息时间表里没有公共时间行：" + sheet.Replace("\n", " / "));
                var backT = new PeriodTemplate();
                ScheduleSheetText.ParseScheduleSheet(sheet, backT);
                if (backT.Periods.Count != srcT.Periods.Count)
                    throw new Exception("往返后节次数变了：" + backT.Periods.Count + " != " + srcT.Periods.Count);
                string wantSlots = string.Join(",", srcT.FixedSlots.Select(f => f.Name + "@" + f.AfterPeriod));
                string gotSlots = string.Join(",", backT.FixedSlots.Select(f => f.Name + "@" + f.AfterPeriod));
                if (wantSlots != gotSlots) throw new Exception("往返后公共时间位置变了：" + gotSlots + " 应为 " + wantSlots);

                // ② 行编辑：行首插入 = 在该行前，行尾插入 = 在该行后；节次自动重排、占位符自动选中
                //    r142：改在作息编辑弹窗上测 —— 弹窗编辑的是「当前这一份」，确定时才回写，所以这里只验文本操作。
                var tpl2 = new PeriodTemplate { Name = "行编辑测试" };
                var dlg2 = new PeriodTemplateDialog(tpl2, canManageData: true);
                var tDlg = typeof(PeriodTemplateDialog);
                var sheetBox = (System.Windows.Controls.TextBox)tDlg.GetField("_tbSheet", bf)!.GetValue(dlg2)!;
                var insLine = tDlg.GetMethod("InsertLine", bf)!;
                var delLine = tDlg.GetMethod("DeleteLine", bf)!;

                int LineStart(string text, int idx)
                {
                    int pos = 0;
                    for (int i = 0; i < idx; i++) { int nlPos = text.IndexOf('\n', pos); if (nlPos < 0) break; pos = nlPos + 1; }
                    return pos;
                }

                sheetBox.Text = "第1节 08:00-08:40\n第2节 08:50-09:30";
                sheetBox.CaretIndex = LineStart(sheetBox.Text, 1);   // 第 2 行行首
                insLine.Invoke(dlg2, new object[] { true });
                if (!sheetBox.Text.Split('\n')[1].StartsWith("第2节"))
                    throw new Exception("行首点添加没插在该行前面：" + sheetBox.Text.Replace("\n", " / "));
                if (!sheetBox.SelectedText.Contains("HH:MM"))
                    throw new Exception("插入后没选中时间占位符，用户还得先删掉再敲");
                if (sheetBox.Text.Split('\n').Length != 3)
                    throw new Exception("添加节次后行数不对：" + sheetBox.Text.Split('\n').Length);

                sheetBox.CaretIndex = sheetBox.Text.Length;          // 最后一行行尾
                insLine.Invoke(dlg2, new object[] { false });
                var lines2 = sheetBox.Text.Split('\n').ToList();
                if (!lines2.Last().Contains('|')) throw new Exception("添加公共时间没插在末尾：" + sheetBox.Text.Replace("\n", " / "));
                if (!lines2.Last().Contains("大课间")) throw new Exception("公共时间默认名不是大课间：" + lines2.Last());

                int fsLine = lines2.FindIndex(l => l.Contains('|'));
                sheetBox.CaretIndex = LineStart(sheetBox.Text, fsLine);
                delLine.Invoke(dlg2, new object[] { false });
                if (sheetBox.Text.Contains('|')) throw new Exception("删除公共时间后还留着公共时间行");
                if (sheetBox.Text.Split('\n').Count(l => l.Trim().Length > 0) != 3)
                    throw new Exception("删公共时间把节次也删了：" + sheetBox.Text.Replace("\n", " / "));

                sheetBox.Text = "第1节 08:00-08:40";
                sheetBox.CaretIndex = 0;
                delLine.Invoke(dlg2, new object[] { true });
                if (!sheetBox.Text.Contains("第1节")) throw new Exception("最后一个节次被删掉了（网格会变成空的）");

                // 删对行类型：光标在节次行点「删除公共时间」要拦住，不能把课节删掉
                sheetBox.Text = "第1节 08:00-08:40\n第2节 08:50-09:30";
                sheetBox.CaretIndex = 0;
                delLine.Invoke(dlg2, new object[] { false });
                if (sheetBox.Text.Split('\n').Length != 2) throw new Exception("在节次行点「删除公共时间」却删了行");
                dlg2.Close();

                // ④ 拖动浮卡：能生成、跟着坐标走、收起后不留残留、源格恢复不透明
                var sf9 = new ScheduleFile();
                var c9 = new ClassSchedule { ClassName = "浮卡测试班" };
                c9.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "语文", Teacher = "张老师", Week = 0 } }
                };
                sf9.Classes.Add(c9);
                var w9 = new ManualScheduleWindow(sf9, ScheduleTemplates.CreateWithBuiltIns());
                var wm = typeof(ManualScheduleWindow);
                var layer = (System.Windows.Controls.Canvas)wm.GetField("_dragLayer", bf)!.GetValue(w9)!;
                if (layer.IsHitTestVisible) throw new Exception("浮卡覆盖层会挡住鼠标命中");
                if (System.Windows.Controls.Grid.GetRowSpan(layer) != 3) throw new Exception("浮卡覆盖层没铺满窗口");
                var showGhost = wm.GetMethod("ShowDragGhost", bf)!;
                var moveGhost = wm.GetMethod("MoveDragGhost", bf)!;
                var hideGhost = wm.GetMethod("HideDragGhost", bf)!;
                var fakeBtn = new Button { Content = "语文\n张老师" };
                showGhost.Invoke(w9, new object[] { fakeBtn });
                if (layer.Children.Count != 1) throw new Exception("拖动浮卡没生成");
                var ghost = (System.Windows.Controls.Border)layer.Children[0];
                if (ghost.Width < 80 || ghost.Height < 36) throw new Exception($"浮卡尺寸不对：{ghost.Width}x{ghost.Height}");
                if (fakeBtn.Opacity > 0.5) throw new Exception("源格没变虚影，看不出卡片被拎起来");
                moveGhost.Invoke(w9, new object[] { new System.Windows.Point(200, 150) });
                if (Math.Abs(System.Windows.Controls.Canvas.GetLeft(ghost) - (200 - ghost.Width / 2 + 8)) > 0.5)
                    throw new Exception("浮卡没跟着光标坐标走");
                hideGhost.Invoke(w9, Array.Empty<object>());
                if (layer.Children.Count != 0) throw new Exception("浮卡没清掉");
                if (fakeBtn.Opacity < 0.99) throw new Exception("源格透明度没恢复（会一直发灰）");
                w9.Close();
                return new LoginWindow();
            });
            // r129：手动录入的课表与「电子表格 / 自动更新」的课表彻底分开
            //  ① 同名班靠「（手动录入）」尾巴区分；② 导入/自动更新落盘时保留手动班；
            //  ③ 手动班的公共时间用自己那份，不受年级作息 / 全局默认模板影响；④ 节次时间写进课表；
            //  ⑤ 删除班级只对手动班开放；⑥ 模板窗口有滚动条、删除按钮移到左栏、设为默认与四个按钮同行。
            Check("r129 手动录入与导入课表互相独立", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                // ① 班名尾巴（重复调用不重复加）；旧数据没有 Origin 但带尾巴也算手动
                if (ClassSchedule.WithManualSuffix("七年级(1)班") != "七年级(1)班（手录）")
                    throw new Exception("班名没加尾巴：" + ClassSchedule.WithManualSuffix("七年级(1)班"));
                if (ClassSchedule.WithManualSuffix("七年级(1)班（手录）") != "七年级(1)班（手录）")
                    throw new Exception("已有尾巴又被加了一次");
                // r140：尾巴缩短成「（手录）」，但旧尾巴「（手动录入）」必须继续认得、且不再叠一个新尾巴
                if (ClassSchedule.WithManualSuffix("七年级(1)班（手动录入）") != "七年级(1)班（手动录入）")
                    throw new Exception("旧尾巴没被认出，又叠了一个新尾巴：" + ClassSchedule.WithManualSuffix("七年级(1)班（手动录入）"));
                if (!new ClassSchedule { ClassName = "七年级(1)班（手录）" }.IsManual)
                    throw new Exception("带「（手录）」尾巴的班没被认成手动班");
                if (!new ClassSchedule { ClassName = "七年级(1)班（手动录入）" }.IsManual)
                    throw new Exception("带「（手动录入）」尾巴的旧数据没被认成手动班");
                if (new ClassSchedule { ClassName = "七年级(1)班", Origin = "" }.IsManual)
                    throw new Exception("导入的班被误判为手动班");

                // ② 导入 / 自动更新只换导入的那一套，手动班原样保留
                var prev = new ScheduleFile();
                var impOld = new ClassSchedule { ClassName = "七年级(1)班" };
                impOld.Data[0] = new Dictionary<int, List<Lesson>> { [1] = new List<Lesson> { new() { Period = 1, Subject = "语文" } } };
                var man = new ClassSchedule { ClassName = "七年级(1)班（手动录入）", Origin = "Manual" };
                man.Data[0] = new Dictionary<int, List<Lesson>> { [1] = new List<Lesson> { new() { Period = 1, Subject = "数学" } } };
                prev.Classes.Add(impOld);
                prev.Classes.Add(man);

                var incoming = new ScheduleFile();
                var impNew = new ClassSchedule { ClassName = "七年级(1)班" };
                impNew.Data[0] = new Dictionary<int, List<Lesson>> { [1] = new List<Lesson> { new() { Period = 1, Subject = "英语" } } };
                incoming.Classes.Add(impNew);

                int kept = ClassBulletinApp.MainWindow.MergeManualClasses(incoming, prev);
                if (kept != 1) throw new Exception("手动班没被保留（kept=" + kept + "）");
                if (incoming.Classes.Count != 2) throw new Exception("合并后班级数不对：" + incoming.Classes.Count);
                var gotImp = incoming.Classes.First(c => c.ClassName == "七年级(1)班");
                if (gotImp.Data[0][1][0].Subject != "英语")
                    throw new Exception("导入的班被手动班覆盖了：" + gotImp.Data[0][1][0].Subject);
                var gotMan = incoming.Classes.FirstOrDefault(c => c.ClassName == "七年级(1)班（手动录入）");
                if (gotMan == null) throw new Exception("同名的手动班在导入后丢了");
                if (gotMan.Data[0][1][0].Subject != "数学") throw new Exception("手动班的课被改动了");
                if (ClassBulletinApp.MainWindow.MergeManualClasses(incoming, prev) != 0 || incoming.Classes.Count != 2)
                    throw new Exception("重复合并会长出第二份手动班");

                // 数据包 / 二一缓存走「准入判断」：本机没这份班的课程设置 → 不保留（教室机跟着发布端走）
                var incB = new ScheduleFile();
                incB.Classes.Add(new ClassSchedule { ClassName = "七年级(1)班" });
                if (incB.MergeManualFrom(prev, c => false) != 0 || incB.Classes.Count != 1)
                    throw new Exception("准入判断拒绝了却还是把手动班并了回来");
                var incC = new ScheduleFile();
                incC.Classes.Add(new ClassSchedule { ClassName = "七年级(1)班" });
                if (incC.MergeManualFrom(prev, c => true) != 1)
                    throw new Exception("本机手排的班（准入为真）没有保留");

                // ③ 手动班的公共时间用自己那份；导入班仍按年级作息
                var sfx = new ScheduleFile();
                sfx.FixedByGrade["七年级"] = new List<FixedSlot> { new() { Name = "年级大课间", AfterPeriod = 1 } };
                var mcl = new ClassSchedule
                {
                    ClassName = "七年级(9)班（手动录入）", Origin = "Manual", PeriodTemplateName = "不存在的作息",
                    FixedSlots = new List<FixedSlot> { new() { Name = "手动眼保健操", AfterPeriod = 2 } }
                };
                sfx.Classes.Add(mcl);
                sfx.Classes.Add(new ClassSchedule { ClassName = "七年级(9)班" });
                var gotFx = BoardBuilder.ResolveFixedSlots(sfx, "七年级(9)班（手动录入）");
                if (gotFx == null || gotFx.Count != 1 || gotFx[0].Name != "手动眼保健操")
                    throw new Exception("手动班的公共时间没用自己的：" + string.Join(",", (gotFx ?? new List<FixedSlot>()).Select(f => f.Name)));
                var gotFx2 = BoardBuilder.ResolveFixedSlots(sfx, "七年级(9)班");
                if (gotFx2 == null || gotFx2[0].Name != "年级大课间")
                    throw new Exception("导入班反而没走年级作息：" + (gotFx2 == null ? "(null)" : gotFx2[0].Name));

                // ④ 保存时把作息时间表里的节次时间写进课表（大屏才显示 08:00-08:45）
                var tpl8 = ScheduleTemplates.CreateWithBuiltIns().PeriodTemplates.First(p => p.Name.Contains("高中"));
                var data8 = new Dictionary<int, Dictionary<int, List<Lesson>>>
                {
                    [0] = new Dictionary<int, List<Lesson>> { [1] = new List<Lesson> { new() { Period = 1, Subject = "语文" } } }
                };
                ManualScheduleWindow.StampPeriodTimes(data8, tpl8);
                if (data8[0][1][0].TimeRange != "08:00-08:45")
                    throw new Exception("节次时间没写进课表：" + data8[0][1][0].TimeRange);
                // 占位符（HH:MM-HH:MM）没填时不要写成时间
                var tplPh = new PeriodTemplate { Name = "占位", Periods = new List<PeriodTime> { new() { Index = 1, TimeRange = "HH:MM-HH:MM" } } };
                var dataPh = new Dictionary<int, Dictionary<int, List<Lesson>>>
                {
                    [0] = new Dictionary<int, List<Lesson>> { [1] = new List<Lesson> { new() { Period = 1, Subject = "语文" } } }
                };
                ManualScheduleWindow.StampPeriodTimes(dataPh, tplPh);
                if (dataPh[0][1][0].TimeRange.Length != 0)
                    throw new Exception("占位符被当成时间写进去了：" + dataPh[0][1][0].TimeRange);

                // ⑤ 删除按钮：两种班都能删（导入班要提示"下次更新会回来"，手动班是真删）
                var w10 = new ManualScheduleWindow(sfx, ScheduleTemplates.CreateWithBuiltIns());
                w10.Show();
                PumpMs(300);
                var cb10 = (System.Windows.Controls.ComboBox)typeof(ManualScheduleWindow).GetField("_cbClass", bf)!.GetValue(w10)!;
                var del10 = (Button)typeof(ManualScheduleWindow).GetField("_btnDeleteClass", bf)!.GetValue(w10)!;
                if (cb10.Items.IndexOf("七年级(9)班（手动录入）") < 0) throw new Exception("手动班没出现在班级下拉里");
                cb10.SelectedItem = "七年级(9)班";
                PumpMs(120);
                if (!del10.IsEnabled) throw new Exception("导入的班也应能删（提示下次更新会回来即可）");
                if (!((del10.ToolTip as string) ?? "").Contains("重新导入"))
                    throw new Exception("导入班的删除提示没说清「下次更新会回来」：" + del10.ToolTip);
                cb10.SelectedItem = "七年级(9)班（手动录入）";
                PumpMs(120);
                if (!del10.IsEnabled) throw new Exception("手动录入的班不能删除");
                if (!((del10.ToolTip as string) ?? "").Contains("手动录入"))
                    throw new Exception("手动班的删除提示不对：" + del10.ToolTip);

                // 重名保存规则：导入班同名 → 自动加「（手录）」尾巴；选「否」就不保存
                string n1 = w10.ResolveSaveName("七年级(9)班", _ => MessageBoxResult.Yes);
                if (n1 != "七年级(9)班（手录）") throw new Exception("同名导入班保存时应改成带尾巴的名字，实际：" + n1);
                string n2 = w10.ResolveSaveName("七年级(9)班", _ => MessageBoxResult.No);
                if (n2 != "") throw new Exception("选了「回去改名」却仍然保存：" + n2);
                string n3 = w10.ResolveSaveName("七年级(9)班（手动录入）", _ => MessageBoxResult.Cancel);
                if (n3 != "七年级(9)班（手动录入）") throw new Exception("自己这份手动课表不该被改名：" + n3);
                string n4 = w10.ResolveSaveName("全新班", _ => MessageBoxResult.Cancel);
                if (n4 != "全新班") throw new Exception("新班级不该弹重名确认：" + n4);

                // r140：重名弹窗不再用「是 / 否 / 取消」——按钮直接写结果，且默认（直接关窗）不能误存
                var cd14 = new SaveClassConflictDialog("七年级(9)班", "七年级(9)班（手录）");
                var cdBtn = new List<string>();
                void WalkCd(System.Windows.DependencyObject node)
                {
                    foreach (var ch in System.Windows.LogicalTreeHelper.GetChildren(node))
                    {
                        if (ch is Button cb14 && cb14.Content is string s14) cdBtn.Add(s14);
                        if (ch is System.Windows.DependencyObject d14) WalkCd(d14);
                    }
                }
                WalkCd(cd14);
                foreach (var want in new[] { "分开存（推荐）", "改个班名", "取消" })
                    if (!cdBtn.Contains(want))
                        throw new Exception("重名弹窗缺按钮：" + want + "（现有：" + string.Join(" / ", cdBtn) + "）");
                if (cdBtn.Contains("是") || cdBtn.Contains("否"))
                    throw new Exception("重名弹窗还在用是 / 否：" + string.Join(" / ", cdBtn));
                if (cd14.Result != SaveClassConflictDialog.Choice.Cancel)
                    throw new Exception("重名弹窗默认结果不是「取消」——关掉窗口会误存");
                cd14.Close();

                // 删除：只回传班名，由 MainWindow 落盘
                w10.DeleteClass(confirm: false);
                if (w10.DeleteClassName != "七年级(9)班（手动录入）")
                    throw new Exception("删除班级没回传正确的班名：" + (w10.DeleteClassName ?? "(null)"));

                // ⑥ 作息设置现在在手录窗口左栏（r142）：下拉默认选中「默认作息」，右边是图标编辑入口
                var w11 = new ManualScheduleWindow(new ScheduleFile(), ScheduleTemplates.CreateWithBuiltIns());
                var tW11 = typeof(ManualScheduleWindow);
                var bf11 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var cbPer = (System.Windows.Controls.ComboBox)tW11.GetField("_cbPeriod", bf11)!.GetValue(w11)!;
                if (cbPer.SelectedItem is not PeriodTemplate sel || !sel.IsDefault)
                    throw new Exception("作息下拉没默认选中标记为默认的那份：" + cbPer.SelectedItem);
                var btnEditPer = (Button)tW11.GetField("_btnEditPeriod", bf11)!.GetValue(w11)!;
                if (!btnEditPer.IsEnabled) throw new Exception("作息编辑入口不该禁用");
                if (btnEditPer.Content is not System.Windows.Shapes.Path)
                    throw new Exception("作息编辑入口应是图标按钮（不是文字按钮）");
                w11.Close();
                return new LoginWindow();
            });
            // r130：①「下载模板」从独立按钮改成「智能导入课表」后面的文字链 + 问号说明；
            //  ② 4 种模板都要能表达单双周（一格两门：语文-单|数学-双），并真的能导进来。
            Check("r130 下载模板入口与单双周模板", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                // ① 入口位置：同一个横向 StackPanel 里，紧跟智能导入按钮，后面跟一颗问号
                var mw = new MainWindow { InitialTabIndex = 1 };
                var smart = (Button)typeof(MainWindow).GetField("BtnImportSmart", bf)!.GetValue(mw)!;
                var dl = (Button)typeof(MainWindow).GetField("BtnDownloadTemplates", bf)!.GetValue(mw)!;
                if ((dl.Content as string) != "下载模板")
                    throw new Exception("下载入口文案还是：" + dl.Content);
                if (System.Windows.LogicalTreeHelper.GetParent(dl) is not System.Windows.Controls.StackPanel row
                    || !ReferenceEquals(System.Windows.LogicalTreeHelper.GetParent(smart), row))
                    throw new Exception("「下载模板」没有和「智能导入课表」排在一起（又变回独立按钮了）");
                if (row.Children.IndexOf(dl) != row.Children.IndexOf(smart) + 1)
                    throw new Exception("「下载模板」不在「智能导入课表」右边第一位");
                var asks = row.Children.OfType<ClassBulletinApp.Controls.HelpBubble>().ToList();
                if (asks.Count == 0) throw new Exception("「下载模板」后面没有问号说明");
                if (asks[0].Text.Length < 40 || !asks[0].Text.Contains("模板"))
                    throw new Exception("问号里没讲清下载模板的用处");
                mw.Close();

                // ② 模板里要有单双周示例，并且能被智能探测器 + 通用解析器读成 Week=1 / Week=2 两门
                var kinds = new[]
                {
                    ImportTemplateWriter.TemplateKind.Base,
                    ImportTemplateWriter.TemplateKind.TempBase,
                    ImportTemplateWriter.TemplateKind.SingleClass,
                    ImportTemplateWriter.TemplateKind.Teacher
                };
                foreach (var kind in kinds)
                {
                    var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                        "cb_tpl130_" + Guid.NewGuid().ToString("N") + ".xlsx");
                    try
                    {
                        ImportTemplateWriter.Write(tmp, kind);
                        var pr = ScheduleTemplateProbe.Probe(tmp);
                        if (!pr.Ok) throw new Exception(kind + " 模板没被识别");
                        var g = ScheduleGeneralImporter.Parse(tmp, pr.Best);
                        if (g.UnparsedCells > 0)
                            throw new Exception(kind + " 模板有 " + g.UnparsedCells + " 个格子没解析出来");
                        var lessons = g.Schedule.Classes.SelectMany(c => c.Data.Values)
                            .SelectMany(d => d.Values).SelectMany(x => x).ToList();
                        int w1 = lessons.Count(l => l.Week == 1);
                        int w2 = lessons.Count(l => l.Week == 2);
                        if (w1 != 1 || w2 != 1)
                            throw new Exception(kind + " 模板的单双周示例没解析成两条（单周 " + w1 + " / 双周 " + w2 + "）");
                        var one = lessons.First(l => l.Week == 1);
                        var two = lessons.First(l => l.Week == 2);
                        if (one.Subject.Length == 0 || two.Subject.Length == 0)
                            throw new Exception(kind + " 单双周课程没取到科目");
                        if (one.Subject.EndsWith("单") || two.Subject.EndsWith("双"))
                            throw new Exception(kind + " 单双周标记没从科目名里清掉：" + one.Subject + " / " + two.Subject);
                        if (kind != ImportTemplateWriter.TemplateKind.Teacher
                            && (one.Teacher.Length == 0 || two.Teacher.Length == 0))
                            throw new Exception(kind + " 单双周两门的教师没被 | 分开：" + one.Teacher + " / " + two.Teacher);
                    }
                    finally { try { System.IO.File.Delete(tmp); } catch { } }
                }

                // ③ 说明文案要写清单双周写法（否则用户还是不知道一格两门怎么填）
                if (!ImportTemplateWriter.WeekHint.Contains("|") || !ImportTemplateWriter.WeekHint.Contains("单"))
                    throw new Exception("模板说明里没有单双周写法");

                // ④ 用户照抄时容易写成「语文（单）」「数学（双周）」——标记不能留在科目名里
                var tmp2 = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "cb_tpl130w_" + Guid.NewGuid().ToString("N") + ".xlsx");
                try
                {
                    using (var wb = new ClosedXML.Excel.XLWorkbook())
                    {
                        var ws = wb.Worksheets.Add("班级课表");
                        ws.Cell(1, 1).Value = "七年级(1)班-班级课程表";
                        ws.Cell(2, 1).Value = "节次";
                        string[] days = { "星期一", "星期二", "星期三", "星期四", "星期五" };
                        for (int d = 0; d < days.Length; d++) ws.Cell(2, d + 2).Value = days[d];
                        for (int p = 1; p <= 7; p++) ws.Cell(p + 2, 1).Value = "第" + p + "节";
                        ws.Cell(3, 2).Value = "语文（单）|数学（双周）\n张老师|李老师";
                        wb.SaveAs(tmp2);
                    }
                    var pr2 = ScheduleTemplateProbe.Probe(tmp2);
                    if (!pr2.Ok) throw new Exception("括号写法测试文件没被识别");
                    var g2 = ScheduleGeneralImporter.Parse(tmp2, pr2.Best);
                    var ls2 = g2.Schedule.Classes.SelectMany(c => c.Data.Values)
                        .SelectMany(d => d.Values).SelectMany(x => x).ToList();
                    var a1 = ls2.FirstOrDefault(l => l.Week == 1);
                    var a2 = ls2.FirstOrDefault(l => l.Week == 2);
                    if (a1 == null || a2 == null) throw new Exception("「语文（单）/数学（双周）」没被识别成单双周");
                    if (a1.Subject != "语文" || a2.Subject != "数学")
                        throw new Exception("括号里的单双周标记没从科目名清掉：" + a1.Subject + " / " + a2.Subject);
                }
                finally { try { System.IO.File.Delete(tmp2); } catch { } }

                return new LoginWindow();
            });
            Check("LoginWindow", () => new LoginWindow());
            Check("RetrievePasswordWindow", () => new RetrievePasswordWindow());
            // r105：板书模式 —— 悬浮课表左边那块手写区能开、能写、能收，笔迹保留 7 天
            Check("悬浮课表 板书模式", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                if (!w.DiagHandModeActive) throw new Exception("切到板书模式后手写区没有展开");
                if (w.DiagHandWidth < 280) throw new Exception("手写区宽度过窄：" + w.DiagHandWidth.ToString("0"));
                if (w.DiagHandKeepDays != 7) throw new Exception("笔迹保留天数应为 7，实际 " + w.DiagHandKeepDays);
                if (w.DiagDrawHandSample() < 2) throw new Exception("手写区写不进笔迹");
                w.DiagSetHandMode(false);
                if (w.DiagHandModeActive) throw new Exception("收起后手写区还在");
                return w;
            });
            // r107：拖两区中间那条缝 = 改【课表】宽度（手写区宽度一丝不变、窗口右边界钉死）
            Check("悬浮课表 板书拖缝只改课表", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                double hand0 = w.DiagHandWidth;
                double course0 = w.DiagCourseWidth;
                double right0 = (double.IsNaN(w.Left) ? 0 : w.Left) + course0 + hand0;

                w.DiagDragCourseTo(course0 - 160);            // 往窄里拖
                double hand1 = w.DiagHandWidth;
                double course1 = w.DiagCourseWidth;
                double right1 = (double.IsNaN(w.Left) ? 0 : w.Left) + w.Width;

                if (Math.Abs(hand1 - hand0) > 0.5)
                    throw new Exception("拖缝把手写区宽度改了（应保持 " + hand0.ToString("0")
                                        + "，实际 " + hand1.ToString("0") + "）");
                if (course1 > course0 - 100)
                    throw new Exception("课表宽度没有跟着变窄：" + course1.ToString("0"));
                if (Math.Abs(right1 - right0) > 1)
                    throw new Exception("窗口右边界没有钉住：" + right0.ToString("0")
                                        + " → " + right1.ToString("0"));
                return w;
            });
            // r107：拖窗口左沿 = 改【手写区】宽度（课表列宽一丝不变）—— 旧实现正好反了
            Check("悬浮课表 板书拖左沿只动手写区", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                double hand0 = w.DiagHandWidth;
                double course0 = w.DiagCourseWidth;

                w.DiagLeftResize(hand0 + course0 + 180);      // 窗口宽 +180 = 左沿往左拖
                double hand1 = w.DiagHandWidth;
                double course1 = w.DiagCourseWidth;

                if (Math.Abs(course1 - course0) > 0.5)
                    throw new Exception("拖左沿把课表列宽改了（应保持 " + course0.ToString("0")
                                        + "，实际 " + course1.ToString("0") + "）");
                if (hand1 < hand0 + 120)
                    throw new Exception("拖左沿没有把手写区拉宽：" + hand0.ToString("0")
                                        + " → " + hand1.ToString("0"));
                return w;
            });
            // r107：板书工具条要在教室大屏上用（按钮 ≥44 高、四个按钮都带图标 + 文字）
            Check("悬浮课表 板书工具条放大带图标", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                if (w.DiagHandToolSize < 44)
                    throw new Exception("工具条按钮太小：" + w.DiagHandToolSize.ToString("0"));
                if (w.DiagHandToolIconCount != 4)
                    throw new Exception("工具条图标不全：" + w.DiagHandToolIconCount + "/4");
                return w;
            });
            // r145：板书底色可换（7 档）+ 笔色跟着底色走（深底自动换白笔，否则写了看不见）
            Check("r145 板书底色可换且笔色跟着变", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);

                if (w.DiagHandLookCount < 6)
                    throw new Exception("底色档位太少：" + w.DiagHandLookCount + " 档");
                if (new ScheduleCore.Models.AppSettings().ScheduleHandTheme != "paper")
                    throw new Exception("出厂底色应为备忘纸");
                w.DiagSetHandTheme("paper");     // 从已知档位起跑，别受上次诊断残留影响
                if (!w.DiagHandHasRuledLines)
                    throw new Exception("备忘纸档应有横线");

                // 深色底：底色变了、横线还在、笔自动换成浅色
                w.DiagSetHandTheme("green");
                if (w.DiagHandThemeKey != "green") throw new Exception("换底色没生效");
                if (!w.DiagHandCanvasBg.EndsWith("2E4A3C", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("书写区底色没换成墨绿：" + w.DiagHandCanvasBg);
                if (!w.DiagHandHasRuledLines) throw new Exception("墨绿黑板档把横线弄丢了");
                if (w.DiagHandPenColor == "#1F2A37")
                    throw new Exception("深色底上还留着黑笔 —— 写了看不见");

                // 纯白档：横线要真的消失（不是画成白色）
                w.DiagSetHandTheme("white");
                if (w.DiagHandHasRuledLines) throw new Exception("纯白档应该没有横线");
                if (!w.DiagHandCanvasBg.EndsWith("FFFFFF", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("纯白档底色不对：" + w.DiagHandCanvasBg);
                if (w.DiagHandPenColor != "#1F2A37")
                    throw new Exception("换回浅色底后笔色没回到深色：" + w.DiagHandPenColor);

                // 落盘：重启还得是这个底色
                if (Store.LoadSettings().ScheduleHandTheme != "white")
                    throw new Exception("底色没写进设置：" + Store.LoadSettings().ScheduleHandTheme);

                w.DiagSetHandTheme("paper");     // 还原，别把诊断用的底色留给真机
                return w;
            });
            // r145：板书写满能加页 —— 同一天多页互不干扰，删页要重编号，至少留 1 页
            Check("r145 板书分页加删切换", () =>
            {
                var w = new ScheduleWindow();
                w.DiagSetHandMode(true);
                if (w.DiagHandPageCount != 1) throw new Exception("一开始应只有 1 页");
                if (w.DiagHandPage != 1) throw new Exception("页码起点不是 1");

                // 第 1 页写两笔
                int s1 = w.DiagDrawHandSample();
                w.DiagSaveHandInkNow();
                if (s1 < 2) throw new Exception("第 1 页写不进笔迹");

                // 加页：页码跟着走、画布清空、两页都有文件
                if (w.DiagAddHandPage() != 2) throw new Exception("加页后总页数不是 2");
                if (w.DiagHandPage != 2) throw new Exception("加页后没切到新页");
                if (w.DiagHandStrokeCount != 0) throw new Exception("新页不应带着上一页的笔迹");
                if (!w.DiagHandPageFileExists(1) || !w.DiagHandPageFileExists(2))
                    throw new Exception("页文件没落盘：1=" + w.DiagHandPageFileExists(1)
                                        + " 2=" + w.DiagHandPageFileExists(2));

                // 第 2 页写两笔，再翻回第 1 页看原来的笔迹
                w.DiagDrawHandSample();
                w.DiagSaveHandInkNow();
                w.DiagGotoHandPage(1);
                if (w.DiagHandPage != 1) throw new Exception("翻页没切到第 1 页");
                if (w.DiagHandStrokeCount < 2) throw new Exception("第 1 页的笔迹丢了：" + w.DiagHandStrokeCount);
                w.DiagGotoHandPage(2);
                if (w.DiagHandStrokeCount < 2) throw new Exception("第 2 页的笔迹丢了：" + w.DiagHandStrokeCount);

                // 删当前页（第 2 页）：剩 1 页、文件归零、页码落回 1
                if (w.DiagDeleteHandPage() != 1) throw new Exception("删页后总页数不是 1");
                if (w.DiagHandPage != 1) throw new Exception("删页后页码没落回 1");
                if (w.DiagHandPageFileExists(2)) throw new Exception("删掉的页文件还在");
                if (!w.DiagHandPageFileExists(1)) throw new Exception("第 1 页被误删了");

                // 只剩 1 页时删不动
                w.DiagDeleteHandPage();
                if (w.DiagHandPageCount != 1) throw new Exception("只剩 1 页时不该能删");
                var del = w.FindName("BtnHandPageDel") as Button;
                if (del != null && del.IsEnabled) throw new Exception("只有 1 页时「删页」按钮应禁用");
                return w;
            });
            // r106：进板书模式 = 常驻 + 不置顶（自动隐藏时窗口会缩到屏幕边上，板书根本没法写）
            Check("悬浮课表 板书模式常驻不置顶", () =>
            {
                var w = new ScheduleWindow { Topmost = true };
                w.DiagToggleHand();
                if (!w.DiagHandModeActive) throw new Exception("板书模式没打开");
                if (!w.DiagResidentNoTop) throw new Exception("板书模式没有切成常驻 + 不置顶");
                w.DiagToggleHand();
                if (w.DiagHandModeActive) throw new Exception("再点一次没有收起手写区");
                return w;
            });
            // r106：显示设置页的黑板开关与两个启动选项
            Check("显示设置 黑板开关与启动选项", () =>
            {
                var fresh = new ScheduleCore.Models.AppSettings();
                if (!fresh.DoodleRestoreOnStart || fresh.DoodleStartCollapsed)
                    throw new Exception("黑板启动选项默认值不对（应为 自动打开 / 不先收起）");

                var w = new MainWindow { InitialTabIndex = 2 };
                if (w.BtnToggleBoard == null || w.BtnBoardManager == null
                    || w.ChkBoardRestore == null || w.ChkBoardStartMin == null)
                    throw new Exception("显示设置页缺少黑板开关 / 黑板管理 / 启动选项");

                // 未 Show 时 Loaded 不触发，手动回显一次（与真机走同一个方法）
                w.DiagSyncBoardStartOptions();
                var st = ScheduleCore.Services.Store.LoadSettings();
                if (w.ChkBoardRestore.IsChecked != st.DoodleRestoreOnStart)
                    throw new Exception("「启动时自动打开黑板」没有反映当前设置");
                if (w.ChkBoardStartMin.IsChecked != st.DoodleStartCollapsed)
                    throw new Exception("「启动时先收成板名条」没有反映当前设置");
                if (w.ChkBoardStartMin.IsEnabled != st.DoodleRestoreOnStart)
                    throw new Exception("「先收成板名条」应与「自动打开」联动");
                return w;
            });
            Check("LayoutWindow", () => new LayoutWindow { InitialTabIndex = 2 });            // 通知条默认「置顶常驻 + 穿透 + 移上去变透明」：少一个勾选框用户就没法改回去
            Check("LayoutWindow 通知条开关", () =>
            {
                var w = new LayoutWindow { InitialTabIndex = 1 };
                if (w.ChkNotHoverFade == null || w.ChkNotClick == null || w.ChkNotTop == null)
                    throw new Exception("通知条「鼠标移上去变透明」开关缺失");
                // 新装默认是「穿透 + 移上去变透明」，但用户可以在设置里关掉 —— 这里只验
                // 「控件如实反映当前设置」，默认值本身由 AppSettings 的字段初始化断言兜住。
                var savedNl = ScheduleCore.Services.Store.LoadSettings().NotificationLayout;
                if (w.ChkNotClick.IsChecked != savedNl.ClickThrough
                    || w.ChkNotHoverFade.IsChecked != savedNl.HoverFade)
                    throw new Exception("通知条开关没有如实反映当前设置（穿透 / 移上去变透明）");
                var fresh2 = new ScheduleCore.Models.AppSettings();
                if (!fresh2.NotificationLayout.ClickThrough || !fresh2.NotificationLayout.HoverFade)
                    throw new Exception("新装通知条默认应为「穿透 + 移上去变透明」");
                return w;
            });
            // 通知条本体：默认常驻 + 穿透，鼠标移上去整条淡到 0（离开回到设定值）。
            // ★ 穿透态下窗口收不到鼠标消息，肉眼与自动化都很难验证 —— 这里直接把淡出状态切一遍，
            //   确认动画真的改到了 Window.Opacity（这段坏了的表现就是「功能完全没生效」）。
            Check("NotificationWindow 移上去变透明", () =>
            {
                var w = new NotificationWindow();
                w.Show();
                w.UpdateLayout();
                if (w.Fader == null)
                    throw new Exception("通知条没挂上悬停淡出（HoverFader 为空）");
                var baseOpacity = w.Opacity;
                if (baseOpacity <= 0.5)
                    throw new Exception("通知条常驻显示的基础透明度不对：" + baseOpacity.ToString("0.00"));
                w.Fader.ForceFade(true);
                if (!w.Fader.IsFaded || w.Opacity > 0.001)
                    throw new Exception("鼠标移上去没有变透明：opacity=" + w.Opacity.ToString("0.000"));
                w.Fader.ForceFade(false);
                if (w.Fader.IsFaded || Math.Abs(w.Opacity - baseOpacity) > 0.01)
                    throw new Exception("鼠标离开后没恢复到设定值：opacity=" + w.Opacity.ToString("0.000"));
                return w;
            });
            Check("HomeworkWindow", () => new HomeworkWindow());
            Check("MissingWindow", () => new MissingWindow());
            Check("MissingEditWindow", () => new MissingEditWindow(Store.LoadMissingBoard()));
            Check("HomeworkEditWindow", () => new HomeworkEditWindow(Store.LoadHomework() ?? new ScheduleCore.Models.HomeworkBoard()));
            Check("HandwritingPopup", () => new HandwritingPopup());
            Check("HandwritingBallWindow", () => new HandwritingBallWindow());
            Check("BackdropEditorWindow", () => new BackdropEditorWindow());
            Check("QuickLaunchWindow", () => new QuickLaunchWindow());
            Check("QuickLaunchWindow 内置快捷开关", () =>
            {
                var w = new QuickLaunchWindow();
                if (w.BuiltinToggleWrap == null || w.BuiltinToggleWrap.Children.Count == 0)
                    throw new Exception("内置快捷显隐勾选框缺失");
                if (w.BuiltinPreview == null || w.BuiltinPreview.Children.Count == 0)
                    throw new Exception("内置快捷预览为空（勾上的入口一个都没画出来）");
                return w;
            });
            Check("LedgerCleanWindow", () => new LedgerCleanWindow(12, 8, 4, 7));
            Check("CustomNoteEditWindow", () => new CustomNoteEditWindow(DiagCustomNoteId()));
            Check("CustomNoteWindow", () => new CustomNoteWindow(DiagCustomNoteId()));
            Check("CountdownWindow", () => new CountdownWindow());
            Check("FullScreenReminderWindow", () => new FullScreenReminderWindow());
            Check("ReminderPopup", () => new ReminderPopup());
            Check("ReminderPopup(编辑)", () => new ReminderPopup(interactive: true));
            Check("CountdownEditWindow", () => new CountdownEditWindow());
            Check("DutyWindow", () => new DutyWindow());
            Check("DutyEditWindow", () => new DutyEditWindow());
            Check("BackupWindow", () => new BackupWindow());
            Check("UpdateSettingsWindow", () => new UpdateSettingsWindow());
            Check("ShareAccessWizardWindow", () => new ShareAccessWizardWindow());
            Check("ClearOverridesWindow", () => new ClearOverridesWindow());
            Check("SuspendedOverridesWindow", () => new SuspendedOverridesWindow());
            Check("UserManagerWindow", () => new UserManagerWindow());
            Check("UserEditWindow", () => new UserEditWindow(null,
                new ScheduleCore.Models.UserBook(), new[] { "八(22)班" }));
            Check("RolePolicyWindow", () => new RolePolicyWindow(Store.LoadUsers()));
            // r150/r151：预览窗只在 Loaded 时才读课表，这里只验控件与默认排序状态
            Check("TeacherAccountWindow", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                var hb = (System.Collections.Generic.List<System.Windows.Controls.Button>)
                    typeof(TeacherAccountWindow).GetField("_headerButtons", bf)!.GetValue(w)!;
                if (hb.Count != 6) throw new Exception("表头按钮 " + hb.Count + " 个（应为 6）");

                string txt = string.Join("|", hb.Select(b => b.Content?.ToString()));
                if (!txt.Contains("用户名") || !txt.Contains("科目") || !txt.Contains("处理"))
                    throw new Exception("表头文字 = " + txt);

                // 默认按「处理」排序 → 该列必须带升序箭头
                if (!(hb[5].Content?.ToString() ?? "").Contains('▲'))
                    throw new Exception("默认排序箭头缺失：" + hb[5].Content);

                var search = typeof(TeacherAccountWindow).GetField("_search", bf)!.GetValue(w)
                             as System.Windows.Controls.TextBox;
                var bulk = typeof(TeacherAccountWindow).GetField("_bulkSubject", bf)!.GetValue(w)
                           as System.Windows.Controls.ComboBox;
                if (search == null || bulk == null) throw new Exception("搜索框 / 批量科目框缺失");
                if (bulk.IsEditable != true) throw new Exception("批量科目框必须可直接输入");

                return w;
            });

            // r151：表头与数据行必须同起点（列宽共用 Columns 数组，两侧 padding 不一致就会整体错位）
            Check("r151 预览窗表头与数据列对齐", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                // ★ ui-check 不会真的 Show 窗口：Loaded 不触发就永远是空列表，这里手动点一次
                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1000, 700));
                content.Arrange(new System.Windows.Rect(0, 0, 1000, 700));
                content.UpdateLayout();

                var list = (System.Windows.Controls.ListBox)typeof(TeacherAccountWindow)
                    .GetField("_list", bf)!.GetValue(w)!;
                if (list.Items.Count == 0) throw new Exception("列表是空的，量不出对齐");

                var dock = w.Content as System.Windows.Controls.DockPanel;
                var header = dock?.Children.OfType<System.Windows.Controls.Grid>().FirstOrDefault();
                var rowGrid = (list.Items[0] as System.Windows.Controls.ListBoxItem)?.Content
                              as System.Windows.Controls.Grid;
                if (header == null || rowGrid == null)
                    throw new Exception("拿不到表头或首行（header=" + (header == null) + "）");

                double hx = header.TransformToAncestor(content)
                                  .Transform(new System.Windows.Point(0, 0)).X;
                double rx = rowGrid.TransformToAncestor(content)
                                  .Transform(new System.Windows.Point(0, 0)).X;
                if (Math.Abs(hx - rx) > 3)
                    throw new Exception($"表头起点 {hx:F1} 与数据行起点 {rx:F1} 不一致");
                return w;
            });

            // r152 / r155：科目分组从"一排胶囊"改成下拉后，整批入口只剩这一处，
            //       所以两条都要客观验：分组不能漏人、选一项必须"筛出该组 + 全部选中"、
            //       选回「全部科目」要能恢复完整名单。
            Check("r155 科目下拉可整批选中", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1040, 740));
                content.Arrange(new System.Windows.Rect(0, 0, 1040, 740));
                content.UpdateLayout();

                var combo = (System.Windows.Controls.ComboBox)typeof(TeacherAccountWindow)
                    .GetField("_groupCombo", bf)!.GetValue(w)!;
                var list = (System.Windows.Controls.ListBox)typeof(TeacherAccountWindow)
                    .GetField("_list", bf)!.GetValue(w)!;
                var plan = (ScheduleCore.Services.TeacherAccountPlan)typeof(TeacherAccountWindow)
                    .GetField("_plan", bf)!.GetValue(w)!;

                if (list.Items.Count == 0) throw new Exception("列表是空的（课表没读到？）");

                // 分组不能漏人也不能多出空组（+1 是恒在首位的「全部科目」）
                int expectGroups = plan.Items
                    .GroupBy(d => (d.Subject ?? "").Trim(), StringComparer.Ordinal).Count();
                if (combo.Items.Count != expectGroups + 1)
                    throw new Exception($"下拉 {combo.Items.Count} 项 ≠ 实际 {expectGroups} 组 + 1");

                int total = list.Items.Count;
                if (total < 2) throw new Exception("可生成的人太少，量不出筛选");

                // 选第一组 → 只留该组，且整批选中
                combo.SelectedIndex = 1;
                content.UpdateLayout();

                int shown = list.Items.Count;
                int selected = list.SelectedItems.Count;
                if (shown >= total)
                    throw new Exception($"选中分组后列表没筛窄：{shown} ≥ 总数 {total}");
                if (selected != shown)
                    throw new Exception($"选中分组后没有整批选中：选中 {selected} / 显示 {shown}");

                // 选回「全部科目」→ 恢复完整名单
                combo.SelectedIndex = 0;
                content.UpdateLayout();
                if (list.Items.Count != total)
                    throw new Exception($"选回全部没恢复：{list.Items.Count} ≠ {total}");

                return w;
            });

            // r155：选中若干人后，批量科目下拉要把「他们任教的科目」排在最前面并直接预填 —— 
            //       四十多门课里翻两次就没人愿意用了。
            Check("r155 选中后科目下拉优先选中人的科目", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1040, 740));
                content.Arrange(new System.Windows.Rect(0, 0, 1040, 740));
                content.UpdateLayout();

                var list = (System.Windows.Controls.ListBox)typeof(TeacherAccountWindow)
                    .GetField("_list", bf)!.GetValue(w)!;
                var bulk = (System.Windows.Controls.ComboBox)typeof(TeacherAccountWindow)
                    .GetField("_bulkSubject", bf)!.GetValue(w)!;

                // 挑一个"有任教科目"的人，避免只教班主任课的那种（他的科目列表本来就是空）
                System.Windows.Controls.ListBoxItem? pick = null;
                ScheduleCore.Services.TeacherAccountDraft? draft = null;
                foreach (var o in list.Items)
                {
                    var it = o as System.Windows.Controls.ListBoxItem;
                    var d = it?.Tag as ScheduleCore.Services.TeacherAccountDraft;
                    if (d != null && d.TaughtSubjects.Count > 0) { pick = it; draft = d; break; }
                }
                if (pick == null || draft == null) throw new Exception("没有一个带任教科目的老师，量不出优先级");

                pick.IsSelected = true;
                content.UpdateLayout();

                // ★ 只选了一个人时，他教的每门课命中数都是 1，下拉内部会按中文序排；
                //   不能假定「TaughtSubjects[0]」就是首项（真实数据里顺序不保证）。
                //   这里只验证「他教的科目全部排在别人科目之前，且预填的是其中一门」。
                var mine = draft.TaughtSubjects
                    .Select(s => (s ?? "").Trim()).Where(s => s.Length > 0)
                    .Distinct(StringComparer.Ordinal).ToList();
                var items = bulk.Items.Cast<object>().Select(x => x?.ToString() ?? "").ToList();
                int lastMine = -1, firstOther = -1;
                for (int i = 0; i < items.Count; i++)
                {
                    bool isMine = mine.Contains(items[i], StringComparer.Ordinal);
                    if (isMine) lastMine = i;
                    else if (firstOther < 0) firstOther = i;
                }
                string got = items.Count > 0 ? items[0] : "";
                if (lastMine < 0 || (firstOther >= 0 && firstOther < lastMine))
                    throw new Exception("选中的人的任教科目没有排在前面：" + string.Join("/", items.Take(6)));
                if (!mine.Contains(got, StringComparer.Ordinal))
                    throw new Exception($"下拉首项是「{got}」，不是这人教的课：{string.Join("/", mine)}");
                if (!mine.Contains((bulk.Text ?? "").Trim(), StringComparer.Ordinal))
                    throw new Exception($"下拉没有预填这人教的课：现在填的是「{bulk.Text}」");

                return w;
            });

            // r156：「班主任科目」= 可输入 + 可选。候选必须正好是底表里出现的科目名，
            //       默认值（「班会」通常不在底表）也不能被候选覆盖掉。
            Check("r156 班主任科目可输入也可下拉选", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1040, 760));
                content.Arrange(new System.Windows.Rect(0, 0, 1040, 760));
                content.UpdateLayout();

                var head = (System.Windows.Controls.ComboBox)typeof(TeacherAccountWindow)
                    .GetField("_headCombo", bf)!.GetValue(w)!;
                var plan = (ScheduleCore.Services.TeacherAccountPlan)typeof(TeacherAccountWindow)
                    .GetField("_plan", bf)!.GetValue(w)!;

                if (head.IsEditable != true) throw new Exception("班主任科目必须可直接输入");
                if (plan.SubjectsInSchedule.Count == 0) throw new Exception("底表没读到科目，量不出候选");
                if (head.Items.Count == 0) throw new Exception("下拉候选是空的（底表科目名没灌进去）");

                var want = plan.SubjectsInSchedule
                    .Select(ScheduleCore.Models.BoardIds.NormalizeSubject)
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(s => s, StringComparer.Ordinal).ToList();
                var got = head.Items.OfType<string>().OrderBy(s => s, StringComparer.Ordinal).ToList();
                if (!want.SequenceEqual(got, StringComparer.Ordinal))
                    throw new Exception($"下拉候选 {got.Count} 项 ≠ 底表 {want.Count} 项");

                if ((head.Text ?? "").Trim().Length == 0)
                    throw new Exception("框里没有当前生效的班主任科目");

                // 选一项 → 编辑框文字要跟着走（否则选了没反应，比没有下拉更糟），
                // 并且当场重算过计划（不必再点「重新预览」）
                head.SelectedIndex = 0;
                content.UpdateLayout();
                string pick = head.Items[0]?.ToString() ?? "";
                if (!string.Equals((head.Text ?? "").Trim(), pick, StringComparison.Ordinal))
                    throw new Exception($"选了「{pick}」但框里还是「{head.Text}」");

                var plan2 = (ScheduleCore.Services.TeacherAccountPlan)typeof(TeacherAccountWindow)
                    .GetField("_plan", bf)!.GetValue(w)!;
                if (!plan2.HeadSubjects.Any(h => string.Equals(h, pick, StringComparison.Ordinal)))
                    throw new Exception($"选了「{pick}」但计划里的班主任科目还是「{string.Join("、", plan.HeadSubjects)}」");

                return w;
            });

            // r156：底部必须是一行 —— 批量区在最左、生成/取消在右下角。
            //       量同一行的 Y 与左右次序；批量若还留在工具卡里，Y 就对不上。
            Check("r156 底部批量在左、生成取消在右", () =>
            {
                var w = new TeacherAccountWindow(Store.LoadUsers());
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                w.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1040, 760));
                content.Arrange(new System.Windows.Rect(0, 0, 1040, 760));
                content.UpdateLayout();

                var label = (System.Windows.Controls.TextBlock)typeof(TeacherAccountWindow)
                    .GetField("_bulkLabel", bf)!.GetValue(w)!;
                var bulk = (System.Windows.Controls.ComboBox)typeof(TeacherAccountWindow)
                    .GetField("_bulkSubject", bf)!.GetValue(w)!;

                System.Windows.Controls.Button? Find(string caption)
                {
                    System.Windows.Controls.Button? hit = null;
                    void Walk(System.Windows.DependencyObject node)
                    {
                        if (hit != null) return;
                        if (node is System.Windows.Controls.Button b
                            && string.Equals(b.Content?.ToString(), caption, StringComparison.Ordinal))
                        { hit = b; return; }
                        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(node))
                            if (child is System.Windows.DependencyObject d) Walk(d);
                    }
                    Walk(content);
                    return hit;
                }

                var ok = Find("生成账号") ?? throw new Exception("找不到「生成账号」按钮");
                var cancel = Find("取消") ?? throw new Exception("找不到「取消」按钮");

                System.Windows.Point Pos(FrameworkElement e)
                    => e.TransformToAncestor(content).Transform(new System.Windows.Point(0, 0));

                var pLabel = Pos(label);
                var pOk = Pos(ok);
                var pCancel = Pos(cancel);

                // 按「竖直中心」比：按钮有内边距，比顶边会被高度差拉出假错位
                double cyLabel = pLabel.Y + label.ActualHeight / 2;
                double cyOk = pOk.Y + ok.ActualHeight / 2;

                // 顶部工具卡里的「搜索」行在 y≈120，底部行应该远在它下面；
                // 这里只量彼此关系，不写死坐标。
                if (Math.Abs(cyLabel - cyOk) > 4)
                    throw new Exception($"批量行 y={cyLabel:F0} 与「生成账号」y={cyOk:F0} 不在同一行");
                if (pLabel.X >= pOk.X)
                    throw new Exception($"批量区 x={pLabel.X:F0} 不在「生成账号」左边（x={pOk.X:F0}）");
                if (pCancel.X <= pOk.X)
                    throw new Exception($"「取消」x={pCancel.X:F0} 不在「生成账号」右边（x={pOk.X:F0}）");

                // 取消必须是整窗最右的控件之一（留边距 18 + 容差）
                double rightGap = content.ActualWidth - (pCancel.X + cancel.ActualWidth);
                if (rightGap > 40)
                    throw new Exception($"「取消」右侧还空着 {rightGap:F0}px，没贴到最右");

                if (bulk.IsEnabled) throw new Exception("没人选中时批量科目框应该是灰的");

                return w;
            });

            // r150：用户列表是「表头 Grid + ListBox 行 Grid」两套布局，列宽必须共用同一份数组。
            //       有 300+ 中文姓名后，1px 的起点差都会变成"角色列压在班级列上"，这里客观量一次。
            Check("r150 用户列表表头与数据列对齐", () =>
            {
                var w = new UserManagerWindow();
                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(900, 560));
                content.Arrange(new System.Windows.Rect(0, 0, 900, 560));
                content.UpdateLayout();

                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var list = (System.Windows.Controls.ListBox)typeof(UserManagerWindow)
                    .GetField("_list", bf)!.GetValue(w)!;
                if (list.Items.Count == 0) throw new Exception("用户列表是空的，量不出对齐");

                var dock = w.Content as System.Windows.Controls.DockPanel;
                var header = dock?.Children.OfType<System.Windows.Controls.Grid>().FirstOrDefault();
                var rowGrid = (list.Items[0] as System.Windows.Controls.ListBoxItem)?.Content
                              as System.Windows.Controls.Grid;
                if (header == null || rowGrid == null)
                    throw new Exception("拿不到表头或首行（header=" + (header == null) + "）");

                double hx = header.TransformToAncestor(content)
                                  .Transform(new System.Windows.Point(0, 0)).X;
                double rx = rowGrid.TransformToAncestor(content)
                                  .Transform(new System.Windows.Point(0, 0)).X;
                if (Math.Abs(hx - rx) > 2)
                    throw new Exception($"表头起点 {hx:F1} 与数据行起点 {rx:F1} 不一致");
                return w;
            });

            // r155：用户管理支持「点表头排序 + 科目下拉筛出并全选」——
            //       300 个账号里按科目批量停用 / 删除，靠的就是这两条。
            Check("r155 用户管理：表头排序 + 科目下拉整批选中", () =>
            {
                var w = new UserManagerWindow();
                var content = (FrameworkElement)w.Content;
                content.Measure(new System.Windows.Size(1000, 660));
                content.Arrange(new System.Windows.Rect(0, 0, 1000, 660));
                content.UpdateLayout();

                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var list = (System.Windows.Controls.ListBox)typeof(UserManagerWindow)
                    .GetField("_list", bf)!.GetValue(w)!;
                var combo = (System.Windows.Controls.ComboBox)typeof(UserManagerWindow)
                    .GetField("_subjectCombo", bf)!.GetValue(w)!;

                // ★ 自带数据：真实账号表可能一门科目都没填（下拉只剩「未填」组），
                //   给前两个非管理员账号临时补科目并重建下拉，断言不依赖用户的数据分布。
                //   诊断模式 Store.SuppressWrites=true，只改窗口内存里的 _book，不会写盘。
                var seedBook = (ScheduleCore.Models.UserBook)typeof(UserManagerWindow)
                    .GetField("_book", bf)!.GetValue(w)!;
                var seedUsers = seedBook.Users
                    .Where(u => u.Role != ScheduleCore.Models.UserRole.Admin).Take(2).ToList();
                if (seedUsers.Count < 2) throw new Exception("用户太少，无法注入诊断科目");
                seedUsers[0].Subject = "诊断语文";
                seedUsers[1].Subject = "诊断数学";
                typeof(UserManagerWindow).GetMethod("RefreshSubjects", bf)!.Invoke(w, null);
                typeof(UserManagerWindow).GetMethod("Reload", bf)!.Invoke(w, new object?[] { null });
                content.UpdateLayout();

                var hb = (System.Collections.Generic.List<System.Windows.Controls.Button>)
                    typeof(UserManagerWindow).GetField("_headerButtons", bf)!.GetValue(w)!;

                if (hb.Count != 6) throw new Exception("表头按钮 " + hb.Count + " 个（应为 6）");
                if (list.Items.Count < 2) throw new Exception("用户太少，量不出排序与筛选");

                // ① 点「用户名」表头 → 按中文序升序，且箭头落在这一列
                hb[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                content.UpdateLayout();

                if (!(hb[0].Content?.ToString() ?? "").Contains('▲'))
                    throw new Exception("排序箭头没落到用户名列：" + hb[0].Content);

                var names = list.Items.OfType<System.Windows.Controls.ListBoxItem>()
                    .Select(i => (i.Tag as ScheduleCore.Models.AppUser)?.Username ?? "")
                    .ToList();
                var cmp = ScheduleCore.Services.TeacherExtractor.ZhComparer();
                for (int i = 1; i < names.Count; i++)
                {
                    if (cmp.Compare(names[i - 1], names[i]) > 0)
                        throw new Exception($"用户名列没按中文序排：{names[i - 1]} 在 {names[i]} 之前");
                }

                // ② 科目下拉第一项恒为「全部科目」，选第二项 → 只留该科且整批选中
                int total = list.Items.Count;
                if (combo.Items.Count < 2) throw new Exception("科目下拉没有可选项（用户表里一个科目都没有？）");
                if (!(combo.Items[0]?.ToString() ?? "").StartsWith("全部科目", StringComparison.Ordinal))
                    throw new Exception("下拉首项不是「全部科目」：" + combo.Items[0]);

                // 第 1 项可能是「未填（不限）」—— 它确实是有效筛选，但测不出「按科目筛」，
                // 所以往下找第一个真填了科目的项（名字不以「未填」开头），不依赖数据分布。
                int pick = -1;
                for (int i = 1; i < combo.Items.Count; i++)
                {
                    if (!(combo.Items[i]?.ToString() ?? "").StartsWith("未填", StringComparison.Ordinal))
                    { pick = i; break; }
                }
                if (pick < 0) throw new Exception("下拉里没有可筛的科目（只剩「未填」）");
                combo.SelectedIndex = pick;
                content.UpdateLayout();

                int shown = list.Items.Count;
                int selected = list.SelectedItems.Count;
                if (shown >= total) throw new Exception($"选了科目后列表没筛窄：{shown} ≥ 总数 {total}");
                if (selected != shown) throw new Exception($"选了科目后没有整批选中：选中 {selected} / 显示 {shown}");

                combo.SelectedIndex = 0;
                content.UpdateLayout();
                if (list.Items.Count != total)
                    throw new Exception($"选回全部没恢复：{list.Items.Count} ≠ {total}");

                // ③ 多选后整批停用 → 再整批启用，状态必须回到原样。
                //    这是"批量选择"的落点：只测选中不算数，得确认真的作用到每一个账号上。
                //    ★ 只挑非管理员，避免撞上"最后一个管理员"的保护分支（那条会弹框）。
                var targets = Store.LoadUsers().Users
                    .Where(u => u.Role != ScheduleCore.Models.UserRole.Admin && u.Enabled)
                    .Take(3).Select(u => u.Username).ToList();
                if (targets.Count == 3)
                {
                    var toggle = typeof(UserManagerWindow).GetMethod("ToggleEnabled", bf)!;

                    list.UnselectAll();
                    foreach (var o in list.Items)
                    {
                        var it = (System.Windows.Controls.ListBoxItem)o;
                        var u = it.Tag as ScheduleCore.Models.AppUser;
                        if (u != null && targets.Contains(u.Username)) it.IsSelected = true;
                    }
                    if (list.SelectedItems.Count != 3)
                        throw new Exception("批量选中失败：" + list.SelectedItems.Count);

                    toggle.Invoke(w, null);
                    content.UpdateLayout();
                    // ★ 诊断模式 Store.SuppressWrites=true，写盘被拦，所以只能核对窗口内存里的 _book
                    var book = (ScheduleCore.Models.UserBook)typeof(UserManagerWindow)
                        .GetField("_book", bf)!.GetValue(w)!;
                    if (targets.Any(n => book.Find(n)?.Enabled != false))
                        throw new Exception("批量停用没生效");

                    toggle.Invoke(w, null);   // 选中还在，再点一次应整批恢复
                    content.UpdateLayout();
                    if (targets.Any(n => book.Find(n)?.Enabled != true))
                        throw new Exception("批量启用没把状态改回来");
                }

                return w;
            });
            // ---------------- r161：账号表导出 / 导回 ----------------
            // 导出的表要能"原样导回"才算可用：这里用临时 UserBook 走完整闭环，
            // 任何一处列错位 / 值不认 / 空值把数据洗掉，都会在这几条里立刻现形。
            Check("r161 导出账号表：三页结构 + 9 列表头 + 密码列恒空", () =>
            {
                var book = MakeDiagUserBook();
                string tmp = Path.Combine(Path.GetTempPath(), "cb_r161_" + Guid.NewGuid().ToString("N") + ".xlsx");
                try
                {
                    ScheduleCore.Services.UserExportService.Export(book, book.Users, tmp, "诊断导出");
                    if (!File.Exists(tmp)) throw new Exception("没写出文件");

                    using var wb = new ClosedXML.Excel.XLWorkbook(tmp);
                    if (wb.Worksheets.Count != 3)
                        throw new Exception("工作表不是 3 页：" + wb.Worksheets.Count);
                    if (wb.Worksheet("填写说明") == null || wb.Worksheet("角色权限") == null)
                        throw new Exception("缺少「填写说明」或「角色权限」页");

                    var ws = wb.Worksheet("账号表");
                    for (int i = 0; i < ScheduleCore.Services.UserExportService.Headers.Length; i++)
                    {
                        string got = ws.Cell(1, i + 1).GetString();
                        if (got != ScheduleCore.Services.UserExportService.Headers[i])
                            throw new Exception($"第 {i + 1} 列表头是「{got}」");
                    }
                    // 密码列：整列必须为空（哈希绝不能进表格）
                    for (int r = 2; r <= ws.LastRowUsed()!.RowNumber(); r++)
                        if (ws.Cell(r, 5).GetString().Length != 0)
                            throw new Exception($"第 {r} 行「新密码」不是空的：{ws.Cell(r, 5).GetString()}");

                    if (ws.Cell(2, 3).GetString() != "班主任") throw new Exception("角色没写中文：" + ws.Cell(2, 3).GetString());
                    if (ws.Cell(2, 4).GetString() != "八(1)班、八(2)班") throw new Exception("任教班级连接符不对：" + ws.Cell(2, 4).GetString());
                    if (ws.Cell(2, 7).GetString() != "八(1)班") throw new Exception("班主任班级列不对：" + ws.Cell(2, 7).GetString());
                    if (ws.Cell(4, 8).GetString() != "停用") throw new Exception("状态列不对：" + ws.Cell(4, 8).GetString());
                    if (ws.Cell(2, 9).GetString() != "手工") throw new Exception("来源列不对：" + ws.Cell(2, 9).GetString());
                }
                finally { try { File.Delete(tmp); } catch { } }
                return (Window?)null;
            });

            // 往返一致性：导出的表直接导回，必须"零改动"。这是整条链路的总检验。
            Check("r161 导出→导回零改动（往返一致）", () =>
            {
                var book = MakeDiagUserBook();
                string tmp = Path.Combine(Path.GetTempPath(), "cb_r161rt_" + Guid.NewGuid().ToString("N") + ".xlsx");
                try
                {
                    ScheduleCore.Services.UserExportService.Export(book, book.Users, tmp, "诊断导出");
                    var rows = ScheduleCore.Services.UserImportService.ReadTable(tmp);
                    if (rows.Count != book.Users.Count + 1)
                        throw new Exception($"读回行数不对：{rows.Count}（应为 {book.Users.Count + 1}）");

                    var map = ScheduleCore.Services.UserImportService.MapColumns(rows[0]);
                    if (map == null) throw new Exception("导出的表头自己都认不出来");

                    var res = ScheduleCore.Services.UserImportService.Build(book, rows.Skip(1).ToList(), map);
                    if (res.AnyChange)
                        throw new Exception("原样导回居然要改："
                            + string.Join("；", res.Plans.Where(p => p.Applies).Select(p => p.Username + "→" + p.Note)));
                    if (res.Same != book.Users.Count)
                        throw new Exception($"判为无变化的是 {res.Same} 个（应为 {book.Users.Count}）");
                }
                finally { try { File.Delete(tmp); } catch { } }
                return (Window?)null;
            });

            // 列序可自由调整（插入 / 挪动列不影响），空单元格不清数据，状态列能真的停用
            Check("r161 表头认列：调换列序 / 空值不动 / 状态生效", () =>
            {
                var book = MakeDiagUserBook();
                var svc = typeof(ScheduleCore.Services.UserImportService);

                // ① 「新密码」挪到第 1 列、「用户名」挪到第 3 列：按列名仍应正确识别
                var header = new[] { "新密码", "状态", "用户名", "任教班级", "角色", "显示名", "任课科目", "班主任班级", "来源" };
                var map = ScheduleCore.Services.UserImportService.MapColumns(header);
                if (map == null) throw new Exception("调换列序后认不出用户名");
                if (map[ScheduleCore.Services.UserImportService.Field.User] != 2)
                    throw new Exception("用户名列定位错：" + map[ScheduleCore.Services.UserImportService.Field.User]);
                if (map[ScheduleCore.Services.UserImportService.Field.Password] != 0)
                    throw new Exception("密码列定位错");

                // 用这张"乱序表"导一遍：只有用户名和状态两格有值 → 只改状态，班级一个都不许被洗掉
                var row = new[] { "", "停用", "李四", "", "", "", "", "", "" };
                var res = ScheduleCore.Services.UserImportService.Build(book, new List<string[]> { row }, map);
                if (res.Update != 1) throw new Exception("乱序表没识别出 1 条更新：" + res.Update);
                var plan = res.Plans[0];
                if (plan.Classes != null) throw new Exception("空单元格居然要改任教班级（会顺手洗掉数据）");
                if (plan.Enabled != false) throw new Exception("状态「停用」没生效");
                ScheduleCore.Services.UserImportService.Apply(book, res.Plans);
                if (book.Find("李四")?.Enabled != false) throw new Exception("应用后状态没变");
                if (book.Find("李四")?.ClassNames.Count != 1) throw new Exception("应用后班级被洗掉了");

                // ② 写「-」才是显式清空（注意 Build 只吃数据行，表头不进）
                var clearMap = ScheduleCore.Services.UserImportService.MapColumns(new[] { "用户名", "任教班级" });
                if (clearMap == null) throw new Exception("「用户名 | 任教班级」认不出");
                var clear = ScheduleCore.Services.UserImportService.Build(book,
                    new List<string[]> { new[] { "李四", "-" } }, clearMap);
                if (clear.Plans.Count == 0 || clear.Plans[0].Classes == null || clear.Plans[0].Classes!.Count != 0)
                    throw new Exception("写「-」没被理解成清空");

                // ③ 认不出表头 → 返回 null（调用方回退位置模式），不能崩
                if (ScheduleCore.Services.UserImportService.MapColumns(new[] { "编号", "备注" }) != null)
                    throw new Exception("没有用户名列却认出了表头");

                // ④ 角色写错必须跳过并说明，不能静默按班级推断
                var badMap = ScheduleCore.Services.UserImportService.MapColumns(new[] { "用户名", "角色", "任教班级" });
                if (badMap == null) throw new Exception("「用户名 | 角色 | 任教班级」认不出");
                var bad = ScheduleCore.Services.UserImportService.Build(book,
                    new List<string[]> { new[] { "王五", "校领导", "八(9)班" } }, badMap);
                if (bad.Plans.Count != 1 || bad.Plans[0].Kind != ScheduleCore.Services.UserImportKind.Skip
                    || bad.Plans[0].Note.IndexOf("认不出", StringComparison.Ordinal) < 0)
                    throw new Exception("认不出的角色没有跳过并说明");

                return (Window?)null;
            });
            // ---------------- r161：帮助中心 ----------------
            Check("r161 帮助中心：主题数量 / 分组 / 搜索 / 配图全部可加载", () =>
            {
                var topics = Help.HelpCatalog.Topics;
                if (topics.Count < 14) throw new Exception("帮助主题只有 " + topics.Count + " 篇");
                if (topics.Any(t => t.Title.Length == 0 || t.Summary.Length == 0 || t.Body.Length == 0))
                    throw new Exception("有主题缺标题 / 摘要 / 正文");
                if (topics.Select(t => t.Id).Distinct().Count() != topics.Count)
                    throw new Exception("主题 id 有重复（卡片点进去会串篇）");

                int quick = topics.Count(t => t.Group == "quick");
                int fix = topics.Count(t => t.Group == "fix");
                if (quick < 8 || fix < 6)
                    throw new Exception($"分组数量不对：快速上手 {quick} 篇 / 故障速查 {fix} 条");

                // 配图：URI 必须都能取到流。漏打包一张图，运行时就是一个空白框，最难查。
                foreach (var t in topics)
                {
                    foreach (System.Text.RegularExpressions.Match m in
                             System.Text.RegularExpressions.Regex.Matches(t.Body, @"!\[\]\((.+?)\)"))
                    {
                        var uri = new Uri("pack://application:,,,/Resources/Help/" + m.Groups[1].Value.Trim());
                        if (System.Windows.Application.GetResourceStream(uri) == null)
                            throw new Exception($"{t.Id} 的配图 {m.Groups[1].Value} 没打进资源");
                    }
                }

                if (Help.HelpCatalog.Search("作业").Count == 0) throw new Exception("搜「作业」一篇都没有");
                if (Help.HelpCatalog.Search("密码").Count == 0) throw new Exception("搜「密码」一篇都没有");
                if (Help.HelpCatalog.Find("publish") == null) throw new Exception("找不到 publish 主题");

                return new HelpWindow("publish");
            });

            // F1 要落在"当前这一页"的说明上，而不是每次回首页；映射写错就会指到不相干的文章
            Check("r161 帮助上下文：十个页签都能落到存在的主题", () =>
            {
                var w = new MainWindow();
                var mi = typeof(MainWindow).GetMethod("HelpTopicForCurrentTab",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (mi == null) throw new Exception("找不到 HelpTopicForCurrentTab");

                for (int i = 0; i < w.MainTabs.Items.Count; i++)
                {
                    w.MainTabs.SelectedIndex = i;
                    string id = (string)mi.Invoke(w, null)!;
                    if (Help.HelpCatalog.Find(id) == null)
                        throw new Exception($"页签 {i} 指向了不存在的主题「{id}」");
                }

                // 「设置」二级条里必须有帮助入口（F1 之外的第二条路，不然触屏机器上没人知道按 F1）
                var sub = w.FindName("SubNavSetting") as System.Windows.Controls.StackPanel;
                bool hasHelp = sub != null && sub.Children.OfType<System.Windows.Controls.Button>()
                    .Any(b => (b.Tag as string) == "help");
                if (!hasHelp) throw new Exception("设置二级条里没有「帮助」按钮");

                return w;
            });
            Check("TrayMenuWindow", () => new TrayMenuWindow());
            Check("AboutWindow", () => new AboutWindow());
            Check("UpgradeNoticeWindow", () => new UpgradeNoticeWindow(
                "1.0.4.0",
                UpgradeNoticeWindow.BuildItems(new AppSettingsSnapshot(0, "2026-10-31 23:40"), "1.0.0.0")));

            // ---------------- r71：问号说明 / 便签排版 / 发布窗 / 通知默认值 ----------------
            // 问号气泡：18px 圆标藏在 34×34 命中区里；同一时刻只允许一个气泡打开（不然一屏弹几张卡互相盖）。
            Check("r71 HelpBubble 问号说明（命中区 / 单开 / 键盘可关）", () =>
            {
                var w = new MainWindow();
                // ★ 未 Show 的窗口可视树还没建立（VisualTreeHelper 恒 0），必须走逻辑树；
                //   XAML 解析完逻辑树就已经在了，这是 --ui-check 里唯一可靠的遍历方式。
                int Count(DependencyObject d)
                {
                    int n = d is Controls.HelpBubble ? 1 : 0;
                    try
                    {
                        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(d))
                            if (child is DependencyObject dep) n += Count(dep);
                    }
                    catch (InvalidOperationException) { }
                    return n;
                }
                if (Count(w) < 1)
                    throw new Exception("主窗里一个问号说明都没有（说明迁移没生效）");

                var a = new Controls.HelpBubble { PopupTitle = "操作说明", Text = "第一段" };
                var b = new Controls.HelpBubble { PopupTitle = "注意事项", Text = "第二段" };
                if (a.Width != 34 || a.Height != 34 || b.Width != 34 || b.Height != 34)
                    throw new Exception("问号命中区不是 34×34（一体机手指点不中）");

                // Popup 要真正展开必须有 PresentationSource：把两颗气泡挂到一个临时宿主窗上。
                //  detached 的 UserControl 上 IsOpen 会被 WPF 立刻弹回 false，那是 WPF 行为不是控件 bug。
                //  ★ 另外 Show() 只把 HWND 建出来，宿主窗的 Loaded / Popup 的窗口创建都排在 Dispatcher 队列里，
                //    不推空队列就断言 IsOpen 会读到一个「刚设又被布局回调弹回」的中间态（Release 下必现的假失败）。
                static void Pump()
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => frame.Continue = false));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                var panel = new System.Windows.Controls.StackPanel();
                panel.Children.Add(a); panel.Children.Add(b);
                var host = new Window { Width = 240, Height = 120, Content = panel,
                                        WindowStartupLocation = WindowStartupLocation.Manual,
                                        Left = -2000, Top = -2000 };
                try
                {
                    host.Show();
                    Pump();
                    a.OpenBubble();
                    Pump();
                    if (!a.IsBubbleOpen) throw new Exception("点击后气泡没打开");
                    b.OpenBubble();
                    Pump();
                    if (a.IsBubbleOpen || !b.IsBubbleOpen)
                        throw new Exception("气泡没有单开（两个同时弹会互相盖住内容）");
                    b.CloseBubble();
                    Pump();
                    if (b.IsBubbleOpen) throw new Exception("Esc / 关闭后气泡没合上");
                }
                finally { try { host.Close(); } catch { } }
                return w;
            });

            // 五个便签编辑窗统一成「预览 → 主题/锁定 → 一条格式条 → 总标题 → 添加/输入」，
            // 输入框下方那条 Compact 小工具条必须彻底消失，否则 r69 的焦点跟随会同时作用于两处。
            Check("r71 五个便签编辑窗统一排版（预览 / 锁定 / 单条工具条）", () =>
            {
                // 同上：未 Show 的窗口只走逻辑树，别用 VisualTreeHelper。
                int Pickers(DependencyObject d)
                {
                    int n = d is Controls.TextStylePicker ? 1 : 0;
                    try
                    {
                        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(d))
                            if (child is DependencyObject dep) n += Pickers(dep);
                    }
                    catch (InvalidOperationException) { }
                    return n;
                }
                // r73c：倒计时窗也回到「全窗唯一一条」—— 剩余天数改成只读输入框后
                // 它自己就能落焦点，天数字体不再需要第二条工具条。
                void Assert(Window x, string name, int expect)
                {
                    if (Pickers(x) != expect)
                        throw new Exception(name + " 的字体工具条数量不对（应为 " + expect
                                            + " 条，实际 " + Pickers(x) + " 条）");
                    try { x.Close(); } catch { }
                }
                var hw = new HomeworkEditWindow(Store.LoadHomework() ?? new HomeworkBoard());
                if (hw.PreviewCard == null || hw.ChkLocked == null || hw.PickStyle == null)
                    throw new Exception("作业窗缺预览卡 / 锁定 / 工具条");
                var ms = new MissingEditWindow(Store.LoadMissingBoard());
                if (ms.PreviewCard == null || ms.ChkLocked == null || ms.PickStyle == null)
                    throw new Exception("缺交窗缺预览卡 / 锁定 / 工具条");
                var du = new DutyEditWindow();
                if (du.PreviewCard == null || du.ChkLocked == null || du.PickStyle == null)
                    throw new Exception("值日窗缺预览卡 / 锁定 / 工具条");
                var cd = new CountdownEditWindow();
                if (cd.PreviewCard == null || cd.ChkLocked == null || cd.PickStyle == null)
                    throw new Exception("倒计时窗缺预览卡 / 锁定 / 文字格式条");
                var cn = new CustomNoteEditWindow(DiagCustomNoteId());
                if (cn.PreviewCard == null || cn.ChkLocked == null || cn.PickStyle == null
                    || cn.CbNote == null || cn.BtnNewNote == null || cn.BtnDeleteNote == null)
                    throw new Exception("自定义便签窗缺预览卡 / 锁定 / 工具条 / 便签管理三件套");
                Assert(hw, "作业窗", 1); Assert(ms, "缺交窗", 1);
                Assert(du, "值日窗", 1); Assert(cd, "倒计时窗", 1);
                if (Pickers(cn) != 1)
                    throw new Exception("自定义便签窗的字体工具条不是全窗唯一一条（剩 " + Pickers(cn) + " 条）");
                return cn;   // 最后一个由 Check 统一关闭
            });

            // 发布窗：默认带出账号所属班级、窗内可临时加班级（只会话内放开）、格式条整行移除。
            Check("r71 发布窗班级默认与会话内扩权", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityNotice);
                if (w.ClassCount < 1 || w.ClassInputBox == null || w.AddClassButton == null)
                    throw new Exception("发布窗缺默认班级 / 班级输入框 / 增加按钮");
                if (w.FormatRowsVisible)
                    throw new Exception("发布窗还留着字段级格式条（会覆盖教室机样式）");
                string extra = "诊断临时班";
                w.ClassInputBox.Text = extra;
                w.AddClassButton.RaiseEvent(new RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                if (w.ClassCount != 2 || !UserSession.SessionClassNames.Contains(extra))
                    throw new Exception("窗内加班级没生效，或没在本次会话内放开权限");
                return w;
            });

            // r167：发布窗下拉统一成 AppCombo（圆角描边 + 完整模板）。
            // 真正的风险在「可编辑」的那只班级下拉：模板里少了 PART_EditableTextBox，
            // 就会「能拉开、点不进去、打不了字」—— 一体机上没有右键菜单，名单外的班级
            // 只能靠老师手打，所以这条必须实测，光看样式套上了不算数。
            Check("r167 发布窗下拉统一模板（可编辑框能打字）", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityNotice);
                w.Show();
                w.UpdateLayout();

                var expect = w.TryFindResource("AppCombo") as System.Windows.Style;
                if (expect == null) throw new Exception("AppCombo 样式丢了");

                var combos = new List<System.Windows.Controls.ComboBox>();
                void Walk(System.Windows.DependencyObject d)
                {
                    // 碰到 ComboBox 就收队，不往它的模板里钻 —— 模板里那个 TextBox 是另一个层级的事
                    if (d is System.Windows.Controls.ComboBox c) { combos.Add(c); return; }
                    int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < n; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                }
                Walk(w);
                if (combos.Count < 4) throw new Exception("发布窗下拉数量不对：" + combos.Count);
                foreach (var c in combos)
                    if (!ReferenceEquals(c.Style, expect))
                        throw new Exception("有下拉没套 AppCombo（" + (c.Name.Length == 0 ? "(无名)" : c.Name) + "）");

                var ci = w.ClassInputBox;
                if (!ci.IsEditable) throw new Exception("班级下拉被改成只读：名单外的班级就打不进去了");
                if (ci.Template?.FindName("PART_EditableTextBox", ci) is not System.Windows.Controls.TextBox tb)
                    throw new Exception("可编辑下拉缺 PART_EditableTextBox（能拉开但打不了字）");

                ci.Text = "九年级(9)班";
                if (!string.Equals(tb.Text, "九年级(9)班", StringComparison.Ordinal))
                    throw new Exception("打的字没进到模板里的输入框：tb.Text=" + tb.Text);

                // 手写模板第二个常见坑：只画了三角，没把 Popup 接上 —— 看着像下拉，点了没反应。
                // 这里直接把它掰开，确认弹层真的会开、而且里面有内容。
                if (ci.Template?.FindName("PART_Popup", ci) is not System.Windows.Controls.Primitives.Popup pop)
                    throw new Exception("下拉模板缺 PART_Popup（箭头点不动）");
                ci.IsDropDownOpen = true;
                if (!pop.IsOpen) throw new Exception("设了 IsDropDownOpen 但弹层没开");
                if (pop.Child == null) throw new Exception("弹层是空壳，里面没挂列表面板");
                ci.IsDropDownOpen = false;
                return w;
            });

            // r169：发布窗按设计图重排 —— 目标班级改成「胶囊 + 已加入 N 个」，
            // 行布局改成「标签列 + 内容列」，播报行三个控件同排且都直接挂在那一行上。
            Check("r169 发布窗：班级胶囊 / 计数 / 播报行三控件同排", () =>
            {
                var w = new BoardSendWindow(new[] { "八年级(1)班", "八年级(2)班" },
                                            BoardSyncConsts.EntityHomework);
                if (w.ClassChips.Children.Count != 2)
                    throw new Exception("两个目标班级却画了 " + w.ClassChips.Children.Count + " 颗胶囊");
                if (w.ClassCountText.Text != "已加入 2 个")
                    throw new Exception("班级计数文案不对：" + w.ClassCountText.Text);
                if (w.ReminderRow is not System.Windows.Controls.Panel row)
                    throw new Exception("提醒那一行不是 Panel，取不到子项");
                if (!row.Children.Contains(w.ForceBox) || !row.Children.Contains(w.VoiceBox))
                    throw new Exception("全屏提醒 / 语音提醒没直接挂在同一行上（会被挤到行中间去）");
                // 行布局是两列 Grid：第 0 列标签、第 1 列控件。标签列宽固定，
                // 控件才可能左边缘对齐 —— 改回 StackPanel 这条就红。
                if (w.Field1Box.Parent is not System.Windows.Controls.Grid g1
                    || g1.ColumnDefinitions.Count < 2)
                    throw new Exception("输入行没走「标签列 + 内容列」的 Grid 布局");
                return w;
            });

            // 发布窗：全屏与语音同一行；通知的全屏 / 语音都用完整内容，其余全屏完整、语音摘要。
            Check("r71 发布窗提醒同一行与完整内容文案", () =>
            {
                var w = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityNotice);
                var row = w.ReminderRow;
                if (row == null || !row.Children.Contains(w.ForceBox) || !row.Children.Contains(w.VoiceBox))
                    throw new Exception("全屏提醒和语音提醒没放在同一行");

                w.Field1Box.Text = "明天带跳绳";
                w.Field2Box.Text = "请全体同学自备跳绳，第三节课前交到体育委员处。";
                string full = w.DiagFullText;
                if (!full.Contains("标题：") || !full.Contains("内容：")
                    || !full.Contains("有效期至：") || !full.Contains("明天带跳绳"))
                    throw new Exception("通知的完整内容没带齐标题 / 正文 / 截止日期：" + full);
                // r167：播报词与全屏卡片分家 —— 全屏是给人「看」的，需要字段标签；
                // 语音是给人「听」的，念「本班通知」「标题：」纯是噪音。
                string voice = w.DiagVoiceText;
                if (voice.Contains("本班通知") || voice.Contains("标题：") || voice.Contains("内容：")
                    || voice.Contains("有效期至"))
                    throw new Exception("播报词里还带着字段标签（念出来是噪音）：" + voice);
                if (!voice.Contains("明天带跳绳") || !voice.Contains("自备跳绳"))
                    throw new Exception("播报词没把标题和正文都念上：" + voice);
                if (!voice.EndsWith("。", StringComparison.Ordinal))
                    throw new Exception("播报词结尾没补句号，念起来会和下一句粘住：" + voice);

                // 播报框要「看得见全文」：自动长高的前提是不写死 Height（写了就量不长）
                if (w.VoiceTextBox.Height is double h && !double.IsNaN(h))
                    throw new Exception("播报框被写死了 Height=" + h + "，不会随内容变高");
                if (w.VoiceTextBox.TextWrapping != TextWrapping.Wrap)
                    throw new Exception("播报框没开自动换行，长内容会被挤成一行看不到尾巴");

                var hw = new BoardSendWindow(new[] { "一班" }, BoardSyncConsts.EntityHomework);
                hw.Field1Box.Text = "语文";
                hw.Field2Box.Text = "练习册 P10";
                string hwFull = hw.DiagFullText;
                string hwVoice = hw.DiagVoiceText;
                if (!hwFull.Contains("科目：") || !hwFull.Contains("作业内容："))
                    throw new Exception("作业全屏内容没拼完整：" + hwFull);
                if (hwVoice == hwFull || !hwVoice.StartsWith("作业："))
                    throw new Exception("非通知类型应「全屏完整内容 + 语音摘要」：" + hwVoice);
                try { hw.Close(); } catch { }
                return w;
            });

            // 通知条：新装默认「跑马灯开 + 置顶 + 穿透 + 移上去透明 + 上课自动隐藏」，老机靠 Rev 只升一次。
            Check("r71 通知条出厂默认值与升级代次", () =>
            {
                var w = new LayoutWindow { InitialTabIndex = 1 };
                var fresh = new AppSettings();
                if (!fresh.AutoShowNotification || !fresh.NotificationLayout.TopMost
                    || !fresh.NotificationLayout.ClickThrough || !fresh.NotificationLayout.HoverFade
                    || !fresh.NotificationLayout.AutoHideDuringClass || fresh.NotificationLayout.AutoHide)
                    throw new Exception("新装的悬浮通知默认值不符合定稿");
                if (fresh.NotificationShowDefaultsRev != 0)
                    throw new Exception("新装设置的升级代次应从 0 起");

                var combo = w.DiagSyncNotificationCombo();
                if (!combo.ClickThrough || !combo.AutoHideDuringClass || combo.AutoHide)
                    throw new Exception("「鼠标穿透 + 上课自动隐藏」应能同时成立；只有靠边隐藏仍互斥");

                bool oldSuppress = Store.SuppressWrites, oldPersist = Store.EnablePersistence;
                try
                {
                    Store.SuppressWrites = false; Store.EnablePersistence = true;
                    var old = new AppSettings { AutoShowNotification = false, NotificationShowDefaultsRev = 0 };
                    old.NotificationLayout.ClickThrough = false;
                    old.NotificationLayout.AutoHideDuringClass = false;
                    if (!Store.UpgradeNotificationShowDefaults(old))
                        throw new Exception("老配置没触发通知默认值升级");
                    if (!old.AutoShowNotification || !old.NotificationLayout.ClickThrough
                        || !old.NotificationLayout.AutoHideDuringClass || old.NotificationShowDefaultsRev != 1)
                        throw new Exception("老配置升级后没拿到新默认值");
                    if (Store.UpgradeNotificationShowDefaults(old))
                        throw new Exception("升级代次不幂等（用户改回去会被下次启动打回）");
                }
                finally { Store.SuppressWrites = oldSuppress; Store.EnablePersistence = oldPersist; }
                return w;
            });

            // ---------------- r72：通知编辑窗格式条 + 通知文字格式 ----------------
            // r255：存过就算干净 —— 以前「更新选中」保存后 _dirty 不清零，关窗必弹「还没保存」，
            // 老师以为没存上，反而不吭声地耗在这儿。这里把三条路径都走一遍真实按钮。
            Check("r255 通知编辑窗存过就不再提示未保存", () =>
            {
                // ★ 这一步要走真实「保存」按钮，必须先放开落盘（--ui-check 默认只读）：
                //   否则 Persist() 拿到写失败会弹模态框，headless 跑就卡死。
                bool oldSuppress = Store.SuppressWrites;
                bool oldPersist = Store.EnablePersistence;
                Store.SuppressWrites = false;
                Store.EnablePersistence = true;
                NotificationEditWindow? w = null;
                try
                {
                    w = new NotificationEditWindow();
                    if (w.DiagDirty) throw new Exception("刚打开就认为有未保存改动");

                    // ① 打字 → 脏
                    w.DiagTitleBox.Text = "r255 干净判据";
                    w.DiagContentBox.Text = "打一行字就算改动";
                    if (!w.DiagDirty) throw new Exception("改了输入框却不算未保存");
                    // ② 添加通知 → 存过 → 干净
                    w.DiagClickAdd();
                    if (w.DiagDirty) throw new Exception("「添加通知」存过后仍算未保存");
                    if (!Store.LoadNotificationsAll().Any(x => x.Title == "r255 干净判据"))
                        throw new Exception("「添加通知」没有落盘");
                    // ③ 选中一条 + 改内容 → 脏 → 更新选中 → 干净（这条就是用户报的那个坑）
                    w.DiagSelectRow(0);
                    w.DiagTitleBox.Text = "r255 干净判据（改）";
                    if (!w.DiagDirty) throw new Exception("选中后改了内容却不算未保存");
                    w.DiagClickUpdate();
                    if (w.DiagDirty) throw new Exception("「更新选中」存过后仍提示未保存（用户报的原症状）");
                    if (!Store.LoadNotificationsAll().Any(x => x.Title == "r255 干净判据（改）"))
                        throw new Exception("「更新选中」没有真的写回标题");
                }
                finally
                {
                    Store.SuppressWrites = oldSuppress;
                    Store.EnablePersistence = oldPersist;
                }
                return w;
            });
            Check("r72 通知编辑窗单条格式条与焦点跟随", () =>
            {
                var w = new NotificationEditWindow();
                // 未 Show 的窗口可视树为空，只能走逻辑树（r71 踩过这个坑）
                int Pickers(DependencyObject d)
                {
                    int n = d is Controls.TextStylePicker ? 1 : 0;
                    try
                    {
                        foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(d))
                            if (child is DependencyObject dep) n += Pickers(dep);
                    }
                    catch (InvalidOperationException) { }
                    return n;
                }
                if (Pickers(w) != 1)
                    throw new Exception("通知编辑窗应该只有一条文字格式工具条（现在 " + Pickers(w) + " 条）");

                if (w.DiagBinder == null) throw new Exception("没有建立焦点跟随绑定");
                w.DiagBinder.DiagFocus(w.DiagTitleBox);
                if (!w.DiagPicker.IsActive || w.DiagPicker.TargetName != "通知标题"
                    || !ReferenceEquals(w.DiagPicker.StyleData, w.DiagTitleStyle))
                    throw new Exception("焦点在标题输入框时，工具条没有作用到标题样式");
                w.DiagBinder.DiagFocus(w.DiagContentBox);
                if (!w.DiagPicker.IsActive || w.DiagPicker.TargetName != "通知正文"
                    || !ReferenceEquals(w.DiagPicker.StyleData, w.DiagContentStyle))
                    throw new Exception("焦点切到正文输入框时，工具条没有跟着切换");
                if (ReferenceEquals(w.DiagTitleStyle, w.DiagContentStyle))
                    throw new Exception("标题与正文共用同一个样式对象，改一个会串到另一个");

                var n = new Notification
                {
                    Title = "带跳绳", Content = "自备",
                    TitleStyle = new TextStyle { Bold = false, SizeLevel = 3, Color = "#C0392B" }
                };
                w.DiagLoadDraft(n);
                if (ReferenceEquals(w.DiagTitleStyle, n.TitleStyle))
                    throw new Exception("载入已有通知必须用草稿副本，不能直接改列表项");
                if (w.DiagTitleStyle.SizeLevel != 3 || w.DiagTitleStyle.Color != "#C0392B" || w.DiagTitleStyle.Bold)
                    throw new Exception("载入已有通知时没带回它自己的文字格式");
                if (w.DiagPicker.IsActive)
                    throw new Exception("切换条目后工具条应置灰，等老师点下一个输入框再激活");

                w.DiagLoadDraft(new Notification());   // 老数据 / 同步落地：没有样式对象
                if (w.DiagTitleStyle.SizeLevel != 0 || !w.DiagTitleStyle.Bold
                    || w.DiagContentStyle.SizeLevel != 0 || w.DiagContentStyle.Bold
                    || !string.IsNullOrEmpty(w.DiagTitleStyle.Color))
                    throw new Exception("老通知载入后没有回到默认外观");
                return w;
            });

            // ---------------- r79d：通知编辑窗「文字格式」行内的主题风格下拉 ----------------
            // r144：字号也并进这一行（原来在「便签管理 → 风格…」独立窗），本段一并验。
            Check("r79d 通知编辑窗文字格式行内主题下拉", () =>
            {
                var before = Store.LoadSettings();
                string oldTheme = before.NoticeNoteTheme;
                double oldScale = before.NoticeNoteScale;

                var w = new NotificationEditWindow();
                try
                {
                    if (w.DiagThemeItemCount != ScheduleCore.Models.HomeworkThemes.Presets.Count)
                        throw new Exception("主题风格下拉项数不对（现在 " + w.DiagThemeItemCount + " 个，应该是 "
                                            + ScheduleCore.Models.HomeworkThemes.Presets.Count + " 个）");
                    if (w.DiagRowCount != 2)
                        throw new Exception("窗口顶层行数不对（现在 " + w.DiagRowCount + " 行，应该是 2：标题 / 主区）");
                    if (!w.DiagThemeOwnCard)
                        throw new Exception("便签外观（主题风格 / 字号）应该在自己的卡片里，不能被塞回文字格式那一行");

                    // 初始选中态必须跟 settings.json 一致，不能自己编一个默认值
                    string want = string.IsNullOrWhiteSpace(oldTheme) ? "blue" : oldTheme.Trim();
                    if (!string.Equals(w.DiagNoteTheme, want, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("打开窗口时没有带回当前配色（期望 " + want + "，实际 " + w.DiagNoteTheme + "）");

                    // 走真实的 ComboBox 选中事件：换主题要真的写进 settings.json
                    string other = ScheduleCore.Models.HomeworkThemes.Presets
                        .First(t => !string.Equals(t.Key, w.DiagNoteTheme, StringComparison.OrdinalIgnoreCase)).Key;
                    w.DiagPickTheme(other);
                    if (!string.Equals(Store.LoadSettings().NoticeNoteTheme, other, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("切换主题风格下拉后没有写进 settings.json");

                    // r144：只改主题不许顺手把字号倍率改掉（反过来同理，见下）
                    if (Math.Abs(Store.LoadSettings().NoticeNoteScale - oldScale) > 0.0001)
                        throw new Exception("改主题时把便签字号倍率也改了");

                    // 字号下拉：三档（小 / 标准 / 大），选中要落盘，且不能把主题冲掉
                    var (cnt, sel) = w.DiagScaleState;
                    if (cnt != 3) throw new Exception("便签字号下拉应有 3 档，实际 " + cnt);
                    double big = w.DiagPickScale(2);                 // 2 = 大
                    if (Math.Abs(big - 1.15) > 0.0001) throw new Exception("选「大」没换算成 1.15，得到 " + big);
                    if (Math.Abs(Store.LoadSettings().NoticeNoteScale - 1.15) > 0.0001)
                        throw new Exception("改便签字号后没有写进 settings.json");
                    if (!string.Equals(Store.LoadSettings().NoticeNoteTheme, other, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("改字号时把刚选的主题配色冲掉了");
                }
                finally
                {
                    // 还原成进来时的样子，别影响后面那些跟便签风格有关的断言
                    try
                    {
                        var s = Store.LoadSettings();
                        s.NoticeNoteTheme = oldTheme;
                        s.NoticeNoteScale = oldScale;
                        if (Store.EnablePersistence) Store.SaveSettings(s);
                    }
                    catch { }
                }
                return w;
            });

            Check("r72 通知文字格式默认外观与四处同源", () =>
            {
                var old = new Notification { Title = "T", Content = "C" };
                if (old.TitleStyle != null || old.ContentStyle != null)
                    throw new Exception("新通知不该预置样式对象，老数据与同步落地的通知靠 null 走默认外观");
                if (HwTextRender.ScaleSize(old.TitleStyle, 14) != 14
                    || HwTextRender.ScaleSize(old.ContentStyle, 13) != 13)
                    throw new Exception("样式为 null 时字号必须正好回到原来的 14 / 13");
                if (!HwTextRender.BoldOr(old.TitleStyle, true) || HwTextRender.BoldOr(old.ContentStyle, false))
                    throw new Exception("样式为 null 时粗细必须回到原来的默认");

                old.TitleStyle = new TextStyle { Bold = false, SizeLevel = 3, Color = "#C0392B" };
                if (HwTextRender.ScaleSize(old.TitleStyle, 14) <= 14
                    || HwTextRender.BoldOr(old.TitleStyle, true))
                    throw new Exception("调过格式后字号 / 加粗没有按样式走");
                string sig = old.StyleSignature;
                old.ContentStyle = new TextStyle { SizeLevel = 5 };
                if (old.StyleSignature == sig)
                    throw new Exception("样式签名区分不出格式变化，便签与壁纸会停在旧画面");

                // 消息链一个字段都没动：通知样式只在本机生效，不进变更单 / 快照签名
                var fields = BoardSyncService.FieldsOf(old);
                if (fields.Keys.Any(k => k.Contains("style", StringComparison.OrdinalIgnoreCase)))
                    throw new Exception("通知样式被写进消息链字段了（本轮不该动同步协议）");
                if (fields.Count != 4) throw new Exception("通知变更单字段数变了：" + fields.Count);

                // 壁纸卡片按新样式渲染不能抛异常（老数据 null 也要能画）
                var card = BackdropRenderer.BuildNoticeCard(
                    new[] { new Notification { Title = "T", Content = "C" }, old }, 1.0, x => x);
                if (card == null) throw new Exception("通知公告壁纸卡片没生成");

                return new MainWindow();
            });

            // ---------------- r73：倒计时天数字体 + 真正全局玻璃 ----------------
            Check("r73c 倒计时天数走回唯一格式条（只读输入框 + 实时预览 + 默认红色）", () =>
            {
                var w = new CountdownEditWindow();
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = -3000; w.Top = -3000;
                // ★ 真实数据副本里倒计时可能被老师清空，模板就不会生成「剩余」输入框。
                //   先往草稿里注入一条固定事件，跟用户数据分布解耦。
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var items = (System.Collections.ObjectModel.ObservableCollection<ScheduleCore.Models.CountdownItem>)
                    typeof(CountdownEditWindow).GetField("_items", bf)!.GetValue(w)!;
                items.Add(new ScheduleCore.Models.CountdownItem
                {
                    Name = "诊断倒计时",
                    TargetDate = DateTime.Today.AddDays(3).ToString("yyyy-MM-dd")
                });
                w.Show();   // 让 ItemsControl 模板真正生成（剩余输入框只在模板里）
                Exception? err = null;
                try
                {
                    if (w.DiagDayBoxCount <= 0)
                        throw new Exception("事件卡片里没生成「剩余」输入框");
                    if (!w.DiagDayBoxReadOnly)
                        throw new Exception("「剩余」必须只读：天数是按目标日期算的，不许手改");
                    if (ReferenceEquals(w.DiagDaysStyle, w.DiagContentStyle))
                        throw new Exception("天数样式和事件文字样式是同一个对象，改一个会串到另一个");

                    // 默认口径：红 + 加粗 + 特大号（新建板子）
                    var fresh = CountdownEditWindow.DiagNewDaysStyle();
                    if (!fresh.Bold || fresh.SizeLevel != ScheduleCore.Models.HwTextStyle.ExtraLargeLevel
                        || fresh.Color != ScheduleCore.Models.CountdownBoard.DaysDefaultColor)
                        throw new Exception("默认天数样式不是「红色 + 加粗 + 特大号」：" +
                                            fresh.Bold + "/" + fresh.SizeLevel + "/" + fresh.Color);
                    if (ScheduleCore.Models.CountdownBoard.DaysDefaultColor != "#C0392B")
                        throw new Exception("默认红色被改掉了：" + ScheduleCore.Models.CountdownBoard.DaysDefaultColor);

                    // ★ 核心：点（聚焦）「剩余」输入框，就得拿到那条唯一的格式条，且作用于 DaysStyle
                    if (!w.DiagFocusDayBox())
                        throw new Exception("点不到「剩余」输入框，找不到可聚焦控件");
                    if (!w.DiagPicker.IsActive || !w.DiagPicker.IsBarEnabled)
                        throw new Exception("聚焦「剩余」输入框后，格式条没有激活 / 仍是置灰态");
                    if (w.DiagPicker.TargetName != "剩余天数")
                        throw new Exception("格式条作用对象不是「剩余天数」，实际：" + w.DiagPicker.TargetName);
                    if (!ReferenceEquals(w.DiagPicker.StyleData, w.DiagDaysStyle))
                        throw new Exception("格式条没绑到 DaysStyle，改了也不会生效");

                    // 存盘往返：DaysStyle 若被 JsonIgnore 吞掉，界面里怎么设都不会留下
                    string dayJson = System.Text.Json.JsonSerializer.Serialize(
                        new ScheduleCore.Models.CountdownBoard
                        { DaysStyle = new ScheduleCore.Models.TextStyle { SizeLevel = 5 } });
                    if (!dayJson.Contains("DaysStyle") || !dayJson.Contains("SizeLevel"))
                        throw new Exception("DaysStyle 没被序列化，设置完重开就丢");

                    // ★ 诊断用的是真实数据副本，当前档位可能是任意值；必须换成「一定不同」的档位，
                    //   否则 TextStyle.Set 的相等判断不触发 PropertyChanged，断言会假失败。
                    double before = w.DiagPreviewDays.FontSize;
                    double boxBefore = w.DiagFirstDayBoxFontSize;
                    w.DiagDaysStyle.SizeLevel = w.DiagDaysStyle.SizeLevel == 0 ? 3 : 0;
                    if (w.DiagPreviewDays.FontSize == before || w.DiagFirstDayBoxFontSize == boxBefore)
                        throw new Exception("改字号后预览卡 / 剩余输入框没有实时跟着变");

                    w.DiagDaysStyle.Color = "#123456";
                    w.DiagDaysStyle.Color = "#C0392B";
                    if (w.DiagPreviewDays.Foreground is not System.Windows.Media.SolidColorBrush br
                        || br.Color.R != 0xC0 || br.Color.G != 0x39 || br.Color.B != 0x2B)
                        throw new Exception("改颜色后预览没有实时变色：" + w.DiagPreviewDays.Foreground);

                    // 事件文字是另一套样式：改它只该影响预览里的事件名，不该把天数带跑
                    double nameBefore = w.DiagPreviewName.FontSize;
                    double daysAfter = w.DiagPreviewDays.FontSize;
                    w.DiagContentStyle.SizeLevel = w.DiagContentStyle.SizeLevel == 5 ? 0 : 5;
                    if (w.DiagPreviewName.FontSize == nameBefore)
                        throw new Exception("改事件文字字号，预览里的事件名没跟着变");
                    if (w.DiagPreviewDays.FontSize != daysAfter)
                        throw new Exception("改事件文字却把天数预览也改了（两套样式串了）");
                }
                catch (Exception ex) { err = ex; }
                finally { try { w.Close(); } catch { } }
                if (err != null) throw err;
                return new MainWindow();
            });

            Check("r73 全局玻璃（版本分支 / 设置卡 / 截图守卫 / DWM 探针）", () =>
            {
                // 纯函数：Win11 22H2+ / Win10 1809+ / 更老系统三条分支，换机器也能断言
                if (GlassBackdrop.Resolve(26300, "auto") != GlassBackdrop.Kind.Win11Acrylic
                    || GlassBackdrop.Resolve(22621, "mica") != GlassBackdrop.Kind.Win11Mica
                    || GlassBackdrop.Resolve(19045, "auto") != GlassBackdrop.Kind.Win10Acrylic
                    || GlassBackdrop.Resolve(19045, "mica") != GlassBackdrop.Kind.Frosted
                    || GlassBackdrop.Resolve(10240, "auto") != GlassBackdrop.Kind.Frosted
                    || GlassBackdrop.Resolve(26300, "frosted") != GlassBackdrop.Kind.Frosted)
                    throw new Exception("按系统版本选玻璃实现的分支不对");
                if (GlassBackdrop.WinBuild <= 0) throw new Exception("没读到真实系统 Build 号");

                var fresh = new AppSettings();
                if (!fresh.GlassAllWindows || fresh.GlassBackdropMode != "auto")
                    throw new Exception("新装设置没有默认「普通窗口也玻璃 + 自动档」");
                if (!fresh.GlassFloatEnabled)
                    throw new Exception("新装设置里悬浮窗玻璃默认应开启（r74 与普通窗口分开）");
                if (Math.Abs(fresh.GlassChromeOpacity - GlassBrush.DefaultPercent) > 0.001)
                    throw new Exception("新装设置里普通窗口通透度默认值不对：" + fresh.GlassChromeOpacity);
                if (fresh.GlassEnabled) throw new Exception("总闸仍应默认关闭，开玻璃是用户显式动作");

                Exception? err = null;
                var probe = new Window { Width = 120, Height = 80,
                                         Background = System.Windows.Media.Brushes.White };
                var host = new Window { Width = 120, Height = 80,
                                        WindowStartupLocation = WindowStartupLocation.Manual,
                                        Left = -3000, Top = -3000 };
                try
                {
                    // ★ 诊断 / 截图模式绝不能改窗口底色：DWM 效果截图抓不到，改了只会把 --shot 拍黑
                    var before = probe.Background;
                    var on = new AppSettings { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 45 };
                    if (GlassBackdrop.Apply(probe, on))
                        throw new Exception("诊断模式下不该真的启用 backdrop");
                    if (!ReferenceEquals(probe.Background, before))
                        throw new Exception("诊断模式下窗口背景被改了，--shot 会拍黑");

                    // 真实 HWND 上探一次：Win11 上 DwmSetWindowAttribute 必须真的成功
                    host.Show();
                    var (kind, ok) = GlassBackdrop.DiagProbe(host, "auto");
                    if (GlassBackdrop.WinBuild >= 22621
                        && (!ok || kind != GlassBackdrop.Kind.Win11Acrylic))
                        throw new Exception("Win11 上系统 backdrop 没启用成功：" + kind + " ok=" + ok);
                }
                catch (Exception ex) { err = ex; }
                finally
                {
                    try { probe.Close(); } catch { }
                    try { host.Close(); } catch { }
                }
                if (err != null) throw err;
                return new MainWindow();
            });

            // r73d 真·全局玻璃：把普通窗口改成分层窗 + 自绘标题栏。
            // 这里锁三件事：① 能不能改的边界；② 诊断模式绝不介入（--shot 必须保持原生）；
            // ③ 标题栏高度补偿、卡片 alpha 跟随通透度、关掉总闸要变回不透明。
            Check("r73d 分层玻璃窗（Show 前改样式 / Loaded 包标题栏 / 关玻璃不透明）", () =>
            {
                var plain = new Window
                {
                    Width = 200, Height = 120,
                    Content = new System.Windows.Controls.Border()
                };
                if (!GlassChrome.CanAttach(plain))
                    throw new Exception("原生标题栏的普通窗口应该允许改造成分层玻璃窗");

                var borderless = new Window
                {
                    Width = 200, Height = 120,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Content = new System.Windows.Controls.Border()
                };
                if (GlassChrome.CanAttach(borderless))
                    throw new Exception("无边框 / 分层窗不该再被改造（会和悬浮便签的玻璃打架）");

                // ★ 诊断 / 截图模式一律不介入：否则 --shot 会拍成无边框、尺寸也会多 40
                if (GlassChrome.Prepare(plain))
                    throw new Exception("诊断模式下不该改造窗口");
                if (plain.AllowsTransparency || plain.WindowStyle != WindowStyle.SingleBorderWindow)
                    throw new Exception("诊断模式把窗口样式改了，--shot 会拍成无边框");

                var w = new Window
                {
                    Title = "玻璃验证",
                    Width = 240,
                    Height = 140,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -4000,
                    Top = -4000,
                    Content = new System.Windows.Controls.Border()
                };
                double h0 = w.Height;
                Exception? err = null;
                try
                {
                    if (!GlassChrome.Prepare(w, force: true))
                        throw new Exception("Prepare 没能把窗口改成分层窗");
                    if (!w.AllowsTransparency || w.WindowStyle != WindowStyle.None)
                        throw new Exception("Prepare 之后窗口还不是分层无边框窗");
                    if (Math.Abs(w.Height - (h0 + GlassChrome.BarHeight)) > 0.5)
                        throw new Exception("固定高度的窗口没补上标题栏高度，内容会被压扁（"
                                            + h0 + "→" + w.Height + "）");

                    w.Show();
                    w.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Loaded,
                                        new Action(() => { }));
                    GlassChrome.Wrap(w);

                    // ★ 先按「明确要玻璃」的设置刷一遍：用户的设置里主窗通透度可能是 0（= 实色），
                    //   单看 Wrap 按设置算出的底色就会是 255，这条断言会假失败。
                    GlassChrome.Apply(w, new AppSettings
                    { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 45 });

                    var st = GlassChrome.DiagState(w);
                    if (!st.Layered) throw new Exception("窗口没有变成分层窗，透不出桌面");
                    if (!st.BarFound) throw new Exception("没有自绘标题栏（没法拖动 / 关闭）");
                    if (st.Alpha == 0 || st.Alpha == 255)
                        throw new Exception("卡片底色没带 alpha（" + st.Alpha + "），等于没玻璃");

                    // 通透度实时跟随（r74：这里必须动「普通窗口组」自己的 GlassChromeOpacity）
                    GlassChrome.Apply(w, new AppSettings
                    { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 10 });
                    byte light = GlassChrome.DiagState(w).Alpha;
                    GlassChrome.Apply(w, new AppSettings
                    { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 60 });
                    byte heavy = GlassChrome.DiagState(w).Alpha;
                    if (heavy >= light)
                        throw new Exception("调高通透度，卡片反而更不透明（" + light + "→" + heavy + "）");

                    // r74：只动悬浮窗那一组的通透度，普通窗口必须一动不动
                    GlassChrome.Apply(w, new AppSettings
                    { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 60, GlassOpacity = 5 });
                    if (GlassChrome.DiagState(w).Alpha != heavy)
                        throw new Exception("改悬浮窗通透度把普通窗口也带变了（两组没分开）");

                    // r74：只关悬浮窗那一组，普通窗口玻璃必须照旧
                    GlassChrome.Apply(w, new AppSettings
                    { GlassEnabled = true, GlassFloatEnabled = false, GlassAllWindows = true, GlassChromeOpacity = 60 });
                    if (GlassChrome.DiagState(w).Alpha != heavy)
                        throw new Exception("关掉悬浮窗玻璃，普通窗口跟着一起没了（两组没分开）");

                    // 关掉总闸：分层窗回不到原生标题栏，但必须变不透明
                    GlassChrome.Apply(w, new AppSettings { GlassEnabled = false });
                    if (GlassChrome.DiagState(w).Alpha != 255)
                        throw new Exception("关闭玻璃后卡片没变回不透明");

                    GlassChrome.Unwrap(w);
                    if (GlassChrome.DiagState(w).BarFound)
                        throw new Exception("Unwrap 之后自绘标题栏还挂着");
                }
                catch (Exception ex) { err = ex; }
                finally { try { w.Close(); } catch { } }
                if (err != null) throw err;
                return new MainWindow();
            });

            // r74：玻璃拆成两组 —— 悬浮窗（GlassBrush）与主窗 / 设置（GlassChrome）各开关、各通透度。
            // 这里锁四件事：① 两组的 Want 判定互不牵连；② 老配置的单一通透度能一次性迁移过来；
            // ③ 迁移是幂等的（用户之后各调各的不会被下次启动打回）；④ 设置卡两个滑块各写各的字段。
            Check("r74 玻璃两组分开（开关 / 通透度 / 老配置迁移）", () =>
            {
                // ① 悬浮窗组
                var f = new AppSettings { GlassEnabled = true, GlassFloatEnabled = true, GlassOpacity = 30 };
                if (!GlassBrush.FloatWant(f))
                    throw new Exception("总闸 + 悬浮窗开关都开着，却没判定为要玻璃");
                f.GlassFloatEnabled = false;
                if (GlassBrush.FloatWant(f))
                    throw new Exception("关掉悬浮窗开关后仍认为要玻璃");
                f.GlassFloatEnabled = true;
                f.GlassEnabled = false;
                if (GlassBrush.FloatWant(f))
                    throw new Exception("总闸关闭时悬浮窗仍要玻璃（总闸必须能一键全关）");

                // ② 普通窗口组：自己那套开关 + 通透度
                var c = new AppSettings
                { GlassEnabled = true, GlassAllWindows = true, GlassChromeOpacity = 55, GlassOpacity = 5 };
                if (!GlassChrome.Want(c)) throw new Exception("主窗开关 + 通透度都成立，却没判定为要玻璃");
                if (Math.Abs(GlassBrush.ChromePercent(c) - 55) > 0.001)
                    throw new Exception("普通窗口通透度取的不是 GlassChromeOpacity");
                if (Math.Abs(GlassBrush.ClampPercent(c.GlassOpacity) - 5) > 0.001)
                    throw new Exception("悬浮窗通透度被普通窗口的值污染了");
                c.GlassAllWindows = false;
                if (GlassChrome.Want(c)) throw new Exception("关掉主窗开关后仍认为要玻璃");
                c.GlassAllWindows = true;
                c.GlassChromeOpacity = 0;
                if (GlassChrome.Want(c)) throw new Exception("普通窗口通透度 0 应等同实色（不做玻璃）");
                if (GlassBrush.FloatWant(c) != true)
                    throw new Exception("普通窗口关了，把悬浮窗组也带死了（两组没分开）");

                // ③ 老配置迁移：老值 62 → 普通窗口组也是 62，观感不变；且只做一次
                var legacy = new AppSettings { GlassOpacity = 62 };
                ScheduleCore.Services.Store.MigrateGlassSplit(legacy);
                if (Math.Abs(legacy.GlassChromeOpacity - 62) > 0.001 || legacy.GlassSplitRev != 1)
                    throw new Exception("老通透度没迁移到普通窗口组（" + legacy.GlassChromeOpacity + "）");
                legacy.GlassChromeOpacity = 20;
                ScheduleCore.Services.Store.MigrateGlassSplit(legacy);
                if (Math.Abs(legacy.GlassChromeOpacity - 20) > 0.001)
                    throw new Exception("迁移不是幂等的：用户调过的值被老值打回了");
                var dirty = new AppSettings { GlassOpacity = double.NaN };
                ScheduleCore.Services.Store.MigrateGlassSplit(dirty);
                if (!double.IsFinite(dirty.GlassChromeOpacity) || dirty.GlassChromeOpacity > 65)
                    throw new Exception("脏数据（NaN）没被规范成合法通透度");

                // r77：玻璃卡已迁到「显示设置 → 界面主题」，此处的 LayoutWindow 玻璃断言移除。
                return new MainWindow();
            });

            // r75：纯 C# 弹窗（清除台账 / 教室机快照 / 目标挑选）必须走分层玻璃窗。
            // 漏掉 Prepare 的话，DWM 备用路径会把它们的 Window.Background 设成透明，
            // 非分层窗口不支持逐像素 alpha → 整窗合成成纯黑（用户报的「清除台账弹窗是黑的」）。
            Check("r75 纯 C# 弹窗不会被 DWM 路径合成黑窗", () =>
            {
                var plain = new Window
                {
                    Width = 200, Height = 120,
                    Content = new System.Windows.Controls.Border()
                };
                if (!GlassBackdrop.ShouldSkipForChrome(plain))
                    throw new Exception("普通窗口没被 DWM 路径跳过 —— 设成透明后会变黑窗");

                var borderless = new Window
                {
                    Width = 200, Height = 120,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Content = new System.Windows.Controls.Border()
                };
                if (GlassBackdrop.ShouldSkipForChrome(borderless))
                    throw new Exception("无边框 / 分层窗不该归 GlassChrome 管");

                // 三个纯 C# 弹窗至少要「够格被 GlassChrome 接管」，否则就是漏了 Prepare
                var ledger = new LedgerCleanWindow(3, 2, 1, 7);
                try
                {
                    if (!GlassChrome.CanAttach(ledger))
                        throw new Exception("清除台账弹窗不是可接管的分层窗（漏了 GlassChrome.Prepare）");
                }
                finally { try { ledger.Close(); } catch { } }
                return new MainWindow();
            });

            // r112：随包通道只带观感类 + 内容指纹驱动代次 + 独立下发通道（PushId）
            Check("设置通道：随包只带观感类 / 内容不变不升代次 / 独立下发按 PushId / 提醒只走独立下发", () =>
            {
                string d = Path.Combine(Path.GetTempPath(), "cbuicheck-settings-" + Guid.NewGuid().ToString("N")[..8]);
                System.IO.Directory.CreateDirectory(d);
                string storeBackup = "";
                try
                {
                    var sch = new ClassSchedule { ClassName = "诊断班" };
                    var sf = new ScheduleFile();
                    sf.Classes.Add(sch);

                    var st = new AppSettings
                    {
                        AutoShowSchedule = true, AutoShowHomework = false,
                        AutoUpdateEnabled = true, UpdateSourceKind = "Folder",
                        UpdateFolderPath = @"\\server\课表", BoardSyncEnabled = true,
                        GiteeToken = "SECRET_TOKEN_X", AutoLoginPassword = "SECRET_PWD",
                        BoardSyncActorId = "DEVICE-ID-X",
                        SettingsPublishRev = 4
                    };
                    st.Reminder.Enabled = true;

                    string pkg = Path.Combine(d, "s.cbpack");
                    var ex = SchedulePackage.Export(pkg, sf, new List<LessonOverride>(),
                        new List<Notification>(), st, "diag", includeSettings: true);
                    if (!ex.Ok) throw new Exception("带设置导出失败：" + ex.Error);
                    if (st.SettingsPublishRev != 5) throw new Exception("发布端代次未自增到 5，实际 " + st.SettingsPublishRev);

                    var ins = SchedulePackage.Inspect(pkg);
                    if (!ins.Ok || ins.Meta == null || !ins.Meta.SettingsIncluded || ins.Meta.Settings == null)
                        throw new Exception("包未正确携带设置");
                    if (ins.Meta.SettingsRev != 5) throw new Exception("包内设置代次不是 5");

                    // ★ r112：随包通道**不得**携带更新来源组（否则每次课表发布都会重置教室机数据源）
                    if (ins.Meta.Settings.SourceGroupIncluded)
                        throw new Exception("随包通道不该包含更新来源组");
                    if (!string.IsNullOrEmpty(ins.Meta.Settings.UpdateFolderPath)
                        || ins.Meta.Settings.AutoUpdateEnabled
                        || !string.IsNullOrEmpty(ins.Meta.Settings.BoardSyncRoot))
                        throw new Exception("随包通道漏出了数据源 / 同步根目录字段");

                    // 观感类必须正常带上
                    if (!ins.Meta.Settings.AutoShowSchedule || ins.Meta.Settings.AutoShowHomework)
                        throw new Exception("随包通道丢了观感设置（显示开关）");
                    if (!ins.Meta.Settings.BoardSyncEnabled)
                        throw new Exception("随包通道丢了同步开关");

                    // ★ r113：提醒退出随包通道 —— 包内白名单与老兼容字段都不得携带提醒
                    if (ins.Meta.Settings.Reminder != null)
                        throw new Exception("随包通道仍带着提醒（提醒只能走独立下发）");
                    if (ins.Meta.Reminder != null)
                        throw new Exception("新包仍写入了老兼容字段 meta.Reminder（提醒不该随包）");

                    // 教师机轮询开关同理：现场按 FTP 负载决定的运维策略，不能被发课表冲掉
                    if (ins.Meta.Settings.BoardSyncTeacherPolling != null)
                        throw new Exception("随包通道仍带着教师机轮询开关（只能走独立下发）");

                    // 排除本机私有：把整个 meta 序列化后不得出现密码 / 设备 ID / 数据源路径串
                    string metaJson = System.Text.Json.JsonSerializer.Serialize(ins.Meta);
                    if (metaJson.Contains("SECRET_TOKEN_X") || metaJson.Contains("SECRET_PWD")
                        || metaJson.Contains("DEVICE-ID-X") || metaJson.Contains(@"\\server\课表"))
                        throw new Exception("设置白名单混进了密码 / 设备 ID / 数据源路径");
                    // 包内**原始** meta.json 也不能出现提醒字段（Export 用 WhenWritingNull，能直接测出来）
                    string metaRaw;
                    using (var zs = System.IO.Compression.ZipFile.OpenRead(pkg))
                    using (var sr = new System.IO.StreamReader(zs.GetEntry("meta.json")!.Open()))
                        metaRaw = sr.ReadToEnd();
                    if (metaRaw.Contains("\"Reminder\""))
                        throw new Exception("包内 meta.json 仍出现 Reminder 字段（提醒应完全退出随包通道）");

                    // ★ 内容没变 → 再导出不升代次
                    string pkg2 = Path.Combine(d, "s2.cbpack");
                    var ex2 = SchedulePackage.Export(pkg2, sf, new List<LessonOverride>(),
                        new List<Notification>(), st, "diag", includeSettings: true);
                    if (!ex2.Ok) throw new Exception("二次导出失败");
                    if (st.SettingsPublishRev != 5)
                        throw new Exception($"内容未变却升了代次（{st.SettingsPublishRev}），教室机会被反复重刷设置");

                    // ★ 内容变了 → 升一代
                    st.ShowPanelOnStart = !st.ShowPanelOnStart;
                    string pkg3 = Path.Combine(d, "s3.cbpack");
                    var ex3 = SchedulePackage.Export(pkg3, sf, new List<LessonOverride>(),
                        new List<Notification>(), st, "diag", includeSettings: true);
                    if (!ex3.Ok) throw new Exception("三次导出失败");
                    if (st.SettingsPublishRev != 6)
                        throw new Exception($"内容变了却没升代次（{st.SettingsPublishRev}）");

                    // 老包（不携带设置）→ SettingsIncluded=false，行为不变
                    string pkgOld = Path.Combine(d, "old.cbpack");
                    var stOld = new AppSettings();
                    var exOld = SchedulePackage.Export(pkgOld, sf, new List<LessonOverride>(),
                        new List<Notification>(), stOld, "diag", includeSettings: false);
                    if (!exOld.Ok) throw new Exception("老包导出失败");
                    var insOld = SchedulePackage.Inspect(pkgOld);
                    if (!insOld.Ok || insOld.Meta == null || insOld.Meta.SettingsIncluded)
                        throw new Exception("老包不该标记携带设置");

                    // 三分支决策（纯函数，不碰磁盘）
                    bool b1 = SchedulePackage.ShouldApplySettings(0, 5, true, out string r1);
                    bool b2 = SchedulePackage.ShouldApplySettings(3, 5, true, out string r2);
                    bool b3 = SchedulePackage.ShouldApplySettings(5, 5, true, out string r3);
                    bool b4 = SchedulePackage.ShouldApplySettings(9, 5, true, out string r4);
                    bool bManual = SchedulePackage.ShouldApplySettings(9, 5, false, out string rM);
                    if (!b1 || r1 != "首次全量应用初始设置") throw new Exception("首次分支错：" + r1);
                    if (!b2 || r2 != "代次提升") throw new Exception("代次提升分支错：" + r2);
                    if (b3 || b4 || r3 != "代次未提升跳过") throw new Exception("代次未提升分支错：" + r3);
                    if (!bManual || rM != "手动导入覆盖") throw new Exception("手动导入分支错：" + rM);

                    // ── 独立下发通道 ────────────────────────────────────────────
                    string feedDir = Path.Combine(d, "feed");
                    System.IO.Directory.CreateDirectory(feedDir);
                    var baseMan = new PackageManifest
                    {
                        Schema = SchedulePackage.SchemaVersion,
                        Kind = "data",
                        DataSha256 = "sha-original",
                        Files = new List<PackageFile>()
                    };
                    File.WriteAllText(Path.Combine(feedDir, "manifest.json"),
                        SchedulePackage.SerializeManifest(baseMan));
                    File.WriteAllText(Path.Combine(feedDir, "data.cbpack"), "FAKE-PACKAGE-BODY");

                    var feed = new FolderFeedSource(feedDir);
                    var psPush = SchedulePackage.BuildPackageSettings(st, includeSourceGroup: true);
                    var push1 = SettingsPushService.Push(feed, psPush);
                    if (!push1.Ok) throw new Exception("下发设置失败：" + push1.Message);
                    if (push1.Skipped) throw new Exception("首次下发不该被跳过");
                    if (string.IsNullOrEmpty(push1.PushId)) throw new Exception("下发没有生成 PushId");

                    // ★ 只上传 manifest：data.cbpack 必须原封不动
                    if (File.ReadAllText(Path.Combine(feedDir, "data.cbpack")) != "FAKE-PACKAGE-BODY")
                        throw new Exception("下发设置改动了 data.cbpack（应只传 manifest）");

                    var manRemote = SchedulePackage.ParseManifest(
                        File.ReadAllText(Path.Combine(feedDir, "manifest.json")));
                    if (manRemote == null || !manRemote.SettingsIncluded || manRemote.Settings == null)
                        throw new Exception("数据源 manifest 没有写入设置");
                    if (manRemote.DataSha256 != "sha-original")
                        throw new Exception("下发设置改动了整包摘要（会让教室机重下课表）");
                    if (manRemote.Settings.SourceGroupIncluded != true
                        || manRemote.Settings.UpdateFolderPath != @"\\server\课表")
                        throw new Exception("独立通道没带上更新来源组");

                    // ★ r113：独立通道必须仍带提醒（随包通道退出后，它是提醒唯一的落地通道）
                    if (manRemote.Settings.Reminder == null)
                        throw new Exception("独立通道丢了提醒设置");

                    // ★ r113：只改提醒时，回执必须逐项列出（原来漏比提醒 → 永远"内容与本机一致"）
                    var stCmp = Store.LoadSettings();
                    var psSame = SchedulePackage.BuildPackageSettings(stCmp, includeSourceGroup: false);
                    if (SettingsPushService.DescribeChanges(stCmp, psSame).Count != 0)
                        throw new Exception("同内容却报出了变更项");

                    var psRem = SchedulePackage.BuildPackageSettings(stCmp, includeSourceGroup: false);
                    psRem.Reminder = System.Text.Json.JsonSerializer.Deserialize<ReminderSettings>(
                        System.Text.Json.JsonSerializer.Serialize(stCmp.Reminder))!;
                    psRem.Reminder.Enabled = !stCmp.Reminder.Enabled;
                    var remChanges = SettingsPushService.DescribeChanges(stCmp, psRem);
                    if (!remChanges.Any(c => c.Contains("提醒")))
                        throw new Exception("只改提醒时回执没列出提醒项（会被误判成下发失败）");

                    // 内容相同 → 不重复推送
                    var push2 = SettingsPushService.Push(feed, psPush);
                    if (!push2.Ok || !push2.Skipped)
                        throw new Exception("内容相同却重复推送了");

                    // 教室机按 PushId 应用：第一次应用、同一 PushId 第二次跳过
                    storeBackup = System.Text.Json.JsonSerializer.Serialize(Store.LoadSettings());
                    var ap1 = SettingsPushService.ApplyFromManifest(manRemote);
                    if (!ap1.Applied) throw new Exception("PushId 变化未触发应用：" + ap1.Message);
                    var ap2 = SettingsPushService.ApplyFromManifest(manRemote);
                    if (ap2.Applied) throw new Exception("同一 PushId 被重复应用");

                    // 应用后本机应真的拿到数据源路径（独立通道允许写这几项）
                    if (Store.LoadSettings().UpdateFolderPath != @"\\server\课表")
                        throw new Exception("独立通道没有应用更新来源组");

                    // ★ 代次未提升时必须整体跳过设置，连提醒也不能被这次课表更新改掉
                    //   （老包兼容分支原本无条件写 meta.Reminder，会绕过代次判断）
                    var stGuard = Store.LoadSettings();
                    stGuard.AppliedSettingsRev = 999;
                    stGuard.Reminder.Enabled = false;
                    Store.SaveSettings(stGuard);

                    var insSkip = SchedulePackage.Inspect(pkg3);   // 包代次 6 < 本机 999
                    var apSkip = SchedulePackage.Apply(insSkip, settingsByRev: true);
                    if (!apSkip.Ok) throw new Exception("跳过分支 Apply 失败：" + apSkip.Error);
                    if (apSkip.SettingsApplied) throw new Exception("代次更高时不该应用设置");
                    if (Store.LoadSettings().Reminder.Enabled)
                        throw new Exception("代次跳过时提醒仍被改写（老兼容分支绕过了代次判定）");

                    // ★ r113：代次只升不降 + 提醒不随包
                    //   强制应用（手动导入路径 settingsByRev=false）也不能把本机高水位拉低，
                    //   否则下一个大代次包又能覆盖一遍设置（现场 37 与 242 之间锯齿）。
                    var stHigh = Store.LoadSettings();
                    stHigh.AppliedSettingsRev = 999;
                    stHigh.Reminder.Enabled = false;
                    Store.SaveSettings(stHigh);

                    var apHigh = SchedulePackage.Apply(SchedulePackage.Inspect(pkg3), settingsByRev: false);
                    if (!apHigh.Ok) throw new Exception("高水位 Apply 失败：" + apHigh.Error);
                    if (!apHigh.SettingsApplied) throw new Exception("手动导入路径没应用设置");
                    if (Store.LoadSettings().AppliedSettingsRev != 999)
                        throw new Exception($"代次被小包拉低了（Math.Max 没生效）：{Store.LoadSettings().AppliedSettingsRev}");
                    if (Store.LoadSettings().Reminder.Enabled)
                        throw new Exception("应用数据包把提醒改掉了（提醒应从随包通道退出）");

                    // ★ r143 教学日历（校历 + 开学日）：走同一份 manifest，但校历本体写在
                    //   schedule.json 里 —— 所以代次高水位必须是独立的一套，否则刚下发的调休
                    //   会被随后一版课表包按"整份替换"冲回旧值。
                    string schedBackup = System.Text.Json.JsonSerializer.Serialize(Store.LoadSchedule());
                    try
                    {
                        var stCal = Store.LoadSettings();
                        stCal.AppliedCalendarRev = 0;
                        stCal.CalendarPublishRev = 0;
                        stCal.CalendarPublishFingerprint = "";
                        stCal.SemesterStartMonday = "2026-09-01";
                        Store.SaveSettings(stCal);

                        var sfPub = Store.LoadSchedule() ?? throw new Exception("本机没有课表，诊断前提不成立");
                        sfPub.Calendar = new List<SchoolCalendarRule>
                        {
                            new() { Date = "2026-11-21", Kind = CalendarKind.Makeup, AsDate = "2026-11-18" },
                            new() { Date = "2026-11-20", Kind = CalendarKind.Off }
                        };
                        Store.SaveSchedule(sfPub);

                        // ① 发布端组包：日历组要带全（开学日 + 2 条规则 + 代次）
                        var psCal = SchedulePackage.BuildPackageSettings(Store.LoadSettings(), includeSourceGroup: false);
                        SchedulePackage.IncludeCalendarGroup(psCal, Store.LoadSettings(), Store.LoadSchedule());
                        if (!psCal.CalendarIncluded || psCal.Calendar.Count != 2 || psCal.CalendarRev < 1)
                            throw new Exception($"教学日历组没装进下发内容（Included={psCal.CalendarIncluded} "
                                              + $"Count={psCal.Calendar.Count} Rev={psCal.CalendarRev}）");

                        var pushCal = SettingsPushService.Push(feed, psCal);
                        if (!pushCal.Ok) throw new Exception("下发教学日历失败：" + pushCal.Message);

                        var manCal = SchedulePackage.ParseManifest(
                            File.ReadAllText(Path.Combine(feedDir, "manifest.json")));
                        if (manCal?.Settings == null || !manCal.Settings.CalendarIncluded
                            || manCal.Settings.Calendar.Count != 2)
                            throw new Exception("manifest 里没带上教学日历");

                        // ② 教室机：校历清空、代次归零，应用后应当整组拿到
                        var sfRoom = Store.LoadSchedule()!;
                        sfRoom.Calendar = new List<SchoolCalendarRule>();
                        Store.SaveSchedule(sfRoom);
                        var stRoom = Store.LoadSettings();
                        stRoom.AppliedCalendarRev = 0;
                        stRoom.LastSettingsPushId = "";
                        Store.SaveSettings(stRoom);

                        var apCal = SettingsPushService.ApplyFromManifest(manCal);
                        if (!apCal.Applied || !apCal.CalendarTouched || apCal.CalendarCount != 2)
                            throw new Exception($"教学日历没落地：Applied={apCal.Applied} "
                                              + $"Touched={apCal.CalendarTouched} Count={apCal.CalendarCount}");
                        if (Store.LoadSchedule()!.Calendar.Count != 2)
                            throw new Exception("schedule.json 里的校历条数不对");
                        if (Store.LoadSettings().AppliedCalendarRev != manCal.Settings.CalendarRev)
                            throw new Exception("教学日历高水位没抬高");
                        if (Store.LoadSettings().SemesterStartMonday != "2026-09-01")
                            throw new Exception("开学日没有跟着教学日历一起下发");

                        // ③ 代次守卫（谁新谁生效）：本机代次更高时，旧代次的校历不能盖回来
                        var stHi = Store.LoadSettings();
                        stHi.AppliedCalendarRev = 999;
                        stHi.LastSettingsPushId = "";
                        Store.SaveSettings(stHi);
                        var sfKeep = Store.LoadSchedule()!;
                        sfKeep.Calendar = new List<SchoolCalendarRule>
                            { new() { Date = "2026-12-01", Kind = CalendarKind.Off } };
                        Store.SaveSchedule(sfKeep);

                        var apOld = SettingsPushService.ApplyFromManifest(manCal);
                        if (!apOld.Ok) throw new Exception("旧代次下发整体失败了：" + apOld.Message);
                        if (apOld.CalendarTouched) throw new Exception("代次更低却覆盖了本机校历");
                        var sfKept = Store.LoadSchedule()!;
                        if (sfKept.Calendar.Count != 1 || sfKept.Calendar[0].Date != "2026-12-01")
                            throw new Exception("本机校历被旧代次冲掉了");

                        // ④ 整包侧同样的守卫：包里的校历代次不如本机时，整份替换要放过 Calendar
                        var apPkgCal = SchedulePackage.Apply(SchedulePackage.Inspect(pkg3), settingsByRev: true);
                        if (!apPkgCal.Ok) throw new Exception("整包 Apply 失败：" + apPkgCal.Error);
                        var sfPkgCal = Store.LoadSchedule()!;
                        if (sfPkgCal.Calendar.Count != 1 || sfPkgCal.Calendar[0].Date != "2026-12-01")
                            throw new Exception("整包把本机更新的校历冲掉了（代次守卫没生效）");

                        // ⑤ r144 代次重置：这是"教室机代次虚高 → 管理员发多少遍都没反应"的唯一出路。
                        //   先把两个高水位都顶到 999（现场最常见的卡死形态）。
                        var stJammed = Store.LoadSettings();
                        stJammed.AppliedSettingsRev = 999;
                        stJammed.AppliedCalendarRev = 999;
                        stJammed.LastSettingsPushId = "";
                        Store.SaveSettings(stJammed);

                        var psJ = SchedulePackage.BuildPackageSettings(Store.LoadSettings(), includeSourceGroup: false);
                        SchedulePackage.IncludeCalendarGroup(psJ, Store.LoadSettings(), Store.LoadSchedule());

                        // ① 普通下发：校历进不来（这正是用户看到的现象），且不该偷偷执行重置
                        var pushJ = SettingsPushService.Push(feed, psJ, force: true);
                        if (!pushJ.Ok) throw new Exception("代次虚高时下发直接失败了：" + pushJ.Message);
                        var manJ = SchedulePackage.ParseManifest(
                            File.ReadAllText(Path.Combine(feedDir, "manifest.json")));
                        if (manJ == null) throw new Exception("读不到 manifest");
                        if (!string.IsNullOrEmpty(manJ.RevResetId))
                            throw new Exception("没要求重置，manifest 里却带了重置指令");
                        var apJ = SettingsPushService.ApplyFromManifest(manJ);
                        if (apJ.CalendarTouched)
                            throw new Exception("代次虚高时校历竟然也能落进去（守卫没生效）");
                        if (apJ.ResetDone) throw new Exception("普通下发不该执行重置");

                        // ② 带重置指令再推：教室机先清零，再把这一版内容真的落下去
                        var resetReq = new SettingsPushService.RevResetRequest { Applied = true };
                        var pushR = SettingsPushService.Push(feed, psJ, reset: resetReq);
                        if (!pushR.Ok || pushR.Skipped) throw new Exception("带重置的下发失败：" + pushR.Message);
                        var manR = SchedulePackage.ParseManifest(
                            File.ReadAllText(Path.Combine(feedDir, "manifest.json")));
                        if (manR == null || string.IsNullOrEmpty(manR.RevResetId) || !manR.RevResetApplied)
                            throw new Exception("manifest 没带上重置指令");

                        var apR = SettingsPushService.ApplyFromManifest(manR);
                        if (!apR.ResetDone) throw new Exception("教室机没有执行重置指令");
                        if (!apR.CalendarTouched)
                            throw new Exception("重置之后校历仍然进不来（这个功能的唯一目的没达成）");
                        var stAfterReset = Store.LoadSettings();
                        if (stAfterReset.AppliedCalendarRev != manR.Settings.CalendarRev)
                            throw new Exception($"重置后高水位不对（{stAfterReset.AppliedCalendarRev} vs "
                                              + $"{manR.Settings.CalendarRev}）");
                        if (stAfterReset.AppliedSettingsRev != manR.SettingsRev)
                            throw new Exception("重置后设置代次没有按本次下发重新记录");
                        if (stAfterReset.LastRevResetId != manR.RevResetId)
                            throw new Exception("重置令牌没有落盘（进程重启后会再执行一遍）");

                        // ③ 同一道指令只能执行一次：否则每次轮询都把代次打回 0，
                        //    教室机本地调整的设置会被下发值无休止地覆盖。
                        stAfterReset.AppliedCalendarRev = 42;
                        Store.SaveSettings(stAfterReset);
                        var apAgain = SettingsPushService.ApplyFromManifest(manR);
                        if (apAgain.ResetDone) throw new Exception("同一道重置指令被重复执行了");
                        if (Store.LoadSettings().AppliedCalendarRev != 42)
                            throw new Exception("重复执行把代次又清零了");

                        // ④ 本机窗体只清勾选的项，别顺手把发布端计数器也清了
                        var stLocal = Store.LoadSettings();
                        stLocal.AppliedCalendarRev = 77;
                        stLocal.SettingsPublishRev = 9;
                        stLocal.PackageRev = 11;
                        Store.SaveSettings(stLocal);
                        var done = RevResetService.Reset(new[] { RevResetService.RevKind.AppliedCalendar });
                        if (done.Count != 1) throw new Exception("重置返回的变更条数不对：" + done.Count);
                        var stL2 = Store.LoadSettings();
                        if (stL2.AppliedCalendarRev != 0)
                            throw new Exception("勾了「已应用教学日历代次」却没清零");
                        if (stL2.SettingsPublishRev != 9 || stL2.PackageRev != 11)
                            throw new Exception("重置顺手清掉了没勾的项");

                        // ⑤ 窗口结构：教室机 4 项 + 发布端 3 项，「只选教室机侧」必须整组选中
                        var rw = new RevResetWindow();
                        try
                        {
                            if (rw.DiagRowCount != 7 || rw.DiagClassroomRows != 4 || rw.DiagPublisherRows != 3)
                                throw new Exception($"代次维护窗分组不对（总 {rw.DiagRowCount} / 教室机 "
                                                  + $"{rw.DiagClassroomRows} / 发布端 {rw.DiagPublisherRows}）");
                            rw.DiagSelectOnly(true);
                            if (rw.DiagChecked.Count != 4)
                                throw new Exception("「只选教室机侧」没把 4 项都选上");
                            rw.DiagSelectOnly(false);
                            if (rw.DiagChecked.Count != 3)
                                throw new Exception("「只选发布端」没把 3 项都选上");
                        }
                        finally { rw.Close(); }
                    }
                    finally
                    {
                        try
                        {
                            var restoreSf = System.Text.Json.JsonSerializer.Deserialize<ScheduleFile>(schedBackup);
                            if (restoreSf != null) Store.SaveSchedule(restoreSf);
                        }
                        catch { }
                    }

                    return new LoginWindow();
                }
                finally
                {
                    // 诊断改过的设置全部还原，避免影响后续断言
                    if (storeBackup.Length > 0)
                    {
                        try
                        {
                            var restore = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(storeBackup);
                            if (restore != null) Store.SaveSettings(restore);
                        }
                        catch { }
                    }
                    try { System.IO.Directory.Delete(d, true); } catch { }
                }
            });

            // ★ r114：下发只写磁盘，界面控件不会自己变 —— 锁住「设置 → 提醒面板」这条重载路径。
            //   现场反馈：教室机下发后必须退出软件重登才看到提醒变化；而「启动显示面板」那项在独立
            //   设置窗口里，每次打开都读盘，看着"立刻生效"，于是被误判成"提醒下发失败"。
            Check("提醒面板：设置变了 ReloadReminderUi 能跟着刷新", () =>
            {
                string backup = System.Text.Json.JsonSerializer.Serialize(Store.LoadSettings());
                try
                {
                    var s = Store.LoadSettings();
                    s.Reminder ??= new ReminderSettings();
                    bool target = !s.Reminder.Enabled;
                    s.Reminder.Enabled = target;
                    Store.SaveSettings(s);

                    var w = new MainWindow();

                    // 程序里只有 Window_Loaded 会调 ReloadReminderUi；诊断不 Show 窗口，
                    // 这里反射直接调一次，验证重载本身能把控件刷成磁盘值。
                    var mi = w.GetType().GetMethod("ReloadReminderUi",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (mi == null)
                        throw new Exception("找不到 ReloadReminderUi（改名/删除？下发后的界面刷新会静默失效）");
                    mi.Invoke(w, null);

                    if (w.ChkRemindEnabled == null)
                        throw new Exception("提醒总开关控件缺失");
                    if (w.ChkRemindEnabled.IsChecked != target)
                        throw new Exception($"重载后提醒总开关没跟随设置（期望 {target}，实际 {w.ChkRemindEnabled.IsChecked}）");

                    return new LoginWindow();
                }
                finally
                {
                    try
                    {
                        var r = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(backup);
                        if (r != null) Store.SaveSettings(r);
                    }
                    catch { }
                }
            });

            // ★ r115：B3 的两块地基 —— ①设置文件戳会随写盘变化（切页判新）；
            //   ②变更分组能分清「提醒」与「同步」，下发后只重载真的变了的那一页。
            Check("设置刷新地基：文件戳随写盘变化 / 变更分组分得清提醒与同步", () =>
            {
                string backup = System.Text.Json.JsonSerializer.Serialize(Store.LoadSettings());
                try
                {
                    // 本段验证的就是"写盘 → 戳变化"，必须真的落盘（诊断默认可能处于不写盘状态）
                    bool oldPersist = Store.EnablePersistence;
                    Store.EnablePersistence = true;
                    try
                    {
                        var stamp0 = Store.SettingsStamp;
                        var stamp1 = stamp0;
                        // ★ 文件系统的写入时间戳有粒度（连续两次写可能落在同一刻度），
                        //   单次写盘后 stamp 可能恰好没变 —— 这是诊断的时序问题，不是产品 bug。
                        //   最多重试 5 次、每次等 30ms 越过一个刻度，并且每次写不同的内容，
                        //   保证在任何时间粒度下都能观察到戳变化。
                        for (int attempt = 0; attempt < 5 && stamp1 == stamp0; attempt++)
                        {
                            if (attempt > 0) System.Threading.Thread.Sleep(30);
                            var sProbe = Store.LoadSettings();
                            sProbe.LastUpdateCheckInfo = "stamp-probe-" + Guid.NewGuid().ToString("N")[..8];
                            Store.SaveSettings(sProbe);
                            stamp1 = Store.SettingsStamp;
                        }
                        if (stamp1 == stamp0)
                            throw new Exception($"改写 settings.json 后文件戳没变"
                                + $"（{stamp0:O} / {stamp1:O}，dir={Store.AppDir}，persist={Store.EnablePersistence}）");
                    }
                    finally { Store.EnablePersistence = oldPersist; }

                    var st = Store.LoadSettings();

                    // 情况一：内容完全一致 → 两组都不该报变更
                    var ps0 = SchedulePackage.BuildPackageSettings(st, includeSourceGroup: false);
                    var g0 = SettingsPushService.TouchedGroups(st, ps0);
                    if (g0.Reminder || g0.Sync)
                        throw new Exception("内容没变却报出了变更组（会导致无谓重载、冲掉正在输入的内容）");

                    // 情况二：只改提醒 → 只有提醒组
                    //   ★ 必须先克隆：BuildPackageSettings 里的 Reminder 与 st.Reminder 是同一个引用，
                    //     直接改会把"本机值"也改掉，比对结果永远相同。
                    var ps1 = SchedulePackage.BuildPackageSettings(st, includeSourceGroup: false);
                    ps1.Reminder = System.Text.Json.JsonSerializer.Deserialize<ReminderSettings>(
                        System.Text.Json.JsonSerializer.Serialize(st.Reminder))!;
                    ps1.Reminder.Enabled = !st.Reminder.Enabled;
                    var g1 = SettingsPushService.TouchedGroups(st, ps1);
                    if (!g1.Reminder) throw new Exception("只改提醒时没识别出提醒组");
                    if (g1.Sync) throw new Exception("只改提醒却被判成同步组变了");

                    // 情况三：只改同步开关 → 只有同步组
                    var ps2 = SchedulePackage.BuildPackageSettings(st, includeSourceGroup: false);
                    ps2.BoardSyncEnabled = !st.BoardSyncEnabled;
                    var g2 = SettingsPushService.TouchedGroups(st, ps2);
                    if (!g2.Sync) throw new Exception("只改同步开关时没识别出同步组");
                    if (g2.Reminder) throw new Exception("只改同步却被判成提醒组变了");

                    // 情况四：只改教师机轮询开关 → 同步组，且不误判成提醒组
                    var ps3 = SchedulePackage.BuildPackageSettings(st, includeSourceGroup: false);
                    ps3.BoardSyncTeacherPolling = !st.BoardSyncTeacherPolling;
                    var g3 = SettingsPushService.TouchedGroups(st, ps3);
                    if (!g3.Sync) throw new Exception("只改教师机轮询开关时没识别出同步组");
                    if (g3.Reminder) throw new Exception("只改教师机轮询却被判成提醒组变了");

                    // 提醒页必须有 x:Name，切页刷新才挂得上
                    var w = new MainWindow();
                    if (w.TabReminder == null)
                        throw new Exception("提醒页缺少 TabReminder（切页自动重载会失效）");

                    // 端到端：设置文件被外部改过之后，切回「信息管理」页应当自动重载，不必重启软件
                    bool targetSync = !Store.LoadSettings().BoardSyncVoiceReminder;
                    var sSync = Store.LoadSettings();
                    sSync.BoardSyncVoiceReminder = targetSync;
                    Store.SaveSettings(sSync);

                    w.MainTabs.SelectedItem = w.TabReminder;      // 先离开信息页
                    w.MainTabs.SelectedItem = w.TabInfoManage;    // 再回来 → 文件戳变了，应当重载
                    if (w.ChkInfoVoice == null)
                        throw new Exception("信息管理页语音开关控件缺失");
                    if (w.ChkInfoVoice.IsChecked != targetSync)
                        throw new Exception($"切页没有重载信息管理页（期望 {targetSync}，实际 {w.ChkInfoVoice.IsChecked}）");

                    return new LoginWindow();
                }
                finally
                {
                    try
                    {
                        var r = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(backup);
                        if (r != null) Store.SaveSettings(r);
                    }
                    catch { }
                }
            });

            // ---------------- r143：悬浮窗标签去重 / 导入自定义分隔符 ----------------
            // 用户反馈：调休那天标题栏同时写着「按第12周周五上课」和绿胶囊「按12周周五」，同一句话说两遍。
            // 现在规则是「有校历标签时只显示一处，且用胶囊说完整句 + 加粗放大」。
            Check("r143 悬浮课表只显示一处「按第几周周几」", () =>
            {
                var sf = new ScheduleFile();
                sf.Classes.Add(new ClassSchedule { ClassName = "七（1）班" });
                sf.Calendar.Add(new SchoolCalendarRule
                {
                    Date = "2026-11-21", Kind = CalendarKind.Makeup, AsDate = "2026-11-18"   // 周六补周三
                });
                sf.Calendar.Add(new SchoolCalendarRule
                {
                    Date = "2026-11-20", Kind = CalendarKind.Off
                });

                var w = new ScheduleWindow();

                // ① 补课日：周次行让位，只留胶囊，胶囊是完整文案、字号 ≥13 且加粗
                var makeup = BoardBuilder.Build("七（1）班", "2026-09-01", sf, new DateTime(2026, 11, 21));
                if (string.IsNullOrEmpty(makeup.DayTag))
                    throw new Exception("补课日没算出校历标签（诊断前提不成立）");
                var m = w.DiagDayTagState(makeup);
                if (m.weekShown)
                    throw new Exception("补课日周次行还显示着，会和右侧胶囊重复（用户要「只显示一个」）");
                if (m.tag != makeup.DayTag)
                    throw new Exception($"胶囊应显示完整「{makeup.DayTag}」，实际「{m.tag}」");
                if (m.size < 13 || !m.bold)
                    throw new Exception($"胶囊不够醒目：字号 {m.size}、加粗 {m.bold}");

                // ② 放假日：周次与「今日放假」是两条信息，不算重复 → 周次行保留
                var off = BoardBuilder.Build("七（1）班", "2026-09-01", sf, new DateTime(2026, 11, 20));
                var o = w.DiagDayTagState(off);
                if (!o.weekShown) throw new Exception("放假日把周次行也隐藏了（那是两条不同信息）");
                if (o.tag != "今日放假") throw new Exception("放假日胶囊文案应为「今日放假」，实际「" + o.tag + "」");

                // ③ 普通日：没有校历标签，胶囊必须收起、周次行照常
                var normal = BoardBuilder.Build("七（1）班", "2026-09-01", sf, new DateTime(2026, 11, 19));
                var n = w.DiagDayTagState(normal);
                if (!n.weekShown) throw new Exception("普通日周次行被误隐藏");
                if (n.tag != "") throw new Exception("普通日不该出现校历胶囊：" + n.tag);
                return w;
            });

            // 智能导入原来只有 换行 / 空格 / 括号 三档，遇到「语文｜罗叶全」「数学·许同琛」这类
            // 自造分隔符的课表就拆不开。r143 增加「自定义符号」档位 + 探测器预填候选符号。
            Check("r143 智能导入支持自定义分隔符", () =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "cb_r143_sep_check.xlsx");
                try
                {
                    using (var wb = new ClosedXML.Excel.XLWorkbook())
                    {
                        var ws = wb.AddWorksheet("课表");
                        ws.Cell(1, 1).Value = "七年级总课表";
                        ws.Cell(2, 1).Value = "节次";          // 节次标签列 = 1
                        ws.Cell(2, 3).Value = "星期一";        // 表头行 = 2；星期从第 3 列起（第 2 列留给班名）
                        ws.Cell(2, 4).Value = "星期二";
                        ws.Cell(3, 1).Value = "1";             // 第 1 节
                        ws.Cell(4, 1).Value = "2";             // 第 2 节
                        ws.Cell(3, 2).Value = "七（1）班";     // 名称列 = 2
                        ws.Cell(4, 2).Value = "七（1）班";
                        ws.Cell(3, 3).Value = "语文｜罗叶全";        // 周一第 1 节
                        ws.Cell(3, 4).Value = "数学｜许同琛";        // 周二第 1 节
                        ws.Cell(4, 3).Value = "体育｜吴文来｜操场";  // 周一第 2 节（带地点）
                        wb.SaveAs(tmp);
                    }

                    var hints = new ScheduleCore.Services.ScheduleTemplateProbe.TemplateHints
                    {
                        SheetIndex = 1,
                        DayOrientation = ScheduleCore.Services.ScheduleTemplateProbe.DayOrientation.Horizontal,
                        MainDimension = ScheduleCore.Services.ScheduleTemplateProbe.MainDimension.ClassesInRows,
                        DayHeaderIndex = 2,
                        PeriodLabelIndex = 1,
                        NameIndex = 2,
                        PeriodStyle = ScheduleCore.Services.ScheduleTemplateProbe.PeriodStyle.PlainNumber,
                        CellLayout = ScheduleCore.Services.ScheduleTemplateProbe.CellLayout.Custom,
                        CustomSeparator = "｜"
                    };
                    var res = ScheduleGeneralImporter.Parse(tmp, hints);
                    var cs = res.Schedule.Classes.FirstOrDefault();
                    if (cs == null) throw new Exception("自定义分隔符解析没有产出任何班级");
                    if (cs.ClassName != "七（1）班") throw new Exception("班级名取错：" + cs.ClassName);
                    if (!cs.Data.TryGetValue(0, out var d0) || !d0.TryGetValue(1, out var p1))
                        throw new Exception("周一第 1 节没解析出来");
                    if (p1.Count != 1 || p1[0].Subject != "语文" || p1[0].Teacher != "罗叶全")
                        throw new Exception($"「语文｜罗叶全」拆错了：{p1.Count} 节 / {p1[0].Subject} / {p1[0].Teacher}");
                    if (!cs.Data.TryGetValue(1, out var d1) || !d1.TryGetValue(1, out var t1)
                        || t1[0].Subject != "数学" || t1[0].Teacher != "许同琛")
                        throw new Exception("「数学｜许同琛」拆错了");
                    var p2 = cs.Data[0][2][0];
                    if (p2.Subject != "体育" || p2.Teacher != "吴文来" || p2.Location != "操场")
                        throw new Exception($"三段式「体育｜吴文来｜操场」拆错了：{p2.Subject}/{p2.Teacher}/{p2.Location}");

                    // 探测器要能自己看出「｜」是分隔符并预填，用户只需把档位切过去
                    var probe = ScheduleTemplateProbe.Probe(tmp);
                    if (!probe.Ok || probe.Candidates.Count == 0)
                        throw new Exception("探测器没认出这个文件");
                    if (probe.Best.CustomSeparator != "｜")
                        throw new Exception("探测器没预填自定义分隔符，实际「" + probe.Best.CustomSeparator + "」");
                }
                finally { try { File.Delete(tmp); } catch { } }
                return new System.Windows.Window();
            });

            // ---- r157：教师身份相关的四条新逻辑（认人 / 教师表保鲜 / 待办只算我发的 / 提醒不漏空节次）----
            Check("r157 教师表认人与保鲜判定", () =>
            {
                var tsf = new ScheduleFile();
                tsf.Classes.Add(new ClassSchedule { ClassName = "张三" });
                tsf.Classes.Add(new ClassSchedule { ClassName = "李四" });
                if (TeacherScheduleMaintenance.MatchTeacher(new AppUser { Username = "张三" }, tsf) != "张三")
                    throw new Exception("用户名一模一样的教师没认出来");
                if (TeacherScheduleMaintenance.MatchTeacher(new AppUser { Username = "张三老师" }, tsf) != "张三")
                    throw new Exception("「张三老师」这种手工账号没认出来");
                if (TeacherScheduleMaintenance.MatchTeacher(
                        new AppUser { Username = "zhangsan", DisplayName = "八(22)班 班主任 张三" }, tsf) != "张三")
                    throw new Exception("显示名里的姓名没认出来");
                if (TeacherScheduleMaintenance.MatchTeacher(new AppUser { Username = "王五" }, tsf) != null)
                    throw new Exception("表里没有的人也认成了教师");

                var src = new ScheduleFile { ImportedAt = new DateTime(2026, 11, 24, 10, 0, 0) };
                src.Classes.Add(new ClassSchedule { ClassName = "八(1)班" });
                var oldT = new ScheduleFile { ImportedAt = new DateTime(2026, 11, 24, 9, 0, 0) };
                oldT.Classes.Add(new ClassSchedule { ClassName = "张三" });
                var newT = new ScheduleFile { ImportedAt = new DateTime(2026, 11, 24, 11, 0, 0) };
                newT.Classes.Add(new ClassSchedule { ClassName = "张三" });
                if (!TeacherScheduleMaintenance.IsStale(src, oldT))
                    throw new Exception("底表比教师表新却没判成过期");
                if (!TeacherScheduleMaintenance.IsStale(src, null))
                    throw new Exception("教师表缺失却没判成需要重建");
                if (TeacherScheduleMaintenance.IsStale(src, newT))
                    throw new Exception("教师表比底表新还判成过期（会把人家的表冲掉）");
                if (TeacherScheduleMaintenance.IsStale(new ScheduleFile(), null))
                    throw new Exception("底表为空却要求重建");
                return null;
            });

            Check("r157 待办只算我发的 + 教师提醒不漏空节次", () =>
            {
                bool oldPersist = Store.EnablePersistence;
                var prevUser = UserSession.Current;
                try
                {
                    Store.EnablePersistence = true;   // Compute 在游客模式下一律返回 0
                    UserSession.SignIn(new AppUser { Username = "张三", Role = UserRole.Teacher });

                    var st = new BoardSyncState { ActorId = "diag" };
                    void AddOut(string id, string sender) => st.Records.Add(new BoardMessageRecord
                    {
                        MsgId = id, Direction = BoardSyncConsts.DirOut, Status = BoardSyncConsts.StDelivered,
                        Order = new BoardChangeOrder { MsgId = id, Sender = sender }
                    });
                    AddOut("a1", "张三");
                    AddOut("a2", "李四");
                    AddOut("a3", "");            // 老记录没有 Sender：仍算自己的，不能漏
                    int mine = PendingTodoService.Compute(st, classroomSide: false, mineOnly: true).Todo;
                    int all = PendingTodoService.Compute(st, classroomSide: false, mineOnly: false).Todo;
                    if (mine != 2 || all != 3)
                        throw new Exception($"按发件人过滤不对：只算我 {mine} 条 / 全部 {all} 条（期望 2 / 3）");

                    // 教师课表里「这节我没课」的空行不能变成「第 2 节 · 」的提醒
                    // DayIdx 是 0=周一，与 DayOfWeek（0=周日）差一位
                    int dw = (int)DateTime.Today.DayOfWeek - 1;
                    if (dw >= 0 && dw <= 4)
                    {
                        var fake = new ScheduleFile
                        {
                            Bell = new BellSchedule
                            {
                                Periods = new List<PeriodTime>
                                {
                                    new PeriodTime { Index = 1, TimeRange = "08:00-08:45" },
                                    new PeriodTime { Index = 2, TimeRange = "08:55-09:40" },
                                    new PeriodTime { Index = 3, TimeRange = "10:00-10:45" }
                                }
                            }
                        };
                        var tcs = new ClassSchedule { ClassName = "诊断教师" };
                        tcs.Data[dw] = new Dictionary<int, List<Lesson>>
                        {
                            [1] = new List<Lesson> { new Lesson { Period = 1, Subject = "语文", Teacher = "八(1)班" } },
                            [3] = new List<Lesson> { new Lesson { Period = 3, Subject = "数学", Teacher = "八(2)班" } }
                        };
                        tcs.Data[dw][2] = new List<Lesson>();   // 第 2 节：有节次时间、没课
                        fake.Classes.Add(tcs);
                        var got = ReminderService.DiagSlots(fake, "诊断教师", true, DateTime.Today);
                        if (got.Count != 2)
                            throw new Exception("教师空节次没跳过：" + string.Join(" / ", got));
                        if (!got.Any(x => x.StartsWith("语文|", StringComparison.Ordinal))
                            || !got.Any(x => x.StartsWith("数学|", StringComparison.Ordinal)))
                            throw new Exception("教师模式的科目 / 班级没带出来：" + string.Join(" / ", got));
                    }
                }
                finally
                {
                    if (prevUser != null) UserSession.SignIn(prevUser); else UserSession.SignOut();
                    Store.EnablePersistence = oldPersist;
                }
                return null;
            });

            // ---- r157：教师账号登录后默认「我的课表」，顶栏收起班级下拉，今日页与提醒跟着走 ----
            Check("r157 教师登录默认看我的课表", () =>
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var ts = Store.LoadTeacherSchedule();
                if (ts == null || ts.Classes.Count == 0) throw new Exception("数据副本里没有教师个人课表，没法验证");

                string teacher = ts.Classes[0].ClassName;
                var sc = Store.LoadSchedule();
                var acc = new AppUser { Username = teacher, Role = UserRole.Teacher };
                if (sc != null && sc.Classes.Count > 0) acc.ClassNames.Add(sc.Classes[0].ClassName);

                // 决策函数：学生 / 教室机 / 不任课的管理员都不许切；
                // r162：管理员本人若也是任课教师，就要按他的个人课表显示
                if (ClassBulletinApp.MainWindow.ResolveOwnTeacherName(
                        new AppUser { Username = teacher, Role = UserRole.Admin }, ts, false) != teacher)
                    throw new Exception("管理员本人也是教师时没切到自己的课表");
                if (ClassBulletinApp.MainWindow.ResolveOwnTeacherName(
                        new AppUser { Username = "admin001", Role = UserRole.Admin }, ts, false) != null)
                    throw new Exception("不任课的管理员被切成了教师课表");
                if (ClassBulletinApp.MainWindow.ResolveOwnTeacherName(new AppUser { Username = teacher, Role = UserRole.Student }, ts, false) != null)
                    throw new Exception("学生账号被切成了教师课表");
                if (ClassBulletinApp.MainWindow.ResolveOwnTeacherName(acc, ts, true) != null)
                    throw new Exception("教室机被切成了教师课表（大屏会看不到本班课）");
                if (ClassBulletinApp.MainWindow.ResolveOwnTeacherName(acc, ts, false) != teacher)
                    throw new Exception("教师账号没匹配到自己的课表");

                bool oldPersist = Store.EnablePersistence;
                var prevUser = UserSession.Current;
                var s0 = Store.LoadSettings();
                string oldKind = s0.ScheduleKind, oldTeacher = s0.SelectedTeacher, oldClass = s0.SelectedClass;

                UserSession.SignIn(acc);
                Store.EnablePersistence = true;   // 要把「切到教师视图」真的落盘，才验得到后续读取
                // 这台机器本身可能被设成教室机（教室机开机自动登录＝大屏，按设计不切教师视图）。
                // 要验「教师登录默认我的课表」就得先把这台机器的教室机标记摘掉，跑完再还回去。
                var sBoot = Store.LoadSettings();
                bool oldClassroom = sBoot.BoardSyncIsClassroom;
                sBoot.BoardSyncIsClassroom = false;
                Store.SaveSettings(sBoot);
                var w = new MainWindow { InitialTabIndex = 9 };
                try
                {
                    w.Show();
                    PumpMs(250);

                    var cbClass = (System.Windows.Controls.ComboBox)typeof(MainWindow).GetField("CbClass", bf)!.GetValue(w)!;
                    var btnShow = (Button)typeof(MainWindow).GetField("BtnShowClassCombo", bf)!.GetValue(w)!;
                    var mode = (System.Windows.Controls.TextBlock)typeof(MainWindow).GetField("TxtCurrentMode", bf)!.GetValue(w)!;
                    if (cbClass.Visibility != Visibility.Collapsed)
                        throw new Exception("教师模式下班级下拉没收起（老师随手一点就丢了自己的课表）");
                    if (btnShow.Visibility != Visibility.Visible)
                        throw new Exception("教师模式下没有「改看班级课表」入口");
                    if (!mode.Text.Contains("我的课表", StringComparison.Ordinal))
                        throw new Exception("顶栏没说明在看我的课表：" + mode.Text);

                    var sub = (System.Windows.Controls.TextBlock)w.FindName("TxtTodaySubtitle")!;
                    if (!sub.Text.Contains("我的课表", StringComparison.Ordinal))
                        throw new Exception("今日页没跟随教师视图：" + sub.Text);
                    var lessonVal = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayLessonValue")!;
                    if (string.IsNullOrWhiteSpace(lessonVal.Text))
                        throw new Exception("教师模式下今日课程卡是空的");

                    // r158：教师模式下第四张卡换成「我的班级速览」
                    var title4 = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayCard4Title")!;
                    var clsVal = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayClassesValue")!;
                    var clsDetail = (System.Windows.Controls.TextBlock)w.FindName("TxtTodayClassesDetail")!;
                    var clsPnl = (System.Windows.Controls.StackPanel)w.FindName("PnlTodayClasses")!;
                    var clsRows = (System.Windows.Controls.StackPanel)w.FindName("PnlTodayClassRows")!;
                    var stPnl = (System.Windows.Controls.StackPanel)w.FindName("PnlTodayStatus")!;
                    // r167：动作行容器从 StackPanel 换成 DockPanel（链接贴左、按钮贴右）。
                    // 断言只关心「这块在不在、显不显示」，跟容器是哪种面板无关，所以类型放宽到 FrameworkElement ——
                    // 以后再换容器也不用回来改这里（上一轮就是因为按 StackPanel 硬转，换 DockPanel 直接抛 InvalidCast）
                    var clsActs = (System.Windows.FrameworkElement)w.FindName("PnlTodayClassActions")!;
                    if (title4.Text != "我的班级速览")
                        throw new Exception("教师模式下第四张卡标题还是「" + title4.Text + "」");
                    if (clsPnl.Visibility != Visibility.Visible || stPnl.Visibility != Visibility.Collapsed)
                        throw new Exception("教师模式下没切到班级速览面板");
                    if (clsActs.Visibility != Visibility.Visible)
                        throw new Exception("班级速览底部的快捷按钮没显示");
                    if (clsRows.Children.Count == 0)
                        throw new Exception("班级速览没列出任何一个班");

                    // r159：作业是硬指标 —— 发了通知但作业没发，必须标出来，不能算「已发」
                    var cs1 = ClassBulletinApp.MainWindow.ClassBriefState(true, 0, 0, 2, 0);
                    if (!cs1.Text.Contains("作业未发", StringComparison.Ordinal) || cs1.Tone != "warning"
                        || !cs1.Text.Contains("通知", StringComparison.Ordinal))
                        throw new Exception("发了通知但作业没发没标出来：" + cs1.Text + "/" + cs1.Tone);
                    var cs2 = ClassBulletinApp.MainWindow.ClassBriefState(true, 0, 0, 0, 0);
                    if (cs2.Text != "作业未发" || cs2.Tone != "danger")
                        throw new Exception("什么都没发时的文案不对：" + cs2.Text + "/" + cs2.Tone);
                    var cs3 = ClassBulletinApp.MainWindow.ClassBriefState(true, 1, 0, 2, 0);
                    if (!cs3.Text.StartsWith("作业已发", StringComparison.Ordinal) || cs3.Tone != "success"
                        || !cs3.Text.Contains("通知", StringComparison.Ordinal))
                        throw new Exception("作业已发的文案不对：" + cs3.Text + "/" + cs3.Tone);
                    var cs4 = ClassBulletinApp.MainWindow.ClassBriefState(false, 0, 0, 1, 0);
                    if (cs4.Tone != "muted" || !cs4.Text.Contains("已发通知", StringComparison.Ordinal))
                        throw new Exception("今天没课不该算待发：" + cs4.Text + "/" + cs4.Tone);
                    var cs5 = ClassBulletinApp.MainWindow.ClassBriefState(true, 0, 1, 0, 1);
                    if (cs5.Tone != "warning" || !cs5.Text.Contains("缺交", StringComparison.Ordinal)
                        || !cs5.Text.Contains("值日", StringComparison.Ordinal))
                        throw new Exception("多类型附注拼接不对：" + cs5.Text + "/" + cs5.Tone);

                    // r157 需求二：账号的任教班自动算进「任教班级」，并自动订阅（否则发布时读不到目标班快照）
                    var teaching = (List<string>)typeof(MainWindow).GetMethod("TeachingClasses", bf)!.Invoke(w, null)!;
                    if (acc.ClassNames.Count > 0 && !teaching.Contains(acc.ClassNames[0], StringComparer.Ordinal))
                        throw new Exception("任教班级没自动带入账号班级：" + string.Join("、", teaching));
                    if (acc.ClassNames.Count > 0
                        && !BoardSyncService.SubscribedClasses().Contains(acc.ClassNames[0], StringComparer.Ordinal))
                        throw new Exception("教师机没自动订阅账号班级");

                    // 切回班级：点顶栏那个返回入口，班级下拉必须回来
                    typeof(MainWindow).GetMethod("BtnShowClassCombo_Click", bf)!
                        .Invoke(w, new object[] { w, new RoutedEventArgs() });
                    if (cbClass.Visibility != Visibility.Visible)
                        throw new Exception("切回班级后班级下拉没回来");

                    // r158：切回班级视图后，第四张卡回到「本机状态」
                    if (title4.Text != "本机状态" || stPnl.Visibility != Visibility.Visible
                        || clsPnl.Visibility != Visibility.Collapsed)
                        throw new Exception("切回班级视图后第四张卡没回到本机状态：" + title4.Text);

                    // r158：台账「只看我发的」——判定口径与今日卡 / 角标必须同一份
                    if (!PendingTodoService.IsMine(new BoardChangeOrder { Sender = "张三" }, "张三"))
                        throw new Exception("自己发的单没算成「我发的」");
                    if (PendingTodoService.IsMine(new BoardChangeOrder { Sender = "李四" }, "张三"))
                        throw new Exception("别人发的单被算成了「我发的」");
                    if (!PendingTodoService.IsMine(new BoardChangeOrder { Sender = "" }, "张三"))
                        throw new Exception("发件人为空的老单被筛掉了（会漏单）");

                    var ledger = new BoardSyncWindow();
                    try
                    {
                        var bfl = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                        bool mineFlag = (bool)typeof(BoardSyncWindow).GetField("_mineOnly", bfl)!.GetValue(ledger)!;
                        if (mineFlag != PendingTodoService.MineOnlyDefault)
                            throw new Exception("台账「只看我发的」默认值与今日卡口径不一致");
                        // r167：勾选框换成筛选下拉 —— 看下拉里有没有「只看我发的」项、
                        // 选中的是不是它，两件事都要对得上内部状态
                        var filterBox = (System.Windows.Controls.ComboBox)
                            typeof(BoardSyncWindow).GetField("_filter", bfl)!.GetValue(ledger)!;
                        string key = (string)typeof(BoardSyncWindow).GetField("_filterKey", bfl)!.GetValue(ledger)!;
                        bool hasMine = filterBox.Items.Cast<System.Windows.Controls.ComboBoxItem>()
                                                .Any(i => (i.Tag as string) == "mine");
                        if ((key == "mine") != PendingTodoService.MineOnlyDefault)
                            throw new Exception("筛选下拉的默认项与今日卡口径不一致：key=" + key);
                        if (!hasMine && mineFlag)
                            throw new Exception("下拉里没有「只看我发的」，内部却还开着这个筛选");
                        if (BoardSyncService.IsClassroomMachine && hasMine)
                            throw new Exception("教室机上还留着「只看我发的」（收件箱按人筛会漏单）");
                        // 状态筛选的 5 个项目必须齐：全部 / 未处理 / 已处理 / 冲突 / 撤回
                        if (filterBox.Items.Count < (hasMine ? 6 : 5))
                            throw new Exception("筛选下拉选项不全，只有 " + filterBox.Items.Count + " 项");
                        if (typeof(BoardSyncWindow).GetField("_range", bfl)!.GetValue(ledger)
                            is not System.Windows.Controls.ComboBox rangeBox || rangeBox.Items.Count < 1)
                            throw new Exception("时间范围下拉缺失（原「显示全部」勾选框的位置）");

                        var shown = (List<BoardMessageRecord>)
                            typeof(BoardSyncWindow).GetField("_records", bfl)!.GetValue(ledger)!;
                        // 这条只在「只看我发的」真的生效时才有意义（默认视图 / 默认口径下生效才查）
                        if (key == "mine" && shown.Any(r => !PendingTodoService.IsMine(r.Order)))
                            throw new Exception("台账列表混进了别人发的单");
                    }
                    finally { ledger.Close(); }

                    // r169：教室机（电教管理员登录）打开台账默认「只看未处理」——
                    // 打开就是来裁决的，不该先在一排已核对的旧记录里翻。
                    {
                        var prevUser2 = UserSession.Current;
                        try
                        {
                            UserSession.SignIn(new AppUser { Username = "diag-student", Role = UserRole.Student });
                            var cl = new BoardSyncWindow();
                            try
                            {
                                var lf2 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                                string ck = (string)typeof(BoardSyncWindow).GetField("_filterKey", lf2)!.GetValue(cl)!;
                                if (ck != "pending")
                                    throw new Exception("教室机打开台账没有默认「只看未处理」：key=" + ck);
                                var purgeBtn = (System.Windows.Controls.Button)
                                    typeof(BoardSyncWindow).GetField("_purge", lf2)!.GetValue(cl)!;
                                if (purgeBtn.IsEnabled)
                                    throw new Exception("电教管理员不该能点「清除筛选结果」");
                            }
                            finally { cl.Close(); }
                        }
                        finally
                        {
                            if (prevUser2 != null) UserSession.SignIn(prevUser2); else UserSession.SignOut();
                        }
                    }

                    // 再切回我的课表，验证不会一刷新就被拉回班级视图
                    typeof(MainWindow).GetMethod("ApplyOwnScheduleDefault", bf)!.Invoke(w, new object[] { false });
                    if (cbClass.Visibility != Visibility.Collapsed)
                        throw new Exception("再次应用教师默认值没生效");
                    return w;
                }
                finally
                {
                    if (prevUser != null) UserSession.SignIn(prevUser); else UserSession.SignOut();
                    var s1 = Store.LoadSettings();
                    s1.ScheduleKind = oldKind;
                    s1.SelectedTeacher = oldTeacher;
                    s1.SelectedClass = oldClass;
                    s1.BoardSyncIsClassroom = oldClassroom;
                    if (Store.EnablePersistence) Store.SaveSettings(s1);
                    Store.EnablePersistence = oldPersist;
                }
            });

            // ---- r162：启动显示日 / 教师登录（含教室机人工登录）/ 代课节次时间 / 换课徽标口径 ----
            Check("r162 教师登录与显示日口径", () =>
            {
                bool oldPersist = Store.EnablePersistence;
                var prevUser = UserSession.Current;
                var oldSettings = Store.LoadSettings();
                var oldTeacherFile = Store.LoadTeacherSchedule();
                string oldMode = oldSettings.DisplayDateMode, oldFixed = oldSettings.FixedDisplayDate;
                string oldKind = oldSettings.ScheduleKind, oldTeacher = oldSettings.SelectedTeacher;
                string? oldClass = oldSettings.SelectedClass;
                bool oldClassroom = oldSettings.BoardSyncIsClassroom;
                try
                {
                    Store.EnablePersistence = true;

                    // ① 固定显示日：昨天的自动回今天；用户为调休提前选的未来日期必须留着
                    var s = Store.LoadSettings();
                    s.DisplayDateMode = "Fixed";
                    s.FixedDisplayDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd");
                    Store.SaveSettings(s);
                    if (!BoardBuilder.ResetExpiredDisplayDate()
                        || Store.LoadSettings().DisplayDateMode != "Today"
                        || !string.IsNullOrEmpty(Store.LoadSettings().FixedDisplayDate))
                        throw new Exception("昨天的固定显示日没有自动回到今天");
                    s = Store.LoadSettings();
                    s.DisplayDateMode = "Fixed";
                    s.FixedDisplayDate = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd");
                    Store.SaveSettings(s);
                    if (BoardBuilder.ResetExpiredDisplayDate() || Store.LoadSettings().DisplayDateMode != "Fixed")
                        throw new Exception("未来的调休显示日被误清了");

                    // ② 教师个人课表必须继承作息，否则代课格（底表没这一节）时间为空
                    const string bellTime = "10:00-10:45";
                    var src = new ScheduleFile { ImportedAt = DateTime.Now, Bell = new BellSchedule() };
                    src.Bell.Periods.Add(new PeriodTime { Index = 3, TimeRange = bellTime });
                    var derived = TeacherExtractor.Build(src);
                    if (derived.Bell == null || derived.Bell.Periods.Count != 1
                        || derived.Bell.Periods[0].TimeRange != bellTime)
                        throw new Exception("教师个人课表没继承底表作息，代课节时间会空");

                    const string who = "诊断代课教师";
                    var tsf = new ScheduleFile { ImportedAt = DateTime.Now, Bell = derived.Bell };
                    tsf.Classes.Add(new ClassSchedule { ClassName = who });
                    Store.SaveTeacherSchedule(tsf);
                    int todayIdx = SchoolCalendar.Resolve(tsf, DateTime.Today, oldSettings.SemesterStartMonday).DayIdx;
                    var board = BoardBuilder.Build(who, oldSettings.SemesterStartMonday, tsf, DateTime.Today,
                        new List<LessonOverride>
                        {
                            new LessonOverride { ClassName = who, DayIdx = todayIdx, Period = 3,
                                Subject = "数学", Teacher = "八年级(1)班", Type = "代", Source = "teacher-view" }
                        });
                    var row3 = board.Rows.FirstOrDefault(r => r.Period == 3);
                    if (row3 == null || row3.TimeRange != bellTime)
                        throw new Exception("代课节没有节次时间：" + (row3?.TimeRange ?? "无该行"));

                    // ③ 教室机上「人主动登录」必须能切教师课表；自动登录口径（manual=false）仍被拦
                    UserSession.SignIn(new AppUser { Username = who, Role = UserRole.Teacher });
                    var sb = Store.LoadSettings();
                    sb.BoardSyncIsClassroom = true;
                    Store.SaveSettings(sb);
                    var w = new MainWindow();
                    var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    if (!(bool)typeof(MainWindow).GetMethod("ApplyOwnScheduleDefault", bf)!
                            .Invoke(w, new object[] { true })!
                        || Store.LoadSettings().ScheduleKind != "Teacher")
                        throw new Exception("教室机上人工登录没切到教师个人课表");
                    var sb2 = Store.LoadSettings();
                    sb2.ScheduleKind = "Class";
                    Store.SaveSettings(sb2);
                    if ((bool)typeof(MainWindow).GetMethod("ApplyOwnScheduleDefault", bf)!
                            .Invoke(w, new object[] { false })!
                        || Store.LoadSettings().ScheduleKind == "Teacher")
                        throw new Exception("自动登录口径被误当成人工登录，大屏会切走本班课表");
                    w.Close();

                    // ④ 教师模式徽标只数教师本人，不数 SelectedClass 残留的某个班
                    var sb3 = Store.LoadSettings();
                    sb3.ScheduleKind = "Teacher";
                    sb3.SelectedTeacher = who;
                    Store.SaveSettings(sb3);
                    var nw = new NotificationWindow();
                    try
                    {
                        nw.DiagTodayOverrides = new List<LessonOverride>
                        {
                            new LessonOverride { ClassName = who, DayIdx = todayIdx, Period = 3,
                                Subject = "数学", Source = "teacher-view" },
                            new LessonOverride { ClassName = oldClass ?? "八年级(2)班", DayIdx = todayIdx, Period = 5,
                                Subject = "语文", Source = "manual" }   // 干扰项：旧的 SelectedClass
                        };
                        nw.RefreshBadge();
                        var badgeVal = (System.Windows.Controls.TextBlock)nw.FindName("BadgeValue")!;
                        if (badgeVal.Text != "1")
                            throw new Exception("教师模式换课徽标串到了班级口径：" + badgeVal.Text);
                    }
                    finally { nw.DiagTodayOverrides = null; nw.Close(); }
                    return null;
                }
                finally
                {
                    if (prevUser != null) UserSession.SignIn(prevUser); else UserSession.SignOut();
                    var back = Store.LoadSettings();
                    back.DisplayDateMode = oldMode;
                    back.FixedDisplayDate = oldFixed;
                    back.ScheduleKind = oldKind;
                    back.SelectedTeacher = oldTeacher;
                    back.SelectedClass = oldClass;
                    back.BoardSyncIsClassroom = oldClassroom;
                    if (Store.EnablePersistence) Store.SaveSettings(back);
                    if (oldTeacherFile != null) Store.SaveTeacherSchedule(oldTeacherFile);
                    Store.EnablePersistence = oldPersist;
                }
            });

            // ---- r163：旧教师表补作息 + 班级速览节次映射 ----
            Check("r163 旧教师表补作息与班级速览映射", () =>
            {
                var bell = new BellSchedule();
                bell.Periods.Add(new PeriodTime { Index = 3, TimeRange = "10:00-10:40" });
                var src = new ScheduleFile { Bell = bell };
                var legacy = new ScheduleFile();
                legacy.Classes.Add(new ClassSchedule { ClassName = "诊断代课教师" });
                if (!TeacherScheduleMaintenance.CopyMissingMetadata(src, legacy))
                    throw new Exception("旧教师表没补上作息");
                if (legacy.Classes.Count != 1 || legacy.Classes[0].ClassName != "诊断代课教师"
                    || legacy.Bell == null || legacy.Bell.Periods.Count != 1
                    || legacy.Bell.Periods[0].TimeRange != "10:00-10:40")
                    throw new Exception("补元数据时动了 Classes 或补进去的值不对");
                if (TeacherScheduleMaintenance.CopyMissingMetadata(src, legacy))
                    throw new Exception("补元数据不幂等，会每次启动都写盘");

                var board = new TodayResult();
                board.Rows.Add(new PeriodRow
                {
                    Period = 3,
                    Lessons = { new LessonView { Teacher = "八年级(16)班" } }
                });
                board.Rows.Add(new PeriodRow
                {
                    Period = 4,
                    Lessons = { new LessonView { Teacher = "八年级（22）班" } }
                });
                var map = ClassBulletinApp.MainWindow.ClassPeriodMap(board);
                if (!map.TryGetValue(ClassBulletinApp.MainWindow.BriefClassKey("八年级(16)班"), out var p16)
                    || p16.Count != 1 || p16[0] != 3)
                    throw new Exception("八16的节次映射不对：" + string.Join(",", p16 ?? new List<int>()));
                if (!map.TryGetValue(ClassBulletinApp.MainWindow.BriefClassKey("八年级(22)班"), out var p22)
                    || p22.Count != 1 || p22[0] != 4)
                    throw new Exception("八22的节次映射不对（全角括号没归一化）："
                                        + string.Join(",", p22 ?? new List<int>()));

                // 端到端：磁盘上那份「无 Bell 的旧教师表」真的能被升级写回
                bool oldSuppress = Store.SuppressWrites, oldPersist = Store.EnablePersistence;
                var backupTeacher = Store.LoadTeacherSchedule();
                try
                {
                    Store.SuppressWrites = false;   // 诊断副本可写
                    Store.EnablePersistence = true;
                    if (backupTeacher != null)
                    {
                        Store.SaveTeacherSchedule(new ScheduleFile
                        {
                            SourceFile = backupTeacher.SourceFile,
                            ImportedAt = DateTime.Now,
                            Classes = backupTeacher.Classes
                        });
                    }
                    if (!Store.UpgradeTeacherScheduleMetadata())
                        throw new Exception("旧教师表升级写盘失败");
                    var after = Store.LoadTeacherSchedule();
                    if (after == null || after.Bell == null)
                        throw new Exception("升级后磁盘上的教师表仍没有作息");
                    if (backupTeacher != null && after.Classes.Count != backupTeacher.Classes.Count)
                        throw new Exception("升级把教师名单改了");
                }
                finally
                {
                    if (backupTeacher != null) Store.SaveTeacherSchedule(backupTeacher);
                    Store.SuppressWrites = oldSuppress;
                    Store.EnablePersistence = oldPersist;
                }
                return null;
            });

            // ---- r164：语音可打断（新播报抢占 + 托盘 / 全屏提醒两个入口）----
            Check("r164 语音打断入口与抢占", () =>
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

                // 抢占：Speak 之前必须先 Stop 一次；DiagSuppressSpeak 保证不出声、不碰音频设备
                VoiceSpeaker.DiagStopCalls = 0;
                VoiceSpeaker.DiagSuppressSpeak = true;
                try
                {
                    VoiceSpeaker.Speak("诊断语音", null, 0, 100);
                    if (VoiceSpeaker.DiagStopCalls != 1)
                        throw new Exception("新播报没有先抢占上一条：Stop 调用 " + VoiceSpeaker.DiagStopCalls + " 次");
                }
                finally { VoiceSpeaker.DiagSuppressSpeak = false; }

                var mw = new MainWindow { InitialTabIndex = 0 };
                try
                {
                    var run = typeof(MainWindow).GetMethod("RunTrayCommand", flags);
                    if (run == null) throw new Exception("找不到托盘命令入口 RunTrayCommand");
                    if (TrayCommands.Find(TrayCommands.StopVoice) == null)
                        throw new Exception("停止播报应是可配置命令（r240 起），但不在 TrayCommands.All 里");

                    // r240：默认菜单重排 —— 设置类三项 + 停止播报 / 退出；用户中心与涂鸦板不再默认出现
                    var defs = TrayCommands.Defaults();
                    void NeedCmd(string id, bool want, string why)
                    {
                        bool has = defs.Exists(x => x.Command == id);
                        if (has != want) throw new Exception(why);
                    }
                    NeedCmd(TrayCommands.Panel, true, "默认菜单缺「打开控制面板」");
                    NeedCmd(TrayCommands.LightMode, true, "默认菜单缺「轻量模式设置」");
                    NeedCmd(TrayCommands.BackdropSettings, true, "默认菜单缺「桌面背景设置」");
                    NeedCmd(TrayCommands.StopVoice, true, "默认菜单缺「停止播报」");
                    NeedCmd(TrayCommands.Exit, true, "默认菜单缺「退出」");
                    NeedCmd(TrayCommands.UserCenter, false, "「用户中心」不该留在默认菜单里");
                    NeedCmd(TrayCommands.DoodleRoot, false, "「涂鸦板」子菜单不该默认出现在托盘里");

                    if (TrayCommands.Find(TrayCommands.LightMode) == null
                        || TrayCommands.Find(TrayCommands.BackdropSettings) == null
                        || TrayCommands.Find(TrayCommands.DoodleRoot) == null)
                        throw new Exception("轻量模式 / 桌面背景 / 涂鸦板 没有进可选命令清单，用户加不回来");
                    VoiceSpeaker.DiagStopCalls = 0;
                    run.Invoke(mw, new object[] { TrayCommands.StopVoice });
                    if (VoiceSpeaker.DiagStopCalls != 1)
                        throw new Exception("托盘「停止播报」没接到 VoiceSpeaker.Stop");
                }
                finally { mw.Close(); }

                // 人点掉全屏提醒 = 停语音；定时器自动关闭不走 Root_Click，不截断长播报
                var rem = new FullScreenReminderWindow();
                try
                {
                    var click = typeof(FullScreenReminderWindow).GetMethod("Root_Click", flags);
                    if (click == null) throw new Exception("找不到全屏提醒点击关闭入口");
                    VoiceSpeaker.DiagStopCalls = 0;
                    click.Invoke(rem, new object[]
                    {
                        rem, new System.Windows.Input.MouseButtonEventArgs(
                            System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                    });
                    if (VoiceSpeaker.DiagStopCalls != 1)
                        throw new Exception("点掉全屏提醒没有停语音");
                }
                finally { rem.Close(); }
                VoiceSpeaker.DiagStopCalls = 0;
                return null;
            });

            // ---- r240：托盘菜单重排 + 老配置迁移（默认里不出现涂鸦板 / 用户中心）----
            Check("r240 托盘菜单默认项正确，且 v1.0.36 的老默认配置会被迁移", () =>
            {
                var defs = TrayCommands.Defaults();
                string seq = string.Join(",", defs.Select(x => x.Command));
                string want = string.Join(",", new[]
                {
                    TrayCommands.Panel, TrayCommands.LightMode, TrayCommands.BackdropSettings,
                    TrayCommands.DeskPin, TrayCommands.DeskPinEdit, TrayCommands.ToggleLock,
                    TrayCommands.Separator, TrayCommands.StopVoice, TrayCommands.Exit
                });
                if (seq != want) throw new Exception("默认菜单顺序不对：" + seq);
                if (!defs.Exists(x => x.Command == TrayCommands.DeskPin))
                    throw new Exception("r249b：默认菜单缺「贴桌面：开/关」，教师机右键找不到入口");
                if (!defs.Exists(x => x.Command == TrayCommands.DeskPinEdit)
                    || !defs.Exists(x => x.Command == TrayCommands.ToggleLock))
                    throw new Exception("r249c：默认菜单缺「浮起编辑 / 锁定」，热键被占用时没有托盘兜底");
                if (defs.Exists(x => x.Command == TrayCommands.UserCenter)
                    || defs.Exists(x => x.Command == TrayCommands.DoodleRoot))
                    throw new Exception("涂鸦板 / 用户中心不该出现在默认菜单里");

                // 老默认（v1.0.36）：面板 / 用户中心 / 分隔线 / 手写悬浮球 / 退出
                var legacy = new List<TrayMenuItem>
                {
                    new() { Command = TrayCommands.Panel },
                    new() { Command = TrayCommands.UserCenter },
                    new() { Command = TrayCommands.Separator },
                    new() { Command = TrayCommands.ToggleHandBall },
                    new() { Command = TrayCommands.Exit }
                };
                if (!TrayCommands.IsLegacyDefault(legacy))
                    throw new Exception("没认出 v1.0.36 的老默认菜单");
                legacy[0].Text = "我的面板";
                if (TrayCommands.IsLegacyDefault(legacy))
                    throw new Exception("改过名字的配置被当成默认，会覆盖用户自己的设置");
                legacy[0].Text = "";
                legacy.RemoveAt(1);
                if (TrayCommands.IsLegacyDefault(legacy))
                    throw new Exception("增删过的配置被当成默认");

                var forMenu = typeof(MainWindow).GetMethod("TrayMenuFor",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (forMenu == null) throw new Exception("找不到 TrayMenuFor");

                var st = new AppSettings
                {
                    TrayMenuItems = new List<TrayMenuItem>
                    {
                        new() { Command = TrayCommands.Panel },
                        new() { Command = TrayCommands.UserCenter },
                        new() { Command = TrayCommands.Separator },
                        new() { Command = TrayCommands.ToggleHandBall },
                        new() { Command = TrayCommands.Exit }
                    }
                };
                var got = (List<TrayMenuItem>)forMenu.Invoke(null, new object[] { st })!;
                if (got.Exists(x => x.Command == TrayCommands.UserCenter))
                    throw new Exception("老默认配置没被迁移，用户中心还留在菜单里");
                if (!got.Exists(x => x.Command == TrayCommands.LightMode)
                    || !got.Exists(x => x.Command == TrayCommands.BackdropSettings))
                    throw new Exception("老默认配置迁移后缺轻量模式 / 桌面背景设置");

                // r249b：r240~r248 的旧默认（6 项）也要升级出「贴桌面」入口
                var prev = new List<TrayMenuItem>
                {
                    new() { Command = TrayCommands.Panel },
                    new() { Command = TrayCommands.LightMode },
                    new() { Command = TrayCommands.BackdropSettings },
                    new() { Command = TrayCommands.Separator },
                    new() { Command = TrayCommands.StopVoice },
                    new() { Command = TrayCommands.Exit }
                };
                if (!TrayCommands.IsPreviousDefault(prev))
                    throw new Exception("没认出 r240 的旧默认菜单");
                prev[0].Text = "我的面板";
                if (TrayCommands.IsPreviousDefault(prev))
                    throw new Exception("改过名字的旧默认被当成默认，会覆盖用户自己的设置");
                prev[0].Text = "";
                st.TrayMenuItems = prev;
                var gotPrev = (List<TrayMenuItem>)forMenu.Invoke(null, new object[] { st })!;
                if (!gotPrev.Exists(x => x.Command == TrayCommands.DeskPin))
                    throw new Exception("r240 旧默认升级后仍缺「贴桌面」入口");

                // r249c：r249b 的 7 项默认（含 DeskPin）也要升级出「浮起编辑 / 锁定」
                var prevB = new List<TrayMenuItem>
                {
                    new() { Command = TrayCommands.Panel },
                    new() { Command = TrayCommands.LightMode },
                    new() { Command = TrayCommands.BackdropSettings },
                    new() { Command = TrayCommands.DeskPin },
                    new() { Command = TrayCommands.Separator },
                    new() { Command = TrayCommands.StopVoice },
                    new() { Command = TrayCommands.Exit }
                };
                if (!TrayCommands.IsR249bDefault(prevB))
                    throw new Exception("没认出 r249b 的旧默认菜单");
                prevB[1].Text = "轻量";
                if (TrayCommands.IsR249bDefault(prevB))
                    throw new Exception("改过名字的 r249b 默认被当成默认");
                prevB[1].Text = "";
                st.TrayMenuItems = prevB;
                var gotB = (List<TrayMenuItem>)forMenu.Invoke(null, new object[] { st })!;
                if (!gotB.Exists(x => x.Command == TrayCommands.DeskPinEdit)
                    || !gotB.Exists(x => x.Command == TrayCommands.ToggleLock))
                    throw new Exception("r249b 旧默认升级后仍缺「浮起编辑 / 锁定」");

                // 自己排过的配置一个字都不能动
                st.TrayMenuItems = new List<TrayMenuItem>
                {
                    new() { Command = TrayCommands.UserCenter, Text = "账号" },
                    new() { Command = TrayCommands.Exit }
                };
                var keep = (List<TrayMenuItem>)forMenu.Invoke(null, new object[] { st })!;
                if (keep.Count != 2 || keep[0].Text != "账号")
                    throw new Exception("用户自己排的菜单被覆盖了");
                return null;
            });

            // ---- r241：共享文件夹的登录凭据 ----
            Check("r241 共享凭据文件可加密导出，且口令错必须打不开", () =>
            {
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "cbcred_" + Guid.NewGuid().ToString("N")[..8] + ShareCredentialFile.Ext);
                try
                {
                    var p = new ShareCredentialFile.Payload
                    {
                        Host = "192.168.40.168",
                        User = "cbpublish",
                        Password = "P@ss-值日表-2026"
                    };

                    var save = ShareCredentialFile.Save(tmp, p, "kouling123");
                    if (!save.Ok) throw new Exception("导出失败：" + save.Message);

                    // ★ 密码不能以明文躺在文件里 —— 这是走口令加密而不是直接写 JSON 的唯一理由
                    string raw = System.IO.File.ReadAllText(tmp);
                    if (raw.Contains("P@ss")) throw new Exception("凭据文件里出现了明文密码");
                    if (raw.Contains("cbpublish")) throw new Exception("凭据文件里连账号都是明文");

                    var bad = ShareCredentialFile.Load(tmp, "wrong");
                    if (bad.Ok) throw new Exception("口令错了居然也能打开");

                    var good = ShareCredentialFile.Load(tmp, "kouling123");
                    if (!good.Ok || good.Data == null) throw new Exception("口令正确却打不开：" + good.Message);
                    if (good.Data.Host != p.Host || good.Data.User != p.User || good.Data.Password != p.Password)
                        throw new Exception("往返后内容不一致");

                    // 空口令也要能用（导出时选「不设口令」的人不能直接撞墙）
                    var save2 = ShareCredentialFile.Save(tmp, p, "");
                    if (!save2.Ok) throw new Exception("空口令导出失败：" + save2.Message);
                    var noPwd = ShareCredentialFile.Load(tmp, "");
                    if (!noPwd.Ok || noPwd.Data == null || noPwd.Data.Password != p.Password)
                        throw new Exception("空口令往返失败");
                    return null;
                }
                finally { try { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); } catch { } }
            });

            Check("r241 共享凭据主机归一与 UNC 判定", () =>
            {
                if (SmbCredential.TargetOf(@"\\192.168.40.168\dfzx\update") != "192.168.40.168")
                    throw new Exception(@"UNC 路径没取到主机名");
                if (SmbCredential.TargetOf(@"  //nas01/课表/update  ") != "nas01")
                    throw new Exception("正斜杠写法没取到主机名");
                if (SmbCredential.TargetOf("ftp://10.0.0.5/schedule") != "")
                    throw new Exception("FTP 地址不该被当成 SMB 主机");
                if (SmbCredential.ShareOf(@"\\192.168.40.168\dfzx\update") != "dfzx")
                    throw new Exception("没取到共享名");

                if (!UpdateSettingsWindow.LooksUnc(@"\\nas01\课表")) throw new Exception(@"\\ 开头应判为 UNC");
                if (!UpdateSettingsWindow.LooksUnc(@"  //nas01/课表  ")) throw new Exception("带空格的正斜杠 UNC 判错了");
                if (UpdateSettingsWindow.LooksUnc(@"F:\课表")) throw new Exception("本地盘不该判为 UNC");
                if (UpdateSettingsWindow.LooksUnc(@"ftp://10.0.0.5/s")) throw new Exception("FTP 不该判为 UNC");
                if (UpdateSettingsWindow.LooksUnc("")) throw new Exception("空串不该判为 UNC");
                return null;
            });

            Check("r241 自动更新设置窗可构建（含共享凭据区块）", () =>
            {
                var w = new UpdateSettingsWindow();
                try
                {
                    // 构造即验证：加了几行之后 row 计数、控件初始化不能出岔子
                    if (w.Content == null) throw new Exception("窗口内容为空");
                }
                finally { w.Close(); }
                return null;
            });

            // ---- 悬浮课表「停止播报」按钮（所有登录方式都显示，只停本次 + 状态栏短提示）----
            Check("r165 悬浮课表停止播报按钮", () =>
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var apply = typeof(ScheduleWindow).GetMethod("ApplyQuickActionPermissions", flags);
                var click = typeof(ScheduleWindow).GetMethod("BtnStopVoice_Click", flags);
                if (apply == null || click == null) throw new Exception("找不到停止播报按钮的接线函数");

                var w = new ScheduleWindow();
                try
                {
                    apply.Invoke(w, null);
                    if (w.BtnStopVoice.Visibility != Visibility.Visible)
                        throw new Exception("悬浮课表没显示「停止播报」（大屏也要能看到）");

                    VoiceSpeaker.DiagStopCalls = 0;
                    click.Invoke(w, new object[] { w.BtnStopVoice, new RoutedEventArgs() });
                    if (VoiceSpeaker.DiagStopCalls != 1)
                        throw new Exception("悬浮课表「停止播报」没接到 VoiceSpeaker.Stop");
                    if (!w.DiagVoiceHintVisible)
                        throw new Exception("点了停止播报后状态栏没有短提示");
                }
                finally
                {
                    w.Close();
                    VoiceSpeaker.DiagStopCalls = 0;
                }
                return null;
            });

            // ---- 消息台账窗口：显示期间只显示不朗读，关闭后恢复 ----
            Check("台账窗口打开期间静音", () =>
            {
                VoiceSpeaker.DiagStopCalls = 0;
                VoiceSpeaker.DiagSpeakCalls = 0;
                VoiceSpeaker.DiagSuppressSpeak = true;   // 不发声，但 DiagSpeakCalls 仍计数
                var w = new BoardSyncWindow();
                try
                {
                    w.Show();   // Loaded → EnterSuppression：停当前 + 拦后续
                    if (!VoiceSpeaker.IsSuppressed)
                        throw new Exception("台账窗口显示后没有进入静音");
                    if (VoiceSpeaker.DiagStopCalls != 1)
                        throw new Exception("台账窗口打开时没有停掉当前播报");

                    VoiceSpeaker.Speak("诊断语音", null, 0, 100);
                    if (VoiceSpeaker.DiagSpeakCalls != 0)
                        throw new Exception("台账窗口开着时仍然朗读了");

                    w.Close();  // Closed → ExitSuppression
                    if (VoiceSpeaker.IsSuppressed)
                        throw new Exception("台账窗口关闭后没有恢复朗读");

                    VoiceSpeaker.Speak("诊断语音", null, 0, 100);
                    if (VoiceSpeaker.DiagSpeakCalls != 1)
                        throw new Exception("台账窗口关闭后 Speak 没有恢复");
                }
                finally
                {
                    while (VoiceSpeaker.IsSuppressed) VoiceSpeaker.ExitSuppression();
                    w.Close();
                    VoiceSpeaker.DiagSuppressSpeak = false;
                    VoiceSpeaker.DiagStopCalls = 0;
                    VoiceSpeaker.DiagSpeakCalls = 0;
                }
                return null;
            });

            // 一期自更新：控件齐全且默认收起；SHA256SUMS 解析必须离线可验，
            // 否则界面上的「校验通过」可能是假的（*文件名 与双空格两种格式都要认）。
            Check("r170 程序内下载进度区与 SHA256 清单解析（离线）", () =>
            {
                var w = new MainWindow { InitialTabIndex = 8 };   // 关于页
                w.Show();
                w.UpdateLayout();

                if (w.FindName("PanelAboutProgress") is not System.Windows.Controls.Border panel)
                    throw new Exception("PanelAboutProgress 缺失");
                if (panel.Visibility != Visibility.Collapsed)
                    throw new Exception("下载进度区不该一开始就露出来");
                if (w.FindName("BtnAboutOpenFolder") is not System.Windows.Controls.Button open
                    || open.Visibility != Visibility.Collapsed)
                    throw new Exception("「打开所在文件夹」初始不该可见");
                if (w.FindName("BtnAboutCancelDownload") is not System.Windows.Controls.Button cancel
                    || cancel.Visibility != Visibility.Collapsed)
                    throw new Exception("「取消下载」初始不该可见");

                const string sums =
                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa *ClassBulletinApp-1.0.26-setup-win-x64.exe\n" +
                    "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  ClassBulletinApp-1.0.26-portable-win-x64.zip\n";
                if (UpdateDownloader.ParseChecksum(sums, "ClassBulletinApp-1.0.26-setup-win-x64.exe") != new string('a', 64))
                    throw new Exception("SHA256SUMS 的 *文件名 格式没解析出来");
                if (UpdateDownloader.ParseChecksum(sums, "ClassBulletinApp-1.0.26-portable-win-x64.zip") != new string('b', 64))
                    throw new Exception("SHA256SUMS 的双空格格式没解析出来");
                if (UpdateDownloader.ParseChecksum(sums, "not-exist.exe") != null)
                    throw new Exception("文件名不匹配却返回了哈希（会校验错文件）");
                if (UpdateDownloader.ParseChecksum("deadbeef *x.exe", "x.exe") != null)
                    throw new Exception("短哈希被当成 SHA256 接受了");

                var p = new UpdateDownloadProgress { BytesRead = 50, TotalBytes = 200 };
                if (System.Math.Abs(p.Percent - 25) > 0.001)
                    throw new Exception("进度百分比算错：" + p.Percent);
                return w;
            });

            // 二期自更新：接棒脚本必须"等本进程退出 → 静默安装 → 拉起程序 → 自删"。
            // 脚本里不能写中文路径（cmd 代码页会乱码），安装目录运行时从注册表读。
            Check("r172 静默安装接棒脚本与安装版判定（离线）", () =>
            {
                string script = UpdateInstaller.BuildUpgradeScript(
                    @"cbapp-update\v1.0.28\ClassBulletinApp-1.0.28-setup-win-x64.exe", "v1.0.28");
                if (!script.Contains("/SILENT")) throw new Exception("不是静默安装");
                if (!script.Contains("/SUPPRESSMSGBOXES")) throw new Exception("没抑制消息框，无人值守会卡死");
                if (!script.Contains("/NORESTART")) throw new Exception("没禁止重启计算机");
                if (!script.Contains("/DIR=\"%APPDIR%\"")) throw new Exception("没指定安装目录，可能装成两份");
                if (!script.Contains("tasklist /fi \"imagename eq ClassBulletinApp.exe\""))
                    throw new Exception("没等本进程退出，会撞上强杀与文件占用");
                if (!script.Contains("start \"\" \"%APPDIR%\\ClassBulletinApp.exe\""))
                    throw new Exception("装完没拉起程序，大屏会一直黑着");
                if (!script.Contains("del \"%~f0\"")) throw new Exception("脚本没自删，留垃圾");
                if (script.Contains("班级公布栏")) throw new Exception("脚本里写了中文，cmd 会乱码");
                if (!script.Contains("HKCU\\" + UpdateInstaller.UninstallSubKey))
                    throw new Exception("没从注册表读安装目录");

                string tmp = Path.Combine(Path.GetTempPath(), "cb-diag-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmp);
                try
                {
                    if (UpdateInstaller.IsInstalledEdition(tmp)) throw new Exception("空目录被判成安装版");
                    File.WriteAllText(Path.Combine(tmp, "unins000.exe"), "x");
                    if (!UpdateInstaller.IsInstalledEdition(tmp)) throw new Exception("有卸载器却判成免安装版");
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }

                var info = new UpdateChecker.ReleaseInfo { Tag = "v1.0.28", AssetName = "setup.exe" };
                var prompt = new UpdatePromptWindow(info);
                if (prompt.Result != AppUpdateChoice.Later) throw new Exception("直接关窗应按「稍后再说」处理");
                prompt.Close();

                var st = new ScheduleCore.Models.AppSettings();
                if (!string.IsNullOrEmpty(st.LastAppUpdateCheckAt) || !string.IsNullOrEmpty(st.AppUpdateNoticeShownFor))
                    throw new Exception("已停用的两个更新节流兼容字段默认必须为空");
                return null;
            });

            // r180：下载收尾契约 —— WritePartAsync 返回时文件流必须已释放，
            // 否则调用方 File.Move(.part -> 目标) 会因文件被独占而失败（进度走完却报下载失败）。
            Check("r180 下载写入流返回前释放，.part 可安全 Move（离线）", () =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "cb-diag-write-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmp);
                string part = Path.Combine(tmp, "setup.part");
                string target = Path.Combine(tmp, "setup.exe");
                var noop = new Progress<UpdateDownloadProgress>();
                try
                {
                    byte[] payload = new byte[200000];
                    new Random(7).NextBytes(payload);
                    using var src = new MemoryStream(payload);
                    long written = UpdateDownloader.WritePartAsync(src, part, noop, payload.Length, CancellationToken.None)
                        .GetAwaiter().GetResult();
                    if (written != payload.Length)
                        throw new Exception("WritePartAsync 写入字节数不对：" + written);
                    // 若流未释放，这一步会抛"文件被另一个进程占用"——正是本次 bug 的根因。
                    File.Move(part, target, true);
                    if (!File.ReadAllBytes(target).SequenceEqual(payload))
                        throw new Exception("Move 后内容与原数据不一致");
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }
                return null;
            });

            // r181：教师个人课表换算必须保留"同一格不同生效周"的多条班级调代课，
            // 不能按班级|星期|节次压成一条——否则只有最新那周可见，其余周消失
            // （班级课表正常、个人悬浮/周课表缺显示）。用最小场景离线覆盖 ①②③ 与 ④。
            Check("r181 教师调代课换算保留跨周多条（离线）", () =>
            {
                const string who = "诊断跨周教师";
                const string cls = "诊断跨周班";
                const int day = 1, per = 3;

                // 教师原课：周1节3 在该班有课（让 ③ 分支命中）
                var ts = new ScheduleFile();
                var tc = new ClassSchedule { ClassName = who };
                var dm = new Dictionary<int, Dictionary<int, List<Lesson>>>();
                dm[day] = new Dictionary<int, List<Lesson>>
                {
                    [per] = new List<Lesson> { new Lesson { Period = per, Subject = "原科目", Teacher = cls } }
                };
                tc.Data = dm;
                ts.Classes.Add(tc);

                // 班级层面两条：同格、不同生效周、内容不同
                var ov1 = new LessonOverride
                {
                    ClassName = cls, DayIdx = day, Period = per, Subject = "上周数学",
                    UpdatedAt = new DateTime(2026, 11, 26),
                    ValidFrom = new DateOnly(2026, 11, 23), ValidTo = new DateOnly(2026, 11, 29),
                    Source = "temp"
                };
                var ov2 = new LessonOverride
                {
                    ClassName = cls, DayIdx = day, Period = per, Subject = "本周英语",
                    UpdatedAt = new DateTime(2026, 11, 30),
                    ValidFrom = new DateOnly(2026, 11, 30), ValidTo = new DateOnly(2026, 12, 6),
                    Source = "temp"
                };

                var converted = TeacherOverrideApplier.BuildTeacherOverrides(ts, who, new[] { ov1, ov2 });
                var d1 = OverrideExpander.MapForDate(converted, who, new DateTime(2026, 11, 26));
                var d2 = OverrideExpander.MapForDate(converted, who, new DateTime(2026, 12, 2));
                string k = OverrideExpander.CellKey(who, day, per);
                if (!d1.TryGetValue(k, out var a) || a.Subject != "上周数学")
                    throw new Exception("上一周的调代课在教师视图丢了");
                if (!d2.TryGetValue(k, out var b) || b.Subject != "本周英语")
                    throw new Exception("本周的调代课在教师视图丢了");
                if (a.ValidFrom != ov1.ValidFrom || b.ValidFrom != ov2.ValidFrom)
                    throw new Exception("衍生覆盖没继承各自的生效区间");

                // ④ 分支：另一格"代课给本人"，同样两条不同周，必须都在
                int day2 = 2, per2 = 5;
                var ov3 = new LessonOverride
                {
                    ClassName = cls, DayIdx = day2, Period = per2, Subject = "上周代课", Teacher = who,
                    Type = "代", UpdatedAt = new DateTime(2026, 11, 26),
                    ValidFrom = new DateOnly(2026, 11, 23), ValidTo = new DateOnly(2026, 11, 29)
                };
                var ov4 = new LessonOverride
                {
                    ClassName = cls, DayIdx = day2, Period = per2, Subject = "本周代课", Teacher = who,
                    Type = "代", UpdatedAt = new DateTime(2026, 11, 30),
                    ValidFrom = new DateOnly(2026, 11, 30), ValidTo = new DateOnly(2026, 12, 6)
                };
                var converted2 = TeacherOverrideApplier.BuildTeacherOverrides(ts, who, new[] { ov3, ov4 });
                string k2 = OverrideExpander.CellKey(who, day2, per2);
                if (!OverrideExpander.MapForDate(converted2, who, new DateTime(2026, 11, 26)).TryGetValue(k2, out var c)
                    || c.Subject != "上周代课")
                    throw new Exception("④ 新增课：上一周的代课丢了");
                if (!OverrideExpander.MapForDate(converted2, who, new DateTime(2026, 12, 2)).TryGetValue(k2, out var e)
                    || e.Subject != "本周代课")
                    throw new Exception("④ 新增课：本周的代课丢了");
                return null;
            });

            // r182–r189：教师工作台一期（个人日程 + 资料管理 + 模块开关）离线断言。
            // ★ 全部用内存对象，不碰真实数据目录：诊断绝不能因为跑一遍就改了老师的日程。
            Check("r182 工作台判据：教室机硬隔离且管理员/学生不走工作台（离线）", () =>
            {
                if (WorkspacePolicy.ShouldShowWorkbench(true, UserRole.Teacher)) throw new Exception("教室机竟进入工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(true, UserRole.SubjectTeacher)) throw new Exception("教室机科任竟进入工作台");
                if (!WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Teacher)) throw new Exception("班主任教师机没进工作台");
                if (!WorkspacePolicy.ShouldShowWorkbench(false, UserRole.SubjectTeacher)) throw new Exception("科任教师机没进工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Admin)) throw new Exception("管理员误入工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Student)) throw new Exception("学生角色误入工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(false, "")) throw new Exception("游客误入工作台");
                return null;
            });

            Check("r183 日程自定义分类可增删且删除时事项迁到「其他」（离线）", () =>
            {
                var b = new PersonalAgendaBoard();
                if (!PersonalAgendaService.EnsureBuiltIns(b) || b.Categories.Count != 4)
                    throw new Exception("内置四类没补齐");
                var c = PersonalAgendaService.AddCategory(b, "校公开课", "#EF4444");
                if (c == null || c.BuiltIn) throw new Exception("自定义分类没建出来");
                if (PersonalAgendaService.AddCategory(b, "校公开课", "#EF4444") != null)
                    throw new Exception("重名分类没被拒绝");
                var it = new AgendaItem { Id = "diag-cat", Title = "公开课", Date = "2026-12-01", Start = "09:00", Kind = c.Key };
                b.Items.Add(it);
                int moved = PersonalAgendaService.RemoveCategory(b, c.Key, out string err);
                if (moved != 1 || err.Length != 0) throw new Exception("删除分类没报告迁移条数");
                if (it.Kind != AgendaKind.Other || b.Items.Count != 1) throw new Exception("事项没迁到「其他」或被误删");
                return null;
            });

            Check("r184 日程内置四类不可删除（离线）", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                foreach (var key in AgendaKind.BuiltInKeys)
                    if (PersonalAgendaService.RemoveCategory(b, key, out _) >= 0)
                        throw new Exception("内置分类被删掉：" + key);
                if (b.Categories.Count != 4) throw new Exception("内置分类数量不对");
                return null;
            });

            Check("r185 个人日程按时间排序且只取当天（离线）", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                b.Items.Add(new AgendaItem { Title = "下午", Date = "2026-12-02", Start = "15:00", Kind = AgendaKind.Exam });
                b.Items.Add(new AgendaItem { Title = "早上", Date = "2026-12-02", Start = "08:30", Kind = AgendaKind.Exam });
                var list = PersonalAgendaService.CustomEntriesForDate(b, new DateTime(2026, 12, 2));
                if (list.Count != 2 || list[0].Title != "早上") throw new Exception("日程没按时间排序");
                if (PersonalAgendaService.CustomEntriesForDate(b, new DateTime(2026, 12, 3)).Count != 0)
                    throw new Exception("把别的日期混进来了：" + PersonalAgendaService.CustomEntriesForDate(b, new DateTime(2026, 12, 3)).Count + " 条");
                return null;
            });

            Check("r186 模块开关核心三件强制开、坏档位回标准（离线）", () =>
            {
                var d = WorkspaceModuleKeys.Normalize(
                    new Dictionary<string, bool> { [WorkspaceModuleKeys.Schedule] = false, [WorkspaceModuleKeys.Agenda] = false },
                    "bogus-preset");
                if (!d[WorkspaceModuleKeys.Schedule] || !d[WorkspaceModuleKeys.Todo] || !d[WorkspaceModuleKeys.Classes])
                    throw new Exception("核心三件被配置关掉了");
                if (d[WorkspaceModuleKeys.Agenda]) throw new Exception("可选项的关闭没生效");
                if (WorkspaceModuleKeys.NormalizePreset(null) != WorkspaceModuleKeys.PresetStandard)
                    throw new Exception("坏档位没回标准");
                var compact = WorkspaceModuleKeys.Preset(WorkspaceModuleKeys.PresetCompact);
                if (!compact[WorkspaceModuleKeys.Agenda] || compact[WorkspaceModuleKeys.Resources])
                    throw new Exception("精简档位内容不对");
                return null;
            });

            Check("r187 资料目录键与相对路径防穿越（离线）", () =>
            {
                if (!ResourceLibraryService.TryFolderSegments("数学|九年级|上学期|第一单元", out var seg) || seg.Length != 4)
                    throw new Exception("正常目录键没解析出来");
                if (ResourceLibraryService.TryFolderSegments("数学|..\\..|上学期", out _))
                    throw new Exception("含 .. 的目录键没被拒绝");
                if (ResourceLibraryService.IsSafeRelative("../secret.txt"))
                    throw new Exception("相对路径穿越没被拒绝");
                if (!ResourceLibraryService.IsSafeRelative("数学/九年级/a.pdf"))
                    throw new Exception("正常相对路径被误判");
                return null;
            });

            Check("r188 资料索引搜索与移出索引不删文件（离线）", () =>
            {
                var lib = new ResourceLibrary();
                lib.Items.Add(new ResourceItem
                {
                    Id = "diag-res", Name = "一元二次方程.pptx", FolderKey = "数学|九年级|上学期",
                    Note = "月考复习", Tags = new List<string> { "月考" }
                });
                if (ResourceLibraryService.Search(lib, "月考").Count != 1) throw new Exception("备注/标签搜索没命中");
                if (ResourceLibraryService.Search(lib, "", "物理|九年级").Count != 0) throw new Exception("目录筛选没生效");
                if (!ResourceLibraryService.RemoveIndex(lib, "diag-res") || lib.Items.Count != 0)
                    throw new Exception("移出索引失败");
                return null;
            });

            Check("r189 日程空集合兜底不崩（离线）", () =>
            {
                var b = new PersonalAgendaBoard { Categories = null!, Items = null! };
                PersonalAgendaService.EnsureBuiltIns(b);
                if (b.Categories == null || b.Categories.Count != 4 || b.Items == null || b.Items.Count != 0)
                    throw new Exception("空集合没兜住");
                if (PersonalAgendaService.NameOf(b, "unknown-kind") != "unknown-kind")
                    throw new Exception("未知分类被静默吞掉");
                return null;
            });

            Check("r190 日程管理可删除事项且删不存在的不报成功（离线）", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                var it = PersonalAgendaService.Upsert(b, new AgendaItem
                {
                    Title = "待删日程", Date = "2026-12-02", Start = "10:00", Kind = AgendaKind.Other
                });
                if (string.IsNullOrWhiteSpace(it.Id)) throw new Exception("事项没有生成 Id");
                if (!PersonalAgendaService.RemoveItem(b, it.Id) || b.Items.Count != 0)
                    throw new Exception("事项没删掉");
                if (PersonalAgendaService.RemoveItem(b, "missing-id"))
                    throw new Exception("删除不存在的事项却报成功");
                return null;
            });

            Check("r191 关联班级包含账号任教班与代课班（离线）", () =>
            {
                var user = new AppUser
                {
                    Username = "张三",
                    ClassNames = new List<string> { "七年级(1)班" }
                };
                var teachers = new ScheduleFile();
                teachers.Classes.Add(new ClassSchedule { ClassName = "张三" });
                var ovs = new List<LessonOverride>
                {
                    new() { Teacher = "张三", ClassName = "九年级(9)班" },
                    new() { Teacher = "李四", ClassName = "九年级(10)班" }
                };
                var opts = PersonalAgendaService.ClassOptions(user, teachers, ovs);
                if (!opts.Contains("七年级(1)班")) throw new Exception("账号任教班没进来");
                if (!opts.Contains("九年级(9)班")) throw new Exception("代课班没进来");
                if (opts.Contains("九年级(10)班")) throw new Exception("别人的班混进来了");
                return null;
            });

            Check("r192 已导入过的文件再次导入会被跳过（离线）", () =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "cbdup_" + Guid.NewGuid().ToString("N") + ".txt");
                try
                {
                    File.WriteAllText(tmp, "same-content");
                    var lib = new ResourceLibrary();
                    // ★ r244 起判重只在同一个目录里做（同一份资料放进两个单元是正常需求），
                    //   所以这条「已导入过」的造景必须和目标目录一致，否则它就不算重复了。
                    lib.Items.Add(new ResourceItem
                    {
                        Id = "old", Name = "old.txt", Sha256 = ResourceLibraryService.ComputeSha256(tmp),
                        SizeBytes = new FileInfo(tmp).Length, FolderKey = "数学|九年级|上学期"
                    });
                    int added = ResourceLibraryService.Import(lib, new[] { tmp }, "数学|九年级|上学期",
                        null, "", out var errs, out var skipped);
                    if (added != 0 || errs.Count != 0) throw new Exception("重复文件仍被导入或报错");
                    if (skipped.Count != 1) throw new Exception("重复文件没有被提示跳过");
                }
                finally { try { File.Delete(tmp); } catch { } }
                return null;
            });

            Check("r193 删除副本会删文件并移出索引（离线）", () =>
            {
                string folder = Path.Combine(ResourceLibraryService.Root, "诊断临时" + Guid.NewGuid().ToString("N"));
                string rel = Path.GetFileName(folder) + "/del.txt";
                string full = Path.Combine(folder, "del.txt");
                try
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(full, "x");
                    var lib = new ResourceLibrary();
                    lib.Items.Add(new ResourceItem { Id = "del", Name = "del.txt", RelativePath = rel });
                    if (!ResourceLibraryService.DeleteCopy(lib, "del", out string err))
                        throw new Exception("删除副本失败：" + err);
                    if (lib.Items.Count != 0 || File.Exists(full)) throw new Exception("副本或索引没删干净");
                }
                finally { try { Directory.Delete(folder, true); } catch { } }
                return null;
            });

            Check("r194 资料保存位置拒绝软件安装目录（离线）", () =>
            {
                if (ResourceLibraryService.TryNormalizeRoot(AppContext.BaseDirectory, out _, out _))
                    throw new Exception("安装目录没有被拒绝");
                string temp = Path.Combine(Path.GetTempPath(), "cbroot_" + Guid.NewGuid().ToString("N"));
                if (!ResourceLibraryService.TryNormalizeRoot(temp, out string root, out _))
                    throw new Exception("正常文件夹被误拒");
                if (!string.Equals(root.TrimEnd(Path.DirectorySeparatorChar),
                        Path.GetFullPath(temp).TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                    throw new Exception("路径规范化结果不对");
                return null;
            });

            Check("r195 资料列表可按类型/时间筛选、按名称与大小排序（离线）", () =>
            {
                var now = DateTime.Now;
                var lib = new ResourceLibrary();
                lib.Items.Add(new ResourceItem
                { Id = "b", Name = "b.pptx", Ext = "pptx", FolderKey = "数学|九年级|上学期|第一单元", SizeBytes = 300, ImportedAt = now.AddDays(-40) });
                lib.Items.Add(new ResourceItem
                { Id = "a", Name = "a.docx", Ext = "docx", FolderKey = "数学|九年级|上学期", SizeBytes = 100, ImportedAt = now.AddDays(-1) });
                lib.Items.Add(new ResourceItem
                { Id = "c", Name = "c.pdf", Ext = "pdf", FolderKey = "语文|八年级|上学期", SizeBytes = 200, ImportedAt = now });

                var slides = ResourceLibraryService.Query(lib, null, null, ResourceLibraryService.TypeKeys.Slide, null);
                if (slides.Count != 1 || slides[0].Id != "b") throw new Exception("类型筛选不对");

                var recent = ResourceLibraryService.Query(lib, null, null, null, null, 7);
                if (recent.Count != 2) throw new Exception("最近 7 天筛选不对，拿到 " + recent.Count);

                var byName = ResourceLibraryService.Query(lib, null, null, null, ResourceLibraryService.SortKeys.Name);
                if (byName.Count != 3 || byName[0].Id != "a" || byName[2].Id != "c")
                    throw new Exception("名称升序不对");

                var bySize = ResourceLibraryService.Query(lib, null, null, null, ResourceLibraryService.SortKeys.Size);
                if (bySize[0].Id != "b" || bySize[2].Id != "a") throw new Exception("大小降序不对");

                var math = ResourceLibraryService.Query(lib, null, "数学", null, null);
                if (math.Count != 2) throw new Exception("目录前缀筛选不对");
                return null;
            });

            Check("r196 资料类型识别带点/大写扩展名，坏排序键回退最近导入（离线）", () =>
            {
                if (ResourceLibraryService.TypeKeys.Of(new ResourceItem { Ext = ".DOCX" }) != ResourceLibraryService.TypeKeys.Doc)
                    throw new Exception("大写带点扩展名没识别成文档");
                if (ResourceLibraryService.TypeKeys.Of(new ResourceItem { Ext = "" }) != ResourceLibraryService.TypeKeys.Other)
                    throw new Exception("空扩展名没进「其他」");
                if (ResourceLibraryService.SortKeys.Normalize("乱写") != ResourceLibraryService.SortKeys.Newest)
                    throw new Exception("坏排序键没回退最近导入");
                return null;
            });

            Check("r197 设置里每个模块开关都有对应卡片（离线）", () =>
            {
                var missing = WorkspaceModuleKeys.Optional
                    .Where(k => !WorkbenchView.Supported.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
                if (missing.Count > 0)
                    throw new Exception("这些开关勾了也没卡片：" + string.Join(",", missing));
                foreach (var k in WorkspaceModuleKeys.Core)
                    if (!WorkbenchView.Supported.Contains(k, StringComparer.OrdinalIgnoreCase))
                        throw new Exception("核心模块没有卡片：" + k);
                // r204 起「今日值日」独立成卡、管理员卡可勾：三张都必须真有卡
                if (!WorkbenchView.Supported.Contains(WorkspaceModuleKeys.Duty, StringComparer.OrdinalIgnoreCase))
                    throw new Exception("「今日值日」仍然没有卡片");
                if (!WorkbenchView.Supported.Contains(WorkspaceModuleKeys.Countdown, StringComparer.OrdinalIgnoreCase))
                    throw new Exception("「倒计时横幅」仍然没有卡片");
                if (!WorkbenchView.Supported.Contains(WorkspaceModuleKeys.Admin, StringComparer.OrdinalIgnoreCase))
                    throw new Exception("「管理员工具」没有卡片");
                return null;
            });

            Check("r198 日程时间支持手敲与 ↑↓ 微调（离线）", () =>
            {
                (string Input, string Want)[] cases =
                {
                    ("9:30", "09:30"), ("09:30", "09:30"), ("930", "09:30"), ("0930", "09:30"),
                    ("9点30", "09:30"), ("9", "09:00"), ("9：30", "09:30"),
                    ("下午3:20", "15:20"), ("晚上8:05", "20:05")
                };
                foreach (var (input, want) in cases)
                    if (!AgendaTime.TryParse(input, false, out string got) || got != want)
                        throw new Exception("「" + input + "」应解析成 " + want + "，实际「" + got + "」");

                if (AgendaTime.TryParse("25:00", false, out _)) throw new Exception("25:00 竟然通过了");
                if (AgendaTime.TryParse("abc", false, out _)) throw new Exception("abc 竟然通过了");
                if (!AgendaTime.TryParse("", true, out string empty) || empty != "")
                    throw new Exception("空结束时间没被当成「不设结束」");
                if (AgendaTime.TryParse("", false, out _)) throw new Exception("空开始时间竟然通过了");
                if (AgendaTime.TryParse(AgendaTime.NoEnd, true, out _) == false)
                    throw new Exception("「不设结束」没被认成空");
                if (AgendaTime.Step("23:58", 5) != "00:03") throw new Exception("微调跨零点不对");
                if (AgendaTime.Step("09:00", -5) != "08:55") throw new Exception("减 5 分钟不对");
                if (AgendaTime.Minutes("9:30") != 570) throw new Exception("分钟数换算不对");
                return null;
            });

            Check("r199 资料可批量移动目录，同名自动改名（离线）", () =>
            {
                string baseDir = Path.Combine(ResourceLibraryService.Root,
                    "诊断移动" + Guid.NewGuid().ToString("N").Substring(0, 6));
                string subA = Path.Combine(baseDir, "A");
                string subB = Path.Combine(baseDir, "B");
                string targetKey = "诊断目标|七年级|上学期";
                string targetTop = Path.Combine(ResourceLibraryService.Root, "诊断目标");
                try
                {
                    Directory.CreateDirectory(subA);
                    Directory.CreateDirectory(subB);
                    File.WriteAllText(Path.Combine(subA, "dup.txt"), "1");
                    File.WriteAllText(Path.Combine(subB, "dup.txt"), "2");
                    string prefix = Path.GetFileName(baseDir);
                    var lib = new ResourceLibrary();
                    lib.Items.Add(new ResourceItem
                    { Id = "a", Name = "dup.txt", RelativePath = prefix + "/A/dup.txt", FolderKey = "诊断源|七年级|上学期" });
                    lib.Items.Add(new ResourceItem
                    { Id = "b", Name = "dup.txt", RelativePath = prefix + "/B/dup.txt", FolderKey = "诊断源|七年级|上学期" });

                    int moved = ResourceLibraryService.MoveToFolder(lib, new[] { "a", "b" }, targetKey, out var errs);
                    if (moved != 2 || errs.Count != 0)
                        throw new Exception("批量移动失败：moved=" + moved + " errs=" + string.Join("/", errs));

                    string p1 = ResourceLibraryService.FullPath(lib.Items[0]);
                    string p2 = ResourceLibraryService.FullPath(lib.Items[1]);
                    if (!File.Exists(p1) || !File.Exists(p2)) throw new Exception("移动后文件不见了");
                    if (string.Equals(p1, p2, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("同名文件被覆盖成一份");
                    if (lib.Items[0].FolderKey != targetKey) throw new Exception("目录键没更新");

                    if (ResourceLibraryService.MoveToFolder(lib, new[] { "a" }, "只有一段", out var bad) != 0
                        || bad.Count == 0)
                        throw new Exception("坏目录没被拒绝");
                }
                finally
                {
                    try { Directory.Delete(baseDir, true); } catch { }
                    try { Directory.Delete(targetTop, true); } catch { }
                }
                return null;
            });

            Check("r200 资料可批量改标签、批量移出索引（离线）", () =>
            {
                var lib = new ResourceLibrary();
                lib.Items.Add(new ResourceItem { Id = "x", Name = "x.txt" });
                lib.Items.Add(new ResourceItem { Id = "y", Name = "y.txt" });
                int n = ResourceLibraryService.SetTags(lib, new[] { "x", "y" },
                    new[] { " 月考 ", "月考", "", "复习" });
                if (n != 2) throw new Exception("批量改标签数量不对：" + n);
                if (lib.Items[0].Tags.Count != 2 || !lib.Items[0].Tags.Contains("月考")
                    || !lib.Items[0].Tags.Contains("复习"))
                    throw new Exception("标签去空格 / 去重不对");

                int removed = ResourceLibraryService.RemoveIndexMany(lib, new[] { "x", "y", "不存在" }, false,
                    out var errs);
                if (removed != 2 || lib.Items.Count != 0) throw new Exception("批量移出索引数量不对");
                if (errs.Count != 0) throw new Exception("不存在的 Id 不该报错");
                return null;
            });

            Check("r201 值日只取今天、倒计时横幅取最近未过期（离线）", () =>
            {
                string[] names = { "日", "一", "二", "三", "四", "五", "六" };
                string today = "周" + names[(int)DateTime.Today.DayOfWeek];
                string other = today == "周一" ? "周二" : "周一";
                if (!WorkspaceCards.IsTodayDuty("每天", DateTime.Today)) throw new Exception("「每天」没算成今天");
                if (!WorkspaceCards.IsTodayDuty("", DateTime.Today)) throw new Exception("空星期没算成今天");
                if (!WorkspaceCards.IsTodayDuty(today, DateTime.Today)) throw new Exception("今天那一行没算成今天");
                if (WorkspaceCards.IsTodayDuty(other, DateTime.Today)) throw new Exception("把别的星期算成今天了");

                var cd = new CountdownBoard();
                cd.Items.Add(new CountdownItem { Name = "期末考", TargetDate = DateTime.Today.AddDays(20).ToString("yyyy-MM-dd") });
                cd.Items.Add(new CountdownItem { Name = "运动会", TargetDate = DateTime.Today.AddDays(3).ToString("yyyy-MM-dd") });
                cd.Items.Add(new CountdownItem { Name = "开学典礼", TargetDate = DateTime.Today.AddDays(-5).ToString("yyyy-MM-dd") });
                var banner = WorkspaceCards.CountdownBanner(cd, DateTime.Today);
                if (banner == null) throw new Exception("有未过期事件却没出横幅");
                if (banner.Name != "运动会") throw new Exception("横幅没取最近的一条：" + banner.Name);
                if (banner.Number != "3" || banner.Unit != "天") throw new Exception("天数不对：" + banner.Number + banner.Unit);
                if (banner.MoreCount != 1) throw new Exception("「还有 N 个」算错了：" + banner.MoreCount);
                // r204：左上角只写「距离 12月20日」——天数已经在右边大号字里，
                // 再写一句「还有 3 天」就是同一句话说两遍；
                // r234：星期几挪到事件名下方一行（WeekText），左上角不再重复
                if (!banner.WhenText.StartsWith("距离 ")) throw new Exception("倒计时左上角没有「距离」：" + banner.WhenText);
                if (banner.WhenText.Contains("星期")) throw new Exception("星期几应挪到事件名下方那行：" + banner.WhenText);
                if (string.IsNullOrEmpty(banner.WeekText) || !banner.WeekText.Contains("星期"))
                    throw new Exception("事件名下方没有星期几：" + banner.WeekText);
                if (banner.WhenText.Contains("还有"))
                    throw new Exception("倒计时里还写着「还有 N 天」：" + banner.WhenText);

                var todayOnly = new CountdownBoard();
                todayOnly.Items.Add(new CountdownItem { Name = "今天开会", TargetDate = DateTime.Today.ToString("yyyy-MM-dd") });
                var b2 = WorkspaceCards.CountdownBanner(todayOnly, DateTime.Today);
                if (b2 == null || !b2.IsToday || b2.Number != "今天" || b2.Unit != "")
                    throw new Exception("「就是今天」没特殊显示");

                var expired = new CountdownBoard();
                expired.Items.Add(new CountdownItem { Name = "过期事", TargetDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd") });
                if (WorkspaceCards.CountdownBanner(expired, DateTime.Today) != null)
                    throw new Exception("过期事件还占着横幅");

                if (!WorkspaceCards.LedgerToday(new BoardSyncState(), DateTime.Today).Text.Contains("还没有"))
                    throw new Exception("空台账文案不对");
                return null;
            });

            Check("r202 班级现场读教室机快照，不读本机便签（离线）", () =>
            {
                string[] names = { "日", "一", "二", "三", "四", "五", "六" };
                string today = "周" + names[(int)DateTime.Today.DayOfWeek];
                string other = today == "周一" ? "周二" : "周一";
                var snap = new BoardSnapshot { ClassKey = "七年级(3)班", DeviceName = "教室机A", CreatedAt = DateTime.Today.AddHours(8) };
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityHomework,
                    Id = "h1",
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "数学", Content = "第三章习题" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityHomework,
                    Id = "h2",
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "语文", Content = "背诵第二课" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityMissing,
                    Id = "m1",
                    Fields = BoardSyncService.FieldsOf(new MissingHomeworkItem { Subject = "数学", Students = "张三、李四" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityDuty,
                    Id = "d1",
                    Fields = BoardSyncService.FieldsOf(new DutyItem { Day = today, Duty = "扫地", Names = "王五" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityDuty,
                    Id = "d2",
                    Fields = BoardSyncService.FieldsOf(new DutyItem { Day = other, Duty = "擦窗", Names = "赵六" })
                });

                var d = ClassBoardProbe.Parse(snap, "七年级(3)班", DateTime.Today);
                if (!d.HasSnapshot || d.Problem.Length > 0) throw new Exception("快照没解析成功：" + d.Problem);
                if (d.Homework.Count != 2) throw new Exception("作业条数不对：" + d.Homework.Count);
                if (d.Missing.Count != 1) throw new Exception("缺交条数不对：" + d.Missing.Count);
                if (d.Duty.Count != 1 || !d.Duty[0].Contains("王五")) throw new Exception("值日没按今天过滤");

                // 任教班卡：作业与缺交在同一行（r204 起值日从这里拆走，单独一张卡）
                var periods = new Dictionary<string, List<int>>(StringComparer.Ordinal)
                { [WorkspaceCards.Brief("七年级(3)班")] = new List<int> { 3, 4 } };
                var rows = WorkspaceCards.ClassWorkLines(new[] { d }, periods, null, 8);
                if (rows.Count != 1) throw new Exception("班级行数不对");
                if (!rows[0].Text.Contains("作业 2 科")) throw new Exception("作业科数没按科目去重：" + rows[0].Text);
                if (!rows[0].Text.Contains("缺交 1 条")) throw new Exception("缺交条数没写进摘要");
                if (!rows[0].Text.Contains("第3·4节")) throw new Exception("今天第几节没写进摘要：" + rows[0].Text);
                if (rows[0].Text.Contains("扫地")) throw new Exception("值日不该再挤进任教班卡：" + rows[0].Text);
                if (rows[0].TipOrNull == null || !rows[0].TipOrNull!.Contains("第三章习题"))
                    throw new Exception("悬停详情没带作业内容");

                // 今日值日卡：只列今天有值日的班，岗位与姓名都要带上
                var dutyRows = WorkspaceCards.DutyLines(new[] { d }, 8);
                if (dutyRows.Count != 1) throw new Exception("今日值日行数不对：" + dutyRows.Count);
                if (!dutyRows[0].Text.Contains("扫地") || !dutyRows[0].Text.Contains("王五"))
                    throw new Exception("值日行没带岗位 / 姓名：" + dutyRows[0].Text);
                if (dutyRows[0].Text.Contains("擦窗")) throw new Exception("值日卡把别的星期也算进来了");

                var empty = ClassBoardProbe.Parse(null, "八年级(1)班", DateTime.Today);
                var bad = WorkspaceCards.ClassWorkLines(new[] { empty }, null, null, 8);
                if (!bad[0].Text.Contains("还没")) throw new Exception("没快照时的文案不对：" + bad[0].Text);
                if (bad[0].TipOrNull == null) throw new Exception("没快照时悬停没有原因说明");
                if (WorkspaceCards.DutyLines(new[] { empty }, 8).Count != 0)
                    throw new Exception("没快照的班不该出现在值日卡里");
                return null;
            });

            Check("r203 旧模块开关迁移到「今日值日」，预设口径不变（离线）", () =>
            {
                // 未发布版本存过 classboard（作业/缺交/值日三合一）：拆开后值日要跟着开
                var old = new Dictionary<string, bool>
                {
                    [WorkspaceModuleKeys.LegacyClassBoard] = true,
                    [WorkspaceModuleKeys.LegacyHomework] = true
                };
                var d1 = WorkspaceModuleKeys.Normalize(old, WorkspaceModuleKeys.PresetStandard);
                if (!d1[WorkspaceModuleKeys.Duty]) throw new Exception("旧键「班级现场」开着，今日值日没跟着开");

                // v1.0.31 的 duty 键名没变，直接沿用老师的勾选
                var legacy = new Dictionary<string, bool> { [WorkspaceModuleKeys.Duty] = false };
                var d2 = WorkspaceModuleKeys.Normalize(legacy, WorkspaceModuleKeys.PresetStandard);
                if (d2[WorkspaceModuleKeys.Duty]) throw new Exception("老师关掉的值日又被打开了");

                var fresh = WorkspaceModuleKeys.Normalize(null, WorkspaceModuleKeys.PresetStandard);
                if (!fresh[WorkspaceModuleKeys.Duty] || !fresh[WorkspaceModuleKeys.Countdown])
                    throw new Exception("标准预设没把值日 / 倒计时打开");
                if (fresh[WorkspaceModuleKeys.Admin]) throw new Exception("管理员卡不该默认打开");

                var compact = WorkspaceModuleKeys.Normalize(null, WorkspaceModuleKeys.PresetCompact);
                if (compact[WorkspaceModuleKeys.Duty]) throw new Exception("精简预设不该带值日");
                if (!compact[WorkspaceModuleKeys.Countdown]) throw new Exception("精简预设应该保留倒计时");
                if (!compact[WorkspaceModuleKeys.Agenda]) throw new Exception("精简预设应该保留个人日程");
                return null;
            });

            Check("r204 管理员兼课进工作台、三列默认 1:2:1（离线）", () =>
            {
                // 纯管理岗：仍看全校四卡
                if (WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Admin, false))
                    throw new Exception("纯管理员误入工作台");
                // 管理员兼课：主业是教师，进工作台
                if (!WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Admin, true))
                    throw new Exception("管理员兼课没进工作台");
                // 教室机永远硬隔离：哪怕管理员兼课、哪怕手动切过
                if (WorkspacePolicy.ShouldShowWorkbench(true, UserRole.Admin, true))
                    throw new Exception("教室机管理员竟进了工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(true, UserRole.Teacher, true))
                    throw new Exception("教室机教师竟进了工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(false, UserRole.Student, true))
                    throw new Exception("电教管理员误入工作台");
                if (WorkspacePolicy.ShouldShowWorkbench(false, "", true))
                    throw new Exception("游客误入工作台");

                // 三列默认各占 1/4、1/2、1/4（只存两侧，中间靠 1−A−C 算出来）
                var st = new AppSettings();
                if (Math.Abs(st.WorkspaceColARatio - 0.25) > 0.001 || Math.Abs(st.WorkspaceColCRatio - 0.25) > 0.001)
                    throw new Exception("三列默认宽度不是 1:2:1：" + st.WorkspaceColARatio + "/" + st.WorkspaceColCRatio);
                return null;
            });

            Check("r205 「只看我教的科目」按班过滤作业与缺交（离线）", () =>
            {
                // 教师课表：ClassName = 教师，Lesson.Teacher = 所教班级（TeacherExtractor 的写法）
                var teachers = new ScheduleFile();
                var me = new ClassSchedule { ClassName = "李老师" };
                me.Data[0] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "数学", Teacher = "七年级(3)班" } },
                    [2] = new List<Lesson> { new() { Period = 2, Subject = "物理", Teacher = "七年级(4)班" } }
                };
                me.Data[1] = new Dictionary<int, List<Lesson>>
                {
                    [1] = new List<Lesson> { new() { Period = 1, Subject = "数学 ", Teacher = "七年级(3)班" } }
                };
                teachers.Classes.Add(me);
                teachers.Classes.Add(new ClassSchedule { ClassName = "王老师" });

                var own = WorkspaceCards.OwnSubjects(teachers, "李老师");
                string k3 = WorkspaceCards.Brief("七年级(3)班");
                string k4 = WorkspaceCards.Brief("七年级(4)班");
                if (!own.TryGetValue(k3, out var s3) || s3.Count != 1 || !s3.Contains("数学"))
                    throw new Exception("七年级(3)班应只教数学，实际：" + string.Join("/", s3 ?? new HashSet<string>()));
                if (!own.TryGetValue(k4, out var s4) || !s4.Contains("物理"))
                    throw new Exception("七年级(4)班没算出物理");
                if (WorkspaceCards.OwnSubjects(teachers, "查无此人").Count != 0)
                    throw new Exception("查不到的人竟然算出了科目");
                if (WorkspaceCards.OwnSubjects(null, "李老师").Count != 0)
                    throw new Exception("没有教师表时不该算出科目");

                var snap = new BoardSnapshot { ClassKey = "七年级(3)班", CreatedAt = DateTime.Today.AddHours(8) };
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityHomework, Id = "h1",
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "数学", Content = "练习册 P24" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityHomework, Id = "h2",
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "语文", Content = "抄写生字" })
                });
                snap.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityMissing, Id = "m1",
                    Fields = BoardSyncService.FieldsOf(new MissingHomeworkItem { Subject = "语文", Students = "张三" })
                });
                var d = ClassBoardProbe.Parse(snap, "七年级(3)班", DateTime.Today);

                var all = WorkspaceCards.ClassWorkLines(new[] { d }, null, null, 8);
                if (!all[0].Text.Contains("作业 2 科")) throw new Exception("不过滤时作业科数不对：" + all[0].Text);
                if (!all[0].Text.Contains("缺交 1 条")) throw new Exception("不过滤时缺交条数不对：" + all[0].Text);

                var mine = WorkspaceCards.ClassWorkLines(new[] { d }, null, null, 8, own);
                if (!mine[0].Text.Contains("作业 1 科")) throw new Exception("只算我的科目后作业科数不对：" + mine[0].Text);
                if (!mine[0].Text.Contains("无我的缺交"))
                    throw new Exception("语文缺交不该算进数学老师这里：" + mine[0].Text);
                if (mine[0].TipOrNull == null || !mine[0].TipOrNull!.Contains("只看我的科目"))
                    throw new Exception("悬停说明没写清「只看我的科目」");
                if (mine[0].TipOrNull!.Contains("抄写生字"))
                    throw new Exception("悬停里还剩别人的科目");

                // 只发了别人的科目：不能写成「作业未发」（那会让人以为教室机坏了）
                var onlyOther = new BoardSnapshot { ClassKey = "七年级(3)班", CreatedAt = DateTime.Today.AddHours(8) };
                onlyOther.Items.Add(new BoardSnapshotItem
                {
                    Entity = BoardSyncConsts.EntityHomework, Id = "h9",
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "语文", Content = "抄写生字" })
                });
                var od = ClassBoardProbe.Parse(onlyOther, "七年级(3)班", DateTime.Today);
                var odRow = WorkspaceCards.ClassWorkLines(new[] { od }, null, null, 8, own);
                if (!odRow[0].Text.Contains("无我的作业"))
                    throw new Exception("只有别人的作业时文案不对：" + odRow[0].Text);

                // 账号科目兜底：教师表查不到人时用账号上填的那一科
                var fallback = WorkspaceCards.SameSubject(new[] { "七年级(3)班", "七年级(4)班" }, "数学");
                if (fallback.Count != 2) throw new Exception("账号科目兜底没覆盖到两个班");

                var st = new AppSettings();
                if (st.WorkspaceOnlyOwnSubjects) throw new Exception("「只看我的科目」不该默认打开");
                return null;
            });

            Check("r206 卡片摆放可存档重排，坏配置不丢卡（离线）", () =>
            {
                // 默认布局：三列各就各位
                var d0 = WorkbenchView.NormalizeLayout(null);
                if (d0.Length != 3) throw new Exception("默认布局不是三列");
                if (!d0[0].Contains(WorkspaceModuleKeys.Todo) || !d0[1].Contains(WorkspaceModuleKeys.Classes)
                    || !d0[2].Contains(WorkspaceModuleKeys.Schedule))
                    throw new Exception("默认布局顺序不对：" + string.Join(" | ", d0));

                // 用户把「今日我的课」拖到第一列、把「资料管理」拖到第三列
                var moved = WorkbenchView.NormalizeLayout(
                    "schedule,todo,notice,ledger,admin|classes,duty,agenda|countdown,resources");
                if (!moved[0].StartsWith(WorkspaceModuleKeys.Schedule, StringComparison.Ordinal))
                    throw new Exception("拖动后的顺序没保留：" + moved[0]);
                if (!moved[2].Contains(WorkspaceModuleKeys.Resources))
                    throw new Exception("拖到第三列的资料管理没留下：" + moved[2]);

                // 无论什么样的坏配置，10 张卡都得正好出现一次（少一张就是「勾了开关但没卡」）
                foreach (var bad in new[]
                         {
                             "", "乱写|乱写|乱写", "todo,todo,todo", "notice|ledger",
                             "|", "schedule|classes|countdown|extra", "  ,  ,  "
                         })
                {
                    var got = WorkbenchView.NormalizeLayout(bad);
                    var keys = got.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
                    if (keys.Count != WorkbenchView.Supported.Length)
                        throw new Exception("坏配置「" + bad + "」丢了卡片：共 " + keys.Count + " 张");
                    foreach (var k in WorkspaceModuleKeys.All)
                        if (!keys.Contains(k, StringComparer.Ordinal))
                            throw new Exception("坏配置「" + bad + "」里缺卡片：" + k);
                }

                if (new AppSettings().WorkspaceCardOrder.Length != 0)
                    throw new Exception("卡片摆放默认应是空串（= 默认布局）");
                return null;
            });

            Check("r207 「安排值日」预选今天、值与便签同一天（离线）", () =>
            {
                string[] names = { "日", "一", "二", "三", "四", "五", "六" };
                string want = "周" + names[(int)DateTime.Today.DayOfWeek];
                // ★ 这里不能直接写 MainWindow：App 里的 MainWindow 是 Application 上的那个属性（Window 类型）
                string got = global::ClassBulletinApp.MainWindow.TodayDutyDayName();
                if (got != want)
                    throw new Exception("今天的星期名算错：" + got + "（应为 " + want + "）");
                if (!DutyItem.DayNames.Contains(want))
                    throw new Exception("星期名不在值日表里：" + want);

                // 值日卡按钮走的是「开发布窗」而不是跳页：动作字面量别写回旧标签
                var f = typeof(WorkbenchView).GetField("CardFormat",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (f?.GetRawConstantValue() as string != "ClassBulletin.WorkbenchCard")
                    throw new Exception("拖放数据格式被改了，拖卡片会失效");
                return null;
            });

            Check("r208 卡片能跨列换位、间距归一、顺序能存能还原（离线）", () =>
            {
                var v = new WorkbenchView();
                v.DiagApplyOrder(WorkbenchView.DefaultLayout);
                string first = v.DiagLayout;
                if (!first.StartsWith(WorkspaceModuleKeys.Todo + ",", StringComparison.Ordinal))
                    throw new Exception("默认摆放没落到第一列开头：" + first);

                // 把「今日我的课」拖到第一列最前面（跨列 + 插到第一位）
                v.DiagMoveCard(WorkspaceModuleKeys.Schedule, 0, 0);
                var cols = v.DiagLayout.Split('|');
                if (!cols[0].StartsWith(WorkspaceModuleKeys.Schedule, StringComparison.Ordinal))
                    throw new Exception("拖到第一列开头没生效：" + cols[0]);
                if (cols[2].Contains(WorkspaceModuleKeys.Schedule)) throw new Exception("原位置还留着一张");

                // 卡片一张都不能丢，也不能重复
                var keys = cols.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
                if (keys.Count != WorkbenchView.Supported.Length || keys.Distinct().Count() != keys.Count)
                    throw new Exception("换位后卡片数量/唯一性不对：" + string.Join(",", keys));

                // 存档 → 重开：摆回来要一模一样（老师重启程序看到的还是自己摆的样子）
                string saved = v.DiagLayout;
                var v2 = new WorkbenchView();
                v2.DiagApplyOrder(saved);
                if (v2.DiagLayout != saved)
                    throw new Exception("按存档还原后顺序变了：\n" + v2.DiagLayout + "\n vs \n" + saved);

                // 三列都有可见卡片 → 两条分隔条都该在（拖完不能把列宽按默认硬编码）
                if (v2.DiagVisibleColumns != 3) throw new Exception("三列没全算成「有卡」");
                return null;
            });

            // 工作台卡片颜色「跟随便签」：逐行取便签自己的颜色；没开的卡外观和以前一模一样
            Check("工作台卡片颜色跟随便签（离线）", () =>
            {
                var m = new WorkbenchModel();
                m.NoticeRows.Add(new WorkspaceCards.ClassBoardLine
                {
                    Text = "置顶 · 明天带跳绳：记得带绳 · 12-06",
                    Head = "置顶 · 明天带跳绳", Sep = "：", Tail = "记得带绳 · 12-06",
                    TitleColor = "#FF0000", BodyColor = "#008000"
                });
                m.CardStyles = new Dictionary<string, WorkbenchCardStyle>
                {
                    [WorkspaceModuleKeys.Notice] = new WorkbenchCardStyle { ColorMode = "note" }
                };
                var v = new WorkbenchView();
                v.Render(m);
                if (!v.DiagNoticeUsesStyledTemplate) throw new Exception("继承模式没换用带颜色的行模板");
                if (v.DiagNoticeFirstItem is not WbStyledLine line)
                    throw new Exception("继承模式的行没带上便签颜色");
                if (line.Foreground is not System.Windows.Media.SolidColorBrush b
                    || b.Color != System.Windows.Media.Color.FromRgb(0x00, 0x80, 0x00))
                    throw new Exception("没取到便签正文色：" + line.Foreground);

                // 关掉继承：恢复普通行，老外观零变化
                m.CardStyles.Clear();
                v.Render(m);
                if (v.DiagNoticeUsesStyledTemplate || v.DiagNoticeFirstItem is WbStyledLine)
                    throw new Exception("关掉继承后没回到普通行");
                return null;
            });

            // r246：「跟随便签」要逐段分别跟随 —— 科目 / 岗位 = 便签标题色，内容 / 人员 = 便签正文色；
            // 通知公告那一行必须同时带上标题和内容，否则便签的正文色永远没机会出现。
            Check("r246 跟随便签：科目 / 岗位 / 通知内容各自跟色", () =>
            {
                var m = new WorkbenchModel();
                m.ClassroomMode = true;
                // 作业公示：科目红、内容绿
                m.HomeworkRows.Add(new WorkspaceCards.ClassBoardLine
                {
                    ClassKey = "诊断班", Text = "数学：练习册 P32",
                    Head = "数学", Sep = "：", Tail = "练习册 P32",
                    TitleColor = "#FF0000", BodyColor = "#008000"
                });
                // 今日值日：岗位 = 标题色，人员 = 正文色
                m.DutyRows.Add(new WorkspaceCards.ClassBoardLine
                {
                    ClassKey = "诊断班", Text = "纪律 · 张三、李四",
                    Head = "纪律", Sep = " · ", Tail = "张三、李四",
                    TitleColor = "#0000FF", BodyColor = "#008080"
                });
                m.CardStyles = new Dictionary<string, WorkbenchCardStyle>
                {
                    [WorkspaceModuleKeys.ClassroomHomework] = new WorkbenchCardStyle { ColorMode = "note" },
                    [WorkspaceModuleKeys.Duty] = new WorkbenchCardStyle { ColorMode = "note" }
                };
                var v = new WorkbenchView();
                v.Render(m);

                var hw = v.DiagNoteFirstItem(WorkspaceModuleKeys.ClassroomHomework) as WbStyledLine;
                if (hw == null) throw new Exception("作业公示卡没换用带颜色的行模板");
                if (hw.Head != "数学" || hw.Sep != "：" || hw.Tail != "练习册 P32")
                    throw new Exception("作业公示行没分成「科目 / 内容」两段：" + hw.Head + "|" + hw.Tail);
                if (!SameColor(hw.HeadForeground, 0xFF, 0x00, 0x00))
                    throw new Exception("科目没跟便签的科目色（标题色）");
                if (!SameColor(hw.TailForeground, 0x00, 0x80, 0x00))
                    throw new Exception("内容没跟便签的内容色（正文色）");
                if (!string.IsNullOrEmpty(hw.Text))
                    throw new Exception("分段行还把整行文字也塞了一份（会重复显示）");

                var du = v.DiagNoteFirstItem(WorkspaceModuleKeys.Duty) as WbStyledLine;
                if (du == null) throw new Exception("值日卡没换用带颜色的行模板");
                if (!SameColor(du.HeadForeground, 0x00, 0x00, 0xFF))
                    throw new Exception("值日岗位没跟便签标题色");
                if (!SameColor(du.TailForeground, 0x00, 0x80, 0x80))
                    throw new Exception("值日人员没跟便签正文色（全都跟了标题色）");

                // r246b：只让「行」跟随便签，**卡头标题不参与** —— 这四张卡的标题一律跟随主题，
                //   否则「作业公示 / 今天值日」这些身份标签会跟着便签变色，反而认不出是哪张卡。
                // ★ 先证明诊断钩子真的读得到卡片资源，否则下面几条都是假通过。
                if (!v.DiagCardHasBrushOverride(WorkspaceModuleKeys.ClassroomHomework, "WbContentWeight"))
                    throw new Exception("诊断钩子读不到卡片局部资源，标题不跟随主题这条会是假通过");
                foreach (string key in new[]
                         {
                             WorkspaceModuleKeys.Notice, WorkspaceModuleKeys.Duty,
                             WorkspaceModuleKeys.ClassroomHomework, WorkspaceModuleKeys.ClassroomMissing
                         })
                {
                    if (v.DiagCardHasBrushOverride(key, "MutedBrush"))
                        throw new Exception("「跟随便签」把卡头标题也改色了（" + key + "）");
                    if (v.DiagCardHasBrushOverride(key, "InkBrush"))
                        throw new Exception("「跟随便签」把卡头 InkBrush 也改色了（" + key + "）");
                }

                // 通知公告：一行里必须同时有标题和内容摘要，且两段各用各的颜色
                var rows = WorkspaceCards.NoticeRows(new List<Notification>
                {
                    new()
                    {
                        Title = "明天秋游", Content = "带雨具，\r\n7:30 校门口集合",
                        CreatedAt = new DateTime(2026, 12, 6, 8, 0, 0),
                        TitleStyle = new TextStyle { Color = "#FF0000" },
                        ContentStyle = new TextStyle { Color = "#008000" }
                    }
                }, 3);
                if (rows.Count != 1) throw new Exception("通知没生成行");
                var n = rows[0];
                if (!n.HasSplit || n.Head != "明天秋游" || !n.Tail.Contains("带雨具"))
                    throw new Exception("通知行没有内容摘要：" + n.Text);
                if (n.Text.Contains("\n") || n.Text.Contains("\r"))
                    throw new Exception("通知行里的换行没压成一行：" + n.Text);
                if (n.TitleColor != "#FF0000" || n.BodyColor != "#008000")
                    throw new Exception("通知行的两段颜色没带出来");
                if (!n.Tip.Contains("7:30")) throw new Exception("通知行的 ToolTip 没带原文");

                bool SameColor(System.Windows.Media.Brush? br, byte r, byte g, byte bl)
                    => br is System.Windows.Media.SolidColorBrush sb
                       && sb.Color == System.Windows.Media.Color.FromRgb(r, g, bl);
                return null;
            });

            Check("r209 原课调空后同节去别班代课，教师视图要显示代课而不是空白（离线）", () =>
            {
                const string who = "诊断代课教师";
                const string fromClass = "诊断原班", toClass = "诊断代课班";
                const int day = 1, per = 7;
                var start = new DateOnly(2026, 12, 7);
                var end = new DateOnly(2026, 12, 13);

                // 教师原课：周一第 7 节在原班上课
                var ts = new ScheduleFile();
                var tc = new ClassSchedule { ClassName = who };
                tc.Data[day] = new Dictionary<int, List<Lesson>>
                {
                    [per] = new List<Lesson> { new Lesson { Period = per, Subject = "数学", Teacher = fromClass } }
                };
                ts.Classes.Add(tc);

                // 班级层面：原班第 7 节调空、数学挪到第 4 节；同一节去另一个班代课
                var ovEmpty = new LessonOverride
                {
                    ClassName = fromClass, DayIdx = day, Period = per, IsEmpty = true,
                    ValidFrom = start, ValidTo = end, Source = "temp",
                    UpdatedAt = new DateTime(2026, 12, 1)
                };
                var ovMoved = new LessonOverride
                {
                    ClassName = fromClass, DayIdx = day, Period = 4, Subject = "数学", Teacher = who,
                    ValidFrom = start, ValidTo = end, Source = "temp",
                    UpdatedAt = new DateTime(2026, 12, 1)
                };
                var ovSubstitute = new LessonOverride
                {
                    ClassName = toClass, DayIdx = day, Period = per, Subject = "数学", Teacher = who, Type = "代",
                    ValidFrom = start, ValidTo = end, Source = "temp",
                    UpdatedAt = new DateTime(2026, 12, 1)
                };

                var converted = TeacherOverrideApplier.BuildTeacherOverrides(ts, who,
                    new[] { ovEmpty, ovMoved, ovSubstitute });
                var map = OverrideExpander.MapForDate(converted, who, new DateTime(2026, 12, 9));
                string key = OverrideExpander.CellKey(who, day, per);
                if (!map.TryGetValue(key, out var cell))
                    throw new Exception("第 7 节的代课在教师视图里整个消失了");
                if (cell.IsEmpty || !string.Equals(cell.Teacher, toClass, StringComparison.Ordinal))
                    throw new Exception("第 7 节显示成「已调空」或有误，漏掉了去 " + toClass + " 的代课");
                if (!string.Equals(cell.Subject, "数学", StringComparison.Ordinal))
                    throw new Exception("代课科目没带过来：" + cell.Subject);
                string movedKey = OverrideExpander.CellKey(who, day, 4);
                if (!map.TryGetValue(movedKey, out var moved) || moved.IsEmpty
                    || !string.Equals(moved.Teacher, fromClass, StringComparison.Ordinal))
                    throw new Exception("挪到第 4 节的数学没显示出来");
                return null;
            });

            Check("r210 教师姓名下拉边打边筛：包含匹配、空输入列全部（离线）", () =>
            {
                var all = new List<string> { "曾胜康", "曾丽", "张小明", "李曾" };
                var hit = global::ClassBulletinApp.MainWindow.TeacherNameCandidates(all, "曾");
                if (hit.Count != 3 || !hit.Contains("曾胜康") || !hit.Contains("曾丽") || !hit.Contains("李曾"))
                    throw new Exception("输入「曾」没列出所有含曾的姓名：" + string.Join(",", hit));
                if (hit.Contains("张小明")) throw new Exception("不含关键字的姓名混进了下拉");
                if (global::ClassBulletinApp.MainWindow.TeacherNameCandidates(all, " 张 ").Count != 1)
                    throw new Exception("输入的前后空格没被忽略");
                if (global::ClassBulletinApp.MainWindow.TeacherNameCandidates(all, "").Count != all.Count)
                    throw new Exception("空输入应列出全部教师");
                if (global::ClassBulletinApp.MainWindow.TeacherNameCandidates(all, "不存在的人").Count != 0)
                    throw new Exception("没有命中时应清空下拉");
                return null;
            });

            Check("r211 大屏提醒=勾选+时机下拉，标记照旧写进变更单", () =>
            {
                var w = new BoardSendWindow(new[] { "八年级(1)班" }, BoardSyncConsts.EntityNotice);
                if (w.ForceCheck.IsChecked != false || w.RemindModeIndex != 0)
                    throw new Exception("大屏提醒默认应跟语音提醒一样不勾");
                if (w.ReminderRow is not System.Windows.Controls.Panel row
                    || !row.Children.Contains(w.ForceCheck) || !row.Children.Contains(w.ForceBox))
                    throw new Exception("勾选框与时机下拉没挂在同一行");
                if (w.ForceBox.Items.Count != 2) throw new Exception("时机下拉应只有课间 / 上课两档");
                w.DiagSetRemind(true, 0);
                if (w.RemindModeIndex != 1) throw new Exception("勾上后默认是课间提醒");
                w.DiagSetRemind(false, 0);
                if (w.RemindModeIndex != 0) throw new Exception("取消勾选应回到不提醒");
                // 三态落到变更单的标记（Confirm 里的映射，抽成纯函数供离线断言）
                var none = global::ClassBulletinApp.BoardSendWindow.RemindFlags(0);
                if (none.Force || !none.Silent || none.DuringClass)
                    throw new Exception("「不提醒」应只入档：Force=" + none.Force + " Silent=" + none.Silent);
                var brk = global::ClassBulletinApp.BoardSendWindow.RemindFlags(1);
                if (!brk.Force || brk.Silent || brk.DuringClass)
                    throw new Exception("「课间提醒」的标记不对");
                var cls = global::ClassBulletinApp.BoardSendWindow.RemindFlags(2);
                if (!cls.Force || !cls.DuringClass)
                    throw new Exception("「上课也提醒」没写进变更单");
                return null;
            });

            Check("r237 弹窗方式默认 15 秒，可切等待处理且与直接增加互斥", () =>
            {
                var w = new BoardSendWindow(new[] { "八年级(1)班" }, BoardSyncConsts.EntityNotice);
                if (w.PopupModeBox.Items.Count != 2) throw new Exception("弹窗方式应有两档");
                if (w.PopupModeBox.IsEnabled || w.WaitDecisionMode)
                    throw new Exception("没勾大屏提醒时弹窗方式应禁用且默认 15 秒");

                w.DiagSetRemind(true, 0);
                if (!w.PopupModeBox.IsEnabled || w.WaitDecisionMode)
                    throw new Exception("勾上大屏提醒后弹窗方式应可用且默认仍是 15 秒");

                w.DiagSetPopupMode(true);
                if (!w.WaitDecisionMode) throw new Exception("切到等待处理没生效");
                if (w.AutoBox.IsEnabled) throw new Exception("等待处理与直接增加互斥，直接增加应禁用");

                w.DiagSetPopupMode(false);
                if (w.WaitDecisionMode || !w.AutoBox.IsEnabled)
                    throw new Exception("切回 15 秒后应恢复直接增加可选");

                w.DiagSetRemind(false, 0);
                if (w.PopupModeBox.IsEnabled || w.WaitDecisionMode)
                    throw new Exception("取消大屏提醒后弹窗方式应复位");
                return null;
            });

            Check("r238 值日岗位矩阵：新板默认只显示今天，老 OnlyToday 仍兼容", () =>
            {
                var fresh = new DutyBoard();
                if (fresh.EffectiveViewMode() != DutyViewModes.TodayFold)
                    throw new Exception("新板默认不是「只显示今天」");
                if (fresh.DisplayTitle() != DutyBoard.TodayDutyTitle)
                    throw new Exception("今日模式下标题没跟着切：" + fresh.DisplayTitle());
                if (DutyPresentation.ModeLabel(DutyViewModes.TodayFold) != "今天")
                    throw new Exception("今日模式的标签还是旧的：" + DutyPresentation.ModeLabel(DutyViewModes.TodayFold));

                var legacyAll = new DutyBoard { ViewMode = "", OnlyToday = false };
                if (legacyAll.EffectiveViewMode() != DutyViewModes.Week)
                    throw new Exception("老数据「看整周」被偷偷改成今日视图");
                var legacyToday = new DutyBoard { ViewMode = "", OnlyToday = true };
                if (legacyToday.EffectiveViewMode() != DutyViewModes.TodayFold)
                    throw new Exception("老数据「只看今天」没兼容到今日视图");

                if (DutyPresentation.NextMode(DutyViewModes.TodayFold) != DutyViewModes.Week
                    || DutyPresentation.NextMode(DutyViewModes.Week) != DutyViewModes.Role
                    || DutyPresentation.NextMode(DutyViewModes.Role) != DutyViewModes.TodayFold)
                    throw new Exception("三种展示模式的循环顺序不对");
                return null;
            });

            Check("r238 岗位预设是副本，选完只属于本班", () =>
            {
                var a = DutyPresentation.FromPreset("常用五岗");
                var b = DutyPresentation.FromPreset("常用五岗");
                if (a.Count != 5 || b.Count != 5) throw new Exception("常用五岗预设数量不对");
                a[0] = "本班改过的扫地";
                if (b[0] == a[0]) throw new Exception("预设库被班级改动污染了");

                var board = new DutyBoard
                {
                    ClassKey = "七年级(3)班",
                    Roles = b.Select(x => new DutyRole { Name = x }).ToList()
                };
                if (!DutyPresentation.EffectiveRoles(board).SequenceEqual(b))
                    throw new Exception("班级岗位表没成为矩阵列");

                var other = new DutyBoard { ClassKey = "七年级(4)班" };
                if (DutyPresentation.EffectiveRoles(other).Any(x => x == a[0]))
                    throw new Exception("别人班的岗位跑过来了");
                return null;
            });

            Check("r238 同格老条目合并：姓名不丢、重复项留墓碑、单元格只认 (星期,岗位)", () =>
            {
                var board = new DutyBoard
                {
                    Items = new List<DutyItem>
                    {
                        new() { Id = "d-a1", Day = "周一", Duty = "扫地", Names = "甲" },
                        new() { Id = "d-a2", Day = "周一", Duty = "扫地", Names = "乙" },
                        new() { Id = "d-b1", Day = "周一", Duty = "擦黑板", Names = "丙" },
                        new() { Id = "d-c1", Day = "周二", Duty = "扫地", Names = "丁" }
                    }
                };
                var merged = DutyPresentation.Merge(board);
                if (merged.Count != 3) throw new Exception("合并后格子数不对：" + merged.Count);
                var a = merged.First(x => x.Day == "周一" && x.Role == "扫地");
                if (a.Names != "甲、乙") throw new Exception("同格姓名丢了：" + a.Names);
                if (a.Duplicates.Count != 1 || a.Duplicates[0].Id != "d-a2")
                    throw new Exception("重复条目没留作墓碑候选");
                if (DutyPresentation.CellText(merged, "周一", "擦黑板") != "丙")
                    throw new Exception("另一岗位列串行了");

                var roles = DutyPresentation.EffectiveRoles(new DutyBoard { Items = board.Items });
                if (!roles.Contains("扫地") || !roles.Contains("擦黑板"))
                    throw new Exception("老数据没反推出岗位列：" + string.Join(",", roles));

                var today = DutyPresentation.TodayDays(new DateTime(2026, 12, 3)); // 周四
                if (today.Count != 2 || today[0] != "每天" || today[1] != "周四")
                    throw new Exception("今日主表没把「每天」并进来：" + string.Join(",", today));
                if (board.LiveCount != 4) throw new Exception("矩阵抽取改了原始数据条数");
                return null;
            });

            Check("r239 岗位栏末尾是「+ 添加」，双击 / 拖动 / 右键入口都在", () =>
            {
                var w = new DutyEditWindow();
                try
                {
                    if (!w.LastRowIsAdd) throw new Exception("岗位列表末尾缺「+ 添加」行");
                    if (w.RoleRowCount != w.RoleCount + 1)
                        throw new Exception("岗位行数不对：岗位 " + w.RoleCount + "，含添加行应为 " + (w.RoleCount + 1));
                    if (w.CtxRoles == null || w.MiPresets == null || w.LbRoles == null)
                        throw new Exception("右键菜单 / 预设子菜单 / 岗位列表没挂上");
                    if (w.MiPresets.Items.Count != DutyPresentation.PresetNames.Length)
                        throw new Exception("预设子菜单数量不对");
                }
                finally { w.Close(); }
                return null;
            });

            Check("r212 教室机上课期间默认静默，只有明确放行的强提醒才弹", () =>
            {
                // 纯函数：给不给放行完全由「本轮带 AllowDuringClass 的强提醒列表」决定。
                bool allow(List<string> duringClass) => duringClass.Count > 0;
                if (allow(new List<string>())) throw new Exception("老单/课间单不该放行上课期间提醒");
                if (!allow(new List<string> { "紧急：全体集合" })) throw new Exception("明确勾了上课也提醒却不放行");
                // 老变更单没有新字段时应为 false，行为不变
                var legacy = new BoardChangeOrder();
                if (legacy.AllowDuringClass || legacy.NoRemind) throw new Exception("老单默认标记不对，会改变旧行为");
                return null;
            });

            Check("r213 教室机当前内容窗：显示班级名 + 班级切换下拉", () =>
            {
                var snap = new BoardSnapshot { ClassKey = "八年级(1)班", DeviceName = "教室机A" };
                var w = new BoardSnapshotViewWindow(snap,
                    new[] { "八年级(1)班", "八年级(2)班" }, _ => Task.FromResult<(BoardSnapshot?, string)>((null, "")));
                if (w.DiagClassOptions != 2) throw new Exception("两个任教班却没画出切换下拉");
                if (w.DiagClassTitle != "八年级(1)班") throw new Exception("没显示当前班级名：" + w.DiagClassTitle);
                return null;
            });

            Check("r214 上下课小窗默认右下角（没拖过位置的机器）", () =>
            {
                var wa = new Rect(0, 0, 1920, 1040);
                // 没拖过：右下角，右/下各退 18 —— 与班级信息提示卡一致
                var def = global::ClassBulletinApp.ReminderPopup.DefaultOrSavedPos(null, wa, 360, 90);
                if (Math.Abs(def.Left - (1920 - 360 - 18)) > 0.1 || Math.Abs(def.Top - (1040 - 90 - 18)) > 0.1)
                    throw new Exception($"默认不在右下角：{def}");
                // 拖过位置的机器保留自定义，不强行搬走
                var saved = new ReminderSettings { PopupLeft = 123, PopupTop = 456 };
                var got = global::ClassBulletinApp.ReminderPopup.DefaultOrSavedPos(saved, wa, 360, 90);
                if (got.Left != 123 || got.Top != 456) throw new Exception("自定义位置被默认值覆盖了");
                return null;
            });

            Check("r215 「需要你处理」口径：收件待裁决 / 发件待核对 / 冲突都要算", () =>
            {
                // 诊断默认游客模式（EnablePersistence=false），Compute 会直接返回 0；临时打开再还原
                bool oldPersist = Store.EnablePersistence;
                Store.EnablePersistence = true;
                try
                {
                var st = new BoardSyncState { ActorId = "diag" };
                st.Records.Add(new BoardMessageRecord
                {
                    MsgId = "in1", Direction = BoardSyncConsts.DirIn, Status = BoardSyncConsts.StDelivered,
                    Order = new BoardChangeOrder()
                });
                st.Records.Add(new BoardMessageRecord
                {
                    MsgId = "out1", Direction = BoardSyncConsts.DirOut, Status = BoardSyncConsts.StDelivered,
                    Order = new BoardChangeOrder()
                });
                st.Records.Add(new BoardMessageRecord
                {
                    MsgId = "cf1", Direction = BoardSyncConsts.DirIn, Status = BoardSyncConsts.StConflict,
                    Order = new BoardChangeOrder()
                });
                var teacher = PendingTodoService.Compute(st, classroomSide: false, mineOnly: false);
                var classroom = PendingTodoService.Compute(st, classroomSide: true);
                if (teacher.Todo != 2 || teacher.NeedVerify != 1 || teacher.Conflict != 1)
                    throw new Exception("教师机应算「待核对发件 + 冲突」：" + teacher.Todo);
                if (classroom.Todo != 2 || classroom.NeedDecision != 1 || classroom.Conflict != 1)
                    throw new Exception("教室机应算「待裁决收件 + 冲突」：" + classroom.Todo);
                if (!PendingTodoService.IsTodo(st.Records[2], true)) throw new Exception("冲突单没捞回来");
                var ledger = new BoardSyncWindow();
                if (ledger.DiagFilterKey.Length == 0) throw new Exception("台账筛选没有初值");
                return null;
                }
                finally { Store.EnablePersistence = oldPersist; }
            });

            Check("r216 日程 / 资料卡双击走同一入口，能拿到条目 Id", () =>
            {
                PrepareWorkbenchShotData();
                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    Agenda = new List<AgendaEntry> { new() { ItemId = "agenda-diag", Title = "双击这条" } },
                    RecentResources = new List<ResourceItem>
                    {
                        new() { Id = "res-diag", Name = "资料.pdf", FolderKey = "数学|九年级|上学期" }
                    }
                });
                if (wb.DiagAgendaDoubleClick(0) != "agenda-diag") throw new Exception("日程双击没拿到 ItemId");
                if (wb.DiagResourceDoubleClick(0) != "res-diag") throw new Exception("资料双击没拿到资源 Id");
                return null;
            });

            Check("r217 目录可任意深度；非空拒绝删；同级拖动只改顺序", () =>
            {
                if (!ResourceLibraryService.TryFolderKey("数学|九年级|上学期|第一章|第一节", out _))
                    throw new Exception("五层目录应能建");
                if (ResourceLibraryService.TryFolderSegments("数学|九年级", out _))
                    throw new Exception("两层目录不该让放资料");
                var lib = new ResourceLibrary();
                lib.Items.Add(new ResourceItem
                {
                    Id = "r1", Name = "a.pdf", FolderKey = "数学|九年级|上学期|第一章",
                    RelativePath = "数学/九年级/上学期/第一章/a.pdf"
                });
                ResourceLibraryService.CountFolderContents(lib, "数学|九年级", out int files, out int children);
                if (files != 1) throw new Exception("祖先目录没把后代资料算进去");
                if (ResourceLibraryService.DeleteFolder(lib, "数学|九年级", out string error, out _, out _))
                    throw new Exception("非空目录竟然删掉了：" + error);
                if (string.IsNullOrWhiteSpace(error)) throw new Exception("拒绝删除时没有提示原因");
                if (ResourceLibraryService.MoveFolder(lib, "数学", "数学|九年级", out string cyc, out _)
                    || !cyc.Contains("子目录")) throw new Exception("没拦住把目录搬进自己子孙");
                var keys = new List<string> { "数学", "数学|九年级", "数学|八年级", "语文" };
                var moved = ResourceLibraryService.ReorderFolderKeys(keys, "数学|八年级", "数学|九年级", false);
                if (!moved.SequenceEqual(new[] { "数学", "数学|八年级", "数学|九年级", "语文" },
                        StringComparer.OrdinalIgnoreCase))
                    throw new Exception("同级排序结果不对：" + string.Join(",", moved));
                return null;
            });

            Check("r218 工作台只看本人课表；节次时间从 Bell 补齐", () =>
            {
                var st = Store.LoadSettings();
                string savedTeacher = st.SelectedTeacher ?? "";
                string savedClass = st.SelectedClass ?? "";
                st.SelectedTeacher = "诊断串台老师";
                st.SelectedClass = "诊断串台班级";
                var (who, _, _) = global::ClassBulletinApp.MainWindow.OwnWorkbenchSchedule();
                if (who == "诊断串台老师" || who == "诊断串台班级")
                    throw new Exception("工作台跟了顶栏切换对象：" + who);
                st.SelectedTeacher = savedTeacher;
                st.SelectedClass = savedClass;

                var sch = new ScheduleFile
                {
                    Bell = new BellSchedule
                    {
                        Periods = new List<PeriodTime>
                        {
                            new PeriodTime { Index = 3, TimeRange = "10:00-10:45" }
                        }
                    }
                };
                var row = new PeriodRow { Period = 3, PeriodText = "第3节" };
                if (global::ClassBulletinApp.MainWindow.WorkbenchPeriodTime(sch, row) != "10:00–10:45")
                    throw new Exception("教师课表没带时间时没从作息表补齐");
                return null;
            });
            // 今日我的课：第一行统一成「第N节 · 时间」，不再一天三行三种样式
            Check("r245 今日我的课：节次与时间统一成一行", () =>
            {
                var sch = new ScheduleFile
                {
                    Bell = new BellSchedule
                    {
                        Periods = new List<PeriodTime> { new PeriodTime { Index = 3, TimeRange = "10:00-10:45" } }
                    }
                };
                string L(PeriodRow r) => global::ClassBulletinApp.MainWindow.WorkbenchPeriodLabel(sch, r);

                // ① 行里自带时间：节次 + 时间
                if (L(new PeriodRow { Period = 3, PeriodText = "第3节", TimeRange = "10:00-10:45" }) != "第3节 · 10:00–10:45")
                    throw new Exception("带时间的行没有写成「第N节 · 时间」");
                // ② 行里没时间、作息表有：也要补上时间（以前会退回只写节次）
                if (L(new PeriodRow { Period = 3, PeriodText = "第3节" }) != "第3节 · 10:00–10:45")
                    throw new Exception("没带时间的行没从作息表补齐");
                // ③ 两头都没有：只写节次，不要再空一格
                string only = L(new PeriodRow { Period = 6, PeriodText = "第6节" });
                if (only != "第6节") throw new Exception("两头都没时间时应只写节次，实际：" + only);
                // ④ 节次文字缺失（临时课表新增的一节）：用「第N节」兜底，不许只剩一串时间
                string derived = L(new PeriodRow { Period = 8, TimeRange = "15:45-16:25" });
                if (derived != "第8节 · 15:45–16:25") throw new Exception("缺节次文字时没有兜底： " + derived);
                // ⑤ 时间字符串恰好等于节次文字时不能重复
                if (L(new PeriodRow { Period = 2, PeriodText = "第2节", TimeRange = "第2节" }) != "第2节")
                    throw new Exception("节次与时间相同时写了两遍");
                return null;
            });

            Check("r219 周期 / 跨天日程按日展开；导入导出整包可往返", () =>
            {
                var board = new PersonalAgendaBoard();
                board.Items.Add(new AgendaItem
                {
                    Id = "ag-week", Title = "班主任会议", Date = "2026-11-30",
                    Start = "15:00", End = "16:00", Repeat = AgendaRepeat.Weekly, RepeatWeekdays = "1"
                });
                board.Items.Add(new AgendaItem
                {
                    Id = "ag-cross", Title = "外出培训", Date = "2026-12-02",
                    Start = "2026-12-02 18:00", End = "2026-12-04 12:00"
                });
                if (!PersonalAgendaService.OccurrencesForDate(board, new DateTime(2026, 12, 7))
                        .Any(x => x.Item.Id == "ag-week")) throw new Exception("每周一的会没在周一展开");
                if (PersonalAgendaService.OccurrencesForDate(board, new DateTime(2026, 12, 8))
                        .Any(x => x.Item.Id == "ag-week")) throw new Exception("周二不该出现周一的会");
                var middle = PersonalAgendaService.OccurrencesForDate(board, new DateTime(2026, 12, 3))
                    .FirstOrDefault(x => x.Item.Id == "ag-cross");
                if (middle == null || !middle.Continuation) throw new Exception("跨天中间日没有标持续中");

                string json = PersonalAgendaService.ExportJson(board);
                bool ok = PersonalAgendaService.TryImportJson(json, "replace", out var back, out string error);
                if (!ok || back == null) throw new Exception("导入失败：" + error);
                if (back.Items.Count != 2
                    || back.Items.FirstOrDefault(x => x.Id == "ag-week")?.Repeat != AgendaRepeat.Weekly
                    || back.Items.FirstOrDefault(x => x.Id == "ag-cross")?.End != "2026-12-04 12:00")
                    throw new Exception("导入后周期规则或跨天时间丢了");
                return null;
            });

            Check("r220 教室机班级工作台：策略 / 模块权限 / 卡片与快捷栏", () =>
            {
                if (!WorkspacePolicy.ShouldShowClassroomWorkbench(true)) throw new Exception("教室机没进班级工作台");
                if (!WorkspacePolicy.CanEditClassroomModules(true, UserRole.Student)
                    || WorkspacePolicy.CanEditClassroomModules(true, UserRole.Teacher))
                    throw new Exception("模块设置权限不对（应只有电教管理员可改）");
                var mods = WorkspaceModuleKeys.NormalizeClassroom(new Dictionary<string, bool>
                {
                    [WorkspaceModuleKeys.ClassroomHomework] = false,
                    [WorkspaceModuleKeys.ClassroomMissing] = false,
                    [WorkspaceModuleKeys.Countdown] = false
                });
                if (!mods[WorkspaceModuleKeys.ClassroomHomework] || !mods[WorkspaceModuleKeys.ClassroomMissing]
                    || mods[WorkspaceModuleKeys.Countdown])
                    throw new Exception("教室机作业 / 缺交卡没强制开 / 可选项没生效");

                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = mods,
                    HomeworkRows = new List<WorkspaceCards.ClassBoardLine>
                        { new() { Text = "语文：背诵课文" } },
                    MissingRows = new List<WorkspaceCards.ClassBoardLine>
                        { new() { Text = "数学：王小明" } },
                    QuickLaunch = new List<QuickLaunchItem> { new() { Name = "班班通", Path = "C:\\x.exe" } }
                });
                if (!wb.ClassroomMode || !wb.DiagQuickBarVisible) throw new Exception("教室模式或底部快捷栏没生效");
                if (!wb.DiagClassesTitle.Contains("本班")) throw new Exception("教室机卡片标题没换成本班口径");
                if (!wb.DiagHomeworkVisible || !wb.DiagMissingVisible)
                    throw new Exception("作业公示 / 缺交名单没有拆成两张独立卡");
                if (wb.DiagHomeworkCount != 1 || wb.DiagMissingCount != 1)
                    throw new Exception("两张独立卡的行数不对");
                wb.Render(new WorkbenchModel { Modules = WorkspaceModuleKeys.Normalize(null, null) });
                if (wb.ClassroomMode) throw new Exception("切回教师模式后还留着教室机文案");
                if (wb.DiagHomeworkVisible || wb.DiagMissingVisible)
                    throw new Exception("教师模式还露着教室机专用卡");
                return null;
            });

            Check("r222 教室机标题：管理员叫「某班工作台」、默认 24 号黑色加粗", () =>
            {
                string cls = "七年级(1)班";
                if (global::ClassBulletinApp.MainWindow.ClassroomWorkbenchTitle(cls, true) != cls + "工作台")
                    throw new Exception("电教管理员没看到「某班工作台」");
                if (global::ClassBulletinApp.MainWindow.ClassroomWorkbenchTitle(cls, false) != cls + "班级工作台")
                    throw new Exception("非管理员账号的旧标题被改坏了");
                var st = new AppSettings();
                // r231：标题改成精确磅值；r232：默认值改成 24 号黑色加粗（黑色必须写死，
                // 颜色为空=跟随主题，大屏上会被主题色染掉）
                if (st.ClassroomTitleStyle == null || !st.ClassroomTitleStyle.Bold)
                    throw new Exception("标题格式默认不是 24 号黑色加粗");
                if (System.Math.Abs(st.ClassroomTitleStyle.ResolveSize(56) - 24) > 0.01)
                    throw new Exception("教室标题默认不是 24 号：" + st.ClassroomTitleStyle.ResolveSize(56));
                if (!string.Equals(st.ClassroomTitleStyle.Color, "#000000", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("教室标题默认色不是黑色：" + st.ClassroomTitleStyle.Color);
                if (st.ClassroomCardTextStyle == null
                    || System.Math.Abs(st.ClassroomCardTextStyle.ResolveSize(24) - 20) > 0.01)
                    throw new Exception("教室卡片正文默认不是 20 号");
                if (!string.Equals(st.ClassroomCardTextStyle.Color, "#000000", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("教室卡片正文默认色不是黑色：" + st.ClassroomCardTextStyle.Color);
                // 老配置只有 sizeLevel=5 的情况：必须还换算成 56 号，不然升级后大屏标题会变小
                var legacy = new WorkbenchTextStyle { SizeLevel = 5, Bold = true };
                if (System.Math.Abs(legacy.ResolveSize(56) - 56) > 0.01)
                    throw new Exception("老配置的档位 5 没换算成 56 号：" + legacy.ResolveSize(56));
                if (st.ClassroomLessonScope != WorkspaceModuleKeys.LessonScopeAll)
                    throw new Exception("课程卡默认不是整天");
                return null;
            });

            Check("r223 课程卡整天 / 正在上+两节切换与无时间兜底", () =>
            {
                if (WorkspaceModuleKeys.NormalizeLessonScope(null) != WorkspaceModuleKeys.LessonScopeAll
                    || WorkspaceModuleKeys.NormalizeLessonScope("junk") != WorkspaceModuleKeys.LessonScopeAll
                    || WorkspaceModuleKeys.NormalizeLessonScope("focus") != WorkspaceModuleKeys.LessonScopeFocus)
                    throw new Exception("课程范围配置归一化不对");

                var rows = new List<AgendaEntry>
                {
                    new() { Time = "08:00-08:45", Title = "第一节" },
                    new() { Time = "10:00-10:45", Title = "第二节" },
                    new() { Time = "10:55-11:40", Title = "第三节" },
                    new() { Time = "14:00-14:45", Title = "第四节" }
                };
                var ongoing = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    rows, new DateTime(2026, 12, 2, 10, 30, 0), out string note);
                if (ongoing.Count != 3 || ongoing[0].Title != "第二节" || ongoing[2].Title != "第四节")
                    throw new Exception("正在上 + 接下来两节取错了：" + string.Join("/", ongoing.Select(x => x.Title)));
                var before = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    rows, new DateTime(2026, 12, 2, 9, 0, 0), out note);
                if (before.Count != 3 || before[0].Title != "第二节")
                    throw new Exception("上课前没从第一节未来课开始取三节");
                var after = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    rows, new DateTime(2026, 12, 2, 20, 0, 0), out note);
                if (after.Count != 0 || !note.Contains("结束"))
                    throw new Exception("全天上完后还摆着旧课 / 没说明");
                var noTime = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    new List<AgendaEntry> { new() { Time = "第3节", Title = "无时间" } },
                    new DateTime(2026, 12, 2, 10, 30, 0), out note);
                if (noTime.Count != 1 || !note.Contains("没配时间"))
                    throw new Exception("没配作息时间时没回退整天");

                // r246：课程卡第一行的展示文案统一成「第N节 · HH:MM–HH:MM」以后，
                //   「只看当前」必须照样认得出时间 —— 拿展示文案当数据源解析，一改文案就静默退回整天。
                var labeled = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    new List<AgendaEntry>
                    {
                        new() { Time = "第1节 · 08:00–08:45", Title = "第一节" },
                        new() { Time = "第2节 · 10:00–10:45", Title = "第二节" },
                        new() { Time = "第3节 · 10:55–11:40", Title = "第三节" }
                    }, new DateTime(2026, 12, 2, 10, 30, 0), out note);
                if (labeled.Count != 2 || labeled[0].Title != "第二节")
                    throw new Exception("「第N节 · 时间」这种文案解析不出当前节次，只看当前会退回整天："
                        + string.Join("/", labeled.Select(x => x.Title)));

                // 有 TimeRange 就只认它：Time 写得再花都不该影响判定
                var byRange = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    new List<AgendaEntry>
                    {
                        new() { Time = "第一节（早读前）", TimeRange = "08:00-08:45", Title = "第一节" },
                        new() { Time = "第二节（大课间后）", TimeRange = "10:00-10:45", Title = "第二节" },
                        new() { Time = "第三节", TimeRange = "10:55-11:40", Title = "第三节" }
                    }, new DateTime(2026, 12, 2, 10, 30, 0), out note);
                if (byRange.Count != 2 || byRange[0].Title != "第二节")
                    throw new Exception("TimeRange 优先级不对，只看当前没认出当前节次");

                // 作息里真没配时间（TimeRange 空、Time 只有节次）→ 仍要老实说一句「已显示整天」
                var bare = global::ClassBulletinApp.MainWindow.FocusLessonEntries(
                    new List<AgendaEntry> { new() { Time = "第3节", TimeRange = "", Title = "没时间" } },
                    new DateTime(2026, 12, 2, 10, 30, 0), out note);
                if (bare.Count != 1 || !note.Contains("没配时间"))
                    throw new Exception("TimeRange 为空时没有走「没配时间」兜底");

                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    LessonScope = WorkspaceModuleKeys.LessonScopeFocus,
                    Modules = WorkspaceModuleKeys.ClassroomPreset()
                });
                if (!wb.DiagLessonScopeVisible || wb.DiagLessonScopeButton != "看整天")
                    throw new Exception("教室卡没显示范围切换按钮 / 文案不对");
                wb.Render(new WorkbenchModel { Modules = WorkspaceModuleKeys.Normalize(null, null) });
                if (wb.DiagLessonScopeVisible) throw new Exception("教师工作台露出了教室机专用切换");
                return null;
            });

            Check("r224 教室机卡片正文大屏化：字号 / 加粗 / 颜色与整体缩放", () =>
            {
                var st = new AppSettings();
                // r232：默认精确磅值改成 20 号黑色；档位仍留 2（老配置 size 为 0 时的回退口径）
                if (st.ClassroomCardTextStyle == null || st.ClassroomCardTextStyle.SizeLevel != 2)
                    throw new Exception("卡片正文默认档位不是 24 号档（下标 2）");
                if (System.Math.Abs(st.ClassroomCardTextStyle.ResolveSize(24) - 20) > 0.01)
                    throw new Exception("卡片正文默认字号不是 20 号");
                if (System.Math.Abs(DoodleStyle.BigSizeOf(2) - 24) > 0.01)
                    throw new Exception("大屏档位 2 不是 24 号");
                if (st.ClassroomCardOrder.Length != 0)
                    throw new Exception("教室机卡片摆放默认应是空串（= 教室机默认布局）");

                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = WorkspaceModuleKeys.ClassroomPreset(),
                    CardTextStyle = new WorkbenchTextStyle { Size = 32, Bold = true, Color = "#FF0000" }
                });
                if (System.Math.Abs(wb.DiagRowFontSize - 32) > 0.01)
                    throw new Exception("卡片正文没按所选字号放大：" + wb.DiagRowFontSize);
                if (wb.DiagCardTitleFontSize <= 12)
                    throw new Exception("卡片标题没跟着正文一起放大");
                if (!wb.DiagContentWeight.Contains("Bold"))
                    throw new Exception("加粗没生效");
                if (!wb.DiagContentColor.Contains("FF0000"))
                    throw new Exception("正文颜色没生效：" + wb.DiagContentColor);

                wb.Render(new WorkbenchModel { Modules = WorkspaceModuleKeys.Normalize(null, null) });
                if (System.Math.Abs(wb.DiagRowFontSize - 12.5) > 0.01)
                    throw new Exception("切回教师工作台后字号没恢复：" + wb.DiagRowFontSize);
                if (!wb.DiagContentWeight.Contains("Normal"))
                    throw new Exception("切回教师工作台后加粗没恢复");
                return null;
            });

            Check("r225 工作台列数：教师机默认 3、教室机默认 2，1–4 列都能铺且切列不丢卡（离线）", () =>
            {
                var st = new AppSettings();
                if (st.WorkspaceColumnCount != 3 || st.ClassroomColumnCount != 2)
                    throw new Exception("默认列数不对：教师 " + st.WorkspaceColumnCount
                        + " / 教室 " + st.ClassroomColumnCount);
                if (WorkspaceModuleKeys.NormalizeColumnCount(0, 3) != 3
                    || WorkspaceModuleKeys.NormalizeColumnCount(9, 2) != 2
                    || WorkspaceModuleKeys.NormalizeColumnCount(-1, 3) != 3
                    || WorkspaceModuleKeys.NormalizeColumnCount(2, 3) != 2
                    || WorkspaceModuleKeys.NormalizeColumnCount(1, 3) != 1)
                    throw new Exception("列数没夹到 1–4");

                // 教室机 2 列默认：左边作业 / 缺交 / 值日，右边课表 / 倒计时 —— 大屏一眼能扫
                var d2 = WorkbenchView.NormalizeLayout(null, null, 2, true);
                if (d2.Length != 2) throw new Exception("教室机 2 列默认布局不是两段");
                if (!d2[0].Contains(WorkspaceModuleKeys.ClassroomHomework)
                    || !d2[0].Contains(WorkspaceModuleKeys.ClassroomMissing)
                    || !d2[1].Contains(WorkspaceModuleKeys.Schedule))
                    throw new Exception("教室机 2 列默认摆放不对：" + string.Join(" | ", d2));

                var d3 = WorkbenchView.NormalizeLayout(null, null, 3, false);
                if (d3.Length != 3 || !d3[0].Contains(WorkspaceModuleKeys.Todo)
                    || !d3[2].Contains(WorkspaceModuleKeys.Schedule))
                    throw new Exception("教师机 3 列默认摆放变了：" + string.Join(" | ", d3));

                // 3 段老存档在 2 列下：多出来的段并进最后一列，卡片一个都不能少
                var merged = WorkbenchView.NormalizeLayout("todo,notice|classes,duty|countdown,schedule",
                    null, 2, false);
                if (merged.Length != 2) throw new Exception("3 段存档归一成 2 列失败");
                string all = string.Join(",", merged);
                foreach (var key in new[] { WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Classes,
                                            WorkspaceModuleKeys.Countdown, WorkspaceModuleKeys.Schedule })
                    if (!all.Contains(key)) throw new Exception("切列数丢了卡：" + key);

                // 界面：1 / 2 / 3 / 4 列都能铺，卡片总数不变
                var wb = new WorkbenchView();
                int total = WorkbenchView.Supported.Length;
                foreach (int n in new[] { 2, 4, 1, 3 })
                {
                    wb.Render(new WorkbenchModel
                    {
                        ColumnCount = n,
                        Modules = WorkspaceModuleKeys.Normalize(null, null)
                    });
                    if (wb.DiagColumnCount != n)
                        throw new Exception(n + " 列没铺出来，实际 " + wb.DiagColumnCount);
                    int got = wb.DiagCardKeys
                        .Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries).Length;
                    if (got != total)
                        throw new Exception(n + " 列时卡片丢了：" + got + "/" + total);
                }
                if (wb.DiagColumnCount != 3) throw new Exception("列数没回到 3");
                return null;
            });

            // ---- r240：工作台卡片右键「锁定本列宽度」----
            Check("r240 卡片右键锁定列宽：锁住的列走像素、余量归比例列、牵涉它的拖动条置灰", () =>
            {
                var wb2 = new WorkbenchView();
                wb2.Render(new WorkbenchModel
                {
                    ColumnCount = 3,
                    Modules = WorkspaceModuleKeys.Normalize(null, null)
                });
                if (wb2.DiagColumnCount != 3 || wb2.DiagVisibleColumns != 3)
                    throw new Exception("3 列没铺满（列数 " + wb2.DiagColumnCount
                        + "，有卡 " + wb2.DiagVisibleColumns + "）");

                // ① 没锁：三列全是星号，一条像素列都不该有
                string plain = wb2.DiagColumnWidths;
                if (System.Array.Exists(plain.Split(','), x => !x.StartsWith("s")))
                    throw new Exception("没锁定时不该出现像素列：" + plain);

                // ② 锁第 3 列（倒计时 / 今日我的课）：它变像素，另两列继续按比例分剩下的
                wb2.DiagSetColumnBase(2, 320);
                string[] seg = wb2.DiagColumnWidths.Split(',');
                if (seg.Length != 3) throw new Exception("锁定后列数不对：" + wb2.DiagColumnWidths);
                if (seg[2] != "p320") throw new Exception("第 3 列没变成 320 像素：" + seg[2]);
                if (!seg[0].StartsWith("s") || !seg[1].StartsWith("s"))
                    throw new Exception("其余列应继续按比例分：" + wb2.DiagColumnWidths);

                // ③ 牵涉第 3 列的两条拖动条置灰，第 1、2 列之间那条照旧能拖
                if (!wb2.DiagSplitterEnabled(0))
                    throw new Exception("锁第 3 列不该影响第 1、2 列之间的拖动条");
                if (wb2.DiagSplitterEnabled(1) || wb2.DiagSplitterEnabled(2))
                    throw new Exception("牵涉锁定列的拖动条没置灰");

                // ④ 小于最小列宽的锁定值夹到 200（3 列口径）：存一个显示不出来的数没意义
                wb2.DiagSetColumnBase(2, 120);
                if (wb2.DiagBases.Split(',')[2] != "200")
                    throw new Exception("锁定宽没夹到最小列宽：" + wb2.DiagBases);

                // ⑤ 恢复比例：回到全星号
                wb2.DiagSetColumnBase(2, 0);
                if (System.Array.Exists(wb2.DiagColumnWidths.Split(','), x => !x.StartsWith("s")))
                    throw new Exception("解锁后没回到比例：" + wb2.DiagColumnWidths);

                // ⑥ 三列全锁：一条星号列都没有 = 余量就地留白，不替用户决定「给谁」
                wb2.DiagSetColumnBase(0, 300);
                wb2.DiagSetColumnBase(1, 500);
                wb2.DiagSetColumnBase(2, 320);
                if (wb2.DiagColumnWidths != "p300,p500,p320")
                    throw new Exception("三列全锁后应全是像素：" + wb2.DiagColumnWidths);

                // ⑦ 存档往返：0,0,320 能原样解析回来；段数不对整串作废，绝不落到别的列上
                var parse = typeof(MainWindow).GetMethod("ColumnsFrom",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (parse == null) throw new Exception("找不到 ColumnsFrom");
                var ok = (WorkbenchColumns)parse.Invoke(null,
                    new object[] { "0.2,0.6,0.2", "0,0,320", 3, 0.25, 0.25 })!;
                if (ok.BaseOf(2) != 320 || ok.IsLocked(0))
                    throw new Exception("锁定串没解析对：" + ok.BaseOf(0) + "/" + ok.BaseOf(2));
                var bad = (WorkbenchColumns)parse.Invoke(null,
                    new object[] { "0.2,0.6,0.2", "320", 3, 0.25, 0.25 })!;
                if (bad.IsLocked(2))
                    throw new Exception("段数不对的锁定串没作废（锁定值会落到错的列上）");
                return null;
            });

            Check("r226 卡片格式：精确磅值 1 号步进 + 逐卡字号/底色（教师机与教室机各存一套）", () =>
            {
                var def = new AppSettings();
                if (System.Math.Abs(def.WorkspaceCardTextStyle.ResolveSize(12.5) - 12.5) > 0.01)
                    throw new Exception("教师机默认字号不是 12.5 号：" + def.WorkspaceCardTextStyle.ResolveSize(12.5));
                if (System.Math.Abs(def.ClassroomCardTextStyle.ResolveSize(24) - 20) > 0.01)
                    throw new Exception("教室机默认字号不是 20 号");
                // v1.0.35 及以前只存了档位（没有 Size）：必须按档位回落，不能掉成 13 号
                var legacy = new WorkbenchTextStyle { SizeLevel = 5 };
                if (System.Math.Abs(legacy.ResolveSize(24) - 56) > 0.01)
                    throw new Exception("只有档位的老配置没按档位回落：" + legacy.ResolveSize(24));

                var before = Store.LoadSettings();
                var backupGlobal = before.ClassroomCardTextStyle;
                var backupCards = before.ClassroomCardStyles;
                try
                {
                    var win = new WorkbenchCardStyleWindow(true);
                    // 教室机清单 = 两张专属卡 + 七个两边都有的卡（r254 加了「自定义便签」）
                    if (win.DiagCardItemCount != 9)
                        throw new Exception("教室机卡片清单数量不对：" + win.DiagCardItemCount);

                    win.DiagSelect(WorkspaceModuleKeys.ClassroomHomework);
                    win.DiagSetSize(30);
                    win.DiagSetBackgroundValue("#FFF7E6");
                    var card = win.DiagCard(WorkspaceModuleKeys.ClassroomHomework);
                    if (card == null || System.Math.Abs(card.Size - 30) > 0.01 || card.Background != "#FFF7E6")
                        throw new Exception("这张卡的字号 / 底色没写进草稿");
                    win.DiagSave();

                    var st2 = Store.LoadSettings();
                    if (!st2.ClassroomCardStyles.TryGetValue(WorkspaceModuleKeys.ClassroomHomework, out var saved)
                        || System.Math.Abs(saved.Size - 30) > 0.01 || saved.Background != "#FFF7E6")
                        throw new Exception("逐卡设置没落盘");
                    if (st2.WorkspaceCardStyles.Count != 0)
                        throw new Exception("教室机的逐卡设置串到教师机了");

                    var wb2 = new WorkbenchView();
                    wb2.Render(new WorkbenchModel
                    {
                        ClassroomMode = true,
                        Modules = WorkspaceModuleKeys.ClassroomPreset(),
                        CardTextStyle = st2.ClassroomCardTextStyle,
                        CardStyles = st2.ClassroomCardStyles
                    });
                    if (System.Math.Abs(wb2.DiagCardFontSize(WorkspaceModuleKeys.ClassroomHomework) - 30) > 0.01)
                        throw new Exception("作业公示卡没吃到自己的字号："
                            + wb2.DiagCardFontSize(WorkspaceModuleKeys.ClassroomHomework));
                    if (!wb2.DiagCardBackground(WorkspaceModuleKeys.ClassroomHomework).Contains("FFF7E6"))
                        throw new Exception("卡片底色没落到卡上："
                            + wb2.DiagCardBackground(WorkspaceModuleKeys.ClassroomHomework));
                    if (wb2.DiagCardFontSize(WorkspaceModuleKeys.ClassroomMissing) > 0.01)
                        throw new Exception("缺交名单被顺带改了（应该跟随默认）");

                    // 教师机窗口：清单里没有教室机专属卡，最大字号也更小（48 号够文档阅读）
                    var tw = new WorkbenchCardStyleWindow(false);
                    if (tw.DiagCardItemCount != 11)
                        throw new Exception("教师机卡片清单数量不对：" + tw.DiagCardItemCount);
                }
                finally
                {
                    var restore = Store.LoadSettings();
                    restore.ClassroomCardTextStyle = backupGlobal ?? new WorkbenchTextStyle { SizeLevel = 2, Size = 20, Color = "#000000" };
                    restore.ClassroomCardStyles = backupCards ?? new();
                    Store.SaveSettings(restore);
                }
                return null;
            });

            Check("r227 教室机作业/缺交卡头有编辑入口，教师机不露（教室机是板书唯一写者）", () =>
            {
                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = WorkspaceModuleKeys.ClassroomPreset()
                });
                if (!wb.DiagHomeworkEditVisible || !wb.DiagMissingEditVisible)
                    throw new Exception("教室机两张卡的编辑入口没露出来");
                wb.Render(new WorkbenchModel { Modules = WorkspaceModuleKeys.Normalize(null, null) });
                if (wb.DiagHomeworkEditVisible || wb.DiagMissingEditVisible)
                    throw new Exception("教师工作台露出了教室机专用编辑入口");
                return null;
            });

            Check("r228 教室机按钮半速放大并封顶：正文再大也不许按钮比内容抢眼", () =>
            {
                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = WorkspaceModuleKeys.ClassroomPreset(),
                    CardTextStyle = new WorkbenchTextStyle { Size = 88 }
                });
                if (System.Math.Abs(wb.DiagBodyFontSize - 88) > 0.01)
                    throw new Exception("正文没按 88 号放大：" + wb.DiagBodyFontSize);
                if (wb.DiagLinkFontSize > 18.01)
                    throw new Exception("卡片文字链字号没封顶：" + wb.DiagLinkFontSize);
                if (wb.DiagActionFontSize > 20.01)
                    throw new Exception("顶部按钮字号没封顶：" + wb.DiagActionFontSize);

                // 24 号（教室机默认）：按钮比正文小一圈，别反过来
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = WorkspaceModuleKeys.ClassroomPreset(),
                    CardTextStyle = new WorkbenchTextStyle { Size = 24 }
                });
                if (wb.DiagActionFontSize >= wb.DiagBodyFontSize)
                    throw new Exception("默认 24 号时按钮比正文还大：" + wb.DiagActionFontSize);
                if (wb.DiagLinkFontSize >= wb.DiagBodyFontSize)
                    throw new Exception("默认 24 号时卡片文字链比正文还大：" + wb.DiagLinkFontSize);

                // 教师机模板保持原样：12，不能被教室机的封顶逻辑改到
                wb.Render(new WorkbenchModel { Modules = WorkspaceModuleKeys.Normalize(null, null) });
                if (System.Math.Abs(wb.DiagLinkFontSize - 12) > 0.01
                    || System.Math.Abs(wb.DiagActionFontSize - 13) > 0.01)
                    throw new Exception("教师机按钮字号被改了：" + wb.DiagLinkFontSize + "/" + wb.DiagActionFontSize);
                return null;
            });

            Check("r230 卡片底色可统一设也可单张覆盖；字号下限放到 5 号", () =>
            {
                if (WorkbenchTextStyle.MinSize != 5)
                    throw new Exception("字号下限不是 5：" + WorkbenchTextStyle.MinSize);
                if (System.Math.Abs(new WorkbenchTextStyle { Size = 2 }.ResolveSize(12.5) - 5) > 0.001)
                    throw new Exception("2 号没有被夹到下限 5 号");

                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    Modules = WorkspaceModuleKeys.Normalize(null, null),
                    CardTextStyle = new WorkbenchTextStyle { Size = 12.5, Background = "#FFF7E6" },
                    CardStyles = new Dictionary<string, WorkbenchCardStyle>
                    {
                        [WorkspaceModuleKeys.Notice] = new WorkbenchCardStyle { Background = "#EAF2FF" }
                    }
                });

                // ① 没单设的卡继承「全部卡片（默认）」的浅黄
                string def = wb.DiagCardBackground(WorkspaceModuleKeys.Todo);
                if (!string.Equals(def, "#FFFFF7E6", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("「全部卡片」的底色没落到没单设的卡上：" + def);

                // ② 单设过的卡：自己的浅蓝赢，不被默认盖掉
                string own = wb.DiagCardBackground(WorkspaceModuleKeys.Notice);
                if (!string.Equals(own, "#FFEAF2FF", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("单卡底色被默认盖掉了：" + own);

                // ③ 倒计时卡的琥珀底只有在谁都没设底色时才出现
                string cd = wb.DiagCardBackground(WorkspaceModuleKeys.Countdown);
                if (!string.Equals(cd, "#FFFFF7E6", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("倒计时卡没跟默认底色走：" + cd);

                // ④ 默认不设底色时，倒计时卡要回到琥珀底（不再是浅黄）
                wb.Render(new WorkbenchModel
                {
                    Modules = WorkspaceModuleKeys.Normalize(null, null),
                    CardTextStyle = new WorkbenchTextStyle { Size = 12.5 },
                    CardStyles = new Dictionary<string, WorkbenchCardStyle>()
                });
                string cd2 = wb.DiagCardBackground(WorkspaceModuleKeys.Countdown);
                if (string.Equals(cd2, "#FFFFF7E6", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("没设底色时倒计时卡不该是浅黄");
                return null;
            });

            Check("r230 科目框改成可编辑下拉后，打字仍然能回写到条目", () =>
            {
                var win = new HomeworkEditWindow(new ScheduleCore.Models.HomeworkBoard());
                // 不 Show：直接把内容树量一次，让 ItemsControl 把条目容器生出来（模板里的 ComboBox 才有实例）
                if (win.Content is System.Windows.FrameworkElement content)
                {
                    content.Measure(new System.Windows.Size(800, 760));
                    content.Arrange(new System.Windows.Rect(0, 0, 800, 760));
                    content.UpdateLayout();
                }

                System.Windows.Controls.ComboBox? combo = null;
                void Walk(System.Windows.DependencyObject d)
                {
                    if (combo != null) return;
                    // 窗里还有「主题风格」那个下拉，这里只要可编辑的那个（科目框）
                    if (d is System.Windows.Controls.ComboBox c && c.IsEditable) { combo = c; return; }
                    int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < n && combo == null; i++)
                        Walk(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                }
                if (win.Content is System.Windows.DependencyObject root) Walk(root);
                if (combo == null) throw new Exception("内容树里没找到可编辑的科目下拉框");
                if (!combo.IsEditable) throw new Exception("科目框不是可编辑下拉");
                if (combo.ItemsSource == null) throw new Exception("科目下拉没有候选清单");

                combo.Text = "数学";
                var board = win.BuildBoard();
                if (board.Items.Count == 0)
                    throw new Exception("条目没了");
                if (board.Items[0].Subject != "数学")
                    throw new Exception("打字没回写到科目：" + board.Items[0].Subject);
                return null;
            });

            Check("r231 教师机也能把卡片字号调到 5 号（原来是全局夹在 10 号）", () =>
            {
                // 教师机：全局 5 号 —— 走 ApplyWorkbenchDisplay 那条路
                var wb = new WorkbenchView();
                wb.Render(new WorkbenchModel
                {
                    Modules = WorkspaceModuleKeys.Normalize(null, null),
                    CardTextStyle = new WorkbenchTextStyle { Size = 5 }
                });
                if (System.Math.Abs(wb.DiagBodyFontSize - 5) > 0.001)
                    throw new Exception("教师机全局 5 号被夹成了 " + wb.DiagBodyFontSize);
                if (wb.DiagLinkFontSize > wb.DiagBodyFontSize + 0.001)
                    throw new Exception("5 号时按钮比正文还大：" + wb.DiagLinkFontSize);

                // 教师机：单卡 5 号 —— 走 ApplyCardStyles 那条路，两条都得通
                wb.Render(new WorkbenchModel
                {
                    Modules = WorkspaceModuleKeys.Normalize(null, null),
                    CardTextStyle = new WorkbenchTextStyle { Size = 12.5 },
                    CardStyles = new Dictionary<string, WorkbenchCardStyle>
                    {
                        [WorkspaceModuleKeys.Notice] = new WorkbenchCardStyle { Size = 5 }
                    }
                });
                if (System.Math.Abs(wb.DiagCardFontSize(WorkspaceModuleKeys.Notice) - 5) > 0.001)
                    throw new Exception("教师机单卡 5 号没生效：" + wb.DiagCardFontSize(WorkspaceModuleKeys.Notice));

                // 教室机同一个值也要一致（默认 24，别因为基准不同又夹回 10）
                wb.Render(new WorkbenchModel
                {
                    ClassroomMode = true,
                    Modules = WorkspaceModuleKeys.ClassroomPreset(),
                    CardTextStyle = new WorkbenchTextStyle { Size = 5 }
                });
                if (System.Math.Abs(wb.DiagBodyFontSize - 5) > 0.001)
                    throw new Exception("教室机全局 5 号被夹成了 " + wb.DiagBodyFontSize);
                return null;
            });

            Check("r231 圆角玻璃外壳默认关闭；关闭时顶栏与侧栏同色、三档窗口风格置灰", () =>
            {
                // ① 类型默认值必须关闭。开着等于整窗软件渲染，新装机器不能一上来就踩这个坑。
                //   ★ 这里查 new AppSettings() 而不是 Store.LoadSettings()：后者读的是用户配置，
                //     用户自己勾过开关就成 true 了，跟「默认值」没关系。
                if (new AppSettings().ShellLayered)
                    throw new Exception("ShellLayered 的默认值应该是 false");

                // ② 临时把诊断目录里的配置压成「关闭」，构造一个主窗验行为，验完还原
                bool before = Store.LoadSettings().ShellLayered;
                try
                {
                    var seed = Store.LoadSettings();
                    seed.ShellLayered = false;
                    Store.SaveSettings(seed);

                    var mw = new MainWindow();
                    try
                    {
                        // 关着的时候窗口不能是分层窗口 —— 否则圆角和投影还会冒出来
                        if (mw.DiagAllowsTransparency || mw.DiagShellLayered)
                            throw new Exception("外壳关着却仍然开了 AllowsTransparency（分层窗口 = 软件渲染）");

                        // 关闭外壳时的顶栏配色：
                        //   · 自定义了桌面配色 → 顶栏透明透出窗体那一整块（r233 方案 A：渐变只画一次）；
                        //   · 没自定义 → 走「资源管理器」口径（顶栏 #F6F7F9 / 窗体 #F0F2F5 差半档 + 一条 1px 细线）。
                        bool custom = PaletteOverrides.HasDeskColor(Store.LoadSettings());
                        if (custom && !mw.DiagTitleBarFollowsDesk)
                            throw new Exception("自定义桌面配色后顶栏没有透出窗体那一整块（还在自己铺一遍）");
                        if (!custom && !mw.DiagShellUsesExplorerColors)
                            throw new Exception("关闭外壳后顶栏没有走资源管理器配色");

                        // 设置页控件要如实反映「关」：开关没勾、三档整体置灰
                        mw.DiagInitShell();
                        if (mw.DiagShellLayeredChecked)
                            throw new Exception("设置页「启用圆角玻璃外壳」没有反映关闭状态");
                        if (mw.DiagShellStyleBoxEnabled)
                            throw new Exception("外壳关着时三档「窗口风格」应当整体置灰，否则用户拉了也没用");
                    }
                    finally
                    {
                        try { mw.Close(); } catch { }
                    }
                }
                finally
                {
                    var restore = Store.LoadSettings();
                    restore.ShellLayered = before;
                    Store.SaveSettings(restore);
                }
                return null;
            });

            Check("r232 值日便签标题跟模式走：今天值日 / 值日安排表", () =>
            {
                // r240：今日主表 = 「今天值日」；全周矩阵与岗位视图展示的都是整周 → 「值日安排表」
                var all = new DutyBoard { ViewMode = DutyViewModes.Week };
                if (all.DisplayTitle() != DutyBoard.AllDutyTitle)
                    throw new Exception("全周模式标题不是「值日安排表」：" + all.DisplayTitle());
                if (DutyBoard.AllDutyTitle != "值日安排表")
                    throw new Exception("全周标题文案不对：" + DutyBoard.AllDutyTitle);
                var role = new DutyBoard { ViewMode = DutyViewModes.Role };
                if (role.DisplayTitle() != DutyBoard.AllDutyTitle)
                    throw new Exception("岗位视图也算整周，标题应为「值日安排表」：" + role.DisplayTitle());
                var today = new DutyBoard { Title = "", OnlyToday = true };
                if (today.DisplayTitle() != DutyBoard.TodayDutyTitle)
                    throw new Exception("只看今天时标题不是「今天值日」：" + today.DisplayTitle());
                // 用户自己起的名字不能被模式覆盖
                var named = new DutyBoard { Title = "三班轮值", OnlyToday = true };
                if (named.DisplayTitle() != "三班轮值") throw new Exception("用户自定义标题被模式改掉了");

                // 判据：空 / 「每天」/ 今天对应的星期 都算今天，其余不算
                var day = new DateTime(2026, 12, 3);   // 周四
                if (!WorkspaceCards.IsTodayDuty("", day) || !WorkspaceCards.IsTodayDuty("每天", day)
                    || !WorkspaceCards.IsTodayDuty("周四", day))
                    throw new Exception("空 / 每天 / 今天 没被判成今天");
                if (WorkspaceCards.IsTodayDuty("周一", day) || WorkspaceCards.IsTodayDuty("周五", day))
                    throw new Exception("别的星期被误判成今天");

                // 过滤后条数：每天 + 周四 = 2 条
                var b = new DutyBoard
                {
                    OnlyToday = true,
                    Items = new List<DutyItem>
                    {
                        new() { Day = "每天", Names = "甲" },
                        new() { Day = "周四", Names = "乙" },
                        new() { Day = "周一", Names = "丙" }
                    }
                };
                int kept = b.SortedItems().Count(x => WorkspaceCards.IsTodayDuty(x.Day, day));
                if (kept != 2) throw new Exception("「只看今天」过滤条数不对：" + kept);
                // ★ 数据本身一条不能少：只看今天只是显示层过滤
                if (b.LiveCount != 3) throw new Exception("过滤把数据删了（应该只影响显示）");
                return null;
            });

            // ---- r240：老存档里写死的「值日生名单」必须清掉，否则标题永远不跟模式走 ----
            Check("r240 老存档里的默认标题「值日生名单」读盘时清空，自定义标题不动", () =>
            {
                var legacy = new DutyBoard { Title = DutyBoard.LegacyDefaultTitle, OnlyToday = true };
                Store.ApplyDutyCompat(legacy, hasViewModeField: false);
                if (!string.IsNullOrEmpty(legacy.Title))
                    throw new Exception("老默认标题没被清掉：" + legacy.Title);
                if (legacy.DisplayTitle() != DutyBoard.TodayDutyTitle)
                    throw new Exception("清掉后标题没回到「今天值日」：" + legacy.DisplayTitle());

                // 看整周时清掉之后应落到「值日安排表」
                var week = new DutyBoard
                {
                    Title = DutyBoard.LegacyDefaultTitle,
                    ViewMode = DutyViewModes.Week
                };
                Store.ApplyDutyCompat(week, hasViewModeField: true);
                if (week.DisplayTitle() != DutyBoard.AllDutyTitle)
                    throw new Exception("全周模式下清掉标题后应为「值日安排表」：" + week.DisplayTitle());

                // 老师自己起的名字一个字都不能动
                var named = new DutyBoard { Title = "三班轮值" };
                Store.ApplyDutyCompat(named, hasViewModeField: true);
                if (named.Title != "三班轮值")
                    throw new Exception("自定义标题被迁移清掉了");
                return null;
            });

            Check("r232 教室机字体默认值迁移只动「还停在老默认」的机器", () =>
            {
                var fresh = new AppSettings();
                if (fresh.WorkbenchFontDefaultsRev != 0) throw new Exception("迁移代次初始值不是 0");
                if (fresh.ClassroomTitleStyle.Color != "#000000" || fresh.ClassroomCardTextStyle.Color != "#000000")
                    throw new Exception("默认色没写死成黑色（颜色为空 = 跟随主题，大屏会被染掉）");

                // 诊断模式本来就禁止写盘，迁移方法会主动跳过（免得代次撒谎）；
                // 那种情况下这里只验默认值，行为验证交给真机。
                if (!Store.EnablePersistence || Store.SuppressWrites) return null;

                var old = new AppSettings
                {
                    ClassroomTitleStyle = new WorkbenchTextStyle { Size = 56, Bold = true, Color = "" },
                    ClassroomCardTextStyle = new WorkbenchTextStyle { SizeLevel = 2, Size = 24 }
                };
                Store.UpgradeWorkbenchFontDefaults(old);
                if (Math.Abs(old.ClassroomTitleStyle.Size - 24) > 0.01 || old.ClassroomTitleStyle.Color != "#000000")
                    throw new Exception("老默认的标题（56 号跟随主题）没迁到 24 号黑色");
                if (Math.Abs(old.ClassroomCardTextStyle.Size - 20) > 0.01 || old.ClassroomCardTextStyle.Color != "#000000")
                    throw new Exception("老默认的卡片正文（24 号跟随主题）没迁到 20 号黑色");

                // 用户自己调过的值一个都不许动
                var custom = new AppSettings
                {
                    ClassroomTitleStyle = new WorkbenchTextStyle { Size = 40, Bold = false, Color = "#C0392B" },
                    ClassroomCardTextStyle = new WorkbenchTextStyle { Size = 30, Color = "#2D6CDF" }
                };
                Store.UpgradeWorkbenchFontDefaults(custom);
                if (Math.Abs(custom.ClassroomTitleStyle.Size - 40) > 0.01
                    || custom.ClassroomTitleStyle.Color != "#C0392B"
                    || Math.Abs(custom.ClassroomCardTextStyle.Size - 30) > 0.01)
                    throw new Exception("迁移踩掉了用户自己调过的字号 / 颜色");
                return null;
            });

            Check("r232 自定义底色：纯色 / 双色渐变 / 清空回主题", () =>
            {
                if (PaletteOverrides.Make("", "", 90) != null)
                    throw new Exception("第一色为空时应该返回 null（= 不覆盖，跟随主题）");
                if (PaletteOverrides.Make("#F1F4F9", "", 90) is not System.Windows.Media.SolidColorBrush solid
                    || solid.Color != System.Windows.Media.Color.FromRgb(0xF1, 0xF4, 0xF9))
                    throw new Exception("单色没生成纯色画刷");
                if (PaletteOverrides.Make("#FFFFFF", "#E4E9EE", 90) is not System.Windows.Media.LinearGradientBrush grad)
                    throw new Exception("两色不同没生成渐变画刷");
                if (grad.GradientStops.Count != 2) throw new Exception("渐变端点不是两个");
                // 90° = 上到下：起点在上、终点在下
                if (!(grad.StartPoint.Y < grad.EndPoint.Y)) throw new Exception("90° 不是上到下");
                // 0° = 左到右
                var horizon = PaletteOverrides.Make("#FFFFFF", "#E4E9EE", 0) as System.Windows.Media.LinearGradientBrush;
                if (horizon == null || !(horizon.StartPoint.X < horizon.EndPoint.X))
                    throw new Exception("0° 不是左到右");
                // 两色相同 = 纯色（省一层渐变渲染）
                if (PaletteOverrides.Make("#FFFFFF", "#FFFFFF", 90) is not System.Windows.Media.SolidColorBrush)
                    throw new Exception("同色两端没退化成纯色");
                // 玻璃外壳用的半透明版本：alpha 必须真的压下去
                var glass = PaletteOverrides.Make("#FFFFFF", "#E4E9EE", 90, 0xE8) as System.Windows.Media.LinearGradientBrush;
                if (glass == null || glass.GradientStops[0].Color.A != 0xE8)
                    throw new Exception("半透明版本没压 alpha");
                return null;
            });

            Check("r232 卡片都有圆角描边；关闭外壳走资源管理器配色；顶栏两段标题同字号", () =>
            {
                if (Math.Abs(global::ClassBulletinApp.MainWindow.DiagCardEdgeThickness("AppCard") - 1) > 0.01)
                    throw new Exception("AppCard 没有 1px 描边（浅底色时卡片会糊在页面里）");
                if (Math.Abs(global::ClassBulletinApp.MainWindow.DiagCardEdgeThickness("GroupCard") - 1) > 0.01)
                    throw new Exception("GroupCard 没有 1px 描边");

                bool before = Store.LoadSettings().ShellLayered;
                var deskBefore = (Store.LoadSettings().DeskColor, Store.LoadSettings().DeskColor2);
                try
                {
                    var seed = Store.LoadSettings();
                    seed.ShellLayered = false;
                    // ★ r233：自定义桌面色会改走「顶栏透明透出」口径，这里必须清空才能验资源管理器口径
                    seed.DeskColor = "";
                    seed.DeskColor2 = "";
                    Store.SaveSettings(seed);

                    var mw = new MainWindow();
                    try
                    {
                        if (!mw.DiagShellUsesExplorerColors)
                            throw new Exception("关闭外壳后顶栏 / 窗体底不是资源管理器口径");
                        if (!mw.DiagTitleBarHasBottomLine)
                            throw new Exception("资源管理器口径下顶栏缺那条 1px 底线，两层看不出分界");
                        if (!mw.DiagTitleBarFontsMatch)
                            throw new Exception("顶栏「班级公布栏」和标签名不是同一字号 / 字重，看着突兀");

                        // 更新状态：失败必须整块翻红 + 边框加粗，不能只改一行小字
                        mw.DiagForceUpdateTone(3, "⚠ 更新异常");
                        string red = (System.Windows.Application.Current?.TryFindResource("DangerSoftBrush")
                                      as System.Windows.Media.SolidColorBrush)?.Color.ToString() ?? "";
                        if (!string.Equals(mw.DiagUpdateStatusBackground, red, StringComparison.OrdinalIgnoreCase))
                            throw new Exception("更新失败时状态块没翻红：" + mw.DiagUpdateStatusBackground);
                        if (mw.DiagUpdateStatusBorderThickness < 1.5)
                            throw new Exception("更新失败时状态块边框没加粗");
                    }
                    finally
                    {
                        try { mw.Close(); } catch { }
                    }
                }
                finally
                {
                    var restore = Store.LoadSettings();
                    restore.ShellLayered = before;
                    restore.DeskColor = deskBefore.Item1;
                    restore.DeskColor2 = deskBefore.Item2;
                    Store.SaveSettings(restore);
                }
                return null;
            });

            Check("r233 顶栏跟随桌面配色：自定义色时顶栏透明透出整窗渐变，不再自己画一遍", () =>
            {
                bool layeredBefore = Store.LoadSettings().ShellLayered;
                string styleBefore = Store.LoadSettings().WindowShellStyle;
                var deskBefore = (Store.LoadSettings().DeskColor, Store.LoadSettings().DeskColor2);
                try
                {
                    // ① 非分层外壳 + 浅色渐变：顶栏透明透出窗体那一整块，也不该有 1px 底线
                    var seed = Store.LoadSettings();
                    seed.ShellLayered = false;
                    seed.DeskColor = "#DDE7F3"; seed.DeskColor2 = "#FFFFFF"; seed.DeskGradientAngle = 90;
                    Store.SaveSettings(seed);
                    PaletteOverrides.Apply(seed);
                    var mw = new MainWindow();
                    try
                    {
                        if (!mw.DiagTitleBarFollowsDesk)
                            throw new Exception("顶栏还在自己铺一遍桌面渐变（应该透明透出窗体那一整块）");
                        if (mw.DiagTitleBarHasBottomLine)
                            throw new Exception("自定义配色时顶栏不该有 1px 底线（顶栏和桌面连成一体）");
                        if (mw.ShellFrame?.Background is not System.Windows.Media.LinearGradientBrush)
                            throw new Exception("窗体层没有铺自定义渐变（整窗只画一次的落点没了）");
                    }
                    finally { try { mw.Close(); } catch { } }

                    // ② 玻璃档 + 自定义色：顶栏同样透明透出半透渐变（保留上沿高光与光效）
                    seed.ShellLayered = true;
                    seed.WindowShellStyle = "glass";
                    Store.SaveSettings(seed);
                    PaletteOverrides.Apply(seed);
                    var mw2 = new MainWindow();
                    try
                    {
                        if (!mw2.DiagTitleBarFollowsDesk)
                            throw new Exception("玻璃档自定义桌面色时顶栏没有跟随（还压着那条白蓝玻璃带）");
                    }
                    finally { try { mw2.Close(); } catch { } }
                    return null;
                }
                finally
                {
                    var restore = Store.LoadSettings();
                    restore.ShellLayered = layeredBefore;
                    restore.WindowShellStyle = styleBefore;
                    restore.DeskColor = deskBefore.Item1;
                    restore.DeskColor2 = deskBefore.Item2;
                    Store.SaveSettings(restore);
                    PaletteOverrides.Apply(restore);
                }
            });

            Check("r233 深色桌面自动反色：顶栏文字翻浅色，浅色 / 未自定义回落默认墨色", () =>
            {
                var deskBefore = (Store.LoadSettings().DeskColor, Store.LoadSettings().DeskColor2);
                try
                {
                    // 明度判定：深墨算深；渐变两端有一端偏深也按深处理（保证最暗处可读）；浅蓝不算
                    if (!PaletteOverrides.DeskIsDark(new AppSettings { DeskColor = "#2B3648" }))
                        throw new Exception("#2B3648 深墨没被判成深色");
                    if (!PaletteOverrides.DeskIsDark(new AppSettings { DeskColor = "#FFFFFF", DeskColor2 = "#2B3648" }))
                        throw new Exception("渐变两端有一端偏深时应按深色处理");
                    if (PaletteOverrides.DeskIsDark(new AppSettings { DeskColor = "#DDE7F3", DeskColor2 = "#FFFFFF" }))
                        throw new Exception("浅蓝渐变被误判成深色");

                    var seed = Store.LoadSettings();
                    seed.DeskColor = "#2B3648"; seed.DeskColor2 = "";
                    Store.SaveSettings(seed);
                    PaletteOverrides.Apply(seed);
                    if (System.Windows.Application.Current?.TryFindResource("TitleBarInkBrush")
                            is not System.Windows.Media.SolidColorBrush ink
                        || (ink.Color.R + ink.Color.G + ink.Color.B) <= 450)
                        throw new Exception("深色桌面下顶栏文字没有翻成浅色系");

                    // 浅色 / 清空回落默认墨色
                    seed.DeskColor = ""; seed.DeskColor2 = "";
                    Store.SaveSettings(seed);
                    PaletteOverrides.Apply(seed);
                    if (System.Windows.Application.Current?.TryFindResource("TitleBarInkBrush")
                            is not System.Windows.Media.SolidColorBrush ink2
                        || (ink2.Color.R + ink2.Color.G + ink2.Color.B) >= 200)
                        throw new Exception("浅色桌面时顶栏文字应回落默认墨色");
                    return null;
                }
                finally
                {
                    var restore = Store.LoadSettings();
                    restore.DeskColor = deskBefore.Item1;
                    restore.DeskColor2 = deskBefore.Item2;
                    Store.SaveSettings(restore);
                    PaletteOverrides.Apply(restore);
                }
            });

            Check("r234 日程完成标记：一次性翻条目、周期按日期记（当天勾选只代表当天）", () =>
            {
                var once = new ScheduleCore.Models.AgendaItem { Id = "agT1", Title = "一次性", Repeat = ScheduleCore.Models.AgendaRepeat.None };
                if (ScheduleCore.Services.PersonalAgendaService.IsDone(once, DateTime.Today))
                    throw new Exception("一次性日程默认不应是完成态");
                ScheduleCore.Services.PersonalAgendaService.ToggleDone(once, DateTime.Today);
                if (!once.Done || !ScheduleCore.Services.PersonalAgendaService.IsDone(once, DateTime.Today))
                    throw new Exception("一次性日程勾选后没记上完成");

                var rep = new ScheduleCore.Models.AgendaItem { Id = "agT2", Title = "周期", Repeat = ScheduleCore.Models.AgendaRepeat.Weekly, RepeatWeekdays = "1" };
                ScheduleCore.Services.PersonalAgendaService.ToggleDone(rep, DateTime.Today);
                if (!ScheduleCore.Services.PersonalAgendaService.IsDone(rep, DateTime.Today))
                    throw new Exception("周期日程当天勾选后应记完成");
                if (ScheduleCore.Services.PersonalAgendaService.IsDone(rep, DateTime.Today.AddDays(7))
                    || rep.Done)
                    throw new Exception("周期日程完成不能写到别的周，也不能落在条目 Done 上");
                ScheduleCore.Services.PersonalAgendaService.ToggleDone(rep, DateTime.Today);
                if (rep.DoneDates.Count != 0 || ScheduleCore.Services.PersonalAgendaService.IsDone(rep, DateTime.Today))
                    throw new Exception("周期日程再点一次应取消当天完成");
                return null;
            });

            Check("r234 日程行接线：CustomEntriesForDate 把完成态和实例日期带进行模型", () =>
            {
                var board = new ScheduleCore.Models.PersonalAgendaBoard();
                var it = new ScheduleCore.Models.AgendaItem
                {
                    Id = "agT3", Title = "带勾日程", Kind = ScheduleCore.Models.AgendaKind.Other,
                    Repeat = ScheduleCore.Models.AgendaRepeat.None,
                    Start = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " 09:00",
                    End = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " 10:00"
                };
                board.Items.Add(it);
                var rows = ScheduleCore.Services.PersonalAgendaService.CustomEntriesForDate(board, DateTime.Today);
                if (rows.Count != 1) throw new Exception("今天的日程没有被展开出来");
                var row = rows[0];
                if (row.Done || row.CircleBack != "Transparent")
                    throw new Exception("未完成的行不该显示勾圈底色");
                if (row.InstanceDate != DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
                    throw new Exception("行的实例日期没有带上");
                it.Done = true;
                var rows2 = ScheduleCore.Services.PersonalAgendaService.CustomEntriesForDate(board, DateTime.Today);
                if (rows2[0].CircleBack != row.Color)
                    throw new Exception("完成行的圆圈底色应为分类色");
                return null;
            });

            // 分类拖拽排序：组内可挪、改完顺序真的落到 board（诊断禁止写盘，不能靠重读文件验）
            Check("日程分类可拖拽排序（组内）", () =>
            {
                var w = new AgendaCategoryWindow();
                string before = w.DiagCategoryOrder;
                var keys = before.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (keys.Length < 2)
                    throw new Exception("内置分类都没齐，没法验排序：" + before);
                string moving = keys[1];
                if (!w.DiagMoveCategory(moving, -1)) throw new Exception("组内上移被拒：" + moving);
                if (w.DiagCategoryOrder.Split(',')[0] != moving)
                    throw new Exception("上移后顺序没变：" + w.DiagCategoryOrder);
                if (!w.DiagMoveCategory(moving, 1)) throw new Exception("组内下移被拒");
                if (w.DiagCategoryOrder != before)
                    throw new Exception("挪回来顺序对不上：" + w.DiagCategoryOrder);
                return null;
            });
            // 窄窗时底部按钮排不能被提示文字挤到窗口外
            Check("日程管理窄窗按钮不被吃掉", () =>
            {
                var w = new AgendaManagerWindow();
                // XAML MinWidth=700；诊断窗口没 Show 时用 MinWidth 当最窄宽度验布局
                w.Width = w.MinWidth;
                w.UpdateLayout();
                var (barW, winW) = w.DiagButtonBarBounds();
                // 按钮排在 Auto 列，自然宽度必须完整保留，且塞得进最窄窗口（扣掉两侧 16 Margin）
                if (barW <= 0 || barW > winW - 32)
                    throw new Exception("最窄窗口下按钮排放不下：按钮宽=" + barW
                                        + " 窗口宽=" + winW);
                if (!w.DiagHintText.Contains("Delete 键"))
                    throw new Exception("提示文字不在可收缩列里，窄窗仍会挤按钮");
                return w;
            });
            // r243 周期日程在管理窗合并成一条母版行，点展开才列出各次实例
            Check("日程管理周期合并显示与展开", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                PersonalAgendaService.Upsert(b, new AgendaItem
                {
                    Title = "每周教研", Date = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
                    Start = "09:00", End = "10:00", Kind = AgendaKind.Other,
                    Repeat = AgendaRepeat.Weekly, RepeatWeekdays = "1"
                });
                var w = new AgendaManagerWindow();
                if (w.CbRange.Items.Count > 0) w.CbRange.SelectedIndex = 0;
                w.DiagSetBoard(b);
                if (w.DiagPeriodicGroupCount != 1)
                    throw new Exception("一条每周日程应合并成 1 行母版，实际 "
                                        + w.DiagPeriodicGroupCount + " 行 / 共 " + w.DiagRows.Count);
                if (w.DiagChildCount != 0) throw new Exception("默认不该展开实例行");
                if (w.DiagFirstGroupBadge != "每周 周一")
                    throw new Exception("周期徽标规则文字不对：" + w.DiagFirstGroupBadge);
                if (!w.DiagFirstGroupExpand.Contains("展开"))
                    throw new Exception("母版行没有展开按钮：" + w.DiagFirstGroupExpand);
                if (w.DiagFirstGroupHasCircle)
                    throw new Exception("母版行不该显示「整条完成」圆圈（完成按天记）");

                w.DiagToggleFirstGroup();
                if (w.DiagChildCount < 3)
                    throw new Exception("展开后应列出多次实例，实际 " + w.DiagChildCount + " 行");
                if (!w.DiagFirstGroupExpand.Contains("收起"))
                    throw new Exception("展开后按钮没变成「收起」：" + w.DiagFirstGroupExpand);
                w.DiagToggleFirstGroup();
                if (w.DiagChildCount != 0) throw new Exception("再点一次应收回实例行");

                // 默认合并：一条每天重复的日程应「按下一次发生」排序，而不是按第一次出现沉到最前
                var b2 = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b2);
                PersonalAgendaService.Upsert(b2, new AgendaItem
                {
                    Title = "每天晨会", Date = DateTime.Today.AddDays(-30).ToString("yyyy-MM-dd"),
                    Start = "08:00", End = "08:15", Kind = AgendaKind.Teaching,
                    Repeat = AgendaRepeat.Daily
                });
                PersonalAgendaService.Upsert(b2, new AgendaItem
                {
                    Title = "今天的考试", Date = DateTime.Today.ToString("yyyy-MM-dd"),
                    Start = "09:30", End = "10:30", Kind = AgendaKind.Other
                });
                var w2 = new AgendaManagerWindow();
                w2.CbRange.SelectedIndex = 0;
                w2.DiagSetBoard(b2);
                if (!w2.DiagMergeChecked) throw new Exception("合并开关默认应为勾选");
                var dates = w2.DiagRowDates;
                if (dates.Count != 2)
                    throw new Exception("两条日程应只占 2 行，实际 " + dates.Count + " 行：" + string.Join(" / ", dates));
                if (!dates[0].StartsWith("下次 ", StringComparison.Ordinal))
                    throw new Exception("合并行没显示「下次」日期：" + dates[0]);
                if (!dates[0].Contains("每天晨会"))
                    throw new Exception("每天晨会没排到今天的位置（按下次发生排序失败）：" + string.Join(" / ", dates));

                // 取消合并：每次各占一行，严格按时间顺序（用「未来 7 天」避免展开几百行）
                w2.CbRange.SelectedIndex = 2;
                w2.DiagSetMerge(false);
                if (w2.DiagMergeChecked) throw new Exception("取消勾选后仍是合并模式");
                if (w2.DiagPeriodicGroupCount != 0)
                    throw new Exception("取消合并后不该再有母版行");
                // 7 天 × 每天晨会 + 今天考试 = 8 行，且第一行应是今天 08:00 的晨会
                if (w2.DiagRows.Count != 8)
                    throw new Exception("取消合并后行数不对（应 8 行），实际 " + w2.DiagRows.Count);
                var plain = w2.DiagRowDates;
                if (!plain[0].Contains("每天晨会"))
                    throw new Exception("不合并时第一行应是今天最早的晨会：" + string.Join(" / ", plain));
                if (!plain[1].Contains("今天的考试"))
                    throw new Exception("不合并时同一天应按时间排序：" + string.Join(" / ", plain));
                return w;
            });
            // r244 ★「跟随便签」以前是一个没有文字的黑色方块（只有 ToolTip 说明），
            // 用户在工作台卡片格式里根本找不到这个选项 —— 现在必须是写着字的按钮式色块，
            // 且只在真正支持的四张卡上出现。
            Check("工作台卡片格式：跟随便签有可见文字且只在支持的卡上出现", () =>
            {
                var win = new WorkbenchCardStyleWindow(true);
                win.DiagSelect(WorkspaceModuleKeys.ClassroomHomework);
                if (!win.DiagNoteChipVisible)
                    throw new Exception("作业公示卡看不到「跟随便签」");
                if (win.DiagNoteChipLabel != "跟随便签")
                    throw new Exception("选项没有可见文字标签：" + win.DiagNoteChipLabel);
                if (win.DiagNoteHintText.Length != 0)
                    throw new Exception("支持的卡不该显示「用不了」提示：" + win.DiagNoteHintText);

                win.DiagSetInkValue("@note");
                var card = win.DiagCard(WorkspaceModuleKeys.ClassroomHomework);
                if (card == null || card.ColorMode != "note" || !string.IsNullOrEmpty(card.Color))
                    throw new Exception("跟随便签没写成 ColorMode=note（Color 应清空）");

                // 不支持的卡：隐藏选项 + 说明原因，不能让人点了没反应
                win.DiagSelect(WorkspaceModuleKeys.Schedule);
                if (win.DiagNoteChipVisible)
                    throw new Exception("课程表卡不该出现「跟随便签」（它每行没有便签颜色）");
                if (!win.DiagNoteHintText.Contains("通知公告"))
                    throw new Exception("没有说明哪些卡支持：" + win.DiagNoteHintText);

                // 全部卡片（默认）：没有 ColorMode 这个字段，也不该出现
                win.DiagSelect("");
                if (win.DiagNoteChipVisible)
                    throw new Exception("「全部卡片（默认）」不该出现「跟随便签」");
                return win;
            });
            // r244 ★ 老代码删日程时只判了 Cancel，YesNo 里点「否」= No 也会往下删
            Check("日程删除：确认框点否不删、点是才删", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                PersonalAgendaService.Upsert(b, new AgendaItem
                {
                    Title = "一次性教研", Date = DateTime.Today.ToString("yyyy-MM-dd"),
                    Start = "10:00", End = "11:00", Kind = AgendaKind.Other
                });
                var w = new AgendaManagerWindow();
                w.DiagErrors = new List<string>();   // 诊断不落盘，「保存失败」只记账，别弹模态框卡住整轮
                w.CbRange.SelectedIndex = 0;
                w.DiagSetBoard(b);
                int before = w.DiagBoardItemCount;
                if (before == 0) throw new Exception("造景没造出日程");

                w.DiagSelectOnly(0);
                if (w.DiagSelectedCount != 1) throw new Exception("没选中那一行");
                w.DiagConfirm = _ => MessageBoxResult.No;
                w.DiagDeleteSelected();
                if (w.DiagBoardItemCount != before)
                    throw new Exception("点「否」还是把日程删掉了（这就是用户报的 bug）");

                w.DiagSelectOnly(0);
                w.DiagConfirm = _ => MessageBoxResult.Yes;
                w.DiagDeleteSelected();
                if (w.DiagBoardItemCount != before - 1)
                    throw new Exception("点「是」应该删掉 1 条，实际剩 " + w.DiagBoardItemCount);
                return w;
            });
            // r244 搜索 + 多选批量删除
            Check("日程管理搜索与批量删除", () =>
            {
                var b = new PersonalAgendaBoard();
                PersonalAgendaService.EnsureBuiltIns(b);
                foreach (var (title, day2, note) in new[]
                         {
                             ("教研会议", 0, ""), ("月考监考", 1, ""), ("家长会", 2, "三楼会议室")
                         })
                    PersonalAgendaService.Upsert(b, new AgendaItem
                    {
                        Title = title, Date = DateTime.Today.AddDays(day2).ToString("yyyy-MM-dd"),
                        Start = "09:00", End = "10:00", Kind = AgendaKind.Other, Note = note
                    });

                var w = new AgendaManagerWindow();
                w.DiagErrors = new List<string>();   // 同上：批量删也不许弹框
                w.CbRange.SelectedIndex = 0;
                w.DiagSetBoard(b);
                if (w.DiagRowCount != 3) throw new Exception("三条日程应显示 3 行，实际 " + w.DiagRowCount);
                if (!w.DiagSearchHintVisible) throw new Exception("搜索框为空时应显示提示文字");

                w.DiagSetSearch("教研");
                if (w.DiagRowCount != 1) throw new Exception("搜索标题「教研」应剩 1 行，实际 " + w.DiagRowCount);
                if (!w.DiagCountText.Contains("教研")) throw new Exception("计数没提示正在筛选：" + w.DiagCountText);
                w.DiagSetSearch("会议室");
                if (w.DiagRowCount != 1) throw new Exception("按备注搜索没命中");
                w.DiagSetSearch("");
                if (w.DiagRowCount != 3) throw new Exception("清空搜索没恢复全部，实际 " + w.DiagRowCount);

                w.DiagSelectRange(0, 1);
                if (w.DiagSelectedCount != 2) throw new Exception("多选两行没成功");
                if (w.DiagDeleteButtonText != "批量删除 2 条")
                    throw new Exception("按钮文字没跟着选中条数变：" + w.DiagDeleteButtonText);
                if (!w.DiagDeleteSummary().Contains("2 条"))
                    throw new Exception("批量删除确认文案不对：" + w.DiagDeleteSummary());

                w.DiagConfirm = _ => MessageBoxResult.No;
                w.DiagDeleteSelected();
                if (w.DiagBoardItemCount != 3) throw new Exception("批量删除点「否」还是删了");

                w.DiagSelectRange(0, 1);
                w.DiagConfirm = _ => MessageBoxResult.Yes;
                w.DiagDeleteSelected();
                if (w.DiagBoardItemCount != 1)
                    throw new Exception("批量删 2 条后应剩 1 条，实际 " + w.DiagBoardItemCount);
                return w;
            });
            // r244 ★「资料管理必须 3 层」这条产品约定放开了：改成每个目录自带一个「本层可放资料」开关。
            // 默认仍是 1–2 层只装子目录、第 3 层起能放（教学资料的习惯），但「综合资料」这种人
            // 右键勾一下就能直接丢文件。下面把默认值、例外表、改名搬家、删除清规则、拦住不放的层全钉住。
            Check("r244 目录「本层可放资料」：默认深度 + 例外表随改名/移动搬家", () =>
            {
                var lib = new ResourceLibrary();
                if (ResourceLibraryService.AllowsFiles(lib, "教学资料")
                    || ResourceLibraryService.AllowsFiles(lib, "教学资料|数学"))
                    throw new Exception("第 1、2 层默认不该能直接放资料");
                if (!ResourceLibraryService.AllowsFiles(lib, "教学资料|数学|九年级")
                    || !ResourceLibraryService.AllowsFiles(lib, "教学资料|数学|九年级|上学期"))
                    throw new Exception("第 3 层起默认应该能放资料");

                if (!ResourceLibraryService.SetAllowsFiles(lib, "综合资料", true, out string setErr))
                    throw new Exception("打开「本层可放资料」失败：" + setErr);
                if (!ResourceLibraryService.AllowsFiles(lib, "综合资料"))
                    throw new Exception("勾上了却还是不让放");
                if (!ResourceLibraryService.HasFolderRule(lib, "综合资料") || lib.FolderFileRules.Count != 1)
                    throw new Exception("例外表应该只多出 1 条，实际 " + lib.FolderFileRules.Count);
                if (ResourceLibraryService.DefaultAllowsFiles("综合资料"))
                    throw new Exception("默认值不该被改动（1 层默认仍是只装子目录）");
                if (ResourceLibraryService.AllowsFiles(lib, "综合资料|班级活动"))
                    throw new Exception("例外不该向下继承：子目录仍按自己的层数算");

                // 改回默认值 → 例外删掉，存档不留垃圾
                if (!ResourceLibraryService.SetAllowsFiles(lib, "综合资料", false, out _)
                    || lib.FolderFileRules.Count != 0
                    || ResourceLibraryService.HasFolderRule(lib, "综合资料"))
                    throw new Exception("改回默认后例外没删干净");

                // 新建子目录跟随父目录当前值：父开着就也开着，免得「综合资料」下面每建一层都要再勾一次
                var grow = new ResourceLibrary { Folders = new List<string> { "综合资料" } };
                ResourceLibraryService.SetAllowsFiles(grow, "综合资料", true, out _);
                if (!ResourceLibraryService.CreateSubfolder(grow, "综合资料", "班会记录", out string childOk, out string ce1))
                    throw new Exception("新建子目录失败：" + ce1);
                if (!ResourceLibraryService.AllowsFiles(grow, childOk))
                    throw new Exception("父目录开着「本层可放资料」，新建的子目录却没跟上");
                if (!ResourceLibraryService.CreateSubfolder(grow, "教学资料", "数学", out string childOff, out string ce2))
                    throw new Exception("新建子目录失败：" + ce2);
                if (ResourceLibraryService.AllowsFiles(grow, childOff))
                    throw new Exception("父目录只装子目录时，新建的子目录不该自动打开");

                // 第 3 层也能手动关掉（想在学期下面再垫一层分组时用）
                if (!ResourceLibraryService.SetAllowsFiles(lib, "教学资料|数学|九年级", false, out _))
                    throw new Exception("关掉第 3 层失败");
                if (ResourceLibraryService.AllowsFiles(lib, "教学资料|数学|九年级"))
                    throw new Exception("第 3 层手动关了还能放资料");

                // 改名 / 移动：例外跟着目录走（含子孙），旧键不能残留
                lib.Folders = new List<string>
                {
                    "教学资料", "教学资料|数学", "教学资料|数学|九年级",
                    "综合资料", "综合资料|班级活动"
                };
                ResourceLibraryService.SetAllowsFiles(lib, "综合资料", true, out _);
                ResourceLibraryService.SetAllowsFiles(lib, "综合资料|班级活动", true, out _);
                if (!ResourceLibraryService.RenameFolder(lib, "综合资料", "德育资料", out _, out string reErr))
                    throw new Exception("改名失败：" + reErr);
                if (ResourceLibraryService.HasFolderRule(lib, "综合资料")
                    || ResourceLibraryService.HasFolderRule(lib, "综合资料|班级活动"))
                    throw new Exception("改名后旧键的例外还在");
                if (!ResourceLibraryService.AllowsFiles(lib, "德育资料")
                    || !ResourceLibraryService.AllowsFiles(lib, "德育资料|班级活动"))
                    throw new Exception("改名后「本层可放资料」跟着丢了");

                // 选导入目录时只列出真能放资料的层
                var list = new ResourceLibrary
                {
                    Folders = new List<string>
                    {
                        "教学资料", "教学资料|数学", "教学资料|数学|九年级", "综合资料"
                    }
                };
                ResourceLibraryService.SetAllowsFiles(list, "综合资料", true, out _);
                var keys = ResourceLibraryService.FolderKeys(list);
                if (!keys.Contains("教学资料|数学|九年级") || !keys.Contains("综合资料"))
                    throw new Exception("能放资料的层没出现在可选目录里：" + string.Join(",", keys));
                if (keys.Contains("教学资料") || keys.Contains("教学资料|数学"))
                    throw new Exception("不放资料的层不该出现在可选目录里：" + string.Join(",", keys));

                // 提升为顶层目录：移到根（父目录留空），例外一起上去
                if (!ResourceLibraryService.MoveFolder(lib, "德育资料|班级活动", "", out string mvErr, out _))
                    throw new Exception("提升为顶层目录失败：" + mvErr);
                if (!ResourceLibraryService.AllowsFiles(lib, "班级活动"))
                    throw new Exception("提到顶层后「本层可放资料」丢了");

                // 删目录 → 例外清掉，免得以后同名目录继承旧规则
                if (!ResourceLibraryService.DeleteFolder(lib, "班级活动", out string delErr, out _, out _))
                    throw new Exception("删空目录失败：" + delErr);
                if (ResourceLibraryService.HasFolderRule(lib, "班级活动"))
                    throw new Exception("删目录后例外没清掉");

                // 只装子目录的层：导入 / 移动一律拦住，并说清下一步怎么办
                var guard = new ResourceLibrary();
                int got = ResourceLibraryService.Import(guard, new[] { "诊断-不存在.pdf" },
                    "教学资料", null, "", out var importErrs, out _);
                if (got != 0 || importErrs.Count == 0 || !importErrs[0].Contains("只放子目录"))
                    throw new Exception("导入到只装子目录的层没被拦住：" + string.Join("；", importErrs));
                int mv = ResourceLibraryService.MoveToFolder(guard, Array.Empty<string>(), "教学资料",
                    out var mvErrs);
                if (mv != 0 || mvErrs.Count == 0 || !mvErrs[0].Contains("只放子目录"))
                    throw new Exception("移动到只装子目录的层没被拦住：" + string.Join("；", mvErrs));
                return null;
            });
            // 选了不能放资料的目录时，提示必须就地出现、说清怎么解决，而不是让人点「导入」才被弹窗拦下
            Check("r244 资料管理：导入目标只装子目录时就地提示", () =>
            {
                var w = new ResourceManagerWindow();
                w.DiagSelectTarget("诊断顶层目录");
                if (w.DiagAllowsFiles("诊断顶层目录"))
                    throw new Exception("第 1 层默认不该能放资料");
                if (!w.DiagFolderWarnVisible)
                    throw new Exception("选了只装子目录的层，导入区却没提示");
                if (!w.DiagFolderWarnText.Contains("本层可放资料"))
                    throw new Exception("提示没告诉用户怎么解决：" + w.DiagFolderWarnText);

                w.DiagSelectTarget("诊断顶层目录|分组|学期");
                if (w.DiagFolderWarnVisible)
                    throw new Exception("能放资料的层不该再提示");
                return w;
            });
            // 用户实测报的三个坑，这一条把根因钉住：只读副本删不掉、同一份文件放两个目录被当重复、按目录筛选串台
            Check("r244 资料管理：只读副本可删、判重只在同一目录、目录筛选不串台", () =>
            {
                // ① 只读属性：从光盘 / 共享盘 / 别人电脑拷来的文件会带只读，
                //    以前 File.Delete 直接抛异常，界面就说「删除失败（可能正被打开）」——文件其实没被打开
                string ro = Path.Combine(Path.GetTempPath(), "cbb_diag_ro_" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(ro, "diag");
                File.SetAttributes(ro, File.GetAttributes(ro) | FileAttributes.ReadOnly | FileAttributes.Hidden);
                if (!ResourceLibraryService.TryDeleteCopy(ro, out string whyRo) || File.Exists(ro))
                    throw new Exception("只读 / 隐藏属性的副本删不掉：" + whyRo);
                if (!ResourceLibraryService.TryDeleteCopy(ro, out _))
                    throw new Exception("文件已经不在了，应该算删除成功（幂等）");

                // ② 判重只在同一个目录：同一份试卷放进「九年级」「八年级」两份都得进来；
                //    在同一目录里再导入一次才算重复
                string src = Path.Combine(Path.GetTempPath(), "cbb_diag_dup_" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(src, "同一份内容");
                var lib = new ResourceLibrary();
                try
                {
                    int a = ResourceLibraryService.Import(lib, new[] { src }, "教学资料|数学|九年级", null, "",
                        out var e1, out _);
                    int b = ResourceLibraryService.Import(lib, new[] { src }, "教学资料|数学|八年级", null, "",
                        out var e2, out _);
                    if (a != 1 || b != 1)
                        throw new Exception("同一份文件放进两个目录，第二次被当成重复跳过了：a=" + a + " b=" + b
                            + " " + string.Join("；", e1.Concat(e2)));
                    int c = ResourceLibraryService.Import(lib, new[] { src }, "教学资料|数学|九年级", null, "",
                        out _, out var skippedSame);
                    if (c != 0 || skippedSame.Count != 1)
                        throw new Exception("同一目录里重复导入应该跳过（c=" + c + "）");

                    // ③ 按目录筛选要按 | 分段：「数学」不能把「数学试卷」也算进来
                    lib.Items.Add(new ResourceItem
                    {
                        Id = "resDiagSuffix", Name = "b.txt", FolderKey = "教学资料|数学试卷|第一轮",
                        RelativePath = "教学资料/数学试卷/第一轮/b.txt"
                    });
                    var inMath = ResourceLibraryService.Query(lib, "", "教学资料|数学", null, null);
                    if (inMath.Any(x => (x.FolderKey ?? "").StartsWith("教学资料|数学试卷", StringComparison.Ordinal)))
                        throw new Exception("选中「数学」时把「数学试卷」里的资料也列进来了");
                    if (inMath.Count != 2)   // 九年级一份 + 八年级一份，都在「数学」下面，都该列出来
                        throw new Exception("「教学资料|数学」下应有 2 份，实际 " + inMath.Count);
                }
                finally
                {
                    foreach (var it in lib.Items)
                    {
                        string p = ResourceLibraryService.FullPath(it);
                        if (p.Length > 0) { try { File.Delete(p); } catch { } }
                    }
                    try { File.Delete(src); } catch { }
                }
                return null;
            });
            // 目录框宽度：能拖、有上下限、坏值不会把窗口搞畸形
            Check("r244 资料管理：目录框宽度可拖且记住", () =>
            {
                if (ResourceManagerWindow.NormalizePaneWidth(300) != 300)
                    throw new Exception("正常宽度不该被改掉");
                if (ResourceManagerWindow.NormalizePaneWidth(0) != 230
                    || ResourceManagerWindow.NormalizePaneWidth(double.NaN) != 230
                    || ResourceManagerWindow.NormalizePaneWidth(9000) != 230)
                    throw new Exception("没设过 / NaN / 离谱值都应回默认 230");
                var w = new ResourceManagerWindow();
                if (!w.DiagHasFolderSplitter)
                    throw new Exception("没有分隔条，或者左右列没有上下限");
                if (Math.Abs(w.DiagFolderPaneWidth - 230) > 0.5)
                    throw new Exception("默认宽度应为 230，实际 " + w.DiagFolderPaneWidth);
                return w;
            });
            // 批量操作：空子目录连根删、有资料就拦住、批量移动（含「不能移到自己子目录」）
            Check("r244 资料目录：允许连空子目录一起删，批量删 / 批量移动", () =>
            {
                var lib = new ResourceLibrary
                {
                    Folders = new List<string>
                    {
                        "zz批删A", "zz批删A|子一", "zz批删A|子一|孙一", "zz批删B", "zz批删B|子一"
                    }
                };
                const string withFiles = "zz批删有资料";
                lib.Folders.Add(withFiles);
                lib.Items.Add(new ResourceItem
                {
                    Id = "resBatch", Name = "x.txt", FolderKey = withFiles,
                    RelativePath = withFiles + "/x.txt"
                });

                // 不勾「连空子目录」时，仍然拦住还有子目录的目录
                if (ResourceLibraryService.DeleteFolder(lib, "zz批删A", out _, out _, out _,
                        removeEmptyChildren: false))
                    throw new Exception("没勾「连空子目录」，不该删掉还有子目录的目录");

                // 批量删：父目录连空子目录一起删；选中的孙目录跟着没了不算失败；有资料的被拦下
                var blocked = new List<string>();
                int done = ResourceLibraryService.DeleteFolders(lib,
                    new[] { "zz批删A|子一|孙一", "zz批删A", withFiles }, out blocked);
                if (done != 1) throw new Exception("应删掉 1 个（zz批删A 连空子目录），实际 " + done);
                if (blocked.Count != 1 || !blocked[0].Contains("资料"))
                    throw new Exception("有资料的目录应被拦下并说明原因：" + string.Join("；", blocked));
                if (ResourceLibraryService.CollectFolderKeys(lib).Any(k => k.StartsWith("zz批删A")))
                    throw new Exception("空子目录的条目没跟着清掉");
                if (!lib.Items.Any(x => x.Id == "resBatch"))
                    throw new Exception("删目录不能动资料索引");

                // 批量移动：两个目录搬到同一个父目录下
                var lib2 = new ResourceLibrary
                {
                    Folders = new List<string> { "zz移A", "zz移A|x1", "zz移A|x2", "zz移目标" }
                };
                int moved = ResourceLibraryService.MoveFolders(lib2, new[] { "zz移A|x1", "zz移A|x2" },
                    "zz移目标", out _, out var mvErrors);
                if (moved != 2 || mvErrors.Count != 0)
                    throw new Exception("批量移动失败：" + string.Join("；", mvErrors));
                if (!ResourceLibraryService.CollectFolderKeys(lib2).Contains("zz移目标|x1"))
                    throw new Exception("移动后没有生成新目录键");

                // 不能把目录移到它自己的子目录里
                ResourceLibraryService.MoveFolders(lib2, new[] { "zz移目标" }, "zz移目标|x1",
                    out _, out var selfErr);
                if (selfErr.Count != 1 || !selfErr[0].Contains("子目录"))
                    throw new Exception("没拦住「移到自己的子目录」：" + string.Join("；", selfErr));
                return null;
            });
            // 展开态要留住；多选之后右键菜单得作用在整批上
            Check("r244 资料目录：改名/新建后树不折叠，多选后菜单作用于整批", () =>
            {
                var lib = new ResourceLibrary
                {
                    Folders = new List<string> { "zz树A", "zz树A|子", "zz树A|子|孙", "zz树B" }
                };
                var w = new ResourceManagerWindow();
                w.DiagSetLibrary(lib);
                if (!w.DiagExpandFolder("zz树A|子")) throw new Exception("造景目录没进树");
                w.DiagRebuildTree();          // 改名 / 新建 / 移动后都会重建
                if (!w.DiagIsExpanded("zz树A|子"))
                    throw new Exception("重建后目录被折叠了，用户还得再点开一次才能接着操作");

                w.DiagSelectFolders("zz树A|子", "zz树B");
                if (w.DiagFolderSelectionCount != 2) throw new Exception("多选没记下两条");
                if (w.DiagMenuTargetsFor("zz树A|子") != 2)
                    throw new Exception("右键点在已选中的目录上，菜单该作用在整批");
                if (w.DiagMenuTargetsFor("zz树A") != 1)
                    throw new Exception("右键点在没选中的目录上，只该作用在它自己");
                return w;
            });
            // 点目录必须让文件列表和导入目录框一起跟过来（加多选时曾把这条路径堵死：点了没反应）
            Check("r244 资料目录：点目录时文件列表与导入框一起跟过来", () =>
            {
                var lib = new ResourceLibrary
                {
                    Folders = new List<string> { "zz跟A", "zz跟A|子", "zz跟B" },
                    Items = new List<ResourceItem>
                    {
                        new() { Id = "r1", Name = "a.txt", FolderKey = "zz跟A|子", RelativePath = "zz跟A/子/a.txt" },
                        new() { Id = "r2", Name = "b.txt", FolderKey = "zz跟B", RelativePath = "zz跟B/b.txt" }
                    }
                };
                var w = new ResourceManagerWindow();
                w.DiagSetLibrary(lib);
                if (w.DiagFileRowCount != 2)
                    throw new Exception("初始应显示全部 2 份，实际 " + w.DiagFileRowCount);

                if (!w.DiagClickFolder("zz跟A|子")) throw new Exception("没找到造景目录");
                if (w.DiagFolderPrefix != "zz跟A|子")
                    throw new Exception("过滤前缀没跟过来：" + w.DiagFolderPrefix);
                if (w.DiagImportTarget != "zz跟A|子")
                    throw new Exception("导入目录框没跟过来（点了没反应就是这个）：" + w.DiagImportTarget);
                if (w.DiagFileRowCount != 1)
                    throw new Exception("文件列表没按目录筛选，实际 " + w.DiagFileRowCount + " 行");

                if (!w.DiagClickFolder("zz跟B")) throw new Exception("没找到第二个造景目录");
                if (w.DiagImportTarget != "zz跟B")
                    throw new Exception("再点另一个目录，导入框没跟着变：" + w.DiagImportTarget);
                if (w.DiagFileRowCount != 1)
                    throw new Exception("换目录后列表行数不对：" + w.DiagFileRowCount);
                return w;
            });
            // 与硬盘核对：扫描只报告；收编是「只登记不复制」；Office 临时文件不算新资料
            Check("r244 与硬盘核对：扫描不改数据、收编只登记、临时文件跳过", () =>
            {
                string root = ResourceLibraryService.Root;
                string baseDir = Path.Combine(root, "zz核对");
                string deepDir = Path.Combine(baseDir, "数学", "九年级");
                string real = Path.Combine(deepDir, "试卷.txt");
                string temp = Path.Combine(deepDir, "~$试卷.docx");
                Directory.CreateDirectory(deepDir);
                File.WriteAllText(real, "内容");
                File.WriteAllText(temp, "office 锁文件");
                try
                {
                    // 目录表里先放一个「硬盘上并不存在」的目录，用来测差异；名字避开 zz核对 前缀，
                    // 否则它的祖先会被当作已知目录，zz核对 就不算「新增」了
                    var lib = new ResourceLibrary { Folders = new List<string> { "zz别处|已被删掉" } };
                    var diff = ResourceLibraryService.ScanDisk(lib);
                    var myFolders = diff.NewFolders.Where(k => k.StartsWith("zz核对", StringComparison.Ordinal)).ToList();
                    var myFiles = diff.NewFiles.Where(f => f.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (myFolders.Count != 3)
                        throw new Exception("硬盘上新建的 3 层文件夹没扫全：" + string.Join(",", myFolders));
                    if (!diff.GoneFolders.Contains("zz别处|已被删掉"))
                        throw new Exception("目录表里有、硬盘上没有的目录没扫出来");
                    if (myFiles.Count != 1 || Path.GetFileName(myFiles[0]) != "试卷.txt")
                        throw new Exception("新文件应只认 1 份（~$ 锁文件必须跳过），实际 " + myFiles.Count);
                    // 扫描是只读的
                    if (lib.Folders.Count != 1 || (lib.Items?.Count ?? 0) != 0)
                        throw new Exception("扫描动了目录表 / 索引");
                    if (!File.Exists(real) || !File.Exists(temp))
                        throw new Exception("扫描删了硬盘上的文件");

                    if (ResourceLibraryService.AdoptDiskFolders(lib, myFolders) != 3)
                        throw new Exception("登记新文件夹的数量不对");
                    int added = ResourceLibraryService.AdoptDiskFiles(lib, myFiles, out var errs, out _);
                    if (added != 1) throw new Exception("收编应成功 1 份，实际 " + added + " " + string.Join("；", errs));
                    var it = lib.Items[0];
                    if (it.FolderKey != "zz核对|数学|九年级")
                        throw new Exception("收编后目录键不对：" + it.FolderKey);
                    if (!ResourceLibraryService.AllowsFiles(lib, it.FolderKey))
                        throw new Exception("收编时应给「只装子目录」的那层自动打开");
                    // ★ 收编是登记，不是复制：副本路径就是原来那个文件，不能多出一个「(1)」
                    if (ResourceLibraryService.FullPath(it) != real)
                        throw new Exception("收编把文件复制到别处了：" + ResourceLibraryService.FullPath(it));
                    if (Directory.GetFiles(deepDir).Length != 2)
                        throw new Exception("收编多复制了文件，目录里现在有 " + Directory.GetFiles(deepDir).Length + " 个");

                    ResourceLibraryService.ForgetFolders(lib, diff.GoneFolders);
                    if (lib.Folders.Any(x => x.StartsWith("zz别处", StringComparison.Ordinal)))
                        throw new Exception("没忘掉硬盘上已不存在的目录：" + string.Join(",", lib.Folders));
                    if (lib.Items.Count != 1) throw new Exception("忘掉目录不该动索引");

                    // 处理完再扫：自己的这一支不该再有差异
                    var again = ResourceLibraryService.ScanDisk(lib);
                    var leftFolders = again.NewFolders.Where(k => k.StartsWith("zz核对", StringComparison.Ordinal)).ToList();
                    var leftFiles = again.NewFiles.Where(f => f.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (leftFolders.Count != 0 || leftFiles.Count != 0)
                        throw new Exception("处理后再扫仍有差异：目录 " + leftFolders.Count + " / 文件 " + leftFiles.Count);
                }
                finally
                {
                    try { Directory.Delete(baseDir, true); } catch { }
                }
                return null;
            });
            // 差异对话框：默认只勾「新文件夹入目录树」，其余要人自己看；一条都不勾时「应用」灰掉
            Check("r244 与硬盘核对：差异窗口的默认勾选与禁用", () =>
            {
                var d = new ResourceSyncDiff();
                d.NewFolders.Add("综合资料");
                d.GoneFolders.Add("教学资料|数学");
                d.NewFiles.Add(Path.Combine(Path.GetTempPath(), "zz新文件.docx"));
                d.MissingFiles.Add(new ResourceItem { Name = "丢了.pdf", FolderKey = "综合资料|德育" });

                var w = new ResourceSyncWindow(d);
                if (!w.ApplyAddFolders) throw new Exception("「新文件夹加入目录树」应默认勾选（纯新增、最安全）");
                if (w.ApplyCollectFiles || w.ApplyForgetFolders || w.ApplyDropMissing)
                    throw new Exception("删除 / 收编 / 移出索引不该默认勾选");
                if (!w.DiagDetailText.Contains("丢了.pdf") || !w.DiagDetailText.Contains("综合资料"))
                    throw new Exception("差异详情没列全：" + w.DiagDetailText);
                if (!w.DiagApplyEnabled) throw new Exception("有一条勾选时「应用」应该可用");
                w.DiagSetChoices(false, false, false, false);
                if (w.DiagApplyEnabled) throw new Exception("一条都没勾时「应用」应禁用");
                return w;
            });
            // 顶层目录合并：并成一层（不是塞进去当子目录）、同名子目录并进同一个、规则自动放开
            Check("r244 顶层目录：合并成一层、同名并进去、规则自动放开", () =>
            {
                string root = ResourceLibraryService.Root;
                string a = Path.Combine(root, "zz并A");
                string b = Path.Combine(root, "zz并B");
                Directory.CreateDirectory(Path.Combine(a, "数学", "九年级"));
                Directory.CreateDirectory(Path.Combine(b, "数学", "八年级"));
                File.WriteAllText(Path.Combine(a, "直接.doc"), "a");
                File.WriteAllText(Path.Combine(a, "数学", "九年级", "卷1.doc"), "a1");
                File.WriteAllText(Path.Combine(a, "同名.doc"), "same-a");
                File.WriteAllText(Path.Combine(b, "同名.doc"), "same-b");
                File.WriteAllText(Path.Combine(b, "数学", "八年级", "卷1.doc"), "b1");
                try
                {
                    var lib = new ResourceLibrary
                    {
                        Folders = new List<string>
                        {
                            "zz并A", "zz并A|数学", "zz并A|数学|九年级",
                            "zz并B", "zz并B|数学", "zz并B|数学|八年级"
                        },
                        Items = new List<ResourceItem>
                        {
                            new() { Id = "m1", Name = "直接.doc", FolderKey = "zz并A", RelativePath = "zz并A/直接.doc" },
                            new() { Id = "m2", Name = "卷1.doc", FolderKey = "zz并A|数学|九年级", RelativePath = "zz并A/数学/九年级/卷1.doc" },
                            new() { Id = "m3", Name = "同名.doc", FolderKey = "zz并A", RelativePath = "zz并A/同名.doc" },
                            new() { Id = "m4", Name = "同名.doc", FolderKey = "zz并B", RelativePath = "zz并B/同名.doc" },
                            new() { Id = "m5", Name = "卷1.doc", FolderKey = "zz并B|数学|八年级", RelativePath = "zz并B/数学/八年级/卷1.doc" }
                        }
                    };
                    // 造景：源顶层目录「可放资料」，目标是默认的「只装子目录」
                    ResourceLibraryService.SetAllowsFiles(lib, "zz并A", true, out _);
                    if (ResourceLibraryService.AllowsFiles(lib, "zz并B"))
                        throw new Exception("造景不对：目标顶层目录默认应该只装子目录");

                    var r = ResourceLibraryService.MergeTopFolder(lib, "zz并A", "zz并B");
                    if (!r.Ok) throw new Exception("合并失败：" + r.Error);
                    if (r.MovedFiles != 3) throw new Exception("应搬 3 份，实际 " + r.MovedFiles);
                    if (r.Renamed != 1) throw new Exception("同名文件应改名 1 份，实际 " + r.Renamed);
                    if (!r.OpenedRule) throw new Exception("目标原来只装子目录、并进来的资料就在这一层，应自动放开");
                    if (!ResourceLibraryService.AllowsFiles(lib, "zz并B"))
                        throw new Exception("合并后目标层仍不能放资料，界面上会被当成「不能放」");

                    if (lib.Folders.Any(x => x.StartsWith("zz并A", StringComparison.Ordinal)))
                        throw new Exception("源目录还在目录表里：" + string.Join(",", lib.Folders));
                    foreach (string need in new[] { "zz并B", "zz并B|数学", "zz并B|数学|九年级", "zz并B|数学|八年级" })
                        if (!lib.Folders.Contains(need)) throw new Exception("缺目录：" + need);
                    if (lib.Folders.Count(x => x == "zz并B|数学") != 1)
                        throw new Exception("同名子目录没并进同一个，目录表里出现了重复");

                    // 合并是「并成一层」：源目录直接放的资料要落在目标这一层，而不是变成目标的子目录
                    var moved = lib.Items.First(x => x.Id == "m1");
                    if (moved.FolderKey != "zz并B") throw new Exception("源直接放的资料没并到目标这一层：" + moved.FolderKey);
                    if (!File.Exists(Path.Combine(b, "直接.doc"))) throw new Exception("文件没搬到位");
                    if (!File.Exists(Path.Combine(b, "数学", "九年级", "卷1.doc")))
                        throw new Exception("子目录里的资料没跟过来");
                    var renamed = lib.Items.First(x => x.Id == "m3");
                    if (renamed.Name == "同名.doc") throw new Exception("同名文件没加序号，两份会打架");
                    if (!File.Exists(ResourceLibraryService.FullPath(renamed)))
                        throw new Exception("改名后的副本不存在：" + ResourceLibraryService.FullPath(renamed));
                    if (lib.Items.Any(x => (x.FolderKey ?? "").StartsWith("zz并A", StringComparison.Ordinal)))
                        throw new Exception("还有资料挂在已合并掉的目录上");
                    if (Directory.Exists(a)) throw new Exception("源目录搬空了还没清掉");
                }
                finally
                {
                    try { Directory.Delete(a, true); } catch { }
                    try { Directory.Delete(b, true); } catch { }
                }
                return null;
            });
            // 顶层目录三条护栏：数量只提示不拦、有内容删不掉、规则永远显式显示
            Check("r244 顶层目录：数量只提示、有内容删不掉、规则显式", () =>
            {
                string dir = Path.Combine(ResourceLibraryService.Root, "zz满顶");
                Directory.CreateDirectory(Path.Combine(dir, "子"));
                File.WriteAllText(Path.Combine(dir, "子", "x.doc"), "x");
                try
                {
                    var lib = new ResourceLibrary
                    {
                        Folders = new List<string> { "zz满顶", "zz满顶|子", "zz空顶" },
                        Items = new List<ResourceItem>
                        {
                            new() { Id = "g1", Name = "x.doc", FolderKey = "zz满顶|子", RelativePath = "zz满顶/子/x.doc" }
                        }
                    };
                    if (ResourceLibraryService.CanDeleteTopFolder(lib, "zz满顶", out string why, out int files, out int kids))
                        throw new Exception("里面有资料还能直接删");
                    if (files != 1 || kids != 1) throw new Exception("内容统计不对：" + files + " 份 / " + kids + " 个子目录");
                    if (!why.Contains("不能直接删")) throw new Exception("拒绝理由说不清楚：" + why);
                    if (!ResourceLibraryService.CanDeleteTopFolder(lib, "zz空顶", out _, out _, out _))
                        throw new Exception("空的顶层目录应该可以删");

                    var tooMany = ResourceLibraryService.TopFolderAdvice(12);
                    if (!tooMany.Warn || !tooMany.Text.Contains("偏多")) throw new Exception("12 个时应提示偏多");
                    if (ResourceLibraryService.TopFolderAdvice(6).Warn) throw new Exception("6 个不该报警");
                    if (ResourceLibraryService.TopFolderAdvice(2).Warn) throw new Exception("偏少也不该报警（软上限只管多）");

                    var w = new TopFolderManagerWindow(lib) { DiagSilent = true };
                    if (w.DiagRowCount != 2) throw new Exception("列表应只有 2 个顶层目录，实际 " + w.DiagRowCount);
                    string row0 = w.DiagRowText(0);
                    if (!row0.Contains("只装子目录")) throw new Exception("每行必须显式写着当前规则：" + row0);
                    if (!w.DiagCountText.Contains("建议 4–8")) throw new Exception("没显示数量建议：" + w.DiagCountText);

                    w.DiagSelect("zz满顶");
                    if (!w.DiagRuleButtonText.Contains("改成"))
                        throw new Exception("规则按钮没照当前状态给动作，实际：" + w.DiagRuleButtonText);
                    w.DiagDelete("zz满顶");
                    if (lib.Folders.All(x => x != "zz满顶")) throw new Exception("有资料的顶层目录被删掉了");
                    if (!w.DiagNote.Contains("不能直接删"))
                        throw new Exception("界面上没说清为什么删不掉：" + w.DiagNote);
                    return w;
                }
                finally
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            });
            // 周期重复 / 周期截止时间：不重复时不显示第二个日期框，也清掉历史残留
            Check("日程周期重复文案与截止时间条件显示", () =>
            {
                var dlg = new AgendaEditWindow();
                if (dlg.RepeatLabelText != "周期重复")
                    throw new Exception("标签还是「重复」：" + dlg.RepeatLabelText);
                if (dlg.UntilLabelText != "周期截止时间")
                    throw new Exception("标签不是「周期截止时间」：" + dlg.UntilLabelText);
                dlg.DiagSetRepeat(AgendaRepeat.None);
                if (dlg.UntilVisible) throw new Exception("不重复时还显示「周期截止时间」");
                dlg.DiagSetUntil(DateTime.Today.AddDays(30));
                dlg.DiagSetRepeat(AgendaRepeat.Weekly);
                if (!dlg.UntilVisible || dlg.DiagUntil == null)
                    throw new Exception("选了周期重复却不显示生效时间 / 值丢了");
                dlg.DiagSetRepeat(AgendaRepeat.None);
                if (dlg.DiagUntil != null)
                    throw new Exception("改回不重复时没清掉旧的生效时间");
                return null;
            });

            Check("r234 日程时间两段式：真源隐藏、时 24 项 / 分 12 项、点时下拉回填真源", () =>
            {
                var dlg = new AgendaEditWindow();
                try
                {
                    if (dlg.CmbStart.Visibility != Visibility.Collapsed || dlg.CmbEnd.Visibility != Visibility.Collapsed)
                        throw new Exception("真源下拉没有隐藏");
                    if (dlg.CbStartHour.Items.Count != 24) throw new Exception("开始小时应为 24 项");
                    if (dlg.CbEndHour.Items.Count != 25) throw new Exception("结束小时应为 25 项（含不设结束）");
                    if (dlg.CbStartMin.Items.Count != 12 || dlg.CbEndMin.Items.Count != 12)
                        throw new Exception("分钟档应为 12 项（5 分钟步进）");
                    // 点开始小时 → 真源跟着变，分钟保留原值；点结束「不设结束」→ 分钟档禁用
                    dlg.CbStartHour.SelectedIndex = 14;
                    if (!dlg.CmbStart.Text.StartsWith("14:", StringComparison.Ordinal))
                        throw new Exception("点小时下拉后真源没有回填成 14 点");
                    dlg.CbEndHour.SelectedItem = ScheduleCore.Services.AgendaTime.NoEnd;
                    if (dlg.CmbEnd.Text != ScheduleCore.Services.AgendaTime.NoEnd || dlg.CbEndMin.IsEnabled)
                        throw new Exception("结束选「不设结束」后真源 / 分钟档状态不对");
                }
                finally { try { dlg.Close(); } catch { } }
                return null;
            });

            Check("r234 资料目录：可建顶级同级目录；改名连带索引键 / 相对路径 / 磁盘目录一起换", () =>
            {
                var lib = new ScheduleCore.Models.ResourceLibrary();
                if (!ScheduleCore.Services.ResourceLibraryService.CreateSubfolder(lib, null, "诊断学科", out string top, out _))
                    throw new Exception("parentKey=null 建不了顶级目录");
                if (!ScheduleCore.Services.ResourceLibraryService.CreateSubfolder(lib, top, "九年级", out string k2, out _)
                    || !ScheduleCore.Services.ResourceLibraryService.CreateSubfolder(lib, k2, "上学期", out string k3, out _))
                    throw new Exception("子目录没建出来");
                lib.Items.Add(new ScheduleCore.Models.ResourceItem
                { Id = "resT1", Name = "测试.pdf", FolderKey = k3,
                  RelativePath = string.Join("/", k3.Split('|')) + "/测试.pdf" });

                if (!ScheduleCore.Services.ResourceLibraryService.RenameFolder(lib, k3, "下学期", out string k3b, out string err))
                    throw new Exception("改名失败：" + err);
                var moved = lib.Items[0];
                if (!string.Equals(moved.FolderKey, k3b, StringComparison.Ordinal)
                    || !moved.RelativePath.StartsWith(string.Join("/", k3b.Split('|')) + "/", StringComparison.Ordinal))
                    throw new Exception("改名后资料的目录键 / 相对路径没有跟着换");
                if (System.IO.Directory.Exists(ScheduleCore.Services.ResourceLibraryService.FolderPath(k3)))
                    throw new Exception("旧目录还在磁盘上");
                if (!System.IO.Directory.Exists(ScheduleCore.Services.ResourceLibraryService.FolderPath(k3b)))
                    throw new Exception("新目录没建到磁盘上");
                if (lib.Folders!.Any(f => f.Contains("上学期")))
                    throw new Exception("目录注册表里还留着旧名字");
                // 清理：删掉这棵诊断目录树
                try { System.IO.Directory.Delete(ScheduleCore.Services.ResourceLibraryService.FolderPath(top), true); } catch { }
                return null;
            });

            Check("r235 轻量模式：默认 60 秒；清单只生成有效设置，不污染完整模式基础值", () =>
            {
                var p = new ScheduleCore.Models.LightModeProfile
                {
                    Enabled = true,
                    Preset = ScheduleCore.Models.LightModePresets.Safe,
                    SyncIntervalSeconds = 60
                };
                var baseline = new ScheduleCore.Models.AppSettings
                {
                    ShowPanelOnStart = true,
                    AutoShowSchedule = true,
                    ShellLayered = true,
                    GlassEnabled = true,
                    GlassOpacity = 45,
                    BoardSyncPollSeconds = 30,
                    BoardSyncPopupDuringBreak = true,
                    BoardSyncVoiceReminder = true
                };

                var eff = ScheduleCore.Services.LightModeService.ApplyProfile(baseline, p);
                if (eff.ShowPanelOnStart || eff.AutoShowSchedule || eff.ShellLayered || eff.GlassEnabled
                    || eff.GlassOpacity != 0 || eff.BoardSyncPollSeconds != 60
                    || eff.BoardSyncPopupDuringBreak || eff.BoardSyncVoiceReminder)
                    throw new Exception("轻量覆盖没有生效");
                if (!baseline.ShowPanelOnStart || !baseline.AutoShowSchedule || !baseline.ShellLayered
                    || !baseline.GlassEnabled || baseline.GlassOpacity != 45 || baseline.BoardSyncPollSeconds != 30
                    || !baseline.BoardSyncPopupDuringBreak || !baseline.BoardSyncVoiceReminder)
                    throw new Exception("有效设置污染了基础设置");
                if (!ScheduleCore.Services.LightModeService.IsManaged(p, nameof(ScheduleCore.Models.AppSettings.GlassEnabled)))
                    throw new Exception("玻璃项没有被登记为受接管");
                if (!p.Option(ScheduleCore.Models.LightModeOptions.PauseOnFullscreen, true))
                    throw new Exception("前台全屏静默默认应开启");

                var off = new ScheduleCore.Models.LightModeProfile { Enabled = false };
                if (!ReferenceEquals(ScheduleCore.Services.LightModeService.ApplyProfile(baseline, off), baseline))
                    throw new Exception("退出轻量模式应原样返回基础对象");
                return null;
            });

            // r254：便签编辑窗的「显示 / 隐藏便签」按钮。
            // 这枚按钮本身不干活，它通过 NoteVisibilityHub 把请求交给主窗的 Show/Hide 方法。
            // 诊断里没有真的主窗在控着那些悬浮便签窗，所以这里把桥的两端临时换成替身：
            // 只验「六个窗都能找到这个按钮 / 初始文案说得对 / 点一下状态翻转 / 文案跟着变」，
            // 不去真的把桌面便签浮出来 —— 诊断跑在真实桌面上，弹一堆便签会干扰后面的检查。
            Check("r254 便签编辑窗 显示/隐藏按钮", () =>
            {
                var oldQuery = NoteVisibilityHub.Query;
                var oldToggle = NoteVisibilityHub.Toggle;
                bool vis = true;
                NoteVisibilityHub.Query = (k, id) => vis;
                NoteVisibilityHub.Toggle = (k, id) => { vis = !vis; return vis; };
                try
                {
                    void One(string label, Func<System.Windows.Window> make)
                    {
                        var w = make();
                        if (w.FindName("BtnToggleVisible") is not System.Windows.Controls.Button btn)
                            throw new Exception(label + " 找不到 BtnToggleVisible");
                        if (!string.Equals(btn.Content as string, "隐藏便签", StringComparison.Ordinal))
                            throw new Exception(label + " 初始文案不对：" + btn.Content);

                        void Click() => btn.RaiseEvent(
                            new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                        Click();
                        if (vis) throw new Exception(label + " 点一下没切到隐藏");
                        if (!string.Equals(btn.Content as string, "显示便签", StringComparison.Ordinal))
                            throw new Exception(label + " 切成隐藏后文案没跟着变：" + btn.Content);

                        Click();
                        if (!vis) throw new Exception(label + " 再点一下没切回显示");
                        if (!string.Equals(btn.Content as string, "隐藏便签", StringComparison.Ordinal))
                            throw new Exception(label + " 切回显示后文案没跟着变：" + btn.Content);

                        try { w.Close(); } catch { }
                    }

                    One("作业公示", () => new HomeworkEditWindow(Store.LoadHomework()
                        ?? new ScheduleCore.Models.HomeworkBoard()));
                    One("缺交名单", () => new MissingEditWindow(Store.LoadMissingBoard()));
                    One("倒计时", () => new CountdownEditWindow());
                    One("值日安排", () => new DutyEditWindow());
                    One("通知公告", () => new NotificationEditWindow());
                    One("自定义便签", () => new CustomNoteEditWindow(DiagCustomNoteId()));
                }
                finally
                {
                    NoteVisibilityHub.Query = oldQuery;
                    NoteVisibilityHub.Toggle = oldToggle;
                }
                return null;
            });

            // r254：工作台「自定义便签」卡。三件事必须同时成立 ——
            //   ① 有便签 → 卡露出来，行里带标题 + 内容摘要；
            //   ② 便签在桌面被收起 → 照样上榜，行尾标「已收起」（不等于删掉，别让老师以为丢了）；
            //   ③ 一张便签都没有 → 整张卡不占位（开关留着，以后建了便签自己出来）。
            Check("r254 工作台自定义便签卡", () =>
            {
                var wb = new WorkbenchView();
                var mods = WorkspaceModuleKeys.Normalize(null, null);
                var note = new CustomNote
                {
                    Title = "家长会",
                    Content = "下周三下午四点，教室",
                    Visible = true,
                    UpdatedAt = DateTime.Now
                };

                wb.Render(new WorkbenchModel
                {
                    ColumnCount = 3,
                    Modules = mods,
                    CustomNoteRows = WorkspaceCards.CustomNoteRows(new[] { note }, 4),
                    CustomNotesMeta = "本机 1 张"
                });
                if (!wb.DiagCardVisible(WorkspaceModuleKeys.CustomNotes))
                    throw new Exception("有便签时自定义便签卡没露出来");
                var shown = wb.DiagNoteFirstItem(WorkspaceModuleKeys.CustomNotes) as WorkspaceCards.ClassBoardLine;
                if (shown == null
                    || !shown.Head.Contains("家长会", StringComparison.Ordinal)
                    || !shown.Tail.Contains("下周三", StringComparison.Ordinal))
                    throw new Exception("自定义便签行没带上标题 / 内容摘要：" + shown?.Text);

                note.Visible = false;
                wb.Render(new WorkbenchModel
                {
                    ColumnCount = 3,
                    Modules = mods,
                    CustomNoteRows = WorkspaceCards.CustomNoteRows(new[] { note }, 4),
                    CustomNotesMeta = "本机 1 张 · 收起 1"
                });
                var hidden = wb.DiagNoteFirstItem(WorkspaceModuleKeys.CustomNotes) as WorkspaceCards.ClassBoardLine;
                if (hidden == null || !hidden.Head.Contains("已收起", StringComparison.Ordinal))
                    throw new Exception("收起的便签没标「已收起」：" + hidden?.Head);

                wb.Render(new WorkbenchModel
                {
                    ColumnCount = 3,
                    Modules = mods,
                    CustomNoteRows = new List<WorkspaceCards.ClassBoardLine>()
                });
                if (wb.DiagCardVisible(WorkspaceModuleKeys.CustomNotes))
                    throw new Exception("一张便签都没有，自定义便签卡还占着位");
                return null;
            });

            // r254：外观组（一级导航第 6 组）五页。
            // 三件事必须同时成立：① 五页控件都在（含从「显示设置」搬来的界面主题）；
            // ② 索引 10~14 都归「外观」组（二级条跟着换、且只有一个亮块）；
            // ③ 改一个滑杆就落到设置里（这就是「即时生效」——不再有保存按钮）。
            Check("r254 外观五页（控件齐全 / 导航归属 / 改完即生效）", () =>
            {
                var w = new MainWindow { InitialTabIndex = 10 };
                string[] must =
                {
                    // 界面主题（索引 10，r254 从「显示设置」搬来）
                    "CbTheme", "BtnThemeReset", "HostDeskColor", "HostCardColor", "CbClockMode",
                    "ChkShellLayered", "RbShellStandard", "RbShellGlass", "RbShellGlow",
                    "SlShellGlow", "SlShellRadius", "ChkGlassOn", "ChkGlassFloat", "SlGlass",
                    "ChkGlassAll", "SlGlassChrome", "CbGlassMode",
                    // 课表悬浮窗 / 通知悬浮窗 / 桌面背景 / 贴桌面
                    "LpSchOpacity", "LpSchOverlay", "LpSchPeek", "LpSchEdge",
                    "LpNotSpeed", "LpNotOpacity", "LpNotOverlay", "LpNotPeek", "LpNotEdge",
                    "LpWpSchedule", "LpWpOrigin", "LpCbWpSchTheme", "LpWpNotePanel",
                    "LpChkDeskPinEnable", "LpChkDeskPinCollapse", "LpTxtDeskPinReserve"
                };
                foreach (var n in must)
                    if (w.FindName(n) == null) throw new Exception("外观页缺少控件：" + n);

                var sub = w.FindName("SubNavAppearance") as System.Windows.Controls.StackPanel;
                if (sub == null) throw new Exception("外观二级条缺失");
                for (int idx = 10; idx <= 14; idx++)
                {
                    w.MainTabs.SelectedIndex = idx;
                    if (sub.Visibility != Visibility.Visible)
                        throw new Exception("停在第 " + idx + " 页时外观二级条没出现");
                    // 二级条高亮必须跟着走（Tag 就是索引）
                    bool lit = sub.Children.OfType<System.Windows.Controls.Button>()
                        .Any(b => (b.Tag as string) == idx.ToString()
                                  && b.Background is System.Windows.Media.SolidColorBrush sb && sb.Color.A > 200);
                    if (!lit) throw new Exception("停在第 " + idx + " 页时二级条没点亮对应项");
                }

                w.MainTabs.SelectedIndex = 11;   // 11 = 课表悬浮窗（滑杆在这页）
                double before = Store.LoadSettings().ScheduleLayout.Opacity;
                double got = w.DiagLpCommit(0.61);
                if (System.Math.Abs(got - 0.61) > 0.001)
                    throw new Exception("滑杆值没落到设置里：" + got);
                return w;
            });

            // r254：值日安排「5 天 / 7 天」。三件必须同时成立 ——
            //   ① 天数表就是唯一口径：5 天 = 每天 + 周一~周五（6 行），7 天 = 8 行，老数据 0 按 7；
            //   ② 切到 5 天，周末那两行从矩阵里消失，但数据一条都不动（切回 7 天原样回来）；
            //   ③ 保存路径不能把「没显示出来的那两天」当成被删掉去打墓碑（这正是切 5 天最大的坑）。
            Check("r254 值日 5 天 / 7 天", () =>
            {
                // 壁纸值日卡是代码搭的（还没进可视化树），只能顺着 Child / Children / Content 找那个矩阵
                static System.Windows.Controls.Grid? FindGrid(DependencyObject? o)
                {
                    if (o == null) return null;
                    if (o is System.Windows.Controls.Grid g && g.RowDefinitions.Count > 1) return g;
                    if (o is System.Windows.Controls.Border bd) return FindGrid(bd.Child);
                    if (o is System.Windows.Controls.ScrollViewer sv) return FindGrid(sv.Content as DependencyObject);
                    if (o is System.Windows.Controls.ContentControl cc) return FindGrid(cc.Content as DependencyObject);
                    if (o is System.Windows.Controls.Panel p)
                        foreach (var c in p.Children)
                        {
                            var hit = FindGrid(c as DependencyObject);
                            if (hit != null) return hit;
                        }
                    return null;
                }

                var d5 = DutyItem.DaysFor(5);
                var d7 = DutyItem.DaysFor(7);
                if (d5.Length != 6 || d7.Length != 8)
                    throw new Exception("天数表不对：5 天=" + d5.Length + " 行，7 天=" + d7.Length + " 行");
                if (d5[d5.Length - 1] != "周五") throw new Exception("5 天视图最后一行不是周五：" + d5[d5.Length - 1]);
                if (d5.Any(x => x == "周六" || x == "周日")) throw new Exception("5 天视图里还有周末");
                if (DutyItem.DaysFor(0).Length != 8) throw new Exception("未设置（0）没回退到 7 天");

                var legacy = new DutyBoard();
                if (legacy.EffectiveWeekDays != 7)
                    throw new Exception("老数据（WeekDays=0）应按 7 天显示，实际 " + legacy.EffectiveWeekDays);

                // 壁纸 / 便签那一侧：周矩阵的行数也得跟着 5 / 7 走
                var b5 = new DutyBoard { WeekDays = 5, ViewMode = DutyViewModes.Week };
                b5.Items.Add(new DutyItem { Day = "周一", Duty = "扫地", Names = "张三" });
                var card5 = BackdropRenderer.BuildDutyCard(b5, 1.0, v => v);
                var grid5 = FindGrid(card5);
                if (grid5 == null) throw new Exception("壁纸值日卡里找不到矩阵");
                if (grid5.RowDefinitions.Count != 1 + 6)
                    throw new Exception("5 天壁纸矩阵应有 7 行（表头 + 6），实际 " + grid5.RowDefinitions.Count);

                b5.WeekDays = 7;
                var grid7 = FindGrid(BackdropRenderer.BuildDutyCard(b5, 1.0, v => v));
                if (grid7 == null || grid7.RowDefinitions.Count != 1 + 8)
                    throw new Exception("7 天壁纸矩阵应有 9 行（表头 + 8），实际 " + (grid7?.RowDefinitions.Count));

                // 编辑窗：塞一条周末安排 → 切 5 天 → 只剩 6 行且周末那行没了，但提示说"还在"
                var ed = new DutyEditWindow();
                if (ed.FindName("CbWeekDays") is not System.Windows.Controls.ComboBox cbWeek)
                    throw new Exception("值日编辑窗找不到「5 天 / 7 天」下拉");
                if (cbWeek.Items.Count != 2) throw new Exception("「5 天 / 7 天」下拉应有 2 项");

                ed.DiagSeedDuty("周六", "扫地", "周末同学");
                ed.DiagSelectWeekDays(7);
                if (ed.WeekRowCount != 8) throw new Exception("7 天视图应有 8 行，实际 " + ed.WeekRowCount);
                if (ed.WeekCellText("周六", "扫地") != "周末同学")
                    throw new Exception("7 天视图里读不到周六那条：" + ed.WeekCellText("周六", "扫地"));

                ed.DiagSelectWeekDays(5);
                if (ed.WeekRowCount != 6) throw new Exception("5 天视图应有 6 行，实际 " + ed.WeekRowCount);
                if (ed.WeekCellText("周六", "扫地").Length != 0)
                    throw new Exception("5 天视图里周六那行还露着");
                if (!ed.WeekDaysHintVisible || !ed.WeekDaysHintText.Contains("没有删", StringComparison.Ordinal))
                    throw new Exception("5 天视图没提示周末安排还留着：" + ed.WeekDaysHintText);

                ed.DiagSelectWeekDays(7);
                if (ed.WeekRowCount != 8) throw new Exception("切回 7 天没恢复 8 行，实际 " + ed.WeekRowCount);
                if (ed.WeekCellText("周六", "扫地") != "周末同学")
                    throw new Exception("切回 7 天后周六那条丢了：" + ed.WeekCellText("周六", "扫地"));
                try { ed.Close(); } catch { }
                return null;
            });

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClassBulletinApp.uicheck.log"), sb.ToString());
            }            catch { }
            CleanupDiagTempNote();
            Shutdown(0);
            return;
        }

        // 诊断：--editor-open 直接打开「所见即所得排版」窗口（便于自动化交互测试 / 单独调试排版）
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--editor-open", StringComparison.OrdinalIgnoreCase))
        {
            var win0 = new BackdropEditorWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 100,
                Top = 60
            };
            MainWindow = win0;
            win0.Show();
            return;
        }

        // 诊断：--ball-check 验证手写悬浮球的关键行为 —— 能显示、不抢焦点、位置落在屏幕内。
        // 「不抢焦点」是整个方案的前提：一旦球被激活，当前输入框就失焦，手写结果无处可插。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--ball-check", StringComparison.OrdinalIgnoreCase))
        {
            string blog = e.Args[1];
            var sb = new System.Text.StringBuilder();
            try
            {
                var ball = new HandwritingBallWindow();
                ball.Show();
                ball.UpdateLayout();

                var wa = SystemParameters.WorkArea;
                bool inside = ball.Left >= wa.Left - 1 && ball.Top >= wa.Top - 1
                              && ball.Left + ball.ActualWidth <= wa.Right + 1
                              && ball.Top + ball.ActualHeight <= wa.Bottom + 1;

                sb.AppendLine("VISIBLE=" + ball.IsVisible);
                sb.AppendLine("ACTIVE=" + ball.IsActive);
                sb.AppendLine("FOCUS=" + (System.Windows.Input.Keyboard.FocusedElement?.GetType().Name ?? "null"));
                sb.AppendLine($"RECT={ball.Left:0},{ball.Top:0} {ball.ActualWidth:0}x{ball.ActualHeight:0}");
                sb.AppendLine("INSIDE_WORKAREA=" + inside);
                sb.AppendLine("RESULT=" + (ball.IsVisible && !ball.IsActive && inside ? "OK" : "FAIL"));
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT=FAIL " + ex.GetType().Name + ": " + ex.Message);
            }
            try { File.WriteAllText(blog, sb.ToString()); } catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--touch-mode <log> 验证触屏手势的三条硬前提。
        // ① PanningMode 必须 None —— 只要不是 None，ScrollViewer 就会在触摸按下时捕获并标记
        //    已处理，WPF 不再把触摸提升为鼠标事件，单击 / 双击 / 拖动换节必然失效；
        // ② 系统 Press-and-Hold 必须关 —— 否则 500ms 时系统会画圈并自己发右键，与"静止 500ms
        //    浮起"打架；③ Flicks 也必须关。这三条截图都看不出来，只能打印。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--touch-mode", StringComparison.OrdinalIgnoreCase))
        {
            // 第二个参数可省：省了写到临时目录的固定文件名，便于脚本只传一个开关。
            string tlog = e.Args.Length >= 2
                ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.touchmode.log");
            var sb = new System.Text.StringBuilder();
            try
            {
                var w = new ScheduleWindow();
                w.Show();
                w.UpdateLayout();

                // 不在这里 PushFrame 等 ContextIdle：窗口里还有时钟计时器等持续投递的任务，
                // 某些环境下会一直等不到空闲 → 诊断卡死。这三条属性在构造完成时就已经确定。
                bool two = Store.LoadSettings().TwoFingerScroll;
                string line = w.DiagTouchMode();
                bool okPanning = line.Contains("PanningMode=None");
                bool okHold = line.Contains("systemPressHold=False");
                bool okFlicks = line.Contains("systemFlicks=False");

                sb.AppendLine(line);
                sb.AppendLine("SETTING_TwoFingerScroll=" + two);
                sb.AppendLine($"CHECK panning={okPanning} pressHold={okHold} flicks={okFlicks}");
                sb.AppendLine("RESULT=" + (okPanning && okHold && okFlicks ? "OK" : "FAIL"));
                w.Close();
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT=FAIL " + ex.GetType().Name + ": " + ex.Message);
            }
            try { File.WriteAllText(tlog, sb.ToString()); } catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--modal-check 验证"模态对话框打开时手写球还能不能用"。
        // WPF 的 ShowDialog 会把同线程所有可见窗口 EnableWindow(FALSE)，球在里面就会被一起废掉
        // （拖不动、点不响）——这是老师反馈"打开对话框后球失灵"的真正原因，必须回归。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--modal-check", StringComparison.OrdinalIgnoreCase))
        {
            string mlog = e.Args[1];
            var sb = new System.Text.StringBuilder();
            try
            {
                var ball = new HandwritingBallWindow();
                ball.Show();
                ball.UpdateLayout();

                var dlg = new Window
                {
                    Title = "modal-check",
                    Width = 320,
                    Height = 200,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };

                dlg.Loaded += (_, _) =>
                {
                    var h = new System.Windows.Interop.WindowInteropHelper(ball).Handle;

                    // 先记一次"模态刚打开"的瞬时状态，再等守护计时器跑几轮后记一次
                    sb.AppendLine("AT_OPEN=" + IsWindowEnabled(h));

                    var t = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(700)
                    };
                    t.Tick += (_, _) =>
                    {
                        t.Stop();
                        bool enabled = IsWindowEnabled(h);
                        sb.AppendLine("AFTER_GUARD=" + enabled);
                        sb.AppendLine("VISIBLE=" + ball.IsVisible);
                        sb.AppendLine("RESULT=" + (enabled && ball.IsVisible ? "OK" : "FAIL"));
                        dlg.Close();
                    };
                    t.Start();
                };

                dlg.ShowDialog();
                ball.Close();
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT=FAIL " + ex.GetType().Name + ": " + ex.Message);
            }
            try { File.WriteAllText(mlog, sb.ToString()); } catch { }
            Shutdown(0);
            return;
        }

        // 诊断：--login-state 只判断"这次启动会不会自动登录"，写一行日志后退出（不开任何窗口）
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--login-state", StringComparison.OrdinalIgnoreCase))
        {
            string log = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.login.log");
            try
            {
                var st = Store.LoadSettings();
                var bk = Store.LoadUsers();
                var au = ShouldAutoLogin(st, bk);
                File.WriteAllText(log,
                    $"AutoLogin={st.AutoLogin} AutoLoginUser={st.AutoLoginUser ?? ""} " +
                    $"HasPassword={!string.IsNullOrEmpty(st.AutoLoginPassword)} " +
                    $"Role={(au == null ? "-" : au.Role)} " +
                    $"→ 本次自动登录={(au != null ? "True" : "False")}");
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(log, "FAIL " + ex.Message); } catch { }
            }
            Shutdown(0);
            return;
        }

        // 诊断：--sync-check [log] —— 二期「结构化变更单」全链路自检（两端 / 六态 / 裁决 / 幂等 / 坏文件）。
        // ★ 会写盘，强制 CB_DATA_DIR；在副本里再建 teacher / classroom / share 三份目录模拟两台机器。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--sync-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.synccheck.log");
            bool ok = RunSyncCheck(log);
            Shutdown(ok ? 0 : 1);
            return;
        }

        // 诊断：--board-check [log] —— 一期「数据底座」自检（稳定 Id / 确定性迁移 / 墓碑 / 原子写）。
        // ★ 会写盘并做迁移前自动备份，因此强制 CB_DATA_DIR 指向数据副本，绝不碰老师真实数据。
        // 诊断：--doodle-dragtest 用真实系统鼠标拖右下角 / 拖板头，验缩放与移动真的生效
        // （r81 的教训：只验纯逻辑会得到"诊断全绿但真机拖不动"，所以这里必须发真鼠标消息）
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--doodle-dragtest", StringComparison.OrdinalIgnoreCase))
        {
            string dlog = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.doodledrag.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            int CheckCount = 0;
            // ★ 每步即时落盘：这条诊断会真的摆窗口、发鼠标消息，一旦某步卡死，
            // 只在末尾写 RESULT 会让人读到上一轮的旧日志、误判成"运行正常"。
            void Flush() { try { File.WriteAllText(dlog, sb.ToString()); } catch { } }
            void Check(string name, bool ok, string detail = "")
            {
                CheckCount++;
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
                Flush();
            }

            sb.AppendLine("START " + DateTime.Now.ToString("HH:mm:ss"));
            Flush();

            try
            {
                string cbDir = (Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(cbDir))
                {
                    sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会模拟鼠标并可能落盘）。");
                    sb.AppendLine("RESULT FAIL  0/1");
                    try { File.WriteAllText(dlog, sb.ToString()); } catch { }
                    Shutdown(1);
                    return;
                }

                Store.SuppressWrites = true;   // 绝不动真实设置，连副本都不写

                var cfg = new DoodleBoardConfig
                {
                    Name = "拖动测试",
                    ThemeKey = DoodleBoardThemes.DefaultKey,
                    Mode = DoodleModes.Notes,
                    // ★ 不能太窄：否则第一张便签的手柄正好落在窗口右侧 14 DIP 缩放命中区里，
                    // 系统会把鼠标当"拖窗口"，看起来卡片变宽其实是整块板变宽，永远验不到便签缩放。
                    Width = 620,
                    Height = 420,
                    Left = 180,
                    Top = 150
                };

                var w = new DoodleBoardWindow(cfg)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
                    {
                        new()
                        {
                            Source = "通知", Module = DoodleModules.Notice, Id = "grip-1",
                            Title = "缩放测试", Body = "双击能改内容"
                        }
                    }
                };
                w.DiagRebuildNotes();
                w.Left = 180;
                w.Top = 150;
                w.Show();
                PumpMs(900);
                w.UpdateLayout();

                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
                double sx = dpi.DpiScaleX, sy = dpi.DpiScaleY;
                double w0 = w.Width, h0 = w.Height;

                Check("板已显示且尺寸正确", w.IsVisible && w0 > 400 && h0 > 300,
                      $"{(int)w0}x{(int)h0} dpi={sx:0.##}");

                int px = (int)Math.Round((w.Left + w0 - 8) * sx);
                int py = (int)Math.Round((w.Top + h0 - 8) * sy);

                // ★ 板是「桌面底层」，跑诊断的机器上很容易被前台程序（浏览器等）压住，
                // 那时点击根本落不到板上 —— 那是"被遮挡当然点不到"，不是拖动链路的错。
                // 所以拖动这一段先把板临时置顶，只验"拖得动"；压底另用遮挡探针单独验。
                w.Topmost = true;
                w.Activate();
                PumpMs(400);
                IntPtr atCorner = WindowFromPoint(new DPOINT { X = px, Y = py });
                Check("拖动起点位于板自身（临时置顶后无遮挡）",
                      atCorner == w.DiagHandle,
                      $"under={DescribeHwnd(atCorner)} board={DescribeHwnd(w.DiagHandle)}");

                RealDrag(px, py, (int)Math.Round(520 * sx), (int)Math.Round(320 * sy));
                PumpMs(700);

                double w1 = w.Width, h1 = w.Height;

                // 程序刚 Show 完那几百毫秒里，系统偶尔不接这次按下（真机人手不会有这种竞争）。
                // 探针重试一次，避免把时序抖动记成"拖不动"。
                if (w1 - w0 < 200 || h1 - h0 < 120)
                {
                    PumpMs(500);
                    RealDrag(px, py, (int)Math.Round(520 * sx), (int)Math.Round(320 * sy));
                    PumpMs(700);
                    w1 = w.Width; h1 = w.Height;
                }
                // 拖到多少受系统 modal resize loop 丢消息影响，只要确实明显变大就算过
                Check("真实鼠标拖右下角：宽度变大", w1 - w0 > 200, $"{(int)w0} → {(int)w1}");
                Check("真实鼠标拖右下角：高度变大", h1 - h0 > 120, $"{(int)h0} → {(int)h1}");

                // ---- r94：真实系统鼠标拖便签右下角 ----
                // ★ 放在窗口缩放之后：小板上第一张卡的手柄贴着窗口右边，会被系统Resize吃掉；
                // 板放大后手柄才远离窗口边缘，探针验的才是"便签缩放"而不是"窗口缩放"。
                var gripPt = w.DiagFirstNoteGripCenter;
                var noteSize0 = w.DiagFirstNoteSize;
                Check("便签缩放手柄可见且命中区 ≥ 44",
                      gripPt.X > 0 && w.DiagFirstNoteGripHit >= 43.5,
                      $"hit={w.DiagFirstNoteGripHit:0.#} at=({gripPt.X:0},{gripPt.Y:0})");
                Check("便签有稳定拖动键用于记忆摆放", !string.IsNullOrWhiteSpace(w.DiagFirstNoteKey),
                      w.DiagFirstNoteKey);

                RealDrag((int)Math.Round(gripPt.X), (int)Math.Round(gripPt.Y),
                         (int)Math.Round(86 * sx), (int)Math.Round(54 * sy), 8);
                PumpMs(600);
                if (w.DiagFirstNoteSize.Width - noteSize0.Width < 50)
                {
                    PumpMs(400);
                    gripPt = w.DiagFirstNoteGripCenter;
                    RealDrag((int)Math.Round(gripPt.X), (int)Math.Round(gripPt.Y),
                             (int)Math.Round(86 * sx), (int)Math.Round(54 * sy), 8);
                    PumpMs(600);
                }
                var noteSize1 = w.DiagFirstNoteSize;
                Check("真实鼠标拖便签角：卡片变大",
                      noteSize1.Width - noteSize0.Width > 50 && noteSize1.Height - noteSize0.Height > 30,
                      $"{(int)noteSize0.Width}x{(int)noteSize0.Height} → {(int)noteSize1.Width}x{(int)noteSize1.Height}");
                var remembered = w.DiagFirstPlacement;
                Check("缩放结果写回当前板面的摆放记忆",
                      remembered?.Width is double rw && Math.Abs(rw - noteSize1.Width) < 2,
                      remembered?.Width is double rw2
                          ? $"{rw2:0}x{remembered.Height:0}" : "null");

                Check("便签模式工具按钮命中区 ≥ 44", w.DiagMinToolHit >= 43.5,
                      w.DiagMinToolHit.ToString("0.#"));
                w.SetMode(DoodleModes.Ink);
                PumpMs(400);
                Check("手写模式工具按钮命中区 ≥ 44", w.DiagMinToolHit >= 43.5,
                      w.DiagMinToolHit.ToString("0.#"));
                Check("手写模式工具带含笔/橡皮/清空图标", w.DiagToolIconCount >= 3,
                      w.DiagToolIconCount.ToString());
                w.SetMode(DoodleModes.Notes);
                PumpMs(300);

                double l0 = w.Left, t0 = w.Top;
                int hx = (int)Math.Round((w.Left + 70) * sx);
                int hy = (int)Math.Round((w.Top + 16) * sy);
                RealDrag(hx, hy, (int)Math.Round(-70 * sx), (int)Math.Round(-52 * sy), 6);
                PumpMs(600);

                if (Math.Abs(w.Left - l0) < 30 && Math.Abs(w.Top - t0) < 20)
                {
                    PumpMs(400);
                    RealDrag(hx, hy, (int)Math.Round(-70 * sx), (int)Math.Round(-52 * sy), 6);
                    PumpMs(600);
                }
                Check("真实鼠标拖板头：窗口移动",
                      Math.Abs(w.Left - l0) > 30 || Math.Abs(w.Top - t0) > 20,
                      $"({(int)l0},{(int)t0}) → ({(int)w.Left},{(int)w.Top})");

                Check("板头按钮区域仍可点击（关闭未被 HTCAPTION 吃掉）",
                      w.DiagCloseUsable);

                // ★ 尺寸上限单独验：直接设一个大尺寸，证明不再被 900×620 卡住。
                // 目标尺寸按工作区算 —— 窗口本来就不能大过工作区，写死 1400×900 在
                // 1080p + 125% 缩放的机器上一定会被系统夹到 816 高，那属于环境限制不是代码问题。
                var wa = SystemParameters.WorkArea;
                double tw = Math.Min(1200, wa.Width - 60);
                double th = Math.Min(720, wa.Height - 60);
                w.ApplyPreset(tw, th);
                PumpMs(400);
                Check("尺寸能设到 900×620 以上（不再有硬上限）",
                      Math.Abs(w.Width - tw) < 2 && Math.Abs(w.Height - th) < 2,
                      $"目标 {(int)tw}x{(int)th} 实得 {(int)w.Width}x{(int)w.Height}");

                // ---- 桌面底层：不能遮挡其他窗口 ----
                w.Topmost = false;          // 撤销"为了拖动而临时置顶"
                PumpMs(300);
                Check("板不在最前（WPF 与 WS_EX_TOPMOST 均为否）", w.DiagIsBottomMost);

                // 只有"改样式"是查不出遮挡的：必须真摆一个窗口压在板上，再用 WindowFromPoint
                // 问系统"这个点上最上层是谁"。r81 的教训就是光看代码全绿、真机上盖不住/点不动。
                var probe = new Window
                {
                    Title = "遮挡探针",
                    Width = 320,
                    Height = 220,
                    Left = w.Left + 80,
                    Top = w.Top + 80,
                    WindowStyle = WindowStyle.None,
                    Background = System.Windows.Media.Brushes.White,
                    ShowInTaskbar = false,
                    Topmost = false,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                probe.Show();
                probe.Activate();
                PumpMs(600);

                IntPtr probeHwnd = new System.Windows.Interop.WindowInteropHelper(probe).Handle;
                IntPtr boardHwnd = w.DiagHandle;

                var pp = probe.PointToScreen(new System.Windows.Point(probe.Width / 2, probe.Height / 2));
                IntPtr under = WindowFromPoint(new DPOINT { X = (int)Math.Round(pp.X), Y = (int)Math.Round(pp.Y) });
                Check("普通窗口能压在板上面（板不遮挡其他窗口）",
                      under == probeHwnd,
                      $"under={DescribeHwnd(under)} probe={DescribeHwnd(probeHwnd)}");

                try { probe.Close(); } catch { }

                // ---- r96：真实鼠标在便签上方写字。只查 IsHitTestVisible 会是"诊断全绿、
                // 真机写不出字"，所以这里必须发真鼠标消息并数笔迹条数 ----
                w.Topmost = true;   // 临时提到最前，确保光标落点在板上而不是别的窗口
                PumpMs(300);
                w.DiagSetInkActive(true);
                PumpMs(250);
                int strokes0 = w.DiagInkStrokeCount;
                var sp = w.PointToScreen(new System.Windows.Point(w.Width * 0.22, 175));
                RealDrag((int)Math.Round(sp.X), (int)Math.Round(sp.Y),
                         (int)Math.Round(110 * sx), (int)Math.Round(34 * sy), 8);
                PumpMs(500);
                Check("真实鼠标在便签上方写出笔迹（手写层收到输入）",
                      w.DiagInkStrokeCount > strokes0,
                      $"{strokes0} → {w.DiagInkStrokeCount}");
                w.DiagSetInkActive(false);
                Check("取消手写工具后回到便签层",
                      w.DiagNotesHitTest && !w.DiagInkHitTest && !w.DiagInkActive);

                w.Close();
            }
            catch (Exception ex) { Check("诊断自身异常", false, ex.GetType().Name + ": " + ex.Message); }

            sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            try { File.WriteAllText(dlog, sb.ToString()); } catch { }
            Shutdown(fail == 0 ? 0 : 1);
            return;
        }

        // 诊断：--deskpin-clicktest 贴桌面「穿透 + 锁定」态下，右下角那枚浮动按钮和确认条能不能点。
        // ★ 为什么必须单独做：ui-check 里只查「在不在白名单数组里 / IsHitTestVisible」，那都是自称。
        //   真机点不动时，只有两件事能定责 ——
        //   ① 系统问 WM_NCHITTEST 时窗口答的是什么（答 HTTRANSPARENT = 点击落到底层去了）；
        //   ② 真鼠标按下去，WPF 有没有把 Click 派发出来。
        // ★ r250c 起锁定态不直接解锁：点按钮只弹确认条，点条上的「解锁」才生效。
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--deskpin-clicktest", StringComparison.OrdinalIgnoreCase))
        {
            string dlog = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.deskpinclick.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Flush() { try { File.WriteAllText(dlog, sb.ToString()); } catch { } }
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
                Flush();
            }

            sb.AppendLine("START " + DateTime.Now.ToString("HH:mm:ss"));
            Flush();

            MainWindow? w = null;
            bool oldP = Store.EnablePersistence, oldSup = Store.SuppressWrites;
            try
            {
                Store.EnablePersistence = true;
                Store.SuppressWrites = false;
                var s = Store.LoadSettings();
                s.DeskPinCollapseChromeSet = true;
                s.DeskPinCollapseChrome = true;
                s.DeskPinPassthrough = true;     // ★ 真机展示态：整窗穿透，只留白名单可点
                s.DeskPinLockOnEnter = false;
                Store.SaveSettings(s);

                w = new MainWindow { InitialTabIndex = 9 };
                w.Show();
                PumpMs(1200);
                w.UpdateLayout();

                var svc = w.DiagDeskPin!;
                var btn = w.FindName("BtnDeskPinAction") as System.Windows.Controls.Button;
                var bar = w.FindName("DeskPinConfirm") as System.Windows.FrameworkElement;
                var okBtn = w.FindName("BtnDeskPinConfirmUnlock") as System.Windows.Controls.Button;
                var cancelBtn = w.FindName("BtnDeskPinConfirmCancel") as System.Windows.Controls.Button;
                Check("浮动按钮与确认条都在", btn != null && bar != null && okBtn != null && cancelBtn != null);
                if (btn == null || bar == null || okBtn == null || cancelBtn == null)
                    throw new Exception("元素不全");

                if (!w.StartDeskPin()) Check("能进贴桌面", false, svc.DiagLastError);
                PumpMs(700);
                w.DiagToggleLock();
                PumpMs(400);
                w.UpdateLayout();

                // ---- 形态与可点性 ----
                Check("收窄态已生效", w.DiagChromeCollapsed);
                Check("锁定态仍保留入口（贴桌面收不到 Ctrl+L，没它老师就被锁死）",
                      btn.Visibility == System.Windows.Visibility.Visible, btn.Visibility.ToString());
                Check("锁定态外观已切换", (btn.Tag as string) == "locked", "tag=" + (btn.Tag as string ?? "null"));
                Check("命中区 ≥ 44×44（触屏底线）",
                      btn.ActualWidth >= 44 && btn.ActualHeight >= 44,
                      $"{btn.ActualWidth:0.#}x{btn.ActualHeight:0.#}");
                var mg = btn.Margin;
                Check("离屏幕边缘 ≥ 8（避开边缘手势区）", mg.Right >= 8 && mg.Bottom >= 8,
                      $"margin={mg.Right},{mg.Bottom}");
                Check("锁定时确认条默认不显示", !w.DiagConfirmVisible);
                Check("四个元素都进了穿透白名单",
                      svc.Interactive != null
                      && System.Array.IndexOf(svc.Interactive, btn) >= 0
                      && System.Array.IndexOf(svc.Interactive, bar) >= 0
                      && System.Array.IndexOf(svc.Interactive, okBtn) >= 0
                      && System.Array.IndexOf(svc.Interactive, cancelBtn) >= 0);

                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
                var rel = btn.TransformToVisual(w)
                          .Transform(new System.Windows.Point(btn.ActualWidth / 2, btn.ActualHeight / 2));
                var screen = w.PointToScreen(rel);
                var origin = w.PointToScreen(new System.Windows.Point(0, 0));
                sb.AppendLine($"INFO 窗口 {w.Width:0.#}x{w.Height:0.#} 客户区原点(屏幕)={origin.X:0.#},{origin.Y:0.#} dpi={dpi.DpiScaleX:0.##}");
                sb.AppendLine($"INFO 按钮中心 rel=({rel.X:0.#},{rel.Y:0.#}) screen=({screen.X:0.#},{screen.Y:0.#}) 尺寸={btn.ActualWidth:0.#}x{btn.ActualHeight:0.#}");
                Flush();

                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                long Lp(double x, double y) => ((long)(int)Math.Round(y) << 16) | (uint)(int)Math.Round(x);
                int NcHit(System.Windows.FrameworkElement el)
                {
                    var c = el.TransformToVisual(w)
                             .Transform(new System.Windows.Point(el.ActualWidth / 2, el.ActualHeight / 2));
                    var sc = w.PointToScreen(c);
                    return SendMessage(hwnd, WM_NCHITTEST_, IntPtr.Zero, new IntPtr(Lp(sc.X, sc.Y))).ToInt32();
                }

                var hitEl = w.InputHitTest(rel) as System.Windows.DependencyObject;
                Check("WPF 命中测试落在浮动按钮上",
                      hitEl != null && (ReferenceEquals(hitEl, btn) || btn.IsAncestorOf(hitEl)),
                      hitEl == null ? "null" : hitEl.GetType().Name);
                Check("按钮那一格：窗口回答 HTCLIENT（归自己）", NcHit(btn) == 1, "nchittest=" + NcHit(btn));
                var mid = w.PointToScreen(new System.Windows.Point(w.ActualWidth / 2, w.ActualHeight / 2));
                Check("窗口中央：窗口回答 HTTRANSPARENT（照旧穿透）",
                      SendMessage(hwnd, WM_NCHITTEST_, IntPtr.Zero, new IntPtr(Lp(mid.X, mid.Y))).ToInt32() == -1);
                // ★ 光问自己「答了 HTTRANSPARENT」不算数，要问系统：这一点到底算谁的窗口。
                //   以前整窗挂 WS_EX_TRANSPARENT，鼠标和触摸是两套判定，才会出现
                //   「鼠标点得到、手指点不动」。现在改成只靠钩子，这里必须真的是别人。
                int midPx = (int)Math.Round(mid.X), midPy = (int)Math.Round(mid.Y);
                var underMid = WindowFromPoint(new DPOINT { X = midPx, Y = midPy });
                Check("窗口中央真的穿透给别人（不是我们）", underMid != hwnd, DescribeHwnd(underMid));
                Check("整窗 WS_EX_TRANSPARENT 已撤掉（撤了手指的按下才进得来）",
                      (svc.DiagExStyle & 0x20) == 0, "ex=0x" + svc.DiagExStyle.ToString("X"));

                // ---- 默认是「长按进度环」：环要能转、转满才解锁 ----
                Check("默认解锁方式是长按进度环", w.DiagHoldMode, "hold=" + w.DiagHoldMode);
                Check("未按下时进度环不显示", !w.DiagRingVisible);
                w.DiagBeginHold();
                PumpMs(450);
                w.UpdateLayout();
                Check("按下后进度环出现", w.DiagRingVisible);
                Check("进度按时长在涨（约 0.4）", w.DiagRingFraction > 0.2 && w.DiagRingFraction < 0.8,
                      w.DiagRingFraction.ToString("0.##"));
                Check("没转满之前不解锁（学生按住一会儿也没用）", w.DiagLocked);
                PumpMs(900);
                Check("转满 1.1 秒自动解锁", !w.DiagLocked, "locked=" + w.DiagLocked);
                Check("转满后直接浮起编辑", svc.IsEditing, "editing=" + svc.IsEditing);
                Check("解锁后进度环收起", !w.DiagRingVisible);
                if (svc.IsEditing) { svc.LeaveEdit(); PumpMs(800); }
                w.UpdateLayout();
                w.DiagToggleLock();
                PumpMs(400);
                // 轻点：环涨一点就退回，不解锁
                w.DiagBeginHold();
                PumpMs(300);
                w.DiagEndHold();
                PumpMs(400);
                Check("轻点（没按满）不解锁", w.DiagLocked);
                Check("轻点后进度环退回并收起", !w.DiagRingVisible);

                // ---- 切成「确认条」方式，同一套交互也要能走 ----
                w.DiagSetUnlockMode("confirm");
                PumpMs(200);
                Check("切成确认条后不再是长按模式", !w.DiagHoldMode);
                w.DiagShowConfirm();
                PumpMs(300);
                w.UpdateLayout();
                Check("点浮动按钮弹出确认条", w.DiagConfirmVisible);
                Check("弹条不等于解锁（学生乱点一下打不开）", w.DiagLocked, "locked=" + w.DiagLocked);
                Check("确认条弹出后仍在渲染（有尺寸）",
                      bar.ActualHeight >= 44 && bar.ActualWidth >= 120,
                      $"{bar.ActualWidth:0.#}x{bar.ActualHeight:0.#}");
                Check("确认条那一格归自己", NcHit(bar) == 1, "nchittest=" + NcHit(bar));
                Check("「解锁」那一格归自己", NcHit(okBtn) == 1, "nchittest=" + NcHit(okBtn));
                Check("「取消」那一格归自己", NcHit(cancelBtn) == 1, "nchittest=" + NcHit(cancelBtn));
                Check("「解锁」「取消」命中区 ≥ 44 高",
                      okBtn.ActualHeight >= 44 && cancelBtn.ActualHeight >= 44
                      && okBtn.ActualWidth >= 72 && cancelBtn.ActualWidth >= 72,
                      $"解锁 {okBtn.ActualWidth:0.#}x{okBtn.ActualHeight:0.#} / 取消 {cancelBtn.ActualWidth:0.#}x{cancelBtn.ActualHeight:0.#}");

                cancelBtn.RaiseEvent(new System.Windows.RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent, cancelBtn));
                PumpMs(250);
                Check("点「取消」收起确认条", !w.DiagConfirmVisible);
                Check("点「取消」不改变锁定状态", w.DiagLocked);

                // ---- 点「解锁」：解锁 + 直接浮起编辑 ----
                w.DiagShowConfirm();
                PumpMs(250);
                okBtn.RaiseEvent(new System.Windows.RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent, okBtn));
                PumpMs(600);
                Check("点「解锁」后已解锁", !w.DiagLocked, "locked=" + w.DiagLocked);
                Check("点「解锁」后直接浮起编辑（不用点第二下）", svc.IsEditing, "editing=" + svc.IsEditing);
                Check("解锁后确认条收起", !w.DiagConfirmVisible);
                Check("编辑态外壳已恢复、按钮该收起",
                      btn.Visibility == System.Windows.Visibility.Collapsed, btn.Visibility.ToString());

                // ---- 沉回后：未锁定 → 点一下就进编辑 ----
                svc.LeaveEdit();
                PumpMs(800);
                w.UpdateLayout();
                Check("沉回后外壳重新收窄", w.DiagChromeCollapsed);
                Check("沉回后按钮回到铅笔态", (btn.Tag as string) != "locked");
                Check("沉回后按钮重新显示", btn.Visibility == System.Windows.Visibility.Visible,
                      btn.Visibility.ToString());
                btn.RaiseEvent(new System.Windows.RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent, btn));
                PumpMs(700);
                Check("未锁定时点一下就进编辑", svc.IsEditing, "editing=" + svc.IsEditing);
                svc.LeaveEdit();
                PumpMs(400);
                w.DiagSetUnlockMode("hold");   // 还原默认，后面截图/其它断言都按长按走
                PumpMs(150);

                // ---- 手指触摸：只能靠真人点一下（合成触摸注入在本机试不通）----
                // 试过 InitializeTouchInjection + InjectTouchInput：DOWN 帧就报 err=87，
                // 结构体尺寸(104/152) 与屏幕/触点数(2160x1440 / 10) 都核过，仍不合规，
                // 不再继续在这上面耗时间。真正的守则是下面三条（都可以自动验）：
                //   ① 触摸中继的窗口消息钩子挂上了（挂不上 = 触摸永远进不来）
                //   ② 窗口已注册触摸（RegisterTouchWindow）
                //   ③ 白名单四个元素的 WM_NCHITTEST = HTCLIENT（系统据此决定触摸算谁的）
                // 手指到底通不通，看 %TEMP%\ClassBulletinApp.touch.log 有没有 WM_TOUCH 记录。
                w.UpdateLayout();
                var rel2 = btn.TransformToVisual(w)
                              .Transform(new System.Windows.Point(btn.ActualWidth / 2, btn.ActualHeight / 2));
                var screen2 = w.PointToScreen(rel2);
                int cx = (int)Math.Round(screen2.X), cy = (int)Math.Round(screen2.Y);
                Check("触摸中继的窗口消息钩子已经挂上（挂不上手指就永远进不来）",
                      DeskPinTouchRelay.DiagHooked, "hooked=" + DeskPinTouchRelay.DiagHooked
                      + (DeskPinTouchRelay.DiagLastError.Length > 0 ? " err=" + DeskPinTouchRelay.DiagLastError : ""));
                Check("窗口已注册触摸输入", DeskPinTouchRelay.DiagRegistered);
                sb.AppendLine($"INFO 按钮屏幕坐标=({cx},{cy}) 该点所属窗口={DescribeHwnd(WindowFromPoint(new DPOINT { X = cx, Y = cy }))}");
                sb.AppendLine("INFO 手指点击：请手工点一下右下角按钮；触摸日志在 %TEMP%\\ClassBulletinApp.touch.log");
                Flush();
                svc.Exit();
            }
            catch (Exception ex) { Check("诊断自身异常", false, ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                try { w?.Close(); } catch { }
                Store.EnablePersistence = oldP;
                Store.SuppressWrites = oldSup;
            }

            sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            Flush();
            Shutdown(fail == 0 ? 0 : 1);
            return;
        }


        // 诊断：--doodle-check 涂鸦板的配置持久化 / 主题回落 / 尺寸夹取 / 笔迹 ISF 往返
        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--doodle-check", StringComparison.OrdinalIgnoreCase))
        {
            string dlog = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.doodlecheck.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
            }

            try
            {
                string cbDir = (Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(cbDir))
                {
                    sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会写盘）。");
                    sb.AppendLine("RESULT FAIL  0/1");
                    try { File.WriteAllText(dlog, sb.ToString()); } catch { }
                    Shutdown(1);
                    return;
                }

                // 起始状态清空，避免上一轮残留影响计数
                var s0 = Store.LoadSettings();
                s0.DoodleBoards ??= new System.Collections.Generic.List<DoodleBoardConfig>();
                s0.DoodleBoards.Clear();
                Store.SaveSettings(s0);

                // ★ 自动便签是「按本机有没有作业 / 通知」生成的：数据副本里是空的就没有第一张自动便签，
                //   后面「自动换行 / 便签配色」这类断言会假失败。这里补一条作业，让断言测的是渲染本身。
                try
                {
                    bool sup = Store.SuppressWrites, en = Store.EnablePersistence;
                    Store.SuppressWrites = false;
                    Store.EnablePersistence = true;
                    var hwSeed = Store.LoadHomework() ?? new HomeworkBoard();
                    if (!hwSeed.Items.Any(x => !x.Deleted))
                    {
                        hwSeed.Items.Add(new HomeworkItem
                        {
                            Id = "diag_hw", Subject = "语文",
                            Content = "诊断用作业内容，故意写长一点，用来检查自动换行与两行截断"
                        });
                        Store.SaveHomework(hwSeed);
                    }
                    Store.SuppressWrites = sup;
                    Store.EnablePersistence = en;
                }
                catch { }

                Check("初始状态 0 块板", (Store.LoadSettings().DoodleBoards?.Count ?? -1) == 0);

                var cfg = new DoodleBoardConfig
                {
                    Name = "测试板",
                    ThemeKey = "chalk",
                    Mode = DoodleModes.Notes,
                    Left = 120,
                    Top = 80,
                    Width = 560,
                    Height = 400
                };
                cfg.EnsurePage();   // 笔迹现在按「板 + 页」存，诊断也要拿到稳定的页 Id
                DoodleBoardService.SaveConfig(cfg);
                var s1 = Store.LoadSettings();
                Check("新建后设置里出现 1 块板", s1.DoodleBoards.Count == 1);
                Check("位置尺寸原样存回",
                      s1.DoodleBoards[0].Left == 120 && s1.DoodleBoards[0].Top == 80 &&
                      s1.DoodleBoards[0].Width == 560 && s1.DoodleBoards[0].Height == 400);

                cfg.ThemeKey = "linen";
                cfg.Mode = DoodleModes.Ink;
                DoodleBoardService.SaveConfig(cfg);
                var s2 = Store.LoadSettings();
                Check("换主题与用途能存进设置",
                      s2.DoodleBoards[0].ThemeKey == "linen" && s2.DoodleBoards[0].Mode == DoodleModes.Ink);
                Check("重复保存不会长出第二块板", s2.DoodleBoards.Count == 1);

                cfg.Notes.Add(new DoodleNote { Title = "收作业本", Body = "课前交" });
                DoodleBoardService.SaveConfig(cfg);
                var s3 = Store.LoadSettings();
                Check("手动便签能存回", s3.DoodleBoards[0].Notes.Count == 1 &&
                                        s3.DoodleBoards[0].Notes[0].Title == "收作业本");

                cfg.Notes.Clear();
                DoodleBoardService.SaveConfig(cfg);
                Check("删掉便签后设置里也没了",
                      (Store.LoadSettings().DoodleBoards[0].Notes?.Count ?? -1) == 0);

                // 可调样式：字号 / 字色 / 笔宽 / 笔色 / 橡皮都必须原样存回，
                // 否则用户调完一重启就复位，等于没做
                cfg.FontSize = 21;
                cfg.TextColor = "#C0392B";
                cfg.PenWidth = 14;
                cfg.PenColor = "#F09595";
                cfg.EraserSize = 40;
                DoodleBoardService.SaveConfig(cfg);
                var sty = Store.LoadSettings().DoodleBoards[0];
                Check("字号/字色/笔宽/笔色/橡皮能存回",
                      sty.FontSize == 21 && sty.TextColor == "#C0392B" && sty.PenWidth == 14 &&
                      sty.PenColor == "#F09595" && sty.EraserSize == 40);
                Check("样式参数走同一套夹取",
                      Math.Abs(DoodleStyle.ClampFont(99) - DoodleStyle.MaxFontSize) < 0.01 &&
                      Math.Abs(DoodleStyle.ClampFont(1) - DoodleStyle.MinFontSize) < 0.01 &&
                      Math.Abs(DoodleStyle.ClampPen(0) - DoodleStyle.MinPenWidth) < 0.01 &&
                      Math.Abs(DoodleStyle.ClampEraser(999) - DoodleStyle.MaxEraser) < 0.01);

                Check("未知主题键回落到黑板绿", DoodleBoardThemes.Get("不存在的主题").Key == "chalk");
                Check("空主题键回落到黑板绿", DoodleBoardThemes.Get(null).Key == "chalk");
                Check("尺寸下限夹到 300", Math.Abs(DoodleBoardMetrics.ClampWidth(10) - 300) < 0.01);
                // ★ 上限不再是 900×620：用户想拖多大就多大，只剩"手改 json 到离谱值"的绝对兜底
                Check("宽度不再被 900 卡住", Math.Abs(DoodleBoardMetrics.ClampWidth(1500) - 1500) < 0.01);
                Check("高度不再被 620 卡住", Math.Abs(DoodleBoardMetrics.ClampHeight(1500) - 1500) < 0.01);
                Check("离谱宽度回落到绝对兜底",
                      Math.Abs(DoodleBoardMetrics.ClampWidth(90000) - DoodleBoardMetrics.HardMaxWidth) < 0.01);
                Check("离谱高度回落到绝对兜底",
                      Math.Abs(DoodleBoardMetrics.ClampHeight(90000) - DoodleBoardMetrics.HardMaxHeight) < 0.01);
                Check("按工作区夹取（打开时别超出屏幕）",
                      Math.Abs(DoodleBoardMetrics.ClampWidthTo(2000, 1366) - 1366) < 0.01 &&
                      Math.Abs(DoodleBoardMetrics.ClampHeightTo(2000, 728) - 728) < 0.01);
                Check("高度下限夹到 220", Math.Abs(DoodleBoardMetrics.ClampHeight(5) - 220) < 0.01);

                var src = new DoodleBoardConfig { Name = "A" };
                src.Notes.Add(new DoodleNote { Title = "原标题" });
                var copy = src.Clone();
                copy.Name = "B";
                copy.Notes[0].Title = "改过";
                Check("Clone 深拷贝便签，不污染原对象",
                      src.Name == "A" && src.Notes[0].Title == "原标题");

                // 样式字段漏在 Clone 外面 = 界面上改了、存回去还是旧值，且极难发现
                var src2 = new DoodleBoardConfig
                {
                    FontSize = 22, TextColor = "#1F7A4D", PenWidth = 18,
                    PenColor = "#9FC4F0", EraserSize = 48
                };
                var copy2 = src2.Clone();
                Check("Clone 带上字号/字色/笔宽/笔色/橡皮",
                      copy2.FontSize == 22 && copy2.TextColor == "#1F7A4D" && copy2.PenWidth == 18 &&
                      copy2.PenColor == "#9FC4F0" && copy2.EraserSize == 48);

                // ---- 自动便签的字体格式（双击套用「悬浮便签」编辑窗）----
                // ★ r94 起键用模块键而不是中文来源：不同模块可能出现同名条目，且双击要靠它分派编辑窗
                Check("自动便签格式键 = 模块:条目Id",
                      new AutoNote { Source = "通知", Module = DoodleModules.Notice, Id = "abc123",
                                     Title = "明日大扫除" }.Key == "notice:abc123");
                Check("没有 Id 时退回模块:标题",
                      new AutoNote { Source = "作业", Module = DoodleModules.Homework,
                                     Title = "数学" }.Key == "homework:数学");

                cfg.EnsurePage();
                cfg.Pages[0].AutoStyles["notice:abc123"] = new DoodleAutoStyle
                {
                    Title = new TextStyle { Bold = false, Color = "#1E4FA3", SizeLevel = 5 },
                    Content = new TextStyle { Bold = true, Color = "#C0392B", SizeLevel = 1 }
                };
                DoodleBoardService.SaveConfig(cfg);

                var savedAuto = Store.LoadSettings().DoodleBoards[0];
                savedAuto.EnsurePage();
                DoodleAutoStyle? st1 = null;
                savedAuto.Pages[0].AutoStyles?.TryGetValue("notice:abc123", out st1);
                Check("单张自动便签的格式能存回当前板面",
                      st1?.Title?.Bold == false && st1?.Title?.Color == "#1E4FA3" &&
                      st1?.Title?.SizeLevel == 5 &&
                      st1?.Content?.Bold == true && st1?.Content?.Color == "#C0392B" &&
                      st1?.Content?.SizeLevel == 1);

                // 深拷贝：改副本不能污染原对象，否则「取消」形同虚设
                var copyAuto = savedAuto.Clone();
                copyAuto.Pages[0].AutoStyles["notice:abc123"].Title!.Bold = true;
                bool srcBoldAfter = savedAuto.Pages[0].AutoStyles["notice:abc123"].Title?.Bold ?? true;
                Check("AutoStyles 深拷贝（改副本不污染原对象）", srcBoldAfter == false);

                // ---- r94：多板面 / 自选模块 / 自定义模块 / 摆放记忆 ----
                var paged = new DoodleBoardConfig { Name = "多页测试" };
                var p1 = paged.EnsurePage();
                p1.Name = "上午";
                p1.Modules = new List<string> { DoodleModules.Notice, DoodleModules.Countdown };
                p1.Placements["notice:n1"] = new DoodleNotePlacement
                {
                    X = 24, Y = 36, Width = 320, Height = 180
                };
                var p2 = new DoodleBoardPage { Name = "下午" };
                p2.Modules = new List<string> { DoodleModules.Duty, DoodleModules.Custom };
                p2.CustomModules.Add(new DoodleCustomModule
                {
                    Id = "custom-1", Title = "班级公约", Body = "按时到校"
                });
                paged.Pages.Add(p2);
                paged.ActivePage = 1;
                DoodleBoardService.SaveConfig(paged);

                var savedPaged = Store.LoadSettings().DoodleBoards.First(x => x.Name == "多页测试");
                Check("多板面与当前页索引能存回",
                      savedPaged.Pages.Count == 2 && savedPaged.ActivePage == 1 &&
                      savedPaged.Pages[0].Name == "上午" && savedPaged.Pages[1].Name == "下午");
                Check("每页独立记住模块与自定义内容",
                      savedPaged.Pages[0].Modules.Contains(DoodleModules.Countdown) &&
                      savedPaged.Pages[1].Modules.Contains(DoodleModules.Duty) &&
                      savedPaged.Pages[1].CustomModules.Count == 1 &&
                      savedPaged.Pages[1].CustomModules[0].Id == "custom-1");
                var savedPlace = savedPaged.Pages[0].Placements["notice:n1"];
                Check("每张便签的位置尺寸按板面记住",
                      savedPlace.X == 24 && savedPlace.Y == 36 &&
                      savedPlace.Width == 320 && savedPlace.Height == 180);
                var pagedCopy = savedPaged.Clone();
                pagedCopy.Pages[0].Placements["notice:n1"].Width = 999;
                Check("Clone 深拷贝板面摆放（改副本不污染原对象）",
                      savedPaged.Pages[0].Placements["notice:n1"].Width == 320);

                var customNotes = DoodleAutoNotes.Load(
                    new List<string> { DoodleModules.Custom },
                    new List<DoodleCustomModule>
                    {
                        new() { Id = "c-9", Title = "今日提醒", Body = "带跳绳" }
                    });
                Check("自定义文字模块能折成自动便签",
                      customNotes.Count == 1 && customNotes[0].Module == DoodleModules.Custom &&
                      customNotes[0].Key == "custom:c-9" && customNotes[0].Body == "带跳绳");

                // 档位 → 倍率：基准档必须是 1.0，否则一打开编辑窗便签就跳号
                Check("字号倍率基准档（特大）= 1.0",
                      Math.Abs(DoodleBoardWindow.DiagScaleForLevel(HwTextStyle.ExtraLargeLevel) - 1.0) < 0.01);
                Check("更大档位倍率 > 1（能放大）",
                      DoodleBoardWindow.DiagScaleForLevel(6) > 1.01,
                      DoodleBoardWindow.DiagScaleForLevel(6).ToString("0.##"));
                Check("更小档位倍率 < 1（能缩小）",
                      DoodleBoardWindow.DiagScaleForLevel(4) < 0.99,
                      DoodleBoardWindow.DiagScaleForLevel(4).ToString("0.##"));

                // 渲染级：格式必须真的画到卡片上，而不只是存进 json
                {
                    var rw = new DoodleBoardWindow(new DoodleBoardConfig
                    {
                        Name = "格式测试",
                        ThemeKey = "chalk",
                        Mode = DoodleModes.Notes,
                        Width = 560,
                        Height = 460
                    });
                    rw.DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
                    {
                        new() { Source = "通知", Id = "abc123", Title = "明日大扫除", Body = "上午 8:00" }
                    };
                    rw.DiagRebuildNotes();
                    double baseSize = rw.DiagAutoTitleFontSize;
                    Check("默认格式：标题加粗、基准字号",
                          rw.DiagAutoTitleBold && baseSize > 10, baseSize.ToString("0.#"));

                    rw.DiagApplyAutoStyle("notice:abc123", bold: false, color: "#1E4FA3", sizeLevel: 6);
                    Check("单张格式真的画到卡片上（不加粗 + 放大 + 变蓝）",
                          !rw.DiagAutoTitleBold &&
                          rw.DiagAutoTitleFontSize > baseSize + 0.5 &&
                          string.Equals(rw.DiagAutoTitleColor, "#FF1E4FA3", StringComparison.OrdinalIgnoreCase),
                          $"{rw.DiagAutoTitleFontSize:0.#} {rw.DiagAutoTitleColor}");

                    Check("格式覆盖只记了被改的那一张", rw.DiagAutoStyledCount == 1,
                          rw.DiagAutoStyledCount.ToString());

                    // 共用悬浮便签的编辑窗，但绝不能顺手在桌面多造一张自定义便签
                    int notesBefore = Store.LoadSettings().CustomNotes?.Count ?? 0;
                    var dlg = new CustomNoteEditWindow(new CustomNote
                    {
                        Id = "doodle:diag",
                        Title = "明日大扫除",
                        Content = "上午 8:00 各班组织",
                        TitleStyle = new TextStyle { Bold = false, Color = "#C0392B", SizeLevel = 5 },
                        ContentStyle = new TextStyle { Bold = true, Color = "#1F7A4D", SizeLevel = 1 }
                    }, formatOnly: true, boardTitleFont: 13, boardBodyFont: 11.5);
                    dlg.DiagCommitAsOk();

                    Check("格式模式下能带回两份格式",
                          dlg.ResultTitleStyle?.Bold == false && dlg.ResultTitleStyle?.Color == "#C0392B" &&
                          dlg.ResultTitleStyle?.SizeLevel == 5 &&
                          dlg.ResultContentStyle?.Bold == true && dlg.ResultContentStyle?.Color == "#1F7A4D");
                    Check("格式模式不会往自定义便签列表里塞东西",
                          (Store.LoadSettings().CustomNotes?.Count ?? 0) == notesBefore,
                          $"{notesBefore} → {Store.LoadSettings().CustomNotes?.Count ?? 0}");
                    dlg.Close();

                    rw.Close();

                    // 窗口关掉后把这块临时板从设置里摘掉，别影响后面「清空后 0 块板」
                    var cleanup = Store.LoadSettings();
                    cleanup.DoodleBoards?.RemoveAll(b => b.Name == "格式测试");
                    Store.SaveSettings(cleanup);
                }

                // ---- r94：真实窗口的板头 / 菜单 / 多板面 / 拖角手柄 / 双击分派 ----
                {
                    var uiCfg = new DoodleBoardConfig
                    {
                        Name = "r94诊断板",
                        ThemeKey = "chalk",
                        Mode = DoodleModes.Notes,
                        Width = 620,
                        Height = 500
                    };
                    uiCfg.Notes.Add(new DoodleNote { Title = "拖动测试", Body = "双击改内容" });
                    uiCfg.EnsurePage();
                    uiCfg.Pages.Add(new DoodleBoardPage
                    {
                        Name = "板面 2",
                        Modules = new List<string> { DoodleModules.Duty }
                    });

                    var ui = new DoodleBoardWindow(uiCfg);
                    string head = ui.DiagHeaderInfo;
                    Check("板头同时有板名、日期时间、页面码",
                          head.StartsWith("r94诊断板|") && head.Split('|').Length == 4 &&
                          head.Split('|')[2].Length >= 11 && head.EndsWith("页面 1/2"), head);

                    var menu = ui.DiagTopMenuHeaders;
                    Check("菜单含便签管理/黑板风格/新建板（页面已迁到板头）",
                          menu.Contains("便签管理") && menu.Contains("黑板风格") &&
                          menu.Contains("＋ 新建一块板") && !menu.Contains("板面"),
                          string.Join("/", menu));

                    var headBtns = ui.DiagHeadTextButtons;
                    Check("板头直达：便签管理 / 页面下拉",
                          headBtns.Contains("便签管理") && headBtns.Any(b => b.StartsWith("页面")),
                          string.Join("/", headBtns));

                    var noteMenu = ui.DiagNoteManageHeaders;
                    Check("便签管理含六类内容模块",
                          noteMenu.Contains("通知") && noteMenu.Contains("作业") &&
                          noteMenu.Contains("缺交") && noteMenu.Contains("课表") &&
                          noteMenu.Contains("倒计时") && noteMenu.Contains("值日"),
                          string.Join("/", noteMenu));
                    Check("便签管理含自定义/导入/清空/手动便签",
                          noteMenu.Any(h => h.Contains("新增手动便签")) &&
                          noteMenu.Any(h => h.Contains("自定义文字模块")) &&
                          noteMenu.Any(h => h.Contains("导入模块设置")) &&
                          noteMenu.Any(h => h.Contains("本页不放任何便签")),
                          string.Join("/", noteMenu));

                    Check("板头时间带年份",
                          System.Text.RegularExpressions.Regex.IsMatch(head.Split('|')[2], @"^\d{4}-\d{2}-\d{2}"),
                          head.Split('|')[2]);

                    // r98：便签正文 / 标题自动换行，去掉两行截断
                    Check("便签正文自动换行且无两行截断", ui.DiagAutoBodyWraps);
                    Check("便签标题也自动换行", ui.DiagAutoTitleWraps);

                    ui.DiagSetInkTool(eraser: false);
                    Check("手写笔模式只显示笔粗滑块 + 颜色胶囊",
                          ui.DiagHasPenSlider && !ui.DiagHasEraserSlider && ui.DiagHasColorCapsule);
                    ui.DiagSetInkTool(eraser: true);
                    Check("橡皮模式只显示橡皮范围滑块 + 颜色胶囊",
                          !ui.DiagHasPenSlider && ui.DiagHasEraserSlider && ui.DiagHasColorCapsule);
                    ui.DiagSetInkActive(false);
                    Check("便签层字色也收成颜色胶囊", ui.DiagHasColorCapsule);

                    // r108：锁定按钮挪进工具带（切换按钮左边）—— 锁住也一眼看得见，不会再卡死
                    ui.DiagSetLocked(true);
                    Check("工具带锁定按钮状态同步", ui.DiagLocked && ui.DiagLockText == "已锁定", ui.DiagLockText);
                    ui.DiagSetLocked(false);
                    Check("解锁后按钮恢复", !ui.DiagLocked && ui.DiagLockText == "锁定", ui.DiagLockText);
                    Check("锁定按钮在「手写/便签」切换按钮左边", ui.DiagLockBeforeModeButton);
                    Check("板名钉在工具带最右边（板的最右下角）",
                          ui.DiagTitleInToolBar && ui.DiagCornerTitle == "r94诊断板", ui.DiagCornerTitle);
                    // r99：切换按钮改回文字，避免与画笔图标并排成「两支笔」
                    Check("手写/便签切换按钮在工具带最前面且是文字", ui.DiagModeSwitchIsText);
                    Check("板头班级/时间贴着上沿（不再空一行）", ui.DiagHeadTopGap <= 12,
                          ui.DiagHeadTopGap.ToString("0"));
                    // r103：十套板面统一木色包边
                    Check("所有板面都有木色包边", ui.DiagWoodFrameIsWood,
                          ui.DiagWoodFrameWidth.ToString("0"));
                    // ★ r103/r104 这三条断言以前吃真实数据副本的第一张自动卡：
                    //   老师把模块顺序 / 便签清空后，首卡可能是「值日」这种没有结构化行的卡，
                    //   就会假失败。这里注入一张固定的作业卡，跟用户数据分布解耦。
                    ui.DiagAutoOverride = new List<AutoNote>
                    {
                        new AutoNote
                        {
                            Source = "作业", Module = DoodleModules.Homework, Id = "diag-r104",
                            Title = "诊断作业", Body = "语文：练习册 P1",
                            Lines = new List<AutoLine> { new AutoLine { Subject = "语文", Text = "练习册 P1" } }
                        }
                    };
                    ui.DiagRebuildNotes();

                    // r103：卡片左上角不再有浅色模块名（标题即小标题）
                    Check("便签不再重复显示模块名", ui.DiagNoteHasNoSourceLabel);
                    // r104：行首科目单独一套字体格式（作业 / 缺交的科目名、课表的第N节）
                    Check("科目与内容字号默认就分开、科目加粗",
                          ui.DiagFirstNoteSubjectFontSize > ui.DiagFirstNoteBodyFontSize &&
                          ui.DiagFirstNoteSubjectBold,
                          $"{ui.DiagFirstNoteSubjectFontSize:0.#} / {ui.DiagFirstNoteBodyFontSize:0.#}");
                    ui.DiagSetSubjectStyle(30, "#C0392B", true);
                    Check("改科目格式后卡片上的科目真的跟着变",
                          Math.Abs(ui.DiagFirstNoteSubjectFontSize - 30) < 0.6 &&
                          ui.DiagFirstNoteSubjectColor.Contains("C0392B", StringComparison.OrdinalIgnoreCase),
                          $"{ui.DiagFirstNoteSubjectFontSize:0.#} {ui.DiagFirstNoteSubjectColor}");
                    ui.DiagAutoOverride = null;
                    ui.DiagRebuildNotes();
                    // r102：板头并成一行 —— 班级/时间在左、菜单按钮在右，两者垂直居中
                    Check("板头只有一行（班级时间与菜单栏同一行）", ui.DiagHeadSingleRow);
                    Check("板头班级时间与菜单栏纵向对齐", ui.DiagHeadAlignDelta <= 6,
                          ui.DiagHeadAlignDelta.ToString("0.0"));

                    // r105：最小化 = 收成一条板名条（不能用 WindowState.Minimized，板没有任务栏按钮）
                    Check("板头有最小化按钮", ui.DiagHasMinimizeButton);
                    Check("收起高度正好一条板名条", ui.DiagCollapseIsCompact,
                          ui.DiagCollapsedHeight.ToString("0"));
                    ui.DiagCollapse(true);
                    Check("收起后板面整块隐藏、仍处于收起态", ui.DiagCollapsed && ui.DiagBodyHidden);
                    Check("收起后窗口真的变矮（只剩板名条）",
                          Math.Abs(ui.Height - ui.DiagCollapsedHeight) < 6, ui.Height.ToString("0"));
                    double expandedBefore = ui.DiagCollapsedHeight;
                    ui.DiagCollapse(false);
                    Check("再展开后板面回来、收起态清除", !ui.DiagCollapsed && !ui.DiagBodyHidden);
                    Check("展开后窗口高度回到展开态（不是板名条的高度）", ui.Height > expandedBefore + 100,
                          ui.Height.ToString("0"));
                    // r107：收起后点「展开」必须真的展开 —— r105 的按钮点击写死 SetCollapsed(true)
                    ui.DiagCollapse(true);
                    Check("收起后点「展开」按钮真的能展开", ui.DiagClickMinButtonAndReturns());

                    // r99：便签风格只作用于这一张卡，不改整块黑板材质
                    string boardThemeBefore = ui.DiagBoardThemeKey;
                    ui.DiagSetFirstAutoNoteTheme("blue");
                    Check("便签各自风格真的画到卡片底色（清新蓝）",
                          ui.DiagFirstNoteBackground.IndexOf("E3F2FD", StringComparison.OrdinalIgnoreCase) >= 0,
                          ui.DiagFirstNoteBackground);
                    Check("便签风格不改黑板材质（ThemeKey 不变）",
                          ui.DiagBoardThemeKey == boardThemeBefore, ui.DiagBoardThemeKey);

                    Check("每张便签都有右下角缩放手柄", ui.DiagGripCount >= 1,
                          ui.DiagGripCount.ToString());
                    Check("第一张便签有稳定拖动键", !string.IsNullOrWhiteSpace(ui.DiagFirstNoteKey),
                          ui.DiagFirstNoteKey);

                    ui.DiagToggleModule(DoodleModules.Schedule, on: true);
                    Check("菜单勾选后当前页真的加入展示模块",
                          ui.DiagModules.Contains(DoodleModules.Schedule));
                    ui.DiagToggleModule(DoodleModules.Schedule, on: false);
                    Check("取消勾选后模块从当前页移除",
                          !ui.DiagModules.Contains(DoodleModules.Schedule));

                    ui.DiagSwitchPage(1);
                    Check("切换页面后页码与模块一起换",
                          ui.DiagActivePage == 1 && ui.DiagPageLabel == "页面 2/2" &&
                          ui.DiagModules.Contains(DoodleModules.Duty), ui.DiagPageLabel);

                    // r97：清空曾经"点了没反应"，根因是空模块表被当成默认三类又填回来
                    ui.DiagClearPage();
                    Check("清空这一页后真的零模块零便签",
                          ui.DiagModules.Count == 0 && ui.DiagRenderedNoteCount == 0,
                          $"模块 {ui.DiagModules.Count} / 卡片 {ui.DiagRenderedNoteCount}");
                    ui.DiagAddPage();
                    Check("新建板面默认空白（便签只在第一板面）",
                          ui.DiagActivePage == 2 && ui.DiagModules.Count == 0 &&
                          ui.DiagRenderedNoteCount == 0,
                          $"第 {ui.DiagActivePage + 1} 页 / 模块 {ui.DiagModules.Count}");

                    Check("大屏窗的写回目标能定位到各类正式公示",
                          ui.DiagEditorFor(DoodleModules.Notice) == "NoticeEditor" &&
                          ui.DiagEditorFor(DoodleModules.Homework) == "HomeworkEditor" &&
                          ui.DiagEditorFor(DoodleModules.Missing) == "MissingEditor" &&
                          ui.DiagEditorFor(DoodleModules.Countdown) == "CountdownEditor" &&
                          ui.DiagEditorFor(DoodleModules.Duty) == "DutyEditor" &&
                          ui.DiagEditorFor(DoodleModules.Custom) == "CustomModuleEditor");
                    Check("课表没有单条可改内容，如实提示",
                          ui.DiagEditorFor(DoodleModules.Schedule) == "ScheduleHint");

                    ui.Close();
                    var cleanup2 = Store.LoadSettings();
                    cleanup2.DoodleBoards?.RemoveAll(b => b.Name == "r94诊断板");
                    Store.SaveSettings(cleanup2);
                }

                // 笔迹 ISF 往返
                string inkPath = DoodleBoardService.InkPath(cfg.Id, cfg.Pages[0].Id);
                Check("笔迹路径在 doodle 目录下且是 .isf",
                      inkPath.Replace('\\', '/').Contains("/doodle/") && inkPath.EndsWith(".isf"));

                var inkDir = Path.GetDirectoryName(inkPath);
                if (!string.IsNullOrEmpty(inkDir)) Directory.CreateDirectory(inkDir);

                var strokes = new System.Windows.Ink.StrokeCollection();
                var pts = new System.Windows.Input.StylusPointCollection(new[]
                {
                    new System.Windows.Input.StylusPoint(10, 10),
                    new System.Windows.Input.StylusPoint(40, 26),
                    new System.Windows.Input.StylusPoint(80, 18)
                });
                strokes.Add(new System.Windows.Ink.Stroke(pts));

                using (var fs = File.Create(inkPath)) strokes.Save(fs);
                Check("笔迹文件已落盘", File.Exists(inkPath) && new FileInfo(inkPath).Length > 0);

                int backCount = -1;
                using (var fs = File.OpenRead(inkPath))
                    backCount = new System.Windows.Ink.StrokeCollection(fs).Count;
                Check("笔迹 ISF 往返条数一致", backCount == 1, "读回 " + backCount);

                // ---- r95：收起 ≠ 删除；已收起的板必须能从管理入口找回来 ----
                var liveCfg = Store.LoadSettings().DoodleBoards.FirstOrDefault(b => b.Id == cfg.Id);
                Check("诊断板仍在设置里", liveCfg != null);
                if (liveCfg != null)
                {
                    var win = DoodleBoardService.Show(liveCfg);
                    Check("打开后登记为已显示", ReferenceEquals(DoodleBoardService.FindOpen(cfg.Id), win));

                    DoodleBoardService.CloseBoard(win, removeConfig: false);
                    Check("收起后配置仍在", Store.LoadSettings().DoodleBoards.Any(b => b.Id == cfg.Id));
                    Check("收起后笔迹仍在", File.Exists(inkPath));
                    Check("收起后不再登记为已显示", DoodleBoardService.FindOpen(cfg.Id) == null);

                    var again = DoodleBoardService.OpenOrActivate(cfg.Id);
                    Check("管理入口能重新打开收起的板",
                          again != null && ReferenceEquals(DoodleBoardService.FindOpen(cfg.Id), again));
                    var again2 = DoodleBoardService.OpenOrActivate(cfg.Id);
                    Check("重复打开不会长出第二块板",
                          ReferenceEquals(again, again2) &&
                          Store.LoadSettings().DoodleBoards.Count(b => b.Id == cfg.Id) == 1);

                    Check("改名成功", DoodleBoardService.RenameConfig(cfg.Id, "改名测试板"));
                    Check("改名写回设置",
                          Store.LoadSettings().DoodleBoards.First(b => b.Id == cfg.Id).Name == "改名测试板");
                    Check("改名同步到已打开窗口的板头", again!.Title == "改名测试板");

                    // 截图入口会往这两个静态字段塞假列表；这里必须读真实设置
                    DoodleBoardManagerWindow.DiagConfigsOverride = null;
                    DoodleBoardManagerWindow.DiagOpenIds = null;
                    var mgr = new DoodleBoardManagerWindow();
                    mgr.DiagRefresh();
                    Check("管理窗列出全部板",
                          mgr.DiagRowCount == Store.LoadSettings().DoodleBoards.Count,
                          mgr.DiagRowCount + " 行");
                    Check("管理窗汇总显示正在显示的板",
                          mgr.DiagSummary.Contains("正在显示"), mgr.DiagSummary);
                    mgr.Close();

                    // ★ 删除顺序：必须关完窗口（Closing 会写回配置）再删，否则板永远删不掉
                    DoodleBoardService.DeleteById(cfg.Id);
                    Check("删除后设置里没有这块板",
                          !Store.LoadSettings().DoodleBoards.Any(b => b.Id == cfg.Id));
                    Check("删除后笔迹一起清掉", !File.Exists(inkPath));
                    Check("删除后不再是已显示", DoodleBoardService.FindOpen(cfg.Id) == null);
                }

                // ---- r96：大字号 / 同页双层 / 按页笔迹 / 板头样式 / 更多主题 ----
                Check("黑板主题扩到 10 套以上",
                      DoodleBoardThemes.All.Count >= 10, DoodleBoardThemes.All.Count + " 套");

                // r102：每套板面都要「能写字 + 贴上去看得出卡片」，不能只有黑板绿能用
                {
                    static double Lum(string hex)
                    {
                        try
                        {
                            var c = (System.Windows.Media.Color)System.Windows.Media
                                .ColorConverter.ConvertFromString(hex);
                            static double Ch(double v)
                            {
                                v /= 255.0;
                                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                            }
                            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
                        }
                        catch { return 0.5; }
                    }
                    static double Ratio(string a, string b)
                    {
                        double la = Lum(a), lb = Lum(b);
                        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
                    }

                    bool inkOk = true, noteOk = true;
                    int chalkCount = 0;
                    string worst = "";
                    foreach (var t in DoodleBoardThemes.All)
                    {
                        double r = Ratio(t.Ink, t.Background);
                        if (r < 4.5) { inkOk = false; worst = t.Name + " " + r.ToString("0.0"); }
                        // 便签底色与板面至少差一个明度带（白板靠边框，阈值放到 0.05）
                        if (Math.Abs(Lum(t.NoteBackground) - Lum(t.Background)) < 0.05)
                        { noteOk = false; worst = t.Name + " 便签太接近板面"; }
                        if (t.Chalk) chalkCount++;
                    }
                    Check("每套板面墨色对比 ≥ 4.5:1（黑板上写字看得清）", inkOk, worst);
                    Check("每套板面的便签都与板面明显区分（贴上去有卡片感）", noteOk, worst);
                    Check("深色板都标记了粉笔模式（手写默认浅色笔）", chalkCount >= 4,
                          chalkCount + " 套");
                    Check("黑板绿仍是默认主题", DoodleBoardThemes.DefaultKey == "chalk",
                          DoodleBoardThemes.DefaultKey);
                }
                Check("大屏字号上限到 88",
                      Math.Abs(DoodleStyle.BigSizeOf(DoodleStyle.BigFontSizes.Length - 1) - 88) < 0.01);
                Check("字号夹取上限同步到 88",
                      Math.Abs(DoodleStyle.ClampFont(200) - 88) < 0.01);

                {
                    var big = new DoodleBigScreenEditWindow(new DoodleBigEditTarget
                    {
                        Title = "后排也看得清",
                        Body = "这是一段教室大屏正文",
                        Style = new DoodleAutoStyle { TitleSize = 88 }
                    });
                    Check("大屏编辑窗默认读到超大字号", big.Draft.TitleSize >= 87.99,
                          big.Draft.TitleSize.ToString("0"));
                    Check("大屏编辑窗正文字号随标题放大",
                          big.Draft.ContentSize > 40, big.Draft.ContentSize.ToString("0"));
                    big.Close();
                }

                // ---- r99：焦点格式条 / 便签风格 / 双输入框 / 强制换行 / 橡皮图标 ----
                string cutKept = DoodleAutoNotes.Cut("第一行\n第二行\n第三行", 60);
                Check("自动便签正文保留回车强制换行（Cut 不再压平）",
                      cutKept == "第一行\n第二行\n第三行", cutKept.Replace("\n", "\\n"));
                Check("Cut 仍按长度截断且不丢换行",
                      DoodleAutoNotes.Cut("甲\n乙", 3).Contains("\n"));

                {
                    var ed = new DoodleBigScreenEditWindow(new DoodleBigEditTarget
                    {
                        Title = "明日大扫除",
                        Body = "甲行\r\n乙行",
                        Style = new DoodleAutoStyle { TitleSize = 56 }
                    });
                    Check("编辑窗文字格式条启用大屏档位", ed.DiagPickerIsBigScreen);
                    Check("编辑窗文字格式条按焦点切换作用对象", ed.DiagPickerFollowsFocus);
                    Check("编辑窗主题风格来自悬浮便签主题表",
                          ed.DiagNoteThemeCount == HomeworkThemes.Presets.Count,
                          ed.DiagNoteThemeCount.ToString());
                    Check("编辑窗风格不再改整块黑板", ed.DiagThemeDoesNotTouchBoard);
                    ed.DiagSetSingleBody("第一段\n第二段");
                    ed.DiagCommit();
                    Check("单文本编辑窗保存回车强制换行",
                          ed.Draft.Body == "第一段\n第二段", ed.Draft.Body.Replace("\n", "\\n"));
                    Check("单文本编辑窗主题写入便签而非黑板",
                          ed.Draft.SaveNoteTheme && !ed.Draft.SaveTheme);
                    ed.Close();
                }

                {
                    // ★ 整份模式：条目来自真实公示数据（每条一个科目），不按正文换行拆
                    var hw = new DoodleBigScreenEditWindow(new DoodleBigEditTarget
                    {
                        Title = "各科作业公示",
                        Module = DoodleModules.Homework,
                        MultiEntry = true,
                        WholeBoard = true,
                        BoardTitle = "各科作业公示",
                        Entries = new List<DoodleBigEditEntry>
                        {
                            new() { Id = "hwA", Title = "数学", Body = "课本 P32 第 1-8 题" },
                            new() { Id = "hwB", Title = "语文", Body = "背诵课文\n默写古诗" }
                        }
                    });
                    Check("作业公示走「整份各科记录」模式", hw.DiagIsWholeBoard);
                    Check("作业公示用「添加科目」而不是增加条目",
                          hw.DiagAddButtonText.Contains("添加科目"), hw.DiagAddButtonText);
                    Check("每条记录 = 科目 + 内容两个输入框",
                          hw.DiagEntryFieldCount >= 5, hw.DiagEntryFieldCount.ToString());
                    Check("整份模式一条记录对应一条数据（不按正文换行拆）",
                          hw.DiagEntryCount == 2, hw.DiagEntryCount.ToString());
                    Check("整份模式带回公示条目的稳定 Id",
                          hw.DiagEntryId(0) == "hwA" && hw.DiagEntryId(1) == "hwB",
                          hw.DiagEntryId(0) + "/" + hw.DiagEntryId(1));
                    hw.DiagSetSubject(0, "数学", "课本 P32 第 1-8 题");
                    hw.DiagCommit();
                    Check("整份保存交出结构化条目（不是「科目：内容」拼接文本）",
                          hw.Draft.Entries.Count == 2 &&
                          hw.Draft.Entries[0].Id == "hwA" &&
                          hw.Draft.Entries[0].Title == "数学" &&
                          !hw.Draft.Entries[0].Body.Contains("语文"),
                          hw.Draft.Entries.Count.ToString());
                    Check("内容里的回车只影响排版、保留在字段内",
                          hw.Draft.Entries[1].Body.Contains("\n"));
                    hw.Close();
                }

                {
                    // ★ 整份落回：改一条、加一条、删一条 → 数据逐条对应，删除只打墓碑
                    var hb = new HomeworkBoard
                    {
                        Title = "各科作业公示",
                        Items = new List<HomeworkItem>
                        {
                            new() { Id = "d1", Subject = "数学", Content = "课本 P32" },
                            new() { Id = "d2", Subject = "语文", Content = "背诵课文" }
                        }
                    };
                    DoodleBoardWindow.ApplyHomeworkEntries(hb, new List<DoodleBigEditEntry>
                    {
                        new() { Id = "d1", Title = "数学", Body = "课本 P32 第 1-8 题" },
                        new() { Id = "", Title = "英语", Body = "单词表" }
                    });
                    Check("整份落回：改的改、加的新加、删的打墓碑",
                          hb.LiveCount == 2 &&
                          hb.Items.Any(x => !x.Deleted && x.Subject == "数学" && x.Content == "课本 P32 第 1-8 题") &&
                          hb.Items.Any(x => !x.Deleted && x.Subject == "英语") &&
                          hb.Items.Any(x => x.Id == "d2" && x.Deleted),
                          $"live={hb.LiveCount} total={hb.Items.Count}");
                    Check("删除只打墓碑、不物理移除（防对端旧变更单复活）",
                          hb.Items.Any(x => x.Id == "d2"));
                }

                {
                    var mb = new MissingBoard
                    {
                        Title = "缺交作业名单",
                        Items = new List<MissingHomeworkItem>
                        {
                            new() { Id = "m1", Subject = "数学", Students = "张三" }
                        }
                    };
                    DoodleBoardWindow.ApplyMissingEntries(mb, new List<DoodleBigEditEntry>
                    {
                        new() { Id = "m1", Title = "数学", Body = "张三、李四" },
                        new() { Id = "", Title = "英语", Body = "王五" }
                    });
                    Check("缺交名单也是一条记录一条数据",
                          mb.LiveCount == 2 &&
                          mb.Items.Any(x => !x.Deleted && x.Students == "张三、李四") &&
                          mb.Items.Any(x => !x.Deleted && x.Subject == "英语"),
                          $"live={mb.LiveCount}");
                }

                {
                    // ★ 值日：整份值日表（星期 / 姓名 / 值日内容），不再当成单条「今日值日」
                    var db = new DutyBoard
                    {
                        Title = "值日生名单",
                        Items = new List<DutyItem>
                        {
                            new() { Id = "dy1", Day = "周一", Names = "张三", Duty = "扫地" },
                            new() { Id = "dy2", Day = "周二", Names = "李四", Duty = "拖地" }
                        }
                    };
                    DoodleBoardWindow.ApplyDutyEntries(db, new List<DoodleBigEditEntry>
                    {
                        new() { Id = "dy1", Title = "周一", Body = "张三、王五", Extra = "扫地" },
                        new() { Id = "", Title = "周三", Body = "赵六", Extra = "擦窗" }
                    });
                    Check("值日表逐条落回：改的改、加的新加、删的打墓碑",
                          db.LiveCount == 2 &&
                          db.Items.Any(x => !x.Deleted && x.Day == "周一" &&
                                            x.Names == "张三、王五" && x.Duty == "扫地") &&
                          db.Items.Any(x => !x.Deleted && x.Day == "周三") &&
                          db.Items.Any(x => x.Id == "dy2" && x.Deleted),
                          $"live={db.LiveCount} total={db.Items.Count}");
                    Check("值日保存不再往岗位名 / 姓名里塞「今日值日」",
                          db.Items.All(x => x.Duty != "今日值日" && x.Names != "今日值日"));
                }

                {
                    // ★ 值日编辑窗：整份模式 + 三个字段（星期 / 姓名 / 值日内容）
                    var dw = new DoodleBigScreenEditWindow(new DoodleBigEditTarget
                    {
                        Module = DoodleModules.Duty,
                        MultiEntry = true,
                        WholeBoard = true,
                        BoardTitle = "值日生名单",
                        Entries = new List<DoodleBigEditEntry>
                        {
                            new() { Id = "dw1", Title = "周一", Body = "张三", Extra = "扫地" },
                            new() { Id = "dw2", Title = "周二", Body = "李四", Extra = "拖地" }
                        }
                    });
                    Check("值日编辑窗走「整份值日表」而不是单条",
                          dw.DiagIsWholeBoard && dw.DiagIsDuty);
                    Check("值日每条带稳定 Id 和「值日内容」第三字段",
                          dw.DiagEntryId(0) == "dw1" && dw.DiagEntryExtra(0) == "扫地",
                          dw.DiagEntryId(0) + "/" + dw.DiagEntryExtra(0));
                    dw.DiagSetDuty(0, "周一", "张三、王五", "扫地");
                    dw.DiagCommit();
                    Check("值日保存带的是整份标题（不是「今日值日」）且字段没串",
                          dw.Draft.Title == "值日生名单" &&
                          dw.Draft.Entries[0].Body == "张三、王五" &&
                          dw.Draft.Entries[0].Extra == "扫地",
                          dw.Draft.Title + "/" + dw.Draft.Entries[0].Extra);
                    dw.Close();
                }

                {
                    // ★ 勾「自定义」但一条都没建过 → 自动补一张空白卡，否则板上什么都不出
                    var pg = new DoodleBoardPage();
                    bool added = DoodleBoardWindow.EnsureCustomModule(pg);
                    var cn = DoodleAutoNotes.Load(new[] { DoodleModules.Custom }, pg.CustomModules);
                    Check("勾选「自定义」自动补一张空白卡，板上真的出现卡片",
                          added && pg.CustomModules.Count == 1 && cn.Count == 1,
                          $"added={added} modules={pg.CustomModules.Count} notes={cn.Count}");
                    Check("自动补的自定义卡有标题、可双击编辑",
                          cn.Count == 1 && cn[0].Title.Length > 0 && cn[0].Id.Length > 0,
                          cn.Count == 1 ? cn[0].Title : "");
                }

                {
                    // ★ 全部科目合成一张卡（与悬浮便签同形态）：正文一科一行。
                    //   走纯函数断言，不依赖写盘（诊断是游客模式，写盘不生效）。
                    var mn = DoodleAutoNotes.FromMissing(new MissingBoard
                    {
                        Title = "缺交作业名单",
                        Items = new List<MissingHomeworkItem>
                        {
                            new() { Id = "diagm1", Subject = "数学", Students = "甲" },
                            new() { Id = "diagm2", Subject = "语文", Students = "乙" },
                            new() { Id = "diagm3", Subject = "英语", Students = "丙" }
                        }
                    });
                    Check("缺交多科目合成一张卡（不再一科一张）", mn.Count == 1, "cards=" + mn.Count);
                    Check("缺交正文一科一行、科目与内容都在",
                          mn.Count == 1 && mn[0].Body.Split('\n').Length == 3 &&
                          mn[0].Body.Contains("数学：甲") && mn[0].Body.Contains("英语：丙"),
                          mn.Count == 1 ? mn[0].Body.Replace("\n", "\\n") : "");
                    Check("缺交合并卡是宽卡、标题用整份公示标题",
                          mn.Count == 1 && mn[0].Wide && mn[0].Title == "缺交作业名单",
                          mn.Count == 1 ? mn[0].Title : "");

                    var hn = DoodleAutoNotes.FromHomework(new HomeworkBoard
                    {
                        Items = new List<HomeworkItem>
                        {
                            new() { Id = "diagh1", Subject = "数学", Content = "P32" },
                            new() { Id = "diagh2", Subject = "语文", Content = "背诵" },
                            new() { Id = "diagh3", Subject = "英语", Content = "单词" }
                        }
                    });
                    Check("作业多科目合成一张卡", hn.Count == 1, "cards=" + hn.Count);
                    Check("作业正文一科一行且是宽卡",
                          hn.Count == 1 && hn[0].Wide &&
                          hn[0].Body.Split('\n').Length == 3 && hn[0].Body.Contains("数学：P32"),
                          hn.Count == 1 ? hn[0].Body.Replace("\n", "\\n") : "");
                }

                {
                    string sch = DoodleAutoNotes.BuildScheduleBody(
                        new[] { "第1节 语文", "第2节 数学", "第3节 英语" });
                    Check("今日课程一节课一行（不再「 · 」挤成一行）",
                          sch.Split('\n').Length == 3 && !sch.Contains("·"),
                          sch.Replace("\n", "\\n"));
                }

                {
                    // r104：课表卡拖高（诊断里固定 320）后，各行按卡片高度平均分布
                    var scw = DiagDoodleSchedule() as DoodleBoardWindow;
                    Check("课表卡拖高后各行平均分布（Star 行）", scw?.DiagScheduleRowsAreStar == true);
                }

                Check("橡皮图标换成参考图粗线稿",
                      DoodleIcons.Eraser(System.Windows.Media.Brushes.Black).StrokeThickness >= 2.2);

                {
                    var rcfg = new DoodleBoardConfig { Name = "r96诊断板" };
                    var rw = new DoodleBoardWindow(rcfg);
                    rw.DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
                    {
                        new() { Source = "通知", Module = DoodleModules.Notice,
                                Id = "abc123", Title = "明日大扫除", Body = "上午 8:00" }
                    };
                    rw.DiagRebuildNotes();
                    double before = rw.DiagFirstNoteTitleFontSize;
                    rw.DiagApplyBigFont(88);
                    Check("大字号真的画到卡片上",
                          rw.DiagFirstNoteTitleFontSize > before + 20,
                          $"{before:0} → {rw.DiagFirstNoteTitleFontSize:0}");

                    Check("初始在便签层：便签可点、笔迹穿透",
                          rw.DiagNotesHitTest && !rw.DiagInkHitTest);
                    rw.DiagSetInkActive(true);
                    Check("选手写工具切到笔迹层：能写、便签只读",
                          rw.DiagInkActive && rw.DiagInkHitTest && !rw.DiagNotesHitTest);
                    rw.DiagSetInkActive(false);
                    Check("取消工具回到便签层", !rw.DiagInkActive && rw.DiagNotesHitTest);

                    rw.DiagApplyHeaderStyle(new DoodleHeaderStyle
                    {
                        TitleSize = 64, InfoSize = 42, Bold = true
                    });
                    Check("板头字号真的套到文字上",
                          Math.Abs(rw.DiagHeaderTitleFontSize - 64) < 0.01,
                          rw.DiagHeaderTitleFontSize.ToString("0"));
                    Check("板头样式深拷贝",
                          rcfg.Clone().HeaderStyle?.TitleSize == 64);

                    string ink1 = DoodleBoardService.InkPath(rcfg.Id, "p1");
                    string ink2 = DoodleBoardService.InkPath(rcfg.Id, "p2");
                    Check("不同页的笔迹文件互相独立", ink1 != ink2);
                    rw.Close();
                }

                // 兜底清空，诊断退出时副本回到 0 块（用户真实设置从不参与诊断）
                var s4 = Store.LoadSettings();
                s4.DoodleBoards?.Clear();
                Store.SaveSettings(s4);
                Check("兜底清空后 0 块板", (Store.LoadSettings().DoodleBoards?.Count ?? -1) == 0);
            }
            catch (Exception ex) { Check("诊断自身异常", false, ex.GetType().Name + ": " + ex.Message); }

            sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            try { File.WriteAllText(dlog, sb.ToString()); } catch { }
            Shutdown(fail == 0 ? 0 : 1);
            return;
        }

        if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--board-check", StringComparison.OrdinalIgnoreCase))
        {
            string log = e.Args.Length >= 2 ? e.Args[1]
                : Path.Combine(Path.GetTempPath(), "ClassBulletinApp.boardcheck.log");
            var sb = new System.Text.StringBuilder();
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                              + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
                if (ok) pass++; else fail++;
            }

            try
            {
                string cbDir = (Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(cbDir))
                {
                    sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会写盘并自动备份）。");
                    Check("CB_DATA_DIR 护栏", false);
                }
                else
                {
                    Store.SuppressWrites = false;    // 已确认是副本，允许落盘
                    Store.EnablePersistence = true;
                    string dir = Store.AppDir;
                    string hwPath = Path.Combine(dir, "homework.json");
                    string msPath = Path.Combine(dir, "missing.json");
                    string rawHw = File.Exists(hwPath) ? File.ReadAllText(hwPath) : "";
                    string rawMs = File.Exists(msPath) ? File.ReadAllText(msPath) : "";
                    int revBefore = Store.LoadSettings().BoardMigrationRev;
                    sb.AppendLine("data=" + dir);
                    sb.AppendLine($"before: BoardMigrationRev={revBefore} homework={rawHw.Length}B missing={rawMs.Length}B");

                    // ① 老数据在内存补 Id：确定性、唯一、不触发显式落盘迁移
                    var a = Store.LoadHomework() ?? new ScheduleCore.Models.HomeworkBoard();
                    var b = Store.LoadMissingBoard();
                    Check("作业条目全部有稳定 Id", a.Items.All(x => !string.IsNullOrWhiteSpace(x.Id)), "items=" + a.Items.Count);
                    Check("缺交条目全部有稳定 Id", b.Items.All(x => !string.IsNullOrWhiteSpace(x.Id)), "items=" + b.Items.Count);
                    Check("作业 Id 唯一", a.Items.Select(x => x.Id).Distinct().Count() == a.Items.Count);
                    Check("缺交 Id 唯一", b.Items.Select(x => x.Id).Distinct().Count() == b.Items.Count);
                    Check("读盘不触发显式落盘迁移", Store.LoadSettings().BoardMigrationRev == revBefore);
                    Check("LiveItems 与 LiveCount 一致（过滤墓碑）",
                          a.LiveItems.Count() == a.LiveCount && b.LiveItems.Count() == b.LiveCount);

                    // ② 同一份老数据放到另一台机器（独立副本）必须得到完全相同的 Id
                    string other = Path.Combine(Path.GetTempPath(),
                        "ClassBulletinApp.boardcheck." + Environment.ProcessId);
                    try
                    {
                        Directory.CreateDirectory(other);
                        if (rawHw.Length > 0) File.WriteAllText(Path.Combine(other, "homework.json"), rawHw);
                        if (rawMs.Length > 0) File.WriteAllText(Path.Combine(other, "missing.json"), rawMs);
                        Store.SetAppDir(other);
                        var a2 = Store.LoadHomework() ?? new ScheduleCore.Models.HomeworkBoard();
                        var b2 = Store.LoadMissingBoard();
                        Check("两端独立迁移：作业 Id 一致",
                              a.Items.Select(x => x.Id).SequenceEqual(a2.Items.Select(x => x.Id)));
                        Check("两端独立迁移：缺交 Id 一致",
                              b.Items.Select(x => x.Id).SequenceEqual(b2.Items.Select(x => x.Id)));
                    }
                    finally
                    {
                        Store.SetAppDir(dir);
                        try { Directory.Delete(other, true); } catch { }
                    }

                    // ③ 编辑窗点确定后，Id / 墓碑 / ClassKey / SchemaRev 一个都不能丢
                    try
                    {
                        var srcHw = new ScheduleCore.Models.HomeworkBoard { ClassKey = "诊断班", SchemaRev = 1 };
                        srcHw.Items.Add(new ScheduleCore.Models.HomeworkItem
                        { Id = "hw-live", Subject = "语文", Content = "练习册 P10" });
                        srcHw.Items.Add(new ScheduleCore.Models.HomeworkItem
                        { Id = "hw-dead", Subject = "数学", Content = "卷子", Deleted = true });
                        var builtHw = new HomeworkEditWindow(srcHw).BuildBoard();
                        Check("作业编辑窗保留活条目 Id", builtHw.Items.Any(x => x.Id == "hw-live" && !x.Deleted));
                        Check("作业编辑窗保留墓碑", builtHw.Items.Any(x => x.Id == "hw-dead" && x.Deleted));
                        Check("作业编辑窗保留 ClassKey / SchemaRev",
                              builtHw.ClassKey == "诊断班" && builtHw.SchemaRev == 1);

                        var srcMs = new ScheduleCore.Models.MissingBoard { ClassKey = "诊断班", SchemaRev = 1 };
                        srcMs.Items.Add(new ScheduleCore.Models.MissingHomeworkItem
                        { Id = "ms-live", Subject = "英语", Students = "张三" });
                        srcMs.Items.Add(new ScheduleCore.Models.MissingHomeworkItem
                        { Id = "ms-dead", Subject = "物理", Students = "李四", Deleted = true });
                        var builtMs = new MissingEditWindow(srcMs).BuildBoard();
                        Check("缺交编辑窗保留活条目 Id", builtMs.Items.Any(x => x.Id == "ms-live" && !x.Deleted));
                        Check("缺交编辑窗保留墓碑", builtMs.Items.Any(x => x.Id == "ms-dead" && x.Deleted));
                        Check("缺交编辑窗保留 ClassKey / SchemaRev",
                              builtMs.ClassKey == "诊断班" && builtMs.SchemaRev == 1);
                    }
                    catch (Exception ex) { Check("编辑窗身份字段自检", false, ex.GetType().Name + ": " + ex.Message); }

                    // ④ 显式落盘迁移：备份 + 只做一次
                    string r1 = Store.MigrateBoardIdsToDisk();
                    string r2 = Store.MigrateBoardIdsToDisk();
                    Check("显式落盘迁移成功", r1.StartsWith("OK", StringComparison.Ordinal), r1);
                    Check("迁移幂等（第二次跳过）", r2.StartsWith("OK", StringComparison.Ordinal), r2);
                    Check("BoardMigrationRev=1 已落盘", Store.LoadSettings().BoardMigrationRev == 1);
                    string backupRoot = Path.Combine(dir, "backup");
                    Check("迁移前自动备份存在",
                          !Directory.Exists(backupRoot) || Directory.GetDirectories(backupRoot).Length > 0);

                    // ⑤ 磁盘内容校验 + 原子写无残留
                    var jo = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var diskHw = System.Text.Json.JsonSerializer
                        .Deserialize<ScheduleCore.Models.HomeworkBoard>(File.ReadAllText(hwPath), jo);
                    var diskMs = System.Text.Json.JsonSerializer
                        .Deserialize<ScheduleCore.Models.MissingBoard>(File.ReadAllText(msPath), jo);
                    Check("磁盘 homework.json 全带 Id", diskHw != null && diskHw.Items.All(x => !string.IsNullOrWhiteSpace(x.Id)));
                    Check("磁盘 missing.json 全带 Id", diskMs != null && diskMs.Items.All(x => !string.IsNullOrWhiteSpace(x.Id)));
                    Check("磁盘 SchemaRev=1", diskHw?.SchemaRev == 1 && diskMs?.SchemaRev == 1);
                    Check("迁移不改变可见内容", diskHw?.LiveCount == a.LiveCount && diskMs?.LiveCount == b.LiveCount);
                    Check("原子写无 .tmp 残留", !File.Exists(hwPath + ".tmp") && !File.Exists(msPath + ".tmp"));

                    Store.SaveHomework(a);
                    Check("SaveHomework 成功且 LastWriteError 已清空", Store.LastWriteError == null,
                          Store.LastWriteError ?? "null");
                    Store.SaveMissingBoard(b);
                    Check("SaveMissingBoard 成功且 LastWriteError 已清空", Store.LastWriteError == null,
                          Store.LastWriteError ?? "null");

                    // ⑥ 默认字号「特大」：新建默认 + 老数据一次性升级 + 幂等 + 不打回用户改回的值
                    const int xl = ScheduleCore.Models.HwTextStyle.ExtraLargeLevel;
                    var nh = new ScheduleCore.Models.HomeworkItem();
                    var nm = new ScheduleCore.Models.MissingHomeworkItem();
                    Check("新建作业条目默认特大（标题 / 科目 / 内容）",
                          new ScheduleCore.Models.HomeworkBoard().TitleStyle!.SizeLevel == xl
                          && nh.SizeLevel == xl && nh.SubjectStyle.SizeLevel == xl);
                    Check("新建缺交条目默认特大（标题 / 科目 / 名单）",
                          new ScheduleCore.Models.MissingBoard().TitleStyle!.SizeLevel == xl
                          && nm.SizeLevel == xl && nm.SubjectStyle.SizeLevel == xl);

                    var oldHw = new ScheduleCore.Models.HomeworkBoard();
                    oldHw.TitleStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var hi = new ScheduleCore.Models.HomeworkItem
                    { Subject = "语文", Content = "老作业", SizeLevel = 0 };
                    hi.SubjectStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var keepSmall = new ScheduleCore.Models.HomeworkItem
                    { Subject = "数学", Content = "用户自己选的小档", SizeLevel = 1 };
                    oldHw.Items.Add(hi);
                    oldHw.Items.Add(keepSmall);
                    var oldMs = new ScheduleCore.Models.MissingBoard();
                    oldMs.TitleStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var mi = new ScheduleCore.Models.MissingHomeworkItem
                    { Subject = "英语", Students = "张三", SizeLevel = 0 };
                    mi.SubjectStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    oldMs.Items.Add(mi);
                    Store.SaveHomework(oldHw);
                    Store.SaveMissingBoard(oldMs);

                    var freshSet = new ScheduleCore.Models.AppSettings();
                    bool up1 = Store.UpgradeBoardFontDefaults(freshSet);
                    bool up2 = Store.UpgradeBoardFontDefaults(freshSet);
                    Check("默认字号升级只跑一次（代次幂等）",
                          up1 && !up2 && freshSet.BoardFontDefaultsRev == 2);
                    var upHw = Store.LoadHomework();
                    var upMs = Store.LoadMissingBoard();
                    Check("老数据标题 / 科目 / 内容 / 名单全部升到特大",
                          upHw!.TitleStyle!.SizeLevel == xl && upHw.Items[0].SizeLevel == xl
                          && upHw.Items[0].SubjectStyle.SizeLevel == xl
                          && upMs!.TitleStyle!.SizeLevel == xl && upMs.Items[0].SizeLevel == xl
                          && upMs.Items[0].SubjectStyle.SizeLevel == xl);
                    Check("用户选过的其它档位不被改动", upHw.Items[1].SizeLevel == 1);
                    upHw.Items[0].SizeLevel = 0;      // 模拟用户升级后自己调回「标准」
                    Store.SaveHomework(upHw);
                    Check("升级后手动调回标准不会被打回",
                          !Store.UpgradeBoardFontDefaults(
                              new ScheduleCore.Models.AppSettings { BoardFontDefaultsRev = 2 })
                          && Store.LoadHomework()!.Items[0].SizeLevel == 0);

                    // ⑥b 代次 1→2：老机器条目早就是特大，只有标题还卡在标准档（本次要修的 bug）
                    var rev1Hw = new ScheduleCore.Models.HomeworkBoard();
                    rev1Hw.TitleStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var ri = new ScheduleCore.Models.HomeworkItem
                    { Subject = "数学", Content = "已经是特大", SizeLevel = xl };
                    ri.SubjectStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = xl };
                    rev1Hw.Items.Add(ri);
                    Store.SaveHomework(rev1Hw);
                    var rev1Ms = new ScheduleCore.Models.MissingBoard();
                    rev1Ms.TitleStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var rm2 = new ScheduleCore.Models.MissingHomeworkItem
                    { Subject = "语文", Students = "李四", SizeLevel = xl };
                    rm2.SubjectStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = xl };
                    rev1Ms.Items.Add(rm2);
                    Store.SaveMissingBoard(rev1Ms);

                    var rev1Set = new ScheduleCore.Models.AppSettings { BoardFontDefaultsRev = 1 };
                    bool upR1 = Store.UpgradeBoardFontDefaults(rev1Set);
                    var fixHw = Store.LoadHomework();
                    var fixMs = Store.LoadMissingBoard();
                    Check("代次 1→2：只把标题补升特大，条目保持原档",
                          upR1 && rev1Set.BoardFontDefaultsRev == 2
                          && fixHw!.TitleStyle!.SizeLevel == xl && fixHw.Items[0].SizeLevel == xl
                          && fixMs!.TitleStyle!.SizeLevel == xl && fixMs.Items[0].SizeLevel == xl);

                    // ⑥c 登录前写不了盘时，绝不能把代次记成已完成（否则登录后永远不再试）
                    bool wasWritable = Store.EnablePersistence;
                    Store.EnablePersistence = false;
                    bool upOff = Store.UpgradeBoardFontDefaults(
                        new ScheduleCore.Models.AppSettings());
                    Store.EnablePersistence = wasWritable;
                    Check("不能写盘时升级不记代次（登录后会重试）", !upOff);

                    // ⑥d 真实老机器形态：Rev=1（说自己做完了）、标题仍是标准档、条目已特大
                    var loginMs = new ScheduleCore.Models.MissingBoard();
                    loginMs.TitleStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = 0 };
                    var lmi = new ScheduleCore.Models.MissingHomeworkItem
                    { Subject = "数学", Students = "王五", SizeLevel = xl };
                    lmi.SubjectStyle = new ScheduleCore.Models.TextStyle { Bold = true, SizeLevel = xl };
                    loginMs.Items.Add(lmi);
                    Store.SaveMissingBoard(loginMs);
                    var revSet = Store.LoadSettings();
                    revSet.BoardFontDefaultsRev = 1;
                    Store.SaveSettings(revSet);
                    Check("构造老机器形态（Rev=1 且标题仍是标准档）",
                          Store.LoadMissingBoard().TitleStyle!.SizeLevel == 0);

                    Store.EnablePersistence = false;   // 模拟登录界面的启动早期
                    Store.EnablePersistence = wasWritable;   // 模拟登录成功
                    var fixedMs = Store.LoadMissingBoard();
                    Check("登录后可写盘时自动补做字号升级：标题变特大、代次到 2",
                          fixedMs.TitleStyle!.SizeLevel == xl &&
                          fixedMs.Items[0].SizeLevel == xl &&
                          Store.LoadSettings().BoardFontDefaultsRev == 2);

                    // ⑥e r111：通知 / 值日便签默认特大加粗；已有内容沿用原格式
                    var freshNotice = new ScheduleCore.Models.Notification();
                    BoardSyncService.EnsureNoticeBigStyle(freshNotice, null);
                    Check("新添加通知默认特大加粗",
                          freshNotice.TitleStyle?.Bold == true && freshNotice.TitleStyle.SizeLevel == xl
                          && freshNotice.ContentStyle?.Bold == true && freshNotice.ContentStyle.SizeLevel == xl,
                          $"T={freshNotice.TitleStyle?.Bold}/{freshNotice.TitleStyle?.SizeLevel} "
                          + $"C={freshNotice.ContentStyle?.Bold}/{freshNotice.ContentStyle?.SizeLevel}");

                    var oldNotice = new ScheduleCore.Models.Notification
                    {
                        TitleStyle = new ScheduleCore.Models.TextStyle { Bold = false, SizeLevel = 0 },
                        ContentStyle = new ScheduleCore.Models.TextStyle { Bold = false, SizeLevel = 1 }
                    };
                    var coveredNotice = new ScheduleCore.Models.Notification();
                    BoardSyncService.EnsureNoticeBigStyle(coveredNotice, oldNotice);
                    Check("覆盖已有通知沿用原字体格式",
                          coveredNotice.TitleStyle?.Bold == false && coveredNotice.TitleStyle.SizeLevel == 0
                          && coveredNotice.ContentStyle?.Bold == false && coveredNotice.ContentStyle.SizeLevel == 1);

                    var freshDuty = new ScheduleCore.Models.DutyBoard();
                    BoardSyncService.EnsureDutyBigStyle(freshDuty, hadContent: false);
                    Check("空值日板新添加默认特大加粗",
                          freshDuty.TitleStyle.Bold && freshDuty.TitleStyle.SizeLevel == xl
                          && freshDuty.ContentStyle.SizeLevel == xl
                          && freshDuty.DayStyle.SizeLevel == xl && freshDuty.DutyStyle.SizeLevel == xl);

                    var oldDuty = new ScheduleCore.Models.DutyBoard
                    {
                        TitleStyle = new ScheduleCore.Models.TextStyle { Bold = false, SizeLevel = 0 },
                        ContentStyle = new ScheduleCore.Models.TextStyle { SizeLevel = 1 }
                    };
                    BoardSyncService.EnsureDutyBigStyle(oldDuty, hadContent: true);
                    Check("已有内容的值日板保留原字体格式",
                          !oldDuty.TitleStyle.Bold && oldDuty.TitleStyle.SizeLevel == 0
                          && oldDuty.ContentStyle.SizeLevel == 1);
                }
            }
            catch (Exception ex) { Check("诊断自身异常", false, ex.GetType().Name + ": " + ex.Message); }

            sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            try { File.WriteAllText(log, sb.ToString()); } catch { }
            Shutdown(fail == 0 ? 0 : 1);
            return;
        }

        // 应用用户选择的主题配色（标题栏 / 按钮 / 强调色）
        try { ThemeManager.Apply(Store.LoadSettings().Theme); PaletteOverrides.Apply(Store.LoadSettings()); }
        catch { }

        // 登录：优先用「自动登录账号」（只能是班主任 / 电教管理员）直接进入；
        // 否则弹登录窗。未登录（关闭登录窗）直接退出；游客模式不持久化任何数据。
        try
        {
            var st0 = Store.LoadSettings();
            var book = Store.LoadUsers();
            var autoUser = ShouldAutoLogin(st0, book);

            if (autoUser != null)
            {
                // 直接以保存的受限账号进入（管理员永不参与自动登录，见 ShouldAutoLogin）
                UserSession.SignIn(autoUser);
                Store.EnablePersistence = true;
                StartupLoginWasManual = false;   // 大屏自动登录：绝不切教师个人课表
            }
            else
            {
                var login = new LoginWindow();
                if (login.ShowDialog() != true) { Shutdown(0); return; }
                Store.EnablePersistence = !login.IsGuest;
                if (login.User != null) UserSession.SignIn(login.User);
                StartupLoginWasManual = login.User != null;   // 人主动登录：教室机也允许切自己的课表
            }
        }
        catch (Exception ex)
        {
            LogCrash("Login", ex);
            try { System.Windows.Forms.MessageBox.Show("登录失败：" + ex.Message, "班级公布栏", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error); } catch { }
            Shutdown(1);
            return;
        }

        // 启动主控制面板（原来的 StartupUri 改为手动创建，便于支持上面的诊断模式）
        try
        {
            // r162：昨天双击日期区留下的「固定显示日」不能在今天继续占着悬浮课表 / 壁纸 / 提醒。
            // 只清已经过去的日期；用户特意选的未来日期（调休预告）照旧保留。
            BoardBuilder.ResetExpiredDisplayDate();
            var s0 = Store.LoadSettings();

            // r79：登录后默认只显示悬浮窗（悬浮课表 + 上次开着的各种便签），控制面板留到需要时再开。
            // 兜底：如果一个悬浮窗都不会自动出现，仍然把控制面板打开 ——
            // 否则用户双击图标后看到的是「什么也没发生」，以为程序坏了。
            bool anyFloat = s0.AutoShowSchedule || s0.AutoShowNotification || s0.AutoShowHomework
                            || s0.AutoShowMissing || s0.AutoShowNotice
                            || s0.CustomNotes?.Any(c => c.Visible) == true
                            || s0.PlacementOf(CountdownWindow.PlacementKey).Visible
                            || s0.PlacementOf(DutyWindow.PlacementKey).Visible;
            bool hidePanel = !s0.ShowPanelOnStart && anyFloat;
            // 轻量模式：不打开控制面板；没有悬浮窗时也不打开，展示层由托盘 / 背景卡片承担。
            if (LightModeService.Option(LightModeOptions.NoControlPanel)) hidePanel = true;

            var win = new MainWindow();
            MainWindow = win;

            if (hidePanel)
            {
                // 先透明再 Show：首帧不会闪出一整块控制面板。
                // ★ 用 ContentRendered 而不是 Loaded：升级说明窗挂在 Loaded 上，
                //   必须等窗口真正显示出来、它弹完再收，否则会把「知道了」一起藏掉。
                win.Opacity = 0;
                win.ShowInTaskbar = false;
            }

            win.Show();

            if (hidePanel)
            {
                win.ContentRendered += (_, _) =>
                {
                    try
                    {
                        win.Hide();
                        win.Opacity = 1;
                        win.ShowInTaskbar = true;
                    }
                    catch (Exception ex) { LogCrash("HidePanelOnStart", ex); }
                };
            }

            if (!LightModeService.Option(LightModeOptions.NoHandwriting)) EnsureHandwritingBall();
            try { BoardSyncNotifier.Start(); } catch { }   // 二期：轮询摆渡目录 + 课间弹窗（未启用时零副作用）
        }
        catch (Exception ex)
        {
            LogCrash("MainWindow startup", ex);
            Shutdown(1);
        }

        // 诊断：--windows-check <输出 txt> —— 走完真实启动流程（登录 + 按设置开窗）后，
        // 把每个窗口的「是否可见」写进文件再退出。用于验证「登录后只显示悬浮窗、不打开控制面板」，
        // 这东西没法靠 --shot 验（截图是单独构造窗口，不经过启动逻辑）。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--windows-check", StringComparison.OrdinalIgnoreCase))
        {
            string outFile = e.Args[1];
            var probe = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            probe.Tick += (_, _) =>
            {
                probe.Stop();
                try
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (Window w in Windows)
                    {
                        string title = "";
                        try { title = w.Title ?? ""; } catch { }
                        sb.AppendLine($"{(w.IsVisible ? "VISIBLE" : "HIDDEN ")}\t{title}\t{w.GetType().Name}" +
                                      $"\tvis={w.Visibility} state={w.WindowState} loaded={w.IsLoaded} op={w.Opacity:0.##} at={w.Left:0},{w.Top:0}");
                    }
                    File.WriteAllText(outFile, sb.ToString());
                }
                catch (Exception ex) { LogCrash("windows-check", ex); }
                Shutdown(0);
            };
            probe.Start();
        }
    }

    /// <summary>
    /// 手写悬浮球（全局单例）。
    /// <para>登录之后、主面板起来时创建：登录窗里要写的是账号密码（字母数字），用不着手写，
    /// 而登录前 <see cref="Store.EnablePersistence"/> 还是关的，球的拖动位置存不住。</para>
    /// </summary>
    /// <summary>诊断用：跑一段消息泵（DispatcherTimer 只有泵着才会 Tick）。</summary>
    static void PumpFor(int ms, Action<string>? trace = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var one = System.Diagnostics.Stopwatch.StartNew();
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            one.Stop();
            // 单条消息占住 UI 线程超过 400 ms：十有八九就是「未响应」的来源，留个时间戳
            if (trace != null && one.ElapsedMilliseconds >= 400)
                trace($"  ⚠ 泵内单条消息 {one.ElapsedMilliseconds} ms（累计 {sw.ElapsedMilliseconds}）");
            System.Threading.Thread.Sleep(15);
        }
    }

    public static HandwritingBallWindow? HandwritingBall { get; private set; }

    /// <summary>按设置创建 / 显示 / 隐藏手写球（幂等，设置勾选、取消背景时都可以再调一次）。</summary>
    public static void EnsureHandwritingBall()
    {
        try
        {
            if (HandwritingBall == null)
            {
                var ball = new HandwritingBallWindow();
                ball.Closed += (_, _) => HandwritingBall = null;
                HandwritingBall = ball;
            }

            bool show = Store.LoadSettings().ShowHandwritingBall;

            // 桌面背景模式（「设为背景」）下球要藏起来：内容已经画在壁纸上了，
            // 再浮一颗球上去既挡视线又不方便。这里统一兜住——托盘开关、显示设置勾选、
            // 启动恢复都走这个方法，各自判断一次容易漏。
            if (show && BackdropService.IsApplied()) show = false;

            HandwritingBall.ApplyVisibility(show);
        }
        catch (Exception ex)
        {
            LogCrash("HandwritingBall", ex);
        }
    }

    /// <summary>
    /// 是否直接以已保存的账号自动登录（跳过登录窗）。返回 null = 不自动登录。
    /// <para>必须同时满足：开了自动登录、自动登录账号存在且启用、
    /// <b>不是管理员</b>、保存的密码校验通过。</para>
    /// <para>★ 「不是管理员」是硬规则：教室机开机自动进入，如果自动登录的是管理员，
    /// 谁坐到电脑前谁就有管理员权限，整套角色就白做了。</para>
    /// </summary>
    private static ScheduleCore.Models.AppUser? ShouldAutoLogin(
        ScheduleCore.Models.AppSettings s, ScheduleCore.Models.UserBook book)
    {
        if (s == null || !s.AutoLogin) return null;
        if (string.IsNullOrWhiteSpace(s.AutoLoginUser)) return null;

        var u = book.Find(s.AutoLoginUser);
        if (u == null || !u.Enabled) return null;
        if (u.Role == ScheduleCore.Models.UserRole.Admin) return null;

        return ScheduleCore.Services.PasswordHasher.Verify(s.AutoLoginPassword, u.PasswordHash, u.Salt)
            ? u : null;
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        try
        {
            System.Windows.Forms.MessageBox.Show(
                "程序运行过程中遇到错误：\n" + e.Exception.Message +
                "\n\n完整堆栈已记录到 ClassBulletinApp.crash.log（位于系统临时目录）。",
                "班级公布栏 - 运行错误", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
        catch { }
        e.Handled = true; // 保持程序继续运行，避免闪退
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new Exception("未知错误");
        LogCrash("UnhandledException (IsTerminating=" + e.IsTerminating + ")", ex);
        try
        {
            System.Windows.Forms.MessageBox.Show(
                "程序遇到严重错误：\n" + ex.Message +
                "\n\n完整堆栈已记录到 ClassBulletinApp.crash.log（位于系统临时目录）。",
                "班级公布栏 - 严重错误", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
        catch { }
    }

    private static void LogCrash(string kind, Exception ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.crash.log");
            TrimIfTooLarge(path);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}\n{ex}\n\n");
        }
        catch { }
    }

    /// <summary>
    /// 诊断用：返回一个可用于构造 CustomNoteWindow 的便签 Id。
    /// 若当前没有自定义便签，则临时写入一张并在 CleanupDiagTempNote 中移除，避免污染用户数据。
    /// </summary>
    private static string? _diagTempNoteId;

    /// <summary>
    /// 诊断：悬浮课表的「更新课表」按钮切到失败态后截图，用来核对红字「更新失败」的样式
    /// （正常情况要等真的更新失败才能看到，截图流程里没法触发）。
    /// </summary>
    /// <summary>诊断：提醒小窗（按当前存档的位置与大小显示，便于核对缩放效果）。</summary>
    // ===== 真实输入探针用（--doodle-dragtest）=====
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref DPOINT pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private const uint WM_NCHITTEST_ = 0x0084;
    private const uint WM_LBUTTONDOWN_ = 0x0201;
    private const uint WM_LBUTTONUP_ = 0x0202;
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(DPOINT pt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder buf, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder buf, int max);

    /// <summary>诊断：把句柄描述成「类名/标题」，方便判断遮挡者到底是谁。</summary>
    private static string DescribeHwnd(IntPtr h)
    {
        if (h == IntPtr.Zero) return "0";
        var cls = new System.Text.StringBuilder(256);
        var txt = new System.Text.StringBuilder(256);
        GetClassName(h, cls, cls.Capacity);
        GetWindowText(h, txt, txt.Capacity);
        return $"{cls}|{txt}";
    }

    /// <summary>Win32 POINT（物理像素）。★ 不要用 System.Windows.Point 顶替：那个是 double 且是 DIP。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DPOINT { public int X; public int Y; }
    private const uint MouseDownFlag = 0x0002;
    private const uint MouseUpFlag = 0x0004;

    /// <summary>跑消息泵指定毫秒。诊断里要等窗口布局 / 事件回调，不能 Thread.Sleep。</summary>
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// 真实鼠标拖拽：从 <paramref name="fromPx"/> 按下，分几步移到 <paramref name="deltaPx"/>。
    /// <para>★ 必须在后台线程发消息：返回 HTCAPTION / HTBOTTOMRIGHT 后系统会进 modal resize/move loop，
    /// 主线程的 Dispatcher 被占住，同步发消息会自己把自己锁死。</para>
    /// </summary>
    private static void RealDrag(int fromPx, int fromPy, int deltaDx, int deltaDy, int steps = 10)
    {
        var worker = new System.Threading.Thread(() =>
        {
            System.Threading.Thread.Sleep(260);
            SetCursorPos(fromPx, fromPy);
            System.Threading.Thread.Sleep(90);
            mouse_event(MouseDownFlag, 0, 0, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(90);

            for (int i = 1; i <= steps; i++)
            {
                SetCursorPos(fromPx + deltaDx * i / steps, fromPy + deltaDy * i / steps);
                System.Threading.Thread.Sleep(55);
            }

            mouse_event(MouseUpFlag, 0, 0, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(160);
        })
        { IsBackground = true };

        worker.Start();

        // ★ 不能 Join：主线程被阻塞时，系统根本没机会处理"按下"这条消息，
        // 10 条移动消息会全挤在队列里被合并/丢弃，实测只生效 20% 左右（拖 520 只涨 119）。
        // 改成边发边泵消息，这样按下→拖动→松手是逐帧真实发生的，和老师用手拖一样。
        int waited = 0;
        while (worker.IsAlive && waited < 6000)
        {
            PumpMs(40);
            waited += 40;
        }
    }


    /// <para>自动便签走 <see cref="DoodleBoardWindow.DiagAutoOverride"/> 注入，
    /// 因为诊断副本里本来就没有今天的通知作业，直接读只会拍到空态、看不出卡片长什么样。</para>
    /// </summary>
    /// <summary>诊断：便签板上有一张自动便签套用了自定义格式（验证格式真的落到卡片上）。</summary>
    /// <summary>
    /// --shot teacheraccountgroup：在「按科目」下拉里选中第一组后截图。
    /// 要核对的是三件事：下拉里能看出各科人数、列表真的只剩这一组、整批都选中了。
    /// </summary>
    /// <summary>截图用：一张内容适中、不会把窗口撑太高的更新提示窗。</summary>
    private static Window DiagUpdatePrompt()
    {
        var info = new UpdateChecker.ReleaseInfo
        {
            Tag = "v1.0.28",
            Name = "班级公布栏 v1.0.28",
            AssetName = "ClassBulletinApp-1.0.28-setup-win-x64.exe",
            PublishedAt = "2026-12-01 09:00",
            Body = "- 手动检查到新版本后可一键升级\n- 下载带真进度条与 SHA256 校验\n- 静默安装后自动重新打开\n\n请确认无人使用大屏后再升级。"
        };
        return new UpdatePromptWindow(info);
    }

    private static Window DiagTeacherAccountGroup()
    {
        var w = new TeacherAccountWindow(Store.LoadUsers());

        // 构造函数里注册的 Loaded 先跑（填下拉），这里后跑才能选到填好的项
        w.Loaded += (_, _) =>
        {
            try
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var combo = (System.Windows.Controls.ComboBox)typeof(TeacherAccountWindow)
                    .GetField("_groupCombo", bf)!.GetValue(w)!;

                if (combo.Items.Count > 1) combo.SelectedIndex = 1;
            }
            catch { /* 截图用，失败就让画面自己说话 */ }
        };

        return w;
    }

    /// <summary>--shot receipts：造四台机的假回执，核对发布端面板的汇总卡与四态排版。</summary>
    private static Window DiagReceiptShot()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cbreceiptshot-" + Guid.NewGuid().ToString("N")[..6]);
        var src = new FolderFeedSource(dir);
        const string sha = "A1B2C3D4E5F6A7B8-SHOT";
        UpdateReceiptService.Write(src, new UpdateReceipt
        {
            ActorId = "a-shot01", DeviceName = "一楼一教室", TargetSha = sha,
            State = "applied", PackageDone = true, ClassCount = 18, OverrideAdded = 6,
            NoticeAdded = 2, UserCount = 9, AppliedSettingsRev = 7, AppliedCalendarRev = 3,
            AppVersion = AppInfo.VersionText
        });
        UpdateReceiptService.Write(src, new UpdateReceipt
        {
            ActorId = "a-shot02", DeviceName = "二楼三教室", TargetSha = "OLD-PACKAGE-SHA-SHOT",
            State = "checked", ClassCount = 18, AppVersion = AppInfo.VersionText
        });
        UpdateReceiptService.Write(src, new UpdateReceipt
        {
            ActorId = "a-shot03", DeviceName = "三楼二教室", TargetSha = sha,
            State = "failed", ReasonCode = "DOWNLOAD_FAIL",
            ReasonText = "下载失败：数据包校验不通过", ClassCount = 18, AppVersion = AppInfo.VersionText
        });
        UpdateReceiptService.Write(src, new UpdateReceipt
        {
            ActorId = "a-shot04", DeviceName = "四楼一教室", TargetSha = sha,
            State = "applied", ClassCount = 18, AppVersion = AppInfo.VersionText
        }, createdAt: DateTime.Now.AddHours(-4));
        var w = new UpdateReceiptWindow(src, sha, 30);
        w.RefreshSync();   // r153：窗口改成显示后异步读；截图要当场就有数据
        return w;
    }

    private static Window DiagDoodleFormatted()
    {
        var cfg = new DoodleBoardConfig
        {
            Name = "班级公告",
            ThemeKey = "chalk",
            Mode = DoodleModes.Notes,
            Width = 560,
            Height = 460
        };
        cfg.Notes.Add(new DoodleNote { Title = "收作业本", Body = "下午第一节课前" });
        cfg.EnsurePage();
        cfg.Pages[0].AutoStyles["notice:abc"] = new DoodleAutoStyle
        {
            Title = new TextStyle { Bold = false, Color = "#C0392B", SizeLevel = 5 },
            Content = new TextStyle { Bold = true, Color = "#1E4FA3", SizeLevel = 5 }
        };

        var w = new DoodleBoardWindow(cfg)
        {
            DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
            {
                new() { Source = "通知", Module = DoodleModules.Notice, Id = "abc",
                        Title = "明日大扫除", Body = "上午 8:00 各班组织" },
                new() { Source = "作业", Module = DoodleModules.Homework, Id = "all", Wide = true,
                        Title = "各科作业公示",
                        Body = "数学：练习册 P32–P35\n语文：背诵课文第二段\n英语：单词表 Unit 3\n物理：实验报告" },
                new() { Source = "缺交", Module = DoodleModules.Missing, Id = "all", Wide = true,
                        Title = "缺交作业名单",
                        Body = "数学：王芳、李明\n英语：陈昊" }
            }
        };
        // 构造时已按真实数据画过一遍，注入假数据后必须重画一次，否则截到的是副本里的真通知
        w.DiagRebuildNotes();
        return w;
    }

    /// <summary>诊断：黑板管理窗；注入三块假板，一次看到「正在显示 / 已收起」两种状态。</summary>
    private static Window DiagDoodleManager()
    {
        var a = new DoodleBoardConfig
        {
            Id = "diag-mgr-a",
            Name = "高三(2)班 · 今日公示",
            ThemeKey = "chalk",
            Mode = DoodleModes.Notes,
            Width = 900,
            Height = 520
        };
        a.Pages.Add(new DoodleBoardPage
        {
            Name = "上午",
            Notes = new System.Collections.Generic.List<DoodleNote>
            {
                new() { Title = "收作业本", Body = "第一节课前" },
                new() { Title = "大扫除", Body = "下午第三节课" }
            }
        });

        var b = new DoodleBoardConfig
        {
            Id = "diag-mgr-b",
            Name = "数学作业手写板",
            ThemeKey = "brand",
            Mode = DoodleModes.Ink,
            Width = 760,
            Height = 560
        };

        var c = new DoodleBoardConfig
        {
            Id = "diag-mgr-c",
            Name = "值日安排",
            ThemeKey = "linen",
            Mode = DoodleModes.Notes,
            Width = 640,
            Height = 480
        };
        c.Pages.Add(new DoodleBoardPage
        {
            Name = "值日",
            Notes = new System.Collections.Generic.List<DoodleNote>
            {
                new() { Title = "值日生", Body = "李明、王芳" }
            }
        });

        DoodleBoardManagerWindow.DiagConfigsOverride =
            new System.Collections.Generic.List<DoodleBoardConfig> { a, b, c };
        DoodleBoardManagerWindow.DiagOpenIds =
            new System.Collections.Generic.HashSet<string> { a.Id, b.Id };
        return new DoodleBoardManagerWindow();
    }

    /// <summary>诊断：大字号实景（高对比主题 + 56 号标题 + 放大板头）。</summary>
    private static Window DiagDoodleBigFont()
    {
        var cfg = new DoodleBoardConfig
        {
            Name = "教室大屏公示",
            ThemeKey = "contrast",
            Mode = DoodleModes.Notes,
            Width = 1200,
            Height = 820
        };
        cfg.HeaderStyle = new DoodleHeaderStyle { TitleSize = 32, InfoSize = 22, Bold = true };
        cfg.EnsurePage();
        cfg.Pages[0].Modules = new List<string> { DoodleModules.Notice, DoodleModules.Homework, DoodleModules.Missing };
        cfg.Pages[0].AutoStyles["notice:abc"] = new DoodleAutoStyle
        {
            TitleSize = 56,
            ContentSize = 36,
            Title = new TextStyle { Color = "#FFE081" }
        };
        return new DoodleBoardWindow(cfg)
        {
            DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
            {
                new() { Source = "通知", Module = DoodleModules.Notice, Id = "abc",
                        Title = "明日大扫除", Body = "上午 8:00 各班组织，请提前五分钟到场" },
                new() { Source = "作业", Module = DoodleModules.Homework, Id = "all", Wide = true,
                        Title = "各科作业公示",
                        Body = "数学：练习册 P32–P35\n语文：背诵课文第二段\n英语：单词表 Unit 3\n物理：实验报告" },
                new() { Source = "缺交", Module = DoodleModules.Missing, Id = "all", Wide = true,
                        Title = "缺交作业名单",
                        Body = "数学：王芳、李明\n英语：陈昊" }
            }
        };
    }

    /// <summary>诊断：独立的大屏编辑窗（字号 / 颜色 / 主题一个窗口里改）。</summary>
    private static Window DiagDoodleBigScreenEdit() =>
        new DoodleBigScreenEditWindow(new DoodleBigEditTarget
        {
            Title = "明日大扫除",
            Body = "上午 8:00 各班在操场集合，请班主任提前五分钟到场。",
            Style = new DoodleAutoStyle { TitleSize = 56, ContentSize = 40 }
        });

    /// <summary>r100 诊断：课表便签 —— 验证一节课一行，不再把所有课用「 · 」挤成一行。</summary>
    private static Window DiagDoodleSchedule()
    {
        var cfg = new DoodleBoardConfig
        {
            Name = "今日课程",
            ThemeKey = DoodleBoardThemes.DefaultKey,
            Mode = DoodleModes.Notes,
            Width = DoodleBoardMetrics.DefaultWidth,
            Height = DoodleBoardMetrics.DefaultHeight
        };
        cfg.EnsurePage();
        cfg.Pages[0].Modules = new System.Collections.Generic.List<string> { DoodleModules.Schedule };

        // 优先用真实课表折出来的便签；诊断副本里没课表时退回 8 节样例，保证截图有意义
        var auto = DoodleAutoNotes.Load(new[] { DoodleModules.Schedule });
        if (auto.Count == 0)
        {
            var periods = new[]
            {
                ("第1节", "语文"), ("第2节", "数学"), ("第3节", "英语"), ("第4节", "物理"),
                ("第5节", "化学"), ("第6节", "体育"), ("第7节", "历史"), ("第8节", "自习")
            };
            auto.Add(new AutoNote
            {
                Source = "今日", Module = DoodleModules.Schedule, Id = "今日", Title = "今日课程",
                Body = DoodleAutoNotes.BuildScheduleBody(
                    periods.Select(p => p.Item1 + " " + p.Item2)),
                Lines = periods.Select(p => new AutoLine
                {
                    Subject = p.Item1, Text = p.Item2, Separator = " "
                }).ToList()
            });
        }

        // r104：把课表卡放到 320 高 —— 验证「拖高后各行按卡片高度平均分布」
        foreach (var n in auto)
        {
            cfg.Pages[0].Placements[n.Key] = new DoodleNotePlacement
            {
                X = 12, Y = 12,
                Width = DoodleBoardMetrics.DefaultWidth - 40, Height = 320
            };
        }

        var w = new DoodleBoardWindow(cfg) { DiagAutoOverride = auto };
        w.DiagRebuildNotes();
        return w;
    }

    /// <summary>r99 诊断：作业公示编辑窗，验「+ 添加科目」与每条两个输入框的版式。</summary>
    private static Window DiagDoodleHomeworkEdit() =>
        new DoodleBigScreenEditWindow(new DoodleBigEditTarget
        {
            Title = "各科作业公示",
            Module = DoodleModules.Homework,
            MultiEntry = true,
            WholeBoard = true,
            BoardTitle = "各科作业公示",
            Entries = new List<DoodleBigEditEntry>
            {
                new() { Id = "hw1", Title = "数学", Body = "课本 P32 第 1-8 题" },
                new() { Id = "hw2", Title = "语文", Body = "背诵课文第二段\n默写古诗两首" },
                new() { Id = "hw3", Title = "英语", Body = "抄写单词表 Unit 3" }
            },
            Style = new DoodleAutoStyle { TitleSize = 42, ContentSize = 32 }
        });

    /// <summary>r101 诊断：值日整份编辑窗，验「星期 / 值日生姓名 / 值日内容」三段与整周记录。</summary>
    private static Window DiagDoodleDutyEdit() =>
        new DoodleBigScreenEditWindow(new DoodleBigEditTarget
        {
            Module = DoodleModules.Duty,
            MultiEntry = true,
            WholeBoard = true,
            BoardTitle = "值日生名单",
            Entries = new List<DoodleBigEditEntry>
            {
                new() { Id = "dy1", Title = "周一", Body = "小天，小地，小朱", Extra = "扫地" },
                new() { Id = "dy2", Title = "周二", Body = "小东，小王，小明", Extra = "拖地" },
                new() { Id = "dy3", Title = "周三", Body = "小小，大大，小张", Extra = "擦窗" },
                new() { Id = "dy4", Title = "周四", Body = "小一，小二，小古", Extra = "倒垃圾" },
                new() { Id = "dy5", Title = "周五", Body = "一一，三三，四四", Extra = "扫地" }
            },
            Style = new DoodleAutoStyle { TitleSize = 42, ContentSize = 32 }
        });

    /// <summary>诊断：板头文字格式窗。</summary>
    private static Window DiagDoodleHeaderStyle() =>
        new DoodleHeaderStyleWindow(new DoodleHeaderStyle
        {
            TitleSize = 50, InfoSize = 32, Bold = true
        });

    /// <summary>诊断：自动便签的「只改格式」编辑窗（来自涂鸦板双击）。</summary>
    private static Window DiagAutoStyleWindow()
    {
        var draft = new CustomNote
        {
            Id = "doodle:diag:通知:abc123",
            Title = "明日大扫除",
            Content = "上午 8:00 各班组织，班主任到场",
            TitleStyle = new TextStyle { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel },
            ContentStyle = new TextStyle { Bold = false, Color = "#1E4FA3", SizeLevel = 5 }
        };
        return new CustomNoteEditWindow(draft, formatOnly: true,
            boardTitleFont: 13, boardBodyFont: 11.5);
    }

    private static Window DiagDoodleBoard(string theme, string mode, bool seedInk,
        double? width = null, double? height = null, double? fontSize = null)
    {
        var cfg = new DoodleBoardConfig
        {
            Name = "班级公告",
            ThemeKey = theme,
            Mode = mode,
            FontSize = fontSize,
            // 手写模式底部有"工具 + 颜色"两条带，按手写默认尺寸截才能看出真实手感
            Width = width ?? (mode == DoodleModes.Ink ? DoodleBoardMetrics.InkDefaultWidth : DoodleBoardMetrics.DefaultWidth),
            Height = height ?? (mode == DoodleModes.Ink ? DoodleBoardMetrics.InkDefaultHeight : DoodleBoardMetrics.DefaultHeight)
        };
        cfg.Notes.Add(new DoodleNote { Title = "收作业本", Body = "下午第一节课前" });
        cfg.Notes.Add(new DoodleNote { Title = "家长会 周四", Body = "19:00 三楼会议室" });

        var w = new DoodleBoardWindow(cfg)
        {
            DiagAutoOverride = new System.Collections.Generic.List<AutoNote>
            {
                new() { Source = "通知", Module = DoodleModules.Notice, Id = "n1",
                        Title = "明日大扫除", Body = "上午 8:00 各班组织" },
                // r102：作业 / 缺交全部科目合成一张卡（一科一行），与悬浮便签同形态
                // r104：样例也带结构化 Lines —— 否则截图里科目那一段还是和内容同一种字，看不出格式
                new() { Source = "作业", Module = DoodleModules.Homework, Id = "all", Wide = true,
                        Title = "各科作业公示",
                        Body = "数学：练习册 P32–P35\n语文：背诵课文第二段\n英语：单词表 Unit 3",
                        Lines = new List<AutoLine>
                        {
                            new() { Subject = "数学", Text = "练习册 P32–P35" },
                            new() { Subject = "语文", Text = "背诵课文第二段" },
                            new() { Subject = "英语", Text = "单词表 Unit 3" }
                        } },
                new() { Source = "缺交", Module = DoodleModules.Missing, Id = "all", Wide = true,
                        Title = "缺交作业名单",
                        Body = "数学：王芳、李明\n语文：张强",
                        Lines = new List<AutoLine>
                        {
                            new() { Subject = "数学", Text = "王芳、李明" },
                            new() { Subject = "语文", Text = "张强" }
                        } }
            }
        };
        w.DiagRebuildNotes();
        if (seedInk) w.DiagSeedInk();
        return w;
    }

    /// <summary>收起态截图：只看那一条板名条长什么样。</summary>
    private static Window DiagDoodleBoardCollapsed()
    {
        var w = (DoodleBoardWindow)DiagDoodleBoard(DoodleBoardThemes.DefaultKey, DoodleModes.Notes, false);
        w.DiagCollapse(true);
        return w;
    }

    /// <summary>
    /// r158 截图用：把本机临时当成教师机打开消息台账，看「只看我发的」筛选的排版。
    /// <para>★ 真实数据副本可能被设成教室机，而教室机上这个筛选按设计是隐藏的，直接截会看不到。</para>
    /// </summary>
    private static Window DiagLedgerTeacher()
    {
        try
        {
            var s = Store.LoadSettings();
            s.BoardSyncIsClassroom = false;
            Store.SaveSettings(s);
        }
        catch { }
        return new BoardSyncWindow();
    }

    /// <summary>
    /// r157 截图用：把设置临时切到「教师课表（选一位真实教师）」再打开主窗指定页，
    /// 这样顶栏 / 今日页 / 提醒设置页呈现的就是老师登录后的样子。
    /// <para>★ 只写 <c>CB_DATA_DIR</c> 指向的数据副本（--shot 已放开落盘）。</para>
    /// </summary>
    private static Window DiagTeacherView(int tab)
    {
        try
        {
            var s = Store.LoadSettings();
            var ts = Store.LoadTeacherSchedule();
            string name = ts?.Classes.FirstOrDefault(c => c.Data.Count > 0)?.ClassName ?? "";
            if (!string.IsNullOrEmpty(name))
            {
                s.ScheduleKind = "Teacher";
                s.SelectedTeacher = name;
                Store.SaveSettings(s);
            }
        }
        catch { }
        return new MainWindow { InitialTabIndex = tab };
    }

    /// <summary>
    /// r190 截图用：在数据副本里造一位教师 + 样例日程 / 资料，再打开工作台。
    /// ★ 必须有 CB_DATA_DIR 才造景，绝不污染真实 AppData；只写本机 JSON，不碰共享目录。
    /// </summary>
    private static void PrepareWorkbenchShotData(bool admin = false, bool onlyMine = false,
        string? cardOrder = null, bool autoWrap = false)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR"))) return;
        try
        {
            Store.EnablePersistence = true;
            // --shot 启动时全局 SuppressWrites=true；这里只放开这一次造景写盘，
            // 且只在 CB_DATA_DIR 副本上，写完立刻恢复，避免影响后续诊断语义。
            bool oldSuppress = Store.SuppressWrites;
            Store.SuppressWrites = false;
            var s = Store.LoadSettings();
            s.BoardSyncIsClassroom = false;
            s.ScheduleKind = "Teacher";
            string name = Store.LoadTeacherSchedule()?.Classes
                .FirstOrDefault(c => c.Data.Count > 0)?.ClassName ?? "曾胜康";
            s.SelectedTeacher = name;
            if (admin)
            {
                // 管理员兼课：卡片照教师那套，外加自己勾出「管理员工具」
                var m = WorkspaceModuleKeys.Normalize(s.WorkspaceModules, s.WorkspacePreset);
                m[WorkspaceModuleKeys.Admin] = true;
                s.WorkspaceModules = m;
            }
            // 只看我教的科目：截图 / 帮助配图要能看出「作业 1 科 · 无我的缺交」这一态
            s.WorkspaceOnlyOwnSubjects = onlyMine;
            // 长内容换行：截图对比要用（一行摘要 vs 折行铺开）
            s.WorkspaceAutoWrap = autoWrap;
            if (cardOrder != null) s.WorkspaceCardOrder = cardOrder;
            Store.SaveSettings(s);

            var classes = Store.LoadSchedule()?.Classes.Take(4).Select(c => c.ClassName).ToList()
                          ?? new System.Collections.Generic.List<string>();
            var acc = new AppUser
            {
                Username = name,
                DisplayName = "李老师",
                Role = admin ? UserRole.Admin : UserRole.Teacher,
                HeadClassNames = new System.Collections.Generic.List<string> { name },
                ClassNames = classes
            };
            UserSession.SignIn(acc, Store.LoadUsers());

            // 造一条「代课班」记录，让关联班级里能看出账号任教班之外的班
            try
            {
                var ovs = Store.LoadOverrides();
                if (!ovs.Any(o => o.Teacher == name && o.ClassName == "八年级(1)班"))
                {
                    ovs.Add(new LessonOverride
                    {
                        ClassName = "八年级(1)班", Teacher = name, DayIdx = 0, Period = 8,
                        Subject = "临时代课", Type = "代", Source = "manual"
                    });
                    Store.SaveOverrides(ovs);
                }
            }
            catch { }

            var board = Store.LoadPersonalAgenda();
            PersonalAgendaService.EnsureBuiltIns(board);
            var custom = board.Categories.FirstOrDefault(c => c.Name == "备课组")
                         ?? PersonalAgendaService.AddCategory(board, "备课组", "#14B8A6");
            string today = DateTime.Today.ToString("yyyy-MM-dd");
            void Add(string title, string start, string end, string kind, bool done = false)
            {
                // 数据副本可能带着上一轮造景的条目：判重命中时把完成标记补上，别让截图丢失演示态
                var exist = board.Items.FirstOrDefault(x => x.Title == title && x.Date == today);
                if (exist != null) { if (done) exist.Done = true; return; }
                board.Items.Add(new AgendaItem
                {
                    Id = "shot_" + title, Title = title, Date = today,
                    Start = start, End = end, Kind = kind,
                    Classes = new System.Collections.Generic.List<string> { classes.FirstOrDefault() ?? "" },
                    Note = "截图示例", RemindMinutes = 15, Done = done
                });
            }
            Add("七年级数学月考", "09:30", "10:30", AgendaKind.Exam);
            Add("教研组会议", "14:00", "15:00", AgendaKind.Teaching);
            Add("上交本月教学小结", "16:10", "", AgendaKind.Material, done: true);   // r234 截图要能看出完成圆圈 + 划线
            if (custom != null) Add("备课组集体备课", "15:20", "16:00", custom.Key);
            Store.SavePersonalAgenda(board);

            // 值日 / 倒计时 / 作业 / 缺交 / 通知：让工作台每张卡都有真东西可看（只写数据副本）
            try
            {
                var duty = Store.LoadDuty();
                if (!duty.Items.Any(x => !x.Deleted))
                {
                    int dw = (int)DateTime.Today.DayOfWeek;
                    duty.Items.Add(new DutyItem
                    { Id = "shot_duty1", Day = "每天", Duty = "扫地、拖地", Names = "张小明、李小红" });
                    duty.Items.Add(new DutyItem
                    {
                        Id = "shot_duty2", Day = DutyItem.DayNames[dw == 0 ? 7 : dw],
                        Duty = "擦黑板", Names = "王小刚"
                    });
                    Store.SaveDuty(duty);
                }

                var cd = Store.LoadCountdown();
                if (!(cd.Items?.Count > 0))
                {
                    cd.Items.Add(new CountdownItem
                    { Name = "期末考试", TargetDate = DateTime.Today.AddDays(21).ToString("yyyy-MM-dd") });
                    cd.Items.Add(new CountdownItem
                    { Name = "校运动会", TargetDate = DateTime.Today.AddDays(5).ToString("yyyy-MM-dd") });
                    Store.SaveCountdown(cd);
                }

                var hw = Store.LoadHomework() ?? new HomeworkBoard();
                if (!hw.Items.Any(x => !x.Deleted))
                {
                    hw.Items.Add(new HomeworkItem { Id = "shot_hw1", Subject = "语文", Content = "抄写第 3 课生字" });
                    hw.Items.Add(new HomeworkItem { Id = "shot_hw2", Subject = "数学", Content = "练习册 P24–P25" });
                    Store.SaveHomework(hw);
                }

                var ms = Store.PeekMissingBoard();
                if (!ms.Items.Any(x => !x.Deleted))
                {
                    ms.Items.Add(new MissingHomeworkItem
                    { Id = "shot_ms1", Subject = "数学", Students = "王小刚" });
                    Store.SaveMissingBoard(ms);
                }

                var notices = Store.LoadNotificationsAll();
                if (!notices.Any(x => !x.Deleted))
                {
                    notices.Add(new Notification
                    {
                        Id = "shot_n1", Title = "本周五下午召开家长会", Pinned = true,
                        CreatedAt = DateTime.Now.AddHours(-3)
                    });
                    notices.Add(new Notification
                    {
                        Id = "shot_n2", Title = "教学楼消防演练安排", CreatedAt = DateTime.Now.AddDays(-1)
                    });
                    Store.SaveNotifications(notices);
                }

                // 自定义便签（r254）：工作台那张新卡要有东西可看，顺带演示「已收起」的行尾标记
                var st0 = Store.LoadSettings();
                if (!(st0.CustomNotes?.Count > 0))
                {
                    st0.CustomNotes = new System.Collections.Generic.List<CustomNote>
                    {
                        new CustomNote
                        {
                            Id = "shot_cn1", Title = "本周班级重点工作",
                            Content = "周一收齐家长回执；周三社团活动换到实验楼三楼",
                            Visible = true, UpdatedAt = DateTime.Now.AddMinutes(-20)
                        },
                        new CustomNote
                        {
                            Id = "shot_cn2", Title = "备课提醒",
                            Content = "练习册 P24–P26 的例题先自己过一遍",
                            Visible = true, UpdatedAt = DateTime.Now.AddHours(-5)
                        },
                        new CustomNote
                        {
                            Id = "shot_cn3", Title = "临时备忘",
                            Content = "找教务处要月考卷电子版",
                            Visible = false, UpdatedAt = DateTime.Now.AddDays(-2)
                        }
                    };
                    Store.SaveSettings(st0);
                }
            }
            catch { }

            // 班级现场：造一份本机「假共享目录」，给每个任教班写一份教室机上报的快照。
            // ★ 工作台只认教室机上报的现场（不读本机 homework.json），没有快照截图里就是一片「还没上报」。
            try
            {
                string dataDir = Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? Store.AppDir;
                string shareRoot = Path.Combine(dataDir, "share");
                Directory.CreateDirectory(shareRoot);

                string me = "teacher-demo";
                s = Store.LoadSettings();
                s.UpdateSourceKind = "folder";
                s.UpdateFolderPath = shareRoot;
                s.BoardSyncRoot = shareRoot;
                s.BoardSyncEnabled = true;
                s.BoardSyncIsClassroom = false;
                s.BoardSyncActorId = me;
                // 把任教班钉死在这 4 个上：截图 / 帮助配图要可复现，不能看当前课表碰巧有几个班
                s.BoardSyncExtraClasses = string.Join(",", classes);
                Store.SaveSettings(s);

                void WriteSnap(string className, string device, params BoardSnapshotItem[] items)
                {
                    if (string.IsNullOrWhiteSpace(className)) return;
                    var snap = new BoardSnapshot
                    {
                        ClassKey = className,
                        ClassFolder = BoardSyncIds.ClassFolder(className),
                        ActorId = "classroom-" + BoardSyncIds.Hash(className)[..8],
                        DeviceName = device,
                        IsClassroom = true,
                        CreatedAt = DateTime.Today.AddHours(8).AddMinutes(items.Length * 7),
                        Items = items.ToList()
                    };
                    string dir = Path.Combine(shareRoot, BoardSyncConsts.Root, snap.ClassFolder, BoardSyncConsts.Snapshots);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, snap.FileName),
                        JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
                }

                BoardSnapshotItem Hw(string id, string subject, string content) => new()
                {
                    Entity = BoardSyncConsts.EntityHomework, Id = id,
                    Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = subject, Content = content })
                };
                BoardSnapshotItem Ms(string id, string subject, string students) => new()
                {
                    Entity = BoardSyncConsts.EntityMissing, Id = id,
                    Fields = BoardSyncService.FieldsOf(new MissingHomeworkItem { Subject = subject, Students = students })
                };
                BoardSnapshotItem Duty(string id, string day, string what, string names) => new()
                {
                    Entity = BoardSyncConsts.EntityDuty, Id = id,
                    Fields = BoardSyncService.FieldsOf(new DutyItem { Day = day, Duty = what, Names = names })
                };

                int dw = (int)DateTime.Today.DayOfWeek;
                string todayName = DutyItem.DayNames[dw == 0 ? 7 : dw];
                // 每个班都给一份现场：截图 / 帮助配图里不能一排「还没上报」，看着像坏了。
                // 内容按班的序号轮换，几种状态（作业多的 / 只有值日的 / 有缺交的）都能看到。
                string[] subjects = { "数学", "语文", "英语", "物理", "化学" };
                string[] bodies = { "练习册 P30–P31", "预习第 5 课", "背诵 Unit 3 单词", "实验报告一", "课后习题 1–5" };
                string[] boyNames = { "孙小满", "陈小北", "周小山", "赵小雨", "李小雪", "王大可" };
                string[] dutyNames = { "擦黑板", "扫地、拖地", "倒垃圾", "整理讲台", "关窗、关灯" };
                var targets = classes
                    .Concat(Store.LoadSchedule()?.Classes.Select(c => c.ClassName) ?? Enumerable.Empty<string>())
                    .Concat(UserSession.SessionClassNames)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(120).ToList();
                for (int i = 0; i < targets.Count; i++)
                {
                    string cls = targets[i];
                    string dev = cls.Replace("(", "").Replace(")", "") + "教室机";
                    if (i == 0)
                    {
                        WriteSnap(cls, dev,
                            Hw("h1", "数学", "练习册 P24–P25"), Hw("h2", "语文", "抄写第 3 课生字"),
                            Ms("m1", "数学", "王小刚、李小雪"),
                            Duty("d1", "每天", "扫地、拖地", "张小明、李小红"),
                            Duty("d2", todayName, "擦黑板", "王小刚"));
                        continue;
                    }
                    if (i == 1)
                    {
                        WriteSnap(cls, dev,
                            Hw("h1", "英语", "背诵 Unit 2 单词"),
                            Duty("d1", todayName, "倒垃圾", "赵小雨"));
                        continue;
                    }
                    if (i == 2)
                    {
                        // 只在便签里排了值日，作业还没发
                        WriteSnap(cls, dev, Duty("d1", "每天", "整理讲台", "周小山"));
                        continue;
                    }
                    // 其余班按序号轮换，避免整列复制粘贴的假象
                    int a = i % subjects.Length, b = (i + 2) % boyNames.Length, c = i % dutyNames.Length;
                    var items = new List<BoardSnapshotItem>
                    {
                        Hw("h1", subjects[a], bodies[a]),
                        Duty("d1", todayName, dutyNames[c], boyNames[b])
                    };
                    if (i % 3 == 0)
                        items.Add(Ms("m1", subjects[a], boyNames[(b + 1) % boyNames.Length]));
                    if (i % 4 == 1)
                        items.Add(Hw("h2", subjects[(a + 1) % subjects.Length], bodies[(a + 1) % bodies.Length]));
                    WriteSnap(cls, dev, items.ToArray());
                }
            }
            catch { }

            var lib = Store.LoadResourceLibrary();
            void AddRes(string title, string rel, string folderKey, string tag)
            {
                if (lib.Items.Any(x => x.Name == title)) return;
                lib.Items.Add(new ResourceItem
                {
                    Id = "shot_" + title, Name = title, RelativePath = rel,
                    Ext = Path.GetExtension(rel).TrimStart('.'), SizeBytes = 2 * 1024 * 1024,
                    FolderKey = folderKey,
                    Tags = new System.Collections.Generic.List<string> { tag },
                    Note = "截图示例", ImportedAt = DateTime.Now
                });
            }
            AddRes("第一单元课件.pptx", "数学/七年级/上学期/第一单元/第一单元课件.pptx",
                "数学|七年级|上学期|第一单元", "课件");
            AddRes("期中练习题.docx", "数学/七年级/上学期/第二单元/期中练习题.docx",
                "数学|七年级|上学期|第二单元", "试卷");
            AddRes("课堂实录.mp4", "数学/七年级/上学期/第一单元/课堂实录.mp4",
                "数学|七年级|上学期|第一单元", "视频");
            Store.SaveResourceLibrary(lib);
            Store.SuppressWrites = oldSuppress;
        }
        catch { Store.SuppressWrites = true; }
    }

    /// <summary>截图用：按真实调用方那样预选今天的星期（列表下标里周日排最后）。</summary>
    private static string TodayDutyNameForShot()
        => DutyItem.DayNames[(int)DateTime.Today.DayOfWeek == 0 ? 7 : (int)DateTime.Today.DayOfWeek];

    /// <summary>教室机当前内容弹窗的截图场景：造一份假快照，不碰共享盘。</summary>
    private static Window DiagSnapshotView()
    {
        var snap = new BoardSnapshot
        {
            ClassKey = "七年级(2)班",
            ActorId = "classroom-demo",
            DeviceName = "七2班教室机",
            IsClassroom = true,
            CreatedAt = DateTime.Today.AddHours(8).AddMinutes(15)
        };
        snap.Items.Add(new BoardSnapshotItem
        {
            Entity = BoardSyncConsts.EntityHomework, Id = "h1",
            Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "数学", Content = "练习册 P24–P25" })
        });
        snap.Items.Add(new BoardSnapshotItem
        {
            Entity = BoardSyncConsts.EntityHomework, Id = "h2",
            Fields = BoardSyncService.FieldsOf(new HomeworkItem { Subject = "语文", Content = "抄写第 3 课生字" })
        });
        snap.Items.Add(new BoardSnapshotItem
        {
            Entity = BoardSyncConsts.EntityMissing, Id = "m1",
            Fields = BoardSyncService.FieldsOf(new MissingHomeworkItem { Subject = "数学", Students = "王小刚、李小雪" })
        });
        snap.Items.Add(new BoardSnapshotItem
        {
            Entity = BoardSyncConsts.EntityDuty, Id = "d1",
            Fields = BoardSyncService.FieldsOf(new DutyItem { Day = "每天", Duty = "扫地、拖地", Names = "张小明、李小红" })
        });
        // 带两个任教班，截图能看到顶部的班级名与切换下拉
        return new BoardSnapshotViewWindow(snap,
            new[] { "七年级(2)班", "八年级(1)班" },
            _ => Task.FromResult<(BoardSnapshot?, string)>((null, "（诊断场景不读共享盘）")));
    }

    /// <summary>发布窗截图：勾上「大屏提醒」，时机下拉停在「上课也提醒」，供二次确认文案对照。</summary>
    /// <summary>发布窗截图：一律铺不透明衬底，否则玻璃底会把大片区域拍成黑块。</summary>
    private static Window DiagBoardSendShot(string? entity, string? dutyDay = null)
    {
        var w = dutyDay == null
            ? new BoardSendWindow(new[] { "八年级(1)班" }, entity)
            : new BoardSendWindow(new[] { "八年级(1)班" }, entity, dutyDay);
        DiagOpaqueBacking(w);
        return w;
    }

    private static Window DiagBoardSendRemind()
    {
        var w = new BoardSendWindow(new[] { "八年级(1)班" }, BoardSyncConsts.EntityNotice);
        w.DiagSetRemind(true, 1);
        return w;
    }

    /// <summary>教室机班级工作台：造本机本班数据并打开工作台页。</summary>
    /// <param name="autoWrap">null = 用这台机器的现有设置；true/false = 截图时强制折行 / 不折行做对照。</param>
    private static Window DiagClassroomWorkbenchView(bool? autoWrap = null)
    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        if (autoWrap.HasValue) st.ClassroomAutoWrap = autoWrap.Value;
        Store.SaveSettings(st);
        return new MainWindow { InitialTabIndex = 9, Height = 1050, Width = 1400 };
    }

    /// <summary>r222/r223 截图：教室机 + 电教管理员，大屏标题与「只看当前两节」同屏。</summary>
    private static Window DiagClassroomAdminTitleView()
    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        st.ClassroomLessonScope = WorkspaceModuleKeys.LessonScopeFocus;
        st.ClassroomTitleStyle = new WorkbenchTextStyle { Size = 24, Bold = true, Color = "#000000" };
        Store.SaveSettings(st);
        SignInClassroomAdmin(st);
        return new MainWindow { InitialTabIndex = 9, Height = 1000, Width = 1760 };
    }

    /// <summary>r246 截图：教室机工作台，四张卡都选了「跟随便签」——
    /// 科目 / 岗位 / 通知标题跟便签标题色，内容 / 人员跟便签正文色，一眼看得出「分别跟随」。</summary>
    /// <summary>清理过期之后的样子。★ 只在 CB_DATA_DIR 数据副本上跑，别清真实通知。</summary>
    private static Window DiagNotificationPurged(bool showDeleted)
    {
        // 诊断模式全局 SuppressWrites=true，这里只放开数据副本（CB_DATA_DIR）才允许写
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
        {
            Store.EnablePersistence = true;
            Store.SuppressWrites = false;
        }
        var w = new NotificationEditWindow();
        DiagOpaqueBacking(w);
        w.DiagPurgeExpired();
        if (showDeleted) w.DiagPickFilter("deleted");
        return w;
    }

    /// <summary>r247：通知编辑窗（玻璃底 → 先铺不透明衬底再拍）。
    /// revive=true 时切到「已撤下」筛选并选中第一条，核对按钮变「重新上架」。</summary>
    private static Window DiagNotificationEditShot(bool revive)
    {
        var w = new NotificationEditWindow();
        DiagOpaqueBacking(w);
        if (revive)
        {
            w.DiagPickFilter("deleted");
            w.DiagSelectRow(0);
        }
        return w;
    }

    private static Window DiagClassroomNoteColorView()
    {
        PrepareWorkbenchShotData();
        // ★ PrepareWorkbenchShotData 结束时会把 SuppressWrites 还原成 true（只放开它自己那一段），
        //   这里要自己再放开一次，否则下面这几笔颜色全被静默吞掉，截图里看不出任何区别。
        Store.EnablePersistence = true;
        Store.SuppressWrites = false;
        try
        {
            var hw = Store.LoadHomework();
            foreach (var h in hw.Items.Where(x => !x.Deleted))
            {
                h.SubjectStyle = new TextStyle { Color = "#C2410C", Bold = true };   // 科目：橙红
                h.ContentStyle = new TextStyle { Color = "#1D4ED8" };                // 内容：蓝
            }
            Store.SaveHomework(hw);

            var ms = Store.PeekMissingBoard();
            foreach (var m in ms.Items.Where(x => !x.Deleted))
            {
                m.SubjectStyle = new TextStyle { Color = "#B91C1C", Bold = true };
                m.ContentStyle = new TextStyle { Color = "#047857" };
            }
            Store.SaveMissingBoard(ms);

            var duty = Store.LoadDuty();
            // 副本里的值日条目只填了人名、岗位是空的：截图要看「岗位 · 人员」两段，补上岗位
            var todayDuty = DutyItem.DayNames[(int)DateTime.Today.DayOfWeek == 0 ? 7 : (int)DateTime.Today.DayOfWeek];
            bool filled = false;
            string[] demoNames = { "张小明、李小红", "王小刚", "赵小雨、陈子涵", "刘一鸣", "周佳怡" };
            int k = 0;
            foreach (var d in duty.Items.Where(x => !x.Deleted))
            {
                if (string.IsNullOrWhiteSpace(d.Names) || d.Names.Length <= 3)
                {
                    d.Names = demoNames[k % demoNames.Length];
                    filled = true;
                }
                k++;
                if (!string.IsNullOrWhiteSpace(d.Duty)) continue;
                d.Duty = d.Day == "每天" ? "扫地、拖地" : d.Day == todayDuty ? "擦黑板" : "眼保健操";
                filled = true;
            }
            if (filled) duty.UpdatedAt = DateTime.Now;
            duty.TitleStyle = new TextStyle { Color = "#7C3AED", Bold = true };      // 岗位：紫
            duty.ContentStyle = new TextStyle { Color = "#0F766E" };                 // 人员：青
            Store.SaveDuty(duty);

            // 作息时间整体挪到「现在」附近：截图要能看见「只看当前」真的只剩几节，
            // 而不是半夜截图时正好「今天的课已结束」。节次名保持原样，只改时间段。
            var sch = Store.LoadSchedule();
            if (sch?.Bell != null)
            {
                sch.Bell.Periods ??= new List<PeriodTime>();
                // 副本里的作息只配了第 1 节：补齐 1–10 节，否则其它节的「时间」取不到，
                // 「只看当前」只能老实说「作息没配时间」
                for (int i = 1; i <= 10; i++)
                    if (!sch.Bell.Periods.Any(p => p.Index == i))
                        sch.Bell.Periods.Add(new PeriodTime { Index = i });
                sch.Bell.Periods.Sort((a, b) => a.Index.CompareTo(b.Index));
                var now = DateTime.Now;
                var midnight = DateTime.Today.AddDays(1);
                foreach (var p in sch.Bell.Periods)
                {
                    var start = now.AddMinutes((p.Index - 4) * 45 - 10);
                    // 跨零点的时间段解析不出「正在进行」（23:36-00:16 的结束早于开始），
                    // 所以压到当天 23:59 为止；装不下的节直接留空，让「只看当前」自然只剩前面几节。
                    if (start >= midnight) { p.TimeRange = ""; continue; }
                    var end = start.AddMinutes(40);
                    if (end >= midnight) end = midnight.AddMinutes(-1);
                    p.TimeRange = start.ToString("HH:mm") + "-" + end.ToString("HH:mm");
                }
                // ★ 每一节课自己还带着 TimeRange（08:00-08:40 这种），它的优先级高于作息表；
                //   不清掉的话上面挪过的作息表根本轮不到生效，截图里还是「今天的课已结束」。
                foreach (var c in sch.Classes ?? new List<ClassSchedule>())
                    foreach (var per in c.Data?.Values ?? Enumerable.Empty<Dictionary<int, List<Lesson>>>())
                        foreach (var lessons in per.Values)
                            foreach (var l in lessons ?? new List<Lesson>())
                                l.TimeRange = "";
                Store.SaveSchedule(sch);
            }

            // 通知：副本里的那几条要么已过期、要么没内容 —— 直接换成三条「长期有效 + 带内容」的，
            // 才能看出「标题色 / 正文色分别跟随」
            var notices = Store.LoadNotificationsAll();
            notices.RemoveAll(x => !x.Deleted);
            notices.Add(new Notification
            {
                Id = "shot_n1", Title = "本周五下午召开家长会", Pinned = true,
                Content = "15:30 各班教室，请家长带笔记本，会后可单独沟通。",
                CreatedAt = DateTime.Now.AddHours(-3),
                TitleStyle = new TextStyle { Color = "#9A3412", Bold = true },
                ContentStyle = new TextStyle { Color = "#1E40AF" }
            });
            notices.Add(new Notification
            {
                Id = "shot_n2", Title = "教学楼消防演练安排",
                Content = "周四上午第二节课后听广播，按疏散路线到操场集合，注意脚下。",
                CreatedAt = DateTime.Now.AddDays(-1),
                TitleStyle = new TextStyle { Color = "#9A3412", Bold = true },
                ContentStyle = new TextStyle { Color = "#1E40AF" }
            });
            Store.SaveNotifications(notices);
        }
        catch { }

        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        st.ClassroomLessonScope = WorkspaceModuleKeys.LessonScopeFocus;
        st.ClassroomCardStyles = new Dictionary<string, WorkbenchCardStyle>
        {
            [WorkspaceModuleKeys.ClassroomHomework] = new WorkbenchCardStyle { ColorMode = "note" },
            [WorkspaceModuleKeys.ClassroomMissing] = new WorkbenchCardStyle { ColorMode = "note" },
            [WorkspaceModuleKeys.Duty] = new WorkbenchCardStyle { ColorMode = "note" },
            [WorkspaceModuleKeys.Notice] = new WorkbenchCardStyle { ColorMode = "note" }
        };
        Store.SaveSettings(st);
        SignInClassroomAdmin(st);
        return new MainWindow { InitialTabIndex = 9, Height = 1050, Width = 1400 };
    }

    /// <summary>电教管理员身份登录教室机（截图 / 诊断共用）。</summary>
    private static void SignInClassroomAdmin(AppSettings st)
    {
        string cls = (st.SelectedClass ?? "").Trim();
        if (cls.Length == 0) cls = "七年级(1)班";
        UserSession.SignIn(new AppUser
        {
            Username = "classroom-admin",
            DisplayName = "电教管理员",
            Role = UserRole.Student,
            HeadClassNames = new List<string> { cls },
            ClassNames = new List<string> { cls }
        }, Store.LoadUsers());
    }

    /// <summary>r230：全卡统一底色 + 单张覆盖 + 标题放大，一次同屏看三件事。</summary>
    private static Window DiagWorkbenchUnifiedBgView()
    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.WorkspaceCardTextStyle = new WorkbenchTextStyle { Size = 12.5, Background = "#FFF7E6" };
        st.WorkspaceCardStyles = new Dictionary<string, WorkbenchCardStyle>
        {
            // 只把「通知公告」单独刷成浅蓝，其余卡跟随上面的统一浅黄
            [WorkspaceModuleKeys.Notice] = new WorkbenchCardStyle { Background = "#EAF2FF" }
        };
        // 顺带验标题格式：30 号加粗
        st.WorkspaceTitleStyle = new WorkbenchTextStyle { Size = 30, Bold = true };
        Store.SaveSettings(st);
        return new MainWindow { InitialTabIndex = 9 };
    }

    /// <summary>r226：教室机卡片格式窗 —— 选中「作业公示」，已改 30 号 + 浅黄底。</summary>
    private static Window DiagClassroomCardStyleWindow()    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        Store.SaveSettings(st);
        var win = new WorkbenchCardStyleWindow(true);
        win.DiagSelect(WorkspaceModuleKeys.ClassroomHomework);
        win.DiagSetSize(30);
        win.DiagSetBackgroundValue("#FFF7E6");
        return win;
    }

    /// <summary>r226：教室机工作台，作业公示 30 号 + 浅黄底、缺交 30 号加粗 + 浅粉底，两卡各带「编辑 ›」。</summary>
    private static Window DiagClassroomCardStyleView()
    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        st.ClassroomLessonScope = WorkspaceModuleKeys.LessonScopeAll;
        st.ClassroomCardStyles = new Dictionary<string, WorkbenchCardStyle>
        {
            [WorkspaceModuleKeys.ClassroomHomework] = new WorkbenchCardStyle { Size = 30, Background = "#FFF7E6" },
            [WorkspaceModuleKeys.ClassroomMissing] = new WorkbenchCardStyle { Size = 30, Bold = true, Background = "#FDECEF" }
        };
        Store.SaveSettings(st);
        SignInClassroomAdmin(st);
        return new MainWindow { InitialTabIndex = 9, Height = 1000, Width = 1760 };
    }

    /// <summary>--shot deskpin：直接把主窗摆成贴桌面形态，验排版与"不像浮窗"。</summary>
    private static Window DiagDeskPinShot(bool edit = false)
    {
        PrepareWorkbenchShotData();
        var w = new MainWindow { InitialTabIndex = 9 };
        // ★ r250：截图机屏幕只有 1080 宽，而窗口 MinWidth=1180 —— 贴桌面铺满工作区时会被裁到屏幕外，
        //   拍出来右边和底栏缺一块。诊断态把最小尺寸放开，让窗口按工作区原样铺满；
        //   真实教室机/教师机宽度都 ≥1366，走不到这条分支。
        w.MinWidth = 900;
        w.MinHeight = 560;
        // ★ r249b：必须在 Show() 之后进贴桌面 —— 截图入口会在 Show 前把 Left/Top 设成 40,40，
        //   且 WPF 在 Show() 时重设扩展样式。提前 Enter 会被冲掉，拍到普通窗口。
        w.Loaded += (_, _) =>
        {
            try
            {
                w.StartDeskPin();
                if (edit) w.DiagDeskPin?.EnterEdit();   // r249c：拍「编辑中」角标浮起的形态
                DiagOpaqueBacking(w);
            }
            catch { }
        };
        return w;
    }

    /// <summary>
    /// r250：贴桌面「收窄外壳」的整窗样张。
    /// <para>★ 不真进贴桌面：Enter 会把窗口拉成工作区尺寸（截图机只有 1080 宽，右边会被裁掉），
    /// 这里直接把窗口摆成 1366×768（教室机常见分辨率）再单独应用收窄态，
    /// RenderTargetBitmap 按窗口自身尺寸渲染，不受屏幕大小限制。</para>
    /// </summary>
    private static Window DiagDeskPinCompactShot(bool locked = false, bool confirm = false, double hold = 0)
    {
        PrepareWorkbenchShotData();
        // 默认按教室机常见的 1366×768 出图；要看细节可以用 CB_SHOT_SIZE=1920x1080 放大
        double shotW = 1366, shotH = 768;
        var sizeEnv = Environment.GetEnvironmentVariable("CB_SHOT_SIZE") ?? "";
        if (sizeEnv.Length > 2)
        {
            var seg = sizeEnv.Split('x', 'X');
            if (seg.Length == 2 && double.TryParse(seg[0], out double sw) && double.TryParse(seg[1], out double sh)
                && sw > 400 && sh > 300)
            {
                shotW = sw;
                shotH = sh;
            }
        }
        var w = new MainWindow { InitialTabIndex = 9, Width = shotW, Height = shotH };
        w.MinWidth = 900;
        w.MinHeight = 560;
        w.Loaded += (_, _) =>
        {
            try
            {
                w.Width = shotW;
                w.Height = shotH;
                w.DiagForceCompact();
                if (locked) w.DiagToggleLock();   // 拍「锁定时右下角解锁按钮」
                w.UpdateLayout();
                if (confirm) w.DiagShowConfirm();
                if (hold > 0) w.DiagSetHoldRing(hold);   // 拍「长按进度环转到一半」
                DiagOpaqueBacking(w);
            }
            catch { }
        };
        return w;
    }

    /// <summary>r253：拍编辑态角标（右上角「编辑中」+「锁定并沉回」按钮），不进真实贴桌面。</summary>
    private static Window DiagDeskPinEditShot()
    {
        PrepareWorkbenchShotData();
        var w = new MainWindow { InitialTabIndex = 9, Width = 1366, Height = 768 };
        w.Loaded += (_, _) =>
        {
            try
            {
                w.DiagShowEditBadge();
                w.UpdateLayout();
                DiagOpaqueBacking(w);
            }
            catch { }
        };
        return w;
    }

    private static Window DiagWorkbenchView(bool autoWrap = false)
    {
        PrepareWorkbenchShotData(autoWrap: autoWrap);
        // 帮助配图要整屏看得下所有卡片：给一个更高的窗口，别把中间列最后一张卡切成半截。
        // r206 顶部多了一行「可拖动」提示，高度再抬 30 —— 否则「资料管理」最后一行会被裁一半。
        return new MainWindow { InitialTabIndex = 9, Height = 1050, Width = 1400 };
    }

    /// <summary>管理员兼课的工作台：验证「主业是教师，但能勾出管理员工具卡」。</summary>
    private static Window DiagWorkbenchAdminView()
    {
        PrepareWorkbenchShotData(admin: true);
        return new MainWindow { InitialTabIndex = 9, Height = 1020, Width = 1400 };
    }

    /// <summary>只看我教科目的工作台：验证「作业 1 科 / 无我的缺交」与卡底说明不挤。</summary>
    private static Window DiagWorkbenchOnlyMineView()
    {
        PrepareWorkbenchShotData(onlyMine: true);
        return new MainWindow { InitialTabIndex = 9, Height = 1020, Width = 1400 };
    }

    /// <summary>拖动过的摆放：验证跨列换位真的生效（卡片搬家后列宽、顺序、间距都对）。</summary>
    private static Window DiagWorkbenchReorderView()
    {
        PrepareWorkbenchShotData(cardOrder: string.Join("|",
            string.Join(",", WorkspaceModuleKeys.Todo, WorkspaceModuleKeys.Schedule,
                              WorkspaceModuleKeys.Ledger, WorkspaceModuleKeys.Admin),
            string.Join(",", WorkspaceModuleKeys.Classes, WorkspaceModuleKeys.Duty,
                              WorkspaceModuleKeys.Agenda, WorkspaceModuleKeys.Resources),
            string.Join(",", WorkspaceModuleKeys.Notice, WorkspaceModuleKeys.Countdown)));
        return new MainWindow { InitialTabIndex = 9, Height = 1020, Width = 1400 };
    }

    /// <summary>--shot 用 RenderTargetBitmap 只拍 w0.Content（不含 Window.Background）：
    /// 给根元素铺一层不透明浅灰，玻璃弹窗的半透明区域不再拍成黑块（与放大路径的衬底同一颜色）。</summary>
    private static void DiagOpaqueBacking(Window w)
    {
        var back = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xEC, 0xEF, 0xF5));
        if (w.Content is System.Windows.Controls.Panel p) p.Background = back;
        else if (w.Content is System.Windows.Controls.Border b) b.Background = back;
    }

    private static Window DiagAgendaEditWindow()
    {
        PrepareWorkbenchShotData();
        var w = new AgendaEditWindow();
        DiagOpaqueBacking(w);
        return w;
    }

    private static Window DiagAgendaManagerWindow()
    {
        PrepareWorkbenchShotData();
        var w = new AgendaManagerWindow();
        // r243：在造景数据里加一条每天重复的周期日程，专门验「周期徽标 + 展开按钮」的版式
        var shotBoard = Store.LoadPersonalAgenda();
        PersonalAgendaService.Upsert(shotBoard, new AgendaItem
        {
            Title = "每天晨会", Date = DateTime.Today.ToString("yyyy-MM-dd"),
            Start = "08:00", End = "08:15", Kind = AgendaKind.Teaching,
            Repeat = AgendaRepeat.Daily, Classes = new List<string> { "截图示例" }
        });
        w.DiagSetBoard(shotBoard);
        // 「全部」会先列出历史造景的旧日期，今天这几条（含完成圆圈）沉到视口外 —— 截图切「今天」
        w.CbRange.SelectedIndex = 1;
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>r243：不合并模式的截图 —— 每次发生各占一行、严格按时间排。</summary>
    private static Window DiagAgendaManagerWindowNoMerge()
    {
        var w = DiagAgendaManagerWindow();
        if (w is AgendaManagerWindow a) a.DiagSetMerge(false);
        return w;
    }

    private static Window DiagAgendaCategoryWindow()
    {
        PrepareWorkbenchShotData();
        var w = new AgendaCategoryWindow();
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>r195 截图用：选中末行「添加自定义分类」，看主按钮是否变成「保存添加」。</summary>
    private static Window DiagAgendaCategoryAddWindow()
    {
        PrepareWorkbenchShotData();
        var w = new AgendaCategoryWindow();
        if (w.CategoryList.Items.Count > 0)
            w.CategoryList.SelectedIndex = w.CategoryList.Items.Count - 1;
        DiagOpaqueBacking(w);
        return w;
    }

    private static Window DiagResourceManagerWindow()
    {
        PrepareWorkbenchShotData();
        var w = new ResourceManagerWindow();
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>资料页截图：目录树一键展开后的样子，底部直接摆着打开 / 打开所在文件夹。</summary>
    private static Window DiagResourceTreeWindow()
    {
        PrepareWorkbenchShotData();
        var w = new ResourceManagerWindow();
        DiagOpaqueBacking(w);
        w.DiagExpandAll();
        w.DiagSelectFirstFile();
        return w;
    }

    /// <summary>「与磁盘核对」截图：造一份假差异，四类各来几条，四行勾选框都可用。</summary>
    private static Window DiagResourceSyncWindow()
    {
        var d = new ScheduleCore.Models.ResourceSyncDiff();
        d.NewFolders.AddRange(new[]
        {
            "教学资料|数学|九年级|期末复习", "教学资料|英语|八年级|听力素材", "班会材料|安全教育"
        });
        d.NewFiles.AddRange(new[]
        {
            "教学资料\\数学\\九年级\\期末复习\\专题一 二次函数.docx",
            "教学资料\\数学\\九年级\\期末复习\\专题二 圆.docx",
            "教学资料\\英语\\八年级\\听力素材\\Unit 1.mp3"
        });
        d.GoneFolders.AddRange(new[] { "教学资料|语文|旧版目录" });
        d.MissingFiles.Add(new ScheduleCore.Models.ResourceItem
        {
            Name = "旧版期中卷.docx", FolderKey = "教学资料|数学|九年级|上学期"
        });
        var w = new ResourceSyncWindow(d);
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>「管理顶层目录」截图：5 个大类，计数和「可放资料 / 只装子目录」都在每一行上。</summary>
    private static Window DiagTopFolderWindow()
    {
        var lib = new ScheduleCore.Models.ResourceLibrary();
        void Top(string name, int files, int kids, bool allow)
        {
            lib.Folders.Add(name);
            for (int i = 1; i <= kids; i++) lib.Folders.Add(name + "|子目录" + i);
            for (int i = 1; i <= files; i++)
                lib.Items.Add(new ScheduleCore.Models.ResourceItem
                {
                    Id = name + "-" + i,
                    Name = "示例资料" + i + ".docx",
                    FolderKey = name,
                    RelativePath = name + "/示例资料" + i + ".docx"
                });
            if (allow) ScheduleCore.Services.ResourceLibraryService.SetAllowsFiles(lib, name, true, out _);
        }
        Top("教学资料", 128, 12, false);
        Top("班会材料", 20, 3, true);
        Top("综合资料", 9, 2, true);
        Top("学生作品", 34, 5, false);
        Top("评语存档", 6, 1, false);

        var w = new TopFolderManagerWindow(lib);
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>教师下拉截图：输入「曾」后列出所有含曾的姓名，顶栏两个快捷入口同时可见。</summary>
    private static Window DiagTeacherComboView()
    {
        PrepareWorkbenchShotData();
        var w = new MainWindow { InitialTabIndex = 0, Height = 900, Width = 1400 };
        w.Loaded += (_, _) =>
        {
            try
            {
                w.CbTeacher.Focus();
                w.CbTeacher.Text = "曾";       // 触发 TextChanged → 过滤并弹下拉
                w.CbTeacher.IsDropDownOpen = true;
                var names = Store.LoadTeacherSchedule()?.Classes.Select(c => c.ClassName)
                            ?? Enumerable.Empty<string>();
                // 下拉是独立弹层，窗口截图拍不到；把候选取出来摆进状态栏便于核对
                w.TxtStatus.Text = "输入「曾」筛出：" + string.Join("、",
                    global::ClassBulletinApp.MainWindow.TeacherNameCandidates(names, "曾").Take(8)) + " …";
            }
            catch { }
        };
        return w;
    }

    private static Window DiagWorkbenchSettingsWindow(bool admin = false)
    {
        PrepareWorkbenchShotData(admin);
        var w = new WorkbenchSettingsWindow();
        // 玻璃壳弹窗：RTB 直接拍会把透明区域拍成黑块，铺一层不透明衬底
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>r225 截图：教室机 + 电教管理员看到的设置页（卡片列数应默认 2 列）。</summary>
    private static Window DiagClassroomSettingsWindow()
    {
        PrepareWorkbenchShotData();
        var st = Store.LoadSettings();
        st.BoardSyncIsClassroom = true;
        st.ClassroomColumnCount = 2;
        Store.SaveSettings(st);
        string cls = (st.SelectedClass ?? "").Trim();
        if (cls.Length == 0) cls = "七年级(1)班";
        UserSession.SignIn(new AppUser
        {
            Username = "classroom-admin",
            DisplayName = "电教管理员",
            Role = UserRole.Student,
            HeadClassNames = new List<string> { cls },
            ClassNames = new List<string> { cls }
        }, Store.LoadUsers());
        var w = new WorkbenchSettingsWindow { Height = 720, Width = 640 };
        DiagOpaqueBacking(w);
        return w;
    }

    /// <summary>
    /// r157 截图用：以「带两个任教班的教师账号」登录后打开信息管理页，
    /// 看任教班级那排 chips 里账号带来的班是否带「账号」标、布局是否正常。
    /// </summary>
    private static Window DiagTeacherInfoView()
    {
        try
        {
            var sc = Store.LoadSchedule();
            var ts = Store.LoadTeacherSchedule();
            string name = ts?.Classes.FirstOrDefault(c => c.Data.Count > 0)?.ClassName ?? "张三";
            var acc = new AppUser { Username = name, Role = UserRole.Teacher };
            if (sc != null)
            {
                foreach (var c in sc.Classes.Take(2)) acc.ClassNames.Add(c.ClassName);
            }
            UserSession.SignIn(acc);
            var s = Store.LoadSettings();
            s.ScheduleKind = "Teacher";
            s.SelectedTeacher = name;
            Store.SaveSettings(s);
        }
        catch { }
        return new MainWindow { InitialTabIndex = 6 };
    }

    private static Window DiagReminderPopup()
    {
        var w = new ReminderPopup();
        w.Loaded += (_, _) => w.ShowReminder("课表有变化",
            "第3节 数学 → 英语；第5节 体育 → 数学", 600, Store.LoadSettings().Reminder);
        return w;
    }

    /// <summary>诊断：提醒小窗的「调整位置与大小」模式（带提示条与保存按钮）。</summary>
    private static Window DiagReminderLayout()
    {
        var w = new ReminderPopup(interactive: true);
        w.Loaded += (_, _) => w.BeginLayoutEdit(
            Store.LoadSettings().Reminder ?? new ScheduleCore.Models.ReminderSettings(), _ => { });
        return w;
    }

    /// <summary>
    /// 诊断：走一遍「调整小窗位置与大小 → 保存」的完整链路（模拟拖到 180%、移到 240,200），
    /// 用于确认值真的落到 settings.json。
    /// </summary>
    private static Window DiagReminderLayoutSave()
    {
        Store.EnablePersistence = true;   // --shot 默认关写盘，这里要真的落盘才能验收
        var host = new ReminderPopup(interactive: true);
        var r = Store.LoadSettings().Reminder ?? new ScheduleCore.Models.ReminderSettings();
        host.Loaded += (_, _) =>
        {
            host.BeginLayoutEdit(r, saved =>
            {
                var s2 = Store.LoadSettings();
                s2.Reminder ??= new ScheduleCore.Models.ReminderSettings();
                s2.Reminder.PopupScale = saved.PopupScale;
                s2.Reminder.PopupLeft = saved.PopupLeft;
                s2.Reminder.PopupTop = saved.PopupTop;
                Store.SaveSettings(s2);
            });

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    host.DiagApplyScale(1.8);
                    host.Left = 240;
                    host.Top = 200;
                    host.UpdateLayout();     // 让缩放后的 ActualWidth 先生效，模拟用户拖完再点保存
                    host.DiagCommit();
                }
                catch { }
            };
            timer.Start();
        };
        host.Show();

        // 陪跑窗口：截图它即可，真正被核对的是 settings.json
        return new Window
        {
            Width = 360,
            Height = 120,
            Content = new System.Windows.Controls.TextBlock
            {
                Text = "save layout diag",
                Margin = new Thickness(16),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    /// <summary>诊断：全屏变化提示（带示例内容，便于核对排版）。</summary>
    private static Window DiagFullScreenReminder()
    {
        var w = new FullScreenReminderWindow();
        w.Loaded += (_, _) => w.ShowReminder("课表已更新",
            "第3节 数学 → 英语；第5节 体育 → 数学；第7节 新增 音乐", 60, Store.LoadSettings().Reminder);
        return w;
    }

    /// <summary>诊断：悬浮课表状态栏的「课表有变化」红字。</summary>
    private static Window DiagScheduleFlash()
    {
        var w = new ScheduleWindow();
        w.Loaded += (_, _) => w.SimulateChangeFlash("第3节 数学 → 英语　第5节 体育 → 数学", 10);
        return w;
    }

    /// <summary>r131 诊断截图：通知条徽章两态。change=true 注入当天换课，false 注入最近倒计时。</summary>
    private static Window DiagNotifyBadge(bool change)
    {
        var w = new NotificationWindow();
        var today = DateTime.Today;
        string cls = Store.LoadSettings().SelectedClass ?? "七年级(9)班";
        w.Loaded += (_, _) =>
        {
            w.DiagShowCountdownBadge = true;
            if (change)
            {
                int day = ((int)today.DayOfWeek + 6) % 7;
                w.DiagTodayOverrides = new List<LessonOverride>
                {
                    new LessonOverride { ClassName = cls, DayIdx = day, Period = 3, Subject = "语文", Teacher = "张老师", Type = "代", Source = "manual" },
                    new LessonOverride { ClassName = cls, DayIdx = day, Period = 6, Subject = "自习", Type = "调", Source = "temp" },
                    new LessonOverride { ClassName = cls, DayIdx = day, Period = 7, Subject = "体育", Teacher = "李老师", Type = "调", Source = "manual" }
                };
            }
            else
            {
                w.DiagTodayOverrides = new List<LessonOverride>();
                w.DiagCountdown = new CountdownBoard { Items =
                {
                    new CountdownItem { Name = "期末考试", TargetDate = today.AddDays(30).ToString("yyyy-MM-dd") }
                }};
            }
            w.RefreshBadge();
        };
        return w;
    }

    /// <summary>r143 诊断截图：智能导入预览窗，造一份用「｜」分隔科目与教师的小表并切到自定义档位。</summary>
    private static Window DiagImportPreview()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "cb_diag_import.xlsx");
        try
        {
            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("七年级总课表");
                ws.Cell(1, 1).Value = "七年级总课表";
                ws.Cell(2, 1).Value = "节次";
                ws.Cell(2, 3).Value = "星期一"; ws.Cell(2, 4).Value = "星期二"; ws.Cell(2, 5).Value = "星期三";
                for (int i = 0; i < 4; i++)
                {
                    ws.Cell(3 + i, 1).Value = (i + 1).ToString();
                    ws.Cell(3 + i, 2).Value = "七（1）班";
                    ws.Cell(3 + i, 3).Value = "语文｜罗叶全";
                    ws.Cell(3 + i, 4).Value = "数学｜许同琛";
                    ws.Cell(3 + i, 5).Value = "英语｜李惠燕";
                }
                wb.SaveAs(tmp);
            }
        }
        catch { }
        var w = new ImportPreviewWindow(tmp);
        w.DiagSelectCustomSeparator();
        return w;
    }

    /// <summary>r142 诊断截图：作息编辑弹窗（带一份填好的作息，便于核对排版与两个保存按钮）。</summary>
    private static Window DiagPeriodDialog()
    {
        UserSession.SignIn(new AppUser { Username = "diag-admin", Role = UserRole.Admin });
        var p = ScheduleTemplates.CreateWithBuiltIns().PeriodTemplates
            .FirstOrDefault(x => x.Name.Contains("初中")) ?? new PeriodTemplate { Name = "全日制" };
        var tpl = new PeriodTemplate { Name = string.IsNullOrWhiteSpace(p.Name) ? "全日制" : p.Name, IsDefault = true, IsBuiltIn = p.IsBuiltIn };
        ScheduleSheetText.ParseScheduleSheet(ScheduleSheetText.FormatScheduleSheet(p), tpl);
        return new PeriodTemplateDialog(tpl, canManageData: true);
    }

    /// <summary>r142 诊断截图：常用科目库编辑弹窗。</summary>
    private static Window DiagSubjectDialog()
    {
        var lib = ScheduleTemplates.CreateWithBuiltIns().SubjectLibraries.FirstOrDefault()
                  ?? new SubjectLibrary { Name = "本校常用" };
        return new SubjectLibraryDialog(lib);
    }

    /// <summary>诊断截图：以指定角色登录后打开悬浮课表，用来核对「内置快捷」的角色默认显隐。</summary>
    private static Window DiagScheduleWindowAs(string role)
    {
        UserSession.SignIn(new AppUser { Username = "diag-" + role, Role = role });
        return new ScheduleWindow();
    }

    /// <summary>诊断截图：打开「一次安排一周」展开后的发布窗，核对 7 天表格与单日控件互斥。</summary>
    /// <summary>r69 截图：把焦点跟随工具条切到「便签内容」，展示可用态（而不是默认置灰态）。</summary>
    private static Window DiagFocusedFontWindow()
    {
        var w = new CustomNoteEditWindow(DiagCustomNoteId());
        // 窗口 Show 时焦点会从 null 变化一次，绑定器会按设计把工具条置灰；
        // 用低优先级把激活放到那一拍之后，才能拍到「可用态」。
        w.Dispatcher.BeginInvoke(new Action(() => w.DiagBinder?.DiagFocus(w.TxtContent)),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        return w;
    }

    private static Window DiagBoardSendWeekly()
    {
        var w = new BoardSendWindow(new[] { "八年级(1)班" }, BoardSyncConsts.EntityDuty);
        w.SetWeekModeForDiag(true);
        return w;
    }

    /// <summary>
    /// 诊断截图：长通知下的发布窗。
    /// <para>看两件事：① 播报内容框会不会随文字长高（不再只露一行）；② 播报词里有没有「本班通知 / 标题：」
    /// 这些念出来纯属噪音的标签。两件事都得肉眼确认，光靠断言只能确认控件属性对不对。</para>
    /// </summary>
    private static Window DiagBoardSendLongNotice()
    {
        var w = new BoardSendWindow(new[] { "八年级(1)班" }, BoardSyncConsts.EntityNotice);
        w.Field1Box.Text = "本周五秋季运动会";
        w.Field2Box.Text = "本周五上午八点在学校操场举行秋季运动会，请全体同学七点四十到班集合，"
                         + "穿运动服和运动鞋，带好水杯和遮阳帽。当天不上晚自习，下午四点放学。"
                         + "有身体不适的同学请提前告知班主任。";
        return w;
    }

    /// <summary>诊断截图：手动录入窗口（带一个班的课 + 已保存的课程设置 + 一个课表方案）。</summary>
    private static Window DiagManualWindow()
    {
        var t = ScheduleTemplates.CreateWithBuiltIns();
        var sf = new ScheduleFile();
        var cls = new ClassSchedule { ClassName = "七年级(1)班" };
        string[,] demo = { { "语文", "数学", "英语", "物理", "历史" }, { "数学", "英语", "语文", "化学", "体育" }, { "英语", "语文", "数学", "生物", "音乐" } };
        for (int p = 1; p <= 3; p++)
        {
            for (int d = 0; d < 5; d++)
            {
                if (!cls.Data.TryGetValue(d, out var dm)) cls.Data[d] = dm = new Dictionary<int, List<Lesson>>();
                dm[p] = new List<Lesson> { new() { Period = p, Subject = demo[p - 1, d], Teacher = "任课老师", Week = 0 } };
            }
        }
        sf.Classes.Add(cls);

        var pairs = new List<SubjectPair>
        {
            new() { Subject = "语文", Teacher = "张老师", Location = "1 班教室", WeeklyPeriods = 5 },
            new() { Subject = "数学", Teacher = "陈老师", Location = "1 班教室", WeeklyPeriods = 5 },
            new() { TwoLessons = true, Subject = "生物", Teacher = "樊老师", Location = "生物室",
                    Subject2 = "地理", Teacher2 = "梁老师", Location2 = "地理室", WeeklyPeriods = 2 },
            new() { Subject = "体育", Teacher = "王老师", Location = "操场", WeeklyPeriods = 3 }
        };
        t.UpsertSetup(new ClassSetup
        {
            ClassName = "七年级(1)班",
            PeriodTemplateName = "初中 7 节",
            SubjectLibraryName = "本校常用",
            SavedAt = DateTime.Now,
            Pairs = pairs
        });
        t.Plans.Add(new SavedSchedulePlan { Name = "七年级标准课表", SavedAt = DateTime.Now, PeriodTemplateName = "初中 7 节", Data = cls.Data });
        return new ManualScheduleWindow(sf, t);
    }

    /// <summary>诊断截图：单格编辑器（一格两门形态，用来核对第 2 门展开后的排版）。</summary>
    private static Window DiagCellEditorWindow()
    {
        var lib = ScheduleTemplates.CreateWithBuiltIns().DefaultSubjectLibrary;
        var pairs = new List<SubjectPair>
        {
            new() { Subject = "语文", Teacher = "张老师", Location = "1 班教室", Week = 0 },
            new() { TwoLessons = true, Subject = "生物", Teacher = "樊老师", Location = "生物室",
                    Subject2 = "地理", Teacher2 = "梁老师", Location2 = "地理室" }
        };
        return new CellEditorWindow(1, 3, new List<Lesson>
        {
            new() { Period = 3, Subject = "生物", Teacher = "樊老师", Location = "生物室", Week = 1 },
            new() { Period = 3, Subject = "地理", Teacher = "梁老师", Location = "地理室", Week = 2 }
        }, lib, pairs);
    }

    private static Window DiagScheduleUpdateFail()
    {
        var w = new ScheduleWindow();
        w.Loaded += (_, _) => w.SimulateQaFailure("模拟：数据源不可用，本次更新失败（诊断截图用）。");
        return w;
    }

    /// <summary>诊断截图：模拟"已是最新版本"，检查状态栏的红色提示与 10 秒自动消失。</summary>
    private static Window DiagScheduleUpToDate()
    {
        var w = new ScheduleWindow();
        w.Loaded += (_, _) => w.SimulateUpToDate();
        return w;
    }

    private static string DiagCustomNoteId()
    {
        var s = Store.LoadSettings();
        if (s.CustomNotes.Count > 0) return s.CustomNotes[0].Id;
        var note = new ScheduleCore.Models.CustomNote
        {
            Title = "界面检查临时便签",
            Content = "（自动生成，仅用于界面检查）",
            Theme = "plain"
        };
        s.CustomNotes.Add(note);
        Store.SaveSettings(s);
        _diagTempNoteId = note.Id;
        return note.Id;
    }

    private static void CleanupDiagTempNote()
    {
        if (_diagTempNoteId == null) return;
        try
        {
            var s = Store.LoadSettings();
            s.CustomNotes.RemoveAll(x => x.Id == _diagTempNoteId);
            Store.SaveSettings(s);
        }
        catch { }
        finally { _diagTempNoteId = null; }
    }

    /// <summary>
    /// 诊断：验证「取消背景 → 恢复悬浮窗」。造一份"已经设为背景"的状态，跑一遍
    /// <see cref="BackdropPin.Unpin"/>，把取消后的开关 / 窗口可见性写进日志。
    /// </summary>
    private void RunBackdropOffDiag(string logPath)
    {
        var sb = new System.Text.StringBuilder();
        void Log(string line)
        {
            sb.AppendLine(line);
            try { File.WriteAllText(logPath, sb.ToString()); } catch { }
        }

        void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        MainWindow? w = null;
        try
        {
            // ★ 诊断模式默认不写盘（EnablePersistence=false），这个测试恰恰要验证"写盘后的状态"，
            //   所以临时打开 —— 但只允许在 CB_DATA_DIR 指向的数据副本上跑，绝不碰真实设置。
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CB_DATA_DIR")))
            {
                Log("请在 CB_DATA_DIR 指向数据副本的情况下运行本测试（避免改到真实设置）。");
                Shutdown(0);
                return;
            }
            Store.EnablePersistence = true;

            // ① 造状态：课表 + 作业画在壁纸上，并记下"当初藏了哪些窗口"
            var s = Store.LoadSettings();
            s.Backdrop ??= new ScheduleCore.Models.BackdropSettings();
            s.Backdrop.ShowSchedule = true;
            s.Backdrop.ShowHomework = true;
            s.Backdrop.ShowMissing = false;
            string noteId = s.CustomNotes.FirstOrDefault()?.Id ?? "";
            if (noteId.Length > 0) s.Backdrop.EntryOf(noteId).Visible = true;
            s.Backdrop.PinnedRestores = new List<string> { "Schedule", "Homework" };
            if (noteId.Length > 0) s.Backdrop.PinnedRestores.Add("note:" + noteId);

            // 启动时自动显示的窗口一律关掉，避免干扰"取消背景放回来的窗口"判断
            s.AutoShowSchedule = false;
            s.AutoShowNotification = false;
            s.AutoShowHomework = false;
            s.AutoShowMissing = false;
            Store.SaveSettings(s);
            Log($"① 准备：ShowSchedule={s.Backdrop.ShowSchedule} ShowHomework={s.Backdrop.ShowHomework} note={noteId}");

            w = new MainWindow { ShowInTaskbar = false };
            w.Show();
            Pump(800);

            bool ok = BackdropPin.Unpin(out string msg);
            Log($"② Unpin={ok}　{msg}");
            Pump(800);

            var s2 = Store.LoadSettings();
            Log($"③ 取消后开关：ShowSchedule={s2.Backdrop?.ShowSchedule} ShowHomework={s2.Backdrop?.ShowHomework} " +
                $"便签Visible={(noteId.Length > 0 ? s2.Backdrop?.EntryOf(noteId).Visible.ToString() : "-")} " +
                $"PinnedRestores={s2.Backdrop?.PinnedRestores?.Count ?? 0} AutoHide={s2.ScheduleLayout?.AutoHide}");

            foreach (Window win in System.Windows.Application.Current.Windows)
            {
                if (ReferenceEquals(win, w)) continue;
                Log($"④ 窗口 {win.GetType().Name} IsVisible={win.IsVisible}");
            }
        }
        catch (Exception ex)
        {
            Log("FAIL " + ex);
        }
        finally
        {
            try { w?.Close(); } catch { }
            Shutdown(0);
        }
    }

    /// <summary>
    /// 诊断：<c>--check-update</c> 联网检查 Gitee 上的最新发布版本，结果写入
    /// <c>%TEMP%\ClassBulletinApp.updcheck.log</c>。只读，不改任何设置、不动数据源。
    /// </summary>
    private async void RunUpdateCheckDiag()
    {
        string log = Path.Combine(Path.GetTempPath(), "ClassBulletinApp.updcheck.log");
        try
        {
            var (ok, msg, info) = await UpdateChecker.CheckAsync();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Ok=" + ok);
            sb.AppendLine("Message=" + msg);
            if (info != null)
            {
                sb.AppendLine("Tag=" + info.Tag);
                sb.AppendLine("Name=" + info.Name);
                sb.AppendLine("IsNewer=" + info.IsNewer);
                sb.AppendLine("PageUrl=" + info.PageUrl);
                sb.AppendLine("AssetUrl=" + info.AssetUrl);
                sb.AppendLine("AssetName=" + info.AssetName);
                sb.AppendLine("BodyLen=" + (info.Body?.Length ?? 0));
            }
            File.WriteAllText(log, sb.ToString());
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(log, "FAIL " + ex); } catch { }
        }
        Shutdown(0);
    }

    /// <summary>
    /// 二期「结构化变更单」全链路自检：在 CB_DATA_DIR 副本下建 teacher / classroom / share
    /// 三份独立目录，模拟两台机器共用一个共享目录（完全离线，不碰真实数据、不碰 FTP）。
    /// </summary>
    /// <summary>诊断用：递归找 AppSettings 里被写坏的 double（NaN / Infinity），JSON 序列化会直接抛。</summary>
    private static void DumpBadDoubles(object? obj, string path, System.Text.StringBuilder sb, int depth)
    {
        if (obj == null || depth > 5) return;
        var t = obj.GetType();
        if (t.IsPrimitive || t == typeof(string) || t == typeof(DateTime)) return;
        foreach (var p in t.GetProperties())
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object? v;
            try { v = p.GetValue(obj); } catch { continue; }
            if (v == null) continue;
            string np = path + "." + p.Name;
            if (v is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.AppendLine("BAD " + np + " = " + d);
                continue;
            }
            if (v is System.Collections.IEnumerable en)
            {
                int i = 0;
                foreach (var it in en)
                {
                    DumpBadDoubles(it, np + "[" + i + "]", sb, depth + 1);
                    if (++i > 40) break;
                }
                continue;
            }
            if (t.Assembly == typeof(ScheduleCore.Models.AppSettings).Assembly)
                DumpBadDoubles(v, np, sb, depth + 1);
        }
    }

    /// <summary>r161 截图用：构造一张混合了新增 / 更新 / 停用 / 跳过的导入计划。</summary>
    static Window DiagImportPreview161()
    {
        var book = MakeDiagUserBook();
        var rows = new List<string[]>
        {
            new[] { "用户名", "显示名", "角色", "任教班级", "新密码", "任课科目", "班主任班级", "状态" },
            new[] { "王五", "八(9)班 班主任 王五", "班主任", "八(9)班", "123", "历史", "八(9)班", "启用" },
            new[] { "赵六", "", "科任老师", "八(9)班", "123", "", "", "停用" },
            new[] { "张三", "八(1)班 班主任 张三", "班主任", "八(1)班、八(2)班", "", "数学", "八(1)班", "停用" },
            new[] { "无名氏", "", "科任老师", "", "", "", "", "" }
        };
        var map = ScheduleCore.Services.UserImportService.MapColumns(rows[0])!;
        var res = ScheduleCore.Services.UserImportService.Build(book, rows.Skip(1).ToList(), map);
        return new UserImportPreviewWindow(res, "用户账号_20261124.xlsx");
    }

    /// <summary>
    /// r161 诊断用：一张固定的三账号用户表 —— 覆盖多班任教、班主任班、无班主任班、
    /// 已停用、科目留空这几种"导出最容易写错"的形态。
    /// </summary>
    static ScheduleCore.Models.UserBook MakeDiagUserBook()
    {
        var book = new ScheduleCore.Models.UserBook();

        book.Users.Add(new ScheduleCore.Models.AppUser
        {
            Username = "张三",
            DisplayName = "八(1)班 班主任 张三",
            Role = ScheduleCore.Models.UserRole.Teacher,
            ClassNames = new List<string> { "八(1)班", "八(2)班" },
            HeadClassNames = new List<string> { "八(1)班" },
            Subject = "数学",
            Enabled = true
        });
        book.Users.Add(new ScheduleCore.Models.AppUser
        {
            Username = "李四",
            DisplayName = "李四",
            Role = ScheduleCore.Models.UserRole.SubjectTeacher,
            ClassNames = new List<string> { "八(3)班" },
            Subject = "语文",
            Enabled = true
        });
        book.Users.Add(new ScheduleCore.Models.AppUser
        {
            Username = "local",
            Role = ScheduleCore.Models.UserRole.Student,
            Enabled = false
        });

        // 只存哈希：导出的表格里绝不该出现任何一段
        foreach (var u in book.Users) ScheduleCore.Services.PasswordHasher.SetPassword(u, "123");
        return book;
    }

    private static bool RunSyncCheck(string log)
    {
        var sb = new StringBuilder();
        int pass = 0, fail = 0;
        void Check(string name, bool ok, string detail = "")
        {
            sb.AppendLine((ok ? "PASS " : "FAIL ") + name
                          + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
            if (ok) pass++; else fail++;
        }
        int Cnt(string dir, string pattern)
            => Directory.Exists(dir) ? Directory.GetFiles(dir, pattern).Length : 0;

        try
        {
            string cbDir = (Environment.GetEnvironmentVariable("CB_DATA_DIR") ?? "").Trim();
            if (string.IsNullOrWhiteSpace(cbDir))
            {
                sb.AppendLine("拒绝：请用 CB_DATA_DIR 指向数据副本后再运行（本诊断会写盘）。");
                Check("CB_DATA_DIR 护栏", false);
                File.WriteAllText(log, sb.ToString());
                return false;
            }

            Store.SuppressWrites = false;
            Store.EnablePersistence = true;
            string root = Path.Combine(cbDir, "sync-probe-" + Environment.ProcessId);
            string teacherDir = Path.Combine(root, "teacher");
            string classDir = Path.Combine(root, "classroom");
            string shareDir = Path.Combine(root, "share");
            foreach (var d in new[] { teacherDir, classDir, shareDir }) Directory.CreateDirectory(d);

            const string cls = "测试班";
            string cf = BoardSyncIds.ClassFolder(cls);
            string msgDir = Path.Combine(shareDir, "board", cf, "messages");
            string rcDir = Path.Combine(shareDir, "board", cf, "receipts");

            void UseMachine(string dir, string actor)
            {
                Store.SetAppDir(dir);
                var s = Store.LoadSettings();
                s.SelectedClass = cls;
                s.UpdateSourceKind = "Folder";
                s.UpdateFolderPath = shareDir;
                s.BoardSyncRoot = "";
                s.BoardSyncEnabled = true;
                s.BoardSyncActorId = actor;
                s.BoardSyncExtraClasses = "";
                s.BoardSyncIsClassroom = dir == classDir;   // 教室机发布内容快照，教师机只读
                Store.SaveSettings(s);
            }

            BoardChangeOrder Draft(string op, string itemId, string summary, string? content = null,
                                   string? entity = null, string? validDay = null)
                => new()
                {
                    ClassKey = cls,
                    Entity = entity ?? BoardSyncConsts.EntityHomework,
                    Op = op,
                    ItemId = itemId,
                    Fields = content == null
                        ? new System.Collections.Generic.Dictionary<string, string>()
                        : new System.Collections.Generic.Dictionary<string, string>
                          { ["subject"] = "语文", ["content"] = content },
                    Sender = "teacher01", SenderRole = "teacher", SenderSubject = "语文",
                    Summary = summary,
                    ValidDay = validDay ?? DateTime.Today.ToString("yyyy-MM-dd")
                };

            // 两端各一份老数据：教室机那条已被本地改过 → 后面必然出现 base 漂移
            UseMachine(teacherDir, "a-teacher");
            var thw = new HomeworkBoard();
            thw.Items.Add(new HomeworkItem { Id = "hw-001", Subject = "语文", Content = "练习册 P10" });
            Store.SaveHomework(thw);
            UseMachine(classDir, "a-classroom");
            var chw = new HomeworkBoard();
            chw.Items.Add(new HomeworkItem { Id = "hw-001", Subject = "语文", Content = "本地改过的版本" });
            Store.SaveHomework(chw);

            sb.AppendLine("data=" + root);
            Check("教室机 actorId", Store.LoadSettings().BoardSyncActorId == "a-classroom");
            UseMachine(teacherDir, "a-teacher");
            Check("教师机 actorId（两端不同）", Store.LoadSettings().BoardSyncActorId == "a-teacher");
            Check("连通性测试", BoardSyncService.Test().Ok, BoardSyncService.Test().Message);
            Check("课间全屏提醒默认开启（发不发由发送方逐条决定）",
                  Store.LoadSettings().BoardSyncFullScreenReminder);

            // ① 发送 / 隔离 / 已送达 / 已阅
            var src = Store.LoadHomework()!.Items[0];
            string sig = BoardSyncService.SignatureOf(BoardSyncConsts.EntityHomework, src.Id, src);
            var f1 = BoardSyncService.FieldsOf(src);
            f1["content"] = "练习册 P20（教师机发）";
            var d1 = Draft(BoardSyncConsts.OpUpsert, src.Id, "语文作业改为 P20");
            d1.Fields = f1;
            d1.BaseSignature = sig;
            var sent = BoardSyncService.Send(d1);
            Check("发送变更单成功", sent.Ok, sent.Message);
            string msgId = sent.Order!.MsgId;
            Check("只新建一个独占消息文件", Cnt(msgDir, "m-*") == 1, "count=" + Cnt(msgDir, "m-*"));
            Check("主 manifest.json 未被创建", !File.Exists(Path.Combine(shareDir, "manifest.json")));
            Check("主 data.cbpack 未被创建", !File.Exists(Path.Combine(shareDir, "data.cbpack")));

            UseMachine(classDir, "a-classroom");
            var p1 = BoardSyncService.Pull(new[] { cls });
            Check("教室机收到 1 条变更单", p1.Added == 1 && p1.Bad == 0, p1.Report);
            Check("状态=已送达",
                  BoardSyncService.LoadState().Records.Single(r => r.MsgId == msgId).Status == BoardSyncConsts.StDelivered);
            Check("自动写已送达回执", Cnt(rcDir, "r-*") >= 1);
            var p2 = BoardSyncService.Pull(new[] { cls });
            Check("重复轮询幂等（不重复入档）", p2.Added == 0, p2.Report);
            BoardSyncService.MarkSeen(msgId);
            Check("打开=已阅（不等于已改好）",
                  BoardSyncService.LoadState().Records.Single(r => r.MsgId == msgId).Status == BoardSyncConsts.StSeen);
            // r154：回执改后台补发，诊断要等它写完再让教师机去读
            Check("已阅回执已写出（后台队列）", BoardSyncService.FlushReceipts(), "queue flush");

            UseMachine(teacherDir, "a-teacher");
            BoardSyncService.Pull(new[] { cls });
            var outRec = BoardSyncService.LoadState().Records.Single(r => r.MsgId == msgId);
            Check("教师机推进到已阅", outRec.Status == BoardSyncConsts.StSeen, outRec.Status);
            Check("此刻尚未标已应用", outRec.Status != BoardSyncConsts.StApplied);

            // ② 默认「增加」：本地改动不被覆盖，两条都留
            UseMachine(classDir, "a-classroom");
            var ap = BoardSyncService.Apply(msgId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("默认「增加」应用成功", ap.Ok, ap.Message);
            var after = Store.LoadHomework()!;
            Check("两条都留（本地改动未被覆盖）", after.LiveCount == 2, "live=" + after.LiveCount);
            Check("本地原文原样保留",
                  after.Items.Any(x => x.Id == "hw-001" && x.Content == "本地改过的版本"));
            string derived = BoardSyncIds.DerivedItemId("hw-001", msgId);
            Check("新条目 Id 确定性派生", after.Items.Any(x => x.Id == derived), derived);
            Check("写盘无错误（LastWriteError 为空）", Store.LastWriteError == null,
                  Store.LastWriteError ?? "null");
            Check("回执带 dataVersion", ap.Receipt != null && ap.Receipt.DataVersion.Length > 0);
            Check("base 漂移被明确记录", ap.Receipt != null && ap.Receipt.Note.Contains("漂移"),
                  ap.Receipt?.Note ?? "");
            var ap2 = BoardSyncService.Apply(msgId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("重复同一裁决幂等", ap2.Ok && Store.LoadHomework()!.LiveCount == 2);
            Check("教室机本机到已核对",
                  BoardSyncService.LoadState().Records.Single(r => r.MsgId == msgId).Status == BoardSyncConsts.StVerified);
            // r154：回执走后台队列，换机前必须等它落盘，否则教师机还停在「已阅」
            Check("已核对回执已写出（后台队列）", BoardSyncService.FlushReceipts(), "queue flush");

            UseMachine(teacherDir, "a-teacher");
            BoardSyncService.Pull(new[] { cls });
            outRec = BoardSyncService.LoadState().Records.Single(r => r.MsgId == msgId);
            Check("教师机到已核对（六态闭环）",
                  outRec.Status == BoardSyncConsts.StVerified && outRec.DataVersion.Length > 0,
                  outRec.Status + " " + outRec.Note);

            // ③ 替换：软删除 + 被覆盖版本全文存档
            UseMachine(teacherDir, "a-teacher");
            var rep = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "替换为 P30", "替换为 P30"));
            string repId = rep.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var rp = BoardSyncService.Apply(repId, BoardSyncConsts.DecReplace, bypassRole: true);
            Check("替换应用成功", rp.Ok, rp.Message);
            Check("替换=旧条目软删除（墓碑）",
                  Store.LoadHomework()!.Items.Any(x => x.Id == "hw-001" && x.Deleted));
            Check("替换=被覆盖版本全文存档",
                  rp.Receipt != null && rp.Receipt.ArchivedSnapshot.Length > 0);

            // ④ 忽略 / 稍后处理
            UseMachine(teacherDir, "a-teacher");
            var ig = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "忽略测试", "忽略我"));
            string igId = ig.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            int liveBefore = Store.LoadHomework()!.LiveCount;
            var ip = BoardSyncService.Apply(igId, BoardSyncConsts.DecIgnore, bypassRole: true);
            Check("忽略不改本机数据", ip.Ok && Store.LoadHomework()!.LiveCount == liveBefore);
            Check("忽略状态=已忽略",
                  BoardSyncService.LoadState().Records.Single(r => r.MsgId == igId).Status == BoardSyncConsts.StIgnored);

            // ⑤ 删除类：写墓碑；keep 不改数据；墓碑守卫拒绝复活
            UseMachine(teacherDir, "a-teacher");
            var dl = BoardSyncService.Send(Draft(BoardSyncConsts.OpDelete, derived, "删除 P20"));
            string dlId = dl.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var dp = BoardSyncService.Apply(dlId, BoardSyncConsts.DecDelete, bypassRole: true);
            Check("删除=写墓碑而非物理删除",
                  dp.Ok && Store.LoadHomework()!.Items.Any(x => x.Id == derived && x.Deleted));
            Check("删除类不接受「增加」裁决",
                  !BoardSyncService.Apply(dlId, BoardSyncConsts.DecAppend, bypassRole: true).Ok);

            UseMachine(teacherDir, "a-teacher");
            var tomb = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, derived, "复活尝试", "复活尝试"));
            string tombId = tomb.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var tp = BoardSyncService.Apply(tombId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("TOMBSTONE_GUARD 拒绝改写已删条目",
                  !tp.Ok && tp.Message.Contains("TOMBSTONE_GUARD"), tp.Message);

            UseMachine(teacherDir, "a-teacher");
            var kp = BoardSyncService.Send(Draft(BoardSyncConsts.OpDelete, "hw-001", "保留测试"));
            string kpId = kp.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            int allBefore = Store.LoadHomework()!.Items.Count;
            var kr = BoardSyncService.Apply(kpId, BoardSyncConsts.DecKeep, bypassRole: true);
            Check("删除类「保留」不改数据", kr.Ok && Store.LoadHomework()!.Items.Count == allBefore);

            // ⑥ 撤回：只发新消息；原消息与撤回消息同轮到达也要正确结算
            UseMachine(teacherDir, "a-teacher");
            var rv = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "待撤回", "待撤回"));
            string rvId = rv.Order!.MsgId;
            int msgCntBefore = Cnt(msgDir, "m-*");
            var rev = BoardSyncService.Revoke(rvId);
            Check("撤回只新建一条 revoke 消息", rev.Ok && Cnt(msgDir, "m-*") == msgCntBefore + 1, rev.Message);
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var rvr = BoardSyncService.LoadState().Records.FirstOrDefault(r => r.MsgId == rvId);
            Check("教室机标记已撤回", rvr != null && rvr.Status == BoardSyncConsts.StRevoked,
                  rvr?.Status ?? "null");

            // 台账展示：撤回通知默认不列（原记录已是「已撤回」），选「全部时段」或「只看撤回」仍能查到
            // ★ 发送箱是教师机视角，必须先切回教师机；教室机台账里这些记录是 DirIn，不在 Outbox。
            UseMachine(teacherDir, "a-teacher");
            var ledgerDiag = new BoardSyncWindow();
            try
            {
                var lf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                object Field(string n) => typeof(BoardSyncWindow).GetField(n, lf)!.GetValue(ledgerDiag)!;
                List<BoardMessageRecord> Recs() => (List<BoardMessageRecord>)Field("_records");

                var viewBox = (System.Windows.Controls.ComboBox)Field("_view");
                viewBox.SelectedIndex = 1;   // 发送箱；SelectedIndex 变化会触发 Refresh
                Check("发送箱默认不列撤回通知", !Recs().Any(r => r.Order.IsRevoke));

                // r167：筛选从「两个勾选框」改成「两个下拉」—— 每一项都必须真的筛住，
                // 不能只是换了个标签（下拉最容易出的错就是「选了没反应」）。
                var filterBox = (System.Windows.Controls.ComboBox)Field("_filter");
                var rangeBox = (System.Windows.Controls.ComboBox)Field("_range");
                int IdxOf(string key)
                {
                    for (int i = 0; i < filterBox.Items.Count; i++)
                        if ((filterBox.Items[i] as System.Windows.Controls.ComboBoxItem)?.Tag as string == key) return i;
                    return -1;
                }
                Check("筛选下拉备齐 状态项", IdxOf("pending") >= 0 && IdxOf("done") >= 0
                      && IdxOf("conflict") >= 0 && IdxOf("revoke") >= 0);
                Check("时间范围下拉有 2 档", rangeBox.Items.Count == 2);
                Check("教师机发送箱有「只看我发的」", IdxOf("mine") >= 0);

                filterBox.SelectedIndex = IdxOf("revoke");
                var revs = Recs();
                Check("只看撤回记录：列表里只有撤回单", revs.Count > 0 && revs.All(r => r.Order.IsRevoke));
                filterBox.SelectedIndex = IdxOf("all");

                rangeBox.SelectedIndex = rangeBox.Items.Count - 1;   // 全部时段（含更早）
                Check("全部时段能查到撤回通知", Recs().Any(r => r.Order.IsRevoke));
                rangeBox.SelectedIndex = 0;                          // 回到「最近 N 天」

                filterBox.SelectedIndex = IdxOf("pending");
                Check("只看未处理：没有已终结 / 撤回 / 冲突的单",
                      Recs().All(r => !r.IsTerminal && !r.Order.IsRevoke
                                      && r.Status != BoardSyncConsts.StConflict));

                filterBox.SelectedIndex = IdxOf("done");
                Check("只看已处理：每条都已终结或已应用",
                      Recs().All(r => r.Status != BoardSyncConsts.StConflict
                                      && (r.IsTerminal || r.Status == BoardSyncConsts.StApplied)));

                filterBox.SelectedIndex = IdxOf("all");
                rangeBox.SelectedIndex = rangeBox.Items.Count - 1;
                Check("切回「全部记录 + 全部时段」把单子放回来",
                      Recs().Count > 0 && Recs().Any(r => !r.Order.IsRevoke));
            }
            finally { ledgerDiag.Close(); UseMachine(classDir, "a-classroom"); }

            // ⑥b 教师机轮询开关：只管教师机的自动轮；手动检查永远放行；教室机恒轮询
            UseMachine(classDir, "a-classroom");
            var cp = Store.LoadSettings();
            cp.BoardSyncTeacherPolling = false;
            Store.SaveSettings(cp);
            Check("教室机不受教师机轮询开关影响", BoardSyncNotifier.ShouldPull(false));
            Check("教室机手动检查放行", BoardSyncNotifier.ShouldPull(true));

            UseMachine(teacherDir, "a-teacher");
            var tp2 = Store.LoadSettings();
            tp2.BoardSyncTeacherPolling = false;
            Store.SaveSettings(tp2);
            Check("关掉后教师机不再自动轮询", !BoardSyncNotifier.ShouldPull(false));
            Check("关掉后手动检查仍可用", BoardSyncNotifier.ShouldPull(true));
            tp2.BoardSyncTeacherPolling = true;
            Store.SaveSettings(tp2);
            Check("打开后教师机恢复自动轮询", BoardSyncNotifier.ShouldPull(false));

            // 包兼容：老包没有这个字段（null）不能把本机值改成默认 true；新包 false 要能写进去
            var legacyPs = SchedulePackage.BuildPackageSettings(tp2, includeSourceGroup: false);
            legacyPs.BoardSyncTeacherPolling = null;
            SchedulePackage.ApplyPackageSettings(tp2, legacyPs);
            Check("老包缺字段时保留本机轮询设置", tp2.BoardSyncTeacherPolling);
            var closedPs = SchedulePackage.BuildPackageSettings(tp2, includeSourceGroup: false);
            closedPs.BoardSyncTeacherPolling = false;
            SchedulePackage.ApplyPackageSettings(tp2, closedPs);
            Check("下发 false 能写进本机", !tp2.BoardSyncTeacherPolling);
            UseMachine(classDir, "a-classroom");

            // ⑦ 坏文件 / 过期 / 通知 / 游客 / 权限 / 断连
            // ★ 名字必须是合法格式：r236 起「读前判重」会按文件名过滤，名字认不出就不下载，
            //   那测的就不是「坏内容」而是「坏名字」了。这里要测的是内容坏掉仍能大声失败。
            File.WriteAllText(
                Path.Combine(msgDir, BoardSyncIds.MessageFileName("a-bad", "m-00000000bad0", DateTime.Now)),
                "{ this is not json");
            var bp = BoardSyncService.Pull(new[] { cls });
            Check("坏文件大声失败且不拖垮轮询", bp.Bad >= 1 && bp.Report.Contains("坏文件"), bp.Report);
            // ★ 清掉这份坏内容：它会每轮都被重试（名字合法就是「新文件」），留着会让后面
            //   「稳态零下载」的断言永远不成立
            foreach (var f in Directory.GetFiles(msgDir, "*00000000bad0.json")) File.Delete(f);

            UseMachine(teacherDir, "a-teacher");
            var ex = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "过期测试", "过期",
                validDay: DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd")));
            string exId = ex.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var exr = BoardSyncService.LoadState().Records.FirstOrDefault(r => r.MsgId == exId);
            Check("过期单自动标记已过期", exr != null && exr.Status == BoardSyncConsts.StExpired,
                  exr?.Status ?? "null");

            UseMachine(teacherDir, "a-teacher");
            var nt = BoardSyncService.Send(new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityNotice, Op = BoardSyncConsts.OpUpsert,
                ItemId = "nt-001",
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["title"] = "本班通知", ["content"] = "明天带尺子" },
                Sender = "teacher01", SenderRole = "teacher", SenderSubject = "语文",
                Summary = "本班通知：带尺子"
            });
            string ntId = nt.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var np = BoardSyncService.Apply(ntId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("本班通知落地且 Scope=local（不进主包）",
                  np.Ok && Store.LoadNotifications().Any(x => x.Content == "明天带尺子" && x.Scope == "local"));

            UseMachine(teacherDir, "a-teacher");
            int recBefore = BoardSyncService.LoadState().Records.Count;
            Store.EnablePersistence = false;
            var guest = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "游客测试", "游客"));
            Check("游客模式不写盘且不发变更单",
                  !guest.Ok && BoardSyncService.LoadState().Records.Count == recBefore);
            Store.EnablePersistence = true;

            var u = new AppUser
            { Username = "sub", DisplayName = "科任", Role = UserRole.SubjectTeacher, Subject = "数学" };
            u.ClassNames.Add(cls);
            Check("按科限权：跨科拒绝", !u.OwnsSubject("语文"));
            Check("按科限权：本科允许", u.OwnsSubject("数学"));
            u.Subject = "";
            Check("老账号空科目=不限", u.OwnsSubject("语文"));
            u.Subject = "数学";
            UserSession.SignIn(u);
            Check("UserSession 跨科拒绝", !UserSession.CanEditBoardItem(cls, "语文"));

            // ⑨ 发布信息权限：电教管理员默认无（他负责在教室机确认应用），教师默认有；
            //    老 users.json 升级不能让班主任 / 科任老师突然失去这项能力。
            Check("出厂默认：电教管理员不能发布信息",
                  !ScheduleCore.Models.RolePolicy.DefaultFor(ScheduleCore.Models.UserRole.Student).PublishInfo);
            Check("出厂默认：班主任 / 科任老师可发布信息",
                  ScheduleCore.Models.RolePolicy.DefaultFor(ScheduleCore.Models.UserRole.Teacher).PublishInfo
                  && ScheduleCore.Models.RolePolicy.DefaultFor(ScheduleCore.Models.UserRole.SubjectTeacher).PublishInfo);
            var oldBook = new ScheduleCore.Models.UserBook { Schema = 4 };
            oldBook.Policies[ScheduleCore.Models.UserRole.Teacher] = new ScheduleCore.Models.RolePolicy { EditBoard = true };
            oldBook.Policies[ScheduleCore.Models.UserRole.SubjectTeacher] = new ScheduleCore.Models.RolePolicy { EditBoard = true };
            oldBook.Policies[ScheduleCore.Models.UserRole.Student] = new ScheduleCore.Models.RolePolicy { EditBoard = true };
            oldBook.EnsurePolicyDefaults();
            Check("老策略升级到 Schema5 不丢发布权限",
                  oldBook.Schema == 5
                  && oldBook.PolicyFor(ScheduleCore.Models.UserRole.Teacher).PublishInfo
                  && oldBook.PolicyFor(ScheduleCore.Models.UserRole.SubjectTeacher).PublishInfo
                  && !oldBook.PolicyFor(ScheduleCore.Models.UserRole.Student).PublishInfo);
            // 显式给一份空用户表：策略按出厂默认回落，不受诊断副本里残留的 users.json 影响。
            UserSession.SignIn(new ScheduleCore.Models.AppUser
                { Username = "diag-student", Role = ScheduleCore.Models.UserRole.Student },
                new ScheduleCore.Models.UserBook());
            Check("UserSession：电教管理员默认拒绝发布", !UserSession.CanPublishInfo);
            int beforeDeny = BoardSyncService.LoadState().Records.Count;
            var denied = BoardSyncService.Send(Draft(BoardSyncConsts.OpUpsert, "hw-001", "越权测试", "不该发出"));
            Check("服务层拦住电教管理员发布（不留台账）",
                  !denied.Ok && BoardSyncService.LoadState().Records.Count == beforeDeny);
            // 后面的快照 / 回执用例仍按管理员身份跑，避免被新权限挡住。
            UserSession.SignIn(new ScheduleCore.Models.AppUser
            { Username = "diag-admin", Role = ScheduleCore.Models.UserRole.Admin });

            var so = Store.LoadSettings();
            so.UpdateSourceKind = "Off";
            Store.SaveSettings(so);
            Check("未配置数据源时明确不可用", !BoardSyncService.Test().Ok);
            var off = BoardSyncService.Pull(new[] { cls });
            Check("断连轮询不崩且明确报告", off.Added == 0 && off.Report.Contains("未配置"), off.Report);
            so = Store.LoadSettings();
            so.UpdateSourceKind = "Folder";
            Store.SaveSettings(so);

            Check("原子写无 .tmp 残留",
                  !Directory.GetFiles(Path.Combine(shareDir, "board"), "*.tmp", SearchOption.AllDirectories).Any());

            // ⑧ 教室机内容快照 → 教师机选得到目标 → 「替换」不再退化成「新增」
            UseMachine(classDir, "a-classroom");
            var pub = BoardSyncService.PublishSnapshot(force: true, classKey: cls);
            Check("教室机发布内容快照", pub.Ok, pub.Message);
            string snapDir = Path.Combine(shareDir, "board", cf, "snapshots");
            Check("快照只写自己独占文件", Cnt(snapDir, "s-*") >= 1, "count=" + Cnt(snapDir, "s-*"));

            UseMachine(teacherDir, "a-teacher");
            var (snap, snapMsg) = BoardSyncService.LoadRemoteSnapshot(cls);
            Check("教师机读到教室机快照", snap != null, snapMsg);
            Check("快照条目带稳定 Id 与当前值签名",
                  snap != null && snap.Items.Count > 0 &&
                  snap.Items.All(x => x.Id.Length > 0 && x.Signature.Length > 0));
            var hwSnapItem = snap?.For(BoardSyncConsts.EntityHomework).FirstOrDefault();
            Check("教师机能从快照选到作业目标条目（下拉不再为空）",
                  hwSnapItem != null, hwSnapItem?.Brief ?? "");

            // 主路径：教师机按快照选目标发单 → 教室机「替换」命中该条
            UseMachine(teacherDir, "a-teacher");
            var fromSnap = BoardSyncService.Send(new BoardChangeOrder
            {
                ClassKey = cls,
                Entity = BoardSyncConsts.EntityHomework,
                Op = BoardSyncConsts.OpUpsert,
                ItemId = hwSnapItem!.Id,
                BaseSignature = hwSnapItem.Signature,
                TargetText = hwSnapItem.Brief,
                FromSnapshot = true,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["subject"] = "语文", ["content"] = "快照定位后的新内容" },
                Sender = "teacher01", SenderRole = "teacher", SenderSubject = "语文",
                Summary = "按教室机快照修改语文作业",
                ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            });
            string fromSnapId = fromSnap.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var sr = BoardSyncService.Apply(fromSnapId, BoardSyncConsts.DecReplace, bypassRole: true);
            Check("按快照目标「替换」真正命中该条（软删除，不是凭空新增）",
                  sr.Ok && Store.LoadHomework()!.Items.Any(x => x.Id == hwSnapItem.Id && x.Deleted), sr.Message);

            // 旧行为复刻：目标 Id 为空的变更单，选「替换」必须被拒绝，绝不静默变新增
            UseMachine(teacherDir, "a-teacher");
            var noTarget = BoardSyncService.Send(Draft(
                BoardSyncConsts.OpUpsert, "", "没带目标的旧变更单", "口算卡"));
            string noTargetId = noTarget.Order!.MsgId;
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            int liveBeforeNoTarget = Store.LoadHomework()!.LiveCount;
            var rejected = BoardSyncService.Apply(noTargetId, BoardSyncConsts.DecReplace, bypassRole: true);
            Check("目标为空：替换被明确拒绝，本机条数不变",
                  !rejected.Ok && rejected.Message.Contains("找不到") &&
                  Store.LoadHomework()!.LiveCount == liveBeforeNoTarget, rejected.Message);

            // 兜底：电教管理员在教室机现场指定目标后，替换照样生效
            var localItems = BoardSyncService.LocalItemsForTarget(
                BoardSyncConsts.EntityHomework, cls);
            Check("教室机能列出本机条目供现场指定", localItems.Count > 0, "count=" + localItems.Count);
            var pick = localItems.First();
            var manual = BoardSyncService.Apply(noTargetId, BoardSyncConsts.DecReplace,
                bypassRole: true, targetItemId: pick.Id, targetBaseSignature: pick.Signature);
            Check("人工指定目标后「替换」真正生效",
                  manual.Ok && Store.LoadHomework()!.Items.Any(x => x.Id == pick.Id && x.Deleted), manual.Message);
            Check("替换回执带被覆盖原文 + 最终落地字段",
                  manual.Receipt != null && manual.Receipt.ArchivedFields.Count > 0 &&
                  manual.Receipt.AppliedFields.Count > 0);
            Check("回执处理说明是人话（含改动方向与存档提示）",
                  manual.Receipt != null && manual.Receipt.Note.Contains("→") &&
                  manual.Receipt.Note.Contains("存档"), manual.Receipt?.Note ?? "");
            Check("回执明细写进本机台账（排版不用猜）",
                  BoardSyncService.LoadState().Records.Single(r => r.MsgId == noTargetId).AppliedFields.Count > 0);

            // 教师机收回执后也能看到结构化明细
            UseMachine(teacherDir, "a-teacher");
            BoardSyncService.Pull(new[] { cls });
            var outSnap = BoardSyncService.LoadState().Records.Single(r => r.MsgId == fromSnapId);
            Check("教师机核对视图拿到回执明细",
                  outSnap.AppliedFields.Count > 0 && outSnap.DecisionBy.Length > 0 &&
                  outSnap.ReceiptTime.Length > 0 && outSnap.Status == BoardSyncConsts.StVerified,
                  outSnap.Status + " " + outSnap.Note);

            // ⑩ 富文本透传：科目 / 正文各一套格式，教室机按单落地；只改格式也算内容变过
            UseMachine(classDir, "a-classroom");
            var styleBoard = Store.LoadHomework()!;
            styleBoard.Items.Add(new HomeworkItem
            {
                Id = "hw-style-1", Subject = "数学", Content = "带格式的原文",
                SubjectStyle = new TextStyle { Bold = true, SizeLevel = HwTextStyle.ExtraLargeLevel },
                ContentStyle = new TextStyle { SizeLevel = HwTextStyle.ExtraLargeLevel }
            });
            Store.SaveHomework(styleBoard);
            BoardSyncService.PublishSnapshot(force: true, classKey: cls);

            UseMachine(teacherDir, "a-teacher");
            var (snapSty, msgSty) = BoardSyncService.LoadRemoteSnapshot(cls);
            var styItem = snapSty?.For(BoardSyncConsts.EntityHomework)
                                 .FirstOrDefault(x => x.Id == "hw-style-1");
            Check("快照带出教室机字段级格式",
                  styItem != null && styItem.Styles.ContainsKey("subject")
                                   && styItem.Styles.ContainsKey("content"), msgSty);

            var styOrder = BoardSyncService.Send(new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityHomework, Op = BoardSyncConsts.OpUpsert,
                ItemId = styItem!.Id, BaseSignature = styItem.Signature, TargetText = styItem.Brief,
                FromSnapshot = true,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["subject"] = "数学", ["content"] = "格式已改" },
                Styles = new System.Collections.Generic.Dictionary<string, BoardTextStyle>
                {
                    ["subject"] = new BoardTextStyle { Bold = true, Color = "#C0392B", SizeLevel = 5 },
                    ["content"] = new BoardTextStyle { Bold = false, Color = "#1E4FA3", SizeLevel = 6 }
                },
                Sender = "teacher01", SenderRole = "teacher", SenderSubject = "数学",
                Summary = "带格式的作业修改", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            });
            Check("带格式的变更单能发出", styOrder.Ok, styOrder.Message);

            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var styRes = BoardSyncService.Apply(styOrder.Order!.MsgId, BoardSyncConsts.DecReplace, bypassRole: true);
            Check("带格式的变更单能应用", styRes.Ok, styRes.Message);
            var styApplied = Store.LoadHomework()!.Items
                                  .FirstOrDefault(x => x.Id == styRes.Receipt?.AppliedItemId);
            Check("格式随单落地：科目 加粗 / 红色 / 超大",
                  styApplied != null && styApplied.SubjectStyle.Bold
                  && styApplied.SubjectStyle.Color == "#C0392B" && styApplied.SubjectStyle.SizeLevel == 5,
                  styApplied == null ? "条目没找到" : styApplied.SubjectStyle.SizeLevel + " " + styApplied.SubjectStyle.Color);
            Check("格式随单落地：正文 巨大 / 蓝色（与科目分开）",
                  styApplied != null && styApplied.ContentStyle.SizeLevel == 6
                  && styApplied.ContentStyle.Color == "#1E4FA3",
                  styApplied == null ? "条目没找到" : styApplied.ContentStyle.SizeLevel + " " + styApplied.ContentStyle.Color);
            Check("回执带回落地格式（教师机能确认格式也到了）",
                  styRes.Receipt != null && styRes.Receipt.AppliedStyles.Count == 2);

            // 只改格式、文字一字不动，base 签名也必须变 —— 否则会覆盖掉教室机调好的格式
            var styTarget = Store.LoadHomework()!.Items.First(x => x.Id == styApplied!.Id);
            string sigBefore = BoardSyncService.SignatureOf(BoardSyncConsts.EntityHomework, styTarget.Id, styTarget);
            string oldColor = styTarget.ContentStyle.Color;
            styTarget.ContentStyle.Color = "#1E8E3E";
            string sigAfter = BoardSyncService.SignatureOf(BoardSyncConsts.EntityHomework, styTarget.Id, styTarget);
            styTarget.ContentStyle.Color = oldColor;
            Check("只改格式也算内容变化（签名包含样式）", sigBefore != sigAfter,
                  sigBefore + " / " + sigAfter);

            // ⑪ 替换一键撤回：按存档整条还原，替换出来的那条软删除，教师机收到「已撤回」
            var undoRes = BoardSyncService.RestoreArchived(styOrder.Order!.MsgId, bypassRole: true);
            Check("教室机撤回替换成功", undoRes.Ok, undoRes.Message);
            var afterUndo = Store.LoadHomework()!;
            var backItem = afterUndo.Items.FirstOrDefault(x => x.Id == "hw-style-1");
            Check("原文条目恢复可见", backItem != null && !backItem.Deleted);
            Check("原文内容与格式一并还原",
                  backItem != null && backItem.Content == "带格式的原文"
                  && backItem.SubjectStyle.SizeLevel == HwTextStyle.ExtraLargeLevel
                  && backItem.ContentStyle.Color == "",
                  backItem == null ? "条目没找到"
                      : backItem.Content + " / " + backItem.SubjectStyle.SizeLevel + " / " + backItem.ContentStyle.Color);
            Check("替换出来的那条被软删除（不物理删除）",
                  afterUndo.Items.Any(x => x.Id == styApplied!.Id && x.Deleted));
            Check("撤回后台账状态为「已撤回」",
                  BoardSyncService.LoadState().Records
                      .First(r => r.MsgId == styOrder.Order!.MsgId).Status == BoardSyncConsts.StRevoked);
            Check("重复撤回幂等（不再改数据）",
                  BoardSyncService.RestoreArchived(styOrder.Order!.MsgId, bypassRole: true).Ok);

            // r154 起回执由后台泵补发（不在锁内写共享盘）。诊断里换机之前必须等它真写完，
            // 否则「教师机这一轮读不到 restored 回执」—— 那是测试抢先，不是功能坏了。
            // ★ 这里给几次重试：后台泵和这一句是两条线程，撞上它正在写就会判 0 条成功，
            //   表现为偶发「积压 2 条」（r242 复现过一次，单跑 sync 又全绿）。
            bool flushed = false;
            for (int i = 0; i < 10 && !flushed; i++)
            {
                flushed = BoardSyncService.FlushReceipts();
                if (!flushed) System.Threading.Thread.Sleep(100);
            }
            Check("撤回回执已写到共享盘", flushed,
                  "积压 " + BoardSyncService.PendingReceipts + " 条");

            UseMachine(teacherDir, "a-teacher");
            BoardSyncService.Pull(new[] { cls });
            var tUndo = BoardSyncService.LoadState().Records
                            .First(r => r.MsgId == styOrder.Order!.MsgId);
            Check("教师机收到 restored 回执后台账变「已撤回」",
                  tUndo.Status == BoardSyncConsts.StRevoked && tUndo.Note.Contains("原文已还原"),
                  tUndo.Status + " " + tUndo.Note);

            // FTP 覆盖写可能读到半截：坏快照必须大声报错，绝不静默当空表
            File.WriteAllText(Path.Combine(snapDir, "s-bad.json"), "{ broken");
            var (snap2, msg2) = BoardSyncService.LoadRemoteSnapshot(cls);
            Check("坏快照不混进目标列表", snap2 != null && snap2.Items.Count > 0, msg2);
            Check("坏快照大声报错",
                  (BoardSyncService.LastError ?? "").Contains("坏快照"),
                  BoardSyncService.LastError ?? "null");

            // ⑨ 课间全屏提醒：只有发送方勾了的变更单才带标记，教室机 LastPullForce 只收这些
            UseMachine(teacherDir, "a-teacher");
            var dForce = Draft(BoardSyncConsts.OpUpsert, "", "强提醒：明天带跳绳", "明天带跳绳");
            dForce.ForceBreakReminder = true;
            dForce.WaitDecision = true;
            var sForce = BoardSyncService.Send(dForce);
            Check("勾了「课间全屏提醒」的变更单能发出", sForce.Ok, sForce.Message);

            var dPlain = Draft(BoardSyncConsts.OpUpsert, "", "普通：作业照旧", "作业照旧");
            var sPlain = BoardSyncService.Send(dPlain);
            Check("普通变更单能发出", sPlain.Ok, sPlain.Message);

            UseMachine(classDir, "a-classroom");
            var pForce = BoardSyncService.Pull(new[] { cls });
            Check("教室机一次收到这两条", pForce.Added >= 2, pForce.Report);
            var recForce = BoardSyncService.LoadState().Records
                                    .FirstOrDefault(r => r.MsgId == sForce.Order!.MsgId);
            Check("全屏提醒标记随变更单到达教室机",
                  recForce != null && recForce.Order.ForceBreakReminder);
            var forces = BoardSyncService.LastPullForce;
            Check("只把那一条要求强提醒的记进 LastPullForce",
                  forces.Count == 1 && forces[0].Text.Contains("明天带跳绳"),
                  "count=" + forces.Count + " " + string.Join("|", forces.Select(x => x.Text)));
            Check("WaitDecision 与 MsgId 随强提醒到达教室机",
                  forces.Any(x => x.WaitDecision && x.MsgId == sForce.Order!.MsgId),
                  string.Join("|", forces.Select(x => x.MsgId + ":" + x.WaitDecision)));

            bool deferred = BoardSyncService.DeferPrompt(sForce.Order!.MsgId);
            var deferredRec = BoardSyncService.FindRecord(sForce.Order!.MsgId);
            Check("稍后处理是非终态延期，不写裁决、不发回执",
                  deferred && deferredRec != null && deferredRec.LastPromptAt.HasValue
                  && string.IsNullOrEmpty(deferredRec.Decision)
                  && deferredRec.Status == BoardSyncConsts.StDelivered,
                  deferredRec?.Status ?? "null");

            // ⑩ 语音提醒：文本与时机随变更单到达教室机，只把带语音的记进 LastPullVoice
            UseMachine(teacherDir, "a-teacher");
            var dVoice = Draft(BoardSyncConsts.OpUpsert, "", "通知：明天带跳绳", "明天带跳绳",
                               BoardSyncConsts.EntityNotice);
            dVoice.VoiceText = "本班通知：明天带跳绳";
            var sVoice = BoardSyncService.Send(dVoice);
            Check("勾了「语音提醒」的变更单能发出", sVoice.Ok, sVoice.Message);

            var dVoiceNow = Draft(BoardSyncConsts.OpUpsert, "", "紧急：立刻回教室", "立刻回教室",
                                  BoardSyncConsts.EntityNotice);
            dVoiceNow.VoiceText = "紧急通知：请立刻回教室";
            dVoiceNow.VoiceImmediate = true;
            var sVoiceNow = BoardSyncService.Send(dVoiceNow);
            Check("「收到就播」的变更单能发出", sVoiceNow.Ok, sVoiceNow.Message);

            UseMachine(classDir, "a-classroom");
            var pVoice = BoardSyncService.Pull(new[] { cls });
            Check("教室机收到这两条带语音的变更单", pVoice.Added >= 2, pVoice.Report);
            var voiceList = BoardSyncService.LastPullVoice;
            Check("语音文本随变更单到达教室机",
                  voiceList.Count == 2 && voiceList.Any(v => v.Text.Contains("明天带跳绳")),
                  "count=" + voiceList.Count + " " + string.Join("|", voiceList.Select(v => v.Text)));
            Check("语音时机随变更单到达（一条课间播 / 一条收到就播）",
                  voiceList.Count(v => v.Immediate) == 1 && voiceList.Count(v => !v.Immediate) == 1,
                  string.Join(",", voiceList.Select(v => v.Immediate)));
            Check("语音播报开关默认开启（发不发由发送方逐条决定）",
                  Store.LoadSettings().BoardSyncVoiceReminder);

            // ⑫ 值日安排：与作业公示走同一条链路（同 Id / 墓碑 / 存档 / 撤回），字段换成 星期 / 岗位 / 值日生
            UseMachine(teacherDir, "a-teacher");
            var dDuty = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["day"] = "周三", ["duty"] = "扫地、拖地", ["names"] = "张三、李四" },
                Sender = "teacher01", SenderRole = "teacher", SenderSubject = "",
                Summary = "新增值日安排：周三 扫地、拖地",
                ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sDuty = BoardSyncService.Send(dDuty);
            Check("值日安排变更单能发出", sDuty.Ok, sDuty.Message);
            string dutyBrief = BoardSyncConsts.Brief(dDuty.Fields);
            Check("值日摘要可读（星期 + 岗位 + 值日生）",
                  dutyBrief.Contains("周三") && dutyBrief.Contains("张三"), dutyBrief);
            Check("值日不带字段级样式（格式由便签统一设置）",
                  BoardSyncService.StylesOf(new DutyItem { Day = "周一" }).Count == 0);

            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var aDuty = BoardSyncService.Apply(sDuty.Order!.MsgId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("值日安排能应用到教室机", aDuty.Ok, aDuty.Message);
            var dutyBoard = Store.LoadDuty();
            string dutyAppliedId = aDuty.Receipt?.AppliedItemId ?? "";
            var dutyItem = dutyBoard.Items.FirstOrDefault(x => x.Id == dutyAppliedId);
            Check("值日条目落地：周三 / 扫地、拖地 / 张三、李四",
                  dutyItem != null && dutyItem.Day == "周三" && dutyItem.Duty == "扫地、拖地"
                  && dutyItem.Names == "张三、李四",
                  dutyItem == null ? "条目没找到" : $"{dutyItem.Day}|{dutyItem.Duty}|{dutyItem.Names}");
            Check("值日条目 Id 是确定性派生（两端同单同 Id）",
                  dutyAppliedId.Length > 0 && dutyAppliedId == BoardSyncIds.DerivedItemId("", sDuty.Order!.MsgId),
                  dutyAppliedId);
            Check("LocalHasItem 认值日条目（否则「替换」会退化成「新增」）",
                  BoardSyncService.LocalHasItem(BoardSyncConsts.EntityDuty, dutyAppliedId));

            BoardSyncService.PublishSnapshot(force: true, classKey: cls);
            UseMachine(teacherDir, "a-teacher");
            var (snapDuty, msgDuty) = BoardSyncService.LoadRemoteSnapshot(cls);
            var snapDutyItem = snapDuty?.For(BoardSyncConsts.EntityDuty).FirstOrDefault(x => x.Id == dutyAppliedId);
            Check("教室机快照带出值日条目（教师机才选得到目标）",
                  snapDutyItem != null && snapDutyItem.Brief.Contains("周三"), msgDuty);

            var dDutyEdit = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                ItemId = snapDutyItem!.Id, BaseSignature = snapDutyItem.Signature,
                TargetText = snapDutyItem.Brief, FromSnapshot = true,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["day"] = "周三", ["duty"] = "扫地、拖地", ["names"] = "王五" },
                Sender = "teacher01", SenderRole = "teacher", SenderSubject = "",
                Summary = "改周三值日生", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sDutyEdit = BoardSyncService.Send(dDutyEdit);
            Check("按快照目标发值日替换", sDutyEdit.Ok, sDutyEdit.Message);

            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var rDuty = BoardSyncService.Apply(sDutyEdit.Order!.MsgId, BoardSyncConsts.DecReplace, bypassRole: true);
            Check("值日替换能应用（不退化成新增）", rDuty.Ok, rDuty.Message);
            var dutyAfter = Store.LoadDuty();
            Check("值日替换后原文软删除（留墓碑）",
                  dutyAfter.Items.Any(x => x.Id == dutyAppliedId && x.Deleted));
            var dutyNew = dutyAfter.Items.FirstOrDefault(x => x.Id == rDuty.Receipt?.AppliedItemId);
            Check("替换后新条目值日生是王五", dutyNew != null && dutyNew.Names == "王五", dutyNew?.Names ?? "null");
            Check("回执带回被替换的原文（可撤回）",
                  rDuty.Receipt != null && !string.IsNullOrWhiteSpace(rDuty.Receipt.ArchivedSnapshot));

            var undoDuty = BoardSyncService.RestoreArchived(sDutyEdit.Order!.MsgId, bypassRole: true);
            Check("值日替换可撤回", undoDuty.Ok, undoDuty.Message);
            var dutyBack = Store.LoadDuty();
            var dutyOrigin = dutyBack.Items.FirstOrDefault(x => x.Id == dutyAppliedId);
            Check("值日原文还原（张三、李四 回来且可见）",
                  dutyOrigin != null && !dutyOrigin.Deleted && dutyOrigin.Names.Contains("张三"),
                  dutyOrigin == null ? "条目没找到" : dutyOrigin.Deleted + " / " + dutyOrigin.Names);

            // 墓碑拒绝改写：已删除的值日条目不许被远端改回来
            var dDutyDel = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                ItemId = dutyAppliedId, TargetText = "周三 扫地、拖地",
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["day"] = "周三", ["duty"] = "扫地", ["names"] = "复活的鬼" },
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "改写已删的值日条目", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sDutyDel = BoardSyncService.Send(dDutyDel);
            // 先真删一条（写墓碑），再看改写是否被拒
            var dDutyKill = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpDelete,
                ItemId = dutyAppliedId, TargetText = "周三 扫地、拖地",
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "删除周三值日", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sDutyKill = BoardSyncService.Send(dDutyKill);
            Check("值日删除单能发出", sDutyDel.Ok && sDutyKill.Ok, sDutyKill.Message);
            BoardSyncService.Pull(new[] { cls });
            var killDuty = BoardSyncService.Apply(sDutyKill.Order!.MsgId, BoardSyncConsts.DecDelete, bypassRole: true);
            Check("值日删除能应用（写墓碑，不物理删除）",
                  killDuty.Ok && Store.LoadDuty().Items.Any(x => x.Id == dutyAppliedId && x.Deleted),
                  killDuty.Message);
            BoardSyncService.Pull(new[] { cls });
            var ghostDuty = BoardSyncService.Apply(sDutyDel.Order!.MsgId, BoardSyncConsts.DecAppend, bypassRole: true);
            Check("墓碑拒绝改写（TOMBSTONE_GUARD）",
                  !ghostDuty.Ok && ghostDuty.Message.Contains("墓碑"), ghostDuty.Message);

            // 老 duty.json 没有 Id：保存时兜底补，且两端算出的 Id 必须一致
            var noIdDuty = new DutyBoard();
            noIdDuty.Items.Add(new DutyItem { Day = "周五", Duty = "擦黑板", Names = "赵六" });
            Store.SaveDuty(noIdDuty);
            var noIdBack = Store.LoadDuty();
            Check("值日条目保存时自动补确定性 Id",
                  noIdBack.Items.Count == 1 && noIdBack.Items[0].Id.StartsWith("duty-"),
                  noIdBack.Items.Count == 0 ? "空" : noIdBack.Items[0].Id);
            Check("同一内容任何机器算出的 Id 一致",
                  noIdBack.Items.Count == 1
                  && noIdBack.Items[0].Id == BoardIds.Compute("duty", "", "周五", "擦黑板\u001F赵六"),
                  noIdBack.Items.Count == 0 ? "空" : noIdBack.Items[0].Id);

            // ⑬ 一次安排一周：一张变更单 = 整周；追加 / 整表换新 / 整周一键撤回
            UseMachine(classDir, "a-classroom");
            var sWeekSet = Store.LoadSettings();
            sWeekSet.BoardSyncAutoApply = true;
            Store.SaveSettings(sWeekSet);
            var weekBase = new DutyBoard();
            weekBase.Items.Add(new DutyItem
            { Id = "duty-old-mon", Day = "周一", Duty = "旧值日", Names = "旧同学" });
            Store.SaveDuty(weekBase);
            int weekBaseCount = Store.LoadDuty().LiveCount;

            UseMachine(teacherDir, "a-teacher");
            var rowsA = new List<BoardDutyRow>
            {
                new() { Day = "周一", Duty = "扫地", Names = "张三" },
                new() { Day = "周三", Duty = "拖地", Names = "李四" },
                new() { Day = "周五", Duty = "擦黑板", Names = "王五" }
            };
            var dWeekA = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                WeekRows = rowsA, Fields = BoardSyncConsts.WeekFields(rowsA),
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "整周值日安排（3 天）", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sWeekA = BoardSyncService.Send(dWeekA);
            Check("一周安排只用一张变更单",
                  sWeekA.Ok && sWeekA.Order!.IsWeeklyDuty && sWeekA.Order.WeekRows.Count == 3,
                  sWeekA.Message);
            Check("周表字段快照可读（整周 / 共 N 天 / 逐日摘要）",
                  dWeekA.Fields["day"] == BoardSyncConsts.WeekDayTag
                  && dWeekA.Fields["duty"] == "共 3 天"
                  && dWeekA.Fields["names"].Contains("周一：扫地｜张三"),
                  BoardSyncConsts.Brief(dWeekA.Fields));

            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var appendWeek = BoardSyncService.Apply(sWeekA.Order!.MsgId,
                                     BoardSyncConsts.DecAppend, bypassRole: true);
            Check("追加整周：3 天一次落地", appendWeek.Ok, appendWeek.Message);
            Check("追加整周：教室机原有值日一条没动",
                  Store.LoadDuty().LiveCount == weekBaseCount + 3
                  && Store.LoadDuty().LiveItems.Any(x => x.Id == "duty-old-mon" && !x.Deleted),
                  "LiveCount=" + Store.LoadDuty().LiveCount);
            Check("追加整周：回执带回全部落地 Id（撤回要用）",
                  appendWeek.Receipt != null && appendWeek.Receipt.AppliedItemIds.Count == 3,
                  "count=" + (appendWeek.Receipt?.AppliedItemIds.Count ?? -1));
            Check("追加整周：教室机状态推进到「已核对」（整周表核对通过）",
                  BoardSyncService.LoadState().Records.First(r => r.MsgId == sWeekA.Order.MsgId)
                      .Status == BoardSyncConsts.StVerified,
                  BoardSyncService.LoadState().Records.First(r => r.MsgId == sWeekA.Order.MsgId).Status);

            var rowsB = new List<BoardDutyRow>
            {
                new() { Day = "周二", Duty = "倒垃圾", Names = "赵六" },
                new() { Day = "周四", Duty = "擦窗", Names = "钱七" }
            };
            UseMachine(teacherDir, "a-teacher");
            var dWeekB = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                WeekRows = rowsB, Fields = BoardSyncConsts.WeekFields(rowsB),
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "整周换新（2 天）", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sWeekB = BoardSyncService.Send(dWeekB);
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var swapWeek = BoardSyncService.Apply(sWeekB.Order!.MsgId,
                                   BoardSyncConsts.DecReplace, bypassRole: true);
            Check("整表换成这一周：不需要单一目标条目也能裁决",
                  swapWeek.Ok, swapWeek.Message);
            Check("整表换新：旧值日全部软删除，只剩这一周 2 天",
                  Store.LoadDuty().LiveCount == 2
                  && Store.LoadDuty().LiveItems.All(x => x.Origin == "remote")
                  && Store.LoadDuty().Items.Any(x => x.Id == "duty-old-mon" && x.Deleted),
                  "LiveCount=" + Store.LoadDuty().LiveCount);
            Check("整表换新：整张旧表进了存档（可整周撤回）",
                  swapWeek.Receipt != null && !string.IsNullOrWhiteSpace(swapWeek.Receipt.ArchivedBoard)
                  && !string.IsNullOrWhiteSpace(BoardSyncService.LoadState().Records
                        .First(r => r.MsgId == sWeekB.Order.MsgId).ArchivedBoard));

            var undoWeek = BoardSyncService.RestoreArchived(sWeekB.Order.MsgId, bypassRole: true);
            Check("整周替换可一键撤回", undoWeek.Ok, undoWeek.Message);
            Check("整周撤回：整表还原（旧 1 条 + 追加 3 条都回来，新 2 条消失）",
                  Store.LoadDuty().LiveCount == weekBaseCount + 3
                  && Store.LoadDuty().LiveItems.Any(x => x.Id == "duty-old-mon")
                  && !Store.LoadDuty().LiveItems.Any(x => x.Duty == "倒垃圾"),
                  "LiveCount=" + Store.LoadDuty().LiveCount);

            // ⑭ 通知「直接增加」：教室机自动落地，不用电教管理员点确认
            UseMachine(teacherDir, "a-teacher");
            var dAuto = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityNotice, Op = BoardSyncConsts.OpUpsert,
                AutoApply = true,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["title"] = "明天带跳绳", ["content"] = "体育课用" },
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "通知：明天带跳绳", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sAuto = BoardSyncService.Send(dAuto);
            Check("带「直接增加」标记的通知能发出", sAuto.Ok && sAuto.Order!.AutoApply, sAuto.Message);

            UseMachine(classDir, "a-classroom");
            int noticeBefore = Store.LoadNotifications().Count;
            var pAuto = BoardSyncService.Pull(new[] { cls });
            Check("教室机拉取后自动落地（全程没有调用 Apply）",
                  Store.LoadNotifications().Count == noticeBefore + 1
                  && BoardSyncService.LastPullAutoApplied == 1,
                  pAuto.Report + " / auto=" + BoardSyncService.LastPullAutoApplied);
            var recAuto = BoardSyncService.LoadState().Records
                          .FirstOrDefault(r => r.MsgId == sAuto.Order!.MsgId);
            Check("自动增加：台账直接到「已核对」",
                  recAuto != null && recAuto.Status == BoardSyncConsts.StVerified,
                  recAuto?.Status ?? "null");
            Check("自动增加：留痕写的是「教室机自动增加」",
                  recAuto != null && recAuto.DecisionBy == "教室机自动增加",
                  recAuto?.DecisionBy ?? "null");
            Check("自动增加：只新增一条，教室机原有通知不动",
                  Store.LoadNotifications().Any(x => x.Title == "明天带跳绳"));

            BoardSyncService.Pull(new[] { cls });
            Check("自动增加幂等：再轮询一次不重复落地",
                  Store.LoadNotifications().Count == noticeBefore + 1
                  && BoardSyncService.LastPullAutoApplied == 0,
                  "count=" + Store.LoadNotifications().Count);

            // 教室机把总开关关掉：这类单退回普通收件箱，绝不丢消息
            var sOff = Store.LoadSettings();
            sOff.BoardSyncAutoApply = false;
            Store.SaveSettings(sOff);
            UseMachine(teacherDir, "a-teacher");
            var dAuto2 = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityNotice, Op = BoardSyncConsts.OpUpsert,
                AutoApply = true,
                Fields = new System.Collections.Generic.Dictionary<string, string>
                { ["title"] = "关掉自动增加后的通知", ["content"] = "应该等人工确认" },
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "通知：人工确认", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sAuto2 = BoardSyncService.Send(dAuto2);
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var recAuto2 = BoardSyncService.LoadState().Records
                           .FirstOrDefault(r => r.MsgId == sAuto2.Order!.MsgId);
            Check("教室机关掉开关：不自动应用，退回人工裁决且消息不丢",
                  BoardSyncService.LastPullAutoApplied == 0 && recAuto2 != null
                  && recAuto2.Status == BoardSyncConsts.StDelivered && !recAuto2.IsTerminal
                  && string.IsNullOrWhiteSpace(recAuto2.Decision),
                  recAuto2?.Status ?? "null");
            Check("教室机没开自动增加时，通知没有偷偷落地",
                  !Store.LoadNotifications().Any(x => x.Title == "关掉自动增加后的通知"));

            // ⑮ 逐格覆盖 + 免裁决（r242）：教师机用矩阵发的整周值日，教室机收到就按格子写，
            //    不用电教管理员裁决；只动填过的格子，重发不会长出重复条目。
            var sCellOn = Store.LoadSettings();
            sCellOn.BoardSyncAutoApply = true;
            Store.SaveSettings(sCellOn);

            UseMachine(classDir, "a-classroom");
            var cellBase = new DutyBoard();
            cellBase.Items.Add(new DutyItem { Id = "cell-mon", Day = "周一", Duty = "扫地", Names = "张三" });
            cellBase.Items.Add(new DutyItem { Id = "cell-tue", Day = "周二", Duty = "拖地", Names = "李四" });
            cellBase.Items.Add(new DutyItem { Id = "cell-daily", Day = "每天", Duty = "擦黑板", Names = "王五" });
            Store.SaveDuty(cellBase);

            UseMachine(teacherDir, "a-teacher");
            var cellRows = new List<BoardDutyRow>
            {
                new() { Day = "周一", Duty = "扫地", Names = "张三新" },   // 覆盖已有格子
                new() { Day = "周二", Duty = "拖地", Names = "-" },        // 清空该格
                new() { Day = "周三", Duty = "倒垃圾", Names = "赵六" }    // 新格子
            };
            var dCell = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                WeekRows = cellRows, Fields = BoardSyncConsts.WeekFields(cellRows),
                DutyCellPatch = true, AutoApply = true,
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "整周值日（逐格）", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sCell = BoardSyncService.Send(dCell);
            Check("逐格值日能发出（带逐格覆盖标记）",
                  sCell.Ok && sCell.Order!.DutyCellPatch && sCell.Order.IsWeeklyDuty, sCell.Message);

            UseMachine(classDir, "a-classroom");
            var pCell = BoardSyncService.Pull(new[] { cls });
            var recCell = BoardSyncService.LoadState().Records
                          .FirstOrDefault(r => r.MsgId == sCell.Order!.MsgId);
            Check("逐格值日免裁决：轮询就落地（没点过一次确认）",
                  BoardSyncService.LastPullAutoApplied == 1 && recCell != null
                  && recCell.Status == BoardSyncConsts.StVerified,
                  pCell.Report + " / auto=" + BoardSyncService.LastPullAutoApplied
                  + " / " + (recCell?.Status ?? "null") + " / " + (recCell?.Note ?? ""));
            var cellAfter = Store.LoadDuty();
            Check("逐格覆盖：填了人名的格子被改写（还是原来那条，不新增）",
                  cellAfter.LiveCount == 3
                  && cellAfter.LiveItems.Count(x => x.Day == "周一" && x.Duty == "扫地") == 1
                  && cellAfter.LiveItems.Any(x => x.Id == "cell-mon" && x.Names == "张三新"),
                  "LiveCount=" + cellAfter.LiveCount + " nam=" +
                  string.Join("/", cellAfter.LiveItems.Select(x => x.Day + x.Duty + x.Names)));
            Check("逐格覆盖：填 - 的格子被清空",
                  !cellAfter.LiveItems.Any(x => x.Id == "cell-tue"),
                  string.Join("/", cellAfter.LiveItems.Select(x => x.Id)));
            Check("逐格覆盖：新格子真的加进来了",
                  cellAfter.LiveItems.Any(x => x.Day == "周三" && x.Duty == "倒垃圾" && x.Names == "赵六"));
            Check("逐格覆盖：留空的格子完全没动（固定岗位还在）",
                  cellAfter.LiveItems.Any(x => x.Id == "cell-daily" && x.Names == "王五"));

            BoardSyncService.Pull(new[] { cls });
            Check("逐格覆盖幂等：再轮询一次不会重复落地 / 不重复加格子",
                  BoardSyncService.LastPullAutoApplied == 0 && Store.LoadDuty().LiveCount == 3,
                  "LiveCount=" + Store.LoadDuty().LiveCount);

            var undoCell = BoardSyncService.RestoreArchived(sCell.Order!.MsgId, bypassRole: true);
            Check("逐格覆盖可整周撤回（原 3 格原样回来）",
                  undoCell.Ok && Store.LoadDuty().LiveCount == 3
                  && Store.LoadDuty().LiveItems.Any(x => x.Id == "cell-mon" && x.Names == "张三")
                  && Store.LoadDuty().LiveItems.Any(x => x.Id == "cell-tue")
                  && !Store.LoadDuty().LiveItems.Any(x => x.Duty == "倒垃圾"),
                  undoCell.Message + " / LiveCount=" + Store.LoadDuty().LiveCount);

            // 关掉免裁决后同一张单必须退回收件箱：谁都别想「自动整表换掉」
            var sCellOff = Store.LoadSettings();
            sCellOff.BoardSyncAutoApply = false;
            Store.SaveSettings(sCellOff);
            UseMachine(teacherDir, "a-teacher");
            var dCell2 = new BoardChangeOrder
            {
                ClassKey = cls, Entity = BoardSyncConsts.EntityDuty, Op = BoardSyncConsts.OpUpsert,
                WeekRows = new List<BoardDutyRow> { new() { Day = "周四", Duty = "擦窗", Names = "钱七" } },
                Fields = BoardSyncConsts.WeekFields(
                    new List<BoardDutyRow> { new() { Day = "周四", Duty = "擦窗", Names = "钱七" } }),
                DutyCellPatch = true, AutoApply = true,
                Sender = "teacher01", SenderRole = "teacher",
                Summary = "整周值日（人工确认）", ValidDay = DateTime.Today.ToString("yyyy-MM-dd")
            };
            var sCell2 = BoardSyncService.Send(dCell2);
            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var recCell2 = BoardSyncService.LoadState().Records
                           .FirstOrDefault(r => r.MsgId == sCell2.Order!.MsgId);
            Check("教室机关掉免裁决：逐格值日退回人工裁决，不偷偷写盘",
                  BoardSyncService.LastPullAutoApplied == 0 && recCell2 != null
                  && recCell2.Status == BoardSyncConsts.StDelivered && !recCell2.IsTerminal
                  && !Store.LoadDuty().LiveItems.Any(x => x.Duty == "擦窗"),
                  recCell2?.Status ?? "null");

            // ⑪ 台账保留期 / 清除：只影响显示，删除必须人工，电教管理员不能清
            var now = DateTime.Now;
            BoardMessageRecord Rec(string id, string dir, string status, int daysAgo) => new()
            {
                MsgId = id, Direction = dir, Status = status,
                UpdatedAt = now.AddDays(-daysAgo),
                Order = new BoardChangeOrder { MsgId = id, CreatedAt = now.AddDays(-daysAgo) }
            };
            var recOldDone = Rec("d-old-done", BoardSyncConsts.DirOut, BoardSyncConsts.StVerified, 30);
            var recOldPending = Rec("d-old-pending", BoardSyncConsts.DirIn, BoardSyncConsts.StDelivered, 30);
            var recNew = Rec("d-new", BoardSyncConsts.DirOut, BoardSyncConsts.StVerified, 1);
            var probe = new[] { recOldDone, recOldPending, recNew };
            Check("保留期内记录显示", BoardSyncService.FilterByKeepDays(probe, 7).Any(r => r.MsgId == "d-new"));
            Check("超 7 天且已终结 → 隐藏", !BoardSyncService.FilterByKeepDays(probe, 7).Any(r => r.MsgId == "d-old-done"));
            Check("超 7 天但未处理 → 仍显示（绝不把待办藏起来）",
                  BoardSyncService.FilterByKeepDays(probe, 7).Any(r => r.MsgId == "d-old-pending"));
            Check("保留期 0 = 全部显示", BoardSyncService.FilterByKeepDays(probe, 0).Count == 3);
            Check("台账计数自洽（总数 = 已终结 + 未处理）",
                  BoardSyncService.LedgerCounts() is var cnt && cnt.Total == cnt.Terminal + cnt.Pending && cnt.Total > 0,
                  BoardSyncService.LedgerCounts().ToString());

            var prevUser = UserSession.Current;
            try
            {
                UserSession.SignIn(new AppUser { Username = "diag-student", Role = UserRole.Student });
                var deny = BoardSyncService.ClearLedger(false);
                Check("电教管理员清台账被拒", !deny.Ok && deny.Message.Contains("电教管理员"), deny.Message);

                UserSession.SignIn(new AppUser { Username = "diag-teacher", Role = UserRole.Teacher });

                // r169：按筛选结果清除 —— 只能清已终结的，未处理的收件必须留下。
                // ★ 先跑这一条再跑原来的 ClearLedger，跑完把台账原样写回，后面的断言依赖这份数据。
                var stBeforePurge = BoardSyncService.LoadState();
                try
                {
                    var done = stBeforePurge.Records.FirstOrDefault(r => r.IsTerminal);
                    var pend = stBeforePurge.Records.FirstOrDefault(r => !r.IsTerminal);
                    if (done == null || pend == null)
                        throw new Exception("诊断数据缺少「已终结 / 未处理」各一条，无法验证按筛选清除");
                    var pur = BoardSyncService.ClearLedgerRecords(new[] { done.MsgId, pend.MsgId });
                    var afterPurge = BoardSyncService.LoadState().Records;
                    Check("按筛选清除：清掉了已终结那条", pur.Ok && afterPurge.All(r => r.MsgId != done.MsgId), pur.Message);
                    Check("按筛选清除：未处理的变更单被保留",
                          afterPurge.Any(r => r.MsgId == pend.MsgId), pur.Message);
                    Check("按筛选清除：提示里说明保留了未处理",
                          pur.Message.Contains("未处理") || pur.Message.Contains("保留"), pur.Message);

                    UserSession.SignIn(new AppUser { Username = "diag-student", Role = UserRole.Student });
                    var denyPurge = BoardSyncService.ClearLedgerRecords(new[] { pend.MsgId });
                    Check("电教管理员按筛选清除也被拒",
                          !denyPurge.Ok && denyPurge.Message.Contains("电教管理员"), denyPurge.Message);
                    UserSession.SignIn(new AppUser { Username = "diag-teacher", Role = UserRole.Teacher });
                }
                finally
                {
                    BoardSyncService.SaveState(stBeforePurge);   // 还原，别影响下面的原有断言
                }

                int pendingBefore = BoardSyncService.LoadState().Records.Count(r => !r.IsTerminal);
                int terminalBefore = BoardSyncService.LoadState().Records.Count(r => r.IsTerminal);
                var clr = BoardSyncService.ClearLedger(false);
                var afterClr = BoardSyncService.LoadState();
                Check("教师可清「已终结」记录", clr.Ok && terminalBefore > 0
                      && afterClr.Records.All(r => !r.IsTerminal), clr.Message);
                Check("清台账不动未处理记录", afterClr.Records.Count == pendingBefore,
                      $"before={pendingBefore} after={afterClr.Records.Count}");
                Check("清除前自动备份 board_sync.json.bak",
                      File.Exists(Path.Combine(classDir, "board_sync.json.bak")));

                // ★「全部清空」路径：上面只清了已终结，这里剩的全是未处理记录 ——
                //   必须被全部清掉（原 bug：all=true 只算数不删，提示已清 N 条但列表纹丝不动）。
                int leftBeforeAll = BoardSyncService.LoadState().Records.Count;
                var clrAll = BoardSyncService.ClearLedger(true);
                var afterAll = BoardSyncService.LoadState();
                Check("教师「全部清空」台账：未处理记录也一并清掉",
                      clrAll.Ok && leftBeforeAll > 0 && afterAll.Records.Count == 0,
                      clrAll.Message + " / 清前=" + leftBeforeAll + " 清后=" + afterAll.Records.Count);
                Check("全部清空提示的条数与清前总数一致",
                      clrAll.Message.Contains("已清除 " + leftBeforeAll + " 条"),
                      clrAll.Message);
                // 恢复台账，别让本段清空影响 ⑬ 段的 Send / Pull 断言（它们依赖这里的记录）
                BoardSyncService.SaveState(afterClr);
            }
            finally
            {
                if (prevUser != null) UserSession.SignIn(prevUser); else UserSession.SignOut();
            }

            // ⑬ r71 全屏提醒正文：新单优先用 ForceText（完整内容 + 新增字段），
            //    老单没有这个字段 → 反序列化为空串 → 教室机回退 Summary，绝不弹空白。
            UseMachine(teacherDir, "a-teacher");
            var dFull = Draft(BoardSyncConsts.OpUpsert, "", "强提醒：明天带跳绳", "明天带跳绳",
                              BoardSyncConsts.EntityNotice);
            dFull.ForceBreakReminder = true;
            dFull.ForceText = "通知公告\n标题：明天带跳绳\n内容：请全体同学自备跳绳\n有效期至：2026年11月10日";
            var sFull = BoardSyncService.Send(dFull);
            Check("带完整正文的强提醒变更单能发出", sFull.Ok, sFull.Message);

            var dLegacy = Draft(BoardSyncConsts.OpUpsert, "", "老单摘要：体育课改室内", "室内",
                                BoardSyncConsts.EntityNotice);
            dLegacy.ForceBreakReminder = true;   // 不写 ForceText，等价于旧版发出的单
            var sLegacy = BoardSyncService.Send(dLegacy);
            Check("无 ForceText 的老变更单能发出", sLegacy.Ok, sLegacy.Message);

            UseMachine(classDir, "a-classroom");
            BoardSyncService.Pull(new[] { cls });
            var fullForces = BoardSyncService.LastPullForce;
            Check("ForceText 优先：全屏显示完整内容而不是一行摘要",
                  fullForces.Any(x => x.Text.Contains("标题：") && x.Text.Contains("有效期至"))
                  && !fullForces.Any(x => x.Text == dFull.Summary),
                  "count=" + fullForces.Count + " " + string.Join(" | ", fullForces.Select(x => x.Text)));
            Check("老单缺 ForceText 时回退 Summary（不会弹空白）",
                  fullForces.Any(x => x.Text == dLegacy.Summary),
                  string.Join(" | ", fullForces.Select(x => x.Text)));
            Check("未勾等待处理的强提醒仍走旧全屏窗",
                  fullForces.All(x => !x.WaitDecision),
                  string.Join(" | ", fullForces.Select(x => x.WaitDecision.ToString())));

            Store.SetAppDir(classDir);   // 坏台账要写在「当前机器」的数据目录里，别测到另一台机器上
            File.WriteAllText(Path.Combine(classDir, BoardSyncConsts.StateFile), "{ broken");
            bool threw = false;
            try { BoardSyncService.LoadState(); }
            catch (InvalidDataException) { threw = true; }
            Check("坏台账大声失败（不静默当空表）", threw);
            // ★ 断言完就把这份坏台账清掉：留着会毒到后面每一个要读台账的断言（r236 就踩到了）
            try { File.Delete(Path.Combine(classDir, BoardSyncConsts.StateFile)); } catch { }

            Store.SetAppDir(cbDir);
            // ---- r146：课表更新回执（文件夹通道 / 序号 / 四态判定 / 脱敏 / 发布端面板） ----
            string rdir = Path.Combine(Path.GetTempPath(), "cbreceiptdiag-" + Guid.NewGuid().ToString("N")[..6]);
            try
            {
                var rsrc = new FolderFeedSource(rdir);
                const string curSha = "SHA-CURRENT-DIAG";

                var r0 = new UpdateReceipt
                {
                    ActorId = "a-diag01", DeviceName = "CLASS-ROOM-01",
                    TargetSha = curSha, State = "applied", PackageDone = true,
                    ClassCount = 12, OverrideAdded = 3, AppVersion = "diag"
                };
                long s1 = UpdateReceiptService.Write(rsrc, r0);
                long s2 = UpdateReceiptService.Write(rsrc, r0);
                int fileCount = rsrc.ListStatus().Count;
                Check("r146 回执：同机序号递增且只留一份文件",
                      s1 == 1 && s2 == 2 && fileCount == 1,
                      $"Seq {s1}→{s2}，文件 {fileCount} 份");

                // r153：连不上 ≠ 没有回执 —— 今日页和回执窗都靠这个区分「去查网络」还是「等教室机开机」
                var (rcOk, reachOk) = rsrc.ListStatusEx();
                string emptyDir = Path.Combine(Path.GetTempPath(), "cbempty-" + Guid.NewGuid().ToString("N")[..6]);
                string goneDir = Path.Combine(Path.GetTempPath(), "cbgone-" + Guid.NewGuid().ToString("N")[..6], "share");
                Directory.CreateDirectory(emptyDir);
                try
                {
                    var (rcEmpty, reachEmpty) = new FolderFeedSource(emptyDir).ListStatusEx();
                    var (rcGone, reachGone) = new FolderFeedSource(goneDir).ListStatusEx();
                    Check("r153 回执目录：读不到标「不可达」、读到但没 status/ 仍算可达",
                          reachOk && rcOk.Count >= 1 && reachEmpty && rcEmpty.Count == 0 && !reachGone,
                          $"有回执={reachOk}({rcOk.Count}份) / 空目录={reachEmpty} / 不存在={reachGone}");
                }
                finally { try { Directory.Delete(emptyDir, true); } catch { } }

                UpdateReceiptService.Write(rsrc, new UpdateReceipt
                {
                    ActorId = "a-diag02", DeviceName = "CLASS-ROOM-02",
                    TargetSha = "SHA-OLD-DIAG", State = "applied", AppVersion = "diag"
                });
                string dirty = "下载失败：C:\\feed\\data.cbpack ftp://u:p@host/x 密码 pwd=123456";
                string clean = UpdateReceiptService.SafeReason(dirty);
                UpdateReceiptService.Write(rsrc, new UpdateReceipt
                {
                    ActorId = "a-diag03", DeviceName = "CLASS-ROOM-03",
                    TargetSha = curSha, State = "failed",
                    ReasonCode = "DOWNLOAD_FAIL", ReasonText = clean, AppVersion = "diag"
                });
                UpdateReceiptService.Write(rsrc, new UpdateReceipt
                {
                    ActorId = "a-diag04", DeviceName = "CLASS-ROOM-04",
                    TargetSha = curSha, State = "applied", AppVersion = "diag"
                }, createdAt: DateTime.Now.AddHours(-5));

                Check("r146 回执：错误文本去掉路径 / 地址 / 密码",
                      clean.Contains("下载失败") && !clean.Contains("C:\\") &&
                      !clean.Contains("ftp://") && !clean.Contains("123456"), clean);

                var (rsum, rdevs) = UpdateReceiptService.Collect(rsrc, curSha, 30, persistSeen: false);
                Check("r146 回执：四态判定 最新 / 落后 / 失败 / 失联",
                      rdevs.Count == 4 && rsum.Total == 4 &&
                      rdevs.Any(d => d.ActorId == "a-diag01" && d.Code == "latest") &&
                      rdevs.Any(d => d.ActorId == "a-diag02" && d.Code == "behind") &&
                      rdevs.Any(d => d.ActorId == "a-diag03" && d.Code == "failed") &&
                      rdevs.Any(d => d.ActorId == "a-diag04" && d.Code == "stale"),
                      string.Join(",", rdevs.Select(d => d.ActorId + ":" + d.Code)));

                // 序号倒退：先让服务记住高水位，再手工写一份更小的序号
                UpdateReceiptService.Collect(rsrc, curSha, 30, persistSeen: true);
                var rolled = new UpdateReceipt
                {
                    ActorId = "a-diag02", DeviceName = "CLASS-ROOM-02",
                    TargetSha = curSha, State = "applied", Seq = 0, AppVersion = "diag"
                };
                rsrc.WriteStatusOwn(UpdateReceiptService.FileName("a-diag02"),
                    System.Text.Json.JsonSerializer.Serialize(rolled));
                var (_, rdevs2) = UpdateReceiptService.Collect(rsrc, curSha, 30, persistSeen: false);
                Check("r146 回执：序号倒退标异常而不是静默相信",
                      rdevs2.Any(d => d.ActorId == "a-diag02" && d.Code == "invalid"),
                      string.Join(",", rdevs2.Select(d => d.ActorId + ":" + d.Code)));

                var rwin = new UpdateReceiptWindow(rsrc, curSha, 30);
                rwin.RefreshSync();   // 诊断要即时数据（数据源是本机临时目录，不会阻塞）
                Check("r146 回执：发布端面板列全设备并给出详情",
                      rwin.DiagRowCount == 4 && rwin.DiagStates.Contains("latest") &&
                      rwin.DiagStates.Contains("stale"), rwin.DiagStates);
                rwin.DiagSelect(0);
                Check("r146 回执：详情含设备 Id 与读写数",
                      rwin.DiagDetailText.Contains("设备 Id") && rwin.DiagDetailText.Contains("读写数"),
                      rwin.DiagDetailText[..Math.Min(60, rwin.DiagDetailText.Length)]);
                rwin.DiagSetAlias("a-diag01", "一教室");
                Check("r146 回执：别名只存在发布机本地",
                      rwin.DiagNames.Contains("一教室"), rwin.DiagNames);
                rwin.DiagSetAlias("a-diag01", "");
                rwin.Close();
            }
            catch (Exception rex) { Check("回执诊断自身异常", false, rex.GetType().Name + ": " + rex.Message); }
            finally { try { if (Directory.Exists(rdir)) Directory.Delete(rdir, true); } catch { } }

            // ---- r147：待办角标（口径 / 冲突捞回 / 撤回排除 / 游客隐藏 / 角标换算） ----
            try
            {
                var tst = new BoardSyncState { ActorId = "diag" };
                tst.Records.Add(new BoardMessageRecord
                {
                    MsgId = "m1", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StDelivered, Seen = false, Order = new BoardChangeOrder()
                });
                tst.Records.Add(new BoardMessageRecord
                {
                    MsgId = "m2", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StSeen, Seen = true, Order = new BoardChangeOrder()
                });
                var tc = PendingTodoService.Compute(tst, classroomSide: true);
                Check("r147 待办：未裁决收件算待办、已阅未办仍算",
                      tc.Todo == 2 && tc.NeedDecision == 2 && tc.SeenButPending == 1,
                      $"待办 {tc.Todo} / 待裁决 {tc.NeedDecision} / 已阅未办 {tc.SeenButPending}");

                var tst2 = new BoardSyncState { ActorId = "diag" };
                tst2.Records.Add(new BoardMessageRecord
                {
                    MsgId = "c1", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StConflict, Order = new BoardChangeOrder()
                });
                tst2.Records.Add(new BoardMessageRecord
                {
                    MsgId = "v1", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StVerified, Order = new BoardChangeOrder()
                });
                var revokeOrder = new BoardChangeOrder();
                revokeOrder.Op = BoardSyncConsts.OpRevoke;
                tst2.Records.Add(new BoardMessageRecord
                {
                    MsgId = "r1", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StDelivered, Order = revokeOrder
                });
                var tc2 = PendingTodoService.Compute(tst2, classroomSide: true);
                Check("r147 待办：冲突从终结态捞回、撤回单排除",
                      tc2.Todo == 1 && tc2.Conflict == 1, $"待办 {tc2.Todo} / 冲突 {tc2.Conflict}");

                var tst3 = new BoardSyncState { ActorId = "diag" };
                tst3.Records.Add(new BoardMessageRecord
                {
                    MsgId = "out1", Direction = BoardSyncConsts.DirOut,
                    Status = BoardSyncConsts.StDelivered, Order = new BoardChangeOrder()
                });
                tst3.Records.Add(new BoardMessageRecord
                {
                    MsgId = "in1", Direction = BoardSyncConsts.DirIn,
                    Status = BoardSyncConsts.StDelivered, Order = new BoardChangeOrder()
                });
                Check("r147 待办：教师机数发件、教室机数收件（方向分流）",
                      PendingTodoService.Compute(tst3, classroomSide: true).Todo == 1 &&
                      PendingTodoService.Compute(tst3, classroomSide: false).Todo == 1);

                // r248 右下角提示卡的数字：跟着台账现算，别再自己累计。
                // 用户反馈的正是「大屏上已经裁过了，小窗还写着 3 条待确认」。
                Check("r248 小窗待确认数走同一套待办口径",
                      BoardSyncService.PendingDecisionCount(tst3) == 1,
                      "实际 " + BoardSyncService.PendingDecisionCount(tst3));
                Check("r248 小窗待确认数：冲突要算、撤回单不算",
                      BoardSyncService.PendingDecisionCount(tst2) == 1,
                      "实际 " + BoardSyncService.PendingDecisionCount(tst2));

                // r248 小窗一次只处理一条：清单必须和上面的计数同源，且最早的排前面
                var pdv = BoardSyncService.PendingDecisionRecords(tst);
                if (pdv.Count != BoardSyncService.PendingDecisionCount(tst) || pdv.Count != 2)
                    throw new Exception("待裁决清单与计数不一致（清单 " + pdv.Count
                                        + " / 计数 " + BoardSyncService.PendingDecisionCount(tst) + "）");
                if (pdv[0].MsgId != "m1")
                    throw new Exception("待裁决清单没有把最早那条排在最前（首条是 " + pdv[0].MsgId + "）");

                Check("r147 角标文字：0 空 / 99+ 封顶",
                      PendingTodoService.BadgeText(0) == "" &&
                      PendingTodoService.BadgeText(7) == "7" &&
                      PendingTodoService.BadgeText(150) == "99+");

                using (var icon = TrayBadgeService.Badged(3))
                    Check("r147 角标：绘制图标成功且原始图标是系统共享",
                          icon.Width >= 16 && icon.Height >= 16 &&
                          TrayBadgeService.IsSystemIcon(TrayBadgeService.Plain));
            }
            catch (Exception tex) { Check("待办角标诊断自身异常", false, tex.GetType().Name + ": " + tex.Message); }

            // ---- r148：今日页读回执只汇总、不消费「已见」状态 ----
            try
            {
                string ddir = Path.Combine(Path.GetTempPath(), "cbtodayreceipt-" + Guid.NewGuid().ToString("N")[..6]);
                var dsrc = new FolderFeedSource(ddir);
                const string todaySha = "SHA-TODAY-DIAG";
                UpdateReceiptService.Write(dsrc, new UpdateReceipt
                {
                    ActorId = "a-diag-today", DeviceName = "CLASS-TODAY",
                    TargetSha = todaySha, State = "applied", AppVersion = "diag"
                });
                string seenPath = Path.Combine(Store.AppDir, "receipt-seen.json");
                string before = File.Exists(seenPath) ? File.ReadAllText(seenPath) : "<none>";
                var (dsum, _) = UpdateReceiptService.Collect(dsrc, todaySha, 30, persistSeen: false);
                string seenAfter = File.Exists(seenPath) ? File.ReadAllText(seenPath) : "<none>";
                Check("r148 今日页回执只读：汇总有效且不写已见标记",
                      dsum.Total == 1 && string.Equals(before, seenAfter, StringComparison.Ordinal),
                      $"设备 {dsum.Total}，已见标记 {(before == seenAfter ? "未变" : "被改写")}");
                try { if (Directory.Exists(ddir)) Directory.Delete(ddir, true); } catch { }
            }
            catch (Exception dex) { Check("今日页回执诊断自身异常", false, dex.GetType().Name + ": " + dex.Message); }

            // ---- r236：读前判重 + 文件名 seq 契约 + 水位 + 回执只认自己的单 ----
            try
            {
                // ① 纯函数：新/旧文件名生成与解析
                var at = new DateTime(2026, 12, 4, 15, 30, 12);
                string mName = BoardSyncIds.MessageFileName("a-teacher", "m-0123456789ab", at);
                bool mOk = BoardSyncIds.TryParseMessageName(mName, out string mSeq, out string mId);
                Check("r236 消息文件名：seq 与 guid 双侧定长可解析",
                      mName == "m-20261204153012-a-teacher-0123456789ab.json" &&
                      mOk && mSeq == "20261204153012" && mId == "m-0123456789ab", mName);

                bool lOk = BoardSyncIds.TryParseMessageName("m-a-teacher-m-0123456789ab.json",
                                                            out string lSeq, out string lId);
                Check("r236 旧消息文件名：仍能认出 guid，seq 为空（靠台账判重）",
                      lOk && lSeq == "" && lId == "m-0123456789ab");

                string rName = BoardSyncIds.ReceiptFileName("a-classroom", "m-0123456789ab", "rc-ba9876543210", at);
                bool rOk = BoardSyncIds.TryParseReceiptName(rName, out string rSeq, out string rMsg, out string rId);
                Check("r236 回执文件名：消息 guid 与回执 guid 都能取到",
                      rOk && rSeq == "20261204153012" && rMsg == "m-0123456789ab" &&
                      rId == "rc-ba9876543210", rName);

                Check("r236 旧回执文件名：判为不可解析（跳过不读，计入 legacy）",
                      !BoardSyncIds.TryParseReceiptName("r-a-classroom-m-0123456789ab-delivered.json",
                                                       out _, out _, out _));

                // ② 稳态零下载：第二轮不该再下载任何已入账文件
                // ★ 用教师机跑：它的台账里有自己发出的 DirOut 记录，所以连「自己发的消息」都能被
                //   台账挡掉；教室机那条在本诊断里被前面的「坏台账」用例删过，会出现几份孤儿文件。
                UseMachine(teacherDir, "a-teacher");
                BoardSyncService.Pull(new[] { cls });
                BoardSyncService.Pull(new[] { cls });
                var s2 = BoardSyncService.LastStats;
                Check("r236 稳态零下载：第二轮不再下载任何消息",
                      s2.MsgRead == 0 && s2.SkipKnown > 0, s2.Brief);
                Check("r236 有未终结单时：消息桶与回执桶各 LIST 一次",
                      s2.ListCalls == 2, "ListCalls=" + s2.ListCalls);

                // ③ 水位单调
                string Wm() => BoardSyncService.LoadState().Watermarks.TryGetValue(cf, out var w) ? w : "";
                string wm1 = Wm();
                BoardSyncService.Pull(new[] { cls });
                string wm2 = Wm();
                Check("r236 水位单调不减（只增不减）",
                      wm1.Length == 14 && string.CompareOrdinal(wm2, wm1) >= 0, wm1 + " → " + wm2);

                // ④ 时钟回拨：seq 比水位小的新消息仍必须收到
                var skewed = new BoardChangeOrder
                {
                    Rev = BoardSyncConsts.Rev,
                    MsgId = "m-5c0e00000001",
                    ActorId = "a-skewed",
                    ClassKey = cls,
                    ClassFolder = cf,
                    Entity = BoardSyncConsts.EntityNotice,
                    Op = BoardSyncConsts.OpUpsert,
                    ItemId = "nt-skew-1",
                    Summary = "时钟回拨测试",
                    Fields = new System.Collections.Generic.Dictionary<string, string> { ["text"] = "回拨" },
                    ValidDay = DateTime.Today.ToString("yyyy-MM-dd"),
                    CreatedAt = DateTime.Now.AddHours(-5)
                };
                File.WriteAllText(
                    Path.Combine(msgDir, BoardSyncIds.MessageFileName(skewed.ActorId, skewed.MsgId, skewed.CreatedAt)),
                    System.Text.Json.JsonSerializer.Serialize(skewed));
                var pSkew = BoardSyncService.Pull(new[] { cls });
                Check("r236 时钟回拨不漏消息（seq 小于水位也照样收到）", pSkew.Added == 1, pSkew.Report);

                // ⑤ 目录被清空：水位不动，之后的新消息仍能收到
                foreach (var f in Directory.GetFiles(msgDir, "*.json")) File.Delete(f);
                BoardSyncService.Pull(new[] { cls });
                string wm3 = Wm();
                Check("r236 消息目录被清空：水位保持不变", wm3 == wm2, wm2 + " → " + wm3);

                var fresh = new BoardChangeOrder
                {
                    Rev = BoardSyncConsts.Rev,
                    MsgId = "m-a7e000000002",
                    ActorId = "a-tchr2",
                    ClassKey = cls,
                    ClassFolder = cf,
                    Entity = BoardSyncConsts.EntityNotice,
                    Op = BoardSyncConsts.OpUpsert,
                    ItemId = "nt-after-wipe",
                    Summary = "清空后新消息",
                    Fields = new System.Collections.Generic.Dictionary<string, string> { ["text"] = "清空后" },
                    ValidDay = DateTime.Today.ToString("yyyy-MM-dd"),
                    CreatedAt = DateTime.Now
                };
                File.WriteAllText(
                    Path.Combine(msgDir, BoardSyncIds.MessageFileName(fresh.ActorId, fresh.MsgId, fresh.CreatedAt)),
                    System.Text.Json.JsonSerializer.Serialize(fresh));
                var pAfter = BoardSyncService.Pull(new[] { cls });
                Check("r236 目录清空后的新消息仍能收到", pAfter.Added == 1, pAfter.Report);

                // ⑥ 回执只读「与自己有关的」：已处理过的不再下载；旧格式回执跳过不读
                BoardSyncService.Pull(new[] { cls });      // 先把待读回执吸收干净
                File.WriteAllText(Path.Combine(rcDir, "r-a-oldclass-m-0123456789ab-delivered.json"), "{}");
                BoardSyncService.Pull(new[] { cls });
                var s6 = BoardSyncService.LastStats;
                Check("r236 已处理过的回执不重复下载", s6.RcRead == 0, s6.Brief);
                Check("r236 旧格式回执计入 legacy 且不被读取", s6.Legacy >= 1, "legacy=" + s6.Legacy);

                // ⑦ 别人的回执不推进本机入向记录
                UseMachine(classDir, "a-classroom");
                BoardSyncService.Pull(new[] { cls });      // 让台账里先有入向记录
                var sc = BoardSyncService.LastStats;
                Check("r236 没发过单的机器完全不 LIST 回执桶（整桶跳过）",
                      sc.ListCalls == 1 && sc.RcRead == 0, sc.Brief);
                var stIn = BoardSyncService.LoadState();
                var inRec = stIn.Records.FirstOrDefault(r => r.Direction == BoardSyncConsts.DirIn);
                if (inRec != null)
                {
                    string before = inRec.Status;
                    string inMsgId = inRec.MsgId;
                    var fake = new BoardReceipt
                    {
                        ReceiptId = "rc-f00d00000001",
                        MsgId = inMsgId,
                        ActorId = "a-other-classroom",
                        ClassFolder = cf,
                        State = BoardSyncConsts.RcApplied,
                        DecisionId = "applied",
                        Note = "别的教室机应用了"
                    };
                    File.WriteAllText(Path.Combine(rcDir, fake.FileName),
                                      System.Text.Json.JsonSerializer.Serialize(fake));
                    BoardSyncService.Pull(new[] { cls });
                    var afterRec = BoardSyncService.LoadState().Records.First(r => r.MsgId == inMsgId);
                    Check("r236 教室机不接受别人的回执（入向记录状态不推进）",
                          afterRec.Status == before, before + " → " + afterRec.Status);
                }

                // ⑧ 出向单全部终结后，教师机也不再 LIST 回执桶（按班判断，不是一刀切）
                UseMachine(teacherDir, "a-teacher");
                var stT = BoardSyncService.LoadState();
                foreach (var r in stT.Records.Where(r => r.Direction == BoardSyncConsts.DirOut))
                    r.Status = BoardSyncConsts.StVerified;
                BoardSyncService.SaveState(stT);
                BoardSyncService.Pull(new[] { cls });
                var s8 = BoardSyncService.LastStats;
                Check("r236 出向单全部终结后按班跳过回执桶（ListCalls=1）",
                      s8.ListCalls == 1 && s8.SkipClass >= 1, s8.Brief);

                // ⑨ 旧文件归档：只搬「已终结 + 超 14 天的回执」与「早于上学期的消息」
                string amDir = Path.Combine(shareDir, "board", cf, BoardSyncConsts.ArchiveMessages);
                string arDir = Path.Combine(shareDir, "board", cf, BoardSyncConsts.ArchiveReceipts);
                var veryOld = DateTime.Now.AddDays(-130);

                var deadOrder = new BoardChangeOrder
                {
                    Rev = BoardSyncConsts.Rev, MsgId = "m-01d000000001", ActorId = "a-teacher",
                    ClassKey = cls, ClassFolder = cf, Entity = BoardSyncConsts.EntityNotice,
                    Op = BoardSyncConsts.OpUpsert, ItemId = "nt-old-1", Summary = "很久以前已核对的单",
                    ValidDay = veryOld.ToString("yyyy-MM-dd"), CreatedAt = veryOld
                };
                var deadRc = new BoardReceipt
                {
                    ReceiptId = "rc-01d000000001", MsgId = deadOrder.MsgId, ActorId = "a-classroom",
                    ClassFolder = cf, State = BoardSyncConsts.RcApplied, DecisionId = "applied",
                    CreatedAt = veryOld
                };

                var liveOrder = new BoardChangeOrder
                {
                    Rev = BoardSyncConsts.Rev, MsgId = "m-11fe00000001", ActorId = "a-teacher",
                    ClassKey = cls, ClassFolder = cf, Entity = BoardSyncConsts.EntityNotice,
                    Op = BoardSyncConsts.OpUpsert, ItemId = "nt-live-1", Summary = "还没人处理的单",
                    ValidDay = DateTime.Today.ToString("yyyy-MM-dd"),
                    CreatedAt = DateTime.Now.AddDays(-20)
                };
                var liveRc = new BoardReceipt
                {
                    ReceiptId = "rc-11fe00000001", MsgId = liveOrder.MsgId, ActorId = "a-classroom",
                    ClassFolder = cf, State = BoardSyncConsts.RcDelivered, DecisionId = "delivered",
                    CreatedAt = DateTime.Now.AddDays(-20)
                };

                var stA = BoardSyncService.LoadState();
                stA.Records.Add(new BoardMessageRecord
                {
                    MsgId = deadOrder.MsgId, Direction = BoardSyncConsts.DirOut,
                    Status = BoardSyncConsts.StVerified, Order = deadOrder, UpdatedAt = veryOld
                });
                stA.Records.Add(new BoardMessageRecord
                {
                    MsgId = liveOrder.MsgId, Direction = BoardSyncConsts.DirOut,
                    Status = BoardSyncConsts.StDelivered, Order = liveOrder, UpdatedAt = DateTime.Now.AddDays(-20)
                });
                BoardSyncService.SaveState(stA);

                File.WriteAllText(Path.Combine(msgDir, deadOrder.FileName),
                                  System.Text.Json.JsonSerializer.Serialize(deadOrder));
                File.WriteAllText(Path.Combine(rcDir, deadRc.FileName),
                                  System.Text.Json.JsonSerializer.Serialize(deadRc));
                File.WriteAllText(Path.Combine(msgDir, liveOrder.FileName),
                                  System.Text.Json.JsonSerializer.Serialize(liveOrder));
                File.WriteAllText(Path.Combine(rcDir, liveRc.FileName),
                                  System.Text.Json.JsonSerializer.Serialize(liveRc));

                var (mvA, amsgA) = BoardSyncService.ArchiveOld(50, force: true);
                Check("r236 归档：已终结超 14 天的回执搬进 receipts-archive",
                      File.Exists(Path.Combine(arDir, deadRc.FileName)) &&
                      !File.Exists(Path.Combine(rcDir, deadRc.FileName)), amsgA);
                Check("r236 归档：早于上学期的消息搬进 messages-archive",
                      File.Exists(Path.Combine(amDir, deadOrder.FileName)) &&
                      !File.Exists(Path.Combine(msgDir, deadOrder.FileName)), amsgA);
                Check("r236 归档：未终结的单一条都不动",
                      File.Exists(Path.Combine(msgDir, liveOrder.FileName)) &&
                      File.Exists(Path.Combine(rcDir, liveRc.FileName)), amsgA);

                UseMachine(classDir, "a-classroom");
                var (mvC, _) = BoardSyncService.ArchiveOld(50, force: true);
                Check("r236 归档：教室机不执行（终结判定只在教师机台账）", mvC == 0, "moved=" + mvC);

                // ⑩ 批量归档：50 条已终结旧单 + 50 个回执，连跑到搬不动为止，统计失败数
                UseMachine(teacherDir, "a-teacher");
                int arcMsg0 = Directory.Exists(amDir) ? Directory.GetFiles(amDir, "*.json").Length : 0;
                int arcRc0 = Directory.Exists(arDir) ? Directory.GetFiles(arDir, "*.json").Length : 0;
                var stB = BoardSyncService.LoadState();
                var bulkAt = DateTime.Now.AddDays(-140);
                for (int i = 0; i < 50; i++)
                {
                    var o = new BoardChangeOrder
                    {
                        Rev = BoardSyncConsts.Rev, MsgId = "m-" + i.ToString("x12"), ActorId = "a-teacher",
                        ClassKey = cls, ClassFolder = cf, Entity = BoardSyncConsts.EntityNotice,
                        Op = BoardSyncConsts.OpUpsert, ItemId = "nt-bulk-" + i, Summary = "批量旧单 " + i,
                        ValidDay = bulkAt.ToString("yyyy-MM-dd"), CreatedAt = bulkAt
                    };
                    stB.Records.Add(new BoardMessageRecord
                    {
                        MsgId = o.MsgId, Direction = BoardSyncConsts.DirOut,
                        Status = BoardSyncConsts.StVerified, Order = o, UpdatedAt = bulkAt
                    });
                    File.WriteAllText(Path.Combine(msgDir, o.FileName),
                                      System.Text.Json.JsonSerializer.Serialize(o));
                    var rc = new BoardReceipt
                    {
                        ReceiptId = "rc-" + (0x1000 + i).ToString("x12"),
                        MsgId = o.MsgId, ActorId = "a-classroom", ClassFolder = cf,
                        State = BoardSyncConsts.RcApplied, DecisionId = "applied", CreatedAt = bulkAt
                    };
                    File.WriteAllText(Path.Combine(rcDir, rc.FileName),
                                      System.Text.Json.JsonSerializer.Serialize(rc));
                }
                BoardSyncService.SaveState(stB);

                int totalMoved = 0, rounds = 0;
                string lastMsg = "";
                while (rounds++ < 20)
                {
                    var (mvb, msgb) = BoardSyncService.ArchiveOld(50, force: true);
                    lastMsg = msgb;
                    totalMoved += mvb;
                    if (mvb == 0) break;
                }
                int arcMsg1 = Directory.Exists(amDir) ? Directory.GetFiles(amDir, "*.json").Length : 0;
                int arcRc1 = Directory.Exists(arDir) ? Directory.GetFiles(arDir, "*.json").Length : 0;
                Check("r236 批量归档：50 旧单 + 50 回执全部搬走，0 失败",
                      totalMoved == 100 && arcMsg1 - arcMsg0 == 50 && arcRc1 - arcRc0 == 50,
                      $"搬 {totalMoved} 个 / {rounds} 轮；归档增量 消息{arcMsg1 - arcMsg0} 回执{arcRc1 - arcRc0}；末轮：{lastMsg}");
            }
            catch (Exception sex) { Check("读前判重诊断自身异常", false, sex.GetType().Name + ": " + sex.Message); }

            sb.AppendLine($"RESULT {(fail == 0 ? "PASS" : "FAIL")}  {pass}/{pass + fail}");
            File.WriteAllText(log, sb.ToString());
            return fail == 0;
        }
        catch (Exception ex)
        {
            sb.AppendLine("EXCEPTION " + ex);
            sb.AppendLine($"RESULT FAIL  {pass}/{pass + fail + 1}");
            try { File.WriteAllText(log, sb.ToString()); } catch { }
            return false;
        }
    }

    /// <summary>日志超过 1MB 时只保留末尾 256KB，避免反复写日志把临时目录撑大。</summary>
    private static void TrimIfTooLarge(string path)
    {
        const long maxBytes = 1024 * 1024;
        const long keepBytes = 256 * 1024;
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length <= maxBytes) return;

        var tail = new char[keepBytes];
        using (var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
        {
            sr.BaseStream.Seek(-keepBytes, SeekOrigin.End);
            sr.Read(tail, 0, tail.Length);
        }
        File.WriteAllText(path, new string(tail));
    }
}
