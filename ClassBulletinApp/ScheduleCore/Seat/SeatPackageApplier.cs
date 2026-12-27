using System;
using System.Collections.Generic;
using ScheduleCore.Services;

namespace ScheduleCore.Seat;

/// <summary>
/// 座位包应用器：BoardSync 主通道与 U 盘 .cbseat 兜底共用这一份，防止两套逻辑漂移。
/// <para>校验 schema → 班级身份（BoardSyncClassKey）→ 差异预览 → 自动备份 → 只覆盖
/// roster / seating / member_groups 三类数据；绝不触碰 attendance / reviews / draw。</para>
/// </summary>
public static class SeatPackageApplier
{
    /// <summary>应用前校验：schema 版本、班级身份（本机锁定键为权威）、名单非空。U 盘与 BoardSync 共用。</summary>
    public static (bool Ok, string Error) Validate(SeatPackage? pkg, string? expectedClassKey)
    {
        if (pkg == null || !string.Equals(pkg.Schema, "cbseat/1", StringComparison.OrdinalIgnoreCase))
            return (false, "座位包格式不符（需要 cbseat/1）");
        string expected = (expectedClassKey ?? "").Trim();
        string incoming = (pkg.ClassKey ?? "").Trim();
        if (expected.Length > 0 && incoming.Length > 0 && !string.Equals(expected, incoming, StringComparison.Ordinal))
            return (false, $"座位包属于「{pkg.ClassName}（{incoming}）」，不是本机锁定的「{expected}」，已拒绝。");
        if (pkg.Roster == null || pkg.Roster.Students == null || pkg.Roster.Students.Count == 0)
            return (false, "座位包名单为空，已拒绝覆盖。");
        if (pkg.Seating == null || pkg.MemberGroups == null)
            return (false, "座位包缺少座位布局或分组方案数据，已拒绝覆盖。");
        return (true, "");
    }

    public static (bool Ok, string Error, SeatDiff? Diff, string BackupName) Apply(
        SeatPackage? pkg, string? expectedClassKey, string reason = "座位包覆盖前", bool ignoreSuppress = false)
    {
        var (okV, errV) = Validate(pkg, expectedClassKey);
        if (!okV) return (false, errV, null, "");

        var roster = SeatStore.LoadRoster();
        var seating = SeatStore.LoadSeating();
        var groups = SeatService.EnsureDefaultScheme(SeatStore.LoadMemberGroups());
        var diff = SeatService.DiffSeatPackage(roster, seating, groups, pkg);
        string backup = SeatStore.Backup(reason, protect: true);
        if (string.IsNullOrWhiteSpace(backup))
            return (false, "自动备份失败，已取消覆盖（防止无法撤销）。", null, "");
        SeatStore.ProtectedBackupNames.Add(backup);

        SeatService.ApplySeatPackage(roster, seating, groups, pkg);
        SeatService.SyncExtraZoneCells(seating);
        if (!SeatStore.SaveRoster(roster, ignoreSuppress)
            || !SeatStore.SaveSeating(seating, ignoreSuppress)
            || !SeatStore.SaveMemberGroups(groups, ignoreSuppress))
            return (false, "座位包写盘失败：" + (Store.LastWriteError ?? "未知错误") + "，可从备份 " + backup + " 恢复。", null, backup);
        return (true, "", diff, backup);
    }

    public static bool Undo(string backupName) => SeatStore.Restore(backupName);

    /// <summary>把座位包序列化为 BoardSync 变更单内嵌 JSON（不含成绩与历史）。</summary>
    public static string Serialize(SeatPackage pkg)
        => System.Text.Json.JsonSerializer.Serialize(pkg, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    public static SeatPackage? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<SeatPackage>(json, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch { return null; }
    }
}
