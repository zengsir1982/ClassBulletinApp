using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ScheduleCore.Models;
using ScheduleCore.Services;
using ScheduleCore.Seat;
using Brush = System.Windows.Media.Brush;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using StackPanel = System.Windows.Controls.StackPanel;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Thickness = System.Windows.Thickness;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using ListBox = System.Windows.Controls.ListBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextWrapping = System.Windows.TextWrapping;

namespace ClassBulletinApp;

internal class SeatImportResult
{
    public string Kind = "roster";   // roster | seatpackage | ocrprefill | chart
    public List<RosterExchangeStudent> Students = new();
    public SeatPackage? Package;
    public string FileName = "";
    /// <summary>Kind=chart 时：所选座位表文件是否为图片（true=OCR，false=电子表格）。</summary>
    public bool ChartIsImage;
    /// <summary>Kind=compare 时：已在云端识别告知里选「不用，改对照落位」，带这张图片进入图片对照落位。</summary>
    public string ImagePath = "";
}

/// <summary>座位包 / 名单导入、差异预览、展示与设置弹窗。</summary>
internal static class SeatExchangeDialogs
{
    /// <summary>密钥配置权限：管理员（admin）与教师（teacher）；其他角色只读查看。</summary>
    public static bool CanConfigureOcrKeys
    {
        get
        {
            string role = UserSession.Current?.Role ?? "";
            return string.Equals(role, UserRole.Admin, StringComparison.Ordinal)
                   || string.Equals(role, UserRole.Teacher, StringComparison.Ordinal);
        }
    }

    public static SeatImportResult? AskImport(Window owner, SeatSettings settings, bool canConfigOcr)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "导入与排座", 620, 560, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("导入与排座", 17, true));
        root.Children.Add(SeatUi.Lbl("主路径：本地名单文件（.cbroster / xlsx / csv）、教师机座位包（.cbseat）或图片版「名单点选落位」；云端 OCR 仅应急预填，默认关闭。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 10)));

        // 腾讯云 OCR 密钥配置：独立入口 + 状态（管理员 / 教师可编辑，其他角色只读）
        var ocrKeyLbl = SeatUi.Lbl("", 11.5, true);
        void RefreshOcrKey()
        {
            var c = SeatOcrConfigStore.Load();
            bool has = !string.IsNullOrWhiteSpace(c.SecretId) && !string.IsNullOrWhiteSpace(c.SecretKey);
            ocrKeyLbl.Text = "腾讯云 OCR 密钥：" + (has
                ? $"已配置（地域 {c.Region}）"
                : "未配置（识别预填暂不可用，请用名单点选落位）");
            ocrKeyLbl.Foreground = has ? SeatUi.Success : SeatUi.Warn;
        }
        RefreshOcrKey();
        var bKey = SeatUi.Btn(canConfigOcr ? "配置腾讯云密钥…" : "查看密钥状态…", 28, pad: 10);
        bKey.Click += (_, _) => { AskOcrKeyConfig(owner, canConfigOcr); RefreshOcrKey(); };
        var keyRow = SeatUi.Row(ocrKeyLbl, bKey);
        keyRow.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(keyRow);

        var result = new SeatImportResult();
        var info = new TextBox
        {
            IsReadOnly = true, Height = 200, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0),
            Background = SeatUi.Surface, BorderBrush = SeatUi.Line, Padding = new Thickness(10, 8, 10, 8)
        };
        info.Text = "请选择一种来源：\n\n"
                  + "① 本地名单文件（.cbroster / .xlsx / .csv）—— 按 StableId 合并，展示新增 / 改名 / 转出预览；\n"
                  + "② 教师机座位包（.cbseat）—— 整包覆盖 roster / seating / 分组方案，差异预览 + 自动备份；\n"
                  + "③ 图片版座位表 —— 主路径是「名单点选落位 / 对照落位」（菜单另开，零联网）；\n"
                  + "④ 云端 OCR 应急预填 —— 默认关闭，需显式点击并确认隐私告知，仅管理员配置密钥；\n"
                  + "⑤ 座位表版（电子表格 / 图片）—— 按位置识别姓名：无名单自动建册并排座，已有名单先校对再合并排座。";

        var bRoster = SeatUi.Btn("① 选名单文件…", 30, true, 12);
        var bPack = SeatUi.Btn("② 选座位包…", 30, pad: 12);
        var bOcr = SeatUi.Btn("④ 识别预填（应急）…", 30, pad: 12);
        bOcr.IsEnabled = canConfigOcr || settings.SeatOcrEnabled;
        var tools = SeatUi.Row(bRoster, bPack, bOcr);
        tools.Margin = new Thickness(0, 4, 0, 0);
        root.Children.Add(tools);

        var ok = SeatUi.Btn("确认导入", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.IsEnabled = false;

        // ⑤ 座位表版：进入按表格 / 图片位置排座向导（先名单校对：无名单自动建册，有名单校对后合并）
        var bChart = SeatUi.Btn("⑤ 座位表电子表格 / 图片：按位置识别 → 名单校对 → 自动排座…", 30, pad: 12);
        bChart.HorizontalAlignment = HorizontalAlignment.Left;
        bChart.Margin = new Thickness(0, 8, 0, 0);
        bChart.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择座位表（电子表格或图片）",
                Filter = "座位表 (*.xlsx;*.xlsm;*.csv;*.png;*.jpg;*.jpeg)|*.xlsx;*.xlsm;*.csv;*.png;*.jpg;*.jpeg"
            };
            if (dlg.ShowDialog(owner) != true) return;
            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            bool img = ext is ".png" or ".jpg" or ".jpeg" or ".bmp";
            result.Kind = "chart";
            result.FileName = dlg.FileName;
            result.ChartIsImage = img;
            info.Text = $"座位表：{Path.GetFileName(dlg.FileName)}（{(img ? "图片 OCR" : "电子表格")}）\n\n"
                      + "点「确认导入」打开按位置排座向导：\n"
                      + "· 没有名单 → 自动以座位表里的姓名生成名单，并按座位表中的排列自动排座；\n"
                      + "· 已有名单 → 先在「名单校对」里核对（采用现有 / 沿用主花名册 / 新建 / 忽略）再合并并排座；\n"
                      + "· 写入前自动备份；新建学生默认同步回写主花名册（可在校对页关闭）。";
            ok.IsEnabled = true;
        };
        root.Children.Add(bChart);
        root.Children.Add(info);

        bRoster.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择名单文件",
                Filter = "名单文件 (*.cbroster;*.xlsx;*.csv)|*.cbroster;*.xlsx;*.csv|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog(owner) != true) return;
            var list = SeatImporter.Import(dlg.FileName, out string err);
            if (list.Count == 0) { info.Text = "导入失败：" + err; ok.IsEnabled = false; return; }
            result.Kind = "roster";
            result.Students = list;
            result.FileName = Path.GetFileName(dlg.FileName);
            info.Text = $"名单文件：{result.FileName}\n读取到 {list.Count} 名学生（只含身份字段，不含成绩）。\n\n"
                      + "示例：" + string.Join("、", list.Take(8).Select(s => s.Name))
                      + (list.Count > 8 ? " …" : "")
                      + "\n\n点「确认导入」进入合并预览（新增 / 改名 / 转出 / 未变化）。";
            ok.IsEnabled = true;
        };

        bPack.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Title = "选择教师机座位包", Filter = "座位包 (*.cbseat)|*.cbseat" };
            if (dlg.ShowDialog(owner) != true) return;
            var pkg = SeatStore.ReadSeatPackage(dlg.FileName);
            if (pkg == null) { info.Text = "座位包格式不符（需要 cbseat/1）。"; ok.IsEnabled = false; return; }
            result.Kind = "seatpackage";
            result.Package = pkg;
            result.FileName = Path.GetFileName(dlg.FileName);
            info.Text = $"座位包：{result.FileName}\n班级：{pkg.ClassName} · 导出人：{pkg.ExportedBy} · {pkg.ExportedAt:yyyy-MM-dd HH:mm}\n"
                      + $"名单 {pkg.Roster.Students.Count} 人 · 位置小组 {pkg.Seating.Grouping.Groups.Count} 个 · 附加座区 {pkg.Seating.ExtraZones.Count} 个\n\n"
                      + "仅覆盖 roster / seating / member_groups；考勤 / 点评 / 抽人历史不动。点「确认导入」查看差异预览。";
            ok.IsEnabled = true;
        };

        bOcr.Click += (_, _) =>
        {
            var imgDlg = new OpenFileDialog { Title = "选择座位表图片（仅此图上传云端）", Filter = "图片 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg" };
            if (imgDlg.ShowDialog(owner) != true) return;
            if (!AskOcrConsent(owner))
            {
                // 不用云端 OCR：不留在本窗，直接带这张图片进入座位表的「图片版对照落位」
                result.Kind = "compare";
                result.FileName = Path.GetFileName(imgDlg.FileName);
                result.ImagePath = imgDlg.FileName;
                w.DialogResult = true;
                return;
            }
            var cfg = SeatOcrConfigStore.Load();
            if (!canConfigOcr && string.IsNullOrWhiteSpace(cfg.SecretId))
            {
                MessageBox.Show(owner, "云端 OCR 密钥须由管理员或教师按校配置低配额子账号；当前请改用「名单点选落位」。", "识别预填",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!canConfigOcr) AskOcrKeyConfig(owner, false);
            cfg = SeatOcrConfigStore.Load();
            if (string.IsNullOrWhiteSpace(cfg.SecretId) || string.IsNullOrWhiteSpace(cfg.SecretKey))
            {
                info.Text = "未配置腾讯云密钥，已回退「名单点选落位」主路径。可先点上方「配置腾讯云密钥…」。";
                RefreshOcrKey();
                return;
            }
            try
            {
                var provider = new TencentSeatOcrProvider();
                var detected = Task.Run(() => provider.RecognizeAsync(imgDlg.FileName, cfg.SecretId, cfg.SecretKey, cfg.Region)).GetAwaiter().GetResult();
                int saved = AskOcrReview(owner, detected, SeatStore.LoadRoster(), SeatStore.LoadSeating(), Path.GetFileName(imgDlg.FileName));
                info.Text = saved > 0
                    ? $"云端返回 {detected.Count} 条文本行，已把 {saved} 条勾选候选写入「OCR 预填候选层」（seat\\ocr_prefill.json，尚未写入 seating.json）。\n"
                      + "请点「取消」关闭本窗回到座位表：顶部会出现「OCR 预填候选」卡片，逐格在调整座位里点击采纳，或点「全部写入座位」确认（自动备份，可撤销）；也可点「清空预填」。"
                    : $"云端返回 {detected.Count} 条文本行；本次未写入预填候选（未勾选或已取消），可用「名单点选落位」。";
                result.Kind = "ocrprefill";
                result.FileName = Path.GetFileName(imgDlg.FileName);
                ok.IsEnabled = false;
            }
            catch (Exception ex) { info.Text = "识别失败：" + ex.Message + "\n已回退「名单点选落位」主路径。"; }
        };

        cancel.Click += (_, _) => w.DialogResult = false;
        ok.Click += (_, _) => w.DialogResult = true;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true ? result : null;
    }

    /// <summary>《个人信息保护法》告知与显式授权确认；每次调用云端前都弹。</summary>
    public static bool AskOcrConsent(Window owner)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "云端识别 · 隐私告知", 540, 340, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("使用云端识别前请确认", 16, true));
        root.Children.Add(SeatUi.Lbl(
            "· 本功能默认关闭，只有您现在点「同意并识别」才会调用腾讯云；\n"
            + "· 仅上传这一张座位表图片到腾讯云境内处理，不上传班级名单全文，不含任何成绩；\n"
            + "· 图片用完即删，平台不保存；识别结果只作座位预填候选，不自动新建学生；\n"
            + "· 手写体只给候选提示，必须人工核对后才写入座位表；\n"
            + "· 无网 / 识别失败时请改用「名单点选落位」，零联网零密钥。",
            12, false, SeatUi.Body, wrap: TextWrapping.Wrap, margin: new Thickness(0, 10, 0, 8)));
        var ok = SeatUi.Btn("同意并识别", 32, true, 16);
        var cancel = SeatUi.Btn("不用，改对照落位", 32, pad: 16);
        cancel.ToolTip = "不调用云端 OCR，直接带这张图片进入「图片版对照落位」：点座位格 → 从本地名单挑人落位";
        ok.Click += (_, _) => w.DialogResult = true;
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true;
    }

    /// <summary>管理员 / 教师按校配置低配额子账号；密钥不硬编码、不随分发包下发。其他角色只读查看。</summary>
    public static void AskOcrKeyConfig(Window owner, bool editable)
    {
        var cfg = SeatOcrConfigStore.Load();
        var w = new Window();
        SeatUi.SetupWindow(w, "腾讯云 OCR · 密钥配置", 560, 500, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("腾讯云低配额子账号（仅本机保存）", 16, true));
        root.Children.Add(SeatUi.Lbl("密钥只存本机 seat\\ocr_config.json，不硬编码、不随安装包或座位包下发。请按校申请低配额子账号（仅开放 OCR）并定期轮换；配置权限：管理员与教师，其他角色只读。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 10)));

        string Tail(string s) => s.Length <= 4 ? s : s.Substring(s.Length - 4);
        var status = SeatUi.Lbl("", 12, true);
        void RefreshStatus(string? overrideText = null, bool? okOverride = null)
        {
            if (overrideText != null)
            {
                status.Text = overrideText;
                status.Foreground = okOverride == true ? SeatUi.Success : okOverride == false ? SeatUi.Danger : SeatUi.Muted;
                return;
            }
            bool has = !string.IsNullOrWhiteSpace(cfg.SecretId) && !string.IsNullOrWhiteSpace(cfg.SecretKey);
            status.Text = has
                ? $"当前状态：已配置（SecretId 尾号 {Tail(cfg.SecretId)} · 地域 {(string.IsNullOrWhiteSpace(cfg.Region) ? "ap-guangzhou" : cfg.Region)}）"
                : "当前状态：未配置";
            status.Foreground = has ? SeatUi.Success : SeatUi.Warn;
        }
        RefreshStatus();
        root.Children.Add(status);

        var sid = new TextBox { Text = cfg.SecretId, IsEnabled = editable, Height = 30, Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(8, 4, 8, 4) };
        var skey = new PasswordBox { Password = cfg.SecretKey, IsEnabled = editable, Height = 30, Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(8, 4, 8, 4) };
        var region = new TextBox { Text = string.IsNullOrWhiteSpace(cfg.Region) ? "ap-guangzhou" : cfg.Region, IsEnabled = editable, Height = 30, Padding = new Thickness(8, 4, 8, 4) };
        root.Children.Add(SeatUi.Lbl("SecretId", 12, false, SeatUi.Muted)); root.Children.Add(sid);
        root.Children.Add(SeatUi.Lbl("SecretKey", 12, false, SeatUi.Muted)); root.Children.Add(skey);
        root.Children.Add(SeatUi.Lbl("地域（默认 ap-guangzhou）", 12, false, SeatUi.Muted)); root.Children.Add(region);
        if (!editable)
            root.Children.Add(SeatUi.Lbl("当前账号不可修改密钥（仅管理员 / 教师可配置）。", 11.5, false, SeatUi.Warn,
                wrap: TextWrapping.Wrap, margin: new Thickness(0, 8, 0, 0)));

        var test = SeatUi.Btn("测试连接（上传 1×1 空白图，消耗 1 次调用）", 30, pad: 10);
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            RefreshStatus("正在连接腾讯云 OCR …", null);
            try
            {
                var p = new TencentSeatOcrProvider();
                var (ok, msg) = await p.TestConnectionAsync(
                    sid.Text.Trim(), skey.Password.Trim(),
                    string.IsNullOrWhiteSpace(region.Text) ? "ap-guangzhou" : region.Text.Trim());
                RefreshStatus((ok ? "✓ " : "✗ ") + msg, ok);
            }
            catch (Exception ex) { RefreshStatus("连接失败：" + ex.Message, false); }
            finally { test.IsEnabled = true; }
        };
        var testRow = SeatUi.Row(test);
        testRow.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(testRow);

        var ok = SeatUi.Btn(editable ? "保存到本机" : "关闭", 32, true, 18);
        ok.Click += (_, _) =>
        {
            if (editable)
            {
                cfg.SecretId = sid.Text.Trim();
                cfg.SecretKey = skey.Password.Trim();
                cfg.Region = string.IsNullOrWhiteSpace(region.Text) ? "ap-guangzhou" : region.Text.Trim();
                SeatOcrConfigStore.Save(cfg);
            }
            w.DialogResult = true;
        };
        root.Children.Add(SeatUi.DialogFooter(ok));
        w.Content = root;
        w.ShowDialog();
    }

    /// <summary>三档候选人工核对：高置信可勾选，中低置信琥珀提示，未匹配留空；采纳后写入预填候选层，返回写入条数。</summary>
    public static int AskOcrReview(Window owner, List<SeatOcrCandidate> detected, SeatRoster roster,
        SeatingLayout? layout = null, string imageFileName = "")
    {
        var matched = SeatOcrConfigStore.MatchToRoster(detected, roster);
        var w = new Window();
        SeatUi.SetupWindow(w, "识别预填 · 人工核对", 560, 560, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 12) };
        root.Children.Add(SeatUi.Lbl("识别预填 · 三档候选人工核对", 16, true));
        root.Children.Add(SeatUi.Lbl("高置信可勾选采纳；中 / 低置信请对照名单确认；未匹配留空，不自动新建学生。手写体仅作候选提示。"
            + "勾选采纳后写入「预填候选层」（按坐标估算格位，可逐格改），确认后才写入 seating.json。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 8)));
        var list = new ListBox { Height = 300, FontSize = 12.5 };
        var checks = new List<(CheckBox Box, SeatOcrCandidate Candidate)>();
        foreach (var c in matched)
        {
            string tag = c.Level switch { "high" => "高置信", "mid" => "候选", "low" => "低置信", _ => "未匹配" };
            var cb = new CheckBox
            {
                IsChecked = c.Level == "high", IsEnabled = c.Student != null, Cursor = Cursors.Hand,
                Content = $"{tag} · 识别「{c.Text}」 → {(c.Student != null ? c.Student.Name : "（留空 / 请对照落位）")}"
            };
            checks.Add((cb, c));
            list.Items.Add(cb);
        }
        root.Children.Add(list);
        int saved = 0;
        var ok = SeatUi.Btn("采纳勾选 → 写入预填候选", 32, true, 14);
        var cancel = SeatUi.Btn("不采纳", 32, pad: 16);
        ok.Click += (_, _) =>
        {
            var adopted = checks.Where(x => x.Box.IsChecked == true && x.Candidate.Student != null)
                .Select(x => x.Candidate).ToList();
            if (adopted.Count == 0)
            {
                MessageBox.Show(w, "没有勾选任何可采纳的候选（未匹配项不可采纳）。可改用「名单点选落位」。", "识别预填");
                return;
            }
            var lay = layout ?? SeatStore.LoadSeating();
            var items = SeatOcrConfigStore.BuildPrefill(adopted, lay.Rows, lay.Cols);
            if (items.Count == 0)
            {
                MessageBox.Show(w, "未生成预填候选，请重试或改用「名单点选落位」。", "识别预填");
                return;
            }
            var file = new SeatOcrPrefillFile
            {
                CreatedAt = DateTime.Now,
                ImageFile = imageFileName,
                CreatedBy = UserSession.Current?.DisplayName ?? "本机用户",
                Items = items
            };
            if (!SeatOcrPrefillStore.Save(file))
            {
                MessageBox.Show(w, "写入预填失败：本机存储不可写（诊断 / 游客模式不落盘）。", "识别预填");
                return;
            }
            saved = items.Count;
            w.DialogResult = true;
        };
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        w.ShowDialog();
        return saved;
    }

    /// <summary>座位包确认与差异预览：无「直接写入」，必须人工确认 + 自动备份 + 一步撤销。</summary>
    public static bool ConfirmSeatPackage(Window owner, SeatRoster curRoster, SeatingLayout curSeating,
        MemberGroupsFile curGroups, SeatPackage pkg, out SeatDiff diff)
    {
        diff = SeatService.DiffSeatPackage(curRoster, curSeating, curGroups, pkg);
        var w = new Window();
        SeatUi.SetupWindow(w, "座位包确认 · 差异预览", 640, 530, owner);
        w.ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(20, 16, 20, 12) };
        root.Children.Add(SeatUi.Lbl("确认应用教师机座位包？", 16, true));
        root.Children.Add(SeatUi.Lbl($"{pkg.ClassName} · {pkg.ExportedBy} · {pkg.ExportedAt:yyyy-MM-dd HH:mm}　|　{diff.Summary}",
            12, false, SeatUi.Primary, wrap: TextWrapping.Wrap, margin: new Thickness(0, 4, 0, 10)));
        var list = new ListBox { Height = 250, FontSize = 12 };
        foreach (var it in diff.Items.Take(200))
            list.Items.Add($"[{it.Kind}] {it.Text}  {it.Detail}");
        if (diff.Items.Count == 0) list.Items.Add("（无明显差异）");
        root.Children.Add(list);
        root.Children.Add(SeatUi.Lbl("只覆盖 roster / seating / member_groups；考勤 / 点评 / 抽人历史按 studentId 原样保留。"
            + "应用前自动备份，可一步撤销。此操作必须人工确认，没有「直接写入」。",
            11.5, false, SeatUi.Muted, wrap: TextWrapping.Wrap, margin: new Thickness(0, 10, 0, 0)));
        var ok = SeatUi.Btn("确认应用", 32, true, 18);
        var cancel = SeatUi.Btn("取消", 32, pad: 18);
        ok.Click += (_, _) => w.DialogResult = true;
        cancel.Click += (_, _) => w.DialogResult = false;
        root.Children.Add(SeatUi.DialogFooter(ok, cancel));
        w.Content = root;
        return w.ShowDialog() == true;
    }

    /// <summary>r344：展示模式 → 个人榜 / 小组得分悬浮窗（窄窗 + 置顶 + 底部 考勤 / 随机抽人底坞）。</summary>
    public static void OpenDisplay(Window owner, SeatRoster roster, ReviewsFile reviews, SeatSettings st, SeatPage? page = null)
        => SeatDisplayFloatWindow.OpenOrActivate(owner, roster, reviews, st, page);

    /// <summary>点评表扬轮播窗：今日全天表扬，按点评设置秒数 / 条轮播，只展示表扬、提醒不上墙（从悬浮窗「表扬轮播 ›」打开）。</summary>
    public static void OpenPraiseCarousel(Window owner, SeatRoster roster, ReviewsFile reviews, SeatSettings st)
    {
        var w = new Window();
        SeatUi.SetupWindow(w, "课堂表扬展示", 760, 460, owner);
        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var head = SeatUi.Lbl("今日表扬榜 · 只展示表扬", 22, true, SeatUi.Primary);
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var name = SeatUi.Lbl("", 40, true, SeatUi.Ink, TextAlignment.Center);
        var detail = SeatUi.Lbl("", 18, false, SeatUi.Body, TextAlignment.Center, TextWrapping.Wrap, margin: new Thickness(0, 12, 0, 8));
        var recorder = SeatUi.Lbl("", 14, false, SeatUi.Muted, TextAlignment.Center);
        var board = SeatUi.Lbl("", 13, false, SeatUi.Primary, TextAlignment.Center, TextWrapping.Wrap, margin: new Thickness(0, 10, 0, 0));
        body.Children.Add(name); body.Children.Add(detail); body.Children.Add(recorder);
        if (st.ShowGroupLeaderboard)
        {
            var scores = SeatService.ComputeGroupScores(SeatStore.LoadMemberGroups(), reviews, st, DateTime.Today)
                .OrderByDescending(g => g.Score).ThenByDescending(g => g.Praise).Take(3).ToList();
            if (scores.Count > 0)
            {
                board.Text = "小组得分榜：" + string.Join("　", scores.Select(g => $"{g.Name} {g.Score}({g.Praise}赞/{g.Remind}提醒)"));
                body.Children.Add(board);
            }
        }
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var tip = SeatUi.Lbl("", 12, false, SeatUi.Hint, TextAlignment.Center);
        Grid.SetRow(tip, 2);
        root.Children.Add(tip);

        var list = SeatService.TodayPraise(reviews, DateTime.Today, st);
        int idx = 0;
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Max(2, st.CarouselSeconds))
        };
        void Show()
        {
            if (list.Count == 0)
            {
                name.Text = "今天还没有表扬记录";
                detail.Text = "在「点评」模式给学生记一条表扬，这里会自动轮播展示。";
                recorder.Text = ""; tip.Text = "";
                return;
            }
            var e = list[idx % list.Count];
            name.Text = SeatService.DisplayName(roster, e.StudentId);
            detail.Text = string.IsNullOrWhiteSpace(e.Text) ? e.Tag : (e.Tag.Length > 0 ? $"{e.Tag} · {e.Text}" : e.Text);
            recorder.Text = $"记录人：{e.Recorder.Display}　{e.CreatedAt:HH:mm}";
            tip.Text = st.CarouselSeconds > 0
                ? $"{idx % list.Count + 1} / {list.Count}　每 {st.CarouselSeconds} 秒轮播"
                : $"{idx % list.Count + 1} / {list.Count}　轮播已关闭（可在点评设置里开启）";
        }
        Show();
        timer.Tick += (_, _) => { idx++; Show(); };
        if (list.Count > 1 && st.CarouselSeconds > 0) timer.Start();
        w.Closed += (_, _) => timer.Stop();
        w.Content = root;
        w.Show();
    }
}
