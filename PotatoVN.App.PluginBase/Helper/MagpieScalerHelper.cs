using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using GalgameManager.Models;
using GalgameManager.WinApp.Base.Models.Msgs;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.App.PluginBase.Models;

namespace PotatoVN.App.PluginBase.Helper;

/// <summary>
/// Magpie 分辨率智能联动核心调度器：
/// · 监听游戏启动（GalgamePlayedMessage 主通道 + LastPlayTime 兜底，与 VolumeNormalizer 同款双路去重）；
/// · 定位游戏真实进程与可见主窗口（支持 ProcessName / ExePath / 游戏目录内子进程兜底），
///   读取客户区分辨率并针对非 DPI-Aware 老游戏做 DPI 虚拟化还原；
/// · 按配置规则匹配目标缩放模式名称，精准修改 Magpie config.json 的 profiles[0].scalingMode 并安全切换单实例；
/// · 按游戏缓存上次测得分辨率实现二次启动零等待，同时在窗口稳定后后台复核；支持右键手动锁定或跳过。
/// </summary>
internal static class MagpieScalerHelper
{
    private const int PollIntervalMs = 400;
    private const int MaxPollAttempts = 65; // 65 × 400ms = 26s，覆盖慢启动/启动器游戏
    /// <summary>窗口尺寸需连续保持稳定的采样次数（5 次额外确认 ≈ 2.0s），防 RPG Maker / Unity 等引擎先以默认分辨率建窗再延迟 Resize</summary>
    private const int StableChecksRequired = 5;
    private const int MinWindowWidth = 320;
    private const int MinWindowHeight = 240;

    private static readonly object Lock = new();
    private static readonly SemaphoreSlim SwitchLock = new(1, 1);
    private static readonly HashSet<Guid> InFlight = new();
    private static readonly HashSet<Guid> Watched = new();
    private static readonly object MsgRecipient = new();

    private static bool _initialized;
    private static bool _msgHooked;
    private static Timer? _initRetry;
    private static int _retriesLeft;
    private const int MaxInitRetries = 100;

    /// <summary>读取到的 Magpie 配置快照（供设置弹窗、右键菜单与运行时切换共用）</summary>
    internal sealed class MagpieConfigSnapshot
    {
        public string? ConfigPath { get; init; }
        public bool IsPortable { get; init; }
        public List<string> ScalingModes { get; init; } = new();
        public int CurrentDefaultModeIndex { get; init; } = -1;
        public int ScaleShortcutCode { get; init; }
        public bool ShowNotifyIcon { get; init; }
        public string? Error { get; init; }
    }

    // ==================== 生命周期 ====================

    public static void Initialize()
    {
        lock (Lock)
        {
            if (_initialized) return;
            _initialized = true;
            _retriesLeft = MaxInitRetries;
            foreach (Galgame g in GetGamesSafe()) Watch(g);
            if (Watched.Count == 0)
                _initRetry = new Timer(_ => RetryInitTick(), null,
                    TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }
        HookMessages();
    }

    public static void Uninitialize()
    {
        if (_msgHooked)
        {
            try { WeakReferenceMessenger.Default.UnregisterAll(MsgRecipient); }
            catch { /* 已回收 */ }
            _msgHooked = false;
        }
        lock (Lock)
        {
            try { _initRetry?.Dispose(); } catch { /* 已释放 */ }
            _initRetry = null;
            Watched.Clear();
            InFlight.Clear();
            _initialized = false;
        }
    }

    /// <summary>新游戏入库时纳入属性观察</summary>
    public static void WatchNewGame(Galgame game)
    {
        try { lock (Lock) Watch(game); } catch { /* 事件回调不外抛 */ }
    }

    private static void RetryInitTick()
    {
        try
        {
            foreach (Galgame g in GetGamesSafe()) lock (Lock) Watch(g);
        }
        catch { /* 宿主服务未就绪 */ }

        lock (Lock)
        {
            if (Watched.Count == 0 && --_retriesLeft > 0) return;
            try { _initRetry?.Dispose(); } catch { }
            _initRetry = null;
        }
    }

    private static List<Galgame> GetGamesSafe()
    {
        try { return Plugin.HostApi.GetAllGames(); }
        catch { return new List<Galgame>(); }
    }

    private static void Watch(Galgame game)
    {
        if (!Watched.Add(game.Uuid)) return;
        game.GalPropertyChanged += OnGamePropertyChanged;
    }

    private static void OnGamePropertyChanged(Galgame game, string property, object? value)
    {
        if (!string.Equals(property, nameof(Galgame.LastPlayTime), StringComparison.Ordinal)) return;
        try { OnLaunchObserved(game); } catch { /* 不外抛 */ }
    }

    private static void HookMessages()
    {
        if (_msgHooked) return;
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostServices.HostAssemblyName);
            MethodInfo? getService = host?.GetType("GalgameManager.App")
                ?.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
            object? hostMessenger = getService?.MakeGenericMethod(typeof(IMessenger)).Invoke(null, null);
            if (!ReferenceEquals(hostMessenger, WeakReferenceMessenger.Default))
            {
                Log("Magpie 联动: 宿主与插件 Messenger 非同实例，主消息钩子不可用（退回属性观察兜底）");
                return;
            }
            WeakReferenceMessenger.Default.Register<GalgamePlayedMessage>(MsgRecipient,
                (_, m) => OnGamePlayed(m.Value));
            WeakReferenceMessenger.Default.Register<GalgameStoppedMessage>(MsgRecipient,
                (_, m) => OnGameStopped(m.Value));
            _msgHooked = true;
        }
        catch (Exception ex)
        {
            Log($"Magpie 联动: 消息钩子挂载失败: {ex.Message}");
        }
    }

    private static void OnGamePlayed(Galgame? game)
    {
        if (game is null) return;
        try { OnLaunchObserved(game); } catch { }
    }

    private static void OnGameStopped(Galgame? game)
    {
        if (game is null) return;
        if (!_initialized || !Plugin.Data.MagpieAutoEnabled || !Plugin.Data.MagpieCloseOnExit) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // 延迟片刻确认宿主没有其他正在记录游玩的任务（避免多开游戏误关 Magpie）
                await Task.Delay(800);
                if (!Plugin.Data.MagpieCloseOnExit) return;
                await SwitchLock.WaitAsync();
                try
                {
                    if (HasOtherRunningGame(game.Uuid, out Galgame? other))
                    {
                        Log($"Magpie 联动: 《{game.Name.Value}》退出，但《{other?.Name.Value ?? "其他游戏"}》仍在运行，保持 Magpie 开启");
                        return;
                    }
                    var snap = ReadConfigSnapshot(Plugin.Data.MagpieExePath);
                    if (CloseRunningMagpieProcesses(snap.ShowNotifyIcon))
                        Log($"Magpie 联动: 《{game.Name.Value}》已退出且无其他运行中游戏，自动关闭 Magpie");
                }
                finally
                {
                    SwitchLock.Release();
                }
            }
            catch (Exception ex)
            {
                Log($"Magpie 联动: 退出自动关闭异常: {ex.Message}");
            }
        });
    }

    private static void OnLaunchObserved(Galgame game)
    {
        if (!_initialized || !Plugin.Data.MagpieAutoEnabled) return;
        if (DateTime.Now - game.LastPlayTime > TimeSpan.FromMinutes(2)) return;
        lock (Lock)
        {
            if (!InFlight.Add(game.Uuid)) return;
        }
        _ = Task.Run(() => ProcessLaunchAsync(game));
    }

    // ==================== 核心启动调度 ====================

    private static async Task ProcessLaunchAsync(Galgame game)
    {
        try
        {
            // 多开保护：如果 PotatoVN 中已有其他游戏正在游玩（或正在处理启动），保持当前 Magpie 不动，避免打断正在缩放的游戏
            if (HasOtherRunningGame(game.Uuid, out Galgame? runningOther))
            {
                Log($"Magpie 联动: 检测到《{runningOther?.Name.Value ?? "其他游戏"}》正在运行，多开游戏《{game.Name.Value}》跳过 Magpie 切换");
                return;
            }

            string exePath = Plugin.Data.MagpieExePath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                Info("Magpie 联动：未配置有效的 Magpie.exe 路径，请在「更多 → Magpie 智能联动…」中设置");
                return;
            }

            string uuid = game.Uuid.ToString();
            MagpieGameRecord? record = GetRecord(game.Uuid);

            // 1) 手动锁定优先
            if (!string.IsNullOrEmpty(record?.ManualMode))
            {
                if (record.ManualMode == MagpieResolutionRule.ModeSkip)
                {
                    Log($"Magpie 联动: 《{game.Name.Value}》已手动设为不联动，跳过");
                    return;
                }

                bool ok = await EnsureMagpieModeAsync(exePath, record.ManualMode);
                if (ok)
                {
                    Info($"Magpie 联动：《{game.Name.Value}》已按手动锁定切换为 [{record.ManualMode}]");
                    if (Plugin.Data.MagpieAutoScale)
                    {
                        var detected = await TryDetectGameWindowAsync(game);
                        if (detected is not null)
                            await TryTriggerMagpieScaleAsync(exePath, detected.Value.Hwnd);
                    }
                }
                return;
            }

            // 2) 零等待预热：如果上次有缓存分辨率，立即按当前规则算出目标模式先拉起
            string? preLaunchedMode = null;
            if (record is { LastHeight: > 0 })
            {
                string? cachedTarget = MatchModeByHeight(record.LastHeight);
                if (!string.IsNullOrEmpty(cachedTarget) && cachedTarget != MagpieResolutionRule.ModeSkip)
                {
                    if (await EnsureMagpieModeAsync(exePath, cachedTarget))
                    {
                        preLaunchedMode = cachedTarget;
                        Log($"Magpie 联动: 《{game.Name.Value}》命中缓存 {record.LastWidth}×{record.LastHeight}，已预启动 [{cachedTarget}]");
                    }
                }
                else if (cachedTarget == MagpieResolutionRule.ModeSkip)
                {
                    preLaunchedMode = MagpieResolutionRule.ModeSkip;
                }
            }

            // 3) 探测真实游戏窗口分辨率（首次检测 + 缓存复核）
            DetectedWindow? win = await TryDetectGameWindowAsync(game);
            if (win is null)
            {
                if (preLaunchedMode is null)
                    Info($"Magpie 联动：未在超时内检测到《{game.Name.Value}》的主窗口（可右键游戏手动指定模式）");
                else if (preLaunchedMode != MagpieResolutionRule.ModeSkip)
                    Info($"Magpie 联动：《{game.Name.Value}》沿用缓存模式 [{preLaunchedMode}]");
                return;
            }

            int width = win.Value.LogicalWidth;
            int height = win.Value.LogicalHeight;
            string? targetMode = MatchModeByHeight(height);

            // 更新缓存记录
            SaveDetectedRecord(uuid, width, height, targetMode ?? "");

            if (string.IsNullOrEmpty(targetMode))
            {
                Info($"Magpie 联动：检测到《{game.Name.Value}》{width}×{height}，但对应档位尚未绑定缩放模式");
                return;
            }

            if (targetMode == MagpieResolutionRule.ModeSkip)
            {
                Info($"Magpie 联动：检测到《{game.Name.Value}》{width}×{height} → 按规则跳过 Magpie");
                return;
            }

            // 若与预启动一致则无需重复切档；不一致或未预启动则立刻切档
            bool ready = string.Equals(preLaunchedMode, targetMode, StringComparison.Ordinal);
            if (!ready)
                ready = await EnsureMagpieModeAsync(exePath, targetMode);

            if (ready)
            {
                Info($"Magpie 联动：《{game.Name.Value}》{width}×{height} → 已就绪 [{targetMode}]");
                if (Plugin.Data.MagpieAutoScale)
                    await TryTriggerMagpieScaleAsync(exePath, win.Value.Hwnd);
            }
        }
        catch (Exception ex)
        {
            Log($"Magpie 联动: 处理《{game.Name.Value}》异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (Lock) InFlight.Remove(game.Uuid);
        }
    }

    /// <summary>检查是否已有其他游戏正在运行（宿主 RecordPlayTimeTask 或插件并发启动中），用于多开保护与退出保留</summary>
    private static bool HasOtherRunningGame(Guid excludeUuid, out Galgame? otherGame)
    {
        otherGame = null;
        lock (Lock)
        {
            foreach (Guid id in InFlight)
            {
                if (id != excludeUuid)
                    return true;
            }
        }
        foreach (Galgame g in GetGamesSafe())
        {
            if (g.Uuid == excludeUuid) continue;
            if (HostServices.IsHostRecordingPlayTime(g) == true)
            {
                otherGame = g;
                return true;
            }
        }
        return false;
    }

    /// <summary>按当前规则列表顺序匹配目标高度对应的缩放模式名（兼容 4:3 与 16:9）</summary>
    internal static string? MatchModeByHeight(int height)
    {
        List<MagpieResolutionRule> rules = Plugin.Data.MagpieRules;
        if (rules is null || rules.Count == 0) return null;
        foreach (MagpieResolutionRule rule in rules)
        {
            if (rule.Matches(height))
                return rule.ScalingModeName;
        }
        return null;
    }

    // ==================== 缓存与手动覆盖 ====================

    internal static MagpieGameRecord? GetRecord(Guid uuid)
    {
        string key = uuid.ToString();
        lock (Lock)
        {
            return Plugin.Data.MagpieGameRecords.TryGetValue(key, out MagpieGameRecord? r) ? r : null;
        }
    }

    internal static void SetManualMode(Galgame game, string? manualMode)
    {
        string key = game.Uuid.ToString();
        lock (Lock)
        {
            var dict = new Dictionary<string, MagpieGameRecord>(Plugin.Data.MagpieGameRecords);
            if (!dict.TryGetValue(key, out MagpieGameRecord? existing))
                existing = new MagpieGameRecord();

            var updated = new MagpieGameRecord
            {
                LastWidth = existing.LastWidth,
                LastHeight = existing.LastHeight,
                DetectedMode = existing.DetectedMode,
                ManualMode = manualMode ?? "",
                UpdatedAt = DateTime.Now,
            };

            if (string.IsNullOrEmpty(updated.ManualMode) && updated.LastWidth <= 0)
                dict.Remove(key);
            else
                dict[key] = updated;

            Plugin.Data.MagpieGameRecords = dict;
        }
    }

    internal static void ClearRecord(Guid uuid)
    {
        string key = uuid.ToString();
        lock (Lock)
        {
            if (!Plugin.Data.MagpieGameRecords.ContainsKey(key)) return;
            var dict = new Dictionary<string, MagpieGameRecord>(Plugin.Data.MagpieGameRecords);
            dict.Remove(key);
            Plugin.Data.MagpieGameRecords = dict;
        }
    }

    internal static int ClearAllRecords()
    {
        lock (Lock)
        {
            int count = Plugin.Data.MagpieGameRecords.Count;
            if (count == 0) return 0;
            Plugin.Data.MagpieGameRecords = new Dictionary<string, MagpieGameRecord>();
            return count;
        }
    }

    private static void SaveDetectedRecord(string uuid, int width, int height, string detectedMode)
    {
        lock (Lock)
        {
            var dict = new Dictionary<string, MagpieGameRecord>(Plugin.Data.MagpieGameRecords);
            string manual = dict.TryGetValue(uuid, out MagpieGameRecord? old) ? old.ManualMode : "";
            dict[uuid] = new MagpieGameRecord
            {
                LastWidth = width,
                LastHeight = height,
                DetectedMode = detectedMode,
                ManualMode = manual,
                UpdatedAt = DateTime.Now,
            };
            Plugin.Data.MagpieGameRecords = dict;
        }
    }

    // ==================== Magpie 配置文件解析与切换 ====================

    /// <summary>定位 Magpie config.json（便携版优先，其次回退 %LOCALAPPDATA%\Magpie\config）</summary>
    internal static (string? ConfigPath, bool IsPortable) ResolveConfigPath(string? magpieExePath)
    {
        if (!string.IsNullOrWhiteSpace(magpieExePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(magpieExePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string portable = Path.Combine(dir, "config", "config.json");
                    if (File.Exists(portable))
                        return (portable, true);
                }
            }
            catch { /* 忽略非法路径 */ }
        }

        // 安装版回退：%LOCALAPPDATA%\Magpie\config\（兼容子版本目录如 v4 / v5）
        try
        {
            string localBase = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Magpie", "config");
            if (Directory.Exists(localBase))
            {
                var candidates = new List<string>();
                string direct = Path.Combine(localBase, "config.json");
                if (File.Exists(direct)) candidates.Add(direct);
                foreach (string sub in Directory.GetDirectories(localBase))
                {
                    string subCfg = Path.Combine(sub, "config.json");
                    if (File.Exists(subCfg)) candidates.Add(subCfg);
                }
                if (candidates.Count > 0)
                {
                    string newest = candidates
                        .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                        .First();
                    return (newest, false);
                }
            }
        }
        catch { /* 忽略权限异常 */ }

        return (null, false);
    }

    /// <summary>读取 Magpie 配置快照（缩放模式名称列表、当前默认模式索引、缩放快捷键编码）</summary>
    internal static MagpieConfigSnapshot ReadConfigSnapshot(string? magpieExePath)
    {
        (string? cfgPath, bool isPortable) = ResolveConfigPath(magpieExePath);
        if (string.IsNullOrEmpty(cfgPath))
        {
            return new MagpieConfigSnapshot
            {
                Error = "未找到 Magpie 的 config.json（请先手动运行一次 Magpie 以生成配置文件）",
            };
        }

        try
        {
            string json = File.ReadAllText(cfgPath, Encoding.UTF8);
            var docOpts = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
            JsonNode? root = JsonNode.Parse(json, documentOptions: docOpts);
            if (root is not JsonObject obj)
                return new MagpieConfigSnapshot { ConfigPath = cfgPath, IsPortable = isPortable, Error = "config.json 根节点格式无效" };

            var modes = new List<string>();
            if (obj["scalingModes"] is JsonArray modeArr)
            {
                foreach (JsonNode? item in modeArr)
                {
                    string? name = item?["name"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(name))
                        modes.Add(name!);
                }
            }

            int currentIdx = -1;
            if (obj["profiles"] is JsonArray profiles && profiles.Count > 0 &&
                profiles[0]?["scalingMode"] is JsonValue smVal && smVal.TryGetValue(out int idx))
            {
                currentIdx = idx;
            }

            int scaleShortcut = 0;
            if (obj["shortcuts"]?["scale"] is JsonValue scVal && scVal.TryGetValue(out int sc))
                scaleShortcut = sc;

            bool notifyIcon = false;
            if (obj["showNotifyIcon"] is JsonValue niVal && niVal.TryGetValue(out bool ni))
                notifyIcon = ni;

            return new MagpieConfigSnapshot
            {
                ConfigPath = cfgPath,
                IsPortable = isPortable,
                ScalingModes = modes,
                CurrentDefaultModeIndex = currentIdx,
                ScaleShortcutCode = scaleShortcut,
                ShowNotifyIcon = notifyIcon,
            };
        }
        catch (Exception ex)
        {
            return new MagpieConfigSnapshot
            {
                ConfigPath = cfgPath,
                IsPortable = isPortable,
                Error = $"解析 config.json 失败：{ex.Message}",
            };
        }
    }

    /// <summary>确保 Magpie 已以指定缩放模式运行（单实例安全切换）</summary>
    private static async Task<bool> EnsureMagpieModeAsync(string magpieExePath, string targetModeName)
    {
        await SwitchLock.WaitAsync();
        try
        {
            MagpieConfigSnapshot snap = ReadConfigSnapshot(magpieExePath);
            if (snap.Error is not null || string.IsNullOrEmpty(snap.ConfigPath))
            {
                Info($"Magpie 联动：{snap.Error ?? "无法读取 config.json"}");
                return false;
            }

            int targetIdx = FindModeIndex(snap.ScalingModes, targetModeName);
            if (targetIdx < 0)
            {
                Info($"Magpie 联动：缩放模式 [{targetModeName}] 在当前 Magpie 中不存在，请在设置中重新选择");
                return false;
            }

            // 检查是否已运行同路径且模式已对齐的 Magpie
            Process[] running = Process.GetProcessesByName("Magpie");
            try
            {
                bool sameExeRunning = running.Any(p => IsSameExecutable(p, magpieExePath));
                if (sameExeRunning && snap.CurrentDefaultModeIndex == targetIdx)
                {
                    Log($"Magpie 联动: Magpie 已运行且默认模式已为 [{targetModeName}] (#{targetIdx})，直接复用");
                    return true;
                }
            }
            finally
            {
                foreach (Process p in running) p.Dispose();
            }

            // 需要切换：先关闭运行中的 Magpie，等待其退出写回并释放单实例锁
            if (CloseRunningMagpieProcesses(snap.ShowNotifyIcon))
                await Task.Delay(300);

            // 重新读取再精准改写 profiles[0].scalingMode（确保保留刚才 Magpie 退出时保存的其他微调）
            if (!TryWriteDefaultScalingMode(snap.ConfigPath!, targetModeName, out string? err))
            {
                Info($"Magpie 联动：写入 Magpie 配置失败：{err}");
                return false;
            }

            // 拉起 Magpie（开启了系统托盘图标时传 -t 静默进托盘，否则启动后最小化避免挡住游戏）
            bool launched = await LaunchMagpieAsync(magpieExePath, snap.ShowNotifyIcon);
            if (!launched)
            {
                Info("Magpie 联动：启动 Magpie.exe 超时，请检查路径或管理员权限设置");
                return false;
            }

            Log($"Magpie 联动: 已切换到模式 [{targetModeName}] (#{targetIdx}) 并启动 Magpie (tray={snap.ShowNotifyIcon})");
            return true;
        }
        finally
        {
            SwitchLock.Release();
        }
    }

    private static int FindModeIndex(List<string> modes, string targetName)
    {
        for (int i = 0; i < modes.Count; i++)
        {
            if (string.Equals(modes[i], targetName, StringComparison.Ordinal))
                return i;
        }
        string trimmed = targetName.Trim();
        for (int i = 0; i < modes.Count; i++)
        {
            if (string.Equals(modes[i].Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>原地修改 Magpie config.json 的 profiles[0].scalingMode（原子写回，保留中文明文与其他全部配置）</summary>
    private static bool TryWriteDefaultScalingMode(string configPath, string targetModeName, out string? error)
    {
        error = null;
        try
        {
            string json = File.ReadAllText(configPath, Encoding.UTF8);
            var docOpts = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
            JsonNode? root = JsonNode.Parse(json, documentOptions: docOpts);
            if (root is not JsonObject obj)
            {
                error = "根节点不是 JSON 对象";
                return false;
            }

            var modes = new List<string>();
            if (obj["scalingModes"] is JsonArray modeArr)
            {
                foreach (JsonNode? item in modeArr)
                    modes.Add(item?["name"]?.GetValue<string>() ?? "");
            }

            int idx = FindModeIndex(modes, targetModeName);
            if (idx < 0)
            {
                error = $"未找到模式 [{targetModeName}]";
                return false;
            }

            if (obj["profiles"] is not JsonArray profiles || profiles.Count == 0 || profiles[0] is not JsonObject defProfile)
            {
                error = "config.json 缺少默认 profiles[0] 节点";
                return false;
            }

            defProfile["scalingMode"] = idx;

            var writeOpts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 保留中文模式名明文
            };
            string output = obj.ToJsonString(writeOpts);

            string tmp = configPath + ".pvn_tmp";
            File.WriteAllText(tmp, output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, configPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 关闭当前运行的所有 Magpie 进程，返回之前是否有进程在跑。
    /// 注意：当 Magpie 开启 showNotifyIcon（托盘常驻）时，发 WM_CLOSE 只会缩回托盘而不会退出进程，
    /// 因此托盘模式下不再干等 2.5 秒超时，短暂等待后直接结束进程释放单实例 Mutex（Magpie 修改设置会即时落盘）。
    /// </summary>
    private static bool CloseRunningMagpieProcesses(bool showNotifyIcon)
    {
        Process[] procs = Process.GetProcessesByName("Magpie");
        if (procs.Length == 0) return false;

        try
        {
            if (!showNotifyIcon)
            {
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.HasExited) continue;
                        if (!p.CloseMainWindow())
                            SendCloseToProcessWindows((uint)p.Id);
                    }
                    catch { /* 忽略已退出或无权限 */ }
                }

                // 非托盘模式等待最多 2 秒优雅退出
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2000)
                {
                    if (procs.All(p => { try { return p.HasExited; } catch { return true; } }))
                        return true;
                    Thread.Sleep(100);
                }
            }

            // 托盘模式或优雅关闭超时：直接结束进程释放单实例 Mutex
            foreach (Process p in procs)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                }
                catch { /* 忽略 */ }
            }
            return true;
        }
        finally
        {
            foreach (Process p in procs) p.Dispose();
        }
    }

    private static async Task<bool> LaunchMagpieAsync(string magpieExePath, bool startInTray)
    {
        var psi = new ProcessStartInfo(magpieExePath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(magpieExePath) ?? "",
            // 开启系统托盘时传 -t（Magpie 官方托盘静默启动参数），完全不弹出主窗口
            Arguments = startInTray ? "-t" : "",
        };
        Process.Start(psi);

        const int intervalMs = 200;
        const int maxWaitMs = 5000;
        for (int waited = 0; waited < maxWaitMs; waited += intervalMs)
        {
            await Task.Delay(intervalMs);
            Process[] current = Process.GetProcessesByName("Magpie");
            uint foundPid = 0;
            if (current.Length > 0)
            {
                try { foundPid = (uint)current[0].Id; } catch { }
            }
            foreach (Process p in current) p.Dispose();

            if (foundPid != 0)
            {
                await Task.Delay(600); // 给 Magpie 初始化全局热键留一点缓冲
                // 未开启托盘图标时，顺手把弹出的主窗口最小化到任务栏，尽量不挡住游戏
                if (!startInTray)
                    MinimizeProcessWindows(foundPid);
                return true;
            }
        }
        return false;
    }

    private static void MinimizeProcessWindows(uint pid)
    {
        try
        {
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint wpid);
                if (wpid == pid && IsWindowVisible(hwnd))
                    ShowWindow(hwnd, SW_SHOWMINNOACTIVE);
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 静默 */ }
    }

    private static bool IsSameExecutable(Process p, string targetExePath)
    {
        try
        {
            string? path = p.MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return true; // 无法读取（例如提权运行）时按同进程处理
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(targetExePath), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    // ==================== 游戏窗口分辨率探测 ====================

    private readonly struct DetectedWindow
    {
        public IntPtr Hwnd { get; init; }
        public int RawWidth { get; init; }
        public int RawHeight { get; init; }
        public int LogicalWidth { get; init; }
        public int LogicalHeight { get; init; }
    }

    /// <summary>轮询定位游戏真实主窗口并等待客户区尺寸稳定（连续两次采样一致，覆盖慢启动与启动器场景）</summary>
    private static async Task<DetectedWindow?> TryDetectGameWindowAsync(Galgame game)
    {
        List<string> candidateNames = CandidateProcessNames(game);
        string? gameDir = SafeLocalPath(game);
        if (candidateNames.Count == 0 && string.IsNullOrWhiteSpace(gameDir))
            return null;

        DetectedWindow? prev = null;
        int stableCount = 0;
        for (int attempt = 0; attempt < MaxPollAttempts; attempt++)
        {
            if (!_initialized || !Plugin.Data.MagpieAutoEnabled) return null;

            HashSet<uint> pids = FindCandidatePids(candidateNames, gameDir, game.LastPlayTime);
            if (pids.Count > 0)
            {
                DetectedWindow? cur = FindLargestClientWindow(pids);
                if (cur is not null)
                {
                    if (prev is not null &&
                        prev.Value.Hwnd == cur.Value.Hwnd &&
                        Math.Abs(prev.Value.LogicalWidth - cur.Value.LogicalWidth) <= 2 &&
                        Math.Abs(prev.Value.LogicalHeight - cur.Value.LogicalHeight) <= 2)
                    {
                        stableCount++;
                        if (stableCount >= StableChecksRequired)
                        {
                            Log($"Magpie 联动: 探测《{game.Name.Value}》稳定窗口 raw={cur.Value.RawWidth}×{cur.Value.RawHeight} logical={cur.Value.LogicalWidth}×{cur.Value.LogicalHeight}");
                            return cur;
                        }
                    }
                    else
                    {
                        // 首次抓到窗口或发生引擎 Resize：重置稳定计数，重新观察约 2 秒
                        prev = cur;
                        stableCount = 0;
                    }
                }
            }

            await Task.Delay(PollIntervalMs);
        }

        // 超时前若至少采到一次有效窗口，直接返回最后一次采样值
        if (prev is not null)
            Log($"Magpie 联动: 探测《{game.Name.Value}》取末次采样 logical={prev.Value.LogicalWidth}×{prev.Value.LogicalHeight}");
        return prev;
    }

    private static string? SafeLocalPath(Galgame game)
    {
        try { return game.LocalPath; } catch { return null; }
    }

    private static List<string> CandidateProcessNames(Galgame game)
    {
        var list = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(game.ProcessName))
                list.Add(game.ProcessName!);
            else if (!string.IsNullOrWhiteSpace(game.ExePath))
            {
                string? exe = Path.GetFileNameWithoutExtension(game.ExePath);
                if (!string.IsNullOrWhiteSpace(exe)) list.Add(exe!);
            }
        }
        catch { }
        return list;
    }

    private static HashSet<uint> FindCandidatePids(
        IReadOnlyCollection<string> processNames, string? gameDir, DateTime launchTime)
    {
        var pids = new HashSet<uint>();
        Process[] all = Process.GetProcesses();
        try
        {
            foreach (Process p in all)
            {
                try
                {
                    if (p.Id <= 4) continue;
                    bool nameHit = processNames.Any(n =>
                        string.Equals(n, p.ProcessName, StringComparison.OrdinalIgnoreCase));
                    if (nameHit)
                    {
                        pids.Add((uint)p.Id);
                        continue;
                    }

                    // 目录兜底：exe 路径位于游戏目录内且启动晚于本次启动（覆盖 bat/LE 转区/启动器场景）
                    if (!string.IsNullOrWhiteSpace(gameDir))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        if (exe is null || !IsPathInside(exe, gameDir!)) continue;
                        DateTime? start = null;
                        try { start = p.StartTime; } catch { }
                        if (start.HasValue && start.Value >= launchTime.AddSeconds(-30))
                            pids.Add((uint)p.Id);
                    }
                }
                catch { /* 跳过无权限/已退出进程 */ }
            }
        }
        finally
        {
            foreach (Process p in all) p.Dispose();
        }
        return pids;
    }

    private static bool IsPathInside(string child, string dir)
    {
        try
        {
            string d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string c = Path.GetFullPath(child);
            return c.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static DetectedWindow? FindLargestClientWindow(HashSet<uint> targetPids)
    {
        DetectedWindow? best = null;
        long bestArea = 0;

        EnumWindows((hwnd, _) =>
        {
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (!targetPids.Contains(pid)) return true;
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

                // 排除工具浮窗
                long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

                if (!GetClientRect(hwnd, out RECT rect)) return true;
                int rawW = rect.Right - rect.Left;
                int rawH = rect.Bottom - rect.Top;
                if (rawW < MinWindowWidth || rawH < MinWindowHeight) return true;

                (int logicalW, int logicalH) = NormalizeDpiSize(hwnd, rawW, rawH);
                long area = (long)logicalW * logicalH;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = new DetectedWindow
                    {
                        Hwnd = hwnd,
                        RawWidth = rawW,
                        RawHeight = rawH,
                        LogicalWidth = logicalW,
                        LogicalHeight = logicalH,
                    };
                }
            }
            catch { /* 单窗口异常不影响枚举 */ }
            return true;
        }, IntPtr.Zero);

        return best;
    }

    /// <summary>
    /// 还原非 DPI-Aware 老游戏的真实渲染分辨率：
    /// 宿主（Per-Monitor Aware）对 DPI Unaware 窗口调 GetClientRect 拿到的是被 DWM 放大后的物理像素；
    /// 按 windowDpi / monitorDpi 折算回游戏原始渲染像素（例如 4K 200% 屏下 800×600 游戏：1600×96/192 = 800）。
    /// </summary>
    private static (int Width, int Height) NormalizeDpiSize(IntPtr hwnd, int rawW, int rawH)
    {
        try
        {
            IntPtr ctx = GetWindowDpiAwarenessContext(hwnd);
            int awareness = GetAwarenessFromDpiAwarenessContext(ctx);
            if (awareness == DPI_AWARENESS_UNAWARE)
            {
                uint winDpi = GetDpiForWindow(hwnd);
                if (winDpi == 0) winDpi = 96;
                IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint monX, out uint monY) == 0 &&
                    monX > winDpi && monY > winDpi)
                {
                    int w = (int)Math.Round(rawW * (double)winDpi / monX);
                    int h = (int)Math.Round(rawH * (double)winDpi / monY);
                    if (w >= MinWindowWidth && h >= MinWindowHeight)
                        return (w, h);
                }
            }
        }
        catch { /* 旧系统缺 API 时退回原始尺寸 */ }
        return (rawW, rawH);
    }

    // ==================== 自动触发缩放快捷键（可选） ====================

    /// <summary>把 Magpie config.json 的 shortcuts.scale 编码格式化为人类可读文本（如 "Alt + Z"）</summary>
    internal static string FormatShortcut(int code)
    {
        if (code <= 0) return "未配置";
        var parts = new List<string>();
        if ((code & 0x0100) != 0) parts.Add("Win");
        if ((code & 0x0200) != 0) parts.Add("Ctrl");
        if ((code & 0x0400) != 0) parts.Add("Alt");
        if ((code & 0x0800) != 0) parts.Add("Shift");
        int vk = code & 0xFF;
        parts.Add(FormatVirtualKey(vk));
        return string.Join(" + ", parts);
    }

    private static string FormatVirtualKey(int vk)
    {
        if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
        if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x6F}";
        return $"VK_{vk:X2}";
    }

    private static async Task TryTriggerMagpieScaleAsync(string magpieExePath, IntPtr gameHwnd)
    {
        try
        {
            MagpieConfigSnapshot snap = ReadConfigSnapshot(magpieExePath);
            if (snap.ScaleShortcutCode <= 0) return;

            if (!FocusWindow(gameHwnd)) return;
            await Task.Delay(250);

            var keys = new List<ushort>();
            if ((snap.ScaleShortcutCode & 0x0100) != 0) keys.Add(0x5B); // VK_LWIN
            if ((snap.ScaleShortcutCode & 0x0200) != 0) keys.Add(0x11); // VK_CONTROL
            if ((snap.ScaleShortcutCode & 0x0400) != 0) keys.Add(0x12); // VK_MENU (Alt)
            if ((snap.ScaleShortcutCode & 0x0800) != 0) keys.Add(0x10); // VK_SHIFT
            ushort mainVk = (ushort)(snap.ScaleShortcutCode & 0xFF);
            if (mainVk == 0) return;
            keys.Add(mainVk);

            SendKeyChord(keys);
            Log($"Magpie 联动: 已自动发送缩放快捷键 [{FormatShortcut(snap.ScaleShortcutCode)}]");
        }
        catch (Exception ex)
        {
            Log($"Magpie 联动: 自动发送快捷键失败: {ex.Message}");
        }
    }

    private static bool FocusWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return false;
        uint curTid = GetCurrentThreadId();
        IntPtr fg = GetForegroundWindow();
        uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, IntPtr.Zero) : 0;
        bool attached = curTid != fgTid && fgTid != 0 && AttachThreadInput(curTid, fgTid, true);
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            return SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(curTid, fgTid, false);
        }
    }

    private static void SendKeyChord(List<ushort> vks)
    {
        var inputs = new INPUT[vks.Count * 2];
        int idx = 0;
        foreach (ushort vk in vks)
        {
            inputs[idx++] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = vk } },
            };
        }
        for (int i = vks.Count - 1; i >= 0; i--)
        {
            inputs[idx++] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KEYEVENTF_KEYUP } },
            };
        }
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendCloseToProcessWindows(uint pid)
    {
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint wpid);
            if (wpid == pid) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    private static void Info(string msg)
    {
        try { Plugin.HostApi.Info(InfoBarSeverity.Informational, msg: msg); } catch { }
    }

    private static void Log(string msg)
    {
        try { Plugin.HostApi.Log(InfoBarSeverity.Informational, msg); } catch { }
    }

    // ==================== Win32 P/Invoke ====================

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const int SW_SHOWMINNOACTIVE = 7;
    private const int SW_RESTORE = 9;
    private const uint WM_CLOSE = 0x0010;
    private const int DPI_AWARENESS_UNAWARE = 0;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        // 补足 MOUSEINPUT 大小（32 字节），避免 x64 下 Marshal.SizeOf<INPUT>() 小于 Win32 预期导致 SendInput 返回 0
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
