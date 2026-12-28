using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using ScheduleCore.Services;

namespace ScheduleCore.Roster;

/// <summary>
/// 主花名册本机存储：<c>&lt;DataDir&gt;\roster\roster.json</c> + <c>roster.bak-1..5</c>。
/// 所有写盘走 <see cref="Store.WriteJsonAtomic"/>（遵守 EnablePersistence / SuppressWrites），
/// 每次写入前自动轮转备份，回退只需用备份覆盖或界面「撤销」。
/// </summary>
public static class ClassRosterStore
{
    public const string Folder = "roster";
    public const string FileName = "roster.json";
    public const int BackupCount = 5;

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Dir => Path.Combine(Store.AppDir, Folder);
    public static string RosterPath => Path.Combine(Dir, FileName);

    public static ClassRosterBook Load()
    {
        var b = ReadFromFile(RosterPath);
        if (b == null) return ClassRosterService.NewBook();
        ClassRosterService.Normalize(b);
        return b;
    }

    public static bool Save(ClassRosterBook book, bool backup = true)
    {
        if (book == null) return false;
        ClassRosterService.Normalize(book);
        book.UpdatedAt = ClassRosterService.Now();
        if (!Store.EnablePersistence) return false;
        try { Directory.CreateDirectory(Dir); } catch { }
        if (backup) RotateBackups();
        return Store.WriteJsonAtomic(RosterPath, book);
    }

    /// <summary>轮转备份：bak-4→bak-5 … bak-1→bak-2，当前文件复制成 bak-1。</summary>
    public static void RotateBackups()
    {
        try
        {
            if (!File.Exists(RosterPath)) return;
            for (int i = BackupCount - 1; i >= 1; i--)
            {
                string src = Path.Combine(Dir, $"roster.bak-{i}");
                string dst = Path.Combine(Dir, $"roster.bak-{i + 1}");
                if (File.Exists(src)) File.Copy(src, dst, true);
            }
            File.Copy(RosterPath, Path.Combine(Dir, "roster.bak-1"), true);
            var stale = Path.Combine(Dir, $"roster.bak-{BackupCount + 1}");
            if (File.Exists(stale)) File.Delete(stale);
        }
        catch { /* 备份失败不阻塞保存；界面另有手动备份提示 */ }
    }

    public static List<string> BackupFiles()
    {
        try
        {
            if (!Directory.Exists(Dir)) return new();
            return Directory.GetFiles(Dir, "roster.bak-*")
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { return new(); }
    }

    /// <summary>从最近一份备份恢复（恢复前把当前文件轮转备份一次）。返回是否成功。</summary>
    public static bool RestoreLatestBackup(out string error)
    {
        error = "";
        var files = BackupFiles();
        if (files.Count == 0) { error = "没有可用的花名册备份"; return false; }
        var bak = ReadFromFile(files[0]);
        if (bak == null) { error = "最近一份备份读取失败"; return false; }
        ClassRosterService.Normalize(bak);
        if (!Store.EnablePersistence) { error = "当前模式禁止写盘"; return false; }
        try { Directory.CreateDirectory(Dir); } catch { }
        RotateBackups();
        if (!Store.WriteJsonAtomic(RosterPath, bak)) { error = Store.LastWriteError ?? "写入失败"; return false; }
        return true;
    }

    /// <summary>低层读写（指定路径；用于导出 / 测试 / 诊断，不受 SuppressWrites 影响）。</summary>
    public static ClassRosterBook? ReadFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<ClassRosterBook>(text, Opt);
        }
        catch { return null; }
    }

    public static bool WriteToFile(string path, ClassRosterBook book)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || book == null) return false;
            ClassRosterService.Normalize(book);
            string dir = Path.GetDirectoryName(path) ?? "";
            if (dir.Length > 0) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(book, Opt));
            return true;
        }
        catch { return false; }
    }
}
