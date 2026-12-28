using System;
using System.IO;
using ClosedXML.Excel;

namespace ScheduleCore.Services;

/// <summary>
/// 统一的 Excel 只读打开方式。
/// 老师经常把成绩表 / 花名册留在 Excel、WPS 里开着再来导入，此时文件被写锁占用，
/// 直接用 ClosedXML 打开（默认共享模式只放行 Read）会失败；之前某个调用点把异常吞掉后
/// 对外表现为莫名其妙「认不出这张表的版式」。
/// 这里先用共享读把内容拷进内存，再交给 ClosedXML：既不受写锁影响，也不长期占住原文件。
/// </summary>
public static class ExcelFile
{
    public static XLWorkbook OpenRead(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        ms.Position = 0;
        return new XLWorkbook(ms);
    }

    /// <summary>把底层异常翻译成老师能看懂的原因（用于识别/导入失败提示）。</summary>
    public static string Explain(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "找不到文件（可能已被移动、改名或删除）",
        UnauthorizedAccessException => "没有读取权限（请检查文件权限或关闭占用它的程序）",
        IOException => "文件正被其他程序占用或读取失败，请关闭 Excel / WPS 后重试",
        _ => ex.Message
    };
}
