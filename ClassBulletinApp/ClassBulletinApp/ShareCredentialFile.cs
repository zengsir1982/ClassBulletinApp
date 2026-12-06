using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using PasswordBox = System.Windows.Controls.PasswordBox;

namespace ClassBulletinApp;

/// <summary>
/// 「共享账号凭据」的可搬运文件（<c>.cbauth</c>）。
///
/// <para>★ 为什么需要它：Windows 凭据管理器是 <b>每台机器、每个登录用户</b> 各自独立的，
/// 没法随设置包下发。30 台教室机要读同一个需要密码的共享，如果只能逐台手输一次密码，
/// 现场就得跑 30 趟。这里把「主机 + 账号 + 密码」打成一个小文件，管理员配一台、
/// 用 U 盘拷到其余机器一键导入即可。</para>
///
/// <para>★ 为什么不把密码塞进 <c>data.cbpack</c> / <c>settings.json</c> 一起下发：
/// 那是校内共享盘上的明文文件，谁拿到包谁就拿到共享账号，而且会长期留在每台机器上。
/// 凭据文件的传播路径是「U 盘 → 本机凭据管理器」，用完即删，暴露面小得多。</para>
///
/// <para>★ 为什么用口令加密而不是 DPAPI：DPAPI 的密钥绑在本机本用户上，
/// 换台机器就解不开，等于导出即失效。所以只能走口令式 AES
/// （PBKDF2-SHA256 派生 256 位密钥 + AES-256-CBC）。口令留空是允许的，
/// 但那样文件等价于明文——界面上会给红字警告，不假装它安全。</para>
/// </summary>
internal static class ShareCredentialFile
{
    /// <summary>建议的扩展名（保存在文件名里，不靠它识别内容）。</summary>
    public const string Ext = ".cbauth";

    const string FormatMark = "CB-SHARE-CRED";
    const int FormatVersion = 1;
    const int Iterations = 120_000;

    /// <summary>凭据文件里的实际内容（加密前的明文）。</summary>
    internal sealed class Payload
    {
        public string Host { get; set; } = "";
        public string User { get; set; } = "";
        public string Password { get; set; } = "";
        public string CreatedAt { get; set; } = "";
    }

    /// <summary>外层信封。只放参数，不放任何明文业务字段。</summary>
    sealed class Envelope
    {
        public string Format { get; set; } = FormatMark;
        public int V { get; set; } = FormatVersion;
        public string Alg { get; set; } = "PBKDF2-SHA256|AES-256-CBC";
        public int Iter { get; set; } = Iterations;
        public string Salt { get; set; } = "";
        public string Iv { get; set; } = "";
        public string Data { get; set; } = "";
    }

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        // 中文主机名、中文账号不要被转成 \uXXXX，出问题时能用记事本直接看出是哪台机器
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static byte[] Derive(string passphrase, byte[] salt)
        => Rfc2898DeriveBytes.Pbkdf2(passphrase ?? "", salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>写一个凭据文件。返回 (是否成功, 说明)。不抛异常。</summary>
    public static (bool Ok, string Message) Save(string path, Payload p, string passphrase)
    {
        if (p == null) return (false, "没有可导出的内容。");
        if (string.IsNullOrWhiteSpace(p.Host)) return (false, "主机名为空，先把「共享路径」填成 \\\\主机\\共享 的形式。");
        if (string.IsNullOrWhiteSpace(p.User)) return (false, "账号为空。");

        try
        {
            if (string.IsNullOrWhiteSpace(p.CreatedAt))
                p.CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(p, JsonOpts);
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            byte[] iv = RandomNumberGenerator.GetBytes(16);

            byte[] cipher;
            using (var aes = Aes.Create())
            {
                aes.Key = Derive(passphrase, salt);
                cipher = aes.EncryptCbc(plain, iv);
            }

            var env = new Envelope
            {
                Salt = Convert.ToBase64String(salt),
                Iv = Convert.ToBase64String(iv),
                Data = Convert.ToBase64String(cipher)
            };

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 先写 .tmp 再改名：U 盘拔早了不会留下半截文件，导入方看到的就是完整内容
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(env, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, path, true);

            return (true, "已导出：" + path);
        }
        catch (Exception ex)
        {
            return (false, "导出失败：" + ex.Message);
        }
    }

    /// <summary>读一个凭据文件。口令不对 / 文件损坏都返回 Ok=false + 人话。不抛异常。</summary>
    public static (bool Ok, string Message, Payload? Data) Load(string path, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (false, "文件不存在：" + path, null);

        Envelope? env;
        try
        {
            env = JsonSerializer.Deserialize<Envelope>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            return (false, "这个文件不是凭据文件（读不出来）：" + ex.Message, null);
        }

        if (env == null || !string.Equals(env.Format, FormatMark, StringComparison.Ordinal))
            return (false, "这个文件不是班级公布栏导出的凭据文件。", null);

        if (env.V > FormatVersion)
            return (false, $"凭据文件版本（v{env.V}）比当前程序新，请先把程序升级到同一版本。", null);

        byte[] salt, iv, cipher;
        try
        {
            salt = Convert.FromBase64String(env.Salt);
            iv = Convert.FromBase64String(env.Iv);
            cipher = Convert.FromBase64String(env.Data);
        }
        catch
        {
            return (false, "凭据文件内容已损坏（加密参数不是合法的 Base64）。", null);
        }

        Payload? data;
        try
        {
            byte[] plain;
            using (var aes = Aes.Create())
            {
                aes.Key = Derive(passphrase, salt);
                plain = aes.DecryptCbc(cipher, iv);
            }
            data = JsonSerializer.Deserialize<Payload>(plain);
        }
        catch (CryptographicException)
        {
            // ★ 口令错和文件被改过，在 CBC 下表现是一样的（padding 校验失败），
            //   所以文案必须同时给出这两种可能，别让人以为是文件坏了。
            return (false, "口令不对（也可能文件被改过）。导出时设的口令要一模一样，注意大小写和空格。", null);
        }
        catch (Exception ex)
        {
            return (false, "解密失败：" + ex.Message, null);
        }

        if (data == null || string.IsNullOrWhiteSpace(data.Host) || string.IsNullOrWhiteSpace(data.User))
            return (false, "凭据文件里缺少主机名或账号。", null);

        return (true, "", data);
    }

    /// <summary>校验扩展名，导入对话框的默认过滤器用。</summary>
    public static string OpenFilter => "共享凭据文件 (*" + Ext + ")|*" + Ext + "|所有文件 (*.*)|*.*";

    public static string SaveFilter => "共享凭据文件 (*" + Ext + ")|*" + Ext;
}

/// <summary>
/// 一个极简的口令输入窗（导出 / 导入凭据文件各用一次）。
/// <para>不用 <c>MessageBox</c> + 输入对话框是因为 WPF 没有自带输入框，
/// 而口令必须是 <see cref="PasswordBox"/> —— TextBox 会把明文留在控件和 UI 自动化树里。</para>
/// </summary>
internal sealed class ShareCredentialPassWindow : Window
{
    readonly PasswordBox _pwd = new();
    readonly TextBlock _warn = new();

    /// <summary>用户点确定后的口令；取消时为 null。</summary>
    public string? Passphrase { get; private set; }

    public ShareCredentialPassWindow(string title, string hint, bool allowEmpty)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(18) };

        root.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Foreground = System.Windows.Media.Brushes.DimGray,
            Margin = new Thickness(0, 0, 0, 12)
        });

        _pwd.FontSize = 14;
        _pwd.Padding = new Thickness(8, 6, 8, 6);
        _pwd.ToolTip = allowEmpty ? "留空 = 不加密（任何拿到文件的人都能读出共享密码）" : "导出时设的口令";
        root.Children.Add(_pwd);

        _warn.FontSize = 12;
        _warn.TextWrapping = TextWrapping.Wrap;
        _warn.Foreground = System.Windows.Media.Brushes.IndianRed;
        _warn.Margin = new Thickness(0, 8, 0, 0);
        _warn.Visibility = Visibility.Collapsed;
        root.Children.Add(_warn);

        var bar = new StackPanel
        {
            // 用全限定名：对象初始化器里的 Orientation / HorizontalAlignment 会被同名的实例属性挡住
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var ok = new Button
        {
            Content = "确定",
            Padding = new Thickness(18, 7, 18, 7),
            FontSize = 14,
            IsDefault = true,
            Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E8F6EE")!),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#7FC99A")!)
        };
        var cancel = new Button
        {
            Content = "取消",
            Padding = new Thickness(18, 7, 18, 7),
            FontSize = 14,
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0)
        };

        ok.Click += (_, _) =>
        {
            string v = _pwd.Password ?? "";
            if (!allowEmpty && v.Trim().Length == 0)
            {
                _warn.Text = "口令不能为空。";
                _warn.Visibility = Visibility.Visible;
                return;
            }
            if (allowEmpty && v.Trim().Length == 0)
            {
                // 空口令不拦，但要说清后果：这个文件几乎是明文
                var r = MessageBox.Show(this,
                    "没有设口令，这个文件里的共享密码等于明文 —— 任何拿到它的人都能直接读出来。\n\n"
                    + "建议设一个口令，导入时输同一个即可。\n\n确定继续导出吗？",
                    "不设口令", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != MessageBoxResult.OK) return;
            }
            Passphrase = v;
            DialogResult = true;
            Close();
        };
        cancel.Click += (_, _) => { Passphrase = null; Close(); };

        bar.Children.Add(ok);
        bar.Children.Add(cancel);
        root.Children.Add(bar);

        Content = root;
        GlassChrome.Prepare(this);
        Loaded += (_, _) => _pwd.Focus();
    }
}
