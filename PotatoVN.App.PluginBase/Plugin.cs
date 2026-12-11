using System;
using System.Threading;
using System.Threading.Tasks;
using GalgameManager.Contracts.Phrase;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Contracts.PluginUi;
using GalgameManager.WinApp.Base.Models;
using PotatoVN.App.PluginBase.Helper;
using PotatoVN.App.PluginBase.Helper.Kungal;
using PotatoVN.App.PluginBase.Helper.NextMoe;
using PotatoVN.App.PluginBase.Models;

namespace PotatoVN.App.PluginBase
{
    // 个人版：原生 NextMoe 已替代插件搜刮 → 不向宿主注册 Kungal 数据源（不实现 IParserProvider）。
    // 内部 StaticPhraser / GetPhraser / 分类缓存仍保留（「计算评分」等后台逻辑与旧数据不受影响）。
    public partial class Plugin : IPlugin
#if !LIBRARYPLUS_PERSONAL
        , IParserProvider
#endif
        , IGalgamePageRightPanel
        , IPluginSetting
    {
        public static IPotatoVnApi HostApi { get; private set; } = null!;

        /// <summary>插件数据（SortPage 等无插件实例上下文的位置读取用）</summary>
        internal static PluginData Data { get; private set; } = new();

        /// <summary>插件元信息（静态副本，供 SidebarSelectionHelper 等无实例上下文的位置使用）</summary>
        internal static PluginInfo StaticInfo { get; } = new()
        {
            Id = new Guid("70ee3f8a-361a-450a-acff-5371e85808b4"),
            Name = "游戏库增强",
            Description = "扩展游戏库（多级排序/四维筛选/综合评分），并提供 Magpie 分辨率智能联动、首次启动音量规范化与试玩启动守卫。",
        };

        private IPotatoVnApi _hostApi = null!;        /// <summary>kungal 搜刮器静态实例（SortPage 等无插件实例上下文的位置使用；与宿主注册的是同一实例）</summary>
        internal static KungalPhraser StaticPhraser { get; } = new();

        // ===== 批量搜刮全局状态（页面销毁重建后恢复锁定与进度用） =====

        /// <summary>批量搜刮是否进行中（全局共享——页面导航销毁后新页面据此恢复锁定 UI）</summary>
        internal static bool IsBatchScraping;

        /// <summary>批量搜刮进度文本（"搜刮中 3/50：游戏名"），新页面恢复显示用</summary>
        internal static string BatchStatus = "";

        /// <summary>批量状态变化事件（页面订阅以实时更新进度；页面销毁后新页面构造时读取当前值恢复）。
        /// 用委托字段而非 event 关键字：SortPage 需从外部 Invoke（event 只能声明类内触发）</summary>
        internal static Action? BatchStatusChanged;

        /// <summary>kungal 搜刮器实例（插件页「更多搜刮」直接复用，配置改此实例）</summary>
        public KungalPhraser KungalPhraser => StaticPhraser;

        // ===== IParserProvider：向宿主注册 kungal 数据源（个人版不注册，接口与实现均保留） =====
        public IGalInfoPhraser GetPhraser() => StaticPhraser;

        public string ParserName => "Kungal";

        public PluginInfo Info { get; } = new()
        {
            Id = new Guid("70ee3f8a-361a-450a-acff-5371e85808b4"),
            Name = "游戏库增强",
            Description = "扩展游戏库（多级排序/四维筛选/综合评分），并提供 Magpie 分辨率智能联动、首次启动音量规范化与试玩启动守卫。",
        };

        public async Task InitializeAsync(IPotatoVnApi hostApi)
        {
            _hostApi = hostApi;
            HostApi = hostApi;
            XamlResourceLocatorFactory.PackagePath = hostApi.GetPluginPath();
            ResourceLoader.Initialize(); //加载XAML样式资源（SortPage / GalgamePrefab 使用）

            var dataJson = await hostApi.GetDataAsync();
            if (!string.IsNullOrWhiteSpace(dataJson))
            {
                try
                {
                    Data = System.Text.Json.JsonSerializer.Deserialize<PluginData>(dataJson) ?? new PluginData();
                }
                catch
                {
                    Data = new PluginData();
                }
            }
            else
            {
                Data = new PluginData();
            }
            Data.PropertyChanged += (_, _) => SaveData(); // Observable属性变化时自动保存

            // 清除宿主「上次运行崩溃」历史残留（lastError 只累加从不清理，会持续弹旧崩溃提示）
            HostServices.ClearLastError();
            InitUi();
            KungalOpenHelper.Initialize();

            // 启动守卫：监听全库游戏的 LastPlayTime 跳变，试玩（未达阈值）后还原，
            // 防止原生主页「最后游玩」排序被纯测试打开污染。新增入库的游戏经事件补挂监听。
            // 订阅走 HostServices 的跨代接口：新宿主 GalgameMutated 的 Added 位，
            // 旧宿主回退 GalgameAddedEvent（v1.10.2.0 起旧事件已删除，按旧名订阅会静默失效）。
            Helper.LaunchGuardHelper.Initialize();
            HostServices.SubscribeGalgameAddedCrossGen(OnGalgameAdded);

            // 新游戏评分自动采集：宿主 AddGameAsync 是「解析（写好外部 id）→ 落盘 → 发 Added 事件」，
            // 所以事件到达时 Bangumi/VNDB id 已可用，此刻即可拉评分——
            // 修掉「添加游戏后不打开详情页就永远没有评分」的缺口。
            Helper.RatingAutoFetcher.Initialize();

            // NextMoe 搜刮凭据：用户访问令牌（OAuth 授权码+PKCE），按用户计配额。
            // 未登录时 GetAccessTokenAsync 返回 null → 请求带不上 Authorization → 401，
            // 由 NextMoeClient 打日志提示；令牌文件在宿主 LocalDataPath 下 DPAPI 加密存储。
            NextMoeClient.InstanceCredentialProvider = NextMoeSession.Instance.GetAccessTokenAsync;

            // 后台预热 NextMoe 令牌：access token 只有 15 分钟寿命，
            // 若等到用户点搜刮时才刷新，那次会多一次刷新往返（实测让详情+角色段从 ~1s 变成 ~6s）。
            // 启动时静默暖一次，用户第一次搜刮就是热的。未登录时 GetAccessTokenAsync 直接返回 null、不发请求。
            _ = Task.Run(async () =>
            {
                try { await NextMoeSession.Instance.GetAccessTokenAsync(); }
                catch { /* 预热失败无所谓，搜刮时会再试 */ }
            });

            // 音量规范化：首次启动时把游戏的应用会话音量压到设定档位（默认 30%，默认关，需在「更多」菜单启用），防默认音量过大。
            // 触发 = 宿主「开始游玩」消息（主）+ LastPlayTime 跳变（兜底，与守卫同款观察），每款只压一次。
            Helper.VolumeNormalizer.Initialize();

            // Magpie 分辨率智能联动：按游戏窗口客户区高度自动切换 Magpie 默认缩放模式并拉起（默认关）
            Helper.MagpieScalerHelper.Initialize();
        }

        /// <summary>新游戏入库：给守卫、音量规范化与 Magpie 联动补挂观察（跨代订阅回调，见 HostServices）。</summary>
        private static void OnGalgameAdded(GalgameManager.Models.Galgame game)
        {
            try
            {
                Helper.LaunchGuardHelper.WatchNewGame(game);
                Helper.VolumeNormalizer.WatchNewGame(game);
                Helper.MagpieScalerHelper.WatchNewGame(game);
            }
            catch
            {
                // 补挂失败不影响宿主与其它订阅者
            }
        }

        public Task OnUninstallAsync(bool deleteData, Action<TimeSpan> extendWaitHandler, CancellationToken cts)
        {
            if (cts.IsCancellationRequested) return Task.FromCanceled(cts);
            HostServices.UnsubscribeGalgameAddedCrossGen();
            Helper.RatingAutoFetcher.Uninitialize();
            Helper.LaunchGuardHelper.Uninitialize();
            Helper.VolumeNormalizer.Uninitialize();
            Helper.MagpieScalerHelper.Uninitialize();
            KungalOpenHelper.Uninitialize();
            ResourceLoader.Unload(); //卸载XAML资源字典
            return Task.CompletedTask;
        }

        /// <summary>持久化当前数据（Data 是唯一权威引用；Observable 属性变化经订阅自动触发）</summary>
        private static void SaveData()
        {
            var dataJson = System.Text.Json.JsonSerializer.Serialize(Data);
            _ = HostApi.SaveDataAsync(dataJson);
        }

        /// <summary>插件数据被导入整体替换后通知已打开的 SortPage 即时重放状态</summary>
        internal static Action? DataReplaced;

        /// <summary>
        /// 用导入的数据整体替换当前数据（导入功能用）：重新挂自动保存订阅、替换静态引用并立即持久化。
        /// 页面上的排序/筛选等 UI 状态由调用方（SortPage）按需重放恢复方法刷新。
        /// </summary>
        internal static void ReplaceData(PluginData newData)
        {
            newData.PropertyChanged += (_, _) => SaveData(); // 新实例重挂自动保存（旧实例随引用丢弃）
            Data = newData;
            SaveData();
            DataReplaced?.Invoke();
        }

        protected Guid Id => Info.Id;
    }
}
