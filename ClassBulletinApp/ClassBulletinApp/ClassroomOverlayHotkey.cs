using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using ScheduleCore.Services;

namespace ClassBulletinApp;

/// <summary>
/// r335 课堂浮层的全局热键（默认 <c>Ctrl+Alt+S</c>）：按一下呼出浮层、再按收起。
/// <para><b>为什么常驻注册</b>（与 <see cref="VoiceHotkey"/> 的按需注册不同）：课堂浮层随时可能要用，
/// 老师上课前不会先点一下别的东西把热键「叫醒」。因此只要设置里开着（默认开），主窗拿到句柄后就注册。</para>
/// <para><b>失败必须说出来</b>：<c>RegisterHotKey</c> 是全系统抢占，被希沃 / 输入法 / 聊天软件占用时
/// 注册会失败。这里只记 <see cref="DiagError"/>，由主窗状态栏 / 设置页提示；
/// 右下把手与悬浮课表「座位 / 成绩」胶囊照常可用，三个入口互为备份。</para>
/// <para><b>组合键字符串</b>：统一存规范串，如 <c>Ctrl+Alt+S</c>（顺序固定 Ctrl → Alt → Shift → 主键，
/// 字母大写）。解析 / 冲突校验都是纯函数，<c>--ui-check</c> 直接测。</para>
/// </summary>
internal static class ClassroomOverlayHotkey
{
    internal const int WM_HOTKEY = 0x0312;
    internal const string DefaultSpec = "Ctrl+Alt+S";

    const uint MOD_ALT = 0x0001;
    const uint MOD_CONTROL = 0x0002;
    const uint MOD_SHIFT = 0x0004;
    const uint MOD_WIN = 0x0008;
    const uint MOD_NOREPEAT = 0x4000;

    /// <summary>★ 与 VoiceHotkey 的 0x4D01 / 0x4D02 分开，互不干扰。</summary>
    const int HOTKEY_ID = 0x5301;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    static IntPtr _hwnd;
    static bool _registered;

    /// <summary>注册失败 / 校验失败的原因（空 = 当前正常）。设置页直接显示这段文字。</summary>
    internal static string DiagError { get; private set; } = "";

    /// <summary>当前是否成功占着热键。</summary>
    internal static bool Registered => _registered;

    /// <summary>当前实际占着的规范串（未注册时为空）。</summary>
    internal static string RegisteredSpec { get; private set; } = "";

    /// <summary>解析后的热键：修饰键 + 主键虚拟码 + 规范串。</summary>
    internal sealed class Spec
    {
        public bool Ctrl, Alt, Shift;
        public uint Vk;
        public string Text = "";

        public uint Modifiers
            => (Ctrl ? MOD_CONTROL : 0) | (Alt ? MOD_ALT : 0) | (Shift ? MOD_SHIFT : 0);
    }

    /// <summary>
    /// 已被别的功能占用的组合键（规范串）。★ 留在这里集中维护：
    /// Ctrl+M / Ctrl+Shift+M = 播报打断与静音；Ctrl+Alt+E / Ctrl+Alt+D = 贴桌面的编辑 / 退出。
    /// </summary>
    static readonly Dictionary<string, string> Reserved = new(StringComparer.Ordinal)
    {
        ["Ctrl+M"] = "播报打断",
        ["Ctrl+Shift+M"] = "播报静音",
        ["Ctrl+Alt+E"] = "贴桌面编辑",
        ["Ctrl+Alt+D"] = "贴桌面退出"
    };

    /// <summary>
    /// 把用户输入 / 设置里读到的字符串解析成规范热键。
    /// <para>要求：至少含 Ctrl 或 Alt（单 Shift / 单字母太容易误触与冲突）；主键为 A–Z / 0–9 / F1–F24；
    /// 不接受 Win 键（基本都被系统占用）。失败时 <paramref name="error"/> 给出能直接显示的中文原因。</para>
    /// </summary>
    internal static bool TryParse(string? raw, out Spec spec, out string error)
    {
        spec = new Spec();
        error = "";
        string s = (raw ?? "").Trim();
        if (s.Length == 0) { error = "热键不能为空。"; return false; }

        bool ctrl = false, alt = false, shift = false;
        string? keyPart = null;
        foreach (var rawTok in s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string t = rawTok.Trim();
            if (t.Length == 0) continue;
            string low = t.ToLowerInvariant();
            if (keyPart != null)
            {
                // 后面又出现「像修饰键」的段（如 Ctrl+Alt+S 写成了 S+Ctrl+Alt 中的 S 在前）也要能认
                if (low is "ctrl" or "control") { ctrl = true; continue; }
                if (low == "alt") { alt = true; continue; }
                if (low == "shift") { shift = true; continue; }
                if (low is "win" or "windows") { error = "不支持 Win 键组合（多数被系统占用）。"; return false; }
                error = $"无法识别的组合：{s}（形如 Ctrl+Alt+S）。";
                return false;
            }
            switch (low)
            {
                case "ctrl": case "control": ctrl = true; continue;
                case "alt": alt = true; continue;
                case "shift": shift = true; continue;
                case "win": case "windows":
                    error = "不支持 Win 键组合（多数被系统占用）。"; return false;
                default:
                    keyPart = t; continue;
            }
        }

        if (keyPart == null) { error = "缺少主键（字母 / 数字 / F1–F24）。"; return false; }
        if (!ctrl && !alt) { error = "热键至少要含 Ctrl 或 Alt（单 Shift 或单键容易误触）。"; return false; }

        uint vk;
        string keyName;
        string up = keyPart.ToUpperInvariant();
        if (up.Length == 1 && ((up[0] >= 'A' && up[0] <= 'Z') || (up[0] >= '0' && up[0] <= '9')))
        {
            vk = up[0]; keyName = up;
        }
        else if (up.Length >= 2 && up[0] == 'F')
        {
            if (!int.TryParse(up[1..], out int fn) || fn < 1 || fn > 24 || up[1] == '0')
            { error = $"不认识的主键：{keyPart}（可用 A–Z / 0–9 / F1–F24）。"; return false; }
            vk = (uint)(0x70 + fn - 1);
            keyName = "F" + fn;
        }
        else
        {
            error = $"不认识的主键：{keyPart}（可用 A–Z / 0–9 / F1–F24）。";
            return false;
        }

        var sb = new List<string>(4);
        if (ctrl) sb.Add("Ctrl");
        if (alt) sb.Add("Alt");
        if (shift) sb.Add("Shift");
        sb.Add(keyName);

        spec.Ctrl = ctrl; spec.Alt = alt; spec.Shift = shift; spec.Vk = vk; spec.Text = string.Join("+", sb);
        return true;
    }

    /// <summary>规范串（无法解析返回空串）。</summary>
    internal static string Normalize(string? raw) => TryParse(raw, out var sp, out _) ? sp.Text : "";

    /// <summary>是否与现有全局热键冲突：空串 = 不冲突；否则是占用它的功能名。</summary>
    internal static string ConflictOwner(string canonical)
        => Reserved.TryGetValue(canonical ?? "", out var owner) ? owner : "";

    /// <summary>改键前的完整校验（解析 + 冲突）：空串 = 通过；否则是可直接显示的原因。</summary>
    internal static string ValidateSpec(string? raw)
    {
        if (!TryParse(raw, out var spec, out var err)) return err;
        string owner = ConflictOwner(spec.Text);
        if (owner.Length > 0) return $"{spec.Text} 已被「{owner}」占用，请换一个组合键。";
        return "";
    }

    /// <summary>主窗句柄就绪时调一次（<c>OnSourceInitialized</c>）。</summary>
    internal static void Attach(IntPtr hwnd)
    {
        _hwnd = hwnd;
        Apply();
    }

    /// <summary>
    /// 按当前设置重新注册（设置改动、改键后都调这里；幂等）。
    /// <para>返回 true = 正在生效 / 没开启也不算失败；false = 开着但注册失败（原因见 <see cref="DiagError"/>）。</para>
    /// </summary>
    internal static bool Apply()
    {
        Unregister();
        DiagError = "";

        bool enabled = true;
        string specRaw = DefaultSpec;
        try
        {
            var s = Store.LoadSettings();
            enabled = s.ClassroomOverlayHotkeyEnabled;
            specRaw = string.IsNullOrWhiteSpace(s.ClassroomOverlayHotkey) ? DefaultSpec : s.ClassroomOverlayHotkey!;
        }
        catch { }

        if (!enabled) return true;
        if (_hwnd == IntPtr.Zero) { DiagError = "主窗口还没准备好，热键暂未注册。"; return false; }

        if (!TryParse(specRaw, out var spec, out var perr)) { DiagError = perr; return false; }
        string owner = ConflictOwner(spec.Text);
        if (owner.Length > 0) { DiagError = $"{spec.Text} 已被「{owner}」占用，请到 设置 → 课堂浮层 改键。"; return false; }

        try
        {
            if (RegisterHotKey(_hwnd, HOTKEY_ID, spec.Modifiers | MOD_NOREPEAT, spec.Vk))
            {
                _registered = true;
                RegisteredSpec = spec.Text;
                return true;
            }
            int code = Marshal.GetLastWin32Error();
            DiagError = code == 0
                ? $"{spec.Text} 注册失败（可能被其它软件占用），可到 设置 → 课堂浮层 改键，或改用右下把手 / 悬浮课表「座位 / 成绩」。"
                : $"{spec.Text} 注册失败（错误码 {code}，通常是被其它软件占用），可到 设置 → 课堂浮层 改键，或改用右下把手 / 悬浮课表「座位 / 成绩」。";
            return false;
        }
        catch (Exception ex)
        {
            DiagError = $"{spec.Text} 注册异常：{ex.Message}";
            return false;
        }
    }

    internal static void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HOTKEY_ID); } catch { }
        }
        _registered = false;
        RegisteredSpec = "";
    }

    /// <summary>主窗消息钩子里用：是不是本热键的 <c>WM_HOTKEY</c>。</summary>
    internal static bool Handle(IntPtr wParam) => _registered && wParam.ToInt32() == HOTKEY_ID;

    /// <summary>诊断：把 <c>Key</c>（WPF 按键）+ 修饰键转成规范串（改键对话框捕获用）。</summary>
    internal static string? SpecFromKey(Key key, ModifierKeys mods)
    {
        string keyName = "";
        if (key >= Key.A && key <= Key.Z) keyName = ((char)('A' + (key - Key.A))).ToString();
        else if (key >= Key.D0 && key <= Key.D9) keyName = ((char)('0' + (key - Key.D0))).ToString();
        else if (key >= Key.F1 && key <= Key.F24) keyName = "F" + ((int)(key - Key.F1) + 1);
        else return null;

        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(keyName);
        return string.Join("+", parts);
    }
}
