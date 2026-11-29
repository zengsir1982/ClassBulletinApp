using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace ClassBulletinApp;

/// <summary>
/// 软件更新二期的「接棒安装」：程序先正常退出，再由一段临时脚本完成静默安装并拉起程序。
///
/// <para>★ 为什么不直接启动安装包：<c>installer/ClassBulletinApp.iss</c> 的
/// <c>InitializeSetup()</c> 会 <c>taskkill /f /im ClassBulletinApp.exe</c> 强杀本进程 ——
/// 强杀不走 <c>OnClosing</c>，托盘和内存态数据没机会收尾。必须由本进程先调用
/// <c>MainWindow.ExitApp()</c> 正常退出，taskkill 退化为兜底。</para>
///
/// <para>★ 脚本内容刻意只用 ASCII：安装目录里含中文「班级公布栏」，
/// 若把中文写进 .cmd 文件，在 GBK/UTF-8 之间会乱码。目录一律让脚本运行时自己从注册表读。</para>
///
/// <para>★ 静默安装完不会自动启动：<c>iss</c> 的 <c>[Run]</c> 段带 <c>skipifsilent</c>，
/// 所以脚本在装完后显式 start 一次，否则教室机大屏会一直黑着。</para>
/// </summary>
public static class UpdateInstaller
{
    /// <summary>Inno 安装登记的卸载项（AppId 取自 installer/ClassBulletinApp.iss）。</summary>
    public const string UninstallSubKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{A7E3C1D4-5B92-4F86-9C3A-8E1D2B7F4A60}_is1";

    /// <summary>本 exe 名（供脚本等待进程退出）。</summary>
    public const string ExeName = "ClassBulletinApp.exe";

    /// <summary>安装版才有卸载器；免安装版不得自动升级（正在运行的 exe 不能覆盖自身）。</summary>
    public static bool IsInstalledEdition(string appDir)
    {
        try { return File.Exists(Path.Combine(appDir, "unins000.exe")); }
        catch { return false; }
    }

    /// <summary>接棒脚本的落盘位置：与安装包同一临时目录。</summary>
    public static string ScriptPath(string tag)
        => Path.Combine(UpdateDownloader.TargetDirectory(tag), "upgrade.cmd");

    /// <summary>
    /// 生成接棒脚本内容。公开出来是为了离线断言（不必真的安装一遍）。
    /// <paramref name="setupRelativeToTemp"/> 是相对 %TEMP% 的安装包路径，必须只含 ASCII。
    /// </summary>
    public static string BuildUpgradeScript(string setupRelativeToTemp, string tag)
    {
        string rel = (setupRelativeToTemp ?? "").Trim().Replace('\\', '/');
        string safeTag = string.IsNullOrWhiteSpace(tag) ? "unknown" : tag.Trim();

        // 脚本全 ASCII：中文目录在运行时由 reg query 读出来，不写进文件。
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("set \"SETUP=%TEMP%\\" + rel + "\"");
        sb.AppendLine("set \"APPDIR=\"");
        sb.AppendLine("for /f \"tokens=2,*\" %%a in ('reg query \"HKCU\\" + UninstallSubKey
            + "\" /v InstallLocation 2^>nul ^| find /i \"InstallLocation\"') do set \"APPDIR=%%b\"");
        sb.AppendLine("if not defined APPDIR goto done");
        sb.AppendLine(":wait");
        sb.AppendLine("tasklist /fi \"imagename eq " + ExeName + "\" 2>nul | find /i \"" + ExeName + "\" >nul");
        sb.AppendLine("if errorlevel 1 goto install");
        sb.AppendLine("ping -n 2 127.0.0.1 >nul");
        sb.AppendLine("goto wait");
        sb.AppendLine(":install");
        sb.AppendLine("if not exist \"%SETUP%\" goto done");
        sb.AppendLine("start /wait \"\" \"%SETUP%\" /SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DIR=\"%APPDIR%\"");
        sb.AppendLine("if exist \"%APPDIR%\\" + ExeName + "\" start \"\" \"%APPDIR%\\" + ExeName + "\"");
        sb.AppendLine(":done");
        sb.AppendLine("del \"%~f0\" >nul 2>&1");
        // safeTag 只写进注释，便于排障时认出是哪一版；tag 来自 Release，可能含非 ASCII 但注释无害。
        sb.AppendLine("rem upgrade " + safeTag);
        return sb.ToString();
    }

    /// <summary>
    /// 从注册表读安装目录。读不到返回空串 —— 说明不是标准安装版，调用方应放弃自动升级。
    /// </summary>
    public static string ReadInstallLocation()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallSubKey);
            return (key?.GetValue("InstallLocation") as string ?? "").Trim();
        }
        catch { return ""; }
    }

    /// <summary>把安装包路径转成相对 %TEMP% 的形式（大小写不敏感）。</summary>
    public static string ToTempRelative(string fullPath)
    {
        string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/');
        string full = Path.GetFullPath(fullPath);
        if (full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return full.Substring(temp.Length + 1).Replace('/', '\\');
        return full;
    }

    /// <summary>
    /// 写出并启动接棒脚本。成功只表示「脚本已经跑起来」，调用方随后必须
    /// <c>_exiting = true; Close();</c> 让本进程正常退出。
    /// </summary>
    public static bool BeginInstall(string setupPath, string tag, out string message)
    {
        message = "";
        try
        {
            if (!IsInstalledEdition(AppDomain.CurrentDomain.BaseDirectory))
            {
                message = "当前是免安装版，无法自动替换正在运行的程序。已下载好安装包，请退出程序后手动运行。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(ReadInstallLocation()))
            {
                message = "读不到安装目录（注册表里没有本软件的安装记录），已取消自动安装。";
                return false;
            }
            if (!File.Exists(setupPath))
            {
                message = "安装包不存在，可能已被清理，请重新下载。";
                return false;
            }

            string script = ScriptPath(tag);
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            // ASCII 编码：脚本里不写中文，避免 cmd 的代码页问题。
            File.WriteAllText(script, BuildUpgradeScript(ToTempRelative(setupPath), tag), Encoding.ASCII);

            var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + script + "\"\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            message = "正在安装新版本，程序即将退出；安装完成后会自动重新打开。";
            return true;
        }
        catch (Exception ex)
        {
            message = "无法启动安装：" + ex.Message;
            return false;
        }
    }
}
