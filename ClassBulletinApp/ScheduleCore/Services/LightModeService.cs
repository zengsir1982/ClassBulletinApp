using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ScheduleCore.Models;

namespace ScheduleCore.Services;

/// <summary>
/// 轻量模式策略中心：只存覆盖项，不改写完整模式基础设置。
/// </summary>
public static class LightModeService
{
    static int _failedPinAttempts;
    static DateTime _lockUntilUtc = DateTime.MinValue;

    public static bool IsActive => Store.LoadLightMode().Enabled;

    public static LightModeProfile Load() => Store.LoadLightMode();

    public static void Save(LightModeProfile profile)
    {
        if (profile == null) return;
        if (profile.SchemaVersion <= 0) profile.SchemaVersion = 1;
        Store.SaveLightMode(profile);
    }

    /// <summary>某项优化是否生效（轻量模式未开启时恒 false）。</summary>
    public static bool Option(string key, bool fallback = false)
    {
        var p = Load();
        return p.Enabled && p.Option(key, fallback);
    }

    /// <summary>
    /// 生成运行时有效设置：Base + 轻量覆盖。返回副本，调用方不要写回 Store.SaveSettings。
    /// </summary>
    public static AppSettings Effective(AppSettings? baseSettings = null)
    {
        var b = baseSettings ?? Store.LoadSettings();
        return ApplyProfile(b, Load());
    }

    /// <summary>纯函数：把指定清单套到基础设置上，返回副本。诊断可直接调用，不碰磁盘。</summary>
    public static AppSettings ApplyProfile(AppSettings b, LightModeProfile p)
    {
        if (!p.Enabled) return b;

        AppSettings s;
        try
        {
            string json = JsonSerializer.Serialize(b);
            s = JsonSerializer.Deserialize<AppSettings>(json) ?? b;
        }
        catch { s = b; }

        ApplyTo(s, p);
        return s;
    }

    static void ApplyTo(AppSettings s, LightModeProfile p)
    {
        if (p.Option(LightModeOptions.NoControlPanel)) s.ShowPanelOnStart = false;

        if (p.Option(LightModeOptions.NoFloating))
        {
            s.AutoShowSchedule = false;
            s.AutoShowNotification = false;
            s.AutoShowHomework = false;
            s.AutoShowMissing = false;
            s.AutoShowNotice = false;
            s.AutoShowTeacher = false;
        }

        if (p.Option(LightModeOptions.NoShellLayer))
        {
            s.ShellLayered = false;
            s.WindowShellStyle = WindowShellStyles.Standard;
        }

        if (p.Option(LightModeOptions.NoGlass))
        {
            s.GlassEnabled = false;
            s.GlassFloatEnabled = false;
            s.GlassAllWindows = false;
            s.GlassOpacity = 0;
            s.GlassChromeOpacity = 0;
        }

        if (p.Option(LightModeOptions.NoHandwriting)) s.ShowHandwritingBall = false;
        if (p.Option(LightModeOptions.NoTouchKeyboard)) s.TouchKeyboardAutoShow = false;
        if (p.Option(LightModeOptions.NoPopup))
        {
            s.BoardSyncPopupDuringBreak = false;
            s.BoardSyncFullScreenReminder = false;
        }
        if (p.Option(LightModeOptions.NoVoice)) s.BoardSyncVoiceReminder = false;

        if (p.Option(LightModeOptions.LowSync))
            s.BoardSyncPollSeconds = Math.Clamp(p.SyncIntervalSeconds, 15, 600);
    }

    /// <summary>实际同步间隔：轻量模式启用 LowSync 时用清单值，否则用基础设置。</summary>
    public static int EffectiveSyncSeconds()
    {
        var p = Load();
        if (!p.Enabled || !p.Option(LightModeOptions.LowSync, true))
            return Math.Clamp(Store.LoadSettings().BoardSyncPollSeconds, 15, 600);
        return Math.Clamp(p.SyncIntervalSeconds, 15, 600);
    }

    /// <summary>轻量模式是否需要在前台全屏时暂停 UI 打扰。</summary>
    public static bool ShouldPauseUiOnFullscreen()
        => Option(LightModeOptions.PauseOnFullscreen, true);

    static readonly Dictionary<string, string> ManagedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(AppSettings.ShowPanelOnStart)] = LightModeOptions.NoControlPanel,
        [nameof(AppSettings.AutoShowSchedule)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.AutoShowNotification)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.AutoShowHomework)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.AutoShowMissing)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.AutoShowNotice)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.AutoShowTeacher)] = LightModeOptions.NoFloating,
        [nameof(AppSettings.ShellLayered)] = LightModeOptions.NoShellLayer,
        [nameof(AppSettings.WindowShellStyle)] = LightModeOptions.NoShellLayer,
        [nameof(AppSettings.GlassEnabled)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.GlassFloatEnabled)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.GlassAllWindows)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.GlassOpacity)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.GlassChromeOpacity)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.GlassBackdropMode)] = LightModeOptions.NoGlass,
        [nameof(AppSettings.ShowHandwritingBall)] = LightModeOptions.NoHandwriting,
        [nameof(AppSettings.TouchKeyboardAutoShow)] = LightModeOptions.NoTouchKeyboard,
        [nameof(AppSettings.BoardSyncPopupDuringBreak)] = LightModeOptions.NoPopup,
        [nameof(AppSettings.BoardSyncFullScreenReminder)] = LightModeOptions.NoPopup,
        [nameof(AppSettings.BoardSyncVoiceReminder)] = LightModeOptions.NoVoice,
        [nameof(AppSettings.BoardSyncPollSeconds)] = LightModeOptions.LowSync
    };

    /// <summary>该设置项是否被轻量清单接管；设置页据此灰化。</summary>
    public static bool IsManaged(string propertyName) => IsManaged(Load(), propertyName);

    /// <summary>纯函数版本，诊断用。</summary>
    public static bool IsManaged(LightModeProfile p, string propertyName)
    {
        if (p == null || !p.Enabled) return false;
        if (string.IsNullOrWhiteSpace(propertyName)) return false;
        return ManagedProperties.TryGetValue(propertyName, out string? key) && p.Option(key);
    }

    public static void ApplyPreset(string preset)
    {
        var p = Load();
        p.Preset = string.IsNullOrWhiteSpace(preset) ? LightModePresets.Custom : preset;

        bool on = p.Preset != LightModePresets.Custom;
        foreach (string key in LightModeOptions.All)
        {
            bool recommended = key switch
            {
                LightModeOptions.NoTouchKeyboard => false,
                _ => true
            };
            p.SetOption(key, on && (p.Preset != LightModePresets.Safe || recommended));
        }

        if (p.Preset == LightModePresets.Safe)
        {
            p.SetOption(LightModeOptions.NoTouchKeyboard, false);
            p.SyncIntervalSeconds = 60;
        }
        else if (p.Preset == LightModePresets.Balanced)
        {
            p.SetOption(LightModeOptions.NoTouchKeyboard, true);
            p.SyncIntervalSeconds = 60;
        }
        else if (p.Preset == LightModePresets.Minimal)
        {
            p.SetOption(LightModeOptions.NoTouchKeyboard, true);
            p.SyncIntervalSeconds = 300;
        }

        Save(p);
    }

    public static bool IsPinSet()
    {
        var p = Load();
        return !string.IsNullOrWhiteSpace(p.PinSalt) && !string.IsNullOrWhiteSpace(p.PinHash);
    }

    public static bool IsLocked => DateTime.UtcNow < _lockUntilUtc;

    public static int LockRemainingSeconds
        => IsLocked ? Math.Max(1, (int)Math.Ceiling((_lockUntilUtc - DateTime.UtcNow).TotalSeconds)) : 0;

    public static bool SetPin(string pin)
    {
        if (!IsFourDigits(pin)) return false;
        var p = Load();
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        p.PinSalt = Convert.ToBase64String(salt);
        p.PinHash = Hash(p.PinSalt, pin);
        _failedPinAttempts = 0;
        _lockUntilUtc = DateTime.MinValue;
        Save(p);
        return true;
    }

    public static bool VerifyPin(string pin)
    {
        if (IsLocked) return false;
        var p = Load();
        if (!IsPinSet()) return true; // 首次启用前由设置窗强制创建 PIN

        string actual = Hash(p.PinSalt, pin ?? "");
        bool ok = string.Equals(actual, p.PinHash, StringComparison.OrdinalIgnoreCase);
        if (ok)
        {
            _failedPinAttempts = 0;
            return true;
        }

        _failedPinAttempts++;
        if (_failedPinAttempts >= 5)
        {
            _lockUntilUtc = DateTime.UtcNow.AddSeconds(30);
            _failedPinAttempts = 0;
        }
        return false;
    }

    /// <summary>忘记 PIN：用管理员密码重置；成功后清空 PIN，由用户重新设置。</summary>
    public static bool ResetPinWithAdmin(string adminPassword)
    {
        string expected = Store.LoadSettings().Password ?? "000";
        if (!string.Equals(adminPassword ?? "", expected, StringComparison.Ordinal)) return false;
        var p = Load();
        p.PinSalt = "";
        p.PinHash = "";
        _failedPinAttempts = 0;
        _lockUntilUtc = DateTime.MinValue;
        Save(p);
        return true;
    }

    static bool IsFourDigits(string? s)
        => s != null && s.Length == 4 && char.IsDigit(s[0]) && char.IsDigit(s[1])
           && char.IsDigit(s[2]) && char.IsDigit(s[3]);

    static string Hash(string saltBase64, string pin)
    {
        byte[] salt;
        try { salt = Convert.FromBase64String(saltBase64); }
        catch { salt = Array.Empty<byte>(); }

        byte[] pinBytes = Encoding.UTF8.GetBytes(pin ?? "");
        byte[] input = new byte[salt.Length + pinBytes.Length];
        Buffer.BlockCopy(salt, 0, input, 0, salt.Length);
        Buffer.BlockCopy(pinBytes, 0, input, salt.Length, pinBytes.Length);
        byte[] hash = SHA256.HashData(input);
        return Convert.ToHexString(hash);
    }
}
