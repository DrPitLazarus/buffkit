using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces HUD/uGUI CPU overhead and Canvas rebuilds during matches:
/// removes per-frame SetActive churn, Enumerable.ElementAt O(N^2) traversal, and Renderer
/// GetComponentInChildren lookups in UIOverlayDisplay.HandleScreenMarkers; throttles
/// UICompassDisplay.LateUpdate at high frame rates; skips no-op SetSiblingIndex calls in
/// compass and map marker sorting; caches UIMapDisplay.DrawGridLines inputs; and throttles
/// UILatencyDisplay.Update polling.
/// </summary>
[HarmonyPatch]
public static class MatchHudOptimizer
{
    private const int CompassIdleIntervalFrames = 3;
    private const int CompassTurningIntervalFrames = 2;
    private const float CompassSteadyDotThreshold = 0.9995f;
    private const float CompassHighFpsDeltaThreshold = 0.02f;
    private const float CompassVeryHighFpsDeltaThreshold = 0.014f;
    private const float LatencyPollIntervalSeconds = 0.25f;

    private static bool _enabled = true;

    internal static bool Enabled => _enabled;

    internal static long ScreenMarkerUpdatesOptimized { get; private set; }
    internal static long CompassUpdatesThrottled { get; private set; }
    internal static long SiblingReordersSkipped { get; private set; }
    internal static long MapGridRedrawsSkipped { get; private set; }
    internal static long LatencyUpdatesSkipped { get; private set; }

    private struct MapGridState
    {
        public Vector3 Max;
        public Vector3 Min;
        public Vector2 RectSize;
        public float MapScale;
        public int ScreenWidth;
        public int ScreenHeight;
    }

    private struct LatencyState
    {
        public bool HasRun;
        public float NextCheckTime;
        public int LastPing;
        public string LastLocation;
    }

    private static readonly Dictionary<int, Renderer> _screenMarkerRendererCache = new();
    private static readonly List<float> _mapAltitudeScratch = new(32);
    private static readonly Dictionary<int, MapGridState> _mapGridStates = new();
    private static readonly Dictionary<int, LatencyState> _latencyStates = new();

    private static int _lastCompassFrame = -1000;
    private static Vector3 _lastCompassForward;

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize hud updates", v => _enabled = v, _enabled);
    }

    internal static void ResetCounters()
    {
        ScreenMarkerUpdatesOptimized = 0;
        CompassUpdatesThrottled = 0;
        SiblingReordersSkipped = 0;
        MapGridRedrawsSkipped = 0;
        LatencyUpdatesSkipped = 0;
    }

    internal static void ClearCaches()
    {
        _screenMarkerRendererCache.Clear();
        _mapAltitudeScratch.Clear();
        _mapGridStates.Clear();
        _latencyStates.Clear();
        _lastCompassFrame = -1000;
        _lastCompassForward = Vector3.zero;
    }

    [HarmonyPatch(typeof(UIOverlayDisplay), nameof(UIOverlayDisplay.HandleScreenMarkers))]
    [HarmonyPrefix]
    private static bool UIOverlayDisplay_HandleScreenMarkers_Prefix(UIOverlayDisplay __instance)
    {
        if (!_enabled || __instance == null) return true;

        var markers = __instance.screenMarkers;
        var targets = __instance.screenMarkerTargets;
        if (markers == null || targets == null) return false;

        var activeIndex = 0;
        foreach (var kvp in targets)
        {
            var target = kvp.Key;
            if (target == null) continue;

            if (activeIndex >= markers.Count)
            {
                if (__instance.screenMarkerPrefab == null) break;

                var go = UnityEngine.Object.Instantiate(__instance.screenMarkerPrefab);
                go.transform.SetParent(__instance.root, false);
                var newMarker = go.GetComponent<UIOverlayScreenMarker>();
                if (newMarker != null)
                {
                    markers.Add(newMarker);
                }
                else
                {
                    go.SetActive(false);
                    continue;
                }
            }

            var marker = markers[activeIndex];
            if (marker != null)
            {
                var markerGo = marker.gameObject;
                if (!markerGo.activeSelf)
                {
                    markerGo.SetActive(true);
                }

                var targetId = target.GetInstanceID();
                if (!_screenMarkerRendererCache.TryGetValue(targetId, out var cachedRenderer))
                {
                    cachedRenderer = target.GetComponentInChildren<Renderer>();
                    _screenMarkerRendererCache[targetId] = cachedRenderer;
                }

                var worldPos = cachedRenderer != null ? cachedRenderer.bounds.center : target.position;
                if (marker.image == null || marker.image.sprite != kvp.Value)
                {
                    marker.sprite = kvp.Value;
                }

                if (__instance.GetNearestPointOnEdge(worldPos, out var edgePos, out var angle))
                {
                    marker.anchoredPosition = edgePos;
                    marker.localEulerAngles = new Vector3(0f, 0f, angle);
                }
                else
                {
                    var screenPt = CameraControl.WorldToScreenPoint(worldPos);
                    var centered = new Vector3(screenPt.x - Screen.width * 0.5f, screenPt.y - Screen.height * 0.5f);
                    var scale = __instance.overlayCanvas != null ? __instance.overlayCanvas.scaleFactor : 1f;
                    if (scale <= 0f) scale = 1f;
                    marker.anchoredPosition = (Vector2)(centered / scale);
                    marker.localEulerAngles = new Vector3(0f, 0f, 270f);
                }
            }

            activeIndex++;
        }

        for (var i = activeIndex; i < markers.Count; i++)
        {
            var marker = markers[i];
            if (marker != null && marker.gameObject.activeSelf)
            {
                marker.gameObject.SetActive(false);
            }
        }

        if (targets.Count > 0 || markers.Count > 0)
        {
            ScreenMarkerUpdatesOptimized++;
        }

        return false;
    }

    [HarmonyPatch(typeof(UICompassDisplay), nameof(UICompassDisplay.LateUpdate))]
    [HarmonyPrefix]
    private static bool UICompassDisplay_LateUpdate_Prefix(UICompassDisplay __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (!MatchAirshipOptimizer.TryGetCameraInfo(out _, out var camForward)) return true;

        var dt = Time.unscaledDeltaTime;
        var frame = Time.frameCount;

        if (dt < CompassHighFpsDeltaThreshold)
        {
            var dot = Vector3.Dot(_lastCompassForward, camForward);
            var interval = dot >= CompassSteadyDotThreshold
                ? CompassIdleIntervalFrames
                : (dt < CompassVeryHighFpsDeltaThreshold ? CompassTurningIntervalFrames : 1);

            if (interval > 1 && (frame - _lastCompassFrame) < interval)
            {
                CompassUpdatesThrottled++;
                return false;
            }
        }

        _lastCompassFrame = frame;
        _lastCompassForward = camForward;
        return true;
    }

    [HarmonyPatch(typeof(UICompassDisplay), nameof(UICompassDisplay.ReorderAllBlips))]
    [HarmonyPrefix]
    private static bool UICompassDisplay_ReorderAllBlips_Prefix(UICompassDisplay __instance)
    {
        if (!_enabled || __instance == null) return true;

        var keys = __instance.orderedKeys;
        var map = __instance.rectsByDistance;
        if (keys == null || map == null) return true;

        keys.Clear();
        foreach (var key in map.Keys)
        {
            keys.Add(key);
        }

        keys.Sort();
        keys.Reverse();

        for (var i = 0; i < keys.Count; i++)
        {
            var rect = map[keys[i]];
            if (rect != null)
            {
                if (rect.GetSiblingIndex() != i)
                {
                    rect.SetSiblingIndex(i);
                }
                else
                {
                    SiblingReordersSkipped++;
                }
            }
        }

        map.Clear();
        return false;
    }

    [HarmonyPatch(typeof(UIMapDisplay), nameof(UIMapDisplay.ReorderAllMarkersByAltitude))]
    [HarmonyPrefix]
    private static bool UIMapDisplay_ReorderAllMarkersByAltitude_Prefix(UIMapDisplay __instance)
    {
        if (!_enabled || __instance == null) return true;

        var map = __instance.rectsByAltitude;
        if (map == null) return true;

        _mapAltitudeScratch.Clear();
        foreach (var key in map.Keys)
        {
            _mapAltitudeScratch.Add(key);
        }

        _mapAltitudeScratch.Sort();

        for (var i = 1; i < _mapAltitudeScratch.Count; i++)
        {
            var targetIdx = i + 1;
            var rect = map[_mapAltitudeScratch[i]];
            if (rect != null)
            {
                if (rect.GetSiblingIndex() != targetIdx)
                {
                    rect.SetSiblingIndex(targetIdx);
                }
                else
                {
                    SiblingReordersSkipped++;
                }
            }
        }

        map.Clear();
        return false;
    }

    [HarmonyPatch(typeof(UIMapDisplay), nameof(UIMapDisplay.DrawGridLines), new[] { typeof(Vector3), typeof(Vector3) })]
    [HarmonyPrefix]
    private static bool UIMapDisplay_DrawGridLines_Prefix(UIMapDisplay __instance, Vector3 mapBoundaryMax, Vector3 mapBoundaryMin)
    {
        if (!_enabled || __instance == null) return true;

        var id = __instance.GetInstanceID();
        var rectSize = __instance.mapRectTransform != null ? __instance.mapRectTransform.rect.size : Vector2.zero;
        var mapScale = __instance.mapScale;
        var sw = Screen.width;
        var sh = Screen.height;

        if (_mapGridStates.TryGetValue(id, out var state) &&
            state.Max == mapBoundaryMax &&
            state.Min == mapBoundaryMin &&
            state.RectSize == rectSize &&
            state.MapScale == mapScale &&
            state.ScreenWidth == sw &&
            state.ScreenHeight == sh)
        {
            MapGridRedrawsSkipped++;
            return false;
        }

        _mapGridStates[id] = new MapGridState
        {
            Max = mapBoundaryMax,
            Min = mapBoundaryMin,
            RectSize = rectSize,
            MapScale = mapScale,
            ScreenWidth = sw,
            ScreenHeight = sh
        };
        return true;
    }

    [HarmonyPatch(typeof(UILatencyDisplay), nameof(UILatencyDisplay.Update))]
    [HarmonyPrefix]
    private static bool UILatencyDisplay_Update_Prefix(UILatencyDisplay __instance)
    {
        if (!_enabled || __instance == null) return true;

        var id = __instance.GetInstanceID();
        var now = Time.unscaledTime;

        if (_latencyStates.TryGetValue(id, out var state))
        {
            if (state.HasRun && now < state.NextCheckTime && state.LastLocation == __instance.location)
            {
                LatencyUpdatesSkipped++;
                return false;
            }

            if (state.HasRun && state.LastLocation == __instance.location)
            {
                var ping = MusePinger.Instance != null ? MusePinger.Instance.GetPingTime(__instance.location) : -1;
                state.NextCheckTime = now + LatencyPollIntervalSeconds;
                if (ping == state.LastPing)
                {
                    _latencyStates[id] = state;
                    LatencyUpdatesSkipped++;
                    return false;
                }

                state.LastPing = ping;
                _latencyStates[id] = state;
                return true;
            }
        }

        var initialPing = MusePinger.Instance != null ? MusePinger.Instance.GetPingTime(__instance.location) : -1;
        _latencyStates[id] = new LatencyState
        {
            HasRun = true,
            NextCheckTime = now + LatencyPollIntervalSeconds,
            LastPing = initialPing,
            LastLocation = __instance.location
        };
        return true;
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPatch(typeof(ShipRegistry), nameof(ShipRegistry.Clear))]
    [HarmonyPostfix]
    private static void OnMatchEndedOrCleared()
    {
        ClearCaches();
    }
}
