using System;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// v1.7：开机自动登录身份判定。
/// <para>普通身份（班主任 / 科任老师 / 电教管理员）不受额外限制；
/// <b>管理员账号</b>只有在用户于本机看到强提醒并明确确认后（<see cref="AppSettings.AutoLoginAdminAck"/> = true）
/// 才允许自动登录 —— 把选择权交给用户，但旧配置 / 数据包不会静默打开管理员自动登录。</para>
/// </summary>
public static class AutoLoginPolicy
{
    /// <summary>该角色 + 本机确认状态是否允许自动登录（不看总开关 / 启用状态 / 密码）。</summary>
    public static bool RoleAllowed(string? role, bool adminAck)
        => !string.Equals((role ?? "").Trim(), UserRole.Admin, StringComparison.OrdinalIgnoreCase)
           || adminAck;

    /// <summary>
    /// 当前设置是否允许指定账号自动登录：总开关开、账号启用、角色允许。
    /// <para>密码是否匹配由调用方用 <see cref="PasswordHasher.Verify"/> 再校验。</para>
    /// </summary>
    public static bool IsAllowed(AppSettings? s, AppUser? u)
        => s != null && u != null && u.Enabled && s.AutoLogin
           && RoleAllowed(u.Role, s.AutoLoginAdminAck);

    /// <summary>
    /// 管理员账号启用开机自动登录前的强提醒正文（登录窗与用户中心共用同一份，避免两处口径不一致）。
    /// </summary>
    public static string AdminWarningText(string? username)
    {
        string who = string.IsNullOrWhiteSpace(username) ? "管理员账号" : $"管理员账号「{username.Trim()}」";
        return
            $"你正在为{who}开启「开机自动登录」。\n\n" +
            "开启后，这台电脑一开机就会直接以管理员身份进入，任何能操作这台电脑的人都可以：\n" +
            "· 修改 / 清除全校课表，导入导出全部数据；\n" +
            "· 发布全校通知，向所有教室机下发设置；\n" +
            "· 管理账号与角色权限，修改系统设置。\n\n" +
            "另外，自动登录需要「记住密码」，登录密码会以明文保存在本机设置文件里。\n\n" +
            "如这是你本人独占使用的电脑（例如教师兼管理员自己的办公电脑），可以开启；\n" +
            "教室机、办公室公用电脑不建议开启。\n\n" +
            "确定仍要为该管理员账号开启开机自动登录吗？\n（选「否」则保存其余修改，但不开启自动登录）";
    }
}
