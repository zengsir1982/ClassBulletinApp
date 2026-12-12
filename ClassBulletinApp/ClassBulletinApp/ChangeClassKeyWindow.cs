using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScheduleCore.Models;
using ScheduleCore.Services;

// 项目同时启用 WPF 与 WinForms（托盘 NotifyIcon），这些类型两边都有，必须显式指定。
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ClassBulletinApp;

/// <summary>
/// 「修改本机所属班级」（r263）。
///
/// <para>教室机只有这一个入口会改 <c>BoardSyncClassKey</c>：它是订阅锚点、快照归属、
/// 变更单校验键、回执归属和墓碑过滤键，改一次等于把整屏内容换成另一个班。</para>
///
/// <para><b>谁能打开</b>：<see cref="ClassKeyService.Evaluate"/> 判定的两道闸门（角色能力 / 本机授权）。
/// 打不开时这个窗仍然会弹出，但只有一行拒绝理由和最近的改班记录 —— 让人看得见"为什么不能改"，
/// 而不是点了没反应。</para>
/// </summary>
public class ChangeClassKeyWindow : Window
{
    readonly AppSettings _s;
    readonly ClassKeyService.Decision _decision;

    ComboBox _cmbTarget = null!;
    CheckBox _chkClear = null!;
    CheckBox _chkSure = null!;
    TextBlock _txtProgress = null!;
    Button _btnOk = null!;

    /// <summary>真的改成功了（调用方据此刷新状态栏 / 课表 / 板报）。</summary>
    public bool Changed { get; private set; }

    public ChangeClassKeyWindow()
    {
        _s = Store.LoadSettings();
        _decision = ClassKeyService.Evaluate(null, _s);

        string current = (BoardSyncService.LockedClassKey(_s) ?? "").Trim();

        Title = "修改本机所属班级";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MinWidth = 520;
        MaxHeight = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };

        root.Children.Add(new TextBlock
        {
            Text = "修改本机所属班级",
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("InkBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        root.Children.Add(new TextBlock
        {
            FontSize = 12.5,
            Foreground = Brush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Text = "这台机器属于哪个班，决定它接收哪个班的作业 / 缺交 / 通知，也决定它发布快照时"
                 + "算到哪个班名下。改完只影响这一台机器，不影响账号，也不影响别的教室机。",
            Margin = new Thickness(0, 0, 0, 12)
        });

        // ---------- 当前状态 ----------
        var card = new Border
        {
            Background = Brush("SurfaceBrush"),
            BorderBrush = Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var cardBody = new StackPanel();

        cardBody.Children.Add(Kv("本机当前班级",
            current.Length == 0 ? "还没认班（正在收不到任何班的作业 / 通知）" : current));

        string who = UserSession.IsLoggedIn
            ? UserSession.Caption
            : "游客（未登录）";
        cardBody.Children.Add(Kv("当前登录身份", who));

        cardBody.Children.Add(Kv("改班权限",
            _decision.Allowed
                ? (_decision.Source == "ability" ? "角色本身有权限" : _decision.Describe())
                : "没有（见下方原因）"));

        if (_decision.AuthActive)
        {
            cardBody.Children.Add(Kv("本机授权",
                _decision.Describe() + "，允许身份："
                + (_decision.Roles.Count == 0 ? "（一个都没有）"
                    : string.Join("、", _decision.Roles.Select(UserRole.Display)))));
        }

        card.Child = cardBody;
        root.Children.Add(card);

        // ---------- 不能改：只给原因 + 历史 ----------
        if (!_decision.Allowed)
        {
            var deny = new Border
            {
                Background = HexBrush("#FFF7E6"),
                BorderBrush = HexBrush("#F0C36D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 10),
                Child = new TextBlock
                {
                    FontSize = 13,
                    Foreground = HexBrush("#8A5A00"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20,
                    Text = _decision.Deny
                }
            };
            root.Children.Add(deny);
        }
        else
        {
            // ---------- 目标班级 ----------
            root.Children.Add(new TextBlock
            {
                Text = "改成哪个班",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("InkBrush"),
                Margin = new Thickness(0, 0, 0, 6)
            });

            _cmbTarget = new ComboBox
            {
                IsEditable = true,
                FontSize = 14,
                Foreground = Brush("InkBrush"),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 4)
            };
            var classes = ClassKeyService.ScheduleClasses();
            if (_decision.Classes.Count > 0)
                classes = classes.Where(c => _decision.Classes.Contains(c, StringComparer.Ordinal)).ToList();
            foreach (var c in classes) _cmbTarget.Items.Add(c);
            if (classes.Count == 0)
            {
                // 课表没下发 / 授权限定了范围但没有交集：允许手输，但下面会明确提示
                _cmbTarget.Text = current;
            }
            else
            {
                _cmbTarget.SelectedIndex = classes.IndexOf(current) >= 0 ? classes.IndexOf(current) : 0;
            }
            root.Children.Add(_cmbTarget);

            root.Children.Add(new TextBlock
            {
                FontSize = 11.5,
                Foreground = Brush("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
                Text = classes.Count == 0
                    ? "本机还没有课表（未下发），可以直接手输班名；写错会出现空白课表，请核对后再确认。"
                    : "只能选课表里真实存在的班；改成不存在的班名会出现空白课表。"
            });

            // ---------- 旧班内容怎么处理（两个选项） ----------
            root.Children.Add(new TextBlock
            {
                Text = "旧班的作业 / 缺交 / 通知怎么处理",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("InkBrush"),
                Margin = new Thickness(0, 0, 0, 6)
            });

            _chkClear = new CheckBox
            {
                Content = "清空本机旧班内容，并重新拉取新班（推荐；会先自动备份）",
                FontSize = 13,
                Foreground = Brush("InkBrush"),
                IsChecked = _s.ClassKeyChangeClearBoard,
                Margin = new Thickness(0, 0, 0, 6)
            };
            root.Children.Add(_chkClear);

            root.Children.Add(new TextBlock
            {
                FontSize = 11.5,
                Foreground = Brush("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,
                Margin = new Thickness(22, 0, 0, 10),
                Text = "清空：旧班的作业 / 缺交 / 本班通知会被清掉（先备份，可从「数据管理 → 备份」恢复），"
                     + "然后立刻拉新班内容。不清空：只换订阅，旧班内容还留在本机 —— 屏幕上会同时出现两个班的东西（串台），"
                     + "只适合临时借这台机器看别班的场合。"
            });

            _chkSure = new CheckBox
            {
                Content = "我确认：改完这台机器就属于目标班，当前屏幕上显示的是它的内容",
                FontSize = 13,
                Foreground = Brush("InkBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            };
            root.Children.Add(_chkSure);

            _txtProgress = new TextBlock
            {
                FontSize = 12.5,
                Foreground = Brush("BodyBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
                Visibility = Visibility.Collapsed
            };
            root.Children.Add(_txtProgress);
        }

        // ---------- 最近改班记录 ----------
        var hist = (_s.ClassKeyChangeHistory ?? new List<ClassKeyChangeRecord>()).Take(3).ToList();
        if (hist.Count > 0)
        {
            var hb = new Border
            {
                Background = Brush("SurfaceBrush"),
                BorderBrush = Brush("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var hs = new StackPanel();
            hs.Children.Add(new TextBlock
            {
                Text = "最近的改班记录（只在本机）",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("BodyBrush"),
                Margin = new Thickness(0, 0, 0, 6)
            });
            foreach (var r in hist)
            {
                hs.Children.Add(new TextBlock
                {
                    FontSize = 11.5,
                    Foreground = Brush("MutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17,
                    Text = $"{r.At} · {r.By}（{r.Role}）：{(string.IsNullOrWhiteSpace(r.From) ? "未认班" : r.From)} → {r.To}"
                         + (r.ClearedBoard ? " · 已清空旧班内容" : " · 保留旧班内容")
                });
            }
            hb.Child = hs;
            root.Children.Add(hb);
        }

        // ---------- 按钮 ----------
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };

        var btnCancel = new Button
        {
            Content = "关闭",
            Padding = new Thickness(16, 8, 16, 8),
            FontSize = 13,
            Margin = new Thickness(0, 0, 8, 0)
        };
        // 用应用统一的按钮样式：自己写背景 + 白字，禁用时会变成「浅底白字」——白得看不见
        try { btnCancel.SetResourceReference(FrameworkElement.StyleProperty, "AppGhostButton"); } catch { }
        btnCancel.Click += (_, _) => Close();
        bar.Children.Add(btnCancel);

        if (_decision.Allowed)
        {
            _btnOk = new Button
            {
                Content = "改成本班",
                Padding = new Thickness(18, 8, 18, 8),
                FontSize = 13,
                IsEnabled = false
            };
            try { _btnOk.SetResourceReference(FrameworkElement.StyleProperty, "AppPrimaryButton"); } catch { }
            _chkSure.Checked += (_, _) => _btnOk.IsEnabled = true;
            _chkSure.Unchecked += (_, _) => _btnOk.IsEnabled = false;
            _btnOk.Click += BtnOk_Click;
            bar.Children.Add(_btnOk);
        }

        root.Children.Add(bar);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = root
        };
        Content = scroll;

        // --shot changeclasskey：让截图脚本能一次拍到"能改"和"不能改"两种状态
        Loaded += (_, _) => { try { UpdateLayout(); } catch { } };
    }

    static TextBlock Kv(string k, string v)
    {
        var tb = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        tb.Inlines.Add(new System.Windows.Documents.Run(k + "：")
        {
            Foreground = Brush("MutedBrush")
        });
        tb.Inlines.Add(new System.Windows.Documents.Run(string.IsNullOrWhiteSpace(v) ? "—" : v)
        {
            FontWeight = FontWeights.SemiBold
        });
        return tb;
    }

    static Brush Brush(string key)
    {
        var b = System.Windows.Application.Current?.TryFindResource(key) as Brush;
        return b ?? Brushes.Gray;
    }

    static Brush HexBrush(string hex)
    {
        try { return (Brush)new BrushConverter().ConvertFrom(hex)!; }
        catch { return Brushes.Gray; }
    }

    async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        string target = (_cmbTarget.Text ?? "").Trim();
        if (target.Length == 0)
        {
            ShowProgress("请先选择或填写要改成哪个班。", true);
            return;
        }

        bool clear = _chkClear.IsChecked == true;

        // 清空是不可逆的（虽然自动备份）：再问一次，别让人一路回车过去
        if (clear)
        {
            var ok = MessageBox.Show(
                $"确认把这台机器改成「{target}」，并清空本机旧班的作业 / 缺交 / 通知？\n\n"
                + "清空前会自动备份，可从「数据管理 → 备份」找回。",
                "确认改班", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (ok != MessageBoxResult.OK) return;
        }

        _btnOk.IsEnabled = false;
        _btnOk.Content = "正在改…";
        ShowProgress("正在改写班级锚点并拉取新班内容…", false);

        var result = await Task.Run(() => ClassKeyService.Change(target, clear, null, AppInfo.VersionText));

        _btnOk.Content = "改成本班";
        if (!result.Ok)
        {
            ShowProgress(result.Message, true);
            _btnOk.IsEnabled = true;
            return;
        }

        Changed = true;
        ShowProgress(result.Message, false);
        MessageBox.Show(result.Message
            + (result.BackupDir.Length > 0 ? "\n\n改动前的备份：" + result.BackupDir : "")
            + (result.ReceiptNote.Length > 0 ? "\n\n" + result.ReceiptNote : ""),
            "已修改本机所属班级", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
        Close();
    }

    void ShowProgress(string text, bool danger)
    {
        _txtProgress.Text = text;
        _txtProgress.Foreground = danger ? HexBrush("#B42318") : Brush("BodyBrush");
        _txtProgress.Visibility = Visibility.Visible;
    }
}
