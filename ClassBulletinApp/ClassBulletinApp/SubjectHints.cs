using System.Collections.Generic;

namespace ClassBulletinApp;

/// <summary>
/// r230：科目输入框的候选清单。作业公示 / 缺交名单两个编辑窗共用一份，
/// 只作为「可编辑下拉」的候选，用户照样能手打清单以外的科目（如「心理」「通用技术」）。
/// <para>顺序刻意按学校常见排课顺序排，不按拼音：老师翻下拉时按科目找比按拼音找快得多。</para>
/// <para>用 <c>string[]</c> 而不是 List：x:Static 直接当 ItemsSource 用，
/// 数组是只读共享的，不会被哪个窗改写。</para>
/// </summary>
internal static class SubjectHints
{
    /// <summary>常见科目（与校历模板里的「本校常用」科目库一致，便于两处对得上）。</summary>
    public static readonly string[] Common =
    {
        "语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史", "地理",
        "体育", "音乐", "美术", "信息技术", "班会", "自习"
    };
}
