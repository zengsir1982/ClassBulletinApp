using System;
using System.Collections.Generic;

namespace ScheduleCore.Models;

/// <summary>
/// 轻量模式的优化项 Key。只存“开启优化 = true”，不存“关闭优化”。
/// </summary>
public static class LightModeOptions
{
    public const string NoControlPanel = "NoControlPanel";
    public const string NoFloating = "NoFloating";
    public const string NoShellLayer = "NoShellLayer";
    public const string NoGlass = "NoGlass";
    public const string NoHandwriting = "NoHandwriting";
    public const string NoTouchKeyboard = "NoTouchKeyboard";
    public const string NoMarquee = "NoMarquee";
    public const string NoPopup = "NoPopup";
    public const string NoVoice = "NoVoice";
    public const string PauseOnFullscreen = "PauseOnFullscreen";
    public const string StaticBackdrop = "StaticBackdrop";
    public const string LowSync = "LowSync";

    /// <summary>界面展示顺序；分组信息由轻量设置窗自己维护。</summary>
    public static readonly string[] All =
    {
        NoControlPanel, NoFloating, NoShellLayer, NoGlass,
        NoHandwriting, NoTouchKeyboard, NoMarquee, NoPopup, NoVoice,
        PauseOnFullscreen, StaticBackdrop, LowSync
    };
}

public static class LightModePresets
{
    public const string Custom = "Custom";
    public const string Safe = "Safe";
    public const string Balanced = "Balanced";
    public const string Minimal = "Minimal";
}

/// <summary>
/// 轻量模式清单：只保存对完整模式设置的覆盖，不覆盖基础设置。
/// </summary>
public sealed class LightModeProfile
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>轻量模式总开关。独立于 settings.json，老配置不受影响。</summary>
    public bool Enabled { get; set; }

    public string Preset { get; set; } = LightModePresets.Safe;

    /// <summary>优化项：true 表示“开启这项优化”。</summary>
    public Dictionary<string, bool> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [LightModeOptions.NoControlPanel] = true,
        [LightModeOptions.NoFloating] = true,
        [LightModeOptions.NoShellLayer] = true,
        [LightModeOptions.NoGlass] = true,
        [LightModeOptions.NoHandwriting] = true,
        [LightModeOptions.NoTouchKeyboard] = false,
        [LightModeOptions.NoMarquee] = true,
        [LightModeOptions.NoPopup] = true,
        [LightModeOptions.NoVoice] = true,
        [LightModeOptions.PauseOnFullscreen] = true,
        [LightModeOptions.StaticBackdrop] = true,
        [LightModeOptions.LowSync] = true
    };

    /// <summary>轻量模式同步间隔；仅在 LowSync 开启时使用。</summary>
    public int SyncIntervalSeconds { get; set; } = 60;

    /// <summary>PIN 随机盐（Base64）。</summary>
    public string PinSalt { get; set; } = "";

    /// <summary>SHA-256(salt + pin) 的十六进制字符串。</summary>
    public string PinHash { get; set; } = "";

    public bool Option(string key, bool fallback = false)
        => Options != null && Options.TryGetValue(key, out bool on) ? on : fallback;

    public void SetOption(string key, bool on)
    {
        Options ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        Options[key] = on;
    }
}
