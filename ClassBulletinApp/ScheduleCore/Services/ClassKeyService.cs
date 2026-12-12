using System;
using System.Collections.Generic;
using System.Linq;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 本机认班（订阅班级）的权限判定与执行（r263）。
///
/// <para><b>为什么单独一个服务：</b>「改本机属于哪个班」不是改一条设置那么简单 ——
/// <c>BoardSyncClassKey</c> 同时是订阅目录、快照发布归属、变更单校验键、回执归属和墓碑过滤键。
/// 改完必须连带「清本机旧班板报 + 立刻拉新班快照」，否则屏幕会显示"认了新班、内容还是旧班的"。
/// 这几步必须一起成功或一起失败，散在界面事件里迟早漏。</para>
///
/// <para><b>两道闸门：</b></para>
/// <list type="number">
/// <item><b>角色能力</b>（<see cref="RolePolicy.ChangeClassKey"/>，随 users.json 下发）：
/// 管理员恒开、班主任默认开、科任 / 电教默认关。回答"这个身份有没有资格"。</item>
/// <item><b>本机授权</b>（<see cref="AppSettings.ClassKeyAuthMode"/>，随「下发设置」下发）：
/// 限时窗口 / 一次性 / 长期有效，回答"这台机器现在准不准"。</item>
/// </list>
/// <para>★ 两道闸是<b>或</b>的关系，不是与：班主任不需要授权窗口也能改自己当班主任的班；
/// 电教管理员没有角色能力，只能靠授权窗口改。管理员两条都通。</para>
/// </summary>
public static class ClassKeyService
{
    public const string ModeOff = "off";
    public const string ModeTimed = "timed";
    public const string ModeOnce = "once";
    public const string ModeOpen = "open";

    /// <summary>授权形态的中文名（界面 / 日志共用）。</summary>
    public static string ModeDisplay(string? mode) => NormalizeMode(mode) switch
    {
        ModeTimed => "限时窗口",
        ModeOnce => "一次性",
        ModeOpen => "长期有效",
        _ => "关闭"
    };

    /// <summary>把界面 / 配置文件里的各种写法归一成四个合法值（写错一律当关闭，安全优先）。</summary>
    public static string NormalizeMode(string? mode)
    {
        string v = (mode ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "timed" or "time" or "限时" => ModeTimed,
            "once" or "one" or "一次性" => ModeOnce,
            "open" or "always" or "长期" => ModeOpen,
            _ => ModeOff
        };
    }

    /// <summary>解析逗号 / 顿号 / 分号分隔的清单（去空、去重、保序）。</summary>
    static List<string> SplitList(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        foreach (var p in raw.Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string v = (p ?? "").Trim();
            if (v.Length > 0 && !list.Contains(v, StringComparer.Ordinal)) list.Add(v);
        }
        return list;
    }

    /// <summary>授权允许的角色清单（admin / teacher / student）。空 = 一个都不放。</summary>
    public static List<string> AuthRoles(AppSettings? s = null)
        => SplitList((s ?? Store.LoadSettings()).ClassKeyAuthRoles)
           .Select(x => x.ToLowerInvariant()).ToList();

    /// <summary>授权允许改成的班级清单。空 = 不限（仍受「课表里真实存在的班」约束）。</summary>
    public static List<string> AuthClasses(AppSettings? s = null)
        => SplitList((s ?? Store.LoadSettings()).ClassKeyAuthClasses);

    /// <summary>限时窗口的截止时刻；空或格式不对都返回 null（= 没设期限）。</summary>
    public static DateTime? AuthUntil(AppSettings? s = null)
    {
        string raw = ((s ?? Store.LoadSettings()).ClassKeyAuthUntil ?? "").Trim();
        if (raw.Length == 0) return null;
        if (DateTime.TryParse(raw, out var dt)) return dt;
        return null;
    }

    /// <summary>
    /// 本机授权当前是否有效，以及为什么无效（界面直接显示这句）。
    /// <para>★ <c>timed</c> 没设截止时间一律当无效：宁可让人再发一次授权，
    /// 也不能出现"下发了限时授权、却永远不过期"这种查不出来的漏洞。</para>
    /// </summary>
    public static (bool Active, string Why) AuthState(AppSettings? s = null)
    {
        var st = s ?? Store.LoadSettings();
        string mode = NormalizeMode(st.ClassKeyAuthMode);
        if (mode == ModeOff) return (false, "本机没有开改班授权");

        if (mode == ModeOnce)
        {
            string used = (st.ClassKeyAuthUsedAt ?? "").Trim();
            return used.Length == 0
                ? (true, "")
                : (false, "一次性授权已在 " + used + " 用掉，需要管理员重新下发");
        }

        if (mode == ModeTimed)
        {
            var until = AuthUntil(st);
            if (until == null) return (false, "限时授权没有写截止时间，按未授权处理");
            if (DateTime.Now > until.Value)
                return (false, $"授权已于 {until.Value:MM-dd HH:mm} 到期");
            return (true, "");
        }

        return (true, "");   // open：长期有效，直到管理员再下发收回
    }

    /// <summary>课表里真实存在的班级名（用于下拉与目标校验）。课表没下发时返回空表。</summary>
    public static List<string> ScheduleClasses()
    {
        try
        {
            var sf = Store.LoadSchedule();
            if (sf?.Classes == null) return new List<string>();
            var list = new List<string>();
            foreach (var c in sf.Classes)
            {
                string v = (c?.ClassName ?? "").Trim();
                if (v.Length > 0 && !list.Contains(v, StringComparer.Ordinal)) list.Add(v);
            }
            list.Sort(StringComparer.CurrentCulture);
            return list;
        }
        catch { return new List<string>(); }
    }

    /// <summary>判定结果：能不能改、走的是哪条路径、不能改的原因。</summary>
    public sealed class Decision
    {
        /// <summary>是否允许改。</summary>
        public bool Allowed;

        /// <summary>走通的路径：<c>ability</c> / <c>timed</c> / <c>once</c> / <c>open</c>；空 = 没通过。</summary>
        public string Source = "";

        /// <summary>不能改时给用户看的一句话。</summary>
        public string Deny = "";

        /// <summary>本机授权窗口当前是否有效。</summary>
        public bool AuthActive;

        /// <summary>限时授权的截止时刻（没有则为 null）。</summary>
        public DateTime? Until;

        /// <summary>本机授权允许的角色（空 = 不放任何人）。</summary>
        public List<string> Roles = new();

        /// <summary>本机授权限定的班级（空 = 不限）。</summary>
        public List<string> Classes = new();

        /// <summary>界面上"当前状态"那行字的来源说明。</summary>
        public string Describe()
        {
            if (!AuthActive) return "由管理员在「下发设置」里开或关";
            string tail = Until.HasValue ? $"，{Until.Value:MM-dd HH:mm} 到期" : "";
            return $"{ModeDisplay(Source)}{tail}";
        }
    }

    /// <summary>
    /// 判定当前身份在这台机器上能不能改本机所属班级。
    /// </summary>
    /// <param name="target">目标班级；给了就顺便校验范围与班名是否真实存在。</param>
    public static Decision Evaluate(string? target = null, AppSettings? s = null)
    {
        var st = s ?? Store.LoadSettings();
        var d = new Decision();

        if (!BoardSyncService.IsClassroomMachine)
        {
            d.Deny = "这台机器是教师机（按任教班订阅多个班），没有「本机所属班级」这一项。";
            return d;
        }
        if (!UserSession.IsLoggedIn)
        {
            d.Deny = "游客模式下不能修改本机所属班级，请先用账号登录。";
            return d;
        }

        var (active, why) = AuthState(st);
        d.AuthActive = active;
        d.Until = AuthUntil(st);
        d.Roles = AuthRoles(st);
        d.Classes = AuthClasses(st);

        string role = (UserSession.Role ?? "").Trim().ToLowerInvariant();
        bool authRoleOk = active && d.Roles.Contains(role, StringComparer.OrdinalIgnoreCase);

        if (authRoleOk)
        {
            d.Allowed = true;
            d.Source = NormalizeMode(st.ClassKeyAuthMode);
        }
        else if (UserSession.CanChangeClassKey)
        {
            d.Allowed = true;
            d.Source = "ability";
        }
        else
        {
            // 授权窗口开着、但这个身份不在名单里 —— 说清楚，别让人以为是"功能没做"
            if (active)
                d.Deny = $"本机现在有改班授权，但只对「{string.Join("、", d.Roles.Select(UserRole.Display))}」开放；"
                       + $"当前身份是{RoleDisplaySafe(role)}。"
                       + "如需修改，请让管理员在授权名单里加上这个角色，或直接换成管理员账号。";
            else
                d.Deny = UserSession.DenyChangeClassKey + (why.Length > 0 ? " 原因：" + why + "。" : "");
            return d;
        }

        if (string.IsNullOrWhiteSpace(target)) return d;   // 只问"能不能"，不校验具体班

        string t = target!.Trim();
        if (t.Length == 0) { d.Allowed = false; d.Deny = "请选择或填写要改成哪个班。"; return d; }
        if (t.Length > 24) { d.Allowed = false; d.Deny = "班级名太长（超过 24 字），课表里不会有这种班名。"; return d; }

        // 走授权路径的人受「允许改成哪些班」限制；走角色能力的人不受（班主任另有 HeadClassNames 约束）
        bool viaAuth = !string.Equals(d.Source, "ability", StringComparison.Ordinal);
        if (viaAuth && d.Classes.Count > 0 && !d.Classes.Contains(t, StringComparer.Ordinal))
        {
            d.Allowed = false;
            d.Deny = $"这次授权只允许改成：{string.Join("、", d.Classes)}。";
            return d;
        }

        // 班主任：只能改成自己当班主任的班（任教班不算，和改课表的口径一致）
        if (string.Equals(role, UserRole.Teacher, StringComparison.Ordinal) && !UserSession.IsAdmin)
        {
            var head = UserSession.Current?.HeadClassNames ?? new List<string>();
            if (head.Count == 0)
            {
                d.Allowed = false;
                d.Deny = "你登录的班主任账号还没有指定班级，所以改不了。请让管理员在「用户管理」里给这个账号填上班主任班级。";
                return d;
            }
            if (!head.Contains(t, StringComparer.Ordinal))
            {
                d.Allowed = false;
                d.Deny = $"你当班主任的是「{string.Join("、", head)}」，不能把这台机器改成「{t}」。"
                       + "要换到别的班，请让管理员改，或由管理员下发一次授权。";
                return d;
            }
        }

        // 班名必须是课表里真实存在的班：手滑写错一个字，换来的是整屏空白课表
        var classes = ScheduleClasses();
        if (classes.Count > 0 && !classes.Contains(t, StringComparer.Ordinal))
        {
            d.Allowed = false;
            d.Deny = $"课表里没有「{t}」这个班，写进去会显示空白。现有班名：" + string.Join("、", classes.Take(8))
                   + (classes.Count > 8 ? " 等" : "");
            return d;
        }

        return d;
    }

    static string RoleDisplaySafe(string role)
        => UserRole.IsValid(role) ? UserRole.Display(role) : "未知角色";

    /// <summary>改班结果。</summary>
    public sealed class ChangeResult
    {
        public bool Ok;
        public string Message = "";
        public string BackupDir = "";
        public int Pulled;

        /// <summary>
        /// 认班回执的去向（r263）：已上报 / 本机没配更新源 / 上报失败。
        /// <para>只用于提示 —— 回执发不出去不影响本次改班，所以单独一个字段，不混进 <see cref="Message"/>。</para>
        /// </summary>
        public string ReceiptNote = "";
    }

    /// <summary>
    /// 执行改班：写两个字段 →（可选）清空本机旧班板报 → 记审计 → 立刻拉一次新班内容 → 上报回执。
    /// <para>★ <b>必须放在后台线程调用</b>：最后那步拉取会走 FTP / 共享盘，可能几秒到几十秒。</para>
    /// </summary>
    /// <param name="clearBoard">
    /// true = 清空本机作业 / 缺交 / 本班通知（<b>先自动备份</b>）；false = 只换订阅，旧班内容留在本机。
    /// 后者会"串台"（认了新班还在显示旧班作业），只用于"临时借一台机器看别班"的场合。
    /// </param>
    /// <param name="appVersion">上报进回执的程序版本（界面传 <c>AppInfo.VersionText</c>；诊断可不传）。</param>
    public static ChangeResult Change(string target, bool clearBoard, AppSettings? sIn = null, string? appVersion = null)
    {
        var r = new ChangeResult();
        var st = sIn ?? Store.LoadSettings();

        var d = Evaluate(target, st);
        if (!d.Allowed) { r.Message = d.Deny; return r; }

        string t = (target ?? "").Trim();
        string from = (st.BoardSyncClassKey ?? "").Trim();
        if (string.Equals(from, t, StringComparison.Ordinal))
        {
            r.Message = $"本机已经是「{t}」，没有改动。";
            return r;
        }

        if (!Store.EnablePersistence || Store.SuppressWrites)
        {
            r.Message = "当前是游客 / 诊断模式，不能写盘。请用账号登录后再改。";
            return r;
        }

        // ① 先备份再清：改错了还能从「数据管理 → 备份」找回旧班的板报
        if (clearBoard)
        {
            try { r.BackupDir = Store.BackupNow("改订阅班级前自动备份（" + from + " → " + t + "）"); }
            catch (Exception ex) { r.Message = "改班前备份失败，已中止：" + ex.Message; return r; }
        }

        // ② 两个字段同值写入（显示班级 / 订阅锚点），并保证迁移代次不再回填
        st.SelectedClass = t;
        st.BoardSyncClassKey = t;
        if (st.BoardSyncClassKeyRev < 1) st.BoardSyncClassKeyRev = 1;

        // ③ 一次性授权用完即作废
        if (NormalizeMode(st.ClassKeyAuthMode) == ModeOnce)
            st.ClassKeyAuthUsedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        // ④ 审计（最多留 10 条）
        var rec = new ClassKeyChangeRecord
        {
            At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            By = UserSession.Current == null ? "" :
                 ((UserSession.Current.Caption ?? "") + " / " + UserSession.Current.Username).Trim(' ', '/'),
            Role = UserSession.RoleDisplay,
            From = from,
            To = t,
            ClearedBoard = clearBoard,
            Source = d.Source
        };
        st.ClassKeyChangeHistory ??= new List<ClassKeyChangeRecord>();
        st.ClassKeyChangeHistory.Insert(0, rec);
        while (st.ClassKeyChangeHistory.Count > 10) st.ClassKeyChangeHistory.RemoveAt(10);

        Store.SaveSettings(st);

        // ⑤ 清空本机旧班板报（作业 / 缺交 / 本班通知）。全校通知保留：那是全校口径，不归某个班。
        if (clearBoard)
        {
            try
            {
                var hw = Store.LoadHomework() ?? new HomeworkBoard();
                hw.Items ??= new List<HomeworkItem>();
                hw.Missing ??= new List<MissingHomeworkItem>();
                hw.Items.Clear();
                hw.Missing.Clear();
                hw.ClassKey = t;
                hw.UpdatedAt = DateTime.Now;
                Store.SaveHomework(hw);

                var ms = Store.LoadMissingBoard() ?? new MissingBoard();
                ms.Items ??= new List<MissingHomeworkItem>();
                ms.Items.Clear();
                ms.ClassKey = t;
                Store.SaveMissingBoard(ms);

                var all = Store.LoadNotificationsAll() ?? new List<Notification>();
                var keep = all.Where(n => string.Equals((n.Scope ?? "local").Trim(), "school", StringComparison.OrdinalIgnoreCase)).ToList();
                Store.SaveNotifications(keep);
            }
            catch (Exception ex)
            {
                r.Message = $"班级已改成「{t}」，但清理旧班板报时出错（{ex.Message}）；" +
                            (r.BackupDir.Length > 0 ? "改动前已备份到：" + r.BackupDir : "");
                ReportReceipt(st, rec, r, appVersion);   // 班确实改了，回执照样要发
                return r;
            }
        }

        // ⑥ 立刻拉一次新班内容：不然要等下一轮轮询（默认 60~120 秒），
        //    现场看到的就是"认了新班、屏幕上还是旧班的作业"。
        try
        {
            var (added, _bad, _report) = BoardSyncService.Pull(new[] { t });
            r.Pulled = added;
        }
        catch (Exception ex)
        {
            r.Message = $"班级已改成「{t}」，但立刻拉取新班内容失败（{ex.Message}）。下一轮自动同步会再试。";
            r.Ok = true;
            ReportReceipt(st, rec, r, appVersion);
            return r;
        }

        r.Ok = true;
        r.Message = $"已改成「{t}」" + (clearBoard ? "，旧班板报已清空并备份" : "，旧班板报保留")
                  + (r.Pulled > 0 ? $"，已拉取 {r.Pulled} 条新班内容" : "，新班暂无新内容");
        ReportReceipt(st, rec, r, appVersion);
        return r;
    }

    /// <summary>
    /// 上报一条认班变更回执（r263）。<b>不管是谁、走哪条闸门改的班，都走这一条路径。</b>
    ///
    /// <para>★ 这里必须把所有异常吃掉：回执是「给管理员看的通知」，
    /// 它发不出去不能反过来把一次成功的改班判成失败（那会让现场重复操作，越弄越乱）。</para>
    /// </summary>
    static void ReportReceipt(AppSettings st, ClassKeyChangeRecord rec, ChangeResult r, string? appVersion)
    {
        if (!Store.EnablePersistence || Store.SuppressWrites)
        {
            r.ReceiptNote = "诊断 / 游客模式：没有写盘，回执不发。";
            return;
        }

        try
        {
            var src = FeedSourceFactory.Create(st);
            if (src == null)
            {
                r.ReceiptNote = "本机没有配置更新数据源，改班记录只留在本机（发布端看不到）。";
                return;
            }

            string actor = BoardSyncService.EnsureActorId();
            ClassKeyReceiptService.Write(src, rec, actor, Environment.MachineName,
                                         string.IsNullOrWhiteSpace(appVersion) ? "" : appVersion!.Trim());
            r.ReceiptNote = "改班回执已上报，发布端「更新回执」里能看到这一条。";
        }
        catch (Exception ex)
        {
            r.ReceiptNote = "改班已生效，但回执没能上报（不影响改班）：" + UpdateReceiptService.SafeReason(ex.Message);
        }
    }
}
