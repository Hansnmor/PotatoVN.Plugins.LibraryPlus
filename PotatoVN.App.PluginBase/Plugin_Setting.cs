using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PotatoVN.App.PluginBase.Controls.Prefabs;
using PotatoVN.App.PluginBase.Helper;
using PotatoVN.App.PluginBase.Helper.NextMoe;
using PotatoVN.App.PluginBase.Models;

namespace PotatoVN.App.PluginBase;

/// <summary>
/// 统一插件设置中心（实现官方 IPluginSetting）：
/// · 在 PotatoVN「插件管理」展开本插件即可第一眼看到所有后台增强与维护能力；
/// · 同时供扩展库页「更多 → 插件设置…」以弹窗复用，彻底瘦身「更多」下拉菜单。
/// </summary>
public partial class Plugin
{
    /// <summary>官方 IPluginSetting 入口：供宿主插件管理页直接嵌入渲染</summary>
    public FrameworkElement CreateSettingUi() => BuildSettingPanel(compact: false, parentDialog: null);

    /// <summary>在扩展库页以 ContentDialog 复用同一套设置面板</summary>
    internal static async Task ShowSettingsDialogAsync()
    {
        XamlRoot? xamlRoot = HostApi.GetMainWindow()?.Content.XamlRoot;
        if (xamlRoot is null) return;

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "游戏库增强 - 插件设置",
            CloseButtonText = "关闭",
        };
        dialog.Content = new ScrollViewer
        {
            MaxHeight = 520,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = BuildSettingPanel(compact: true, parentDialog: dialog),
        };
        await dialog.ShowAsync();
    }

    private static FrameworkElement BuildSettingPanel(bool compact, ContentDialog? parentDialog)
    {
        var root = new StdStackPanel
        {
            Spacing = compact ? 10 : 12,
            Padding = compact ? new Thickness(0, 0, 14, 0) : new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // ==================== 一、游玩体验增强 ====================
        root.Children.Add(CreateSectionTitle("游玩体验增强"));

        // 1) Magpie 分辨率智能联动
        var magpieDesc = new TextBlock
        {
            Text = BuildMagpieSummary(),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
        };
        bool syncingMagpie = false;
        var magpieToggle = new ToggleSwitch
        {
            IsOn = Data.MagpieAutoEnabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var magpieConfigBtn = new Button
        {
            Content = "配置规则…",
            VerticalAlignment = VerticalAlignment.Center,
        };

        void RefreshMagpieState()
        {
            syncingMagpie = true;
            try
            {
                magpieToggle.IsOn = Data.MagpieAutoEnabled;
                magpieDesc.Text = BuildMagpieSummary();
            }
            finally { syncingMagpie = false; }
        }

        magpieToggle.Toggled += async (_, _) =>
        {
            if (syncingMagpie) return;
            if (magpieToggle.IsOn && string.IsNullOrWhiteSpace(Data.MagpieExePath))
            {
                Data.MagpieAutoEnabled = true;
                if (parentDialog is not null)
                {
                    // WinUI 3 不允许同时打开两个 ContentDialog：先收起父弹窗再开规则弹窗，关后再回到设置弹窗
                    parentDialog.Hide();
                    await MagpieSettingsDialog.ShowAsync();
                    await ShowSettingsDialogAsync();
                }
                else
                {
                    await MagpieSettingsDialog.ShowAsync();
                    RefreshMagpieState();
                }
                return;
            }
            Data.MagpieAutoEnabled = magpieToggle.IsOn;
            magpieDesc.Text = BuildMagpieSummary();
            HostApi.Info(InfoBarSeverity.Informational,
                msg: magpieToggle.IsOn
                    ? "Magpie 智能联动已开启：启动游戏时将按高度自动切换缩放模式（请确认已关闭宿主原生 Magpie 联动）"
                    : "Magpie 智能联动已关闭");
        };
        magpieConfigBtn.Click += async (_, _) =>
        {
            if (parentDialog is not null)
            {
                parentDialog.Hide();
                await MagpieSettingsDialog.ShowAsync();
                await ShowSettingsDialogAsync();
            }
            else
            {
                await MagpieSettingsDialog.ShowAsync();
                RefreshMagpieState();
            }
        };

        var magpieControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        magpieControls.Children.Add(magpieConfigBtn);
        magpieControls.Children.Add(magpieToggle);
        root.Children.Add(CreateSettingCard("Magpie 分辨率智能联动", magpieDesc, magpieControls, compact));

        // 2) 音量规范化
        var volLevels = new[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };
        bool syncingVol = false;
        var volCombo = new ComboBox
        {
            Width = 86,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = volLevels.Select(p => $"{p}%").ToList(),
        };
        var volResetBtn = new Button
        {
            Content = "清空记录",
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(volResetBtn, "清空所有「已压过」标记，下次启动游戏时重新按设定档位压制一次");
        var volToggle = new ToggleSwitch
        {
            IsOn = Data.VolumeNormalizeEnabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };

        void RefreshVolState()
        {
            syncingVol = true;
            try
            {
                volToggle.IsOn = Data.VolumeNormalizeEnabled;
                int pct = (int)Math.Round(Math.Clamp(Data.VolumeNormalizeLevel, 0.1f, 1f) * 100);
                int idx = Array.IndexOf(volLevels, (pct / 10) * 10);
                volCombo.SelectedIndex = idx >= 0 ? idx : 2; // 默认 30%
            }
            finally { syncingVol = false; }
        }
        RefreshVolState();

        volCombo.SelectionChanged += (_, _) =>
        {
            if (syncingVol || volCombo.SelectedIndex < 0) return;
            int pct = volLevels[volCombo.SelectedIndex];
            Data.VolumeNormalizeLevel = pct / 100f;
            HostApi.Info(InfoBarSeverity.Informational, msg: $"规范化音量设为 {pct}%");
        };
        volResetBtn.Click += (_, _) =>
        {
            VolumeNormalizer.ResetRecords();
            HostApi.Info(InfoBarSeverity.Informational,
                msg: $"已清空音量规范化记录：下次启动游戏时会重新压到 {Data.VolumeNormalizeLevel * 100:0}%");
        };
        volToggle.Toggled += (_, _) =>
        {
            if (syncingVol) return;
            Data.VolumeNormalizeEnabled = volToggle.IsOn;
            HostApi.Info(InfoBarSeverity.Informational,
                msg: volToggle.IsOn
                    ? $"音量规范化已开启：新游戏首次启动时压到 {Data.VolumeNormalizeLevel * 100:0}%（每款仅压一次）"
                    : "音量规范化已关闭，恢复原生音量行为");
        };

        var volControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        volControls.Children.Add(volCombo);
        volControls.Children.Add(volResetBtn);
        volControls.Children.Add(volToggle);
        root.Children.Add(CreateSettingCard(
            "音量规范化（首次启动压低音量）",
            "新游戏首次启动时自动把 Windows 应用会话音量压到设定档位，压过一次后不再改动",
            volControls, compact));

        // 3) 启动守卫
        var guardMinutes = new[] { 5, 10, 15, 20, 30, 60 };
        bool syncingGuard = false;
        var guardCombo = new ComboBox
        {
            Width = 96,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = guardMinutes.Select(m => $"{m} 分钟").ToList(),
        };
        var guardToggle = new ToggleSwitch
        {
            IsOn = Data.LaunchGuardEnabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };

        void RefreshGuardState()
        {
            syncingGuard = true;
            try
            {
                guardToggle.IsOn = Data.LaunchGuardEnabled;
                int idx = Array.IndexOf(guardMinutes, Data.LaunchGuardThresholdMinutes);
                guardCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally { syncingGuard = false; }
        }
        RefreshGuardState();

        guardCombo.SelectionChanged += (_, _) =>
        {
            if (syncingGuard || guardCombo.SelectedIndex < 0) return;
            int m = guardMinutes[guardCombo.SelectedIndex];
            Data.LaunchGuardThresholdMinutes = m;
            HostApi.Info(InfoBarSeverity.Informational,
                msg: $"守卫阈值已设为 {m} 分钟：本轮真实游玩累计达到该时长才放行");
        };
        guardToggle.Toggled += (_, _) =>
        {
            if (syncingGuard) return;
            Data.LaunchGuardEnabled = guardToggle.IsOn;
            HostApi.Info(InfoBarSeverity.Informational,
                msg: guardToggle.IsOn
                    ? $"启动守卫已开启：短开未达 {Data.LaunchGuardThresholdMinutes} 分钟的新游戏不再顶到「最后游玩」最前"
                    : "启动守卫已关闭，恢复原生行为");
        };

        var guardControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        guardControls.Children.Add(guardCombo);
        guardControls.Children.Add(guardToggle);
        root.Children.Add(CreateSettingCard(
            "启动守卫（试玩不上前排）",
            "短开新游戏未达阈值即退出时，自动还原「上次游玩时间」，老游戏回访不受影响",
            guardControls, compact));

        // ==================== 二、数据源与账号（仅默认版显示） ====================
#if !LIBRARYPLUS_PERSONAL
        root.Children.Add(CreateSectionTitle("数据源与账号"));

        var nextMoeDesc = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
        };
        var nextMoeBtn = new Button { VerticalAlignment = VerticalAlignment.Center };

        void RefreshNextMoeState()
        {
            bool loggedIn = NextMoeSession.Instance.IsLoggedIn;
            nextMoeDesc.Text = loggedIn
                ? "已授权 NextMoe 访问令牌（存本地加密文件），搜刮与角色中文名补全可用"
                : "kungal 匿名接口已停用，搜刮走 NextMoe 开放 API，需先授权一次个人账号";
            nextMoeBtn.Content = loggedIn ? "退出登录" : "登录账号";
        }
        RefreshNextMoeState();

        nextMoeBtn.Click += async (_, _) =>
        {
            if (NextMoeSession.Instance.IsLoggedIn)
            {
                NextMoeSession.Instance.SignOut();
                RefreshNextMoeState();
                HostApi.Info(InfoBarSeverity.Informational, title: "已退出 NextMoe",
                    msg: "本地令牌已删除。重新登录前，搜刮与角色中文名补全都无法使用。");
                return;
            }
            nextMoeBtn.IsEnabled = false;
            try
            {
                bool ok = await NextMoeSession.Instance.SignInAsync();
                RefreshNextMoeState();
                if (ok)
                    HostApi.Info(InfoBarSeverity.Success, title: "登录成功",
                        msg: "已取得 NextMoe 访问令牌，搜刮恢复正常。");
                else
                    HostApi.Info(InfoBarSeverity.Error, title: "登录失败",
                        msg: "浏览器授权未完成或被拒绝，可打开当天日志查看具体原因。");
            }
            finally
            {
                nextMoeBtn.IsEnabled = true;
            }
        };
        root.Children.Add(CreateSettingCard("NextMoe 账号（搜刮数据源）", nextMoeDesc, nextMoeBtn, compact));
#endif

        // ==================== 三、数据备份与诊断 ====================
        root.Children.Add(CreateSectionTitle("数据备份与诊断"));

        var exportBtn = new Button { Content = "导出备份…", VerticalAlignment = VerticalAlignment.Center };
        var importBtn = new Button { Content = "导入恢复…", VerticalAlignment = VerticalAlignment.Center };

        exportBtn.Click += async (_, _) =>
        {
            try
            {
                string? path = await PluginDataIoHelper.ExportAsync();
                if (path is not null)
                    HostApi.Info(InfoBarSeverity.Informational, title: "导出完成",
                        msg: $"插件数据已备份到：{path}");
            }
            catch (Exception ex)
            {
                HostApi.Info(InfoBarSeverity.Error, title: "导出失败", msg: ex.Message);
            }
        };

        importBtn.Click += async (_, _) =>
        {
            PluginData? imported;
            try
            {
                imported = await PluginDataIoHelper.ImportAsync();
            }
            catch (InvalidOperationException ex)
            {
                HostApi.Info(InfoBarSeverity.Error, title: "导入失败",
                    msg: $"所选文件不是本插件的有效备份：{ex.Message}");
                return;
            }
            catch (Exception ex)
            {
                HostApi.Info(InfoBarSeverity.Error, title: "导入失败", msg: ex.Message);
                return;
            }
            if (imported is null) return;

            // 若当前在设置弹窗内，先收起父弹窗再弹确认框，避免 WinUI 3 双 ContentDialog 冲突
            parentDialog?.Hide();
            var confirm = new ContentDialog
            {
                XamlRoot = HostApi.GetMainWindow()?.Content.XamlRoot,
                Title = "导入插件数据",
                Content = new TextBlock
                {
                    Text = "将用备份整体覆盖当前全部插件数据（页面设置、手动分类、评分缓存、启动守卫、音量与 Magpie 配置）。覆盖后立即生效。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "覆盖",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            ReplaceData(imported);
            RefreshMagpieState();
            RefreshVolState();
            RefreshGuardState();
            HostApi.Info(InfoBarSeverity.Informational, title: "导入完成",
                msg: $"插件数据已替换并持久化：{PluginDataIoHelper.Describe(imported)}");
        };

        var backupControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        backupControls.Children.Add(exportBtn);
        backupControls.Children.Add(importBtn);
        root.Children.Add(CreateSettingCard(
            "插件数据导出 / 导入",
            "整体备份设置、手动分类、搜刮与评分缓存、Magpie 规则（防止卸载勾选删数据）",
            backupControls, compact));

        var logBtn = new Button { Content = "打开日志", VerticalAlignment = VerticalAlignment.Center };
        logBtn.Click += (_, _) => OpenHostDailyLog();
        root.Children.Add(CreateSettingCard(
            "宿主当天日志",
            "查看 PotatoVN 今天的运行日志（含搜刮、音量规范化与 Magpie 分辨率识别诊断记录）",
            logBtn, compact));

        return root;
    }

    internal static void OpenHostDailyLog()
    {
        try
        {
            string? logPath = HostServices.GetHostDailyLogPath();
            if (string.IsNullOrEmpty(logPath))
            {
                HostApi.Info(InfoBarSeverity.Warning,
                    msg: "当天日志不存在（宿主尚未写日志，或无法定位数据目录）");
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            HostApi.Info(InfoBarSeverity.Error, msg: $"打开日志失败：{ex.Message}");
        }
    }

    private static string BuildMagpieSummary()
    {
        if (string.IsNullOrWhiteSpace(Data.MagpieExePath))
            return "尚未配置 Magpie.exe 路径 · 点右侧「配置规则…」选择路径并绑定各分辨率档位的缩放模式";

        int total = Data.MagpieRules?.Count ?? 0;
        int configured = Data.MagpieRules?.Count(r => !string.IsNullOrEmpty(r.ScalingModeName)) ?? 0;
        int cached = Data.MagpieGameRecords?.Count ?? 0;
        string extras = (Data.MagpieAutoScale ? " · 自动发快捷键" : "") +
                        (Data.MagpieCloseOnExit ? " · 退出自动关" : "");
        return $"已绑定 {configured}/{total} 个分辨率档位 · 已缓存 {cached} 款游戏{extras}";
    }

    private static TextBlock CreateSectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Opacity = 0.85,
        Margin = new Thickness(2, 4, 0, -4),
    };

    private static Border CreateSettingCard(string title, string description, FrameworkElement rightContent, bool compact) =>
        CreateSettingCard(title, new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
        }, rightContent, compact);

    private static Border CreateSettingCard(string title, TextBlock descBlock, FrameworkElement rightContent, bool compact)
    {
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
        });
        left.Children.Add(descBlock);

        UIElement body;
        if (compact)
        {
            // 弹窗窄宽模式：上下两层，彻底避免右侧控件挤压标题说明
            rightContent.HorizontalAlignment = HorizontalAlignment.Right;
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(left);
            stack.Children.Add(rightContent);
            body = stack;
        }
        else
        {
            // 插件管理页宽屏模式：与宿主原生一致的左文右控布局
            var grid = new Grid { ColumnSpacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(left, 0);
            Grid.SetColumn(rightContent, 1);
            grid.Children.Add(left);
            grid.Children.Add(rightContent);
            body = grid;
        }

        return new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = GetThemeBrush("LayerFillColorDefaultBrush")
                         ?? new SolidColorBrush(Windows.UI.Color.FromArgb(14, 128, 128, 128)),
            BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush")
                          ?? new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
            Child = body,
        };
    }
}
