using System;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 教师工作台的显示判据。★ 下沉成纯函数，界面与诊断共用同一份判定，避免两边写歪：
/// 教室机永远认机器身份（IsClassroomMachine），绝不靠角色猜；学生 / 游客维持原四卡。
/// <para>★ 管理员<b>兼课</b>时也进工作台：这类账号的主业是教师，管理员只是加在头上的权限。
/// 认人的办法是拿账号名去教师表里对（<c>MainWindow.ResolveOwnTeacherName</c>），
/// 纯电教管理员对不上任何教师，自然还是原四卡。</para>
/// </summary>
public static class WorkspacePolicy
{
    /// <param name="isAlsoTeacher">
    /// 该账号是否在教师表里认得出人（管理员兼课时为 true）。只对管理员角色有意义。
    /// </param>
    public static bool ShouldShowWorkbench(bool isClassroomMachine, string? role, bool isAlsoTeacher = false)
    {
        if (isClassroomMachine) return false;
        string r = role ?? "";
        if (string.Equals(r, UserRole.Student, StringComparison.OrdinalIgnoreCase)) return false;
        // 管理员：本人也是教师才进工作台，纯管理岗仍看全校视图
        if (string.Equals(r, UserRole.Admin, StringComparison.OrdinalIgnoreCase)) return isAlsoTeacher;
        return string.Equals(r, UserRole.Teacher, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r, UserRole.SubjectTeacher, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 教室机班级工作台：只看是不是教室机，与账号角色无关（大屏开机自动登录的电教管理员最常见）。
    /// ★ 模块设置权限另算：只有电教管理员（student 角色）能改，见界面的 ClassroomSettingsAllowed。
    /// </summary>
    public static bool ShouldShowClassroomWorkbench(bool isClassroomMachine) => isClassroomMachine;

    /// <summary>教室机模块设置：只有电教管理员（student 角色）能改，老师/管理员在大屏上只读。</summary>
    public static bool CanEditClassroomModules(bool isClassroomMachine, string? role)
        => isClassroomMachine && string.Equals(role ?? "", UserRole.Student, StringComparison.OrdinalIgnoreCase);
}
