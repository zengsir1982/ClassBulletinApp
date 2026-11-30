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
    /// <summary>目录键：学科|年级|学期|单元（单元可空）。</summary>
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
    public DateTime UpdatedAt { get; set; }
}
