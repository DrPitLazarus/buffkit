using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces GPU and CPU overhead from water planar reflections and WaterBase shader updates:
/// caps reflection RenderTexture resolution and depth bits, throttles reflection renders to
/// every 2-3 frames, disables shadows and pixel lights during the reflection pass, and skips
/// redundant per-frame WaterBase.UpdateShader calls.
/// </summary>
[HarmonyPatch]
public static class MatchWaterOptimizer
{
    private const int IdleReflectionIntervalFrames = 3;
    private const int TurningReflectionIntervalFrames = 2;
    private const float TurningDotThreshold = 0.996f;
    private const int MaxReflectionResolution = 512;
    private const int MinReflectionResolution = 64;
    private const float ReflectionResolutionScale = 0.25f;
    private const int WaterShaderRefreshIntervalFrames = 60;

    private static bool _enabled = true;
    private static int _toggleGeneration;

    internal static bool Enabled => _enabled;

    internal static long ReflectionPassesRendered { get; private set; }
    internal static long ReflectionPassesSkipped { get; private set; }
    internal static long ShadowPassesAvoided { get; private set; }
    internal static long WaterShaderUpdatesSkipped { get; private set; }

    private sealed class ReflectionState
    {
        public int LastRenderFrame = -1000;
        public int LastCamId;
        public Vector3 LastCamForward;
        public int TextureGeneration;
    }

    private struct WaterShaderState
    {
        public Material SharedMaterial;
        public WaterQuality Quality;
        public bool EdgeBlend;
        public int LastApplyFrame;
    }

    private struct RenderQualityBackup
    {
        public bool Modified;
        public float ShadowDistance;
        public int PixelLightCount;
    }

    private static readonly Dictionary<int, ReflectionState> _reflectionStates = new();
    private static readonly Dictionary<int, WaterShaderState> _waterShaderStates = new();

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize water reflections", OnEnabledChanged, _enabled);
    }

    private static void OnEnabledChanged(bool value)
    {
        _enabled = value;
        _toggleGeneration++;
    }

    internal static void ResetCounters()
    {
        ReflectionPassesRendered = 0;
        ReflectionPassesSkipped = 0;
        ShadowPassesAvoided = 0;
        WaterShaderUpdatesSkipped = 0;
    }

    internal static void ClearCaches()
    {
        _reflectionStates.Clear();
        _waterShaderStates.Clear();
    }

    [HarmonyPatch(typeof(PlanarReflection), nameof(PlanarReflection.CreateTextureFor), new[] { typeof(Camera) })]
    [HarmonyPrefix]
    private static bool PlanarReflection_CreateTextureFor_Prefix(Camera cam, ref RenderTexture __result)
    {
        if (!_enabled || cam == null) return true;

        var camW = Mathf.Max(1, cam.pixelWidth);
        var camH = Mathf.Max(1, cam.pixelHeight);
        var scale = Mathf.Min(ReflectionResolutionScale, (float)MaxReflectionResolution / Mathf.Max(camW, camH));
        var width = Mathf.Max(MinReflectionResolution, Mathf.FloorToInt(camW * scale));
        var height = Mathf.Max(MinReflectionResolution, Mathf.FloorToInt(camH * scale));

        __result = new RenderTexture(width, height, 16)
        {
            hideFlags = HideFlags.DontSave
        };
        return false;
    }

    [HarmonyPatch(typeof(PlanarReflection), nameof(PlanarReflection.RenderHelpCameras), new[] { typeof(Camera) })]
    [HarmonyPrefix]
    private static bool PlanarReflection_RenderHelpCameras_Prefix(PlanarReflection __instance, Camera currentCam)
    {
        if (__instance == null || currentCam == null) return true;

        var id = __instance.GetInstanceID();
        if (!_reflectionStates.TryGetValue(id, out var state))
        {
            state = new ReflectionState
            {
                TextureGeneration = _toggleGeneration
            };
            _reflectionStates[id] = state;
        }

        var reflectCam = __instance.reflectionCamera;
        if (reflectCam != null && reflectCam.targetTexture != null && state.TextureGeneration != _toggleGeneration)
        {
            var oldTex = reflectCam.targetTexture;
            reflectCam.targetTexture = null;
            oldTex.Release();
            UnityEngine.Object.Destroy(oldTex);
            state.TextureGeneration = _toggleGeneration;
            state.LastRenderFrame = -1000;
        }

        if (!_enabled) return true;

        if (__instance.helperCameras != null &&
            __instance.helperCameras.TryGetValue(currentCam, out var alreadyRendered) &&
            alreadyRendered)
        {
            return false;
        }

        var camForward = currentCam.transform.forward;
        var camId = currentCam.GetInstanceID();

        if (reflectCam != null && reflectCam.targetTexture != null)
        {
            var interval = Vector3.Dot(state.LastCamForward, camForward) < TurningDotThreshold
                ? TurningReflectionIntervalFrames
                : IdleReflectionIntervalFrames;

            if (state.LastCamId == camId && (Time.frameCount - state.LastRenderFrame) < interval)
            {
                __instance.helperCameras ??= new Dictionary<Camera, bool>();
                __instance.helperCameras[currentCam] = true;
                ReflectionPassesSkipped++;
                return false;
            }
        }

        state.LastRenderFrame = Time.frameCount;
        state.LastCamId = camId;
        state.LastCamForward = camForward;
        state.TextureGeneration = _toggleGeneration;
        ReflectionPassesRendered++;
        return true;
    }

    [HarmonyPatch(typeof(PlanarReflection), nameof(PlanarReflection.RenderReflectionFor), new[] { typeof(Camera), typeof(Camera) })]
    [HarmonyPrefix]
    private static void PlanarReflection_RenderReflectionFor_Prefix(Camera reflectCamera, out RenderQualityBackup __state)
    {
        if (!_enabled || reflectCamera == null)
        {
            __state = default;
            return;
        }

        __state = new RenderQualityBackup
        {
            Modified = true,
            ShadowDistance = QualitySettings.shadowDistance,
            PixelLightCount = QualitySettings.pixelLightCount
        };

        if (__state.ShadowDistance > 0f)
        {
            QualitySettings.shadowDistance = 0f;
            ShadowPassesAvoided++;
        }

        if (__state.PixelLightCount > 0)
        {
            QualitySettings.pixelLightCount = 0;
        }
    }

    [HarmonyPatch(typeof(PlanarReflection), nameof(PlanarReflection.RenderReflectionFor), new[] { typeof(Camera), typeof(Camera) })]
    [HarmonyFinalizer]
    private static Exception PlanarReflection_RenderReflectionFor_Finalizer(Exception __exception, RenderQualityBackup __state)
    {
        var backup = __state;
        if (backup.Modified)
        {
            QualitySettings.shadowDistance = backup.ShadowDistance;
            QualitySettings.pixelLightCount = backup.PixelLightCount;
        }

        return __exception;
    }

    [HarmonyPatch(typeof(WaterBase), nameof(WaterBase.UpdateShader))]
    [HarmonyPrefix]
    private static bool WaterBase_UpdateShader_Prefix(WaterBase __instance)
    {
        if (!_enabled || __instance == null) return true;

        var id = __instance.GetInstanceID();
        var frame = Time.frameCount;
        if (_waterShaderStates.TryGetValue(id, out var entry) &&
            entry.SharedMaterial == __instance.sharedMaterial &&
            entry.Quality == __instance.waterQuality &&
            entry.EdgeBlend == __instance.edgeBlend &&
            (frame - entry.LastApplyFrame) < WaterShaderRefreshIntervalFrames)
        {
            WaterShaderUpdatesSkipped++;
            return false;
        }

        _waterShaderStates[id] = new WaterShaderState
        {
            SharedMaterial = __instance.sharedMaterial,
            Quality = __instance.waterQuality,
            EdgeBlend = __instance.edgeBlend,
            LastApplyFrame = frame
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
