using System;
using System.Collections.Generic;
using System.Linq;

namespace ScheduleCore.Models;

/// <summary>内置可选模块清单项（“插件化管理”的清单 + 权限 + 数据目录）。</summary>
public class BuiltInModule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>权限说明（显示给教师看）。</summary>
    public string Permission { get; set; } = "";
    /// <summary>数据目录说明（相对本机数据目录）。</summary>
    public string DataDirectory { get; set; } = "";
    /// <summary>核心模块不可关闭。</summary>
    public bool Core { get; set; }
    /// <summary>默认是否启用。</summary>
    public bool DefaultEnabled { get; set; } = true;
}

/// <summary>
/// v1.7：内置可选模块清单（A. 内置可选模块）。
/// <para>不做 CLR 程序集动态加载；所有模块都编在主程序里，由 <see cref="AppSettings.EnabledModules"/> 控制启停。</para>
/// <para>关闭模块只隐藏入口 / 跳过预热，<b>绝不删除数据</b>；重新启用后原有成绩与备注自动回来。</para>
/// </summary>
public static class BuiltInModules
{
    /// <summary>成绩中心：教师机本机模块，所有教师可启停；学生账号不开放。</summary>
    public const string Grades = WorkspaceModuleKeys.Grades;

    /// <summary>黑板（涂鸦板）：本机显示工具，全体用户可使用；教师与管理员可启停，学生账号不开放模块管理。</summary>
    public const string Board = "board";

    /// <summary>座位表 / 考勤 / 点评（含随机抽人）：教室机与学生共用，教师机编辑并下发座位包。新装默认开启。</summary>
    public const string Seat = "seat";

    public static readonly BuiltInModule[] All =
    {
        new BuiltInModule
        {
            Id = "core", Name = "基础公告与课表", Core = true, DefaultEnabled = true,
            Description = "班级公布栏主界面、通知公告、课表、值日、日程等基础能力，随程序常驻，不能关闭。",
            Permission = "全体用户（学生仅浏览）",
            DataDirectory = "settings.json / schedule.json / notices.json"
        },
        new BuiltInModule
        {
            Id = Grades, Name = "成绩中心", Core = false, DefaultEnabled = true,
            Description = "成绩录入与导入、总览 / 明细 / 等级达标率排位 / 逐题诊断 / 知识点标签 / 成长轨迹 / 辅导清单 / 成绩导出。统计科目支持总分、总分A、总分B。",
            Permission = "教师与管理员可启停与使用；学生账号不开放",
            DataDirectory = "grades.json / grades.bak-* / items/*.json"
        },
        new BuiltInModule
        {
            Id = Board, Name = "黑板（涂鸦板）", Core = false, DefaultEnabled = true,
            Description = "贴在桌面底层的涂鸦板：便签、作业公示 / 课表自动便签、手写、多板管理；入口含控制面板「黑板」、托盘「涂鸦板」与悬浮课表「黑板」胶囊。",
            Permission = "全体用户可使用；教师与管理员可启停，学生账号不开放模块管理",
            DataDirectory = "settings.json 的 DoodleBoards / doodle/*.isf 笔迹"
        },
        new BuiltInModule
        {
            Id = Seat, Name = "座位表（考勤 / 点评）", Core = false, DefaultEnabled = true,
            Description = "座位表与名单导入（.cbroster / xlsx / csv / 图片版对照落位）、位置小组与分组方案、特殊座位（附加座区）、考勤点名、点评与随机抽人（含随机不重复）、点评展示与导出；教师机可经 BoardSync 座位包下发到教室机（人工确认 + 备份 + 撤销）或导出 .cbseat U 盘兜底。",
            Permission = "全体用户可使用；教师与管理员可启停，学生账号不开放模块管理",
            DataDirectory = "seat/roster.json / seating.json / attendance.json / reviews.json / draw.json / member_groups.json / settings.json 与 backups"
        }
    };

    public static IEnumerable<BuiltInModule> Optional => All.Where(m => !m.Core);

    public static BuiltInModule? Find(string? id)
        => string.IsNullOrWhiteSpace(id) ? null
            : All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>判定模块是否启用。核心恒真；未显式配置按清单默认值（成绩中心默认开）。</summary>
    public static bool IsEnabled(AppSettings? st, string id)
    {
        var def = Find(id);
        if (def == null) return false;
        if (def.Core) return true;
        if (st == null) return def.DefaultEnabled;
        if (st.EnabledModules != null && st.EnabledModules.TryGetValue(def.Id, out bool on)) return on;
        return def.DefaultEnabled;
    }

    /// <summary>运行时启停。核心模块与学生账号不可改；返回是否改动成功。</summary>
    public static bool SetEnabled(AppSettings st, string id, bool on)
    {
        var def = Find(id);
        if (st == null || def == null || def.Core) return false;
        st.EnabledModules ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        st.EnabledModules[def.Id] = on;
        return true;
    }

    /// <summary>把安装器 / 部署脚本写入的清单字符串（逗号分隔的启用模块 ID）规范化为开关字典。
    /// 空串 = 所有可选模块关闭；不认识的 ID 忽略。</summary>
    public static Dictionary<string, bool> ParseSeed(string? raw)
    {
        var set = (raw ?? "").Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var res = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Optional) res[m.Id] = set.Contains(m.Id);
        return res;
    }

    /// <summary>序列化开关字典为安装器 / 部署脚本使用的清单字符串（逗号分隔的启用模块 ID）。</summary>
    public static string ToSeed(AppSettings? st)
        => string.Join(",", Optional.Where(m => IsEnabled(st, m.Id)).Select(m => m.Id));

    /// <summary>剔除未知键，并补齐清单内所有可选模块的显式值。</summary>
    public static Dictionary<string, bool> Normalize(IEnumerable<KeyValuePair<string, bool>>? raw, bool defaultOn = true)
    {
        var src = raw?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                  ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var res = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in Optional)
            res[m.Id] = src.TryGetValue(m.Id, out bool on) ? on : (defaultOn && m.DefaultEnabled);
        return res;
    }
}
