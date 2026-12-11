using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PotatoVN.App.PluginBase.Models;
using Windows.Storage.Pickers;

namespace PotatoVN.App.PluginBase.Helper;

/// <summary>
/// Magpie 分辨率智能联动配置弹窗（纯 C# 构建 WinUI 控件，避免插件 XAML 解析限制）：
/// · 支持自动带入宿主原生 Magpie 路径并检测原生开关冲突；
/// · 选完 Magpie.exe 后自动读取 config.json 中的缩放模式列表供下拉勾选；
/// · 默认预置 3 档，同时支持自由增删改宽度区间与行为开关。
/// </summary>
internal static class MagpieSettingsDialog
{
    private sealed class ModeOption
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private sealed class RuleRowEditor
    {
        public Border Container { get; init; } = null!;
        public TextBox NameBox { get; init; } = null!;
        public TextBox MinHeightBox { get; init; } = null!;
        public TextBox MaxHeightBox { get; init; } = null!;
        public ComboBox ModeCombo { get; init; } = null!;
    }

    public static async Task ShowAsync()
    {
        XamlRoot? xamlRoot = Plugin.HostApi.GetMainWindow()?.Content.XamlRoot;
        if (xamlRoot is null) return;

        // 读取宿主原生 Magpie 设置：自动预填路径 + 检测是否同时开启
        (bool nativeSwitchOn, string? nativePath) = await HostServices.GetHostMagpieSettingAsync();
        string initialPath = !string.IsNullOrWhiteSpace(Plugin.Data.MagpieExePath)
            ? Plugin.Data.MagpieExePath
            : (nativePath ?? "");

        var rootPanel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 0, 14, 0), // 给右侧滚动条留呼吸间距，避免压住删除按钮
        };

        // 原生冲突提醒
        if (nativeSwitchOn)
        {
            var warnBorder = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 185, 0)),
                Child = new TextBlock
                {
                    Text = "提示：检测到 PotatoVN 原生「Magpie 联动」当前已开启。使用本插件的分辨率自适应联动时，建议先关闭原生开关以免冲突。",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
            };
            rootPanel.Children.Add(warnBorder);
        }

        // 总开关
        var enabledSwitch = new ToggleSwitch
        {
            Header = "启用 Magpie 分辨率智能联动",
            IsOn = Plugin.Data.MagpieAutoEnabled,
            OnContent = "已开启（多开时仅对首个游戏生效）",
            OffContent = "已关闭",
        };
        rootPanel.Children.Add(enabledSwitch);

        // Magpie.exe 路径选择行
        var pathBox = new TextBox
        {
            Header = "Magpie.exe 路径（支持便携版与安装版）",
            PlaceholderText = "请选择 Magpie.exe",
            Text = initialPath,
            MinWidth = 0,
        };
        var browseBtn = new Button
        {
            Content = "浏览…",
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 0),
        };
        var refreshBtn = new Button
        {
            Content = "刷新",
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 0),
        };
        ToolTipService.SetToolTip(refreshBtn, "重新读取 Magpie config.json 里的缩放模式列表");

        var pathRow = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pathBox, 0);
        Grid.SetColumn(browseBtn, 1);
        Grid.SetColumn(refreshBtn, 2);
        pathRow.Children.Add(pathBox);
        pathRow.Children.Add(browseBtn);
        pathRow.Children.Add(refreshBtn);
        rootPanel.Children.Add(pathRow);

        var statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.85,
        };
        rootPanel.Children.Add(statusText);

        // 规则列表区域
        var ruleHeaderRow = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        ruleHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ruleHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ruleHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ruleTitle = new TextBlock
        {
            Text = "分辨率档位规则（按客户区高度，最大高 0=不限）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var addRuleBtn = new Button { Content = "+ 添加", Margin = new Thickness(6, 0, 0, 0) };
        var resetRulesBtn = new Button { Content = "默认", Margin = new Thickness(6, 0, 0, 0) };
        ToolTipService.SetToolTip(addRuleBtn, "新增一条分辨率档位规则");
        ToolTipService.SetToolTip(resetRulesBtn, "恢复默认 3 档规则");
        Grid.SetColumn(ruleTitle, 0);
        Grid.SetColumn(addRuleBtn, 1);
        Grid.SetColumn(resetRulesBtn, 2);
        ruleHeaderRow.Children.Add(ruleTitle);
        ruleHeaderRow.Children.Add(addRuleBtn);
        ruleHeaderRow.Children.Add(resetRulesBtn);
        rootPanel.Children.Add(ruleHeaderRow);

        var rulesHost = new StackPanel { Spacing = 8 };
        rootPanel.Children.Add(rulesHost);

        // 行为开关
        var autoScaleCheck = new CheckBox
        {
            Content = "切换并拉起 Magpie 后自动聚焦游戏并发送缩放快捷键",
            IsChecked = Plugin.Data.MagpieAutoScale,
        };
        var closeOnExitCheck = new CheckBox
        {
            Content = "游戏退出后自动关闭 Magpie",
            IsChecked = Plugin.Data.MagpieCloseOnExit,
        };
        rootPanel.Children.Add(autoScaleCheck);
        rootPanel.Children.Add(closeOnExitCheck);

        // 缓存清理按钮
        int cachedCount = Plugin.Data.MagpieGameRecords.Count;
        var clearCacheBtn = new Button
        {
            Content = $"清空全部游戏分辨率检测缓存（当前 {cachedCount} 条）",
            IsEnabled = cachedCount > 0,
        };
        clearCacheBtn.Click += (_, _) =>
        {
            int n = MagpieScalerHelper.ClearAllRecords();
            clearCacheBtn.Content = "清空全部游戏分辨率检测缓存（当前 0 条）";
            clearCacheBtn.IsEnabled = false;
            Plugin.HostApi.Info(InfoBarSeverity.Informational, msg: $"已清空 {n} 条 Magpie 分辨率检测缓存");
        };
        rootPanel.Children.Add(clearCacheBtn);

        // 维护当前行与模式选项
        var editors = new List<RuleRowEditor>();
        List<string> currentModes = new();

        List<ModeOption> BuildModeOptions(string? selectedValue)
        {
            var opts = new List<ModeOption>
            {
                new() { Value = "", Label = "（未设置）" },
                new() { Value = MagpieResolutionRule.ModeSkip, Label = "不拉起 Magpie（跳过）" },
            };
            foreach (string m in currentModes)
                opts.Add(new ModeOption { Value = m, Label = m });

            if (!string.IsNullOrEmpty(selectedValue) &&
                selectedValue != MagpieResolutionRule.ModeSkip &&
                !opts.Any(o => string.Equals(o.Value, selectedValue, StringComparison.Ordinal)))
            {
                opts.Add(new ModeOption { Value = selectedValue, Label = $"[已失效] {selectedValue}" });
            }
            return opts;
        }

        void SelectMode(ComboBox combo, string value)
        {
            if (combo.ItemsSource is not List<ModeOption> opts) return;
            int idx = opts.FindIndex(o => string.Equals(o.Value, value, StringComparison.Ordinal));
            combo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        void AddRuleRow(MagpieResolutionRule rule)
        {
            // 双行卡片布局：第一行「档位名 + 高度区间 + 删除按钮」，第二行「缩放模式下拉框占满整行」
            // 这样在 ContentDialog 原生宽度（~490px）内既完全不拥挤、也能完整显示长模式名与删除按钮
            var topRow = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBox = new TextBox { Text = rule.Name, PlaceholderText = "档位名", MinWidth = 0 };
            var hLabel = new TextBlock { Text = "高", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, FontSize = 12 };
            var minBox = new TextBox { Text = rule.MinHeight.ToString(), PlaceholderText = "0", MinWidth = 0 };
            var tilde = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
            var maxBox = new TextBox { Text = rule.MaxHeight.ToString(), PlaceholderText = "0", MinWidth = 0 };
            var delBtn = new Button
            {
                Content = "×",
                Padding = new Thickness(0),
                Width = 32,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            ToolTipService.SetToolTip(delBtn, "删除此档位");

            topRow.Children.Add(Place(nameBox, 0));
            topRow.Children.Add(Place(hLabel, 1));
            topRow.Children.Add(Place(minBox, 2));
            topRow.Children.Add(Place(tilde, 3));
            topRow.Children.Add(Place(maxBox, 4));
            topRow.Children.Add(Place(delBtn, 5));

            var bottomRow = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var modeLabel = new TextBlock
            {
                Text = "缩放模式",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0.75,
            };
            var modeCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0,
                ItemsSource = BuildModeOptions(rule.ScalingModeName),
            };
            SelectMode(modeCombo, rule.ScalingModeName);
            bottomRow.Children.Add(Place(modeLabel, 0));
            bottomRow.Children.Add(Place(modeCombo, 1));

            var cardBody = new StackPanel { Spacing = 6 };
            cardBody.Children.Add(topRow);
            cardBody.Children.Add(bottomRow);

            var card = new Border
            {
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(14, 128, 128, 128)),
                Child = cardBody,
            };

            var editor = new RuleRowEditor
            {
                Container = card,
                NameBox = nameBox,
                MinHeightBox = minBox,
                MaxHeightBox = maxBox,
                ModeCombo = modeCombo,
            };
            delBtn.Click += (_, _) =>
            {
                editors.Remove(editor);
                rulesHost.Children.Remove(card);
            };

            editors.Add(editor);
            rulesHost.Children.Add(card);
        }

        void LoadMagpieConfig(string exePath)
        {
            MagpieScalerHelper.MagpieConfigSnapshot snap = MagpieScalerHelper.ReadConfigSnapshot(exePath);
            currentModes = snap.ScalingModes;

            if (snap.Error is not null)
            {
                statusText.Text = $"⚠ {snap.Error}";
                autoScaleCheck.Content = "切换并拉起 Magpie 后自动聚焦游戏并发送缩放快捷键";
            }
            else
            {
                string kind = snap.IsPortable ? "便携版配置" : "系统目录配置";
                string shortcut = MagpieScalerHelper.FormatShortcut(snap.ScaleShortcutCode);
                string tip = snap.ShowNotifyIcon
                    ? " · 已启用托盘静默启动 (-t)"
                    : "（提示：在 Magpie 设置中开启「在系统托盘上显示应用程序」后，可完全静默进托盘不弹窗）";
                statusText.Text = $"✓ 已识别{kind} · 共 {snap.ScalingModes.Count} 个缩放模式 · 快捷键 {shortcut}{tip}";
                autoScaleCheck.Content = $"切换并拉起 Magpie 后自动聚焦游戏并发送缩放快捷键（{shortcut}）";
            }

            // 刷新现有行下拉框并尽量保留原选择
            foreach (RuleRowEditor ed in editors)
            {
                string prev = (ed.ModeCombo.SelectedItem as ModeOption)?.Value ?? "";
                ed.ModeCombo.ItemsSource = BuildModeOptions(prev);
                SelectMode(ed.ModeCombo, prev);
            }
        }

        // 先加载一次当前配置，再渲染现有规则
        LoadMagpieConfig(initialPath);
        List<MagpieResolutionRule> initRules = Plugin.Data.MagpieRules is { Count: > 0 }
            ? Plugin.Data.MagpieRules
            : MagpieResolutionRule.CreateDefaults();
        foreach (MagpieResolutionRule r in initRules)
            AddRuleRow(r);

        refreshBtn.Click += (_, _) => LoadMagpieConfig(pathBox.Text.Trim());

        browseBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.ComputerFolder,
                    ViewMode = PickerViewMode.List,
                };
                picker.FileTypeFilter.Add(".exe");
                Microsoft.UI.Xaml.Window? win = Plugin.HostApi.GetMainWindow();
                if (win is null) return;
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(win));
                Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
                if (file is null) return;
                pathBox.Text = file.Path;
                LoadMagpieConfig(file.Path);
            }
            catch (Exception ex)
            {
                Plugin.HostApi.Info(InfoBarSeverity.Error, msg: $"选择文件失败：{ex.Message}");
            }
        };

        addRuleBtn.Click += (_, _) =>
        {
            AddRuleRow(new MagpieResolutionRule
            {
                Name = $"档位 {editors.Count + 1}",
                MinHeight = 0,
                MaxHeight = 0,
                ScalingModeName = "",
            });
        };

        resetRulesBtn.Click += (_, _) =>
        {
            editors.Clear();
            rulesHost.Children.Clear();
            foreach (MagpieResolutionRule r in MagpieResolutionRule.CreateDefaults())
                AddRuleRow(r);
        };

        // 保持 ContentDialog 原生默认尺寸（不改 MaxWidth），确保在旧版 WinUI 宿主中始终严格居中
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Magpie 分辨率智能联动设置",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = rootPanel,
            },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 校验并保存
        string savedPath = pathBox.Text.Trim();
        var newRules = new List<MagpieResolutionRule>();
        foreach (RuleRowEditor ed in editors)
        {
            int.TryParse(ed.MinHeightBox.Text.Trim(), out int minH);
            int.TryParse(ed.MaxHeightBox.Text.Trim(), out int maxH);
            string modeVal = (ed.ModeCombo.SelectedItem as ModeOption)?.Value ?? "";
            newRules.Add(new MagpieResolutionRule
            {
                Name = string.IsNullOrWhiteSpace(ed.NameBox.Text) ? $"档位 {newRules.Count + 1}" : ed.NameBox.Text.Trim(),
                MinHeight = Math.Max(0, minH),
                MaxHeight = Math.Max(0, maxH),
                ScalingModeName = modeVal,
            });
        }
        if (newRules.Count == 0)
            newRules = MagpieResolutionRule.CreateDefaults();

        Plugin.Data.MagpieExePath = savedPath;
        Plugin.Data.MagpieRules = newRules;
        Plugin.Data.MagpieAutoScale = autoScaleCheck.IsChecked == true;
        Plugin.Data.MagpieCloseOnExit = closeOnExitCheck.IsChecked == true;
        Plugin.Data.MagpieAutoEnabled = enabledSwitch.IsOn;

        int configured = newRules.Count(r => !string.IsNullOrEmpty(r.ScalingModeName));
        string state = enabledSwitch.IsOn ? "已开启" : "已关闭";
        Plugin.HostApi.Info(InfoBarSeverity.Informational,
            msg: $"Magpie 智能联动设置已保存（{state}，已配置 {configured}/{newRules.Count} 个分辨率档位）");
    }

    private static UIElement Place(UIElement el, int col)
    {
        Grid.SetColumn((FrameworkElement)el, col);
        return el;
    }
}
