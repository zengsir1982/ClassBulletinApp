using System;
using System.Runtime.InteropServices;

namespace ClassBulletinApp;

/// <summary>
/// 播报打断的全局热键：<c>Ctrl+M</c> 停这一句、<c>Ctrl+Shift+M</c> 静音到下课。
///
/// <para><b>为什么必须是全局热键</b>：教室机平时贴桌面（主窗被压到桌面图标之上、收不到键盘焦点），
/// 全屏裁决窗又是 <c>ShowActivated=false</c>；这两种形态下窗口级 <c>KeyDown</c> 根本不会触发，
/// 老师按 Ctrl+M 没反应，只能去托盘右键。</para>
///
/// <para><b>为什么按需注册而不是开机就注册</b>：<c>RegisterHotKey</c> 是<b>全系统抢占</b> ——
/// 注册着的时候别的程序（教师机上的 Word、输入法）就再也收不到 Ctrl+M。
/// 我们只在「有播报在念」或「处于静音」时才占这两个键，念完立刻还回去。</para>
///
/// <para>★ 注册在主窗自己的句柄上（<c>MainWindow.OnSourceInitialized</c> 里接的消息钩子），
/// 不挂到 <see cref="DeskPinService"/> —— 那套跟随贴桌面态反复注册 / 注销，
/// 会和这里重复注册，进贴桌面时还容易被覆盖成失灵。</para>
/// </summary>
internal static class VoiceHotkey
{
    internal const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_M = 0x4D;

    /// <summary>两个热键各自的 id。★ 必须分别注册：一个被占用时不能连累另一个。</summary>
    private const int ID_STOP = 0x4D01;
    private const int ID_MUTE = 0x4D02;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private static IntPtr _hwnd;
    private static bool _wanted;
    private static bool _stopOk, _muteOk;

    /// <summary>Ctrl+M 是否注册成功（失败时界面要给出可见提示，不能悄悄失灵）。</summary>
    internal static bool StopOk => _stopOk;

    /// <summary>Ctrl+Shift+M 是否注册成功。</summary>
    internal static bool MuteOk => _muteOk;

    /// <summary>诊断用：两个键是否都成功（失败原因见 <see cref="DiagError"/>）。</summary>
    internal static string DiagError { get; private set; } = "";

    /// <summary>主窗句柄就绪时调一次（<c>OnSourceInitialized</c>）。</summary>
    internal static void Attach(IntPtr hwnd)
    {
        _hwnd = hwnd;
        if (_wanted) Apply(true);      // 句柄晚到但已经需要热键：补注册
    }

    /// <summary>按会话状态开 / 关热键。幂等，可以随便调。</summary>
    internal static void Sync(bool wanted)
    {
        if (wanted == _wanted) return;
        _wanted = wanted;
        Apply(wanted);
    }

    private static void Apply(bool on)
    {
        if (_hwnd == IntPtr.Zero) return;

        if (!on)
        {
            if (_stopOk) { try { UnregisterHotKey(_hwnd, ID_STOP); } catch { } }
            if (_muteOk) { try { UnregisterHotKey(_hwnd, ID_MUTE); } catch { } }
            _stopOk = _muteOk = false;
            return;
        }

        if (!_stopOk)
            _stopOk = Try(() => RegisterHotKey(_hwnd, ID_STOP, MOD_CONTROL | MOD_NOREPEAT, VK_M), "Ctrl+M");
        if (!_muteOk)
            _muteOk = Try(() => RegisterHotKey(_hwnd, ID_MUTE, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_M), "Ctrl+Shift+M");
    }

    private static bool Try(Func<bool> call, string label)
    {
        try
        {
            bool ok = call();
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                DiagError = err == 0 ? $"{label} 注册失败" : $"{label} 注册失败（错误码 {err}，通常是被别的软件占用）";
            }
            return ok;
        }
        catch (Exception ex)
        {
            DiagError = $"{label} 注册异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 处理 <c>WM_HOTKEY</c>。返回 true = 这个键被我们吃掉了。
    /// <para>★ 返回 false 时不要 <c>handled=false</c> 就算了 —— 消息已经到我们窗口，
    /// 放回去也不会有人再处理；这里只是让调用方知道"不是我的键"。</para>
    /// </summary>
    internal static bool Handle(IntPtr wParam)
    {
        switch (wParam.ToInt32())
        {
            case ID_STOP:
                if (VoiceSpeaker.IsMuted) VoiceMute.End();
                else VoiceSpeaker.Stop();
                VoiceBar.Sync();
                return true;

            case ID_MUTE:
                if (!VoiceSpeaker.IsMuted) VoiceMute.MuteNow(out _, out _);
                VoiceBar.Sync();
                return true;

            default:
                return false;
        }
    }
}
