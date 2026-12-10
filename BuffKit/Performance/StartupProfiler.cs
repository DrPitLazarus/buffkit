using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using ExitGames.Client.Photon;
using HarmonyLib;
using LitJson;
using Muse.Goi2.Entity;
using Muse.Networking;
using MuseBase.Multiplayer.Photon;
using MuseBase.Multiplayer.Unity;
using UnityEngine;

namespace BuffKit.Performance
{
    [HarmonyPatch]
    public static class StartupProfiler
    {
        private static bool _enabled = true;
        private static bool _firstPrepare = true;

        private static readonly Stopwatch _sw = Stopwatch.StartNew();
        private static readonly object _lock = new();
        private static long _unityTimeAtModAwakeMs = -1;
        private static volatile bool _completed;
        private static bool _welcomeQueryHooked;

        // Absolute timestamps (ms since mod Awake)
        private static long _museWorldAwakeMs = -1;
        private static long _doStartMs = -1;
        private static long _masterIpStartMs = -1;
        private static long _startConnectMs = -1;
        private static long _masterConnectStartMs = -1;
        private static long _masterConnectedMs = -1;
        private static long _masterLoginSentMs = -1;
        private static long _masterLoggedInMs = -1;
        private static long _moveToNodeMs = -1;
        private static long _subConnectedMs = -1;
        private static long _subLoginSentMs = -1;
        private static long _subLoggedInMs = -1;
        private static long _parseCacheStartMs = -1;
        private static long _parseCacheEndMs = -1;
        private static long _enterRegionSentMs = -1;
        private static long _regionEnteredMs = -1;
        private static long _launcherActivatedMs = -1;
        private static long _loadingLobbyEnterMs = -1;
        private static long _mainMenuEnterMs = -1;
        private static long _welcomeQuerySentMs = -1;
        private static long _welcomeQueryResponseMs = -1;

        // Stage durations and diagnostic counters
        private static long _masterIpDurationMs = -1;
        private static string _masterIpResult = "not_run";
        private static int _masterIpAttempts;
        private static int _masterConnectAttempts;
        private static long _masterConnectDurationMs = -1;
        private static long _steamAuthDurationMs = -1;
        private static bool _steamAuthOk;
        private static long _masterLoginDurationMs = -1;
        private static long _masterLoginToMoveToNodeMs = -1;
        private static long _subConnectDurationMs = -1;
        private static long _subLoginDurationMs = -1;
        private static int _zippedConfigBytes = -1;
        private static bool _subLoginRequestedFullConfig;
        private static long _parseCacheTotalMs = -1;
        private static long _parseAllMs = -1;
        private static long _cacheReadyToEnterRegionMs = -1;
        private static long _enterRegionDurationMs = -1;
        private static long _loadingLobbyDurationMs = -1;
        private static int _disconnectCount;
        private static int _launcherWebImageCount;
        private static int _bundleActiveAtRegionEntered = -1;
        private static int _bundleQueuedAtRegionEntered = -1;
        private static int _bundleActiveAtMainMenu = -1;
        private static int _bundleQueuedAtMainMenu = -1;
        private static bool _welcomeSuccess;

        private static void Prepare()
        {
            if (!_firstPrepare) return;
            _firstPrepare = false;

            _unityTimeAtModAwakeMs = (long)(Time.realtimeSinceStartup * 1000f);
            Settings.Settings.Instance.AddEntry("performance", "performance/log startup timings", v => _enabled = v, _enabled);

            if (_enabled)
            {
                LogLive("Profiler initialized", $"unityRealtime={_unityTimeAtModAwakeMs}ms");
            }
        }

        private static void LogLive(string stage, string details = null)
        {
            var elapsedMs = _sw.ElapsedMilliseconds;
            if (string.IsNullOrEmpty(details))
                MuseLog.Info($"[StartupProfiler] +{elapsedMs}ms | {stage}");
            else
                MuseLog.Info($"[StartupProfiler] +{elapsedMs}ms | {stage} ({details})");
        }

        private static string FormatDuration(long ms)
        {
            return ms >= 0 ? $"{ms} ms" : "n/a";
        }

        private static string FormatTimestamp(long ms)
        {
            return ms >= 0 ? $"+{ms} ms" : "n/a";
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.Awake))]
        [HarmonyPostfix]
        private static void MuseWorldClient_Awake_Postfix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                if (_museWorldAwakeMs < 0) _museWorldAwakeMs = now;
            }
            LogLive("MuseWorldClient.Awake");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.DoStart))]
        [HarmonyPrefix]
        private static void MuseWorldClient_DoStart_Prefix(MuseWorldClient __instance)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                if (_doStartMs < 0) _doStartMs = now;
            }
            var hasStartingUrl = __instance != null && !string.IsNullOrEmpty(__instance.startingUrl);
            LogLive("MuseWorldClient.DoStart", $"hasStartingUrl={hasStartingUrl}");
        }

        [HarmonyPatch(typeof(MasterIpReader), nameof(MasterIpReader.Get))]
        [HarmonyPrefix]
        private static void MasterIpReader_Get_Prefix(string url)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            int attempt;
            lock (_lock)
            {
                _masterIpStartMs = now;
                _masterIpAttempts++;
                attempt = _masterIpAttempts;
            }
            LogLive("MasterIpReader.Get", $"attempt={attempt}, url={url}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.StartConnect))]
        [HarmonyPrefix]
        private static void MuseWorldClient_StartConnect_Prefix(MuseWorldClient __instance)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            long ipDuration = -1;
            string ipResult;
            lock (_lock)
            {
                if (_startConnectMs < 0) _startConnectMs = now;
                if (_masterIpStartMs >= 0)
                {
                    ipDuration = now - _masterIpStartMs;
                    _masterIpDurationMs = ipDuration;
                    ipResult = __instance?.LauncherInfo != null ? "ok" : "timeout/error";
                }
                else
                {
                    ipResult = "skipped";
                }
                _masterIpResult = ipResult;
            }

            var maskedMaster = __instance?.Settings != null
                ? SettingsBase.MaskAddress(__instance.Settings.MasterServerAddress)
                : "unknown";
            LogLive("MuseWorldClient.StartConnect", $"masterIpStatus={ipResult}, masterIpMs={ipDuration}, master={maskedMaster}");
        }

        [HarmonyPatch(typeof(PhotonGameClient.BeginConnectMasterState), nameof(PhotonGameClient.BeginConnectMasterState.OnEnterState))]
        [HarmonyPrefix]
        private static void BeginConnectMasterState_OnEnterState_Prefix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            int attempt;
            lock (_lock)
            {
                _masterConnectStartMs = now;
                _masterConnectAttempts++;
                attempt = _masterConnectAttempts;
            }
            LogLive("MasterConnectStart", $"attempt={attempt}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnConnect))]
        [HarmonyPrefix]
        private static void MuseWorldClient_OnConnect_Prefix(bool isMaster)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            long duration = -1;
            lock (_lock)
            {
                if (isMaster)
                {
                    _masterConnectedMs = now;
                    if (_masterConnectStartMs >= 0)
                    {
                        duration = now - _masterConnectStartMs;
                        _masterConnectDurationMs = duration;
                    }
                }
                else
                {
                    _subConnectedMs = now;
                    if (_moveToNodeMs >= 0)
                    {
                        duration = now - _moveToNodeMs;
                        _subConnectDurationMs = duration;
                    }
                }
            }
            LogLive(isMaster ? "OnConnect(master)" : "OnConnect(sub)", $"connectMs={duration}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnDisconnect))]
        [HarmonyPrefix]
        private static void MuseWorldClient_OnDisconnect_Prefix(bool isMaster, StatusCode code)
        {
            if (!_enabled || _completed) return;

            int count;
            lock (_lock)
            {
                _disconnectCount++;
                count = _disconnectCount;
            }
            LogLive("OnDisconnect", $"peer={(isMaster ? "master" : "sub")}, code={code}, totalDisconnects={count}");
        }

        [HarmonyPatch(typeof(SteamUserBehaviour), nameof(SteamUserBehaviour.GetAuthTicket))]
        [HarmonyPrefix]
        private static void SteamUserBehaviour_GetAuthTicket_Prefix(out Stopwatch __state)
        {
            if (!_enabled || _completed)
            {
                __state = null;
                return;
            }
            __state = Stopwatch.StartNew();
        }

        [HarmonyPatch(typeof(SteamUserBehaviour), nameof(SteamUserBehaviour.GetAuthTicket))]
        [HarmonyPostfix]
        private static void SteamUserBehaviour_GetAuthTicket_Postfix(Stopwatch __state, AuthTicket __result)
        {
            if (__state == null || !_enabled || _completed) return;

            __state.Stop();
            var durationMs = __state.ElapsedMilliseconds;
            var ok = __result != null;
            lock (_lock)
            {
                _steamAuthDurationMs = durationMs;
                _steamAuthOk = ok;
            }
            LogLive("SteamUserBehaviour.GetAuthTicket", $"durationMs={durationMs}, success={ok}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.MasterLogin))]
        [HarmonyPrefix]
        private static void MuseWorldClient_MasterLogin_Prefix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                _masterLoginSentMs = now;
            }
            LogLive("MasterLoginSent");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnLogin))]
        [HarmonyPrefix]
        private static void MuseWorldClient_OnLogin_Prefix(bool isMaster, Dictionary<byte, object> returnValues)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            if (isMaster)
            {
                long duration = -1;
                lock (_lock)
                {
                    _masterLoggedInMs = now;
                    if (_masterLoginSentMs >= 0)
                    {
                        duration = now - _masterLoginSentMs;
                        _masterLoginDurationMs = duration;
                    }
                }
                LogLive("OnLogin(master)", $"durationMs={duration}");
            }
            else
            {
                var configBytes = 0;
                if (returnValues != null && returnValues.ContainsKey(172) && returnValues[172] is bool hasConfig && hasConfig)
                {
                    if (returnValues.ContainsKey(245) && returnValues[245] is byte[] bytes)
                    {
                        configBytes = bytes.Length;
                    }
                }

                long duration = -1;
                lock (_lock)
                {
                    _subLoggedInMs = now;
                    if (_subLoginSentMs >= 0)
                    {
                        duration = now - _subLoginSentMs;
                        _subLoginDurationMs = duration;
                    }
                    _zippedConfigBytes = configBytes;
                }
                LogLive("OnLogin(sub)", $"durationMs={duration}, zippedConfigBytes={configBytes}");
            }
        }

        [HarmonyPatch(typeof(PhotonGameClient), nameof(PhotonGameClient.HandleMoveToNode))]
        [HarmonyPrefix]
        private static void PhotonGameClient_HandleMoveToNode_Prefix(EventData eventData)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            long loginToMoveMs = -1;
            lock (_lock)
            {
                _moveToNodeMs = now;
                if (_masterLoginSentMs >= 0)
                {
                    loginToMoveMs = now - _masterLoginSentMs;
                    _masterLoginToMoveToNodeMs = loginToMoveMs;
                }
            }

            string dataSetId = null;
            if (eventData?.Parameters != null && eventData.Parameters.ContainsKey(171))
            {
                dataSetId = eventData.Parameters[171]?.ToString();
            }
            LogLive("HandleMoveToNode", $"sinceMasterLoginMs={loginToMoveMs}, dataSetId={dataSetId ?? "unknown"}");
        }

        [HarmonyPatch(typeof(Operations), nameof(Operations.SubLogin))]
        [HarmonyPrefix]
        private static void Operations_SubLogin_Prefix(DateTime received)
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            var fullConfig = received == DateTime.MinValue;
            lock (_lock)
            {
                _subLoginSentMs = now;
                _subLoginRequestedFullConfig = fullConfig;
            }
            LogLive("SubLoginSent", $"fullConfigRequested={fullConfig}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
        [HarmonyPrefix]
        private static void MuseWorldClient_ParseCacheData_Prefix(out Stopwatch __state)
        {
            if (!_enabled || _completed)
            {
                __state = null;
                return;
            }

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                _parseCacheStartMs = now;
            }
            __state = Stopwatch.StartNew();
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
        [HarmonyPostfix]
        private static void MuseWorldClient_ParseCacheData_Postfix(Stopwatch __state)
        {
            if (__state == null || !_enabled || _completed) return;

            __state.Stop();
            var durationMs = __state.ElapsedMilliseconds;
            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                _parseCacheEndMs = now;
                _parseCacheTotalMs = durationMs;
            }
            LogLive("ParseCacheDataComplete", $"durationMs={durationMs}");
        }

        [HarmonyPatch(typeof(CachedRepository), nameof(CachedRepository.ParseAll))]
        [HarmonyPrefix]
        private static void CachedRepository_ParseAll_Prefix(out Stopwatch __state)
        {
            if (!_enabled || _completed)
            {
                __state = null;
                return;
            }
            __state = Stopwatch.StartNew();
        }

        [HarmonyPatch(typeof(CachedRepository), nameof(CachedRepository.ParseAll))]
        [HarmonyPostfix]
        private static void CachedRepository_ParseAll_Postfix(Stopwatch __state)
        {
            if (__state == null || !_enabled || _completed) return;

            __state.Stop();
            var durationMs = __state.ElapsedMilliseconds;
            lock (_lock)
            {
                _parseAllMs = durationMs;
            }
            LogLive("CachedRepository.ParseAll", $"durationMs={durationMs}");
        }

        [HarmonyPatch(typeof(Operations), nameof(Operations.EnterRegion), new[] { typeof(PhotonGameClient) })]
        [HarmonyPrefix]
        private static void Operations_EnterRegion_Prefix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            long cacheDelayMs = -1;
            lock (_lock)
            {
                _enterRegionSentMs = now;
                if (_parseCacheEndMs >= 0)
                {
                    cacheDelayMs = now - _parseCacheEndMs;
                    _cacheReadyToEnterRegionMs = cacheDelayMs;
                }
            }
            LogLive("EnterRegionSent", $"cacheReadyToSendMs={cacheDelayMs}");
        }

        [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.OnRegionEntered))]
        [HarmonyPostfix]
        private static void MuseWorldClient_OnRegionEntered_Postfix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            var bundleStore = MuseBundleStore.Instance;
            var activeTasks = bundleStore != null ? bundleStore.ActiveTaskCount : -1;
            var queuedTasks = bundleStore != null ? bundleStore.QueuedTaskCount : -1;

            long duration = -1;
            lock (_lock)
            {
                _regionEnteredMs = now;
                if (_enterRegionSentMs >= 0)
                {
                    duration = now - _enterRegionSentMs;
                    _enterRegionDurationMs = duration;
                }
                _bundleActiveAtRegionEntered = activeTasks;
                _bundleQueuedAtRegionEntered = queuedTasks;
            }
            LogLive("OnRegionEntered", $"durationMs={duration}, bundleActive={activeTasks}, bundleQueued={queuedTasks}");
        }

        [HarmonyPatch(typeof(UILauncherMainPanel), nameof(UILauncherMainPanel.Activate))]
        [HarmonyPrefix]
        private static void UILauncherMainPanel_Activate_Prefix(LauncherInfo info)
        {
            if (!_enabled || _completed) return;

            var webImages = 0;
            if (info?.EventImage != null && !string.IsNullOrEmpty(info.EventImage.Image))
                webImages++;
            if (info?.CtaImage != null)
            {
                if (!string.IsNullOrEmpty(info.CtaImage.Image)) webImages++;
                if (!string.IsNullOrEmpty(info.CtaImage.Background)) webImages++;
            }

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                if (_launcherActivatedMs < 0) _launcherActivatedMs = now;
                _launcherWebImageCount = webImages;
            }
            LogLive("UILauncherMainPanel.Activate", $"webImagesQueued={webImages}");
        }

        [HarmonyPatch(typeof(UIManager.UILoadingLobbyState), nameof(UIManager.UILoadingLobbyState.Enter))]
        [HarmonyPostfix]
        private static void UILoadingLobbyState_Enter_Postfix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            lock (_lock)
            {
                if (_loadingLobbyEnterMs < 0) _loadingLobbyEnterMs = now;
            }
            LogLive("UILoadingLobbyState.Enter");
        }

        [HarmonyPatch(typeof(UIManager.UINewMainMenuState), nameof(UIManager.UINewMainMenuState.Enter))]
        [HarmonyPostfix]
        private static void UINewMainMenuState_Enter_Postfix()
        {
            if (!_enabled || _completed) return;

            var now = _sw.ElapsedMilliseconds;
            var bundleStore = MuseBundleStore.Instance;
            var activeTasks = bundleStore != null ? bundleStore.ActiveTaskCount : -1;
            var queuedTasks = bundleStore != null ? bundleStore.QueuedTaskCount : -1;

            long loadingLobbyDuration = -1;
            lock (_lock)
            {
                if (_mainMenuEnterMs < 0) _mainMenuEnterMs = now;
                if (_loadingLobbyEnterMs >= 0)
                {
                    loadingLobbyDuration = now - _loadingLobbyEnterMs;
                    _loadingLobbyDurationMs = loadingLobbyDuration;
                }
                _bundleActiveAtMainMenu = activeTasks;
                _bundleQueuedAtMainMenu = queuedTasks;
            }
            LogLive("UINewMainMenuState.Enter", $"loadingLobbyMs={loadingLobbyDuration}, bundleActive={activeTasks}, bundleQueued={queuedTasks}");
        }

        [HarmonyPatch(typeof(AccountActions), nameof(AccountActions.WelcomeScreenQuery))]
        [HarmonyPrefix]
        private static void AccountActions_WelcomeScreenQuery_Prefix(ref ExtensionResponseDelegate callback)
        {
            if (!_enabled || _completed) return;

            lock (_lock)
            {
                if (_welcomeQueryHooked) return;
                _welcomeQueryHooked = true;
                _welcomeQuerySentMs = _sw.ElapsedMilliseconds;
            }

            LogLive("WelcomeScreenQuerySent");

            var original = callback;
            callback = response =>
            {
                var responseMs = _sw.ElapsedMilliseconds;
                var success = response != null && response.Success;
                try
                {
                    original?.Invoke(response);
                }
                finally
                {
                    OnStartupComplete(responseMs, success);
                }
            };
        }

        private static void OnStartupComplete(long responseMs, bool welcomeSuccess)
        {
            var unityRealtimeTotalMs = (long)(Time.realtimeSinceStartup * 1000f);

            var sb = new StringBuilder();
            lock (_lock)
            {
                if (_completed) return;
                _completed = true;
                _welcomeQueryResponseMs = responseMs;
                _welcomeSuccess = welcomeSuccess;

                var welcomeDurationMs = _welcomeQuerySentMs >= 0 ? responseMs - _welcomeQuerySentMs : -1;
                var totalSinceModAwakeMs = responseMs;

                sb.AppendLine("=== BuffKit Startup Timing Summary ===");
                sb.AppendLine($"  Total (since mod Awake):        {totalSinceModAwakeMs} ms");
                sb.AppendLine($"  Total (Unity realtime):         {unityRealtimeTotalMs} ms (pre-mod={_unityTimeAtModAwakeMs} ms)");
                sb.AppendLine($"  MuseWorldClient.Awake:          {FormatTimestamp(_museWorldAwakeMs)}");
                sb.AppendLine($"  MuseWorldClient.DoStart:        {FormatTimestamp(_doStartMs)}");
                sb.AppendLine($"  MasterIpReader:                 {FormatDuration(_masterIpDurationMs)} (status={_masterIpResult}, attempts={_masterIpAttempts})");
                sb.AppendLine($"  Master Connect:                 {FormatDuration(_masterConnectDurationMs)} (attempts={_masterConnectAttempts})");
                sb.AppendLine($"  Steam GetAuthTicket:            {FormatDuration(_steamAuthDurationMs)} (ok={_steamAuthOk})");
                sb.AppendLine($"  Master Login -> OnLogin:        {FormatDuration(_masterLoginDurationMs)}");
                sb.AppendLine($"  Master Login -> MoveToNode:     {FormatDuration(_masterLoginToMoveToNodeMs)}");
                sb.AppendLine($"  Sub Connect:                    {FormatDuration(_subConnectDurationMs)}");
                sb.AppendLine($"  Sub Login -> OnLogin:           {FormatDuration(_subLoginDurationMs)} (fullConfig={_subLoginRequestedFullConfig}, zippedBytes={_zippedConfigBytes})");
                sb.AppendLine($"  ParseCacheData (ThreadPool):    {FormatDuration(_parseCacheTotalMs)} (ParseAll={FormatDuration(_parseAllMs)})");
                sb.AppendLine($"  Cache Ready -> EnterRegion:     {FormatDuration(_cacheReadyToEnterRegionMs)}");
                sb.AppendLine($"  EnterRegion -> OnRegionEntered: {FormatDuration(_enterRegionDurationMs)}");
                sb.AppendLine($"  LoadingLobby -> MainMenu:       {FormatDuration(_loadingLobbyDurationMs)}");
                sb.AppendLine($"  WelcomeScreenQuery:             {FormatDuration(welcomeDurationMs)} (success={_welcomeSuccess})");
                sb.AppendLine($"  Launcher Activated:             {FormatTimestamp(_launcherActivatedMs)} (webImages={_launcherWebImageCount})");
                sb.AppendLine($"  Disconnects During Startup:     {_disconnectCount}");
                sb.Append($"  BundleStore (Region/MainMenu):  active={_bundleActiveAtRegionEntered}/{_bundleActiveAtMainMenu}, queued={_bundleQueuedAtRegionEntered}/{_bundleQueuedAtMainMenu}");
            }

            MuseLog.Info(sb.ToString());
        }
    }
}

