using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using GalgameManager.Models;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Xaml.Controls;

namespace PotatoVN.App.PluginBase;

/// <summary>
/// 反射调用宿主内部服务，补齐插件 API 未覆盖的游戏操作（保存/删除/搜刮信息）。
/// 宿主程序集 GalgameManager 不在插件的编译期引用内，因此全部通过 AppDomain 反射调用；
/// 宿主内部成员可能随版本变化，调用时需兼容实际签名。
/// </summary>
internal static class HostServices
{
    /// <summary>
    /// 宿主主程序集名：原版为 GalgameManager；个人版主程序集是 PotatoVN.Personal（类型命名空间仍为 GalgameManager.*，
    /// 故只替换程序集定位，类型名/服务名不变）。各处反射查找宿主程序集一律走这里，不再硬编码。
    /// </summary>
    internal static string HostAssemblyName
    {
#if LIBRARYPLUS_PERSONAL
        get => "PotatoVN.Personal";
#else
        get => "GalgameManager";
#endif
    }

    private const string ServiceTypeName = "GalgameManager.Services.GalgameCollectionService";
    private const string ServiceInterfaceName = "GalgameManager.Contracts.Services.IGalgameCollectionService";
    private const string PvnExceptionTypeName = "GalgameManager.Models.PvnException";

    private static object? _service;
    private static MethodInfo? _saveGame, _removeGame, _parseInfo;

    private static object Service => _service ??= CreateService();

    private static object CreateService()
    {
        Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == HostAssemblyName)
            ?? throw new InvalidOperationException("Host assembly not loaded");
        Type? appType = host.GetType("GalgameManager.App");
        Type? serviceType = host.GetType(ServiceTypeName);
        if (appType is null || serviceType is null)
            throw new InvalidOperationException("Host service type not found");

        // 注意：App.GetService<T>() 的泛型参数必须是 DI 容器注册的类型（宿主注册的是接口
        // IGalgameCollectionService，不是具体类）——传具体类会抛 "needs to be registered"。
        // 实例用接口解析；方法反射仍从具体类拿（运行时实例类型匹配，可正常 Invoke）。
        MethodInfo? getService = appType.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
        Type? serviceInterface = host.GetType(ServiceInterfaceName)
            ?? throw new InvalidOperationException("Host service interface not found");
        object? service = getService?.MakeGenericMethod(serviceInterface).Invoke(null, null)
            ?? throw new InvalidOperationException("Cannot resolve host service");
        _saveGame = serviceType.GetMethod("SaveGalgameAsync");
        _removeGame = serviceType.GetMethod("RemoveGalgame");
        _parseInfo = serviceType.GetMethod("ParseGalInfoAsync");
        return service;
    }

    /// <summary>持久化游戏改动（如修改游玩状态后调用）</summary>
    public static async Task SaveGameAsync(Galgame game)
    {
        MethodInfo? m = _saveGame ?? ServiceType().GetMethod("SaveGalgameAsync");
        await (Task)m.Invoke(Service, new object[] { game })!;
    }

    /// <summary>从游戏库删除游戏（不删除磁盘文件）</summary>
    public static async Task RemoveGameAsync(Galgame game)
    {
        MethodInfo? m = _removeGame ?? ServiceType().GetMethod("RemoveGalgame");
        await (Task)m.Invoke(Service, new object[] { game, false })!;
    }

    /// <summary>搜刮游戏信息（使用游戏当前的 RssType，不弹出确认框）</summary>
    public static async Task ParseGalInfoAsync(Galgame game)
    {
        MethodInfo? m = _parseInfo ?? ServiceType().GetMethod("ParseGalInfoAsync");
        // GameParseType 枚举位于宿主程序集，通过 Enum.ToObject 反射构造 All（int.MaxValue）
        object parseType = Enum.ToObject(
            ServiceType().Assembly.GetType("GalgameManager.Enums.GameParseType")!, GameParseTypeAll);
        await (Task)m.Invoke(Service, new object[] { game, GalgameManager.Enums.RssType.None, false, parseType })!;
    }

    /// <summary>
    /// 清除宿主「上次运行崩溃」的已知历史残留（KeyValues.LastError）。
    /// 宿主 App_UnhandledException 把未处理异常累加存进 lastError 且从不清理，
    /// 导致每次从托盘恢复窗口都弹"上次运行崩溃了"（内容是历史旧崩溃）。
    /// 仅当 lastError 包含已知的历史残留特征（热重载缺陷的 GalgamePrefab cast、
    /// 旧版 DispatcherQueue 崩溃）时才清除——避免无差别清掉未来真实的崩溃报告
    ///（宿主崩溃→写入→自动重启→插件初始化清除 的链条会掩盖新崩溃）。失败时静默。
    /// </summary>
    public static void ClearLastError()
    {
        try
        {
            Plugin.HostApi.InvokeOnMainThread(() =>
            {
                try
                {
                    Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
                    if (host is null) return;
                    Type? appType = host.GetType("GalgameManager.App");
                    Type? settingsService = host.GetType("GalgameManager.Contracts.Services.ILocalSettingsService");
                    if (appType is null || settingsService is null) return;

                    MethodInfo? getService = appType.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
                    object? svc = getService?.MakeGenericMethod(settingsService).Invoke(null, null);
                    if (svc is null) return;

                    MethodInfo? read = settingsService.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "ReadSettingAsync" && m.IsGenericMethodDefinition)
                        ?.MakeGenericMethod(typeof(string));
                    MethodInfo? save = settingsService.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(m => m.Name == "SaveSettingAsync" && m.IsGenericMethodDefinition)
                        ?.MakeGenericMethod(typeof(string));
                    if (read is null || save is null) return;

                    // 反射 Invoke 必须传全部参数（默认值不自动应用）：
                    // ReadSettingAsync<T>(key, isLarge=false, converters=null, typeNameHandling=false)
                    var readTask = (Task<string?>)read.Invoke(svc,
                        new object[] { "lastError", false, null, false })!;
                    string? error = readTask.GetAwaiter().GetResult();
                    Plugin.HostApi.Log(InfoBarSeverity.Informational, $"ClearLastError: read='{error?[..Math.Min(60, error.Length)]}'");

                    if (error is null) return;
                    // 已知的历史残留特征（均为宿主缺陷产生的噪音，非插件真实 bug）：
                    // 1) 热重载 GalgamePrefab cast 错误（新旧 PluginLoadContext 双加载）
                    // 2) 旧版 DispatcherQueue 崩溃（宿主旧 WinUI 无该 API）
                    // 3) XamlParseException（点×进托盘=AppInstance.Restart 重启，新进程删热重载目录后，
                    //    任务栏旧实例激活加载插件 XAML 资源失效——宿主多进程竞态）
                    if (!error.Contains("GalgamePrefab cannot be cast", StringComparison.Ordinal)
                        && !error.Contains("get_DispatcherQueue", StringComparison.Ordinal)
                        && !error.Contains("XamlParseException", StringComparison.Ordinal))
                        return; // 非已知噪音 → 保留，让宿主正常提示

                    // SaveSettingAsync<T>(key, value, isLarge=false, triggerEventWhenNull=false, converters=null, typeNameHandling=false)
                    _ = save.Invoke(svc,
                        new object[] { "lastError", (string?)null, false, false, null, false });
                    Plugin.HostApi.Log(InfoBarSeverity.Informational, "ClearLastError: cleared");
                }
                catch (Exception ex)
                {
                    // 记录失败原因（便于排查），不影响插件功能
                    Plugin.HostApi.Log(InfoBarSeverity.Warning, $"ClearLastError failed: {ex.Message}");
                }
            });
        }
        catch
        {
            LogHostReflectionFailure();
        }
    }

    /// <summary>
    /// 反射读取宿主 Bangumi OAuth token（BgmAccount.BangumiAccessToken，设置键 bangumiAccount）。
    /// 用于插件调 Bangumi API 拉 tag 投票数据（匿名 API 对部分条目 404，登录后才全量可见）。
    /// 未登录/读取失败返回 null，调用方跳过 Bangumi 采集（不影响 kungal 功能）。
    /// </summary>
    public static async Task<string?> GetBgmTokenAsync()
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            if (host is null) return null;
            Type? appType = host.GetType("GalgameManager.App");
            Type? settingsService = host.GetType("GalgameManager.Contracts.Services.ILocalSettingsService");
            Type? bgmAccount = host.GetType("GalgameManager.Models.BgmAccount");
            if (appType is null || settingsService is null || bgmAccount is null) return null;

            MethodInfo? getService = appType.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
            object? svc = getService?.MakeGenericMethod(settingsService).Invoke(null, null);
            if (svc is null) return null;

            MethodInfo? read = settingsService.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "ReadSettingAsync" && m.IsGenericMethodDefinition)
                ?.MakeGenericMethod(bgmAccount);
            if (read is null) return null;
            // ReadSettingAsync<T>(key, isLarge=false, converters=null, typeNameHandling=false)
            var task = (Task)read.Invoke(svc, new object[] { "bangumiAccount", false, null, false })!;
            await task.ConfigureAwait(false);
            object? account = task.GetType().GetProperty("Result")?.GetValue(task);
            if (account is null) return null;
            // BangumiAccessToken 是公开字段
            FieldInfo? tokenField = bgmAccount.GetField("BangumiAccessToken");
            string? token = tokenField?.GetValue(account) as string;
            return string.IsNullOrEmpty(token) ? null : token;
        }
        catch (Exception ex)
        {
            // 未登录不算失败（account 为 null 时上面就直接返回了），走到这里说明是真正的反射/读取异常
            LogHostReflectionFailure(ex);
            return null; // 未登录/反射失败 → 跳过 Bangumi 采集
        }
    }

    // ==================== 宿主后台任务（问宿主「游戏是否真的在跑」）====================
    //
    // 背景（2026-10-10 实测）：启动守卫原先靠「TotalPlayTime 滴答 + ProcessName 进程探测」判断
    // 游戏是否还在运行，但两者在本机都不可靠——ProcessName 默认是 null（该字段是用户手动指定的），
    // 于是进程探测恒为 false；而滴答是每分钟一次，宽限期只有 2 分钟，丢一次就误判「试玩结束」，
    // 导致用户明明玩了几十分钟却被还原 LastPlayTime（实测日志：观察后 2 分钟即还原，而游戏跑了 44 分钟）。
    //
    // 正确做法是**问宿主**：宿主为每次游玩创建一个 RecordPlayTimeTask 后台任务，
    // 它存在于 BgTaskService.GetBgTasks() 期间 = 宿主认定游戏正在运行；
    // 它被移除（并广播 BgTaskRemoved）= 宿主认定游戏已退出，此时才该结算。
    // 这比插件自己猜可靠得多，且 RecordPlayTimeTask 还公开了 CurrentPlayTime / StartTime 供直接取用。

    /// <summary>宿主 IBgTaskService 实例（反射 App.GetService 解析，失败返回 null）</summary>
    private static object? GetBgTaskService()
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            Type? appType = host?.GetType("GalgameManager.App");
            Type? svcInterface = host?.GetType("GalgameManager.Contracts.Services.IBgTaskService");
            if (appType is null || svcInterface is null) return null;
            MethodInfo? getService = appType.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
            return getService?.MakeGenericMethod(svcInterface).Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 宿主当前是否正在为该游戏记录游玩时长（= 游戏真的在运行）。
    /// 判据：BgTaskService.GetBgTasks() 里存在 Galgame 字段等于该游戏的 RecordPlayTimeTask。
    /// 拿不到宿主服务时返回 null（**未知**，调用方不得据此判定会话结束）。
    /// </summary>
    public static bool? IsHostRecordingPlayTime(Galgame game)
    {
        try
        {
            object? service = GetBgTaskService();
            if (service is null) return null;
            MethodInfo? getTasks = service.GetType().GetMethod("GetBgTasks");
            if (getTasks?.Invoke(service, null) is not System.Collections.IEnumerable tasks) return null;

            foreach (object? task in tasks)
            {
                if (task is null) continue;
                Type t = task.GetType();
                if (t.Name != "RecordPlayTimeTask") continue;
                // Galgame 是公开字段（宿主 RecordPlayTimeTask.Galgame）
                if (t.GetField("Galgame")?.GetValue(task) is Galgame g && g.Uuid == game.Uuid)
                    return true;
            }
            return false; // 服务可用、但没有该游戏的任务 → 宿主认为它没在跑
        }
        catch
        {
            LogHostReflectionFailure();
            return null;
        }
    }

    /// <summary>
    /// 取宿主为该游戏记录的**本次游玩分钟数**（RecordPlayTimeTask.CurrentPlayTime）。
    /// 拿不到返回 null。这是宿主自己的计数，比插件用 TotalPlayTime 增量推算更准。
    /// </summary>
    public static int? GetHostCurrentPlayMinutes(Galgame game)
    {
        try
        {
            object? service = GetBgTaskService();
            if (service is null) return null;
            MethodInfo? getTasks = service.GetType().GetMethod("GetBgTasks");
            if (getTasks?.Invoke(service, null) is not System.Collections.IEnumerable tasks) return null;

            foreach (object? task in tasks)
            {
                if (task is null) continue;
                Type t = task.GetType();
                if (t.Name != "RecordPlayTimeTask") continue;
                if (t.GetField("Galgame")?.GetValue(task) is Galgame g && g.Uuid == game.Uuid)
                {
                    object? v = t.GetProperty("CurrentPlayTime")?.GetValue(task);
                    return v is null ? null : Convert.ToInt32(v);
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 下载角色图片（反射宿主 GalgameManager.Helpers.DownloadHelper.DownloadAndSaveImageWithDiffThread，
    /// 保存到宿主数据目录 images 文件夹）。补齐角色的 PreviewImageUrl/ImageUrl 是内存字段
    /// （[JsonIgnore] 不持久化），下载成功后将本地路径写入 PreviewImagePath/ImagePath 随游戏保存。
    /// 失败保持默认图，静默（不影响批量）。
    /// </summary>
    public static async Task DownloadCharacterImagesAsync(GalgameCharacter character)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(character.PreviewImageUrl) &&
                string.IsNullOrWhiteSpace(character.ImageUrl))
                return;
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            Type? helper = host?.GetType("GalgameManager.Helpers.DownloadHelper");
            MethodInfo? m = helper?.GetMethod("DownloadAndSaveImageWithDiffThread",
                BindingFlags.Public | BindingFlags.Static);
            if (m is null) throw new MissingMethodException(helper?.FullName, "DownloadAndSaveImageWithDiffThread");
            // 新宿主增加了可选 timeout；反射调用仍必须按实际签名传齐参数。
            if (!string.IsNullOrWhiteSpace(character.PreviewImageUrl))
            {
                Task<string?> previewTask = DownloadImageAsync(m, character.PreviewImageUrl, $"{character.Name}_Preview");
                if (await previewTask is { } preview)
                    character.PreviewImagePath = preview;
            }
            if (!string.IsNullOrWhiteSpace(character.ImageUrl))
            {
                Task<string?> imageTask = DownloadImageAsync(m, character.ImageUrl, $"{character.Name}_Large");
                if (await imageTask is { } image)
                    character.ImagePath = image;
            }
        }
        catch (Exception ex)
        {
            // 图片下载失败保持默认图，不影响批量
            LogHostReflectionFailure(ex);
        }
    }

    private static Task<string?> DownloadImageAsync(MethodInfo method, string url, string fileName)
    {
        object?[] args = method.GetParameters().Length switch
        {
            6 => new object?[] { url, 0, fileName, null, null, null },
            7 => new object?[] { url, 0, fileName, null, null, null, null },
            _ => throw new TargetParameterCountException("Unsupported host image download signature")
        };
        return (Task<string?>)method.Invoke(null, args)!;
    }

    /// <summary>
    /// 反射失败的一次性告警（同一处只报一次，避免批量搜刮时刷屏）。
    /// 动机：这些反射点此前是静默 <c>catch { }</c>——宿主内部接口一旦改名/改签名，插件功能会悄悄失效
    /// （评分拉不到、列表不自动刷新、日志入口打不开、Bangumi tag 采集静默跳过）且日志里毫无痕迹。
    /// **只加日志，不改变任何行为**：调用方照旧返回默认值或继续走兜底路径。
    /// </summary>
    private static void LogHostReflectionFailure(Exception? ex = null, [CallerMemberName] string site = "unknown")
    {
        lock (LoggedReflectionFailures)
        {
            if (!LoggedReflectionFailures.Add(site)) return;
        }

        try
        {
            Plugin.HostApi?.Log(InfoBarSeverity.Warning,
                $"宿主接口反射失败: {site}()" +
                (ex is null ? "" : $"，{ex.GetType().Name}: {ex.Message}") +
                " —— 该功能会静默降级（通常是宿主内部接口改名/改签名，插件需要跟进）");
        }
        catch
        {
            // 日志本身失败不能影响主流程
        }
    }

    /// <summary>已经告警过的反射点（去重用）</summary>
    private static readonly System.Collections.Generic.HashSet<string> LoggedReflectionFailures = new();

    private static Type ServiceType() => Service.GetType();

    /// <summary>插件批量操作自行保存，不会触发宿主 GalgameMutated；单独通知当前扩展库页。</summary>
    private static event Action? LibraryChanged;

    // ==================== 「游戏被添加」事件的跨代订阅 ====================
    //
    // 宿主 v1.10.2.0 起事件模型换代（实测）：
    //   旧代（≤ v1.10.1.0）：GalgameAddedEvent(Action<Galgame>) 等四个独立事件
    //   新代（≥ v1.10.2.0）：合并为 GalgameMutated(EventHandler<GalgameMutationEventArgs>)，
    //                        旧事件名全部删除；按 Changes 位标志（Added/Metadata/...）区分变更类型
    // 按旧名订阅在新宿主上 GetEvent 返回 null → 静默失效（不抛异常、无日志），
    // 这正是「添加游戏后不自动采集评分」的根因。此处按代际二选一订阅。

    /// <summary>已注册的「游戏被添加」订阅（新代存委托用于退订，旧代存回调）</summary>
    private static Delegate? _addedSubscriberNewGen;
    private static Action<Galgame>? _addedSubscriberOldGen;

    /// <summary>
    /// 订阅「游戏被添加到库」事件（跨宿主代际）。
    /// 新宿主订阅 <c>GalgameMutated</c> 的 <c>Added</c> 位；新事件不存在时回退 <c>GalgameAddedEvent</c>。
    /// 宿主 <c>AddGameAsync</c> 的顺序是「解析（写好外部 id）→ 落盘 → 发事件」，
    /// 所以回调触发时 Bangumi/VNDB id 已经可用，适合立刻采集评分。
    /// </summary>
    public static void SubscribeGalgameAddedCrossGen(Action<Galgame> handler)
    {
        try
        {
            EventInfo? mutated = ServiceType().GetEvent("GalgameMutated");
            if (mutated is not null)
            {
                int addedFlag = ChangeKindFlag("Added");
                Type argsType = mutated.EventHandlerType!.GetGenericArguments()[0];

                // 泛型委托不支持协变，EventHandler<EventArgs> 传不进去——
                // 必须用 Delegate.CreateDelegate 按事件的精确签名构造
                var proxy = new MutationProxy(handler, addedFlag, argsType);
                Delegate del = Delegate.CreateDelegate(mutated.EventHandlerType, proxy,
                    typeof(MutationProxy).GetMethod(nameof(MutationProxy.Invoke))!);
                mutated.AddEventHandler(Service, del);
                _addedSubscriberNewGen = del;
                return;
            }

            EventInfo? legacy = ServiceType().GetEvent("GalgameAddedEvent");
            if (legacy is null)
            {
                LogHostReflectionFailure();
                return;
            }
            legacy.AddEventHandler(Service, handler);
            _addedSubscriberOldGen = handler;
        }
        catch
        {
            LogHostReflectionFailure();
        }
    }

    /// <summary>退订「游戏被添加」事件（按订阅时实际用的那一代退订）</summary>
    public static void UnsubscribeGalgameAddedCrossGen()
    {
        try
        {
            if (_addedSubscriberNewGen is not null)
            {
                ServiceType().GetEvent("GalgameMutated")?.RemoveEventHandler(Service, _addedSubscriberNewGen);
                _addedSubscriberNewGen = null;
            }
            if (_addedSubscriberOldGen is not null)
            {
                ServiceType().GetEvent("GalgameAddedEvent")?.RemoveEventHandler(Service, _addedSubscriberOldGen);
                _addedSubscriberOldGen = null;
            }
        }
        catch
        {
            LogHostReflectionFailure();
        }
    }

    /// <summary>新代事件的调用代理：反射解包 Game/Changes，命中指定位标志才回调</summary>
    private sealed class MutationProxy
    {
        private readonly Action<Galgame> _handler;
        private readonly int _wanted;
        private readonly PropertyInfo? _gameProp;
        private readonly PropertyInfo? _changesProp;

        public MutationProxy(Action<Galgame> handler, int wanted, Type argsType)
        {
            _handler = handler;
            _wanted = wanted;
            _gameProp = argsType.GetProperty("Game");
            _changesProp = argsType.GetProperty("Changes");
        }

        public void Invoke(object? sender, object args)
        {
            try
            {
                if (_gameProp?.GetValue(args) is not Galgame game) return;
                int changes = _changesProp?.GetValue(args) is { } c ? Convert.ToInt32(c) : 0;
                // 位标志过滤；取不到标志值（宿主改枚举名）时不过滤——宁可多回调，不能漏
                if (_wanted != 0 && (changes & _wanted) == 0) return;
                _handler(game);
            }
            catch
            {
                // 单个订阅者异常不能影响宿主的事件分发
            }
        }
    }

    /// <summary>宿主 GalgameChangeKind 的位标志值（取不到返回 0 = 不过滤）</summary>
    private static int ChangeKindFlag(string name)
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            Type? kind = host?.GetType("GalgameManager.Enums.GalgameChangeKind");
            return kind is null ? 0 : Convert.ToInt32(Enum.Parse(kind, name));
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>订阅宿主变更及插件批量完成通知，返回该页面专属的退订操作。</summary>
    public static Action SubscribeLibraryChanges(Action handler)
    {
        object? service = null;
        EventInfo? evt = null;
        Delegate? subscriber = null;
        LibraryChanged += handler;
        try
        {
            service = Service;
            evt = service.GetType().GetEvent("GalgameMutated");
            if (evt is not null)
            {
                int wanted = ChangeKindFlag("Added") | ChangeKindFlag("Metadata") |
                             ChangeKindFlag("SourceEntries") | ChangeKindFlag("Images") |
                             ChangeKindFlag("Characters") | ChangeKindFlag("PlayStatus");
                Type argsType = evt.EventHandlerType!.GetGenericArguments()[0];
                var proxy = new MutationProxy(_ => handler(), wanted, argsType);
                subscriber = Delegate.CreateDelegate(evt.EventHandlerType, proxy,
                    typeof(MutationProxy).GetMethod(nameof(MutationProxy.Invoke))!);
            }
            else
            {
                // 保留旧代宿主兼容，仅订阅旧事件，不再反射触发宿主的事件字段。
                evt = service.GetType().GetEvent("PhrasedEvent")
                    ?? throw new MissingMemberException(service.GetType().FullName, "GalgameMutated/PhrasedEvent");
                subscriber = handler;
            }
            evt.AddEventHandler(service, subscriber);
        }
        catch (Exception ex)
        {
            LogHostReflectionFailure(ex);
        }

        return () =>
        {
            LibraryChanged -= handler;
            try
            {
                if (subscriber is not null) evt?.RemoveEventHandler(service, subscriber);
            }
            catch (Exception ex)
            {
                LogHostReflectionFailure(ex);
            }
        };
    }

    /// <summary>只通知插件页面，避免把插件保存伪装成宿主的 Added/Parser 事件。</summary>
    public static void NotifyLibraryChanged()
    {
        if (LibraryChanged is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch
            {
                // 页面已销毁时不影响其它页面和批量结果。
            }
        }
    }

    /// <summary>宿主 GameParseType 枚举的 All 常量（int.MaxValue）</summary>
    private const int GameParseTypeAll = int.MaxValue;

    private static Action<GalgameManager.Models.Galgame>? _galAddedSubscriber;

    /// <summary>
    /// 订阅宿主 GalgameCollectionService.GalgameAddedEvent（新游戏入库时触发，签名 Action&lt;Galgame&gt;）。
    /// 启动守卫用它给后续新增的游戏补挂 GalPropertyChanged 监听。失败时静默。
    /// </summary>
    public static void SubscribeGalgameAdded(Action<GalgameManager.Models.Galgame> handler)
    {
        try
        {
            EventInfo? evt = ServiceType().GetEvent("GalgameAddedEvent");
            if (evt is null) return;
            evt.AddEventHandler(Service, handler);
            _galAddedSubscriber = handler;
        }
        catch
        {
            // 静默：新增游戏暂不被守卫观察，重启插件后恢复全覆盖
            LogHostReflectionFailure();
        }
    }

    /// <summary>退订宿主 GalgameAddedEvent</summary>
    public static void UnsubscribeGalgameAdded()
    {
        try
        {
            if (_galAddedSubscriber is null) return;
            EventInfo? evt = ServiceType().GetEvent("GalgameAddedEvent");
            evt?.RemoveEventHandler(Service, _galAddedSubscriber);
            _galAddedSubscriber = null;
        }
        catch
        {
            LogHostReflectionFailure();
        }
    }

    /// <summary>
    /// 宿主 LocalDataPath（反射 GalgameManager.Helpers.AppStoragePaths.LocalDataPath）。
    /// 插件本地文件（如 NextMoe OAuth 令牌加密文件）的存放基准目录；拿不到返回 null。
    /// </summary>
    public static string? GetHostLocalDataPath()
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            if (host is null) return null;
            Type? paths = host.GetType("GalgameManager.Helpers.AppStoragePaths");
            PropertyInfo? prop = paths?.GetProperty("LocalDataPath",
                BindingFlags.Public | BindingFlags.Static);
            return prop?.GetValue(null) as string;
        }
        catch
        {
            LogHostReflectionFailure();
            return null;
        }
    }

    /// <summary>
    /// 反射宿主 GalgameManager.Helpers.AppStoragePaths.LocalDataPath 拼当天主日志路径
    /// （宿主 Serilog 滚动日志：{LocalDataPath}\Logs\log{yyyyMMdd}.txt，Retained 7 天）。
    /// 用 AppStoragePaths 而非 FileHelper.AppDataPath：后者是 private set、需宿主先访问 FileService
    /// 才被赋值，插件只读反射可能拿到空串；AppStoragePaths.LocalDataPath 是 Lazy 自动计算，稳。
    /// 文件不存在返回 null（如当天尚无日志）。
    /// </summary>
    public static string? GetHostDailyLogPath()
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            if (host is null) return null;
            Type? paths = host.GetType("GalgameManager.Helpers.AppStoragePaths");
            PropertyInfo? prop = paths?.GetProperty("LocalDataPath",
                BindingFlags.Public | BindingFlags.Static);
            string? appData = prop?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(appData)) return null;
            string logPath = Path.Combine(appData, "Logs", $"log{DateTime.Now:yyyyMMdd}.txt");
            return File.Exists(logPath) ? logPath : null;
        }
        catch
        {
            LogHostReflectionFailure();
            return null; // 反射失败 → 调用方给提示
        }
    }

    /// <summary>
    /// 只读反射宿主原生 Magpie 设置（KeyValues: magpieTotalSwitch / magpiePath）。
    /// 用于在插件设置弹窗中自动预填 Magpie.exe 路径，并在宿主原生联动同时开启时提示用户防冲突。
    /// 失败静默返回 (false, null)。
    /// </summary>
    public static async Task<(bool NativeSwitchOn, string? NativePath)> GetHostMagpieSettingAsync()
    {
        try
        {
            Assembly? host = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == HostAssemblyName);
            if (host is null) return (false, null);
            Type? appType = host.GetType("GalgameManager.App");
            Type? settingsService = host.GetType("GalgameManager.Contracts.Services.ILocalSettingsService");
            if (appType is null || settingsService is null) return (false, null);

            MethodInfo? getService = appType.GetMethod("GetService", BindingFlags.Public | BindingFlags.Static);
            object? svc = getService?.MakeGenericMethod(settingsService).Invoke(null, null);
            if (svc is null) return (false, null);

            MethodInfo? readGeneric = settingsService.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "ReadSettingAsync" && m.IsGenericMethodDefinition);
            if (readGeneric is null) return (false, null);

            bool switchOn = false;
            try
            {
                var tBool = (Task<bool>)readGeneric.MakeGenericMethod(typeof(bool))
                    .Invoke(svc, new object?[] { "magpieTotalSwitch", false, null, false })!;
                switchOn = await tBool.ConfigureAwait(false);
            }
            catch { /* 宿主版本无该键则视作关闭 */ }

            string? path = null;
            try
            {
                var tStr = (Task<string?>)readGeneric.MakeGenericMethod(typeof(string))
                    .Invoke(svc, new object?[] { "magpiePath", false, null, false })!;
                path = await tStr.ConfigureAwait(false);
            }
            catch { /* 同上 */ }

            return (switchOn, string.IsNullOrWhiteSpace(path) ? null : path);
        }
        catch
        {
            return (false, null);
        }
    }
}
