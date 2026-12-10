using HarmonyLib;
using Ionic.Zlib;
using LitJson;
using Muse.Common;
using Muse.Goi2.Entity;
using MuseBase.Multiplayer.Photon;
using MuseBase.Multiplayer.Unity;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEngine;
using SkipLauncherPatch = BuffKit.SkipLauncherAndIntro.SkipLauncherAndIntro;

namespace BuffKit.Performance;

[HarmonyPatch]
public static class FasterStartup
{
    private static bool _enabled = true;
    private static bool _skipLauncherEntirely = false;
    private static bool _firstPrepare = true;

    internal static bool Enabled => _enabled;
    internal static bool SkipLauncherEntirely => _skipLauncherEntirely;
    internal static bool UsedCachedMasterEndpoint { get; private set; }
    internal static string DiskCacheStatus { get; private set; } = "none";
    internal static long PreloadDurationMs { get; private set; } = -1;
    internal static long SubConnectDeferMs { get; private set; }

    private static readonly string CacheDir = Path.Combine(Directory.GetCurrentDirectory(), @"BepInEx\plugins\BuffKit\cache");
    private static readonly string MetaFilePath = Path.Combine(CacheDir, "startup_cache_meta.json");
    private static readonly string ConfigFilePath = Path.Combine(CacheDir, "dataset_cache.gz");
    private static readonly object _fileLock = new();
    private static StartupCacheMeta _cacheMeta;

    private enum PreloadState
    {
        None,
        Running,
        Ready,
        Failed
    }

    private static readonly object _preloadLock = new();
    private static PreloadState _preloadState = PreloadState.None;
    private static CachedRepository _preloadedRepo;
    private static string _preloadedDataSetId;
    private static bool _appliedPreloadedCallbacks;
    private static volatile MuseWorldClient _pendingSubConnectClient;
    private static Stopwatch _subConnectDeferSw;
    private static bool _isBackgroundMasterIpCall;

    [Serializable]
    private class StartupCacheMeta
    {
        public string MasterEndPoint { get; set; }
        public long MasterEndpointSavedUtcTicks { get; set; }
        public string LastDataSetId { get; set; }
        public long ConfigSavedUtcTicks { get; set; }
        public int ConfigByteLength { get; set; }
    }

    private sealed class ParseCacheState
    {
        public byte[] Bytes;
        public string DataSetId;
    }

    private static void Prepare()
    {
        if (!_firstPrepare) return;
        _firstPrepare = false;

        Settings.Settings.Instance.AddEntry("performance", "performance/faster startup", v => _enabled = v, _enabled);
        Settings.Settings.Instance.AddEntry("performance", "performance/skip launcher entirely", v => _skipLauncherEntirely = v, _skipLauncherEntirely);
    }

    private static StartupCacheMeta LoadMeta()
    {
        lock (_fileLock)
        {
            if (_cacheMeta != null) return _cacheMeta;

            try
            {
                if (!File.Exists(MetaFilePath)) return null;
                var json = File.ReadAllText(MetaFilePath, Encoding.UTF8);
                _cacheMeta = JsonConvert.DeserializeObject<StartupCacheMeta>(json);
            }
            catch (Exception ex)
            {
                MuseLog.Warn($"[FasterStartup] Failed to read startup cache metadata: {ex.Message}");
                _cacheMeta = null;
            }
            return _cacheMeta;
        }
    }

    private static void UpdateMeta(Action<StartupCacheMeta> updater)
    {
        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                if (_cacheMeta == null)
                {
                    if (File.Exists(MetaFilePath))
                    {
                        try
                        {
                            var existingJson = File.ReadAllText(MetaFilePath, Encoding.UTF8);
                            _cacheMeta = JsonConvert.DeserializeObject<StartupCacheMeta>(existingJson);
                        }
                        catch
                        {
                            _cacheMeta = null;
                        }
                    }
                    if (_cacheMeta == null)
                    {
                        _cacheMeta = new StartupCacheMeta();
                    }
                }

                updater(_cacheMeta);
                var json = JsonConvert.SerializeObject(_cacheMeta, Formatting.Indented);
                WriteAllTextAtomic(MetaFilePath, json);
            }
            catch (Exception ex)
            {
                MuseLog.Warn($"[FasterStartup] Failed to save startup cache metadata: {ex.Message}");
            }
        }
    }

    private static void SaveConfigFile(byte[] bytes, string dataSetId, long savedUtcTicks)
    {
        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                WriteAllBytesAtomic(ConfigFilePath, bytes);
                UpdateMeta(meta =>
                {
                    meta.LastDataSetId = dataSetId;
                    meta.ConfigSavedUtcTicks = savedUtcTicks;
                    meta.ConfigByteLength = bytes.Length;
                });
            }
            catch (Exception ex)
            {
                MuseLog.Warn($"[FasterStartup] Failed to persist config cache: {ex.Message}");
            }
        }
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        var tmpPath = path + ".tmp";
        File.WriteAllText(tmpPath, content, Encoding.UTF8);
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmpPath, path);
    }

    private static void WriteAllBytesAtomic(string path, byte[] bytes)
    {
        var tmpPath = path + ".tmp";
        File.WriteAllBytes(tmpPath, bytes);
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmpPath, path);
    }

    private static void TryDeleteConfigCacheFile()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(ConfigFilePath)) File.Delete(ConfigFilePath);
            }
            catch (Exception ex)
            {
                MuseLog.Warn($"[FasterStartup] Failed to delete stale config cache: {ex.Message}");
            }
        }
    }

    private static CachedRepository CreateConfiguredRepository()
    {
        var repo = new CachedRepository();
        repo.Register<FloatConstant>();
        repo.Register<SystemConfiguration>();
        repo.Register<BadWord>();
        repo.Register<Text>();
        repo.Register<SkillConfig>();
        repo.Register<Map>();
        repo.Register<Muse.Goi2.Entity.Region>();
        repo.Register<MapGroup>();
        repo.Register<Item>();
        repo.Register<ShipModel>();
        repo.Register<Quest>();
        repo.RegisterRelated<Quest, QuestObjective>(quests => quests.SelectMany(q => q.Objectives));
        repo.Register<AvatarClassSetting>();
        repo.RegisterRelated<AvatarClassSetting, AvatarClassTitle>(settings => settings.SelectMany(s => s.Titles));
        repo.Register<Reward>();
        repo.Register<SkillEffectDescriptor>();
        repo.Register<FactionBase>();
        repo.RegisterRelated<Faction, FactionLevelSetting>(factions => factions.SelectMany(f => f.Levels));
        repo.Register<WorldLocation>();
        repo.Register<DifficultyLevel>();
        repo.Register<ClanLevel>();
        repo.Register<WorldItem>();
        return repo;
    }

    private static void ApplyBadWordCache()
    {
        BadWord.ClearBadwords();
        foreach (var badWord in CachedRepository.Instance.GetAll<BadWord>())
        {
            BadWord.AddBadWord(badWord);
        }
    }

    private static void ApplyFactionLevelsCache()
    {
        CachedRepository.Instance.SetAllValues(
            typeof(FactionLevelSetting),
            CachedRepository.Instance.GetAll<Faction>().SelectMany(f => f.Levels));
    }

    private static void ApplySystemConfigFlags()
    {
        PlayerAirshipAssetBehaviour.EnableFireworks = SystemConfiguration.TryGetBool("enable_fireworks", false);
        PlayerAirshipAssetBehaviour.EnableChristmasTree = SystemConfiguration.TryGetBool("enable_christmasTree", false);
        CharacterEquipment.UseGagEquipment = SystemConfiguration.TryGetBool("enable_gag_equipment", false);
        NetworkedPlayer.AIPlayersAreGhosts = SystemConfiguration.TryGetBool("enable_ghost_AI", false);
    }

    private static void PreloadConfigCache(MuseWorldClient worldClient, string dataSetId, long savedUtcTicks)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            byte[] zippedBytes;
            lock (_fileLock)
            {
                zippedBytes = File.ReadAllBytes(ConfigFilePath);
            }

            string json;
            using (var ms = new MemoryStream(zippedBytes))
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var reader = new StreamReader(gz, Encoding.UTF8))
            {
                json = reader.ReadToEnd();
            }

            var jsonData = JsonMapper.ToObject(json);
            var repo = CreateConfiguredRepository();
            repo.ParseAll(jsonData);
            repo.SetAllValues(typeof(FactionLevelSetting), repo.GetAll<Faction>().SelectMany(f => f.Levels));

            sw.Stop();
            lock (_preloadLock)
            {
                worldClient.serverCachedRepositories[dataSetId] = MuseTuple.Create(
                    repo,
                    new DateTime(savedUtcTicks, DateTimeKind.Utc));
                _preloadedRepo = repo;
                _preloadedDataSetId = dataSetId;
                _preloadState = PreloadState.Ready;
                PreloadDurationMs = sw.ElapsedMilliseconds;
            }

            MuseLog.Info($"[FasterStartup] Preloaded disk config cache for dataset '{dataSetId}' in {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            lock (_preloadLock)
            {
                _preloadState = PreloadState.Failed;
                _preloadedRepo = null;
                _preloadedDataSetId = null;
                DiskCacheStatus = "preload_failed";
                PreloadDurationMs = sw.ElapsedMilliseconds;
            }
            MuseLog.Warn($"[FasterStartup] Background config preload failed ({ex.Message}); falling back to server download.");
            TryDeleteConfigCacheFile();
        }
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.Awake))]
    [HarmonyPostfix]
    private static void MuseWorldClient_Awake_Postfix(MuseWorldClient __instance)
    {
        if (!_enabled || __instance == null) return;

        var meta = LoadMeta();
        if (meta == null || string.IsNullOrEmpty(meta.LastDataSetId) || meta.ConfigSavedUtcTicks <= 0)
        {
            return;
        }

        try
        {
            if (!File.Exists(ConfigFilePath)) return;
            var fileInfo = new FileInfo(ConfigFilePath);
            if (fileInfo.Length != meta.ConfigByteLength || meta.ConfigByteLength <= 0)
            {
                MuseLog.Warn("[FasterStartup] Cached config size mismatch; ignoring disk cache.");
                TryDeleteConfigCacheFile();
                return;
            }

            var dataSetId = meta.LastDataSetId;
            var savedUtcTicks = meta.ConfigSavedUtcTicks;
            lock (_preloadLock)
            {
                _preloadState = PreloadState.Running;
                _preloadedRepo = null;
                _preloadedDataSetId = null;
                _appliedPreloadedCallbacks = false;
            }

            ThreadPool.QueueUserWorkItem(_ => PreloadConfigCache(__instance, dataSetId, savedUtcTicks));
        }
        catch (Exception ex)
        {
            MuseLog.Warn($"[FasterStartup] Failed to schedule config preload: {ex.Message}");
        }
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.DoStart))]
    [HarmonyPrefix]
    private static bool MuseWorldClient_DoStart_Prefix(MuseWorldClient __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (CommandLine.HasFlag("--masterHost") || CommandLine.HasFlag("--url")) return true;
        if (string.IsNullOrEmpty(__instance.startingUrl)) return true;

        var meta = LoadMeta();
        var cachedMaster = meta?.MasterEndPoint;
        if (string.IsNullOrEmpty(cachedMaster)) return true;

        UsedCachedMasterEndpoint = true;
        __instance.Settings.MasterServerAddress = cachedMaster;
        MuseLog.Info($"[FasterStartup] Connecting immediately with cached MasterEndPoint ({SettingsBase.MaskAddress(cachedMaster)}), refreshing LauncherInfo in background.");

        __instance.StartConnect();

        if (MasterIpReader.Instance != null)
        {
            _isBackgroundMasterIpCall = true;
            try
            {
                MasterIpReader.Instance.Get(__instance.startingUrl, info => OnBackgroundLauncherInfo(__instance, cachedMaster, info));
            }
            finally
            {
                _isBackgroundMasterIpCall = false;
            }
        }

        return false;
    }

    private static void OnBackgroundLauncherInfo(MuseWorldClient worldClient, string usedCachedMaster, LauncherInfo info)
    {
        if (info == null)
        {
            MuseLog.Info("[FasterStartup] Background MasterIpReader returned null; continuing with cached endpoint.");
            return;
        }

        worldClient.launcherInfo = info;

        if (!string.IsNullOrEmpty(info.MasterEndPoint))
        {
            var freshEndpoint = info.MasterEndPoint;
            UpdateMeta(meta =>
            {
                meta.MasterEndPoint = freshEndpoint;
                meta.MasterEndpointSavedUtcTicks = DateTime.UtcNow.Ticks;
            });

            if (freshEndpoint != usedCachedMaster)
            {
                MuseLog.Info($"[FasterStartup] MasterEndPoint changed from cached value; updating to {SettingsBase.MaskAddress(freshEndpoint)}.");
                worldClient.Settings.MasterServerAddress = freshEndpoint;
                if (worldClient.Client != null && !worldClient.Client.IsConnectedToMaster)
                {
                    worldClient.Client.Disconnect();
                    worldClient.ConnectToMaster();
                }
            }
        }

        if (!info.IsMasterAvailable)
        {
            worldClient.MasterErrorMessage = "Server is " + info.MasterStatus;
        }

        if (!_skipLauncherEntirely && !UILauncherMainPanel.Activated)
        {
            var stillConnecting = UIManager.IsExactlyCurrentState(UIManager.UIConnectingToMasterState.Instance)
                || UIManager.IsExactlyCurrentState(UIManager.UILoadingLobbyState.Instance);
            var showOnMainMenu = !SkipLauncherPatch.Enabled
                && UIManager.IsExactlyCurrentState(UIManager.UINewMainMenuState.instance);
            if (stillConnecting || showOnMainMenu)
            {
                UILauncherMainPanel.Activate(info, () => UIManager.TransitionToState(UIManager.UIIntroState.Instance, true));
            }
        }
    }

    [HarmonyPatch(typeof(MasterIpReader), nameof(MasterIpReader.Get))]
    [HarmonyPrefix]
    private static void MasterIpReader_Get_Prefix(ref Action<LauncherInfo> callback)
    {
        if (!_enabled || _isBackgroundMasterIpCall) return;

        var original = callback;
        callback = info =>
        {
            if (info != null && !string.IsNullOrEmpty(info.MasterEndPoint))
            {
                var endpoint = info.MasterEndPoint;
                UpdateMeta(meta =>
                {
                    meta.MasterEndPoint = endpoint;
                    meta.MasterEndpointSavedUtcTicks = DateTime.UtcNow.Ticks;
                });
            }
            original?.Invoke(info);
        };
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnConnect))]
    [HarmonyPrefix]
    private static bool MuseWorldClient_OnConnect_Prefix(MuseWorldClient __instance, bool isMaster)
    {
        if (!_enabled || isMaster || __instance == null) return true;

        lock (_preloadLock)
        {
            if (_preloadState == PreloadState.Running)
            {
                _pendingSubConnectClient = __instance;
                _subConnectDeferSw = Stopwatch.StartNew();
                MuseLog.Info("[FasterStartup] Deferring SubLogin slightly until background config preload finishes.");
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.Update))]
    [HarmonyPostfix]
    private static void MuseWorldClient_Update_Postfix()
    {
        if (_pendingSubConnectClient == null) return;

        MuseWorldClient client;
        lock (_preloadLock)
        {
            if (_pendingSubConnectClient == null || _preloadState == PreloadState.Running)
            {
                return;
            }

            client = _pendingSubConnectClient;
            _pendingSubConnectClient = null;
            if (_subConnectDeferSw != null)
            {
                _subConnectDeferSw.Stop();
                SubConnectDeferMs = _subConnectDeferSw.ElapsedMilliseconds;
                _subConnectDeferSw = null;
            }
        }

        if (client.Client != null && client.Client.IsConnectedToGame)
        {
            client.OnConnect(false);
        }
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnLogin))]
    [HarmonyPostfix]
    private static void MuseWorldClient_OnLogin_Postfix(bool isMaster)
    {
        if (!_enabled || isMaster) return;

        CachedRepository preloadedRepo;
        string preloadedDataSetId;
        lock (_preloadLock)
        {
            if (_appliedPreloadedCallbacks || _preloadedRepo == null) return;
            preloadedRepo = _preloadedRepo;
            preloadedDataSetId = _preloadedDataSetId;
        }

        if (CachedRepository.Instance == null || !ReferenceEquals(CachedRepository.Instance, preloadedRepo))
        {
            return;
        }

        lock (_preloadLock)
        {
            if (_appliedPreloadedCallbacks) return;
            _appliedPreloadedCallbacks = true;
            DiskCacheStatus = "hit";
        }

        ApplyBadWordCache();
        ApplySystemConfigFlags();
        CachedRepository.Instance.RegisterCallback<BadWord>(ApplyBadWordCache);
        CachedRepository.Instance.RegisterCallback<FactionBase>(ApplyFactionLevelsCache);
        CachedRepository.Instance.RegisterCallback<SystemConfiguration>(ApplySystemConfigFlags);

        MuseLog.Info($"[FasterStartup] SubLogin cache hit! Reused preloaded disk cache for dataset '{preloadedDataSetId}' (skipped full download & parse).");
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
    [HarmonyPrefix]
    private static void MuseWorldClient_ParseCacheData_Prefix(MuseWorldClient __instance, object state, out ParseCacheState __state)
    {
        if (!_enabled || __instance == null)
        {
            __state = null;
            return;
        }

        __state = new ParseCacheState
        {
            Bytes = state as byte[],
            DataSetId = __instance.Settings?.DataSetId
        };
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
    [HarmonyPostfix]
    private static void MuseWorldClient_ParseCacheData_Postfix(MuseWorldClient __instance, ParseCacheState __state)
    {
        if (!_enabled || __instance == null || __state == null) return;
        var cacheState = __state;
        if (cacheState.Bytes == null || cacheState.Bytes.Length == 0 || string.IsNullOrEmpty(cacheState.DataSetId)) return;

        if (__instance.currentDataSetId != cacheState.DataSetId) return;
        if (!__instance.serverCachedRepositories.ContainsKey(cacheState.DataSetId)) return;

        var savedTicks = __instance.serverCachedRepositories[cacheState.DataSetId].Item2.Ticks;
        SaveConfigFile(cacheState.Bytes, cacheState.DataSetId, savedTicks);
        DiskCacheStatus = "miss/updated";
        MuseLog.Info($"[FasterStartup] Saved config cache ({cacheState.Bytes.Length} bytes, dataset='{cacheState.DataSetId}') to disk for future launches.");
    }

    [HarmonyPatch(typeof(UILauncherMainPanel), nameof(UILauncherMainPanel.Activate))]
    [HarmonyPrefix]
    private static bool UILauncherMainPanel_Activate_Prefix()
    {
        return !_skipLauncherEntirely;
    }

    [HarmonyPatch(typeof(MuseBundleStore), nameof(MuseBundleStore.Awake))]
    [HarmonyPostfix]
    private static void MuseBundleStore_Awake_Postfix(MuseBundleStore __instance)
    {
        if (!_enabled || __instance == null) return;
        if (__instance.activeTaskLimit < 4)
        {
            __instance.activeTaskLimit = 4;
        }
    }

    [HarmonyPatch(typeof(MuseWorldObjectManager), nameof(MuseWorldObjectManager.InstantiateQueuedObjects))]
    [HarmonyPrefix]
    private static bool MuseWorldObjectManager_InstantiateQueuedObjects_Prefix(MuseWorldObjectManager __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (!UIManager.IsExactlyCurrentState(UIManager.UILoadingLobbyState.Instance)) return true;

        var start = Time.realtimeSinceStartup;
        var elapsed = 0f;
        while (elapsed < 0.05f && __instance.instantiationQueue.Count > 0)
        {
            __instance.FinishLoad(__instance.instantiationQueue.Dequeue());
            elapsed = Time.realtimeSinceStartup - start;
        }
        return false;
    }
}
