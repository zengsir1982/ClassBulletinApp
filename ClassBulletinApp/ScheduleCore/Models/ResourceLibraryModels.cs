using System;
using System.Collections.Generic;

namespace ScheduleCore.Models;

/// <summary>
/// 资料索引中的一条。物理文件放在 %APPDATA%\ClassBulletinApp\resources\ 下，
/// 索引里只存相对路径 —— 换机器时整目录搬走即可，不会留下失效的绝对路径。
/// </summary>
public class ResourceItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>相对于 resources 根目录的路径，用 / 分隔。</summary>
    public string RelativePath { get; set; } = "";
    public string Ext { get; set; } = "";
    public long SizeBytes { get; set; }
    /// <summary>目录键：学科|年级|学期[|单元][|更深层子目录]，层级不再限死四层。</summary>
    public string FolderKey { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public string Note { get; set; } = "";
    /// <summary>导入时的源文件路径，只作溯源提示；不参与打开 / 删除副本。</summary>
    public string SourcePath { get; set; } = "";
    /// <summary>文件内容的 SHA-256，用来识别「同一份文件改个名字又导入一次」。</summary>
    public string Sha256 { get; set; } = "";
    public DateTime ImportedAt { get; set; } = DateTime.Now;
}

/// <summary>本机资料索引。只有索引进 JSON，文件本体不进任何同步包。</summary>
public class ResourceLibrary
{
    public List<ResourceItem> Items { get; set; } = new();

    /// <summary>
    /// 目录注册表：保存完整目录键与同级先后次序。空目录也要能建、能拖、能记住位置，
    /// 所以不能只靠 Items 里的 FolderKey 反推；老索引没有这个字段，读取时会自动补齐。
    /// </summary>
    public List<string> Folders { get; set; } = new();

    /// <summary>
    /// 逐目录「本层可不可以直接放资料」的<b>例外表</b>。
    /// <para>★ 只登记偏离默认的那些目录，绝大多数目录不会出现在这里 —— 这样第 1 层（顶层目录）
    /// 默认只装子目录，而「综合资料」这种人想直接丢文件时勾一下即可，不必再造两层空壳。</para>
    /// <para>默认规则见 <c>ResourceLibraryService.DefaultFileDepth</c>：1–2 层不可放，第 3 层起可放。</para>
    /// <para>键是规范化的目录键（用 | 连接），改名 / 移动时随目录一起搬。</para>
    /// </summary>
    public Dictionary<string, bool> FolderFileRules { get; set; } = new();

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 目录树与磁盘文件夹的差异（扫描 <c>resources</c> 目录得出）。
/// <para>★ 只是「报告」，扫描绝不改动任何东西；要不要应用、应用哪几条，由用户在界面上勾。</para>
/// </summary>
public class ResourceSyncDiff
{
    /// <summary>磁盘上有、目录表里没有的目录（多半是在资源管理器里新建的）。</summary>
    public List<string> NewFolders { get; set; } = new();

    /// <summary>目录表里有、磁盘上已经找不到的目录（在资源管理器里删掉或改名了）。</summary>
    public List<string> GoneFolders { get; set; } = new();

    /// <summary>磁盘上有、索引里没有的文件（绝对路径，已排除 Office 临时文件 / 隐藏文件）。</summary>
    public List<string> NewFiles { get; set; } = new();

    /// <summary>索引里有、磁盘上副本已经不见了的条目。</summary>
    public List<ResourceItem> MissingFiles { get; set; } = new();

    public bool IsEmpty => NewFolders.Count == 0 && GoneFolders.Count == 0
                           && NewFiles.Count == 0 && MissingFiles.Count == 0;
}
